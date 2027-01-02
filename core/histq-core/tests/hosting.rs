//! What the clients of the code hosts share, against a fake host app: no network. Rows of `HostingHttpTests`,
//! `HostingPagingTests` and `DisplayTextTests` of the C# suite and of `HostingPagingTests` of the Swift suite, each once.
//! They guard the token: it goes only to the code host it belongs to, and no error shows it.

use std::fmt::Debug;
use std::iter;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::sync::{Arc, Condvar, Mutex};
use std::thread;
use std::time::{Duration, Instant, SystemTime};

use histq_core::base::hosts::HostingKind;
use histq_core::hosting::cache::{AccountKey, Cache, RepositoryKey};
use histq_core::hosting::device::{DeviceError, DeviceFlow, Tokens};
use histq_core::hosting::http::{
    Answer, ApiUrl, Authorization, Body, Field, Hop, Loaded, Method, Plus, Request, last_page,
    later_pages, load, next_link, strictly_encoded,
};
use histq_core::hosting::{
    HostText, HostingError, HostingHost, Kind, NativeClass, NativeError, Secret, SharedLoads,
    in_parallel,
};
use histq_core::process::CancelToken;
use serde::Serialize;
use serde_json::{Value, json};

/// Made up. The tests look for it where it must never be.
const TOKEN: &str = "ghp_HistqFakeToken0123456789";
/// A lost answer or signal fails a test instead of hanging it.
const PATIENCE: Duration = Duration::from_secs(20);

// MARK: - The fake host app

#[derive(Clone, Debug, PartialEq)]
struct Sent {
    load: u64,
    method: &'static str,
    url: String,
    headers: Vec<(String, String)>,
    authorization: Option<String>,
    body: String,
}

impl Sent {
    fn path(&self) -> &str {
        let url = self.url.strip_prefix("https://").unwrap();
        let path = &url[url.find('/').unwrap()..];
        path.split('?').next().unwrap()
    }

    /// The page it asks for, 1 without one.
    fn page(&self) -> i32 {
        let page = self
            .url
            .split(['?', '&'])
            .find_map(|item| item.strip_prefix("page="));
        page.map_or(1, |page| page.parse().unwrap())
    }

    fn header(&self, name: &str) -> Option<&str> {
        let mut headers = self.headers.iter();
        headers
            .find(|(other, _)| other == name)
            .map(|(_, value)| value.as_str())
    }
}

type Reply = Result<Answer, HostingError>;

/// Answers requests, or holds them until `release`.
#[derive(Clone)]
struct Fake {
    app: Arc<App>,
    token: CancelToken,
    group: Option<u64>,
}

struct App {
    reply: Box<dyn Fn(&Sent) -> Reply + Send + Sync>,
    holds: bool,
    requests: Mutex<Requests>,
    changed: Condvar,
    /// In seconds.
    waits: Mutex<Vec<u64>>,
}

#[derive(Default)]
struct Requests {
    sent: Vec<Sent>,
    held: Vec<Held>,
}

/// Dropping it ends the request, as a dropped entry of the real bridge does.
struct Held {
    request: Sent,
    group: Option<u64>,
    answer: Sender<Reply>,
}

impl Fake {
    fn new(reply: impl Fn(&Sent) -> Reply + Send + Sync + 'static) -> Self {
        Self::with(false, reply)
    }

    fn holding(reply: impl Fn(&Sent) -> Reply + Send + Sync + 'static) -> Self {
        Self::with(true, reply)
    }

    fn with(holds: bool, reply: impl Fn(&Sent) -> Reply + Send + Sync + 'static) -> Self {
        Self {
            app: Arc::new(App {
                reply: Box::new(reply),
                holds,
                requests: Mutex::default(),
                changed: Condvar::new(),
                waits: Mutex::default(),
            }),
            token: CancelToken::new(),
            group: None,
        }
    }

    fn sent(&self) -> Vec<Sent> {
        self.app.requests.lock().unwrap().sent.clone()
    }

    fn waits(&self) -> Vec<u64> {
        self.app.waits.lock().unwrap().clone()
    }

    fn sent_pages(&self) -> Vec<i32> {
        sorted(self.sent().iter().map(Sent::page))
    }

    fn held_pages(&self) -> Vec<i32> {
        let requests = self.app.requests.lock().unwrap();
        sorted(requests.held.iter().map(|held| held.request.page()))
    }

    /// The pages that are asked for at the same time, once they are `count`.
    fn wait_held(&self, count: usize) -> Vec<i32> {
        let requests = self.app.requests.lock().unwrap();
        let wait = (self.app.changed)
            .wait_timeout_while(requests, PATIENCE, |requests| requests.held.len() < count);
        let (requests, timeout) = wait.unwrap();
        assert!(
            !timeout.timed_out(),
            "{} of {count} requests",
            requests.held.len()
        );
        drop(requests);
        self.held_pages()
    }

    fn release(&self, page: i32) {
        let held = {
            let held = &mut self.app.requests.lock().unwrap().held;
            let at = held.iter().position(|held| held.request.page() == page);
            held.remove(at.expect("this page is not asked for"))
        };
        let _ = held.answer.send((self.app.reply)(&held.request));
    }
}

fn sorted(pages: impl Iterator<Item = i32>) -> Vec<i32> {
    let mut pages: Vec<_> = pages.collect();
    pages.sort_unstable();
    pages
}

impl HostingHost for Fake {
    fn token(&self, _: Option<&Secret>) -> Result<Option<Secret>, HostingError> {
        Ok(Some(Secret::new(TOKEN)))
    }

    fn http(&self, hop: &Hop) -> Reply {
        let headers = hop.headers.iter();
        let request = Sent {
            load: hop.load,
            method: hop.method.name(),
            url: hop.url.as_str().into(),
            headers: headers
                .map(|(name, value)| ((*name).into(), (*value).into()))
                .collect(),
            authorization: hop.authorization.map(|value| value.expose().into()),
            body: String::from_utf8(hop.body.to_vec()).unwrap(),
        };
        let (answer, answered) = channel();
        {
            let mut requests = self.app.requests.lock().unwrap();
            requests.sent.push(request.clone());
            if self.app.holds {
                requests.held.push(Held {
                    request: request.clone(),
                    group: self.group,
                    answer,
                });
            }
        }
        self.app.changed.notify_all();
        if self.token.is_cancelled() {
            return Err(HostingError::Cancelled);
        }
        if !self.app.holds {
            return (self.app.reply)(&request);
        }
        match answered.recv_timeout(PATIENCE) {
            Ok(reply) => reply,
            Err(RecvTimeoutError::Disconnected) => Err(HostingError::Cancelled),
            Err(RecvTimeoutError::Timeout) => panic!("nobody answered or dropped the request"),
        }
    }

    fn wait(&self, milliseconds: u64) -> Result<(), HostingError> {
        if self.token.is_cancelled() {
            return Err(HostingError::Cancelled);
        }
        self.app.waits.lock().unwrap().push(milliseconds / 1000);
        Ok(())
    }

    fn start_load(&self, _: u64) -> Result<(), HostingError> {
        Ok(())
    }

    fn cancel_token(&self) -> &CancelToken {
        &self.token
    }

    fn child(&self, token: CancelToken, group: u64) -> Arc<dyn HostingHost> {
        Arc::new(Self {
            app: self.app.clone(),
            token,
            group: Some(group),
        })
    }

    fn drop_requests(&self, group: u64) {
        let held = &mut self.app.requests.lock().unwrap().held;
        held.retain(|held| held.group != Some(group));
    }
}

/// `run` on a thread of its own.
fn start<T: Send + 'static>(run: impl FnOnce() -> T + Send + 'static) -> Receiver<T> {
    let (result, running) = channel();
    thread::spawn(move || result.send(run()));
    running
}

fn end<T>(running: &Receiver<T>) -> T {
    running.recv_timeout(PATIENCE).expect("it never ended")
}

fn answer(status: u16, headers: &[(&str, &str)], body: &str) -> Answer {
    let headers = headers.iter();
    Answer {
        status,
        headers: headers
            .map(|(name, value)| ((*name).into(), (*value).into()))
            .collect(),
        redirect: None,
        body: body.into(),
    }
}

/// `target` as a host app reports it: absolute.
fn redirect(status: u16, target: &str) -> Answer {
    Answer {
        redirect: Some(target.into()),
        ..answer(status, &[("Location", target)], "")
    }
}

fn url(text: &str) -> ApiUrl {
    ApiUrl::parse(text).unwrap_or_else(|| panic!("refused: {text}"))
}

fn bearer() -> Option<Authorization> {
    Some(Authorization::bearer(&Secret::new(TOKEN)).unwrap_or_else(|error| panic!("{error}")))
}

fn request(method: Method, address: &str, scope: &str) -> Request {
    let headers = vec![("Accept", "application/vnd.github.full+json".into())];
    Request::new(method, url(address), url(scope), headers).authorized(bearer())
}

const GITHUB: &str = "https://api.github.com/";

fn get(address: &str) -> Request {
    request(Method::Get, address, GITHUB)
}

/// `Answer` has no `Debug`.
fn error(reply: Reply) -> HostingError {
    match reply {
        Ok(answer) => panic!("answered {}", answer.status),
        Err(error) => error,
    }
}

fn plain(text: &str) -> HostText {
    HostText::new(text, &[])
}

// MARK: - URLs and encoders

#[test]
fn text_is_encoded_as_both_apps_do() {
    // Value, as a segment, as a query value, as a form or web value.
    let rows = [
        (
            "group/project",
            "group%2Fproject",
            "group/project",
            "group%2Fproject",
        ),
        ("my fix#2", "my%20fix%232", "my%20fix%232", "my%20fix%232"),
        ("feat+x", "feat+x", "feat%2Bx", "feat%2Bx"),
        ("a&b=c", "a&b=c", "a%26b%3Dc", "a%26b%3Dc"),
        ("100%", "100%25", "100%25", "100%25"),
        (
            "é🔥",
            "%C3%A9%F0%9F%94%A5",
            "%C3%A9%F0%9F%94%A5",
            "%C3%A9%F0%9F%94%A5",
        ),
        ("~-._", "~-._", "~-._", "~-._"),
        (
            "!$'()*,;:@",
            "!$'()*,;:@",
            "!$'()*,;:@",
            "%21%24%27%28%29%2A%2C%3B%3A%40",
        ),
        (
            "?[]\"<>^`{|}\n",
            "%3F%5B%5D%22%3C%3E%5E%60%7B%7C%7D%0A",
            "?%5B%5D%22%3C%3E%5E%60%7B%7C%7D%0A",
            "%3F%5B%5D%22%3C%3E%5E%60%7B%7C%7D%0A",
        ),
        // Decoded once by a server, this names no other folder.
        ("%2E%2E", "%252E%252E", "%252E%252E", "%252E%252E"),
    ];
    let base = url("https://git.example.com/gitlab/api/v4");
    for (text, segment, query, strict) in rows {
        let joined = base
            .join(&["projects", text], &[("ref", text)], Plus::Encoded)
            .unwrap();
        let expected =
            format!("https://git.example.com/gitlab/api/v4/projects/{segment}?ref={query}");
        assert_eq!(joined.as_str(), expected);
        assert_eq!(strictly_encoded(text), strict);
    }
    // No segment has one (`is_clear`).
    assert_eq!(strictly_encoded("a\\b"), "a%5Cb");
    let query = base.clone().with_query(&[("q", "a\\b")], Plus::Encoded);
    assert!(query.as_str().ends_with("?q=a%5Cb"));
    // GitHub gets the `+` as it is, and the query stays in the order it is given in.
    let search = url(GITHUB).join(
        &["search", "issues"],
        &[("q", "repo:octo/hello is:pr a+b"), ("sort", "updated")],
        Plus::Kept,
    );
    assert_eq!(
        search
            .unwrap()
            .with_query(&[("per_page", "100")], Plus::Kept)
            .as_str(),
        "https://api.github.com/search/issues?q=repo:octo/hello%20is:pr%20a+b&sort=updated&per_page=100"
    );
}

#[test]
fn a_form_is_sorted_and_strictly_encoded() {
    let fake = Fake::new(|_| Ok(answer(200, &[], "{}")));
    let scope = "https://gitlab.example.com/oauth/";
    let code = Secret::new("dev/1+2");
    let body = Body::form(&[
        (
            "grant_type",
            Field::Plain("urn:ietf:params:oauth:grant-type:device_code"),
        ),
        ("scope", Field::Plain("api read_user")),
        ("device_code", Field::Secret(&code)),
        ("client_id", Field::Plain("app-id")),
    ]);
    let request = Request::new(
        Method::Post,
        url("https://gitlab.example.com/oauth/token"),
        url(scope),
        vec![],
    )
    .with_body(body);
    load(&fake, &mut Vec::new(), &request).map(drop).unwrap();
    let sent = &fake.sent()[0];
    assert_eq!(
        sent.body,
        "client_id=app-id&device_code=dev%2F1%2B2\
         &grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code&scope=api%20read_user"
    );
    assert_eq!(
        sent.header("Content-Type"),
        Some("application/x-www-form-urlencoded")
    );
    assert_eq!(sent.authorization, None);
}

