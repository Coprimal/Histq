//! Undo and redo: takes the repository from the state after an operation back to the one before it, or forward again.
//!
//! The journal is a file that anybody can edit, and the repository can have changed since. So everything is checked
//! first, and whatever is in doubt is refused: a refusal changes nothing. What then moves can no longer be cancelled,
//! because nobody could undo half of a step.

use std::cell::OnceCell;
use std::collections::{BTreeSet, HashMap, HashSet};
#[cfg(unix)]
use std::ffi::OsStr;
use std::fs::{self, OpenOptions};
use std::hash::{BuildHasher, RandomState};
use std::io::{self, Write};
use std::path::Path;
use std::slice;

use serde::Deserialize;

use super::file::{self, Change, Limits, update};
use super::record::{
    Found, Look, capture, hashes, head, head_and_top, is_over, is_plain_remote, is_same, look,
};
use super::stash::{MODES, is_one_line, operation_key, path_states, stashes};
use super::{
    Content, Entry, File, FileKind, Head, Kind, Mode, OperationKey, PathState, Snapshot,
    StashedPath, State, UntrackedFile,
};
use crate::base::paths::{PathRules, is_safe_path, is_separator, key, standardized};
use crate::git_env::listings::{Gits, lines, records};
use crate::git_env::signature::{EntryKind, is_same_file};
use crate::ops::autostash::find;
use crate::ops::guards::{
    listed_paths, require_no_links, require_safe, require_writes_inside, top_level,
};
use crate::ops::{
    MALFORMED, OpsError, Repo, Rules, batches, command, is_full_id, run, without_fsmonitor,
    write_command,
};
use crate::process::{GitCommand, GitError, run_together};
use crate::read::log::is_ref_name;
use crate::read::submodules;
use crate::repo_paths::{checked_folders, kind};
use crate::state::{Uuid, rename};

const BRANCHES: &str = "refs/heads/";
const TAGS: &str = "refs/tags/";

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Direction {
    Undo,
    Redo,
}

/// Why an undo or a redo was refused.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum UndoError {
    NothingToUndo,
    NothingToRedo,
    /// HEAD, a branch, the index or a file is not as the operation left it.
    RepositoryChanged,
    OperationInProgress,
    /// Git deleted what the operation needs, as `git gc` does after some time.
    ObjectsMissing,
    /// This path leads out of the worktree or into a `.git`, or is below a link. Or it is a link that is not made again:
    /// with Windows rules one that does not lead down from its own folder. Elsewhere a link may lead anywhere.
    UnsafePath(String),
    /// The history cannot be read, or somebody else wrote it.
    UnreadableJournal,
    /// Windows does not let this user make the link at this path.
    SymlinkNotAllowed(String),
    /// Git does not know the conflict of a resolved file any more.
    ConflictGone,
}

// MARK: - The history

/// The history as undo and redo see it. Reads only, so it may run outside of the lane. Without the entries that a step
/// would skip, the last ones are what undo and redo do next.
pub fn load(repo: &mut Repo) -> Result<State, OpsError> {
    let mut state = read(repo.journal, repo.limits)?;
    // The history is read after each status, so git is asked only when there is something to ask for.
    if let Some(resolves) = &state.resolves {
        let operation = operation_key(&mut repo.gits, repo.folder);
        if operation.ok().flatten().as_ref() != Some(&resolves.operation) {
            state.resolves = None;
        }
    }
    drop_stale(&mut repo.gits, &mut state.undo, Direction::Undo)?;
    drop_stale(&mut repo.gits, &mut state.redo, Direction::Redo)?;
    Ok(state)
}

/// All that the file holds, also what a step would skip.
pub fn read(journal: Option<&Path>, limits: Limits) -> Result<State, OpsError> {
    let Some(file) = journal else {
        return Ok(State::default());
    };
    file::load(file, limits).map_err(|_| UndoError::UnreadableJournal.into())
}

/// Drops the last entries that staged or unstaged something when the index has changed since, for example in a
/// terminal, and gives their ids. They have nothing but the index, and a refusal would block all entries below them.
fn drop_stale(
    gits: &mut Gits,
    entries: &mut Vec<Entry>,
    direction: Direction,
) -> Result<Vec<Uuid>, OpsError> {
    let mut dropped = Vec::new();
    while let Some(entry) = entries.last()
        && matches!(entry.kind, Kind::Stage | Kind::Unstage)
    {
        let (from, _) = ends(entry, direction);
        // One that is no id is refused later.
        if !is_full_id(&from.index) || !index_differs(gits, &from.index)? {
            break;
        }
        dropped.push(entry.id);
        entries.pop();
    }
    Ok(dropped)
}

/// Also when git does not have the tree any more.
fn index_differs(gits: &mut Gits, tree: &str) -> Result<bool, OpsError> {
    let args = [
        "diff-index",
        "--cached",
        "--quiet",
        "--ignore-submodules=none",
        tree,
        "--",
    ];
    let mut git = command(gits, &args, &[0, 1]);
    without_fsmonitor(&mut git);
    match git.run(gits.cancel) {
        Ok(output) => Ok(output.exit_code != 0),
        Err(GitError::Failed { .. }) => Ok(true),
        Err(error) => Err(error.into()),
    }
}

/// Where a step starts and where it ends.
fn ends(entry: &Entry, direction: Direction) -> (&Snapshot, &Snapshot) {
    match direction {
        Direction::Undo => (&entry.after, &entry.before),
        Direction::Redo => (&entry.before, &entry.after),
    }
}

/// Undoes the last operation, or redoes the one that was undone last, and gives its entry. The caller has the turn in
/// the lane. While an operation is in progress only the files that were resolved in it are undone and redone. The
/// entry stays where it was when the step fails.
pub fn step(repo: &mut Repo, direction: Direction) -> Result<Entry, OpsError> {
    checked_step(repo, direction).map_err(|error| match error {
        OpsError::PathInsideLink(path)
        | OpsError::UnreadablePath(path)
        | OpsError::UnsafePath(path) => UndoError::UnsafePath(path).into(),
        error => error,
    })
}

fn checked_step(repo: &mut Repo, direction: Direction) -> Result<Entry, OpsError> {
    let mut state = read(repo.journal, repo.limits)?;
    let operation = operation_key(&mut repo.gits, repo.folder)?;
    let (undo, redo) = if operation.is_some() {
        let resolves = state.resolves.take();
        let resolves = resolves.filter(|resolves| Some(&resolves.operation) == operation.as_ref());
        let resolves = resolves.ok_or(UndoError::OperationInProgress)?;
        (resolves.undo, resolves.redo)
    } else {
        (state.undo, state.redo)
    };
    let (mut entries, nothing) = match direction {
        Direction::Undo => (undo, UndoError::NothingToUndo),
        Direction::Redo => (redo, UndoError::NothingToRedo),
    };
    let stale = drop_stale(&mut repo.gits, &mut entries, direction)?;
    let mut entry = entries.pop().ok_or(nothing)?;
    validate(repo, &entry)?;
    // Resolved files have lists of their own.
    if operation.is_some() != (entry.kind == Kind::Resolve) {
        return refused(UndoError::UnreadableJournal);
    }
    match entry.kind {
        Kind::Resolve => step_resolve(repo, direction, &mut entry)?,
        Kind::StashSave | Kind::StashDrop | Kind::StashApply | Kind::StashPop => {
            step_stash(repo, direction, &entry)?;
        }
        _ => step_snapshot(repo, direction, &entry)?,
    }
    save(repo, direction, entry, &stale, operation.as_ref())
}

