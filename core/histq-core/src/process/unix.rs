use super::{ExitStatus, GitCommand, Spawned};
use std::io::{self, PipeReader, PipeWriter, Read, Write};
use std::os::fd::{AsRawFd, RawFd};
use std::sync::Arc;
use std::thread::JoinHandle;

/// Git leads its own process group, as `Foundation.Process` starts it too, and `kill_tree` signals that group.
/// A process that left the group (a daemon that called `setsid`) is not signalled.
pub struct Process {
    pid: libc::pid_t,
}

impl Process {
    pub fn pid(&self) -> u32 {
        self.pid.cast_unsigned()
    }

    /// Git runs from the start; only Windows holds it back.
    pub fn proceed(&self) -> io::Result<()> {
        Ok(())
    }

    pub fn signal(&self, signal: i32) {
        // SAFETY: passes no memory; the caller holds the pid (see `Child`).
        unsafe { libc::kill(self.pid, signal) };
    }

    pub fn kill_tree(&self) {
        // SAFETY: passes no memory; the caller holds the pid, so the group with its number is git's.
        unsafe { libc::kill(-self.pid, libc::SIGKILL) };
    }

    /// Waits without reaping, so the pid stays git's until `release`.
    pub fn wait_for_exit(&self) {
        loop {
            // SAFETY: an all-zero siginfo_t is valid.
            let mut info: libc::siginfo_t = unsafe { std::mem::zeroed() };
            let id = self.pid.cast_unsigned();
            let options = libc::WEXITED | libc::WNOWAIT;
            // SAFETY: `info` is valid for the call.
            let result = unsafe { libc::waitid(libc::P_PID, id, &raw mut info, options) };
            if result == 0 || io::Error::last_os_error().kind() != io::ErrorKind::Interrupted {
                return;
            }
        }
    }

    /// Reaps git; its pid is free from here on.
    pub fn release(&self) -> ExitStatus {
        let mut status = 0;
        // SAFETY: `status` is valid for the call.
        while unsafe { libc::waitpid(self.pid, &raw mut status, 0) } != self.pid {
            if io::Error::last_os_error().kind() != io::ErrorKind::Interrupted {
                // The host reaped it (it ignores SIGCHLD), and the status is lost.
                return ExitStatus::Code(-1);
            }
        }
        if libc::WIFSIGNALED(status) {
            ExitStatus::Signal(libc::WTERMSIG(status))
        } else {
            ExitStatus::Code(libc::WEXITSTATUS(status))
        }
    }
}

/// Ends blocked pipe threads: each also polls the read end of a wake pipe, whose write end closes at the end.
pub struct Pipes(Option<(Arc<PipeReader>, PipeWriter)>);

impl Pipes {
    pub fn new() -> Self {
        Self(None)
    }

    pub fn open(&mut self) -> io::Result<()> {
        let (wake, keep) = io::pipe()?;
        self.0 = Some((Arc::new(wake), keep));
        Ok(())
    }

    fn wake(&self) -> Arc<PipeReader> {
        self.0.as_ref().expect("opened first").0.clone()
    }

    pub fn reader(&self, pipe: PipeReader) -> Reader {
        Reader {
            pipe,
            wake: self.wake(),
        }
    }

    pub fn writer(&self, pipe: PipeWriter) -> io::Result<Writer> {
        let fd = pipe.as_raw_fd();
        // A write to a git that already exited gives an error instead of ending the app.
        #[cfg(target_os = "macos")]
        // SAFETY: `fd` is open, and the command takes an int.
        check(unsafe { libc::fcntl(fd, libc::F_SETNOSIGPIPE, 1) })?;
        // Non-blocking, or one long write could not be given up.
        // SAFETY: `fd` is open, and the command takes an int. A new pipe has no other status flag to keep.
        check(unsafe { libc::fcntl(fd, libc::F_SETFL, libc::O_NONBLOCK) })?;
        Ok(Writer {
            pipe,
            wake: self.wake(),
        })
    }
}

pub fn end_pipe_threads(pipes: &mut Pipes, threads: impl Iterator<Item = JoinHandle<()>>) {
    pipes.0 = None;
    for thread in threads {
        let _ = thread.join();
    }
}

pub struct Reader {
    pipe: PipeReader,
    wake: Arc<PipeReader>,
}

