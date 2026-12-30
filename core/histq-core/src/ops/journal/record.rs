//! Records an operation: what the repository was before it and after it.
//!
//! The objects that an entry names are in the repository, but no ref keeps them: a ref would be pushed by a mirror and
//! shown by every log. Git deletes such objects after two weeks at the earliest, so an undo looks for them first.
//!
//! A recording never fails an operation. What cannot be recorded cannot be undone, and that is all.

use std::collections::HashMap;
use std::fs;
use std::path::Path;

use super::file::{Change, Limits, append, update};
use super::{Content, Entry, FileKind, Head, Kind, Mode, Pending, RefValue, Snapshot};
use super::{UntrackedFile, Upstream};
use crate::base::paths::{PathRules, is_safe_path};
use crate::git_env::listings::{Gits, lines};
use crate::git_env::signature::EntryKind;
use crate::ops::guards::{listed_paths, local_top, top_level};
use crate::ops::repo_state::{Operation, operation};
use crate::ops::{
    MALFORMED, OpsError, Repo, is_full_id, only_id, only_text, run, run_allowing, write_command,
};
use crate::read::log::is_ref_name;
use crate::repo_paths::{self, checked_folders};

/// For one `hash-object`: a command line has an end.
const MAX_HASHED: usize = 200;

/// What the journal has to know of an operation.
pub struct Plan<'a> {
    pub kind: Kind,
    /// As in `Entry`.
    pub title: &'a str,
    pub mode: Mode,
    /// The full names of the branches and tags it creates, deletes or renames. The branch of HEAD is recorded anyway.
    pub refs: &'a [&'a str],
    pub discards: Option<Scope>,
    /// A commit, a continue or a skip, which can end an operation that had stopped.
    pub completes: bool,
}

impl<'a> Plan<'a> {
    pub fn new(kind: Kind, title: &'a str, mode: Mode) -> Self {
        Self {
            kind,
            title,
            mode,
            refs: &[],
            discards: None,
            completes: false,
        }
    }
}

/// What a discard throws away. The paths start at the folder of the gits, and `.` is that folder.
pub struct Scope {
    /// Of tracked files.
    pub paths: Vec<String>,
    /// Those whose untracked files go; `None` when no untracked file does.
    pub untracked: Option<Vec<String>>,
    /// All tracked files go, whatever `paths` says.
    pub is_whole_worktree: bool,
}

/// What an operation started from.
pub enum Start {
    Fresh {
        /// Whose refs `before` has.
        names: Vec<String>,
        before: Snapshot,
        content: Option<Content>,
    },
    /// Another one had stopped.
    Continuing(Operation),
}

// MARK: - Before and after an operation

/// Records what the operation of `plan` starts from. `None` when it cannot be recorded: it runs all the same, and a
/// later undo refuses because the repository has moved on. With `no_operation` the caller knows that none is in
/// progress.
pub fn begin(repo: &mut Repo, plan: &Plan, no_operation: bool) -> Option<Start> {
    repo.journal?;
    let gits = &mut repo.gits;
    if !no_operation && let Some(operation) = operation(gits, repo.folder).ok()? {
        return Some(Start::Continuing(operation));
    }
    let head = head(gits).ok()?;
    let mut names: Vec<String> = plan.refs.iter().map(|&name| name.into()).collect();
    if let Some(name) = &head.reference
        && name.starts_with("refs/heads/")
        && !names.contains(name)
    {
        names.push(name.clone());
    }
    let before = capture(gits, &names, plan.refs, head, HashMap::new()).ok()?;
    let content = match &plan.discards {
        Some(scope) => Some(content(
            gits,
            repo.folder,
            scope,
            repo.limits,
            repo.rules.path,
        )?),
        None => None,
    };
    Some(Start::Fresh {
        names,
        before,
        content,
    })
}

