//! What a repository is in the middle of, from the files that git keeps in its folder: a stopped merge, rebase,
//! cherry-pick, revert or `git am`, the paths in conflict, and what the two sides of a conflict are called.

use std::collections::HashSet;
use std::fs;
use std::io::Read;
use std::path::Path;

use serde::{Deserialize, Serialize};

use super::guards::{listed_path, local_path};
use super::{MALFORMED, OpsError, command, run, run_allowing, without_fsmonitor};
use crate::base::ids::is_object_id;
use crate::base::paths::{PathRules, is_unc_or_device};
use crate::git_env::listings::{Gits, lines};

/// Those in the folder of a worktree that say an operation is in progress. Without any of them there is none.
pub const MARKERS: [&str; 5] = [
    "MERGE_HEAD",
    "rebase-merge",
    "rebase-apply",
    "CHERRY_PICK_HEAD",
    "REVERT_HEAD",
];
/// How much of such a file is read for its first line.
const MAX_LINE: u64 = 64 << 10;

#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum Operation {
    Merge,
    Rebase,
    CherryPick,
    Revert,
    Am,
}

impl Operation {
    /// As the undo journal has it.
    pub fn name(self) -> &'static str {
        match self {
            Self::Merge => "merge",
            Self::Rebase => "rebase",
            Self::CherryPick => "cherryPick",
            Self::Revert => "revert",
            Self::Am => "am",
        }
    }
}

/// Untrusted texts: names of refs and subjects of commits.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Labels {
    /// Of stage 2 of the index. In a rebase that is what the commits are put on, not the branch they come from.
    pub a: String,
    /// Of stage 3.
    pub b: String,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct RepoState {
    pub operation: Option<Operation>,
    /// From the top of the worktree, in the order of the index, with U+FFFD for what is not UTF-8. A stash can leave
    /// some without an operation.
    pub conflicted_paths: Vec<String>,
    pub labels: Option<Labels>,
}

/// The state of the worktree that has `folder`, where `gits` run. The conflicted paths and the labels take gits of
/// their own, and stay empty without them.
pub fn read(
    gits: &mut Gits,
    folder: &str,
    with_conflicts: bool,
    with_labels: bool,
) -> Result<RepoState, OpsError> {
    let markers = Markers::read(gits, folder)?;
    let operation = markers.operation();
    let conflicted_paths = if with_conflicts {
        conflicts(gits)?
    } else {
        Vec::new()
    };
    let labels = with_labels.then(|| markers.labels(operation, gits));
    Ok(RepoState {
        operation,
        conflicted_paths,
        labels: labels.transpose()?,
    })
}

/// The operation in progress alone, with one git.
pub fn operation(gits: &mut Gits, folder: &str) -> Result<Option<Operation>, OpsError> {
    Ok(Markers::read(gits, folder)?.operation())
}

/// Where the files `names` of the worktree's git folder are.
pub fn git_paths(gits: &mut Gits, folder: &str, names: &[&str]) -> Result<Vec<String>, OpsError> {
    let mut args = vec!["rev-parse", "--path-format=absolute"];
    args.extend(names.iter().flat_map(|name| ["--git-path", name]));
    let output = run(gits, &args)?;
    let paths = lines(&output)?.into_iter();
    let paths = paths.map(|path| local_git_path(&listed_path(path)?, folder));
    let paths = paths.collect::<Result<Vec<_>, _>>()?;
    // A path with a line feed gives more.
    if paths.len() != names.len() {
        return Err(MALFORMED);
    }
    Ok(paths)
}

/// The `path` in the worktree's git folder, which git printed for `folder`, to open it.
pub(super) fn local_git_path(path: &str, folder: &str) -> Result<String, OpsError> {
    if let Some(path) = local_path(path, folder) {
        return Ok(path);
    }
    let is_on_server = cfg!(windows) && is_unc_or_device(path, PathRules::Windows);
    Err(if is_on_server {
        OpsError::GitDirOnShare(path.into())
    } else {
        MALFORMED
    })
}

