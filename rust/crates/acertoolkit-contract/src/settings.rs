//! The machine settings: what the service keeps in `C:\ProgramData\AcerToolkit\settings.json` and sends over the pipe,
//! as C#'s `MachineSettings` (Settings/SettingsStore.cs, AppSettings.cs, MachineSettingsRules.cs), with its rules:
//! [`MachineSettings::normalize`], [`MachineSettings::migrate`] and [`MachineSettings::load_fixes`].
//!
//! Reading is as lenient as System.Text.Json's, and gives what C#'s `Normalize` then makes of it: a part written as
//! null gets its default, an enum number no name has is reset or dropped (see [`crate::wire::lenient`]). Two cases C#
//! refuses (the whole file is then "broken") are read here: a null power plan (no plan), and a key written twice (the
//! later wins in both, but serde refuses a member written twice in a struct, which then fails here as in C#).

use serde::{Deserialize, Deserializer, Serialize};

use crate::hardware::{KeyboardDirection, KeyboardEffect, OperatingMode};
use crate::monitoring::{ClockOffsets, GpuClockLimits};
use crate::wire::{self, Defined, EnumMap, Guid, lenient, wire_enum};

wire_enum! {
    /// How the fans are driven.
    #[derive(Default)]
    pub enum FanMode: i32 {
        /// The embedded controller's own curve.
        #[default]
        Auto = 0,
        /// Full speed.
        Max = 1,
        /// A fixed boost over Auto for each fan.
        Custom = 2,
        /// A boost that follows a temperature curve drawn by the user.
        Curve = 3,
    }
}

wire_enum! {
    #[derive(Default)]
    pub enum AutomationTrigger: i32 {
        #[default]
        AcConnected = 0,
        AcDisconnected = 1,
        AppStarted = 2,
        AppClosed = 3,
        Startup = 4,
        Resume = 5,
    }
}

/// A point of a fan curve: at `temperature` °C the fan gets `boost` % over Auto.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct CurvePoint {
    pub temperature: i32,
    pub boost: i32,
}

impl CurvePoint {
    pub const fn new(temperature: i32, boost: i32) -> Self {
        Self { temperature, boost }
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct FanSettings {
    #[serde(deserialize_with = "lenient::undefined_as_default")]
    pub mode: FanMode,
    pub cpu_boost: i32,
    pub gpu_boost: i32,
    #[serde(deserialize_with = "lenient::without_nulls")]
    pub cpu_curve: Vec<CurvePoint>,
    #[serde(deserialize_with = "lenient::without_nulls")]
    pub gpu_curve: Vec<CurvePoint>,
    /// Full speed as the CPU nears its throttling point (whatever the mode but Max).
    pub anti_throttle: bool,
    pub anti_throttle_cpu_temperature: i32,
    pub anti_throttle_gpu_temperature: i32,
}

impl FanSettings {
    /// The fan curve editor's range and number of points.
    pub const MIN_TEMPERATURE: i32 = 30;
    pub const MAX_TEMPERATURE: i32 = 100;
    pub const MIN_POINTS: usize = 2;
    pub const MAX_POINTS: usize = 12;

    pub fn default_curve() -> Vec<CurvePoint> {
        [(40, 0), (50, 0), (60, 10), (70, 30), (80, 60), (90, 100)]
            .into_iter()
            .map(|(t, b)| CurvePoint::new(t, b))
            .collect()
    }

    pub fn normalize(&mut self) {
        self.cpu_boost = self.cpu_boost.clamp(0, 100);
        self.gpu_boost = self.gpu_boost.clamp(0, 100);
        self.cpu_curve = Self::curve(&self.cpu_curve);
        self.gpu_curve = Self::curve(&self.gpu_curve);
        // The Fans page's sliders.
        self.anti_throttle_cpu_temperature = self.anti_throttle_cpu_temperature.clamp(70, 98);
        self.anti_throttle_gpu_temperature = self.anti_throttle_gpu_temperature.clamp(65, 92);
    }

    fn curve(curve: &[CurvePoint]) -> Vec<CurvePoint> {
        let mut points: Vec<CurvePoint> = curve
            .iter()
            .map(|p| {
                CurvePoint::new(
                    p.temperature.clamp(Self::MIN_TEMPERATURE, Self::MAX_TEMPERATURE),
                    p.boost.clamp(0, 100),
                )
            })
            .collect();
        points.sort_by_key(|p| p.temperature); // stable, as LINQ's OrderBy
        points.truncate(Self::MAX_POINTS);
        if points.len() >= Self::MIN_POINTS {
            points
        } else {
            Self::default_curve()
        }
    }
}

impl Default for FanSettings {
    fn default() -> Self {
        Self {
            mode: FanMode::Auto,
            cpu_boost: 30,
            gpu_boost: 30,
            cpu_curve: Self::default_curve(),
            gpu_curve: Self::default_curve(),
            anti_throttle: true,
            anti_throttle_cpu_temperature: 92,
            anti_throttle_gpu_temperature: 85,
        }
    }
}

/// A keyboard lighting setup.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct KeyboardLighting {
    #[serde(deserialize_with = "lenient::undefined_as_default")]
    pub effect: KeyboardEffect,
    pub speed: i32,
    pub brightness: i32,
    #[serde(deserialize_with = "lenient::undefined_as_default")]
    pub direction: KeyboardDirection,
    #[serde(deserialize_with = "lenient::null_as_empty")]
    pub color: String,
    #[serde(deserialize_with = "lenient::strings")]
    pub zone_colors: Vec<String>,
}

impl Default for KeyboardLighting {
    fn default() -> Self {
        Self {
            effect: KeyboardEffect::Static,
            speed: 4,
            brightness: 100,
            direction: KeyboardDirection::Right,
            color: "#FF2D55".into(),
            zone_colors: vec!["#FF2D55".into(); KeyboardSettings::ZONES],
        }
    }
}

impl KeyboardLighting {
    /// White, for a colour that isn't one (as C#'s `RgbColor.White.ToHex()`).
    pub const WHITE: &'static str = "#FFFFFF";

