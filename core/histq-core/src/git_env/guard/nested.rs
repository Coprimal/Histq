//! The repositories nested in a worktree: submodules, and any other folder with a `.git`.
//!
//! Git opens them for most commands: `status` looks into each, `commit` and `fetch` read their `HEAD`. It also opens
//! the git folder of a submodule without a checkout (`.git/modules`).
//!
//! To find them, the first check goes through every folder of the worktree, also the ignored ones: `stash -u` and
//! `clean` go there. While a watcher reports what changes, the later ones look only at what it reported. The ones found
//! are checked again every time, because no watcher reports what changes in a git folder.
//!
//! Two more places can hold what git opens. The config of a submodule may name a worktree that this walk does not
//! reach, as one in a `.git`: that one is searched each time. And some commands start a git in another repository: in
//! the worktree that `worktree remove` removes, and in those of the alternates.
//!
//! NO LINK IS FOLLOWED, also no junction, which git takes for a plain folder. Git makes none, so the user or their
//! tools did, and what it leads to is their own. Package managers make thousands, and some lead back up.

use std::cell::OnceCell;
use std::collections::{BTreeSet, HashSet};
use std::fs;
use std::io::ErrorKind;
use std::mem;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Condvar, Mutex, OnceLock, PoisonError};
use std::thread;

use super::commands::{Contact, Remotes};
use super::index::{self, Passed};
use super::repository::{Check, joined, server_of, trimmed};
use super::{HOST, RULES, key, refused};
use crate::base::paths::{
    self, PathRules, is_absolute, is_dot_git, is_separator, is_unc_or_device,
};
use crate::git_env::signature::{
    EntryKind, Kind, connected_shares, disk_path, entry_kind, resolve,
};
use crate::process::{Cancel, CancelToken, GitError, lock};

const THREADS: usize = 4;
/// How many changed paths are remembered. With more the whole worktree is looked at again.
const CHANGED_PATHS: usize = 5_000;

/// The folder that git skips in a worktree. On NTFS a name that only looks like it, such as one with a code point that
/// HFS+ ignores, is a folder like any other.
const GIT: &str = ".git";
/// What a git folder has of its own; in `lfs` alone can be thousands of folders. Git makes no submodule there. But one
/// before 2.54 opens what somebody made there by hand, as `modules/sub/hooks` for a submodule `sub/hooks`. So they
/// are only skipped for a newer git, and for the commands that open no such folder.
const OF_GIT: [&str; 9] = [
    "branches",
    "hooks",
    "info",
    "lfs",
    "logs",
    "objects",
    "refs",
    "rr-cache",
    "worktrees",
];

/// What a command needs checked. Two with the same are one check.
#[derive(Clone, PartialEq, Eq)]
pub(super) struct Work {
    /// The worktrees of the opened repository, one but for odd cases. None for a bare one.
    roots: Vec<String>,
    /// The same in the form to compare.
    keys: Vec<String>,
    /// Of the opened repository: see `Check::modules`.
    modules: Vec<String>,
    /// See `Check::others`.
    others: Vec<(String, bool)>,
    /// See `Check::own_folders`.
    own_folders: Vec<String>,
    /// The folder that is near.
    folder: String,
    home: Option<String>,
    remotes: Remotes<'static>,
    /// See `Check::servers`.
    servers: Vec<String>,
    /// See `Check::allows_paths`.
    allows_paths: bool,
    /// Whether `OF_GIT` needs no search.
    skips_own: bool,
}

impl Work {
    /// `check` has found the opened repository.
    pub fn new(
        check: Check,
        home: Option<&str>,
        remotes: Remotes<'static>,
        skips_own: bool,
    ) -> Self {
        let mut keys = Vec::new();
        let mut roots = check.work_trees;
        roots.retain(|root| {
            let key = key(root);
            let is_new = !keys.contains(&key);
            keys.extend(is_new.then_some(key));
            is_new
        });
        // Git goes to the top before it does anything.
        let folder = roots.first().map_or(check.folder, String::as_str).into();
        Self {
            folder,
            roots,
            keys,
            modules: check.modules,
            others: check.others,
            own_folders: check.own_folders,
            servers: check.asked_servers,
            allows_paths: check.asks_path,
            home: home.map(Into::into),
            remotes,
            skips_own,
        }
    }

