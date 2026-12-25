//! The ops and calls that ask a version of the log about many commits at once. The header has their messages.

use std::collections::HashSet;

use histq_core::base::ids::Oid;
use histq_core::log_queries::Bits;
use histq_core::log_store::LogStore;
use histq_core::process::CancelToken;
use serde::{Deserialize, Serialize};

use crate::log::{Packer, RANGE_SIZE, packed, position, read_hash, store};
use crate::model::bytes_only;
use crate::text::{Reader, bad_bytes, too_large};
use crate::{Error, Message, Op, Span};

/// The rows a question is about: the first ones, or a list.
#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum Candidates {
    First(u64),
    Rows(Span),
}

impl Candidates {
    fn read(&self, store: &LogStore, request: &Message) -> Result<Bits, Error> {
        match *self {
            Self::First(count) => {
                let count = usize::try_from(count).unwrap_or(usize::MAX);
                Ok(Bits::new(store.len(), 0..count.min(store.len())))
            }
            Self::Rows(span) => {
                let (rows, rest) = request.span(span)?.as_chunks();
                if !rest.is_empty() {
                    return Err(bad_bytes());
                }
                let rows = rows.iter().copied().map(i32::from_le_bytes);
                let rows = rows.filter_map(|row| usize::try_from(row).ok());
                Ok(Bits::new(store.len(), rows))
            }
        }
    }
}

/// `AUTHOR_NAMES`.
fn read_authors<'a>(
    bytes: &'a [u8],
    cancel: &CancelToken,
) -> Result<HashSet<(&'a str, &'a str)>, Error> {
    let mut bytes = Reader(bytes);
    let mut authors = HashSet::new();
    while !bytes.0.is_empty() {
        if authors.len().is_multiple_of(4096) && cancel.is_cancelled() {
            return Err(Error::cancelled());
        }
        authors.insert((bytes.text()?, bytes.text()?));
    }
    Ok(authors)
}

fn words(words: &[u64]) -> impl ExactSizeIterator<Item = [u8; 8]> {
    words.iter().map(|word| word.to_le_bytes())
}

// MARK: - The ops

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Authors {
    handle: u64,
    candidates: Option<Candidates>,
}

impl Authors {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        const HEADER: usize = 4;
        const AUTHOR_SIZE: usize = 2 * RANGE_SIZE + 4;
        let store = store(self.handle)?;
        let candidates = self.candidates.unwrap_or(Candidates::First(u64::MAX));
        let rows = candidates.read(&store, request)?;
        let authors = store.authors(&rows, op.cancel())?;
        let texts = authors.iter().map(|it| it.name.len() + it.email.len());
        let texts_at = HEADER + authors.len() * AUTHOR_SIZE;
        let mut out = Packer::new(texts_at, texts_at + texts.sum::<usize>())?;
        out.numbers([authors.len() as u32]);
        for author in authors {
            out.text(author.name);
            out.text(author.email);
            out.numbers([author.commits as u32]);
        }
        Ok(bytes_only(out.bytes))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct RowsBy {
    handle: u64,
    authors: Span,
}

#[derive(Serialize)]
struct RowCount {
    count: usize,
}

impl RowsBy {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let store = store(self.handle)?;
        let authors = read_authors(request.span(self.authors)?, op.cancel())?;
        let all = Bits::new(store.len(), 0..store.len());
        let rows = store.rows_by(&authors, &all, op.cancel())?;
        let bytes = packed(words(rows.words())).bytes;
        Ok(Message::new(&RowCount { count: rows.len() }, bytes))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CatchUp {
    handle: u64,
    candidates: Candidates,
    tips: Vec<String>,
    checked: Option<Vec<usize>>,
    authors: Option<Span>,
    cap: usize,
}

#[derive(Serialize)]
struct Picked {
    total: usize,
    picked: usize,
}

impl CatchUp {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let (store, cancel) = (store(self.handle)?, op.cancel());
        let candidates = self.candidates.read(&store, request)?;
        let tips = self.tips.iter();
        let tips = tips.map(|tip| Ok(store.find(&read_hash(tip, "tips")?)));
        let tips = tips.collect::<Result<Vec<_>, Error>>()?;
        let checked = self.checked.unwrap_or_else(|| (0..tips.len()).collect());
        if checked.iter().any(|&tip| tip >= tips.len()) {
            return Err(Error::invalid_field("checked"));
        }
        let checked = Bits::new(tips.len(), checked);
        let authors = self.authors.map(|span| request.span(span)).transpose()?;
        let authors = authors.map(|bytes| read_authors(bytes, cancel));
        let authors = authors.transpose()?;
        let found = store.catch_up(
            &candidates,
            &tips,
            Some(&checked),
            authors.as_ref(),
            self.cap,
            cancel,
        )?;

        let picked = found.picked.len();
        // Before the masks are made: a repository can have any number of branches.
        let size = (1 + picked) * found.reached.words().len() * 8 + picked * 4;
        u32::try_from(size).map_err(|_| too_large())?;
        let checked_tips = tips.iter().enumerate();
        let checked_tips = checked_tips.map(|(tip, row)| row.filter(|_| checked.contains(tip)));
        let checked_tips: Vec<_> = checked_tips.collect();
        let masks = store.tips_of(&found.picked, &checked_tips, cancel)?;
        let mut bytes = Vec::with_capacity(size);
        bytes.extend(words(found.reached.words()).flatten());
        bytes.extend(words(&masks).flatten());
        bytes.extend(found.picked.into_iter().flat_map(position));
        let total = found.total;
        Ok(Message::new(&Picked { total, picked }, bytes))
    }
}

// MARK: - The calls

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RowRange {
    first: u64,
    count: u64,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct HashesAt {
    handle: u64,
    range: Option<RowRange>,
}

#[derive(Serialize)]
struct HashLength {
    hash_len: usize,
}

impl HashesAt {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let store = store(self.handle)?;
        let hash_len = store.hash(0).map_or(0, |hash| hash.as_bytes().len());
        let mut hashes = Vec::new();
        if let Some(range) = &self.range {
            let row = |at: u64| usize::try_from(at).unwrap_or(usize::MAX).min(store.len());
            let rows = row(range.first)..row(range.first.saturating_add(range.count));
            hashes.reserve_exact(rows.len() * hash_len);
            for hash in rows.filter_map(|row| store.hash(row)) {
                hashes.extend_from_slice(hash.as_bytes());
            }
        } else {
            let (rows, rest) = bytes.as_chunks();
            if !rest.is_empty() {
                return Err(bad_bytes());
            }
            hashes.reserve_exact(rows.len() * hash_len);
            for &row in rows {
                let row = usize::try_from(i32::from_le_bytes(row)).ok();
                let hash = row.and_then(|row| store.hash(row)).ok_or_else(bad_bytes)?;
                hashes.extend_from_slice(hash.as_bytes());
            }
        }
        Ok(Message::new(&HashLength { hash_len }, hashes))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FindAll {
    handle: u64,
    hash_len: usize,
}

impl FindAll {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let store = store(self.handle)?;
        if !matches!(self.hash_len, 20 | 32) {
            return Err(Error::invalid_field("hash_len"));
        }
        let hashes = bytes.chunks_exact(self.hash_len);
        if !hashes.remainder().is_empty() {
            return Err(bad_bytes());
        }
        let rows = hashes.map(|hash| match store.find(&Oid::from_raw(hash)) {
            Some(row) => position(row),
            None => (-1_i32).to_le_bytes(),
        });
        Ok(packed(rows))
    }
}
