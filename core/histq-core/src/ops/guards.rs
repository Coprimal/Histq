//! Guards between what git lists and what an operation then reads or writes there.

use super::{MALFORMED, OpsError, Rules, run};
use crate::base::paths::{self, PathRules, is_safe_path, is_unc_or_device};
use crate::git_env::listings::{Gits, lines, records};
use crate::git_env::signature::connected_shares;
use crate::read::submodules::Links;
use crate::repo_paths::LinkGuard;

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
