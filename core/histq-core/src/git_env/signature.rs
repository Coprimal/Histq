//! How a file looks, to know later whether it changed. Every doubt is `None`: a listing that guards something is only
//! remembered while each file it depends on is certain.
//!
//! What stands on a volume that is not local is never opened: a server may give stale attributes while git reads the
//! new content, and stamps files with its own clock. On Windows even a look at a share can send the user's credentials
//! to its server. So the links of a path are read one by one, never followed, and the volume is asked for before the
//! file. Only a link that somebody changes between the two can still lead elsewhere.
//!
//! Some folders of Unix open more than they show: `/proc/self/cwd` is another folder for git, and `/.vol/<volume>` is
//! not there while the files below it are. So a link counts only on a local volume, which `/proc` is not, and nothing
//! is missing before the system says so for the whole path.

use std::io::{self, ErrorKind};
use std::time::SystemTime;

use serde::Serialize;

use crate::base::paths::{self, PathRules, is_unc_or_device, is_windows_name};

/// As `realpath`: more are a loop.
const MAX_LINKS: usize = 40;

const HOST: PathRules = PathRules::HOST;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    /// Also when what should be its folder is a file: git finds no file there either.
    Missing,
    File,
    Folder,
    NullDevice,
}

/// How a file looked. Any change is a difference, also a link on the way that leads elsewhere now. Zero is what a
/// system does not have.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Signature {
    /// Without links; a missing file has the path that git would create.
    pub path: String,
    pub kind: Kind,
    /// Those on the way. Their text counts: `file/` and `file` lead to the same place, but git finds no file at the
    /// first.
    links: Vec<Link>,
    volume: u64,
    /// The inode, or the file id of Windows.
    id: u64,
    owner: u32,
    mode: u32,
    /// Of the null device its number. A folder has none, and no times but its creation: they change with every file in
    /// it.
    pub size: u64,
    /// In the unit of `system::time`, as the others.
    written: i64,
    /// Of the file or its attributes: nobody can set this one back.
    changed: i64,
    /// Only on Windows.
    created: i64,
}

#[derive(Clone, Debug, PartialEq, Eq)]
struct Link {
    path: String,
    text: String,
    changed: i64,
}

impl Signature {
    fn new(path: String, kind: Kind) -> Self {
        Self {
            path,
            kind,
            links: Vec::new(),
            volume: 0,
            id: 0,
            owner: 0,
            mode: 0,
            size: 0,
            written: 0,
            changed: 0,
            created: 0,
        }
    }

    /// Whether the file or a link on the way is from `time` or later, or changed then; also when that cannot be told.
    pub fn is_newer_than(&self, time: SystemTime) -> bool {
        let of_links = self.links.iter().map(|link| link.changed);
        let mut times = of_links.chain([self.written, self.changed, self.created]);
        system::time(time).is_none_or(|time| times.any(|other| other >= time))
    }
}

/// What git finds at the absolute `path`, on a local volume.
pub fn look(path: &str) -> Option<Signature> {
    if is_null_device(path, HOST) {
        return system::null_device();
    }
    let mut links = Vec::new();
    let (path, is_missing) = follow(path, &mut links)?;
    if is_missing {
        return Some(Signature {
            links,
            ..Signature::new(path, Kind::Missing)
        });
    }
    // On Windows the walk asked for every drive.
    if cfg!(unix) && !system::is_local(&path) {
        return None;
    }
    let found = file_or_folder(path)?;
    Some(Signature { links, ..found })
}

/// The program that runs for `path`, on any volume: it is about to run.
pub fn look_at_program(path: &str) -> Option<Signature> {
    let program = file_or_folder(real_path(path)?)?;
    (program.kind == Kind::File).then_some(program)
}

/// `path` without links, as git shows the root of a worktree; `None` when nothing is there. On Windows a short name
/// (`RUNNER~1`) stays, and git shows the long one.
pub fn real_path(path: &str) -> Option<String> {
    // It has the letters' case of the disk, which the walk has not.
    #[cfg(unix)]
    return std::fs::canonicalize(path)
        .ok()?
        .into_os_string()
        .into_string()
        .ok();
    #[cfg(windows)]
    return resolve(path).and_then(|(path, is_missing)| (!is_missing).then_some(path));
}

