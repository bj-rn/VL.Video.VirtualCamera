#nullable enable
using System;
using System.Threading;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// The seqlock slot ring at the core of the shared frame buffer protocol,
    /// independent of where the memory lives. Operates directly on a mapped base
    /// pointer with the layout described by the offsets passed to the constructor,
    /// so the same code drives the ring no matter which mapping backs it.
    ///
    /// Per slot a sequence number (one long) tracks writes: odd while the slot is
    /// being written, even once its content is complete. Readers copy a slot and
    /// re-check the sequence to detect torn reads. The latest slot index and the
    /// monotonic frame counter are published with volatile stores so readers in
    /// other processes observe them in order. Only BCL types, NativeAOT safe.
    /// </summary>
    internal readonly unsafe struct VCamSlotRing
    {
        private readonly byte* basePointer;
        private readonly int latestSlotOffset;
        private readonly int frameCounterOffset;
        private readonly int slotSequencesOffset;
        private readonly int slotsOffset;
        private readonly int slotCount;
        private readonly int slotSizeInBytes;

        /// <param name="basePointer">Base pointer of the mapping holding the ring.</param>
        /// <param name="latestSlotOffset">Offset of the latest slot index (int).</param>
        /// <param name="frameCounterOffset">Offset of the frame counter (long).</param>
        /// <param name="slotSequencesOffset">Offset of the slot sequence array (one long per slot).</param>
        /// <param name="slotsOffset">Offset of the first frame slot.</param>
        /// <param name="slotCount">Number of frame slots.</param>
        /// <param name="slotSizeInBytes">Size of one frame slot in bytes.</param>
        public VCamSlotRing(byte* basePointer, int latestSlotOffset, int frameCounterOffset,
            int slotSequencesOffset, int slotsOffset, int slotCount, int slotSizeInBytes)
        {
            this.basePointer = basePointer;
            this.latestSlotOffset = latestSlotOffset;
            this.frameCounterOffset = frameCounterOffset;
            this.slotSequencesOffset = slotSequencesOffset;
            this.slotsOffset = slotsOffset;
            this.slotCount = slotCount;
            this.slotSizeInBytes = slotSizeInBytes;
        }

        public int SlotCount => slotCount;
        public int SlotSizeInBytes => slotSizeInBytes;

        private ref int LatestSlotRef => ref *(int*)(basePointer + latestSlotOffset);
        private ref long FrameCounterRef => ref *(long*)(basePointer + frameCounterOffset);
        private ref long SequenceRef(int slot) =>
            ref *(long*)(basePointer + slotSequencesOffset + slot * sizeof(long));
        private byte* SlotPointer(int slot) =>
            basePointer + slotsOffset + (long)slot * slotSizeInBytes;

        /// <summary>
        /// Initializes a fresh ring: no slot published, frame counter zero. Slot
        /// sequences are expected to be zero already (freshly created memory).
        /// </summary>
        public void Initialize()
        {
            Volatile.Write(ref LatestSlotRef, -1);
            Volatile.Write(ref FrameCounterRef, 0);
        }

        /// <summary>
        /// Takes over a ring that readers may still be observing, left behind by a
        /// previous writer generation. Withdraws the published slot first, then
        /// sanitizes slot sequences left odd by a crashed writer by bumping them to
        /// even. Sequences are never reset to zero: reproducing a value a concurrent
        /// reader already captured would defeat the torn read detection (ABA).
        /// Returns the frame counter, which continues monotonically from the
        /// previous generation.
        /// </summary>
        public long SanitizeForNewWriter()
        {
            Volatile.Write(ref LatestSlotRef, -1);
            for (var slot = 0; slot < slotCount; slot++)
            {
                ref var sequence = ref SequenceRef(slot);
                var value = Volatile.Read(ref sequence);
                if ((value & 1) != 0)
                    Volatile.Write(ref sequence, value + 1);
            }
            return Volatile.Read(ref FrameCounterRef);
        }

        /// <summary>
        /// Starts writing a frame. Picks <paramref name="preferredSlot"/> unless it is
        /// the currently published slot (which readers may be copying right now), in
        /// which case the next slot is used. Marks the chosen slot as being written
        /// (odd sequence) and returns its destination span. Must be paired with
        /// <see cref="EndWrite"/> on the returned slot.
        /// </summary>
        /// <param name="preferredSlot">The slot the writer would like to use next.</param>
        /// <param name="chosenSlot">The slot actually locked for writing.</param>
        public Span<byte> BeginWrite(int preferredSlot, out int chosenSlot)
        {
            var published = Volatile.Read(ref LatestSlotRef);
            var slot = preferredSlot;
            if (slot == published)
                slot = (slot + 1) % slotCount;
            chosenSlot = slot;

            ref var sequence = ref SequenceRef(slot);
            Volatile.Write(ref sequence, Volatile.Read(ref sequence) + 1);

            return new Span<byte>(SlotPointer(slot), slotSizeInBytes);
        }

        /// <summary>
        /// Completes the frame started with <see cref="BeginWrite"/>: marks the slot
        /// sequence even again, publishes the slot as latest and stores the new frame
        /// counter value.
        /// </summary>
        /// <param name="slot">The slot returned by <see cref="BeginWrite"/>.</param>
        /// <param name="frameCounter">The total number of frames published including this one.</param>
        public void EndWrite(int slot, long frameCounter)
        {
            ref var sequence = ref SequenceRef(slot);
            Volatile.Write(ref sequence, Volatile.Read(ref sequence) + 1);

            Volatile.Write(ref LatestSlotRef, slot);
            Volatile.Write(ref FrameCounterRef, frameCounter);
        }

        /// <summary>
        /// Copies the latest published frame into <paramref name="destination"/>,
        /// which must be at least <see cref="SlotSizeInBytes"/> long. Returns false
        /// when no frame has been published yet, the published index is out of range
        /// (corrupt or uninitialized memory) or every retry hit a concurrent write
        /// (torn read).
        /// </summary>
        /// <param name="destination">Target buffer for the frame data.</param>
        /// <param name="frameCounter">Total number of frames published by the writer
        /// at the time of the read, usable to detect new frames.</param>
        public bool TryReadLatest(Span<byte> destination, out long frameCounter)
        {
            frameCounter = 0;
            if (destination.Length < slotSizeInBytes)
                return false;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var slot = Volatile.Read(ref LatestSlotRef);
                if (slot < 0 || slot >= slotCount)
                    return false;

                ref var sequence = ref SequenceRef(slot);
                var sequenceBefore = Volatile.Read(ref sequence);
                if ((sequenceBefore & 1) != 0)
                    continue; // slot is being written right now

                new ReadOnlySpan<byte>(SlotPointer(slot), slotSizeInBytes).CopyTo(destination);

                if (Volatile.Read(ref sequence) == sequenceBefore)
                {
                    frameCounter = Volatile.Read(ref FrameCounterRef);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Copies the latest published frame into <paramref name="destination"/>
        /// only when it is a different frame than the last copied one. The test
        /// compares the published slot index and the sequence of that slot, not
        /// the frame counter: the writer stores the counter after the slot index.
        /// Start with <paramref name="lastSlot"/> = -1.
        /// </summary>
        /// <param name="destination">Target buffer, at least <see cref="SlotSizeInBytes"/> long.
        /// Not touched on <see cref="VCamReadResult.Unchanged"/> and <see cref="VCamReadResult.NoFrame"/>.
        /// Undefined on <see cref="VCamReadResult.Torn"/>.</param>
        /// <param name="lastSlot">Slot of the last copy. Updated only on <see cref="VCamReadResult.Copied"/>.</param>
        /// <param name="lastSequence">Sequence of the last copy. Updated only on <see cref="VCamReadResult.Copied"/>.</param>
        /// <param name="frameCounter">Frame counter at the time of the read. Zero on
        /// <see cref="VCamReadResult.NoFrame"/>. Diagnostics only.</param>
        public VCamReadResult ReadLatest(Span<byte> destination, ref int lastSlot, ref long lastSequence,
            out long frameCounter)
        {
            if (destination.Length < slotSizeInBytes)
                throw new ArgumentException("The destination is smaller than one slot.", nameof(destination));

            frameCounter = 0;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var slot = Volatile.Read(ref LatestSlotRef);
                if (slot < 0 || slot >= slotCount)
                    return VCamReadResult.NoFrame;

                ref var sequence = ref SequenceRef(slot);
                var sequenceBefore = Volatile.Read(ref sequence);
                if ((sequenceBefore & 1) != 0)
                    continue; // slot is being written right now

                if (slot == lastSlot && sequenceBefore == lastSequence)
                {
                    frameCounter = Volatile.Read(ref FrameCounterRef);
                    return VCamReadResult.Unchanged;
                }

                new ReadOnlySpan<byte>(SlotPointer(slot), slotSizeInBytes).CopyTo(destination);

                if (Volatile.Read(ref sequence) == sequenceBefore)
                {
                    lastSlot = slot;
                    lastSequence = sequenceBefore;
                    frameCounter = Volatile.Read(ref FrameCounterRef);
                    return VCamReadResult.Copied;
                }
            }
            frameCounter = Volatile.Read(ref FrameCounterRef);
            return VCamReadResult.Torn;
        }
    }

    /// <summary>Result of <see cref="VCamSlotRing.ReadLatest"/>.</summary>
    internal enum VCamReadResult
    {
        /// <summary>No slot is published, or the published index is out of range.</summary>
        NoFrame,
        /// <summary>The published frame is the last copied frame. The destination is not touched.</summary>
        Unchanged,
        /// <summary>The frame is copied and the copy is complete.</summary>
        Copied,
        /// <summary>All tries hit a concurrent write. The destination content is undefined.</summary>
        Torn,
    }
}
#nullable restore
