//! The ops on code hosts over the C interface, with a host app that answers by hand: no network. What they ask and how it
//! is answered, that no secret leaves the byte sections, and that nobody waits for ever.

mod host;

use std::ffi::c_void;
use std::sync::{Arc, Condvar, Mutex, Once};
use std::time::Duration;
use std::{panic, ptr, thread};

use histq_core::base::hosts::HostingKind;
use histq_core::hosting::cache::{AccountKey, Cache, RepositoryKey};
use histq_core::hosting::http::{
    ApiUrl, Authorization, Body, Field, Loaded, Method, Request, load,
};
use histq_core::hosting::{
    HostText, HostingError, HostingHost, Kind, Secret, SharedLoads, in_parallel,
};
use histq_ffi::hosting::{RunsLoads, hosting, new_loads_handle};
use histq_ffi::{
    Error, HcMessage, Message, Op, hc_cancel, hc_host_reply, hc_release, hc_set_host, start,
};
use host::{CANCELLED, ON_EVENT, Probe, call_core, copy, start_op, view};
use serde_json::{Value, json};

/// Made up. The tests look for it where it must never be.
const TOKEN: &str = "a-made-up-token-of-no-known-shape";
const REFRESH: &str = "a-made-up-refresh-token";

// MARK: - The host app

/// One request of an op.
struct Asked {
    request: u64,
    json: Value,
    bytes: Vec<u8>,
}

impl Asked {
    fn kind(&self) -> &str {
        self.json.as_object().unwrap().keys().next().unwrap()
    }

    fn part(&self, span: &Value) -> &str {
        let [start, length] = [0, 1].map(|at| span[at].as_u64().unwrap() as usize);
        str::from_utf8(&self.bytes[start..start + length]).unwrap()
    }

    fn answer(&self, json: &Value, bytes: &str) {
        self.reply(0, json, bytes);
    }

    fn fail(&self, error: &Value) {
        self.reply(1, error, "");
    }

    fn reply(&self, status: i32, json: &Value, bytes: &str) {
        let json = json.to_string();
        let message = view(&json, bytes.as_bytes());
        // SAFETY: a valid message.
        unsafe { hc_host_reply(self.request, status, &raw const message) };
    }
}

/// An op and what it has asked, oldest first. Never freed, as its `Probe`.
struct Running {
    probe: Probe,
    asked: Mutex<Vec<Asked>>,
    changed: Condvar,
}

static RUNNING: Mutex<Vec<(usize, &'static Running)>> = Mutex::new(Vec::new());

unsafe extern "C" fn on_ask(
    _: *mut c_void,
    request: u64,
    _: u64,
    op_context: *mut c_void,
    message: *const HcMessage,
) {
    // SAFETY: valid during the callback.
    let (json, bytes) = unsafe { copy(message) };
    let running = RUNNING.lock().unwrap();
    let of_op = running
        .iter()
        .find(|(probe, _)| *probe == op_context.addr());
    let running = of_op.unwrap().1;
    let asked = Asked {
        request,
        json: serde_json::from_str(&json).unwrap(),
        bytes,
    };
    running.asked.lock().unwrap().push(asked);
    running.changed.notify_all();
}

/// The panics that go to stderr.
static PRINTED: Mutex<String> = Mutex::new(String::new());

/// Before the first call of any test.
fn set_host() {
    static HOST: Once = Once::new();
    HOST.call_once(|| {
        // Before the core sets its own, which calls this one for a panic that it does not keep quiet.
        let default = panic::take_hook();
        panic::set_hook(Box::new(move |info| {
            PRINTED.lock().unwrap().push_str(&info.to_string());
            default(info);
        }));
        // SAFETY: a function, and no context.
        assert_eq!(unsafe { hc_set_host(Some(on_ask), ptr::null_mut()) }, 0);
    });
}

impl Running {
    fn new() -> &'static Self {
        set_host();
        let running: &'static Self = Box::leak(Box::new(Self {
            probe: Probe::default(),
            asked: Mutex::default(),
            changed: Condvar::new(),
        }));
        let context = running.probe.context().addr();
        RUNNING.lock().unwrap().push((context, running));
        running
    }

    /// The next request of this kind.
    fn next(&self, kind: &str) -> Asked {
        let asked = self.asked.lock().unwrap();
        let has = |asked: &mut Vec<Asked>| !asked.iter().any(|asked| asked.kind() == kind);
        let wait = self
            .changed
            .wait_timeout_while(asked, Duration::from_secs(20), has);
        let (mut asked, timeout) = wait.unwrap();
        assert!(!timeout.timed_out(), "no request {kind}");
        let at = asked.iter().position(|asked| asked.kind() == kind);
        asked.remove(at.unwrap())
    }

    fn end(&self) -> (i32, Value, String) {
        self.probe.end();
        let events = self.probe.events.lock().unwrap();
        let last = events.last().unwrap();
        let bytes = String::from_utf8(last.bytes.clone()).unwrap();
        (last.kind, serde_json::from_str(&last.json).unwrap(), bytes)
    }

    /// The error that the op ends with.
    fn error(&self) -> Value {
        let (kind, error, bytes) = self.end();
        assert_eq!((kind, bytes.as_str()), (2, ""), "{error}");
        error
    }

    fn items(&self) -> Vec<Value> {
        let events = self.probe.events.lock().unwrap();
        let items = events.iter().filter(|event| event.kind == 0);
        items
            .map(|item| serde_json::from_str(&item.json).unwrap())
            .collect()
    }

    /// Nothing tells from outside that an op waits for the load of another, so this gives it time.
    fn assert_asks_nothing(&self) {
        thread::sleep(Duration::from_millis(200));
        assert!(self.asked.lock().unwrap().is_empty());
    }

    /// Everything that the host app was told, but for the byte sections.
    fn told(&self) -> String {
        let events = self.probe.events.lock().unwrap();
        events.iter().map(|event| event.json.as_str()).collect()
    }
}

/// Starts an op of the tests' own.
fn run(
    run: impl FnOnce(&Op) -> Result<Value, HostingError> + Send + 'static,
) -> (&'static Running, u64) {
    let running = Running::new();
    let run = |op: &Op, _| Ok::<_, Error>(Message::new(&run(op)?, Vec::new()));
    let request = HcMessage::EMPTY;
    // SAFETY: a context that is never freed.
    let id = unsafe { start(&raw const request, ON_EVENT, running.probe.context(), run) };
    assert_ne!(id, 0);
    (running, id)
}

fn start_core_op(request: &Value, bytes: &str) -> (&'static Running, u64) {
    let running = Running::new();
    let id = start_op(&request.to_string(), bytes.as_bytes(), &running.probe);
    (running, id)
}

fn url(path: &str) -> ApiUrl {
    ApiUrl::parse(&format!("https://code.example{path}")).unwrap()
}

fn get(path: &str) -> Request {
    let headers = vec![("Accept", "application/json".into())];
    let bearer = Authorization::bearer(&Secret::new(TOKEN)).unwrap_or_else(|_| unreachable!());
    Request::new(Method::Get, url(path), url("/"), headers).authorized(Some(bearer))
}

