//! The user's changes, stashed before an operation and put back after it. While they are away they may be nowhere else,
//! so whoever cannot put them back names their stash.

use super::frame::Autostash;
use super::journal::StashRef;
use super::journal::stash::stashes;
use super::{OpsError, Repo, Rules, only_id, run, run_allowing, write_command};
use crate::git_env::listings::Gits;
use crate::process::GitError;

/// The commit of the newest stash.
pub(super) fn stash_top(gits: &mut Gits) -> Result<Option<String>, OpsError> {
    let top = ["rev-parse", "-q", "--verify", "refs/stash"];
    only_id(&run_allowing(gits, &top, &[0, 1])?)
}

/// What `read` says of the stashes, also after a cancel. When it fails twice, nobody knows where the changes are.
pub(super) fn stashes_now<T>(
    repo: &mut Repo,
    read: fn(&mut Gits) -> Result<T, OpsError>,
) -> Result<T, OpsError> {
    let result = (repo.without_cancel(read)).or_else(|_| repo.without_cancel(read));
    result.map_err(|_| OpsError::AutostashKept(None))
}

/// Stashes the changes and gives the commit of the stash; `None` when there were none. `is_held` says that git may hold
/// other changes for an operation that had stopped.
pub(super) fn save(
    repo: &mut Repo,
    changes: Autostash,
    is_held: bool,
) -> Result<Option<String>, OpsError> {
    let top = stash_top(&mut repo.gits)?;
    let push: &[&str] = match changes {
        Autostash::Tracked => &["stash", "push"],
        Autostash::WithUntracked => &["stash", "push", "-u"],
    };
    let pushed = run(&mut repo.gits, push);
    let now = match stashes_now(repo, stash_top) {
        // It stashed nothing, so its own error says all.
        Err(_) if pushed.as_ref().is_err_and(never_ran) => None,
        now => now?,
    };
    let Some(now) = now.filter(|now| Some(now) != top.as_ref()) else {
        return pushed.map(|_| None).map_err(Into::into);
    };
    if is_held {
        // When the push ends a merge, git puts what it held for it into one more stash, on top of this one. The body
        // would then get the wrong changes back.
        let stashes = stashes_now(repo, stashes)?;
        let below = stashes.into_iter().nth(1).map(|stash| stash.hash);
        if below != top {
            return Err(OpsError::AutostashKept(below));
        }
    }
    // One that failed may have stopped while it took the changes out of the worktree. Nothing can go back into such a
    // tree.
    match pushed {
        Ok(_) => Ok(Some(now)),
        Err(_) => Err(OpsError::AutostashKept(Some(now))),
    }
}

pub(super) fn never_ran(error: &GitError) -> bool {
    use GitError::{HostFailed, LaunchFailed, RefusedPlace};
    matches!(error, LaunchFailed(_) | RefusedPlace { .. } | HostFailed(_))
}

/// What git lists as changed or untracked; `None` in doubt. Equal lists before and after an operation that failed: it
/// left the worktree alone.
pub(super) fn status(gits: &mut Gits) -> Option<Vec<u8>> {
    let status = ["status", "--porcelain=v1", "-z", "--untracked-files=all"];
    run(gits, &status).ok()
}

/// Puts the stash `hash` back into the worktree as `save` left it, with what was staged. Gives whether the changes are
/// all back; the stash stays when they are not.
pub(super) fn pop(gits: &mut Gits, hash: &str, rules: Rules) -> bool {
    let popped = find(gits, hash)
        .is_ok_and(|(stash, _)| applies(gits, &["pop", "--index"], &stash, rules).is_ok());
    popped && has_no_conflicts(gits)
}

/// Puts the stash `hash` into a worktree that has changed since. Only when all of it is back does the stash go, and
/// only then this gives `true`.
pub(super) fn apply(gits: &mut Gits, hash: &str, rules: Rules) -> bool {
    let before = status(gits);
    if applies(gits, &["apply", "--index"], hash, rules).is_ok() {
        return has_no_conflicts(gits)
            && find(gits, hash).is_ok_and(|(stash, _)| {
                let drop = ["stash", "drop", "--end-of-options", &stash];
                write_command(gits, &drop).run(gits.cancel).is_ok()
            });
    }
    // Git can refuse only for what is staged, and then it changed nothing. What is staged stays in the stash alone.
    if before.is_some() && status(gits) == before {
        let _ = applies(gits, &["apply"], hash, rules);
    }
    false
}

/// The stash `hash`, and its `stash@{n}` for `pop` and `drop`, which take no hash. All worktrees share the stashes, so
/// ask right before.
pub(super) fn find(gits: &mut Gits, hash: &str) -> Result<(String, StashRef), OpsError> {
    let mut stashes = stashes(gits)?.into_iter().enumerate();
    let (place, stash) = stashes
        .find(|(_, stash)| stash.hash == hash)
        .ok_or_else(|| OpsError::StashNotFound(hash.into()))?;
    Ok((format!("stash@{{{place}}}"), stash))
}

pub(super) fn applies(
    gits: &mut Gits,
    verb: &[&str],
    stash: &str,
    rules: Rules,
) -> Result<(), GitError> {
    let config = rules.merge_config();
    let args = [config, &["stash"], verb, &["--end-of-options", stash]].concat();
    write_command(gits, &args).run(gits.cancel).map(drop)
}

/// In the whole worktree. In doubt there are some.
fn has_no_conflicts(gits: &mut Gits) -> bool {
    run(gits, &["ls-files", "--unmerged", "--", ":/"]).is_ok_and(|listing| listing.is_empty())
}
