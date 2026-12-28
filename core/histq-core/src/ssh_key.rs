//! Makes a new SSH key with ssh-keygen. It never writes over a file or through a link: what stands at the path of the
//! private or the public key stops it before anything runs.
//!
//! The key has no passphrase, because `-N` would show it to every local program that lists processes. The user can add
//! one later (`ssh-keygen -p`).

use std::fs::{self, DirBuilder, Metadata};
use std::io::{self, ErrorKind};
use std::path::Path;
use std::time::Duration;

use crate::base::paths::{PathRules, is_absolute, is_separator, is_unc_or_device};
use crate::process::{CancelToken, GitCommand, GitError, GitOutput};

const TIMEOUT: Duration = Duration::from_secs(30);
/// ssh-keygen ends with 1 or 255 when it makes no key, and says why.
const EXIT_CODES: [i32; 3] = [0, 1, 255];

/// Nothing here holds the comment or a path that the host does not know.
#[derive(Debug, PartialEq, Eq)]
pub enum KeyError {
    InvalidComment,
    InvalidPath,
    /// Something is at the path of the private or the public key, be it a link to nothing.
    KeyExists {
        path: String,
    },
    NoProgram,
    /// The folder of the key is a link.
    LinkFolder,
    /// The disk cannot tell what is there, or the folder cannot be made.
    Disk(String),
    Keygen(GitError),
}

impl From<io::Error> for KeyError {
    fn from(error: io::Error) -> Self {
        Self::Disk(error.to_string())
    }
}

pub struct NewKey<'a> {
    /// Absolute. The public key is next to it, with `.pub` at the end.
    pub path: &'a str,
    /// On Windows no server and no device is looked at.
    pub rules: PathRules,
    pub comment: &'a str,
    pub refuse_link_folder: bool,
}

/// Makes the two files, and the folder for its owner only when there is none. `keygen` has the program and all it needs
/// but the arguments and the folder; `None` when the host found none. When this is `Ok`, the exit code still says
/// whether there is a key.
pub fn generate(
    key: &NewKey,
    keygen: Option<GitCommand>,
    cancel: &CancelToken,
) -> Result<GitOutput, KeyError> {
    if !is_comment(key.comment) {
        return Err(KeyError::InvalidComment);
    }
    if !is_key_path(key.path, key.rules) {
        return Err(KeyError::InvalidPath);
    }
    for path in [key.path.to_owned(), format!("{}.pub", key.path)] {
        if entry(Path::new(&path))?.is_some() {
            return Err(KeyError::KeyExists { path });
        }
    }
    let mut keygen = keygen.ok_or(KeyError::NoProgram)?;
    let folder = Path::new(key.path).parent().ok_or(KeyError::InvalidPath)?;
    match entry(folder)? {
        Some(found) if key.refuse_link_folder && is_link(&found) => {
            return Err(KeyError::LinkFolder);
        }
        Some(_) => {}
        None => make_folder(folder)?,
    }

    // It has no stdin: when a key appears now, the question whether to write over it gets no answer.
    keygen.cwd = folder.into();
    let args = ["-t", "ed25519", "-C", key.comment, "-f", key.path, "-N", ""];
    keygen.args = args.map(Into::into).into();
    keygen.allowed_exit_codes = EXIT_CODES.into();
    keygen.timeout = Some(TIMEOUT);
    keygen.run(cancel).map_err(KeyError::Keygen)
}

/// Neither an option nor more than one line of the public key.
fn is_comment(comment: &str) -> bool {
    !comment.starts_with('-') && !comment.contains(char::is_control)
}

/// A file, so nothing with a separator at its end, and no option.
fn is_key_path(path: &str, rules: PathRules) -> bool {
    let name = path.rsplit(|c| is_separator(c, rules)).next();
    is_absolute(path, rules)
        && !is_unc_or_device(path, rules)
        && name.is_some_and(|name| !name.is_empty() && !name.starts_with('-'))
        && !path.contains(char::is_control)
}

/// What stands at `path` itself.
fn entry(path: &Path) -> io::Result<Option<Metadata>> {
    match fs::symlink_metadata(path) {
        Ok(found) => Ok(Some(found)),
        Err(error) if matches!(error.kind(), ErrorKind::NotFound | ErrorKind::NotADirectory) => {
            Ok(None)
        }
        Err(error) => Err(error),
    }
}

/// On Windows every reparse point: its folder may be on a server, or elsewhere tomorrow.
fn is_link(found: &Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
        found.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
    }
    #[cfg(not(windows))]
    found.is_symlink()
}

fn make_folder(folder: &Path) -> io::Result<()> {
    let mut builder = DirBuilder::new();
    #[cfg(unix)]
    {
        use std::os::unix::fs::DirBuilderExt;
        builder.mode(0o700);
    }
    builder.recursive(true).create(folder)
}
