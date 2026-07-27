#nullable enable
using System.Runtime.InteropServices;
using VL.Video.VirtualCamera.VCamSource.Interop;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com;

using static Windows.Win32.PInvoke;

namespace VL.Video.VirtualCamera.VCamSource
{
    /// <summary>Camera output format, read from the shared frame buffer header.</summary>
    internal readonly record struct FrameProviderConfig(int Width, int Height, int FpsNumerator, int FpsDenominator);

    /// <summary>
    /// Serves pixel data for RequestSample: reads the latest BGRA frame from the
    /// shared ring buffer, falls back to black when the vvvv process is gone and
    /// converts to NV12 via the color converter DSP when that subtype was
    /// negotiated.
    /// </summary>
    internal sealed unsafe class FrameProvider : IDisposable
    {
        private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(2);
        private const long ReopenIntervalTicks = TimeSpan.TicksPerSecond;

        private readonly byte[] staging;
        private VCamRingBufferReader? reader;
        private bool haveFrame;
        private long lastReopenAttempt;
        private long sampleCount;
        private IMFTransform* converter;
        private IMFSample* converterInputSample;
        private IMFMediaBuffer* converterInputBuffer;
        private bool disposed;

        public FrameProviderConfig Config { get; }

        public FrameProvider()
        {
            if (VCamRingBufferReader.TryOpen(out var reader))
            {
                this.reader = reader;
                Config = new FrameProviderConfig(reader!.Width, reader.Height, reader.FpsNumerator, reader.FpsDenominator);
            }
            else
            {
                Config = new FrameProviderConfig(
                    VCamProtocol.DefaultWidth, VCamProtocol.DefaultHeight,
                    VCamProtocol.DefaultFpsNumerator, VCamProtocol.DefaultFpsDenominator);
            }
            staging = new byte[Config.Width * Config.Height * VCamProtocol.BytesPerPixel];
        }

        /// <summary>Fills the allocator provided sample with the current frame.</summary>
        public void FillSample(IMFSample* sample, Guid subtype)
        {
            try
            {
                UpdateStaging();
                if (sampleCount == 0 || sampleCount % 300 == 0)
                    TraceSample(sample, subtype);
                if (subtype == MFVideoFormat_NV12)
                    FillNv12(sample);
                else
                    FillRgb32(sample);
                sampleCount++;
            }
            catch (Exception e)
            {
                EventTrace.Error($"sample:{sampleCount} subtype:{subtype:B} hr:0x{e.HResult:X8} {e}");
                throw;
            }
        }

        /// <summary>
        /// One line of runtime evidence per 300 samples (5 seconds at 60 fps):
        /// negotiated subtype, buffer kind, pitch and lengths. The buffer kind tells
        /// whether the host's allocator hands out plain memory, 2D or DXGI backed
        /// samples, which decides how fills must behave in that consumer.
        /// </summary>
        private void TraceSample(IMFSample* sample, Guid subtype)
        {
            IMFMediaBuffer* buffer = null;
            sample->GetBufferByIndex(0, &buffer);
            try
            {
                var kind = "plain";
                var pitch = 0;
                var iid2D = new Guid("33AE5EA6-4316-436F-8DDD-D73D22F829EC"); // IID_IMF2DBuffer2
                if (Marshal.QueryInterface((nint)buffer, in iid2D, out var buffer2DPointer) == HR.S_OK)
                {
                    kind = "2d";
                    var buffer2D = (IMF2DBuffer2*)buffer2DPointer;
                    try
                    {
                        byte* scanline0 = null;
                        buffer2D->Lock2D(&scanline0, &pitch);
                        buffer2D->Unlock2D();
                    }
                    catch { }
                    buffer2D->Release();
                }
                var iidDxgi = new Guid("E7174CFA-1C9E-48B1-8866-626226BFC258"); // IID_IMFDXGIBuffer
                if (Marshal.QueryInterface((nint)buffer, in iidDxgi, out var dxgiPointer) == HR.S_OK)
                {
                    kind += "+dxgi";
                    ((IUnknown*)dxgiPointer)->Release();
                }

                uint maxLength = 0, currentLength = 0;
                buffer->GetMaxLength(&maxLength);
                buffer->GetCurrentLength(&currentLength);
                EventTrace.Info($"sample:{sampleCount} subtype:{subtype:B} buffer:{kind} pitch:{pitch} max:{maxLength} cur:{currentLength} haveFrame:{haveFrame}");
            }
            finally
            {
                buffer->Release();
            }
        }

