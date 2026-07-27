#nullable enable
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Reader side of the shared frame buffer, used by the media source inside the
    /// Frame Server service and consuming apps. Opens the file read only, validates
    /// the header and copies the latest published frame slot with torn read detection
    /// (seqlock, see <see cref="VCamProtocol"/>).
    ///
    /// Only BCL types are used and the code is NativeAOT safe.
    /// </summary>
    internal sealed unsafe class VCamRingBufferReader : IDisposable
    {
        private readonly MemoryMappedFile file;
        private readonly MemoryMappedViewAccessor accessor;
        private readonly byte* basePointer;
        private bool disposed;

        public int Width { get; }
        public int Height { get; }
        public int FpsNumerator { get; }
        public int FpsDenominator { get; }
        public int StrideInBytes { get; }
        public int SlotCount { get; }
        public int SlotSizeInBytes { get; }

        /// <summary>
        /// Requested sample allocator depth of the camera stream. Files written
        /// before this field existed carry a zero; any out of range value falls
        /// back to the protocol default.
        /// </summary>
        public int AllocatorSampleCount { get; }

        private VCamRingBufferReader(MemoryMappedFile file, MemoryMappedViewAccessor accessor,
            int width, int height, int fpsNumerator, int fpsDenominator,
            int strideInBytes, int slotCount, int slotSizeInBytes, int allocatorSampleCount)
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
            StrideInBytes = strideInBytes;
            SlotCount = slotCount;
            SlotSizeInBytes = slotSizeInBytes;
            AllocatorSampleCount = allocatorSampleCount;
        }

        /// <summary>
        /// Tries to open and validate the shared frame buffer file. Returns false when
        /// the file does not exist, cannot be opened or its header is not a valid
        /// version 1 header.
        /// </summary>
        /// <param name="reader">The opened reader on success, null otherwise.</param>
        /// <param name="path">Override of the file path, used by tests. Defaults to
        /// <see cref="VCamProtocol.FramesFilePath"/>.</param>
        public static bool TryOpen(out VCamRingBufferReader? reader, string? path = null)
        {
            reader = null;
            path ??= VCamProtocol.FramesFilePath;

            FileStream? stream = null;
            MemoryMappedFile? file = null;
            MemoryMappedViewAccessor? accessor = null;
            try
            {
                if (!File.Exists(path))
                    return false;

                stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var length = stream.Length;
                if (length < VCamProtocol.HeaderSize)
                    return false;

                file = MemoryMappedFile.CreateFromFile(stream, mapName: null, capacity: 0,
                    MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
                stream = null; // owned by the memory mapped file now
                accessor = file.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);

                // Validate under a balanced acquire/release: the constructor takes its
                // own pointer reference, an unbalanced extra acquisition here would
                // keep the view mapped after Dispose and block writer recreation
                bool valid;
                int width, height, fpsNumerator, fpsDenominator, stride, slotCount, slotSize, allocatorSampleCount;
                byte* pointer = null;
                accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
                try
                {
                    width = *(int*)(pointer + VCamProtocol.OffsetWidth);
                    height = *(int*)(pointer + VCamProtocol.OffsetHeight);
                    fpsNumerator = *(int*)(pointer + VCamProtocol.OffsetFpsNumerator);
                    fpsDenominator = *(int*)(pointer + VCamProtocol.OffsetFpsDenominator);
                    stride = *(int*)(pointer + VCamProtocol.OffsetStrideInBytes);
                    slotCount = *(int*)(pointer + VCamProtocol.OffsetSlotCount);
                    slotSize = *(int*)(pointer + VCamProtocol.OffsetSlotSizeInBytes);
                    allocatorSampleCount = *(int*)(pointer + VCamProtocol.OffsetAllocatorSampleCount);
                    if (allocatorSampleCount < VCamProtocol.MinAllocatorSampleCount ||
                        allocatorSampleCount > VCamProtocol.MaxAllocatorSampleCount)
                    {
                        // Zero from files written before this field existed, or junk
                        allocatorSampleCount = VCamProtocol.DefaultAllocatorSampleCount;
                    }

                    valid = Volatile.Read(ref *(uint*)(pointer + VCamProtocol.OffsetMagic)) == VCamProtocol.Magic
                        && *(uint*)(pointer + VCamProtocol.OffsetVersion) == VCamProtocol.Version
                        && *(uint*)(pointer + VCamProtocol.OffsetPixelFormat) == VCamProtocol.PixelFormatBgra8
                        && width >= 2 && width <= VCamProtocol.MaxDimension
                        && height >= 2 && height <= VCamProtocol.MaxDimension
                        && fpsNumerator > 0 && fpsDenominator > 0
                        && stride == width * VCamProtocol.BytesPerPixel
                        && slotCount >= 1 && slotCount <= VCamProtocol.MaxSlotCount
                        && slotSize == stride * height
                        && length >= VCamProtocol.HeaderSize + (long)slotCount * slotSize;
                }
                finally
                {
                    accessor.SafeMemoryMappedViewHandle.ReleasePointer();
                }

                if (!valid)
                    return false;

                reader = new VCamRingBufferReader(file, accessor,
                    width, height, fpsNumerator, fpsDenominator, stride, slotCount, slotSize, allocatorSampleCount);
                file = null;
                accessor = null;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                accessor?.Dispose();
                file?.Dispose();
                stream?.Dispose();
            }
        }

        /// <summary>
        /// Copies the latest published frame into <paramref name="destination"/>,
        /// which must be at least <see cref="SlotSizeInBytes"/> long. Returns false
        /// when no frame has been published yet or when every retry hit a concurrent
        /// write (torn read).
        /// </summary>
        /// <param name="destination">Target buffer for the BGRA frame data.</param>
        /// <param name="frameCounter">Total number of frames published by the writer
        /// at the time of the read, usable to detect new frames.</param>
        public bool TryReadLatest(Span<byte> destination, out long frameCounter)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            frameCounter = 0;
            if (destination.Length < SlotSizeInBytes)
                return false;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var slot = Volatile.Read(ref *(int*)(basePointer + VCamProtocol.OffsetLatestSlot));
                if (slot < 0 || slot >= SlotCount)
                    return false;

                ref var sequence = ref *(long*)(basePointer + VCamProtocol.OffsetSlotSequences + slot * sizeof(long));
                var sequenceBefore = Volatile.Read(ref sequence);
                if ((sequenceBefore & 1) != 0)
                    continue; // slot is being written right now

                var source = new ReadOnlySpan<byte>(
                    basePointer + VCamProtocol.HeaderSize + (long)slot * SlotSizeInBytes, SlotSizeInBytes);
                source.CopyTo(destination);

                if (Volatile.Read(ref sequence) == sequenceBefore)
                {
                    frameCounter = Volatile.Read(ref *(long*)(basePointer + VCamProtocol.OffsetFrameCounter));
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// True when the writer heartbeat is older than <paramref name="maxAge"/>,
        /// which means the producing process is gone or no longer updating.
        /// </summary>
        public bool IsStale(TimeSpan maxAge)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var heartbeat = Volatile.Read(ref *(long*)(basePointer + VCamProtocol.OffsetWriterHeartbeatTicks));
            var age = DateTime.UtcNow.Ticks - heartbeat;
            return age > maxAge.Ticks;
        }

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
