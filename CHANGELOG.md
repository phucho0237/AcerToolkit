# Changelog

## 1.1.0 (unreleased)

> **Acer Toolkit now works as OpenSense does:** a Windows service drives the laptop, and the app is only its window. Install this version with its `Setup.exe` (or let 1.0.1 or a 1.0.2 beta update itself): it installs the service and moves your settings over.

### New

- **The Acer Toolkit service** (`AcerToolkit.Service.exe`) now does everything that touches the laptop: power modes, fans, keyboard lighting, battery, sensors, GPU overclock, boot logo, the Mode key and the automatic actions. It runs as SYSTEM and starts with Windows, whether or not anyone signs in, as OpenSense's does.
  - Your power mode, fan mode and keyboard preset are set **at boot**, before the lock screen, and again after waking, after a power-on with Fast Startup, and when the adapter is plugged in or out ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)).
  - The fans keep following your curve with the app **closed**. Stopping the service (or uninstalling) hands them back to the firmware's Auto.
  - Setup always installs and starts it. **Start with Windows** no longer installs anything.
- **No more UAC prompt.** The app runs as you and talks to the service over a local pipe that only the service can create, so starting it, Start with Windows and the tray need no administrator rights. Updating asks once, for Setup.
- If the service isn't running, a red bar says so, with a **Start the service** button (one UAC prompt).
- **Settings → Troubleshooting → Logs and settings** opens the app's folder or the service's (`C:\ProgramData\AcerToolkit`), where the service keeps its log and the fan, lighting and action settings.

### Changed

- **Fans follow OpenSense's fan control:** one control loop each second; a curve uses the temperature averaged over 3 seconds, speeds up at once and slows down only when the next reading confirms it, and ignores changes under 2%. A custom speed is sent again every 30 seconds in case the firmware dropped it. If the CPU temperature can't be read for 3 seconds, the fans go back to Auto and a notice says so. **Quiet** keeps the fans on Auto, as NitroSense does; the Fans page says when.
- **Keyboard:** the service sends your preset as OpenSense's does, at start (backlight auto-off, Windows key, then the lighting) and 6 seconds after waking, whatever the keyboard reports. A static colour is sent in OpenSense's order: the four zones switched on (`SetGamingLED`), the backlight, then each zone's colour.
- **Settings are split:** the fans, lighting, power and actions are the laptop's and live with the service in `C:\ProgramData\AcerToolkit\settings.json` (only administrators can change the file; the app changes them through the service). The theme, units, tray, notices and updates are yours, in `%LocalAppData%\AcerToolkit` as before. The first start after updating takes the laptop's settings from the old file, once.
- **Start with Windows** is now an ordinary sign-in entry (the Run key), which opens the app in the tray. The old elevated logon tasks are removed by Setup.
- **The portable zips** have no service: they ask for administrator rights and drive the laptop from the app, as 1.0 did, while the app is open.
- **Uninstalling** stops and removes the service (the fans go back to Auto) and asks whether to remove the service's settings and log too.
- The red between power-on and Windows comes from the firmware, as it does with NitroSense and OpenSense.

### Improved

- **New installer**, made with Inno Setup instead of WiX. It lets you choose the **install folder** (Program Files by default), a **Start menu shortcut** (ticked) and a **desktop shortcut**, and ends with **Run Acer Toolkit now** (as you, not as administrator). Its window follows Windows' light or dark mode. Updates keep the folder you chose. A new folder outside Program Files is made writable by administrators only, as Program Files is, because the service runs from it. Installing it over 1.0.1 or a 1.0.2 beta removes the old installer's entry, so Settings → Apps lists Acer Toolkit once, and keeps your settings and Start with Windows.
- **Less memory in the tray:** Task Manager shows about 5–10 MB instead of 55–70 MB. Acer Toolkit hands its unused memory back to Windows when the window closes, and 15 seconds after starting in the tray.

## 1.0.1 (2026-11-30)

> **Updating from 1.0.0:** run the 1.0.1 `Setup.exe` over it, or replace the files from the portable zip. Your settings are kept. From 1.0.1 on, Acer Toolkit updates itself.

### New

- **Automatic updates.** Acer Toolkit checks GitHub when it starts and once a day.
  - When a new version is out, it asks over the main window: **Update now**, **Update later** (asks again at the next start) or **Skip this version**.
  - Each download is checked against its SHA-256. An installed copy runs the new `Setup.exe`; a portable copy replaces its own files. Then the new version starts.
  - Settings → Updates has the on/off switch, **Include beta versions**, and **Check now**.

### Fixed

- **Keyboard at sign-in:** your preset shows at the sign-in screen instead of the firmware's red ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)). This needs **Start with Windows** on.

## 1.0.0 (2026-11-30)

The first stable release for the **Acer Nitro 5 AN515-57**, after seven betas tested on a real laptop.

### Features

- **Dashboard:** live CPU and GPU load, clocks, temperatures and fan speeds, with quick controls for the power mode, fans, CoolBoost, power plan, GPU mode, charge limit, USB charging, refresh rate, overdrive and keyboard.
- **Fans:** Auto, Max, Custom and Curve, with your own temperature curve for each fan (2 to 12 points). Also has anti-throttle and 5-minute charts.
- **Keyboard:** 4-zone RGB with 4 presets and 8 effects. Has a live preview, read-back from the keyboard, backlight auto-off and Windows key lock.
- **Battery:** health, cycles and power draw. 80% charge limit, calibration, and USB charging while the laptop is off.
- **Actions:** rules for plugging in or out, apps starting or closing, waking and start-up.
- **GPU overclock:** NVIDIA core and memory offsets for each power mode, put back to 0 on exit.
- **Boot logo:** put your own picture at power-on, or bring Acer's back.
- **About your device:** model, serial, BIOS, hardware and battery, with a warranty check.
- The tray icon, the NitroSense and Mode keys, on-screen notices, start with Windows without a UAC prompt, a `Setup.exe` installer, optional PawnIO, and preview mode.

### Fixed since the betas

- "Plugged in" now puts the refresh rate back after "On battery" lowered it ([#1](https://github.com/phucho0237/AcerToolkit/issues/1)).
- Fans stay on Max, Custom or Curve after a power mode change, a plug-in or a restart ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)).
- Exiting always hands the fans back to Auto.
- The keyboard preset comes back after sleep, even when the keyboard restores its own lighting a few seconds later ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)).
- A power mode the firmware switches by itself after a plug-in is set again.
- Settings are no longer reset when the file is briefly locked at start-up.
- Start-up rules run once, not twice.
- A failed boot logo write keeps the previous logo.
- GPU offsets the driver refuses are no longer retried every second.
- About half the memory: 70 MB in Task Manager instead of 150 MB.

### Known limits

- On BIOS V1.22, Quiet and Turbo give about the same CPU score, because the firmware leaves the CPU's power limits alone ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)).
- English only.
