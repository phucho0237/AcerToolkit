//! The custom boot logo (OpenSense's "Change logo"): the image rules, the `\EFI\OEM` folder on the EFI system
//! partition, and the internal screen the logo must fit (C#'s `Hardware.Boot`).

pub mod image;
pub mod screen;
pub mod store;
