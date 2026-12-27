//! Git, run by the core.

use std::env;
use std::path::Path;

use histq_core::login_shell::merged_path;
use histq_core::process::{GitCommand, StopMode};

/// `git <args>` in `repo`, with the user's own environment.
pub fn command(repo: &Path, args: &[&str]) -> GitCommand {
    let mut command = GitCommand::new("/usr/bin/git", repo, StopMode::KillTree);
    command.args = args.iter().map(Into::into).collect();
    command.env = env::vars_os().filter(|(name, _)| name != "PATH").collect();
    let path = env::var("PATH").unwrap_or_default();
    command.env.push(("PATH".into(), merged_path(&path).into()));
    command
}
