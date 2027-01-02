//! The OAuth device flow (RFC 8628) of GitHub and GitLab: a code that the user types on the page of the code host, then
//! polls until the user has approved. And the renewal of a token, which uses the same address.

use serde_json::{Map, Value};

use super::http::{Answer, ApiUrl, Body, Field, Loaded, Method, Plus, Request, load};
use super::{HostText, HostingError, HostingHost, Secret};
use crate::base::hosts::{self, HostingKind};

const DEVICE_GRANT: &str = "urn:ietf:params:oauth:grant-type:device_code";
/// Seconds between two polls, and seconds that a flow polls, whatever the code host says.
const MAX_INTERVAL: i32 = 60;
const MAX_LIFE: i32 = 1800;
/// The longest device code or token that is taken, in bytes: it is looked for in each text that an error shows.
const MAX_SECRET: usize = 64 * 1024;

/// What the user does with a code.
pub struct DeviceCode {
    /// For the polls. The user never sees it.
    pub code: Secret,
    pub user_code: String,
    pub verification_uri: String,
    /// With the user code filled in, when the code host sends it.
    pub verification_uri_complete: Option<String>,
    /// In seconds.
    pub expires_in: i32,
    /// Seconds to wait between polls.
    pub interval: i32,
}

pub struct Tokens {
    pub access: Secret,
    pub refresh: Option<Secret>,
    /// In seconds.
    pub expires_in: Option<i32>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum DeviceError {
    Hosting(HostingError),
    /// The user did not enter the code in time.
    Expired,
    /// The user refused on the page of the code host.
    AccessDenied,
    /// Any other OAuth error.
    Failed {
        code: HostText,
        description: Option<HostText>,
    },
}

impl From<HostingError> for DeviceError {
    fn from(error: HostingError) -> Self {
        Self::Hosting(error)
    }
}

/// The endpoints of one OAuth app on one code host. `loaded` gets each request as it ends, since the polls take minutes.
pub struct DeviceFlow {
    is_github: bool,
    client_id: String,
    code_url: ApiUrl,
    token_url: ApiUrl,
    /// Where a redirect may lead: on GitHub the whole host, else only the OAuth endpoints.
    scope: ApiUrl,
}

impl DeviceFlow {
    /// `base_path` are the segments of GitLab's relative URL root. Any kind but GitHub is taken for GitLab.
    pub fn new(
        kind: HostingKind,
        host: &str,
        base_path: &[&str],
        client_id: &str,
    ) -> Result<Self, HostingError> {
        let root = hosts::validated_host(host)
            .and_then(|host| ApiUrl::parse(&format!("https://{host}/")))
            .ok_or_else(|| HostingError::InvalidHost(HostText::new(host, &[])))?;
        let is_github = kind == HostingKind::GitHub;
        let join = |base: &ApiUrl, path: &[&str]| base.join(path, &[], Plus::Encoded);
        let (code_url, token_url, scope) = if is_github {
            let login = join(&root, &["login"])?;
            let token_url = join(&login, &["oauth", "access_token"])?;
            (join(&login, &["device", "code"])?, token_url, root)
        } else {
            let oauth = join(&join(&root, base_path)?, &["oauth"])?;
            let token_url = join(&oauth, &["token"])?;
            (join(&oauth, &["authorize_device"])?, token_url, oauth)
        };
        Ok(Self {
            is_github,
            client_id: client_id.into(),
            code_url,
            token_url,
            scope,
        })
    }

    pub fn start(
        &self,
        host: &dyn HostingHost,
        scopes: &[&str],
        loaded: &mut dyn FnMut(Loaded),
    ) -> Result<DeviceCode, DeviceError> {
        let scopes = scopes.join(" ");
        let (request, answer) = self.post(
            host,
            &self.code_url,
            &[("scope", Field::Plain(&scopes))],
            loaded,
        )?;
        if !is_success(&answer) {
            return Err(self.refusal(&request, &answer));
        }
        if let Some(error) = Fields::read(&answer.body).and_then(|fields| fields.failure(&request))
        {
            return Err(error);
        }
        let code = device_code(&answer.body);
        code.ok_or_else(|| HostingError::refused("unexpected JSON for DeviceCode").into())
    }

