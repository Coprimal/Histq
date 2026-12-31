//! Patch files: writes commits and changes into one, and says what one would do.
//!
//! The folder of each git is the root of the worktree: from below, `git apply` leaves out the paths outside of its
//! folder without a word. A patch that is read goes to git only as its stdin, and never with an option that lets it
//! write elsewhere.

use std::collections::HashMap;

use serde::{Deserialize, Serialize};

use super::{FORMAT, NO_DIRTY_SUBMODULES, command, commit_or_empty_tree, quoting};
use crate::base::ids::is_object_id;
use crate::git_env::cache::is_variable;
use crate::git_env::guard::add_config;
use crate::git_env::listings::{Gits, ListingError, NO_MATCH, records};
use crate::process::{CancelToken, FailureClass, GitCommand, GitError, GitOutput};
use crate::repo_paths::LinkGuard;

/// Of a patch to read. A host looks at the size of a file before it reads it.
pub const MAX_BYTES: usize = 20 << 20;

/// What the user's `format.*` could change. A cover letter counts as a mail, at which `git am` stops, and git finds no
/// base without an upstream.
const MAIL: [&str; 6] = [
    "--no-cover-letter",
    "--no-base",
    "--no-signoff",
    "--no-thread",
    "--no-attach",
    "--no-signature",
];

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum PatchFileError {
    /// Larger than `MAX_BYTES`.
    TooLarge,
    /// It has a zero byte.
    NotText,
    NoDiff,
    /// There is no change, or only merges, which git leaves out.
    NothingToExport,
    /// The place of a commit whose hash is none.
    InvalidObjectId {
        index: usize,
    },
    /// The merge drivers of the config are not known, so no preview may merge.
    MergeDrivers(ListingError),
    Git(GitError),
}

impl From<GitError> for PatchFileError {
    fn from(error: GitError) -> Self {
        Self::Git(error)
    }
}

// MARK: - Patches to read

/// Whether `patch` can be a patch, and whether it lacks its last line feed, without which git takes it for a broken
/// one.
pub fn validate(patch: &[u8]) -> Result<bool, PatchFileError> {
    if patch.len() > MAX_BYTES {
        return Err(PatchFileError::TooLarge);
    }
    if patch.contains(&0) {
        return Err(PatchFileError::NotText);
    }
    let mut previous: &[u8] = b"";
    let has_diff = lines(patch).any(|line| {
        let is_pair = line.starts_with(b"+++ ") && previous.starts_with(b"--- ");
        previous = line;
        is_pair || line.starts_with(b"diff --git ")
    });
    if !has_diff {
        return Err(PatchFileError::NoDiff);
    }
    Ok(!patch.ends_with(b"\n"))
}

fn lines(patch: &[u8]) -> impl Iterator<Item = &[u8]> {
    patch.split(|&byte| byte == b'\n')
}

/// `From <hash> `, with which each mail of `git format-patch` starts.
fn is_mail_start(line: &[u8]) -> bool {
    let Some(rest) = line.strip_prefix(b"From ") else {
        return false;
    };
    let is_digit = |byte: &&u8| matches!(byte, b'0'..=b'9' | b'a'..=b'f');
    let digits = rest.iter().take_while(is_digit).count();
    (40..=64).contains(&digits) && rest.get(digits) == Some(&b' ')
}

/// What `git am` would see in a text, which may be anything.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
pub struct Mails {
    /// It can also be applied as commits.
    pub is_mailbox: bool,
    pub mail_count: usize,
}

pub fn mails(patch: &[u8]) -> Mails {
    Mails {
        is_mailbox: lines(patch).next().is_some_and(is_mail_start),
        mail_count: lines(patch).filter(|line| is_mail_start(line)).count(),
    }
}

