//! Records stashes and resolved files. Neither moves HEAD, a branch or the index as a whole, so their entries have the
//! state of each path that they touched instead.

use std::collections::{HashMap, HashSet};

use super::file::{Change, append, append_resolve, update};
use super::record::{Found, Look, hashes, is_over, look};
use super::{
    Entry, File, Head, IndexEntry, Kind, Mode, OperationKey, PathState, Snapshot, StashRef,
    StashedPath,
};
use crate::base::ids::Oid;
use crate::base::paths::{PathRules, is_safe_path};
use crate::git_env::listings::{Gits, lines, records};
use crate::ops::guards::{listed_paths, top_level};
use crate::ops::repo_state::{self, Operation, first_line, git_paths};
use crate::ops::{MALFORMED, OpsError, Repo, is_full_id, only_id, run, run_allowing};

/// Of a file or a link. A submodule is not recorded.
pub(super) const MODES: [&[u8]; 3] = [b"100644", b"100755", b"120000"];

pub(super) type States = HashMap<String, PathState>;

// MARK: - Stashes

/// What a stash is saved from.
pub struct SaveStart {
    /// Of all changed files: which of them the stash touches is only known when it is there.
    states: States,
    stashes: Vec<String>,
    operation: Option<Operation>,
}

/// Before a `stash push`. `None` as for `record::begin`.
pub fn begin_save(repo: &mut Repo) -> Option<SaveStart> {
    repo.journal?;
    let rules = repo.rules.path;
    let (top, _) = top_level(&mut repo.gits, repo.folder).ok()?;
    let operation = repo_state::operation(&mut repo.gits, repo.folder).ok()?;
    repo.gits.inside(&top, |gits| {
        let stashes = hashes_of(&stashes(gits).ok()?);
        let changed = status(gits).ok()?.into_keys();
        let changed: Vec<_> = changed.filter(|path| !path.ends_with('/')).collect();
        if is_over(changed.len(), repo.limits) {
            return None;
        }
        Some(SaveStart {
            states: path_states(gits, &top, &changed, rules).ok()?,
            stashes,
            operation,
        })
    })
}

/// After a `stash push` that git ended well. Only one new stash is recorded: none is there when nothing had changed, and
/// two when it ended the merge of a pull, whose own stash git adds then. Every path it touched must be known from
/// before, which a submodule and a path in conflict are not.
pub fn finish_save(repo: &mut Repo, start: SaveStart) {
    let (folder, limits, rules) = (repo.folder, repo.limits, repo.rules.path);
    let saved = repo.without_cancel(|gits| {
        let (top, _) = top_level(gits, folder).ok()?;
        if repo_state::operation(gits, folder).ok()? != start.operation {
            return None;
        }
        gits.inside(&top, |gits| {
            let mut stashes = stashes(gits).ok()?;
            if stashes.is_empty() || hashes_of(&stashes[1..]) != start.stashes {
                return None;
            }
            let stash = stashes.swap_remove(0);
            let touched = touched(gits, &stash.hash, true).ok()?;
            if touched.is_empty() || is_over(touched.len(), limits) {
                return None;
            }
            let after = path_states(gits, &top, &touched, rules).ok()?;
            Some((stash, changes(touched, start.states, after)?))
        })
    });
    if let Some((stash, paths)) = saved {
        record(
            repo,
            Kind::StashSave,
            "Stash changes",
            stash,
            Some(paths),
            None,
        );
    }
}

/// What a stash is applied to.
pub struct ApplyStart {
    stash: StashRef,
    paths: States,
    status: HashMap<String, String>,
}

/// Before a `stash apply` or `stash pop` of the commit `hash`. `None` as for `record::begin`.
pub fn begin_apply(repo: &mut Repo, hash: &str) -> Option<ApplyStart> {
    repo.journal?;
    let (limits, rules) = (repo.limits, repo.rules.path);
    let (top, _) = top_level(&mut repo.gits, repo.folder).ok()?;
    repo.gits.inside(&top, |gits| {
        let mut stashes = stashes(gits).ok()?.into_iter();
        let stash = stashes.find(|stash| stash.hash == hash)?;
        // Not its index: an apply leaves that.
        let touched = touched(gits, hash, false).ok()?;
        if touched.is_empty() || is_over(touched.len(), limits) {
            return None;
        }
        let paths = path_states(gits, &top, &touched, rules).ok()?;
        (paths.len() == touched.len()).then_some(())?;
        Some(ApplyStart {
            stash,
            paths,
            status: status(gits).ok()?,
        })
    })
}

