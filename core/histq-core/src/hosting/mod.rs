//! Code hosts (GitHub, GitLab, ...): what their clients share. The core opens no socket: it asks its host for the token
//! and for one request at a time (`HostingHost`), and keeps to itself which URL may get a token (`http`).

pub mod cache;
pub mod client;
pub mod device;
pub mod http;
pub mod models;
pub mod oauth;
pub mod refresher;
pub mod remote;
mod words;

use std::collections::HashMap;
use std::fmt;
use std::mem;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::sync::{Arc, Condvar, Mutex, OnceLock, PoisonError};
use std::thread;

use crate::process::{Cancel, CancelOnDrop, CancelToken, lock};
use http::{Answer, Hop, Loaded};

/// Names a request with its redirects (`Hop::load`) or a group of parallel reads. One series for the process, so that no
/// two clients share one.
pub(crate) fn next_id() -> u64 {
    static LAST: AtomicU64 = AtomicU64::new(0);
    LAST.fetch_add(1, Ordering::Relaxed) + 1
}

// MARK: - The host

/// What the core asks of the app around it, on behalf of one op. Everything that waits ends with
/// `HostingError::Cancelled` once `cancel_token` is cancelled, also when the cancel came just before.
pub trait HostingHost: Send + Sync {
    /// The account's token, `None` for an account without one. `rejected` is the one the code host has just refused, so a
    /// host that can renew it does.
    fn token(&self, rejected: Option<&Secret>) -> Result<Option<Secret>, HostingError>;

    /// Sends one request and follows no redirect: it tells where one leads (`Answer::redirect`).
    fn http(&self, hop: &Hop) -> Result<Answer, HostingError>;

    fn wait(&self, milliseconds: u64) -> Result<(), HostingError>;

    /// Starts an op of its own that runs the shared load `load` (`SharedLoads::run`), and returns without waiting for it.
    /// Neither this call nor that op may end with this op or with a group of it: others wait for the same load.
    fn start_load(&self, load: u64) -> Result<(), HostingError>;

    /// The op's, or the group's for a `child`.
    fn cancel_token(&self) -> &CancelToken;

    /// The same host for a group of parallel reads: its requests carry `group`, and its `cancel_token` is `token`.
    fn child(&self, token: CancelToken, group: u64) -> Arc<dyn HostingHost>;

    /// Ends the open requests of `group` at once, with `HostingError::Cancelled`. Must not wait.
    fn drop_requests(&self, group: u64);
}

/// A token, a password or a code. It has no `Debug` and no `Serialize`, so that it gets into no log and no message by
/// accident.
#[derive(Clone)]
pub struct Secret(String);

impl Secret {
    pub fn new(text: impl Into<String>) -> Self {
        Self(text.into())
    }

    pub fn expose(&self) -> &str {
        &self.0
    }
}

// MARK: - Errors

/// A text of a code host or of the host app, as an error may carry it: without secrets, and cut. There is no other way to
/// get a text into a `HostingError`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct HostText(String);

impl HostText {
    /// `secrets` are those of the request that `text` answers (`http::Request::text` gives them).
    pub fn new(text: &str, secrets: &[Secret]) -> Self {
        Self(http::shown(text, secrets))
    }

    pub fn as_str(&self) -> &str {
        &self.0
    }
}

