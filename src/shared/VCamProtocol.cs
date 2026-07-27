#nullable enable
using System;
using System.IO;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Constants and the on disk layout of the shared frame buffer file used to move
    /// video frames from the vvvv process to the virtual camera media source, which
    /// runs inside the Windows Frame Server service and inside consuming apps.
    ///
    /// The file consists of a fixed size header followed by <see cref="SlotCount"/>
    /// frame slots. The writer publishes frames with a per slot sequence number
    /// (seqlock): the sequence is odd while the slot is being written and even once
    /// the slot content is complete. Readers copy a slot and re-check its sequence
    /// number to detect torn reads. No cross process kernel objects are needed, the
    /// reader simply polls on its own cadence (the Frame Server calls RequestSample).
    ///
    /// All multi byte fields are little endian, written and read on x64 Windows only.
    /// </summary>
    internal static class VCamProtocol
    {
        /// <summary>'VVCM' as little endian uint, identifies the file format.</summary>
        public const uint Magic = 0x4D435656;

        /// <summary>Protocol version, bump on any layout change.</summary>
        public const uint Version = 1;

        /// <summary>
        /// CLSID under which the media source COM class is registered (HKLM). The
        /// control side passes it to MFCreateVirtualCamera, the media source DLL
        /// registers it in DllRegisterServer. Must never change once shipped.
        /// </summary>
        public const string SourceClsid = "3522155e-17e0-4fd6-bf40-98a9dc8e53d1";

        /// <summary>Default friendly name of the virtual camera as shown to apps.</summary>
        public const string DefaultFriendlyName = "vvvv Virtual Camera";

        /// <summary>Default output width when no frame buffer file is present.</summary>
        public const int DefaultWidth = 1920;

        /// <summary>Default output height when no frame buffer file is present.</summary>
        public const int DefaultHeight = 1080;

        /// <summary>Default frame rate numerator when no frame buffer file is present.</summary>
        public const int DefaultFpsNumerator = 60;

        /// <summary>Default frame rate denominator when no frame buffer file is present.</summary>
        public const int DefaultFpsDenominator = 1;

        /// <summary>Number of frame slots in the ring. Three slots guarantee that the
        /// writer never overwrites the currently published slot before publishing a
        /// newer one.</summary>
        public const int SlotCount = 3;

        /// <summary>Reserved size of the header block at the start of the file.</summary>
        public const int HeaderSize = 4096;

        /// <summary>The only pixel format of version 1: 8 bit BGRA, top down rows.</summary>
        public const uint PixelFormatBgra8 = 1;

        /// <summary>Bytes per pixel of <see cref="PixelFormatBgra8"/>.</summary>
        public const int BytesPerPixel = 4;

        // Field offsets within the header. The slot sequence numbers (one long per
        // slot) start at OffsetSlotSequences and must stay inside HeaderSize.
        public const int OffsetMagic = 0;
        public const int OffsetVersion = 4;
        public const int OffsetWidth = 8;
        public const int OffsetHeight = 12;
        public const int OffsetFpsNumerator = 16;
        public const int OffsetFpsDenominator = 20;
        public const int OffsetPixelFormat = 24;
        public const int OffsetStrideInBytes = 28;
        public const int OffsetSlotCount = 32;
        public const int OffsetSlotSizeInBytes = 36;
        public const int OffsetWriterHeartbeatTicks = 40;
        public const int OffsetLatestSlot = 48;
        public const int OffsetFrameCounter = 56;
        public const int OffsetSlotSequences = 64;

        /// <summary>Upper bound accepted by the reader, guards against corrupt headers.</summary>
        public const int MaxSlotCount = 16;

        /// <summary>
        /// Requested sample allocator depth of the camera stream, placed after the
        /// maximum slot sequence region. Files written before this field existed
        /// carry a zero here; readers fall back to the default for any value
        /// outside the valid range, so the protocol version stays unchanged.
        /// </summary>
        public const int OffsetAllocatorSampleCount = OffsetSlotSequences + MaxSlotCount * 8;

        /// <summary>Default number of samples the stream's allocator provides.</summary>
        public const int DefaultAllocatorSampleCount = 4;

        /// <summary>Smallest allowed allocator depth (one in flight, one being filled).</summary>
        public const int MinAllocatorSampleCount = 2;

        /// <summary>Largest allowed allocator depth.</summary>
        public const int MaxAllocatorSampleCount = 16;

        /// <summary>Upper bound for width and height accepted by the reader.</summary>
        public const int MaxDimension = 16384;

        /// <summary>
        /// Directory holding the shared frame buffer file. ProgramData is used because
        /// it resolves to the same path for the user session and for the Frame Server
        /// service (Local Service, session 0).
        /// </summary>
        public static string DataDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "vvvv", "VirtualCamera");

        /// <summary>Full path of the shared frame buffer file of the single camera instance.</summary>
        public static string FramesFilePath => Path.Combine(DataDirectory, "vlvcam0.bin");
    }
}
#nullable restore
