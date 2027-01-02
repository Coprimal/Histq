//! Code hosts: the host app as what `histq_core::hosting` asks, the op of a shared load, the sign-ins and the refresher.
//! The header has the messages, under HOSTING.

use std::any::Any;
use std::sync::Arc;

use histq_core::base::hosts::HostingKind;
use histq_core::hosting::cache::{AccountKey, Cache, RepositoryKey};
use histq_core::hosting::client;
use histq_core::hosting::device::{DeviceError, DeviceFlow, Tokens};
use histq_core::hosting::http::{Answer, Hop, Loaded};
use histq_core::hosting::oauth::{Client, CodeFlow, CodeFlowError};
use histq_core::hosting::refresher::{Refresher, RefresherError, RefresherHost, TokenPair};
use histq_core::hosting::remote::{RemoteUrl, WebTarget};
use histq_core::hosting::{
    HostText, HostingError, HostingHost, Kind, NativeClass, NativeError, Secret,
};
use histq_core::process::CancelToken;
use serde::{Deserialize, Deserializer, Serialize};
use serde_json::{Map, Value, json};

use crate::process::no_handle;
use crate::{Error, Host, Message, Op, Span, from_handle, lock, new_handle};

// MARK: - The host app

/// Asks the host app. A group of parallel reads has one of its own.
struct App(Host);

/// A field that may be null, but must be there.
fn stated<'de, T: Deserialize<'de>, D: Deserializer<'de>>(field: D) -> Result<T, D::Error> {
    T::deserialize(field)
}

/// Puts `part` into the byte section of a message.
fn pack(bytes: &mut Vec<u8>, part: &[u8]) -> Span {
    let span = Span(bytes.len() as u64, part.len() as u64);
    bytes.extend_from_slice(part);
    span
}

/// Why the host app gave no answer. `text` hides what the request held: the app's text may quote it.
fn no_answer(error: Error, text: impl Fn(&str) -> HostText) -> HostingError {
    #[derive(Deserialize)]
    struct Fields {
        id: u64,
        class: String,
        kind: Option<String>,
        status: Option<u16>,
        text: String,
    }
    match &*error.kind {
        "cancelled" => return HostingError::Cancelled,
        "host_error" => {
            if let Ok(fields) = serde_json::from_value::<Fields>(Value::Object(error.fields)) {
                return HostingError::Native(NativeError {
                    id: fields.id,
                    class: match &*fields.class {
                        "hosting" => NativeClass::Hosting,
                        "cancelled" => NativeClass::Cancelled,
                        _ => NativeClass::Other,
                    },
                    kind: fields.kind.as_deref().and_then(Kind::from_name),
                    status: fields.status,
                    text: text(&fields.text),
                });
            }
        }
        _ => {}
    }
    // The app keeps nothing under 0, so it shows the text.
    HostingError::Native(NativeError {
        id: 0,
        class: NativeClass::Other,
        kind: None,
        status: None,
        text: text(&error.kind),
    })
}

impl HostingHost for App {
    fn token(&self, rejected: Option<&Secret>) -> Result<Option<Secret>, HostingError> {
        #[derive(Deserialize)]
        #[serde(deny_unknown_fields)]
        struct Reply {
            #[serde(deserialize_with = "stated")]
            token: Option<Span>,
        }
        let mut bytes = Vec::new();
        let span = rejected.map(|token| pack(&mut bytes, token.expose().as_bytes()));
        let reply = self
            .0
            .ask(&json!({"token": {"rejected": span}}), &bytes)
            .and_then(|message| {
                let Reply { token } = message.parse()?;
                (token.map(|token| secret(&message.bytes, token))).transpose()
            });
        reply.map_err(|error| {
            no_answer(error, |text| {
                HostText::new(text, rejected.map_or(&[], std::slice::from_ref))
            })
        })
    }

