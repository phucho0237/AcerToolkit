// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later, as the C# Hardware/AcerDevice.cs.
//! Typed access to the Acer gaming firmware of the Nitro 5 AN515-57 (C#'s `AcerDevice`). Reads give `None` and writes
//! `false` when the firmware refuses a call, so unsupported features degrade instead of failing. Access denied is the
//! one error that comes out (`Err`), because it means the whole service lacks the rights it needs.

use std::thread;
use std::time::Duration;

use acertoolkit_contract::hardware::{BatteryHealthStatus, GpuMode, OperatingMode, SensorId, UsbChargingState};
use acertoolkit_contract::wire::WireEnum;

use super::acer_protocol::*;
use super::battery_protocol::{self, BatteryFunction};
use super::keyboard_protocol::{self, RgbColor};
use super::wmi::{Argument, Outputs, Transport, WmiError, WmiResult};

/// Firmware settle time Acer's service waits after lighting writes.
const LIGHTING_SETTLE: Duration = Duration::from_millis(30);

/// Only access denied comes out of a call; any other failure is the firmware refusing (C#'s `catch (AcerWmiException)`).
fn shielded<T>(result: WmiResult<T>) -> WmiResult<Option<T>> {
    match result {
        Ok(value) => Ok(Some(value)),
        Err(WmiError::AccessDenied) => Err(WmiError::AccessDenied),
        Err(WmiError::Failed(_)) => Ok(None),
    }
}

pub struct AcerDevice {
    transport: Box<dyn Transport>,
    settle: Duration,
}

impl AcerDevice {
    pub fn new(transport: Box<dyn Transport>) -> Self {
        AcerDevice {
            transport,
            settle: LIGHTING_SETTLE,
        }
    }

    /// Tests: no wait after lighting writes.
    #[doc(hidden)]
    pub fn without_settling(mut self) -> Self {
        self.settle = Duration::ZERO;
        self
    }

    pub fn transport(&mut self) -> &mut dyn Transport {
        self.transport.as_mut()
    }

    pub fn consecutive_failures(&self) -> u32 {
        self.transport.consecutive_failures()
    }

    pub fn is_present(&mut self) -> WmiResult<bool> {
        self.transport.is_class_available(GAMING_CLASS)
    }

    // --- sensors -----------------------------------------------------------------------------------------------------

    pub fn read_sensor(&mut self, id: SensorId) -> WmiResult<Option<i32>> {
        Ok(self
            .get(GAMING_CLASS, "GetGamingSysInfo", sensor_read_input(id))?
            .map(sensor_value))
    }

    // --- fans --------------------------------------------------------------------------------------------------------

    pub fn set_fan_behavior(&mut self, settings: &[(FanChannel, FanBehavior)]) -> WmiResult<bool> {
        if settings.is_empty() {
            return Ok(false);
        }
        self.set(GAMING_CLASS, "SetGamingFanBehavior", fan_behavior_input(settings))
    }

    pub fn set_fan_speed(&mut self, fan: FanChannel, percent: i32) -> WmiResult<bool> {
        self.set(GAMING_CLASS, "SetGamingFanSpeed", fan_speed_input(fan, percent))
    }

    pub fn get_fan_behavior(&mut self, fan: FanChannel) -> WmiResult<Option<FanBehavior>> {
        Ok(self
            .get(GAMING_CLASS, "GetGamingFanBehavior", fan_behavior_query(fan))?
            .and_then(|output| fan_behavior_value(output, fan)))
    }

    pub fn get_fan_boost(&mut self, fan: FanChannel) -> WmiResult<Option<i32>> {
        Ok(self
            .get(GAMING_CLASS, "GetGamingFanSpeed", fan_boost_query(fan))?
            .map(fan_boost_value)
            .filter(|b| *b <= 100))
    }

    // --- CoolBoost ---------------------------------------------------------------------------------------------------

    pub fn get_cool_boost(&mut self) -> WmiResult<Option<bool>> {
        Ok(self
            .get(ACTION_CLASS, "GetFunction", COOL_BOOST_GET_INPUT)?
            .map(cool_boost_value))
    }

    pub fn set_cool_boost(&mut self, on: bool) -> WmiResult<bool> {
        self.set(ACTION_CLASS, "SetFunction", cool_boost_set_input(on))
    }

    // --- battery and USB charging ------------------------------------------------------------------------------------

    pub fn get_battery_health(&mut self) -> WmiResult<Option<BatteryHealthStatus>> {
        Ok(self
            .call(
                BATTERY_CLASS,
                "GetBatteryHealthControlStatus",
                &battery_protocol::status_arguments(),
            )?
            .and_then(|outputs| battery_protocol::decode_status(&outputs)))
    }

