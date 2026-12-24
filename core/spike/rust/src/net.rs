//! S7: requests through the host's HTTP client, one hop each. The core never opens a socket. The messages are in the
//! crate's documentation.

use std::sync::OnceLock;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::thread;

use histq_ffi::{Error, Host, Message, Op};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

// MARK: - The host

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum Ask<'a> {
    Token { service: &'a str },
    Http(Hop<'a>),
    HttpOpen(Hop<'a>),
    HttpNext { stream: u64 },
    HttpClose { stream: u64 },
}

/// It holds the token, so never print it or put it into an error.
#[derive(Serialize)]
struct Hop<'a> {
    method: &'a str,
    url: &'a str,
    headers: Vec<(&'a str, &'a str)>,
}

#[derive(Deserialize)]
struct Answer {
    status: u16,
    headers: Vec<(String, String)>,
    #[serde(skip)]
    body: Vec<u8>,
}

impl Answer {
    fn header(&self, name: &str) -> Option<String> {
        let values = self.headers.iter();
        let values: Vec<_> = values
            .filter(|(other, _)| other.eq_ignore_ascii_case(name))
            .map(|(_, value)| value.as_str())
            .collect();
        (!values.is_empty()).then(|| values.join(", "))
    }
}

/// Asked anew for every request, so the host can renew it.
fn token(host: &Host, service: &str) -> Result<Option<String>, Error> {
    #[derive(Deserialize)]
    struct Reply {
        token: Option<String>,
    }
    let reply: Reply = host.ask(&Ask::Token { service }, &[])?.parse()?;
    Ok(reply.token)
}

/// Visible ASCII: anything else would break the header.
fn is_visible_ascii(text: &str) -> bool {
    !text.is_empty() && text.bytes().all(|byte| byte.is_ascii_graphic())
}

const MESSAGE_CHARACTERS: usize = 500;

/// A server's text without the token it may echo. The token goes first, so the cut never leaves a part of it.
fn scrubbed(text: &str, token: &str) -> String {
    let clean = if token.is_empty() {
        text.into()
    } else {
        text.replace(token, "[token]")
    };
    clean.chars().take(MESSAGE_CHARACTERS).collect()
}

/// `count` token callbacks in a row.
pub fn token_loop(op: &Op, count: u32) -> Result<Message, Error> {
    for _ in 0..count {
        token(op.host(), "github")?;
    }
    Ok(Message::new(&json!({ "tokens": count }), Vec::new()))
}

// MARK: - GitHub

const GITHUB: &str = "https://api.github.com";
/// Requests at a time for the pages after the first.
const PAGES_IN_FLIGHT: usize = 4;

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Pulls {
    owner: String,
    name: String,
    state: State,
    #[serde(default = "default_max_pages")]
    max_pages: usize,
}

fn default_max_pages() -> usize {
    10
}

#[derive(Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
enum State {
    Open,
    Closed,
    All,
}

/// `HostedPullRequest`, with GitHub's own keys. The fields only a single pull request has (merge state, counts) are left
/// out. The host decodes the dates.
#[derive(Deserialize, Serialize)]
struct Pull {
    id: i64,
    number: i64,
    title: String,
    state: String,
    draft: Option<bool>,
    user: Option<User>,
    body: Option<String>,
    body_html: Option<String>,
    html_url: String,
    head: Branch,
    base: Branch,
    labels: Option<Vec<Label>>,
    assignees: Option<Vec<User>>,
    requested_reviewers: Option<Vec<User>>,
    created_at: Option<String>,
    updated_at: Option<String>,
    merged_at: Option<String>,
}

#[derive(Deserialize, Serialize)]
struct User {
    id: i64,
    login: String,
    avatar_url: Option<String>,
    html_url: Option<String>,
    name: Option<String>,
}

#[derive(Deserialize, Serialize)]
struct Branch {
    label: Option<String>,
    #[serde(rename = "ref")]
    name: String,
    sha: String,
}

#[derive(Deserialize, Serialize)]
struct Label {
    name: String,
    color: Option<String>,
    description: Option<String>,
}

fn invalid_response(detail: &str) -> Error {
    Error::new("invalid_response").with("detail", detail)
}

/// Every pull request in page order. When page 1 tells the page count, the pages behind it come at most 4 at a time;
/// otherwise each page's link leads to the next.
pub fn github_pulls(op: &Op, request: &Pulls) -> Result<Message, Error> {
    let state = match request.state {
        State::Open => "open",
        State::Closed => "closed",
        State::All => "all",
    };
    let first = format!(
        "{GITHUB}/repos/{}/{}/pulls?state={state}&per_page=100",
        path_segment(&request.owner)?,
        path_segment(&request.name)?
    );
    let mut pulls: Vec<Pull> = Vec::new();
    let mut pages = 0;
    let mut next = Some(first.clone());
    let mut add = |answer: &Answer| {
        let page: Vec<Pull> = serde_json::from_slice(&answer.body)
            .map_err(|_| invalid_response("unexpected JSON for the pull requests"))?;
        pulls.extend(page);
        let next = answer
            .header("Link")
            .and_then(|links| link(&links, "next").map(str::to_owned));
        // Following it would send the token there.
        if next.as_ref().is_some_and(|url| !is_on_github(url)) {
            return Err(invalid_response("a next-page link to another host"));
        }
        Ok(next)
    };
    while let Some(url) = next.take().filter(|_| pages < request.max_pages) {
        let answer = get(op.host(), &url)?;
        next = add(&answer)?;
        pages += 1;
        if pages > 1 || next.is_none() {
            continue;
        }
        let Some(last) = answer.header("Link").as_deref().and_then(last_page) else {
            continue;
        };
        for answer in later_pages(op.host(), &first, last.min(request.max_pages))? {
            next = add(&answer)?;
            pages += 1;
        }
    }
    Ok(Message::new(&json!({ "pulls": pulls }), Vec::new()))
}

/// Pages 2 to `last`, in page order. Each URL is `first` with the page added, never a link the server sent.
fn later_pages(host: &Host, first: &str, last: usize) -> Result<Vec<Answer>, Error> {
    let answers: Vec<OnceLock<Answer>> = (2..=last).map(|_| OnceLock::new()).collect();
    let started = AtomicUsize::new(0);
    let failure = OnceLock::new();
    let load = || {
        // After a failure no page is started, but the ones on their way are waited for.
        while failure.get().is_none() {
            let at = started.fetch_add(1, Ordering::Relaxed);
            let Some(answer) = answers.get(at) else {
                return;
            };
            // Each place is set once, and of several failures the first counts.
            match get(host, &format!("{first}&page={}", at + 2)) {
                Ok(page) => drop(answer.set(page)),
                Err(error) => drop(failure.set(error)),
            }
        }
    };
    thread::scope(|scope| {
        for _ in 0..PAGES_IN_FLIGHT.min(answers.len()) {
            scope.spawn(load);
        }
    });
    match failure.into_inner() {
        Some(error) => Err(error),
        None => Ok(answers
            .into_iter()
            .filter_map(OnceLock::into_inner)
            .collect()),
    }
}

/// One GET with today's headers; any status but 2xx is an error, a redirect too.
fn get(host: &Host, url: &str) -> Result<Answer, Error> {
    let token = token(host, "github")?.unwrap_or_default();
    // A credential helper that expands backslashes could print `\n` as a newline.
    if !token.is_empty() && (!is_visible_ascii(&token) || token.contains('\\')) {
        return Err(Error::new("invalid_token"));
    }
    let authorization = format!("Bearer {token}");
    let mut headers = vec![
        ("Accept", "application/vnd.github.full+json"),
        ("X-GitHub-Api-Version", "2022-11-28"),
        ("User-Agent", "Histq"),
    ];
    if !token.is_empty() {
        headers.push(("Authorization", &authorization));
    }
    let hop = Hop {
        method: "GET",
        url,
        headers,
    };
    let reply = host.ask(&Ask::Http(hop), &[])?;
    let mut answer: Answer = reply.parse()?;
    answer.body = reply.bytes;
    match answer.status {
        200..300 => Ok(answer),
        _ => Err(github_error(&answer, &token)),
    }
}

fn github_error(answer: &Answer, token: &str) -> Error {
    let body: Value = serde_json::from_slice(&answer.body).unwrap_or_default();
    let message = scrubbed(body["message"].as_str().unwrap_or(""), token);
    let number = |name| answer.header(name)?.trim().parse::<i64>().ok();
    match answer.status {
        401 => Error::new("unauthorized"),
        403 | 429 => {
            if number("X-RateLimit-Remaining") == Some(0) {
                return Error::new("rate_limited").with("resets_at", number("X-RateLimit-Reset"));
            }
            let retry_after = number("Retry-After");
            if retry_after.is_some()
                || answer.status == 429
                || message.to_lowercase().contains("secondary rate limit")
            {
                return Error::new("secondary_rate_limited").with("retry_after", retry_after);
            }
            Error::new("forbidden").with("message", message)
        }
        404 => Error::new("not_found"),
        422 => Error::new("validation_failed").with("message", message),
        status => Error::new("http")
            .with("status", status)
            .with("message", message),
    }
}

/// `text` percent-encoded as one segment of a path.
fn path_segment(text: &str) -> Result<String, Error> {
    // An HTTP client folds these, which would move the request elsewhere on the origin.
    if matches!(text, "." | "..") {
        let message = format!("not a path segment: {text}");
        return Err(Error::new("validation_failed").with("message", message));
    }
    let encode = |byte: u8| {
        if byte.is_ascii_alphanumeric() || b"-._~!$&'()*+,;=:@".contains(&byte) {
            char::from(byte).to_string()
        } else {
            format!("%{byte:02X}")
        }
    };
    Ok(text.bytes().map(encode).collect())
}

/// Whether the token may go to `url`. The host's HTTP client reads the URL again, so what is allowed is only what every
/// client reads the same way: the origin as we write it, then the path or query.
fn is_on_github(url: &str) -> bool {
    let Some((origin, rest)) = url.split_at_checked(GITHUB.len()) else {
        return false;
    };
    origin.eq_ignore_ascii_case(GITHUB)
        && (rest.is_empty() || rest.starts_with(['/', '?', '#']))
        && is_visible_ascii(url)
        && !url.contains('\\')
}

/// The URL of a `Link` header (`<url>; rel="next", <url>; rel="last"`) with this `rel`.
fn link<'a>(header: &'a str, rel: &str) -> Option<&'a str> {
    header.split(',').find_map(|link| {
        let (target, parameters) = link.split_once(';')?;
        let url = target.trim().strip_prefix('<')?.strip_suffix('>')?;
        let is_rel = |parameter: &str| {
            parameter.split_once('=').is_some_and(|(name, value)| {
                let mut values = value.trim().trim_matches('"').split(' ');
                name.trim().eq_ignore_ascii_case("rel") && values.any(|value| value == rel)
            })
        };
        parameters.split(';').any(is_rel).then_some(url)
    })
}

