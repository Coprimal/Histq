//! Runs git for the diffs of a repository, and for a file as it was.
//!
//! Every command here is a read. Reads never go to a remote, so in a partial clone they can miss an object, which is an
//! error of its own: the host can offer to fetch it.

use std::time::Duration;

use serde::Deserialize;

use super::{FORMAT, NO_DIRTY_SUBMODULES, command, commit_or_empty_tree};
use crate::git_env::nullable;
use crate::process::{CancelToken, GitCommand, GitError};

/// How long git may take to say whether a repository is a partial clone.
const PROBE_TIMEOUT: Duration = Duration::from_secs(10);

/// What a diff is between.
#[derive(Clone, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
pub enum Source {
    /// The index and the worktree.
    Unstaged,
    /// `HEAD`, or nothing on a branch without a commit, and the index.
    Staged,
    /// The first parent of a commit, or nothing without one, and the commit. So the files of a merge are those that the
    /// list of its files has: `--cc` leaves out what it took from one side.
    Commit(String),
    /// Two commits, or one and the worktree, where neither untracked files nor changes in a submodule count.
    Compare {
        base: String,
        #[serde(deserialize_with = "nullable")]
        head: Option<String>,
    },
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Query {
    pub source: Source,
    /// From the root of the worktree, never patterns; all when empty. A rename needs both of its paths.
    pub paths: Vec<String>,
    /// The lines around a change, 3 without it. At least 1: `git apply` puts a hunk without any in a wrong place.
    pub context: Option<i64>,
    pub ignores_whitespace: bool,
}

/// The diffs that are also read as text.
#[derive(Clone, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
pub enum PatchSource {
    Unstaged,
    Staged,
    Commit(String),
    /// The first parent of `HEAD`, or nothing without one, and the index: what an amended commit would change.
    StagedAgainstParent,
    /// What `head` changed since it left `base`.
    Branch {
        base: String,
        head: String,
    },
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum DiffError {
    Git(GitError),
    /// The repository is a partial clone and lacks an object.
    MissingObjects {
        /// As in `GitError::Failed`.
        stderr_tail: String,
    },
}

impl From<GitError> for DiffError {
    fn from(error: GitError) -> Self {
        Self::Git(error)
    }
}

/// Runs the git of a diff, for `parse`.
pub fn read_diff(
    new_git: &mut dyn FnMut() -> GitCommand,
    query: &Query,
    cancel: &CancelToken,
) -> Result<Vec<u8>, DiffError> {
    let mut options = Vec::new();
    if let Some(context) = query.context {
        options.push(format!("-U{}", context.max(1)));
    }
    if query.ignores_whitespace {
        options.push("-w".into());
    }
    let paths = &query.paths;
    let args = match &query.source {
        Source::Unstaged => unstaged(options, paths),
        Source::Staged => staged(options, None, paths),
        Source::Commit(revision) => commit(revision, options, paths),
        Source::Compare { base, head } => {
            if head.is_none() {
                options.push(NO_DIRTY_SUBMODULES.into());
            }
            let revisions: Vec<_> = [Some(base), head.as_ref()].into_iter().flatten().collect();
            arguments(&["diff"], options, &revisions, paths)
        }
    };
    run(new_git, &args, cancel)
}

/// A diff as git prints it, with the arguments of `read_diff`.
pub fn read_patch(
    new_git: &mut dyn FnMut() -> GitCommand,
    source: &PatchSource,
    cancel: &CancelToken,
) -> Result<Vec<u8>, DiffError> {
    let options = Vec::new();
    let args = match source {
        PatchSource::Unstaged => unstaged(options, &[]),
        PatchSource::Staged => staged(options, None, &[]),
        PatchSource::Commit(revision) => commit(revision, options, &[]),
        PatchSource::StagedAgainstParent => {
            let parent = commit_or_empty_tree(new_git, "HEAD^^{commit}", cancel)?;
            staged(options, Some(parent), &[])
        }
        PatchSource::Branch { base, head } => {
            // Three dots: from their merge base on, so what only `base` got since then does not show.
            let range = format!("{base}...{head}");
            arguments(&["diff"], vec![NO_DIRTY_SUBMODULES.into()], &[&range], &[])
        }
    };
    run(new_git, &args, cancel)
}

/// The files that a `Source::Compare` changes, as `git diff --name-status -z` lists them.
pub fn read_changed_files(
    new_git: &mut dyn FnMut() -> GitCommand,
    base: &str,
    head: Option<&str>,
    cancel: &CancelToken,
) -> Result<Vec<u8>, DiffError> {
    let mut args = vec![
        "diff",
        "--no-color",
        "--no-ext-diff",
        "--no-textconv",
        "--no-relative",
        "--name-status",
        "-z",
        "-M",
    ];
    if head.is_none() {
        args.push(NO_DIRTY_SUBMODULES);
    }
    args.extend(["--end-of-options", base]);
    args.extend(head);
    args.push("--");
    run(new_git, &args, cancel)
}

/// The bytes of `path`, from the root of the worktree, as `revision` has it. An empty `revision` is the index, and `:2`
/// and `:3` are the sides of a conflict.
pub fn read_file(
    new_git: &mut dyn FnMut() -> GitCommand,
    revision: &str,
    path: &str,
    cancel: &CancelToken,
) -> Result<Vec<u8>, DiffError> {
    // With `:<path>` a file `2:notes` of the index would be read as a side of `notes`.
    let revision = if revision.is_empty() { ":0" } else { revision };
    let object = format!("{revision}:{path}");
    // Not `git show`: an index or a tree can name a commit there, which `show` prints as the repository's config says.
    let args = ["cat-file", "blob", "--end-of-options", &object];
    run(new_git, &args, cancel)
}

// MARK: - Arguments

/// Of a diff between two commits as a host shows it: a submodule is one line with its commits, whatever the config says,
/// and a `.gitmodules` that git cannot read stops nothing.
pub(crate) fn between_commits(base: &String, head: &String) -> Vec<String> {
    let options = vec!["--submodule=short".into(), NO_DIRTY_SUBMODULES.into()];
    arguments(&["diff"], options, &[base, head], &[])
}

fn unstaged(mut options: Vec<String>, paths: &[String]) -> Vec<String> {
    options.push(NO_DIRTY_SUBMODULES.into());
    arguments(&["diff"], options, &[], paths)
}

fn staged(mut options: Vec<String>, base: Option<String>, paths: &[String]) -> Vec<String> {
    options.push(NO_DIRTY_SUBMODULES.into());
    let revisions: Vec<_> = base.iter().collect();
    arguments(&["diff", "--cached"], options, &revisions, paths)
}

fn commit(revision: &String, options: Vec<String>, paths: &[String]) -> Vec<String> {
    // Not `-m --first-parent`: with these diff-tree shows the diffs against all parents.
    let verb = [
        "diff-tree",
        "-r",
        "-p",
        "--root",
        "--diff-merges=first-parent",
        "--no-commit-id",
    ];
    arguments(&verb, options, &[revision], paths)
}

fn arguments(
    verb: &[&str],
    options: Vec<String>,
    revisions: &[&String],
    paths: &[String],
) -> Vec<String> {
    let mut args = vec!["--literal-pathspecs".to_owned()];
    args.extend(verb.iter().chain(&FORMAT).map(|&arg| arg.into()));
    args.extend(options);
    if !revisions.is_empty() {
        args.push("--end-of-options".into());
        args.extend(revisions.iter().map(|&revision| revision.clone()));
    }
    args.push("--".into());
    args.extend_from_slice(paths);
    args
}

// MARK: - Running

/// What git writes to stdout for `args`. Tells a missing object of a partial clone from any other failure.
fn run(
    new_git: &mut dyn FnMut() -> GitCommand,
    args: &[impl AsRef<str>],
    cancel: &CancelToken,
) -> Result<Vec<u8>, DiffError> {
    let error = match command(new_git, args, &[0]).run(cancel) {
        Ok(output) => return Ok(output.stdout),
        Err(error) => error,
    };
    let GitError::Failed { stderr_tail, .. } = &error else {
        return Err(error.into());
    };
    let text = stderr_tail.to_lowercase();
    let has = |needles: &[&str]| needles.iter().any(|needle| text.contains(needle));
    // `cat-file` only says `bad file`, as it also does in a broken repository, where no fetch would help.
    if has(&["lazy fetching disabled", "promisor remote"])
        || (has(&["bad object", "bad file", "missing blob", "unable to read"])
            && is_partial_clone(new_git, cancel)?)
    {
        let stderr_tail = stderr_tail.clone();
        return Err(DiffError::MissingObjects { stderr_tail });
    }
    Err(error.into())
}

/// `false` when git cannot tell. Only a cancel is an error.
fn is_partial_clone(
    new_git: &mut dyn FnMut() -> GitCommand,
    cancel: &CancelToken,
) -> Result<bool, GitError> {
    let args = [
        "config",
        "--name-only",
        "--get-regexp",
        r"^(remote\..+\.promisor|extensions\.partialclone)$",
    ];
    let mut git = command(new_git, &args, &[0, 1]);
    git.timeout = Some(PROBE_TIMEOUT);
    match git.run(cancel) {
        Ok(output) => Ok(output.exit_code == 0),
        Err(GitError::Cancelled) => Err(GitError::Cancelled),
        Err(_) => Ok(false),
    }
}
