//! The AN515-57's four-zone RGB keyboard, through the embedded controller's WMI methods (C#'s `KeyboardController`).
//! The device lives on the control loop, which runs one thing at a time, so there is no lock here as in C#.

use acertoolkit_contract::hardware::KeyboardEffect;
use acertoolkit_contract::settings::KeyboardLighting;

use crate::hardware::acer_device::AcerDevice;
use crate::hardware::keyboard_protocol::{self, MAX_SPEED, MIN_SPEED, RgbColor, ZONES};
use crate::hardware::wmi::WmiResult;
use crate::log;

fn zone_color(lighting: &KeyboardLighting, i: usize) -> &str {
    lighting.zone_colors.get(i).unwrap_or(&lighting.color)
}

/// Sends a lighting setup in OpenSense's order (its EcKeyboardBackend): an effect is the backlight record alone; Static
/// switches all four zones on, then sends the record, then each zone's colour. Every part is sent even when one is
/// refused.
pub fn apply(device: &mut AcerDevice, lighting: &KeyboardLighting) -> WmiResult<bool> {
    let payload = keyboard_protocol::backlight_payload(
        lighting.effect,
        lighting.speed,
        lighting.brightness,
        lighting.direction,
        RgbColor::from_hex(&lighting.color),
    );
    let ok = if lighting.effect != KeyboardEffect::Static {
        device.set_keyboard_backlight(&payload)?
    } else {
        let mut ok = device.set_zones_enabled(&[true; ZONES])?;
        ok &= device.set_keyboard_backlight(&payload)?;
        for zone in 1..=ZONES {
            ok &= device.set_zone_color(zone, RgbColor::from_hex(zone_color(lighting, zone - 1)))?;
        }
        ok
    };
    log::write(&format!(
        "Keyboard: {} speed {} brightness {}% → {}",
        lighting.effect,
        lighting.speed,
        lighting.brightness,
        if ok { "ok" } else { "refused" }
    ));
    Ok(ok)
}

/// Turns the backlight off (brightness 0) and keeps the effect.
pub fn turn_off(device: &mut AcerDevice, current: &KeyboardLighting) -> WmiResult<bool> {
    apply(
        device,
        &KeyboardLighting {
            brightness: 0,
            ..current.clone()
        },
    )
}

/// The keyboard shows `wanted`: only what the effect uses is compared, as the firmware keeps it.
pub fn same_lighting(shown: &KeyboardLighting, wanted: &KeyboardLighting) -> bool {
    let same = |a: &str, b: &str| RgbColor::from_hex(a) == RgbColor::from_hex(b);
    let effect = wanted.effect;
    if shown.effect != effect || shown.brightness != wanted.brightness.clamp(0, 100) {
        return false;
    }
    if keyboard_protocol::uses_speed(effect) && shown.speed != wanted.speed.clamp(MIN_SPEED, MAX_SPEED) {
        return false;
    }
    if keyboard_protocol::uses_direction(effect) && shown.direction != wanted.direction {
        return false;
    }
    if keyboard_protocol::uses_color(effect) && !same(&shown.color, &wanted.color) {
        return false;
    }
    if effect == KeyboardEffect::Static {
        for i in 0..ZONES {
            match shown.zone_colors.get(i) {
                Some(shown) if same(shown, zone_color(wanted, i)) => {}
                _ => return false,
            }
        }
    }
    true
}

/// What the firmware has now, as a lighting setup; `None` when it doesn't answer.
pub fn read(device: &mut AcerDevice) -> WmiResult<Option<KeyboardLighting>> {
    let Some(record) = keyboard_protocol::decode_backlight(device.get_keyboard_backlight()?.as_deref()) else {
        return Ok(None);
    };
    let mut zones = Vec::with_capacity(ZONES);
    for zone in 1..=ZONES {
        zones.push(device.get_zone_color(zone)?.unwrap_or(record.color).to_hex());
    }
    Ok(Some(KeyboardLighting {
        effect: record.effect,
        speed: record.speed,
        brightness: record.brightness,
        direction: record.direction,
        color: record.color.to_hex(),
        zone_colors: zones,
    }))
}

