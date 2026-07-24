#nullable enable
using System.Runtime.InteropServices.Marshalling;
using VL.Video.VirtualCamera.VCamSource.Interop;

namespace VL.Video.VirtualCamera.VCamSource.Hosting
{
    /// <summary>Standard COM class factory producing the media source activator.</summary>
    [GeneratedComClass]
    internal sealed unsafe partial class ClassFactory : IClassFactory
    {
        public int CreateInstance(nint pUnkOuter, nint riid, nint ppvObject)
        {
            try
            {
                if (ppvObject == 0)
                    return HR.E_POINTER;
                *(nint*)ppvObject = 0;
                if (pUnkOuter != 0)
                    return HR.CLASS_E_NOAGGREGATION;

                EventTrace.Info($"iid:{*(Guid*)riid:B}");
                var unknown = ComServer.GetOrCreateComInterface(new VCamActivator(), in *(Guid*)riid);
                *(nint*)ppvObject = unknown;
                return unknown == 0 ? HR.E_NOINTERFACE : HR.S_OK;
            }
            catch (Exception e)
            {
                EventTrace.Error(e.ToString());
                return e.HResult;
            }
        }

        public int LockServer(int fLock) => HR.S_OK;
    }
}
#nullable restore
