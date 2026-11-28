#nullable enable
using System.Runtime.InteropServices;
using VL.Video.VirtualCamera.VCamSource.Interop;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com;

using static Windows.Win32.PInvoke;

namespace VL.Video.VirtualCamera.VCamSource
{
    /// <summary>Camera output format, read from the shared frame buffer header.</summary>
    internal readonly record struct FrameProviderConfig(
        int Width, int Height, int FpsNumerator, int FpsDenominator, int AllocatorSampleCount);

    /// <summary>
    /// Serves pixel data for RequestSample: reads the latest BGRA frame from the
    /// pagefile backed frame section, falls back to black when the vvvv process is
    /// gone and converts to NV12 in process (see <see cref="VCamColorConvert"/>)
    /// when that subtype was negotiated. The configuration file only supplies the
    /// camera format and the writer heartbeat; the section holding the frames is
    /// created here (see <see cref="SectionFactory"/>, the Frame Server instance
    /// wins, consumer instances just open it).
    /// </summary>
    internal sealed unsafe class FrameProvider : IDisposable
    {
        private static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(2);
        private const long ReopenIntervalTicks = TimeSpan.TicksPerSecond;

        // The last good frame, the fill methods read it
        private byte[] staging;
        // The read target, swapped with staging after a complete copy
        private byte[] readBuffer;
        private readonly string sectionName;
        private VCamRingBufferReader? reader;
        private VCamFrameSection? section;
        private Microsoft.Win32.SafeHandles.SafeFileHandle? sectionAnchor;
        private bool haveFrame;
        private long lastReopenAttempt;
        private long lastSectionAttempt;
        private long sampleCount;
        private int lastSlot = -1;
        private long lastSequence;
        private long distinctFrames;
        private long repeatedFrames;
        private bool disposed;

        public FrameProviderConfig Config { get; }

        /// <summary>Request cadence evidence supplied by the stream, appended to the trace.</summary>
        public CadenceStats? CadenceStats { get; set; }

        public FrameProvider()
        {
            if (VCamRingBufferReader.TryOpen(out var reader))
            {
                this.reader = reader;
                Config = new FrameProviderConfig(reader!.Width, reader.Height,
                    reader.FpsNumerator, reader.FpsDenominator, reader.AllocatorSampleCount);
            }
            else
            {
                Config = new FrameProviderConfig(
                    VCamProtocol.DefaultWidth, VCamProtocol.DefaultHeight,
                    VCamProtocol.DefaultFpsNumerator, VCamProtocol.DefaultFpsDenominator,
                    VCamProtocol.DefaultAllocatorSampleCount);
            }
            staging = new byte[Config.Width * Config.Height * VCamProtocol.BytesPerPixel];
            readBuffer = new byte[staging.Length];
            sectionName = VCamProtocol.SectionName(Config.Width, Config.Height,
                VCamProtocol.ResolveSectionPrefix());

            // Activation happens because a writer started the camera, so the section
            // is wanted right away; without a live writer (a consumer probing while
            // vvvv is down) nothing is created
            if (this.reader is not null && !this.reader.IsStale(StaleAfter))
                TryAttachSection();
        }

