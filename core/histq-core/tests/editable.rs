//! A file in the editor: what its bytes become as text and back, what is refused, and that a save leaves the worktree
//! through no link and leaves nothing behind.

use std::path::{MAIN_SEPARATOR_STR, Path, PathBuf};
use std::{env, fs};

use histq_core::base::paths::PathRules;
use histq_core::editable::{Codec, LineEnding, Old, Refusal, put, read, write};

const RULES: PathRules = if cfg!(windows) {
    PathRules::Windows
} else {
    PathRules::Posix
};

/// A worktree of this test in the build folder.
struct Worktree(PathBuf);

impl Worktree {
    fn new(name: &str) -> Self {
        let path = Path::new(env!("CARGO_TARGET_TMPDIR")).join(name);
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).unwrap();
        // The Mac's path in a cross build has no drive.
        Self(std::path::absolute(path).unwrap())
    }

    fn root(&self) -> &str {
        self.0.to_str().unwrap()
    }

    fn at(&self, name: &str) -> String {
        let name = name.replace('/', MAIN_SEPARATOR_STR);
        self.0.join(name).into_os_string().into_string().unwrap()
    }

    fn folder(&self, name: &str) {
        fs::create_dir_all(self.at(name)).unwrap();
    }

    fn file(&self, name: &str, data: &[u8]) {
        fs::write(self.at(name), data).unwrap();
    }

    fn data(&self, name: &str) -> Vec<u8> {
        fs::read(self.at(name)).unwrap()
    }

    fn names(&self, folder: &str) -> Vec<String> {
        let entries = fs::read_dir(self.at(folder)).unwrap();
        let mut names: Vec<_> = entries
            .map(|entry| entry.unwrap().file_name().into_string().unwrap())
            .collect();
        names.sort();
        names
    }

    fn read(&self, path: &str, limit: u64) -> Result<String, Refusal> {
        read(self.root(), path, RULES, limit)
    }

    /// Saves without a BOM and with the line breaks of `text`.
    fn write(&self, path: &str, base: Option<&[u8]>, text: &str) -> Result<Vec<u8>, Refusal> {
        write(self.root(), path, RULES, Codec::default(), base, text)
    }
}