/// What a patch would do to the worktree.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Preview {
    /// In the order of the patch, each path once.
    pub files: Vec<PatchedFile>,
    pub verdict: Verdict,
    #[serde(flatten)]
    pub mails: Mails,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct PatchedFile {
    /// The new one of a rename. U+FFFD stands for what is not UTF-8.
    pub path: String,
    pub additions: i32,
    pub deletions: i32,
    pub is_binary: bool,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Verdict {
    Clean,
    /// Only with a three-way merge, which may leave conflicts.
    ThreeWay,
    /// Why not, in git's words.
    Fails(String),
}

/// Asks git about a patch, which must have its last line feed. With `links` every path of the patch is checked first:
/// git looks whether a file is there before it refuses a path that leaves the worktree, and on Windows a look at one on
/// a server sends the user's credentials there.
pub fn preview(
    new_git: &mut dyn FnMut() -> GitCommand,
    patch: &[u8],
    links: Option<LinkGuard<'_>>,
    cancel: &CancelToken,
) -> Result<Preview, PatchFileError> {
    validate(patch)?;
    let run = |mut git: GitCommand| {
        git.stdin = Some(patch.into());
        git.run(cancel)
    };
    let numstat = listing(new_git, patch, &[], false, cancel)?.stdout;
    if let Some(mut links) = links {
        let old = listing(new_git, patch, &[], true, cancel)?.stdout;
        let mut paths = [&numstat, &old]
            .into_iter()
            .flat_map(|listing| patched_paths(listing));
        if let Some((_, _, path)) = paths.find(|(_, _, path)| match str::from_utf8(path) {
            Ok(path) => links.is_below_link(path),
            Err(_) => true,
        }) {
            let path = quoting::quoted(path, b"");
            let reason = format!("error: invalid path '{}'", String::from_utf8_lossy(&path));
            return Ok(Preview {
                files: patched_files(&numstat),
                verdict: Verdict::Fails(reason),
                mails: mails(patch),
            });
        }
    }
    // Without `--whitespace` a repository with `apply.whitespace` would get another answer than from the real apply.
    let check = ["apply", "--check", "--whitespace=nowarn", "--3way"];
    let plain = run(command(new_git, &check[..3], &[0, 1]))?;
    let verdict = if plain.exit_code == 0 {
        Verdict::Clean
    } else {
        let gits = &mut Gits {
            new: new_git,
            cancel,
        };
        let mut reason = plain.stderr_tail;
        let mut merges = false;
        if let Some(config) = merge_drivers_off(gits)? {
            let mut git = command(new_git, &check, &[0, 1]);
            add_config(&mut git.env, &config);
            let three_way = run(git)?;
            // It also passes where the real one leaves conflicts, so it never says that a patch is clean.
            merges = three_way.exit_code == 0;
            // The three-way check often complains about a missing blob before it comes to the reason.
            if reason.trim().is_empty() {
                reason = three_way.stderr_tail;
            }
        }
        match merges {
            true => Verdict::ThreeWay,
            false => Verdict::Fails(reason.trim().into()),
        }
    };
    Ok(Preview {
        files: patched_files(&numstat),
        verdict,
        mails: mails(patch),
    })
}

/// All paths of a patch, which may be anything, each with a zero byte behind it: the new one of each file, then the old
/// ones, the last file first. Git looks at none of them. `options` are those of `git apply` that lead the patch to other
/// places. Never give it `--reject`, with which git would apply the patch.
pub fn paths(
    new_git: &mut dyn FnMut() -> GitCommand,
    patch: &[u8],
    options: &[String],
    cancel: &CancelToken,
) -> Result<Vec<u8>, GitError> {
    let mut paths = Vec::new();
    for is_reversed in [false, true] {
        let numstat = listing(new_git, patch, options, is_reversed, cancel)?.stdout;
        for (_, _, path) in patched_paths(&numstat) {
            paths.extend_from_slice(path);
            paths.push(0);
        }
    }
    Ok(paths)
}

/// `git apply --numstat -z`, which names the new path of each file, and reversed the old one.
///
/// In a repository git opens the `.gitattributes` in each folder of these paths, wherever they lead, so this git gets a
/// `GIT_DIR` where nothing can be, because the program is a file. It must also call itself bare, or it still opens them
/// for a user whose own config says `core.bare=false`. The guard refuses every `GIT_DIR`, but a git without a
/// repository has nothing to check.
pub fn listing(
    new_git: &mut dyn FnMut() -> GitCommand,
    patch: &[u8],
    options: &[String],
    is_reversed: bool,
    cancel: &CancelToken,
) -> Result<GitOutput, GitError> {
    let args = ["-c", "core.bare=true", "apply", "--numstat", "-z", "-R"];
    let args = if is_reversed { &args[..] } else { &args[..5] };
    let mut git = command(new_git, args, &[0]);
    git.args.extend(options.iter().map(Into::into));
    let nowhere = git.program.join("none");
    git.env.retain(|(name, _)| !is_variable(name, "GIT_DIR"));
    git.env.push(("GIT_DIR".into(), nowhere.into()));
    git.guard = None;
    git.stdin = Some(patch.into());
    git.run(cancel)
}

/// Config with which each merge driver of the repository only says that there is a conflict: `git apply --3way` runs
/// them even with `--check`. `None` when a name is not UTF-8, since then no variable can turn that driver off.
fn merge_drivers_off(gits: &mut Gits) -> Result<Option<Vec<(String, String)>>, PatchFileError> {
    let args = ["config", "-z", "--name-only", "--get-regexp", r"^merge\."];
    let output = gits.run_allowing(&args, &NO_MATCH);
    let output = output.map_err(PatchFileError::MergeDrivers)?;
    let keys = records(&output).map_err(PatchFileError::MergeDrivers)?;
    let drivers = keys.into_iter().filter(|key| key.ends_with(b".driver"));
    let off = drivers.map(|key| Some((String::from_utf8(key.into()).ok()?, "exit 1".into())));
    Ok(off.collect())
}

/// Reads `git apply --numstat -z`: `<added>\t<deleted>\t<path>`, with the new path of a rename. A file of several mails
/// comes several times.
fn patched_paths(numstat: &[u8]) -> impl Iterator<Item = (&[u8], &[u8], &[u8])> {
    numstat.split(|&byte| byte == 0).filter_map(|record| {
        let mut fields = record.splitn(3, |&byte| byte == b'\t');
        Some((fields.next()?, fields.next()?, fields.next()?))
    })
}

/// Each path once, with the sum.
fn patched_files(numstat: &[u8]) -> Vec<PatchedFile> {
    let mut files: Vec<PatchedFile> = Vec::new();
    let mut places = HashMap::new();
    for (added, deleted, path) in patched_paths(numstat) {
        let path = String::from_utf8_lossy(path).into_owned();
        let (added, deleted) = (count(added), count(deleted));
        let place = *places.entry(path.clone()).or_insert(files.len());
        if place == files.len() {
            files.push(PatchedFile {
                path,
                additions: 0,
                deletions: 0,
                is_binary: false,
            });
        }
        let file = &mut files[place];
        file.additions = file.additions.saturating_add(added.unwrap_or(0));
        file.deletions = file.deletions.saturating_add(deleted.unwrap_or(0));
        file.is_binary |= added.is_none() || deleted.is_none();
    }
    files
}

/// `None` for the `-` of a binary file.
fn count(digits: &[u8]) -> Option<i32> {
    if !digits.iter().all(u8::is_ascii_digit) {
        return None;
    }
    str::from_utf8(digits).ok()?.parse().ok()
}

// MARK: - Patches to write

/// Which changes of the worktree go into a patch.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Part {
    /// With the untracked files.
    Unstaged,
    Staged,
    /// Both of these.
    All,
}

