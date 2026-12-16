//! Reads the sensors when the engine's control loop asks (once a second) and keeps the last five minutes (C#'s
//! `SensorService`). The loop owns the service; what other threads ask for (the history, the GPU's processes and
//! clocks) goes through a [`SensorHandle`], behind locks, as C#'s `_historyGate`.

pub mod gpu_power_state;
pub mod pdh;

use std::collections::VecDeque;
use std::sync::{Arc, Mutex, MutexGuard};

use acertoolkit_contract::hardware::{DeviceCapabilities, SensorId};
use acertoolkit_contract::monitoring::{
    ClockOffsets, CpuTemperatureSource, GpuClockReading, GpuProcess, NvidiaGpuReading, SensorSnapshot,
};

use crate::hardware::acer_device::AcerDevice;
use crate::hardware::wmi::WmiResult;
use crate::log;
use crate::nvml::{GpuClocks, Nvml};
use crate::pawnio::{self, IntelPackageSensor};
use pdh::PdhQuery;

pub const HISTORY_LENGTH: usize = 300;

const CPU_UTILITY: &str = r"\Processor Information(_Total)\% Processor Utility";
const CPU_PERFORMANCE: &str = r"\Processor Information(_Total)\% Processor Performance";
const CPU_FREQUENCY: &str = r"\Processor Information(_Total)\Processor Frequency";

/// C#'s `{value:0.#}`: one decimal at most, halves away from zero.
fn one_decimal(value: f64) -> String {
    let tenths = (value * 10.0).round();
    if tenths % 10.0 == 0.0 {
        format!("{}", tenths / 10.0)
    } else {
        format!("{:.1}", tenths / 10.0)
    }
}

#[derive(Default)]
struct NvmlState {
    nvml: Option<Nvml>,
    tried: bool,
    clocks: Option<GpuClocks>,
    clocks_tried: bool,
}

impl NvmlState {
    fn ensure(&mut self) {
        if self.tried {
            return;
        }
        self.tried = true;
        self.nvml = Nvml::try_open();
        log::write(if self.nvml.is_none() {
            "GPU sensor: NVML not found"
        } else {
            "GPU sensor: NVML loaded"
        });
    }

    fn clocks(&mut self) -> Option<(&mut GpuClocks, &mut Nvml)> {
        self.ensure();
        if !self.clocks_tried
            && let Some(nvml) = &self.nvml
        {
            self.clocks_tried = true;
            self.clocks = GpuClocks::try_open(nvml);
            log::write(if self.clocks.is_none() {
                "GPU clocks: this NVIDIA driver has no clock offsets"
            } else {
                "GPU clocks: available"
            });
        }
        Some((self.clocks.as_mut()?, self.nvml.as_mut()?))
    }
}

#[derive(Default)]
struct Shared {
    history: Mutex<VecDeque<SensorSnapshot>>,
    latest: Mutex<SensorSnapshot>,
    nvml: Mutex<NvmlState>,
}

fn locked<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|e| e.into_inner())
}

/// What any thread may ask the sensor service.
#[derive(Clone, Default)]
pub struct SensorHandle(Arc<Shared>);

impl SensorHandle {
    pub fn latest(&self) -> SensorSnapshot {
        locked(&self.0.latest).clone()
    }

    pub fn history(&self) -> Vec<SensorSnapshot> {
        locked(&self.0.history).iter().cloned().collect()
    }

    /// The processes keeping the discrete GPU awake (empty while it sleeps: asking would wake it).
    pub fn gpu_processes(&self) -> Vec<GpuProcess> {
        if gpu_power_state::is_powered_on() == Some(false) {
            return Vec::new();
        }
        let mut state = locked(&self.0.nvml);
        state.ensure();
        state.nvml.as_mut().map(Nvml::running_processes).unwrap_or_default()
    }

    /// The NVIDIA GPU's clock offsets and limits; `None` while the GPU sleeps (unless `wake`) or without NVML.
    pub fn read_gpu_clocks(&self, wake: bool) -> Option<GpuClockReading> {
        if !wake && gpu_power_state::is_powered_on() == Some(false) {
            return None;
        }
        let mut state = locked(&self.0.nvml);
        let (clocks, nvml) = state.clocks()?;
        clocks.read(nvml)
    }