    pub fn normalize(&mut self) {
        self.speed = self.speed.clamp(1, 9);
        self.brightness = self.brightness.clamp(0, 100);
        if !is_color(&self.color) {
            self.color = Self::WHITE.into();
        }
        self.zone_colors = (0..KeyboardSettings::ZONES)
            .map(|i| match self.zone_colors.get(i) {
                Some(zone) if is_color(zone) => zone.clone(),
                _ => self.color.clone(),
            })
            .collect();
    }
}

/// `#RRGGBB`, in any case.
fn is_color(hex: &str) -> bool {
    hex.len() == 7 && hex.starts_with('#') && hex[1..].bytes().all(|b| b.is_ascii_hexdigit())
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct KeyboardSettings {
    /// Lighting is applied from these settings at start and after sleep.
    pub apply_on_startup: bool,
    /// 0 = Off, 1..4 = the presets.
    pub active_preset: i32,
    #[serde(deserialize_with = "presets")]
    pub presets: Vec<KeyboardLighting>,
}

impl KeyboardSettings {
    pub const PRESET_COUNT: usize = 4;
    pub const ZONES: usize = 4;

    /// The presets as shipped.
    pub fn default_presets() -> Vec<KeyboardLighting> {
        let zones = |colors: [&str; 4]| colors.iter().map(|c| (*c).to_owned()).collect();
        vec![
            KeyboardLighting {
                color: "#FF2D55".into(),
                zone_colors: zones(["#FF2D55", "#FF2D55", "#FF2D55", "#FF2D55"]),
                ..Default::default()
            },
            KeyboardLighting {
                color: "#00B4FF".into(),
                zone_colors: zones(["#00B4FF", "#6A5BFF", "#C13BFF", "#FF2DA8"]),
                ..Default::default()
            },
            KeyboardLighting {
                effect: KeyboardEffect::Wave,
                speed: 4,
                ..Default::default()
            },
            KeyboardLighting {
                effect: KeyboardEffect::Breathing,
                speed: 3,
                color: "#00FF88".into(),
                ..Default::default()
            },
        ]
    }

    pub fn normalize(&mut self) {
        let defaults = Self::default_presets();
        self.presets.truncate(Self::PRESET_COUNT);
        for preset in defaults.into_iter().skip(self.presets.len()) {
            self.presets.push(preset);
        }
        for preset in &mut self.presets {
            preset.normalize();
        }
        self.active_preset = self.active_preset.clamp(0, Self::PRESET_COUNT as i32);
    }
}

impl Default for KeyboardSettings {
    fn default() -> Self {
        Self {
            apply_on_startup: true,
            active_preset: 1,
            presets: Self::default_presets(),
        }
    }
}

/// The presets; a null one is the shipped preset in its place (as `Normalize` puts it).
fn presets<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Vec<KeyboardLighting>, D::Error> {
    let defaults = KeyboardSettings::default_presets();
    Ok(Option::<Vec<Option<KeyboardLighting>>>::deserialize(deserializer)?
        .unwrap_or_default()
        .into_iter()
        .enumerate()
        .map(|(i, preset)| preset.unwrap_or_else(|| defaults.get(i).cloned().unwrap_or_default()))
        .collect())
}

/// When `trigger` happens, apply every action that is set.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct AutomationRule {
    pub id: Guid,
    pub enabled: bool,
    #[serde(deserialize_with = "lenient::null_as_empty")]
    pub name: String,
    /// A rule an app runs ("Run now") may carry a number no trigger has: C# keeps it and only logs it.
    pub trigger: Defined<AutomationTrigger>,
    /// For AppStarted and AppClosed: process names, e.g. "game.exe".
    #[serde(deserialize_with = "lenient::strings")]
    pub processes: Vec<String>,
    #[serde(deserialize_with = "lenient::undefined_as_none")]
    pub power_mode: Option<OperatingMode>,
    #[serde(deserialize_with = "lenient::undefined_as_none")]
    pub fan_mode: Option<FanMode>,
    pub keyboard_preset: Option<i32>,
    /// In Hz, or [`AutomationRule::HIGHEST_REFRESH_RATE`] / [`AutomationRule::LOWEST_REFRESH_RATE`].
    pub refresh_rate: Option<i32>,
    pub lcd_overdrive: Option<bool>,
    pub cool_boost: Option<bool>,
    pub charge_limit: Option<bool>,
    pub power_plan: Option<Guid>,
}

impl Default for AutomationRule {
    fn default() -> Self {
        Self {
            id: wire::new_guid(),
            enabled: true,
            name: String::new(),
            trigger: Defined::Is(AutomationTrigger::AcConnected),
            processes: Vec::new(),
            power_mode: None,
            fan_mode: None,
            keyboard_preset: None,
            refresh_rate: None,
            lcd_overdrive: None,
            cool_boost: None,
            charge_limit: None,
            power_plan: None,
        }
    }
}

impl AutomationRule {
    /// Refresh rates that pick the screen's own highest or lowest rate.
    pub const HIGHEST_REFRESH_RATE: i32 = 0;
    pub const LOWEST_REFRESH_RATE: i32 = -1;