    pub fn set_battery_function(&mut self, function: BatteryFunction, on: bool) -> WmiResult<bool> {
        Ok(self
            .call(
                BATTERY_CLASS,
                "SetBatteryHealthControl",
                &battery_protocol::set_arguments(function, on),
            )?
            .is_some_and(|outputs| battery_protocol::set_succeeded(&outputs)))
    }

    pub fn get_battery_boost(&mut self) -> WmiResult<Option<bool>> {
        Ok(self
            .get(GAMING_CLASS, "GetGamingSysInfo", BATTERY_STATUS_QUERY)?
            .map(battery_boost_value))
    }

    pub fn get_usb_charging(&mut self) -> WmiResult<Option<UsbChargingState>> {
        Ok(self
            .get(ACTION_CLASS, "GetFunction", USB_CHARGING_QUERY)?
            .map(usb_charging_value))
    }

    pub fn set_usb_charging(&mut self, on: bool, floor: i32) -> WmiResult<bool> {
        if !USB_CHARGING_FLOORS.contains(&floor) {
            return Ok(false);
        }
        self.set(ACTION_CLASS, "SetFunction", usb_charging_input(on, floor))
    }

    // --- operating mode / GPU mode -----------------------------------------------------------------------------------

    pub fn get_operating_mode(&mut self) -> WmiResult<Option<OperatingMode>> {
        Ok(self
            .get_misc(MiscSetting::OperatingMode)?
            .and_then(|v| OperatingMode::from_number(i64::from(v))))
    }

    /// The AN515-57 (V1.17) moves the Intel DTT profile index from where it is (Quiet one down, Performance one up,
    /// Turbo two up) and only Balanced sets it, so every mode goes out from Balanced; a failed reset leaves the target
    /// unsent.
    pub fn set_operating_mode(&mut self, mode: OperatingMode) -> WmiResult<bool> {
        if mode != OperatingMode::Balanced
            && !self.set_misc(MiscSetting::OperatingMode, OperatingMode::Balanced as u8)?
        {
            return Ok(false);
        }
        self.set_misc(MiscSetting::OperatingMode, mode as u8)
    }

    pub fn get_supported_operating_modes(&mut self) -> WmiResult<Option<Vec<OperatingMode>>> {
        Ok(self
            .get(
                GAMING_CLASS,
                "GetGamingMiscSetting",
                misc_get_input(MiscSetting::SupportedOperatingModes),
            )?
            .map(decode_operating_mode_mask))
    }

    pub fn get_gpu_mode(&mut self) -> WmiResult<Option<GpuMode>> {
        Ok(self
            .get_misc(MiscSetting::GpuMode)?
            .and_then(|v| GpuMode::from_number(i64::from(v))))
    }

    /// Takes effect after a reboot. Status 8 is taken as done too, as C# takes it.
    pub fn set_gpu_mode(&mut self, mode: GpuMode) -> WmiResult<bool> {
        Ok(self
            .raw(
                GAMING_CLASS,
                "SetGamingMiscSetting",
                misc_set_input(MiscSetting::GpuMode, mode as u8),
            )?
            .is_some_and(|output| matches!(status(output), 0 | 8)))
    }

    pub fn get_boot_animation(&mut self) -> WmiResult<Option<bool>> {
        Ok(self.get_misc(MiscSetting::BootAnimation)?.and_then(on_off))
    }

    pub fn set_boot_animation(&mut self, on: bool) -> WmiResult<bool> {
        self.set_misc(MiscSetting::BootAnimation, u8::from(on))
    }

    pub fn get_custom_boot_logo(&mut self) -> WmiResult<Option<bool>> {
        Ok(self.get_misc(MiscSetting::CustomBootLogo)?.and_then(on_off))
    }

    pub fn set_custom_boot_logo(&mut self, on: bool) -> WmiResult<bool> {
        self.set_misc(MiscSetting::CustomBootLogo, u8::from(on))
    }

    pub fn get_misc(&mut self, setting: MiscSetting) -> WmiResult<Option<u8>> {
        Ok(self
            .get(GAMING_CLASS, "GetGamingMiscSetting", misc_get_input(setting))?
            .map(misc_value))
    }

    pub fn set_misc(&mut self, setting: MiscSetting, value: u8) -> WmiResult<bool> {
        self.set(GAMING_CLASS, "SetGamingMiscSetting", misc_set_input(setting, value))
    }

    // --- keyboard lighting -------------------------------------------------------------------------------------------

