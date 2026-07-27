#nullable enable
namespace VL.Video.VirtualCamera.VCamSource.Interop
{
    /// <summary>HRESULT values used by the media source.</summary>
    internal static class HR
    {
        public const int S_OK = 0;
        public const int S_FALSE = 1;
        public const int E_NOTIMPL = unchecked((int)0x80004001);
        public const int E_NOINTERFACE = unchecked((int)0x80004002);
        public const int E_POINTER = unchecked((int)0x80004003);
        public const int E_FAIL = unchecked((int)0x80004005);
        public const int E_ACCESSDENIED = unchecked((int)0x80070005);
        public const int E_INVALIDARG = unchecked((int)0x80070057);
        public const int CLASS_E_NOAGGREGATION = unchecked((int)0x80040110);
        public const int CLASS_E_CLASSNOTAVAILABLE = unchecked((int)0x80040111);
        /// <summary>HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND), expected by IKsControl callers.</summary>
        public const int ERROR_SET_NOT_FOUND = unchecked((int)0x80070492);

        public static readonly int MF_E_SHUTDOWN = Windows.Win32.Foundation.HRESULT.MF_E_SHUTDOWN.Value;
        public static readonly int MF_E_INVALID_STATE_TRANSITION = Windows.Win32.Foundation.HRESULT.MF_E_INVALID_STATE_TRANSITION.Value;
        public static readonly int MF_E_MEDIA_SOURCE_WRONGSTATE = Windows.Win32.Foundation.HRESULT.MF_E_MEDIA_SOURCE_WRONGSTATE.Value;
    }
}
#nullable restore
