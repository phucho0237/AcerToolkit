// The engine follows OpenSense's (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
//! The heart of Acer Toolkit (C#'s `ToolkitEngine`): owns the firmware connection, the sensors, the fans and the
//! keyboard, reacts to the firmware's keys, power changes and automation rules, and applies the machine settings.
//!
//! Every firmware call runs on one thread, the control loop, which owns the hardware ([`Hw`]) and also ticks once a
//! second: sensors, power source, fans and GPU clocks. Other threads hand it work and wait for the answer. Work that
//! C# starts with `Task.Run` (rules, delayed checks) runs on a thread of its own here.

use std::collections::VecDeque;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::mpsc;
use std::sync::{Arc, Condvar, Mutex, MutexGuard, OnceLock, Weak};
use std::thread::{self, JoinHandle, ThreadId};
use std::time::{Duration, Instant};

use acertoolkit_contract::PROTOCOL_VERSION;
use acertoolkit_contract::boot::{BootLogoResult, BootLogoState, MAX_BYTES, PixelSize};
use acertoolkit_contract::hardware::{
    BatteryHealthStatus, DeviceCapabilities, GpuMode, OperatingMode, UsbChargingState,
};
use acertoolkit_contract::machine::MachineInfo;
use acertoolkit_contract::monitoring::{ClockOffsets, GpuClockReading, GpuProcess, SensorSnapshot};
use acertoolkit_contract::service::{
    AppNotification, EngineSnapshot, EngineState, EventHandler, EventHub, KeyboardProfile, NotificationKind,
    ServiceError, ServiceResult, SessionAction, Subscription, Telemetry, ToolkitEvent, ToolkitService,
};
use acertoolkit_contract::settings::{
    AutomationRule, AutomationTrigger, FanMode, KeyboardLighting, KeyboardSettings, MachineSettings,
};
use acertoolkit_contract::wire::{Defined, Guid};

use crate::boot_logo::image::{self, BootLogoProblem};
use crate::boot_logo::screen;
use crate::boot_logo::store::{BootLogoFolder, BootLogoStore};
use crate::fan_controller::FanController;
use crate::hardware::acer_device::AcerDevice;
use crate::hardware::acer_protocol::FanId;
use crate::hardware::battery_protocol::BatteryFunction;
use crate::hardware::capabilities;
use crate::hardware::firmware_events::{FirmwareEvent, FirmwareEvents, WmiFirmwareEvents};
use crate::hardware::keyboard_protocol;
use crate::hardware::wmi::{Transport, WmiResult, WmiTransport};
use crate::keyboard_controller;
use crate::log;
use crate::machine_info;
use crate::power::{self, WindowsPowerMode};
use crate::process_watcher::{ProcessEvents, ProcessWatcher};
use crate::sensors::{self, SensorHandle, SensorService};
use crate::settings_store::SettingsStore;

/// WMI calls that fail in a row before the engine connects to WMI again.
pub const RECONNECT_AFTER_FAILURES: u32 = 3;

/// The least time between two reconnects, so a firmware that stays broken isn't hammered.
pub const RECONNECT_INTERVAL: Duration = Duration::from_secs(30);

/// How long the start waits for the firmware when Windows has only just started.
const BOOT_UPTIME: Duration = Duration::from_secs(3 * 60);

/// The engine's version, as the snapshot reports it.
pub fn engine_version() -> &'static str {
    option_env!("ACERTOOLKIT_VERSION").unwrap_or(env!("CARGO_PKG_VERSION"))
}

/// Whether the control loop connects to WMI again now: the engine is ready, [`RECONNECT_AFTER_FAILURES`] calls failed
/// in a row, and the last attempt was [`RECONNECT_INTERVAL`] ago (`None`: never). Never once the engine has started
/// stopping: at power-off WMI goes away and calls fail, and sending the settings again then would only hold up handing
/// the fans back.
pub fn should_reconnect(ready: bool, shutting_down: bool, failures: u32, now: Instant, last: Option<Instant>) -> bool {
    ready
        && !shutting_down
        && failures >= RECONNECT_AFTER_FAILURES
        && last.is_none_or(|last| now.saturating_duration_since(last) >= RECONNECT_INTERVAL)
}

/// The engine's delays; tests shorten them.
#[derive(Clone, Copy, Debug)]
pub struct Timing {
    /// The control loop's tick (OpenSense's FanControlService.Interval).
    pub interval: Duration,
    /// How long to wait for the firmware when the service starts with Windows.
    pub firmware_wait: Duration,
    /// After waking, the keyboard is sent again this long after Windows says so.
    pub keyboard_resume: Duration,
    /// After waking, the power mode and fans are sent again after each of these.
    pub resume_reapply: [Duration; 2],
    /// After a plug-in or unplug, the power mode and fans are sent again after each of these.
    pub plug_reapply: [Duration; 2],
    /// A power mode just set is checked again this long after.
    pub mode_check: Duration,
    /// Settings are written this long after the last change (OpenSense's SaveDelay).
    pub save_delay: Duration,
}

impl Default for Timing {
    fn default() -> Self {
        Timing {
            interval: Duration::from_secs(1),
            firmware_wait: Duration::from_secs(60),
            keyboard_resume: Duration::from_secs(6),
            resume_reapply: [Duration::from_secs(4), Duration::from_secs(12)],
            plug_reapply: [Duration::from_secs(3), Duration::from_secs(8)],
            mode_check: Duration::from_secs(2),
            save_delay: Duration::from_millis(400),
        }
    }
}

/// What the engine reaches outside itself: Windows in the service, fakes in tests.
pub trait Platform: Send + Sync {
    /// A fresh connection to the firmware.
    fn transport(&self) -> Box<dyn Transport>;
    /// Lighting writes wait for the controller (not in tests).
    fn settle_lighting(&self) -> bool {
        true
    }
    fn probe(&self, device: &mut AcerDevice) -> WmiResult<DeviceCapabilities>;
    fn machine(&self) -> MachineInfo;
    fn sensors(&self, caps: &DeviceCapabilities) -> SensorService;
    fn firmware_events(&self) -> Box<dyn FirmwareEvents>;
    fn process_events(&self) -> Box<dyn ProcessEvents>;
    fn on_ac(&self) -> Option<bool>;
    fn set_windows_power_mode(&self, mode: WindowsPowerMode);
    fn activate_plan(&self, plan: Guid);
    /// The EFI system partition's `\EFI\OEM` folder; `None` when there is none.
    fn boot_logo_store(&self) -> Option<Box<dyn BootLogoStore>>;
    fn screen(&self) -> Option<PixelSize>;
    fn uptime(&self) -> Duration;
    fn pawnio_installed(&self) -> bool;
    fn timing(&self) -> Timing {
        Timing::default()
    }
}

/// The real thing.
pub struct Windows;

impl Platform for Windows {
    fn transport(&self) -> Box<dyn Transport> {
        Box::new(WmiTransport::new())
    }

    fn probe(&self, device: &mut AcerDevice) -> WmiResult<DeviceCapabilities> {
        capabilities::probe(device)
    }

    fn machine(&self) -> MachineInfo {
        machine_info::read()
    }

    fn sensors(&self, caps: &DeviceCapabilities) -> SensorService {
        SensorService::new(caps.clone())
    }

    fn firmware_events(&self) -> Box<dyn FirmwareEvents> {
        Box::new(WmiFirmwareEvents::new())
    }

    fn process_events(&self) -> Box<dyn ProcessEvents> {
        Box::new(ProcessWatcher::new())
    }

    fn on_ac(&self) -> Option<bool> {
        power::is_on_ac()
    }

    fn set_windows_power_mode(&self, mode: WindowsPowerMode) {
        power::set_windows_power_mode(mode);
    }

    fn activate_plan(&self, plan: Guid) {
        power::activate(plan);
    }

    fn boot_logo_store(&self) -> Option<Box<dyn BootLogoStore>> {
        BootLogoFolder::open_system_partition().map(|folder| Box::new(folder) as Box<dyn BootLogoStore>)
    }

    fn screen(&self) -> Option<PixelSize> {
        screen::read_native_resolution()
    }

    fn uptime(&self) -> Duration {
        // SAFETY: a plain call.
        Duration::from_millis(unsafe { windows::Win32::System::SystemInformation::GetTickCount64() })
    }

    fn pawnio_installed(&self) -> bool {
        sensors::is_pawnio_installed()
    }
}

/// What the control loop owns: only it touches the firmware.
#[derive(Default)]
pub struct Hw {
    device: Option<AcerDevice>,
    firmware_present: bool,
    sensors: Option<SensorService>,
    fans: FanController,
    last_sample: Option<Instant>,
    last_reconnect: Option<Instant>,
    /// The offsets the driver last refused; not sent again until the wanted offsets or the settings change.
    refused_clocks: Option<ClockOffsets>,
}

impl Hw {
    fn device(&mut self) -> &mut AcerDevice {
        self.device.as_mut().expect("the engine hasn't started")
    }
}

