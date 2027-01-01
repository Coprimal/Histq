//! Throws changes away. The user has them nowhere else, so they are recorded first. Where git cannot save them, as in a
//! merge that has stopped, they go all the same: the apps have asked. But what goes with them, and the apps did not name,
//! is refused before anything changes, unless undo can bring it back.

use std::collections::BTreeSet;

use super::frame::journaled;
use super::guards::{require_paths, top_level};
use super::journal::lost::{
    Thrown, changed, changes_ignored, gone, is_ignore_file, require_no_file_for_submodule,
    require_no_tracked_link, require_way_back, tracked, unstaged,
};
use super::journal::record::{Plan, Scope};
use super::journal::{Kind, Mode};
use super::network::Network;
use super::submodules::restore;
use super::{OpsError, Repo, batches, write_command, write_to_paths};
use crate::base::paths::{PathRules, is_safe_path};
use crate::git_env::guard::joined;
use crate::git_env::listings::Gits;
use crate::git_env::signature::EntryKind;
use crate::read::submodules::Links;
use crate::repo_paths::{checked_folders, kind};

const RESTORE: [&str; 3] = ["--literal-pathspecs", "restore", "--worktree"];
const CLEAN: [&str; 5] = ["--literal-pathspecs", "clean", "-f", "-d", "-q"];

/// Puts the files at `paths` back to what is staged, and then the submodules there to the commit that is staged. When
/// only those fail, the files are discarded and recorded. The caller has the turn in the lane, here and in all that
/// follow.
pub fn discard(repo: &mut Repo, network: &Network, paths: &[String]) -> Result<(), OpsError> {
    require_own_paths(repo, paths)?;
    let rules = repo.rules;
    let gits = &mut repo.gits;
    let (top, prefix) = top_level(gits, repo.folder)?;
    let tracked = tracked(gits, paths)?;
    let submodules = tracked.iter().filter(|entry| entry.is_submodule);
    let submodules: BTreeSet<_> = submodules.map(|entry| &*entry.path).collect();
    let from_top = |path: &String| format!("{prefix}{}", path.trim_end_matches('/'));
    let (submodules, files): (Vec<_>, Vec<_>) =
        (paths.iter().cloned()).partition(|path| submodules.contains(&*from_top(path)));
    for path in &submodules {
        require_no_file_for_submodule(&top, &from_top(path), rules.path)?;
    }
    if !files.is_empty() {
        let thrown = unstaged(gits, &files)?;
        let scope = Scope {
            gone: gone(&thrown),
            in_the_way: require_way_back(gits, &top, &thrown, &tracked, rules)?,
            paths: files.clone(),
            ..Scope::default()
        };
        run(repo, "Discard changes", scope, |repo| {
            write_to_paths(&mut repo.gits, &RESTORE, &[], &files).run(repo.gits.cancel)?;
            Ok(())
        })?;
    }
    // One that is not checked out has nothing to go back to. All else that is wrong there `restore` names, also a link.
    let is_there = |path: &String| {
        let here = checked_folders(&top, path, false, rules.path).map(|folder| kind(&folder));
        let is_plain = matches!(here, Some(EntryKind::Folder | EntryKind::Missing));
        (rules.links == Links::Refuse && !is_plain)
            || kind(&joined(&joined(&top, path), ".git")) != EntryKind::Missing
    };
    let submodules: BTreeSet<_> = submodules.iter().map(from_top).filter(is_there).collect();
    restore(repo, network, &top, &Vec::from_iter(submodules))
}

