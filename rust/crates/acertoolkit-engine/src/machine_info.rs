//! What Windows says about the laptop, read once at start (C#'s `MachineInfo.Read`).

use acertoolkit_contract::machine::MachineInfo;
use windows::Wdk::System::SystemServices::RtlGetVersion;
use windows::Win32::System::SystemInformation::OSVERSIONINFOW;
use windows::Win32::System::Wmi::IWbemServices;

use crate::com::{self, Value};

/// C#'s `Environment.OSVersion.VersionString`, e.g. `Microsoft Windows NT 10.0.26300.0`.
pub fn os_version() -> String {
    let mut info = OSVERSIONINFOW {
        dwOSVersionInfoSize: size_of::<OSVERSIONINFOW>() as u32,
        ..Default::default()
    };
    // SAFETY: the struct has its size set as the call asks.
    let _ = unsafe { RtlGetVersion(&mut info) };
    format!(
        "Microsoft Windows NT {}.{}.{}.0",
        info.dwMajorVersion, info.dwMinorVersion, info.dwBuildNumber
    )
}

fn text(object: &windows::Win32::System::Wmi::IWbemClassObject, name: &str) -> Option<String> {
    match com::get(object, name) {
        Ok(Value::Text(text)) => Some(text),
        _ => None,
    }
}

/// Every object a query gives, stopping at the first error, as C#'s loop does.
fn each(
    services: &IWbemServices,
    wql: &str,
    mut take: impl FnMut(&windows::Win32::System::Wmi::IWbemClassObject),
) -> bool {
    let Ok(objects) = com::query(services, wql) else {
        return false;
    };
    for object in objects {
        match object {
            Ok(object) => take(&object),
            Err(_) => return false,
        }
    }
    true
}

pub fn read() -> MachineInfo {
    let (mut manufacturer, mut model, mut bios, mut cpu, mut serial) = (
        String::new(),
        String::new(),
        String::new(),
        String::new(),
        String::new(),
    );
    let mut gpus = Vec::new();
    // A failure leaves whatever was read.
    if let Ok(services) = com::connect(r"root\CIMV2") {
        let _ = each(&services, "SELECT Manufacturer, Model FROM Win32_ComputerSystem", |o| {
            manufacturer = text(o, "Manufacturer").unwrap_or_default();
            model = text(o, "Model").unwrap_or_default();
        }) && each(
            &services,
            "SELECT SMBIOSBIOSVersion, SerialNumber FROM Win32_BIOS",
            |o| {
                bios = text(o, "SMBIOSBIOSVersion").unwrap_or_default();
                serial = text(o, "SerialNumber").unwrap_or_default();
            },
        ) && each(&services, "SELECT Name FROM Win32_Processor", |o| {
            cpu = text(o, "Name").unwrap_or_default().trim().to_owned();
        }) && each(&services, "SELECT Name FROM Win32_VideoController", |o| {
            if let Some(name) = text(o, "Name").filter(|n| !n.trim().is_empty()) {
                gpus.push(name.trim().to_owned());
            }
        });
    }
    MachineInfo {
        manufacturer: manufacturer.trim().to_owned(),
        model: model.trim().to_owned(),
        bios_version: bios.trim().to_owned(),
        cpu,
        gpu: gpus.join(" + "),
        os_version: os_version(),
        serial_number: serial.trim().to_owned(),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn this_pc_is_described() {
        let info = read();
        assert!(!info.manufacturer.is_empty() && !info.cpu.is_empty(), "{info:?}");
        assert!(
            info.os_version.starts_with("Microsoft Windows NT 10.0."),
            "{}",
            info.os_version
        );
        assert!(info.os_version.ends_with(".0"));
    }
}
