#nullable enable
using System;

namespace VL.Video.VirtualCamera.VCamSource
{
    /// <summary>
    /// Schedules sample delivery of the virtual camera stream on a fixed frame
    /// grid. A media source is the pacing element of a live capture pipeline; the
    /// pipeline requests samples as fast as it can and expects the source to
    /// deliver them at the advertised frame rate with evenly spaced timestamps.
    ///
    /// All times are 100 ns ticks injected by the caller (MFGetSystemTime), which
    /// keeps this class BCL only and unit testable. Due times are computed from an
    /// anchor plus an integer frame index so fractional rates (60000/1001) never
    /// accumulate rounding drift.
    /// </summary>
    internal sealed class SamplePacer
    {
        private const long TicksPerSecond = 10_000_000;

        private readonly long fpsNumerator;
        private readonly long fpsDenominator;
        private bool anchored;
        private long anchorTicks;
        private long frameIndex;

        public SamplePacer(int fpsNumerator, int fpsDenominator)
        {
            if (fpsNumerator <= 0)
                throw new ArgumentOutOfRangeException(nameof(fpsNumerator));
            if (fpsDenominator <= 0)
                throw new ArgumentOutOfRangeException(nameof(fpsDenominator));
            this.fpsNumerator = fpsNumerator;
            this.fpsDenominator = fpsDenominator;
        }

        /// <summary>Duration of one frame in 100 ns ticks (rounded down).</summary>
        public long FrameDurationTicks => TicksPerSecond * fpsDenominator / fpsNumerator;

        private long DueTicks => DueTicksAt(frameIndex);

        private long DueTicksAt(long index) => anchorTicks + TicksPerSecond * index * fpsDenominator / fpsNumerator;

        /// <summary>
        /// Ticks to wait before the next sample is due. Zero when unanchored (the
        /// first sample anchors the grid) or when the due time has passed. Clamped
        /// to two frame intervals so a clock anomaly can never stall delivery.
        /// </summary>
        public long GetWaitTicks(long now)
        {
            if (!anchored)
                return 0;
            var wait = DueTicks - now;
            if (wait <= 0)
                return 0;
            return Math.Min(wait, 2 * FrameDurationTicks);
        }

        /// <summary>
        /// Registers the delivery of one sample and returns its timestamp. The
        /// first sample, and a sample more than four frame intervals late, starts
        /// a new grid at now and is flagged as a discontinuity. A sample late by
        /// one interval or less gets its due time on the grid. A sample late by
        /// more than one interval skips the missed grid slots. It gets the due
        /// time of the latest slot that is not after now, so no burst of
        /// identical frames follows.
        /// </summary>
        public (long Timestamp, bool Discontinuity) Complete(long now)
        {
            if (!anchored || now - DueTicks > 4 * FrameDurationTicks)
            {
                anchored = true;
                anchorTicks = now;
                frameIndex = 1;
                return (now, true);
            }

            if (now - DueTicks > FrameDurationTicks)
            {
                while (DueTicksAt(frameIndex + 1) <= now)
                    frameIndex++;
            }

            var due = DueTicks;
            frameIndex++;
            return (due, false);
        }

        /// <summary>Forgets the grid; the next sample re-anchors.</summary>
        public void Reset()
        {
            anchored = false;
            frameIndex = 0;
        }
    }

    /// <summary>
    /// Accumulates request cadence evidence for the ETW trace: how the pipeline's
    /// RequestSample calls arrive, how often delivery had to wait for the frame
    /// grid and how often the grid was re-anchored. Consumed and reset by the
    /// periodic trace line. Thread safe, callers hit it from the frame server's
    /// request threads and the delivery thread.
    /// </summary>
    internal sealed class CadenceStats
    {
        private readonly object gate = new();
        private long requestCount;
        private bool hasLastRequest;
        private long lastRequestTicks;
        private long minInterval = long.MaxValue;
        private long maxInterval;
        private long intervalSum;
        private long intervalCount;
        private long waitCount;
        private long waitTicksTotal;
        private long reanchorCount;

        public void OnRequest(long now)
        {
            lock (gate)
            {
                if (hasLastRequest)
                {
                    var interval = now - lastRequestTicks;
                    minInterval = Math.Min(minInterval, interval);
                    maxInterval = Math.Max(maxInterval, interval);
                    intervalSum += interval;
                    intervalCount++;
                }
                hasLastRequest = true;
                lastRequestTicks = now;
                requestCount++;
            }
        }

        public void OnWait(long waitTicks)
        {
            lock (gate)
            {
                waitCount++;
                waitTicksTotal += waitTicks;
            }
        }

        public void OnReanchor()
        {
            lock (gate)
            {
                reanchorCount++;
            }
        }

        /// <summary>Formats the accumulated numbers and starts a new interval.</summary>
        public string ConsumeReport()
        {
            lock (gate)
            {
                var report = intervalCount > 0
                    ? $"req:{requestCount} interReq:{ToMs(minInterval):F1}/{ToMs(intervalSum / intervalCount):F1}/{ToMs(maxInterval):F1}ms waits:{waitCount} waitTotal:{ToMs(waitTicksTotal):F0}ms reanchors:{reanchorCount}"
                    : $"req:{requestCount} waits:{waitCount} reanchors:{reanchorCount}";

                requestCount = 0;
                minInterval = long.MaxValue;
                maxInterval = 0;
                intervalSum = 0;
                intervalCount = 0;
                waitCount = 0;
                waitTicksTotal = 0;
                reanchorCount = 0;
                // lastRequestTicks is kept so the first interval of the next report
                // stays meaningful
                return report;
            }
        }

        private static double ToMs(long ticks) => ticks / 10_000.0;
    }
}
#nullable restore
