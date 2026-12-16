//! What Windows says about the laptop (C#'s `Platform.MachineInfo`).

use serde::ser::SerializeStruct;
use serde::{Deserialize, Serialize, Serializer};

/// What Windows says about the laptop. Read once at start. Written with the properties C# computes from it
/// (`IsAcer`, `SupportedModel`, `IsSupportedModel`, `IsUntestedModel`); reading ignores them.
#[derive(Clone, Debug, Default, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct MachineInfo {
    pub manufacturer: String,
    pub model: String,
    pub bios_version: String,
    pub cpu: String,
    pub gpu: String,
    pub os_version: String,
    pub serial_number: String,
}

impl MachineInfo {
    /// The model Acer Toolkit was built and tested on.
    pub const TESTED_MODEL: &'static str = "AN515-57";

    /// The models Acer Toolkit is made for.
    pub const SUPPORTED_MODELS: &'static [&'static str] = &[Self::TESTED_MODEL, "AN515-55"];

    pub fn is_acer(&self) -> bool {
        self.manufacturer.to_lowercase().contains("acer")
    }

    /// The supported model this is: its code in the model name, in any case, not inside a longer word.
    pub fn supported_model(&self) -> Option<&'static str> {
        Self::SUPPORTED_MODELS
            .iter()
            .copied()
            .find(|code| contains_code(&self.model, code))
    }

    pub fn is_supported_model(&self) -> bool {
        self.supported_model().is_some()
    }

    /// Supported, but not yet confirmed on a real one of these laptops.
    pub fn is_untested_model(&self) -> bool {
        self.supported_model().is_some_and(|code| code != Self::TESTED_MODEL)
    }
}

/// C#'s `(?<![A-Za-z0-9])code(?![A-Za-z0-9])`, ignoring case.
fn contains_code(text: &str, code: &str) -> bool {
    let text = text.as_bytes();
    let code = code.as_bytes();
    (0..text.len().saturating_sub(code.len() - 1)).any(|at| {
        text[at..at + code.len()].eq_ignore_ascii_case(code)
            && (at == 0 || !text[at - 1].is_ascii_alphanumeric())
            && text.get(at + code.len()).is_none_or(|b| !b.is_ascii_alphanumeric())
    })
}

impl Serialize for MachineInfo {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut s = serializer.serialize_struct("MachineInfo", 11)?;
        s.serialize_field("Manufacturer", &self.manufacturer)?;
        s.serialize_field("Model", &self.model)?;
        s.serialize_field("BiosVersion", &self.bios_version)?;
        s.serialize_field("Cpu", &self.cpu)?;
        s.serialize_field("Gpu", &self.gpu)?;
        s.serialize_field("OsVersion", &self.os_version)?;
        s.serialize_field("SerialNumber", &self.serial_number)?;
        s.serialize_field("IsAcer", &self.is_acer())?;
        s.serialize_field("SupportedModel", &self.supported_model())?;
        s.serialize_field("IsSupportedModel", &self.is_supported_model())?;
        s.serialize_field("IsUntestedModel", &self.is_untested_model())?;
        s.end()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn model(model: &str) -> MachineInfo {
        MachineInfo {
            model: model.into(),
            ..Default::default()
        }
    }

    #[test]
    fn the_model_code_is_found_as_a_word_in_any_case() {
        assert_eq!(model("Nitro AN515-57").supported_model(), Some("AN515-57"));
        assert_eq!(model("an515-55").supported_model(), Some("AN515-55"));
        assert!(model("Nitro AN515-55").is_untested_model());
        assert_eq!(model("AN515-570").supported_model(), None);
        assert_eq!(model("XAN515-57").supported_model(), None);
        assert_eq!(model("").supported_model(), None);
    }
}
