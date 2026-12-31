//! The repository's pre-push hook during a push with a token.
//!
//! That push has a hooks folder of its own (`NetworkKind::Push`), whose only hook, `pre-push`, is the script made here.
//! It stands for the repository's own hook, which must never see a token. Only the hook of git-lfs gets them, since it
//! uploads with them: the script then runs its two commands itself, so nothing that is read later from the repository's
//! file runs with a token. Any other hook runs after the script has put back what it would see without the tokens. The
//! settings of the guard stay, which such a hook also gets in a push without a token.

use std::fmt::Write as _;
use std::fs::{self, File};
use std::io::{self, Read as _, Write as _};
use std::path::Path;
use std::str;

use super::listings::{Gits, ListingError, NO_MATCH, line, scoped_records};
use super::{Env, Platform, Variables, quoted_path, shell_quoted};
#[cfg(unix)]
use crate::toolchain::may_run;

/// The hook of git-lfs has a few hundred bytes.
const MAX_LFS_HOOK: usize = 4096;
const LFS_CHECK: &str = "command -v git-lfs >/dev/null 2>&1 || ";
const LFS_COMMAND: &str = r#"git lfs pre-push "$@""#;

/// The variables in which a push with a token differs from a write, but for the tokens and the config entries. Not
/// `GIT_CONFIG_PARAMETERS`, to which only `guard::add_config` adds something, never a token.
const PUT_BACK: [&str; 7] = [
    "GIT_CONFIG_COUNT",
    "GIT_ALLOW_PROTOCOL",
    "GIT_ASKPASS",
    "SSH_ASKPASS",
    "SSH_ASKPASS_REQUIRE",
    "GIT_PROXY_COMMAND",
    "GCM_INTERACTIVE",
];

/// The script. `gits` run with `env`, the write environment: git finds the hook with it, and the hook gets it back.
/// `credentials` is how many the push gets, usable or not.
pub fn pre_push_script(
    gits: &mut Gits,
    env: Variables,
    credentials: u32,
    platform: &Platform,
) -> Result<String, ListingError> {
    let hook = line(&gits.run(&[
        "rev-parse",
        "--path-format=absolute",
        "--git-path",
        "hooks/pre-push",
    ])?)?;
    if !Path::new(&hook).is_absolute() {
        return Err(ListingError::Malformed);
    }
    if is_lfs_file(&hook) && !names_lfs_program(gits)? {
        return Ok(format!(
            "#!/bin/sh\n{LFS_CHECK}{{ printf >&2 '\\n%s\\n\\n' \"This repository is configured for Git LFS but \
             'git-lfs' was not found on your path.\"; exit 2; }}\nexec {LFS_COMMAND}\n"
        ));
    }
    Ok(hook_script(&hook, env, credentials, platform))
}

/// Every value goes in as one quoted word, which may have any character but NUL. None has one: `rev-parse` started with
/// these variables.
fn hook_script(hook: &str, env: Variables, credentials: u32, platform: &Platform) -> String {
    let env = Env::new(env, platform.ignore_env_case);
    let mut script = String::from("#!/bin/sh\nunset HISTQ_GIT_TOKEN\n");
    // The push numbers only the usable credentials, so it has no higher number.
    for number in 0..credentials {
        let _ = writeln!(
            script,
            "unset HISTQ_GIT_TOKEN_{number} HISTQ_GIT_USER_{number}"
        );
    }
    // The count that comes back only hides the entries of the push, one of which can hold a token.
    let _ = writeln!(
        script,
        "i={}\nwhile [ \"$i\" -lt \"${{GIT_CONFIG_COUNT:-0}}\" ]; do \
         unset \"GIT_CONFIG_KEY_$i\" \"GIT_CONFIG_VALUE_$i\"; i=$((i + 1)); done",
        env.config_count()
    );
    for name in PUT_BACK {
        let _ = match env.get(name) {
            Some(value) => writeln!(script, "{name}={}\nexport {name}", shell_quoted(value)),
            None => writeln!(script, "unset {name}"),
        };
    }
    let hook = quoted_path(hook, platform.path_rules);
    // `exec` keeps the hook's own path as its `$0`: hook managers find their files next to it.
    let _ = writeln!(script, "test -x {hook} || exit 0\nexec {hook} \"$@\"");
    script
}

/// Makes the new folder `folder` with the script in it, both for the user alone. Nothing that exists is ever used, not
/// even a link.
#[cfg(unix)]
pub fn write_hooks_folder(folder: &Path, script: &str) -> io::Result<()> {
    use std::os::unix::fs::{DirBuilderExt, OpenOptionsExt};

    fs::DirBuilder::new().mode(0o700).create(folder)?;
    let mut options = File::options();
    options.write(true).create_new(true).mode(0o700);
    let file = options.open(folder.join("pre-push"));
    let written = file.and_then(|mut file| file.write_all(script.as_bytes()));
    if written.is_err() {
        let _ = fs::remove_dir_all(folder);
    }
    written
}

