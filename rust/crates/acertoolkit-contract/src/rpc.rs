// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later: its rpc module's serve,
// respond and dispatch, here for Acer Toolkit's methods. The framing is OpenSense's own (read_message, write_message).
//! JSON-RPC 2.0 as the C# service speaks it to the app (StreamJsonRpc 2.25, its header-delimited message handler and
//! System.Text.Json formatter with `JsonStringEnumConverter`), as recorded in this crate's test fixtures:
//!
//! - every message is `Content-Length: <bytes>\r\n\r\n` and that many bytes of UTF-8 JSON;
//! - a call is `{"jsonrpc":"2.0","id":14,"method":"GetSnapshotAsync","params":[]}`, the arguments by position (by
//!   name works too); the method also answers to its name without `Async`;
//! - an answer is `{"jsonrpc":"2.0","id":14,"result":...}` (`null` for a method without a result), or an error:
//!   -32601 for an unknown method, -32602 for arguments that don't fit, -32000 when the method fails;
//! - an event is a notification named after it, its argument the only parameter:
//!   `{"jsonrpc":"2.0","method":"TelemetryUpdated","params":[{...}]}`.
//!
//! A client may not send a message larger than [`crate::MAX_REQUEST_BYTES`]: its connection closes.
//!
//! Where C# lets an argument through that its engine then refuses, the dispatcher answers as that engine does, without
//! calling the [`ToolkitService`]: an enum number with no name (`SetPowerModeAsync`, `SetFanModeAsync`: nothing;
//! `SetGpuModeAsync`: false), and null for an object (`ArgumentNullException`'s error).

use std::io::{self, BufReader, Read, Write};
use std::sync::mpsc::{self, TrySendError};
use std::sync::{Arc, Condvar, Mutex};

use opensense_contract::ipc::rpc::{read_message, write_message};
use serde::Serialize;
use serde::de::DeserializeOwned;
use serde_json::{Value, json};

use crate::MAX_REQUEST_BYTES;
use crate::hardware::{GpuMode, OperatingMode};
use crate::limit::MessageSizeLimit;
use crate::service::{ServiceResult, ToolkitEvent, ToolkitService};
use crate::settings::FanMode;
use crate::wire::{self, Defined, WireEnum, base64_bytes};

/// StreamJsonRpc's error codes.
pub mod codes {
    pub const PARSE_ERROR: i64 = -32700;
    pub const INVALID_REQUEST: i64 = -32600;
    pub const METHOD_NOT_FOUND: i64 = -32601;
    pub const INVALID_PARAMS: i64 = -32602;
    /// The method threw (StreamJsonRpc's `InvocationError`).
    pub const INVOCATION_ERROR: i64 = -32000;
}

/// Every method of `IToolkitService`, with its C# parameter names.
pub const METHODS: &[(&str, &[&str])] = &[
    ("GetSnapshotAsync", &[]),
    ("SetSettingsAsync", &["settings"]),
    ("ImportSettingsAsync", &["settings"]),
    ("ResetSettingsAsync", &[]),
    ("ReadPowerModeAsync", &[]),
    ("SetPowerModeAsync", &["mode"]),
    ("CyclePowerModeAsync", &[]),
    ("SetFanModeAsync", &["mode", "notify"]),
    ("GetCoolBoostAsync", &[]),
    ("SetCoolBoostAsync", &["on"]),
    ("ApplyKeyboardPresetAsync", &["preset", "notify"]),
    ("PreviewLightingAsync", &["lighting"]),
    ("ReadLightingAsync", &[]),
    ("GetProfileAsync", &[]),
    ("SetWindowsKeyEnabledAsync", &["enabled"]),
    ("SetLcdOverdriveAsync", &["on"]),
    ("GetBacklightAutoOffAsync", &[]),
    ("SetBacklightAutoOffAsync", &["on"]),
    ("GetBatteryHealthAsync", &[]),
    ("SetChargeLimitAsync", &["on"]),
    ("SetCalibrationAsync", &["on"]),
    ("GetUsbChargingAsync", &[]),
    ("SetUsbChargingAsync", &["on", "floor"]),
    ("GetBootAnimationAsync", &[]),
    ("SetBootAnimationAsync", &["on"]),
    ("GetBootLogoAsync", &[]),
    ("SetBootLogoAsync", &["image"]),
    ("RestoreBootLogoAsync", &[]),
    ("GetGpuModeAsync", &[]),
    ("SetGpuModeAsync", &["mode"]),
    ("ReadGpuClocksAsync", &[]),
    ("GetGpuProcessesAsync", &[]),
    ("RunRuleAsync", &["rule"]),
];

