// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later, as the C# Hardware/KeyboardProtocol.cs.
//! Bit-level encoding of keyboard lighting and keyboard and display settings, in NitroSense's layout as on the AN515-57
//! (C#'s `KeyboardProtocol` and `RgbColor`). Pure functions.

use acertoolkit_contract::hardware::{KeyboardDirection, KeyboardEffect};
use acertoolkit_contract::wire::WireEnum;

pub const ZONES: usize = 4;
pub const MIN_SPEED: i32 = 1;
pub const MAX_SPEED: i32 = 9;

/// The backlight auto-off hotkey function of the AN515-57 (SMBIOS type 0xAA record 0x84).
pub const BACKLIGHT_HOTKEY: u8 = 0x84;

/// NitroSense offers five brightness steps; the firmware takes 0..100.
pub const BRIGHTNESS_LEVELS: [i32; 5] = [0, 25, 50, 75, 100];

/// The only auto-off delay NitroSense offers.
pub const AUTO_OFF_SECONDS: i32 = 30;

pub const PROFILE_QUERY: u64 = 0;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct RgbColor {
    pub r: u8,
    pub g: u8,
    pub b: u8,
}

impl RgbColor {
    pub const WHITE: RgbColor = RgbColor { r: 255, g: 255, b: 255 };

    pub fn to_hex(self) -> String {
        format!("#{:02X}{:02X}{:02X}", self.r, self.g, self.b)
    }

    /// `#RRGGBB` (the # is optional, and may be repeated); white for anything else, so a damaged saved colour can't
    /// stop the lighting.
    pub fn from_hex(hex: &str) -> RgbColor {
        let s = hex.trim_start_matches('#');
        match (s.len(), u32::from_str_radix(s, 16)) {
            (6, Ok(rgb)) if s.bytes().all(|b| b.is_ascii_hexdigit()) => RgbColor {
                r: (rgb >> 16) as u8,
                g: (rgb >> 8) as u8,
                b: rgb as u8,
            },
            _ => RgbColor::WHITE,
        }
    }
}

/// Neon and Wave are rainbow effects: the firmware draws its own colours.
pub fn uses_color(effect: KeyboardEffect) -> bool {
    !matches!(
        effect,
        KeyboardEffect::Static | KeyboardEffect::Neon | KeyboardEffect::Wave
    )
}

pub fn uses_direction(effect: KeyboardEffect) -> bool {
    matches!(effect, KeyboardEffect::Wave | KeyboardEffect::Shifting)
}

pub fn uses_speed(effect: KeyboardEffect) -> bool {
    effect != KeyboardEffect::Static
}

/// The 16-byte `SetGamingKBBacklight` payload as NitroSense sends it: an 8-byte record (effect, speed, brightness,
/// flags, direction, R, G, B), repeated, with byte 9 set to 1 and Wave flagged with `0x08` in byte 3. Meteor and
/// Twinkling get PredatorSense's tail, without which Twinkling stays dark on the AN515-57.
pub fn backlight_payload(
    effect: KeyboardEffect,
    speed: i32,
    brightness: i32,
    direction: KeyboardDirection,
    color: RgbColor,
) -> [u8; 16] {
    let colored = uses_color(effect);
    let record = [
        effect as u8,
        if uses_speed(effect) {
            speed.clamp(MIN_SPEED, MAX_SPEED) as u8
        } else {
            0
        },
        brightness.clamp(0, 100) as u8,
        if effect == KeyboardEffect::Wave { 0x08 } else { 0 },
        if uses_direction(effect) { direction as u8 } else { 0 },
        if colored { color.r } else { 0 },
        if colored { color.g } else { 0 },
        if colored { color.b } else { 0 },
    ];
    let mut payload = [0u8; 16];
    payload[..8].copy_from_slice(&record);
    if matches!(effect, KeyboardEffect::Meteor | KeyboardEffect::Twinkling) {
        payload[8] = 0x03;
    } else {
        payload[8..].copy_from_slice(&record);
    }
    payload[9] = 1;
    payload
}

/// `SetGamingRgbKb`: zone 1..4 and its colour.
pub fn zone_color_input(zone: usize, color: RgbColor) -> u64 {
    1 << (zone - 1) | u64::from(color.r) << 8 | u64::from(color.g) << 16 | u64::from(color.b) << 24
}

pub fn zone_color_query(zone: usize) -> u64 {
    1 << (zone - 1)
}

/// `SetGamingLED`: which zones are lit, 0x08 and bit 40 + n for zone n + 1 (all four: `0xF0000000008`). The AN515-57
/// (gaming interface 2.83) takes it as this integer; from 2.86 it is a 12- or 16-byte array.
pub fn zone_enable_input(zones_on: &[bool]) -> u64 {
    zones_on
        .iter()
        .take(4)
        .enumerate()
        .filter(|(_, on)| **on)
        .fold(0x08, |input, (i, _)| input | 1 << (40 + i))
}

/// R, G, B in bytes 1-3 (AN515-57: `0x552DFF00` is #FF2D55).
pub fn zone_color_value(output: u64) -> RgbColor {
    RgbColor {
        r: (output >> 8) as u8,
        g: (output >> 16) as u8,
        b: (output >> 24) as u8,
    }
}

/// The 8-byte backlight record from `GetGamingKBBacklight`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct BacklightRecord {
    pub effect: KeyboardEffect,
    pub speed: i32,
    pub brightness: i32,
    pub direction: KeyboardDirection,
    pub color: RgbColor,
}

