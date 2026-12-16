// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later, as the C# Hardware/FirmwareEvents.cs.
//! The firmware's events (`APGeEvent` in root\WMI, administrators only): the Mode key, Dust Defender, the adapter.
//! The watcher waits for events on a thread of its own; if WMI ends the subscription (e.g. its service restarts), it
//! subscribes again 5 s later, as C#'s `WmiFirmwareEvents` does.

use std::fmt;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, mpsc};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

use super::acer_protocol::EVENT_CLASS;
use super::capabilities::upper_hex;
use crate::com::{self, Value};

/// What an `APGeEvent` is about: byte 0 of its detail. The names are C#'s `FirmwareEventKind`.
pub mod kind {
    /// A hotkey: the value is the key's id.
    pub const HOTKEY: u8 = 1;
    pub const HOTKEY_RELEASED: u8 = 2;
    pub const BRIGHTNESS: u8 = 4;
    /// Value 1: Dust Defender started or ended.
    pub const THERMAL: u8 = 6;
    /// The Mode (Turbo) key when the value is 4 or 5.
    pub const MODE_KEY: u8 = 7;
    /// Power source changed: 0 unplugged, 1 adapter, 4 another source class on newer firmware.
    pub const AC_ADAPTER: u8 = 8;
    /// The battery-boost flag changed (the AN515-57 always sends value 0, so the flag is read again).
    pub const BATTERY_BOOST: u8 = 9;
    pub const SIM_CARD: u8 = 10;
    pub const BATTERY_CALIBRATION: u8 = 11;
    pub const BATTERY_CHARGING: u8 = 16;

    /// The kind as C#'s enum prints it: its name, or the number when it has none.
    pub fn name(kind: u8) -> String {
        match kind {
            HOTKEY => "Hotkey".into(),
            HOTKEY_RELEASED => "HotkeyReleased".into(),
            BRIGHTNESS => "Brightness".into(),
            THERMAL => "Thermal".into(),
            MODE_KEY => "ModeKey".into(),
            AC_ADAPTER => "AcAdapter".into(),
            BATTERY_BOOST => "BatteryBoost".into(),
            SIM_CARD => "SimCard".into(),
            BATTERY_CALIBRATION => "BatteryCalibration".into(),
            BATTERY_CHARGING => "BatteryCharging".into(),
            other => other.to_string(),
        }
    }
}

/// An event the firmware raised. `detail` is the whole `EventDetail`: byte 0 is the kind, byte 1 the value.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FirmwareEvent {
    pub kind: u8,
    pub value: u8,
    pub detail: Vec<u8>,
}

impl FirmwareEvent {
    /// Decodes an `EventDetail`; `None` when it is empty.
    pub fn decode(detail: Option<&[u8]>) -> Option<FirmwareEvent> {
        let detail = detail.filter(|d| !d.is_empty())?;
        Some(FirmwareEvent {
            kind: detail[0],
            value: detail.get(1).copied().unwrap_or(0),
            detail: detail.to_vec(),
        })
    }

    /// A thermal event with value 1 is about Dust Defender: byte 2 is 1 when a run starts and 0 when it ends.
    pub fn dust_defender_running(&self) -> Option<bool> {
        (self.kind == kind::THERMAL && self.value == 1 && self.detail.len() > 2).then(|| self.detail[2] == 1)
    }

    /// The Mode or Turbo key: event 7 with value 4 or 5 (the AN515-57 sends `07 04 01`).
    pub fn mode_key_pressed(&self) -> bool {
        self.kind == kind::MODE_KEY && matches!(self.value, 4 | 5)
    }
}

impl fmt::Display for FirmwareEvent {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        write!(f, "{} {}", kind::name(self.kind), upper_hex(&self.detail))
    }
}

/// Called on the watcher's thread.
pub type Handler = Arc<dyn Fn(FirmwareEvent) + Send + Sync>;

/// Delivers the firmware's events (C#'s `IFirmwareEvents`).
pub trait FirmwareEvents: Send {
    /// Starts listening; false when the firmware has no event class (or it cannot be watched).
    fn start(&mut self, handler: Handler) -> bool;

    /// Stops listening; no event is delivered after it returns.
    fn stop(&mut self);
}

const RESTART_DELAY: Duration = Duration::from_secs(5);
/// How often the thread looks whether it was stopped.
const POLL_MS: i32 = 250;

/// Watches `APGeEvent` through WMI.
#[derive(Default)]
pub struct WmiFirmwareEvents {
    stopped: Arc<AtomicBool>,
    thread: Option<JoinHandle<()>>,
}

impl WmiFirmwareEvents {
    pub fn new() -> Self {
        Self::default()
    }

    fn subscribe() -> windows::core::Result<windows::Win32::System::Wmi::IEnumWbemClassObject> {
        let services = com::connect(r"root\WMI")?;
        com::notification_query(&services, &format!("SELECT * FROM {EVENT_CLASS}"))
    }