/// How many messages may wait for a slow client before its events are dropped (answers always wait their turn).
const OUTGOING_LIMIT: usize = 1024;

/// The most calls one client may have running at once.
const MAX_CONCURRENT_CALLS: usize = 16;

/// A message's body as the C# service writes it.
fn encode<T: Serialize + ?Sized>(value: &T) -> Vec<u8> {
    wire::to_vec(value, false).expect("contract types serialize")
}

/// An event as the notification the pipe sends.
pub fn notification(event: &ToolkitEvent) -> Vec<u8> {
    #[derive(Serialize)]
    struct Notification<'a, P: Serialize> {
        jsonrpc: &'static str,
        method: &'static str,
        params: (&'a P,),
    }
    fn body<P: Serialize>(method: &'static str, payload: &P) -> Vec<u8> {
        encode(&Notification {
            jsonrpc: "2.0",
            method,
            params: (payload,),
        })
    }
    let name = event.name();
    match event {
        ToolkitEvent::TelemetryUpdated(t) => body(name, t.as_ref()),
        ToolkitEvent::NoticeRaised(n) => body(name, n),
        ToolkitEvent::SettingsChanged(s) => body(name, s.as_ref()),
        ToolkitEvent::StateChanged(s) => body(name, s.as_ref()),
        ToolkitEvent::SessionActionRequested(a) => body(name, a),
    }
}

struct Permits {
    in_flight: Mutex<usize>,
    changed: Condvar,
}

impl Permits {
    fn acquire(self: &Arc<Self>) -> Permit {
        let mut count = self.in_flight.lock().unwrap_or_else(|e| e.into_inner());
        while *count >= MAX_CONCURRENT_CALLS {
            count = self.changed.wait(count).unwrap_or_else(|e| e.into_inner());
        }
        *count += 1;
        Permit(self.clone())
    }
}

struct Permit(Arc<Permits>);

impl Drop for Permit {
    fn drop(&mut self) {
        *self.0.in_flight.lock().unwrap_or_else(|e| e.into_inner()) -= 1;
        self.0.changed.notify_one();
    }
}

/// Serves `service` to one client until its stream ends (`Ok`) or breaks, or the client sends a message over the size
/// limit or one that can't be framed (`Err`). Calls run on threads of their own, as StreamJsonRpc runs them
/// concurrently, so a slow call never holds up events; answers and events go out through one writer thread, so a client
/// that stops reading never blocks the engine's threads.
pub fn serve<R, W>(service: Arc<dyn ToolkitService>, reader: R, writer: W) -> io::Result<()>
where
    R: Read + Send + 'static,
    W: Write + Send + 'static,
{
    let (outgoing, queue) = mpsc::sync_channel::<Vec<u8>>(OUTGOING_LIMIT);
    let writing = std::thread::Builder::new()
        .name("AcerToolkit RPC writer".into())
        .spawn(move || {
            let mut writer = writer;
            for body in queue {
                if write_message(&mut writer, &body).is_err() {
                    break;
                }
            }
        })?;

    let events = outgoing.clone();
    let subscription = service.subscribe(Arc::new(move |event: &ToolkitEvent| {
        match events.try_send(notification(event)) {
            Ok(()) | Err(TrySendError::Full(_)) | Err(TrySendError::Disconnected(_)) => {}
        }
    }));

    let permits = Arc::new(Permits {
        in_flight: Mutex::new(0),
        changed: Condvar::new(),
    });
    let mut workers: Vec<std::thread::JoinHandle<()>> = Vec::new();
    let mut reader = BufReader::with_capacity(64 * 1024, MessageSizeLimit::new(reader, MAX_REQUEST_BYTES));
    let outcome = loop {
        let body = match read_message(&mut reader) {
            Ok(Some(body)) => body,
            Ok(None) => break Ok(()),
            Err(error) => break Err(error),
        };
        let request: Value = match serde_json::from_slice(&body) {
            Ok(v) => v,
            Err(e) => {
                let error = json!({ "jsonrpc": "2.0", "id": null,
                    "error": { "code": codes::PARSE_ERROR, "message": e.to_string() } });
                if outgoing.send(encode(&error)).is_err() {
                    break Ok(());
                }
                continue;
            }
        };
        workers.retain(|w| !w.is_finished());
        let permit = permits.acquire();
        let service = service.clone();
        let answer = outgoing.clone();
        let spawned = std::thread::Builder::new()
            .name("AcerToolkit RPC call".into())
            .spawn(move || {
                let _permit = permit;
                if let Some(response) = respond(service.as_ref(), &request) {
                    let _ = answer.send(encode(&response));
                }
            });
        match spawned {
            Ok(handle) => workers.push(handle),
            Err(error) => break Err(error),
        }
    };
    for worker in workers {
        let _ = worker.join();
    }
    drop(subscription);
    drop(outgoing);
    let _ = writing.join();
    outcome
}

