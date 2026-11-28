using NUnit.Framework;
using VL.Video.VirtualCamera.VCamSource;

namespace VL.Video.VirtualCamera.Tests;

/// <summary>
/// Tests for the sample delivery pacing of the virtual camera stream. Times are
/// plain 100 ns tick values, no real clock involved.
/// </summary>
[TestFixture]
public class SamplePacerTests
{
    private const long Tick60 = 10_000_000 / 60; // 166666

    [Test]
    public void FirstComplete_Anchors_WithDiscontinuity()
    {
        var pacer = new SamplePacer(60, 1);
        Assert.That(pacer.GetWaitTicks(5_000_000), Is.Zero, "unanchored never waits");

        var (timestamp, discontinuity) = pacer.Complete(5_000_000);
        Assert.That(timestamp, Is.EqualTo(5_000_000));
        Assert.That(discontinuity, Is.True);
    }

    [Test]
    public void SteadyCadence_AdvancesOnTheGrid()
    {
        var pacer = new SamplePacer(60, 1);
        pacer.Complete(0);
        for (var n = 1; n <= 10; n++)
        {
            var due = 10_000_000L * n / 60;
            Assert.That(pacer.GetWaitTicks(due), Is.Zero);
            var (timestamp, discontinuity) = pacer.Complete(due);
            Assert.That(timestamp, Is.EqualTo(due));
            Assert.That(discontinuity, Is.False);
        }
    }

    [Test]
    public void EarlyRequest_Waits_AndStampsTheDueTime()
    {
        var pacer = new SamplePacer(60, 1);
        pacer.Complete(0);
        // 1 ms after the anchor, the next frame is due at ~16.7 ms
        Assert.That(pacer.GetWaitTicks(10_000), Is.EqualTo(Tick60 - 10_000));

        var (timestamp, _) = pacer.Complete(Tick60);
        Assert.That(timestamp, Is.EqualTo(Tick60), "stamped on the grid, not with now");
    }

    [Test]
    public void TwoIntervalsLate_SkipsMissedSlots_WithoutReanchor()
    {
        var pacer = new SamplePacer(60, 1);
        pacer.Complete(0);
        // Two intervals late is within the four interval tolerance
        var late = Tick60 * 3;
        var (timestamp, discontinuity) = pacer.Complete(late);
        Assert.That(discontinuity, Is.False);
        Assert.That(timestamp, Is.EqualTo(10_000_000L * 2 / 60), "latest grid slot not after now");
        // The next slot is in the future, so no burst follows
        Assert.That(pacer.GetWaitTicks(late), Is.GreaterThan(0));
    }

    [Test]
    public void OneIntervalLate_StampsTheDueTime_WithoutSkip()
    {
        var pacer = new SamplePacer(60, 1);
        pacer.Complete(0);
        var (timestamp, discontinuity) = pacer.Complete(Tick60 + pacer.FrameDurationTicks);
        Assert.That(discontinuity, Is.False);
        Assert.That(timestamp, Is.EqualTo(Tick60), "original grid slot");
    }

    [TestCase(60, 1, 2)]
    [TestCase(60, 1, 3)]
    [TestCase(60000, 1001, 2)]
    [TestCase(60000, 1001, 3)]
    public void SeveralIntervalsLate_SkipsToTheLatestSlot(int numerator, int denominator, int intervalsLate)
    {
        var pacer = new SamplePacer(numerator, denominator);
        const long anchor = 1_000_000;
        pacer.Complete(anchor);
        var interval = pacer.FrameDurationTicks;
        // Slot 1 is due one interval after the anchor; add a part of an interval
        var now = anchor + interval + intervalsLate * interval + interval / 2;

        var (timestamp, discontinuity) = pacer.Complete(now);
        Assert.That(discontinuity, Is.False);
        Assert.That(IsOnGrid(timestamp, anchor, numerator, denominator), Is.True, "on the grid");
        Assert.That(timestamp, Is.LessThanOrEqualTo(now));
        Assert.That(now - timestamp, Is.LessThan(interval));
        Assert.That(pacer.GetWaitTicks(now), Is.GreaterThan(0));
    }

    [TestCase(60, 1)]
    [TestCase(60000, 1001)]
    public void AfterSkip_LaterTimestamps_StayOnTheSameGrid(int numerator, int denominator)
    {
        var pacer = new SamplePacer(numerator, denominator);
        const long anchor = 1_000_000;
        pacer.Complete(anchor);
        var interval = pacer.FrameDurationTicks;
        var now = anchor + interval * 4 + interval / 2;
        var (previous, _) = pacer.Complete(now);
        Assert.That(IsOnGrid(previous, anchor, numerator, denominator), Is.True);

        for (var n = 0; n < 1000; n++)
        {
            now += pacer.GetWaitTicks(now);
            var (timestamp, discontinuity) = pacer.Complete(now);
            Assert.That(discontinuity, Is.False);
            Assert.That(IsOnGrid(timestamp, anchor, numerator, denominator), Is.True, $"sample {n}");
            Assert.That(timestamp, Is.GreaterThan(previous));
            previous = timestamp;
        }
    }

