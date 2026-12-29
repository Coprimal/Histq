//! Runs git as a child process: an argv array (never a shell), a complete environment, stdout and stderr drained
//! concurrently, a bounded tail of each, an optional timeout, and cancellation from any thread.
//!
//! A command blocks the thread that runs it. That thread handles everything the command reports; helper threads
//! read the pipes, write stdin and wait for the exit, and all of them have ended when the call returns.

mod lane;
mod lines;
#[cfg(unix)]
mod until;

pub use lane::{Lane, NoTurn, Ticket, Turn};
pub use lines::{Line, LineSplitter};
#[cfg(unix)]
pub(crate) use until::read_until;

use std::ffi::OsString;
use std::io;
use std::mem;
use std::panic;
use std::path::{Path, PathBuf};
use std::ptr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, SyncSender, sync_channel};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, PoisonError};
use std::thread::{self, JoinHandle, Scope, ScopedJoinHandle};
use std::time::{Duration, Instant};

use crate::base::redact;
use crate::git_env::guard::{Guard, add_config};

#[cfg(unix)]
#[path = "unix.rs"]
mod sys;
#[cfg(windows)]
#[path = "windows.rs"]
mod sys;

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

/// What a failed git ran into, read from what it wrote.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum FailureClass {
    /// ssh refused the server's key: an unknown one, a changed one, or one of no type both sides know.
    HostKey,
    /// Another git holds the index.
    IndexLock,
    NonFastForward,
    Conflict,
    Auth,
    Other,
}

impl FailureClass {
    /// Reads the ends of both streams: merge, rebase and stash report their conflicts on stdout. The first class that
    /// fits counts, as a refused host key also says that the read failed.
    pub fn of(stderr_tail: &str, stdout_tail: &str) -> Self {
        let err = stderr_tail.to_lowercase();
        let has = |needles: &[&str]| needles.iter().any(|needle| err.contains(needle));
        if has(&[
            "host key verification failed",
            "remote host identification has changed",
            "no matching host key",
        ]) {
            return Self::HostKey;
        }
        if err.contains("index.lock") && err.contains("file exists") {
            return Self::IndexLock;
        }
        if has(&[
            "non-fast-forward",
            "[rejected]",
            "updates were rejected",
            "not possible to fast-forward",
            "diverging branches can't be fast-forwarded",
        ]) {
            return Self::NonFastForward;
        }
        let conflict = [
            "conflict (",
            "automatic merge failed",
            "could not apply",
            "unmerged files",
            "unmerged paths",
            "needs merge",
        ];
        let out = stdout_tail.to_lowercase();
        if has(&conflict) || conflict.iter().any(|needle| out.contains(needle)) {
            return Self::Conflict;
        }
        if has(&[
            "permission denied (publickey",
            "authentication failed",
            "could not read username",
            "could not read password",
            "terminal prompts disabled",
            "invalid username or password",
            // No helper answered under `credential.interactive=never`.
            "unable to get password from user",
        ]) {
            return Self::Auth;
        }
        Self::Other
    }
}

/// Why a git command failed. No case holds an argument or an environment value.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum GitError {
    Cancelled,
    /// The command ran longer than its timeout.
    Timeout,
    /// The executable could not be started.
    LaunchFailed(String),
    /// The repository of the folder names a place that git must not open, so no git was started (`git_env::guard`).
    RefusedPlace {
        /// What names it: a file or a link, a variable of the environment, or `arguments`.
        file: String,
        /// As it is written there. `None` when it cannot be told, or the file cannot be read for certain.
        place: Option<String>,
    },
    /// The `on_started` hook failed, so the command was killed.
    HostFailed(String),
    /// Git wrote more than `max_stdout_bytes`, the limit here, so it was stopped.
    TooMuchOutput {
        limit: usize,
        /// As in `Failed`.
        exit_code: i32,
    },
    /// Git ended with a code that is not allowed: 128 + the signal number when a signal ended it.
    Failed {
        class: FailureClass,
        exit_code: i32,
        signal: Option<i32>,
        /// As in `GitOutput`.
        stderr_tail: String,
    },
}

