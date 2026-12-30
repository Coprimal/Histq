//! The ops on what Histq does to a repository: what it is in the middle of, its undo history, undo and redo. The header
//! has their messages.

use std::path::{Path, PathBuf};

use histq_core::git_env::listings::Gits;
use histq_core::git_env::nullable;
use histq_core::ops::journal::file::Limits;
use histq_core::ops::journal::step::{self, Direction, UndoError};
use histq_core::ops::journal::{Date, Kind, State};
use histq_core::ops::repo_state;
use histq_core::ops::{self, OpsError, Rules};
use histq_core::state::Uuid;
use serde::de::DeserializeOwned;
use serde::{Deserialize, Deserializer, Serialize};
use serde_json::{Map, Value};

use crate::model::bytes_only;
use crate::process::Git;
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
            OpsError::Disk { path, error } => {
                Self::new("disk").with("path", path).with("error", error)
            }
        }
    }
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
            require_absolute(file)?;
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

fn require_absolute(journal: &Path) -> Result<(), Error> {
    if journal.is_absolute() {
        Ok(())
    } else {
        Err(Error::invalid_field("journal"))
    }
}

/// The request of an op: the fields of `REPO`, and beside them those of the op itself.
pub(crate) struct InRepo<T> {
    repo: Repo,
    fields: T,
}

/// By hand, because serde's `flatten` does not go together with `deny_unknown_fields`.
impl<'de, T: DeserializeOwned> Deserialize<'de> for InRepo<T> {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        fn part<T: DeserializeOwned, E: serde::de::Error>(
            fields: Map<String, Value>,
        ) -> Result<T, E> {
            serde_json::from_value(Value::Object(fields)).map_err(E::custom)
        }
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
        require_absolute(&self.journal)?;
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
