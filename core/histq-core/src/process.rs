//! Runs git as a child process: an argv array (never a shell), a complete environment, stdout and stderr drained
//! concurrently, a bounded tail of each, an optional timeout, and cancellation from any thread.
//!
//! A command blocks the thread that runs it. That thread handles everything the command reports; helper threads
//! read the pipes, write stdin and wait for the exit, and all of them have ended when the call returns.

use std::ffi::OsString;
use std::io;
use std::path::PathBuf;
use std::sync::mpsc::{Receiver, RecvTimeoutError, SyncSender, sync_channel};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, PoisonError};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};

const TAIL_BYTES: usize = 8 * 1024;
/// How long an interrupted git may go on before it gets SIGTERM.
#[cfg(unix)]
const INTERRUPT_GRACE: Duration = Duration::from_secs(3);
/// How long the pipes may stay open after git exited: a grandchild (an ssh ControlMaster, a credential helper) can
/// hold them for hours.
const EOF_GRACE: Duration = Duration::from_secs(2);
const READ_BYTES: usize = 64 * 1024;
/// How long a reader lets the pipe fill after a small read that came at once. Git writes a log commit by commit, and
/// spends a quarter more CPU time when every write wakes a reader. macOS takes about 300 us for it, in which a log writes
/// 12 KB. None on Windows: a pipe holds 4 KB there, which git fills long before a sleep ends.
const READ_PAUSE: Duration = Duration::from_micros(if cfg!(windows) { 0 } else { 200 });
/// After a read of this size there is no pause: git fills the pipe fast enough. More than the 12 KB of a log, or only
/// every second read would get a pause.
const SMALL_READ: usize = 16 * 1024;
/// macOS stretches the sleeps of a background app to 2 to 13 ms, while git waits at a full pipe. After a pause longer
/// than this, the next one comes `LATE_PAUSE_GAP` times its length later.
const LATE_PAUSE: Duration = Duration::from_millis(1);
const LATE_PAUSE_GAP: u32 = 20;
/// Output reads waiting for the caller. A slow caller slows git down instead of growing the memory.
const QUEUED_READS: usize = 16;
/// The most reads that can still bring output of git itself once its exit was seen: the queued ones, and for each pipe
/// the one its reader holds and one for what the pipe holds.
const READS_LEFT_AT_EXIT: usize = QUEUED_READS + 4;

/// How a cancelled or timed-out git is stopped. The caller chooses, not the OS.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum StopMode {
    /// SIGINT to git alone, then SIGTERM after 3 s if it still runs. Its children are never signalled, so ssh
    /// masters and credential daemons survive.
    #[cfg(unix)]
    Interrupt,
    /// Git and every process it started, at once.
    KillTree,
}

/// Why a git command failed. No case holds an argument or an environment value.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum GitError {
    Cancelled,
    /// The command ran longer than its timeout.
    Timeout,
    /// The executable could not be started.
    LaunchFailed(String),
    /// The `on_started` hook failed, so the command was killed.
    HostFailed(String),
    /// Git ended with a code that is not allowed: 128 + the signal number when a signal ended it. The tails are the
    /// last 8 KB of each stream, invalid UTF-8 replaced: a merge reports its conflicts on stdout.
    Failed {
        exit_code: i32,
        stdout_tail: String,
        stderr_tail: String,
    },
}

/// The outcome of a command that exited with an allowed code.
#[derive(Clone, Debug)]
pub struct GitOutput {
    pub exit_code: i32,
    /// Everything git wrote to stdout; empty when it was streamed.
    pub stdout: Vec<u8>,
    /// The last 8 KB of stderr, invalid UTF-8 replaced.
    pub stderr_tail: String,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Source {
    Stdout,
    Stderr,
}

/// Gets git's pid; an error kills git and fails the command.
pub type StartedHook = Box<dyn FnOnce(u32) -> Result<(), String> + Send>;

/// One git command. It has no `Debug`, because its arguments and environment can hold secrets.
pub struct GitCommand {
    /// An absolute path.
    pub program: PathBuf,
    pub args: Vec<OsString>,
    pub cwd: PathBuf,
    /// The complete environment: nothing is inherited.
    pub env: Vec<(OsString, OsString)>,
    /// `None` gives git an empty stdin.
    pub stdin: Option<Vec<u8>>,
    pub timeout: Option<Duration>,
    pub allowed_exit_codes: Vec<i32>,
    pub stop_mode: StopMode,
    /// Called on the running thread once git has started, before its stdin is written and its output read. The pid
    /// stays git's until the hook returns, also when git has already exited.
    pub on_started: Option<StartedHook>,
}

impl GitCommand {
    pub fn new(program: impl Into<PathBuf>, cwd: impl Into<PathBuf>, stop_mode: StopMode) -> Self {
        Self {
            program: program.into(),
            args: Vec::new(),
            cwd: cwd.into(),
            env: Vec::new(),
            stdin: None,
            timeout: None,
            allowed_exit_codes: vec![0],
            stop_mode,
            on_started: None,
        }
    }