/// The page count: the `page` of the `rel="last"` link. That link is never loaded.
fn last_page(header: &str) -> Option<usize> {
    let url = link(header, "last").filter(|url| is_on_github(url))?;
    let (_, query) = url.split('#').next()?.split_once('?')?;
    let mut items = query.split('&');
    let page = items.find_map(|item| item.strip_prefix("page="))?;
    page.parse().ok().filter(|&page| page > 0)
}

// MARK: - AI

const OPENAI_CHAT: &str = "https://api.openai.com/v1/chat/completions";
/// Read of an error's body.
const ERROR_BODY_BYTES: usize = 4096;
/// Bounds the memory a server without line breaks can take.
const MAX_LINE_BYTES: usize = 1 << 20;

/// A chat with one user message and no tools.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Chat {
    model: String,
    system: String,
    prompt: String,
}

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum Event<'a> {
    Text(&'a str),
    Stop(StopReason<'a>),
}

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum StopReason<'a> {
    EndTurn,
    ToolUse,
    MaxTokens,
    Other(&'a str),
}

/// A response whose body comes in pieces.
struct Body<'a> {
    host: &'a Host,
    stream: u64,
}

impl Body<'_> {
    /// The next bytes, cut anywhere. Empty at the end.
    fn next(&self) -> Result<Vec<u8>, Error> {
        let stream = self.stream;
        Ok(self.host.ask(&Ask::HttpNext { stream }, &[])?.bytes)
    }
}

