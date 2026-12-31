//! Remembers the drivers that the config of a folder names, so that a read there need not ask git again. The list
//! guards every read: with a new driver missing from it, a read would run a command of the repository. So EVERY DOUBT
//! IS A MISS.
//!
//! A miss lists the whole config with the file of each entry, asks git where the repository's files are, and keeps the
//! drivers with the signature of each file whose change could change the list:
//! - every file with an entry (each must exist: git just read it),
//! - the repository's config and `config.worktree`, `commondir`, and the root's `.git`: a folder by which one it is, as
//!   its times move with every lock file, else the file,
//! - the user's and the system's config as git names them for this environment, the `gitconfig` next to git's own
//!   programs (Apple's git has one), and the one of the system that git does not name; also those that are missing,
//! - the folders that a `.git` file and `commondir` name: git only tells where the links on the way lead,
//! - the target of every include, taken or not: `gitdir:` and `hasconfig:` conditions can only change with one of these
//!   files, the root or the git folder,
//! - what makes the git folder one, or git would take another repository further up: `HEAD`, whose content it checks,
//!   and the common folder's `objects` and `refs`, which must stay the same folders.
//!
//! The whole environment of the listing is part of the key: it holds every variable that chooses a config file (HOME,
//! XDG_CONFIG_HOME, GIT_CONFIG_GLOBAL, GIT_CONFIG_SYSTEM, GIT_CONFIG_NOSYSTEM) or is config itself (GIT_CONFIG_COUNT).
//! So is the git program as it looks.
//!
//! A hit looks at all these files again and runs nothing. Nothing is kept for a folder that is not the root of a
//! worktree, for files that `signature::look` is not certain of, for an include that names no certain file, for an
//! `onbranch:` condition (the branch can hang on any number of symbolic refs), for an entry of unknown origin, for a
//! git before 2.42, which cannot name its config files, and when a file, or a link that leads to one, changed less than
//! 2 s before the listing began.

use std::ffi::OsString;
use std::fs::File;
use std::io::Read;
use std::path::Path;
use std::sync::{Arc, Mutex, MutexGuard, PoisonError};
use std::time::{Duration, SystemTime};

use super::listings::{self, Drivers, Gits, ListingError, drivers, entry, read_drivers, records};
use super::signature::{Kind, Signature, is_null_device, look, look_at_program, real_path};
use crate::base::paths::{PathRules, is_absolute, key};
use crate::process::{CancelToken, GitCommand, GitError, run_together};

/// The least recently used one goes first.
const CAPACITY: usize = 32;
/// For a clock that was set back, and a file system that counts in whole seconds.
const MARGIN: Duration = Duration::from_secs(2);

const HOST: PathRules = PathRules::HOST;

type Env = Vec<(OsString, OsString)>;

/// Many reads use one at once. No lock is held while git runs or a file is looked at, so two misses in one folder both
/// ask git.
#[derive(Default)]
pub struct DriverCache(Mutex<State>);

#[derive(Default)]
struct State {
    /// In the order of their use.
    entries: Vec<(Key, Arc<Entry>)>,
    /// `None` for a git that cannot name them.
    config_files: Vec<(Caller, Option<Vec<String>>)>,
}

#[derive(Clone, PartialEq, Eq)]
struct Key {
    folder: String,
    caller: Caller,
}

/// What the names of the user's and the system's config depend on.
#[derive(Clone, PartialEq, Eq)]
struct Caller {
    git: Signature,
    env: Env,
}

struct Entry {
    root: String,
    drivers: Drivers,
    files: Vec<Watched>,
}

/// A file that must stay as it was.
struct Watched {
    path: String,
    signature: Signature,
}

impl Watched {
    fn is_unchanged(&self) -> bool {
        look(&self.path).as_ref() == Some(&self.signature)
    }
}

impl DriverCache {
    pub fn new() -> Self {
        Self::default()
    }

    /// `listings::read_drivers`, without a git when nothing changed.
    pub fn drivers(&self, gits: &mut Gits) -> Result<Drivers, ListingError> {
        let git = gits.command(&[]);
        let (Some(folder), Some(program)) = (git.cwd.to_str(), git.program.to_str()) else {
            return read_drivers(gits);
        };
        let Some(program) = look_at_program(program) else {
            return read_drivers(gits);
        };
        let key = Key {
            folder: folder.into(),
            caller: Caller {
                git: program,
                env: git.env,
            },
        };
        if let Some(entry) = self.entry(&key) {
            // A link to a folder keeps its name when it leads elsewhere.
            let is_unchanged = real_path(folder).as_ref() == Some(&entry.root)
                && entry.files.iter().all(Watched::is_unchanged);
            self.put_back(is_unchanged, &entry);
            if is_unchanged {
                return Ok(entry.drivers.clone());
            }
        }
        if matches!(self.config_files(&key.caller), Some(None)) {
            return read_drivers(gits);
        }
        self.list(key, gits)
    }