type Work = Box<dyn FnOnce(&Arc<Inner>, &mut Hw) + Send>;

#[derive(Default)]
struct Queue {
    work: VecDeque<Work>,
    /// Set (as C#'s AutoResetEvent) to end the loop's wait early.
    signaled: bool,
    /// The loop has ended: work is refused.
    closed: bool,
}

/// The control loop ended before it ran the work.
#[derive(Debug)]
struct Stopped;

/// What a wait for the loop came to.
enum Waited<T> {
    Done(T),
    TimedOut,
    Stopped,
}

struct Pending<T>(Option<mpsc::Receiver<T>>);

impl<T> Pending<T> {
    fn wait(self) -> Result<T, Stopped> {
        self.0.ok_or(Stopped)?.recv().map_err(|_| Stopped)
    }

    fn wait_for(self, limit: Duration) -> Waited<T> {
        let Some(receiver) = self.0 else {
            return Waited::Stopped;
        };
        match receiver.recv_timeout(limit) {
            Ok(value) => Waited::Done(value),
            Err(mpsc::RecvTimeoutError::Timeout) => Waited::TimedOut,
            Err(mpsc::RecvTimeoutError::Disconnected) => Waited::Stopped,
        }
    }
}

struct Status {
    state: EngineState,
    error: Option<String>,
    machine: Option<MachineInfo>,
    caps: Arc<DeviceCapabilities>,
    /// The power mode last set or read.
    power_mode: Option<OperatingMode>,
    latest: Option<Telemetry>,
    applied_clocks: Option<ClockOffsets>,
}

#[derive(Default)]
struct Saver {
    at: Option<Instant>,
    closed: bool,
}

#[derive(Default)]
struct BootLogoSlot {
    opened: bool,
    store: Option<Box<dyn BootLogoStore>>,
}

struct Inner {
    platform: Box<dyn Platform>,
    timing: Timing,
    store: Mutex<SettingsStore>,
    status: Mutex<Status>,
    hub: Arc<EventHub>,
    queue: Mutex<Queue>,
    wake: Condvar,
    loop_id: OnceLock<ThreadId>,
    loop_thread: Mutex<Option<JoinHandle<()>>>,
    loop_done: (Mutex<bool>, Condvar),
    reapply_at: Mutex<Vec<Instant>>,
    stopping: AtomicBool,
    /// Set first when the engine stops: the loop stops ticking but still runs queued work.
    shutting_down: AtomicBool,
    disposed: AtomicBool,
    /// A settings change not yet written.
    unsaved: AtomicBool,
    saver: Mutex<Saver>,
    saver_wake: Condvar,
    saver_thread: Mutex<Option<JoinHandle<()>>>,
    power_mode_check: AtomicU64,
    last_on_ac: Mutex<Option<bool>>,
    sensors: OnceLock<SensorHandle>,
    events: Mutex<Box<dyn FirmwareEvents>>,
    processes: Mutex<Box<dyn ProcessEvents>>,
    boot_logo: Mutex<BootLogoSlot>,
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|e| e.into_inner())
}

/// C# writes a bool as `True` or `False`.
fn cs(value: bool) -> &'static str {
    if value { "True" } else { "False" }
}

/// C#'s `{0:+0;-0;0}`.
fn signed(value: i32) -> String {
    if value > 0 {
        format!("+{value}")
    } else {
        value.to_string()
    }
}

/// Runs `work` on a thread of its own; a panic is logged as "Engine: {what} failed" (C#'s `Forget`).
fn forget(what: String, work: impl FnOnce() + Send + 'static) {
    let spawned = thread::Builder::new()
        .name("AcerToolkit engine work".into())
        .spawn(move || {
            if catch_unwind(AssertUnwindSafe(work)).is_err() {
                log::write(&format!("Engine: {what} failed: panic"));
            }
        });
    if let Err(error) = spawned {
        log::failure("Engine: a thread could not start", &error);
    }
}

/// The engine; the pipe serves it. Dropping it stops it.
pub struct Engine(Arc<Inner>);

impl Engine {
    /// The engine over `store`, with its control loop running (it ticks once [`Engine::start`] has found the firmware).
    pub fn new(store: SettingsStore, platform: Box<dyn Platform>) -> Engine {
        let timing = platform.timing();
        let events = platform.firmware_events();
        let processes = platform.process_events();
        let inner = Arc::new(Inner {
            platform,
            timing,
            store: Mutex::new(store),
            status: Mutex::new(Status {
                state: EngineState::Starting,
                error: None,
                machine: None,
                caps: Arc::new(DeviceCapabilities::default()),
                power_mode: None,
                latest: None,
                applied_clocks: None,
            }),
            hub: EventHub::new(),
            queue: Mutex::default(),
            wake: Condvar::new(),
            loop_id: OnceLock::new(),
            loop_thread: Mutex::default(),
            loop_done: (Mutex::new(false), Condvar::new()),
            reapply_at: Mutex::default(),
            stopping: AtomicBool::new(false),
            shutting_down: AtomicBool::new(false),
            disposed: AtomicBool::new(false),
            unsaved: AtomicBool::new(false),
            saver: Mutex::default(),
            saver_wake: Condvar::new(),
            saver_thread: Mutex::default(),
            power_mode_check: AtomicU64::new(0),
            last_on_ac: Mutex::new(None),
            sensors: OnceLock::new(),
            events: Mutex::new(events),
            processes: Mutex::new(processes),
            boot_logo: Mutex::default(),
        });

        let looping = Arc::clone(&inner);
        match thread::Builder::new()
            .name("AcerToolkit control loop".into())
            .spawn(move || looping.run_loop())
        {
            Ok(handle) => {
                let _ = inner.loop_id.set(handle.thread().id());
                *lock(&inner.loop_thread) = Some(handle);
            }
            Err(error) => log::failure("Engine: the control loop could not start", &error),
        }
        let saving = Arc::clone(&inner);
        if let Ok(handle) = thread::Builder::new()
            .name("AcerToolkit settings saver".into())
            .spawn(move || saving.run_saver())
        {
            *lock(&inner.saver_thread) = Some(handle);
        }
        Engine(inner)
    }

    /// OpenSense's Engine.Start: the firmware is found and probed, its state read (and adopted on the very first
    /// start), then the keyboard, the firmware's events and the rules start. Blocks; the host calls it off its own
    /// start-up path and serves the pipe meanwhile.
    pub fn start(&self) {
        let inner = &self.0;
        if let Err(error) = inner.start(Instant::now()) {
            {
                let mut status = lock(&inner.status);
                status.state = EngineState::Failed;
                status.error = Some(error.to_string());
            }
            log::failure("Engine: start failed", &error);
            inner.raise_state_changed();
        }
    }

    pub fn state(&self) -> EngineState {
        lock(&self.0.status).state
    }

    pub fn error(&self) -> Option<String> {
        lock(&self.0.status).error.clone()
    }

    pub fn capabilities(&self) -> Arc<DeviceCapabilities> {
        self.0.caps()
    }

    pub fn power_mode(&self) -> Option<OperatingMode> {
        self.0.power_mode()
    }

    /// The machine is about to sleep.
    pub fn notify_suspend(&self) {
        log::write("Going to sleep");
    }

    /// The machine woke up (OpenSense's NotifyResume): Acer's agent may restore its own settings, so the power mode and
    /// fans are sent again 4 and 12 s later, the keyboard 6 s later, then the "Wake from sleep" rules run.
    pub fn notify_resume(&self) {
        let inner = &self.0;
        log::write("Resumed from sleep");
        if !inner.ready() {
            return;
        }
        lock(&inner.status).applied_clocks = None; // apply again once the GPU is up
        inner.reapply_after(&inner.timing.resume_reapply);
        let resumed = Arc::clone(inner);
        forget(
            "sending the keyboard and running the rules after waking".into(),
            move || {
                let delay = resumed.timing.keyboard_resume;
                thread::sleep(delay);
                let reason = format!("Windows woke up {} s ago", delay.as_secs_f64().round());
                resumed.run(move |inner, hw| {
                    inner.send_keyboard(hw, &reason);
                    Ok(())
                });
                resumed.run_automation(AutomationTrigger::Resume);
                resumed.raise_state_changed();
            },
        );
    }

    /// The adapter came or went (or Windows says something about power changed): checked at the next tick.
    pub fn notify_power_source_changed(&self) {
        self.0.wake();
    }

    /// OpenSense's Shutdown, most important first: the fans are handed back before anything else, then the GPU clocks
    /// reset and the settings written. Each firmware step runs on the control loop with its own time limit. Runs once,
    /// whoever calls it first.
    pub fn stop(&self) {
        self.0.dispose();
    }
}

impl Drop for Engine {
    fn drop(&mut self) {
        self.0.dispose();
    }
}

impl Inner {
    // --- state ---------------------------------------------------------------------------------------------------

    fn caps(&self) -> Arc<DeviceCapabilities> {
        Arc::clone(&lock(&self.status).caps)
    }

