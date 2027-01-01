//! The ops and calls around processes: git, the write lane, the keys of ssh hosts, the search for git, the login shell.
//! The header has their messages.

use std::cell::Cell;
use std::collections::{BTreeMap, VecDeque};
use std::path::Path;
use std::sync::mpsc::channel;
use std::sync::{Condvar, Mutex, PoisonError};
use std::thread;
use std::time::Duration;

use histq_core::git_env::guard::Guard;
use histq_core::git_env::listings::Gits;
use histq_core::hostkey::{self, HostKeyError};
use histq_core::ops::WRITE_TIMEOUT;
use histq_core::process::{
    FailureClass, GitCommand, GitError, GitOutput, Lane, Line, LineSplitter, NoTurn, Source,
    StopMode, Ticket,
};
use histq_core::toolchain::{self, GitVersion, OnUnusable, ToolchainError, WindowsPlaces};
use serde::{Deserialize, Serialize};

use crate::text::Text;
use crate::{Error, Message, Op, Span, from_handle, lock, new_handle};

// MARK: - Git

/// The `GIT` of the header, also for the ops of another crate.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Git {
    program: String,
    pub args: Vec<String>,
    pub cwd: String,
    pub env: BTreeMap<String, String>,
    stop_mode: StopModeName,
    stdin: Option<Span>,
    timeout_ms: Option<u64>,
    allowed_exit_codes: Option<Vec<i32>>,
    guard: Option<u64>,
    #[serde(default)]
    report_start: bool,
    #[serde(default)]
    report_finish: bool,
    /// Only for `git.run`.
    max_stdout_bytes: Option<usize>,
    /// Only for `git.stream`.
    delimiter: Option<u8>,
    /// Only for `git.stream`.
    max_line_bytes: Option<u32>,
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum StopModeName {
    Interrupt,
    KillTree,
}

impl StopModeName {
    fn mode(&self) -> Result<StopMode, Error> {
        match self {
            Self::KillTree => Ok(StopMode::KillTree),
            #[cfg(unix)]
            Self::Interrupt => Ok(StopMode::Interrupt),
            #[cfg(not(unix))]
            Self::Interrupt => Err(Error::invalid_field("stop_mode")),
        }
    }
}

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum Item {
    /// How many lines the byte section has.
    Lines(u32),
    Finished {
        verb: String,
        ms: f64,
        folder: String,
        exit_code: i32,
        signal: Option<i32>,
    },
}

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum HostRequest {
    ProcessStarted { pid: u32 },
}

#[derive(Serialize)]
struct GitDone {
    exit_code: i32,
    #[serde(skip_serializing_if = "Option::is_none")]
    stdout: Option<Span>,
    stderr_tail: String,
}

fn class_name(class: FailureClass) -> &'static str {
    match class {
        FailureClass::HostKey => "host_key",
        FailureClass::IndexLock => "index_lock",
        FailureClass::NonFastForward => "non_fast_forward",
        FailureClass::Conflict => "conflict",
        FailureClass::Auth => "auth",
        FailureClass::Other => "other",
    }
}

impl From<GitError> for Error {
    fn from(error: GitError) -> Self {
        match error {
            GitError::Cancelled => Self::cancelled(),
            GitError::Timeout => Self::new("timeout"),
            GitError::LaunchFailed(message) => Self::new("launch_failed").with("message", message),
            GitError::RefusedPlace { file, place } => Self::new("refused_place")
                .with("file", file)
                .with("place", place),
            GitError::HostFailed(cause) => Self::new("host_failed").with("cause", cause),
            GitError::TooMuchOutput { limit, exit_code } => Self::new("stdout_too_large")
                .with("limit", limit)
                .with("exit_code", exit_code),
            GitError::Failed {
                class,
                exit_code,
                signal,
                stderr_tail,
            } => Self::new("git_failed")
                .with("class", class_name(class))
                .with("exit_code", exit_code)
                .with("signal", signal)
                .with("stderr_tail", stderr_tail),
        }
    }
}

/// A command as every op here starts it, still without arguments.
fn new_command(
    program: String,
    cwd: String,
    env: BTreeMap<String, String>,
    stop_mode: &StopModeName,
) -> Result<GitCommand, Error> {
    let mut command = command_without_folder(program, env, stop_mode)?;
    if !Path::new(&cwd).is_absolute() {
        return Err(Error::invalid_field("cwd"));
    }
    command.cwd = cwd.into();
    Ok(command)
}

