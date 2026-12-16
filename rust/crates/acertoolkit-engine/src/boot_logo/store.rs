//! The pictures the firmware shows at power-on, kept in `\EFI\OEM` on the EFI system partition (C#'s `IBootLogoStore`
//! and `BootLogoFolder`). A new picture is written and flushed next to the old one before the old one is removed, so
//! running out of space or a failed write leaves the previous logo in place.

use std::fs::{self, OpenOptions};
use std::io::{self, Write};
use std::os::windows::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};

use acertoolkit_contract::boot::{BootLogoFormat, BootLogoResult, MAX_BYTES};
use windows::Win32::Storage::FileSystem::{FILE_FLAG_WRITE_THROUGH, GetDiskFreeSpaceExW};
use windows::core::HSTRING;

use super::image::{BootLogoImage, file_name_for};
use crate::com::{self, Value};
use crate::log;

/// The boot logo's store; a folder in tests.
pub trait BootLogoStore: Send {
    /// The custom picture (`None` data when it is larger than [`MAX_BYTES`]), or `None` while Acer's logo shows.
    fn read(&self) -> io::Result<Option<(BootLogoFormat, Option<Vec<u8>>)>>;

    fn write(&self, image: &BootLogoImage, data: &[u8]) -> BootLogoResult;

    /// Removes the custom picture, so Acer's logo shows again. False if a file couldn't be deleted.
    fn restore(&self) -> bool;
}

const TEMP_NAME: &str = "AcerLogo.new";

/// Room left for the file system's own bookkeeping.
const SPACE_MARGIN: u64 = 1024 * 1024;

const FORMATS: [BootLogoFormat; 2] = [BootLogoFormat::Gif, BootLogoFormat::Jpeg];

/// The `\EFI\OEM` folder under a root.
pub struct BootLogoFolder {
    folder: PathBuf,
    free_space: Box<dyn Fn() -> Option<u64> + Send>,
}

impl BootLogoFolder {
    pub fn new(root: &Path, free_space: impl Fn() -> Option<u64> + Send + 'static) -> Self {
        BootLogoFolder {
            folder: root.join("EFI").join("OEM"),
            free_space: Box::new(free_space),
        }
    }

    pub fn folder(&self) -> &Path {
        &self.folder
    }

    /// The EFI system partition Windows boots from (it has no drive letter), or `None` when there is none.
    pub fn open_system_partition() -> Option<BootLogoFolder> {
        let volume = find_system_partition()?;
        let root = PathBuf::from(&volume);
        Some(BootLogoFolder::new(&root, move || free_space(&volume)))
    }

    fn try_write(&self, image: &BootLogoImage, data: &[u8], temp: &Path) -> io::Result<BootLogoResult> {
        fs::create_dir_all(&self.folder)?;
        delete_if_present(temp)?;
        if (self.free_space)().is_some_and(|free| free < data.len() as u64 + SPACE_MARGIN) {
            return Ok(BootLogoResult::NoSpace);
        }
        {
            let mut file = OpenOptions::new()
                .write(true)
                .create_new(true)
                .share_mode(0)
                .custom_flags(FILE_FLAG_WRITE_THROUGH.0)
                .open(temp)?;
            file.write_all(data)?;
            file.sync_all()?;
        }
        // Put the new picture in place first (replacing one of the same format), so a failure here keeps the old one.
        fs::rename(temp, self.folder.join(image.file_name()))?;
        // The firmware takes whichever picture it finds; there must be only one.
        for format in FORMATS {
            let name = file_name_for(format);
            if !name.eq_ignore_ascii_case(image.file_name()) {
                delete_if_present(&self.folder.join(name))?;
            }
        }
        Ok(BootLogoResult::Done)
    }
}

impl BootLogoStore for BootLogoFolder {
    fn read(&self) -> io::Result<Option<(BootLogoFormat, Option<Vec<u8>>)>> {
        for format in FORMATS {
            let path = self.folder.join(file_name_for(format));
            let Ok(metadata) = fs::metadata(&path) else {
                continue;
            };
            if !metadata.is_file() {
                continue;
            }
            let data = if metadata.len() <= MAX_BYTES {
                Some(fs::read(&path)?)
            } else {
                None
            };
            return Ok(Some((format, data)));
        }
        Ok(None)
    }

    fn write(&self, image: &BootLogoImage, data: &[u8]) -> BootLogoResult {
        let temp = self.folder.join(TEMP_NAME);
        self.try_write(image, data, &temp).unwrap_or_else(|_| {
            let _ = delete_if_present(&temp);
            BootLogoResult::WriteFailed
        })
    }

    fn restore(&self) -> bool {
        FORMATS
            .iter()
            .try_for_each(|format| delete_if_present(&self.folder.join(file_name_for(*format))))
            .is_ok()
    }
}

