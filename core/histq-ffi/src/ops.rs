//! The ops on what Histq does to a repository: what it is in the middle of, its undo history, undo and redo. The header
//! has their messages.

use std::collections::BTreeMap;
use std::path::{Path, PathBuf};
use std::time::Duration;

use histq_core::base::paths::PathRules;
use histq_core::git_env::listings::Gits;
use histq_core::git_env::{AskPassMissing, nullable};
use histq_core::ops::clone;
use histq_core::ops::demo;
use histq_core::ops::discard;
use histq_core::ops::files::{self, IgnoreFile, Ignored};
use histq_core::ops::history::{self, MergeMode, ResetMode, Step as SequencerStep};
use histq_core::ops::index::{self, Signing};
use histq_core::ops::init::{self, Protected};
use histq_core::ops::journal::file::Limits;
use histq_core::ops::journal::step::{self, Direction, UndoError};
use histq_core::ops::journal::{Date, Kind, State};
use histq_core::ops::network::{self, BranchPush, Network, RefKind, RemoteFailure};
use histq_core::ops::pull::{self, PullMode, PullRequest, Pulled};
use histq_core::ops::rebase_todo::{self, Source};
use histq_core::ops::refs::{self, Changes, Target};
use histq_core::ops::remotes;
use histq_core::ops::repo_state::{self, Operation};
use histq_core::ops::submodules::{self, Skipped, Update, is_submodule_path, is_submodule_url};
use histq_core::ops::worktrees::{self, is_worktree_path};
use histq_core::ops::{self, NameKind, OpsError, Rules, is_valid_name, patch, stash};
use histq_core::process::LineSplitter;
use histq_core::state::Uuid;
use histq_core::toolchain::GitVersion;
use serde::de::DeserializeOwned;
use serde::{Deserialize, Deserializer, Serialize};
use serde_json::{Map, Value, json};

use crate::model::bytes_only;
use crate::process::{Git, stream};
use crate::read::Done;
use crate::text::Text;
use crate::{Error, Message, Op, to_json};

// MARK: - Errors

/// The table of the errors, for all ops on a repository. None may hold an argument or a credential.
impl From<OpsError> for Error {
    fn from(error: OpsError) -> Self {
        match error {
            OpsError::Git(error) => error.into(),
            OpsError::Listing(error) => error.into(),
            OpsError::PathInsideLink(path) => Self::new("path_inside_link").with("path", path),
            OpsError::UnreadablePath(path) => Self::new("unreadable_path").with("path", path),
            OpsError::UnsafePath(path) => Self::new("unsafe_path").with("path", path),
            OpsError::AutostashKept(hash) => Self::new("autostash_kept").with("hash", hash),
            OpsError::UndoFailed(error) => error.into(),
            OpsError::InvalidName { what, value } => Self::new("invalid_name")
                .with("what", json!(what))
                .with("value", value),
            OpsError::NoPaths => Self::new("no_paths"),
            OpsError::RebaseWouldConflict {
                paths,
                local_changes,
            } => Self::new("rebase_would_conflict")
                .with("paths", paths)
                .with("local_changes", local_changes),
            OpsError::StashNotFound(hash) => Self::new("stash_not_found").with("hash", hash),
            OpsError::Patch(error) => error.into(),
            OpsError::Todo(error) => {
                let error = json!(error);
                Self::new("invalid_todo")
                    .with("reason", error["reason"].clone())
                    .with("value", error["value"].clone())
            }
            OpsError::HeadMoved(expected) => Self::new("head_moved").with("expected", expected),
            OpsError::NoOperation => Self::new("no_operation"),
            OpsError::Unsupported(value) => Self::new("unsupported").with("value", value),
            OpsError::GitDirOnShare(path) => Self::new("git_dir_on_share").with("path", path),
            OpsError::PullWouldConflict { branch, paths } => Self::new("pull_would_conflict")
                .with("branch", branch)
                .with("paths", paths),
            OpsError::PullNeedsCheckout { branch, reason } => Self::new("pull_needs_checkout")
                .with("branch", branch)
                .with("reason", reason),
            OpsError::PullRequestChanged => Self::new("pull_request_changed"),
            OpsError::NoCommonHistory => Self::new("no_common_history"),
            OpsError::FolderExists(path) => Self::new("folder_exists").with("path", path),
            OpsError::CloneLeft { path, left, error } => {
                let all = Self::new("clone_left").with("path", path);
                all.with("error", nested(*error)).with_all(json!(left))
            }
            OpsError::DemoRefused { reason, path } => Self::new("demo_refused")
                .with("reason", json!(reason))
                .with("path", path),
            OpsError::InitRefused { reason, path } => Self::new("init_refused")
                .with("reason", json!(reason))
                .with("path", path),
            OpsError::NotAWorktree(path) => Self::new("not_a_worktree").with("path", path),
            OpsError::MainWorktree(path) => Self::new("main_worktree").with("path", path),
            OpsError::CurrentWorktree(path) => Self::new("current_worktree").with("path", path),
            OpsError::WorktreeInside(path) => Self::new("worktree_inside").with("path", path),
            OpsError::Disk { path, error } => {
                Self::new("disk").with("path", path).with("error", error)
            }
            OpsError::TokenWithheld { reason, error } => {
                let all = Self::new("token_withheld").with("error", nested(*error));
                all.with_all(json!(reason))
            }
            OpsError::RemotesFailed { failures, tags } => {
                let failures = failures.into_iter().map(|RemoteFailure { remote, error }| {
                    json!({"remote": remote, "error": nested(error)})
                });
                Self::new("remotes_failed")
                    .with("failures", failures.collect::<Vec<_>>())
                    .with("tags", json!(tags))
            }
            OpsError::RemoteGroupLoop(name) => Self::new("remote_group_loop").with("name", name),
            OpsError::SubmodulesFailed { failures, skipped } => Self::new("submodules_failed")
                .with("failures", json!(failures))
                .with("skipped", json!(skipped)),
            OpsError::InvalidSubmodule { what, value } => Self::new("invalid_submodule")
                .with("what", json!(what))
                .with("value", value),
            OpsError::AskPassMissing => AskPassMissing.into(),
        }
    }
}

