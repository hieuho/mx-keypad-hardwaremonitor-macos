namespace Loupedeck.HardwareMonitorPlugin
{
    using System;

    // One action per monitor, each a sealed type with a public parameterless constructor so the SDK's
    // reflection scan registers it (see HardwareStatsCommand.cs).
    // Network, disk, battery and processes read the shared hardware sample. Clock reads the local time.
    // Weather reads WeatherClient, which fetches on its own timer.

    internal sealed class NetworkCommand : HardwareCardCommand
    {
        public NetworkCommand() : base("Network", "Shows download and upload speed of this Mac's network connections") { }

        protected override void Render(BitmapBuilder builder)
        {
            var snapshot = HardwareMonitorClient.Instance.Latest;
            if (!snapshot.Available)
            {
                CardRenderer.DrawOffline(builder, "NETWORK", snapshot.ErrorMessage);
                return;
            }

            CardRenderer.DrawNetwork(builder, snapshot.Network);
        }
    }

    internal sealed class DiskCommand : HardwareCardCommand
    {
        public DiskCommand() : base("Disk", "Shows how full the startup disk is and its read and write speed") { }

        protected override void Render(BitmapBuilder builder)
        {
            var snapshot = HardwareMonitorClient.Instance.Latest;
            if (!snapshot.Available)
            {
                CardRenderer.DrawOffline(builder, "DISK", snapshot.ErrorMessage);
                return;
            }

            CardRenderer.DrawDisk(builder, snapshot.Disk);
        }
    }

    internal sealed class BatteryCommand : HardwareCardCommand
    {
        public BatteryCommand() : base("Battery", "Shows the battery charge, charging state and time remaining") { }

        protected override void Render(BitmapBuilder builder)
        {
            var snapshot = HardwareMonitorClient.Instance.Latest;
            if (!snapshot.Available)
            {
                CardRenderer.DrawOffline(builder, "BATTERY", snapshot.ErrorMessage);
                return;
            }

            CardRenderer.DrawBattery(builder, snapshot.Battery);
        }
    }

    internal sealed class ProcessesCommand : HardwareCardCommand
    {
        public ProcessesCommand() : base("Processes", "Shows the number of running processes and the busiest one") { }

        protected override void Render(BitmapBuilder builder)
        {
            var snapshot = HardwareMonitorClient.Instance.Latest;
            if (!snapshot.Available)
            {
                CardRenderer.DrawOffline(builder, "PROCESSES", snapshot.ErrorMessage);
                return;
            }

            CardRenderer.DrawProcesses(builder, snapshot.Processes);
        }
    }

    internal sealed class ClockCommand : HardwareCardCommand
    {
        public ClockCommand() : base("Clock", "Shows the local time and date") { }

        protected override void Render(BitmapBuilder builder) => CardRenderer.DrawClock(builder, DateTime.Now);
    }

    internal sealed class WeatherCommand : HardwareCardCommand
    {
        public WeatherCommand() : base("Weather", "Shows the current temperature and conditions where this Mac is")
        {
            WeatherClient.Instance.Updated += this.OnWeatherUpdated;
        }

        protected override void OnDisposed() => WeatherClient.Instance.Updated -= this.OnWeatherUpdated;

        protected override void Render(BitmapBuilder builder)
        {
            var client = WeatherClient.Instance;
            CardRenderer.DrawWeather(builder, client.Current, client.Status);
        }

        private void OnWeatherUpdated(Object sender, EventArgs e) => this.ActionImageChanged();
    }
}
