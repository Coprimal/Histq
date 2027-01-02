//! A repository with its undo journal, and all that an operation can change in it.

#![allow(dead_code, reason = "each test file uses only a part")]

use std::cell::{Cell, RefCell};
use std::collections::BTreeMap;
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::{env, fs, process};

use histq_core::base::paths::PathRules;
use histq_core::git_env::listings::Gits;
use histq_core::git_env::{Access, Platform, Variables, build};
use histq_core::ops::journal::file::{Limits, load};
use histq_core::ops::journal::record::{Plan, Scope};
use histq_core::ops::journal::stash::{begin_apply, begin_save, finish_apply, finish_save};
use histq_core::ops::journal::{Entry, Kind, Mode, State};
use histq_core::ops::network::Network;
use histq_core::ops::{OpsError, Repo, Rules};
use histq_core::process::{CancelToken, FinishedHook, GitCommand, GitError, StopMode};
use histq_core::read::submodules::Links;
use histq_core::toolchain::GitVersion;

pub const RULES: Rules = Rules {
    path: PathRules::HOST,
    links: Links::Inside,
    directory_renames: true,
    autostash_config: true,
    listed_remotes: false,
    protocol_from_user: true,
};

/// A repository on `main`, its journal beside it. Both are removed at the end.
pub struct Fixture {
    pub folder: PathBuf,
    /// Where git runs.
    pub repo: PathBuf,
    pub program: PathBuf,
    /// The git that also runs after a cancel, when it is another one.
    pub late_program: Option<PathBuf>,
    /// What happens once the next one of these has ended.
    pub after_late: RefCell<Option<FinishedHook>>,
    pub limits: Limits,
    pub rules: Rules,
    pub cancel: CancelToken,
    /// The cancel comes with the first git that it does not stop.
    pub cancels_late: bool,
    /// The gits that were made to run after a cancel.
    pub late_gits: Cell<usize>,
}

impl Drop for Fixture {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.folder);
    }
}

/// The git on the PATH on Windows.
pub fn git_program() -> PathBuf {
    if cfg!(unix) {
        // The Linux build VM's own git is too old for Histq.
        return env::var_os("HISTQ_TEST_GIT").map_or_else(|| "/usr/bin/git".into(), PathBuf::from);
    }
    let path = env::var_os("PATH").unwrap();
    let mut gits = env::split_paths(&path).map(|folder| folder.join("git.exe"));
    gits.find(|git| git.is_file()).expect("git on the PATH")
}

/// Whether the git of the tests is older than 2.`minor`, and so cannot do what a test needs.
pub fn git_is_before(minor: i32) -> bool {
    let output = process::Command::new(git_program())
        .arg("--version")
        .output();
    let output = String::from_utf8(output.unwrap().stdout).unwrap();
    let version = GitVersion::parse(&output).expect("a version of git");
    (version.major, version.minor) < (2, minor)
}

impl Fixture {
    pub fn new(name: &str) -> Self {
        // Tests that run at once may use the same name.
        static COUNT: AtomicUsize = AtomicUsize::new(0);
        let number = COUNT.fetch_add(1, Ordering::Relaxed);
        let folder = env::temp_dir().join(format!("histq-ops-{name}-{}-{number}", process::id()));
        let _ = fs::remove_dir_all(&folder);
        fs::create_dir_all(folder.join("repo")).unwrap();
        let fixture = Self {
            repo: folder.join("repo"),
            folder,
            program: git_program(),
            late_program: None,
            after_late: RefCell::new(None),
            limits: Limits {
                file: None,
                entry: None,
                content_paths: None,
                entries: 50,
            },
            rules: RULES,
            cancel: CancelToken::new(),
            cancels_late: false,
            late_gits: Cell::new(0),
        };
        fixture.run(&["init", "-q", "-b", "main"]);
        fixture.run(&["config", "core.autocrlf", "false"]);
        fixture
    }

