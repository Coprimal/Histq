//! The process contracts of `design/ffi.md`, with small shell scripts as the "git".

use std::sync::mpsc::channel;
use std::time::{Duration, Instant};
use std::{env, process, thread};

#[cfg(unix)]
use histq_core::process::GitOutput;
use histq_core::process::{
    CancelToken, FailureClass, Finished, GitCommand, GitError, Source, StopMode, run_together,
};

/// `sh` running `script`, with the hermetic environment of `Support/Fixtures.swift`.
#[cfg(unix)]
fn fake_git(script: &str, stop_mode: StopMode) -> GitCommand {
    let mut command = GitCommand::new("/bin/sh", env::temp_dir(), stop_mode);
    command.args = vec!["-c".into(), script.into()];
    command.env = vec![("PATH".into(), "/usr/bin:/bin:/usr/sbin:/sbin".into())];
    command
}

/// `cmd` running `script`, with the variables a Windows program needs to start.
#[cfg(windows)]
fn fake_git(script: &str, stop_mode: StopMode) -> GitCommand {
    let system_root = env::var("SystemRoot").unwrap();
    let system = format!(r"{system_root}\System32");
    let mut command = GitCommand::new(format!(r"{system}\cmd.exe"), env::temp_dir(), stop_mode);
    command.args = ["/d", "/s", "/c", script].map(Into::into).into();
    command.env = vec![
        ("SystemRoot".into(), system_root.into()),
        ("PATH".into(), system.into()),
    ];
    command
}

#[cfg(unix)]
fn is_running(pid: i32) -> bool {
    // SAFETY: signal 0 only checks that the process exists.
    unsafe { libc::kill(pid, 0) == 0 }
}

/// True when `pid` is gone within 5 s: a killed child of git disappears once launchd has reaped it.
#[cfg(unix)]
fn is_gone(pid: i32) -> bool {
    let end = Instant::now() + Duration::from_secs(5);
    while is_running(pid) && Instant::now() < end {
        thread::sleep(Duration::from_millis(10));
    }
    !is_running(pid)
}

/// Git runs on while its child prints both pids and sleeps too. `sh` lets a background child ignore SIGINT, so this one
/// takes the default action back: a SIGINT that reached it would end it.
#[cfg(unix)]
const GIT_WITH_CHILD: &str = r#"
/usr/bin/perl -e '$SIG{INT} = "DEFAULT"; $| = 1; print getppid(), " $$\n"; exec "/bin/sleep", "60"' &
exec /bin/sleep 61"#;

/// Runs a script that prints pids on its first line, and cancels it once they are in. Returns the pids and the time
/// from the cancel to the end of the command.
#[cfg(unix)]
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
#[cfg(unix)]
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
#[cfg(unix)]
fn kill_tree_ends_git_and_its_child() {
    let (pids, time) = cancel_after_pids(GIT_WITH_CHILD, StopMode::KillTree);
    assert!(!is_running(pids[0]), "git still runs");
    assert!(is_gone(pids[1]), "its child still runs");
    assert!(time < Duration::from_secs(2), "took {time:?}");
}

#[test]
#[cfg(unix)]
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
#[cfg(unix)]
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

/// The reader joins the small writes of a burst; the lines that then come now and then still arrive one by one.
#[test]
#[cfg(unix)]
fn a_burst_of_small_writes_and_a_slow_trickle_arrive_completely() {
    let script = r#"exec /usr/bin/perl -e '
        syswrite STDOUT, "$_\n" for 1..5000;
        for (1..20) {
            select undef, undef, undef, 0.03;
            syswrite STDOUT, "slow $_\n";
        }'"#;
    let (mut output, mut trickled) = (Vec::new(), 0);
    let result = fake_git(script, StopMode::Interrupt).stream(&CancelToken::new(), |_, bytes| {
        output.extend_from_slice(bytes);
        trickled += usize::from(bytes.starts_with(b"slow"));
    });
    assert_eq!(result.unwrap().exit_code, 0);
    let burst = (1..=5000).map(|line| format!("{line}\n"));
    let trickle = (1..=20).map(|line| format!("slow {line}\n"));
    let lines: String = burst.chain(trickle).collect();
    assert_eq!(String::from_utf8(output).unwrap(), lines);
    // Not all 20: a loaded machine may deliver two at once.
    assert!(trickled >= 10, "only {trickled} lines came alone");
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
    let running = run(if cfg!(windows) {
        "echo working& ping -n 60 127.0.0.1 >nul"
    } else {
        "echo working; exec /bin/sleep 60"
    });
    assert_eq!(running.unwrap_err(), GitError::Timeout);
}

