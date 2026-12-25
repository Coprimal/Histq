//! The C interface of `histq-core`. `include/histq_core.h` is the contract: messages, threads, ownership, row layout.
//!
//! An op runs on a thread of its own, because everything in the core blocks: git, a log read, a wait for the host.
//!
//! Another crate can add ops: it links this one, which brings the C functions along, and exports a function of its own
//! that hands `start` (or `call`) a closure. The closure gets the same `Op` and the same guarantees as the ops here, and
//! can pass a request it does not know on to `run_op` (or `run_call`).

mod model;
mod text;

use std::any::Any;
use std::borrow::Cow;
use std::cell::RefCell;
use std::collections::{BTreeMap, VecDeque};
use std::ffi::{CString, c_char, c_void};
use std::mem::offset_of;
use std::panic::{self, AssertUnwindSafe};
use std::path::Path;
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc::{Sender, channel};
use std::sync::{Arc, Condvar, Mutex, MutexGuard, Once, OnceLock, PoisonError};
use std::time::Duration;
use std::{ptr, slice, thread};

use histq_core::log_store::{GraphSegment, LaneColoring, LogOrder, LogStore, Oid};
use histq_core::process::{CancelToken, GitCommand, GitError, GitOutput, Source, StopMode};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

#[cfg(not(panic = "unwind"))]
compile_error!("a panic must unwind, or it ends the app instead of becoming an error");

pub const ABI_VERSION: u32 = 1;

pub const OK: i32 = 0;
pub const FAILED: i32 = 1;
pub const BAD_ARGUMENT: i32 = 2;
pub const NO_HANDLE: i32 = 3;
pub const BUFFER_TOO_SMALL: i32 = 4;
pub const TOO_LARGE: i32 = 5;

pub const EVENT_ITEM: i32 = 0;
pub const EVENT_DONE: i32 = 1;
pub const EVENT_FAILED: i32 = 2;

/// Ops, host requests and handles share one sequence, so no number means two things.
fn next_id() -> u64 {
    static NEXT: AtomicU64 = AtomicU64::new(1);
    NEXT.fetch_add(1, Ordering::Relaxed)
}

/// No lock here guards anything a panic can leave half done.
fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(PoisonError::into_inner)
}

// MARK: - Messages

/// `hc_message`.
#[repr(C)]
pub struct HcMessage {
    pub json: *const u8,
    pub json_len: usize,
    pub bytes: *const u8,
    pub bytes_len: usize,
}

const _: () = assert!(size_of::<HcMessage>() == 32);

impl HcMessage {
    pub const EMPTY: Self = Self {
        json: ptr::null(),
        json_len: 0,
        bytes: ptr::null(),
        bytes_len: 0,
    };

    /// Valid as long as both slices.
    fn borrowed(json: &[u8], bytes: &[u8]) -> Self {
        // An empty slice points nowhere, which a host could take for an address.
        let pointer = |slice: &[u8]| {
            if slice.is_empty() {
                ptr::null()
            } else {
                slice.as_ptr()
            }
        };
        Self {
            json: pointer(json),
            json_len: json.len(),
            bytes: pointer(bytes),
            bytes_len: bytes.len(),
        }
    }
}

/// The place of a byte field in the byte section: offset and length.
#[derive(Clone, Copy, Debug, Serialize, Deserialize)]
pub struct Span(pub u64, pub u64);

/// A JSON object and the raw bytes its spans point into. It has no `Debug`: it can hold secrets.
#[derive(Default)]
pub struct Message {
    pub json: Vec<u8>,
    pub bytes: Vec<u8>,
}

impl Message {
    /// Panics when `json` cannot be JSON (a map with keys that are no strings), which a caller here makes an error.
    pub fn new(json: &impl Serialize, bytes: Vec<u8>) -> Self {
        Self {
            json: to_json(json),
            bytes,
        }
    }

    pub fn parse<'a, T: Deserialize<'a>>(&'a self) -> Result<T, Error> {
        from_json(&self.json)
    }

    pub fn span(&self, Span(offset, length): Span) -> Result<&[u8], Error> {
        let bytes = usize::try_from(offset)
            .ok()
            .and_then(|offset| self.bytes.get(offset..));
        let length = usize::try_from(length).ok();
        bytes
            .zip(length)
            .and_then(|(bytes, length)| bytes.get(..length))
            .ok_or_else(|| Error::invalid_field("bytes"))
    }

    /// Copies a host's message.
    ///
    /// # Safety
    /// `message` is null or points to a message whose pointers are valid for their lengths.
    unsafe fn read(message: *const HcMessage) -> Result<Self, Error> {
        // SAFETY: the caller's promise.
        let (json, bytes) = unsafe { sections(message) }?;
        Ok(Self {
            json: json.to_vec(),
            bytes: bytes.to_vec(),
        })
    }
}

