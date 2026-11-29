using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Management;
using System.Text.RegularExpressions;
using System.Threading;

namespace AngleMonitorWPF.Realtime
{
    internal enum LinkState { Disconnected, Connecting, Connected, DataInterrupted, Reconnecting, Error }

    internal struct LinkSnapshot
    {
        public LinkState State;
        public string Port;
        public int Interruptions, Attempts;
    }

    internal interface ISerialInput : IDisposable
    {
        void Open();
        int Read(char[] buffer);
    }

    internal sealed class ComInput : ISerialInput
    {
        private readonly SerialPort serial;
        public ComInput(string name) { serial = new SerialPort(name, 115200) { ReadTimeout = 100 }; }
        public void Open() { serial.Open(); }
        public int Read(char[] buffer)
        {
            int count = Math.Min(serial.BytesToRead, buffer.Length);
            return count == 0 ? 0 : serial.Read(buffer, 0, count);
        }
        public void Dispose() { serial.Dispose(); }
    }

    internal sealed class BluetoothSppConnection
    {
        private readonly object gate = new object();
        private readonly Queue<string> log = new Queue<string>();
        private readonly Func<string, ISerialInput> inputFactory;
        private readonly Func<string[]> discover;
        private readonly double interruptedAfter, reconnectAfter;
        private readonly int maxBackoffMs;
        private LinkSnapshot state;
        private static readonly string lastPortPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RehabTrack", "spp-port.txt");

        public BluetoothSppConnection(double interruptedAfter, double reconnectAfter,
            Func<string, ISerialInput> inputFactory = null, Func<string[]> discover = null, int maxBackoffMs = 8000)
        {
            if (!(interruptedAfter > 0 && reconnectAfter > interruptedAfter))
                throw new ArgumentException("Thời gian reconnect phải lớn hơn thời gian gián đoạn.");
            this.interruptedAfter = interruptedAfter;
            this.reconnectAfter = reconnectAfter;
            this.inputFactory = inputFactory ?? (name => new ComInput(name));
            this.discover = discover ?? DiscoverSppPorts;
            this.maxBackoffMs = maxBackoffMs;
        }

        public double InterruptionSeconds => interruptedAfter;

        public LinkSnapshot Read() { lock (gate) return state; }
        public string LogText() { lock (gate) return string.Join(Environment.NewLine, log); }

        private void Log(string message)
        {
            lock (gate)
            {
                if (log.Count >= 250) log.Dequeue();
                log.Enqueue(DateTime.UtcNow.ToString("O") + " " + message);
            }
        }

        private void SetState(LinkState value, string port)
        {
            lock (gate)
            {
                if (state.State == value && state.Port == port) return;
                if (value == LinkState.DataInterrupted) state.Interruptions++;
                state.State = value;
                state.Port = port;
                Log(value + " " + port);
            }
        }

