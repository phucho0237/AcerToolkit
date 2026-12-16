//! The laptop's own screen, where the firmware shows the boot logo (C#'s `InternalScreen`).

use std::collections::HashSet;

use acertoolkit_contract::boot::PixelSize;

use crate::com::{self, Value};

/// D3DKMDT_VIDEO_OUTPUT_TECHNOLOGY values of built-in panels: LVDS, embedded DisplayPort, embedded UDI, internal.
const BUILT_IN: [u64; 4] = [6, 11, 13, 0x8000_0000];

/// The native resolution (the monitor's preferred mode) of the built-in panel, or `None` when Windows doesn't list it,
/// e.g. with the lid closed. Works in a service: the monitor driver's WMI classes need no desktop.
pub fn read_native_resolution() -> Option<PixelSize> {
    let services = com::connect(r"root\wmi").ok()?;
    let mut built_in = HashSet::new();
    for connection in com::query(
        &services,
        "SELECT InstanceName, VideoOutputTechnology FROM WmiMonitorConnectionParams",
    )
    .ok()?
    {
        let connection = connection.ok()?;
        let technology = com::get(&connection, "VideoOutputTechnology")
            .ok()
            .and_then(|v| v.unsigned());
        if let (Some(technology), Ok(Value::Text(name))) = (technology, com::get(&connection, "InstanceName"))
            && BUILT_IN.contains(&technology)
        {
            built_in.insert(name.to_uppercase());
        }
    }

    let modes = com::query(
        &services,
        "SELECT InstanceName, MonitorSourceModes, PreferredMonitorSourceModeIndex FROM WmiMonitorListedSupportedSourceModes",
    )
    .ok()?;
    for monitor in modes {
        let monitor = monitor.ok()?;
        let Ok(Value::Text(name)) = com::get(&monitor, "InstanceName") else {
            continue;
        };
        if !built_in.contains(&name.to_uppercase()) {
            continue;
        }
        let (Ok(Value::Objects(list)), Some(preferred)) = (
            com::get(&monitor, "MonitorSourceModes"),
            com::get(&monitor, "PreferredMonitorSourceModeIndex")
                .ok()
                .and_then(|v| v.unsigned()),
        ) else {
            continue;
        };
        let Some(mode) = list.get(preferred as usize) else {
            continue;
        };
        let width = com::get(&mode.0, "HorizontalActivePixels")
            .ok()
            .and_then(|v| v.unsigned());
        let height = com::get(&mode.0, "VerticalActivePixels")
            .ok()
            .and_then(|v| v.unsigned());
        if let (Some(width), Some(height)) = (width, height)
            && width > 0
            && height > 0
        {
            return Some(PixelSize {
                width: width as i32,
                height: height as i32,
            });
        }
    }
    None
}

#[cfg(test)]
mod tests {
    #[test]
    fn a_pc_with_its_own_screen_has_a_resolution() {
        // A desktop (or a closed lid) has none; a laptop's panel has a real one. The monitor classes are readable
        // unelevated on some PCs only, so this checks only that a size, when found, is real.
        if let Some(size) = super::read_native_resolution() {
            assert!(size.width >= 640 && size.height >= 360, "{size:?}");
        }
    }
}