/// Why a request to a code host failed. The apps make the sentences for the user.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum HostingError {
    /// Not a plain DNS name with an optional port.
    InvalidHost(HostText),
    /// The token has characters that would break the header.
    InvalidToken,
    /// The repository is on this host, not on the client's.
    WrongHost(HostText),
    /// 401: the token is missing, revoked or expired.
    Unauthorized,
    /// A 403 that is no rate limit: a missing scope, SSO, a block.
    Forbidden(HostText),
    /// 404, which GitHub also answers for a private repository that the token cannot see.
    NotFound,
    /// The quota of the hour is used up.
    RateLimited {
        /// In milliseconds since 1970.
        resets_at: Option<i64>,
    },
    /// The host asks to slow down.
    SecondaryRateLimited {
        retry_after_seconds: Option<i32>,
    },
    /// 422, or a request that is not sent because a field of it is wrong.
    ValidationFailed(HostText),
    /// The head is no longer the commit that the merge named.
    HeadChanged,
    /// GraphQL answers 200 and a list of errors. The text of the first.
    GraphQl(HostText),
    /// Any other status.
    Http {
        status: u16,
        message: HostText,
    },
    /// A body that is not the expected JSON, or a URL where no token may go.
    InvalidResponse(HostText),
    /// No answer: offline, a timeout, TLS. The text is the host app's.
    Transport(HostText),
    /// An error of the host app, which keeps the original under this id.
    Native(NativeError),
    Cancelled,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct NativeError {
    pub id: u64,
    pub class: NativeClass,
    /// For the class `Hosting`.
    pub kind: Option<Kind>,
    /// For the class `Hosting`, when a code host answered one.
    pub status: Option<u16>,
    pub text: HostText,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum NativeClass {
    /// A `HostingError` of the app.
    Hosting,
    Cancelled,
    Other,
}

/// The cases of `HostingError` that both apps have too.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Kind {
    InvalidHost,
    InvalidToken,
    WrongHost,
    Unauthorized,
    Forbidden,
    NotFound,
    RateLimited,
    SecondaryRateLimited,
    ValidationFailed,
    HeadChanged,
    GraphQl,
    Http,
    InvalidResponse,
    Transport,
}

impl Kind {
    const NAMES: [(Self, &'static str); 14] = [
        (Self::InvalidHost, "invalid_host"),
        (Self::InvalidToken, "invalid_token"),
        (Self::WrongHost, "wrong_host"),
        (Self::Unauthorized, "unauthorized"),
        (Self::Forbidden, "forbidden"),
        (Self::NotFound, "not_found"),
        (Self::RateLimited, "rate_limited"),
        (Self::SecondaryRateLimited, "secondary_rate_limited"),
        (Self::ValidationFailed, "validation_failed"),
        (Self::HeadChanged, "head_changed"),
        (Self::GraphQl, "graphql"),
        (Self::Http, "http"),
        (Self::InvalidResponse, "invalid_response"),
        (Self::Transport, "transport"),
    ];

    /// The name that crosses to the apps and back.
    pub fn name(self) -> &'static str {
        let of_self = Self::NAMES.iter().find(|(kind, _)| *kind == self);
        of_self.map_or("", |(_, name)| name)
    }

    pub fn from_name(name: &str) -> Option<Self> {
        let of_name = Self::NAMES.iter().find(|(_, other)| *other == name);
        of_name.map(|(kind, _)| *kind)
    }
}

impl HostingError {
    /// A native error has the kind that the app gave it. `None` for a cancel and for an error that is none of a code host.
    pub fn kind(&self) -> Option<Kind> {
        Some(match self {
            Self::InvalidHost(_) => Kind::InvalidHost,
            Self::InvalidToken => Kind::InvalidToken,
            Self::WrongHost(_) => Kind::WrongHost,
            Self::Unauthorized => Kind::Unauthorized,
            Self::Forbidden(_) => Kind::Forbidden,
            Self::NotFound => Kind::NotFound,
            Self::RateLimited { .. } => Kind::RateLimited,
            Self::SecondaryRateLimited { .. } => Kind::SecondaryRateLimited,
            Self::ValidationFailed(_) => Kind::ValidationFailed,
            Self::HeadChanged => Kind::HeadChanged,
            Self::GraphQl(_) => Kind::GraphQl,
            Self::Http { .. } => Kind::Http,
            Self::InvalidResponse(_) => Kind::InvalidResponse,
            Self::Transport(_) => Kind::Transport,
            Self::Native(native) => return native.kind,
            Self::Cancelled => return None,
        })
    }

