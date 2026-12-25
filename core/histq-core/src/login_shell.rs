//! The PATH of the login shell, for writes and network commands: git-lfs, gpg, credential helpers and hooks are often
//! only on that one, while an app gets the system's short PATH. A login shell can take seconds, so the host asks in the
//! background and keeps the last answer.
//!
//! The environment that the shell prints can hold secrets. Only its PATH leaves this module, and no failure says why.

use std::collections::HashSet;
use std::ffi::{CStr, OsString};
use std::os::unix::ffi::OsStringExt;
use std::path::PathBuf;
use std::ptr::null_mut;
use std::time::Duration;

use crate::process::{CancelToken, GitCommand, StopMode, read_until};

/// How long an app waits for `path`.
pub const TIMEOUT: Duration = Duration::from_secs(8);

/// Homebrew's folders, on Apple silicon and on Intel.
const HOMEBREW: [&str; 2] = ["/opt/homebrew/bin", "/usr/local/bin"];

/// The PATH that the user's login shell exports when it starts in `env`, the complete environment of the app. The shell
/// is SHELL in `env`, else that of the account. The PATH is as the shell printed it: check it with `is_valid`. `None`
/// when the shell fails or does not answer within `timeout`.
pub fn path(
    env: Vec<(OsString, OsString)>,
    timeout: Duration,
    cancel: &CancelToken,
) -> Option<String> {
    let shell = env.iter().find(|(name, _)| name == "SHELL");
    let shell = shell
        .map(|(_, shell)| PathBuf::from(shell))
        .filter(|shell| shell.is_absolute())
        .or_else(account_shell)
        .unwrap_or_else(|| "/bin/zsh".into());
    // The stop mode has no effect: `read_until` ends the shell in its own way.
    let mut command = GitCommand::new(shell, "/", StopMode::Interrupt);
    command.args = vec![
        "-ilc".into(),
        "echo __BEGIN__; command env; echo __END__".into(),
    ];
    command.env = env;
    let output = read_until(command, b"\n__END__\n", timeout, cancel).ok()?;
    parse(&String::from_utf8_lossy(&output))
}

/// The shell of the account that runs this process.
fn account_shell() -> Option<PathBuf> {
    // SAFETY: an all-zero value is valid: null pointers and zeros.
    let mut entry: libc::passwd = unsafe { std::mem::zeroed() };
    let mut texts = [0; 4096];
    let mut found = null_mut();
    // SAFETY: every pointer is valid for the call, and the length is that of the buffer.
    unsafe {
        let (buffer, size) = (texts.as_mut_ptr(), texts.len());
        libc::getpwuid_r(libc::getuid(), &raw mut entry, buffer, size, &raw mut found);
    }
    if found.is_null() || entry.pw_shell.is_null() {
        return None;
    }
    // SAFETY: an entry was found, so this is a terminated string in `texts`.
    let shell = unsafe { CStr::from_ptr(entry.pw_shell) };
    let shell = PathBuf::from(OsString::from_vec(shell.to_bytes().to_vec()));
    shell.is_absolute().then_some(shell)
}

/// The first `PATH=` line between the markers: rc files may print before and after them. Only whole lines count, as a
/// shell that was given up can have stopped anywhere.
fn parse(output: &str) -> Option<String> {
    let (_, printed) = output.split_once("__BEGIN__\n")?;
    let (lines, _) = printed.rsplit_once('\n')?;
    let path = lines
        .split('\n')
        .take_while(|line| *line != "__END__")
        .find_map(|line| line.strip_prefix("PATH="))?;
    Some(without_colours(path).trim().to_owned())
}

/// `text` without terminal sequences such as `ESC[0;32m` and `ESC[?25h`.
fn without_colours(text: &str) -> String {
    let mut plain = String::with_capacity(text.len());
    let mut rest = text;
    while let Some((before, after)) = rest.split_once("\x1b[") {
        plain.push_str(before);
        let is_parameter = |c: char| c.is_ascii_digit() || matches!(c, ';' | '?');
        let end = after.trim_start_matches(is_parameter);
        rest = end
            .strip_prefix(|c: char| c.is_ascii_alphabetic())
            .unwrap_or_else(|| {
                plain.push_str("\x1b[");
                after
            });
    }
    plain + rest
}

/// Whether `path` can be used and cached as a PATH: at least one folder, and all of them absolute. A relative or empty
/// one would find programs in the repository git works in. The folders need not exist.
pub fn is_valid(path: &str) -> bool {
    !path.contains(['\n', '\r', '\0']) && path.split(':').all(|folder| folder.starts_with('/'))
}

/// `base` and Homebrew's folders, each once, without empty and relative ones.
pub fn merged_path(base: &str) -> String {
    let mut seen = HashSet::new();
    let folders = base.split(':').chain(HOMEBREW);
    let folders = folders.filter(|folder| folder.starts_with('/') && seen.insert(*folder));
    folders.collect::<Vec<_>>().join(":")
}