        private void UpdateStaging()
        {
            var reader = this.reader;
            if (reader is null)
            {
                var now = DateTime.UtcNow.Ticks;
                if (now - lastReopenAttempt < ReopenIntervalTicks)
                    return;
                lastReopenAttempt = now;

                if (!VCamRingBufferReader.TryOpen(out reader))
                    return;
                // Only accept a buffer that matches the advertised camera format,
                // a mismatch means the writer was recreated with a different size
                // and a new media source activation will pick it up
                if (reader!.Width != Config.Width || reader.Height != Config.Height)
                {
                    reader.Dispose();
                    return;
                }
                // Freshness gate: a dead file must not be held open, that would keep
                // a mapping alive for a full reopen cycle per probe and block the
                // writer from recreating the file at a different size
                if (reader.IsStale(StaleAfter))
                {
                    reader.Dispose();
                    return;
                }
                this.reader = reader;
            }

            try
            {
                if (reader.IsStale(StaleAfter))
                {
                    // The writer is gone. Release the mapping so it can recreate the
                    // file (truncation is blocked while any mapping exists), show
                    // black and probe for a returning writer via the reopen loop
                    this.reader = null;
                    reader.Dispose();
                    lastReopenAttempt = DateTime.UtcNow.Ticks;
                    haveFrame = false;
                    Array.Clear(staging);
                    return;
                }

                if (reader.TryReadLatest(staging, out _))
                    haveFrame = true;
            }
            catch (Exception e)
            {
                // The file vanished under us, retry opening later
                EventTrace.Error(e.ToString());
                this.reader = null;
                reader.Dispose();
                haveFrame = false;
                Array.Clear(staging);
            }
        }

        private void FillRgb32(IMFSample* sample)
        {
            IMFMediaBuffer* buffer = null;
            sample->GetBufferByIndex(0, &buffer);
            try
            {
                var stride = Config.Width * VCamProtocol.BytesPerPixel;

                // Prefer the 2D buffer interface, it reports the real pitch
                var iid2D = new Guid("33AE5EA6-4316-436F-8DDD-D73D22F829EC"); // IID_IMF2DBuffer2
                if (Marshal.QueryInterface((nint)buffer, in iid2D, out var buffer2DPointer) == HR.S_OK)
                {
                    var buffer2D = (IMF2DBuffer2*)buffer2DPointer;
                    try
                    {
                        byte* scanline0 = null;
                        int pitch = 0;
                        byte* bufferStart = null;
                        uint bufferLength = 0;
                        buffer2D->Lock2DSize(MF2DBuffer_LockFlags.MF2DBuffer_LockFlags_Write,
                            &scanline0, &pitch, &bufferStart, &bufferLength);
                        try
                        {
                            fixed (byte* source = staging)
                            {
                                for (var y = 0; y < Config.Height; y++)
                                {
                                    Buffer.MemoryCopy(source + y * stride, scanline0 + (long)y * pitch, stride, stride);
                                }
                            }
                        }
                        finally
                        {
                            buffer2D->Unlock2D();
                        }
                        // The current length is a separate property from the 2D
                        // contiguous length and must be set after writing, consumers
                        // reading via GetCurrentLength or ConvertToContiguousBuffer
                        // see an empty sample otherwise
                        buffer->SetCurrentLength((uint)staging.Length);
                        return;
                    }
                    finally
                    {
                        buffer2D->Release();
                    }
                }

                byte* data = null;
                uint maxLength = 0, currentLength = 0;
                buffer->Lock(&data, &maxLength, &currentLength);
                try
                {
                    var length = Math.Min(staging.Length, (int)maxLength);
                    fixed (byte* source = staging)
                    {
                        Buffer.MemoryCopy(source, data, maxLength, length);
                    }
                    buffer->SetCurrentLength((uint)length);
                }
                finally
                {
                    buffer->Unlock();
                }
            }
            finally
            {
                buffer->Release();
            }
        }

