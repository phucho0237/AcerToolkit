//! What the firmware of this laptop answers (C#'s `DeviceCapabilities.Probe`). Probed once at start; every probe is a
//! read. The diagnostics text is the C# service's, line for line, so logs from both can be compared.

use std::fmt::Write as _;

use acertoolkit_contract::hardware::{DeviceCapabilities, OperatingMode, SensorId};
use acertoolkit_contract::wire::WireEnum;

use super::acer_device::AcerDevice;
use super::acer_protocol::*;
use super::battery_protocol;
use super::keyboard_protocol;
use super::smbios::{AcerSmbios, GamingRecord};
use super::wmi::{WmiError, WmiResult};

pub const NOT_PRESENT: &str =
    "AcerGamingFunction is not present: this is not an Acer gaming laptop, or its WMI driver is missing.";
pub const ACCESS_DENIED: &str =
    "Access denied: the Acer gaming firmware needs administrator rights (the Acer Toolkit service runs as SYSTEM).";
const PREVIEW: &str = "Preview mode (ACERTOOLKIT_PREVIEW=1): AcerGamingFunction is not present, every feature is shown but none is sent to the hardware.";

/// `ACERTOOLKIT_PREVIEW=1` on a PC without the Acer firmware: every card is shown so the UI can be looked at, but
/// `firmware_present` stays false, so nothing is sent to the hardware.
pub fn preview_requested() -> bool {
    std::env::var("ACERTOOLKIT_PREVIEW").as_deref() == Ok("1")
}

pub fn preview() -> DeviceCapabilities {
    DeviceCapabilities {
        sensors: SensorId::ALL.to_vec(),
        fan_control: true,
        cool_boost: true,
        operating_modes: vec![
            OperatingMode::Quiet,
            OperatingMode::Balanced,
            OperatingMode::Performance,
            OperatingMode::Turbo,
        ],
        gpu_switch: true,
        rgb_keyboard: true,
        backlight_auto_off: true,
        windows_key_lock: true,
        lcd_overdrive: true,
        battery_charge_limit: true,
        battery_calibration: true,
        usb_charging: true,
        boot_animation: true,
        custom_boot_logo_record: true,
        diagnostics: PREVIEW.into(),
        ..DeviceCapabilities::default()
    }
}

fn hex(value: Option<u64>) -> String {
    value.map_or_else(|| "error".into(), |v| format!("0x{v:X}"))
}

/// C#'s `bool.ToString()`.
fn csharp(value: bool) -> &'static str {
    if value { "True" } else { "False" }
}

fn ok(value: Option<u64>) -> bool {
    value.is_some_and(is_ok)
}

fn join<T: std::fmt::Display>(items: &[T]) -> String {
    items.iter().map(T::to_string).collect::<Vec<_>>().join(", ")
}

/// Probes the firmware with SMBIOS read from this PC. A WMI failure other than access denied comes out, as C#'s
/// `AcerWmiException` does (the engine then fails to start).
pub fn probe(device: &mut AcerDevice) -> WmiResult<DeviceCapabilities> {
    probe_with(device, AcerSmbios::read, preview_requested())
}

/// Probes the firmware; `smbios` is read only when the firmware is there.
pub fn probe_with(
    device: &mut AcerDevice,
    smbios: impl FnOnce() -> AcerSmbios,
    preview: bool,
) -> WmiResult<DeviceCapabilities> {
    match probe_present(device, smbios) {
        Ok(Some(caps)) => Ok(caps),
        Ok(None) if preview => Ok(self::preview()),
        Ok(None) => Ok(DeviceCapabilities {
            diagnostics: NOT_PRESENT.into(),
            ..DeviceCapabilities::default()
        }),
        Err(WmiError::AccessDenied) => Ok(DeviceCapabilities {
            access_denied: true,
            diagnostics: ACCESS_DENIED.into(),
            ..DeviceCapabilities::default()
        }),
        Err(error) => Err(error),
    }
}

