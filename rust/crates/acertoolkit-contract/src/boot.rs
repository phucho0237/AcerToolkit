//! The custom boot logo as it crosses the pipe (AcerToolkit.Lib's `Hardware.Boot`).

use serde::{Deserialize, Serialize};

use crate::wire::{base64_bytes_opt, wire_enum};

/// The largest picture Acer's software takes, in bytes (C#'s `BootLogoRules.MaxBytes`).
pub const MAX_BYTES: u64 = 35_000_000;

wire_enum! {
    pub enum BootLogoFormat: i32 {
        Gif = 0,
        Jpeg = 1,
    }
}

wire_enum! {
    pub enum BootLogoResult: i32 {
        Done = 0,
        /// This laptop has no custom boot logo, or the EFI system partition wasn't found.
        Unsupported = 1,
        NotGifOrJpeg = 2,
        FileTooLarge = 3,
        TooManyPixels = 4,
        ColorDepth = 5,
        /// A JPEG the firmware can't decode.
        NotBaseline = 6,
        /// The internal screen's resolution couldn't be read (e.g. the lid is closed).
        ScreenUnknown = 7,
        /// Not enough free space on the EFI system partition.
        NoSpace = 8,
        WriteFailed = 9,
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct PixelSize {
    pub width: i32,
    pub height: i32,
}

/// The boot logo now in use, and the screen it must fit.
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct BootLogoState {
    /// A picture replaces Acer's logo.
    pub custom: bool,
    pub format: Option<BootLogoFormat>,
    /// The custom picture, unless it is larger than [`MAX_BYTES`].
    #[serde(with = "base64_bytes_opt")]
    pub image: Option<Vec<u8>>,
    /// The internal screen's native resolution, when known.
    pub screen: Option<PixelSize>,
}

impl BootLogoState {
    /// No custom boot logo on this laptop (C#'s `BootLogoState.None`).
    pub const NONE: BootLogoState = BootLogoState {
        custom: false,
        format: None,
        image: None,
        screen: None,
    };
}