/// Throws all changes away, staged or not, or only those that are not staged. With `untracked` the untracked files go
/// too. A reset takes the whole worktree, all else only the folder of the gits.
pub fn discard_all(repo: &mut Repo, untracked: bool, unstaged_only: bool) -> Result<(), OpsError> {
    let here = [".".to_owned()];
    let rules = repo.rules;
    let gits = &mut repo.gits;
    let (top, _) = top_level(gits, repo.folder)?;
    let check = |gits: &mut Gits, thrown: Vec<Thrown>| -> Result<_, OpsError> {
        let tracked = tracked(gits, &here)?;
        let in_the_way = require_way_back(gits, &top, &thrown, &tracked, rules)?;
        if untracked {
            require_no_tracked_link(&top, &tracked, rules)?;
        }
        let changes_ignored = untracked && changes_ignored(&top, &thrown)?;
        Ok((in_the_way, gone(&thrown), changes_ignored))
    };
    let checked = if unstaged_only {
        let thrown = unstaged(gits, &here)?;
        check(gits, thrown)
    } else {
        gits.inside(&top, |gits| {
            let thrown = changed(gits)?;
            check(gits, thrown)
        })
    };
    let (in_the_way, gone, changes_ignored) = checked?;
    let scope = Scope {
        paths: here.to_vec(),
        untracked: untracked.then(|| here.to_vec()),
        is_whole_worktree: !unstaged_only,
        in_the_way,
        gone,
        ..Scope::default()
    };
    let restore = [&RESTORE[..], &["--", "."]].concat();
    let (title, first) = if unstaged_only {
        ("Discard all unstaged changes", &*restore)
    } else {
        ("Discard all changes", &["reset", "-q", "--hard"][..])
    };
    run(repo, title, scope, |repo| {
        // The files that only an edited `.gitignore` ignores stay.
        let steps: &[&[&str]] = match (untracked, changes_ignored) {
            (false, _) => &[first],
            (true, false) => &[first, &CLEAN],
            (true, true) => &[&CLEAN, first],
        };
        for args in steps {
            write_command(&mut repo.gits, args).run(repo.gits.cancel)?;
        }
        Ok(())
    })
}

/// Deletes the untracked files at `paths` and in the folders there.
pub fn remove_untracked(repo: &mut Repo, paths: &[String]) -> Result<(), OpsError> {
    require_own_paths(repo, paths)?;
    if repo.rules.links == Links::Refuse {
        let is_file = |path: &&String| kind(&joined(repo.folder, path)) == EntryKind::File;
        let folders: Vec<_> = paths
            .iter()
            .filter(|path| !is_file(path))
            .cloned()
            .collect();
        if !folders.is_empty() {
            let (top, _) = top_level(&mut repo.gits, repo.folder)?;
            let tracked = tracked(&mut repo.gits, &folders)?;
            require_no_tracked_link(&top, &tracked, repo.rules)?;
        }
    }
    let scope = Scope {
        untracked: Some(paths.into()),
        ..Scope::default()
    };
    // It reads no paths from stdin. In parts, one must not take a `.gitignore` that another one needs.
    let folders: BTreeSet<_> = paths
        .iter()
        .map(|path| path.trim_end_matches('/'))
        .collect();
    let is_alone = |path: &&String| {
        let mut ends = path.trim_end_matches('/').match_indices('/');
        !ends.any(|(end, _)| folders.contains(&path[..end]))
    };
    let mut paths: Vec<_> = paths.iter().filter(is_alone).cloned().collect();
    paths.sort_by_key(|path| is_ignore_file(path));
    run(repo, "Delete untracked files", scope, |repo| {
        for paths in batches(&paths) {
            let mut args = [&CLEAN[..], &["--"]].concat();
            args.extend(paths.iter().map(|path| &**path));
            write_command(&mut repo.gits, &args).run(repo.gits.cancel)?;
        }
        Ok(())
    })
}

/// Also none that no entry could have, wherever this runs. What only Windows cannot have is left out of the journal.
fn require_own_paths(repo: &Repo, paths: &[String]) -> Result<(), OpsError> {
    require_paths(repo, paths)?;
    let is_own = |path: &&String| {
        let path = path.trim_end_matches('/');
        path == "." || is_safe_path(path, PathRules::Posix)
    };
    match paths.iter().find(|path| !is_own(path)) {
        Some(path) => Err(OpsError::UnsafePath(path.clone())),
        None => Ok(()),
    }
}

fn run(
    repo: &mut Repo,
    title: &str,
    scope: Scope,
    body: impl FnOnce(&mut Repo) -> Result<(), OpsError>,
) -> Result<(), OpsError> {
    let plan = Plan {
        discards: Some(scope),
        ..Plan::new(Kind::Discard, title, Mode::Discard)
    };
    journaled(repo, &plan, None, |_| Ok(()), |repo, _| body(repo))
}
