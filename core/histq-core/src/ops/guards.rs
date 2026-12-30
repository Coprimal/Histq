//! Guards between what git lists and what an operation then reads or writes there.

use std::path::Path;

use super::frame::AUTOSTASHES;
use super::refs::Changes;
use super::repo_state::{first_line, git_paths};
use super::{MALFORMED, NameKind, OpsError, Repo, Rules, batches, command, run, run_allowing};
use crate::base::ids::is_object_id;
use crate::base::paths::{self, PathRules, is_safe_path, is_unc_or_device};
use crate::git_env::listings::{Gits, lines, records};
use crate::git_env::signature::{EntryKind, connected_shares};
use crate::process::GitError;
use crate::read::submodules::Links;
use crate::repo_paths::{LinkGuard, first_link_in, kind};

// MARK: - Listings

/// The paths of a git that got `-z`.
pub fn listed_paths(listing: &[u8]) -> Result<Vec<String>, OpsError> {
    records(listing)?.into_iter().map(listed_path).collect()
}

/// Git for Windows writes a name that is not UTF-8 under another one, so no other text will do.
pub(super) fn listed_path(path: &[u8]) -> Result<String, OpsError> {
    let text = str::from_utf8(path).map(Into::into);
    text.map_err(|_| OpsError::UnreadablePath(escaped(path)))
}

/// `\ooo` for all but printable ASCII.
fn escaped(path: &[u8]) -> String {
    let escaped = path.iter().map(|&byte| match byte {
        b'\\' => r"\\".into(),
        b' '..=b'~' => char::from(byte).to_string(),
        _ => format!(r"\{byte:03o}"),
    });
    escaped.collect()
}

/// Refuses a path of the index that leads out of the worktree or into a `.git`: a repository made by hand can have one.
pub fn require_safe(paths: &[String], rules: PathRules) -> Result<(), OpsError> {
    let mut paths = paths.iter();
    let unsafe_path = paths.find(|path| !is_safe_path(path, rules));
    unsafe_path.map_or(Ok(()), |path| Err(OpsError::UnsafePath(path.clone())))
}

/// Before git writes the files that the git `listing` names with `-z`, from the `top` of the worktree: none of them may
/// be below a link. With `Links::Inside` nothing is listed, because git looks for links itself.
pub fn require_writes_inside(
    gits: &mut Gits,
    top: &str,
    listing: &[&str],
    rules: Rules,
) -> Result<(), OpsError> {
    if rules.links == Links::Inside {
        return Ok(());
    }
    let paths = listed_paths(&run(gits, listing)?)?;
    require_no_links(top, paths.iter().map(|path| &**path), rules.path)
}

/// None of `paths`, from the `top` of the worktree, may be below a link.
pub(super) fn require_no_links<'a>(
    top: &str,
    mut paths: impl Iterator<Item = &'a str>,
    rules: PathRules,
) -> Result<(), OpsError> {
    let mut links = LinkGuard::new(top, false, rules);
    let linked = paths.find(|path| links.is_below_link(path));
    linked.map_or(Ok(()), |path| Err(OpsError::PathInsideLink(path.into())))
}

// MARK: - Before an operation

/// Lists what is changed against HEAD, staged or not.
const CHANGED: [&str; 9] = [
    "--literal-pathspecs",
    "diff",
    "--name-only",
    "-z",
    "--no-renames",
    "--no-ext-diff",
    "--no-relative",
    "HEAD",
    "--",
];

/// Lists the files of the tree that is named behind it. Without a `--`, which `ls-tree` would take for a path.
const FILES: [&str; 7] = [
    "--literal-pathspecs",
    "ls-tree",
    "-r",
    "--name-only",
    "-z",
    "--full-name",
    "--end-of-options",
];

/// There must be some `paths`, from the folder of the gits, and none below a link unless git looks for links itself.
pub(super) fn require_paths(repo: &Repo, paths: &[String]) -> Result<(), OpsError> {
    if paths.is_empty() {
        return Err(OpsError::NoPaths);
    }
    if repo.rules.links == Links::Inside {
        return Ok(());
    }
    // As the disk here reads them: git refuses other names itself.
    let paths = paths.iter().map(|path| &**path);
    require_no_links(repo.folder, paths, PathRules::HOST)
}

