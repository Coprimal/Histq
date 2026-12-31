//! The refs, the moves of HEAD, the stashes and the worktrees of a repository.

use crate::base::ids::Oid;
use crate::base::paths::PathRules;
use crate::process::{CancelToken, GitCommand, GitError, run_together};
use crate::read::parse::{integer, only_line, split_once, time, words};

// MARK: - Refs

/// A ref name has no control character. `*objectname` and `*objecttype` are what an annotated tag points to, empty for
/// all else; the date is empty for an annotated tag.
const REF_ARGUMENTS: [&str; 5] = [
    "for-each-ref",
    "--format=%(refname)%1f%(objectname)%1f%(objecttype)%1f%(*objectname)%1f%(*objecttype)%1f\
     %(upstream:short)%1f%(upstream:track,nobracket)%1f%(symref)%1f%(committerdate:unix)",
    "refs/heads",
    "refs/remotes",
    "refs/tags",
];

/// What git wrote for `parse_refs`.
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct RefsOutput {
    pub refs: Vec<u8>,
    /// The full name of HEAD's branch, empty for a detached HEAD.
    pub head_ref: Vec<u8>,
    /// Empty on a branch without a commit.
    pub head_commit: Vec<u8>,
}

/// Every list is in the order of the full names.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Refs<'a> {
    pub head: Head<'a>,
    pub local_branches: Vec<LocalBranch<'a>>,
    /// Without those that point to another ref, such as `origin/HEAD`.
    pub remote_branches: Vec<RemoteBranch<'a>>,
    pub tags: Vec<Tag<'a>>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Head<'a> {
    Branch {
        name: &'a [u8],
        commit: &'a [u8],
    },
    Detached {
        commit: &'a [u8],
    },
    /// On a branch without a commit.
    Unborn {
        name: &'a [u8],
    },
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct LocalBranch<'a> {
    /// `refs/heads/main`; its short name is what follows `refs/heads/`, and so on for the other kinds.
    pub ref_name: &'a [u8],
    pub name: &'a [u8],
    pub commit: &'a [u8],
    /// The short name, such as `origin/main`.
    pub upstream: Option<&'a [u8]>,
    pub ahead: i64,
    pub behind: i64,
    /// There is an upstream in the config, but its ref is gone.
    pub is_upstream_gone: bool,
    /// HEAD of the worktree that was read is on it.
    pub is_head: bool,
    /// The committer date of its commit, Unix seconds.
    pub tip_time: Option<i64>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RemoteBranch<'a> {
    pub ref_name: &'a [u8],
    /// `origin/main`.
    pub name: &'a [u8],
    /// The name up to its first `/`, also for a remote that has one in its own name.
    pub remote: &'a [u8],
    pub commit: &'a [u8],
    /// As for a local branch.
    pub tip_time: Option<i64>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Tag<'a> {
    pub ref_name: &'a [u8],
    pub name: &'a [u8],
    /// What the ref points to: the tag object of an annotated tag.
    pub target: &'a [u8],
    pub is_annotated: bool,
    /// `None` for the tag of a tree or a blob.
    pub commit: Option<&'a [u8]>,
}

/// Runs three gits at once, each one from `git`.
pub fn read_refs(
    mut git: impl FnMut() -> GitCommand,
    cancel: &CancelToken,
) -> Result<RefsOutput, GitError> {
    // Git says 1 when HEAD is on no branch, or its branch has no commit.
    let mut head = || {
        let mut git = git();
        git.allowed_exit_codes = vec![0, 1];
        git
    };
    let (symbolic, verified) = (head(), head());
    let refs = git();
    let (refs, head_ref, head_commit) = run_together(
        cancel,
        |cancel| super::run(refs, &REF_ARGUMENTS, cancel),
        |cancel| super::run(symbolic, &["symbolic-ref", "-q", "HEAD"], cancel),
        |cancel| super::run(verified, &["rev-parse", "-q", "--verify", "HEAD"], cancel),
    )?;
    Ok(RefsOutput {
        refs,
        head_ref,
        head_commit,
    })
}

