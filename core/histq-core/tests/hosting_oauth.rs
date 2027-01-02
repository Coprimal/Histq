//! The OAuth code flow and the refresher, against a fake host app: no network, no keychain. Rows of `OAuthCodeFlowTests` and
//! `OAuthRefresherTests` of both apps, each once. They guard the callback (only the `state` of this sign-in), the client
//! secret (only in its header, in no error), and the refresh token, which works only once: a renewal that is lost signs the
//! user out.

use std::collections::BTreeMap;
use std::fmt::Debug;
use std::iter;
use std::sync::mpsc::{Receiver, RecvTimeoutError, Sender, channel};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

use base64::Engine;
use base64::engine::general_purpose::STANDARD;
use histq_core::hosting::device::Tokens;
use histq_core::hosting::http::{Answer, Hop};
use histq_core::hosting::oauth::{Attempt, Client, CodeFlow, CodeFlowError};
use histq_core::hosting::refresher::{Refresher, RefresherError, RefresherHost, TokenPair};
use histq_core::hosting::{
    HostText, HostingError, HostingHost, Kind, NativeClass, NativeError, Secret,
};
use histq_core::process::CancelToken;
use serde::Serialize;
use serde_json::json;

/// A lost answer or signal fails a test instead of hanging it.
const PATIENCE: Duration = Duration::from_secs(20);

fn plain(text: &str) -> HostText {
    HostText::new(text, &[])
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
    assert_not_implemented!(Debug: Client<'_>, CodeFlow<'_>, Attempt, Tokens, TokenPair, Refresher);
    assert_not_implemented!(Serialize: Client<'_>, CodeFlow<'_>, Attempt, Tokens, TokenPair, Refresher);
}

// MARK: - The code flow

/// Made up.
const CLIENT: &str = "histq-fake-client-id";
const SECRET: &str = "histq-fake-secret-0123456789";
const CODE: &str = "histq-fake-code";
const VERIFIER: &str = "histq-fake-verifier";
const RENEWAL: &str = "histq-fake-refresh";
const AZURE_SCOPE: &str = "499b84ac-1321-427f-aa17-267ca6975798/.default offline_access";
const TOKENS: &str = r#"{"access_token": "histq-fake-access", "refresh_token": "histq-fake-refresh-2",
    "expires_in": 7200, "token_type": "bearer", "scope": "account repository"}"#;

fn bitbucket(secret: &Secret) -> Client<'_> {
    Client {
        authorize_url: "https://bitbucket.org/site/oauth2/authorize",
        token_url: "https://bitbucket.org/site/oauth2/access_token",
        id: CLIENT,
        secret: Some(secret),
        redirect_uri: "http://127.0.0.1:47823/callback",
        scope: "",
        uses_pkce: false,
    }
}

const AZURE: Client = Client {
    authorize_url: "https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize",
    token_url: "https://login.microsoftonline.com/organizations/oauth2/v2.0/token",
    id: CLIENT,
    secret: None,
    redirect_uri: "http://localhost:50123",
    scope: AZURE_SCOPE,
    uses_pkce: true,
};

fn open(client: Client) -> CodeFlow {
    CodeFlow::new(client).unwrap_or_else(|error| panic!("{error:?}"))
}

fn begin(flow: &CodeFlow, random: &[u8]) -> Attempt {
    flow.start(random).unwrap_or_else(|error| panic!("{error}"))
}

/// The items of a query or a form, decoded. None of them comes twice.
fn items(text: &str) -> BTreeMap<String, String> {
    let decoded = |text: &str| {
        let mut parts = text.split('%');
        let mut bytes = parts.next().unwrap().as_bytes().to_vec();
        for part in parts {
            bytes.push(u8::from_str_radix(&part[..2], 16).unwrap());
            bytes.extend_from_slice(&part.as_bytes()[2..]);
        }
        String::from_utf8(bytes).unwrap()
    };
    let pairs: Vec<_> = text
        .split('&')
        .map(|item| item.split_once('=').unwrap())
        .map(|(name, value)| (decoded(name), decoded(value)))
        .collect();
    let items: BTreeMap<_, _> = pairs.iter().cloned().collect();
    assert_eq!(items.len(), pairs.len(), "{text}");
    items
}

fn map(items: &[(&str, &str)]) -> BTreeMap<String, String> {
    let items = items.iter();
    items
        .map(|(name, value)| ((*name).into(), (*value).into()))
        .collect()
}

struct Sent {
    method: &'static str,
    url: String,
    headers: BTreeMap<String, String>,
    authorization: Option<String>,
    body: String,
}

/// The token endpoint.
struct Site {
    reply: Box<dyn Fn(&Sent) -> Answer + Send + Sync>,
    sent: Mutex<Vec<Sent>>,
    token: CancelToken,
}

impl Site {
    fn new(reply: impl Fn(&Sent) -> Answer + Send + Sync + 'static) -> Self {
        Self {
            reply: Box::new(reply),
            sent: Mutex::default(),
            token: CancelToken::new(),
        }
    }

    fn answering(status: u16, body: impl Into<String>) -> Self {
        let body = body.into();
        Self::new(move |_| answer(status, &body))
    }
}

fn answer(status: u16, body: &str) -> Answer {
    Answer {
        status,
        body: body.into(),
        ..Answer::default()
    }
}

impl HostingHost for Site {
    fn token(&self, _: Option<&Secret>) -> Result<Option<Secret>, HostingError> {
        panic!("a sign-in asked for a token")
    }

    fn http(&self, hop: &Hop) -> Result<Answer, HostingError> {
        let headers = hop.headers.iter();
        let sent = Sent {
            method: hop.method.name(),
            url: hop.url.as_str().into(),
            headers: headers
                .map(|(name, value)| ((*name).into(), (*value).into()))
                .collect(),
            authorization: hop.authorization.map(|value| value.expose().into()),
            body: String::from_utf8(hop.body.to_vec()).unwrap(),
        };
        let answer = (self.reply)(&sent);
        self.sent.lock().unwrap().push(sent);
        Ok(answer)
    }

    fn wait(&self, _: u64) -> Result<(), HostingError> {
        Ok(())
    }

    fn start_load(&self, _: u64) -> Result<(), HostingError> {
        Ok(())
    }

    fn cancel_token(&self) -> &CancelToken {
        &self.token
    }

    fn child(&self, _: CancelToken, _: u64) -> Arc<dyn HostingHost> {
        panic!("no parallel reads here")
    }

    fn drop_requests(&self, _: u64) {}
}

/// `Tokens` has no `Debug`.
fn shown(tokens: &Tokens) -> (String, Option<String>, Option<i32>) {
    let refresh = tokens.refresh.as_ref();
    let refresh = refresh.map(|token| token.expose().to_owned());
    (tokens.access.expose().into(), refresh, tokens.expires_in)
}