    fn http(&self, hop: &Hop) -> Result<Answer, HostingError> {
        #[derive(Serialize)]
        struct Ask<'a> {
            load: u64,
            method: &'static str,
            url: &'a str,
            origin: &'a str,
            headers: &'a [(&'a str, &'a str)],
            authorization: Option<Span>,
            body: Option<Span>,
        }
        #[derive(Deserialize)]
        #[serde(deny_unknown_fields)]
        struct Reply {
            status: u16,
            headers: Vec<(String, String)>,
            redirect: Option<String>,
        }
        let mut bytes = Vec::new();
        let authorization = hop
            .authorization
            .map(|value| pack(&mut bytes, value.expose().as_bytes()));
        let body = (!hop.body.is_empty()).then(|| pack(&mut bytes, hop.body));
        let ask = Ask {
            load: hop.load,
            method: hop.method.name(),
            url: hop.url.as_str(),
            origin: hop.url.origin(),
            headers: &hop.headers,
            authorization,
            body,
        };
        let reply = self
            .0
            .ask(&json!({"http": ask}), &bytes)
            .and_then(|message| {
                let reply: Reply = message.parse()?;
                Ok(Answer {
                    status: reply.status,
                    headers: reply.headers,
                    redirect: reply.redirect,
                    body: message.bytes,
                })
            });
        reply.map_err(|error| no_answer(error, |text| hop.text(text)))
    }

    fn wait(&self, milliseconds: u64) -> Result<(), HostingError> {
        self.tell(&self.0, &json!({"wait": {"milliseconds": milliseconds}}))
    }

    fn start_load(&self, load: u64) -> Result<(), HostingError> {
        self.tell(
            &self.0.uncancelled(),
            &json!({"start_load": {"load": load}}),
        )
    }

    fn cancel_token(&self) -> &CancelToken {
        &self.0.cancel
    }

    fn child(&self, token: CancelToken, group: u64) -> Arc<dyn HostingHost> {
        Arc::new(Self(Host {
            cancel: token,
            group: Some(group),
            ..self.0.clone()
        }))
    }

    fn drop_requests(&self, group: u64) {
        lock(&crate::REQUESTS).retain(|_, request| request.group != Some(group));
    }
}

impl App {
    /// A request whose answer says nothing.
    fn tell(&self, host: &Host, json: &Value) -> Result<(), HostingError> {
        let reply = host.ask(json, &[]).map(drop);
        reply.map_err(|error| no_answer(error, |text| HostText::new(text, &[])))
    }
}

/// A part of the byte section that no message shows.
fn secret(bytes: &[u8], span: Span) -> Result<Secret, Error> {
    let text = str::from_utf8(span.of(bytes)?);
    text.map(Secret::new)
        .map_err(|_| Error::invalid_field("bytes"))
}

/// The tokens of an account, in the store of the host app and on the way to it.
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Pair {
    access_token: Span,
    #[serde(deserialize_with = "stated")]
    refresh_token: Option<Span>,
    #[serde(deserialize_with = "stated")]
    expires_at: Option<i64>,
}

impl RefresherHost for App {
    fn now(&self) -> Result<i64, HostingError> {
        #[derive(Deserialize)]
        #[serde(deny_unknown_fields)]
        struct Reply {
            now: i64,
        }
        let reply = self.0.ask(&json!({"now": {}}), &[]);
        let reply = reply.and_then(|message| message.parse());
        reply
            .map(|Reply { now }| now)
            .map_err(|error| no_answer(error, |text| HostText::new(text, &[])))
    }

    fn store_read(&self, key: &str) -> Result<Option<TokenPair>, HostingError> {
        #[derive(Deserialize)]
        #[serde(deny_unknown_fields)]
        struct Reply {
            #[serde(deserialize_with = "stated")]
            pair: Option<Pair>,
        }
        let read = |message: Message| {
            let Reply { pair } = message.parse()?;
            let Some(pair) = pair else { return Ok(None) };
            let secret = |span| secret(&message.bytes, span);
            Ok(Some(TokenPair {
                access: secret(pair.access_token)?,
                refresh: pair.refresh_token.map(secret).transpose()?,
                expires_at: pair.expires_at,
            }))
        };
        let reply = self.0.ask(&json!({"store_read": {"key": key}}), &[]);
        reply
            .and_then(read)
            .map_err(|error| no_answer(error, |text| HostText::new(text, &[])))
    }

    fn store_write(&self, key: &str, pair: &TokenPair) -> Result<(), HostingError> {
        let mut bytes = Vec::new();
        let mut pack = |token: &Secret| pack(&mut bytes, token.expose().as_bytes());
        let spans = Pair {
            access_token: pack(&pair.access),
            refresh_token: pair.refresh.as_ref().map(pack),
            expires_at: pair.expires_at,
        };
        let ask = json!({"store_write": {"key": key, "pair": spans}});
        let secrets: Vec<_> = [Some(&pair.access), pair.refresh.as_ref()]
            .into_iter()
            .flatten()
            .cloned()
            .collect();
        let reply = self.0.ask(&ask, &bytes).map(drop);
        reply.map_err(|error| no_answer(error, |text| HostText::new(text, &secrets)))
    }