pub(crate) fn command_without_folder(
    program: String,
    env: BTreeMap<String, String>,
    stop_mode: &StopModeName,
) -> Result<GitCommand, Error> {
    let stop_mode = stop_mode.mode()?;
    // A relative one could find a program that the opened repository brings along.
    if !Path::new(&program).is_absolute() {
        return Err(Error::invalid_field("program"));
    }
    let mut command = GitCommand::new(program, "", stop_mode);
    command.env = env
        .into_iter()
        .map(|(name, value)| (name.into(), value.into()))
        .collect();
    Ok(command)
}

/// An option that this op does not have.
fn refuse<T>(field: &str, value: Option<T>) -> Result<(), Error> {
    value.map_or(Ok(()), |_| Err(Error::invalid_field(field)))
}

impl Git {
    fn refuse_run_options(&self) -> Result<(), Error> {
        refuse("max_stdout_bytes", self.max_stdout_bytes)
    }

    fn refuse_stream_options(&self) -> Result<(), Error> {
        refuse("delimiter", self.delimiter)?;
        refuse("max_line_bytes", self.max_line_bytes)
    }

    /// An op on the log reads git's output and writes its stdin itself.
    pub fn refuse_all_but_log_options(&self) -> Result<(), Error> {
        self.refuse_run_options()?;
        self.refuse_stream_options()?;
        refuse("stdin", self.stdin)
    }

    /// Runs `run` with a function that makes its commands, all with these options; only the first one gets the stdin.
    /// When the host asked for the finishes, those are the last items, whatever the result.
    pub fn run_with<T>(
        self,
        op: &Op,
        request: &Message,
        run: impl FnOnce(&mut dyn FnMut() -> GitCommand) -> Result<T, Error>,
    ) -> Result<T, Error> {
        self.run_with_uncancelled(op, request, |gits, _| run(gits.new))
    }

    /// The same for an op that must still record what it did, or put changes back, after a cancel: `run` also gets gits
    /// that `hc_cancel` neither stops nor keeps from starting. Only a timeout ends those, so each has one: that of the
    /// request, else the longest that the core gives them itself. `run` can set another.
    pub fn run_with_uncancelled<T>(
        self,
        op: &Op,
        request: &Message,
        run: impl FnOnce(&mut Gits, &mut Gits) -> Result<T, Error>,
    ) -> Result<T, Error> {
        let options = new_command(self.program, self.cwd, self.env, &self.stop_mode)?;
        let stdin = Cell::new(match self.stdin {
            Some(span) => Some(request.span(span)?.to_vec()),
            None => None,
        });
        // Never without the check that was asked for.
        let guard = match self.guard {
            Some(guard) => Some(from_handle::<Guard>(guard).ok_or_else(no_handle)?),
            None => None,
        };
        let (sender, finished) = channel();
        let new_git = |host: &crate::Host| {
            let mut command = GitCommand::new(&options.program, &options.cwd, options.stop_mode);
            command.env.clone_from(&options.env);
            command.args = self.args.iter().map(Into::into).collect();
            command.stdin = stdin.take();
            command.timeout = self.timeout_ms.map(Duration::from_millis);
            if let Some(allowed) = &self.allowed_exit_codes {
                command.allowed_exit_codes.clone_from(allowed);
            }
            command.max_stdout_bytes = self.max_stdout_bytes;
            command.guard.clone_from(&guard);
            if self.report_start {
                let host = host.clone();
                command.on_started = Some(Box::new(move |pid| {
                    match host.ask(&HostRequest::ProcessStarted { pid }, &[]) {
                        Ok(_) => Ok(()),
                        Err(error) => Err(error.kind.into_owned()),
                    }
                }));
            }
            if self.report_finish {
                let sender = sender.clone();
                command.on_finished = Some(Box::new(move |report| {
                    let _ = sender.send(report);
                }));
            }
            command
        };
        let uncancelled = op.host().uncancelled();
        let result = run(
            &mut Gits {
                new: &mut || new_git(op.host()),
                cancel: op.cancel(),
            },
            &mut Gits {
                new: &mut || {
                    let mut git = new_git(&uncancelled);
                    git.timeout.get_or_insert(WRITE_TIMEOUT);
                    git
                },
                cancel: &uncancelled.cancel,
            },
        );
        // Not from the hook: another thread may still be sending the lines of a stream then.
        for report in finished.try_iter() {
            let item = Item::Finished {
                verb: report.verb,
                ms: report.time.as_secs_f64() * 1000.0,
                folder: report.folder,
                exit_code: report.exit_code,
                signal: report.signal,
            };
            op.item(&item, &[]);
        }
        result
    }

    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.refuse_stream_options()?;
        let output = self.run_with(op, request, |new_git| Ok(new_git().run(op.cancel())?))?;
        let done = GitDone {
            exit_code: output.exit_code,
            stdout: Some(Span(0, output.stdout.len() as u64)),
            stderr_tail: output.stderr_tail,
        };
        Ok(Message::new(&done, output.stdout))
    }

    pub fn stream(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.refuse_run_options()?;
        let delimiter = self.delimiter.unwrap_or(b'\n');
        // The length of a longer line would not fit its header.
        let max_line_bytes = self.max_line_bytes.unwrap_or(u32::MAX) as usize;
        let lines = LineSplitter::new(delimiter, max_line_bytes);
        let output = self.run_with(op, request, |new_git| Ok(stream(op, new_git(), lines)?))?;
        let done = GitDone {
            exit_code: output.exit_code,
            stdout: None,
            stderr_tail: output.stderr_tail,
        };
        Ok(Message::new(&done, Vec::new()))
    }
}