/// The body of the answer.
fn read(
    host: &dyn HostingHost,
    loaded: &mut Vec<Loaded>,
    path: &str,
) -> Result<String, HostingError> {
    let answer = load(host, loaded, &get(path))?;
    Ok(String::from_utf8(answer.body).unwrap())
}

fn ok() -> Value {
    json!({"status": 200, "headers": []})
}

// MARK: - Requests

#[test]
fn a_request_has_its_secrets_only_in_the_byte_section() {
    let (app, _) = run(|op| {
        let form = Body::form(&[
            ("grant_type", Field::Plain("refresh_token")),
            ("refresh_token", Field::Secret(&Secret::new(REFRESH))),
        ]);
        let bearer = Authorization::bearer(&Secret::new(TOKEN))?;
        let request = Request::new(Method::Post, url("/oauth/token"), url("/oauth"), Vec::new());
        let request = request.authorized(Some(bearer)).with_body(form);
        let answer = hosting(op, |host, loaded| load(host, loaded, &request))?;
        Ok(
            json!({"status": answer.status, "link": answer.header("link"), "length": answer.body.len()}),
        )
    });
    let first = app.next("http");
    let hop = &first.json["http"];
    let authorization = format!("Bearer {TOKEN}");
    let form = format!("grant_type=refresh_token&refresh_token={REFRESH}");
    assert_eq!(
        *hop,
        json!({
            "load": hop["load"],
            "method": "POST",
            "url": "https://code.example/oauth/token",
            "origin": "https://code.example",
            "headers": [["Content-Type", "application/x-www-form-urlencoded"]],
            "authorization": [0, authorization.len()],
            "body": [authorization.len(), form.len()],
        })
    );
    assert_eq!(first.part(&hop["authorization"]), authorization);
    assert_eq!(first.part(&hop["body"]), form);

    // The host app tells where a redirect leads, and the core asks for it with the same number.
    let target = "https://code.example/oauth/token/new";
    first.answer(
        &json!({"status": 303, "headers": [], "redirect": target}),
        "",
    );
    let second = app.next("http");
    let hop = &second.json["http"];
    assert_eq!(hop["load"], first.json["http"]["load"]);
    assert_eq!(hop["method"], "GET");
    assert_eq!(hop["url"], target);
    assert_eq!(hop["body"], Value::Null);
    second.answer(&json!({"status": 200, "headers": [["Link", "<x>"]]}), "é");
    // A second answer does nothing.
    second.answer(&json!({"status": 500, "headers": []}), "");
    let (kind, answer, _) = app.end();
    assert_eq!(
        (kind, answer),
        (1, json!({"status": 200, "link": "<x>", "length": 2}))
    );
    // Once for the request and its redirect, before the end.
    let loaded = json!({"loaded": {
        "load": hop["load"],
        "method": "POST",
        "url": "https://code.example/oauth/token",
        "status": 200,
    }});
    assert_eq!(app.items(), [loaded]);
}

#[test]
fn a_token_crosses_in_the_byte_section_and_an_answer_must_name_it() {
    // The rejected token, the answer and its bytes, and what the op gets.
    let rows = [
        (
            None,
            json!({"token": [0, TOKEN.len()]}),
            TOKEN,
            json!({"token": TOKEN}),
        ),
        (
            Some("old"),
            json!({"token": [1, 3]}),
            "-new-",
            json!({"token": "new"}),
        ),
        (None, json!({"token": null}), "", json!({"token": null})),
        // Not taken for an account without a token.
        (None, json!({}), "", json!({"error": "invalid_message"})),
        (
            None,
            json!({"token": [0, 9]}),
            "short",
            json!({"error": "invalid_message"}),
        ),
    ];
    for (rejected, answer, bytes, expected) in rows {
        let (app, _) = run(move |op| {
            let rejected = rejected.map(Secret::new);
            let token = hosting(op, |host, _| host.token(rejected.as_ref()));
            Ok(match token {
                Ok(token) => json!({"token": token.as_ref().map(Secret::expose)}),
                Err(error) => json!({"error": error.text()}),
            })
        });
        let asked = app.next("token");
        let span = rejected.map(|token| [0, token.len()]);
        assert_eq!(asked.json, json!({"token": {"rejected": span}}));
        assert_eq!(asked.bytes, rejected.unwrap_or("").as_bytes());
        asked.answer(&answer, bytes);
        assert_eq!(app.end().1, expected);
    }
}

#[test]
fn a_cancel_ends_what_the_host_app_holds() {
    type Ask = fn(&dyn HostingHost) -> Result<(), HostingError>;
    let rows: [(&str, Ask); 3] = [
        ("http", |host| read(host, &mut Vec::new(), "/").map(drop)),
        ("token", |host| host.token(None).map(drop)),
        ("wait", |host| host.wait(5000)),
    ];
    for (kind, ask) in rows {
        let (app, id) = run(move |op| hosting(op, |host, _| ask(host)).map(|()| json!({})));
        let asked = app.next(kind);
        hc_cancel(id);
        assert_eq!(app.error().to_string(), sorted(CANCELLED));
        // Too late, which does nothing.
        asked.answer(&ok(), "");
    }
    let (app, _) = run(|op| hosting(op, |host, _| host.wait(5000)).map(|()| json!({})));
    let asked = app.next("wait");
    assert_eq!(asked.json, json!({"wait": {"milliseconds": 5000}}));
    asked.answer(&json!({}), "");
    assert_eq!(app.end().0, 1);
}

/// As `Value` prints it.
fn sorted(json: &str) -> String {
    serde_json::from_str::<Value>(json).unwrap().to_string()
}

// MARK: - Errors

#[test]
fn an_error_of_the_host_app_comes_back_with_its_number_and_class() {
    let rows = [
        (
            json!({"kind": "host_error", "fields": {"id": 7, "class": "hosting", "kind": "http", "status": 400,
                "text": "bad"}}),
            json!({"kind": "host_error", "fields": {"id": 7, "class": "hosting", "kind": "http", "status": 400,
                "text": "bad"}}),
        ),
        (
            json!({"kind": "host_error", "fields": {"id": 8, "class": "cancelled", "text": "gone"}}),
            json!({"kind": "host_error", "fields": {"id": 8, "class": "cancelled", "text": "gone"}}),
        ),
        // One that the host app does not keep: it shows the text.
        (
            json!({"kind": "no_host", "fields": {}}),
            json!({"kind": "host_error", "fields": {"id": 0, "class": "other", "text": "no_host"}}),
        ),
        (
            json!({"kind": "host_error", "fields": {"class": "hosting"}}),
            json!({"kind": "host_error", "fields": {"id": 0, "class": "other", "text": "host_error"}}),
        ),
        (
            json!({"kind": "cancelled"}),
            json!({"kind": "cancelled", "fields": {}}),
        ),
    ];
    for (answer, expected) in rows {
        let (app, _) =
            run(|op| hosting(op, |host, loaded| read(host, loaded, "/")).map(Value::from));
        app.next("http").fail(&answer);
        assert_eq!(app.error(), expected);
        assert_eq!(app.items()[0]["loaded"]["status"], 0);
    }
}

