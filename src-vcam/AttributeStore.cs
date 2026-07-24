#nullable enable
using Windows.Win32.Foundation;
using Windows.Win32.Media.MediaFoundation;
using Windows.Win32.System.Com.StructuredStorage;

using static Windows.Win32.PInvoke;

using HR = VL.Video.VirtualCamera.VCamSource.Interop.HR;

namespace VL.Video.VirtualCamera.VCamSource
{
    /// <summary>
    /// Wraps a real Media Foundation attribute store (MFCreateAttributes). The COM
    /// classes of the media source hold one instance each and forward their
    /// IMFAttributes implementation to it (composition, source generated COM does
    /// not support inheriting the implementation from a base class).
    /// </summary>
    internal sealed unsafe class AttributeStore : IDisposable
    {
        private IMFAttributes* attributes;

        public AttributeStore()
        {
            IMFAttributes* attributes = null;
            MFCreateAttributes(&attributes, 8).ThrowOnFailure();
            this.attributes = attributes;
        }

        public IMFAttributes* Pointer => attributes;

        // Typed helpers used by the media source's own initialization code

        public void SetUINT32(in Guid key, uint value)
        {
            fixed (Guid* keyPointer = &key)
                attributes->SetUINT32(keyPointer, value);
        }

        public void SetGUID(in Guid key, in Guid value)
        {
            fixed (Guid* keyPointer = &key)
            fixed (Guid* valuePointer = &value)
                attributes->SetGUID(keyPointer, valuePointer);
        }

        // Raw forwarding of the 30 IMFAttributes methods, HRESULTs pass through

        public int GetItem(nint guidKey, nint value)
        {
            try { attributes->GetItem((Guid*)guidKey, (PROPVARIANT*)value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetItemType(nint guidKey, nint type)
        {
            try { attributes->GetItemType((Guid*)guidKey, (MF_ATTRIBUTE_TYPE*)type); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int CompareItem(nint guidKey, nint value, nint result)
        {
            try { attributes->CompareItem((Guid*)guidKey, (PROPVARIANT*)value, (BOOL*)result); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int Compare(nint theirs, int matchType, nint result)
        {
            try { attributes->Compare((IMFAttributes*)theirs, (MF_ATTRIBUTES_MATCH_TYPE)matchType, (BOOL*)result); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetUINT32(nint guidKey, nint value)
        {
            try { attributes->GetUINT32((Guid*)guidKey, (uint*)value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetUINT64(nint guidKey, nint value)
        {
            try { attributes->GetUINT64((Guid*)guidKey, (ulong*)value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetDouble(nint guidKey, nint value)
        {
            try { attributes->GetDouble((Guid*)guidKey, (double*)value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetGUID(nint guidKey, nint value)
        {
            try { attributes->GetGUID((Guid*)guidKey, (Guid*)value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetStringLength(nint guidKey, nint length)
        {
            try { attributes->GetStringLength((Guid*)guidKey, (uint*)length); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetString(nint guidKey, nint value, uint size, nint length)
        {
            try { attributes->GetString((Guid*)guidKey, new PWSTR((char*)value), size, (uint*)length); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetAllocatedString(nint guidKey, nint value, nint length)
        {
            try { attributes->GetAllocatedString((Guid*)guidKey, (PWSTR*)value, (uint*)length); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetBlobSize(nint guidKey, nint size)
        {
            try { attributes->GetBlobSize((Guid*)guidKey, (uint*)size); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetBlob(nint guidKey, nint buffer, uint size, nint blobSize)
        {
            try { attributes->GetBlob((Guid*)guidKey, (byte*)buffer, size, (uint*)blobSize); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetAllocatedBlob(nint guidKey, nint buffer, nint size)
        {
            try { attributes->GetAllocatedBlob((Guid*)guidKey, (byte**)buffer, (uint*)size); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetUnknown(nint guidKey, nint riid, nint ppv)
        {
            try { attributes->GetUnknown((Guid*)guidKey, (Guid*)riid, (void**)ppv); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int SetItem(nint guidKey, nint value)
        {
            try { attributes->SetItem((Guid*)guidKey, (PROPVARIANT*)value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int DeleteItem(nint guidKey)
        {
            try { attributes->DeleteItem((Guid*)guidKey); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int DeleteAllItems()
        {
            try { attributes->DeleteAllItems(); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int SetUINT32(nint guidKey, uint value)
        {
            try { attributes->SetUINT32((Guid*)guidKey, value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int SetUINT64(nint guidKey, ulong value)
        {
            try { attributes->SetUINT64((Guid*)guidKey, value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int SetDouble(nint guidKey, double value)
        {
            try { attributes->SetDouble((Guid*)guidKey, value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int SetGUID(nint guidKey, nint value)
        {
            try { attributes->SetGUID((Guid*)guidKey, (Guid*)value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int SetString(nint guidKey, nint value)
        {
            try { attributes->SetString((Guid*)guidKey, new PCWSTR((char*)value)); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int SetBlob(nint guidKey, nint buffer, uint size)
        {
            try { attributes->SetBlob((Guid*)guidKey, (byte*)buffer, size); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int SetUnknown(nint guidKey, nint unknown)
        {
            try { attributes->SetUnknown((Guid*)guidKey, (Windows.Win32.System.Com.IUnknown*)unknown); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int LockStore()
        {
            try { attributes->LockStore(); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int UnlockStore()
        {
            try { attributes->UnlockStore(); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetCount(nint items)
        {
            try { attributes->GetCount((uint*)items); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int GetItemByIndex(uint index, nint guidKey, nint value)
        {
            try { attributes->GetItemByIndex(index, (Guid*)guidKey, (PROPVARIANT*)value); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public int CopyAllItems(nint destination)
        {
            try { attributes->CopyAllItems((IMFAttributes*)destination); return HR.S_OK; }
            catch (Exception e) { return e.HResult; }
        }

        public void Dispose()
        {
            var attributes = this.attributes;
            if (attributes is null)
                return;
            this.attributes = null;
            attributes->Release();
        }
    }
}
#nullable restore