/// As `real_path`, by the names that the disk has for the folders, which are those that git shows: on Windows without
/// short names and in the letters' case of the disk. `None` also when Windows does not tell. To compare two paths, not
/// to open one.
pub(crate) fn disk_path(path: &str) -> Option<String> {
    let real = real_path(path)?;
    #[cfg(unix)]
    return Some(real);
    #[cfg(windows)]
    return system::disk_path(&real);
}

#[cfg(windows)]
pub(crate) use system::final_path;

/// Whether both paths lead to the same file or link itself, as `a` and `A` do on many disks.
pub(crate) fn is_same_file(one: &str, other: &str) -> bool {
    let one = identity(one);
    one.is_some() && one == identity(other)
}

/// The volume and the number there of what stands at `path` itself. A new one can get the number of one that is gone.
pub(crate) fn identity(path: &str) -> Option<(u64, u64)> {
    system::identity(path)
}

/// What stands at `path` itself, on any volume. `None` for a link, a device and what cannot be read.
pub(crate) fn kind_at(path: &str) -> Option<Kind> {
    match system::entry_kind(path) {
        EntryKind::Missing => Some(Kind::Missing),
        EntryKind::File => Some(Kind::File),
        EntryKind::Folder => Some(Kind::Folder),
        EntryKind::Link { .. } | EntryKind::Other => None,
    }
}

/// `kind_at` for a guard, which has to tell a link from what cannot be read.
pub(crate) fn entry_kind(path: &str) -> EntryKind {
    let mut kind = system::entry_kind(path);
    if cfg!(unix)
        && let EntryKind::Link { is_folder, .. } = &mut kind
    {
        // In doubt it stays one.
        *is_folder = std::fs::metadata(path)
            .map_or_else(|error| !is_missing(&error), |target| target.is_dir());
    }
    kind
}

/// Whether `root` is a drive with a letter that the user connected to a server. Asks no server.
pub(crate) fn is_remote_drive(root: &str) -> bool {
    system::is_remote_drive(root)
}

/// The letters of those drives, each with the share behind it, or the folder in one. One whose share Windows does not
/// tell is left out. Asks no server.
pub(crate) fn connected_shares() -> Vec<(char, String)> {
    system::connected_shares()
}

/// The names in `folder`, each with whether a link may stand there: the listing says it, so no entry is looked at.
/// `None` when the folder cannot be read or a name is no text.
pub(crate) fn entries(folder: &str) -> Option<Vec<(String, bool)>> {
    let entries = std::fs::read_dir(folder).ok()?.map(|entry| {
        let entry = entry.ok()?;
        let may_be_link = system::may_be_link(&entry)?;
        Some((entry.file_name().into_string().ok()?, may_be_link))
    });
    entries.collect()
}

pub fn is_null_device(path: &str, rules: PathRules) -> bool {
    path == "/dev/null" || (rules == PathRules::Windows && path.eq_ignore_ascii_case("nul"))
}

/// `path` has no links.
fn file_or_folder(path: String) -> Option<Signature> {
    // These can be the open files of this process.
    if cfg!(unix) && path.starts_with("/dev/") {
        return None;
    }
    system::file_or_folder(path)
}

// MARK: - Links

/// What stands at a path itself.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Entry {
    Missing,
    /// A file, a folder or a device.
    Plain,
    Link(String),
    /// Something that cannot be read, or that may lead anywhere.
    InDoubt,
}

/// What stands at a path itself, without a word on where a link leads.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum EntryKind {
    Missing,
    File,
    Folder,
    /// Also one that leads nowhere, or whose target cannot be read. On Windows every reparse point but those that name
    /// no other place.
    Link {
        /// Only on Windows: a true symlink and no junction. Git removes such a link itself, but takes any other for a
        /// plain folder and goes in.
        is_windows_symlink: bool,
        /// Whether it is that of a folder. On Windows the link says so, elsewhere its target does.
        is_folder: bool,
    },
    /// A device, a socket or something that cannot be read.
    Other,
}

/// The tags of the reparse points that are links.
const SYMLINK: u32 = 0xA000_000C;
const JUNCTION: u32 = 0xA000_0003;