    fn renew(&self, key: &str, refresh_token: &Secret) -> Result<Tokens, HostingError> {
        #[derive(Deserialize)]
        #[serde(deny_unknown_fields)]
        struct Reply {
            access_token: Span,
            #[serde(deserialize_with = "stated")]
            refresh_token: Option<Span>,
            #[serde(deserialize_with = "stated")]
            expires_in: Option<i64>,
        }
        let read = |message: Message| {
            let reply: Reply = message.parse()?;
            let secret = |span| secret(&message.bytes, span);
            Ok(Tokens {
                access: secret(reply.access_token)?,
                refresh: reply.refresh_token.map(secret).transpose()?,
                expires_in: (reply.expires_in)
                    .map(|seconds| seconds.clamp(i32::MIN.into(), i32::MAX.into()) as i32),
            })
        };
        let token = refresh_token.expose().as_bytes();
        let ask = json!({"renew": {"key": key, "refresh_token": [0, token.len()]}});
        let reply = self.0.ask(&ask, token).and_then(read);
        reply.map_err(|error| {
            no_answer(error, |text| {
                HostText::new(text, std::slice::from_ref(refresh_token))
            })
        })
    }
}

// MARK: - Errors

impl From<HostingError> for Error {
    fn from(error: HostingError) -> Self {
        let mut fields = Map::new();
        let mut set = |name: &str, value: Value| {
            if !value.is_null() {
                fields.insert(name.into(), value);
            }
        };
        set("kind", json!(error.kind().map(Kind::name)));
        set("text", json!(error.text()));
        let kind = match &error {
            HostingError::Cancelled => return Self::cancelled(),
            HostingError::Native(native) => {
                let class = match native.class {
                    NativeClass::Hosting => "hosting",
                    NativeClass::Cancelled => "cancelled",
                    NativeClass::Other => "other",
                };
                set("id", json!(native.id));
                set("class", json!(class));
                set("status", json!(native.status));
                "host_error"
            }
            HostingError::RateLimited { resets_at } => {
                set("resets_at", json!(resets_at));
                "hosting_failed"
            }
            HostingError::SecondaryRateLimited {
                retry_after_seconds,
            } => {
                set("retry_after_seconds", json!(retry_after_seconds));
                "hosting_failed"
            }
            HostingError::Http { status, .. } => {
                set("status", json!(status));
                "hosting_failed"
            }
            _ => "hosting_failed",
        };
        Self {
            fields,
            ..Self::new(kind)
        }
    }
}

impl From<DeviceError> for Error {
    fn from(error: DeviceError) -> Self {
        let failed = |reason| Self::new("device_flow_failed").with("reason", reason);
        match error {
            DeviceError::Hosting(error) => error.into(),
            DeviceError::Expired => failed("expired"),
            DeviceError::AccessDenied => failed("access_denied"),
            DeviceError::Failed { code, description } => failed("failed")
                .with("code", code.as_str())
                .with("description", description.as_ref().map(HostText::as_str)),
        }
    }
}

impl From<CodeFlowError> for Error {
    fn from(error: CodeFlowError) -> Self {
        let failed = |reason| Self::new("code_flow_failed").with("reason", reason);
        match error {
            CodeFlowError::Hosting(error) => error.into(),
            CodeFlowError::MissingClient => failed("missing_client"),
            CodeFlowError::InvalidCallback => failed("invalid_callback"),
            CodeFlowError::AccessDenied => failed("access_denied"),
            CodeFlowError::Failed { code, description } => failed("failed")
                .with("code", code.as_str())
                .with("description", description.as_ref().map(HostText::as_str)),
        }
    }
}

impl From<RefresherError> for Error {
    fn from(error: RefresherError) -> Self {
        let failed = |reason| Self::new("renewal_failed").with("reason", reason);
        match error {
            RefresherError::Cancelled => Self::cancelled(),
            RefresherError::ReconnectNeeded => failed("reconnect_needed"),
            RefresherError::StoreFailed => failed("store_failed"),
            RefresherError::RenewalFailed(error) => error.into(),
        }
    }
}

// MARK: - Ops