impl Reader {
    /// 0 at the end of the output, or when the run is over.
    pub fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        loop {
            if !wait_ready(self.pipe.as_raw_fd(), libc::POLLIN, &self.wake)? {
                return Ok(0);
            }
            match self.pipe.read(buffer) {
                Err(error) if error.kind() == io::ErrorKind::Interrupted => {}
                result => return result,
            }
        }
    }
}

pub struct Writer {
    pipe: PipeWriter,
    wake: Arc<PipeReader>,
}

impl Writer {
    /// Writes everything and closes the pipe.
    pub fn write_all(mut self, mut bytes: &[u8]) -> io::Result<()> {
        #[cfg(not(target_os = "macos"))]
        block_sigpipe();
        while !bytes.is_empty() && wait_ready(self.pipe.as_raw_fd(), libc::POLLOUT, &self.wake)? {
            match self.pipe.write(bytes) {
                Ok(count) => bytes = &bytes[count..],
                Err(error)
                    if matches!(
                        error.kind(),
                        io::ErrorKind::Interrupted | io::ErrorKind::WouldBlock
                    ) => {}
                Err(error) => return Err(error),
            }
        }
        Ok(())
    }
}

/// Blocks SIGPIPE on this thread, which only writes git's stdin and then ends.
#[cfg(not(target_os = "macos"))]
fn block_sigpipe() {
    // SAFETY: `set` is valid for every call, and `sigemptyset` initializes it.
    unsafe {
        let mut set: libc::sigset_t = std::mem::zeroed();
        libc::sigemptyset(&raw mut set);
        libc::sigaddset(&raw mut set, libc::SIGPIPE);
        libc::pthread_sigmask(libc::SIG_BLOCK, &raw const set, std::ptr::null_mut());
    }
}

/// Waits until `fd` has an event; false when the run is over.
fn wait_ready(fd: RawFd, events: i16, wake: &PipeReader) -> io::Result<bool> {
    let poll_fd = |fd, events| libc::pollfd {
        fd,
        events,
        revents: 0,
    };
    let mut fds = [poll_fd(fd, events), poll_fd(wake.as_raw_fd(), libc::POLLIN)];
    loop {
        // SAFETY: `fds` holds two valid entries.
        match check(unsafe { libc::poll(fds.as_mut_ptr(), 2, -1) }) {
            Ok(()) => return Ok(fds[1].revents == 0),
            Err(error) if error.kind() == io::ErrorKind::Interrupted => {}
            Err(error) => return Err(error),
        }
    }
}

fn check(result: i32) -> io::Result<()> {
    if result == -1 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}

