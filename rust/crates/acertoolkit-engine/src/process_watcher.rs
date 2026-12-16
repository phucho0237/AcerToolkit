//! Raises an event when a process starts or ends (C#'s `ProcessWatcher`: WMI's process traces, administrators only).
//! Each trace is waited for on a thread of its own. As in C#, a subscription WMI ends is not made again.

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::thread::{self, JoinHandle};

use windows::Win32::System::Wmi::IEnumWbemClassObject;

use crate::com::{self, Value};
use crate::log;

/// (process name, started). Called on a watcher thread.
pub type Handler = Arc<dyn Fn(&str, bool) + Send + Sync>;

/// Process traces for the engine; a fake in tests.
pub trait ProcessEvents: Send {
    fn start(&mut self, handler: Handler) -> bool;
    fn stop(&mut self);
}

const POLL_MS: i32 = 250;

#[derive(Default)]
pub struct ProcessWatcher {
    stopped: Arc<AtomicBool>,
    threads: Vec<JoinHandle<()>>,
}

impl ProcessWatcher {
    pub fn new() -> Self {
        Self::default()
    }

    fn subscribe(class: &str) -> windows::core::Result<IEnumWbemClassObject> {
        let services = com::connect(r"root\CIMV2")?;
        com::notification_query(&services, &format!("SELECT ProcessName FROM {class}"))
    }

    fn watch(&mut self, events: IEnumWbemClassObject, started: bool, handler: Handler) {
        let stopped = Arc::clone(&self.stopped);
        let name = if started { "process starts" } else { "process ends" };
        let events = com::Mta(events);
        let thread = thread::Builder::new()
            .name(format!("AcerToolkit {name}"))
            .spawn(move || {
                let events = events.into_inner();
                while !stopped.load(Ordering::SeqCst) {
                    match com::next_event(&events, POLL_MS) {
                        Ok(Some(trace)) => {
                            if let Ok(Value::Text(name)) = com::get(&trace, "ProcessName")
                                && !name.trim().is_empty()
                                && !stopped.load(Ordering::SeqCst)
                            {
                                handler(&name, started);
                            }
                        }
                        Ok(None) => {}
                        Err(_) => return,
                    }
                }
            });
        if let Ok(thread) = thread {
            self.threads.push(thread);
        }
    }
}

impl ProcessEvents for ProcessWatcher {
    fn start(&mut self, handler: Handler) -> bool {
        self.stopped.store(false, Ordering::SeqCst);
        let traces = Self::subscribe("Win32_ProcessStartTrace")
            .and_then(|start| Ok((start, Self::subscribe("Win32_ProcessStopTrace")?)));
        match traces {
            Ok((start, stop)) => {
                self.watch(start, true, Arc::clone(&handler));
                self.watch(stop, false, handler);
                true
            }
            Err(error) => {
                log::failure("Process watcher could not start", &WatchError(error));
                self.stop();
                false
            }
        }
    }

    fn stop(&mut self) {
        self.stopped.store(true, Ordering::SeqCst);
        for thread in self.threads.drain(..) {
            let _ = thread.join();
        }
    }
}

impl Drop for ProcessWatcher {
    fn drop(&mut self) {
        self.stop();
    }
}

/// A WMI error, logged as C# logs its `ManagementException`.
struct WatchError(windows::core::Error);

impl std::fmt::Display for WatchError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{}", self.0.message())
    }
}

impl log::Error for WatchError {
    fn type_name(&self) -> &'static str {
        if matches!(self.0.code().0 as u32, 0x8004_1003 | 0x8007_0005) {
            "UnauthorizedAccessException"
        } else {
            "ManagementException"
        }
    }
}

/// Process events for tests: `raise` delivers one.
#[derive(Clone, Default)]
pub struct FakeProcessEvents {
    handler: Arc<std::sync::Mutex<Option<Handler>>>,
}

impl FakeProcessEvents {
    pub fn raise(&self, name: &str, started: bool) {
        let handler = self.handler.lock().unwrap_or_else(|e| e.into_inner()).clone();
        if let Some(handler) = handler {
            handler(name, started);
        }
    }

    /// Someone is listening.
    pub fn started(&self) -> bool {
        self.handler.lock().unwrap_or_else(|e| e.into_inner()).is_some()
    }
}

impl ProcessEvents for FakeProcessEvents {
    fn start(&mut self, handler: Handler) -> bool {
        *self.handler.lock().unwrap_or_else(|e| e.into_inner()) = Some(handler);
        true
    }

    fn stop(&mut self) {
        *self.handler.lock().unwrap_or_else(|e| e.into_inner()) = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::log::testing;

    #[test]
    fn unelevated_the_traces_are_refused_and_logged() {
        // Process traces are for administrators: a test run unelevated sees the refusal, an elevated one the watcher.
        testing::use_memory();
        let mut watcher = ProcessWatcher::new();
        if !watcher.start(Arc::new(|_, _| {})) {
            assert_eq!(testing::lines_here("Process watcher could not start: ").len(), 1);
        }
        watcher.stop();
    }
}
