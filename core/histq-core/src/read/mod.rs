//! Reads what git tells about a repository.
//!
//! A reader that waits for git's end comes in two parts: `read_...` runs git and gives what it wrote, `parse_...` takes
//! that apart without a copy. Their texts are git's own bytes, not always UTF-8, and untrusted. Every reader puts its
//! arguments behind those the command already has.

pub mod history;
pub mod log;
mod parse;
pub mod refs;
pub mod stats;
pub mod status;
pub mod submodules;

use crate::process::{CancelToken, GitCommand, GitError};

/// What git writes to stdout for `arguments`.
fn run(mut git: GitCommand, arguments: &[&str], cancel: &CancelToken) -> Result<Vec<u8>, GitError> {
    git.args.extend(arguments.iter().map(Into::into));
    Ok(git.run(cancel)?.stdout)
}