/// The answer to one message; `None` for a notification (a call without an id runs, as in StreamJsonRpc, but isn't
/// answered; `$/cancelRequest` and the like are ignored).
pub fn respond(service: &dyn ToolkitService, request: &Value) -> Option<Value> {
    let id = request.get("id").cloned();
    let Some(method) = request.get("method").and_then(Value::as_str) else {
        return id.map(|id| {
            json!({ "jsonrpc": "2.0", "id": id,
                "error": { "code": codes::INVALID_REQUEST, "message": "A request without a method." } })
        });
    };
    if method.starts_with("$/") {
        return None;
    }
    let params = Params(request.get("params").cloned().unwrap_or(Value::Null));
    let outcome = dispatch(service, method, &params);
    let id = id?;
    Some(match outcome {
        Ok(result) => json!({ "jsonrpc": "2.0", "id": id, "result": result }),
        Err((code, message)) => json!({ "jsonrpc": "2.0", "id": id, "error": { "code": code, "message": message } }),
    })
}

type Outcome = Result<Value, (i64, String)>;

/// A call's arguments, by position or by name (the C# parameter names).
struct Params(Value);

impl Params {
    fn count(&self) -> usize {
        match &self.0 {
            Value::Array(items) => items.len(),
            Value::Object(named) => named.len(),
            _ => 0,
        }
    }

    fn raw(&self, index: usize, name: &str) -> Option<&Value> {
        match &self.0 {
            Value::Array(items) => items.get(index),
            Value::Object(named) => named.get(name).or_else(|| {
                named
                    .iter()
                    .find(|(key, _)| key.eq_ignore_ascii_case(name))
                    .map(|(_, value)| value)
            }),
            _ => None,
        }
    }
}

/// What the call needs to go further: its arguments read, or the answer already decided.
struct Call<'a> {
    method: &'a str,
    params: &'a Params,
}

impl Call<'_> {
    /// StreamJsonRpc's message when no method of this name takes these arguments.
    fn unfit(&self, reason: impl std::fmt::Display) -> (i64, String) {
        (
            codes::INVALID_PARAMS,
            format!(
                "Unable to find method '{}/{}' on {{no object}} for the following reasons: {reason}",
                self.method,
                self.params.count()
            ),
        )
    }

    fn get<T: DeserializeOwned>(&self, index: usize, name: &str) -> Result<T, (i64, String)> {
        let value = self
            .params
            .raw(index, name)
            .ok_or_else(|| self.unfit("An argument was not supplied for a required parameter."))?;
        T::deserialize(value).map_err(|e| {
            self.unfit(format!(
                "Deserializing JSON-RPC argument with name \"{name}\" and position {index} failed: {e}"
            ))
        })
    }

    /// An object argument: null is the method's `ArgumentNullException`.
    fn object<T: DeserializeOwned>(&self, index: usize, name: &str) -> Result<T, (i64, String)> {
        match self.get::<Option<T>>(index, name)? {
            Some(value) => Ok(value),
            None => Err((
                codes::INVOCATION_ERROR,
                format!("Value cannot be null. (Parameter '{name}')"),
            )),
        }
    }

    /// An enum argument: a number without a name is `Err(number)`.
    fn named<T: WireEnum>(&self, index: usize, name: &str) -> Result<Result<T, i64>, (i64, String)> {
        Ok(self.get::<Defined<T>>(index, name)?.known())
    }
}

fn done<T: Serialize>(result: ServiceResult<T>) -> Outcome {
    match result {
        Ok(value) => Ok(serde_json::to_value(&value).expect("contract types serialize")),
        Err(e) => Err((codes::INVOCATION_ERROR, e.0)),
    }
}

