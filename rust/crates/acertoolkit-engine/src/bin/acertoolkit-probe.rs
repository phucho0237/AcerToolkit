//! `acertoolkit-probe.exe`: reads what the Rust service would read from the Acer firmware, and changes nothing. It runs
//! as administrator (its manifest asks), prints the same "Capabilities:" text as the C# service's log, then the power
//! mode, fan behaviours and speeds, and the temperatures. The text is also written next to the exe, for a test report.

use std::io::{self, BufRead, Write};
use std::path::PathBuf;

use acertoolkit_engine::hardware::acer_device::AcerDevice;
use acertoolkit_engine::hardware::acer_protocol::FanChannel;
use acertoolkit_engine::hardware::capabilities;
use acertoolkit_engine::hardware::wmi::{WmiResult, WmiTransport};
use acertoolkit_engine::log;

const VERSION: &str = match option_env!("ACERTOOLKIT_VERSION") {
    Some(version) => version,
    None => env!("CARGO_PKG_VERSION"),
};

fn shown<T: std::fmt::Debug>(value: WmiResult<Option<T>>) -> String {
    match value {
        Ok(Some(value)) => format!("{value:?}"),
        Ok(None) => "refused".into(),
        Err(error) => error.to_string(),
    }
}

fn report() -> String {
    let mut text = format!("Acer Toolkit probe {VERSION} (Rust), {}\r\n", log::timestamp());
    let mut device = AcerDevice::new(Box::new(WmiTransport::new()));
    let caps = match capabilities::probe(&mut device) {
        Ok(caps) => caps,
        Err(error) => {
            text.push_str(&format!("The probe failed: {error}\r\n"));
            return text;
        }
    };
    text.push_str("Capabilities:\n");
    text.push_str(&caps.diagnostics);
    if !caps.firmware_present {
        text.push_str("\r\n");
        return text;
    }
    text.push_str(&format!("Power mode: {}\r\n", shown(device.get_operating_mode())));
    for fan in FanChannel::ALL {
        text.push_str(&format!(
            "{} fan: {}, speed setting {}\r\n",
            fan.name,
            shown(device.get_fan_behavior(fan)),
            shown(device.get_fan_boost(fan))
        ));
    }
    for sensor in &caps.sensors {
        text.push_str(&format!("{sensor}: {}\r\n", shown(device.read_sensor(*sensor))));
    }
    text.push_str(&format!("CoolBoost: {}\r\n", shown(device.get_cool_boost())));
    text.push_str(&format!("Battery: {}\r\n", shown(device.get_battery_health())));
    text.push_str(&format!("USB charging: {}\r\n", shown(device.get_usb_charging())));
    text
}

fn main() {
    let text = report();
    print!("{}", text.replace("\r\n", "\n"));
    let file = std::env::current_exe()
        .ok()
        .and_then(|exe| exe.parent().map(|folder| folder.join("acertoolkit-probe.txt")))
        .unwrap_or_else(|| PathBuf::from("acertoolkit-probe.txt"));
    match std::fs::write(&file, &text) {
        Ok(()) => println!("\nSaved to {}", file.display()),
        Err(error) => println!("\nCould not save {}: {error}", file.display()),
    }
    if std::env::args().all(|a| a != "--no-wait") {
        print!("Press Enter to close.");
        let _ = io::stdout().flush();
        let _ = io::stdin().lock().lines().next();
    }
}