    fn ready(&self) -> bool {
        lock(&self.status).state == EngineState::Ready
    }

    fn power_mode(&self) -> Option<OperatingMode> {
        lock(&self.status).power_mode
    }

    fn set_power_mode_status(&self, mode: Option<OperatingMode>) {
        lock(&self.status).power_mode = mode;
    }

    fn settings<R>(&self, read: impl FnOnce(&MachineSettings) -> R) -> R {
        read(lock(&self.store).settings())
    }

    fn notify(&self, kind: NotificationKind, title: impl Into<String>, message: Option<&str>) {
        self.hub.raise(&ToolkitEvent::NoticeRaised(AppNotification {
            kind,
            title: title.into(),
            message: message.map(str::to_owned),
        }));
    }

    fn snapshot(&self, history: bool) -> EngineSnapshot {
        let settings = self.settings(Clone::clone);
        let status = lock(&self.status);
        EngineSnapshot {
            protocol_version: PROTOCOL_VERSION,
            engine_version: engine_version().to_owned(),
            state: status.state,
            error: status.error.clone(),
            machine: status.machine.clone(),
            capabilities: (*status.caps).clone(),
            power_mode: status.power_mode,
            settings,
            latest: status.latest.clone(),
            history: match (history, self.sensors.get()) {
                (true, Some(sensors)) => sensors.history(),
                _ => Vec::new(),
            },
            pawn_io_installed: self.platform.pawnio_installed(),
        }
    }

    fn raise_state_changed(&self) {
        let snapshot = self.snapshot(false);
        self.hub.raise(&ToolkitEvent::StateChanged(Box::new(snapshot)));
    }

    /// A setting changed: saved shortly, and every client hears of it.
    fn settings_updated(&self) {
        self.unsaved.store(true, Ordering::SeqCst);
        lock(&self.saver).at = Some(Instant::now() + self.timing.save_delay);
        self.saver_wake.notify_all();
        let settings = self.settings(Clone::clone);
        self.hub.raise(&ToolkitEvent::SettingsChanged(Box::new(settings)));
    }

    fn update_settings(&self, change: impl FnOnce(&mut MachineSettings)) {
        change(lock(&self.store).settings_mut());
        self.settings_updated();
    }

    fn save_settings(&self) {
        self.unsaved.store(false, Ordering::SeqCst);
        lock(&self.store).save();
    }

    fn run_saver(self: Arc<Self>) {
        let mut saver = lock(&self.saver);
        loop {
            if saver.closed {
                return;
            }
            match saver.at {
                None => saver = self.saver_wake.wait(saver).unwrap_or_else(|e| e.into_inner()),
                Some(at) => {
                    let now = Instant::now();
                    if now >= at {
                        saver.at = None;
                        drop(saver);
                        self.save_settings();
                        saver = lock(&self.saver);
                    } else {
                        saver = self
                            .saver_wake
                            .wait_timeout(saver, at - now)
                            .unwrap_or_else(|e| e.into_inner())
                            .0;
                    }
                }
            }
        }
    }

    // --- start -------------------------------------------------------------------------------------------------------

    fn start(self: &Arc<Self>, started: Instant) -> WmiResult<()> {
        let machine = self.platform.machine();
        log::write(&format!(
            "Machine: {} {}, BIOS {}, {}, {}",
            machine.manufacturer, machine.model, machine.bios_version, machine.cpu, machine.gpu
        ));
        lock(&self.status).machine = Some(machine);
        let mut device = self.wait_for_firmware();
        let caps = self.platform.probe(&mut device)?;
        log::write(&format!("Capabilities:\n{}", caps.diagnostics));
        let sensors = self.platform.sensors(&caps);
        let _ = self.sensors.set(sensors.handle());
        let present = caps.firmware_present;
        let access_denied = caps.access_denied;
        lock(&self.status).caps = Arc::new(caps);
        let handed = self.invoke(move |_, hw| {
            hw.device = Some(device);
            hw.sensors = Some(sensors);
            hw.firmware_present = present;
        });
        if handed.wait().is_err() {
            return Ok(()); // stopped meanwhile
        }

        if !present {
            let (state, error) = if access_denied {
                (EngineState::Failed, "The Acer firmware only answers administrators.")
            } else {
                (
                    EngineState::Unsupported,
                    "This PC has no Acer gaming firmware (AcerGamingFunction).",
                )
            };
            {
                let mut status = lock(&self.status);
                status.state = state;
                status.error = Some(error.to_owned());
            }
            log::write(&format!("Engine: {state}. {error}"));
            self.raise_state_changed();
            return Ok(());
        }

        match self.invoke(|inner, hw| inner.start_control(hw)).wait() {
            Ok(result) => result?,
            Err(Stopped) => return Ok(()),
        }
        let weak = Arc::downgrade(self);
        let listening = lock(&self.events).start(Arc::new(move |event| {
            if let Some(inner) = weak.upgrade() {
                inner.on_firmware_event(event);
            }
        }));
        log::write(if listening {
            "Listening to firmware events"
        } else {
            "Firmware events unavailable"
        });
        self.automation_changed();
        lock(&self.status).state = EngineState::Ready;
        log::write(&format!("Engine: ready after {:.1} s", started.elapsed().as_secs_f64()));
        self.raise_state_changed();
        self.wake();

        let inner = Arc::clone(self);
        forget("running the start-up rules".into(), move || {
            inner.run_automation(AutomationTrigger::Startup);
            // Until now the adapter checks wait (no power source yet), so the rules for it run once, here.
            let on_ac = {
                let mut last = lock(&inner.last_on_ac);
                *last = inner.platform.on_ac();
                *last
            };
            if let Some(ac) = on_ac {
                inner.run_automation(if ac {
                    AutomationTrigger::AcConnected
                } else {
                    AutomationTrigger::AcDisconnected
                });
            }
        });
        Ok(())
    }

    /// A connection to the firmware once it answers. Only while Windows is starting (the service starts with it, maybe
    /// before WMI is ready) is it waited for, up to [`Timing::firmware_wait`]; OpenSense checks once.
    fn wait_for_firmware(&self) -> AcerDevice {
        let waited = Instant::now();
        let deadline = if self.platform.uptime() < BOOT_UPTIME {
            waited + self.timing.firmware_wait
        } else {
            waited
        };
        loop {
            // A fresh connection each try: one that found nothing remembers that.
            let mut device = AcerDevice::new(self.platform.transport());
            if !self.platform.settle_lighting() {
                device = device.without_settling();
            }
            let answers = (|| -> WmiResult<bool> {
                Ok(device.is_present()?
                    && (device.get_keyboard_backlight()?.is_some() || device.get_operating_mode()?.is_some()))
            })();
            let failure = match answers {
                Ok(true) => {
                    if waited.elapsed() > Duration::from_secs(1) {
                        log::write(&format!(
                            "Engine: the firmware answered after {:.1} s",
                            waited.elapsed().as_secs_f64()
                        ));
                    }
                    return device;
                }
                Ok(false) => None,
                Err(error) => Some(error),
            };
            if self.stopping.load(Ordering::SeqCst) || Instant::now() >= deadline {
                if let Some(failure) = failure {
                    log::failure(
                        &format!(
                            "Engine: the firmware didn't answer after {:.1} s",
                            waited.elapsed().as_secs_f64()
                        ),
                        &failure,
                    );
                }
                return device;
            }
            thread::sleep(Duration::from_millis(500));
        }
    }

    /// On the control loop, once: read the firmware's state, adopt it on a first start, and send the settings.
    fn start_control(self: &Arc<Self>, hw: &mut Hw) -> WmiResult<()> {
        let caps = self.caps();
        let mode = if caps.operating_modes.is_empty() {
            None
        } else {
            hw.device().get_operating_mode()?
        };
        self.set_power_mode_status(mode);
        let first_run = lock(&self.store).is_first_run();
        if first_run {
            // OpenSense's AdoptFirmwareState: nothing was chosen yet, so what the laptop does now is what was chosen.
            let current = if caps.rgb_keyboard {
                keyboard_controller::read(hw.device())?
            } else {
                None
            };
            {
                let mut store = lock(&self.store);
                let settings = store.settings_mut();
                settings.power_mode = mode;
                settings.settings_version = MachineSettings::CURRENT_VERSION;
                if let Some(current) = current {
                    if settings.keyboard.presets.is_empty() {
                        settings.keyboard.presets.push(current);
                    } else {
                        settings.keyboard.presets[0] = current;
                    }
                    settings.keyboard.active_preset = 1;
                }
                store.save();
            }
            log::write("Engine: first start; the firmware's power mode and lighting are kept as the settings");
        } else {
            let wanted = self.settings(|s| s.power_mode);
            if let Some(wanted) = wanted
                && caps.operating_modes.contains(&wanted)
                && Some(wanted) != mode
            {
                self.apply_power_mode(hw, wanted, false)?;
            }
            self.send_keyboard(hw, "the service started");
        }
        hw.fans.reapply();
        Ok(())
    }

