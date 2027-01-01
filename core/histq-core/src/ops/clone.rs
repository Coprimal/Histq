//! A clone into a new folder.

use std::fs;
use std::io::{self, ErrorKind};
use std::path::Path;
use std::time::SystemTime;

use serde::Serialize;

use super::autostash::never_ran;
use super::{NameKind, OpsError, require_name};
use crate::git_env::signature::{EntryKind, identity};
use crate::process::{CancelToken, GitCommand, GitError, GitOutput};
use crate::repo_paths::{first_link_in, kind, remove_tree};

/// Why what a clone has made is still there.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(tag = "reason", rename_all = "snake_case")]
pub enum Left {
    /// Git did not remove it, and nobody asked for that.
    ByGit,
    /// It is a file or a link by now.
    NotAFolder,
    HoldsLink {
        link: String,
    },
    /// It is not the folder that was made for the clone, or nobody knows.
    Replaced,
    /// It has files, but no repository.
    NotAClone,
    Disk {
        text: String,
    },
}

/// Clones `url` into `folder`, which is absolute. `git` has the environment of a clone; `run` gives its output to
/// whoever shows it.
///
/// With `refuse_existing` nothing may be at `folder`: it is made here, for git to take, and removed when the clone fails.
/// Without it git decides, and takes a folder that is empty. Fails with `CloneLeft` when it left something where nothing was
/// before.
pub fn clone(
    mut git: GitCommand,
    url: &str,
    folder: &str,
    refuse_existing: bool,
    cancel: &CancelToken,
    run: impl FnOnce(GitCommand) -> Result<GitOutput, GitError>,
) -> Result<(), OpsError> {
    require_name(NameKind::RemoteUrl, url)?;
    // With a separator at its end the system would follow a link.
    let trimmed = folder.trim_end_matches(std::path::is_separator);
    let folder = if trimmed.is_empty() { folder } else { trimmed };
    let exists = || OpsError::FolderExists(folder.into());
    let was_free = kind(folder) == EntryKind::Missing;
    if refuse_existing && !was_free {
        return Err(exists());
    }
    let args = ["clone", "--progress", "--", url, folder];
    git.args.extend(args.map(Into::into));
    if cancel.is_cancelled() {
        return Err(GitError::Cancelled.into());
    }
    let made = match refuse_existing.then(|| fs::create_dir(folder)) {
        Some(Ok(())) => Some(Made::read(folder)),
        Some(Err(error)) if error.kind() == ErrorKind::AlreadyExists => return Err(exists()),
        // Git says what is wrong with the place.
        Some(Err(_)) | None => None,
    };
    let Err(error) = run(git) else {
        return Ok(());
    };
    let is_untouched = !was_free || (made.is_none() && never_ran(&error));
    if is_untouched || kind(folder) == EntryKind::Missing {
        return Err(error.into());
    }
    let left = made.map_or(Err(Left::ByGit), |made| remove_unfinished(folder, made));
    Err(match left {
        Ok(()) => error.into(),
        Err(left) => OpsError::CloneLeft {
            path: folder.into(),
            left,
            error: Box::new(error.into()),
        },
    })
}

/// What tells a folder from another one that is at the same place later. Not every system has both, and some give the
/// identity of a folder that is gone to a new one.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) struct Made {
    identity: Option<(u64, u64)>,
    created: Option<SystemTime>,
}

impl Made {
    pub fn read(folder: &str) -> Self {
        let entry = fs::symlink_metadata(folder);
        Self {
            identity: identity(folder),
            created: entry.and_then(|entry| entry.created()).ok(),
        }
    }

    /// Whether this is still the folder at the same place. In doubt it is not.
    pub fn is_still(self, folder: &str) -> bool {
        (self.identity.is_some() || self.created.is_some()) && Self::read(folder) == self
    }
}

/// Removes what a clone left at `folder`, when that is still the one that was `made` for it.
fn remove_unfinished(folder: &str, made: Made) -> Result<(), Left> {
    let disk = |error: io::Error| Left::Disk {
        text: error.to_string(),
    };
    // Not that of the clone: it is what ended that.
    let never = CancelToken::new();
    match first_link_in(folder, false, &never) {
        Ok(Some(link)) if link == folder => return Err(Left::NotAFolder),
        Ok(Some(link)) => return Err(Left::HoldsLink { link }),
        _ => {}
    }
    if !made.is_still(folder) {
        return Err(Left::Replaced);
    }
    let path = Path::new(folder);
    let is_empty = fs::read_dir(path).map_err(disk)?.next().is_none();
    // Git makes this one first.
    let git_folder = path.join(".git");
    if !is_empty && !fs::symlink_metadata(git_folder).is_ok_and(|entry| entry.is_dir()) {
        return Err(Left::NotAClone);
    }
    remove_tree(path, None).map_err(disk)
}
