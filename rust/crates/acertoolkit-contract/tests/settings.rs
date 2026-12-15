//! The settings file, against what the C# service writes and makes of what it reads (`tests/fixtures/settings`,
//! written by the C# tests' `WireFixtureTests`): the same bytes written, and the same settings after
//! `MachineSettings.LoadFixes` (older versions, out-of-range values, nulls, numbers no name has, long texts).

mod common;

use acertoolkit_contract::settings::MachineSettings;
use common::fixture_path;
use serde_json::Value;

fn read(name: &str) -> String {
    std::fs::read_to_string(fixture_path(&["settings", name])).unwrap()
}

#[test]
fn settings_are_written_byte_for_byte_as_csharp_writes_them() {
    for name in ["written-defaults.json", "written-full.json"] {
        let text = read(name);
        let settings = MachineSettings::from_file_json(&text).unwrap().unwrap();
        let written = String::from_utf8(settings.to_file_json()).unwrap();
        assert_eq!(written, text, "{name}");
    }
}

/// `"(new)"` for each GUID in `text` that `input` doesn't have: a rule's id made by the defaults (the fixtures have it
/// so, as the C# recorder writes it).
fn mask_new_ids(text: &str, input: &str) -> String {
    const SHAPE: &[u8; 36] = b"xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx";
    let bytes = text.as_bytes();
    let mut out = String::new();
    let mut at = 0;
    while at < bytes.len() {
        let guid = bytes.get(at + 1..at + 37).filter(|candidate| {
            bytes[at] == b'"'
                && bytes.get(at + 37) == Some(&b'"')
                && candidate.iter().zip(SHAPE).all(|(c, s)| {
                    if *s == b'-' {
                        *c == b'-'
                    } else {
                        matches!(c, b'0'..=b'9' | b'a'..=b'f')
                    }
                })
        });
        match guid {
            Some(guid) if !input.contains(std::str::from_utf8(guid).unwrap()) => {
                out.push_str("\"(new)\"");
                at += 38;
            }
            _ => {
                let c = text[at..].chars().next().unwrap();
                out.push(c);
                at += c.len_utf8();
            }
        }
    }
    out
}

#[test]
fn files_are_loaded_as_csharp_loads_them() {
    let cases: Vec<Value> = serde_json::from_str(&read("cases.json")).unwrap();
    assert!(cases.len() >= 7);
    let mut failures = Vec::new();
    for case in &cases {
        let input_name = case["Input"].as_str().unwrap();
        let input = read(input_name);
        let mut settings = MachineSettings::from_file_json(&input).unwrap().unwrap();
        let migrated = settings.load_fixes();
        if Some(migrated) != case["Migrated"].as_bool() {
            failures.push(format!("{input_name}: migrated {migrated}"));
        }
        let written = mask_new_ids(&String::from_utf8(settings.to_file_json()).unwrap(), &input);
        let expected = read(case["Loaded"].as_str().unwrap());
        if written != expected {
            let line = written
                .lines()
                .zip(expected.lines())
                .position(|(a, b)| a != b)
                .unwrap_or(0);
            failures.push(format!(
                "{input_name}: line {}: {:?}, expected {:?}",
                line + 1,
                written.lines().nth(line),
                expected.lines().nth(line)
            ));
        }
    }
    assert!(failures.is_empty(), "{}", failures.join("\n"));
}

#[test]
fn what_csharp_refuses_to_read_is_refused() {
    for text in [
        r#"{"Fans": {"CpuBoost": null}}"#,
        r#"{"Fans": {"CpuBoost": 45.5}}"#,
        r#"{"PowerMode": "Warp"}"#,
        r#"{"ModeKeyCycle": [null]}"#,
        r#"{"Automation": [{"Trigger": null}]}"#,
        r#"{"Automation": [{"Id": "not a guid"}]}"#,
        r#"{"UsePawnIO": 1}"#,
        "{",
    ] {
        assert!(MachineSettings::from_file_json(text).is_err(), "{text}");
    }
    assert_eq!(MachineSettings::from_file_json("null").unwrap(), None);
}

/// Where the Rust service deliberately differs from the C# one (README, "Deliberate differences").
#[test]
fn the_deliberate_differences_hold() {
    // C#: a NullReferenceException in Migrate, and the service doesn't start. Rust: no rules, as C# gives a version 3
    // file (the read-nulls fixture).
    let mut settings = MachineSettings::from_file_json(r#"{"SettingsVersion": 1, "Automation": null}"#)
        .unwrap()
        .unwrap();
    assert!(settings.load_fixes());
    assert!(settings.automation.is_empty());

    // C#: the file can't be read. Rust: the null is dropped.
    let settings = MachineSettings::from_file_json(r#"{"PowerPlanForMode": {"Quiet": null}}"#)
        .unwrap()
        .unwrap();
    assert!(settings.power_plan_for_mode.is_empty());

    // C#: the last one counts. Rust: refused.
    assert!(MachineSettings::from_file_json(r#"{"UsePawnIO": true, "UsePawnIO": false}"#).is_err());
}
