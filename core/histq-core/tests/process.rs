//! The process contracts of `design/ffi.md`, with small shell scripts as the "git".
#![cfg(unix)]

use std::time::{Duration, Instant};
use std::{env, process, thread};

use histq_core::process::{CancelToken, GitCommand, GitError, Source, StopMode};

/// `sh` running `script`, with the hermetic environment of `Support/Fixtures.swift`.
fn fake_git(script: &str, stop_mode: StopMode) -> GitCommand {
    let mut command = GitCommand::new("/bin/sh", env::temp_dir(), stop_mode);
    command.args = vec!["-c".into(), script.into()];
    command.env = vec![("PATH".into(), "/usr/bin:/bin:/usr/sbin:/sbin".into())];
    command
}

fn is_running(pid: i32) -> bool {
    // SAFETY: signal 0 only checks that the process exists.
    unsafe { libc::kill(pid, 0) == 0 }
}

/// True when `pid` is gone within 5 s: a killed child of git disappears once launchd has reaped it.
fn is_gone(pid: i32) -> bool {
    let end = Instant::now() + Duration::from_secs(5);
    while is_running(pid) && Instant::now() < end {
        thread::sleep(Duration::from_millis(10));
    }
    !is_running(pid)
}

/// Git runs on while its child prints both pids and sleeps too. `sh` lets a background child ignore SIGINT, so this one
/// takes the default action back: a SIGINT that reached it would end it.
const GIT_WITH_CHILD: &str = r#"
/usr/bin/perl -e '$SIG{INT} = "DEFAULT"; $| = 1; print getppid(), " $$\n"; exec "/bin/sleep", "60"' &
exec /bin/sleep 61"#;

/// Runs a script that prints pids on its first line, and cancels it once they are in. Returns the pids and the time
/// from the cancel to the end of the command.
fn cancel_after_pids(script: &str, stop_mode: StopMode) -> (Vec<i32>, Duration) {
    let cancel = CancelToken::new();
    let mut output = String::new();
    let mut cancelled_at = None;
    let result = fake_git(script, stop_mode).stream(&cancel, |source, bytes| {
        if source == Source::Stdout {
            output.push_str(str::from_utf8(bytes).unwrap());
        }
        if output.ends_with('\n') && cancelled_at.is_none() {
            cancelled_at = Some(Instant::now());
            let cancel = cancel.clone();
            // From another thread and twice, as a host may.
            thread::spawn(move || {
                cancel.cancel();
                cancel.cancel();
            });
        }
    });
    assert_eq!(result.unwrap_err(), GitError::Cancelled);
    let pids = output.split_whitespace().map(|pid| pid.parse().unwrap());
    (pids.collect(), cancelled_at.unwrap().elapsed())
}

#[test]
fn interrupt_ends_git_and_leaves_its_child() {
    let (pids, time) = cancel_after_pids(GIT_WITH_CHILD, StopMode::Interrupt);
    // Time for a wrong signal to take effect.
    thread::sleep(Duration::from_millis(200));
    let child_lives = is_running(pids[1]);
    // SAFETY: the script's own child, alive until now.
    unsafe { libc::kill(pids[1], libc::SIGKILL) };
    assert!(!is_running(pids[0]), "git still runs");
    assert!(child_lives, "its child was signalled");
    assert!(time < Duration::from_secs(2), "took {time:?}");
}

#[test]
fn kill_tree_ends_git_and_its_child() {
    let (pids, time) = cancel_after_pids(GIT_WITH_CHILD, StopMode::KillTree);
    assert!(!is_running(pids[0]), "git still runs");
    assert!(is_gone(pids[1]), "its child still runs");
    assert!(time < Duration::from_secs(2), "took {time:?}");
}

#[test]
fn interrupt_terminates_a_git_that_ignores_sigint() {
    // An ignored signal stays ignored across `exec`.
    let script = "trap '' INT; echo $$; exec /bin/sleep 60";
    let (pids, time) = cancel_after_pids(script, StopMode::Interrupt);
    assert!(!is_running(pids[0]), "git still runs");
    // Far below the script's 60 s, and wide enough for a loaded machine.
    assert!(
        (Duration::from_secs(3)..Duration::from_secs(30)).contains(&time),
        "took {time:?}"
    );
}