/// Before a commit, which puts back what git stashed for a merge that stopped.
pub(super) fn require_autostash_inside(repo: &mut Repo) -> Result<(), OpsError> {
    if repo.rules.links == Links::Inside {
        return Ok(());
    }
    let mut files = git_paths(&mut repo.gits, repo.folder, &AUTOSTASHES)?;
    files.retain(|file| Path::new(file).try_exists().unwrap_or(true));
    if files.is_empty() {
        return Ok(());
    }
    let rules = repo.rules;
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    repo.gits.inside(&top, |gits| {
        for file in files {
            let stash = first_line(&file).unwrap_or_default();
            if !is_object_id(&stash) {
                let name = file.rsplit(['/', '\\']).next();
                return Err(OpsError::InvalidName {
                    what: NameKind::ObjectId,
                    value: name.unwrap_or_default().into(),
                });
            }
            let of_stash = [
                "diff-tree",
                "-r",
                // Against each parent: what was changed, and what was not staged.
                "-m",
                "--root",
                "--no-commit-id",
                "--name-only",
                "-z",
                "--no-renames",
                "--no-ext-diff",
                "--no-relative",
                "--end-of-options",
                &stash,
            ];
            require_writes_inside(gits, &top, &of_stash, rules)?;
            let untracked = format!("{stash}^3");
            if is_commit(gits, &untracked)? {
                let listing = [&FILES[..], &[&untracked]].concat();
                require_writes_inside(gits, &top, &listing, rules)?;
            }
        }
        Ok(())
    })
}

/// Before a checkout of `target`: what it writes, what goes along, and what is stashed first.
pub(super) fn require_checkout_inside(
    repo: &mut Repo,
    target: &str,
    changes: Changes,
) -> Result<(), OpsError> {
    if repo.rules.links == Links::Inside {
        return Ok(());
    }
    let rules = repo.rules;
    let (top, _) = top_level(&mut repo.gits, repo.folder)?;
    repo.gits.inside(&top, |gits| {
        if changes == Changes::Stash {
            let untracked = [
                "ls-files",
                "--others",
                "--exclude-standard",
                "-z",
                "--full-name",
                "--",
                ":/",
            ];
            require_writes_inside(gits, &top, &untracked, rules)?;
            require_writes_inside(gits, &top, &CHANGED, rules)?;
        }
        let target = as_checkout_reads(gits, target)?;
        let has_commit = is_commit(gits, "HEAD")?;
        if has_commit {
            let differing = [
                "--literal-pathspecs",
                "diff-tree",
                "-r",
                "--name-only",
                "-z",
                "--no-renames",
                "--no-ext-diff",
                "--no-relative",
                "--end-of-options",
                "HEAD",
                &target,
                "--",
            ];
            require_writes_inside(gits, &top, &differing, rules)?;
        } else {
            let all = [&FILES[..], &[&target]].concat();
            require_writes_inside(gits, &top, &all, rules)?;
        }
        if changes != Changes::Carry {
            return Ok(());
        }
        let staged = ["ls-files", "-z", "--full-name", "--", ":/"];
        let changed = if has_commit { &CHANGED[..] } else { &staged };
        require_writes_inside(gits, &top, changed, rules)
    })
}

/// Before a checkout of `paths` as `revision` has them, which replaces whatever stands there. In the place of a file
/// git deletes a folder with all in it, so neither that nor anything in it may be a link.
pub(super) fn require_replaces_inside(
    repo: &mut Repo,
    revision: &str,
    paths: &[String],
) -> Result<(), OpsError> {
    if repo.rules.links == Links::Inside {
        return Ok(());
    }
    let rules = repo.rules.path;
    let gits = &mut repo.gits;
    let revision = as_checkout_reads(gits, revision)?;
    let (top, _) = top_level(gits, repo.folder)?;
    let mut on_the_way = LinkGuard::new(&top, false, rules);
    let mut or_there = LinkGuard::new(&top, true, rules);
    for paths in batches(paths) {
        let mut args = vec![
            "--literal-pathspecs",
            "ls-tree",
            "-r",
            "-z",
            "--full-name",
            "--end-of-options",
            &revision,
        ];
        args.extend(paths.iter().map(|path| &**path));
        for record in records(&run(gits, &args)?)? {
            let tab = record.iter().position(|&byte| byte == b'\t');
            let (entry, path) = record.split_at(tab.ok_or(MALFORMED)?);
            let path = listed_path(&path[1..])?;
            // Git never puts a file in the place of a submodule.
            let is_submodule = entry.starts_with(b"160000 ");
            let guard = if is_submodule {
                &mut on_the_way
            } else {
                &mut or_there
            };
            if guard.is_below_link(&path) {
                return Err(OpsError::PathInsideLink(path));
            }
            let full = Path::new(&top).join(&path);
            let full = full.to_str().ok_or(MALFORMED)?;
            if is_submodule || kind(full) != EntryKind::Folder {
                continue;
            }
            let link = first_link_in(full, true, gits.cancel).map_err(|_| GitError::Cancelled)?;
            if let Some(link) = link {
                let from_top = paths::relative(&top, &link, PathRules::HOST);
                let path = from_top.map_or(link, |(path, _)| path);
                return Err(OpsError::PathInsideLink(path));
            }
        }
    }
    Ok(())
}

