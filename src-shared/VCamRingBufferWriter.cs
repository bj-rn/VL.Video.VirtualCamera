#nullable enable
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Writer side of the shared frame buffer, used by the vvvv process. Creates the
    /// file, writes the header once and then publishes BGRA frames into the slot ring
    /// using the seqlock protocol described in <see cref="VCamProtocol"/>.
    ///
    /// The file is opened with FileShare.Read so a second writer (a second vvvv
    /// instance) fails with an IOException while readers can always attach.
    /// </summary>
    internal sealed unsafe class VCamRingBufferWriter : IDisposable
    {
        private readonly MemoryMappedFile file;
        private readonly MemoryMappedViewAccessor accessor;
        private readonly byte* basePointer;
        private long frameCounter;
        private int currentSlot = -1;
        private int nextSlot;
        private bool disposed;

        public int Width { get; }
        public int Height { get; }
        public int FpsNumerator { get; }
        public int FpsDenominator { get; }
        public int StrideInBytes { get; }
        public int SlotSizeInBytes { get; }

        private VCamRingBufferWriter(MemoryMappedFile file, MemoryMappedViewAccessor accessor,
            int width, int height, int fpsNumerator, int fpsDenominator)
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

            WriteHeader();
        }

        /// <summary>
        /// Creates the frame buffer file and writes its header. Width and height are
        /// clamped to even values (required by NV12 conversion later in the pipeline).
        /// Throws IOException when the file is already in use by another writer.
        /// </summary>
        /// <param name="width">Camera output width in pixels.</param>
        /// <param name="height">Camera output height in pixels.</param>
        /// <param name="fpsNumerator">Frame rate numerator.</param>
        /// <param name="fpsDenominator">Frame rate denominator.</param>
        /// <param name="path">Override of the file path, used by tests. Defaults to
        /// <see cref="VCamProtocol.FramesFilePath"/>.</param>
        public static VCamRingBufferWriter Create(int width, int height,
            int fpsNumerator, int fpsDenominator, string? path = null)
        {
            width = Math.Clamp(width & ~1, 2, VCamProtocol.MaxDimension);
            height = Math.Clamp(height & ~1, 2, VCamProtocol.MaxDimension);
            if (fpsNumerator <= 0)
                fpsNumerator = VCamProtocol.DefaultFpsNumerator;
            if (fpsDenominator <= 0)
                fpsDenominator = VCamProtocol.DefaultFpsDenominator;

            path ??= VCamProtocol.FramesFilePath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var slotSize = width * VCamProtocol.BytesPerPixel * height;
            var totalSize = VCamProtocol.HeaderSize + (long)VCamProtocol.SlotCount * slotSize;

            var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            try
            {
                TryGrantEveryoneReadAccess(stream);
                stream.SetLength(totalSize);
                var file = MemoryMappedFile.CreateFromFile(stream, mapName: null, capacity: totalSize,
                    MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
                var accessor = file.CreateViewAccessor(0, totalSize, MemoryMappedFileAccess.ReadWrite);
                return new VCamRingBufferWriter(file, accessor, width, height, fpsNumerator, fpsDenominator);
            }
            catch
            {
                stream.Dispose();
                throw;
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

        private void WriteHeader()
        {
            var p = basePointer;
            *(uint*)(p + VCamProtocol.OffsetVersion) = VCamProtocol.Version;
            *(int*)(p + VCamProtocol.OffsetWidth) = Width;
            *(int*)(p + VCamProtocol.OffsetHeight) = Height;
            *(int*)(p + VCamProtocol.OffsetFpsNumerator) = FpsNumerator;
            *(int*)(p + VCamProtocol.OffsetFpsDenominator) = FpsDenominator;
            *(uint*)(p + VCamProtocol.OffsetPixelFormat) = VCamProtocol.PixelFormatBgra8;
            *(int*)(p + VCamProtocol.OffsetStrideInBytes) = StrideInBytes;
            *(int*)(p + VCamProtocol.OffsetSlotCount) = VCamProtocol.SlotCount;
            *(int*)(p + VCamProtocol.OffsetSlotSizeInBytes) = SlotSizeInBytes;
            Volatile.Write(ref *(long*)(p + VCamProtocol.OffsetWriterHeartbeatTicks), DateTime.UtcNow.Ticks);
            Volatile.Write(ref *(int*)(p + VCamProtocol.OffsetLatestSlot), -1);
            Volatile.Write(ref *(long*)(p + VCamProtocol.OffsetFrameCounter), 0);
            // Slot sequences start at zero (fresh file), publish the magic last so a
            // reader that opens a half initialized file rejects it.
            Volatile.Write(ref *(uint*)(p + VCamProtocol.OffsetMagic), VCamProtocol.Magic);
        }

        /// <summary>
        /// Starts writing the next frame. Returns the destination span of exactly
        /// <see cref="SlotSizeInBytes"/> bytes (BGRA, top down, no row padding).
        /// Must be paired with <see cref="EndWriteSlot"/>.
        /// </summary>
        public Span<byte> BeginWriteSlot()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (currentSlot >= 0)
                throw new InvalidOperationException("BeginWriteSlot called twice without EndWriteSlot.");

            var published = Volatile.Read(ref *(int*)(basePointer + VCamProtocol.OffsetLatestSlot));
            var slot = nextSlot;
            if (slot == published)
                slot = (slot + 1) % VCamProtocol.SlotCount;
            currentSlot = slot;

            // Mark the slot as being written (odd sequence)
            ref var sequence = ref *(long*)(basePointer + VCamProtocol.OffsetSlotSequences + slot * sizeof(long));
            Volatile.Write(ref sequence, Volatile.Read(ref sequence) + 1);

            return new Span<byte>(SlotPointer(slot), SlotSizeInBytes);
        }

        /// <summary>
        /// Completes the frame started with <see cref="BeginWriteSlot"/> and publishes
        /// it as the latest slot.
        /// </summary>
        public void EndWriteSlot()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var slot = currentSlot;
            if (slot < 0)
                throw new InvalidOperationException("EndWriteSlot called without BeginWriteSlot.");
            currentSlot = -1;

            ref var sequence = ref *(long*)(basePointer + VCamProtocol.OffsetSlotSequences + slot * sizeof(long));
            Volatile.Write(ref sequence, Volatile.Read(ref sequence) + 1);

            Volatile.Write(ref *(int*)(basePointer + VCamProtocol.OffsetLatestSlot), slot);
            frameCounter++;
            Volatile.Write(ref *(long*)(basePointer + VCamProtocol.OffsetFrameCounter), frameCounter);
            Heartbeat();

            nextSlot = (slot + 1) % VCamProtocol.SlotCount;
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

        private byte* SlotPointer(int slot) =>
            basePointer + VCamProtocol.HeaderSize + (long)slot * SlotSizeInBytes;

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            accessor.Dispose();
            file.Dispose();
        }
    }
}
#nullable restore
