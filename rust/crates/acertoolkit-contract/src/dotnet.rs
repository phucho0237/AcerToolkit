//! .NET values as System.Text.Json writes and reads them, where JSON has no type of its own for them: `DateTime`,
//! `Guid` and `byte[]`.

use std::fmt;
use std::str::FromStr;

use serde::{Deserialize, Deserializer, Serialize, Serializer, de};
use windows::Win32::Foundation::{FILETIME, SYSTEMTIME};
use windows::Win32::System::SystemInformation::GetSystemTimePreciseAsFileTime;
use windows::Win32::System::Time::{
    DYNAMIC_TIME_ZONE_INFORMATION, FileTimeToSystemTime, GetDynamicTimeZoneInformation, SystemTimeToFileTime,
    SystemTimeToTzSpecificLocalTimeEx, TzSpecificLocalTimeToSystemTimeEx,
};

// --- DateTime --------------------------------------------------------------------------------------------------------

/// .NET ticks (100 ns) in a second and in a day.
const TICKS_PER_SECOND: i64 = 10_000_000;
const TICKS_PER_DAY: i64 = 86_400 * TICKS_PER_SECOND;
/// From 0001-01-01 (.NET's tick 0) to 1601-01-01 (Windows' `FILETIME` 0).
const FILETIME_EPOCH_TICKS: i64 = 504_911_232_000_000_000;
/// From 0001-01-01 to 1970-01-01, in days.
const UNIX_EPOCH_DAYS: i64 = 719_162;
/// .NET's `DateTime.MaxValue.Ticks`.
const MAX_TICKS: i64 = 3_155_378_975_999_999_999;

/// How a `DateTime` says where its time is: System.Text.Json writes each differently.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub enum DateTimeKind {
    /// No zone (`DateTimeKind.Unspecified`): written without an offset.
    Unspecified,
    /// UTC: written with `Z`.
    Utc,
    /// Local time, this many minutes ahead of UTC: written with `+hh:mm`.
    Local(i16),
}

/// .NET's `DateTime`: a time in 100 ns ticks since 0001-01-01, and its kind. The service sends local times
/// (`DateTime.Now`), written as `2026-12-15T10:33:40.4776119+07:00`.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct DateTime {
    /// The clock time as written, in ticks: local time for [`DateTimeKind::Local`].
    ticks: i64,
    kind: DateTimeKind,
}

impl DateTime {
    /// Now, local, with this PC's offset (`DateTime.Now`).
    pub fn now() -> Self {
        // SAFETY: no arguments.
        let now = unsafe { GetSystemTimePreciseAsFileTime() };
        Self::local_from_utc(filetime_ticks(now))
    }

    /// The local time at `utc_ticks`, with this PC's offset then (the offset is 0 if Windows can't say).
    pub fn local_from_utc(utc_ticks: i64) -> Self {
        let offset = local_offset_minutes(utc_ticks).unwrap_or(0);
        Self {
            ticks: utc_ticks + i64::from(offset) * 60 * TICKS_PER_SECOND,
            kind: DateTimeKind::Local(offset),
        }
    }

    /// A UTC time.
    pub fn utc(ticks: i64) -> Self {
        Self {
            ticks,
            kind: DateTimeKind::Utc,
        }
    }

    pub fn kind(self) -> DateTimeKind {
        self.kind
    }

    /// The moment in UTC ticks; an unspecified time counts as UTC.
    pub fn utc_ticks(self) -> i64 {
        match self.kind {
            DateTimeKind::Local(offset) => self.ticks - i64::from(offset) * 60 * TICKS_PER_SECOND,
            _ => self.ticks,
        }
    }

    /// This time `seconds` later (or earlier), of the same kind.
    pub fn add_seconds(self, seconds: i64) -> Self {
        Self {
            ticks: self.ticks + seconds * TICKS_PER_SECOND,
            kind: self.kind,
        }
    }
}