/// After a `stash apply` or `stash pop` that git ended well. Gives whether it was recorded: not when it left conflicts,
/// nor when another path changed too. Git follows renames, so an edit of one file can land in another.
pub fn finish_apply(repo: &mut Repo, start: ApplyStart, is_pop: bool) -> bool {
    let (folder, rules) = (repo.folder, repo.rules.path);
    let applied = repo.without_cancel(|gits| {
        let (top, _) = top_level(gits, folder).ok()?;
        gits.inside(&top, |gits| {
            let now = status(gits).ok()?;
            let is_known =
                |path| start.paths.contains_key(path) || start.status.get(path) == now.get(path);
            let has_conflicts = now.values().any(|record| record.starts_with("u "));
            if has_conflicts || !start.status.keys().chain(now.keys()).all(is_known) {
                return None;
            }
            let touched: Vec<_> = start.paths.keys().cloned().collect();
            let after = path_states(gits, &top, &touched, rules).ok()?;
            let is_listed = hashes_of(&stashes(gits).ok()?).contains(&start.stash.hash);
            Some((changes(touched, start.paths, after)?, !is_listed))
        })
    });
    let Some((paths, is_dropped)) = applied else {
        return false;
    };
    let (kind, title, dropped) = if is_pop {
        (Kind::StashPop, "Pop stash", Some(is_dropped))
    } else {
        (Kind::StashApply, "Apply stash", None)
    };
    record(repo, kind, title, start.stash, Some(paths), dropped)
}

/// After a `stash drop`. Gives whether it was recorded.
pub fn record_drop(repo: &Repo, stash: StashRef) -> bool {
    record(repo, Kind::StashDrop, "Drop stash", stash, None, None)
}

/// A stash can come and go while another operation has stopped, so that one stays.
fn record(
    repo: &Repo,
    kind: Kind,
    title: &str,
    stash: StashRef,
    paths: Option<Vec<StashedPath>>,
    dropped: Option<bool>,
) -> bool {
    let Some(file) = repo.journal else {
        return false;
    };
    // An undo would refuse it, and could then never get to the entries below it.
    if !is_full_id(&stash.hash) || !is_one_line(&stash.message) {
        return false;
    }
    let unused = nothing(&stash.hash);
    let entry = Entry {
        stash: Some(stash),
        paths,
        dropped,
        ..Entry::new(kind, title, Mode::Index, unused.clone(), unused)
    };
    let recorded = update(file, repo.limits, |state| {
        if append(state, entry, repo.limits, true) {
            Change::NewEntry
        } else {
            Change::Nothing
        }
    });
    recorded.unwrap_or(false)
}

/// For an entry whose snapshots nobody reads. The format needs an index.
fn nothing(index: &str) -> Snapshot {
    Snapshot {
        head: Head::default(),
        refs: Vec::new(),
        index: index.into(),
    }
}

/// Whether no reader would see a second line, or an end, in `text`.
pub(in crate::ops) fn is_one_line(text: &str) -> bool {
    !text.contains([
        '\0', '\n', '\u{B}', '\u{C}', '\r', '\u{85}', '\u{2028}', '\u{2029}',
    ])
}

/// The stashes, the newest first: the place of each is the number that git knows it by.
pub fn stashes(gits: &mut Gits) -> Result<Vec<StashRef>, OpsError> {
    // Without it a repository can name a program that checks signatures. And an undo of a drop stores the message again,
    // so it may not come in another encoding.
    let list = [
        "stash",
        "list",
        "--no-show-signature",
        "--encoding=UTF-8",
        "--format=%H %gs",
    ];
    let output = run(gits, &list)?;
    let stashes = lines(&output)?.into_iter().map(|line| {
        let line = String::from_utf8_lossy(line);
        let (hash, message) = line.split_once(' ').ok_or(MALFORMED)?;
        Ok(StashRef {
            hash: hash.into(),
            message: message.into(),
        })
    });
    stashes.collect()
}

fn hashes_of(stashes: &[StashRef]) -> Vec<String> {
    stashes.iter().map(|stash| stash.hash.clone()).collect()
}

