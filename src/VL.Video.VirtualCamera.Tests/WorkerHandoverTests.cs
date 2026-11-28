using NUnit.Framework;

namespace VL.Video.VirtualCamera.Tests;

/// <summary>
/// Tests for the ownership handover between the VirtualCamera node and its
/// writer thread. Exactly one side must dispose the resources.
/// </summary>
[TestFixture]
public class WorkerHandoverTests
{
    [Test]
    public void ThreadEndsFirst_OwnerDisposes()
    {
        var handover = new WorkerHandover();
        Assert.That(handover.Finish(), Is.False, "The thread must not dispose");
        Assert.That(handover.Abandon(), Is.False, "The owner must dispose");
        Assert.That(handover.IsAbandoned, Is.False);
    }

    [Test]
    public void TimeoutFirst_ThreadDisposes()
    {
        var handover = new WorkerHandover();
        Assert.That(handover.Abandon(), Is.True, "The owner must not dispose");
        Assert.That(handover.IsAbandoned, Is.True);
        Assert.That(handover.Finish(), Is.True, "The thread must dispose");
    }

    [Test]
    public void NewHandover_IsNotAbandoned()
    {
        Assert.That(new WorkerHandover().IsAbandoned, Is.False);
    }

    [Test]
    public void ConcurrentFinishAndAbandon_GiveExactlyOneOwner()
    {
        for (var i = 0; i < 2000; i++)
        {
            var handover = new WorkerHandover();
            var owners = 0;
            using var start = new Barrier(2);
            var thread = new Thread(() =>
            {
                start.SignalAndWait();
                if (handover.Finish())
                    Interlocked.Increment(ref owners);
            });
            thread.Start();
            start.SignalAndWait();
            // Abandon returns true when the thread owns the resources
            if (!handover.Abandon())
                Interlocked.Increment(ref owners);
            thread.Join();
            Assert.That(owners, Is.EqualTo(1), $"Iteration {i}");
        }
    }
}
