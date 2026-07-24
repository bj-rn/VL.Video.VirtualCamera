#nullable enable
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using VL.Video.VirtualCamera.VCamSource.Hosting;
using VL.Video.VirtualCamera.VCamSource.Interop;
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com.StructuredStorage;

using static Windows.Win32.PInvoke;

using IMFAttributes = VL.Video.VirtualCamera.VCamSource.Interop.IMFAttributes;
using IMFMediaStream2 = VL.Video.VirtualCamera.VCamSource.Interop.IMFMediaStream2;
using IKsControl = VL.Video.VirtualCamera.VCamSource.Interop.IKsControl;

namespace VL.Video.VirtualCamera.VCamSource
{
    /// <summary>
    /// The single video stream of the media source. Advertises RGB32 and NV12 media
    /// types sized from the shared frame buffer header and serves samples from the
    /// FrameProvider when the pipeline calls RequestSample.
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class MediaStream : IMFMediaStream2, IMFAttributes, IKsControl
    {
        private const uint AllocatorSampleCount = 10;

        private readonly object gate = new();
        private readonly AttributeStore attributes = new();
        private readonly MediaSource source;
        private readonly FrameProvider provider;
        private IMFMediaEventQueue* queue;
        private IMFStreamDescriptor* descriptor;
        private IMFVideoSampleAllocatorEx* allocator;
        private MF_STREAM_STATE state;
        private Guid format;
        private long sampleDuration;

        public uint Identifier { get; }
        public IMFStreamDescriptor* Descriptor => descriptor;
        public MF_STREAM_STATE State => state;

        public MediaStream(MediaSource source, uint index)
        {
            try
            {
                this.source = source;
                Identifier = index;
                provider = new FrameProvider();

                var config = provider.Config;
                EventTrace.Info($"config:{config.Width}x{config.Height}@{config.FpsNumerator}/{config.FpsDenominator}");
                sampleDuration = 10_000_000L * config.FpsDenominator / config.FpsNumerator;

                attributes.SetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, WellKnownGuids.PINNAME_VIDEO_CAPTURE);
                attributes.SetUINT32(MF_DEVICESTREAM_STREAM_ID, index);
                attributes.SetUINT32(MF_DEVICESTREAM_FRAMESERVER_SHARED, 1);
                // MFFrameSourceTypes_Color
                attributes.SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, 1);

                IMFMediaEventQueue* queue = null;
                MFCreateEventQueue(&queue).ThrowOnFailure();
                this.queue = queue;

                var mediaTypes = stackalloc IMFMediaType*[2];
                mediaTypes[0] = CreateMediaType(config, nv12: false);
                mediaTypes[1] = CreateMediaType(config, nv12: true);
                try
                {
                    IMFStreamDescriptor* descriptor = null;
                    MFCreateStreamDescriptor(index, 2, mediaTypes, &descriptor).ThrowOnFailure();
                    this.descriptor = descriptor;

                    IMFMediaTypeHandler* handler = null;
                    descriptor->GetMediaTypeHandler(&handler);
                    try
                    {
                        handler->SetCurrentMediaType(mediaTypes[0]);
                    }
                    finally
                    {
                        handler->Release();
                    }
                }
                finally
                {
                    mediaTypes[0]->Release();
                    mediaTypes[1]->Release();
                }
            }
            catch (Exception e)
            {
                EventTrace.Error(e.ToString());
                throw;
            }
        }

        private static IMFMediaType* CreateMediaType(in FrameProviderConfig config, bool nv12)
        {
            var width = (uint)config.Width;
            var height = (uint)config.Height;
            var fpsNumerator = (uint)config.FpsNumerator;
            var fpsDenominator = (uint)config.FpsDenominator;

            IMFMediaType* type = null;
            MFCreateMediaType(&type).ThrowOnFailure();
            try
            {
                SetGuidAttribute(type, MF_MT_MAJOR_TYPE, MFMediaType_Video);
                SetGuidAttribute(type, MF_MT_SUBTYPE, nv12 ? MFVideoFormat_NV12 : MFVideoFormat_RGB32);
                SetUInt64Attribute(type, MF_MT_FRAME_SIZE, ((ulong)width << 32) | height);
                SetUInt32Attribute(type, MF_MT_DEFAULT_STRIDE, nv12 ? width : width * 4);
                // MFVideoInterlace_Progressive
                SetUInt32Attribute(type, MF_MT_INTERLACE_MODE, 2);
                SetUInt32Attribute(type, MF_MT_ALL_SAMPLES_INDEPENDENT, 1);
                SetUInt64Attribute(type, MF_MT_FRAME_RATE, ((ulong)fpsNumerator << 32) | fpsDenominator);
                var bytesPerFrame = nv12 ? width * height * 3 / 2 : width * height * 4;
                var bitrate = (ulong)bytesPerFrame * 8 * fpsNumerator / fpsDenominator;
                SetUInt32Attribute(type, MF_MT_AVG_BITRATE, (uint)Math.Min(bitrate, uint.MaxValue));
                SetUInt64Attribute(type, MF_MT_PIXEL_ASPECT_RATIO, (1UL << 32) | 1);
                return type;
            }
            catch
            {
                type->Release();
                throw;
            }
        }

        private static void SetGuidAttribute(IMFMediaType* type, Guid key, Guid value)
            => type->SetGUID(&key, &value);

        private static void SetUInt32Attribute(IMFMediaType* type, Guid key, uint value)
            => type->SetUINT32(&key, value);

        private static void SetUInt64Attribute(IMFMediaType* type, Guid key, ulong value)
            => type->SetUINT64(&key, value);

        public int Start(IMFMediaType* type)
        {
            lock (gate)
            {
                var queue = this.queue;
                var allocator = this.allocator;
                if (queue is null || allocator is null)
                    return HR.MF_E_SHUTDOWN;
                try
                {
                    if (type is not null)
                    {
                        allocator->InitializeSampleAllocator(AllocatorSampleCount, type);
                        var subtypeKey = MF_MT_SUBTYPE;
                        Guid subtype;
                        type->GetGUID(&subtypeKey, &subtype);
                        format = subtype;
                        EventTrace.Info($"format:{format:B}");
                    }

                    var empty = Guid.Empty;
                    queue->QueueEventParamVar((uint)MF_EVENT_TYPE.MEStreamStarted, &empty, new HRESULT(HR.S_OK), null);
                    state = MF_STREAM_STATE.MF_STREAM_STATE_RUNNING;
                    EventTrace.Info("started");
                    return HR.S_OK;
                }
                catch (Exception e)
                {
                    EventTrace.Error(e.ToString());
                    return e.HResult;
                }
            }
        }

        public int Stop()
        {
            lock (gate)
            {
                var queue = this.queue;
                var allocator = this.allocator;
                if (queue is null || allocator is null)
                    return HR.MF_E_SHUTDOWN;
                try
                {
                    allocator->UninitializeSampleAllocator();
                    var empty = Guid.Empty;
                    queue->QueueEventParamVar((uint)MF_EVENT_TYPE.MEStreamStopped, &empty, new HRESULT(HR.S_OK), null);
                    state = MF_STREAM_STATE.MF_STREAM_STATE_STOPPED;
                    return HR.S_OK;
                }
                catch (Exception e)
                {
                    EventTrace.Error(e.ToString());
                    return e.HResult;
                }
            }
        }

        public int SetAllocator(nint allocatorPointer)
        {
            lock (gate)
            {
                if (allocatorPointer == 0)
                    return HR.E_POINTER;

                IMFVideoSampleAllocatorEx* typed = null;
                var iid = new Guid("545B3A48-3283-4F62-866F-A62D8F598F9F"); // IID_IMFVideoSampleAllocatorEx
                if (Marshal.QueryInterface(allocatorPointer, in iid, out var requested) != HR.S_OK)
                    return HR.E_NOINTERFACE;
                typed = (IMFVideoSampleAllocatorEx*)requested;

                var previous = allocator;
                allocator = typed;
                if (previous is not null)
                    previous->Release();
                return HR.S_OK;
            }
        }

        public void Shutdown()
        {
            lock (gate)
            {
                var queue = this.queue;
                if (queue is not null)
                {
                    this.queue = null;
                    try { queue->Shutdown(); } catch { }
                    queue->Release();
                }

                var descriptor = this.descriptor;
                if (descriptor is not null)
                {
                    this.descriptor = null;
                    descriptor->Release();
                }

                var allocator = this.allocator;
                if (allocator is not null)
                {
                    this.allocator = null;
                    allocator->Release();
                }

                provider.Dispose();
            }
        }

        #region IMFMediaEventGenerator

        public int GetEvent(uint flags, nint ppEvent)
        {
            lock (gate)
            {
                var queue = this.queue;
                if (queue is null)
                    return HR.MF_E_SHUTDOWN;
                try
                {
                    queue->GetEvent(flags, (IMFMediaEvent**)ppEvent);
                    return HR.S_OK;
                }
                catch (Exception e)
                {
                    return e.HResult;
                }
            }
        }

        public int BeginGetEvent(nint callback, nint state)
        {
            lock (gate)
            {
                var queue = this.queue;
                if (queue is null)
                    return HR.MF_E_SHUTDOWN;
                try
                {
                    queue->BeginGetEvent((IMFAsyncCallback*)callback, (Windows.Win32.System.Com.IUnknown*)state);
                    return HR.S_OK;
                }
                catch (Exception e)
                {
                    return e.HResult;
                }
            }
        }

        public int EndGetEvent(nint result, nint ppEvent)
        {
            lock (gate)
            {
                var queue = this.queue;
                if (queue is null)
                    return HR.MF_E_SHUTDOWN;
                try
                {
                    queue->EndGetEvent((IMFAsyncResult*)result, (IMFMediaEvent**)ppEvent);
                    return HR.S_OK;
                }
                catch (Exception e)
                {
                    return e.HResult;
                }
            }
        }

        public int QueueEvent(uint mediaEventType, nint extendedType, int status, nint value)
        {
            lock (gate)
            {
                var queue = this.queue;
                if (queue is null)
                    return HR.MF_E_SHUTDOWN;
                try
                {
                    queue->QueueEventParamVar(mediaEventType, (Guid*)extendedType, new HRESULT(status), (PROPVARIANT*)value);
                    return HR.S_OK;
                }
                catch (Exception e)
                {
                    return e.HResult;
                }
            }
        }

        #endregion

        #region IMFMediaStream

        public int GetMediaSource(nint ppMediaSource)
        {
            EventTrace.Info();
            if (ppMediaSource == 0)
                return HR.E_POINTER;
            var unknown = ComServer.GetOrCreateComInterface(source, in WellKnownGuids.IID_IMFMediaSource);
            *(nint*)ppMediaSource = unknown;
            return unknown == 0 ? HR.E_NOINTERFACE : HR.S_OK;
        }

        public int GetStreamDescriptor(nint ppStreamDescriptor)
        {
            lock (gate)
            {
                if (ppStreamDescriptor == 0)
                    return HR.E_POINTER;
                var descriptor = this.descriptor;
                if (descriptor is null)
                    return HR.MF_E_SHUTDOWN;
                descriptor->AddRef();
                *(IMFStreamDescriptor**)ppStreamDescriptor = descriptor;
                return HR.S_OK;
            }
        }

        public int RequestSample(nint token)
        {
            try
            {
                lock (gate)
                {
                    var queue = this.queue;
                    var allocator = this.allocator;
                    if (queue is null || allocator is null)
                        return HR.MF_E_SHUTDOWN;

                    IMFSample* sample = null;
                    allocator->AllocateSample(&sample);
                    try
                    {
                        sample->SetSampleTime(MFGetSystemTime());
                        sample->SetSampleDuration(sampleDuration);

                        provider.FillSample(sample, format);

                        if (token != 0)
                        {
                            var tokenKey = MFSampleExtension_Token;
                            sample->SetUnknown(&tokenKey, (Windows.Win32.System.Com.IUnknown*)token);
                        }

                        var empty = Guid.Empty;
                        queue->QueueEventParamUnk((uint)MF_EVENT_TYPE.MEMediaSample, &empty,
                            new HRESULT(HR.S_OK), (Windows.Win32.System.Com.IUnknown*)sample);
                    }
                    finally
                    {
                        sample->Release();
                    }
                    return HR.S_OK;
                }
            }
            catch (Exception e)
            {
                EventTrace.Error(e.ToString());
                return e.HResult;
            }
        }

        #endregion

        #region IMFMediaStream2

        public int SetStreamState(int value)
        {
            EventTrace.Info($"value:{value}");
            var newState = (MF_STREAM_STATE)value;
            if (state == newState)
                return HR.S_OK;
            switch (newState)
            {
                case MF_STREAM_STATE.MF_STREAM_STATE_STOPPED:
                    return Stop();
                case MF_STREAM_STATE.MF_STREAM_STATE_PAUSED:
                    if (state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                        return HR.MF_E_INVALID_STATE_TRANSITION;
                    state = newState;
                    return HR.S_OK;
                case MF_STREAM_STATE.MF_STREAM_STATE_RUNNING:
                    return Start(null);
                default:
                    return HR.MF_E_INVALID_STATE_TRANSITION;
            }
        }

        public int GetStreamState(nint value)
        {
            if (value == 0)
                return HR.E_POINTER;
            *(int*)value = (int)state;
            return HR.S_OK;
        }

        #endregion

        #region IKsControl

        public int KsProperty(nint property, uint propertyLength, nint propertyData, uint dataLength, nint bytesReturned)
        {
            if (bytesReturned != 0)
                *(uint*)bytesReturned = 0;
            return HR.ERROR_SET_NOT_FOUND;
        }

        public int KsMethod(nint method, uint methodLength, nint methodData, uint dataLength, nint bytesReturned)
        {
            if (bytesReturned != 0)
                *(uint*)bytesReturned = 0;
            return HR.ERROR_SET_NOT_FOUND;
        }

        public int KsEvent(nint ksEvent, uint eventLength, nint eventData, uint dataLength, nint bytesReturned)
        {
            if (bytesReturned != 0)
                *(uint*)bytesReturned = 0;
            return HR.ERROR_SET_NOT_FOUND;
        }

        #endregion

        #region IMFAttributes forwarding

        public int GetItem(nint guidKey, nint value) => attributes.GetItem(guidKey, value);
        public int GetItemType(nint guidKey, nint type) => attributes.GetItemType(guidKey, type);
        public int CompareItem(nint guidKey, nint value, nint result) => attributes.CompareItem(guidKey, value, result);
        public int Compare(nint theirs, int matchType, nint result) => attributes.Compare(theirs, matchType, result);
        public int GetUINT32(nint guidKey, nint value) => attributes.GetUINT32(guidKey, value);
        public int GetUINT64(nint guidKey, nint value) => attributes.GetUINT64(guidKey, value);
        public int GetDouble(nint guidKey, nint value) => attributes.GetDouble(guidKey, value);
        public int GetGUID(nint guidKey, nint value) => attributes.GetGUID(guidKey, value);
        public int GetStringLength(nint guidKey, nint length) => attributes.GetStringLength(guidKey, length);
        public int GetString(nint guidKey, nint value, uint size, nint length) => attributes.GetString(guidKey, value, size, length);
        public int GetAllocatedString(nint guidKey, nint value, nint length) => attributes.GetAllocatedString(guidKey, value, length);
        public int GetBlobSize(nint guidKey, nint size) => attributes.GetBlobSize(guidKey, size);
        public int GetBlob(nint guidKey, nint buffer, uint size, nint blobSize) => attributes.GetBlob(guidKey, buffer, size, blobSize);
        public int GetAllocatedBlob(nint guidKey, nint buffer, nint size) => attributes.GetAllocatedBlob(guidKey, buffer, size);
        public int GetUnknown(nint guidKey, nint riid, nint ppv) => attributes.GetUnknown(guidKey, riid, ppv);
        public int SetItem(nint guidKey, nint value) => attributes.SetItem(guidKey, value);
        public int DeleteItem(nint guidKey) => attributes.DeleteItem(guidKey);
        public int DeleteAllItems() => attributes.DeleteAllItems();
        public int SetUINT32(nint guidKey, uint value) => attributes.SetUINT32(guidKey, value);
        public int SetUINT64(nint guidKey, ulong value) => attributes.SetUINT64(guidKey, value);
        public int SetDouble(nint guidKey, double value) => attributes.SetDouble(guidKey, value);
        public int SetGUID(nint guidKey, nint value) => attributes.SetGUID(guidKey, value);
        public int SetString(nint guidKey, nint value) => attributes.SetString(guidKey, value);
        public int SetBlob(nint guidKey, nint buffer, uint size) => attributes.SetBlob(guidKey, buffer, size);
        public int SetUnknown(nint guidKey, nint unknown) => attributes.SetUnknown(guidKey, unknown);
        public int LockStore() => attributes.LockStore();
        public int UnlockStore() => attributes.UnlockStore();
        public int GetCount(nint items) => attributes.GetCount(items);
        public int GetItemByIndex(uint index, nint guidKey, nint value) => attributes.GetItemByIndex(index, guidKey, value);
        public int CopyAllItems(nint destination) => attributes.CopyAllItems(destination);

        #endregion
    }
}
#nullable restore