    pub fn text(&self) -> Option<&str> {
        match self {
            Self::InvalidHost(text)
            | Self::WrongHost(text)
            | Self::Forbidden(text)
            | Self::ValidationFailed(text)
            | Self::GraphQl(text)
            | Self::Http { message: text, .. }
            | Self::InvalidResponse(text)
            | Self::Transport(text)
            | Self::Native(NativeError { text, .. }) => Some(text.as_str()),
            _ => None,
        }
    }

    /// A request that the core refuses to make. `text` is our own.
    pub(crate) fn refused(text: &str) -> Self {
        Self::InvalidResponse(HostText::new(text, &[]))
    }

    /// The same error without `secrets`: the host app does not know which ones a request had.
    fn without(mut self, secrets: &[Secret]) -> Self {
        match &mut self {
            Self::InvalidHost(text)
            | Self::WrongHost(text)
            | Self::Forbidden(text)
            | Self::ValidationFailed(text)
            | Self::GraphQl(text)
            | Self::Http { message: text, .. }
            | Self::InvalidResponse(text)
            | Self::Transport(text)
            | Self::Native(NativeError { text, .. }) => *text = HostText::new(&text.0, secrets),
            _ => {}
        }
        self
    }
}

/// For tests and logs, never for the user.
impl fmt::Display for HostingError {
    fn fmt(&self, f: &mut fmt::Formatter) -> fmt::Result {
        f.write_str(match self {
            Self::Cancelled => "cancelled",
            Self::Native(_) => "native",
            _ => self.kind().map_or("", Kind::name),
        })?;
        match self.text() {
            Some(text) => write!(f, ": {text}"),
            None => Ok(()),
        }
    }
}

impl std::error::Error for HostingError {}

// MARK: - Parallel reads

/// The name of the threads of `in_parallel`. A panic there goes on in the caller, so the hook that keeps the text of a
/// panic off stderr has to know it.
pub const THREAD_NAME: &str = "histq-hosting";

/// Runs the jobs 0 to `count`, at most `limit` at a time, and gives their values in that order. A job asks the host that it
/// gets, and puts its requests into the list that it gets.
///
/// The first failure is the result, and drops what the others wait for at once. So does a cancel of the op. In every case
/// `loaded` gets the requests of all jobs, in the order of the jobs.
pub fn in_parallel<T: Send>(
    host: &dyn HostingHost,
    loaded: &mut Vec<Loaded>,
    limit: usize,
    count: usize,
    job: impl Fn(&dyn HostingHost, &mut Vec<Loaded>, usize) -> Result<T, HostingError> + Sync,
) -> Result<Vec<T>, HostingError> {
    let group = next_id();
    let (started, ended) = (AtomicUsize::new(0), Mutex::new(Vec::new()));
    let failure = OnceLock::new();
    host.cancel_token().with_child(|token| {
        let child = host.child(token.clone(), group);
        let _hook = Hook::attach(token, child.clone(), group);
        let fail = |error| {
            // Before the cancel, or a sibling that it ends could be taken for the first.
            if failure.set(error).is_ok() {
                token.cancel();
            }
        };
        let work = || {
            // Only for a panic.
            let stop = CancelOnDrop(token);
            while !token.is_cancelled() {
                let at = started.fetch_add(1, Ordering::Relaxed);
                if at >= count {
                    break;
                }
                let mut loaded = Vec::new();
                let value = job(&*child, &mut loaded, at).map_err(fail).ok();
                lock(&ended).push((at, loaded, value));
            }
            mem::forget(stop);
        };
        thread::scope(|scope| {
            for _ in 0..limit.min(count) {
                let thread = thread::Builder::new().name(THREAD_NAME.into());
                if thread.spawn_scoped(scope, work).is_err() {
                    let text = HostText::new("could not start a thread", &[]);
                    fail(HostingError::Transport(text));
                }
            }
        });
    });
    let mut ended = ended.into_inner().unwrap_or_else(PoisonError::into_inner);
    ended.sort_unstable_by_key(|(at, ..)| *at);
    let mut values = Vec::with_capacity(ended.len());
    for (_, requests, value) in ended {
        loaded.extend(requests);
        values.extend(value);
    }
    match failure.into_inner() {
        Some(error) => Err(error),
        None if values.len() < count => Err(HostingError::Cancelled),
        None => Ok(values),
    }
}

