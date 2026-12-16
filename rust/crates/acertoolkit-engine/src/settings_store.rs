//! The service's settings file and its folder, as C#'s `SettingsStore<MachineSettings>` and
//! `SettingsPaths.SecureMachineDirectory` (Settings/SettingsStore.cs).
//!
//! The file is written to `settings.json.tmp` first, then moved over the old one. A file that can't be read is copied to
//! `settings.json.broken` and the defaults are used, without overwriting it until something changes.

use std::ffi::OsStr;
use std::fs;
use std::io;
use std::os::windows::ffi::OsStrExt;
use std::os::windows::fs::MetadataExt;
use std::path::{Path, PathBuf};
use std::thread;
use std::time::Duration;

use acertoolkit_contract::settings::MachineSettings;
use acertoolkit_contract::wire;
use windows::Win32::Foundation::{HLOCAL, LocalFree};
use windows::Win32::Security::Authorization::{
    ConvertStringSecurityDescriptorToSecurityDescriptorW, GetNamedSecurityInfoW, SDDL_REVISION_1, SE_FILE_OBJECT,
    SetNamedSecurityInfoW,
};
use windows::Win32::Security::{
    ACL, DACL_SECURITY_INFORMATION, GetSecurityDescriptorDacl, GetSecurityDescriptorOwner, IsWellKnownSid,
    OWNER_SECURITY_INFORMATION, PROTECTED_DACL_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR, PSID, SECURITY_ATTRIBUTES,
    WinBuiltinAdministratorsSid, WinLocalSystemSid,
};
use windows::Win32::Storage::FileSystem::CreateDirectoryW;
use windows::core::{BOOL, PCWSTR};

/// The machine settings and where they are kept.
pub struct SettingsStore {
    path: PathBuf,
    settings: MachineSettings,
    first_run: bool,
}

impl SettingsStore {
    /// Reads the service's file: a file from an older version gets `LoadFixes` (and is written again when that migrated
    /// it); with no file, or one that can't be read, the defaults are marked as the current version.
    pub fn open(path: &Path) -> Self {
        let first_run = !path.exists();
        let (settings, loaded) = load(path);
        let mut store = SettingsStore {
            path: path.to_owned(),
            settings,
            first_run,
        };
        if !loaded {
            store.settings.settings_version = MachineSettings::CURRENT_VERSION;
        } else if store.settings.load_fixes() {
            store.save();
        }
        store
    }

    pub fn path(&self) -> &Path {
        &self.path
    }

    /// No settings file existed at start: nothing has been chosen yet.
    pub fn is_first_run(&self) -> bool {
        self.first_run
    }

    pub fn settings(&self) -> &MachineSettings {
        &self.settings
    }

    pub fn settings_mut(&mut self) -> &mut MachineSettings {
        &mut self.settings
    }

    /// Puts `settings` in place of the current ones, without saving.
    pub fn replace(&mut self, settings: MachineSettings) {
        self.settings = settings;
    }

    /// Writes the file; a failure is logged.
    pub fn save(&self) {
        if let Err(error) = self.try_save() {
            crate::log::failure("Settings could not be saved", &error);
        }
    }

    fn try_save(&self) -> io::Result<()> {
        if let Some(directory) = self.path.parent() {
            fs::create_dir_all(directory)?;
        }
        let mut temp = self.path.clone().into_os_string();
        temp.push(".tmp");
        fs::write(&temp, self.settings.to_file_json())?;
        fs::rename(&temp, &self.path)
    }
}

/// The file's settings, and whether they came from it. Not from it when there is none, when it says `null` (as C#
/// reads it), or when it can't be read: then it is kept as `.broken` and must not be overwritten.
fn load(path: &Path) -> (MachineSettings, bool) {
    if !path.exists() {
        return (MachineSettings::default(), false);
    }
    let problem = match read_with_retry(path) {
        Ok(text) => match MachineSettings::from_file_json(&text) {
            Ok(Some(settings)) => return (settings, true),
            Ok(None) => return (MachineSettings::default(), false),
            Err(error) => format!("JsonException: {error}"),
        },
        Err(error) => {
            use crate::log::Error;
            format!("{}: {error}", error.type_name())
        }
    };
    log::info!("Settings could not be read; starting from defaults: {problem}");
    let mut broken = path.as_os_str().to_owned();
    broken.push(".broken");
    let _ = fs::copy(path, broken);
    (MachineSettings::default(), false)
}

