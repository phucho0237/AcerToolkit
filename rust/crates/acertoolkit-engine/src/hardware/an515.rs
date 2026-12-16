//! A fake Nitro 5 AN515-57 for tests: a firmware with state, answering every call the service makes as the laptop's
//! firmware does (as far as the C# logs and OpenSense tell). Tests read and change its state through the shared handle.

use std::sync::{Arc, Mutex, MutexGuard};

use acertoolkit_contract::hardware::{OperatingMode, SensorId};

use super::acer_protocol::*;
use super::fake::{Answer, Call, FakeTransport, Input, Model};
use super::keyboard_protocol::{self, RgbColor};
use super::wmi::{Arg, ArrayResult, Output, Outputs, WmiResult};

/// The firmware's state.
#[derive(Clone, Debug)]
pub struct Firmware {
    pub classes: Vec<&'static str>,
    pub sensors: Vec<(SensorId, i32)>,
    /// The answer to `GetGamingSysInfo(0x00)`.
    pub sensor_mask: u64,
    /// By fan: CPU, then GPU.
    pub behaviors: [FanBehavior; 2],
    pub boosts: [i32; 2],
    pub cool_boost: bool,
    /// The answer to the USB charging query.
    pub usb: u64,
    pub backlight_brightness: i32,
    pub backlight_timeout: i32,
    pub profile: u64,
    pub operating_mode: u8,
    /// The answer to misc 0x0A, before the shift.
    pub operating_modes_mask: u16,
    pub gpu_mode_support: u8,
    pub gpu_mode: u8,
    pub boot_animation: u8,
    pub custom_boot_logo: u8,
    pub keyboard: Vec<u8>,
    pub zones: [RgbColor; 4],
    pub zones_on: u64,
    pub battery_boost: bool,
    pub health_mode: bool,
    pub calibrating: bool,
    /// Every operating mode set, in order.
    pub modes_set: Vec<u8>,
}

impl Default for Firmware {
    fn default() -> Self {
        let mut keyboard = vec![0u8; 16];
        keyboard[..8].copy_from_slice(&[0, 4, 100, 0, 1, 255, 255, 255]);
        Firmware {
            classes: vec![GAMING_CLASS, ACTION_CLASS, BATTERY_CLASS],
            sensors: vec![
                (SensorId::CpuTemperature, 52),
                (SensorId::CpuFanSpeed, 2300),
                (SensorId::SystemTemperature, 41),
                (SensorId::GpuFanSpeed, 0),
                (SensorId::GpuTemperature, 0),
            ],
            sensor_mask: 0x2_2700_0000,
            behaviors: [FanBehavior::Auto; 2],
            boosts: [0; 2],
            cool_boost: false,
            usb: 0x6400,
            backlight_brightness: 100,
            backlight_timeout: 0,
            profile: 0x0100_0000,
            operating_mode: OperatingMode::Balanced as u8,
            operating_modes_mask: 1 << OperatingMode::Quiet as u8
                | 1 << OperatingMode::Balanced as u8
                | 1 << OperatingMode::Performance as u8,
            gpu_mode_support: 1,
            gpu_mode: 1,
            boot_animation: 1,
            custom_boot_logo: 0,
            keyboard,
            zones: [RgbColor::WHITE; 4],
            zones_on: 0x0F,
            battery_boost: false,
            health_mode: false,
            calibrating: false,
            modes_set: Vec::new(),
        }
    }
}

/// The model; clones share the firmware.
#[derive(Clone, Default)]
pub struct An515(Arc<Mutex<Firmware>>);

const REFUSED: u64 = 0x01;

impl An515 {
    /// A transport answering as the laptop, and the firmware behind it.
    pub fn transport() -> (FakeTransport, An515) {
        let model = An515::default();
        (FakeTransport::with_model(model.clone()), model)
    }

    pub fn firmware(&self) -> MutexGuard<'_, Firmware> {
        self.0.lock().unwrap_or_else(|e| e.into_inner())
    }

    pub fn set_sensor(&self, id: SensorId, value: i32) {
        let mut firmware = self.firmware();
        if let Some(entry) = firmware.sensors.iter_mut().find(|(s, _)| *s == id) {
            entry.1 = value;
        }
    }
}