/// Opens a request and gives its status and body to `read`. Afterwards the host is told to close the body, except when the
/// op was cancelled: then no request reaches the host any more, and the final event, which follows at once, tells it.
fn with_body<T>(
    host: &Host,
    hop: Hop<'_>,
    content: &[u8],
    read: impl FnOnce(u16, &Body<'_>) -> Result<T, Error>,
) -> Result<T, Error> {
    #[derive(Deserialize)]
    struct Opened {
        stream: u64,
        status: u16,
    }
    let opened: Opened = host.ask(&Ask::HttpOpen(hop), content)?.parse()?;
    let stream = opened.stream;
    let result = read(opened.status, &Body { host, stream });
    // Whether closing worked changes nothing for the result.
    let _ = host.ask(&Ask::HttpClose { stream }, &[]);
    result
}

/// Sends an item for each piece of text and one for the end of the model's turn.
pub fn ai_stream(op: &Op, chat: &Chat) -> Result<Message, Error> {
    let model = chat.model.trim();
    if model.is_empty() {
        return Err(Error::new("missing_model"));
    }
    let key = token(op.host(), "openai")?.unwrap_or_default();
    let key = key.trim();
    if key.is_empty() {
        return Err(Error::new("missing_api_key"));
    }
    if !is_visible_ascii(key) {
        return Err(Error::new("invalid_api_key"));
    }
    let mut messages = vec![json!({"role": "user", "content": chat.prompt})];
    if !chat.system.is_empty() {
        messages.insert(0, json!({"role": "system", "content": chat.system}));
    }
    let content = json!({"model": model, "messages": messages, "stream": true}).to_string();
    let authorization = format!("Bearer {key}");
    let hop = Hop {
        method: "POST",
        url: OPENAI_CHAT,
        headers: vec![
            ("Content-Type", "application/json"),
            ("Accept", "text/event-stream"),
            ("Authorization", &authorization),
        ],
    };
    with_body(op.host(), hop, content.as_bytes(), |status, body| {
        if !(200..300).contains(&status) {
            let mut text = Vec::new();
            while text.len() < ERROR_BODY_BYTES {
                let chunk = body.next()?;
                if chunk.is_empty() {
                    break;
                }
                text.extend(chunk);
            }
            text.truncate(ERROR_BODY_BYTES);
            return Err(Error::new("http")
                .with("status", status)
                .with("message", scrubbed(&ai_error_message(&text), key)));
        }
        read_events(op, body, key)
    })?;
    Ok(Message::new(&json!({}), Vec::new()))
}

/// Reads to the provider's `[DONE]` or the end of the body.
fn read_events(op: &Op, body: &Body<'_>, key: &str) -> Result<(), Error> {
    let mut sse = Sse::default();
    let mut has_stopped = false;
    loop {
        let chunk = body.next()?;
        for &byte in &chunk {
            if let Some(data) = sse.push(byte)?
                && handle(op, &data, key, &mut has_stopped)?
            {
                return Ok(());
            }
        }
        if chunk.is_empty() {
            if let Some(data) = sse.finish() {
                handle(op, &data, key, &mut has_stopped)?;
            }
            return Ok(());
        }
    }
}

/// Sends the items of one server-sent event. True when it ends the stream.
fn handle(op: &Op, data: &str, key: &str, has_stopped: &mut bool) -> Result<bool, Error> {
    let send = |event: Event<'_>| {
        // A chunk can hold many events.
        if op.cancel().is_cancelled() {
            return Err(Error::cancelled());
        }
        op.item(&event, &[]);
        Ok(())
    };
    if data.trim() == "[DONE]" {
        if !*has_stopped {
            send(Event::Stop(StopReason::EndTurn))?;
        }
        return Ok(true);
    }
    let event: Value = serde_json::from_str(data).unwrap_or_default();
    let error = &event["error"];
    let error = error.as_str().filter(|text| !text.is_empty());
    if let Some(message) = error.or_else(|| event["error"]["message"].as_str()) {
        return Err(Error::new("provider").with("message", scrubbed(message, key)));
    }
    let choice = &event["choices"][0];
    let text = choice["delta"]["content"].as_str().unwrap_or("");
    if !text.is_empty() {
        send(Event::Text(text))?;
    }
    let tools = choice["delta"]["tool_calls"].as_array();
    if tools.is_some_and(|tools| !tools.is_empty()) {
        return Err(invalid_response(
            "The model called a tool that was not offered.",
        ));
    }
    let reason = choice["finish_reason"].as_str().unwrap_or("");
    if !reason.is_empty() && !*has_stopped {
        *has_stopped = true;
        send(Event::Stop(match reason {
            "stop" => StopReason::EndTurn,
            "tool_calls" => StopReason::ToolUse,
            "length" => StopReason::MaxTokens,
            other => StopReason::Other(other),
        }))?;
    }
    Ok(false)
}

