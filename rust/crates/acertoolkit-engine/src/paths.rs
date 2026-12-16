//! Where the settings and logs live (C#'s `SettingsPaths`).

use std::path::PathBuf;

use windows::Win32::System::Com::CoTaskMemFree;
use windows::Win32::UI::Shell::{
    FOLDERID_LocalAppData, FOLDERID_ProgramData, FOLDERID_ProgramFiles, FOLDERID_System, KF_FLAG_DEFAULT,
    SHGetKnownFolderPath,
};
use windows::core::GUID;

fn known_folder(id: &GUID, fallback: &str) -> PathBuf {
    // SAFETY: the returned string is freed with CoTaskMemFree, as the function asks, after it is copied.
    unsafe {
        match SHGetKnownFolderPath(id, KF_FLAG_DEFAULT, None) {
            Ok(path) => {
                let text = path.to_string().unwrap_or_default();
                CoTaskMemFree(Some(path.0 as *const _));
                if text.is_empty() {
                    PathBuf::from(fallback)
                } else {
                    PathBuf::from(text)
                }
            }
            Err(_) => PathBuf::from(fallback),
        }
    }
}

/// `%LocalAppData%\AcerToolkit`: each account's own (SYSTEM's, for the service).
pub fn user_directory() -> PathBuf {
    known_folder(
        &FOLDERID_LocalAppData,
        r"C:\Windows\System32\config\systemprofile\AppData\Local",
    )
    .join("AcerToolkit")
}

/// `%ProgramData%\AcerToolkit`: the service's settings and log.
pub fn machine_directory() -> PathBuf {
    known_folder(&FOLDERID_ProgramData, r"C:\ProgramData").join("AcerToolkit")
}

/// `C:\Program Files` (C#'s `SpecialFolder.ProgramFiles` in a 64-bit process).
pub fn program_files() -> PathBuf {
    known_folder(&FOLDERID_ProgramFiles, r"C:\Program Files")
}

/// `C:\Windows\System32` (C#'s `Environment.SystemDirectory`).
pub fn system_directory() -> PathBuf {
    known_folder(&FOLDERID_System, r"C:\Windows\System32")
}

/// The service's settings file.
pub fn machine_file() -> PathBuf {
    machine_directory().join("settings.json")
}

#[cfg(test)]
mod tests {
    #[test]
    fn the_folders_are_windows_own() {
        assert!(super::machine_directory().ends_with(r"ProgramData\AcerToolkit"));
        assert!(super::user_directory().ends_with(r"AppData\Local\AcerToolkit"));
    }
}