/// Records the operation of `plan` once it has ended, also with an error or after a cancel. One that stopped becomes an
/// entry only when a later one completes it.
pub fn finish(repo: &mut Repo, plan: &Plan, start: Start, succeeded: bool) {
    let Some(file) = repo.journal else { return };
    let (folder, limits) = (repo.folder, repo.limits);
    // Without an entry nobody can undo it, but it is done.
    let _: Result<(), OpsError> = repo.without_cancel(|gits| match start {
        Start::Fresh {
            names,
            before,
            content,
        } => {
            let entry = |after| Entry {
                content,
                ..Entry::new(plan.kind, plan.title, plan.mode, before.clone(), after)
            };
            if matches!(plan.kind, Kind::Stage | Kind::Unstage) {
                if succeeded {
                    // Nothing else moved.
                    let after = Snapshot {
                        index: index(gits)?,
                        ..before.clone()
                    };
                    add(file, limits, &before, entry(after));
                }
            } else if let Some(operation) = operation(gits, folder)? {
                let pending = Pending {
                    kind: plan.kind,
                    title: plan.title.into(),
                    mode: plan.mode,
                    before,
                    operation: operation.name().into(),
                };
                let _ = update(file, limits, |state| {
                    state.pending = Some(pending);
                    Change::Other
                });
            } else if succeeded {
                let head = head(gits)?;
                let after = capture(gits, &names, plan.refs, head, HashMap::new())?;
                add(file, limits, &before, entry(after));
            }
            Ok(())
        }
        Start::Continuing(started) => {
            let completes = plan.completes && succeeded;
            complete(gits, folder, file, limits, completes.then_some(started))
        }
    });
}

/// Adds the entry of an operation that changed something.
fn add(file: &Path, limits: Limits, before: &Snapshot, entry: Entry) {
    let content = entry.content.as_ref();
    let has_content =
        content.is_some_and(|content| content.stash.is_some() || !content.untracked.is_empty());
    if is_same(before, &entry.after) && !has_content {
        return;
    }
    let _ = update(file, limits, |state| {
        if append(state, entry, limits, false) {
            Change::NewEntry
        } else {
            Change::Nothing
        }
    });
}

/// Makes the entry of the operation that had stopped, when it is over now and `completed` is what it was. One that
/// ended in another way was thrown away. The journal knows only its kind: one that somebody aborted and started again
/// in a terminal looks the same.
fn complete(
    gits: &mut Gits,
    folder: &str,
    file: &Path,
    limits: Limits,
    completed: Option<Operation>,
) -> Result<(), OpsError> {
    if operation(gits, folder)?.is_some() {
        return Ok(());
    }
    let mut pending = None;
    let _ = update(file, limits, |state| {
        pending = state.pending.clone();
        Change::Nothing
    });
    let Some(pending) = pending else {
        return Ok(());
    };
    let is_completed = completed.is_some_and(|completed| completed.name() == pending.operation);
    let entry = if is_completed {
        let refs = &pending.before.refs;
        let names: Vec<_> = refs.iter().map(|value| value.name.clone()).collect();
        let with_upstream = refs.iter().filter(|value| value.upstream.is_some());
        let with_upstream: Vec<_> = with_upstream.map(|value| &*value.name).collect();
        let head = head(gits)?;
        let after = capture(gits, &names, &with_upstream, head, HashMap::new())?;
        let before = pending.before.clone();
        Some(Entry::new(
            pending.kind,
            &pending.title,
            pending.mode,
            before,
            after,
        ))
    } else {
        None
    };
    let _ = update(file, limits, |state| {
        // Another recording can have changed it while git ran.
        if state.pending.as_ref() != Some(&pending) {
            return Change::Nothing;
        }
        if entry.is_some_and(|entry| append(state, entry, limits, false)) {
            return Change::NewEntry;
        }
        state.pending = None;
        Change::Other
    });
    Ok(())
}

/// Forgets the operation that had stopped, and the files that were resolved in it: it was aborted.
pub fn clear_pending(repo: &Repo) {
    let Some(file) = repo.journal else { return };
    let _ = update(file, repo.limits, |state| {
        if state.pending.is_none() && state.resolves.is_none() {
            return Change::Nothing;
        }
        state.pending = None;
        state.resolves = None;
        Change::Other
    });
}

