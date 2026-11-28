using NUnit.Framework;

namespace VL.Video.VirtualCamera.Tests;

/// <summary>
/// Unit tests for the pagefile backed frame section of protocol version 2. The
/// tests use session local section names (no Global prefix), which need no
/// privilege and no Frame Server, so they run on any Windows version.
/// </summary>
[TestFixture]
public class FrameSectionTests
{
    private string _name = null!;

    [SetUp]
    public void SetUp()
    {
        _name = $"vlvcam-test-{Guid.NewGuid():N}";
    }

    [Test]
    public void SectionName_EncodesVersionAndDimensions()
    {
        Assert.That(VCamProtocol.SectionName(1920, 1080), Is.EqualTo(@"Global\vvvv-vcam0-v2-1920x1080"));
        Assert.That(VCamProtocol.SectionName(1280, 720, prefix: ""), Is.EqualTo("vvvv-vcam0-v2-1280x720"));
        Assert.That(VCamProtocol.SectionName(1920, 1080), Is.Not.EqualTo(VCamProtocol.SectionName(1080, 1920)),
            "transposed dimensions address different sections");
    }

    [Test]
    public void MissingSection_OpenReturnsNull()
    {
        Assert.That(VCamFrameSection.TryOpen(_name, 64, 48, writable: false), Is.Null);
    }

    [Test]
    public void FreshSection_IsNotInitialized_AndServesNothing()
    {
        // A freshly created section is zeroed memory. Slot index 0 would look
        // published if the zeroes were interpreted, so nothing may be served
        // before a writer initialized the header and set the magic.
        using var created = VCamFrameSection.CreateLocal(_name, 64, 48);
        Assert.That(created.IsInitialized, Is.False);

        using var reader = VCamFrameSection.TryOpen(_name, 64, 48, writable: false);
        Assert.That(reader, Is.Not.Null);
        Assert.That(reader!.IsInitialized, Is.False);
        var destination = new byte[reader.SlotSizeInBytes];
        Assert.That(reader.TryReadLatest(destination, out _), Is.False);
    }

    [Test]
    public void AttachAsWriter_Fresh_InitializesWithGenerationOne()
    {
        using var writer = VCamFrameSection.CreateLocal(_name, 64, 48);
        writer.AttachAsWriter();
        Assert.That(writer.IsInitialized, Is.True);
        Assert.That(writer.WriterGeneration, Is.EqualTo(1));

        using var reader = VCamFrameSection.TryOpen(_name, 64, 48, writable: false);
        Assert.That(reader!.IsInitialized, Is.True);
        var destination = new byte[reader.SlotSizeInBytes];
        Assert.That(reader.TryReadLatest(destination, out _), Is.False, "no frame published yet");
    }

    [Test]
    public void RoundTrip_SingleFrame()
    {
        using var writer = VCamFrameSection.CreateLocal(_name, 64, 48);
        writer.AttachAsWriter();
        Assert.That(writer.SlotSizeInBytes, Is.EqualTo(64 * 48 * 4));

        var frame = new byte[writer.SlotSizeInBytes];
        for (var i = 0; i < frame.Length; i++)
            frame[i] = (byte)(i % 251);
        frame.CopyTo(writer.BeginWriteSlot());
        writer.EndWriteSlot();

        using var reader = VCamFrameSection.TryOpen(_name, 64, 48, writable: false);
        Assert.That(reader, Is.Not.Null);
        var destination = new byte[reader!.SlotSizeInBytes];
        Assert.That(reader.TryReadLatest(destination, out var frameCounter), Is.True);
        Assert.That(frameCounter, Is.EqualTo(1));
        Assert.That(destination, Is.EqualTo(frame));
    }

    [Test]
    public void ReaderSeesLatestFrame()
    {
        using var writer = VCamFrameSection.CreateLocal(_name, 16, 16);
        writer.AttachAsWriter();
        for (byte value = 1; value <= 5; value++)
        {
            writer.BeginWriteSlot().Fill(value);
            writer.EndWriteSlot();
        }

        using var reader = VCamFrameSection.TryOpen(_name, 16, 16, writable: false);
        var destination = new byte[reader!.SlotSizeInBytes];
        Assert.That(reader.TryReadLatest(destination, out var frameCounter), Is.True);
        Assert.That(frameCounter, Is.EqualTo(5));
        Assert.That(destination, Has.All.EqualTo(5));
    }

