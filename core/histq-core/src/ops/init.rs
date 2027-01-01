//! A new repository in a folder that the user picks. Files that are there stay as they are, untracked.

use std::path::Path;

use serde::{Deserialize, Serialize};

use super::OpsError;
use super::submodules::is_same_folder;
use super::worktrees::is_in;
use crate::base::paths::{self, PathRules, is_absolute, is_unc_or_device, standardized};
use crate::git_env::nullable;
use crate::git_env::signature::resolve;
use crate::process::{CancelToken, GitCommand};
use crate::repo_paths::full_path;

/// Where no repository may be made. One that is not a full path on a drive means nothing.
#[derive(Clone, Debug, Default, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Protected {
    /// The user's own folder, only itself.
    #[serde(deserialize_with = "nullable")]
    pub home: Option<String>,
    /// Folders of the system, with all below them.
    pub roots: Vec<String>,
    /// Folders in which others may be used, but not they themselves.
    pub exact: Vec<String>,
}

/// Why a folder cannot become a repository.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Unfit {
    NetworkOrDevicePath,
    NotAFullPath,
    Root,
    Home,
    ProtectedFolder,
    /// The folder that should hold it is not there.
    NoParent,
}

/// Makes a repository in `folder`, which git creates when only that one is missing. `git` has the environment of a
/// write; its folder means nothing. The caller has the turn in the lane.
///
/// With `protected` the folder is refused before git runs when it is, as given, in its full form or behind its links,
/// one of those, a root, or a path to a server or a device, which nothing here touches. Without it
/// `folder` is absolute, and git alone decides.
///
/// After a cancel or a timeout a part of `.git` can be there.
pub fn init(
    mut git: GitCommand,
    folder: &str,
    protected: Option<&Protected>,
    cancel: &CancelToken,
) -> Result<(), OpsError> {
    let refused = |reason| OpsError::InitRefused {
        reason,
        path: folder.into(),
    };
    let target = match protected {
        Some(protected) => checked(folder, protected).map_err(refused)?,
        None => folder.into(),
    };
    let target = Path::new(&target);
    let parent = target.parent().unwrap_or(target);
    if protected.is_some() && !parent.is_dir() {
        return Err(refused(Unfit::NoParent));
    }
    git.cwd = parent.into();
    git.args.extend(["init", "-q", "--"].map(Into::into));
    git.args.push(target.into());
    git.run(cancel)?;
    Ok(())
}

/// `folder` in its full form.
fn checked(folder: &str, protected: &Protected) -> Result<String, Unfit> {
    let check = |path: &str| unfit(path, protected, PathRules::HOST).map_or(Ok(()), Err);
    check(folder)?;
    let full = full_path(folder).ok_or(Unfit::NotAFullPath)?;
    check(&full)?;
    // A link that leads to a server, or nowhere, tells nothing, and git decides.
    if let Some((real, _)) = resolve(&full) {
        check(&real)?;
        // The disk can know a folder by more than one name.
        let Protected { home, roots, exact } = protected;
        let is = |path: &&String| is_full(path, PathRules::HOST) && is_same_folder(&real, path);
        if home.iter().any(|home| is(&home)) {
            return Err(Unfit::Home);
        }
        let is_below = |root: &&String| is_full(root, PathRules::HOST) && is_in(&real, root);
        if exact.iter().any(|folder| is(&folder)) || roots.iter().any(|root| is_below(&root)) {
            return Err(Unfit::ProtectedFolder);
        }
    }
    Ok(full)
}

/// What the text of `path` alone says against it.
fn unfit(path: &str, protected: &Protected, rules: PathRules) -> Option<Unfit> {
    if is_unc_or_device(path, rules) {
        return Some(Unfit::NetworkOrDevicePath);
    }
    if path.contains('\0') || !is_absolute(path, rules) {
        return Some(Unfit::NotAFullPath);
    }
    let key = |path: &str| paths::key(&standardized(path, rules), rules);
    let folder = key(path);
    if paths::parent(&folder, rules) == folder {
        return Some(Unfit::Root);
    }
    let is = |path: &String| is_full(path, rules) && key(path) == folder;
    if protected.home.as_ref().is_some_and(is) {
        return Some(Unfit::Home);
    }
    let is_below = |root: &String| {
        let way = paths::relative(root, &folder, rules).filter(|_| is_full(root, rules));
        way.is_some_and(|(way, _)| way != ".." && !way.starts_with("../"))
    };
    let is_protected = protected.exact.iter().any(is) || protected.roots.iter().any(is_below);
    is_protected.then_some(Unfit::ProtectedFolder)
}

fn is_full(path: &str, rules: PathRules) -> bool {
    !is_unc_or_device(path, rules) && is_absolute(path, rules)
}

#[cfg(test)]
mod tests {
    use super::*;

    /// As the app on Windows decided before, with its rows.
    #[test]
    fn a_path_is_judged_by_its_text() {
        let windows = Protected {
            home: Some(r"C:\Users\me".into()),
            roots: [
                r"C:\Windows",
                r"C:\Program Files",
                r"C:\Program Files (x86)",
                "",
            ]
            .map(Into::into)
            .into(),
            exact: [
                r"C:\ProgramData",
                r"C:\Users\me\AppData\Roaming",
                r"C:\Users\me\AppData\Local",
                "x",
            ]
            .map(Into::into)
            .into(),
        };
        let network = Some(Unfit::NetworkOrDevicePath);
        let (not_full, root) = (Some(Unfit::NotAFullPath), Some(Unfit::Root));
        let (home, folder) = (Some(Unfit::Home), Some(Unfit::ProtectedFolder));
        for (path, expected) in [
            (r"\\histq-test.invalid\share\repo", network),
            ("//histq-test.invalid/share/repo", network),
            (r"\\?\C:\repo", network),
            (r"\\.\C:\repo", network),
            (r"\??\C:\repo", network),
            (r"C:\", root),
            ("C:/", root),
            (r"d:\", root),
            (r"C:\Projects\..", root),
            (r"C:\Users\me", home),
            (r"c:\users\ME\", home),
            (r"C:\Users\me\Projects\..", home),
            ("C:", not_full),
            ("C:repo", not_full),
            (r"\repo", not_full),
            ("repo", not_full),
            ("", not_full),
            ("C:\\a\0b", not_full),
            (r"C:\Users\me\Projects\app", None),
            (r"C:\Users", None),
            (r"D:\repo", None),
            (r"C:\Windows", folder),
            (r"c:\windows\System32", folder),
            (r"C:\Windows\..\Windows\Temp", folder),
            (r"C:\Program Files", folder),
            (r"C:\Program Files (x86)\Tool", folder),
            (r"C:\ProgramData", folder),
            (r"C:\Users\me\AppData\Roaming", folder),
            (r"C:\Users\me\AppData\Local\", folder),
            (r"C:\ProgramData\app", None),
            (r"C:\Users\me\AppData\Local\app", None),
            (r"C:\Windows2", None),
        ] {
            let result = unfit(path, &windows, PathRules::Windows);
            assert_eq!(result, expected, "{path}");
        }

        let posix = Protected {
            home: Some("/home/me".into()),
            ..Protected::default()
        };
        for (path, expected) in [
            ("/", root),
            ("/home/..", root),
            ("/home/me", home),
            ("/home/me/", home),
            ("repo", not_full),
            ("/home/me/projects/app", None),
            ("/home/ME", None),
        ] {
            let result = unfit(path, &posix, PathRules::Posix);
            assert_eq!(result, expected, "{path}");
        }
    }
}