#[test]
fn a_url_that_two_parsers_could_read_in_two_ways_is_refused() {
    for refused in [
        "",
        "https://",
        "/repos",
        "//api.github.com/repos",
        "http://api.github.com/repos",
        "https:/api.github.com/repos",
        " https://api.github.com/repos",
        "https://api.github.com\\@evil.example/",
        "https://evil.example\\@api.github.com/",
        "https://api.github.com/a\\b",
        "https://api.github.com/?q=a\\b",
        "https://user@api.github.com/",
        "https://user:pass@api.github.com/",
        "https://api.github.com@evil.example/",
        "https://api.github.com:@evil.example/",
        "https://api.github.com:/",
        "https://api.github.com:x/",
        "https://[::1]/",
        "https://api.github%2Ecom/",
        "https://g\u{456}thub.com/",
        "https://api.github.com/é",
        "https://api.github.com/a b",
        "https://api.github.com/a\tb",
        "https://api.github.com/a\r\nX: y",
        "https://api.github.com/a\0",
        "https://api.github.com/..",
        "https://api.github.com/a/../b",
        "https://api.github.com/a/./b",
        "https://api.github.com/a/%2e%2E/b",
        "https://api.github.com/a/.%2e/b",
        "https://api.github.com/a/%2E?x",
        "https://api.github.com/a/..%2F..%2Fb",
        "https://api.github.com/a/x%2f..",
        "https://api.github.com/a/..%5Cb",
        "https://api.github.com/a/..#x",
        // Some servers end a name at a `;` or a NUL, drop control characters, or take a backslash for a slash.
        "https://api.github.com/a/..;/b",
        "https://api.github.com/a/..;x=1/b",
        "https://api.github.com/a/..%3Bx/b",
        "https://api.github.com/a/.;/b",
        "https://api.github.com/a/x;..",
        "https://api.github.com/a/..%00",
        "https://api.github.com/a/..%00.json",
        "https://api.github.com/a/..%0D/b",
        "https://api.github.com/a/%0A../b",
        "https://api.github.com/a/..%09",
        "https://api.github.com/a/..%7F",
        "https://api.github.com/a/..%C2%85",
        "https://api.github.com/a%5Cb",
        "https://api.github.com/a%5c",
        "https://api.github.com/a%00b",
        // Not encoded.
        "https://api.github.com/a\u{b}b",
        "https://api.github.com/a\u{7f}b",
        "https://api.github.com/?q=a b",
        "https://api.github.com/?q=a\nb",
        // A character that joins the slash, and bytes that are no text.
        "https://api.github.com/a/..%2F%CC%81x",
        "https://api.github.com/a/..%2F%E2%80%8Dx",
        "https://api.github.com/a/%D8%80%2F..%2Fx",
        "https://api.github.com/a/..%2F..%2Fuser%FF",
        "https://api.github.com/a/%FF",
        "https://api.github.com/a/%2",
        "https://api.github.com/a/%",
        "https://api.github.com/a/%zz/b",
    ] {
        assert!(ApiUrl::parse(refused).is_none(), "{refused:?}");
    }
    for (text, expected) in [
        ("HTTPS://API.GitHub.com", "https://api.github.com/"),
        (
            "https://git.example.com:8443?a=../b",
            "https://git.example.com:8443/?a=../b",
        ),
        (
            "https://git.example.com/a/b..c/...#top?x",
            "https://git.example.com/a/b..c/...",
        ),
        (
            "https://git.example.com/%252E%252E/a@b//",
            "https://git.example.com/%252E%252E/a@b//",
        ),
        (
            "https://git.example.com/%C3%A9%2Fb?q=%FF%",
            "https://git.example.com/%C3%A9%2Fb?q=%FF%",
        ),
        (
            "https://git.example.com/a;b/c%3B..d/a%0Db/%0D?q=..;%5C%00",
            "https://git.example.com/a;b/c%3B..d/a%0Db/%0D?q=..;%5C%00",
        ),
    ] {
        assert_eq!(url(text).as_str(), expected);
    }
    // A branch or a repository with such a name.
    for bad in [".", "..", "a/../b", "..;x", "a\\b", "a\0b"] {
        let refused = url(GITHUB).join(&["repos", bad], &[], Plus::Kept);
        let text = plain(&format!("not a path segment: {bad}"));
        assert_eq!(refused, Err(HostingError::ValidationFailed(text)));
    }
}

// MARK: - Sending and redirects

