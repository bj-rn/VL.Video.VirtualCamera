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
    /// Writer side of the shared frame buffer, used by the vvvv process. Opens or
    /// creates the file, initializes the header and then publishes BGRA frames into
    /// the slot ring using the seqlock protocol described in <see cref="VCamProtocol"/>.
    ///
    /// A file whose header matches the requested format is reused in place without
    /// truncation, so reader mappings from a previous writer generation survive and
    /// recover instantly; recreation (format change) requires all readers to have
    /// released their mappings first. The file is opened with FileShare.Read so a
    /// second writer (a second vvvv instance) fails with a sharing violation while
    /// readers can always attach.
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
        public int AllocatorSampleCount { get; }

        private VCamRingBufferWriter(MemoryMappedFile file, MemoryMappedViewAccessor accessor,
            int width, int height, int fpsNumerator, int fpsDenominator, int allocatorSampleCount,
            bool reuseExistingFile)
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

            if (reuseExistingFile)
                ReinitializeHeader();
            else
                WriteHeader();
        }

        /// <summary>
        /// Opens or creates the frame buffer file. When a file with a matching header
        /// (same size and format) already exists it is reused in place WITHOUT
        /// truncation, so readers that still hold a mapping from a previous writer
        /// generation stay attached and recover instantly. Only when no reusable file
        /// exists is the file recreated, which requires that no process holds a
        /// mapping anymore (truncating a user mapped file fails with
        /// ERROR_USER_MAPPED_FILE until all readers released it).
        /// Width and height are clamped to even values (required by NV12 conversion
        /// later in the pipeline). Throws IOException with ERROR_SHARING_VIOLATION
        /// when another writer holds the file and with ERROR_USER_MAPPED_FILE when
        /// recreation is blocked by reader mappings.
        /// </summary>
        /// <param name="width">Camera output width in pixels.</param>
        /// <param name="height">Camera output height in pixels.</param>
        /// <param name="fpsNumerator">Frame rate numerator.</param>
        /// <param name="fpsDenominator">Frame rate denominator.</param>
        /// <param name="path">Override of the file path, used by tests. Defaults to
        /// <see cref="VCamProtocol.FramesFilePath"/>.</param>
        /// <param name="allocatorSampleCount">Requested sample allocator depth of the
        /// camera stream, clamped to the protocol range.</param>
        public static VCamRingBufferWriter Create(int width, int height,
            int fpsNumerator, int fpsDenominator, string? path = null,
            int allocatorSampleCount = VCamProtocol.DefaultAllocatorSampleCount)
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
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var slotSize = width * VCamProtocol.BytesPerPixel * height;
            var totalSize = VCamProtocol.HeaderSize + (long)VCamProtocol.SlotCount * slotSize;

            var writer = TryOpenExisting(path, width, height, fpsNumerator, fpsDenominator,
                allocatorSampleCount, totalSize);
            if (writer is not null)
                return writer;

            var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            try
            {
                TryGrantEveryoneReadAccess(stream);
                TryMarkTemporary(path);
                stream.SetLength(totalSize);
                var file = MemoryMappedFile.CreateFromFile(stream, mapName: null, capacity: totalSize,
                    MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
                var accessor = file.CreateViewAccessor(0, totalSize, MemoryMappedFileAccess.ReadWrite);
                return new VCamRingBufferWriter(file, accessor, width, height, fpsNumerator, fpsDenominator,
                    allocatorSampleCount, reuseExistingFile: false);
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Tries to reuse an existing frame buffer file of the exact same format.
        /// Returns null when the file is missing or its header does not match, in
        /// which case the caller recreates the file. A sharing violation (another
        /// live writer) propagates as IOException.
        /// </summary>
        private static VCamRingBufferWriter? TryOpenExisting(string path,
            int width, int height, int fpsNumerator, int fpsDenominator,
            int allocatorSampleCount, long totalSize)
        {
            if (!File.Exists(path))
                return null;

            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (FileNotFoundException)
            {
                // The file vanished between the existence check and the open
                return null;
            }

            if (stream.Length != totalSize)
            {
                stream.Dispose();
                return null;
            }

            TryGrantEveryoneReadAccess(stream);
            TryMarkTemporary(path);
            var file = MemoryMappedFile.CreateFromFile(stream, mapName: null, capacity: totalSize,
                MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            MemoryMappedViewAccessor? accessor = null;
            try
            {
                accessor = file.CreateViewAccessor(0, totalSize, MemoryMappedFileAccess.ReadWrite);
                if (!HeaderMatches(accessor, width, height))
                {
                    accessor.Dispose();
                    file.Dispose();
                    return null;
                }
                return new VCamRingBufferWriter(file, accessor, width, height, fpsNumerator, fpsDenominator,
                    allocatorSampleCount, reuseExistingFile: true);
            }
            catch
            {
                accessor?.Dispose();
                file.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Validates the complete header of an existing file. The length check alone
        /// is not sufficient, transposed dimensions produce the same total size.
        /// </summary>
        private static bool HeaderMatches(MemoryMappedViewAccessor accessor, int width, int height)
        {
            byte* p = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            try
            {
                return Volatile.Read(ref *(uint*)(p + VCamProtocol.OffsetMagic)) == VCamProtocol.Magic
                    && *(uint*)(p + VCamProtocol.OffsetVersion) == VCamProtocol.Version
                    && *(uint*)(p + VCamProtocol.OffsetPixelFormat) == VCamProtocol.PixelFormatBgra8
                    && *(int*)(p + VCamProtocol.OffsetWidth) == width
                    && *(int*)(p + VCamProtocol.OffsetHeight) == height
                    && *(int*)(p + VCamProtocol.OffsetStrideInBytes) == width * VCamProtocol.BytesPerPixel
                    && *(int*)(p + VCamProtocol.OffsetSlotCount) == VCamProtocol.SlotCount
                    && *(int*)(p + VCamProtocol.OffsetSlotSizeInBytes) == width * VCamProtocol.BytesPerPixel * height;
            }
            finally
            {
                accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            }
        }

        /// <summary>
        /// Marks the frame file temporary. The temporary attribute tells the system
        /// to avoid writing the data to disk while memory suffices, which matters
        /// because the ring dirties hundreds of megabytes of mapped pages per second
        /// at high resolutions and disk writeback can throttle the writing thread.
        /// How far the hint reaches into the mapped page writer is not clearly
        /// documented, so the actual effect is verified empirically with Resource
        /// Monitor (disk writes to this file). Best effort only.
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
            *(int*)(p + VCamProtocol.OffsetAllocatorSampleCount) = AllocatorSampleCount;
            Volatile.Write(ref *(long*)(p + VCamProtocol.OffsetWriterHeartbeatTicks), DateTime.UtcNow.Ticks);
            Volatile.Write(ref *(int*)(p + VCamProtocol.OffsetLatestSlot), -1);
            Volatile.Write(ref *(long*)(p + VCamProtocol.OffsetFrameCounter), 0);
            // Slot sequences start at zero (fresh file), publish the magic last so a
            // reader that opens a half initialized file rejects it.
            Volatile.Write(ref *(uint*)(p + VCamProtocol.OffsetMagic), VCamProtocol.Magic);
        }

        /// <summary>
        /// Takes over an existing file whose header was validated, while readers may
        /// still hold live mappings on it. Withdraws the published slot first, then
        /// sanitizes slot sequences left odd by a crashed writer by bumping them to
        /// even. Sequences are never reset to zero: reproducing a value a concurrent
        /// reader already captured would defeat the torn read detection (ABA). The
        /// frame counter continues monotonically from the previous generation.
        /// </summary>
        private void ReinitializeHeader()
        {
            var p = basePointer;
            Volatile.Write(ref *(int*)(p + VCamProtocol.OffsetLatestSlot), -1);
            for (var slot = 0; slot < VCamProtocol.SlotCount; slot++)
            {
                ref var sequence = ref *(long*)(p + VCamProtocol.OffsetSlotSequences + slot * sizeof(long));
                var value = Volatile.Read(ref sequence);
                if ((value & 1) != 0)
                    Volatile.Write(ref sequence, value + 1);
            }
            *(int*)(p + VCamProtocol.OffsetFpsNumerator) = FpsNumerator;
            *(int*)(p + VCamProtocol.OffsetFpsDenominator) = FpsDenominator;
            *(int*)(p + VCamProtocol.OffsetAllocatorSampleCount) = AllocatorSampleCount;
            frameCounter = Volatile.Read(ref *(long*)(p + VCamProtocol.OffsetFrameCounter));
            Heartbeat();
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
