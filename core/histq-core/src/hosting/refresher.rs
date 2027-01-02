//! Hands out the access tokens of OAuth sign-ins and renews them. A refresh token works once: two renewals with the same
//! one, or a new one that is not saved, sign the user out. So:
//! - all callers of an account wait for the same renewal. None of them can stop it: it is an op of its own.
//! - The store is read right before a renewal, as another process may have renewed the tokens. The new ones are saved before
//!   anyone gets them.
//! - After a refused renewal the store is read once more, for tokens that were saved meanwhile. Without any the account has
//!   to be connected again, and the refused ones are not sent a second time.
//! - `forget` stops a renewal at its next step: the old sign-in must not come back, nor replace a new one.

use std::collections::HashMap;
use std::sync::Mutex;

use super::device::Tokens;
use super::{HostingError, HostingHost, Kind, NativeError, Secret, SharedLoads};
use crate::process::lock;

/// An access token that expires sooner is renewed first, in milliseconds.
const MARGIN: i64 = 60_000;

/// What the store of the app has for an account. It holds tokens, so it has no `Debug`.
#[derive(Clone)]
pub struct TokenPair {
    pub access: Secret,
    pub refresh: Option<Secret>,
    /// In milliseconds since 1970. `None` when the code host did not say.
    pub expires_at: Option<i64>,
}

impl TokenPair {
    fn is(&self, other: &Self) -> bool {
        let parts = |pair: &Self| {
            let refresh = pair.refresh.as_ref().map(|token| token.expose().to_owned());
            (pair.access.expose().to_owned(), refresh, pair.expires_at)
        };
        parts(self) == parts(other)
    }

    fn is_rejected(&self, rejected: Option<&Secret>) -> bool {
        rejected.is_some_and(|token| token.expose() == self.access.expose())
    }

    fn is_fresh(&self, host: &dyn RefresherHost) -> Result<bool, HostingError> {
        let Some(expires_at) = self.expires_at else {
            return Ok(true);
        };
        Ok(expires_at.saturating_sub(host.now()?) > MARGIN)
    }
}

/// What the refresher asks of the app, for the account `key`.
pub trait RefresherHost: HostingHost {
    /// In milliseconds since 1970.
    fn now(&self) -> Result<i64, HostingError>;

    /// Never from a cache: another process may have renewed the tokens.
    fn store_read(&self, key: &str) -> Result<Option<TokenPair>, HostingError>;

    fn store_write(&self, key: &str, pair: &TokenPair) -> Result<(), HostingError>;

    /// Asks the code host for new tokens. `Unauthorized`, or `Http` with the status 400, says that it refused the refresh
    /// token.
    fn renew(&self, key: &str, refresh_token: &Secret) -> Result<Tokens, HostingError>;
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum RefresherError {
    /// There are no tokens, no refresh token for an access token that is of no use, or the code host refused it.
    ReconnectNeeded,
    /// Offline, a timeout, a 5xx: the stored tokens are as they were.
    RenewalFailed(HostingError),
    /// The store could not be read, or the new tokens not be saved. Then nobody got them.
    StoreFailed,
    /// By the caller, or by `forget`.
    Cancelled,
}

impl From<HostingError> for RefresherError {
    fn from(error: HostingError) -> Self {
        match error {
            HostingError::Cancelled => Self::Cancelled,
            error => Self::RenewalFailed(error),
        }
    }
}

#[derive(Default)]
pub struct Refresher {
    renewals: SharedLoads<Result<Secret, RefresherError>, Renewal>,
    /// Never locked while the host is asked. Inside the lock of `renewals`, never the other way round.
    accounts: Mutex<HashMap<String, Account>>,
}

#[derive(Default)]
struct Account {
    /// What was handed out last.
    last: Option<TokenPair>,
    /// What the store has while the account needs to be connected again.
    marked: Option<TokenPair>,
    /// How often the account was forgotten.
    generation: u64,
}

/// What the op of a renewal needs. It holds tokens, so it has no `Debug`.
struct Renewal {
    key: String,
    rejected: Option<Secret>,
    /// The one of the account when the renewal was registered.
    generation: u64,
}

impl Refresher {
    /// The access token of the account `key`. `rejected` is the one that the code host has just refused, which the caller
    /// never gets again: when it was replaced meanwhile, the new one comes without a renewal.
    pub fn token(
        &self,
        host: &dyn RefresherHost,
        key: &str,
        rejected: Option<&Secret>,
    ) -> Result<Secret, RefresherError> {
        let is_rejected =
            |token: &Secret| rejected.is_some_and(|other| other.expose() == token.expose());
        let cancel = host.cancel_token();
        loop {
            // A renewal that found the refused token still fresh is not the one this caller needs.
            if let Some(result) = self.renewals.join_running(key, cancel) {
                let token = result??;
                if is_rejected(&token) {
                    continue;
                }
                return Ok(token);
            }
            let (last, generation) = self.last(key);
            if let Some(pair) = last.filter(|pair| !pair.is_rejected(rejected))
                && pair.is_fresh(host)?
            {
                // The app may have forgotten the account while it was asked for the time.
                if self.generation(key) != generation {
                    continue;
                }
                return Ok(pair.access);
            }
            let mut is_new = false;
            let renewal = || {
                is_new = true;
                Renewal {
                    key: key.into(),
                    rejected: rejected.cloned(),
                    generation: self.generation(key),
                }
            };
            let token =
                (self.renewals).join(key, cancel, renewal, |load| host.start_load(load))??;
            if is_new || !is_rejected(&token) {
                return Ok(token);
            }
        }
    }

