//! The stashes that the user makes, puts back and drops. All worktrees share them, so each is named by its commit: the
//! number that git knows it by can be that of another one by now.

use std::path::Path;

use serde::Serialize;

use super::autostash::{applies, find, never_ran, stash_top, stashes_now};
use super::frame::AUTOSTASHES;
use super::guards::{require_apply_inside, require_push_inside, require_restore_inside, top_level};
use super::journal::stash::{
    begin_apply, begin_save, finish_apply, finish_save, record_drop, stashes,
};
use super::repo_state::{conflicts, git_paths};
use super::{OpsError, Repo, require_full_id, store_as_utf8, write_command, write_to_paths};
use crate::process::{CancelToken, GitCommand, GitError};

/// Once git has made a stash it hands the paths to other gits in their command line, where Windows takes 32,767
/// characters. If those do not start, the changes are in the stash and in the worktree. Leaves some for the rest of it.
const MAX_COMMAND_LINE: usize = 31_000;

/// Stashes the changes of `paths`, from the folder of the gits, or all changes; the untracked files too. Git keeps the
/// whole index in the stash either way. The caller has the turn in the lane, here and in all that follow.
///
/// Fails with `AutostashKept` when a push that failed has stashed something, and when git let go of the changes that it
/// held for a merge that had stopped, which the push ends.
pub fn push(
    repo: &mut Repo,
    message: Option<&str>,
    paths: Option<&[String]>,
) -> Result<(), OpsError> {
    require_push_inside(repo, paths)?;
    let held = git_paths(&mut repo.gits, repo.folder, &AUTOSTASHES);
    let is_there = |file: &String| Path::new(file).exists();
    // In doubt it holds some.
    let is_held = held.map_or(true, |files| files.iter().any(is_there));
    let top = stash_top(&mut repo.gits)?;
    let start = begin_save(repo);
    let pushed = run_push(repo, message, paths);
    let is_done = pushed.is_ok();
    if is_done && let Some(start) = start {
        finish_save(repo, start);
    }
    let is_told = match &pushed {
        Ok(()) => !is_held,
        Err(OpsError::Git(error)) => never_ran(error),
        Err(_) => true,
    };
    if is_told {
        return pushed;
    }
    let stashes = stashes_now(repo, stashes)?;
    let is_old = |hash: &String| Some(hash) == top.as_ref();
    let new = stashes.into_iter().map(|stash| stash.hash);
    let mut new = new.take_while(|hash| !is_old(hash));
    let first = new.next();
    // What git held goes on top of the stash of the push.
    if first.is_some() && (!is_done || new.next().is_some()) {
        return Err(OpsError::AutostashKept(first));
    }
    pushed
}

fn run_push(
    repo: &mut Repo,
    message: Option<&str>,
    paths: Option<&[String]>,
) -> Result<(), OpsError> {
    let message = message.map(|message| format!("--message={message}"));
    let mut args = vec!["stash", "push", "-u"];
    args.extend(message.as_deref());
    let run = |mut git: GitCommand, cancel: &CancelToken| {
        if message.is_some() {
            store_as_utf8(&mut git);
        }
        git.run(cancel).map(drop)
    };
    let Some(paths) = paths else {
        // Not with `--literal-pathspecs`: git would leave the untracked files, which it stashed, in the worktree too.
        return Ok(run(write_command(&mut repo.gits, &args), repo.gits.cancel)?);
    };
    args.insert(0, "--literal-pathspecs");
    // From a folder below the top git makes the stash, and then fails to take the changes out of the worktree.
    let (top, prefix) = top_level(&mut repo.gits, repo.folder)?;
    let paths: Vec<_> = paths.iter().map(|path| format!("{prefix}{path}")).collect();
    // Each with a blank and two quotes.
    let length: usize = paths
        .iter()
        .map(|path| path.encode_utf16().count() + 3)
        .sum();
    if cfg!(windows) && length > MAX_COMMAND_LINE {
        return Err(OpsError::Unsupported(
            "stashing so many files at once".into(),
        ));
    }
    repo.gits.inside(&top, |gits| {
        let git = write_to_paths(gits, &args, &[], &paths);
        Ok(run(git, gits.cancel)?)
    })
}

/// What an apply or a pop did.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
pub struct Applied {
    /// Else it left conflicts, and a pop kept the stash.
    pub applied: bool,
    /// Whether it was recorded.
    pub undoable: bool,
}

/// Applies the stash `hash` to the worktree. One that `is_pop` also drops it, unless something conflicts.
pub fn apply(repo: &mut Repo, hash: &str, is_pop: bool) -> Result<Applied, OpsError> {
    find(&mut repo.gits, hash)?;
    require_apply_inside(repo, hash)?;
    let had_conflicts = !conflicts(&mut repo.gits)?.is_empty();
    let start = begin_apply(repo, hash);
    let applied = if is_pop {
        // Its number can be another one by now.
        let (place, _) = find(&mut repo.gits, hash)?;
        applies(&mut repo.gits, &["pop"], &place, repo.rules)
    } else {
        applies(&mut repo.gits, &["apply"], hash, repo.rules)
    };
    if let Err(error) = applied {
        let has_failed = matches!(error, GitError::Failed { .. });
        if has_failed
            && !had_conflicts
            && repo
                .without_cancel(conflicts)
                .is_ok_and(|paths| !paths.is_empty())
        {
            return Ok(Applied {
                applied: false,
                undoable: false,
            });
        }
        // Git drops it last.
        if !(is_pop && was_dropped(repo, hash, &error)) {
            return Err(error.into());
        }
    }
    let undoable = start.is_some_and(|start| finish_apply(repo, start, is_pop));
    Ok(Applied {
        applied: true,
        undoable,
    })
}

/// An undo stores it again, on top of the others.
pub fn drop_stash(repo: &mut Repo, hash: &str) -> Result<(), OpsError> {
    let (place, stash) = find(&mut repo.gits, hash)?;
    let args = ["stash", "drop", "--end-of-options", &place];
    if let Err(error) = write_command(&mut repo.gits, &args).run(repo.gits.cancel)
        && !was_dropped(repo, hash, &error)
    {
        return Err(error.into());
    }
    record_drop(repo, stash);
    Ok(())
}

/// Whether a git that a cancel or a timeout ended with `error` had already dropped the stash `hash`.
fn was_dropped(repo: &mut Repo, hash: &str, error: &GitError) -> bool {
    matches!(error, GitError::Cancelled | GitError::Timeout)
        && repo
            .without_cancel(stashes)
            .is_ok_and(|stashes| stashes.iter().all(|stash| stash.hash != hash))
}

/// Writes `path`, from the folder of the gits, as the stash `hash` has it, over what is in the worktree. The index
/// stays. `is_untracked` says that it was an untracked file. Not recorded.
pub fn restore_file(
    repo: &mut Repo,
    hash: &str,
    path: &String,
    is_untracked: bool,
) -> Result<(), OpsError> {
    require_full_id(hash)?;
    let source = format!("{hash}{}", if is_untracked { "^3" } else { "" });
    require_restore_inside(repo, &source, path)?;
    let source = format!("--source={source}");
    let args = [
        "--literal-pathspecs",
        "restore",
        &source,
        "--worktree",
        "--",
        path,
    ];
    write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;
    Ok(())
}
