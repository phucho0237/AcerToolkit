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

### Order

1. **Contract** (done): types, JSON-RPC, framing, pipe, settings rules, 98 fixtures.
2. **Foundations:** log, settings store and folder check, then the WMI transport with a fake for tests.
3. **Firmware:** the protocols, `AcerDevice`, capabilities, firmware events.
4. **Fans and keyboard:** the fan controller and curve follower, then the keyboard controller (spec:
   `FanControllerTests`, `CurveFollowerTests`).
5. **Sensors:** PDH, GPU power state, NVML and GPU clocks, PawnIO.
6. **The rest of the hardware:** boot logo (spec: `BootLogoRulesTests`), power plans and source, process watcher,
   machine info.
7. **Engine:** `ToolkitEngine` with automation (spec: `ReconnectTests`, shutdown, keyboard timing, every method with
   fake firmware).
8. **Service:** the exe, the RAM log line in both services, and Setup's build switch.
9. **Tester:** both services on the AN515-57, following `TESTING.md`, with RAM compared.

Each step is a few small commits, each with fmt, clippy `-D warnings`, all tests and the .NET build at 0 warnings.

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

## Step 1: how the contract is proved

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
- `settings/` (20): the file the service writes (defaults, full and populated), and what `LoadFixes` makes of old,
  odd, null, long, empty and duplicate-member files.
- `pipe/` (1): the pipe's owner and access rules.

The Rust tests (`tests/contract.rs`, `settings.rs` and `pipe.rs`) check the following:

- Each request goes in as the app sent it, and the answer comes out the same as the C# service's: the same members in
  the same order, and the same numbers (`48`, not `48.0`).
- The arguments reach the Rust types whole.
- No member of a `.populated` fixture is null.
- Settings files are written byte for byte.
- A real pipe server answers a client and refuses a second server with the same name.

### Deliberate differences from the C# service

- Error messages for bad arguments start as StreamJsonRpc's do, but leave out its `data` member (a .NET stack trace).
  The app shows only that a call failed.
- A null in `PowerPlanForMode` is dropped. System.Text.Json can't read it, so the C# service refuses the file.