/// A whole error of the table inside another one.
fn nested(error: OpsError) -> Value {
    json!(Error::from(error))
}

impl From<UndoError> for Error {
    fn from(error: UndoError) -> Self {
        let (reason, path) = match error {
            UndoError::NothingToUndo => ("nothing_to_undo", None),
            UndoError::NothingToRedo => ("nothing_to_redo", None),
            UndoError::RepositoryChanged => ("repository_changed", None),
            UndoError::OperationInProgress => ("operation_in_progress", None),
            UndoError::ObjectsMissing => ("objects_missing", None),
            UndoError::UnsafePath(path) => ("unsafe_path", Some(path)),
            UndoError::UnreadableJournal => ("unreadable_journal", None),
            UndoError::SymlinkNotAllowed(path) => ("symlink_not_allowed", Some(path)),
            UndoError::ConflictGone => ("conflict_gone", None),
        };
        Self::new("undo_failed")
            .with("reason", reason)
            .with("path", path)
    }
}

// MARK: - Requests

/// The `REPO` of the header.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Repo {
    git: Git,
    #[serde(deserialize_with = "nullable")]
    journal: Option<PathBuf>,
    limits: Limits,
    rules: Rules,
}

impl Repo {
    /// Runs `work`. What it does after a cancel counts: its result is that of the op.
    fn run<T>(
        self,
        op: &Op,
        request: &Message,
        work: impl FnOnce(&mut ops::Repo) -> Result<T, OpsError>,
    ) -> Result<T, Error> {
        self.git.refuse_all_but_log_options()?;
        if let Some(file) = &self.journal {
            require_absolute(file, "journal")?;
        }
        let folder = self.git.cwd.clone();
        self.git
            .run_with_uncancelled(op, request, |gits, uncancelled| {
                let mut repo = ops::Repo {
                    gits: Gits {
                        new: &mut *gits.new,
                        cancel: gits.cancel,
                    },
                    uncancelled: Gits {
                        new: &mut *uncancelled.new,
                        cancel: uncancelled.cancel,
                    },
                    folder: &folder,
                    journal: self.journal.as_deref(),
                    limits: self.limits,
                    rules: self.rules,
                };
                Ok(work(&mut repo)?)
            })
    }
}

fn require_absolute(path: &Path, field: &'static str) -> Result<(), Error> {
    if path.is_absolute() {
        Ok(())
    } else {
        Err(Error::invalid_field(field))
    }
}

/// The request of an op: the fields of `REPO`, and beside them those of the op itself.
pub(crate) struct InRepo<T> {
    repo: Repo,
    fields: T,
}

/// The text of the error can quote a value. `from_json` does not pass it on.
fn part<T: DeserializeOwned, E: serde::de::Error>(fields: Map<String, Value>) -> Result<T, E> {
    serde_json::from_value(Value::Object(fields)).map_err(E::custom)
}