/// `error.message`, `error` or `message` of a JSON body, else its text.
fn ai_error_message(body: &[u8]) -> String {
    let json: Value = serde_json::from_slice(body).unwrap_or_default();
    let found = json["error"]["message"]
        .as_str()
        .or_else(|| json["error"].as_str())
        .or_else(|| json["message"].as_str());
    found.map_or_else(
        || String::from_utf8_lossy(body).trim().to_owned(),
        str::to_owned,
    )
}

/// Server-sent events from bytes cut anywhere. Lines end with LF, CRLF or a lone CR; an empty line ends an event.
#[derive(Default)]
struct Sse {
    /// Decoded only once it is whole, so a character cut in two is not damaged.
    line: Vec<u8>,
    /// An LF right after a CR, maybe in the next chunk, ends no second line.
    is_after_cr: bool,
    data: Vec<String>,
}

impl Sse {
    /// The data of the event that `byte` completes.
    fn push(&mut self, byte: u8) -> Result<Option<String>, Error> {
        let was_after_cr = std::mem::replace(&mut self.is_after_cr, byte == b'\r');
        match byte {
            b'\n' if was_after_cr => Ok(None),
            b'\n' | b'\r' => Ok(self.end_line()),
            _ if self.line.len() >= MAX_LINE_BYTES => Err(invalid_response(
                "The provider sent an oversized stream line.",
            )),
            _ => {
                self.line.push(byte);
                Ok(None)
            }
        }
    }