/// Moves `entry` to the other list of the history, without the `stale` entries that stood above it.
fn save(
    repo: &Repo,
    direction: Direction,
    entry: Entry,
    stale: &[Uuid],
    operation: Option<&OperationKey>,
) -> Result<Entry, OpsError> {
    let Some(file) = repo.journal else {
        return Ok(entry);
    };
    let saved = update(file, repo.limits, |state| {
        if state.resolves.as_ref().map(|resolves| &resolves.operation) != operation {
            state.resolves = None;
        }
        let (undo, redo) = match (&mut state.resolves, operation) {
            (Some(resolves), _) => (&mut resolves.undo, &mut resolves.redo),
            (None, None) => (&mut state.undo, &mut state.redo),
            (None, Some(_)) => return Change::Nothing,
        };
        let (from, to, change) = match direction {
            Direction::Undo => (undo, redo, Change::Other),
            Direction::Redo => (redo, undo, Change::NewEntry),
        };
        from.retain(|other| other.id != entry.id && !stale.contains(&other.id));
        to.push(entry.clone());
        change
    });
    saved.map_err(|error| disk_error(&file.to_string_lossy(), &error))?;
    Ok(entry)
}

fn refused<T>(why: UndoError) -> Result<T, OpsError> {
    Err(why.into())
}

fn disk_error(path: &str, error: &io::Error) -> OpsError {
    OpsError::Disk {
        path: path.into(),
        error: error.to_string(),
    }
}

// MARK: - Is it one of ours?

/// Every name, id and path of `entry` must be as a recording writes it, before git or the disk gets any of them.
fn validate(repo: &Repo, entry: &Entry) -> Result<(), OpsError> {
    let snapshots = [&entry.before, &entry.after];
    let refs = || snapshots.iter().flat_map(|snapshot| &snapshot.refs);
    let heads = || snapshots.iter().map(|snapshot| &snapshot.head);
    let paths = entry.paths.as_deref().unwrap_or_default();
    let states = || paths.iter().flat_map(|path| [&path.before, &path.after]);

    let mut ids: Vec<_> = snapshots.iter().map(|snapshot| &snapshot.index).collect();
    ids.extend(heads().filter_map(|head| head.commit.as_ref()));
    ids.extend(refs().filter_map(|value| value.oid.as_ref()));
    ids.extend(entry.stash.iter().map(|stash| &stash.hash));
    ids.extend(states().flat_map(blobs));
    if let Some(content) = &entry.content {
        ids.extend(&content.stash);
        ids.extend(content.untracked.iter().map(|file| &file.blob));
    }
    let has_own_ids = ids.iter().all(|id| is_full_id(id));

    let is_mode = |mode: &str| MODES.contains(&mode.as_bytes());
    let mut modes = states().filter_map(|state| state.index.as_ref());
    let has_own_modes = modes.all(|index| is_mode(&index.mode));
    let has_own_message = (entry.stash.as_ref()).is_none_or(|stash| is_one_line(&stash.message));
    let is_each_path_once = is_each_once(paths.iter().map(|path| &path.path));
    let mut names = snapshots.iter().map(|snapshot| &snapshot.refs);
    let is_each_ref_once = names.all(|refs| is_each_once(refs.iter().map(|value| &value.name)));
    let mut counts = vec![paths.len()];
    if let Some(content) = &entry.content {
        counts.extend([content.paths.len(), content.untracked.len()]);
    }
    // With another mode git would leave the files alone when it moves the index.
    let has_own_content = entry.content.is_some() == (entry.mode == Mode::Discard);
    // Both were read at once.
    let is_on_its_branch = |snapshot: &&Snapshot| {
        let head = &snapshot.head;
        let mut refs = snapshot.refs.iter();
        let branch = refs.find(|value| Some(&value.name) == head.reference.as_ref());
        branch.is_none_or(|branch| branch.oid == head.commit)
    };
    let has_own_heads = snapshots.iter().all(is_on_its_branch);
    let has_few_paths = !counts.iter().any(|&count| is_over(count, repo.limits));
    if !(has_own_ids
        && has_own_modes
        && has_own_message
        && has_own_content
        && has_own_heads
        && is_each_path_once
        && is_each_ref_once
        && has_few_paths)
    {
        return refused(UndoError::UnreadableJournal);
    }

    let mut written: Vec<_> = paths.iter().map(|path| path.path.clone()).collect();
    if let Some(content) = &entry.content {
        let tracked = content.paths.iter().filter(|path| *path != ".");
        written.extend(tracked.cloned());
        written.extend(content.untracked.iter().map(|file| file.path.clone()));
    }
    require_safe(&written, repo.rules.path)?;

    // A discard that moves the index takes all files.
    let is_whole = |content: &Content| content.paths.iter().any(|path| path == ".");
    let moves_index = entry.before.index != entry.after.index;
    if moves_index && !entry.content.as_ref().is_none_or(is_whole) {
        return refused(UndoError::UnreadableJournal);
    }

    // No worktree has a file and something below it, but as long as both are missing nothing shows it, and a step would
    // fail halfway.
    let stashed = paths.iter().map(|path| &*path.path).collect();
    if let Some(path) = below_another(stashed, repo.rules.path) {
        return refused(UndoError::UnsafePath(path.into()));
    }
    let content = entry.content.iter();
    let untracked = content.flat_map(|content| &content.untracked);
    let untracked = untracked.map(|file| &*file.path).collect();
    if below_another(untracked, repo.rules.path).is_some() {
        return refused(UndoError::UnreadableJournal);
    }

    let branches: BTreeSet<_> = heads().filter_map(|head| head.reference.as_ref()).collect();
    let mut names: BTreeSet<_> = refs().map(|value| &value.name).collect();
    if !branches.iter().all(|name| name.starts_with(BRANCHES)) {
        return refused(UndoError::UnreadableJournal);
    }
    names.extend(branches);
    if !names.into_iter().all(|name| is_branch_or_tag(name)) {
        return refused(UndoError::UnreadableJournal);
    }
    for upstream in refs().filter_map(|value| value.upstream.as_ref()) {
        let is_ours = is_plain_remote(&upstream.remote)
            && upstream.merge.starts_with(BRANCHES)
            && is_ref_name(&upstream.merge);
        if !is_ours {
            return refused(UndoError::UnreadableJournal);
        }
    }
    Ok(())
}

fn is_each_once<'a>(mut names: impl Iterator<Item = &'a String>) -> bool {
    let mut seen = HashSet::new();
    names.all(|name| seen.insert(name))
}

/// The first of `paths` that is below another one.
fn below_another(paths: Vec<&str>, rules: PathRules) -> Option<&str> {
    let key = |path: &str| key(&standardized(path, rules), rules);
    let keys: HashSet<_> = paths.iter().map(|path| key(path)).collect();
    let mut paths = paths.into_iter();
    paths.find(|path| folders_of(&key(path), rules).any(|folder| keys.contains(folder)))
}

/// The folders on the way to `path`, from the top down.
pub(super) fn folders_of(path: &str, rules: PathRules) -> impl Iterator<Item = &str> {
    let ends = path.match_indices(move |c| is_separator(c, rules));
    ends.map(|(end, _)| &path[..end])
}

fn blobs(state: &PathState) -> impl Iterator<Item = &String> {
    let index = state.index.iter().map(|index| &index.blob);
    index.chain(state.file.iter().map(|file| &file.blob))
}

/// Whether `name` is the full name of a branch or a tag that git would make. No such name has a space or a line feed,
/// which would end it in the input of `update-ref`.
fn is_branch_or_tag(name: &str) -> bool {
    let branch = name.strip_prefix(BRANCHES).filter(|name| *name != "HEAD");
    let Some(short) = branch.or_else(|| name.strip_prefix(TAGS)) else {
        return false;
    };
    !short.starts_with('-') && is_ref_name(name)
}

