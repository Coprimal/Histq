//! The guards of the paths in a worktree nobody trusts: no read, no write and no git may leave it through a link, enter
//! a `.git`, or reach a device or a stream.

use std::path::{MAIN_SEPARATOR_STR, Path, PathBuf};
#[cfg(windows)]
use std::process::Command;
use std::{env, fs};

use histq_core::base::paths::PathRules;
use histq_core::git_env::signature::{Entry, EntryKind, reparse_target};
use histq_core::process::CancelToken;
use histq_core::repo_paths::{LinkGuard, checked_folders, first_link_in, kind};

/// A folder of this test in the build folder.
struct TempFolder(PathBuf);

impl TempFolder {
    fn new(name: &str) -> Self {
        let path = Path::new(env!("CARGO_TARGET_TMPDIR")).join(name);
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).unwrap();
        // The Mac's path in a cross build has no drive.
        Self(std::path::absolute(path).unwrap())
    }

    fn at(&self, name: &str) -> String {
        let name = name.replace('/', MAIN_SEPARATOR_STR);
        self.0.join(name).into_os_string().into_string().unwrap()
    }

    fn folder(&self, name: &str) {
        fs::create_dir_all(self.at(name)).unwrap();
    }

    fn file(&self, name: &str) {
        fs::write(self.at(name), "x").unwrap();
    }
}

