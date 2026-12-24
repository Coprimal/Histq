//! The contract of `histq_core.h`, through the C functions. Small scripts stand in for git.
// Most tests need Unix, and with them parts of the shared code.
#![cfg_attr(not(unix), allow(dead_code))]

use std::ffi::c_void;
use std::ptr;
use std::sync::{Condvar, Mutex};
use std::time::Duration;

use histq_ffi::{Error, EventCallback, HcMessage, Message, Op, call, hc_call, hc_free, start};
use serde_json::{Value, json};

struct Event {
    op: u64,
    kind: i32,
    json: String,
    bytes: Vec<u8>,
}

/// Gets the request's id, the op's id and the JSON.
type OnRequest = Box<dyn Fn(u64, u64, &str) + Send + Sync>;

/// The context of one op: records its events and answers its host requests.
#[derive(Default)]
struct Probe {
    events: Mutex<Vec<Event>>,
    changed: Condvar,
    /// Runs inside the callback of each item.
    on_item: Option<fn(u64)>,
    /// Runs inside the callback of each host request.
    on_request: Option<OnRequest>,
}

impl Probe {
    /// Never freed: a late event must be seen, not crash.
    fn leak(self) -> &'static Self {
        Box::leak(Box::new(self))
    }

    fn context(&'static self) -> *mut c_void {
        ptr::from_ref(self).cast_mut().cast()
    }

    /// Waits until `find` returns something.
    fn wait<T>(&self, mut find: impl FnMut(&[Event]) -> Option<T>) -> T {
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
    fn end(&self) -> (i32, String) {
        self.wait(|events| {
            let last = events.last().filter(|event| event.kind != 0)?;
            Some((last.kind, last.json.clone()))
        })
    }
}

