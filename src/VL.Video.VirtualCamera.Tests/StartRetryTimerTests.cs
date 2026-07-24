using NUnit.Framework;

namespace VL.Video.VirtualCamera.Tests;

/// <summary>
/// Tests for the start attempt pacing of the VirtualCamera node. The overflow
/// regression is the bug that once kept the node silently at "Stopped": with a
/// long.MinValue sentinel the subtraction in ShouldAttempt wrapped around and
/// the first start attempt never happened.
/// </summary>
[TestFixture]
public class StartRetryTimerTests
{
    private const long Interval = 5000;

    [Test]
    public void FirstCheck_AllowsAttempt_EvenAtTimeZero()
    {
        var timer = new StartRetryTimer(Interval);
        // TickCount64 can be arbitrarily small right after boot
        Assert.That(timer.ShouldAttempt(0), Is.True);
        Assert.That(timer.ShouldAttempt(1), Is.True);
        Assert.That(timer.ShouldAttempt(long.MaxValue / 2), Is.True);
    }

    [Test]
    public void AfterAttempt_WaitsForTheInterval()
    {
        var timer = new StartRetryTimer(Interval);
        timer.MarkAttempt(1000);
        Assert.That(timer.ShouldAttempt(1000), Is.False);
        Assert.That(timer.ShouldAttempt(1000 + Interval - 1), Is.False);
        Assert.That(timer.ShouldAttempt(1000 + Interval), Is.True);
    }

    [Test]
    public void Reset_AllowsImmediateAttempt()
    {
        var timer = new StartRetryTimer(Interval);
        timer.MarkAttempt(1000);
        Assert.That(timer.ShouldAttempt(1001), Is.False);
        timer.Reset();
        Assert.That(timer.ShouldAttempt(1001), Is.True);
    }

    [Test]
    public void SentinelDoesNotOverflow()
    {
        // The regression: a long.MinValue sentinel makes now - lastAttempt wrap
        // to a large negative value for every realistic now
        var timer = new StartRetryTimer(Interval);
        timer.Reset();
        Assert.That(timer.ShouldAttempt(0), Is.True);
        Assert.That(timer.ShouldAttempt(Environment.TickCount64), Is.True);
    }
}
