// Follows OpenSense's service (https://github.com/archivesteak/opensense), GPL-3.0-or-later.
//! AcerToolkit.Service.exe: the Acer Toolkit service, which Windows starts at boot (C#'s `ServiceHost`). It owns the
//! hardware and serves the app over `\\.\pipe\AcerToolkit`: the pipe is served at once, the engine starts off the
//! Service Control Manager's thread, Windows' power events go to the engine, and when the service stops (STOP, SHUTDOWN
//! or PRESHUTDOWN, whichever comes first, once) the engine hands the fans back to Auto.
//!
//! "--service <settings.json>" is what 1.0.2-beta.4 and beta.5 registered it with: arguments are ignored.

#![windows_subsystem = "console"]

use std::ffi::c_void;
use std::process::ExitCode;
use std::sync::mpsc;
use std::sync::{Arc, Condvar, Mutex, MutexGuard, OnceLock};
use std::thread;
use std::time::Duration;

use acertoolkit_contract::SERVICE_NAME;
use acertoolkit_contract::pipe::PipeServer;
use acertoolkit_contract::service::ToolkitService;
use acertoolkit_engine::engine::{Engine, Windows};
use acertoolkit_engine::{log, paths, settings_store};
use windows::Win32::Foundation::{ERROR_CALL_NOT_IMPLEMENTED, FILETIME, HANDLE, NO_ERROR};
use windows::Win32::System::ProcessStatus::{
    GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS, PROCESS_MEMORY_COUNTERS_EX,
};
use windows::Win32::System::Services::{
    RegisterServiceCtrlHandlerExW, SERVICE_ACCEPT_POWEREVENT, SERVICE_ACCEPT_PRESHUTDOWN, SERVICE_ACCEPT_SHUTDOWN,
    SERVICE_ACCEPT_STOP, SERVICE_CONTROL_INTERROGATE, SERVICE_CONTROL_POWEREVENT, SERVICE_CONTROL_PRESHUTDOWN,
    SERVICE_CONTROL_SHUTDOWN, SERVICE_CONTROL_STOP, SERVICE_RUNNING, SERVICE_START_PENDING, SERVICE_STATUS,
    SERVICE_STATUS_CURRENT_STATE, SERVICE_STATUS_HANDLE, SERVICE_STOP_PENDING, SERVICE_STOPPED, SERVICE_TABLE_ENTRYW,
    SERVICE_WIN32_OWN_PROCESS, SetServiceStatus, StartServiceCtrlDispatcherW,
};
use windows::Win32::System::StationsAndDesktops::{
    GetProcessWindowStation, GetUserObjectInformationW, UOI_FLAGS, USEROBJECTFLAGS,
};
use windows::Win32::System::SystemInformation::GetSystemTimeAsFileTime;
use windows::Win32::System::Threading::{GetCurrentProcess, GetProcessTimes};
use windows::Win32::UI::WindowsAndMessaging::{PBT_APMPOWERSTATUSCHANGE, PBT_APMRESUMEAUTOMATIC, PBT_APMSUSPEND};
use windows::core::{HSTRING, PWSTR};

/// The memory line is written this long after the service starts.
const MEMORY_LINE_AFTER: Duration = Duration::from_secs(5 * 60);

/// Asked for when the service starts stopping, as C#'s `RequestAdditionalTime(15000)`.
const STOP_WAIT_HINT_MS: u32 = 15_000;

static HOST: OnceLock<Host> = OnceLock::new();

#[derive(Default)]
struct Status {
    /// The handler's handle, as a number (a pointer isn't `Send`).
    handle: usize,
    checkpoint: u32,
}

#[derive(Default)]
struct Stop {
    /// Why the service stops: "stop", "shutdown" or "preshutdown"; the first one wins.
    reason: Option<&'static str>,
}

struct Host {
    engine: Arc<Engine>,
    status: Mutex<Status>,
    stop: Mutex<Stop>,
    stopped: Condvar,
    pipe: Mutex<Option<Arc<PipeServer>>>,
    serving: Mutex<Option<mpsc::Receiver<()>>>,
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|e| e.into_inner())
}

