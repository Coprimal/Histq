//! Requests to a code host. The host app sends one request at a time; here is what decides where it goes, so that a token
//! never leaves the code host it belongs to: which URLs are refused, which redirects are followed, and which links lead to
//! the next page. And what an answer may put into an error.

use std::fmt::Write;
use std::{iter, mem};

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use serde_json::{Map, Value};
use unicode_segmentation::UnicodeSegmentation;

use super::words::is_word_character;
use super::{HostText, HostingError, HostingHost, Secret, in_parallel, next_id};
use crate::base::hosts;

/// The next one is an error.
const MAX_REDIRECTS: usize = 10;
/// Requests at a time for the pages after the first.
const PAGES_IN_FLIGHT: usize = 4;

// MARK: - Percent-encoding

/// What a query does with a `+`, which some code hosts read as a space.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Plus {
    Kept,
    Encoded,
}

/// `text` as one segment of a path: a `/` in it is encoded.
pub(super) fn segment(text: &str) -> String {
    encoded(text, b"-._~!$&'()*+,;=:@")
}

/// `text` as a name or a value of a query.
fn query_item(text: &str, plus: Plus) -> String {
    match plus {
        Plus::Kept => encoded(text, b"-._~!$'()*,;:@/?+"),
        Plus::Encoded => encoded(text, b"-._~!$'()*,;:@/?"),
    }
}

/// `text` with only the unreserved characters as they are: for forms, and for the values in the address of a web page.
pub fn strictly_encoded(text: &str) -> String {
    encoded(text, b"-._~")
}

fn encoded(text: &str, kept: &[u8]) -> String {
    let mut encoded = String::with_capacity(text.len());
    for byte in text.bytes() {
        if byte.is_ascii_alphanumeric() || kept.contains(&byte) {
            encoded.push(char::from(byte));
        } else {
            let _ = write!(encoded, "%{byte:02X}");
        }
    }
    encoded
}

/// Decoded once. A `%` without two hex digits stays.
pub(super) fn decoded(text: &str) -> Vec<u8> {
    let mut bytes = Vec::with_capacity(text.len());
    let mut rest = text.as_bytes();
    while let Some((&first, after)) = rest.split_first() {
        let digit = |at: usize| char::from(*after.get(at)?).to_digit(16);
        if let (b'%', Some(high), Some(low)) = (first, digit(0), digit(1)) {
            bytes.push((high * 16 + low) as u8);
            rest = &after[2..];
        } else {
            bytes.push(first);
            rest = after;
        }
    }
    bytes
}

/// `application/x-www-form-urlencoded`, sorted by name.
pub(super) fn form_encoded<'a>(pairs: impl Iterator<Item = (&'a str, &'a str)>) -> String {
    let mut pairs: Vec<_> = pairs.collect();
    pairs.sort_unstable();
    let pairs: Vec<_> = pairs
        .into_iter()
        .map(|(name, value)| format!("{}={}", strictly_encoded(name), strictly_encoded(value)))
        .collect();
    pairs.join("&")
}

// MARK: - URLs

/// A URL of a code host: `https`, a plain host name, and no path that means another one. The host app reads it a second
/// time with its own parser, so whatever two parsers could read in two ways is refused: a backslash, a user part, a space,
/// control and non-ASCII characters, and a path with a segment that is not clear (`is_clear`). What is encoded stays as it
/// came. A fragment is dropped, as it is never sent.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct ApiUrl {
    /// The host in lowercase, and a `/` behind it.
    text: String,
    /// Where the path begins.
    path: usize,
}

const SCHEME: &str = "https://";

impl ApiUrl {
    pub fn parse(text: &str) -> Option<Self> {
        let is_plain = |byte: u8| byte.is_ascii_graphic() && byte != b'\\';
        let (scheme, rest) = text.split_at_checked(SCHEME.len())?;
        if !scheme.eq_ignore_ascii_case(SCHEME) || !text.bytes().all(is_plain) {
            return None;
        }
        let rest = rest.split('#').next()?;
        let (host, rest) = rest.split_at(rest.find(['/', '?']).unwrap_or(rest.len()));
        // Has no `@`.
        let origin = format!("{SCHEME}{}", hosts::validated_host(host)?);
        let slash = if rest.starts_with('/') { "" } else { "/" };
        let url = Self {
            path: origin.len(),
            text: format!("{origin}{slash}{rest}"),
        };
        url.path().split('/').all(is_clear).then_some(url)
    }

    pub fn as_str(&self) -> &str {
        &self.text
    }

    /// `https://<host>`, with the port when the URL names one.
    pub fn origin(&self) -> &str {
        &self.text[..self.path]
    }

    /// Percent-encoded.
    pub fn path(&self) -> &str {
        let rest = &self.text[self.path..];
        rest.split_once('?').map_or(rest, |(path, _)| path)
    }

    /// Percent-encoded.
    fn query(&self) -> Option<&str> {
        self.text.split_once('?').map(|(_, query)| query)
    }

