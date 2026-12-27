//! The calls on the commit search. The header has their messages.

use std::sync::{Arc, PoisonError, RwLock};

use histq_core::commit_search::CommitSearch;
use histq_core::process::CancelToken;
use serde::{Deserialize, Serialize};

use crate::log::{NewHandle, packed, store};
use crate::process::no_handle;
use crate::text::{Reader, Rules, Text, bad_bytes};
use crate::{Error, Message, from_handle, new_handle};

/// Finds run at the same time, and an add waits for them.
type Search = RwLock<CommitSearch>;

fn search(handle: u64) -> Result<Arc<Search>, Error> {
    from_handle(handle).ok_or_else(no_handle)
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct NewSearch {
    rules: Rules,
    limit: Option<usize>,
}

impl NewSearch {
    pub fn run(&self) -> Message {
        let search = CommitSearch::new(self.rules.into(), self.limit);
        let handle = new_handle(Search::new(search));
        Message::new(&NewHandle { handle }, Vec::new())
    }
}

#[derive(Serialize)]
struct Added {
    len: usize,
    truncated: bool,
}

fn add_with(handle: u64, add: impl FnOnce(&mut CommitSearch)) -> Result<Message, Error> {
    let search = search(handle)?;
    let mut search = search.write().unwrap_or_else(PoisonError::into_inner);
    add(&mut search);
    let added = Added {
        len: search.len(),
        truncated: search.is_truncated(),
    };
    Ok(Message::new(&added, Vec::new()))
}

/// `COMMIT_TEXTS`: the hash, subject and body of each commit.
fn read_commits(bytes: &[u8]) -> Result<Vec<[&str; 3]>, Error> {
    let mut bytes = Reader(bytes);
    let count = bytes.number()?;
    let commits = (0..count).map(|_| Ok([bytes.text()?, bytes.text()?, bytes.text()?]));
    let commits = commits.collect::<Result<_, Error>>()?;
    if !bytes.0.is_empty() {
        return Err(bad_bytes());
    }
    Ok(commits)
}

pub(crate) fn add(handle: u64, bytes: &[u8]) -> Result<Message, Error> {
    // Before the search changes.
    let commits = read_commits(bytes)?;
    add_with(handle, |search| {
        commits
            .iter()
            .all(|[hash, subject, body]| search.add(hash, subject, body));
    })
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct AddLog {
    handle: u64,
    log: u64,
}

impl AddLog {
    /// `cancel` is that of the op; a call has one that nothing cancels.
    pub fn run(&self, cancel: &CancelToken) -> Result<Message, Error> {
        let log = store(self.log)?;
        let mut added = Ok(true);
        let reply = add_with(self.handle, |search| {
            added = search.add_log_until(&log, cancel);
        });
        added?;
        reply
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FindCommits<'a> {
    handle: u64,
    #[serde(borrow)]
    query: Text<'a>,
}

impl FindCommits<'_> {
    pub fn run(&self) -> Result<Message, Error> {
        let search = search(self.handle)?;
        let search = search.read().unwrap_or_else(PoisonError::into_inner);
        let found = search.find(&self.query);
        Ok(packed(found.into_iter().map(u32::to_le_bytes)))
    }
}