/// The JSON and the byte section of a host's message.
///
/// # Safety
/// `message` is null or points to a message, and that and its pointers stay valid as long as the result is used.
unsafe fn sections<'a>(message: *const HcMessage) -> Result<(&'a [u8], &'a [u8]), Error> {
    // SAFETY: the caller's promise.
    let message = unsafe { message.as_ref() }.ok_or_else(|| Error::invalid_field("message"))?;
    let section = |pointer: *const u8, length: usize, field| {
        if length == 0 {
            Ok(&[][..])
        } else if pointer.is_null() || length > isize::MAX as usize {
            Err(Error::invalid_field(field))
        } else {
            // SAFETY: not null, a possible length, and valid by the caller's promise.
            Ok(unsafe { slice::from_raw_parts(pointer, length) })
        }
    };
    let json = section(message.json, message.json_len, "json")?;
    Ok((json, section(message.bytes, message.bytes_len, "bytes")?))
}

fn from_json<'a, T: Deserialize<'a>>(json: &'a [u8]) -> Result<T, Error> {
    serde_json::from_slice(json).map_err(|error| {
        // The text of serde's error quotes the message.
        Error::new("invalid_message")
            .with("line", error.line())
            .with("column", error.column())
    })
}

fn to_json(value: &impl Serialize) -> Vec<u8> {
    serde_json::to_vec(value).expect("only string keys")
}

/// What a host gets instead of a result. Never put an argument, an environment value, a token or stdin into it.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Error {
    pub kind: Cow<'static, str>,
    #[serde(default)]
    pub fields: Map<String, Value>,
}

impl Error {
    pub fn new(kind: &'static str) -> Self {
        Self {
            kind: kind.into(),
            fields: Map::new(),
        }
    }

    pub fn with(mut self, field: &str, value: impl Into<Value>) -> Self {
        self.fields.insert(field.into(), value.into());
        self
    }

    pub fn cancelled() -> Self {
        Self::new("cancelled")
    }

    pub fn invalid_field(field: &str) -> Self {
        Self::new("invalid_message").with("field", field)
    }
}

impl From<GitError> for Error {
    fn from(error: GitError) -> Self {
        match error {
            GitError::Cancelled => Self::cancelled(),
            GitError::Timeout => Self::new("timeout"),
            GitError::LaunchFailed(message) => Self::new("launch_failed").with("message", message),
            GitError::HostFailed(cause) => Self::new("host_failed").with("cause", cause),
            GitError::Failed {
                exit_code,
                stdout_tail,
                stderr_tail,
            } => Self::new("git_failed")
                .with("exit_code", exit_code)
                .with("stdout_tail", stdout_tail)
                .with("stderr_tail", stderr_tail),
        }
    }
}

// MARK: - Panics

thread_local! {
    /// Set while `guard` runs on this thread: where it panicked, empty before that.
    static PANIC_AT: RefCell<Option<String>> = const { RefCell::new(None) };
}

/// Runs `body` and turns a panic into an error. The text of a panic may quote data, so it goes nowhere, not even to
/// stderr as Rust's own hook would send it; only the place in the source is kept.
fn guard<T>(body: impl FnOnce() -> T) -> Result<T, Error> {
    static HOOK: Once = Once::new();
    HOOK.call_once(|| {
        let default = panic::take_hook();
        panic::set_hook(Box::new(move |info| {
            let place = info.location().map(ToString::to_string);
            let is_guarded = PANIC_AT.with_borrow_mut(|at| {
                at.as_mut()
                    .map(|at| *at = place.unwrap_or_default())
                    .is_some()
            });
            if !is_guarded {
                default(info);
            }
        }));
    });
    // A callback can call the core again on the same thread, so the outer value comes back afterwards.
    let outer = PANIC_AT.replace(Some(String::new()));
    let result = panic::catch_unwind(AssertUnwindSafe(body));
    let place = PANIC_AT.replace(outer);
    result.map_err(|_| Error::new("panic").with("at", place))
}

// MARK: - Handles

type Shared = Arc<dyn Any + Send + Sync>;

static HANDLES: Mutex<BTreeMap<u64, Shared>> = Mutex::new(BTreeMap::new());

/// Keeps `value` for the host until it calls `hc_release`, which drops it on the host's thread: a large value must move
/// its memory to another thread by itself, as `LogStore` does.
pub fn new_handle<T: Any + Send + Sync>(value: T) -> u64 {
    let handle = next_id();
    lock(&HANDLES).insert(handle, Arc::new(value));
    handle
}

/// `None` when the handle is unknown, released or holds something else. The value stays alive while the result does.
pub fn from_handle<T: Any + Send + Sync>(handle: u64) -> Option<Arc<T>> {
    let shared = lock(&HANDLES).get(&handle).cloned();
    shared?.downcast().ok()
}

// MARK: - The host

/// `hc_host_callback`.
pub type HostCallback = unsafe extern "C" fn(
    context: *mut c_void,
    request: u64,
    op: u64,
    op_context: *mut c_void,
    message: *const HcMessage,
);

/// A host's pointer. The core only hands it back.
#[derive(Clone, Copy)]
struct Context(*mut c_void);