/// Whether git still has all `objects`, each with its type if that is known.
fn require_objects(gits: &mut Gits, objects: &[(&String, Option<&str>)]) -> Result<(), OpsError> {
    let mut git = command(gits, &["cat-file", "--batch-check=%(objecttype)"], &[0]);
    let input: String = objects.iter().map(|(id, _)| format!("{id}\n")).collect();
    git.stdin = Some(input.into());
    let output = git.run(gits.cancel)?.stdout;
    let found = lines(&output)?;
    if found.iter().any(|line| line.ends_with(b" missing")) {
        return refused(UndoError::ObjectsMissing);
    }
    let is_right = |(line, (_, expected)): (&&[u8], &(_, Option<&str>))| {
        expected.is_none_or(|expected| *line == expected.as_bytes())
    };
    if found.len() != objects.len() || !found.iter().zip(objects).all(is_right) {
        return refused(UndoError::UnreadableJournal);
    }
    Ok(())
}

// MARK: - HEAD, refs, index and files

fn step_snapshot(repo: &mut Repo, direction: Direction, entry: &Entry) -> Result<(), OpsError> {
    let (from, to) = ends(entry, direction);
    let (folder, rules) = (repo.folder, repo.rules);
    let gits = &mut repo.gits;
    let mut names: Vec<_> = to.refs.iter().map(|value| value.name.clone()).collect();
    // The entry of a checkout has only the branch that HEAD was on.
    let unlisted = to.head.reference.clone();
    let unlisted = unlisted.filter(|name| !names.contains(name));
    names.extend(unlisted.clone());
    let content = entry.content.as_ref();
    let lists_moved = from.index != to.index
        && match entry.mode {
            Mode::Index => false,
            Mode::Carry => rules.links == submodules::Links::Refuse,
            Mode::Discard => true,
        };
    let found = if content.is_some() || lists_moved {
        head_and_top(gits, folder)
    } else {
        head(gits).map(|head| (head, folder.into()))
    };
    let found = found.and_then(|(head, top)| {
        // The branch that HEAD is on was read with it.
        let of_head = head.reference.clone().zip(head.commit.clone());
        let ids = of_head.into_iter().collect();
        Ok((capture(gits, &names, &[], head, ids)?, top))
    });
    let (mut now, top) = match found {
        // The index has conflicts.
        Err(OpsError::Git(GitError::Failed { .. })) => {
            return refused(UndoError::RepositoryChanged);
        }
        found => found?,
    };
    let unlisted = unlisted.and_then(|_| now.refs.pop());
    // A commit leaves the index alone, so what was staged since stays staged. The files of a discard are compared with
    // the index, so that one has to be the same.
    if entry.before.index == entry.after.index && content.is_none() {
        now.index.clone_from(&from.index);
    }
    let is_expected = match content {
        Some(_) => is_between(&now, from, to),
        None => is_same(&now, from),
    };
    // On another commit the branch would get the files of this one, and the next commit would revert it.
    if !is_expected || unlisted.is_some_and(|branch| branch.oid != to.head.commit) {
        return refused(UndoError::RepositoryChanged);
    }

    let restored = content.filter(|_| direction == Direction::Undo);
    // Before the listings below, which read them.
    let trees = [&from.index, &to.index];
    let mut objects: Vec<_> = trees.map(|id| (id, Some("tree"))).into();
    objects.extend(to.head.commit.iter().map(|id| (id, Some("commit"))));
    objects.extend(to.refs.iter().filter_map(|value| {
        let is_branch = value.name.starts_with(BRANCHES);
        Some((value.oid.as_ref()?, is_branch.then_some("commit")))
    }));
    if let Some(content) = restored {
        objects.extend(content.stash.iter().map(|id| (id, Some("commit"))));
        objects.extend((content.untracked.iter()).map(|file| (&file.blob, Some("blob"))));
    }
    require_objects(gits, &objects)?;

    let (work, links) = gits.inside(&top, |gits| {
        let moved = if lists_moved {
            moved_files(gits, &top, &from.index, &to.index, rules)?
        } else {
            Vec::new()
        };
        let work = match content {
            Some(content) => {
                let indexes = (&*now.index, &*from.index, &*to.index);
                check_files(gits, &top, direction, indexes, content, moved, rules)?
            }
            None => Work::default(),
        };
        let files = restored.into_iter().flat_map(|content| &content.untracked);
        let links = link_targets(gits, files.cloned(), rules.path)?;
        Ok::<_, OpsError>((work, links))
    })?;

    let verb = match direction {
        Direction::Undo => "undo",
        Direction::Redo => "redo",
    };
    let kind = serde_json::to_string(&entry.kind).unwrap_or_default();
    let message = format!("Histq: {verb} {}", kind.trim_matches('"'));
    let moves_index = now.index != to.index;
    // When it stops halfway, the next step goes on from there.
    repo.without_cancel(|gits| {
        if let Some(content) = content.filter(|_| direction == Direction::Redo) {
            // First, so that the files are clean when the index moves.
            gits.inside(&top, |gits| discard(gits, &top, content, &work, rules.path))?;
        }
        if moves_index {
            let args: &[&str] = match entry.mode {
                Mode::Index => &["read-tree", &to.index],
                // With `-u` it writes over ignored files. Before a discard they were looked for; else it is as with
                // every checkout.
                Mode::Carry | Mode::Discard => &["read-tree", "-m", "-u", &from.index, &to.index],
            };
            write_command(gits, args).run(gits.cancel)?;
        }
        move_refs(gits, &now, to, &message)?;
        move_head(gits, &now.head, &to.head, &message)?;
        if let Some(content) = restored {
            gits.inside(&top, |gits| {
                let mut work = work;
                if moves_index && let Some(stash) = &content.stash {
                    work.changed = changed_files(gits, &top, stash, content, rules)?;
                }
                restore(gits, &top, content, &work, &links, rules.path)
            })?;
        }
        Ok(())
    })
}

/// Whether HEAD, each ref and the index are where a step starts or, after one that stopped halfway, where it ends.
fn is_between(now: &Snapshot, from: &Snapshot, to: &Snapshot) -> bool {
    let mut refs = now.refs.iter().zip(&from.refs).zip(&to.refs);
    let is_one = |now: &Option<String>, from, to| now == from || now == to;
    let (head, old, new) = (&now.head, &from.head, &to.head);
    from.refs.len() == to.refs.len()
        && refs
            .all(|((now, from), to)| from.name == to.name && is_one(&now.oid, &from.oid, &to.oid))
        && is_one(&head.reference, &old.reference, &new.reference)
        && is_one(&head.commit, &old.commit, &new.commit)
        && [&from.index, &to.index].contains(&&now.index)
}

/// One transaction, in which git compares each old value again. Then the upstream of each branch that comes back, and
/// the config of each that goes.
fn move_refs(
    gits: &mut Gits,
    from: &Snapshot,
    to: &Snapshot,
    message: &str,
) -> Result<(), OpsError> {
    let old = |name: &str| {
        let mut refs = from.refs.iter();
        refs.find(|value| value.name == name)?.oid.as_ref()
    };
    let mut commands = String::new();
    for value in &to.refs {
        let name = &value.name;
        commands += &match (old(name), &value.oid) {
            (Some(old), None) => format!("delete {name} {old}\n"),
            (None, Some(new)) => format!("create {name} {new}\n"),
            (Some(old), Some(new)) if old != new => format!("update {name} {new} {old}\n"),
            _ => continue,
        };
    }
    if commands.is_empty() {
        return Ok(());
    }
    let mut git = write_command(gits, &["update-ref", "-m", message, "--stdin"]);
    git.stdin = Some(commands.into());
    git.run(gits.cancel)?;

    for value in &to.refs {
        let Some(branch) = value.name.strip_prefix(BRANCHES) else {
            continue;
        };
        let section = format!("branch.{branch}");
        match (old(&value.name), &value.oid, &value.upstream) {
            (Some(_), None, _) => {
                // Most have none, and the branch is gone in any case.
                let args = ["config", "--remove-section", &section];
                let _ = write_command(gits, &args).run(gits.cancel);
            }
            (None, Some(_), Some(upstream)) => {
                for (variable, text) in [("remote", &upstream.remote), ("merge", &upstream.merge)] {
                    let args = ["config", &format!("{section}.{variable}"), text];
                    write_command(gits, &args).run(gits.cancel)?;
                }
            }
            _ => {}
        }
    }
    Ok(())
}