/// The paths that the stash `hash` changes in the worktree, its untracked files, and `with_index` those it changes in
/// the index. A stash of some files holds the whole index, so files that it left alone can be among them. Never with
/// `stash show`, which follows the config.
pub(in crate::ops) fn touched(
    gits: &mut Gits,
    hash: &str,
    with_index: bool,
) -> Result<Vec<String>, OpsError> {
    if !is_full_id(hash) {
        return Err(MALFORMED);
    }
    const DIFF: [&str; 6] = [
        "diff-tree",
        "-r",
        "--name-only",
        "-z",
        "--no-renames",
        "--no-relative",
    ];
    let [base, index, untracked] = ["^1", "^2", "^3"].map(|parent| format!("{hash}{parent}"));
    let mut paths = HashSet::new();
    paths.extend(listed_paths(&run(
        gits,
        &[&DIFF[..], &[&base, hash]].concat(),
    )?)?);
    if with_index {
        paths.extend(listed_paths(&run(
            gits,
            &[&DIFF[..], &[&base, &index]].concat(),
        )?)?);
    }
    let has_untracked = ["rev-parse", "-q", "--verify", &untracked];
    if only_id(&run_allowing(gits, &has_untracked, &[0, 1])?)?.is_some() {
        let tree = [
            "ls-tree",
            "-r",
            "--name-only",
            "-z",
            "--full-tree",
            &untracked,
        ];
        paths.extend(listed_paths(&run(gits, &tree)?)?);
    }
    Ok(paths.into_iter().collect())
}

/// Each record of the status by its path from the top. A repository in the worktree ends with a `/`.
fn status(gits: &mut Gits) -> Result<HashMap<String, String>, OpsError> {
    let args = [
        "status",
        "--porcelain=v2",
        "-z",
        "--untracked-files=all",
        "--no-renames",
    ];
    let mut found = HashMap::new();
    for record in listed_paths(&run(gits, &args)?)? {
        // What stands before the path: `1 XY sub mH mI mW hH hI`, `u XY sub m1 m2 m3 mW h1 h2 h3` or `?`.
        let fields = match record.as_bytes().first() {
            Some(b'1') => 8,
            Some(b'u') => 10,
            Some(b'?') => 1,
            _ => continue,
        };
        let path = record.splitn(fields + 1, ' ').nth(fields);
        let path = path.ok_or(MALFORMED)?.to_owned();
        found.entry(path).or_insert(record);
    }
    Ok(found)
}

// MARK: - The state of a path

/// The states of `paths` before and after, in order. `None` when one is missing.
fn changes(
    mut paths: Vec<String>,
    mut before: States,
    mut after: States,
) -> Option<Vec<StashedPath>> {
    paths.sort_unstable();
    let changes = paths.into_iter().map(|path| {
        Some(StashedPath {
            before: before.remove(&path)?,
            after: after.remove(&path)?,
            path,
        })
    });
    changes.collect()
}

/// The states of `paths` in the worktree `top`, where the gits run. Their files are stored. Without those that cannot be
/// recorded: a path in conflict, a submodule, a folder, one that is not safe or has a link or a file on the way.
pub(super) fn path_states(
    gits: &mut Gits,
    top: &str,
    paths: &[String],
    rules: PathRules,
) -> Result<States, OpsError> {
    // All of it: a pathspec `a` would also list `a/b`.
    let listing = run(gits, &["ls-files", "--stage", "-z"])?;
    let mut index = HashMap::new();
    let mut skipped = HashSet::new();
    for record in records(&listing)? {
        let (fields, path) = split_entry(record)?;
        match fields[..] {
            [mode, blob, b"0"] if MODES.contains(&mode) && Oid::from_hex(blob).is_some() => {
                index.insert(path, (mode, blob));
            }
            _ => {
                skipped.insert(path);
            }
        }
    }
    let index_entry = |path: &str| {
        let (mode, blob) = index.get(path.as_bytes())?;
        let [mode, blob] = [mode, blob].map(|text| String::from_utf8_lossy(text).into());
        Some(IndexEntry { mode, blob })
    };
    let mut states = States::new();
    let mut files: Vec<Found> = Vec::new();
    for path in paths {
        if skipped.contains(path.as_bytes()) {
            continue;
        }
        match look(top, path, rules) {
            Some(Look::Missing) => {
                let state = PathState {
                    index: index_entry(path),
                    file: None,
                };
                states.insert(path.clone(), state);
            }
            Some(Look::File(file)) => files.push(file),
            Some(Look::Other) | None => {}
        }
    }
    let blobs = hashes(gits, &files)?;
    for (file, blob) in files.into_iter().zip(blobs) {
        let state = PathState {
            index: index_entry(&file.path),
            file: Some(File {
                blob,
                kind: file.kind,
                directory: file.directory,
            }),
        };
        states.insert(file.path, state);
    }
    Ok(states)
}

