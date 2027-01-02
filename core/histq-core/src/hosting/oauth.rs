//! The OAuth authorization code grant (RFC 6749, section 4.1) for code hosts without a device flow: Bitbucket Cloud, and
//! Microsoft Entra for Azure DevOps. The user approves in the browser, which comes back to a port of this computer (RFC
//! 8252, section 7.3). The app opens the browser and listens there; here is what it opens, which callback is the answer,
//! and the requests for tokens.

use std::slice;

use base64::Engine;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use sha2::{Digest, Sha256};

use super::device::{Fields, Tokens, is_success};
use super::http::{
    ApiUrl, Authorization, Body, Field, Loaded, Method, Request, decoded, form_encoded,
    has_dot_part, load, message,
};
use super::{HostText, HostingError, HostingHost, Secret};
use crate::base::hosts;

/// The random bytes of a `state`, and of a PKCE verifier (RFC 7636): 43 characters in base64url.
const RANDOM: usize = 32;

/// An OAuth app on a code host, as `CodeFlow::new` checks it.
#[derive(Clone, Copy)]
pub struct Client<'a> {
    pub authorize_url: &'a str,
    pub token_url: &'a str,
    pub id: &'a str,
    /// A client without one names itself in the form.
    pub secret: Option<&'a Secret>,
    /// As it is registered: `http://127.0.0.1:<port>/<path>` or `http://localhost:<port>`.
    pub redirect_uri: &'a str,
    /// Separated by spaces. Not sent when it is empty.
    pub scope: &'a str,
    pub uses_pkce: bool,
}

/// It holds the secret of the client, so it has no `Debug`.
pub struct CodeFlow<'a> {
    client: Client<'a>,
    authorize_url: ApiUrl,
    token_url: ApiUrl,
    callback_path: &'a str,
    authorization: Option<Authorization>,
}

/// One sign-in.
pub struct Attempt {
    /// What the browser opens. It has the `state` in it.
    pub url: String,
    pub state: Secret,
    /// With PKCE: goes with the code, and only there.
    pub verifier: Option<Secret>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum CodeFlowError {
    Hosting(HostingError),
    /// No client ID, or a blank secret.
    MissingClient,
    /// Not the answer to this sign-in.
    InvalidCallback,
    /// The user refused on the page of the code host.
    AccessDenied,
    /// Any other OAuth error.
    Failed {
        code: HostText,
        description: Option<HostText>,
    },
}

impl From<HostingError> for CodeFlowError {
    fn from(error: HostingError) -> Self {
        Self::Hosting(error)
    }
}

impl<'a> CodeFlow<'a> {
    pub fn new(client: Client<'a>) -> Result<Self, CodeFlowError> {
        let invalid = |url: &str| HostingError::InvalidHost(HostText::new(url, &[]));
        let endpoint = |url: &str| {
            let plain = Some(url).filter(|url| !url.contains(['?', '#']));
            plain.and_then(ApiUrl::parse).ok_or_else(|| invalid(url))
        };
        let (authorize_url, token_url) =
            (endpoint(client.authorize_url)?, endpoint(client.token_url)?);
        let callback_path =
            callback_path(client.redirect_uri).ok_or_else(|| invalid(client.redirect_uri))?;
        let is_blank = |text: &str| text.trim().is_empty();
        if is_blank(client.id)
            || client
                .secret
                .is_some_and(|secret| is_blank(secret.expose()))
        {
            return Err(CodeFlowError::MissingClient);
        }
        Ok(Self {
            client,
            authorize_url,
            token_url,
            callback_path,
            authorization: (client.secret).map(|secret| Authorization::basic(client.id, secret)),
        })
    }

    /// The path of the callback, percent-encoded.
    pub fn callback_path(&self) -> &str {
        self.callback_path
    }