impl Drop for Worktree {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

#[cfg(unix)]
fn folder_link(target: &str, link: &str) {
    std::os::unix::fs::symlink(target, link).unwrap();
}

/// A junction, which anybody can make.
#[cfg(windows)]
fn folder_link(target: &str, link: &str) {
    let made = std::process::Command::new("cmd")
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

// MARK: - Codec

#[test]
fn a_file_becomes_the_text_of_the_editor() {
    use LineEnding::{Crlf, Verbatim};

    for (file, has_bom, line_ending, text) in [
        ("", false, Verbatim, ""),
        ("one line", false, Verbatim, "one line"),
        ("a\nb\n", false, Verbatim, "a\nb\n"),
        ("a\r\nb\r\n", false, Crlf, "a\nb\n"),
        ("one\r\ntwo", false, Crlf, "one\ntwo"),
        ("a\r\nb\nc\r\n", false, Verbatim, "a\r\nb\nc\r\n"),
        ("a\rb\r", false, Verbatim, "a\rb\r"),
        ("a\r\nb\rc\r\n", false, Verbatim, "a\r\nb\rc\r\n"),
        ("\r\r\n", false, Verbatim, "\r\r\n"),
        ("\u{FEFF}a\r\n", true, Crlf, "a\n"),
        ("\u{FEFF}a\n", true, Verbatim, "a\n"),
    ] {
        let codec = Codec::of(file);
        let expected = Codec {
            has_bom,
            line_ending,
        };
        assert_eq!(codec, expected, "{file:?}");
        assert_eq!(codec.decode(file), text, "{file:?}");
    }
}

#[test]
fn an_edited_text_keeps_the_mark_and_the_line_breaks_of_its_file() {
    for (file, text, expected) in [
        (
            "a\r\n",
            "one\ninserted\npasted\r\ntwo\n",
            "one\r\ninserted\r\npasted\r\ntwo\r\n",
        ),
        ("a\nb\r\n", "a\nb\r\nc\n", "a\nb\r\nc\n"),
        ("one line", "one line\n", "one line\n"),
        ("\u{FEFF}a", "b", "\u{FEFF}b"),
        // Pasted from another file, with its mark.
        ("\u{FEFF}a", "\u{FEFF}b", "\u{FEFF}b"),
        ("a", "\u{FEFF}b", "b"),
        ("a", "b\u{FEFF}", "b\u{FEFF}"),
    ] {
        let data = Codec::of(file).encode(text);
        assert_eq!(str::from_utf8(&data), Ok(expected), "{file:?} {text:?}");
    }
}

/// But for a file that starts with two marks: the second looks like a pasted one.
#[test]
fn a_text_that_nobody_edited_is_the_same_file_again() {
    let unedited = |file: &str| {
        let codec = Codec::of(file);
        let data = codec.encode(&codec.decode(file));
        (codec, String::from_utf8(data).unwrap())
    };
    let mut state = 0x2545_F491_4F6C_DD1D_u64;
    let mut random = |below: usize| {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        (state % below as u64) as usize
    };
    let mut crlf_files = 0;
    for _ in 0..20_000 {
        // The first ones alone make files that are all CRLF.
        let pieces = ["\r\n", "a", "\u{FEFF}", "é😀", "\0", "\n", "\r"];
        let kinds = 2 + random(pieces.len() - 1);
        let count = random(8);
        let file: String = (0..count).map(|_| pieces[random(kinds)]).collect();
        if file.starts_with("\u{FEFF}\u{FEFF}") {
            continue;
        }
        let (codec, again) = unedited(&file);
        assert_eq!(again, file);
        crlf_files += u32::from(codec.line_ending == LineEnding::Crlf);
    }
    assert!(crlf_files > 1000, "{crlf_files}");

    assert_eq!(unedited("\u{FEFF}\u{FEFF}a").1, "\u{FEFF}a");
}

// MARK: - Read

#[test]
fn a_file_that_cannot_be_edited_is_refused() {
    let repo = Worktree::new("histq-editable-read");
    let outside = Worktree::new("histq-editable-read-outside");
    outside.file("secret", b"secret");
    repo.folder("src/.git");
    repo.file("src/.git/config", b"x");
    repo.file("src/text", b"\xEF\xBB\xBFa\r\n");
    repo.file("src/latin", b"caf\xE9");
    repo.file("src/zero", b"a\0b");
    // The zero comes after the part that is looked at.
    let late_zero = [&[b'a'; 8000][..], b"\0"].concat();
    repo.file("src/late-zero", &late_zero);
    file_link(&outside.at("secret"), &repo.at("src/link"));
    folder_link(outside.root(), &repo.at("linked"));

    assert_eq!(repo.read("src/text", 6), Ok("\u{FEFF}a\r\n".into()));
    let late_zero = String::from_utf8(late_zero).unwrap();
    assert_eq!(repo.read("src/late-zero", 9000), Ok(late_zero));
    for (path, refusal) in [
        ("../histq-editable-read-outside/secret", Refusal::UnsafePath),
        ("src/.git/config", Refusal::UnsafePath),
        ("linked/secret", Refusal::UnsafePath),
        ("src/text/x", Refusal::UnsafePath),
        ("src/gone", Refusal::Missing),
        ("gone/file", Refusal::Missing),
        ("src/link", Refusal::Symlink),
        ("src", Refusal::NotRegular),
        ("src/zero", Refusal::Binary),
        ("src/latin", Refusal::NotUtf8),
        ("src/late-zero", Refusal::TooLarge { size: 8001 }),
    ] {
        assert_eq!(repo.read(path, 8000), Err(refusal), "{path}");
    }
}

/// A pipe would wait for a writer that never comes.
#[cfg(unix)]
#[test]
fn a_pipe_and_a_file_without_rights_are_refused() {
    use std::os::unix::fs::PermissionsExt;

    let repo = Worktree::new("histq-editable-pipe");
    let made = std::process::Command::new("mkfifo")
        .arg(repo.at("pipe"))
        .status();
    assert!(made.unwrap().success());
    assert_eq!(repo.read("pipe", 100), Err(Refusal::NotRegular));
    let refused = repo.write("pipe", Some(b""), "x");
    assert_eq!(refused, Err(Refusal::NotRegular));

    repo.file("secret", b"x");
    fs::set_permissions(repo.at("secret"), fs::Permissions::from_mode(0o000)).unwrap();
    let code = libc::EACCES;
    assert_eq!(repo.read("secret", 100), Err(Refusal::Unreadable { code }));
}

// MARK: - Write

#[test]
fn a_save_replaces_the_base_and_nothing_else() {
    let repo = Worktree::new("histq-editable-write");
    repo.folder("src");
    let old = "\u{FEFF}one\r\ntwo";
    repo.file("src/a.txt", old.as_bytes());
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        fs::set_permissions(repo.at("src/a.txt"), fs::Permissions::from_mode(0o755)).unwrap();
    }

    let cwd = repo.root();
    let codec = Codec::of(old);
    let base = Some(old.as_bytes());
    let written = write(cwd, "src/a.txt", RULES, codec, base, "one\n2\nthree").unwrap();
    assert_eq!(written, "\u{FEFF}one\r\n2\r\nthree".as_bytes());
    assert_eq!(repo.data("src/a.txt"), written);
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let permissions = fs::metadata(repo.at("src/a.txt")).unwrap().permissions();
        assert_eq!(permissions.mode() & 0o777, 0o755);
    }