/// A child that holds the pipes, silent or writing all the time, does not keep the command from ending, also when the
/// consumer is slower than the child.
#[test]
fn a_child_that_holds_the_pipes_does_not_hold_the_command() {
    let scripts: &[&str] = if cfg!(windows) {
        &["start /b ping -n 30 127.0.0.1"]
    } else {
        &["/bin/sleep 30 &", "/usr/bin/yes &"]
    };
    #[cfg(unix)]
    let stop_mode = StopMode::Interrupt;
    #[cfg(windows)]
    let stop_mode = StopMode::KillTree;
    for script in scripts {
        let start = Instant::now();
        let result = fake_git(script, stop_mode).stream(&CancelToken::new(), |_, _| {
            assert!(start.elapsed() < Duration::from_secs(20), "{script}");
            thread::sleep(Duration::from_millis(5));
        });
        assert_eq!(result.unwrap().exit_code, 0);
        let time = start.elapsed();
        assert!(time < Duration::from_secs(20), "{script} took {time:?}");
    }
}

#[test]
#[cfg(unix)]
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
#[cfg(unix)]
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

/// Git starts a shell, and the shell a process that asks to leave the job, as the MSYS runtime does. This test is the
/// program of all three, and of a process that has nothing to do with git.
#[test]
#[cfg(windows)]
fn kill_tree_ends_a_process_that_left_the_job() {
    use std::io::{Write, stderr};
    use std::os::windows::process::CommandExt;
    use windows_sys::Win32::System::Threading::{
        CREATE_BREAKAWAY_FROM_JOB, DETACHED_PROCESS, PROCESS_SYNCHRONIZE,
    };

    const ROLE: &str = "HISTQ_TEST_ROLE";
    const ARGS: [&str; 2] = ["--exact", "kill_tree_ends_a_process_that_left_the_job"];
    let program = env::current_exe().unwrap();
    let start = |role, flags| {
        let mut command = process::Command::new(&program);
        command.args(ARGS).env(ROLE, role).creation_flags(flags);
        if role == "sleeper" {
            command
                .stdout(process::Stdio::null())
                .stderr(process::Stdio::null());
        }
        command.spawn().unwrap()
    };
    match env::var(ROLE).as_deref() {
        Ok("git") => {
            assert!(start("shell", 0).wait().unwrap().success());
            return;
        }
        Ok("shell") => {
            // Without git's console, or it could end with that one instead.
            let flags = CREATE_BREAKAWAY_FROM_JOB | DETACHED_PROCESS;
            let mut sleeper = start("sleeper", flags);
            let (shell_id, sleeper_id) = (process::id(), sleeper.id());
            let job = pids_in_own_job();
            assert!(job.contains(&(shell_id as usize)), "no job: {job:?}");
            assert!(!job.contains(&(sleeper_id as usize)), "still in the job");
            // Not stdout, where the test harness writes too.
            writeln!(stderr(), "{shell_id} {sleeper_id}").unwrap();
            sleeper.wait().unwrap();
            return;
        }
        Ok(_) => return thread::sleep(Duration::from_secs(60)),
        Err(_) => {}
    }

    let mut bystander = start("sleeper", 0);
    let mut command = fake_git("", StopMode::KillTree);
    command.program = program.clone();
    command.args = ARGS.map(Into::into).into();
    command.env.push((ROLE.into(), "git".into()));
    let cancel = CancelToken::new();
    let (mut output, mut processes) = (String::new(), Vec::new());
    let result = command.stream(&cancel, |source, bytes| {
        if source == Source::Stderr {
            output.push_str(str::from_utf8(bytes).unwrap());
        }
        if output.ends_with('\n') && processes.is_empty() {
            // Opened while they run, so that no later process can take their pids.
            let pids = output.split_whitespace().map(|pid| pid.parse().unwrap());
            processes.extend(pids.map(|pid| open_process(pid, PROCESS_SYNCHRONIZE)));
            cancel.cancel();
        }
    });
    let bystander_status = bystander.try_wait();
    bystander.kill().unwrap();
    bystander.wait().unwrap();

    assert_eq!(result.unwrap_err(), GitError::Cancelled);
    assert_eq!(processes.len(), 2, "{output}");
    assert!(ends_soon(&processes[0]), "the shell still runs");
    assert!(ends_soon(&processes[1]), "its child still runs");
    assert_eq!(bystander_status.unwrap(), None, "the bystander ended");
}