/// The most output in one item, but for a line that is longer.
const BATCH_BYTES: usize = 64 * 1024;
/// How long output waits for more. Git writes a log line by line into a pipe, and a host pays more for an item than for a
/// line.
const BATCH_TIME: Duration = Duration::from_millis(5);
/// The batches waiting for the host. A slow host slows git down instead of growing the memory.
const QUEUED_BATCHES: usize = 16;

/// The lines of an item, each behind its header.
#[derive(Default)]
struct Batch {
    lines: u32,
    bytes: Vec<u8>,
}

/// Length, source, whether it is cut, and two zeros.
const LINE_HEADER: usize = 8;

impl Batch {
    fn has_room(&self, bytes: usize) -> bool {
        self.bytes.is_empty() || self.bytes.len() + bytes <= BATCH_BYTES
    }

    fn push(&mut self, line: Line<'_>) {
        let source = match line.source {
            Source::Stdout => 0,
            Source::Stderr => 1,
        };
        let mut header = [0; LINE_HEADER];
        header[..4].copy_from_slice(&(line.bytes.len() as u32).to_le_bytes());
        header[4] = source;
        header[5] = line.is_truncated.into();
        self.bytes.extend_from_slice(&header);
        self.bytes.extend_from_slice(line.bytes);
        self.lines += 1;
    }
}

/// Git's output on its way from the thread that runs git to the one that calls the host.
#[derive(Default)]
struct Batches {
    state: Mutex<BatchState>,
    changed: Condvar,
}

#[derive(Default)]
struct BatchState {
    queue: VecDeque<Batch>,
    is_ended: bool,
}

impl Batches {
    /// Takes the lines out of `batch`.
    fn add(&self, batch: &mut Batch) {
        if batch.lines == 0 {
            return;
        }
        let is_full = |state: &mut BatchState| state.queue.len() >= QUEUED_BATCHES;
        let mut state = self
            .changed
            .wait_while(lock(&self.state), is_full)
            .unwrap_or_else(PoisonError::into_inner);
        match state.queue.back_mut() {
            Some(last) if last.has_room(batch.bytes.len()) => {
                last.bytes.append(&mut batch.bytes);
                last.lines += std::mem::take(&mut batch.lines);
            }
            _ => {
                state.queue.push_back(std::mem::take(batch));
                self.changed.notify_all();
            }
        }
    }