fn probe_present(
    device: &mut AcerDevice,
    smbios: impl FnOnce() -> AcerSmbios,
) -> WmiResult<Option<DeviceCapabilities>> {
    if !device.is_present()? {
        return Ok(None);
    }
    let mut log = String::new();
    // C#'s StringBuilder.AppendLine.
    let mut line = |text: String| {
        log.push_str(&text);
        log.push_str("\r\n");
    };

    // Sensors: the AN515-57 answers 0x227000000 → CPU temp, CPU fan, system temp, GPU fan, GPU temp.
    let sensors_raw = device.raw(GAMING_CLASS, "GetGamingSysInfo", SUPPORTED_SENSORS_QUERY)?;
    line(format!("GetGamingSysInfo(0x00) = {}", hex(sensors_raw)));
    // In the order C#'s HashSet gives them back: as they were added.
    let mut sensors: Vec<SensorId> = Vec::new();
    if let Some(raw) = sensors_raw.filter(|r| is_ok(*r)) {
        let mask = raw >> 24;
        sensors.extend(
            SensorId::ALL
                .iter()
                .copied()
                .filter(|id| mask & (1 << (*id as u64 - 1)) != 0),
        );
    }
    for id in SensorId::ALL.iter().copied() {
        if !sensors.contains(&id) && device.read_sensor(id)?.is_some() {
            sensors.push(id);
        }
    }
    if sensors.contains(&SensorId::GpuFanSpeed) && !sensors.contains(&SensorId::GpuTemperature) {
        sensors.push(SensorId::GpuTemperature); // reads 0 while the dGPU sleeps
    }
    line(format!("=> sensors: {}", join(&sensors)));

    let cpu_behavior = device.raw(
        GAMING_CLASS,
        "GetGamingFanBehavior",
        fan_behavior_query(FanChannel::CPU),
    )?;
    line(format!("GetGamingFanBehavior(CPU) = {}", hex(cpu_behavior)));
    let fan_control = sensors.contains(&SensorId::CpuFanSpeed) && ok(cpu_behavior);

    let action_class = device.transport().is_class_available(ACTION_CLASS)?;
    let cool_raw = if action_class {
        device.raw(ACTION_CLASS, "GetFunction", COOL_BOOST_GET_INPUT)?
    } else {
        None
    };
    line(format!("APGeAction CoolBoost = {}", hex(cool_raw)));

    let mask_raw = device.raw(
        GAMING_CLASS,
        "GetGamingMiscSetting",
        misc_get_input(MiscSetting::SupportedOperatingModes),
    )?;
    let mode_raw = device.raw(
        GAMING_CLASS,
        "GetGamingMiscSetting",
        misc_get_input(MiscSetting::OperatingMode),
    )?;
    line(format!(
        "misc SupportedOperatingModes = {}, OperatingMode = {}",
        hex(mask_raw),
        hex(mode_raw)
    ));
    let mut modes = Vec::new();
    if let Some(mask) = mask_raw.filter(|m| is_ok(*m)) {
        modes = decode_operating_mode_mask(mask);
    }
    if modes.is_empty()
        && mode_raw.is_some_and(|m| is_ok(m) && OperatingMode::from_number(i64::from(misc_value(m))).is_some())
    {
        modes = vec![
            OperatingMode::Quiet,
            OperatingMode::Balanced,
            OperatingMode::Performance,
        ];
    }
    if !modes.is_empty() && !modes.contains(&OperatingMode::Balanced) {
        modes.push(OperatingMode::Balanced);
        modes.sort();
    }

    let gpu_support_raw = device.raw(
        GAMING_CLASS,
        "GetGamingMiscSetting",
        misc_get_input(MiscSetting::GpuModeSupport),
    )?;
    let gpu_mode_raw = device.raw(
        GAMING_CLASS,
        "GetGamingMiscSetting",
        misc_get_input(MiscSetting::GpuMode),
    )?;
    line(format!(
        "misc GpuModeSupport = {}, GpuMode = {}",
        hex(gpu_support_raw),
        hex(gpu_mode_raw)
    ));
    let gpu_modes = gpu_support_raw.filter(|g| is_ok(*g)).map_or(0, misc_value);
    let gpu_switch = gpu_modes & 3 == 3 && gpu_mode_raw.is_some_and(|g| is_ok(g) && misc_value(g) != 0xFF);

    let backlight = device.get_keyboard_backlight()?;
    line(format!(
        "GetGamingKBBacklight = {}",
        backlight.as_deref().map_or_else(|| "error".into(), upper_hex)
    ));
    let zone1 = device.raw(GAMING_CLASS, "GetGamingRgbKb", keyboard_protocol::zone_color_query(1))?;
    line(format!("GetGamingRgbKb(1) = {}", hex(zone1)));
    let rgb = backlight.is_some() || ok(zone1);

    let timeout_raw = if action_class {
        device.raw(
            ACTION_CLASS,
            "GetFunction",
            keyboard_protocol::backlight_timeout_query(keyboard_protocol::BACKLIGHT_HOTKEY),
        )?
    } else {
        None
    };
    line(format!("APGeAction backlight timeout (0x84) = {}", hex(timeout_raw)));
    let auto_off = ok(timeout_raw);

    let profile_raw = device.raw(GAMING_CLASS, "GetGamingProfile", keyboard_protocol::PROFILE_QUERY)?;
    line(format!("GetGamingProfile = {}", hex(profile_raw)));
    let profile = profile_raw.filter(|p| is_ok(*p));
    let win_key = profile.is_some_and(|p| keyboard_protocol::windows_key_value(p).is_some());
    let overdrive = profile.is_some_and(keyboard_protocol::lcd_overdrive_supported);

    let battery_outputs = if device.transport().is_class_available(BATTERY_CLASS)? {
        device.call(
            BATTERY_CLASS,
            "GetBatteryHealthControlStatus",
            &battery_protocol::status_arguments(),
        )?
    } else {
        None
    };
    line(format!(
        "BatteryControl status = {}",
        battery_outputs
            .as_ref()
            .map_or_else(|| "error".into(), ToString::to_string)
    ));
    let battery_status = battery_outputs.as_ref().and_then(battery_protocol::decode_status);

    let usb_raw = if action_class {
        device.raw(ACTION_CLASS, "GetFunction", USB_CHARGING_QUERY)?
    } else {
        None
    };
    line(format!("APGeAction USB charging = {}", hex(usb_raw)));

    let boost_raw = device.raw(GAMING_CLASS, "GetGamingSysInfo", BATTERY_STATUS_QUERY)?;
    line(format!("GetGamingSysInfo(0x02) = {}", hex(boost_raw)));

    let boot_raw = device.raw(
        GAMING_CLASS,
        "GetGamingMiscSetting",
        misc_get_input(MiscSetting::BootAnimation),
    )?;
    line(format!("misc BootAnimation = {}", hex(boot_raw)));
    let custom_logo_raw = device.raw(
        GAMING_CLASS,
        "GetGamingMiscSetting",
        misc_get_input(MiscSetting::CustomBootLogo),
    )?;
    line(format!("misc CustomBootLogo = {}", hex(custom_logo_raw)));
    let smbios = smbios();
    line(format!(
        "SMBIOS gaming interface {}, records: {}",
        smbios
            .gaming_version()
            .map_or_else(|| "absent".into(), |v| format!("{v:.2}")),
        smbios
            .gaming_records
            .iter()
            .map(|r| format!("{:02X}={:X}", r.id, r.value))
            .collect::<Vec<_>>()
            .join(" ")
    ));

    let on_off = |raw: Option<u64>| raw.is_some_and(|r| is_ok(r) && misc_value(r) <= 1);
    let mut ordered = sensors.clone();
    ordered.sort();
    let caps = DeviceCapabilities {
        firmware_present: true,
        access_denied: false,
        sensors: ordered,
        fan_control,
        cool_boost: ok(cool_raw),
        operating_modes: modes,
        gpu_switch,
        rgb_keyboard: rgb,
        backlight_auto_off: auto_off,
        windows_key_lock: win_key,
        lcd_overdrive: overdrive,
        battery_charge_limit: battery_status.is_some_and(|s| s.health_mode_supported),
        battery_calibration: battery_status.is_some_and(|s| s.calibration_supported),
        usb_charging: ok(usb_raw),
        battery_boost_flag: ok(boost_raw),
        boot_animation: on_off(boot_raw),
        custom_boot_logo_switch: on_off(custom_logo_raw),
        custom_boot_logo_record: smbios.gaming(GamingRecord::CustomBootLogo) == Some(1),
        gaming_interface_version: smbios.gaming_version(),
        diagnostics: String::new(),
    };
    line(format!(
        "=> fans={} coolBoost={} modes=[{}] gpuSwitch={}",
        csharp(caps.fan_control),
        csharp(caps.cool_boost),
        join(&caps.operating_modes),
        csharp(caps.gpu_switch)
    ));
    line(format!(
        "=> rgb={} autoOff={} winKey={} overdrive={}",
        csharp(caps.rgb_keyboard),
        csharp(caps.backlight_auto_off),
        csharp(caps.windows_key_lock),
        csharp(caps.lcd_overdrive)
    ));
    let mut last = String::new();
    let _ = write!(
        last,
        "=> chargeLimit={} calibration={} usbCharging={} bootAnimation={} customBootLogo record={} switch={}",
        csharp(caps.battery_charge_limit),
        csharp(caps.battery_calibration),
        csharp(caps.usb_charging),
        csharp(caps.boot_animation),
        csharp(caps.custom_boot_logo_record),
        csharp(caps.custom_boot_logo_switch)
    );
    line(last);
    Ok(Some(DeviceCapabilities {
        diagnostics: log,
        ..caps
    }))
}

/// C#'s `Convert.ToHexString`.
pub fn upper_hex(bytes: &[u8]) -> String {
    bytes.iter().fold(String::new(), |mut text, b| {
        let _ = write!(text, "{b:02X}");
        text
    })
}