/// `path` without links, and whether nothing is there. `None` for a loop of links, a link that cannot be read, a link
/// or a missing file on a volume that is not local, and on Windows for every path that leaves the local drives: that is
/// seen before anything there is touched.
pub fn resolve(path: &str) -> Option<(String, bool)> {
    follow(path, &mut Vec::new())
}

/// `resolve`, which adds each link on the way to `links`.
fn follow(path: &str, links: &mut Vec<Link>) -> Option<(String, bool)> {
    let is_windows = HOST == PathRules::Windows;
    if is_unc_or_device(path, HOST) {
        return None;
    }
    // Windows drops a `..` with the name before it. Elsewhere the name may be a link, and then `..` is in its target.
    let path = if is_windows {
        paths::standardized(path, HOST)
    } else {
        path.into()
    };
    let (mut current, rest) = local_root(&path)?;
    let mut pending = names(rest);
    while let Some(name) = pending.pop() {
        if name == ".." {
            // Behind a file it leads nowhere, until that is a folder.
            if !std::fs::symlink_metadata(&current).ok()?.is_dir() {
                return None;
            }
            current.truncate(current.rfind(std::path::MAIN_SEPARATOR)?.max(root_length()));
            continue;
        }
        if !is_certain_name(&name, HOST) {
            return None;
        }
        let next = joined(&current, &name);
        let entry = system::entry_at(&next);
        // On Windows the walk asked for every drive.
        if cfg!(unix) && entry != Entry::Plain && !system::is_local(&current) {
            return None;
        }
        match entry {
            Entry::Plain => current = next,
            Entry::Missing => {
                if cfg!(unix) && !std::fs::metadata(&path).is_err_and(|error| is_missing(&error)) {
                    return None;
                }
                // Once it is there, it may be a link, which this walk would not have seen.
                if pending.iter().any(|name| name == "..") {
                    return None;
                }
                let path = pending
                    .iter()
                    .rev()
                    .fold(next, |path, name| joined(&path, name));
                return Some((path, true));
            }
            Entry::Link(target) => {
                if links.len() == MAX_LINKS || is_unc_or_device(&target, HOST) {
                    return None;
                }
                let is_absolute = paths::is_absolute(&target, HOST);
                let rest = if is_absolute {
                    let (root, rest) = local_root(&target)?;
                    current = root;
                    rest
                } else {
                    &target
                };
                pending.extend(names(rest));
                links.push(Link {
                    changed: system::link_changed(&next)?,
                    path: next,
                    text: target,
                });
            }
            Entry::InDoubt => return None,
        }
    }
    Some((current, false))
}

fn is_missing(error: &io::Error) -> bool {
    matches!(error.kind(), ErrorKind::NotFound | ErrorKind::NotADirectory)
}

/// The root of an absolute path and what follows it.
fn local_root(path: &str) -> Option<(String, &str)> {
    let (root, rest) = paths::root(path, HOST);
    // Elsewhere a volume can start at any folder.
    let is_local = !root.is_empty() && (cfg!(unix) || system::is_local(&root));
    is_local.then_some((root, rest))
}

/// Of `/` or `C:\`.
fn root_length() -> usize {
    if HOST == PathRules::Windows { 3 } else { 1 }
}

/// The names in `path`, the last one first.
fn names(path: &str) -> Vec<String> {
    let names = path.rsplit(|c| paths::is_separator(c, HOST));
    let names = names.filter(|name| !matches!(*name, "" | "."));
    names.map(Into::into).collect()
}

fn joined(folder: &str, name: &str) -> String {
    let separator = std::path::MAIN_SEPARATOR;
    if folder.ends_with(separator) {
        format!("{folder}{name}")
    } else {
        format!("{folder}{separator}{name}")
    }
}

/// Whether the system reads `name` as it is written. Windows drops dots and spaces at its end, reads a colon as the
/// start of a stream, and opens a device for some names.
pub fn is_certain_name(name: &str, rules: PathRules) -> bool {
    let is_device = |name: &str| {
        let stem = name.split('.').next().unwrap_or(name).trim_end_matches(' ');
        ["COM0", "LPT0"]
            .iter()
            .any(|device| stem.eq_ignore_ascii_case(device))
    };
    rules != PathRules::Windows || (is_windows_name(name) && !is_device(name))
}