    /// Whether this is on the origin of `scope`, and its path that of `scope` plus whole segments. The one guard for what may
    /// get a token.
    pub fn is_within(&self, scope: &Self) -> bool {
        let rest = (self.path()).strip_prefix(scope.path().trim_end_matches('/'));
        self.origin() == scope.origin()
            && rest.is_some_and(|rest| rest.is_empty() || rest.starts_with('/'))
    }

    /// This URL with `segments` behind its path, each as one segment, and `query` in this order.
    pub fn join(
        &self,
        segments: &[&str],
        query: &[(&str, &str)],
        plus: Plus,
    ) -> Result<Self, HostingError> {
        let mut text = self.origin().to_owned();
        text.push_str(self.path().trim_end_matches('/'));
        for part in segments {
            text.push('/');
            text.push_str(&segment(part));
        }
        let url = Self::parse(&text).ok_or_else(|| {
            // The rest of `parse` cannot fail on what is encoded.
            let bad = segments.iter().find(|part| !is_clear(&segment(part)));
            let text = format!("not a path segment: {}", bad.copied().unwrap_or(""));
            HostingError::ValidationFailed(HostText::new(&text, &[]))
        })?;
        Ok(url.with_query(query, plus))
    }

    /// This URL with `items` behind the query it has.
    pub fn with_query(mut self, items: &[(&str, &str)], plus: Plus) -> Self {
        for (name, value) in items {
            let separator = if self.query().is_some() { '&' } else { '?' };
            self.text.push(separator);
            self.text.push_str(&query_item(name, plus));
            self.text.push('=');
            self.text.push_str(&query_item(value, plus));
        }
        self
    }

    /// This URL for another page: only its `page` changes, and goes last.
    pub fn with_page(&self, page: i32) -> Self {
        let before = &self.text[..self.path + self.path().len()];
        let items = self.query().unwrap_or("").split('&');
        let mut text = format!("{before}?");
        for item in items.filter(|item| !item.is_empty() && item.split('=').next() != Some("page"))
        {
            text.push_str(item);
            text.push('&');
        }
        let _ = write!(text, "page={page}");
        Self {
            text,
            path: self.path,
        }
    }

    /// The page that its query names, from 1.
    fn page(&self) -> Option<i32> {
        let mut items = self
            .query()?
            .split('&')
            .filter_map(|item| item.split_once('='));
        let (_, value) = items.find(|(name, _)| decoded(name) == b"page")?;
        let page: i32 = String::from_utf8(decoded(value)).ok()?.parse().ok()?;
        (page > 0).then_some(page)
    }
}

/// Whether every server reads the segment as one name that leads nowhere else: no part of it is `.` or `..`, it has no
/// backslash and no NUL, and it decodes to UTF-8, which parsers otherwise repair each in its own way. Other control
/// characters are fine: Bitbucket Cloud has a `%0D` between two commits.
fn is_clear(segment: &str) -> bool {
    !has_dot_part(segment)
        && has_whole_escapes(segment)
        && String::from_utf8(decoded(segment)).is_ok_and(|text| !text.contains(['\\', '\0']))
}

/// Whether a part of the segment is `.` or `..` once it is decoded: a server may split it at an encoded `/`, or end the name
/// at a `;` or a control character.
pub(super) fn has_dot_part(segment: &str) -> bool {
    String::from_utf8_lossy(&decoded(segment))
        .split(|c: char| matches!(c, '/' | '\\' | ';') || c.is_control())
        .any(|part| part == "." || part == "..")
}

/// Whether each `%` has its two hex digits.
pub(super) fn has_whole_escapes(text: &str) -> bool {
    text.split('%').skip(1).all(|rest| {
        let digits = rest.as_bytes().get(..2);
        digits.is_some_and(|digits| digits.iter().all(u8::is_ascii_hexdigit))
    })
}

// MARK: - Requests

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Method {
    Get,
    Post,
    Put,
    Patch,
    Delete,
}

impl Method {
    pub fn name(self) -> &'static str {
        match self {
            Self::Get => "GET",
            Self::Post => "POST",
            Self::Put => "PUT",
            Self::Patch => "PATCH",
            Self::Delete => "DELETE",
        }
    }

    /// The method behind a redirect, as browsers choose it.
    fn after(self, status: u16) -> Self {
        match (status, self) {
            (303, _) | (301 | 302, Self::Post) => Self::Get,
            _ => self,
        }
    }
}

/// The value of an `Authorization` header. It keeps the secret in it, which a code host may send back without the rest.
#[derive(Clone)]
pub struct Authorization {
    value: Secret,
    secrets: Vec<Secret>,
}

impl Authorization {
    pub fn bearer(token: &Secret) -> Result<Self, HostingError> {
        if !hosts::is_usable_token(token.expose()) {
            return Err(HostingError::InvalidToken);
        }
        Ok(Self {
            value: Secret::new(format!("Bearer {}", token.expose())),
            secrets: vec![token.clone()],
        })
    }

    /// HTTP Basic.
    pub fn basic(user: &str, password: &Secret) -> Self {
        let pair = STANDARD.encode(format!("{user}:{}", password.expose()));
        Self {
            value: Secret::new(format!("Basic {pair}")),
            secrets: vec![Secret::new(pair), password.clone()],
        }
    }

