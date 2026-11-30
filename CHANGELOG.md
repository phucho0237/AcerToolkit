# Changelog

## 1.0.2 (unreleased)

### Fixed

- The keyboard preset now comes on at the lock screen, as with OpenSense ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)). The boot task is replaced by a Windows service, "Acer Toolkit" (`AcerToolkit.exe --service`), which works like OpenSense's. It runs as LocalSystem and Windows starts it automatically at boot, after WMI. It sends the active preset when it starts, and again each time Windows resumes. A power-on with Fast Startup counts as a resume, which a service hears about straight away; the event-log trigger the old task waited for came seconds later. For 12 seconds after each send it checks the keyboard every second and sends the preset again if the keyboard put its own lighting back. Between those moments it gives its memory back to Windows, a few MB. **Start with Windows** installs the service, and turning it off or uninstalling removes it. The first start of this version replaces the old "AcerToolkit Keyboard at boot" task with the service.
- Less memory in the tray: when the window closes, or 15 seconds after starting in the tray, Acer Toolkit hands its unused pages back to Windows. Task Manager shows about 5–10 MB instead of 55–70 MB.

## 1.0.1 (2026-11-30)

**Updating from 1.0.0:** run the 1.0.1 `Setup.exe` over it (it replaces 1.0.0 and keeps your settings), or replace `AcerToolkit.exe` from the portable zip. From 1.0.1 on, Acer Toolkit updates itself.

### New

- **Updates:** with **Automatic updates** on (the default), Acer Toolkit checks GitHub each time it starts, and once a day while it runs. When a newer release is out, it asks over the main window when that opens (started in the tray, when you open it): **Update now**, **Update later** (asks again at the next start) or **Skip this version** (no more asks until a newer one). Update now downloads it, checks its SHA-256 against the release, installs it and restarts. An installed copy runs the new `Setup.exe` on its own. A portable copy has its files replaced in place. Settings → Updates has the switch, "Include beta versions", and Update for a skipped version. Version 1.0.0 has no updater, so 1.0.1 itself still has to be downloaded by hand.

### Fixed

- The keyboard shows your preset as soon as Windows starts, at the sign-in screen, instead of the firmware's red until you sign in. With **Start with Windows** on, a second scheduled task, "AcerToolkit Keyboard at boot", runs as SYSTEM when Windows starts or wakes (which covers Fast Startup). It sends the active preset and exits, so nothing stays running. Turning off Start with Windows removes it.

## 1.0.0 (2026-11-30)

The first stable release for the **Acer Nitro 5 AN515-57**, after seven betas tested on a real laptop.

### Features

- **Dashboard:** live CPU/GPU load, clocks, temperatures and fan speeds, with quick controls for power mode, fans, CoolBoost, Windows power plan, GPU mode, charge limit, USB charging, refresh rate, overdrive and keyboard.
- **Fans:** Auto, Max, Custom and Curve, with your own temperature curve for each fan. Double-click to add a point, double-click or right-click to remove one (2 to 12 points), and arrow keys and Delete for the selected point. Anti-throttle and 5-minute charts.
- **Keyboard:** 4-zone RGB, 4 presets and 8 effects with live preview, read-back from the keyboard, backlight auto-off and Windows key lock.
- **Battery:** health, cycles and power draw; 80% charge limit, calibration, and USB charging while off.
- **Actions:** rules for plugging in or unplugging, apps starting or closing, waking and start-up. Refresh-rate rules can pick the screen's **Highest** or **Lowest** rate.
- **GPU overclock:** NVIDIA core and memory clock offsets for each power mode, put back to 0 when Acer Toolkit closes.
- **Boot logo:** replace Acer's power-on logo with your own picture, or put Acer's back.
- **About your device:** model, serial, BIOS, processor, graphics, memory, drives, screens and battery, with a warranty check. Opened by clicking the model in the title bar.
- **Tray icon**, the **NitroSense key** and **Mode key**, on-screen notices, start with Windows without a UAC prompt, and a Setup.exe installer.
- **PawnIO** for a precise CPU temperature: optional and off by default, with a download link in Settings.
- **Preview mode** (`--preview`) shows every card on a PC without the Acer firmware.

### Fixed since the betas

- The "Plugged in" rule now puts the refresh rate back after "On battery" lowered it to 60 Hz ([#1](https://github.com/phucho0237/AcerToolkit/issues/1)).
- Fans stay on Max, Custom or your curve after a power mode change, a plug-in or a restart. The firmware used to reset them to Auto, and Acer Toolkit now reads them back every 5 seconds and sets them again ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)).
- Exiting always hands the fans back to Auto, so they aren't left at a fixed speed with nothing watching the temperature.
- The keyboard preset comes back after sleep, even when the keyboard restores its own lighting a few seconds after waking ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)).
- A power mode the firmware switches by itself after a plug-in is set again.
- Settings are no longer overwritten with defaults when the file is briefly locked at start-up.
- The rules for the current power source run once at start-up, not twice.
- A failed boot logo write keeps the previous logo.
- Refused GPU offsets are no longer retried every second.

### Memory

- About **70 MB** in Task Manager instead of about 150 MB. The app is no longer packed with single-file compression, which unpacked everything into memory, and the window is freed while Acer Toolkit sits in the tray.

### Known limits

- On BIOS V1.22, Quiet and Turbo give about the same CPU score: the CPU's power limits don't change between modes ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)).
- Not yet tried on the laptop: the GPU overclock and the `Setup.exe` installer (the tester used the portable zip).
- English only. Updates come from the Releases page.
