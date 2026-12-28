# HardwareMonitor for macOS

A macOS port of [GavryschukOleg/HardwareMonitor](https://github.com/GavryschukOleg/HardwareMonitor). It puts live stats of your Mac on the keys of the **Logitech MX Creative Keypad** (through Logi Plugin Service and Logi Options+): **CPU, GPU, RAM, network, disk, battery and processes**, plus a **clock** and **weather**. The Windows plugin's CPU, GPU and RAM cards and their 18 actions are kept.

The Windows version reads sensors through LibreHardwareMonitor. That does not run on macOS, so this port reads the same kinds of numbers straight from macOS, in-process, and needs no extra app or web server.

![Card styles rendered by this plugin](docs/images/macos-cards.png)

![Network, disk, battery, processes, clock and weather cards](docs/images/monitor-cards.png)

The image is real output of the card renderer, with live values from an Apple M3 Max. The `--` values are the ones macOS does not expose (see below).

## Actions

| Action | Card | Source |
|---|---|---|
| `CPU`, `GPU`, `RAM` and their `· Ring`, `· Fill`, `· Big number`, `· Graph` styles; `System · Bars/Columns/Rings` | load, temperature, memory | see the hardware table below |
| `Network` | download and upload speed, bars relative to a recent peak | interface byte counters |
| `Disk` | startup disk used %, free space, read and write speed, SSD temperature | `DriveInfo`, block storage driver counters, HID sensor `NAND CH0 temp` |
| `Battery` | charge, charging state, time remaining | `AppleSmartBattery` |
| `Processes` | number of processes, busiest process and its CPU % | libproc |
| `Clock` | local time and date | system clock |
| `Weather` | temperature, condition, wind, place | Open-Meteo (see below) |

## Hardware values on macOS

| Value | Where it comes from | Apple Silicon |
|---|---|---|
| CPU load | `host_statistics` tick counters, sampled as a delta | yes |
| CPU temperature | hottest `PMU tdie*` die sensor, read through the IOKit HID event system | yes, no root |
| CPU clock | not exposed to user space | `-- MHz` |
| GPU load | IORegistry `AGXAccelerator` > `PerformanceStatistics` > `Device Utilization %` | yes |
| GPU temperature | no GPU sensor identified among the HID temperature sensors | `--` |
| SSD temperature | HID sensor `NAND CH0 temp`, shown in the Disk card header | yes, no root |
| GPU VRAM | unified memory, not reported separately for the GPU | `--` |
| RAM load, used / total, free | `host_statistics64` page counters and `hw.memsize` | yes |

"Used" RAM is the same figure Activity Monitor shows: app memory + wired + compressed.

None of the hardware readings need root. The hardware values are sampled once every 1.5 seconds and shared by every key. Network and disk rates are measured between two samples.

**Intel Macs:** not tested. CPU load and RAM use should work. The GPU load depends on the GPU driver exposing the same counter. CPU and SSD temperatures depend on the HID temperature sensors being present, which is untested on Intel.

**Macs without a battery** show "No battery" on the `Battery` card.

## Weather and location

`Weather` uses [Open-Meteo](https://open-meteo.com) (no API key) and needs an internet connection. It refreshes every 10 minutes.

The place comes from one of two sources:

1. **A location file you write**, at `~/Library/Application Support/HardwareMonitor/location.json`:

   ```json
   { "latitude": 52.52, "longitude": 13.41, "name": "Berlin" }
   ```

   The file is read on every refresh, so an edit takes effect within 10 minutes. This is the recommended setup: nothing leaves your Mac except the weather request itself.

2. **If there is no location file**, an IP geolocation lookup at [ipapi.co](https://ipapi.co). **That sends this Mac's public IP address to ipapi.co.** The result is cached for six hours. IP geolocation is often wrong (the cards may name a city far from you), so use the file for an accurate place.

The `Weather` card shows `Loading` until the first result and `Offline` when the last refresh failed and there is no earlier result; the last good reading stays on screen.

## Temperature unit

Temperatures are shown in Celsius by default. To show Fahrenheit, create `~/Library/Application Support/HardwareMonitor/settings.json`:

```json
{ "temperatureUnit": "F" }
```

Use `"C"` to go back. The value is case-insensitive. An unknown unit or a malformed file falls back to Celsius and is logged. The change applies on the next redraw, without restarting the plugin. The unit applies to every temperature the plugin shows: the weather card, CPU temperature, and SSD temperature. Alert colors still use Celsius thresholds (60 and 85 °C).

## Requirements

- macOS on Apple Silicon (tested on macOS 26, Apple M3 Max, 48 GB, MacBook Pro)
- Logi Options+ with Logi Plugin Service, and an MX Creative Keypad
- The .NET SDK 10 or later, to build (the plugin targets `net10.0`, which is what Logi Plugin Service hosts)
- Internet access for `Weather` only

## Build and install

```sh
cd src
dotnet build -c Release
```

The build:

1. writes the plugin folder to `bin/Release/` at the repository root (`bin/Release/bin/HardwareMonitorPlugin.dll` plus `metadata/`),
2. links that folder into `~/Library/Application Support/Logi/LogiPluginService/Plugins/HardwareMonitorPlugin.link`,
3. asks Logi Plugin Service to reload the plugin.

Pass `-p:NoPluginLink=true` to build without touching the installed service.

To check that it loaded, look for `24 dynamic actions loaded` in
`~/Library/Application Support/Logi/LogiPluginService/Logs/plugin_logs/HardwareMonitor.log`.

Then open Logi Options+, find the **Hardware Monitor** group, and drag the actions you want onto the keys.

To remove the plugin link and output folder: `dotnet build -c Release -t:Clean` from `src/`.

## Differences from the Windows version

- No LibreHardwareMonitor and no `http://127.0.0.1:8085` server; nothing to set up for the hardware cards.
- GPU temperature, the CPU clock and GPU VRAM show `--` on Apple Silicon. No GPU temperature sensor has been identified, and macOS does not expose the clock or VRAM to user space. CPU and SSD temperatures come from HID sensors.
- The GPU is the one unified-memory GPU; there is no multi-GPU selection.
- `Weather` is the only action that uses the network.

## Troubleshooting

| What you see | What to check |
|---|---|
| `--` for GPU temperature or the CPU clock | Expected on Apple Silicon; see the table above. |
| `--` for CPU temperature | The HID temperature sensors are missing on this Mac (Intel Macs are untested). |
| `--%` for GPU load | The GPU counter is missing on this Mac. Check `ioreg -r -c AGXAccelerator` shows `Device Utilization %`. |
| `Weather` shows `Offline` | No internet, or the location lookup or Open-Meteo failed. The plugin log records the error. |
| Weather names the wrong city | The IP lookup is approximate; write the location file. |
| Actions missing in Logi Options+ | Check the plugin log for `24 dynamic actions loaded`. If it is absent, rebuild, or restart Logi Options+. |

## Layout

- `src/HardwareMonitorClient.cs`: the shared sampler and cache (one sample per tick, history for the graphs)
- `src/MacosHardware.cs`: native readings (mach host counters, IORegistry, getifaddrs)
- `src/MacosSamplers.cs`: network, disk, battery and process samplers (libproc)
- `src/MacosThermal.cs`: CPU die and SSD temperatures from the IOKit HID event system
- `src/WeatherClient.cs`: weather fetch, location file and IP lookup
- `src/CardRenderer.cs`, `src/CardRendererMonitors.cs`: card drawing
- `src/HardwareStatsCommand.cs`, `src/MonitorCommands.cs`: the actions
- `src/package/metadata/LoupedeckPackage.yaml`: plugin metadata for Logi Plugin Service

## Credits and license

The plugin design, card styles and renderer are by GO (GavryschukOleg). This port is MIT licensed like the original; see [LICENSE](LICENSE).
