#nullable enable
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using VL.Video.VirtualCamera.VCamSource.Hosting;
using VL.Video.VirtualCamera.VCamSource.Interop;
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Variant;

using static Windows.Win32.PInvoke;

using IMFAttributes = VL.Video.VirtualCamera.VCamSource.Interop.IMFAttributes;
using IMFMediaSourceEx = VL.Video.VirtualCamera.VCamSource.Interop.IMFMediaSourceEx;
using IMFGetService = VL.Video.VirtualCamera.VCamSource.Interop.IMFGetService;
using IKsControl = VL.Video.VirtualCamera.VCamSource.Interop.IKsControl;
using IMFSampleAllocatorControl = VL.Video.VirtualCamera.VCamSource.Interop.IMFSampleAllocatorControl;

namespace VL.Video.VirtualCamera.VCamSource
{
    /// <summary>
    /// The virtual camera media source, ported from Microsoft's VCamSample. One
    /// video stream, live characteristics, frames provided by the shared frame
    /// buffer written by the vvvv process.
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class MediaSource :
        IMFMediaSourceEx, IMFAttributes, IMFSampleAllocatorControl, IMFGetService, IKsControl
    {
        private readonly object gate = new();
        private readonly AttributeStore attributes = new();
        private readonly MediaStream[] streams;
        private IMFMediaEventQueue* queue;
        private IMFPresentationDescriptor* presentationDescriptor;

        public MediaSource()
        {
            try
            {
                EventTrace.Info("ctor");
                VCamActivator.SetDefaultAttributes(attributes);

                streams = new MediaStream[1];
                streams[0] = new MediaStream(this, 0);

                var descriptors = stackalloc IMFStreamDescriptor*[1];
                descriptors[0] = streams[0].Descriptor;
                IMFPresentationDescriptor* presentationDescriptor = null;
                MFCreatePresentationDescriptor(1, descriptors, &presentationDescriptor).ThrowOnFailure();
                this.presentationDescriptor = presentationDescriptor;

                IMFMediaEventQueue* queue = null;
                MFCreateEventQueue(&queue).ThrowOnFailure();
                this.queue = queue;
            }
            catch (Exception e)
            {
                EventTrace.Error(e.ToString());
                throw;
            }
        }

        private int GetStreamIndexById(uint id)
        {
            for (var i = 0; i < streams.Length; i++)
            {
                if (streams[i].Identifier == id)
                    return i;
            }
            return -1;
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

        #region IMFMediaSource

        public int GetCharacteristics(nint characteristics)
        {
            EventTrace.Info();
            if (characteristics == 0)
                return HR.E_POINTER;
            *(uint*)characteristics = (uint)MFMEDIASOURCE_CHARACTERISTICS.MFMEDIASOURCE_IS_LIVE;
            return HR.S_OK;
        }

        public int CreatePresentationDescriptor(nint ppPresentationDescriptor)
        {
            EventTrace.Info();
            lock (gate)
            {
                var presentationDescriptor = this.presentationDescriptor;
                if (presentationDescriptor is null)
                    return HR.MF_E_SHUTDOWN;
                try
                {
                    presentationDescriptor->Clone((IMFPresentationDescriptor**)ppPresentationDescriptor);
                    return HR.S_OK;
                }
                catch (Exception e)
                {
                    EventTrace.Error(e.ToString());
                    return e.HResult;
                }
            }
        }

        public int Start(nint presentationDescriptor, nint timeFormat, nint startPosition)
        {
            try
            {
                EventTrace.Info();
                if (timeFormat != 0 && *(Guid*)timeFormat != Guid.Empty)
                    return HR.E_INVALIDARG;
                if (presentationDescriptor == 0)
                    return HR.E_INVALIDARG;

                lock (gate)
                {
                    var queue = this.queue;
                    var ownDescriptor = this.presentationDescriptor;
                    if (queue is null || ownDescriptor is null)
                        return HR.MF_E_SHUTDOWN;

                    var theirDescriptor = (IMFPresentationDescriptor*)presentationDescriptor;
                    uint count;
                    theirDescriptor->GetStreamDescriptorCount(&count);
                    if (count != streams.Length)
                        return HR.E_INVALIDARG;

                    var time = MFGetSystemTime();
                    for (uint i = 0; i < count; i++)
                    {
                        BOOL selected;
                        IMFStreamDescriptor* descriptor = null;
                        theirDescriptor->GetStreamDescriptorByIndex(i, &selected, &descriptor);
                        try
                        {
                            uint id;
                            descriptor->GetStreamIdentifier(&id);
                            var index = GetStreamIndexById(id);
                            if (index < 0)
                                return HR.E_INVALIDARG;

                            var stream = streams[index];
                            var running = stream.State == MF_STREAM_STATE.MF_STREAM_STATE_RUNNING;

                            if (selected && !running)
                            {
                                ownDescriptor->SelectStream((uint)index);

                                // Announce the stream, then start it with the negotiated type
                                var streamUnknown = ComServer.GetOrCreateComInterface(stream, in WellKnownGuids.IID_IUnknown);
                                try
                                {
                                    var empty = Guid.Empty;
                                    queue->QueueEventParamUnk((uint)MF_EVENT_TYPE.MENewStream, &empty,
                                        new HRESULT(HR.S_OK), (Windows.Win32.System.Com.IUnknown*)streamUnknown);
                                }
                                finally
                                {
                                    Marshal.Release(streamUnknown);
                                }

                                IMFMediaTypeHandler* handler = null;
                                descriptor->GetMediaTypeHandler(&handler);
                                try
                                {
                                    IMFMediaType* type = null;
                                    handler->GetCurrentMediaType(&type);
                                    try
                                    {
                                        var hr = stream.Start(type);
                                        if (hr != HR.S_OK)
                                            return hr;
                                    }
                                    finally
                                    {
                                        type->Release();
                                    }
                                }
                                finally
                                {
                                    handler->Release();
                                }
                            }
                            else if (!selected && running)
                            {
                                ownDescriptor->DeselectStream((uint)index);
                                var hr = stream.Stop();
                                if (hr != HR.S_OK)
                                    return hr;
                            }
                        }
                        finally
                        {
                            descriptor->Release();
                        }
                    }

                    // The sample erroneously queued MESourceStopped here, a started
                    // source must announce MESourceStarted with the start time
                    var startTime = CreateTimePropVariant(time);
                    var emptyGuid = Guid.Empty;
                    queue->QueueEventParamVar((uint)MF_EVENT_TYPE.MESourceStarted, &emptyGuid,
                        new HRESULT(HR.S_OK), &startTime);
                    EventTrace.Info("started");
                    return HR.S_OK;
                }
            }
            catch (Exception e)
            {
                EventTrace.Error(e.ToString());
                return e.HResult;
            }
        }

        public int Stop()
        {
            try
            {
                EventTrace.Info();
                lock (gate)
                {
                    var queue = this.queue;
                    var presentationDescriptor = this.presentationDescriptor;
                    if (queue is null || presentationDescriptor is null)
                        return HR.MF_E_SHUTDOWN;

                    var time = MFGetSystemTime();
                    for (uint i = 0; i < streams.Length; i++)
                    {
                        streams[i].Stop();
                        presentationDescriptor->DeselectStream(i);
                    }

                    var stopTime = CreateTimePropVariant(time);
                    var emptyGuid = Guid.Empty;
                    queue->QueueEventParamVar((uint)MF_EVENT_TYPE.MESourceStopped, &emptyGuid,
                        new HRESULT(HR.S_OK), &stopTime);
                    return HR.S_OK;
                }
            }
            catch (Exception e)
            {
                EventTrace.Error(e.ToString());
                return e.HResult;
            }
        }

        public int Pause()
        {
            EventTrace.Info();
            return HR.MF_E_INVALID_STATE_TRANSITION;
        }

        public int Shutdown()
        {
            EventTrace.Info();
            lock (gate)
            {
                var queue = this.queue;
                if (queue is null)
                    return HR.MF_E_SHUTDOWN;
                this.queue = null;
                try
                {
                    queue->Shutdown();
                }
                catch (Exception e)
                {
                    EventTrace.Error(e.ToString());
                }
                finally
                {
                    queue->Release();
                }

                foreach (var stream in streams)
                    stream.Shutdown();

                var presentationDescriptor = this.presentationDescriptor;
                this.presentationDescriptor = null;
                presentationDescriptor->Release();

                attributes.DeleteAllItems();
                return HR.S_OK;
            }
        }

        #endregion

        #region IMFMediaSourceEx

        public int GetSourceAttributes(nint ppAttributes)
        {
            EventTrace.Info();
            if (ppAttributes == 0)
                return HR.E_POINTER;
            var unknown = ComServer.GetOrCreateComInterface(this, in WellKnownGuids.IID_IMFAttributes);
            *(nint*)ppAttributes = unknown;
            return unknown == 0 ? HR.E_NOINTERFACE : HR.S_OK;
        }

        public int GetStreamAttributes(uint streamIdentifier, nint ppAttributes)
        {
            EventTrace.Info($"streamIdentifier:{streamIdentifier}");
            if (ppAttributes == 0)
                return HR.E_POINTER;
            var index = GetStreamIndexById(streamIdentifier);
            if (index < 0)
                return HR.E_FAIL;
            var unknown = ComServer.GetOrCreateComInterface(streams[index], in WellKnownGuids.IID_IMFAttributes);
            *(nint*)ppAttributes = unknown;
            return unknown == 0 ? HR.E_NOINTERFACE : HR.S_OK;
        }

        public int SetD3DManager(nint manager)
        {
            // CPU only implementation: frames arrive as CPU memory from the shared
            // frame buffer, accepting and ignoring the manager keeps the allocator
            // producing CPU lockable samples
            EventTrace.Info($"manager:{manager} (ignored, CPU only)");
            return HR.S_OK;
        }

        #endregion

        #region IMFSampleAllocatorControl

        public int SetDefaultAllocator(uint outputStreamId, nint allocator)
        {
            EventTrace.Info($"outputStreamId:{outputStreamId}");
            lock (gate)
            {
                var index = GetStreamIndexById(outputStreamId);
                if (index < 0)
                    return HR.E_FAIL;
                return streams[index].SetAllocator(allocator);
            }
        }

        public int GetAllocatorUsage(uint outputStreamId, nint inputStreamId, nint usage)
        {
            EventTrace.Info($"outputStreamId:{outputStreamId}");
            lock (gate)
            {
                var index = GetStreamIndexById(outputStreamId);
                if (index < 0)
                    return HR.E_FAIL;
                if (inputStreamId != 0)
                    *(uint*)inputStreamId = outputStreamId;
                if (usage != 0)
                    *(int*)usage = (int)MFSampleAllocatorUsage.MFSampleAllocatorUsage_UsesProvidedAllocator;
                return HR.S_OK;
            }
        }

        #endregion

        public int GetService(nint guidService, nint riid, nint ppvObject)
        {
            if (ppvObject != 0)
                *(nint*)ppvObject = 0;
            return HR.E_NOINTERFACE;
        }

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

        internal static PROPVARIANT CreateTimePropVariant(long time)
        {
            var value = default(PROPVARIANT);
            value.Anonymous.Anonymous.vt = VARENUM.VT_I8;
            value.Anonymous.Anonymous.Anonymous.hVal = time;
            return value;
        }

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