type Result3 = Result<(String, Option<String>, Option<i32>), CodeFlowError>;

fn exchange(flow: &CodeFlow, site: &Site, verifier: Option<&str>) -> Result3 {
    let verifier = verifier.map(Secret::new);
    let tokens = flow.exchange(site, &Secret::new(CODE), verifier.as_ref(), &mut |_| {});
    tokens.map(|tokens| shown(&tokens))
}

fn refresh(flow: &CodeFlow, site: &Site) -> Result3 {
    let tokens = flow.refresh(site, &Secret::new(RENEWAL), &mut |_| {});
    tokens.map(|tokens| shown(&tokens))
}

#[test]
fn the_browser_opens_the_page_of_the_code_host_with_a_state_from_the_random_bytes() {
    let secret = Secret::new(SECRET);
    let flow = open(bitbucket(&secret));
    let attempt = begin(&flow, &[0xFB; 32]);
    let state = "-_v7-_v7-_v7-_v7-_v7-_v7-_v7-_v7-_v7-_v7-_s";
    assert_eq!(attempt.state.expose(), state);
    assert!(attempt.verifier.is_none());
    assert_eq!(
        attempt.url,
        format!(
            "https://bitbucket.org/site/oauth2/authorize?client_id={CLIENT}\
             &redirect_uri=http%3A%2F%2F127.0.0.1%3A47823%2Fcallback&response_type=code&state={state}"
        )
    );
    assert_ne!(begin(&flow, &[1; 32]).state.expose(), state);
}

/// The pair of RFC 7636, appendix B.
#[test]
fn with_pkce_the_page_gets_the_hash_of_the_verifier() {
    let random = [
        116, 24, 223, 180, 151, 153, 224, 37, 79, 250, 96, 125, 216, 173, 187, 186, 22, 212, 37,
        77, 105, 214, 191, 240, 91, 88, 5, 88, 83, 132, 141, 121,
    ];
    let attempt = begin(&open(AZURE), &[[7; 32], random].concat());
    let verifier = attempt.verifier.as_ref().map(Secret::expose);
    assert_eq!(
        verifier,
        Some("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk")
    );
    let (page, query) = attempt.url.split_once('?').unwrap();
    assert_eq!(page, AZURE.authorize_url);
    let state = attempt.state.expose();
    assert_eq!(state, "BwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwcHBwc");
    assert_eq!(
        items(query),
        map(&[
            ("client_id", CLIENT),
            (
                "code_challenge",
                "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"
            ),
            ("code_challenge_method", "S256"),
            ("redirect_uri", "http://localhost:50123"),
            ("response_type", "code"),
            ("scope", AZURE_SCOPE),
            ("state", state),
        ])
    );
}

#[test]
fn too_few_random_bytes_are_refused() {
    let secret = Secret::new(SECRET);
    let refused = HostingError::InvalidResponse(plain("too few random bytes"));
    for (client, least) in [(bitbucket(&secret), 32), (AZURE, 64)] {
        for count in [0, 31, least - 1] {
            let error = open(client).start(&vec![1; count]).err();
            assert_eq!(error, Some(refused.clone()), "{count}");
        }
        assert!(open(client).start(&vec![1; least]).is_ok());
    }
}

#[test]
fn only_the_callback_of_this_sign_in_brings_a_code() {
    let secret = Secret::new(SECRET);
    let flow = open(bitbucket(&secret));
    let (attempt, other) = (begin(&flow, &[1; 32]), begin(&flow, &[2; 32]));
    let code = |flow: &CodeFlow, target: &str| {
        let target = target
            .replace("{state}", attempt.state.expose())
            .replace("{other}", other.state.expose());
        let code = flow.code(&target, &attempt.state);
        code.map(|code| code.expose().to_owned())
    };
    for target in [
        "/callback?code=abc",
        "/callback?code=abc&state=",
        "/callback?code=abc&state",
        "/callback?code=abc&state={other}",
        "/callback?code=abc&state={state}x",
        "/callback?code=abc&state={state}&state={other}",
        "/callback?code=abc&state={other}&state={state}",
        "/callback?code=abc&state={state}&state={state}",
        "/callback?code=abc&state={state}&st%61te={other}",
        "/callback?code=abc&c%6Fde=x&state={state}",
        "/callback?error=a&error=b&code=abc&state={state}",
        "/callback?error=access_denied&error&state={state}",
        "/callback?code=abc&STATE={state}",
        "/callback/?code=abc&state={state}",
        "/other?code=abc&state={state}",
        "/callbackx?code=abc&state={state}",
        "/c%61llback?code=abc&state={state}",
        "//evil.example/callback?code=abc&state={state}",
        "http://127.0.0.1:47823/callback?code=abc&state={state}",
        "callback?code=abc&state={state}",
        "?code=abc&state={state}",
        "",
        "/callback",
        "/callback#?code=abc&state={state}",
        "/callback?state={state}",
        "/callback?code=&state={state}",
        "/callback?code=a%20b&state={state}",
        "/callback?code=a%0Ab&state={state}",
        "/callback?code=a%FFb&state={state}",
        "/callback?code=a%2&state={state}",
        "/callback?code=a%zz&state={state}",
        "/callback?code=a%+1&state={state}",
        "/callback?code=a b&state={state}",
        "/callback?code=a\\b&state={state}",
        "/callback?code=é&state={state}",
        "/callback?code=abc&code=def&state={state}",
        "/callback?error=access_denied&state={other}",
        "/callback?error=%FF&state={other}",
        "/callback?error=access_denied",
    ] {
        let result = code(&flow, target);
        assert_eq!(result, Err(CodeFlowError::InvalidCallback), "{target}");
    }
    // An app that lost the state has no sign-in that runs.
    let lost = flow.code("/callback?code=abc&state=", &Secret::new(""));
    assert_eq!(lost.err(), Some(CodeFlowError::InvalidCallback));
    for (target, expected) in [
        ("/callback?code=abc123&state={state}", "abc123"),
        ("/callback?state={state}&code=a%2Fb%2Bc+d%3D#x", "a/b+c+d="),
        ("/callback?code=a=b&state={state}&scope=x%20y&&z", "a=b"),
    ] {
        assert_eq!(code(&flow, target), Ok(expected.into()), "{target}");
    }
    // For a redirect URI without a path.
    let azure = code(&open(AZURE), "/?code=abc123&state={state}");
    assert_eq!(azure, Ok("abc123".into()));
    assert_eq!(open(AZURE).callback_path(), "/");
    assert_eq!(flow.callback_path(), "/callback");
}