/// Git cannot run before the hook returns, so the hook ends it, as another program could.
#[test]
#[cfg(windows)]
fn a_git_that_ended_before_the_host_answered_counts_as_started() {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::System::Threading::{
        PROCESS_SYNCHRONIZE, PROCESS_TERMINATE, TerminateProcess,
    };

    let mut command = fake_git("echo it ran", StopMode::KillTree);
    command.allowed_exit_codes = vec![7];
    command.on_started = Some(Box::new(|pid| {
        let git = open_process(pid, PROCESS_TERMINATE | PROCESS_SYNCHRONIZE);
        // SAFETY: the handle is open.
        assert_ne!(unsafe { TerminateProcess(git.as_raw_handle(), 7) }, 0);
        assert!(ends_soon(&git));
        Ok(())
    }));
    let output = command.run(&CancelToken::new()).unwrap();
    assert_eq!((output.exit_code, output.stdout), (7, Vec::new()));
}

#[cfg(windows)]
fn open_process(pid: u32, access: u32) -> std::os::windows::io::OwnedHandle {
    use std::os::windows::io::{FromRawHandle, OwnedHandle};
    use windows_sys::Win32::System::Threading::OpenProcess;
    // SAFETY: passes no memory.
    let handle = unsafe { OpenProcess(access, 0, pid) };
    assert!(!handle.is_null(), "{}", std::io::Error::last_os_error());
    // SAFETY: a new handle that nothing else owns.
    unsafe { OwnedHandle::from_raw_handle(handle) }
}

/// True when the process has ended within 5 s.
#[cfg(windows)]
fn ends_soon(process: &std::os::windows::io::OwnedHandle) -> bool {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::WAIT_OBJECT_0;
    use windows_sys::Win32::System::Threading::WaitForSingleObject;
    // SAFETY: the handle is open.
    unsafe { WaitForSingleObject(process.as_raw_handle(), 5000) == WAIT_OBJECT_0 }
}

/// The processes in the innermost job of this one.
#[cfg(windows)]
fn pids_in_own_job() -> Vec<usize> {
    use std::ptr::null_mut;
    use windows_sys::Win32::System::JobObjects::{
        JobObjectBasicProcessIdList, QueryInformationJobObject,
    };
    /// `JOBOBJECT_BASIC_PROCESS_ID_LIST` with room for more than one.
    #[repr(C)]
    struct List {
        assigned: u32,
        listed: u32,
        pids: [usize; 64],
    }
    let mut list = List {
        assigned: 0,
        listed: 0,
        pids: [0; 64],
    };
    let size = size_of::<List>() as u32;
    let place = (&raw mut list).cast();
    let class = JobObjectBasicProcessIdList;
    // SAFETY: `list` has the layout of this information class and the given size; no job means the caller's own.
    let result = unsafe { QueryInformationJobObject(null_mut(), class, place, size, null_mut()) };
    assert_ne!(result, 0, "{}", std::io::Error::last_os_error());
    list.pids[..list.listed as usize].to_vec()
}

// MARK: - Results