    /// Whether `text` holds the secret, in a form in which the header has it.
    pub(super) fn is_in(&self, text: &str) -> bool {
        (self.secrets.iter()).any(|secret| text.contains(secret.expose()))
    }
}

/// A value of a form.
#[derive(Clone, Copy)]
pub enum Field<'a> {
    Plain(&'a str),
    Secret(&'a Secret),
}

#[derive(Clone)]
pub struct Body {
    content_type: &'static str,
    bytes: Vec<u8>,
    secrets: Vec<Secret>,
}

impl Body {
    /// It must hold no secret: an error would not know of it.
    pub fn json(bytes: Vec<u8>) -> Self {
        Self {
            content_type: "application/json",
            bytes,
            secrets: Vec::new(),
        }
    }

    pub fn form(fields: &[(&str, Field)]) -> Self {
        let pairs = fields.iter().map(|(name, field)| match field {
            Field::Plain(value) => (*name, *value),
            Field::Secret(value) => (*name, value.expose()),
        });
        let secrets = fields.iter().filter_map(|(_, field)| match field {
            Field::Plain(_) => None,
            Field::Secret(value) => Some((*value).clone()),
        });
        Self {
            content_type: "application/x-www-form-urlencoded",
            bytes: form_encoded(pairs).into_bytes(),
            secrets: secrets.collect(),
        }
    }
}

/// A request with its redirects.
#[derive(Clone)]
pub struct Request {
    method: Method,
    url: ApiUrl,
    /// A redirect is followed only within it.
    scope: ApiUrl,
    headers: Vec<(&'static str, String)>,
    authorization: Option<Authorization>,
    body: Option<Body>,
}

impl Request {
    /// `headers` are those without `Authorization` and `Content-Type`.
    pub fn new(
        method: Method,
        url: ApiUrl,
        scope: ApiUrl,
        headers: Vec<(&'static str, String)>,
    ) -> Self {
        Self {
            method,
            url,
            scope,
            headers,
            authorization: None,
            body: None,
        }
    }

    pub fn authorized(mut self, authorization: Option<Authorization>) -> Self {
        self.authorization = authorization;
        self
    }

    pub fn with_body(mut self, body: Body) -> Self {
        self.body = Some(body);
        self
    }

    /// A GET, which a cache may answer: its URL and its `Accept`.
    pub(super) fn read(&self) -> Option<(&ApiUrl, Option<&str>)> {
        let accept = self.headers.iter().find(|(name, _)| *name == "Accept");
        let accept = accept.map(|(_, value)| value.as_str());
        (self.method == Method::Get).then_some((&self.url, accept))
    }

    /// The same request, for an answer with another `ETag` than `etag`.
    pub(super) fn unless(&self, etag: &str) -> Self {
        let mut request = self.clone();
        request.headers.push(("If-None-Match", etag.into()));
        request
    }

    /// Everything in it that no error may show, in each form in which it is sent.
    fn secrets(&self) -> Vec<Secret> {
        let authorization = self.authorization.iter();
        let body = self.body.iter().flat_map(|body| &body.secrets);
        let sent = authorization
            .flat_map(|authorization| {
                iter::once(&authorization.value).chain(&authorization.secrets)
            })
            .chain(body);
        sent.flat_map(|secret| {
            let encoded = Secret::new(strictly_encoded(secret.expose()));
            [secret.clone(), encoded]
        })
        .collect()
    }

    /// A text of the code host's answer to this request, as an error may show it.
    pub fn text(&self, text: &str) -> HostText {
        HostText::new(text, &self.secrets())
    }

    /// The error that an answer with a status other than 2xx is.
    pub fn failure(&self, answer: &Answer) -> HostingError {
        let message = self.text(&message(&answer.body));
        let number = |name| answer.header(name)?.parse().ok();
        match answer.status {
            401 => HostingError::Unauthorized,
            403 | 429 => {
                if answer.header("X-RateLimit-Remaining").as_deref() == Some("0") {
                    let resets_at = answer.header("X-RateLimit-Reset");
                    return HostingError::RateLimited {
                        resets_at: resets_at.and_then(|seconds| milliseconds(&seconds)),
                    };
                }
                let retry_after_seconds: Option<i32> = number("Retry-After");
                let is_secondary = || {
                    let message = message.as_str().to_ascii_lowercase();
                    message.contains("secondary rate limit")
                };
                if retry_after_seconds.is_some() || answer.status == 429 || is_secondary() {
                    return HostingError::SecondaryRateLimited {
                        retry_after_seconds,
                    };
                }
                HostingError::Forbidden(message)
            }
            404 => HostingError::NotFound,
            422 => HostingError::ValidationFailed(message),
            status => HostingError::Http { status, message },
        }
    }
}

/// One request as the host app sends it. It holds the token, so it has no `Debug`.
pub struct Hop<'a> {
    /// The same for a request and its redirects (`Loaded::load`).
    pub load: u64,
    pub method: Method,
    /// On the origin that the host app must find in it too.
    pub url: &'a ApiUrl,
    /// Without `Authorization`.
    pub headers: Vec<(&'a str, &'a str)>,
    pub authorization: Option<&'a Secret>,
    pub body: &'a [u8],
    request: &'a Request,
}

impl Hop<'_> {
    /// A text about this request, as an error may show it.
    pub fn text(&self, text: &str) -> HostText {
        self.request.text(text)
    }
}

/// What a code host answered to one request. The answer with a token is one too, so it has no `Debug`.
#[derive(Clone, Default)]
pub struct Answer {
    pub status: u16,
    pub headers: Vec<(String, String)>,
    /// The absolute URL that a redirect names: the host app joins `Location` to the URL it asked.
    pub redirect: Option<String>,
    pub body: Vec<u8>,
}

impl Answer {
    /// Several headers with one name count as one.
    pub fn header(&self, name: &str) -> Option<String> {
        let values: Vec<_> = (self.headers.iter())
            .filter(|(other, _)| other.eq_ignore_ascii_case(name))
            .map(|(_, value)| value.as_str())
            .collect();
        (!values.is_empty()).then(|| values.join(", "))
    }
}

/// A request that ended, for the timings of the apps. The app knows when the first hop with this `load` began.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Loaded {
    pub load: u64,
    pub method: Method,
    /// The first one, before any redirect.
    pub url: ApiUrl,
    /// 0 without an answer.
    pub status: u16,
}

