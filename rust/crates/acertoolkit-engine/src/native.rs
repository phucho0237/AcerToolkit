//! DLLs loaded at run time (C#'s `NativeLibrary`): NVIDIA's `nvml.dll` and PawnIO's `PawnIOLib.dll`, which may not be
//! installed.

use std::path::Path;

use windows::Win32::Foundation::{FreeLibrary, HMODULE};
use windows::Win32::System::LibraryLoader::{GetProcAddress, LOAD_WITH_ALTERED_SEARCH_PATH, LoadLibraryExW};
use windows::core::{HSTRING, PCSTR};

/// A loaded DLL; freed when dropped.
pub struct Library(HMODULE);

// SAFETY: a module handle is valid on any thread; the DLLs loaded here are thread-safe.
unsafe impl Send for Library {}
// SAFETY: as above; the handle is only read.
unsafe impl Sync for Library {}

impl Library {
    /// Loads a DLL by its full path, as `NativeLibrary.TryLoad` does (its own folder is searched for what it needs).
    pub fn load(path: &Path) -> Option<Library> {
        // SAFETY: a plain call with a path that outlives it.
        unsafe { LoadLibraryExW(&HSTRING::from(path), None, LOAD_WITH_ALTERED_SEARCH_PATH) }
            .ok()
            .map(Library)
    }

    /// An export's address, or `None`.
    pub fn export(&self, name: &str) -> Option<unsafe extern "system" fn() -> isize> {
        let name = format!("{name}\0");
        // SAFETY: the name is NUL-terminated and outlives the call.
        unsafe { GetProcAddress(self.0, PCSTR(name.as_ptr())) }
    }
}

impl Drop for Library {
    fn drop(&mut self) {
        // SAFETY: the module was loaded by this value and nothing of it is used after.
        let _ = unsafe { FreeLibrary(self.0) };
    }
}

/// Casts an export to its real signature.
///
/// # Safety
/// `F` must be a function pointer type matching the export.
pub unsafe fn cast<F: Copy>(export: Option<unsafe extern "system" fn() -> isize>) -> Option<F> {
    const { assert!(size_of::<F>() == size_of::<usize>()) };
    // SAFETY: F is a function pointer of the same size, as the caller promises.
    export.map(|f| unsafe { std::mem::transmute_copy::<unsafe extern "system" fn() -> isize, F>(&f) })
}