fn move_head(gits: &mut Gits, from: &Head, to: &Head, message: &str) -> Result<(), OpsError> {
    let args = match (&to.reference, &to.commit) {
        (Some(name), _) if from.reference.as_ref() != Some(name) => {
            ["symbolic-ref", "-m", message, "HEAD", name].to_vec()
        }
        (None, Some(commit)) if from != to => {
            ["update-ref", "--no-deref", "-m", message, "HEAD", commit].to_vec()
        }
        _ => return Ok(()),
    };
    write_command(gits, &args).run(gits.cancel)?;
    Ok(())
}

// MARK: - The files of a discard

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Side {
    Missing,
    File,
    Submodule,
}

/// A path that is not the same on both sides of a listing. The later one is the worktree or the index to move to.
pub(super) struct Changed {
    pub path: String,
    pub old: Side,
    pub new: Side,
    pub was_link: bool,
    old_blob: String,
}

pub(super) const RAW: &[&str] = &["--raw", "--no-abbrev", "-z", "--no-renames"];

pub(super) fn side(mode: &str) -> Side {
    match mode {
        "000000" => Side::Missing,
        "160000" => Side::Submodule,
        _ => Side::File,
    }
}

pub(super) fn is_link(mode: &str) -> bool {
    mode == "120000"
}

/// What a listing with `RAW` has: `:<mode> <mode> <id> <id> <letter>`, then the path.
pub(super) fn changes(output: &[u8]) -> Result<Vec<Changed>, OpsError> {
    let records = listed_paths(output)?;
    let changes = records.chunks(2).map(|change| {
        let [fields, path] = change else {
            return Err(MALFORMED);
        };
        let fields: Vec<_> = fields.split(' ').collect();
        let [old, new, old_blob, ..] = fields[..] else {
            return Err(MALFORMED);
        };
        let old = old.strip_prefix(':').ok_or(MALFORMED)?;
        Ok(Changed {
            path: path.clone(),
            old: side(old),
            new: side(new),
            was_link: is_link(old),
            old_blob: old_blob.into(),
        })
    });
    changes.collect()
}

pub(super) fn refuse_links<'a>(
    top: &str,
    paths: impl Iterator<Item = &'a str>,
    rules: Rules,
) -> Result<(), OpsError> {
    match rules.links {
        submodules::Links::Refuse => require_no_links(top, paths, rules.path),
        submodules::Links::Inside => Ok(()),
    }
}

/// The files that `read-tree` changes when the index goes from `from` to `to`.
fn moved_files(
    gits: &mut Gits,
    top: &str,
    from: &str,
    to: &str,
    rules: Rules,
) -> Result<Vec<Changed>, OpsError> {
    let listing = ["--no-relative", from, to];
    let moved = changes(&run(gits, &[&["diff-tree", "-r"], RAW, &listing].concat())?)?;
    refuse_links(top, moved.iter().map(|file| &*file.path), rules)?;
    Ok(moved)
}

/// The files of `content.paths` in the worktree that are not as `stash` has them.
pub(super) fn changed_files(
    gits: &mut Gits,
    top: &str,
    stash: &str,
    content: &Content,
    rules: Rules,
) -> Result<Vec<Changed>, OpsError> {
    // Without a path git would list all files.
    if content.paths.is_empty() {
        return Ok(Vec::new());
    }
    let output = diff_command(gits, Some(stash), content).run(gits.cancel)?;
    listed_changes(&output.stdout, top, content, rules)
}

/// Lists the files of `content.paths` in the worktree that are not as `source` has them: a stash, or else the index.
fn diff_command(gits: &mut Gits, source: Option<&str>, content: &Content) -> GitCommand {
    let mut args = [&["--literal-pathspecs", "diff"], RAW].concat();
    args.extend(["--no-ext-diff", "--no-relative"]);
    args.extend(source);
    args.push("--");
    args.extend(pathspecs(content));
    command(gits, &args, &[0])
}

/// The paths of `content` for a git, or all when no command line holds them. `sort_out` does the rest then.
fn pathspecs(content: &Content) -> Vec<&str> {
    match batches(&content.paths)[..] {
        [] | [_] => content.paths.iter().map(|path| &**path).collect(),
        _ => vec!["."],
    }
}

/// Keeps what is at the paths of `content`, or in a folder there.
fn sort_out<T>(listed: &mut Vec<T>, path: impl Fn(&T) -> &str, content: &Content, rules: Rules) {
    if batches(&content.paths).len() > 1 {
        let paths: HashSet<_> = content.paths.iter().map(|path| &**path).collect();
        listed.retain(|item| {
            let mut folders = folders_of(path(item), rules.path);
            paths.contains(path(item)) || folders.any(|folder| paths.contains(folder))
        });
    }
}

/// The files in the `output` of a `diff_command`. The paths come from the journal and, below them, from the index and the
/// stash: a repository made by hand can have some there that git would write outside of the worktree.
fn listed_changes(
    output: &[u8],
    top: &str,
    content: &Content,
    rules: Rules,
) -> Result<Vec<Changed>, OpsError> {
    let mut changed = changes(output)?;
    sort_out(&mut changed, |file| &file.path, content, rules);
    let names: Vec<_> = changed.iter().map(|file| file.path.clone()).collect();
    require_safe(&names, rules.path)?;
    let paths = content.paths.iter().filter(|path| *path != ".");
    refuse_links(top, paths.chain(&names).map(|path| &**path), rules)?;
    // Git leaves the folder of a submodule alone, whatever is in it.
    changed.retain(|file| (file.old, file.new) != (Side::Submodule, Side::Submodule));
    Ok(changed)
}

/// The letter of a file says whether a listing compares it.
type Letters = HashMap<String, String>;

/// The tracked files of `content.paths`, then those in the worktree that are not as the index has them, then those that
/// are not as the stash has them. In a large worktree each takes a while, so the gits run at once.
fn tracked_and_changed(
    gits: &mut Gits,
    top: &str,
    content: &Content,
    rules: Rules,
) -> Result<(Letters, Vec<Changed>, Vec<Changed>), OpsError> {
    if content.paths.is_empty() {
        return Ok((Letters::new(), Vec::new(), Vec::new()));
    }
    let mut listing = vec!["--literal-pathspecs", "ls-files", "-v", "-z", "--"];
    listing.extend(pathspecs(content));
    let listing = command(gits, &listing, &[0]);
    let index = diff_command(gits, None, content);
    let stash = (content.stash.as_deref()).map(|stash| diff_command(gits, Some(stash), content));
    let (listing, index, stash) = run_together(
        gits.cancel,
        |cancel| listing.run(cancel),
        |cancel| index.run(cancel),
        |cancel| stash.map(|git| git.run(cancel)).transpose(),
    )?;
    let tracked = records(&listing.stdout)?.into_iter().filter_map(|file| {
        // One that is not UTF-8 is in no entry.
        let (letter, path) = str::from_utf8(file).ok()?.split_once(' ')?;
        Some((path.into(), letter.into()))
    });
    let mut tracked: Vec<(String, String)> = tracked.collect();
    sort_out(&mut tracked, |(path, _)| path, content, rules);
    let index = listed_changes(&index.stdout, top, content, rules)?;
    let stash = match stash {
        Some(output) => listed_changes(&output.stdout, top, content, rules)?,
        None => Vec::new(),
    };
    Ok((tracked.into_iter().collect(), index, stash))
}

/// What is left to do for the files of a discard.
#[derive(Default)]
struct Work {
    /// The tracked files that are not as the step leaves them.
    changed: Vec<Changed>,
    /// Those that `read-tree` takes out of the index and the worktree, and that no other file takes the place of.
    taken_out: HashSet<String>,
    /// The files that git does not track and that are there as they were before the discard.
    present: HashSet<String>,
    /// Those that a reset wrote before it was stopped, and that the index does not have.
    written: Vec<String>,
}

