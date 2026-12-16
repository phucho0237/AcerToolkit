//! NVIDIA's management library (nvml.dll, behind nvidia-smi), C#'s `Nvml` and `NvmlGpuClocks` (the latter ported from
//! OpenSense). Initialising it, or asking the GPU anything, powers up a sleeping Optimus GPU, so the sensor service only
//! asks while Windows reports the GPU in D0.

use std::collections::BTreeMap;
use std::ffi::{CStr, c_char, c_void};

use acertoolkit_contract::monitoring::{ClockOffsets, GpuClockLimits, GpuClockReading, GpuProcess, NvidiaGpuReading};
use windows::Win32::Foundation::CloseHandle;
use windows::Win32::System::Diagnostics::ToolHelp::{
    CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW, TH32CS_SNAPPROCESS,
};

use crate::native::{Library, cast};
use crate::paths;

const SUCCESS: i32 = 0;
const NOT_SUPPORTED: i32 = 3;
/// `nvmlClockType_t`.
const GRAPHICS_CLOCK: i32 = 0;
const MEMORY_CLOCK: i32 = 2;
const PSTATE_0: i32 = 0;

type Device = *mut c_void;

#[repr(C)]
#[derive(Default)]
struct Utilization {
    gpu: u32,
    memory: u32,
}

#[repr(C)]
#[derive(Default)]
struct Memory {
    total: u64,
    free: u64,
    used: u64,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
struct ProcessInfo {
    pid: u32,
    used_gpu_memory: u64,
    gpu_instance_id: u32,
    compute_instance_id: u32,
}

/// `nvmlClockOffset_v1_t`.
#[repr(C)]
#[derive(Clone, Copy, Default)]
struct ClockOffset {
    version: u32,
    kind: i32,
    pstate: i32,
    offset: i32,
    min: i32,
    max: i32,
}

type Init = unsafe extern "C" fn() -> i32;
type ByIndex = unsafe extern "C" fn(u32, *mut Device) -> i32;
type TypedValue = unsafe extern "C" fn(Device, i32, *mut u32) -> i32;
type GetUtilization = unsafe extern "C" fn(Device, *mut Utilization) -> i32;
type Value = unsafe extern "C" fn(Device, *mut u32) -> i32;
type GetMemory = unsafe extern "C" fn(Device, *mut Memory) -> i32;
type GetName = unsafe extern "C" fn(Device, *mut c_char, u32) -> i32;
type Processes = unsafe extern "C" fn(Device, *mut u32, *mut ProcessInfo) -> i32;
type Offsets = unsafe extern "C" fn(Device, *mut ClockOffset) -> i32;
type GetOffset = unsafe extern "C" fn(Device, *mut i32) -> i32;
type Range = unsafe extern "C" fn(Device, *mut i32, *mut i32) -> i32;
type SetOffset = unsafe extern "C" fn(Device, i32) -> i32;

pub struct Nvml {
    init: Init,
    shutdown: Init,
    device_by_index: ByIndex,
    temperature: Option<TypedValue>,
    clock: Option<TypedValue>,
    max_clock: Option<TypedValue>,
    utilization: Option<GetUtilization>,
    power: Option<Value>,
    power_limit: Option<Value>,
    memory: Option<GetMemory>,
    name: Option<GetName>,
    graphics_processes: Option<Processes>,
    compute_processes: Option<Processes>,
    initialized: bool,
    device: Device,
    device_name: Option<String>,
    // Last, so it is freed after everything above.
    library: Library,
}

// SAFETY: NVML is thread-safe; the engine uses this behind a lock.
unsafe impl Send for Nvml {}

impl Nvml {
    pub fn try_open() -> Option<Nvml> {
        let library = Library::load(&paths::system_directory().join("nvml.dll"))
            .or_else(|| Library::load(&paths::program_files().join(r"NVIDIA Corporation\NVSMI\nvml.dll")))?;
        // SAFETY: each type is the export's signature in nvml.h.
        unsafe {
            Some(Nvml {
                init: cast(library.export("nvmlInit_v2"))?,
                shutdown: cast(library.export("nvmlShutdown"))?,
                device_by_index: cast(library.export("nvmlDeviceGetHandleByIndex_v2"))?,
                temperature: cast(library.export("nvmlDeviceGetTemperature")),
                clock: cast(library.export("nvmlDeviceGetClockInfo")),
                max_clock: cast(library.export("nvmlDeviceGetMaxClockInfo")),
                utilization: cast(library.export("nvmlDeviceGetUtilizationRates")),
                power: cast(library.export("nvmlDeviceGetPowerUsage")),
                power_limit: cast(library.export("nvmlDeviceGetEnforcedPowerLimit")),
                memory: cast(library.export("nvmlDeviceGetMemoryInfo")),
                name: cast(library.export("nvmlDeviceGetName")),
                graphics_processes: cast(library.export("nvmlDeviceGetGraphicsRunningProcesses_v3")),
                compute_processes: cast(library.export("nvmlDeviceGetComputeRunningProcesses_v3")),
                initialized: false,
                device: std::ptr::null_mut(),
                device_name: None,
                library,
            })
        }
    }