/// The fields and the path of `<mode> <blob> <stage>\t<path>`.
fn split_entry(record: &[u8]) -> Result<(Vec<&[u8]>, &[u8]), OpsError> {
    let tab = record.iter().position(|&byte| byte == b'\t');
    let (fields, path) = record.split_at(tab.ok_or(MALFORMED)?);
    Ok((fields.split(|&byte| byte == b' ').collect(), &path[1..]))
}

// MARK: - Resolved files

/// What a file in conflict is resolved in.
pub struct ResolveStart {
    operation: OperationKey,
    /// From the top.
    path: String,
}

/// Before the file at `path`, from the folder of the gits, is resolved. `None` as for `record::begin`, and when git
/// could not bring the conflict back: without an operation, or when one side deleted the file.
pub fn begin_resolve(repo: &mut Repo, path: &str) -> Option<ResolveStart> {
    repo.journal?;
    let (top, prefix) = top_level(&mut repo.gits, repo.folder).ok()?;
    let path = format!("{prefix}{path}");
    if !is_safe_path(&path, repo.rules.path) {
        return None;
    }
    let operation = operation_key(&mut repo.gits, repo.folder).ok()??;
    let listing = repo.gits.inside(&top, |gits| {
        let args = ["--literal-pathspecs", "ls-files", "-u", "-z", "--", &path];
        run(gits, &args)
    });
    let listing = listing.ok()?;
    let records = records(&listing).ok()?.into_iter();
    let stages = records.map(|record| Some(*split_entry(record).ok()?.0.last()?));
    let stages: Vec<_> = stages.collect::<Option<_>>()?;
    let has_both = [&b"2"[..], b"3"].iter().all(|stage| stages.contains(stage));
    has_both.then_some(ResolveStart { operation, path })
}

/// After the file was resolved and staged.
pub fn finish_resolve(repo: &mut Repo, start: ResolveStart, title: &str) {
    let Some(file) = repo.journal else { return };
    let (folder, limits, rules) = (repo.folder, repo.limits, repo.rules.path);
    let ResolveStart { operation, path } = start;
    let after = repo.without_cancel(|gits| {
        let (top, _) = top_level(gits, folder).ok()?;
        let path = [path.clone()];
        let states = gits.inside(&top, |gits| path_states(gits, &top, &path, rules));
        states.ok()?.remove(&path[0])
    });
    let Some(after) = after else { return };
    let unused = nothing(&"0".repeat(40));
    let entry = Entry {
        // An undo fills in the file with its conflict.
        paths: Some(vec![StashedPath {
            path,
            before: PathState::default(),
            after,
        }]),
        ..Entry::new(Kind::Resolve, title, Mode::Index, unused.clone(), unused)
    };
    // A failure to record is none of the operation.
    let _ = update(file, limits, |state| {
        if append_resolve(state, operation, entry, limits) {
            Change::Other
        } else {
            Change::Nothing
        }
    });
}

/// Which stop of which operation the worktree is at; `None` without an operation.
pub(super) fn operation_key(
    gits: &mut Gits,
    folder: &str,
) -> Result<Option<OperationKey>, OpsError> {
    let Some(operation) = repo_state::operation(gits, folder)? else {
        return Ok(None);
    };
    let mut id = |name| {
        let output = run_allowing(gits, &["rev-parse", "-q", "--verify", name], &[0, 1])?;
        only_id(&output)
    };
    let mut stop = None;
    for name in [
        "MERGE_HEAD",
        "REBASE_HEAD",
        "CHERRY_PICK_HEAD",
        "REVERT_HEAD",
    ] {
        if stop.is_none() {
            stop = id(name)?;
        }
    }
    let head = id("HEAD")?;
    if operation == Operation::Am {
        // It has none of those, and HEAD stays when a patch is skipped, but its number does not.
        stop = first_line(&git_paths(gits, folder, &["rebase-apply/next"])?[0]);
    }
    Ok(Some(OperationKey {
        operation: operation.name().into(),
        stop,
        head,
    }))
}