    /// Sets the offsets. `None` when the GPU is asleep (unless `wake`) or the driver has no offsets; else whether it
    /// took them.
    pub fn set_gpu_clocks(&self, offsets: ClockOffsets, wake: bool) -> Option<bool> {
        if !wake && gpu_power_state::is_powered_on() == Some(false) {
            return None;
        }
        let mut state = locked(&self.0.nvml);
        let (clocks, nvml) = state.clocks()?;
        Some(clocks.write(nvml, offsets))
    }

    /// The driver said this GPU takes no clock offsets.
    pub fn gpu_clocks_unsupported(&self) -> bool {
        let state = locked(&self.0.nvml);
        state.clocks_tried && state.clocks.as_ref().is_none_or(GpuClocks::unsupported)
    }

    fn read_nvidia(&self) -> Option<NvidiaGpuReading> {
        let mut state = locked(&self.0.nvml);
        state.ensure();
        state.nvml.as_mut()?.read()
    }
}

/// PawnIO is installed on this PC (read from the registry; any account may ask).
pub fn is_pawnio_installed() -> bool {
    pawnio::is_installed()
}

pub struct SensorService {
    caps: DeviceCapabilities,
    shared: SensorHandle,
    intel: Option<IntelPackageSensor>,
    intel_tried: bool,
    power_limits: Option<(f64, f64)>,
    power_limits_missing: bool,
    pdh: Option<PdhQuery>,
    max_clock: i32,
}

impl SensorService {
    pub fn new(caps: DeviceCapabilities) -> Self {
        SensorService {
            caps,
            shared: SensorHandle::default(),
            intel: None,
            intel_tried: false,
            power_limits: None,
            power_limits_missing: false,
            pdh: None,
            max_clock: 4600,
        }
    }

    /// Tests: a CPU sensor over fake registers, as if PawnIO had opened it.
    #[doc(hidden)]
    pub fn with_intel(mut self, sensor: Option<IntelPackageSensor>) -> Self {
        self.intel = sensor;
        self.intel_tried = true;
        self
    }

    pub fn handle(&self) -> SensorHandle {
        self.shared.clone()
    }

    pub fn latest(&self) -> SensorSnapshot {
        self.shared.latest()
    }

    /// Reads every sensor once (from the engine's control loop) and keeps the reading. `device` is `None` without the
    /// firmware.
    pub fn sample(&mut self, device: Option<&mut AcerDevice>, use_pawnio: bool, use_nvidia: bool) -> SensorSnapshot {
        if self.pdh.is_none() {
            self.pdh = Some(PdhQuery::new(&[CPU_UTILITY, CPU_PERFORMANCE, CPU_FREQUENCY]));
        }
        let snapshot = match self.read_once(device, use_pawnio, use_nvidia) {
            Ok(snapshot) => snapshot,
            Err(error) => {
                log::write(&format!("Sensor read failed: {error}"));
                SensorSnapshot::default()
            }
        };
        *locked(&self.shared.0.latest) = snapshot.clone();
        let mut history = locked(&self.shared.0.history);
        history.push_back(snapshot.clone());
        while history.len() > HISTORY_LENGTH {
            history.pop_front();
        }
        snapshot
    }

