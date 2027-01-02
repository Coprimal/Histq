//! The C interface of `histq-core`. `include/histq_core.h` is the contract: messages, threads, ownership, row layout.
//!
//! An op runs on a thread of its own, because everything in the core blocks: git, a log read, a wait for the host.
//!
//! Another crate can add ops: it links this one, which brings the C functions along, and exports a function of its own
//! that hands `start` (or `call`) a closure. The closure gets the same `Op` and the same guarantees as the ops here, and
//! can pass a request it does not know on to `run_op` (or `run_call`).

mod diff;
mod git_env;
pub mod hosting;
mod log;
mod log_queries;
mod markdown;
mod merge;
mod model;
mod ops;
mod paths;
mod process;
mod read;
mod search;
mod state;
mod text;

use std::any::Any;
use std::borrow::Cow;
use std::cell::RefCell;
use std::collections::BTreeMap;
use std::ffi::{CString, c_char, c_void};
use std::panic::{self, AssertUnwindSafe};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::mpsc::{Sender, channel};
use std::sync::{Arc, Mutex, MutexGuard, Once, OnceLock, PoisonError};
use std::{ptr, slice, thread};

use histq_core::log_store::LogStore;
use histq_core::ops::submodules::Update;
use histq_core::process::CancelToken;
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};

pub use process::Git;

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

