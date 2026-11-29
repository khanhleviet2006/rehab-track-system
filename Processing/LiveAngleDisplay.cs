using System;

namespace AngleMonitorWPF.Realtime
{
    internal static class LiveAngleDisplay
    {
        private const double NeighborWindow = 0.08;

        public static double Nonnegative(double angle) => angle <= 0 ? 0 : angle;

        // Use neighbors already in the display buffer. No added wait for the latest point.
        public static void PrepareCurve(PlotSample[] samples, int count, double[] angles, double[] slopes)
        {
            for (int i = 0; i < count; i++)
            {
                var sample = samples[i].Data;
                double angle = Nonnegative(sample.Angle);
                if (angle > 0 && i > 0 && i + 1 < count &&
                    !sample.Discontinuity && !samples[i + 1].Data.Discontinuity)
                {
                    var left = samples[i - 1].Data;
                    var right = samples[i + 1].Data;
                    double leftWeight = NeighborWeight(sample.Time - left.Time);
                    double rightWeight = NeighborWeight(right.Time - sample.Time);
                    angle += leftWeight * (Nonnegative(left.Angle) - angle) +
                             rightWeight * (Nonnegative(right.Angle) - angle);
                }
                angles[i] = angle;
            }

            for (int i = 0; i < count; i++)
            {
                bool hasLeft = i > 0 && !samples[i].Data.Discontinuity;
                bool hasRight = i + 1 < count && !samples[i + 1].Data.Discontinuity;
                double left = hasLeft ? Secant(samples, angles, i - 1) : 0;
                double right = hasRight ? Secant(samples, angles, i) : 0;
                if (!hasLeft) slopes[i] = right;
                else if (!hasRight) slopes[i] = left;
                else
                {
                    // Limit each tangent to the gentler neighboring slope. The Bézier
                    // control angles stay between the endpoints, even with uneven timing.
                    slopes[i] = Math.Sign(left) == Math.Sign(right)
                        ? Math.Sign(left) * Math.Min(Math.Abs(left), Math.Abs(right)) : 0;
                }
            }
        }

        private static double NeighborWeight(double seconds) =>
            seconds > 0 ? 0.25 * Math.Max(0, 1 - seconds / NeighborWindow) : 0;

        private static double Secant(PlotSample[] samples, double[] angles, int left)
        {
            double interval = samples[left + 1].Data.Time - samples[left].Data.Time;
            return interval > 0 ? (angles[left + 1] - angles[left]) / interval : 0;
        }
    }
}
