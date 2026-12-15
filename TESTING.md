# Testing Acer Toolkit on a Nitro 5 AN515-57 or AN515-55

Use this checklist to test a **new build** or a **different BIOS**. Each check says what to do and what should happen.

What still needs a real laptop most:

- the **GPU overclock** (9.5–9.7);
- **updating from inside 1.1** (11.3–11.5);
- everything not re-tested since the app moved into the service (sections 4–10).

Checks marked **✓ 1.1.0-beta.1** passed on the tester's AN515-57 (BIOS V1.22); repeat them only on a new BIOS or if something changed.

**On an AN515-55:** nothing has been tried yet, so do every section. Read AN515-55 wherever this list says AN515-57. A card the firmware doesn't answer for is hidden: note which ones are missing, and send the service log, which lists what the firmware answered.

It takes 45–60 minutes. Skip anything marked **Optional** if you're short on time. Send the results with the **[test report form](https://github.com/phucho0237/AcerToolkit/issues/new?template=test-report.yml)**.

## Before you start

1. Write down your NitroSense settings (power mode, fan mode, keyboard colours) so you can put them back.
2. **Close NitroSense completely**, including its tray icon. Both apps drive the same firmware and fight if both run.
3. Have `AcerToolkit-<version>-Setup.exe` ready, from [Releases](https://github.com/phucho0237/AcerToolkit/releases). Most checks assume Setup: the portable zip has no service.

> [!TIP]
> If anything goes wrong (fans stuck, lights off), stop the service. In an administrator terminal, run `net stop AcerToolkit`, or use `services.msc` → **Acer Toolkit** → Stop. That hands the fans back to the firmware. Exiting the app doesn't: the service keeps going.

## 1. Install and the service

| # | Do | Expected |
| --- | --- | --- |
| 1.1 | Run `Setup.exe` and accept its administrator prompt. Keep the suggested folder, leave **Start menu shortcut** ticked, tick **Desktop shortcut**, and leave **Run Acer Toolkit now** ticked. | It installs to `C:\Program Files\Acer Toolkit` with both shortcuts. The app opens **without a second prompt**; in Task Manager → Details, *Elevated* is **No** for `AcerToolkit.exe`. **✓ 1.1.0-beta.1** |
| 1.2 | In `services.msc`, find **Acer Toolkit**. | *Running*, *Automatic*, *Log On As* **Local System**, and *Path to executable* is `AcerToolkit.Service.exe` with nothing after it. |
| 1.3 | Settings → Troubleshooting → **Logs and settings** → **Service**, and open `log.txt`. | It has "Service: started", "Machine: … AN515-57" and "Engine: ready after … s". **✓ 1.1.0-beta.1** |
| 1.4 | Installed over 1.0.x or a 1.0.2 beta: are your keyboard presets, fan curve and actions still there? | They are. The service log says "the settings 1.0 kept in the user's folder were brought over", once. **✓ 1.1.0-beta.1** |
| 1.5 | Over 1.0.1 or a 1.0.2 beta with Start with Windows on: check Settings → Apps and Task Scheduler. | Acer Toolkit is listed once, Start with Windows is still on, and there are no "AcerToolkit" tasks any more. |
| 1.6 | Stop the service (`net stop AcerToolkit` as administrator) and look at the app. Then click **Start the service** on the red bar. | The bar says the service isn't running. The button asks for administrator rights once, and the app reconnects by itself within a few seconds. |

> [!IMPORTANT]
> If 1.1–1.3 fail, stop here and send both logs (see [What to send back](#what-to-send-back)).

## 2. Start-up

| # | Do | Expected |
| --- | --- | --- |
| 2.1 | Look at the title bar and the bottom of the window. | The badge reads **AN515-57**, with **no red bar**. |
| 2.2 | First install only (no earlier version): look at the keyboard. | The lighting **didn't change**. Your current lighting becomes Preset 1. |
| 2.3 | Open every page in the left rail. | Nothing crashes. The fans, keyboard and battery cards are shown. |
| 2.4 | Click the **AN515-57** badge. | **About your device** shows the right model, BIOS, CPU, GPU, RAM, drives, screen and battery. The serial shows as dots until you click the eye. |
| 2.5 | In that window: check the **Acer firmware** card, click a copy button, then **Check warranty**. | The card says **Found (AcerGamingFunction)**. Copy works, and Check warranty opens Acer's page. Send a screenshot; the serial stays hidden. |
| 2.6 | Settings → Troubleshooting → **Copy diagnostics**, and paste it into your report. | **This is the most useful thing you can send.** |

## 3. Boot, restart and sleep

Set a keyboard preset, a fan mode other than Auto, and a power mode other than Balanced first.

| # | Do | Expected |
| --- | --- | --- |
| 3.1 | Shut down, wait a few seconds and power on. **Don't sign in**: watch the keyboard up to the lock screen. | Red from power-on (that's the firmware), then your preset as Windows starts, before the lock screen. Your power and fan modes are set. **✓ 1.1.0-beta.1** |
| 3.2 | Restart, the same way. | The same. **✓ 1.1.0-beta.1** |
| 3.3 | Sleep, then wake. | Your preset comes back and stays. **✓ 1.1.0-beta.1** |
| 3.4 | Turn on Start with Windows (Settings), then restart and sign in. | The app opens in the tray **without a UAC prompt**. **✓ 1.1.0-beta.1** |

In the service log, each boot has "Keyboard: the service started; sending the keyboard settings and preset …", and each wake has "Keyboard: Windows woke up 6 s ago; …". If the keys change late, **send these lines** and say when the keys changed.

## 4. Sensors

| # | Do | Expected |
| --- | --- | --- |
| 4.1 | Compare the CPU and GPU temperatures and both fan speeds with NitroSense or HWiNFO. | Within a few °C and a few hundred RPM. |
| 4.2 | Unplug the adapter and leave the laptop idle for a minute. | The GPU shows as sleeping, and in Task Manager the NVIDIA GPU (GPU 1) is idle: Acer Toolkit doesn't keep it awake. |
| 4.3 | Settings → Sensors → **Precise CPU temperature (PawnIO)**. | Without PawnIO, the switch is off and greyed out, with **Download PawnIO** and **Check again**. |
| 4.4 | **Optional:** install PawnIO, click **Check again**, then turn the switch on. | The switch turns on, and the CPU temperature moves more smoothly. |

## 5. Power modes

| # | Do | Expected |
| --- | --- | --- |
| 5.1 | Dashboard: try each power mode. | A notice appears, and the mode sticks when you leave the page and come back. |
| 5.2 | Run a CPU benchmark (such as Cinebench) in **Quiet**, then in **Performance**. | On BIOS V1.22 the scores are about the same ([#2](https://github.com/phucho0237/AcerToolkit/issues/2)); on another BIOS a clear difference is worth reporting. **Write both scores in your report.** With PawnIO on, also send the "CPU power limits" lines from the service log. |
| 5.3 | Press the **Mode** key a few times. | It steps through the modes ticked in Settings, with a notice each time. |
| 5.4 | If Turbo is listed: try it on battery, then plugged in. | It works plugged in. On battery it may be refused, which is fine. |

## 6. Fans

| # | Do | Expected |
| --- | --- | --- |
| 6.1 | Fan mode **Max**, then **Auto**. | Both fans reach full speed (about 5000+ RPM) within a few seconds, then settle back. |
| 6.2 | **Custom**, with both boosts at 50%. | The fans are clearly faster than on Auto, and the sliders change the speed. |
| 6.3 | **Curve**, then run a game or a benchmark. | The fan speed follows the curve as the temperature rises, without hunting up and down. A dot shows the current point. |
| 6.4 | On a curve, double-click empty space, then right-click the new point. Then click a point, use the arrow keys and press **Delete**. | Points are added and removed (always 2 to 12). Left/Right move a point 1 °C and Up/Down 10%, never past its neighbours. |
| 6.5 | Exit from the tray, then run a game or benchmark **with the app closed**. Start the app again. | The fans follow the curve with the app closed, and the curve is the same when it comes back. **✓ 1.1.0-beta.1** |
| 6.6 | **CoolBoost** on, then off. | The fans are faster with it on. |
| 6.7 | On **Max**, stop the service (`net stop AcerToolkit` as administrator). Then start it again (`net start AcerToolkit`). | Stopped: the fans go back to Auto. Started: they go back to Max. |
| 6.8 | On **Max** or **Curve**, change the power mode, then plug the adapter in and out. | The fans keep their mode. If the firmware drops them to Auto, they're back within about 3–8 seconds. |
| 6.9 | Power mode **Quiet** with the fans on **Max**, then back to **Balanced**. | In Quiet the fans are on Auto, and the Fans page says Quiet keeps them there. In Balanced they're back on Max. |

## 7. Keyboard

| # | Do | Expected |
| --- | --- | --- |
| 7.1 | Static effect: give zones 1–4 four different colours. | The colours go **left to right**, with zone 4 on the numpad. |
| 7.2 | Try every effect, changing the speed and direction. | Each effect shows. Speed changes it, and direction flips Wave and Shifting. |
| 7.3 | Brightness 0, 25, 50, 75, 100. | Five different levels, with 0 off. |
| 7.4 | Click **Off**, then **Preset 2**. | The lights go off, then come back as Preset 2. |
| 7.5 | **Read from keyboard**. | The page shows what the keyboard is showing. |
| 7.6 | Turn on backlight auto-off, then don't type for 30 seconds. | The backlight turns off, and comes back when you type. |
| 7.7 | Turn on Windows key lock. | The Windows key does nothing until you turn it off. |

## 8. Battery

| # | Do | Expected |
| --- | --- | --- |
| 8.1 | Open the Battery page. | The charge, health, cycles and capacity match Windows or BatteryInfoView. |
| 8.2 | Turn on the charge limit, plugged in, with the battery above 80%. | It stops charging ("Plugged in, not charging"). Turning the limit off resumes charging. |
| 8.3 | Set USB charging to "Until 30%", then shut down with a phone plugged in. Try each USB port if you're unsure which one charges. | The phone charges while the laptop is off. |
| 8.4 | **Optional, takes hours:** battery calibration. | It runs a full charge, drain and charge. |

## 9. Display and graphics

| # | Do | Expected |
| --- | --- | --- |
| 9.1 | Switch between the listed refresh rates. | The screen's rate changes (check it in Windows display settings). |
| 9.2 | Turn LCD overdrive on, then off. | No error, and the setting is still there after reopening the app. |
| 9.3 | Click **Turn off screens**. | The screen goes black until you move the mouse. |
| 9.4 | **Optional, needs restarts:** set GPU mode to Discrete only and restart. Then set it back to Hybrid and restart. | After the first restart the NVIDIA GPU drives the display, and after the second it's back to Hybrid. |
| 9.5 | **Optional:** Dashboard → **GPU overclock** → **Read limits from the driver**. Turn it on, give Performance +100 MHz on the core, switch to Performance and run a game. | The GPU core clock is about 100 MHz higher (check with HWiNFO or GPU-Z). |
| 9.6 | With 9.5 still on: switch to Balanced, then back to Performance. Then sleep and wake, and run the game again. | The extra 100 MHz goes in Balanced and comes back in Performance, and is still there after waking. |
| 9.7 | Turn the overclock off. Then turn it on again, and stop the service. | Both times the offset goes back to 0. Idle and unplugged, GPU 1 still goes to sleep, as in 4.2. |
| 9.8 | Settings → Firmware: is there a **Boot logo** card? | It should be there. **Say whether it is**, even if you skip 9.9. |
| 9.9 | **Optional, needs restarts:** **Choose picture…** with a large PNG or photo, and restart. Then **Restore Acer logo**, and restart again. | Your picture shows at power-on, centred on black, then the Acer logo is back. If it doesn't show, try a small GIF. |

## 10. App behaviour

| # | Do | Expected |
| --- | --- | --- |
| 10.1 | Press the **NitroSense key**, next to the numpad. | The window shows or hides. |
| 10.2 | Close the window. | It hides to the tray. The tray menu changes the power mode, fans and presets. |
| 10.3 | Actions: turn on "On battery" and "Plugged in". Unplug the adapter, wait 10 seconds and plug it back in. Do it twice. | Unplugged: Quiet and 60 Hz. Plugged in: Balanced and the **highest** rate (144 Hz). Each change shows a notice. |
| 10.4 | Exit the app from the tray, then repeat 10.3. | The power mode still changes (the service runs the rules). The refresh rate needs the app, so it changes only while the app runs. |
| 10.5 | Add a rule "App starts → Performance" for `notepad`, then open Notepad. | The power mode switches. |
| 10.6 | Leave it running for a few hours, or overnight. | No crash. `AcerToolkit.exe` and `AcerToolkit.Service.exe` each stay under 1% CPU in Task Manager. |

## 11. Updates and uninstalling

| # | Do | Expected |
| --- | --- | --- |
| 11.1 | Settings → Updates → **Check now**. | It says this is the newest version, or shows the newer one with **What's new** and **Update**. |
| 11.2 | When a newer version is out: start the app with its window. Then exit, start it in the tray, wait 30 seconds and open the window. | The "Update Acer Toolkit" window asks over the main window. Started in the tray, it waits until you open the window. |
| 11.3 | Click **Update later** and restart the app. Then **Skip this version** and restart it again. | Later: it asks again at the next start. Skip: it stops asking, and Settings → Updates says you skipped that version. |
| 11.4 | Click **Update now**, and decline the administrator prompt. | The app stays open and says Setup didn't install the update. |
| 11.5 | Click **Update now** again, and accept the prompt. | **One** administrator prompt (Setup's). The new version starts by itself, not elevated, with your settings kept. |
| 11.6 | Install a newer `Setup.exe` by hand while the app runs. Untick **Desktop shortcut** this time. | It doesn't ask for a folder. The app closes (**Run Acer Toolkit now** brings it back), the desktop shortcut goes, and Settings → Apps lists Acer Toolkit once. |
| 11.7 | **Optional:** uninstall, then install into another folder, such as `D:\Acer Toolkit`. Make the folder yourself first, to check that case too. Then **Check now**, and install the same or a newer `Setup.exe` over it by hand. Last, uninstall and try a folder inside one you made yourself, such as `D:\Games\Acer Toolkit`. | It runs from there, and updates offer the installer (not a zip). Installing over it isn't refused, though the folder isn't empty, and doesn't ask for a folder. In the folder's Properties → Security, only SYSTEM and Administrators can modify it. `D:\Games\Acer Toolkit` is refused, with a message about `D:\Games`. |
| 11.8 | With Start with Windows on and the fans on **Max**, uninstall from Settings → Apps. Answer **No** about the settings and log. | The app closes and the fans go back to Auto. The install folder and the service are gone, nothing starts at the next sign-in, and `C:\ProgramData\AcerToolkit` is still there. |
| 11.9 | **Optional:** with 1.1.0's `Setup.exe`, install into a folder inside one you made yourself, such as `D:\Games\Acer Toolkit`. Then **Update now** from the app. | Setup refuses the folder. The app stays open and says why (a message about `D:\Games`), and that you can uninstall and install the new version into another folder. |

## What to send back

- The diagnostics (2.6).
- Pass or fail for each section, with a sentence about anything odd and its check number (for example "7.1: zones 2 and 3 are swapped").
- **Both logs**, especially after a failure: Settings → Troubleshooting → **Logs and settings**.
  - **Service** (`C:\ProgramData\AcerToolkit\log.txt`): fans, lighting, power mode and actions, from boot.
  - **App** (`%LocalAppData%\AcerToolkit\log.txt`).
- Screenshots of anything that looks wrong.
