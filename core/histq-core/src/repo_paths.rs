//! The guards that a path in a worktree goes through before something reads or writes there.
//!
//! The path comes from git, from the undo journal or from a patch, so nobody trusts it: it must stay in the worktree
//! and out of every `.git`, and no link may lead it elsewhere. On Windows a link can name a server, which then gets the
//! user's credentials, and git takes a junction for a plain folder and goes in. So every entry on the way is looked at
//! by itself, from the worktree down, and no link is followed. In doubt a guard refuses.
//!
//! On Windows its own rules count whatever the caller asks for, because the disk reads a path by them.

use std::collections::HashMap;
use std::fs;
use std::io;
use std::path::MAIN_SEPARATOR_STR;

use crate::base::paths::{self, PathRules, is_safe_path, is_separator};
use crate::git_env::signature::{EntryKind, entry_kind};
use crate::graph::reach::Cancelled;
use crate::process::CancelToken;

fn rules_of_disk(rules: PathRules) -> PathRules {
    if cfg!(windows) {
        PathRules::Windows
    } else {
        rules
    }
}

fn joined(folder: &str, name: &str) -> String {
    let separator = if folder.ends_with(|c| is_separator(c, PathRules::HOST)) {
        ""
    } else {
        MAIN_SEPARATOR_STR
    };
    format!("{folder}{separator}{name}")
}

/// What stands at the absolute `path` itself, not at what a link there leads to; `Other` for a relative path.
pub fn kind(path: &str) -> EntryKind {
    let (root, _) = paths::root(path, PathRules::HOST);
    if root.is_empty() {
        return EntryKind::Other;
    }
    // With a separator at its end the system would follow a link. Only a root needs one.
    let trimmed = path.trim_end_matches(|c| is_separator(c, PathRules::HOST));
    entry_kind(if trimmed.len() < root.len() {
        path
    } else {
        trimmed
    })
}

/// Whether git could leave the worktree `cwd` through a path. Remembers what each folder is, for many paths.
pub struct LinkGuard<'a> {
    cwd: &'a str,
    /// Whether the last name of a path counts too, for a write that replaces what is there: git goes into a folder
    /// link and deletes there. The link of a file is fine, and on Windows a true symlink: git removes the link itself.
    leaf: bool,
    rules: PathRules,
    folders: HashMap<String, EntryKind>,
}

impl<'a> LinkGuard<'a> {
    pub fn new(cwd: &'a str, leaf: bool, rules: PathRules) -> Self {
        Self {
            cwd,
            leaf,
            rules: rules_of_disk(rules),
            folders: HashMap::new(),
        }
    }

    /// Whether a folder of `path` is a link or cannot be read, or `path` is not as git writes one: git would fold a
    /// `..` or an empty name before it looks. A `.` and one separator at the end are fine. What is below a missing
    /// folder or a file is not there for git either.
    pub fn is_below_link(&mut self, path: &str) -> bool {
        let is_separator = |c| is_separator(c, self.rules);
        let has_colon = self.rules == PathRules::Windows && path.contains(':');
        if path.is_empty() || path.starts_with(is_separator) || has_colon {
            return true;
        }
        let names = path.strip_suffix(is_separator).unwrap_or(path);
        let names: Vec<_> = names
            .split(is_separator)
            .filter(|name| *name != ".")
            .collect();
        if names.iter().any(|name| matches!(*name, "" | "..")) {
            return true;
        }
        let Some((leaf, folders)) = names.split_last() else {
            return false;
        };
        let mut current = self.cwd.to_owned();
        for name in folders {
            current = joined(&current, name);
            let kind = *(self.folders)
                .entry(current.clone())
                .or_insert_with(|| kind(&current));
            match kind {
                EntryKind::Folder => {}
                EntryKind::Link { .. } | EntryKind::Other => return true,
                EntryKind::Missing | EntryKind::File => return false,
            }
        }
        self.leaf && is_folder_link(kind(&joined(&current, leaf)))
    }
}