impl Default for DateTime {
    /// `DateTime.MinValue`, as C# leaves a `DateTime` member nobody set.
    fn default() -> Self {
        Self {
            ticks: 0,
            kind: DateTimeKind::Unspecified,
        }
    }
}

fn filetime_ticks(time: FILETIME) -> i64 {
    ((i64::from(time.dwHighDateTime) << 32) | i64::from(time.dwLowDateTime)) + FILETIME_EPOCH_TICKS
}

fn to_filetime(ticks: i64) -> Option<FILETIME> {
    let value = u64::try_from(ticks - FILETIME_EPOCH_TICKS).ok()?;
    Some(FILETIME {
        dwLowDateTime: value as u32,
        dwHighDateTime: (value >> 32) as u32,
    })
}

fn time_zone() -> DYNAMIC_TIME_ZONE_INFORMATION {
    let mut zone = DYNAMIC_TIME_ZONE_INFORMATION::default();
    // SAFETY: fills the structure.
    unsafe { GetDynamicTimeZoneInformation(&mut zone) };
    zone
}

/// How far ahead of UTC this PC's clock is at `utc_ticks`, daylight saving included.
fn local_offset_minutes(utc_ticks: i64) -> Option<i16> {
    // Whole milliseconds both ways (SYSTEMTIME's precision), so the difference is whole minutes.
    let utc_ticks = utc_ticks - utc_ticks % 10_000;
    let mut utc = SYSTEMTIME::default();
    let mut local = SYSTEMTIME::default();
    let mut local_time = FILETIME::default();
    let zone = time_zone();
    // SAFETY: plain conversions between structures this function owns.
    unsafe {
        FileTimeToSystemTime(&to_filetime(utc_ticks)?, &mut utc).ok()?;
        SystemTimeToTzSpecificLocalTimeEx(Some(&zone), &utc, &mut local).ok()?;
        SystemTimeToFileTime(&local, &mut local_time).ok()?;
    }
    i16::try_from((filetime_ticks(local_time) - utc_ticks) / (60 * TICKS_PER_SECOND)).ok()
}

/// The UTC moment of a local clock time on this PC.
fn utc_of_local(local_ticks: i64) -> Option<i64> {
    let rest = local_ticks % 10_000;
    let mut local = SYSTEMTIME::default();
    let mut utc = SYSTEMTIME::default();
    let mut utc_time = FILETIME::default();
    let zone = time_zone();
    // SAFETY: as in local_offset_minutes.
    unsafe {
        FileTimeToSystemTime(&to_filetime(local_ticks - rest)?, &mut local).ok()?;
        TzSpecificLocalTimeToSystemTimeEx(Some(&zone), &local, &mut utc).ok()?;
        SystemTimeToFileTime(&utc, &mut utc_time).ok()?;
    }
    Some(filetime_ticks(utc_time) + rest)
}

/// Days since 1970-01-01 of a date (Howard Hinnant's `days_from_civil`).
fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
    let year = if month <= 2 { year - 1 } else { year };
    let era = year.div_euclid(400);
    let year_of_era = year - era * 400;
    let day_of_year = (153 * ((month + 9) % 12) + 2) / 5 + day - 1;
    let day_of_era = year_of_era * 365 + year_of_era / 4 - year_of_era / 100 + day_of_year;
    era * 146_097 + day_of_era - 719_468
}

/// The date of a day since 1970-01-01 (Howard Hinnant's `civil_from_days`).
fn civil_from_days(days: i64) -> (i64, i64, i64) {
    let days = days + 719_468;
    let era = days.div_euclid(146_097);
    let day_of_era = days - era * 146_097;
    let year_of_era = (day_of_era - day_of_era / 1460 + day_of_era / 36_524 - day_of_era / 146_096) / 365;
    let day_of_year = day_of_era - (365 * year_of_era + year_of_era / 4 - year_of_era / 100);
    let shifted_month = (5 * day_of_year + 2) / 153;
    let day = day_of_year - (153 * shifted_month + 2) / 5 + 1;
    let month = if shifted_month < 10 {
        shifted_month + 3
    } else {
        shifted_month - 9
    };
    (year_of_era + era * 400 + i64::from(month <= 2), month, day)
}

