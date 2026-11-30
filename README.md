# Acer Toolkit

A lightweight, open-source replacement for NitroSense on the **Acer Nitro 5 AN515-57**. It uses the hardware protocol from [OpenSense](https://github.com/archivesteak/opensense) and a UI modelled on [Lenovo Legion Toolkit](https://github.com/LenovoLegionToolkit-Team/LenovoLegionToolkit).

> Acer Toolkit is made for the **AN515-57 only**. On other laptops it starts, shows a warning and turns off whatever the firmware doesn't answer.

## Status

**Version 1.0.0 is the first stable release** ([changelog](CHANGELOG.md)). It went through seven betas tested on a real AN515-57 (i5-11400H, GTX 1650, BIOS V1.22), and the checks in [TESTING.md](TESTING.md) pass there, apart from the limits below.

- **Working:** power modes, all fan modes including curves, CoolBoost, the RGB keyboard and its effects, battery charge limit and calibration, USB charging, the refresh-rate controls, the automation rules, the custom boot logo, the NitroSense and Mode keys, and sleep and wake (tested with the portable zip).
- **Not yet tried on the laptop:** the GPU overclock and the `Setup.exe` installer.
- **Light:** about 70 MB of memory in Task Manager, and under 1% CPU.
- **Known limits:**
  - On BIOS V1.22, Quiet and Turbo give about the same CPU benchmark score. The firmware accepts each mode, but the CPU's power limits stay the same in all of them ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)).
  - English only; no auto-update.
  - The downloads aren't code-signed.
- **Other BIOS versions** should work but haven't been tried. Reports are welcome; see [Reporting problems](#reporting-problems).

## Features

| Page | What it does |
| --- | --- |
| **Dashboard** | Live CPU/GPU utilisation, clocks, temperatures and fan speeds. Quick controls for power mode, fan mode, CoolBoost, Windows power plan, GPU mode, **GPU overclock** (NVIDIA core and memory offsets for each power mode), charge limit, USB charging, refresh rate, LCD overdrive, keyboard preset, Windows key lock and backlight auto-off. |
| **Fans** | Auto / Max / Custom (a fixed boost per fan) / Curve (your own temperature curve for each fan, driven live: drag points, double-click to add one, double-click or right-click to remove one, 2 to 12 points). Anti-throttle runs the fans at full speed near the throttling point. 5-minute temperature and RPM charts. The firmware resets the fans to Auto on a power mode change or a plug-in, so Acer Toolkit checks them every 5 seconds and sets your mode again. Exiting hands them back to Auto, and your mode returns at the next start. |
| **Keyboard** | 4-zone RGB with Off plus 4 presets. Static (a colour per zone), Breathing, Neon, Wave, Shifting, Zoom, Meteor and Twinkling effects, with brightness, speed and direction. Includes a live preview, a read-back from the keyboard, backlight auto-off and Windows key lock. |
| **Battery** | Charge, power draw, voltage, capacity, health, cycle count and time remaining. 80% charge limit, battery calibration, and USB charging while the laptop is off (10/20/30%). |
| **Actions** | Rules that run when the adapter is plugged in or out, an app starts or closes, the laptop wakes, or Acer Toolkit starts. They can change the power mode, fans, CoolBoost, keyboard preset, refresh rate (a fixed rate, or the screen's highest or lowest), overdrive, charge limit and power plan. Two rules come ready to turn on: "Plugged in" (Balanced, highest rate) and "On battery" (Quiet, lowest rate). |
| **Settings** | Light/dark/system theme, °C/°F, on-screen notices, start with Windows (scheduled task, no UAC prompt), tray behaviour, the Mode key cycle, the NitroSense key, matching the Windows power mode, a power plan per mode, PawnIO (off until you install it and turn it on) and NVIDIA sensors, the boot animation, **your own boot logo** (Change Logo), **updates**, diagnostics and reset. |
| **About** | Version and credits, and **About your device**: model, serial number, BIOS, processor, graphics, memory, drives, screens and battery, with a warranty check. Also opened by clicking the model in the title bar. |

Other features:

- **Tray icon:** right-click for the power mode, fan mode and keyboard presets. Closing the window to the tray frees its memory; it's built again when you open it.
- **Hardware keys:** the NitroSense key shows or hides the window, and the mode key steps through the power modes.
- **On-screen notices:** a short notice appears whenever a mode changes.
- **Updates:** with **Automatic updates** on (the default), Acer Toolkit asks GitHub each time it starts, and once a day while it runs, whether a newer release is out. If one is, it asks over the main window when that opens (started in the tray, when you open it): **Update now**, **Update later** (asks again at the next start) or **Skip this version** (no more asks until a newer one). Update now downloads it, checks its SHA-256, installs it and restarts. An installed copy runs the new `Setup.exe` on its own; a portable copy has its files replaced in place. The check sends nothing but the request itself. Settings → Updates has the switch, beta versions, and an Update button for a skipped version.
- **Preview mode:** start `AcerToolkit.exe --preview` (or set `ACERTOOLKIT_PREVIEW=1`) to see every card on a PC without the Acer firmware. Nothing is sent to the hardware.

### Compared with OpenSense

Everything OpenSense does on the AN515-57 is here. Some OpenSense features are for other models, so they're left out: the AN515-57 firmware doesn't have them.

| OpenSense feature | Why it's not in Acer Toolkit |
| --- | --- |
| Faster firmware fan table, DustDefender | Only on other Nitro models; the AN515-57 firmware answers "no". |
| Fn lock | Only the ANV16 firmware has it. |
| Light bars, lid logo, per-key RGB, MagForce keys | The AN515-57 has a 4-zone keyboard and no other lights. |
| BIOS settings page | Only the 2025 Predators offer BIOS settings to Windows. |
| 36 languages | Not yet; English only. |

## Download

Get the latest release, **1.0.0**, from [Releases](https://github.com/phucho0237/AcerToolkit/releases/latest):

- `AcerToolkit-<version>-Setup.exe`: **recommended.** Installs to Program Files with a Start menu shortcut, and updates an older version in place. Uninstalling from Settings → Apps closes the app, hands the fans back to the firmware and removes the autostart task. Your settings stay in `%LocalAppData%\AcerToolkit`.
- `AcerToolkit-<version>-portable.zip`: unzip and run. Nothing to install.
- `AcerToolkit-<version>.zip`: a smaller download that needs the .NET 10 Desktop Runtime.

The downloads aren't code-signed yet, so Windows SmartScreen may say "Windows protected your PC". Click **More info → Run anyway**.

Updating: from 1.0.1 on, Acer Toolkit updates itself from Settings → Updates. From 1.0.0, run the new `Setup.exe` over the old version, or replace `AcerToolkit.exe` from the portable zip. Your settings are kept, and settings from older versions are updated automatically.

## Reporting problems

Open an [issue](https://github.com/phucho0237/AcerToolkit/issues) and include:

- the diagnostics: **Settings → Troubleshooting → Copy diagnostics**, then paste;
- the log: Settings → Log and settings folder → `log.txt`;
- what you did, what you expected, and what happened.

To check a new build or a different BIOS in full, follow [TESTING.md](TESTING.md) and send the [test report form](https://github.com/phucho0237/AcerToolkit/issues/new?template=test-report.yml).

## Requirements

### Laptop and Windows

| | |
| --- | --- |
| **Laptop** | Acer Nitro 5 **AN515-57**. Other models aren't supported. |
| **Windows** | Windows 10 version 2004 or later, or Windows 11, 64-bit. |
| **Rights** | An administrator account: the Acer firmware only answers administrators. With **Start with Windows** on, Acer Toolkit starts elevated through a scheduled task, so there's no UAC prompt at sign-in, and a small Windows service ("Acer Toolkit", as OpenSense has) sets the keyboard lighting when Windows starts or wakes, before sign-in. |
| **.NET** | Nothing for `Setup.exe` or the portable zip; they include it. The small zip needs the [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0). |

### Acer software

**You don't need to install any Acer app.** Acer Toolkit talks to the laptop's firmware directly, through the `AcerGamingFunction` interface that the BIOS provides and Windows loads with its own built-in drivers. This is the same interface NitroSense uses.

| Acer software | What to do |
| --- | --- |
| **NitroSense** | **Close it before using Acer Toolkit**, and stop it starting with Windows (Task Manager → Startup apps), or uninstall it. Both apps drive the same fans and lights, so they fight if both run. If NitroSense stays installed, the NitroSense key may open it as well as Acer Toolkit. |
| Acer Care Center, Acer Quick Access, other Acer utilities | Not needed. They can stay installed. |
| Acer drivers from Windows Update or Acer's support site | Keep them as they are. Acer Toolkit doesn't depend on them. |
| **BIOS** | Any BIOS that NitroSense works with should be fine. If something doesn't work, include your BIOS version in the report; it's in the diagnostics. |

To check that the firmware interface is there, run this in PowerShell:

```powershell
if (Get-CimClass -Namespace root/WMI -ClassName AcerGamingFunction -ErrorAction SilentlyContinue) { "Acer gaming interface found" } else { "Not found" }
```

If it says **Not found** on an AN515-57, the BIOS's WMI interface isn't loaded. Update the BIOS from Acer's support site, or reinstall NitroSense once to see whether NitroSense itself works.

### Other drivers and software

| | |
| --- | --- |
| **NVIDIA graphics driver** | Recommended. It provides the GPU temperature, load, clocks and power shown on the Dashboard. Without it, the GPU temperature comes from the firmware. |
| **[PawnIO](https://pawnio.eu/)** | Optional, and off by default. A signed driver for a precise CPU package temperature: [download it](https://github.com/namazso/PawnIO.Setup/releases/latest) (Settings → Sensors has the link), then turn it on in Settings. Without it, the firmware's coarser CPU sensor is used. |

## Build

```powershell
dotnet build AcerToolkit.sln -c Release
```

The app is at `src\AcerToolkit.WPF\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\AcerToolkit.exe`.

To make a single folder that you can copy anywhere:

```powershell
dotnet publish src\AcerToolkit.WPF -c Release -o publish
```

To build the installer, publish the self-contained app, then build the setup project. The WiX toolset comes from NuGet, so there's nothing to install:

```powershell
dotnet publish src\AcerToolkit.WPF -c Release -o out\portable -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

Leave out `-p:EnableCompressionInSingleFile=true`: the exe gets smaller, but .NET then unpacks every assembly into memory, and Acer Toolkit uses about twice as much RAM (roughly 150 MB instead of 70 MB in Task Manager). The zip and the installer compress the exe for download anyway.

```powershell
dotnet build installer\bundle\AcerToolkit.Bundle.wixproj -c Release
```

This writes `installer\bundle\bin\Release\AcerToolkit-Setup.exe`. It wraps the MSI that `installer\AcerToolkit.Installer.wixproj` builds, at `installer\bin\Release\AcerToolkit-Setup.msi`.

`AcerToolkit.exe --selftest <folder>` opens every page, saves a screenshot of each into the folder, writes the result to the log and exits. Use it as a quick UI check after a change.

## Releasing

GitHub Actions does the work:

- **Every push to `main` and every pull request** builds the app and runs the UI self-test. The app and screenshots of every page are attached to the run as artifacts ([Build workflow](.github/workflows/build.yml)).
- **Pushing a version tag** builds `Setup.exe` and both zips and publishes a GitHub release with SHA-256 checksums ([Release workflow](.github/workflows/release.yml)):

```powershell
git tag -a v1.1.0 -m "Acer Toolkit 1.1.0"
```
```powershell
git push origin v1.1.0
```

A plain tag such as `v1.1.0` becomes a full release; a tag with a suffix, such as `v1.1.0-beta.1`, becomes a pre-release for testers. The version shown in the app comes from the tag. The release text starts with that version's section of [CHANGELOG.md](CHANGELOG.md) (a `## 1.0.0 (date)` heading), so add it before tagging. A version without a section gets only the download notes.

## Files

Settings are kept in `%LocalAppData%\AcerToolkit\settings.json`, and the log in `%LocalAppData%\AcerToolkit\log.txt`. Both are reachable from Settings → Troubleshooting. Updates are downloaded to a folder in `%ProgramData%` that only administrators can change (`AcerToolkit-update-…`), which is removed afterwards.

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
