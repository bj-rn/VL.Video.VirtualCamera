#nullable enable
using System;
using System.IO;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Constants and the layout of the shared frame buffer used to move video
    /// frames from the vvvv process to the virtual camera media source, which
    /// runs inside the Windows Frame Server service and inside consuming apps.
    ///
    /// Version 2 splits the buffer in two parts. A small fixed size FILE carries
    /// the configuration (size, frame rate, allocator depth), the writer
    /// heartbeat and the single writer exclusivity (FileShare.Read). The frame
    /// SLOTS and all runtime seqlock state live in a named pagefile backed
    /// SECTION, so publishing frames dirties no file system pages (no disk
    /// writeback, no SSD wear). The writer publishes frames with a per slot
    /// sequence number (seqlock): the sequence is odd while the slot is being
    /// written and even once the slot content is complete. Readers copy a slot
    /// and re-check its sequence number to detect torn reads. No cross process
    /// synchronization objects are needed, the reader simply polls on its own
    /// cadence (the Frame Server calls RequestSample).
    ///
    /// All multi byte fields are little endian, written and read on x64 Windows only.
    /// </summary>
    internal static class VCamProtocol
    {
        /// <summary>'VVCM' as little endian uint, identifies the file format.</summary>
        public const uint Magic = 0x4D435656;

        /// <summary>Protocol version, bump on any layout change. Version 2 moved
        /// the frame slots from the file into the pagefile backed section.</summary>
        public const uint Version = 2;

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

        /// <summary>Reserved size of the header block at the start of the file.
        /// Since version 2 this is also the TOTAL file size: the file holds only
        /// configuration, heartbeat and exclusivity, never frame data. The file
        /// is rewritten in place on configuration changes and never truncated or
        /// grown, so reader mappings can never block a writer (the
        /// ERROR_USER_MAPPED_FILE resize conflict of version 1 is gone).</summary>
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
        // Offsets 48..191 held the runtime ring state (latest slot, frame counter,
        // slot sequences) in version 1 and are reserved in version 2, where that
        // state lives in the frame section.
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

        // ---- Frame section (protocol version 2) -------------------------------
        //
        // In version 2 the frame slots and all runtime seqlock state live in a
        // named pagefile backed section instead of the file, so publishing frames
        // dirties no file system pages at all (no disk writeback, no SSD wear).
        // The section is CREATED by the media source: inside the Frame Server
        // service (Local Service, session 0) creating a Global\ object needs no
        // privilege, while the vvvv process in the user session merely OPENS it,
        // which is gated only by the section's DACL. The file keeps configuration,
        // writer heartbeat and single writer exclusivity.

        /// <summary>'VVCS' as little endian uint, identifies the frame section.
        /// Written LAST by the writer taking over the section, so readers reject
        /// freshly created zeroed memory until a writer initialized it.</summary>
        public const uint SectionMagic = 0x53435656;

        /// <summary>Layout version of the frame section, bump on any change.</summary>
        public const uint SectionVersion = 2;

        /// <summary>Reserved size of the section header before the first slot.</summary>
        public const int SectionHeaderSize = 4096;

        // Field offsets within the section header. The slot sequence numbers
        // (one long per slot, MaxSlotCount entries reserved) must stay inside
        // SectionHeaderSize.
        public const int SectionOffsetMagic = 0;
        public const int SectionOffsetVersion = 4;
        public const int SectionOffsetLatestSlot = 8;
        public const int SectionOffsetFrameCounter = 16;
        public const int SectionOffsetWriterGeneration = 24;
        public const int SectionOffsetSlotSequences = 32;

        /// <summary>Kernel namespace prefix of the production section. The global
        /// namespace makes the section visible across sessions (Frame Server in
        /// session 0, vvvv and consumers in the user session).</summary>
        public const string GlobalSectionPrefix = "Global\\";

        /// <summary>
        /// Environment variable that switches the section into the session local
        /// namespace for in process tests on machines where no Frame Server is
        /// involved (smoke test, Windows 10). Set to "1" to activate. Both the
        /// node and the media source honor it; never set it in production, a
        /// local section next to the real global one would serve black forever.
        /// </summary>
        public const string LocalSectionEnvironmentVariable = "VCAM_SECTION_LOCAL";

        /// <summary>
        /// Security descriptor of the frame section: Authenticated Users read and
        /// write (the vvvv node maps the section for writing), Everyone read,
        /// ALL APPLICATION PACKAGES read (AppContainer consumers like the Windows
        /// Camera app) and ALL RESTRICTED APPLICATION PACKAGES read (LPAC
        /// consumers like browser media hosts). Write access could be tightened
        /// to INTERACTIVE if needed; single writer exclusivity is enforced via
        /// the file, not the section DACL.
        /// </summary>
        public const string SectionSddl =
            "D:P(A;;GRGW;;;AU)(A;;GR;;;WD)(A;;GR;;;AC)(A;;GR;;;S-1-15-2-2)";

        /// <summary>
        /// Name of the frame section for the given output size. Everything that
        /// determines the section layout (version, dimensions) is part of the
        /// name, so a size change simply addresses a different section and stale
        /// consumers can never misinterpret the memory.
        /// </summary>
        /// <param name="width">Camera output width in pixels.</param>
        /// <param name="height">Camera output height in pixels.</param>
        /// <param name="prefix">Kernel namespace prefix, defaults to the global
        /// namespace. Tests pass an empty string for a session local section.</param>
        public static string SectionName(int width, int height, string prefix = GlobalSectionPrefix) =>
            $"{prefix}vvvv-vcam0-v2-{width}x{height}";

        /// <summary>Total size in bytes of the frame section for the given output size.</summary>
        public static long SectionSize(int width, int height) =>
            SectionHeaderSize + (long)SlotCount * width * BytesPerPixel * height;

        /// <summary>
        /// The kernel namespace prefix to use for the frame section: the global
        /// namespace in production, the session local namespace when
        /// <see cref="LocalSectionEnvironmentVariable"/> is set to "1".
        /// </summary>
        public static string ResolveSectionPrefix() =>
            Environment.GetEnvironmentVariable(LocalSectionEnvironmentVariable) == "1"
                ? "" : GlobalSectionPrefix;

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
