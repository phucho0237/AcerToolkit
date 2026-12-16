//! The firmware layer against fakes: the capabilities probe gives the C# probe's text (fixtures recorded from C#), and
//! the device reads and writes a fake AN515-57 as the laptop expects.

use std::fs;
use std::path::PathBuf;

use acertoolkit_contract::hardware::{
    DeviceCapabilities, GpuMode, KeyboardDirection, KeyboardEffect, OperatingMode, SensorId,
};
use acertoolkit_engine::hardware::acer_device::AcerDevice;
use acertoolkit_engine::hardware::acer_protocol::{FanBehavior, FanChannel};
use acertoolkit_engine::hardware::an515::An515;
use acertoolkit_engine::hardware::battery_protocol::BatteryFunction;
use acertoolkit_engine::hardware::capabilities::{self, ACCESS_DENIED, NOT_PRESENT};
use acertoolkit_engine::hardware::fake::{Answer, Call, FakeTransport, Input, Model};
use acertoolkit_engine::hardware::keyboard_protocol::{self, RgbColor};
use acertoolkit_engine::hardware::smbios::{AcerSmbios, SmbiosRecord};
use acertoolkit_engine::hardware::wmi::{WmiError, WmiResult};

fn fixtures() -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../acertoolkit-contract/tests/fixtures/capabilities")
}

fn device(fake: &FakeTransport) -> AcerDevice {
    AcerDevice::new(Box::new(fake.clone())).without_settling()
}

fn without_smbios(text: &str) -> String {
    text.lines()
        .map(|line| {
            if line.starts_with("SMBIOS gaming interface ") {
                "SMBIOS (this PC's)"
            } else {
                line
            }
        })
        .map(|line| format!("{line}\r\n"))
        .collect()
}

#[test]
fn the_probe_logs_what_the_csharp_probe_logs() {
    let cases: [(&str, &[&str]); 2] = [
        ("taking", &[]),
        (
            "refusing",
            &[
                "GetGamingSysInfo",
                "GetGamingMiscSetting",
                "GetFunction",
                "GetGamingProfile",
            ],
        ),
    ];
    for (name, refused) in cases {
        let fake = FakeTransport::new();
        for method in refused {
            fake.refuse(method);
        }
        let caps = capabilities::probe_with(&mut device(&fake), AcerSmbios::default, false).unwrap();
        let text = fs::read_to_string(fixtures().join(format!("{name}.txt"))).unwrap();
        assert_eq!(without_smbios(&caps.diagnostics), text, "{name}");
        let json = fs::read_to_string(fixtures().join(format!("{name}.json"))).unwrap();
        let expected: DeviceCapabilities = serde_json::from_str(&json).unwrap();
        assert_eq!(
            DeviceCapabilities {
                diagnostics: String::new(),
                ..caps
            },
            expected,
            "{name}"
        );
    }
}

#[test]
fn the_smbios_line_is_written_as_csharp_writes_it() {
    let (fake, _) = An515::transport();
    let smbios = || AcerSmbios {
        gaming_major: Some(2),
        gaming_minor: Some(83),
        gaming_records: vec![SmbiosRecord { id: 0x08, value: 4 }, SmbiosRecord { id: 0x0D, value: 1 }],
    };
    let caps = capabilities::probe_with(&mut device(&fake), smbios, false).unwrap();
    assert!(
        caps.diagnostics
            .contains("\r\nSMBIOS gaming interface 2.83, records: 08=4 0D=1\r\n")
    );
    assert!(caps.custom_boot_logo_record);
    assert_eq!(caps.gaming_interface_version, Some(2.83));
    let absent = capabilities::probe_with(&mut device(&fake), AcerSmbios::default, false).unwrap();
    assert!(
        absent
            .diagnostics
            .contains("\r\nSMBIOS gaming interface absent, records: \r\n")
    );
}