    /// Polls until the user has approved.
    pub fn wait(
        &self,
        host: &dyn HostingHost,
        code: &Secret,
        expires_in: i32,
        interval: i32,
        loaded: &mut dyn FnMut(Loaded),
    ) -> Result<Tokens, DeviceError> {
        let form = [
            ("device_code", Field::Secret(code)),
            ("grant_type", Field::Plain(DEVICE_GRANT)),
        ];
        let mut interval = interval.clamp(1, MAX_INTERVAL);
        let mut waited = 0;
        while waited < expires_in.min(MAX_LIFE) {
            host.wait(interval as u64 * 1000)?;
            waited += interval;
            let (request, answer) = self.post(host, &self.token_url, &form, loaded)?;
            // GitLab answers a poll with a 400 while the user has not approved.
            let is_state = || {
                !self.is_github
                    && answer.status != 404
                    && Fields::read(&answer.body).is_some_and(|fields| fields.error.is_some())
            };
            if !is_success(&answer) && !is_state() {
                return Err(self.refusal(&request, &answer));
            }
            let fields = Fields::expected(&answer.body)?;
            if fields.access_token.is_some() {
                return Ok(fields.tokens()?);
            }
            match fields.error.as_deref() {
                Some("authorization_pending") => {}
                Some("slow_down") => {
                    let asked = fields.interval.unwrap_or(0);
                    interval = (interval + 5).max(asked).min(MAX_INTERVAL);
                }
                Some("expired_token") => return Err(DeviceError::Expired),
                Some("access_denied") => return Err(DeviceError::AccessDenied),
                _ => {
                    let failure = fields.failure(&request);
                    return Err(failure.unwrap_or_else(|| no_tokens().into()));
                }
            }
        }
        Err(DeviceError::Expired)
    }

    /// New tokens for `refresh_token`. A grant that the code host refuses is `Unauthorized`, or `Http` with the status 400,
    /// also when it says so in a 200.
    pub fn refresh(
        &self,
        host: &dyn HostingHost,
        refresh_token: &Secret,
        loaded: &mut dyn FnMut(Loaded),
    ) -> Result<Tokens, DeviceError> {
        let form = [
            ("grant_type", Field::Plain("refresh_token")),
            ("refresh_token", Field::Secret(refresh_token)),
        ];
        let (request, answer) = self.post(host, &self.token_url, &form, loaded)?;
        if !is_success(&answer) {
            return Err(request.failure(&answer).into());
        }
        let fields = Fields::expected(&answer.body)?;
        match &fields.error {
            Some(code) if fields.access_token.is_none() => Err(HostingError::Http {
                status: 400,
                message: request.text(code),
            }
            .into()),
            _ => Ok(fields.tokens()?),
        }
    }

    fn post(
        &self,
        host: &dyn HostingHost,
        url: &ApiUrl,
        fields: &[(&str, Field)],
        loaded: &mut dyn FnMut(Loaded),
    ) -> Result<(Request, Answer), HostingError> {
        let headers = vec![
            ("Accept", "application/json".into()),
            ("User-Agent", "Histq".into()),
        ];
        let form = [&[("client_id", Field::Plain(&self.client_id))], fields].concat();
        let request = Request::new(Method::Post, url.clone(), self.scope.clone(), headers)
            .with_body(Body::form(&form));
        let mut requests = Vec::new();
        let answer = load(host, &mut requests, &request);
        requests.into_iter().for_each(loaded);
        Ok((request, answer?))
    }