        /// <summary>
        /// Open first, then create: tries to open the frame section, and only when
        /// it does not exist asks <see cref="SectionFactory"/> to create it (which
        /// only the Frame Server instance is permitted to). Throttled to one
        /// attempt per reopen interval.
        /// </summary>
        private void TryAttachSection()
        {
            if (section is not null)
                return;
            var now = DateTime.UtcNow.Ticks;
            if (lastSectionAttempt != 0 && now - lastSectionAttempt < ReopenIntervalTicks)
                return;
            lastSectionAttempt = now;

            section = VCamFrameSection.TryOpen(sectionName, Config.Width, Config.Height, writable: false);
            if (section is null)
            {
                sectionAnchor ??= SectionFactory.TryEnsureSection(sectionName,
                    VCamProtocol.SectionSize(Config.Width, Config.Height));
                if (sectionAnchor is not null)
                    section = VCamFrameSection.TryOpen(sectionName, Config.Width, Config.Height, writable: false);
            }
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
                var cadence = CadenceStats?.ConsumeReport();
                var sectionState = section is null ? "detached" : $"gen:{section.WriterGeneration}";
                EventTrace.Info($"sample:{sampleCount} subtype:{subtype:B} buffer:{kind} pitch:{pitch} max:{maxLength} cur:{currentLength} haveFrame:{haveFrame} section:{sectionState} distinct:{distinctFrames} repeats:{repeatedFrames} {cadence}");
                distinctFrames = 0;
                repeatedFrames = 0;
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
                // Only accept a configuration that matches the advertised camera
                // format, a mismatch means the writer restarted with a different
                // size and a new media source activation will pick it up
                if (reader!.Width != Config.Width || reader.Height != Config.Height)
                {
                    reader.Dispose();
                    return;
                }
                // Freshness gate: a dead configuration must not be treated as a
                // returned writer, keep showing black until a live one appears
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
                    // The writer is gone. Show black, release the configuration
                    // mapping and the section (the section survives as long as any
                    // consumer holds it; a returning writer sanitizes it on attach)
                    // and probe for a returning writer via the reopen loop
                    this.reader = null;
                    reader.Dispose();
                    section?.Dispose();
                    section = null;
                    sectionAnchor?.Dispose();
                    sectionAnchor = null;
                    lastReopenAttempt = DateTime.UtcNow.Ticks;
                    lastSectionAttempt = 0;
                    haveFrame = false;
                    lastSlot = -1;
                    Array.Clear(staging);
                    return;
                }

                // The writer is alive; make sure the frame section is there (the
                // Frame Server instance creates it, consumer instances open it)
                TryAttachSection();

                var result = section is null
                    ? VCamReadResult.NoFrame
                    : section.ReadLatest(readBuffer, ref lastSlot, ref lastSequence, out _);
                if (result == VCamReadResult.Copied)
                {
                    // Only a complete copy replaces the last good frame
                    (staging, readBuffer) = (readBuffer, staging);
                    haveFrame = true;
                    distinctFrames++;
                }
                else
                {
                    repeatedFrames++;
                }
            }
            catch (Exception e)
            {
                // The file vanished under us, retry opening later
                EventTrace.Error(e.ToString());
                this.reader = null;
                reader.Dispose();
                section?.Dispose();
                section = null;
                lastSectionAttempt = 0;
                haveFrame = false;
                lastSlot = -1;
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
            var width = Config.Width;
            var height = Config.Height;
            var frameLength = width * height * 3 / 2;

            IMFMediaBuffer* buffer = null;
            sample->GetBufferByIndex(0, &buffer);
            try
            {
                // Prefer the 2D buffer interface, it reports the real pitch. For
                // NV12 the Y rows start at scanline0 and the interleaved UV plane
                // follows at scanline0 + pitch * height with the same pitch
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
                            if (pitch < width)
                                throw new InvalidOperationException($"NV12 pitch {pitch} is smaller than the width {width}.");
                            if (bufferLength < (long)pitch * height * 3 / 2)
                                throw new InvalidOperationException($"NV12 buffer length {bufferLength} is too small for pitch {pitch}.");

                            var yPlane = new Span<byte>(scanline0, pitch * height);
                            var uvPlane = new Span<byte>(scanline0 + (long)pitch * height, pitch * height / 2);
                            VCamColorConvert.ConvertBgraToNv12(staging, width, height, yPlane, pitch, uvPlane, pitch);
                        }
                        finally
                        {
                            buffer2D->Unlock2D();
                        }
                        buffer->SetCurrentLength((uint)frameLength);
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
                    if (maxLength < frameLength)
                        throw new InvalidOperationException($"NV12 buffer max length {maxLength} is too small for {width}x{height}.");
                    VCamColorConvert.ConvertBgraToNv12(staging, width, height, new Span<byte>(data, frameLength));
                }
                finally
                {
                    buffer->Unlock();
                }
                buffer->SetCurrentLength((uint)frameLength);
            }
            finally
            {
                buffer->Release();
            }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;

            reader?.Dispose();
            reader = null;
            section?.Dispose();
            section = null;
            lastSlot = -1;
            sectionAnchor?.Dispose();
            sectionAnchor = null;
        }
    }
}
#nullable restore
