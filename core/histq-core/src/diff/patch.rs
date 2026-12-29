//! Patches for some lines of a diff: stages, unstages, discards or reverts them with `git apply`.
//!
//! The side to which a patch is applied must stay as git printed it. That is the old one, or the new one for a patch
//! that is applied in reverse. So a line of that side that is not selected becomes context, and one of the other side
//! goes. The selected lines of the other side move next to those of the first one: a line that is replaced stays in its
//! place, and one without a line feed stays the last.

use std::collections::HashSet;

use serde::Deserialize;

use super::{FileDiff, Hunk, Line, LineKind, LineRange, command, quoting};
use crate::process::{CancelToken, GitCommand, GitError};
use crate::repo_paths::LinkGuard;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Action {
    /// Puts lines of an unstaged diff into the index.
    Stage,
    /// Takes lines of a staged diff out of the index.
    Unstage,
    /// Takes lines of an unstaged diff back in the worktree.
    Discard,
    /// Takes lines of a commit back in the worktree, but never that it added, deleted or renamed the file.
    Revert,
}

impl Action {
    fn is_reverse(self) -> bool {
        self != Self::Stage
    }

    /// `--whitespace` keeps `apply.whitespace` from a change of the patch.
    fn arguments(self) -> &'static [&'static str] {
        match self {
            Self::Stage => &["apply", "--cached", "--whitespace=nowarn"],
            Self::Unstage => &["apply", "--cached", "-R", "--whitespace=nowarn"],
            Self::Discard | Self::Revert => &["apply", "-R", "--whitespace=nowarn"],
        }
    }
}

/// Why there is no patch for some lines.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum BuildError {
    /// The diff was read with `-w`, so its lines need not be those of the file.
    WhitespaceFiltered,
    CombinedDiff,
    BinaryFile,
    /// The numbers of a hunk do not fit. Git writes no such diff.
    HunkOutOfRange,
    /// No line that is added or removed is selected.
    EmptySelection,
}

/// The patch with the `selected` lines of `file`, each its hunk and its place there. Context does not count. With all
/// of them it has the header of the diff itself, so the file is also added, deleted or renamed, or gets its new mode;
/// else it only changes the file that is there.
pub fn build(
    file: &FileDiff<'_>,
    selected: &HashSet<(u32, u32)>,
    action: Action,
) -> Result<Vec<u8>, BuildError> {
    if file.ignores_whitespace {
        return Err(BuildError::WhitespaceFiltered);
    }
    if file.is_combined {
        return Err(BuildError::CombinedDiff);
    }
    if file.is_binary {
        return Err(BuildError::BinaryFile);
    }
    let is_reverse = action.is_reverse();
    let mut body = Vec::new();
    let mut is_whole = action != Action::Revert;
    // How many lines the hunks so far add to the side that is not fixed.
    let mut shift = 0;
    for (number, hunk) in (0_u32..).zip(&file.hunks) {
        let places = (0_u32..).zip(&hunk.lines);
        let lines: Vec<_> = places
            .map(|(place, &line)| {
                (
                    line,
                    is_change(&line) && selected.contains(&(number, place)),
                )
            })
            .collect();
        is_whole &= lines
            .iter()
            .all(|(line, is_selected)| *is_selected || !is_change(line));
        if lines.iter().any(|&(_, is_selected)| is_selected) {
            let lines = rewritten(&lines, is_reverse);
            put_hunk(&mut body, hunk, &lines, &mut shift, is_reverse)
                .ok_or(BuildError::HunkOutOfRange)?;
        }
    }
    if body.is_empty() {
        return Err(BuildError::EmptySelection);
    }
    let mut patch = if is_whole {
        whole_header(file)
    } else {
        header_of_change(file, is_reverse)
    };
    patch.append(&mut body);
    Ok(patch)
}

fn is_change(line: &Line<'_>) -> bool {
    line.kind != LineKind::Context
}

