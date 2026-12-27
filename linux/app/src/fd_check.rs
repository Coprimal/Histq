//! Which file descriptors a git child gets.

use std::path::Path;

use histq_core::process::CancelToken;

use crate::git;

/// The open descriptors of a shell that git starts for an alias, one `number target` per entry.
pub fn of_git_child() -> Result<Vec<String>, String> {
    // The shell has expanded the names before it starts anything itself.
    let alias =
        r#"alias.fds=!for fd in /proc/$$/fd/*; do echo "${fd##*/} $(readlink "$fd")"; done"#;
    let output = git::command(Path::new("/"), &["-c", alias, "fds"]).run(&CancelToken::new());
    let output = output.map_err(|error| format!("{error:?}"))?;
    let lines = String::from_utf8_lossy(&output.stdout);
    Ok(lines.lines().map(ToOwned::to_owned).collect())
}
