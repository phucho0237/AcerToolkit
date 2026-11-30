# Changelog

## 1.0.2 (unreleased)

### Fixed

- **Keyboard at the lock screen:** your preset now shows as soon as the lock screen appears, as with OpenSense ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)).
  - A small Windows service, **Acer Toolkit**, replaces the "AcerToolkit Keyboard at boot" task. It starts with Windows and sets the lighting at boot and each time Windows wakes, including a power-on with Fast Startup.
  - **Start with Windows** installs it, and the first start of this version swaps out the old task. Turning Start with Windows off, or uninstalling, removes the service.
  - The service has its own small exe, `AcerToolkit.Service.exe`, next to `AcerToolkit.exe`, as OpenSense's has. It doesn't load the whole app, and in Setup and the portable zip it is precompiled, so it should set the lighting while Windows is still loading rather than at the lock screen. Its log line says how long it took to start. The first start of this version moves a service installed by 1.0.2-beta.2 or beta.3 to it.
  - After a shutdown, the keyboard took the service's lighting but kept showing red until sign-in. The service now sends the preset again 2, 5, 9 and 15 seconds after the first time, whatever the keyboard reports, as OpenSense does after waking.
  - Turning on **Start with Windows** starts the service straight away, not only at the next boot.
  - The red between power-on and Windows comes from the firmware, as it does with NitroSense and OpenSense.

### Improved

- **New installer**, made with Inno Setup instead of WiX. It lets you choose the **install folder** (Program Files by default), a **Start menu shortcut** (ticked) and a **desktop shortcut**, and ends with **Run Acer Toolkit now**. Its window follows Windows' light or dark mode. Updates keep the folder you chose. A new folder outside Program Files is made writable by administrators only, as Program Files is, because the keyboard service runs from it. Installing it over 1.0.1 or an earlier 1.0.2 beta removes the old installer's entry, so Settings → Apps lists Acer Toolkit once, and keeps your settings and Start with Windows. Updating from those versions shows the new installer's wizard once; after that, updates install on their own again.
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