    // --- the control loop (OpenSense's FanControlService) -------------------------------------------------------------

    fn run_loop(self: Arc<Self>) {
        let mut hw = Hw::default();
        while !self.stopping.load(Ordering::SeqCst) {
            loop {
                let Some(work) = lock(&self.queue).work.pop_front() else {
                    break;
                };
                if catch_unwind(AssertUnwindSafe(|| work(&self, &mut hw))).is_err() {
                    log::write("Engine: a call on the control loop failed: panic");
                }
            }
            let now = Instant::now();
            let state = lock(&self.status).state;
            if !self.shutting_down.load(Ordering::SeqCst)
                && state != EngineState::Starting
                && hw.sensors.is_some()
                && hw
                    .last_sample
                    .is_none_or(|last| now.saturating_duration_since(last) >= self.timing.interval * 4 / 5)
            {
                hw.last_sample = Some(now);
                match catch_unwind(AssertUnwindSafe(|| self.tick(&mut hw, now))) {
                    Ok(Ok(())) => {}
                    Ok(Err(error)) => log::failure("Control loop: a tick failed", &error),
                    Err(_) => log::write("Control loop: a tick failed: panic"),
                }
            }
            let mut queue = lock(&self.queue);
            if !queue.signaled && queue.work.is_empty() {
                queue = self
                    .wake
                    .wait_timeout_while(queue, self.timing.interval, |q| !q.signaled && q.work.is_empty())
                    .unwrap_or_else(|e| e.into_inner())
                    .0;
            }
            queue.signaled = false;
        }
        {
            let mut queue = lock(&self.queue);
            queue.closed = true;
            queue.work.clear(); // their callers hear the engine stopped
        }
        if let Some(sensors) = hw.sensors.as_mut() {
            sensors.dispose();
        }
        drop(hw);
        *lock(&self.loop_done.0) = true;
        self.loop_done.1.notify_all();
    }

    fn tick(self: &Arc<Self>, hw: &mut Hw, now: Instant) -> WmiResult<()> {
        let ready = self.ready();
        let shutting_down = self.shutting_down.load(Ordering::SeqCst);
        if let Some(device) = hw.device.as_ref()
            && should_reconnect(
                ready,
                shutting_down,
                device.consecutive_failures(),
                now,
                hw.last_reconnect,
            )
        {
            hw.last_reconnect = Some(now);
            self.reconnect(hw);
        }
        if ready && self.take_reapply(now) {
            self.reapply_all(hw)?;
        }

        let (use_pawnio, use_nvidia) = self.settings(|s| (s.use_pawn_io, s.use_nvidia_sensors));
        let device = if hw.firmware_present { hw.device.as_mut() } else { None };
        let snapshot = match hw.sensors.as_mut() {
            Some(sensors) => sensors.sample(device, use_pawnio, use_nvidia),
            None => return Ok(()),
        };
        if ready {
            // First, so a failing fan or GPU call can't stop the adapter check (issue #1).
            self.check_power_source();
            if self.caps().fan_control {
                let fans = self.settings(|s| s.fans.clone());
                let mode = self.power_mode();
                let device = hw.device.as_mut().expect("the engine hasn't started");
                let outcome = hw.fans.tick(device, &fans, &snapshot, mode, now)?;
                if outcome.failsafe_tripped {
                    self.notify(
                        NotificationKind::Warning,
                        "Fans back on Auto",
                        Some("No CPU temperature to steer them by"),
                    );
                }
            }
            self.sync_gpu_clocks(hw, &snapshot);
        }

        let telemetry = {
            let on_ac = *lock(&self.last_on_ac);
            let mut status = lock(&self.status);
            let telemetry = Telemetry {
                sensors: snapshot,
                power_mode: status.power_mode,
                anti_throttle: hw.fans.anti_throttle_active(),
                cpu_boost: hw.fans.current_boost(FanId::Cpu),
                gpu_boost: hw.fans.current_boost(FanId::Gpu),
                quiet_lock: hw.fans.quiet_lock(),
                failsafe: hw.fans.failsafe(),
                on_ac,
                applied_gpu_clocks: status.applied_clocks,
                gpu_clocks_unsupported: self.sensors.get().is_some_and(|s| s.gpu_clocks_unsupported()),
            };
            status.latest = Some(telemetry.clone());
            telemetry
        };
        self.hub.raise(&ToolkitEvent::TelemetryUpdated(Box::new(telemetry)));
        Ok(())
    }

    fn take_reapply(&self, now: Instant) -> bool {
        let mut at = lock(&self.reapply_at);
        let before = at.len();
        at.retain(|at| *at > now);
        at.len() < before
    }

    /// Sends the full state again after each delay (after waking, when Acer's agent may overwrite it).
    fn reapply_after(&self, delays: &[Duration]) {
        let now = Instant::now();
        lock(&self.reapply_at).extend(delays.iter().map(|d| now + *d));
        self.wake();
    }

    /// The power mode and the fans, sent again whatever the firmware says.
    fn reapply_all(self: &Arc<Self>, hw: &mut Hw) -> WmiResult<()> {
        let caps = self.caps();
        let wanted = self.settings(|s| s.power_mode);
        if let Some(wanted) = wanted
            && caps.operating_modes.contains(&wanted)
        {
            let actual = hw.device().get_operating_mode()?;
            if actual != Some(wanted) {
                log::write(&format!(
                    "Power mode: {} after waking or a plug-in; setting {wanted} again",
                    actual.map_or("unknown".to_owned(), |a| a.to_string())
                ));
                self.apply_power_mode(hw, wanted, false)?;
            }
        }
        hw.fans.reapply();
        Ok(())
    }

    /// On the control loop, when WMI calls keep failing (WMI restarted, a cached instance went stale): the transport
    /// drops its instances and its connection, and the power mode, fans and keyboard are sent again.
    fn reconnect(self: &Arc<Self>, hw: &mut Hw) {
        let device = hw.device();
        log::write(&format!(
            "Engine: {} firmware calls failed in a row; connecting to WMI again",
            device.consecutive_failures()
        ));
        device.transport().reset();
        let resent = (|| -> WmiResult<()> {
            if !hw.device().is_present()? {
                log::write("Engine: the firmware's WMI class is missing after connecting again");
            }
            // Each step checks again: the engine may start stopping meanwhile (see should_reconnect).
            if !self.shutting_down.load(Ordering::SeqCst) {
                self.reapply_all(hw)?;
            }
            if !self.shutting_down.load(Ordering::SeqCst) {
                self.send_keyboard(hw, "the firmware connection was made again");
            }
            Ok(())
        })();
        if let Err(error) = resent {
            log::failure("Engine: sending the settings again failed", &error);
        }
        log::write(&if hw.device().consecutive_failures() == 0 {
            "Engine: the firmware answers again".to_owned()
        } else {
            format!(
                "Engine: the firmware still fails; trying again in {} s if it goes on",
                RECONNECT_INTERVAL.as_secs()
            )
        });
    }

    fn wake(&self) {
        lock(&self.queue).signaled = true;
        self.wake.notify_all();
    }