/// Where the change of one file comes from.
#[derive(Clone, Debug, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum FileSource {
    Unstaged,
    Staged,
    Untracked,
    /// As a mail with the message of the commit.
    Commit(String),
}

/// The commits as mails for `git am`, the oldest first. They are given in the order of the log, the newest first, and
/// need not follow each other.
pub fn commits(
    new_git: &mut dyn FnMut() -> GitCommand,
    hashes: &[String],
    cancel: &CancelToken,
) -> Result<Vec<u8>, PatchFileError> {
    if let Some(index) = hashes.iter().position(|hash| !is_object_id(hash)) {
        return Err(PatchFileError::InvalidObjectId { index });
    }
    // One commit without `-1` would be all from there to `HEAD`.
    let which = match hashes {
        [] => return Err(PatchFileError::NothingToExport),
        [_] => "-1",
        _ => "--no-walk=unsorted",
    };
    let mut args = vec!["format-patch", "--stdout", "--binary"];
    args.extend(MAIL.iter().chain(&FORMAT));
    args.extend([which, "--end-of-options"]);
    args.extend(hashes.iter().map(String::as_str));
    export(new_git, &args, cancel)
}

/// The changes of the worktree. `untracked` are the paths of files that go in as new ones, but for `Part::Staged`.
pub fn working_tree(
    new_git: &mut dyn FnMut() -> GitCommand,
    part: Part,
    untracked: &[String],
    cancel: &CancelToken,
) -> Result<Vec<u8>, PatchFileError> {
    let head;
    let mut args = diff_arguments();
    match part {
        Part::Unstaged => {}
        Part::Staged => args.push("--cached"),
        Part::All => {
            head = commit_or_empty_tree(new_git, "HEAD^{commit}", cancel)?;
            args.extend(["--end-of-options", &head]);
        }
    }
    args.push("--");
    let mut patch = command(new_git, &args, &[0]).run(cancel)?.stdout;
    if part != Part::Staged {
        for path in untracked {
            patch.append(&mut new_file(new_git, path, cancel)?);
        }
    }
    not_empty(patch)
}