    /// One of the worktrees, and the way from there to `folder` when that is not in its `.git`.
    fn way(&self, folder: &str) -> Option<(&str, String)> {
        self.roots.iter().find_map(|root| {
            let (way, _) = paths::relative(root, folder, HOST)?;
            let is_left_out = way.split('/').any(|name| matches!(name, ".." | GIT));
            (!is_left_out).then_some((&**root, way))
        })
    }
}

/// What is known of the worktree with a watcher, and the checks that run.
#[derive(Clone, Default)]
pub(super) struct Nested(Arc<Shared>);

#[derive(Default)]
struct Shared {
    state: Mutex<State>,
    /// A check ended, or somebody who waits for one was cancelled.
    ended: Condvar,
}

#[derive(Default)]
struct State {
    watched: Option<Watched>,
    running: Vec<Arc<Run>>,
    /// How many checks began.
    runs: u64,
    /// Counts the reports of the watcher.
    reports: u64,
}

struct Watched {
    root: String,
    /// The report since which only `changed` can have changed.
    since: u64,
    /// The folders with a `.git`. `None` until a check of the whole worktree has refused nothing.
    found: Option<BTreeSet<String>>,
    changed: BTreeSet<String>,
}

/// One check, for all that wait for it.
struct Run {
    work: Work,
    /// The checks that began before it.
    number: u64,
    /// The last report before it began.
    reports: u64,
    /// Not set when it was cancelled.
    result: OnceLock<Result<(), GitError>>,
}

impl Nested {
    pub fn watch(&self, root: Option<&str>) {
        let mut state = lock(&self.0.state);
        state.reports += 1;
        state.watched = root.map(|root| Watched {
            root: key(root),
            since: state.reports,
            found: None,
            changed: BTreeSet::new(),
        });
    }

    pub fn changed(&self, paths: Option<&[&str]>) {
        let mut state = lock(&self.0.state);
        state.reports += 1;
        let reports = state.reports;
        let Some(watched) = &mut state.watched else {
            return;
        };
        let is_known = paths.is_some_and(|paths| {
            paths.iter().all(|path| {
                let Some(path) = plain(path) else {
                    return false;
                };
                // The repository itself is checked anyway, and there git writes all the time.
                if path.split('/').next() != Some(GIT) {
                    watched.changed.insert(path);
                }
                watched.changed.len() <= CHANGED_PATHS
            })
        });
        if !is_known {
            watched.since = reports;
            watched.found = None;
            watched.changed.clear();
        }
    }

    /// Checks all repositories nested in a worktree. Only one check at a time runs for it: who comes meanwhile waits.
    /// With a watcher its result counts for them too, unless something changed since it began. Without one it may have
    /// passed a folder before that changed, so only that of a check which began after they came counts.
    pub fn check(
        &self,
        work: &Work,
        passed: &Passed,
        cancel: &CancelToken,
    ) -> Result<(), GitError> {
        // Outside of any repository, or for a command that stays in its own.
        if work.roots.is_empty() && work.modules.is_empty() && work.others.is_empty() {
            return Ok(());
        }
        let arrival = lock(&self.0.state).runs;
        let run = loop {
            let mut state = lock(&self.0.state);
            let running = state.running.iter();
            let Some(other) = running.clone().find(|run| run.work.keys == work.keys) else {
                let run = Arc::new(Run {
                    work: work.clone(),
                    number: state.runs,
                    reports: state.reports,
                    result: OnceLock::new(),
                });
                state.runs += 1;
                state.running.push(run.clone());
                break run;
            };
            let other = other.clone();
            drop(state);
            let is_current = self.wait_for(&other, cancel)?;
            if other.work == *work
                && (is_current || other.number >= arrival)
                && let Some(result) = other.result.get()
            {
                return result.clone();
            }
        };
        // Also after a panic, or the others would wait for ever.
        let _ended = Ended(&self.0, &run);
        let result = self.run(work, passed, cancel);
        if result != Err(GitError::Cancelled) {
            let _ = run.result.set(result.clone());
        }
        result
    }