/// By hand, because serde's `flatten` does not go together with `deny_unknown_fields`.
impl<'de, T: DeserializeOwned> Deserialize<'de> for InRepo<T> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let all = Map::deserialize(deserializer)?.into_iter();
        let is_of_repo =
            |(name, _): &(String, Value)| ["git", "journal", "limits", "rules"].contains(&&**name);
        let (repo, fields) = all.partition(is_of_repo);
        Ok(Self {
            repo: part(repo)?,
            fields: part(fields)?,
        })
    }
}

// MARK: - The state of a repository

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadState {
    conflicts: bool,
    labels: bool,
}

impl InRepo<ReadState> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let state = self.repo.run(op, request, |repo| {
            let ReadState { conflicts, labels } = self.fields;
            repo_state::read(&mut repo.gits, repo.folder, conflicts, labels)
        })?;
        Ok(Message::new(&state, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CheckAncestor {
    ancestor: String,
    descendant: String,
}

#[derive(Serialize)]
struct Ancestry {
    is_ancestor: bool,
}

impl InRepo<CheckAncestor> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let is_ancestor = self.repo.run(op, request, |repo| {
            let CheckAncestor {
                ancestor,
                descendant,
            } = &self.fields;
            history::is_ancestor(&mut repo.gits, ancestor, descendant)
        })?;
        Ok(Message::new(&Ancestry { is_ancestor }, Vec::new()))
    }
}

// MARK: - Operations

impl<T> InRepo<T> {
    /// Runs an op that has nothing to tell. The caller has the turn in the lane.
    fn change(
        self,
        op: &Op,
        request: &Message,
        work: impl FnOnce(&mut ops::Repo, &T) -> Result<(), OpsError>,
    ) -> Result<Message, Error> {
        (self.repo).run(op, request, |repo| work(repo, &self.fields))?;
        Ok(Message::new(&Done {}, Vec::new()))
    }
}

/// The message in the byte section, when the request says that there is one: it can be empty too.
fn message(request: &Message, has_message: bool) -> Option<&[u8]> {
    has_message.then_some(&request.bytes)
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ChangeIndex {
    #[serde(deserialize_with = "nullable")]
    paths: Option<Vec<String>>,
}

impl InRepo<ChangeIndex> {
    pub fn stage(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            index::stage(repo, fields.paths.as_deref())
        })
    }

    pub fn unstage(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            index::unstage(repo, fields.paths.as_deref())
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Commit {
    signing: Signing,
}

impl InRepo<Commit> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            index::commit(repo, &request.bytes, fields.signing)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Amend {
    has_message: bool,
    signing: Signing,
}

impl InRepo<Amend> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            index::amend(repo, message(request, fields.has_message), fields.signing)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct EditMessage {
    commit: String,
    signing: Signing,
}

impl InRepo<EditMessage> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            index::edit_message(repo, &fields.commit, &request.bytes, fields.signing)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Checkout {
    target: Target,
    autostash: Changes,
}

impl InRepo<Checkout> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            refs::checkout(repo, &fields.target, fields.autostash)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CheckoutFiles {
    paths: Vec<String>,
    revision: String,
}

impl InRepo<CheckoutFiles> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            refs::checkout_files(repo, &fields.paths, &fields.revision)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CreateBranch {
    name: String,
    from: String,
    checkout: bool,
}

impl InRepo<CreateBranch> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            refs::create_branch(repo, &fields.name, &fields.from, fields.checkout)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RenameBranch {
    name: String,
    new_name: String,
}

impl InRepo<RenameBranch> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            refs::rename_branch(repo, &fields.name, &fields.new_name)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct DeleteBranch {
    name: String,
    force: bool,
}

impl InRepo<DeleteBranch> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            refs::delete_branch(repo, &fields.name, fields.force)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CreateTag {
    name: String,
    at: String,
    has_message: bool,
}

impl InRepo<CreateTag> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            let message = message(request, fields.has_message);
            refs::create_tag(repo, &fields.name, &fields.at, message)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct DeleteTag {
    name: String,
}

impl InRepo<DeleteTag> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            refs::delete_tag(repo, &fields.name)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CheckName {
    kind: NameKind,
    name: String,
}

#[derive(Serialize)]
struct Checked {
    valid: bool,
}

impl InRepo<CheckName> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let CheckName { kind, name } = self.fields;
        let valid = (self.repo).run(op, request, |_| Ok(is_valid_name(kind, &name)))?;
        Ok(Message::new(&Checked { valid }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Merge {
    revision: String,
    #[serde(deserialize_with = "nullable")]
    mode: Option<MergeMode>,
    #[serde(deserialize_with = "nullable")]
    expected_head: Option<String>,
}

impl InRepo<Merge> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            let expected_head = fields.expected_head.as_deref();
            history::merge(repo, &fields.revision, fields.mode, expected_head)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FastForward {
    branch: String,
    source: String,
}

impl InRepo<FastForward> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            history::fast_forward(repo, &fields.branch, &fields.source)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Rebase {
    onto: String,
    autostash: bool,
}

impl InRepo<Rebase> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            history::rebase(repo, &fields.onto, fields.autostash)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CherryPick {
    commits: Vec<String>,
    #[serde(deserialize_with = "nullable")]
    mainline: Option<i64>,
}

impl InRepo<CherryPick> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            history::cherry_pick(repo, &fields.commits, fields.mainline)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Revert {
    commit: String,
    #[serde(deserialize_with = "nullable")]
    mainline: Option<i64>,
}

impl InRepo<Revert> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            history::revert(repo, &fields.commit, fields.mainline)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Reset {
    revision: String,
    mode: ResetMode,
    #[serde(deserialize_with = "nullable")]
    expected_head: Option<String>,
}

impl InRepo<Reset> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            let expected_head = fields.expected_head.as_deref();
            history::reset(repo, &fields.revision, fields.mode, expected_head)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Discard {
    paths: Vec<String>,
}

impl InRepo<OnRemote<Discard>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.fetch(op, request, |repo, network, fields| {
            discard::discard(repo, network, &fields.paths)
        })
    }
}

impl InRepo<Discard> {
    pub fn remove_untracked(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            discard::remove_untracked(repo, &fields.paths)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct DiscardAll {
    untracked: bool,
    unstaged_only: bool,
}

impl InRepo<DiscardAll> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            discard::discard_all(repo, fields.untracked, fields.unstaged_only)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Sequencer {
    #[serde(deserialize_with = "nullable")]
    operation: Option<Operation>,
    step: SequencerStep,
}

impl InRepo<Sequencer> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            history::sequencer(repo, fields.operation, fields.step)
        })
    }
}