/// A line without the first eight fields is left out.
pub fn parse_refs(output: &RefsOutput) -> Refs<'_> {
    let head_ref = only_line(&output.head_ref);
    let commit = only_line(&output.head_commit);
    let head = match head_ref.strip_prefix(b"refs/heads/") {
        Some(name) if commit.is_empty() => Head::Unborn { name },
        Some(name) => Head::Branch { name, commit },
        None => Head::Detached { commit },
    };
    let mut refs = Refs {
        head,
        local_branches: Vec::new(),
        remote_branches: Vec::new(),
        tags: Vec::new(),
    };
    for line in words(&output.refs, b'\n') {
        let fields: Vec<_> = line.split(|&byte| byte == 0x1f).collect();
        let [
            ref_name,
            object,
            kind,
            peeled,
            peeled_kind,
            upstream,
            track,
            symref,
            ref rest @ ..,
        ] = fields[..]
        else {
            continue;
        };
        let tip_time = rest.first().and_then(|date| time(date));
        if let Some(name) = ref_name.strip_prefix(b"refs/heads/") {
            let (ahead, behind) = parse_track(track);
            refs.local_branches.push(LocalBranch {
                ref_name,
                name,
                commit: object,
                upstream: (!upstream.is_empty()).then_some(upstream),
                ahead,
                behind,
                is_upstream_gone: track == b"gone",
                is_head: ref_name == head_ref,
                tip_time,
            });
        } else if let Some(name) = ref_name.strip_prefix(b"refs/remotes/") {
            if symref.is_empty() {
                refs.remote_branches.push(RemoteBranch {
                    ref_name,
                    name,
                    remote: words(name, b'/').next().unwrap_or(name),
                    commit: object,
                    tip_time,
                });
            }
        } else if let Some(name) = ref_name.strip_prefix(b"refs/tags/") {
            let is_annotated = kind == b"tag";
            let (commit, kind) = if is_annotated {
                (peeled, peeled_kind)
            } else {
                (object, kind)
            };
            refs.tags.push(Tag {
                ref_name,
                name,
                target: object,
                is_annotated,
                commit: (kind == b"commit").then_some(commit),
            });
        }
    }
    refs
}

/// How far a branch is ahead and behind, from `ahead 1, behind 2`, one of the two, `gone` or nothing.
fn parse_track(track: &[u8]) -> (i64, i64) {
    let (mut ahead, mut behind) = (0, 0);
    for part in words(track, b',') {
        let part: Vec<_> = words(part, b' ').collect();
        let [side, count] = part[..] else {
            continue;
        };
        match (side, integer(count)) {
            (b"ahead", Some(count)) => ahead = count,
            (b"behind", Some(count)) => behind = count,
            _ => {}
        }
    }
    (ahead, behind)
}

// MARK: - Reflog

/// With `--date=unix` the selector has the time of the entry in place of its number: `HEAD@{1767301200}`.
const REFLOG_ARGUMENTS: [&str; 9] = [
    "log",
    "-g",
    "-z",
    "--no-show-signature",
    "--date=unix",
    "--format=%H%x1f%gd%x1f%gs",
    "--end-of-options",
    "HEAD",
    "--",
];

/// A move of HEAD.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ReflogEntry<'a> {
    /// `n` of `HEAD@{n}`.
    pub index: usize,
    /// Where HEAD went.
    pub hash: &'a [u8],
    /// What moved it, such as `commit (amend)`; empty when the entry does not start with `<action>: `.
    pub action: &'a [u8],
    pub message: &'a [u8],
    /// Unix seconds.
    pub time: i64,
}

/// Runs `git log -g HEAD`, for `parse_reflog`.
pub fn read_reflog(git: GitCommand, cancel: &CancelToken) -> Result<Vec<u8>, GitError> {
    super::run(git, &REFLOG_ARGUMENTS, cancel)
}

/// The moves of HEAD, newest first. A record without a hash or a time is left out, but still counts as an index.
pub fn parse_reflog(output: &[u8]) -> Vec<ReflogEntry<'_>> {
    let records = words(output, 0).enumerate();
    let entries = records.filter_map(|(index, record)| {
        let (hash, rest) = split_once(record, 0x1f)?;
        Oid::from_hex(hash)?;
        let (selector, subject) = split_once(rest, 0x1f)?;
        let selector = selector.strip_suffix(b"}")?;
        let open = selector.iter().rposition(|&byte| byte == b'{')?;
        let time = time(&selector[open + 1..])?;
        let colon = subject.windows(2).position(|bytes| bytes == b": ");
        let (action, message) = match colon {
            Some(at) => (&subject[..at], &subject[at + 2..]),
            None => (&subject[..0], subject),
        };
        Some(ReflogEntry {
            index,
            hash,
            action,
            message,
            time,
        })
    });
    entries.collect()
}

// MARK: - Stashes

/// Works without stashes too.
const STASH_ARGUMENTS: [&str; 4] = [
    "stash",
    "list",
    "--no-show-signature",
    "--format=%H%x1f%P%x1f%ct%x1f%gs",
];

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Stash<'a> {
    pub hash: &'a [u8],
    /// The commit it was made on.
    pub base: &'a [u8],
    /// The commit of the index and, for `stash -u`, that of the untracked files.
    pub other_parents: Vec<&'a [u8]>,
    /// Such as `On main: tweaks`.
    pub message: &'a [u8],
    /// Unix seconds.
    pub time: i64,
}