    /// `other` and `main` each change what `Add` has in `file`, and `other` is checked out by nobody.
    pub fn with_conflict(name: &str) -> Self {
        let fixture = Self::new(name);
        fixture.commit("file", "base\n", "Add");
        fixture.run(&["checkout", "-q", "-b", "other"]);
        fixture.commit("file", "other\n", "Other");
        fixture.run(&["checkout", "-q", "main"]);
        fixture.commit("file", "main\n", "Main");
        fixture
    }

    /// Git without a config of the user or the system.
    pub fn git(&self) -> GitCommand {
        let mut variables: Vec<(OsString, OsString)> = [
            ("GIT_CONFIG_GLOBAL", "/dev/null"),
            ("GIT_CONFIG_NOSYSTEM", "1"),
            ("GIT_TERMINAL_PROMPT", "0"),
            ("GIT_EDITOR", "true"),
            ("TZ", "UTC"),
            ("LC_ALL", "C"),
            ("GIT_AUTHOR_NAME", "Ada"),
            ("GIT_AUTHOR_EMAIL", "ada@histq.invalid"),
            ("GIT_COMMITTER_NAME", "Ada"),
            ("GIT_COMMITTER_EMAIL", "ada@histq.invalid"),
        ]
        .map(|(name, value)| (name.into(), value.into()))
        .into();
        variables.push(("HOME".into(), self.folder.clone().into()));
        if cfg!(windows) {
            let own = ["PATH", "SystemRoot"];
            variables.extend(own.map(|name| (name.into(), env::var_os(name).unwrap())));
        } else {
            variables.push(("PATH".into(), "/usr/bin:/bin:/usr/sbin:/sbin".into()));
        }
        let mut git = GitCommand::new(git_program(), &self.repo, StopMode::KillTree);
        git.env = variables;
        git
    }

    fn result(&self, args: &[&str]) -> Result<String, GitError> {
        let mut git = self.git();
        git.args = args.iter().map(Into::into).collect();
        let output = git.run(&CancelToken::new())?;
        Ok(String::from_utf8(output.stdout).unwrap().trim_end().into())
    }

    /// `None` when git fails.
    pub fn try_run(&self, args: &[&str]) -> Option<String> {
        self.result(args).ok()
    }

    pub fn run(&self, args: &[&str]) -> String {
        self.result(args)
            .unwrap_or_else(|error| panic!("git {args:?} failed: {error:?}"))
    }

    pub fn write(&self, path: &str, text: &str) {
        fs::write(self.repo.join(path), text).unwrap();
    }

    /// Gives the hash.
    pub fn commit(&self, path: &str, text: &str, message: &str) -> String {
        self.write(path, text);
        self.run(&["add", "-A"]);
        self.run(&["commit", "-q", "-m", message]);
        self.run(&["rev-parse", "HEAD"])
    }

    pub fn journal(&self) -> PathBuf {
        self.folder.join("undo.json")
    }

    pub fn state(&self) -> State {
        load(&self.journal(), self.limits).unwrap()
    }

    pub fn kinds(&self) -> Vec<Kind> {
        self.state().undo.iter().map(|entry| entry.kind).collect()
    }

    pub fn last(&self) -> Entry {
        self.state().undo.pop().unwrap()
    }

    pub fn with<T>(&self, work: impl FnOnce(&mut Repo) -> T) -> T {
        self.with_prepared(&mut |_| (), work)
    }

    /// With a hook or a time limit in the gits that a cancel stops.
    pub fn with_prepared<T>(
        &self,
        prepare: &mut dyn FnMut(&mut GitCommand),
        work: impl FnOnce(&mut Repo) -> T,
    ) -> T {
        let mut new = || {
            let mut git = self.git();
            git.program.clone_from(&self.program);
            prepare(&mut git);
            git
        };
        let mut new_late = || {
            self.late_gits.set(self.late_gits.get() + 1);
            if self.cancels_late {
                self.cancel.cancel();
            }
            let mut git = self.git();
            git.program
                .clone_from(self.late_program.as_ref().unwrap_or(&self.program));
            git.on_finished = self.after_late.take();
            git
        };
        work(&mut Repo {
            gits: Gits {
                new: &mut new,
                cancel: &self.cancel,
            },
            uncancelled: Gits {
                new: &mut new_late,
                cancel: &CancelToken::new(),
            },
            folder: self.repo.to_str().unwrap(),
            journal: Some(&self.journal()),
            limits: self.limits,
            rules: self.rules,
        })
    }