    /// The body ended: an event without its empty line counts too.
    fn finish(&mut self) -> Option<String> {
        if !self.line.is_empty() {
            self.end_line();
        }
        self.end_line()
    }

    fn end_line(&mut self) -> Option<String> {
        let line = std::mem::take(&mut self.line);
        let line = String::from_utf8_lossy(&line);
        if line.is_empty() {
            let data = std::mem::take(&mut self.data);
            return (!data.is_empty()).then(|| data.join("\n"));
        }
        // Anything else is a comment or a field that this provider does not use.
        let (name, value) = line.split_once(':').unwrap_or((&line, ""));
        if name == "data" {
            let value = value.strip_prefix(' ').unwrap_or(value);
            self.data.push(value.to_owned());
        }
        None
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::testing::{Probe, Request, start_op};
    use histq_ffi::{hc_cancel, hc_host_reply};
    use std::ptr;
    use std::sync::Mutex;
    use std::thread::sleep;
    use std::time::Duration;

    const TOKEN: &str = "histq-fake-token-0123456789";

    fn pull(number: usize) -> Value {
        json!({
            "id": number, "number": number, "title": format!("PR {number}"), "state": "open",
            "html_url": format!("https://github.com/octo/hello/pull/{number}"),
            "head": {"label": "octo:feature", "ref": "feature", "sha": "aaaa"},
            "base": {"ref": "main", "sha": "bbbb"},
        })
    }

    fn start_pulls(probe: Probe) -> &'static Probe {
        let request = json!({"github.pulls": {"owner": "octo", "name": "hello", "state": "open"}});
        start_op(&request, probe).1
    }

    /// Answers a token request, or gives the other ones back.
    fn answer_token(request: Request) -> Option<Request> {
        if request.json["token"].is_null() {
            return Some(request);
        }
        request.reply(&json!({ "token": TOKEN }), &[]);
        None
    }

    fn page_of(url: &str) -> usize {
        url.split_once("&page=")
            .map_or(1, |(_, page)| page.parse().unwrap())
    }