#[test]
fn the_an515_is_probed_as_the_laptop() {
    let (fake, _) = An515::transport();
    let caps = capabilities::probe_with(&mut device(&fake), AcerSmbios::default, false).unwrap();
    assert!(caps.firmware_present && caps.fan_control && caps.cool_boost && caps.rgb_keyboard);
    assert_eq!(
        caps.sensors,
        vec![
            SensorId::CpuTemperature,
            SensorId::CpuFanSpeed,
            SensorId::SystemTemperature,
            SensorId::GpuFanSpeed,
            SensorId::GpuTemperature
        ]
    );
    assert_eq!(
        caps.operating_modes,
        vec![
            OperatingMode::Quiet,
            OperatingMode::Balanced,
            OperatingMode::Performance
        ]
    );
    assert!(!caps.gpu_switch);
    assert!(caps.battery_charge_limit && caps.battery_calibration && caps.usb_charging);
    assert!(caps.diagnostics.starts_with("GetGamingSysInfo(0x00) = 0x227000000\r\n=> sensors: CpuTemperature, CpuFanSpeed, SystemTemperature, GpuFanSpeed, GpuTemperature\r\n"));
    assert!(
        caps.diagnostics
            .contains("\r\nBatteryControl status = uFunctionList=0x3 uFunctionStatus=[0000000000] uReturn=[0000]\r\n")
    );
    assert!(
        caps.diagnostics
            .contains("\r\nGetGamingKBBacklight = 0004640001FFFFFF0000000000000000\r\n")
    );
    // Only reads.
    assert!(fake.methods().iter().all(|m| m.is_empty() || m.starts_with("Get")));
}

#[test]
fn without_the_firmware_the_probe_says_so_or_previews() {
    let (fake, firmware) = An515::transport();
    firmware.firmware().classes.clear();
    let caps = capabilities::probe_with(&mut device(&fake), AcerSmbios::default, false).unwrap();
    assert!(!caps.firmware_present && !caps.access_denied);
    assert_eq!(caps.diagnostics, NOT_PRESENT);
    let preview = capabilities::probe_with(&mut device(&fake), AcerSmbios::default, true).unwrap();
    assert!(!preview.firmware_present && preview.fan_control && preview.sensors.len() == 5);
    assert!(preview.diagnostics.starts_with("Preview mode"));
}

#[test]
fn access_denied_is_its_own_answer_and_other_failures_come_out() {
    let fake = FakeTransport::new();
    fake.set_access_denied(true);
    let caps = capabilities::probe_with(&mut device(&fake), AcerSmbios::default, false).unwrap();
    assert!(caps.access_denied && !caps.firmware_present);
    assert_eq!(caps.diagnostics, ACCESS_DENIED);

    let fake = FakeTransport::new();
    fake.set_failing(true);
    assert!(capabilities::probe_with(&mut device(&fake), AcerSmbios::default, false).is_err());
}

#[test]
fn the_device_reads_and_writes_the_an515() {
    let (fake, firmware) = An515::transport();
    let mut device = device(&fake);
    firmware.set_sensor(SensorId::CpuTemperature, 71);
    assert_eq!(device.read_sensor(SensorId::CpuTemperature), Ok(Some(71)));

    assert_eq!(device.get_fan_behavior(FanChannel::GPU), Ok(Some(FanBehavior::Auto)));
    assert_eq!(
        device.set_fan_behavior(&[
            (FanChannel::CPU, FanBehavior::Custom),
            (FanChannel::GPU, FanBehavior::Max)
        ]),
        Ok(true)
    );
    assert_eq!(firmware.firmware().behaviors, [FanBehavior::Custom, FanBehavior::Max]);
    assert_eq!(device.set_fan_behavior(&[]), Ok(false));
    assert_eq!(device.set_fan_speed(FanChannel::CPU, 150), Ok(true));
    assert_eq!(device.get_fan_boost(FanChannel::CPU), Ok(Some(100)));

    assert_eq!(device.set_cool_boost(true), Ok(true));
    assert_eq!(device.get_cool_boost(), Ok(Some(true)));

    assert_eq!(device.set_usb_charging(true, 20), Ok(true));
    let usb = device.get_usb_charging().unwrap().unwrap();
    assert!(usb.on && usb.floor == Some(20));
    assert_eq!(device.set_usb_charging(true, 25), Ok(false), "only 10, 20 or 30");

    assert_eq!(device.set_battery_function(BatteryFunction::HealthMode, true), Ok(true));
    let health = device.get_battery_health().unwrap().unwrap();
    assert!(health.health_mode && !health.calibrating && health.health_mode_supported);
    assert_eq!(device.get_battery_boost(), Ok(Some(false)));

    assert_eq!(device.get_gpu_mode(), Ok(Some(GpuMode::Hybrid)));
    assert_eq!(device.set_boot_animation(false), Ok(true));
    assert_eq!(device.get_boot_animation(), Ok(Some(false)));
    assert_eq!(device.get_custom_boot_logo(), Ok(Some(false)));
}

