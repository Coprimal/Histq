//! Diffs as git prints them, the patches made of their lines, and patch files.
//!
//! A diff comes from the repository, a patch file from anywhere, so both are untrusted: every number is checked, and a
//! text is only ever data. Contents and paths are git's own bytes, not always UTF-8. Every command says which format
//! its output has, because the config of a repository could change it, and names no path or revision where git could
//! take it for an option.

pub mod parse;
pub mod patch;
pub mod patch_file;
pub mod quoting;
pub mod read;

use std::borrow::Cow;

use crate::process::{CancelToken, GitCommand, GitError};

/// The diff of one file.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FileDiff<'a> {
    pub change: Change,
    /// `None` for an added file.
    pub old_path: Option<Cow<'a, [u8]>>,
    /// `None` for a deleted file.
    pub new_path: Option<Cow<'a, [u8]>>,
    /// In octal digits, such as `100644`. Git prints it only for a file that is added, deleted or has another mode now.
    pub old_mode: Option<&'a [u8]>,
    pub new_mode: Option<&'a [u8]>,
    /// Of a rename or copy, in percent.
    pub similarity: Option<i32>,
    /// Git shows no hunks for it.
    pub is_binary: bool,
    /// Of a merge against all its parents.
    pub is_combined: bool,
    /// Read with `-w`, so its lines need not be those of the file.
    pub ignores_whitespace: bool,
    /// The lines from `diff ...` to `+++ ...`, each with its line feed; the last one of a cut output may have none.
    pub header: &'a [u8],
    pub hunks: Vec<Hunk<'a>>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Change {
    Added,
    Deleted,
    Modified,
    Renamed,
    Copied,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Hunk<'a> {
    /// In a combined diff that of the first parent.
    pub old: LineRange,
    pub new: LineRange,
    /// What stands behind the second `@@`, mostly the function around the hunk.
    pub section: &'a [u8],
    pub lines: Vec<Line<'a>>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct LineRange {
    /// With a count of 0 the line before the hunk.
    pub start: i32,
    pub count: i32,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Line<'a> {
    pub kind: LineKind,
    /// Without its prefix and its line feed, but with a carriage return.
    pub content: &'a [u8],
    /// `None` when that side does not have the line.
    pub old_line: Option<i32>,
    pub new_line: Option<i32>,
    /// It is the last one of a file that does not end with a line feed.
    pub no_newline: bool,
    /// The prefix of a combined diff, a ` `, `+` or `-` for each parent; empty in any other one.
    pub markers: &'a [u8],
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LineKind {
    Context,
    Added,
    Removed,
}

/// Pins what the config could change: `color.*`, `diff.external`, the `textconv` of drivers, `diff.noprefix`,
/// `diff.mnemonicPrefix`, `diff.relative` and `diff.renames`.
const FORMAT: [&str; 7] = [
    "--no-color",
    "--no-ext-diff",
    "--no-textconv",
    "--src-prefix=a/",
    "--dst-prefix=b/",
    "--no-relative",
    "-M",
];
/// A submodule at another commit still shows, but git does not look for changes in it (see `read::status`): it would
/// do that with the submodule's own config, whose filters no read environment turns off.
const NO_DIRTY_SUBMODULES: &str = "--ignore-submodules=dirty";

/// A git with `args` behind those it has. The codes are never the host's: a failure would look like an empty diff.
pub(crate) fn command(
    new_git: &mut dyn FnMut() -> GitCommand,
    args: &[impl AsRef<str>],
    allowed_exit_codes: &[i32],
) -> GitCommand {
    let mut git = new_git();
    git.args.extend(args.iter().map(|arg| arg.as_ref().into()));
    git.allowed_exit_codes = allowed_exit_codes.into();
    git
}

/// The commit that `revision` names, or the empty tree when there is none. Git hashes that one, because its id is
/// another one in a SHA-256 repository. Nothing is written.
fn commit_or_empty_tree(
    new_git: &mut dyn FnMut() -> GitCommand,
    revision: &str,
    cancel: &CancelToken,
) -> Result<String, GitError> {
    let verify = ["rev-parse", "-q", "--verify", revision];
    let mut output = command(new_git, &verify, &[0, 1]).run(cancel)?;
    if output.exit_code != 0 {
        let empty_tree = ["hash-object", "-t", "tree", "--stdin"];
        output = command(new_git, &empty_tree, &[0]).run(cancel)?;
    }
    Ok(String::from_utf8_lossy(&output.stdout).trim().into())
}