fn fan_index(fan: FanChannel) -> usize {
    match fan.id {
        FanId::Cpu => 0,
        FanId::Gpu => 1,
    }
}

fn int(output: u64) -> Option<WmiResult<Answer>> {
    Some(Ok(Answer::Int(output)))
}

impl Firmware {
    fn misc(&self, id: u64) -> Option<u64> {
        Some(match id {
            0x02 => u64::from(self.gpu_mode),
            0x06 => u64::from(self.boot_animation),
            0x08 => u64::from(self.custom_boot_logo),
            0x09 => u64::from(self.gpu_mode_support),
            0x0A => u64::from(self.operating_modes_mask),
            0x0B => u64::from(self.operating_mode),
            _ => return None,
        })
    }

    fn set_misc(&mut self, id: u64, value: u8) -> bool {
        match id {
            0x02 => self.gpu_mode = value,
            0x06 => self.boot_animation = value,
            0x08 => self.custom_boot_logo = value,
            0x0B => {
                if OperatingMode::ALL.iter().all(|m| *m as u8 != value) {
                    return false;
                }
                self.operating_mode = value;
                self.modes_set.push(value);
            }
            _ => return false,
        }
        true
    }

    fn gaming(&mut self, method: &str, input: u64) -> Option<u64> {
        let low = input & 0xFF;
        Some(match method {
            "GetGamingSysInfo" => match low {
                0x00 => self.sensor_mask,
                0x01 => {
                    let id = (input >> 8) & 0xFF;
                    match self.sensors.iter().find(|(s, _)| *s as u64 == id) {
                        Some((_, value)) => (*value as u64 & 0xFFFF) << 8,
                        None => REFUSED,
                    }
                }
                0x02 => u64::from(self.battery_boost) << 40,
                _ => REFUSED,
            },
            "GetGamingFanBehavior" => FanChannel::ALL
                .iter()
                .filter(|f| input & 1 << f.group_bit != 0)
                .fold(0, |out, f| {
                    out | (self.behaviors[fan_index(*f)] as u64) << (8 + 2 * f.group_bit)
                }),
            "SetGamingFanBehavior" => {
                for fan in FanChannel::ALL {
                    if input & 1 << fan.group_bit != 0 {
                        match FanBehavior::from_value((input >> (16 + 2 * fan.group_bit)) & 3) {
                            Some(behavior) => self.behaviors[fan_index(fan)] = behavior,
                            None => return Some(REFUSED),
                        }
                    }
                }
                0
            }
            "SetGamingFanSpeed" => match FanChannel::ALL.iter().find(|f| u64::from(f.speed_id) == low) {
                Some(fan) => {
                    self.boosts[fan_index(*fan)] = ((input >> 8) & 0xFF) as i32;
                    0
                }
                None => REFUSED,
            },
            "GetGamingFanSpeed" => match FanChannel::ALL.iter().find(|f| u64::from(f.speed_id) == low) {
                Some(fan) => (self.boosts[fan_index(*fan)] as u64) << 8,
                None => REFUSED,
            },
            "GetGamingMiscSetting" => match self.misc(low) {
                Some(value) => value << 8,
                None => REFUSED,
            },
            "SetGamingMiscSetting" => {
                if self.set_misc(low, ((input >> 8) & 0xFF) as u8) {
                    0
                } else {
                    REFUSED
                }
            }
            "GetGamingRgbKb" => match low.trailing_zeros() {
                zone @ 0..4 => {
                    let c = self.zones[zone as usize];
                    u64::from(c.r) << 8 | u64::from(c.g) << 16 | u64::from(c.b) << 24
                }
                _ => REFUSED,
            },
            "SetGamingRgbKb" => match low.trailing_zeros() {
                zone @ 0..4 => {
                    self.zones[zone as usize] = keyboard_protocol::zone_color_value(input);
                    0
                }
                _ => REFUSED,
            },
            "SetGamingLED" => {
                self.zones_on = (input >> 40) & 0x0F;
                0
            }
            "GetGamingProfile" => self.profile,
            "SetGamingProfile" => match low {
                0x02 => {
                    self.profile = self.profile & !(0xFF << 24) | ((input >> 24) & 0xFF) << 24;
                    0
                }
                0x10 => {
                    self.profile = self.profile & !(0xFF << 48) | ((input >> 48) & 0xFF) << 48;
                    0
                }
                _ => REFUSED,
            },
            _ => return None,
        })
    }

