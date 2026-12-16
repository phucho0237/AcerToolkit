//! Whether the NVIDIA GPU is powered (D0), from Windows' own records of the device (C#'s `GpuPowerState`): asking this
//! never wakes the GPU, unlike asking its driver. Optimus puts the dGPU in D3cold whenever nothing runs on it.

use std::sync::OnceLock;

use windows::Win32::Devices::DeviceAndDriverInstallation::{
    CM_GETIDLIST_FILTER_CLASS, CM_GETIDLIST_FILTER_PRESENT, CM_Get_DevNode_PropertyW, CM_Get_Device_ID_List_SizeW,
    CM_Get_Device_ID_ListW, CM_LOCATE_DEVNODE_NORMAL, CM_Locate_DevNodeW, CR_SUCCESS,
};
use windows::Win32::Devices::Properties::DEVPROPTYPE;
use windows::Win32::Foundation::DEVPROPKEY;
use windows::core::{GUID, HSTRING, w};

const POWER_DATA: DEVPROPKEY = DEVPROPKEY {
    fmtid: GUID::from_u128(0xa45c254e_df1c_4efd_8020_67d146a850e0),
    pid: 32,
};

/// The NVIDIA display adapter's instance id, or `None` when there is none. Looked for once, as C# does.
pub fn nvidia_device_id() -> Option<&'static str> {
    static ID: OnceLock<Option<String>> = OnceLock::new();
    ID.get_or_init(find_nvidia).as_deref()
}

/// True in D0, false in D1–D3, `None` when Windows doesn't say (then the GPU is treated as on).
pub fn is_powered_on() -> Option<bool> {
    let id = nvidia_device_id()?;
    let mut node = 0u32;
    // SAFETY: the id and the out parameter live for the call.
    if unsafe { CM_Locate_DevNodeW(&mut node, &HSTRING::from(id), CM_LOCATE_DEVNODE_NORMAL) } != CR_SUCCESS {
        return None;
    }
    let mut buffer = [0u8; 64];
    let mut size = buffer.len() as u32;
    let mut kind = DEVPROPTYPE::default();
    // SAFETY: the buffer is as large as `size` says.
    let result =
        unsafe { CM_Get_DevNode_PropertyW(node, &POWER_DATA, &mut kind, Some(buffer.as_mut_ptr()), &mut size, 0) };
    if result != CR_SUCCESS || size < 8 {
        return None;
    }
    // CM_POWER_DATA.PD_MostRecentPowerState: 1 = D0.
    Some(i32::from_le_bytes([buffer[4], buffer[5], buffer[6], buffer[7]]) == 1)
}

fn find_nvidia() -> Option<String> {
    let class = w!("{4d36e968-e325-11ce-bfc1-08002be10318}");
    let flags = CM_GETIDLIST_FILTER_CLASS | CM_GETIDLIST_FILTER_PRESENT;
    let mut length = 0u32;
    // SAFETY: the out parameter lives for the call.
    if unsafe { CM_Get_Device_ID_List_SizeW(&mut length, class, flags) } != CR_SUCCESS || length == 0 {
        return None;
    }
    let mut buffer = vec![0u16; length as usize];
    // SAFETY: the buffer is as long as Windows asked for.
    if unsafe { CM_Get_Device_ID_ListW(class, &mut buffer, flags) } != CR_SUCCESS {
        return None;
    }
    String::from_utf16_lossy(&buffer)
        .split('\0')
        .filter(|id| !id.is_empty())
        .find(|id| id.to_ascii_uppercase().contains("VEN_10DE"))
        .map(str::to_owned)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_pc_without_an_nvidia_gpu_says_nothing() {
        if nvidia_device_id().is_none() {
            assert_eq!(is_powered_on(), None);
        } else {
            // On a PC with one, Windows knows its state.
            assert!(is_powered_on().is_some());
        }
    }
}
