# Changelog

## 1.2.0 (unreleased)

### New

- **Nitro 5 AN515-55 support.** It uses the same Acer firmware interface as the AN515-57, so the same features work wherever its firmware answers for them; the rest are hidden. It hasn't been tested on a real AN515-55 yet: About says so, and test reports are welcome.
- **Live keyboard preview.** The four zones on the **Keyboard** page now play the effect zone by zone, at the chosen speed and brightness, instead of pulsing together: Wave and Shifting move left to right or right to left, as set; Breathing fades every zone in and out together; Zoom spreads from the middle. The firmware doesn't report its animation, so the preview follows the effect closely but isn't a frame-for-frame copy of the keyboard.

### Changed

- **Shutting down** hands the fans back to Auto first, because Windows ends the service soon after it hears of the shutdown. Each step has its own time limit, and the service log says when it started stopping and how long it took.

### Fixed

- **Installing outside Program Files** into a folder that already existed left its permissions as they were, so other users could replace the service's files. Setup now limits that folder to administrators too, as it does a folder it makes. It refuses a folder that has other files in it or is a link to another folder. It also refuses a place where other users could move the folder aside, such as inside a folder you made yourself: they could then put their own service in its place. If Setup can't check this, for example because PowerShell is blocked, it refuses the folder too. Program Files is always allowed.
- **Updating from the app** now says why when Setup refuses the install folder, and that you can uninstall and install the new version into another folder. Before, it asked whether the administrator prompt was declined.
- **The service's pipe** now refuses a message larger than the biggest boot logo needs (about 48 MB), and closes that connection, instead of reading a message of any size.
- **The service log** now records a failure in work the service does in the background, such as your actions, the Mode key and the steps after waking, instead of losing it.
- **Firmware errors from WMI itself**, such as after WMI restarts, are now handled like any other firmware error instead of breaking the service's control loop. After 3 failed calls in a row the service connects to WMI again and sends your power mode, fan mode and keyboard lighting again, but not once it has started shutting down. At boot it also keeps waiting for the firmware through these errors.
- **When the firmware refuses the fan mode**, the service log says so once, then at most once a minute with a count, instead of every second.
- A few icons didn't follow the app's accent colour: the battery icon on the **Battery** page, the icons in **About your device** and the update window, the update window's **What's new in this version** link, and the on-screen pop-up. They now use Acer red, or your Windows accent colour with **Follow Windows' accent colour** turned on, like the rest of the app.

## 1.1.0 (2026-12-01)

> **Acer Toolkit now works as OpenSense does:** a Windows service drives the laptop from boot, and the app is its window, without a UAC prompt. Install this version with its `Setup.exe`, or let 1.0.1 or a 1.0.2 beta update itself. Setup installs the service, and your settings move over by themselves.
>
> Updated from inside 1.0.x, the app comes back as administrator that one time; from the next start it runs without.

### New

- **The Acer Toolkit service** (`AcerToolkit.Service.exe`) does everything that touches the laptop: power modes, fans, keyboard lighting, battery, sensors, GPU overclock, boot logo, the Mode key and your automatic actions. It runs as SYSTEM and starts with Windows, whether or not anyone signs in.
  - **Keyboard at boot ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)):** your preset, power mode and fan mode are set before the lock screen, and again after waking. Confirmed on an AN515-57 after a shutdown, a restart and sleep.
  - **Fans with the app closed:** the service keeps following your curve. Stopping or uninstalling it hands the fans back to the firmware's Auto.
- **No UAC prompt:** the app runs as you and talks to the service over a local pipe that only the service can create. Only Setup asks for administrator rights, when installing or updating.
- **Service status:** a red bar shows when the service isn't installed or isn't running, with a **Start the service** button.
- **Follow Windows' accent colour:** a switch in Settings → Appearance uses your Windows accent colour instead of Acer's red, and follows it when you change it. It is off by default.
- **Logs and settings:** Settings → Troubleshooting has a **Service** button for `C:\ProgramData\AcerToolkit` (the service's log and settings) next to the app's folder.

### Changed

- **Fans use OpenSense's fan control.**
  - One control loop, once a second.
  - A curve follows the temperature averaged over 3 seconds, speeds up at once, slows down only when the next reading agrees, and ignores changes under 2%.
  - A custom speed is sent again every 30 seconds, in case the firmware dropped it.
  - If the CPU temperature can't be read for 3 seconds, the fans go back to Auto and a notice says so.
  - **Quiet** keeps the fans on Auto. The Fans page and Dashboard say when the fans aren't doing what you set.
- **Keyboard uses OpenSense's order.** At start, the backlight auto-off and the Windows key are sent first, then your preset; after waking, all of it again after 6 seconds. A static colour switches the four zones on, sets the backlight, then each zone's colour.
- **Settings are split.** The fans, lighting, power and actions belong to the laptop and live with the service in `C:\ProgramData\AcerToolkit\settings.json`. Theme, units, tray, notices and updates are yours, in `%LocalAppData%\AcerToolkit` as before. The first start takes 1.0's settings over, once.
- **Start with Windows** is an ordinary sign-in entry that opens the app in the tray. It no longer installs anything, and Setup removes 1.0's elevated tasks.
- **Updates** download to your own folder and run Setup, which asks for administrator rights once and starts the new version as you. Declining the prompt leaves the app open, with a message.
- **The portable zips** have no service: they ask for administrator rights and drive the laptop only while the app is open, as 1.0 did.
- **Uninstalling** stops and removes the service (the fans go back to Auto), and asks whether to remove the service's settings and log.

### Improved

- **New installer**, made with Inno Setup instead of WiX.
  - You choose the **install folder** (Program Files by default), a **Start menu shortcut** and a **desktop shortcut**, and it ends with **Run Acer Toolkit now**, as you.
  - It follows Windows' light or dark mode, and updates keep the folder you chose.
  - A new folder outside Program Files is writable by administrators only, because the service runs from it.
  - Over 1.0.1 or a 1.0.2 beta, it removes the old installer's entry, so Settings → Apps lists Acer Toolkit once.
- **Less memory in the tray:** about 5–10 MB in Task Manager instead of 55–70 MB.

### Fixed since 1.1.0-beta.1

- **The service's folder is checked before it is used.** If `C:\ProgramData\AcerToolkit` is a link, or someone other than SYSTEM or Administrators made it, it is moved aside and made again. Links and other people's files inside it are removed. If the folder still can't be trusted, the service doesn't run.
- **The portable copy secures the same folder.** If it can't, it keeps the laptop's settings in your own folder.
- **The service checks what the app sends.**
  - Settings from the app or from the file are kept within the ranges the app offers: fan speeds, curves, temperatures, keyboard colours, presets and actions.
  - Missing parts get their defaults, so a damaged file can no longer stop the fans being controlled.
  - Power modes and GPU modes the laptop doesn't have are ignored.
  - A boot logo over 35 MB is refused before it is read.
- **A settings save that fails no longer stops the service.**
- **Fewer leaks.** Process and firmware events are released at once, and Setup's close step releases the processes it checks.
- **Settings → Updates** shows the update status again after you leave the page and come back.
- **About your device:**
  - It shows the **Part number** (such as NH.QEHSV.001), taken from the serial number. The firmware's SKU field is all zeros on the AN515-57, so it is no longer shown.
  - **Check warranty** opens Acer's support page for your region. It takes the serial number, SNID or part number. The US page it opened before only knows laptops sold in the US.
  - The base clock and cache sizes are shown as Intel rates them (2.70 GHz, L2 7.5 MB), not rounded.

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