fn days_in_month(year: i64, month: i64) -> i64 {
    days_from_civil(if month == 12 { year + 1 } else { year }, month % 12 + 1, 1) - days_from_civil(year, month, 1)
}

impl fmt::Display for DateTime {
    /// As System.Text.Json writes it: ISO 8601, the fraction to 7 digits without trailing zeros (none for a whole
    /// second), then `Z`, `+hh:mm` or nothing, by kind.
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let days = self.ticks.div_euclid(TICKS_PER_DAY);
        let time = self.ticks.rem_euclid(TICKS_PER_DAY);
        let (year, month, day) = civil_from_days(days - UNIX_EPOCH_DAYS);
        let seconds = time / TICKS_PER_SECOND;
        write!(
            f,
            "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}",
            seconds / 3600,
            seconds / 60 % 60,
            seconds % 60
        )?;
        let fraction = time % TICKS_PER_SECOND;
        if fraction != 0 {
            let digits = format!("{fraction:07}");
            write!(f, ".{}", digits.trim_end_matches('0'))?;
        }
        match self.kind {
            DateTimeKind::Unspecified => Ok(()),
            DateTimeKind::Utc => f.write_str("Z"),
            DateTimeKind::Local(offset) => {
                let sign = if offset < 0 { '-' } else { '+' };
                let minutes = offset.unsigned_abs();
                write!(f, "{sign}{:02}:{:02}", minutes / 60, minutes % 60)
            }
        }
    }
}

/// Reads digits from the front of `text`.
fn digits(text: &mut &[u8], count: usize) -> Option<i64> {
    let (number, rest) = (text.get(..count)?, &text[count..]);
    if !number.iter().all(u8::is_ascii_digit) {
        return None;
    }
    *text = rest;
    Some(number.iter().fold(0, |n, d| n * 10 + i64::from(d - b'0')))
}

fn expect(text: &mut &[u8], byte: u8) -> Option<()> {
    let (&first, rest) = text.split_first()?;
    (first == byte).then(|| *text = rest)
}

impl FromStr for DateTime {
    type Err = String;