    [Test]
    public void MoreThanFourIntervalsLate_StartsNewGrid_WithDiscontinuity()
    {
        var pacer = new SamplePacer(60, 1);
        pacer.Complete(0);
        var now = Tick60 + 4 * pacer.FrameDurationTicks + 1;
        var (timestamp, discontinuity) = pacer.Complete(now);
        Assert.That(discontinuity, Is.True);
        Assert.That(timestamp, Is.EqualTo(now));
        Assert.That(pacer.GetWaitTicks(now), Is.EqualTo(Tick60), "new grid at now");
    }

    // True when ticks is the exact due time of a grid slot from the anchor
    private static bool IsOnGrid(long ticks, long anchor, int numerator, int denominator)
    {
        var offset = ticks - anchor;
        var index = offset * numerator / (10_000_000L * denominator);
        for (var i = index - 1; i <= index + 1; i++)
        {
            if (i >= 0 && 10_000_000L * i * denominator / numerator == offset)
                return true;
        }
        return false;
    }

    [Test]
    public void LateBeyondTolerance_Reanchors_Once()
    {
        var pacer = new SamplePacer(60, 1);
        pacer.Complete(0);
        var veryLate = Tick60 * 6;
        var (timestamp, discontinuity) = pacer.Complete(veryLate);
        Assert.That(discontinuity, Is.True);
        Assert.That(timestamp, Is.EqualTo(veryLate));

        var (next, nextDiscontinuity) = pacer.Complete(veryLate + Tick60);
        Assert.That(nextDiscontinuity, Is.False);
        Assert.That(next, Is.EqualTo(veryLate + Tick60), "new grid");
    }

    [Test]
    public void Wait_IsClampedToTwoIntervals()
    {
        var pacer = new SamplePacer(60, 1);
        pacer.Complete(1_000_000_000);
        // A clock anomaly makes now far earlier than the anchor
        Assert.That(pacer.GetWaitTicks(0), Is.EqualTo(2 * Tick60));
    }

    [Test]
    public void Reset_Reanchors()
    {
        var pacer = new SamplePacer(60, 1);
        pacer.Complete(0);
        pacer.Complete(Tick60);
        pacer.Reset();
        Assert.That(pacer.GetWaitTicks(Tick60 * 2), Is.Zero);
        var (timestamp, discontinuity) = pacer.Complete(Tick60 * 2);
        Assert.That(discontinuity, Is.True);
        Assert.That(timestamp, Is.EqualTo(Tick60 * 2));
    }

    [Test]
    public void NtscRate_HasNoCumulativeDrift()
    {
        var pacer = new SamplePacer(60000, 1001);
        pacer.Complete(0);
        long timestamp = 0;
        const int frames = 100_000;
        for (var n = 1; n <= frames; n++)
        {
            var due = 10_000_000L * n * 1001 / 60000;
            (timestamp, _) = pacer.Complete(due);
            Assert.That(timestamp, Is.EqualTo(due).Within(1));
        }
        // 100000 frames at 60000/1001 fps span 1668.33 seconds
        Assert.That(timestamp, Is.EqualTo(10_000_000L * frames * 1001 / 60000).Within(1));
    }

    [Test]
    public void Timestamps_AreMonotonicallyNonDecreasing()
    {
        var pacer = new SamplePacer(60, 1);
        var now = 0L;
        var previous = long.MinValue;
        var random = new Random(7);
        for (var n = 0; n < 1000; n++)
        {
            // Mix of early, on time, late and very late arrivals
            now += random.Next(0, (int)(Tick60 * 5));
            var (timestamp, _) = pacer.Complete(now);
            Assert.That(timestamp, Is.GreaterThanOrEqualTo(previous));
            previous = timestamp;
        }
    }

    [Test]
    public void CadenceStats_AccumulateAndReset()
    {
        var stats = new CadenceStats();
        stats.OnRequest(0);
        stats.OnRequest(Tick60);          // interval 16.7 ms
        stats.OnRequest(Tick60 * 3);      // interval 33.3 ms
        stats.OnWait(Tick60 / 2);
        stats.OnWait(Tick60 / 2);
        stats.OnReanchor();

        var report = stats.ConsumeReport();
        var invariant = report.Replace(',', '.');
        Assert.That(invariant, Does.Contain("req:3"));
        Assert.That(invariant, Does.Contain("interReq:16.7/25.0/33.3ms"));
        Assert.That(invariant, Does.Contain("waits:2"));
        Assert.That(invariant, Does.Contain("waitTotal:17ms"));
        Assert.That(invariant, Does.Contain("reanchors:1"));

        // Reset, but the last request time carries over into the next interval
        stats.OnRequest(Tick60 * 4);
        var second = stats.ConsumeReport().Replace(',', '.');
        Assert.That(second, Does.Contain("req:1"));
        Assert.That(second, Does.Contain("interReq:16.7/16.7/16.7ms"));
        Assert.That(second, Does.Contain("reanchors:0"));
    }
}
