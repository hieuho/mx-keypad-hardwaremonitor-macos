namespace Loupedeck.HardwareMonitorPlugin
{
    using System;
    using System.Globalization;

    // Cards for the clock, network, disk, battery, processes and weather monitors. They use the same 180x180
    // design grid, Frame scaling and measured text placement as the hardware cards in CardRenderer.
    internal static partial class CardRenderer
    {
        public static void DrawClock(BitmapBuilder builder, DateTime now)
        {
            var f = new Frame(builder);
            var left = f.X(12);
            var right = f.X(168);
            var center = f.X(90);

            Label(builder, "CLOCK", center, f.Y(16), f.Font(20), Gray, Align.Center);

            var time = now.ToString("HH:mm", CultureInfo.InvariantCulture);
            Label(builder, time, center, f.Y(60), FitFont(time, f.Font(72), right - left), White, Align.Center);

            var date = now.ToString("ddd d MMM", CultureInfo.InvariantCulture);
            Label(builder, date, center, f.Y(136), FitFont(date, f.Font(22), right - left), Light, Align.Center);
        }

        public static void DrawWeather(BitmapBuilder builder, WeatherReading weather, String status)
        {
            var f = new Frame(builder);
            var left = f.X(12);
            var right = f.X(168);
            var center = f.X(90);

            Label(builder, "WEATHER", center, f.Y(16), f.Font(20), Gray, Align.Center);

            if (weather == null)
            {
                var message = status == "Offline" ? "Offline" : "Loading";
                var messageFont = f.Font(22);
                Label(builder, message, center, f.Y(90) - Cap(messageFont) / 2, messageFont, Gray, Align.Center);
                return;
            }

            var temperature = TemperatureSettings.Format(weather.TemperatureC);
            Label(builder, temperature, center, f.Y(44), FitFont(temperature, f.Font(54), right - left), White, Align.Center);

            var condition = WeatherClient.Describe(weather.WeatherCode);
            Label(builder, condition, center, f.Y(104), FitFont(condition, f.Font(20), right - left), Light, Align.Center);

            var wind = $"Wind {weather.WindKmh.ToString("F0", CultureInfo.InvariantCulture)} km/h";
            Label(builder, wind, center, f.Y(128), FitFont(wind, f.Font(18), right - left), Gray, Align.Center);

            if (!String.IsNullOrEmpty(weather.Place))
            {
                Label(builder, weather.Place, center, f.Y(150), FitFont(weather.Place, f.Font(18), right - left), Gray, Align.Center);
            }
        }

        public static void DrawNetwork(BitmapBuilder builder, NetworkReading network)
        {
            var f = new Frame(builder);
            var titleFont = f.Font(20);
            Label(builder, "NETWORK", f.X(12), f.Y(14), titleFont, Gray, Align.Left);

            if (network == null)
            {
                Label(builder, "--", f.X(12), f.Y(70), f.Font(32), Gray, Align.Left);
                return;
            }

            DrawRateRow(builder, f, "Down", network.DownBytesPerSec, network.PeakBytesPerSec, f.Y(54), Green);
            DrawRateRow(builder, f, "Up", network.UpBytesPerSec, network.PeakBytesPerSec, f.Y(112), Light);
        }

        public static void DrawDisk(BitmapBuilder builder, DiskReading disk)
        {
            var f = new Frame(builder);
            var left = f.X(12);
            var right = f.X(168);
            var titleFont = f.Font(22);
            var titleTop = f.Y(14);
            Label(builder, "DISK", left, titleTop, titleFont, Light, Align.Left);

            if (disk == null)
            {
                Label(builder, "--", left, f.Y(60), f.Font(40), Gray, Align.Left);
                return;
            }

            var color = ColorForValue(disk.UsedPercent);

            // SSD temperature sits in the title row, right-aligned, so it does not compete with the usage figures.
            var ssdText = $"SSD {TemperatureSettings.Format(disk.SsdTempC)}";
            var ssdFont = FitFont(ssdText, f.Font(18), right - left - Measure("DISK", titleFont) - f.L(8));
            Label(builder, ssdText, right, titleTop + Cap(titleFont) - Cap(ssdFont), ssdFont, ColorForValue(disk.SsdTempC), Align.Right);
            var numberTop = titleTop + Cap(titleFont) + f.L(12);
            var numberFont = DrawNumberWithPercent(builder, disk.UsedPercent, left, numberTop, f.Font(50), f.Font(22), right - left, color, color);

            var barTop = numberTop + Cap(numberFont) + f.L(10);
            DrawBar(builder, left, barTop, right - left, f.L(8), Clamp(disk.UsedPercent), color);

            var freeText = $"Free {FormatBytes(disk.FreeBytes)}";
            var freeFont = FitFont(freeText, f.Font(18), right - left);
            var freeTop = barTop + f.L(8) + f.L(8);
            Label(builder, freeText, left, freeTop, freeFont, White, Align.Left);

            var readText = disk.ReadBytesPerSec.HasValue ? $"Read {FormatRate(disk.ReadBytesPerSec.Value)}" : "Read --";
            var readFont = FitFont(readText, f.Font(18), right - left);
            var readTop = freeTop + Cap(freeFont) + f.L(8);
            Label(builder, readText, left, readTop, readFont, Light, Align.Left);

            var writeText = disk.WriteBytesPerSec.HasValue ? $"Write {FormatRate(disk.WriteBytesPerSec.Value)}" : "Write --";
            var writeTop = readTop + Cap(readFont) + f.L(4);
            Label(builder, writeText, left, writeTop, FitFont(writeText, f.Font(18), right - left), Light, Align.Left);
        }

        public static void DrawBattery(BitmapBuilder builder, BatteryReading battery)
        {
            var f = new Frame(builder);
            var left = f.X(12);
            var right = f.X(168);
            var titleFont = f.Font(22);
            var titleTop = f.Y(14);
            Label(builder, "BATTERY", left, titleTop, titleFont, Light, Align.Left);

            if (battery == null)
            {
                Label(builder, "No battery", left, f.Y(70), FitFont("No battery", f.Font(24), right - left), Gray, Align.Left);
                return;
            }

            var color = BatteryColor(battery);
            var numberTop = titleTop + Cap(titleFont) + f.L(12);
            var numberFont = DrawNumberWithPercent(builder, battery.Percent, left, numberTop, f.Font(50), f.Font(22), right - left, color, color);

            var barTop = numberTop + Cap(numberFont) + f.L(10);
            DrawBar(builder, left, barTop, right - left, f.L(8), Clamp(battery.Percent), color);

            var status = battery.Charging ? "Charging" : battery.OnAc ? "On AC power" : "On battery";
            var statusFont = FitFont(status, f.Font(18), right - left);
            var statusTop = barTop + f.L(8) + f.L(8);
            Label(builder, status, left, statusTop, statusFont, White, Align.Left);

            if (battery.MinutesRemaining.HasValue)
            {
                var minutes = battery.MinutesRemaining.Value;
                var estimate = $"{minutes / 60}:{(minutes % 60).ToString("00", CultureInfo.InvariantCulture)}" + (battery.Charging ? " to full" : " left");
                var estimateTop = statusTop + Cap(statusFont) + f.L(8);
                Label(builder, estimate, left, estimateTop, FitFont(estimate, f.Font(18), right - left), Light, Align.Left);
            }
        }

        public static void DrawProcesses(BitmapBuilder builder, ProcessReading processes)
        {
            var f = new Frame(builder);
            var left = f.X(12);
            var right = f.X(168);
            var titleFont = f.Font(20);
            var titleTop = f.Y(14);
            Label(builder, "PROCESSES", left, titleTop, titleFont, Light, Align.Left);

            if (processes == null)
            {
                Label(builder, "--", left, f.Y(60), f.Font(40), Gray, Align.Left);
                return;
            }

            var numberTop = titleTop + Cap(titleFont) + f.L(12);
            var count = processes.Count.ToString(CultureInfo.InvariantCulture);
            var numberFont = FitFont(count, f.Font(50), right - left);
            Label(builder, count, left, numberTop, numberFont, White, Align.Left);

            var topText = processes.TopName == null ? "Top --" : $"Top {processes.TopName}";
            var topFont = FitFont(topText, f.Font(20), right - left);
            var topTop = numberTop + Cap(numberFont) + f.L(10);
            Label(builder, topText, left, topTop, topFont, Light, Align.Left);

            var cpu = processes.TopCpuPercent;
            var cpuText = cpu.HasValue ? $"CPU {cpu.Value.ToString("F0", CultureInfo.InvariantCulture)}%" : "CPU --";
            var cpuFont = f.Font(22);
            var cpuTop = topTop + Cap(topFont) + f.L(8);
            Label(builder, cpuText, left, cpuTop, cpuFont, ColorForValue(cpu), Align.Left);

            var barTop = cpuTop + Cap(cpuFont) + f.L(8);
            DrawBar(builder, left, barTop, right - left, f.L(8), Clamp(cpu), ColorForValue(cpu));
        }

        private static void DrawRateRow(BitmapBuilder builder, Frame f, String label, Double bytesPerSec, Double peak, Int32 top, BitmapColor color)
        {
            var left = f.X(12);
            var right = f.X(168);
            var labelFont = f.Font(20);
            var valueText = FormatRate(bytesPerSec);
            var valueFont = FitFont(valueText, f.Font(28), right - left - Measure(label, labelFont) - f.L(8));

            Label(builder, label, left, top + Cap(valueFont) - Cap(labelFont), labelFont, Light, Align.Left);
            Label(builder, valueText, right, top, valueFont, White, Align.Right);

            var barTop = top + Cap(valueFont) + f.L(10);
            var percent = peak > 0 ? (Single)Math.Min(100.0, 100.0 * bytesPerSec / peak) : 0f;
            DrawBar(builder, left, barTop, right - left, f.L(8), percent, color);
        }

        // Decimal units, as network and disk tools show them.
        private static String FormatRate(Double bytesPerSec)
        {
            if (bytesPerSec >= 1e9)
            {
                return $"{(bytesPerSec / 1e9).ToString("F1", CultureInfo.InvariantCulture)} GB/s";
            }

            if (bytesPerSec >= 1e6)
            {
                return $"{(bytesPerSec / 1e6).ToString("F1", CultureInfo.InvariantCulture)} MB/s";
            }

            return $"{(bytesPerSec / 1e3).ToString("F0", CultureInfo.InvariantCulture)} KB/s";
        }

        private static String FormatBytes(Double bytes)
        {
            if (bytes >= 1e12)
            {
                return $"{(bytes / 1e12).ToString("F1", CultureInfo.InvariantCulture)} TB";
            }

            if (bytes >= 1e9)
            {
                return $"{(bytes / 1e9).ToString("F0", CultureInfo.InvariantCulture)} GB";
            }

            return $"{(bytes / 1e6).ToString("F0", CultureInfo.InvariantCulture)} MB";
        }

        // Battery is judged the other way round from load: low charge is the warning.
        private static BitmapColor BatteryColor(BatteryReading battery)
        {
            if (battery.Charging || battery.Percent >= 20.0)
            {
                return Green;
            }

            return battery.Percent >= 10.0 ? Amber : Red;
        }
    }
}