    fn read_once(
        &mut self,
        mut device: Option<&mut AcerDevice>,
        use_pawnio: bool,
        use_nvidia: bool,
    ) -> WmiResult<SensorSnapshot> {
        let caps = &self.caps;
        let mut sensor = |id: SensorId| -> WmiResult<Option<i32>> {
            match device.as_deref_mut() {
                Some(device) if caps.has_sensor(id) => device.read_sensor(id),
                _ => Ok(None),
            }
        };

        let mut cpu_temp = None;
        let mut source = CpuTemperatureSource::None;
        let mut limit = None;
        if use_pawnio {
            if !self.intel_tried {
                self.intel_tried = true;
                self.intel = IntelPackageSensor::try_open();
                log::write(&match &self.intel {
                    None => "CPU sensor: PawnIO not available, using the firmware's temperature".to_owned(),
                    Some(intel) => format!("CPU sensor: PawnIO, TjMax {} °C", intel.tj_max()),
                });
            }
            if let Some(intel) = &mut self.intel {
                if let Some(t) = intel.read() {
                    cpu_temp = Some(t);
                    source = CpuTemperatureSource::PawnIO;
                    limit = intel.limit();
                }
                let power = intel.read_power_limits();
                match power {
                    Some((pl1, pl2)) if power != self.power_limits => log::write(&format!(
                        "CPU power limits: PL1 {} W, PL2 {} W",
                        one_decimal(pl1),
                        one_decimal(pl2)
                    )),
                    None if !self.power_limits_missing => log::write(&format!(
                        "CPU power limits: not available, {}",
                        intel.power_limits_error().unwrap_or_default()
                    )),
                    _ => {}
                }
                self.power_limits_missing = power.is_none();
                self.power_limits = power.or(self.power_limits);
            }
        }
        if cpu_temp.is_none()
            && let Some(ec) = sensor(SensorId::CpuTemperature)?.filter(|t| *t > 0)
        {
            cpu_temp = Some(f64::from(ec));
            source = CpuTemperatureSource::Firmware;
        }

        let mut utilization = None;
        let mut clock = None;
        if let Some(pdh) = &mut self.pdh {
            pdh.collect();
            utilization = pdh.value(CPU_UTILITY).map(|u| u.clamp(0.0, 100.0));
            if let (Some(perf), Some(freq)) = (
                pdh.value(CPU_PERFORMANCE),
                pdh.value(CPU_FREQUENCY).filter(|f| *f > 0.0),
            ) {
                // C#'s Math.Round: halves to even.
                let mhz = (freq * perf / 100.0).round_ties_even() as i32;
                clock = Some(mhz);
                self.max_clock = self.max_clock.max(mhz);
            }
        }

        let gpu_on = gpu_power_state::is_powered_on();
        let gpu = if use_nvidia && gpu_on != Some(false) {
            self.shared.read_nvidia()
        } else {
            None
        };

        let cpu_fan_rpm = sensor(SensorId::CpuFanSpeed)?;
        let system_temperature = sensor(SensorId::SystemTemperature)?.filter(|s| *s > 0).map(f64::from);
        let gpu_temperature = sensor(SensorId::GpuTemperature)?.map(f64::from);
        let gpu_fan_rpm = sensor(SensorId::GpuFanSpeed)?;
        Ok(SensorSnapshot {
            cpu_temperature: cpu_temp,
            cpu_temperature_source: source,
            cpu_thermal_limit: limit,
            cpu_fan_rpm,
            cpu_utilization: utilization,
            cpu_clock_mhz: clock,
            cpu_max_clock_mhz: self.max_clock,
            system_temperature,
            gpu_temperature,
            gpu_fan_rpm,
            gpu_powered_on: gpu_on,
            gpu,
            ..SensorSnapshot::default()
        })
    }