/// The first line of a file with something in it, without the white space around it. `None` when it cannot be read.
pub(super) fn first_line(file: impl AsRef<Path>) -> Option<String> {
    let mut text = Vec::new();
    let file = fs::File::open(file).ok()?;
    file.take(MAX_LINE).read_to_end(&mut text).ok()?;
    let mut lines = text.split(|&byte| byte == b'\n');
    let line = lines.find(|line| !line.is_empty())?;
    trimmed(line)
}

fn trimmed(text: &[u8]) -> Option<String> {
    let text = String::from_utf8_lossy(text);
    let text = text.trim();
    (!text.is_empty()).then(|| text.into())
}

/// The conflicted paths alone, as in `RepoState`.
pub(super) fn conflicts(gits: &mut Gits) -> Result<Vec<String>, OpsError> {
    // `:/` is the whole worktree, also in a folder of it.
    let args = ["ls-files", "-u", "-z", "--full-name", "--", ":/"];
    let mut git = command(gits, &args, &[0]);
    without_fsmonitor(&mut git);
    Ok(conflicted_paths(&git.run(gits.cancel)?.stdout))
}

/// Each path of `<mode> <object> <stage>\t<path>` records once.
fn conflicted_paths(listing: &[u8]) -> Vec<String> {
    let mut seen = HashSet::new();
    let records = listing.split(|&byte| byte == 0);
    let paths = records.filter_map(|record| {
        let tab = record.iter().position(|&byte| byte == b'\t')?;
        Some(&record[tab + 1..])
    });
    let paths = paths.filter(|path| seen.insert(*path));
    paths
        .map(|path| String::from_utf8_lossy(path).into())
        .collect()
}

/// Where the files are that tell of an operation.
struct Markers {
    merge_head: String,
    rebase_merge: String,
    rebase_apply: String,
    cherry_pick_head: String,
    revert_head: String,
}

impl Markers {
    fn read(gits: &mut Gits, folder: &str) -> Result<Self, OpsError> {
        let paths = git_paths(gits, folder, &MARKERS)?;
        let paths: [String; 5] = paths.try_into().map_err(|_| MALFORMED)?;
        let [
            merge_head,
            rebase_merge,
            rebase_apply,
            cherry_pick_head,
            revert_head,
        ] = paths;
        Ok(Self {
            merge_head,
            rebase_merge,
            rebase_apply,
            cherry_pick_head,
            revert_head,
        })
    }

    /// A rebase comes first: it can leave the heads of the others beside its folder.
    fn operation(&self) -> Option<Operation> {
        if self.rebase_folder().is_some() {
            Some(Operation::Rebase)
        } else if self.is_am() {
            Some(Operation::Am)
        } else if first_line(&self.merge_head).is_some() {
            Some(Operation::Merge)
        } else if first_line(&self.cherry_pick_head).is_some() {
            Some(Operation::CherryPick)
        } else if first_line(&self.revert_head).is_some() {
            Some(Operation::Revert)
        } else {
            None
        }
    }

    fn is_am(&self) -> bool {
        Path::new(&self.rebase_apply).join("applying").exists()
    }

    fn rebase_folder(&self) -> Option<&Path> {
        let (merge, apply) = (Path::new(&self.rebase_merge), Path::new(&self.rebase_apply));
        if merge.exists() {
            return Some(merge);
        }
        (apply.exists() && !self.is_am()).then_some(apply)
    }