#[test]
fn a_callback_with_an_error_tells_it() {
    let secret = Secret::new(SECRET);
    let flow = open(bitbucket(&secret));
    let attempt = begin(&flow, &[1; 32]);
    let error = |query: &str| {
        let target = format!("/callback?{query}&state={}", attempt.state.expose());
        flow.code(&target, &attempt.state).err()
    };
    let failed = |code: &str, description: Option<&str>| {
        Some(CodeFlowError::Failed {
            code: plain(code),
            description: description.map(plain),
        })
    };
    assert_eq!(
        error("error=access_denied&code=abc"),
        Some(CodeFlowError::AccessDenied)
    );
    assert_eq!(error("error=server_error"), failed("server_error", None));
    assert_eq!(
        error("error=server_error&error_description=Try%20again"),
        failed("server_error", Some("Try again"))
    );
    // One that says nothing readable is an error too, and never brings the code.
    for query in ["error=%FF", "error", "e%72ror=%C3"] {
        let expected = failed("an unreadable error", None);
        assert_eq!(error(&format!("{query}&code=abc")), expected, "{query}");
    }
    assert_eq!(error("error=&code=abc"), failed("", None));
    // Any page may have written it.
    let token = format!("ghp_{}", "a1".repeat(18));
    assert_eq!(
        error(&format!("error=x&error_description=token%20{token}")),
        failed("x", Some("token ghp_[redacted]"))
    );
}

#[test]
fn tokens_come_only_from_the_token_endpoint_and_the_secret_goes_only_into_the_header() {
    let secret = Secret::new(SECRET);
    let (flow, site) = (open(bitbucket(&secret)), Site::answering(200, TOKENS));
    let tokens = (
        "histq-fake-access".into(),
        Some("histq-fake-refresh-2".into()),
        Some(7200),
    );
    assert_eq!(exchange(&flow, &site, None), Ok(tokens.clone()));
    assert_eq!(refresh(&flow, &site), Ok(tokens));
    let sent = site.sent.lock().unwrap();
    let basic = format!("Basic {}", STANDARD.encode(format!("{CLIENT}:{SECRET}")));
    for request in &*sent {
        assert_eq!(request.method, "POST");
        assert_eq!(
            request.url,
            "https://bitbucket.org/site/oauth2/access_token"
        );
        assert!(request.authorization.as_deref() == Some(&basic));
        assert_eq!(
            request.headers,
            map(&[
                ("Accept", "application/json"),
                ("Content-Type", "application/x-www-form-urlencoded"),
                ("User-Agent", "Histq"),
            ])
        );
    }
    let forms: Vec<_> = sent.iter().map(|request| items(&request.body)).collect();
    assert_eq!(
        forms,
        [
            map(&[
                ("code", CODE),
                ("grant_type", "authorization_code"),
                ("redirect_uri", "http://127.0.0.1:47823/callback"),
            ]),
            map(&[("grant_type", "refresh_token"), ("refresh_token", RENEWAL)]),
        ]
    );
}

#[test]
fn a_client_without_a_secret_names_itself_in_the_form() {
    let (flow, site) = (open(AZURE), Site::answering(200, TOKENS));
    exchange(&flow, &site, Some(VERIFIER)).unwrap();
    refresh(&flow, &site).unwrap();
    let sent = site.sent.lock().unwrap();
    for request in &*sent {
        assert_eq!(request.url, AZURE.token_url);
        assert!(request.authorization.is_none());
    }
    let forms: Vec<_> = sent.iter().map(|request| items(&request.body)).collect();
    assert_eq!(
        forms,
        [
            map(&[
                ("client_id", CLIENT),
                ("code", CODE),
                ("code_verifier", VERIFIER),
                ("grant_type", "authorization_code"),
                ("redirect_uri", "http://localhost:50123"),
                ("scope", AZURE_SCOPE),
            ]),
            map(&[
                ("client_id", CLIENT),
                ("grant_type", "refresh_token"),
                ("refresh_token", RENEWAL),
                ("scope", AZURE_SCOPE),
            ]),
        ]
    );
}

#[test]
fn a_token_request_is_not_redirected_elsewhere() {
    for target in [
        "https://evil.example/site/oauth2/access_token",
        "https://bitbucket.org/site/oauth2/other",
        "https://bitbucket.org/",
    ] {
        for status in [302, 307] {
            let secret = Secret::new(SECRET);
            let flow = open(bitbucket(&secret));
            let site = Site::new(move |_| Answer {
                redirect: Some(target.into()),
                ..answer(status, "")
            });
            let message = plain("");
            let error = CodeFlowError::Hosting(HostingError::Http { status, message });
            assert_eq!(exchange(&flow, &site, None), Err(error.clone()), "{target}");
            assert_eq!(refresh(&flow, &site), Err(error), "{target}");
            assert_eq!(site.sent.lock().unwrap().len(), 2);
        }
    }
}

