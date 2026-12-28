namespace Loupedeck.HardwareMonitorPlugin
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Text;

    internal sealed class NetworkReading
    {
        public Double DownBytesPerSec { get; set; }
        public Double UpBytesPerSec { get; set; }

        // Recent peak of either direction; the bars are drawn relative to it.
        public Double PeakBytesPerSec { get; set; }
    }

    internal sealed class DiskReading
    {
        public Double UsedPercent { get; set; }
        public Double FreeBytes { get; set; }
        public Double TotalBytes { get; set; }

        // Null until two samples exist, or when no block storage driver reports counters.
        public Double? ReadBytesPerSec { get; set; }
        public Double? WriteBytesPerSec { get; set; }

        // SSD controller temperature in Celsius, or null.
        public Double? SsdTempC { get; set; }
    }

    internal sealed class BatteryReading
    {
        public Double Percent { get; set; }
        public Boolean Charging { get; set; }
        public Boolean OnAc { get; set; }

        // Null while macOS has no estimate.
        public Int32? MinutesRemaining { get; set; }
    }

    internal sealed class ProcessReading
    {
        public Int32 Count { get; set; }

        // Per-core CPU percentage of the busiest process since the previous sample, as Activity Monitor shows it.
        public String TopName { get; set; }
        public Double? TopCpuPercent { get; set; }
    }

    // Rates are measured between two samples of a cumulative counter. Each sampler keeps its own previous values.
    internal sealed class NetworkSampler
    {
        private const Double MinPeak = 256.0 * 1024.0;
        private const Double PeakDecay = 0.99;

        private Dictionary<String, (UInt32 In, UInt32 Out)> _last;
        private Int64 _lastTimestamp;
        private Double _peak = MinPeak;

        public NetworkReading Sample()
        {
            var now = Stopwatch.GetTimestamp();
            var current = new Dictionary<String, (UInt32 In, UInt32 Out)>();
            foreach (var (name, input, output) in MacosHardware.ReadInterfaceBytes())
            {
                current[name] = (input, output);
            }

            var reading = new NetworkReading();
            if (this._last != null)
            {
                var seconds = (now - this._lastTimestamp) / (Double)Stopwatch.Frequency;
                Double received = 0;
                Double sent = 0;
                foreach (var pair in current)
                {
                    if (this._last.TryGetValue(pair.Key, out var previous))
                    {
                        // Unsigned subtraction handles one wrap of the 32-bit counter within the interval.
                        received += unchecked(pair.Value.In - previous.In);
                        sent += unchecked(pair.Value.Out - previous.Out);
                    }
                }

                if (seconds > 0)
                {
                    reading.DownBytesPerSec = received / seconds;
                    reading.UpBytesPerSec = sent / seconds;
                }

                this._peak = Math.Max(MinPeak, Math.Max(Math.Max(reading.DownBytesPerSec, reading.UpBytesPerSec), this._peak * PeakDecay));
            }

            reading.PeakBytesPerSec = this._peak;
            this._last = current;
            this._lastTimestamp = now;
            return reading;
        }
    }

    internal sealed class DiskSampler
    {
        private Int64 _lastTimestamp;
        private UInt64? _lastRead;
        private UInt64? _lastWritten;

        public DiskReading Sample(Double? ssdTempC)
        {
            var now = Stopwatch.GetTimestamp();
            var drive = new DriveInfo("/");
            var total = (Double)drive.TotalSize;
            var free = (Double)drive.AvailableFreeSpace;
            var reading = new DiskReading
            {
                TotalBytes = total,
                SsdTempC = ssdTempC,
                FreeBytes = free,
                UsedPercent = total > 0 ? 100.0 * (total - free) / total : 0,
            };

            if (MacosHardware.TryReadDiskBytes(out var read, out var written))
            {
                var seconds = (now - this._lastTimestamp) / (Double)Stopwatch.Frequency;
                if (this._lastRead.HasValue && seconds > 0 && read >= this._lastRead.Value && written >= this._lastWritten.Value)
                {
                    reading.ReadBytesPerSec = (read - this._lastRead.Value) / seconds;
                    reading.WriteBytesPerSec = (written - this._lastWritten.Value) / seconds;
                }

                this._lastRead = read;
                this._lastWritten = written;
            }

            this._lastTimestamp = now;
            return reading;
        }
    }

    // Null on Macs without a battery.
    internal sealed class BatterySampler
    {
        public BatteryReading Sample()
        {
            if (!MacosHardware.TryReadBattery(out var percent, out var charging, out var onAc, out var minutes))
            {
                return null;
            }

            return new BatteryReading
            {
                Percent = Math.Min(100.0, Math.Max(0.0, percent)),
                Charging = charging,
                OnAc = onAc,
                MinutesRemaining = minutes >= 0 ? (Int32?)minutes : null,
            };
        }
    }

    // Process count and the busiest process, from libproc. CPU time per process is cumulative, so the first sample
    // only sets the baseline and reports no top process.
    internal sealed class ProcessSampler
    {
        private const String LibSystem = "/usr/lib/libSystem.B.dylib";
        private const Int32 ProcTaskInfoFlavor = 4;
        private const Int32 MaxPids = 4096;

        private static readonly Int32 CoreCount = Environment.ProcessorCount;
        private static readonly MachTimebaseInfo Timebase = ReadTimebase();

        private Dictionary<Int32, UInt64> _lastCpuNs = new();
        private Int64 _lastTimestamp;
        private Boolean _hasBaseline;

        // struct proc_taskinfo (96 bytes). CPU times are in mach absolute time units.
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcTaskInfo
        {
            public UInt64 VirtualSize;
            public UInt64 ResidentSize;
            public UInt64 TotalUser;
            public UInt64 TotalSystem;
            public UInt64 ThreadsUser;
            public UInt64 ThreadsSystem;
            public Int32 Policy;
            public Int32 Faults;
            public Int32 Pageins;
            public Int32 CowFaults;
            public Int32 MessagesSent;
            public Int32 MessagesReceived;
            public Int32 SyscallsMach;
            public Int32 SyscallsUnix;
            public Int32 ContextSwitches;
            public Int32 ThreadNum;
            public Int32 NumRunning;
            public Int32 Priority;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MachTimebaseInfo
        {
            public UInt32 Numer;
            public UInt32 Denom;
        }

        [DllImport(LibSystem)]
        private static extern Int32 proc_listallpids(Int32[] buffer, Int32 bufferSize);

        [DllImport(LibSystem)]
        private static extern Int32 proc_pidinfo(Int32 pid, Int32 flavor, UInt64 arg, out ProcTaskInfo info, Int32 bufferSize);

        [DllImport(LibSystem)]
        private static extern Int32 proc_name(Int32 pid, Byte[] buffer, UInt32 bufferSize);

        [DllImport(LibSystem)]
        private static extern Int32 mach_timebase_info(out MachTimebaseInfo info);

        public ProcessReading Sample()
        {
            var now = Stopwatch.GetTimestamp();
            var pids = new Int32[MaxPids];
            var count = proc_listallpids(pids, pids.Length * sizeof(Int32));
            if (count <= 0)
            {
                throw new IOException("proc_listallpids returned no processes");
            }

            var current = new Dictionary<Int32, UInt64>(count);
            Int32 busiestPid = 0;
            UInt64 busiestDelta = 0;
            var info = new ProcTaskInfo();
            var size = Marshal.SizeOf<ProcTaskInfo>();
            for (var i = 0; i < count; i++)
            {
                var pid = pids[i];
                if (pid <= 0 || proc_pidinfo(pid, ProcTaskInfoFlavor, 0, out info, size) != size)
                {
                    continue;
                }

                var cpuNs = TicksToNanoseconds(info.TotalUser + info.TotalSystem);
                current[pid] = cpuNs;
                if (this._hasBaseline && this._lastCpuNs.TryGetValue(pid, out var previous) && cpuNs >= previous && cpuNs - previous > busiestDelta)
                {
                    busiestDelta = cpuNs - previous;
                    busiestPid = pid;
                }
            }

            var reading = new ProcessReading { Count = count };
            if (this._hasBaseline)
            {
                var elapsedNs = (now - this._lastTimestamp) * 1e9 / Stopwatch.Frequency;
                if (elapsedNs > 0 && busiestPid != 0)
                {
                    reading.TopCpuPercent = 100.0 * busiestDelta / elapsedNs;
                    reading.TopName = ProcessName(busiestPid);
                }
            }

            this._lastCpuNs = current;
            this._lastTimestamp = now;
            this._hasBaseline = true;
            return reading;
        }

        private static UInt64 TicksToNanoseconds(UInt64 ticks)
            => (UInt64)(ticks * (Double)Timebase.Numer / Timebase.Denom);

        private static String ProcessName(Int32 pid)
        {
            var buffer = new Byte[256];
            var length = proc_name(pid, buffer, (UInt32)buffer.Length);
            return length > 0 ? Encoding.UTF8.GetString(buffer, 0, length) : null;
        }

        private static MachTimebaseInfo ReadTimebase()
        {
            if (mach_timebase_info(out var info) != 0 || info.Denom == 0)
            {
                throw new IOException("mach_timebase_info failed");
            }

            return info;
        }
    }
}
