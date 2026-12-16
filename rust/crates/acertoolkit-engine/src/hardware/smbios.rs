// Adapted from OpenSense (https://github.com/archivesteak/opensense), GPL-3.0-or-later, as the C# Hardware/AcerSmbios.cs.
//! Acer's gaming SMBIOS structure (type 0xAC): the gaming interface version and what the laptop has (C#'s
//! `AcerSmbios`). Readable without elevation.

use windows::Win32::System::SystemInformation::{GetSystemFirmwareTable, RSMB};

/// A 3-byte record of the gaming structure.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct SmbiosRecord {
    pub id: u8,
    pub value: u16,
}

/// Records of the gaming structure that describe hardware (ids as Acer's software reads them).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum GamingRecord {
    /// 1, 3 or 4: a keyboard driven by the embedded controller (AN515-57: 4).
    KeyboardType = 0x08,
    /// 1 single colour, 2 RGB.
    KeyboardColor = 0x0A,
    /// 1: the firmware shows a custom boot logo from the EFI system partition.
    CustomBootLogo = 0x0D,
    /// 1: operating-mode controls are supported.
    OperatingModes = 0x0F,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct AcerSmbios {
    pub gaming_major: Option<u8>,
    pub gaming_minor: Option<u8>,
    pub gaming_records: Vec<SmbiosRecord>,
}

impl AcerSmbios {
    /// E.g. 2.83 on the AN515-57 (bytes 02 53).
    pub fn gaming_version(&self) -> Option<f64> {
        Some(f64::from(self.gaming_major?) + f64::from(self.gaming_minor?) / 100.0)
    }

    /// A record's value; `None` when the record is missing or reads 0xFF ("not present").
    pub fn gaming(&self, record: GamingRecord) -> Option<u16> {
        self.gaming_records
            .iter()
            .find(|r| r.id == record as u8)
            .map(|r| r.value)
            .filter(|v| *v != 0xFF)
    }

    pub fn read() -> AcerSmbios {
        // SAFETY: a null buffer asks for the size; the second call gets a buffer of that size.
        let size = unsafe { GetSystemFirmwareTable(RSMB, 0, None) };
        if size == 0 {
            return AcerSmbios::default();
        }
        let mut buffer = vec![0u8; size as usize];
        // SAFETY: the buffer is as large as the call said.
        if unsafe { GetSystemFirmwareTable(RSMB, 0, Some(&mut buffer)) } != size || buffer.len() < 8 {
            return AcerSmbios::default();
        }
        // RawSMBIOSData header: 4 bytes of version info, then the table length.
        let length = u32::from_le_bytes([buffer[4], buffer[5], buffer[6], buffer[7]]).min(size - 8) as usize;
        Self::parse(&buffer[8..8 + length])
    }

    pub fn parse(table: &[u8]) -> AcerSmbios {
        let mut smbios = AcerSmbios::default();
        let mut offset = 0;
        while offset + 4 <= table.len() {
            let kind = table[offset];
            let formatted_length = usize::from(table[offset + 1]);
            if formatted_length < 4 || offset + formatted_length > table.len() {
                break;
            }
            let formatted = &table[offset..offset + formatted_length];
            if kind == 0xAC && formatted.len() >= 6 {
                smbios.gaming_major = Some(formatted[4]);
                smbios.gaming_minor = Some(formatted[5]);
                let mut i = 6;
                while i + 3 <= formatted.len() {
                    smbios.gaming_records.push(SmbiosRecord {
                        id: formatted[i],
                        value: u16::from_le_bytes([formatted[i + 1], formatted[i + 2]]),
                    });
                    i += 3;
                }
            }
            // Skip the string set, which ends with a double NUL.
            let mut next = offset + formatted_length;
            while next + 1 < table.len() && (table[next] != 0 || table[next + 1] != 0) {
                next += 1;
            }
            offset = next + 2;
            if kind == 127 {
                break;
            }
        }
        smbios
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_gaming_structure_is_read_and_others_skipped() {
        let mut table = vec![0x00, 0x05, 0x00, 0x00, 0x01, b'A', b'c', b'e', b'r', 0, 0];
        table.extend([
            0xAC, 0x0C, 0x01, 0x00, 0x02, 0x53, 0x0D, 0x01, 0x00, 0x0F, 0xFF, 0x00, 0, 0,
        ]);
        table.extend([127, 4, 0, 0, 0, 0]);
        let smbios = AcerSmbios::parse(&table);
        assert_eq!(smbios.gaming_version(), Some(2.83));
        assert_eq!(smbios.gaming(GamingRecord::CustomBootLogo), Some(1));
        assert_eq!(smbios.gaming(GamingRecord::OperatingModes), None);
        assert_eq!(smbios.gaming(GamingRecord::KeyboardType), None);
        assert_eq!(smbios.gaming_records.len(), 2);
    }

    #[test]
    fn a_short_or_broken_table_is_empty() {
        assert_eq!(AcerSmbios::parse(&[]), AcerSmbios::default());
        assert_eq!(AcerSmbios::parse(&[0xAC, 0x02, 0, 0]), AcerSmbios::default());
        assert_eq!(AcerSmbios::default().gaming_version(), None);
    }

    #[test]
    fn this_pc_has_a_table() {
        // Any PC answers; it has the Acer structure only on an Acer.
        let _ = AcerSmbios::read();
    }
}