/// C#'s `File.Exists` then `File.Delete`.
fn delete_if_present(path: &Path) -> io::Result<()> {
    if path.is_file() {
        fs::remove_file(path)?;
    }
    Ok(())
}

/// The partition Windows marks as its system partition, if it is an EFI system partition, as a volume path
/// (`\\?\Volume{...}\`). Acer's software looks for a volume labelled "ESP", which only its factory image sets.
fn find_system_partition() -> Option<String> {
    const ESP_TYPE: &str = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
    let result = (|| -> windows::core::Result<Option<String>> {
        let services = com::connect(r"root\Microsoft\Windows\Storage")?;
        let partitions = com::query(
            &services,
            "SELECT DiskNumber, PartitionNumber, GptType, IsSystem, AccessPaths FROM MSFT_Partition",
        )?;
        for partition in partitions {
            let partition = partition?;
            let is_system = matches!(com::get(&partition, "IsSystem")?, Value::Bool(true));
            let esp = matches!(com::get(&partition, "GptType")?, Value::Text(t) if t.eq_ignore_ascii_case(ESP_TYPE));
            if !is_system || !esp {
                continue;
            }
            let volume = match com::get(&partition, "AccessPaths")? {
                Value::Texts(paths) => paths.into_iter().find(|p| {
                    p.get(..11)
                        .is_some_and(|start| start.eq_ignore_ascii_case(r"\\?\Volume{"))
                }),
                _ => None,
            };
            let number = |name: &str| match com::get(&partition, name) {
                Ok(Value::Unsigned(n)) => n.to_string(),
                _ => String::new(),
            };
            log::write(&format!(
                "EFI system partition: disk {} partition {}, {}",
                number("DiskNumber"),
                number("PartitionNumber"),
                volume.as_deref().unwrap_or("no volume path")
            ));
            if volume.is_some() {
                return Ok(volume);
            }
        }
        log::write("EFI system partition: none");
        Ok(None)
    })();
    result.unwrap_or_else(|error| {
        log::write(&format!("EFI system partition: {}", error.message()));
        None
    })
}

fn free_space(volume: &str) -> Option<u64> {
    let mut available = 0u64;
    // SAFETY: the path and the out parameter live for the call.
    unsafe { GetDiskFreeSpaceExW(&HSTRING::from(volume), Some(&mut available), None, None) }
        .ok()
        .map(|()| available)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn folder(name: &str, free: Option<u64>) -> (BootLogoFolder, PathBuf) {
        let root = std::env::temp_dir().join(format!("acertoolkit-bootlogo-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        (BootLogoFolder::new(&root, move || free), root)
    }

    fn image(format: BootLogoFormat) -> BootLogoImage {
        BootLogoImage {
            format,
            width: 10,
            height: 10,
            bits_per_pixel: 8,
            baseline: true,
        }
    }

    #[test]
    fn a_picture_replaces_the_other_format_and_is_read_back() {
        let (store, root) = folder("write", None);
        assert_eq!(store.read().unwrap(), None);
        assert_eq!(store.write(&image(BootLogoFormat::Jpeg), b"jpeg"), BootLogoResult::Done);
        assert_eq!(store.write(&image(BootLogoFormat::Gif), b"gif"), BootLogoResult::Done);
        assert_eq!(
            store.read().unwrap(),
            Some((BootLogoFormat::Gif, Some(b"gif".to_vec())))
        );
        assert!(!store.folder().join("AcerLogo.jpg").exists());
        assert!(!store.folder().join(TEMP_NAME).exists());
        assert!(store.restore());
        assert_eq!(store.read().unwrap(), None);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn without_room_the_old_picture_stays() {
        let (store, root) = folder("space", Some(SPACE_MARGIN + 3));
        assert_eq!(store.write(&image(BootLogoFormat::Gif), b"old"), BootLogoResult::Done);
        assert_eq!(
            store.write(&image(BootLogoFormat::Gif), b"new!"),
            BootLogoResult::NoSpace
        );
        assert_eq!(
            store.read().unwrap(),
            Some((BootLogoFormat::Gif, Some(b"old".to_vec())))
        );
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn a_failed_write_says_so() {
        let (store, root) = folder("fail", None);
        // A folder where the picture should go can't be replaced by a file.
        fs::create_dir_all(store.folder().join("AcerLogo.gif")).unwrap();
        assert_eq!(
            store.write(&image(BootLogoFormat::Gif), b"gif"),
            BootLogoResult::WriteFailed
        );
        assert!(!store.folder().join(TEMP_NAME).exists());
        fs::remove_dir_all(root).unwrap();
    }
}