#[test]
fn every_mode_goes_out_from_balanced() {
    let (fake, firmware) = An515::transport();
    let mut device = device(&fake);
    assert_eq!(device.set_operating_mode(OperatingMode::Performance), Ok(true));
    assert_eq!(device.set_operating_mode(OperatingMode::Balanced), Ok(true));
    assert_eq!(device.set_operating_mode(OperatingMode::Quiet), Ok(true));
    assert_eq!(firmware.firmware().modes_set, vec![1, 4, 1, 1, 0]);
    assert_eq!(device.get_operating_mode(), Ok(Some(OperatingMode::Quiet)));
    assert_eq!(
        device.get_supported_operating_modes(),
        Ok(Some(vec![
            OperatingMode::Quiet,
            OperatingMode::Balanced,
            OperatingMode::Performance
        ]))
    );

    // A failed reset to Balanced leaves the target unsent.
    fake.refuse("SetGamingMiscSetting");
    firmware.firmware().modes_set.clear();
    assert_eq!(device.set_operating_mode(OperatingMode::Performance), Ok(false));
    assert_eq!(fake.inputs("SetGamingMiscSetting").last(), Some(&0x10B));
}

#[test]
fn the_keyboard_is_read_and_written() {
    let (fake, firmware) = An515::transport();
    let mut device = device(&fake);
    let record = keyboard_protocol::decode_backlight(device.get_keyboard_backlight().unwrap().as_deref()).unwrap();
    assert_eq!(record.effect, KeyboardEffect::Static);
    assert_eq!((record.brightness, record.color), (100, RgbColor::WHITE));

    let payload = keyboard_protocol::backlight_payload(
        KeyboardEffect::Wave,
        5,
        60,
        KeyboardDirection::Left,
        RgbColor { r: 1, g: 2, b: 3 },
    );
    assert_eq!(device.set_keyboard_backlight(&payload), Ok(true));
    assert_eq!(firmware.firmware().keyboard, payload.to_vec());

    let red = RgbColor { r: 255, g: 0, b: 0 };
    assert_eq!(device.set_zone_color(3, red), Ok(true));
    assert_eq!(device.get_zone_color(3), Ok(Some(red)));
    assert_eq!(device.set_zones_enabled(&[true, false, true, false]), Ok(true));
    assert_eq!(firmware.firmware().zones_on, 0b0101);

    assert_eq!(device.set_backlight_timeout(60, 30), Ok(true));
    assert_eq!(device.get_backlight_timeout(), Ok(Some((50, 30))));

    assert_eq!(device.set_windows_key_enabled(false), Ok(true));
    let profile = device.get_gaming_profile().unwrap().unwrap();
    assert_eq!(keyboard_protocol::windows_key_value(profile), Some(false));
    assert_eq!(device.set_lcd_overdrive(true), Ok(true));
    let profile = device.get_gaming_profile().unwrap().unwrap();
    assert!(keyboard_protocol::lcd_overdrive_value(profile));
    assert_eq!(keyboard_protocol::windows_key_value(profile), Some(false));
}

/// A firmware that fails one way for every call.
struct Failing(WmiError);

impl Model for Failing {
    fn answer(&mut self, _: &Call) -> Option<WmiResult<Answer>> {
        Some(Err(self.0.clone()))
    }
}

#[test]
fn a_refusing_firmware_degrades_and_access_denied_comes_out() {
    let fake = FakeTransport::with_model(Failing(WmiError::Failed("refused".into())));
    let mut refusing = device(&fake);
    assert_eq!(refusing.read_sensor(SensorId::CpuTemperature), Ok(None));
    assert_eq!(refusing.set_cool_boost(true), Ok(false));
    assert_eq!(refusing.get_keyboard_backlight(), Ok(None));
    assert_eq!(refusing.get_battery_health(), Ok(None));

    let fake = FakeTransport::with_model(Failing(WmiError::AccessDenied));
    let mut denied = AcerDevice::new(Box::new(fake.clone())).without_settling();
    assert_eq!(
        denied.read_sensor(SensorId::CpuTemperature),
        Err(WmiError::AccessDenied)
    );
    assert_eq!(denied.set_keyboard_backlight(&[0; 16]), Err(WmiError::AccessDenied));
    assert!(matches!(fake.calls()[0].input, Input::Int(_)));
}
