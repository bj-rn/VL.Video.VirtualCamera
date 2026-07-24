#nullable enable
using System.Runtime.CompilerServices;

using static Windows.Win32.PInvoke;

namespace VL.Video.VirtualCamera.VCamSource.Interop
{
    /// <summary>
    /// Minimal ETW string tracing, the only practical way to see what the media
    /// source does inside the Frame Server service and consuming apps. View live
    /// with WpfTraceSpy (ETW provider tab) using <see cref="ProviderId"/>.
    /// </summary>
    internal static unsafe class EventTrace
    {
        public static readonly Guid ProviderId = new("dbf3c3f5-dde5-49ae-8823-f494bb338d28");

        private const byte LevelError = 2;
        private const byte LevelInformational = 4;

        private static readonly ulong regHandle = Register();

        private static ulong Register()
        {
            EventRegister(in ProviderId, default, null, out var handle);
            return handle;
        }

        public static void Info(string? text = null,
            [CallerMemberName] string? memberName = null,
            [CallerFilePath] string? filePath = null)
            => Write(LevelInformational, text, memberName, filePath);

        public static void Error(string? text = null,
            [CallerMemberName] string? memberName = null,
            [CallerFilePath] string? filePath = null)
            => Write(LevelError, text, memberName, filePath);

        private static void Write(byte level, string? text, string? memberName, string? filePath)
        {
            var typeName = filePath is null ? null : Path.GetFileNameWithoutExtension(filePath);
            var message = $"[{Environment.CurrentManagedThreadId}]{typeName}::{memberName}:{text}";
            EventWriteString(new Windows.Win32.System.Diagnostics.Etw.REGHANDLE((long)regHandle), level, 0, message);
        }
    }
}
#nullable restore
