//! The remotes in the config, and which branch a local one follows. Nothing here goes to a remote, and nothing is
//! recorded.

use super::{NameKind, OpsError, Repo, end_of_options, require_name, write_command};
use crate::git_env::listings::remote_names;

/// The caller has the turn in the lane, here and in all that follow.
pub fn add(repo: &mut Repo, name: &str, url: &str) -> Result<(), OpsError> {
    require_name(NameKind::Remote, name)?;
    require_name(NameKind::RemoteUrl, url)?;
    write(repo, &["remote", "add", "--end-of-options", name, url])
}

/// Its remote-tracking branches go too.
pub fn remove(repo: &mut Repo, name: &str) -> Result<(), OpsError> {
    require_listed(repo, name)?;
    let args = [&["remote", "remove"], end_of_options(name), &[name]].concat();
    write(repo, &args)
}

pub fn rename(repo: &mut Repo, name: &str, new_name: &str) -> Result<(), OpsError> {
    require_name(NameKind::Remote, new_name)?;
    require_listed(repo, name)?;
    let args = ["remote", "rename", "--end-of-options", name, new_name];
    write(repo, &args)
}

pub fn set_url(repo: &mut Repo, name: &str, url: &str) -> Result<(), OpsError> {
    require_name(NameKind::RemoteUrl, url)?;
    require_listed(repo, name)?;
    write(repo, &["remote", "set-url", "--end-of-options", name, url])
}

/// The local `branch` follows `upstream` from now on, such as `origin/main`.
pub fn set_upstream(repo: &mut Repo, branch: &str, upstream: &str) -> Result<(), OpsError> {
    require_name(NameKind::Branch, branch)?;
    let upstream = format!("--set-upstream-to={upstream}");
    write(repo, &["branch", &upstream, "--end-of-options", branch])
}

/// When the rules say so, `name` must be one that git lists: it also takes a URL or a path for a remote.
pub(super) fn require_listed(repo: &mut Repo, name: &str) -> Result<(), OpsError> {
    if repo.rules.listed_remotes {
        require_remote(repo, name)?;
    }
    Ok(())
}

/// The same whatever the rules say.
pub(super) fn require_remote(repo: &mut Repo, name: &str) -> Result<(), OpsError> {
    let is_listed = !name.starts_with('-')
        && remote_names(&mut repo.gits)?
            .iter()
            .any(|remote| remote == name);
    if is_listed {
        return Ok(());
    }
    Err(OpsError::InvalidName {
        what: NameKind::Remote,
        value: name.into(),
    })
}

fn write(repo: &mut Repo, args: &[&str]) -> Result<(), OpsError> {
    write_command(&mut repo.gits, args).run(repo.gits.cancel)?;
    Ok(())
}
