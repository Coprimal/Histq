//! A file of the worktree in the editor: its bytes as text and back, and the read and the write that leave the worktree
//! through no link.
//!
//! The path comes from the repository, and somebody else can change the folders at any time. So the path guards say no
//! first, and what is opened then is checked again on its handle, which nobody can swap.

use std::borrow::Cow;
use std::fs::{self, File, OpenOptions};
use std::hash::{BuildHasher, RandomState};
use std::io::{self, Read, Write};
use std::path::MAIN_SEPARATOR;

use serde::{Deserialize, Serialize};

use crate::base::paths::PathRules;
use crate::git_env::signature::EntryKind;
use crate::repo_paths::{checked_folders, kind};

#[cfg(windows)]
pub use self::windows::is_in_place;

/// A zero byte up to here makes a file binary.
const BINARY_PROBE: usize = 8000;
/// How much of a file's name a temporary one has, in bytes.
const MAX_NAME_START: usize = 200;
const BOM: char = '\u{FEFF}';

/// Why a file cannot be edited or saved.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Refusal {
    /// The path leaves the worktree or leads into a `.git`, or something else than a folder stands on the way.
    UnsafePath,
    /// The file or a folder on the way.
    Missing,
    /// The file itself is a link.
    Symlink,
    NotRegular,
    TooLarge {
        size: u64,
    },
    Binary,
    NotUtf8,
    /// The error number of the system, 0 without one.
    Unreadable {
        code: i32,
    },
    /// For a write: the file is not the base any more.
    Modified,
    /// For a write: the file or a folder on the way is gone. Nothing is made.
    Deleted,
}

impl From<io::Error> for Refusal {
    fn from(error: io::Error) -> Self {
        #[cfg(unix)]
        use libc::{ELOOP, ENOENT, ENOTDIR};
        #[cfg(windows)]
        use windows_sys::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND};

        let code = error.raw_os_error().unwrap_or_default();
        #[cfg(unix)]
        return match code {
            ENOENT => Self::Missing,
            ENOTDIR => Self::UnsafePath,
            ELOOP => Self::Symlink,
            _ => Self::Unreadable { code },
        };
        #[cfg(windows)]
        match code.cast_unsigned() {
            ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND => Self::Missing,
            _ => Self::Unreadable { code },
        }
    }
}

// MARK: - Bytes and text

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum LineEnding {
    /// Every line break is CRLF, and there is one. The text has LF.
    Crlf,
    /// The text has the line breaks of the file.
    #[default]
    Verbatim,
}

/// How a file becomes the text that is edited, and that text the file again.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize)]
pub struct Codec {
    /// The file starts with a byte order mark, which the text does not have.
    pub has_bom: bool,
    pub line_ending: LineEnding,
}

impl Codec {
    pub fn of(file: &str) -> Self {
        let count = |text: &str| file.matches(text).count();
        let pairs = count("\r\n");
        let is_crlf = pairs > 0 && count("\r") == pairs && count("\n") == pairs;
        Self {
            has_bom: file.starts_with(BOM),
            line_ending: if is_crlf {
                LineEnding::Crlf
            } else {
                LineEnding::Verbatim
            },
        }
    }

    /// The text of the file that this is the codec of.
    pub fn decode(self, file: &str) -> Cow<'_, str> {
        let text = file.strip_prefix(BOM).unwrap_or(file);
        match self.line_ending {
            LineEnding::Crlf => text.replace('\r', "").into(),
            LineEnding::Verbatim => text.into(),
        }
    }

    /// The file of `text`. A mark at its start is dropped, since it may come from a paste, so the file has one only
    /// when it had one. A pasted CRLF does not get a second CR.
    pub fn encode(self, text: &str) -> Vec<u8> {
        let text = text.strip_prefix(BOM).unwrap_or(text);
        let text: Cow<str> = match self.line_ending {
            LineEnding::Crlf => text.replace("\r\n", "\n").replace('\n', "\r\n").into(),
            LineEnding::Verbatim => text.into(),
        };
        let bom = if self.has_bom { "\u{FEFF}" } else { "" };
        [bom, &text].concat().into()
    }
}