    // What was written is the next base.
    let next = repo.write("src/a.txt", Some(&written), "next");
    assert_eq!(next, Ok(b"next".into()));
    // Somebody else changed it, with the same length and with another one.
    for other in ["NEXT", "next and more", ""] {
        repo.file("src/a.txt", other.as_bytes());
        let refused = repo.write("src/a.txt", Some(b"next"), "mine");
        assert_eq!(refused, Err(Refusal::Modified), "{other}");
        assert_eq!(repo.data("src/a.txt"), other.as_bytes());
    }
    // Without a base the user wants theirs. An empty base is one.
    assert_eq!(repo.write("src/a.txt", None, "mine"), Ok(b"mine".into()));
    let refused = repo.write("src/a.txt", Some(b""), "x");
    assert_eq!(refused, Err(Refusal::Modified));
    assert_eq!(repo.names("src"), ["a.txt"]);
}

#[test]
fn a_refused_save_changes_nothing() {
    let repo = Worktree::new("histq-editable-refused");
    let outside = Worktree::new("histq-editable-refused-outside");
    outside.file("a.txt", b"old");
    repo.folder("src");
    repo.file("src/a.txt", b"old");
    file_link(&outside.at("a.txt"), &repo.at("src/link"));
    folder_link(outside.root(), &repo.at("linked"));

    for (path, text, refusal) in [
        ("src/a.txt", "a\0b", Refusal::Binary),
        ("src/gone", "x", Refusal::Deleted),
        ("gone/a.txt", "x", Refusal::Deleted),
        ("src/link", "x", Refusal::Symlink),
        ("linked/a.txt", "x", Refusal::UnsafePath),
        ("src", "x", Refusal::NotRegular),
    ] {
        for base in [None, Some(&b"old"[..])] {
            assert_eq!(repo.write(path, base, text), Err(refusal), "{path}");
        }
    }
    assert_eq!(repo.names(""), ["linked", "src"]);
    assert_eq!(repo.names("src"), ["a.txt", "link"]);
    assert_eq!(repo.data("src/a.txt"), b"old");
    assert_eq!(outside.names(""), ["a.txt"]);
    assert_eq!(outside.data("a.txt"), b"old");
}