    pub fn save_stash(&self) {
        self.with(|repo| {
            let start = begin_save(repo).unwrap();
            self.run(&["stash", "push", "-q", "-u", "-m", "wip \"1\""]);
            finish_save(repo, start);
        });
    }

    /// Whether it was recorded.
    pub fn apply_stash(&self, verb: &str) -> bool {
        let hash = self.run(&["rev-parse", "stash@{0}"]);
        self.with(|repo| {
            let start = begin_apply(repo, &hash).unwrap();
            self.run(&["stash", verb, "-q"]);
            finish_apply(repo, start, verb == "pop")
        })
    }

    pub fn everything(&self) -> Everything {
        let refs = self.run(&["for-each-ref", "--format=%(refname) %(objectname)"]);
        let refs = refs.lines().filter(|line| !line.starts_with("refs/stash "));
        let config = self.try_run(&["config", "--get-regexp", r"^branch\."]);
        let mut config: Vec<_> = config.iter().flat_map(|text| text.lines()).collect();
        config.sort_unstable();
        let mut files = BTreeMap::new();
        read_files(&self.repo, "", &mut files);
        Everything {
            // Only the name on a branch without a commit.
            head: (self.try_run(&["rev-parse", "HEAD", "--symbolic-full-name", "HEAD"]))
                .unwrap_or_else(|| self.run(&["symbolic-ref", "HEAD"])),
            refs: refs.map(Into::into).collect(),
            config: config.into_iter().map(Into::into).collect(),
            index: self.run(&["ls-files", "-s"]),
            stashes: self.run(&["stash", "list", "--format=%H %gs"]),
            files,
        }
    }
}

/// All that an undo brings back.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Everything {
    pub head: String,
    pub refs: Vec<String>,
    /// Of the branches, with their upstreams.
    pub config: Vec<String>,
    /// Entry by entry: an index with conflicts has no tree.
    pub index: String,
    /// With hashes and messages.
    pub stashes: String,
    /// As they are on the disk: the mode, and the bytes or the target of a link.
    pub files: BTreeMap<String, (u32, Vec<u8>)>,
}

pub fn read_files(folder: &Path, prefix: &str, files: &mut BTreeMap<String, (u32, Vec<u8>)>) {
    for entry in fs::read_dir(folder).unwrap() {
        let entry = entry.unwrap();
        let name = entry.file_name().into_string().unwrap();
        let path = format!("{prefix}{name}");
        let kind = entry.file_type().unwrap();
        if kind.is_dir() {
            if path != ".git" {
                read_files(&entry.path(), &format!("{path}/"), files);
            }
        } else if kind.is_symlink() {
            let target = fs::read_link(entry.path()).unwrap();
            files.insert(path, (0, target.into_os_string().into_encoded_bytes()));
        } else {
            let bytes = fs::read(entry.path()).unwrap();
            files.insert(path, (mode(&entry.path()), bytes));
        }
    }
}

#[cfg(unix)]
fn mode(file: &Path) -> u32 {
    use std::os::unix::fs::MetadataExt;

    fs::metadata(file).unwrap().mode() & 0o777
}

#[cfg(windows)]
fn mode(_file: &Path) -> u32 {
    1
}

pub fn plan(kind: Kind, title: &str, mode: Mode) -> Plan<'_> {
    Plan {
        kind,
        title,
        mode,
        refs: &[],
        discards: None,
        completes: false,
    }
}

pub fn continuing() -> Plan<'static> {
    Plan {
        completes: true,
        ..plan(Kind::Merge, "Continue", Mode::Carry)
    }
}

pub fn discard(scope: Scope) -> Plan<'static> {
    Plan {
        discards: Some(scope),
        ..plan(Kind::Discard, "Discard", Mode::Discard)
    }
}