    /// Six pages. The stub holds pages 2 to 5 until all four are there, then answers the last first.
    #[test]
    fn the_later_pages_come_four_at_a_time_and_in_page_order() {
        static URLS: Mutex<Vec<String>> = Mutex::new(Vec::new());
        static HELD: Mutex<Vec<(usize, Request)>> = Mutex::new(Vec::new());
        fn answer(page: usize, request: Request) {
            let link =
                |page, rel| format!("<{GITHUB}/repositories/1/pulls?page={page}>; rel=\"{rel}\"");
            let mut links = vec![link(6, "last")];
            if page < 6 {
                links.insert(0, link(page + 1, "next"));
            }
            let head = json!({"status": 200, "headers": [["link", links.join(", ")]]});
            request.reply(&head, json!([pull(page)]).to_string().as_bytes());
        }
        let probe = start_pulls(Probe::answering(|request| {
            let Some(request) = answer_token(request) else {
                return;
            };
            let hop = &request.json["http"];
            assert_eq!(hop["method"], "GET");
            let authorization = json!(["Authorization", format!("Bearer {TOKEN}")]);
            assert_eq!(hop["headers"][3], authorization);
            let url = hop["url"].as_str().unwrap().to_owned();
            let page = page_of(&url);
            URLS.lock().unwrap().push(url);
            if !(2..=5).contains(&page) {
                return answer(page, request);
            }
            let mut held = HELD.lock().unwrap();
            held.push((page, request));
            if held.len() == 4 {
                // The time for a fifth request to come, if there were one.
                sleep(Duration::from_millis(100));
                assert_eq!(URLS.lock().unwrap().len(), 5);
                held.sort_by_key(|&(page, _)| std::cmp::Reverse(page));
                held.drain(..)
                    .for_each(|(page, request)| answer(page, request));
            }
        }));
        let (kind, json) = probe.end();
        assert_eq!(kind, 1, "{json}");
        let numbers: Vec<_> = json["pulls"].as_array().unwrap().iter().collect();
        let numbers: Vec<_> = numbers.iter().map(|pull| &pull["number"]).collect();
        assert_eq!(numbers, [1, 2, 3, 4, 5, 6]);
        let mut urls = URLS.lock().unwrap().clone();
        urls.sort();
        let first = format!("{GITHUB}/repos/octo/hello/pulls?state=open&per_page=100");
        let later = (2..=6).map(|page| format!("{first}&page={page}"));
        assert_eq!(
            urls,
            [first.clone()].into_iter().chain(later).collect::<Vec<_>>()
        );
    }

    #[test]
    fn a_next_page_on_another_origin_is_refused() {
        for (origin, is_allowed) in [
            ("https://api.github.com", true),
            ("HTTPS://API.GitHub.com", true),
            ("https://evil.example", false),
            ("http://api.github.com", false),
            ("https://api.github.com.evil.example", false),
            ("https://api.github.com@evil.example", false),
            ("https://api.github.com:444", false),
            ("https://api.github.com\\@evil.example", false),
            ("//evil.example", false),
        ] {
            let probe = start_pulls(Probe::answering(move |request| {
                let Some(request) = answer_token(request) else {
                    return;
                };
                let url = request.json["http"]["url"].as_str().unwrap();
                let is_first = url.ends_with("per_page=100");
                assert!(is_first || is_allowed, "{url}");
                let link = format!("<{origin}/pulls?page=2>; rel=\"next\"");
                let headers = is_first.then(|| json!([["Link", link]]));
                let head = json!({"status": 200, "headers": headers.unwrap_or(json!([]))});
                request.reply(&head, b"[]");
            }));
            let (kind, json) = probe.end();
            if is_allowed {
                assert_eq!((kind, json), (1, json!({"pulls": []})));
                continue;
            }
            let fields = json!({"detail": "a next-page link to another host"});
            let error = json!({"kind": "invalid_response", "fields": fields});
            assert_eq!((kind, json), (2, error));
        }
    }

    #[test]
    fn an_error_never_shows_the_token() {
        let probe = start_pulls(Probe::answering(|request| {
            if let Some(request) = answer_token(request) {
                let body = json!({ "message": format!("{} {TOKEN}", "x".repeat(490)) }).to_string();
                request.reply(&json!({"status": 500, "headers": []}), body.as_bytes());
            }
        }));
        let (kind, json) = probe.end();
        let message = format!("{} [token]", "x".repeat(490));
        let error = json!({"kind": "http", "fields": {"status": 500, "message": message}});
        assert_eq!((kind, json), (2, error));
    }

