using AngleMonitorWPF;
using AngleMonitorWPF.Realtime;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

internal static class Program
{
    private static int passed, failed;

    private static int Main()
    {
        Test("partial and batched ANGLE/legacy frames, CRLF, invariant decimals", Framing);
        Test("NaN, Infinity, range, unsigned fields, oversized frame recovery", InvalidFrames);
        Test("loss count, duplicate and out-of-order frames", Sequences);
        Test("ESP32 boot ID, legacy restart, sequence and millis wrap", RestartAndWrap);
        Test("count old peak/valley cycle only on continuous samples", Repetitions);
        Test("capture preserves raw values and session time across gaps", CaptureContinuity);
        Test("display smooths noise, floors negatives and respects gaps without changing raw data", DisplayCurve);
        Test("display Bézier controls stay between adjacent angles with irregular timing", DisplayCurveBounds);
        Test("ring overflow retains latest while preserving analysis samples", RingOverflow);
        Test("silence -> interrupted -> reconnect -> same capture", () => LinkLifecycle(false));
        Test("cancel while reconnecting stops read loop and disposes COM", () => LinkLifecycle(true));
        Test("open errors classified and disposed; explicit COM skips discovery", OpenFailure);
        Test("cancel while COM is opening prevents subsequent reading", CancelDuringOpen);
        foreach (int rate in new[] { 10, 20, 50, 100 })
            Test("60-minute sample/plot workload at " + rate + " Hz", () => Benchmark(rate));
        Console.WriteLine($"{passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    private static void Test(string name, Action run)
    {
        try { run(); passed++; Console.WriteLine("PASS " + name); }
        catch (Exception ex) { failed++; Console.WriteLine("FAIL " + name + ": " + ex); }
    }

    private static void Check(bool condition, string detail = "Unexpected result")
    {
        if (!condition) throw new InvalidOperationException(detail);
    }

    private static void Feed(SerialFrameParser parser, string text, Action<AngleFrame> accept, Action reject)
    {
        char[] chars = text.ToCharArray();
        parser.Feed(chars, chars.Length, accept, reject);
    }

    private static void Framing()
    {
        var parser = new SerialFrameParser();
        var frames = new List<AngleFrame>();
        int errors = 0;
        Feed(parser, "ANG", frames.Add, () => errors++);
        Check(frames.Count == 0 && errors == 0);
        Feed(parser, "LE,15,99,1000,38.52\r\n-2.5\nANGLE,100,1020,0\n", frames.Add, () => errors++);
        Check(frames.Count == 3 && errors == 0);
        Check(frames[0].Boot == 15 && frames[0].Sequence == 99 && frames[0].Angle == 38.52);
        Check(!frames[1].Sequenced && frames[1].Angle == -2.5);
        Check(frames[2].Sequenced && frames[2].Milliseconds == 1020 && frames[2].Angle == 0);
    }

    private static void InvalidFrames()
    {
        var parser = new SerialFrameParser();
        var frames = new List<AngleFrame>();
        int errors = 0;
        Feed(parser, "NaN\nInfinity\n-Infinity\n181\nANGLE,-1,0,32\nANGLE,2,20,1,5\nANGLE,1,2,3,4,5\n" +
            new string('7', 300) + "\n90\n", frames.Add, () => errors++);
        // Five-field numeric ANGLE is legal, including a small timestamp after boot.
        Check(errors == 7 && frames.Count == 2 && frames[1].Angle == 90, $"frames={frames.Count} errors={errors}");
    }

    private static AngleFrame Frame(uint boot, uint seq, uint ms)
    { return new AngleFrame { Sequenced = true, Boot = boot, Sequence = seq, Milliseconds = ms, Angle = 30 }; }

    private static void Sequences()
    {
        var clock = new SampleClock();
        Check(clock.Accept(Frame(4, 1, 20), 0.02, false, 0.25, out _, out _, out _));
        Check(clock.Accept(Frame(4, 4, 80), 0.09, false, 0.25, out double time, out bool gap, out uint missing));
        Check(Math.Abs(time - 0.08) < 1e-9 && missing == 2 && gap);
        Check(!clock.Accept(Frame(4, 4, 80), 1, true, 0.25, out _, out _, out _), "Duplicate after reconnect accepted");
        Check(!clock.Accept(Frame(4, 3, 60), 1, false, 0.25, out _, out _, out _));
        Check(clock.Accept(Frame(4, 8, 160), 1.1, true, 0.25, out time, out gap, out missing));
        Check(time == 1.1 && gap && missing == 3);
    }

    private static void RestartAndWrap()
    {
        var clock = new SampleClock();
        Check(clock.Accept(Frame(9, uint.MaxValue, uint.MaxValue - 9), 1, false, 0.25, out _, out _, out _));
        Check(clock.Accept(Frame(9, 0, 10), 1.03, false, 0.25, out double time, out bool gap, out uint missing));
        Check(Math.Abs(time - 1.02) < 1e-9 && !gap && missing == 0);
        Check(clock.Accept(Frame(10, 0, 1), 1.08, false, 0.25, out time, out gap, out missing));
        Check(time == 1.08 && gap && missing == 0);
        var legacy = new SampleClock();
        Check(legacy.Accept(Frame(0, 990, 30000), 0.1, false, 0.25, out _, out _, out _));
        Check(legacy.Accept(Frame(0, 1, 20), 0.2, false, 0.25, out _, out gap, out _));
        Check(gap);
    }

    private static void Add(TrainingCapture capture, double angle, double offset, bool gap = false)
    {
        long ticks = capture.Origin + (long)(offset * Stopwatch.Frequency);
        capture.Add(new AngleFrame { Angle = angle }, offset, gap, 0, ticks, Stopwatch.GetTimestamp());
    }

    private static void Repetitions()
    {
        var capture = new TrainingCapture(40, 5);
        Add(capture, 20, 0);
        Add(capture, 100, 0.02);
        Add(capture, 20, 0.06, true);
        Add(capture, 26, 0.08);
        Check(capture.Read(null, null).Reps == 0);
        Add(capture, 100, 0.1);
        Add(capture, 20, 0.12);
        Add(capture, 26, 0.14);
        Check(capture.Read(null, null).Reps == 1);
        capture.SetGamePaused(true);
        Add(capture, 100, 0.16);
        Add(capture, 20, 0.18);
        Add(capture, 26, 0.20);
        Check(capture.Read(null, null).Reps == 1);
    }

    private static void CaptureContinuity()
    {
        var capture = new TrainingCapture(40, 5);
        Add(capture, 0, 0);
        Add(capture, 123.456, 0.02);
        Add(capture, 4, 4.02, true);
        Add(capture, 5, 4.04);
        Check(Math.Abs(capture.Read(null, null).ActiveTime - 0.04) < 1e-9);
        Check(capture.Samples.Count == 4 && capture.Samples[1].Angle == 123.456 && capture.Samples[2].Discontinuity);
        string json = System.Text.Json.JsonSerializer.Serialize(capture.Samples);
        Check(json.Contains("\"Time\":0") && json.Contains("\"Angle\":0"));
        Check(json.Contains("\"Discontinuity\":true"));
    }

    private static void DisplayCurve()
    {
        var capture = new TrainingCapture(40, 5);
        Add(capture, -29, 0);
        Add(capture, 65, 0.02);
        Add(capture, 42, 0.04);
        Add(capture, 130, 0.06, true);
        Add(capture, 80, 0.08);
        var points = new PlotSample[TrainingCapture.Capacity];
        int count = capture.Read(points, null).Count;
        var angles = new double[count];
        var slopes = new double[count];

        LiveAngleDisplay.PrepareCurve(points, count, angles, slopes);

        Check(LiveAngleDisplay.Nonnegative(-29) == 0 && LiveAngleDisplay.Nonnegative(42) == 42);
        Check(angles[0] == 0 && angles[1] < 65 && angles[1] > 42, "Display spike was not softened");
        Check(angles[2] == 42 && angles[3] == 130 && angles[4] == 80, "Smoothing crossed a gap or delayed the latest point");
        Check(slopes[2] < 0 && slopes[3] < 0, "Tangents crossed a gap");
        Check(capture.Samples[0].Angle == -29 && capture.Samples[1].Angle == 65 && capture.Samples[3].Discontinuity);
    }

    private static void DisplayCurveBounds()
    {
        var capture = new TrainingCapture(40, 5);
        Add(capture, -12, 0);
        Add(capture, -4, 0.013);
        Add(capture, 52, 0.031);
        Add(capture, 99, 0.078);
        Add(capture, 32, 0.130);
        Add(capture, 33, 0.131);
        var points = new PlotSample[TrainingCapture.Capacity];
        int count = capture.Read(points, null).Count;
        var angles = new double[count];
        var slopes = new double[count];

        LiveAngleDisplay.PrepareCurve(points, count, angles, slopes);

        for (int i = 1; i < count; i++)
        {
            double step = (points[i].Data.Time - points[i - 1].Data.Time) / 3;
            double first = angles[i - 1] + slopes[i - 1] * step;
            double second = angles[i] - slopes[i] * step;
            double min = Math.Min(angles[i - 1], angles[i]);
            double max = Math.Max(angles[i - 1], angles[i]);
            Check(min >= 0 && first >= min && first <= max && second >= min && second <= max,
                "Curve controls would create a false peak or dip");
        }
    }

    private static void RingOverflow()
    {
        var capture = new TrainingCapture(40, 5);
        var plot = new PlotSample[TrainingCapture.Capacity];
        for (int i = 0; i < 3000; i++) Add(capture, i % 181, i / 1000.0);
        var data = capture.Read(plot, null);
        Check(data.Count == TrainingCapture.Capacity && data.PlotEvictions == 3000 - data.Count);
        Check(data.Received == 3000 && capture.Samples.Count == 3000 && data.Omitted == 0);
        Check(data.Latest.Data.Time == 2.999 && plot[0].Data.Time == 0.952);
    }

    private static void LinkLifecycle(bool stopDuringReconnect)
    {
        int opens = 0, disposals = 0, live = 0, probes = 0;
        var capture = new TrainingCapture(40, 5);
        var link = new BluetoothSppConnection(0.08, 0.2, port =>
        {
            int epoch = Interlocked.Increment(ref opens);
            Check(Interlocked.Increment(ref live) == 1, "Multiple inputs open");
            return new FakeInput(epoch, () =>
            {
                Interlocked.Decrement(ref live);
                Interlocked.Increment(ref disposals);
            });
        }, () => { Interlocked.Increment(ref probes); return new string[0]; }, 150);
        using (var stop = new CancellationTokenSource())
        {
            Task worker = Task.Run(() => link.Run("COM8", capture, stop.Token));
            try
            {
                Check(SpinWait.SpinUntil(() => link.Read().State == LinkState.Connected, 2500), link.LogText());
                Check(SpinWait.SpinUntil(() => link.Read().State == LinkState.DataInterrupted, 2500), link.LogText());
                Check(SpinWait.SpinUntil(() => link.Read().State == LinkState.Reconnecting, 2500), link.LogText());
                if (!stopDuringReconnect)
                {
                    Check(SpinWait.SpinUntil(() => link.Read().State == LinkState.Connected && Volatile.Read(ref opens) >= 2, 2500), link.LogText());
                    Check(link.Read().Attempts == 1);
                    Check(capture.Read(null, null).Received >= 3);
                }
            }
            finally
            {
                stop.Cancel();
                Check(worker.Wait(2500), "Receiver did not stop");
            }
        }
        Check(link.Read().State == LinkState.Disconnected && disposals == opens && probes == 0);
        if (stopDuringReconnect) Check(opens == 1, "Port reopened after cancellation");
        else Check(capture.Samples.Count >= 3 && capture.Samples[1].Discontinuity);
    }

    private static void OpenFailure()
    {
        int disposed = 0;
        var link = new BluetoothSppConnection(0.1, 0.3,
            _ => new FakeInput(1, () => disposed++, () => throw new UnauthorizedAccessException()),
            () => throw new Exception("Unexpected scan"));
        link.Run("COM5", new TrainingCapture(40, 5), CancellationToken.None);
        Check(link.Read().State == LinkState.Error && disposed == 1);
        Check(link.LogText().Contains("UnauthorizedAccessException"));
    }

    private static void CancelDuringOpen()
    {
        using (var started = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        using (var stop = new CancellationTokenSource())
        {
            int disposed = 0;
            var capture = new TrainingCapture(40, 5);
            var link = new BluetoothSppConnection(0.1, 0.3,
                _ => new FakeInput(1, () => disposed++, () => { started.Set(); release.Wait(2000); }));
            var worker = Task.Run(() => link.Run("COM5", capture, stop.Token));
            try { Check(started.Wait(2000)); }
            finally { stop.Cancel(); release.Set(); Check(worker.Wait(2000)); }
            Check(disposed == 1 && capture.Read(null, null).Received == 0);
        }
    }

    private sealed class FakeInput : ISerialInput
    {
        private readonly int epoch;
        private readonly Action dispose, open;
        private int reads;

        public FakeInput(int epoch, Action dispose, Action open = null)
        { this.epoch = epoch; this.dispose = dispose; this.open = open; }
        public void Open() { open?.Invoke(); }
        public void Dispose() { dispose(); }
        public int Read(char[] buffer)
        {
            if (reads++ != 0) return 0;
            string text = epoch == 1 ? "ANGLE,1,1,20,25\n" : "ANGLE,1,18,360,30\nANGLE,1,19,380,40\n";
            text.CopyTo(0, buffer, 0, text.Length);
            return text.Length;
        }
    }

    private static void Benchmark(int hz)
    {
        var capture = new TrainingCapture(40, 5);
        var plot = new PlotSample[TrainingCapture.Capacity];
        var histogram = new int[8];
        int total = hz * 3600, snapshots = 0;
        var parser = new SerialFrameParser();
        var clock = new SampleClock();
        using (var proc = Process.GetCurrentProcess())
        {
            TimeSpan cpuBefore = proc.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            long arrival = 0, started = 0;
            double nextDraw = 0;
            Action<AngleFrame> accept = frame =>
            {
                double wall = TrainingCapture.Seconds(arrival - capture.Origin);
                Check(clock.Accept(frame, wall, false, 0.25, out double time, out bool gap, out uint lost));
                capture.Add(frame, time, gap, lost, arrival, started);
            };
            for (int i = 0; i < total; i++)
            {
                started = Stopwatch.GetTimestamp();
                double time = (double)i / hz;
                double angle = Math.Round(SimulationInput.Wave(time), 2);
                arrival = capture.Origin + (long)(time * Stopwatch.Frequency);
                Feed(parser, FormattableString.Invariant($"ANGLE,1,{i},{i * (1000 / hz)},{angle:F2}\n"),
                    accept, capture.RejectFrame);
                while (nextDraw <= time)
                {
                    capture.Read(plot, histogram);
                    snapshots++;
                    nextDraw = snapshots / 30.0;
                }
            }
            timer.Stop();
            var s = capture.Read(plot, histogram);
            Check(s.Received == total && s.Invalid == 0 && s.Omitted == 0 && s.Missing == 0);
            Check(s.Count <= hz * 10 + 2 && s.Reps >= 1798 && s.Reps <= 1800);
            proc.Refresh();
            Console.WriteLine(FormattableString.Invariant(
                $"BENCH {hz}Hz {total} samples, {snapshots} snapshots, {timer.Elapsed.TotalMilliseconds:F1} ms wall, {(proc.TotalProcessorTime - cpuBefore).TotalMilliseconds:F1} ms CPU, {proc.PeakWorkingSet64 / 1048576.0:F1} MiB process peak, {s.Count} plot points"));
        }
    }
}