fn is_folder_link(kind: EntryKind) -> bool {
    match kind {
        EntryKind::Link {
            is_windows_symlink,
            is_folder,
        } => is_folder && !is_windows_symlink,
        EntryKind::Other => true,
        EntryKind::Missing | EntryKind::File | EntryKind::Folder => false,
    }
}

/// The full path of `path` in the worktree `cwd`. `None` when it is not safe, or when something else than a plain
/// folder stands on the way. With `create` missing folders are made, else what is below one is not there either. The
/// last name is the caller's to look at.
pub fn checked_folders(cwd: &str, path: &str, create: bool, rules: PathRules) -> Option<String> {
    let rules = rules_of_disk(rules);
    if paths::root(cwd, PathRules::HOST).0.is_empty() || !is_safe_path(path, rules) {
        return None;
    }
    let names: Vec<_> = path.split(|c| is_separator(c, rules)).collect();
    let (leaf, folders) = names.split_last()?;
    let mut current = cwd.to_owned();
    let mut is_there = true;
    for name in folders {
        current = joined(&current, name);
        if !is_there {
            continue;
        }
        match kind(&current) {
            EntryKind::Folder => {}
            // Somebody else may just have made it, or a link in its place.
            EntryKind::Missing if create => {
                if fs::create_dir(&current).is_err() && kind(&current) != EntryKind::Folder {
                    return None;
                }
            }
            EntryKind::Missing => is_there = false,
            EntryKind::File | EntryKind::Link { .. } | EntryKind::Other => return None,
        }
    }
    Some(joined(&current, leaf))
}

/// The first link of a folder below the absolute `folder`, which git could follow when it deletes or replaces that
/// folder as a whole. `folder` itself when it is a link or a file, and any folder that cannot be read. `None` without
/// one, also when nothing is there. With `allow_true_symlinks` a true symlink of Windows below `folder` is fine, as for
/// the last name of a path in a `LinkGuard`.
pub fn first_link_in(
    folder: &str,
    allow_true_symlinks: bool,
    cancel: &CancelToken,
) -> Result<Option<String>, Cancelled> {
    match kind(folder) {
        EntryKind::Missing => return Ok(None),
        EntryKind::Folder => {}
        EntryKind::File | EntryKind::Link { .. } | EntryKind::Other => {
            return Ok(Some(folder.into()));
        }
    }
    let mut pending = vec![folder.to_owned()];
    while let Some(folder) = pending.pop() {
        let Ok(entries) = folders_and_links(&folder, cancel) else {
            return Ok(Some(folder));
        };
        for path in entries {
            if cancel.is_cancelled() {
                return Err(Cancelled);
            }
            match kind(&path) {
                EntryKind::Folder => pending.push(path),
                EntryKind::Link {
                    is_windows_symlink,
                    is_folder,
                } if !is_folder || (allow_true_symlinks && is_windows_symlink) => {}
                // Gone meanwhile.
                EntryKind::Missing => {}
                EntryKind::File | EntryKind::Link { .. } | EntryKind::Other => {
                    return Ok(Some(path));
                }
            }
        }
    }
    if cancel.is_cancelled() {
        return Err(Cancelled);
    }
    Ok(None)
}

/// The paths of what may be a folder or a link in `folder`; only some of them after a cancel.
fn folders_and_links(folder: &str, cancel: &CancelToken) -> io::Result<Vec<String>> {
    let mut paths = Vec::new();
    for entry in fs::read_dir(folder)? {
        if cancel.is_cancelled() {
            break;
        }
        let entry = entry?;
        let kind = entry.file_type()?;
        if kind.is_dir() || kind.is_symlink() {
            // A name that is no text would be looked at as another one.
            let path = entry.path().into_os_string().into_string();
            paths.push(path.map_err(|_| io::ErrorKind::InvalidData)?);
        }
    }
    Ok(paths)
}
