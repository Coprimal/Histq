//! What moves the current branch: merge, rebase, cherry-pick, revert and reset, and what goes on with one that stopped
//! on a conflict or ends it.

use serde::Deserialize;

use super::autostash::applies;
use super::frame::{Autostash, journaled, journaled_git};
use super::guards::{
    require_abort_inside, require_merge_inside, require_picks_inside, require_rebase_inside,
    require_rebased_patches_inside, require_reset_inside, require_rest_inside,
};
use super::journal::record::{Plan, Scope, clear_pending};
use super::journal::{Kind, Mode};
use super::repo_state::{Operation, conflicts, operation};
use super::{
    MALFORMED, NameKind, OpsError, Repo, command, end_of_options, failure, only_id, only_text,
    require_name, run, run_allowing, short_revision, write_command,
};
use crate::git_env::listings::Gits;
use crate::process::{FailureClass, GitError};
use crate::read::log::is_ref_name;

/// For a git that would ask for a message in an editor, and wait for it here.
pub(super) const WITHOUT_EDITOR: [&str; 2] = ["-c", "core.editor=true"];

// MARK: - Merges

/// How a merge may end.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum MergeMode {
    /// Without a merge commit when it can.
    FastForward,
    FastForwardOnly,
    /// Always with a merge commit.
    NoFastForward,
}

/// Merges `revision` into the current branch. Without a `mode` the config decides. `expected_head` as in
/// `require_head`. The caller has the turn in the lane, here and in all that follow.
pub fn merge(
    repo: &mut Repo,
    revision: &str,
    mode: Option<MergeMode>,
    expected_head: Option<&str>,
) -> Result<(), OpsError> {
    let title = format!("Merge {}", short_revision(revision));
    let plan = Plan::new(Kind::Merge, &title, Mode::Carry);
    let flag: &[&str] = match mode {
        None => &[],
        Some(MergeMode::FastForward) => &["--ff"],
        Some(MergeMode::FastForwardOnly) => &["--ff-only"],
        Some(MergeMode::NoFastForward) => &["--no-ff"],
    };
    let args = [
        repo.rules.own_autostash_config(),
        repo.rules.merge_config(),
        // Git leaves "into main" out of the message, but not the name of any other branch.
        &["-c", "merge.suppressDest="],
        &WITHOUT_EDITOR,
        &["merge", "--no-edit"],
        flag,
        &["--end-of-options", revision],
    ]
    .concat();
    let guard = |repo: &mut Repo| {
        require_head(repo, expected_head)?;
        require_merge_inside(repo, &[revision], false)
    };
    journaled_git(repo, &plan, None, guard, &args, None)
}

/// Moves the local `branch` to `source`, the full name of a ref, unless that would drop commits. Of the branch that is
/// checked out the files follow. Not recorded.
pub fn fast_forward(repo: &mut Repo, branch: &str, source: &str) -> Result<(), OpsError> {
    require_name(NameKind::Branch, branch)?;
    if !source.starts_with("refs/") || !is_ref_name(source) {
        return Err(OpsError::InvalidName {
            what: NameKind::Branch,
            value: source.into(),
        });
    }
    let name = format!("refs/heads/{branch}");
    let refs;
    let args = if head_name(&mut repo.gits)? == name {
        require_merge_inside(repo, &[source], false)?;
        [
            repo.rules.own_autostash_config(),
            repo.rules.merge_config(),
            &["merge", "--ff-only", "--end-of-options", source],
        ]
        .concat()
    } else {
        refs = format!("{source}:{name}");
        vec![
            "fetch",
            "--no-write-fetch-head",
            // Nothing for a submodule comes from here.
            "--no-recurse-submodules",
            "--end-of-options",
            ".",
            &refs,
        ]
    };
    write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;
    Ok(())
}

/// Refuses unless HEAD is still what the user chose the operation for: the full name of a branch, or `HEAD` for one on
/// no branch. `None` asks nothing.
fn require_head(repo: &mut Repo, expected: Option<&str>) -> Result<(), OpsError> {
    match expected {
        Some(expected) if head_name(&mut repo.gits)? != expected => {
            Err(OpsError::HeadMoved(expected.into()))
        }
        _ => Ok(()),
    }
}

/// Whether `ancestor` is `descendant` or comes before it. Only reads, so it needs no turn in the lane.
pub fn is_ancestor(gits: &mut Gits, ancestor: &str, descendant: &str) -> Result<bool, OpsError> {
    let args = [
        "merge-base",
        "--is-ancestor",
        "--end-of-options",
        ancestor,
        descendant,
    ];
    Ok(command(gits, &args, &[0, 1]).run(gits.cancel)?.exit_code == 0)
}

pub(super) fn head_name(gits: &mut Gits) -> Result<String, OpsError> {
    let head = run_allowing(gits, &["symbolic-ref", "-q", "HEAD"], &[0, 1])?;
    Ok(only_text(&head)?.unwrap_or_else(|| "HEAD".into()))
}

// MARK: - Rebases