    /// Whether nothing changed until `run` ended, as only a watcher can tell.
    fn wait_for(&self, run: &Arc<Run>, cancel: &CancelToken) -> Result<bool, GitError> {
        cancel.attach(self.0.clone());
        let is_running = |state: &mut State| {
            // The token's lock is only ever taken inside this one, never the other way round.
            !cancel.is_cancelled() && state.running.iter().any(|other| Arc::ptr_eq(other, run))
        };
        let state = (self.0.ended)
            .wait_while(lock(&self.0.state), is_running)
            .unwrap_or_else(PoisonError::into_inner);
        let is_watched = |watched: &Watched| run.work.keys == [&*watched.root];
        let is_current =
            state.watched.as_ref().is_some_and(is_watched) && state.reports == run.reports;
        drop(state);
        cancel.detach(&self.0);
        if cancel.is_cancelled() {
            return Err(GitError::Cancelled);
        }
        Ok(is_current)
    }

    fn run(&self, work: &Work, passed: &Passed, cancel: &CancelToken) -> Result<(), GitError> {
        let is_of = |watched: &&mut Watched| work.keys == [&*watched.root];
        // Only one check at a time runs for a worktree, so none can miss the changes that another took. Until it ends,
        // nothing is known: it could panic.
        let known = lock(&self.0.state)
            .watched
            .as_mut()
            .filter(is_of)
            .map(|watched| {
                let changed = mem::take(&mut watched.changed);
                (watched.since, watched.found.take(), changed)
            });
        let mut jobs: Vec<_> = work.modules.iter().cloned().map(Job::Modules).collect();
        let others = work.others.iter().cloned();
        jobs.extend(others.map(|(folder, is_deep)| Job::Other(folder, is_deep)));
        match (&known, &*work.roots) {
            (Some((_, Some(found), changed)), [_]) => {
                jobs.extend(found.iter().cloned().map(Job::Check));
                let mut folders = BTreeSet::new();
                for path in changed {
                    let mut folder = String::new();
                    // The walk does not go into a git folder.
                    let is_in_git = path.split('/').any(|name| {
                        if !folder.is_empty() {
                            folders.insert(folder.clone());
                            folder.push('/');
                        }
                        folder.push_str(name);
                        name == GIT
                    });
                    if !is_in_git {
                        jobs.push(Job::Changed(path.clone(), true));
                    }
                }
                jobs.extend((folders.into_iter()).map(|folder| Job::Changed(folder, false)));
            }
            _ => jobs.extend(work.roots.iter().map(|root| Job::Folder(root.into()))),
        }
        let result = Walk::run(work, jobs, passed, cancel);

        let mut state = lock(&self.0.state);
        let watched = state.watched.as_mut().filter(is_of);
        if let Some((since, found, changed)) = known
            && let Some(watched) = watched.filter(|watched| watched.since == since)
        {
            // What was reported meanwhile is for the next check.
            if let Ok(found) = &result {
                watched.found = Some(found.clone());
            } else {
                watched.found = found;
                watched.changed.extend(changed);
            }
        }
        result.map(|_| ())
    }
}

impl Cancel for Shared {
    fn cancel(self: Arc<Self>) {
        // Under the lock: the waiter has either seen the cancel or already waits for this signal.
        let _state = lock(&self.state);
        self.ended.notify_all();
    }
}

struct Ended<'a>(&'a Shared, &'a Arc<Run>);

impl Drop for Ended<'_> {
    fn drop(&mut self) {
        lock(&self.0.state)
            .running
            .retain(|run| !Arc::ptr_eq(run, self.1));
        self.0.ended.notify_all();
    }
}

/// `path` with `/`, when it is relative and stays in its folder.
fn plain(path: &str) -> Option<String> {
    let names: Vec<_> = path.split(|c| is_separator(c, HOST)).collect();
    let names = match &*names {
        // That of a folder may end with one.
        [names @ .., ""] => names,
        names => names,
    };
    let is_plain = |name: &&str| !matches!(*name, "" | "." | "..");
    let is_relative = !is_absolute(path, HOST) && !(cfg!(windows) && path.contains(':'));
    (is_relative && !names.is_empty() && names.iter().all(is_plain)).then(|| names.join("/"))
}

// MARK: - The walk

enum Job {
    /// A folder, with all below it.
    Folder(PathBuf),
    /// Something that changed, relative to the worktree: with all below it, or only its `.git`.
    Changed(String, bool),
    /// The `.git` of a folder, if there is one.
    Check(String),
    /// See `Check::others`.
    Other(String, bool),
    /// A git folder, or a folder of git folders.
    Modules(String),
}