#[test]
fn bytes_take_the_place_of_a_file_or_of_nothing() {
    let repo = Worktree::new("histq-editable-put");
    let put = |path: &str, old: Old, data: &[u8]| put(repo.root(), path, RULES, old, data);
    let any = Old::Any { link: false };

    // Folders that are missing are made, and the bytes can be any.
    assert_eq!(put("new/folder/a.bin", any, b"a\0\xFF"), Ok(()));
    assert_eq!(repo.data("new/folder/a.bin"), b"a\0\xFF");
    assert_eq!(put("new/folder/a.bin", any, b""), Ok(()));
    assert_eq!(repo.data("new/folder/a.bin"), b"");
    // The longest names that there are.
    for long in ["x".repeat(255), format!("x{}", "\u{E9}".repeat(127))] {
        assert_eq!(put(&long, any, b"long"), Ok(()));
        assert_eq!(repo.data(&long), b"long");
        fs::remove_file(repo.at(&long)).unwrap();
    }

    // What was not there when the caller looked, or had other bytes, stays.
    assert_eq!(put("a.txt", Old::Nothing, b"one"), Ok(()));
    assert_eq!(put("a.txt", Old::Nothing, b"x"), Err(Refusal::Modified));
    let base = Old::File(Some(b"other"));
    assert_eq!(put("a.txt", base, b"x"), Err(Refusal::Modified));
    assert_eq!(repo.data("a.txt"), b"one");
    assert_eq!(put("a.txt", Old::File(Some(b"one")), b"two"), Ok(()));
    assert_eq!(repo.data("a.txt"), b"two");

    assert_eq!(put("new", any, b"x"), Err(Refusal::NotRegular));
    assert_eq!(put("a.txt/b", any, b"x"), Err(Refusal::UnsafePath));
    assert_eq!(repo.names(""), ["a.txt", "new"]);
    assert_eq!(repo.names("new/folder"), ["a.bin"]);
}

#[cfg(unix)]
#[test]
fn a_new_file_has_the_mode_that_any_other_one_gets() {
    use std::os::unix::fs::PermissionsExt;

    let repo = Worktree::new("histq-editable-mode");
    let mode = |name: &str| fs::metadata(repo.at(name)).unwrap().permissions().mode();
    let any = Old::Any { link: false };
    repo.file("other", b"");
    put(repo.root(), "new", RULES, any, b"1").unwrap();
    assert_eq!(mode("new"), mode("other"));
    fs::set_permissions(repo.at("new"), fs::Permissions::from_mode(0o750)).unwrap();
    put(repo.root(), "new", RULES, any, b"2").unwrap();
    assert_eq!(mode("new") & 0o777, 0o750);
}

#[test]
fn bytes_never_go_through_a_link() {
    let repo = Worktree::new("histq-editable-put-links");
    let outside = Worktree::new("histq-editable-put-links-outside");
    outside.file("a.txt", b"old");
    file_link(&outside.at("a.txt"), &repo.at("link"));
    folder_link(outside.root(), &repo.at("linked"));

    let any = Old::Any { link: false };
    for (path, old, refusal) in [
        ("link", any, Refusal::Symlink),
        ("link", Old::Nothing, Refusal::Modified),
        ("linked", any, Refusal::Symlink),
        ("linked/a.txt", any, Refusal::UnsafePath),
        ("linked/new/a.txt", any, Refusal::UnsafePath),
        ("linked/a.txt", Old::Any { link: true }, Refusal::UnsafePath),
    ] {
        assert_eq!(
            put(repo.root(), path, RULES, old, b"x"),
            Err(refusal),
            "{path}"
        );
    }
    assert_eq!(repo.names(""), ["link", "linked"]);
    // Where a link may go, it goes itself.
    #[cfg(unix)]
    {
        let old = Old::Any { link: true };
        assert_eq!(put(repo.root(), "link", RULES, old, b"new"), Ok(()));
        assert!(fs::symlink_metadata(repo.at("link")).unwrap().is_file());
        assert_eq!(repo.data("link"), b"new");
    }
    assert_eq!(outside.names(""), ["a.txt"]);
    assert_eq!(outside.data("a.txt"), b"old");
}