    /// Lists the drivers, and remembers them unless something is in doubt.
    fn list(&self, key: Key, gits: &mut Gits) -> Result<Drivers, ListingError> {
        let start = SystemTime::now();
        let root = real_path(&key.folder);
        let listing = gits.command(&["config", "-z", "--show-origin", "--list"]);
        let places = gits.command(&PLACES);
        let names = [
            gits.command(&["var", "GIT_CONFIG_SYSTEM"]),
            gits.command(&["var", "GIT_CONFIG_GLOBAL"]),
            gits.command(&["--exec-path"]),
        ];
        let (output, places, config_files) = run_together(
            gits.cancel,
            |cancel| listing.run(cancel),
            |cancel| {
                let output = or_doubt(places.run(cancel))?;
                Ok(output.and_then(|output| Places::read(&output.stdout)))
            },
            |cancel| self.name_config_files(&key.caller, names, cancel),
        )?;
        let entries = listed(&output.stdout)?;
        let keys: Vec<_> = entries.iter().map(|(_, record)| entry(record).0).collect();
        let drivers = drivers(&keys)?;
        if let (Some(root), Some(places), Some(config_files)) = (root, places, config_files)
            && is_same(&root, &places.root)
            && let Some(files) = watched(&entries, &places, &config_files, &key.caller.env, start)
            && real_path(&key.folder).as_ref() == Some(&root)
        {
            let entry = Entry {
                root,
                drivers: drivers.clone(),
                files,
            };
            self.store(key, entry);
        }
        Ok(drivers)
    }

    /// The files of `git var`, and the `gitconfig` next to git's own programs; `None` when they are not certain.
    fn name_config_files(
        &self,
        caller: &Caller,
        [mut system, user, programs]: [GitCommand; 3],
        cancel: &CancelToken,
    ) -> Result<Option<Vec<String>>, GitError> {
        if let Some(known) = self.config_files(caller) {
            return Ok(known);
        }
        // Git names no file then. One more to look at does no harm.
        system
            .env
            .retain(|(name, _)| !is_variable(name, "GIT_CONFIG_NOSYSTEM"));
        let answers = run_together(
            cancel,
            |cancel| system.run(cancel),
            |cancel| user.run(cancel),
            |cancel| programs.run(cancel),
        );
        let files = match answers {
            Ok((system, user, programs)) => {
                let files = config_files(&[system.stdout, user.stdout], &programs.stdout);
                if files.is_none() {
                    return Ok(None);
                }
                files
            }
            // The usage: this git does not know the variables, and never will.
            Err(GitError::Failed { exit_code: 129, .. }) => None,
            Err(error) => return or_doubt(Err(error)),
        };
        let mut state = self.state();
        if state.config_files.len() >= CAPACITY {
            state.config_files.clear();
        }
        state.config_files.push((caller.clone(), files.clone()));
        Ok(files)
    }

    fn state(&self) -> MutexGuard<'_, State> {
        self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }

    fn entry(&self, key: &Key) -> Option<Arc<Entry>> {
        let state = self.state();
        let found = state.entries.iter().find(|(other, _)| other == key);
        found.map(|(_, entry)| Arc::clone(entry))
    }

    fn config_files(&self, caller: &Caller) -> Option<Option<Vec<String>>> {
        let state = self.state();
        let found = state.config_files.iter().find(|(other, _)| other == caller);
        found.map(|(_, files)| files.clone())
    }

    /// Makes `entry` the last one used, or drops it, unless another read has already put a new one in its place.
    fn put_back(&self, is_unchanged: bool, entry: &Arc<Entry>) {
        let entries = &mut self.state().entries;
        let place = entries
            .iter()
            .position(|(_, other)| Arc::ptr_eq(other, entry));
        if let Some(place) = place {
            let entry = entries.remove(place);
            if is_unchanged {
                entries.push(entry);
            }
        }
    }

    fn store(&self, key: Key, entry: Entry) {
        let entries = &mut self.state().entries;
        entries.retain(|(other, _)| *other != key);
        if entries.len() >= CAPACITY {
            entries.remove(0);
        }
        entries.push((key, Arc::new(entry)));
    }
}

/// A git beside the listing that fails only leaves a doubt.
fn or_doubt<T>(result: Result<T, GitError>) -> Result<Option<T>, GitError> {
    match result {
        Ok(value) => Ok(Some(value)),
        Err(GitError::Cancelled) => Err(GitError::Cancelled),
        Err(_) => Ok(None),
    }
}

/// Windows compares the names of variables without their case.
pub(crate) fn is_variable(name: &OsString, wanted: &str) -> bool {
    name == wanted || (cfg!(windows) && name.eq_ignore_ascii_case(wanted))
}