    fn device(&mut self) -> Option<Device> {
        if !self.initialized {
            // SAFETY: NVML's own init.
            if unsafe { (self.init)() } != SUCCESS {
                return None;
            }
            self.initialized = true;
        }
        if self.device.is_null() {
            let mut device = std::ptr::null_mut();
            // SAFETY: the out parameter lives for the call.
            if unsafe { (self.device_by_index)(0, &mut device) } == SUCCESS {
                self.device = device;
            }
        }
        (!self.device.is_null()).then_some(self.device)
    }

    pub fn read(&mut self) -> Option<NvidiaGpuReading> {
        let device = self.device()?;
        // SAFETY (for every call below): NVML calls on its own device handle with out parameters that outlive them.
        let typed = |f: Option<TypedValue>, kind: i32| {
            let mut v = 0u32;
            f.filter(|f| unsafe { f(device, kind, &mut v) } == SUCCESS)
                .map(|_| v as i32)
        };

        let mut temperature = None;
        if let Some(read) = self.temperature {
            let mut t = 0u32;
            if unsafe { read(device, 0, &mut t) } == SUCCESS {
                temperature = Some(t as i32);
            } else {
                self.device = std::ptr::null_mut(); // e.g. after a driver reset; look it up again next time
                return None;
            }
        }

        let utilization = self.utilization.and_then(|f| {
            let mut u = Utilization::default();
            (unsafe { f(device, &mut u) } == SUCCESS).then_some(u.gpu as i32)
        });
        let watts = |f: Option<Value>| {
            f.and_then(|f| {
                let mut mw = 0u32;
                (unsafe { f(device, &mut mw) } == SUCCESS).then(|| f64::from(mw) / 1000.0)
            })
        };
        let (power, power_limit) = (watts(self.power), watts(self.power_limit));
        let (mut used, mut total) = (None, None);
        if let Some(f) = self.memory {
            let mut m = Memory::default();
            if unsafe { f(device, &mut m) } == SUCCESS {
                used = Some((m.used / (1024 * 1024)) as i64);
                total = Some((m.total / (1024 * 1024)) as i64);
            }
        }
        if self.device_name.is_none()
            && let Some(f) = self.name
        {
            let mut buffer = [0 as c_char; 96];
            if unsafe { f(device, buffer.as_mut_ptr(), 96) } == SUCCESS {
                // SAFETY: NVML wrote a NUL-terminated string into the buffer.
                let name = unsafe { CStr::from_ptr(buffer.as_ptr()) };
                self.device_name = Some(name.to_string_lossy().into_owned());
            }
        }

        Some(NvidiaGpuReading {
            name: self.device_name.clone(),
            temperature,
            core_clock_mhz: typed(self.clock, GRAPHICS_CLOCK),
            max_core_clock_mhz: typed(self.max_clock, GRAPHICS_CLOCK),
            memory_clock_mhz: typed(self.clock, MEMORY_CLOCK),
            max_memory_clock_mhz: typed(self.max_clock, MEMORY_CLOCK),
            utilization,
            power_watts: power,
            power_limit_watts: power_limit,
            memory_used_mb: used,
            memory_total_mb: total,
        })
    }

    pub fn running_processes(&mut self) -> Vec<GpuProcess> {
        let Some(device) = self.device() else {
            return Vec::new();
        };
        // In the order the driver gave them, a process seen twice keeping its place (C#'s Dictionary).
        let mut found: Vec<(i32, Option<i64>)> = Vec::new();
        let mut infos = [ProcessInfo::default(); 64];
        for f in [self.graphics_processes, self.compute_processes].into_iter().flatten() {
            let mut count = 64u32;
            // SAFETY: the buffer holds `count` entries.
            if unsafe { f(device, &mut count, infos.as_mut_ptr()) } != SUCCESS {
                continue;
            }
            for info in infos.iter().take(count.min(64) as usize) {
                let memory =
                    (info.used_gpu_memory != u64::MAX).then_some((info.used_gpu_memory / (1024 * 1024)) as i64);
                match found.iter_mut().find(|(pid, _)| *pid == info.pid as i32) {
                    Some(entry) => entry.1 = memory,
                    None => found.push((info.pid as i32, memory)),
                }
            }
        }
        let names = process_names();
        let mut processes: Vec<GpuProcess> = found
            .into_iter()
            .map(|(pid, memory_mb)| GpuProcess {
                pid,
                name: names
                    .get(&(pid as u32))
                    .cloned()
                    .unwrap_or_else(|| format!("PID {pid}")),
                memory_mb,
            })
            .collect();
        // Stable, as LINQ's OrderBy; OrdinalIgnoreCase compares upper-cased characters.
        processes.sort_by_cached_key(|p| p.name.to_uppercase());
        processes
    }

