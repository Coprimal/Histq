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

        // A merge reports its conflicts on stdout: they give the class, and stay in the core.
        let error = concat!(
            r#"{"kind":"git_failed","fields":"#,
            r#"{"class":"conflict","exit_code":1,"signal":null,"stderr_tail":"oops\n"}}"#
        );
        let killed = concat!(
            r#"{"kind":"git_failed","fields":"#,
            r#"{"class":"other","exit_code":143,"signal":15,"stderr_tail":""}}"#
        );
        for op in ["git.run", "git.stream"] {
            let probe = Probe::default().leak();
            let git = fake_git("kill -TERM $$");
            start_op(&json!({ op: git }).to_string(), &[], probe);
            assert_eq!(probe.end(), (2, killed.into()));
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

    // MARK: - Lines

    fn run(request: &Value) -> &'static Probe {
        let probe = Probe::default().leak();
        start_op(&request.to_string(), &[], probe);
        probe.end();
        probe
    }

    /// Source, whether it is cut, and the bytes of every line in the items.
    fn lines(probe: &Probe) -> Vec<(u8, u8, Vec<u8>)> {
        let mut lines = Vec::new();
        for event in probe.events.lock().unwrap().iter() {
            let json: Value = serde_json::from_str(&event.json).unwrap();
            let Some(count) = json["lines"].as_u64() else {
                continue;
            };
            assert_eq!(event.json, format!(r#"{{"lines":{count}}}"#));
            let mut bytes = &event.bytes[..];
            for _ in 0..count {
                let (header, rest) = bytes.split_first_chunk::<8>().unwrap();
                let [a, b, c, d, source, cut, 0, 0] = *header else {
                    panic!("{header:?}");
                };
                let (line, rest) = rest.split_at(u32::from_le_bytes([a, b, c, d]) as usize);
                lines.push((source, cut, line.to_vec()));
                bytes = rest;
            }
            assert_eq!(bytes, b"", "more than the lines");
            let is_one_line = count == 1;
            assert!(is_one_line || event.bytes.len() <= 64 * 1024);
        }
        lines
    }

    #[test]
    fn a_stream_sends_the_lines_of_both_streams() {
        // Pauses keep the two pipes in order.
        let script = r"printf 'one\0\0a\nlong line\0'; sleep 0.1; printf '10%%\r\n20%%' >&2;
            sleep 0.1; printf 'last'";
        let mut git = fake_git(script);
        git["delimiter"] = 0.into();
        git["max_line_bytes"] = 3.into();
        let probe = run(&json!({"git.stream": git}));
        let expected: [(u8, u8, &[u8]); 6] = [
            (0, 0, b"one"),
            (0, 0, b""),
            (0, 1, b"a\nl"),
            (1, 0, b"10%"),
            (0, 1, b"las"),
            (1, 0, b"20%"),
        ];
        let expected = expected.map(|(source, cut, line)| (source, cut, line.to_vec()));
        assert_eq!(lines(probe), expected);
        let done = r#"{"exit_code":0,"stderr_tail":"10%\r\n20%"}"#;
        assert_eq!(probe.end(), (1, done.into()));
        // The bytes of the first item, as Swift and C# read them.
        let first = probe.events.lock().unwrap()[0].bytes.clone();
        assert_eq!(first[..19], *b"\x03\0\0\0\0\0\0\0one\0\0\0\0\0\0\0\0");
        assert_eq!(first[19..], *b"\x03\0\0\0\0\x01\0\0a\nl");

        // A failing git: its last line comes before the error. Split at a newline when nothing is asked.
        let probe = run(&json!({"git.stream": fake_git("printf 'a\\nb'; exit 3")}));
        assert_eq!(lines(probe), [(0, 0, b"a".to_vec()), (0, 0, b"b".to_vec())]);
        assert_eq!(probe.end().0, 2);
    }

    #[test]
    fn many_lines_and_long_ones_arrive_completely() {
        let script = r#"exec /usr/bin/perl -e '
            for (1..100000) { print "line $_\n"; print "x" x 200000, "\n" if $_ % 50000 == 0 }'"#;
        let probe = run(&json!({"git.stream": fake_git(script)}));
        let lines = lines(probe);
        assert_eq!(lines.len(), 100_002);
        let mut lines = lines.into_iter().map(|(_, _, line)| line);
        for number in 1..=100_000 {
            assert_eq!(lines.next().unwrap(), format!("line {number}").as_bytes());
            if number % 50_000 == 0 {
                assert_eq!(lines.next().unwrap(), [b'x'; 200_000]);
            }
        }
        let items = probe.events.lock().unwrap().len();
        assert!(items < 2000, "{items} items");
    }

    /// Another process holds the pipes, so there is no end of the output.
    #[test]
    fn a_last_line_without_an_end_comes_after_the_grace() {
        let start = Instant::now();
        let script = "sleep 20 & printf 'one\\nlast'; printf 'end' >&2";
        let probe = run(&json!({"git.stream": fake_git(script)}));
        assert!(start.elapsed() < Duration::from_secs(15));
        let mut lines = lines(probe);
        // The two pipes have no order here.
        lines.sort();
        let expected: [(u8, u8, &[u8]); 3] = [(0, 0, b"last"), (0, 0, b"one"), (1, 0, b"end")];
        assert_eq!(
            lines,
            expected.map(|(source, cut, line)| (source, cut, line.to_vec()))
        );
        assert_eq!(probe.end().0, 1);
    }

    // MARK: - Ends

    #[test]
    fn a_cancel_stops_git_as_its_stop_mode_says() {
        // `sh` lets a background child ignore SIGINT, so this one takes the default action back.
        let script = r#"
            /usr/bin/perl -e '$SIG{INT} = "DEFAULT"; $| = 1; print getppid(), " $$\n"; exec "sleep", "60"' &
            exec sleep 61"#;
        for (stop_mode, child_lives) in [("interrupt", true), ("kill_tree", false)] {
            let mut git = fake_git(script);
            git["stop_mode"] = stop_mode.into();
            let probe = Probe::default().leak();
            let op = start_op(&json!({"git.stream": git}).to_string(), &[], probe);
            probe.wait(|events| events.first().map(|_| ()));
            let (_, _, pids) = lines(probe).remove(0);
            let pids = String::from_utf8(pids).unwrap();
            let pids: Vec<i32> = pids.split(' ').map(|pid| pid.parse().unwrap()).collect();
            hc_cancel(op);
            assert_eq!(probe.end(), (2, CANCELLED.into()));
            assert!(is_gone(pids[0]), "git still runs");
            if child_lives {
                // Time for a wrong signal to take effect.
                thread::sleep(Duration::from_millis(200));
                // SAFETY: the script's own child.
                let killed = unsafe { libc::kill(pids[1], libc::SIGKILL) };
                assert_eq!(killed, 0, "{stop_mode} ended the child");
            }
            assert!(is_gone(pids[1]), "the child still runs");
        }
    }

    #[test]
    fn too_much_stdout_is_an_error_of_its_own() {
        let mut git = fake_git("exec yes");
        git["max_stdout_bytes"] = 1000.into();
        let probe = run(&json!({"git.run": git}));
        let error = r#"{"kind":"stdout_too_large","fields":{"exit_code":137,"limit":1000}}"#;
        assert_eq!(probe.end(), (2, error.into()));
        assert_eq!(probe.events.lock().unwrap().len(), 1);
    }

    /// An option on the wrong op would do nothing, and nobody would notice.
    #[test]
    fn an_option_of_another_op_is_refused() {
        let log = |git| json!({"log.read": {"git": git, "order": "date", "coloring": "branch"}});
        for (field, op) in [
            ("max_stdout_bytes", "git.stream"),
            ("max_stdout_bytes", "log.read"),
            ("delimiter", "git.run"),
            ("delimiter", "log.read"),
            ("max_line_bytes", "git.run"),
            ("max_line_bytes", "log.read"),
        ] {
            let mut git = fake_git("exit 0");
            git[field] = 1.into();
            let probe = run(&match op {
                "log.read" => log(git),
                op => json!({ op: git }),
            });
            let error = format!(r#"{{"kind":"invalid_message","fields":{{"field":"{field}"}}}}"#);
            assert_eq!(probe.end(), (2, error), "{op}");
        }
    }

    /// The `finished` items, each of which must be the last one before the final event.
    fn finished(probe: &Probe) -> Vec<Value> {
        let events = probe.events.lock().unwrap();
        let is_finished = |event: &Event| event.json.starts_with(r#"{"finished":"#);
        let found: Vec<_> = (events.iter().enumerate())
            .filter(|(_, event)| is_finished(event))
            .map(|(at, event)| {
                assert_eq!((at + 2, event.kind), (events.len(), 0));
                assert_eq!(event.bytes, b"");
                serde_json::from_str::<Value>(&event.json).unwrap()["finished"].take()
            })
            .collect();
        found
    }

    #[test]
    fn a_finished_git_is_reported_once() {
        let git = |script: &str| {
            let mut git = fake_git(script);
            git["cwd"] = "/usr/bin".into();
            git["report_finish"] = true.into();
            // `sh` takes it for its own name.
            git["args"].as_array_mut().unwrap().push("status".into());
            git
        };
        for op in ["git.run", "git.stream"] {
            for (script, exit_code, signal) in [
                ("echo out", 0, Value::Null),
                ("echo out; exit 3", 3, Value::Null),
                ("echo out; kill -TERM $$", 143, 15.into()),
            ] {
                let probe = run(&json!({ op: git(script) }));
                let reports = finished(probe);
                assert_eq!(reports.len(), 1);
                let ms = reports[0]["ms"].as_f64().unwrap();
                assert!(ms > 0.0 && ms < 30_000.0, "{ms}");
                let expected = json!({"verb": "status", "ms": ms, "folder": "bin",
                    "exit_code": exit_code, "signal": signal});
                assert_eq!(reports[0], expected);
                assert_eq!(probe.end().0, if exit_code == 0 { 1 } else { 2 });
            }

            let killed = |probe: &Probe| {
                let reports = finished(probe);
                assert_eq!(reports.len(), 1);
                assert_eq!(
                    (&reports[0]["exit_code"], &reports[0]["signal"]),
                    (&137.into(), &9.into())
                );
            };
            let mut timed = git("exec sleep 60");
            timed["timeout_ms"] = 100.into();
            let probe = run(&json!({ op: timed }));
            assert_eq!(probe.end().1, r#"{"kind":"timeout","fields":{}}"#);
            killed(probe);

            set_host();
            let probe = Probe {
                // Git runs now.
                on_request: Some(Box::new(|request, op, _| {
                    reply(request, 0, "{}");
                    hc_cancel(op);
                })),
                ..Probe::default()
            };
            let probe = probe.leak();
            let mut cancelled = git("exec yes");
            cancelled["report_start"] = true.into();
            start_op(&json!({ op: cancelled }).to_string(), &[], probe);
            assert_eq!(probe.end(), (2, CANCELLED.into()));
            killed(probe);

            // Not started, and not asked for.
            let mut missing = git("");
            missing["program"] = "/no/such/program".into();
            let probe = run(&json!({ op: missing }));
            let error: Value = serde_json::from_str(&probe.end().1).unwrap();
            assert_eq!(error["kind"], "launch_failed");
            assert!(finished(probe).is_empty());
            assert!(finished(run(&json!({ op: fake_git("exit 0") }))).is_empty());
        }

        // The options come before the verb.
        let mut log = git("");
        log["program"] = "/usr/bin/true".into();
        log["args"] = json!(["-c", "a=b"]);
        let log = json!({"log.read": {"git": log, "order": "date", "coloring": "branch"}});
        let probe = run(&log);
        assert_eq!(probe.end().0, 1);
        assert_eq!(finished(probe)[0]["verb"], "log");
    }

    /// Whatever the core says about a command: no argument, no value of the environment, no stdin, and no user part of a
    /// URL that git writes. Only the lines of a stream are git's output as it is, also with that user part.
    #[test]
    fn no_message_holds_a_secret() {
        const SECRETS: [&str; 5] = ["ARGUMENT", "VARIABLE", "INPUT", "PASSWORD", "FOLDER"];
        set_host();
        let url = "echo \"fatal: 'https://user:PASSWORD@host/x'\" >&2;";
        let check = |op: &str, script: &str, change: &dyn Fn(&mut Value)| {
            let probe = Probe {
                on_request: Some(Box::new(|request, _, json| {
                    assert!(json.starts_with(r#"{"process_started":{"pid":"#));
                    reply(request, 0, "{}");
                })),
                ..Probe::default()
            };
            let probe = probe.leak();
            let mut git = fake_git(&format!("{url} {script}"));
            let args = git["args"].as_array_mut().unwrap();
            args.extend(["verb".into(), "ARGUMENT".into()]);
            git["env"]["TOKEN"] = "VARIABLE".into();
            git["stdin"] = json!([0, 5]);
            git["report_start"] = true.into();
            git["report_finish"] = true.into();
            change(&mut git);
            let request = json!({ op: git }).to_string();
            start_op(&request, b"INPUT", probe);
            probe.end();
            for event in probe.events.lock().unwrap().iter() {
                let is_output = event.json.starts_with(r#"{"lines":"#);
                let bytes = String::from_utf8_lossy(&event.bytes);
                for secret in SECRETS {
                    assert!(
                        !event.json.contains(secret),
                        "{op} {script}: {}",
                        event.json
                    );
                    let may_hold = is_output && secret == "PASSWORD";
                    assert!(may_hold || !bytes.contains(secret), "{op} {script}");
                }
            }
            serde_json::from_str::<Value>(&probe.end().1).unwrap()
        };
        let keep = |_: &mut Value| {};
        for op in ["git.run", "git.stream"] {
            let done = check(op, "exit 0", &keep);
            assert_eq!(done["stderr_tail"], "fatal: 'https://host/x'\n");
            let failed = check(op, "echo Authentication failed >&2; exit 128", &keep);
            assert_eq!(failed["fields"]["class"], "auth");
            let tail = "fatal: 'https://host/x'\nAuthentication failed\n";
            assert_eq!(failed["fields"]["stderr_tail"], tail);
            let kind =
                |script, change: &dyn Fn(&mut Value)| check(op, script, change)["kind"].take();
            assert_eq!(kind("kill -KILL $$", &keep), "git_failed");
            let timeout = kind("exec sleep 60", &|git| git["timeout_ms"] = 200.into());
            assert_eq!(timeout, "timeout");
            // A path is an argument of the core.
            let launch = |field: &'static str, value: &'static str| {
                kind("", &move |git: &mut Value| git[field] = value.into())
            };
            assert_eq!(launch("program", "/no/FOLDER"), "launch_failed");
            assert_eq!(launch("cwd", "/no/FOLDER"), "launch_failed");
            assert_eq!(launch("program", "FOLDER/git"), "invalid_message");
            assert_eq!(launch("cwd", "FOLDER"), "invalid_message");
            assert_eq!(launch("stop_mode", "FOLDER"), "invalid_message");
            // Not possible in an argument or a variable.
            let zero = |git: &mut Value| git["args"][1] = "ARGUMENT\0".into();
            assert_eq!(kind("", &zero), "launch_failed");
            let zero = |git: &mut Value| git["env"]["TOKEN"] = "VARIABLE\0".into();
            assert_eq!(kind("", &zero), "launch_failed");
        }
        let limit = |git: &mut Value| git["max_stdout_bytes"] = 1.into();
        let error = check("git.run", "echo ARGUMENT", &limit);
        assert_eq!(error["kind"], "stdout_too_large");
    }

    // MARK: - Calls

    /// The status, the JSON and the bytes of a reply.
    fn call_core(request: &Value, bytes: &[u8]) -> (i32, String, Vec<u8>) {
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

    fn call_json(request: &Value) -> (i32, String) {
        let (status, json, bytes) = call_core(request, &[]);
        assert_eq!(bytes, b"");
        (status, json)
    }

    #[test]
    fn a_failure_can_be_classified_alone() {
        for (stderr, stdout, class) in [
            ("Host key verification failed.", "", "host_key"),
            ("index.lock: File exists", "", "index_lock"),
            ("[rejected]", "", "non_fast_forward"),
            ("", "CONFLICT (content)", "conflict"),
            ("Authentication failed", "", "auth"),
            ("", "", "other"),
        ] {
            let request = json!({"git.classify": {"stderr_tail": stderr, "stdout_tail": stdout}});
            let reply = format!(r#"{{"class":"{class}"}}"#);
            assert_eq!(call_json(&request), (0, reply));
        }
    }

    const NO_HANDLE: &str = r#"{"kind":"no_handle","fields":{}}"#;

    fn new_lane() -> u64 {
        let (status, json) = call_json(&json!({"lane.new": {}}));
        let lane: Value = serde_json::from_str(&json).unwrap();
        let lane = lane["lane"].as_u64().unwrap();
        assert_eq!((status, json), (0, format!(r#"{{"lane":{lane}}}"#)));
        lane
    }

    fn enter(lane: u64) -> (u64, bool) {
        let (status, json) = call_json(&json!({"lane.enter": {"lane": lane}}));
        let entered: Value = serde_json::from_str(&json).unwrap();
        let ticket = entered["ticket"].as_u64().unwrap();
        let ready = entered["ready"].as_bool().unwrap();
        let shape = format!(r#"{{"ticket":{ticket},"ready":{ready}}}"#);
        assert_eq!((status, json), (0, shape));
        (ticket, ready)
    }

    fn wait_in_lane(ticket: u64) -> (u64, &'static Probe) {
        let probe = Probe::default().leak();
        let request = json!({"lane.wait": {"ticket": ticket}}).to_string();
        (start_op(&request, &[], probe), probe)
    }

    #[test]
    fn a_lane_gives_the_turns_in_the_order_of_the_calls() {
        for _ in 0..20 {
            let lane = new_lane();
            let tickets: Vec<_> = (0..20).map(|_| enter(lane)).collect();
            // The tickets do not need it any longer.
            hc_release(lane);
            assert!(tickets[0].1 && !tickets[1..].iter().any(|(_, ready)| *ready));
            let waits = tickets
                .iter()
                .rev()
                .map(|(ticket, _)| wait_in_lane(*ticket));
            let mut waits: Vec<_> = waits.collect();
            waits.reverse();
            for (at, (ticket, _)) in tickets.iter().enumerate() {
                assert_eq!(waits[at].1.end(), (1, "{}".into()));
                let is_waiting =
                    |(_, probe): &(u64, &Probe)| probe.events.lock().unwrap().is_empty();
                assert!(waits[at + 1..].iter().all(is_waiting), "two at once");
                hc_release(*ticket);
            }
            assert_one_final_event(&waits);
        }
    }

    #[test]
    fn a_ticket_belongs_to_the_host_until_it_is_released() {
        let lane = new_lane();
        let [first, second, third] = [(); 3].map(|()| enter(lane).0);
        // A cancel ends the wait, not the place.
        let (op, probe) = wait_in_lane(second);
        thread::sleep(Duration::from_millis(20));
        hc_cancel(op);
        assert_eq!(probe.end(), (2, CANCELLED.into()));
        // A release ends the wait too.
        let (_, waiting) = wait_in_lane(third);
        thread::sleep(Duration::from_millis(20));
        hc_release(third);
        assert_eq!(waiting.end(), (2, NO_HANDLE.into()));

        let fourth = enter(lane).0;
        let (_, waiting) = wait_in_lane(fourth);
        hc_release(first);
        assert_eq!(wait_in_lane(second).1.end().0, 1);
        assert!(waiting.events.lock().unwrap().is_empty());
        hc_release(second);
        hc_release(second);
        assert_eq!(waiting.end(), (1, "{}".into()));
        hc_release(fourth);
        assert!(enter(lane).1);

        // Handles of another kind, or none.
        assert_eq!(wait_in_lane(second).1.end(), (2, NO_HANDLE.into()));
        assert_eq!(wait_in_lane(lane).1.end(), (2, NO_HANDLE.into()));
        for handle in [second, u64::MAX] {
            let request = json!({"lane.enter": {"lane": handle}});
            assert_eq!(call_json(&request), (1, NO_HANDLE.into()));
        }
    }

    #[test]
    fn a_cancel_that_meets_the_turn_leaks_no_place() {
        for round in 0..200 {
            let lane = new_lane();
            let [first, second, third] = [(); 3].map(|()| enter(lane).0);
            let (op, probe) = wait_in_lane(second);
            let (_, next) = wait_in_lane(third);
            thread::scope(|scope| {
                scope.spawn(|| {
                    thread::sleep(Duration::from_micros(round));
                    hc_cancel(op);
                });
                thread::sleep(Duration::from_micros(100));
                hc_release(first);
            });
            let (kind, json) = probe.end();
            assert!(kind == 1 || json == CANCELLED, "{json}");
            assert!(next.events.lock().unwrap().is_empty());
            hc_release(second);
            assert_eq!(next.end().0, 1);
            hc_release(third);
            hc_release(lane);
        }
    }

    const KEY: &str = "AAAAC3NzaC1lZDI1NTE5AAAAIOB+nUDtLwdFZYYsbnJH8/UNCVVeBQ4jTW1WUfpDDSw8";

    #[test]
    fn the_host_key_messages_keep_their_shape() {
        let host = json!({"name": "example.com", "port": 2222});
        let found = r#""host":{"name":"example.com","port":2222}"#;
        let tail = "No ED25519 host key is known for [example.com]:2222 and you";
        let request = json!({"hostkey.from_error": {"stderr_tail": tail}});
        let reply = format!(r#"{{{found},"key_changed":false}}"#);
        assert_eq!(call_json(&request), (0, reply));
        let request = json!({"hostkey.from_error": {"stderr_tail": "x has changed and you have"}});
        let reply = r#"{"host":null,"key_changed":true}"#;
        assert_eq!(call_json(&request), (0, reply.into()));

        let from_url = |url: &str, drives: bool| {
            call_json(&json!({"hostkey.from_url": {"url": url, "drives": drives}}))
        };
        let reply = from_url("ssh://git@Example.com:2222/x", true);
        assert_eq!(reply, (0, format!("{{{found}}}")));
        assert_eq!(from_url(r"C:\x", true), (0, r#"{"host":null}"#.into()));
        let reply = r#"{"host":{"name":"c","port":null}}"#;
        assert_eq!(from_url(r"C:\x", false), (0, reply.into()));

        let check = |host: Value| call_json(&json!({ "hostkey.check": host }));
        let reply = r#"{"known_hosts_name":"[example.com]:2222"}"#;
        assert_eq!(check(host.clone()), (0, reply.into()));
        let reply = r#"{"known_hosts_name":"example.com"}"#;
        assert_eq!(check(json!({"name": "example.com"})), (0, reply.into()));
        let error = r#"{"kind":"invalid_host","fields":{}}"#;
        assert_eq!(check(json!({"name": "a secret"})), (1, error.into()));
        let error = r#"{"kind":"invalid_port","fields":{}}"#;
        let request = json!({"name": "a", "port": 70000});
        assert_eq!(check(request), (1, error.into()));

        let line = format!("[example.com]:2222 ssh-ed25519 {KEY}");
        let add = |lines: Value, known_hosts: &[u8]| {
            let request = json!({"hostkey.addition": {"host": host, "lines": lines}});
            call_core(&request, known_hosts)
        };
        let added = format!("\n{line}\n").into_bytes();
        assert_eq!(add(json!([line]), b"# \xff"), (0, String::new(), added));
        let failed = |error: &str| (1, error.to_owned(), Vec::new());
        let error = failed(r#"{"kind":"no_keys","fields":{}}"#);
        assert_eq!(add(json!([]), b""), error);
        let error = failed(r#"{"kind":"key_changed","fields":{}}"#);
        assert_eq!(add(json!([line]), b"* ssh-ed25519 AAAA"), error);
        let error = failed(r#"{"kind":"invalid_message","fields":{"field":"lines"}}"#);
        assert_eq!(add(json!(["a secret"]), b""), error);
    }

    #[test]
    fn a_scan_gives_the_keys_of_the_host() {
        // The shell gets the arguments of `ssh-keyscan`, so it needs a script to stand in for that.
        let folder = env::temp_dir().join(format!("histq-ffi-keyscan-{}", process::id()));
        let _ = fs::remove_dir_all(&folder);
        fs::create_dir(&folder).unwrap();
        let program = folder.join("ssh-keyscan");
        let ran = folder.join("ran");
        let line = format!("[example.com]:2222 ssh-ed25519 {KEY}");
        let script = format!("#!/bin/sh\n: > '{}'\necho '{line}'\n", ran.display());
        fs::write(&program, script).unwrap();
        let mode = std::os::unix::fs::PermissionsExt::from_mode(0o700);
        fs::set_permissions(&program, mode).unwrap();
        let scan = |name: &str, port: i64, program: &std::path::Path| {
            run(&json!({"hostkey.scan": {
                "program": program,
                "cwd": "/",
                "env": {"PATH": "/usr/bin:/bin"},
                "stop_mode": "interrupt",
                "host": {"name": name, "port": port},
            }}))
            .end()
        };
        let refused = [
            scan("-oProxyCommand=x", 22, &program),
            scan("example.com", 0, &program),
        ];
        let has_run = ran.exists();
        let keys = scan("example.com", 2222, &program);
        let no_keys = scan("example.org", 2222, &program);
        fs::remove_dir_all(&folder).unwrap();
        let missing = scan("example.com", 2222, &program);

        let error = |kind: &str| (2, format!(r#"{{"kind":"{kind}","fields":{{}}}}"#));
        assert_eq!(refused, [error("invalid_host"), error("invalid_port")]);
        assert!(!has_run, "it ran for a refused host");
        let fingerprint = "SHA256:4r9GRfs8Y10BfeMYa4x+mfaBSsYXynVU7SJRrk6PebU";
        let expected = format!(
            r#"{{"keys":[{{"line":"{line}","type":"ssh-ed25519","fingerprint":"{fingerprint}"}}]}}"#
        );
        assert_eq!(keys, (1, expected));
        assert_eq!(no_keys, error("no_keys"));
        assert!(missing.1.starts_with(r#"{"kind":"launch_failed""#));
    }

    /// A new folder with the file `name` in it, which runs `script`.
    fn program(name: &str, script: &str) -> (PathBuf, String) {
        let folder = env::temp_dir().join(format!("histq-ffi-{name}-{}", process::id()));
        let _ = fs::remove_dir_all(&folder);
        fs::create_dir(&folder).unwrap();
        let program = folder.join(name);
        fs::write(&program, format!("#!/bin/sh\n{script}\n")).unwrap();
        let mode = std::os::unix::fs::PermissionsExt::from_mode(0o700);
        fs::set_permissions(&program, mode).unwrap();
        (folder, program.into_os_string().into_string().unwrap())
    }

    #[test]
    fn a_search_for_git_keeps_its_messages() {
        let (folder, git) = program("git", "echo \"git version $(cat \"$0.version\")\"");
        let find = |search: Value, on_unusable: &str| {
            let request =
                json!({"search": search, "on_unusable": on_unusable, "stop_mode": "kill_tree"});
            run(&json!({ "git.find": request })).end()
        };
        let set_version = |version| fs::write(format!("{git}.version"), version).unwrap();
        let in_folder = || json!({"folders": ["relative", folder]});
        let alone = || json!({"paths": [git]});

        set_version("2.39.5 (Apple Git-154)");
        let found = (1, format!(r#"{{"path":"{git}","version":[2,39,5]}}"#));
        assert_eq!(find(in_folder(), "stop"), found);
        assert_eq!(find(alone(), "next"), found);
        let missing = format!("{git}.missing");
        let search = json!({"paths": [missing, git]});
        assert_eq!(find(search.clone(), "next"), found);

        let error = |kind: &str, fields: &str| {
            let json = format!(r#"{{"kind":"{kind}","fields":{{{fields}}}}}"#);
            (2, json)
        };
        let not_executable = error("git_not_executable", &format!(r#""path":"{missing}""#));
        assert_eq!(find(search, "stop"), not_executable);
        set_version("2.35.1");
        let too_old = error("git_too_old", r#""version":[2,35,1]"#);
        assert_eq!(find(in_folder(), "next"), too_old);
        set_version("x");
        let unrecognized = error("git_unrecognized", r#""output":"git version x\n""#);
        assert_eq!(find(alone(), "stop"), unrecognized);
        fs::remove_dir_all(&folder).unwrap();
        assert_eq!(find(in_folder(), "next"), error("git_not_found", ""));
        let unknown = find(json!({"files": []}), "next").1;
        assert!(unknown.starts_with(r#"{"kind":"invalid_message""#));

        let version = |output: &str| call_json(&json!({"git.version": {"output": output}}));
        let reply = r#"{"version":[2,45,0]}"#;
        assert_eq!(
            version("git version 2.45.0.windows.1"),
            (0, reply.to_owned())
        );
        assert_eq!(version("git"), (0, r#"{"version":null}"#.into()));
    }

    #[test]
    fn the_windows_folders_keep_their_messages() {
        let places = json!({
            "path": r"C:\a;;b",
            "program_files": r"C:\P",
            "program_files_x86": r"C:\X",
            "local_app_data": r"C:\L",
            "user_profile": r"C:\U",
        });
        let folders = [
            r"C:\a",
            "b",
            r"C:\P\Git\cmd",
            r"C:\X\Git\cmd",
            r"C:\L\Programs\Git\cmd",
            r"C:\U\scoop\apps\git\current\cmd",
        ];
        let reply = |folders: &[&str]| (0, json!({ "folders": folders }).to_string());
        let request = json!({ "git.windows_folders": places });
        assert_eq!(call_json(&request), reply(&folders));
        let request = json!({"git.windows_folders": {"path": null}});
        assert_eq!(call_json(&request), reply(&[]));

        let request =
            json!({"ssh.windows_folders": {"system_root": r"C:\W", "git": r"C:\G\cmd\git.exe"}});
        let folders = [r"C:\W\System32\OpenSSH", r"C:\G\usr\bin"];
        assert_eq!(call_json(&request), reply(&folders));
        let request = json!({"ssh.windows_folders": {"system_root": null, "git": null}});
        assert_eq!(call_json(&request), reply(&[]));
    }

    /// Of the environment that the shell prints, only the PATH comes out, whatever happens.
    #[test]
    fn a_login_shell_tells_only_its_path() {
        let ask = |name: &str, script: &str| {
            let (folder, shell) = program(name, script);
            let env = json!({"SHELL": shell, "PATH": "/usr/bin:/bin", "TOKEN": "VARIABLE"});
            let probe = Probe::default().leak();
            let request = json!({"login_shell.path": {"env": env}}).to_string();
            (folder, start_op(&request, &[], probe), probe)
        };
        for (name, script, reply) in [
            (
                "shell-good",
                r#"[ "$TOKEN" = VARIABLE ] && eval "$2""#,
                r#"{"path":"/usr/bin:/bin"}"#,
            ),
            (
                "shell-bad",
                "echo __BEGIN__; env | grep -v ^PATH; exit 1",
                r#"{"path":null}"#,
            ),
        ] {
            let (folder, _, probe) = ask(name, script);
            assert_eq!(probe.end(), (1, reply.into()));
            assert_eq!(probe.events.lock().unwrap().len(), 1);
            fs::remove_dir_all(folder).unwrap();
        }
        let (folder, op, probe) = ask("shell-slow", "exec sleep 60");
        hc_cancel(op);
        assert_eq!(probe.end(), (2, CANCELLED.into()));
        fs::remove_dir_all(folder).unwrap();

        let call = |name: &str, path: &str| call_json(&json!({ name: {"path": path} }));
        let valid = |is_valid| (0, format!(r#"{{"valid":{is_valid}}}"#));
        assert_eq!(call("login_shell.is_valid", "/a:/b"), valid(true));
        assert_eq!(call("login_shell.is_valid", "/a\0:/b"), valid(false));
        let merged = r#"{"path":"/a:/opt/homebrew/bin:/usr/local/bin"}"#;
        assert_eq!(call("login_shell.merged", ".:/a:/a"), (0, merged.into()));
    }
}