pub fn whole_worktree() -> Scope {
    Scope {
        untracked: Some(vec![".".into()]),
        is_whole_worktree: true,
        ..Scope::default()
    }
}

#[cfg(unix)]
pub fn link_folder(target: &Path, link: &Path) {
    std::os::unix::fs::symlink(target, link).unwrap();
}

/// A junction, which every user can make.
#[cfg(windows)]
pub fn link_folder(target: &Path, link: &Path) {
    let made = process::Command::new("cmd")
        .args(["/C", "mklink", "/J"])
        // It takes a `/` for the start of an option.
        .args([link, target].map(|path| path.to_str().unwrap().replace('/', "\\")))
        .output();
    assert!(made.unwrap().status.success(), "{link:?}");
}

/// The absolute `path` by its second, short names ("RUNNER~1"). `None`, and a line that says so, when its volume has none.
#[cfg(windows)]
pub fn short_path(path: &Path) -> Option<PathBuf> {
    use windows_sys::Win32::Storage::FileSystem::GetShortPathNameW;

    let long = fs::canonicalize(path).unwrap();
    let long = long.to_str().unwrap().trim_start_matches(r"\\?\");
    let text: Vec<_> = long.encode_utf16().chain([0]).collect();
    let mut short = [0; 1024];
    // SAFETY: the path ends with a NUL, and `short` has room for the length given.
    let length = unsafe { GetShortPathNameW(text.as_ptr(), short.as_mut_ptr(), 1024) };
    assert!((1..1024).contains(&length), "{long}");
    let short = String::from_utf16(&short[..length as usize]).unwrap();
    if short == long {
        eprintln!("SKIPPED: the volume of {long} has no short names");
        return None;
    }
    Some(short.into())
}

/// What a host sends for `fixture`, without an account.
pub fn network(fixture: &Fixture) -> Network {
    let variables = fixture.git().env.into_iter();
    let text = |text: std::ffi::OsString| text.into_string().unwrap();
    let mut base: Variables = variables
        .map(|(name, value)| (text(name), text(value)))
        .collect();
    // Clears also the helper that Apple's git has in a config of its own: no test may ask the keychain.
    for (name, value) in [
        ("GIT_CONFIG_COUNT", "1"),
        ("GIT_CONFIG_KEY_0", "credential.helper"),
        ("GIT_CONFIG_VALUE_0", ""),
    ] {
        base.insert(name.into(), value.into());
    }
    let platform = Platform {
        hooks_off: if cfg!(windows) { "NUL" } else { "/dev/null" }.into(),
        ssh_program: "ssh".into(),
        ask_pass: Some("/usr/bin/false".into()),
        unc_rules: PathRules::HOST,
        path_rules: PathRules::HOST,
        ignore_env_case: cfg!(windows),
        clone_protocols: None,
        root_folder: if cfg!(windows) { r"C:\" } else { "/" }.into(),
        git_folder: None,
    };
    let mut network = Network {
        env: Variables::new(),
        base,
        profile: None,
        credentials: Vec::new(),
        platform,
        timeout_ms: 600_000,
        hooks_folder: Some(text(fixture.folder.join("hooks").into())),
    };
    use_base(&mut network);
    network
}

/// Makes the environment without a token new, after a change of the base.
pub fn use_base(network: &mut Network) {
    let base = network.base.clone();
    let built = build(None, base, &Access::Write, &[], &network.platform);
    network.env = built.ok().unwrap().env;
}

/// Runs `gits` as the body of an operation, up to the first one that fails.
pub fn run_all(repo: &mut Repo, gits: &[&[&str]]) -> Result<(), OpsError> {
    for args in gits {
        let mut git = (repo.gits.new)();
        git.args = args.iter().map(Into::into).collect();
        git.run(repo.gits.cancel)?;
    }
    Ok(())
}

/// Whether git ended by itself with a code that is not 0.
pub fn has_failed<T>(result: &Result<T, OpsError>) -> bool {
    matches!(result, Err(OpsError::Git(GitError::Failed { .. })))
}