// MARK: - Snapshots

/// Without the upstreams: they are put back, but nothing is recorded when only they change.
pub(super) fn is_same(before: &Snapshot, after: &Snapshot) -> bool {
    fn refs(snapshot: &Snapshot) -> impl Iterator<Item = (&String, &Option<String>)> {
        snapshot.refs.iter().map(|value| (&value.name, &value.oid))
    }
    before.head == after.head && before.index == after.index && refs(before).eq(refs(after))
}

pub(super) fn head(gits: &mut Gits) -> Result<Head, OpsError> {
    // Fails on a branch without a commit.
    let both = ["rev-parse", "HEAD", "--symbolic-full-name", "HEAD"];
    let both = run_allowing(gits, &both, &[0, 128])?;
    if let [commit, name] = lines(&both)?[..]
        && let Some(head) = parsed_head(commit, name)?
    {
        return Ok(head);
    }
    let commit = ["rev-parse", "-q", "--verify", "HEAD"];
    let commit = only_id(&run_allowing(gits, &commit, &[0, 1])?)?;
    let reference = run_allowing(gits, &["symbolic-ref", "-q", "HEAD"], &[0, 1])?;
    Ok(Head {
        reference: only_text(&reference)?,
        commit,
    })
}

/// `head` and the top of the worktree that has `folder`, from one git when HEAD has a commit.
pub(super) fn head_and_top(gits: &mut Gits, folder: &str) -> Result<(Head, String), OpsError> {
    let args = [
        "rev-parse",
        "HEAD",
        "--symbolic-full-name",
        "HEAD",
        "--show-toplevel",
    ];
    let all = run_allowing(gits, &args, &[0, 128])?;
    if let [commit, name, top] = lines(&all)?[..]
        && let Some(head) = parsed_head(commit, name)?
    {
        return Ok((head, local_top(top, folder)?));
    }
    Ok((head(gits)?, top_level(gits, folder)?.0))
}

/// `None` for what git prints of a HEAD that is not plain.
fn parsed_head(commit: &[u8], name: &[u8]) -> Result<Option<Head>, OpsError> {
    let texts = [commit, name].map(|line| str::from_utf8(line).map_err(|_| MALFORMED));
    let [commit, name] = texts;
    let (commit, name) = (commit?, name?);
    let is_plain = is_full_id(commit) && (name == "HEAD" || name.starts_with("refs/"));
    Ok(is_plain.then(|| Head {
        reference: (name != "HEAD").then(|| name.into()),
        commit: Some(commit.into()),
    }))
}

/// `head`, the refs `names` and the index. Those `with_upstream` are recorded with it. Git is not asked for the refs whose
/// `ids` are known. Fails while the index has conflicts.
pub(super) fn capture(
    gits: &mut Gits,
    names: &[String],
    with_upstream: &[&str],
    head: Head,
    mut ids: HashMap<String, String>,
) -> Result<Snapshot, OpsError> {
    let others = names.iter().filter(|name| !ids.contains_key(*name));
    let others: Vec<_> = others.map(|name| &**name).collect();
    if !others.is_empty() {
        let mut args = vec![
            "for-each-ref",
            "--format=%(objectname) %(refname)",
            "--end-of-options",
        ];
        args.extend(others);
        // A name also lists what is below it, so only the same one counts.
        for line in lines(&run(gits, &args)?)? {
            let line = str::from_utf8(line).map_err(|_| MALFORMED)?;
            let (id, name) = line.split_once(' ').ok_or(MALFORMED)?;
            ids.insert(name.to_owned(), id.to_owned());
        }
    }
    let mut refs = Vec::new();
    for name in names {
        let oid = ids.remove(name);
        let upstream = if oid.is_some() && with_upstream.contains(&&**name) {
            upstream(gits, name)?
        } else {
            None
        };
        refs.push(RefValue {
            name: name.clone(),
            oid,
            upstream,
        });
    }
    Ok(Snapshot {
        head,
        refs,
        index: index(gits)?,
    })
}