/// Each file must be as the discard found it or as it left it: a step that stopped halfway leaves some of both. All that
/// a step writes over or deletes must be in git or in the entry. The index is at `index` and goes from `from` to `to`,
/// for which `read-tree` changes the `moved` files.
fn check_files(
    gits: &mut Gits,
    top: &str,
    direction: Direction,
    (index, from, to): (&str, &str, &str),
    content: &Content,
    moved: Vec<Changed>,
    rules: Rules,
) -> Result<Work, OpsError> {
    let is_undo = direction == Direction::Undo;
    let (tracked, from_index, from_stash) = tracked_and_changed(gits, top, content, rules)?;
    let all_rules = rules;
    let rules = rules.path;
    // Git can have been told to overlook a file. One that a sparse checkout leaves away is not there to lose.
    let is_compared = |path: &str| match tracked.get(path).map(|letter| &**letter) {
        Some("H") => true,
        Some("S") => matches!(look(top, path, rules), Some(Look::Missing)),
        _ => false,
    };
    let recorded: HashSet<_> = content.untracked.iter().map(|file| &*file.path).collect();
    let places = places(content, rules);

    // `stash create` does not see that a file is gone which was only staged. It cannot come back below a recorded file.
    let is_below_recorded = |file: &&Changed| {
        file.new == Side::Missing
            && folders_of(&file.path, rules).any(|folder| recorded.contains(folder))
    };
    if from != to
        && let Some(file) = from_stash.iter().find(is_below_recorded)
    {
        return refused(UndoError::UnsafePath(file.path.clone()));
    }

    // A file is as the index or as the stash has it, or it made room for a recorded one, which `stash create` does not
    // see either.
    let unlike_stash: HashSet<_> = from_stash.iter().map(|file| &*file.path).collect();
    let is_known = |file: &Changed| {
        let path = &*file.path;
        content.stash.is_some()
            && (!unlike_stash.contains(path) || file.new == Side::Missing && places.contains(path))
    };
    // A reset that was stopped has not written the index yet, and its files are as the commit has them. Without a stash
    // nothing was there to discard, and nothing would bring the files back.
    let is_stopped = is_undo && index == to && from != to && content.stash.is_some();
    let unlike_from = if is_stopped && !from_index.iter().all(is_known) {
        let changed = changed_files(gits, top, from, content, all_rules)?.into_iter();
        // Git takes the folder of a submodule for missing when the index has a file there.
        let changed = changed
            .filter(|file| file.old != Side::Submodule || !is_empty_folder(top, &file.path, rules));
        Some(changed.map(|file| file.path).collect::<HashSet<_>>())
    } else {
        None
    };
    let is_reset = |file: &Changed| {
        // Git deletes a file before it writes the new one.
        let is_gone = (file.old, file.new) == (Side::File, Side::Missing);
        let is_like = |unlike: &HashSet<String>| is_gone || !unlike.contains(&file.path);
        unlike_from.as_ref().is_some_and(is_like)
            && (file.new != Side::Missing
                || has_room(top, &file.path, &Known::new([]), rules)
                || is_empty_folder(top, &file.path, rules))
    };
    let is_in_git = |file: &Changed| match (file.old, file.new) {
        (_, Side::Missing) => true,
        (Side::File, Side::Submodule) => is_empty_folder(top, &file.path, rules),
        _ => is_compared(&file.path),
    };
    // Git would not bring back a file that it was told to overlook, and `read-tree` stops at one that was edited.
    let is_overlooked = |path: &str| tracked.contains_key(path) && !is_compared(path);
    if !(from_index.iter()).all(|file| is_known(file) || is_reset(file))
        || !from_stash.iter().all(is_in_git)
        || places.iter().any(|path| is_overlooked(path))
        || moved.iter().any(|file| is_overlooked(&file.path))
    {
        return refused(UndoError::RepositoryChanged);
    }

    // Those that nobody has in git must be the recorded ones.
    let (mut blobs, mut files) = (Vec::new(), Vec::new());
    let new = from_stash.iter().filter(|file| file.old == Side::Missing);
    let new = Known::new(new.map(|file| &*file.path));
    let lost = moved.iter().filter(|file| file.new == Side::Missing);
    let leaving = lost.clone().map(|file| &*file.path);
    let leaving = Known::new(leaving.filter(|path| tracked.contains_key(*path)));
    let is_link = |kind| kind == FileKind::Symlink;
    // A reset that was stopped has written some of these as the commit has them.
    let resets = lost
        .clone()
        .filter(|file| is_stopped && file.old == Side::File);
    let resets: HashMap<_, _> = resets.map(|file| (&*file.path, file)).collect();
    let reset_blob = |path: &str, found: &Found| {
        let file = resets.get(path)?;
        (file.was_link == is_link(found.kind)).then_some(&file.old_blob)
    };
    for file in &content.untracked {
        let is_fine = match look(top, &file.path, rules) {
            None => match on_the_way(top, &file.path, rules) {
                Some((folder, EntryKind::File)) => is_compared(folder),
                _ => return Err(OpsError::UnsafePath(file.path.clone())),
            },
            Some(Look::Missing) => true,
            // Git was told to forget it, and the discard brought it back, maybe with other letters.
            Some(Look::File(_))
                if tracked.contains_key(&file.path) || leaving.has(top, &file.path, rules) =>
            {
                true
            }
            Some(Look::File(found)) => {
                let is_same = is_link(found.kind) == is_link(file.kind)
                    && found.directory.unwrap_or(false) == file.directory.unwrap_or(false);
                blobs.push([
                    is_same.then_some(&file.blob),
                    reset_blob(&file.path, &found),
                ]);
                files.push(found);
                true
            }
            Some(Look::Other) => has_only(top, &file.path, &new, rules),
        };
        if !is_fine {
            return refused(UndoError::RepositoryChanged);
        }
    }
    let coming = moved.iter().filter(|file| file.new != Side::Missing);
    let coming = coming.map(|file| &*file.path);
    let coming = Known::new(coming.chain(recorded.iter().copied()));
    let lost = lost.filter(|file| !coming.has(top, &file.path, rules));
    let mut taken_out: HashSet<_> = lost.map(|file| file.path.clone()).collect();
    // Git was told to forget these too. They are gone only when `read-tree` was here before.
    let missing = from_stash
        .iter()
        .filter(|file| is_undo && file.new == Side::Missing);
    let forgotten = missing.filter(|file| taken_out.contains(&file.path));
    for file in forgotten.filter(|file| !places.contains(&*file.path)) {
        let sides = (file.new, file.old);
        match look(top, &file.path, rules) {
            _ if can_write(top, &file.path, sides, &Known::new([]), rules) => {}
            Some(Look::File(found)) => {
                blobs.push([Some(&file.old_blob), None]);
                files.push(found);
            }
            _ => return refused(UndoError::RepositoryChanged),
        }
    }
    // Only once a redo has discarded the files does it move the index, which takes the files away that it loses. When the
    // user moved it instead, they are still there, and the next step would find them in its way. But a folder that it
    // wrote files into is its own.
    let written = moved.iter().filter(|file| file.new != Side::Missing);
    let written: HashSet<_> = written
        .flat_map(|file| folders_of(&file.path, rules))
        .collect();
    let mut is_left = |file: &Changed| match look(top, &file.path, rules) {
        // An undo that stopped later can have put it back from the stash.
        Some(Look::File(_)) if is_undo && unlike_stash.contains(&*file.path) => false,
        Some(Look::File(found)) => match reset_blob(&file.path, &found) {
            Some(blob) => {
                blobs.push([None, Some(blob)]);
                files.push(found);
                false
            }
            None => true,
        },
        // The folder of a submodule stays.
        Some(Look::Other) => {
            !is_undo && file.old != Side::Submodule && !written.contains(&*file.path)
        }
        _ => false,
    };
    let mut lost = moved.iter().filter(|file| taken_out.contains(&file.path));
    if index == to && (!is_undo && from != to && !from_index.is_empty() || lost.any(&mut is_left)) {
        return refused(UndoError::RepositoryChanged);
    }
    // This stores them again too, just before a redo throws them away.
    let (mut present, mut reset_files) = (HashSet::new(), Vec::new());
    let found = hashes(gits, &files)?;
    for ((file, found), [own, reset]) in files.into_iter().zip(&found).zip(blobs) {
        if own == Some(found) {
            present.insert(file.path);
        } else if let Some(blob) = reset
            && (blob == found || is_checked_out(gits, &file, blob)?)
        {
            reset_files.push(file.path);
        } else {
            return refused(UndoError::RepositoryChanged);
        }
    }

    let compared = tracked.iter().filter(|(_, letter)| *letter == "H");
    let mut going: HashSet<_> = compared.map(|(path, _)| &**path).collect();
    let mut writes = Vec::new();
    if !is_undo {
        let changed = from_index.iter();
        writes.extend(changed.map(|file| (&file.path, (file.new, file.old))));
        // With their folders: a redo that stopped leaves those empty.
        going.extend(places.iter().filter(|_| content.removes_untracked));
    }
    if index != to {
        writes.extend(moved.iter().map(|file| (&file.path, (file.old, file.new))));
    }
    let going = Known::new(going);
    if !(writes.iter()).all(|(path, sides)| can_write(top, path, *sides, &going, rules)) {
        return refused(UndoError::RepositoryChanged);
    }
    // The reset took these out instead.
    let reset = from_index.iter().filter(|file| file.new == Side::Missing);
    let reset = reset.filter(|file| !is_known(file) && is_reset(file));
    taken_out.extend(reset.map(|file| file.path.clone()));
    Ok(Work {
        changed: if is_undo { from_stash } else { from_index },
        present,
        taken_out,
        written: reset_files,
    })
}

