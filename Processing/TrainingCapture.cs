using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace AngleMonitorWPF.Realtime
{
    internal struct PlotSample
    {
        public SessionDataPoint Data;
        public long Received;
        public long Segment;
    }

    internal sealed class TrainingCapture
    {
        public const int Capacity = 2048;
        public const int SessionLimit = 1000000;
        private readonly object gate = new object();
        private readonly PlotSample[] ring = new PlotSample[Capacity];
        private int first, count;
        private double peak, valley;
        private int phase;
        private int reps;
        private readonly int[] bins = new int[8];
        private double minDelta, noise;
        private double activeTime, lastTime;
        private long previousArrival, segment;
        private long intervals, received, invalid, rejected, missing, plotEvictions, omitted;
        private int ringPeak;
        private double intervalMean, intervalM2, processingMilliseconds;
        private long sequencedSamples;
        private bool gamePaused, skipInterval;
        public DateTime StartedAt { get; } = DateTime.Now;
        public long Origin { get; } = Stopwatch.GetTimestamp();
        public DateTime LastSampleAt { get; private set; }
        // Only consumed by persistence after the worker has stopped.
        public List<SessionDataPoint> Samples { get; } = new List<SessionDataPoint>();

        public TrainingCapture(double minDelta, double noise)
        {
            this.minDelta = minDelta;
            this.noise = noise;
        }

        public void RejectFrame() { lock (gate) invalid++; }
        public void RejectSequence() { lock (gate) rejected++; }

        public void SetCriteria(double delta, double margin)
        {
            lock (gate)
            {
                if (minDelta == delta && noise == margin) return;
                minDelta = delta;
                noise = margin;
                phase = 0;
            }
        }

        public void SetGamePaused(bool paused)
        {
            lock (gate)
            {
                if (gamePaused == paused) return;
                gamePaused = paused;
                skipInterval = true;
                phase = 0;
            }
        }

        public void ResetCounters()
        {
            lock (gate)
            {
                reps = 0;
                activeTime = 0;
                phase = 0;
                Array.Clear(bins, 0, bins.Length);
            }
        }

        public void Add(AngleFrame frame, double time, bool gap, uint lost, long arrival, long processingStart)
        {
            var point = new SessionDataPoint { Time = time, Angle = frame.Angle, Discontinuity = gap };
            lock (gate)
            {
                if (previousArrival != 0 && !gap)
                {
                    double interval = Seconds(arrival - previousArrival) * 1000;
                    intervals++;
                    double delta = interval - intervalMean;
                    intervalMean += delta / intervals;
                    intervalM2 += delta * (interval - intervalMean);
                }
                if (frame.Sequenced) sequencedSamples++;
                missing += lost;
                if (received > 0 && !gap && !gamePaused && !skipInterval) activeTime += time - lastTime;
                skipInterval = false;
                received++;
                previousArrival = arrival;
                lastTime = time;
                LastSampleAt = StartedAt.AddSeconds(Seconds(arrival - Origin));

                if (Samples.Count < SessionLimit) Samples.Add(point);
                else omitted++;

                if (gap)
                {
                    phase = 0;
                    segment++;
                }
                if (!gamePaused)
                {
                    if (received == 1)
                    {
                        peak = frame.Angle;
                        phase = 2;
                    }
                    else CountRep(frame.Angle);
                }
                while (count > 0 && (count == Capacity || ring[first].Data.Time < time - 10))
                {
                    if (count == Capacity && ring[first].Data.Time >= time - 10) plotEvictions++;
                    first = (first + 1) % Capacity;
                    count--;
                }
                ring[(first + count) % Capacity] = new PlotSample { Data = point, Received = arrival, Segment = segment };
                count++;
                ringPeak = Math.Max(ringPeak, count);
                processingMilliseconds += Seconds(Stopwatch.GetTimestamp() - processingStart) * 1000;
            }
        }

        // Keep the original peak/valley thresholds. After a gap, establish a new
        // valley and rise before arming the peak so a partial rep cannot be joined.
        private void CountRep(double angle)
        {
            if (phase == 0)
            {
                valley = angle;
                phase = 1;
                return;
            }
            if (phase == 1)
            {
                valley = Math.Min(valley, angle);
                if (angle > valley && angle - valley >= noise)
                {
                    peak = angle;
                    phase = 2;
                }
                return;
            }
            if (phase == 2)
            {
                if (angle > peak) peak = angle;
                else if (peak - angle >= noise)
                {
                    valley = angle;
                    phase = 3;
                }
                return;
            }
            if (angle < valley) valley = angle;
            else if (angle - valley >= noise)
            {
                if (peak - valley >= minDelta)
                {
                    reps++;
                    bins[Math.Max(0, Math.Min(7, (int)(peak / 20.0)))]++;
                }
                peak = angle;
                phase = 2;
            }
        }

        public CaptureSnapshot Read(PlotSample[] plot, int[] histogram)
        {
            lock (gate)
            {
                if (plot != null)
                    for (int i = 0; i < count; i++) plot[i] = ring[(first + i) % Capacity];
                if (histogram != null) Array.Copy(bins, histogram, bins.Length);
                return new CaptureSnapshot
                {
                    Latest = count == 0 ? default(PlotSample) : ring[(first + count - 1) % Capacity],
                    Count = count, Reps = reps, ActiveTime = activeTime,
                    Received = received, Invalid = invalid, Missing = missing, Rejected = rejected,
                    Interval = intervalMean, Jitter = intervals > 1 ? Math.Sqrt(intervalM2 / (intervals - 1)) : 0,
                    ProcessingMs = received == 0 ? 0 : processingMilliseconds / received,
                    Sequenced = sequencedSamples, Omitted = omitted, PlotEvictions = plotEvictions, RingPeak = ringPeak
                };
            }
        }

        public static double Seconds(long ticks) { return (double)ticks / Stopwatch.Frequency; }
    }

    internal struct CaptureSnapshot
    {
        public PlotSample Latest;
        public int Count, RingPeak, Reps;
        public long Received, Invalid, Missing, Rejected, Omitted, PlotEvictions;
        public double ActiveTime, Interval, Jitter, ProcessingMs;
        public long Sequenced;
    }
}
