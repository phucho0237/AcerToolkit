# Acer Toolkit

A lightweight, open-source replacement for **NitroSense** on the **Acer Nitro 5 AN515-57** and **AN515-55**.

[![Latest release](https://img.shields.io/github/v/release/phucho0237/AcerToolkit)](https://github.com/phucho0237/AcerToolkit/releases/latest)
[![License](https://img.shields.io/github/license/phucho0237/AcerToolkit)](LICENSE)

Fans, power modes, the RGB keyboard, battery care and more, talking to the laptop's firmware directly. It builds on two open-source projects, [OpenSense](https://github.com/archivesteak/opensense) and [Lenovo Legion Toolkit](https://github.com/LenovoLegionToolkit-Team/LenovoLegionToolkit); see [Acknowledgements](#acknowledgements).

> [!IMPORTANT]
> Acer Toolkit is made for the **AN515-57** and the **AN515-55** only. On other laptops it starts, shows a warning and turns off whatever the firmware doesn't answer.

## How it works

Acer Toolkit has two parts, as OpenSense has:

- **The Acer Toolkit service** (`AcerToolkit.Service.exe`) runs as SYSTEM and starts with Windows. It does everything that touches the laptop: power modes, fans, keyboard lighting, battery, sensors, GPU overclock, boot logo, the Mode key and your automatic actions. Your power mode, fan mode and keyboard preset are set before the lock screen, and again after waking. The fans keep following your curve with the app closed.
- **The app** (`AcerToolkit.exe`) is the window and the tray icon. It runs as you, **without a UAC prompt**, and talks to the service over a local pipe that only the service can create.

`Setup.exe` installs both. The portable zips have no service: they ask for administrator rights and drive the laptop only while the app is open.

## Download

Get the latest version from [Releases](https://github.com/phucho0237/AcerToolkit/releases/latest).

| File | Who it's for |
| --- | --- |
| `AcerToolkit-<version>-Setup.exe` | **Most people.** Installs the app and the service to Program Files (or a folder you choose), with a Start menu shortcut and, if you tick it, a desktop shortcut. |
| `AcerToolkit-<version>-portable.zip` | No install: unzip and run `AcerToolkit.exe`. No service (see above). |
| `AcerToolkit-<version>.zip` | The portable copy, smaller, for PCs with the [.NET 10 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/10.0). |

> [!NOTE]
> The downloads aren't code-signed yet. If SmartScreen says "Windows protected your PC", click **More info → Run anyway**.

- **Updating:** Acer Toolkit updates itself (Settings → Updates); Setup asks for administrator rights once. From 1.0.0, run the new `Setup.exe` over it. Your settings are kept, and those of 1.0 move to the service by themselves.
- **Uninstalling:** Windows Settings → Apps. It closes Acer Toolkit, stops and removes the service (the fans go back to the firmware's Auto), and asks whether to remove the service's settings and log in `C:\ProgramData\AcerToolkit`. Your own settings stay in `%LocalAppData%\AcerToolkit`.

## Features

| Page | What it does |
| --- | --- |
| **Dashboard** | Live CPU and GPU load, clocks, temperatures and fan speeds. Quick controls for the power mode, fans, CoolBoost, power plan, GPU mode, GPU overclock, charge limit, USB charging, refresh rate, overdrive and keyboard. |
| **Fans** | Auto, Max, Custom (a fixed boost per fan) or Curve (your own temperature curve for each fan), with CoolBoost, anti-throttle and 5-minute charts. Your fan mode stays set through power mode changes, plugging in, sleep and restarts. |
| **Keyboard** | 4-zone RGB with Off plus 4 presets, and 8 effects with brightness, speed and direction. Live preview, backlight auto-off and Windows key lock. |
| **Battery** | Charge, health, cycle count and power draw. 80% charge limit, calibration, and USB charging while the laptop is off. |
| **Actions** | Rules for plugging in or out, an app starting or closing, waking, and start-up. A rule can change the power mode, fans, keyboard, refresh rate and more. "Plugged in" and "On battery" come ready to turn on. |
| **Settings** | Theme, units, on-screen notices, start with Windows, tray behaviour, the Mode and NitroSense keys, power plans, sensors, the boot animation, your own boot logo, updates and troubleshooting. |
| **About** | Version and credits. **About your device** shows the model, serial, BIOS, hardware and battery, with a warranty check. |

Also:

- **Fan control from OpenSense:** a curve follows the temperature averaged over 3 seconds and ignores changes under 2%, so the fans don't hunt. If the CPU temperature can't be read, the fans go back to Auto.
- **GPU overclock:** NVIDIA core and memory offsets for each power mode, put back to 0 when the service stops.
- **Automatic updates:** checks GitHub when the app starts and once a day, then asks: **Update now**, **Update later** or **Skip this version**. Each download is checked against its SHA-256 before it runs.
- **Tray icon, hardware keys and notices:** right-click the tray icon for modes and presets. The NitroSense key shows the window, and the Mode key steps through the power modes.
- **Light:** under 1% CPU. While the app sits in the tray, its window is freed and the memory goes back to Windows.
- **Preview mode:** `AcerToolkit.exe --preview` shows every card on a PC without the Acer firmware, and sends nothing to the hardware.

### Compared with OpenSense

Everything OpenSense does on the AN515-57 is here. These are left out because the AN515-57's firmware doesn't have them:

| OpenSense feature | Why it's left out |
| --- | --- |
| Faster fan table, DustDefender | Other Nitro models only; the AN515-57 firmware answers "no". |
| Fn lock | ANV16 only. |
| Light bars, lid logo, per-key RGB, MagForce keys | The AN515-57 has a 4-zone keyboard and no other lights. |
| BIOS settings page | 2025 Predators only. |
| 36 languages | Not yet; English only. |

## Requirements

- **Laptop:** Acer Nitro 5 AN515-57 or AN515-55. The AN515-55 is new in 1.2.0 and not yet confirmed on a real one. Each feature shows only if the laptop's firmware answers for it.
- **Windows:** Windows 10 version 2004 or later, or Windows 11, 64-bit.
- **Administrator rights to install.** The Acer firmware only answers administrators, so the service runs as SYSTEM. After Setup, the app needs no administrator rights, from a standard account too.
- **.NET:** included in `Setup.exe` and the portable zip. Only the small zip needs the .NET 10 Desktop Runtime.

### Acer software

**You don't need any Acer app.** Acer Toolkit uses the same firmware interface as NitroSense (`AcerGamingFunction`), which the BIOS provides and Windows loads by itself.

- **NitroSense:** close it, and stop it from starting with Windows (Task Manager → Startup apps), or uninstall it. Both drive the same fans and lights, and fight if both run.
- **Other Acer utilities and drivers** (Care Center, Quick Access, drivers from Windows Update): leave them as they are. Acer Toolkit doesn't need them.

To check that the firmware interface is there, run this in PowerShell:

```powershell
if (Get-CimClass -Namespace root/WMI -ClassName AcerGamingFunction -ErrorAction SilentlyContinue) { "Found" } else { "Not found" }
```

If it says **Not found** on an AN515-57 or AN515-55, update the BIOS from Acer's support site.

### Optional

- **NVIDIA graphics driver:** recommended, for the GPU's temperature, load, clocks and power. Without it, the GPU temperature comes from the firmware.
- **[PawnIO](https://pawnio.eu/):** a signed driver for a precise CPU temperature. It's off by default: install it, then turn it on in Settings → Sensors, which also has the download link.

## Status

Tested on a real AN515-57 (i5-11400H, GTX 1650, BIOS V1.22) through seven 1.0 betas and 1.1.0-beta.1. See [CHANGELOG.md](CHANGELOG.md) for each version.

The AN515-55 hasn't been tested yet. If you have one, a test report following [TESTING.md](TESTING.md) helps a lot.

- **Confirmed with the service (1.1.0-beta.1):** the keyboard preset shows before sign-in after a shutdown, a restart and sleep, with no delay; the fans follow the curve with the app closed; 1.0's settings move over; the app starts at sign-in without a UAC prompt.
- **Not yet confirmed on the laptop:** the GPU overclock, and updating from inside 1.1.
- **Known limits:**
  - On BIOS V1.22, Quiet and Turbo give about the same CPU score, because the firmware leaves the CPU's power limits alone ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)).
  - The red between power-on and Windows comes from the firmware, as with NitroSense and OpenSense.
  - English only, and the downloads aren't code-signed.
- **Other BIOS versions** should work but haven't been tried. Reports are welcome.

## Logs and reporting problems

Settings → Troubleshooting → **Logs and settings** opens either folder:

| Button | Folder | What's in it |
| --- | --- | --- |
| **Service** | `C:\ProgramData\AcerToolkit` | `log.txt`: the hardware, from boot (fans, lighting, power mode, actions). `settings.json`: the fan, lighting, power and action settings. Only administrators can change it; the app changes it through the service. |
| **App** | `%LocalAppData%\AcerToolkit` | The app's `log.txt`, and your own settings (theme, units, tray, notices, updates). |

To report a problem, open an [issue](https://github.com/phucho0237/AcerToolkit/issues) with:

1. **Diagnostics:** Settings → Troubleshooting → **Copy diagnostics**, then paste.
2. **Both logs.**
3. What you did, what you expected, and what happened.

To test a new build or another BIOS in full, follow [TESTING.md](TESTING.md) and send the [test report form](https://github.com/phucho0237/AcerToolkit/issues/new?template=test-report.yml).

## Building

Needs the .NET 10 SDK.

```powershell
dotnet build AcerToolkit.sln -c Release
```

The build has no warnings, and CI fails on any (`-warnaserror`). The unit tests in `tests\AcerToolkit.Tests` need no Acer laptop: they check the fan control against a fake firmware, the boot logo and settings rules, version comparison and the pipe's message limit.

```powershell
dotnet test AcerToolkit.sln -c Release
```

The app ends up in `src\AcerToolkit.WPF\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\`. Without the service installed, it runs as the portable copy does.

To build the installer, install [Inno Setup 7](https://jrsoftware.org/isdl.php) (or `winget install JRSoftware.InnoSetup`; Inno Setup 6 also works, without the dark wizard). Then publish the self-contained app and the service into one folder, and compile the script:

```powershell
dotnet publish src\AcerToolkit.WPF -c Release -o out\portable -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

```powershell
dotnet publish src\AcerToolkit.Service -c Release -o out\portable -p:SelfContained=true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

```powershell
& "$env:ProgramFiles\Inno Setup 7\ISCC.exe" /DVersion=1.1.0 installer\AcerToolkit.iss
```

This writes `installer\bin\AcerToolkit-Setup.exe`. `tools\make-installer-art.ps1` redraws the wizard's images from the app icon.

> [!TIP]
> Leave out `-p:EnableCompressionInSingleFile=true`. The exe gets smaller, but .NET then unpacks every assembly into memory, which roughly doubles the RAM it uses. The zips and the installer compress the exe anyway.

**Self-test:** `AcerToolkit.exe --selftest <folder>` opens every page, saves a screenshot of each to the folder, writes the result to the log and exits.

## Releasing

GitHub Actions does the work:

- **Every push to `main` and every pull request** builds the app and runs the self-test ([build.yml](.github/workflows/build.yml)).
- **A version tag** builds `Setup.exe` and both zips, and publishes a release with SHA-256 checksums ([release.yml](.github/workflows/release.yml)).

```powershell
git tag -a v1.1.0 -m "Acer Toolkit 1.1.0"
```

```powershell
git push origin v1.1.0
```

`v1.1.0` becomes a full release, and `v1.1.0-beta.1` a pre-release. The release text is the version's section of [CHANGELOG.md](CHANGELOG.md), so add a `## 1.1.0 (date)` section before tagging. A beta without its own section uses its version's.

## Project layout

- `src/AcerToolkit.Lib`: the hardware layer and logic, shared by the service and the app.
  - `ToolkitEngine.cs`: what the service runs: the control loop (fans, sensors, power mode), keyboard, firmware events and actions.
  - `Ipc/`: the pipe between the service and the app (StreamJsonRpc), and what the service offers.
  - `Hardware/`: the Acer WMI transport and protocol, capability probe, firmware events.
  - `Features/`: the fan and keyboard controllers.
  - `Monitoring/`: sensors (PawnIO, NVML, PDH).
  - `Platform/`: start with Windows, the service's registration, display and device info.
  - `Settings/`: the service's and the user's settings.
  - `Updates/`: the updater.
  - `Power/`, `Battery/`, `Automation/`.
- `src/AcerToolkit.Service`: `AcerToolkit.Service.exe`. Self-contained, it is trimmed and precompiled (ReadyToRun), so Windows starts it quickly at boot.
- `src/AcerToolkit.WPF`: the app, built with WPF UI 2.1. `Services/ToolkitClient.cs` connects it to the service (or, in a portable copy, runs the engine in the app).
- `installer/`: the Inno Setup script for `Setup.exe`, its licence page and images.

## Acknowledgements

Acer Toolkit wouldn't exist without these two projects. Like Acer Toolkit, both are free software under the GNU General Public License v3.0.

### OpenSense

> [**OpenSense**](https://github.com/archivesteak/opensense) by **archivesteak**: an open-source replacement for NitroSense and PredatorSense on Acer Nitro and Predator laptops.
> Licensed under the GNU General Public License v3.0 or later.

Acer Toolkit's hardware support is adapted from OpenSense: the Acer gaming WMI protocol (`AcerGamingFunction`) and, built on it, the power modes, fans, keyboard lighting, battery, sensors, GPU overclock, boot logo and NitroSense key. So is its architecture: a SYSTEM service that owns the hardware, with OpenSense's fan control loop, and an unelevated app that talks to it over a named pipe. Each source file adapted from OpenSense says so in its header.

### Lenovo Legion Toolkit

> [**Lenovo Legion Toolkit**](https://github.com/LenovoLegionToolkit-Team/LenovoLegionToolkit) (LLT), created by **Bartosz Cichecki** and maintained by the **LenovoLegionToolkit-Team**: a Windows utility for Lenovo gaming laptops that replaces Lenovo Vantage, Legion Zone and Legion Space.
> Licensed under the GNU General Public License v3.0.

Acer Toolkit's interface follows LLT's design: the layout and pages, the cards, the dashboard and the on-screen notices.

### Other components

| Component | Author | Licence | Used for |
| --- | --- | --- | --- |
| [WPF UI](https://github.com/lepoco/wpfui) | lepo.co | MIT | Fluent controls and windows |
| [PixiEditor ColorPicker](https://github.com/PixiEditor/ColorPicker) | PixiEditor | MIT | The keyboard colour picker |
| [StreamJsonRpc](https://github.com/microsoft/vs-streamjsonrpc) | Microsoft | MIT | The pipe between the service and the app |
| [PawnIO](https://pawnio.eu/) IntelMSR module | namazso | LGPL-2.1 | The precise CPU temperature |

## License

Copyright © Acer Toolkit contributors.

Acer Toolkit is free software: you can redistribute it and/or modify it under the terms of the [GNU General Public License v3.0](LICENSE). It is distributed in the hope that it will be useful, but **without any warranty**. Use it at your own risk.

Acer Toolkit is an independent project. It isn't affiliated with or endorsed by Acer, Lenovo, or the authors of OpenSense or Lenovo Legion Toolkit. Acer, Nitro and NitroSense are trademarks of Acer Inc.; Lenovo and Legion are trademarks of Lenovo.
