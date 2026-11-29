namespace AngleMonitorWPF
{
    public static class DeviceSettings
    {
        public static string BluetoothComPort { get; set; } = "";
        public static double InterruptionSeconds { get; set; } = 0.75;
        public static double ReconnectSeconds { get; set; } = 4;
        public static double MinAngleLimit { get; set; } = 10.0;
        public static double MaxAngleLimit { get; set; } = 130.0;
        public static double TargetThreshold { get; set; } = 60.0;
        public static double MaxAngularVelocity { get; set; } = 150.0;
        public static double DumbbellWeight { get; set; } = 5.0;
        public static double MaxAngularAcceleration { get; set; } = 300.0;
        public static double MinDeltaForRep { get; set; } = 40.0;
        public static double NoiseMargin { get; set; } = 5.0;
    }
}