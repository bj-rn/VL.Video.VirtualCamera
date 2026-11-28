#nullable enable
namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Decides who disposes the resources of a worker thread: the owner that
    /// stops the thread, or the thread itself. The state goes from running to
    /// finished (the thread ended) or to abandoned (the owner gave up waiting).
    /// One atomic change decides the owner, so exactly one side disposes.
    /// This class has no VL dependencies and is linked into the test project.
    /// </summary>
    internal sealed class WorkerHandover
    {
        private const int Running = 0;
        private const int Finished = 1;
        private const int Abandoned = 2;

        private int state = Running;

        /// <summary>True after the owner abandoned the worker.</summary>
        public bool IsAbandoned => Volatile.Read(ref state) == Abandoned;

        /// <summary>
        /// The worker calls this when its loop ends. Returns true when the owner
        /// abandoned the worker. The worker must then dispose the resources.
        /// </summary>
        public bool Finish()
            => Interlocked.CompareExchange(ref state, Finished, Running) == Abandoned;

        /// <summary>
        /// The owner calls this after it stopped waiting for the worker. Returns
        /// true when the worker still runs and now owns the resources. Returns
        /// false when the worker finished. The owner must then dispose the resources.
        /// </summary>
        public bool Abandon()
            => Interlocked.CompareExchange(ref state, Abandoned, Running) == Running;
    }
}
#nullable restore