/// Another program (antivirus, backup) may hold the file for a moment at sign-in: tries 5 times, 200 ms apart, unless
/// access is denied or the file is gone. Bytes that aren't UTF-8 become U+FFFD, as .NET reads them.
pub fn read_with_retry(path: &Path) -> io::Result<String> {
    let mut attempt = 1;
    loop {
        match fs::read(path) {
            Ok(bytes) => return Ok(String::from_utf8_lossy(&bytes).into_owned()),
            Err(error) if attempt < 5 && error.kind() != io::ErrorKind::PermissionDenied && path.exists() => {
                attempt += 1;
                thread::sleep(Duration::from_millis(200));
            }
            Err(error) => return Err(error),
        }
    }
}

// --- the folder check ---------------------------------------------------------------------------------------------

/// The folder's permissions, as C#'s `MachineDirectorySecurity`: owned by Administrators; not inheriting; SYSTEM and
/// Administrators full control, Users read and run (`ReadAndExecute` with `Synchronize`, as .NET adds it to an allow
/// rule), each for the folder, its subfolders and files.
pub const FOLDER_SDDL: &str = "O:BAD:P(A;OICI;0x1f01ff;;;SY)(A;OICI;0x1f01ff;;;BA)(A;OICI;0x1200a9;;;BU)";

fn wide(path: &OsStr) -> Vec<u16> {
    path.encode_wide().chain([0]).collect()
}

fn is_link(metadata: &fs::Metadata) -> bool {
    const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x400;
    metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

/// A security descriptor made from SDDL, freed on drop.
struct Descriptor(PSECURITY_DESCRIPTOR);

impl Descriptor {
    fn from_sddl(sddl: &str) -> io::Result<Self> {
        let text = wide(OsStr::new(sddl));
        let mut descriptor = PSECURITY_DESCRIPTOR::default();
        // SAFETY: `text` is NUL-terminated and outlives the call; the descriptor is freed by Drop.
        unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                PCWSTR(text.as_ptr()),
                SDDL_REVISION_1,
                &mut descriptor,
                None,
            )?;
        }
        Ok(Descriptor(descriptor))
    }
}

impl Drop for Descriptor {
    fn drop(&mut self) {
        // SAFETY: allocated by LocalAlloc in the Windows call that made it; freed once.
        unsafe {
            let _ = LocalFree(Some(HLOCAL(self.0.0)));
        }
    }
}

/// Not a link, and owned by SYSTEM or Administrators (C#'s `Trusted`).
pub fn is_trusted(path: &Path) -> io::Result<bool> {
    if is_link(&fs::symlink_metadata(path)?) {
        return Ok(false);
    }
    let name = wide(path.as_os_str());
    let mut owner = PSID::default();
    let mut descriptor = PSECURITY_DESCRIPTOR::default();
    // SAFETY: `name` is NUL-terminated; the owner points into the descriptor, which is freed after it is read.
    unsafe {
        let error = GetNamedSecurityInfoW(
            PCWSTR(name.as_ptr()),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION,
            Some(&mut owner),
            None,
            None,
            None,
            &mut descriptor,
        );
        if error.is_err() {
            return Err(io::Error::from_raw_os_error(error.0 as i32));
        }
        let descriptor = Descriptor(descriptor);
        let trusted = !owner.is_invalid()
            && (IsWellKnownSid(owner, WinLocalSystemSid).as_bool()
                || IsWellKnownSid(owner, WinBuiltinAdministratorsSid).as_bool());
        drop(descriptor);
        Ok(trusted)
    }
}