    fn export(&self, name: &str) -> Option<unsafe extern "system" fn() -> isize> {
        self.library.export(name)
    }
}

impl Drop for Nvml {
    fn drop(&mut self) {
        if self.initialized {
            // SAFETY: NVML was initialised by this value.
            unsafe { (self.shutdown)() };
        }
    }
}

/// Every process's name as .NET's `Process.ProcessName` has it: the image name without `.exe`.
fn process_names() -> BTreeMap<u32, String> {
    let mut names = BTreeMap::new();
    // SAFETY: a snapshot this function closes; the entry has its size set as Windows asks.
    unsafe {
        let Ok(snapshot) = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) else {
            return names;
        };
        let mut entry = PROCESSENTRY32W {
            dwSize: size_of::<PROCESSENTRY32W>() as u32,
            ..Default::default()
        };
        let mut more = Process32FirstW(snapshot, &mut entry).is_ok();
        while more {
            let length = entry
                .szExeFile
                .iter()
                .position(|c| *c == 0)
                .unwrap_or(entry.szExeFile.len());
            let name = String::from_utf16_lossy(&entry.szExeFile[..length]);
            let name = match name.len().checked_sub(4) {
                Some(stem) if name[stem..].eq_ignore_ascii_case(".exe") => name[..stem].to_owned(),
                _ => name,
            };
            names.insert(entry.th32ProcessID, name);
            more = Process32NextW(snapshot, &mut entry).is_ok();
        }
        let _ = CloseHandle(snapshot);
    }
    names
}

/// The NVIDIA GPU's clock offsets through NVML: `nvmlDeviceGet/SetClockOffsets` for P0, the performance state games run
/// in (drivers from 555 on), else the older `nvmlDevice{Get,Set}{Gpc,Mem}ClkVfOffset`. The driver keeps them until it
/// restarts. Setting needs administrator rights. Ported from OpenSense, as the C# `NvmlGpuClocks`.
pub struct GpuClocks {
    get_offsets: Option<Offsets>,
    set_offsets: Option<Offsets>,
    get_core: Option<GetOffset>,
    get_memory: Option<GetOffset>,
    core_range: Option<Range>,
    memory_range: Option<Range>,
    set_core: Option<SetOffset>,
    set_memory: Option<SetOffset>,
    legacy: bool,
    unsupported: bool,
}

impl GpuClocks {
    /// `None` when the driver has neither set of calls.
    pub fn try_open(nvml: &Nvml) -> Option<GpuClocks> {
        // SAFETY: each type is the export's signature in nvml.h.
        let clocks = unsafe {
            GpuClocks {
                get_offsets: cast(nvml.export("nvmlDeviceGetClockOffsets")),
                set_offsets: cast(nvml.export("nvmlDeviceSetClockOffsets")),
                get_core: cast(nvml.export("nvmlDeviceGetGpcClkVfOffset")),
                get_memory: cast(nvml.export("nvmlDeviceGetMemClkVfOffset")),
                core_range: cast(nvml.export("nvmlDeviceGetGpcClkMinMaxVfOffset")),
                memory_range: cast(nvml.export("nvmlDeviceGetMemClkMinMaxVfOffset")),
                set_core: cast(nvml.export("nvmlDeviceSetGpcClkVfOffset")),
                set_memory: cast(nvml.export("nvmlDeviceSetMemClkVfOffset")),
                legacy: false,
                unsupported: false,
            }
        };
        (clocks.get_offsets.is_some() || (clocks.get_core.is_some() && clocks.core_range.is_some())).then_some(clocks)
    }

    /// The driver said this GPU takes no clock offsets.
    pub fn unsupported(&self) -> bool {
        self.unsupported
    }

    pub fn read(&mut self, nvml: &mut Nvml) -> Option<GpuClockReading> {
        let device = nvml.device()?;
        let (mut result, mut reading) = match self.get_offsets {
            Some(get) => self.read_current(device, get),
            None => (NOT_SUPPORTED, None),
        };
        if result == NOT_SUPPORTED {
            (result, reading) = self.read_legacy(device);
        }
        self.unsupported = result == NOT_SUPPORTED;
        if result == SUCCESS { reading } else { None }
    }

    pub fn write(&mut self, nvml: &mut Nvml, offsets: ClockOffsets) -> bool {
        // Both are sent, as C#'s non-short-circuiting `&`.
        let core = self.write_one(nvml, GRAPHICS_CLOCK, offsets.core_mhz);
        let memory = self.write_one(nvml, MEMORY_CLOCK, offsets.memory_mhz);
        core & memory
    }