/// Whether `file` has the bytes that git writes for `blob`, as with `core.autocrlf`. Not whether `git add` would store
/// that blob: a filter can leave out something of the user.
fn is_checked_out(gits: &mut Gits, file: &Found, blob: &str) -> Result<bool, OpsError> {
    if file.kind == FileKind::Symlink {
        return Ok(false);
    }
    let path = format!("--path={}", file.path);
    let written = run(gits, &["cat-file", "--filters", &path, blob])?;
    Ok(fs::read(&file.full).is_ok_and(|bytes| bytes == written))
}

/// Paths of which it is known what is there.
pub(super) struct Known<'a> {
    paths: HashSet<&'a str>,
    /// Only made for a path that is not one of them.
    by_lowercase: OnceCell<HashMap<String, Vec<&'a str>>>,
}

impl<'a> Known<'a> {
    pub fn new(paths: impl IntoIterator<Item = &'a str>) -> Self {
        Self {
            paths: paths.into_iter().collect(),
            by_lowercase: OnceCell::new(),
        }
    }

    /// Whether `path` is one of them, or differs from one only in case and leads to the same file. On a disk that tells
    /// case apart it leads to another one, which can be the user's.
    pub fn has(&self, top: &str, path: &str, rules: PathRules) -> bool {
        if self.paths.contains(path) {
            return true;
        }
        let by_lowercase = self.by_lowercase.get_or_init(|| {
            let mut map: HashMap<_, Vec<_>> = HashMap::new();
            for path in &self.paths {
                map.entry(path.to_lowercase()).or_default().push(*path);
            }
            map
        });
        let mut others = by_lowercase.get(&path.to_lowercase()).into_iter().flatten();
        let full = |path| checked_folders(top, path, false, rules);
        others.any(|other| {
            let paths = full(path).zip(full(other));
            paths.is_some_and(|(one, other)| is_same_file(&one, &other))
        })
    }
}

/// Where the untracked files of a discard are, and the folders on the way to them.
fn places(content: &Content, rules: PathRules) -> HashSet<&str> {
    let paths = content.untracked.iter().map(|file| &*file.path);
    let folders = paths.clone().flat_map(|path| folders_of(path, rules));
    folders.chain(paths).collect()
}

/// Whether git can write `new` in the place of `old` and deletes nothing for it but some of `going`: it makes room by
/// force, for an ignored file too.
fn can_write(
    top: &str,
    path: &str,
    (old, new): (Side, Side),
    going: &Known,
    rules: PathRules,
) -> bool {
    let is_folder = || {
        let full = checked_folders(top, path, false, rules);
        full.is_some_and(|full| kind(&full) == EntryKind::Folder)
    };
    match (old, new) {
        // It compares the file itself.
        (_, Side::Missing) => true,
        // It leaves the folder alone.
        (_, Side::Submodule) if is_folder() => true,
        (Side::Submodule, Side::File) if is_empty_folder(top, path, rules) => true,
        _ => has_room(top, path, going, rules),
    }
}

/// As the discard leaves that of a submodule. Git would delete all that is in it.
fn is_empty_folder(top: &str, path: &str, rules: PathRules) -> bool {
    let full = checked_folders(top, path, false, rules);
    let names = full.and_then(|full| fs::read_dir(full).ok());
    names.is_some_and(|mut names| names.next().is_none())
}

/// What stands in the place of a folder on the way to `path`.
pub(super) fn on_the_way<'a>(
    top: &str,
    path: &'a str,
    rules: PathRules,
) -> Option<(&'a str, EntryKind)> {
    folders_of(path, rules).find_map(|folder| {
        match kind(&checked_folders(top, folder, false, rules)?) {
            EntryKind::Folder | EntryKind::Missing => None,
            other => Some((folder, other)),
        }
    })
}

/// Whether nothing is in the way of `path` but some of `files`.
fn has_room(top: &str, path: &str, files: &Known, rules: PathRules) -> bool {
    if let Some((folder, _)) = on_the_way(top, path, rules) {
        return files.paths.contains(folder);
    }
    let full = checked_folders(top, path, false, rules);
    full.is_some_and(|full| kind(&full) == EntryKind::Missing) || has_only(top, path, files, rules)
}

/// Whether `path` is one of `files`, or a folder with nothing else in it. An empty one has to be among them itself. Not by
/// a git: that is silent about a `.git` and an empty folder.
fn has_only(top: &str, path: &str, files: &Known, rules: PathRules) -> bool {
    let Some(full) = checked_folders(top, path, false, rules) else {
        return false;
    };
    match kind(&full) {
        EntryKind::File | EntryKind::Link { .. } => files.has(top, path, rules),
        EntryKind::Folder => {
            let names = fs::read_dir(full).and_then(Iterator::collect::<io::Result<Vec<_>>>);
            let is_fine = |entry: &fs::DirEntry| {
                let name = entry.file_name().into_string();
                name.is_ok_and(|name| has_only(top, &format!("{path}/{name}"), files, rules))
            };
            names.is_ok_and(|names| match &names[..] {
                [] => files.paths.contains(path),
                names => names.iter().all(is_fine),
            })
        }
        EntryKind::Missing | EntryKind::Other => false,
    }
}

/// Puts back what the discard threw away. One file that cannot be written costs only itself: the first error is given at
/// the end.
fn restore(
    gits: &mut Gits,
    top: &str,
    content: &Content,
    work: &Work,
    links: &Links,
    rules: PathRules,
) -> Result<(), OpsError> {
    let places = places(content, rules);
    let changed = work.changed.iter().filter(|file| {
        // What git tracked neither before nor after is the user's.
        let is_ours = file.new != Side::Missing || work.taken_out.contains(&file.path);
        is_ours && !places.contains(&*file.path)
    });
    let changed: Vec<_> = changed.map(|file| &*file.path).collect();
    // The commit has them, and they can be in the way of the others.
    for path in &work.written {
        remove_file(top, path, rules)?;
    }
    let mut result = restore_files(gits, content.stash.as_deref(), &changed);
    // What is now in the place of a folder was found to be in git, or git has just written it. All of them go before the
    // first file comes back: none of those may.
    let untracked = || (content.untracked.iter()).filter(|file| !work.present.contains(&file.path));
    let folders: BTreeSet<_> = untracked()
        .flat_map(|file| folders_of(&file.path, rules))
        .collect();
    for folder in folders {
        let removed = remove_file(top, folder, rules);
        result = result.and(removed);
    }
    for file in untracked() {
        let written = write_file(gits, top, file, links, rules);
        result = result.and(written);
    }
    result
}

