//! What writes a single file: the resolution of a conflict, and a line of an ignore file. And the merge tool, which
//! writes one too.

use std::fs;
use std::io;
use std::path::Path;

use serde::Deserialize;

use super::guards::{require_no_links, require_safe, require_tracked_inside, top_level};
use super::journal::stash::{begin_resolve, finish_resolve, is_one_line};
use super::repo_state::local_git_path;
use super::{MALFORMED, OpsError, Repo, Rules, run, write_command};
use crate::base::redact;
use crate::editable::{Old, Refusal, put, read_bytes};
use crate::git_env::listings::line;
use crate::git_env::signature::EntryKind;
use crate::process::GitError;
use crate::read::submodules::Links;
use crate::repo_paths::{checked_folders, kind};

// MARK: - Conflicts

/// Resolves the file in conflict at `path`, from the folder of the gits: writes `content`, or deletes the file without
/// one, and stages that. The caller has the turn in the lane, here and in all that follow with a `Repo`.
///
/// A cancel counts until the file is written. When git cannot stage it then, it is written and still in conflict.
pub fn resolve(repo: &mut Repo, path: &str, content: Option<&[u8]>) -> Result<(), OpsError> {
    require_conflict_inside(repo, path)?;
    require_file(repo.folder, path, repo.rules)?;
    let start = begin_resolve(repo, path);
    if repo.gits.cancel.is_cancelled() {
        return Err(GitError::Cancelled.into());
    }
    match content {
        Some(content) => write(repo.folder, path, repo.rules, content)?,
        None => delete(repo.folder, path, repo.rules)?,
    }
    repo.without_cancel(|gits| {
        write_command(gits, &["--literal-pathspecs", "add", "-A", "--", path]).run(gits.cancel)
    })?;
    if let Some(start) = start {
        finish_resolve(repo, start, &format!("Resolve {path}"));
    }
    Ok(())
}

/// Writes the file in conflict at `path` in the worktree `folder`, or a folder in it, and leaves it in conflict. Runs
/// no git and records nothing.
pub fn write_conflict(
    folder: &str,
    path: &str,
    rules: Rules,
    content: &[u8],
) -> Result<(), OpsError> {
    require_inside(folder, path, rules)?;
    write(folder, path, rules, content)
}

/// Runs the merge tool of the user's config for the file in conflict at `path`: `tool`, or the one that git picks.
/// Records nothing. It has no time limit, because the user works in it.
pub fn merge_tool(repo: &mut Repo, path: &str, tool: Option<&str>) -> Result<(), OpsError> {
    let tool = tool.filter(|tool| !tool.is_empty());
    if let Some(tool) = tool
        && !is_tool_name(tool)
    {
        let tool = redact::one_line(tool);
        let what = format!("the merge tool name \"{tool}\"");
        return Err(OpsError::Unsupported(what));
    }
    require_conflict_inside(repo, path)?;
    // The program writes through a link, and so does git, which keeps a copy beside the file.
    for path in [path, &format!("{path}.orig")] {
        let full = checked_folders(repo.folder, path, false, repo.rules.path);
        if full.is_none_or(|full| matches!(kind(&full), EntryKind::Link { .. })) {
            return Err(OpsError::UnsafePath(path.into()));
        }
    }
    let tool = tool.map(|tool| format!("--tool={tool}"));
    let mut args = vec!["--literal-pathspecs", "mergetool", "--no-prompt"];
    args.extend(tool.as_deref());
    args.extend(["--", path]);
    let mut git = write_command(&mut repo.gits, &args);
    git.timeout = None;
    git.run(repo.gits.cancel)?;
    Ok(())
}

/// Nothing that git, or the shell script that it runs, could take for something else.
fn is_tool_name(name: &str) -> bool {
    name.starts_with(|c: char| c.is_ascii_alphanumeric())
        && name
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || b"._-".contains(&byte))
}

fn require_conflict_inside(repo: &mut Repo, path: &str) -> Result<(), OpsError> {
    require_inside(repo.folder, path, repo.rules)?;
    if repo.rules.links == Links::Inside {
        return Ok(());
    }
    require_tracked_inside(repo, path)
}

/// Whatever the rules say about links: the core writes this file, not git.
fn require_inside(folder: &str, path: &str, rules: Rules) -> Result<(), OpsError> {
    require_safe(&[path.into()], rules.path)?;
    require_no_links(folder, [path].into_iter(), rules.path)
}

/// Whether a link in the place of the file goes itself, or is refused, as always on Windows.
fn link_may_go(rules: Rules) -> bool {
    rules.links == Links::Inside && cfg!(unix)
}

/// The full path of a file, of nothing, or of a link that may go. A folder can hold more than git knows, for one a
/// submodule in conflict.
fn require_file(folder: &str, path: &str, rules: Rules) -> Result<String, OpsError> {
    let full = checked_folders(folder, path, false, rules.path);
    let full = full.ok_or_else(|| OpsError::UnsafePath(path.into()))?;
    match kind(&full) {
        EntryKind::File | EntryKind::Missing => Ok(full),
        EntryKind::Link { .. } if link_may_go(rules) => Ok(full),
        EntryKind::Link { .. } => Err(refused(path, Refusal::Symlink)),
        EntryKind::Folder | EntryKind::Other => Err(refused(path, Refusal::NotRegular)),
    }
}