fn is_binary(data: &[u8]) -> bool {
    data.iter().take(BINARY_PROBE).any(|&byte| byte == 0)
}

// MARK: - Read

/// The file at `path` in the worktree `cwd`, with its byte order mark. Nothing is made, and no link below `cwd` is
/// followed.
pub fn read(cwd: &str, path: &str, rules: PathRules, limit: u64) -> Result<String, Refusal> {
    let data = read_bytes(cwd, path, rules, limit)?;
    if is_binary(&data) {
        return Err(Refusal::Binary);
    }
    String::from_utf8(data).map_err(|_| Refusal::NotUtf8)
}

/// As `read`, for a file with any bytes.
pub fn read_bytes(cwd: &str, path: &str, rules: PathRules, limit: u64) -> Result<Vec<u8>, Refusal> {
    let target = if cfg!(windows) {
        checked_target(cwd, path, rules)?
    } else {
        // The open says the rest: it follows no link and waits for nobody.
        checked_folders(cwd, path, false, rules).ok_or(Refusal::UnsafePath)?
    };
    let file = open(&target)?;
    // Some network and virtual drives have no final paths. There the path guards are all there is.
    #[cfg(windows)]
    if is_in_place(&file, cwd, path)? == Some(false) {
        return Err(Refusal::UnsafePath);
    }
    let size = file.metadata()?.len();
    if size > limit {
        return Err(Refusal::TooLarge { size });
    }
    let mut data = Vec::with_capacity(size as usize);
    // It may grow meanwhile.
    file.take(limit.saturating_add(1)).read_to_end(&mut data)?;
    let size = data.len() as u64;
    if size > limit {
        return Err(Refusal::TooLarge { size });
    }
    Ok(data)
}

/// The full path of a plain file.
fn checked_target(cwd: &str, path: &str, rules: PathRules) -> Result<String, Refusal> {
    let target = checked_folders(cwd, path, false, rules).ok_or(Refusal::UnsafePath)?;
    match kind(&target) {
        EntryKind::File => Ok(target),
        EntryKind::Missing => Err(Refusal::Missing),
        EntryKind::Link { .. } => Err(Refusal::Symlink),
        EntryKind::Folder | EntryKind::Other => Err(Refusal::NotRegular),
    }
}

/// Opens a regular file, which others may go on to read, write, rename and delete. Windows follows a link here: a file
/// of a cloud drive has a reparse point too and must open. `is_in_place` then tells where it led.
fn open(path: &str) -> Result<File, Refusal> {
    let mut options = OpenOptions::new();
    options.read(true);
    // Without `O_NONBLOCK` a pipe would wait for a writer.
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::custom_flags(
        &mut options,
        libc::O_NOFOLLOW | libc::O_NONBLOCK,
    );
    // 0: a pipe that a link leads to learns nobody's name.
    #[cfg(windows)]
    std::os::windows::fs::OpenOptionsExt::security_qos_flags(&mut options, 0);
    let file = options.open(path)?;
    #[cfg(windows)]
    if !windows::is_on_disk(&file) {
        return Err(Refusal::NotRegular);
    }
    if file.metadata()?.is_file() {
        Ok(file)
    } else {
        Err(Refusal::NotRegular)
    }
}

// MARK: - Write

/// What stands where new bytes go.
#[derive(Clone, Copy, Debug)]
pub enum Old<'a> {
    /// A file, with exactly these bytes when some are given.
    File(Option<&'a [u8]>),
    Nothing,
    /// A file or nothing, and with `link` also a link, which goes itself. On Windows a link is always refused.
    Any {
        link: bool,
    },
}

