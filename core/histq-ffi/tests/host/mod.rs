//! A host for the tests: it records the events of an op, answers what the core asks, and reads packed messages. Each test
//! file uses a part of it.
#![allow(dead_code)]

use std::ffi::c_void;
use std::sync::{Condvar, Mutex, Once};
use std::time::Duration;
use std::{ptr, thread};

use histq_ffi::{
    EventCallback, HcMessage, hc_call, hc_cancel, hc_free, hc_host_reply, hc_log_rows, hc_set_host,
    hc_start,
};
use serde_json::{Value, json};

pub struct Event {
    pub op: u64,
    pub kind: i32,
    pub json: String,
    pub bytes: Vec<u8>,
}

/// What a read of the log asks for.
pub const LAYOUT_REQUEST: &str = r#"{"log_layout":{}}"#;

/// Gets the request's id, the op's id and the JSON.
pub type OnRequest = Box<dyn Fn(u64, u64, &str) + Send + Sync>;

/// The context of one op: records its events and answers its host requests.
#[derive(Default)]
pub struct Probe {
    pub events: Mutex<Vec<Event>>,
    pub changed: Condvar,
    /// Runs inside the callback of each item.
    pub on_item: Option<fn(u64)>,
    /// Runs inside the callback of each host request.
    pub on_request: Option<OnRequest>,
}

impl Probe {
    /// Answers a log's layout with `layout`, and everything else with success.
    pub fn laying_out(layout: &Value) -> Self {
        set_host();
        let layout = layout.to_string();
        Self {
            on_request: Some(Box::new(move |request, _, json| {
                let is_layout = json == LAYOUT_REQUEST;
                reply(request, 0, if is_layout { &layout } else { "{}" });
            })),
            ..Self::default()
        }
    }

    /// Never freed: a late event must be seen, not crash.
    pub fn leak(self) -> &'static Self {
        Box::leak(Box::new(self))
    }

    pub fn context(&'static self) -> *mut c_void {
        ptr::from_ref(self).cast_mut().cast()
    }

    /// Waits until `find` returns something.
    pub fn wait<T>(&self, mut find: impl FnMut(&[Event]) -> Option<T>) -> T {
        let mut events = self.events.lock().unwrap();
        loop {
            if let Some(found) = find(&events) {
                return found;
            }
            let (next, timeout) = self
                .changed
                .wait_timeout(events, Duration::from_secs(30))
                .unwrap();
            assert!(!timeout.timed_out(), "no event for 30 s");
            events = next;
        }
    }

    /// Waits for the final event and gives its kind and JSON.
    pub fn end(&self) -> (i32, String) {
        self.wait(|events| {
            let last = events.last().filter(|event| event.kind != 0)?;
            Some((last.kind, last.json.clone()))
        })
    }
}

/// # Safety
/// `message` is valid.
pub unsafe fn copy(message: *const HcMessage) -> (String, Vec<u8>) {
    // SAFETY: the caller's promise.
    let message = unsafe { &*message };
    let bytes = |pointer: *const u8, length| {
        if pointer.is_null() {
            return Vec::new();
        }
        // SAFETY: a valid message.
        unsafe { std::slice::from_raw_parts(pointer, length) }.to_vec()
    };
    let json = String::from_utf8(bytes(message.json, message.json_len)).unwrap();
    (json, bytes(message.bytes, message.bytes_len))
}

unsafe extern "C" fn on_event(context: *mut c_void, op: u64, kind: i32, message: *const HcMessage) {
    // SAFETY: a leaked `Probe`, and a message that is valid during the callback.
    let (probe, (json, bytes)) = unsafe { (&*context.cast::<Probe>(), copy(message)) };
    if let Some(on_item) = probe.on_item.filter(|_| kind == 0) {
        on_item(op);
    }
    let event = Event {
        op,
        kind,
        json,
        bytes,
    };
    probe.events.lock().unwrap().push(event);
    probe.changed.notify_all();
}

pub const ON_EVENT: Option<EventCallback> = Some(on_event);

pub fn view(json: &str, bytes: &[u8]) -> HcMessage {
    HcMessage {
        json: json.as_ptr(),
        json_len: json.len(),
        bytes: bytes.as_ptr(),
        bytes_len: bytes.len(),
    }
}

/// `sh` running `script`.
pub fn fake_git(script: &str) -> Value {
    json!({
        "program": "/bin/sh",
        "args": ["-c", script],
        "cwd": "/",
        "env": {"PATH": "/usr/bin:/bin:/usr/sbin:/sbin"},
        "stop_mode": "kill_tree",
    })
}

pub fn start_op(request: &str, bytes: &[u8], probe: &'static Probe) -> u64 {
    // SAFETY: the context is never freed.
    let id = unsafe {
        let request = view(request, bytes);
        hc_start(&raw const request, ON_EVENT, probe.context())
    };
    assert_ne!(id, 0);
    id
}

