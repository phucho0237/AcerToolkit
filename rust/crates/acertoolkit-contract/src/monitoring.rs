//! Sensor readings and the NVIDIA GPU's clocks as they cross the pipe (AcerToolkit.Lib's `Monitoring`).

use serde::{Deserialize, Serialize};

use crate::wire::{DateTimeOffset, dotnet_double, wire_enum};

wire_enum! {
    #[derive(Default)]
    pub enum CpuTemperatureSource: i32 {
        #[default]
        None = 0,
        /// The embedded controller's copy (whole degrees, a little behind the chip).
        Firmware = 1,
        /// The CPU's own package sensor, read through PawnIO.
        PawnIO = 2,
    }
}

/// One reading of every sensor.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct SensorSnapshot {
    /// Local time with its offset, as C#'s `DateTime.Now` is written.
    pub time: DateTimeOffset,
    #[serde(with = "dotnet_double::option")]
    pub cpu_temperature: Option<f64>,
    pub cpu_temperature_source: CpuTemperatureSource,
    pub cpu_thermal_limit: Option<i32>,
    pub cpu_fan_rpm: Option<i32>,
    #[serde(with = "dotnet_double::option")]
    pub cpu_utilization: Option<f64>,
    pub cpu_clock_mhz: Option<i32>,
    pub cpu_max_clock_mhz: i32,
    #[serde(with = "dotnet_double::option")]
    pub system_temperature: Option<f64>,
    #[serde(with = "dotnet_double::option")]
    pub gpu_temperature: Option<f64>,
    pub gpu_fan_rpm: Option<i32>,
    pub gpu_powered_on: Option<bool>,
    pub gpu: Option<NvidiaGpuReading>,
}

impl Default for SensorSnapshot {
    fn default() -> Self {
        Self {
            time: DateTimeOffset::now(),
            cpu_temperature: None,
            cpu_temperature_source: CpuTemperatureSource::None,
            cpu_thermal_limit: None,
            cpu_fan_rpm: None,
            cpu_utilization: None,
            cpu_clock_mhz: None,
            cpu_max_clock_mhz: 4600,
            system_temperature: None,
            gpu_temperature: None,
            gpu_fan_rpm: None,
            gpu_powered_on: None,
            gpu: None,
        }
    }
}

impl SensorSnapshot {
    /// The GPU temperature to show and to steer by: the driver's while the GPU is on, else the EC's (0 while it sleeps).
    pub fn effective_gpu_temperature(&self) -> Option<f64> {
        self.gpu
            .as_ref()
            .and_then(|g| g.temperature.map(f64::from))
            .or(self.gpu_temperature.filter(|t| *t > 0.0))
    }
}

/// A snapshot of the discrete GPU from NVIDIA's driver.
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct NvidiaGpuReading {
    pub name: Option<String>,
    pub temperature: Option<i32>,
    pub core_clock_mhz: Option<i32>,
    pub max_core_clock_mhz: Option<i32>,
    pub memory_clock_mhz: Option<i32>,
    pub max_memory_clock_mhz: Option<i32>,
    pub utilization: Option<i32>,
    #[serde(with = "dotnet_double::option")]
    pub power_watts: Option<f64>,
    #[serde(with = "dotnet_double::option")]
    pub power_limit_watts: Option<f64>,
    pub memory_used_mb: Option<i64>,
    pub memory_total_mb: Option<i64>,
}

/// A process running on the discrete GPU.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct GpuProcess {
    pub pid: i32,
    pub name: String,
    pub memory_mb: Option<i64>,
}

/// Offsets added to the NVIDIA GPU's clocks, in MHz, as its driver takes them.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct ClockOffsets {
    pub core_mhz: i32,
    pub memory_mhz: i32,
}

impl ClockOffsets {
    pub const NONE: ClockOffsets = ClockOffsets {
        core_mhz: 0,
        memory_mhz: 0,
    };

    pub fn is_none(self) -> bool {
        self == Self::NONE
    }
}

/// The offsets the driver accepts, in MHz.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct GpuClockLimits {
    pub core_min: i32,
    pub core_max: i32,
    pub memory_min: i32,
    pub memory_max: i32,
}

impl GpuClockLimits {
    /// As C#'s `Math.Clamp` (which throws when min > max; a driver never reports that, so the max wins here).
    pub fn clamp(self, offsets: ClockOffsets) -> ClockOffsets {
        ClockOffsets {
            core_mhz: offsets.core_mhz.max(self.core_min).min(self.core_max),
            memory_mhz: offsets.memory_mhz.max(self.memory_min).min(self.memory_max),
        }
    }
}

/// The offsets in force and the driver's limits.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct GpuClockReading {
    pub offsets: ClockOffsets,
    pub limits: GpuClockLimits,
}