/// Rebases the current branch onto `onto`. With `stashes_changes` all goes through, or nothing changes: the changes of
/// tracked files are stashed first and put back on the rebased branch, and when anything conflicts, the branch and the
/// changes go back to where they were. Without it a conflict stops the rebase.
pub fn rebase(repo: &mut Repo, onto: &str, stashes_changes: bool) -> Result<(), OpsError> {
    let title = format!("Rebase onto {}", short_revision(onto));
    let plan = Plan::new(Kind::Rebase, &title, Mode::Carry);
    let autostash = stashes_changes.then_some(Autostash::Tracked);
    let guard = |repo: &mut Repo| {
        require_rebased_patches_inside(repo, onto)?;
        require_rebase_inside(repo, onto, None, stashes_changes)
    };
    journaled(repo, &plan, autostash, guard, |repo, stash| {
        if let Some(stash) = stash {
            return rebase_or_roll_back(repo, onto, stash);
        }
        let config = [repo.rules.own_autostash_config(), repo.rules.merge_config()];
        let args = [&config.concat()[..], &["rebase", "--end-of-options", onto]].concat();
        write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;
        Ok(())
    })
}

/// The changes are in `stash`, so the worktree is clean. Fails with another error than `AutostashKept` only when all is
/// as it was, so that the caller can put them back. After a cancel too: nothing stops the gits that lead back.
fn rebase_or_roll_back(repo: &mut Repo, onto: &str, stash: &str) -> Result<(), OpsError> {
    let rules = repo.rules;
    let folder = repo.folder;
    let kept = || OpsError::AutostashKept(Some(stash.into()));
    let original = head_commit(&mut repo.gits)?;
    let args = [rules.merge_config(), &["rebase", "--end-of-options", onto]].concat();
    if let Err(error) = write_command(&mut repo.gits, &args).run(repo.gits.cancel) {
        return Err(repo.without_cancel(|gits| {
            let conflicts = match operation(gits, folder) {
                Ok(Some(Operation::Rebase)) => conflicts(gits).unwrap_or_default(),
                // It never began. When HEAD has moved it did, and nothing can go back.
                Ok(_) if head_commit(gits).as_ref() == Ok(&original) => return error.into(),
                _ => return kept(),
            };
            let abort = [rules.merge_config(), &["rebase", "--abort"]].concat();
            match write_command(gits, &abort).run(gits.cancel) {
                Ok(_) => would_conflict(error, conflicts, false),
                Err(_) => kept(),
            }
        }));
    }
    // A trial. When it goes well it is taken back too: the caller puts the changes back once the rebase is recorded.
    let applied = applies(&mut repo.gits, &["apply", "--index"], stash, rules);
    repo.without_cancel(|gits| {
        let conflicts = conflicts(gits);
        let is_clean = applied.is_ok() && conflicts.as_ref().is_ok_and(Vec::is_empty);
        let original = [&*original, "--"];
        let target: &[&str] = if is_clean { &[] } else { &original };
        let reset = [&["reset", "-q", "--hard"], target].concat();
        if write_command(gits, &reset).run(gits.cancel).is_err() {
            return Err(kept());
        }
        if is_clean {
            return Ok(());
        }
        let paths = conflicts.unwrap_or_default();
        Err(match applied {
            Ok(()) => OpsError::RebaseWouldConflict {
                paths,
                local_changes: true,
            },
            Err(error) => would_conflict(error, paths, true),
        })
    })
}

/// What stopped a rebase that is taken back: its conflicts, or else `error`, such as a cancel.
fn would_conflict(error: GitError, paths: Vec<String>, local_changes: bool) -> OpsError {
    match error {
        GitError::Failed { .. } => OpsError::RebaseWouldConflict {
            paths,
            local_changes,
        },
        error => error.into(),
    }
}

fn head_commit(gits: &mut Gits) -> Result<String, OpsError> {
    only_id(&run(gits, &["rev-parse", "--verify", "HEAD"])?)?.ok_or(MALFORMED)
}

// MARK: - Cherry-pick, revert and reset

/// Picks `commits` in this order. A merge needs its `mainline`: the number of the parent that it is compared with.
pub fn cherry_pick(
    repo: &mut Repo,
    commits: &[String],
    mainline: Option<i64>,
) -> Result<(), OpsError> {
    let title = match commits {
        [] => return Err(OpsError::Unsupported("cherry-pick without commits".into())),
        [commit] => format!("Cherry-pick {}", short_revision(commit)),
        _ => format!("Cherry-pick {} commits", commits.len()),
    };
    require_no_options(commits)?;
    let mainline = valid_mainline(mainline)?;
    let plan = Plan::new(Kind::CherryPick, &title, Mode::Carry);
    let mut args = [repo.rules.merge_config(), &["cherry-pick"]].concat();
    args.extend(mainline.iter().flat_map(|mainline| ["-m", mainline]));
    args.push("--end-of-options");
    args.extend(commits.iter().map(|commit| &**commit));
    let guard = |repo: &mut Repo| require_picks_inside(repo, commits, mainline.as_deref());
    journaled_git(repo, &plan, None, guard, &args, None)
}

