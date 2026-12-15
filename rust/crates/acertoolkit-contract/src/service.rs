// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later: its ipc module's EventHub and
// Subscription, here for Acer Toolkit's events.
//! What the engine offers its clients, as C#'s `IToolkitService` (Ipc/IToolkitService.cs): [`ToolkitService`], the
//! five events it raises ([`ToolkitEvent`]), and what they carry.

use std::fmt;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, Weak};

use serde::{Deserialize, Serialize};

use crate::PROTOCOL_VERSION;
use crate::boot::{BootLogoResult, BootLogoState};
use crate::hardware::{BatteryHealthStatus, DeviceCapabilities, GpuMode, OperatingMode, UsbChargingState};
use crate::machine::MachineInfo;
use crate::monitoring::{ClockOffsets, GpuClockReading, GpuProcess, SensorSnapshot};
use crate::settings::{AutomationRule, FanMode, KeyboardLighting, MachineSettings};
use crate::wire::wire_enum;

wire_enum! {
    pub enum NotificationKind: i32 {
        PowerMode = 0,
        Fans = 1,
        Keyboard = 2,
        Battery = 3,
        Display = 4,
        Info = 5,
        Warning = 6,
    }
}

/// Something worth a short on-screen notice (the OSD).
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct AppNotification {
    pub kind: NotificationKind,
    pub title: String,
    #[serde(default)]
    pub message: Option<String>,
}

wire_enum! {
    #[derive(Default)]
    pub enum EngineState: i32 {
        /// Waiting for the firmware and probing it (at boot, WMI may take a while).
        #[default]
        Starting = 0,
        Ready = 1,
        /// No Acer gaming firmware (AcerGamingFunction) on this PC.
        Unsupported = 2,
        Failed = 3,
    }
}

/// A rule's action only the signed-in user's session can carry out (the service runs in session 0).
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct SessionAction {
    /// In Hz, or [`AutomationRule::HIGHEST_REFRESH_RATE`] / [`AutomationRule::LOWEST_REFRESH_RATE`].
    pub refresh_rate: i32,
}

/// The Windows key lock and LCD overdrive, from the gaming profile; null where the firmware doesn't say.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct KeyboardProfile {
    pub win_key_enabled: Option<bool>,
    pub overdrive: Option<bool>,
}

/// Each control-loop tick: the sensors and what the engine does with the fans.
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct Telemetry {
    pub sensors: SensorSnapshot,
    pub power_mode: Option<OperatingMode>,
    /// Anti-throttle is holding the fans at full speed.
    pub anti_throttle: bool,
    /// The boost each fan was last given on Custom (Custom and Curve); null on Auto or Max.
    pub cpu_boost: Option<i32>,
    pub gpu_boost: Option<i32>,
    /// Quiet keeps the fans on Auto, as NitroSense does.
    pub quiet_lock: bool,
    /// The fans were handed back to Auto: boosting without a CPU temperature is flying blind.
    pub failsafe: bool,
    pub on_ac: Option<bool>,
    pub applied_gpu_clocks: Option<ClockOffsets>,
    pub gpu_clocks_unsupported: bool,
}

/// Everything a client needs when it connects.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct EngineSnapshot {
    pub protocol_version: i32,
    pub engine_version: String,
    pub state: EngineState,
    pub error: Option<String>,
    pub machine: Option<MachineInfo>,
    pub capabilities: DeviceCapabilities,
    pub power_mode: Option<OperatingMode>,
    pub settings: MachineSettings,
    pub latest: Option<Telemetry>,
    /// The last five minutes of sensor readings, one a second (the Fans page's chart).
    pub history: Vec<SensorSnapshot>,
    #[serde(rename = "PawnIOInstalled")]
    pub pawn_io_installed: bool,
}

impl Default for EngineSnapshot {
    fn default() -> Self {
        Self {
            protocol_version: PROTOCOL_VERSION,
            engine_version: String::new(),
            state: EngineState::Starting,
            error: None,
            machine: None,
            capabilities: DeviceCapabilities::default(),
            power_mode: None,
            settings: MachineSettings::default(),
            latest: None,
            history: Vec::new(),
            pawn_io_installed: false,
        }
    }
}

/// An event the engine raises; the pipe sends it to every client as a notification named after it.
#[derive(Clone, Debug, PartialEq)]
pub enum ToolkitEvent {
    /// After every control-loop tick (once a second).
    TelemetryUpdated(Box<Telemetry>),
    /// Something worth an OSD.
    NoticeRaised(AppNotification),
    /// The machine settings changed (from any client, a key, or a rule).
    SettingsChanged(Box<MachineSettings>),
    /// The engine's state changed: started, the power mode changed, a rule ran.
    StateChanged(Box<EngineSnapshot>),
    /// A rule wants something only the user's session can do.
    SessionActionRequested(SessionAction),
}

impl ToolkitEvent {
    /// The event's name on the wire: the C# event's.
    pub fn name(&self) -> &'static str {
        match self {
            ToolkitEvent::TelemetryUpdated(_) => "TelemetryUpdated",
            ToolkitEvent::NoticeRaised(_) => "NoticeRaised",
            ToolkitEvent::SettingsChanged(_) => "SettingsChanged",
            ToolkitEvent::StateChanged(_) => "StateChanged",
            ToolkitEvent::SessionActionRequested(_) => "SessionActionRequested",
        }
    }

    pub const NAMES: [&'static str; 5] = [
        "TelemetryUpdated",
        "NoticeRaised",
        "SettingsChanged",
        "StateChanged",
        "SessionActionRequested",
    ];
}