/// Sends `request` and follows its redirects, but only within its scope. Any other redirect is the answer, with its 3xx:
/// nothing is sent to where it leads.
///
/// `loaded` gets the request also when it fails. `Cache::load` is around this one, so there it has the status before the
/// cache turns a 304 into a 200.
pub fn load(
    host: &dyn HostingHost,
    loaded: &mut Vec<Loaded>,
    request: &Request,
) -> Result<Answer, HostingError> {
    let load = next_id();
    let result = follow(host, load, request);
    loaded.push(Loaded {
        load,
        method: request.method,
        url: request.url.clone(),
        status: result.as_ref().map_or(0, |answer| answer.status),
    });
    result.map_err(|error| error.without(&request.secrets()))
}

fn follow(host: &dyn HostingHost, load: u64, request: &Request) -> Result<Answer, HostingError> {
    if request.url.origin() != request.scope.origin() {
        return Err(HostingError::refused("a URL outside the API"));
    }
    let (mut method, mut url) = (request.method, request.url.clone());
    for redirects in 0.. {
        // A method that changed on the way has no body any more. An empty body is none, so it has no type either.
        let body = (request.body.as_ref())
            .filter(|body| method == request.method && !body.bytes.is_empty());
        let content_type = body.map(|body| ("Content-Type", body.content_type));
        let headers = request.headers.iter();
        let answer = host.http(&Hop {
            load,
            method,
            url: &url,
            headers: headers
                .map(|(name, value)| (*name, value.as_str()))
                .chain(content_type)
                .collect(),
            authorization: (request.authorization.as_ref()).map(|value| &value.value),
            body: body.map_or(&[], |body| &body.bytes),
            request,
        })?;
        let target = (answer.redirect.as_deref())
            .filter(|_| matches!(answer.status, 301 | 302 | 303 | 307 | 308))
            .and_then(ApiUrl::parse)
            .filter(|target| target.is_within(&request.scope));
        let Some(target) = target else {
            return Ok(answer);
        };
        if redirects == MAX_REDIRECTS {
            break;
        }
        method = method.after(answer.status);
        url = target;
    }
    let text = HostText::new("too many redirects", &[]);
    Err(HostingError::Transport(text))
}

// MARK: - Pages

/// The next page that a `Link` header names. A link that leads out of `scope` is an error: following it would send the
/// token there.
pub fn next_link(header: Option<&str>, scope: &ApiUrl) -> Result<Option<ApiUrl>, HostingError> {
    let Some(link) = header.and_then(|header| link(header, "next")) else {
        return Ok(None);
    };
    let url = ApiUrl::parse(link).filter(|url| url.is_within(scope));
    url.map(Some)
        .ok_or_else(|| HostingError::refused("a next-page link to another host"))
}

/// The number of pages that the `rel="last"` link of a `Link` header tells, when it lies within `scope`. That link is never
/// loaded.
pub fn last_page(header: Option<&str>, scope: &ApiUrl) -> Option<i32> {
    let url = ApiUrl::parse(link(header?, "last")?)?;
    url.is_within(scope).then(|| url.page())?
}

/// The URL of the first link of a `Link` header (`<url>; rel="next", <url>; rel="last"`) with this `rel`.
fn link<'a>(header: &'a str, rel: &str) -> Option<&'a str> {
    header.split(',').find_map(|link| {
        let mut fields = link
            .split(';')
            .map(str::trim)
            .filter(|field| !field.is_empty());
        let url = fields.next()?.strip_prefix('<')?.strip_suffix('>')?;
        let is_rel = |field: &str| {
            field.split_once('=').is_some_and(|(name, value)| {
                let mut values = value.trim().trim_matches('"').split(' ');
                name.trim().eq_ignore_ascii_case("rel") && values.any(|value| value == rel)
            })
        };
        fields.any(is_rel).then_some(url)
    })
}