    /// Runs `work` on the control loop. Never called from the loop itself, which would wait for itself.
    fn invoke<T: Send + 'static>(&self, work: impl FnOnce(&Arc<Inner>, &mut Hw) -> T + Send + 'static) -> Pending<T> {
        if self.loop_id.get() == Some(&thread::current().id()) {
            log::write("Engine: work for the control loop was sent from the loop itself; dropped");
            return Pending(None);
        }
        let (sender, receiver) = mpsc::sync_channel(1);
        {
            let mut queue = lock(&self.queue);
            if queue.closed {
                return Pending(None);
            }
            queue.work.push_back(Box::new(move |inner, hw| {
                let _ = sender.send(work(inner, hw));
            }));
            queue.signaled = true;
        }
        self.wake.notify_all();
        Pending(Some(receiver))
    }

    /// A firmware read on the control loop: `None` when the engine isn't ready or the firmware fails.
    fn read<T: Send + 'static>(
        &self,
        read: impl FnOnce(&mut AcerDevice) -> WmiResult<Option<T>> + Send + 'static,
    ) -> Option<T> {
        if !self.ready() {
            return None;
        }
        match self.invoke(move |_, hw| read(hw.device())).wait() {
            Ok(Ok(value)) => value,
            Ok(Err(error)) => {
                log::failure("Firmware read failed", &error);
                None
            }
            Err(Stopped) => None,
        }
    }

    /// A firmware change on the control loop: nothing when the engine isn't ready; a failure is logged.
    fn run(&self, work: impl FnOnce(&Arc<Inner>, &mut Hw) -> WmiResult<()> + Send + 'static) {
        if !self.ready() {
            return;
        }
        if let Ok(Err(error)) = self.invoke(work).wait() {
            log::failure("Firmware call failed", &error);
        }
    }

    fn change(&self, change: impl FnOnce(&mut AcerDevice) -> WmiResult<bool> + Send + 'static) -> bool {
        if !self.ready() {
            return false;
        }
        match self.invoke(move |_, hw| change(hw.device())).wait() {
            Ok(Ok(done)) => done,
            Ok(Err(error)) => {
                log::failure("Firmware call failed", &error);
                false
            }
            Err(Stopped) => false,
        }
    }

    // --- settings ----------------------------------------------------------------------------------------------------

    /// Settings from an app, made safe to run: values in range, and what only the engine knows kept as it is: the
    /// driver's clock limits, which bound the offsets sent to the GPU, and the bookkeeping.
    fn accept(settings: &mut MachineSettings, old: &MachineSettings) {
        settings.normalize();
        settings.gpu_overclock.limits = old.gpu_overclock.limits;
        settings.settings_version = MachineSettings::CURRENT_VERSION;
        settings.imported = old.imported;
    }

    /// What a new set of settings changes: the fans, the rules' watcher, the GPU clocks.
    fn settings_replaced(self: &Arc<Self>, hw: &mut Hw, old: &MachineSettings) {
        let (fans, automation, clocks) = self.settings(|s| {
            (
                old.fans != s.fans,
                old.automation_enabled != s.automation_enabled || old.automation != s.automation,
                old.gpu_overclock != s.gpu_overclock,
            )
        });
        if fans {
            hw.fans.reapply();
            self.wake();
        }
        if automation {
            self.automation_changed();
        }
        if clocks {
            hw.refused_clocks = None;
        }
    }

    fn set_settings(self: &Arc<Self>, hw: &mut Hw, mut settings: MachineSettings) {
        let old = self.settings(Clone::clone);
        Self::accept(&mut settings, &old);
        lock(&self.store).replace(settings);
        self.settings_replaced(hw, &old);
        self.settings_updated();
    }

    fn import_settings(self: &Arc<Self>, hw: &mut Hw, mut settings: MachineSettings) -> WmiResult<bool> {
        if self.settings(|s| s.imported) {
            return Ok(false);
        }
        settings.migrate();
        let old = self.settings(Clone::clone);
        Self::accept(&mut settings, &old);
        settings.imported = true;
        let mode = settings.power_mode;
        lock(&self.store).replace(settings);
        log::write("Engine: the settings 1.0 kept in the user's folder were brought over");
        self.settings_replaced(hw, &old);
        if self.ready() {
            if let Some(mode) = mode
                && self.caps().operating_modes.contains(&mode)
                && Some(mode) != self.power_mode()
            {
                self.apply_power_mode(hw, mode, false)?;
            }
            self.send_keyboard(hw, "the settings were brought over");
            hw.fans.reapply();
        }
        self.settings_updated();
        self.raise_state_changed();
        Ok(true)
    }

    fn reset_settings(self: &Arc<Self>, hw: &mut Hw) {
        let old = self.settings(Clone::clone);
        lock(&self.store).replace(MachineSettings {
            settings_version: MachineSettings::CURRENT_VERSION,
            imported: true,
            ..MachineSettings::default()
        });
        self.settings_replaced(hw, &old);
        hw.fans.reapply();
        self.settings_updated();
    }

    // --- power mode --------------------------------------------------------------------------------------------------

    fn read_power_mode(&self) -> Option<OperatingMode> {
        if self.caps().operating_modes.is_empty() {
            return self.power_mode();
        }
        self.read(|d| d.get_operating_mode()).or_else(|| self.power_mode())
    }

    fn set_power_mode(&self, mode: OperatingMode) {
        if !self.caps().operating_modes.contains(&mode) {
            log::write(&format!("Power mode {mode} isn't one this laptop has; ignored"));
            return;
        }
        self.run(move |inner, hw| {
            inner.apply_power_mode(hw, mode, true)?;
            inner.update_settings(|s| s.power_mode = Some(mode));
            Ok(())
        });
        self.raise_state_changed();
    }

    fn apply_power_mode(self: &Arc<Self>, hw: &mut Hw, mode: OperatingMode, notify: bool) -> WmiResult<()> {
        if !hw.device().set_operating_mode(mode)? {
            log::write(&format!("Power mode {mode} refused by the firmware"));
            if notify {
                self.notify(
                    NotificationKind::Warning,
                    "Power mode",
                    Some(&format!("The firmware refused {mode}")),
                );
            }
            return Ok(());
        }
        self.set_power_mode_status(Some(mode));
        log::write(&format!("Power mode: {mode}"));
        // The firmware puts the fans back to Auto when the mode changes, and on a plug-in it may switch the mode itself
        // a moment later (issue #2): the fans go out again at the next tick, and both are checked shortly.
        hw.fans.reapply();
        self.wake();
        let check = self.power_mode_check.fetch_add(1, Ordering::SeqCst) + 1;
        let inner = Arc::clone(self);
        forget("checking the power mode again".into(), move || {
            inner.check_power_mode_later(mode, check)
        });

        let (sync, plan) = self.settings(|s| (s.sync_windows_power_mode, s.power_plan_for_mode.get(mode).copied()));
        if sync {
            self.platform.set_windows_power_mode(match mode {
                OperatingMode::Quiet => WindowsPowerMode::BestPowerEfficiency,
                OperatingMode::Balanced => WindowsPowerMode::Balanced,
                _ => WindowsPowerMode::BestPerformance,
            });
        }
        if let Some(plan) = plan
            && plan.0 != 0
        {
            self.platform.activate_plan(plan);
        }
        if notify {
            self.notify(NotificationKind::PowerMode, mode.to_string(), Some("Power mode"));
        }
        Ok(())
    }

    /// A moment after a mode change (unless another came since): the mode is still the one set, and the fans too.
    fn check_power_mode_later(self: &Arc<Self>, mode: OperatingMode, check: u64) {
        thread::sleep(self.timing.mode_check);
        if check != self.power_mode_check.load(Ordering::SeqCst) {
            return;
        }
        let changed = Arc::new(AtomicBool::new(false));
        let set = Arc::clone(&changed);
        self.run(move |inner, hw| {
            if check != inner.power_mode_check.load(Ordering::SeqCst) {
                return Ok(());
            }
            if let Some(actual) = hw.device().get_operating_mode()?
                && actual != mode
            {
                log::write(&format!(
                    "Power mode: the firmware switched to {actual} after {mode}; setting {mode} again"
                ));
                if !hw.device().set_operating_mode(mode)? {
                    log::write(&format!("Power mode {mode} refused by the firmware"));
                    inner.set_power_mode_status(Some(actual));
                }
                set.store(true, Ordering::SeqCst);
            }
            hw.fans.reapply();
            Ok(())
        });
        if changed.load(Ordering::SeqCst) {
            self.raise_state_changed();
        }
    }

    /// The Mode key: the next mode of the cycle.
    fn cycle_power_mode(&self) {
        let caps = self.caps();
        let mut cycle: Vec<OperatingMode> = self.settings(|s| {
            s.mode_key_cycle
                .iter()
                .copied()
                .filter(|m| caps.operating_modes.contains(m))
                .collect()
        });
        if cycle.is_empty() {
            cycle = caps.operating_modes.clone();
        }
        if cycle.is_empty() {
            return;
        }
        let next = match self
            .power_mode()
            .and_then(|current| cycle.iter().position(|m| *m == current))
        {
            Some(index) => (index + 1) % cycle.len(),
            None => 0,
        };
        self.set_power_mode(cycle[next]);
    }

    // --- fans ------------------------------------------------------------------------------------------------------

    fn set_fan_mode(&self, mode: FanMode, notify: bool) {
        let _ = self
            .invoke(move |inner, hw| {
                inner.update_settings(|s| s.fans.mode = mode);
                hw.fans.reapply();
                inner.wake();
            })
            .wait();
        if notify {
            self.notify(NotificationKind::Fans, format!("Fans: {mode}"), None);
        }
        self.raise_state_changed();
    }

    // --- keyboard ----------------------------------------------------------------------------------------------------

    fn apply_keyboard_preset(&self, preset: i32, notify: bool) {
        self.run(move |inner, hw| inner.apply_keyboard_preset_on(hw, preset));
        if notify {
            let active = self.settings(|s| s.keyboard.active_preset);
            self.notify(
                NotificationKind::Keyboard,
                if active == 0 {
                    "Keyboard backlight off".to_owned()
                } else {
                    format!("Keyboard preset {active}")
                },
                None,
            );
        }
    }

    fn apply_keyboard_preset_on(&self, hw: &mut Hw, preset: i32) -> WmiResult<()> {
        let keyboard = self.settings(|s| s.keyboard.clone());
        let preset = if preset <= 0 || preset as usize > keyboard.presets.len() {
            0
        } else {
            preset
        };
        keyboard_controller::apply(hw.device(), &wanted(&keyboard, preset))?;
        self.update_settings(|s| s.keyboard.active_preset = preset);
        Ok(())
    }

    /// What OpenSense's engine does for the keyboard when it starts, and after waking: the keyboard settings it keeps
    /// (backlight auto-off, Windows key) are sent again as they are, the lighting is read, and the preset is sent once.
    fn send_keyboard(&self, hw: &mut Hw, reason: &str) {
        let caps = self.caps();
        let keyboard = self.settings(|s| s.keyboard.clone());
        if !caps.rgb_keyboard || !keyboard.apply_on_startup {
            return;
        }
        let preset = keyboard.active_preset;
        log::write(&format!(
            "Keyboard: {reason}; sending the keyboard settings and {}",
            if preset >= 1 && preset as usize <= keyboard.presets.len() {
                format!("preset {preset}")
            } else {
                "backlight off".to_owned()
            }
        ));
        let device = hw.device();
        let sent = (|| -> WmiResult<()> {
            if caps.backlight_auto_off
                && let Some((brightness, timeout)) = device.get_backlight_timeout()?
                && !device.set_backlight_timeout(
                    brightness,
                    if timeout > 0 {
                        keyboard_protocol::AUTO_OFF_SECONDS
                    } else {
                        0
                    },
                )?
            {
                log::write("Keyboard: the backlight auto-off was refused");
            }
            if caps.windows_key_lock
                && let Some(profile) = device.get_gaming_profile()?
                && let Some(windows_key) = keyboard_protocol::windows_key_value(profile)
                && !device.set_windows_key_enabled(windows_key)?
            {
                log::write("Keyboard: the Windows key setting was refused");
            }
            keyboard_controller::read(device)?;
            keyboard_controller::apply(device, &wanted(&keyboard, preset))?;
            Ok(())
        })();
        if let Err(error) = sent {
            log::failure("Keyboard: sending the settings failed", &error);
        }
    }

    fn get_profile(&self) -> KeyboardProfile {
        self.read(|d| {
            Ok(d.get_gaming_profile()?.map(|p| KeyboardProfile {
                win_key_enabled: keyboard_protocol::windows_key_value(p),
                overdrive: keyboard_protocol::lcd_overdrive_supported(p)
                    .then(|| keyboard_protocol::lcd_overdrive_value(p)),
            }))
        })
        .unwrap_or_default()
    }

    fn set_lcd_overdrive(&self, on: bool) {
        if self.change(move |d| d.set_lcd_overdrive(on)) {
            self.notify(
                NotificationKind::Display,
                if on { "Overdrive on" } else { "Overdrive off" },
                None,
            );
        }
    }

    fn set_cool_boost(&self, on: bool) {
        self.run(move |_, hw| {
            if hw.device().set_cool_boost(on)? {
                log::write(&format!("CoolBoost: {}", cs(on)));
            }
            Ok(())
        });
    }

    fn set_charge_limit(&self, on: bool) -> bool {
        let ok = self.change(move |d| d.set_battery_function(BatteryFunction::HealthMode, on));
        if ok {
            self.notify(
                NotificationKind::Battery,
                if on { "Charge limit on" } else { "Charge limit off" },
                Some(if on {
                    "Charging stops at 80%"
                } else {
                    "Charging to 100%"
                }),
            );
        }
        ok
    }

    // --- GPU overclock (OpenSense's clock offsets for each mode) -----------------------------------------------------

    /// The offsets for the power mode in force, or none while the overclock is off.
    fn wanted_gpu_clocks(&self) -> ClockOffsets {
        let mode = self.power_mode().unwrap_or(OperatingMode::Balanced);
        self.settings(|s| {
            if s.gpu_overclock.enabled {
                s.gpu_overclock.modes.get(mode).copied().unwrap_or(ClockOffsets::NONE)
            } else {
                ClockOffsets::NONE
            }
        })
    }

    /// Every tick: once the GPU is awake, the offsets for the mode in force go into the driver. With the overclock off,
    /// nothing is touched unless Acer Toolkit set offsets before, which are then put back to 0.
    fn sync_gpu_clocks(&self, hw: &mut Hw, snapshot: &SensorSnapshot) {
        if snapshot.gpu_powered_on == Some(false) {
            return;
        }
        let Some(sensors) = self.sensors.get() else {
            return;
        };
        let mut wanted = self.wanted_gpu_clocks();
        let applied = lock(&self.status).applied_clocks;
        let (enabled, limits) = self.settings(|s| (s.gpu_overclock.enabled, s.gpu_overclock.limits));
        if !enabled && applied.is_none_or(ClockOffsets::is_none) {
            return;
        }
        if let Some(limits) = limits {
            wanted = limits.clamp(wanted); // before comparing: the applied offsets are clamped
        }
        if applied == Some(wanted) || hw.refused_clocks == Some(wanted) {
            return;
        }
        match sensors.set_gpu_clocks(wanted, false) {
            None => {} // asleep, or no offsets in this driver
            Some(true) => {
                lock(&self.status).applied_clocks = Some(wanted);
                hw.refused_clocks = None;
                log::write(&format!(
                    "GPU clock offsets: core {} MHz, memory {} MHz",
                    signed(wanted.core_mhz),
                    signed(wanted.memory_mhz)
                ));
            }
            Some(false) => {
                hw.refused_clocks = Some(wanted);
                log::write("GPU clock offsets refused by the driver");
                self.notify(
                    NotificationKind::Warning,
                    "GPU overclock",
                    Some("The NVIDIA driver refused the clock offsets."),
                );
            }
        }
    }

    /// Reads the driver's offsets and limits, waking the GPU if needed, and remembers the limits.
    fn read_gpu_clocks(&self) -> Option<GpuClockReading> {
        let reading = self.sensors.get()?.read_gpu_clocks(true)?;
        let limits = reading.limits;
        let _ = self
            .invoke(move |inner, _| inner.update_settings(|s| s.gpu_overclock.limits = Some(limits)))
            .wait();
        Some(reading)
    }

    fn reset_gpu_clocks(&self) {
        let applied = lock(&self.status).applied_clocks;
        if applied.is_some_and(|a| !a.is_none()) {
            if let Some(sensors) = self.sensors.get() {
                sensors.set_gpu_clocks(ClockOffsets::NONE, true);
            }
            log::write("GPU clock offsets put back to 0");
        }
    }

    // --- boot logo (OpenSense's "Change logo") -----------------------------------------------------------------------

    /// The firmware shows a picture from `\EFI\OEM` at power-on (SMBIOS record or BIOS setup switch).
    fn boot_logo_supported(&self) -> bool {
        let caps = self.caps();
        caps.custom_boot_logo_record || caps.custom_boot_logo_switch
    }

    /// The EFI system partition's `\EFI\OEM` folder, found on first use.
    fn open_boot_logo<'a>(&self, slot: &'a mut BootLogoSlot) -> Option<&'a dyn BootLogoStore> {
        if !slot.opened {
            slot.opened = true;
            slot.store = self.platform.boot_logo_store();
        }
        slot.store.as_deref()
    }

    fn get_boot_logo(&self) -> BootLogoState {
        if !self.boot_logo_supported() {
            return BootLogoState::NONE;
        }
        let mut slot = lock(&self.boot_logo);
        let screen = self.platform.screen();
        let none = BootLogoState {
            screen,
            ..BootLogoState::NONE
        };
        let Some(store) = self.open_boot_logo(&mut slot) else {
            return none;
        };
        match store.read() {
            Ok(Some((format, image))) => BootLogoState {
                custom: true,
                format: Some(format),
                image,
                screen,
            },
            Ok(None) => none,
            Err(error) => {
                log::failure("Could not read the boot logo", &error);
                none
            }
        }
    }

    /// Puts `image` in `\EFI\OEM`, and turns the BIOS setup's switch for it on, so the next power-on shows it.
    fn set_boot_logo(&self, image: Vec<u8>) -> BootLogoResult {
        if !self.boot_logo_supported() || !self.ready() {
            return BootLogoResult::Unsupported;
        }
        if image.len() as u64 > MAX_BYTES {
            return BootLogoResult::FileTooLarge;
        }
        let result = {
            let mut slot = lock(&self.boot_logo);
            match self.open_boot_logo(&mut slot) {
                None => BootLogoResult::Unsupported,
                Some(store) => {
                    let screen = self.platform.screen();
                    match image::check(&image, screen) {
                        (BootLogoProblem::None, Some(parsed)) => match screen {
                            None => BootLogoResult::ScreenUnknown,
                            Some(_) => store.write(&parsed, &image),
                        },
                        (BootLogoProblem::FileTooLarge, _) => BootLogoResult::FileTooLarge,
                        (BootLogoProblem::TooManyPixels, _) => BootLogoResult::TooManyPixels,
                        (BootLogoProblem::ColorDepth, _) => BootLogoResult::ColorDepth,
                        (BootLogoProblem::NotBaseline, _) => BootLogoResult::NotBaseline,
                        _ => BootLogoResult::NotGifOrJpeg,
                    }
                }
            }
        };
        log::write(&format!("Boot logo of {} bytes: {result}", image.len()));
        if result == BootLogoResult::Done && self.caps().custom_boot_logo_switch {
            // The BIOS setup's switch: on by default, but the picture stays hidden while it is off.
            let shown = self.change(|d| Ok(d.get_custom_boot_logo()? != Some(false) || d.set_custom_boot_logo(true)?));
            log::write(&format!("The firmware shows the custom boot logo: {}", cs(shown)));
        }
        result
    }

    /// Removes the custom picture, so Acer's logo shows again.
    fn restore_boot_logo(&self) -> bool {
        if !self.boot_logo_supported() || !self.ready() {
            return false;
        }
        let mut slot = lock(&self.boot_logo);
        let ok = self.open_boot_logo(&mut slot).is_some_and(|store| store.restore());
        log::write(&format!("Boot logo restored to Acer's: {}", cs(ok)));
        ok
    }

    // --- the firmware's events, the adapter, processes ---------------------------------------------------------------

    fn on_firmware_event(self: &Arc<Self>, event: FirmwareEvent) {
        log::write(&format!("Firmware event: {event}"));
        if event.mode_key_pressed()
            && self.settings(|s| s.mode_key_cycles_power_mode)
            && !self.caps().operating_modes.is_empty()
        {
            let inner = Arc::clone(self);
            forget("the Mode key".into(), move || inner.cycle_power_mode());
        }
    }

    /// Runs the "Plugged in" or "On battery" rules when the adapter comes or goes, and sends the power mode and fans
    /// again shortly after. Checked every tick, because Windows' event can come before the plug state changes and then
    /// not come again (issue #1).
    fn check_power_source(self: &Arc<Self>) {
        let ac = {
            let mut last = lock(&self.last_on_ac);
            let Some(previous) = *last else {
                return; // start-up hasn't run the power source's rules yet
            };
            match self.platform.on_ac() {
                Some(now) if now != previous => {
                    *last = Some(now);
                    now
                }
                _ => return,
            }
        };
        log::write(if ac { "Adapter plugged in" } else { "On battery" });
        self.reapply_after(&self.timing.plug_reapply);
        let inner = Arc::clone(self);
        let what = if ac {
            "running the Plugged in rules"
        } else {
            "running the On battery rules"
        };
        forget(what.into(), move || {
            inner.run_automation(if ac {
                AutomationTrigger::AcConnected
            } else {
                AutomationTrigger::AcDisconnected
            })
        });
    }

    /// The automation rules changed: (re)start the process watcher if a rule needs it.
    fn automation_changed(self: &Arc<Self>) {
        let mut processes = lock(&self.processes);
        processes.stop();
        let state = lock(&self.status).state;
        if state != EngineState::Ready && state != EngineState::Starting {
            return;
        }
        let needed = self.settings(|s| {
            s.automation_enabled
                && s.automation.iter().any(|r| {
                    r.enabled
                        && matches!(
                            r.trigger,
                            Defined::Is(AutomationTrigger::AppStarted | AutomationTrigger::AppClosed)
                        )
                })
        });
        if needed {
            let weak: Weak<Inner> = Arc::downgrade(self);
            processes.start(Arc::new(move |name, started| {
                if let Some(inner) = weak.upgrade() {
                    inner.on_process_changed(name, started);
                }
            }));
        }
    }

    fn on_process_changed(self: &Arc<Self>, name: &str, started: bool) {
        let trigger = if started {
            AutomationTrigger::AppStarted
        } else {
            AutomationTrigger::AppClosed
        };
        let wanted = process_name(name);
        let rules: Vec<AutomationRule> = self.settings(|s| {
            s.automation
                .iter()
                .filter(|r| {
                    r.enabled
                        && r.trigger == Defined::Is(trigger)
                        && r.processes
                            .iter()
                            .any(|p| process_name(p).eq_ignore_ascii_case(&wanted))
                })
                .cloned()
                .collect()
        });
        if !rules.is_empty() {
            let inner = Arc::clone(self);
            forget(format!("running the rules for {name}"), move || inner.run_rules(&rules));
        }
    }

    fn run_automation(&self, trigger: AutomationTrigger) {
        let rules: Vec<AutomationRule> = self.settings(|s| {
            if !s.automation_enabled {
                return Vec::new();
            }
            s.automation
                .iter()
                .filter(|r| r.enabled && r.trigger == Defined::Is(trigger))
                .cloned()
                .collect()
        });
        if !rules.is_empty() {
            self.run_rules(&rules);
        }
    }

    fn run_rules(&self, rules: &[AutomationRule]) {
        if !self.settings(|s| s.automation_enabled) {
            return;
        }
        for rule in rules {
            self.apply_rule(rule);
        }
        self.raise_state_changed();
    }

    fn apply_rule(&self, rule: &AutomationRule) {
        log::write(&format!("Automation: {} ({})", rule.name, rule.trigger));
        let caps = self.caps();
        if let Some(mode) = rule.power_mode
            && caps.operating_modes.contains(&mode)
        {
            self.set_power_mode(mode);
        }
        if let Some(fan) = rule.fan_mode
            && caps.fan_control
        {
            self.set_fan_mode(fan, false);
        }
        if let Some(cool) = rule.cool_boost
            && caps.cool_boost
        {
            self.set_cool_boost(cool);
        }
        if let Some(preset) = rule.keyboard_preset
            && caps.rgb_keyboard
        {
            self.apply_keyboard_preset(preset, false);
        }
        if let Some(overdrive) = rule.lcd_overdrive
            && caps.lcd_overdrive
        {
            self.set_lcd_overdrive(overdrive);
        }
        if let Some(limit) = rule.charge_limit
            && caps.battery_charge_limit
        {
            self.set_charge_limit(limit);
        }
        if let Some(refresh_rate) = rule.refresh_rate {
            // The screen belongs to the signed-in session.
            self.hub
                .raise(&ToolkitEvent::SessionActionRequested(SessionAction { refresh_rate }));
        }
        if let Some(plan) = rule.power_plan
            && plan.0 != 0
        {
            self.platform.activate_plan(plan);
        }
    }

    // --- stop --------------------------------------------------------------------------------------------------------

    fn dispose(self: &Arc<Self>) {
        if self.disposed.swap(true, Ordering::SeqCst) {
            return;
        }
        let stopwatch = Instant::now();
        self.shutting_down.store(true, Ordering::SeqCst); // no more ticks: a tick could set the fans again

        if self.ready() {
            if self.caps().fan_control {
                self.on_loop_for_stop("handing the fans back", Duration::from_secs(4), |_, hw| {
                    let Hw { device, fans, .. } = hw;
                    match device.as_mut() {
                        Some(device) => fans.release(device),
                        None => Ok(()),
                    }
                });
            }
            self.on_loop_for_stop(
                "putting the GPU clock offsets back",
                Duration::from_secs(3),
                |inner, _| {
                    inner.reset_gpu_clocks();
                    Ok(())
                },
            );
        }
        self.save_settings();

        lock(&self.events).stop();
        lock(&self.processes).stop();
        self.stopping.store(true, Ordering::SeqCst);
        self.wake();
        let (done, ended) = &self.loop_done;
        let finished = *ended
            .wait_timeout_while(lock(done), Duration::from_secs(3), |done| !*done)
            .unwrap_or_else(|e| e.into_inner())
            .0;
        if finished && let Some(handle) = lock(&self.loop_thread).take() {
            let _ = handle.join();
        }
        {
            lock(&self.saver).closed = true;
            self.saver_wake.notify_all();
        }
        if let Some(handle) = lock(&self.saver_thread).take() {
            let _ = handle.join();
        }
        if self.unsaved.load(Ordering::SeqCst) {
            self.save_settings(); // changed by work the loop ran after the save above
        }
        log::write(&format!("Engine: stopped after {} ms", stopwatch.elapsed().as_millis()));
    }

    /// Runs one step of the stop on the control loop; a timeout or failure is logged and the stop goes on.
    fn on_loop_for_stop(
        &self,
        what: &str,
        limit: Duration,
        work: impl FnOnce(&Arc<Inner>, &mut Hw) -> WmiResult<()> + Send + 'static,
    ) {
        match self.invoke(work).wait_for(limit) {
            Waited::Done(Ok(())) | Waited::Stopped => {}
            Waited::Done(Err(error)) => log::failure(&format!("Engine: {what} failed"), &error),
            Waited::TimedOut => log::write(&format!("Engine: {what} took over {} s; going on", limit.as_secs())),
        }
    }
}

