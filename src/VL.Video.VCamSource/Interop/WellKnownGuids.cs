#nullable enable
namespace VL.Video.VirtualCamera.VCamSource.Interop
{
    /// <summary>GUIDs that CsWin32 does not expose as plain constants.</summary>
    internal static class WellKnownGuids
    {
        public static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
        public static readonly Guid IID_IClassFactory = new("00000001-0000-0000-C000-000000000046");
        public static readonly Guid IID_IMFAttributes = new("2CD2D921-C447-44A7-A13C-4ADABFC247E3");
        public static readonly Guid IID_IMFMediaSource = new("279A808D-AEC7-40C8-9C6B-A6B492C78A66");
        public static readonly Guid IID_IMFMediaSourceEx = new("3C9B2EB9-86D5-4514-A394-F56664F9F0D8");

        /// <summary>Pin category for video capture streams (ksmedia.h).</summary>
        public static readonly Guid PINNAME_VIDEO_CAPTURE = new("FB6C4281-0353-11D1-905F-0000C0CC16BA");
    }
}
#nullable restore
