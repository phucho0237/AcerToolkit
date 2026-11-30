# Testing Acer Toolkit on a Nitro 5 AN515-57

Use this checklist to test a **new build**, a **different BIOS**, or the part nobody has tried on a real laptop yet: the **GPU overclock (7.5–7.7)**. Each check says what to do and what should happen.

It takes 45–60 minutes. Skip anything marked **Optional** if you're short on time.

Send the results with the **[test report form](https://github.com/phucho0237/AcerToolkit/issues/new?template=test-report.yml)**.

## Before you start

1. Write down your NitroSense settings (power mode, fan mode, keyboard colours) so you can put them back.
2. **Close NitroSense completely**, including its tray icon. Both apps drive the same firmware and fight if both run.
3. Install `AcerToolkit-<version>-Setup.exe` from [Releases](https://github.com/phucho0237/AcerToolkit/releases), or unzip the portable zip and run `AcerToolkit.exe`. Accept the administrator prompt.
4. Settings → Troubleshooting → **Copy diagnostics**, and paste it into your report. **This is the most useful thing you can send.**

> [!TIP]
> If anything goes wrong (fans stuck, lights off), right-click the tray icon → **Exit**. That hands everything back to the firmware. A restart does too.

## 1. Start-up

| # | Do | Expected |
| --- | --- | --- |
| 1.1 | Look at the title bar and the bottom of the window. | The badge reads **AN515-57**, and there's **no red bar** saying the firmware wasn't found. |
| 1.2 | Look at the keyboard right after the first start. | The lighting **didn't change**. Your current lighting is kept as Preset 1. |
| 1.3 | Open every page in the left rail. | Nothing crashes. The fans, keyboard and battery cards are shown. |
| 1.4 | Click the **AN515-57** badge. | **About your device** opens with the right model, BIOS, CPU, GPU, RAM, drives, screen and battery. The serial shows as dots until you click the eye. |
| 1.5 | In that window: check the **Acer firmware** card, click a copy button, then click **Check warranty**. | The card says **Found (AcerGamingFunction)**. Copy works, and Check warranty opens Acer's page. Send a screenshot of this window; the serial stays hidden. |

> [!IMPORTANT]
> If 1.1 fails, stop here and send the diagnostics and `log.txt`.

## 2. Sensors

| # | Do | Expected |
| --- | --- | --- |
| 2.1 | Compare the CPU and GPU temperatures and both fan speeds with NitroSense or HWiNFO. | Within a few °C and a few hundred RPM. |
| 2.2 | Unplug the adapter and leave the laptop idle for a minute. | The GPU shows as sleeping. In Task Manager, the NVIDIA GPU (GPU 1) is idle: Acer Toolkit doesn't keep it awake. |
| 2.3 | Settings → Sensors → **Precise CPU temperature (PawnIO)**. | The switch is off and greyed out, with **Download PawnIO** and **Check again** buttons. |
| 2.4 | **Optional:** install PawnIO, click **Check again**, then turn the switch on. | The switch turns on, and the CPU temperature moves more smoothly. |

## 3. Power modes

| # | Do | Expected |
| --- | --- | --- |
| 3.1 | Dashboard: try each power mode. | A notice appears, and the mode sticks when you leave the page and come back. |
| 3.2 | Run a CPU benchmark (such as Cinebench) in **Quiet**, then in **Performance**. | On BIOS V1.22 the scores are about the same ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)). On another BIOS, a clear difference is worth reporting. **Write both scores in your report.** With PawnIO on, also send the "CPU power limits" lines from the log. |
| 3.3 | Press the **Mode** key a few times. | It steps through the modes ticked in Settings, with a notice each time. |
| 3.4 | If Turbo is listed: try it on battery, then plugged in. | It works plugged in. On battery it may be refused, which is fine. |

## 4. Fans