/// Throws the content away again, as `restore` puts it back.
fn discard(
    gits: &mut Gits,
    top: &str,
    content: &Content,
    work: &Work,
    rules: PathRules,
) -> Result<(), OpsError> {
    let changed: Vec<_> = work.changed.iter().map(|file| &*file.path).collect();
    // Without them an empty folder could stay in the place of one.
    restore_files(gits, None, &changed)?;
    let mut result = Ok(());
    if content.removes_untracked {
        for path in &work.present {
            let removed = remove_file(top, path, rules);
            // Git has just put a file in the place of its folder.
            if on_the_way(top, path, rules).is_none() {
                result = result.and(removed);
            }
        }
    }
    result
}

/// Gives the files at `paths` the content of `source`, a stash, or else of the index. One that it does not have goes.
/// Never a folder or `.`: git would write over all that is there, also what nobody compared.
fn restore_files(gits: &mut Gits, source: Option<&str>, paths: &[&str]) -> Result<(), OpsError> {
    if paths.is_empty() {
        return Ok(());
    }
    let source = source.map(|source| format!("--source={source}"));
    let mut args = vec!["--literal-pathspecs", "restore"];
    args.extend(source.as_deref());
    args.extend([
        "--worktree",
        "--no-recurse-submodules",
        "--pathspec-from-file=-",
        "--pathspec-file-nul",
    ]);
    let mut git = write_command(gits, &args);
    git.stdin = Some(paths.join("\0").into());
    git.run(gits.cancel)?;
    Ok(())
}

// MARK: - Stashes

/// Paths go back one by one and never with `stash apply --index`: a stash of some files holds the whole index, which
/// conflicts when another file is staged. A stash goes back on the list before the files lose what it holds, and
/// leaves it only once they have that again.
fn step_stash(repo: &mut Repo, direction: Direction, entry: &Entry) -> Result<(), OpsError> {
    let paths = entry.paths.as_deref().unwrap_or_default();
    let stash = entry.stash.as_ref();
    let stash = stash.filter(|_| entry.kind == Kind::StashDrop || !paths.is_empty());
    let stash = stash.ok_or(UndoError::UnreadableJournal)?;
    let moves_stash = match entry.kind {
        Kind::StashApply => false,
        Kind::StashPop => entry.dropped == Some(true),
        _ => true,
    };
    let stores = moves_stash && (entry.kind == Kind::StashSave) == (direction == Direction::Redo);

    let rules = repo.rules.path;
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    let (targets, links) = repo.gits.inside(&top, |gits| {
        require_no_links(&top, paths.iter().map(|path| &*path.path), rules)?;
        let is_listed = stashes(gits)?.iter().any(|other| other.hash == stash.hash);
        // `stash store` would list it twice.
        if moves_stash && is_listed == stores {
            return refused(UndoError::RepositoryChanged);
        }
        let targets = changed_paths(gits, &top, direction, paths, rules)?;
        let states = paths.iter().flat_map(|path| [&path.before, &path.after]);
        let mut objects = vec![(&stash.hash, Some("commit"))];
        objects.extend(states.flat_map(blobs).map(|id| (id, Some("blob"))));
        require_objects(gits, &objects)?;
        let links = link_targets(gits, targets.iter().filter_map(recorded), rules)?;
        Ok((targets, links))
    })?;

    repo.without_cancel(|gits| {
        gits.inside(&top, |gits| {
            if stores {
                let message = format!("--message={}", stash.message);
                let store = ["stash", "store", &message, &stash.hash];
                write_command(gits, &store).run(gits.cancel)?;
            }
            if !targets.is_empty() {
                write_index(gits, &targets, stash.hash.len())?;
            }
            for target in &targets {
                match recorded(target) {
                    Some(file) => write_file(gits, &top, &file, &links, rules)?,
                    None => remove_file(&top, &target.0.path, rules)?,
                }
            }
            // Its place can have changed since.
            if moves_stash
                && !stores
                && let Ok((place, _)) = find(gits, &stash.hash)
            {
                let drop = ["stash", "drop", "--end-of-options", &place];
                write_command(gits, &drop).run(gits.cancel)?;
            }
            Ok(())
        })
    })
}

/// A path with the state that it gets.
type Target<'a> = (&'a StashedPath, &'a PathState);

/// Those of `paths` that a step has to write. All of them must be in the state that it starts from.
fn changed_paths<'a>(
    gits: &mut Gits,
    top: &str,
    direction: Direction,
    paths: &'a [StashedPath],
    rules: PathRules,
) -> Result<Vec<Target<'a>>, OpsError> {
    let names: Vec<_> = paths.iter().map(|path| path.path.clone()).collect();
    let now = path_states(gits, top, &names, rules)?;
    let mut targets = Vec::new();
    for path in paths {
        let (from, to) = match direction {
            Direction::Undo => (&path.after, &path.before),
            Direction::Redo => (&path.before, &path.after),
        };
        if now.get(&path.path) != Some(from) {
            return refused(UndoError::RepositoryChanged);
        }
        if from != to {
            targets.push((path, to));
        }
    }
    Ok(targets)
}

fn recorded((path, state): &Target) -> Option<UntrackedFile> {
    Some(as_untracked(&path.path, state.file.as_ref()?))
}

fn as_untracked(path: &str, file: &File) -> UntrackedFile {
    UntrackedFile {
        path: path.into(),
        blob: file.blob.clone(),
        kind: file.kind,
        directory: file.directory,
    }
}

/// `id_length` is that of the repository: mode 0 takes a path out of the index, but git wants an id for it too.
fn write_index(gits: &mut Gits, targets: &[Target], id_length: usize) -> Result<(), OpsError> {
    let mut input = String::new();
    for (path, state) in targets {
        let entry = match &state.index {
            Some(index) => format!("{} {}", index.mode, index.blob),
            None => format!("0 {}", "0".repeat(id_length)),
        };
        input += &format!("{entry}\t{}\0", path.path);
    }
    let mut git = write_command(gits, &["update-index", "-z", "--index-info"]);
    git.stdin = Some(input.into());
    git.run(gits.cancel)?;
    Ok(())
}

// MARK: - Resolved files