pub(crate) fn variable<'a>(env: &'a [(OsString, OsString)], wanted: &str) -> Option<&'a str> {
    let (_, value) = env.iter().find(|(name, _)| is_variable(name, wanted))?;
    value.to_str()
}

// MARK: - What git says

/// The origin of an entry and its record.
type Listed<'a> = (&'a [u8], &'a [u8]);

fn listed(output: &[u8]) -> Result<Vec<Listed<'_>>, ListingError> {
    let records = records(output)?;
    let (pairs, rest) = records.as_chunks();
    if !rest.is_empty() {
        return Err(ListingError::Malformed);
    }
    let pairs = pairs.iter().map(|&[origin, record]| (origin, record));
    Ok(pairs.collect())
}

const PLACES: [&str; 10] = [
    "rev-parse",
    "--path-format=absolute",
    "--show-toplevel",
    "--show-prefix",
    "--absolute-git-dir",
    "--git-common-dir",
    "--git-path",
    "config",
    "--git-path",
    "config.worktree",
];

/// Where the files of a worktree are.
struct Places {
    root: String,
    git_folder: String,
    /// The one that all worktrees of the repository share.
    common_folder: String,
    config: String,
    worktree_config: String,
}

impl Places {
    /// `None` for a folder that is not the root of a worktree.
    fn read(output: &[u8]) -> Option<Self> {
        let lines = listings::lines(output).ok()?;
        let &[root, b"", git, common, config, worktree_config] = lines.as_slice() else {
            return None;
        };
        let path = |line| {
            let path = str::from_utf8(line).ok()?;
            is_absolute(path, HOST).then(|| with_slashes(path, HOST))
        };
        Some(Self {
            root: path(root)?,
            git_folder: path(git)?,
            common_folder: path(common)?,
            config: path(config)?,
            worktree_config: path(worktree_config)?,
        })
    }
}

fn config_files(named: &[Vec<u8>], programs: &[u8]) -> Option<Vec<String>> {
    let mut files = Vec::new();
    for output in named {
        for line in listings::lines(output).ok()? {
            let path = str::from_utf8(line).ok()?;
            // With a carriage return it is no path that git reads.
            if path.contains('\r') || !(is_absolute(path, HOST) || is_null_device(path, HOST)) {
                return None;
            }
            files.push(with_slashes(path, HOST));
        }
    }
    // They are in <prefix>/libexec/git-core, the file is <prefix>/share/git-core/gitconfig.
    let programs = real_path(&listings::line(programs).ok()?)?;
    let prefix = Path::new(&programs).parent()?.parent()?;
    let shared = prefix.join("share").join("git-core").join("gitconfig");
    files.push(with_slashes(shared.to_str()?, HOST));
    Some(files)
}

// MARK: - The files to watch

/// Every file whose change could change `entries`, as it looks now; `None` when something is in doubt.
fn watched(
    entries: &[Listed],
    places: &Places,
    config_files: &[String],
    env: &Env,
    start: SystemTime,
) -> Option<Vec<Watched>> {
    let home = variable(env, "HOME");
    // Git lists in the root, so that is where a relative path starts.
    let in_root = format!("{}/", places.root);
    let mut read: Vec<String> = Vec::new();
    let mut others = config_files.to_vec();
    others.extend(unnamed_config_file(env));
    others.push(places.config.clone());
    others.push(places.worktree_config.clone());
    // As git opens them: it names the files that links there lead to.
    let written_config = format!("{}/config", places.common_folder);
    others.push(written_config.clone());
    others.push(format!("{}/config.worktree", places.git_folder));
    let common_file = format!("{}/commondir", places.git_folder);
    others.push(common_file.clone());
    for &(origin, record) in entries {
        let holder = match origin {
            b"command line:" | b"standard input:" => None,
            _ if origin.starts_with(b"blob:") => None,
            _ => {
                let path = str::from_utf8(origin.strip_prefix(b"file:")?).ok()?;
                let path = include_target(path, Some(&in_root), None, HOST)?;
                if !read.iter().any(|other| is_same(other, &path)) {
                    read.push(path.clone());
                }
                Some(path)
            }
        };
        let (key, value) = entry(record);
        let key = key.to_ascii_lowercase();
        if key.starts_with(b"includeif.onbranch:") {
            return None;
        }
        if key == b"include.path" || (key.starts_with(b"includeif.") && key.ends_with(b".path")) {
            let value = str::from_utf8(value?).ok()?;
            others.push(include_target(value, holder.as_deref(), home, HOST)?);
        }
    }

    // Before any file in them: a `.git` file can name a folder on a server.
    for folder in [&places.root, &places.git_folder] {
        look(folder).filter(|found| found.kind == Kind::Folder)?;
    }
    let is_read = |path: &str| read.iter().any(|other| is_same(other, path));
    // Then the listing was made in another repository.
    let config = look(&places.config)?;
    let has_entries = config.kind == Kind::File && config.size > 0;
    if has_entries && !is_read(&places.config) && !is_read(&written_config) {
        return None;
    }
    // The listing may have read a file that changed meanwhile before or after that.
    let since = start.checked_sub(MARGIN)?;
    let settled = |path: &str| look(path).filter(|found| !found.is_newer_than(since));
    let mut files: Vec<Watched> = Vec::new();
    for path in read.iter().chain(&others) {
        if files.iter().any(|file| is_same(&file.path, path)) {
            continue;
        }
        let signature = settled(path).filter(|found| match found.kind {
            Kind::Missing => !is_read(path),
            Kind::File | Kind::NullDevice => true,
            Kind::Folder => false,
        })?;
        files.push(Watched {
            path: path.clone(),
            signature,
        });
    }

    let anchor = format!("{}/.git", places.root);
    if files.iter().any(|file| is_same(&file.path, &anchor)) {
        return None;
    }
    let (git, common) = (&places.git_folder, &places.common_folder);
    for (path, kinds) in [
        (anchor.clone(), &[Kind::File, Kind::Folder][..]),
        (format!("{git}/HEAD"), &[Kind::File]),
        (format!("{common}/objects"), &[Kind::Folder]),
        (format!("{common}/refs"), &[Kind::Folder]),
    ] {
        let signature = settled(&path).filter(|found| kinds.contains(&found.kind))?;
        files.push(Watched { path, signature });
    }
    // Their own signatures are from before, so a later change of the text is a difference.
    for (file, prefix) in [(anchor, "gitdir: "), (common_file, "")] {
        if look(&file)?.kind == Kind::File {
            let path = named_folder(&file, prefix)?;
            let signature = settled(&path).filter(|found| found.kind == Kind::Folder)?;
            files.push(Watched { path, signature });
        }
    }
    Some(files)
}