/// A failed host key also fails the read, and a merge writes its conflicts to stdout.
#[test]
fn a_failure_is_classified_by_the_first_class_that_fits() {
    use FailureClass::{Auth, Conflict, HostKey, IndexLock, NonFastForward, Other};
    let auth = "fatal: Authentication failed for 'https://h/'";
    let lock = "Unable to create '/r/.git/index.lock': File exists.";
    for (stderr, stdout, class) in [
        ("Host key verification failed.\r\n", "", HostKey),
        ("REMOTE HOST IDENTIFICATION HAS CHANGED!", "", HostKey),
        ("no matching host key type found.", "", HostKey),
        (lock, "", IndexLock),
        ("cannot open index.lock", "", Other),
        ("main -> main (non-fast-forward)", "", NonFastForward),
        ("! [rejected] main -> main", "", NonFastForward),
        ("Updates were rejected because", "", NonFastForward),
        ("Not possible to fast-forward", "", NonFastForward),
        (
            "Diverging branches can't be fast-forwarded",
            "",
            NonFastForward,
        ),
        ("", "CONFLICT (content): Merge conflict in a", Conflict),
        ("", "Automatic merge failed; fix conflicts", Conflict),
        ("error: could not apply 1234567", "", Conflict),
        ("you have unmerged files", "", Conflict),
        ("Unmerged paths:", "", Conflict),
        ("a: needs merge", "", Conflict),
        (auth, "", Auth),
        ("git@h: Permission denied (publickey).", "", Auth),
        ("could not read Username for 'https://h'", "", Auth),
        ("could not read Password for 'https://h'", "", Auth),
        ("terminal prompts disabled", "", Auth),
        ("remote: Invalid username or password.", "", Auth),
        ("fatal: Unable to get password from user", "", Auth),
        // Only the conflicts count on stdout.
        ("", auth, Other),
        ("", "Host key verification failed.", Other),
        ("", "", Other),
    ] {
        let found = FailureClass::of(stderr, stdout);
        assert_eq!(found, class, "{stderr:?} {stdout:?}");
    }
    // Each one hides those before it.
    let mut stderr = String::new();
    for (line, class) in [
        ("nothing known", Other),
        (auth, Auth),
        ("needs merge", Conflict),
        ("[rejected]", NonFastForward),
        (lock, IndexLock),
        ("Host key verification failed.", HostKey),
    ] {
        stderr = format!("{stderr}{line}\n");
        assert_eq!(FailureClass::of(&stderr, ""), class);
    }
}

#[test]
#[cfg(unix)]
fn a_failure_has_its_code_and_its_signal() {
    let run = |script| {
        let mut command = fake_git(script, StopMode::Interrupt);
        // A signal is never a result, whatever number it makes.
        command.allowed_exit_codes = vec![0, 137];
        command.run(&CancelToken::new())
    };
    let failed = |class, exit_code, signal, stderr_tail: &str| GitError::Failed {
        class,
        exit_code,
        signal,
        stderr_tail: stderr_tail.into(),
    };
    assert_eq!(run("exit 137").unwrap().exit_code, 137);
    assert_eq!(
        run("kill -KILL $$").unwrap_err(),
        failed(FailureClass::Other, 137, Some(9), "")
    );
    assert_eq!(
        run("echo 'CONFLICT (content)'; echo oops >&2; exit 1").unwrap_err(),
        failed(FailureClass::Conflict, 1, None, "oops\n")
    );
}

/// Git writes `$HEAD`, dots, and a line with a URL to stderr, `$BYTES` in all.
#[cfg(unix)]
fn run_with_stderr(head: &str, bytes: usize, exit_code: i32) -> Result<GitOutput, GitError> {
    let script = r#"
        my $last = "fatal: \x27https://user:pa/ss\@host/\x27 x\n";
        print STDERR $ENV{HEAD}, "." x ($ENV{BYTES} - length($ENV{HEAD}) - length($last)), $last;
        exit $ENV{EXIT}"#;
    let mut command = fake_git("", StopMode::Interrupt);
    command.program = "/usr/bin/perl".into();
    command.args = vec!["-e".into(), script.into()];
    command.env = vec![
        ("HEAD".into(), head.into()),
        ("BYTES".into(), bytes.to_string().into()),
        ("EXIT".into(), exit_code.to_string().into()),
    ];
    command.run(&CancelToken::new())
}