    /// The next batch, once it is full or old enough; `None` at the end.
    fn next(&self) -> Option<Batch> {
        let is_empty = |state: &mut BatchState| state.queue.is_empty() && !state.is_ended;
        let state = self
            .changed
            .wait_while(lock(&self.state), is_empty)
            .unwrap_or_else(PoisonError::into_inner);
        let can_grow = |state: &mut BatchState| {
            state.queue.len() == 1 && state.queue[0].bytes.len() < BATCH_BYTES && !state.is_ended
        };
        let (mut state, _) = self
            .changed
            .wait_timeout_while(state, BATCH_TIME, can_grow)
            .unwrap_or_else(PoisonError::into_inner);
        let batch = state.queue.pop_front();
        self.changed.notify_all();
        batch
    }
}

/// Ends the batches also when the thread that adds them panics.
struct EndBatches<'a>(&'a Batches);

impl Drop for EndBatches<'_> {
    fn drop(&mut self) {
        lock(&self.0.state).is_ended = true;
        self.0.changed.notify_all();
    }
}

/// Runs `command` and sends its lines as items. All of them are sent when it returns; after a cancel no more are.
pub(crate) fn stream(
    op: &Op,
    command: GitCommand,
    mut lines: LineSplitter,
) -> Result<GitOutput, GitError> {
    let batches = Batches::default();
    let send = || {
        while let Some(batch) = batches.next() {
            if !op.cancel().is_cancelled() {
                op.item(&Item::Lines(batch.lines), &batch.bytes);
            }
        }
    };
    thread::scope(|scope| {
        let _end = EndBatches(&batches);
        thread::Builder::new()
            .name("histq-op-items".into())
            .spawn_scoped(scope, send)
            .map_err(|error| GitError::LaunchFailed(error.to_string()))?;
        let push = |batch: &mut Batch, line: Line<'_>| {
            if !batch.has_room(LINE_HEADER + line.bytes.len()) {
                batches.add(batch);
            }
            batch.push(line);
        };
        // Collects the lines of one read, so that they need the lock only once.
        let mut batch = Batch::default();
        let result = command.stream(op.cancel(), |source, bytes| {
            lines.feed(source, bytes, |line| push(&mut batch, line));
            batches.add(&mut batch);
        });
        // Also when git failed: its last line may have no end.
        lines.finish(|line| push(&mut batch, line));
        batches.add(&mut batch);
        result
    })
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Classify<'a> {
    #[serde(borrow)]
    stderr_tail: Text<'a>,
    #[serde(borrow)]
    stdout_tail: Text<'a>,
}

#[derive(Serialize)]
struct Classified {
    class: &'static str,
}

impl Classify<'_> {
    pub fn run(&self) -> Message {
        let class = class_name(FailureClass::of(&self.stderr_tail, &self.stdout_tail));
        Message::new(&Classified { class }, Vec::new())
    }
}

// MARK: - The write lane

#[derive(Serialize)]
struct NewLane {
    lane: u64,
}

pub(crate) fn new_lane() -> Message {
    let lane = new_handle(Lane::new());
    Message::new(&NewLane { lane }, Vec::new())
}