    /// Runs the command to its end and collects its stdout.
    pub fn run(self, cancel: &CancelToken) -> Result<GitOutput, GitError> {
        let mut stdout = Vec::new();
        let output = self.stream(cancel, |source, bytes| {
            if source == Source::Stdout {
                stdout.extend_from_slice(bytes);
            }
        })?;
        Ok(GitOutput { stdout, ..output })
    }

    /// Runs the command to its end and hands its output to `on_output` as it arrives, up to 64 KB at a time and cut
    /// anywhere. Nothing is delivered once the command is being stopped. The timeout is checked between two calls of
    /// `on_output`, so that must not block for long.
    ///
    /// Returns once git exited and both pipes closed, or 2 s after the exit when another process still holds one. The
    /// time `on_output` takes for git's own last output does not count, so a slow caller still gets all of it.
    pub fn stream(
        mut self,
        cancel: &CancelToken,
        mut on_output: impl FnMut(Source, &[u8]),
    ) -> Result<GitOutput, GitError> {
        if cancel.is_cancelled() {
            return Err(GitError::Cancelled);
        }
        let launch_failed = |error: io::Error| GitError::LaunchFailed(error.to_string());
        let spawned = sys::spawn(&self).map_err(launch_failed)?;
        let mut timeout_at = self
            .timeout
            .and_then(|timeout| Instant::now().checked_add(timeout));
        let mut run = Run::new(spawned.process, self.stop_mode, cancel);
        cancel.attach(&run.child);
        if let Some(hook) = self.on_started.take()
            && let Err(message) = hook(run.child.process.pid())
        {
            return Err(if cancel.is_cancelled() {
                GitError::Cancelled
            } else {
                GitError::HostFailed(message)
            });
        }
        let stdin = spawned.stdin.zip(self.stdin.take());
        let events = run
            .start(spawned.stdout, spawned.stderr, stdin)
            .map_err(launch_failed)?;

        let (mut stdout_tail, mut stderr_tail) = (Vec::new(), Vec::new());
        let mut open_pipes = 2;
        let mut timed_out = false;
        let mut grace_end = None;
        let mut reads_left = READS_LEFT_AT_EXIT;
        // Once git is gone, a stopped command waits for no more output: nobody gets it.
        while grace_end.is_none() || (open_pipes > 0 && !run.child.is_stopping()) {
            let deadline = grace_end.or(timeout_at);
            let now = Instant::now();
            if deadline.is_some_and(|deadline| deadline <= now) {
                if grace_end.is_some() {
                    break;
                }
                timeout_at = None;
                // A git that ended while `on_output` was busy is not late.
                if !run.child.has_exited() {
                    timed_out = true;
                    run.child.stop();
                }
                continue;
            }
            let wait = deadline.map_or(Duration::MAX, |deadline| deadline - now);
            match events.recv_timeout(wait) {
                Ok(Event::Output(source, bytes)) => {
                    match source {
                        Source::Stdout => append_tail(&mut stdout_tail, &bytes),
                        Source::Stderr => append_tail(&mut stderr_tail, &bytes),
                    }
                    if !run.child.is_stopping() {
                        let called = Instant::now();
                        on_output(source, &bytes);
                        // Only while the output can be git's own: a grandchild that keeps writing must not keep a slow
                        // caller here.
                        if let Some(end) = &mut grace_end
                            && reads_left > 0
                        {
                            reads_left -= 1;
                            *end += called.elapsed();
                        }
                    }
                }
                Ok(Event::Eof) => open_pipes -= 1,
                Ok(Event::Exited) => grace_end = Some(Instant::now() + EOF_GRACE),
                Err(RecvTimeoutError::Timeout) => {}
                // Not reachable: the waiting thread always reports the exit first.
                Err(RecvTimeoutError::Disconnected) => break,
            }
        }
        // Closing the channel first lets a reader that waits for room in it end.
        drop(events);
        let status = run.finish();

        if cancel.is_cancelled() {
            return Err(GitError::Cancelled);
        }
        if timed_out {
            return Err(GitError::Timeout);
        }
        let text = |tail: Vec<u8>| String::from_utf8_lossy(&tail).into_owned();
        let stderr_tail = text(stderr_tail);
        let exit_code = match status {
            ExitStatus::Code(exit_code) if self.allowed_exit_codes.contains(&exit_code) => {
                return Ok(GitOutput {
                    exit_code,
                    stdout: Vec::new(),
                    stderr_tail,
                });
            }
            ExitStatus::Code(exit_code) => exit_code,
            #[cfg(unix)]
            ExitStatus::Signal(signal) => 128 + signal,
        };
        Err(GitError::Failed {
            exit_code,
            stdout_tail: text(stdout_tail),
            stderr_tail,
        })
    }
}

fn append_tail(tail: &mut Vec<u8>, bytes: &[u8]) {
    tail.extend_from_slice(&bytes[bytes.len().saturating_sub(TAIL_BYTES)..]);
    if tail.len() > TAIL_BYTES {
        tail.drain(..tail.len() - TAIL_BYTES);
    }
}

/// Cancels the commands run with it, one at a time: the one that runs now and every later one. Clones are the same
/// token. `cancel` works from any thread, any number of times, before, during and after a command.
#[derive(Clone, Default)]
pub struct CancelToken(Arc<Mutex<TokenState>>);

#[derive(Default)]
struct TokenState {
    cancelled: bool,
    running: Option<Arc<Child>>,
}

impl CancelToken {
    pub fn new() -> Self {
        Self::default()
    }

