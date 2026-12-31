//! Patches from outside: applied to the worktree, or as commits. A patch may be anything. It goes to git only as its
//! stdin, and git writes through a link in the worktree when a patch names a file below it, so its paths are checked
//! first.

use std::borrow::Cow;
use std::collections::HashSet;

use serde::Serialize;

use super::frame::journaled;
use super::guards::{require_mailbox_inside, require_patch_inside, top_level};
use super::history::WITHOUT_EDITOR;
use super::journal::record::Plan;
use super::journal::{Kind, Mode};
use super::repo_state::{Operation, conflicts, operation};
use super::{OpsError, Repo, command, is_set, write_command};
use crate::diff::patch_file::validate;
use crate::process::{FailureClass, GitError};

const NO_WARNINGS: &str = "--whitespace=nowarn";

/// What a patch did to the worktree.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Outcome {
    /// Nothing is staged, and new files are untracked.
    Applied,
    /// Merged, and staged.
    Merged,
    /// Merged, with conflicts.
    Conflicts,
}

/// Git takes a patch without its last line feed for a broken one.
fn valid(patch: &[u8]) -> Result<Cow<'_, [u8]>, OpsError> {
    Ok(if validate(patch)? {
        [patch, b"\n"].concat().into()
    } else {
        patch.into()
    })
}

/// Applies `patch`, a diff or mails, to the worktree. When it does not fit, git merges it. Not recorded. The caller has
/// the turn in the lane, here and in `apply_mails`.
pub fn apply(repo: &mut Repo, patch: &[u8]) -> Result<Outcome, OpsError> {
    let patch = valid(patch)?;
    let rules = repo.rules.path;
    // From a folder below the top git leaves out what is outside of it, without a word.
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    let (old, output) = repo.gits.inside(&top, |gits| {
        require_patch_inside(gits, &top, &patch, &[], rules)?;
        let old: HashSet<_> = conflicts(gits)?.into_iter().collect();
        let mut check = command(gits, &["apply", "--check", NO_WARNINGS], &[0, 1]);
        check.stdin = Some(patch.to_vec());
        if check.run(gits.cancel)?.exit_code == 0 {
            let mut git = write_command(gits, &["apply", NO_WARNINGS]);
            git.stdin = Some(patch.to_vec());
            git.run(gits.cancel)?;
            return Ok::<_, OpsError>((old, None));
        }
        let mut git = write_command(gits, &["apply", "--3way", NO_WARNINGS]);
        git.stdin = Some(patch.to_vec());
        // It ends with 1 for conflicts, and when it did nothing.
        git.allowed_exit_codes = vec![0, 1];
        Ok((old, Some(git.run(gits.cancel)?)))
    })?;
    let Some(output) = output else {
        return Ok(Outcome::Applied);
    };
    let now = repo.without_cancel(conflicts)?;
    if now.iter().any(|path| !old.contains(path)) {
        return Ok(Outcome::Conflicts);
    }
    if output.exit_code == 0 {
        return Ok(Outcome::Merged);
    }
    Err(OpsError::Git(GitError::Failed {
        class: FailureClass::Other,
        exit_code: output.exit_code,
        signal: None,
        stderr_tail: output.stderr_tail,
    }))
}

/// Applies the mails in `patch`, `count` of them, as commits. A conflict stops it as it stops a cherry-pick. When a
/// patch does not fit at all there is nothing to resolve, and all of it is taken back.
pub fn apply_mails(repo: &mut Repo, patch: &[u8], count: usize) -> Result<(), OpsError> {
    let patch = valid(patch)?;
    let title = match count {
        1 => "Apply patch".into(),
        _ => format!("Apply {count} patches"),
    };
    let plan = Plan::new(Kind::Am, &title, Mode::Carry);
    // Said to both gits, so that the one that applies the patches reads what was checked.
    let keeps_cr = is_set(&mut repo.gits, "am.keepcr")?;
    let guard = |repo: &mut Repo| require_mailbox_inside(repo, &patch, keeps_cr);
    journaled(repo, &plan, None, guard, |repo, _| {
        let folder = repo.folder;
        let had_stopped = operation(&mut repo.gits, folder)?.is_some();
        let (top, _) = top_level(&mut repo.gits, folder)?;
        let cr = if keeps_cr {
            "--keep-cr"
        } else {
            "--no-keep-cr"
        };
        let am = ["am", "--3way", "--patch-format=mbox", NO_WARNINGS, cr];
        let applied = repo.gits.inside(&top, |gits| {
            let mut git = write_command(gits, &am);
            git.stdin = Some(patch.to_vec());
            git.run(gits.cancel)
        });
        let Err(mut error) = applied else {
            return Ok(());
        };
        // After a cancel the user decides about what stopped.
        if let GitError::Failed { stderr_tail, .. } = &mut error
            && !had_stopped
        {
            let is_taken_back = repo.without_cancel(|gits| {
                let is_stuck = operation(gits, folder) == Ok(Some(Operation::Am))
                    && conflicts(gits).is_ok_and(|paths| paths.is_empty());
                let abort = [&WITHOUT_EDITOR[..], &["am", "--abort"]].concat();
                is_stuck && write_command(gits, &abort).run(gits.cancel).is_ok()
            });
            if is_taken_back {
                // They say how to go on.
                let lines = stderr_tail.split_inclusive('\n');
                *stderr_tail = lines.filter(|line| !line.starts_with("hint: ")).collect();
            }
        }
        Err(error.into())
    })
}