/// The preset, or the active one at brightness 0 for "Off" (0).
fn wanted(keyboard: &KeyboardSettings, preset: i32) -> KeyboardLighting {
    let presets = &keyboard.presets;
    if preset >= 1 && preset as usize <= presets.len() {
        return presets[preset as usize - 1].clone();
    }
    let mut off = if presets.is_empty() {
        KeyboardLighting::default()
    } else {
        presets[keyboard.active_preset.clamp(1, presets.len() as i32) as usize - 1].clone()
    };
    off.brightness = 0;
    off
}

/// C#'s `Path.GetFileNameWithoutExtension(process.Trim().Trim('"'))`.
pub fn process_name(process: &str) -> String {
    let trimmed = process.trim().trim_matches('"');
    let file = trimmed.rsplit(['\\', '/']).next().unwrap_or(trimmed);
    match file.rfind('.') {
        Some(dot) => file[..dot].to_owned(),
        None => file.to_owned(),
    }
}

fn stopped<T>(result: Result<T, Stopped>) -> ServiceResult<T> {
    result.map_err(|_| ServiceError("The engine has stopped".into()))
}

impl ToolkitService for Engine {
    fn get_snapshot(&self) -> ServiceResult<EngineSnapshot> {
        Ok(self.0.snapshot(true))
    }