    /// What System.Text.Json reads as a `DateTime`: `yyyy-MM-dd`, optionally `THH:mm`, `:ss` and a fraction, then `Z`,
    /// `±hh`, `±hhmm` or `±hh:mm` (after a time only). A time with an offset becomes local time on this PC, as .NET reads
    /// it (here: kept at the offset it came with, so it is written back the same).
    fn from_str(s: &str) -> Result<Self, Self::Err> {
        let invalid = || format!("{s:?} is not a date and time");
        let mut text = s.as_bytes();
        let t = &mut text;
        let year = digits(t, 4).ok_or_else(invalid)?;
        expect(t, b'-').ok_or_else(invalid)?;
        let month = digits(t, 2).filter(|m| (1..=12).contains(m)).ok_or_else(invalid)?;
        expect(t, b'-').ok_or_else(invalid)?;
        let day = digits(t, 2).ok_or_else(invalid)?;
        if year == 0 || day == 0 || day > days_in_month(year, month) {
            return Err(invalid());
        }
        let mut ticks = (days_from_civil(year, month, day) + UNIX_EPOCH_DAYS) * TICKS_PER_DAY;
        if t.is_empty() {
            return Ok(Self {
                ticks,
                kind: DateTimeKind::Unspecified,
            });
        }

        expect(t, b'T').ok_or_else(invalid)?;
        let hour = digits(t, 2).filter(|h| *h < 24).ok_or_else(invalid)?;
        expect(t, b':').ok_or_else(invalid)?;
        let minute = digits(t, 2).filter(|m| *m < 60).ok_or_else(invalid)?;
        let mut second = 0;
        let mut fraction = 0;
        if t.first() == Some(&b':') {
            *t = &t[1..];
            second = digits(t, 2).filter(|s| *s < 60).ok_or_else(invalid)?;
            if t.first() == Some(&b'.') {
                *t = &t[1..];
                let count = t.iter().take_while(|b| b.is_ascii_digit()).count();
                if count == 0 || count > 16 {
                    return Err(invalid());
                }
                // Ticks hold 7 digits; .NET rounds the rest.
                let all = digits(t, count).ok_or_else(invalid)?;
                fraction = match count {
                    ..=7 => all * 10_i64.pow((7 - count) as u32),
                    _ => {
                        let scale = 10_i64.pow((count - 7) as u32);
                        (all + scale / 2) / scale
                    }
                };
            }
        }
        ticks += (hour * 3600 + minute * 60 + second) * TICKS_PER_SECOND + fraction;

        let kind = match t.first() {
            None => DateTimeKind::Unspecified,
            Some(b'Z') if t.len() == 1 => DateTimeKind::Utc,
            Some(&sign @ (b'+' | b'-')) => {
                *t = &t[1..];
                let hours = digits(t, 2).ok_or_else(invalid)?;
                let minutes = match t.len() {
                    0 => 0,
                    2 => digits(t, 2).ok_or_else(invalid)?,
                    3 => {
                        expect(t, b':').ok_or_else(invalid)?;
                        digits(t, 2).ok_or_else(invalid)?
                    }
                    _ => return Err(invalid()),
                };
                let offset = hours * 60 + minutes;
                if minutes >= 60 || offset > 14 * 60 {
                    return Err(invalid());
                }
                DateTimeKind::Local((if sign == b'-' { -offset } else { offset }) as i16)
            }
            _ => return Err(invalid()),
        };
        if !(0..=MAX_TICKS).contains(&ticks) {
            return Err(invalid());
        }
        Ok(Self { ticks, kind })
    }
}

impl Serialize for DateTime {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.collect_str(self)
    }
}

impl<'de> Deserialize<'de> for DateTime {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        String::deserialize(deserializer)?.parse().map_err(de::Error::custom)
    }
}

/// Local time on this PC at a clock time with no zone: what `DateTime.ToLocalTime` makes of an unspecified time.
pub fn local_clock_time(ticks: i64) -> Option<DateTime> {
    utc_of_local(ticks).map(DateTime::local_from_utc)
}

// --- Guid ------------------------------------------------------------------------------------------------------------

/// .NET's `Guid`, written in its `D` form, `381b4222-f694-41f0-9685-ff5bb260df2e`: the only form System.Text.Json reads.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, PartialOrd, Ord, Hash)]
pub struct Guid(pub u128);

impl Guid {
    /// `Guid.Empty`.
    pub const EMPTY: Guid = Guid(0);

    /// From Windows' `GUID` fields.
    pub const fn from_fields(data1: u32, data2: u16, data3: u16, data4: [u8; 8]) -> Self {
        Self(
            ((data1 as u128) << 96)
                | ((data2 as u128) << 80)
                | ((data3 as u128) << 64)
                | u64::from_be_bytes(data4) as u128,
        )
    }

    /// As a Windows `GUID`.
    pub fn to_windows(self) -> windows::core::GUID {
        windows::core::GUID::from_u128(self.0)
    }

    pub fn is_empty(self) -> bool {
        self.0 == 0
    }
}

impl fmt::Display for Guid {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        let v = self.0;
        write!(
            f,
            "{:08x}-{:04x}-{:04x}-{:04x}-{:012x}",
            (v >> 96) as u32,
            (v >> 80) as u16,
            (v >> 64) as u16,
            (v >> 48) as u16,
            v & 0xFFFF_FFFF_FFFF
        )
    }
}

impl FromStr for Guid {
    type Err = String;

