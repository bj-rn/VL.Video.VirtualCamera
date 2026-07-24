#nullable enable
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.Win32;
using VL.Video.VirtualCamera.VCamSource.Interop;
using Windows.Win32.Foundation;

using static Windows.Win32.PInvoke;

namespace VL.Video.VirtualCamera.VCamSource.Hosting
{
    /// <summary>
    /// The COM in process server: exported entry points for regsvr32 and COM
    /// activation (DllRegisterServer, DllUnregisterServer, DllGetClassObject,
    /// DllCanUnloadNow), registry helpers and the shared ComWrappers instance.
    /// The exports only exist in the NativeAOT published DLL.
    /// </summary>
    internal static unsafe class ComServer
    {
        private static readonly StrategyBasedComWrappers comWrappers = new();

        public static readonly Guid Clsid = new(VCamProtocol.SourceClsid);

        /// <summary>
        /// Creates (or reuses) the COM callable wrapper for a managed object and
        /// returns the pointer for the requested interface, or zero when the object
        /// does not implement it. The caller owns the returned reference.
        /// </summary>
        public static nint GetOrCreateComInterface(object instance, in Guid iid)
        {
            var unknown = comWrappers.GetOrCreateComInterfaceForObject(instance, CreateComInterfaceFlags.None);
            try
            {
                return Marshal.QueryInterface(unknown, in iid, out var requested) == HR.S_OK ? requested : 0;
            }
            finally
            {
                Marshal.Release(unknown);
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "DllRegisterServer")]
        public static int DllRegisterServer()
        {
            try
            {
                Register();
                return HR.S_OK;
            }
            catch (UnauthorizedAccessException)
            {
                return HR.E_ACCESSDENIED;
            }
            catch (Exception e)
            {
                EventTrace.Error(e.ToString());
                return e.HResult;
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "DllUnregisterServer")]
        public static int DllUnregisterServer()
        {
            try
            {
                Unregister();
                return HR.S_OK;
            }
            catch (UnauthorizedAccessException)
            {
                return HR.E_ACCESSDENIED;
            }
            catch (Exception e)
            {
                EventTrace.Error(e.ToString());
                return e.HResult;
            }
        }

        [UnmanagedCallersOnly(EntryPoint = "DllCanUnloadNow")]
        public static int DllCanUnloadNow() => HR.S_FALSE;

        [UnmanagedCallersOnly(EntryPoint = "DllGetClassObject")]
        public static int DllGetClassObject(nint rclsid, nint riid, nint ppv)
        {
            try
            {
                if (ppv == 0)
                    return HR.E_POINTER;
                *(nint*)ppv = 0;

                var clsid = *(Guid*)rclsid;
                EventTrace.Info($"clsid:{clsid:B} iid:{*(Guid*)riid:B}");
                if (clsid != Clsid)
                    return HR.CLASS_E_CLASSNOTAVAILABLE;

                var unknown = GetOrCreateComInterface(new ClassFactory(), in *(Guid*)riid);
                *(nint*)ppv = unknown;
                return unknown == 0 ? HR.E_NOINTERFACE : HR.S_OK;
            }
            catch (Exception e)
            {
                EventTrace.Error(e.ToString());
                return e.HResult;
            }
        }

        private static void Register()
        {
            var path = GetDllPath();
            EventTrace.Info($"path:{path}");
            using var key = Registry.LocalMachine.CreateSubKey(
                $"SOFTWARE\\Classes\\CLSID\\{Clsid:B}\\InprocServer32");
            key.SetValue(null, path);
            key.SetValue("ThreadingModel", "Both");
        }

        private static void Unregister()
        {
            using var key = Registry.LocalMachine.OpenSubKey("SOFTWARE\\Classes\\CLSID", writable: true);
            key?.DeleteSubKeyTree(Clsid.ToString("B"), throwOnMissingSubKey: false);
        }

        /// <summary>
        /// Full path of this DLL, resolved from a function pointer inside the module
        /// (Assembly.Location is empty under NativeAOT).
        /// </summary>
        private static string GetDllPath()
        {
            const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
            const uint GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS = 0x00000004;

            delegate* unmanaged<int> functionInThisModule = &DllCanUnloadNow;
            HMODULE module;
            if (!GetModuleHandleEx(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                new PCWSTR((char*)functionInThisModule), &module))
            {
                throw new InvalidOperationException("GetModuleHandleEx failed.");
            }

            var buffer = stackalloc char[260];
            var length = GetModuleFileName(module, new PWSTR(buffer), 260);
            if (length == 0)
                throw new InvalidOperationException("GetModuleFileName failed.");
            return new string(buffer, 0, (int)length);
        }
    }
}
#nullable restore