/// Saves the edited `text` at `path` in the worktree `cwd` and gives the bytes written. With a `base` the file must
/// still have exactly these bytes, else whatever is there is replaced.
///
/// The bytes go to a new file beside the old one, which takes its place at the end, so nobody ever sees half a file.
/// All checks come once before that file is made and again right before the end. On Windows both files must also be, by
/// their handles, where `path` says; a write is refused when Windows cannot tell. What stays open is the short time
/// between the last check and the replace, which goes by paths: a folder that is swapped for a link then leads it
/// elsewhere, and a change that somebody else makes then is lost.
pub fn write(
    cwd: &str,
    path: &str,
    rules: PathRules,
    codec: Codec,
    base: Option<&[u8]>,
    text: &str,
) -> Result<Vec<u8>, Refusal> {
    let data = codec.encode(text);
    if is_binary(&data) {
        return Err(Refusal::Binary);
    }
    let saved = put(cwd, path, rules, Old::File(base), &data);
    saved.map_err(|refusal| match refusal {
        Refusal::Missing => Refusal::Deleted,
        other => other,
    })?;
    Ok(data)
}

/// Writes `data` at `path` in the worktree `cwd`, as `write` does. Unless there must be a file, folders that are missing
/// are made, and they stay when the write fails.
pub fn put(cwd: &str, path: &str, rules: PathRules, old: Old, data: &[u8]) -> Result<(), Refusal> {
    let (target, is_new) = place(cwd, path, rules, old)?;
    if let Old::File(Some(base)) = old {
        require_base(open(&target)?, base)?;
    }
    let name_at = target.rfind(MAIN_SEPARATOR).map_or(0, |at| at + 1);
    let (folder, name) = target.split_at(name_at);
    let number = RandomState::new().hash_one(0);
    // The name of the file alone can be as long as a name may be.
    let start = &name[..name.floor_char_boundary(MAX_NAME_START)];
    let temp_name = format!(".{start}.{number:016x}.tmp");
    let temp = format!("{folder}{temp_name}");
    let mut file = create(&temp, is_new)?;
    let mut fill = || -> Result<(), Refusal> {
        #[cfg(windows)]
        {
            let folder = &path[..path.len() - name.len()];
            require_in_place(&file, cwd, &format!("{folder}{temp_name}"))?;
        }
        file.write_all(data)?;
        file.sync_all()?;
        #[cfg(unix)]
        if !is_new {
            file.set_permissions(fs::symlink_metadata(&target)?.permissions())?;
        }
        Ok(())
    };
    if let Err(refusal) = fill() {
        // By its path it could be somewhere else.
        #[cfg(windows)]
        windows::delete(&file);
        #[cfg(unix)]
        let _ = fs::remove_file(&temp);
        return Err(refusal);
    }
    drop(file);
    let replaced = replace_target(cwd, path, rules, old, &temp);
    #[cfg(windows)]
    if let Err(Refusal::Unreadable { code }) = replaced
        && windows::is_half_done(Some(code))
    {
        // The new file is all there is under a name that anybody knows.
        return replaced;
    }
    if replaced.is_err() {
        // Nobody else has a file of this name, wherever the path leads now.
        let _ = fs::remove_file(&temp);
    }
    replaced
}

/// The full path for the new bytes, and whether they make a new file: nothing is there, or a link that goes.
fn place(cwd: &str, path: &str, rules: PathRules, old: Old) -> Result<(String, bool), Refusal> {
    let link_may_go = match old {
        Old::File(_) => return Ok((checked_target(cwd, path, rules)?, false)),
        Old::Nothing => false,
        Old::Any { link } => link && cfg!(unix),
    };
    let target = checked_folders(cwd, path, true, rules).ok_or(Refusal::UnsafePath)?;
    match (kind(&target), old) {
        (EntryKind::Missing, _) => Ok((target, true)),
        (_, Old::Nothing) => Err(Refusal::Modified),
        (EntryKind::File, _) => Ok((target, false)),
        (EntryKind::Link { .. }, _) if link_may_go => Ok((target, true)),
        (EntryKind::Link { .. }, _) => Err(Refusal::Symlink),
        (EntryKind::Folder | EntryKind::Other, _) => Err(Refusal::NotRegular),
    }
}

