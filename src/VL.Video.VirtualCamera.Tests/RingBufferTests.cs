using NUnit.Framework;

namespace VL.Video.VirtualCamera.Tests;

/// <summary>
/// Unit tests for the shared configuration file (writer and reader) of protocol
/// version 2 and the writer's attachment to the frame section. These run on any
/// Windows version, no virtual camera or vvvv installation is involved. The
/// frame transport itself is covered by <see cref="FrameSectionTests"/>.
/// </summary>
[TestFixture]
public class RingBufferTests
{
    private string _path = null!;
    private string _sectionName = null!;

    [SetUp]
    public void SetUp()
    {
        _path = Path.Combine(Path.GetTempPath(), $"vlvcam-test-{Guid.NewGuid():N}.bin");
        _sectionName = $"vlvcam-test-{Guid.NewGuid():N}";
    }

    [TearDown]
    public void TearDown()
    {
        try { File.Delete(_path); } catch { }
    }

    private const int ERROR_SHARING_VIOLATION = unchecked((int)0x80070020);

    [Test]
    public void File_HasFixedHeaderOnlySize()
    {
        using (VCamRingBufferWriter.Create(1920, 1080, 60, 1, _path)) { }
        Assert.That(new FileInfo(_path).Length, Is.EqualTo(VCamProtocol.HeaderSize),
            "the file never contains frame data");
    }

    [Test]
    public void ConfigRoundTrip()
    {
        using var writer = VCamRingBufferWriter.Create(64, 48, 30, 1, _path);
        Assert.That(writer.SlotSizeInBytes, Is.EqualTo(64 * 48 * 4));

        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        using (reader)
        {
            Assert.That(reader!.Width, Is.EqualTo(64));
            Assert.That(reader.Height, Is.EqualTo(48));
            Assert.That(reader.FpsNumerator, Is.EqualTo(30));
            Assert.That(reader.FpsDenominator, Is.EqualTo(1));
            Assert.That(reader.SlotCount, Is.EqualTo(VCamProtocol.SlotCount));
            Assert.That(reader.SlotSizeInBytes, Is.EqualTo(writer.SlotSizeInBytes));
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
        var exception = Assert.Throws<IOException>(() => VCamRingBufferWriter.Create(16, 16, 60, 1, _path));
        Assert.That(exception!.HResult, Is.EqualTo(ERROR_SHARING_VIOLATION));
    }

    [Test]
    public void SecondWriter_AgainstReusedFile_FailsWithSharingViolation()
    {
        using (VCamRingBufferWriter.Create(16, 16, 60, 1, _path)) { }
        // This writer takes the in place rewrite path (file exists at the fixed size)
        using var reused = VCamRingBufferWriter.Create(16, 16, 60, 1, _path);
        var exception = Assert.Throws<IOException>(() => VCamRingBufferWriter.Create(16, 16, 60, 1, _path));
        Assert.That(exception!.HResult, Is.EqualTo(ERROR_SHARING_VIOLATION));
    }

    [Test]
    public void SizeChange_RewritesInPlace_WhileReaderMapped()
    {
        // In version 1 a size change had to recreate the file, which readers with
        // live mappings blocked (ERROR_USER_MAPPED_FILE). In version 2 the header
        // is rewritten in place, so a mapped reader can never block a writer.
        using (VCamRingBufferWriter.Create(64, 48, 30, 1, _path)) { }
        Assert.That(VCamRingBufferReader.TryOpen(out var oldReader, _path), Is.True);
        using (oldReader)
        {
            using var writer = VCamRingBufferWriter.Create(128, 96, 60, 1, _path);
            Assert.That(writer.Width, Is.EqualTo(128));

            Assert.That(VCamRingBufferReader.TryOpen(out var newReader, _path), Is.True);
            using (newReader)
            {
                Assert.That(newReader!.Width, Is.EqualTo(128));
                Assert.That(newReader.Height, Is.EqualTo(96));
                Assert.That(newReader.FpsNumerator, Is.EqualTo(60));
            }
        }
        Assert.That(new FileInfo(_path).Length, Is.EqualTo(VCamProtocol.HeaderSize));
    }

    [Test]
    public void VersionOneFile_IsRecreatedAtTheFixedSize()
    {
        // A leftover file of protocol version 1 still contains frame slots and is
        // larger than the header; the writer recreates it at the fixed size
        File.WriteAllBytes(_path, new byte[VCamProtocol.HeaderSize + 3 * 16 * 16 * 4]);
        using (VCamRingBufferWriter.Create(16, 16, 60, 1, _path)) { }
        Assert.That(new FileInfo(_path).Length, Is.EqualTo(VCamProtocol.HeaderSize));
        Assert.That(VCamRingBufferReader.TryOpen(out var reader, _path), Is.True);
        reader!.Dispose();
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
    public void AllocatorSampleCount_Zero_FallsBackToDefault()
    {
        // A zeroed field (foreign or corrupt writer) must not reach the allocator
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
    public void Rewrite_UpdatesAllocatorSampleCount()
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
    public void Rewrite_UpdatesFps()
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
    public void BadMagic_IsRejected()
    {
        File.WriteAllBytes(_path, new byte[VCamProtocol.HeaderSize]);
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

    [Test]
    public void WithoutSection_WritingIsRejected()
    {
        using var writer = VCamRingBufferWriter.Create(16, 16, 60, 1, _path, sectionName: _sectionName);
        Assert.That(writer.SectionAttached, Is.False);
        Assert.That(writer.TryAttachSection(), Is.False, "no media source created the section yet");
        Assert.Throws<InvalidOperationException>(() => writer.BeginWriteSlot());
    }

    [Test]
    public void WriterAndSection_EndToEnd()
    {
        // The media source creates the (zeroed) section, the writer attaches to it
        // and takes it over, a consumer reads the frames through its own mapping
        using var created = VCamFrameSection.CreateLocal(_sectionName, 64, 48);
        using var writer = VCamRingBufferWriter.Create(64, 48, 30, 1, _path, sectionName: _sectionName);
        Assert.That(writer.TryAttachSection(), Is.True);
        Assert.That(writer.SectionAttached, Is.True);

        var frame = new byte[writer.SlotSizeInBytes];
        for (var i = 0; i < frame.Length; i++)
            frame[i] = (byte)(i % 251);
        frame.CopyTo(writer.BeginWriteSlot());
        writer.EndWriteSlot();

        using var consumer = VCamFrameSection.TryOpen(_sectionName, 64, 48, writable: false);
        Assert.That(consumer, Is.Not.Null);
        var destination = new byte[consumer!.SlotSizeInBytes];
        Assert.That(consumer.TryReadLatest(destination, out var frameCounter), Is.True);
        Assert.That(frameCounter, Is.EqualTo(1));
        Assert.That(destination, Is.EqualTo(frame));
        Assert.That(consumer.WriterGeneration, Is.EqualTo(1));
    }
}