/// `std` leaks every descriptor of the app that is not close-on-exec into git, and from there into long-lived ssh
/// masters. Here only the three standard streams get through.
pub fn spawn(command: &GitCommand) -> io::Result<Spawned> {
    use std::ffi::CString;
    use std::os::fd::OwnedFd;
    use std::os::unix::ffi::OsStrExt;
    use std::ptr::null_mut;

    #[cfg(target_os = "macos")]
    const CLOSE_OTHERS: libc::c_int = libc::POSIX_SPAWN_CLOEXEC_DEFAULT;
    /// A file action does it there.
    #[cfg(not(target_os = "macos"))]
    const CLOSE_OTHERS: libc::c_int = 0;

    /// posix_spawn's functions return the error instead of setting errno.
    fn ok(error: i32) -> io::Result<()> {
        if error == 0 {
            Ok(())
        } else {
            Err(io::Error::from_raw_os_error(error))
        }
    }

    struct Attributes(libc::posix_spawnattr_t);
    impl Drop for Attributes {
        fn drop(&mut self) {
            // SAFETY: a valid place; the call does nothing to a value that is still zero.
            unsafe { libc::posix_spawnattr_destroy(&raw mut self.0) };
        }
    }
    struct Actions(libc::posix_spawn_file_actions_t);
    impl Drop for Actions {
        fn drop(&mut self) {
            // SAFETY: a valid place; the call does nothing to a value that is still zero.
            unsafe { libc::posix_spawn_file_actions_destroy(&raw mut self.0) };
        }
    }

    /// In an app without standard streams a pipe can get one of their numbers, and setting up another stream
    /// would then replace it. A clone never has a number below 3.
    fn above_streams(fd: OwnedFd) -> io::Result<OwnedFd> {
        if fd.as_raw_fd() < 3 {
            fd.try_clone()
        } else {
            Ok(fd)
        }
    }

    fn null_terminated(strings: &[CString]) -> Vec<*mut libc::c_char> {
        let pointers = strings.iter().map(|string| string.as_ptr().cast_mut());
        pointers.chain([null_mut()]).collect()
    }

    // The error of a string with a NUL byte does not show the string.
    let program = CString::new(command.program.as_os_str().as_bytes())?;
    let cwd = CString::new(command.cwd.as_os_str().as_bytes())?;
    let mut args = vec![program.clone()];
    for arg in &command.args {
        args.push(CString::new(arg.as_bytes())?);
    }
    let mut env = Vec::new();
    for (name, value) in &command.env {
        let entry = [name.as_bytes(), b"=", value.as_bytes()].concat();
        env.push(CString::new(entry)?);
    }

    let pipes = super::StandardPipes::new(command)?;
    let (stdin, our_stdin) = pipes.stdin.unzip();
    let stdin = stdin.map(|pipe| above_streams(pipe.into())).transpose()?;
    let stdout = above_streams(pipes.stdout.1.into())?;
    let (our_stderr, stderr) = pipes.stderr.unzip();
    let stderr = stderr.map(|pipe| above_streams(pipe.into())).transpose()?;

    // SAFETY: a pointer or a plain struct, for which zero is a valid value.
    let mut actions = Actions(unsafe { std::mem::zeroed() });
    // SAFETY: a valid place for the new value.
    ok(unsafe { libc::posix_spawn_file_actions_init(&raw mut actions.0) })?;
    // SAFETY: as above.
    let mut attributes = Attributes(unsafe { std::mem::zeroed() });
    // SAFETY: a valid place for the new value.
    ok(unsafe { libc::posix_spawnattr_init(&raw mut attributes.0) })?;
    let mut pid = 0;
    // SAFETY: `actions` and `attributes` are initialized; the strings, pointer arrays and descriptors outlive the
    // calls that get them, and both arrays end with a null pointer.
    unsafe {
        let actions = &raw mut actions.0;
        ok(match &stdin {
            Some(pipe) => libc::posix_spawn_file_actions_adddup2(actions, pipe.as_raw_fd(), 0),
            None => {
                let path = c"/dev/null".as_ptr();
                libc::posix_spawn_file_actions_addopen(actions, 0, path, libc::O_RDONLY, 0)
            }
        })?;
        ok(libc::posix_spawn_file_actions_adddup2(
            actions,
            stdout.as_raw_fd(),
            1,
        ))?;
        ok(match &stderr {
            Some(pipe) => libc::posix_spawn_file_actions_adddup2(actions, pipe.as_raw_fd(), 2),
            None => {
                let path = c"/dev/null".as_ptr();
                libc::posix_spawn_file_actions_addopen(actions, 2, path, libc::O_WRONLY, 0)
            }
        })?;
        ok(libc::posix_spawn_file_actions_addchdir_np(
            actions,
            cwd.as_ptr(),
        ))?;
        #[cfg(not(target_os = "macos"))]
        ok(libc::posix_spawn_file_actions_addclosefrom_np(actions, 3))?;

        // The app may ignore or block signals; git starts with neither.
        let attributes = &raw mut attributes.0;
        let mut signals: libc::sigset_t = std::mem::zeroed();
        libc::sigemptyset(&raw mut signals);
        ok(libc::posix_spawnattr_setsigmask(
            attributes,
            &raw const signals,
        ))?;
        libc::sigfillset(&raw mut signals);
        ok(libc::posix_spawnattr_setsigdefault(
            attributes,
            &raw const signals,
        ))?;
        ok(libc::posix_spawnattr_setpgroup(attributes, 0))?;
        let flags = CLOSE_OTHERS
            | libc::POSIX_SPAWN_SETPGROUP
            | libc::POSIX_SPAWN_SETSIGDEF
            | libc::POSIX_SPAWN_SETSIGMASK;
        ok(libc::posix_spawnattr_setflags(attributes, flags as i16))?;

        ok(libc::posix_spawn(
            &raw mut pid,
            program.as_ptr(),
            actions,
            attributes,
            null_terminated(&args).as_ptr(),
            null_terminated(&env).as_ptr(),
        ))?;
    }
    Ok(Spawned {
        process: Process { pid },
        stdin: our_stdin,
        stdout: pipes.stdout.0,
        stderr: our_stderr,
    })
}
