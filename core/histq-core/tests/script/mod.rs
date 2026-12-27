//! Shell scripts that stand in for programs.

use std::path::Path;
use std::process::Command;

/// Writes the program `path`, which runs `script`. A child writes it: what this process has open for writing is for a
/// moment also open in a child that another test starts, and Linux does not run such a file ("Text file busy").
pub fn write(path: &Path, script: &str) {
    let write = r#"printf '#!/bin/sh\n%s\n' "$1" > "$0" && chmod 700 "$0""#;
    let status = Command::new("/bin/sh")
        .args(["-c", write])
        .arg(path)
        .arg(script)
        .status()
        .unwrap();
    assert!(status.success());
}
