#nullable enable
using System.Runtime.Versioning;
using Windows.Win32.Media.MediaFoundation;

using static Windows.Win32.PInvoke;

namespace VL.Video.VirtualCamera.MF
{
    /// <summary>
    /// Thin wrapper around the Windows 11 virtual camera API. Creates and starts the
    /// camera backed by the registered media source CLSID and removes it on dispose
    /// so the device disappears from the system.
    /// </summary>
    [SupportedOSPlatform("windows10.0.22000")]
    internal sealed unsafe class VirtualCameraHost : IDisposable
    {
        private IMFVirtualCamera* camera;

        private VirtualCameraHost(IMFVirtualCamera* camera)
        {
            this.camera = camera;
        }

        /// <summary>
        /// Calls MFCreateVirtualCamera with the media source CLSID and starts the
        /// camera. Throws on failure, including E_ACCESSDENIED when the registered
        /// DLL is not readable by the Frame Server service.
        /// </summary>
        public static VirtualCameraHost Create(string friendlyName)
        {
            IMFVirtualCamera* camera;
            MFCreateVirtualCamera(
                MFVirtualCameraType.MFVirtualCameraType_SoftwareCameraSource,
                MFVirtualCameraLifetime.MFVirtualCameraLifetime_Session,
                MFVirtualCameraAccess.MFVirtualCameraAccess_CurrentUser,
                friendlyName,
                $"{{{VCamProtocol.SourceClsid}}}",
                categories: default,
                &camera).ThrowOnFailure();

            var host = new VirtualCameraHost(camera);
            try
            {
                camera->Start(null);
                return host;
            }
            catch
            {
                host.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            var camera = this.camera;
            if (camera is null)
                return;
            this.camera = null;

            try
            {
                // Remove (not just Stop) so the camera disappears from the device list
                camera->Remove();
            }
            catch
            {
                // The camera might already be gone (session ended, service restart)
            }
            finally
            {
                camera->Release();
            }
        }
    }
}
#nullable restore