/// The index as a tree.
fn index(gits: &mut Gits) -> Result<String, OpsError> {
    let git = write_command(gits, &["write-tree"]);
    only_id(&git.run(gits.cancel)?.stdout)?.ok_or(MALFORMED)
}

/// `None` also for one that an undo would not write back: the branch still comes back, without it.
fn upstream(gits: &mut Gits, name: &str) -> Result<Option<Upstream>, OpsError> {
    let Some(branch) = name.strip_prefix("refs/heads/") else {
        return Ok(None);
    };
    let mut value = |variable| {
        let key = format!("branch.{branch}.{variable}");
        only_text(&run_allowing(gits, &["config", "--get", &key], &[0, 1])?)
    };
    let (Some(remote), Some(merge)) = (value("remote")?, value("merge")?) else {
        return Ok(None);
    };
    let is_valid =
        is_plain_remote(&remote) && merge.starts_with("refs/heads/") && is_ref_name(&merge);
    Ok(is_valid.then_some(Upstream { remote, merge }))
}

/// Whether git can only read `remote` as the name of one, or as this repository: never as a URL, a path or an option.
pub(super) fn is_plain_remote(remote: &str) -> bool {
    let is_allowed = |byte: u8| byte.is_ascii_alphanumeric() || b"._-".contains(&byte);
    remote == "."
        || (!remote.is_empty()
            && !remote.starts_with(['.', '-'])
            && !remote.contains("..")
            && remote.bytes().all(is_allowed))
}

// MARK: - The files of a discard

/// Saves what a discard throws away. `None` for a path that an undo would refuse, on a branch without a commit, and
/// when there are too many paths.
fn content(
    gits: &mut Gits,
    folder: &str,
    scope: &Scope,
    limits: Limits,
    rules: PathRules,
) -> Option<Content> {
    let (top, prefix) = top_level(gits, folder).ok()?;
    let from_top = |path: &String| match (&**path, prefix.strip_suffix('/')) {
        (".", None) => ".".into(),
        (".", Some(folder)) => folder.into(),
        (path, _) => format!("{prefix}{path}"),
    };
    let paths: Vec<String> = if scope.is_whole_worktree {
        vec![".".into()]
    } else {
        scope.paths.iter().map(from_top).collect()
    };
    let is_safe = |path: &String| path == "." || is_safe_path(path, rules);
    if is_over(paths.len(), limits) || !paths.iter().all(is_safe) {
        return None;
    }
    gits.inside(&top, |gits| {
        let stash = if paths.is_empty() {
            None
        } else {
            let git = write_command(gits, &["stash", "create"]);
            only_id(&git.run(gits.cancel).ok()?.stdout).ok()?
        };
        let mut untracked = Vec::new();
        if let Some(scope) = scope.untracked.as_ref().filter(|scope| !scope.is_empty()) {
            let scope: Vec<_> = scope.iter().map(from_top).collect();
            let files = untracked_files(gits, &top, &scope, limits, rules)?;
            let blobs = hashes(gits, &files).ok()?;
            untracked = files
                .into_iter()
                .zip(blobs)
                .map(|(file, blob)| UntrackedFile {
                    path: file.path,
                    blob,
                    kind: file.kind,
                    directory: file.directory,
                })
                .collect();
        }
        Some(Content {
            stash,
            paths,
            untracked,
            removes_untracked: scope.untracked.is_some(),
        })
    })
}

/// The untracked files in `scope`; `None` as for `content`. A repository in the worktree is none: `git clean` leaves it
/// alone.
fn untracked_files(
    gits: &mut Gits,
    top: &str,
    scope: &[String],
    limits: Limits,
    rules: PathRules,
) -> Option<Vec<Found>> {
    let mut args = vec![
        "--literal-pathspecs",
        "ls-files",
        "-z",
        "--others",
        "--exclude-standard",
        "--",
    ];
    args.extend(scope.iter().map(|path| &**path));
    let mut paths = listed_paths(&run(gits, &args).ok()?).ok()?;
    paths.retain(|path| !path.ends_with('/'));
    if is_over(paths.len(), limits) {
        return None;
    }
    let mut files = Vec::new();
    for path in paths {
        match look(top, &path, rules)? {
            Look::File(file) => files.push(file),
            // Gone since, or nothing that git would have as a file.
            Look::Missing | Look::Other => {}
        }
    }
    Some(files)
}