struct Walk<'a> {
    work: &'a Work,
    passed: &'a Passed,
    cancel: &'a CancelToken,
    queue: Mutex<Queue>,
    /// There is a job, or no more will come.
    changed: Condvar,
}

#[derive(Default)]
struct Queue {
    jobs: Vec<Job>,
    /// How many threads do one, which can bring new ones.
    busy: usize,
    is_over: bool,
    error: Option<GitError>,
    found: BTreeSet<String>,
    /// The git folders that were checked.
    git_folders: HashSet<String>,
    /// What `Job::Modules` has looked at, without links.
    modules: HashSet<String>,
    /// The worktrees that only a config names.
    work_trees: HashSet<String>,
    others: HashSet<(String, bool)>,
    /// See `Check::doubt`. It counts when one of these repositories may have a submodule of its own, because then it is
    /// not known which URLs the worktree of that one names.
    doubt: Option<GitError>,
    /// See `Check::paths`.
    paths: Vec<(String, GitError)>,
    /// Whether one has git folders of submodules.
    has_modules: bool,
    /// Their worktrees.
    tops: HashSet<String>,
}

impl Walk<'_> {
    /// The folders with a `.git` that is near.
    fn run(
        work: &Work,
        jobs: Vec<Job>,
        passed: &Passed,
        cancel: &CancelToken,
    ) -> Result<BTreeSet<String>, GitError> {
        let queue = Queue {
            jobs,
            ..Queue::default()
        };
        let walk = Walk {
            work,
            passed,
            cancel,
            queue: Mutex::new(queue),
            changed: Condvar::new(),
        };
        // A panic of one goes on here.
        thread::scope(|scope| {
            for _ in 1..THREADS {
                let helper = thread::Builder::new().name("histq-git-guard".into());
                // Without it the others do its part.
                let _ = helper.spawn_scoped(scope, || walk.work());
            }
            walk.work();
        });
        let queue = walk.queue.into_inner();
        let queue = queue.unwrap_or_else(PoisonError::into_inner);
        let is_below = |top: &String| {
            let mut folders = Path::new(top).ancestors().skip(1).filter_map(Path::to_str);
            folders.any(|folder| queue.tops.contains(folder))
        };
        let is_deep = || queue.has_modules || queue.tops.iter().any(is_below);
        let doubt = queue.doubt.filter(|_| is_deep());
        let error = queue.error.or(doubt).or_else(|| {
            if queue.paths.is_empty() {
                return None;
            }
            let folders = work.own_folders.iter().chain(&queue.work_trees);
            let folders: Option<Vec<_>> = folders.map(|folder| names_of(folder)).collect();
            let shares = OnceCell::new();
            let paths = queue.paths.into_iter();
            let own = paths.filter(|(path, _)| {
                let path = with_real(path);
                let is_own = |folder| is_in(folder, &path, &shares);
                (folders.as_ref()).is_none_or(|folders| folders.iter().flatten().any(is_own))
            });
            // The threads find them in any order.
            let own = own.min_by_key(|(path, error)| (path.clone(), format!("{error:?}")));
            own.map(|(_, error)| error)
        });
        error.map_or(Ok(queue.found), Err)
    }

    fn work(&self) {
        let _over = OverOnPanic(self);
        let mut check = self.check(self.work.remotes);
        while let Some(job) = self.next() {
            let mut jobs = Vec::new();
            let result = if self.cancel.is_cancelled() {
                Err(GitError::Cancelled)
            } else {
                self.job(job, &mut check, &mut jobs)
            };
            let mut queue = lock(&self.queue);
            queue.busy -= 1;
            queue.jobs.append(&mut jobs);
            if let Err(error) = result {
                queue.error.get_or_insert(error);
                queue.is_over = true;
            }
            drop(queue);
            self.changed.notify_all();
        }
    }

    fn check<'a>(&'a self, remotes: Remotes<'a>) -> Check<'a> {
        let work = self.work;
        let home = work.home.as_deref();
        let mut check = Check::new(&work.folder, home, remotes, self.passed, self.cancel);
        check.is_nested = true;
        check.servers.clone_from(&work.servers);
        check.allows_paths = work.allows_paths;
        check
    }

    fn next(&self) -> Option<Job> {
        let is_waiting =
            |queue: &mut Queue| !queue.is_over && queue.jobs.is_empty() && queue.busy > 0;
        let mut queue = (self.changed)
            .wait_while(lock(&self.queue), is_waiting)
            .unwrap_or_else(PoisonError::into_inner);
        if queue.is_over {
            return None;
        }
        let job = queue.jobs.pop()?;
        queue.busy += 1;
        Some(job)
    }

    fn job(&self, job: Job, check: &mut Check, jobs: &mut Vec<Job>) -> Result<(), GitError> {
        match job {
            Job::Folder(folder) => self.folder(&folder, jobs),
            Job::Changed(path, is_whole) => {
                let root = &self.work.roots[0];
                if check.is_plain(root, &path) {
                    let folder = joined(root, &path);
                    jobs.push(if is_whole {
                        Job::Folder(folder.into())
                    } else {
                        Job::Check(folder)
                    });
                }
                Ok(())
            }
            Job::Check(folder) => {
                check.dot_git(&folder)?;
                let is_there = check.has_dot_git(&folder)?;
                let mut queue = lock(&self.queue);
                queue
                    .git_folders
                    .extend(check.git_folders.drain(..).map(|git| key(&git)));
                if is_there {
                    queue.tops.insert(key(&folder));
                }
                if is_there && self.work.way(&folder).is_some() {
                    queue.found.insert(folder);
                }
                drop(queue);
                self.add(check, jobs);
                Ok(())
            }
            Job::Other(folder, is_deep) => self.other(&folder, is_deep, jobs),
            Job::Modules(folder) => self.modules(folder, check, jobs),
        }
    }

    /// What `check` found beside a git folder.
    fn add(&self, check: &mut Check, jobs: &mut Vec<Job>) {
        check.linked.clear();
        lock(&self.queue).paths.append(&mut check.paths);
        let modules = mem::take(&mut check.modules);
        if self.work.remotes.contact == Contact::Default {
            let mut entries = modules.iter().map(|folder| check.entry(folder));
            let has_modules =
                entries.any(|entry| !entry.is_ok_and(|entry| entry.kind == Kind::Missing));
            let tops = check.work_trees.iter().map(|folder| key(folder));
            let mut queue = lock(&self.queue);
            queue.has_modules |= has_modules;
            queue.doubt = queue.doubt.take().or(check.doubt.take());
            queue.tops.extend(tops);
        }
        jobs.extend(modules.into_iter().map(Job::Modules));
        let others = check.others.drain(..);
        jobs.extend(others.map(|(folder, is_deep)| Job::Other(folder, is_deep)));
        for folder in mem::take(&mut check.work_trees) {
            let way = self.work.way(&folder);
            // Windows also takes other names for `.git`.
            let is_reached = way.is_some_and(|(root, way)| {
                (way == "." || index::is_inside(way.as_bytes())) && check.is_plain(root, &way)
            });
            if !is_reached && lock(&self.queue).work_trees.insert(key(&folder)) {
                jobs.push(Job::Folder(folder.into()));
            }
        }
    }

    /// The repository in `folder`, in which another git starts. With `is_deep` it goes through the worktree, as the
    /// `status` of `worktree remove`.
    fn other(&self, folder: &str, is_deep: bool, jobs: &mut Vec<Job>) -> Result<(), GitError> {
        let Work { remotes, keys, .. } = self.work;
        let key = key(folder);
        if (!is_deep && keys.contains(&key)) || !lock(&self.queue).others.insert((key, is_deep)) {
            return Ok(());
        }
        let contact = match remotes.contact {
            Contact::Nobody => Contact::Nobody,
            _ => Contact::Promisors,
        };
        let mut check = self.check(Remotes {
            pushes: false,
            contact,
            updates: None,
            ..*remotes
        });
        check.repository_at(folder)?;
        if !is_deep {
            check.modules.clear();
            check.work_trees.clear();
        }
        self.add(&mut check, jobs);
        Ok(())
    }

    /// The names say all: nothing in the folder is looked at.
    fn folder(&self, folder: &Path, jobs: &mut Vec<Job>) -> Result<(), GitError> {
        let is_root = || self.work.roots.iter().any(|root| Path::new(root) == folder);
        let mut has_git = false;
        let entries = fs::read_dir(folder).and_then(|entries| {
            for entry in entries {
                let entry = entry?;
                let name = entry.file_name();
                // One in other letters may still be it.
                has_git |= name.to_str().is_some_and(is_dot_git);
                if name != GIT && entry.file_type()?.is_dir() {
                    // On Windows no link is one, but the folder of a cloud drive is.
                    jobs.push(Job::Folder(entry.path()));
                }
            }
            Ok(())
        });
        if let Err(error) = entries
            && !matches!(error.kind(), ErrorKind::NotFound | ErrorKind::NotADirectory)
        {
            // Git cannot list it either, but it may still open what it knows by name.
            let git = folder.join(".git");
            let kind = git.to_str().map_or(EntryKind::File, entry_kind);
            has_git |= !matches!(kind, EntryKind::Missing | EntryKind::Other);
        }
        if has_git && !is_root() {
            let folder = folder
                .to_str()
                .ok_or_else(|| refused(&folder.to_string_lossy(), None))?;
            jobs.push(Job::Check(folder.into()));
        }
        Ok(())
    }

    /// Checks `folder` when it is a git folder, and looks for others below it: the name of a submodule can have a `/`,
    /// and each has a `modules` of its own.
    fn modules(
        &self,
        folder: String,
        check: &mut Check,
        jobs: &mut Vec<Job>,
    ) -> Result<(), GitError> {
        let place = check.entry(&folder)?;
        if place.kind != Kind::Folder {
            return Ok(());
        }
        // A link can lead back up. Git makes none here, so it is the user's own, such as one to the hooks they share.
        let real = if place.is_linked {
            let found = resolve(&folder).ok_or_else(|| refused(&folder, None))?;
            key(&found.0)
        } else {
            key(&folder)
        };
        if !lock(&self.queue).modules.insert(real) {
            return Ok(());
        }
        let is_known = lock(&self.queue).git_folders.contains(&key(&folder));
        let is_git = is_known || check.git_folder(&folder, trimmed(&self.work.folder))?;
        check.git_folders.clear();
        self.add(check, jobs);
        for entry in fs::read_dir(&folder).map_err(|_| refused(&folder, None))? {
            let entry = entry.map_err(|_| refused(&folder, None))?;
            let name = entry.file_name().into_string();
            let (Ok(name), Ok(kind)) = (name, entry.file_type()) else {
                return Err(refused(&folder, None));
            };
            let is_skipped = is_git && self.work.skips_own && OF_GIT.contains(&&*name);
            if (kind.is_dir() || kind.is_symlink()) && !is_skipped {
                jobs.push(Job::Modules(joined(&folder, &name)));
            }
        }
        Ok(())
    }
}

