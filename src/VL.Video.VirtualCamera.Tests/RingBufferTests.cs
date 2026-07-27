using NUnit.Framework;

namespace VL.Video.VirtualCamera.Tests;

/// <summary>
/// Unit tests for the shared frame buffer protocol (writer and reader). These run
/// on any Windows version, no virtual camera or vvvv installation is involved.
/// </summary>
[TestFixture]
public class RingBufferTests
{
    private string _path = null!;

    [SetUp]
    public void SetUp()
    {
        _path = Path.Combine(Path.GetTempPath(), $"vlvcam-test-{Guid.NewGuid():N}.bin");
    }

    [TearDown]
    public void TearDown()
    {
        try { File.Delete(_path); } catch { }
    }

    [Test]
    public void RoundTrip_SingleFrame()
    {
        using var writer = VCamRingBufferWriter.Create(64, 48, 30, 1, _path);
        Assert.That(writer.SlotSizeInBytes, Is.EqualTo(64 * 48 * 4));

        var frame = new byte[writer.SlotSizeInBytes];
        for (var i = 0; i < frame.Length; i++)
            frame[i] = (byte)(i % 251);
        frame.CopyTo(writer.BeginWriteSlot());
        writer.EndWriteSlot();

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            Assert.That(reader!.Width, Is.EqualTo(64));
            Assert.That(reader.Height, Is.EqualTo(48));
            Assert.That(reader.FpsNumerator, Is.EqualTo(30));
            Assert.That(reader.FpsDenominator, Is.EqualTo(1));
            Assert.That(reader.SlotSizeInBytes, Is.EqualTo(writer.SlotSizeInBytes));

            var destination = new byte[reader.SlotSizeInBytes];
            Assert.That(reader.TryReadLatest(destination, out var frameCounter), Is.True);
            Assert.That(frameCounter, Is.EqualTo(1));
            Assert.That(destination, Is.EqualTo(frame));
        }
    }

    [Test]
    public void ReaderSeesLatestFrame()
    {
        using var writer = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        for (byte value = 1; value <= 5; value++)
        {
            writer.BeginWriteSlot().Fill(value);
            writer.EndWriteSlot();
        }

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            var destination = new byte[reader!.SlotSizeInBytes];
            Assert.That(reader.TryReadLatest(destination, out var frameCounter), Is.True);
            Assert.That(frameCounter, Is.EqualTo(5));
            Assert.That(destination, Has.All.EqualTo(5));
        }
    }

    [Test]
    public void NoFramePublished_ReadFails()
    {
        using var writer = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            var destination = new byte[reader!.SlotSizeInBytes];
            Assert.That(reader.TryReadLatest(destination, out _), Is.False);
        }
    }

    [Test]
    public void OddAndInvalidSizes_AreClamped()
    {
        using var writer = VCamRingBufferWriter.Create(65, 47, -5, 0, _path);
        Assert.That(writer.Width, Is.EqualTo(64));
        Assert.That(writer.Height, Is.EqualTo(46));
        Assert.That(writer.FpsNumerator, Is.EqualTo(VCamProtocol.DefaultFpsNumerator));
        Assert.That(writer.FpsDenominator, Is.EqualTo(VCamProtocol.DefaultFpsDenominator));
    }

    private const int ERROR_SHARING_VIOLATION = unchecked((int)0x80070020);
    private const int ERROR_USER_MAPPED_FILE = unchecked((int)0x800704C8);

    /// <summary>
    /// Windows can report ERROR_USER_MAPPED_FILE for a short moment after the last
    /// mapping was released (the section teardown is not instantaneous). The node
    /// absorbs this through its 5 second retry loop; tests retry briefly instead.
    /// </summary>
    private static VCamRingBufferWriter CreateWithRetry(int width, int height,
        int fpsNumerator, int fpsDenominator, string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return VCamRingBufferWriter.Create(width, height, fpsNumerator, fpsDenominator, path);
            }
            catch (IOException e) when (e.HResult == ERROR_USER_MAPPED_FILE && attempt < 40)
            {
                Thread.Sleep(50);
            }
        }
    }

    [Test]
    public void SecondWriter_FailsWithSharingViolation()
    {
        using var writer = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        var exception = Assert.Throws<IOException>(() => VCamRingBufferWriter.Create(16, 16, 60, 1, _path));
        Assert.That(exception!.HResult, Is.EqualTo(ERROR_SHARING_VIOLATION));
    }

    [Test]
    public void SecondWriter_AgainstReusedWriter_FailsWithSharingViolation()
    {
        using (VCamRingBufferWriter.Create(16, 16, 60, 1, _path)) { }
        // This writer takes the reuse path (file exists with matching header)
        using var reused = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        var exception = Assert.Throws<IOException>(() => VCamRingBufferWriter.Create(16, 16, 60, 1, _path));
        Assert.That(exception!.HResult, Is.EqualTo(ERROR_SHARING_VIOLATION));
    }

    [Test]
    public void Reuse_SameSize_ExistingReaderMappingSeesNewFrames()
    {
        var writer1 = VCamRingBufferWriter.Create(64, 48, 30, 1, _path);
        writer1.BeginWriteSlot().Fill(1);
        writer1.EndWriteSlot();

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            var destination = new byte[reader!.SlotSizeInBytes];
            Assert.That(reader.TryReadLatest(destination, out _), Is.True);
            Assert.That(destination[0], Is.EqualTo(1));

            // Writer generation change while the reader keeps its mapping
            writer1.Dispose();
            using var writer2 = VCamRingBufferWriter.Create(64, 48, 30, 1, _path);
            writer2.BeginWriteSlot().Fill(2);
            writer2.EndWriteSlot();

            Assert.That(reader.TryReadLatest(destination, out var frameCounter), Is.True);
            Assert.That(destination[0], Is.EqualTo(2));
            Assert.That(frameCounter, Is.EqualTo(2), "frame counter continues across writer generations");
        }
    }

    [Test]
    public void Reuse_ContinuesFrameCounterMonotonically()
    {
        var writer1 = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        for (byte value = 1; value <= 5; value++)
        {
            writer1.BeginWriteSlot().Fill(value);
            writer1.EndWriteSlot();
        }
        writer1.Dispose();

        using var writer2 = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        writer2.BeginWriteSlot().Fill(6);
        writer2.EndWriteSlot();

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            var destination = new byte[reader!.SlotSizeInBytes];
            Assert.That(reader.TryReadLatest(destination, out var frameCounter), Is.True);
            Assert.That(frameCounter, Is.EqualTo(6));
        }
    }

    [Test]
    public void Reuse_SanitizesOddSequenceFromCrashedWriter()
    {
        var writer1 = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        writer1.BeginWriteSlot().Fill(1);
        writer1.EndWriteSlot();
        // Simulate a crash mid write: the slot sequence stays odd on disk
        writer1.BeginWriteSlot().Fill(99);
        writer1.Dispose();

        using var writer2 = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);

        // Inspect the on disk header right after the reuse
        using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var binary = new BinaryReader(stream))
        {
            stream.Position = VCamProtocol.OffsetLatestSlot;
            Assert.That(binary.ReadInt32(), Is.EqualTo(-1), "published slot is withdrawn");
            stream.Position = VCamProtocol.OffsetSlotSequences;
            for (var slot = 0; slot < VCamProtocol.SlotCount; slot++)
                Assert.That(binary.ReadInt64() & 1, Is.Zero, $"slot {slot} sequence is even");
        }

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            var destination = new byte[reader!.SlotSizeInBytes];
            Assert.That(reader.TryReadLatest(destination, out _), Is.False, "nothing published yet");

            for (byte value = 1; value <= VCamProtocol.SlotCount + 1; value++)
            {
                writer2.BeginWriteSlot().Fill(value);
                writer2.EndWriteSlot();
                Assert.That(reader.TryReadLatest(destination, out _), Is.True);
                Assert.That(destination, Has.All.EqualTo(value));
            }
        }
    }

    [Test]
    public void AllocatorSampleCount_RoundTrips()
    {
        using var writer = VCamRingBufferWriter.Create(16, 16, 60, 1, _path, allocatorSampleCount: 7);
        Assert.That(writer.AllocatorSampleCount, Is.EqualTo(7));

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            Assert.That(reader!.AllocatorSampleCount, Is.EqualTo(7));
        }
    }

    [Test]
    public void AllocatorSampleCount_OutOfRange_IsClampedByWriter()
    {
        using var writer = VCamRingBufferWriter.Create(16, 16, 60, 1, _path, allocatorSampleCount: 99);
        Assert.That(writer.AllocatorSampleCount, Is.EqualTo(VCamProtocol.MaxAllocatorSampleCount));
    }

    [Test]
    public void AllocatorSampleCount_ZeroInOldFiles_FallsBackToDefault()
    {
        // Simulate a file written before the field existed: valid header, zeroed field
        using (VCamRingBufferWriter.Create(16, 16, 60, 1, _path)) { }
        using (var stream = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            stream.Position = VCamProtocol.OffsetAllocatorSampleCount;
            stream.Write(new byte[4]);
        }

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            Assert.That(reader!.AllocatorSampleCount, Is.EqualTo(VCamProtocol.DefaultAllocatorSampleCount));
        }
    }

    [Test]
    public void Reuse_UpdatesAllocatorSampleCount()
    {
        using (VCamRingBufferWriter.Create(16, 16, 60, 1, _path, allocatorSampleCount: 4)) { }
        using var writer = VCamRingBufferWriter.Create(16, 16, 60, 1, _path, allocatorSampleCount: 8);
        Assert.That(writer.AllocatorSampleCount, Is.EqualTo(8));

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            Assert.That(reader!.AllocatorSampleCount, Is.EqualTo(8));
        }
    }

    [Test]
    public void Reuse_UpdatesFps()
    {
        using (VCamRingBufferWriter.Create(16, 16, 30, 1, _path)) { }
        using var writer = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        Assert.That(writer.FpsNumerator, Is.EqualTo(60));

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            Assert.That(reader!.FpsNumerator, Is.EqualTo(60));
        }
    }

    [Test]
    public void Reuse_RejectsHeaderMismatch_SameLength()
    {
        // Transposed dimensions produce the same file length but must not be reused
        var writer1 = VCamRingBufferWriter.Create(48, 64, 30, 1, _path);
        writer1.BeginWriteSlot().Fill(1);
        writer1.EndWriteSlot();
        writer1.Dispose();

        // No reader holds a mapping, so the recreate path succeeds (retry absorbs
        // the transient section teardown after writer1's own mapping was released)
        using var writer2 = CreateWithRetry(64, 48, 30, 1, _path);
        Assert.That(writer2.Width, Is.EqualTo(64));
        writer2.BeginWriteSlot().Fill(2);
        writer2.EndWriteSlot();

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            Assert.That(reader!.Width, Is.EqualTo(64));
            var destination = new byte[reader.SlotSizeInBytes];
            Assert.That(reader.TryReadLatest(destination, out var frameCounter), Is.True);
            Assert.That(frameCounter, Is.EqualTo(1), "recreate resets the frame counter");
        }
    }

    [Test]
    public void Recreate_DifferentSize_WhileReaderMapped_FailsWithUserMappedFile()
    {
        var writer1 = VCamRingBufferWriter.Create(64, 48, 30, 1, _path);
        writer1.BeginWriteSlot().Fill(1);
        writer1.EndWriteSlot();

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            writer1.Dispose();
            // A different size forces recreation, which truncates; the reader's live
            // mapping blocks that with ERROR_USER_MAPPED_FILE
            var exception = Assert.Throws<IOException>(() => VCamRingBufferWriter.Create(128, 96, 30, 1, _path));
            Assert.That(exception!.HResult, Is.EqualTo(ERROR_USER_MAPPED_FILE));
        }

        // With the mapping released, recreation succeeds (after the section teardown settles)
        using var writer2 = CreateWithRetry(128, 96, 30, 1, _path);
        Assert.That(writer2.Width, Is.EqualTo(128));
    }

    [Test]
    public void BadMagic_IsRejected()
    {
        File.WriteAllBytes(_path, new byte[VCamProtocol.HeaderSize + 1024]);
        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.False);
        Assert.That(reader, Is.Null);
    }

    [Test]
    public void MissingFile_IsRejected()
    {
        Assert.That(VCamRingBufferReader.TryOpen(out _, _path), Is.False);
    }

    [Test]
    public void TruncatedFile_IsRejected()
    {
        File.WriteAllBytes(_path, new byte[16]);
        Assert.That(VCamRingBufferReader.TryOpen(out _, _path), Is.False);
    }

    [Test]
    public void Staleness_TracksHeartbeat()
    {
        using var writer = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        writer.BeginWriteSlot().Fill(1);
        writer.EndWriteSlot();

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            Assert.That(reader!.IsStale(TimeSpan.FromMinutes(1)), Is.False);
            Thread.Sleep(50);
            Assert.That(reader.IsStale(TimeSpan.FromMilliseconds(1)), Is.True);
            writer.Heartbeat();
            Assert.That(reader.IsStale(TimeSpan.FromMilliseconds(40)), Is.False);
        }
    }

    /// <summary>
    /// Writer thread publishes frames continuously, each filled with a single byte
    /// value. Every successful read must return a uniformly filled buffer, anything
    /// mixed would be a torn read that the seqlock failed to detect.
    /// </summary>
    [Test]
    public void ConcurrentReads_AreNeverTorn()
    {
        using var writer = VCamRingBufferWriter.Create(128, 128, 60, 1, _path);
        writer.BeginWriteSlot().Fill(0);
        writer.EndWriteSlot();

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            var writerTask = Task.Run(() =>
            {
                byte value = 0;
                while (!stop.IsCancellationRequested)
                {
                    writer.BeginWriteSlot().Fill(value);
                    writer.EndWriteSlot();
                    value++;
                }
            });

            long successfulReads = 0, tornReads = 0;
            var destination = new byte[reader!.SlotSizeInBytes];
            while (!stop.IsCancellationRequested)
            {
                if (reader.TryReadLatest(destination, out _))
                {
                    successfulReads++;
                    var first = destination[0];
                    foreach (var b in destination)
                    {
                        if (b != first)
                        {
                            tornReads++;
                            break;
                        }
                    }
                }
            }
            writerTask.Wait();

            Assert.That(successfulReads, Is.GreaterThan(0));
            Assert.That(tornReads, Is.Zero);
        }
    }
}