/// Writes the script into `folder`, which the host made for the user alone: Windows has no modes. The second push of an
/// operation finds the script of the first one there. All else is refused.
pub fn fill_hooks_folder(folder: &Path, script: &str) -> io::Result<()> {
    // Of the folder itself: that of a link says that it is none.
    if !fs::symlink_metadata(folder)?.is_dir() {
        return Err(io::Error::other("the folder for the hook is a link"));
    }
    let names = fs::read_dir(folder)?.map(|entry| entry.map(|entry| entry.file_name()));
    let names = names.collect::<io::Result<Vec<_>>>()?;
    let file = folder.join("pre-push");
    if names.is_empty() {
        let mut file = File::options().write(true).create_new(true).open(file)?;
        return file.write_all(script.as_bytes());
    }
    let is_ours = names == ["pre-push"]
        && fs::symlink_metadata(&file)?.is_file()
        && fs::read(&file)? == script.as_bytes();
    if is_ours {
        return Ok(());
    }
    Err(io::Error::other("the folder for the hook is not empty"))
}

/// Whether the repository's hook is git-lfs's: any doubt is a no.
fn is_lfs_file(hook: &str) -> bool {
    let read = || -> io::Result<bool> {
        // Of what a link leads to.
        let info = fs::metadata(hook)?;
        if !info.is_file() || info.len() > MAX_LFS_HOOK as u64 || !may_run(hook) {
            return Ok(false);
        }
        let mut contents = Vec::new();
        // It may have grown since.
        let limit = MAX_LFS_HOOK as u64 + 1;
        File::open(hook)?.take(limit).read_to_end(&mut contents)?;
        Ok(is_lfs_stub(&contents))
    };
    read().unwrap_or(false)
}

/// Git for Windows runs any hook file.
#[cfg(windows)]
fn may_run(_hook: &str) -> bool {
    true
}

/// Whether the repository's own config names a program that git-lfs would run: a transfer agent or an extension.
///
/// Git keeps the case of `customTransfer` in `lfs.customTransfer.<name>.path`, and git-lfs ignores it, also for letters
/// beyond ASCII: so every `path` counts.
fn names_lfs_program(gits: &mut Gits) -> Result<bool, ListingError> {
    let args = [
        "config",
        "-z",
        "--show-scope",
        "--name-only",
        "--get-regexp",
        r"^lfs\.",
    ];
    let output = gits.run_allowing(&args, &NO_MATCH)?;
    let records = scoped_records(&output)?;
    let mut repo_keys = records.iter().filter(|record| !record.is_users);
    Ok(repo_keys.any(|record| {
        let key = record.record.to_ascii_lowercase();
        key.starts_with(b"lfs.customtransfer.")
            || key.starts_with(b"lfs.extension.")
            || key.ends_with(b".path")
            || key.ends_with(b"standalonetransferagent")
    }))
}

/// Whether `contents` is the pre-push hook that `git lfs install` writes: the only one that may see a token. It is
/// compared as bytes, as a shell reads it.
///
/// Without comments, blank lines and the spaces around each line, it is `git lfs pre-push "$@"`, after at most one line
/// `command -v git-lfs >/dev/null 2>&1 || { <M>; exit 2; }`. There `<M>` is `printf >&2 "\n%s\n\n" "<text>"` (3.x) or
/// `echo >&2 "\n<text>\n"` (1.x and 2.x), and the shell expands nothing in `<text>`, which some releases translate.
pub fn is_lfs_stub(contents: &[u8]) -> bool {
    if contents.len() > MAX_LFS_HOOK {
        return false;
    }
    let Ok(contents) = str::from_utf8(contents) else {
        return false;
    };
    let mut lines = contents
        .split('\n')
        .map(|line| line.trim_matches([' ', '\t']))
        .filter(|line| !line.is_empty() && !line.starts_with('#'));
    match (lines.next(), lines.next(), lines.next()) {
        (Some(LFS_COMMAND), None, None) => true,
        (Some(check), Some(LFS_COMMAND), None) => check
            .strip_prefix(LFS_CHECK)
            .and_then(|rest| rest.strip_prefix("{ "))
            .and_then(|rest| rest.strip_suffix("; exit 2; }"))
            .is_some_and(is_inert_message),
        _ => false,
    }
}

fn is_inert_message(message: &str) -> bool {
    let forms = [
        (r#"printf >&2 "\n%s\n\n" ""#, "\""),
        (r#"echo >&2 "\n"#, r#"\n""#),
    ];
    forms.into_iter().any(|(prefix, suffix)| {
        let text = message
            .strip_prefix(prefix)
            .and_then(|rest| rest.strip_suffix(suffix));
        text.is_some_and(|text| !text.is_empty() && !text.contains(['"', '$', '`', '\\']))
    })
}
