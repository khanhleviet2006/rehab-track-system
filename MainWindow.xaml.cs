using AngleMonitorWPF.Realtime;
using LiveCharts;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace AngleMonitorWPF
{
    public partial class MainWindow : Window
    {
        private readonly int patientId = GlobalData.CurrentUserId;
        private readonly DispatcherTimer uiTimer;
        private readonly PlotSample[] plot = new PlotSample[TrainingCapture.Capacity];
        private readonly int[] bins = new int[8];
        private CancellationTokenSource stop;
        private Task receiver;
        private BluetoothSppConnection link;
        private TrainingCapture capture;
        private bool pendingSave, stopping, closing, closed, allowClose, simulation;
        private bool gameMode, userPaused, gameReady, gameBusy, finishGame;
        private Task gameInitialization;
        private long lastGameSend, lastGameSample, lastUiSample, uILatencyCount;
        private double uILatencySum, uILatencyMax;
        private bool wasPlotActive;
        private double plotEnd;
        private double lastUpper = double.NaN, lastLower = double.NaN;

        public ChartValues<int> HistogramValues { get; } = new ChartValues<int> { 0, 0, 0, 0, 0, 0, 0, 0 };
        public string[] HistogramLabels { get; } = new[] { "0-20°", "20-40°", "40-60°", "60-80°", "80-100°", "100-120°", "120-140°", "140-150°" };

        public MainWindow()
        {
            InitializeComponent();
            DataContext = this;
            uiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(33) };
            uiTimer.Tick += UpdateUi;
            uiTimer.Start();
            Closing += OnClosing;
            Closed += OnClosed;
        }

        private void StartConnection(int simulationRate = 0)
        {
            var session = new TrainingCapture(DeviceSettings.MinDeltaForRep, DeviceSettings.NoiseMargin);
            simulation = simulationRate > 0;
            var connection = new BluetoothSppConnection(DeviceSettings.InterruptionSeconds, DeviceSettings.ReconnectSeconds,
                simulation ? new Func<string, ISerialInput>(_ => new SimulationInput(simulationRate)) : null);
            var cancellation = new CancellationTokenSource();
            string port = simulation ? "COM1" : DeviceSettings.BluetoothComPort;
            plotEnd = 0;
            capture = session;
            link = connection;
            stop = cancellation;
            pendingSave = true;
            userPaused = false;
            btnPauseResumeGame.Content = "⏸ Tạm dừng Game";
            finishGame = false;
            gameWasRunning = false;
            lastGameSegment = long.MinValue;
            lastGameSend = lastGameSample = lastUiSample = uILatencyCount = 0;
            uILatencySum = uILatencyMax = 0;
            txtAngle.Text = "--";
            capture.SetGamePaused(gameMode && userPaused);
            chartAngle.Present(plot, 0, 0, DeviceSettings.TargetThreshold, DeviceSettings.MinAngleLimit + 10);
            txtStatus.Text = simulation ? "● Đang mở mô phỏng..." : "● Đang mở cổng Bluetooth...";
            btnStartStop.Content = "⏹ Ngắt kết nối";
            btnStartStop.Background = Brushes.IndianRed;
            // A bounded lifetime owns the serial handle, including during reconnect.
            CancellationToken token = cancellation.Token;
            receiver = Task.Run(() => connection.Run(port, session, token));
        }

        private async void btnStartStop_Click(object sender, RoutedEventArgs e)
        {
            if (stopping || closing) return;
            if (!pendingSave) StartConnection();
            else await StopAndSaveAsync();
        }

        private async Task<bool> StopAndSaveAsync()
        {
            if (!pendingSave) return true;
            if (stopping) return false;
            stopping = true;
            btnStartStop.IsEnabled = false;
            try
            {
                if (stop != null)
                {
                    stop.Cancel();
                    txtStatus.Text = simulation ? "● Đang dừng mô phỏng..." : "● Đang đóng cổng Bluetooth...";
                    await receiver;
                    stop.Dispose();
                    stop = null;
                    receiver = null;
                    finishGame = gameMode && gameReady && !simulation;
                }

                var summary = capture.Read(null, null);
                if (summary.Omitted > 0)
                    throw new InvalidOperationException("Buổi tập vượt giới hạn thu mẫu. Bản ghi thiếu mẫu chưa được lưu.");
                if (!simulation && summary.ActiveTime >= 5 && summary.Reps > 0)
                {
                    txtStatus.Text = "● Đang lưu buổi tập...";
                    var session = capture;
                    var payload = await Task.Run(() => SerializeSession(session));
                    await TrainingSessionStore.InsertCompletedSessionAsync(DatabaseHelper.GetConnection, patientId, session.StartedAt, session.LastSampleAt,
                        summary.Reps, payload.Peak, payload.Average, payload.Json);
                }
                pendingSave = false;
                txtStatus.Text = simulation ? "● Đã dừng mô phỏng. Dữ liệu chưa ghi vào hồ sơ." :
                    summary.Reps == 0 || summary.ActiveTime < 5
                        ? "● Đã ngắt. Buổi tập dưới 5 giây hoặc chưa có lượt lặp."
                        : "● Đã ngắt. Đã lưu buổi tập.";
                btnStartStop.Content = "▶ Kết nối Bluetooth";
                btnStartStop.Background = Brushes.SeaGreen;
                return true;
            }
            catch (Exception ex)
            {
                btnStartStop.Content = "Thử lưu lại";
                txtStatus.Text = "● Chưa lưu buổi tập";
                MessageBox.Show(this, ex.Message, "Lỗi lưu buổi tập", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            finally
            {
                stopping = false;
                btnStartStop.IsEnabled = true;
            }
        }

        private static (double Peak, double Average, string Json) SerializeSession(TrainingCapture session)
        {
            double peak = double.MinValue, sum = 0;
            foreach (var sample in session.Samples)
            {
                peak = Math.Max(peak, sample.Angle);
                sum += sample.Angle;
            }
            return (Math.Round(peak, 1), Math.Round(sum / session.Samples.Count, 1),
                JsonSerializer.Serialize(session.Samples));
        }

        private void UpdateUi(object sender, EventArgs e)
        {
            var state = link?.Read() ?? default(LinkSnapshot);
            var snapshot = capture?.Read(gameMode ? null : plot, bins) ?? default(CaptureSnapshot);
            long now = Stopwatch.GetTimestamp();
            double age = snapshot.Count > 0 ? TrainingCapture.Seconds(now - snapshot.Latest.Received) : double.PositiveInfinity;
            bool fresh = stop != null && !stopping && state.State == LinkState.Connected &&
                age < link.InterruptionSeconds;
            if (stop != null && !stopping)
            {
                LinkState displayState = state.State == LinkState.Connected && !fresh ? LinkState.DataInterrupted : state.State;
                txtStatus.Text = snapshot.Received >= TrainingCapture.SessionLimit
                    ? "● Đã đạt giới hạn thu mẫu. Nhấn ngắt để lưu buổi tập."
                    : simulation ? "● Mô phỏng · " + displayState : StatusLabel(displayState, state.Port);
                if (state.State == LinkState.Error && receiver.IsCompleted && snapshot.Received == 0)
                {
                    stop.Dispose();
                    stop = null;
                    receiver = null;
                    pendingSave = false;
                    btnStartStop.Content = "▶ Kết nối Bluetooth";
                    btnStartStop.Background = Brushes.SeaGreen;
                }
            }
            if (snapshot.Count > 0)
            {
                txtAngle.Text = snapshot.Latest.Data.Angle.ToString("F0");
                if (snapshot.Latest.Received != lastUiSample)
                {
                    lastUiSample = snapshot.Latest.Received;
                    uILatencyCount++;
                    uILatencySum += age * 1000;
                    uILatencyMax = Math.Max(uILatencyMax, age * 1000);
                }
            }
            txtStaleAngle.Visibility = snapshot.Count > 0 && !fresh ? Visibility.Visible : Visibility.Collapsed;
            txtReps.Text = snapshot.Reps.ToString();
            txtSessionTime.Text = TimeSpan.FromSeconds(snapshot.ActiveTime).ToString(@"hh\:mm\:ss");
            for (int i = 0; i < bins.Length; i++)
                if (HistogramValues[i] != bins[i]) HistogramValues[i] = bins[i];

            if (!gameMode)
            {
                double upper = DeviceSettings.TargetThreshold, lower = DeviceSettings.MinAngleLimit + 10;
                bool animate = snapshot.Count > 0 && age < 10 && stop != null;
                if (animate || wasPlotActive || upper != lastUpper || lower != lastLower)
                {
                    double end = snapshot.Count == 0 ? 0 : snapshot.Latest.Data.Time + Math.Min(age, 10);
                    plotEnd = Math.Max(plotEnd, end);
                    chartAngle.Present(plot, snapshot.Count, plotEnd, upper, lower);
                }
                wasPlotActive = animate;
                lastUpper = upper;
                lastLower = lower;
            }

            btnPauseResumeGame.Visibility = gameMode ? Visibility.Visible : Visibility.Collapsed;
            btnPauseResumeGame.IsEnabled = fresh && gameReady;
            PumpGameAsync(snapshot, fresh, now);
        }

        private static string StatusLabel(LinkState state, string port)
        {
            switch (state)
            {
                case LinkState.Connecting: return "● Đang tìm luồng Bluetooth...";
                case LinkState.Connected: return "● Đang nhận dữ liệu qua " + port;
                case LinkState.DataInterrupted: return "● Gián đoạn dữ liệu · " + port;
                case LinkState.Reconnecting: return "● Đang kết nối lại · " + port;
                case LinkState.Error: return "● Lỗi COM. Kiểm tra Cài đặt nâng cao.";
                default: return "● Đã ngắt kết nối";
            }
        }

        private async void Mode_Changed(object sender, RoutedEventArgs e)
        {
            if (uiTimer == null || rbClinicalMode == null || rbGameMode == null) return;
            gameMode = rbGameMode.IsChecked == true;
            chartAngle.Visibility = gameMode ? Visibility.Collapsed : Visibility.Visible;
            webViewGame.Visibility = gameMode ? Visibility.Visible : Visibility.Collapsed;
            if (cboGameType != null) cboGameType.Visibility = Visibility.Collapsed;
            capture?.SetGamePaused(gameMode && userPaused);
            if (!gameMode)
            {
                wasPlotActive = true;
                return;
            }
            if (gameInitialization == null) gameInitialization = InitializeGameAsync();
            await gameInitialization;
        }

        private async Task InitializeGameAsync()
        {
            try
            {
                await webViewGame.EnsureCoreWebView2Async();
                if (closed) return;
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "game", "game_dynamic.html");
                if (!File.Exists(path)) throw new FileNotFoundException("Không tìm thấy game/game_dynamic.html.");
                var core = webViewGame.CoreWebView2;
                core.WebMessageReceived += OnGameMessage;
                core.NavigationCompleted += OnGameNavigation;
                core.Navigate(new Uri(path).AbsoluteUri);
            }
            catch (Exception ex)
            {
                Trace.TraceError("WebView2 init: {0}", ex.GetType().Name);
                if (!closed) MessageBox.Show(this, ex.Message, "Lỗi WebView2");
            }
        }

        private void OnGameNavigation(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            gameReady = e.IsSuccess;
            if (!e.IsSuccess) Trace.TraceError("WebView2 navigation: {0}", e.WebErrorStatus);
        }

        private void OnGameMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (closed || closing) return;
            try
            {
                MessageBox.Show(this, "Bài tập Game đã hoàn thành!\n" + e.TryGetWebMessageAsString(), "RehabTrack");
            }
            catch (ArgumentException ex) { Trace.TraceWarning("WebView2 message: {0}", ex.GetType().Name); }
            catch (InvalidOperationException ex) { Trace.TraceWarning("WebView2 message: {0}", ex.GetType().Name); }
        }

        private bool gameWasRunning;
        private long lastGameSegment;
        private async void PumpGameAsync(CaptureSnapshot snapshot, bool fresh, long now)
        {
            if (closed || !gameReady || gameBusy) return;
            bool run = gameMode && fresh && !userPaused;
            string script;
            if (finishGame)
            {
                script = "window.stopGame();";
                finishGame = false;
            }
            else if (!run)
            {
                if (!gameWasRunning) return;
                script = "window.pauseGame();";
            }
            else
            {
                if (snapshot.Latest.Received == lastGameSample || TrainingCapture.Seconds(now - lastGameSend) < 0.030) return;
                lastGameSample = snapshot.Latest.Received;
                lastGameSend = now;
                bool reset = !gameWasRunning || snapshot.Latest.Segment != lastGameSegment;
                lastGameSegment = snapshot.Latest.Segment;
                script = "window.rehabLiveAngle(" + snapshot.Latest.Data.Angle.ToString("R", CultureInfo.InvariantCulture) +
                    (reset ? ",true);" : ",false);");
            }
            gameBusy = true;
            gameWasRunning = run;
            try { await webViewGame.CoreWebView2.ExecuteScriptAsync(script); }
            catch (Exception ex)
            {
                Trace.TraceWarning("WebView2 update: {0}", ex.GetType().Name);
                gameReady = false;
            }
            finally { gameBusy = false; }
        }

        private void btnPauseResumeGame_Click(object sender, RoutedEventArgs e)
        {
            userPaused = !userPaused;
            capture?.SetGamePaused(gameMode && userPaused);
            btnPauseResumeGame.Content = userPaused ? "▶ Tiếp tục Game" : "⏸ Tạm dừng Game";
        }

        private void btnResetReps_Click(object sender, RoutedEventArgs e)
        {
            if (!stopping) capture?.ResetCounters();
        }

        private readonly Process process = Process.GetCurrentProcess();
        private TimeSpan previousCpu;
        private long previousCpuSnapshot;

        private void btnOpenSettings_Click(object sender, RoutedEventArgs e)
        {
            var settings = new SettingsWindow(Diagnostics, ExportDiagnostics,
                pendingSave || closing ? null : new Action<int>(StartConnection)) { Owner = this };
            if (settings.ShowDialog() == true)
                capture?.SetCriteria(DeviceSettings.MinDeltaForRep, DeviceSettings.NoiseMargin);
        }

        private string Diagnostics()
        {
            var s = capture?.Read(null, null) ?? default(CaptureSnapshot);
            var connection = link?.Read() ?? default(LinkSnapshot);
            double count = (double)s.Sequenced + s.Missing;
            string loss = count > 0 ? ((double)s.Missing / count).ToString("P2") : "không có sequence";
            process.Refresh();
            var cpu = process.TotalProcessorTime;
            long now = Stopwatch.GetTimestamp();
            string cpuPercent = previousCpuSnapshot == 0 ? "—" :
                ((cpu - previousCpu).TotalSeconds / TrainingCapture.Seconds(now - previousCpuSnapshot)
                    / Environment.ProcessorCount).ToString("P1");
            previousCpuSnapshot = now;
            previousCpu = cpu;
            return $"{(simulation ? "Mô phỏng" : connection.Port)} {connection.State}\n" +
                $"Nhận {s.Received} | Thiếu (sequence) {s.Missing} | Khung lỗi {s.Invalid} | Trùng/sai thứ tự {s.Rejected}\n" +
                $"Mất mẫu đo được {loss} | Tần số từ khoảng nhận liền kề {(s.Interval > 0 ? 1000 / s.Interval : 0):F1} Hz\n" +
                $"Khoảng nhận TB {s.Interval:F2} ms | Jitter (độ lệch chuẩn) {s.Jitter:F2} ms\n" +
                $"Gián đoạn {connection.Interruptions} | Lần thử nối lại {connection.Attempts}\n" +
                $"Ring {s.Count}/{TrainingCapture.Capacity}, đỉnh {s.RingPeak}, tràn {s.PlotEvictions} | Mẫu vượt giới hạn lưu {s.Omitted}\n" +
                $"Xử lý mẫu TB {s.ProcessingMs:F3} ms | Nhận đến cập nhật UI TB {(uILatencyCount == 0 ? 0 : uILatencySum / uILatencyCount):F2} ms, max {uILatencyMax:F2} ms\n" +
                $"Lượt vẽ WPF/giây {chartAngle.RenderRate:F1} (không phải FPS đầu ra)\n" +
                $"CPU tiến trình {cpuPercent} | RAM working set {process.WorkingSet64 / 1048576.0:F1} MiB";
        }

        private void ExportDiagnostics()
        {
            var dialog = new SaveFileDialog { Filter = "Văn bản|*.txt", FileName = "RehabTrack-SPP.txt" };
            if (dialog.ShowDialog(this) != true) return;
            try { File.WriteAllText(dialog.FileName, Diagnostics() + Environment.NewLine + link?.LogText()); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            { MessageBox.Show(this, ex.Message, "Không xuất được chẩn đoán"); }
        }

        private void btnOpenAnalysis_Click(object sender, RoutedEventArgs e)
        {
            new AnalysisTab(patientId, null) { Owner = this }.ShowDialog();
        }

        private async void OpenDoctorWorkspace_Click(object sender, RoutedEventArgs e)
        {
            await DoctorWorkspaceWindow.OpenAsync(this, patientId);
        }

        private void btnBack_Click(object sender, RoutedEventArgs e)
        {
            returnToPatients = true;
            Close();
        }

        private bool returnToPatients;
        private async void OnClosing(object sender, CancelEventArgs e)
        {
            if (allowClose) return;
            if (!pendingSave)
            {
                ShowPatientList();
                return;
            }
            e.Cancel = true;
            if (closing || stopping) return;
            closing = true;
            await Dispatcher.Yield(DispatcherPriority.Background);
            bool saved = await StopAndSaveAsync();
            if (!saved && MessageBox.Show(this, "Buổi tập chưa được lưu. Đóng và bỏ buổi tập?",
                "Buổi tập chưa lưu", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                closing = false;
                returnToPatients = false;
                return;
            }
            allowClose = true;
            ShowPatientList();
            Close();
        }

        private void ShowPatientList()
        {
            if (!returnToPatients) return;
            foreach (Window window in Application.Current.Windows)
                if (window is PatientSelectionWindow) { window.Show(); return; }
            new PatientSelectionWindow().Show();
        }

        private void OnClosed(object sender, EventArgs e)
        {
            closed = true;
            uiTimer.Stop();
            uiTimer.Tick -= UpdateUi;
            var core = webViewGame.CoreWebView2;
            if (core != null)
            {
                core.WebMessageReceived -= OnGameMessage;
                core.NavigationCompleted -= OnGameNavigation;
            }
            webViewGame.Dispose();
            process.Dispose();
        }
    }
}