/// The change of one file. `original_path` is its old path when it was renamed.
pub fn file(
    new_git: &mut dyn FnMut() -> GitCommand,
    path: &str,
    original_path: Option<&str>,
    source: &FileSource,
    cancel: &CancelToken,
) -> Result<Vec<u8>, PatchFileError> {
    let mut args = match source {
        FileSource::Untracked => return new_file(new_git, path, cancel),
        FileSource::Unstaged | FileSource::Staged => diff_arguments(),
        FileSource::Commit(hash) => {
            if !is_object_id(hash) {
                return Err(PatchFileError::InvalidObjectId { index: 0 });
            }
            // With a path, `-1` alone goes back to the last commit that changed it.
            let mut args = vec!["--literal-pathspecs", "format-patch", "-1", "--no-walk"];
            args.extend(["--stdout", "--binary"]);
            args.extend(MAIL.iter().chain(&FORMAT));
            args.extend(["--end-of-options", hash]);
            args
        }
    };
    if *source == FileSource::Staged {
        args.push("--cached");
    }
    args.push("--");
    args.extend(original_path);
    args.push(path);
    export(new_git, &args, cancel)
}

fn diff_arguments<'a>() -> Vec<&'a str> {
    let mut args = vec!["--literal-pathspecs", "diff"];
    args.extend(FORMAT);
    args.extend(["--binary", NO_DIRTY_SUBMODULES]);
    args
}

fn export(
    new_git: &mut dyn FnMut() -> GitCommand,
    args: &[&str],
    cancel: &CancelToken,
) -> Result<Vec<u8>, PatchFileError> {
    not_empty(command(new_git, args, &[0]).run(cancel)?.stdout)
}

fn not_empty(patch: Vec<u8>) -> Result<Vec<u8>, PatchFileError> {
    if patch.is_empty() {
        return Err(PatchFileError::NothingToExport);
    }
    Ok(patch)
}

/// An untracked file as a new one. Git ends with 1 when the two differ, but also when it cannot read the file: then it
/// writes no diff.
fn new_file(
    new_git: &mut dyn FnMut() -> GitCommand,
    path: &str,
    cancel: &CancelToken,
) -> Result<Vec<u8>, PatchFileError> {
    let mut args = vec!["diff", "--no-index"];
    args.extend(FORMAT);
    args.extend(["--binary", "--", "/dev/null", path]);
    let output = command(new_git, &args, &[0, 1]).run(cancel)?;
    if output.stdout.is_empty() {
        return Err(PatchFileError::Git(GitError::Failed {
            class: FailureClass::Other,
            exit_code: output.exit_code,
            signal: None,
            stderr_tail: output.stderr_tail,
        }));
    }
    Ok(output.stdout)
}
