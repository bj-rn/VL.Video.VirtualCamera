#nullable enable
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using VL.Video.VirtualCamera.VCamSource.Interop;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.System.Memory;

using static Windows.Win32.PInvoke;

namespace VL.Video.VirtualCamera.VCamSource
{
    /// <summary>
    /// Creates the named pagefile backed frame section (see
    /// <see cref="VCamProtocol"/>). Every media source instance calls this after
    /// failing to open the section: inside the Frame Server service (Local
    /// Service, session 0) creating a Global object needs no privilege and
    /// succeeds, while unprivileged consumer processes are denied and simply
    /// keep retrying the open until the Frame Server instance created it.
    /// The section carries the shared DACL from <see cref="VCamProtocol.SectionSddl"/>
    /// so the vvvv node can map it for writing and sandboxed consumers
    /// (AppContainer, LPAC) can map it for reading.
    /// </summary>
    internal static unsafe class SectionFactory
    {
        private const uint SDDL_REVISION_1 = 1;
        private const int ERROR_ALREADY_EXISTS = 183;

        /// <summary>
        /// Tries to create (or open, when it already exists) the section under the
        /// given name with the protocol DACL. Returns the section handle, which
        /// the caller must keep alive as long as it wants the section to exist,
        /// or null when creation is not permitted from this process. Concurrent
        /// creation is idempotent: the kernel returns the existing object.
        /// </summary>
        /// <param name="name">Kernel object name including the namespace prefix.</param>
        /// <param name="size">Total section size in bytes.</param>
        public static SafeFileHandle? TryEnsureSection(string name, long size)
        {
            PSECURITY_DESCRIPTOR descriptor = default;
            fixed (char* sddlPointer = VCamProtocol.SectionSddl)
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptor(
                        sddlPointer, SDDL_REVISION_1, &descriptor, null))
                {
                    EventTrace.Error($"section sddl rejected, error:{Marshal.GetLastPInvokeError()}");
                    return null;
                }
            }
            try
            {
                var attributes = new SECURITY_ATTRIBUTES
                {
                    nLength = (uint)sizeof(SECURITY_ATTRIBUTES),
                    lpSecurityDescriptor = descriptor.Value,
                    bInheritHandle = false,
                };
                fixed (char* namePointer = name)
                {
                    // INVALID_HANDLE_VALUE backs the section with the pagefile
                    var handle = CreateFileMapping(new HANDLE(-1), &attributes,
                        PAGE_PROTECTION_FLAGS.PAGE_READWRITE,
                        (uint)((ulong)size >> 32), (uint)((ulong)size & 0xFFFFFFFF), namePointer);
                    var error = Marshal.GetLastPInvokeError();
                    if (handle.IsNull)
                    {
                        // Expected in unprivileged consumer processes trying to
                        // create in the global namespace (access denied or
                        // privilege not held); the Frame Server instance creates
                        // the section and consumers open it
                        EventTrace.Info($"section create '{name}' denied, error:{error}");
                        return null;
                    }
                    EventTrace.Info(error == ERROR_ALREADY_EXISTS
                        ? $"section '{name}' opened (already existed)"
                        : $"section '{name}' created, size:{size}");
                    return new SafeFileHandle((nint)handle.Value, ownsHandle: true);
                }
            }
            finally
            {
                LocalFree(new HLOCAL((nint)descriptor.Value));
            }
        }
    }
}
#nullable restore
