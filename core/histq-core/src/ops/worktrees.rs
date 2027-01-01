//! Adds, removes and prunes the linked worktrees of a repository. Nothing is recorded: an undo never touches the files
//! of another worktree.

use std::borrow::Cow;
use std::path::{Path, PathBuf};
use std::{fs, iter};

use serde::Deserialize;

use super::guards::{listed_path, require_no_links};
use super::repo_state::local_git_path;
use super::{
    MALFORMED, NameKind, OpsError, Repo, Rules, command, is_control_or_format, require_name, run,
    write_command,
};
use crate::base::paths::{self, PathRules, is_separator, is_windows_name};
use crate::git_env::listings::lines;
use crate::git_env::signature::{EntryKind, is_same_file, real_path};
use crate::process::GitError;
use crate::read::refs::{WORKTREE_ARGUMENTS, parse_worktrees};
use crate::read::submodules::Links;
use crate::repo_paths::{first_link_in, kind};

// MARK: - Add

/// What a new worktree starts from.
#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Source {
    /// A local branch by its short name. Without a new branch the worktree is on this one.
    Branch(String),
    /// An object id, also a short one. Without a new branch HEAD is on none.
    Commit(String),
}

/// Adds a worktree at the absolute `path`, on `new_branch` if there is one. The caller has the turn in the lane, here
/// and in all that follow.
///
/// Git takes back what it began when it fails, but the new branch can stay. After a cancel or a timeout also a part of
/// the folder can, and when a hook of the user fails, the whole worktree is there.
pub fn add(
    repo: &mut Repo,
    path: &str,
    source: &Source,
    new_branch: Option<&str>,
) -> Result<(), OpsError> {
    if let Some(name) = new_branch {
        require_name(NameKind::Branch, name)?;
    }
    match source {
        Source::Branch(name) => require_name(NameKind::Branch, name)?,
        Source::Commit(id) => require_name(NameKind::ObjectId, id)?,
    }
    if !is_worktree_path(path, repo.rules.path) {
        return Err(not_free(path));
    }
    if let Source::Branch(name) = source {
        // Git would also take a tag or a remote-tracking branch, and put HEAD on no branch or on a new one.
        let branch = format!("refs/heads/{name}");
        let args = ["show-ref", "--verify", "--quiet", &branch];
        let found = command(&mut repo.gits, &args, &[0, 1]).run(repo.gits.cancel)?;
        if found.exit_code != 0 {
            return Err(OpsError::InvalidName {
                what: NameKind::Branch,
                value: name.clone(),
            });
        }
    }
    // Last, because somebody else can change it at any time.
    require_free(path, repo.rules)?;
    write_command(&mut repo.gits, &add_arguments(path, source, new_branch))
        .run(repo.gits.cancel)?;
    Ok(())
}

fn add_arguments<'a>(
    path: &'a str,
    source: &'a Source,
    new_branch: Option<&'a str>,
) -> Vec<&'a str> {
    let mut args = vec!["worktree", "add"];
    match (new_branch, source) {
        (Some(name), _) => args.extend(["-b", name]),
        (None, Source::Branch(_)) => {}
        (None, Source::Commit(_)) => args.push("--detach"),
    }
    let (Source::Branch(revision) | Source::Commit(revision)) = source;
    args.extend(["--end-of-options", path, revision]);
    args
}

/// Whether a new worktree may be at `path`, by its text alone: absolute, no root, without a separator at its end, and
/// without empty, `.` and `..` names and control and format characters. On Windows it has a drive, and only names that
/// Windows keeps as they are.
pub fn is_worktree_path(path: &str, rules: PathRules) -> bool {
    let rest = match rules {
        PathRules::Posix | PathRules::MacOs => path.strip_prefix('/'),
        PathRules::Windows => {
            let rest = path.strip_prefix(|c: char| c.is_ascii_alphabetic());
            let rest = rest.and_then(|rest| rest.strip_prefix(':'));
            rest.and_then(|rest| rest.strip_prefix(['\\', '/']))
        }
    };
    let is_name = |name: &str| {
        !matches!(name, "" | "." | "..") && (rules != PathRules::Windows || is_windows_name(name))
    };
    !path.contains(is_control_or_format)
        && rest.is_some_and(|rest| rest.split(|c| is_separator(c, rules)).all(is_name))
}

/// Nothing is at `path`, not even a link, and the folder for it is there.
fn require_free(path: &str, rules: Rules) -> Result<(), OpsError> {
    if rules.links == Links::Refuse {
        let (root, rest) = paths::root(path, PathRules::HOST);
        let rest = rest.trim_start_matches('/');
        let checked = require_no_links(&root, [rest].into_iter(), rules.path);
        checked.map_err(|_| OpsError::PathInsideLink(path.into()))?;
    }
    let has_parent = Path::new(path).parent().is_some_and(Path::is_dir);
    if has_parent && kind(path) == EntryKind::Missing {
        return Ok(());
    }
    Err(not_free(path))
}

fn not_free(path: &str) -> OpsError {
    OpsError::InvalidName {
        what: NameKind::WorktreePath,
        value: path.into(),
    }
}

// MARK: - Remove

