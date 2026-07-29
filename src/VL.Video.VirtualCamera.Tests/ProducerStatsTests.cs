using NUnit.Framework;

namespace VL.Video.VirtualCamera.Tests;

/// <summary>Tests for the producer side diagnostics counters.</summary>
[TestFixture]
public class ProducerStatsTests
{
    [Test]
    public void Report_ContainsRatesAndTimings()
    {
        var stats = new ProducerStats();
        for (var i = 0; i < 60; i++)
            stats.OnReceived();
        stats.OnHandoff(0.5);
        stats.OnHandoff(1.5);
        for (var i = 0; i < 19; i++)
            stats.OnWritten(2.0, contiguousSource: true);
        stats.OnWritten(4.0, contiguousSource: false);
        for (var i = 0; i < 40; i++)
            stats.OnDropped();

        var report = stats.ConsumeReport(elapsedSeconds: 2).Replace(',', '.');
        Assert.That(report, Does.Contain("in:30/s"));
        Assert.That(report, Does.Contain("written:10/s"));
        Assert.That(report, Does.Contain("dropped:20/s"));
        Assert.That(report, Does.Contain("block:0.03/1.50ms"), "block average over received, max preserved");
        Assert.That(report, Does.Contain("write:2.10/4.00ms"));
        Assert.That(report, Does.Contain("src:19c/1f"));
    }

    [Test]
    public void Report_ResetsAfterConsume()
    {
        var stats = new ProducerStats();
        stats.OnReceived();
        stats.OnWritten(10, contiguousSource: true);
        stats.ConsumeReport(1);

        var second = stats.ConsumeReport(1).Replace(',', '.');
        Assert.That(second, Does.Contain("in:0/s"));
        Assert.That(second, Does.Contain("written:0/s"));
        Assert.That(second, Does.Contain("write:0.00/0.00ms"));
    }

    [Test]
    public void Report_ToleratesZeroElapsed()
    {
        var stats = new ProducerStats();
        stats.OnReceived();
        Assert.DoesNotThrow(() => stats.ConsumeReport(0));
    }
}