fn dispatch(service: &dyn ToolkitService, method: &str, params: &Params) -> Outcome {
    let Some((name, parameters)) = METHODS
        .iter()
        .find(|(name, _)| *name == method || name.strip_suffix("Async") == Some(method))
        .copied()
    else {
        return Err((
            codes::METHOD_NOT_FOUND,
            format!("No method by the name '{method}' is found."),
        ));
    };
    let call = Call { method, params };
    if params.count() > parameters.len() {
        return Err(call.unfit(format!(
            "AcerToolkit.Lib.Ipc.IToolkitService.{name}({}) parameter(s) (excluding any CancellationToken): {n} - {n}, but the request supplies {}",
            parameters.join(", "),
            params.count(),
            n = parameters.len(),
        )));
    }
    let s = service;
    match name {
        "GetSnapshotAsync" => done(s.get_snapshot()),
        "SetSettingsAsync" => done(s.set_settings(call.object(0, "settings")?)),
        "ImportSettingsAsync" => done(s.import_settings(call.object(0, "settings")?)),
        "ResetSettingsAsync" => done(s.reset_settings()),
        "ReadPowerModeAsync" => done(s.read_power_mode()),
        "SetPowerModeAsync" => match call.named::<OperatingMode>(0, "mode")? {
            Ok(mode) => done(s.set_power_mode(mode)),
            Err(number) => {
                log::info!("Power mode {number} isn't one this laptop has; ignored");
                Ok(Value::Null)
            }
        },
        "CyclePowerModeAsync" => done(s.cycle_power_mode()),
        "SetFanModeAsync" => {
            let mode = call.named::<FanMode>(0, "mode")?;
            let notify = call.get(1, "notify")?;
            match mode {
                Ok(mode) => done(s.set_fan_mode(mode, notify)),
                Err(_) => Ok(Value::Null),
            }
        }
        "GetCoolBoostAsync" => done(s.get_cool_boost()),
        "SetCoolBoostAsync" => done(s.set_cool_boost(call.get(0, "on")?)),
        "ApplyKeyboardPresetAsync" => done(s.apply_keyboard_preset(call.get(0, "preset")?, call.get(1, "notify")?)),
        "PreviewLightingAsync" => done(s.preview_lighting(call.object(0, "lighting")?)),
        "ReadLightingAsync" => done(s.read_lighting()),
        "GetProfileAsync" => done(s.get_profile()),
        "SetWindowsKeyEnabledAsync" => done(s.set_windows_key_enabled(call.get(0, "enabled")?)),
        "SetLcdOverdriveAsync" => done(s.set_lcd_overdrive(call.get(0, "on")?)),
        "GetBacklightAutoOffAsync" => done(s.get_backlight_auto_off()),
        "SetBacklightAutoOffAsync" => done(s.set_backlight_auto_off(call.get(0, "on")?)),
        "GetBatteryHealthAsync" => done(s.get_battery_health()),
        "SetChargeLimitAsync" => done(s.set_charge_limit(call.get(0, "on")?)),
        "SetCalibrationAsync" => done(s.set_calibration(call.get(0, "on")?)),
        "GetUsbChargingAsync" => done(s.get_usb_charging()),
        "SetUsbChargingAsync" => done(s.set_usb_charging(call.get(0, "on")?, call.get(1, "floor")?)),
        "GetBootAnimationAsync" => done(s.get_boot_animation()),
        "SetBootAnimationAsync" => done(s.set_boot_animation(call.get(0, "on")?)),
        "GetBootLogoAsync" => done(s.get_boot_logo()),
        "SetBootLogoAsync" => {
            let text: String = call.object(0, "image")?;
            let image = base64_bytes::deserialize(Value::String(text)).map_err(|e: serde_json::Error| {
                call.unfit(format!(
                    "Deserializing JSON-RPC argument with name \"image\" and position 0 failed: {e}"
                ))
            })?;
            done(s.set_boot_logo(image))
        }
        "RestoreBootLogoAsync" => done(s.restore_boot_logo()),
        "GetGpuModeAsync" => done(s.get_gpu_mode()),
        "SetGpuModeAsync" => match call.named::<GpuMode>(0, "mode")? {
            Ok(mode) => done(s.set_gpu_mode(mode)),
            Err(_) => Ok(Value::Bool(false)),
        },
        "ReadGpuClocksAsync" => done(s.read_gpu_clocks()),
        "GetGpuProcessesAsync" => done(s.get_gpu_processes()),
        "RunRuleAsync" => done(s.run_rule(call.object(0, "rule")?)),
        _ => unreachable!("every method of METHODS is dispatched"),
    }
}