#[test]
fn a_hosting_error_has_the_fields_of_its_kind() {
    let text = HostText::new("why", &[]);
    let rows = [
        (HostingError::Unauthorized, json!({"kind": "unauthorized"})),
        (
            HostingError::Forbidden(text.clone()),
            json!({"kind": "forbidden", "text": "why"}),
        ),
        (
            HostingError::Http {
                status: 502,
                message: text,
            },
            json!({"kind": "http", "status": 502, "text": "why"}),
        ),
        (
            HostingError::RateLimited {
                resets_at: Some(5000),
            },
            json!({"kind": "rate_limited", "resets_at": 5000}),
        ),
        (
            HostingError::RateLimited { resets_at: None },
            json!({"kind": "rate_limited"}),
        ),
        (
            HostingError::SecondaryRateLimited {
                retry_after_seconds: Some(30),
            },
            json!({"kind": "secondary_rate_limited", "retry_after_seconds": 30}),
        ),
    ];
    for (error, fields) in rows {
        let (app, _) = run(|_| Err(error));
        assert_eq!(
            app.error(),
            json!({"kind": "hosting_failed", "fields": fields})
        );
    }
}

/// A host app that answers with the secrets it was given, in every place where an answer has room for one.
#[test]
fn no_error_item_or_panic_shows_a_secret() {
    type Ask = fn(&dyn HostingHost, &mut Vec<Loaded>) -> Result<(), HostingError>;
    let http: Ask = |host, loaded| {
        let form = Body::form(&[("refresh_token", Field::Secret(&Secret::new(REFRESH)))]);
        let request = Request::new(Method::Post, url("/"), url("/"), Vec::new());
        let bearer = Authorization::bearer(&Secret::new(TOKEN))?;
        let request = request.authorized(Some(bearer)).with_body(form);
        let answer = load(host, loaded, &request)?;
        Err(request.failure(&answer))
    };
    let token: Ask = |host, _| {
        let rejected = Secret::new(TOKEN);
        host.token(Some(&rejected)).map(drop)
    };
    let panics: Ask = |host, _| {
        let token = host.token(None)?;
        panic!("{}", token.as_ref().map_or("", Secret::expose));
    };
    let both = format!("{TOKEN} and {REFRESH}");
    let body = json!({"message": both}).to_string();
    for (kind, ask) in [("http", http), ("token", token)] {
        let errors = [
            json!({"kind": TOKEN, "fields": {}}),
            json!({"kind": "host_error", "fields": {"id": 1, "class": "other", "text": TOKEN}}),
            json!({"kind": "host_error", "fields": {"id": 1, "class": TOKEN, "kind": TOKEN, "text": TOKEN}}),
            json!({"kind": "host_error", "fields": {"class": TOKEN, "text": TOKEN}}),
            json!({"kind": "invalid_message", "fields": {"field": TOKEN}}),
        ];
        for error in errors {
            let (app, _) = run(move |op| hosting(op, ask).map(|()| json!({})));
            app.next(kind).fail(&error);
            app.error();
            assert!(
                !app.told().contains(TOKEN),
                "{kind} {error}: {}",
                app.told()
            );
        }
    }
    let answers = [
        json!({"status": 403, "headers": []}),
        json!({"status": 200, "headers": [[TOKEN, TOKEN]], "other": TOKEN}),
        json!({"status": TOKEN, "headers": []}),
        json!({TOKEN: 1}),
    ];
    for answer in answers {
        let (app, _) = run(move |op| hosting(op, http).map(|()| json!({})));
        app.next("http").answer(&answer, &body);
        app.error();
        let told = app.told();
        assert!(
            !told.contains(TOKEN) && !told.contains(REFRESH),
            "{answer}: {told}"
        );
    }
    let (app, _) = run(move |op| hosting(op, panics).map(|()| json!({})));
    app.next("token")
        .answer(&json!({"token": [0, TOKEN.len()]}), TOKEN);
    assert_eq!(app.error()["kind"], "panic");
    assert!(!app.told().contains(TOKEN));
    // The same on a thread of a group, whose panic goes on in the op.
    let in_group: Ask = |host, loaded| {
        in_parallel(host, loaded, 1, 1, |_, _, _| -> Result<(), _> {
            panic!("{TOKEN}")
        })
        .map(drop)
    };
    let (app, _) = run(move |op| hosting(op, in_group).map(|()| json!({})));
    assert_eq!(app.error()["kind"], "panic");
    assert!(!app.told().contains(TOKEN));
    assert!(!PRINTED.lock().unwrap().contains(TOKEN));
}

// MARK: - Parallel reads and shared loads

const PATHS: [&str; 4] = ["/a", "/b", "/c", "/d"];

#[test]
fn the_first_failure_drops_the_other_requests_at_once() {
    let (app, _) = run(|op| {
        let pages = hosting(op, |host, loaded| {
            in_parallel(host, loaded, 4, 4, |host, loaded, at| {
                read(host, loaded, PATHS[at])
            })
        });
        // The op goes on: what it asks now is not dropped.
        assert_eq!(pages.unwrap_err().kind(), Some(Kind::NotFound));
        hosting(op, |host, loaded| read(host, loaded, "/after")).map(Value::from)
    });
    let asked: Vec<_> = (0..4).map(|_| app.next("http")).collect();
    asked[2].answer(&json!({"status": 200, "headers": []}), "done");
    asked[1].fail(
        &json!({"kind": "host_error", "fields": {"id": 1, "class": "hosting", "kind": "not_found",
        "text": ""}}),
    );
    // Nobody answers the other two.
    app.next("http").answer(&ok(), "after");
    assert_eq!(app.end().1, json!("after"));
}

/// A client whose ops read one shared load.
#[derive(Default)]
struct Client(SharedLoads<String, &'static str>);

impl Client {
    fn read(&self, host: &dyn HostingHost) -> Result<String, HostingError> {
        let start = |load| host.start_load(load);
        self.0
            .join("/shared", host.cancel_token(), || "/shared", start)
    }

    /// An op that reads it.
    fn caller(self: &Arc<Self>) -> (&'static Running, u64) {
        let client = self.clone();
        run(move |op| hosting(op, |host, _| client.read(host)).map(Value::from))
    }
}

impl RunsLoads for Client {
    fn run_load(&self, op: &Op, load: u64) -> bool {
        self.0.run(load, |path| {
            let body = hosting(op, |host, loaded| read(host, loaded, path))?;
            assert_ne!(body, "panic");
            Ok(body)
        })
    }
}

/// As the apps do it: an op of its own, started before the answer.
fn start_load(asked: &Asked, handle: u64) -> &'static Running {
    let load = &asked.json["start_load"]["load"];
    let request = json!({"hosting.load": {"handle": handle, "load": load}});
    let (running, _) = start_core_op(&request, "");
    asked.answer(&json!({}), "");
    running
}