fn main() -> ExitCode {
    log::init();
    if user_interactive() {
        eprintln!("AcerToolkit.Service.exe runs as the Acer Toolkit service, which Windows starts.");
        return ExitCode::from(1);
    }
    let directory = paths::machine_directory();
    if let Err(error) = settings_store::secure_directory(&directory) {
        // Written as SYSTEM, a folder others can change could send the log or the settings anywhere: don't run. The
        // Service Control Manager starts the service again 5 s later, which tries again. (This goes to SYSTEM's own log.)
        log::failure(
            "Service: the settings folder can't be made safe, so the service won't run",
            &error,
        );
        return ExitCode::from(1);
    }
    log::use_directory(&directory);
    let store = settings_store::SettingsStore::open(&paths::machine_file());
    let host = Host {
        engine: Arc::new(Engine::new(store, Box::new(Windows))),
        status: Mutex::default(),
        stop: Mutex::default(),
        stopped: Condvar::new(),
        pipe: Mutex::default(),
        serving: Mutex::default(),
    };
    if HOST.set(host).is_err() {
        return ExitCode::from(1);
    }

    let mut name: Vec<u16> = SERVICE_NAME.encode_utf16().chain([0]).collect();
    let table = [
        SERVICE_TABLE_ENTRYW {
            lpServiceName: PWSTR(name.as_mut_ptr()),
            lpServiceProc: Some(service_main),
        },
        SERVICE_TABLE_ENTRYW::default(),
    ];
    // SAFETY: the table and the name it points to live until the dispatcher returns, when the service has stopped.
    match unsafe { StartServiceCtrlDispatcherW(table.as_ptr()) } {
        Ok(()) => ExitCode::SUCCESS,
        Err(error) => {
            log::write(&format!("Service failed: Win32Exception: {}", error.message()));
            ExitCode::from(1)
        }
    }
}

/// C#'s `Environment.UserInteractive`: the process's window station is visible (not a service's).
fn user_interactive() -> bool {
    let mut flags = USEROBJECTFLAGS::default();
    // SAFETY: the out parameter is the size given.
    unsafe {
        let Ok(station) = GetProcessWindowStation() else {
            return true;
        };
        GetUserObjectInformationW(
            HANDLE(station.0),
            UOI_FLAGS,
            Some(&mut flags as *mut _ as *mut c_void),
            size_of::<USEROBJECTFLAGS>() as u32,
            None,
        )
        .map_or(true, |()| flags.dwFlags & 1 != 0) // WSF_VISIBLE
    }
}

unsafe extern "system" fn service_main(_argc: u32, _argv: *mut PWSTR) {
    let Some(host) = HOST.get() else {
        return;
    };
    // SAFETY: the handler is a plain function that lives as long as the process.
    let handle = match unsafe { RegisterServiceCtrlHandlerExW(&HSTRING::from(SERVICE_NAME), Some(handler), None) } {
        Ok(handle) => handle,
        Err(error) => {
            log::write(&format!("Service failed: Win32Exception: {}", error.message()));
            return;
        }
    };
    lock(&host.status).handle = handle.0 as usize;
    host.report(SERVICE_START_PENDING, 3000);
    host.on_start();
    host.report(SERVICE_RUNNING, 0);

    let reason = {
        let mut stop = lock(&host.stop);
        while stop.reason.is_none() {
            stop = host.stopped.wait(stop).unwrap_or_else(|e| e.into_inner());
        }
        stop.reason.unwrap_or("stop")
    };
    host.finish(reason);
    host.report(SERVICE_STOPPED, 0);
}

unsafe extern "system" fn handler(control: u32, event_type: u32, _data: *mut c_void, _context: *mut c_void) -> u32 {
    let Some(host) = HOST.get() else {
        return ERROR_CALL_NOT_IMPLEMENTED.0;
    };
    match control {
        SERVICE_CONTROL_STOP => host.request_stop("stop"),
        SERVICE_CONTROL_SHUTDOWN => host.request_stop("shutdown"),
        SERVICE_CONTROL_PRESHUTDOWN => host.request_stop("preshutdown"),
        SERVICE_CONTROL_POWEREVENT => match event_type {
            PBT_APMSUSPEND => host.engine.notify_suspend(),
            // Sent on every resume (PBT_APMRESUMESUSPEND only follows when someone is there).
            PBT_APMRESUMEAUTOMATIC => host.engine.notify_resume(),
            PBT_APMPOWERSTATUSCHANGE => host.engine.notify_power_source_changed(),
            _ => {}
        },
        SERVICE_CONTROL_INTERROGATE => {}
        _ => return ERROR_CALL_NOT_IMPLEMENTED.0,
    }
    NO_ERROR.0
}

impl Host {
    fn report(&self, state: SERVICE_STATUS_CURRENT_STATE, wait_hint: u32) {
        let mut status = lock(&self.status);
        let pending = state == SERVICE_START_PENDING || state == SERVICE_STOP_PENDING;
        status.checkpoint = if pending { status.checkpoint + 1 } else { 0 };
        let accepted = if state == SERVICE_RUNNING {
            SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_PRESHUTDOWN | SERVICE_ACCEPT_POWEREVENT
        } else {
            0
        };
        let report = SERVICE_STATUS {
            dwServiceType: SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState: state,
            dwControlsAccepted: accepted,
            dwWin32ExitCode: 0,
            dwServiceSpecificExitCode: 0,
            dwCheckPoint: status.checkpoint,
            dwWaitHint: wait_hint,
        };
        // SAFETY: the handle came from RegisterServiceCtrlHandlerExW; the status lives for the call.
        let _ = unsafe { SetServiceStatus(SERVICE_STATUS_HANDLE(status.handle as *mut c_void), &report) };
    }