// MARK: - Stashes

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct PushStash {
    #[serde(deserialize_with = "nullable")]
    message: Option<String>,
    #[serde(deserialize_with = "nullable")]
    paths: Option<Vec<String>>,
}

impl InRepo<PushStash> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            stash::push(repo, fields.message.as_deref(), fields.paths.as_deref())
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ApplyStash {
    hash: String,
    pop: bool,
}

impl InRepo<ApplyStash> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let ApplyStash { hash, pop } = self.fields;
        let applied = (self.repo).run(op, request, |repo| stash::apply(repo, &hash, pop))?;
        Ok(Message::new(&applied, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct DropStash {
    hash: String,
}

impl InRepo<DropStash> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            stash::drop_stash(repo, &fields.hash)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RestoreStashed {
    hash: String,
    path: String,
    untracked: bool,
}

impl InRepo<RestoreStashed> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            stash::restore_file(repo, &fields.hash, &fields.path, fields.untracked)
        })
    }
}

// MARK: - Patches

/// How an op ended that can end well in more than one way.
#[derive(Serialize)]
struct Ended<T> {
    outcome: T,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ApplyPatch {}

impl InRepo<ApplyPatch> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let outcome = (self.repo).run(op, request, |repo| patch::apply(repo, &request.bytes))?;
        Ok(Message::new(&Ended { outcome }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ApplyMail {
    count: usize,
}

impl InRepo<ApplyMail> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            patch::apply_mails(repo, &request.bytes, fields.count)
        })
    }
}

// MARK: - Interactive rebases

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadTodo {
    commits: Source,
}

impl InRepo<ReadTodo> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let todo = self.repo.run(op, request, |repo| {
            rebase_todo::todo(&mut repo.gits, &self.fields.commits)
        })?;
        Ok(Message::new(&todo, Vec::new()))
    }
}

pub(crate) use rebase_todo::Request as RebaseRows;

impl InRepo<RebaseRows> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        require_absolute(&self.fields.folder, "folder")?;
        let outcome =
            (self.repo).run(op, request, |repo| rebase_todo::rebase(repo, &self.fields))?;
        Ok(Message::new(&Ended { outcome }, Vec::new()))
    }
}

// MARK: - Remotes

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct SetRemote {
    name: String,
    url: String,
}

impl InRepo<SetRemote> {
    pub fn add(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            remotes::add(repo, &fields.name, &fields.url)
        })
    }

    pub fn set_url(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            remotes::set_url(repo, &fields.name, &fields.url)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RemoveRemote {
    name: String,
}

impl InRepo<RemoveRemote> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            remotes::remove(repo, &fields.name)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RenameRemote {
    name: String,
    new_name: String,
}

impl InRepo<RenameRemote> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            remotes::rename(repo, &fields.name, &fields.new_name)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct SetUpstream {
    branch: String,
    upstream: String,
}

impl InRepo<SetUpstream> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            remotes::set_upstream(repo, &fields.branch, &fields.upstream)
        })
    }
}