/// Removes the linked worktree at `path`, as git lists it, and its folder with all that is ignored there. Without
/// `force` git refuses one with changes or untracked files, and with it still one that is locked.
///
/// When git refuses, nothing has changed. After a cancel or a timeout some of the files can be gone, and git still
/// lists the worktree unless it was done with them. When a file cannot be deleted, git goes on: it forgets the
/// worktree, and what is left of the folder stays.
///
/// The main worktree is where git lists it. With a git folder elsewhere, as in a submodule, that is the git folder, and
/// nothing there says where the checkout is.
pub fn remove(repo: &mut Repo, path: &str, force: bool) -> Result<(), OpsError> {
    let list = run(&mut repo.gits, &WORKTREE_ARGUMENTS)?;
    let list = parse_worktrees(&list, Some(PathRules::HOST))
        .list
        .into_iter();
    let list: Vec<_> = list
        .map(|worktree| (String::from_utf8_lossy(worktree.path), worktree.is_main))
        .collect();
    let listed = list
        .iter()
        .find(|(listed, _)| as_key(listed) == as_key(path));
    let Some((target, is_main)) = listed else {
        return Err(OpsError::NotAWorktree(path.into()));
    };
    let is_target_at = |folder: &str| is_in(target, folder) && is_in(folder, target);
    let main = list.iter().find(|(_, is_main)| *is_main);
    // A file in git's folder says where a linked worktree is, and anybody can write one.
    if *is_main || main.is_some_and(|(main, _)| is_target_at(main)) {
        return Err(OpsError::MainWorktree(path.into()));
    }
    if is_in(repo.folder, target) {
        return Err(OpsError::CurrentWorktree(path.into()));
    }
    let mut others = list.iter().map(|(other, _)| other);
    // Nobody can look at one whose path is not UTF-8, so its text has to do.
    let may_be_there =
        |path: &Cow<str>| matches!(path, Cow::Owned(_)) || kind(path) != EntryKind::Missing;
    let inside =
        others.find(|other| !is_target_at(other) && may_be_there(other) && is_in(other, target));
    if let Some(inside) = inside {
        return Err(OpsError::WorktreeInside(as_shown(inside)));
    }
    // Git empties the folder that such a link leads to. It never enters a link below, except for a junction.
    let link = if repo.rules.links == Links::Refuse {
        let link = first_link_in(target, false, repo.gits.cancel);
        link.map_err(|_| GitError::Cancelled)?
    } else {
        matches!(kind(target), EntryKind::Link { .. }).then(|| target.to_string())
    };
    if let Some(link) = link {
        return Err(OpsError::PathInsideLink(as_shown(&link)));
    }
    require_own_records(repo)?;
    let mut args = vec!["worktree", "remove"];
    args.extend(force.then_some("--force"));
    args.extend(["--end-of-options", target]);
    write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;
    Ok(())
}

/// Whether `folder` is `target` or below it, however the two are written. A folder that is gone goes by its text.
pub(super) fn is_in(folder: &str, target: &str) -> bool {
    let real = |path: &str| real_path(path).unwrap_or_else(|| path.into());
    let (folder, target) = (real(folder), real(target));
    let key = as_key(&target);
    let mut folders = Path::new(&folder).ancestors().map(Path::to_string_lossy);
    folders.any(|folder| as_key(&folder) == key || is_same_file(&folder, &target))
}

/// The same for two paths that differ only as the system reads them. Git writes `/` on Windows too.
fn as_key(path: &str) -> String {
    paths::key(&as_shown(path), PathRules::HOST)
}

/// `path` with the separators of the system.
fn as_shown(path: &str) -> String {
    if cfg!(windows) {
        path.replace('/', r"\")
    } else {
        path.into()
    }
}

/// What git knows of each linked worktree is no link, and neither is the folder that holds it all. Git takes what one
/// leads to for its own: it would delete a worktree of another repository, or empty what that one knows of it.
fn require_own_records(repo: &mut Repo) -> Result<(), OpsError> {
    let args = ["rev-parse", "--path-format=absolute", "--git-common-dir"];
    let output = run(&mut repo.gits, &args)?;
    // A path with a line feed gives more.
    let [folder] = lines(&output)?[..] else {
        return Err(MALFORMED);
    };
    let folder = local_git_path(&listed_path(folder)?, repo.folder)?;
    // Git would resolve this last name too, and then nobody sees that it is a link.
    let records = as_shown(&format!("{folder}/worktrees"));
    let link = if repo.rules.links == Links::Refuse {
        first_link_in(&records, false, repo.gits.cancel).map_err(|_| GitError::Cancelled)?
    } else {
        // Git takes a symlink further below away and does not follow it. There can be honest ones: a submodule has its
        // git folder there, with a copy of the hooks of the user's template.
        let is_link = |path: &PathBuf| path.is_symlink();
        let entries = fs::read_dir(&records).into_iter().flatten().flatten();
        let mut paths =
            iter::once(PathBuf::from(&records)).chain(entries.map(|entry| entry.path()));
        paths
            .find(is_link)
            .map(|path| path.to_string_lossy().into())
    };
    link.map_or(Ok(()), |link| Err(OpsError::PathInsideLink(link)))
}

/// Forgets the worktrees whose folder is gone.
pub fn prune(repo: &mut Repo) -> Result<(), OpsError> {
    require_own_records(repo)?;
    write_command(&mut repo.gits, &["worktree", "prune"]).run(repo.gits.cancel)?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_path_and_a_revision_come_behind_all_options() {
        let [branch, commit] = [
            Source::Branch("develop".into()),
            Source::Commit("abc1234".into()),
        ];
        for (source, new, expected) in [
            (&branch, None, "worktree add --end-of-options -p develop"),
            (
                &commit,
                None,
                "worktree add --detach --end-of-options -p abc1234",
            ),
            (
                &commit,
                Some("x"),
                "worktree add -b x --end-of-options -p abc1234",
            ),
            (
                &branch,
                Some("x"),
                "worktree add -b x --end-of-options -p develop",
            ),
        ] {
            assert_eq!(add_arguments("-p", source, new).join(" "), expected);
        }
    }
}