/// Creates the service's folder, or puts its permissions back, as C#'s `SecureMachineDirectory` (and OpenSense) do:
/// only SYSTEM and Administrators may change what is in it; everyone may read it (the app shows the service's log).
///
/// Anyone may create folders in ProgramData, so before the service writes there as SYSTEM, a folder it didn't make is
/// moved aside: a file, a link (junction or symbolic link) to somewhere else, or a folder owned by someone other than
/// SYSTEM or Administrators. Inside it, a link or a file someone else owns is deleted.
///
/// An error means the folder still can't be trusted, and must not be used.
pub fn secure_directory(path: &Path) -> io::Result<()> {
    if let Ok(metadata) = fs::symlink_metadata(path)
        && (!metadata.is_dir() || !is_trusted(path)?)
    {
        let mut aside = path.as_os_str().to_owned();
        aside.push(format!(".untrusted-{}", wire::new_guid().to_string().replace('-', "")));
        // A link is moved, not what it points to.
        fs::rename(path, &aside)?;
        log::info!(
            "Settings folder: {} wasn't made by Acer Toolkit; moved to {}",
            path.display(),
            Path::new(&aside).display()
        );
    }

    let descriptor = Descriptor::from_sddl(FOLDER_SDDL)?;
    let name = wide(path.as_os_str());
    if !path.exists() {
        let attributes = SECURITY_ATTRIBUTES {
            nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: descriptor.0.0,
            bInheritHandle: false.into(),
        };
        // SAFETY: `name` and the descriptor outlive the call. With its permissions from the start.
        unsafe { CreateDirectoryW(PCWSTR(name.as_ptr()), Some(&attributes))? };
    }
    // SAFETY: the owner and DACL point into `descriptor`, which outlives the calls.
    unsafe {
        let mut owner = PSID::default();
        let mut defaulted = BOOL::default();
        GetSecurityDescriptorOwner(descriptor.0, &mut owner, &mut defaulted)?;
        let mut present = BOOL::default();
        let mut dacl: *mut ACL = std::ptr::null_mut();
        GetSecurityDescriptorDacl(descriptor.0, &mut present, &mut dacl, &mut defaulted)?;
        let error = SetNamedSecurityInfoW(
            PCWSTR(name.as_ptr()),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION,
            Some(owner),
            None,
            Some(dacl),
            None,
        );
        if error.is_err() {
            return Err(io::Error::from_raw_os_error(error.0 as i32));
        }
    }
    if !is_trusted(path)? {
        return Err(io::Error::other(format!(
            "{} isn't owned by SYSTEM or Administrators",
            path.display()
        )));
    }

    for entry in fs::read_dir(path)? {
        let entry = entry?;
        let metadata = fs::symlink_metadata(entry.path())?;
        let link = is_link(&metadata);
        if link || !metadata.is_dir() && !is_trusted(&entry.path())? {
            log::info!(
                "Settings folder: removing {}, which Acer Toolkit didn't make",
                entry.file_name().to_string_lossy()
            );
            if metadata.is_dir() {
                fs::remove_dir(entry.path())?; // the link only
            } else {
                fs::remove_file(entry.path())?;
            }
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::log::testing;

    fn temp(name: &str) -> PathBuf {
        let path = std::env::temp_dir().join(format!("acertoolkit-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&path);
        let _ = fs::remove_file(&path);
        path
    }

    #[test]
    fn a_new_store_takes_the_defaults_as_the_current_version() {
        testing::use_memory();
        let folder = temp("store-new");
        let store = SettingsStore::open(&folder.join("settings.json"));
        assert!(store.is_first_run());
        assert_eq!(store.settings().settings_version, MachineSettings::CURRENT_VERSION);
        assert!(!folder.exists(), "nothing is written until something changes");
    }

    #[test]
    fn settings_are_saved_and_read_back() {
        testing::use_memory();
        let folder = temp("store-save");
        let path = folder.join("settings.json");
        let mut store = SettingsStore::open(&path);
        store.settings_mut().fans.cpu_boost = 40;
        store.save();
        assert!(!path.with_extension("json.tmp").exists());
        let again = SettingsStore::open(&path);
        assert!(!again.is_first_run());
        assert_eq!(again.settings().fans.cpu_boost, 40);
        assert_eq!(fs::read(&path).unwrap(), store.settings().to_file_json());
        fs::remove_dir_all(&folder).unwrap();
    }

    #[test]
    fn an_old_file_is_migrated_and_written_again() {
        testing::use_memory();
        let folder = temp("store-old");
        fs::create_dir_all(&folder).unwrap();
        let path = folder.join("settings.json");
        fs::write(&path, r#"{"SettingsVersion": 1, "Automation": null}"#).unwrap();
        let store = SettingsStore::open(&path);
        assert!(store.settings().automation.is_empty());
        let written = MachineSettings::from_file_json(&fs::read_to_string(&path).unwrap())
            .unwrap()
            .unwrap();
        assert_eq!(written.settings_version, MachineSettings::CURRENT_VERSION);
        fs::remove_dir_all(&folder).unwrap();
    }

    #[test]
    fn a_damaged_file_is_kept_as_broken_and_not_overwritten() {
        testing::use_memory();
        let folder = temp("store-broken");
        fs::create_dir_all(&folder).unwrap();
        let path = folder.join("settings.json");
        fs::write(&path, "{ not json").unwrap();
        let store = SettingsStore::open(&path);
        assert!(!store.is_first_run());
        assert_eq!(store.settings().settings_version, MachineSettings::CURRENT_VERSION);
        assert_eq!(
            fs::read_to_string(folder.join("settings.json.broken")).unwrap(),
            "{ not json"
        );
        assert_eq!(fs::read_to_string(&path).unwrap(), "{ not json");
        assert_eq!(
            testing::lines_here("Settings could not be read; starting from defaults: JsonException").len(),
            1
        );
        fs::remove_dir_all(&folder).unwrap();
    }

    #[test]
    fn null_is_no_settings_and_not_broken() {
        testing::use_memory();
        let folder = temp("store-null");
        fs::create_dir_all(&folder).unwrap();
        let path = folder.join("settings.json");
        fs::write(&path, "null").unwrap();
        let store = SettingsStore::open(&path);
        assert_eq!(
            store.settings(),
            &MachineSettings {
                settings_version: MachineSettings::CURRENT_VERSION,
                ..store.settings().clone()
            }
        );
        assert!(!folder.join("settings.json.broken").exists());
        fs::remove_dir_all(&folder).unwrap();
    }

    #[test]
    fn the_folder_sddl_is_valid() {
        Descriptor::from_sddl(FOLDER_SDDL).unwrap();
    }

    #[test]
    fn folders_windows_owns_are_trusted_and_ones_users_make_are_not() {
        // ProgramData is SYSTEM's.
        assert!(is_trusted(crate::paths::machine_directory().parent().unwrap()).unwrap());
        let mine = temp("trust");
        fs::create_dir_all(&mine).unwrap();
        // A test runs as a user, who owns what they make (unless elevated, when Administrators own it).
        let elevated = is_trusted(&mine).unwrap();
        if !elevated {
            assert!(!is_trusted(&mine).unwrap());
        }
        fs::remove_dir_all(&mine).unwrap();
    }

    #[test]
    fn a_folder_someone_else_made_is_moved_aside() {
        testing::use_memory();
        let folder = temp("secure");
        fs::create_dir_all(&folder).unwrap();
        fs::write(folder.join("planted.txt"), "x").unwrap();
        if is_trusted(&folder).unwrap() {
            return; // elevated: this test needs a folder Administrators don't own
        }
        // Unelevated, the new folder can't be given to Administrators: the check fails, after moving the old one aside.
        assert!(secure_directory(&folder).is_err());
        let parent = folder.parent().unwrap();
        let prefix = format!("{}.untrusted-", folder.file_name().unwrap().to_string_lossy());
        let aside: Vec<PathBuf> = fs::read_dir(parent)
            .unwrap()
            .filter_map(|e| e.ok())
            .map(|e| e.path())
            .filter(|p| p.file_name().unwrap().to_string_lossy().starts_with(&prefix))
            .collect();
        assert_eq!(aside.len(), 1);
        assert!(aside[0].join("planted.txt").exists());
        assert_eq!(testing::lines_here("wasn't made by Acer Toolkit; moved to").len(), 1);
        fs::remove_dir_all(&aside[0]).unwrap();
        let _ = fs::remove_dir_all(&folder);
    }
}