        // Run on a single worker. Its lifetime includes Open, Read, Dispose and
        // all reconnect attempts. Cancellation never opens or closes a port from WPF.
        public void Run(string manualPort, TrainingCapture capture, CancellationToken stop)
        {
            SetState(LinkState.Connecting, null);
            try
            {
                string preferred = ValidPort(manualPort) ? manualPort : ReadLastPort();
                var time = new SampleClock();
                long origin = capture.Origin;
                var buffer = new char[1024];
                foreach (var candidate in Candidates(manualPort, preferred))
                {
                    if (stop.IsCancellationRequested) return;
                    bool established = false;
                    int backoff = Math.Min(500, maxBackoffMs);
                    do
                    {
                        if (established)
                        {
                            SetState(LinkState.Reconnecting, candidate);
                            if (stop.WaitHandle.WaitOne(backoff)) return;
                            lock (gate) state.Attempts++;
                            backoff = Math.Min(backoff * 2, maxBackoffMs);
                        }
                        bool firstFrame = true;
                        long processingStart = 0;
                        try
                        {
                            using (var input = inputFactory(candidate))
                            {
                                if (stop.IsCancellationRequested) return;
                                input.Open();
                                if (stop.IsCancellationRequested) return;
                                var parser = new SerialFrameParser();
                                long last = Stopwatch.GetTimestamp(), lastReadWarning = 0;
                                bool malformedSinceSample = false;
                                Action reject = () =>
                                {
                                    capture.RejectFrame();
                                    malformedSinceSample = true;
                                };
                                Action<AngleFrame> accept = frame =>
                                {
                                    if (stop.IsCancellationRequested || capture.Samples.Count == TrainingCapture.SessionLimit) return;
                                    // Numeric-only devices require an explicit COM or a previously
                                    // selected port. Never claim an arbitrary numeric device.
                                    if (!frame.Sequenced && !established &&
                                        !string.Equals(candidate, preferred, StringComparison.OrdinalIgnoreCase)) return;
                                    long now = Stopwatch.GetTimestamp();
                                    double sampleTime;
                                    bool gap;
                                    uint missing;
                                    bool streamBreak = firstFrame || TrainingCapture.Seconds(now - last) >= interruptedAfter;
                                    if (!time.Accept(frame, TrainingCapture.Seconds(now - origin), streamBreak, 0.25,
                                        out sampleTime, out gap, out missing))
                                    {
                                        capture.RejectSequence();
                                        return;
                                    }
                                    gap |= streamBreak || malformedSinceSample;
                                    malformedSinceSample = false;
                                    capture.Add(frame, sampleTime, gap, missing, now, processingStart);
                                    last = now;
                                    if (firstFrame)
                                    {
                                        if (!established && input is ComInput) RememberPort(candidate);
                                        established = true;
                                        firstFrame = false;
                                        backoff = Math.Min(500, maxBackoffMs);
                                    }
                                    SetState(LinkState.Connected, candidate);
                                };

                                while (!stop.IsCancellationRequested)
                                {
                                    if (capture.Samples.Count == TrainingCapture.SessionLimit)
                                    {
                                        Log("Đã đạt giới hạn phiên; cần lưu buổi tập.");
                                        SetState(LinkState.Error, candidate);
                                        return;
                                    }
                                    double silence = TrainingCapture.Seconds(Stopwatch.GetTimestamp() - last);
                                    if (silence >= reconnectAfter)
                                    {
                                        Log("Timeout mẫu hợp lệ " + candidate);
                                        break;
                                    }
                                    if (!firstFrame && silence >= interruptedAfter)
                                        SetState(LinkState.DataInterrupted, candidate);
                                    int size;
                                    try { size = input.Read(buffer); }
                                    catch (TimeoutException)
                                    {
                                        long now = Stopwatch.GetTimestamp();
                                        if (lastReadWarning == 0 || TrainingCapture.Seconds(now - lastReadWarning) > 5)
                                        {
                                            Log("Timeout đọc COM " + candidate);
                                            lastReadWarning = now;
                                        }
                                        size = 0;
                                    }
                                    if (size > 0)
                                    {
                                        processingStart = Stopwatch.GetTimestamp();
                                        parser.Feed(buffer, size, accept, reject);
                                    }
                                    else if (stop.WaitHandle.WaitOne(4)) return;
                                }
                            }
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                            ex is InvalidOperationException || ex is ArgumentException || ex is TimeoutException)
                        {
                            Log(ex.GetType().Name + " " + candidate + " (0x" + ex.HResult.ToString("X8") + ")");
                            if (established && !firstFrame) SetState(LinkState.DataInterrupted, candidate);
                        }
                    } while (established && !stop.IsCancellationRequested);
                    if (established) return;
                }
                SetState(LinkState.Error, null);
            }
            catch (Exception ex)
            {
                Log(ex.GetType().Name + " (0x" + ex.HResult.ToString("X8") + ")");
                SetState(LinkState.Error, null);
            }
            finally
            {
                if (stop.IsCancellationRequested) SetState(LinkState.Disconnected, null);
            }
        }

        private IEnumerable<string> Candidates(string manual, string preferred)
        {
            if (ValidPort(manual)) { yield return manual; yield break; }
            if (ValidPort(preferred)) yield return preferred;
            foreach (var port in discover().Where(ValidPort).Distinct(StringComparer.OrdinalIgnoreCase))
                if (!string.Equals(port, preferred, StringComparison.OrdinalIgnoreCase)) yield return port;
        }

        public static bool ValidPort(string port) =>
            !string.IsNullOrWhiteSpace(port) && Regex.IsMatch(port, @"^COM[1-9][0-9]{0,4}$", RegexOptions.IgnoreCase);

        private string ReadLastPort()
        {
            try { return File.Exists(lastPortPath) ? File.ReadAllText(lastPortPath).Trim() : null; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                Log("Đọc COM đã lưu: " + ex.GetType().Name);
                return null;
            }
        }

        private void RememberPort(string port)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(lastPortPath));
                File.WriteAllText(lastPortPath, port);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { Log("Lưu COM: " + ex.GetType().Name); }
        }

        private string[] DiscoverSppPorts()
        {
            // Windows may expose only the generic SPP name, so confirm with
            // ANGLE framing. Prefer names containing the ESP32 name when available.
#if NET8_0_OR_GREATER
            if (!OperatingSystem.IsWindows()) return new string[0];
#endif
            var ports = new List<Tuple<string, bool>>();
            try
            {
                using (var query = new ManagementObjectSearcher(
                    "SELECT Name, PNPDeviceID FROM Win32_PnPEntity WHERE Service='BTHMODEM'"))
                {
                    query.Options.Timeout = TimeSpan.FromSeconds(3);
                    using (var devices = query.Get())
                    foreach (ManagementObject device in devices)
                    using (device)
                    {
                        string id = device["PNPDeviceID"] as string ?? "";
                        if (id.IndexOf("00001101-0000-1000-8000-00805f9b34fb", StringComparison.OrdinalIgnoreCase) < 0) continue;
                        string name = device["Name"] as string ?? "";
                        var match = Regex.Match(name, @"\((COM[1-9][0-9]*)\)", RegexOptions.IgnoreCase);
                        if (match.Success)
                            ports.Add(Tuple.Create(match.Groups[1].Value, name.IndexOf("ESP32_Angle_Sensor", StringComparison.OrdinalIgnoreCase) >= 0));
                    }
                }
            }
            catch (Exception ex) when (ex is ManagementException || ex is UnauthorizedAccessException || ex is System.Runtime.InteropServices.COMException)
            { Log("Dò SPP: " + ex.GetType().Name); }
            return ports.OrderByDescending(p => p.Item2).Select(p => p.Item1).ToArray();
        }
    }
}