/// Drops a group's requests when its token is cancelled.
struct Hook {
    host: Arc<dyn HostingHost>,
    group: u64,
}

impl Hook {
    fn attach(token: &CancelToken, host: Arc<dyn HostingHost>, group: u64) -> Attached<'_> {
        let hook = Arc::new(Self { host, group });
        token.attach(hook.clone());
        Attached { token, hook }
    }
}

impl Cancel for Hook {
    fn cancel(self: Arc<Self>) {
        self.host.drop_requests(self.group);
    }
}

/// The token holds the hook, the hook the host, and the host the token: this ends the circle, also after a panic.
struct Attached<'a> {
    token: &'a CancelToken,
    hook: Arc<Hook>,
}

impl Drop for Attached<'_> {
    fn drop(&mut self) {
        self.token.detach(&self.hook);
    }
}

// MARK: - Shared loads

/// Loads that several callers wait for at the same time. Each runs in an op of its own, which no caller's cancel reaches;
/// a caller, also the one that started it, only waits, and leaves on its own cancel.
///
/// `T` is the value, and `J` the job: what the load's op needs to make it. A job must not hold the host or the token of the
/// caller that brought it, since that op can be over before the job runs.
pub struct SharedLoads<T, J>(Mutex<Table<T, J>>);

struct Table<T, J> {
    /// Every load until it ends.
    running: HashMap<u64, Running<T, J>>,
    /// The loads that a new caller can still join. Apart from `running`, so that a load which a write made stale still
    /// wakes those who wait for it.
    joinable: HashMap<String, u64>,
}

struct Running<T, J> {
    key: String,
    /// Until its op takes it.
    job: Option<J>,
    load: Arc<Load<T>>,
}

struct Load<T> {
    result: Mutex<Option<Result<T, HostingError>>>,
    signal: Condvar,
}

impl<T: Clone + Send + 'static, J> Default for SharedLoads<T, J> {
    fn default() -> Self {
        Self::new()
    }
}