// MARK: - Files and worktrees

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Resolve {
    path: String,
    delete: bool,
}

impl InRepo<Resolve> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        // Empty bytes are an empty file, so they cannot say that there is none.
        if self.fields.delete && !request.bytes.is_empty() {
            return Err(Error::invalid_field("delete"));
        }
        self.change(op, request, |repo, fields| {
            let content = (!fields.delete).then_some(&*request.bytes);
            files::resolve(repo, &fields.path, content)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct WriteConflict<'a> {
    #[serde(borrow)]
    cwd: Text<'a>,
    #[serde(borrow)]
    path: Text<'a>,
    rules: Rules,
}

impl WriteConflict<'_> {
    pub fn run(&self, content: &[u8]) -> Result<Message, Error> {
        files::write_conflict(&self.cwd, &self.path, self.rules, content)?;
        Ok(Message::new(&Done {}, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RunMergeTool {
    path: String,
    #[serde(deserialize_with = "nullable")]
    tool: Option<String>,
}

impl InRepo<RunMergeTool> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            files::merge_tool(repo, &fields.path, fields.tool.as_deref())
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Ignore {
    pattern: String,
    file: IgnoreFile,
}

impl InRepo<Ignore> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            files::ignore(repo, &fields.pattern, fields.file)
        })
    }
}

#[derive(Serialize)]
struct Pattern {
    pattern: String,
}

pub(crate) fn ignore_pattern(ignored: &Ignored) -> Message {
    let pattern = files::ignore_pattern(ignored);
    Message::new(&Pattern { pattern }, Vec::new())
}

/// An op with nothing but its repository.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Whole {}

impl InRepo<Whole> {
    pub fn optimize(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, _| files::optimize(repo))
    }

    pub fn prune_worktrees(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, _| worktrees::prune(repo))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct AddWorktree {
    path: String,
    source: worktrees::Source,
    #[serde(deserialize_with = "nullable")]
    new_branch: Option<String>,
}

impl InRepo<AddWorktree> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            let new_branch = fields.new_branch.as_deref();
            worktrees::add(repo, &fields.path, &fields.source, new_branch)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RemoveWorktree {
    path: String,
    force: bool,
}

impl InRepo<RemoveWorktree> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            worktrees::remove(repo, &fields.path, fields.force)
        })
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum PathKind {
    Worktree,
    Submodule,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CheckPath<'a> {
    kind: PathKind,
    #[serde(borrow)]
    path: Text<'a>,
    rules: PathRules,
}

