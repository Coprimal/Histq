//! The files that some commits changed, with their line counts.

use crate::base::ids::is_object_id;
use crate::process::{CancelToken, GitCommand, GitError};
use crate::read::parse::{integer, split_once, words};

/// `--no-walk=unsorted` shows exactly the commits on stdin. `--ignore-missing`, which git only heeds before `--stdin`,
/// skips one that is gone. `--root` and `-M` keep the config from hiding the files of a first commit and the renames.
const ARGUMENTS: [&str; 12] = [
    "log",
    "--no-show-signature",
    "--ignore-missing",
    "--no-walk=unsorted",
    "--stdin",
    "--no-ext-diff",
    "--no-textconv",
    "--root",
    "-M",
    "--numstat",
    "-z",
    "--format=%x1e%H%x1f%P",
];

/// What a commit changed against its first parent, or against nothing without one.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CommitStats<'a> {
    pub hash: &'a [u8],
    /// Git lists no files for a merge.
    pub is_merge: bool,
    pub files: Vec<FileStats<'a>>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct FileStats<'a> {
    pub path: &'a [u8],
    /// Before this commit renamed the file.
    pub old_path: Option<&'a [u8]>,
    /// Lines, `None` where git gives no number: it counts none in a binary file.
    pub added: Option<i64>,
    pub deleted: Option<i64>,
}

/// Runs `git log --numstat` for `hashes`, for `parse_commit_stats`. What is no hash is left out, and git does not run
/// when nothing is left.
pub fn read_commit_stats(
    mut git: GitCommand,
    hashes: &[String],
    cancel: &CancelToken,
) -> Result<Vec<u8>, GitError> {
    let hashes = hashes.iter().filter(|hash| is_object_id(hash));
    let input: String = hashes.flat_map(|hash| [hash.as_str(), "\n"]).collect();
    if input.is_empty() {
        return Ok(Vec::new());
    }
    git.stdin = Some(input.into());
    super::run(git, &ARGUMENTS, cancel)
}

/// The commits in git's order. Of two with one hash the last one counts.
pub fn parse_commit_stats(output: &[u8]) -> Vec<CommitStats<'_>> {
    let mut commits: Vec<CommitStats<'_>> = Vec::new();
    // A commit is `\x1e<hash>\x1f<parents>`; its files follow, a `\n` before the first one: `<added>\t<deleted>\t<path>`,
    // for a rename without the path, but with the old and the new one as the next two tokens.
    let mut tokens = output.split(|&byte| byte == 0);
    while let Some(token) = tokens.next() {
        if let [0x1e, commit @ ..] = token {
            let (hash, parents) = split_once(commit, 0x1f).unwrap_or((commit, b""));
            commits.push(CommitStats {
                hash,
                is_merge: words(parents, b' ').nth(1).is_some(),
                files: Vec::new(),
            });
            continue;
        }
        let start = token.iter().take_while(|&&byte| byte == b'\n').count();
        let Some((added, rest)) = split_once(&token[start..], b'\t') else {
            continue;
        };
        let (Some((deleted, path)), Some(commit)) = (split_once(rest, b'\t'), commits.last_mut())
        else {
            continue;
        };
        let (old_path, path) = if path.is_empty() {
            // Taken here, whatever they start with.
            let (Some(old), Some(new)) = (tokens.next(), tokens.next()) else {
                break;
            };
            (Some(old), new)
        } else {
            (None, path)
        };
        commit.files.push(FileStats {
            path,
            old_path,
            added: integer(added),
            deleted: integer(deleted),
        });
    }
    commits
}
