namespace Loupedeck.HardwareMonitorPlugin
{
    using System;
    using System.Globalization;
    using System.IO;
    using System.Net.Http;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using System.Timers;

    internal sealed class WeatherReading
    {
        public Double TemperatureC { get; set; }
        public Int32 WeatherCode { get; set; }
        public Double WindKmh { get; set; }
        public String Place { get; set; }
    }

    // Current weather from Open-Meteo (no API key needed). The place is read from
    //   ~/Library/Application Support/HardwareMonitor/location.json   { "latitude": 52.52, "longitude": 13.41, "name": "Berlin" }
    // and, if that file does not exist, from an IP geolocation lookup at ipapi.co. That lookup sends this Mac's
    // public IP address to ipapi.co; the result is cached for six hours.
    internal sealed class WeatherClient : IDisposable
    {
        private const String ForecastUrl = "https://api.open-meteo.com/v1/forecast";
        private const String IpLookupUrl = "https://ipapi.co/json/";
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan IpLookupTtl = TimeSpan.FromHours(6);
        private static readonly String LocationFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Library", "Application Support", "HardwareMonitor", "location.json");

        // Shared instance: every weather button shows the same reading and fetches once per interval.
        public static readonly WeatherClient Instance = new();

        private readonly HttpClient _http = CreateHttpClient();
        private readonly System.Timers.Timer _timer;
        private Int32 _isRefreshing;
        private Place _ipPlace;
        private DateTime _ipPlaceExpires;
        private Boolean _disposed;

        private volatile WeatherReading _current;
        private volatile String _status = "Locating";

        // Raised after each refresh attempt, successful or not.
        public event EventHandler Updated;

        private WeatherClient()
        {
            this._timer = new System.Timers.Timer(RefreshInterval.TotalMilliseconds) { AutoReset = true };
            this._timer.Elapsed += this.OnTimerElapsed;
            this._timer.Start();

            _ = Task.Run(this.RefreshAsync);
        }

        // Null until the first successful fetch.
        public WeatherReading Current => this._current;

        // "Locating" before the first attempt finishes, "OK" after a successful fetch, "Offline" after a failed one.
        public String Status => this._status;

        // WMO weather interpretation codes, as documented by Open-Meteo.
        public static String Describe(Int32 code) => code switch
        {
            0 => "Clear",
            1 => "Mostly clear",
            2 => "Partly cloudy",
            3 => "Overcast",
            45 or 48 => "Fog",
            51 or 53 or 55 => "Drizzle",
            56 or 57 => "Freezing drizzle",
            61 or 63 or 65 => "Rain",
            66 or 67 => "Freezing rain",
            71 or 73 or 75 => "Snow",
            77 => "Snow grains",
            80 or 81 or 82 => "Rain showers",
            85 or 86 => "Snow showers",
            95 => "Thunderstorm",
            96 or 99 => "Thunderstorm, hail",
            _ => "Unknown",
        };

        internal static String BuildForecastUrl(Double latitude, Double longitude)
            => $"{ForecastUrl}?latitude={latitude.ToString("F4", CultureInfo.InvariantCulture)}"
             + $"&longitude={longitude.ToString("F4", CultureInfo.InvariantCulture)}"
             + "&current=temperature_2m,weather_code,wind_speed_10m&wind_speed_unit=kmh&timezone=auto";

        internal static WeatherReading ParseForecast(String json)
        {
            using var document = JsonDocument.Parse(json);
            var current = document.RootElement.GetProperty("current");
            return new WeatherReading
            {
                TemperatureC = current.GetProperty("temperature_2m").GetDouble(),
                WeatherCode = current.GetProperty("weather_code").GetInt32(),
                WindKmh = current.GetProperty("wind_speed_10m").GetDouble(),
            };
        }

        // Fetches the current weather for a fixed place. Used by the refresh cycle and by tests.
        internal async Task<WeatherReading> FetchAsync(Double latitude, Double longitude)
        {
            using var response = await this._http.GetAsync(BuildForecastUrl(latitude, longitude)).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return ParseForecast(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        }

        public void Dispose()
        {
            if (this._disposed)
            {
                return;
            }

            this._disposed = true;
            this._timer.Stop();
            this._timer.Elapsed -= this.OnTimerElapsed;
            this._timer.Dispose();
            this._http.Dispose();
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

            // ipapi.co answers HTTP 429 to requests without a User-Agent, which HttpClient does not send by default.
            client.DefaultRequestHeaders.UserAgent.ParseAdd("HardwareMonitor-macOS/1.3");
            return client;
        }

        private void OnTimerElapsed(Object sender, ElapsedEventArgs e) => _ = Task.Run(this.RefreshAsync);

        private async Task RefreshAsync()
        {
            if (Interlocked.CompareExchange(ref this._isRefreshing, 1, 0) != 0)
            {
                return;
            }

            try
            {
                var place = await this.ResolvePlaceAsync().ConfigureAwait(false);
                var reading = await this.FetchAsync(place.Latitude, place.Longitude).ConfigureAwait(false);
                reading.Place = place.Name;
                this._current = reading;
                this._status = "OK";
            }
            catch (Exception ex)
            {
                // Keep the last good reading on screen; only the status changes.
                this._status = "Offline";
                PluginLog.Warning(ex, "Failed to refresh weather");
            }
            finally
            {
                Interlocked.Exchange(ref this._isRefreshing, 0);
            }

            this.Updated?.Invoke(this, EventArgs.Empty);
        }

        private async Task<Place> ResolvePlaceAsync()
        {
            // The file is read on every refresh, so an edit takes effect within one interval.
            var fromFile = ReadLocationFile();
            if (fromFile != null)
            {
                return fromFile;
            }

            if (this._ipPlace != null && DateTime.UtcNow < this._ipPlaceExpires)
            {
                return this._ipPlace;
            }

            using var response = await this._http.GetAsync(IpLookupUrl).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            var root = document.RootElement;
            this._ipPlace = new Place
            {
                Latitude = root.GetProperty("latitude").GetDouble(),
                Longitude = root.GetProperty("longitude").GetDouble(),
                Name = root.TryGetProperty("city", out var city) && city.ValueKind == JsonValueKind.String ? city.GetString() : null,
            };
            this._ipPlaceExpires = DateTime.UtcNow + IpLookupTtl;
            return this._ipPlace;
        }

        // Null when the file does not exist. A malformed file throws, so the status shows Offline and the log says why.
        internal static Place ReadLocationFile()
        {
            if (!File.Exists(LocationFile))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(LocationFile));
            var root = document.RootElement;
            return new Place
            {
                Latitude = root.GetProperty("latitude").GetDouble(),
                Longitude = root.GetProperty("longitude").GetDouble(),
                Name = root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null,
            };
        }

        internal sealed class Place
        {
            public Double Latitude { get; set; }
            public Double Longitude { get; set; }
            public String Name { get; set; }
        }
    }
}
