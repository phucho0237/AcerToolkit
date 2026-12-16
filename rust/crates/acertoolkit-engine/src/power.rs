//! Windows power plans, the power mode slider (the overlay) and the power source (C#'s `PowerPlans` and `PowerSource`).
//! The overlay calls aren't in Windows' headers, so they are looked up in powrprof.dll at run time, as C# finds them
//! by name.

use std::sync::OnceLock;

use acertoolkit_contract::wire::Guid;
use windows::Win32::Foundation::{ERROR_SUCCESS, HLOCAL, LocalFree};
use windows::Win32::System::Power::{
    GetSystemPowerStatus, PowerGetActiveScheme, PowerSetActiveScheme, SYSTEM_POWER_STATUS,
};
use windows::core::GUID;

use crate::native::{Library, cast};
use crate::paths;

/// The Windows power mode slider (Windows 10/11 "Power mode").
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum WindowsPowerMode {
    BestPowerEfficiency,
    Balanced,
    BestPerformance,
}

const OVERLAY_EFFICIENCY: GUID = GUID::from_u128(0x961cc777_2547_4f9d_8174_7d86181b8a7a);
const OVERLAY_BALANCED: GUID = GUID::zeroed();
const OVERLAY_PERFORMANCE: GUID = GUID::from_u128(0xded574b5_45a0_4f42_8737_46345c09c238);

type GetOverlay = unsafe extern "system" fn(*mut GUID) -> u32;
type SetOverlay = unsafe extern "system" fn(*const GUID) -> u32;

struct Overlay {
    get: Option<GetOverlay>,
    set: Option<SetOverlay>,
    _library: Library,
}

fn overlay() -> Option<&'static Overlay> {
    static OVERLAY: OnceLock<Option<Overlay>> = OnceLock::new();
    OVERLAY
        .get_or_init(|| {
            let library = Library::load(&paths::system_directory().join("powrprof.dll"))?;
            // SAFETY: the signatures Windows' own tools use for these exports.
            unsafe {
                Some(Overlay {
                    get: cast(library.export("PowerGetEffectiveOverlayScheme")),
                    set: cast(library.export("PowerSetActiveOverlayScheme")),
                    _library: library,
                })
            }
        })
        .as_ref()
}

fn to_guid(id: Guid) -> GUID {
    GUID::from_u128(id.0)
}

pub fn active_plan_id() -> Option<Guid> {
    let mut active: *mut GUID = std::ptr::null_mut();
    // SAFETY: Windows allocates the GUID, which is copied and freed with LocalFree as it asks.
    unsafe {
        if PowerGetActiveScheme(None, &mut active) != ERROR_SUCCESS || active.is_null() {
            return None;
        }
        let id = *active;
        let _ = LocalFree(Some(HLOCAL(active.cast())));
        Some(Guid(id.to_u128()))
    }
}

pub fn activate(id: Guid) -> bool {
    let guid = to_guid(id);
    // SAFETY: the GUID outlives the call.
    unsafe { PowerSetActiveScheme(None, Some(&guid)) == ERROR_SUCCESS }
}

pub fn windows_power_mode() -> Option<WindowsPowerMode> {
    let get = overlay()?.get?;
    let mut current = GUID::zeroed();
    // SAFETY: the out parameter lives for the call.
    if unsafe { get(&mut current) } != 0 {
        return None;
    }
    Some(match current {
        OVERLAY_EFFICIENCY => WindowsPowerMode::BestPowerEfficiency,
        OVERLAY_PERFORMANCE => WindowsPowerMode::BestPerformance,
        _ => WindowsPowerMode::Balanced,
    })
}

pub fn set_windows_power_mode(mode: WindowsPowerMode) -> bool {
    let overlay_id = match mode {
        WindowsPowerMode::BestPowerEfficiency => OVERLAY_EFFICIENCY,
        WindowsPowerMode::BestPerformance => OVERLAY_PERFORMANCE,
        WindowsPowerMode::Balanced => OVERLAY_BALANCED,
    };
    let Some(set) = overlay().and_then(|o| o.set) else {
        return false;
    };
    // SAFETY: the GUID outlives the call.
    unsafe { set(&overlay_id) == 0 }
}

fn status() -> Option<SYSTEM_POWER_STATUS> {
    let mut status = SYSTEM_POWER_STATUS::default();
    // SAFETY: the out parameter lives for the call.
    unsafe { GetSystemPowerStatus(&mut status) }.ok().map(|()| status)
}

/// True on AC, false on battery, `None` when Windows doesn't know.
pub fn is_on_ac() -> Option<bool> {
    match status()?.ACLineStatus {
        0 => Some(false),
        1 => Some(true),
        _ => None,
    }
}

pub fn battery_percent() -> Option<i32> {
    status().map(|s| i32::from(s.BatteryLifePercent)).filter(|p| *p <= 100)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_active_plan_and_power_mode_are_read() {
        // Reading changes nothing; every Windows PC has an active plan.
        assert!(active_plan_id().is_some());
        let _ = windows_power_mode();
        let _ = (is_on_ac(), battery_percent());
    }

    #[test]
    fn the_overlay_ids_are_windows() {
        assert_eq!(
            format!("{:?}", OVERLAY_PERFORMANCE).to_lowercase(),
            "ded574b5-45a0-4f42-8737-46345c09c238"
        );
    }
}