/// The outcome of a command that exited with an allowed code.
#[derive(Clone, Debug)]
pub struct GitOutput {
    pub exit_code: i32,
    /// Everything git wrote to stdout; empty when it was streamed.
    pub stdout: Vec<u8>,
    /// The last 8 KB of stderr, invalid UTF-8 replaced and without the user part of every URL. Without its first line
    /// too when it is the end of a longer text: that could be the rest of such a URL.
    pub stderr_tail: String,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Source {
    Stdout,
    Stderr,
}

/// Gets git's pid; an error kills git and fails the command.
pub type StartedHook = Box<dyn FnOnce(u32) -> Result<(), String> + Send>;

/// A command that was started and has ended, for a log of commands. It names no argument but the verb.
#[derive(Clone, Debug, PartialEq)]
pub struct Finished {
    /// `status` of `git -c a=b status -z`: the first argument behind the options `--name`, `-c <value>` and
    /// `-C <value>`. The name of the first option when nothing follows them; empty without arguments.
    pub verb: String,
    /// From just before the start.
    pub time: Duration,
    /// The last component of the working folder, `-` for a root.
    pub folder: String,
    /// 128 + the signal number when a signal ended it.
    pub exit_code: i32,
    pub signal: Option<i32>,
}

/// Gets the report of a command that ended.
pub type FinishedHook = Box<dyn FnOnce(Finished) + Send>;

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
    /// Git is stopped once it wrote more than this to stdout, and the command fails.
    pub max_stdout_bytes: Option<usize>,
    pub stop_mode: StopMode,
    /// Checks the repository of `cwd` and those nested in it, right before git starts, and adds config to `env`.
    pub guard: Option<Arc<Guard>>,
    /// Called on the running thread once git has started, before its stdin is written and its output read. The pid
    /// stays git's until the hook returns, also when git has already exited.
    pub on_started: Option<StartedHook>,
    /// Called once on the running thread when git was started and has ended, however that came: before the command
    /// returns, also after a cancel, a timeout or a failure. Not for one that fails to launch or that `guard` refuses.
    pub on_finished: Option<FinishedHook>,
    /// Stderr goes to the null device. Unlike a pipe that nobody reads any more, that never ends a process that writes
    /// to it later.
    discards_stderr: bool,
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
            max_stdout_bytes: None,
            stop_mode,
            guard: None,
            on_started: None,
            on_finished: None,
            discards_stderr: false,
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
    /// anywhere; `LineSplitter` makes lines of it. Nothing is delivered once the command is being stopped. The timeout is
    /// checked between two calls of `on_output`, so that must not block for long.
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
        if let Some(guard) = &self.guard {
            let settings = guard.settings(&self.cwd, &self.args, &self.env, cancel)?;
            add_config(&mut self.env, &settings);
        }
        let launched = Instant::now();
        let launch_failed = |error: io::Error| GitError::LaunchFailed(error.to_string());
        let spawned = sys::spawn(&self).map_err(launch_failed)?;
        let mut timeout_at = self
            .timeout
            .and_then(|timeout| Instant::now().checked_add(timeout));
        let mut run = Run::new(spawned.process, self.stop_mode, cancel);
        cancel.attach(run.child.clone());
        if let Some(hook) = self.on_started.take()
            && let Err(message) = hook(run.child.process.pid())
        {
            let status = run.kill();
            self.report_finish(launched, &status);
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
        let mut open_pipes = if self.discards_stderr { 1 } else { 2 };
        let mut timed_out = false;
        let mut stdout_bytes = 0;
        let mut too_much_output = None;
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
                    if source == Source::Stdout
                        && let Some(limit) = self.max_stdout_bytes
                        && !run.child.is_stopping()
                    {
                        stdout_bytes += bytes.len();
                        if stdout_bytes > limit {
                            too_much_output = Some(limit);
                            run.child.stop();
                        }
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
        self.report_finish(launched, &status);

        if cancel.is_cancelled() {
            return Err(GitError::Cancelled);
        }
        let (exit_code, signal) = (status.code(), status.signal());
        if let Some(limit) = too_much_output {
            return Err(GitError::TooMuchOutput { limit, exit_code });
        }
        if timed_out {
            return Err(GitError::Timeout);
        }
        if signal.is_none() && self.allowed_exit_codes.contains(&exit_code) {
            return Ok(GitOutput {
                exit_code,
                stdout: Vec::new(),
                stderr_tail: shown_tail(&stderr_tail),
            });
        }
        // On what git wrote, before anything is taken out of it.
        let text = String::from_utf8_lossy;
        let class = FailureClass::of(&text(&stderr_tail), &text(&stdout_tail));
        Err(GitError::Failed {
            class,
            exit_code,
            signal,
            stderr_tail: shown_tail(&stderr_tail),
        })
    }

    fn report_finish(&mut self, launched: Instant, status: &ExitStatus) {
        if let Some(hook) = self.on_finished.take() {
            hook(Finished {
                verb: verb(&self.args),
                time: launched.elapsed(),
                folder: folder_name(&self.cwd),
                exit_code: status.code(),
                signal: status.signal(),
            });
        }
    }
}

fn verb(args: &[OsString]) -> String {
    let mut rest = args.iter();
    while let Some(arg) = rest.next() {
        if arg == "-c" || arg == "-C" {
            rest.next();
        } else if !arg.as_encoded_bytes().starts_with(b"--") {
            return arg.to_string_lossy().into_owned();
        }
    }
    let first = args.first().map(|arg| arg.to_string_lossy());
    let first = first.unwrap_or_default();
    // Not the value of `--name=value`.
    first.split('=').next().unwrap_or_default().to_owned()
}

fn folder_name(folder: &Path) -> String {
    let name = folder.file_name();
    name.map_or_else(|| "-".into(), |name| name.to_string_lossy().into_owned())
}

/// The end of stderr as it may leave the core. A tail that fills its room counts as cut.
fn shown_tail(tail: &[u8]) -> String {
    let text = String::from_utf8_lossy(tail);
    if tail.len() < TAIL_BYTES {
        redact::url_credentials(&text)
    } else {
        redact::cut_text(&text)
    }
}

fn append_tail(tail: &mut Vec<u8>, bytes: &[u8]) {
    tail.extend_from_slice(&bytes[bytes.len().saturating_sub(TAIL_BYTES)..]);
    if tail.len() > TAIL_BYTES {
        tail.drain(..tail.len() - TAIL_BYTES);
    }
}

/// Cancels what runs with it, commands and waits for a `Turn`: all that run now, one or several at once, and every later
/// one. Clones are the same token. `cancel` works from any thread, any number of times, before, during and after a
/// command.
#[derive(Clone, Default)]
pub struct CancelToken(Arc<Mutex<TokenState>>);

#[derive(Default)]
struct TokenState {
    cancelled: bool,
    running: Vec<Arc<dyn Cancel>>,
}

/// What a token can reach while it runs. The token calls it without its lock.
pub(crate) trait Cancel: Send + Sync {
    /// Must not wait, and may come more than once.
    fn cancel(self: Arc<Self>);
}

impl CancelToken {
    pub fn new() -> Self {
        Self::default()
    }