/// # Safety
/// `message` is valid.
unsafe fn copy(message: *const HcMessage) -> (String, Vec<u8>) {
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

const ON_EVENT: Option<EventCallback> = Some(on_event);

fn view(json: &str, bytes: &[u8]) -> HcMessage {
    HcMessage {
        json: json.as_ptr(),
        json_len: json.len(),
        bytes: bytes.as_ptr(),
        bytes_len: bytes.len(),
    }
}

/// Reads and frees a reply of `hc_call`.
fn take(mut reply: HcMessage) -> Value {
    // SAFETY: written by `hc_call`; the second `hc_free` finds it empty.
    let (json, _) = unsafe {
        let copied = copy(&raw const reply);
        hc_free(&raw mut reply);
        hc_free(&raw mut reply);
        copied
    };
    serde_json::from_str(&json).unwrap()
}

/// `start` and `call` are `hc_start` and `hc_call` with an op of the test's own.
#[test]
fn a_panic_becomes_an_error() {
    fn op(_: &Op, _: Message) -> Result<Message, Error> {
        panic!("a secret")
    }
    fn assert_panic(error: &Value) {
        assert_eq!(error["kind"], "panic");
        assert!(error["fields"]["at"].as_str().unwrap().contains("ffi.rs"));
        assert!(!error.to_string().contains("secret"));
    }
    let request = view("{}", &[]);
    let probe = Probe::default().leak();
    // SAFETY: valid messages, and a context that is never freed.
    let id = unsafe { start(&raw const request, ON_EVENT, probe.context(), op) };
    let (kind, json) = probe.end();
    assert_eq!((kind, probe.events.lock().unwrap()[0].op), (2, id));
    assert_panic(&serde_json::from_str(&json).unwrap());

    let mut reply = HcMessage::EMPTY;
    // SAFETY: as above.
    let status = unsafe { call(&raw const request, &raw mut reply, |_| panic!("a secret")) };
    assert_eq!(status, 1);
    assert_panic(&take(reply));

    // The core still works.
    let request = json!({"log.find": {"handle": u64::MAX, "hash": "0".repeat(40)}}).to_string();
    let request = view(&request, &[]);
    let mut reply = HcMessage::EMPTY;
    // SAFETY: as above.
    let status = unsafe { hc_call(&raw const request, &raw mut reply) };
    assert_eq!(status, 1);
    assert_eq!(take(reply), json!({"kind": "no_handle", "fields": {}}));
}

#[cfg(unix)]
mod unix {
    use super::*;
    use std::path::PathBuf;
    use std::sync::Once;
    use std::sync::mpsc::channel;
    use std::time::Instant;
    use std::{env, fs, process, thread};

    use histq_ffi::{hc_cancel, hc_host_reply, hc_log_rows, hc_release, hc_set_host, hc_start};

    const CANCELLED: &str = r#"{"kind":"cancelled","fields":{}}"#;

    /// `sh` running `script`.
    fn fake_git(script: &str) -> Value {
        json!({
            "program": "/bin/sh",
            "args": ["-c", script],
            "cwd": "/",
            "env": {"PATH": "/usr/bin:/bin:/usr/sbin:/sbin"},
            "stop_mode": "kill_tree",
        })
    }

    fn start_op(request: &str, bytes: &[u8], probe: &'static Probe) -> u64 {
        // SAFETY: the context is never freed.
        let id = unsafe {
            let request = view(request, bytes);
            hc_start(&raw const request, ON_EVENT, probe.context())
        };
        assert_ne!(id, 0);
        id
    }

    /// Cancels from many threads at once.
    fn cancel_everywhere(op: u64) {
        thread::scope(|scope| {
            for _ in 0..8 {
                scope.spawn(|| hc_cancel(op));
            }
        });
    }

    /// Also cancels again, and gives a wrong event the time to come.
    fn assert_one_final_event(ops: &[(u64, &Probe)]) {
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

    #[test]
    fn a_cancelled_op_has_exactly_one_final_event() {
        let mut ops = Vec::new();
        // Before the op runs, or just as it starts git.
        let endless = json!({"git.stream": fake_git("exec sleep 60")}).to_string();
        for _ in 0..50 {
            let probe = Probe::default().leak();
            let op = start_op(&endless, &[], probe);
            cancel_everywhere(op);
            assert_eq!(probe.end(), (2, CANCELLED.into()));
            ops.push((op, probe));
        }
        // While output comes: from inside the callback, and from other threads.
        let chatty = json!({"git.stream": fake_git("exec yes")}).to_string();
        let probe = Probe {
            on_item: Some(|op| hc_cancel(op)),
            ..Probe::default()
        };
        let probe = probe.leak();
        ops.push((start_op(&chatty, &[], probe), probe));
        assert_eq!(probe.end(), (2, CANCELLED.into()));
        let probe = Probe::default().leak();
        let op = start_op(&chatty, &[], probe);
        probe.wait(|events| (events.len() > 2).then_some(()));
        cancel_everywhere(op);
        assert_eq!(probe.end(), (2, CANCELLED.into()));
        ops.push((op, probe));
        // Around the end of an op that finishes by itself.
        let short = json!({"git.run": fake_git("exit 0")}).to_string();
        for round in 0..50 {
            let probe = Probe::default().leak();
            let op = start_op(&short, &[], probe);
            thread::sleep(Duration::from_micros(round * 200));
            cancel_everywhere(op);
            let (kind, json) = probe.end();
            assert!(kind == 1 || json == CANCELLED, "{json}");
            ops.push((op, probe));
        }
        assert_one_final_event(&ops);
    }

    /// The window as `hc_log_rows` writes it, 8-byte aligned.
    fn read_rows(handle: u64, first: u64, count: u32) -> Result<Vec<u64>, i32> {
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
    struct Window(Vec<u8>);

    impl Window {
        fn new(buffer: &[u64]) -> Self {
            Self(buffer.iter().flat_map(|word| word.to_le_bytes()).collect())
        }

        fn u32(&self, at: usize) -> u32 {
            u32::from_le_bytes(self.0[at..at + 4].try_into().unwrap())
        }

        fn row(&self, row: usize) -> usize {
            24 + row * 112
        }

        fn time(&self, at: usize) -> i64 {
            i64::from_le_bytes(self.0[at..at + 8].try_into().unwrap())
        }

        /// The bytes of the range at `at`, whose entries have `size` bytes.
        fn range(&self, at: usize, size: usize) -> &[u8] {
            let (start, count) = (self.u32(at) as usize, self.u32(at + 4) as usize);
            &self.0[start..start + count * size]
        }

        /// from, to, owner, color, shape, dashed.
        fn segments(&self, at: usize) -> Vec<[u32; 6]> {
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

    /// The hash of the scripted commit `number`, whose row is one less: the hex digits from last to first.
    fn hash(number: u8) -> [u8; 20] {
        let mut hash = [0; 20];
        hash[0] = number.rotate_left(4);
        hash
    }

    #[test]
    fn a_version_keeps_its_rows_until_it_is_released() {
        const COMMITS: u64 = 30_000;
        let seen = env::temp_dir().join(format!("histq-ffi-seen-{}", process::id()));
        let _ = fs::remove_file(&seen);
        // Waits after the first page until the test has read it, so git still runs then.
        let script = format!(
            r#"$| = 1;
            # Reversed: the first bytes place a hash in the index, so they must differ.
            sub hash {{ scalar reverse sprintf "%040x", @_ }}
            for my $i (1..{COMMITS}) {{
                my @parents = $i == {COMMITS} ? () : $i % 7 ? ($i + 1) : ($i + 1, $i + 5);
                printf "%s\x1f%s\x1f%d\x1f%d\x1fAda %d\x1fa\@b\x1fEve\x1fe\@b\x1fCommit %d\x1fbody\n\0",
                    hash($i), join(" ", map {{ hash($_) }} @parents), $i, $i + 1, $i % 50, $i;
                if ($i == 500) {{ select undef, undef, undef, 0.01 until -e "{}" }}
            }}"#,
            seen.display()
        );
        let mut git = fake_git("");
        git["program"] = "/usr/bin/perl".into();
        git["args"] = json!(["-e", script, "--"]);
        let request = json!({"log.read": {"git": git, "order": "date", "coloring": "branch"}});
        let probe = Probe::default().leak();
        start_op(&request.to_string(), &[], probe);

        let version = |index: usize| {
            let json = probe.wait(|events| Some(events.get(index)?.json.clone()));
            let item: Value = serde_json::from_str(&json).unwrap();
            item["version"].clone()
        };
        let first = version(0);
        let handle = first["handle"].as_u64().unwrap();
        assert_eq!(
            first,
            json!({"handle": handle, "total": 500, "complete": false})
        );
        let rows = read_rows(handle, 0, 500).unwrap();

        let window = Window::new(&rows);
        // total (low half), count, lanes, complete.
        assert_eq!([0, 8, 20].map(|at| window.u32(at)), [500, 500, 0]);
        let row = window.row(6);
        assert_eq!([row, row + 8].map(|at| window.time(at)), [7, 8]);
        assert_eq!(window.0[row + 16..][..20], hash(7));
        assert_eq!(window.0[row + 36..][..12], [0; 12]);
        assert_eq!(window.range(row + 48, 20), [hash(8), hash(12)].concat());
        assert_eq!(window.range(row + 56, 1), b"Ada 7");
        assert_eq!(window.range(row + 64, 1), b"a@b");
        assert_eq!(window.range(row + 72, 1), b"Commit 7");
        // The first merge: its line comes from row 5 and goes on in row 6, a second one bends out to lane 1.
        assert_eq!(window.segments(row + 80), [[0, 0, 5, 0, 0, 0]]);
        assert_eq!(
            window.segments(row + 88),
            [[0, 0, 6, 0, 0, 0], [0, 1, 6, 1, 2, 0]]
        );
        // lane, width, color, hash_len.
        assert_eq!(
            [96, 100, 104, 108].map(|at| window.u32(row + at)),
            [0, 2, 0, 20]
        );
        // A window beyond the end is cut.
        let count = |first| Window::new(&read_rows(handle, first, 60).unwrap()).u32(8);
        assert_eq!([count(499), count(500), count(u64::MAX)], [1, 0, 0]);

        // The first version is read while the second one is built and published.
        fs::write(&seen, "").unwrap();
        let is_over = || probe.events.lock().unwrap().last().unwrap().kind != 0;
        while !is_over() {
            assert_eq!(read_rows(handle, 0, 500).unwrap(), rows);
        }
        fs::remove_file(&seen).unwrap();
        assert_eq!(probe.end().0, 1);
        assert_eq!(read_rows(handle, 0, 500).unwrap(), rows);
        let complete = version(1);
        assert_eq!(complete["complete"], true);
        let complete = complete["handle"].as_u64().unwrap();
        let later = read_rows(complete, 0, 500).unwrap();
        assert_eq!(u64::from(Window::new(&later).u32(0)), COMMITS);
        assert_eq!(later[3..], rows[3..], "the same rows behind the header");

        hc_release(handle);
        hc_release(handle);
        assert_eq!(read_rows(handle, 0, 60), Err(3));
        assert_eq!(read_rows(complete, 0, 500).unwrap(), later);
        hc_release(complete);
        assert_eq!(read_rows(complete, 0, 60), Err(3));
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

    fn set_host() {
        static HOST: Once = Once::new();
        // SAFETY: a function, and no context.
        HOST.call_once(|| unsafe {
            assert_eq!(hc_set_host(Some(on_request), ptr::null_mut()), 0);
        });
    }

    /// Runs `script` with `on_request` as the host's answer to its start.
    fn start_reported(script: &str, on_request: OnRequest) -> &'static Probe {
        set_host();
        let probe = Probe {
            on_request: Some(on_request),
            ..Probe::default()
        };
        let probe = probe.leak();
        let mut git = fake_git(script);
        git["report_start"] = true.into();
        start_op(&json!({"git.run": git}).to_string(), &[], probe);
        probe
    }

    fn reply(request: u64, status: i32, json: &str) {
        let message = view(json, &[]);
        // SAFETY: a valid message.
        unsafe { hc_host_reply(request, status, &raw const message) };
    }

    /// True when `pid` is gone within 5 s: a killed child of git disappears once launchd has reaped it.
    fn is_gone(pid: i32) -> bool {
        // SAFETY: signal 0 only checks that the process exists.
        let is_running = || unsafe { libc::kill(pid, 0) == 0 };
        let end = Instant::now() + Duration::from_secs(5);
        while is_running() && Instant::now() < end {
            thread::sleep(Duration::from_millis(10));
        }
        !is_running()
    }

    fn pid_file(name: &str) -> PathBuf {
        let path = env::temp_dir().join(format!("histq-ffi-{name}-{}", process::id()));
        let _ = fs::remove_file(&path);
        path
    }

    #[test]
    fn a_host_failure_kills_the_tree_and_fails_the_op() {
        let file = pid_file("tree");
        let script = format!(
            "sleep 60 & echo $$ $! > '{0}.new'; mv '{0}.new' '{0}'; exec sleep 61",
            file.display()
        );
        let pids = file.clone();
        // From another thread, once git has a child.
        let answer = move |request, _, json: &str| {
            let (pids, json) = (pids.clone(), json.to_owned());
            thread::spawn(move || {
                while !pids.exists() {
                    thread::sleep(Duration::from_millis(5));
                }
                let git = fs::read_to_string(&pids).unwrap();
                let git = git.split(' ').next().unwrap();
                assert_eq!(json, format!(r#"{{"process_started":{{"pid":{git}}}}}"#));
                reply(request, 1, r#"{"kind":"job_object","fields":{}}"#);
            });
        };
        let (kind, json) = start_reported(&script, Box::new(answer)).end();
        assert_eq!(
            (kind, json.as_str()),
            (
                2,
                r#"{"kind":"host_failed","fields":{"cause":"job_object"}}"#
            )
        );
        let pids = fs::read_to_string(&file).unwrap();
        fs::remove_file(&file).unwrap();
        for pid in pids.split_whitespace() {
            assert!(is_gone(pid.parse().unwrap()), "{pid} still runs");
        }
    }

    #[test]
    fn the_host_can_answer_inside_the_callback() {
        let answer = |request, _, _: &str| {
            // SAFETY: null is an empty message.
            unsafe { hc_host_reply(request, 0, ptr::null()) };
            // Answered already, and unknown.
            reply(request, 1, "{}");
            reply(u64::MAX, 1, "{}");
        };
        let (kind, json) = start_reported("echo done", Box::new(answer)).end();
        let done = r#"{"exit_code":0,"stdout":[0,5],"stderr_tail":""}"#;
        assert_eq!((kind, json.as_str()), (1, done));
    }

    #[test]
    fn a_cancel_ends_the_wait_for_the_host() {
        // From another thread while the op waits, and from inside the callback just before.
        for inside in [false, true] {
            let (sender, requests) = channel();
            let never_answer = move |request, op, _: &str| {
                if inside {
                    hc_cancel(op);
                }
                sender.send((request, op)).unwrap();
            };
            let probe = start_reported("exec sleep 60", Box::new(never_answer));
            let (request, op) = requests.recv().unwrap();
            if !inside {
                // Time to start waiting.
                thread::sleep(Duration::from_millis(50));
                assert!(probe.events.lock().unwrap().is_empty());
                hc_cancel(op);
            }
            assert_eq!(probe.end(), (2, CANCELLED.into()));
            reply(request, 0, "{}");
            assert_one_final_event(&[(op, probe)]);
        }

        // Cancelled before it asks: the host is not called.
        set_host();
        let probe = Probe {
            on_request: Some(Box::new(|request, _, _| reply(request, 0, "{}"))),
            ..Probe::default()
        };
        let probe = probe.leak();
        let request = view("{}", &[]);
        let ask_late = |op: &Op, _: Message| {
            op.item(&"running", &[]);
            while !op.cancel().is_cancelled() {
                thread::sleep(Duration::from_millis(1));
            }
            op.host().ask(&"late", &[])
        };
        // SAFETY: a valid message, and a context that is never freed.
        let op = unsafe { start(&raw const request, ON_EVENT, probe.context(), ask_late) };
        probe.wait(|events| events.first().map(|_| ()));
        hc_cancel(op);
        assert_eq!(probe.end(), (2, CANCELLED.into()));
    }

    /// The exact bytes of `histq_core.h`, which Swift and C# write and read by hand.
    #[test]
    fn the_messages_keep_their_shape() {
        let start = concat!(
            r#"{"git.run":{"program":"/bin/sh","args":["-c","cat; echo oops >&2; exit 3"],"cwd":"/","#,
            r#""env":{"PATH":"/usr/bin:/bin"},"stop_mode":"interrupt","stdin":[6,5],"timeout_ms":60000,"#,
            r#""allowed_exit_codes":[0,3],"report_start":false}}"#
        );
        let probe = Probe::default().leak();
        start_op(start, b"first hello", probe);
        let (kind, json) = probe.end();
        assert_eq!(kind, 1);
        assert_eq!(
            json,
            r#"{"exit_code":3,"stdout":[0,5],"stderr_tail":"oops\n"}"#
        );
        assert_eq!(probe.events.lock().unwrap()[0].bytes, b"hello");

        // A merge reports its conflicts on stdout, so a failure brings the end of both streams.
        let error = concat!(
            r#"{"kind":"git_failed","fields":"#,
            r#"{"exit_code":1,"stderr_tail":"oops\n","stdout_tail":"CONFLICT (content)\n"}}"#
        );
        for op in ["git.run", "git.stream"] {
            let git = fake_git("echo 'CONFLICT (content)'; echo oops >&2; exit 1");
            let probe = Probe::default().leak();
            start_op(&json!({ op: git }).to_string(), &[], probe);
            assert_eq!(probe.end(), (2, error.into()));
        }

        // A relative path could lead to a program inside the repository.
        for (field, path) in [("program", "./git"), ("program", "git"), ("cwd", "repo")] {
            let mut git = fake_git("exit 0");
            git[field] = path.into();
            let probe = Probe::default().leak();
            start_op(&json!({"git.run": git}).to_string(), &[], probe);
            let error = format!(r#"{{"kind":"invalid_message","fields":{{"field":"{field}"}}}}"#);
            assert_eq!(probe.end(), (2, error));
        }

        // An error says where a message is wrong, never what it holds.
        let probe = Probe::default().leak();
        start_op(r#"{"git.run":{"program":["a secret"]}}"#, &[], probe);
        let error = r#"{"kind":"invalid_message","fields":{"column":22,"line":1}}"#;
        assert_eq!(probe.end(), (2, error.into()));
    }
}