/// The class still comes from what is taken out of the tail.
#[test]
#[cfg(unix)]
fn a_stderr_tail_shows_no_url_credentials() {
    const TAIL_BYTES: usize = 8192;
    let shown = "fatal: 'https://host/' x\n";
    let fail = |head, bytes| match run_with_stderr(head, bytes, 1) {
        Err(GitError::Failed {
            class, stderr_tail, ..
        }) => (class, stderr_tail),
        other => panic!("{other:?}"),
    };
    // A full tail may start inside the user part of a URL.
    let head = "s3cr/et@h: Authentication failed\n";
    let (class, tail) = fail(head, TAIL_BYTES);
    assert_eq!(class, FailureClass::Auth);
    assert!(tail.starts_with("...") && tail.ends_with(shown), "{tail}");
    // The end of a longer one: a single line, so all of it could be a user part.
    assert_eq!(
        fail(head, 3 * TAIL_BYTES),
        (FailureClass::Other, String::new())
    );
    // Also in a result.
    let tail = run_with_stderr("s3cret\r", TAIL_BYTES, 0)
        .unwrap()
        .stderr_tail;
    assert!(tail.starts_with("...") && tail.ends_with(shown), "{tail}");
    // Not full, so nothing is missing before it.
    let tail = run_with_stderr("whole\n", TAIL_BYTES - 1, 0)
        .unwrap()
        .stderr_tail;
    assert!(tail.starts_with("whole\n.") && tail.ends_with(shown));
}

/// The exit code and the signal of a killed git.
const KILLED: (i32, Option<i32>) = if cfg!(windows) {
    (1, None)
} else {
    (137, Some(9))
};

/// Prints without an end.
const ENDLESS: &str = if cfg!(windows) {
    "for /l %i in (0,0,1) do @echo yes"
} else {
    "exec /usr/bin/yes"
};

#[test]
fn too_much_stdout_stops_git() {
    let mut command = fake_git(ENDLESS, StopMode::KillTree);
    command.max_stdout_bytes = Some(10_000);
    let mut delivered = 0;
    let result = command.stream(&CancelToken::new(), |_, bytes| delivered += bytes.len());
    let too_much = |limit| GitError::TooMuchOutput {
        limit,
        exit_code: KILLED.0,
    };
    assert_eq!(result.unwrap_err(), too_much(10_000));
    assert!(delivered <= 10_000, "{delivered}");

    // The limit itself is fine, and stderr does not count.
    let run = |limit| {
        let script = "echo to stderr 1>&2 && echo 12345";
        let mut command = fake_git(script, StopMode::KillTree);
        command.max_stdout_bytes = Some(limit);
        command.run(&CancelToken::new())
    };
    // `cmd` ends a line with two characters.
    let length = run(1000).unwrap().stdout.len();
    assert_eq!(run(length).unwrap().stdout.len(), length);
    let error = run(length - 1).unwrap_err();
    let limit = length - 1;
    // Git may have ended by itself before it was stopped.
    assert!(matches!(error, GitError::TooMuchOutput { limit: at, .. } if at == limit));
}

#[test]
#[cfg(unix)]
fn too_much_stdout_interrupts_git() {
    let mut command = fake_git(ENDLESS, StopMode::Interrupt);
    command.max_stdout_bytes = Some(10_000);
    let error = command.run(&CancelToken::new()).unwrap_err();
    let expected = GitError::TooMuchOutput {
        limit: 10_000,
        exit_code: 128 + libc::SIGINT,
    };
    assert_eq!(error, expected);
}

/// Runs this test again as git.
#[test]
fn an_empty_stdin_is_at_its_end() {
    use std::io::{Read, stdin};
    const INNER: &str = "HISTQ_TEST_STDIN";
    if env::var_os(INNER).is_some() {
        #[cfg(windows)]
        {
            use std::os::windows::io::AsRawHandle;
            unsafe extern "system" {
                fn GetFileType(file: *mut std::ffi::c_void) -> u32;
            }
            // Not a character device, which `isatty` takes for a terminal.
            const FILE_TYPE_PIPE: u32 = 3;
            // SAFETY: the handle is open.
            let file_type = unsafe { GetFileType(stdin().as_raw_handle()) };
            assert_eq!(file_type, FILE_TYPE_PIPE);
        }
        assert_eq!(stdin().read_to_end(&mut Vec::new()).unwrap(), 0);
        return;
    }
    let mut command = fake_git("", StopMode::KillTree);
    command.program = env::current_exe().unwrap();
    command.args = ["--exact", "an_empty_stdin_is_at_its_end"]
        .map(Into::into)
        .into();
    command.env.push((INNER.into(), "1".into()));
    command.timeout = Some(Duration::from_secs(20));
    assert_eq!(command.run(&CancelToken::new()).unwrap().exit_code, 0);
}