/// The pages 2 to `last` of the list whose first page is `first`, in this order and a few at a time. Each URL is `first`
/// with another `page`, never a link that the code host sent. The caller limits `last`, which the code host told.
pub fn later_pages(
    host: &dyn HostingHost,
    loaded: &mut Vec<Loaded>,
    first: &ApiUrl,
    last: i32,
    load: impl Fn(&dyn HostingHost, &mut Vec<Loaded>, ApiUrl) -> Result<Answer, HostingError> + Sync,
) -> Result<Vec<Answer>, HostingError> {
    let count = usize::try_from(last).unwrap_or(0).saturating_sub(1);
    in_parallel(host, loaded, PAGES_IN_FLIGHT, count, |host, loaded, at| {
        load(host, loaded, first.with_page(at as i32 + 2))
    })
}

// MARK: - Error bodies

/// What an error body says, in the shapes of all code hosts; empty when it says nothing that we know.
pub(super) fn message(body: &[u8]) -> String {
    let Ok(Value::Object(body)) = serde_json::from_slice(body) else {
        return String::new();
    };
    let text = |fields: &Map<String, Value>, name| fields.get(name)?.as_str().map(str::to_owned);
    // GitLab has lists of texts, and fields with such lists.
    let listed = |value: &Value| match value {
        Value::String(text) => Some(text.clone()),
        Value::Array(items) => {
            let texts: Vec<_> = items.iter().filter_map(Value::as_str).collect();
            Some(texts.join(", "))
        }
        _ => None,
    };
    let message = match body.get("message") {
        Some(Value::Object(fields)) => {
            let mut fields: Vec<_> = fields
                .iter()
                .filter_map(|(name, value)| Some((name, listed(value)?)))
                .collect();
            fields.sort_unstable();
            let fields: Vec<_> = (fields.iter())
                .map(|(name, text)| format!("{name}: {text}"))
                .collect();
            Some(fields.join("; "))
        }
        other => other.and_then(listed),
    };
    message
        // Bitbucket Cloud.
        .or_else(|| text(body.get("error")?.as_object()?, "message"))
        // OAuth.
        .or_else(|| text(&body, "error_description"))
        .or_else(|| text(&body, "error"))
        // Bitbucket Data Center.
        .or_else(|| {
            let errors = body.get("errors")?.as_array()?;
            if !errors.iter().all(Value::is_object) {
                return None;
            }
            text(errors.first()?.as_object()?, "message")
        })
        .unwrap_or_default()
}

/// Seconds since 1970, as a date that both apps have: up to the end of the year 9999.
fn milliseconds(seconds: &str) -> Option<i64> {
    let milliseconds = seconds.parse::<f64>().ok()? * 1000.0;
    let dates = -62_135_596_800_000.0..=253_402_300_799_999.0;
    dates.contains(&milliseconds).then_some(milliseconds as i64)
}

// MARK: - Redaction

/// The longest text that an error shows, in graphemes.
const MAX_TEXT: usize = 500;
/// The longest grapheme, in UTF-16 units: a letter under thousands of accents ends the text.
const MAX_GRAPHEME: usize = 64;
const MARK: &str = "[redacted]";

/// `text` as an error may show it. The secrets go first, while they are whole: behind the cut a part of one could stay.
pub(super) fn shown(text: &str, secrets: &[Secret]) -> String {
    let text = without_secrets(text, secrets);
    let mut text = replaced(text, user_part, "");
    let has_other_script = text.contains(|c: char| !c.is_ascii() && is_word_character(c));
    let mut mask = |is_word: Word| {
        for shape in SHAPES {
            text = replaced(
                mem::take(&mut text),
                |text, at| shape(text, at, is_word),
                MARK,
            );
        }
    };
    // First all that Windows masks, as one mask can hide what a later shape looks for. Then what stands right behind a
    // letter of another script, which Windows takes for the same word.
    mask(is_word_character);
    if has_other_script {
        mask(is_ascii_word_character);
    }
    let end: usize = (text.graphemes(true).take(MAX_TEXT))
        .map_while(|grapheme| {
            let is_short = grapheme.encode_utf16().nth(MAX_GRAPHEME).is_none();
            is_short.then_some(grapheme.len())
        })
        .sum();
    text.truncate(end);
    text
}

/// Every place where a secret stands, also where two overlap, is masked as one.
fn without_secrets(text: &str, secrets: &[Secret]) -> String {
    let mut secrets: Vec<_> = secrets.iter().map(Secret::expose).collect();
    secrets.sort_unstable();
    // Most are the same in each form in which they are sent.
    secrets.dedup();
    let mut places: Vec<_> = (secrets.into_iter())
        .filter(|secret| !secret.is_empty())
        .flat_map(|secret| places(text.as_bytes(), secret.as_bytes()))
        .collect();
    places.sort_unstable();
    let mut shown = String::with_capacity(text.len());
    let mut copied = 0;
    for (start, end) in places {
        if start > copied || copied == 0 {
            shown.push_str(&text[copied..start]);
            shown.push_str(MARK);
        }
        copied = copied.max(end);
    }
    shown.push_str(&text[copied..]);
    shown
}

