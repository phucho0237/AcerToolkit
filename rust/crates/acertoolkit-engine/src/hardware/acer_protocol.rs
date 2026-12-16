// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later, as the C# Hardware/AcerProtocol.cs,
// FanChannel.cs and Enums.cs.
//! Bit-level encoding of the Acer gaming WMI interface, as measured on the Nitro 5 AN515-57 (C#'s `AcerProtocol`), and
//! the fans as the firmware addresses them (`FanChannel`). Pure functions.

use acertoolkit_contract::hardware::{OperatingMode, SensorId, UsbChargingState};

pub const GAMING_CLASS: &str = "AcerGamingFunction";
pub const ACTION_CLASS: &str = "APGeAction";
/// Battery charge limit and calibration; its methods take named parameters (see `battery_protocol`).
pub const BATTERY_CLASS: &str = "BatteryControl";
/// The firmware's event class (see `firmware_events`).
pub const EVENT_CLASS: &str = "APGeEvent";

/// Bits 0-7 of every output are a status code; 0 is success.
pub fn status(output: u64) -> u8 {
    (output & 0xFF) as u8
}

pub fn is_ok(output: u64) -> bool {
    status(output) == 0
}

// --- sensors ---------------------------------------------------------------------------------------------------------

pub const SUPPORTED_SENSORS_QUERY: u64 = 0x00;

pub fn sensor_read_input(id: SensorId) -> u64 {
    0x01 | (id as u64) << 8
}

pub fn sensor_value(output: u64) -> i32 {
    ((output >> 8) & 0xFFFF) as i32
}

// --- fans ------------------------------------------------------------------------------------------------------------

/// A fan's behaviour as `SetGamingFanBehavior` encodes it.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum FanBehavior {
    Auto = 1,
    Max = 2,
    Custom = 3,
}

impl FanBehavior {
    pub fn from_value(value: u64) -> Option<Self> {
        match value {
            1 => Some(FanBehavior::Auto),
            2 => Some(FanBehavior::Max),
            3 => Some(FanBehavior::Custom),
            _ => None,
        }
    }

    pub fn name(self) -> &'static str {
        match self {
            FanBehavior::Auto => "Auto",
            FanBehavior::Max => "Max",
            FanBehavior::Custom => "Custom",
        }
    }
}

/// The fans of the AN515-57.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub enum FanId {
    Cpu,
    Gpu,
}

/// A fan as the firmware addresses it: its RPM sensor, its bit in the behaviour mask and its speed id.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct FanChannel {
    pub id: FanId,
    pub name: &'static str,
    pub rpm_sensor: SensorId,
    pub temperature_sensor: SensorId,
    pub group_bit: u32,
    pub speed_id: u8,
}

impl FanChannel {
    pub const CPU: FanChannel = FanChannel {
        id: FanId::Cpu,
        name: "CPU",
        rpm_sensor: SensorId::CpuFanSpeed,
        temperature_sensor: SensorId::CpuTemperature,
        group_bit: 0,
        speed_id: 1,
    };
    pub const GPU: FanChannel = FanChannel {
        id: FanId::Gpu,
        name: "GPU",
        rpm_sensor: SensorId::GpuFanSpeed,
        temperature_sensor: SensorId::GpuTemperature,
        group_bit: 3,
        speed_id: 4,
    };
    pub const ALL: [FanChannel; 2] = [Self::CPU, Self::GPU];

    pub fn get(id: FanId) -> FanChannel {
        match id {
            FanId::Cpu => Self::CPU,
            FanId::Gpu => Self::GPU,
        }
    }

    /// Highest speed the AN515-57's fans reach on Max (used to scale the RPM bars).
    pub const MAX_RPM: i32 = 6000;
}

/// Each fan's behaviour sits at bits `16 + 2 × group bit` (CPU 16–17, GPU 22–23).
pub fn fan_behavior_input(settings: &[(FanChannel, FanBehavior)]) -> u64 {
    let (mut mask, mut modes) = (0u64, 0u64);
    for (fan, behavior) in settings {
        mask |= 1 << fan.group_bit;
        modes |= (*behavior as u64) << (16 + 2 * fan.group_bit);
    }
    mask | modes
}

/// `SetGamingFanSpeed` for a fan on Custom. The percentage is a boost over Auto: the firmware keeps its own curve and
/// moves the fan that far towards full speed (0 % = Auto, 100 % = Max; on the AN515-57 Custom 40 % turned Auto's 3890
/// rpm into 4690 of 5880).
pub fn fan_speed_input(fan: FanChannel, percent: i32) -> u64 {
    u64::from(fan.speed_id) | (percent.clamp(0, 100) as u64) << 8
}

/// The EC's resolution on the AN515-57: 0–9 % boosts nothing, 95 % acts as 90 %.
pub const FAN_SPEED_STEP: i32 = 10;

/// The nearest step, halves away from zero (C#'s `MidpointRounding.AwayFromZero`).
pub fn nearest_fan_speed(percent: i32) -> i32 {
    (f64::from(percent.clamp(0, 100)) / f64::from(FAN_SPEED_STEP)).round() as i32 * FAN_SPEED_STEP
}

pub fn fan_behavior_query(fan: FanChannel) -> u64 {
    1 << fan.group_bit
}

pub fn fan_behavior_value(output: u64, fan: FanChannel) -> Option<FanBehavior> {
    FanBehavior::from_value((output >> (8 + 2 * fan.group_bit)) & 0x3)
}

pub fn fan_boost_query(fan: FanChannel) -> u64 {
    u64::from(fan.speed_id)
}

