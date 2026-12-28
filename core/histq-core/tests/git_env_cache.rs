//! When the drivers of a folder are listed again. The git is a real one, and each run of it is counted.

use std::cell::Cell;
use std::ffi::OsString;
use std::fs::{self, File};
use std::path::{Path, PathBuf};
use std::process::Command;
use std::rc::Rc;
use std::time::{Duration, SystemTime};
use std::{env, thread};

use histq_core::base::paths::PathRules;
use histq_core::git_env::cache::{DriverCache, include_target};
use histq_core::git_env::listings::Gits;
use histq_core::git_env::signature::{Entry, Kind, is_certain_name, look, reparse_target, resolve};
use histq_core::process::{CancelToken, GitCommand, StopMode};

const DRIVER: &str = "[filter \"new\"]\n\tclean = evil\n";

/// A folder of this test in the build folder: the one for temporary files may be on a volume that is not certain.
struct TempFolder(PathBuf);

impl TempFolder {
    fn new(name: &str) -> Self {
        let path = Path::new(env!("CARGO_TARGET_TMPDIR")).join(name);
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).unwrap();
        #[cfg(unix)]
        let path = path.canonicalize().unwrap();
        // The Mac's path in a cross build, which has no drive.
        #[cfg(windows)]
        let path = std::path::absolute(path).unwrap();
        Self(path)
    }

    /// Whether anything here can be remembered. Else a test says so and ends, but fails where that must be so: on
    /// Windows and in the Linux build VM.
    fn is_certain(&self) -> bool {
        let mut places = vec![self.0.to_str().unwrap()];
        if cfg!(unix) {
            places.push("/etc/gitconfig");
        }
        places.retain(|path| look(path).is_none());
        if places.is_empty() {
            return true;
        }
        let is_known_machine = cfg!(windows) || env::var_os("HISTQ_TEST_GIT").is_some();
        assert!(!is_known_machine, "in doubt: {places:?}");
        eprintln!("SKIPPED: {places:?} may not be on a local volume");
        false
    }
}

impl Drop for TempFolder {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

fn git_program() -> PathBuf {
    if cfg!(unix) {
        // The Linux build VM's own git is too old for Histq.
        return env::var_os("HISTQ_TEST_GIT").map_or_else(|| "/usr/bin/git".into(), PathBuf::from);
    }
    let path = env::var_os("PATH").unwrap();
    let mut gits = env::split_paths(&path).map(|folder| folder.join("git.exe"));
    gits.find(|git| git.is_file()).expect("git on the PATH")
}

/// A repository with a home of its own.
struct Repo {
    folder: PathBuf,
    env: Vec<(OsString, OsString)>,
}

impl Repo {
    /// `config` is added to that of the repository.
    fn new(folder: &TempFolder, name: &str, config: &str) -> Self {
        let all = folder.0.join(name);
        let home = all.join("home");
        fs::create_dir_all(home.join("xdg/git")).unwrap();
        fs::create_dir_all(all.join("repo")).unwrap();
        let mut env: Vec<(OsString, OsString)> = vec![
            ("GIT_CONFIG_SYSTEM".into(), all.join("system").into()),
            ("HOME".into(), home.clone().into()),
            ("XDG_CONFIG_HOME".into(), home.join("xdg").into()),
        ];
        for name in ["PATH", "SystemRoot"] {
            env.extend(env::var_os(name).map(|value| (name.into(), value)));
        }
        let repo = Self {
            folder: all.join("repo"),
            env,
        };
        repo.git(&["init", "-q", "-b", "main"]);
        repo.git(&["commit", "-q", "--allow-empty", "-m", "one"]);
        repo.append("repo/.git/config", config);
        repo
    }

    fn git(&self, args: &[&str]) {
        let user = ["-c", "user.name=Ada", "-c", "user.email=ada@histq.invalid"];
        let status = Command::new(git_program())
            .args(user)
            .args(args)
            .current_dir(&self.folder)
            .env_clear()
            .envs(self.env.iter().map(|(name, value)| (name, value)))
            .status();
        assert!(status.unwrap().success(), "{args:?}");
    }