    /// Does not wait for git's end; the running command ends with `GitError::Cancelled` when git is gone. On Windows
    /// this call itself ends the process tree, with at least two snapshots of all processes, and holds the locks of
    /// the token and the child meanwhile: not for a UI thread.
    pub fn cancel(&self) {
        let mut state = lock(&self.0);
        state.cancelled = true;
        if let Some(child) = &state.running {
            child.stop();
        }
    }

    pub fn is_cancelled(&self) -> bool {
        lock(&self.0).cancelled
    }

    /// A cancel that came while git was starting takes effect here.
    fn attach(&self, child: &Arc<Child>) {
        let mut state = lock(&self.0);
        if state.cancelled {
            child.stop();
        }
        state.running = Some(child.clone());
    }

    fn detach(&self) {
        lock(&self.0).running = None;
    }
}

/// No lock here guards anything a panic can leave half done.
fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

enum Event {
    Output(Source, Vec<u8>),
    Eof,
    Exited,
}

enum ExitStatus {
    Code(i32),
    #[cfg(unix)]
    Signal(i32),
}

/// The process as the threads share it. It is signalled only under the `state` lock and before `released`: until
/// then its pid cannot belong to another process.
struct Child {
    process: sys::Process,
    stop_mode: StopMode,
    state: Mutex<ChildState>,
    exited: Condvar,
}

#[derive(Default)]
struct ChildState {
    stopping: bool,
    exited: bool,
    released: bool,
}

impl Child {
    /// Stops git as its stop mode says; the first call counts.
    fn stop(self: &Arc<Self>) {
        let mut state = lock(&self.state);
        if state.stopping || state.released {
            return;
        }
        state.stopping = true;
        match self.stop_mode {
            #[cfg(unix)]
            StopMode::Interrupt if state.exited => {}
            #[cfg(unix)]
            StopMode::Interrupt => {
                self.process.signal(libc::SIGINT);
                let child = self.clone();
                // Without this thread git still got its SIGINT.
                let _ = spawn_thread("histq-git-stop", move || child.terminate_after_grace());
            }
            // Also after git itself exited: a process it started may still hold the pipes.
            StopMode::KillTree => self.process.kill_tree(),
        }
    }

