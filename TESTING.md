# Testing Acer Toolkit on a Nitro 5 AN515-57

Acer Toolkit 1.0.0 passed this list on an AN515-57 with BIOS V1.22 (see [Status](README.md#status) for the few open points). Use it to check a **new build**, a **different BIOS version**, or the parts not yet tried on a real laptop: the **GPU overclock (7.5)** and the **installer (9)**. It says what to try, what should happen, and what to send back. It takes about 45–60 minutes, and the optional parts take longer.

Report with the **[test report form](https://github.com/phucho0237/AcerToolkit/issues/new?template=test-report.yml)**, or open an issue and paste the same details.

## Before you start

1. Write down your NitroSense settings (power mode, fan mode, keyboard colours), so you can put them back.
2. **Close NitroSense completely**: its window, and its tray icon if it has one. Both apps drive the same firmware, so they fight if both run.
3. Download `AcerToolkit-<version>-Setup.exe` from the [Releases](https://github.com/phucho0237/AcerToolkit/releases) page and install it (or unzip the `-portable.zip` and run `AcerToolkit.exe`). Accept the administrator prompt.
4. Open **Settings → Troubleshooting → Copy diagnostics** and paste the result into your report. **This is the most useful single thing you can send.**

**If anything goes wrong** (fans stuck, lights off, something odd): right-click the tray icon → **Exit**. That hands the fans back to the firmware. A restart, or opening NitroSense, also puts everything back.

## 1. Start-up: must pass

| # | Do | Expected |
|---|---|---|
| 1.1 | Look at the title bar and the bottom of the window. | The badge reads **AN515-57**. There is **no red bar** saying the firmware wasn't found. |
| 1.2 | Look at the keyboard right after the first start. | The lighting **did not change**: the app keeps your current lighting as Preset 1. |
| 1.3 | Open every page in the left rail. | Nothing crashes. Cards you'd expect (fans, keyboard, battery) are shown, not hidden. |
| 1.4 | Click the **AN515-57** badge in the title bar. | **About your device** opens: model, BIOS, CPU, GPU and its memory, RAM, drives, screen (resolution and Hz) and battery look right. The serial shows as dots until you click the eye. |
| 1.5 | In **About your device**: look at the **Acer firmware** card, then click a copy button and **Check warranty**. | The card says **Found (AcerGamingFunction)** and lists the power modes and features. Copy pastes the value; Check warranty opens Acer's warranty page. Send a screenshot of this window with your report (the serial stays hidden). |
| 1.6 | About page → **About your device** → **Open**. | The same window opens. |

If 1.1 fails, stop here and send the diagnostics and log (Settings → Log and settings folder → `log.txt`).

## 2. Sensors (Dashboard)

| # | Do | Expected |
|---|---|---|
| 2.1 | Compare CPU/GPU temperature and both fan RPMs with NitroSense or HWiNFO. | Within a few °C and a few hundred RPM. |
| 2.2 | Unplug the adapter and leave the laptop idle for a minute. | The GPU shows as sleeping or "-". The NVIDIA GPU is **not kept awake** by Acer Toolkit (Task Manager → Performance → GPU 1 is idle). |
| 2.3 | Settings → Sensors → **Precise CPU temperature (PawnIO)**. | The switch is **off and greyed out**, with **Download PawnIO** and **Check again** buttons. |
| 2.4 | Optional: click **Download PawnIO**, install it, click **Check again**, then turn the switch on. | The buttons go away, the switch turns on, and the CPU temperature moves more smoothly. |

## 3. Power modes

| # | Do | Expected |
|---|---|---|
| 3.1 | Dashboard → Power mode: try each mode listed (Quiet, Balanced, Performance, and Turbo if shown). | A notice appears, and the mode sticks when you leave the page and come back. |
| 3.2 | Run a CPU benchmark (for example Cinebench) in **Quiet**, then in **Performance**. | Higher CPU power or score in Performance. On BIOS V1.22 the scores are about the same, because the firmware leaves the CPU's power limits alone ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)); on another BIOS, a clear difference is worth reporting. Write both scores in your report. With PawnIO on, the log has a "CPU power limits" line at start and whenever the limits change: include those lines too, or the line saying why they aren't available. |
| 3.3 | Press the laptop's **Mode** key a few times. | The mode steps through the ones ticked in Settings, with a notice each time. |
| 3.4 | Turbo, if listed: try it on battery, then plugged in. | It works plugged in. On battery it may be refused, and that's fine. |

## 4. Fans

| # | Do | Expected |
|---|---|---|
| 4.1 | Fans → Fan mode **Max**. | Both fans spin up to full within a few seconds, around 5000+ RPM. |
| 4.2 | Fan mode **Auto**. | The fans settle back to normal. |
| 4.3 | **Custom**, CPU and GPU boost at 50%. | Fans clearly faster than Auto. Changing the sliders changes the speed. |
| 4.4 | **Curve**, then run a game or benchmark. | Fan speed follows the curve as the temperature rises. The dot on each curve shows the current point. |
| 4.4b | On a curve: double-click empty space, then right-click the new point. | A point is added where you clicked, then removed. You can't go below 2 points or above 12. |
| 4.4c | Click a point, press the arrow keys, then **Delete**. Then double-click a point. | Left/Right move it by 1 °C, Up/Down by 10%, never past its neighbours; Delete removes it; a double-click on a point removes it too. |
| 4.4d | Make a curve with 4 or more points, close Acer Toolkit from the tray and start it again. | The curve is the same, and the fans still follow it (4.4). |
| 4.5 | **CoolBoost** on, then off. | Fans faster with it on. |
| 4.6 | While on **Max**, exit from the tray. | The fans go back to Auto, the firmware's normal behaviour. |
| 4.6b | Then start Acer Toolkit again (with the "Plugged in" rule on, if you use it). | The fans go back to **Max** and stay there. |
| 4.6c | On **Max** or **Curve**, change the power mode, and plug the adapter in and out. | The fans stay on Max or follow the curve. If the firmware drops them to Auto, they come back within about 5 seconds, and the log says "the firmware switched them". |

## 5. Keyboard

| # | Do | Expected |
|---|---|---|
| 5.1 | Static effect: give zones 1–4 four different colours. | The colours land **left to right**: zone 4 is the numpad. Tell us if the order or the colours are off. |
| 5.2 | Try every effect (Breathing, Neon, Wave, Shifting, Zoom, Meteor, Twinkling), changing speed and direction. | Each effect shows, speed changes it, and direction flips Wave and Shifting. |
| 5.3 | Brightness 0 / 25 / 50 / 75 / 100. | Five distinct levels, with 0 off. |
| 5.4 | Click **Off**, then **Preset 2**. | The lights go off, then come back as Preset 2. |
| 5.5 | **Read from keyboard**. | The page shows what the keyboard displays. |
| 5.6 | Backlight auto-off on, then don't type for 30 s. | The backlight turns off, and comes back when you type. |
| 5.7 | Windows key lock on. | The Windows key does nothing. Off brings it back. |
| 5.8 | Sleep the laptop, then wake it, and wait 15 seconds. | The active preset is restored, if "Restore lighting at start" is on, and stays. |
| 5.9 | With **Start with Windows** on, start Acer Toolkit once after updating, which installs the service. Check `services.msc`: **Acer Toolkit** is Running and set to Automatic. Then shut down, power on and wait at the lock screen. Then restart. Then sleep and wake. | The active preset shows at the lock screen each time, instead of the firmware's red. The log has "Keyboard service: the service started; sending preset N after X s" (power-on and restart) or "Windows woke up; …" (sleep, and a power-on with Fast Startup). It also has "the keyboard changed it back" if the keyboard reset it afterwards. Send these lines. |

## 6. Battery

| # | Do | Expected |
|---|---|---|
| 6.1 | Battery page. | Percentage, health, cycles and capacity look sensible and match Windows or BatteryInfoView. |
| 6.2 | Battery charge limit on, with the adapter in and the battery above 80%. | The battery stops charging ("Plugged in, not charging"). Off resumes charging. |
| 6.3 | USB charging "Until 30%", then shut down with a phone plugged into the USB port marked for power-off charging (try each port if unsure). | The phone charges while the laptop is off. |
| 6.4 | **Optional, takes hours:** battery calibration. | Only if you're willing. It runs a full charge, drain and charge. |

## 7. Display and graphics

| # | Do | Expected |
|---|---|---|
| 7.1 | Refresh rate: switch between the listed rates. | The screen changes rate, which you can confirm in Windows display settings. |
| 7.2 | LCD overdrive on, then off. | No error, and the setting is remembered after reopening the app. |
| 7.3 | Turn off screens. | The screen goes black until you move the mouse. |
| 7.4 | **Optional, needs a restart:** GPU mode → Discrete only, restart, then set it back to Hybrid and restart. | Only if the option is shown. After the restart, the NVIDIA GPU drives the display. Setting it back restores Hybrid. |
| 7.5 | **Optional:** Dashboard → **GPU overclock**: click **Read limits from the driver**, turn it on, set Performance core +100 MHz, switch to Performance and run a game. | The card shows the driver's limits. The GPU core clock in a game is about 100 MHz higher (check with HWiNFO or GPU-Z). |
| 7.5b | With 7.5 still on: switch to Balanced (offsets 0), then back to Performance. Then sleep and wake the laptop, and run the game again. | The extra 100 MHz goes away in Balanced and comes back in Performance, and is still there after sleep. |
| 7.5c | Turn the overclock off; then turn it on again and exit from the tray. Unplug the adapter and leave the laptop idle for a minute. | Both times the offset goes back to 0 (HWiNFO or GPU-Z). While idle the NVIDIA GPU still goes to sleep (Task Manager → GPU 1 idle), as in 2.2. |
| 7.6 | Settings → Firmware: is there a **Boot logo** card? | It should be there on the AN515-57. **Say in the report whether it is**, even if you skip 7.7. |
| 7.7 | **Optional, needs restarts:** **Boot logo** → **Choose picture…** with a large PNG or phone photo, then restart. Afterwards **Restore Acer logo** and restart again. | The card says it converted the picture and shows a preview. Your picture shows at power-on, centred on black; after restoring, the Acer logo is back. If the picture doesn't show, try a small GIF and say which worked. |

## 8. App behaviour

| # | Do | Expected |
|---|---|---|
| 8.1 | Press the **NitroSense key** (next to the numpad). | The window shows or hides. |
| 8.2 | Close the window. | It hides to the tray. The tray menu changes the power mode, fans and presets. |
| 8.3 | Settings → Start with Windows on, then restart. | Acer Toolkit starts **without a UAC prompt**, and your settings are applied. |
| 8.4 | Actions: enable "On battery" and "Plugged in", then unplug the adapter, wait 10 s, and plug it back in. Do it twice. | Unplugged: Quiet and the lowest refresh rate (60 Hz), with notices. Plugged in: Balanced and back to the **highest** rate (144 Hz), with notices, every time. |
| 8.5 | Add a rule "App starts → Performance" for `notepad`, then open Notepad. | The power mode switches. |
| 8.6 | Leave it running for a few hours or overnight. | No crash. In Task Manager, Acer Toolkit uses under 1% CPU. |
| 8.7 | Settings → Updates → **Check now**. | "This is the newest version", or the newer version with **What's new** and **Update**. |
| 8.8 | When a newer version is out (or with "Include beta versions" on, a newer beta): start Acer Toolkit with its window. Then exit, start it in the tray (Start minimized), wait 30 s and open the window. | An "Update Acer Toolkit" window asks about it over the main window, as the window opens. Started in the tray, nothing shows until you open the window. The tray menu has "Update to …" either way. |
| 8.9 | In that window: **Update later**, then restart Acer Toolkit. Then **Skip this version**, and restart it again. | Later: it asks again at the next start. Skip: it doesn't ask any more, and Settings → Updates says you skipped it. |
| 8.10 | Settings → Updates → **Update** (or **Update now** in the window). | The download progress shows, then Acer Toolkit closes and the new version starts by itself (installed copy: the installer's progress window shows first). Your settings are kept. |

## 9. Installer

| # | Do | Expected |
|---|---|---|
| 9.1 | Run `-Setup.exe`, install, then click **Launch** at the end. | It installs to `C:\Program Files\Acer Toolkit`, an **Acer Toolkit** Start menu entry appears, and the app starts after the administrator prompt. |
| 9.2 | When a newer release is out, install it while the old one is running. | The old version closes and the new one replaces it. There's still only one Acer Toolkit in Settings → Apps, and your settings are kept. |
| 9.3 | With Start with Windows on and fans on **Max**, uninstall from Settings → Apps. | The app closes and the fans go back to Auto. `C:\Program Files\Acer Toolkit` is gone. After a restart, nothing starts at sign-in. |

## What to send back

- Diagnostics text (step 4 of *Before you start*).
- The pass/fail result for each section, with a sentence about anything odd.
- `log.txt` (Settings → Log and settings folder), especially after a failure.
- Screenshots of anything that looks wrong.
- Your BIOS version, which is in the diagnostics.
