//! Records an operation: what the repository was before it and after it.
//!
//! The objects that an entry names are in the repository, but no ref keeps them: a ref would be pushed by a mirror and
//! shown by every log. Git deletes such objects after two weeks at the earliest, so an undo looks for them first.
//!
//! A recording fails no operation: what cannot be recorded cannot be undone, and that is all. Only a discard stops when
//! it is cancelled here, or when it would delete more than the user was asked about.

use std::collections::HashMap;
use std::fs;
use std::path::Path;

use super::file::{Change, Limits, LoadError, append, fits, load, update};
use super::lost::{in_the_way, no_way_back, require_no_git_folder};
use super::step::{Changed, Known, RAW, Side, changed_files, changes};
use super::{Content, Entry, FileKind, Head, Kind, Mode, Pending, RefValue, Snapshot};
use super::{UntrackedFile, Upstream};
use crate::base::paths::{PathRules, is_safe_path};
use crate::git_env::guard::joined;
use crate::git_env::listings::{Gits, lines};
use crate::git_env::signature::EntryKind;
use crate::ops::guards::{listed_paths, local_top, top_level};
use crate::ops::repo_state::{Operation, operation};
use crate::ops::{
    MALFORMED, OpsError, Repo, Rules, batches, is_full_id, only_id, only_text, run, run_allowing,
    write_command,
};
use crate::process::GitError;
use crate::read::log::is_ref_name;
use crate::repo_paths::{checked_folders, kind};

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
#[derive(Default)]
pub struct Scope {
    /// Of tracked files.
    pub paths: Vec<String>,
    /// Those whose untracked files go; `None` when no untracked file does.
    pub untracked: Option<Vec<String>>,
    /// All tracked files go, whatever `paths` says.
    pub is_whole_worktree: bool,
    /// From the top: files that git does not track and that go too, because they are in the way of what it writes.
    pub in_the_way: Vec<String>,
    /// From the top: tracked files that were not on the disk. A stash has one that was only staged all the same.
    pub gone: Vec<String>,
    /// The commit of a hard reset. What is in its way is looked for here, and left out when it cannot be recorded.
    pub reset_to: Option<String>,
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
/// progress. An error when a discard may not run.
pub fn begin(repo: &mut Repo, plan: &Plan, no_operation: bool) -> Result<Option<Start>, OpsError> {
    // Nothing is added to a journal that cannot be read, and a discard has to know that before.
    let is_recorded = (repo.journal).is_some_and(|file| {
        plan.kind != Kind::Discard
            || !matches!(load(file, repo.limits), Err(LoadError::Unreadable(_)))
    });
    let started = is_recorded.then(|| try_begin(repo, plan, no_operation));
    let start = match started {
        Some(Err(OpsError::Git(GitError::Cancelled))) if plan.kind == Kind::Discard => {
            return Err(GitError::Cancelled.into());
        }
        Some(Ok(start)) => start,
        _ => None,
    };
    if !matches!(start, Some(Start::Fresh { .. }))
        && plan.kind == Kind::Discard
        && let Some(scope) = &plan.discards
    {
        require_as_asked(&mut repo.gits, repo.folder, scope)?;
    }
    Ok(start)
}

/// Refuses a discard without an entry that deletes more than the user was asked about.
fn require_as_asked(gits: &mut Gits, folder: &str, scope: &Scope) -> Result<(), OpsError> {
    if let Some(path) = scope.in_the_way.first() {
        return Err(no_way_back(path));
    }
    let Some(untracked) = &scope.untracked else {
        return Ok(());
    };
    let (top, prefix) = top_level(gits, folder)?;
    let scope: Vec<_> = (untracked.iter())
        .map(|path| from_top(path, &prefix))
        .collect();
    gits.inside(&top, |gits| require_no_git_folder(gits, &top, &scope))
}

/// `None` for what is known to be in no entry, and an error for all else that keeps it from being recorded.
fn try_begin(repo: &mut Repo, plan: &Plan, no_operation: bool) -> Result<Option<Start>, OpsError> {
    let gits = &mut repo.gits;
    if !no_operation && let Some(operation) = operation(gits, repo.folder)? {
        return Ok(Some(Start::Continuing(operation)));
    }
    let head = head(gits)?;
    let mut names: Vec<String> = plan.refs.iter().map(|&name| name.into()).collect();
    if let Some(name) = &head.reference
        && name.starts_with("refs/heads/")
        && !names.contains(name)
    {
        names.push(name.clone());
    }
    let before = capture(gits, &names, plan.refs, head, HashMap::new())?;
    let content = match &plan.discards {
        Some(scope) => {
            let content = content(gits, repo.folder, scope, repo.limits, repo.rules.path)?;
            let Some(mut content) = content else {
                return Ok(None);
            };
            // What is in the way must not cost a reset its whole entry, and a discard may not run without one then.
            let entry = Entry {
                content: Some(content.clone()),
                ..Entry::new(
                    plan.kind,
                    plan.title,
                    plan.mode,
                    before.clone(),
                    before.clone(),
                )
            };
            if !fits(&entry, repo.limits) {
                if !scope.in_the_way.is_empty() {
                    return Ok(None);
                }
                if scope.reset_to.is_some() {
                    content.untracked.clear();
                    content.removes_untracked = false;
                }
            }
            Some(content)
        }
        None => None,
    };
    Ok(Some(Start::Fresh {
        names,
        before,
        content,
    }))
}

/// Records the operation of `plan` once it has ended, also with an error or after a cancel. One that stopped becomes an
/// entry only when a later one completes it.
pub fn finish(repo: &mut Repo, plan: &Plan, start: Start, succeeded: bool) {
    let Some(file) = repo.journal else { return };
    let (folder, limits, rules) = (repo.folder, repo.limits, repo.rules);
    // Without an entry nobody can undo it, but it is done.
    let _: Result<(), OpsError> = repo.without_cancel(|gits| match start {
        Start::Fresh {
            names,
            before,
            content,
        } => {
            let content = match content {
                Some(content) if plan.kind == Kind::Discard && content.paths.is_empty() => {
                    Some(without_left(gits, folder, content, rules.path)?)
                }
                content => content,
            };
            let entry = |content, after| Entry {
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
                    add(file, limits, &before, entry(content, after));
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
            } else {
                let head = head(gits)?;
                let mut after = capture(gits, &names, plan.refs, head, HashMap::new())?;
                let mut is_done = succeeded;
                if !succeeded
                    && plan.kind == Kind::Discard
                    && let (Some(scope), Some(content)) = (&plan.discards, &content)
                {
                    let (top, _) = top_level(gits, folder)?;
                    // A reset writes the index last. The entry says where it was going: an undo goes on from files that
                    // are as HEAD has them.
                    let is_stopped = scope.is_whole_worktree && after.index == before.index;
                    let target = match &before.head.commit {
                        Some(commit) if is_stopped => tree_of(gits, commit)?,
                        _ => None,
                    };
                    is_done = gits.inside(&top, |gits| {
                        !is_same(&before, &after)
                            || !has_content(gits, &top, content, &scope.gone, rules)
                                .unwrap_or_default()
                    });
                    after.index = target.unwrap_or(after.index);
                }
                if is_done {
                    add(file, limits, &before, entry(content, after));
                }
            }
            Ok(())
        }
        Start::Continuing(started) => {
            let completes = plan.completes && succeeded;
            complete(gits, folder, file, limits, completes.then_some(started))
        }
    });
}

/// `content` without the files that are still there. For one, `git clean` leaves a folder in the place of a file that the
/// index has, and a redo would delete what is in it.
fn without_left(
    gits: &mut Gits,
    folder: &str,
    mut content: Content,
    rules: PathRules,
) -> Result<Content, OpsError> {
    let (top, _) = top_level(gits, folder)?;
    let is_left = |path: &str| matches!(look(&top, path, rules), Some(Look::File(_)));
    content.untracked.retain(|file| !is_left(&file.path));
    Ok(content)
}

fn tree_of(gits: &mut Gits, commit: &str) -> Result<Option<String>, OpsError> {
    let tree = format!("{commit}^{{tree}}");
    only_id(&run(gits, &["rev-parse", "-q", "--verify", &tree])?)
}

/// Whether all of `content` is still in the worktree `top`, but for the files that were `gone` before. The gits run
/// there.
fn has_content(
    gits: &mut Gits,
    top: &str,
    content: &Content,
    gone: &[String],
    rules: Rules,
) -> Result<bool, OpsError> {
    let files = content.untracked.iter();
    let files = files.map(|file| match look(top, &file.path, rules.path)? {
        Look::File(file) => Some(file),
        _ => None,
    });
    let Some(files) = files.collect::<Option<Vec<_>>>() else {
        return Ok(false);
    };
    let blobs = content.untracked.iter().map(|file| &file.blob);
    if !hashes(gits, &files)?.iter().eq(blobs) {
        return Ok(false);
    }
    let Some(stash) = &content.stash else {
        return Ok(true);
    };
    let changed = changed_files(gits, top, stash, content, rules)?;
    // Git compares no file that the index does not have, and says that it is missing. No discard touches one, or it is in
    // `untracked`.
    let is_here = |file: &Changed| match kind(&joined(top, &file.path)) {
        EntryKind::Missing => false,
        EntryKind::Folder => file.old == Side::Submodule,
        _ => true,
    };
    let is_as_before =
        |file: &Changed| file.new == Side::Missing && (gone.contains(&file.path) || is_here(file));
    Ok(changed.iter().all(is_as_before))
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

/// Saves what a discard throws away. `None` for a path that an undo would refuse, and when there are too many. An error
/// when git cannot save it, as on a branch without a commit.
fn content(
    gits: &mut Gits,
    folder: &str,
    scope: &Scope,
    limits: Limits,
    rules: PathRules,
) -> Result<Option<Content>, OpsError> {
    let (top, prefix) = top_level(gits, folder)?;
    let from_top = |path: &String| from_top(path, &prefix);
    let paths: Vec<String> = if scope.is_whole_worktree {
        vec![".".into()]
    } else {
        scope.paths.iter().map(from_top).collect()
    };
    let is_safe = |path: &String| path == "." || is_safe_path(path, rules);
    if is_over(paths.len(), limits) || !paths.iter().all(is_safe) {
        return Ok(None);
    }
    gits.inside(&top, |gits| {
        let stash = if paths.is_empty() {
            None
        } else {
            let git = write_command(gits, &["stash", "create"]);
            only_id(&git.run(gits.cancel)?.stdout)?
        };
        let mut files = Vec::new();
        if let Some(scope) = scope.untracked.as_ref().filter(|scope| !scope.is_empty()) {
            let scope: Vec<_> = scope.iter().map(from_top).collect();
            require_no_git_folder(gits, &top, &scope)?;
            match untracked_files(gits, &top, &scope, limits, rules)? {
                Some(untracked) => files = untracked,
                None => return Ok(None),
            }
        }
        let known: Vec<_> = files.iter().map(|file| file.path.clone()).collect();
        let known = Known::new(known.iter().map(|path| &**path));
        let in_the_way = scope.in_the_way.iter();
        for path in in_the_way.filter(|path| !known.has(&top, path, rules)) {
            match look(&top, path, rules) {
                Some(Look::File(file)) => files.push(file),
                _ => return Ok(None),
            }
        }
        if is_over(files.len(), limits) {
            return Ok(None);
        }
        let mut untracked = as_untracked(gits, files)?;
        // The reset runs all the same.
        if let Some(target) = &scope.reset_to {
            let found = in_the_way_of(gits, &top, target, limits, rules);
            untracked = found.unwrap_or_default();
        }
        let removes_untracked = scope.untracked.is_some() || !untracked.is_empty();
        Ok(Some(Content {
            stash,
            paths,
            untracked,
            removes_untracked,
        }))
    })
}

/// `path` of a scope, from the top. The folder of the gits is at `prefix`.
fn from_top(path: &str, prefix: &str) -> String {
    match (path.trim_end_matches('/'), prefix.strip_suffix('/')) {
        (".", None) => ".".into(),
        (".", Some(folder)) => folder.into(),
        (path, _) => format!("{prefix}{path}"),
    }
}

fn as_untracked(gits: &mut Gits, files: Vec<Found>) -> Result<Vec<UntrackedFile>, OpsError> {
    let blobs = hashes(gits, &files)?;
    let files = files.into_iter().zip(blobs);
    let files = files.map(|(file, blob)| UntrackedFile {
        path: file.path,
        blob,
        kind: file.kind,
        directory: file.directory,
    });
    Ok(files.collect())
}

/// The files that git does not track and that a hard reset to `target` deletes to make room.
fn in_the_way_of(
    gits: &mut Gits,
    top: &str,
    target: &str,
    limits: Limits,
    rules: PathRules,
) -> Result<Vec<UntrackedFile>, OpsError> {
    let options = [
        "--no-ext-diff",
        "--no-relative",
        "--ignore-submodules=dirty",
    ];
    let args = [
        &["diff-index"],
        RAW,
        &options,
        &["--end-of-options", target, "--"],
    ];
    let changed = changes(&run(gits, &args.concat())?)?;
    let written = || {
        changed
            .iter()
            .map(|file| (&*file.path, file.old, file.was_link))
    };
    // One that the index does not have is missing here, whatever is in its place.
    let known = changed.iter().filter(|file| file.new != Side::Missing);
    let known = Known::new(known.map(|file| &*file.path));
    if in_the_way(top, written(), &known, rules).files.is_empty() {
        return Ok(Vec::new());
    }
    // Now it takes a listing to tell the user's own files from those that git tracks.
    let tracked = listed_paths(&run(gits, &["ls-files", "-z"])?)?;
    let tracked = Known::new(tracked.iter().map(|path| &**path));
    let paths = in_the_way(top, written(), &tracked, rules).files;
    if is_over(paths.len(), limits) {
        return Ok(Vec::new());
    }
    let files = paths
        .iter()
        .filter_map(|path| match look(top, path, rules)? {
            Look::File(file) => Some(file),
            _ => None,
        });
    as_untracked(gits, files.collect())
}

/// The untracked files in `scope`; `None` as for `content`. A repository in the worktree is none: `git clean` leaves it
/// alone.
fn untracked_files(
    gits: &mut Gits,
    top: &str,
    scope: &[String],
    limits: Limits,
    rules: PathRules,
) -> Result<Option<Vec<Found>>, OpsError> {
    let mut paths = Vec::new();
    for scope in batches(scope) {
        let mut args = vec![
            "--literal-pathspecs",
            "ls-files",
            "-z",
            "--others",
            "--exclude-standard",
            "--",
        ];
        args.extend(scope.iter().map(|path| &**path));
        paths.extend(listed_paths(&run(gits, &args)?)?);
    }
    paths.retain(|path| !path.ends_with('/'));
    if is_over(paths.len(), limits) {
        return Ok(None);
    }
    let mut files = Vec::new();
    for path in paths {
        match look(top, &path, rules) {
            Some(Look::File(file)) => files.push(file),
            // Gone since, or nothing that git would have as a file.
            Some(Look::Missing | Look::Other) => {}
            None => return Ok(None),
        }
    }
    Ok(Some(files))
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
    pub full: String,
    pub kind: FileKind,
    pub directory: Option<bool>,
}

/// What is at `path` in the worktree `top`. `None` when it is not safe, or something else than a plain folder is on the
/// way: git would read through a link there.
pub(super) fn look(top: &str, path: &str, rules: PathRules) -> Option<Look> {
    let full = checked_folders(top, path, false, rules)?;
    let (kind, directory) = match kind(&full) {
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
    blobs(gits, files, &["-w", "--no-filters"])
}

/// Those that `git add` would store, unless `options` of `hash-object` say else.
pub(super) fn blobs(
    gits: &mut Gits,
    files: &[Found],
    options: &[&str],
) -> Result<Vec<String>, OpsError> {
    let mut blobs = vec![String::new(); files.len()];
    let (links, regular): (Vec<_>, Vec<_>) =
        (files.iter().zip(&mut blobs)).partition(|(file, _)| file.kind == FileKind::Symlink);
    let paths: Vec<_> = regular.iter().map(|(file, _)| file.path.clone()).collect();
    let mut regular = regular.into_iter();
    for batch in batches(&paths) {
        let mut args = [&["hash-object"], options, &["--"]].concat();
        args.extend(batch.iter().map(|path| &**path));
        let output = write_command(gits, &args).run(gits.cancel)?.stdout;
        let ids = lines(&output)?;
        if ids.len() != batch.len() {
            return Err(MALFORMED);
        }
        for (id, (_, blob)) in ids.into_iter().zip(regular.by_ref()) {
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
        let mut git = write_command(gits, &[&["hash-object"], options, &["--stdin"]].concat());
        git.stdin = Some(target);
        *blob = only_id(&git.run(gits.cancel)?.stdout)?.ok_or(MALFORMED)?;
    }
    Ok(blobs)
}