#[test]
fn a_caller_that_gives_up_leaves_the_shared_load_to_the_others() {
    for is_starting in [true, false] {
        let client = Arc::new(Client::default());
        let handle = new_loads_handle(client.clone());
        let (first, first_id) = client.caller();
        let asked = first.next("start_load");
        let (second, _) = client.caller();
        second.assert_asks_nothing();
        let load = if is_starting {
            // No cancel reaches the request: the second caller waits for the load too.
            hc_cancel(first_id);
            start_load(&asked, handle)
        } else {
            let load = start_load(&asked, handle);
            hc_cancel(first_id);
            load
        };
        assert_eq!(first.error()["kind"], "cancelled");
        load.next("http").answer(&ok(), "shared");
        assert_eq!(second.end().1, json!("shared"));
        assert_eq!(load.end().0, 1);
        // One read for both, which the op of the load tells.
        assert_eq!(load.items().len(), 1);
        assert!(second.items().is_empty());
        hc_release(handle);
    }
}

#[test]
fn a_shared_load_that_ends_badly_wakes_all_who_wait() {
    let stopped = json!({"kind": "hosting_failed", "fields": {"kind": "transport", "text": "the shared load stopped"}});
    let down = json!({"id": 1, "class": "hosting", "kind": "transport", "text": "down"});
    let down = json!({"kind": "host_error", "fields": down});
    for (is_panic, expected) in [(false, &down), (true, &stopped)] {
        let client = Arc::new(Client::default());
        let handle = new_loads_handle(client.clone());
        let (first, _) = client.caller();
        let asked = first.next("start_load");
        let (second, _) = client.caller();
        second.assert_asks_nothing();
        let load = start_load(&asked, handle);
        let hop = load.next("http");
        if is_panic {
            hop.answer(&ok(), "panic");
        } else {
            hop.fail(&down);
        }
        for caller in [first, second] {
            assert_eq!(caller.error(), *expected);
        }
        load.end();
        hc_release(handle);
    }

    // One that the host app cannot start.
    let client = Arc::new(Client::default());
    let (first, _) = client.caller();
    let asked = first.next("start_load");
    let (second, _) = client.caller();
    second.assert_asks_nothing();
    asked.fail(&json!({"kind": "no_host", "fields": {}}));
    for caller in [first, second] {
        assert_eq!(caller.error()["fields"]["text"], "no_host");
    }
}

#[test]
fn a_load_that_is_gone_or_runs_already_is_refused() {
    let client = Arc::new(Client::default());
    let handle = new_loads_handle(client.clone());
    let (caller, _) = client.caller();
    let asked = caller.next("start_load");
    let load = start_load(&asked, handle);
    let hop = load.next("http");
    let id = &asked.json["start_load"]["load"];
    let rows = [
        (
            handle,
            id,
            json!({"kind": "invalid_message", "fields": {"field": "load"}}),
        ),
        (
            handle,
            &json!(0),
            json!({"kind": "invalid_message", "fields": {"field": "load"}}),
        ),
        (0, id, json!({"kind": "no_handle", "fields": {}})),
    ];
    for (handle, id, expected) in rows {
        let request = json!({"hosting.load": {"handle": handle, "load": id}});
        let (again, _) = start_core_op(&request, "");
        assert_eq!(again.error(), expected);
    }
    hop.answer(&ok(), "shared");
    assert_eq!(caller.end().1, json!("shared"));
    hc_release(handle);
}

#[test]
fn a_write_while_a_load_starts_leaves_nobody_waiting() {
    let client = Arc::new(Client::default());
    let handle = new_loads_handle(client.clone());
    let (first, _) = client.caller();
    let asked = first.next("start_load");
    client.0.forget_all();
    let (fresh, _) = client.caller();
    let asked_fresh = fresh.next("start_load");
    start_load(&asked, handle).next("http").answer(&ok(), "old");
    assert_eq!(first.end().1, json!("old"));
    start_load(&asked_fresh, handle)
        .next("http")
        .answer(&ok(), "new");
    assert_eq!(fresh.end().1, json!("new"));
    hc_release(handle);
}

/// Of two parallel reads, one waits for a shared load.
#[test]
fn a_cancel_and_a_failing_sibling_wake_a_read_that_waits_for_a_shared_load() {
    for (sibling_fails, is_starting) in [(true, false), (true, true), (false, false), (false, true)]
    {
        let client = Arc::new(Client::default());
        let handle = new_loads_handle(client.clone());
        let reader = client.clone();
        let (group, id) = run(move |op| {
            let read = |host: &dyn HostingHost, loaded: &mut Vec<Loaded>, at| {
                if at == 0 {
                    read(host, loaded, "/a")
                } else {
                    reader.read(host)
                }
            };
            hosting(op, |host, loaded| in_parallel(host, loaded, 2, 2, read)).map(|_| json!({}))
        });
        let sibling = group.next("http");
        let asked = group.next("start_load");
        let (other, _) = client.caller();
        other.assert_asks_nothing();
        let stop = || {
            if sibling_fails {
                let fields = json!({"id": 1, "class": "hosting", "kind": "not_found", "text": ""});
                sibling.fail(&json!({"kind": "host_error", "fields": fields}));
            } else {
                hc_cancel(id);
            }
        };
        // The request to start the load belongs to all who wait for it: it is still open after the stop.
        let load = if is_starting {
            stop();
            group.assert_asks_nothing();
            start_load(&asked, handle)
        } else {
            let load = start_load(&asked, handle);
            stop();
            load
        };
        let expected = if sibling_fails {
            "host_error"
        } else {
            "cancelled"
        };
        assert_eq!(group.error()["kind"], expected);
        load.next("http").answer(&ok(), "shared");
        assert_eq!(other.end().1, json!("shared"));
        hc_release(handle);
    }
}

// MARK: - The device flow

fn flow(kind: &str) -> Value {
    json!({"kind": kind, "host": "code.example", "base_path": [], "client_id": "client"})
}

