//! What the contract tests share: the fixtures recorded from the C# service, a comparison that minds member order and
//! number types, and a service that answers whatever it is told to.

#![allow(dead_code)] // each test binary uses part of it

use std::io::{self, BufRead, Write};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};

use acertoolkit_contract::boot::{BootLogoResult, BootLogoState};
use acertoolkit_contract::hardware::{BatteryHealthStatus, GpuMode, OperatingMode, UsbChargingState};
use acertoolkit_contract::monitoring::{GpuClockReading, GpuProcess};
use acertoolkit_contract::service::{
    EngineSnapshot, EventHandler, EventHub, KeyboardProfile, ServiceError, ServiceResult, Subscription, ToolkitService,
};
use acertoolkit_contract::settings::{AutomationRule, FanMode, KeyboardLighting, MachineSettings};
use acertoolkit_contract::wire::base64_bytes;
use serde::Serialize;
use serde::de::DeserializeOwned;
use serde_json::Value;

pub fn fixture_path(parts: &[&str]) -> PathBuf {
    let mut path = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("tests").join("fixtures");
    for part in parts {
        path.push(part);
    }
    path
}

/// Every fixture in `tests/fixtures/<folder>`, by file name without `.json`, sorted.
pub fn fixtures(folder: &str) -> Vec<(String, Value)> {
    let mut found: Vec<(String, Value)> = std::fs::read_dir(fixture_path(&[folder]))
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .filter(|path| path.extension().is_some_and(|e| e == "json"))
        .map(|path| {
            let name = path.file_stem().unwrap().to_string_lossy().into_owned();
            let value = serde_json::from_str(&std::fs::read_to_string(&path).unwrap()).unwrap();
            (name, value)
        })
        .collect();
    found.sort_by(|a, b| a.0.cmp(&b.0));
    found
}

/// The same JSON: the same members in the same order, numbers of the same kind (`48` is not `48.0`: C# reads only the
/// first into an `int`) and value.
pub fn same(actual: &Value, expected: &Value, path: &str) -> Result<(), String> {
    match (actual, expected) {
        (Value::Object(a), Value::Object(e)) => {
            let keys_a: Vec<_> = a.keys().collect();
            let keys_e: Vec<_> = e.keys().collect();
            if keys_a != keys_e {
                return Err(format!("{path}: members {keys_a:?}, expected {keys_e:?}"));
            }
            for (key, value) in a {
                same(value, &e[key], &format!("{path}.{key}"))?;
            }
            Ok(())
        }
        (Value::Array(a), Value::Array(e)) => {
            if a.len() != e.len() {
                return Err(format!("{path}: {} items, expected {}", a.len(), e.len()));
            }
            for (i, (x, y)) in a.iter().zip(e).enumerate() {
                same(x, y, &format!("{path}[{i}]"))?;
            }
            Ok(())
        }
        (Value::Number(a), Value::Number(e)) => {
            if a.is_f64() != e.is_f64() || a.as_f64() != e.as_f64() {
                return Err(format!("{path}: {a}, expected {e}"));
            }
            Ok(())
        }
        _ if actual == expected => Ok(()),
        _ => Err(format!("{path}: {actual}, expected {expected}")),
    }
}

/// Writes one framed message.
pub fn send(writer: &mut impl Write, body: &Value) {
    let body = serde_json::to_vec(body).unwrap();
    write!(writer, "Content-Length: {}\r\n\r\n", body.len()).unwrap();
    writer.write_all(&body).unwrap();
    writer.flush().unwrap();
}

/// Reads one framed message: its header names and its body. `None` at the end of the stream.
pub fn receive(reader: &mut impl BufRead) -> io::Result<Option<(Vec<String>, Value)>> {
    let mut names = Vec::new();
    let mut length = None;
    loop {
        let mut line = String::new();
        if reader.read_line(&mut line)? == 0 {
            return Ok(None);
        }
        let line = line.trim_end_matches(['\r', '\n']);
        if line.is_empty() {
            break;
        }
        let (name, value) = line.split_once(':').unwrap();
        if name.eq_ignore_ascii_case("Content-Length") {
            length = Some(value.trim().parse::<usize>().unwrap());
        }
        names.push(name.to_owned());
    }
    let mut body = vec![0; length.unwrap()];
    reader.read_exact(&mut body)?;
    Ok(Some((names, serde_json::from_slice(&body).unwrap())))
}

/// A service that answers every call with the value it is given (read into the method's own type, so what it writes
/// back went through the Rust types), and keeps the arguments it got (written back from their Rust types).
#[derive(Default)]
pub struct Scripted {
    pub answer: Mutex<Value>,
    pub calls: Mutex<Vec<(String, Value)>>,
    pub hub: Arc<EventHub>,
}

impl Scripted {
    pub fn new() -> Arc<Self> {
        Arc::new(Self::default())
    }

    fn got(&self, method: &str, arguments: Vec<Value>) {
        self.calls
            .lock()
            .unwrap()
            .push((method.to_owned(), Value::Array(arguments)));
    }

    fn answer<T: DeserializeOwned>(&self, method: &str) -> ServiceResult<T> {
        let answer = self.answer.lock().unwrap().clone();
        serde_json::from_value(answer).map_err(|e| ServiceError(format!("{method}: the answer doesn't read: {e}")))
    }

    fn call<T: DeserializeOwned>(&self, method: &str, arguments: Vec<Value>) -> ServiceResult<T> {
        self.got(method, arguments);
        self.answer(method)
    }
}

fn arg<T: Serialize>(value: &T) -> Value {
    serde_json::to_value(value).unwrap()
}