    /// Returns at once, so it is fine on a UI thread; a running command ends with `GitError::Cancelled` when its git is
    /// gone.
    pub fn cancel(&self) {
        let running = {
            let mut state = lock(&self.0);
            state.cancelled = true;
            state.running.clone()
        };
        for running in running {
            running.cancel();
        }
    }

    pub fn is_cancelled(&self) -> bool {
        lock(&self.0).cancelled
    }

    /// Runs `run` with a token that this one cancels too. Cancelling that one leaves this one as it is.
    pub(crate) fn with_child<T>(&self, run: impl FnOnce(&Self) -> T) -> T {
        let child = Arc::new(Self::new());
        self.attach(child.clone());
        let result = run(&child);
        self.detach(&child);
        result
    }

    /// A cancel that came earlier, while git was starting, takes effect here.
    pub(crate) fn attach(&self, running: Arc<dyn Cancel>) {
        let cancelled = {
            let mut state = lock(&self.0);
            state.running.push(running.clone());
            state.cancelled
        };
        if cancelled {
            running.cancel();
        }
    }

    /// Takes back one `attach` of `ended`; what else runs stays.
    pub(crate) fn detach<T: Cancel>(&self, ended: &Arc<T>) {
        let running = &mut lock(&self.0).running;
        let is_ended =
            |child: &Arc<dyn Cancel>| ptr::addr_eq(Arc::as_ptr(child), Arc::as_ptr(ended));
        // Only one: two threads may wait for the same `Turn`. The caller's reference keeps this from being the last one,
        // so nothing is dropped under the lock.
        if let Some(at) = running.iter().position(is_ended) {
            running.swap_remove(at);
        }
    }
}

impl Cancel for CancelToken {
    fn cancel(self: Arc<Self>) {
        Self::cancel(&self);
    }
}

/// Runs three reads at once, each with a token that `cancel` cancels too, and gives their results once all have ended.
/// Each must run its commands with the token it gets.
///
/// Their results are taken in order, so the error is that of the first read in this order that failed, not of the one that
/// failed first: a read that fails stops those after it, once those before it have ended by themselves. A panic stops all
/// of them and goes on in the caller.
pub fn run_together<A: Send, B: Send, C: Send>(
    cancel: &CancelToken,
    first: impl FnOnce(&CancelToken) -> Result<A, GitError>,
    second: impl FnOnce(&CancelToken) -> Result<B, GitError> + Send,
    third: impl FnOnce(&CancelToken) -> Result<C, GitError> + Send,
) -> Result<(A, B, C), GitError> {
    // What stops the others here is no cancel of the caller's.
    cancel.with_child(|token| {
        thread::scope(|scope| {
            // However this ends; the scope then waits for the threads.
            let _stop = CancelOnDrop(token);
            let second = spawn_read(scope, token, second)?;
            let third = spawn_read(scope, token, third)?;
            Ok((first(token)?, join_read(second)?, join_read(third)?))
        })
    })
}

fn spawn_read<'scope, T: Send + 'scope>(
    scope: &'scope Scope<'scope, '_>,
    token: &'scope CancelToken,
    read: impl FnOnce(&CancelToken) -> Result<T, GitError> + Send + 'scope,
) -> Result<ScopedJoinHandle<'scope, Result<T, GitError>>, GitError> {
    let body = move || {
        // Only for a panic: the caller may still be busy with a read before this one.
        let stop = CancelOnDrop(token);
        let result = read(token);
        mem::forget(stop);
        result
    };
    thread::Builder::new()
        .name("histq-git-together".into())
        .spawn_scoped(scope, body)
        .map_err(|error| GitError::LaunchFailed(error.to_string()))
}

