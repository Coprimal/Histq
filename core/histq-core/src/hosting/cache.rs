//! What the code hosts answered, for each account and only in memory: the answers to GETs that came with an `ETag`, which
//! are asked for again with `If-None-Match`, and the lists of a whole repository (labels, users) for five minutes. One
//! cache for the process, as the apps make a new client on each connect.

use std::any::Any;
use std::collections::HashMap;
use std::sync::{Arc, LazyLock, Mutex};
use std::time::{Duration, SystemTime};

use super::http::{self, Answer, Loaded, Request};
use super::{HostingError, HostingHost};
use crate::base::hosts::HostingKind;
use crate::process::lock;

/// The bytes of all bodies. Above it those go that were not used for the longest time.
const MAX_BYTES: usize = 32 << 20;
/// A larger body is not kept.
const MAX_BODY: usize = 4 << 20;
/// What a list reads of an answer besides its body.
const PAGING_HEADERS: [&str; 3] = ["Link", "X-Total-Pages", "X-Next-Page"];
const LIST_LIFETIME: Duration = Duration::from_secs(300);
const MAX_LISTS: usize = 256;

/// The account that a client reads as. Nothing in it comes from a token, so that a renewed one finds the same answers.
#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct AccountKey {
    profile: String,
    kind: &'static str,
    host: String,
    base_path: Option<String>,
    login: String,
}

impl AccountKey {
    pub fn new(
        profile: &str,
        kind: HostingKind,
        host: &str,
        base_path: Option<&str>,
        login: &str,
    ) -> Self {
        Self {
            profile: profile.into(),
            kind: kind.raw_name(),
            host: host.to_lowercase(),
            base_path: base_path.map(Into::into),
            login: login.into(),
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Hash)]
pub struct RepositoryKey {
    pub host: String,
    pub path: Vec<String>,
}

pub struct Cache {
    now: fn() -> SystemTime,
    state: Mutex<State>,
}

#[derive(Default)]
struct State {
    answers: HashMap<AnswerKey, Stored>,
    /// Of the bodies in `answers`.
    bytes: usize,
    /// Counts the uses of `answers`.
    uses: u64,
    lists: HashMap<ListKey, List>,
    /// Counts the calls of `forget`.
    drops: u64,
}

#[derive(Clone, PartialEq, Eq, Hash)]
struct AnswerKey {
    account: AccountKey,
    url: String,
    accept: Option<String>,
}

struct Stored {
    etag: String,
    /// As a later 304 gives it back: a 200 with the paging headers.
    answer: Arc<Answer>,
    used: u64,
}

#[derive(Clone, PartialEq, Eq, Hash)]
struct ListKey {
    account: AccountKey,
    repository: RepositoryKey,
    name: String,
}

impl ListKey {
    fn new(account: &AccountKey, repository: &RepositoryKey, name: &str) -> Self {
        Self {
            account: account.clone(),
            repository: repository.clone(),
            name: name.into(),
        }
    }
}

struct List {
    value: Box<dyn Any + Send>,
    read: SystemTime,
}

impl List {
    /// The time of day also counts while the computer sleeps. One that was set back ends the list too.
    fn is_fresh(&self, now: SystemTime) -> bool {
        let age = now.duration_since(self.read);
        age.is_ok_and(|age| age < LIST_LIFETIME)
    }
}

impl Cache {
    /// `now` is the clock of the lists.
    pub fn new(now: fn() -> SystemTime) -> Self {
        Self {
            now,
            state: Mutex::default(),
        }
    }

    /// The one of the process.
    pub fn shared() -> &'static Self {
        static SHARED: LazyLock<Cache> = LazyLock::new(|| Cache::new(SystemTime::now));
        &SHARED
    }