    /// `payload`: the 16-byte record (`keyboard_protocol::backlight_payload`).
    pub fn set_keyboard_backlight(&mut self, payload: &[u8]) -> WmiResult<bool> {
        let result = shielded(
            self.transport
                .invoke_array(GAMING_CLASS, "SetGamingKBBacklight", Some(payload)),
        )?;
        thread::sleep(self.settle);
        Ok(result.is_some_and(|r| is_ok(r.status)))
    }

    /// The current backlight record, or `None`. The AN515-57's method takes no input.
    pub fn get_keyboard_backlight(&mut self) -> WmiResult<Option<Vec<u8>>> {
        Ok(
            shielded(self.transport.invoke_array(GAMING_CLASS, "GetGamingKBBacklight", None))?
                .filter(|r| is_ok(r.status))
                .and_then(|r| r.data)
                .filter(|data| data.len() >= 8),
        )
    }

    pub fn set_zone_color(&mut self, zone: usize, color: RgbColor) -> WmiResult<bool> {
        let ok = self.set(
            GAMING_CLASS,
            "SetGamingRgbKb",
            keyboard_protocol::zone_color_input(zone, color),
        )?;
        thread::sleep(self.settle);
        Ok(ok)
    }

    /// Switches the keyboard's zones on or off (`SetGamingLED`), as OpenSense does before a static colour.
    pub fn set_zones_enabled(&mut self, zones_on: &[bool]) -> WmiResult<bool> {
        let ok = self.set(
            GAMING_CLASS,
            "SetGamingLED",
            keyboard_protocol::zone_enable_input(zones_on),
        )?;
        thread::sleep(self.settle);
        Ok(ok)
    }

    pub fn get_zone_color(&mut self, zone: usize) -> WmiResult<Option<RgbColor>> {
        Ok(self
            .get(
                GAMING_CLASS,
                "GetGamingRgbKb",
                keyboard_protocol::zone_color_query(zone),
            )?
            .map(keyboard_protocol::zone_color_value))
    }

    // --- keyboard / display settings ---------------------------------------------------------------------------------

    /// (brightness %, auto-off seconds).
    pub fn get_backlight_timeout(&mut self) -> WmiResult<Option<(i32, i32)>> {
        Ok(self
            .get(
                ACTION_CLASS,
                "GetFunction",
                keyboard_protocol::backlight_timeout_query(keyboard_protocol::BACKLIGHT_HOTKEY),
            )?
            .map(|output| {
                (
                    keyboard_protocol::backlight_brightness_value(output),
                    keyboard_protocol::backlight_timeout_value(output),
                )
            }))
    }

    pub fn set_backlight_timeout(&mut self, brightness: i32, timeout_seconds: i32) -> WmiResult<bool> {
        self.set(
            ACTION_CLASS,
            "SetFunction",
            keyboard_protocol::backlight_timeout_input(
                keyboard_protocol::BACKLIGHT_HOTKEY,
                brightness,
                timeout_seconds,
            ),
        )
    }

    pub fn get_gaming_profile(&mut self) -> WmiResult<Option<u64>> {
        self.get(GAMING_CLASS, "GetGamingProfile", keyboard_protocol::PROFILE_QUERY)
    }

    pub fn set_windows_key_enabled(&mut self, enabled: bool) -> WmiResult<bool> {
        self.set(
            GAMING_CLASS,
            "SetGamingProfile",
            keyboard_protocol::windows_key_input(enabled),
        )
    }

    pub fn set_lcd_overdrive(&mut self, on: bool) -> WmiResult<bool> {
        self.set(
            GAMING_CLASS,
            "SetGamingProfile",
            keyboard_protocol::lcd_overdrive_input(on),
        )
    }

    // --- raw access --------------------------------------------------------------------------------------------------

    /// A call's raw output, or `None` if it failed. The status isn't checked.
    pub fn raw(&mut self, class: &str, method: &str, input: u64) -> WmiResult<Option<u64>> {
        shielded(self.transport.invoke(class, method, input))
    }

    /// The outputs of a call with named parameters, or `None` if it failed.
    pub fn call(&mut self, class: &str, method: &str, inputs: &[Argument]) -> WmiResult<Option<Outputs>> {
        shielded(self.transport.invoke_named(class, method, inputs))
    }

    fn get(&mut self, class: &str, method: &str, input: u64) -> WmiResult<Option<u64>> {
        Ok(self.raw(class, method, input)?.filter(|output| is_ok(*output)))
    }

    fn set(&mut self, class: &str, method: &str, input: u64) -> WmiResult<bool> {
        Ok(self.raw(class, method, input)?.is_some_and(is_ok))
    }
}

fn on_off(value: u8) -> Option<bool> {
    match value {
        0 => Some(false),
        1 => Some(true),
        _ => None,
    }
}
