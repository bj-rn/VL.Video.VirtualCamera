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
    /// FrameProvider.
    ///
    /// Delivery is asynchronous and paced: RequestSample only queues the request
    /// token (the pipeline may keep several outstanding), a dedicated delivery
    /// thread completes one request per frame interval on the SamplePacer's grid
    /// using a high resolution waitable timer. The stream is the pacing element of
    /// the live pipeline; completing requests immediately would let consumers
    /// present repeated frames at whatever burst cadence they request, which shows
    /// as choppy playback and request ahead latency.
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class MediaStream : IMFMediaStream2, IMFAttributes, IKsControl
    {
        private readonly object gate = new();
        private readonly AttributeStore attributes = new();
        private readonly MediaSource source;
        private readonly FrameProvider provider;
        private readonly Queue<nint> pendingTokens = new();
        private readonly AutoResetEvent workAvailable = new(false);
        private readonly ManualResetEvent shutdownRequested = new(false);
        private readonly Microsoft.Win32.SafeHandles.SafeFileHandle timerHandle;
        private readonly WaitHandle timerWaitHandle;
        private readonly CadenceStats cadenceStats = new();
        private readonly Thread? deliveryThread;
        private SamplePacer pacer;
        private IMFMediaEventQueue* queue;
        private IMFStreamDescriptor* descriptor;
        private IMFVideoSampleAllocatorEx* allocator;
        private bool allocatorInitialized;
        // The media type of the last start. A restart without a type uses it.
        private IMFMediaType* currentType;
        private MF_STREAM_STATE state;
        private Guid format;
        private long sampleDuration;

        public uint Identifier { get; }
        public IMFStreamDescriptor* Descriptor => descriptor;
        public MF_STREAM_STATE State => state;

        /// <summary>Wraps the waitable timer handle so WaitHandle.WaitAny can use it.</summary>
        private sealed class TimerWaitHandle : WaitHandle
        {
            public TimerWaitHandle(SafeHandle handle)
                => SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(handle.DangerousGetHandle(), ownsHandle: false);
        }

        public MediaStream(MediaSource source, uint index)
        {
            try
            {
                this.source = source;
                Identifier = index;
                provider = new FrameProvider { CadenceStats = cadenceStats };

                var config = provider.Config;
                EventTrace.Info($"config:{config.Width}x{config.Height}@{config.FpsNumerator}/{config.FpsDenominator}");
                sampleDuration = 10_000_000L * config.FpsDenominator / config.FpsNumerator;
                pacer = new SamplePacer(config.FpsNumerator, config.FpsDenominator);

                timerHandle = CreateWaitableTimerEx(null, (string?)null!,
                    CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, (uint)Windows.Win32.System.Threading.SYNCHRONIZATION_ACCESS_RIGHTS.TIMER_ALL_ACCESS);
                if (timerHandle.IsInvalid)
                    timerHandle = CreateWaitableTimerEx(null, (string?)null!,
                        0, (uint)Windows.Win32.System.Threading.SYNCHRONIZATION_ACCESS_RIGHTS.TIMER_ALL_ACCESS);
                timerWaitHandle = new TimerWaitHandle(timerHandle);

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

                deliveryThread = new Thread(DeliveryLoop)
                {
                    IsBackground = true,
                    Name = "VCam sample delivery",
                };
                deliveryThread.Start();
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
                        type->AddRef();
                        if (currentType is not null)
                            currentType->Release();
                        currentType = type;

                        if (allocatorInitialized)
                        {
                            allocator->UninitializeSampleAllocator();
                            allocatorInitialized = false;
                        }
                        // The depth caps how far the pipeline can request ahead and
                        // is configured on the vvvv node via the buffer header
                        allocator->InitializeSampleAllocator((uint)provider.Config.AllocatorSampleCount, type);
                        allocatorInitialized = true;
                        var subtypeKey = MF_MT_SUBTYPE;
                        Guid subtype;
                        type->GetGUID(&subtypeKey, &subtype);
                        format = subtype;

                        // The pacer follows the negotiated frame rate; the ring
                        // config stays the fallback when the type carries none
                        try
                        {
                            var rateKey = MF_MT_FRAME_RATE;
                            ulong rate = 0;
                            type->GetUINT64(&rateKey, &rate);
                            var numerator = (int)(rate >> 32);
                            var denominator = (int)(rate & 0xFFFFFFFF);
                            if (numerator > 0 && denominator > 0)
                            {
                                pacer = new SamplePacer(numerator, denominator);
                                sampleDuration = 10_000_000L * denominator / numerator;
                            }
                        }
                        catch (Exception)
                        {
                            // Keep the config based pacer
                        }
                        EventTrace.Info($"format:{format:B} duration:{sampleDuration}");
                    }
                    else if (!allocatorInitialized && currentType is not null)
                    {
                        // A restart after Stop: initialize the allocator again
                        allocator->InitializeSampleAllocator((uint)provider.Config.AllocatorSampleCount, currentType);
                        allocatorInitialized = true;
                    }

                    pacer.Reset();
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
                    // Pending requests are dropped by releasing their tokens without
                    // an event, the documented way to not fulfill a request
                    DrainPendingTokens();
                    pacer.Reset();
                    allocator->UninitializeSampleAllocator();
                    allocatorInitialized = false;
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

        private void DrainPendingTokens()
        {
            while (pendingTokens.Count > 0)
                ReleaseToken(pendingTokens.Dequeue());
        }

        private static void ReleaseToken(nint token)
        {
            if (token != 0)
                Marshal.Release(token);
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

                // The new allocator is not initialized. The next Start initializes it.
                var previous = allocator;
                allocator = typed;
                allocatorInitialized = false;
                if (previous is not null)
                    previous->Release();
                return HR.S_OK;
            }
        }

        public void Shutdown()
        {
            // Capture and null the COM pointers under the gate, then stop the
            // delivery thread OUTSIDE the gate (joining under it would deadlock
            // against a delivery in progress), then release
            IMFMediaEventQueue* queue;
            IMFStreamDescriptor* descriptor;
            IMFVideoSampleAllocatorEx* allocator;
            IMFMediaType* currentType;
            lock (gate)
            {
                queue = this.queue;
                this.queue = null;
                descriptor = this.descriptor;
                this.descriptor = null;
                allocator = this.allocator;
                this.allocator = null;
                allocatorInitialized = false;
                currentType = this.currentType;
                this.currentType = null;
                DrainPendingTokens();
            }

            shutdownRequested.Set();
            if (deliveryThread is not null && deliveryThread.IsAlive &&
                !deliveryThread.Join(TimeSpan.FromSeconds(2)))
            {
                EventTrace.Error("delivery thread join timed out");
            }

            if (queue is not null)
            {
                try { queue->Shutdown(); } catch { }
                queue->Release();
            }
            if (descriptor is not null)
                descriptor->Release();
            if (allocator is not null)
                allocator->Release();
            if (currentType is not null)
                currentType->Release();

            provider.Dispose();
        }

        /// <summary>
        /// Delivery thread: sleeps until a request is pending AND the next frame is
        /// due on the pacer's grid, then completes exactly one request. Wakes
        /// immediately on shutdown.
        /// </summary>
        private void DeliveryLoop()
        {
            var idleHandles = new WaitHandle[] { shutdownRequested, workAvailable };
            var timerHandles = new WaitHandle[] { shutdownRequested, timerWaitHandle };

            // Register the thread with MMCSS for a higher priority. When the
            // registration fails, the thread runs at normal priority.
            uint taskIndex = 0;
            HANDLE mmcss;
            fixed (char* taskName = "Capture")
                mmcss = AvSetMmThreadCharacteristics(taskName, &taskIndex);
            if ((nint)mmcss.Value == 0)
                EventTrace.Info($"mmcss:off error:{Marshal.GetLastPInvokeError()}");
            else
                EventTrace.Info($"mmcss:Capture index:{taskIndex}");

            try
            {
                while (true)
                {
                    bool pending;
                    lock (gate)
                        pending = pendingTokens.Count > 0;

                    if (!pending)
                    {
                        if (WaitHandle.WaitAny(idleHandles) == 0)
                            return;
                        continue;
                    }

                    var now = MFGetSystemTime();
                    var wait = pacer.GetWaitTicks(now);
                    if (wait > 0)
                    {
                        cadenceStats.OnWait(wait);
                        var relativeDue = -wait;
                        SetWaitableTimer(timerHandle, in relativeDue, 0, null, null, false);
                        if (WaitHandle.WaitAny(timerHandles) == 0)
                            return;
                        continue; // re-evaluate state and remaining wait
                    }

                    DeliverPendingSample(now);
                }
            }
            finally
            {
                if ((nint)mmcss.Value != 0)
                    AvRevertMmThreadCharacteristics(mmcss);
            }
        }

        private void DeliverPendingSample(long now)
        {
            lock (gate)
            {
                if (pendingTokens.Count == 0)
                    return;

                var queue = this.queue;
                var allocator = this.allocator;
                if (queue is null || allocator is null || state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING)
                {
                    // Stopped or shutting down under our feet: drop the request
                    ReleaseToken(pendingTokens.Dequeue());
                    return;
                }

                var token = pendingTokens.Dequeue();
                IMFSample* sample = null;
                try
                {
                    try
                    {
                        allocator->AllocateSample(&sample);
                    }
                    catch (Exception e)
                    {
                        // All samples are in flight (consumer holds them): drop the
                        // request, the pipeline will ask again
                        EventTrace.Error($"AllocateSample hr:0x{e.HResult:X8}, dropping request");
                        return;
                    }

                    var (timestamp, discontinuity) = pacer.Complete(now);
                    if (discontinuity)
                        cadenceStats.OnReanchor();

                    sample->SetSampleTime(timestamp);
                    sample->SetSampleDuration(sampleDuration);
                    provider.FillSample(sample, format);

                    if (token != 0)
                    {
                        var tokenKey = MFSampleExtension_Token;
                        sample->SetUnknown(&tokenKey, (Windows.Win32.System.Com.IUnknown*)token);
                    }
                    if (discontinuity)
                    {
                        var discontinuityKey = MFSampleExtension_Discontinuity;
                        sample->SetUINT32(&discontinuityKey, 1);
                    }

                    var empty = Guid.Empty;
                    queue->QueueEventParamUnk((uint)MF_EVENT_TYPE.MEMediaSample, &empty,
                        new HRESULT(HR.S_OK), (Windows.Win32.System.Com.IUnknown*)sample);
                }
                catch (Exception e)
                {
                    EventTrace.Error($"deliver hr:0x{e.HResult:X8} {e.Message}");
                }
                finally
                {
                    if (sample is not null)
                        sample->Release();
                    ReleaseToken(token);
                }
            }
        }

        #region IMFMediaEventGenerator

        public int GetEvent(uint flags, nint ppEvent)
        {
            // GetEvent can block. Call it outside the gate and keep the queue
            // alive with an extra reference. Queue shutdown releases a waiter.
            IMFMediaEventQueue* queue;
            lock (gate)
            {
                queue = this.queue;
                if (queue is null)
                    return HR.MF_E_SHUTDOWN;
                queue->AddRef();
            }
            try
            {
                queue->GetEvent(flags, (IMFMediaEvent**)ppEvent);
                return HR.S_OK;
            }
            catch (Exception e)
            {
                return e.HResult;
            }
            finally
            {
                queue->Release();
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
            // Async completion per the RequestSample contract: keep the token in a
            // FIFO (AddRef while queued) and let the delivery thread complete it
            // when the next frame is due. When stopped the documented return code
            // is MF_E_MEDIA_SOURCE_WRONGSTATE; anything else the pipeline treats
            // as a fatal error.
            lock (gate)
            {
                if (queue is null)
                    return HR.MF_E_SHUTDOWN;
                if (state != MF_STREAM_STATE.MF_STREAM_STATE_RUNNING || allocator is null)
                    return HR.MF_E_MEDIA_SOURCE_WRONGSTATE;

                if (token != 0)
                    Marshal.AddRef(token);
                pendingTokens.Enqueue(token);
                cadenceStats.OnRequest(MFGetSystemTime());
            }
            workAvailable.Set();
            return HR.S_OK;
        }

        #endregion

        #region IMFMediaStream2

        public int SetStreamState(int value)
        {
            EventTrace.Info($"value:{value}");
            var newState = (MF_STREAM_STATE)value;
            // Start and Stop take the same gate. Monitor is reentrant.
            lock (gate)
            {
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
        }

        public int GetStreamState(nint value)
        {
            if (value == 0)
                return HR.E_POINTER;
            lock (gate)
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
