#nullable enable
using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using System.Threading;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// The named pagefile backed section holding the frame slots and all runtime
    /// seqlock state of protocol version 2 (see <see cref="VCamProtocol"/>). The
    /// section is created by the media source (inside the Frame Server service
    /// creating a Global object needs no privilege), the vvvv node opens it for
    /// writing and consuming apps open it for reading, both gated only by the
    /// section's DACL. Because the memory has no file system backing, publishing
    /// frames causes no disk writeback.
    ///
    /// A freshly created section is zeroed, which readers must never interpret as
    /// content (slot index 0 would look published). The writer therefore
    /// initializes the header and publishes <see cref="VCamProtocol.SectionMagic"/>
    /// LAST; readers serve frames only once the magic is present. Only BCL types
    /// are used and the code is NativeAOT safe.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed unsafe class VCamFrameSection : IDisposable
    {
        private readonly MemoryMappedFile mapping;
        private readonly MemoryMappedViewAccessor accessor;
        private readonly byte* basePointer;
        private readonly VCamSlotRing ring;
        private readonly bool writable;
        private long frameCounter;
        private int currentSlot = -1;
        private int nextSlot;
        private bool disposed;

        public int Width { get; }
        public int Height { get; }
        public int StrideInBytes { get; }
        public int SlotSizeInBytes { get; }

        private VCamFrameSection(MemoryMappedFile mapping, MemoryMappedViewAccessor accessor,
            int width, int height, bool writable)
        {
            this.mapping = mapping;
            this.accessor = accessor;
            this.writable = writable;

            byte* pointer = null;
            accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            basePointer = pointer;

            Width = width;
            Height = height;
            StrideInBytes = width * VCamProtocol.BytesPerPixel;
            SlotSizeInBytes = StrideInBytes * height;

            ring = new VCamSlotRing(basePointer,
                VCamProtocol.SectionOffsetLatestSlot, VCamProtocol.SectionOffsetFrameCounter,
                VCamProtocol.SectionOffsetSlotSequences, VCamProtocol.SectionHeaderSize,
                VCamProtocol.SlotCount, SlotSizeInBytes);
        }

        private ref uint MagicRef => ref *(uint*)(basePointer + VCamProtocol.SectionOffsetMagic);
        private ref uint VersionRef => ref *(uint*)(basePointer + VCamProtocol.SectionOffsetVersion);
        private ref long WriterGenerationRef => ref *(long*)(basePointer + VCamProtocol.SectionOffsetWriterGeneration);

        /// <summary>
        /// Tries to open an existing section of the given name and maps it at the
        /// size the dimensions demand. Returns null when the section does not
        /// exist, access is denied by its DACL or the existing section is too
        /// small (a name squatter or a stale layout), all of which the caller
        /// treats as "not attached, retry later".
        /// </summary>
        /// <param name="name">Kernel object name including the namespace prefix.</param>
        /// <param name="width">Expected camera output width in pixels.</param>
        /// <param name="height">Expected camera output height in pixels.</param>
        /// <param name="writable">True on the writer side (the vvvv node), false
        /// for readers (the media source).</param>
        public static VCamFrameSection? TryOpen(string name, int width, int height, bool writable)
        {
            MemoryMappedFile? mapping = null;
            try
            {
                mapping = MemoryMappedFile.OpenExisting(name,
                    writable ? MemoryMappedFileRights.ReadWrite : MemoryMappedFileRights.Read);
                return FromMapping(ref mapping, width, height, writable);
            }
            catch (Exception)
            {
                mapping?.Dispose();
                return null;
            }
        }

        /// <summary>
        /// Creates a new zeroed section in the caller's session local namespace.
        /// Used by tests and by the explicit local test mode of the media source;
        /// the production Global section is created with a DACL via CreateFileMappingW
        /// (see SectionFactory in the media source), then opened with <see cref="TryOpen"/>.
        /// </summary>
        /// <param name="name">Kernel object name, without a namespace prefix.</param>
        /// <param name="width">Camera output width in pixels.</param>
        /// <param name="height">Camera output height in pixels.</param>
        public static VCamFrameSection CreateLocal(string name, int width, int height)
        {
            MemoryMappedFile? mapping = MemoryMappedFile.CreateNew(name,
                VCamProtocol.SectionSize(width, height));
            try
            {
                return FromMapping(ref mapping, width, height, writable: true)
                    ?? throw new IOException($"Could not map the created section '{name}'.");
            }
            catch
            {
                mapping?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Maps the section at the exact expected size and wraps it. Returns null
        /// (disposing the mapping) when the view cannot be created, which is how
        /// an existing section of the wrong (smaller) size surfaces.
        /// </summary>
        private static VCamFrameSection? FromMapping(ref MemoryMappedFile? mapping,
            int width, int height, bool writable)
        {
            var size = VCamProtocol.SectionSize(width, height);
            MemoryMappedViewAccessor? accessor = null;
            try
            {
                accessor = mapping!.CreateViewAccessor(0, size,
                    writable ? MemoryMappedFileAccess.ReadWrite : MemoryMappedFileAccess.Read);
                var section = new VCamFrameSection(mapping, accessor, width, height, writable);
                mapping = null; // owned by the section now
                return section;
            }
            catch (Exception)
            {
                accessor?.Dispose();
                mapping?.Dispose();
                mapping = null;
                return null;
            }
        }

        /// <summary>
        /// True once a writer has initialized the section (magic and version are
        /// in place). Readers must not interpret the memory before this.
        /// </summary>
        public bool IsInitialized
        {
            get
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return Volatile.Read(ref MagicRef) == VCamProtocol.SectionMagic
                    && VersionRef == VCamProtocol.SectionVersion;
            }
        }

        /// <summary>
        /// The writer generation, incremented every time a writer attaches to a
        /// section that survived its previous writer. Diagnostics only.
        /// </summary>
        public long WriterGeneration
        {
            get
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                return Volatile.Read(ref WriterGenerationRef);
            }
        }

        /// <summary>
        /// Takes ownership of the section as the writer. A fresh zeroed section is
        /// initialized from scratch (generation 1, magic published last). A section
        /// that already carries the magic survived a previous writer through the
        /// handles of readers: the published slot is withdrawn, odd slot sequences
        /// are bumped to even (never reset, see <see cref="VCamSlotRing.SanitizeForNewWriter"/>),
        /// the frame counter continues and the generation is incremented.
        /// </summary>
        public void AttachAsWriter()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!writable)
                throw new InvalidOperationException("The section was opened read only.");

            if (IsInitialized)
            {
                frameCounter = ring.SanitizeForNewWriter();
                Volatile.Write(ref WriterGenerationRef, Volatile.Read(ref WriterGenerationRef) + 1);
            }
            else
            {
                // Fresh zeroed memory, or unknown junk left by a name squatter: in
                // both cases build a valid header from scratch. Sequences are
                // sanitized rather than zeroed so even junk values keep increasing.
                ring.SanitizeForNewWriter();
                ring.Initialize();
                frameCounter = 0;
                VersionRef = VCamProtocol.SectionVersion;
                Volatile.Write(ref WriterGenerationRef, 1);
                Volatile.Write(ref MagicRef, VCamProtocol.SectionMagic);
            }
        }

        /// <summary>
        /// Starts writing the next frame. Returns the destination span of exactly
        /// <see cref="SlotSizeInBytes"/> bytes (BGRA, top down, no row padding).
        /// Must be paired with <see cref="EndWriteSlot"/>. Writer side only, after
        /// <see cref="AttachAsWriter"/>.
        /// </summary>
        public Span<byte> BeginWriteSlot()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (currentSlot >= 0)
                throw new InvalidOperationException("BeginWriteSlot called twice without EndWriteSlot.");

            var span = ring.BeginWrite(nextSlot, out var slot);
            currentSlot = slot;
            return span;
        }

        /// <summary>
        /// Completes the frame started with <see cref="BeginWriteSlot"/> and
        /// publishes it as the latest slot.
        /// </summary>
        public void EndWriteSlot()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var slot = currentSlot;
            if (slot < 0)
                throw new InvalidOperationException("EndWriteSlot called without BeginWriteSlot.");
            currentSlot = -1;

            frameCounter++;
            ring.EndWrite(slot, frameCounter);

            nextSlot = (slot + 1) % VCamProtocol.SlotCount;
        }

        /// <summary>
        /// Copies the latest published frame into <paramref name="destination"/>,
        /// which must be at least <see cref="SlotSizeInBytes"/> long. Returns false
        /// when the section is not initialized by a writer yet, no frame has been
        /// published or every retry hit a concurrent write (torn read).
        /// </summary>
        /// <param name="destination">Target buffer for the BGRA frame data.</param>
        /// <param name="frameCounter">Total number of frames published by the writer
        /// at the time of the read, usable to detect new frames.</param>
        public bool TryReadLatest(Span<byte> destination, out long frameCounter)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!IsInitialized)
            {
                frameCounter = 0;
                return false;
            }
            return ring.TryReadLatest(destination, out frameCounter);
        }

        /// <summary>
        /// Copies the latest published frame into <paramref name="destination"/>
        /// only when it changed since the last copy (see <see cref="VCamSlotRing.ReadLatest"/>).
        /// Returns <see cref="VCamReadResult.NoFrame"/> when the section is not
        /// initialized by a writer yet.
        /// </summary>
        public VCamReadResult ReadLatest(Span<byte> destination, ref int lastSlot, ref long lastSequence,
            out long frameCounter)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!IsInitialized)
            {
                frameCounter = 0;
                return VCamReadResult.NoFrame;
            }
            return ring.ReadLatest(destination, ref lastSlot, ref lastSequence, out frameCounter);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            accessor.Dispose();
            mapping.Dispose();
        }
    }
}
#nullable restore
