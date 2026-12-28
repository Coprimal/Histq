//! The status of a worktree: its branch, and what is changed, in conflict or untracked.

use crate::process::{CancelToken, GitCommand, GitError};
use crate::read::parse::{first_word, integer, words};

/// `--ignore-submodules=dirty` is for safety: without it git reads the files of a submodule with the filters of its own
/// config, which nothing here turns off. A submodule at another commit still shows.
const ARGUMENTS: [&str; 6] = [
    "status",
    "--porcelain=v2",
    "-z",
    "--branch",
    "--untracked-files=all",
    "--ignore-submodules=dirty",
];

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Status<'a> {
    pub branch: StatusBranch<'a>,
    /// In git's order.
    pub entries: Vec<StatusEntry<'a>>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct StatusBranch<'a> {
    /// `None` on a branch without a commit.
    pub commit: Option<&'a [u8]>,
    /// The short name; `None` for a detached HEAD.
    pub name: Option<&'a [u8]>,
    /// The short name, such as `origin/main`.
    pub upstream: Option<&'a [u8]>,
    /// `None` without an upstream, or when it is gone.
    pub ahead: Option<i64>,
    pub behind: Option<i64>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StatusKind {
    Ordinary,
    /// Renamed in the index.
    Renamed,
    Copied,
    /// In conflict: `index` and `worktree` are the two letters of it, such as `UU`.
    Unmerged,
    Untracked,
    Ignored,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct StatusEntry<'a> {
    pub kind: StatusKind,
    pub path: &'a [u8],
    /// Before a rename or copy.
    pub original_path: Option<&'a [u8]>,
    /// What changed in the index, one of `MTADRCU`, or `.` for nothing.
    pub index: u8,
    /// The same for the worktree.
    pub worktree: u8,
    pub is_submodule: bool,
    /// Of a rename or copy, in percent.
    pub similarity: Option<i64>,
}

/// Runs `git status`, for `parse_status`.
pub fn read_status(git: GitCommand, cancel: &CancelToken) -> Result<Vec<u8>, GitError> {
    super::run(git, &ARGUMENTS, cancel)
}

/// A record that is cut or of another type is left out.
pub fn parse_status(output: &[u8]) -> Status<'_> {
    let mut status = Status::default();
    let mut records = output.split(|&byte| byte == 0);
    while let Some(record) = records.next() {
        let entry = match record.first() {
            Some(b'#') => {
                status.branch.read(record);
                None
            }
            // 1 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <path>
            Some(b'1') => tracked(StatusKind::Ordinary, record, 9),
            // 2 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <X><score> <path>, and the old path as the next record
            Some(b'2') => {
                let original_path = records.next();
                tracked(StatusKind::Renamed, record, 10).map(|entry| {
                    let score = record.split(|&byte| byte == b' ').nth(8);
                    let score = score.unwrap_or_default();
                    let is_copy = score.first() == Some(&b'C');
                    StatusEntry {
                        kind: if is_copy {
                            StatusKind::Copied
                        } else {
                            StatusKind::Renamed
                        },
                        original_path,
                        similarity: score.get(1..).and_then(integer),
                        ..entry
                    }
                })
            }
            // u <XY> <sub> <m1> <m2> <m3> <mW> <h1> <h2> <h3> <path>
            Some(b'u') => tracked(StatusKind::Unmerged, record, 11),
            Some(b'?') => untracked(StatusKind::Untracked, record),
            Some(b'!') => untracked(StatusKind::Ignored, record),
            _ => None,
        };
        status.entries.extend(entry);
    }
    status
}

impl<'a> StatusBranch<'a> {
    /// Takes a header, `# <key> <value>`.
    fn read(&mut self, record: &'a [u8]) {
        let header = first_word(record).and_then(|(_, header)| first_word(header));
        let Some((key, value @ [_, ..])) = header else {
            return;
        };
        let unless = |none: &[u8]| (value != none).then_some(value);
        match key {
            b"branch.oid" => self.commit = unless(b"(initial)"),
            b"branch.head" => self.name = unless(b"(detached)"),
            b"branch.upstream" => self.upstream = Some(value),
            // +<ahead> -<behind>
            b"branch.ab" => {
                let counts: Vec<_> = words(value, b' ').collect();
                if let [ahead, behind] = counts[..] {
                    self.ahead = integer(&ahead[1..]);
                    self.behind = integer(&behind[1..]);
                }
            }
            _ => {}
        }
    }
}

/// A record of `count` fields; the last one, the path, keeps its spaces.
fn tracked(kind: StatusKind, record: &[u8], count: usize) -> Option<StatusEntry<'_>> {
    let mut fields = record.splitn(count, |&byte| byte == b' ');
    let (changes, submodule) = (fields.nth(1)?, fields.next()?);
    let path = fields.nth(count - 4)?;
    let (index, worktree) = match *changes {
        [index, worktree] => (change(index), change(worktree)),
        _ => (b'.', b'.'),
    };
    Some(StatusEntry {
        kind,
        path,
        original_path: None,
        index,
        worktree,
        is_submodule: submodule.first() == Some(&b'S'),
        similarity: None,
    })
}

fn change(letter: u8) -> u8 {
    if b"MTADRCU".contains(&letter) {
        letter
    } else {
        b'.'
    }
}

/// `? <path>` or `! <path>`.
fn untracked(kind: StatusKind, record: &[u8]) -> Option<StatusEntry<'_>> {
    let path = record.get(2..).filter(|path| !path.is_empty())?;
    Some(StatusEntry {
        kind,
        path,
        original_path: None,
        index: b'.',
        worktree: b'.',
        is_submodule: false,
        similarity: None,
    })
}