    /// The `D` form only, hex digits in either case.
    fn from_str(s: &str) -> Result<Self, Self::Err> {
        let bytes = s.as_bytes();
        let shaped = bytes.len() == 36
            && bytes.iter().enumerate().all(|(i, b)| match i {
                8 | 13 | 18 | 23 => *b == b'-',
                _ => b.is_ascii_hexdigit(),
            });
        if !shaped {
            return Err(format!("{s:?} is not a GUID"));
        }
        let hex: String = s.chars().filter(|c| *c != '-').collect();
        u128::from_str_radix(&hex, 16).map(Guid).map_err(|e| e.to_string())
    }
}

impl Serialize for Guid {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.collect_str(self)
    }
}

impl<'de> Deserialize<'de> for Guid {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        String::deserialize(deserializer)?.parse().map_err(de::Error::custom)
    }
}

// --- byte[] ----------------------------------------------------------------------------------------------------------

const ALPHABET: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

/// Base64 as .NET writes `byte[]`: the standard alphabet, with padding.
pub fn base64_encode(bytes: &[u8]) -> String {
    let mut text = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let n = (u32::from(chunk[0]) << 16)
            | (u32::from(*chunk.get(1).unwrap_or(&0)) << 8)
            | u32::from(*chunk.get(2).unwrap_or(&0));
        for i in 0..4 {
            if i <= chunk.len() {
                text.push(ALPHABET[(n >> (18 - 6 * i) & 63) as usize] as char);
            } else {
                text.push('=');
            }
        }
    }
    text
}

/// Base64 as System.Text.Json reads `byte[]` (`Base64.DecodeFromUtf8`): whole groups of 4, padding where due, and
/// nothing else, not even white space.
pub fn base64_decode(text: &str) -> Result<Vec<u8>, String> {
    let invalid = || "the text isn't base64".to_owned();
    let bytes = text.as_bytes();
    if !bytes.len().is_multiple_of(4) {
        return Err(invalid());
    }
    let mut out = Vec::with_capacity(bytes.len() / 4 * 3);
    let groups = bytes.len() / 4;
    for (index, group) in bytes.chunks(4).enumerate() {
        let last = index + 1 == groups;
        let padding = group.iter().rev().take_while(|b| **b == b'=').count();
        if padding > 2 || (padding > 0 && !last) {
            return Err(invalid());
        }
        let mut n = 0u32;
        for &b in &group[..4 - padding] {
            let value = ALPHABET.iter().position(|a| *a == b).ok_or_else(invalid)? as u32;
            n = (n << 6) | value;
        }
        n <<= 6 * padding as u32;
        let decoded = [(n >> 16) as u8, (n >> 8) as u8, n as u8];
        out.extend_from_slice(&decoded[..3 - padding]);
    }
    Ok(out)
}

/// `byte[]` as a base64 string.
pub mod base64_bytes {
    use super::*;

    pub fn serialize<S: Serializer>(bytes: &[u8], serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(&base64_encode(bytes))
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Vec<u8>, D::Error> {
        base64_decode(&String::deserialize(deserializer)?).map_err(de::Error::custom)
    }
}

/// `byte[]?`: null, or a base64 string.
pub mod base64_bytes_opt {
    use super::*;

