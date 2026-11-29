using System;
using System.Diagnostics;

namespace AngleMonitorWPF.Realtime
{
    // Explicit benchmark source. It owns no COM handle and has no database access.
    internal sealed class SimulationInput : ISerialInput
    {
        private readonly int rate;
        private long origin, lastSlot;

        public SimulationInput(int rate) { this.rate = rate; }

        public void Open()
        {
            origin = Stopwatch.GetTimestamp();
            lastSlot = -1;
        }

        public int Read(char[] buffer)
        {
            double elapsed = TrainingCapture.Seconds(Stopwatch.GetTimestamp() - origin);
            long slot = (long)(elapsed * rate);
            if (slot <= lastSlot) return 0;
            lastSlot = slot;
            double t = (double)slot / rate;
            string text = FormattableString.Invariant($"ANGLE,1,{slot},{slot * 1000 / rate},{Wave(t):F2}\n");
            text.CopyTo(0, buffer, 0, text.Length);
            return text.Length;
        }

        public static double Wave(double time) => 70 + 50 * Math.Sin(time * Math.PI);
        public void Dispose() { }
    }
}