/// Tells the host app of a request that ended.
fn send_loaded(op: &Op, loaded: &Loaded) {
    let item = json!({"loaded": {
        "load": loaded.load,
        "method": loaded.method.name(),
        "url": loaded.url.as_str(),
        "status": loaded.status,
    }});
    op.item(&item, &[]);
}

/// Runs a part of an op with the host app, and tells it of the requests that `run` puts into its list: once `run` has
/// ended, so that only the op's own thread sends items, and before anyone else sees the result.
pub fn hosting<T>(
    op: &Op,
    run: impl FnOnce(&dyn HostingHost, &mut Vec<Loaded>) -> Result<T, HostingError>,
) -> Result<T, HostingError> {
    let mut loaded = Vec::new();
    let result = run(&App(op.host().clone()), &mut loaded);
    loaded.iter().for_each(|loaded| send_loaded(op, loaded));
    result
}

/// What has shared loads: the client of an account, or what renews its tokens.
pub trait RunsLoads: Any + Send + Sync {
    /// Runs the shared load `load` in `op`, which is its own, with `SharedLoads::run` around `hosting`. False when there is
    /// none with this id, or when it already ran.
    fn run_load(&self, op: &Op, load: u64) -> bool;
}

/// What a handle of such an object holds.
struct Loads(Arc<dyn RunsLoads>);

/// A handle for "hosting.load".
pub fn new_loads_handle(loads: Arc<dyn RunsLoads>) -> u64 {
    new_handle(Loads(loads))
}

