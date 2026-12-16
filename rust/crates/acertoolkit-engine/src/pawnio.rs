// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later, as the C# Monitoring/PawnIOModule.cs.
//! A PawnIO executor with one official signed module loaded (C#'s `PawnIOModule`), and the Intel package temperature
//! read through it (`IntelPackageSensor`). PawnIO (https://pawnio.eu) is the signed kernel driver LibreHardwareMonitor
//! and FanControl use to read CPU registers; it is installed system-wide by its own setup, and only elevated processes
//! may use it. The module is embedded from PawnIO.Modules (LGPL-2.1; its licence is next to it in the C# project).

use std::ffi::c_void;
use std::path::PathBuf;
use std::sync::OnceLock;

use windows::Win32::System::Registry::{HKEY_LOCAL_MACHINE, RRF_RT_REG_SZ, RRF_SUBKEY_WOW6464KEY, RegGetValueW};
use windows::core::w;

use crate::native::{Library, cast};

/// PawnIO.Modules' IntelMSR module, as the C# project embeds it.
static INTEL_MSR: &[u8] = include_bytes!(concat!(
    env!("CARGO_MANIFEST_DIR"),
    "/../../../src/AcerToolkit.Lib/Monitoring/PawnIO/IntelMSR.bin"
));

type Handle = *mut c_void;
type Open = unsafe extern "system" fn(*mut Handle) -> i32;
type Load = unsafe extern "system" fn(Handle, *const u8, usize) -> i32;
type Execute = unsafe extern "system" fn(Handle, *const u8, *const u64, usize, *mut u64, usize, *mut usize) -> i32;
type Close = unsafe extern "system" fn(Handle) -> i32;

/// PawnIOLib.dll from the PawnIO install (see PawnIOLib.h).
struct PawnIOLib {
    open: Open,
    load: Load,
    execute: Execute,
    close: Close,
    _library: Library,
}

impl PawnIOLib {
    fn try_load() -> Option<PawnIOLib> {
        let library = Library::load(&install_directory()?.join("PawnIOLib.dll"))?;
        // SAFETY: each type is the export's signature in PawnIOLib.h.
        unsafe {
            Some(PawnIOLib {
                open: cast(library.export("pawnio_open"))?,
                load: cast(library.export("pawnio_load"))?,
                execute: cast(library.export("pawnio_execute"))?,
                close: cast(library.export("pawnio_close"))?,
                _library: library,
            })
        }
    }

    /// Loaded once, the first time PawnIO is used, and kept (C#'s `Lazy`).
    fn shared() -> Option<&'static PawnIOLib> {
        static SHARED: OnceLock<Option<PawnIOLib>> = OnceLock::new();
        SHARED.get_or_init(Self::try_load).as_ref()
    }
}