#[test]
fn a_sign_in_crosses_with_its_secrets_in_the_byte_sections() {
    let request =
        json!({"hosting.device.start": {"flow": flow("github"), "scopes": ["repo", "workflow"]}});
    let (app, _) = start_core_op(&request, "");
    let asked = app.next("http");
    assert_eq!(
        asked.json["http"]["url"],
        "https://code.example/login/device/code"
    );
    assert_eq!(asked.bytes, b"client_id=client&scope=repo%20workflow");
    let code = json!({"device_code": TOKEN, "user_code": "ABCD-1234", "expires_in": 900, "interval": 5,
        "verification_uri": "https://code.example/login/device"});
    asked.answer(&ok(), &code.to_string());
    let (kind, reply, bytes) = app.end();
    let expected = json!({"device_code": [0, TOKEN.len()], "user_code": "ABCD-1234", "expires_in": 900, "interval": 5,
        "verification_uri": "https://code.example/login/device", "verification_uri_complete": null});
    assert_eq!((kind, reply, bytes.as_str()), (1, expected, TOKEN));
    assert!(!app.told().contains(TOKEN));

    let request = json!({"hosting.device.wait": {"flow": flow("gitlab"), "device_code": [0, TOKEN.len()],
        "expires_in": 9_000_000_000_i64, "interval": -1}});
    let (app, _) = start_core_op(&request, TOKEN);
    let wait = app.next("wait");
    assert_eq!(wait.json, json!({"wait": {"milliseconds": 1000}}));
    wait.answer(&json!({}), "");
    let asked = app.next("http");
    assert_eq!(
        asked.json["http"]["url"],
        "https://code.example/oauth/token"
    );
    assert!(!asked.json.to_string().contains(TOKEN));
    let pending = json!({"error": "authorization_pending"});
    asked.answer(&json!({"status": 400, "headers": []}), &pending.to_string());
    // An item comes as its request ends, not at the end of a sign-in that takes minutes.
    let wait = app.next("wait");
    assert_eq!(app.items().len(), 1);
    wait.answer(&json!({}), "");
    let tokens = json!({"access_token": TOKEN, "refresh_token": REFRESH, "expires_in": 7200});
    app.next("http").answer(&ok(), &tokens.to_string());
    let (kind, reply, bytes) = app.end();
    let expected = json!({"access_token": [0, TOKEN.len()], "refresh_token": [TOKEN.len(), REFRESH.len()],
        "expires_in": 7200});
    assert_eq!((kind, reply), (1, expected));
    assert_eq!(bytes, format!("{TOKEN}{REFRESH}"));
    assert!(!app.told().contains(TOKEN));
}

#[test]
fn a_failed_sign_in_tells_why_without_a_secret() {
    let wait = json!({"hosting.device.wait": {"flow": flow("github"), "device_code": [0, TOKEN.len()],
        "expires_in": 900, "interval": 5}});
    let failed = |fields| json!({"kind": "device_flow_failed", "fields": fields});
    let rows = [
        (
            json!({"error": "expired_token"}),
            failed(json!({"reason": "expired"})),
        ),
        (
            json!({"error": "access_denied"}),
            failed(json!({"reason": "access_denied"})),
        ),
        (
            json!({"error": "device_flow_disabled", "error_description": format!("no {TOKEN}")}),
            failed(
                json!({"reason": "failed", "code": "device_flow_disabled", "description": "no [redacted]"}),
            ),
        ),
        (
            json!({"error": TOKEN}),
            failed(json!({"reason": "failed", "code": "[redacted]", "description": null})),
        ),
    ];
    for (answer, expected) in rows {
        let (app, _) = start_core_op(&wait, TOKEN);
        app.next("wait").answer(&json!({}), "");
        app.next("http").answer(&ok(), &answer.to_string());
        assert_eq!(app.error(), expected);
    }

    let renew = json!({"hosting.device.refresh": {"flow": flow("gitlab"), "refresh_token": [0, REFRESH.len()]}});
    let (app, _) = start_core_op(&renew, REFRESH);
    let asked = app.next("http");
    assert_eq!(
        asked.bytes,
        format!("client_id=client&grant_type=refresh_token&refresh_token={REFRESH}").as_bytes()
    );
    asked.answer(
        &json!({"status": 400, "headers": []}),
        &json!({"error": REFRESH}).to_string(),
    );
    let expected = json!({"kind": "http", "status": 400, "text": "[redacted]"});
    assert_eq!(
        app.error(),
        json!({"kind": "hosting_failed", "fields": expected})
    );

    // A request that cannot be read asks for nothing.
    for (kind, span) in [("gitlab", [0, 9]), ("other", [0, 2])] {
        let renew = json!({"hosting.device.refresh": {"flow": flow(kind), "refresh_token": span}});
        let (app, _) = start_core_op(&renew, "no");
        assert_eq!(app.error()["kind"], "invalid_message");
    }
}

// MARK: - The code flow

const SECRET: &str = "a-made-up-client-secret";
const CODE: &str = "a-made-up-code";
const VERIFIER: &str = "a-made-up-verifier";

/// Its secret is the first thing in the byte section.
fn client(secret: Option<&str>) -> Value {
    json!({"authorize_url": "https://code.example/authorize", "token_url": "https://code.example/token", "id": "client",
        "secret": secret.map(|secret| [0, secret.len()]), "redirect_uri": "http://127.0.0.1:47823/callback",
        "scope": "api", "pkce": true})
}

fn part<'a>(bytes: &'a [u8], span: &Value) -> &'a str {
    let [start, length] = [0, 1].map(|at| span[at].as_u64().unwrap() as usize);
    str::from_utf8(&bytes[start..start + length]).unwrap()
}

/// What `hc_call` gives: an answer, or an error.
fn ask(request: &Value, bytes: &[u8]) -> (i32, Value, Vec<u8>) {
    set_host();
    let (status, json, bytes) = call_core(request, bytes);
    (status, serde_json::from_str(&json).unwrap(), bytes)
}

#[test]
fn a_browser_sign_in_crosses_with_its_secrets_in_the_byte_sections() {
    let (_, reply, _) = ask(
        &json!({"hosting.oauth.check": {"client": client(Some(SECRET))}}),
        SECRET.as_bytes(),
    );
    assert_eq!(reply, json!({"callback_path": "/callback"}));

    let random: Vec<u8> = SECRET.bytes().chain(0..64).collect();
    let start = |random_length: usize| {
        let random_span = [SECRET.len(), random_length];
        let request =
            json!({"hosting.oauth.start": {"client": client(Some(SECRET)), "random": random_span}});
        ask(&request, &random)
    };
    let (status, reply, bytes) = start(64);
    assert_eq!(status, 0);
    let [url, state, verifier] =
        ["url", "state", "verifier"].map(|name| part(&bytes, &reply[name]).to_owned());
    assert!(url.starts_with("https://code.example/authorize?client_id=client&code_challenge="));
    assert!(url.contains(&format!("&state={state}")) && !url.contains(&verifier));
    assert!(!reply.to_string().contains(&state));
    let (status, error, _) = start(63);
    assert_ne!(status, 0);
    let too_few = json!({"kind": "invalid_response", "text": "too few random bytes"});
    assert_eq!(error, json!({"kind": "hosting_failed", "fields": too_few}));

    let callback = |query: &str| {
        let target = format!("/callback?{query}");
        let (target_span, state_span) = ([0, target.len()], [target.len(), state.len()]);
        let request = json!({"hosting.oauth.code": {"client": client(None), "target": target_span, "state": state_span}});
        ask(&request, format!("{target}{state}").as_bytes())
    };
    let (status, reply, bytes) = callback(&format!("code={CODE}&state={state}"));
    assert_eq!((status, part(&bytes, &reply["code"])), (0, CODE));
    assert!(!reply.to_string().contains(CODE));
    let failed = |fields| json!({"kind": "code_flow_failed", "fields": fields});
    let rows = [
        (
            format!("code={CODE}&state={state}x"),
            json!({"reason": "invalid_callback"}),
        ),
        (
            format!("error=access_denied&state={state}"),
            json!({"reason": "access_denied"}),
        ),
        (
            format!("error=x&error_description=why&state={state}"),
            json!({"reason": "failed", "code": "x", "description": "why"}),
        ),
    ];
    for (query, fields) in rows {
        let (status, error, bytes) = callback(&query);
        assert_ne!(status, 0);
        assert_eq!((error, bytes), (failed(fields), Vec::new()));
    }

    let (_, error, _) = ask(
        &json!({"hosting.oauth.check": {"client": client(Some(" "))}}),
        b" ",
    );
    assert_eq!(error, failed(json!({"reason": "missing_client"})));
}