    fn set_settings(&self, settings: MachineSettings) -> ServiceResult<()> {
        stopped(self.0.invoke(move |inner, hw| inner.set_settings(hw, settings)).wait())
    }

    fn import_settings(&self, settings: MachineSettings) -> ServiceResult<bool> {
        stopped(
            self.0
                .invoke(move |inner, hw| inner.import_settings(hw, settings))
                .wait(),
        )?
        .map_err(|error| ServiceError(error.to_string()))
    }

    fn reset_settings(&self) -> ServiceResult<()> {
        stopped(self.0.invoke(|inner, hw| inner.reset_settings(hw)).wait())
    }

    fn read_power_mode(&self) -> ServiceResult<Option<OperatingMode>> {
        Ok(self.0.read_power_mode())
    }

    fn set_power_mode(&self, mode: OperatingMode) -> ServiceResult<()> {
        self.0.set_power_mode(mode);
        Ok(())
    }

    fn cycle_power_mode(&self) -> ServiceResult<()> {
        self.0.cycle_power_mode();
        Ok(())
    }

    fn set_fan_mode(&self, mode: FanMode, notify: bool) -> ServiceResult<()> {
        self.0.set_fan_mode(mode, notify);
        Ok(())
    }

    fn get_cool_boost(&self) -> ServiceResult<Option<bool>> {
        Ok(self.0.read(|d| d.get_cool_boost()))
    }

