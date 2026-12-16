//! The engine against a fake AN515-57: every `IToolkitService` method, start-up, the keyboard's timing, the rules,
//! waking, reconnecting and the stop, checked against what the C# engine does.

use std::fs;
use std::path::PathBuf;
use std::sync::{Arc, Mutex, MutexGuard};
use std::thread;
use std::time::{Duration, Instant};

use acertoolkit_contract::boot::{BootLogoFormat, BootLogoResult, PixelSize};
use acertoolkit_contract::hardware::{DeviceCapabilities, GpuMode, OperatingMode};
use acertoolkit_contract::machine::MachineInfo;
use acertoolkit_contract::service::{EngineState, NotificationKind, Subscription, ToolkitEvent, ToolkitService};
use acertoolkit_contract::settings::{AutomationRule, AutomationTrigger, FanMode, MachineSettings};
use acertoolkit_contract::wire::Guid;
use acertoolkit_engine::boot_logo::store::{BootLogoFolder, BootLogoStore};
use acertoolkit_engine::engine::{Engine, Platform, Timing};
use acertoolkit_engine::hardware::acer_device::AcerDevice;
use acertoolkit_engine::hardware::acer_protocol::FanBehavior;
use acertoolkit_engine::hardware::an515::An515;
use acertoolkit_engine::hardware::capabilities;
use acertoolkit_engine::hardware::fake::FakeTransport;
use acertoolkit_engine::hardware::firmware_events::{FakeFirmwareEvents, FirmwareEvents};
use acertoolkit_engine::hardware::smbios::AcerSmbios;
use acertoolkit_engine::hardware::wmi::{Transport, WmiResult};
use acertoolkit_engine::log;
use acertoolkit_engine::power::WindowsPowerMode;
use acertoolkit_engine::process_watcher::{FakeProcessEvents, ProcessEvents};
use acertoolkit_engine::sensors::SensorService;
use acertoolkit_engine::settings_store::SettingsStore;

/// The engine tests share the log and use real time: one at a time.
static SERIAL: Mutex<()> = Mutex::new(());

const TIMING: Timing = Timing {
    interval: Duration::from_millis(50),
    firmware_wait: Duration::ZERO,
    keyboard_resume: Duration::from_millis(400),
    resume_reapply: [Duration::from_millis(100), Duration::from_millis(150)],
    plug_reapply: [Duration::from_millis(100), Duration::from_millis(150)],
    mode_check: Duration::from_millis(100),
    save_delay: Duration::from_millis(30),
};

#[derive(Clone)]
struct Fakes {
    transport: FakeTransport,
    firmware: An515,
    events: FakeFirmwareEvents,
    processes: FakeProcessEvents,
    on_ac: Arc<Mutex<Option<bool>>>,
    /// The power plans and power mode slider changes, in order.
    windows: Arc<Mutex<Vec<String>>>,
    boot: PathBuf,
}

impl Platform for Fakes {
    fn transport(&self) -> Box<dyn Transport> {
        Box::new(self.transport.clone())
    }

    fn settle_lighting(&self) -> bool {
        false
    }

    fn probe(&self, device: &mut AcerDevice) -> WmiResult<DeviceCapabilities> {
        capabilities::probe_with(device, AcerSmbios::default, false)
    }

    fn machine(&self) -> MachineInfo {
        MachineInfo {
            manufacturer: "Acer".into(),
            model: "Nitro AN515-57".into(),
            ..MachineInfo::default()
        }
    }

    fn sensors(&self, caps: &DeviceCapabilities) -> SensorService {
        SensorService::new(caps.clone())
    }

    fn firmware_events(&self) -> Box<dyn FirmwareEvents> {
        Box::new(self.events.clone())
    }

    fn process_events(&self) -> Box<dyn ProcessEvents> {
        Box::new(self.processes.clone())
    }

    fn on_ac(&self) -> Option<bool> {
        *self.on_ac.lock().unwrap()
    }

    fn set_windows_power_mode(&self, mode: WindowsPowerMode) {
        self.windows.lock().unwrap().push(format!("{mode:?}"));
    }

    fn activate_plan(&self, plan: Guid) {
        self.windows.lock().unwrap().push(format!("plan {:x}", plan.0));
    }

    fn boot_logo_store(&self) -> Option<Box<dyn BootLogoStore>> {
        Some(Box::new(BootLogoFolder::new(&self.boot, || None)))
    }