    /// Waits for events until stopped or WMI ends the subscription.
    fn listen(events: &windows::Win32::System::Wmi::IEnumWbemClassObject, stopped: &AtomicBool, handler: &Handler) {
        while !stopped.load(Ordering::SeqCst) {
            match com::next_event(events, POLL_MS) {
                Ok(Some(event)) => {
                    let detail = match com::get(&event, "EventDetail") {
                        Ok(Value::Bytes(bytes)) => Some(bytes),
                        _ => None,
                    };
                    if let Some(event) = FirmwareEvent::decode(detail.as_deref())
                        && !stopped.load(Ordering::SeqCst)
                    {
                        handler(event);
                    }
                }
                Ok(None) => {}
                Err(_) => return,
            }
        }
    }
}

impl FirmwareEvents for WmiFirmwareEvents {
    fn start(&mut self, handler: Handler) -> bool {
        if self.thread.is_some() || self.stopped.load(Ordering::SeqCst) {
            return false;
        }
        let (started, result) = mpsc::channel();
        let stopped = Arc::clone(&self.stopped);
        let thread = thread::Builder::new()
            .name("AcerToolkit firmware events".into())
            .spawn(move || {
                let mut first = Some(started);
                loop {
                    let events = Self::subscribe();
                    if let Some(started) = first.take() {
                        let _ = started.send(events.is_ok());
                    }
                    // A subscription that can't be made again ends the watcher, as in C#.
                    let Ok(events) = events else { return };
                    Self::listen(&events, &stopped, &handler);
                    let until = Instant::now() + RESTART_DELAY;
                    while Instant::now() < until {
                        if stopped.load(Ordering::SeqCst) {
                            return;
                        }
                        thread::sleep(Duration::from_millis(100));
                    }
                }
            });
        let Ok(thread) = thread else { return false };
        let ok = result.recv().unwrap_or(false);
        if ok {
            self.thread = Some(thread);
        } else {
            let _ = thread.join();
        }
        ok
    }

    fn stop(&mut self) {
        self.stopped.store(true, Ordering::SeqCst);
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}

impl Drop for WmiFirmwareEvents {
    fn drop(&mut self) {
        self.stop();
    }
}

/// Events for tests: `raise` delivers one as the firmware would.
#[derive(Clone, Default)]
pub struct FakeFirmwareEvents {
    handler: Arc<std::sync::Mutex<Option<Handler>>>,
    /// What `start` answers.
    pub available: bool,
}

impl FakeFirmwareEvents {
    pub fn new(available: bool) -> Self {
        FakeFirmwareEvents {
            handler: Arc::default(),
            available,
        }
    }

    pub fn raise(&self, detail: &[u8]) {
        let handler = self.handler.lock().unwrap_or_else(|e| e.into_inner()).clone();
        if let (Some(handler), Some(event)) = (handler, FirmwareEvent::decode(Some(detail))) {
            handler(event);
        }
    }
}

impl FirmwareEvents for FakeFirmwareEvents {
    fn start(&mut self, handler: Handler) -> bool {
        if self.available {
            *self.handler.lock().unwrap_or_else(|e| e.into_inner()) = Some(handler);
        }
        self.available
    }

    fn stop(&mut self) {
        *self.handler.lock().unwrap_or_else(|e| e.into_inner()) = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn events_decode_and_print_as_in_csharp() {
        let mode = FirmwareEvent::decode(Some(&[7, 4, 1])).unwrap();
        assert!(mode.mode_key_pressed());
        assert_eq!(mode.to_string(), "ModeKey 070401");
        assert!(FirmwareEvent::decode(Some(&[7, 5])).unwrap().mode_key_pressed());
        assert!(!FirmwareEvent::decode(Some(&[7, 1])).unwrap().mode_key_pressed());
        assert_eq!(
            FirmwareEvent::decode(Some(&[3, 0, 0xAB])).unwrap().to_string(),
            "3 0300AB"
        );
        assert_eq!(FirmwareEvent::decode(Some(&[])), None);
        assert_eq!(FirmwareEvent::decode(None), None);
        let lone = FirmwareEvent::decode(Some(&[8])).unwrap();
        assert_eq!((lone.kind, lone.value), (kind::AC_ADAPTER, 0));
    }

    #[test]
    fn dust_defender_is_thermal_value_1() {
        let running = |d: &[u8]| FirmwareEvent::decode(Some(d)).unwrap().dust_defender_running();
        assert_eq!(running(&[6, 1, 1]), Some(true));
        assert_eq!(running(&[6, 1, 0]), Some(false));
        assert_eq!(running(&[6, 1]), None);
        assert_eq!(running(&[6, 2, 1]), None);
        assert_eq!(running(&[7, 1, 1]), None);
    }

    #[test]
    fn wmi_refuses_a_missing_class_when_subscribing() {
        // So `start` can say the events are unavailable, as C#'s watcher does when it starts.
        let services = com::connect(r"root\WMI").unwrap();
        let events = com::notification_query(&services, "SELECT * FROM NoSuchAcerToolkitEvent");
        assert_eq!(events.err().map(|e| e.code().0 as u32), Some(0x8004_1010));
    }

    #[test]
    fn this_pc_has_no_event_class_or_it_is_watched() {
        // On a PC without the firmware (or without the rights) the subscription fails and start says so.
        let mut events = WmiFirmwareEvents::new();
        let started = events.start(Arc::new(|_| {}));
        events.stop();
        assert!(!events.start(Arc::new(|_| {})), "a stopped watcher stays stopped");
        let _ = started;
    }
}