/// Whether so many paths are not recorded.
pub(super) fn is_over(count: usize, limits: Limits) -> bool {
    limits.content_paths.is_some_and(|limit| count > limit)
}

pub(super) enum Look {
    Missing,
    File(Found),
    /// A folder, a device or something that cannot be read.
    Other,
}

/// A file or a link in the worktree.
pub(super) struct Found {
    /// From the top.
    pub path: String,
    full: String,
    pub kind: FileKind,
    pub directory: Option<bool>,
}

/// What is at `path` in the worktree `top`. `None` when it is not safe, or something else than a plain folder is on the
/// way: git would read through a link there.
pub(super) fn look(top: &str, path: &str, rules: PathRules) -> Option<Look> {
    let full = checked_folders(top, path, false, rules)?;
    let (kind, directory) = match repo_paths::kind(&full) {
        EntryKind::Missing => return Some(Look::Missing),
        EntryKind::Folder | EntryKind::Other => return Some(Look::Other),
        EntryKind::Link { is_folder, .. } => {
            let directory = cfg!(windows) && is_folder;
            (FileKind::Symlink, directory.then_some(true))
        }
        EntryKind::File if is_executable(&full) => (FileKind::Executable, None),
        EntryKind::File => (FileKind::Regular, None),
    };
    Some(Look::File(Found {
        path: path.into(),
        full,
        kind,
        directory,
    }))
}

#[cfg(unix)]
fn is_executable(file: &str) -> bool {
    use std::os::unix::fs::MetadataExt;

    fs::symlink_metadata(file).is_ok_and(|found| found.mode() & 0o111 != 0)
}

#[cfg(windows)]
fn is_executable(_file: &str) -> bool {
    false
}

/// Stores `files` and gives their blobs. No filter runs, since an undo writes the same bytes back. A link is stored as
/// its target, as git has it. The gits run in the top of the worktree.
pub(super) fn hashes(gits: &mut Gits, files: &[Found]) -> Result<Vec<String>, OpsError> {
    let mut blobs = vec![String::new(); files.len()];
    let (links, regular): (Vec<_>, Vec<_>) =
        (files.iter().zip(&mut blobs)).partition(|(file, _)| file.kind == FileKind::Symlink);
    let mut regular = regular.into_iter().peekable();
    while regular.peek().is_some() {
        let batch: Vec<_> = regular.by_ref().take(MAX_HASHED).collect();
        let mut args = vec!["hash-object", "-w", "--no-filters", "--"];
        args.extend(batch.iter().map(|(file, _)| &*file.path));
        let output = write_command(gits, &args).run(gits.cancel)?.stdout;
        let ids = lines(&output)?;
        if ids.len() != batch.len() {
            return Err(MALFORMED);
        }
        for ((_, blob), id) in batch.into_iter().zip(ids) {
            *blob = only_id(id)?.ok_or(MALFORMED)?;
        }
    }
    for (file, blob) in links {
        let target = fs::read_link(&file.full);
        let target = target.map_err(|_| OpsError::UnsafePath(file.path.clone()))?;
        let mut target = target.into_os_string().into_encoded_bytes();
        if cfg!(windows) {
            for byte in &mut target {
                if *byte == b'\\' {
                    *byte = b'/';
                }
            }
        }
        let mut git = write_command(gits, &["hash-object", "-w", "--stdin"]);
        git.stdin = Some(target);
        *blob = only_id(&git.run(gits.cancel)?.stdout)?.ok_or(MALFORMED)?;
    }
    Ok(blobs)
}
