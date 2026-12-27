//! The PATH of the login shell. Shell scripts stand in for it: never the user's own shell and its files.
#![cfg(unix)]

use std::os::unix::fs::PermissionsExt;
use std::path::PathBuf;
use std::time::{Duration, Instant};
use std::{env, fs, process, thread};

use histq_core::login_shell::{is_valid, merged_path, path};
use histq_core::process::CancelToken;

/// Far more than a script needs, also on a loaded machine.
const LONG: Duration = Duration::from_secs(60);

/// A script that stands in for the login shell, in a folder of its own that is removed at the end.
struct Shell(PathBuf);

impl Shell {
    /// `$2` of the script is the command that prints the environment.
    fn new(name: &str, script: &str) -> Self {
        let name = format!("histq-login-shell-{name}-{}", process::id());
        let folder = env::temp_dir().join(name);
        let _ = fs::remove_dir_all(&folder);
        fs::create_dir(&folder).unwrap();
        let program = folder.join("shell");
        fs::write(&program, format!("#!/bin/sh\n{script}\n")).unwrap();
        fs::set_permissions(&program, fs::Permissions::from_mode(0o700)).unwrap();
        Self(folder)
    }

    fn path(&self, timeout: Duration) -> Option<String> {
        let env = vec![
            ("SHELL".into(), self.0.join("shell").into()),
            ("FOLDER".into(), self.0.clone().into()),
            ("PATH".into(), "/usr/bin:/bin".into()),
        ];
        path(env, timeout, &CancelToken::new())
    }

    /// A pid that the script wrote to the file `name`.
    fn pid(&self, name: &str) -> i32 {
        let pid = fs::read_to_string(self.0.join(name)).unwrap();
        pid.trim().parse().unwrap()
    }
}

impl Drop for Shell {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

/// Also true for a process that ended and was not reaped.
fn exists(pid: i32) -> bool {
    // SAFETY: signal 0 only checks that the process exists.
    unsafe { libc::kill(pid, 0) == 0 }
}

fn is_gone(pid: i32) -> bool {
    let end = Instant::now() + Duration::from_secs(20);
    while exists(pid) && Instant::now() < end {
        thread::sleep(Duration::from_millis(10));
    }
    !exists(pid)
}

#[test]
fn the_path_is_the_one_the_login_shell_exports() {
    let shell = Shell::new(
        "exports",
        "[ \"$1\" = -ilc ] || exit 1; PATH=/custom/bin:$PATH; eval \"$2\"",
    );
    assert_eq!(shell.path(LONG).unwrap(), "/custom/bin:/usr/bin:/bin");
}

/// What the rc files print around the environment, and what a prompt puts into the line.
#[test]
fn noise_and_colours_around_the_path_do_not_count() {
    let shell = Shell::new(
        "noise",
        r"echo PATH=/before; echo oops >&2; printf '\033[1mWelcome\033[0m\n'
        printf '__BEGIN__\nMANPATH=/man\nNOTE=PATH=/note\nPATH=\033[0;32m/custom/bin:/usr/bin\033[?25h \r\n'
        printf 'PATH=/second\n__END__\n'; echo PATH=/after",
    );
    assert_eq!(shell.path(LONG).unwrap(), "/custom/bin:/usr/bin");
    let without = Shell::new("without", "echo PATH=/before; echo __BEGIN__; echo __END__");
    assert_eq!(without.path(LONG), None);
}

/// A daemon that an rc file started keeps stdout open, and the shell itself ignores SIGTERM and goes on. Neither holds
/// the answer. The daemon lives on, also when it writes to stderr, and the shell gets to its end and is reaped.
#[test]
fn the_answer_waits_for_no_exit_and_no_end_of_file() {
    let shell = Shell::new(
        "daemon",
        r#"/bin/sh -c 'while :; do echo log >&2; sleep 0.05; done' &
        echo $! > "$FOLDER/daemon"; echo $$ > "$FOLDER/pid"
        trap '' TERM; eval "$2"; /bin/sleep 1; echo > "$FOLDER/end""#,
    );
    let start = Instant::now();
    let path = shell.path(LONG);
    let time = start.elapsed();
    let (daemon, pid) = (shell.pid("daemon"), shell.pid("pid"));
    let is_shell_gone = is_gone(pid);
    let has_shell_finished = shell.0.join("end").exists();
    let is_daemon_alive = exists(daemon);
    // SAFETY: the script's own child, alive until now.
    unsafe { libc::kill(daemon, libc::SIGKILL) };
    assert_eq!(path.unwrap(), "/usr/bin:/bin");
    assert!(time < LONG / 2, "took {time:?}");
    assert!(is_shell_gone, "the shell was not reaped");
    assert!(has_shell_finished, "the shell was ended by force");
    assert!(is_daemon_alive, "the daemon was ended too");
}

#[test]
fn a_shell_that_never_answers_is_given_up() {
    // The end of the line did not come, so its last folder may be cut.
    let script = r#"echo $$ > "$FOLDER/pid"; printf '__BEGIN__\nPATH=/usr/b'; exec /bin/sleep 60"#;
    let shell = Shell::new("silent", script);
    let start = Instant::now();
    assert_eq!(shell.path(Duration::from_secs(4)), None);
    let time = start.elapsed();
    assert!(time < LONG / 2, "took {time:?}");
    assert!(is_gone(shell.pid("pid")), "the shell was not reaped");

    // Endless output does not fill the memory, and an exit ends the wait.
    let endless = Shell::new("endless", "exec /usr/bin/yes");
    assert_eq!(endless.path(LONG), None);
    let failed = Shell::new("failed", "exit 1");
    assert_eq!(failed.path(LONG), None);
    assert!(start.elapsed() < LONG, "waited for the timeout");
}

#[test]
fn a_cancel_ends_the_wait() {
    let shell = Shell::new("cancel", "exec /bin/sleep 60");
    let cancel = CancelToken::new();
    let canceller = cancel.clone();
    let thread = thread::spawn(move || {
        thread::sleep(Duration::from_millis(100));
        canceller.cancel();
    });
    let env = vec![("SHELL".into(), shell.0.join("shell").into())];
    let start = Instant::now();
    assert_eq!(path(env, LONG, &cancel), None);
    thread.join().unwrap();
    assert!(start.elapsed() < LONG / 2);
}

/// The PATH goes into every later write, so a cache that could bring in a program of a repository must not count.
#[test]
fn only_a_list_of_absolute_folders_is_valid() {
    for path in [
        "",
        "relative/bin:/usr/bin",
        "/usr/bin::/bin",
        ":/usr/bin",
        "/usr/bin:",
        "/usr/bin\n",
        "/usr/bin\n/bin",
        "/usr/bin\r",
        "/usr/b\0in",
        ".:/usr/bin",
        "/usr/bin\r\n/evil",
        "/a:\u{301}b",
    ] {
        assert!(!is_valid(path), "{path:?}");
    }
    assert!(is_valid("/usr/bin"));
    assert!(is_valid(
        "/Users/me/.cargo/bin:/no/such/folder:/usr/bin:/bin"
    ));
}

#[test]
fn a_merged_path_has_homebrew_and_no_relative_folder() {
    assert_eq!(
        merged_path(".:/custom/bin::relative:\u{301}evil:/usr/bin:/custom/bin"),
        "/custom/bin:/usr/bin:/opt/homebrew/bin:/usr/local/bin"
    );
    assert_eq!(
        merged_path("/usr/local/bin:/bin"),
        "/usr/local/bin:/bin:/opt/homebrew/bin"
    );
}