/// Runs `git stash list`, for `parse_stashes`.
pub fn read_stashes(git: GitCommand, cancel: &CancelToken) -> Result<Vec<u8>, GitError> {
    super::run(git, &STASH_ARGUMENTS, cancel)
}

/// The place in the list is `n` of `stash@{n}`. A line without a hash or a parent is left out.
pub fn parse_stashes(output: &[u8]) -> Vec<Stash<'_>> {
    let stashes = words(output, b'\n').filter_map(|line| {
        let (hash, rest) = split_once(line, 0x1f)?;
        Oid::from_hex(hash)?;
        let (parents, rest) = split_once(rest, 0x1f)?;
        let (date, message) = split_once(rest, 0x1f)?;
        let mut parents = words(parents, b' ');
        Some(Stash {
            hash,
            base: parents.next()?,
            other_parents: parents.collect(),
            message,
            time: time(date).unwrap_or(0),
        })
    });
    stashes.collect()
}

// MARK: - Worktrees

pub(crate) const WORKTREE_ARGUMENTS: [&str; 4] = ["worktree", "list", "--porcelain", "-z"];

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct Worktrees<'a> {
    pub list: Vec<Worktree<'a>>,
    /// How many are not in the list because of their path.
    pub refused: usize,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Worktree<'a> {
    /// As git writes it, `C:/Users/...` on Windows.
    pub path: &'a [u8],
    /// `None` for a bare repository and on a branch without a commit.
    pub head: Option<&'a [u8]>,
    /// The full name; `None` for a detached HEAD.
    pub branch: Option<&'a [u8]>,
    pub is_detached: bool,
    pub is_bare: bool,
    /// Empty when it is locked without a reason.
    pub lock_reason: Option<&'a [u8]>,
    /// Why git could prune it, such as a folder that is gone.
    pub prunable_reason: Option<&'a [u8]>,
    /// Git lists the main one first; one that is refused was still the first.
    pub is_main: bool,
}

/// Runs `git worktree list`, for `parse_worktrees`.
pub fn read_worktrees(git: GitCommand, cancel: &CancelToken) -> Result<Vec<u8>, GitError> {
    super::run(git, &WORKTREE_ARGUMENTS, cancel)
}

/// With `refuse`, a worktree whose path is not absolute by these rules, or is a network or device path, is only counted:
/// the entries of a repository can name any path, and to look at a share already tells its server who the user is.
pub fn parse_worktrees(output: &[u8], refuse: Option<PathRules>) -> Worktrees<'_> {
    let mut worktrees = Worktrees::default();
    let mut attributes = Vec::new();
    // Each attribute ends with a NUL, and an empty one ends a worktree. The last one may lack it.
    for attribute in output.split(|&byte| byte == 0).chain([&b""[..]]) {
        if !attribute.is_empty() {
            attributes.push(attribute);
            continue;
        }
        let is_first = worktrees.list.is_empty() && worktrees.refused == 0;
        if let Some(worktree) = worktree(&attributes, is_first) {
            if refuse.is_none_or(|rules| is_local(worktree.path, rules)) {
                worktrees.list.push(worktree);
            } else {
                worktrees.refused += 1;
            }
        }
        attributes.clear();
    }
    worktrees
}

/// `None` without a path.
fn worktree<'a>(attributes: &[&'a [u8]], is_main: bool) -> Option<Worktree<'a>> {
    let mut path = None;
    let mut worktree = Worktree {
        path: b"",
        head: None,
        branch: None,
        is_detached: false,
        is_bare: false,
        lock_reason: None,
        prunable_reason: None,
        is_main,
    };
    for &attribute in attributes {
        let (key, value) = split_once(attribute, b' ').unwrap_or((attribute, b""));
        match key {
            b"worktree" => path = Some(value),
            b"HEAD" => {
                let has_commit = value.iter().any(|&digit| digit != b'0');
                worktree.head = has_commit.then_some(value);
            }
            b"branch" => worktree.branch = Some(value),
            b"detached" => worktree.is_detached = true,
            b"bare" => worktree.is_bare = true,
            b"locked" => worktree.lock_reason = Some(value),
            b"prunable" => worktree.prunable_reason = Some(value),
            _ => {}
        }
    }
    path.map(|path| Worktree { path, ..worktree })
}

/// An absolute path; on Windows one with a drive, which leaves out `\\server\share`, `\\?\` and `\??\`.
fn is_local(path: &[u8], rules: PathRules) -> bool {
    match rules {
        PathRules::Posix | PathRules::MacOs => path.starts_with(b"/"),
        PathRules::Windows => {
            matches!(path, [drive, b':', b'/' | b'\\', ..] if drive.is_ascii_alphabetic())
        }
    }
}