    /// `http::load`, through the answers that `account` got before. Without an account nothing is kept.
    pub fn load(
        &self,
        account: Option<&AccountKey>,
        host: &dyn HostingHost,
        loaded: &mut Vec<Loaded>,
        request: &Request,
    ) -> Result<Answer, HostingError> {
        let (Some(account), Some((url, accept))) = (account, request.read()) else {
            return http::load(host, loaded, request);
        };
        let key = AnswerKey {
            account: account.clone(),
            url: url.as_str().into(),
            accept: accept.map(Into::into),
        };
        let Some((etag, stored)) = self.stored(&key) else {
            let answer = http::load(host, loaded, request)?;
            self.keep(key, &answer);
            return Ok(answer);
        };
        let answer = http::load(host, loaded, &request.unless(&etag))?;
        if answer.status == 304 {
            return Ok((*stored).clone());
        }
        self.keep(key, &answer);
        Ok(answer)
    }

    fn stored(&self, key: &AnswerKey) -> Option<(String, Arc<Answer>)> {
        let state = &mut *lock(&self.state);
        let stored = state.answers.get_mut(key)?;
        state.uses += 1;
        stored.used = state.uses;
        Some((stored.etag.clone(), stored.answer.clone()))
    }

    fn keep(&self, key: AnswerKey, answer: &Answer) {
        let Some(etag) = answer.header("ETag") else {
            return;
        };
        if answer.status != 200 || answer.body.len() > MAX_BODY {
            return;
        }
        let headers = PAGING_HEADERS
            .iter()
            .filter_map(|name| Some(((*name).into(), answer.header(name)?)));
        let answer = Arc::new(Answer {
            status: 200,
            headers: headers.collect(),
            redirect: None,
            body: answer.body.clone(),
        });
        let state = &mut *lock(&self.state);
        state.uses += 1;
        state.bytes += answer.body.len();
        let used = state.uses;
        let before = state.answers.insert(key, Stored { etag, answer, used });
        state.bytes -= before.map_or(0, |before| before.answer.body.len());
        while state.bytes > MAX_BYTES {
            let oldest = state.answers.iter().min_by_key(|(_, stored)| stored.used);
            let Some(oldest) = oldest.map(|(key, _)| key.clone()) else {
                break;
            };
            let gone = state.answers.remove(&oldest);
            state.bytes -= gone.map_or(0, |gone| gone.answer.body.len());
        }
    }

    /// The list `name` of a repository as `account` read it in the last five minutes, else what `read` gives. That is kept,
    /// unless `forget` was called meanwhile: then it may be the list before the write.
    pub fn list<T: Clone + Send + 'static>(
        &self,
        account: Option<&AccountKey>,
        repository: &RepositoryKey,
        name: &str,
        read: impl FnOnce() -> Result<T, HostingError>,
    ) -> Result<T, HostingError> {
        let Some(account) = account else {
            return read();
        };
        let key = ListKey::new(account, repository, name);
        let now = (self.now)();
        let (kept, drops) = {
            let state = lock(&self.state);
            let list = state.lists.get(&key).filter(|list| list.is_fresh(now));
            let value = list.and_then(|list| list.value.downcast_ref::<T>());
            (value.cloned(), state.drops)
        };
        if let Some(value) = kept {
            return Ok(value);
        }
        let value = read()?;
        let now = (self.now)();
        let list = List {
            value: Box::new(value.clone()),
            read: now,
        };
        let state = &mut *lock(&self.state);
        if state.drops == drops {
            state.lists.insert(key, list);
        }
        if state.lists.len() > MAX_LISTS {
            state.lists.retain(|_, list| list.is_fresh(now));
        }
        while state.lists.len() > MAX_LISTS {
            let oldest = state.lists.iter().min_by_key(|(_, list)| list.read);
            let Some(oldest) = oldest.map(|(key, _)| key.clone()) else {
                break;
            };
            state.lists.remove(&oldest);
        }
        Ok(value)
    }

    /// After a write that changes the lists `names` of a repository.
    pub fn forget(&self, account: &AccountKey, repository: &RepositoryKey, names: &[String]) {
        let state = &mut *lock(&self.state);
        state.drops += 1;
        for name in names {
            (state.lists).remove(&ListKey::new(account, repository, name));
        }
    }
}