/// Git fills the queue with single bytes while the first call blocks, then leaves 60 kB in each pipe and exits. The
/// slow steps that follow let the exit in before the 60 kB, and the long stall comes with half of them still unread.
#[test]
fn a_stalled_consumer_gets_every_byte_of_an_exited_git() {
    let script = r#"exec /usr/bin/perl -e '
        for (1..40) {
            syswrite STDOUT, "o";
            syswrite STDERR, "e";
            select undef, undef, undef, 0.002;
        }
        syswrite STDOUT, "o" x 60000;
        syswrite STDERR, "e" x 60000;'"#;
    let (mut stdout, mut stderr, mut has_stalled) = (0, 0, false);
    let result =
        fake_git(script, StopMode::Interrupt).stream(&CancelToken::new(), |source, bytes| {
            let pause = match (stdout + stderr, bytes.len()) {
                (0, _) => 1000,
                (_, 10_000..) if !has_stalled => {
                    has_stalled = true;
                    2500
                }
                _ => 10,
            };
            match source {
                Source::Stdout => stdout += bytes.len(),
                Source::Stderr => stderr += bytes.len(),
            }
            thread::sleep(Duration::from_millis(pause));
        });
    assert_eq!(result.unwrap().exit_code, 0);
    assert_eq!((stdout, stderr), (60_040, 60_040));
}

#[test]
fn a_command_that_ended_in_time_does_not_time_out() {
    // The consumer is busy when the timeout passes.
    let run = |script| {
        let mut command = fake_git(script, StopMode::KillTree);
        command.timeout = Some(Duration::from_secs(1));
        command.stream(&CancelToken::new(), |_, _| {
            thread::sleep(Duration::from_millis(1500));
        })
    };
    assert_eq!(run("echo done").unwrap().exit_code, 0);
    let running = run("echo working; exec /bin/sleep 60");
    assert_eq!(running.unwrap_err(), GitError::Timeout);
}

/// A child that holds the pipes, silent or writing all the time, does not keep the command from ending, also when the
/// consumer is slower than the child.
#[test]
fn a_child_that_holds_the_pipes_does_not_hold_the_command() {
    for script in ["/bin/sleep 30 &", "/usr/bin/yes &"] {
        let start = Instant::now();
        let result = fake_git(script, StopMode::Interrupt).stream(&CancelToken::new(), |_, _| {
            assert!(start.elapsed() < Duration::from_secs(20), "{script}");
            thread::sleep(Duration::from_millis(5));
        });
        assert_eq!(result.unwrap().exit_code, 0);
        let time = start.elapsed();
        assert!(time < Duration::from_secs(20), "{script} took {time:?}");
    }
}

#[test]
#[cfg(target_os = "macos")]
fn git_does_not_inherit_open_descriptors() {
    // `open` without O_CLOEXEC: what a host's C library may hold open.
    // SAFETY: a valid C string.
    let fd = unsafe { libc::open(c"/etc/hosts".as_ptr(), libc::O_RDONLY) };
    assert!(fd > 2);
    // SAFETY: `fd` is open.
    let flags = unsafe { libc::fcntl(fd, libc::F_GETFD) };
    assert_eq!(flags & libc::FD_CLOEXEC, 0, "the descriptor is inheritable");
    let script = format!("if [ -e /dev/fd/{fd} ]; then echo leaked; else echo closed; fi");
    let output = fake_git(&script, StopMode::Interrupt).run(&CancelToken::new());
    // SAFETY: opened above.
    unsafe { libc::close(fd) };
    assert_eq!(output.unwrap().stdout, b"closed\n");
}

/// Runs this test again in its own process with SIGPIPE's default action, as in the apps: the test process ignores it,
/// and would survive a broken write whatever the core does.
#[test]
fn a_write_to_an_exited_git_does_not_end_the_process() {
    const INNER: &str = "HISTQ_TEST_SIGPIPE";
    if env::var_os(INNER).is_some() {
        // SAFETY: sets a default action; no handler is involved.
        unsafe { libc::signal(libc::SIGPIPE, libc::SIG_DFL) };
        for _ in 0..20 {
            let mut command = fake_git("exit 0", StopMode::Interrupt);
            // More than a pipe holds, so the write is still going on when the reader is gone.
            command.stdin = Some(vec![b'x'; 1 << 20]);
            assert_eq!(command.run(&CancelToken::new()).unwrap().exit_code, 0);
        }
        return;
    }
    let output = process::Command::new(env::current_exe().unwrap())
        .args([
            "--exact",
            "a_write_to_an_exited_git_does_not_end_the_process",
        ])
        .env(INNER, "1")
        .output()
        .unwrap();
    assert!(output.status.success(), "{:?}", output.status);
}