/// A panic of a thread that is not joined here comes out of the scope.
fn join_read<T>(thread: ScopedJoinHandle<'_, Result<T, GitError>>) -> Result<T, GitError> {
    let result = thread.join();
    result.unwrap_or_else(|panic| panic::resume_unwind(panic))
}

pub(crate) struct CancelOnDrop<'a>(pub(crate) &'a CancelToken);

impl Drop for CancelOnDrop<'_> {
    fn drop(&mut self) {
        self.0.cancel();
    }
}

/// No lock here guards anything a panic can leave half done.
pub(crate) fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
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

impl ExitStatus {
    fn code(&self) -> i32 {
        match self {
            Self::Code(code) => *code,
            #[cfg(unix)]
            Self::Signal(signal) => 128 + signal,
        }
    }

    fn signal(&self) -> Option<i32> {
        match self {
            Self::Code(_) => None,
            #[cfg(unix)]
            Self::Signal(signal) => Some(*signal),
        }
    }
}

/// The process as the threads share it. It is signalled only under the `state` lock and before `released`: until
/// then its pid cannot belong to another process.
struct Child {
    process: sys::Process,
    stop_mode: StopMode,
    /// Set once. Outside the lock, because a kill holds that as long as it walks the processes: a second stop and
    /// `is_stopping` must not wait for it.
    stopping: AtomicBool,
    state: Mutex<ChildState>,
    exited: Condvar,
}

#[derive(Default)]
struct ChildState {
    exited: bool,
    released: bool,
}

