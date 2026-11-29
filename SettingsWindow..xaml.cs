using AngleMonitorWPF.Realtime;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace AngleMonitorWPF
{
    public partial class SettingsWindow : Window
    {
        private readonly Action export;
        private readonly Action<int> simulate;

        public SettingsWindow(Func<string> diagnostics, Action export, Action<int> simulate)
        {
            this.export = export;
            this.simulate = simulate;
            InitializeComponent();
            simulationControls.Visibility = simulate == null ? Visibility.Collapsed : Visibility.Visible;
            txtMinDelta.Text = DeviceSettings.MinDeltaForRep.ToString();
            txtNoiseMargin.Text = DeviceSettings.NoiseMargin.ToString();
            txtWeight.Text = DeviceSettings.DumbbellWeight.ToString();
            txtCom.Text = DeviceSettings.BluetoothComPort;
            txtInterruption.Text = DeviceSettings.InterruptionSeconds.ToString();
            txtReconnect.Text = DeviceSettings.ReconnectSeconds.ToString();
            var refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            refresh.Tick += (s, e) => txtDiagnostics.Text = diagnostics();
            Closed += (s, e) => refresh.Stop();
            txtDiagnostics.Text = diagnostics();
            refresh.Start();
        }

        private static bool Number(string text, double min, double max, out double result)
        {
            return double.TryParse(text.Trim(), out result) && result >= min && result <= max;
        }

        private void btnSave_Click(object sender, RoutedEventArgs e)
        {
            string port = txtCom.Text.Trim().ToUpperInvariant();
            if (!Number(txtMinDelta.Text, 0.1, 360, out double delta) ||
                !Number(txtNoiseMargin.Text, 0, 180, out double noise) ||
                !Number(txtWeight.Text, 0, 1000, out double weight) ||
                !Number(txtInterruption.Text, 0.5, 2, out double interruption) ||
                !Number(txtReconnect.Text, 3, 30, out double reconnect) ||
                (port.Length != 0 && !BluetoothSppConnection.ValidPort(port)))
            {
                MessageBox.Show(this, "Kiểm tra cổng COM, các giá trị góc/mức tạ và ngưỡng thời gian (gián đoạn 0,5–2 s, nối lại 3–30 s).",
                    "Cấu hình chưa hợp lệ", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            DeviceSettings.MinDeltaForRep = delta;
            DeviceSettings.NoiseMargin = noise;
            DeviceSettings.DumbbellWeight = weight;
            DeviceSettings.BluetoothComPort = port;
            DeviceSettings.InterruptionSeconds = interruption;
            DeviceSettings.ReconnectSeconds = reconnect;
            DialogResult = true;
        }

        private void Simulate_Click(object sender, RoutedEventArgs e)
        {
            if (simulate == null || !(simulationRate.SelectedItem is ComboBoxItem choice)) return;
            simulate(int.Parse((string)choice.Tag, System.Globalization.CultureInfo.InvariantCulture));
            Close();
        }

        private void Export_Click(object sender, RoutedEventArgs e) { export(); }
    }
}