/// The last step fails, after the new file was made: here because the system keeps the old one. Linux has no way to do
/// that without root.
#[cfg(any(windows, target_os = "macos"))]
#[test]
fn a_save_that_fails_at_the_end_leaves_no_file_behind() {
    let repo = Worktree::new("histq-editable-kept");
    repo.file("a.txt", b"old");
    #[cfg(windows)]
    let keeper = {
        use std::os::windows::fs::OpenOptionsExt;
        // Others may read and write it, but not delete it.
        let mut options = fs::OpenOptions::new();
        options.read(true).share_mode(3).open(repo.at("a.txt"))
    };
    #[cfg(target_os = "macos")]
    let keep = |flag: &str| {
        let done = std::process::Command::new("chflags")
            .args([flag, &repo.at("a.txt")])
            .status();
        assert!(done.unwrap().success());
    };
    #[cfg(target_os = "macos")]
    keep("uchg");

    let refused = repo.write("a.txt", Some(b"old"), "new");
    #[cfg(target_os = "macos")]
    keep("nouchg");
    assert!(
        matches!(refused, Err(Refusal::Unreadable { code: 1.. })),
        "{refused:?}"
    );
    assert_eq!(repo.names(""), ["a.txt"]);
    assert_eq!(repo.data("a.txt"), b"old");
    #[cfg(windows)]
    drop(keeper.unwrap());
}

/// A folder is swapped for a junction after the path was checked: what was opened then tells it.
#[cfg(windows)]
#[test]
fn a_file_opened_through_a_junction_is_not_in_its_place() {
    use histq_core::editable::is_in_place;

    let repo = Worktree::new("histq-editable-swapped");
    let outside = Worktree::new("histq-editable-swapped-outside");
    outside.file("a.txt", b"secret");
    repo.folder("src");
    repo.file("src/a.txt", b"x");
    folder_link(outside.root(), &repo.at("out"));
    folder_link(&repo.at("src"), &repo.at("in"));
    folder_link(repo.root(), &outside.at("repo"));

    let ask = |cwd: &str, path: &str| {
        let file = fs::File::open(repo.at(path)).unwrap();
        is_in_place(&file, cwd, path).unwrap()
    };
    let cwd = repo.root();
    assert_eq!(ask(cwd, "src/a.txt"), Some(true));
    assert_eq!(ask(cwd, "SRC/A.txt"), Some(true));
    assert_eq!(ask(cwd, "out/a.txt"), Some(false));
    assert_eq!(ask(cwd, "in/a.txt"), Some(false));

    // The user may keep the worktree itself behind one.
    let linked = outside.at("repo");
    assert_eq!(ask(&linked, "src/a.txt"), Some(true));
    assert_eq!(read(&linked, "src/a.txt", RULES, 10), Ok("x".into()));
    let saved = write(&linked, "src/a.txt", RULES, Codec::default(), None, "y");
    assert_eq!(saved, Ok(b"y".into()));
}

/// A rename would lose the attributes, and a plain path ends at 260 units.
#[cfg(windows)]
#[test]
fn a_save_on_windows_keeps_the_attributes_also_at_a_long_path() {
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};

    const HIDDEN: u32 = 2;

    let repo = Worktree::new("histq-editable-long");
    let folder = ["a-folder-with-quite-a-long-name"; 10].join("/");
    repo.folder(&folder);
    let path = format!("{folder}/a.txt");
    let mut options = fs::OpenOptions::new();
    options.write(true).create_new(true).attributes(HIDDEN);
    drop(options.open(repo.at(&path)).unwrap());

    assert_eq!(repo.write(&path, Some(b""), "new"), Ok(b"new".into()));
    assert_eq!(repo.data(&path), b"new");
    let attributes = fs::metadata(repo.at(&path)).unwrap().file_attributes();
    assert_eq!(attributes & HIDDEN, HIDDEN, "{attributes:#x}");
    assert_eq!(repo.names(&folder), ["a.txt"]);
}