impl Child {
    /// Stops git as its stop mode says, and does not wait for it; the first call counts.
    fn stop(self: &Arc<Self>) {
        if self.stopping.swap(true, Ordering::SeqCst) {
            return;
        }
        let child = self.clone();
        match self.stop_mode {
            #[cfg(unix)]
            StopMode::Interrupt => {
                let state = lock(&self.state);
                if state.exited || state.released {
                    return;
                }
                self.process.signal(libc::SIGINT);
                // Without this thread git still got its SIGINT.
                let _ = spawn_thread("histq-git-stop", move || child.terminate_after_grace());
            }
            // On a thread: Windows takes snapshots of all processes for it. Also after git itself exited: a process it
            // started may still hold the pipes.
            StopMode::KillTree => {
                if spawn_thread("histq-git-stop", move || child.kill_tree()).is_err() {
                    self.kill_tree();
                }
            }
        }
    }

    fn kill_tree(&self) {
        let state = lock(&self.state);
        if !state.released {
            self.process.kill_tree();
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
        self.stopping.load(Ordering::SeqCst)
    }
}

impl Cancel for Child {
    fn cancel(self: Arc<Self>) {
        self.stop();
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
                stopping: AtomicBool::new(false),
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
        stderr: Option<io::PipeReader>,
        stdin: Option<(io::PipeWriter, Vec<u8>)>,
    ) -> io::Result<Receiver<Event>> {
        let (sender, events) = sync_channel(QUEUED_READS);
        self.pipes.open()?;
        {
            // Under the lock: a kill comes before this or finds git in its job.
            let _state = lock(&self.child.state);
            if !self.child.is_stopping() {
                self.child.process.proceed()?;
            }
        }
        let stderr = stderr.map(|pipe| (Source::Stderr, pipe));
        for (source, pipe) in [(Source::Stdout, stdout)].into_iter().chain(stderr) {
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
        if self.child.is_stopping() && self.child.stop_mode == StopMode::KillTree {
            // Catches a child that git started just while the first kill went through its processes.
            self.child.process.kill_tree();
        }
        let status = self.child.process.release();
        state.released = true;
        drop(state);
        self.cancel.detach(&self.child);
        status
    }

    /// Ends git and its children whatever the stop mode says.
    fn kill(&mut self) -> ExitStatus {
        self.child.stopping.store(true, Ordering::SeqCst);
        self.child.kill_tree();
        self.finish()
    }
}

impl Drop for Run<'_> {
    fn drop(&mut self) {
        if !self.finished {
            self.kill();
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
    stderr: Option<io::PipeReader>,
}

/// Git's ends of its pipes and ours.
struct StandardPipes {
    stdin: Option<(io::PipeReader, io::PipeWriter)>,
    stdout: (io::PipeReader, io::PipeWriter),
    stderr: Option<(io::PipeReader, io::PipeWriter)>,
}

impl StandardPipes {
    fn new(command: &GitCommand) -> io::Result<Self> {
        Ok(Self {
            // On Windows also for an empty stdin, whose write end the run drops at once: `isatty` there takes NUL for a
            // terminal, and git would wait for a user.
            stdin: if command.stdin.is_some() || cfg!(windows) {
                Some(io::pipe()?)
            } else {
                None
            },
            stdout: io::pipe()?,
            stderr: if command.discards_stderr {
                None
            } else {
                Some(io::pipe()?)
            },
        })
    }
}

/// Starts git where `std` can do it as we need it.
#[cfg(windows)]
fn std_spawn(
    command: &GitCommand,
    configure: impl FnOnce(&mut std::process::Command),
    process: impl FnOnce(std::process::Child) -> sys::Process,
) -> io::Result<Spawned> {
    use std::process::Stdio;
    let pipes = StandardPipes::new(command)?;
    let (stdin, our_stdin) = pipes.stdin.unzip();
    let (our_stderr, stderr) = pipes.stderr.unzip();
    let mut std = std::process::Command::new(&command.program);
    std.args(&command.args)
        .current_dir(&command.cwd)
        .env_clear()
        .envs(command.env.iter().map(|(name, value)| (name, value)))
        .stdin(stdin.map_or_else(Stdio::null, Stdio::from))
        .stdout(pipes.stdout.1)
        .stderr(stderr.map_or_else(Stdio::null, Stdio::from));
    configure(&mut std);
    Ok(Spawned {
        process: process(std.spawn()?),
        stdin: our_stdin,
        stdout: pipes.stdout.0,
        stderr: our_stderr,
    })
}
