//! Throwaway ops for the go/no-go gate (S7 to S11). The library has every function of `histq_core.h` and two more with
//! the signatures of `hc_start` and `hc_call`, `spike_start` and `spike_call`. They run the requests below and pass every
//! other one on to the core. Messages, ownership and threads are as in `histq_core.h`. All numbers in the packed layouts
//! are little-endian; read them unaligned.
//!
//! # Ops (`spike_start`)
//!
//! ```text
//! {"log.commits": {"git": GIT, "order": "date" | "branch"}}
//!     GIT as in histq_core.h, with only program, args, cwd, env and stop_mode
//!     items: {"commits":[0,LENGTH]}, a packed batch: 500 commits, then 8192 each
//!     final: {"total":1000000}
//! {"github.pulls": {"owner": "octo", "name": "hello", "state": "open" | "closed" | "all", "max_pages": 10}}
//!     max_pages may be left out
//!     final: {"pulls":[...]}, each with GitHub's own keys, as HostedPullRequest reads them
//!     errors: "unauthorized", "forbidden" {message}, "not_found", "rate_limited" {resets_at},
//!             "secondary_rate_limited" {retry_after}, "validation_failed" {message}, "http" {status, message},
//!             "invalid_response" {detail}, "invalid_token"
//! {"ai.stream": {"model": "m-1", "system": "Be brief.", "prompt": "Why?"}}
//!     items: {"text":"Hel"}, {"stop":"end_turn" | "tool_use" | "max_tokens" | {"other":"..."}}
//!     final: {}
//!     errors: "missing_model", "missing_api_key", "invalid_api_key", "http" {status, message}, "provider" {message},
//!             "invalid_response" {detail}
//! {"token.loop": {"count": 10000}}
//!     asks for a token that many times; final: {"tokens":10000}
//! ```
//!
//! # What these ops ask the host
//!
//! ```text
//! {"token": {"service": "github" | "openai"}}
//!     reply: {"token":"..."}, or {"token":null} when there is none. Asked once for each HTTP request.
//! {"http": {"method": "GET", "url": "https://...", "headers": [["Accept","..."],...]}}
//!     The request's body is the byte section. Send exactly this one request: follow no redirect, and answer with the
//!     3xx. Up to 4 of them wait at a time.
//!     reply: {"status":200,"headers":[["Link","..."],...]}, and the whole body in the byte section
//! {"http_open": {"method": "POST", "url": ..., "headers": ...}}
//!     The same, but answer as soon as the status is there.
//!     reply: {"stream":5,"status":200}; the number is the host's own
//! {"http_next": {"stream": 5}}
//!     reply: the next bytes of the body in the byte section, as soon as there are some, cut anywhere. No bytes: the body
//!     has ended. The JSON is not read. One of these waits at a time.
//! {"http_close": {"stream": 5}}
//!     Stop the body, if it still runs, and forget the number. Any reply.
//! ```
//!
//! A request that did not complete is answered as a failure, `{"kind":"transport","fields":{"message":"..."}}`, which
//! becomes the op's error.
//!
//! A body is always closed. While the op runs, `http_close` does it, also after an error or `[DONE]`. A cancelled op can
//! ask nothing any more, but its final event comes at once: with the final event of an op, the host stops every request
//! and body it still has for that op, also one that opens only then.
//!
//! # Calls (`spike_call`)
//!
//! ```text
//! {"echo": {"text": "..."}}               reply: {"text":"..."}, and the byte section as it came
//! {"syntax.line": {"language": "swift"}}  bytes: u64 state, then one line without its line break, in UTF-16
//! {"syntax.lines": {"language": "swift"}} bytes: u64 state, then many lines, each ended by LF or CRLF, in UTF-16
//!     The state is that at the end of the line before, 0 for the start of a file.
//!     reply: no JSON; a packed scan
//! {"graph.new": {"coloring": "branch" | "column"}}
//!     reply: {"handle":7}, given back with hc_release
//! {"graph.append": {"handle": 7, "hash_len": 40}}
//!     bytes, for each of the next commits in the log's order: u32 parent count, the hash, the parents' hashes, each
//!     hash_len (40 or 64) lowercase hex digits
//!     reply: no JSON; packed graph rows
//! ```
//!
//! # Packed layouts
//!
//! RANGE is `hc_range`: u32 start, in bytes from the start of the byte section, and u32 count.
//!
//! ```text
//! commits:  u32 commit count | u32 name count | u32 hash_len | u32 0
//!           commit[commit count], 64 bytes each:
//!              0 i64 author time, Unix seconds     8 i64 committer time
//!             16 RANGE hash, hash_len hex digits  24 RANGE parents, count hashes of hash_len digits each
//!             32 RANGE subject, UTF-8             40 RANGE body, UTF-8
//!             48 u32 author name   52 u32 author email   56 u32 committer name   60 u32 committer email,
//!                as places in the list of names
//!           RANGE name[name count], UTF-8, each name once
//!           the texts
//! rows:     u32 row count | u32 segment count
//!           row[row count], 32 bytes each:
//!              0 u32 lane   4 u32 width   8 u32 color   12 u32 0   16 RANGE top   24 RANGE bottom, count segments
//!           hc_log_segment[segment count], 16 bytes each
//!           Halves with the same range are equal: on a straight stretch, a host can share one array.
//! scan:     u32 line count | u32 token count
//!           line[line count], 16 bytes each:
//!              0 u64 state at its end   8 u32 its start in the text, in UTF-16 units   12 u32 end of its tokens
//!           token[token count], 12 bytes each:
//!              0 u32 start in its line, in UTF-16 units   4 u32 length
//!              8 u32 kind: 0 keyword, 1 string, 2 number, 3 comment, 4 type, 5 punctuation
//!           The tokens of a line start where those of the line before end.
//! ```