/// The lines of a hunk in the patch, for its lines and whether each is selected.
fn rewritten<'a>(lines: &[(Line<'a>, bool)], is_reverse: bool) -> Vec<Line<'a>> {
    let free = if is_reverse {
        LineKind::Removed
    } else {
        LineKind::Added
    };
    let mut output: Vec<Line<'a>> = Vec::with_capacity(lines.len());
    let mut moved = Vec::new();
    for block in lines.chunk_by(|(a, _), (b, _)| is_change(a) == is_change(b)) {
        let mut place = None;
        let start = output.len();
        for &(line, is_selected) in block {
            if line.kind == free {
                moved.extend(is_selected.then_some(line));
                continue;
            }
            let kind = if is_selected {
                line.kind
            } else {
                LineKind::Context
            };
            // Before the first selected line in reverse, else behind the last one.
            if is_selected && is_reverse {
                place.get_or_insert(output.len());
            }
            output.push(Line { kind, ..line });
            if is_selected && !is_reverse {
                place = Some(output.len());
            }
        }
        let place = place.unwrap_or(start);
        output.splice(place..place, moved.drain(..));
    }
    // Only the last line of a side can lack its line feed.
    let (mut old_follows, mut new_follows) = (false, false);
    for line in output.iter_mut().rev() {
        let (is_old, is_new) = (line.kind != LineKind::Added, line.kind != LineKind::Removed);
        line.no_newline &= !((is_old && old_follows) || (is_new && new_follows));
        old_follows |= is_old;
        new_follows |= is_new;
    }
    output
}

/// `None` when a number does not fit. The fixed side keeps its start, the other one moves by `shift`.
fn put_hunk(
    body: &mut Vec<u8>,
    hunk: &Hunk<'_>,
    lines: &[Line<'_>],
    shift: &mut i32,
    is_reverse: bool,
) -> Option<()> {
    let count_without = |kind: LineKind| {
        let count = lines.iter().filter(|line| line.kind != kind).count();
        i32::try_from(count).ok()
    };
    let old_count = count_without(LineKind::Added)?;
    let new_count = count_without(LineKind::Removed)?;
    // An empty range starts at the line before it.
    let line_before = |range: LineRange| range.start.checked_sub((range.count != 0).into());
    let start = |before: i32, count: i32| before.checked_add((count != 0).into());
    let (old_start, new_start) = if is_reverse {
        let before = line_before(hunk.new)?.checked_sub(*shift)?;
        (start(before, old_count)?, hunk.new.start)
    } else {
        let before = line_before(hunk.old)?.checked_add(*shift)?;
        (hunk.old.start, start(before, new_count)?)
    };
    *shift = shift.checked_add(new_count - old_count)?;

    let header = format!("@@ -{old_start},{old_count} +{new_start},{new_count} @@\n");
    body.extend(header.bytes());
    for line in lines {
        body.push(match line.kind {
            LineKind::Context => b' ',
            LineKind::Added => b'+',
            LineKind::Removed => b'-',
        });
        body.extend(line.content);
        body.push(b'\n');
        if line.no_newline {
            body.extend(b"\\ No newline at end of file\n");
        }
    }
    Some(())
}

fn whole_header(file: &FileDiff<'_>) -> Vec<u8> {
    let mut header = file.header.to_vec();
    if !header.is_empty() && !header.ends_with(b"\n") {
        header.push(b'\n');
    }
    header
}

/// The header of a change to the path that is on the fixed side.
fn header_of_change(file: &FileDiff<'_>, is_reverse: bool) -> Vec<u8> {
    let (old, new) = (file.old_path.as_deref(), file.new_path.as_deref());
    let path = if is_reverse { new.or(old) } else { old.or(new) };
    let path = path.unwrap_or_default();
    let (old, new) = (quoting::quoted(path, b"a/"), quoting::quoted(path, b"b/"));
    // Git ends a path with a space so.
    let tab: &[u8] = if path.contains(&b' ') { b"\t" } else { b"" };
    let first = [b"diff --git ", &old[..], b" ", &new].concat();
    let names = [b"\n--- ", &old[..], tab, b"\n+++ ", &new, tab, b"\n"].concat();
    [first, names].concat()
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum ApplyError {
    /// Git could leave the worktree through this path.
    PathInsideLink(String),
    Git(GitError),
}

impl From<GitError> for ApplyError {
    fn from(error: GitError) -> Self {
        Self::Git(error)
    }
}

/// Applies the `patch` that `build` made for `action`. It writes, so the caller has the turn in the lane. With `links`
/// every one of `paths`, the old and the new path of the file, is checked first.
pub fn apply(
    new_git: &mut dyn FnMut() -> GitCommand,
    action: Action,
    patch: Vec<u8>,
    paths: &[String],
    links: Option<LinkGuard<'_>>,
    cancel: &CancelToken,
) -> Result<(), ApplyError> {
    let mut git = command(new_git, action.arguments(), &[0]);
    git.stdin = Some(patch);
    if let Some(mut links) = links
        && let Some(path) = paths.iter().find(|path| links.is_below_link(path))
    {
        return Err(ApplyError::PathInsideLink(path.clone()));
    }
    git.run(cancel)?;
    Ok(())
}