impl Drop for TempFolder {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

/// How a link to a folder is made (the second path leads to the first), and whether it is a true symlink of Windows.
type FolderLink = (&'static str, fn(&str, &str), bool);

#[cfg(unix)]
const FOLDER_LINKS: [FolderLink; 1] = [("symlink", link, false)];

#[cfg(windows)]
const FOLDER_LINKS: [FolderLink; 2] = [("junction", junction, false), ("symlink", link, true)];

#[cfg(unix)]
fn link(target: &str, link: &str) {
    std::os::unix::fs::symlink(target, link).unwrap();
}

#[cfg(windows)]
fn link(target: &str, link: &str) {
    let made = std::os::windows::fs::symlink_dir(target, link);
    made.expect("an administrator, or Windows in developer mode");
}

#[cfg(windows)]
fn junction(target: &str, link: &str) {
    let made = Command::new("cmd")
        .args(["/C", "mklink", "/J", link, target])
        .output();
    assert!(made.unwrap().status.success(), "{link}");
}

fn file_link(target: &str, link: &str) {
    #[cfg(unix)]
    let made = std::os::unix::fs::symlink(target, link);
    #[cfg(windows)]
    let made = std::os::windows::fs::symlink_file(target, link);
    made.expect("an administrator, or Windows in developer mode");
}

fn link_kind(is_windows_symlink: bool, is_folder: bool) -> EntryKind {
    EntryKind::Link {
        is_windows_symlink,
        is_folder,
    }
}

#[test]
fn a_link_is_told_from_what_it_leads_to() {
    let folder = TempFolder::new("histq-paths-kinds");
    folder.folder("folder");
    folder.file("file");
    assert_eq!(kind(&folder.at("folder")), EntryKind::Folder);
    assert_eq!(kind(&folder.at("file")), EntryKind::File);
    assert_eq!(kind(&folder.at("gone")), EntryKind::Missing);
    assert_eq!(kind(&folder.at("file/x")), EntryKind::Missing);
    // A path that no system call can take, and one that depends on the folder of this process.
    assert_eq!(kind(&folder.at("a\0b")), EntryKind::Other);
    assert_eq!(kind("src"), EntryKind::Other);

    for (name, make_link, is_windows_symlink) in FOLDER_LINKS {
        let path = folder.at(name);
        make_link(&folder.at("folder"), &path);
        let expected = link_kind(is_windows_symlink, true);
        assert_eq!(kind(&path), expected, "{name}");
        // A system would follow this one.
        let with_separator = path + MAIN_SEPARATOR_STR;
        assert_eq!(kind(&with_separator), expected, "{name}");
    }
    file_link(&folder.at("file"), &folder.at("to-file"));
    let expected = link_kind(cfg!(windows), false);
    assert_eq!(kind(&folder.at("to-file")), expected);
    file_link("gone", &folder.at("dangling"));
    assert_eq!(kind(&folder.at("dangling")), expected);
    if cfg!(unix) {
        assert_eq!(kind("/dev/null"), EntryKind::Other);
    }
}

/// Without its whole header a tag proves nothing, also not that there is no other place.
#[test]
fn a_reparse_point_without_its_header_is_refused() {
    let cloud = [0x9000_001A_u32, 0].map(u32::to_le_bytes).concat();
    assert_eq!(reparse_target(&cloud), Entry::Plain);
    assert_eq!(reparse_target(&cloud[..7]), Entry::InDoubt);
}

/// A reparse point counts as a link unless its tag is one that names no other place.
#[cfg(windows)]
#[test]
fn a_reparse_point_is_a_link_unless_it_names_no_other_place() {
    let folder = TempFolder::new("histq-paths-reparse");
    let link = link_kind(false, false);
    for (name, tag, expected) in [
        ("deduplicated", 0x8000_0013, EntryKind::File),
        ("cloud", 0x9000_001A, EntryKind::File),
        ("socket", 0x8000_0023, link),
        ("unknown", 0x8000_7777, link),
    ] {
        folder.file(name);
        let path = folder.at(name);
        reparse::set(&path, tag);
        assert_eq!(kind(&path), expected, "{name}");
    }
}

#[cfg(windows)]
mod reparse {
    use std::fs::OpenOptions;
    use std::io;
    use std::os::windows::fs::OpenOptionsExt;
    use std::os::windows::io::AsRawHandle;
    use std::ptr::{null, null_mut};

    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
    };
    use windows_sys::Win32::System::IO::DeviceIoControl;

    const FSCTL_SET_REPARSE_POINT: u32 = 0x0009_00A4;
    const FSCTL_GET_REPARSE_POINT: u32 = 0x0009_00A8;

    /// Makes a file a reparse point with `tag`, and makes sure that it is one: else the test would prove nothing.
    pub fn set(path: &str, tag: u32) {
        let file = OpenOptions::new()
            .write(true)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
            .open(path)
            .unwrap();
        // The tag, the length of the rest, two bytes without a meaning, and the rest.
        let data = [tag, 4, 0].map(u32::to_le_bytes).concat();
        let control = |code, input: &[u8], output: &mut [u8]| {
            let mut length = 0;
            // SAFETY: the handle is open, and both buffers have the given lengths.
            let result = unsafe {
                DeviceIoControl(
                    file.as_raw_handle(),
                    code,
                    if input.is_empty() {
                        null()
                    } else {
                        input.as_ptr().cast()
                    },
                    input.len() as u32,
                    if output.is_empty() {
                        null_mut()
                    } else {
                        output.as_mut_ptr().cast()
                    },
                    output.len() as u32,
                    &raw mut length,
                    null_mut(),
                )
            };
            let error = io::Error::last_os_error();
            assert!(result != 0, "tag {tag:x}, control {code:x}: {error}");
        };
        control(FSCTL_SET_REPARSE_POINT, &data, &mut []);
        let mut found = [0; 64];
        control(FSCTL_GET_REPARSE_POINT, &[], &mut found);
        assert!(found.starts_with(&data), "tag {tag:x}: {found:?}");
    }
}

#[test]
fn a_path_below_a_link_is_found() {
    let folder = TempFolder::new("histq-paths-below");
    folder.folder("repo/real");
    folder.folder("outside/deep");
    folder.file("repo/file");
    file_link(&folder.at("repo/file"), &folder.at("repo/to-file"));
    let cwd = folder.at("repo");
    for (name, make_link, is_windows_symlink) in FOLDER_LINKS {
        make_link(&folder.at("outside"), &folder.at("repo/link"));
        for rules in [PathRules::Posix, PathRules::Windows] {
            let ask = |leaf, path: &str| LinkGuard::new(&cwd, leaf, rules).is_below_link(path);
            // Each with whether it is below a link, and whether it is so when the last name counts too.
            for (path, expected) in [
                ("link/x", [true, true]),
                ("./link/x", [true, true]),
                ("link/deep/x", [true, true]),
                ("real/../link/x", [true, true]),
                ("gone/../link/x", [true, true]),
                ("real//x", [true, true]),
                ("real//", [true, true]),
                ("..", [true, true]),
                ("/x", [true, true]),
                ("", [true, true]),
                ("link", [false, !is_windows_symlink]),
                ("link/", [false, !is_windows_symlink]),
                ("to-file", [false, false]),
                ("real/x", [false, false]),
                ("./real/x", [false, false]),
                ("real", [false, false]),
                ("gone/x", [false, false]),
                ("file/x", [false, false]),
                (".", [false, false]),
            ] {
                let found = [ask(false, path), ask(true, path)];
                assert_eq!(found, expected, "{path:?}, {name}, {rules:?}");
            }
            // One name for the disk of the Mac.
            let is_windows = cfg!(windows) || rules == PathRules::Windows;
            for path in [r"link\x", r"real\..\link\x", r"\x", "C:x", "link:stream/x"] {
                assert_eq!(ask(false, path), is_windows, "{path:?}, {name}, {rules:?}");
            }
        }
        let mut guard = LinkGuard::new(&cwd, false, PathRules::HOST);
        let found = ["link/x", "real/x", "link/y"].map(|path| guard.is_below_link(path));
        assert_eq!(found, [true, false, true]);
        remove_link(&folder.at("repo/link"));
    }
}

/// The one of a folder on Windows is removed as a folder.
fn remove_link(link: &str) {
    fs::remove_file(link)
        .or_else(|_| fs::remove_dir(link))
        .unwrap();
}

#[test]
fn a_checked_folder_is_never_made_through_a_link() {
    let folder = TempFolder::new("histq-paths-checked");
    folder.folder("repo");
    folder.folder("outside");
    folder.file("repo/file");
    let cwd = folder.at("repo");
    let checked = |path, create| checked_folders(&cwd, path, create, PathRules::HOST);
    for (name, make_link, _) in FOLDER_LINKS {
        make_link(&folder.at("outside"), &folder.at("repo/link"));
        for create in [false, true] {
            for path in [
                "link/x",
                "link/new/x",
                "file/x",
                "../x",
                ".git/x",
                "new/../x",
                "",
            ] {
                assert_eq!(checked(path, create), None, "{path:?}, {name}");
            }
            // The last name is the caller's to look at.
            assert_eq!(checked("link", create), Some(folder.at("repo/link")));
        }
        remove_link(&folder.at("repo/link"));
    }
    assert_eq!(fs::read_dir(folder.at("outside")).unwrap().count(), 0);

    let expected = Some(folder.at("repo/new/deep/x"));
    assert_eq!(checked("new/deep/x", false), expected);
    assert_eq!(kind(&folder.at("repo/new")), EntryKind::Missing);
    assert_eq!(checked("new/deep/x", true), expected);
    assert_eq!(kind(&folder.at("repo/new/deep")), EntryKind::Folder);
    assert_eq!(kind(&folder.at("repo/new/deep/x")), EntryKind::Missing);
    assert_eq!(checked_folders("repo", "x", false, PathRules::HOST), None);
}

#[test]
fn the_first_link_of_a_folder_is_found_anywhere_below() {
    let folder = TempFolder::new("histq-paths-first");
    let cancel = CancelToken::new();
    let first = |path: &str, allow| first_link_in(&folder.at(path), allow, &cancel).unwrap();
    folder.folder("tree/.hidden/deep");
    folder.folder("tree/a/b");
    folder.folder("outside");
    folder.file("tree/a/b/file");
    file_link(&folder.at("tree/a/b/file"), &folder.at("tree/a/to-file"));
    assert_eq!(first("gone", false), None);
    assert_eq!(first("tree", false), None);
    assert_eq!(
        first("tree/a/b/file", false),
        Some(folder.at("tree/a/b/file"))
    );
    for (name, make_link, is_windows_symlink) in FOLDER_LINKS {
        let link = folder.at("tree/.hidden/deep/link");
        make_link(&folder.at("outside"), &link);
        assert_eq!(first("tree", false).as_ref(), Some(&link), "{name}");
        let allowed = first("tree", true);
        assert_eq!(allowed.is_none(), is_windows_symlink, "{name}");
        // Never for the folder itself.
        assert_eq!(first("tree/.hidden/deep/link", true), Some(link.clone()));
        remove_link(&link);
    }
    // An answer after a cancel would say that there is none.
    cancel.cancel();
    assert!(first_link_in(&folder.at("tree"), false, &cancel).is_err());
}