pub(crate) fn no_handle() -> Error {
    Error::new("no_handle")
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct EnterLane {
    lane: u64,
}

#[derive(Serialize)]
struct Entered {
    ticket: u64,
    ready: bool,
}

impl EnterLane {
    pub fn run(&self) -> Result<Message, Error> {
        let lane = from_handle::<Lane>(self.lane).ok_or_else(no_handle)?;
        let ticket = lane.enter();
        let ready = ticket.has_turn();
        let ticket = new_handle(ticket);
        Ok(Message::new(&Entered { ticket, ready }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct WaitInLane {
    ticket: u64,
}

#[derive(Serialize)]
struct Ready {}

impl WaitInLane {
    pub fn run(&self, op: &Op) -> Result<Message, Error> {
        // The op keeps only the turn: the ticket leaves the lane as soon as the host releases it.
        let turn = from_handle::<Ticket>(self.ticket).map(|ticket| ticket.turn());
        match turn.ok_or_else(no_handle)?.wait(op.cancel()) {
            Ok(()) => Ok(Message::new(&Ready {}, Vec::new())),
            Err(NoTurn::Cancelled) => Err(Error::cancelled()),
            Err(NoTurn::Left) => Err(no_handle()),
        }
    }
}

// MARK: - Host keys

impl From<HostKeyError> for Error {
    fn from(error: HostKeyError) -> Self {
        match error {
            HostKeyError::InvalidHost => Self::new("invalid_host"),
            HostKeyError::InvalidPort => Self::new("invalid_port"),
            HostKeyError::NoKeys => Self::new("no_keys"),
            HostKeyError::KeyChanged => Self::new("key_changed"),
            HostKeyError::InvalidLine => Self::invalid_field("lines"),
            HostKeyError::Scan(error) => error.into(),
        }
    }
}

#[derive(Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Host {
    name: String,
    port: Option<i64>,
}

impl From<Host> for hostkey::Host {
    fn from(Host { name, port }: Host) -> Self {
        Self { name, port }
    }
}

impl From<hostkey::Host> for Host {
    fn from(hostkey::Host { name, port }: hostkey::Host) -> Self {
        Self { name, port }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ScanHost {
    program: String,
    cwd: String,
    env: BTreeMap<String, String>,
    stop_mode: StopModeName,
    host: Host,
}

#[derive(Serialize)]
struct Scanned {
    keys: Vec<Key>,
}

#[derive(Serialize)]
struct Key {
    line: String,
    r#type: String,
    fingerprint: String,
}

impl ScanHost {
    pub fn run(self, op: &Op) -> Result<Message, Error> {
        let keyscan = new_command(self.program, self.cwd, self.env, &self.stop_mode)?;
        let keys = hostkey::scan(keyscan, &self.host.into(), op.cancel())?;
        let keys = keys.into_iter().map(|key| Key {
            line: key.line,
            r#type: key.key_type,
            fingerprint: key.fingerprint,
        });
        let keys = keys.collect();
        Ok(Message::new(&Scanned { keys }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadError<'a> {
    #[serde(borrow)]
    stderr_tail: Text<'a>,
}

#[derive(Serialize)]
struct FromError {
    host: Option<Host>,
    key_changed: bool,
}

impl ReadError<'_> {
    pub fn run(&self) -> Message {
        let host = hostkey::Host::from_error(&self.stderr_tail).map(Into::into);
        let key_changed = hostkey::is_key_changed(&self.stderr_tail);
        Message::new(&FromError { host, key_changed }, Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadUrl<'a> {
    #[serde(borrow)]
    url: Text<'a>,
    drives: bool,
}

#[derive(Serialize)]
struct FromUrl {
    host: Option<Host>,
}

impl ReadUrl<'_> {
    pub fn run(&self) -> Message {
        let host = hostkey::Host::from_remote_url(&self.url, self.drives).map(Into::into);
        Message::new(&FromUrl { host }, Vec::new())
    }
}

#[derive(Serialize)]
struct Checked {
    known_hosts_name: String,
}

impl Host {
    pub fn check(self) -> Result<Message, Error> {
        let host = hostkey::Host::from(self);
        host.validate()?;
        let known_hosts_name = host.known_hosts_name();
        Ok(Message::new(&Checked { known_hosts_name }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Addition<'a> {
    host: Host,
    #[serde(borrow)]
    lines: Vec<Text<'a>>,
}

impl Addition<'_> {
    /// `known_hosts` is the present content of the file.
    pub fn run(self, known_hosts: &[u8]) -> Result<Message, Error> {
        Ok(Message {
            json: Vec::new(),
            bytes: hostkey::addition(&self.host.into(), &self.lines, known_hosts)?,
        })
    }
}

// MARK: - Finding git

/// Major, minor and patch.
#[derive(Serialize)]
struct Version(i32, i32, i32);

impl From<GitVersion> for Version {
    fn from(version: GitVersion) -> Self {
        Self(version.major, version.minor, version.patch)
    }
}

impl From<ToolchainError> for Error {
    fn from(error: ToolchainError) -> Self {
        match error {
            ToolchainError::Cancelled => Self::cancelled(),
            ToolchainError::ToolsMissing => Self::new("git_tools_missing"),
            ToolchainError::NotFound => Self::new("git_not_found"),
            ToolchainError::NotExecutable(path) => {
                Self::new("git_not_executable").with("path", path)
            }
            ToolchainError::TooOld(version) => {
                let Version(major, minor, patch) = version.into();
                Self::new("git_too_old").with("version", vec![major, minor, patch])
            }
            ToolchainError::UnrecognizedVersion(output) => {
                Self::new("git_unrecognized").with("output", output)
            }
        }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FindGit {
    search: Search,
    on_unusable: OnUnusableName,
    stop_mode: StopModeName,
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum Search {
    Folders(Vec<String>),
    Paths(Vec<String>),
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum OnUnusableName {
    Stop,
    Next,
}

#[derive(Serialize)]
struct FoundGit {
    path: String,
    version: Version,
}

impl FindGit {
    pub fn run(self, op: &Op) -> Result<Message, Error> {
        let stop_mode = self.stop_mode.mode()?;
        let on_unusable = match self.on_unusable {
            OnUnusableName::Stop => OnUnusable::Stop,
            OnUnusableName::Next => OnUnusable::Next,
        };
        let cancel = op.cancel();
        let git = match self.search {
            Search::Folders(folders) => {
                toolchain::find(toolchain::gits_in(&folders), on_unusable, stop_mode, cancel)
            }
            Search::Paths(paths) => toolchain::find(paths, on_unusable, stop_mode, cancel),
        }?;
        let found = FoundGit {
            path: git.path,
            version: git.version.into(),
        };
        Ok(Message::new(&found, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ParseVersion<'a> {
    #[serde(borrow)]
    output: Text<'a>,
}

#[derive(Serialize)]
struct Parsed {
    version: Option<Version>,
}

impl ParseVersion<'_> {
    pub fn run(&self) -> Message {
        let version = GitVersion::parse(&self.output).map(Into::into);
        Message::new(&Parsed { version }, Vec::new())
    }
}

#[derive(Serialize)]
struct Folders {
    folders: Vec<String>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct WindowsGitFolders {
    path: Option<String>,
    program_files: Option<String>,
    program_files_x86: Option<String>,
    local_app_data: Option<String>,
    user_profile: Option<String>,
}

impl WindowsGitFolders {
    pub fn run(&self) -> Message {
        let folders = toolchain::windows_git_folders(&WindowsPlaces {
            path: self.path.as_deref(),
            program_files: self.program_files.as_deref(),
            program_files_x86: self.program_files_x86.as_deref(),
            local_app_data: self.local_app_data.as_deref(),
            user_profile: self.user_profile.as_deref(),
        });
        Message::new(&Folders { folders }, Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct WindowsSshFolders {
    system_root: Option<String>,
    git: Option<String>,
}

impl WindowsSshFolders {
    pub fn run(&self) -> Message {
        let (root, git) = (self.system_root.as_deref(), self.git.as_deref());
        let folders = toolchain::windows_ssh_folders(root, git);
        Message::new(&Folders { folders }, Vec::new())
    }
}

// MARK: - The login shell

#[cfg(unix)]
pub(crate) use shell::{AskShell, ShellPath};

#[cfg(unix)]
mod shell {
    use super::*;
    use histq_core::login_shell;

    #[derive(Deserialize)]
    #[serde(deny_unknown_fields)]
    pub(crate) struct AskShell {
        env: BTreeMap<String, String>,
    }

    #[derive(Serialize)]
    struct Answer {
        path: Option<String>,
    }

    impl AskShell {
        pub fn run(self, op: &Op) -> Result<Message, Error> {
            let env = self.env.into_iter();
            let env = env.map(|(name, value)| (name.into(), value.into()));
            let path = login_shell::path(env.collect(), login_shell::TIMEOUT, op.cancel());
            if op.cancel().is_cancelled() {
                return Err(Error::cancelled());
            }
            Ok(Message::new(&Answer { path }, Vec::new()))
        }
    }

    #[derive(Deserialize)]
    #[serde(deny_unknown_fields)]
    pub(crate) struct ShellPath<'a> {
        #[serde(borrow)]
        path: Text<'a>,
    }

    #[derive(Serialize)]
    struct Checked {
        valid: bool,
    }

    impl ShellPath<'_> {
        pub fn check(&self) -> Message {
            let valid = login_shell::is_valid(&self.path);
            Message::new(&Checked { valid }, Vec::new())
        }

        pub fn merge(&self) -> Message {
            let path = Some(login_shell::merged_path(&self.path));
            Message::new(&Answer { path }, Vec::new())
        }
    }
}