    /// Longer than any name the Actions page lets you type, and than any path.
    const MAX_TEXT: usize = 260;

    pub fn normalize(&mut self) {
        self.name = shorten(&self.name);
        self.processes = self
            .processes
            .iter()
            .filter(|p| !p.chars().all(char::is_whitespace))
            .map(|p| shorten(p))
            .take(MachineSettings::MAX_PROCESSES)
            .collect();
        if self
            .keyboard_preset
            .is_some_and(|p| !(0..=KeyboardSettings::PRESET_COUNT as i32).contains(&p))
        {
            self.keyboard_preset = None;
        }
        if self
            .refresh_rate
            .is_some_and(|hz| !(Self::LOWEST_REFRESH_RATE..=1000).contains(&hz))
        {
            self.refresh_rate = None;
        }
    }
}

/// At most [`AutomationRule::MAX_TEXT`] UTF-16 units, as C# counts a string's length (a pair a cut would split is left
/// out whole: C# keeps its first half, which no file can hold as text).
fn shorten(text: &str) -> String {
    let mut units = 0;
    let mut end = text.len();
    for (at, c) in text.char_indices() {
        units += c.len_utf16();
        if units > AutomationRule::MAX_TEXT {
            end = at;
            break;
        }
    }
    text[..end].to_owned()
}

/// Overclocking the NVIDIA GPU: clock offsets for each power mode.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct GpuOverclockSettings {
    pub enabled: bool,
    pub modes: EnumMap<OperatingMode, ClockOffsets>,
    /// The driver's limits, last time it was asked.
    pub limits: Option<GpuClockLimits>,
}