// SAFETY: the core never follows the pointer, and the header tells the host that callbacks come on other threads.
unsafe impl Send for Context {}
// SAFETY: as above.
unsafe impl Sync for Context {}

static HOST: OnceLock<(HostCallback, Context)> = OnceLock::new();

/// The requests whose op still waits. Dropping an entry wakes the op without an answer.
static REQUESTS: Mutex<BTreeMap<u64, Request>> = Mutex::new(BTreeMap::new());

struct Request {
    op: u64,
    answer: Sender<Result<Message, Error>>,
}

/// Asks the host on behalf of one op. Clones can move to other threads of the op, which must end before the op does.
#[derive(Clone)]
pub struct Host {
    op: u64,
    context: Context,
    cancel: CancelToken,
}

impl Host {
    /// Sends the host a request and waits for its answer: its reply, the error it answered with, or `cancelled` once the
    /// op is.
    pub fn ask(&self, json: &impl Serialize, bytes: &[u8]) -> Result<Message, Error> {
        let (callback, context) = HOST.get().ok_or_else(|| Error::new("no_host"))?;
        let json = to_json(json);
        let request = next_id();
        let (answer, answered) = channel();
        // Before the callback, which may already answer.
        let op = self.op;
        lock(&REQUESTS).insert(request, Request { op, answer });
        // After the insert: a cancel from now on finds the request, an earlier one shows here.
        if self.cancel.is_cancelled() {
            lock(&REQUESTS).remove(&request);
            return Err(Error::cancelled());
        }
        let message = HcMessage::borrowed(&json, bytes);
        // SAFETY: the host's function, with the pointers it gave for it and a message that outlives the call.
        unsafe { callback(context.0, request, op, self.context.0, &raw const message) };
        answered.recv().unwrap_or_else(|_| Err(Error::cancelled()))
    }
}

// MARK: - Ops

/// `hc_event_callback`.
pub type EventCallback =
    unsafe extern "C" fn(context: *mut c_void, op: u64, kind: i32, message: *const HcMessage);

/// The running ops.
static OPS: Mutex<BTreeMap<u64, CancelToken>> = Mutex::new(BTreeMap::new());

/// A running op, as its closure sees it. The closure cannot keep it, so no item can follow the final event.
pub struct Op {
    host: Host,
    callback: EventCallback,
}

impl Op {
    /// Sends the host an item, and blocks while the host handles it. The host expects one at a time, so an op with
    /// threads of its own sends all items from one of them.
    pub fn item(&self, json: &impl Serialize, bytes: &[u8]) {
        self.emit(EVENT_ITEM, &to_json(json), bytes);
    }

    pub fn host(&self) -> &Host {
        &self.host
    }

    /// An op that does more than run git and ask the host checks this from time to time.
    pub fn cancel(&self) -> &CancelToken {
        &self.host.cancel
    }

    fn emit(&self, kind: i32, json: &[u8], bytes: &[u8]) {
        let message = HcMessage::borrowed(json, bytes);
        // SAFETY: the host's function, with the pointer it gave for it and a message that outlives the call.
        unsafe { (self.callback)(self.host.context.0, self.host.op, kind, &raw const message) };
    }
}

/// `hc_start` with `run` as the op: it runs on a thread of its own, and its result (or panic) is the final event.
///
/// # Safety
/// As the header says for `hc_start`.
pub unsafe fn start(
    request: *const HcMessage,
    callback: Option<EventCallback>,
    context: *mut c_void,
    run: impl FnOnce(&Op, Message) -> Result<Message, Error> + Send + 'static,
) -> u64 {
    let Some(callback) = callback else { return 0 };
    let started = guard(|| {
        // SAFETY: the caller's promise. An unreadable request is an error of the op, where the host sees it.
        let request = unsafe { Message::read(request) };
        let id = next_id();
        let host = Host {
            op: id,
            context: Context(context),
            cancel: CancelToken::new(),
        };
        lock(&OPS).insert(id, host.cancel.clone());
        let op = Op { host, callback };
        let body = move || {
            let result = guard(|| {
                if op.cancel().is_cancelled() {
                    return Err(Error::cancelled());
                }
                run(&op, request?)
            });
            lock(&OPS).remove(&id);
            match result.flatten() {
                Ok(message) => op.emit(EVENT_DONE, &message.json, &message.bytes),
                Err(error) => op.emit(EVENT_FAILED, &to_json(&error), &[]),
            }
        };
        let thread = thread::Builder::new().name("histq-op".into());
        if thread.spawn(body).is_err() {
            lock(&OPS).remove(&id);
            return 0;
        }
        id
    });
    started.unwrap_or(0)
}

/// `hc_call` with `run` as the call.
///
/// # Safety
/// As the header says for `hc_call`.
pub unsafe fn call(
    request: *const HcMessage,
    reply: *mut HcMessage,
    run: impl FnOnce(Message) -> Result<Message, Error>,
) -> i32 {
    // SAFETY: the caller's promise.
    unsafe { answer(reply, || run(Message::read(request)?)) }
}