    #[cfg(unix)]
    fn terminate_after_grace(&self) {
        let (state, _) = self
            .exited
            .wait_timeout_while(lock(&self.state), INTERRUPT_GRACE, |state| !state.exited)
            .unwrap_or_else(PoisonError::into_inner);
        if !state.exited && !state.released {
            self.process.signal(libc::SIGTERM);
        }
    }

    fn has_exited(&self) -> bool {
        lock(&self.state).exited
    }

    fn is_stopping(&self) -> bool {
        lock(&self.state).stopping
    }
}

/// One run of a command. Dropping it early (a failed hook, a panic in the caller's code) kills git and its children,
/// so no path leaves a process or a thread behind.
struct Run<'a> {
    child: Arc<Child>,
    cancel: &'a CancelToken,
    pipes: sys::Pipes,
    pipe_threads: Vec<JoinHandle<()>>,
    exit_thread: Option<JoinHandle<()>>,
    finished: bool,
}

impl<'a> Run<'a> {
    fn new(process: sys::Process, stop_mode: StopMode, cancel: &'a CancelToken) -> Self {
        Self {
            child: Arc::new(Child {
                process,
                stop_mode,
                state: Mutex::default(),
                exited: Condvar::new(),
            }),
            cancel,
            pipes: sys::Pipes::new(),
            pipe_threads: Vec::new(),
            exit_thread: None,
            finished: false,
        }
    }

    /// Lets git proceed and starts the threads that report to the returned channel.
    fn start(
        &mut self,
        stdout: io::PipeReader,
        stderr: io::PipeReader,
        stdin: Option<(io::PipeWriter, Vec<u8>)>,
    ) -> io::Result<Receiver<Event>> {
        let (sender, events) = sync_channel(QUEUED_READS);
        self.pipes.open()?;
        {
            let state = lock(&self.child.state);
            if !state.stopping {
                self.child.process.proceed()?;
            }
        }
        for (source, pipe) in [(Source::Stdout, stdout), (Source::Stderr, stderr)] {
            let pipe = self.pipes.reader(pipe);
            let sender = sender.clone();
            let body = move || read_all(pipe, source, &sender);
            self.pipe_threads
                .push(spawn_thread("histq-git-read", body)?);
        }
        if let Some((pipe, bytes)) = stdin {
            let pipe = self.pipes.writer(pipe)?;
            // On its own thread: git may read its input only after writing output. A failed write is git's to
            // report: it exited or closed its stdin.
            let body = move || drop(pipe.write_all(&bytes));
            self.pipe_threads
                .push(spawn_thread("histq-git-write", body)?);
        }
        let child = self.child.clone();
        self.exit_thread = Some(spawn_thread("histq-git-wait", move || {
            child.process.wait_for_exit();
            lock(&child.state).exited = true;
            child.exited.notify_all();
            let _ = sender.send(Event::Exited);
        })?);
        Ok(events)
    }

    /// Ends the threads and releases the process, which has exited or was killed. The caller has dropped the channel.
    fn finish(&mut self) -> ExitStatus {
        self.finished = true;
        sys::end_pipe_threads(&mut self.pipes, self.pipe_threads.drain(..));
        // Before the release: this thread waits for the pid.
        if let Some(thread) = self.exit_thread.take() {
            let _ = thread.join();
        }
        let mut state = lock(&self.child.state);
        if state.stopping && self.child.stop_mode == StopMode::KillTree {
            // Catches a child that git started just while the first kill went through its processes.
            self.child.process.kill_tree();
        }
        let status = self.child.process.release();
        state.released = true;
        drop(state);
        self.cancel.detach();
        status
    }
}

impl Drop for Run<'_> {
    fn drop(&mut self) {
        if !self.finished {
            let mut state = lock(&self.child.state);
            state.stopping = true;
            self.child.process.kill_tree();
            drop(state);
            self.finish();
        }
    }
}