#[test]
fn the_tokens_of_a_browser_sign_in_come_and_fail_without_a_secret_outside_the_bytes() {
    let bytes = [SECRET, CODE, VERIFIER].concat();
    let (code, verifier) = (SECRET.len(), SECRET.len() + CODE.len());
    let exchange = json!({"hosting.oauth.exchange": {"client": client(Some(SECRET)), "code": [code, CODE.len()],
        "verifier": [verifier, VERIFIER.len()]}});
    let renew = json!({"hosting.oauth.refresh": {"client": client(Some(SECRET)), "refresh_token": [code, CODE.len()]}});
    let forms = [
        format!(
            "code={CODE}&code_verifier={VERIFIER}&grant_type=authorization_code\
             &redirect_uri=http%3A%2F%2F127.0.0.1%3A47823%2Fcallback&scope=api"
        ),
        format!("grant_type=refresh_token&refresh_token={CODE}&scope=api"),
    ];
    for (request, form) in [&exchange, &renew].into_iter().zip(forms) {
        let (app, _) = start_core_op(request, &bytes);
        let asked = app.next("http");
        let hop = &asked.json["http"];
        assert_eq!(hop["url"], "https://code.example/token");
        assert_eq!(asked.part(&hop["body"]), form);
        assert!(asked.part(&hop["authorization"]).starts_with("Basic "));
        assert!(!asked.json.to_string().contains("a-made-up"));
        let tokens = json!({"access_token": TOKEN, "refresh_token": REFRESH});
        asked.answer(&ok(), &tokens.to_string());
        let (kind, reply, bytes) = app.end();
        let expected = json!({"access_token": [0, TOKEN.len()], "refresh_token": [TOKEN.len(), REFRESH.len()],
            "expires_in": null});
        assert_eq!((kind, reply), (1, expected));
        assert_eq!(bytes, format!("{TOKEN}{REFRESH}"));
        assert_eq!(app.items().len(), 1);
        assert!(!app.told().contains("a-made-up"));
    }

    let empty = |status| json!({"kind": "hosting_failed", "fields": {"kind": "http", "status": status, "text": ""}});
    let failed = json!({"kind": "code_flow_failed", "fields": {"reason": "failed", "code": "bad [redacted]",
        "description": null}});
    let rows = [
        (&exchange, 400, format!("bad {CODE}"), failed),
        (&exchange, 503, format!("bad {SECRET}"), empty(400)),
        (&renew, 503, format!("bad {SECRET}"), empty(503)),
    ];
    for (request, status, echo, expected) in rows {
        let (app, _) = start_core_op(request, &bytes);
        let answer = json!({"status": status, "headers": []});
        let body = json!({"error": echo}).to_string();
        app.next("http").answer(&answer, &body);
        assert_eq!(app.error(), expected);
        assert!(!app.told().contains("a-made-up"));
    }
}

#[test]
fn a_sign_in_message_states_all_its_fields() {
    let mut unstated = client(None);
    unstated.as_object_mut().unwrap().remove("secret");
    let (_, error, _) = ask(&json!({"hosting.oauth.check": {"client": unstated}}), b"");
    assert_eq!(error["kind"], "invalid_message");
    let no_verifier = json!({"hosting.oauth.exchange": {"client": client(None), "code": [0, 1]}});
    let no_rejected =
        json!({"hosting.refresher.token": {"handle": new_refresher(), "key": ACCOUNT}});
    for request in [no_verifier, no_rejected] {
        let (app, _) = start_core_op(&request, "x");
        assert_eq!(app.error()["kind"], "invalid_message");
        app.assert_asks_nothing();
    }
}

// MARK: - The refresher

const ACCOUNT: &str = "gitlab.1.code.example";
const NEW_TOKEN: &str = "a-made-up-new-token";
const NEW_REFRESH: &str = "a-made-up-new-refresh-token";

fn new_refresher() -> u64 {
    let (_, reply, _) = ask(&json!({"hosting.refresher.new": {}}), b"");
    reply["handle"].as_u64().unwrap()
}

fn forget(handle: u64) {
    let request = json!({"hosting.refresher.forget": {"handle": handle, "key": ACCOUNT}});
    assert_eq!(ask(&request, b""), (0, json!({}), Vec::new()));
}

fn get_token(handle: u64) -> (&'static Running, u64) {
    let request =
        json!({"hosting.refresher.token": {"handle": handle, "key": ACCOUNT, "rejected": null}});
    start_core_op(&request, "")
}

/// Answers until the renewal is asked for. The stored token expires now.
fn until_renewal(load: &Running) -> Asked {
    let read = load.next("store_read");
    assert_eq!(read.json, json!({"store_read": {"key": ACCOUNT}}));
    let pair = json!({"access_token": [0, TOKEN.len()], "refresh_token": [TOKEN.len(), REFRESH.len()],
        "expires_at": 1_000_000});
    read.answer(&json!({"pair": pair}), &format!("{TOKEN}{REFRESH}"));
    for _ in 0..2 {
        let now = load.next("now");
        assert_eq!(now.json, json!({"now": {}}));
        now.answer(&json!({"now": 1_000_000}), "");
    }
    let renew = load.next("renew");
    assert_eq!(
        renew.json,
        json!({"renew": {"key": ACCOUNT, "refresh_token": [0, REFRESH.len()]}})
    );
    assert_eq!(renew.bytes, REFRESH.as_bytes());
    renew
}

fn answer_renewal(renew: &Asked) {
    let tokens = json!({"access_token": [0, NEW_TOKEN.len()],
        "refresh_token": [NEW_TOKEN.len(), NEW_REFRESH.len()], "expires_in": 9_000_000_000_i64});
    renew.answer(&tokens, &format!("{NEW_TOKEN}{NEW_REFRESH}"));
}