/// A path, and where it leads through the links on its way when `resolve` knows that.
fn with_real(path: &str) -> (String, Option<String>) {
    let real = resolve(path).map(|(real, _)| real);
    (path.to_owned(), real)
}

/// `with_real` of a folder of the repository, and the same by the name that the disk has for it: a remote can name it by
/// that one when the user opened it by a short name of Windows (`RUNNER~1`). `None` when it can be one and Windows does
/// not tell the other.
fn names_of(folder: &str) -> Option<Vec<(String, Option<String>)>> {
    // A share can have a `~user`.
    let has_digit = |rest: &str| rest.starts_with(|c: char| c.is_ascii_digit());
    let may_be_short = cfg!(windows) && folder.split('~').skip(1).any(has_digit);
    let mut names = vec![with_real(folder)];
    match disk_path(folder) {
        Some(name) => names.push((name.clone(), Some(name))),
        None if may_be_short => return None,
        None => {}
    }
    Some(names)
}

/// Whether the second path leads to the first one or into it, as written or without links, or in doubt.
fn is_in(
    (folder, real_folder): &(String, Option<String>),
    (path, real_path): &(String, Option<String>),
    shares: &OnceCell<Vec<(char, String)>>,
) -> bool {
    let is_in_real = || match (real_folder, real_path) {
        (Some(folder), Some(path)) => is_below(folder, path, HOST) == Some(true),
        // Neither is on a drive of this computer, so two drives can be the same place on a server.
        (None, None) => {
            is_below(folder, path, HOST).is_none()
                && is_in_shares(folder, path, shares.get_or_init(connected_shares))
        }
        _ => false,
    };
    is_below(folder, path, HOST) == Some(true) || is_in_real()
}