fn read_all(mut pipe: sys::Reader, source: Source, sender: &SyncSender<Event>) {
    let mut buffer = vec![0; READ_BYTES];
    let mut asked = Instant::now();
    let mut next_pause = asked;
    while let Ok(count @ 1..) = pipe.read(&mut buffer) {
        let is_burst = count < SMALL_READ && asked.elapsed() < READ_PAUSE;
        let output = Event::Output(source, buffer[..count].to_vec());
        if sender.send(output).is_err() {
            return;
        }
        asked = Instant::now();
        // Only here, with nothing in hand: what was read is on its way, and `READS_LEFT_AT_EXIT` stays right.
        if is_burst && asked >= next_pause {
            thread::sleep(READ_PAUSE);
            let paused = asked.elapsed();
            asked += paused;
            if paused > LATE_PAUSE {
                next_pause = asked + paused * LATE_PAUSE_GAP;
            }
        }
    }
    let _ = sender.send(Event::Eof);
}

fn spawn_thread(name: &str, body: impl FnOnce() + Send + 'static) -> io::Result<JoinHandle<()>> {
    thread::Builder::new().name(name.into()).spawn(body)
}

/// What `sys::spawn` returns: the process and our ends of its pipes.
struct Spawned {
    process: sys::Process,
    stdin: Option<io::PipeWriter>,
    stdout: io::PipeReader,
    stderr: io::PipeReader,
}

/// Git's ends of its pipes and ours.
struct StandardPipes {
    stdin: Option<(io::PipeReader, io::PipeWriter)>,
    stdout: (io::PipeReader, io::PipeWriter),
    stderr: (io::PipeReader, io::PipeWriter),
}

impl StandardPipes {
    fn new(command: &GitCommand) -> io::Result<Self> {
        Ok(Self {
            stdin: match command.stdin {
                Some(_) => Some(io::pipe()?),
                None => None,
            },
            stdout: io::pipe()?,
            stderr: io::pipe()?,
        })
    }
}

/// Starts git where `std` can do it as we need it.
#[cfg(not(target_os = "macos"))]
fn std_spawn(
    command: &GitCommand,
    configure: impl FnOnce(&mut std::process::Command),
    process: impl FnOnce(std::process::Child) -> sys::Process,
) -> io::Result<Spawned> {
    use std::process::Stdio;
    let pipes = StandardPipes::new(command)?;
    let (stdin, our_stdin) = pipes.stdin.unzip();
    let mut std = std::process::Command::new(&command.program);
    std.args(&command.args)
        .current_dir(&command.cwd)
        .env_clear()
        .envs(command.env.iter().map(|(name, value)| (name, value)))
        .stdin(stdin.map_or_else(Stdio::null, Stdio::from))
        .stdout(pipes.stdout.1)
        .stderr(pipes.stderr.1);
    configure(&mut std);
    Ok(Spawned {
        process: process(std.spawn()?),
        stdin: our_stdin,
        stdout: pipes.stdout.0,
        stderr: pipes.stderr.0,
    })
}

#[cfg(unix)]
mod sys {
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
            while !bytes.is_empty() && wait_ready(self.pipe.as_raw_fd(), libc::POLLOUT, &self.wake)?
            {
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

    #[cfg(not(target_os = "macos"))]
    pub fn spawn(command: &GitCommand) -> io::Result<Spawned> {
        use std::os::unix::process::CommandExt;
        super::std_spawn(
            command,
            |std| {
                std.process_group(0);
            },
            |child| Process {
                pid: child.id().cast_signed(),
            },
        )
    }

    /// `std` leaks every descriptor of the app that is not close-on-exec into git, and from there into long-lived ssh
    /// masters. `POSIX_SPAWN_CLOEXEC_DEFAULT` lets only the three standard streams through.
    #[cfg(target_os = "macos")]
    pub fn spawn(command: &GitCommand) -> io::Result<Spawned> {
        use std::ffi::CString;
        use std::os::fd::OwnedFd;
        use std::os::unix::ffi::OsStrExt;
        use std::ptr::null_mut;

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
                // SAFETY: a valid place; the call refuses a value that is still null.
                unsafe { libc::posix_spawnattr_destroy(&raw mut self.0) };
            }
        }
        struct Actions(libc::posix_spawn_file_actions_t);
        impl Drop for Actions {
            fn drop(&mut self) {
                // SAFETY: a valid place; the call refuses a value that is still null.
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
        let stderr = above_streams(pipes.stderr.1.into())?;

        let mut actions = Actions(null_mut());
        // SAFETY: a valid place for the new value.
        ok(unsafe { libc::posix_spawn_file_actions_init(&raw mut actions.0) })?;
        let mut attributes = Attributes(null_mut());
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
            ok(libc::posix_spawn_file_actions_adddup2(
                actions,
                stderr.as_raw_fd(),
                2,
            ))?;
            ok(libc::posix_spawn_file_actions_addchdir_np(
                actions,
                cwd.as_ptr(),
            ))?;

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
            let flags = libc::POSIX_SPAWN_CLOEXEC_DEFAULT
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
            stderr: pipes.stderr.0,
        })
    }
}