/// Receives events. It runs on the thread that raised the event, so it must return quickly.
pub type EventHandler = Arc<dyn Fn(&ToolkitEvent) + Send + Sync>;

/// Keeps a handler subscribed; dropping it unsubscribes.
#[must_use = "dropping a Subscription unsubscribes its handler"]
pub struct Subscription {
    hub: Weak<EventHub>,
    id: u64,
}

impl Drop for Subscription {
    fn drop(&mut self) {
        if let Some(hub) = self.hub.upgrade() {
            hub.handlers
                .lock()
                .unwrap_or_else(|e| e.into_inner())
                .retain(|(id, _)| *id != self.id);
        }
    }
}

impl fmt::Debug for Subscription {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.debug_struct("Subscription").field("id", &self.id).finish()
    }
}

/// The handlers subscribed to a service's events.
#[derive(Default)]
pub struct EventHub {
    handlers: Mutex<Vec<(u64, EventHandler)>>,
    next: AtomicU64,
}

impl EventHub {
    pub fn new() -> Arc<Self> {
        Arc::new(Self::default())
    }

    pub fn subscribe(self: &Arc<Self>, handler: EventHandler) -> Subscription {
        let id = self.next.fetch_add(1, Ordering::Relaxed) + 1;
        self.handlers
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push((id, handler));
        Subscription {
            hub: Arc::downgrade(self),
            id,
        }
    }

    /// Calls every handler, outside the lock (a handler may subscribe or unsubscribe).
    pub fn raise(&self, event: &ToolkitEvent) {
        let handlers: Vec<EventHandler> = self
            .handlers
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .iter()
            .map(|(_, h)| h.clone())
            .collect();
        for handler in handlers {
            handler(event);
        }
    }
}

/// A call the engine failed: the client gets a JSON-RPC error with this message, as when a C# method throws.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ServiceError(pub String);

impl fmt::Display for ServiceError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for ServiceError {}

pub type ServiceResult<T> = Result<T, ServiceError>;

/// What the engine offers its clients: C#'s `IToolkitService`, method for method (its name on the wire is the C#
/// name, e.g. `GetSnapshotAsync`). Every method blocks until the engine has answered; the pipe calls each on a thread of
/// its own. Arguments come as C# gets them: an enum number with no name doesn't reach these methods (see
/// [`crate::rpc`]), and settings, lighting and rules are not yet normalized.
pub trait ToolkitService: Send + Sync {
    fn get_snapshot(&self) -> ServiceResult<EngineSnapshot>;
    /// Stores new machine settings and applies what changed (fans, rules, GPU clocks).
    fn set_settings(&self, settings: MachineSettings) -> ServiceResult<()>;
    /// Brings over the settings 1.0 kept in a user's folder, once, and applies them.
    fn import_settings(&self, settings: MachineSettings) -> ServiceResult<bool>;
    fn reset_settings(&self) -> ServiceResult<()>;

    fn read_power_mode(&self) -> ServiceResult<Option<OperatingMode>>;
    fn set_power_mode(&self, mode: OperatingMode) -> ServiceResult<()>;
    fn cycle_power_mode(&self) -> ServiceResult<()>;

    fn set_fan_mode(&self, mode: FanMode, notify: bool) -> ServiceResult<()>;
    fn get_cool_boost(&self) -> ServiceResult<Option<bool>>;
    fn set_cool_boost(&self, on: bool) -> ServiceResult<()>;

    fn apply_keyboard_preset(&self, preset: i32, notify: bool) -> ServiceResult<()>;
    /// Shows `lighting` without saving it (the Keyboard page while a preset is edited).
    fn preview_lighting(&self, lighting: KeyboardLighting) -> ServiceResult<bool>;
    fn read_lighting(&self) -> ServiceResult<Option<KeyboardLighting>>;
    fn get_profile(&self) -> ServiceResult<KeyboardProfile>;
    fn set_windows_key_enabled(&self, enabled: bool) -> ServiceResult<()>;
    fn set_lcd_overdrive(&self, on: bool) -> ServiceResult<()>;
    fn get_backlight_auto_off(&self) -> ServiceResult<Option<bool>>;
    fn set_backlight_auto_off(&self, on: bool) -> ServiceResult<()>;

    fn get_battery_health(&self) -> ServiceResult<Option<BatteryHealthStatus>>;
    fn set_charge_limit(&self, on: bool) -> ServiceResult<bool>;
    fn set_calibration(&self, on: bool) -> ServiceResult<bool>;
    fn get_usb_charging(&self) -> ServiceResult<Option<UsbChargingState>>;
    fn set_usb_charging(&self, on: bool, floor: i32) -> ServiceResult<bool>;

    fn get_boot_animation(&self) -> ServiceResult<Option<bool>>;
    fn set_boot_animation(&self, on: bool) -> ServiceResult<bool>;
    fn get_boot_logo(&self) -> ServiceResult<BootLogoState>;
    /// The picture's bytes: the service never opens a path a client names.
    fn set_boot_logo(&self, image: Vec<u8>) -> ServiceResult<BootLogoResult>;
    fn restore_boot_logo(&self) -> ServiceResult<bool>;
    fn get_gpu_mode(&self) -> ServiceResult<Option<GpuMode>>;
    fn set_gpu_mode(&self, mode: GpuMode) -> ServiceResult<bool>;

    fn read_gpu_clocks(&self) -> ServiceResult<Option<GpuClockReading>>;
    fn get_gpu_processes(&self) -> ServiceResult<Vec<GpuProcess>>;

    fn run_rule(&self, rule: AutomationRule) -> ServiceResult<()>;

    /// Calls `handler` with every event until the returned subscription is dropped.
    fn subscribe(&self, handler: EventHandler) -> Subscription;
}