#[cfg(test)]
mod tests {
    use acertoolkit_contract::hardware::KeyboardDirection;
    use acertoolkit_contract::settings::KeyboardSettings;

    use super::*;
    use crate::hardware::an515::An515;
    use crate::hardware::fake::FakeTransport;
    use crate::log::testing;

    fn device(fake: &FakeTransport) -> AcerDevice {
        AcerDevice::new(Box::new(fake.clone())).without_settling()
    }

    #[test]
    fn static_switches_the_zones_on_then_sends_the_record_then_each_colour() {
        testing::use_memory();
        let (fake, firmware) = An515::transport();
        let preset = &KeyboardSettings::default_presets()[1];
        assert_eq!(apply(&mut device(&fake), preset), Ok(true));
        assert_eq!(
            fake.methods(),
            [
                "SetGamingLED",
                "SetGamingKBBacklight",
                "SetGamingRgbKb",
                "SetGamingRgbKb",
                "SetGamingRgbKb",
                "SetGamingRgbKb"
            ]
        );
        assert_eq!(firmware.firmware().zones[3], RgbColor::from_hex("#FF2DA8"));
        assert_eq!(
            testing::lines_here("Keyboard: Static speed 4 brightness 100% → ok").len(),
            1
        );
    }

    #[test]
    fn an_effect_is_the_record_alone_and_a_refusal_is_logged() {
        testing::use_memory();
        let (fake, _) = An515::transport();
        let wave = &KeyboardSettings::default_presets()[2];
        assert_eq!(apply(&mut device(&fake), wave), Ok(true));
        assert_eq!(fake.methods(), ["SetGamingKBBacklight"]);

        let fake = FakeTransport::new(); // has no backlight method
        assert_eq!(apply(&mut device(&fake), &KeyboardLighting::default()), Ok(false));
        assert_eq!(fake.methods().len(), 6, "every part is still sent");
        assert_eq!(testing::lines_here("→ refused").len(), 1);
    }

    #[test]
    fn what_was_applied_is_read_back_and_is_the_same() {
        testing::use_memory();
        let (fake, _) = An515::transport();
        let mut device = device(&fake);
        for preset in KeyboardSettings::default_presets() {
            apply(&mut device, &preset).unwrap();
            let shown = read(&mut device).unwrap().unwrap();
            assert!(same_lighting(&shown, &preset), "{preset:?} read as {shown:?}");
        }
        let off = KeyboardLighting {
            brightness: 0,
            ..KeyboardLighting::default()
        };
        turn_off(&mut device, &KeyboardLighting::default()).unwrap();
        assert!(same_lighting(&read(&mut device).unwrap().unwrap(), &off));
    }

    #[test]
    fn only_what_the_effect_uses_is_compared() {
        let shown = KeyboardLighting {
            effect: KeyboardEffect::Wave,
            speed: 9,
            color: "#000000".into(),
            ..KeyboardLighting::default()
        };
        let wanted = KeyboardLighting {
            effect: KeyboardEffect::Wave,
            speed: 12, // clamped to 9
            color: "#FFFFFF".into(),
            ..KeyboardLighting::default()
        };
        assert!(same_lighting(&shown, &wanted));
        assert!(!same_lighting(
            &shown,
            &KeyboardLighting {
                direction: KeyboardDirection::Left,
                ..wanted.clone()
            }
        ));
        let static_shown = KeyboardLighting {
            zone_colors: vec!["#ff2d55".into(); 3],
            ..KeyboardLighting::default()
        };
        assert!(
            !same_lighting(&static_shown, &KeyboardLighting::default()),
            "a zone missing"
        );
    }

    #[test]
    fn a_keyboard_that_doesnt_answer_reads_as_none() {
        let fake = FakeTransport::new();
        assert_eq!(read(&mut device(&fake)), Ok(None));
    }
}
