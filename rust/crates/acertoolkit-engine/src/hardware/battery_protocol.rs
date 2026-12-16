// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later, as the C# Hardware/BatteryProtocol.cs.
//! Encoding of the `BatteryControl` WMI class, whose methods take named parameters (C#'s `BatteryProtocol`). Every
//! function is a bit: the status lists supported functions as bits of `uFunctionList` and whether each is on in
//! `uFunctionStatus[bit index]` (1 = on). Measured on the AN515-57: both functions listed, health mode takes effect at
//! once. Pure functions.

use acertoolkit_contract::hardware::BatteryHealthStatus;

use super::wmi::{Argument, Outputs};

/// Battery functions of `BatteryControl`, by their bit.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum BatteryFunction {
    /// Charging stops at 80 % to slow the battery's wear.
    HealthMode = 1,
    /// The firmware charges the battery full, runs it down and charges it again, to measure it anew.
    Calibration = 2,
}

impl BatteryFunction {
    fn bit_index(self) -> usize {
        (self as u8).trailing_zeros() as usize
    }
}

/// The laptop's battery (0 is refused).
pub const BATTERY_NUMBER: u64 = 1;

/// The query Acer's software asks the status with.
pub const STATUS_QUERY: u64 = 1;

pub fn status_arguments() -> Vec<Argument> {
    vec![
        Argument::int("uBatteryNo", BATTERY_NUMBER),
        Argument::int("uFunctionQuery", STATUS_QUERY),
        Argument::bytes("uReserved", vec![0; 2]),
    ]
}

pub fn set_arguments(function: BatteryFunction, on: bool) -> Vec<Argument> {
    vec![
        Argument::int("uBatteryNo", BATTERY_NUMBER),
        Argument::int("uFunctionMask", function as u64),
        Argument::int("uFunctionStatus", u64::from(on)),
        Argument::bytes("uReservedIn", vec![0; 5]),
    ]
}

/// The status, or `None` when the firmware answered with an error.
pub fn decode_status(outputs: &Outputs) -> Option<BatteryHealthStatus> {
    let result = outputs.bytes("uReturn")?;
    if result.iter().any(|b| *b != 0) {
        return None;
    }
    let list = outputs.value("uFunctionList")?;
    let status = outputs.bytes("uFunctionStatus")?;
    let supported = |f: BatteryFunction| list & f as u64 != 0;
    let on = |f: BatteryFunction| status.get(f.bit_index()) == Some(&1);
    Some(BatteryHealthStatus {
        health_mode_supported: supported(BatteryFunction::HealthMode),
        calibration_supported: supported(BatteryFunction::Calibration),
        health_mode: on(BatteryFunction::HealthMode),
        calibrating: on(BatteryFunction::Calibration),
    })
}

pub fn set_succeeded(outputs: &Outputs) -> bool {
    outputs.value("uReturn") == Some(0)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::hardware::wmi::Output;

    #[test]
    fn the_status_decodes() {
        let outputs = Outputs(vec![
            ("uReturn".into(), Output::Bytes(vec![0, 0])),
            ("uFunctionList".into(), Output::Int(3)),
            ("uFunctionStatus".into(), Output::Bytes(vec![1, 0, 0, 0])),
        ]);
        let status = decode_status(&outputs).unwrap();
        assert!(status.health_mode_supported && status.calibration_supported);
        assert!(status.health_mode && !status.calibrating);
        let refused = Outputs(vec![("uReturn".into(), Output::Bytes(vec![1, 0]))]);
        assert_eq!(decode_status(&refused), None);
        assert!(set_succeeded(&Outputs(vec![("uReturn".into(), Output::Int(0))])));
    }
}