/// `revision` as `checkout` reads it: a branch comes before a tag of the same name there.
fn as_checkout_reads(gits: &mut Gits, revision: &str) -> Result<String, OpsError> {
    if revision.starts_with("refs/") {
        return Ok(revision.into());
    }
    let branch = format!("refs/heads/{revision}");
    let args = ["show-ref", "--verify", "--quiet", &branch];
    let found = command(gits, &args, &[0, 1]).run(gits.cancel)?;
    Ok(if found.exit_code == 0 {
        branch
    } else {
        revision.into()
    })
}

fn is_commit(gits: &mut Gits, revision: &str) -> Result<bool, OpsError> {
    let commit = format!("{revision}^{{commit}}");
    let args = ["rev-parse", "-q", "--verify", "--end-of-options", &commit];
    Ok(!run_allowing(gits, &args, &[0, 1])?.is_empty())
}

// MARK: - Paths that git prints

/// The top of the worktree that has `folder`, and the way from there to `folder`: empty, or with a `/` at its end.
pub fn top_level(gits: &mut Gits, folder: &str) -> Result<(String, String), OpsError> {
    let output = run(gits, &["rev-parse", "--show-toplevel", "--show-prefix"])?;
    // A path with a line feed gives more lines, and nobody could tell which of them is what.
    let [top, prefix] = lines(&output)?[..] else {
        return Err(MALFORMED);
    };
    Ok((local_top(top, folder)?, listed_path(prefix)?))
}

/// The top that git `printed` for the worktree that has `folder`.
pub(super) fn local_top(printed: &[u8], folder: &str) -> Result<String, OpsError> {
    local_path(&listed_path(printed)?, folder).ok_or(MALFORMED)
}

/// The absolute path that git `printed` for the worktree at `folder`, to open it. `None` for one on a server when
/// `folder` is not there too: a `.git` file or `core.worktree` can name any server, which would then get the user's
/// credentials.
pub(super) fn local_path(printed: &str, folder: &str) -> Option<String> {
    if cfg!(windows) {
        windows_path(printed, folder, connected_shares)
    } else {
        printed.starts_with('/').then(|| printed.into())
    }
}

/// On a drive that is connected to a share git prints the share, so such a path goes back to the drive of `folder`.
fn windows_path(
    printed: &str,
    folder: &str,
    shares: impl FnOnce() -> Vec<(char, String)>,
) -> Option<String> {
    const RULES: PathRules = PathRules::Windows;
    if !paths::is_absolute(printed, RULES) {
        return None;
    }
    let path = paths::standardized(printed, RULES);
    if !is_unc_or_device(&path, RULES) || is_unc_or_device(folder, RULES) {
        return Some(path);
    }
    let (letter, _) = folder.split_once(':')?;
    let shares = shares().into_iter();
    let mut shares = shares.filter(|(other, _)| letter.eq_ignore_ascii_case(&other.to_string()));
    let (way, _) = paths::relative(&shares.next()?.1, &path, RULES)?;
    let is_on_drive = way.split('/').next() != Some("..");
    is_on_drive.then(|| paths::resolve(&format!(r"{letter}:\"), &way, RULES))
}

#[cfg(test)]
mod tests {
    use super::windows_path;

    #[test]
    fn a_path_on_a_server_is_opened_only_through_the_drive_of_the_worktree() {
        let shares = [('Z', r"\\nas\t"), ('T', r"\\nas\t\team")];
        let shares = shares.map(|(letter, share)| (letter, share.to_owned()));
        for (printed, folder, expected) in [
            ("C:/x/.git", r"C:\x", Some(r"C:\x\.git")),
            // The repository of a linked worktree may be on another drive.
            ("D:/x/.git", r"C:\x", Some(r"D:\x\.git")),
            ("//nas/t/x/.git", r"Z:\x", Some(r"Z:\x\.git")),
            ("//NAS/T/x/.git", r"z:\x", Some(r"Z:\x\.git")),
            ("//nas/t", r"Z:\", Some(r"Z:\")),
            ("//nas/t/team/x", r"T:\x", Some(r"T:\x")),
            ("//nas/t/x", r"\\nas\t\x", Some(r"\\nas\t\x")),
            // Not on the drive of the worktree.
            ("//nas/t/other", r"T:\x", None),
            ("//nas/t/x", r"C:\x", None),
            ("//evil/t/x", r"Z:\x", None),
            ("//nas/t2/x", r"Z:\x", None),
            ("//nas/t/../../../evil/x", r"C:\x", None),
            // Nobody knows what is behind it.
            ("//nas/t/x", r"Q:\x", None),
            (r"\\?\UNC\nas\t\x", r"Z:\x", None),
            (r"\??\C:\x", r"C:\x", None),
            ("x/.git", r"C:\x", None),
            ("", r"C:\x", None),
        ] {
            let found = windows_path(printed, folder, || shares.to_vec());
            assert_eq!(found.as_deref(), expected, "{printed} in {folder}");
        }
    }
}