/// Where a reparse point of Windows leads, from its raw data. Its file system reads a target in a way of its own, so
/// only two forms count as a link: a plain relative path that is marked as one, and a path on a drive.
pub fn reparse_target(data: &[u8]) -> Entry {
    read_reparse_point(data).unwrap_or(Entry::InDoubt)
}

fn read_reparse_point(data: &[u8]) -> Option<Entry> {
    // The tag, the length of the rest and two bytes without a meaning.
    let header: &[u8; 8] = data.first_chunk()?;
    let tag = u32::from_le_bytes(*header.first_chunk()?);
    // The path itself is opened: a file of a cloud drive, a deduplicated one and a compressed one.
    if tag & 0xFFFF_0FFF == 0x9000_001A || matches!(tag, 0x8000_0013 | 0x8000_0017) {
        return Some(Entry::Plain);
    }
    let header = match tag {
        SYMLINK => 12,
        JUNCTION => 8,
        _ => return None,
    };
    let data = data.get(8..8 + number(data, 4)?)?;
    let (start, length) = (header + number(data, 0)?, number(data, 2)?);
    let (units, rest) = data.get(start..start + length)?.as_chunks();
    if start % 2 != 0 || !rest.is_empty() {
        return None;
    }
    let units: Vec<_> = units.iter().map(|unit| u16::from_le_bytes(*unit)).collect();
    let name = String::from_utf16(&units).ok()?;
    let is_relative = tag == SYMLINK && number(data, 8)? & 1 != 0;
    let target = if is_relative {
        (!name.starts_with(['\\', '/']) && !name.contains(':')).then_some(&*name)
    } else {
        let is_on_drive = |path: &&str| match path.as_bytes() {
            [drive, b':', b'\\', ..] => drive.is_ascii_alphabetic(),
            _ => false,
        };
        name.strip_prefix(r"\??\").filter(is_on_drive)
    };
    let is_usable = |target: &&str| !target.is_empty() && !target.contains('\0');
    Some(Entry::Link(target.filter(is_usable)?.into()))
}

fn number(data: &[u8], at: usize) -> Option<usize> {
    let bytes = data.get(at..)?.first_chunk()?;
    Some(u16::from_le_bytes(*bytes).into())
}

// MARK: - The systems

#[cfg(unix)]
mod system {
    use std::ffi::CString;
    use std::fs;
    use std::mem::MaybeUninit;
    use std::os::unix::fs::{FileTypeExt, MetadataExt};
    use std::time::{SystemTime, UNIX_EPOCH};

    use super::{Entry, EntryKind, Kind, Signature, is_missing};

    /// In nanoseconds.
    pub fn time(time: SystemTime) -> Option<i64> {
        i64::try_from(time.duration_since(UNIX_EPOCH).ok()?.as_nanos()).ok()
    }

    pub fn entry_at(path: &str) -> Entry {
        match fs::read_link(path) {
            Ok(target) => {
                (target.into_os_string().into_string()).map_or(Entry::InDoubt, Entry::Link)
            }
            Err(error) if error.raw_os_error() == Some(libc::EINVAL) => Entry::Plain,
            Err(error) if is_missing(&error) => Entry::Missing,
            Err(_) => Entry::InDoubt,
        }
    }

    pub fn entry_kind(path: &str) -> EntryKind {
        let found = match fs::symlink_metadata(path) {
            Ok(found) => found,
            Err(error) if is_missing(&error) => return EntryKind::Missing,
            Err(_) => return EntryKind::Other,
        };
        if found.is_symlink() {
            EntryKind::Link {
                is_windows_symlink: false,
                // Only its target says it, and this looks at no other place.
                is_folder: true,
            }
        } else if found.is_dir() {
            EntryKind::Folder
        } else if found.is_file() {
            EntryKind::File
        } else {
            EntryKind::Other
        }
    }

    pub fn may_be_link(entry: &fs::DirEntry) -> Option<bool> {
        Some(entry.file_type().ok()?.is_symlink())
    }

    pub fn link_changed(path: &str) -> Option<i64> {
        let found = fs::symlink_metadata(path).ok()?;
        nanoseconds(found.ctime(), found.ctime_nsec())
    }

    fn nanoseconds(seconds: i64, rest: i64) -> Option<i64> {
        seconds.checked_mul(1_000_000_000)?.checked_add(rest)
    }

    pub fn is_local(path: &str) -> bool {
        let Ok(path) = CString::new(path) else {
            return false;
        };
        let mut volume = MaybeUninit::<libc::statfs>::uninit();
        // SAFETY: `path` ends with a NUL and `volume` has room for the answer.
        let is_known = unsafe { libc::statfs(path.as_ptr(), volume.as_mut_ptr()) } == 0;
        // SAFETY: a successful call fills it.
        is_known && is_local_volume(unsafe { volume.assume_init_ref() })
    }

    /// Only Apple's own: exFAT and FAT have no time that nobody can set back, and a file system of a program can claim
    /// to be local.
    #[cfg(target_vendor = "apple")]
    fn is_local_volume(volume: &libc::statfs) -> bool {
        let name = volume.f_fstypename.map(|unit| unit as u8);
        let is_known = name.starts_with(b"apfs\0") || name.starts_with(b"hfs\0");
        is_known && volume.f_flags & libc::MNT_LOCAL as u32 != 0
    }

    /// Linux does not say it, so these are the ones that are local for certain. `ext2` and `ext3` have the number of
    /// `ext4`. An overlay is none of them: what lies below it may be on a server.
    #[cfg(not(target_vendor = "apple"))]
    fn is_local_volume(volume: &libc::statfs) -> bool {
        const LOCAL: [libc::c_long; 5] = [
            libc::EXT4_SUPER_MAGIC,
            libc::XFS_SUPER_MAGIC,
            libc::BTRFS_SUPER_MAGIC,
            libc::F2FS_SUPER_MAGIC,
            libc::TMPFS_MAGIC,
        ];
        LOCAL.contains(&(volume.f_type as libc::c_long))
    }

    pub fn is_remote_drive(_root: &str) -> bool {
        false
    }

    pub fn connected_shares() -> Vec<(char, String)> {
        Vec::new()
    }

    pub fn file_or_folder(path: String) -> Option<Signature> {
        let found = fs::symlink_metadata(&path).ok()?;
        let mut signature = Signature::new(path, Kind::Folder);
        if found.is_file() {
            signature.kind = Kind::File;
            signature.size = found.size();
            signature.written = nanoseconds(found.mtime(), found.mtime_nsec())?;
            signature.changed = nanoseconds(found.ctime(), found.ctime_nsec())?;
        } else if !found.is_dir() {
            return None;
        }
        Some(with_identity(signature, &found))
    }

    pub fn identity(path: &str) -> Option<(u64, u64)> {
        let found = fs::symlink_metadata(path).ok()?;
        Some((found.dev(), found.ino()))
    }

    pub fn null_device() -> Option<Signature> {
        let path = "/dev/null";
        let found = fs::symlink_metadata(path).ok()?;
        let mut signature = Signature::new(path.into(), Kind::NullDevice);
        signature.size = found.rdev();
        (found.file_type().is_char_device()).then(|| with_identity(signature, &found))
    }

    fn with_identity(signature: Signature, found: &fs::Metadata) -> Signature {
        Signature {
            volume: found.dev(),
            id: found.ino(),
            owner: found.uid(),
            mode: found.mode(),
            ..signature
        }
    }
}

#[cfg(windows)]
mod system {
    use std::fs::{self, File, OpenOptions};
    use std::io;
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
    use std::os::windows::io::AsRawHandle;
    use std::ptr::{null, null_mut};
    use std::time::{SystemTime, UNIX_EPOCH};

    use windows_sys::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND, FILETIME};
    use windows_sys::Win32::NetworkManagement::WNet::WNetGetConnectionW;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, FILE_ATTRIBUTE_DEVICE, FILE_ATTRIBUTE_DIRECTORY,
        FILE_ATTRIBUTE_REPARSE_POINT, FILE_BASIC_INFO, FILE_FLAG_BACKUP_SEMANTICS,
        FILE_FLAG_OPEN_REPARSE_POINT, FILE_READ_ATTRIBUTES, FileBasicInfo, GetDriveTypeW,
        GetFileInformationByHandle, GetFileInformationByHandleEx, GetFinalPathNameByHandleW,
    };
    use windows_sys::Win32::System::IO::DeviceIoControl;

    use super::{Entry, EntryKind, Kind, SYMLINK, Signature, reparse_target};

    const FSCTL_GET_REPARSE_POINT: u32 = 0x0009_00A8;
    const MAX_REPARSE_DATA: usize = 16 * 1024;
    /// No path of Windows is longer, with the zero at its end.
    const MAX_PATH: usize = 32_768;

    /// As FILETIME: steps of 100 ns since 1601.
    pub fn time(time: SystemTime) -> Option<i64> {
        let since_1970 = time.duration_since(UNIX_EPOCH).ok()?.as_nanos() / 100;
        i64::try_from(since_1970 + 116_444_736_000_000_000).ok()
    }

    /// Asks for the type of the drive `root` only, which never reaches a server.
    pub fn is_local(root: &str) -> bool {
        const REMOVABLE: u32 = 2;
        const FIXED: u32 = 3;
        const CD: u32 = 5;
        const RAM: u32 = 6;
        matches!(drive_type(root), REMOVABLE | FIXED | CD | RAM)
    }

    fn drive_type(root: &str) -> u32 {
        let root: Vec<_> = root.encode_utf16().chain([0]).collect();
        // SAFETY: the text ends with a NUL.
        unsafe { GetDriveTypeW(root.as_ptr()) }
    }

    pub fn is_remote_drive(root: &str) -> bool {
        const REMOTE: u32 = 4;
        matches!(root.as_bytes(), [_, b':', b'\\']) && drive_type(root) == REMOTE
    }

    pub fn connected_shares() -> Vec<(char, String)> {
        let drives = ('A'..='Z').filter(|drive| is_remote_drive(&format!(r"{drive}:\")));
        drives
            .filter_map(|drive| Some((drive, connected_share(drive)?)))
            .collect()
    }

    /// What Windows remembers of the connection. After any error, also for a longer name, there is none.
    fn connected_share(drive: char) -> Option<String> {
        let drive: Vec<_> = format!("{drive}:\0").encode_utf16().collect();
        let mut share = [0; 1024];
        let mut length = share.len() as u32;
        // SAFETY: the name ends with a NUL, and `share` has room for `length` units.
        let error =
            unsafe { WNetGetConnectionW(drive.as_ptr(), share.as_mut_ptr(), &raw mut length) };
        let share = share.split(|unit| *unit == 0).next()?;
        (error == 0).then(|| String::from_utf16(share).ok())?
    }

    pub fn entry_at(path: &str) -> Entry {
        match fs::symlink_metadata(path) {
            Ok(found) if found.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT == 0 => {
                Entry::Plain
            }
            Ok(_) => reparse_data(path).map_or(Entry::InDoubt, |data| reparse_target(&data)),
            Err(error) if is_missing(&error) => Entry::Missing,
            Err(_) => Entry::InDoubt,
        }
    }

    pub fn entry_kind(path: &str) -> EntryKind {
        let found = match fs::symlink_metadata(path) {
            Ok(found) => found.file_attributes(),
            Err(error) if is_missing(&error) => return EntryKind::Missing,
            Err(_) => return EntryKind::Other,
        };
        let is_folder = found & FILE_ATTRIBUTE_DIRECTORY != 0;
        if found & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
            // Without its data nobody knows where it leads.
            let data = reparse_data(path).unwrap_or_default();
            if reparse_target(&data) != Entry::Plain {
                return EntryKind::Link {
                    is_windows_symlink: data.starts_with(&SYMLINK.to_le_bytes()),
                    is_folder,
                };
            }
        }
        if is_folder {
            EntryKind::Folder
        } else if found & FILE_ATTRIBUTE_DEVICE != 0 {
            EntryKind::Other
        } else {
            EntryKind::File
        }
    }

    pub fn may_be_link(entry: &fs::DirEntry) -> Option<bool> {
        let attributes = entry.metadata().ok()?.file_attributes();
        Some(attributes & FILE_ATTRIBUTE_REPARSE_POINT != 0)
    }

    /// Not by the kind of the error, which is the same for a server that is not there.
    fn is_missing(error: &io::Error) -> bool {
        let code = error.raw_os_error().unwrap_or_default() as u32;
        matches!(code, ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND)
    }

    /// Opens the entry itself, never what it leads to, in a way that disturbs nobody.
    fn open(path: &str, access: u32) -> io::Result<File> {
        OpenOptions::new()
            .access_mode(access)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
            .open(path)
    }

    fn check(result: i32) -> io::Result<()> {
        if result == 0 {
            Err(io::Error::last_os_error())
        } else {
            Ok(())
        }
    }

    fn reparse_data(path: &str) -> io::Result<Vec<u8>> {
        let file = open(path, 0)?;
        let mut data = vec![0; MAX_REPARSE_DATA];
        let mut length = 0;
        // SAFETY: the handle is open, and `data` and `length` have room for the answer.
        check(unsafe {
            DeviceIoControl(
                file.as_raw_handle(),
                FSCTL_GET_REPARSE_POINT,
                null(),
                0,
                data.as_mut_ptr().cast(),
                MAX_REPARSE_DATA as u32,
                &raw mut length,
                null_mut(),
            )
        })?;
        data.truncate(length as usize);
        Ok(data)
    }

    pub fn link_changed(path: &str) -> Option<i64> {
        changed(&open(path, FILE_READ_ATTRIBUTES).ok()?)
    }

    pub fn file_or_folder(path: String) -> Option<Signature> {
        let file = open(&path, FILE_READ_ATTRIBUTES).ok()?;
        let mut found = BY_HANDLE_FILE_INFORMATION::default();
        // SAFETY: the handle is open and `found` has room for the answer.
        check(unsafe { GetFileInformationByHandle(file.as_raw_handle(), &raw mut found) }).ok()?;
        if found.dwFileAttributes & FILE_ATTRIBUTE_DEVICE != 0 {
            return None;
        }
        let whole = |high: u32, low: u32| u64::from(high) << 32 | u64::from(low);
        let time = |time: FILETIME| whole(time.dwHighDateTime, time.dwLowDateTime).cast_signed();
        let mut signature = Signature::new(path, Kind::Folder);
        signature.volume = found.dwVolumeSerialNumber.into();
        signature.id = whole(found.nFileIndexHigh, found.nFileIndexLow);
        signature.created = time(found.ftCreationTime);
        if found.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY == 0 {
            signature.kind = Kind::File;
            signature.size = whole(found.nFileSizeHigh, found.nFileSizeLow);
            signature.written = time(found.ftLastWriteTime);
            signature.changed = changed(&file)?;
        }
        Some(signature)
    }

    /// `None` on a file system without that time, such as FAT: there a program can change a file and set its other
    /// times back.
    fn changed(file: &File) -> Option<i64> {
        let mut found = FILE_BASIC_INFO::default();
        // SAFETY: the handle is open; `found` has the type of this information class and the given size.
        check(unsafe {
            GetFileInformationByHandleEx(
                file.as_raw_handle(),
                FileBasicInfo,
                (&raw mut found).cast(),
                size_of_val(&found) as u32,
            )
        })
        .ok()?;
        (found.ChangeTime != 0).then_some(found.ChangeTime)
    }

    /// Not every file system has ids.
    pub fn identity(path: &str) -> Option<(u64, u64)> {
        let found = file_or_folder(path.into())?;
        (found.id != 0).then_some((found.volume, found.id))
    }

    /// Without links and short names.
    pub fn final_path(file: &File) -> Option<Vec<u16>> {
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

    /// Only one on a drive.
    pub fn disk_path(path: &str) -> Option<String> {
        let found = final_path(&open(path, FILE_READ_ATTRIBUTES).ok()?)?;
        let found = String::from_utf16(&found).ok()?;
        let path = found.strip_prefix(r"\\?\")?;
        let is_on_drive = matches!(path.as_bytes(), [_, b':', b'\\', ..]);
        is_on_drive.then(|| path.into())
    }

    pub fn null_device() -> Option<Signature> {
        Some(Signature::new("NUL".into(), Kind::NullDevice))
    }
}