fn write(folder: &str, path: &str, rules: Rules, content: &[u8]) -> Result<(), OpsError> {
    let old = Old::Any {
        link: link_may_go(rules),
    };
    let written = put(folder, path, rules.path, old, content);
    written.map_err(|refusal| refused(path, refusal))
}

fn delete(folder: &str, path: &str, rules: Rules) -> Result<(), OpsError> {
    let full = require_file(folder, path, rules)?;
    match fs::remove_file(full) {
        Err(error) if error.kind() != io::ErrorKind::NotFound => Err(OpsError::Disk {
            path: path.into(),
            error: error.to_string(),
        }),
        _ => Ok(()),
    }
}

fn refused(path: &str, refusal: Refusal) -> OpsError {
    let path = path.into();
    let error = match refusal {
        Refusal::UnsafePath | Refusal::Symlink => return OpsError::UnsafePath(path),
        Refusal::Unreadable { code } => io::Error::from_raw_os_error(code).to_string(),
        Refusal::NotRegular => "it is not a plain file".into(),
        _ => "somebody else changed it meanwhile".into(),
    };
    OpsError::Disk { path, error }
}

// MARK: - Ignore

/// Where a pattern goes.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum IgnoreFile {
    /// At the top of the worktree, for everybody.
    Gitignore,
    /// In git's folder, only for this repository.
    InfoExclude,
}

/// Adds the line `pattern` to an ignore file, which is made when it is missing. What is in there stays as it is.
/// Records nothing.
pub fn ignore(repo: &mut Repo, pattern: &str, file: IgnoreFile) -> Result<(), OpsError> {
    if pattern.is_empty() || !is_one_line(pattern) {
        let what = "an ignore pattern that is empty or has a line break";
        return Err(OpsError::Unsupported(what.into()));
    }
    let (folder, path) = match file {
        IgnoreFile::Gitignore => (top_level(&mut repo.gits, repo.folder)?.0, ".gitignore"),
        IgnoreFile::InfoExclude => (common_folder(repo)?, "info/exclude"),
    };
    let rules = repo.rules.path;
    let full = || Path::new(&folder).join(path).to_string_lossy().into_owned();
    let old = match read_bytes(&folder, path, rules, u64::MAX) {
        Ok(data) => Some(data),
        Err(Refusal::Missing) => None,
        Err(refusal) => return Err(refused(&full(), refusal)),
    };
    let mut data = old.clone().unwrap_or_default();
    if data.last().is_some_and(|&byte| byte != b'\n') {
        data.push(b'\n');
    }
    data.extend_from_slice(pattern.as_bytes());
    data.push(b'\n');
    let old = old
        .as_deref()
        .map_or(Old::Nothing, |old| Old::File(Some(old)));
    put(&folder, path, rules, old, &data).map_err(|refusal| refused(&full(), refusal))
}

/// The git folder that has `info/exclude`: that of the main worktree. The user can have a link in its place, as git
/// allows, so only what is below is checked. An absolute path from git would hide a link there.
fn common_folder(repo: &mut Repo) -> Result<String, OpsError> {
    let output = run(&mut repo.gits, &["rev-parse", "--git-path", "info/exclude"])?;
    let full = Path::new(repo.folder).join(line(&output)?);
    let full = local_git_path(&full.to_string_lossy(), repo.folder)?;
    let folder = Path::new(&full).ancestors().nth(2).ok_or(MALFORMED)?;
    Ok(folder.to_string_lossy().into())
}

/// What is to be ignored. The paths are from the top of the worktree.
#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Ignored {
    File(String),
    /// Every file with this extension.
    Extension(String),
    /// Without a `/` at the end.
    Folder(String),
}

/// The pattern that ignores this and nothing else.
pub fn ignore_pattern(ignored: &Ignored) -> String {
    match ignored {
        Ignored::File(path) => format!("/{}", escaped(path)),
        Ignored::Extension(extension) => format!("*.{}", escaped(extension)),
        Ignored::Folder(path) => format!("/{}/", escaped(path)),
    }
}

fn escaped(text: &str) -> String {
    let kept = text.trim_end_matches(' ').len();
    let mut escaped = String::new();
    for (at, c) in text.char_indices() {
        if matches!(c, '\\' | '*' | '?' | '[') || (at == 0 && matches!(c, '#' | '!')) || at >= kept
        {
            escaped.push('\\');
        }
        escaped.push(c);
    }
    escaped
}

// MARK: - Optimize

/// Writes the commit graph, which makes git and the core faster. It changes nothing that anybody sees, so it needs no
/// turn in the lane. It has no time limit, because it takes minutes in a large repository.
pub fn optimize(repo: &mut Repo) -> Result<(), OpsError> {
    let args = [
        "commit-graph",
        "write",
        "--reachable",
        "--split",
        "--changed-paths",
    ];
    let mut git = write_command(&mut repo.gits, &args);
    git.timeout = None;
    git.run(repo.gits.cancel)?;
    Ok(())
}