// MARK: - The finished report

/// Runs `command` and gives its error and its reports.
fn run_reported(
    mut command: GitCommand,
    cancel: &CancelToken,
    on_output: impl FnMut(Source, &[u8]),
) -> (Option<GitError>, Vec<Finished>) {
    let (sender, reports) = channel();
    command.on_finished = Some(Box::new(move |report| sender.send(report).unwrap()));
    let result = command.stream(cancel, on_output);
    (result.err(), reports.try_iter().collect())
}

#[test]
fn a_command_that_started_reports_its_finish_once() {
    let end = |reports: &[Finished]| match reports {
        [report] => (report.exit_code, report.signal),
        _ => panic!("{reports:?}"),
    };
    let new = CancelToken::new;
    let git = |script| fake_git(script, StopMode::KillTree);

    let (error, reports) = run_reported(git("exit 0"), &new(), |_, _| {});
    assert_eq!((error, end(&reports)), (None, (0, None)));
    let folder = env::temp_dir();
    let folder = folder.file_name().unwrap().to_str().unwrap();
    assert_eq!(reports[0].folder, folder);

    let (error, reports) = run_reported(git("exit 3"), &new(), |_, _| {});
    assert!(matches!(error, Some(GitError::Failed { exit_code: 3, .. })));
    assert_eq!(end(&reports), (3, None));

    let cancel = new();
    let (error, reports) = run_reported(git(ENDLESS), &cancel, |_, _| cancel.cancel());
    assert_eq!((error, end(&reports)), (Some(GitError::Cancelled), KILLED));

    let mut command = git(ENDLESS);
    command.timeout = Some(Duration::from_millis(300));
    let (error, reports) = run_reported(command, &new(), |_, _| {});
    assert_eq!((error, end(&reports)), (Some(GitError::Timeout), KILLED));
    let time = reports[0].time;
    assert!(time >= Duration::from_millis(300), "{time:?}");

    let mut command = git(ENDLESS);
    command.max_stdout_bytes = Some(10);
    let (error, reports) = run_reported(command, &new(), |_, _| {});
    let expected = Some(GitError::TooMuchOutput {
        limit: 10,
        exit_code: KILLED.0,
    });
    assert_eq!((error, end(&reports)), (expected, KILLED));

    let mut command = git(ENDLESS);
    command.on_started = Some(Box::new(|_| Err("no".into())));
    let (error, reports) = run_reported(command, &new(), |_, _| {});
    let expected = Some(GitError::HostFailed("no".into()));
    assert_eq!((error, end(&reports)), (expected, KILLED));

    // Never started.
    let (error, reports) = run_reported(git(ENDLESS), &cancel, |_, _| {});
    assert_eq!((error, reports), (Some(GitError::Cancelled), Vec::new()));
    let mut command = git(ENDLESS);
    command.program = env::temp_dir().join("histq-no-such-program");
    let (error, reports) = run_reported(command, &new(), |_, _| {});
    assert!(matches!(error, Some(GitError::LaunchFailed(_))));
    assert_eq!(reports, Vec::new());
}

#[test]
#[cfg(unix)]
fn a_report_names_only_the_verb() {
    let verb = |args: &[&str]| {
        let mut command = fake_git("", StopMode::Interrupt);
        command.program = "/usr/bin/true".into();
        command.cwd = "/".into();
        command.args = args.iter().map(Into::into).collect();
        let (_, reports) = run_reported(command, &CancelToken::new(), |_, _| {});
        assert_eq!(reports[0].folder, "-");
        reports[0].verb.clone()
    };
    assert_eq!(verb(&["status", "-z"]), "status");
    let options = [
        "-c",
        "a=secret",
        "--no-pager",
        "-C",
        "/secret",
        "--git-dir=/secret",
    ];
    let fetch = [&options[..], &["fetch", "https://secret"]].concat();
    assert_eq!(verb(&fetch), "fetch");
    // Without a verb: the first option, but not its value.
    assert_eq!(verb(&options), "-c");
    assert_eq!(verb(&["--version"]), "--version");
    assert_eq!(verb(&["--exec-path=/secret"]), "--exec-path");
    assert_eq!(verb(&["-c"]), "-c");
    assert_eq!(verb(&[]), "");
}