impl Span {
    /// Its part of a byte section.
    fn of(self, bytes: &[u8]) -> Result<&[u8], Error> {
        let Self(offset, length) = self;
        let bytes = usize::try_from(offset)
            .ok()
            .and_then(|offset| bytes.get(offset..));
        let length = usize::try_from(length).ok();
        bytes
            .zip(length)
            .and_then(|(bytes, length)| bytes.get(..length))
            .ok_or_else(|| Error::invalid_field("bytes"))
    }
}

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

    pub fn span(&self, span: Span) -> Result<&[u8], Error> {
        span.of(&self.bytes)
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

    /// With the fields of a JSON object.
    fn with_all(mut self, fields: Value) -> Self {
        if let Value::Object(fields) = fields {
            self.fields.extend(fields);
        }
        self
    }

    pub fn cancelled() -> Self {
        Self::new("cancelled")
    }

    pub fn invalid_field(field: &str) -> Self {
        Self::new("invalid_message").with("field", field)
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
            // The threads of a log read, of several gits or requests at once and of the check before a git, which a
            // guarded call waits for.
            let is_waited_for = matches!(
                thread::current().name(),
                Some(
                    "histq-log-git"
                        | "histq-log-input"
                        | "histq-git-together"
                        | "histq-git-guard"
                        | histq_core::hosting::THREAD_NAME
                )
            );
            if !is_guarded && !is_waited_for {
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
    outlives_cancel: bool,
    group: Option<u64>,
    answer: Sender<Result<Message, Error>>,
}

/// Asks the host on behalf of one op. Clones can move to other threads of the op, which must end before the op does.
#[derive(Clone)]
pub struct Host {
    op: u64,
    context: Context,
    cancel: CancelToken,
    /// `hc_cancel` leaves its open requests alone.
    outlives_cancel: bool,
    /// The requests of code hosts that end together when one of them fails.
    group: Option<u64>,
}

impl Host {
    /// The same host for what an op still has to do after a cancel, with a token that nobody cancels.
    fn uncancelled(&self) -> Self {
        Self {
            cancel: CancelToken::new(),
            outlives_cancel: true,
            group: None,
            ..self.clone()
        }
    }

    /// Sends the host a request and waits for its answer: its reply, the error it answered with, or `cancelled` once the
    /// op is.
    pub fn ask(&self, json: &impl Serialize, bytes: &[u8]) -> Result<Message, Error> {
        let (callback, context) = HOST.get().ok_or_else(|| Error::new("no_host"))?;
        let json = to_json(json);
        let request = next_id();
        let (answer, answered) = channel();
        // Before the callback, which may already answer.
        let op = self.op;
        let open = Request {
            op,
            outlives_cancel: self.outlives_cancel,
            group: self.group,
            answer,
        };
        lock(&REQUESTS).insert(request, open);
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
            outlives_cancel: false,
            group: None,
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
enum StartRequest<'a> {
    #[serde(rename = "git.run")]
    GitRun(process::Git),
    #[serde(rename = "git.stream")]
    GitStream(process::Git),
    #[serde(rename = "log.commits")]
    LogCommits(log::ReadCommits),
    #[serde(rename = "log.new_commits")]
    LogNewCommits(log::ReadNewCommits),
    #[serde(rename = "log.read")]
    LogRead(log::Read),
    #[serde(rename = "log.reload")]
    LogReload(log::Reload),
    #[serde(rename = "log.lay_out")]
    LogLayOut(log::LayOut),
    #[serde(rename = "log.authors")]
    LogAuthors(log_queries::Authors),
    #[serde(rename = "log.rows_by")]
    LogRowsBy(log_queries::RowsBy),
    #[serde(rename = "log.catch_up")]
    LogCatchUp(log_queries::CatchUp),
    #[serde(rename = "status.read")]
    StatusRead(read::ReadAll),
    #[serde(rename = "refs.read")]
    RefsRead(read::ReadAll),
    #[serde(rename = "reflog.read")]
    ReflogRead(read::ReadAll),
    #[serde(rename = "stashes.read")]
    StashesRead(read::ReadAll),
    #[serde(rename = "worktrees.read")]
    WorktreesRead(read::ReadWorktrees),
    #[serde(rename = "commit_stats.read")]
    CommitStatsRead(read::ReadCommitStats),
    #[serde(rename = "file_history.pages")]
    FileHistoryPages(read::ReadHistory),
    #[serde(rename = "blame.lines")]
    BlameLines(read::BlameFile),
    #[serde(rename = "blame.read")]
    BlameRead(read::BlameFile),
    #[serde(rename = "submodules.list")]
    SubmodulesList(read::ListSubmodules),
    #[serde(rename = "submodules.recorded")]
    SubmodulesRecorded(read::RecordedSubmodules),
    #[serde(rename = "submodules.change")]
    SubmodulesChange(read::SubmoduleChange),
    #[serde(rename = "submodules.commits")]
    SubmodulesCommits(read::SubmoduleCommits),
    #[serde(rename = "diff.read")]
    DiffRead(diff::ReadDiff),
    #[serde(rename = "diff.patch_text")]
    DiffPatchText(diff::ReadPatch),
    #[serde(rename = "diff.compare_files")]
    DiffCompareFiles(diff::ReadChangedFiles),
    #[serde(rename = "diff.file")]
    DiffFile(diff::ReadFile),
    #[serde(rename = "patch.apply")]
    PatchApply(diff::ApplyPatch),
    #[serde(rename = "patch_file.commits")]
    PatchFileCommits(diff::ExportCommits),
    #[serde(rename = "patch_file.working_tree")]
    PatchFileWorkingTree(diff::ExportWorkingTree),
    #[serde(rename = "patch_file.file")]
    PatchFileFile(diff::ExportFile),
    #[serde(rename = "patch_file.paths")]
    PatchFilePaths(diff::ListPaths),
    #[serde(rename = "patch_file.preview")]
    PatchFilePreview(diff::PreviewPatch),
    #[serde(rename = "merge.source")]
    MergeSource(merge::ReadSource),
    #[serde(rename = "search.add_log")]
    SearchAddLog(search::AddLog),
    #[serde(rename = "paths.first_link_in")]
    PathsFirstLinkIn(paths::FirstLinkIn),
    #[serde(rename = "git_env.read")]
    GitEnvRead(git_env::List),
    #[serde(rename = "git_env.credential_helpers")]
    GitEnvCredentialHelpers(git_env::List),
    #[serde(rename = "git_env.remotes")]
    GitEnvRemotes(git_env::List),
    #[serde(rename = "git_env.remote_groups")]
    GitEnvRemoteGroups(git_env::List),
    #[serde(rename = "git_env.network_token", borrow)]
    GitEnvNetworkToken(git_env::NetworkToken<'a>),
    #[serde(rename = "git_env.pre_push")]
    GitEnvPrePush(git_env::PrePush),
    #[serde(rename = "read_env.drivers")]
    ReadEnvDrivers(git_env::CachedDrivers),
    #[serde(rename = "ssh_key.generate")]
    SshKeyGenerate(git_env::GenerateKey),
    #[serde(rename = "repo_state.read")]
    RepoStateRead(ops::InRepo<ops::ReadState>),
    #[serde(rename = "ops.stage")]
    OpsStage(ops::InRepo<ops::ChangeIndex>),
    #[serde(rename = "ops.unstage")]
    OpsUnstage(ops::InRepo<ops::ChangeIndex>),
    #[serde(rename = "ops.commit")]
    OpsCommit(ops::InRepo<ops::Commit>),
    #[serde(rename = "ops.amend")]
    OpsAmend(ops::InRepo<ops::Amend>),
    #[serde(rename = "ops.edit_message")]
    OpsEditMessage(ops::InRepo<ops::EditMessage>),
    #[serde(rename = "ops.checkout")]
    OpsCheckout(ops::InRepo<ops::Checkout>),
    #[serde(rename = "ops.checkout_files")]
    OpsCheckoutFiles(ops::InRepo<ops::CheckoutFiles>),
    #[serde(rename = "ops.create_branch")]
    OpsCreateBranch(ops::InRepo<ops::CreateBranch>),
    #[serde(rename = "ops.rename_branch")]
    OpsRenameBranch(ops::InRepo<ops::RenameBranch>),
    #[serde(rename = "ops.delete_branch")]
    OpsDeleteBranch(ops::InRepo<ops::DeleteBranch>),
    #[serde(rename = "ops.create_tag")]
    OpsCreateTag(ops::InRepo<ops::CreateTag>),
    #[serde(rename = "ops.delete_tag")]
    OpsDeleteTag(ops::InRepo<ops::DeleteTag>),
    #[serde(rename = "ops.check_name")]
    OpsCheckName(ops::InRepo<ops::CheckName>),
    #[serde(rename = "ops.is_ancestor")]
    OpsIsAncestor(ops::InRepo<ops::CheckAncestor>),
    #[serde(rename = "ops.merge")]
    OpsMerge(ops::InRepo<ops::Merge>),
    #[serde(rename = "ops.fast_forward")]
    OpsFastForward(ops::InRepo<ops::FastForward>),
    #[serde(rename = "ops.rebase")]
    OpsRebase(ops::InRepo<ops::Rebase>),
    #[serde(rename = "ops.cherry_pick")]
    OpsCherryPick(ops::InRepo<ops::CherryPick>),
    #[serde(rename = "ops.revert")]
    OpsRevert(ops::InRepo<ops::Revert>),
    #[serde(rename = "ops.reset")]
    OpsReset(ops::InRepo<ops::Reset>),
    #[serde(rename = "ops.discard")]
    OpsDiscard(ops::InRepo<ops::OnRemote<ops::Discard>>),
    #[serde(rename = "ops.discard_all")]
    OpsDiscardAll(ops::InRepo<ops::DiscardAll>),
    #[serde(rename = "ops.remove_untracked")]
    OpsRemoveUntracked(ops::InRepo<ops::Discard>),
    #[serde(rename = "ops.sequencer")]
    OpsSequencer(ops::InRepo<ops::Sequencer>),
    #[serde(rename = "ops.stash_push")]
    OpsStashPush(ops::InRepo<ops::PushStash>),
    #[serde(rename = "ops.stash_apply")]
    OpsStashApply(ops::InRepo<ops::ApplyStash>),
    #[serde(rename = "ops.stash_drop")]
    OpsStashDrop(ops::InRepo<ops::DropStash>),
    #[serde(rename = "ops.stash_restore_file")]
    OpsStashRestoreFile(ops::InRepo<ops::RestoreStashed>),
    #[serde(rename = "ops.apply_patch")]
    OpsApplyPatch(ops::InRepo<ops::ApplyPatch>),
    #[serde(rename = "ops.apply_mail")]
    OpsApplyMail(ops::InRepo<ops::ApplyMail>),
    #[serde(rename = "rebase.todo")]
    RebaseTodo(ops::InRepo<ops::ReadTodo>),
    #[serde(rename = "ops.rebase_todo")]
    OpsRebaseTodo(ops::InRepo<ops::RebaseRows>),
    #[serde(rename = "ops.set_upstream")]
    OpsSetUpstream(ops::InRepo<ops::SetUpstream>),
    #[serde(rename = "remote.add")]
    RemoteAdd(ops::InRepo<ops::SetRemote>),
    #[serde(rename = "remote.remove")]
    RemoteRemove(ops::InRepo<ops::RemoveRemote>),
    #[serde(rename = "remote.rename")]
    RemoteRename(ops::InRepo<ops::RenameRemote>),
    #[serde(rename = "remote.set_url")]
    RemoteSetUrl(ops::InRepo<ops::SetRemote>),
    #[serde(rename = "ops.resolve")]
    OpsResolve(ops::InRepo<ops::Resolve>),
    #[serde(rename = "ops.merge_tool")]
    OpsMergeTool(ops::InRepo<ops::RunMergeTool>),
    #[serde(rename = "ops.ignore")]
    OpsIgnore(ops::InRepo<ops::Ignore>),
    #[serde(rename = "ops.optimize")]
    OpsOptimize(ops::InRepo<ops::Whole>),
    #[serde(rename = "worktree.add")]
    WorktreeAdd(ops::InRepo<ops::AddWorktree>),
    #[serde(rename = "worktree.remove")]
    WorktreeRemove(ops::InRepo<ops::RemoveWorktree>),
    #[serde(rename = "worktree.prune")]
    WorktreePrune(ops::InRepo<ops::Whole>),
    #[serde(rename = "submodule.update")]
    SubmoduleUpdate(ops::InRepo<ops::OnRemote<Update>>),
    #[serde(rename = "submodule.auto_update")]
    SubmoduleAutoUpdate(ops::InRepo<ops::OnRemote<ops::AutoUpdate>>),
    #[serde(rename = "submodule.sync")]
    SubmoduleSync(ops::InRepo<ops::SyncSubmodules>),
    #[serde(rename = "submodule.add")]
    SubmoduleAdd(ops::InRepo<ops::OnRemote<ops::AddSubmodule>>),
    #[serde(rename = "submodule.remove")]
    SubmoduleRemove(ops::InRepo<ops::RemoveSubmodule>),
    #[serde(rename = "submodule.set_url")]
    SubmoduleSetUrl(ops::InRepo<ops::SetSubmoduleUrl>),
    #[serde(rename = "submodule.set_branch")]
    SubmoduleSetBranch(ops::InRepo<ops::SetSubmoduleBranch>),
    #[serde(rename = "fetch.all")]
    FetchAll(ops::InRepo<ops::OnRemote<ops::FetchAll>>),
    #[serde(rename = "fetch.remote")]
    FetchRemote(ops::InRepo<ops::OnRemote<ops::FetchRemote>>),
    #[serde(rename = "fetch.tag")]
    FetchTag(ops::InRepo<ops::OnRemote<ops::TagOfRemote>>),
    #[serde(rename = "fetch.background")]
    FetchBackground(ops::InRepo<ops::OnRemote<ops::FetchAll>>),
    #[serde(rename = "fetch.remotes")]
    FetchRemotes(ops::InRepo<ops::Whole>),
    #[serde(rename = "fetch.refspec")]
    FetchRefspec(ops::InRepo<ops::OnRemote<ops::FetchRefspec>>),
    #[serde(rename = "fetch.prune_branch")]
    FetchPruneBranch(ops::InRepo<ops::OnRemote<ops::PruneBranch>>),
    #[serde(rename = "fetch.pull_request")]
    FetchPullRequest(ops::InRepo<ops::OnRemote<ops::FetchPullRequest>>),
    #[serde(rename = "pull.run")]
    PullRun(ops::InRepo<ops::OnRemote<ops::Pull>>),
    #[serde(rename = "pull.branch")]
    PullBranch(ops::InRepo<ops::OnRemote<ops::PullBranch>>),
    #[serde(rename = "clone.run")]
    CloneRun(ops::Clone),
    #[serde(rename = "init.run")]
    InitRun(ops::Init),
    #[serde(rename = "demo.create")]
    DemoCreate(ops::CreateDemo),
    #[serde(rename = "remote_tags.read")]
    RemoteTagsRead(ops::InRepo<ops::OnRemote<ops::WholeRemote>>),
    #[serde(rename = "remote_tags.background")]
    RemoteTagsBackground(ops::InRepo<ops::OnRemote<ops::Whole>>),
    #[serde(rename = "push.branch")]
    PushBranch(ops::InRepo<ops::OnRemote<ops::PushBranch>>),
    #[serde(rename = "push.mirror")]
    PushMirror(ops::InRepo<ops::OnRemote<ops::WholeRemote>>),
    #[serde(rename = "push.tag")]
    PushTag(ops::InRepo<ops::OnRemote<ops::TagOfRemote>>),
    #[serde(rename = "push.delete")]
    PushDelete(ops::InRepo<ops::OnRemote<ops::DeleteOnRemote>>),
    #[serde(rename = "push.rename_branch")]
    PushRenameBranch(ops::InRepo<ops::OnRemote<ops::RenameOnRemote>>),
    #[serde(rename = "undo.load")]
    UndoLoad(ops::InRepo<ops::LoadHistory>),
    #[serde(rename = "undo.step")]
    UndoStep(ops::InRepo<ops::Step>),
    #[serde(rename = "lane.wait")]
    LaneWait(process::WaitInLane),
    #[serde(rename = "hostkey.scan")]
    HostkeyScan(process::ScanHost),
    #[serde(rename = "git.find")]
    GitFind(process::FindGit),
    #[cfg(unix)]
    #[serde(rename = "login_shell.path")]
    LoginShellPath(process::AskShell),
    #[serde(rename = "hosting.load")]
    HostingLoad(hosting::RunLoad),
    #[serde(rename = "hosting.call")]
    HostingCall(hosting::CallClient),
    #[serde(rename = "hosting.device.start")]
    HostingDeviceStart(hosting::StartFlow),
    #[serde(rename = "hosting.device.wait")]
    HostingDeviceWait(hosting::WaitForToken),
    #[serde(rename = "hosting.device.refresh")]
    HostingDeviceRefresh(hosting::RefreshToken),
    #[serde(rename = "hosting.oauth.exchange")]
    HostingOAuthExchange(hosting::ExchangeCode),
    #[serde(rename = "hosting.oauth.refresh")]
    HostingOAuthRefresh(hosting::RenewWithClient),
    #[serde(rename = "hosting.refresher.token")]
    HostingRefresherToken(hosting::GetToken),
}

/// The ops of `hc_start`.
pub fn run_op(op: &Op, request: Message) -> Result<Message, Error> {
    match request.parse()? {
        StartRequest::GitRun(git) => git.run(op, &request),
        StartRequest::GitStream(git) => git.stream(op, &request),
        StartRequest::LaneWait(wait) => wait.run(op),
        StartRequest::HostkeyScan(scan) => scan.run(op),
        StartRequest::GitFind(find) => find.run(op),
        #[cfg(unix)]
        StartRequest::LoginShellPath(ask) => ask.run(op),
        StartRequest::HostingLoad(load) => load.run(op),
        StartRequest::HostingCall(call) => call.run(op),
        StartRequest::HostingDeviceStart(start) => start.run(op),
        StartRequest::HostingDeviceWait(wait) => wait.run(op, &request),
        StartRequest::HostingDeviceRefresh(refresh) => refresh.run(op, &request),
        StartRequest::HostingOAuthExchange(exchange) => exchange.run(op, &request),
        StartRequest::HostingOAuthRefresh(refresh) => refresh.run(op, &request),
        StartRequest::HostingRefresherToken(get) => get.run(op, &request),
        StartRequest::LogCommits(read) => read.run(op, &request),
        StartRequest::LogNewCommits(read) => read.run(op, &request),
        StartRequest::LogRead(read) => read.run(op, &request),
        StartRequest::LogReload(reload) => reload.run(op, &request),
        StartRequest::LogLayOut(lay_out) => lay_out.run(op),
        StartRequest::LogAuthors(authors) => authors.run(op, &request),
        StartRequest::LogRowsBy(rows) => rows.run(op, &request),
        StartRequest::LogCatchUp(catch_up) => catch_up.run(op, &request),
        StartRequest::StatusRead(read) => read.status(op, &request),
        StartRequest::RefsRead(read) => read.refs(op, &request),
        StartRequest::ReflogRead(read) => read.reflog(op, &request),
        StartRequest::StashesRead(read) => read.stashes(op, &request),
        StartRequest::WorktreesRead(read) => read.run(op, &request),
        StartRequest::CommitStatsRead(read) => read.run(op, &request),
        StartRequest::FileHistoryPages(read) => read.run(op, &request),
        StartRequest::BlameLines(file) => file.lines(op, &request),
        StartRequest::BlameRead(file) => file.read(op, &request),
        StartRequest::SubmodulesList(list) => list.run(op, &request),
        StartRequest::SubmodulesRecorded(recorded) => recorded.run(op, &request),
        StartRequest::SubmodulesChange(change) => change.run(op, &request),
        StartRequest::SubmodulesCommits(commits) => commits.run(op, &request),
        StartRequest::DiffRead(read) => read.run(op, &request),
        StartRequest::DiffPatchText(read) => read.run(op, &request),
        StartRequest::DiffCompareFiles(read) => read.run(op, &request),
        StartRequest::DiffFile(read) => read.run(op, &request),
        StartRequest::PatchApply(patch) => patch.run(op, &request),
        StartRequest::PatchFileCommits(export) => export.run(op, &request),
        StartRequest::PatchFileWorkingTree(export) => export.run(op, &request),
        StartRequest::PatchFileFile(export) => export.run(op, &request),
        StartRequest::PatchFilePaths(list) => list.run(op, &request),
        StartRequest::PatchFilePreview(preview) => preview.run(op, &request),
        StartRequest::MergeSource(read) => read.run(op, &request),
        StartRequest::SearchAddLog(add) => add.run(op.cancel()),
        StartRequest::PathsFirstLinkIn(first) => first.run(op),
        StartRequest::GitEnvRead(list) => list.drivers(op, &request),
        StartRequest::GitEnvCredentialHelpers(list) => list.credential_helpers(op, &request),
        StartRequest::GitEnvRemotes(list) => list.remotes(op, &request),
        StartRequest::GitEnvRemoteGroups(list) => list.remote_groups(op, &request),
        StartRequest::GitEnvNetworkToken(gate) => gate.run(op, &request),
        StartRequest::GitEnvPrePush(hook) => hook.run(op, &request),
        StartRequest::ReadEnvDrivers(list) => list.run(op, &request),
        StartRequest::SshKeyGenerate(key) => key.run(op),
        StartRequest::RepoStateRead(read) => read.run(op, &request),
        StartRequest::OpsStage(change) => change.stage(op, &request),
        StartRequest::OpsUnstage(change) => change.unstage(op, &request),
        StartRequest::OpsCommit(commit) => commit.run(op, &request),
        StartRequest::OpsAmend(amend) => amend.run(op, &request),
        StartRequest::OpsEditMessage(edit) => edit.run(op, &request),
        StartRequest::OpsCheckout(checkout) => checkout.run(op, &request),
        StartRequest::OpsCheckoutFiles(checkout) => checkout.run(op, &request),
        StartRequest::OpsCreateBranch(create) => create.run(op, &request),
        StartRequest::OpsRenameBranch(rename) => rename.run(op, &request),
        StartRequest::OpsDeleteBranch(delete) => delete.run(op, &request),
        StartRequest::OpsCreateTag(create) => create.run(op, &request),
        StartRequest::OpsDeleteTag(delete) => delete.run(op, &request),
        StartRequest::OpsCheckName(check) => check.run(op, &request),
        StartRequest::OpsIsAncestor(check) => check.run(op, &request),
        StartRequest::OpsMerge(change) => change.run(op, &request),
        StartRequest::OpsFastForward(change) => change.run(op, &request),
        StartRequest::OpsRebase(change) => change.run(op, &request),
        StartRequest::OpsCherryPick(change) => change.run(op, &request),
        StartRequest::OpsRevert(change) => change.run(op, &request),
        StartRequest::OpsReset(change) => change.run(op, &request),
        StartRequest::OpsDiscard(change) => change.run(op, &request),
        StartRequest::OpsDiscardAll(change) => change.run(op, &request),
        StartRequest::OpsRemoveUntracked(change) => change.remove_untracked(op, &request),
        StartRequest::OpsSequencer(change) => change.run(op, &request),
        StartRequest::OpsStashPush(push) => push.run(op, &request),
        StartRequest::OpsStashApply(apply) => apply.run(op, &request),
        StartRequest::OpsStashDrop(drop) => drop.run(op, &request),
        StartRequest::OpsStashRestoreFile(restore) => restore.run(op, &request),
        StartRequest::OpsApplyPatch(patch) => patch.run(op, &request),
        StartRequest::OpsApplyMail(mail) => mail.run(op, &request),
        StartRequest::RebaseTodo(read) => read.run(op, &request),
        StartRequest::OpsRebaseTodo(rebase) => rebase.run(op, &request),
        StartRequest::OpsSetUpstream(change) => change.run(op, &request),
        StartRequest::RemoteAdd(change) => change.add(op, &request),
        StartRequest::RemoteRemove(change) => change.run(op, &request),
        StartRequest::RemoteRename(change) => change.run(op, &request),
        StartRequest::RemoteSetUrl(change) => change.set_url(op, &request),
        StartRequest::OpsResolve(resolve) => resolve.run(op, &request),
        StartRequest::OpsMergeTool(tool) => tool.run(op, &request),
        StartRequest::OpsIgnore(ignore) => ignore.run(op, &request),
        StartRequest::OpsOptimize(optimize) => optimize.optimize(op, &request),
        StartRequest::WorktreeAdd(add) => add.run(op, &request),
        StartRequest::WorktreeRemove(remove) => remove.run(op, &request),
        StartRequest::WorktreePrune(prune) => prune.prune_worktrees(op, &request),
        StartRequest::SubmoduleUpdate(update) => update.run(op, &request),
        StartRequest::SubmoduleAutoUpdate(update) => update.run(op, &request),
        StartRequest::SubmoduleSync(sync) => sync.run(op, &request),
        StartRequest::SubmoduleAdd(add) => add.run(op, &request),
        StartRequest::SubmoduleRemove(remove) => remove.run(op, &request),
        StartRequest::SubmoduleSetUrl(change) => change.run(op, &request),
        StartRequest::SubmoduleSetBranch(change) => change.run(op, &request),
        StartRequest::FetchAll(fetch) => fetch.fetch_all(op, &request),
        StartRequest::FetchRemote(fetch) => fetch.run(op, &request),
        StartRequest::FetchTag(fetch) => fetch.fetch_tag(op, &request),
        StartRequest::FetchBackground(fetch) => fetch.background_fetch(op, &request),
        StartRequest::FetchRemotes(read) => read.fetch_remotes(op, &request),
        StartRequest::FetchRefspec(fetch) => fetch.run(op, &request),
        StartRequest::FetchPruneBranch(prune) => prune.run(op, &request),
        StartRequest::FetchPullRequest(fetch) => fetch.run(op, &request),
        StartRequest::PullRun(pull) => pull.run(op, &request),
        StartRequest::PullBranch(pull) => pull.run(op, &request),
        StartRequest::CloneRun(clone) => clone.run(op, &request),
        StartRequest::InitRun(init) => init.run(op, &request),
        StartRequest::DemoCreate(demo) => demo.run(op, &request),
        StartRequest::RemoteTagsRead(read) => read.read_tags(op, &request),
        StartRequest::RemoteTagsBackground(read) => read.background_tags(op, &request),
        StartRequest::PushBranch(push) => push.run(op, &request),
        StartRequest::PushMirror(push) => push.push_mirror(op, &request),
        StartRequest::PushTag(push) => push.push_tag(op, &request),
        StartRequest::PushDelete(push) => push.run(op, &request),
        StartRequest::PushRenameBranch(push) => push.run(op, &request),
        StartRequest::UndoLoad(load) => load.run(op, &request),
        StartRequest::UndoStep(step) => step.run(op, &request),
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
enum CallRequest<'a> {
    #[serde(rename = "log.arguments")]
    LogArguments(log::Arguments),
    #[serde(rename = "log.find")]
    LogFind(log::Find),
    #[serde(rename = "log.find_all")]
    LogFindAll(log_queries::FindAll),
    #[serde(rename = "log.hashes_at")]
    LogHashesAt(log_queries::HashesAt),
    #[serde(rename = "log.tips")]
    LogTips { handle: u64 },
    #[serde(rename = "log.commits_at")]
    LogCommitsAt(log::CommitsAt),
    #[serde(rename = "log.synthetic")]
    LogSynthetic { handle: u64 },
    #[serde(rename = "log.tips_of")]
    LogTipsOf {},
    #[serde(rename = "log.tips_adding")]
    LogTipsAdding {},
    #[serde(rename = "log.merge_by_date")]
    LogMergeByDate {},
    #[serde(rename = "graph.new")]
    GraphNew(log::NewGraph),
    #[serde(rename = "graph.clone")]
    GraphClone { handle: u64 },
    #[serde(rename = "graph.append")]
    GraphAppend { handle: u64 },
    #[serde(rename = "graph.append_synthetic")]
    GraphAppendSynthetic(log::AppendSynthetic),
    #[serde(rename = "graph.hang")]
    GraphHang(log::Hang),
    #[serde(rename = "graph.waiting")]
    GraphWaiting { handle: u64 },
    #[serde(rename = "graph.claims")]
    GraphClaims(log::Claims),
    #[serde(rename = "graph.worktree_masks")]
    GraphWorktreeMasks(log::Tipped),
    #[serde(rename = "graph.head_reach")]
    GraphHeadReach(log::Tipped),
    #[serde(rename = "graph.lane_line")]
    GraphLaneLine(log::LineOfLane),
    #[serde(rename = "graph.first_parents")]
    GraphFirstParents(log::FirstParents),
    #[serde(rename = "graph.places")]
    GraphPlaces(log::Places),
    #[serde(rename = "worktrees.parse")]
    WorktreesParse(read::ParseWorktrees),
    #[serde(rename = "commit_stats.parse")]
    CommitStatsParse {},
    #[serde(rename = "blame.parse")]
    BlameParse {},
    #[serde(rename = "diff.parse")]
    DiffParse(diff::ParseDiff),
    #[serde(rename = "diff.parse_hunks")]
    DiffParseHunks {},
    #[serde(rename = "diff.unquote", borrow)]
    DiffUnquote(diff::Unquote<'a>),
    #[serde(rename = "diff.unquote_start")]
    DiffUnquoteStart {},
    #[serde(rename = "diff.header_names")]
    DiffHeaderNames {},
    #[serde(rename = "patch.build")]
    PatchBuild(diff::BuildPatch),
    #[serde(rename = "patch_file.validate")]
    PatchFileValidate {},
    #[serde(rename = "patch_file.mails")]
    PatchFileMails {},
    #[serde(rename = "merge.regions")]
    MergeRegions(merge::Regions),
    #[serde(rename = "submodules.is_checkout", borrow)]
    SubmodulesIsCheckout(read::IsCheckout<'a>),
    #[serde(rename = "paths.kind", borrow)]
    PathsKind(paths::KindOf<'a>),
    #[serde(rename = "paths.safe", borrow)]
    PathsSafe(paths::IsSafe<'a>),
    #[serde(rename = "paths.below_link", borrow)]
    PathsBelowLink(paths::BelowLink<'a>),
    #[serde(rename = "editable.decode")]
    EditableDecode {},
    #[serde(rename = "editable.encode")]
    EditableEncode(paths::Encode),
    #[serde(rename = "editable.read", borrow)]
    EditableRead(paths::ReadEditable<'a>),
    #[serde(rename = "editable.write", borrow)]
    EditableWrite(paths::WriteEditable<'a>),
    #[serde(rename = "paths.checked_folders", borrow)]
    PathsCheckedFolders(paths::CheckedFolders<'a>),
    #[serde(rename = "paths.reparse")]
    PathsReparse {},
    #[serde(rename = "search.new")]
    SearchNew(search::NewSearch),
    #[serde(rename = "search.add")]
    SearchAdd { handle: u64 },
    #[serde(rename = "search.add_log")]
    SearchAddLog(search::AddLog),
    #[serde(rename = "search.find", borrow)]
    SearchFind(search::FindCommits<'a>),
    #[serde(rename = "git.classify", borrow)]
    GitClassify(process::Classify<'a>),
    #[serde(rename = "lane.new")]
    LaneNew {},
    #[serde(rename = "lane.enter")]
    LaneEnter(process::EnterLane),
    #[serde(rename = "hostkey.from_error", borrow)]
    HostkeyFromError(process::ReadError<'a>),
    #[serde(rename = "hostkey.from_url", borrow)]
    HostkeyFromUrl(process::ReadUrl<'a>),
    #[serde(rename = "hostkey.check")]
    HostkeyCheck(process::Host),
    #[serde(rename = "hostkey.addition", borrow)]
    HostkeyAddition(process::Addition<'a>),
    #[serde(rename = "git.version", borrow)]
    GitVersion(process::ParseVersion<'a>),
    #[serde(rename = "git.windows_folders")]
    GitWindowsFolders(process::WindowsGitFolders),
    #[serde(rename = "ssh.windows_folders")]
    SshWindowsFolders(process::WindowsSshFolders),
    #[cfg(unix)]
    #[serde(rename = "login_shell.is_valid", borrow)]
    LoginShellIsValid(process::ShellPath<'a>),
    #[cfg(unix)]
    #[serde(rename = "login_shell.merged", borrow)]
    LoginShellMerged(process::ShellPath<'a>),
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
    #[serde(rename = "text.fold", borrow)]
    TextFold(text::Fold<'a>),
    #[serde(rename = "markdown.html", borrow)]
    MarkdownHtml(markdown::Render<'a>),
    #[serde(rename = "markdown.suggestions")]
    MarkdownSuggestions {},
    #[serde(rename = "markdown.removing_suggestions")]
    MarkdownRemovingSuggestions {},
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
    #[serde(rename = "authors.agents")]
    AuthorsAgents {},
    #[serde(rename = "authors.co_authors", borrow)]
    AuthorsCoAuthors(model::CoAuthors<'a>),
    #[serde(rename = "workspace.read")]
    WorkspaceRead {},
    #[serde(rename = "workspace.resolve")]
    WorkspaceResolve(state::Resolve),
    #[serde(rename = "workspace.build")]
    WorkspaceBuild(state::Build),
    #[serde(rename = "workspace.rebase")]
    WorkspaceRebase(state::Rebase),
    #[serde(rename = "ops.write_conflict", borrow)]
    OpsWriteConflict(ops::WriteConflict<'a>),
    #[serde(rename = "ops.ignore_pattern")]
    OpsIgnorePattern(histq_core::ops::files::Ignored),
    #[serde(rename = "ops.check_path", borrow)]
    OpsCheckPath(ops::CheckPath<'a>),
    #[serde(rename = "ops.check_url", borrow)]
    OpsCheckUrl(ops::CheckUrl<'a>),
    #[serde(rename = "demo.remove", borrow)]
    DemoRemove(ops::RemoveDemo<'a>),
    #[serde(rename = "demo.sweep", borrow)]
    DemoSweep(ops::SweepDemos<'a>),
    #[serde(rename = "undo.read")]
    UndoRead(ops::ReadJournal),
    #[serde(rename = "read_env.cache")]
    ReadEnvCache {},
    #[serde(rename = "guard.new")]
    GuardNew(git_env::NewGuard),
    #[serde(rename = "guard.watch")]
    GuardWatch(git_env::WatchGuard),
    #[serde(rename = "guard.changed", borrow)]
    GuardChanged(git_env::GuardChanges<'a>),
    #[serde(rename = "git_env.base")]
    GitEnvBase(histq_core::git_env::Base),
    #[serde(rename = "git_env.build", borrow)]
    GitEnvBuild(git_env::Build<'a>),
    #[serde(rename = "git_env.terminal")]
    GitEnvTerminal(git_env::Terminal),
    #[serde(rename = "git_env.valid_host", borrow)]
    GitEnvValidHost(git_env::ValidHost<'a>),
    #[serde(rename = "git_env.usable_token", borrow)]
    GitEnvUsableToken(git_env::UsableToken<'a>),
    #[serde(rename = "git_env.is_token_url", borrow)]
    GitEnvIsTokenUrl(git_env::IsTokenUrl<'a>),
    #[serde(rename = "git_env.is_lfs_stub")]
    GitEnvIsLfsStub {},
    #[serde(rename = "hosting.open")]
    HostingOpen(hosting::OpenClient),
    #[serde(rename = "hosting.web_url")]
    HostingWebUrl(hosting::FindPage),
    #[serde(rename = "hosting.checkout")]
    HostingCheckout(hosting::FindCheckout),
    #[serde(rename = "hosting.remote_url")]
    HostingRemoteUrl(hosting::ReadRemoteUrl),
    #[serde(rename = "hosting.oauth.check")]
    HostingOAuthCheck(hosting::CheckClient),
    #[serde(rename = "hosting.oauth.start")]
    HostingOAuthStart(hosting::StartSignIn),
    #[serde(rename = "hosting.oauth.code")]
    HostingOAuthCode(hosting::ReadCallback),
    #[serde(rename = "hosting.refresher.new")]
    HostingRefresherNew {},
    #[serde(rename = "hosting.refresher.forget")]
    HostingRefresherForget(hosting::ForgetTokens),
    #[serde(rename = "hosting.cache.forget")]
    HostingCacheForget(hosting::ForgetLists),
}

/// The calls of `hc_call`.
pub fn run_call(request: Message) -> Result<Message, Error> {
    run_call_on(&request.json, &request.bytes)
}

/// Reads the host's memory in place: a scan of one line costs less than the copies of its message would.
fn run_call_on(json: &[u8], bytes: &[u8]) -> Result<Message, Error> {
    match from_json(json)? {
        CallRequest::LogArguments(request) => Ok(request.run()),
        CallRequest::LogFind(request) => request.run(),
        CallRequest::LogFindAll(request) => request.run(bytes),
        CallRequest::LogHashesAt(request) => request.run(bytes),
        CallRequest::LogTips { handle } => log::tips(handle),
        CallRequest::LogCommitsAt(request) => request.run(),
        CallRequest::LogSynthetic { handle } => log::synthetic(handle),
        CallRequest::LogTipsOf {} => log::tips_of(bytes),
        CallRequest::LogTipsAdding {} => log::tips_adding(bytes),
        CallRequest::LogMergeByDate {} => log::merge_by_date(bytes),
        CallRequest::GraphNew(request) => Ok(request.run()),
        CallRequest::GraphClone { handle } => log::clone_graph(handle),
        CallRequest::GraphAppend { handle } => log::append(handle, bytes),
        CallRequest::GraphAppendSynthetic(request) => request.run(),
        CallRequest::GraphHang(request) => request.run(),
        CallRequest::GraphWaiting { handle } => log::waiting(handle),
        CallRequest::GraphClaims(request) => request.run(bytes),
        CallRequest::GraphWorktreeMasks(request) => request.worktree_masks(bytes),
        CallRequest::GraphHeadReach(request) => request.head_reach(bytes),
        CallRequest::GraphLaneLine(request) => request.run(bytes),
        CallRequest::GraphFirstParents(request) => request.run(),
        CallRequest::GraphPlaces(request) => request.run(bytes),
        CallRequest::WorktreesParse(request) => request.run(bytes),
        CallRequest::CommitStatsParse {} => read::pack_commit_stats(bytes),
        CallRequest::BlameParse {} => read::pack_blame(bytes),
        CallRequest::DiffParse(request) => request.run(bytes),
        CallRequest::DiffParseHunks {} => diff::pack_hunks(bytes),
        CallRequest::DiffUnquote(request) => Ok(request.run(bytes)),
        CallRequest::DiffUnquoteStart {} => Ok(diff::unquote_start(bytes)),
        CallRequest::DiffHeaderNames {} => Ok(diff::header_names(bytes)),
        CallRequest::PatchBuild(request) => request.run(bytes),
        CallRequest::PatchFileValidate {} => diff::validate(bytes),
        CallRequest::PatchFileMails {} => Ok(diff::mails(bytes)),
        CallRequest::MergeRegions(request) => request.run(bytes),
        CallRequest::SubmodulesIsCheckout(request) => Ok(request.run()),
        CallRequest::PathsKind(request) => Ok(request.run()),
        CallRequest::PathsSafe(request) => Ok(request.run()),
        CallRequest::PathsBelowLink(request) => Ok(request.run()),
        CallRequest::PathsCheckedFolders(request) => request.run(),
        CallRequest::EditableDecode {} => Ok(paths::decode(bytes)),
        CallRequest::EditableEncode(request) => request.run(bytes),
        CallRequest::EditableRead(request) => request.run(),
        CallRequest::EditableWrite(request) => request.run(bytes),
        CallRequest::PathsReparse {} => Ok(paths::reparse(bytes)),
        CallRequest::SearchNew(request) => Ok(request.run()),
        CallRequest::SearchAdd { handle } => search::add(handle, bytes),
        CallRequest::SearchAddLog(request) => request.run(&CancelToken::new()),
        CallRequest::SearchFind(request) => request.run(),
        CallRequest::GitClassify(request) => Ok(request.run()),
        CallRequest::LaneNew {} => Ok(process::new_lane()),
        CallRequest::LaneEnter(request) => request.run(),
        CallRequest::HostkeyFromError(request) => Ok(request.run()),
        CallRequest::HostkeyFromUrl(request) => Ok(request.run()),
        CallRequest::HostkeyCheck(host) => host.check(),
        CallRequest::HostkeyAddition(request) => request.run(bytes),
        CallRequest::GitVersion(request) => Ok(request.run()),
        CallRequest::GitWindowsFolders(request) => Ok(request.run()),
        CallRequest::SshWindowsFolders(request) => Ok(request.run()),
        #[cfg(unix)]
        CallRequest::LoginShellIsValid(request) => Ok(request.check()),
        #[cfg(unix)]
        CallRequest::LoginShellMerged(request) => Ok(request.merge()),
        CallRequest::SyntaxLanguages {} => Ok(text::languages()),
        CallRequest::SyntaxLanguage(request) => Ok(request.run()),
        CallRequest::SyntaxScan(request) => request.run(bytes),
        CallRequest::SyntaxText(request) => request.run(bytes),
        CallRequest::FuzzyRank(request) => request.run(bytes),
        CallRequest::FuzzyScore(request) => Ok(request.run()),
        CallRequest::FuzzyKeywords(request) => Ok(request.run()),
        CallRequest::TextFold(request) => Ok(request.run()),
        CallRequest::MarkdownHtml(request) => request.run(bytes),
        CallRequest::MarkdownSuggestions {} => markdown::suggestions(bytes),
        CallRequest::MarkdownRemovingSuggestions {} => markdown::removing_suggestions(bytes),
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
        CallRequest::AuthorsAgents {} => Ok(model::agents()),
        CallRequest::AuthorsCoAuthors(request) => request.run(bytes),
        CallRequest::WorkspaceRead {} => state::read_workspace(bytes),
        CallRequest::WorkspaceResolve(request) => Ok(request.run()),
        CallRequest::WorkspaceBuild(request) => Ok(request.run()),
        CallRequest::WorkspaceRebase(request) => Ok(request.run()),
        CallRequest::OpsWriteConflict(request) => request.run(bytes),
        CallRequest::OpsIgnorePattern(ignored) => Ok(ops::ignore_pattern(&ignored)),
        CallRequest::OpsCheckPath(request) => Ok(request.run()),
        CallRequest::OpsCheckUrl(request) => Ok(request.run()),
        CallRequest::DemoRemove(request) => request.run(),
        CallRequest::DemoSweep(request) => request.run(),
        CallRequest::UndoRead(request) => request.run(),
        CallRequest::ReadEnvCache {} => Ok(git_env::new_driver_cache()),
        CallRequest::GuardNew(request) => Ok(request.run()),
        CallRequest::GuardWatch(request) => request.run(),
        CallRequest::GuardChanged(request) => request.run(),
        CallRequest::GitEnvBase(request) => Ok(git_env::base(request)),
        CallRequest::GitEnvBuild(request) => request.run(),
        CallRequest::GitEnvTerminal(request) => Ok(request.run()),
        CallRequest::GitEnvValidHost(request) => Ok(request.run()),
        CallRequest::GitEnvUsableToken(request) => Ok(request.run()),
        CallRequest::GitEnvIsTokenUrl(request) => Ok(request.run()),
        CallRequest::GitEnvIsLfsStub {} => Ok(git_env::is_lfs_stub(bytes)),
        CallRequest::HostingOpen(request) => request.run(),
        CallRequest::HostingWebUrl(request) => request.run(),
        CallRequest::HostingCheckout(request) => request.run(),
        CallRequest::HostingRemoteUrl(request) => Ok(request.run()),
        CallRequest::HostingOAuthCheck(request) => request.run(bytes),
        CallRequest::HostingOAuthStart(request) => request.run(bytes),
        CallRequest::HostingOAuthCode(request) => request.run(bytes),
        CallRequest::HostingRefresherNew {} => Ok(hosting::new_refresher()),
        CallRequest::HostingRefresherForget(request) => request.run(),
        CallRequest::HostingCacheForget(request) => request.run(),
    }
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
            lock(&REQUESTS).retain(|_, request| request.op != op || request.outlives_cancel);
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
        let Some(window) = log::window(&store, first, count) else {
            return TOO_LARGE;
        };
        let parts = window.bytes();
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