    fn screen(&self) -> Option<PixelSize> {
        Some(PixelSize {
            width: 1920,
            height: 1080,
        })
    }

    fn uptime(&self) -> Duration {
        Duration::from_secs(3600)
    }

    fn pawnio_installed(&self) -> bool {
        false
    }

    fn timing(&self) -> Timing {
        TIMING
    }
}

struct Rig {
    engine: Engine,
    fakes: Fakes,
    seen: Arc<Mutex<Vec<ToolkitEvent>>>,
    _subscription: Subscription,
    dir: PathBuf,
    mark: usize,
    _serial: MutexGuard<'static, ()>,
}

impl Rig {
    /// An engine over a fresh AN515-57. `settings` is `None` for a first start (no settings file).
    fn new(name: &str, settings: Option<MachineSettings>) -> Rig {
        let serial = SERIAL.lock().unwrap_or_else(|e| e.into_inner());
        log::testing::use_memory();
        let mark = log::testing::lines("").len();
        let dir = std::env::temp_dir().join(format!("acertoolkit-engine-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        let path = dir.join("settings.json");
        if let Some(settings) = settings {
            let mut store = SettingsStore::open(&path);
            store.replace(MachineSettings {
                use_nvidia_sensors: false,
                ..settings
            });
            store.save();
        }
        let (transport, firmware) = An515::transport();
        let fakes = Fakes {
            transport,
            firmware,
            events: FakeFirmwareEvents::new(true),
            processes: FakeProcessEvents::default(),
            on_ac: Arc::new(Mutex::new(Some(false))),
            windows: Arc::default(),
            boot: dir.join("esp"),
        };
        let engine = Engine::new(SettingsStore::open(&path), Box::new(fakes.clone()));
        let seen = Arc::new(Mutex::new(Vec::new()));
        let sink = Arc::clone(&seen);
        let subscription = engine.subscribe(Arc::new(move |event: &ToolkitEvent| {
            sink.lock().unwrap().push(event.clone())
        }));
        Rig {
            engine,
            fakes,
            seen,
            _subscription: subscription,
            dir,
            mark,
            _serial: serial,
        }
    }

    fn started(name: &str, settings: Option<MachineSettings>) -> Rig {
        let rig = Rig::new(name, settings);
        rig.engine.start();
        rig
    }

    /// This test's log lines that contain `text`.
    fn logged(&self, text: &str) -> Vec<String> {
        log::testing::lines("")[self.mark..]
            .iter()
            .filter(|line| line.contains(text))
            .cloned()
            .collect()
    }

    /// Where this test's first line with `text` is, if any.
    fn position(&self, text: &str) -> Option<usize> {
        log::testing::lines("")[self.mark..]
            .iter()
            .position(|line| line.contains(text))
    }

    fn settings(&self) -> MachineSettings {
        self.engine.get_snapshot().unwrap().settings
    }

    fn saved(&self) -> MachineSettings {
        let text = fs::read_to_string(self.dir.join("settings.json")).unwrap();
        MachineSettings::from_file_json(&text).unwrap().unwrap()
    }

    fn mode(&self) -> u8 {
        self.fakes.firmware.firmware().operating_mode
    }

    fn notices(&self) -> Vec<(NotificationKind, String)> {
        self.seen
            .lock()
            .unwrap()
            .iter()
            .filter_map(|e| match e {
                ToolkitEvent::NoticeRaised(n) => Some((n.kind, n.title.clone())),
                _ => None,
            })
            .collect()
    }

    fn count(&self, name: &str) -> usize {
        self.seen.lock().unwrap().iter().filter(|e| e.name() == name).count()
    }
}

impl Drop for Rig {
    fn drop(&mut self) {
        self.engine.stop();
        let _ = fs::remove_dir_all(&self.dir);
    }
}

fn eventually(what: &str, condition: impl Fn() -> bool) {
    let deadline = Instant::now() + Duration::from_secs(10);
    while !condition() {
        assert!(Instant::now() < deadline, "timed out waiting for {what}");
        thread::sleep(Duration::from_millis(10));
    }
}

fn later_start() -> MachineSettings {
    MachineSettings {
        power_mode: Some(OperatingMode::Performance),
        automation_enabled: false,
        ..MachineSettings::default()
    }
}

#[test]
fn the_first_start_keeps_what_the_firmware_does() {
    let rig = Rig::started("first", None);
    assert_eq!(rig.engine.state(), EngineState::Ready);
    let settings = rig.settings();
    assert_eq!(settings.power_mode, Some(OperatingMode::Balanced));
    assert_eq!(settings.keyboard.active_preset, 1);
    assert_eq!(
        rig.engine.read_lighting().unwrap(),
        Some(settings.keyboard.presets[0].clone())
    );
    assert_eq!(rig.saved().power_mode, Some(OperatingMode::Balanced));
    assert_eq!(rig.logged("Engine: first start").len(), 1);
    // Nothing is sent: what the laptop shows is what was chosen.
    assert!(rig.fakes.transport.arrays("SetGamingKBBacklight").is_empty());
    assert!(rig.fakes.firmware.firmware().modes_set.is_empty());
    assert_eq!(rig.logged("Machine: Acer Nitro AN515-57, BIOS ").len(), 1);
    assert_eq!(rig.logged("Capabilities:\n").len(), 1);
    assert_eq!(rig.logged("Listening to firmware events").len(), 1);
    assert_eq!(rig.logged("Engine: ready after ").len(), 1);
}

#[test]
fn a_later_start_sends_the_power_mode_and_the_keyboard_at_once() {
    let rig = Rig::started("later", Some(later_start()));
    // By the time the start returns: no delay for the keyboard.
    assert_eq!(rig.mode(), OperatingMode::Performance as u8);
    assert_eq!(rig.fakes.transport.arrays("SetGamingKBBacklight").len(), 1);
    assert_eq!(
        rig.logged("Keyboard: the service started; sending the keyboard settings and preset 1")
            .len(),
        1
    );
    assert_eq!(rig.fakes.windows.lock().unwrap().as_slice(), ["BestPerformance"]);
    assert_eq!(rig.engine.power_mode(), Some(OperatingMode::Performance));
}

#[test]
fn without_the_firmware_the_engine_is_unsupported_and_still_reads_sensors() {
    let rig = Rig::new("unsupported", Some(later_start()));
    rig.fakes.firmware.firmware().classes.clear();
    rig.engine.start();
    assert_eq!(rig.engine.state(), EngineState::Unsupported);
    assert_eq!(
        rig.engine.error().as_deref(),
        Some("This PC has no Acer gaming firmware (AcerGamingFunction).")
    );
    assert_eq!(
        rig.logged("Engine: Unsupported. This PC has no Acer gaming firmware")
            .len(),
        1
    );
    eventually("telemetry", || rig.count("TelemetryUpdated") >= 2);
    assert_eq!(rig.engine.read_power_mode().unwrap(), None);
    assert!(!rig.engine.set_charge_limit(true).unwrap());
}

#[test]
fn a_firmware_that_only_answers_administrators_fails_the_engine() {
    let rig = Rig::new("denied", Some(later_start()));
    rig.fakes.transport.state().access_denied = true;
    rig.engine.start();
    assert_eq!(rig.engine.state(), EngineState::Failed);
    assert_eq!(
        rig.engine.error().as_deref(),
        Some("The Acer firmware only answers administrators.")
    );
}

#[test]
fn the_power_mode_is_set_synced_and_cycled_by_the_mode_key() {
    let mut settings = later_start();
    settings.power_plan_for_mode.insert(OperatingMode::Quiet, Guid(0xABC));
    let rig = Rig::started("mode", Some(settings));
    rig.fakes.windows.lock().unwrap().clear();

    rig.engine.set_power_mode(OperatingMode::Quiet).unwrap();
    assert_eq!(rig.mode(), OperatingMode::Quiet as u8);
    assert_eq!(rig.settings().power_mode, Some(OperatingMode::Quiet));
    assert!(rig.notices().contains(&(NotificationKind::PowerMode, "Quiet".into())));
    assert_eq!(
        rig.fakes.windows.lock().unwrap().as_slice(),
        ["BestPowerEfficiency", "plan abc"]
    );
    eventually("the settings file", || {
        rig.saved().power_mode == Some(OperatingMode::Quiet)
    });

    // A mode this laptop doesn't have is ignored.
    rig.engine.set_power_mode(OperatingMode::Turbo).unwrap();
    assert_eq!(
        rig.logged("Power mode Turbo isn't one this laptop has; ignored").len(),
        1
    );

    // The Mode key: the next mode of the cycle.
    let caps = rig.engine.capabilities();
    let cycle: Vec<OperatingMode> = MachineSettings::default_mode_key_cycle()
        .into_iter()
        .filter(|m| caps.operating_modes.contains(m))
        .collect();
    let next = cycle[(cycle.iter().position(|m| *m == OperatingMode::Quiet).unwrap() + 1) % cycle.len()];
    rig.fakes.events.raise(&[0x07, 0x04, 0x01]);
    eventually("the Mode key", || rig.mode() == next as u8);
    assert_eq!(rig.logged("Firmware event: ").len(), 1);
}

#[test]
fn the_firmware_switching_the_mode_back_is_caught() {
    let rig = Rig::started("modecheck", Some(later_start()));
    rig.engine.set_power_mode(OperatingMode::Quiet).unwrap();
    // As the AN515-57 does around a plug-in (issue #2).
    rig.fakes.firmware.firmware().operating_mode = OperatingMode::Balanced as u8;
    eventually("the check", || rig.mode() == OperatingMode::Quiet as u8);
    assert_eq!(
        rig.logged("Power mode: the firmware switched to Balanced after Quiet; setting Quiet again")
            .len(),
        1
    );
}

#[test]
fn fans_are_handed_back_to_auto_once_when_the_engine_stops() {
    let rig = Rig::started("stop", Some(later_start()));
    rig.engine.set_fan_mode(FanMode::Max, true).unwrap();
    assert!(rig.notices().contains(&(NotificationKind::Fans, "Fans: Max".into())));
    eventually("the fans at Max", || {
        rig.fakes
            .firmware
            .firmware()
            .behaviors
            .iter()
            .all(|b| *b != FanBehavior::Auto)
    });
    eventually("telemetry", || rig.count("TelemetryUpdated") >= 2);

    rig.engine.stop();
    rig.engine.stop();
    assert!(
        rig.fakes
            .firmware
            .firmware()
            .behaviors
            .iter()
            .all(|b| *b == FanBehavior::Auto)
    );
    let handed = rig.position("Fans: handed back to Auto").unwrap();
    let stopped = rig.position("Engine: stopped after ").unwrap();
    assert!(handed < stopped);
    assert_eq!(rig.logged("Engine: stopped after ").len(), 1);
    assert_eq!(rig.saved().fans.mode, FanMode::Max);
    // After the stop, calls answer at once.
    assert_eq!(rig.engine.get_cool_boost().unwrap(), None);
    assert!(rig.engine.set_settings(MachineSettings::default()).is_err());
}

#[test]
fn rules_run_at_start_on_the_adapter_and_for_processes() {
    let mut settings = later_start();
    settings.automation_enabled = true;
    settings.automation = vec![
        AutomationRule {
            name: "Start".into(),
            trigger: AutomationTrigger::Startup.into(),
            power_mode: Some(OperatingMode::Quiet),
            refresh_rate: Some(60),
            ..AutomationRule::default()
        },
        AutomationRule {
            name: "Plug".into(),
            trigger: AutomationTrigger::AcConnected.into(),
            keyboard_preset: Some(2),
            ..AutomationRule::default()
        },
        AutomationRule {
            name: "Game".into(),
            trigger: AutomationTrigger::AppStarted.into(),
            processes: vec!["\"C:\\Games\\Game.exe\"".into()],
            cool_boost: Some(true),
            ..AutomationRule::default()
        },
    ];
    let rig = Rig::started("rules", Some(settings));
    eventually("the start-up rule", || rig.mode() == OperatingMode::Quiet as u8);
    eventually("the refresh rate", || {
        rig.seen
            .lock()
            .unwrap()
            .iter()
            .any(|e| matches!(e, ToolkitEvent::SessionActionRequested(a) if a.refresh_rate == 60))
    });
    assert_eq!(rig.logged("Automation: Start (Startup)").len(), 1);

    *rig.fakes.on_ac.lock().unwrap() = Some(true);
    eventually("the plugged-in rule", || rig.settings().keyboard.active_preset == 2);
    assert_eq!(rig.logged("Adapter plugged in").len(), 1);

    assert!(rig.fakes.processes.started());
    rig.fakes.processes.raise("game", true);
    eventually("the process rule", || rig.fakes.firmware.firmware().cool_boost);
    rig.fakes.processes.raise("other", true);
    thread::sleep(Duration::from_millis(100));
    assert_eq!(rig.logged("Automation: Game").len(), 1);

    // Turning the rules off stops the process watcher.
    let mut off = rig.settings();
    off.automation_enabled = false;
    rig.engine.set_settings(off).unwrap();
    assert!(!rig.fakes.processes.started());
}

#[test]
fn a_rules_actions_run_in_csharps_order() {
    let mut rig = Rig::started("order", Some(later_start()));
    rig.mark = log::testing::lines("").len(); // the start sent the keyboard too
    let rule = AutomationRule {
        name: "All".into(),
        trigger: AutomationTrigger::Startup.into(),
        power_mode: Some(OperatingMode::Quiet),
        fan_mode: Some(FanMode::Max),
        cool_boost: Some(true),
        keyboard_preset: Some(3),
        charge_limit: Some(true),
        refresh_rate: Some(AutomationRule::LOWEST_REFRESH_RATE),
        power_plan: Some(Guid(0x1234)),
        ..AutomationRule::default()
    };
    rig.engine.run_rule(rule).unwrap();
    let positions: Vec<usize> = ["Power mode: Quiet", "CoolBoost: True", "Keyboard: "]
        .iter()
        .map(|text| rig.position(text).unwrap())
        .collect();
    assert!(positions.windows(2).all(|p| p[0] < p[1]), "{positions:?}");
    let settings = rig.settings();
    assert_eq!((settings.fans.mode, settings.keyboard.active_preset), (FanMode::Max, 3));
    assert!(rig.fakes.firmware.firmware().health_mode);
    assert!(
        rig.notices()
            .contains(&(NotificationKind::Battery, "Charge limit on".into()))
    );
    assert_eq!(rig.fakes.windows.lock().unwrap().last().unwrap(), "plan 1234");
}

#[test]
fn after_waking_the_mode_comes_back_at_once_and_the_keyboard_later() {
    let rig = Rig::started("resume", Some(later_start()));
    // Past the start's own check of the mode: it is queued by now, and a call through the loop waits for it.
    thread::sleep(TIMING.mode_check * 2);
    rig.engine.get_cool_boost().unwrap();
    rig.fakes.firmware.firmware().operating_mode = OperatingMode::Balanced as u8;
    rig.fakes.transport.clear_calls();
    let woke = Instant::now();
    rig.engine.notify_resume();
    eventually("the power mode", || rig.mode() == OperatingMode::Performance as u8);
    assert_eq!(
        rig.logged("Power mode: Balanced after waking or a plug-in; setting Performance again")
            .len(),
        1,
        "{:?}",
        rig.logged("Power mode")
    );
    eventually("the keyboard", || {
        !rig.fakes.transport.arrays("SetGamingKBBacklight").is_empty()
    });
    assert!(woke.elapsed() >= TIMING.keyboard_resume);
    assert_eq!(rig.logged("Keyboard: Windows woke up 0 s ago").len(), 1);
}

#[test]
fn calls_that_keep_failing_make_the_engine_connect_again() {
    let rig = Rig::started("reconnect", Some(later_start()));
    rig.fakes.transport.state().failing = true;
    eventually("a reconnect", || rig.fakes.transport.state().resets >= 1);
    rig.fakes.transport.state().failing = false;
    eventually("the log", || !rig.logged("connecting to WMI again").is_empty());
}

#[test]
fn the_boot_logo_is_written_shown_and_restored() {
    let rig = Rig::started("bootlogo", Some(later_start()));
    let caps = rig.engine.capabilities();
    assert!(caps.custom_boot_logo_switch || caps.custom_boot_logo_record);
    let state = rig.engine.get_boot_logo().unwrap();
    assert!(!state.custom);
    assert_eq!(state.screen.map(|s| s.width), Some(1920));

    let mut gif = vec![0u8; 13];
    gif[..6].copy_from_slice(b"GIF89a");
    gif[6] = 10;
    gif[8] = 10;
    assert_eq!(rig.engine.set_boot_logo(gif.clone()).unwrap(), BootLogoResult::Done);
    assert!(rig.fakes.boot.join("EFI").join("OEM").join("AcerLogo.gif").exists());
    let state = rig.engine.get_boot_logo().unwrap();
    assert_eq!(
        (state.custom, state.format, state.image),
        (true, Some(BootLogoFormat::Gif), Some(gif))
    );
    assert_eq!(rig.logged("Boot logo of 13 bytes: Done").len(), 1);
    if caps.custom_boot_logo_switch {
        assert_eq!(rig.fakes.firmware.firmware().custom_boot_logo, 1);
    }

    assert_eq!(
        rig.engine.set_boot_logo(b"not a picture".to_vec()).unwrap(),
        BootLogoResult::NotGifOrJpeg
    );
    assert!(rig.engine.restore_boot_logo().unwrap());
    assert!(!rig.engine.get_boot_logo().unwrap().custom);
}

#[test]
fn every_firmware_setting_reads_and_writes_the_laptop() {
    let rig = Rig::started("calls", Some(later_start()));
    let engine = &rig.engine;

    engine.set_cool_boost(true).unwrap();
    assert_eq!(engine.get_cool_boost().unwrap(), Some(true));

    assert!(engine.set_charge_limit(true).unwrap());
    assert!(engine.set_calibration(true).unwrap());
    let health = engine.get_battery_health().unwrap().unwrap();
    assert!(health.health_mode && health.calibrating);

    assert!(engine.set_usb_charging(true, 20).unwrap());
    assert!(engine.get_usb_charging().unwrap().is_some());

    assert!(engine.set_boot_animation(false).unwrap());
    assert_eq!(engine.get_boot_animation().unwrap(), Some(false));

    // The AN515-57 has no GPU switch: nothing is sent.
    assert!(!engine.set_gpu_mode(GpuMode::Discrete).unwrap());

    engine.set_backlight_auto_off(true).unwrap();
    assert_eq!(engine.get_backlight_auto_off().unwrap(), Some(true));
    assert_eq!(rig.fakes.firmware.firmware().backlight_timeout, 30);

    engine.set_windows_key_enabled(false).unwrap();
    assert_eq!(engine.get_profile().unwrap().win_key_enabled, Some(false));
    assert!(
        rig.notices()
            .contains(&(NotificationKind::Keyboard, "Windows key locked".into()))
    );

    let lighting = engine.read_lighting().unwrap().unwrap();
    assert!(engine.preview_lighting(lighting).unwrap());

    engine.apply_keyboard_preset(0, true).unwrap();
    assert_eq!(rig.settings().keyboard.active_preset, 0);
    assert!(
        rig.notices()
            .contains(&(NotificationKind::Keyboard, "Keyboard backlight off".into()))
    );

    assert_eq!(engine.read_power_mode().unwrap(), Some(OperatingMode::Performance));
}

#[test]
fn settings_are_checked_saved_imported_once_and_reset() {
    let rig = Rig::started("settings", Some(later_start()));
    let mut settings = rig.settings();
    settings.fans.cpu_boost = 500; // out of range
    settings.imported = true; // only the engine sets this
    settings.settings_version = 1;
    rig.engine.set_settings(settings).unwrap();
    let now = rig.settings();
    assert!(now.fans.cpu_boost <= 100);
    assert!(!now.imported);
    assert_eq!(now.settings_version, MachineSettings::CURRENT_VERSION);
    eventually("the save", || rig.saved().fans.cpu_boost == now.fans.cpu_boost);
    assert!(rig.count("SettingsChanged") >= 1);

    let old = MachineSettings {
        power_mode: Some(OperatingMode::Quiet),
        ..MachineSettings::default()
    };
    assert!(rig.engine.import_settings(old.clone()).unwrap());
    assert_eq!(rig.mode(), OperatingMode::Quiet as u8);
    assert!(rig.settings().imported);
    assert!(!rig.engine.import_settings(old).unwrap());

    rig.engine.reset_settings().unwrap();
    let reset = rig.settings();
    assert!(reset.imported);
    assert_eq!(reset.power_mode, None);
}

#[test]
fn the_snapshot_says_what_the_engine_knows() {
    let rig = Rig::started("snapshot", Some(later_start()));
    eventually("a few ticks", || rig.count("TelemetryUpdated") >= 3);
    let snapshot = rig.engine.get_snapshot().unwrap();
    assert_eq!(snapshot.protocol_version, acertoolkit_contract::PROTOCOL_VERSION);
    assert!(!snapshot.engine_version.is_empty());
    assert_eq!(snapshot.state, EngineState::Ready);
    assert_eq!(snapshot.power_mode, Some(OperatingMode::Performance));
    assert!(snapshot.latest.is_some());
    assert!(!snapshot.history.is_empty());
    assert_eq!(snapshot.machine.unwrap().model, "Nitro AN515-57");
    assert!(rig.count("StateChanged") >= 1);
}