    [Test]
    public void Reattach_SanitizesRingAndContinuesCounter()
    {
        var writer1 = VCamFrameSection.CreateLocal(_name, 16, 16);
        writer1.AttachAsWriter();
        writer1.BeginWriteSlot().Fill(1);
        writer1.EndWriteSlot();
        // Simulate a crash mid write: the slot sequence stays odd
        writer1.BeginWriteSlot().Fill(99);

        // A reader handle keeps the section alive across the writer generations
        using var reader = VCamFrameSection.TryOpen(_name, 16, 16, writable: false);
        Assert.That(reader, Is.Not.Null);
        writer1.Dispose();

        using var writer2 = VCamFrameSection.TryOpen(_name, 16, 16, writable: true);
        Assert.That(writer2, Is.Not.Null);
        writer2!.AttachAsWriter();
        Assert.That(writer2.WriterGeneration, Is.EqualTo(2));

        var destination = new byte[reader!.SlotSizeInBytes];
        Assert.That(reader.TryReadLatest(destination, out _), Is.False,
            "published slot is withdrawn on takeover");

        for (byte value = 1; value <= VCamProtocol.SlotCount + 1; value++)
        {
            writer2.BeginWriteSlot().Fill(value);
            writer2.EndWriteSlot();
            Assert.That(reader.TryReadLatest(destination, out var frameCounter), Is.True);
            Assert.That(destination, Has.All.EqualTo(value));
            Assert.That(frameCounter, Is.EqualTo(1 + value), "counter continues across generations");
        }
    }

    [Test]
    public void ReadLatest_NoPublishedFrame_ReturnsNoFrame()
    {
        using var writer = VCamFrameSection.CreateLocal(_name, 16, 16);
        using var reader = VCamFrameSection.TryOpen(_name, 16, 16, writable: false);
        var destination = new byte[reader!.SlotSizeInBytes];
        destination.AsSpan().Fill(0xAB);
        int lastSlot = -1;
        long lastSequence = 0;

        Assert.That(reader.ReadLatest(destination, ref lastSlot, ref lastSequence, out _),
            Is.EqualTo(VCamReadResult.NoFrame), "section not initialized");

        writer.AttachAsWriter();
        Assert.That(reader.ReadLatest(destination, ref lastSlot, ref lastSequence, out _),
            Is.EqualTo(VCamReadResult.NoFrame), "no frame published yet");
        Assert.That(lastSlot, Is.EqualTo(-1));
        Assert.That(destination, Has.All.EqualTo(0xAB));
    }

    [Test]
    public void ReadLatest_SecondReadWithoutWrite_IsUnchangedAndKeepsDestination()
    {
        using var writer = VCamFrameSection.CreateLocal(_name, 16, 16);
        writer.AttachAsWriter();
        writer.BeginWriteSlot().Fill(7);
        writer.EndWriteSlot();

        using var reader = VCamFrameSection.TryOpen(_name, 16, 16, writable: false);
        var destination = new byte[reader!.SlotSizeInBytes];
        int lastSlot = -1;
        long lastSequence = 0;

        Assert.That(reader.ReadLatest(destination, ref lastSlot, ref lastSequence, out var frameCounter),
            Is.EqualTo(VCamReadResult.Copied));
        Assert.That(frameCounter, Is.EqualTo(1));
        Assert.That(destination, Has.All.EqualTo(7));
        var slotAfterCopy = lastSlot;
        var sequenceAfterCopy = lastSequence;

        destination.AsSpan().Fill(0xAB);
        Assert.That(reader.ReadLatest(destination, ref lastSlot, ref lastSequence, out _),
            Is.EqualTo(VCamReadResult.Unchanged));
        Assert.That(destination, Has.All.EqualTo(0xAB), "an unchanged read does not touch the destination");
        Assert.That(lastSlot, Is.EqualTo(slotAfterCopy));
        Assert.That(lastSequence, Is.EqualTo(sequenceAfterCopy));
    }

    [Test]
    public void ReadLatest_AfterNewWrite_CopiesNewContent()
    {
        using var writer = VCamFrameSection.CreateLocal(_name, 16, 16);
        writer.AttachAsWriter();
        writer.BeginWriteSlot().Fill(1);
        writer.EndWriteSlot();

        using var reader = VCamFrameSection.TryOpen(_name, 16, 16, writable: false);
        var destination = new byte[reader!.SlotSizeInBytes];
        int lastSlot = -1;
        long lastSequence = 0;
        Assert.That(reader.ReadLatest(destination, ref lastSlot, ref lastSequence, out _),
            Is.EqualTo(VCamReadResult.Copied));
        var firstSlot = lastSlot;

        writer.BeginWriteSlot().Fill(2);
        writer.EndWriteSlot();
        Assert.That(reader.ReadLatest(destination, ref lastSlot, ref lastSequence, out var frameCounter),
            Is.EqualTo(VCamReadResult.Copied));
        Assert.That(frameCounter, Is.EqualTo(2));
        Assert.That(destination, Has.All.EqualTo(2));
        Assert.That(lastSlot, Is.Not.EqualTo(firstSlot), "the writer never writes the published slot");
    }

