// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later, as the C# Hardware/Enums.cs.
//! The firmware's values as they cross the pipe (AcerToolkit.Lib's `Hardware` namespace), and what the firmware of this
//! laptop answers (`DeviceCapabilities`).

use serde::{Deserialize, Serialize};

use crate::wire::{dotnet_double, wire_enum};

wire_enum! {
    /// Sensor ids understood by `GetGamingSysInfo`.
    pub enum SensorId: u8 {
        CpuTemperature = 1,
        CpuFanSpeed = 2,
        SystemTemperature = 3,
        GpuFanSpeed = 6,
        GpuTemperature = 10,
    }
}

wire_enum! {
    /// Firmware operating modes (misc 0x0B); the values are the firmware's.
    pub enum OperatingMode: u8 {
        Quiet = 0,
        Balanced = 1,
        Performance = 4,
        Turbo = 5,
    }
}

wire_enum! {
    /// GPU (MUX) mode; the values are the firmware's.
    pub enum GpuMode: u8 {
        Hybrid = 1,
        Discrete = 2,
    }
}

wire_enum! {
    /// Keyboard backlight effects understood by `SetGamingKBBacklight`.
    #[derive(Default)]
    pub enum KeyboardEffect: u8 {
        #[default]
        Static = 0,
        Breathing = 1,
        Neon = 2,
        Wave = 3,
        Shifting = 4,
        Zoom = 5,
        Meteor = 6,
        Twinkling = 7,
    }
}

wire_enum! {
    /// Wave's and Shifting's direction byte.
    #[derive(Default)]
    pub enum KeyboardDirection: u8 {
        #[default]
        Right = 1,
        Left = 2,
    }
}

/// Power-off USB charging as the firmware has it: on or off, and the battery level it stops at (null: none set).
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct UsbChargingState {
    pub on: bool,
    pub floor: Option<i32>,
}

/// What the battery supports and what is on.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct BatteryHealthStatus {
    pub health_mode_supported: bool,
    pub calibration_supported: bool,
    pub health_mode: bool,
    pub calibrating: bool,
}

/// What the firmware of this laptop answers. Probed once at start; every probe is a read.
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct DeviceCapabilities {
    pub firmware_present: bool,
    pub access_denied: bool,
    pub sensors: Vec<SensorId>,
    pub fan_control: bool,
    pub cool_boost: bool,
    pub operating_modes: Vec<OperatingMode>,
    pub gpu_switch: bool,
    pub rgb_keyboard: bool,
    pub backlight_auto_off: bool,
    pub windows_key_lock: bool,
    pub lcd_overdrive: bool,
    pub battery_charge_limit: bool,
    pub battery_calibration: bool,
    pub usb_charging: bool,
    pub battery_boost_flag: bool,
    pub boot_animation: bool,
    /// The BIOS setup has a switch for showing a custom boot logo (misc setting 0x08 answers 0 or 1).
    pub custom_boot_logo_switch: bool,
    /// The gaming SMBIOS record 0x0D says the firmware shows a custom boot logo from FIOEM.
    pub custom_boot_logo_record: bool,
    /// The gaming interface version from SMBIOS, e.g. 2.83.
    #[serde(with = "dotnet_double::option")]
    pub gaming_interface_version: Option<f64>,
    pub diagnostics: String,
}

impl DeviceCapabilities {
    pub fn has_sensor(&self, id: SensorId) -> bool {
        self.sensors.contains(&id)
    }
}