/// Runs `run` with the object of `handle`, which must be an `L`.
fn with_loads<L: RunsLoads, T>(handle: u64, run: impl FnOnce(&L) -> T) -> Result<T, Error> {
    let loads = from_handle::<Loads>(handle).ok_or_else(no_handle)?;
    let loads: &dyn Any = &*loads.0;
    loads.downcast_ref().map(run).ok_or_else(no_handle)
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RunLoad {
    handle: u64,
    load: u64,
}

impl RunLoad {
    pub fn run(self, op: &Op) -> Result<Message, Error> {
        let loads = from_handle::<Loads>(self.handle).ok_or_else(no_handle)?;
        if !loads.0.run_load(op, self.load) {
            return Err(Error::invalid_field("load"));
        }
        Ok(Message::new(&json!({}), Vec::new()))
    }
}

// MARK: - Clients

impl RunsLoads for client::Client {
    fn run_load(&self, _: &Op, _: u64) -> bool {
        // None of its methods has shared loads yet.
        false
    }
}

fn kind_named(name: &str) -> Result<HostingKind, Error> {
    HostingKind::from_raw_name(name).ok_or_else(|| Error::invalid_field("kind"))
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct OpenClient {
    kind: String,
    host: String,
    base_path: Vec<String>,
}

impl OpenClient {
    pub fn run(&self) -> Result<Message, Error> {
        let base_path: Vec<_> = self.base_path.iter().map(String::as_str).collect();
        let client = client::Client::new(kind_named(&self.kind)?, &self.host, &base_path)?;
        let facts = client.facts();
        let handle = new_loads_handle(Arc::new(client));
        let reply = json!({"handle": handle, "facts": facts});
        Ok(Message::new(&reply, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CallClient {
    client: u64,
    options: client::Options,
    method: client::Method,
}

impl CallClient {
    pub fn run(self, op: &Op) -> Result<Message, Error> {
        let value = with_loads(self.client, |client: &client::Client| {
            hosting(op, |host, loaded| {
                client.call(host, loaded, &self.options, &self.method)
            })
        })??;
        Ok(Message::new(&json!({"value": value}), Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FindPage {
    client: u64,
    repository: Repository,
    target: WebTarget,
}

impl FindPage {
    pub fn run(self) -> Result<Message, Error> {
        let repository = self.repository.into();
        let url = with_loads(self.client, |client: &client::Client| {
            client.web_url(&repository, &self.target)
        })?;
        Ok(Message::new(&json!({"url": url}), Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FindCheckout {
    client: u64,
    number: i64,
    #[serde(deserialize_with = "stated")]
    label: Option<String>,
    branch: String,
}

impl FindCheckout {
    pub fn run(&self) -> Result<Message, Error> {
        let found = with_loads(self.client, |client: &client::Client| {
            client.checkout_ref(self.number, self.label.as_deref(), &self.branch)
        })?;
        Ok(Message::new(&json!({"ref": found}), Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadRemoteUrl {
    url: String,
    drives: bool,
}

impl ReadRemoteUrl {
    pub fn run(&self) -> Message {
        let remote = RemoteUrl::parse(&self.url, self.drives);
        Message::new(&json!({"remote": remote}), Vec::new())
    }
}

// MARK: - The device flow

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Flow {
    kind: String,
    host: String,
    base_path: Vec<String>,
    client_id: String,
}

impl Flow {
    fn open(&self) -> Result<DeviceFlow, Error> {
        let base_path: Vec<_> = self.base_path.iter().map(String::as_str).collect();
        Ok(DeviceFlow::new(
            kind_named(&self.kind)?,
            &self.host,
            &base_path,
            &self.client_id,
        )?)
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct StartFlow {
    flow: Flow,
    scopes: Vec<String>,
}

impl StartFlow {
    pub fn run(self, op: &Op) -> Result<Message, Error> {
        #[derive(Serialize)]
        struct Code {
            device_code: Span,
            user_code: String,
            verification_uri: String,
            verification_uri_complete: Option<String>,
            expires_in: i32,
            interval: i32,
        }
        let scopes: Vec<_> = self.scopes.iter().map(String::as_str).collect();
        let app = App(op.host().clone());
        let code = self
            .flow
            .open()?
            .start(&app, &scopes, &mut |loaded| send_loaded(op, &loaded))?;
        let mut bytes = Vec::new();
        let reply = Code {
            device_code: pack(&mut bytes, code.code.expose().as_bytes()),
            user_code: code.user_code,
            verification_uri: code.verification_uri,
            verification_uri_complete: code.verification_uri_complete,
            expires_in: code.expires_in,
            interval: code.interval,
        };
        Ok(Message::new(&reply, bytes))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct WaitForToken {
    flow: Flow,
    device_code: Span,
    expires_in: i64,
    interval: i64,
}

impl WaitForToken {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let code = secret(&request.bytes, self.device_code)?;
        // The flow limits both far below.
        let seconds = |number: i64| number.clamp(0, i32::MAX.into()) as i32;
        let (expires_in, interval) = (seconds(self.expires_in), seconds(self.interval));
        let app = App(op.host().clone());
        let tokens = self
            .flow
            .open()?
            .wait(&app, &code, expires_in, interval, &mut |loaded| {
                send_loaded(op, &loaded);
            })?;
        Ok(pack_tokens(&tokens))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RefreshToken {
    flow: Flow,
    refresh_token: Span,
}

impl RefreshToken {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let token = secret(&request.bytes, self.refresh_token)?;
        let app = App(op.host().clone());
        let flow = self.flow.open()?;
        let tokens = flow.refresh(&app, &token, &mut |loaded| send_loaded(op, &loaded))?;
        Ok(pack_tokens(&tokens))
    }
}

fn pack_tokens(tokens: &Tokens) -> Message {
    let mut bytes = Vec::new();
    let mut pack = |token: &Secret| pack(&mut bytes, token.expose().as_bytes());
    let access = pack(&tokens.access);
    let refresh = tokens.refresh.as_ref().map(pack);
    let reply = json!({
        "access_token": access,
        "refresh_token": refresh,
        "expires_in": tokens.expires_in,
    });
    Message::new(&reply, bytes)
}

// MARK: - The code flow

/// An OAuth app on a code host. Each message has it whole: the core keeps nothing of a sign-in.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct OAuthClient {
    authorize_url: String,
    token_url: String,
    id: String,
    #[serde(deserialize_with = "stated")]
    secret: Option<Span>,
    redirect_uri: String,
    scope: String,
    pkce: bool,
}

impl OAuthClient {
    /// Runs `run` with the flow, whose secret is in `bytes`.
    fn with<T>(
        &self,
        bytes: &[u8],
        run: impl FnOnce(&CodeFlow) -> Result<T, Error>,
    ) -> Result<T, Error> {
        let secret = self.secret.map(|span| secret(bytes, span)).transpose()?;
        run(&CodeFlow::new(Client {
            authorize_url: &self.authorize_url,
            token_url: &self.token_url,
            id: &self.id,
            secret: secret.as_ref(),
            redirect_uri: &self.redirect_uri,
            scope: &self.scope,
            uses_pkce: self.pkce,
        })?)
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CheckClient {
    client: OAuthClient,
}

impl CheckClient {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        self.client.with(bytes, |flow| {
            let reply = json!({"callback_path": flow.callback_path()});
            Ok(Message::new(&reply, Vec::new()))
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct StartSignIn {
    client: OAuthClient,
    random: Span,
}

impl StartSignIn {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let attempt = self
            .client
            .with(bytes, |flow| Ok(flow.start(self.random.of(bytes)?)?))?;
        let mut bytes = Vec::new();
        let mut pack = |text: &str| pack(&mut bytes, text.as_bytes());
        let reply = json!({
            "url": pack(&attempt.url),
            "state": pack(attempt.state.expose()),
            "verifier": attempt.verifier.as_ref().map(|verifier| pack(verifier.expose())),
        });
        Ok(Message::new(&reply, bytes))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadCallback {
    client: OAuthClient,
    target: Span,
    state: Span,
}

impl ReadCallback {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let (target, state) = (secret(bytes, self.target)?, secret(bytes, self.state)?);
        let code = self
            .client
            .with(bytes, |flow| Ok(flow.code(target.expose(), &state)?))?;
        let code = code.expose().as_bytes();
        Ok(Message::new(
            &json!({"code": [0, code.len()]}),
            code.to_vec(),
        ))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ExchangeCode {
    client: OAuthClient,
    code: Span,
    #[serde(deserialize_with = "stated")]
    verifier: Option<Span>,
}

impl ExchangeCode {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let code = secret(&request.bytes, self.code)?;
        let verifier = self.verifier.map(|span| secret(&request.bytes, span));
        let verifier = verifier.transpose()?;
        let app = App(op.host().clone());
        let loaded = &mut |loaded| send_loaded(op, &loaded);
        self.client.with(&request.bytes, |flow| {
            let tokens = flow.exchange(&app, &code, verifier.as_ref(), loaded)?;
            Ok(pack_tokens(&tokens))
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RenewWithClient {
    client: OAuthClient,
    refresh_token: Span,
}

impl RenewWithClient {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let token = secret(&request.bytes, self.refresh_token)?;
        let app = App(op.host().clone());
        let loaded = &mut |loaded| send_loaded(op, &loaded);
        self.client.with(&request.bytes, |flow| {
            Ok(pack_tokens(&flow.refresh(&app, &token, loaded)?))
        })
    }
}

// MARK: - The refresher

impl RunsLoads for Refresher {
    fn run_load(&self, op: &Op, load: u64) -> bool {
        self.run(load, &App(op.host().clone()))
    }
}

pub(crate) fn new_refresher() -> Message {
    let handle = new_loads_handle(Arc::new(Refresher::default()));
    Message::new(&json!({"handle": handle}), Vec::new())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct GetToken {
    handle: u64,
    key: String,
    #[serde(deserialize_with = "stated")]
    rejected: Option<Span>,
}

impl GetToken {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let rejected = self.rejected.map(|span| secret(&request.bytes, span));
        let rejected = rejected.transpose()?;
        let app = App(op.host().clone());
        let token = with_loads(self.handle, |refresher: &Refresher| {
            refresher.token(&app, &self.key, rejected.as_ref())
        })??;
        let token = token.expose().as_bytes();
        let reply = json!({"access_token": [0, token.len()]});
        Ok(Message::new(&reply, token.to_vec()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ForgetTokens {
    handle: u64,
    key: String,
}

impl ForgetTokens {
    pub fn run(&self) -> Result<Message, Error> {
        with_loads(self.handle, |refresher: &Refresher| {
            refresher.forget(&self.key)
        })?;
        Ok(Message::new(&json!({}), Vec::new()))
    }
}

// MARK: - The cache

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Account {
    profile: String,
    kind: String,
    host: String,
    #[serde(deserialize_with = "stated")]
    base_path: Option<String>,
    login: String,
}

impl Account {
    fn key(&self) -> Result<AccountKey, Error> {
        Ok(AccountKey::new(
            &self.profile,
            kind_named(&self.kind)?,
            &self.host,
            self.base_path.as_deref(),
            &self.login,
        ))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Repository {
    host: String,
    path: Vec<String>,
}

impl From<Repository> for RepositoryKey {
    fn from(Repository { host, path }: Repository) -> Self {
        Self { host, path }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ForgetLists {
    account: Account,
    repository: Repository,
    lists: Vec<String>,
}

impl ForgetLists {
    pub fn run(self) -> Result<Message, Error> {
        Cache::shared().forget(&self.account.key()?, &self.repository.into(), &self.lists);
        Ok(Message::new(&json!({}), Vec::new()))
    }
}