impl CheckPath<'_> {
    pub fn run(&self) -> Message {
        let valid = match self.kind {
            PathKind::Worktree => is_worktree_path(&self.path, self.rules),
            PathKind::Submodule => is_submodule_path(&self.path, self.rules),
        };
        Message::new(&Checked { valid }, Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum UrlKind {
    Remote,
    Submodule,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CheckUrl<'a> {
    kind: UrlKind,
    #[serde(borrow)]
    url: Text<'a>,
    rules: PathRules,
}

impl CheckUrl<'_> {
    pub fn run(&self) -> Message {
        let valid = match self.kind {
            UrlKind::Remote => is_valid_name(NameKind::RemoteUrl, &self.url),
            UrlKind::Submodule => is_submodule_url(&self.url, self.rules),
        };
        Message::new(&Checked { valid }, Vec::new())
    }
}

// MARK: - Submodules

#[derive(Serialize)]
struct Updated {
    skipped: Vec<Skipped>,
}

impl InRepo<OnRemote<Update>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let skipped = self.reach(op, request, submodules::update)?;
        Ok(Message::new(&Updated { skipped }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct AutoUpdate {
    before: BTreeMap<String, String>,
}

impl InRepo<OnRemote<AutoUpdate>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let report = self.reach(op, request, |repo, network, fields| {
            submodules::auto_update(repo, network, &fields.before)
        })?;
        Ok(Message::new(&report, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct AddSubmodule {
    url: String,
    path: String,
    #[serde(deserialize_with = "nullable")]
    branch: Option<String>,
    recursive: bool,
}

impl InRepo<OnRemote<AddSubmodule>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.fetch(op, request, |repo, network, fields| {
            let AddSubmodule {
                url,
                path,
                branch,
                recursive,
            } = fields;
            submodules::add(repo, network, url, path, branch.as_deref(), *recursive)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct SyncSubmodules {
    paths: Vec<String>,
}

impl InRepo<SyncSubmodules> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            submodules::sync(repo, &fields.paths)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RemoveSubmodule {
    path: String,
    force: bool,
}

impl InRepo<RemoveSubmodule> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            submodules::remove(repo, &fields.path, fields.force)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct SetSubmoduleUrl {
    path: String,
    url: String,
}

impl InRepo<SetSubmoduleUrl> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            submodules::set_url(repo, &fields.path, &fields.url)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct SetSubmoduleBranch {
    path: String,
    #[serde(deserialize_with = "nullable")]
    branch: Option<String>,
}

impl InRepo<SetSubmoduleBranch> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.change(op, request, |repo, fields| {
            submodules::set_branch(repo, &fields.path, fields.branch.as_deref())
        })
    }
}

// MARK: - Remotes that are asked

/// The fields of an op that goes to a remote: `NETWORK`, and beside it those of the op itself.
pub(crate) struct OnRemote<T> {
    network: Network,
    fields: T,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct OnlyNetwork {
    network: Network,
}

/// As that of `InRepo`.
impl<'de, T: DeserializeOwned> Deserialize<'de> for OnRemote<T> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let all = Map::deserialize(deserializer)?.into_iter();
        let (network, fields) = all.partition(|(name, _): &(String, Value)| name == "network");
        let OnlyNetwork { network } = part(network)?;
        let fields = part(fields)?;
        Ok(Self { network, fields })
    }
}

impl<T> InRepo<OnRemote<T>> {
    fn reach<R>(
        self,
        op: &Op,
        request: &Message,
        work: impl FnOnce(&mut ops::Repo, &Network, &T) -> Result<R, OpsError>,
    ) -> Result<R, Error> {
        let OnRemote { network, fields } = &self.fields;
        // Both would count from the folder of this process.
        require_absolute(network.platform.root_folder.as_ref(), "root_folder")?;
        if let Some(folder) = &network.hooks_folder {
            require_absolute(folder.as_ref(), "hooks_folder")?;
        }
        self.repo
            .run(op, request, |repo| work(repo, network, fields))
    }

    fn fetch(
        self,
        op: &Op,
        request: &Message,
        work: impl FnOnce(&mut ops::Repo, &Network, &T) -> Result<(), OpsError>,
    ) -> Result<Message, Error> {
        self.reach(op, request, work)?;
        Ok(Message::new(&Done {}, Vec::new()))
    }

    fn push(
        self,
        op: &Op,
        request: &Message,
        work: impl FnOnce(&mut ops::Repo, &Network, &T) -> Result<(), OpsError>,
    ) -> Result<Message, Error> {
        let network = &self.fields.network;
        // Not only once the gate gives a token.
        if network.hooks_folder.is_none() && !network.credentials.is_empty() {
            return Err(Error::invalid_field("hooks_folder"));
        }
        self.fetch(op, request, work)
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FetchAll {
    prune: bool,
}

/// `T` is `None` when they would say nothing.
#[derive(Serialize)]
struct ListedTags<T> {
    tags: T,
}

impl InRepo<OnRemote<FetchAll>> {
    pub fn fetch_all(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.fetch(op, request, |repo, network, fields| {
            network::fetch_all(repo, network, fields.prune)
        })
    }

    pub fn background_fetch(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let tags = self.reach(op, request, |repo, network, fields| {
            network::background_fetch(repo, network, fields.prune)
        })?;
        Ok(Message::new(&ListedTags { tags }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FetchRemote {
    remote: String,
    prune: bool,
}

impl InRepo<OnRemote<FetchRemote>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.fetch(op, request, |repo, network, fields| {
            network::fetch(repo, network, &fields.remote, fields.prune)
        })
    }
}

#[derive(Serialize)]
struct FetchedRemotes {
    remotes: Vec<String>,
}

impl InRepo<Whole> {
    pub fn fetch_remotes(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let remotes = self.repo.run(op, request, network::fetch_remotes)?;
        Ok(Message::new(&FetchedRemotes { remotes }, Vec::new()))
    }
}

impl InRepo<OnRemote<Whole>> {
    pub fn background_tags(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let tags = self.reach(op, request, |repo, network, _| {
            network::background_tags(repo, network)
        })?;
        Ok(Message::new(&ListedTags { tags }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct WholeRemote {
    remote: String,
}

impl InRepo<OnRemote<WholeRemote>> {
    pub fn read_tags(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let tags = self.reach(op, request, |repo, network, fields| {
            network::remote_tags(repo, network, &fields.remote)
        })?;
        Ok(Message::new(&ListedTags { tags }, Vec::new()))
    }

    pub fn push_mirror(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.push(op, request, |repo, network, fields| {
            network::push_mirror(repo, network, &fields.remote)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct TagOfRemote {
    remote: String,
    tag: String,
}

impl InRepo<OnRemote<TagOfRemote>> {
    pub fn fetch_tag(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.fetch(op, request, |repo, network, fields| {
            network::fetch_tag(repo, network, &fields.remote, &fields.tag)
        })
    }

    pub fn push_tag(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.push(op, request, |repo, network, fields| {
            network::push_tag(repo, network, &fields.remote, &fields.tag)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct PushBranch {
    remote: String,
    branch: String,
    #[serde(deserialize_with = "nullable")]
    remote_branch: Option<String>,
    set_upstream: bool,
    #[serde(deserialize_with = "nullable")]
    lease: Option<String>,
}

impl InRepo<OnRemote<PushBranch>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.push(op, request, |repo, network, fields| {
            let push = BranchPush {
                remote: &fields.remote,
                branch: &fields.branch,
                remote_branch: fields.remote_branch.as_deref(),
                set_upstream: fields.set_upstream,
                lease: fields.lease.as_deref(),
            };
            network::push_branch(repo, network, &push)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct DeleteOnRemote {
    remote: String,
    kind: RefKind,
    name: String,
}

impl InRepo<OnRemote<DeleteOnRemote>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.push(op, request, |repo, network, fields| {
            network::delete(repo, network, &fields.remote, fields.kind, &fields.name)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RenameOnRemote {
    remote: String,
    name: String,
    new_name: String,
}

impl InRepo<OnRemote<RenameOnRemote>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.push(op, request, |repo, network, fields| {
            let (name, new_name) = (&fields.name, &fields.new_name);
            network::rename_branch(repo, network, &fields.remote, name, new_name)
        })
    }
}

// MARK: - Pull

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Pull {
    mode: PullMode,
    autostash: bool,
    plain_pull: bool,
}

#[derive(Serialize)]
struct PullEnded {
    outcome: &'static str,
}

impl InRepo<OnRemote<Pull>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let pulled = self.reach(op, request, |repo, network, fields| {
            let (autostash, is_plain) = (fields.autostash, fields.plain_pull);
            pull::run_pull(repo, network, fields.mode, autostash, is_plain)
        })?;
        let outcome = match pulled {
            Pulled::Done => "done",
            Pulled::AutostashPending => "autostash_pending",
        };
        Ok(Message::new(&PullEnded { outcome }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct PullBranch {
    branch: String,
    remote: String,
    remote_branch: String,
    mode: PullMode,
    /// As that of `guard.new`.
    git_version: Option<[i32; 3]>,
}

impl InRepo<OnRemote<PullBranch>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.fetch(op, request, |repo, network, fields| {
            let version = fields.git_version.map(|[major, minor, patch]| GitVersion {
                major,
                minor,
                patch,
            });
            pull::pull_branch(
                repo,
                network,
                &fields.branch,
                &fields.remote,
                &fields.remote_branch,
                fields.mode,
                version,
            )
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FetchRefspec {
    remote: String,
    refspec: String,
}

impl InRepo<OnRemote<FetchRefspec>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.fetch(op, request, |repo, network, fields| {
            pull::fetch_refspec(repo, network, &fields.remote, &fields.refspec)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct PruneBranch {
    remote: String,
    branch: String,
}

#[derive(Serialize)]
struct Pruned {
    pruned: bool,
}

impl InRepo<OnRemote<PruneBranch>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let pruned = self.reach(op, request, |repo, network, fields| {
            pull::prune_branch(repo, network, &fields.remote, &fields.branch)
        })?;
        Ok(Message::new(&Pruned { pruned }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FetchPullRequest {
    remote: String,
    source_branch: String,
    target_branch: String,
    source_commit: String,
    target_commit: String,
}

impl InRepo<OnRemote<FetchPullRequest>> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let diff = self.reach(op, request, |repo, network, fields| {
            let request = PullRequest {
                source_branch: &fields.source_branch,
                target_branch: &fields.target_branch,
                source_commit: &fields.source_commit,
                target_commit: &fields.target_commit,
            };
            pull::pull_request_diff(repo, network, &fields.remote, &request)
        })?;
        Ok(bytes_only(diff))
    }
}

// MARK: - Clone

/// There is no repository yet, so this has no `REPO`.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Clone {
    git: Git,
    url: String,
    folder: PathBuf,
    refuse_existing: bool,
    #[serde(default = "one_hour")]
    timeout_ms: Option<u64>,
}

fn one_hour() -> Option<u64> {
    Some(60 * 60 * 1000)
}

impl Clone {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.git.refuse_all_but_log_options()?;
        require_absolute(&self.folder, "folder")?;
        let folder = self.folder.to_string_lossy();
        self.git.run_with(op, request, |new_git| {
            let mut git = new_git();
            git.timeout = self.timeout_ms.map(Duration::from_millis);
            let refuse = self.refuse_existing;
            clone::clone(git, &self.url, &folder, refuse, op.cancel(), |git| {
                stream(op, git, LineSplitter::new(b'\n', u32::MAX as usize))
            })?;
            Ok(())
        })?;
        Ok(Message::new(&Done {}, Vec::new()))
    }
}

// MARK: - New repositories

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Init {
    git: Git,
    folder: String,
    #[serde(deserialize_with = "nullable")]
    protected: Option<Protected>,
}

impl Init {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.git.refuse_all_but_log_options()?;
        // With `protected` this has its own reason.
        if self.protected.is_none() {
            require_absolute(self.folder.as_ref(), "folder")?;
        }
        self.git.run_with(op, request, |new_git| {
            let protected = self.protected.as_ref();
            Ok(init::init(new_git(), &self.folder, protected, op.cancel())?)
        })?;
        Ok(Message::new(&Done {}, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CreateDemo {
    git: Git,
    parent: String,
    dates: [String; demo::DATES],
}

impl CreateDemo {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.git.refuse_all_but_log_options()?;
        require_absolute(self.parent.as_ref(), "parent")?;
        if !self.dates.iter().all(|date| demo::is_date(date)) {
            return Err(Error::invalid_field("dates"));
        }
        let demo = self.git.run_with_uncancelled(op, request, |gits, _| {
            Ok(demo::create(gits, &self.parent, &self.dates)?)
        })?;
        Ok(Message::new(&demo, Vec::new()))
    }
}

/// The homes of a request that removes demos. Without one nobody could say what must stay.
fn homes<'a>(homes: &'a [Text]) -> Result<Vec<&'a str>, Error> {
    if homes.is_empty() {
        return Err(Error::invalid_field("homes"));
    }
    homes
        .iter()
        .map(|home| require_absolute(home.as_ref().as_ref(), "homes").map(|()| home.as_ref()))
        .collect()
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RemoveDemo<'a> {
    #[serde(borrow)]
    folder: Text<'a>,
    #[serde(borrow)]
    parent: Text<'a>,
    #[serde(borrow)]
    homes: Vec<Text<'a>>,
}

impl RemoveDemo<'_> {
    pub fn run(&self) -> Result<Message, Error> {
        require_absolute(self.folder.as_ref().as_ref(), "folder")?;
        require_absolute(self.parent.as_ref().as_ref(), "parent")?;
        demo::remove(&self.folder, &self.parent, &homes(&self.homes)?)?;
        Ok(Message::new(&Done {}, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct SweepDemos<'a> {
    #[serde(borrow)]
    parent: Text<'a>,
    #[serde(borrow)]
    homes: Vec<Text<'a>>,
}

#[derive(Serialize)]
struct Swept {
    left: Vec<Value>,
}

impl SweepDemos<'_> {
    pub fn run(&self) -> Result<Message, Error> {
        require_absolute(self.parent.as_ref().as_ref(), "parent")?;
        let left = demo::sweep(&self.parent, &homes(&self.homes)?)?.into_iter();
        let left = left.map(|(path, error)| json!({"path": path, "error": nested(error)}));
        let left = left.collect();
        Ok(Message::new(&Swept { left }, Vec::new()))
    }
}

// MARK: - Undo

/// As the file of the journal has it.
fn history(state: &State) -> Message {
    bytes_only(to_json(state))
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadJournal {
    journal: PathBuf,
    limits: Limits,
}

impl ReadJournal {
    pub fn run(&self) -> Result<Message, Error> {
        require_absolute(&self.journal, "journal")?;
        Ok(history(&step::read(Some(&self.journal), self.limits)?))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct LoadHistory {
    skip_stale: bool,
}

impl InRepo<LoadHistory> {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let state = self.repo.run(op, request, |repo| {
            if self.fields.skip_stale {
                step::load(repo)
            } else {
                step::read(repo.journal, repo.limits)
            }
        })?;
        Ok(history(&state))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Step {
    direction: Direction,
}

/// What an entry was, for the message that it is undone.
#[derive(Serialize)]
struct Stepped {
    id: Uuid,
    kind: Kind,
    title: String,
    date: Date,
}

impl InRepo<Step> {
    /// The caller has the turn in the lane.
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let direction = self.fields.direction;
        let entry = (self.repo).run(op, request, |repo| step::step(repo, direction))?;
        let stepped = Stepped {
            id: entry.id,
            kind: entry.kind,
            title: entry.title,
            date: entry.date,
        };
        Ok(Message::new(&stepped, Vec::new()))
    }
}