/// Whether `path` as written is `folder` or in it. Git also tries `<path>.git`, so also whether `folder` is that or in
/// it. `None` when they are on two drives or shares.
fn is_below(folder: &str, path: &str, rules: PathRules) -> Option<bool> {
    let is_below = |folder: &str, path: &str| {
        let (way, _) = paths::relative(folder, path, rules)?;
        Some(way.split('/').next() != Some(".."))
    };
    let git = format!("{}.git", paths::standardized(path, rules));
    Some(is_below(folder, path)? || is_below(&git, folder)?)
}

/// `is_below` for a `folder` and a `path` on two drives or shares, with what is behind the letters. In doubt they are
/// the same: a server can have a folder in two shares.
fn is_in_shares(folder: &str, path: &str, shares: &[(char, String)]) -> bool {
    let on_share = |path: &str| {
        if is_unc_or_device(path, RULES) {
            return Some(path.to_owned());
        }
        let (letter, way) = path.split_once(':')?;
        let mut shares = shares.iter();
        let (_, share) =
            shares.find(|(other, _)| letter.eq_ignore_ascii_case(&other.to_string()))?;
        Some(format!("{share}{way}"))
    };
    let (Some(folder), Some(path)) = (on_share(folder), on_share(path)) else {
        return true;
    };
    is_below(&folder, &path, RULES).unwrap_or_else(|| {
        let servers = (server_of(&folder), server_of(&path));
        !matches!(servers, (Some(one), Some(other)) if one != other)
    })
}