// MARK: - Several at once

/// Far more than the tests need. A git that nothing stops ends after it, so only the time tells that from a cancel.
const TOO_LONG: Duration = Duration::from_secs(20);

#[test]
fn a_cancel_ends_every_git_that_runs_together() {
    let endless = || {
        let mut command = fake_git(ENDLESS, StopMode::KillTree);
        command.timeout = Some(TOO_LONG);
        command
    };
    let start = Instant::now();
    let cancel = CancelToken::new();
    let (started, starts) = channel();
    let (ended, ends) = channel();
    let other = |token: &CancelToken| {
        let mut command = endless();
        let started = started.clone();
        command.on_started = Some(Box::new(move |_| {
            started.send(()).map_err(|error| error.to_string())
        }));
        let result = command.stream(token, |_, _| {});
        ended.send(result.as_ref().err().cloned()).unwrap();
        result
    };
    let result = run_together(
        &cancel,
        |token| {
            for _ in 0..2 {
                starts.recv_timeout(TOO_LONG).unwrap();
            }
            // The end of one git leaves the others within reach.
            fake_git("exit 0", StopMode::KillTree).run(token)?;
            let result = endless().stream(token, |_, _| cancel.cancel());
            // Before this read fails, which would stop them too.
            for _ in 0..2 {
                let error = ends.recv_timeout(TOO_LONG).unwrap();
                assert_eq!(error, Some(GitError::Cancelled));
            }
            result
        },
        other,
        other,
    );
    assert_eq!(result.unwrap_err(), GitError::Cancelled);
    let time = start.elapsed();
    assert!(time < TOO_LONG, "took {time:?}");
}

/// The error is that of the first one in order, which nothing but the caller's cancel stops, and not the earliest one.
#[test]
fn a_failure_stops_the_gits_after_it() {
    let late = |exit_code| {
        if cfg!(windows) {
            format!("ping -n 2 127.0.0.1 >nul& exit {exit_code}")
        } else {
            format!("/bin/sleep 0.5; exit {exit_code}")
        }
    };
    for (first, second, exit_code, stopped) in [
        ("exit 1", ENDLESS, 1, 2),
        (&late(1), "exit 2", 1, 1),
        (&late(0), "exit 2", 2, 1),
    ] {
        let start = Instant::now();
        let cancel = CancelToken::new();
        let (sender, errors) = channel();
        let run = |script| {
            let sender = sender.clone();
            move |token: &CancelToken| {
                let mut command = fake_git(script, StopMode::KillTree);
                command.timeout = Some(TOO_LONG);
                let result = command.stream(token, |_, _| {});
                sender.send(result.as_ref().err().cloned()).unwrap();
                result
            }
        };
        let error = run_together(&cancel, run(first), run(second), run(ENDLESS)).unwrap_err();
        let is_first =
            matches!(error, GitError::Failed { exit_code: code, .. } if code == exit_code);
        assert!(is_first, "{first}, {second}: {error:?}");
        // All of them have ended, and the caller's own token is as it was.
        let errors: Vec<_> = errors.try_iter().collect();
        let cancelled = |error: &&Option<GitError>| **error == Some(GitError::Cancelled);
        assert_eq!(errors.len(), 3, "{errors:?}");
        // More on a machine so loaded that the second one is not over before the late first one fails.
        let count = errors.iter().filter(cancelled).count();
        assert!(count >= stopped, "{errors:?}");
        assert!(!cancel.is_cancelled());
        let time = start.elapsed();
        assert!(time < TOO_LONG, "{first}, {second}: took {time:?}");
    }
}