        private void FillNv12(IMFSample* sample)
        {
            EnsureConverter();

            // Copy the BGRA frame into the converter input sample
            byte* data = null;
            uint maxLength = 0, currentLength = 0;
            converterInputBuffer->Lock(&data, &maxLength, &currentLength);
            try
            {
                fixed (byte* source = staging)
                {
                    Buffer.MemoryCopy(source, data, maxLength, staging.Length);
                }
                converterInputBuffer->SetCurrentLength((uint)staging.Length);
            }
            finally
            {
                converterInputBuffer->Unlock();
            }
            converterInputSample->SetSampleTime(0);
            converterInputSample->SetSampleDuration(1);

            try
            {
                converter->ProcessInput(0, converterInputSample, 0);
            }
            catch (Exception e)
            {
                EventTrace.Error($"ProcessInput hr:0x{e.HResult:X8}");
                throw;
            }

            var output = default(MFT_OUTPUT_DATA_BUFFER);
            output.pSample = sample;
            uint status = 0;
            try
            {
                converter->ProcessOutput(0, 1, &output, &status);
            }
            catch (Exception e)
            {
                EventTrace.Error($"ProcessOutput hr:0x{e.HResult:X8} status:0x{output.dwStatus:X8}");
                throw;
            }
        }

        private void EnsureConverter()
        {
            if (converter is not null)
                return;

            var clsid = WellKnownGuids.CLSID_CColorConvertDMO;
            var iid = WellKnownGuids.IID_IMFTransform;
            void* transformPointer = null;
            CoCreateInstance(&clsid, null, CLSCTX.CLSCTX_INPROC_SERVER, &iid, &transformPointer).ThrowOnFailure();
            converter = (IMFTransform*)transformPointer;

            SetConverterType(input: true);
            SetConverterType(input: false);

            // Reusable input sample wrapping a memory buffer of one BGRA frame
            IMFMediaBuffer* buffer = null;
            MFCreateMemoryBuffer((uint)staging.Length, &buffer).ThrowOnFailure();
            converterInputBuffer = buffer;
            IMFSample* inputSample = null;
            MFCreateSample(&inputSample).ThrowOnFailure();
            converterInputSample = inputSample;
            inputSample->AddBuffer(buffer);
        }

        private void SetConverterType(bool input)
        {
            IMFMediaType* type = null;
            MFCreateMediaType(&type).ThrowOnFailure();
            try
            {
                var majorKey = MF_MT_MAJOR_TYPE;
                var majorValue = MFMediaType_Video;
                type->SetGUID(&majorKey, &majorValue);
                var subtypeKey = MF_MT_SUBTYPE;
                var subtypeValue = input ? MFVideoFormat_RGB32 : MFVideoFormat_NV12;
                type->SetGUID(&subtypeKey, &subtypeValue);
                var sizeKey = MF_MT_FRAME_SIZE;
                type->SetUINT64(&sizeKey, ((ulong)(uint)Config.Width << 32) | (uint)Config.Height);
                if (input)
                {
                    // Positive stride marks the RGB32 input as top down
                    var strideKey = MF_MT_DEFAULT_STRIDE;
                    type->SetUINT32(&strideKey, (uint)(Config.Width * VCamProtocol.BytesPerPixel));
                }

                try
                {
                    if (input)
                        converter->SetInputType(0, type, 0);
                    else
                        converter->SetOutputType(0, type, 0);
                }
                catch (Exception e)
                {
                    EventTrace.Error($"Set{(input ? "Input" : "Output")}Type hr:0x{e.HResult:X8}");
                    throw;
                }
            }
            finally
            {
                type->Release();
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;

            reader?.Dispose();
            reader = null;

            var inputSample = converterInputSample;
            converterInputSample = null;
            if (inputSample is not null)
                inputSample->Release();

            var inputBuffer = converterInputBuffer;
            converterInputBuffer = null;
            if (inputBuffer is not null)
                inputBuffer->Release();

            var converter = this.converter;
            this.converter = null;
            if (converter is not null)
                converter->Release();
        }
    }
}
#nullable restore