| # | Do | Expected |
| --- | --- | --- |
| 4.1 | Fan mode **Max**. | Both fans reach full speed (about 5000+ RPM) within a few seconds. |
| 4.2 | Fan mode **Auto**. | The fans settle back. |
| 4.3 | **Custom**, with both boosts at 50%. | The fans are clearly faster than on Auto, and the sliders change the speed. |
| 4.4 | **Curve**, then run a game or a benchmark. | The fan speed follows the curve as the temperature rises. A dot shows the current point. |
| 4.5 | On a curve, double-click empty space, then right-click the new point. | A point is added, then removed. There are always between 2 and 12 points. |
| 4.6 | Click a point, use the arrow keys, then press **Delete**. | Left/Right move it 1 °C and Up/Down 10%, never past its neighbours. Delete removes it. |
| 4.7 | Make a curve with 4 or more points, exit from the tray and start Acer Toolkit again. | The curve is the same, and the fans still follow it. |
| 4.8 | **CoolBoost** on, then off. | The fans are faster with it on. |
| 4.9 | On **Max**, exit from the tray. | The fans go back to Auto. |
| 4.10 | Start Acer Toolkit again. | The fans go back to **Max** and stay there. |
| 4.11 | On **Max** or **Curve**, change the power mode, then plug the adapter in and out. | The fans keep their mode. If the firmware drops them to Auto, they're back within about 5 seconds. |

## 5. Keyboard