/// The window as `hc_log_rows` writes it, 8-byte aligned.
pub fn read_rows(handle: u64, first: u64, count: u32) -> Result<Vec<u64>, i32> {
    let mut needed = 0;
    // SAFETY: an empty buffer, then one with room for `needed` bytes.
    unsafe {
        let size = &raw mut needed;
        match hc_log_rows(handle, first, count, ptr::null_mut(), 0, size) {
            4 => {}
            status => return Err(status),
        }
        let mut buffer = vec![0_u64; needed.div_ceil(8)];
        let to = buffer.as_mut_ptr().cast();
        match hc_log_rows(handle, first, count, to, needed, size) {
            0 => Ok(buffer),
            status => Err(status),
        }
    }
}

/// Reads a window by the offsets of the header, not by the types of the crate.
pub struct Window(pub Vec<u8>);

impl Window {
    pub fn new(buffer: &[u64]) -> Self {
        Self(buffer.iter().flat_map(|word| word.to_le_bytes()).collect())
    }

    pub fn u32(&self, at: usize) -> u32 {
        u32::from_le_bytes(self.0[at..at + 4].try_into().unwrap())
    }

    pub fn row(&self, row: usize) -> usize {
        24 + row * 112
    }

    pub fn time(&self, at: usize) -> i64 {
        i64::from_le_bytes(self.0[at..at + 8].try_into().unwrap())
    }

    /// The bytes of the range at `at`, whose entries have `size` bytes.
    pub fn range(&self, at: usize, size: usize) -> &[u8] {
        let (start, count) = (self.u32(at) as usize, self.u32(at + 4) as usize);
        &self.0[start..start + count * size]
    }

    /// from, to, owner, color, shape, dashed.
    pub fn segments(&self, at: usize) -> Vec<[u32; 6]> {
        let (start, count) = (self.u32(at) as usize, self.u32(at + 4) as usize);
        let segment = |at| {
            let byte = |offset: usize| u32::from(self.0[at + offset]);
            let u32 = |offset| self.u32(at + offset);
            assert_eq!(byte(15), 0);
            [u32(0), u32(4), u32(8), byte(12), byte(13), byte(14)]
        };
        (0..count)
            .map(|index| segment(start + index * 16))
            .collect()
    }
}

/// The host of all tests: the op's context knows what to do.
unsafe extern "C" fn on_request(
    context: *mut c_void,
    request: u64,
    op: u64,
    op_context: *mut c_void,
    message: *const HcMessage,
) {
    assert!(context.is_null());
    // SAFETY: a leaked `Probe`, and a message that is valid during the callback.
    let (probe, (json, _)) = unsafe { (&*op_context.cast::<Probe>(), copy(message)) };
    probe.on_request.as_ref().unwrap()(request, op, &json);
}

pub fn set_host() {
    static HOST: Once = Once::new();
    // SAFETY: a function, and no context.
    HOST.call_once(|| unsafe {
        assert_eq!(hc_set_host(Some(on_request), ptr::null_mut()), 0);
    });
}

pub fn reply(request: u64, status: i32, json: &str) {
    let message = view(json, &[]);
    // SAFETY: a valid message.
    unsafe { hc_host_reply(request, status, &raw const message) };
}

pub fn run(request: &Value) -> &'static Probe {
    let probe = Probe::default().leak();
    start_op(&request.to_string(), &[], probe);
    probe.end();
    probe
}

/// The status, the JSON and the bytes of a reply.
pub fn call_core(request: &Value, bytes: &[u8]) -> (i32, String, Vec<u8>) {
    let request = request.to_string();
    let request = view(&request, bytes);
    let mut reply = HcMessage::EMPTY;
    // SAFETY: valid messages; the reply is freed once.
    unsafe {
        let status = hc_call(&raw const request, &raw mut reply);
        let (json, bytes) = copy(&raw const reply);
        hc_free(&raw mut reply);
        (status, json, bytes)
    }
}

pub const CANCELLED: &str = r#"{"kind":"cancelled","fields":{}}"#;

/// Cancels from many threads at once.
pub fn cancel_everywhere(op: u64) {
    thread::scope(|scope| {
        for _ in 0..8 {
            scope.spawn(|| hc_cancel(op));
        }
    });
}

/// Also cancels again, and gives a wrong event the time to come.
pub fn assert_one_final_event(ops: &[(u64, &Probe)]) {
    ops.iter().for_each(|(op, _)| cancel_everywhere(*op));
    thread::sleep(Duration::from_millis(100));
    for (op, probe) in ops {
        let events = probe.events.lock().unwrap();
        let finals = events.iter().filter(|event| event.kind != 0).count();
        assert_eq!(finals, 1);
        assert_ne!(events.last().unwrap().kind, 0, "an item after the end");
        assert!(events.iter().all(|event| event.op == *op));
    }
}