#[test]
fn a_request_goes_out_whole_and_can_be_sent_again() {
    let fake = Fake::new(|_| {
        let headers = [("X-Total-Pages", "3"), ("Link", "a"), ("link", "b")];
        Ok(answer(201, &headers, r#"{"id": 1}"#))
    });
    let address = "https://api.github.com/repos/octo/hello/issues";
    let post = request(Method::Post, address, GITHUB)
        .with_body(Body::json(br#"{"title": "Hi"}"#.to_vec()));
    let mut loaded = Vec::new();
    for _ in 0..2 {
        let Ok(answer) = load(&fake, &mut loaded, &post) else {
            panic!("no answer");
        };
        assert_eq!(
            (answer.status, &*answer.body),
            (201, br#"{"id": 1}"#.as_slice())
        );
        assert_eq!(answer.header("x-total-pages").as_deref(), Some("3"));
        assert_eq!(answer.header("Link").as_deref(), Some("a, b"));
        assert_eq!(answer.header("Location"), None);
    }
    for sent in fake.sent() {
        assert_eq!((sent.method, &*sent.url), ("POST", address));
        assert_eq!(sent.body, r#"{"title": "Hi"}"#);
        assert_eq!(sent.authorization, Some(format!("Bearer {TOKEN}")));
        assert_eq!(
            sent.header("Accept"),
            Some("application/vnd.github.full+json")
        );
        assert_eq!(sent.header("Content-Type"), Some("application/json"));
        // The host app gets it apart.
        assert_eq!(sent.header("Authorization"), None);
    }
    assert_eq!(loaded.len(), 2);
    assert_ne!(loaded[0].load, loaded[1].load);

    // An empty body is none, so nothing tells its type.
    for body in [Body::json(Vec::new()), Body::form(&[])] {
        let fake = Fake::new(|_| Ok(answer(200, &[], "{}")));
        let post = request(Method::Post, address, GITHUB).with_body(body);
        assert!(load(&fake, &mut loaded, &post).is_ok());
        let sent = &fake.sent()[0];
        assert_eq!((sent.method, &*sent.body), ("POST", ""));
        assert_eq!(sent.header("Content-Type"), None);
    }
}

#[test]
fn a_redirect_is_followed_only_within_the_scope() {
    const ENTERPRISE: &str = "https://ghe.example.com/api";
    const USER: &str = "https://ghe.example.com/api/v3/user";
    let rows = [
        (
            GITHUB,
            "https://api.github.com/user",
            "https://api.github.com/moved",
            true,
        ),
        (
            GITHUB,
            "https://api.github.com/user",
            "https://evil.example/user",
            false,
        ),
        (
            GITHUB,
            "https://api.github.com/user",
            "http://api.github.com/moved",
            false,
        ),
        (
            GITHUB,
            "https://api.github.com/user",
            "https://api.github.com:8443/moved",
            false,
        ),
        (
            GITHUB,
            "https://api.github.com/user",
            "https://api.github.com.evil.example/moved",
            false,
        ),
        // The host app makes them absolute. One that did not is not followed.
        (GITHUB, "https://api.github.com/user", "/moved", false),
        (
            GITHUB,
            "https://api.github.com/user",
            "//evil.example/moved",
            false,
        ),
        (
            GITHUB,
            "https://api.github.com/user",
            "https://api.github.com@evil.example/",
            false,
        ),
        (
            GITHUB,
            "https://api.github.com/user",
            "https://evil.example\\@api.github.com/",
            false,
        ),
        (
            GITHUB,
            "https://api.github.com/user",
            "https://api.github.com/a/..%2Fb",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/moved",
            true,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/graphql",
            true,
        ),
        (ENTERPRISE, USER, "https://ghe.example.com/login", false),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/../../login",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/..%2F..%2Flogin",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/..%2F%CC%81x",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/..%2F..%2Fuser%FF",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/%FF",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/..;/..;/login",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/..%00/login",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/..%0D/login",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/a%5Cb",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/a b",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/api/v3/a\rb",
            false,
        ),
        // Bitbucket Cloud sends the diff of a pull request there, and must get the `%0D` back as it is. The form is reported
        // by others, not captured by us.
        (
            "https://api.bitbucket.org/2.0",
            "https://api.bitbucket.org/2.0/repositories/ws/repo/pullrequests/1/diff",
            "https://api.bitbucket.org/2.0/repositories/ws/repo/diff/ws/repo:aaaa1111%0Dbbbb2222?from_pullrequest_id=1&topic=true",
            true,
        ),
        (ENTERPRISE, USER, "https://ghe.example.com/api/v3/%2", false),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/apievil/moved",
            false,
        ),
        (
            ENTERPRISE,
            USER,
            "https://ghe.example.com/API/v3/moved",
            false,
        ),
    ];
    for (scope, first, target, is_followed) in rows {
        let fake = Fake::new(move |sent| {
            Ok(if sent.url == first {
                redirect(302, target)
            } else {
                answer(200, &[], "moved")
            })
        });
        let mut loaded = Vec::new();
        let request = request(Method::Get, first, scope);
        let Ok(answer) = load(&fake, &mut loaded, &request) else {
            panic!("{target}: no answer");
        };
        let sent: Vec<_> = fake
            .sent()
            .into_iter()
            .map(|sent| (sent.url, sent.authorization))
            .collect();
        let bearer = Some(format!("Bearer {TOKEN}"));
        let mut expected = vec![(first.to_owned(), bearer.clone())];
        if is_followed {
            expected.push((target.into(), bearer));
            assert_eq!(answer.status, 200, "{target}");
        } else {
            assert_eq!(answer.status, 302, "{target}");
            assert_eq!(answer.header("Location").as_deref(), Some(target));
            let failure = HostingError::Http {
                status: 302,
                message: plain(""),
            };
            assert_eq!(request.failure(&answer), failure);
        }
        // Not even a request without the token reaches another place.
        assert_eq!(sent, expected, "{target}");
        // One for the whole request, with its first URL and last status.
        let status = answer.status;
        let load = fake.sent()[0].load;
        assert_eq!(
            loaded,
            [Loaded {
                load,
                method: Method::Get,
                url: url(first),
                status
            }]
        );
    }
}

#[test]
fn nothing_is_sent_off_the_scopes_origin_or_to_a_redirect_of_a_token_post() {
    let fake = Fake::new(|_| Ok(answer(200, &[], "")));
    let refused = HostingError::InvalidResponse(plain("a URL outside the API"));
    let mut loaded = Vec::new();
    for other in [
        "https://evil.example/user",
        "https://api.github.com:8443/user",
    ] {
        assert_eq!(error(load(&fake, &mut loaded, &get(other))), refused);
    }
    assert_eq!(fake.sent(), []);

    // GitLab's device flow under a relative root: the form holds the code.
    let fake = Fake::new(|_| {
        Ok(redirect(
            307,
            "https://gitlab.example.com/other/oauth/token",
        ))
    });
    let code = Secret::new("x");
    let token = "https://gitlab.example.com/gitlab/oauth/token";
    let post = request(Method::Post, token, "https://gitlab.example.com/gitlab")
        .with_body(Body::form(&[("device_code", Field::Secret(&code))]));
    let answer = load(&fake, &mut loaded, &post);
    assert_eq!(answer.map(|answer| answer.status), Ok(307));
    assert_eq!(fake.sent().len(), 1);
}

#[test]
fn a_followed_redirect_keeps_or_drops_method_and_body_as_browsers_do() {
    let rows = [
        (307, Method::Post, "POST", true),
        (308, Method::Patch, "PATCH", true),
        (302, Method::Put, "PUT", true),
        (301, Method::Post, "GET", false),
        (302, Method::Post, "GET", false),
        (303, Method::Post, "GET", false),
        (303, Method::Put, "GET", false),
        (303, Method::Get, "GET", false),
    ];
    for (status, method, expected, keeps_body) in rows {
        let fake = Fake::new(move |sent| {
            Ok(match sent.path() {
                "/a" => redirect(status, "https://api.github.com/b"),
                _ => answer(200, &[], "{}"),
            })
        });
        let mut request = request(method, "https://api.github.com/a", GITHUB);
        if method != Method::Get {
            request = request.with_body(Body::json(br#"{"x": 1}"#.to_vec()));
        }
        let answer = load(&fake, &mut Vec::new(), &request);
        assert_eq!(answer.map(|answer| answer.status), Ok(200));
        let second = &fake.sent()[1];
        assert_eq!(
            (second.path(), second.method),
            ("/b", expected),
            "{status} {method:?}"
        );
        assert_eq!(second.body, if keeps_body { r#"{"x": 1}"# } else { "" });
        assert_eq!(second.header("Content-Type").is_some(), keeps_body);
        assert_eq!(second.authorization, Some(format!("Bearer {TOKEN}")));
    }
}

#[test]
fn a_redirect_loop_ends_after_ten_and_one_without_a_target_is_the_answer() {
    let fake = Fake::new(|_| Ok(redirect(302, "https://api.github.com/loop")));
    let mut loaded = Vec::new();
    let looped = load(&fake, &mut loaded, &get("https://api.github.com/loop"));
    assert_eq!(
        error(looped),
        HostingError::Transport(plain("too many redirects"))
    );
    assert_eq!(fake.sent().len(), 11);
    // No answer, and told all the same.
    assert_eq!(
        loaded
            .iter()
            .map(|loaded| loaded.status)
            .collect::<Vec<_>>(),
        [0]
    );

    // Nor is one that is no redirect: a 304 comes back as it is, for the cache around `load`.
    for reply in [
        answer(302, &[], ""),
        redirect(304, "https://api.github.com/b"),
        redirect(200, "https://api.github.com/b"),
    ] {
        let status = reply.status;
        let fake = Fake::new(move |_| Ok(reply.clone()));
        let answer = load(&fake, &mut loaded, &get("https://api.github.com/user"));
        assert_eq!(answer.map(|answer| answer.status), Ok(status));
        assert_eq!(fake.sent().len(), 1);
        assert_eq!(loaded.last().unwrap().status, status);
    }
}

// MARK: - Errors

#[test]
fn an_error_answer_is_read_in_the_shapes_of_all_code_hosts() {
    let http = |status, message: &str| HostingError::Http {
        status,
        message: plain(message),
    };
    let limited = |resets_at| HostingError::RateLimited { resets_at };
    let secondary = |retry_after_seconds| HostingError::SecondaryRateLimited {
        retry_after_seconds,
    };
    let invalid = |text: &str| HostingError::ValidationFailed(plain(text));
    let none: &[(&str, &str)] = &[];
    let used_up = ("X-RateLimit-Remaining", "0");
    let left = ("X-RateLimit-Remaining", "4000");
    let rows = [
        (
            401,
            none,
            r#"{"message": "Bad credentials"}"#,
            HostingError::Unauthorized,
        ),
        (
            403,
            &[used_up, ("X-RateLimit-Reset", "1800000000")],
            r#"{"message": "API rate limit exceeded"}"#,
            limited(Some(1_800_000_000_000)),
        ),
        (403, &[used_up], "{}", limited(None)),
        (
            403,
            &[used_up, ("X-RateLimit-Reset", "inf")],
            "{}",
            limited(None),
        ),
        (
            403,
            &[used_up, ("X-RateLimit-Reset", "1e300")],
            "{}",
            limited(None),
        ),
        (429, &[("Retry-After", "60")], "{}", secondary(Some(60))),
        (
            403,
            &[left, ("Retry-After", "120")],
            "{}",
            secondary(Some(120)),
        ),
        (429, none, "{}", secondary(None)),
        (
            429,
            &[("Retry-After", "Wed, 21 Oct 2026 07:28:00 GMT")],
            "{}",
            secondary(None),
        ),
        (
            403,
            &[left],
            r#"{"message": "You have exceeded a Secondary rate limit."}"#,
            secondary(None),
        ),
        (
            403,
            &[left],
            r#"{"message": "Resource not accessible by integration"}"#,
            HostingError::Forbidden(plain("Resource not accessible by integration")),
        ),
        (
            404,
            none,
            r#"{"message": "Not Found"}"#,
            HostingError::NotFound,
        ),
        (
            422,
            none,
            r#"{"message": "Validation Failed"}"#,
            invalid("Validation Failed"),
        ),
        (500, none, r#"{"message": "boom"}"#, http(500, "boom")),
        (502, none, "<html>Bad gateway</html>", http(502, "")),
        (
            422,
            none,
            r#"{"message": {"title": ["is too long", "is bad"], "base": ["x"], "n": 1}}"#,
            invalid("base: x; title: is too long, is bad"),
        ),
        (422, none, r#"{"message": ["a", 1, "b"]}"#, invalid("a, b")),
        (
            400,
            none,
            r#"{"error": {"message": "Bad branch"}}"#,
            http(400, "Bad branch"),
        ),
        (
            400,
            none,
            r#"{"error": "invalid_grant", "error_description": "Expired"}"#,
            http(400, "Expired"),
        ),
        (
            400,
            none,
            r#"{"error": "invalid_grant"}"#,
            http(400, "invalid_grant"),
        ),
        (
            409,
            none,
            r#"{"errors": [{"message": "Out of date"}, {"message": "Other"}]}"#,
            http(409, "Out of date"),
        ),
        (
            409,
            none,
            r#"{"errors": [{"message": "Out of date"}, 1]}"#,
            http(409, ""),
        ),
    ];
    let request = get("https://api.github.com/user");
    for (status, headers, body, expected) in rows {
        assert_eq!(
            request.failure(&answer(status, headers, body)),
            expected,
            "{status} {body}"
        );
    }
    // Nested deeper than a parser may follow.
    let deep = format!(r#"{{"message": {}"#, "[".repeat(100_000));
    assert_eq!(request.failure(&answer(500, &[], &deep)), http(500, ""));
}

#[test]
fn a_host_text_is_cut_to_500_graphemes() {
    let family = "\u{1F468}\u{200D}\u{1F469}\u{200D}\u{1F467}";
    assert_eq!(plain(&"a".repeat(600)).as_str(), "a".repeat(500));
    assert_eq!(plain(&family.repeat(600)).as_str(), family.repeat(500));
    let accents = "\u{301}".repeat(100_000);
    assert_eq!(plain(&format!("abx{accents}")).as_str(), "ab");
    // Cut first, a part of it would be left.
    let secret = Secret::new("histq fake words");
    let text = format!("{}histq fake words", "a".repeat(495));
    assert_eq!(
        HostText::new(&text, &[secret]).as_str(),
        format!("{}[reda", "a".repeat(495))
    );
}

#[test]
fn a_secret_is_found_where_it_overlaps_itself_or_a_part_of_it() {
    let rows = [
        ("xyxyx", "- xyxyxyx -", "- [redacted] -"),
        ("xyxyx", "- xyxyxxyxyx -", "- [redacted] -"),
        ("xyzxyw", "xyzxyzxyw xyzxy", "xyz[redacted] xyzxy"),
        ("", "abc", "abc"),
    ];
    for (secret, text, expected) in rows {
        let shown = HostText::new(text, &[Secret::new(secret)]);
        assert_eq!(shown.as_str(), expected, "{secret}");
    }
}

/// What no shape tells as a secret, so only its request knows it.
const PLANTED: &str = "Histq/planted+0123";

#[test]
fn no_error_shows_a_secret() {
    let secret = Secret::new(PLANTED);
    let form = Body::form(&[
        ("code", Field::Secret(&secret)),
        ("scope", Field::Plain("api")),
    ]);
    let send = |authorization, body: Option<Body>| {
        let request =
            Request::new(Method::Post, url(GITHUB), url(GITHUB), vec![]).authorized(authorization);
        match body {
            Some(body) => request.with_body(body),
            None => request,
        }
    };
    let bearer = Authorization::bearer(&secret).unwrap_or_else(|error| panic!("{error}"));
    let encoded = strictly_encoded(PLANTED);
    // `app:Histq/planted+0123` in base64, as `openssl base64` gives it.
    let basic = "YXBwOkhpc3RxL3BsYW50ZWQrMDEyMw==";
    let requests = [
        (send(Some(bearer), None), vec![PLANTED, &encoded]),
        (
            send(Some(Authorization::basic("app", &secret)), None),
            vec![PLANTED, &encoded, basic],
        ),
        (send(None, Some(form)), vec![PLANTED, &encoded]),
    ];
    let assert_clean = |error: &HostingError, leaks: &[&str]| {
        for shown in [
            error.to_string(),
            format!("{error:?}"),
            error.text().unwrap_or("").into(),
        ] {
            for leak in leaks {
                assert!(!shown.contains(leak), "{shown}");
            }
            assert!(!shown.contains("planted"), "{shown}");
        }
    };
    for (request, leaks) in requests {
        for leak in &leaks {
            // In the answer, whatever its status.
            for status in [302, 400, 401, 403, 404, 409, 422, 429, 500] {
                for body in [
                    format!(r#"{{"message": "you sent {leak}{leak}, which is bad"}}"#),
                    format!(r#"{{"message": {{"{leak}": ["x {leak}"]}}}}"#),
                    format!(r#"{{"error": "x", "error_description": "{leak}"}}"#),
                    format!(r#"{{"errors": [{{"message": "{leak}"}}]}}"#),
                ] {
                    assert_clean(&request.failure(&answer(status, &[], &body)), &leaks);
                }
            }
            assert_eq!(
                request.text(&format!("a {leak} b")).as_str(),
                "a [redacted] b"
            );

            // In each kind of error that the host app answers a request with, which did not look for it.
            let text = || plain(&format!("failed with {leak}"));
            let native = NativeError {
                id: 1,
                class: NativeClass::Other,
                kind: None,
                status: None,
                text: text(),
            };
            let errors = [
                HostingError::InvalidHost(text()),
                HostingError::InvalidToken,
                HostingError::WrongHost(text()),
                HostingError::Unauthorized,
                HostingError::Forbidden(text()),
                HostingError::NotFound,
                HostingError::RateLimited { resets_at: Some(1) },
                HostingError::SecondaryRateLimited {
                    retry_after_seconds: Some(1),
                },
                HostingError::ValidationFailed(text()),
                HostingError::HeadChanged,
                HostingError::GraphQl(text()),
                HostingError::Http {
                    status: 500,
                    message: text(),
                },
                HostingError::InvalidResponse(text()),
                HostingError::Transport(text()),
                HostingError::Native(native),
                HostingError::Cancelled,
            ];
            for native in errors {
                let (kind, had_text) = (native.kind(), native.text().is_some());
                let fake = Fake::new(move |_| Err(native.clone()));
                let error = error(load(&fake, &mut Vec::new(), &request));
                assert_clean(&error, &leaks);
                assert_eq!(error.kind(), kind);
                assert_eq!(error.text(), had_text.then_some("failed with [redacted]"));
            }
        }
    }
}

#[test]
fn a_token_shaped_text_is_in_no_error_of_an_unauthorized_request() {
    let rows = [
        (403, format!(r#"{{"message": "token {TOKEN} lacks the repo scope"}}"#)),
        (422, format!(r#"{{"message": "Authorization: Bearer {TOKEN}"}}"#)),
        (500, r#"{"message": "sent Bearer histq-fake-token-0123456789 to the backend"}"#.into()),
        (500, format!(r#"{{"message": "x-access-token:{TOKEN}@github.com"}}"#)),
        (422, r#"{"message": {"token": ["glpat-HistqFakeToken0123456789 is revoked"]}}"#.into()),
        (400, r#"{"error": "invalid_grant", "error_description": "refresh_token=histq-fake-refresh-0123456789 expired"}"#.into()),
        (400, r#"{"error": {"message": "client_secret=histq-fake-secret-0123456789&code=1"}}"#.into()),
        (409, r#"{"errors": [{"message": "github_pat_HistqFakeToken0123456789_abcdef is not allowed"}]}"#.into()),
        (401, format!(r#"{{"message": "Bad credentials {TOKEN}"}}"#)),
        (502, format!("<html>{TOKEN}</html>")),
    ];
    let request = get("https://api.github.com/user").authorized(None);
    for (status, body) in rows {
        let error = request.failure(&answer(status, &[], &body));
        for secret in ["HistqFakeToken0123456789", "histq-fake-"] {
            let shown = format!("{error} {error:?}");
            assert!(!shown.contains(secret), "{shown}");
        }
    }
}

#[test]
fn the_token_of_a_request_is_one_that_a_header_can_hold() {
    for bad in ["", "a b", "a\nX: y", "é", "a\\nb"] {
        let error = Authorization::bearer(&Secret::new(bad)).err();
        assert_eq!(error, Some(HostingError::InvalidToken), "{bad:?}");
    }
}

/// Two candidates for a type with `Trait`, so that naming one does not compile.
macro_rules! assert_not_implemented {
    ($trait:path: $($type:ty),+) => {{
        trait Ambiguous<A> {
            fn check() {}
        }
        impl<T: ?Sized> Ambiguous<()> for T {}
        impl<T: ?Sized + $trait> Ambiguous<u8> for T {}
        $(<$type as Ambiguous<_>>::check();)+
    }};
}

/// This is checked when it is compiled.
#[test]
fn what_holds_a_secret_cannot_be_printed() {
    assert_not_implemented!(Debug: Secret, Authorization, Body, Request, Hop<'_>, Answer, Field<'_>);
    assert_not_implemented!(Serialize: Secret, Authorization, Body, Request, Hop<'_>, Answer, Field<'_>);
}

#[test]
fn a_kind_crosses_to_the_apps_by_its_name() {
    let names = "invalid_host invalid_token wrong_host unauthorized forbidden not_found rate_limited \
        secondary_rate_limited validation_failed head_changed graphql http invalid_response transport";
    for name in names.split(' ') {
        assert_eq!(Kind::from_name(name).map(Kind::name), Some(name));
    }
    assert_eq!(Kind::from_name("Unauthorized"), None);
}

// MARK: - Redaction

/// Made up, from parts, so that no scanner takes this file for one with real secrets.
const BODY: &str = "Ab1Ab1Ab1Ab1Ab1Ab1";

#[test]
fn token_shaped_secrets_are_masked() {
    let rows = [
        (
            "fatal: unable to access 'https://u:p@h.example/x/'",
            "fatal: unable to access 'https://h.example/x/'",
        ),
        ("https://u:p@h.example/x", "https://h.example/x"),
        ("https://tok@h/x", "https://h/x"),
        (
            "ssh://git:pw@h:22/x and ftp://a@b/c",
            "ssh://h:22/x and ftp://b/c",
        ),
        ("https://u:p@ss@h/x", "https://h/x"),
        ("git@github.com:org/repo.git", "git@github.com:org/repo.git"),
        (
            "https://h/x user@mail and file:///a@b",
            "https://h/x user@mail and file:///a@b",
        ),
        (
            "> Authorization: Basic BODY\nnext",
            "> Authorization: [redacted]\nnext",
        ),
        ("authorization:token BODY", "authorization:[redacted]"),
        (
            "grant_type=refresh_token&refresh_token=BODY&client_id=histq&client_secret=BODY",
            "grant_type=refresh_token&refresh_token=[redacted]&client_id=histq&client_secret=[redacted]",
        ),
        (
            "env GH_TOKEN=BODY db_password=BODY",
            "env GH_TOKEN=[redacted] db_password=[redacted]",
        ),
        (
            "curl -H \"X-Auth: Bearer BODY.sig\" https://example.com/api?access_token=BODY&page=2",
            "curl -H \"X-Auth: Bearer [redacted]\" https://example.com/api?access_token=[redacted]&page=2",
        ),
        (
            "hook: found ghp_BODY in config.yml",
            "hook: found ghp_[redacted] in config.yml",
        ),
        (
            "gho_BODY ghu_BODY ghs_BODY ghr_BODY",
            "gho_[redacted] ghu_[redacted] ghs_[redacted] ghr_[redacted]",
        ),
        (
            "push protection: github_pat_BODY_BODY found",
            "push protection: github_pat_[redacted] found",
        ),
        ("glpat-BODY-x expired", "glpat-[redacted] expired"),
        (
            "aws key AKIAFAKEFAKEFAKEFAKE leaked",
            "aws key AKIA[redacted] leaked",
        ),
        (
            "slack xoxb-1234-5678-BODY, xoxp-BODY",
            "slack xoxb-[redacted], xoxp-[redacted]",
        ),
        (
            "credential x-access-token:BODY@github.com",
            "credential x-access-token:[redacted]@github.com",
        ),
        (
            "fatal: 'https://x-access-token:BODY@github.com/o/r'",
            "fatal: 'https://github.com/o/r'",
        ),
        (
            "{\"access_token\": \"BODY\", \"name\": \"x\"}",
            "{\"access_token\": \"[redacted]\", \"name\": \"x\"}",
        ),
        (
            "run tool --password BODY --verbose",
            "run tool --password [redacted] --verbose",
        ),
        (
            "run tool --password \"hunter2 x\" --verbose",
            "run tool --password [redacted] --verbose",
        ),
        (
            "run tool --token 'abc def' go",
            "run tool --token [redacted] go",
        ),
        (
            "aws_secret_access_key = \"a b\" x",
            "aws_secret_access_key = [redacted] x",
        ),
        (
            "{\"access-token\": \"ab\\\"BODY\", \"client-secret\": \"BODY\"}",
            "{\"access-token\": \"[redacted]\", \"client-secret\": \"[redacted]\"}",
        ),
        (
            "run tool --client-secret=BODY",
            "run tool --client-secret=[redacted]",
        ),
        (
            "aws_secret_access_key = BODY",
            "aws_secret_access_key = [redacted]",
        ),
        (
            "temp key ASIAFAKEFAKEFAKEFAKE here",
            "temp key ASIA[redacted] here",
        ),
        ("jwt eyJBODY.BODY.BODY end", "jwt eyJ[redacted] end"),
        (
            "-----BEGIN RSA PRIVATE KEY-----\nMIIBBODY\n-----END RSA PRIVATE KEY-----\nafter",
            "-----BEGIN RSA PRIVATE KEY-----[redacted]\nafter",
        ),
        (
            "-----BEGIN PRIVATE KEY-----\nMIIBBODY\n",
            "-----BEGIN PRIVATE KEY-----[redacted]",
        ),
        (
            "npm ERR! npm_BODYBODY rejected",
            "npm ERR! npm_[redacted] rejected",
        ),
        ("openai sk-proj-BODYBODY bad", "openai sk-[redacted] bad"),
        ("key=AIzaBODYBODY x", "key=AIza[redacted] x"),
        (
            "run tool --password \"abc def",
            "run tool --password [redacted]",
        ),
        (
            "run tool --token 'abc def\nnext",
            "run tool --token [redacted]\nnext",
        ),
        (
            "run tool --password \"a\\\"b c\" --x",
            "run tool --password [redacted] --x",
        ),
        (
            "run tool password=\"a b\" x",
            "run tool password=[redacted] x",
        ),
        (
            "run tool --password=\"a b\" x",
            "run tool --password=[redacted] x",
        ),
        (
            "run tool --password=\"abc def",
            "run tool --password=[redacted]",
        ),
        (
            "ghp_BODY gho_BODY ghs_BODY github_pat_BODY glpat-BODY",
            "ghp_[redacted] gho_[redacted] ghs_[redacted] github_pat_[redacted] glpat-[redacted]",
        ),
        (
            "curl -H Bearer\u{A0}BODY x",
            "curl -H Bearer\u{A0}[redacted] x",
        ),
        (
            "run tool --token\u{3000}BODY go",
            "run tool --token\u{3000}[redacted] go",
        ),
        (
            "Authorization:\u{2007}Basic BODY",
            "Authorization:\u{2007}[redacted]",
        ),
        // Only here: behind a letter of another script, which Windows takes for the same word.
        ("éghp_BODY", "éghp_[redacted]"),
        (
            "🔥ghp_BODY \u{300}npm_BODY",
            "🔥ghp_[redacted] \u{300}npm_[redacted]",
        ),
        // There a mask must not hide what the next shape looks for.
        (
            "éaws_secret_access_key=bearer BODY",
            "éaws_secret_access_key=[redacted] [redacted]",
        ),
        (
            "ébearer -X-Access-Token:BODY",
            "ébearer [redacted]:[redacted]",
        ),
        (
            "éaws_secret_access_key=Authorization: BODY",
            "éaws_secret_access_key=[redacted] [redacted]",
        ),
        // A mark that ends a word for .NET: the first shape must take all three parts.
        ("\u{903}eyJBODY.glpat-BODY.ccc", "\u{903}eyJ[redacted]"),
    ];
    for (text, expected) in rows {
        let shown = plain(&text.replace("BODY", BODY));
        assert_eq!(shown.as_str(), expected);
        assert_eq!(plain(expected).as_str(), expected, "a second time");
    }
}

#[test]
fn text_without_a_secret_stays() {
    for text in [
        "remote: Invalid username or token. Password authentication is not supported.",
        "the secret is a token; check your password",
        "authorization failed for ghp_short and AKIA1234",
        "Bearer abc, glpat-short, xoxb-1234, github_pattern",
        "x-access-token is the user name; AKIAFAKEFAKEFAKEFAKE1 is no key",
        "commit 0123456789abcdef0123456789abcdef01234567 task-force risk-assessment-of-the-release-notes",
        "usage: --password-stdin, --token --verbose; \"name\": \"token reset\"; eyJ.short sk-short npm_x AIzaX",
        "dev-sk-some-long-identifier-name-here and run tool --password [redacted] --x",
        "-----BEGIN PUBLIC KEY----- is not private; ghp_short gho_short glpat-short github_pat_short",
        "-----BEGIN RSA PRIVATE KEY-----[redacted]\nafter",
        "Authorization: [redacted]\ntoken=[redacted] Bearer [redacted] ghp_[redacted] x-access-token:[redacted]",
    ] {
        assert_eq!(plain(text).as_str(), text);
    }
}

/// A code host chooses these texts: each shape looks at every byte a few times at most, not at the rest of the text from
/// every byte. Four times the text takes about four times as long, on a slow machine too; with the rest of the text it
/// would be sixteen times.
#[test]
fn a_hostile_text_is_read_in_linear_time() {
    const SECRET_PART: &str = "a";
    // The text of the last row also is a secret of the request, half as long: each place where it stands overlaps the
    // next one.
    let rows = [
        ("run --password ", "\\\"'", 400_000),
        ("", "-eyJ", 300_000),
        ("", "eyJaaaaaaaa.", 100_000),
        ("", "://", 400_000),
        ("", "-----BEGIN PRIVATE KEY", 50_000),
        ("-----BEGIN PRIVATE KEY-----", "-----END ", 100_000),
        ("", "\"token\":\"\\", 100_000),
        ("", "\u{212A}", 400_000),
        ("", "authorization ", 80_000),
        // Read with both rules for words.
        ("", "éauthorization:bearer ", 80_000),
        ("é", "éeyJaaaaaaaa.", 100_000),
        ("", SECRET_PART, 400_000),
    ];
    for (head, part, count) in rows {
        // The best of three, as other programs run beside this one.
        let time = move |count: usize| {
            let text = format!("{head}{}", part.repeat(count));
            let secrets: Vec<_> = (part == SECRET_PART)
                .then(|| Secret::new(part.repeat(count / 2)))
                .into_iter()
                .collect();
            let once = || {
                let began = Instant::now();
                HostText::new(&text, &secrets);
                began.elapsed()
            };
            iter::repeat_with(once).take(3).min().unwrap()
        };
        let (short, long) = end(&start(move || (time(count / 16), time(count / 4))));
        assert!(long < short * 8, "{part:?} took {short:?}, then {long:?}");
    }
}

// MARK: - Links and pages

#[test]
fn the_links_of_a_header_are_read_within_the_scope_only() {
    let github = url(GITHUB);
    let rows = [
        (
            r#"<https://api.github.com/x?page=2>; rel="next", <https://api.github.com/x?page=9>; rel="last""#,
            Some("https://api.github.com/x?page=2"),
        ),
        (
            r#"<https://api.github.com/x?page=9>; rel="last", <https://api.github.com/x?page=2>; rel="next""#,
            Some("https://api.github.com/x?page=2"),
        ),
        (
            "<https://api.github.com/x?page=2>; rel=next",
            Some("https://api.github.com/x?page=2"),
        ),
        (
            r#"<https://api.github.com/x?page=2>; REL="prev next""#,
            Some("https://api.github.com/x?page=2"),
        ),
        (r#"<https://api.github.com/x?page=9>; rel="last""#, None),
        (r#"<https://api.github.com/x?page=2>; rel="nextpage""#, None),
        (r#"https://api.github.com/x?page=2; rel="next""#, None),
        ("", None),
    ];
    for (header, expected) in rows {
        let next = next_link(Some(header), &github).unwrap();
        assert_eq!(next.as_ref().map(ApiUrl::as_str), expected, "{header}");
    }
    assert_eq!(next_link(None, &github), Ok(None));

    let rows = [
        ("https://api.github.com/x?per_page=100&page=6", Some(6)),
        ("https://api.github.com/x?page=0", None),
        ("https://api.github.com/x?page=-2", None),
        ("https://api.github.com/x?page=six", None),
        ("https://api.github.com/x?per_page=100", None),
        ("https://evil.example/x?page=6", None),
        ("http://api.github.com/x?page=6", None),
        ("https://api.github.com:8443/x?page=6", None),
        ("/x?page=6", None),
    ];
    for (link, expected) in rows {
        let header = format!(r#"<{link}>; rel="last""#);
        assert_eq!(last_page(Some(&header), &github), expected, "{link}");
    }
    assert_eq!(
        last_page(
            Some(r#"<https://api.github.com/x?page=2>; rel="next""#),
            &github
        ),
        None
    );
    // Enterprise serves its web pages on the same origin.
    let enterprise = url("https://ghe.example.com/api");
    let outside = r#"<https://ghe.example.com/x?page=6>; rel="last""#;
    assert_eq!(last_page(Some(outside), &enterprise), None);
}

#[test]
fn another_page_changes_only_the_page_of_a_url() {
    for (text, page, expected) in [
        (
            "https://api.github.com/x",
            2,
            "https://api.github.com/x?page=2",
        ),
        (
            "https://api.github.com/x?state=open&page=1&per_page=100",
            3,
            "https://api.github.com/x?state=open&per_page=100&page=3",
        ),
        (
            "https://api.github.com/x?page=1&page=4&q=a%26b%3Dc",
            5,
            "https://api.github.com/x?q=a%26b%3Dc&page=5",
        ),
        (
            "https://git.example.com/api/v4/projects/octo%2Fhello/labels?pages=1",
            2,
            "https://git.example.com/api/v4/projects/octo%2Fhello/labels?pages=1&page=2",
        ),
    ] {
        assert_eq!(url(text).with_page(page).as_str(), expected);
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
enum Style {
    GitHub,
    GitLab,
}

impl Style {
    fn first(self) -> ApiUrl {
        url(match self {
            Self::GitHub => "https://api.github.com/repos/octo/hello/labels",
            Self::GitLab => "https://git.example.com/api/v4/projects/octo%2Fhello/labels",
        })
    }

    fn scope(self) -> ApiUrl {
        url(match self {
            Self::GitHub => GITHUB,
            Self::GitLab => "https://git.example.com/api/v4",
        })
    }
}

/// The loop over a list as the clients of GitHub and GitLab have it today; they come in later phases. Its requests go into
/// `loaded`.
fn read_list(
    host: &dyn HostingHost,
    loaded: &mut Vec<Loaded>,
    style: Style,
    max_pages: i32,
) -> Result<Vec<Answer>, HostingError> {
    let scope = style.scope();
    let load_page = |host: &dyn HostingHost, loaded: &mut Vec<Loaded>, page: ApiUrl| {
        let request = Request::new(Method::Get, page, scope.clone(), vec![]).authorized(bearer());
        let answer = load(host, loaded, &request)?;
        match answer.status {
            200..300 => Ok(answer),
            _ => Err(request.failure(&answer)),
        }
    };
    let number = |answer: &Answer, name| answer.header(name)?.parse::<i32>().ok();
    let next_page = |answer: &Answer, page: &ApiUrl| {
        let next = next_link(answer.header("Link").as_deref(), &scope)?;
        let told = || number(answer, "X-Next-Page").map(|next| page.with_page(next));
        Ok(next.or_else(|| told().filter(|_| style == Style::GitLab)))
    };
    let mut answers = Vec::new();
    let mut next = Some(style.first());
    while let Some(page) = next.take().filter(|_| (answers.len() as i32) < max_pages) {
        let answer = load_page(host, loaded, page.clone())?;
        next = next_page(&answer, &page)?;
        let last = match style {
            Style::GitHub => last_page(answer.header("Link").as_deref(), &scope),
            Style::GitLab => number(&answer, "X-Total-Pages"),
        };
        answers.push(answer);
        if let Some(last) = last.filter(|_| answers.len() == 1 && next.is_some()) {
            for answer in later_pages(host, loaded, &page, last.min(max_pages), load_page)? {
                next = next_page(&answer, &page)?;
                answers.push(answer);
            }
        }
    }
    Ok(answers)
}

/// A list of 6 pages that holds every request, and tells the number of pages or not.
fn six_pages(style: Style, tells_last: bool) -> Fake {
    Fake::holding(move |sent| {
        let page = sent.page();
        let first = style.first();
        let link = |page, rel| format!("<{}>; rel=\"{rel}\"", first.with_page(page).as_str());
        let mut headers = Vec::new();
        match style {
            Style::GitHub => {
                let next = (page < 6).then(|| link(page + 1, "next"));
                let links = next.into_iter().chain(tells_last.then(|| link(6, "last")));
                headers.push(("Link", links.collect::<Vec<_>>().join(", ")));
            }
            Style::GitLab => {
                headers.push((
                    "X-Next-Page",
                    if page < 6 {
                        (page + 1).to_string()
                    } else {
                        String::new()
                    },
                ));
                headers.extend(tells_last.then(|| ("X-Total-Pages", "6".into())));
            }
        }
        let headers: Vec<_> = headers
            .iter()
            .map(|(name, value)| (*name, &**value))
            .collect();
        Ok(answer(200, &headers, &page.to_string()))
    })
}

fn bodies(answers: Vec<Answer>) -> Vec<String> {
    let bodies = answers
        .into_iter()
        .map(|answer| String::from_utf8(answer.body).unwrap());
    bodies.collect()
}

#[test]
fn a_list_loads_its_later_pages_four_at_a_time_and_in_order() {
    // Told the last page or not, the most pages, and which ones are asked for together.
    let rows: [(bool, i32, &[&[i32]]); 3] = [
        (true, 10, &[&[1], &[2, 3, 4, 5], &[6]]),
        (true, 3, &[&[1], &[2, 3]]),
        (false, 10, &[&[1], &[2], &[3], &[4], &[5], &[6]]),
    ];
    for style in [Style::GitHub, Style::GitLab] {
        for (tells_last, max_pages, waves) in rows {
            let fake = six_pages(style, tells_last);
            let host = fake.clone();
            let reading = start(move || {
                let mut loaded = Vec::new();
                let answers = read_list(&host, &mut loaded, style, max_pages);
                (answers.map(bodies), loaded)
            });
            for wave in waves {
                assert_eq!(fake.wait_held(wave.len()), *wave);
                // The last one first: what it ends in is not the order.
                for page in wave.iter().rev() {
                    fake.release(*page);
                }
            }
            let (pages, loaded) = end(&reading);
            let last = max_pages.min(6);
            let expected: Vec<_> = (1..=last).map(|page| page.to_string()).collect();
            assert_eq!(pages, Ok(expected), "{style:?}");
            assert_eq!(fake.sent_pages(), (1..=last).collect::<Vec<_>>());
            // The requests come back in page order too, on the thread that asked for the list.
            let told = loaded
                .iter()
                .map(|loaded| (loaded.url.as_str().to_owned(), loaded.status));
            let expected = (1..=last).map(|page| match page {
                1 => (style.first().as_str().to_owned(), 200),
                _ => (style.first().with_page(page).as_str().to_owned(), 200),
            });
            assert!(told.eq(expected), "{loaded:?}");
            let bearer = Some(format!("Bearer {TOKEN}"));
            assert!(fake.sent().iter().all(|sent| sent.authorization == bearer));
        }
    }
}

#[test]
fn a_next_link_is_followed_where_it_leads_but_never_out_of_the_scope() {
    const PAGE_2: &str =
        "https://api.github.com/repositories/1/pulls?state=open&per_page=100&page=2";
    let fake = Fake::new(|sent| {
        let link = format!("<{PAGE_2}>; rel=\"next\"");
        let headers: &[_] = if sent.page() == 1 {
            &[("Link", &*link)]
        } else {
            &[]
        };
        Ok(answer(200, headers, ""))
    });
    let read = read_list(&fake, &mut Vec::new(), Style::GitHub, 10);
    assert_eq!(read.map(|answers| answers.len()), Ok(2));
    assert_eq!(fake.sent()[1].url, PAGE_2);
    assert!(fake.sent().iter().all(|sent| !sent.url.contains(TOKEN)));

    for (style, link) in [
        (
            Style::GitHub,
            "https://evil.example/repos/octo/hello/pulls?page=2",
        ),
        (
            Style::GitHub,
            "http://api.github.com/repos/octo/hello/pulls?page=2",
        ),
        (
            Style::GitHub,
            "https://api.github.com:8443/repos/octo/hello/pulls?page=2",
        ),
        (Style::GitHub, "/repos/octo/hello/pulls?page=2"),
        (
            Style::GitLab,
            "https://evil.example/api/v4/projects/octo%2Fhello/labels?page=2",
        ),
        (Style::GitLab, "https://git.example.com/login?page=2"),
        (
            Style::GitLab,
            "https://git.example.com/api/v4/..%2F%CC%81x?page=2",
        ),
        (
            Style::GitLab,
            "https://git.example.com/api/v4/..%2F%E2%80%8Dx?page=2",
        ),
        (
            Style::GitLab,
            "https://git.example.com/api/v4/%D8%80%2F..%2Fx?page=2",
        ),
        (
            Style::GitLab,
            "https://git.example.com/api/v4/..%2F..%2Fuser%FF?page=2",
        ),
        (Style::GitLab, "https://git.example.com/api/v4/%FF?page=2"),
        (Style::GitLab, "https://git.example.com/api/v4/%2?page=2"),
        (
            Style::GitLab,
            "https://git.example.com/api/v4/..%3B/x?page=2",
        ),
        (
            Style::GitLab,
            "https://git.example.com/api/v4/..%00/x?page=2",
        ),
        (Style::GitLab, "https://git.example.com/api/v4/a%5Cb?page=2"),
        (Style::GitLab, "https://git.example.com/api/v4/a b?page=2"),
        (
            Style::GitLab,
            "https://git.example.com/api/v4/a\u{1}b?page=2",
        ),
    ] {
        let fake = Fake::new(move |_| {
            let header = format!("<{link}>; rel=\"next\"");
            Ok(answer(200, &[("Link", &header)], ""))
        });
        let refused = HostingError::InvalidResponse(plain("a next-page link to another host"));
        let read = read_list(&fake, &mut Vec::new(), style, 10);
        assert_eq!(read.map(drop), Err(refused), "{link}");
        assert_eq!(fake.sent().len(), 1);
    }
}

type Pages = Receiver<(Result<Vec<String>, HostingError>, Vec<Loaded>)>;

/// The pages 2 to `last` of a list of GitHub.
fn start_later_pages(fake: &Fake, last: i32) -> Pages {
    let host = fake.clone();
    start(move || {
        let mut loaded = Vec::new();
        let first = url("https://api.github.com/repos/octo/hello/labels?per_page=100");
        let pages = later_pages(&host, &mut loaded, &first, last, |host, loaded, page| {
            let request = get(page.as_str());
            let answer = load(host, loaded, &request)?;
            match answer.status {
                200 => Ok(answer),
                _ => Err(request.failure(&answer)),
            }
        });
        (pages.map(bodies), loaded)
    })
}

fn statuses(loaded: &[Loaded]) -> Vec<(String, u16)> {
    let told = loaded.iter().map(|loaded| {
        let page = loaded.url.as_str().rsplit_once("&page=").unwrap().1;
        (page.to_owned(), loaded.status)
    });
    told.collect()
}

#[test]
fn a_page_begins_as_another_ends_and_never_a_fifth_at_once() {
    let fake = Fake::holding(|sent| Ok(answer(200, &[], &sent.page().to_string())));
    let loading = start_later_pages(&fake, 6);
    assert_eq!(fake.wait_held(4), [2, 3, 4, 5]);
    fake.release(5);
    assert_eq!(fake.wait_held(4), [2, 3, 4, 6]);
    for page in [6, 4, 3, 2] {
        fake.release(page);
    }
    let (pages, _) = end(&loading);
    assert_eq!(pages.unwrap(), ["2", "3", "4", "5", "6"]);

    for last in [1, 0, -3] {
        let (pages, loaded) = end(&start_later_pages(&fake, last));
        assert_eq!((pages, loaded), (Ok(vec![]), vec![]));
    }
    assert_eq!(fake.sent().len(), 5);
}

#[test]
fn a_failed_page_or_a_cancel_drops_the_others_at_once() {
    let boom = HostingError::Http {
        status: 500,
        message: plain("boom"),
    };
    for (fails, expected, status) in [(true, boom, 500), (false, HostingError::Cancelled, 0)] {
        let fake = Fake::holding(|_| Ok(answer(500, &[], r#"{"message": "boom"}"#)));
        let loading = start_later_pages(&fake, 6);
        fake.wait_held(4);
        if fails {
            fake.release(3);
        } else {
            fake.token.cancel();
        }
        let (pages, loaded) = end(&loading);
        assert_eq!(pages, Err(expected));
        // Nobody answered the others, and page 6 was never asked for.
        assert!(fake.held_pages().is_empty());
        assert_eq!(fake.sent_pages(), [2, 3, 4, 5]);
        // All are told, so that the app's timings miss none.
        let told = [("2", 0), ("3", status), ("4", 0), ("5", 0)];
        assert_eq!(
            statuses(&loaded),
            told.map(|(page, status)| (page.to_owned(), status))
        );
        // A group that ended leaves nothing behind that holds the host app.
        assert_eq!(Arc::strong_count(&fake.app), 1);
        // The cancel of a group is not one of the op.
        assert_eq!(fake.token.is_cancelled(), !fails);
    }
}

#[test]
fn a_panic_in_a_group_drops_the_others_and_goes_on_in_the_caller() {
    let fake = Fake::holding(|_| Ok(answer(200, &[], "")));
    let host = fake.clone();
    let running = start(move || {
        let run = || {
            in_parallel(&host, &mut Vec::new(), 2, 2, |job_host, loaded, at| {
                if at == 1 {
                    host.wait_held(1);
                    panic!("{PLANTED}");
                }
                load(job_host, loaded, &get(GITHUB))
            })
        };
        let panic = catch_unwind(AssertUnwindSafe(run)).err().expect("a panic");
        (panic.downcast_ref::<String>().cloned())
            .or_else(|| panic.downcast_ref::<&str>().map(|text| (*text).to_owned()))
    });
    let text = end(&running).unwrap_or_default();
    assert!(!text.contains(PLANTED), "{text}");
    assert!(fake.held_pages().is_empty());
    assert_eq!(Arc::strong_count(&fake.app), 1);
}

// MARK: - Shared loads

type Loads = Arc<SharedLoads<String, &'static str>>;

const KEY: &str = "/repos/octo/hello/pulls/7";

/// Callers that read `KEY`, and the loads that they started.
struct Callers {
    loads: Loads,
    started: Receiver<u64>,
    start: Sender<u64>,
}

impl Callers {
    fn new() -> Self {
        let (start, started) = channel();
        Self {
            loads: Arc::new(SharedLoads::new()),
            started,
            start,
        }
    }

    fn join(&self, cancel: &CancelToken) -> Receiver<Result<String, HostingError>> {
        let (loads, cancel, started) = (self.loads.clone(), cancel.clone(), self.start.clone());
        start(move || {
            loads.join(
                KEY,
                &cancel,
                || "job",
                |id| {
                    started.send(id).unwrap();
                    Ok(())
                },
            )
        })
    }

    /// A caller that must find a running load. Nothing tells from outside that it waits, so this gives it time.
    fn join_running(&self, cancel: &CancelToken) -> Receiver<Result<String, HostingError>> {
        let caller = self.join(cancel);
        let started = self.started.recv_timeout(Duration::from_millis(200));
        assert_eq!(
            started,
            Err(RecvTimeoutError::Timeout),
            "it started a load of its own"
        );
        caller
    }

    fn next_started(&self) -> u64 {
        end(&self.started)
    }

    fn run(&self, id: u64, value: &str) {
        let value = value.to_owned();
        assert!(self.loads.run(id, |job| {
            assert_eq!(job, "job");
            Ok(value)
        }));
    }
}

#[test]
fn a_caller_that_gives_up_a_shared_load_does_not_stop_it() {
    // When the first caller, which started the load, is cancelled.
    #[derive(Debug, PartialEq)]
    enum When {
        WhileItWaits,
        DuringTheStart,
        /// Its load is in the table already, so others can wait for it.
        BeforeTheStart,
    }
    for when in [
        When::WhileItWaits,
        When::DuringTheStart,
        When::BeforeTheStart,
    ] {
        let callers = Callers::new();
        let (first, second, third) = (CancelToken::new(), CancelToken::new(), CancelToken::new());
        let leaving = match when {
            When::WhileItWaits => callers.join(&first),
            When::DuringTheStart | When::BeforeTheStart => {
                let (loads, cancel, started) =
                    (callers.loads.clone(), first.clone(), callers.start.clone());
                let is_before = when == When::BeforeTheStart;
                start(move || {
                    loads.join(
                        KEY,
                        &cancel,
                        || {
                            if is_before {
                                cancel.cancel();
                            }
                            "job"
                        },
                        |id| {
                            cancel.cancel();
                            started.send(id).unwrap();
                            Ok(())
                        },
                    )
                })
            }
        };
        let id = callers.next_started();
        let waiting = callers.join_running(&second);
        let also_leaving = callers.join_running(&third);
        first.cancel();
        third.cancel();
        // At once, and not when the load ends.
        assert_eq!(end(&leaving), Err(HostingError::Cancelled), "{when:?}");
        assert_eq!(end(&also_leaving), Err(HostingError::Cancelled));
        callers.run(id, "value");
        assert_eq!(end(&waiting), Ok("value".into()));
        // It ran once, and is kept no longer than that.
        assert!(!callers.loads.run(id, |_| Ok("again".into())));
        let later = callers.join(&second);
        callers.run(callers.next_started(), "fresh");
        assert_eq!(end(&later), Ok("fresh".into()));
    }

    // One that is cancelled before it asks starts nothing.
    let callers = Callers::new();
    let cancelled = CancelToken::new();
    cancelled.cancel();
    assert_eq!(end(&callers.join(&cancelled)), Err(HostingError::Cancelled));
    assert!(callers.started.try_recv().is_err());
}

#[test]
fn a_shared_load_that_fails_wakes_all_who_wait() {
    type Run = fn(&Loads, u64);
    let stopped = "the shared load stopped";
    let rows: [(Run, &str); 2] = [
        (
            |loads, id| assert!(loads.run(id, |_| Err(HostingError::Transport(plain("down"))))),
            "down",
        ),
        (
            |loads, id| {
                let run = || loads.run(id, |_| panic!("{PLANTED}"));
                assert!(catch_unwind(AssertUnwindSafe(run)).is_err());
            },
            stopped,
        ),
    ];
    let token = CancelToken::new();
    for (run, text) in rows {
        let callers = Callers::new();
        let first = callers.join(&token);
        let id = callers.next_started();
        let second = callers.join_running(&token);
        run(&callers.loads, id);
        for caller in [first, second] {
            assert_eq!(end(&caller), Err(HostingError::Transport(plain(text))));
        }
        // It left the table.
        let later = callers.join(&token);
        callers.run(callers.next_started(), "fresh");
        assert_eq!(end(&later), Ok("fresh".into()));
    }

    // One whose op did not start, with the second caller there before the start fails.
    let callers = Callers::new();
    let (fail, failing) = channel();
    let loads = callers.loads.clone();
    let (cancel, started) = (token.clone(), callers.start.clone());
    let first = start(move || {
        loads.join(
            KEY,
            &cancel,
            || "job",
            |id| {
                started.send(id).unwrap();
                end::<()>(&failing);
                Err(HostingError::Transport(plain("no op")))
            },
        )
    });
    let id = callers.next_started();
    let second = callers.join_running(&token);
    fail.send(()).unwrap();
    for caller in [first, second] {
        assert_eq!(end(&caller), Err(HostingError::Transport(plain("no op"))));
    }
    assert!(!callers.loads.run(id, |_| Ok("late".into())));
}

#[test]
fn a_write_ends_the_joining_but_not_the_load() {
    type Forget = fn(&Loads);
    let rows: [Forget; 3] = [
        |loads| loads.forget_after(KEY),
        |loads| loads.forget_after(&format!("{KEY}/merge")),
        |loads| loads.forget_all(),
    ];
    let token = CancelToken::new();
    for forget in rows {
        let callers = Callers::new();
        // Another pull request's write changes nothing.
        let old = callers.join(&token);
        let old_id = callers.next_started();
        callers.loads.forget_after(&format!("{KEY}7/merge"));
        let also_old = callers.join_running(&token);
        // Between registering the load and its run.
        forget(&callers.loads);
        let new = callers.join(&token);
        let new_id = callers.next_started();
        callers.run(old_id, "old");
        assert_eq!(end(&old), Ok("old".into()));
        assert_eq!(end(&also_old), Ok("old".into()));
        // The old one ended late, and left the place of the new one alone.
        let also_new = callers.join_running(&token);
        callers.run(new_id, "new");
        assert_eq!(end(&new), Ok("new".into()));
        assert_eq!(end(&also_new), Ok("new".into()));
    }
}

#[test]
fn a_cancel_and_a_failing_sibling_wake_a_child_that_waits_for_a_shared_load() {
    for sibling_fails in [true, false] {
        let fake = Fake::holding(|_| Err(HostingError::NotFound));
        let callers = Callers::new();
        let (host, loads, started) = (fake.clone(), callers.loads.clone(), callers.start.clone());
        let group = start(move || {
            in_parallel(&host, &mut Vec::new(), 2, 2, |host, loaded, at| {
                if at == 0 {
                    return load(host, loaded, &get(GITHUB)).map(|_| String::new());
                }
                loads.join(
                    KEY,
                    host.cancel_token(),
                    || "job",
                    |id| {
                        started.send(id).unwrap();
                        Ok(())
                    },
                )
            })
        });
        let id = callers.next_started();
        fake.wait_held(1);
        let other = callers.join_running(&CancelToken::new());
        let expected = if sibling_fails {
            fake.release(1);
            HostingError::NotFound
        } else {
            fake.token.cancel();
            HostingError::Cancelled
        };
        assert_eq!(end(&group), Err(expected));
        // The load is not the group's: it goes on for others.
        callers.run(id, "value");
        assert_eq!(end(&other), Ok("value".into()));
    }
}

/// The data of `InFlightLoadsTests`. A caller that is cancelled already leaves at once, so it tells whether there is a load
/// to join.
#[test]
fn a_write_ends_the_joining_of_its_path_and_of_those_above_it() {
    let github = "/repos/octo/hello";
    let gitlab = "/api/v4/projects/octo%2Fhello/merge_requests/7";
    let rows = [
        (KEY, format!("{github}/pulls/7"), true),
        (KEY, format!("{github}/pulls/7/reviews/1/comments"), true),
        (KEY, format!("{github}/pulls/70"), false),
        (KEY, format!("{github}/pulls"), false),
        (KEY, format!("{github}/issues/7/comments"), false),
        (gitlab, format!("{gitlab}/notes"), true),
        (
            gitlab,
            "/api/v4/projects/octo%2Fother/merge_requests/7/notes".into(),
            false,
        ),
    ];
    let other = "/repos/octo/hello/pulls/8";
    let register = |key: &str| {
        let loads = SharedLoads::<String, ()>::new();
        for key in [key, other] {
            let cancel = CancelToken::new();
            let start = |_| {
                cancel.cancel();
                Ok(())
            };
            let result = loads.join(key, &cancel, || (), start);
            assert_eq!(result, Err(HostingError::Cancelled));
        }
        loads
    };
    let cancelled = CancelToken::new();
    cancelled.cancel();
    let runs = |loads: &SharedLoads<String, ()>, key: &str| {
        let joined = loads.join_running(key, &cancelled);
        assert!(joined.is_none() || joined == Some(Err(HostingError::Cancelled)));
        joined.is_some()
    };
    for (key, written, drops) in rows {
        let loads = register(key);
        assert!(runs(&loads, key) && runs(&loads, other));
        assert!(!runs(&loads, "/repos/octo/hello"));
        loads.forget_after(&written);
        assert_eq!(runs(&loads, key), !drops, "{written}");
        assert!(runs(&loads, other), "{written}");
    }
    let loads = register(KEY);
    loads.forget_all();
    assert!(!runs(&loads, KEY) && !runs(&loads, other));
    // Only the key itself.
    let loads = register(KEY);
    let mut is_changed = false;
    loads.forget(KEY, || is_changed = true);
    assert!(is_changed && !runs(&loads, KEY) && runs(&loads, other));
}

// MARK: - The cache

const LABELS: &str = "https://api.github.com/repos/octo/hello/labels";
const PULL: &str = "https://api.github.com/repos/octo/hello/pulls/7";

fn account(login: &str) -> AccountKey {
    AccountKey::new("profile", HostingKind::GitHub, "github.com", None, login)
}

fn repository(host: &str, path: &[&str]) -> RepositoryKey {
    RepositoryKey {
        host: host.into(),
        path: path.iter().map(|part| (*part).into()).collect(),
    }
}

fn hello() -> RepositoryKey {
    repository("github.com", &["octo", "hello"])
}

fn cache() -> Cache {
    Cache::new(SystemTime::now)
}

/// A code host that gives each answer to a GET a weak `ETag`, and a 304 without anything else to who has it.
fn tagging(reply: impl Fn(&Sent) -> Answer + Send + Sync + 'static) -> Fake {
    Fake::new(move |sent| {
        let mut answer = reply(sent);
        let etag = format!("W/\"{}\"", String::from_utf8_lossy(&answer.body));
        if sent.header("If-None-Match") == Some(&etag) {
            return Ok(self::answer(304, &[], ""));
        }
        answer.headers.push(("etag".into(), etag));
        Ok(answer)
    })
}

/// Answers with the token that asks.
fn personal() -> Fake {
    tagging(|sent| answer(200, &[], sent.authorization.as_deref().unwrap_or("nobody")))
}

fn as_token(address: &str, token: &str) -> Request {
    let token = Authorization::bearer(&Secret::new(token));
    get(address).authorized(Some(token.unwrap_or_else(|error| panic!("{error}"))))
}

/// The body that `account` gets, and the status that the code host answered.
fn read(
    cache: &Cache,
    account: Option<&AccountKey>,
    fake: &Fake,
    request: &Request,
) -> (String, u16) {
    let mut loaded = Vec::new();
    let answer = cache.load(account, fake, &mut loaded, request);
    let answer = answer.unwrap_or_else(|error| panic!("{error}"));
    assert_eq!((answer.status, loaded.len()), (200, 1));
    (String::from_utf8(answer.body).unwrap(), loaded[0].status)
}

/// Whether each request so far asked with an `ETag`.
fn asked_with_etag(fake: &Fake) -> Vec<bool> {
    let sent = fake.sent();
    sent.iter()
        .map(|sent| sent.header("If-None-Match").is_some())
        .collect()
}

#[test]
fn two_accounts_never_get_the_answers_of_each_other() {
    let (cache, fake) = (cache(), personal());
    let (a, b) = (account("a"), account("b"));
    for status in [200, 304] {
        for (account, token) in [(&a, "token-a"), (&b, "token-b")] {
            let read = read(&cache, Some(account), &fake, &as_token(PULL, token));
            assert_eq!(read, (format!("Bearer {token}"), status));
        }
    }
    assert_eq!(asked_with_etag(&fake), [false, false, true, true]);
    for (account, login) in [(&a, "a"), (&b, "b")] {
        let list = cache.list(Some(account), &hello(), "labels", || Ok(login));
        assert_eq!(list, Ok(login));
    }
}

#[test]
fn without_an_account_nothing_is_kept() {
    let (cache, fake) = (cache(), personal());
    for round in 0..2 {
        read(&cache, None, &fake, &as_token(PULL, "token-a"));
        let list = cache.list(None, &hello(), "labels", || Ok(round));
        assert_eq!(list, Ok(round));
    }
    assert_eq!(asked_with_etag(&fake), [false, false]);
}

#[test]
fn the_key_of_an_account_has_all_its_parts_and_no_token() {
    let key = |profile, kind, host, base, login| AccountKey::new(profile, kind, host, base, login);
    let github = HostingKind::GitHub;
    let octo = key("1", github, "github.com", None, "octo");
    assert_eq!(octo, key("1", github, "GitHub.COM", None, "octo"));
    for other in [
        key("2", github, "github.com", None, "octo"),
        key("1", HostingKind::GitLab, "github.com", None, "octo"),
        key("1", github, "ghe.example.com", None, "octo"),
        key("1", github, "github.com", Some("/api"), "octo"),
        key("1", github, "github.com", None, "other"),
    ] {
        assert_ne!(octo, other);
    }
    // So a renewed token finds the same answers.
    let (cache, fake) = (cache(), tagging(|_| answer(200, &[], "pull")));
    for (token, status) in [("token-a", 200), ("token-a2", 304)] {
        let read = read(&cache, Some(&octo), &fake, &as_token(PULL, token));
        assert_eq!(read, ("pull".into(), status));
    }
}

#[test]
fn a_304_gives_back_the_body_and_the_paging_headers() {
    let paging = [
        ("link", "<x>; rel=\"next\""),
        ("X-Next-Page", "2"),
        ("X-Total-Pages", "3"),
    ];
    let other = [("Content-Type", "application/json"), ("Set-Cookie", "s=1")];
    let headers = [&paging[..], &other[..]].concat();
    let (cache, fake) = (cache(), tagging(move |_| answer(200, &headers, "[7]")));
    let octo = account("octo");
    read(&cache, Some(&octo), &fake, &get(PULL));
    let rebuilt = cache.load(Some(&octo), &fake, &mut Vec::new(), &get(PULL));
    let rebuilt = rebuilt.unwrap_or_else(|error| panic!("{error}"));
    assert_eq!(asked_with_etag(&fake), [false, true]);
    assert_eq!((rebuilt.status, &*rebuilt.body), (200, &b"[7]"[..]));
    assert_eq!(rebuilt.headers.len(), 3);
    for (name, value) in paging {
        assert_eq!(rebuilt.header(name).as_deref(), Some(value));
    }

    // One that nobody asked for stays what it is.
    let fake = Fake::new(|_| Ok(answer(304, &[], "")));
    let passed = cache.load(Some(&account("new")), &fake, &mut Vec::new(), &get(PULL));
    assert_eq!(passed.map(|answer| answer.status), Ok(304));
}

#[test]
fn only_the_answer_to_a_get_with_an_etag_is_kept() {
    let etag = [("ETag", "W/\"1\"")];
    let rows = [
        (Method::Get, answer(200, &etag, "body"), true),
        (Method::Get, answer(200, &[], "body"), false),
        (Method::Get, answer(404, &etag, "body"), false),
        (Method::Get, answer(203, &etag, "body"), false),
        (Method::Post, answer(200, &etag, "body"), false),
        (Method::Put, answer(200, &etag, "body"), false),
        (Method::Patch, answer(200, &etag, "body"), false),
        (Method::Delete, answer(200, &etag, "body"), false),
    ];
    for (method, answer, is_kept) in rows {
        let place = format!("{method:?} {}", answer.status);
        let (cache, fake) = (cache(), Fake::new(move |_| Ok(answer.clone())));
        let request = request(method, PULL, GITHUB);
        for _ in 0..2 {
            let answer = cache.load(Some(&account("a")), &fake, &mut Vec::new(), &request);
            assert!(answer.is_ok());
        }
        assert_eq!(asked_with_etag(&fake), [false, is_kept], "{place}");
    }
}

#[test]
fn an_answer_is_kept_for_its_url_and_its_accept() {
    let (cache, fake) = (cache(), tagging(|_| answer(200, &[], "body")));
    let octo = account("octo");
    let asking = |address: &str, accept: Option<&str>| {
        let headers = accept.map(|accept| ("Accept", accept.to_owned()));
        let request = Request::new(
            Method::Get,
            url(address),
            url(GITHUB),
            headers.into_iter().collect(),
        );
        read(&cache, Some(&octo), &fake, &request).1
    };
    let full = Some("application/vnd.github.full+json");
    assert_eq!(asking(PULL, full), 200);
    assert_eq!(asking(PULL, Some("application/vnd.github.diff")), 200);
    assert_eq!(asking(PULL, None), 200);
    assert_eq!(asking(&format!("{PULL}?page=1"), full), 200);
    assert_eq!(asking(PULL, full), 304);
}

#[test]
fn a_list_of_three_pages_has_all_its_items_when_every_page_is_a_304() {
    let commits = "repos/octo/hello/pulls/7/commits";
    let gitlab = "https://git.example.com/api/v4";
    let hosts = [
        (GITHUB, format!("{GITHUB}{commits}"), true),
        (
            gitlab,
            format!("{gitlab}/projects/octo%2Fhello/merge_requests/7/commits"),
            false,
        ),
    ];
    for (scope, address, is_github) in hosts {
        let first = url(&address);
        let list = first.clone();
        let fake = tagging(move |sent| {
            let page = sent.page();
            let body = format!("c{} c{} ", page * 2 - 1, page * 2);
            if !is_github {
                let next = if page < 3 {
                    format!("{}", page + 1)
                } else {
                    String::new()
                };
                return answer(
                    200,
                    &[("X-Next-Page", &next), ("X-Total-Pages", "3")],
                    &body,
                );
            }
            let last = format!("<{}>; rel=\"last\"", list.with_page(3).as_str());
            answer(200, &[("Link", &last)], &body)
        });
        let (cache, octo) = (cache(), account("octo"));
        let request = |address: &str| request(Method::Get, address, scope);
        let read = || {
            let mut loaded = Vec::new();
            let page = cache.load(Some(&octo), &fake, &mut loaded, &request(&address));
            let page = page.unwrap_or_else(|error| panic!("{error}"));
            let last = if is_github {
                last_page(page.header("Link").as_deref(), &url(scope))
            } else {
                page.header("X-Total-Pages")
                    .and_then(|last| last.parse().ok())
            };
            let later = later_pages(
                &fake,
                &mut loaded,
                &first,
                last.unwrap(),
                |host, loaded, url| cache.load(Some(&octo), host, loaded, &request(url.as_str())),
            );
            let later = later.unwrap_or_else(|error| panic!("{error}"));
            let items: Vec<_> = (iter::once(page).chain(later))
                .map(|answer| String::from_utf8(answer.body).unwrap())
                .collect();
            let statuses: Vec<_> = loaded.iter().map(|loaded| loaded.status).collect();
            (items.concat(), statuses)
        };
        let all = "c1 c2 c3 c4 c5 c6 ".to_owned();
        assert_eq!(read(), (all.clone(), vec![200; 3]), "{address}");
        assert_eq!(read(), (all, vec![304; 3]), "{address}");
    }
}

#[test]
fn the_cache_keeps_32_mb_of_bodies_of_at_most_4_mb() {
    const LARGEST: usize = 4 << 20;
    const FIT: usize = 8;
    // Each address ends with the size of its body.
    let fake = Fake::new(|sent| {
        let size = sent.url.rsplit('/').next().unwrap().parse().unwrap();
        let etag = format!("\"{}\"", sent.url);
        if sent.header("If-None-Match").is_some() {
            return Ok(answer(304, &[], ""));
        }
        Ok(Answer {
            body: vec![b'x'; size],
            ..answer(200, &[("ETag", &etag)], "")
        })
    });
    let (cache, octo) = (cache(), account("octo"));
    let status = |at: usize, size: usize| {
        let address = format!("{GITHUB}{at}/{size}");
        read(&cache, Some(&octo), &fake, &get(&address)).1
    };
    for _ in 0..2 {
        assert_eq!(status(0, LARGEST + 1), 200);
    }
    for at in 0..FIT {
        assert_eq!(status(at, LARGEST), 200);
    }
    // All fit, and the first is now the one used last.
    for at in (0..FIT).rev() {
        assert_eq!(status(at, LARGEST), 304);
    }
    assert_eq!(status(FIT, LARGEST), 200);
    for at in (0..FIT - 1).chain([FIT]) {
        assert_eq!(status(at, LARGEST), 304, "{at}");
    }
    assert_eq!(status(FIT - 1, LARGEST), 200);
}

/// One address whose body changes: the new one takes the place of the old one, and its bytes.
#[test]
fn a_changed_answer_replaces_the_one_before() {
    let round = AtomicUsize::new(0);
    let fake = Fake::new(move |_| {
        let etag = format!("\"{}\"", round.fetch_add(1, Ordering::Relaxed));
        Ok(Answer {
            body: vec![b'x'; 4 << 20],
            ..answer(200, &[("ETag", &etag)], "")
        })
    });
    let (cache, octo) = (cache(), account("octo"));
    let other = tagging(|_| answer(200, &[], "other"));
    assert_eq!(read(&cache, Some(&octo), &other, &get(LABELS)).1, 200);
    for _ in 0..12 {
        read(&cache, Some(&octo), &fake, &get(PULL));
    }
    let sent = fake.sent();
    let etags: Vec<_> = sent
        .iter()
        .map(|sent| sent.header("If-None-Match"))
        .collect();
    assert_eq!(etags[..3], [None, Some("\"0\""), Some("\"1\"")]);
    assert_eq!(read(&cache, Some(&octo), &other, &get(LABELS)).1, 304);
}

#[test]
fn a_list_is_read_once_until_a_write_to_it() {
    let (cache, octo) = (cache(), account("octo"));
    let reads = AtomicUsize::new(0);
    let read = |repository: &RepositoryKey| {
        let read = || Ok(reads.fetch_add(1, Ordering::Relaxed) + 1);
        cache.list(Some(&octo), repository, "labels", read).unwrap()
    };
    assert_eq!((read(&hello()), read(&hello())), (1, 1));
    // Other lists, another account, another repository.
    cache.forget(&octo, &hello(), &["users".into(), "repository".into()]);
    cache.forget(&account("other"), &hello(), &["labels".into()]);
    let other = repository("github.com", &["octo", "other"]);
    cache.forget(&octo, &other, &["labels".into()]);
    assert_eq!(read(&hello()), 1);
    // The repository is compared exactly.
    assert_eq!(read(&repository("GitHub.com", &["octo", "hello"])), 2);
    assert_eq!(read(&repository("github.com", &["octo/hello"])), 3);
    cache.forget(&octo, &hello(), &["users".into(), "labels".into()]);
    assert_eq!(read(&hello()), 4);
}

#[test]
fn a_list_that_failed_or_was_read_across_a_write_is_not_kept() {
    let (cache, octo) = (cache(), account("octo"));
    let list = |value: Result<&'static str, HostingError>, writes: bool| {
        cache.list(Some(&octo), &hello(), "labels", || {
            if writes {
                cache.forget(&octo, &hello(), &["labels".into()]);
            }
            value
        })
    };
    assert_eq!(
        list(Err(HostingError::NotFound), false),
        Err(HostingError::NotFound)
    );
    assert_eq!(list(Ok("old"), true), Ok("old"));
    assert_eq!(list(Ok("new"), false), Ok("new"));
    assert_eq!(list(Ok("newer"), false), Ok("new"));
}

#[test]
fn a_list_lives_for_five_minutes_and_256_are_kept() {
    /// In seconds. Only this test uses it.
    static CLOCK: AtomicUsize = AtomicUsize::new(1_000_000);
    let cache = Cache::new(|| {
        let seconds = CLOCK.load(Ordering::Relaxed) as u64;
        SystemTime::UNIX_EPOCH + Duration::from_secs(seconds)
    });
    let octo = account("octo");
    let is_kept = |name: &str| {
        let mut is_kept = true;
        let list = cache.list(Some(&octo), &hello(), name, || {
            is_kept = false;
            Ok(())
        });
        assert_eq!(list, Ok(()));
        is_kept
    };
    assert!(!is_kept("labels"));
    CLOCK.fetch_add(299, Ordering::Relaxed);
    assert!(is_kept("labels"));
    CLOCK.fetch_add(1, Ordering::Relaxed);
    assert!(!is_kept("labels"));
    // A clock that was set back does not make a list live longer.
    CLOCK.fetch_sub(10, Ordering::Relaxed);
    assert!(!is_kept("labels"));

    for at in 1..256 {
        CLOCK.fetch_add(1, Ordering::Relaxed);
        assert!(!is_kept(&format!("{at}")));
    }
    assert!(is_kept("labels"));
    assert!(!is_kept("one more"));
    assert!(!is_kept("labels"), "the oldest goes first");
    assert!(is_kept("255"));
}

// MARK: - The device flow

const DEVICE_CODE: &str = "made-up-device-code";
const RENEWAL: &str = "made-up-refresh-token";

/// What the flow sends and how long it waits, with these answers one after another. The last one stays.
fn answering(answers: &[(u16, Value)]) -> Fake {
    let answers: Vec<_> = answers
        .iter()
        .map(|(status, body)| (*status, body.to_string()))
        .collect();
    let next = AtomicUsize::new(0);
    Fake::new(move |_| {
        let at = next.fetch_add(1, Ordering::Relaxed).min(answers.len() - 1);
        let (status, body) = &answers[at];
        Ok(answer(*status, &[], body))
    })
}

fn flow(kind: HostingKind, base_path: &[&str]) -> DeviceFlow {
    DeviceFlow::new(kind, "Git.example.com", base_path, "app-id").unwrap()
}

/// The result of an op without what it holds: a code or tokens have no `Debug`.
fn poll(
    flow: &DeviceFlow,
    fake: &Fake,
    expires_in: i32,
    interval: i32,
) -> Result<Vec<String>, DeviceError> {
    let code = Secret::new(DEVICE_CODE);
    let tokens = flow.wait(fake, &code, expires_in, interval, &mut |_| {})?;
    Ok(shown(&tokens))
}

fn renew(flow: &DeviceFlow, fake: &Fake) -> Result<Vec<String>, DeviceError> {
    let tokens = flow.refresh(fake, &Secret::new(RENEWAL), &mut |_| {})?;
    Ok(shown(&tokens))
}

fn shown(tokens: &Tokens) -> Vec<String> {
    let refresh = tokens
        .refresh
        .as_ref()
        .map(|token| token.expose().to_owned());
    let expires_in = tokens.expires_in.map(|seconds| seconds.to_string());
    iter::once(tokens.access.expose().to_owned())
        .chain(refresh)
        .chain(expires_in)
        .collect()
}

fn hosting(error: HostingError) -> DeviceError {
    DeviceError::Hosting(error)
}

fn unexpected(text: &str) -> DeviceError {
    hosting(HostingError::InvalidResponse(plain(text)))
}

#[test]
fn a_sign_in_asks_only_the_endpoints_of_its_host() {
    let code = json!({"device_code": DEVICE_CODE, "user_code": "ABCD-1234", "expires_in": 900, "interval": 5,
        "verification_uri": "https://git.example.com/device"});
    let token = json!({"access_token": TOKEN});
    let grant = "grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code";
    let rows: [(HostingKind, &[&str], &str, &str); 3] = [
        (
            HostingKind::GitHub,
            &[],
            "/login/device/code",
            "/login/oauth/access_token",
        ),
        (
            HostingKind::GitLab,
            &[],
            "/oauth/authorize_device",
            "/oauth/token",
        ),
        (
            HostingKind::GitLab,
            &["a", "b"],
            "/a/b/oauth/authorize_device",
            "/a/b/oauth/token",
        ),
    ];
    for (kind, base_path, code_path, token_path) in rows {
        let fake = answering(&[(200, code.clone()), (200, token.clone())]);
        let flow = flow(kind, base_path);
        let mut loaded = Vec::new();
        let started = flow.start(&fake, &["repo", "read:org"], &mut |request| {
            loaded.push(request)
        });
        let started = started.unwrap_or_else(|error| panic!("{error:?}"));
        assert_eq!(started.code.expose(), DEVICE_CODE);
        assert_eq!(
            (
                started.user_code.as_str(),
                started.expires_in,
                started.interval
            ),
            ("ABCD-1234", 900, 5)
        );
        assert_eq!(started.verification_uri, "https://git.example.com/device");
        assert_eq!(started.verification_uri_complete, None);
        assert_eq!(poll(&flow, &fake, 900, 5), Ok(vec![TOKEN.into()]));
        assert_eq!(renew(&flow, &fake), Ok(vec![TOKEN.into()]));
        let bodies = [
            "client_id=app-id&scope=repo%20read%3Aorg".into(),
            format!("client_id=app-id&device_code={DEVICE_CODE}&{grant}"),
            format!("client_id=app-id&grant_type=refresh_token&refresh_token={RENEWAL}"),
        ];
        let sent = fake.sent();
        assert_eq!(sent.len(), 3);
        for ((sent, path), body) in sent
            .iter()
            .zip([code_path, token_path, token_path])
            .zip(bodies)
        {
            assert_eq!(sent.url, format!("https://git.example.com{path}"));
            assert_eq!((sent.method, &sent.body), ("POST", &body));
            assert_eq!(sent.header("Accept"), Some("application/json"));
            assert_eq!(sent.header("User-Agent"), Some("Histq"));
            assert_eq!(
                sent.header("Content-Type"),
                Some("application/x-www-form-urlencoded")
            );
            assert_eq!(sent.authorization, None);
        }
        let told: Vec<_> = (loaded.iter())
            .map(|loaded| (loaded.url.as_str(), loaded.status))
            .collect();
        assert_eq!(told, [(sent[0].url.as_str(), 200)]);
    }
    for host in ["git.example.com/x", "user@git.example.com", ""] {
        let refused = DeviceFlow::new(HostingKind::GitHub, host, &[], "app-id").err();
        assert_eq!(
            refused.and_then(|error| error.kind()),
            Some(Kind::InvalidHost),
            "{host}"
        );
    }
    let refused = DeviceFlow::new(HostingKind::GitLab, "git.example.com", &[".."], "app-id").err();
    assert_eq!(
        refused.and_then(|error| error.kind()),
        Some(Kind::ValidationFailed)
    );
}

/// Its form holds the device code or the refresh token.
#[test]
fn a_sign_in_follows_a_redirect_only_where_its_secrets_may_go() {
    let github = flow(HostingKind::GitHub, &[]);
    let gitlab = flow(HostingKind::GitLab, &["gitlab"]);
    let rows = [
        (&github, "https://git.example.com/other", true),
        (
            &github,
            "https://evil.example.com/login/oauth/access_token",
            false,
        ),
        (
            &github,
            "http://git.example.com/login/oauth/access_token",
            false,
        ),
        (&gitlab, "https://git.example.com/gitlab/oauth/token2", true),
        (&gitlab, "https://git.example.com/other/oauth/token", false),
        (
            &gitlab,
            "https://git.example.com/gitlab/oauth2/token",
            false,
        ),
        (
            &gitlab,
            "https://git.example.com/gitlab/oauth/../token",
            false,
        ),
        (
            &gitlab,
            "https://evil.example.com/gitlab/oauth/token",
            false,
        ),
    ];
    for (flow, target, is_followed) in rows {
        for renews in [false, true] {
            let fake = Fake::new(move |sent: &Sent| {
                let is_target = sent.url == target;
                Ok(if is_target {
                    answer(200, &[], &json!({"access_token": TOKEN}).to_string())
                } else {
                    redirect(307, target)
                })
            });
            let result = if renews {
                renew(flow, &fake)
            } else {
                poll(flow, &fake, 900, 5)
            };
            assert_eq!(result.is_ok(), is_followed, "{target}");
            assert_eq!(
                fake.sent().len(),
                if is_followed { 2 } else { 1 },
                "{target}"
            );
        }
    }
}

#[test]
fn a_poll_waits_as_long_as_the_code_host_asks_but_not_for_days() {
    let pending = (200, json!({"error": "authorization_pending"}));
    let slow = (200, json!({"error": "slow_down"}));
    let slow_for = |interval| (200, json!({"error": "slow_down", "interval": interval}));
    let token = (200, json!({"access_token": TOKEN}));
    // Answers, `expires_in`, `interval`, the seconds waited, and whether a token came.
    type Row = (Vec<(u16, Value)>, i32, i32, Vec<u64>, bool);
    let rows: [Row; 8] = [
        (
            vec![pending.clone(), slow.clone(), token.clone()],
            900,
            5,
            vec![5, 5, 10],
            true,
        ),
        (
            vec![slow_for(8), slow_for(30), token.clone()],
            900,
            5,
            vec![5, 10, 30],
            true,
        ),
        (vec![pending.clone()], 12, 5, vec![5, 5, 5], false),
        (vec![token.clone()], 0, 5, vec![], false),
        (vec![token.clone()], -1, 5, vec![], false),
        (vec![token.clone()], 900, 0, vec![1], true),
        (
            vec![slow_for(2_000_000_000), pending.clone()],
            i32::MAX,
            86400,
            vec![60; 30],
            false,
        ),
        (
            vec![slow; 12].into_iter().chain([token]).collect(),
            900,
            1,
            vec![1, 6, 11, 16, 21, 26, 31, 36, 41, 46, 51, 56, 60],
            true,
        ),
    ];
    for kind in [HostingKind::GitHub, HostingKind::GitLab] {
        for (answers, expires_in, interval, waits, is_signed_in) in &rows {
            // GitLab has the same states in a 400.
            let answers: Vec<_> = (answers.iter())
                .map(|(status, body)| {
                    let is_state = kind == HostingKind::GitLab && body.get("error").is_some();
                    (if is_state { 400 } else { *status }, body.clone())
                })
                .collect();
            let fake = answering(&answers);
            let result = poll(&flow(kind, &[]), &fake, *expires_in, *interval);
            assert_eq!(fake.waits(), *waits, "{answers:?}");
            assert_eq!(fake.sent().len(), waits.len());
            let expected = if *is_signed_in {
                Ok(vec![TOKEN.into()])
            } else {
                Err(DeviceError::Expired)
            };
            assert_eq!(result, expected);
        }
    }

    let fake = answering(&[pending]);
    fake.token.cancel();
    let cancelled = poll(&flow(HostingKind::GitHub, &[]), &fake, 900, 5);
    assert_eq!(cancelled, Err(hosting(HostingError::Cancelled)));
    assert!(fake.sent().is_empty());
}

/// What a start, a poll and a renewal make of the same answer.
#[test]
fn an_answer_is_read_as_strictly_as_both_apps_do() {
    let failed = |code: &str, description: Option<&str>| DeviceError::Failed {
        code: plain(code),
        description: description.map(plain),
    };
    let http = |status, text: &str| {
        hosting(HostingError::Http {
            status,
            message: plain(text),
        })
    };
    let no_code = || unexpected("unexpected JSON for DeviceCode");
    let no_answer = || unexpected("unexpected JSON for Answer");
    let neither = || unexpected("neither a token nor an error");
    let unusable = || unexpected("an unusable token");
    let (github, gitlab) = (HostingKind::GitHub, HostingKind::GitLab);
    let rows = [
        (
            github,
            200,
            json!({"error": "access_denied"}),
            failed("access_denied", None),
            DeviceError::AccessDenied,
            http(400, "access_denied"),
        ),
        (
            github,
            200,
            json!({"error": "expired_token"}),
            failed("expired_token", None),
            DeviceError::Expired,
            http(400, "expired_token"),
        ),
        (
            github,
            200,
            json!({"error": "disabled", "error_description": "Not here"}),
            failed("disabled", Some("Not here")),
            failed("disabled", Some("Not here")),
            http(400, "disabled"),
        ),
        (
            github,
            400,
            json!({"error": "bad", "error_description": "No"}),
            failed("bad", Some("No")),
            failed("bad", Some("No")),
            http(400, "No"),
        ),
        (
            github,
            404,
            json!({"error": "Not Found"}),
            failed("Not Found", None),
            failed("Not Found", None),
            hosting(HostingError::NotFound),
        ),
        (
            gitlab,
            400,
            json!({"error": "access_denied"}),
            failed("access_denied", None),
            DeviceError::AccessDenied,
            http(400, "access_denied"),
        ),
        (
            gitlab,
            400,
            json!({"error": "authorization_pending", "interval": "5"}),
            http(400, "authorization_pending"),
            http(400, "authorization_pending"),
            http(400, "authorization_pending"),
        ),
        // One without the device flow may still have an `error`.
        (
            gitlab,
            404,
            json!({"status": 404, "error": "Not Found"}),
            hosting(HostingError::NotFound),
            hosting(HostingError::NotFound),
            hosting(HostingError::NotFound),
        ),
        (
            gitlab,
            401,
            json!({"error": "invalid_client"}),
            failed("invalid_client", None),
            failed("invalid_client", None),
            hosting(HostingError::Unauthorized),
        ),
        (
            gitlab,
            502,
            json!("<html>"),
            http(502, ""),
            http(502, ""),
            http(502, ""),
        ),
        (
            github,
            302,
            json!(null),
            http(302, ""),
            http(302, ""),
            http(302, ""),
        ),
        (github, 200, json!({}), no_code(), neither(), neither()),
        (
            github,
            200,
            json!({"error": null, "access_token": null}),
            no_code(),
            neither(),
            neither(),
        ),
        (github, 200, json!([]), no_code(), no_answer(), no_answer()),
        (
            github,
            200,
            json!({"access_token": 5}),
            no_code(),
            no_answer(),
            no_answer(),
        ),
        (
            github,
            200,
            json!({"access_token": TOKEN, "expires_in": "900"}),
            no_code(),
            no_answer(),
            no_answer(),
        ),
        (
            github,
            200,
            json!({"access_token": TOKEN, "expires_in": 1.5}),
            no_code(),
            no_answer(),
            no_answer(),
        ),
        (
            github,
            200,
            json!({"access_token": "two words"}),
            no_code(),
            unusable(),
            unusable(),
        ),
        (
            github,
            200,
            json!({"access_token": ""}),
            no_code(),
            unusable(),
            unusable(),
        ),
        (
            github,
            200,
            json!({"access_token": TOKEN, "refresh_token": "line\nbreak"}),
            no_code(),
            unusable(),
            unusable(),
        ),
    ];
    for (kind, status, body, of_start, of_poll, of_renewal) in rows {
        let flow = flow(kind, &[]);
        let fake = answering(&[(status, body.clone())]);
        let started = flow.start(&fake, &[], &mut |_| {}).err();
        assert_eq!(started, Some(of_start), "start: {status} {body}");
        assert_eq!(
            poll(&flow, &fake, 900, 5),
            Err(of_poll),
            "poll: {status} {body}"
        );
        assert_eq!(
            renew(&flow, &fake),
            Err(of_renewal),
            "renewal: {status} {body}"
        );
    }

    // A code without one of its fields, or with one of another type.
    let code = json!({"device_code": "c", "user_code": "u", "verification_uri": "v", "expires_in": 9, "interval": 5,
        "verification_uri_complete": "w"});
    let start = |body: &Value| {
        flow(github, &[]).start(&answering(&[(200, body.clone())]), &[], &mut |_| {})
    };
    let started = start(&code).unwrap_or_else(|error| panic!("{error:?}"));
    assert_eq!(started.verification_uri_complete.as_deref(), Some("w"));
    for name in [
        "device_code",
        "user_code",
        "verification_uri",
        "expires_in",
        "interval",
    ] {
        for value in [Value::Null, json!(true)] {
            let mut code = code.clone();
            code[name] = value;
            assert_eq!(start(&code).err(), Some(no_code()), "{code}");
        }
    }
}

/// Each is looked for in every text that an error shows, so a code host must not choose how long that takes.
#[test]
fn a_device_code_or_token_over_64_kb_is_refused() {
    let github = flow(HostingKind::GitHub, &[]);
    let (longest, longer) = ("a".repeat(65_536), "a".repeat(65_537));
    let start = |code: &str| {
        let code = json!({"device_code": code, "user_code": "u", "verification_uri": "v", "expires_in": 9,
            "interval": 5});
        let started = github.start(&answering(&[(200, code)]), &[], &mut |_| {});
        started.map(|started| started.code.expose().len())
    };
    assert_eq!(start(&longest), Ok(65_536));
    assert_eq!(
        start(&longer),
        Err(unexpected("unexpected JSON for DeviceCode"))
    );
    let unusable = || Err(unexpected("an unusable token"));
    for (access, refresh, is_taken) in [
        (&*longest, &*longest, true),
        (&*longer, RENEWAL, false),
        (TOKEN, &*longer, false),
    ] {
        let tokens = || {
            answering(&[(
                200,
                json!({"access_token": access, "refresh_token": refresh}),
            )])
        };
        let expected = || match is_taken {
            true => Ok(vec![access.into(), refresh.into()]),
            false => unusable(),
        };
        // Not `assert_eq`, which would print them.
        assert!(poll(&github, &tokens(), 900, 5) == expected());
        assert!(renew(&github, &tokens()) == expected());
    }
}

#[test]
fn a_number_of_seconds_is_read_as_the_mac_does_up_to_32_bits() {
    // Raw: `json!` would print them in its own way.
    let rows = [
        ("7200", "7200"),
        ("7200.0", "7200"),
        ("72e2", "7200"),
        ("-1", "-1"),
        ("2147483648", "2147483647"),
        ("99999999999999999999", "2147483647"),
    ];
    for (number, expected) in rows {
        let body = format!(r#"{{"access_token": "{TOKEN}", "expires_in": {number}}}"#);
        let fake = Fake::new(move |_| Ok(answer(200, &[], &body)));
        let tokens = renew(&flow(HostingKind::GitHub, &[]), &fake);
        assert_eq!(tokens, Ok(vec![TOKEN.into(), expected.into()]), "{number}");
    }
    let body = json!({"access_token": TOKEN, "refresh_token": RENEWAL, "expires_in": 1});
    let tokens = poll(
        &flow(HostingKind::GitLab, &[]),
        &answering(&[(200, body)]),
        900,
        5,
    );
    assert_eq!(tokens, Ok(vec![TOKEN.into(), RENEWAL.into(), "1".into()]));
}

/// A code host that sends back what it got.
#[test]
fn no_error_of_a_sign_in_shows_its_secrets() {
    for status in [200, 400, 403, 422, 500] {
        for kind in [HostingKind::GitHub, HostingKind::GitLab] {
            let flow = flow(kind, &[]);
            let sent = format!("{DEVICE_CODE} {RENEWAL} {TOKEN}");
            let bodies = [
                json!({"error": sent, "error_description": sent}),
                json!({"message": sent}),
                json!({"error": sent, "interval": sent}),
            ];
            for body in bodies {
                let fake = answering(&[(status, body)]);
                let error = poll(&flow, &fake, 900, 5).unwrap_err();
                let text = format!("{error:?}");
                assert!(
                    !text.contains(DEVICE_CODE) && !text.contains(TOKEN),
                    "{text}"
                );
                let error = renew(&flow, &fake).unwrap_err();
                let text = format!("{error:?}");
                assert!(!text.contains(RENEWAL) && !text.contains(TOKEN), "{text}");
            }
        }
    }
}