/// What the hardware does, kept by the service: every account shares it, and it is in force before anyone signs in.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct MachineSettings {
    #[serde(deserialize_with = "lenient::undefined_as_none")]
    pub power_mode: Option<OperatingMode>,
    pub sync_windows_power_mode: bool,
    pub power_plan_for_mode: EnumMap<OperatingMode, Guid>,
    #[serde(deserialize_with = "lenient::null_as_default")]
    pub fans: FanSettings,
    #[serde(deserialize_with = "lenient::null_as_default")]
    pub keyboard: KeyboardSettings,
    #[serde(deserialize_with = "lenient::null_as_default")]
    pub gpu_overclock: GpuOverclockSettings,
    pub mode_key_cycles_power_mode: bool,
    #[serde(deserialize_with = "mode_key_cycle")]
    pub mode_key_cycle: Vec<OperatingMode>,
    /// Off by default: PawnIO is a kernel driver the user installs and turns on themselves.
    #[serde(rename = "UsePawnIO")]
    pub use_pawn_io: bool,
    pub use_nvidia_sensors: bool,
    pub automation_enabled: bool,
    #[serde(deserialize_with = "rules")]
    pub automation: Vec<AutomationRule>,
    /// Which one-time fixes to saved settings have run (see [`MachineSettings::migrate`]).
    pub settings_version: i32,
    /// The settings 1.0 kept in a user's own folder were brought over (once, by the first app to connect).
    pub imported: bool,
}

impl Default for MachineSettings {
    fn default() -> Self {
        Self {
            power_mode: None,
            sync_windows_power_mode: true,
            power_plan_for_mode: EnumMap::default(),
            fans: FanSettings::default(),
            keyboard: KeyboardSettings::default(),
            gpu_overclock: GpuOverclockSettings::default(),
            mode_key_cycles_power_mode: true,
            mode_key_cycle: Self::default_mode_key_cycle(),
            use_pawn_io: false,
            use_nvidia_sensors: true,
            automation_enabled: true,
            automation: vec![
                AutomationRule {
                    name: "Plugged in".into(),
                    trigger: AutomationTrigger::AcConnected.into(),
                    enabled: false,
                    power_mode: Some(OperatingMode::Balanced),
                    refresh_rate: Some(AutomationRule::HIGHEST_REFRESH_RATE),
                    ..Default::default()
                },
                AutomationRule {
                    name: "On battery".into(),
                    trigger: AutomationTrigger::AcDisconnected.into(),
                    enabled: false,
                    power_mode: Some(OperatingMode::Quiet),
                    refresh_rate: Some(AutomationRule::LOWEST_REFRESH_RATE),
                    ..Default::default()
                },
            ],
            settings_version: 0,
            imported: false,
        }
    }
}

/// The Mode key's cycle: null is the default cycle; modes with no name are dropped.
fn mode_key_cycle<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Vec<OperatingMode>, D::Error> {
    Ok(
        match Option::<Vec<Defined<OperatingMode>>>::deserialize(deserializer)? {
            Some(modes) => modes.into_iter().filter_map(|m| m.known().ok()).collect(),
            None => MachineSettings::default_mode_key_cycle(),
        },
    )
}

/// The rules: null is none; a null rule, or one whose trigger has no name, is dropped.
fn rules<'de, D: Deserializer<'de>>(deserializer: D) -> Result<Vec<AutomationRule>, D::Error> {
    Ok(lenient::without_nulls::<D, AutomationRule>(deserializer)?
        .into_iter()
        .filter(|r| r.trigger.known().is_ok())
        .collect())
}

