namespace Loupedeck.HardwareMonitorPlugin
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Threading;
    using System.Threading.Tasks;
    using System.Timers;

    internal enum HardwareStatKind
    {
        Cpu,
        Gpu,
        Ram,
    }

    internal sealed class HardwareDisplayData
    {
        public Boolean Available { get; set; }
        public String Title { get; set; }
        public String Message { get; set; }
        public Double? LoadPercent { get; set; }
        public Double? ColorValue { get; set; }
        public String LoadText { get; set; }
        public Double? TempC { get; set; }

        // CPU/GPU temperature text; null for RAM.
        public String TempText { get; set; }

        // Short second value for compact cards: temperature for CPU/GPU, used GB for RAM.
        public String Secondary { get; set; }
        public String LeftValue { get; set; }
        public String RightValue { get; set; }
        public String Footer1 { get; set; }
        public String Footer2 { get; set; }

        public static HardwareDisplayData Offline(String title, String message)
        {
            return new HardwareDisplayData { Available = false, Title = title, Message = message };
        }
    }

    // Samples this Mac once per tick and caches the result. Buttons read the cache, so drawing never
    // waits on a system call and every key shares one sample per tick.
    internal sealed class HardwareMonitorClient : IDisposable
    {
        private const Double GiB = 1024.0 * 1024.0 * 1024.0;
        private const Int32 HistoryLength = 48;

        // Single shared instance: all hardware buttons read the same snapshot and history.
        public static readonly HardwareMonitorClient Instance = new();

        private readonly System.Timers.Timer _pollTimer;
        private readonly NetworkSampler _network = new();
        private readonly DiskSampler _disk = new();
        private readonly BatterySampler _battery = new();
        private readonly ProcessSampler _processes = new();

        // 0/1 guard (via Interlocked): a tick that fires while a sample is still running is skipped.
        private Int32 _isSampling;

        // CPU load is a delta between two tick readings, so the previous reading is kept here.
        private Boolean _hasCpuBaseline;
        private UInt32 _previousBusyTicks;
        private UInt32 _previousTotalTicks;

        private volatile HardwareSnapshot _snapshot = HardwareSnapshot.Unavailable("Reading system stats");
        private Boolean _disposed;

        // One load history per CPU/GPU/RAM metric, shared by every card style, one point per sample.
        private readonly List<Double>[] _history = { new(), new(), new() };
        private readonly Object _historyLock = new();

        // Raised after each sample so buttons can repaint on new data.
        public event EventHandler SnapshotUpdated;

        private HardwareMonitorClient()
        {
            this._pollTimer = new System.Timers.Timer(1500) { AutoReset = true };
            this._pollTimer.Elapsed += this.OnPollTimerElapsed;
            this._pollTimer.Start();

            _ = Task.Run(this.Refresh);
        }

        // The most recent sample. Never null; Available is false until the first sample succeeds.
        public HardwareSnapshot Latest => this._snapshot;

        private void OnPollTimerElapsed(Object sender, ElapsedEventArgs e) => this.Refresh();

        private void Refresh()
        {
            if (Interlocked.CompareExchange(ref this._isSampling, 1, 0) != 0)
            {
                return;
            }

            try
            {
                var snapshot = this.Sample();
                this._snapshot = snapshot;
                this.PushHistory(snapshot);
                this.SnapshotUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                PluginLog.Warning(ex, "Failed to sample hardware stats");
            }
            finally
            {
                Interlocked.Exchange(ref this._isSampling, 0);
            }
        }

        private HardwareSnapshot Sample()
        {
            var thermal = MacosThermal.Read();
            var snapshot = new HardwareSnapshot
            {
                Available = true,
                CpuLoadPercent = this.SampleCpuLoad(),
                CpuTempC = thermal?.CpuDieMaxC,
                GpuLoadPercent = MacosHardware.GpuLoadPercent(),
                Network = this._network.Sample(),
                Disk = this._disk.Sample(thermal?.SsdC),
                Battery = this._battery.Sample(),
                Processes = this._processes.Sample(),
            };

            if (MacosHardware.TryReadMemory(out var usedBytes, out var totalBytes))
            {
                snapshot.RamLoadPercent = usedBytes * 100.0 / totalBytes;
                snapshot.RamUsedGb = usedBytes / GiB;
                snapshot.RamTotalGb = totalBytes / GiB;
            }

            return snapshot;
        }

        // Unsigned subtraction wraps correctly across the 32-bit tick counter rollover.
        private Double? SampleCpuLoad()
        {
            if (!MacosHardware.TryReadCpuTicks(out var busy, out var total))
            {
                return null;
            }

            var hadBaseline = this._hasCpuBaseline;
            var busyDelta = unchecked(busy - this._previousBusyTicks);
            var totalDelta = unchecked(total - this._previousTotalTicks);
            this._previousBusyTicks = busy;
            this._previousTotalTicks = total;
            this._hasCpuBaseline = true;

            if (!hadBaseline || totalDelta == 0)
            {
                return null;
            }

            return 100.0 * busyDelta / totalDelta;
        }

        // Reads are non-blocking: they return the last cached sample.
        public HardwareDisplayData GetDisplay(HardwareStatKind kind) => this._snapshot.ToDisplay(kind);

        public Double[] GetHistory(HardwareStatKind kind)
        {
            lock (this._historyLock)
            {
                return this._history[(Int32)kind].ToArray();
            }
        }

        private void PushHistory(HardwareSnapshot snapshot)
        {
            if (!snapshot.Available)
            {
                return;
            }

            lock (this._historyLock)
            {
                foreach (HardwareStatKind kind in Enum.GetValues(typeof(HardwareStatKind)))
                {
                    var load = snapshot.LoadOf(kind);
                    if (!load.HasValue)
                    {
                        continue;
                    }

                    var history = this._history[(Int32)kind];
                    history.Add(load.Value);
                    if (history.Count > HistoryLength)
                    {
                        history.RemoveRange(0, history.Count - HistoryLength);
                    }
                }
            }
        }

        public void Dispose()
        {
            if (this._disposed)
            {
                return;
            }

            this._disposed = true;
            this._pollTimer.Stop();
            this._pollTimer.Elapsed -= this.OnPollTimerElapsed;
            this._pollTimer.Dispose();
        }

        internal sealed class HardwareSnapshot
        {
            public Boolean Available { get; set; }
            public String ErrorMessage { get; private set; }

            // CPU. Temperature and clock are not exposed on Apple Silicon, so they stay null.
            public Double? CpuLoadPercent { get; set; }
            public Double? CpuClockGHz { get; private set; }
            public Double? CpuTempC { get; set; }

            // GPU. Temperature and VRAM are not exposed for the unified-memory GPU, so they stay null.
            public Double? GpuLoadPercent { get; set; }
            public Double? GpuTempC { get; private set; }
            public Double? GpuVramUsedMb { get; private set; }
            public Double? GpuVramTotalMb { get; private set; }

            // RAM
            public Double? RamLoadPercent { get; set; }
            public Double? RamUsedGb { get; set; }
            public Double? RamTotalGb { get; set; }

            // Other monitors. Battery is null on Macs without one.
            public NetworkReading Network { get; set; }
            public DiskReading Disk { get; set; }
            public BatteryReading Battery { get; set; }
            public ProcessReading Processes { get; set; }

            public static HardwareSnapshot Unavailable(String message)
            {
                return new HardwareSnapshot { Available = false, ErrorMessage = message };
            }

            public Double? LoadOf(HardwareStatKind kind) => kind switch
            {
                HardwareStatKind.Cpu => this.CpuLoadPercent,
                HardwareStatKind.Gpu => this.GpuLoadPercent,
                _ => this.RamLoadPercent,
            };

            public HardwareDisplayData ToDisplay(HardwareStatKind kind)
            {
                if (!this.Available)
                {
                    return HardwareDisplayData.Offline(kind.ToString().ToUpper(), this.ErrorMessage);
                }

                var data = new HardwareDisplayData { Available = true, Title = kind.ToString().ToUpper() };
                switch (kind)
                {
                    case HardwareStatKind.Cpu:
                        data.LoadPercent = this.CpuLoadPercent;
                        data.ColorValue = this.CpuTempC;
                        data.TempC = this.CpuTempC;
                        data.TempText = this.FormatTemp(this.CpuTempC);
                        data.LeftValue = this.FormatPercent(this.CpuLoadPercent);
                        data.RightValue = data.TempText;
                        data.Footer1 = this.FormatMhz(this.CpuClockGHz);
                        break;

                    case HardwareStatKind.Gpu:
                        data.LoadPercent = this.GpuLoadPercent;
                        data.ColorValue = this.GpuTempC;
                        data.TempC = this.GpuTempC;
                        data.TempText = this.FormatTemp(this.GpuTempC);
                        data.LeftValue = this.FormatPercent(this.GpuLoadPercent);
                        data.RightValue = data.TempText;
                        data.Footer1 = this.FormatVramSpec();
                        break;

                    case HardwareStatKind.Ram:
                        data.LoadPercent = this.RamLoadPercent;
                        data.ColorValue = this.RamLoadPercent;
                        data.RightValue = this.FormatPercent(this.RamLoadPercent);
                        data.Footer1 = this.FormatRamUsedTotal();
                        data.Footer2 = this.FormatRamFree();
                        break;
                }

                data.LoadText = this.FormatPercent(data.LoadPercent);
                data.Secondary = data.TempText ?? this.FormatRamUsedShort();
                return data;
            }

            private String FormatRamUsedShort()
                => this.RamUsedGb.HasValue ? $"{this.RamUsedGb.Value.ToString("F1", CultureInfo.InvariantCulture)}G" : "--G";

            private String FormatPercent(Double? value) => value.HasValue ? $"{value.Value.ToString("F0", CultureInfo.InvariantCulture)}%" : "--%";

            private String FormatTemp(Double? value) => TemperatureSettings.Format(value);

            private String FormatMhz(Double? valueGhZ) => valueGhZ.HasValue ? $"{(valueGhZ.Value * 1000.0).ToString("F0", CultureInfo.InvariantCulture)} MHz" : "-- MHz";

            private String FormatVramSpec()
            {
                if (!this.GpuVramUsedMb.HasValue || !this.GpuVramTotalMb.HasValue)
                {
                    return "--";
                }

                var usedGb = this.GpuVramUsedMb.Value / 1024.0;
                var totalGb = this.GpuVramTotalMb.Value / 1024.0;
                return $"{usedGb.ToString("F1", CultureInfo.InvariantCulture)} / {totalGb.ToString("F1", CultureInfo.InvariantCulture)} GB";
            }

            private String FormatRamUsedTotal()
                => (this.RamTotalGb.HasValue && this.RamUsedGb.HasValue)
                    ? $"{this.RamUsedGb.Value.ToString("F1", CultureInfo.InvariantCulture)} / {Math.Round(this.RamTotalGb.Value, 0).ToString("F0", CultureInfo.InvariantCulture)} GB"
                    : "--";

            private String FormatRamFree()
                => (this.RamTotalGb.HasValue && this.RamUsedGb.HasValue)
                    ? $"Free: {Math.Round(this.RamTotalGb.Value - this.RamUsedGb.Value, 1).ToString("F1", CultureInfo.InvariantCulture)} GB"
                    : "Free: -- GB";
        }
    }
}