    fn set_cool_boost(&self, on: bool) -> ServiceResult<()> {
        self.0.set_cool_boost(on);
        Ok(())
    }

    fn apply_keyboard_preset(&self, preset: i32, notify: bool) -> ServiceResult<()> {
        self.0.apply_keyboard_preset(preset, notify);
        Ok(())
    }

    fn preview_lighting(&self, mut lighting: KeyboardLighting) -> ServiceResult<bool> {
        lighting.normalize();
        Ok(self.0.change(move |d| keyboard_controller::apply(d, &lighting)))
    }

    fn read_lighting(&self) -> ServiceResult<Option<KeyboardLighting>> {
        Ok(self.0.read(keyboard_controller::read))
    }

    fn get_profile(&self) -> ServiceResult<KeyboardProfile> {
        Ok(self.0.get_profile())
    }

    fn set_windows_key_enabled(&self, enabled: bool) -> ServiceResult<()> {
        if self.0.change(move |d| d.set_windows_key_enabled(enabled)) {
            self.0.notify(
                NotificationKind::Keyboard,
                if enabled {
                    "Windows key unlocked"
                } else {
                    "Windows key locked"
                },
                None,
            );
        }
        Ok(())
    }

    fn set_lcd_overdrive(&self, on: bool) -> ServiceResult<()> {
        self.0.set_lcd_overdrive(on);
        Ok(())
    }

    fn get_backlight_auto_off(&self) -> ServiceResult<Option<bool>> {
        Ok(self
            .0
            .read(|d| Ok(d.get_backlight_timeout()?.map(|(_, timeout)| timeout > 0))))
    }

    fn set_backlight_auto_off(&self, on: bool) -> ServiceResult<()> {
        self.0.run(move |_, hw| {
            let device = hw.device();
            let brightness = device
                .get_backlight_timeout()?
                .map_or(100, |(brightness, _)| brightness);
            device.set_backlight_timeout(brightness, if on { keyboard_protocol::AUTO_OFF_SECONDS } else { 0 })?;
            Ok(())
        });
        Ok(())
    }

    fn get_battery_health(&self) -> ServiceResult<Option<BatteryHealthStatus>> {
        Ok(self.0.read(|d| d.get_battery_health()))
    }

    fn set_charge_limit(&self, on: bool) -> ServiceResult<bool> {
        Ok(self.0.set_charge_limit(on))
    }

    fn set_calibration(&self, on: bool) -> ServiceResult<bool> {
        Ok(self
            .0
            .change(move |d| d.set_battery_function(BatteryFunction::Calibration, on)))
    }

    fn get_usb_charging(&self) -> ServiceResult<Option<UsbChargingState>> {
        Ok(self.0.read(|d| d.get_usb_charging()))
    }

    fn set_usb_charging(&self, on: bool, floor: i32) -> ServiceResult<bool> {
        Ok(self.0.change(move |d| d.set_usb_charging(on, floor)))
    }

    fn get_boot_animation(&self) -> ServiceResult<Option<bool>> {
        Ok(self.0.read(|d| d.get_boot_animation()))
    }

    fn set_boot_animation(&self, on: bool) -> ServiceResult<bool> {
        Ok(self.0.change(move |d| d.set_boot_animation(on)))
    }

    fn get_boot_logo(&self) -> ServiceResult<BootLogoState> {
        Ok(self.0.get_boot_logo())
    }

    fn set_boot_logo(&self, image: Vec<u8>) -> ServiceResult<BootLogoResult> {
        Ok(self.0.set_boot_logo(image))
    }

    fn restore_boot_logo(&self) -> ServiceResult<bool> {
        Ok(self.0.restore_boot_logo())
    }

    fn get_gpu_mode(&self) -> ServiceResult<Option<GpuMode>> {
        Ok(self.0.read(|d| d.get_gpu_mode()))
    }

    fn set_gpu_mode(&self, mode: GpuMode) -> ServiceResult<bool> {
        Ok(self.0.caps().gpu_switch && self.0.change(move |d| d.set_gpu_mode(mode)))
    }

    fn read_gpu_clocks(&self) -> ServiceResult<Option<GpuClockReading>> {
        Ok(self.0.read_gpu_clocks())
    }

    fn get_gpu_processes(&self) -> ServiceResult<Vec<GpuProcess>> {
        Ok(self
            .0
            .sensors
            .get()
            .map(SensorHandle::gpu_processes)
            .unwrap_or_default())
    }

    fn run_rule(&self, mut rule: AutomationRule) -> ServiceResult<()> {
        rule.normalize();
        self.0.apply_rule(&rule);
        Ok(())
    }

    fn subscribe(&self, handler: EventHandler) -> Subscription {
        self.0.hub.subscribe(handler)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The C# `ReconnectTests`, ported whole.
    mod reconnect {
        use super::*;

        fn now() -> Instant {
            Instant::now() + Duration::from_secs(3600)
        }

        #[test]
        fn reconnects_after_enough_failures_in_a_row() {
            assert!(should_reconnect(true, false, RECONNECT_AFTER_FAILURES, now(), None));
        }

        #[test]
        fn never_once_the_engine_is_stopping() {
            // At power-off WMI goes away and every call fails: still no reconnect.
            assert!(!should_reconnect(true, true, RECONNECT_AFTER_FAILURES, now(), None));
            assert!(!should_reconnect(true, true, u32::MAX, now(), None));
        }

        #[test]
        fn not_before_enough_failures() {
            assert!(!should_reconnect(
                true,
                false,
                RECONNECT_AFTER_FAILURES - 1,
                now(),
                None
            ));
        }

        #[test]
        fn not_while_the_engine_isnt_ready() {
            assert!(!should_reconnect(false, false, RECONNECT_AFTER_FAILURES, now(), None));
        }

        #[test]
        fn at_most_once_per_interval() {
            let now = now();
            let last = now - RECONNECT_INTERVAL;
            assert!(should_reconnect(true, false, RECONNECT_AFTER_FAILURES, now, Some(last)));
            let later = last + Duration::from_secs(1);
            assert!(!should_reconnect(
                true,
                false,
                RECONNECT_AFTER_FAILURES,
                now,
                Some(later)
            ));
        }
    }

    #[test]
    fn process_names_are_compared_as_csharp_does() {
        assert_eq!(process_name("  \"C:\\Games\\game.exe\" "), "game");
        assert_eq!(process_name("game"), "game");
        assert_eq!(process_name("a/b/x.y.exe"), "x.y");
    }

    #[test]
    fn off_is_the_active_preset_at_brightness_0() {
        let keyboard = KeyboardSettings {
            active_preset: 2,
            ..KeyboardSettings::default()
        };
        assert_eq!(wanted(&keyboard, 1), keyboard.presets[0]);
        let off = wanted(&keyboard, 0);
        assert_eq!(off.brightness, 0);
        assert_eq!(off.effect, keyboard.presets[1].effect);
    }

    #[test]
    fn offsets_are_signed_as_csharp_writes_them() {
        assert_eq!(
            (signed(100), signed(-50), signed(0)),
            ("+100".into(), "-50".into(), "0".into())
        );
    }
}
