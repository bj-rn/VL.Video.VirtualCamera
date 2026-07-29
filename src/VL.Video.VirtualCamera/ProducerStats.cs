#nullable enable
using System;

namespace VL.Video.VirtualCamera
{
    /// <summary>
    /// Accumulates producer side evidence for the node's Diagnostics pin: how many
    /// frames arrive from the video stream, how many reach the shared ring buffer,
    /// how long the handoff blocks the pushing (render) thread and how long the
    /// ring writes take. Consumed and reset roughly once per second. Thread safe,
    /// callers are the render thread (handoff) and the writer worker.
    /// BCL only and linked into the test project.
    /// </summary>
    internal sealed class ProducerStats
    {
        private readonly object gate = new();
        private long received;
        private long written;
        private long dropped;
        private long contiguousSources;
        private long copiedSources;
        private double blockMsTotal;
        private double blockMsMax;
        private double writeMsTotal;
        private double writeMsMax;

        /// <summary>A frame arrived from the video stream.</summary>
        public void OnReceived()
        {
            lock (gate)
                received++;
        }

        /// <summary>A pending frame was replaced by a newer one before it was written.</summary>
        public void OnDropped()
        {
            lock (gate)
                dropped++;
        }

        /// <summary>Time the pushing thread spent inside the handoff.</summary>
        public void OnHandoff(double milliseconds)
        {
            lock (gate)
            {
                blockMsTotal += milliseconds;
                blockMsMax = Math.Max(blockMsMax, milliseconds);
            }
        }

        /// <summary>A frame was written into the ring buffer.</summary>
        /// <param name="milliseconds">Duration of the complete write including any
        /// flattening copy.</param>
        /// <param name="contiguousSource">True when the source frame memory was
        /// contiguous (no CopyToAsync flattening pass was needed).</param>
        public void OnWritten(double milliseconds, bool contiguousSource)
        {
            lock (gate)
            {
                written++;
                if (contiguousSource)
                    contiguousSources++;
                else
                    copiedSources++;
                writeMsTotal += milliseconds;
                writeMsMax = Math.Max(writeMsMax, milliseconds);
            }
        }

        /// <summary>Formats the accumulated numbers as one line and starts over.</summary>
        /// <param name="elapsedSeconds">Length of the report interval.</param>
        public string ConsumeReport(double elapsedSeconds)
        {
            lock (gate)
            {
                if (elapsedSeconds <= 0)
                    elapsedSeconds = 1;
                var blockAvg = received > 0 ? blockMsTotal / received : 0;
                var writeAvg = written > 0 ? writeMsTotal / written : 0;
                var report =
                    $"in:{received / elapsedSeconds:F0}/s written:{written / elapsedSeconds:F0}/s dropped:{dropped / elapsedSeconds:F0}/s " +
                    $"block:{blockAvg:F2}/{blockMsMax:F2}ms write:{writeAvg:F2}/{writeMsMax:F2}ms " +
                    $"src:{contiguousSources}c/{copiedSources}f";

                received = 0;
                written = 0;
                dropped = 0;
                contiguousSources = 0;
                copiedSources = 0;
                blockMsTotal = 0;
                blockMsMax = 0;
                writeMsTotal = 0;
                writeMsMax = 0;
                return report;
            }
        }
    }
}
#nullable restore