mod net;
pub mod scan;

use std::collections::BTreeMap;
use std::ffi::c_void;
use std::ops::Range;
use std::sync::Mutex;

use histq_core::log_store::{
    CommitChunk, Half, LaneColoring, Layout, LogOrder, Oid, RowChunk, read_commits,
};
use histq_core::process::{GitCommand, StopMode};
use histq_ffi::{
    Error, EventCallback, HcMessage, Message, Op, Span, call, from_handle, new_handle, run_call,
    run_op, start,
};
use serde::{Deserialize, Serialize};
use serde_json::json;

use scan::{Language, ScanState, Token, scan_line};

// As in histq-core: makes Cargo compile this crate again whenever the hash changes.
const _: Option<&str> = option_env!("HISTQ_CORE_HASH");

/// # Safety
/// As `hc_start`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn spike_start(
    request: *const HcMessage,
    callback: Option<EventCallback>,
    context: *mut c_void,
) -> u64 {
    // SAFETY: the host's promise.
    unsafe { start(request, callback, context, run_spike_op) }
}

/// # Safety
/// As `hc_call`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn spike_call(request: *const HcMessage, reply: *mut HcMessage) -> i32 {
    // SAFETY: the host's promise.
    unsafe { call(request, reply, run_spike_call) }
}

#[derive(Deserialize)]
enum StartRequest {
    #[serde(rename = "log.commits")]
    LogCommits(LogCommits),
    #[serde(rename = "github.pulls")]
    GithubPulls(net::Pulls),
    #[serde(rename = "ai.stream")]
    AiStream(net::Chat),
    #[serde(rename = "token.loop")]
    TokenLoop { count: u32 },
}

fn run_spike_op(op: &Op, request: Message) -> Result<Message, Error> {
    // One of ours with a mistake in it goes to the core too, which refuses it as unknown.
    match request.parse() {
        Ok(StartRequest::LogCommits(request)) => log_commits(op, request),
        Ok(StartRequest::GithubPulls(request)) => net::github_pulls(op, &request),
        Ok(StartRequest::AiStream(request)) => net::ai_stream(op, &request),
        Ok(StartRequest::TokenLoop { count }) => net::token_loop(op, count),
        Err(_) => run_op(op, request),
    }
}

#[derive(Deserialize)]
enum CallRequest {
    #[serde(rename = "echo")]
    Echo(Echo),
    #[serde(rename = "syntax.line")]
    SyntaxLine { language: String },
    #[serde(rename = "syntax.lines")]
    SyntaxLines { language: String },
    #[serde(rename = "graph.new")]
    GraphNew { coloring: Coloring },
    #[serde(rename = "graph.append")]
    GraphAppend { handle: u64, hash_len: usize },
}

#[derive(Deserialize, Serialize)]
struct Echo {
    text: String,
}

