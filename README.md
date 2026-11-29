# Acer Toolkit

A lightweight, open-source replacement for NitroSense on the **Acer Nitro 5 AN515-57**. It uses the hardware protocol from [OpenSense](https://github.com/archivesteak/opensense) and a UI modelled on [Lenovo Legion Toolkit](https://github.com/LenovoLegionToolkit-Team/LenovoLegionToolkit).

> Acer Toolkit is made for the **AN515-57 only**. On other laptops it starts, shows a warning and turns off whatever the firmware doesn't answer.

## Features

| Page | What it does |
| --- | --- |
| **Dashboard** | Live CPU/GPU utilisation, clocks, temperatures and fan speeds. Quick controls for power mode, fan mode, CoolBoost, Windows power plan, GPU mode, charge limit, USB charging, refresh rate, LCD overdrive, keyboard preset, Windows key lock and backlight auto-off. |
| **Fans** | Auto / Max / Custom (a fixed boost per fan) / Curve (your own temperature curve for each fan, driven live). Anti-throttle runs the fans at full speed near the throttling point. 5-minute temperature and RPM charts. |
| **Keyboard** | 4-zone RGB with Off plus 4 presets. Static (a colour per zone), Breathing, Neon, Wave, Shifting, Zoom, Meteor and Twinkling effects, with brightness, speed and direction. Includes a live preview, a read-back from the keyboard, backlight auto-off and Windows key lock. |
| **Battery** | Charge, power draw, voltage, capacity, health, cycle count and time remaining. 80% charge limit, battery calibration, and USB charging while the laptop is off (10/20/30%). |
| **Actions** | Rules that run when the adapter is plugged in or out, an app starts or closes, the laptop wakes, or Acer Toolkit starts. They can change the power mode, fans, CoolBoost, keyboard preset, refresh rate, overdrive, charge limit and power plan. |
| **Settings** | Light/dark/system theme, °C/°F, on-screen notices, start with Windows (scheduled task, no UAC prompt), tray behaviour, the Mode key cycle, the NitroSense key, matching the Windows power mode, a power plan per mode, PawnIO and NVIDIA sensors, the boot animation, diagnostics and reset. |

Other features:

- **Tray icon:** right-click for the power mode, fan mode and keyboard presets.
- **Hardware keys:** the NitroSense key shows or hides the window, and the mode key steps through the power modes.
- **On-screen notices:** a short notice appears whenever a mode changes.

## Download

Get the latest build from [Releases](https://github.com/phucho0237/AcerToolkit/releases):

- `AcerToolkit-<version>-Setup.msi`: **recommended.** Installs to Program Files with a Start menu shortcut, and updates an older version in place. Uninstalling from Settings → Apps closes the app, hands the fans back to the firmware and removes the autostart task. Your settings stay in `%LocalAppData%\AcerToolkit`.
- `AcerToolkit-<version>-portable.zip`: unzip and run. Nothing to install.
- `AcerToolkit-<version>.zip`: a smaller download that needs the .NET 10 Desktop Runtime.

**Testers:** [TESTING.md](TESTING.md) lists what to check, and the [test report form](https://github.com/phucho0237/AcerToolkit/issues/new?template=test-report.yml) is where to send results.

## Requirements

- Windows 10 or 11, x64
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- Administrator rights. The Acer WMI methods need them; with autostart enabled, Acer Toolkit starts elevated through a scheduled task.
- Optional: [PawnIO](https://pawnio.eu/), for the precise CPU package temperature. Without it, the firmware's sensor is used.

Close NitroSense (or uninstall it) before using Acer Toolkit, since both drive the same firmware.

## Build

```powershell
dotnet build AcerToolkit.sln -c Release
```

The app is at `src\AcerToolkit.WPF\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\AcerToolkit.exe`.

To make a single folder that you can copy anywhere:

```powershell
dotnet publish src\AcerToolkit.WPF -c Release -o publish
```

To build the installer, publish the self-contained app, then build the WiX project. The WiX toolset comes from NuGet, so there's nothing to install:

```powershell
dotnet publish src\AcerToolkit.WPF -c Release -o out\portable -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```
```powershell
dotnet build installer\AcerToolkit.Installer.wixproj -c Release
```

This writes `installer\bin\Release\AcerToolkit-Setup.msi`.

`AcerToolkit.exe --selftest <folder>` opens every page, saves a screenshot of each into the folder, writes the result to the log and exits. Use it as a quick UI check after a change.

## Releasing

GitHub Actions does the work:

- **Every push to `main` and every pull request** builds the app and runs the UI self-test. The app and screenshots of every page are attached to the run as artifacts ([Build workflow](.github/workflows/build.yml)).
- **Pushing a version tag** builds the installer and both zips and publishes a GitHub release with SHA-256 checksums ([Release workflow](.github/workflows/release.yml)):

```powershell
git tag v1.0.0-beta.1
```
```powershell
git push origin v1.0.0-beta.1
```

A tag with a suffix such as `-beta.1` becomes a pre-release; a plain `v1.0.0` becomes a full release. The version shown in the app comes from the tag.

## Files

Settings are kept in `%LocalAppData%\AcerToolkit\settings.json`, and the log in `%LocalAppData%\AcerToolkit\log.txt`. Both are reachable from Settings → Troubleshooting.

## Project layout

- `src/AcerToolkit.Lib`: the hardware layer and logic.
  - `Hardware/`: Acer WMI transport and protocol, capability probe, firmware events.
  - `Monitoring/`: sensors, PawnIO, NVML and PDH.
  - `Features/`: fan and keyboard controllers.
  - `Power/`, `Battery/`, `Platform/`, `Automation/`, `Settings/`.
  - `AcerController.cs`: the facade used by the UI.
- `src/AcerToolkit.WPF`: the WPF UI, built with WPF UI 2.1.

## Credits and license

- [OpenSense](https://github.com/archivesteak/opensense) (GPL-3.0): the Acer gaming WMI protocol, measured on the AN515-57.
- [Lenovo Legion Toolkit](https://github.com/LenovoLegionToolkit-Team/LenovoLegionToolkit) (GPL-3.0): the UI design.
- [WPF UI](https://github.com/lepoco/wpfui) (MIT), [PixiEditor ColorPicker](https://github.com/PixiEditor/ColorPicker) (MIT), [PawnIO](https://pawnio.eu/) IntelMSR module (LGPL-2.1).

Acer Toolkit is licensed under the GNU General Public License v3.0; see [LICENSE](LICENSE). It is not affiliated with Acer. Acer, Nitro and NitroSense are trademarks of Acer Inc. Use it at your own risk.