/// Where `secret`, which is not empty, stands in `text`; places that overlap or touch are one. Linear, as a code host may
/// have chosen both: the search of Knuth, Morris and Pratt.
fn places(text: &[u8], secret: &[u8]) -> Vec<(usize, usize)> {
    // For each length of a start of the secret: the longest shorter start with which it ends.
    let mut shorter = vec![0; secret.len() + 1];
    // How much of the secret stands before the next byte, when `length` of it stood before this one.
    let next = |shorter: &[usize], mut length: usize, byte: u8| {
        while length > 0 && secret.get(length) != Some(&byte) {
            length = shorter[length];
        }
        length + usize::from(secret[length] == byte)
    };
    for at in 1..secret.len() {
        shorter[at + 1] = next(&shorter, shorter[at], secret[at]);
    }
    let mut places: Vec<(usize, usize)> = Vec::new();
    let mut length = 0;
    for (at, byte) in text.iter().enumerate() {
        length = next(&shorter, length, *byte);
        if length < secret.len() {
            continue;
        }
        let (start, end) = (at + 1 - length, at + 1);
        match places.last_mut() {
            Some(last) if start <= last.1 => last.1 = end,
            _ => places.push((start, end)),
        }
    }
    places
}

/// Looks whether a secret of one shape begins at this byte: where it starts and ends, without the part that tells its
/// kind and stays. Else the byte before which there is none, which keeps the search linear in a hostile text.
type Shape = fn(&str, usize, Word) -> Result<(usize, usize), usize>;
/// Which characters belong to a word: a secret begins where one does.
type Word = fn(char) -> bool;

fn replaced(
    text: String,
    place: impl Fn(&str, usize) -> Result<(usize, usize), usize>,
    mark: &str,
) -> String {
    let mut shown = String::new();
    let (mut copied, mut at) = (0, 0);
    while at < text.len() {
        match place(&text, at) {
            Ok((start, end)) => {
                shown.push_str(&text[copied..start]);
                shown.push_str(mark);
                (copied, at) = (end, end);
            }
            Err(next) => at = next,
        }
    }
    if copied == 0 {
        return text;
    }
    shown.push_str(&text[copied..]);
    shown
}