| # | Do | Expected |
| --- | --- | --- |
| 5.1 | Static effect: give zones 1–4 four different colours. | The colours go **left to right**, with zone 4 on the numpad. |
| 5.2 | Try every effect, changing the speed and direction. | Each effect shows. Speed changes it, and direction flips Wave and Shifting. |
| 5.3 | Brightness 0, 25, 50, 75, 100. | Five different levels, with 0 off. |
| 5.4 | Click **Off**, then **Preset 2**. | The lights go off, then come back as Preset 2. |
| 5.5 | **Read from keyboard**. | The page shows what the keyboard is showing. |
| 5.6 | Turn on backlight auto-off, then don't type for 30 seconds. | The backlight turns off, and comes back when you type. |
| 5.7 | Turn on Windows key lock. | The Windows key does nothing until you turn it off. |
| 5.8 | Sleep and wake the laptop, then wait 15 seconds. | The active preset comes back and stays. |
| 5.9 | Turn on **Start with Windows**. In `services.msc`, check that **Acer Toolkit** is *Running* and *Automatic*, and that its *Path to executable* is `AcerToolkit.Service.exe`. Then shut down and power on, restart, and sleep and wake. | The keyboard is red from power-on (that's the firmware) and switches to your preset by the lock screen, after a shutdown too. The log has a "sending preset" line and four "sending it again" lines each time. **Send the log lines that start with "Keyboard service:"**, and say which of them the keys changed at, if you can tell. |

## 6. Battery

| # | Do | Expected |
| --- | --- | --- |
| 6.1 | Open the Battery page. | The charge, health, cycles and capacity match Windows or BatteryInfoView. |
| 6.2 | Turn on the charge limit, plugged in, with the battery above 80%. | It stops charging ("Plugged in, not charging"). Turning the limit off resumes charging. |
| 6.3 | Set USB charging to "Until 30%", then shut down with a phone plugged in. Try each USB port if you're unsure which one charges. | The phone charges while the laptop is off. |
| 6.4 | **Optional, takes hours:** battery calibration. | It runs a full charge, drain and charge. |

## 7. Display and graphics

| # | Do | Expected |
| --- | --- | --- |
| 7.1 | Switch between the listed refresh rates. | The screen's rate changes (check it in Windows display settings). |
| 7.2 | Turn LCD overdrive on, then off. | No error. The setting is still there after reopening the app. |
| 7.3 | Click **Turn off screens**. | The screen goes black until you move the mouse. |
| 7.4 | **Optional, needs restarts:** set GPU mode to Discrete only and restart. Then set it back to Hybrid and restart. | After the first restart the NVIDIA GPU drives the display, and after the second it's back to Hybrid. |
| 7.5 | **Optional:** Dashboard → **GPU overclock** → **Read limits from the driver**. Turn it on, give Performance +100 MHz on the core, switch to Performance and run a game. | The GPU core clock is about 100 MHz higher (check with HWiNFO or GPU-Z). |
| 7.6 | With 7.5 still on: switch to Balanced, then back to Performance. Then sleep and wake, and run the game again. | The extra 100 MHz goes away in Balanced and comes back in Performance, and is still there after waking. |
| 7.7 | Turn the overclock off. Then turn it on again, and exit from the tray. | Both times the offset goes back to 0. Idle and unplugged, GPU 1 still goes to sleep, as in 2.2. |
| 7.8 | Settings → Firmware: is there a **Boot logo** card? | It should be there. **Say whether it is**, even if you skip 7.9. |
| 7.9 | **Optional, needs restarts:** **Choose picture…** with a large PNG or photo, and restart. Then **Restore Acer logo**, and restart again. | Your picture shows at power-on, centred on black, and then the Acer logo is back. If it doesn't show, try a small GIF. |

## 8. App behaviour

| # | Do | Expected |
| --- | --- | --- |
| 8.1 | Press the **NitroSense key**, next to the numpad. | The window shows or hides. |
| 8.2 | Close the window. | It hides to the tray. The tray menu changes the power mode, fans and presets. |
| 8.3 | Turn on Start with Windows, then restart. | Acer Toolkit starts **without a UAC prompt**, with your settings applied. |
| 8.4 | Actions: turn on "On battery" and "Plugged in". Unplug the adapter, wait 10 seconds and plug it back in. Do it twice. | Unplugged: Quiet and 60 Hz. Plugged in: Balanced and the **highest** rate (144 Hz). Each change shows a notice. |
| 8.5 | Add a rule "App starts → Performance" for `notepad`, then open Notepad. | The power mode switches. |
| 8.6 | Leave it running for a few hours, or overnight. | No crash, and under 1% CPU in Task Manager. |
| 8.7 | Settings → Updates → **Check now**. | It says this is the newest version, or shows the newer one with **What's new** and **Update**. |
| 8.8 | When a newer version is out: start Acer Toolkit with its window. Then exit, start it in the tray, wait 30 seconds and open the window. | The "Update Acer Toolkit" window asks about the update over the main window. Started in the tray, it waits until you open the window. |
| 8.9 | Click **Update later**, then restart Acer Toolkit. Then click **Skip this version**, and restart it again. | Update later: it asks again at the next start. Skip: it stops asking, and Settings → Updates says you skipped that version. |
| 8.10 | Click **Update now**. | You see the download progress, then the new version starts by itself, with your settings kept. |

## 9. Installer

| # | Do | Expected |
| --- | --- | --- |
| 9.1 | Run `Setup.exe`. Keep the suggested folder, leave **Start menu shortcut** ticked, tick **Desktop shortcut**, and leave **Run Acer Toolkit now** ticked at the end. | It installs to `C:\Program Files\Acer Toolkit`, both shortcuts appear, and the app starts without a second administrator prompt. |
| 9.2 | Install a newer version while the old one is running. Untick **Desktop shortcut** this time. | It doesn't ask for a folder. The old one closes and is replaced, and the desktop shortcut goes. Settings → Apps lists Acer Toolkit only once, and your settings are kept. |
| 9.3 | Over a copy installed with the 1.0.1 or 1.0.2-beta `Setup.exe`, with Start with Windows on, install this version. | Settings → Apps lists Acer Toolkit only once. Start with Windows is still on, and your settings are kept. |
| 9.4 | **Optional:** uninstall, then install again into another folder, such as `D:\Acer Toolkit`. Then Settings → Updates → **Check now**. | It installs and runs from there. Updates offer the installer (not a zip), and in the folder's Properties → Security, only SYSTEM and Administrators can modify it. |
| 9.5 | With Start with Windows on and the fans on **Max**, uninstall from Settings → Apps. | The app closes and the fans go back to Auto. The install folder and the **Acer Toolkit** service are gone, and nothing starts at the next sign-in. |

## What to send back

- The diagnostics (step 4 of *Before you start*).
- Pass or fail for each section, with a sentence about anything odd and its check number (for example "5.1: zones 2 and 3 are swapped").
- `log.txt` (Settings → Troubleshooting → Log and settings folder), especially after a failure.
- Screenshots of anything that looks wrong.
