//! What Histq does to a repository.
//!
//! An operation runs some gits while its caller has the turn in the lane, those that write one after the other. A cancel
//! stops them, but not what puts changes back or records what was done: those gits run by themselves, each with a time
//! limit.

mod autostash;
pub mod clone;
pub mod demo;
pub mod discard;
pub mod files;
pub mod frame;
pub mod guards;
pub mod history;
pub mod index;
pub mod init;
pub mod journal;
pub mod network;
pub mod patch;
pub mod pull;
pub mod rebase_todo;
pub mod refs;
pub mod remotes;
pub mod repo_state;
pub mod stash;
pub mod submodules;
pub mod worktrees;

use std::path::Path;
use std::time::Duration;

use serde::{Deserialize, Serialize};
use unicode_segmentation::UnicodeSegmentation;

use crate::base::ids::{Oid, is_object_id};
use crate::base::paths::PathRules;
use crate::base::redact;
use crate::diff;
use crate::diff::patch_file::PatchFileError;
use crate::git_env::AskPassMissing;
use crate::git_env::guard::add_config;
use crate::git_env::listings::{Gits, ListingError};
use crate::ops::clone::Left;
use crate::ops::demo::NoDemo;
use crate::ops::init::Unfit;
use crate::ops::journal::file::Limits;
use crate::ops::journal::step::UndoError;
use crate::ops::network::{RemoteFailure, Tags, Withheld};
use crate::ops::pull::source_and_branch;
use crate::ops::rebase_todo::TodoError;
use crate::ops::submodules::{Failure, Invalid, Skipped};
use crate::ops::worktrees::is_worktree_path;
use crate::process::{FailureClass, GitCommand, GitError};
use crate::read::log::is_ref_name;
use crate::read::submodules::Links;

/// Of a git that reads after a cancel.
const READ_TIMEOUT: Duration = Duration::from_secs(30);
/// Of one that writes then: a large worktree must not be left half written.
pub const WRITE_TIMEOUT: Duration = Duration::from_secs(600);
/// How long the paths in one command line may be. Windows has 32,767 characters for all of it.
const MAX_PATHS: usize = 24 << 10;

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
    /// Whether the user's `merge.autoStash` and `rebase.autoStash` count in a merge, a rebase and a pull, or only what
    /// the host asks for.
    pub autostash_config: bool,
    /// Whether a remote must be one that git lists, or may be written as git takes it.
    pub listed_remotes: bool,
    /// Whether git may use the protocols that it allows only to a user, such as that of a plain path.
    pub protocol_from_user: bool,
}

impl Rules {
    /// What goes before the verb of a git that may merge. A `subtree` in the user's `pull.twohead` would lead a merge
    /// elsewhere too. A rebase, a cherry-pick and a revert do not take that from here: see `require_plain_default`.
    fn merge_config(self) -> &'static [&'static str] {
        if self.directory_renames {
            &[]
        } else {
            &[
                "-c",
                "pull.twohead=ort",
                "-c",
                "merge.directoryRenames=false",
            ]
        }
    }

    /// The same for one that would stash the changes itself when the config says so.
    fn own_autostash_config(self) -> &'static [&'static str] {
        if self.autostash_config {
            &[]
        } else {
            &[
                "-c",
                "rebase.autoStash=false",
                "-c",
                "merge.autoStash=false",
            ]
        }
    }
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
    InvalidName {
        what: NameKind,
        value: String,
    },
    /// Git would take none for all.
    NoPaths,
    /// A rebase that had to put changes back, or go through. The branch and the changes are as they were.
    RebaseWouldConflict {
        /// From the top of the worktree. Can be empty.
        paths: Vec<String>,
        /// Whether the changes did not fit the rebased branch, or a commit did not fit.
        local_changes: bool,
    },
    /// HEAD is not on this branch any more, or not detached any more when this is `HEAD`. Nothing was changed.
    HeadMoved(String),
    /// No stash has this commit any more.
    StashNotFound(String),
    /// What should be a patch is none.
    Patch(PatchFileError),
    /// The rows of an interactive rebase cannot be made, or not be run.
    Todo(TodoError),
    /// There is nothing to go on with.
    NoOperation,
    /// What the operation does not do.
    Unsupported(String),
    /// Git's folder at this path is on a server, but the worktree is not, so nobody looks at what is in there.
    GitDirOnShare(String),
    /// A pull into a branch that is not checked out, which stopped before it changed the branch.
    PullWouldConflict {
        branch: String,
        /// From the top of the worktree. Git names none for a rebase.
        paths: Vec<String>,
    },
    /// The same for what git only does in a worktree, and why.
    PullNeedsCheckout {
        branch: String,
        reason: String,
    },
    /// The remote does not have the commits of the pull request any more.
    PullRequestChanged,
    NoCommonHistory,
    /// Nothing was cloned: something is at this path already.
    FolderExists(String),
    /// A clone failed, and what it made at `path` is still there.
    CloneLeft {
        path: String,
        left: Left,
        /// Why it failed.
        error: Box<OpsError>,
    },
    /// The demo at `path` was not removed, and nothing in it was touched.
    DemoRefused {
        reason: NoDemo,
        path: String,
    },
    /// No repository was made at `path`, and nothing else either.
    InitRefused {
        reason: Unfit,
        path: String,
    },
    /// Git lists no worktree at this path.
    NotAWorktree(String),
    /// The main one cannot be removed.
    MainWorktree(String),
    /// The one that the operation runs in: git would delete the folder under its caller.
    CurrentWorktree(String),
    /// This one is in the folder of the one to remove, and git would delete it too. It can be the main one.
    WorktreeInside(String),
    /// The system did not let this process write or delete the file at `path`.
    Disk {
        path: String,
        error: String,
    },
    /// Git got no token although the profile may have one, and could not sign in.
    TokenWithheld {
        reason: Withheld,
        /// Git's own.
        error: Box<OpsError>,
    },
    /// These remotes failed, and all others were fetched.
    RemotesFailed {
        failures: Vec<RemoteFailure>,
        /// Of the others, as a fetch in the background gives them.
        tags: Tags,
    },
    /// A fetch would come back to this group of remotes without an end. Nothing was fetched.
    RemoteGroupLoop(String),
    /// These submodules could not be updated. All others were, but for those that were left alone.
    SubmodulesFailed {
        failures: Vec<Failure>,
        skipped: Vec<Skipped>,
    },
    /// Something about a submodule is not fit for git, or not what it should be.
    InvalidSubmodule {
        what: Invalid,
        /// A URL without its password.
        value: String,
    },
    /// There is no program that refuses to ask, so git could ask the user for a password.
    AskPassMissing,
}