pub fn decode_backlight(record: Option<&[u8]>) -> Option<BacklightRecord> {
    let record = record.filter(|r| r.len() >= 8)?;
    let effect = KeyboardEffect::from_number(i64::from(record[0]))?;
    Some(BacklightRecord {
        effect,
        speed: i32::from(record[1]).clamp(MIN_SPEED, MAX_SPEED),
        brightness: i32::from(record[2]).clamp(0, 100),
        direction: if record[4] == 2 {
            KeyboardDirection::Left
        } else {
            KeyboardDirection::Right
        },
        color: RgbColor {
            r: record[5],
            g: record[6],
            b: record[7],
        },
    })
}

// --- backlight auto-off (APGeAction, hotkey function 0x84) ------------------------------------------------------------

pub fn backlight_timeout_query(hotkey: u8) -> u64 {
    0x01 | u64::from(hotkey) << 8 | 0x80000
}

/// The brightness goes out as the nearest of [`BRIGHTNESS_LEVELS`] (the firmware turns any other value into 50 %).
pub fn backlight_timeout_input(hotkey: u8, brightness_percent: i32, timeout_seconds: i32) -> u64 {
    0x02 | u64::from(hotkey) << 8
        | 0x80000
        | u64::from(nearest_level(brightness_percent) as u8) << 32
        | u64::from(timeout_seconds as u8) << 40
}

/// The first of the nearest levels, as LINQ's `MinBy`.
pub fn nearest_level(percent: i32) -> i32 {
    let mut best = BRIGHTNESS_LEVELS[0];
    for level in BRIGHTNESS_LEVELS {
        if (level - percent).abs() < (best - percent).abs() {
            best = level;
        }
    }
    best
}

pub fn backlight_brightness_value(output: u64) -> i32 {
    ((output >> 32) & 0xFF) as i32
}

pub fn backlight_timeout_value(output: u64) -> i32 {
    ((output >> 40) & 0xFF) as i32
}

// --- gaming profile settings (Windows key, LCD overdrive) -------------------------------------------------------------

pub fn windows_key_input(enabled: bool) -> u64 {
    0x02 | u64::from(enabled) << 24
}

pub fn windows_key_value(output: u64) -> Option<bool> {
    match (output >> 24) & 0xFF {
        0 => Some(false),
        1 => Some(true),
        _ => None,
    }
}

pub fn lcd_overdrive_input(on: bool) -> u64 {
    0x10 | u64::from(on) << 48
}

pub fn lcd_overdrive_value(output: u64) -> bool {
    (output >> 48) & 0xFF == 1
}

/// The firmware answers 0 or 1 for panels that have overdrive and 0xFF for the others.
pub fn lcd_overdrive_supported(output: u64) -> bool {
    matches!((output >> 48) & 0xFF, 0 | 1)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn colours_read_as_csharp_reads_them() {
        assert_eq!(RgbColor::from_hex("#FF2D55").to_hex(), "#FF2D55");
        assert_eq!(RgbColor::from_hex("ff2d55").to_hex(), "#FF2D55");
        assert_eq!(RgbColor::from_hex("##ff2d55").to_hex(), "#FF2D55");
        assert_eq!(RgbColor::from_hex("red"), RgbColor::WHITE);
        assert_eq!(RgbColor::from_hex("#+12345"), RgbColor::WHITE);
        assert_eq!(zone_color_value(0x552D_FF00).to_hex(), "#FF2D55");
    }

    #[test]
    fn payloads_are_nitrosenses() {
        let red = RgbColor::from_hex("#FF0000");
        assert_eq!(
            backlight_payload(KeyboardEffect::Static, 4, 100, KeyboardDirection::Right, red),
            [0, 0, 100, 0, 0, 0, 0, 0, 0, 1, 100, 0, 0, 0, 0, 0]
        );
        assert_eq!(
            backlight_payload(KeyboardEffect::Wave, 12, 50, KeyboardDirection::Left, red),
            [3, 9, 50, 8, 2, 0, 0, 0, 3, 1, 50, 8, 2, 0, 0, 0]
        );
        assert_eq!(
            backlight_payload(KeyboardEffect::Twinkling, 3, 100, KeyboardDirection::Right, red),
            [7, 3, 100, 0, 0, 255, 0, 0, 3, 1, 0, 0, 0, 0, 0, 0]
        );
        assert_eq!(zone_enable_input(&[true; 4]), 0xF00_0000_0008);
    }

    #[test]
    fn the_backlight_record_and_settings_decode() {
        let record = decode_backlight(Some(&[1, 0, 200, 0, 2, 1, 2, 3])).unwrap();
        assert_eq!(record.effect, KeyboardEffect::Breathing);
        assert_eq!((record.speed, record.brightness), (1, 100));
        assert_eq!(record.direction, KeyboardDirection::Left);
        assert!(decode_backlight(Some(&[9, 0, 0, 0, 0, 0, 0, 0])).is_none());
        assert!(decode_backlight(Some(&[0; 7])).is_none());
        assert_eq!(nearest_level(60), 50);
        assert_eq!(nearest_level(62), 50);
        assert_eq!(nearest_level(-5), 0);
        assert_eq!(nearest_level(88), 100);
        assert_eq!(backlight_timeout_input(BACKLIGHT_HOTKEY, 60, 30), 0x1E32_0008_8402);
        assert_eq!(windows_key_value(0xFF << 24), None);
        assert!(lcd_overdrive_supported(1 << 48));
        assert!(!lcd_overdrive_supported(0xFF << 48));
    }
}