/// Where PawnIO is installed: its uninstall entry's `InstallLocation`, if `PawnIOLib.dll` is there.
fn install_directory() -> Option<PathBuf> {
    let mut buffer = [0u16; 1024];
    let mut size = (buffer.len() * 2) as u32;
    // SAFETY: the buffer is as large as `size` says.
    let result = unsafe {
        RegGetValueW(
            HKEY_LOCAL_MACHINE,
            w!(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO"),
            w!("InstallLocation"),
            RRF_RT_REG_SZ | RRF_SUBKEY_WOW6464KEY,
            None,
            Some(buffer.as_mut_ptr().cast()),
            Some(&mut size),
        )
    };
    if result.is_err() {
        return None;
    }
    let length = buffer.iter().position(|c| *c == 0).unwrap_or(buffer.len());
    let location = PathBuf::from(String::from_utf16_lossy(&buffer[..length]));
    location.join("PawnIOLib.dll").is_file().then_some(location)
}

/// PawnIO is installed. Only looks at the files: the driver library is loaded once the user turns PawnIO on.
pub fn is_installed() -> bool {
    install_directory().is_some()
}

/// An executor with a module loaded.
pub struct PawnIOModule {
    library: &'static PawnIOLib,
    handle: Handle,
}

// SAFETY: a PawnIO handle may be used from any thread, one call at a time (the sensor service owns it).
unsafe impl Send for PawnIOModule {}

impl PawnIOModule {
    /// Opens an executor and loads the embedded IntelMSR module.
    pub fn open_intel_msr() -> Option<PawnIOModule> {
        let library = PawnIOLib::shared()?;
        let mut handle = std::ptr::null_mut();
        // SAFETY: PawnIO calls with buffers that outlive them.
        unsafe {
            if (library.open)(&mut handle) < 0 {
                return None;
            }
            if (library.load)(handle, INTEL_MSR.as_ptr(), INTEL_MSR.len()) < 0 {
                (library.close)(handle);
                return None;
            }
        }
        Some(PawnIOModule { library, handle })
    }

    /// Runs `function` with one argument and one result; `None` if the driver refused.
    pub fn call(&self, function: &str, argument: u64) -> Option<u64> {
        let name = format!("{function}\0");
        let (mut output, mut written) = (0u64, 0usize);
        // SAFETY: the name is NUL-terminated; the buffers hold one value each, as passed.
        let hr =
            unsafe { (self.library.execute)(self.handle, name.as_ptr(), &argument, 1, &mut output, 1, &mut written) };
        (hr >= 0 && written == 1).then_some(output)
    }
}

impl Drop for PawnIOModule {
    fn drop(&mut self) {
        // SAFETY: the handle was opened by this value and isn't used after.
        unsafe { (self.library.close)(self.handle) };
    }
}

/// MSR_TEMPERATURE_TARGET; bits 23:16 = TjMax, 29:24 = TCC offset.
const TEMPERATURE_TARGET: u64 = 0x1A2;
/// IA32_PACKAGE_THERM_STATUS; bits 22:16 = degrees below TjMax.
const PACKAGE_THERM_STATUS: u64 = 0x1B1;
/// MSR_RAPL_POWER_UNIT; bits 3:0 = power unit, 1/2^n W.
const RAPL_POWER_UNIT: u64 = 0x606;
/// MSR_PKG_POWER_LIMIT; PL1 = bits 14:0, PL2 = bits 46:32.
const PACKAGE_POWER_LIMIT: u64 = 0x610;

/// A register reader: PawnIO, or a fake in tests.
pub trait MsrReader: Send {
    fn read_msr(&self, msr: u64) -> Option<u64>;
}

impl MsrReader for PawnIOModule {
    fn read_msr(&self, msr: u64) -> Option<u64> {
        self.call("ioctl_read_msr", msr)
    }
}

/// The CPU has a digital thermal sensor for its package (CPUID leaf 6, EAX bit 6).
fn has_package_sensor() -> bool {
    #[cfg(target_arch = "x86_64")]
    {
        // CPUID is always there on x86-64.
        let leaf = std::arch::x86_64::__cpuid(6);
        leaf.eax & (1 << 6) != 0
    }
    #[cfg(not(target_arch = "x86_64"))]
    false
}

/// Intel: package temperature = TjMax − the IA32_PACKAGE_THERM_STATUS digital readout (what ThrottleStop and HWiNFO
/// show). The AN515-57 has an 11th-gen Intel CPU.
pub struct IntelPackageSensor {
    msr: Box<dyn MsrReader>,
    tj_max: i32,
    limit: Option<i32>,
    power_limits_error: Option<String>,
}

impl IntelPackageSensor {
    pub fn try_open() -> Option<IntelPackageSensor> {
        if !has_package_sensor() {
            return None;
        }
        Self::with(Box::new(PawnIOModule::open_intel_msr()?))
    }

    /// The sensor over any register reader; `None` when TjMax or the temperature can't be read.
    pub fn with(msr: Box<dyn MsrReader>) -> Option<IntelPackageSensor> {
        let tj_max = msr
            .read_msr(TEMPERATURE_TARGET)
            .map_or(0, |t| ((t >> 16) & 0xFF) as i32);
        if !(60..=130).contains(&tj_max) {
            return None;
        }
        let mut sensor = IntelPackageSensor {
            msr,
            tj_max,
            limit: None,
            power_limits_error: None,
        };
        sensor.read()?;
        Some(sensor)
    }

    pub fn tj_max(&self) -> i32 {
        self.tj_max
    }

    /// Where the CPU starts slowing itself down (TjMax less its TCC offset), updated with every read.
    pub fn limit(&self) -> Option<i32> {
        self.limit
    }

    /// Why [`IntelPackageSensor::read_power_limits`] last returned `None`.
    pub fn power_limits_error(&self) -> Option<&str> {
        self.power_limits_error.as_deref()
    }

    pub fn read(&mut self) -> Option<f64> {
        let status = self.msr.read_msr(PACKAGE_THERM_STATUS)?;
        if let Some(target) = self.msr.read_msr(TEMPERATURE_TARGET) {
            self.limit = Some(self.tj_max - ((target >> 24) & 0x3F) as i32);
        }
        let celsius = self.tj_max - ((status >> 16) & 0x7F) as i32;
        (celsius > 0).then_some(f64::from(celsius))
    }

    /// The package power limits PL1 (long term) and PL2 (short term) in watts, from the MSR. The firmware's power modes
    /// should move these; Intel DTT can also set limits elsewhere (MMIO), which this doesn't see.
    pub fn read_power_limits(&mut self) -> Option<(f64, f64)> {
        let Some(unit) = self.msr.read_msr(RAPL_POWER_UNIT) else {
            self.power_limits_error = Some("MSR 0x606 (power unit) can't be read".into());
            return None;
        };
        let Some(limit) = self.msr.read_msr(PACKAGE_POWER_LIMIT) else {
            self.power_limits_error = Some("MSR 0x610 (package power limit) can't be read".into());
            return None;
        };
        let watts = 1.0 / f64::from(1u32 << (unit & 0xF));
        Some(((limit & 0x7FFF) as f64 * watts, ((limit >> 32) & 0x7FFF) as f64 * watts))
    }
}

#[cfg(test)]
mod tests {
    use std::collections::HashMap;

    use super::*;

    struct Registers(HashMap<u64, u64>);

    impl MsrReader for Registers {
        fn read_msr(&self, msr: u64) -> Option<u64> {
            self.0.get(&msr).copied()
        }
    }

    fn i5_11400h() -> HashMap<u64, u64> {
        // TjMax 100, TCC offset 5; 38 below TjMax; power unit 1/8 W; PL1 45 W, PL2 107 W.
        HashMap::from([
            (TEMPERATURE_TARGET, (5 << 24) | (100 << 16)),
            (PACKAGE_THERM_STATUS, 38 << 16),
            (RAPL_POWER_UNIT, 3),
            (PACKAGE_POWER_LIMIT, ((107 * 8) << 32) | (45 * 8)),
        ])
    }

    #[test]
    fn the_package_temperature_is_tjmax_less_the_readout() {
        let mut sensor = IntelPackageSensor::with(Box::new(Registers(i5_11400h()))).unwrap();
        assert_eq!(sensor.tj_max(), 100);
        assert_eq!(sensor.read(), Some(62.0));
        assert_eq!(sensor.limit(), Some(95));
        assert_eq!(sensor.read_power_limits(), Some((45.0, 107.0)));
    }

    #[test]
    fn a_cpu_without_the_registers_has_no_sensor() {
        let mut registers = i5_11400h();
        registers.insert(TEMPERATURE_TARGET, 200 << 16);
        assert!(IntelPackageSensor::with(Box::new(Registers(registers))).is_none());
        let mut registers = i5_11400h();
        registers.remove(&PACKAGE_THERM_STATUS);
        assert!(IntelPackageSensor::with(Box::new(Registers(registers))).is_none());

        let mut registers = i5_11400h();
        registers.remove(&PACKAGE_POWER_LIMIT);
        let mut sensor = IntelPackageSensor::with(Box::new(Registers(registers))).unwrap();
        assert_eq!(sensor.read_power_limits(), None);
        assert_eq!(
            sensor.power_limits_error(),
            Some("MSR 0x610 (package power limit) can't be read")
        );
    }

    #[test]
    fn the_module_is_embedded_and_pawnio_is_looked_up_without_loading_it() {
        assert!(!INTEL_MSR.is_empty());
        let _ = is_installed();
    }
}