    /// <summary>
    /// With 3 slots the writer uses the slots 0, 1, 2, 0. After three more
    /// writes the published slot index is the same as before, only the sequence
    /// differs. The read must still copy.
    /// </summary>
    [Test]
    public void ReadLatest_SameSlotIndexNewSequence_Copies()
    {
        using var writer = VCamFrameSection.CreateLocal(_name, 16, 16);
        writer.AttachAsWriter();
        writer.BeginWriteSlot().Fill(1);
        writer.EndWriteSlot();

        using var reader = VCamFrameSection.TryOpen(_name, 16, 16, writable: false);
        var destination = new byte[reader!.SlotSizeInBytes];
        int lastSlot = -1;
        long lastSequence = 0;
        Assert.That(reader.ReadLatest(destination, ref lastSlot, ref lastSequence, out _),
            Is.EqualTo(VCamReadResult.Copied));
        var firstSlot = lastSlot;
        var firstSequence = lastSequence;

        for (byte value = 2; value <= 1 + VCamProtocol.SlotCount; value++)
        {
            writer.BeginWriteSlot().Fill(value);
            writer.EndWriteSlot();
        }

        Assert.That(reader.ReadLatest(destination, ref lastSlot, ref lastSequence, out var frameCounter),
            Is.EqualTo(VCamReadResult.Copied));
        Assert.That(frameCounter, Is.EqualTo(1 + VCamProtocol.SlotCount));
        Assert.That(destination, Has.All.EqualTo(1 + VCamProtocol.SlotCount));
        Assert.That(lastSlot, Is.EqualTo(firstSlot), "the writer publishes the same slot index again");
        Assert.That(lastSequence, Is.Not.EqualTo(firstSequence));
    }

    [Test]
    public void ReadLatest_DestinationTooSmall_Throws()
    {
        using var writer = VCamFrameSection.CreateLocal(_name, 16, 16);
        writer.AttachAsWriter();
        writer.BeginWriteSlot().Fill(1);
        writer.EndWriteSlot();

        var destination = new byte[writer.SlotSizeInBytes - 1];
        int lastSlot = -1;
        long lastSequence = 0;
        Assert.Throws<ArgumentException>(() =>
            writer.ReadLatest(destination, ref lastSlot, ref lastSequence, out _));
    }

    [Test]
    public void WrongSizeSection_OpenReturnsNull()
    {
        // A smaller section under the expected name (a squatter or stale layout)
        // must not be mapped at the expected size
        using var small = VCamFrameSection.CreateLocal(_name, 16, 16);
        Assert.That(VCamFrameSection.TryOpen(_name, 1920, 1080, writable: false), Is.Null);
    }

    /// <summary>
    /// Writer publishes frames continuously, each filled with a single byte value.
    /// Every successful read must return a uniformly filled buffer, anything mixed
    /// would be a torn read that the seqlock failed to detect.
    /// </summary>
    [Test]
    public void ConcurrentReads_AreNeverTorn()
    {
        using var writer = VCamFrameSection.CreateLocal(_name, 128, 128);
        writer.AttachAsWriter();
        writer.BeginWriteSlot().Fill(0);
        writer.EndWriteSlot();

        using var reader = VCamFrameSection.TryOpen(_name, 128, 128, writable: false);
        Assert.That(reader, Is.Not.Null);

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

    /// <summary>
    /// Like <see cref="ConcurrentReads_AreNeverTorn"/> with <see cref="VCamFrameSection.ReadLatest"/>:
    /// a result of Copied is never a torn frame.
    /// </summary>
    [Test]
    public void ConcurrentReadLatest_CopiedIsNeverTorn()
    {
        using var writer = VCamFrameSection.CreateLocal(_name, 128, 128);
        writer.AttachAsWriter();
        writer.BeginWriteSlot().Fill(0);
        writer.EndWriteSlot();

        using var reader = VCamFrameSection.TryOpen(_name, 128, 128, writable: false);
        Assert.That(reader, Is.Not.Null);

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

        long copiedReads = 0, tornReads = 0;
        int lastSlot = -1;
        long lastSequence = 0;
        var destination = new byte[reader!.SlotSizeInBytes];
        while (!stop.IsCancellationRequested)
        {
            if (reader.ReadLatest(destination, ref lastSlot, ref lastSequence, out _) == VCamReadResult.Copied)
            {
                copiedReads++;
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

        Assert.That(copiedReads, Is.GreaterThan(0));
        Assert.That(tornReads, Is.Zero);
    }
}