/// Ends the walk for the other threads.
struct OverOnPanic<'a>(&'a Walk<'a>);

impl Drop for OverOnPanic<'_> {
    fn drop(&mut self) {
        if thread::panicking() {
            lock(&self.0.queue).is_over = true;
            self.0.changed.notify_all();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::{is_in_shares, names_of};

    /// Nothing looks at the server.
    #[test]
    fn a_folder_that_can_have_another_name_is_in_doubt() {
        for (folder, is_known) in [
            (r"C:\no-such\X~1", cfg!(unix)),
            (r"C:\no-such\~user", true),
            (r"\\histq.invalid\~user", true),
        ] {
            let names = names_of(folder).map(|names| names.len());
            assert_eq!(names, is_known.then_some(1), "{folder}");
        }
    }

    #[test]
    fn a_drive_is_the_share_behind_it() {
        let shares = [
            ('P', r"\\work\p"),
            ('G', r"\\git\g"),
            ('Z', r"\\nas\t"),
            ('T', r"\\nas\t\team"),
            ('Y', r"\\NAS\other"),
        ];
        let shares = shares.map(|(letter, share)| (letter, share.to_owned()));
        for (folder, path, is_in) in [
            // Two servers.
            (r"P:\work\x", r"G:\git\sub", false),
            ("//work/p/x", "G:/x", false),
            // One share, by the letter and by its name.
            ("//nas/t/other", r"Z:\sub", false),
            ("//nas/t/repo", "Z:/repo-2", false),
            ("//NAS/T/repo", "z:/Repo/evil", true),
            (r"\\nas\t\repo", r"Z:\repo", true),
            // A letter for a folder in it.
            ("//nas/t/team/repo", r"T:\repo\evil", true),
            (r"Z:\team\repo", r"T:\repo\evil", true),
            (r"T:\repo", r"Z:\team\repo\evil", true),
            (r"Z:\repo", r"T:\repo", false),
            // Another share of the server can hold the same folder.
            (r"Z:\repo", r"Y:\sub", true),
            ("//nas/more/repo", r"Z:\sub", true),
            // Nobody knows what is behind it.
            (r"Z:\repo", r"Q:\sub", true),
            (r"Q:\repo", r"Z:\sub", true),
            (r"\\?\UNC\nas\t\repo", r"Z:\sub", true),
            // Git also tries it with a `.git`.
            ("//nas/t/proj.git", r"Z:\proj", true),
            ("//nas/t/proj.git/tree", r"Z:\proj\", true),
            ("//nas/t/proj.git", r"Z:\pro", false),
            ("//nas/t/proj", r"Z:\proj.git", false),
        ] {
            let found = is_in_shares(folder, path, &shares);
            assert_eq!(found, is_in, "{folder}: {path}");
        }
    }
}