/// # Safety
/// `reply` is null or valid for a write.
unsafe fn answer(reply: *mut HcMessage, run: impl FnOnce() -> Result<Message, Error>) -> i32 {
    if reply.is_null() {
        return BAD_ARGUMENT;
    }
    let result = guard(run);
    let (status, message) = match result.flatten() {
        Ok(message) => (OK, message),
        Err(error) => (FAILED, Message::new(&error, Vec::new())),
    };
    // `hc_free` takes the memory back, so it needs the pointers of the boxes themselves, not of a borrow.
    let give = |bytes: Vec<u8>| -> (*const u8, usize) {
        if bytes.is_empty() {
            return (ptr::null(), 0);
        }
        let length = bytes.len();
        (Box::into_raw(bytes.into_boxed_slice()).cast(), length)
    };
    let (json, json_len) = give(message.json);
    let (bytes, bytes_len) = give(message.bytes);
    let owned = HcMessage {
        json,
        json_len,
        bytes,
        bytes_len,
    };
    // SAFETY: not null, and valid by the caller's promise.
    unsafe { reply.write(owned) };
    status
}

// MARK: - The ops of the core

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
enum StartRequest {
    #[serde(rename = "git.run")]
    GitRun(Git),
    #[serde(rename = "git.stream")]
    GitStream(Git),
    #[serde(rename = "log.read")]
    LogRead(LogRead),
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Git {
    program: String,
    args: Vec<String>,
    cwd: String,
    env: BTreeMap<String, String>,
    stop_mode: StopModeName,
    stdin: Option<Span>,
    timeout_ms: Option<u64>,
    allowed_exit_codes: Option<Vec<i32>>,
    #[serde(default)]
    report_start: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum StopModeName {
    Interrupt,
    KillTree,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct LogRead {
    git: Git,
    order: Order,
    coloring: Coloring,
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum Order {
    Date,
    Branch,
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum Coloring {
    Branch,
    Column,
}

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum Item {
    Stdout(Span),
    Stderr(Span),
    Version {
        handle: u64,
        total: usize,
        complete: bool,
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

#[derive(Serialize)]
struct LogDone {
    total_us: u64,
    first_page_us: Option<u64>,
    index_us: u64,
    layout_us: u64,
}

impl Git {
    fn command(self, op: &Op, request: &Message) -> Result<GitCommand, Error> {
        let stop_mode = match self.stop_mode {
            StopModeName::KillTree => StopMode::KillTree,
            #[cfg(unix)]
            StopModeName::Interrupt => StopMode::Interrupt,
            #[cfg(not(unix))]
            StopModeName::Interrupt => return Err(Error::invalid_field("stop_mode")),
        };
        // A relative one could find a program that the opened repository brings along.
        for (field, path) in [("program", &self.program), ("cwd", &self.cwd)] {
            if !Path::new(path).is_absolute() {
                return Err(Error::invalid_field(field));
            }
        }
        let mut command = GitCommand::new(self.program, self.cwd, stop_mode);
        command.args = self.args.into_iter().map(Into::into).collect();
        command.env = self
            .env
            .into_iter()
            .map(|(name, value)| (name.into(), value.into()))
            .collect();
        command.stdin = match self.stdin {
            Some(span) => Some(request.span(span)?.to_vec()),
            None => None,
        };
        command.timeout = self.timeout_ms.map(Duration::from_millis);
        if let Some(allowed) = self.allowed_exit_codes {
            command.allowed_exit_codes = allowed;
        }
        if self.report_start {
            let host = op.host().clone();
            command.on_started = Some(Box::new(move |pid| {
                match host.ask(&HostRequest::ProcessStarted { pid }, &[]) {
                    Ok(_) => Ok(()),
                    Err(error) => Err(error.kind.into_owned()),
                }
            }));
        }
        Ok(command)
    }
}

/// The most output in one item.
const BATCH_BYTES: usize = 64 * 1024;
/// How long output waits for more. Git writes a log line by line into a pipe, and a host pays more for an item than for a
/// line.
const BATCH_TIME: Duration = Duration::from_millis(5);
/// The batches waiting for the host. A slow host slows git down instead of growing the memory.
const QUEUED_BATCHES: usize = 16;

/// Git's output on its way from the thread that runs git to the one that calls the host.
#[derive(Default)]
struct Batches {
    state: Mutex<BatchState>,
    changed: Condvar,
}

#[derive(Default)]
struct BatchState {
    queue: VecDeque<(Source, Vec<u8>)>,
    is_ended: bool,
}

impl Batches {
    fn add(&self, source: Source, bytes: &[u8]) {
        let is_full = |state: &mut BatchState| state.queue.len() >= QUEUED_BATCHES;
        let mut state = self
            .changed
            .wait_while(lock(&self.state), is_full)
            .unwrap_or_else(PoisonError::into_inner);
        match state.queue.back_mut() {
            Some((last, batch)) if *last == source && batch.len() + bytes.len() <= BATCH_BYTES => {
                batch.extend_from_slice(bytes);
            }
            _ => {
                state.queue.push_back((source, bytes.to_vec()));
                self.changed.notify_all();
            }
        }
    }

    /// The next batch, once it is full or old enough; `None` at the end.
    fn next(&self) -> Option<(Source, Vec<u8>)> {
        let is_empty = |state: &mut BatchState| state.queue.is_empty() && !state.is_ended;
        let state = self
            .changed
            .wait_while(lock(&self.state), is_empty)
            .unwrap_or_else(PoisonError::into_inner);
        let can_grow = |state: &mut BatchState| {
            state.queue.len() == 1 && state.queue[0].1.len() < BATCH_BYTES && !state.is_ended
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

/// Runs `command` and sends its output as items. All of them are sent when it returns; after a cancel no more are.
fn stream(op: &Op, command: GitCommand) -> Result<GitOutput, Error> {
    let batches = Batches::default();
    let send = || {
        while let Some((source, bytes)) = batches.next() {
            let span = Span(0, bytes.len() as u64);
            let item = match source {
                Source::Stdout => Item::Stdout(span),
                Source::Stderr => Item::Stderr(span),
            };
            if !op.cancel().is_cancelled() {
                op.item(&item, &bytes);
            }
        }
    };
    thread::scope(|scope| {
        let _end = EndBatches(&batches);
        thread::Builder::new()
            .name("histq-op-items".into())
            .spawn_scoped(scope, send)
            .map_err(|error| GitError::LaunchFailed(error.to_string()))?;
        Ok(command.stream(op.cancel(), |source, bytes| batches.add(source, bytes))?)
    })
}

/// The ops of `hc_start`.
pub fn run_op(op: &Op, request: Message) -> Result<Message, Error> {
    match request.parse()? {
        StartRequest::GitRun(git) => {
            let output = git.command(op, &request)?.run(op.cancel())?;
            let done = GitDone {
                exit_code: output.exit_code,
                stdout: Some(Span(0, output.stdout.len() as u64)),
                stderr_tail: output.stderr_tail,
            };
            Ok(Message::new(&done, output.stdout))
        }
        StartRequest::GitStream(git) => {
            let command = git.command(op, &request)?;
            let output = stream(op, command)?;
            let done = GitDone {
                exit_code: output.exit_code,
                stdout: None,
                stderr_tail: output.stderr_tail,
            };
            Ok(Message::new(&done, Vec::new()))
        }
        StartRequest::LogRead(LogRead {
            git,
            order,
            coloring,
        }) => {
            let order = match order {
                Order::Date => LogOrder::Date,
                Order::Branch => LogOrder::Branch,
            };
            let coloring = match coloring {
                Coloring::Branch => LaneColoring::Branch,
                Coloring::Column => LaneColoring::Column,
            };
            let command = git.command(op, &request)?;
            let timings = LogStore::read(command, order, coloring, op.cancel(), |store| {
                let (total, complete) = (store.len(), store.is_complete());
                let handle = new_handle(store);
                let version = Item::Version {
                    handle,
                    total,
                    complete,
                };
                op.item(&version, &[]);
            })?;
            let microseconds = |time: Duration| time.as_micros() as u64;
            let done = LogDone {
                total_us: microseconds(timings.total),
                first_page_us: timings.first_page.map(microseconds),
                index_us: microseconds(timings.index),
                layout_us: microseconds(timings.layout),
            };
            Ok(Message::new(&done, Vec::new()))
        }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
enum CallRequest<'a> {
    #[serde(rename = "log.find")]
    LogFind(LogFind),
    #[serde(rename = "syntax.languages")]
    SyntaxLanguages {},
    #[serde(rename = "syntax.language", borrow)]
    SyntaxLanguage(text::LanguageOf<'a>),
    #[serde(rename = "syntax.scan", borrow)]
    SyntaxScan(text::Scan<'a>),
    #[serde(rename = "syntax.text", borrow)]
    SyntaxText(text::ScanText<'a>),
    #[serde(rename = "fuzzy.rank", borrow)]
    FuzzyRank(text::Rank<'a>),
    #[serde(rename = "fuzzy.score", borrow)]
    FuzzyScore(text::Score<'a>),
    #[serde(rename = "fuzzy.keywords", borrow)]
    FuzzyKeywords(text::Keywords<'a>),
    #[serde(rename = "tabs.normalized")]
    TabsNormalized {},
    #[serde(rename = "tabs.segments")]
    TabsSegments {},
    #[serde(rename = "tabs.destinations")]
    TabsDestinations {},
    #[serde(rename = "tabs.move")]
    TabsMove {},
    #[serde(rename = "tabs.archive")]
    TabsArchive {},
    #[serde(rename = "shortcuts.catalog")]
    ShortcutsCatalog(model::Catalog),
    #[serde(rename = "shortcuts.parse", borrow)]
    ShortcutsParse(model::ParseCombo<'a>),
    #[serde(rename = "shortcuts.key", borrow)]
    ShortcutsKey(model::MakeCombo<'a>),
    #[serde(rename = "shortcuts.load", borrow)]
    ShortcutsLoad(model::Load<'a>),
    #[serde(rename = "shortcuts.set", borrow)]
    ShortcutsSet(model::Set<'a>),
    #[serde(rename = "shortcuts.refusal", borrow)]
    ShortcutsRefusal(model::Refusal<'a>),
    #[serde(rename = "shortcuts.conflict", borrow)]
    ShortcutsConflict(model::Conflict<'a>),
    #[serde(rename = "icons.rules")]
    IconsRules {},
    #[serde(rename = "icons.file_name")]
    IconsFileName {},
    #[serde(rename = "icons.sniff")]
    IconsSniff {},
    #[serde(rename = "icons.message")]
    IconsMessage(model::IconProblem),
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct LogFind {
    handle: u64,
    hash: String,
}

#[derive(Serialize)]
struct Found {
    row: Option<usize>,
}

/// The calls of `hc_call`.
pub fn run_call(request: Message) -> Result<Message, Error> {
    run_call_on(&request.json, &request.bytes)
}

/// Reads the host's memory in place: a scan of one line costs less than the copies of its message would.
fn run_call_on(json: &[u8], bytes: &[u8]) -> Result<Message, Error> {
    match from_json(json)? {
        CallRequest::LogFind(request) => log_find(request),
        CallRequest::SyntaxLanguages {} => Ok(text::languages()),
        CallRequest::SyntaxLanguage(request) => Ok(request.run()),
        CallRequest::SyntaxScan(request) => request.run(bytes),
        CallRequest::SyntaxText(request) => request.run(bytes),
        CallRequest::FuzzyRank(request) => request.run(bytes),
        CallRequest::FuzzyScore(request) => Ok(request.run()),
        CallRequest::FuzzyKeywords(request) => Ok(request.run()),
        CallRequest::TabsNormalized {} => model::normalized(bytes),
        CallRequest::TabsSegments {} => model::segments(bytes),
        CallRequest::TabsDestinations {} => model::destinations(bytes),
        CallRequest::TabsMove {} => model::moved(bytes),
        CallRequest::TabsArchive {} => model::archive(bytes),
        CallRequest::ShortcutsCatalog(request) => Ok(request.run()),
        CallRequest::ShortcutsParse(request) => Ok(request.run()),
        CallRequest::ShortcutsKey(request) => request.run(),
        CallRequest::ShortcutsLoad(request) => Ok(request.run()),
        CallRequest::ShortcutsSet(request) => request.run(),
        CallRequest::ShortcutsRefusal(request) => request.run(),
        CallRequest::ShortcutsConflict(request) => request.run(),
        CallRequest::IconsRules {} => Ok(model::icon_rules()),
        CallRequest::IconsFileName {} => Ok(model::icon_file_name(bytes)),
        CallRequest::IconsSniff {} => Ok(model::sniff_icon(bytes)),
        CallRequest::IconsMessage(problem) => Ok(problem.message()),
    }
}

fn log_find(LogFind { handle, hash }: LogFind) -> Result<Message, Error> {
    let store = from_handle::<LogStore>(handle).ok_or_else(|| Error::new("no_handle"))?;
    let hash = Oid::from_hex(hash.as_bytes()).ok_or_else(|| Error::invalid_field("hash"))?;
    let row = store.find(&hash);
    Ok(Message::new(&Found { row }, Vec::new()))
}

// MARK: - Log rows

/// `hc_log_window`.
#[repr(C)]
struct Window {
    total: u64,
    count: u32,
    segment_count: u32,
    lanes: u32,
    complete: u32,
}

/// `hc_range`.
#[repr(C)]
#[derive(Clone, Copy)]
struct Range {
    start: u32,
    count: u32,
}

/// `hc_log_row`.
#[repr(C)]
struct Row {
    author_time: i64,
    committer_time: i64,
    hash: [u8; 32],
    parents: Range,
    author_name: Range,
    author_email: Range,
    subject: Range,
    top: Range,
    bottom: Range,
    lane: u32,
    width: u32,
    color: u32,
    hash_len: u32,
}

/// `hc_log_segment`: a `GraphSegment` whose last byte is set too.
#[repr(C)]
struct Segment {
    from: u32,
    to: u32,
    owner: i32,
    color: u8,
    shape: u8,
    dashed: u8,
    reserved: u8,
}

// The layout the header documents.
const _: () = {
    assert!(size_of::<Window>() == 24);
    assert!(offset_of!(Window, total) == 0);
    assert!(offset_of!(Window, count) == 8);
    assert!(offset_of!(Window, segment_count) == 12);
    assert!(offset_of!(Window, lanes) == 16);
    assert!(offset_of!(Window, complete) == 20);

    assert!(size_of::<Range>() == 8);
    assert!(offset_of!(Range, start) == 0);
    assert!(offset_of!(Range, count) == 4);

    assert!(size_of::<Row>() == 112);
    assert!(offset_of!(Row, author_time) == 0);
    assert!(offset_of!(Row, committer_time) == 8);
    assert!(offset_of!(Row, hash) == 16);
    assert!(offset_of!(Row, parents) == 48);
    assert!(offset_of!(Row, author_name) == 56);
    assert!(offset_of!(Row, author_email) == 64);
    assert!(offset_of!(Row, subject) == 72);
    assert!(offset_of!(Row, top) == 80);
    assert!(offset_of!(Row, bottom) == 88);
    assert!(offset_of!(Row, lane) == 96);
    assert!(offset_of!(Row, width) == 100);
    assert!(offset_of!(Row, color) == 104);
    assert!(offset_of!(Row, hash_len) == 108);

    assert!(size_of::<Segment>() == 16);
    assert!(offset_of!(Segment, from) == 0);
    assert!(offset_of!(Segment, to) == 4);
    assert!(offset_of!(Segment, owner) == 8);
    assert!(offset_of!(Segment, color) == 12);
    assert!(offset_of!(Segment, shape) == 13);
    assert!(offset_of!(Segment, dashed) == 14);
    assert!(offset_of!(Segment, reserved) == 15);
};

/// The bytes of one or more `Window`, `Row` or `Segment`.
fn as_bytes<T>(values: &[T]) -> &[u8] {
    // SAFETY: the three types have no padding (their fields add up to the sizes asserted above), so every byte is set.
    unsafe { slice::from_raw_parts(values.as_ptr().cast(), size_of_val(values)) }
}

/// A window's parts in the order they are written.
struct Parts {
    window: Window,
    rows: Vec<Row>,
    segments: Vec<Segment>,
    text: Vec<u8>,
}

/// `None` when an offset does not fit `u32`.
fn window(store: &LogStore, first: u64, count: u32) -> Option<Parts> {
    let first = usize::try_from(first)
        .unwrap_or(usize::MAX)
        .min(store.len());
    let end = first.saturating_add(count as usize).min(store.len());
    let source = || (first..end).filter_map(|row| store.row(row));

    let segment_count = source()
        .map(|row| row.top().len() + row.bottom().len())
        .sum();
    let segments_at = size_of::<Window>() + (end - first) * size_of::<Row>();
    let text_at = segments_at + segment_count * size_of::<Segment>();
    let mut rows = Vec::with_capacity(end - first);
    let mut segments = Vec::with_capacity(segment_count);
    let mut text = Vec::new();
    let range = |start: usize, count: usize| {
        Some(Range {
            start: u32::try_from(start).ok()?,
            count: u32::try_from(count).ok()?,
        })
    };
    for row in source() {
        let mut half = |half: &[GraphSegment]| {
            let start = segments_at + segments.len() * size_of::<Segment>();
            segments.extend(half.iter().map(|segment| Segment {
                from: segment.from,
                to: segment.to,
                owner: segment.owner,
                color: segment.color,
                shape: segment.shape as u8,
                dashed: segment.dashed.into(),
                reserved: 0,
            }));
            range(start, half.len())
        };
        let (top, bottom) = (half(row.top())?, half(row.bottom())?);
        let mut add = |bytes: &str| {
            let start = text_at + text.len();
            text.extend_from_slice(bytes.as_bytes());
            range(start, bytes.len())
        };
        let (author_name, author_email) = (add(row.author_name())?, add(row.author_email())?);
        let subject = add(row.subject())?;
        let parents = range(text_at + text.len(), row.parents().len())?;
        for parent in row.parents() {
            text.extend_from_slice(parent.as_bytes());
        }
        let id = row.hash();
        let mut hash = [0; 32];
        hash[..id.as_bytes().len()].copy_from_slice(id.as_bytes());
        rows.push(Row {
            author_time: row.author_time(),
            committer_time: row.committer_time(),
            hash,
            parents,
            author_name,
            author_email,
            subject,
            top,
            bottom,
            lane: row.lane(),
            width: row.width(),
            color: row.color().into(),
            hash_len: id.as_bytes().len() as u32,
        });
    }
    let window = Window {
        total: store.len() as u64,
        count: rows.len() as u32,
        segment_count: segments.len() as u32,
        lanes: store.lanes(),
        complete: store.is_complete().into(),
    };
    Some(Parts {
        window,
        rows,
        segments,
        text,
    })
}

// MARK: - The C functions

#[unsafe(no_mangle)]
pub extern "C" fn hc_abi_version() -> u32 {
    ABI_VERSION
}

#[unsafe(no_mangle)]
pub extern "C" fn hc_build_info() -> *const c_char {
    #[derive(Serialize)]
    struct BuildInfo {
        hash: &'static str,
        clean: &'static str,
        rustc: &'static str,
        profile: &'static str,
    }
    static INFO: OnceLock<CString> = OnceLock::new();
    let info = INFO.get_or_init(|| {
        let info = BuildInfo {
            hash: option_env!("HISTQ_CORE_HASH").unwrap_or("dev"),
            clean: option_env!("HISTQ_CORE_CLEAN").unwrap_or("dev"),
            rustc: option_env!("HISTQ_CORE_RUSTC").unwrap_or("dev"),
            profile: if cfg!(debug_assertions) {
                "debug"
            } else {
                "release"
            },
        };
        // JSON escapes a zero byte, so this cannot fail.
        CString::new(to_json(&info)).unwrap_or_default()
    });
    info.as_ptr()
}

/// # Safety
/// See the header.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn hc_call(request: *const HcMessage, reply: *mut HcMessage) -> i32 {
    // SAFETY: the host's promise.
    unsafe {
        answer(reply, || {
            let (json, bytes) = sections(request)?;
            run_call_on(json, bytes)
        })
    }
}

/// # Safety
/// See the header.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn hc_free(reply: *mut HcMessage) {
    if reply.is_null() {
        return;
    }
    // SAFETY: not null, and valid by the host's promise.
    let message = unsafe { reply.replace(HcMessage::EMPTY) };
    for (pointer, length) in [
        (message.json, message.json_len),
        (message.bytes, message.bytes_len),
    ] {
        if !pointer.is_null() {
            let slice = ptr::slice_from_raw_parts_mut(pointer.cast_mut(), length);
            // SAFETY: a boxed slice of `call`, which gave it away.
            drop(unsafe { Box::from_raw(slice) });
        }
    }
}

/// # Safety
/// See the header.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn hc_start(
    request: *const HcMessage,
    callback: Option<EventCallback>,
    context: *mut c_void,
) -> u64 {
    // SAFETY: the host's promise.
    unsafe { start(request, callback, context, run_op) }
}

#[unsafe(no_mangle)]
pub extern "C" fn hc_cancel(op: u64) {
    let _ = guard(|| {
        let cancel = lock(&OPS).get(&op).cloned();
        if let Some(cancel) = cancel {
            // First, so that an op woken below sees that it is cancelled.
            cancel.cancel();
            lock(&REQUESTS).retain(|_, request| request.op != op);
        }
    });
}

/// # Safety
/// See the header.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn hc_set_host(callback: Option<HostCallback>, context: *mut c_void) -> i32 {
    match callback {
        Some(callback) if HOST.set((callback, Context(context))).is_ok() => OK,
        _ => BAD_ARGUMENT,
    }
}

/// # Safety
/// See the header.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn hc_host_reply(request: u64, status: i32, message: *const HcMessage) {
    let _ = guard(|| {
        let Some(request) = lock(&REQUESTS).remove(&request) else {
            return;
        };
        let message = if message.is_null() {
            Ok(Message::default())
        } else {
            // SAFETY: the host's promise.
            unsafe { Message::read(message) }
        };
        let answer = message.and_then(|message| match status {
            OK => Ok(message),
            _ => Err(message.parse().unwrap_or(Error::new("host_failed"))),
        });
        let _ = request.answer.send(answer);
    });
}

#[unsafe(no_mangle)]
pub extern "C" fn hc_release(handle: u64) {
    let _ = guard(|| {
        let shared = lock(&HANDLES).remove(&handle);
        // Without the lock: this may drop the value.
        drop(shared);
    });
}

/// # Safety
/// See the header.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn hc_log_rows(
    handle: u64,
    first: u64,
    count: u32,
    buffer: *mut c_void,
    capacity: usize,
    needed: *mut usize,
) -> i32 {
    if needed.is_null() {
        return BAD_ARGUMENT;
    }
    // SAFETY: not null, and valid by the host's promise.
    unsafe { needed.write(0) };
    // Rows and segments are read in place, so they must be aligned.
    if (buffer.is_null() && capacity > 0) || !buffer.addr().is_multiple_of(8) {
        return BAD_ARGUMENT;
    }
    let status = guard(|| {
        let Some(store) = from_handle::<LogStore>(handle) else {
            return NO_HANDLE;
        };
        let Some(parts) = window(&store, first, count) else {
            return TOO_LARGE;
        };
        let parts = [
            as_bytes(slice::from_ref(&parts.window)),
            as_bytes(&parts.rows),
            as_bytes(&parts.segments),
            &parts.text,
        ];
        let size = parts.iter().map(|part| part.len()).sum();
        // SAFETY: not null, and valid by the host's promise.
        unsafe { needed.write(size) };
        if size > capacity {
            return BUFFER_TOO_SMALL;
        }
        let mut to = buffer.cast::<u8>();
        for part in parts {
            // SAFETY: all parts together fit the buffer, which is the host's own memory.
            unsafe {
                ptr::copy_nonoverlapping(part.as_ptr(), to, part.len());
                to = to.add(part.len());
            }
        }
        OK
    });
    status.unwrap_or(FAILED)
}
