//! The frame of an operation that can be undone. However the operation ends, with success, an error, a timeout or a
//! cancel, it is recorded, and the changes that were stashed for it are back or their stash is named.

use std::path::Path;

use super::autostash::{apply, pop, save, stash_top, stashes_now};
use super::journal::record::{Plan, begin, finish};
use super::repo_state::{MARKERS, git_paths};
use super::{OpsError, Repo};

/// Where git keeps the changes that it stashed itself for a merge or a rebase that stopped.
const AUTOSTASHES: [&str; 3] = [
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
/// `guard` can refuse it before anything is read, stashed or recorded. `body` gets the commit of the stash that
/// `autostash` made, if there was something to stash. When it fails, it leaves the worktree as it was or in the middle
/// of a merge, a rebase or the like. A body that cannot do so fails with `AutostashKept` itself, and nothing is put into
/// that worktree.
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
    // Read before `save`, which can end the operation too.
    let top = if is_one_there(autostashes) {
        Some(stash_top(&mut repo.gits)?)
    } else {
        None
    };
    let has_no_operation = autostash.is_none() && !is_one_there(markers);
    let saved = match autostash {
        Some(changes) => save(repo, changes, top.is_some())?,
        None => None,
    };

    let start = begin(repo, plan, has_no_operation);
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
            // Only the worktree as it was takes back what was staged.
            !is_one_there(markers) && repo.without_cancel(|gits| pop(gits, &hash, rules))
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
