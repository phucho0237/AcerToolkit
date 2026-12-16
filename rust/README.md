# The Rust service

Phase 1 of moving Acer Toolkit to Rust: `AcerToolkit.Service.exe` is rewritten in Rust. The WPF app stays as it is and
must not notice. The C# service stays in the repo until a tester confirms the Rust one on a real laptop.

The Rust is a port of our C# (`src/AcerToolkit.Lib`), which is the reference behaviour. It doesn't depend on
OpenSense's crates. OpenSense's Rust may be read as a reference. A file that takes code from it says so in its header,
and so does a file ported from a C# file that carries OpenSense's header (GPL-3.0-or-later).

## Building

Rust 1.100 or later. From this folder:

```sh
cargo clippy --all-targets -- -D warnings
```

```sh
cargo test
```

The service and the probe, for Setup and testers:

```sh
cargo build --release --locked
```

They are `target\release\acertoolkit-service.exe` (Setup installs it as `AcerToolkit.Service.exe`) and
`target\release\acertoolkit-probe.exe`. CI uploads both as the `rust-service` artifact. The version the snapshot and
the log show comes from the `ACERTOOLKIT_VERSION` environment variable when it is set at build time, and is the
workspace's version otherwise.

The linker needs the x64 static C runtime (`libcmt.lib`, from MSVC's "C++ x64/x86 build tools"). On a PC where the
newest Visual Studio has only the OneCore libraries, run cargo from that Visual Studio version's **x64 Native Tools
Command Prompt**, or from one that has them.

## The plan

### Crates

| Crate | What it is |
| --- | --- |
| `acertoolkit-contract` | Done. What crosses the pipe and sits in `settings.json`: every type, method and event of `IToolkitService`, the JSON-RPC, the framing, the pipe, the settings rules. No hardware. |
| `acertoolkit-engine` | `ToolkitEngine` and everything under it: the firmware, fans, keyboard, sensors, boot logo, automation, settings store, log. |
| `acertoolkit-service` | `AcerToolkit.Service.exe`: the Windows service around the engine and the pipe. |

### Dependencies

| Crate | Why |
| --- | --- |
| `windows` (windows-rs) | Every Windows API: WMI through COM, the pipe, the Service Control Manager, file security, power plans, PDH, the EFI partition, loading `nvml.dll` and PawnIO. Microsoft's own bindings, so no hand-written declarations. |
| `serde`, `serde_json` | The contract's JSON. `preserve_order` keeps members in C#'s order, which the fixtures check. |
| `log` | A logging facade. The engine writes our log format through it, and the contract can log without knowing where to. |

Nothing else is planned. The service glue (start, stop, power events) is written on windows-rs instead of using the
`windows-service` crate: we need PRESHUTDOWN and power events handled our way, and that is about 300 lines.

### Modules, one to one with the C# files

Sizes are Rust lines with their tests. They are rough, and higher than the C# where C# had a library and Rust calls
Windows itself: `System.Management` for WMI, `ServiceBase`, file ACLs.

| Rust module | C# file | C# lines | Rust lines |
| --- | --- | --- | --- |
| `engine::log` | `Log.cs` | 44 | 120 |
| `engine::settings_store` | `Settings/SettingsStore.cs` (the store, `SettingsPaths`, the folder check) | 230 | 450 |
| `engine::hardware::wmi` | `Hardware/WmiTransport.cs`, and `FakeTransport.cs` for tests | 360 | 850 |
| `engine::hardware::acer_protocol` | `Hardware/AcerProtocol.cs`, `FanChannel.cs` | 130 | 200 |
| `engine::hardware::keyboard_protocol` | `Hardware/KeyboardProtocol.cs` | 161 | 230 |
| `engine::hardware::battery_protocol` | `Hardware/BatteryProtocol.cs` | 61 | 100 |
| `engine::hardware::acer_device` | `Hardware/AcerDevice.cs` | 238 | 330 |
| `engine::hardware::capabilities` | `Hardware/Capabilities.cs`, `AcerSmbios.cs` | 282 | 420 |
| `engine::hardware::firmware_events` | `Hardware/FirmwareEvents.cs` (a WMI event subscription) | 162 | 350 |
| `engine::fan_controller` | `Features/FanController.cs` (with `CurveFollower`) | 358 | 650 |
| `engine::keyboard_controller` | `Features/KeyboardController.cs` | 96 | 180 |
| `engine::sensors` | `Monitoring/SensorService.cs`, `PdhQuery.cs`, `GpuPowerState.cs` | 402 | 650 |
| `engine::nvml` | `Monitoring/Nvml.cs`, `GpuClocks.cs` | 396 | 600 |
| `engine::pawnio` | `Monitoring/PawnIOModule.cs` | 209 | 330 |
| `engine::boot_logo` | `Hardware/Boot/BootLogoImage.cs`, `BootLogoStore.cs`, `InternalScreen.cs` | 489 | 800 |
| `engine::process_watcher` | `Automation/ProcessWatcher.cs` | 59 | 200 |
| `engine::power` | `Power/PowerPlans.cs`, `PowerSource.cs` | 162 | 250 |
| `engine::machine_info` | `Platform/MachineInfo.cs` (`Read`) | 40 | 120 |
| `engine::engine` | `ToolkitEngine.cs` (with automation) | 1,200 | 1,900 |
| `service` | `AcerToolkit.Service/ServiceHost.cs`, `Program.cs` | 130 | 450 |
| | **Still to write** | **5,000** | **about 9,200** |

The app's own files (`Display`, `DeviceInfo`, `BatteryInfo`, `Updater`, `Autostart`, `ServiceManager`) aren't ported:
the service doesn't use them.

### The C# tests are the spec

Each module's tests start as a port of the C# xUnit tests for it, then grow:

| C# tests | Rust module |
| --- | --- |
| `MachineSettingsRulesTests` (6, and 1 on main after the merge) | `acertoolkit-contract::settings` (done: through the settings fixtures, and ported as they are) |
| `MessageSizeLimitStreamTests` (6) | `acertoolkit-contract::limit` (done) |
| `FanControllerTests` (11) | `engine::fan_controller` |
| `CurveFollowerTests` (6) | `engine::fan_controller` |
| `BootLogoRulesTests` (10) | `engine::boot_logo` |
| `ReconnectTests` (5) | `engine::engine` |
| New: shutdown | `engine::engine` and `service`: STOP, SHUTDOWN and PRESHUTDOWN in any order and at once hand the fans back once, before the GPU clocks and the settings |
| New: keyboard timing | `engine::engine`: sent as soon as the firmware answers at start; 6 s after resume |
| New: engine with fake firmware | `engine::engine`: every `IToolkitService` method against the fake transport, checked against the C# engine's behaviour |

`AppVersionTests` and `SetupRefusalTests` test the app and Setup, so they stay in C#.

### Behaviour, as the C# service has it

- **Keyboard:** sent as soon as the firmware answers at start, with no delay; sent again 6 s after resume.
- **Power mode and fans:** sent again 4 s and 12 s after resume, and 3 s and 8 s after a plug-in.
- **Stopping:** STOP, SHUTDOWN and PRESHUTDOWN are all accepted, and the stop runs once, whichever comes first. The
  fans go back to Auto first, then the GPU clocks are reset, then the settings are written. The C# service takes STOP
  and SHUTDOWN.
- **WMI reconnect:** after 3 failures in a row, at most every 30 s, and never once stopping has started.
- **Messages:** over 48 MB close the connection (done).
- **Background failures:** logged as "Engine: {what} failed".
- **Fan refusals:** logged once, then at most once a minute with a count.
- **Settings:** in `C:\ProgramData\AcerToolkit\settings.json` (SettingsVersion 3, the LoadFixes rules, a member written
  twice keeps its last value). Damaged files are kept as `.broken`. The folder is made safe before anything else, and
  the service doesn't run if it can't be.
- **Log:** `log.txt` in the same folder, `yyyy-MM-dd HH:mm:ss.fff  message`, rolling to `.old` above 2 MB.
- **The Mode key** (`FirmwareEvents`): the firmware's `APGeEvent` `07 04` or `07 05` cycles the power mode through
  `ModeKeyCycle` (the modes this laptop has; all of them if none is left) when `ModeKeyCyclesPowerMode` is on. When WMI
  ends the subscription, it is made again 5 s later. Every event is logged as `Firmware event: {kind} {hex}`.
- **Automation:** rules run at start (Startup, then Plugged in or On battery once the power source is known), on waking,
  when the adapter comes or goes, and when a listed app starts or ends (`Win32_ProcessStartTrace` and `StopTrace`,
  watched only while an enabled rule needs them). A rule's actions run in this order: power mode, fan mode, CoolBoost,
  keyboard preset, LCD overdrive, charge limit, refresh rate, power plan. The refresh rate isn't set by the service: it
  sends `SessionActionRequested` to the app, which owns the screen. "Run now" checks the rule first, as settings are.
- **GPU clock offsets for each power mode:** every tick while the GPU is awake, the offsets for the power mode in force
  go to the driver, clamped to its limits. Offsets the driver refused aren't sent again until the wanted ones or the
  settings change. With the overclock off, nothing is touched unless Acer Toolkit set offsets before, which go back to
  0. They go back to 0 when the service stops, and are sent again after waking.
- **Power source:** `GetSystemPowerStatus` every tick (Windows' event can come before the plug state changes, issue
  #1), and on `PBT_APMPOWERSTATUSCHANGE`. A change runs the Plugged in or On battery rules.
- **SyncWindowsPowerMode:** when on, each power mode the service sets moves Windows' power mode slider (Quiet: best
  power efficiency; Balanced: balanced; Performance and Turbo: best performance). `PowerPlanForMode` then turns on the
  power plan chosen for the mode, if any.
- **The settings folder check:** before the log or the settings are touched, `C:\ProgramData\AcerToolkit` is checked:
  a file, a link, or a folder not owned by SYSTEM or Administrators is moved aside; the folder gets its own permissions
  (SYSTEM and Administrators full control, Users read); links and files others own inside it are deleted. If it still
  can't be trusted, the service exits with 1 and the Service Control Manager starts it again.

### Order

The steps are lettered as in PR #3.

- a. **Contract** (done): types, JSON-RPC, framing, pipe, settings rules, the fixtures.
- b. **Foundations:** log, settings store and folder check, then the WMI transport with a fake for tests.
- c. **Firmware:** the protocols, `AcerDevice`, capabilities, firmware events; then `acertoolkit-probe.exe`.
- d. **Fans and keyboard:** the fan controller and curve follower, then the keyboard controller (spec:
  `FanControllerTests`, `CurveFollowerTests`).
- e. **Sensors:** PDH, GPU power state, NVML and GPU clocks, PawnIO.
- f. **The rest of the hardware:** boot logo (spec: `BootLogoRulesTests`), power plans and source, process watcher,
  machine info.
- g. **Engine:** `ToolkitEngine` with automation (spec: `ReconnectTests`, shutdown, keyboard timing, every method with
  fake firmware).
- h. **Service:** the exe, the RAM log line in both services, and Setup's build switch.
- i. **Tester:** the probe, then both services on the AN515-57, following `TESTING.md`, with RAM compared.

Each step is a few small commits, each with fmt, clippy `-D warnings`, all tests and the .NET build at 0 warnings.
Steps b to h are done one after the other without waiting for the tester, who tests once at the end (step i).

### Setup

`installer/AcerToolkit.iss` gets a build switch for the service it installs:

```sh
ISCC.exe /DService=rust ...
```

The default stays the C# service until the tester confirms the Rust one. The service name, its folders, the pipe and
the files stay the same, so either service can replace the other.

### Comparing RAM

- Both services log one line 5 minutes after start: `Memory: commit N MB, working set M MB`. The C# service reads its
  `Process`; the Rust one calls `GetProcessMemoryInfo` (`PrivateUsage` is the commit size).
- The tester also reads **Commit size** in Task Manager (**Details** tab; add the column) at 5 minutes and after an hour
  of normal use. They do this with each service on the same laptop, with the same settings.
- Each service is installed from its own Setup build. The two logs are compared.

## Progress

Kept current after every step, so the work can be picked up again from here.

- [x] a. Contract. The settings fixtures include the old file without a rule list (`read-v1-no-rules`) and one with a
  null rule (`read-v1-null-rule`), recorded from the C# code.
- [x] b. Foundations: `acertoolkit-engine` with `log`, `paths`, `settings_store` (the store and the folder check),
  `com` (COM and WMI values as C# reads them) and `hardware::wmi` (the transport), with `hardware::fake` for tests.
  The folder check can't be run fully unelevated: the tests check what they can (trust, moving a folder aside).
- [x] c. Firmware, and the probe: `hardware::{acer_protocol, keyboard_protocol, battery_protocol, acer_device,
  capabilities, smbios, firmware_events}`, a fake AN515-57 with state (`hardware::an515`) and the read-only
  `acertoolkit-probe.exe` (built with `cargo build --release --bin acertoolkit-probe`; its manifest asks for
  administrator rights). The probe's "Capabilities:" text is checked byte for byte against fixtures recorded from the
  C# probe (`capabilities/`).
- [x] d. Fans and keyboard: `fan_controller` (with `CurveFollower`; `FanControllerTests` and `CurveFollowerTests`
  ported whole, plus C#'s rounding of halves to even) and `keyboard_controller` (send order, read-back, comparing),
  tested against the fake AN515-57.
- [x] e. Sensors: `sensors` (`SensorService`, with `pdh` and `gpu_power_state`), `nvml` (with the GPU clocks),
  `pawnio` (with the Intel package sensor; the IntelMSR module is embedded from the C# project's copy) and `native`
  (DLLs loaded at run time). Tested with the fake AN515-57 and fake CPU registers; PDH, the GPU's power state and the
  process list are read for real.
- [x] f. The rest of the hardware: `boot_logo` (`image` with `BootLogoRulesTests` ported whole, `store` for
  `\EFI\OEM` on the EFI system partition, `screen` for the internal panel's resolution), `power` (plans, the power
  mode slider, the power source), `process_watcher` and `machine_info`.
- [x] g. Engine: `engine` (C#'s `ToolkitEngine`, with the automation) implements the contract's `ToolkitService`.
  Windows is reached through a `Platform` trait (`engine::Windows`), so `tests/engine.rs` runs the whole engine on
  the fake AN515-57: first start, later start (keyboard sent at once), no firmware, access denied, power mode with the
  slider and plans, the Mode key, the firmware switching the mode back, the rules (start-up, adapter, processes,
  refresh rate, action order), waking (mode at once, keyboard later), reconnecting, the boot logo, every firmware
  call, settings and the stop (fans back to Auto once, before anything else). `ReconnectTests` are ported whole.
- [x] h. Service, RAM line, Setup switch: `acertoolkit-service` (C#'s `ServiceHost`: the folder check, the log in
  ProgramData, the pipe served at once, the engine started off the Service Control Manager's thread, power events,
  the stop). Both services log `Memory: commit N MB, working set M MB` 5 minutes after they start. Setup takes
  `/DService=rust` (and `/DRustDir=`); the C# service stays the default. The release exe is about 1.6 MB, against
  about 60 MB for the C# one.
- [ ] i. Tester

**Next:** step i, the tester.

**Open questions:** none yet.

## Step a: how the contract is proved

The fixtures in `crates/acertoolkit-contract/tests/fixtures` are recorded from the C# service's own code: its
`ToolkitPipe.CreateRpc`, `MessageSizeLimitStream` and `AddLocalRpcTarget`, called through the app's own proxy
(`Attach<IToolkitService>`). A fake `IToolkitService` sits behind them, with every value filled in. What goes on the
wire is decided by StreamJsonRpc, System.Text.Json and the interface, not by the engine, so a fake engine records the
same bytes the real one would. The C# test `WireFixtureTests` writes them:

```sh
ACERTOOLKIT_RECORD_FIXTURES=1 dotnet test AcerToolkit.sln -c Release --filter WireFixtureTests
```

Without the variable, the same test checks that the fixtures are still what the C# service sends, so a change to
`IToolkitService` that isn't recorded fails the C# tests.

The fixtures cover:

- `wire/` (77): every method (with a full answer, and where it can be null, with null), the 5 events, the errors for an
  unknown method and for bad, missing and extra arguments, and `.populated` versions of the snapshot, settings,
  telemetry and a rule, with every member that can be null set.
- `settings/` (24): the file the service writes (defaults, full and populated), and what `LoadFixes` makes of old,
  odd, null, long, empty and duplicate-member files, and a version 1 file without a rule list.
- `pipe/` (1): the pipe's owner and access rules.
- `capabilities/` (4): the C# probe's "Capabilities:" text and result against the C# tests' fake firmware, taking
  every call and refusing most. The SMBIOS line is this PC's, so it is left out; the engine's `tests/firmware.rs`
  compares the Rust probe with them.

The Rust tests (`tests/contract.rs`, `settings.rs` and `pipe.rs`) check the following:

- Each request goes in as the app sent it, and the answer comes out the same as the C# service's: the same members in
  the same order, and the same numbers (`48`, not `48.0`).
- The arguments reach the Rust types whole.
- No member of a `.populated` fixture is null.
- Settings files are written byte for byte.
- A real pipe server answers a client and refuses a second server with the same name.

## Differences from the C# service

Every place where the Rust service does something the C# one doesn't, step by step. None changes what the app sees
unless it says so.

### a. Contract

- Error messages for bad arguments start as StreamJsonRpc's do, but leave out its `data` member (a .NET stack trace).
  The app shows only that a call failed.
- A null in `PowerPlanForMode` is dropped. System.Text.Json can't read it, so the C# service refuses the file.

### b. Foundations

- **Log lines for errors** are `{message}: {type}: {text}` as in C#, with C#'s type names (`AcerWmiException`,
  `IOException`, `JsonException`...), but the text is Windows' or serde's (`Access is denied. (os error 5)`, `expected
  value at line 1 column 3`), not .NET's.
- **WMI errors** are named as .NET's `ManagementStatus` names them for the common ones (`InvalidMethod`,
  `ProviderFailure`...); a rare one is written as its number, as .NET writes a status it has no name for.
- **Until the log is started**, lines are kept in memory: tests never write to a real log. The service starts it first
  thing. The probe doesn't log: it writes its own text file.

### c. Firmware

- **Firmware events** are waited for on a thread of their own, with WMI's semi-synchronous calls (C# uses
  `ManagementEventWatcher`'s callbacks). The same events arrive; stopping takes up to a quarter of a second.
- **`acertoolkit-probe.exe`** is new: C# has no read-only probe. It prints the same "Capabilities:" text as the C#
  log, then the power mode, the fans and the sensors, and saves it as `acertoolkit-probe.txt` next to itself.

### d. Fans and keyboard

- No difference in behaviour. The fan and keyboard controllers take the device with each call instead of holding it,
  and have no lock of their own: the engine's control loop owns them and runs one thing at a time.

### e. Sensors

- **GPU process names** come from Windows' process list (Toolhelp), which has the same image names .NET's
  `Process.ProcessName` reads; a process gone by then shows as `PID n`, as in C#.
- The sensor service is split in two: the part the control loop owns (PawnIO, the counters) and a handle other threads
  use (the history, the GPU's processes and clocks), behind locks as C#'s one lock. Nothing changes for the app.

### f. The rest of the hardware

- **Process starts and ends** are waited for on two threads with WMI's semi-synchronous calls, as the firmware events
  are. As in C#, a refused subscription is logged as `Process watcher could not start: ...` and not tried again.
- The power mode slider's calls (`PowerGetEffectiveOverlayScheme`, `PowerSetActiveOverlayScheme`) aren't in Windows'
  headers, so they are looked up in `powrprof.dll` by name, as C#'s `LibraryImport` does.

### g. Engine

- **Threads.** Work C# starts with `Task.Run` (the start-up and adapter rules, the delayed power mode check, the Mode
  key, the steps after waking) runs on a thread of its own. In C# the adapter rules start on the control loop and their
  first firmware call runs there at once; here every rule action goes through the loop's queue. The order is the same.
- **After the stop**, calls answer at once: reads give nothing, changes give false, and the settings calls give the
  error "The engine has stopped". In C# they would wait for ever.
- **A start that fails before the sensors exist** (the probe throws) doesn't tick. C# logs `Control loop: a tick
  failed` every second then (a NullReferenceException).
- **The start's error text**, when sending the settings at start fails: the firmware error's message. C# shows it
  wrapped: `One or more errors occurred. (...)`.
- **A panic** in work on the control loop is logged and the loop goes on.
- **The sensors** are closed by the control loop as it ends, rather than by the stop after it.
- **Settings compared on a change** (fans, rules, GPU overclock) by value, where C# compares their JSON. Same result.

### h. Service

- **PRESHUTDOWN** is accepted too, as planned. At power-off Windows sends it before SHUTDOWN, so the stop starts
  earlier and has more time. The log says `Service: stopping (preshutdown)` then.
- **The additional time** asked for at the stop is the stop-pending wait hint (15 s), as `RequestAdditionalTime`
  sets it.
- **The pipe** stops being served before the engine stops (C# cancels it at the same point and waits for it after).
- **The exe** has no icon and no version resource (Windows' file properties show none). The version in the
  "Service: started" line is the workspace's (or `ACERTOOLKIT_VERSION`), written as C# writes an assembly version
  (`1.2.0.0`).