/// Git itself brings a conflict back: it remembers what `git add` resolved until the commit.
fn step_resolve(repo: &mut Repo, direction: Direction, entry: &mut Entry) -> Result<(), OpsError> {
    let Some([path]) = entry.paths.as_deref_mut() else {
        return refused(UndoError::UnreadableJournal);
    };
    let rules = repo.rules;
    let name = path.path.clone();
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    repo.gits.inside(&top, |gits| {
        require_no_links(&top, [&*name].into_iter(), rules.path)?;
        let listing = ["--literal-pathspecs", "ls-files", "-z", "--", &name];
        require_writes_inside(gits, &top, &listing, rules)
    })?;
    match direction {
        Direction::Undo => {
            repo.gits.inside(&top, |gits| {
                let states = path_states(gits, &top, slice::from_ref(&name), rules.path)?;
                if states.get(&name) != Some(&path.after) {
                    return refused(UndoError::RepositoryChanged);
                }
                if !is_listed(gits, "--resolve-undo", &name)? {
                    return refused(UndoError::ConflictGone);
                }
                Ok(())
            })?;
            let conflict = repo.without_cancel(|gits| {
                gits.inside(&top, |gits| {
                    let args = ["--literal-pathspecs", "checkout", "-m", "--", &name];
                    match write_command(gits, &args).run(gits.cancel) {
                        Err(GitError::Failed { .. }) => return refused(UndoError::ConflictGone),
                        result => result?,
                    };
                    // An older git can end well without it.
                    if !is_listed(gits, "-u", &name)? {
                        return refused(UndoError::ConflictGone);
                    }
                    file_state(gits, &top, &name, rules.path)
                })
            })?;
            path.before = PathState {
                index: None,
                file: conflict,
            };
            Ok(())
        }
        Direction::Redo => {
            let resolved = path.after.file.as_ref();
            let resolved = resolved.map(|file| as_untracked(&name, file));
            let links = repo.gits.inside(&top, |gits| {
                if !is_listed(gits, "-u", &name)?
                    || file_state(gits, &top, &name, rules.path)? != path.before.file
                {
                    return refused(UndoError::RepositoryChanged);
                }
                let objects = blobs(&path.after).map(|id| (id, Some("blob")));
                require_objects(gits, &objects.collect::<Vec<_>>())?;
                link_targets(gits, resolved.iter().cloned(), rules.path)
            })?;
            repo.without_cancel(|gits| {
                gits.inside(&top, |gits| {
                    match &resolved {
                        Some(file) => write_file(gits, &top, file, &links, rules.path)?,
                        None => remove_file(&top, &name, rules.path)?,
                    }
                    let args = ["--literal-pathspecs", "add", "-A", "--", &name];
                    write_command(gits, &args).run(gits.cancel)?;
                    Ok(())
                })
            })
        }
    }
}

/// Whether `ls-files` lists `path` with this option.
fn is_listed(gits: &mut Gits, option: &str, path: &str) -> Result<bool, OpsError> {
    let args = ["--literal-pathspecs", "ls-files", option, "-z", "--", path];
    Ok(!run(gits, &args)?.is_empty())
}

/// Also of a path in conflict, whose state in the index says nothing.
fn file_state(
    gits: &mut Gits,
    top: &str,
    path: &str,
    rules: PathRules,
) -> Result<Option<File>, OpsError> {
    let Some(Look::File(found)) = look(top, path, rules) else {
        return Ok(None);
    };
    let (kind, directory) = (found.kind, found.directory);
    let blob = hashes(gits, &[found])?.pop().ok_or(MALFORMED)?;
    Ok(Some(File {
        blob,
        kind,
        directory,
    }))
}

// MARK: - Writing files

/// Where the links lead that a step makes, by their blobs.
type Links = HashMap<String, Vec<u8>>;

/// Reads those of the links among `files`, and refuses what could not be made later.
fn link_targets(
    gits: &mut Gits,
    files: impl Iterator<Item = UntrackedFile>,
    rules: PathRules,
) -> Result<Links, OpsError> {
    let mut links = Links::new();
    #[cfg(windows)]
    let mut tried = HashSet::new();
    for file in files.filter(|file| file.kind == FileKind::Symlink) {
        let target = run(gits, &["cat-file", "blob", &file.blob])?;
        if !is_link_target(&target, rules) {
            return Err(OpsError::UnsafePath(file.path));
        }
        // Windows allows links of files and of folders apart.
        #[cfg(windows)]
        if tried.insert(file.directory) {
            let name = format!("histq-link-{:016x}", random_number());
            let probe = std::env::temp_dir().join(name);
            let made = make_link(&probe, b"histq-probe-target", file.directory);
            if made.and_then(|()| remove(&probe)).is_err() {
                return refused(UndoError::SymlinkNotAllowed(file.path));
            }
        }
        links.insert(file.blob, target);
    }
    Ok(links)
}

/// Whether a link may lead to `target`. On Windows it must be a plain way down from the link: any other can name a
/// server, which gets the user's credentials as soon as something looks at the link. Elsewhere it is only a name.
fn is_link_target(target: &[u8], rules: PathRules) -> bool {
    if rules == PathRules::Windows {
        str::from_utf8(target).is_ok_and(|target| is_safe_path(target, rules))
    } else {
        !target.is_empty() && !target.contains(&0)
    }
}

/// Writes the recorded `file` in the place of a file or a link, and makes the folders on the way.
fn write_file(
    gits: &mut Gits,
    top: &str,
    file: &UntrackedFile,
    links: &Links,
    rules: PathRules,
) -> Result<(), OpsError> {
    // Before the old file goes.
    let data = match file.kind {
        FileKind::Symlink => {
            let target = links.get(&file.blob).cloned();
            target.ok_or_else(|| OpsError::UnsafePath(file.path.clone()))?
        }
        // It only reads, but it puts changes back, and a large file takes its time.
        _ => {
            let git = write_command(gits, &["cat-file", "blob", &file.blob]);
            git.run(gits.cancel)?.stdout
        }
    };
    let full = checked_folders(top, &file.path, true, rules);
    let full = full.ok_or_else(|| OpsError::UnsafePath(file.path.clone()))?;
    let full = Path::new(&full);
    let written = match file.kind {
        FileKind::Symlink => remove(full).and_then(|()| make_link(full, &data, file.directory)),
        kind => replace(full, &data, kind == FileKind::Executable),
    };
    written.map_err(|error| disk_error(&file.path, &error))
}

fn remove_file(top: &str, path: &str, rules: PathRules) -> Result<(), OpsError> {
    let full = checked_folders(top, path, false, rules);
    let full = full.ok_or_else(|| OpsError::UnsafePath(path.into()))?;
    remove(Path::new(&full)).map_err(|error| disk_error(path, &error))
}

/// Removes a file, or a link itself. A folder stays.
fn remove(full: &Path) -> io::Result<()> {
    match kind(&full.to_string_lossy()) {
        EntryKind::Link { is_folder, .. } if cfg!(windows) && is_folder => fs::remove_dir(full),
        EntryKind::File | EntryKind::Link { .. } => fs::remove_file(full),
        EntryKind::Missing | EntryKind::Folder | EntryKind::Other => Ok(()),
    }
}

/// Nobody sees half a file. It is not synced to the disk: git has its content until the user is done with it, and
/// there can be thousands.
fn replace(full: &Path, data: &[u8], is_executable: bool) -> io::Result<()> {
    // Not with the name of the file in it, which can be as long as a name may be.
    let temp = full.with_file_name(format!(".histq-{:016x}.tmp", random_number()));
    let written = write_new(&temp, data, is_executable).and_then(|()| {
        if let EntryKind::Link { .. } = kind(&full.to_string_lossy()) {
            remove(full)?;
        }
        rename(&temp, full)
    });
    if written.is_err() {
        let _ = fs::remove_file(&temp);
    }
    written
}

fn write_new(file: &Path, data: &[u8], is_executable: bool) -> io::Result<()> {
    let mut options = OpenOptions::new();
    options.write(true).create_new(true);
    // The user's umask takes the rights away that others should not have, as with git.
    #[cfg(unix)]
    std::os::unix::fs::OpenOptionsExt::mode(
        &mut options,
        if is_executable { 0o777 } else { 0o666 },
    );
    #[cfg(windows)]
    let _ = is_executable;
    options.open(file)?.write_all(data)
}

fn random_number() -> u64 {
    RandomState::new().hash_one(0)
}

#[cfg(unix)]
fn make_link(link: &Path, target: &[u8], _is_folder: Option<bool>) -> io::Result<()> {
    use std::os::unix::ffi::OsStrExt;

    std::os::unix::fs::symlink(OsStr::from_bytes(target), link)
}

#[cfg(windows)]
fn make_link(link: &Path, target: &[u8], is_folder: Option<bool>) -> io::Result<()> {
    use std::os::windows::fs::{symlink_dir, symlink_file};

    let target = str::from_utf8(target).map_err(|_| io::ErrorKind::InvalidData)?;
    let target = target.replace('/', r"\");
    if is_folder == Some(true) {
        symlink_dir(target, link)
    } else {
        symlink_file(target, link)
    }
}
