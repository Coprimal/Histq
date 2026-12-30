//! What Histq does to a repository.
//!
//! An operation runs some gits while its caller has the turn in the lane, those that write one after the other. A cancel
//! stops them, but not what puts changes back or records what was done: those gits run by themselves, each with a time
//! limit.

mod autostash;
pub mod frame;
pub mod guards;
pub mod journal;
pub mod repo_state;

use std::path::Path;
use std::time::Duration;

use serde::Deserialize;

use crate::base::ids::Oid;
use crate::base::paths::PathRules;
use crate::diff;
use crate::git_env::guard::add_config;
use crate::git_env::listings::{Gits, ListingError};
use crate::ops::journal::file::Limits;
use crate::ops::journal::step::UndoError;
use crate::process::{GitCommand, GitError};
use crate::read::submodules::Links;

/// Of a git that reads after a cancel.
const READ_TIMEOUT: Duration = Duration::from_secs(30);
/// Of one that writes then: a large worktree must not be left half written.
pub const WRITE_TIMEOUT: Duration = Duration::from_secs(600);

/// Where the two apps differ. The host chooses.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Rules {
    pub path: PathRules,
    /// Whether what git is about to write is checked for links, or git is trusted to stay in the worktree.
    pub links: Links,
    /// Whether a merge may move a file along with its folder, as the user's git does. That can lead it into a folder
    /// that nobody looked at before.
    pub directory_renames: bool,
    /// Whether the user's `merge.autoStash` and `rebase.autoStash` count in a pull, or only what the host asks for.
    pub autostash_config: bool,
    /// Whether a remote must be one that git lists, or may be written as git takes it.
    pub listed_remotes: bool,
    /// Whether git may use the protocols that it allows only to a user, such as that of a plain path.
    pub protocol_from_user: bool,
}

/// What an operation works with.
pub struct Repo<'a> {
    pub gits: Gits<'a>,
    /// Gits that also run after a cancel. Use `without_cancel`, which gives them their time.
    pub uncancelled: Gits<'a>,
    /// The folder of both, absolute: the worktree or a folder in it.
    pub folder: &'a str,
    /// The file of the undo journal. Without one nothing is recorded.
    pub journal: Option<&'a Path>,
    pub limits: Limits,
    pub rules: Rules,
}

impl Repo<'_> {
    /// Runs `work` with gits that no cancel of the operation stops. Each has a time limit, since nobody can stop it.
    pub fn without_cancel<T>(&mut self, work: impl FnOnce(&mut Gits) -> T) -> T {
        let Gits { new, cancel } = &mut self.uncancelled;
        let mut new = || {
            let mut git = new();
            git.timeout = Some(READ_TIMEOUT);
            git
        };
        work(&mut Gits {
            new: &mut new,
            cancel,
        })
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum OpsError {
    Git(GitError),
    /// Never a `ListingError::Git`.
    Listing(ListingError),
    /// Git could leave the worktree through this path.
    PathInsideLink(String),
    /// A path of a listing that is not UTF-8, as git quotes it. A guard would look at another file than git does.
    UnreadablePath(String),
    /// A path that leads out of the worktree or into a `.git`, or that is below a link.
    UnsafePath(String),
    /// The user's changes could not be put back where they were. They are in the stash of this commit. `None` when git
    /// did not say whether there is a new stash, or which: if they are not in the worktree, they are in the newest one.
    AutostashKept(Option<String>),
    UndoFailed(UndoError),
    /// The system did not let this process write or delete the file at `path`.
    Disk {
        path: String,
        error: String,
    },
}

impl From<UndoError> for OpsError {
    fn from(error: UndoError) -> Self {
        Self::UndoFailed(error)
    }
}

impl From<GitError> for OpsError {
    fn from(error: GitError) -> Self {
        Self::Git(error)
    }
}

impl From<ListingError> for OpsError {
    fn from(error: ListingError) -> Self {
        match error {
            ListingError::Git(error) => Self::Git(error),
            error => Self::Listing(error),
        }
    }
}

/// Git wrote something else than what it was asked for.
const MALFORMED: OpsError = OpsError::Listing(ListingError::Malformed);

// MARK: - Gits

/// The git for `args`. `Gits::command` would stop it after 10 s, but in a large worktree it can take longer.
fn command(gits: &mut Gits, args: &[&str], codes: &[i32]) -> GitCommand {
    diff::command(gits.new, args, codes)
}

/// As `command`, for a git that writes.
fn write_command(gits: &mut Gits, args: &[&str]) -> GitCommand {
    let mut git = command(gits, args, &[0]);
    git.timeout = git.timeout.map(|time| time.max(WRITE_TIMEOUT));
    git
}

/// Keeps a git that reads the index from running the program that a repository can name for it. For what runs with
/// every refresh. Not with `-c`: the guard would no longer know the git, and look into each nested repository.
fn without_fsmonitor(git: &mut GitCommand) {
    add_config(&mut git.env, &[("core.fsmonitor".into(), "false".into())]);
}

/// What git writes to stdout for `args`.
fn run(gits: &mut Gits, args: &[&str]) -> Result<Vec<u8>, GitError> {
    run_allowing(gits, args, &[0])
}

fn run_allowing(gits: &mut Gits, args: &[&str], codes: &[i32]) -> Result<Vec<u8>, GitError> {
    Ok(command(gits, args, codes).run(gits.cancel)?.stdout)
}

// MARK: - Names and ids

/// Whether `text` is a whole object id as git writes it.
fn is_full_id(text: &str) -> bool {
    Oid::from_hex(text.as_bytes()).is_some()
}

/// The text that is all of git's output, without its line feed; `None` when it is empty.
fn only_text(output: &[u8]) -> Result<Option<String>, OpsError> {
    let text = output.strip_suffix(b"\n").unwrap_or(output);
    let text = str::from_utf8(text).map_err(|_| MALFORMED)?;
    Ok((!text.is_empty()).then(|| text.into()))
}

/// As `only_text`, for the output that is one object id.
fn only_id(output: &[u8]) -> Result<Option<String>, OpsError> {
    let id = only_text(output)?;
    if id.as_ref().is_some_and(|id| !is_full_id(id)) {
        return Err(MALFORMED);
    }
    Ok(id)
}