    /// What the op of a renewal does (`SharedLoads::run`).
    pub fn run(&self, load: u64, host: &dyn RefresherHost) -> bool {
        let renew = |renewal: Renewal| Ok(renewal.run(self, host));
        self.renewals.run(load, renew)
    }

    /// After a disconnect, and around the save of a new sign-in. A renewal that runs sends, saves and hands out nothing any
    /// more.
    pub fn forget(&self, key: &str) {
        self.renewals.forget(key, || {
            let accounts = &mut *lock(&self.accounts);
            let account = accounts.entry(key.into()).or_default();
            *account = Account {
                generation: account.generation + 1,
                ..Account::default()
            };
        });
    }

    /// What was handed out last and can be again, with the generation that it is of.
    fn last(&self, key: &str) -> (Option<TokenPair>, u64) {
        let accounts = lock(&self.accounts);
        accounts.get(key).map_or((None, 0), |account| {
            let last = account.last.clone().filter(|_| account.marked.is_none());
            (last, account.generation)
        })
    }

    fn generation(&self, key: &str) -> u64 {
        let accounts = lock(&self.accounts);
        accounts.get(key).map_or(0, |account| account.generation)
    }
}

/// Whether the code host refused the refresh token.
fn is_refusal(error: &HostingError) -> bool {
    let status = match error {
        HostingError::Http { status, .. } => Some(*status),
        HostingError::Native(NativeError { status, .. }) => *status,
        _ => None,
    };
    match error.kind() {
        Some(Kind::Unauthorized) => true,
        Some(Kind::Http) => status == Some(400),
        _ => false,
    }
}

/// Why no new tokens were saved.
enum Failure {
    Refused,
    Other(RefresherError),
}

impl From<RefresherError> for Failure {
    fn from(error: RefresherError) -> Self {
        Self::Other(error)
    }
}

impl Renewal {
    fn run(
        &self,
        refresher: &Refresher,
        host: &dyn RefresherHost,
    ) -> Result<Secret, RefresherError> {
        let stored = self.read(refresher, host)?;
        self.change(refresher, |account| match &account.marked {
            Some(marked) if marked.is(&stored) => Err(RefresherError::ReconnectNeeded),
            _ => {
                account.marked = None;
                Ok(())
            }
        })??;
        if let Some(token) = self.take(refresher, host, &stored)? {
            return Ok(token);
        }
        let refused = match self.renew(refresher, host, &stored) {
            Err(Failure::Refused) => stored,
            Err(Failure::Other(error)) => return Err(error),
            Ok(token) => return Ok(token),
        };

        let stored = self.read(refresher, host)?;
        // Another process renewed them: its access token is used, not replaced once more.
        if let Some(token) = self.take(refresher, host, &stored)? {
            return Ok(token);
        }
        if stored.refresh.is_some() && !has_same_refresh_token(&stored, &refused) {
            match self.renew(refresher, host, &stored) {
                Err(Failure::Refused) => {
                    let now_stored = self.read(refresher, host)?;
                    return self.give_up(refresher, now_stored, &stored);
                }
                Err(Failure::Other(error)) => return Err(error),
                Ok(token) => return Ok(token),
            }
        }
        self.give_up(refresher, stored, &refused)
    }

