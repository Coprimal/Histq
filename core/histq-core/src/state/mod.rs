//! The files that keep the app's state: profiles, sessions, repo views and workspaces, in the JSON that Swift's
//! `Codable` gives them, which all apps share.
//!
//! No error here tells what a file holds: some are received from others, and profiles name the user's identities.

pub mod profile;
pub mod session;
pub mod workspace;

use std::error;
use std::fmt;
use std::fs::{self, File, OpenOptions};
use std::hash::{BuildHasher, RandomState};
use std::io::{self, Write};
use std::path::Path;
use std::thread;
use std::time::{Duration, Instant};

use serde::de::{DeserializeOwned, Error as _};
use serde::{Deserialize, Deserializer, Serialize, Serializer};
use serde_json::Value;
#[cfg(windows)]
use windows_sys::Win32::Foundation::{ERROR_ACCESS_DENIED, ERROR_SHARING_VIOLATION};

/// A file that is not what it should be. It does not say why.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Undecodable;

impl fmt::Display for Undecodable {
    fn fmt(&self, f: &mut fmt::Formatter) -> fmt::Result {
        f.write_str("the file is damaged")
    }
}

impl error::Error for Undecodable {}

/// Reads `json`. Of a key that comes twice, the last value counts.
pub fn decode<T: DeserializeOwned>(json: &[u8]) -> Result<T, Undecodable> {
    T::deserialize(parsed(json)?).map_err(|_| Undecodable)
}

/// A map first, since a struct of serde refuses a key that comes twice. Some editors put a byte order mark before UTF-8.
fn parsed(json: &[u8]) -> Result<Value, Undecodable> {
    let json = json.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(json);
    serde_json::from_slice(json).map_err(|_| Undecodable)
}

/// What `save` does when there is a symlink at the path.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum OnLink {
    /// Fails, and writes nothing.
    Refuse,
    /// Puts the file in the link's place.
    Replace,
    /// Writes the file the link leads to, which must exist.
    Follow,
}

/// Writes `value` to `file`, as `save_bytes`.
pub fn save(value: &impl Serialize, file: &Path, on_link: OnLink) -> io::Result<()> {
    // Through a map, so that the keys are in order.
    let json = serde_json::to_vec_pretty(&serde_json::to_value(value)?)?;
    save_bytes(&json, file, on_link)
}

/// Writes `data` to `file`, which only the user can read, and makes its folder. Nobody ever sees half a file: it is
/// written beside `file`, then renamed.
pub fn save_bytes(data: &[u8], file: &Path, on_link: OnLink) -> io::Result<()> {
    let target;
    let mut file = file;
    if fs::symlink_metadata(file).is_ok_and(|metadata| metadata.is_symlink()) {
        match on_link {
            OnLink::Refuse => return Err(io::Error::other("the file is a link")),
            OnLink::Replace => {}
            OnLink::Follow => {
                target = fs::canonicalize(file)?;
                file = &target;
            }
        }
    }
    let (Some(folder), Some(name)) = (file.parent(), file.file_name()) else {
        return Err(io::ErrorKind::InvalidInput.into());
    };
    fs::create_dir_all(folder)?;
    let number = RandomState::new().hash_one(0);
    let temp = folder.join(format!(".{}.{number:016x}.tmp", name.display()));
    let mut options = OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut options, 0o600);
    let mut writer = options.open(&temp)?;
    let written = writer.write_all(data).and_then(|()| flush(&writer));
    drop(writer);
    let saved = written.and_then(|()| rename(&temp, file));
    if saved.is_err() {
        let _ = fs::remove_file(&temp);
    }
    saved
}

/// After a power failure, a file that is then renamed is the old one or the new one, never an empty one.
fn flush(file: &File) -> io::Result<()> {
    // `sync_all` also waits until the drive has written its whole cache, which takes 4 to 25 ms on a Mac. That the
    // rename does not come first is enough. Some volumes, such as those of a server, do not know this one.
    #[cfg(target_os = "macos")]
    {
        use std::os::fd::AsRawFd;

        // SAFETY: the descriptor is open, and this command takes no argument.
        if unsafe { libc::fcntl(file.as_raw_fd(), libc::F_BARRIERFSYNC) } == 0 {
            return Ok(());
        }
    }
    file.sync_all()
}

/// Puts `from` in the place of `to`. On Windows either may be in use for a moment, for example by a virus scanner.
pub(crate) fn rename(from: &Path, to: &Path) -> io::Result<()> {
    #[cfg(unix)]
    return fs::rename(from, to);
    #[cfg(windows)]
    retried(
        || fs::rename(from, to),
        |error| {
            let code = error.raw_os_error().map(i32::cast_unsigned);
            matches!(code, Some(ERROR_ACCESS_DENIED | ERROR_SHARING_VIOLATION))
        },
    )
}

/// Runs `action` again for up to a second while it fails with an error that `may_pass`.
pub(crate) fn retried<T>(
    mut action: impl FnMut() -> io::Result<T>,
    may_pass: impl Fn(&io::Error) -> bool,
) -> io::Result<T> {
    let start = Instant::now();
    loop {
        match action() {
            Err(error) if may_pass(&error) && start.elapsed() < Duration::from_secs(1) => {
                thread::sleep(Duration::from_millis(20));
            }
            result => return result,
        }
    }
}

/// Written with uppercase digits, as Swift's `uuidString`, and read in any case.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct Uuid(pub [u8; 16]);

impl Uuid {
    /// 8-4-4-4-12 hex digits.
    pub fn parse(text: &str) -> Option<Self> {
        let text = text.as_bytes();
        let mut bytes = [0; 16];
        let mut at = 0;
        for (place, byte) in bytes.iter_mut().enumerate() {
            if matches!(place, 4 | 6 | 8 | 10) {
                if text.get(at) != Some(&b'-') {
                    return None;
                }
                at += 1;
            }
            for digit in text.get(at..at + 2)? {
                *byte = *byte << 4 | char::from(*digit).to_digit(16)? as u8;
            }
            at += 2;
        }
        (at == text.len()).then_some(Self(bytes))
    }
}

impl fmt::Display for Uuid {
    fn fmt(&self, f: &mut fmt::Formatter) -> fmt::Result {
        for (place, byte) in self.0.iter().enumerate() {
            let hyphen = if matches!(place, 4 | 6 | 8 | 10) {
                "-"
            } else {
                ""
            };
            write!(f, "{hyphen}{byte:02X}")?;
        }
        Ok(())
    }
}

impl Serialize for Uuid {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.collect_str(self)
    }
}

impl<'de> Deserialize<'de> for Uuid {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let text = String::deserialize(deserializer)?;
        Self::parse(&text).ok_or_else(|| D::Error::custom("not a UUID"))
    }
}
