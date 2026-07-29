#nullable enable
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Writer side of the shared frame buffer, used by the vvvv process. Owns the
    /// small configuration file (see <see cref="VCamProtocol"/>): opens or creates
    /// it, rewrites the header in place and refreshes the writer heartbeat. The
    /// file is opened with FileShare.Read so a second writer (a second vvvv
    /// instance) fails with a sharing violation while readers can always attach.
    ///
    /// The frames themselves go into the pagefile backed section created by the
    /// media source. The section appears when the camera pipeline activates the
    /// source, so <see cref="TryAttachSection"/> is retried until it succeeds;
    /// frames arriving earlier are dropped by the caller.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed unsafe class VCamRingBufferWriter : IDisposable
    {
        private readonly MemoryMappedFile file;
        private readonly MemoryMappedViewAccessor accessor;
        private readonly byte* basePointer;
        private VCamFrameSection? section;
        private bool disposed;

        public int Width { get; }
        public int Height { get; }
        public int FpsNumerator { get; }
        public int FpsDenominator { get; }
        public int StrideInBytes { get; }
        public int SlotSizeInBytes { get; }
        public int AllocatorSampleCount { get; }

        /// <summary>Name of the frame section this writer attaches to, derived from
        /// the output size (and the local test mode environment variable).</summary>
        public string SectionName { get; }

        private VCamRingBufferWriter(MemoryMappedFile file, MemoryMappedViewAccessor accessor,
            int width, int height, int fpsNumerator, int fpsDenominator, int allocatorSampleCount,
            string sectionName)
        {
            this.file = file;
            this.accessor = accessor;

            byte* pointer = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            basePointer = pointer;

            Width = width;
            Height = height;
            FpsNumerator = fpsNumerator;
            FpsDenominator = fpsDenominator;
            StrideInBytes = width * VCamProtocol.BytesPerPixel;
            SlotSizeInBytes = StrideInBytes * height;
            AllocatorSampleCount = allocatorSampleCount;
            SectionName = sectionName;

            WriteHeader();
        }

        /// <summary>
        /// Opens or creates the configuration file and rewrites its header in place
        /// with the requested format (magic cleared first, published last, so a
        /// reader never sees a half written header as valid). The file has a fixed
        /// size and is never truncated, reader mappings can never block this.
        /// Width and height are clamped to even values (required by NV12 conversion
        /// later in the pipeline). Throws IOException with ERROR_SHARING_VIOLATION
        /// when another writer holds the file.
        /// </summary>
        /// <param name="width">Camera output width in pixels.</param>
        /// <param name="height">Camera output height in pixels.</param>
        /// <param name="fpsNumerator">Frame rate numerator.</param>
        /// <param name="fpsDenominator">Frame rate denominator.</param>
        /// <param name="path">Override of the file path, used by tests. Defaults to
        /// <see cref="VCamProtocol.FramesFilePath"/>.</param>
        /// <param name="allocatorSampleCount">Requested sample allocator depth of the
        /// camera stream, clamped to the protocol range.</param>
        /// <param name="sectionName">Override of the frame section name, used by
        /// tests. Defaults to the protocol name for the clamped output size.</param>
        public static VCamRingBufferWriter Create(int width, int height,
            int fpsNumerator, int fpsDenominator, string? path = null,
            int allocatorSampleCount = VCamProtocol.DefaultAllocatorSampleCount,
            string? sectionName = null)
        {
            width = Math.Clamp(width & ~1, 2, VCamProtocol.MaxDimension);
            height = Math.Clamp(height & ~1, 2, VCamProtocol.MaxDimension);
            if (fpsNumerator <= 0)
                fpsNumerator = VCamProtocol.DefaultFpsNumerator;
            if (fpsDenominator <= 0)
                fpsDenominator = VCamProtocol.DefaultFpsDenominator;
            allocatorSampleCount = Math.Clamp(allocatorSampleCount,
                VCamProtocol.MinAllocatorSampleCount, VCamProtocol.MaxAllocatorSampleCount);

            path ??= VCamProtocol.FramesFilePath;
            sectionName ??= VCamProtocol.SectionName(width, height, VCamProtocol.ResolveSectionPrefix());
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            // Reuse a file of the fixed version 2 size in place; recreate anything
            // else (no file, or a version 1 file that still contains frame slots).
            // Recreating truncates, which fails with ERROR_USER_MAPPED_FILE while
            // stale version 1 readers hold mappings; that can only happen once, on
            // the upgrade, and resolves when those readers notice the stale
            // heartbeat.
            var mode = FileMode.Create;
            try
            {
                if (new FileInfo(path).Length == VCamProtocol.HeaderSize)
                    mode = FileMode.Open;
            }
            catch (FileNotFoundException)
            {
            }

            var stream = new FileStream(path, mode, FileAccess.ReadWrite, FileShare.Read);
            try
            {
                TryGrantEveryoneReadAccess(stream);
                TryMarkTemporary(path);
                stream.SetLength(VCamProtocol.HeaderSize);
                var file = MemoryMappedFile.CreateFromFile(stream, mapName: null,
                    capacity: VCamProtocol.HeaderSize,
                    MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
                var accessor = file.CreateViewAccessor(0, VCamProtocol.HeaderSize,
                    MemoryMappedFileAccess.ReadWrite);
                return new VCamRingBufferWriter(file, accessor, width, height,
                    fpsNumerator, fpsDenominator, allocatorSampleCount, sectionName);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Marks the configuration file temporary, which tells the system to avoid
        /// writing its pages to disk while memory suffices. Since version 2 only
        /// the heartbeat page is dirtied, so this is a minor optimization.
        /// Best effort only.
        /// </summary>
        private static void TryMarkTemporary(string path)
        {
            try
            {
                File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Temporary);
            }
            catch (Exception)
            {
                // Best effort only
            }
        }

        /// <summary>
        /// Grants read access to Everyone so the Frame Server service (Local Service)
        /// and consuming apps can open the file. Failure is not fatal, the inherited
        /// ACL of ProgramData usually suffices.
        /// </summary>
        private static void TryGrantEveryoneReadAccess(FileStream stream)
        {
            if (!OperatingSystem.IsWindows())
                return;
            try
            {
                var security = stream.GetAccessControl();
                security.AddAccessRule(new FileSystemAccessRule(
                    new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                    FileSystemRights.Read, AccessControlType.Allow));
                stream.SetAccessControl(security);
            }
            catch (Exception)
            {
                // Best effort only
            }
        }

        /// <summary>
        /// Rewrites the header in place. The magic is cleared first and published
        /// last, so a reader that samples the header mid rewrite rejects it and
        /// retries instead of acting on a half written configuration.
        /// </summary>
        private void WriteHeader()
        {
            var p = basePointer;
            Volatile.Write(ref *(uint*)(p + VCamProtocol.OffsetMagic), 0);
            *(uint*)(p + VCamProtocol.OffsetVersion) = VCamProtocol.Version;
            *(int*)(p + VCamProtocol.OffsetWidth) = Width;
            *(int*)(p + VCamProtocol.OffsetHeight) = Height;
            *(int*)(p + VCamProtocol.OffsetFpsNumerator) = FpsNumerator;
            *(int*)(p + VCamProtocol.OffsetFpsDenominator) = FpsDenominator;
            *(uint*)(p + VCamProtocol.OffsetPixelFormat) = VCamProtocol.PixelFormatBgra8;
            *(int*)(p + VCamProtocol.OffsetStrideInBytes) = StrideInBytes;
            *(int*)(p + VCamProtocol.OffsetSlotCount) = VCamProtocol.SlotCount;
            *(int*)(p + VCamProtocol.OffsetSlotSizeInBytes) = SlotSizeInBytes;
            *(int*)(p + VCamProtocol.OffsetAllocatorSampleCount) = AllocatorSampleCount;
            Volatile.Write(ref *(long*)(p + VCamProtocol.OffsetWriterHeartbeatTicks), DateTime.UtcNow.Ticks);
            Volatile.Write(ref *(uint*)(p + VCamProtocol.OffsetMagic), VCamProtocol.Magic);
        }

        /// <summary>True once the frame section is attached and frames can be written.</summary>
        public bool SectionAttached => section is not null;

        /// <summary>
        /// Tries to attach to the frame section created by the media source. The
        /// section appears when the camera pipeline activates the source, so this
        /// is retried until it succeeds; returns true once attached. On attach the
        /// section is taken over as the writer (see
        /// <see cref="VCamFrameSection.AttachAsWriter"/>).
        /// </summary>
        public bool TryAttachSection()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (section is not null)
                return true;

            var opened = VCamFrameSection.TryOpen(SectionName, Width, Height, writable: true);
            if (opened is null)
                return false;
            try
            {
                opened.AttachAsWriter();
            }
            catch
            {
                opened.Dispose();
                throw;
            }
            section = opened;
            return true;
        }

        /// <summary>
        /// Starts writing the next frame into the attached section. Returns the
        /// destination span of exactly <see cref="SlotSizeInBytes"/> bytes (BGRA,
        /// top down, no row padding). Must be paired with <see cref="EndWriteSlot"/>.
        /// Throws InvalidOperationException when the section is not attached yet,
        /// check <see cref="SectionAttached"/> first.
        /// </summary>
        public Span<byte> BeginWriteSlot()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var section = this.section
                ?? throw new InvalidOperationException("The frame section is not attached yet.");
            return section.BeginWriteSlot();
        }

        /// <summary>
        /// Completes the frame started with <see cref="BeginWriteSlot"/> and
        /// publishes it as the latest slot.
        /// </summary>
        public void EndWriteSlot()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var section = this.section
                ?? throw new InvalidOperationException("The frame section is not attached yet.");
            section.EndWriteSlot();
            Heartbeat();
        }

        /// <summary>
        /// Refreshes the writer heartbeat. Called once per app frame by the node, also
        /// when no new video frame arrived, so the media source keeps showing the last
        /// frame while the vvvv process is alive and only falls back to black once the
        /// writer is gone.
        /// </summary>
        public void Heartbeat()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Volatile.Write(ref *(long*)(basePointer + VCamProtocol.OffsetWriterHeartbeatTicks), DateTime.UtcNow.Ticks);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            section?.Dispose();
            section = null;
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            accessor.Dispose();
            file.Dispose();
        }
    }
}
#nullable restore