    pub fn serialize<S: Serializer>(bytes: &Option<Vec<u8>>, serializer: S) -> Result<S::Ok, S::Error> {
        match bytes {
            Some(bytes) => base64_bytes::serialize(bytes, serializer),
            None => serializer.serialize_none(),
        }
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Option<Vec<u8>>, D::Error> {
        Option::<String>::deserialize(deserializer)?
            .map(|text| base64_decode(&text))
            .transpose()
            .map_err(de::Error::custom)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn times_are_written_and_read_as_system_text_json_does() {
        for text in [
            "2026-12-15T10:33:40.4776119+07:00",
            "2026-12-15T10:33:40+07:00",
            "2026-12-15T10:33:40.5-05:30",
            "0001-01-01T00:00:00",
            "2024-02-29T23:59:59.9999999Z",
            "9999-12-31T23:59:59.9999999",
        ] {
            assert_eq!(text.parse::<DateTime>().unwrap().to_string(), text);
        }
        assert_eq!(
            "2026-12-15".parse::<DateTime>().unwrap().to_string(),
            "2026-12-15T00:00:00"
        );
        assert_eq!(
            "2026-12-15T10:33".parse::<DateTime>().unwrap().to_string(),
            "2026-12-15T10:33:00"
        );
        assert_eq!(
            "2026-12-15T10:33:40+0700".parse::<DateTime>().unwrap().to_string(),
            "2026-12-15T10:33:40+07:00"
        );
        assert_eq!(
            "2026-12-15T10:33:40-03".parse::<DateTime>().unwrap().to_string(),
            "2026-12-15T10:33:40-03:00"
        );
        assert_eq!(
            "2026-12-15T10:33:40.123456789Z"
                .parse::<DateTime>()
                .unwrap()
                .to_string(),
            "2026-12-15T10:33:40.1234568Z"
        );
        for bad in [
            "2026-02-30T00:00:00",
            "2026-13-01",
            "2026-12-15T24:00:00",
            "2026-12-15 10:33:40",
            "2026-12-15T10:33:40+15:00",
            "2026-12-15T10:33:40+07:00:00",
            "15/12/2026",
            "",
        ] {
            assert!(bad.parse::<DateTime>().is_err(), "{bad}");
        }
    }

    #[test]
    fn now_is_local_time_with_this_pcs_offset() {
        let now = DateTime::now();
        let DateTimeKind::Local(offset) = now.kind() else {
            panic!("{now:?}");
        };
        assert!(offset.abs() <= 14 * 60);
        let text = now.to_string();
        assert_eq!(text.parse::<DateTime>().unwrap(), now, "{text}");
        assert_eq!(
            local_clock_time(now.ticks).map(|t| t.utc_ticks()),
            Some(now.utc_ticks())
        );
    }

    #[test]
    fn guids_are_read_only_in_their_d_form() {
        let text = "381b4222-f694-41f0-9685-ff5bb260df2e";
        let guid: Guid = text.parse().unwrap();
        assert_eq!(guid.to_string(), text);
        assert_eq!("381B4222-F694-41F0-9685-FF5BB260DF2E".parse::<Guid>().unwrap(), guid);
        assert_eq!(
            Guid::from_fields(
                0x381b4222,
                0xf694,
                0x41f0,
                [0x96, 0x85, 0xff, 0x5b, 0xb2, 0x60, 0xdf, 0x2e]
            ),
            guid
        );
        assert_eq!(guid.to_windows().to_u128(), guid.0);
        for bad in [
            "{381b4222-f694-41f0-9685-ff5bb260df2e}",
            "381b4222f69441f09685ff5bb260df2e",
            " 381b4222-f694-41f0-9685-ff5bb260df2e",
            "381b4222-f694-41f0-9685-ff5bb260df2g",
            "381b4222-f69441f0-9685-ff5bb260df2e-",
        ] {
            assert!(bad.parse::<Guid>().is_err(), "{bad}");
        }
    }

    #[test]
    fn base64_is_strict_as_dotnet_reads_it() {
        for (bytes, text) in [
            (&b""[..], ""),
            (b"f", "Zg=="),
            (b"fo", "Zm8="),
            (b"foo", "Zm9v"),
            (b"\xff\xfe\x00", "//4A"),
        ] {
            assert_eq!(base64_encode(bytes), text);
            assert_eq!(base64_decode(text).unwrap(), bytes);
        }
        for bad in ["Zg", "Zg=", "Zm9v Zm9v", " Zm9v", "Zg==Zm9v", "Z===", "Zm-v", "Zm9v\n"] {
            assert!(base64_decode(bad).is_err(), "{bad:?}");
        }
    }
}