impl<T: Clone + Send + 'static, J> SharedLoads<T, J> {
    pub fn new() -> Self {
        Self(Mutex::new(Table {
            running: HashMap::new(),
            joinable: HashMap::new(),
        }))
    }

    /// The value of the load that runs for `key`, else of a new one with `job`. `start` is `HostingHost::start_load`: it
    /// must lead to one `run` with that id, or fail. `cancel` is the caller's and ends only its wait.
    pub fn join(
        &self,
        key: &str,
        cancel: &CancelToken,
        job: impl FnOnce() -> J,
        start: impl FnOnce(u64) -> Result<(), HostingError>,
    ) -> Result<T, HostingError> {
        if cancel.is_cancelled() {
            return Err(HostingError::Cancelled);
        }
        let (load, new) = self.find_or_add(key, job);
        if let Some(id) = new {
            // No look at `cancel` in between: others may already wait.
            let end = LoadEnd { loads: self, id };
            match start(id) {
                Ok(()) => mem::forget(end),
                Err(error) => end.finish(Err(error)),
            }
        }
        load.wait(cancel)
    }

    /// The value of the load that runs for `key`, if there is one.
    pub fn join_running(&self, key: &str, cancel: &CancelToken) -> Option<Result<T, HostingError>> {
        let load = lock(&self.0).joined(key)?;
        Some(load.wait(cancel))
    }

    /// The load of `key`, and its id when it is new.
    fn find_or_add(&self, key: &str, job: impl FnOnce() -> J) -> (Arc<Load<T>>, Option<u64>) {
        let table = &mut *lock(&self.0);
        if let Some(load) = table.joined(key) {
            return (load, None);
        }
        let id = next_id();
        let load = Arc::new(Load {
            result: Mutex::new(None),
            signal: Condvar::new(),
        });
        let running = Running {
            key: key.into(),
            job: Some(job()),
            load: load.clone(),
        };
        table.running.insert(id, running);
        table.joinable.insert(key.into(), id);
        (load, Some(id))
    }

    /// What the op of the load `id` does: `work` makes the value, and all who wait get it. They get an error when it fails
    /// or panics. False when there is no such load, or another op already runs it.
    pub fn run(&self, id: u64, work: impl FnOnce(J) -> Result<T, HostingError>) -> bool {
        let job = {
            let table = &mut *lock(&self.0);
            table
                .running
                .get_mut(&id)
                .and_then(|running| running.job.take())
        };
        let Some(job) = job else { return false };
        let end = LoadEnd { loads: self, id };
        end.finish(work(job));
        true
    }

    /// After a write under `path` (percent-encoded): nobody joins a load any more whose key is `path` or a parent of it, so
    /// the next read is fresh.
    pub fn forget_after(&self, path: &str) {
        let is_above = |key: &str| {
            let rest = path.strip_prefix(key);
            rest.is_some_and(|rest| rest.is_empty() || rest.starts_with('/'))
        };
        lock(&self.0).joinable.retain(|key, _| !is_above(key));
    }

    /// Nobody joins the load of `key` any more. `change` runs before the next one can begin.
    pub fn forget(&self, key: &str, change: impl FnOnce()) {
        let table = &mut *lock(&self.0);
        table.joinable.remove(key);
        change();
    }

    /// After a write whose path does not tell what it changed.
    pub fn forget_all(&self) {
        lock(&self.0).joinable.clear();
    }

    fn end(&self, id: u64, result: Result<T, HostingError>) {
        let ended = {
            let table = &mut *lock(&self.0);
            let ended = table.running.remove(&id);
            if let Some(running) = &ended
                // After a write, a newer load may have the key.
                && table.joinable.get(&running.key) == Some(&id)
            {
                table.joinable.remove(&running.key);
            }
            ended
        };
        // Out of the table first: a caller that comes now gets a new read.
        if let Some(running) = ended {
            *lock(&running.load.result) = Some(result);
            running.load.signal.notify_all();
        }
    }
}

impl<T, J> Table<T, J> {
    /// The load that a caller of `key` joins.
    fn joined(&self, key: &str) -> Option<Arc<Load<T>>> {
        let running = self.running.get(self.joinable.get(key)?)?;
        Some(running.load.clone())
    }
}

/// Ends its load, also when it is dropped by a panic: nobody waits for a load that is gone.
struct LoadEnd<'a, T: Clone + Send + 'static, J> {
    loads: &'a SharedLoads<T, J>,
    id: u64,
}

impl<T: Clone + Send + 'static, J> LoadEnd<'_, T, J> {
    fn finish(self, result: Result<T, HostingError>) {
        self.loads.end(self.id, result);
        mem::forget(self);
    }
}

impl<T: Clone + Send + 'static, J> Drop for LoadEnd<'_, T, J> {
    fn drop(&mut self) {
        // Not the text of the panic: it may quote data.
        let text = HostText::new("the shared load stopped", &[]);
        self.loads.end(self.id, Err(HostingError::Transport(text)));
    }
}

impl<T: Clone + Send + 'static> Load<T> {
    /// After a cancel it never returns the value, also when both come together.
    fn wait(self: &Arc<Self>, cancel: &CancelToken) -> Result<T, HostingError> {
        cancel.attach(self.clone());
        let result = self
            .signal
            .wait_while(lock(&self.result), |result| {
                // The token's lock is only ever taken inside the load's, never the other way round.
                !cancel.is_cancelled() && result.is_none()
            })
            .unwrap_or_else(PoisonError::into_inner)
            .clone();
        cancel.detach(self);
        match result {
            Some(result) if !cancel.is_cancelled() => result,
            _ => Err(HostingError::Cancelled),
        }
    }
}

impl<T: Send + 'static> Cancel for Load<T> {
    fn cancel(self: Arc<Self>) {
        // Under the lock: the waiter has either seen the cancel or already waits for this signal.
        let _result = lock(&self.result);
        self.signal.notify_all();
    }
}