    /// Lets go of PawnIO, NVML and the counters (C#'s `Dispose`).
    pub fn dispose(&mut self) {
        self.intel = None;
        self.pdh = None;
        let mut state = locked(&self.shared.0.nvml);
        state.clocks = None;
        state.nvml = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::hardware::an515::An515;
    use crate::hardware::capabilities;
    use crate::hardware::fake::FakeTransport;
    use crate::hardware::smbios::AcerSmbios;
    use crate::log::testing;

    fn an515() -> (AcerDevice, An515, DeviceCapabilities) {
        let (fake, firmware) = An515::transport();
        let mut device = AcerDevice::new(Box::new(fake)).without_settling();
        let caps = capabilities::probe_with(&mut device, AcerSmbios::default, false).unwrap();
        (device, firmware, caps)
    }

    #[test]
    fn the_firmware_sensors_are_read() {
        let (mut device, firmware, caps) = an515();
        firmware.set_sensor(SensorId::CpuTemperature, 66);
        firmware.set_sensor(SensorId::GpuTemperature, 0);
        let mut sensors = SensorService::new(caps);
        let snapshot = sensors.sample(Some(&mut device), false, false);
        assert_eq!(snapshot.cpu_temperature, Some(66.0));
        assert_eq!(snapshot.cpu_temperature_source, CpuTemperatureSource::Firmware);
        assert_eq!(snapshot.cpu_fan_rpm, Some(2300));
        assert_eq!(snapshot.system_temperature, Some(41.0));
        assert_eq!(snapshot.gpu_temperature, Some(0.0));
        assert_eq!(snapshot.effective_gpu_temperature(), None, "0 while the GPU sleeps");
        assert_eq!(snapshot.gpu, None);
        assert!(snapshot.cpu_max_clock_mhz >= 4600);
        assert_eq!(sensors.handle().latest(), snapshot);
    }

    #[test]
    fn a_zero_cpu_temperature_is_none_and_the_history_keeps_five_minutes() {
        let (mut device, firmware, caps) = an515();
        firmware.set_sensor(SensorId::CpuTemperature, 0);
        let mut sensors = SensorService::new(caps);
        for _ in 0..HISTORY_LENGTH + 5 {
            sensors.sample(Some(&mut device), false, false);
        }
        assert_eq!(sensors.handle().history().len(), HISTORY_LENGTH);
        let latest = sensors.latest();
        assert_eq!(latest.cpu_temperature, None);
        assert_eq!(latest.cpu_temperature_source, CpuTemperatureSource::None);
    }

    #[test]
    fn without_the_firmware_only_windows_counters_are_read() {
        let mut sensors = SensorService::new(DeviceCapabilities::default());
        let snapshot = sensors.sample(None, false, false);
        assert_eq!((snapshot.cpu_temperature, snapshot.cpu_fan_rpm), (None, None));
    }

    #[test]
    fn a_failed_read_is_logged_and_gives_an_empty_snapshot() {
        testing::use_memory();
        let fake = FakeTransport::new();
        fake.set_access_denied(true);
        let mut device = AcerDevice::new(Box::new(fake));
        let caps = DeviceCapabilities {
            sensors: vec![SensorId::CpuTemperature],
            ..DeviceCapabilities::default()
        };
        let mut sensors = SensorService::new(caps);
        let snapshot = sensors.sample(Some(&mut device), false, false);
        assert_eq!(snapshot.cpu_temperature, None);
        assert_eq!(testing::lines_here("Sensor read failed: ").len(), 1);
    }

    struct Registers;

    impl pawnio::MsrReader for Registers {
        fn read_msr(&self, msr: u64) -> Option<u64> {
            match msr {
                0x1A2 => Some(100 << 16),
                0x1B1 => Some(30 << 16),
                0x606 => Some(4),
                0x610 => Some((723 << 32) | 600),
                _ => None,
            }
        }
    }

    #[test]
    fn pawnio_wins_over_the_firmware_and_the_power_limits_are_logged_on_change() {
        testing::use_memory();
        let (mut device, _, caps) = an515();
        let intel = IntelPackageSensor::with(Box::new(Registers));
        let mut sensors = SensorService::new(caps).with_intel(intel);
        let snapshot = sensors.sample(Some(&mut device), true, false);
        assert_eq!(snapshot.cpu_temperature, Some(70.0));
        assert_eq!(snapshot.cpu_temperature_source, CpuTemperatureSource::PawnIO);
        assert_eq!(snapshot.cpu_thermal_limit, Some(100));
        sensors.sample(Some(&mut device), true, false);
        // 600/16 = 37.5 W, 723/16 = 45.1875 W.
        assert_eq!(testing::lines_here("CPU power limits: PL1 37.5 W, PL2 45.2 W").len(), 1);
    }

    #[test]
    fn one_decimal_is_csharps_format() {
        assert_eq!(one_decimal(45.0), "45");
        assert_eq!(one_decimal(35.25), "35.3");
        assert_eq!(one_decimal(37.5), "37.5");
        assert_eq!(one_decimal(0.04), "0");
    }
}