    fn start_chat(probe: Probe) -> (u64, &'static Probe) {
        let chat = json!({"model": "m-1", "system": "Be brief.", "prompt": "Why?"});
        start_op(&json!({ "ai.stream": chat }), probe)
    }

    /// One byte at a time, so every border is there: inside a character, and between CR and LF.
    #[test]
    fn events_are_whole_whatever_the_chunks() {
        static SENT: Mutex<usize> = Mutex::new(0);
        static CLOSED: Mutex<usize> = Mutex::new(0);
        const BODY: &str = concat!(
            ": keep-alive\r\n\r\n",
            "data: {\"choices\":[{\"delta\":{\"content\":\"Xin chào 👋\"}}]}\r\n\r\n",
            "data: {\"choices\":[{\"delta\":\ndata: {\"content\":\" and bye\"},\"finish_reason\":\"length\"}]}\n\n",
            "data: [DONE]\r\r",
            "data: {\"choices\":[{\"delta\":{\"content\":\"too late\"}}]}\n\n",
        );
        let (_, probe) = start_chat(Probe::answering(|request| {
            let Some(request) = answer_token(request) else {
                return;
            };
            if request.json["http_open"].is_object() {
                let body: Value = serde_json::from_slice(&request.bytes).unwrap();
                assert_eq!(body["stream"], true);
                assert_eq!(body["messages"][1]["content"], "Why?");
                return request.reply(&json!({"stream": 5, "status": 200}), &[]);
            }
            if request.json["http_close"] == json!({"stream": 5}) {
                *CLOSED.lock().unwrap() += 1;
                return request.reply(&json!({}), &[]);
            }
            assert_eq!(request.json, json!({"http_next": {"stream": 5}}));
            let mut sent = SENT.lock().unwrap();
            let chunk = BODY.as_bytes().get(*sent..*sent + 1).unwrap_or(&[]);
            *sent += 1;
            request.reply(&json!({}), chunk);
        }));
        assert_eq!(probe.end(), (1, json!({})));
        let items = [
            json!({"text": "Xin chào 👋"}),
            json!({"text": " and bye"}),
            json!({"stop": "max_tokens"}),
        ];
        assert_eq!(probe.items(|item| item.json.clone()), items);
        assert_eq!(*CLOSED.lock().unwrap(), 1);
        assert!(*SENT.lock().unwrap() < BODY.len(), "[DONE] ends the read");
    }

    /// The host's second chunk never comes. After the cancel no request reaches the host: the final event is its sign to
    /// stop the body, and a late answer does nothing.
    #[test]
    fn a_cancel_ends_a_stream_that_waits_for_its_next_chunk() {
        static WAITING: Mutex<Vec<u64>> = Mutex::new(Vec::new());
        let (op, probe) = start_chat(Probe::answering(|request| {
            let Some(request) = answer_token(request) else {
                return;
            };
            if request.json["http_open"].is_object() {
                return request.reply(&json!({"stream": 5, "status": 200}), &[]);
            }
            assert_eq!(request.json, json!({"http_next": {"stream": 5}}));
            let mut waiting = WAITING.lock().unwrap();
            waiting.push(request.id);
            if waiting.len() == 1 {
                let event = "data: {\"choices\":[{\"delta\":{\"content\":\"Hel\"}}]}\n\nda";
                request.reply(&json!({}), event.as_bytes());
            }
        }));
        while WAITING.lock().unwrap().len() < 2 {
            sleep(Duration::from_millis(1));
        }
        hc_cancel(op);
        assert_eq!(probe.end(), (2, json!({"kind": "cancelled", "fields": {}})));
        let items = || probe.items(|item| item.json.clone());
        assert_eq!(items(), [json!({"text": "Hel"})]);
        let waiting = WAITING.lock().unwrap();
        // SAFETY: a null message is allowed.
        unsafe { hc_host_reply(waiting[1], 0, ptr::null()) };
        sleep(Duration::from_millis(50));
        assert_eq!(items().len(), 1);
        assert_eq!(waiting.len(), 2);
    }
}
