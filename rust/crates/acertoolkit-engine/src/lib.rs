//! `ToolkitEngine` and everything under it, ported from the C# service (AcerToolkit.Lib), the reference behaviour: the
//! firmware, fans, keyboard, sensors, boot logo, automation, settings store and log. The service
//! (`acertoolkit-service`) serves it over the pipe; `acertoolkit-contract` has what crosses the pipe.
//!
//! Modules match the C# files one to one (see the crate's README). Files ported from C# files adapted from OpenSense say
//! so in their header (GPL-3.0-or-later).

pub mod boot_logo;
pub mod com;
pub mod engine;
pub mod fan_controller;
pub mod hardware;
pub mod keyboard_controller;
pub mod log;
pub mod machine_info;
pub mod native;
pub mod nvml;
pub mod paths;
pub mod pawnio;
pub mod power;
pub mod process_watcher;
pub mod sensors;
pub mod settings_store;