impl ToolkitService for Scripted {
    fn get_snapshot(&self) -> ServiceResult<EngineSnapshot> {
        self.call("GetSnapshotAsync", vec![])
    }
    fn set_settings(&self, settings: MachineSettings) -> ServiceResult<()> {
        self.call("SetSettingsAsync", vec![arg(&settings)])
    }
    fn import_settings(&self, settings: MachineSettings) -> ServiceResult<bool> {
        self.call("ImportSettingsAsync", vec![arg(&settings)])
    }
    fn reset_settings(&self) -> ServiceResult<()> {
        self.call("ResetSettingsAsync", vec![])
    }
    fn read_power_mode(&self) -> ServiceResult<Option<OperatingMode>> {
        self.call("ReadPowerModeAsync", vec![])
    }
    fn set_power_mode(&self, mode: OperatingMode) -> ServiceResult<()> {
        self.call("SetPowerModeAsync", vec![arg(&mode)])
    }
    fn cycle_power_mode(&self) -> ServiceResult<()> {
        self.call("CyclePowerModeAsync", vec![])
    }
    fn set_fan_mode(&self, mode: FanMode, notify: bool) -> ServiceResult<()> {
        self.call("SetFanModeAsync", vec![arg(&mode), arg(&notify)])
    }
    fn get_cool_boost(&self) -> ServiceResult<Option<bool>> {
        self.call("GetCoolBoostAsync", vec![])
    }
    fn set_cool_boost(&self, on: bool) -> ServiceResult<()> {
        self.call("SetCoolBoostAsync", vec![arg(&on)])
    }
    fn apply_keyboard_preset(&self, preset: i32, notify: bool) -> ServiceResult<()> {
        self.call("ApplyKeyboardPresetAsync", vec![arg(&preset), arg(&notify)])
    }
    fn preview_lighting(&self, lighting: KeyboardLighting) -> ServiceResult<bool> {
        self.call("PreviewLightingAsync", vec![arg(&lighting)])
    }
    fn read_lighting(&self) -> ServiceResult<Option<KeyboardLighting>> {
        self.call("ReadLightingAsync", vec![])
    }
    fn get_profile(&self) -> ServiceResult<KeyboardProfile> {
        self.call("GetProfileAsync", vec![])
    }
    fn set_windows_key_enabled(&self, enabled: bool) -> ServiceResult<()> {
        self.call("SetWindowsKeyEnabledAsync", vec![arg(&enabled)])
    }
    fn set_lcd_overdrive(&self, on: bool) -> ServiceResult<()> {
        self.call("SetLcdOverdriveAsync", vec![arg(&on)])
    }
    fn get_backlight_auto_off(&self) -> ServiceResult<Option<bool>> {
        self.call("GetBacklightAutoOffAsync", vec![])
    }
    fn set_backlight_auto_off(&self, on: bool) -> ServiceResult<()> {
        self.call("SetBacklightAutoOffAsync", vec![arg(&on)])
    }
    fn get_battery_health(&self) -> ServiceResult<Option<BatteryHealthStatus>> {
        self.call("GetBatteryHealthAsync", vec![])
    }
    fn set_charge_limit(&self, on: bool) -> ServiceResult<bool> {
        self.call("SetChargeLimitAsync", vec![arg(&on)])
    }
    fn set_calibration(&self, on: bool) -> ServiceResult<bool> {
        self.call("SetCalibrationAsync", vec![arg(&on)])
    }
    fn get_usb_charging(&self) -> ServiceResult<Option<UsbChargingState>> {
        self.call("GetUsbChargingAsync", vec![])
    }
    fn set_usb_charging(&self, on: bool, floor: i32) -> ServiceResult<bool> {
        self.call("SetUsbChargingAsync", vec![arg(&on), arg(&floor)])
    }
    fn get_boot_animation(&self) -> ServiceResult<Option<bool>> {
        self.call("GetBootAnimationAsync", vec![])
    }
    fn set_boot_animation(&self, on: bool) -> ServiceResult<bool> {
        self.call("SetBootAnimationAsync", vec![arg(&on)])
    }
    fn get_boot_logo(&self) -> ServiceResult<BootLogoState> {
        self.call("GetBootLogoAsync", vec![])
    }
    fn set_boot_logo(&self, image: Vec<u8>) -> ServiceResult<BootLogoResult> {
        let image = base64_bytes::serialize(&image, serde_json::value::Serializer).unwrap();
        self.call("SetBootLogoAsync", vec![image])
    }
    fn restore_boot_logo(&self) -> ServiceResult<bool> {
        self.call("RestoreBootLogoAsync", vec![])
    }
    fn get_gpu_mode(&self) -> ServiceResult<Option<GpuMode>> {
        self.call("GetGpuModeAsync", vec![])
    }
    fn set_gpu_mode(&self, mode: GpuMode) -> ServiceResult<bool> {
        self.call("SetGpuModeAsync", vec![arg(&mode)])
    }
    fn read_gpu_clocks(&self) -> ServiceResult<Option<GpuClockReading>> {
        self.call("ReadGpuClocksAsync", vec![])
    }
    fn get_gpu_processes(&self) -> ServiceResult<Vec<GpuProcess>> {
        self.call("GetGpuProcessesAsync", vec![])
    }
    fn run_rule(&self, rule: AutomationRule) -> ServiceResult<()> {
        self.call("RunRuleAsync", vec![arg(&rule)])
    }
    fn subscribe(&self, handler: EventHandler) -> Subscription {
        self.hub.subscribe(handler)
    }
}
