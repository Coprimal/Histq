//! The frame of an operation that can be undone. However the operation ends, with success, an error, a timeout or a
//! cancel, it is recorded, and the changes that were stashed for it are back or their stash is named.

use std::path::Path;

use super::autostash::{apply, pop, save, stash_top, stashes_now, status};
use super::journal::record::{Plan, begin, finish};
use super::repo_state::{MARKERS, Operation, git_paths, operation};
use super::{OpsError, Repo, write_command};

/// Where git keeps the changes that it stashed itself for a merge or a rebase that stopped.
pub(super) const AUTOSTASHES: [&str; 3] = [
    "MERGE_AUTOSTASH",
    "rebase-merge/autostash",
    "rebase-apply/autostash",
];

/// Which changes are stashed for an operation.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Autostash {
    /// Untracked files stay where they are.
    Tracked,
    WithUntracked,
}

/// Runs the operation of `plan`. The caller has the turn in the lane.
///
/// `guard` can refuse it before anything is read, stashed or recorded. With an `autostash` it is also refused while
/// another operation has stopped. `body` gets the commit of the stash that `autostash` made, if there was something to
/// stash. When it fails, the changes only go back into a worktree that is as
/// it was. A body can also fail with `AutostashKept` itself, and then nothing is put back.
///
/// Fails with `AutostashKept` instead of the error of `body` when changes stay in a stash, also those that git had
/// stashed for an operation that had stopped earlier.
pub fn journaled(
    repo: &mut Repo,
    plan: &Plan,
    autostash: Option<Autostash>,
    guard: impl FnOnce(&mut Repo) -> Result<(), OpsError>,
    body: impl FnOnce(&mut Repo, Option<&str>) -> Result<(), OpsError>,
) -> Result<(), OpsError> {
    guard(repo)?;
    // A commit or a reset can end such an operation. Git then puts its changes back, or into `refs/stash`, and ends well.
    let files = [&AUTOSTASHES[..], &MARKERS].concat();
    let files = git_paths(&mut repo.gits, repo.folder, &files).ok();
    // In doubt there is one.
    let is_one_there = |files: Option<&[String]>| {
        files.is_none_or(|files| files.iter().any(|file| Path::new(file).exists()))
    };
    let (autostashes, markers) = files
        .as_ref()
        .map(|files| files.split_at(AUTOSTASHES.len()))
        .unzip();
    if autostash.is_some() && is_one_there(markers) {
        refuse_stopped(repo)?;
    }
    // Read before `save`, which makes a new one.
    let top = if is_one_there(autostashes) {
        Some(stash_top(&mut repo.gits)?)
    } else {
        None
    };
    let has_no_operation = !is_one_there(markers);
    let saved = match autostash {
        Some(changes) => save(repo, changes, top.is_some())?,
        None => None,
    };

    // Not always empty: without a stashed edit of `.gitignore`, git lists what that ignored.
    let left = (saved.as_ref()).and_then(|_| repo.without_cancel(status));
    let start = begin(repo, plan, has_no_operation)?;
    let result = body(repo, saved.as_deref());
    if let Some(start) = start {
        finish(repo, plan, start, result.is_ok());
    }
    if let Err(OpsError::AutostashKept(_)) = result {
        return result;
    }
    let rules = repo.rules;
    if let Some(hash) = saved {
        let is_back = if result.is_ok() {
            repo.without_cancel(|gits| apply(gits, &hash, rules))
        } else {
            // Only the worktree as it was takes back what was staged. A checkout can stop halfway, for one because the
            // program that gets the large files fails.
            !is_one_there(markers)
                && left.is_some()
                && repo.without_cancel(|gits| status(gits) == left && pop(gits, &hash, rules))
        };
        if !is_back {
            return Err(OpsError::AutostashKept(Some(hash)));
        }
    }
    if let Some(top) = top {
        let now = stashes_now(repo, stash_top)?;
        if now.is_some() && now != top {
            return Err(OpsError::AutostashKept(now));
        }
    }
    result
}

/// A stash takes away what git needs to go on: the other side of a merge that the user has resolved, or the commit that
/// is picked. And what leads back after an error would end that operation, not the new one.
fn refuse_stopped(repo: &mut Repo) -> Result<(), OpsError> {
    let stopped = match operation(&mut repo.gits, repo.folder)? {
        None => return Ok(()),
        Some(Operation::Merge) => "a merge",
        Some(Operation::Rebase) => "a rebase",
        Some(Operation::CherryPick) => "a cherry-pick",
        Some(Operation::Revert) => "a revert",
        Some(Operation::Am) => "a git am",
    };
    let what = format!("stashing your changes first while {stopped} is in progress");
    Err(OpsError::Unsupported(what))
}

/// As `journaled`, for an operation that is one git: its `args`, and what it reads from stdin.
pub(super) fn journaled_git(
    repo: &mut Repo,
    plan: &Plan,
    autostash: Option<Autostash>,
    guard: impl FnOnce(&mut Repo) -> Result<(), OpsError>,
    args: &[&str],
    stdin: Option<&[u8]>,
) -> Result<(), OpsError> {
    journaled(repo, plan, autostash, guard, |repo, _| {
        let mut git = write_command(&mut repo.gits, args);
        git.stdin = stdin.map(Into::into);
        git.run(repo.gits.cancel)?;
        Ok(())
    })
}
