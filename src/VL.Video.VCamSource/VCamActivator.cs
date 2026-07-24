#nullable enable
using System.Runtime.InteropServices.Marshalling;
using VL.Video.VirtualCamera.VCamSource.Hosting;
using VL.Video.VirtualCamera.VCamSource.Interop;

using static Windows.Win32.PInvoke;

namespace VL.Video.VirtualCamera.VCamSource
{
    /// <summary>
    /// The COM class registered under the virtual camera CLSID. The Frame Server
    /// activates it and calls ActivateObject to obtain the media source.
    /// </summary>
    [GeneratedComClass]
    internal sealed unsafe partial class VCamActivator : IMFActivate
    {
        private readonly AttributeStore attributes = new();

        public VCamActivator()
        {
            EventTrace.Info("ctor");
            SetDefaultAttributes(attributes);
        }

        internal static void SetDefaultAttributes(AttributeStore store)
        {
            store.SetUINT32(MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, 1);
            store.SetGUID(MFT_TRANSFORM_CLSID_Attribute, ComServer.Clsid);
        }

        public int ActivateObject(nint riid, nint ppv)
        {
            try
            {
                if (ppv == 0)
                    return HR.E_POINTER;
                *(nint*)ppv = 0;

                var iid = *(Guid*)riid;
                EventTrace.Info($"iid:{iid:B}");
                if (iid == WellKnownGuids.IID_IMFMediaSourceEx ||
                    iid == WellKnownGuids.IID_IMFMediaSource ||
                    iid == WellKnownGuids.IID_IUnknown)
                {
                    var source = new MediaSource();
                    var unknown = ComServer.GetOrCreateComInterface(source, in iid);
                    if (unknown != 0)
                    {
                        *(nint*)ppv = unknown;
                        return HR.S_OK;
                    }
                }

                EventTrace.Info($"iid:{iid:B} => E_NOINTERFACE");
                return HR.E_NOINTERFACE;
            }
            catch (Exception e)
            {
                EventTrace.Error(e.ToString());
                return e.HResult;
            }
        }

        public int ShutdownObject()
        {
            EventTrace.Info();
            return HR.S_OK;
        }

        public int DetachObject()
        {
            EventTrace.Info();
            return HR.S_OK;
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