/// The shapes of `DisplayText.RedactSecrets` of the Windows app, in its order: each sees the text that the one before left.
/// Its regular expressions stand above each.
const SHAPES: [Shape; 17] = [
    // (?s)(-----BEGIN [A-Z ]*PRIVATE KEY-----)(?!\[redacted\]).*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)
    |text, at, _| {
        let line = |at: usize, word: &str| {
            let start = at + word.len();
            let end = run(text, literal(text, at, word)?, |c| {
                c.is_ascii_uppercase() || c == ' '
            });
            let is_key = text[start..end].ends_with("PRIVATE KEY");
            (is_key && text[end..].starts_with("-----")).then_some(end + 5)
        };
        let start = line(at, "-----BEGIN ").filter(|&start| !text[start..].starts_with(MARK));
        let start = start.ok_or(after(text, at))?;
        let mut ends = text[start..].match_indices("-----END ");
        let end = ends.find_map(|(end, word)| line(start + end, word));
        Ok((start, end.unwrap_or(text.len())))
    },
    // (?i)("[a-z_-]*(?:token|secret|password|passwd|api_?key)"\s*:\s*")(?:[^"\\\r\n]|\\.)+(?=")
    |text, at, _| {
        let start = (|| {
            let name = literal(text, at, "\"")?;
            let end = run(text, name, |c| is_letter(c) || matches!(c, '_' | '-'));
            let words = ["token", "secret", "password", "passwd", "apikey", "api_key"];
            if !ends_with(&text[name..end], &words) {
                return None;
            }
            let colon = spaces(text, literal(text, end, "\"")?);
            literal(text, spaces(text, literal(text, colon, ":")?), "\"")
        })();
        let start = start.ok_or(after(text, at))?;
        let end = units(text, start, '"', |c| c != '\n');
        if end > start && text[end..].starts_with('"') {
            Ok((start, end))
        } else {
            Err(after(text, at))
        }
    },
    // (?i)(\s--?[a-z-]*(?:token|secret|password|passwd)\s+)(?!-)(?:<quoted>|[^\s"']+)
    |text, at, _| {
        let place = (|| {
            let dash = (text[at..].starts_with(char::is_whitespace)).then(|| after(text, at))?;
            let name = literal(text, dash, "-")?;
            let end = run(text, name, |c| is_letter(c) || c == '-');
            let words = ["token", "secret", "password", "passwd"];
            let start = spaces(text, end);
            let is_flag = ends_with(&text[name..end], &words) && start > end;
            if !is_flag || text[start..].starts_with('-') {
                return None;
            }
            value(text, start, |c| {
                !c.is_whitespace() && !matches!(c, '"' | '\'')
            })
        })();
        place.ok_or(after(text, at))
    },
    // (?i)\b(aws_secret_access_key\s*[=:]\s*)(?:<quoted>|[^\s"']+)
    |text, at, is_word| {
        let place = (|| {
            let end = spaces(text, word(text, at, is_word, "aws_secret_access_key")?);
            let sign = literal(text, end, "=").or_else(|| literal(text, end, ":"))?;
            value(text, spaces(text, sign), |c| {
                !c.is_whitespace() && !matches!(c, '"' | '\'')
            })
        })();
        place.ok_or(after(text, at))
    },
    // \b(eyJ)[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]*
    |text, at, is_word| {
        let is_start = is_word_start(text, at, is_word);
        let start = (literal(text, at, "eyJ").filter(|_| is_start)).ok_or(after(text, at))?;
        let first = run(text, start, is_key_character);
        let second =
            literal(text, first, ".").map(|second| (second, run(text, second, is_key_character)));
        match second {
            Some((second, end)) if first - start >= 8 && end - second >= 8 => {
                // One that begins later in the first part fails for the same reason.
                let third = literal(text, end, ".").ok_or(first)?;
                Ok((start, run(text, third, is_key_character)))
            }
            _ => Err(first),
        }
    },
    // \b(npm_)[A-Za-z0-9]{16,}
    |text, at, is_word| {
        token(text, at, is_word, &["npm_"], 16, |c| {
            c.is_ascii_alphanumeric()
        })
    },
    // (?<![A-Za-z0-9-])(sk-)[A-Za-z0-9_-]{20,}
    |text, at, _| {
        let is_start = !text[..at].ends_with(|c: char| c.is_ascii_alphanumeric() || c == '-');
        let start = literal(text, at, "sk-").filter(|_| is_start);
        let place = start.and_then(|start| long_run(text, start, 20, is_key_character));
        place.ok_or(after(text, at))
    },
    // \b(AIza)[A-Za-z0-9_-]{35,}
    |text, at, is_word| token(text, at, is_word, &["AIza"], 35, is_key_character),
    // (?i)\b(authorization\s*:\s*)[^\r\n]+
    |text, at, is_word| {
        let place = (|| {
            let colon = spaces(text, word(text, at, is_word, "authorization")?);
            let value = literal(text, colon, ":")?;
            let start = spaces(text, value);
            if start < text.len() {
                return Some((start, run(text, start, |c| !matches!(c, '\r' | '\n'))));
            }
            // Nothing but space is left: the last one that ends no line is the value.
            let (last, space) =
                (text[value..].char_indices()).rfind(|(_, c)| !matches!(c, '\r' | '\n'))?;
            Some((value + last, value + last + space.len_utf8()))
        })();
        place.ok_or(after(text, at))
    },
    // (?i)\b(bearer\s+)[A-Za-z0-9._~+/=-]{8,}
    |text, at, is_word| {
        let place = (|| {
            let end = word(text, at, is_word, "bearer")?;
            let start = spaces(text, end);
            let is_kept = |c| {
                let c = folded(c);
                c.is_ascii_alphanumeric() || "._~+/=-".contains(c)
            };
            (start > end).then(|| long_run(text, start, 8, is_kept))?
        })();
        place.ok_or(after(text, at))
    },
    // \b(gh[pousr]_)[A-Za-z0-9]{16,}
    |text, at, is_word| {
        let kinds = ["ghp_", "gho_", "ghu_", "ghs_", "ghr_"];
        token(text, at, is_word, &kinds, 16, |c| c.is_ascii_alphanumeric())
    },
    // \b(github_pat_)[A-Za-z0-9_]{16,}
    |text, at, is_word| {
        token(text, at, is_word, &["github_pat_"], 16, |c| {
            c.is_ascii_alphanumeric() || c == '_'
        })
    },
    // \b(glpat-)[A-Za-z0-9_-]{16,}
    |text, at, is_word| token(text, at, is_word, &["glpat-"], 16, is_key_character),
    // \b(AKIA|ASIA)[0-9A-Z]{16}\b
    |text, at, is_word| {
        let is_kept = |c: char| c.is_ascii_digit() || c.is_ascii_uppercase();
        let (start, end) = token(text, at, is_word, &["AKIA", "ASIA"], 16, is_kept)?;
        if end - start == 16 && !text[end..].starts_with(is_word) {
            Ok((start, end))
        } else {
            Err(after(text, at))
        }
    },
    // \b(xox[abposr]-)[A-Za-z0-9-]{8,}
    |text, at, is_word| {
        let kinds = ["xoxa-", "xoxb-", "xoxp-", "xoxo-", "xoxs-", "xoxr-"];
        token(text, at, is_word, &kinds, 8, |c| {
            c.is_ascii_alphanumeric() || c == '-'
        })
    },
    // (?i)\b([a-z_]*(?:token|secret|password)=)(?:<quoted>|[^&\s"'#]+)
    |text, at, is_word| {
        if !is_word_start(text, at, is_word) {
            return Err(after(text, at));
        }
        let end = run(text, at, |c| is_letter(c) || c == '_');
        let is_name = ends_with(&text[at..end], &["token", "secret", "password"]);
        let start = literal(text, end, "=").filter(|_| is_name);
        let place = start.and_then(|start| {
            value(text, start, |c| {
                !c.is_whitespace() && !matches!(c, '&' | '"' | '\'' | '#')
            })
        });
        place.ok_or(end.max(after(text, at)))
    },
    // (?i)\b(x-access-token:)[^@\s"']+
    |text, at, is_word| {
        let start = word(text, at, is_word, "x-access-token:");
        let is_kept = |c: char| !c.is_whitespace() && !matches!(c, '@' | '"' | '\'');
        let place = start.and_then(|start| long_run(text, start, 1, is_kept));
        place.ok_or(after(text, at))
    },
];