fn run_spike_call(request: Message) -> Result<Message, Error> {
    match request.parse() {
        Ok(CallRequest::Echo(echo)) => Ok(Message::new(&echo, request.bytes)),
        Ok(CallRequest::SyntaxLine { language }) => syntax(&language, &request.bytes, false),
        Ok(CallRequest::SyntaxLines { language }) => syntax(&language, &request.bytes, true),
        Ok(CallRequest::GraphNew { coloring }) => {
            let coloring = match coloring {
                Coloring::Branch => LaneColoring::Branch,
                Coloring::Column => LaneColoring::Column,
            };
            let handle = new_handle(Mutex::new(Layout::new(coloring)));
            Ok(Message::new(&json!({ "handle": handle }), Vec::new()))
        }
        Ok(CallRequest::GraphAppend { handle, hash_len }) => {
            graph_append(handle, hash_len, &request.bytes)
        }
        Err(_) => run_call(request),
    }
}

// MARK: - Packing

fn put<const N: usize>(out: &mut Vec<u8>, numbers: [u32; N]) {
    for number in numbers {
        out.extend_from_slice(&number.to_le_bytes());
    }
}

/// A place or a count in a packed message, which stays under 4 GB.
fn small(number: usize) -> Result<u32, Error> {
    u32::try_from(number).map_err(|_| Error::new("too_large"))
}

fn packed(bytes: Vec<u8>) -> Message {
    Message {
        json: Vec::new(),
        bytes,
    }
}

// MARK: - S8: syntax

fn syntax(language: &str, bytes: &[u8], has_many_lines: bool) -> Result<Message, Error> {
    let language = Language::named(language).ok_or_else(|| Error::invalid_field("language"))?;
    let (state, text) = bytes
        .split_first_chunk()
        .ok_or_else(|| Error::invalid_field("bytes"))?;
    let mut state = ScanState::unpack(u64::from_le_bytes(*state), language)
        .ok_or_else(|| Error::invalid_field("state"))?;
    let (units, []) = text.as_chunks() else {
        return Err(Error::invalid_field("bytes"));
    };
    let text: Vec<u16> = units.iter().map(|&unit| u16::from_le_bytes(unit)).collect();
    small(text.len())?;

    let mut lines = Vec::new();
    let mut tokens = Vec::new();
    let mut add = |line: Range<usize>| {
        let start = line.start as u32;
        state = scan_line(&text[line], state, language, &mut tokens);
        lines.push((state, start, tokens.len()));
    };
    if has_many_lines {
        scan::lines(&text).for_each(add);
    } else {
        add(0..text.len());
    }

    let mut out = Vec::with_capacity(8 + lines.len() * 16 + tokens.len() * 12);
    put(&mut out, [small(lines.len())?, small(tokens.len())?]);
    for (state, start, tokens_end) in lines {
        out.extend_from_slice(&state.pack().to_le_bytes());
        put(&mut out, [start, tokens_end as u32]);
    }
    for Token {
        start,
        length,
        kind,
    } in tokens
    {
        put(&mut out, [start, length, kind as u32]);
    }
    Ok(packed(out))
}

// MARK: - S9: commits out, hashes and parents back

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct LogCommits {
    git: Git,
    order: Order,
}

