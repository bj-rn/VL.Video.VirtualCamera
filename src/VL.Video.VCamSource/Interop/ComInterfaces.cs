#nullable enable
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace VL.Video.VirtualCamera.VCamSource.Interop
{
    // Hand declared COM server interfaces for the media source, implemented by the
    // classes in this project and exposed through .NET 8 source generated COM
    // (GeneratedComClass / StrategyBasedComWrappers), which works under NativeAOT.
    //
    // All methods are PreserveSig with the managed int return being the HRESULT and
    // every pointer parameter typed as nint, mirroring the raw vtable. IIDs and
    // vtable order are taken from the Windows SDK via the CsWin32 generated
    // metadata for the same interfaces.

    [GeneratedComInterface]
    [Guid("00000001-0000-0000-C000-000000000046")]
    internal partial interface IClassFactory
    {
        [PreserveSig] int CreateInstance(nint pUnkOuter, nint riid, nint ppvObject);
        [PreserveSig] int LockServer(int fLock);
    }

    [GeneratedComInterface]
    [Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3")]
    internal partial interface IMFAttributes
    {
        [PreserveSig] int GetItem(nint guidKey, nint value);
        [PreserveSig] int GetItemType(nint guidKey, nint type);
        [PreserveSig] int CompareItem(nint guidKey, nint value, nint result);
        [PreserveSig] int Compare(nint theirs, int matchType, nint result);
        [PreserveSig] int GetUINT32(nint guidKey, nint value);
        [PreserveSig] int GetUINT64(nint guidKey, nint value);
        [PreserveSig] int GetDouble(nint guidKey, nint value);
        [PreserveSig] int GetGUID(nint guidKey, nint value);
        [PreserveSig] int GetStringLength(nint guidKey, nint length);
        [PreserveSig] int GetString(nint guidKey, nint value, uint size, nint length);
        [PreserveSig] int GetAllocatedString(nint guidKey, nint value, nint length);
        [PreserveSig] int GetBlobSize(nint guidKey, nint size);
        [PreserveSig] int GetBlob(nint guidKey, nint buffer, uint size, nint blobSize);
        [PreserveSig] int GetAllocatedBlob(nint guidKey, nint buffer, nint size);
        [PreserveSig] int GetUnknown(nint guidKey, nint riid, nint ppv);
        [PreserveSig] int SetItem(nint guidKey, nint value);
        [PreserveSig] int DeleteItem(nint guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(nint guidKey, uint value);
        [PreserveSig] int SetUINT64(nint guidKey, ulong value);
        [PreserveSig] int SetDouble(nint guidKey, double value);
        [PreserveSig] int SetGUID(nint guidKey, nint value);
        [PreserveSig] int SetString(nint guidKey, nint value);
        [PreserveSig] int SetBlob(nint guidKey, nint buffer, uint size);
        [PreserveSig] int SetUnknown(nint guidKey, nint unknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(nint items);
        [PreserveSig] int GetItemByIndex(uint index, nint guidKey, nint value);
        [PreserveSig] int CopyAllItems(nint destination);
    }

    [GeneratedComInterface]
    [Guid("7FEE9E9A-4A89-47A6-899C-B6A53A70FB67")]
    internal partial interface IMFActivate : IMFAttributes
    {
        [PreserveSig] int ActivateObject(nint riid, nint ppv);
        [PreserveSig] int ShutdownObject();
        [PreserveSig] int DetachObject();
    }

    [GeneratedComInterface]
    [Guid("2CD0BD52-BCD5-4B89-B62C-EADC0C031E7D")]
    internal partial interface IMFMediaEventGenerator
    {
        [PreserveSig] int GetEvent(uint flags, nint ppEvent);
        [PreserveSig] int BeginGetEvent(nint callback, nint state);
        [PreserveSig] int EndGetEvent(nint result, nint ppEvent);
        [PreserveSig] int QueueEvent(uint mediaEventType, nint extendedType, int status, nint value);
    }

    [GeneratedComInterface]
    [Guid("279A808D-AEC7-40C8-9C6B-A6B492C78A66")]
    internal partial interface IMFMediaSource : IMFMediaEventGenerator
    {
        [PreserveSig] int GetCharacteristics(nint characteristics);
        [PreserveSig] int CreatePresentationDescriptor(nint ppPresentationDescriptor);
        [PreserveSig] int Start(nint presentationDescriptor, nint timeFormat, nint startPosition);
        [PreserveSig] int Stop();
        [PreserveSig] int Pause();
        [PreserveSig] int Shutdown();
    }

    [GeneratedComInterface]
    [Guid("3C9B2EB9-86D5-4514-A394-F56664F9F0D8")]
    internal partial interface IMFMediaSourceEx : IMFMediaSource
    {
        [PreserveSig] int GetSourceAttributes(nint ppAttributes);
        [PreserveSig] int GetStreamAttributes(uint streamIdentifier, nint ppAttributes);
        [PreserveSig] int SetD3DManager(nint manager);
    }

    [GeneratedComInterface]
    [Guid("D182108F-4EC6-443F-AA42-A71106EC825F")]
    internal partial interface IMFMediaStream : IMFMediaEventGenerator
    {
        [PreserveSig] int GetMediaSource(nint ppMediaSource);
        [PreserveSig] int GetStreamDescriptor(nint ppStreamDescriptor);
        [PreserveSig] int RequestSample(nint token);
    }

    [GeneratedComInterface]
    [Guid("C5BC37D6-75C7-46A1-A132-81B5F723C20F")]
    internal partial interface IMFMediaStream2 : IMFMediaStream
    {
        [PreserveSig] int SetStreamState(int state);
        [PreserveSig] int GetStreamState(nint state);
    }

    [GeneratedComInterface]
    [Guid("DA62B958-3A38-4A97-BD27-149C640C0771")]
    internal partial interface IMFSampleAllocatorControl
    {
        [PreserveSig] int SetDefaultAllocator(uint outputStreamId, nint allocator);
        [PreserveSig] int GetAllocatorUsage(uint outputStreamId, nint inputStreamId, nint usage);
    }

    [GeneratedComInterface]
    [Guid("FA993888-4383-415A-A930-DD472A8CF6F7")]
    internal partial interface IMFGetService
    {
        [PreserveSig] int GetService(nint guidService, nint riid, nint ppvObject);
    }

    [GeneratedComInterface]
    [Guid("28F54685-06FD-11D2-B27A-00A0C9223196")]
    internal partial interface IKsControl
    {
        [PreserveSig] int KsProperty(nint property, uint propertyLength, nint propertyData, uint dataLength, nint bytesReturned);
        [PreserveSig] int KsMethod(nint method, uint methodLength, nint methodData, uint dataLength, nint bytesReturned);
        [PreserveSig] int KsEvent(nint ksEvent, uint eventLength, nint eventData, uint dataLength, nint bytesReturned);
    }
}
#nullable restore