    fn write_one(&self, nvml: &mut Nvml, kind: i32, offset_mhz: i32) -> bool {
        let Some(device) = nvml.device() else {
            return false;
        };
        // SAFETY (both branches): NVML calls on its device with a struct that outlives them.
        if !self.legacy
            && let Some(set) = self.set_offsets
        {
            let mut info = offset(kind, offset_mhz);
            return unsafe { set(device, &mut info) } == SUCCESS;
        }
        let set = if kind == GRAPHICS_CLOCK {
            self.set_core
        } else {
            self.set_memory
        };
        set.is_some_and(|set| unsafe { set(device, offset_mhz) } == SUCCESS)
    }

    fn read_current(&mut self, device: Device, get: Offsets) -> (i32, Option<GpuClockReading>) {
        let mut core = offset(GRAPHICS_CLOCK, 0);
        // SAFETY: NVML calls on its device with structs that outlive them.
        let result = unsafe { get(device, &mut core) };
        if result != SUCCESS {
            return (result, None);
        }
        let mut memory = offset(MEMORY_CLOCK, 0);
        if unsafe { get(device, &mut memory) } != SUCCESS {
            memory = ClockOffset::default(); // a GPU whose memory takes no offset
        }
        self.legacy = false;
        let reading = GpuClockReading {
            offsets: ClockOffsets {
                core_mhz: core.offset,
                memory_mhz: memory.offset,
            },
            limits: limits(core.min, core.max, memory.min, memory.max),
        };
        (result, Some(reading))
    }

    fn read_legacy(&mut self, device: Device) -> (i32, Option<GpuClockReading>) {
        let (Some(get_core), Some(core_range)) = (self.get_core, self.core_range) else {
            return (NOT_SUPPORTED, None);
        };
        let (mut core, mut core_min, mut core_max) = (0, 0, 0);
        // SAFETY: NVML calls on its device with out parameters that outlive them.
        let mut result = unsafe { get_core(device, &mut core) };
        if result == SUCCESS {
            result = unsafe { core_range(device, &mut core_min, &mut core_max) };
        }
        if result != SUCCESS {
            return (result, None);
        }
        let (mut memory, mut memory_min, mut memory_max) = (0, 0, 0);
        let memory_ok = match (self.get_memory, self.memory_range) {
            (Some(get), Some(range)) => unsafe {
                get(device, &mut memory) == SUCCESS && range(device, &mut memory_min, &mut memory_max) == SUCCESS
            },
            _ => false,
        };
        if !memory_ok {
            (memory, memory_min, memory_max) = (0, 0, 0);
        }
        self.legacy = true;
        let reading = GpuClockReading {
            offsets: ClockOffsets {
                core_mhz: core,
                memory_mhz: memory,
            },
            limits: limits(core_min, core_max, memory_min, memory_max),
        };
        (result, Some(reading))
    }
}

fn offset(kind: i32, offset: i32) -> ClockOffset {
    ClockOffset {
        version: size_of::<ClockOffset>() as u32 | 1 << 24,
        kind,
        pstate: PSTATE_0,
        offset,
        ..ClockOffset::default()
    }
}

/// A range the driver reports upside down counts as none.
fn limits(core_min: i32, core_max: i32, memory_min: i32, memory_max: i32) -> GpuClockLimits {
    let core = core_min <= core_max;
    let memory = memory_min <= memory_max;
    GpuClockLimits {
        core_min: if core { core_min } else { 0 },
        core_max: if core { core_max } else { 0 },
        memory_min: if memory { memory_min } else { 0 },
        memory_max: if memory { memory_max } else { 0 },
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_offset_struct_is_nvmls_version_1() {
        assert_eq!(size_of::<ClockOffset>(), 24);
        assert_eq!(offset(MEMORY_CLOCK, 100).version, 24 | 1 << 24);
        assert_eq!(size_of::<ProcessInfo>(), 24);
    }

    #[test]
    fn an_upside_down_range_is_none() {
        let l = limits(-200, 1000, 50, -50);
        assert_eq!((l.core_min, l.core_max, l.memory_min, l.memory_max), (-200, 1000, 0, 0));
    }

    #[test]
    fn process_names_are_without_exe() {
        let names = process_names();
        let me = names.get(&std::process::id()).expect("this process");
        assert!(!me.to_ascii_lowercase().ends_with(".exe"), "{me}");
    }

    #[test]
    fn nvml_opens_only_where_nvidia_installed_it() {
        // On a PC without NVIDIA's driver there is no nvml.dll; with one, it loads. Either way nothing fails.
        let _ = Nvml::try_open().map(|nvml| GpuClocks::try_open(&nvml).is_some());
    }
}