/// The part of the core's own `Git`, which is private, that a log needs.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Git {
    program: String,
    args: Vec<String>,
    cwd: String,
    env: BTreeMap<String, String>,
    stop_mode: StopModeName,
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum StopModeName {
    Interrupt,
    KillTree,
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

fn log_commits(op: &Op, request: LogCommits) -> Result<Message, Error> {
    let git = request.git;
    let stop_mode = match git.stop_mode {
        StopModeName::KillTree => StopMode::KillTree,
        #[cfg(unix)]
        StopModeName::Interrupt => StopMode::Interrupt,
        #[cfg(not(unix))]
        StopModeName::Interrupt => return Err(Error::invalid_field("stop_mode")),
    };
    let mut command = GitCommand::new(git.program, git.cwd, stop_mode);
    command.args = git.args.into_iter().map(Into::into).collect();
    command.env = git
        .env
        .into_iter()
        .map(|(name, value)| (name.into(), value.into()))
        .collect();
    let order = match request.order {
        Order::Date => LogOrder::Date,
        Order::Branch => LogOrder::Branch,
    };
    let mut total = 0;
    let mut failure = None;
    read_commits(command, order, op.cancel(), |chunk| {
        total += chunk.len();
        match pack_commits(&chunk) {
            Ok(bytes) => op.item(&json!({"commits": Span(0, bytes.len() as u64)}), &bytes),
            Err(error) => failure = Some(error),
        }
    })?;
    match failure {
        Some(error) => Err(error),
        None => Ok(Message::new(&json!({ "total": total }), Vec::new())),
    }
}

fn put_hex(out: &mut Vec<u8>, hash: &Oid) {
    let digit = |half: u8| b"0123456789abcdef"[usize::from(half)];
    let bytes = hash.as_bytes().iter();
    out.extend(bytes.flat_map(|byte| [digit(byte >> 4), digit(byte & 15)]));
}

/// Hashes go as hex, because the native `Commit` holds strings of it, and a name once for all its commits.
fn pack_commits(chunk: &CommitChunk) -> Result<Vec<u8>, Error> {
    let hash_len = chunk
        .commits()
        .next()
        .map_or(0, |commit| commit.hash().as_bytes().len() * 2) as u32;
    let texts_at = 16 + chunk.len() * 64 + chunk.names().len() * 8;
    let mut out = Vec::with_capacity(texts_at);
    let mut texts = Vec::new();
    let place = |texts: &Vec<u8>| small(texts_at + texts.len());
    let (commits, names) = (small(chunk.len())?, small(chunk.names().len())?);
    put(&mut out, [commits, names, hash_len, 0]);
    for commit in chunk.commits() {
        for time in [commit.author_time(), commit.committer_time()] {
            out.extend_from_slice(&time.to_le_bytes());
        }
        put(&mut out, [place(&texts)?, hash_len]);
        put_hex(&mut texts, &commit.hash());
        put(&mut out, [place(&texts)?, small(commit.parents().len())?]);
        for parent in commit.parents() {
            put_hex(&mut texts, &parent);
        }
        for text in [commit.subject(), commit.body()] {
            put(&mut out, [place(&texts)?, small(text.len())?]);
            texts.extend_from_slice(text.as_bytes());
        }
        put(&mut out, commit.people().map(u32::from));
    }
    for name in chunk.names() {
        put(&mut out, [place(&texts)?, small(name.len())?]);
        texts.extend_from_slice(name.as_bytes());
    }
    out.append(&mut texts);
    Ok(out)
}

fn graph_append(handle: u64, hash_len: usize, bytes: &[u8]) -> Result<Message, Error> {
    let layout = from_handle::<Mutex<Layout>>(handle).ok_or_else(|| Error::new("no_handle"))?;
    if hash_len != 40 && hash_len != 64 {
        return Err(Error::invalid_field("hash_len"));
    }
    // All of it is read before the layout changes.
    let (hashes, starts) =
        read_hashes(bytes, hash_len).ok_or_else(|| Error::invalid_field("bytes"))?;
    // A layout that panicked is half done: its lock panics here from then on, which the host gets as an error.
    let rows = layout.lock().unwrap().append(
        starts.len() - 1,
        |at| hashes[starts[at]],
        |at| hashes[starts[at] + 1..starts[at + 1]].iter().copied(),
    );
    Ok(packed(pack_rows(&rows)?))
}

/// Each commit's hash followed by its parents', and where each commit starts, with the end of the last one behind.
fn read_hashes(mut bytes: &[u8], hash_len: usize) -> Option<(Vec<Oid>, Vec<usize>)> {
    let mut hashes = Vec::with_capacity(bytes.len() / hash_len);
    let mut starts = vec![0];
    while let Some((parents, rest)) = bytes.split_first_chunk() {
        let parents = u32::from_le_bytes(*parents) as usize;
        let length = parents.checked_add(1)?.checked_mul(hash_len)?;
        let (own, rest) = rest.split_at_checked(length)?;
        for hash in own.chunks_exact(hash_len) {
            hashes.push(Oid::from_hex(hash)?);
        }
        starts.push(hashes.len());
        bytes = rest;
    }
    bytes.is_empty().then_some((hashes, starts))
}

fn pack_rows(chunk: &RowChunk) -> Result<Vec<u8>, Error> {
    let segments_at = 8 + chunk.rows.len() * 32;
    let length = segments_at + chunk.segments.len() * 16;
    // So every place below fits.
    small(length)?;
    let mut out = Vec::with_capacity(length);
    let (rows, segments) = (chunk.rows.len() as u32, chunk.segments.len() as u32);
    put(&mut out, [rows, segments]);
    let range = |half: Half| [segments_at as u32 + half.from * 16, half.to - half.from];
    for row in &chunk.rows {
        put(&mut out, [row.lane, row.width, row.color.into(), 0]);
        put(&mut out, range(row.top));
        put(&mut out, range(row.bottom));
    }
    for segment in &chunk.segments {
        put(&mut out, [segment.from, segment.to]);
        out.extend_from_slice(&segment.owner.to_le_bytes());
        out.extend_from_slice(&[segment.color, segment.shape as u8, segment.dashed.into(), 0]);
    }
    Ok(out)
}

/// A host for the tests, through the C functions.
#[cfg(test)]
// One test needs Unix, and with it parts of this.
#[cfg_attr(not(unix), allow(dead_code))]
mod testing {
    use std::ptr;
    use std::sync::{Condvar, Mutex, Once};
    use std::time::Duration;

    use histq_ffi::{hc_free, hc_host_reply, hc_set_host};
    use serde_json::Value;

    use super::*;

    /// What the core asks: answer it now or later.
    pub struct Request {
        pub id: u64,
        pub json: Value,
        pub bytes: Vec<u8>,
    }

    impl Request {
        pub fn reply(&self, json: &Value, bytes: &[u8]) {
            let json = json.to_string();
            let message = view(&json, bytes);
            // SAFETY: a valid message.
            unsafe { hc_host_reply(self.id, 0, &raw const message) };
        }
    }

    type OnRequest = Box<dyn Fn(Request) + Send + Sync>;

    pub struct Event {
        pub kind: i32,
        pub json: Value,
        pub bytes: Vec<u8>,
    }

    /// The context of one op: records its events and answers what it asks.
    #[derive(Default)]
    pub struct Probe {
        events: Mutex<Vec<Event>>,
        changed: Condvar,
        on_request: Option<OnRequest>,
    }

    impl Probe {
        pub fn answering(on_request: impl Fn(Request) + Send + Sync + 'static) -> Self {
            Self {
                on_request: Some(Box::new(on_request)),
                ..Self::default()
            }
        }

        /// Waits for the final event and gives its kind and JSON.
        pub fn end(&self) -> (i32, Value) {
            let is_running =
                |events: &mut Vec<Event>| events.last().is_none_or(|event| event.kind == 0);
            let events = self.events.lock().unwrap();
            let limit = Duration::from_secs(30);
            let waited = self.changed.wait_timeout_while(events, limit, is_running);
            let (events, timeout) = waited.unwrap();
            assert!(!timeout.timed_out(), "no final event for 30 s");
            let last = events.last().unwrap();
            (last.kind, last.json.clone())
        }

        pub fn items<T>(&self, part: impl Fn(&Event) -> T) -> Vec<T> {
            let events = self.events.lock().unwrap();
            let items = events.iter().filter(|event| event.kind == 0);
            items.map(part).collect()
        }
    }

    fn view(json: &str, bytes: &[u8]) -> HcMessage {
        HcMessage {
            json: json.as_ptr(),
            json_len: json.len(),
            bytes: bytes.as_ptr(),
            bytes_len: bytes.len(),
        }
    }

    /// The JSON (null when there is none) and the bytes.
    ///
    /// # Safety
    /// `message` is valid.
    unsafe fn copy(message: *const HcMessage) -> (Value, Vec<u8>) {
        // SAFETY: the caller's promise.
        let message = unsafe { &*message };
        let bytes = |pointer: *const u8, length| {
            if pointer.is_null() {
                return Vec::new();
            }
            // SAFETY: a valid message.
            unsafe { std::slice::from_raw_parts(pointer, length) }.to_vec()
        };
        let json = bytes(message.json, message.json_len);
        let json = if json.is_empty() {
            Value::Null
        } else {
            serde_json::from_slice(&json).unwrap()
        };
        (json, bytes(message.bytes, message.bytes_len))
    }

    unsafe extern "C" fn on_event(
        context: *mut c_void,
        _: u64,
        kind: i32,
        message: *const HcMessage,
    ) {
        // SAFETY: a leaked `Probe`, and a message that is valid during the callback.
        let (probe, (json, bytes)) = unsafe { (&*context.cast::<Probe>(), copy(message)) };
        let event = Event { kind, json, bytes };
        probe.events.lock().unwrap().push(event);
        probe.changed.notify_all();
    }

    unsafe extern "C" fn on_request(
        _: *mut c_void,
        id: u64,
        _: u64,
        context: *mut c_void,
        message: *const HcMessage,
    ) {
        // SAFETY: a leaked `Probe`, and a message that is valid during the callback.
        let (probe, (json, bytes)) = unsafe { (&*context.cast::<Probe>(), copy(message)) };
        let answer = probe.on_request.as_ref().expect("this op asks nothing");
        answer(Request { id, json, bytes });
    }

    /// The probe is never freed: a late event must be seen, not crash.
    pub fn start_op(request: &Value, probe: Probe) -> (u64, &'static Probe) {
        static HOST: Once = Once::new();
        HOST.call_once(|| {
            // SAFETY: the function looks only at what each op brings.
            unsafe { hc_set_host(Some(on_request), ptr::null_mut()) };
        });
        let probe: &'static Probe = Box::leak(Box::new(probe));
        let request = request.to_string();
        let message = view(&request, &[]);
        let context = ptr::from_ref(probe).cast_mut().cast();
        // SAFETY: a valid message, and a context that is never freed.
        let id = unsafe { spike_start(&raw const message, Some(on_event), context) };
        assert_ne!(id, 0);
        (id, probe)
    }

    /// The status, and the reply's JSON and bytes.
    pub fn call_core(request: &Value, bytes: &[u8]) -> (i32, Value, Vec<u8>) {
        let request = request.to_string();
        let message = view(&request, bytes);
        let mut reply = HcMessage::EMPTY;
        // SAFETY: valid messages; the reply is freed once.
        unsafe {
            let status = spike_call(&raw const message, &raw mut reply);
            let (json, bytes) = copy(&raw const reply);
            hc_free(&raw mut reply);
            (status, json, bytes)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use testing::call_core;

    #[test]
    fn an_echo_brings_back_both_parts_and_other_calls_reach_the_core() {
        let text = "\"line\"\n\u{1F44B}";
        let (status, json, bytes) = call_core(&json!({"echo": {"text": text}}), &[0, 255]);
        assert_eq!((status, json), (0, json!({ "text": text })));
        assert_eq!(bytes, [0, 255]);
        let find = json!({"log.find": {"handle": u64::MAX, "hash": "0".repeat(40)}});
        let (status, json, _) = call_core(&find, &[]);
        assert_eq!((status, json["kind"].as_str()), (1, Some("no_handle")));
    }

    #[cfg(unix)]
    mod graph {
        use std::path::Path;
        use std::{env, fs, process};

        use histq_core::log_store::{GraphSegment, LogStore};
        use histq_core::process::CancelToken;
        use histq_ffi::hc_release;

        use super::*;
        use crate::testing::{Probe, start_op};

        fn number(bytes: &[u8], at: usize) -> usize {
            u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap()) as usize
        }

        /// The text of the range at `at`, whose elements have `size` bytes.
        fn text(bytes: &[u8], at: usize, size: usize) -> &str {
            let start = number(bytes, at);
            std::str::from_utf8(&bytes[start..start + number(bytes, at + 4) * size]).unwrap()
        }

        /// The bytes of the segments as the layout has them.
        fn segments(segments: &[GraphSegment]) -> Vec<u8> {
            let bytes = segments.iter().flat_map(|it| {
                let mut bytes = Vec::new();
                put(&mut bytes, [it.from, it.to, it.owner as u32]);
                bytes.extend([it.color, it.shape as u8, it.dashed.into(), 0]);
                bytes
            });
            bytes.collect()
        }

        /// The `graph` repo of `scripts/make-fixtures.sh`, read once as records whose hashes and parents go back in two
        /// parts, and once into a store.
        #[test]
        fn the_records_and_their_rows_equal_the_stores() {
            let folder = env::temp_dir().join(format!("histq-spike-{}", process::id()));
            fs::create_dir_all(&folder).unwrap();
            let environment = [
                ("PATH", "/usr/bin:/bin:/usr/sbin:/sbin"),
                ("HOME", folder.to_str().unwrap()),
                ("GIT_CONFIG_GLOBAL", "/dev/null"),
                ("GIT_CONFIG_NOSYSTEM", "1"),
                ("GIT_TERMINAL_PROMPT", "0"),
                ("LC_ALL", "C"),
                ("GIT_CONFIG_COUNT", "2"),
                ("GIT_CONFIG_KEY_0", "commit.gpgSign"),
                ("GIT_CONFIG_VALUE_0", "false"),
                ("GIT_CONFIG_KEY_1", "tag.gpgSign"),
                ("GIT_CONFIG_VALUE_1", "false"),
            ];
            let script = "../../../scripts/make-fixtures.sh";
            let made = process::Command::new("/bin/bash")
                .arg(Path::new(env!("CARGO_MANIFEST_DIR")).join(script))
                .arg(folder.join("fx"))
                .env_clear()
                .envs(environment)
                .output()
                .unwrap();
            assert!(made.status.success());
            let repo = folder.join("fx/graph");

            let mut command = GitCommand::new("/usr/bin/git", &repo, StopMode::KillTree);
            command.env = environment
                .map(|(name, value)| (name.into(), value.into()))
                .into();
            let (order, coloring) = (LogOrder::Date, LaneColoring::Branch);
            let mut store = None;
            LogStore::read(command, order, coloring, &CancelToken::new(), |it| {
                store = Some(it);
            })
            .unwrap();
            let store = store.unwrap();

            let git = json!({
                "program": "/usr/bin/git", "args": [], "cwd": repo,
                "env": BTreeMap::from(environment), "stop_mode": "kill_tree",
            });
            let request = json!({"log.commits": {"git": git, "order": "date"}});
            let (_, probe) = start_op(&request, Probe::default());
            assert_eq!(probe.end(), (1, json!({ "total": store.len() })));
            let _ = fs::remove_dir_all(&folder);
            let items = probe.items(|item| (item.json.clone(), item.bytes.clone()));
            let [(json, batch)] = &items[..] else {
                panic!("a log shorter than a page is one batch");
            };
            assert_eq!(*json, json!({"commits": [0, batch.len()]}));
            assert_eq!([number(batch, 0), number(batch, 8)], [store.len(), 40]);

            let names_at = 16 + store.len() * 64;
            let mut requests = [Vec::new(), Vec::new()];
            for row in 0..store.len() {
                let (commit, at) = (store.row(row).unwrap(), 16 + row * 64);
                let time = |at: usize| i64::from_le_bytes(batch[at..at + 8].try_into().unwrap());
                assert_eq!(time(at), commit.author_time());
                assert_eq!(time(at + 8), commit.committer_time());
                let (hash, parents) = (text(batch, at + 16, 1), text(batch, at + 24, 40));
                assert_eq!(hash, commit.hash().to_string());
                let expected: String = commit.parents().map(|it| it.to_string()).collect();
                assert_eq!(parents, expected);
                assert_eq!(text(batch, at + 32, 1), commit.subject());
                assert_eq!(text(batch, at + 40, 1), commit.body());
                let name = |field: usize| text(batch, names_at + number(batch, at + field) * 8, 1);
                assert_eq!(name(48), commit.author_name());
                assert_eq!(name(52), commit.author_email());
                assert_eq!(name(56), commit.committer_name());
                assert_eq!(name(60), commit.committer_email());

                let request = &mut requests[usize::from(row >= store.len() / 2)];
                put(request, [number(batch, at + 28) as u32]);
                request.extend_from_slice(hash.as_bytes());
                request.extend_from_slice(parents.as_bytes());
            }

            let (_, layout, _) = call_core(&json!({"graph.new": {"coloring": "branch"}}), &[]);
            let handle = &layout["handle"];
            let append = json!({"graph.append": {"handle": handle, "hash_len": 40}});
            let mut row = 0;
            for request in requests {
                let (status, _, rows) = call_core(&append, &request);
                assert_eq!(status, 0);
                for at in (0..number(&rows, 0)).map(|row| 8 + row * 32) {
                    let expected = store.row(row).unwrap();
                    let node = [expected.lane(), expected.width(), expected.color().into()];
                    let actual = [0, 4, 8].map(|field| number(&rows, at + field) as u32);
                    assert_eq!(actual, node);
                    for (field, half) in [(16, expected.top()), (24, expected.bottom())] {
                        let start = number(&rows, at + field);
                        let end = start + number(&rows, at + field + 4) * 16;
                        assert_eq!(rows[start..end], segments(half));
                    }
                    row += 1;
                }
            }
            assert_eq!(row, store.len());
            hc_release(handle.as_u64().unwrap());
        }
    }
}