    /// A new sign-in. `random` comes from the secure generator of the system: 32 bytes, and 32 more with PKCE.
    pub fn start(&self, random: &[u8]) -> Result<Attempt, HostingError> {
        let mut parts = random.as_chunks::<RANDOM>().0.iter();
        let mut secret = || {
            let bytes = parts.next();
            let bytes = bytes.ok_or_else(|| HostingError::refused("too few random bytes"))?;
            Ok::<_, HostingError>(Secret::new(URL_SAFE_NO_PAD.encode(bytes)))
        };
        let state = secret()?;
        let verifier = self.client.uses_pkce.then(secret).transpose()?;
        let challenge = verifier
            .as_ref()
            .map(|verifier| URL_SAFE_NO_PAD.encode(Sha256::digest(verifier.expose())));
        let mut query = vec![
            ("client_id", self.client.id),
            ("redirect_uri", self.client.redirect_uri),
            ("response_type", "code"),
            ("state", state.expose()),
        ];
        query.extend(self.scope());
        if let Some(challenge) = &challenge {
            query.extend([
                ("code_challenge", challenge.as_str()),
                ("code_challenge_method", "S256"),
            ]);
        }
        let query = form_encoded(query.into_iter());
        Ok(Attempt {
            url: format!("{}?{query}", self.authorize_url.as_str()),
            state,
            verifier,
        })
    }

    /// The code that the callback brings. `target` is what the browser asked for, `/callback?code=...&state=...`: any
    /// program on this computer and any web page can send one, so without the `state` of this sign-in it is refused.
    pub fn code(&self, target: &str, state: &Secret) -> Result<Secret, CodeFlowError> {
        let invalid = CodeFlowError::InvalidCallback;
        if !is_uri_text(target) {
            return Err(invalid);
        }
        let target = target.split('#').next().unwrap_or("");
        let (path, query) = target.split_once('?').unwrap_or((target, ""));
        if path != self.callback_path {
            return Err(invalid);
        }
        let text = |text| String::from_utf8(decoded(text)).ok();
        let values = |name: &str| {
            let items = query.split('&').filter_map(|item| {
                let (other, value) = match item.split_once('=') {
                    Some((other, value)) => (other, Some(value)),
                    None => (item, None),
                };
                (text(other).as_deref() == Some(name)).then_some(value)
            });
            items.collect::<Vec<_>>()
        };
        // Of two, one could be from someone else.
        if ["state", "error", "code"]
            .iter()
            .any(|name| values(name).len() > 1)
        {
            return Err(invalid);
        }
        let value = |name: &str| match values(name)[..] {
            [value] => text(value?),
            _ => None,
        };
        if state.expose().is_empty() || value("state").as_deref() != Some(state.expose()) {
            return Err(invalid);
        }
        match value("error").as_deref() {
            Some("access_denied") => return Err(CodeFlowError::AccessDenied),
            Some(code) => {
                let shown = |text: &str| HostText::new(text, slice::from_ref(state));
                return Err(CodeFlowError::Failed {
                    code: shown(code),
                    description: value("error_description").as_deref().map(shown),
                });
            }
            None => {}
        }
        let code = value("code").filter(|code| hosts::is_usable_token(code));
        code.map(Secret::new).ok_or(invalid)
    }

    /// Tokens for the code of a callback.
    pub fn exchange(
        &self,
        host: &dyn HostingHost,
        code: &Secret,
        verifier: Option<&Secret>,
        loaded: &mut dyn FnMut(Loaded),
    ) -> Result<Tokens, CodeFlowError> {
        let mut form = vec![
            ("grant_type", Field::Plain("authorization_code")),
            ("code", Field::Secret(code)),
            ("redirect_uri", Field::Plain(self.client.redirect_uri)),
        ];
        form.extend(verifier.map(|verifier| ("code_verifier", Field::Secret(verifier))));
        self.tokens(host, form, loaded, |request, fields| {
            Some(CodeFlowError::Failed {
                code: request.text(fields.error.as_deref()?),
                description: (fields.error_description.as_deref()).map(|text| request.text(text)),
            })
        })
    }

    /// New tokens for `refresh_token`. A grant that the code host refuses is `Unauthorized`, or `Http` with the status 400,
    /// also when it says so in a 200.
    pub fn refresh(
        &self,
        host: &dyn HostingHost,
        refresh_token: &Secret,
        loaded: &mut dyn FnMut(Loaded),
    ) -> Result<Tokens, CodeFlowError> {
        let form = vec![
            ("grant_type", Field::Plain("refresh_token")),
            ("refresh_token", Field::Secret(refresh_token)),
        ];
        self.tokens(host, form, loaded, |_, _| None)
    }