/// A new file that nobody else can open: on Windows while it is open, elsewhere until it has the mode of the old one.
/// Without an old one the user's umask says who can.
fn create(path: &str, is_new: bool) -> io::Result<File> {
    let mut options = OpenOptions::new();
    options.write(true).create_new(true);
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(&mut options, if is_new { 0o666 } else { 0o600 });
    #[cfg(windows)]
    let _ = is_new;
    #[cfg(windows)]
    windows::keep_to_itself(&mut options);
    options.open(path)
}

fn replace_target(
    cwd: &str,
    path: &str,
    rules: PathRules,
    old: Old,
    temp: &str,
) -> Result<(), Refusal> {
    let (target, is_new) = place(cwd, path, rules, old)?;
    // One handle for both, so that the file with the base is the one in its place.
    if !is_new && (cfg!(windows) || matches!(old, Old::File(Some(_)))) {
        let file = open(&target)?;
        #[cfg(windows)]
        require_in_place(&file, cwd, path)?;
        if let Old::File(Some(base)) = old {
            require_base(file, base)?;
        }
    }
    #[cfg(windows)]
    if is_new {
        windows::move_new(temp, &target)?;
    } else {
        windows::replace(temp, &target)?;
    }
    #[cfg(unix)]
    fs::rename(temp, &target)?;
    Ok(())
}

fn require_base(file: File, base: &[u8]) -> Result<(), Refusal> {
    let size = base.len() as u64;
    let mut data = Vec::new();
    if file.metadata()?.len() == size {
        // One byte more, for a file that grows.
        file.take(size + 1).read_to_end(&mut data)?;
        if data == base {
            return Ok(());
        }
    }
    Err(Refusal::Modified)
}

#[cfg(windows)]
fn require_in_place(file: &File, cwd: &str, path: &str) -> Result<(), Refusal> {
    match is_in_place(file, cwd, path)? {
        Some(true) => Ok(()),
        Some(false) | None => Err(Refusal::UnsafePath),
    }
}

#[cfg(windows)]
mod windows {
    use std::fs::{File, OpenOptions};
    use std::io;
    use std::os::windows::fs::OpenOptionsExt;
    use std::os::windows::io::AsRawHandle;
    use std::path;
    use std::ptr::null;

    use windows_sys::Win32::Foundation::{
        ERROR_UNABLE_TO_MOVE_REPLACEMENT, ERROR_UNABLE_TO_MOVE_REPLACEMENT_2,
    };
    use windows_sys::Win32::Storage::FileSystem::{
        DELETE, FILE_DISPOSITION_INFO, FILE_FLAG_BACKUP_SEMANTICS, FILE_GENERIC_WRITE,
        FILE_READ_ATTRIBUTES, FILE_TYPE_DISK, FileDispositionInfo, GetFileType,
        GetFinalPathNameByHandleW, MoveFileExW, ReplaceFileW, SetFileInformationByHandle,
    };

    use crate::base::paths::{self, PathRules};

    /// No path of Windows is longer, with the zero at its end.
    const MAX_PATH: usize = 32_768;