#[test]
fn a_renewal_is_an_op_of_its_own_and_saves_before_anyone_gets_the_token() {
    let handle = new_refresher();
    let (first, first_id) = get_token(handle);
    let asked = first.next("start_load");
    let (second, _) = get_token(handle);
    second.assert_asks_nothing();
    let load = start_load(&asked, handle);
    let renew = until_renewal(load);
    hc_cancel(first_id);
    assert_eq!(first.error()["kind"], "cancelled");
    answer_renewal(&renew);
    let write = load.next("store_write");
    let pair = json!({"access_token": [0, NEW_TOKEN.len()], "refresh_token": [NEW_TOKEN.len(), NEW_REFRESH.len()],
        "expires_at": 1_000_000 + i64::from(i32::MAX) * 1000});
    assert_eq!(
        write.json,
        json!({"store_write": {"key": ACCOUNT, "pair": pair}})
    );
    assert_eq!(write.bytes, format!("{NEW_TOKEN}{NEW_REFRESH}").as_bytes());
    second.assert_asks_nothing();
    assert!(second.probe.events.lock().unwrap().is_empty());
    write.answer(&json!({}), "");
    let (kind, reply, bytes) = second.end();
    let expected = json!({"access_token": [0, NEW_TOKEN.len()]});
    assert_eq!((kind, reply, bytes.as_str()), (1, expected, NEW_TOKEN));
    assert_eq!(load.end().1, json!({}));
    for app in [first, second, load] {
        assert!(!app.told().contains("a-made-up"));
    }
    hc_release(handle);
}

#[test]
fn a_failed_renewal_tells_why_and_hides_what_the_host_app_quotes() {
    let host_error = |fields: Value| json!({"kind": "host_error", "fields": fields});
    let down =
        json!({"id": 7, "class": "hosting", "kind": "transport", "text": format!("no {REFRESH}")});
    let shown = json!({"id": 7, "class": "hosting", "kind": "transport", "text": "no [redacted]"});
    let refused =
        json!({"id": 8, "class": "hosting", "kind": "http", "status": 400, "text": REFRESH});
    let failed = |fields| json!({"kind": "renewal_failed", "fields": fields});
    let needed = || failed(json!({"reason": "reconnect_needed"}));
    for (error, expected) in [
        (host_error(down), host_error(shown)),
        (host_error(refused), needed()),
    ] {
        let handle = new_refresher();
        let (caller, _) = get_token(handle);
        let load = start_load(&caller.next("start_load"), handle);
        until_renewal(load).fail(&error);
        if expected == needed() {
            // For tokens that were saved meanwhile.
            load.next("store_read").answer(&json!({"pair": null}), "");
        }
        assert_eq!(caller.error(), expected);
        load.end();
        assert!(!format!("{}{}", caller.told(), load.told()).contains("a-made-up"));
        hc_release(handle);
    }

    // A save that fails, and a store that cannot be read or answers nonsense.
    let secrets = host_error(
        json!({"id": 9, "class": "other", "text": format!("{NEW_TOKEN} {NEW_REFRESH}")}),
    );
    let handle = new_refresher();
    let (caller, _) = get_token(handle);
    let load = start_load(&caller.next("start_load"), handle);
    answer_renewal(&until_renewal(load));
    load.next("store_write").fail(&secrets);
    assert_eq!(caller.error(), failed(json!({"reason": "store_failed"})));
    load.end();
    assert!(!format!("{}{}", caller.told(), load.told()).contains("a-made-up"));
    for nonsense in [
        None,
        Some(json!({})),
        Some(json!({"pair": {"access_token": [0, 9]}})),
    ] {
        let handle = new_refresher();
        let (caller, _) = get_token(handle);
        let load = start_load(&caller.next("start_load"), handle);
        let read = load.next("store_read");
        match nonsense {
            Some(answer) => read.answer(&answer, ""),
            None => read.fail(&secrets),
        }
        assert_eq!(caller.error(), failed(json!({"reason": "store_failed"})));
        load.end();
        assert!(!format!("{}{}", caller.told(), load.told()).contains("a-made-up"));
    }

    // Without the time nothing is sent.
    let handle = new_refresher();
    let (caller, _) = get_token(handle);
    let load = start_load(&caller.next("start_load"), handle);
    let pair = json!({"access_token": [0, TOKEN.len()], "refresh_token": null, "expires_at": 5});
    load.next("store_read")
        .answer(&json!({"pair": pair}), TOKEN);
    let clock = json!({"id": 3, "class": "other", "text": "clock"});
    load.next("now").fail(&host_error(clock.clone()));
    assert_eq!(caller.error(), host_error(clock));
    load.end();
    load.assert_asks_nothing();
    assert!(!format!("{}{}", caller.told(), load.told()).contains("a-made-up"));
}

#[test]
fn after_forget_a_renewal_saves_nothing() {
    for is_starting in [true, false] {
        let handle = new_refresher();
        let (caller, _) = get_token(handle);
        let asked = caller.next("start_load");
        if is_starting {
            forget(handle);
        }
        let load = start_load(&asked, handle);
        if !is_starting {
            let renew = until_renewal(load);
            forget(handle);
            answer_renewal(&renew);
        }
        assert_eq!(caller.error(), json!({"kind": "cancelled", "fields": {}}));
        load.end();
        load.assert_asks_nothing();
        hc_release(handle);
    }
}

#[test]
fn a_handle_that_is_no_refresher_is_refused() {
    let client = open_client("github", "github.com");
    let gone = new_refresher();
    hc_release(gone);
    for handle in [0, client, gone] {
        let error = json!({"kind": "no_handle", "fields": {}});
        assert_eq!(get_token(handle).0.error(), error);
        let request = json!({"hosting.refresher.forget": {"handle": handle, "key": ACCOUNT}});
        assert_eq!(ask(&request, b"").1, error);
    }
}

#[test]
fn a_handle_that_is_no_client_is_refused() {
    let (gone, refresher) = (open_client("github", "github.com"), new_refresher());
    hc_release(gone);
    let repository = json!({"host": "github.com", "path": ["a", "b"]});
    for handle in [0, gone, refresher] {
        let error = json!({"kind": "no_handle", "fields": {}});
        assert_eq!(start_core_op(&current_user(handle), "").0.error(), error);
        for request in [
            json!({"hosting.web_url": {"client": handle, "repository": repository, "target": "repository"}}),
            json!({"hosting.checkout": {"client": handle, "number": 1, "label": null, "branch": "a"}}),
        ] {
            assert_eq!(ask(&request, b"").1, error);
        }
    }
    hc_release(refresher);
}

// MARK: - Clients

fn open(kind: &str, host: &str, base_path: &[&str]) -> (i32, Value, Vec<u8>) {
    ask(
        &json!({"hosting.open": {"kind": kind, "host": host, "base_path": base_path}}),
        b"",
    )
}

fn open_client(kind: &str, host: &str) -> u64 {
    let (status, reply, _) = open(kind, host, &[]);
    assert_eq!(status, 0, "{reply}");
    reply["handle"].as_u64().unwrap()
}

fn current_user(client: u64) -> Value {
    json!({"hosting.call": {"client": client, "options": {}, "method": {"current_user": {}}}})
}