impl From<UndoError> for OpsError {
    fn from(error: UndoError) -> Self {
        Self::UndoFailed(error)
    }
}

impl From<PatchFileError> for OpsError {
    fn from(error: PatchFileError) -> Self {
        Self::Patch(error)
    }
}

impl From<TodoError> for OpsError {
    fn from(error: TodoError) -> Self {
        Self::Todo(error)
    }
}

impl From<AskPassMissing> for OpsError {
    fn from(_: AskPassMissing) -> Self {
        Self::AskPassMissing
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

/// The apps give each message in UTF-8. With another `i18n.commitEncoding` git would take its bytes for letters of that
/// one.
fn store_as_utf8(git: &mut GitCommand) {
    let encoding = ("i18n.commitEncoding".into(), "UTF-8".into());
    add_config(&mut git.env, &[encoding]);
}

/// As the failure of a git that says `text`.
fn failure(class: FailureClass, text: impl Into<String>) -> OpsError {
    let error = GitError::Failed {
        class,
        exit_code: 1,
        signal: None,
        stderr_tail: text.into(),
    };
    error.into()
}

/// What git writes to stdout for `args`.
fn run(gits: &mut Gits, args: &[&str]) -> Result<Vec<u8>, GitError> {
    run_allowing(gits, args, &[0])
}

fn run_allowing(gits: &mut Gits, args: &[&str], codes: &[i32]) -> Result<Vec<u8>, GitError> {
    Ok(command(gits, args, codes).run(gits.cancel)?.stdout)
}

/// Whether the config sets `name` to true.
fn is_set(gits: &mut Gits, name: &str) -> Result<bool, GitError> {
    let args = ["config", "--type=bool", "--get", name];
    Ok(run_allowing(gits, &args, &[0, 1])?.trim_ascii() == b"true")
}

/// What keeps `value` from being an option of `checkout`, `reset` or `remote remove`: nothing, unless it starts like
/// one. Before git 2.44 the first two take an `--end-of-options` for a revision, and the last one does before 2.39.
fn end_of_options(value: &str) -> &'static [&'static str] {
    if value.starts_with('-') {
        &["--end-of-options"]
    } else {
        &[]
    }
}

/// The git that writes for `args`, then `rest`, a `--` and `paths`. It reads the paths from stdin when no command line
/// holds them.
fn write_to_paths(gits: &mut Gits, args: &[&str], rest: &[&str], paths: &[String]) -> GitCommand {
    // A path with a NUL would be two in there, and no system takes it as an argument.
    if batches(paths).len() > 1 && !paths.iter().any(|path| path.contains('\0')) {
        let from_stdin = ["--pathspec-from-file=-", "--pathspec-file-nul"];
        let mut git = write_command(gits, &[args, &from_stdin, rest, &["--"]].concat());
        git.stdin = Some(paths.join("\0").into());
        return git;
    }
    let mut args = [args, rest, &["--"]].concat();
    args.extend(paths.iter().map(|path| &**path));
    write_command(gits, &args)
}

/// `paths` in parts that a command line holds.
fn batches(mut paths: &[String]) -> Vec<&[String]> {
    let mut batches = Vec::new();
    while !paths.is_empty() {
        let mut length = 0;
        let fitting = paths.iter().take_while(|path| {
            // Windows needs quotes and a space.
            length += path.len() + 3;
            length <= MAX_PATHS
        });
        let (batch, rest) = paths.split_at(fitting.count().max(1));
        batches.push(batch);
        paths = rest;
    }
    batches
}

// MARK: - Names and ids

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum NameKind {
    Branch,
    Tag,
    Remote,
    #[serde(skip_deserializing)]
    ObjectId,
    #[serde(skip_deserializing)]
    RemoteUrl,
    /// Of a fetch, as `<ref>:<branch>`.
    #[serde(skip_deserializing)]
    Refspec,
    /// Which parent of a merge a cherry-pick or a revert is about, from 1 on.
    #[serde(skip_deserializing)]
    Mainline,
    /// The absolute path of a new worktree.
    #[serde(skip_deserializing)]
    WorktreePath,
}

/// Whether git takes `name` for a new branch, tag or remote, and never for an option or for HEAD. Of the others only the
/// form counts.
pub fn is_valid_name(kind: NameKind, name: &str) -> bool {
    if name.starts_with('-') {
        return false;
    }
    match kind {
        NameKind::Branch => name != "HEAD" && is_ref_name(&format!("refs/heads/{name}")),
        NameKind::Tag => is_ref_name(&format!("refs/tags/{name}")),
        NameKind::Remote => {
            let is_allowed = |byte: u8| byte.is_ascii_alphanumeric() || b"._-".contains(&byte);
            name.bytes().all(is_allowed) && is_ref_name(&format!("refs/remotes/{name}/x"))
        }
        NameKind::ObjectId => is_object_id(name),
        NameKind::RemoteUrl => !name.is_empty() && !name.contains(is_control_or_format),
        NameKind::Refspec => source_and_branch(name).is_some(),
        NameKind::Mainline => {
            name.bytes().all(|byte| byte.is_ascii_digit())
                && name.parse::<i32>().is_ok_and(|number| number > 0)
        }
        NameKind::WorktreePath => is_worktree_path(name, PathRules::HOST),
    }
}

/// Of the categories Cc and Cf of Unicode 15.1. The second one shows nothing, or changes the order of what is shown.
fn is_control_or_format(c: char) -> bool {
    c.is_control()
        || matches!(c, '\u{AD}' | '\u{600}'..='\u{605}' | '\u{61C}' | '\u{6DD}' | '\u{70F}' | '\u{890}'..='\u{891}'
            | '\u{8E2}' | '\u{180E}' | '\u{200B}'..='\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2060}'..='\u{2064}'
            | '\u{2066}'..='\u{206F}' | '\u{FEFF}' | '\u{FFF9}'..='\u{FFFB}' | '\u{110BD}' | '\u{110CD}'
            | '\u{13430}'..='\u{1343F}' | '\u{1BCA0}'..='\u{1BCA3}' | '\u{1D173}'..='\u{1D17A}' | '\u{E0001}'
            | '\u{E0020}'..='\u{E007F}')
}

fn require_name(kind: NameKind, name: &str) -> Result<(), OpsError> {
    if is_valid_name(kind, name) {
        return Ok(());
    }
    let value = match kind {
        NameKind::RemoteUrl => redact::url_credentials(name),
        _ => name.into(),
    };
    Err(OpsError::InvalidName { what: kind, value })
}

/// For an id that the host got from git: a shorter one could be of something else by now.
fn require_full_id(id: &str) -> Result<(), OpsError> {
    if is_full_id(id) {
        return Ok(());
    }
    Err(OpsError::InvalidName {
        what: NameKind::ObjectId,
        value: id.into(),
    })
}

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

// MARK: - Titles

/// The first line of a commit's `message`, cut for a menu.
fn subject(message: &str) -> String {
    let line = message.split('\n').find(|line| !line.is_empty());
    let line = line.unwrap_or_default().trim_end_matches('\r');
    if line.graphemes(true).nth(50).is_none() {
        return line.into();
    }
    let start: String = line.graphemes(true).take(49).collect();
    start + "…"
}

/// The first digits of a hash. A name stays as it is.
fn short_revision(revision: &str) -> &str {
    let digits = is_object_id(revision).then(|| revision.get(..7)).flatten();
    digits.unwrap_or(revision)
}