impl MachineSettings {
    /// The fixes [`MachineSettings::migrate`] knows: 2, "Plugged in" goes back to the highest refresh rate (issue #1);
    /// 3, the settings moved to the service.
    pub const CURRENT_VERSION: i32 = 3;

    /// The most automatic actions kept, and the most apps one action watches.
    pub const MAX_RULES: usize = 100;
    pub const MAX_PROCESSES: usize = 50;

    pub fn default_mode_key_cycle() -> Vec<OperatingMode> {
        vec![
            OperatingMode::Quiet,
            OperatingMode::Balanced,
            OperatingMode::Performance,
        ]
    }

    /// Puts every value back in the range the app offers: settings come from a file and from any app on the pipe, and
    /// the service runs them as SYSTEM every second. Numbers are clamped as the pages' sliders are; lists are cut.
    pub fn normalize(&mut self) {
        self.fans.normalize();
        self.keyboard.normalize();
        let mut seen = Vec::new();
        self.mode_key_cycle.retain(|m| {
            let first = !seen.contains(m);
            seen.push(*m);
            first
        });
        self.automation.truncate(Self::MAX_RULES);
        for rule in &mut self.automation {
            rule.normalize();
        }
    }

    /// One-time fixes to settings saved by older versions. True when the version was older (the file is then saved).
    pub fn migrate(&mut self) -> bool {
        if self.settings_version >= Self::CURRENT_VERSION {
            return false;
        }
        if self.settings_version < 2 {
            let lowers: Vec<bool> = self
                .automation
                .iter()
                .filter(|r| r.trigger == Defined::Is(AutomationTrigger::AcDisconnected) && r.refresh_rate.is_some())
                .map(|r| r.enabled)
                .collect();
            let any_enabled = lowers.iter().any(|enabled| *enabled);
            for rule in self.automation.iter_mut().filter(|r| {
                r.trigger == Defined::Is(AutomationTrigger::AcConnected)
                    && r.name == "Plugged in"
                    && r.refresh_rate.is_none()
            }) {
                // An enabled "Plugged in" rule changes only if an enabled rule lowers the rate; a disabled one takes
                // the new default.
                if any_enabled || !rule.enabled && !lowers.is_empty() {
                    rule.refresh_rate = Some(AutomationRule::HIGHEST_REFRESH_RATE);
                }
            }
        }
        self.settings_version = Self::CURRENT_VERSION;
        true
    }

    /// For a file read from disk: [`MachineSettings::migrate`], then [`MachineSettings::normalize`]. True when migrate
    /// changed it.
    pub fn load_fixes(&mut self) -> bool {
        let migrated = self.migrate();
        self.normalize();
        migrated
    }

    /// Reads a settings file's text. `Ok(None)` for `null`, which C# reads as no settings.
    ///
    /// A member written twice counts once, with its last value, at every level, as System.Text.Json reads it (a map keeps
    /// the key where it first came): the text is read into a [`serde_json::Value`] first, whose maps do the same.
    pub fn from_file_json(text: &str) -> serde_json::Result<Option<MachineSettings>> {
        // System.Text.Json skips a byte order mark.
        let value: serde_json::Value = serde_json::from_str(text.strip_prefix('\u{FEFF}').unwrap_or(text))?;
        serde_json::from_value(value)
    }

    /// The file's text, as the C# service writes it (indented, `\r\n`, its escaping).
    pub fn to_file_json(&self) -> Vec<u8> {
        wire::to_vec(self, true).expect("settings serialize")
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn texts_are_cut_at_260_utf16_units() {
        assert_eq!(shorten(&"a".repeat(300)).len(), 260);
        // 259 units, then a pair that would make 261: left out whole.
        let text = format!("{}😀", "a".repeat(259));
        assert_eq!(shorten(&text), "a".repeat(259));
        assert_eq!(shorten("short"), "short");
    }

    #[test]
    fn new_rules_get_new_ids() {
        assert_ne!(AutomationRule::default().id, AutomationRule::default().id);
    }
}