#[test]
fn an_answer_without_tokens_is_the_right_error() {
    let hosting = CodeFlowError::Hosting;
    let http = |status, text| {
        let message = plain(text);
        hosting(HostingError::Http { status, message })
    };
    let invalid = |text| hosting(HostingError::InvalidResponse(plain(text)));
    let failed = |code, description: Option<&str>| CodeFlowError::Failed {
        code: plain(code),
        description: description.map(plain),
    };
    let grant = r#"{"error": "invalid_grant", "error_description": "Invalid refresh_token"}"#;
    let client = r#"{"error": "invalid_client"}"#;
    let unusable = || invalid("an unusable token");
    let long = "a".repeat(64 * 1024 + 1);
    let long_renewal = json!({"access_token": "a", "refresh_token": long}).to_string();
    let long = json!({"access_token": long}).to_string();
    // Status, body, the error of an exchange, and that of a renewal.
    let rows = [
        (
            400,
            grant,
            failed("invalid_grant", Some("Invalid refresh_token")),
            http(400, "Invalid refresh_token"),
        ),
        (
            401,
            client,
            failed("invalid_client", None),
            hosting(HostingError::Unauthorized),
        ),
        (
            404,
            client,
            failed("invalid_client", None),
            hosting(HostingError::NotFound),
        ),
        (
            200,
            grant,
            failed("invalid_grant", Some("Invalid refresh_token")),
            http(400, "invalid_grant"),
        ),
        (503, "down", http(503, ""), http(503, "")),
        (
            200,
            "<html>",
            invalid("unexpected JSON for the token"),
            invalid("unexpected JSON for the token"),
        ),
        (
            200,
            r#"{"access_token": 7}"#,
            invalid("unexpected JSON for the token"),
            invalid("unexpected JSON for the token"),
        ),
        (
            200,
            "{}",
            invalid("neither a token nor an error"),
            invalid("neither a token nor an error"),
        ),
        (200, r#"{"access_token": "a b"}"#, unusable(), unusable()),
        (
            200,
            r#"{"access_token": "a", "refresh_token": ""}"#,
            unusable(),
            unusable(),
        ),
        (200, &long, unusable(), unusable()),
        (200, &long_renewal, unusable(), unusable()),
    ];
    let secret = Secret::new(SECRET);
    let flow = open(bitbucket(&secret));
    for (status, body, of_exchange, of_refresh) in rows {
        let site = Site::answering(status, body);
        let place = format!("{status} {}", &body[..body.len().min(40)]);
        assert_eq!(exchange(&flow, &site, None), Err(of_exchange), "{place}");
        assert_eq!(refresh(&flow, &site), Err(of_refresh), "{place}");
    }
    // Only the device flow reads an `interval`.
    let site = Site::answering(200, r#"{"access_token": "a", "interval": "5"}"#);
    assert_eq!(refresh(&flow, &site), Ok(("a".into(), None, None)));
}

/// The code host sends back all that it got.
#[test]
fn no_error_shows_a_secret_that_the_code_host_repeats() {
    let secret = Secret::new(SECRET);
    let pair = STANDARD.encode(format!("{CLIENT}:{SECRET}"));
    let http = |status| {
        let message = plain("");
        CodeFlowError::Hosting(HostingError::Http { status, message })
    };
    let check = |flow: &CodeFlow, status, echo: &str, place: &str| {
        let body = json!({"error": echo, "error_description": echo, "message": echo});
        let site = Site::answering(status, body.to_string());
        let errors = [
            exchange(flow, &site, Some(VERIFIER)).unwrap_err(),
            refresh(flow, &site).unwrap_err(),
        ];
        for (error, sent) in iter::zip(&errors, [&[CODE, VERIFIER][..], &[RENEWAL]]) {
            let text = format!("{error:?}");
            let mut planted = [SECRET, &pair].into_iter().chain(sent.iter().copied());
            assert!(
                !planted.any(|secret| text.contains(secret)),
                "{status} {place}"
            );
        }
        errors
    };
    for status in [200, 400, 401, 403, 404, 422, 429, 500] {
        // Without the client secret, each is masked where it stands.
        let echo = format!("no {CODE} {VERIFIER} {RENEWAL}");
        check(&open(bitbucket(&secret)), status, &echo, "grant");
        check(&open(AZURE), status, &echo, "grant of a public client");
        // With it nothing of the text is left, also when the cut would fall into the secret.
        for (echo, place) in [
            (format!("Basic {pair} {SECRET}"), "both"),
            (format!("{}{SECRET}", "x".repeat(490)), "cut"),
            (format!("{}{pair}", "x".repeat(490)), "cut pair"),
            (format!("{}{SECRET}", "x ".repeat(400)), "behind the cut"),
        ] {
            let flow = open(bitbucket(&secret));
            let [of_exchange, of_refresh] = check(&flow, status, &echo, place);
            assert_eq!(of_exchange, http(400), "{status} {place}");
            let of_status = match status {
                200 => http(400),
                401 => CodeFlowError::Hosting(HostingError::Unauthorized),
                404 => CodeFlowError::Hosting(HostingError::NotFound),
                429 => {
                    let retry_after_seconds = None;
                    CodeFlowError::Hosting(HostingError::SecondaryRateLimited {
                        retry_after_seconds,
                    })
                }
                status => http(status),
            };
            assert_eq!(of_refresh, of_status, "{status} {place}");
        }
    }
}

#[test]
fn endpoints_are_https_the_redirect_leads_to_this_computer_and_the_client_is_complete() {
    let (secret, blank, empty) = (Secret::new("s"), Secret::new(" "), Secret::new(""));
    let client = Client {
        authorize_url: "https://example.test/authorize",
        token_url: "https://example.test/token",
        ..bitbucket(&secret)
    };
    let kind = |client| match CodeFlow::new(client).err() {
        Some(CodeFlowError::Hosting(error)) => error.kind(),
        other => panic!("{other:?}"),
    };
    for url in [
        "http://example.test/token",
        "https://user@example.test/token",
        "https://user:pass@example.test/token",
        "https://example.test/t?x=1",
        "https://example.test/t?",
        "https://example.test/t#x",
        "https://example.test/t#",
        "https://example.test/a/../t",
        "https://example.test/%2E%2e/t",
        "https://exa mple.test/t",
        "https:///t",
        "",
    ] {
        let of_token = Client {
            token_url: url,
            ..client
        };
        let of_page = Client {
            authorize_url: url,
            ..client
        };
        assert_eq!(kind(of_token), Some(Kind::InvalidHost), "{url}");
        assert_eq!(kind(of_page), Some(Kind::InvalidHost), "{url}");
    }
    let redirected = |redirect_uri| Client {
        redirect_uri,
        ..client
    };
    for url in [
        "http://0.0.0.0:47823/callback",
        "http://localhost:47823/callback",
        "http://localhost:47823/",
        "https://127.0.0.1:47823/callback",
        "http://127.0.0.1/callback",
        "http://127.0.0.1:/callback",
        "http://127.0.0.1:47823",
        "http://127.0.0.1:65536/callback",
        "http://127.0.0.1:047823/callback",
        "http://127.0.0.1:+4782/callback",
        "http://127.0.0.1:80@evil.example/callback",
        "http://127.0.0.1:47823/callback?x=1",
        "http://127.0.0.1:47823/callback#x",
        "http://127.0.0.1:47823/call back",
        "http://127.0.0.1:47823/a/../callback",
        "http://127.0.0.1:47823/./callback",
        "http://127.0.0.1:47823/callback/%2E%2e",
        "http://127.0.0.1:47823/..;x/callback",
        "http://127.0.0.1:47823/callback/..%00",
        "http://127.0.0.1:47823//callback",
        "http://127.0.0.1:47823/call%2",
        "http://127.0.0.1:47823/call%zzback",
        "http://127.0.0.1.evil.example:47823/callback",
        "http://user@127.0.0.1:47823/callback",
        "http://evil.example:47823/callback",
        "",
    ] {
        assert_eq!(kind(redirected(url)), Some(Kind::InvalidHost), "{url}");
    }
    // Only a whole `.` or `..` is refused.
    let dotted = Client {
        token_url: "https://git.example.test:8443/gitlab.v2/..a/token",
        ..client
    };
    assert!(CodeFlow::new(dotted).is_ok());
    for url in [
        "http://127.0.0.1:65535/a/b%20c",
        "http://127.0.0.1:65535/a.b/..c",
        "http://127.0.0.1:65535/a;b",
    ] {
        assert!(CodeFlow::new(redirected(url)).is_ok(), "{url}");
    }

    for secret in [&blank, &empty] {
        let client = Client {
            secret: Some(secret),
            ..client
        };
        let error = CodeFlow::new(client).err();
        assert_eq!(error, Some(CodeFlowError::MissingClient));
    }
    for id in ["", " ", "\n"] {
        let error = CodeFlow::new(Client { id, ..client }).err();
        assert_eq!(error, Some(CodeFlowError::MissingClient));
    }
}

// MARK: - The refresher

const KEY: &str = "gitlab.profile.gitlab.com";
/// In milliseconds.
const NOW: i64 = 2_000_000_000_000;

type Pair = (&'static str, Option<&'static str>, Option<i64>);

/// Still valid for 30 s, inside the margin.
const EXPIRED: Pair = ("access-old", Some("refresh-old"), Some(NOW + 30_000));
const FRESH: Pair = ("access-new", Some("refresh-new"), Some(NOW + 7_200_000));

/// What the refresher asks for. A renewal and a save come with their tokens.
#[derive(Clone, Debug, PartialEq)]
enum Ask {
    Now,
    Start,
    Read,
    Renew(String),
    Write(String),
}

type Hook = Box<dyn Fn(&Ask, usize) + Send + Sync>;
type Renew = Box<dyn Fn(&App, usize) -> Result<Tokens, HostingError> + Send + Sync>;

/// The app, with a store for one account.
struct App {
    refresher: Refresher,
    stored: Mutex<Option<TokenPair>>,
    /// Before each ask is answered, with the number of asks of this kind so far.
    hook: Hook,
    /// Gets the number of the renewal, from 1.
    renew: Renew,
    asks: Mutex<Vec<Ask>>,
    fails: Mutex<Vec<&'static str>>,
}

#[derive(Clone)]
struct Fake {
    app: Arc<App>,
    token: CancelToken,
}

fn tokens(access: &str, refresh: Option<&str>, expires_in: Option<i32>) -> Tokens {
    Tokens {
        access: Secret::new(access),
        refresh: refresh.map(Secret::new),
        expires_in,
    }
}

fn pair((access, refresh, expires_at): Pair) -> TokenPair {
    TokenPair {
        access: Secret::new(access),
        refresh: refresh.map(Secret::new),
        expires_at,
    }
}

fn numbered(_: &App, call: usize) -> Result<Tokens, HostingError> {
    let (access, refresh) = (format!("access-{call}"), format!("refresh-{call}"));
    Ok(tokens(&access, Some(&refresh), Some(7200)))
}

fn rejection(status: u16) -> HostingError {
    native(NativeClass::Hosting, Some(Kind::Http), Some(status))
}

fn native(class: NativeClass, kind: Option<Kind>, status: Option<u16>) -> HostingError {
    HostingError::Native(NativeError {
        id: 7,
        class,
        kind,
        status,
        text: plain("invalid_grant"),
    })
}

impl Fake {
    fn new(
        stored: Option<Pair>,
        renew: impl Fn(&App, usize) -> Result<Tokens, HostingError> + Send + Sync + 'static,
    ) -> Self {
        Self::hooked(stored, renew, |_, _| {})
    }

    fn hooked(
        stored: Option<Pair>,
        renew: impl Fn(&App, usize) -> Result<Tokens, HostingError> + Send + Sync + 'static,
        hook: impl Fn(&Ask, usize) + Send + Sync + 'static,
    ) -> Self {
        Self {
            app: Arc::new(App {
                refresher: Refresher::default(),
                stored: Mutex::new(stored.map(pair)),
                hook: Box::new(hook),
                renew: Box::new(renew),
                asks: Mutex::default(),
                fails: Mutex::default(),
            }),
            token: CancelToken::new(),
        }
    }

    /// The same app, for another caller.
    fn caller(&self) -> Self {
        Self {
            app: self.app.clone(),
            token: CancelToken::new(),
        }
    }

    fn token_rejecting(&self, rejected: Option<&str>) -> Result<String, RefresherError> {
        let rejected = rejected.map(Secret::new);
        let token = (self.app.refresher).token(self, KEY, rejected.as_ref());
        token.map(|token| token.expose().to_owned())
    }

    fn get(&self) -> Result<String, RefresherError> {
        self.token_rejecting(None)
    }

    fn begin(&self) -> Receiver<Result<String, RefresherError>> {
        let fake = self.clone();
        let (result, running) = channel();
        thread::spawn(move || result.send(fake.get()));
        running
    }

    fn ask(&self, ask: Ask) -> Result<(), HostingError> {
        let (count, fails) = {
            let asks = &mut *self.app.asks.lock().unwrap();
            asks.push(ask.clone());
            let same = |other: &&Ask| name(other) == name(&ask);
            let count = asks.iter().filter(same).count();
            let has_renewed = asks.iter().any(|ask| name(ask) == "renew");
            let fails = self.app.fails.lock().unwrap();
            let fails = fails.contains(&name(&ask))
                || ask == Ask::Now && has_renewed && fails.contains(&"now after renew");
            (count, fails)
        };
        (self.app.hook)(&ask, count);
        if fails {
            return Err(native(NativeClass::Other, None, None));
        }
        Ok(())
    }

    fn fail(&self, what: &[&'static str]) {
        *self.app.fails.lock().unwrap() = what.to_vec();
    }

    fn asks(&self) -> Vec<Ask> {
        self.app.asks.lock().unwrap().clone()
    }

    /// The refresh tokens that were sent.
    fn renewals(&self) -> Vec<String> {
        let sent = self.asks().into_iter().filter_map(|ask| match ask {
            Ask::Renew(token) => Some(token),
            _ => None,
        });
        sent.collect()
    }

    fn saves(&self) -> usize {
        let asks = self.asks();
        asks.iter().filter(|ask| name(ask) == "write").count()
    }

    fn store(&self, stored: Pair) {
        self.app.store(stored);
    }

    fn stored(&self) -> Option<(String, Option<String>, Option<i64>)> {
        let stored = self.app.stored.lock().unwrap();
        let pair = stored.as_ref()?;
        let refresh = pair.refresh.as_ref();
        let refresh = refresh.map(|token| token.expose().to_owned());
        Some((pair.access.expose().into(), refresh, pair.expires_at))
    }

    fn has(&self, (access, refresh, expires_at): Pair) -> bool {
        self.stored() == Some((access.into(), refresh.map(Into::into), expires_at))
    }
}

impl App {
    fn store(&self, stored: Pair) {
        *self.stored.lock().unwrap() = Some(pair(stored));
    }
}

fn name(ask: &Ask) -> &'static str {
    match ask {
        Ask::Now => "now",
        Ask::Start => "start",
        Ask::Read => "read",
        Ask::Renew(_) => "renew",
        Ask::Write(_) => "write",
    }
}

impl HostingHost for Fake {
    fn token(&self, _: Option<&Secret>) -> Result<Option<Secret>, HostingError> {
        panic!("the refresher asked for a token")
    }

    fn http(&self, _: &Hop) -> Result<Answer, HostingError> {
        panic!("the refresher sent a request")
    }

    fn wait(&self, _: u64) -> Result<(), HostingError> {
        Ok(())
    }

    fn start_load(&self, load: u64) -> Result<(), HostingError> {
        self.ask(Ask::Start)?;
        let fake = self.caller();
        thread::spawn(move || fake.app.refresher.run(load, &fake));
        Ok(())
    }

    fn cancel_token(&self) -> &CancelToken {
        &self.token
    }

    fn child(&self, _: CancelToken, _: u64) -> Arc<dyn HostingHost> {
        panic!("no parallel reads here")
    }

    fn drop_requests(&self, _: u64) {}
}

impl RefresherHost for Fake {
    fn now(&self) -> Result<i64, HostingError> {
        self.ask(Ask::Now)?;
        Ok(NOW)
    }

    fn store_read(&self, key: &str) -> Result<Option<TokenPair>, HostingError> {
        assert_eq!(key, KEY);
        self.ask(Ask::Read)?;
        Ok(self.app.stored.lock().unwrap().clone())
    }

    fn store_write(&self, key: &str, pair: &TokenPair) -> Result<(), HostingError> {
        assert_eq!(key, KEY);
        self.ask(Ask::Write(pair.access.expose().into()))?;
        *self.app.stored.lock().unwrap() = Some(pair.clone());
        Ok(())
    }

    fn renew(&self, key: &str, refresh_token: &Secret) -> Result<Tokens, HostingError> {
        assert_eq!(key, KEY);
        self.ask(Ask::Renew(refresh_token.expose().into()))?;
        (self.app.renew)(&self.app, self.renewals().len())
    }
}

/// Holds an ask until `release`.
struct Gate {
    entered: Receiver<()>,
    release: Sender<()>,
}

impl Gate {
    /// The hook holds the ask `name` when it comes for the `count`th time.
    fn at(held: &'static str, at: usize) -> (Self, impl Fn(&Ask, usize) + Send + Sync) {
        let (enter, entered) = channel();
        let (release, released) = channel();
        let held_ask = Mutex::new((enter, released));
        let hook = move |ask: &Ask, count: usize| {
            if name(ask) == held && count == at {
                let (enter, released) = &*held_ask.lock().unwrap();
                enter.send(()).unwrap();
                released.recv_timeout(PATIENCE).expect("never released");
            }
        };
        (Self { entered, release }, hook)
    }

    fn wait(&self) {
        let entered = self.entered.recv_timeout(PATIENCE);
        entered.expect("this was never asked");
    }

    fn open(&self) {
        self.release.send(()).unwrap();
    }
}

fn end<T>(running: &Receiver<T>) -> T {
    running.recv_timeout(PATIENCE).expect("it never ended")
}

/// Nothing tells from outside that a caller waits, so this gives it time.
fn assert_waits<T: Debug + PartialEq>(running: &Receiver<T>) {
    let result = running.recv_timeout(Duration::from_millis(50));
    assert_eq!(result, Err(RecvTimeoutError::Timeout));
}

#[test]
fn callers_share_one_renewal_that_is_saved_before_anyone_gets_it() {
    let (gate, hook) = Gate::at("write", 1);
    let fake = Fake::hooked(Some(EXPIRED), numbered, hook);
    let first = fake.begin();
    gate.wait();
    let callers: Vec<_> = iter::once(first)
        .chain((0..19).map(|_| fake.caller().begin()))
        .collect();
    callers.iter().take(3).for_each(assert_waits);
    assert!(fake.has(EXPIRED));
    gate.open();
    for caller in &callers {
        assert_eq!(end(caller), Ok("access-1".into()));
    }
    assert!(fake.has(("access-1", Some("refresh-1"), Some(NOW + 7_200_000))));
    assert_eq!(fake.renewals(), ["refresh-old"]);
    assert_eq!(fake.saves(), 1);
    // It is fresh, so later callers get it as it is.
    assert_eq!(fake.get(), Ok("access-1".into()));
    assert_eq!(fake.renewals().len(), 1);
}

#[test]
fn a_caller_that_gives_up_does_not_stop_a_renewal() {
    for held in ["start", "read", "renew", "write"] {
        let (gate, hook) = Gate::at(held, 1);
        let fake = Fake::hooked(Some(EXPIRED), numbered, hook);
        let first = fake.begin();
        gate.wait();
        let second = fake.caller().begin();
        fake.token.cancel();
        if held != "start" {
            // At once, and not when the renewal ends.
            assert_eq!(end(&first), Err(RefresherError::Cancelled), "{held}");
        }
        assert_waits(&second);
        gate.open();
        if held == "start" {
            assert_eq!(end(&first), Err(RefresherError::Cancelled), "{held}");
        }
        assert_eq!(end(&second), Ok("access-1".into()), "{held}");
        assert!(fake.has(("access-1", Some("refresh-1"), Some(NOW + 7_200_000))));
        assert_eq!(fake.renewals(), ["refresh-old"]);
    }
    // Also when nobody waits any more.
    let (gate, hook) = Gate::at("renew", 1);
    let fake = Fake::hooked(Some(EXPIRED), numbered, hook);
    let only = fake.begin();
    gate.wait();
    fake.token.cancel();
    assert_eq!(end(&only), Err(RefresherError::Cancelled));
    gate.open();
    assert_eq!(fake.caller().get(), Ok("access-1".into()));
    assert_eq!(fake.renewals().len(), 1);
}

#[test]
fn a_refused_renewal_needs_a_new_sign_in_and_is_not_tried_again() {
    let unauthorized = native(NativeClass::Hosting, Some(Kind::Unauthorized), None);
    for refusal in [rejection(400), unauthorized, HostingError::Unauthorized] {
        let error = refusal.clone();
        let fake = Fake::new(Some(EXPIRED), move |_, _| Err(error.clone()));
        for rejected in [None, None, Some("access-old")] {
            let result = fake.token_rejecting(rejected);
            assert_eq!(result, Err(RefresherError::ReconnectNeeded), "{refusal:?}");
        }
        assert_eq!(fake.renewals(), ["refresh-old"]);
        assert!(fake.has(EXPIRED));
        // A new sign-in saves new tokens.
        fake.store(FRESH);
        assert_eq!(fake.get(), Ok("access-new".into()));
        assert_eq!(fake.renewals().len(), 1);
    }
}

#[test]
fn tokens_that_another_process_renewed_are_used_as_they_are() {
    let fake = Fake::new(Some(FRESH), numbered);
    assert_eq!(fake.get(), Ok("access-new".into()));
    // The code host refused that one, and meanwhile there are others.
    fake.store(("access-other", Some("refresh-other"), Some(NOW + 3_600_000)));
    assert_eq!(
        fake.token_rejecting(Some("access-new")),
        Ok("access-other".into())
    );
    assert!(fake.renewals().is_empty());
    // Without others they are renewed.
    assert_eq!(
        fake.token_rejecting(Some("access-other")),
        Ok("access-1".into())
    );
    assert_eq!(fake.renewals(), ["refresh-other"]);
}

#[test]
fn a_refused_renewal_is_tried_once_more_with_a_newer_refresh_token() {
    // Another process renewed the tokens while the request was on its way, and they expired.
    let newer = ("access-other", Some("refresh-other"), Some(NOW - 5_000));
    let fake = Fake::new(Some(EXPIRED), move |app, call| {
        if call == 1 {
            app.store(newer);
            return Err(rejection(400));
        }
        numbered(app, call)
    });
    assert_eq!(fake.get(), Ok("access-2".into()));
    assert_eq!(fake.renewals(), ["refresh-old", "refresh-other"]);
    assert!(fake.has(("access-2", Some("refresh-2"), Some(NOW + 7_200_000))));

    // Once: then the account needs a new sign-in, and neither token is sent again.
    let fake = Fake::new(Some(EXPIRED), move |app, _| {
        app.store(newer);
        Err(rejection(400))
    });
    for _ in 0..2 {
        assert_eq!(fake.get(), Err(RefresherError::ReconnectNeeded));
    }
    assert_eq!(fake.renewals(), ["refresh-old", "refresh-other"]);

    // Tokens that are still good are used, and not replaced once more.
    let fake = Fake::new(Some(EXPIRED), |app, _| {
        app.store(FRESH);
        Err(rejection(400))
    });
    assert_eq!(fake.get(), Ok("access-new".into()));
    assert_eq!(fake.renewals().len(), 1);
    assert!(fake.has(FRESH));
}

#[test]
fn a_renewal_that_fails_leaves_the_stored_tokens() {
    for failure in [
        native(NativeClass::Hosting, Some(Kind::Transport), None),
        native(NativeClass::Cancelled, None, None),
        native(NativeClass::Other, None, None),
        rejection(503),
        native(NativeClass::Hosting, Some(Kind::Forbidden), Some(400)),
    ] {
        let error = failure.clone();
        let fake = Fake::new(Some(EXPIRED), move |app, call| {
            if call == 1 {
                return Err(error.clone());
            }
            numbered(app, call)
        });
        assert_eq!(fake.get(), Err(RefresherError::RenewalFailed(failure)));
        assert!(fake.has(EXPIRED));
        assert_eq!(fake.saves(), 0);
        assert_eq!(fake.get(), Ok("access-2".into()));
        assert_eq!(fake.renewals(), ["refresh-old", "refresh-old"]);
    }
}

#[test]
fn without_a_refresh_token_only_a_good_access_token_is_handed_out() {
    let needed = Err(RefresherError::ReconnectNeeded);
    let expired = Fake::new(Some(("access-old", None, Some(NOW))), numbered);
    assert_eq!(expired.get(), needed);
    let valid = Fake::new(Some(("access-pat", None, None)), numbered);
    assert_eq!(valid.get(), Ok("access-pat".into()));
    assert_eq!(valid.token_rejecting(Some("access-pat")), needed);
    let none = Fake::new(None, numbered);
    assert_eq!(none.get(), needed);
    for fake in [expired, valid, none] {
        assert!(fake.renewals().is_empty());
    }
}

#[test]
fn a_token_that_was_replaced_is_not_renewed_again() {
    let fake = Fake::new(Some(FRESH), numbered);
    assert_eq!(fake.get(), Ok("access-new".into()));
    // Two requests were refused with the same token.
    for _ in 0..2 {
        let token = fake.token_rejecting(Some("access-new"));
        assert_eq!(token, Ok("access-1".into()));
    }
    assert_eq!(fake.renewals().len(), 1);
    // Another process, which finds the new one in the store.
    let other = Fake::new(
        Some(("access-1", Some("refresh-1"), Some(NOW + 7_200_000))),
        numbered,
    );
    assert_eq!(
        other.token_rejecting(Some("access-new")),
        Ok("access-1".into())
    );
    assert!(other.renewals().is_empty());
}

#[test]
fn a_caller_does_not_get_the_refused_token_from_a_renewal_of_others() {
    // The first finds the token in the store still good, and the second was just refused with it.
    let (gate, hook) = Gate::at("read", 1);
    let fake = Fake::hooked(Some(FRESH), numbered, hook);
    let first = fake.begin();
    gate.wait();
    let (second, caller) = (fake.caller(), fake.caller());
    let (result, refused) = channel();
    thread::spawn(move || result.send(second.token_rejecting(Some("access-new"))));
    assert_waits(&refused);
    gate.open();
    assert_eq!(end(&first), Ok("access-new".into()));
    assert_eq!(end(&refused), Ok("access-1".into()));
    assert_eq!(caller.get(), Ok("access-1".into()));
    assert_eq!(fake.renewals(), ["refresh-new"]);
}

#[test]
fn a_renewal_without_a_new_refresh_token_keeps_the_old_one() {
    let fake = Fake::new(Some(EXPIRED), |_, _| {
        Ok(tokens("access-1", None, Some(600)))
    });
    assert_eq!(fake.get(), Ok("access-1".into()));
    assert!(fake.has(("access-1", Some("refresh-old"), Some(NOW + 600_000))));

    // Without a time they are good until the code host refuses them.
    let fake = Fake::new(Some(EXPIRED), |_, _| Ok(tokens("access-1", None, None)));
    assert_eq!(fake.get(), Ok("access-1".into()));
    assert!(fake.has(("access-1", Some("refresh-old"), None)));
}

#[test]
fn a_failed_save_hands_out_nothing_and_a_used_up_refresh_token_is_not_sent_again() {
    let fake = Fake::new(Some(EXPIRED), numbered);
    fake.fail(&["write"]);
    assert_eq!(fake.get(), Err(RefresherError::StoreFailed));
    fake.fail(&[]);
    assert_eq!(fake.get(), Err(RefresherError::ReconnectNeeded));
    assert_eq!(fake.renewals(), ["refresh-old"]);

    // One that stays valid can be sent again.
    let fake = Fake::new(Some(EXPIRED), |_, _| {
        Ok(tokens("access-1", Some("refresh-old"), None))
    });
    fake.fail(&["write"]);
    assert_eq!(fake.get(), Err(RefresherError::StoreFailed));
    fake.fail(&[]);
    assert_eq!(fake.get(), Ok("access-1".into()));
    assert_eq!(fake.renewals().len(), 2);
}

#[test]
fn a_store_that_cannot_be_read_and_an_op_that_does_not_start_are_errors() {
    let fake = Fake::new(Some(EXPIRED), numbered);
    fake.fail(&["read"]);
    assert_eq!(fake.get(), Err(RefresherError::StoreFailed));
    fake.fail(&["start"]);
    let error = native(NativeClass::Other, None, None);
    assert_eq!(fake.get(), Err(RefresherError::RenewalFailed(error)));
    assert!(fake.renewals().is_empty());
    fake.fail(&[]);
    assert_eq!(fake.get(), Ok("access-1".into()));
}

/// The old refresh token is used up as soon as the answer is here, so nothing may stand between it and the save.
#[test]
fn nothing_can_fail_between_the_answer_and_the_save() {
    let fake = Fake::new(Some(EXPIRED), numbered);
    fake.fail(&["now after renew"]);
    assert_eq!(fake.get(), Ok("access-1".into()));
    assert!(fake.has(("access-1", Some("refresh-1"), Some(NOW + 7_200_000))));
    let asks = fake.asks();
    let renewed = asks.iter().position(|ask| name(ask) == "renew").unwrap();
    assert_eq!(asks[renewed + 1..], [Ask::Write("access-1".into())]);

    // Before it nothing is lost: for the stored tokens, and, when they were refused, right before the request.
    for (stored, rejected) in [(EXPIRED, None), (FRESH, Some("access-new"))] {
        let fake = Fake::new(Some(stored), numbered);
        fake.fail(&["now"]);
        let failed = Err(RefresherError::RenewalFailed(native(
            NativeClass::Other,
            None,
            None,
        )));
        assert_eq!(fake.token_rejecting(rejected), failed);
        assert!(fake.renewals().is_empty());
        assert!(fake.has(stored));
        fake.fail(&[]);
        assert_eq!(fake.token_rejecting(rejected), Ok("access-1".into()));
    }
}

#[test]
fn without_the_time_what_was_handed_out_is_not_used() {
    let fake = Fake::new(Some(FRESH), numbered);
    assert_eq!(fake.get(), Ok("access-new".into()));
    let asked = fake.asks().len();
    fake.fail(&["now"]);
    let error = native(NativeClass::Other, None, None);
    assert_eq!(fake.get(), Err(RefresherError::RenewalFailed(error)));
    assert_eq!(fake.asks()[asked..], [Ask::Now]);
    fake.fail(&[]);
    assert_eq!(fake.get(), Ok("access-new".into()));
    assert!(fake.renewals().is_empty());
}

/// `forget` at each step of a renewal, and what was asked until then.
#[test]
fn after_forget_a_renewal_sends_saves_and_hands_out_nothing() {
    let steps = ["start", "read", "now", "renew", "write"];
    for (at, held) in steps.into_iter().enumerate() {
        let (gate, hook) = Gate::at(held, 1);
        let fake = Fake::hooked(Some(EXPIRED), numbered, hook);
        let caller = fake.begin();
        gate.wait();
        let others = fake.caller().begin();
        assert_waits(&others);
        fake.app.refresher.forget(KEY);
        gate.open();
        for caller in [caller, others] {
            assert_eq!(end(&caller), Err(RefresherError::Cancelled), "{held}");
        }
        let asks = fake.asks();
        let last = asks.last().map(name);
        // The refresher asks for the time twice: for the stored tokens, and before the request.
        assert!(last == Some(held), "{held}: {last:?}");
        assert_eq!(fake.renewals().len(), usize::from(at >= 3), "{held}");
        // A save that the store already does is not taken back.
        assert_eq!(fake.has(EXPIRED), held != "write", "{held}");

        // The new sign-in.
        fake.store(FRESH);
        assert_eq!(fake.get(), Ok("access-new".into()), "{held}");
        assert!(fake.has(FRESH));
    }
}

#[test]
fn forget_ends_a_mark_and_what_was_handed_out() {
    let fake = Fake::new(Some(FRESH), numbered);
    assert_eq!(fake.get(), Ok("access-new".into()));
    fake.store(("access-other", None, None));
    assert_eq!(fake.get(), Ok("access-new".into()));
    fake.app.refresher.forget(KEY);
    assert_eq!(fake.get(), Ok("access-other".into()));

    let fake = Fake::new(Some(EXPIRED), |app, call| {
        if call == 1 {
            return Err(rejection(400));
        }
        numbered(app, call)
    });
    for _ in 0..2 {
        assert_eq!(fake.get(), Err(RefresherError::ReconnectNeeded));
    }
    fake.app.refresher.forget(KEY);
    assert_eq!(fake.get(), Ok("access-2".into()));
}

#[test]
fn forget_while_the_app_tells_the_time_takes_back_what_was_handed_out() {
    let (gate, hook) = Gate::at("now", 2);
    let fake = Fake::hooked(Some(FRESH), numbered, hook);
    assert_eq!(fake.get(), Ok("access-new".into()));
    let caller = fake.begin();
    gate.wait();
    fake.app.refresher.forget(KEY);
    fake.store(("access-other", None, None));
    gate.open();
    assert_eq!(end(&caller), Ok("access-other".into()));
}

#[test]
fn an_old_renewal_that_ends_late_leaves_the_new_one_in_place() {
    let (old, old_hook) = Gate::at("renew", 1);
    let (new, new_hook) = Gate::at("renew", 2);
    let fake = Fake::hooked(Some(EXPIRED), numbered, move |ask, count| {
        old_hook(ask, count);
        new_hook(ask, count);
    });
    let first = fake.begin();
    old.wait();
    fake.app.refresher.forget(KEY);
    fake.store(("access-b", Some("refresh-b"), Some(NOW)));
    let second = fake.caller().begin();
    new.wait();
    old.open();
    assert_eq!(end(&first), Err(RefresherError::Cancelled));
    // Still the one that others join.
    let third = fake.caller().begin();
    assert_waits(&third);
    new.open();
    let token = end(&second);
    assert!(token.is_ok());
    assert_eq!(end(&third), token);
    assert_eq!(fake.renewals(), ["refresh-old", "refresh-b"]);
    assert_eq!(fake.saves(), 1);
}

#[test]
fn accounts_are_apart() {
    // Another account's `forget` does not stop it.
    let (gate, hook) = Gate::at("renew", 1);
    let fake = Fake::hooked(Some(EXPIRED), numbered, hook);
    let caller = fake.begin();
    gate.wait();
    fake.app.refresher.forget("github.profile.github.com");
    fake.app.refresher.forget(&format!("{KEY}/x"));
    gate.open();
    assert_eq!(end(&caller), Ok("access-1".into()));
}