/// The folder that git reads in `file`, as it is written there.
pub(crate) fn named_folder(file: &str, prefix: &str) -> Option<String> {
    let text = String::from_utf8(read_small(file)?).ok()?;
    let path = text.strip_prefix(prefix)?.trim_end_matches(['\n', '\r']);
    include_target(path, Some(file), None, HOST)
}

/// The content of a file that a person or git writes; `None` for a larger one.
pub(crate) fn read_small(file: &str) -> Option<Vec<u8>> {
    read_up_to(16 << 20, file)
}

pub(crate) fn read_up_to(limit: u64, file: &str) -> Option<Vec<u8>> {
    let mut content = Vec::new();
    let file = File::open(file).ok()?;
    file.take(limit + 1).read_to_end(&mut content).ok()?;
    (content.len() as u64 <= limit).then_some(content)
}

/// The system's config that `git var` does not name. Git for Windows reads one more before its own.
fn unnamed_config_file(env: &Env) -> Option<String> {
    if HOST != PathRules::Windows {
        return Some("/etc/gitconfig".into());
    }
    let folder = variable(env, "ProgramData").filter(|folder| is_absolute(folder, HOST))?;
    Some(format!("{}/Git/config", with_slashes(folder, HOST)))
}

/// The file that the `path` of an include in the file `holder` names, as git opens it. `None` for `~user/`, for
/// `%(prefix)/`, for a relative one without a holder, and on Windows for one in the present drive or folder of git.
pub fn include_target(
    path: &str,
    holder: Option<&str>,
    home: Option<&str>,
    rules: PathRules,
) -> Option<String> {
    if let Some(rest) = path.strip_prefix("~/") {
        let home = home.filter(|home| is_absolute(home, rules))?;
        return Some(with_slashes(&format!("{home}/{rest}"), rules));
    }
    if is_absolute(path, rules) {
        return Some(with_slashes(path, rules));
    }
    let is_certain = !path.is_empty()
        && !path.starts_with('~')
        && !path.starts_with("%(")
        && (rules != PathRules::Windows || !(path.starts_with(['/', '\\']) || path.contains(':')));
    let holder = with_slashes(holder.filter(|_| is_certain)?, rules);
    let (folder, _) = holder.rsplit_once('/')?;
    Some(format!("{folder}/{}", with_slashes(path, rules)))
}

/// As git writes a path.
fn with_slashes(path: &str, rules: PathRules) -> String {
    if rules == PathRules::Windows {
        path.replace('\\', "/")
    } else {
        path.into()
    }
}

/// Exactly, but on Windows without the case and the kind of the separators.
fn is_same(one: &str, other: &str) -> bool {
    if HOST == PathRules::Windows {
        let [one, other] = [one, other].map(|path| key(&with_slashes(path, HOST), HOST));
        return one == other;
    }
    one == other
}