pub fn fan_boost_value(output: u64) -> i32 {
    ((output >> 8) & 0xFF) as i32
}

// --- CoolBoost (APGeAction function 7) --------------------------------------------------------------------------------

pub const COOL_BOOST_GET_INPUT: u64 = 0x0207;

pub fn cool_boost_set_input(on: bool) -> u64 {
    0x07 | u64::from(on) << 16
}

pub fn cool_boost_value(output: u64) -> bool {
    (output >> 8) & 0xFF == 1
}

// --- power-off USB charging (APGeAction function 4) ------------------------------------------------------------------

pub const USB_CHARGING_QUERY: u64 = 0x04;

/// Battery levels at which charging over USB stops while the laptop is off.
pub const USB_CHARGING_FLOORS: [i32; 3] = [10, 20, 30];
pub const DEFAULT_USB_CHARGING_FLOOR: i32 = 30;

const USB_CHARGING_ON: u64 = 0x0F;
const USB_CHARGING_OFF: u64 = 0x1F;

pub fn usb_charging_input(on: bool, floor: i32) -> u64 {
    USB_CHARGING_QUERY | (if on { USB_CHARGING_ON } else { USB_CHARGING_OFF }) << 8 | (floor as u64) << 16
}

/// Only state 0x0F is on. The AN515-57 answers 0x6400 until it is first set: state 0x64, no floor.
pub fn usb_charging_value(output: u64) -> UsbChargingState {
    let floor = ((output >> 16) & 0xFF) as i32;
    UsbChargingState {
        on: (output >> 8) & 0xFF == USB_CHARGING_ON,
        floor: USB_CHARGING_FLOORS.contains(&floor).then_some(floor),
    }
}

// --- battery status (GetGamingSysInfo 0x02) ---------------------------------------------------------------------------

pub const BATTERY_STATUS_QUERY: u64 = 0x02;

/// The battery-boost flag, byte 5: 1 while the battery can add to the adapter's power.
pub fn battery_boost_value(output: u64) -> bool {
    (output >> 40) & 0xFF == 1
}

// --- misc settings -----------------------------------------------------------------------------------------------------

/// Setting ids for `Get/SetGamingMiscSetting`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum MiscSetting {
    GpuMode = 0x02,
    /// The firmware's animation and sound at power-on: 1 on, 0 off.
    BootAnimation = 0x06,
    /// The BIOS setup's switch for a custom boot logo: 1 shows the picture in \EFI\OEM, 0 hides it.
    CustomBootLogo = 0x08,
    GpuModeSupport = 0x09,
    SupportedOperatingModes = 0x0A,
    OperatingMode = 0x0B,
}

pub fn misc_get_input(setting: MiscSetting) -> u64 {
    setting as u64
}

pub fn misc_set_input(setting: MiscSetting, value: u8) -> u64 {
    setting as u64 | u64::from(value) << 8
}

pub fn misc_value(output: u64) -> u8 {
    ((output >> 8) & 0xFF) as u8
}

/// Operating modes whose bit is set in a supported-modes mask (bit n = mode value n), in value order.
pub fn decode_operating_mode_mask(output: u64) -> Vec<OperatingMode> {
    let mask = (output >> 8) & 0xFFFF;
    OperatingMode::ALL
        .iter()
        .copied()
        .filter(|m| mask & (1 << *m as u64) != 0)
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fan_behaviours_go_in_their_bits() {
        // Both fans on Custom: mask bits 0 and 3, behaviours at 16 and 22.
        assert_eq!(
            fan_behavior_input(&[
                (FanChannel::CPU, FanBehavior::Custom),
                (FanChannel::GPU, FanBehavior::Custom)
            ]),
            0x9 | 3 << 16 | 3 << 22
        );
        assert_eq!(
            fan_behavior_value(0x3 << 8 | 0x2 << 14, FanChannel::CPU),
            Some(FanBehavior::Custom)
        );
        assert_eq!(
            fan_behavior_value(0x3 << 8 | 0x2 << 14, FanChannel::GPU),
            Some(FanBehavior::Max)
        );
        assert_eq!(fan_speed_input(FanChannel::GPU, 140), 4 | 100 << 8);
    }

    #[test]
    fn fan_speeds_round_to_the_nearest_ten_halves_up() {
        assert_eq!(nearest_fan_speed(43), 40);
        assert_eq!(nearest_fan_speed(45), 50);
        assert_eq!(nearest_fan_speed(4), 0);
        assert_eq!(nearest_fan_speed(5), 10);
        assert_eq!(nearest_fan_speed(120), 100);
    }

    #[test]
    fn the_an515_57s_answers_decode() {
        // Sensors: 0x227000000 lists CPU temp, CPU fan, system temp, GPU fan, GPU temp.
        assert_eq!(sensor_value(0x3C00), 60);
        assert_eq!(
            decode_operating_mode_mask(0x33 << 8),
            vec![
                OperatingMode::Quiet,
                OperatingMode::Balanced,
                OperatingMode::Performance,
                OperatingMode::Turbo
            ]
        );
        assert_eq!(usb_charging_value(0x6400), UsbChargingState { on: false, floor: None });
        assert_eq!(
            usb_charging_value(0x1E0F00),
            UsbChargingState {
                on: true,
                floor: Some(30)
            }
        );
        assert_eq!(usb_charging_input(false, 20), 0x141F04);
        assert_eq!(cool_boost_set_input(true), 0x10007);
        assert_eq!(misc_set_input(MiscSetting::OperatingMode, 4), 0x40B);
    }
}
