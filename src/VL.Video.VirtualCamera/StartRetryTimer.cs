#nullable enable
namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Paces start attempts of the virtual camera: the first check after
    /// construction or <see cref="Reset"/> always allows an attempt, afterwards
    /// attempts are spaced by the given interval. Time is passed in by the caller
    /// (Environment.TickCount64, milliseconds) so the logic is testable.
    /// This class has no VL dependencies and is linked into the test project.
    /// </summary>
    internal sealed class StartRetryTimer
    {
        private readonly long intervalMilliseconds;
        private long lastAttempt;

        public StartRetryTimer(long intervalMilliseconds)
        {
            this.intervalMilliseconds = intervalMilliseconds;
            Reset();
        }

        /// <summary>True when enough time has passed since the last attempt.</summary>
        public bool ShouldAttempt(long nowMilliseconds)
            => nowMilliseconds - lastAttempt >= intervalMilliseconds;

        /// <summary>Records an attempt, the next one is allowed one interval later.</summary>
        public void MarkAttempt(long nowMilliseconds)
            => lastAttempt = nowMilliseconds;

        /// <summary>
        /// Forgets the last attempt so the next check allows an immediate attempt.
        /// The sentinel is one interval in the past rather than long.MinValue,
        /// which would overflow the subtraction in <see cref="ShouldAttempt"/>.
        /// </summary>
        public void Reset()
            => lastAttempt = -intervalMilliseconds;
    }
}
#nullable restore