    /// The first stop wins; the others are answered and ignored.
    fn request_stop(&self, reason: &'static str) {
        {
            let mut stop = lock(&self.stop);
            if stop.reason.is_some() {
                return;
            }
            stop.reason = Some(reason);
        }
        self.report(SERVICE_STOP_PENDING, STOP_WAIT_HINT_MS);
        self.stopped.notify_all();
    }

    fn on_start(&'static self) {
        log::write(&format!(
            "Service: started, {:.1} s after its process, version {}",
            seconds_since_process_start(),
            assembly_version()
        ));

        // Serve right away: an app connecting at sign-in waits for the snapshot while the engine starts, and is told
        // when the laptop is unsupported.
        let (done, serving) = mpsc::channel();
        *lock(&self.serving) = Some(serving);
        let served = thread::Builder::new().name("AcerToolkit pipe".into()).spawn(move || {
            let result = PipeServer::new().and_then(|server| {
                *lock(&self.pipe) = Some(Arc::clone(&server));
                if lock(&self.stop).reason.is_some() {
                    return Ok(());
                }
                server.run(Arc::clone(&self.engine) as Arc<dyn ToolkitService>)
            });
            if let Err(error) = result {
                log::failure("Service: the pipe can't be served; another process may own it", &error);
                self.request_stop("stop");
            }
            let _ = done.send(());
        });
        if let Err(error) = served {
            log::failure("Service: the pipe can't be served", &error);
        }

        // Finding the firmware talks to WMI and may wait for it at boot: off the Service Control Manager's thread.
        let engine = Arc::clone(&self.engine);
        let _ = thread::Builder::new()
            .name("AcerToolkit engine start".into())
            .spawn(move || engine.start());

        // Commit size and working set once, 5 minutes in, to compare the services' RAM.
        let _ = thread::Builder::new().name("AcerToolkit memory".into()).spawn(move || {
            let stop = lock(&self.stop);
            let (stop, _) = self
                .stopped
                .wait_timeout_while(stop, MEMORY_LINE_AFTER, |s| s.reason.is_none())
                .unwrap_or_else(|e| e.into_inner());
            if stop.reason.is_none() {
                drop(stop);
                log_memory();
            }
        });
    }

    /// `reason`: "stop" (Services, Setup, uninstall), "shutdown" or "preshutdown" (power-off or restart).
    fn finish(&self, reason: &str) {
        log::write(&format!("Service: stopping ({reason})"));
        if let Some(pipe) = lock(&self.pipe).as_ref() {
            pipe.stop();
        }
        self.engine.stop(); // hands the fans back, resets the GPU clocks, writes the settings
        if let Some(serving) = lock(&self.serving).take() {
            let _ = serving.recv_timeout(Duration::from_secs(3));
        }
        log::write("Service: stopped");
    }
}

fn filetime(time: FILETIME) -> u64 {
    u64::from(time.dwHighDateTime) << 32 | u64::from(time.dwLowDateTime)
}

fn seconds_since_process_start() -> f64 {
    let (mut created, mut exited, mut kernel, mut user) = Default::default();
    // SAFETY: the out parameters live for the call; the pseudo handle needs no closing.
    let ok = unsafe { GetProcessTimes(GetCurrentProcess(), &mut created, &mut exited, &mut kernel, &mut user) };
    if ok.is_err() {
        return 0.0;
    }
    // SAFETY: a plain call.
    let now = unsafe { GetSystemTimeAsFileTime() };
    filetime(now).saturating_sub(filetime(created)) as f64 / 10_000_000.0
}

/// C#'s `Assembly.GetName().Version`: four numbers, without a pre-release suffix (1.2.0-beta.1 is 1.2.0.0).
fn assembly_version() -> String {
    let version = acertoolkit_engine::engine::engine_version();
    let numeric = version.split(['-', '+']).next().unwrap_or(version);
    let mut parts: Vec<&str> = numeric.split('.').collect();
    parts.resize(4, "0");
    parts.join(".")
}

/// "Memory: commit N MB, working set M MB" (commit: the private bytes Task Manager shows as Commit size).
fn log_memory() {
    let mut counters = PROCESS_MEMORY_COUNTERS_EX {
        cb: size_of::<PROCESS_MEMORY_COUNTERS_EX>() as u32,
        ..Default::default()
    };
    // SAFETY: the counters are the size given; the pseudo handle needs no closing.
    let read = unsafe {
        GetProcessMemoryInfo(
            GetCurrentProcess(),
            &mut counters as *mut _ as *mut PROCESS_MEMORY_COUNTERS,
            counters.cb,
        )
    };
    match read {
        Ok(()) => log::write(&format!(
            "Memory: commit {} MB, working set {} MB",
            counters.PrivateUsage / (1024 * 1024),
            counters.WorkingSetSize / (1024 * 1024)
        )),
        Err(error) => log::write(&format!("Memory: unknown ({})", error.message())),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_version_is_written_as_csharp_writes_an_assembly_version() {
        assert_eq!(assembly_version().split('.').count(), 4);
        assert!(!assembly_version().contains('-'));
    }
}