    fn labels(&self, operation: Option<Operation>, gits: &mut Gits) -> Result<Labels, OpsError> {
        if operation == Some(Operation::Rebase) {
            // It may just have ended.
            let folder = self.rebase_folder();
            let onto = folder.and_then(|folder| first_line(folder.join("onto")));
            let replayed = folder.and_then(|folder| {
                first_line(folder.join("stopped-sha"))
                    .or_else(|| first_line(folder.with_file_name("REBASE_HEAD")))
            });
            let a = ref_label(gits, onto)?.unwrap_or_else(|| "upstream".into());
            let b = commit_label(gits, replayed, "%h %s")?;
            let b = b.unwrap_or_else(|| "commit being replayed".into());
            return Ok(Labels { a, b });
        }
        let commit = |gits: &mut Gits, head: &str| commit_label(gits, first_line(head), "%h %s");
        let a = head_label(gits)?;
        let b = match operation {
            Some(Operation::Merge) => ref_label(gits, first_line(&self.merge_head))?
                .unwrap_or_else(|| "MERGE_HEAD".into()),
            Some(Operation::CherryPick) => {
                commit(gits, &self.cherry_pick_head)?.unwrap_or_else(|| "CHERRY_PICK_HEAD".into())
            }
            Some(Operation::Revert) => commit(gits, &self.revert_head)?
                .map_or_else(|| "REVERT_HEAD".into(), |label| format!("Revert {label}")),
            Some(Operation::Am) => self.am_label(),
            Some(Operation::Rebase) | None => "Incoming".into(),
        };
        Ok(Labels { a, b })
    }

    /// `Patch 2/5: Fix login`, with what of it is known.
    fn am_label(&self) -> String {
        let line = |name| first_line(Path::new(&self.rebase_apply).join(name));
        let mut label = "Patch".to_owned();
        if let (Some(next), Some(last)) = (line("next"), line("last")) {
            label += &format!(" {next}/{last}");
        }
        if let Some(subject) = line("final-commit") {
            label += &format!(": {subject}");
        }
        label
    }
}

/// The current branch, or the short hash of a HEAD without one.
fn head_label(gits: &mut Gits) -> Result<String, OpsError> {
    let branch = ["symbolic-ref", "-q", "--short", "HEAD"];
    if let Some(name) = trimmed(&run_allowing(gits, &branch, &[0, 1])?) {
        return Ok(name);
    }
    let hash = ["rev-parse", "-q", "--short", "--verify", "HEAD"];
    let hash = run_allowing(gits, &hash, &[0, 1])?;
    Ok(trimmed(&hash).unwrap_or_else(|| "HEAD".into()))
}

/// A branch on the commit `hash`, else a remote one, else a tag, else its short hash. `None` when it is no hash.
fn ref_label(gits: &mut Gits, hash: Option<String>) -> Result<Option<String>, OpsError> {
    let Some(hash) = hash.filter(|hash| is_object_id(hash)) else {
        return Ok(None);
    };
    const KINDS: [&str; 3] = ["refs/heads/", "refs/remotes/", "refs/tags/"];
    let args = ["for-each-ref", "--points-at", &hash, "--format=%(refname)"];
    let refs = run(gits, &[&args[..], &KINDS].concat())?;
    let refs = String::from_utf8_lossy(&refs);
    for kind in KINDS {
        let mut names = refs.lines().filter_map(|name| name.strip_prefix(kind));
        // The HEAD of a remote is no branch of it.
        let name = names.find(|name| kind != "refs/remotes/" || !name.ends_with("/HEAD"));
        if let Some(name) = name {
            return Ok(Some(name.into()));
        }
    }
    commit_label(gits, Some(hash), "%h")
}

/// The commit `hash` in a `format` of git, or its first digits when git does not have it. `None` when it is no hash.
fn commit_label(
    gits: &mut Gits,
    hash: Option<String>,
    format: &str,
) -> Result<Option<String>, OpsError> {
    let Some(hash) = hash.filter(|hash| is_object_id(hash)) else {
        return Ok(None);
    };
    let format = format!("--format={format}");
    let args = [
        "log",
        "-1",
        "--no-walk",
        // Else a repository can name a program that checks signatures.
        "--no-show-signature",
        &format,
        "--end-of-options",
        &hash,
    ];
    let output = command(gits, &args, &[0, 128]).run(gits.cancel)?;
    if output.exit_code != 0 {
        return Ok(Some(hash.get(..7).unwrap_or(&hash).into()));
    }
    Ok(trimmed(&output.stdout))
}