    /// The error that an answer with a status other than 2xx is.
    fn refusal(&self, request: &Request, answer: &Answer) -> DeviceError {
        // A GitLab without the device flow may still put an OAuth error into its 404.
        let is_missing = !self.is_github && answer.status == 404;
        let failure = Fields::read(&answer.body)
            .filter(|_| !is_missing)
            .and_then(|fields| fields.failure(request));
        failure.unwrap_or_else(|| request.failure(answer).into())
    }
}

pub(super) fn is_success(answer: &Answer) -> bool {
    (200..300).contains(&answer.status)
}

fn no_tokens() -> HostingError {
    HostingError::refused("neither a token nor an error")
}

// MARK: - JSON

/// What the token endpoint answers: tokens or an OAuth error. It holds tokens, so it has no `Debug`.
pub(super) struct Fields {
    pub access_token: Option<String>,
    refresh_token: Option<String>,
    expires_in: Option<i32>,
    pub error: Option<String>,
    pub error_description: Option<String>,
    interval: Option<i32>,
}

impl Fields {
    /// `None` when a field has another type.
    fn read(body: &[u8]) -> Option<Self> {
        let fields: Map<String, Value> = serde_json::from_slice(body).ok()?;
        Some(Self {
            interval: number(&fields, "interval")?,
            ..Self::of_tokens(&fields)?
        })
    }

    /// Without the `interval`, which only a device flow has.
    pub fn of_tokens(fields: &Map<String, Value>) -> Option<Self> {
        Some(Self {
            access_token: text(fields, "access_token")?,
            refresh_token: text(fields, "refresh_token")?,
            expires_in: number(fields, "expires_in")?,
            error: text(fields, "error")?,
            error_description: text(fields, "error_description")?,
            interval: None,
        })
    }

    fn expected(body: &[u8]) -> Result<Self, HostingError> {
        Self::read(body).ok_or_else(|| HostingError::refused("unexpected JSON for Answer"))
    }

    /// The OAuth error, when it is one.
    fn failure(&self, request: &Request) -> Option<DeviceError> {
        Some(DeviceError::Failed {
            code: request.text(self.error.as_ref()?),
            description: (self.error_description.as_ref()).map(|text| request.text(text)),
        })
    }

    pub fn tokens(self) -> Result<Tokens, HostingError> {
        let access = self.access_token.ok_or_else(no_tokens)?;
        let refresh = self.refresh_token.as_deref();
        let is_usable = |token: &str| token.len() <= MAX_SECRET && hosts::is_usable_token(token);
        if !is_usable(&access) || !refresh.is_none_or(is_usable) {
            return Err(HostingError::refused("an unusable token"));
        }
        Ok(Tokens {
            access: Secret::new(access),
            refresh: self.refresh_token.map(Secret::new),
            expires_in: self.expires_in,
        })
    }
}

fn device_code(body: &[u8]) -> Option<DeviceCode> {
    let fields: Map<String, Value> = serde_json::from_slice(body).ok()?;
    let code = text(&fields, "device_code")??;
    if code.len() > MAX_SECRET {
        return None;
    }
    Some(DeviceCode {
        code: Secret::new(code),
        user_code: text(&fields, "user_code")??,
        verification_uri: text(&fields, "verification_uri")??,
        verification_uri_complete: text(&fields, "verification_uri_complete")?,
        expires_in: number(&fields, "expires_in")??,
        interval: number(&fields, "interval")??,
    })
}

/// `Some(None)` for a field that is null or left out, `None` for one of another type.
fn text(fields: &Map<String, Value>, name: &str) -> Option<Option<String>> {
    match fields.get(name) {
        None | Some(Value::Null) => Some(None),
        Some(Value::String(text)) => Some(Some(text.clone())),
        Some(_) => None,
    }
}

/// The same for a whole number, also one written as `1.0` or `1e2`. One over 32 bits becomes the largest.
fn number(fields: &Map<String, Value>, name: &str) -> Option<Option<i32>> {
    match fields.get(name) {
        None | Some(Value::Null) => Some(None),
        Some(Value::Number(number)) => {
            let number = number.as_f64()?;
            (number.fract() == 0.0).then_some(Some(number as i32))
        }
        Some(_) => None,
    }
}