#[cfg(windows)]
mod sys {
    use super::{ExitStatus, GitCommand, Spawned};
    use std::io::{self, PipeReader, PipeWriter, Read, Write};
    use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};
    use std::os::windows::process::CommandExt;
    use std::ptr::{null, null_mut};
    use std::sync::{Mutex, OnceLock};
    use std::thread::{self, JoinHandle};
    use std::time::Duration;
    use windows_sys::Wdk::System::Threading::{NtQueryInformationProcess, ProcessBasicInformation};
    use windows_sys::Win32::Foundation::{FILETIME, HANDLE, INVALID_HANDLE_VALUE, WAIT_OBJECT_0};
    use windows_sys::Win32::System::Diagnostics::ToolHelp::{
        CreateToolhelp32Snapshot, PROCESSENTRY32W, Process32FirstW, Process32NextW,
        TH32CS_SNAPPROCESS,
    };
    use windows_sys::Win32::System::IO::CancelSynchronousIo;
    use windows_sys::Win32::System::JobObjects::{
        AssignProcessToJobObject, CreateJobObjectW, JOB_OBJECT_LIMIT_BREAKAWAY_OK,
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION, JobObjectExtendedLimitInformation,
        SetInformationJobObject, TerminateJobObject,
    };
    use windows_sys::Win32::System::Threading::{
        CREATE_NO_WINDOW, CREATE_SUSPENDED, GetExitCodeProcess, GetProcessTimes, INFINITE,
        OpenProcess, PROCESS_BASIC_INFORMATION, PROCESS_QUERY_LIMITED_INFORMATION,
        PROCESS_TERMINATE, TerminateProcess, WaitForSingleObject,
    };

    /// The most snapshots one `kill_tree` takes. Two are enough unless a process starts another during the walk.
    const MAX_WALKS: usize = 8;

    // Resumes every thread of a process. `std` does not give out the main thread's handle that `ResumeThread` needs.
    #[link(name = "ntdll", kind = "raw-dylib")]
    unsafe extern "system" {
        fn NtResumeProcess(process: HANDLE) -> i32;
    }

    /// Git starts suspended and enters its own job only in `proceed`, after the host's hook: Windows refuses to put a
    /// process that already has a job into a host job that holds other processes, while a new job can always nest in
    /// the host's. As git cannot run before that, a child is outside the jobs only when it was started to leave them.
    pub struct Process {
        pid: u32,
        handle: OwnedHandle,
        job: OnceLock<OwnedHandle>,
        /// What `kill_tree` found. Kept for its second call, which then also finds the late children of these.
        descendants: Mutex<Vec<Descendant>>,
    }

    impl Process {
        pub fn pid(&self) -> u32 {
            self.pid
        }

        pub fn proceed(&self) -> io::Result<()> {
            // SAFETY: both pointers may be null: default security, no name.
            let job = unsafe { CreateJobObjectW(null(), null()) };
            if job.is_null() {
                return Err(io::Error::last_os_error());
            }
            // SAFETY: a new handle that nothing else owns.
            let job = unsafe { OwnedHandle::from_raw_handle(job) };
            // SAFETY: an all-zero value is valid: no limits.
            let mut limits: JOBOBJECT_EXTENDED_LIMIT_INFORMATION = unsafe { std::mem::zeroed() };
            // A daemon that asks to leave the job may do so; without this it could not start at all.
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_BREAKAWAY_OK;
            // SAFETY: `limits` has the type of this information class and the given size.
            check(unsafe {
                SetInformationJobObject(
                    job.as_raw_handle(),
                    JobObjectExtendedLimitInformation,
                    (&raw const limits).cast(),
                    size_of_val(&limits) as u32,
                )
            })?;
            // SAFETY: both handles are open.
            let assigned = check(unsafe {
                AssignProcessToJobObject(job.as_raw_handle(), self.handle.as_raw_handle())
            });
            if let Err(error) = assigned {
                // A git that something ended or let run before the hook answered was still started. It has no job.
                // SAFETY: the handle is open.
                return match unsafe { WaitForSingleObject(self.handle.as_raw_handle(), 0) } {
                    WAIT_OBJECT_0 => Ok(()),
                    _ => Err(error),
                };
            }
            let _ = self.job.set(job);
            // SAFETY: the handle is open.
            if unsafe { NtResumeProcess(self.handle.as_raw_handle()) } < 0 {
                return Err(io::Error::other("the process could not be resumed"));
            }
            Ok(())
        }

        /// Ends what descends from git by parent links, then what is left in the job. The links come first, because a
        /// process that left the job (MSYS starts its children so) is lost once its parent is gone.
        pub fn kill_tree(&self) {
            let mut descendants = super::lock(&self.descendants);
            for walk in 0..MAX_WALKS {
                let known = descendants.len();
                self.find_descendants(&mut descendants);
                if walk > 0 && descendants.len() == known {
                    break;
                }
                // Parents first, so that none can replace a child. The next walk finds what one started until now.
                terminate(&self.handle);
                for descendant in descendants.iter() {
                    terminate(&descendant.handle);
                }
            }
            if let Some(job) = self.job.get() {
                // SAFETY: the handle is open.
                unsafe { TerminateJobObject(job.as_raw_handle(), 1) };
            }
        }

        /// Adds the descendants of git that are not in `found` yet, each one after its parent.
        fn find_descendants(&self, found: &mut Vec<Descendant>) {
            let Some(git_created) = creation_time(&self.handle) else {
                return;
            };
            let processes = pids_and_parents();
            let (mut parent, mut parent_created) = (self.pid, git_created);
            let mut next = 0;
            loop {
                for &(pid, parent_pid) in &processes {
                    if parent_pid == parent
                        && !found.iter().any(|known| known.pid == pid)
                        && let Some(child) = Descendant::open(pid, parent, parent_created)
                    {
                        found.push(child);
                    }
                }
                let Some(descendant) = found.get(next) else {
                    return;
                };
                (parent, parent_created) = (descendant.pid, descendant.created);
                next += 1;
            }
        }

        pub fn wait_for_exit(&self) {
            // SAFETY: the handle is open.
            unsafe { WaitForSingleObject(self.handle.as_raw_handle(), INFINITE) };
        }

        /// The exit code. The open handle keeps the pid from being reused until this value is dropped.
        pub fn release(&self) -> ExitStatus {
            self.wait_for_exit();
            let mut code = u32::MAX;
            // SAFETY: the handle is open and `code` is valid for the call.
            unsafe { GetExitCodeProcess(self.handle.as_raw_handle(), &raw mut code) };
            ExitStatus::Code(code.cast_signed())
        }
    }

    /// A process that git or another descendant started. The open handle keeps its pid from being reused.
    struct Descendant {
        pid: u32,
        created: u64,
        handle: OwnedHandle,
    }

    impl Descendant {
        /// `None` unless `pid` is a child of `parent`, whose handle the caller holds. Checked on the opened process:
        /// since the snapshot its pid may have gone to another one, and `parent` may be the reused pid of an older one.
        /// The times are wall-clock times: a child started after the clock was set back looks older and is missed.
        fn open(pid: u32, parent: u32, parent_created: u64) -> Option<Self> {
            let access = PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_TERMINATE;
            // SAFETY: passes no memory.
            let handle = unsafe { OpenProcess(access, 0, pid) };
            if handle.is_null() {
                return None;
            }
            // SAFETY: a new handle that nothing else owns.
            let handle = unsafe { OwnedHandle::from_raw_handle(handle) };
            let created = creation_time(&handle)?;
            let is_child = parent_pid(&handle)? == parent as usize && created > parent_created;
            is_child.then_some(Self {
                pid,
                created,
                handle,
            })
        }
    }

    fn terminate(process: &OwnedHandle) {
        // SAFETY: the handle is open.
        unsafe { TerminateProcess(process.as_raw_handle(), 1) };
    }

    fn creation_time(process: &OwnedHandle) -> Option<u64> {
        let mut times = [FILETIME::default(); 4];
        let [created, exited, kernel, user] = &mut times;
        // SAFETY: the handle is open and the four places are valid for the call.
        check(unsafe { GetProcessTimes(process.as_raw_handle(), created, exited, kernel, user) })
            .ok()?;
        Some(u64::from(created.dwHighDateTime) << 32 | u64::from(created.dwLowDateTime))
    }

    fn parent_pid(process: &OwnedHandle) -> Option<usize> {
        let mut info = PROCESS_BASIC_INFORMATION::default();
        // SAFETY: the handle is open; `info` has the type of this information class and the given size.
        let status = unsafe {
            NtQueryInformationProcess(
                process.as_raw_handle(),
                ProcessBasicInformation,
                (&raw mut info).cast(),
                size_of_val(&info) as u32,
                null_mut(),
            )
        };
        (status >= 0).then_some(info.InheritedFromUniqueProcessId)
    }

    /// Every process with the pid of its parent, which may be long gone; empty when Windows gives no snapshot.
    fn pids_and_parents() -> Vec<(u32, u32)> {
        let mut processes = Vec::new();
        // SAFETY: passes no memory.
        let snapshot = unsafe { CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) };
        if snapshot == INVALID_HANDLE_VALUE {
            return processes;
        }
        // SAFETY: a new handle that nothing else owns.
        let snapshot = unsafe { OwnedHandle::from_raw_handle(snapshot) };
        let mut entry = PROCESSENTRY32W {
            dwSize: size_of::<PROCESSENTRY32W>() as u32,
            ..Default::default()
        };
        // SAFETY: the snapshot is open, and `entry` is valid and has its size set.
        let mut more = unsafe { Process32FirstW(snapshot.as_raw_handle(), &raw mut entry) };
        while more != 0 {
            processes.push((entry.th32ProcessID, entry.th32ParentProcessID));
            // SAFETY: as above.
            more = unsafe { Process32NextW(snapshot.as_raw_handle(), &raw mut entry) };
        }
        processes
    }

    fn check(result: i32) -> io::Result<()> {
        if result == 0 {
            Err(io::Error::last_os_error())
        } else {
            Ok(())
        }
    }

    /// Nothing to prepare: `end_pipe_threads` cancels what the threads wait for.
    pub struct Pipes;

    impl Pipes {
        pub fn new() -> Self {
            Self
        }

        pub fn open(&mut self) -> io::Result<()> {
            Ok(())
        }

        pub fn reader(&self, pipe: PipeReader) -> Reader {
            Reader(pipe)
        }

        pub fn writer(&self, pipe: PipeWriter) -> io::Result<Writer> {
            Ok(Writer(pipe))
        }
    }

    pub fn end_pipe_threads(_: &mut Pipes, threads: impl Iterator<Item = JoinHandle<()>>) {
        for thread in threads {
            // Again until it ended: a thread between two reads has nothing to cancel yet.
            while !thread.is_finished() {
                // SAFETY: the thread's handle is open until `join`.
                unsafe { CancelSynchronousIo(thread.as_raw_handle()) };
                thread::sleep(Duration::from_millis(1));
            }
            let _ = thread.join();
        }
    }

    pub struct Reader(PipeReader);

    impl Reader {
        pub fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
            self.0.read(buffer)
        }
    }

    pub struct Writer(PipeWriter);

    impl Writer {
        /// Writes everything and closes the pipe.
        pub fn write_all(mut self, bytes: &[u8]) -> io::Result<()> {
            self.0.write_all(bytes)
        }
    }

    pub fn spawn(command: &GitCommand) -> io::Result<Spawned> {
        super::std_spawn(
            command,
            |std| {
                std.creation_flags(CREATE_NO_WINDOW | CREATE_SUSPENDED);
            },
            |child| Process {
                pid: child.id(),
                handle: child.into(),
                job: OnceLock::new(),
                descendants: Mutex::default(),
            },
        )
    }
}