    /// Changes what the refresher knows of the account, unless it was forgotten since the renewal was registered.
    fn change<T>(
        &self,
        refresher: &Refresher,
        change: impl FnOnce(&mut Account) -> T,
    ) -> Result<T, RefresherError> {
        let accounts = &mut *lock(&refresher.accounts);
        let account = accounts.entry(self.key.clone()).or_default();
        if account.generation != self.generation {
            return Err(RefresherError::Cancelled);
        }
        Ok(change(account))
    }

    fn check(&self, refresher: &Refresher) -> Result<(), RefresherError> {
        self.change(refresher, |_| ())
    }

    fn read(
        &self,
        refresher: &Refresher,
        host: &dyn RefresherHost,
    ) -> Result<TokenPair, RefresherError> {
        self.check(refresher)?;
        let pair = host.store_read(&self.key);
        self.check(refresher)?;
        pair.map_err(|_| RefresherError::StoreFailed)?
            .ok_or(RefresherError::ReconnectNeeded)
    }

    /// The access token of `stored`, when it can still be used.
    fn take(
        &self,
        refresher: &Refresher,
        host: &dyn RefresherHost,
        stored: &TokenPair,
    ) -> Result<Option<Secret>, RefresherError> {
        if stored.is_rejected(self.rejected.as_ref()) || !stored.is_fresh(host)? {
            return Ok(None);
        }
        self.change(refresher, |account| account.last = Some(stored.clone()))?;
        Ok(Some(stored.access.clone()))
    }

    /// Gets new tokens with the refresh token of `stored`, and saves them before it returns the access token.
    fn renew(
        &self,
        refresher: &Refresher,
        host: &dyn RefresherHost,
        stored: &TokenPair,
    ) -> Result<Secret, Failure> {
        let Some(refresh_token) = &stored.refresh else {
            return Err(RefresherError::ReconnectNeeded.into());
        };
        // Before the request: behind it, whatever fails before the save would lose the new tokens.
        let now = host.now().map_err(RefresherError::from)?;
        self.check(refresher)?;
        let tokens = host.renew(&self.key, refresh_token).map_err(|error| {
            if is_refusal(&error) {
                Failure::Refused
            } else {
                RefresherError::RenewalFailed(error).into()
            }
        })?;
        self.check(refresher)?;
        let is_rotated =
            (tokens.refresh.as_ref()).is_some_and(|token| token.expose() != refresh_token.expose());
        let pair = TokenPair {
            access: tokens.access,
            // RFC 6749, section 6: without a new one the old one stays valid.
            refresh: tokens.refresh.or_else(|| Some(refresh_token.clone())),
            expires_at: (tokens.expires_in)
                .map(|seconds| now.saturating_add(i64::from(seconds) * 1000)),
        };
        let saved = host.store_write(&self.key, &pair);
        self.change(refresher, |account| match saved {
            Ok(()) => {
                let token = pair.access.clone();
                account.last = Some(pair);
                Ok(token)
            }
            Err(_) => {
                account.last = None;
                if is_rotated {
                    // The stored one is used up, and the one behind it is lost.
                    account.marked = Some(stored.clone());
                }
                Err(RefresherError::StoreFailed.into())
            }
        })?
    }

    /// The code host refused the refresh token of `refused`. `stored` may have a newer one by now, of a new sign-in.
    fn give_up(
        &self,
        refresher: &Refresher,
        stored: TokenPair,
        refused: &TokenPair,
    ) -> Result<Secret, RefresherError> {
        self.change(refresher, |account| {
            account.last = None;
            if has_same_refresh_token(&stored, refused) {
                account.marked = Some(stored);
            }
        })?;
        Err(RefresherError::ReconnectNeeded)
    }
}

fn has_same_refresh_token(one: &TokenPair, other: &TokenPair) -> bool {
    let token = |pair: &TokenPair| pair.refresh.as_ref().map(|token| token.expose().to_owned());
    token(one) == token(other)
}