/// `://(?!/)\S*@`, of which only the `://` stays: the user part of a URL, up to the last `@`, since a password may hold one
/// too.
fn user_part(text: &str, at: usize) -> Result<(usize, usize), usize> {
    let start = literal(text, at, "://").filter(|&start| !text[start..].starts_with('/'));
    let start = start.ok_or(after(text, at))?;
    let end = run(text, start, |c| !c.is_whitespace());
    let last = text[start..end].rfind('@');
    last.map(|last| (start, start + last + 1)).ok_or(end)
}

/// Where the character at `at` ends.
fn after(text: &str, at: usize) -> usize {
    at + text[at..].chars().next().map_or(1, char::len_utf8)
}

/// The end of `expected`, when it stands at `at`.
fn literal(text: &str, at: usize, expected: &str) -> Option<usize> {
    (text[at..].starts_with(expected)).then_some(at + expected.len())
}

/// The end of the lowercase `expected`, when it stands at `at` in any case, and a word begins there.
fn word(text: &str, at: usize, is_word: Word, expected: &str) -> Option<usize> {
    let mut characters = text[at..].chars();
    let is_same = (expected.chars()).all(|c| characters.next().map(folded) == Some(c));
    (is_same && is_word_start(text, at, is_word)).then_some(text.len() - characters.as_str().len())
}

/// The end of the characters from `at` on that `is_kept` takes.
fn run(text: &str, at: usize, is_kept: impl Fn(char) -> bool) -> usize {
    let end = text[at..].find(|c| !is_kept(c));
    end.map_or(text.len(), |end| at + end)
}

fn long_run(
    text: &str,
    at: usize,
    least: usize,
    is_kept: impl Fn(char) -> bool,
) -> Option<(usize, usize)> {
    let end = run(text, at, is_kept);
    (text[at..end].chars().nth(least - 1).is_some()).then_some((at, end))
}

fn spaces(text: &str, at: usize) -> usize {
    run(text, at, char::is_whitespace)
}

/// A token that begins with one of `kinds`.
fn token(
    text: &str,
    at: usize,
    is_word: Word,
    kinds: &[&str],
    least: usize,
    is_kept: impl Fn(char) -> bool,
) -> Result<(usize, usize), usize> {
    let start = kinds.iter().find_map(|kind| literal(text, at, kind));
    let place = (start.filter(|_| is_word_start(text, at, is_word)))
        .and_then(|start| long_run(text, start, least, is_kept));
    place.ok_or(after(text, at))
}

/// A value in quotes, which the end of the line may end too, or one of the characters that `is_bare` takes.
fn value(text: &str, at: usize, is_bare: impl Fn(char) -> bool) -> Option<(usize, usize)> {
    let quote = text[at..].chars().next()?;
    if !matches!(quote, '"' | '\'') {
        return long_run(text, at, 1, is_bare);
    }
    let end = units(text, at + 1, quote, |c| !matches!(c, '\r' | '\n'));
    // A backslash before the end of the line.
    let end = literal(text, end, "\\").unwrap_or(end);
    let closed = text[end..].starts_with(quote);
    Some((at, if closed { end + 1 } else { end }))
}

/// The end of a quoted text from `at` on: its quote, the end of the line, or a backslash in front of what it cannot escape.
fn units(text: &str, at: usize, quote: char, can_be_escaped: fn(char) -> bool) -> usize {
    let mut characters = text[at..].char_indices();
    while let Some((end, c)) = characters.next() {
        let is_end = match c {
            '\\' => !(characters.next()).is_some_and(|(_, c)| can_be_escaped(c)),
            '\r' | '\n' => true,
            _ => c == quote,
        };
        if is_end {
            return at + end;
        }
    }
    text.len()
}

/// In lowercase. The Kelvin sign is a `k`, as the regular expressions of Windows have it.
fn folded(c: char) -> char {
    if c == '\u{212A}' {
        'k'
    } else {
        c.to_ascii_lowercase()
    }
}

fn is_letter(c: char) -> bool {
    folded(c).is_ascii_lowercase()
}

fn is_key_character(c: char) -> bool {
    c.is_ascii_alphanumeric() || matches!(c, '_' | '-')
}

fn is_ascii_word_character(c: char) -> bool {
    folded(c).is_ascii_alphanumeric() || c == '_'
}

/// Only for a place where a word character stands.
fn is_word_start(text: &str, at: usize, is_word: Word) -> bool {
    !text[..at].ends_with(is_word)
}

fn ends_with(text: &str, words: &[&str]) -> bool {
    words.iter().any(|word| {
        let mut characters = text.chars().rev();
        (word.chars().rev()).all(|c| characters.next().map(folded) == Some(c))
    })
}
