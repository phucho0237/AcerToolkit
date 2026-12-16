//! The log, as C#'s `Log` (Log.cs): a small rolling text file, `log.txt`, one line per message as
//! `yyyy-MM-dd HH:mm:ss.fff  message` in local time, moved to `log.txt.old` once it is over 2 MB.
//!
//! Everything logs through the `log` crate's macros (`log::info!` and the rest are written alike: C# has no levels). The
//! file is opened for each line, as C#'s `File.AppendAllText` does, and a line that can't be written is dropped.
//!
//! [`Error`] writes an error as C#'s `Log.Write(message, exception)` does: `{message}: {type}: {text}`.

use std::fmt;
use std::fs::{self, OpenOptions};
use std::io::Write;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, Once, OnceLock};
use std::thread::{self, ThreadId};

use windows::Win32::System::SystemInformation::GetLocalTime;

/// Above this, `log.txt` becomes `log.txt.old` (C#'s `MaxSize`).
const MAX_SIZE: u64 = 2 * 1024 * 1024;

enum Sink {
    /// Lines go to `log.txt` in this folder.
    Folder(PathBuf),
    /// Tests: lines are kept, with the thread that wrote them, and never reach a file.
    Memory(Vec<(ThreadId, String)>),
}

struct Logger {
    sink: Mutex<Sink>,
}

static LOGGER: OnceLock<Logger> = OnceLock::new();
static INSTALL: Once = Once::new();

fn logger() -> &'static Logger {
    let logger = LOGGER.get_or_init(|| Logger {
        // Until `init`: tests never write to a real log.
        sink: Mutex::new(Sink::Memory(Vec::new())),
    });
    INSTALL.call_once(|| {
        if log::set_logger(logger).is_ok() {
            log::set_max_level(log::LevelFilter::Info);
        }
    });
    logger
}

/// Starts the log, in `%LocalAppData%\AcerToolkit` (SYSTEM's own, for the service until its folder is safe). Until
/// then lines are kept in memory, as tests keep them.
pub fn init() {
    use_directory(&crate::paths::user_directory());
}

/// Writes to another folder: the service, which runs as SYSTEM, logs in ProgramData (C#'s `Log.UseDirectory`).
pub fn use_directory(directory: &Path) {
    *logger().sink.lock().unwrap_or_else(|e| e.into_inner()) = Sink::Folder(directory.to_owned());
}

/// The log file, or `None` while the log is kept in memory.
pub fn file_path() -> Option<PathBuf> {
    match &*logger().sink.lock().unwrap_or_else(|e| e.into_inner()) {
        Sink::Folder(directory) => Some(directory.join("log.txt")),
        Sink::Memory(_) => None,
    }
}

/// Writes one line: `log::info!` does the same.
pub fn write(message: &str) {
    logger().write(message);
}

impl log::Log for Logger {
    fn enabled(&self, _: &log::Metadata<'_>) -> bool {
        true
    }

    fn log(&self, record: &log::Record<'_>) {
        self.write(&record.args().to_string());
    }

    fn flush(&self) {}
}

impl Logger {
    fn write(&self, message: &str) {
        let mut sink = self.sink.lock().unwrap_or_else(|e| e.into_inner());
        match &mut *sink {
            Sink::Memory(lines) => lines.push((thread::current().id(), message.to_owned())),
            Sink::Folder(directory) => {
                let line = format!("{}  {message}\r\n", timestamp());
                let _ = append(directory, &line);
            }
        }
    }
}

fn append(directory: &Path, line: &str) -> std::io::Result<()> {
    fs::create_dir_all(directory)?;
    let path = directory.join("log.txt");
    if fs::metadata(&path).is_ok_and(|m| m.len() > MAX_SIZE) {
        fs::rename(&path, directory.join("log.txt.old"))?;
    }
    OpenOptions::new()
        .create(true)
        .append(true)
        .open(&path)?
        .write_all(line.as_bytes())
}

/// Local time as `yyyy-MM-dd HH:mm:ss.fff`.
pub fn timestamp() -> String {
    // SAFETY: no arguments; returns a value.
    let t = unsafe { GetLocalTime() };
    format!(
        "{:04}-{:02}-{:02} {:02}:{:02}:{:02}.{:03}",
        t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds
    )
}

/// An error as C#'s log writes an exception: its type, then its message (`AcerWmiException: ...`).
pub trait Error: fmt::Display {
    /// The C# exception's type this error stands for, e.g. `IOException`.
    fn type_name(&self) -> &'static str;
}

impl Error for std::io::Error {
    fn type_name(&self) -> &'static str {
        match self.kind() {
            std::io::ErrorKind::PermissionDenied => "UnauthorizedAccessException",
            std::io::ErrorKind::NotFound => "FileNotFoundException",
            _ => "IOException",
        }
    }
}

/// `{message}: {type}: {error}`, as C#'s `Log.Write(message, exception)`.
pub fn failure(message: &str, error: &dyn Error) {
    write(&format!("{message}: {}: {error}", error.type_name()));
}

/// Tests: the log is kept in memory, never in a file, and can be searched.
#[doc(hidden)]
pub mod testing {
    use super::*;

    /// Keeps the log in memory from now on (every test may call it).
    pub fn use_memory() {
        let mut sink = logger().sink.lock().unwrap_or_else(|e| e.into_inner());
        if !matches!(*sink, Sink::Memory(_)) {
            *sink = Sink::Memory(Vec::new());
        }
    }

    /// The lines logged so far that contain `text`, from any thread.
    pub fn lines(text: &str) -> Vec<String> {
        select(|_, line| line.contains(text))
    }

    /// The lines this thread logged that contain `text` (tests run side by side).
    pub fn lines_here(text: &str) -> Vec<String> {
        let here = thread::current().id();
        select(|thread, line| *thread == here && line.contains(text))
    }

    fn select(keep: impl Fn(&ThreadId, &str) -> bool) -> Vec<String> {
        use_memory();
        match &*logger().sink.lock().unwrap_or_else(|e| e.into_inner()) {
            Sink::Memory(lines) => lines
                .iter()
                .filter(|(thread, line)| keep(thread, line))
                .map(|(_, line)| line.clone())
                .collect(),
            Sink::Folder(_) => Vec::new(),
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_timestamp_is_csharps_format() {
        let t = timestamp();
        assert_eq!(t.len(), "2026-12-15 12:00:00.000".len());
        assert_eq!(&t[4..5], "-");
        assert_eq!(&t[10..11], " ");
        assert_eq!(&t[19..20], ".");
    }

    #[test]
    fn lines_go_to_the_file_and_roll_over_above_2_mb() {
        let folder = std::env::temp_dir().join(format!("acertoolkit-log-{}", std::process::id()));
        let _ = fs::remove_dir_all(&folder);
        append(&folder, "first\r\n").unwrap();
        assert_eq!(fs::read_to_string(folder.join("log.txt")).unwrap(), "first\r\n");
        fs::write(folder.join("log.txt"), vec![b'x'; MAX_SIZE as usize + 1]).unwrap();
        append(&folder, "second\r\n").unwrap();
        assert_eq!(fs::read_to_string(folder.join("log.txt")).unwrap(), "second\r\n");
        assert_eq!(fs::metadata(folder.join("log.txt.old")).unwrap().len(), MAX_SIZE + 1);
        fs::remove_dir_all(&folder).unwrap();
    }

    #[test]
    fn tests_see_what_they_logged() {
        testing::use_memory();
        log::info!("a line from the log test");
        assert_eq!(testing::lines_here("from the log test").len(), 1);
    }
}