    fn action(&mut self, method: &str, input: u64) -> Option<u64> {
        let timeout_query = keyboard_protocol::backlight_timeout_query(keyboard_protocol::BACKLIGHT_HOTKEY);
        Some(match (method, input & 0xFF) {
            ("GetFunction", _) if input == COOL_BOOST_GET_INPUT => u64::from(self.cool_boost) << 8,
            ("GetFunction", _) if input == USB_CHARGING_QUERY => self.usb,
            ("GetFunction", _) if input == timeout_query => {
                (self.backlight_brightness as u64) << 32 | (self.backlight_timeout as u64) << 40
            }
            ("SetFunction", 0x07) => {
                self.cool_boost = (input >> 16) & 0xFF == 1;
                0
            }
            ("SetFunction", 0x04) => {
                self.usb = input & !0xFF;
                0
            }
            ("SetFunction", 0x02) if (input >> 8) & 0xFF == u64::from(keyboard_protocol::BACKLIGHT_HOTKEY) => {
                self.backlight_brightness = ((input >> 32) & 0xFF) as i32;
                self.backlight_timeout = ((input >> 40) & 0xFF) as i32;
                0
            }
            ("GetFunction" | "SetFunction", _) => REFUSED,
            _ => return None,
        })
    }

    fn battery(&mut self, method: &str, inputs: &[super::wmi::Argument]) -> Option<Outputs> {
        let arg = |name: &str| {
            inputs.iter().find(|a| a.name == name).and_then(|a| match a.value {
                Arg::Int(v) => Some(v),
                _ => None,
            })
        };
        match method {
            "GetBatteryHealthControlStatus" => Some(Outputs(vec![
                ("uFunctionList".into(), Output::Int(3)),
                (
                    "uFunctionStatus".into(),
                    Output::Bytes(vec![u8::from(self.health_mode), u8::from(self.calibrating), 0, 0, 0]),
                ),
                ("uReturn".into(), Output::Bytes(vec![0, 0])),
            ])),
            "SetBatteryHealthControl" => {
                let on = arg("uFunctionStatus") == Some(1);
                match arg("uFunctionMask") {
                    Some(1) => self.health_mode = on,
                    Some(2) => self.calibrating = on,
                    _ => return Some(Outputs(vec![("uReturn".into(), Output::Int(1))])),
                }
                Some(Outputs(vec![("uReturn".into(), Output::Int(0))]))
            }
            _ => None,
        }
    }
}

impl Model for An515 {
    fn answer(&mut self, call: &Call) -> Option<WmiResult<Answer>> {
        let mut firmware = self.firmware();
        match (&call.input, call.class.as_str()) {
            (Input::ClassAvailable, class) => Some(Ok(Answer::Present(firmware.classes.contains(&class)))),
            (Input::Int(input), GAMING_CLASS) => int(firmware.gaming(&call.method, *input)?),
            (Input::Int(input), ACTION_CLASS) => int(firmware.action(&call.method, *input)?),
            (Input::Array(input), GAMING_CLASS) => match (call.method.as_str(), input) {
                ("GetGamingKBBacklight", None) => Some(Ok(Answer::Array(ArrayResult {
                    status: 0,
                    data: Some(firmware.keyboard.clone()),
                }))),
                ("SetGamingKBBacklight", Some(payload)) if payload.len() == 16 => {
                    firmware.keyboard = payload.clone();
                    Some(Ok(Answer::Array(ArrayResult { status: 0, data: None })))
                }
                _ => None,
            },
            (Input::Named(inputs), BATTERY_CLASS) => Some(Ok(Answer::Named(firmware.battery(&call.method, inputs)?))),
            _ => None,
        }
    }
}