/// `mainline` as in `cherry_pick`: the side of a merge that stays.
pub fn revert(repo: &mut Repo, commit: &str, mainline: Option<i64>) -> Result<(), OpsError> {
    require_no_options(&[commit.into()])?;
    let mainline = valid_mainline(mainline)?;
    let title = format!("Revert {}", short_revision(commit));
    let plan = Plan::new(Kind::Revert, &title, Mode::Carry);
    let config = [repo.rules.merge_config(), &WITHOUT_EDITOR].concat();
    let mut args = [&config[..], &["revert", "--no-edit"]].concat();
    args.extend(mainline.iter().flat_map(|mainline| ["-m", mainline]));
    args.extend(["--end-of-options", commit]);
    let guard = |repo: &mut Repo| require_picks_inside(repo, &[commit.into()], mainline.as_deref());
    journaled_git(repo, &plan, None, guard, &args, None)
}

/// Before git 2.44 a cherry-pick and a revert read options behind `--end-of-options` too, and `--output=` writes a file.
fn require_no_options(commits: &[String]) -> Result<(), OpsError> {
    match commits.iter().find(|commit| commit.starts_with('-')) {
        Some(commit) => Err(failure(
            FailureClass::Other,
            format!("fatal: bad revision '{commit}'"),
        )),
        None => Ok(()),
    }
}

fn valid_mainline(mainline: Option<i64>) -> Result<Option<String>, OpsError> {
    let mainline = mainline.map(|mainline| mainline.to_string());
    if let Some(mainline) = &mainline {
        require_name(NameKind::Mainline, mainline)?;
    }
    Ok(mainline)
}

/// What follows the branch in a reset. The rest stays as it is.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ResetMode {
    Soft,
    /// The index.
    Mixed,
    /// The index and the files. Local changes are thrown away.
    Hard,
}

/// Moves the current branch to `revision`. `expected_head` as in `merge`.
pub fn reset(
    repo: &mut Repo,
    revision: &str,
    mode: ResetMode,
    expected_head: Option<&str>,
) -> Result<(), OpsError> {
    let is_hard = mode == ResetMode::Hard;
    let title = format!("Reset to {}", short_revision(revision));
    let recorded = if is_hard { Mode::Discard } else { Mode::Index };
    let plan = Plan {
        discards: is_hard.then(|| Scope {
            is_whole_worktree: true,
            reset_to: Some(revision.into()),
            ..Scope::default()
        }),
        ..Plan::new(Kind::Reset, &title, recorded)
    };
    let flag = match mode {
        ResetMode::Soft => "--soft",
        ResetMode::Mixed => "--mixed",
        ResetMode::Hard => "--hard",
    };
    let args = [
        &["reset", "-q", flag],
        end_of_options(revision),
        &[revision, "--"],
    ]
    .concat();
    let guard = |repo: &mut Repo| {
        require_head(repo, expected_head)?;
        if is_hard {
            require_reset_inside(repo, revision)?;
        }
        Ok(())
    };
    journaled_git(repo, &plan, None, guard, &args, None)
}

// MARK: - An operation that has stopped

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Step {
    Continue,
    /// Back to where it began.
    Abort,
    /// On without the commit or the patch that it stopped on.
    Skip,
}

/// Goes on with `stopped`, or ends it. One that is completed is recorded as a whole. An abort is not recorded, and
/// forgets what was kept of the operation for that.
pub fn sequencer(repo: &mut Repo, stopped: Option<Operation>, step: Step) -> Result<(), OpsError> {
    let stopped = stopped.ok_or(OpsError::NoOperation)?;
    let (verb, kind) = match stopped {
        Operation::Merge => ("merge", Kind::Merge),
        Operation::Rebase => ("rebase", Kind::Rebase),
        Operation::CherryPick => ("cherry-pick", Kind::CherryPick),
        Operation::Revert => ("revert", Kind::Revert),
        Operation::Am => ("am", Kind::Am),
    };
    let (flag, title) = match step {
        Step::Continue => ("--continue", "Continue"),
        Step::Abort => ("--abort", "Abort"),
        Step::Skip => ("--skip", "Skip"),
    };
    if (stopped, step) == (Operation::Merge, Step::Skip) {
        return Err(OpsError::Unsupported("git merge --skip".into()));
    }
    let config = [repo.rules.merge_config(), &WITHOUT_EDITOR].concat();
    let args = [&config[..], &[verb, flag]].concat();
    if step == Step::Abort {
        return abort(repo, stopped, &args);
    }
    let plan = Plan {
        completes: true,
        ..Plan::new(kind, title, Mode::Carry)
    };
    let guard = |repo: &mut Repo| require_rest_inside(repo, stopped, step == Step::Skip);
    journaled_git(repo, &plan, None, guard, &args, None)
}

fn abort(repo: &mut Repo, stopped: Operation, args: &[&str]) -> Result<(), OpsError> {
    require_abort_inside(repo, stopped)?;
    let aborted = write_command(&mut repo.gits, args).run(repo.gits.cancel);
    let folder = repo.folder;
    // One that was cancelled may have done all of it.
    if aborted.is_ok() || repo.without_cancel(|gits| operation(gits, folder)) == Ok(None) {
        clear_pending(repo);
    }
    aborted?;
    Ok(())
}
