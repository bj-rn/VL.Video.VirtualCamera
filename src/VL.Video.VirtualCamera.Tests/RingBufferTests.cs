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

    [Test]
    public void SecondWriter_FailsWithSharingViolation()
    {
        using var writer = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        Assert.Throws<IOException>(() => VCamRingBufferWriter.Create(16, 16, 60, 1, _path));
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
