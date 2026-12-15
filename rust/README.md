# The Rust service

Phase 1 of moving Acer Toolkit to Rust: `AcerToolkit.Service.exe` is rewritten in Rust. The WPF app stays as it is and
must not notice. The C# service stays in the repo until a tester confirms the Rust one on a real laptop.

## Building

Rust 1.100 or later (OpenSense's crates need it). From this folder:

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

| Crate | What it is | Step |
| --- | --- | --- |
| `acertoolkit-contract` | The pipe contract: every type, method and event of `IToolkitService`, the JSON-RPC around them, the pipe, and the settings file's format and load rules. No hardware. | 1 (done) |
| `acertoolkit-engine` | `ToolkitEngine`: settings store, log, control loop, fans, keyboard, power modes, battery, boot logo, GPU clocks, automation, sensors. Hardware through opensense-core. | 2 |
| `acertoolkit-service` | `AcerToolkit.Service.exe`: the Windows service around the engine and the pipe. | 3 |

### From OpenSense, and what we write

OpenSense is a Cargo git dependency pinned to commit `fad760e` (OpenSense 0.9.0), not a copy. Files we adapted from it
say so in their header, under GPL-3.0-or-later.

Used as they are:

- **opensense-contract**: the message framing (`ipc::rpc::read_message` and `write_message`) and the wire types for
  times, GUIDs and base64.
- **opensense-core** (step 2): the WMI transport and Acer protocol, keyboard and battery protocols, capabilities,
  firmware events, the fan control service (our C# `FanController` is a port of it), the boot logo store on the EFI
  partition, NVML and the direct sensors.

Written by us:

- **The contract layer** (step 1). OpenSense's own server and dispatcher serve `OpenSenseService` and its types, so they
  can't be used for ours. Our types are written the way System.Text.Json writes them: PascalCase, in declaration order,
  enums by name, nulls written, the C# escaping, and the settings file indented with CRLF.
- **The engine** (step 2). It is built on opensense-core but keeps our behaviour where it differs (see below). Where
  opensense-core uses opensense-contract's types, the engine converts them to ours.
- **The service** (step 3): service control, the log in our format and folder, and the fail-closed folder check.

### Our behaviour, kept

| Behaviour | Where the C# does it | In Rust |
| --- | --- | --- |
| The fans are handed back first, on stop and on shutdown | `ToolkitEngine.Dispose`, `ServiceHost.OnShutdown` | The service accepts STOP, SHUTDOWN and PRESHUTDOWN, and stops once, whichever comes first. The C# takes SHUTDOWN only. |
| The keyboard is sent 6 s after resume | `KeyboardResumeDelay` | The same. |
| The keyboard is sent 3 s after boot | Not in the C#: it sends the keyboard as soon as the firmware answers | **New behaviour, as asked; to confirm.** |
| The power mode and fans are reapplied 4 s and 12 s after resume, and 3 s and 8 s after the charger is plugged in | `ReapplyAfter` | The same. |
| WMI reconnects after 3 failures, 30 s apart, and never once shutdown has started | `ShouldReconnect` | The same. |
| Messages over 48 MB (47,715,244 bytes) close the connection | `MessageSizeLimitStream` | Done in step 1 (`limit.rs`). |
| Background failures are logged ("Engine: {what} failed") | `Forget` | The same. |
| The firmware's refusal of a fan behaviour is logged, rate-limited | `FanController` | The same. |
| `settings.json` in `C:\ProgramData\AcerToolkit`: SettingsVersion 3, the `LoadFixes` rules, written only by the service | `SettingsStore`, `MachineSettingsRules` | Format and rules done in step 1. The store comes in step 2. |
| The log in the same folder and format (`yyyy-MM-dd HH:mm:ss.fff  message`, `log.txt`, rolling to `.old` above 2 MB) | `Log` | Step 2. |
| The fail-closed check on the ProgramData folder | `SettingsStore` | Step 2. |

### The gaps

| Gap | In OpenSense | Plan | Rough size |
| --- | --- | --- | --- |
| Boot logo | `hardware::boot` (the EFI store) is public | Use it. Port our picture checks (`BootLogoImage`) so the `BootLogoResult` values stay ours. | 300 lines |
| GPU clocks | `control::gpu_clocks` and `monitoring::nvml` are public | Use NVML from OpenSense. Port our offsets per power mode and the reset at stop (`GpuClocks`). | 250 lines |
| Automation | Not there | Port the rules and triggers from `ToolkitEngine`, and `RunRule`. | 400 lines |
| PawnIO | `monitoring::pawnio` is private; `monitoring::direct` (public) uses it | Use `DirectSensors` if it honours our `UsePawnIO` setting and `CpuTemperatureSource`; otherwise port `PawnIOModule`. | 0–250 lines |
| Process watcher | Not there | Port `ProcessWatcher` for the automation triggers, and the GPU process list. | 150 lines |

### Rough sizes

| Part | Lines (code and tests) |
| --- | --- |
| Contract layer and fixture tests (step 1, done) | 3,500 |
| Engine without the gaps: store, log, loop, fans, keyboard, power, battery, events, reconnect | 2,500 |
| The gaps | 1,100–1,350 |
| Service: control, shutdown, start-up | 400 |
| Setup switch and CI | 50 |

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

- `wire/`: every method (each with a full answer, and where it can be null, with null), the 5 events, and the errors
  for an unknown method and for bad, missing and extra arguments.
- `settings/`: the file the service writes (defaults and full), and what `LoadFixes` makes of old, odd, null, long and
  empty files.
- `pipe/security.sddl`: the pipe's owner and access rules.

The Rust tests (`tests/contract.rs`, `settings.rs` and `pipe.rs`) check the following:

- Each request goes in as the app sent it, and the answer comes out the same as the C# service's: the same members in
  the same order, and the same numbers (`48`, not `48.0`).
- The arguments reach the Rust types whole.
- Settings files are written byte for byte.
- A real pipe server answers a client and refuses a second server with the same name.

### Deliberate differences from the C# service

- Error messages for bad arguments start as StreamJsonRpc's do, but leave out its `data` member (a .NET stack trace).
  The app shows only that a call failed.
- A settings file with `"Automation": null` and a SettingsVersion below 2 makes the C# service fail to start
  (NullReferenceException in `Migrate`). The Rust service loads it with no rules, as the C# does for a version 3
  file.
- A null in `PowerPlanForMode` is dropped. System.Text.Json can't read it, so the C# service refuses the file.
- A member written twice in `settings.json` makes the Rust service refuse the file; System.Text.Json keeps the last.
  Only the service writes this file, and it never writes a member twice.
