namespace Loupedeck.HardwareMonitorPlugin
{
    using System;
    using System.Globalization;
    using System.IO;
    using System.Text.Json;

    // Unit for every temperature the plugin shows. Read from
    //   ~/Library/Application Support/HardwareMonitor/settings.json   { "temperatureUnit": "F" }
    // where the value is "C" (the default) or "F". The file is checked when a card is drawn and reread only when
    // it changes. Temperatures are kept in Celsius internally, so the color thresholds do not change with the unit.
    internal static class TemperatureSettings
    {
        private static readonly String SettingsFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "HardwareMonitor", "settings.json");

        private static readonly Object Lock = new();
        private static DateTime _loadedStamp = DateTime.MinValue;
        private static Boolean _fahrenheit;

        public static Boolean IsFahrenheit
        {
            get
            {
                lock (Lock)
                {
                    var stamp = File.Exists(SettingsFile) ? File.GetLastWriteTimeUtc(SettingsFile) : DateTime.MinValue;
                    if (stamp != _loadedStamp)
                    {
                        _loadedStamp = stamp;
                        _fahrenheit = Load();
                    }

                    return _fahrenheit;
                }
            }
        }

        public static String Symbol => IsFahrenheit ? "°F" : "°C";

        public static Double Convert(Double celsius) => IsFahrenheit ? celsius * 9.0 / 5.0 + 32.0 : celsius;

        // Whole degrees in the chosen unit, or "--" in that unit when there is no reading.
        public static String Format(Double? celsius)
        {
            var fahrenheit = IsFahrenheit;
            if (!celsius.HasValue)
            {
                return fahrenheit ? "--°F" : "--°C";
            }

            var value = Convert(celsius.Value);
            return $"{value.ToString("F0", CultureInfo.InvariantCulture)}{(fahrenheit ? "°F" : "°C")}";
        }

        // Missing file means Celsius. An unreadable file or an unknown unit is logged and also means Celsius.
        private static Boolean Load()
        {
            if (!File.Exists(SettingsFile))
            {
                return false;
            }

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(SettingsFile));
                if (!document.RootElement.TryGetProperty("temperatureUnit", out var unit) || unit.ValueKind != JsonValueKind.String)
                {
                    return false;
                }

                switch (unit.GetString()?.Trim().ToUpperInvariant())
                {
                    case "F":
                        return true;
                    case "C":
                        return false;
                    default:
                        PluginLog.Warning($"Unknown temperatureUnit '{unit.GetString()}' in {SettingsFile}; using C");
                        return false;
                }
            }
            catch (Exception ex)
            {
                PluginLog.Warning(ex, $"Cannot read {SettingsFile}; using C");
                return false;
            }
        }
    }
}