    /// Asks the token endpoint. `failure` makes the error of an answer with an OAuth error, if the grant has one of its own.
    fn tokens<'b>(
        &self,
        host: &dyn HostingHost,
        mut form: Vec<(&str, Field<'b>)>,
        loaded: &mut dyn FnMut(Loaded),
        failure: impl Fn(&Request, &Fields) -> Option<CodeFlowError>,
    ) -> Result<Tokens, CodeFlowError>
    where
        'a: 'b,
    {
        form.extend(
            self.scope()
                .map(|(name, scope)| (name, Field::Plain(scope))),
        );
        if self.authorization.is_none() {
            form.push(("client_id", Field::Plain(self.client.id)));
        }
        let headers = vec![
            ("Accept", "application/json".into()),
            ("User-Agent", "Histq".into()),
        ];
        let url = &self.token_url;
        let request = Request::new(Method::Post, url.clone(), url.clone(), headers)
            .authorized(self.authorization.clone())
            .with_body(Body::form(&form));
        let mut requests = Vec::new();
        let answer = load(host, &mut requests, &request);
        requests.into_iter().for_each(loaded);
        let answer = answer?;

        let object = serde_json::from_slice(&answer.body).ok();
        let fields = object.and_then(|object| Fields::of_tokens(&object));
        // The texts that an error may come from, as the code host sent them.
        let said = |fields: &Fields| {
            [&fields.error, &fields.error_description]
                .map(|text| text.clone().unwrap_or_default())
                .join("\n")
        };
        if !is_success(&answer) {
            let refusal = fields
                .as_ref()
                .and_then(|fields| Some((failure(&request, fields)?, said(fields))));
            return Err(match refusal {
                Some((error, said)) => self.unless_it_has_the_secret(error, 400, &said),
                None => self.unless_it_has_the_secret(
                    request.failure(&answer).into(),
                    answer.status,
                    &message(&answer.body),
                ),
            });
        }
        let fields =
            fields.ok_or_else(|| HostingError::refused("unexpected JSON for the token"))?;
        match &fields.error {
            Some(code) if fields.access_token.is_none() => {
                let refused = || {
                    let message = request.text(code);
                    HostingError::Http {
                        status: 400,
                        message,
                    }
                    .into()
                };
                let error = failure(&request, &fields).unwrap_or_else(refused);
                Err(self.unless_it_has_the_secret(error, 400, &said(&fields)))
            }
            _ => Ok(fields.tokens()?),
        }
    }

    /// `error`, which came from `said`. When the code host repeated the secret of the client there, only `status` is left.
    fn unless_it_has_the_secret(
        &self,
        error: CodeFlowError,
        status: u16,
        said: &str,
    ) -> CodeFlowError {
        let has_text = match &error {
            CodeFlowError::Hosting(error) => error.text().is_some(),
            _ => true,
        };
        let has_secret = (self.authorization.as_ref()).is_some_and(|value| value.is_in(said));
        if !has_text || !has_secret {
            return error;
        }
        let message = HostText::new("", &[]);
        HostingError::Http { status, message }.into()
    }

    fn scope(&self) -> Option<(&'static str, &'a str)> {
        let scope = self.client.scope;
        (!scope.is_empty()).then_some(("scope", scope))
    }
}

/// The path of a redirect URI that leads to this computer: with one for the address, without one for the name, as the code
/// hosts register them.
fn callback_path(uri: &str) -> Option<&str> {
    let rest = uri.strip_prefix("http://")?;
    let (host, rest) = rest.split_once(':')?;
    let (port, path) = rest.split_at(rest.find('/').unwrap_or(rest.len()));
    let is_number = (1..=5).contains(&port.len()) && port.bytes().all(|byte| byte.is_ascii_digit());
    let is_port = is_number && port.parse::<u16>().is_ok();
    match (host, path) {
        ("localhost", "") if is_port => Some("/"),
        ("127.0.0.1", path) if is_port && is_uri_text(path) => {
            let is_plain = !path.contains(['?', '#']) && !path.split('/').any(has_dot_part);
            is_plain.then_some(path)
        }
        _ => None,
    }
}

/// Whether `text` begins with a path, not with a host, and has only what a URI may have (RFC 3986).
fn is_uri_text(text: &str) -> bool {
    let is_kept =
        |byte: u8| byte.is_ascii_alphanumeric() || b"-._~:/?#@!$&'()*+,;=%".contains(&byte);
    let is_escape = |rest: &str| {
        let digits = rest.as_bytes().get(..2);
        digits.is_some_and(|digits| digits.iter().all(u8::is_ascii_hexdigit))
    };
    text.starts_with('/')
        && !text.starts_with("//")
        && text.bytes().all(is_kept)
        && text.split('%').skip(1).all(is_escape)
}