#[test]
fn a_client_opens_with_its_facts_and_without_a_request() {
    let (status, reply, bytes) = open("gitlab", "git.example.com", &["gitlab"]);
    assert_eq!((status, &*bytes), (0, &b""[..]));
    hc_release(reply["handle"].as_u64().unwrap());
    let facts = reply["facts"].as_object().unwrap();
    assert!(facts["capabilities"].as_u64().unwrap() > 1 << 32);
    assert_eq!(facts["merge_methods"], json!(["merge", "squash"]));
    assert_eq!(facts["merge_options"], json!(["deleteSourceBranch"]));
    assert_eq!(facts["reaction_kinds"][0], "thumbsup");
    assert_eq!(facts["hide_reasons"], json!([]));
    assert_eq!(facts.len(), 5);

    for (kind, host, base_path) in [
        ("github", "github.com/x", &[][..]),
        ("github", "ghe.example.com", &["x"]),
        ("gitlab", "gitlab.com", &[".."]),
    ] {
        let fields = json!({"kind": "invalid_host", "text": host});
        let error = json!({"kind": "hosting_failed", "fields": fields});
        assert_eq!(open(kind, host, base_path).1, error);
    }
    assert_eq!(
        open("other", "github.com", &[]).1["kind"],
        "invalid_message"
    );
}

#[test]
fn a_call_gets_its_token_from_the_host_app_and_ends_with_its_value() {
    let client = open_client("github", "code.example");
    let (app, _) = start_core_op(&current_user(client), "");
    let asked = app.next("token");
    assert_eq!(asked.json, json!({"token": {"rejected": null}}));
    asked.answer(&json!({"token": [0, TOKEN.len()]}), TOKEN);
    let asked = app.next("http");
    let hop = &asked.json["http"];
    assert_eq!(hop["url"], "https://code.example/api/v3/user");
    assert_eq!(asked.part(&hop["authorization"]), format!("Bearer {TOKEN}"));
    assert!(!asked.json.to_string().contains(TOKEN));
    // The op holds the client, also when the host app gives it back.
    hc_release(client);
    asked.answer(&ok(), r#"{"id": 1, "login": "octo", "other": 2}"#);
    let user = json!({"id": 1, "login": "octo", "avatar_url": null, "html_url": null, "name": null,
        "extra": {"reviewer_id": null}});
    assert_eq!(app.end(), (1, json!({"value": user}), String::new()));
    assert_eq!(app.items().len(), 1);
    assert_eq!(app.items()[0]["loaded"]["url"], hop["url"]);
}

#[test]
fn a_failed_call_tells_why_and_which_request_it_was() {
    let client = open_client("github", "code.example");
    let (app, _) = start_core_op(&current_user(client), "");
    app.next("token")
        .answer(&json!({"token": [0, TOKEN.len()]}), TOKEN);
    let message = json!({"message": format!("bad {TOKEN}")}).to_string();
    app.next("http")
        .answer(&json!({"status": 404, "headers": []}), &message);
    assert_eq!(app.error()["fields"]["kind"], "not_found");
    assert_eq!(app.items()[0]["loaded"]["status"], 404);
    assert!(!app.told().contains(TOKEN));

    let (app, op) = start_core_op(&current_user(client), "");
    app.next("token");
    hc_cancel(op);
    assert_eq!(app.error()["kind"], "cancelled");

    for call in [
        json!({"client": client, "options": {}, "method": {"other": {}}}),
        json!({"client": client, "options": {"other": 1}, "method": {"current_user": {}}}),
        json!({"client": client, "method": {"current_user": {}}}),
    ] {
        let (app, _) = start_core_op(&json!({"hosting.call": call}), "");
        assert_eq!(app.error()["kind"], "invalid_message");
    }
    // It has no shared loads.
    let load = json!({"hosting.load": {"handle": client, "load": 1}});
    assert_eq!(
        start_core_op(&load, "").0.error()["kind"],
        "invalid_message"
    );
    hc_release(client);
}

#[test]
fn pages_checkouts_and_remote_urls_are_told_without_a_request() {
    let client = open_client("bitbucketCloud", "bitbucket.org");
    let url = |target: Value| {
        let repository = json!({"host": "bitbucket.org", "path": ["ws", "repo"]});
        ask(
            &json!({"hosting.web_url": {"client": client, "repository": repository, "target": target}}),
            b"",
        )
        .1
    };
    let base = "https://bitbucket.org/ws/repo";
    for (target, expected) in [
        (json!("repository"), base.into()),
        (json!({"branch": "a b"}), format!("{base}/src/a%20b")),
        (json!({"commit": "0a"}), format!("{base}/commits/0a")),
        (
            json!({"pull_request": 3}),
            format!("{base}/pull-requests/3"),
        ),
    ] {
        assert_eq!(url(target), json!({"url": expected}));
    }
    assert_eq!(url(json!({"issue": 3})), json!({"url": null}));
    assert_eq!(url(json!({"other": 3}))["kind"], "invalid_message");

    let checkout = |head: Value| {
        let mut request = json!({"client": client, "number": 3, "branch": "fix"});
        request
            .as_object_mut()
            .unwrap()
            .append(&mut head.as_object().unwrap().clone());
        ask(&json!({"hosting.checkout": request}), b"").1
    };
    assert_eq!(
        checkout(json!({"label": "ws:fix"})),
        json!({"ref": "heads/fix"})
    );
    assert_eq!(checkout(json!({"label": null})), json!({"ref": null}));
    assert_eq!(checkout(json!({}))["kind"], "invalid_message");
    hc_release(client);

    let remote = |url: &str, drives: bool| {
        ask(
            &json!({"hosting.remote_url": {"url": url, "drives": drives}}),
            b"",
        )
        .1
    };
    let drive =
        json!({"host": "c", "segments": ["a"], "has_username": false, "has_password": false});
    assert_eq!(remote("C:a", false), json!({"remote": drive}));
    assert_eq!(remote("C:a", true), json!({"remote": null}));
}

// MARK: - The cache

#[test]
fn a_write_to_a_list_ends_what_the_core_keeps_of_it() {
    let account = AccountKey::new("1", HostingKind::GitHub, "github.com", None, "octo");
    let repository = RepositoryKey {
        host: "github.com".into(),
        path: vec!["octo".into(), "hello".into()],
    };
    let read = |value: i32| {
        let list = Cache::shared().list(Some(&account), &repository, "labels", || Ok(value));
        list.unwrap()
    };
    assert_eq!((read(1), read(2)), (1, 1));
    let forget = |kind: &str| {
        let account = json!({"profile": "1", "kind": kind, "host": "GitHub.com", "base_path": null, "login": "octo"});
        let repository = json!({"host": "github.com", "path": ["octo", "hello"]});
        ask(
            &json!({"hosting.cache.forget": {"account": account, "repository": repository, "lists": ["labels"]}}),
            b"",
        )
    };
    assert_eq!(forget("gitlab").1, json!({}));
    assert_eq!(read(3), 1);
    assert_eq!(forget("other").1["kind"], "invalid_message");
    assert_eq!(forget("github").1, json!({}));
    assert_eq!(read(4), 4);
}