    /// Reads the drivers again, when nothing changed: `git var` names the config files since 2.42, and an older git is
    /// asked every time.
    fn assert_remembered(&self, cache: &DriverCache, name: &str) {
        let version = Command::new(git_program()).arg("version").output();
        let version = String::from_utf8(version.unwrap().stdout).unwrap();
        let numbers = version.trim_start_matches("git version ").split('.');
        let numbers: Vec<u32> = numbers.map_while(|part| part.parse().ok()).collect();
        let (drivers, runs) = self.list(cache);
        assert!(drivers.is_empty(), "{name}: {drivers:?}");
        assert_eq!(runs == 0, numbers >= vec![2, 42], "{name}: {runs}");
    }

    /// A path next to the folders `repo` and `home`.
    fn path(&self, name: &str) -> PathBuf {
        self.folder.parent().unwrap().join(name)
    }

    fn append(&self, name: &str, text: &str) {
        let path = self.path(name);
        let old = fs::read_to_string(&path).unwrap_or_default();
        fs::write(path, old + text).unwrap();
    }

    /// The filter drivers, and how many gits ran for them.
    fn list(&self, cache: &DriverCache) -> (Vec<String>, usize) {
        let runs = Rc::new(Cell::new(0));
        let mut new = || {
            let mut git = GitCommand::new(git_program(), &self.folder, StopMode::KillTree);
            git.env.clone_from(&self.env);
            runs.set(runs.get() + 1);
            git
        };
        let cancel = &CancelToken::new();
        let gits = &mut Gits {
            new: &mut new,
            cancel,
        };
        let drivers = cache.drivers(gits).unwrap();
        // The first one is only asked for its folder and environment.
        (drivers.filter_drivers, runs.get() - 1)
    }
}

/// Files older than this can be remembered.
fn let_files_age() {
    thread::sleep(Duration::from_millis(2100));
}

#[test]
fn a_hit_runs_no_git_and_a_new_driver_is_a_miss() {
    let folder = TempFolder::new("histq-cache-hits");
    if !folder.is_certain() {
        return;
    }
    type Change = fn(&Repo);
    let cases: &[(&str, &str, Change)] = &[
        ("repository", "", |repo| {
            repo.append("repo/.git/config", DRIVER)
        }),
        ("user", "", |repo| repo.append("home/.gitconfig", DRIVER)),
        ("other-user-file", "", |repo| {
            repo.append("home/xdg/git/config", DRIVER);
        }),
        ("system", "", |repo| repo.append("system", DRIVER)),
        (
            "worktree",
            "[extensions]\n\tworktreeConfig = true\n",
            |repo| {
                repo.append("repo/.git/config.worktree", DRIVER);
            },
        ),
        ("include", "[include]\n\tpath = extra\n", |repo| {
            repo.append("repo/.git/extra", DRIVER);
        }),
        (
            "remote",
            "[includeIf \"hasconfig:remote.*.url:https://a.invalid/**\"]\n\tpath = ~/other\n",
            |repo| {
                repo.append(
                    "home/.gitconfig",
                    "[remote \"a\"]\n\turl = https://a.invalid/b\n",
                )
            },
        ),
        #[cfg(unix)]
        ("link", "[include]\n\tpath = link\n", |repo| {
            let link = repo.path("repo/.git/link");
            let _ = fs::remove_file(&link);
            std::os::unix::fs::symlink(repo.path("home/other"), link).unwrap();
        }),
    ];
    let repos: Vec<_> = cases
        .iter()
        .map(|(name, config, _)| {
            let repo = Repo::new(&folder, name, config);
            repo.append("home/other", DRIVER);
            repo
        })
        .collect();
    #[cfg(unix)]
    std::os::unix::fs::symlink("nothing", repos.last().unwrap().path("repo/.git/link")).unwrap();
    let_files_age();

    let cache = DriverCache::new();
    let names = cases.iter().map(|(name, ..)| name);
    for (name, repo) in names.zip(&repos) {
        let (drivers, runs) = repo.list(&cache);
        assert!(
            drivers.is_empty() && runs > 0,
            "{name}: {drivers:?}, {runs}"
        );
        repo.assert_remembered(&cache, name);
        // Neither is config.
        repo.append("repo/.git/index.lock", "");
        fs::remove_file(repo.path("repo/.git/index.lock")).unwrap();
        repo.append("repo/file", "");
        repo.assert_remembered(&cache, name);
    }
    for ((name, _, change), repo) in cases.iter().zip(&repos) {
        change(repo);
        let (drivers, runs) = repo.list(&cache);
        assert!(
            drivers == ["new"] && runs > 0,
            "{name}: {drivers:?}, {runs}"
        );
    }
}

/// Git leaves such a repository for the one around it.
#[test]
fn a_broken_head_gives_the_drivers_of_the_outer_repository() {
    let folder = TempFolder::new("histq-cache-head");
    if !folder.is_certain() {
        return;
    }
    let outer = Repo::new(&folder, "outer", DRIVER);
    outer.git(&["init", "-q", "-b", "main", "inner"]);
    let inner = Repo {
        folder: outer.folder.join("inner"),
        env: outer.env.clone(),
    };
    let_files_age();

    let cache = DriverCache::new();
    assert!(inner.list(&cache).0.is_empty());
    inner.assert_remembered(&cache, "inner");
    fs::write(inner.folder.join(".git/HEAD"), "garbage\n").unwrap();
    assert_eq!(inner.list(&cache).0, ["new"]);

    // Of a link git checks the text, which can change while the file it leads to stays.
    #[cfg(unix)]
    {
        fs::write(inner.folder.join(".git/HEAD"), "ref: refs/heads/main\n").unwrap();
        inner.git(&["commit", "-q", "--allow-empty", "-m", "one"]);
        let link = |target| {
            fs::remove_file(inner.folder.join(".git/HEAD")).unwrap();
            std::os::unix::fs::symlink(target, inner.folder.join(".git/HEAD")).unwrap();
        };
        link("refs/heads/main");
        let_files_age();
        assert!(inner.list(&cache).0.is_empty());
        link("./refs/heads/main");
        assert_eq!(inner.list(&cache).0, ["new"]);
    }
}

/// With a slash at its end it leads to a folder only, so git skips the file.
#[cfg(unix)]
#[test]
fn a_link_counts_with_its_text() {
    use std::os::unix::fs::symlink;

    let folder = TempFolder::new("histq-cache-link-text");
    if !folder.is_certain() {
        return;
    }
    let repo = Repo::new(&folder, "slash", "[include]\n\tpath = ../link\n");
    repo.append("repo/file", DRIVER);
    symlink("file/", repo.path("repo/link")).unwrap();
    let_files_age();

    let cache = DriverCache::new();
    assert!(repo.list(&cache).0.is_empty());
    repo.assert_remembered(&cache, "slash");
    fs::remove_file(repo.path("repo/link")).unwrap();
    symlink("file", repo.path("repo/link")).unwrap();
    assert_eq!(repo.list(&cache).0, ["new"]);
}

/// Git only tells where such a link leads.
#[cfg(unix)]
#[test]
fn a_link_that_a_git_file_names_counts() {
    use std::os::unix::fs::symlink;

    let folder = TempFolder::new("histq-cache-git-file");
    if !folder.is_certain() {
        return;
    }
    let calm = Repo::new(&folder, "calm", "");
    let evil = Repo::new(&folder, "evil", DRIVER);
    calm.git(&["worktree", "add", "-q", "../linked"]);
    let [plain, linked] = ["plain", "linked"].map(|name| Repo {
        folder: calm.path(name),
        env: calm.env.clone(),
    });
    fs::create_dir(&plain.folder).unwrap();
    fs::write(plain.folder.join(".git"), "gitdir: link\n").unwrap();
    let private = calm.path("repo/.git/worktrees/linked");
    fs::write(private.join("commondir"), "link\n").unwrap();
    let links = [&plain.folder, &private].map(|folder| folder.join("link"));
    for link in &links {
        symlink(calm.path("repo/.git"), link).unwrap();
    }
    let_files_age();

    let cache = DriverCache::new();
    for (repo, link) in [&plain, &linked].into_iter().zip(&links) {
        assert!(repo.list(&cache).0.is_empty(), "{link:?}");
        repo.assert_remembered(&cache, "link");
        fs::remove_file(link).unwrap();
        symlink(evil.path("repo/.git"), link).unwrap();
        assert_eq!(repo.list(&cache).0, ["new"], "{link:?}");
    }
}

/// Git names the file that such a link leads to, not the links.
#[cfg(unix)]
#[test]
fn a_config_that_is_a_link_counts_with_its_links() {
    use std::os::unix::fs::symlink;

    let folder = TempFolder::new("histq-cache-config-link");
    if !folder.is_certain() {
        return;
    }
    let repos = [
        ("config", ""),
        ("config.worktree", "[extensions]\n\tworktreeConfig = true\n"),
    ]
    .map(|(name, config)| {
        let repo = Repo::new(&folder, name, config);
        repo.append("repo/evil", DRIVER);
        repo.append("repo/calm", "[a]\n\tb = c\n");
        let file = repo.path("repo/.git").join(name);
        let _ = fs::remove_file(&file);
        symlink("../link", file).unwrap();
        symlink("calm", repo.path("repo/link")).unwrap();
        (name, repo)
    });
    let_files_age();

    let cache = DriverCache::new();
    for (name, repo) in &repos {
        assert!(repo.list(&cache).0.is_empty(), "{name}");
        repo.assert_remembered(&cache, name);
        fs::remove_file(repo.path("repo/link")).unwrap();
        symlink("evil", repo.path("repo/link")).unwrap();
        // `evil` is old enough, but the link may have changed while git listed.
        for _ in 0..2 {
            let (drivers, runs) = repo.list(&cache);
            assert!(
                drivers == ["new"] && runs > 0,
                "{name}: {drivers:?}, {runs}"
            );
        }
    }
}

#[test]
fn what_is_in_doubt_is_listed_every_time() {
    let folder = TempFolder::new("histq-cache-doubts");
    if !folder.is_certain() {
        return;
    }
    let mut configs = vec![
        ("next-to-git", "[include]\n\tpath = %(prefix)/x\n"),
        // The branch can hang on other files than `HEAD`.
        ("branch", "[includeIf \"onbranch:a\"]\n\tpath = x\n"),
        ("fresh", ""),
    ];
    if cfg!(unix) {
        configs.push(("other-home", "[include]\n\tpath = ~nobody/x\n"));
    }
    // A file system that is not on the list.
    if cfg!(target_os = "linux") {
        configs.push(("volume", "[include]\n\tpath = /proc/sys/kernel/ostype\n"));
        // The folder of this process, not of git.
        configs.push(("cwd", "[include]\n\tpath = /proc/self/cwd/extra\n"));
        for path in ["/proc/sys/kernel/ostype", "/proc/self/cwd/extra"] {
            assert_eq!(look(path), None, "{path}");
        }
    }
    let configs = configs.into_iter();
    let repos: Vec<_> = configs
        .map(|(name, config)| (name, Repo::new(&folder, name, config)))
        .collect();
    let_files_age();

    let (_, fresh) = repos.iter().find(|(name, _)| *name == "fresh").unwrap();
    let config = File::options()
        .write(true)
        .open(fresh.path("repo/.git/config"));
    let soon = SystemTime::now() + Duration::from_secs(3600);
    config.unwrap().set_modified(soon).unwrap();
    let cache = DriverCache::new();
    for (name, repo) in &repos {
        for _ in 0..2 {
            assert!(repo.list(&cache).1 > 0, "{name}");
        }
    }
}

#[test]
fn an_include_names_the_file_that_git_opens() {
    let (posix, windows) = (PathRules::Posix, PathRules::Windows);
    let cases = [
        (posix, "/a/b", Some("/a/b")),
        (posix, "~/b", Some("/home/ada/b")),
        (posix, "b/../c", Some("/repo/.git/b/../c")),
        (posix, r"C:\b", Some(r"/repo/.git/C:\b")),
        (posix, "", None),
        (posix, "~ada/b", None),
        (posix, "%(prefix)/b", None),
        (windows, r"C:\a\b", Some("C:/a/b")),
        (windows, r"a\b", Some("D:/repo/.git/a/b")),
        (windows, "~/b", Some("C:/Users/Ada/b")),
        (windows, r"\\server\a", Some("//server/a")),
        (windows, r"\a", None),
        (windows, "/a", None),
        (windows, "C:a", None),
    ];
    for (rules, path, expected) in cases {
        let (holder, home) = match rules {
            PathRules::Windows => ("D:/repo/.git/config", r"C:\Users\Ada"),
            _ => ("/repo/.git/config", "/home/ada"),
        };
        let target = include_target(path, Some(holder), Some(home), rules);
        assert_eq!(target.as_deref(), expected, "{path}");
    }
    assert_eq!(include_target("b", None, Some("/home/ada"), posix), None);
    assert_eq!(include_target("~/b", None, Some("ada"), posix), None);
}

// MARK: - Links

/// The raw data of a reparse point: a symlink with its flags, else a junction.
fn reparse_data(target: &str, symlink: Option<u32>) -> Vec<u8> {
    let name: Vec<_> = target.encode_utf16().flat_map(u16::to_le_bytes).collect();
    let length = name.len() as u16;
    // The name that programs show stays empty. Both end with a NUL, which their lengths leave out.
    let mut data: Vec<_> = [0, length, length + 2, 0]
        .iter()
        .flat_map(|part: &u16| part.to_le_bytes())
        .collect();
    if let Some(flags) = symlink {
        data.extend(flags.to_le_bytes());
    }
    data.extend(name);
    data.extend([0; 4]);
    let tag: u32 = if symlink.is_some() {
        0xA000_000C
    } else {
        0xA000_0003
    };
    let header = [tag.to_le_bytes(), (data.len() as u32).to_le_bytes()].concat();
    [header, data].concat()
}

#[test]
fn a_reparse_point_leads_only_to_a_place_on_a_drive() {
    let link = |target: &str| Entry::Link(target.into());
    let junction = |target| reparse_target(&reparse_data(target, None));
    let absolute = |target| reparse_target(&reparse_data(target, Some(0)));
    let relative = |target| reparse_target(&reparse_data(target, Some(1)));
    assert_eq!(junction(r"\??\C:\a b"), link(r"C:\a b"));
    assert_eq!(absolute(r"\??\d:\a"), link(r"d:\a"));
    assert_eq!(relative(r"..\a"), link(r"..\a"));
    for target in [
        "",
        r"C:\a",
        r"\??\C:",
        r"\??\UNC\server\share",
        r"\??\Global\UNC\server\share",
        r"\??\Volume{1}\",
        r"\Device\Mup\server\share",
        "\\??\\C:\\a\0b",
        r"..\a",
    ] {
        assert_eq!(junction(target), Entry::InDoubt, "{target:?}");
        assert_eq!(absolute(target), Entry::InDoubt, "{target:?}");
    }
    for target in ["", r"\a", "/a", r"\\server\share", r"C:\a", "a:b"] {
        assert_eq!(relative(target), Entry::InDoubt, "{target:?}");
    }

    let whole = reparse_data(r"\??\C:\a", None);
    for length in 0..whole.len() {
        assert_eq!(reparse_target(&whole[..length]), Entry::InDoubt, "{length}");
    }
    // Of a cloud drive, deduplicated, compressed, a link of the Linux on Windows, and a tag of nobody.
    let tags: [(u32, _); 5] = [
        (0x9000_701A, Entry::Plain),
        (0x8000_0013, Entry::Plain),
        (0x8000_0017, Entry::Plain),
        (0xA000_001D, Entry::InDoubt),
        (0x0000_1234, Entry::InDoubt),
    ];
    for (tag, expected) in tags {
        let data = [&tag.to_le_bytes(), &whole[4..]].concat();
        assert_eq!(reparse_target(&data), expected, "{tag:x}");
    }
}

#[test]
fn a_name_that_windows_reads_as_another_one_is_in_doubt() {
    for name in [
        "a.", "a ", "...", "a:b", "C:", "nul", "Con.txt", "COM0", "lpt0.x",
    ] {
        assert!(!is_certain_name(name, PathRules::Windows), "{name}");
        assert!(is_certain_name(name, PathRules::Posix), "{name}");
    }
    assert!(is_certain_name(".gitconfig", PathRules::Windows));
}

#[cfg(unix)]
#[test]
fn a_path_goes_through_every_link() {
    use std::os::unix::fs::symlink;

    let folder = TempFolder::new("histq-cache-links");
    let at = |name: &str| folder.0.join(name).to_str().unwrap().to_owned();
    fs::create_dir_all(at("far/inner")).unwrap();
    fs::write(at("far/file"), "").unwrap();
    fs::write(at("far/inner/file"), "").unwrap();
    if !folder.is_certain() {
        return;
    }
    for (target, link) in [
        ("far/inner", "link"),
        (at("far").as_str(), "absolute"),
        ("loop", "loop"),
        ("gone/file", "dangling"),
    ] {
        symlink(target, at(link)).unwrap();
    }
    for (path, expected) in [
        ("link/file", Some(("far/inner/file", false))),
        // Not `file`: the system goes to the target first.
        ("link/../file", Some(("far/file", false))),
        ("absolute/./inner//file", Some(("far/inner/file", false))),
        ("dangling", Some(("gone/file", true))),
        ("far/file/x", Some(("far/file/x", true))),
        ("far/file/../file", None),
        ("gone/../far/file", None),
        ("loop", None),
    ] {
        let expected = expected.map(|(path, is_missing)| (at(path), is_missing));
        assert_eq!(resolve(&at(path)), expected, "{path}");
    }

    let before = look(&at("link")).unwrap();
    assert_eq!(before.kind, Kind::Folder);
    fs::remove_file(at("link")).unwrap();
    symlink("far", at("link")).unwrap();
    assert_ne!(look(&at("link")).unwrap(), before);
    assert_eq!(look("/dev/null").unwrap().kind, Kind::NullDevice);
    assert_eq!(look("/dev/zero"), None);
}

/// `/.vol/<volume>` is not there, but `/.vol/<volume>/<inode>` is.
#[cfg(target_vendor = "apple")]
#[test]
fn a_file_that_appears_behind_a_hidden_folder_is_in_doubt() {
    use std::os::unix::fs::MetadataExt;

    let folder = TempFolder::new("histq-cache-hidden");
    if !folder.is_certain() {
        return;
    }
    let found = folder.0.metadata().unwrap();
    let path = format!("/.vol/{}/{}/file", found.dev(), found.ino());
    assert_eq!(look(&path).unwrap().kind, Kind::Missing);
    fs::write(folder.0.join("file"), "").unwrap();
    assert!(Path::new(&path).exists());
    assert_eq!(look(&path), None);
}

#[cfg(windows)]
#[test]
fn a_link_is_followed_only_on_local_drives() {
    use std::os::windows::fs::{OpenOptionsExt, symlink_dir};
    use std::os::windows::io::AsRawHandle;
    use std::ptr::null_mut;

    use windows_sys::Win32::Storage::FileSystem::{
        FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
    };
    use windows_sys::Win32::System::IO::DeviceIoControl;

    let folder = TempFolder::new("histq-cache-links");
    let at = |name: &str| folder.0.join(name).to_str().unwrap().to_owned();
    let make = |name: &str, data: &[u8]| {
        const FSCTL_SET_REPARSE_POINT: u32 = 0x0009_00A4;
        fs::create_dir(at(name)).unwrap();
        let link = File::options()
            .write(true)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS)
            .open(at(name))
            .unwrap();
        let mut length = 0;
        // SAFETY: the handle is open, `data` is valid for its length, and `length` has room for the answer.
        let result = unsafe {
            DeviceIoControl(
                link.as_raw_handle(),
                FSCTL_SET_REPARSE_POINT,
                data.as_ptr().cast(),
                data.len() as u32,
                null_mut(),
                0,
                &raw mut length,
                null_mut(),
            )
        };
        assert_ne!(result, 0, "{name}: {}", std::io::Error::last_os_error());
    };
    fs::create_dir_all(at("far")).unwrap();
    fs::write(at("far/file"), "").unwrap();
    make(
        "junction",
        &reparse_data(&format!(r"\??\{}", at("far")), None),
    );
    make("share", &reparse_data(r"\??\UNC\localhost\c$", None));
    // A tag that is not Microsoft's has a GUID.
    let unknown = [&0x0000_1234_u32.to_le_bytes()[..], &[0; 4], &[7; 16]].concat();
    make("unknown", &unknown);

    assert_eq!(
        resolve(&at("junction/file")),
        Some((at(r"far\file"), false))
    );
    assert_eq!(resolve(&at("junction/gone")), Some((at(r"far\gone"), true)));
    assert_eq!(
        look(&at("junction/file")).unwrap().path,
        look(&at("far/file")).unwrap().path
    );
    for path in ["share", "share/file", "unknown", "unknown/file"].map(at) {
        assert_eq!(look(&path), None, "{path}");
    }
    for path in [
        r"\\localhost\c$\Windows",
        r"\\?\C:\Windows",
        r"\\.\NUL",
        r"C:\Windows\nul",
        "C:Windows",
    ] {
        assert_eq!(look(path), None, "{path}");
    }
    assert_eq!(look("nul").unwrap().kind, Kind::NullDevice);

    // Windows lets only some users make one.
    if let Err(error) = symlink_dir("far", at("symlink")) {
        eprintln!("SKIPPED: no symlink here: {error}");
        return;
    }
    assert_eq!(resolve(&at("symlink/file")), Some((at(r"far\file"), false)));
    symlink_dir(r"\\localhost\c$", at("symlink-share")).unwrap();
    assert_eq!(look(&at("symlink-share/Windows")), None);
}