    /// Whether `file` is the one at `path` in the worktree `cwd`, and not one that a link on the way led to. `cwd`
    /// itself may be reached through one. `None` when Windows cannot tell where `cwd` is. When it can, but not where
    /// the file is, then the file is on another drive.
    pub fn is_in_place(file: &File, cwd: &str, path: &str) -> io::Result<Option<bool>> {
        // A folder opens only with this flag.
        let folder = OpenOptions::new()
            .access_mode(FILE_READ_ATTRIBUTES)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS)
            .open(cwd)?;
        let Some(root) = final_path(&folder) else {
            return Ok(None);
        };
        let found = final_path(file).unwrap_or_default();
        // No `path` is one that is not Unicode.
        let (Ok(root), Ok(found)) = (String::from_utf16(&root), String::from_utf16(&found)) else {
            return Ok(Some(false));
        };
        let root = root.trim_end_matches('\\');
        let expected = format!(r"{root}\{}", path.replace('/', r"\"));
        let key = |path: &str| paths::key(path, PathRules::Windows);
        Ok(Some(key(&found) == key(&expected)))
    }

    /// Without links and short names.
    fn final_path(file: &File) -> Option<Vec<u16>> {
        let mut path = vec![0; MAX_PATH];
        let handle = file.as_raw_handle();
        // SAFETY: the handle is open, and `path` has room for the length given.
        let length = unsafe {
            GetFinalPathNameByHandleW(handle, path.as_mut_ptr(), MAX_PATH as u32, 0) as usize
        };
        if length == 0 || length >= MAX_PATH {
            return None;
        }
        path.truncate(length);
        Some(path)
    }

    /// No pipe and no device.
    pub fn is_on_disk(file: &File) -> bool {
        // SAFETY: the handle is open.
        unsafe { GetFileType(file.as_raw_handle()) == FILE_TYPE_DISK }
    }

    /// Nobody else can open the file, and `delete` can delete it.
    pub fn keep_to_itself(options: &mut OpenOptions) {
        options
            .access_mode(FILE_GENERIC_WRITE | DELETE)
            .share_mode(0);
    }

    /// Deletes the file behind the handle, wherever it is, when the handle closes.
    pub fn delete(file: &File) {
        let info = FILE_DISPOSITION_INFO { DeleteFile: true };
        // SAFETY: the handle is open; `info` has the type of this information class and the given size.
        unsafe {
            SetFileInformationByHandle(
                file.as_raw_handle(),
                FileDispositionInfo,
                (&raw const info).cast(),
                size_of_val(&info) as u32,
            )
        };
    }

    /// Puts `temp` in the place of `target`, whose attributes and access rights stay, which a rename would not do.
    pub fn replace(temp: &str, target: &str) -> io::Result<()> {
        let (temp, target) = (wide(temp)?, wide(target)?);
        // SAFETY: both paths end with a zero, and the others may be null.
        let result =
            unsafe { ReplaceFileW(target.as_ptr(), temp.as_ptr(), null(), 0, null(), null()) };
        if result != 0 {
            return Ok(());
        }
        let error = io::Error::last_os_error();
        // The place is free then, unless somebody else took it meanwhile.
        if is_half_done(error.raw_os_error()) && move_to_free(&temp, &target).is_ok() {
            return Ok(());
        }
        Err(error)
    }

    /// Puts `temp` at `target`, where nothing is.
    pub fn move_new(temp: &str, target: &str) -> io::Result<()> {
        move_to_free(&wide(temp)?, &wide(target)?)
    }

    /// Without the flag to replace, a file that somebody else made there meanwhile stays.
    fn move_to_free(temp: &[u16], target: &[u16]) -> io::Result<()> {
        // SAFETY: both paths end with a zero.
        if unsafe { MoveFileExW(temp.as_ptr(), target.as_ptr(), 0) } == 0 {
            return Err(io::Error::last_os_error());
        }
        Ok(())
    }

    /// Whether `replace` failed with this error after it took the old file away: it is gone, or it has a name that
    /// Windows made up and tells nobody.
    pub fn is_half_done(code: Option<i32>) -> bool {
        matches!(
            code.map(i32::cast_unsigned),
            Some(ERROR_UNABLE_TO_MOVE_REPLACEMENT | ERROR_UNABLE_TO_MOVE_REPLACEMENT_2)
        )
    }

    /// In the form that may be longer than 260 units, which std gives only to its own calls.
    fn wide(path: &str) -> io::Result<Vec<u16>> {
        let full = path::absolute(path)?.into_os_string().into_string();
        let full = full.map_err(|_| io::ErrorKind::InvalidInput)?;
        let full = match full.strip_prefix(r"\\") {
            Some(rest) if rest.starts_with(['?', '.']) => full,
            Some(share) => format!(r"\\?\UNC\{share}"),
            None => format!(r"\\?\{full}"),
        };
        Ok(full.encode_utf16().chain([0]).collect())
    }
}
