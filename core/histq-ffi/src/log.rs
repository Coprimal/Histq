//! The ops and calls on the log and its graph, and the packed layouts they use. The header has all of them.

use std::mem::offset_of;
use std::ops::Range as Rows;
use std::slice;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use histq_core::base::ids::Oid;
use histq_core::graph::reach::{
    self, Cancelled, FirstParentLine, HeadReach, History, LaneRow, ParentPositions, Place,
};
use histq_core::graph::{
    GraphRow, GraphSegment, Half, LaneColoring, Layout, LayoutError, LayoutOptions, RowChunk,
    SyntheticKind, SyntheticRow,
};
use histq_core::log_store::{LayoutInput, LogError, LogStore, SyntheticList};
use histq_core::process::CancelToken;
use histq_core::read::log::{self, Commit, CommitChunk, LogOrder, LogQuery};
use serde::{Deserialize, Serialize};

use crate::model::bytes_only;
use crate::process::{Git, no_handle};
use crate::text::{Reader, Rules, bad_bytes, too_large};
use crate::{Error, Message, Op, from_handle, lock, new_handle};

pub(crate) fn store(handle: u64) -> Result<Arc<LogStore>, Error> {
    from_handle(handle).ok_or_else(no_handle)
}

/// A hash in a request that names a store, which has nothing else.
fn read_hash(text: &str, field: &str) -> Result<Oid, Error> {
    Oid::from_hex(text.as_bytes()).ok_or_else(|| Error::invalid_field(field))
}

/// A call cannot be cancelled.
fn never() -> CancelToken {
    CancelToken::new()
}

impl From<Cancelled> for Error {
    fn from(_: Cancelled) -> Self {
        Self::cancelled()
    }
}

impl From<LayoutError> for Error {
    fn from(error: LayoutError) -> Self {
        match error {
            LayoutError::Cancelled => Self::cancelled(),
            LayoutError::TooWide { lanes } => Self::new("graph_too_wide").with("lanes", lanes),
        }
    }
}

impl From<LogError<Self>> for Error {
    fn from(error: LogError<Self>) -> Self {
        match error {
            LogError::Git(error) => error.into(),
            LogError::TooWide { lanes } => LayoutError::TooWide { lanes }.into(),
            LogError::Input(error) => error,
        }
    }
}

// MARK: - What to read, and how to draw it

#[derive(Deserialize)]
#[serde(rename_all = "snake_case")]
enum Order {
    Date,
    Branch,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Query {
    #[serde(default)]
    hidden: Vec<String>,
    #[serde(default)]
    solo: Vec<String>,
    #[serde(default)]
    also_from: Vec<String>,
    order: Order,
}

impl From<Query> for LogQuery {
    fn from(query: Query) -> Self {
        Self {
            hidden: query.hidden,
            solo: query.solo,
            also_from: query.also_from,
            order: match query.order {
                Order::Date => LogOrder::Date,
                Order::Branch => LogOrder::Branch,
            },
        }
    }
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "snake_case")]
enum Coloring {
    Branch,
    Column,
}

impl From<Coloring> for LaneColoring {
    fn from(coloring: Coloring) -> Self {
        match coloring {
            Coloring::Branch => Self::Branch,
            Coloring::Column => Self::Column,
        }
    }
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "snake_case")]
enum Kind {
    Wip,
    Stash,
    WorktreeWip,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Synthetic {
    kind: Kind,
    base: Option<String>,
}

fn read_id(text: &String) -> Oid {
    Oid::from_text(text.as_bytes())
}

fn synthetic_rows(rows: &[Synthetic]) -> Vec<SyntheticRow> {
    let rows = rows.iter().map(|row| SyntheticRow {
        kind: match row.kind {
            Kind::Wip => SyntheticKind::Wip,
            Kind::Stash => SyntheticKind::Stash,
            Kind::WorktreeWip => SyntheticKind::WorktreeWip,
        },
        base: row.base.as_ref().map(read_id),
    });
    rows.collect()
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct LayoutOf {
    coloring: Coloring,
    #[serde(default)]
    pinned: Vec<String>,
    max_lanes: Option<usize>,
    #[serde(default)]
    top: Vec<Synthetic>,
    #[serde(default)]
    hung: Vec<Synthetic>,
}

impl From<LayoutOf> for LayoutInput {
    fn from(layout: LayoutOf) -> Self {
        Self {
            coloring: layout.coloring.into(),
            pinned: layout.pinned.iter().map(read_id).collect(),
            max_lanes: layout.max_lanes,
            top: synthetic_rows(&layout.top),
            hung: synthetic_rows(&layout.hung),
        }
    }
}

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum HostRequest {
    LogLayout {},
}

/// Asks the host what the graph shows besides the commits.
fn ask_layout(op: &Op) -> Result<LayoutInput, Error> {
    let layout = op.host().ask(&HostRequest::LogLayout {}, &[])?;
    Ok(layout.parse::<LayoutOf>()?.into())
}

// MARK: - The ops

#[derive(Serialize)]
#[serde(rename_all = "snake_case")]
enum Item {
    /// How many commits the byte section has.
    Commits(usize),
}

/// Sends commits to a host that keeps them itself. It runs on the thread that reads git's output, so a slow host slows
/// git down, and only the chunk being sent is in memory.
struct Batches<'a> {
    op: &'a Op,
    total: usize,
    failure: Option<Error>,
}

impl<'a> Batches<'a> {
    fn new(op: &'a Op) -> Self {
        Self {
            op,
            total: 0,
            failure: None,
        }
    }

    fn send(&mut self, chunk: &CommitChunk) {
        if self.failure.is_some() || self.op.cancel().is_cancelled() {
            return;
        }
        match pack_commits(&[(chunk, 0..chunk.len())]) {
            Ok(bytes) => {
                self.total += chunk.len();
                self.op.item(&Item::Commits(chunk.len()), &bytes);
            }
            Err(error) => self.failure = Some(error),
        }
    }

    /// The number of commits sent.
    fn end(self) -> Result<usize, Error> {
        self.failure.map_or(Ok(self.total), Err)
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadCommits {
    git: Git,
    query: Query,
    first_rows: usize,
}

#[derive(Serialize)]
struct CommitsDone {
    total: usize,
}

impl ReadCommits {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.git.refuse_all_but_log_options()?;
        let query = self.query.into();
        let mut batches = Batches::new(op);
        self.git.run_with(op, request, |new_git| {
            let send = |chunk| batches.send(&chunk);
            log::read_commits(new_git(), &query, self.first_rows, op.cancel(), send)?;
            Ok(())
        })?;
        let total = batches.end()?;
        Ok(Message::new(&CommitsDone { total }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ReadNewCommits {
    git: Git,
    query: Query,
    tips: Vec<String>,
}

#[derive(Serialize)]
struct NewCommitsDone {
    complete: bool,
}

impl ReadNewCommits {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.git.refuse_all_but_log_options()?;
        let query = self.query.into();
        let mut batches = Batches::new(op);
        let complete = self.git.run_with(op, request, |new_git| {
            let send = |chunk| batches.send(&chunk);
            Ok(log::new_commits(
                new_git,
                &query,
                &self.tips,
                op.cancel(),
                send,
            )?)
        })?;
        batches.end()?;
        Ok(Message::new(&NewCommitsDone { complete }, Vec::new()))
    }
}

/// A version of the log on its way to the host, which owns the handle from then on.
#[derive(Serialize)]
struct Version {
    handle: u64,
    count: usize,
    lanes: u32,
    complete: bool,
}

/// An item or a final event.
#[derive(Serialize)]
struct NewVersion {
    version: Option<Version>,
}

impl NewVersion {
    fn new(store: Option<LogStore>) -> Self {
        let version = store.map(|store| Version {
            count: store.len(),
            lanes: store.lanes(),
            complete: store.is_complete(),
            handle: new_handle(store),
        });
        Self { version }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Read {
    git: Git,
    query: Query,
}

#[derive(Serialize)]
struct ReadDone {
    total_us: u64,
    first_page_us: Option<u64>,
    index_us: u64,
    layout_us: u64,
}

impl Read {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.git.refuse_all_but_log_options()?;
        let query = self.query.into();
        let timings = self.git.run_with(op, request, |new_git| {
            let publish = |store| op.item(&NewVersion::new(Some(store)), &[]);
            let layout = || ask_layout(op);
            let timings = LogStore::read(new_git(), &query, layout, op.cancel(), publish)?;
            Ok(timings)
        })?;
        let microseconds = |time: Duration| time.as_micros() as u64;
        let done = ReadDone {
            total_us: microseconds(timings.total),
            first_page_us: timings.first_page.map(microseconds),
            index_us: microseconds(timings.index),
            layout_us: microseconds(timings.layout),
        };
        Ok(Message::new(&done, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Reload {
    handle: u64,
    git: Git,
    query: Query,
}

impl Reload {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.git.refuse_all_but_log_options()?;
        let store = store(self.handle)?;
        let query = self.query.into();
        let new = self.git.run_with(op, request, |new_git| {
            Ok(store.reload(new_git, &query, || ask_layout(op), op.cancel())?)
        })?;
        Ok(Message::new(&NewVersion::new(new), Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct LayOut {
    handle: u64,
    layout: LayoutOf,
}

impl LayOut {
    pub fn run(self, op: &Op) -> Result<Message, Error> {
        let new = store(self.handle)?.lay_out(self.layout.into(), op.cancel())?;
        Ok(Message::new(&NewVersion::new(Some(new)), Vec::new()))
    }
}

// MARK: - Packing

/// A reply that is nothing but numbers.
pub(crate) fn packed<const N: usize>(numbers: impl ExactSizeIterator<Item = [u8; N]>) -> Message {
    let mut bytes = Vec::with_capacity(numbers.len() * N);
    for number in numbers {
        bytes.extend_from_slice(&number);
    }
    bytes_only(bytes)
}

/// A place in a log or a list, which has fewer than 2^31 entries.
fn position(at: usize) -> [u8; 4] {
    (at as i32).to_le_bytes()
}

/// A byte section of records and, behind them, the texts they point to.
struct Packer {
    bytes: Vec<u8>,
    /// Where the next record goes.
    at: usize,
}

impl Packer {
    /// `size` is that of everything.
    fn new(texts_at: usize, size: usize) -> Result<Self, Error> {
        // So every place fits.
        u32::try_from(size).map_err(|_| too_large())?;
        let mut bytes = Vec::with_capacity(size);
        bytes.resize(texts_at, 0);
        Ok(Self { bytes, at: 0 })
    }

    fn put(&mut self, record: &[u8]) {
        self.bytes[self.at..][..record.len()].copy_from_slice(record);
        self.at += record.len();
    }

    fn numbers<const N: usize>(&mut self, numbers: [u32; N]) {
        for number in numbers {
            self.put(&number.to_le_bytes());
        }
    }

    /// The range of a text of `count` elements that is added next.
    fn range(&mut self, count: usize) {
        self.numbers([self.bytes.len() as u32, count as u32]);
    }

    fn text(&mut self, text: &str) {
        self.range(text.len());
        self.bytes.extend_from_slice(text.as_bytes());
    }

    fn hex(&mut self, hash: &Oid) {
        let digit = |half: u8| b"0123456789abcdef"[usize::from(half)];
        let bytes = hash.as_bytes().iter();
        self.bytes
            .extend(bytes.flat_map(|byte| [digit(byte >> 4), digit(byte & 15)]));
    }
}

const COMMITS_HEADER: usize = 16;
const COMMIT_SIZE: usize = 64;
const RANGE_SIZE: usize = size_of::<Range>();

fn commits_of(chunk: &CommitChunk, rows: Rows<usize>) -> impl Iterator<Item = Commit<'_>> {
    chunk.commits().skip(rows.start).take(rows.len())
}

/// `COMMITS` with these rows of each chunk. The hashes go as hex, because the hosts' commits hold strings of it, and a
/// name goes once for all commits of a chunk.
fn pack_commits(parts: &[(&CommitChunk, Rows<usize>)]) -> Result<Vec<u8>, Error> {
    const UNUSED: u32 = u32::MAX;
    let mut names = Vec::new();
    // For each part, where the names of its chunk are in `names`.
    let mut places = Vec::with_capacity(parts.len());
    let (mut count, mut hash_len, mut text_bytes) = (0, 0, 0);
    for (chunk, rows) in parts {
        let own: Vec<_> = chunk.names().collect();
        let mut place = vec![UNUSED; own.len()];
        for commit in commits_of(chunk, rows.clone()) {
            for person in commit.people().map(usize::from) {
                if place[person] == UNUSED {
                    place[person] = names.len() as u32;
                    names.push(own[person]);
                }
            }
            hash_len = commit.hash().as_bytes().len() * 2;
            text_bytes += hash_len * (1 + commit.parents().len());
            text_bytes += commit.subject().len() + commit.body().len();
        }
        count += rows.len();
        places.push(place);
    }
    text_bytes += names.iter().map(|name| name.len()).sum::<usize>();

    let texts_at = COMMITS_HEADER + count * COMMIT_SIZE + names.len() * RANGE_SIZE;
    let mut out = Packer::new(texts_at, texts_at + text_bytes)?;
    out.numbers([count as u32, names.len() as u32, hash_len as u32, 0]);
    for ((chunk, rows), place) in parts.iter().zip(&places) {
        for commit in commits_of(chunk, rows.clone()) {
            out.put(&commit.author_time().to_le_bytes());
            out.put(&commit.committer_time().to_le_bytes());
            out.range(hash_len);
            out.hex(&commit.hash());
            out.range(commit.parents().len());
            for parent in commit.parents() {
                out.hex(&parent);
            }
            out.text(commit.subject());
            out.text(commit.body());
            out.numbers(commit.people().map(|person| place[usize::from(person)]));
        }
    }
    for name in names {
        out.text(name);
    }
    Ok(out.bytes)
}

const ROWS_HEADER: usize = 16;
const ROW_SIZE: usize = 32;
const PLACED_SIZE: usize = 16 + ROW_SIZE;

/// A row that is no commit.
struct PlacedRow {
    list: SyntheticList,
    number: u32,
    above: u32,
    /// Above everything else, whatever it hangs from.
    at_top: bool,
    row: GraphRow,
}

/// `ROWS`; the halves of all rows are in `segments`.
fn pack_rows(
    rows: &[GraphRow],
    placed: &[PlacedRow],
    segments: &[GraphSegment],
) -> Result<Message, Error> {
    let segments_at = ROWS_HEADER + rows.len() * ROW_SIZE + placed.len() * PLACED_SIZE;
    let size = segments_at + size_of_val(segments);
    let mut out = Packer::new(segments_at, size)?;
    let counts = [rows.len(), placed.len(), segments.len(), 0];
    out.numbers(counts.map(|count| count as u32));
    let range = |half: Half| {
        let start = segments_at + half.from as usize * size_of::<Segment>();
        [start as u32, half.to - half.from]
    };
    let put_row = |out: &mut Packer, row: &GraphRow| {
        out.numbers([row.lane, row.width, row.color.into(), 0]);
        out.numbers(range(row.top));
        out.numbers(range(row.bottom));
    };
    for row in rows {
        put_row(&mut out, row);
    }
    for placed in placed {
        let list = match placed.list {
            SyntheticList::Top => 0,
            SyntheticList::Hung => 1,
        };
        out.numbers([list, placed.number, placed.above, placed.at_top.into()]);
        put_row(&mut out, &placed.row);
    }
    for segment in segments {
        let segment = Segment::from(segment);
        out.bytes
            .extend_from_slice(as_bytes(slice::from_ref(&segment)));
    }
    Ok(bytes_only(out.bytes))
}

// MARK: - Calls on a version

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Arguments {
    query: Query,
}

#[derive(Serialize)]
struct GitArguments {
    arguments: Vec<String>,
}

impl Arguments {
    pub fn run(self) -> Message {
        let arguments = LogQuery::from(self.query).arguments();
        Message::new(&GitArguments { arguments }, Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Find {
    handle: u64,
    hash: String,
}

#[derive(Serialize)]
struct Found {
    row: Option<usize>,
}

impl Find {
    pub fn run(&self) -> Result<Message, Error> {
        let row = store(self.handle)?.find(&read_hash(&self.hash, "hash")?);
        Ok(Message::new(&Found { row }, Vec::new()))
    }
}

#[derive(Serialize)]
struct FoundTips {
    tips: Vec<String>,
}

pub(crate) fn tips(handle: u64) -> Result<Message, Error> {
    let store = store(handle)?;
    let tips = store.tips().iter().map(Oid::to_string).collect();
    Ok(Message::new(&FoundTips { tips }, Vec::new()))
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CommitsAt {
    handle: u64,
    first: u64,
    count: u64,
}

impl CommitsAt {
    pub fn run(&self) -> Result<Message, Error> {
        let store = store(self.handle)?;
        let row = |at: u64| usize::try_from(at).unwrap_or(usize::MAX).min(store.len());
        let (first, end) = (row(self.first), row(self.first.saturating_add(self.count)));
        let mut parts = Vec::new();
        let mut start = 0;
        for chunk in store.chunks() {
            let place = |row: usize| row.saturating_sub(start).min(chunk.len());
            let rows = place(first)..place(end);
            if !rows.is_empty() {
                parts.push((&**chunk, rows));
            }
            start += chunk.len();
        }
        Ok(bytes_only(pack_commits(&parts)?))
    }
}

pub(crate) fn synthetic(handle: u64) -> Result<Message, Error> {
    let store = store(handle)?;
    let mut segments = Vec::new();
    let top = store.top_rows().map(|row| (true, row));
    let hung = store.hung_rows().map(|row| (false, row));
    let placed = top.chain(hung).map(|(at_top, placed)| {
        // The rows come from different chunks.
        let mut copy = |half| {
            let from = segments.len() as u32;
            segments.extend_from_slice(placed.chunk.half(half));
            Half {
                from,
                to: segments.len() as u32,
            }
        };
        PlacedRow {
            list: placed.list,
            number: placed.number as u32,
            above: placed.above as u32,
            at_top,
            row: GraphRow {
                top: copy(placed.row.top),
                bottom: copy(placed.row.bottom),
                ..placed.row
            },
        }
    });
    let placed: Vec<_> = placed.collect();
    pack_rows(&[], &placed, &segments)
}

// MARK: - A host's own commits

/// Commits as a host sends them. Its tests name them "h3", so an id is any text.
struct GivenCommits {
    /// Each commit's id, followed by those of its parents.
    ids: Vec<Oid>,
    /// Where each commit starts in `ids`, and the end of the last one.
    starts: Vec<usize>,
}

fn next_id(bytes: &mut Reader) -> Result<Oid, Error> {
    let length = bytes.number()?;
    Ok(Oid::from_text(bytes.take(length as usize)?))
}

impl GivenCommits {
    /// Reads them up to the end of the message.
    fn read(mut bytes: Reader) -> Result<Self, Error> {
        // The size of an id with the 40 digits of a hash.
        let mut ids = Vec::with_capacity(bytes.0.len() / 44);
        let mut starts = vec![0];
        while !bytes.0.is_empty() {
            let parents = bytes.number()?;
            for _ in 0..=parents {
                ids.push(next_id(&mut bytes)?);
            }
            starts.push(ids.len());
        }
        Ok(Self { ids, starts })
    }

    fn len(&self) -> usize {
        self.starts.len() - 1
    }

    fn id(&self, at: usize) -> Oid {
        self.ids[self.starts[at]]
    }

    fn parents(&self, at: usize) -> impl Iterator<Item = Oid> {
        let parents = &self.ids[self.starts[at] + 1..self.starts[at + 1]];
        parents.iter().copied()
    }
}

/// Positions in a log of `log` commits, -1 for one outside of it. A host whose numbers are wrong should know.
fn read_positions(positions: &[[u8; 4]], log: usize) -> Result<Vec<i32>, Error> {
    let positions = positions.iter().copied().map(i32::from_le_bytes);
    let positions: Vec<_> = positions.collect();
    let is_valid = |&at: &i32| at == -1 || usize::try_from(at).is_ok_and(|at| at < log);
    if !positions.iter().all(is_valid) {
        return Err(bad_bytes());
    }
    Ok(positions)
}

/// The positions up to the end of the message.
fn last_positions(bytes: &Reader, log: usize) -> Result<Vec<i32>, Error> {
    let (positions, rest) = bytes.0.as_chunks();
    if !rest.is_empty() {
        return Err(bad_bytes());
    }
    read_positions(positions, log)
}

/// The parents of commits, as positions in a log.
struct GivenParents {
    starts: Vec<u32>,
    parents: Vec<i32>,
}

impl GivenParents {
    /// Those of `commits` commits, in a log of `log` commits.
    fn read(bytes: &mut Reader, commits: u32, log: usize) -> Result<Self, Error> {
        let starts = commits.checked_add(1).ok_or_else(bad_bytes)?;
        let starts = bytes.groups(starts)?.iter().copied();
        let starts: Vec<_> = starts.map(u32::from_le_bytes).collect();
        let (Some(0), Some(&count), true) = (starts.first(), starts.last(), starts.is_sorted())
        else {
            return Err(bad_bytes());
        };
        let parents = read_positions(bytes.groups(count)?, log)?;
        Ok(Self { starts, parents })
    }

    /// `HISTORY`.
    fn history(bytes: &mut Reader) -> Result<Self, Error> {
        let count = bytes.number()?;
        Self::read(bytes, count, count as usize)
    }

    fn positions(&self) -> ParentPositions<'_> {
        ParentPositions {
            starts: &self.starts,
            parents: &self.parents,
        }
    }
}

pub(crate) fn tips_of(bytes: &[u8]) -> Result<Message, Error> {
    let mut bytes = Reader(bytes);
    let history = GivenParents::history(&mut bytes)?;
    if !bytes.0.is_empty() {
        return Err(bad_bytes());
    }
    let tips = log::tips(&history.positions());
    Ok(packed(tips.into_iter().map(position)))
}

pub(crate) fn tips_adding(bytes: &[u8]) -> Result<Message, Error> {
    let mut bytes = Reader(bytes);
    let count = bytes.number()?;
    let previous = (0..count).map(|_| next_id(&mut bytes));
    let previous = previous.collect::<Result<Vec<_>, _>>()?;
    let new = GivenCommits::read(bytes)?;
    let ids: Vec<_> = (0..new.len()).map(|at| new.id(at)).collect();
    let parents = (0..new.len()).flat_map(|at| new.parents(at));
    let tips = log::tips_adding(&ids, parents, &previous);
    Ok(packed(tips.into_iter().map(position)))
}

pub(crate) fn merge_by_date(bytes: &[u8]) -> Result<Message, Error> {
    let mut bytes = Reader(bytes);
    let (new_count, old_count) = (bytes.number()?, bytes.number()?);
    let new_times = bytes.groups(new_count)?.iter().copied();
    let new_times: Vec<_> = new_times.map(i64::from_le_bytes).collect();
    let old_times = bytes.groups(old_count)?;
    let new = GivenParents::read(&mut bytes, new_count, old_times.len())?;
    if !bytes.0.is_empty() {
        return Err(bad_bytes());
    }
    let parents = |at: usize| {
        let parents = &new.parents[new.starts[at] as usize..new.starts[at + 1] as usize];
        parents.iter().filter_map(|&at| usize::try_from(at).ok())
    };
    let times = old_times.iter().copied().map(i64::from_le_bytes);
    let above = log::merge_by_date(&new_times, parents, old_times.len(), times);
    Ok(packed(above.into_iter().map(position)))
}

// MARK: - A host's own layout

/// `None` once the layout failed: its state is then half-way through a row.
struct Graph(Mutex<Option<Layout>>);

fn with_graph<T>(
    handle: u64,
    run: impl FnOnce(&mut Layout) -> Result<T, Error>,
) -> Result<T, Error> {
    let graph = from_handle::<Graph>(handle).ok_or_else(no_handle)?;
    let mut slot = lock(&graph.0);
    let mut layout = slot.take().ok_or_else(|| Error::new("graph_failed"))?;
    let result = run(&mut layout)?;
    *slot = Some(layout);
    Ok(result)
}

#[derive(Serialize)]
pub(crate) struct NewHandle {
    pub handle: u64,
}

fn new_graph(layout: Layout) -> Message {
    let handle = new_handle(Graph(Mutex::new(Some(layout))));
    Message::new(&NewHandle { handle }, Vec::new())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct NewGraph {
    coloring: Coloring,
    #[serde(default)]
    pinned: Vec<String>,
    max_lanes: Option<usize>,
}

impl NewGraph {
    pub fn run(&self) -> Message {
        new_graph(Layout::new(LayoutOptions {
            coloring: self.coloring.into(),
            pinned: self.pinned.iter().map(read_id).collect(),
            max_lanes: self.max_lanes,
        }))
    }
}

pub(crate) fn clone_graph(handle: u64) -> Result<Message, Error> {
    with_graph(handle, |layout| Ok(layout.clone())).map(new_graph)
}

fn pack_chunk(chunk: &RowChunk) -> Result<Message, Error> {
    let hung = chunk.hung.iter().map(|hung| PlacedRow {
        list: SyntheticList::Hung,
        number: hung.number,
        above: hung.above,
        at_top: false,
        row: hung.row,
    });
    let hung: Vec<_> = hung.collect();
    pack_rows(&chunk.rows, &hung, &chunk.segments)
}

pub(crate) fn append(handle: u64, bytes: &[u8]) -> Result<Message, Error> {
    // Before the layout changes.
    let commits = GivenCommits::read(Reader(bytes))?;
    let (id, parents) = (|at| commits.id(at), |at| commits.parents(at));
    with_graph(handle, |layout| {
        pack_chunk(&layout.append(commits.len(), id, parents, &never())?)
    })
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct AppendSynthetic {
    handle: u64,
    rows: Vec<Synthetic>,
}

impl AppendSynthetic {
    pub fn run(&self) -> Result<Message, Error> {
        with_graph(self.handle, |layout| {
            pack_chunk(&layout.append_synthetic(&synthetic_rows(&self.rows))?)
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Hang {
    handle: u64,
    rows: Vec<Synthetic>,
}

impl Hang {
    pub fn run(&self) -> Result<Message, Error> {
        with_graph(self.handle, |layout| {
            layout.hang(&synthetic_rows(&self.rows));
            Ok(Message::default())
        })
    }
}

pub(crate) fn waiting(handle: u64) -> Result<Message, Error> {
    let waiting = with_graph(handle, |layout| Ok(layout.waiting()))?;
    Ok(packed(waiting.into_iter().map(u32::to_le_bytes)))
}

// MARK: - What a log reaches

/// A question about a whole log, whether a store or a host has it.
trait Question {
    fn answer(&self, log: &impl History, tips: &[Option<usize>]) -> Result<Message, Error>;
}

/// The log a question is about: a version and hashes, or without both the byte section.
fn ask(
    question: &impl Question,
    handle: Option<u64>,
    tips: Option<&[Option<String>]>,
    bytes: &[u8],
) -> Result<Message, Error> {
    match (handle, tips) {
        (Some(handle), Some(tips)) => {
            let store = store(handle)?;
            let tips = tips.iter().map(|tip| match tip {
                Some(tip) => Ok(store.find(&read_hash(tip, "tips")?)),
                None => Ok(None),
            });
            let tips = tips.collect::<Result<Vec<_>, Error>>()?;
            question.answer(&*store, &tips)
        }
        (None, None) => {
            let mut bytes = Reader(bytes);
            let history = GivenParents::history(&mut bytes)?;
            let log = history.positions();
            let tips = last_positions(&bytes, log.count())?.into_iter();
            let tips: Vec<_> = tips.map(|tip| usize::try_from(tip).ok()).collect();
            question.answer(&log, &tips)
        }
        (Some(_), None) => Err(Error::invalid_field("tips")),
        (None, Some(_)) => Err(Error::invalid_field("handle")),
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Claims {
    head: Option<String>,
    locals: Vec<String>,
    remotes: Vec<String>,
    rules: Rules,
    handle: Option<u64>,
    tips: Option<Vec<Option<String>>>,
}

#[derive(Serialize)]
struct ClaimNames<'a> {
    names: Vec<&'a str>,
}

impl Claims {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        ask(self, self.handle, self.tips.as_deref(), bytes)
    }
}

impl Question for Claims {
    fn answer(&self, log: &impl History, tips: &[Option<usize>]) -> Result<Message, Error> {
        let locals: Vec<_> = self.locals.iter().map(String::as_str).collect();
        let remotes: Vec<_> = self.remotes.iter().map(String::as_str).collect();
        if tips.len() != locals.len() + remotes.len() {
            return Err(Error::invalid_field("tips"));
        }
        let head = self.head.as_deref();
        let order = reach::tip_order(head, &locals, &remotes, self.rules.into());
        let tips: Vec<_> = order.iter().map(|&tip| tips[tip]).collect();
        let claims = reach::claims(log, &tips, &never())?;
        let all = [locals, remotes].concat();
        let names = order.iter().map(|&tip| all[tip]).collect();
        let claims = packed(claims.into_iter().map(i32::to_le_bytes));
        Ok(Message::new(&ClaimNames { names }, claims.bytes))
    }
}

/// The request of the two questions that have no other field.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Tipped {
    handle: Option<u64>,
    tips: Option<Vec<Option<String>>>,
}

impl Tipped {
    pub fn worktree_masks(&self, bytes: &[u8]) -> Result<Message, Error> {
        ask(&WorktreeMasks, self.handle, self.tips.as_deref(), bytes)
    }

    pub fn head_reach(&self, bytes: &[u8]) -> Result<Message, Error> {
        ask(&ReachOfHead, self.handle, self.tips.as_deref(), bytes)
    }
}

struct WorktreeMasks;

impl Question for WorktreeMasks {
    fn answer(&self, log: &impl History, tips: &[Option<usize>]) -> Result<Message, Error> {
        let masks = reach::worktree_masks(log, tips, &never())?;
        Ok(packed(masks.into_iter().map(u64::to_le_bytes)))
    }
}

struct ReachOfHead;

impl Question for ReachOfHead {
    fn answer(&self, log: &impl History, tips: &[Option<usize>]) -> Result<Message, Error> {
        let &[head] = tips else {
            return Err(Error::invalid_field("tips"));
        };
        let reach = HeadReach::new(log, head, &never())?;
        Ok(packed(reach.words().iter().map(|word| word.to_le_bytes())))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct LineOfLane {
    at: u32,
    handle: Option<u64>,
}

impl LineOfLane {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let rows = match self.handle {
            Some(handle) => lane_of(&*store(handle)?, self.at),
            None => read_lane(bytes)?,
        };
        let line = reach::lane_line(&rows, self.at, &never())?;
        Ok(packed(line.into_iter().map(u32::to_le_bytes)))
    }
}

/// The commits of the lane that commit `at` is in.
fn lane_of(store: &LogStore, at: u32) -> Vec<LaneRow> {
    let Some(row) = store.row(at as usize) else {
        return Vec::new();
    };
    let lane = row.lane();
    let rows = (0..store.len()).filter_map(|at| {
        let row = store.row(at).filter(|row| row.lane() == lane)?;
        Some(LaneRow {
            at: at as u32,
            indexed_at: store.find(&row.hash())? as u32,
            first_parent: store.parents(at).next().flatten().map(|at| at as u32),
        })
    });
    rows.collect()
}

fn read_lane(bytes: &[u8]) -> Result<Vec<LaneRow>, Error> {
    let (numbers, odd) = bytes.as_chunks::<4>();
    let (rows, rest) = numbers.as_chunks::<3>();
    if !odd.is_empty() || !rest.is_empty() {
        return Err(bad_bytes());
    }
    let rows = rows.iter().map(|row| {
        let [at, indexed_at, first_parent] = row.map(i32::from_le_bytes);
        Some(LaneRow {
            at: u32::try_from(at).ok()?,
            indexed_at: u32::try_from(indexed_at).ok()?,
            first_parent: match first_parent {
                -1 => None,
                parent => Some(u32::try_from(parent).ok()?),
            },
        })
    });
    let rows: Vec<_> = rows.collect::<Option<_>>().ok_or_else(bad_bytes)?;
    if !rows.is_sorted_by(|a, b| a.at < b.at) {
        return Err(bad_bytes());
    }
    Ok(rows)
}

/// HEAD's first-parent line in one version, as far as it was walked.
struct Line {
    store: Arc<LogStore>,
    walked: Mutex<FirstParentLine>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct FirstParents {
    handle: u64,
    head: String,
}

#[derive(Serialize)]
struct NewLine {
    line: u64,
}

impl FirstParents {
    pub fn run(&self) -> Result<Message, Error> {
        let store = store(self.handle)?;
        let head = store.find(&read_hash(&self.head, "head")?);
        let walked = Mutex::new(FirstParentLine::new(head));
        let line = new_handle(Line { store, walked });
        Ok(Message::new(&NewLine { line }, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Places {
    line: u64,
    to_merge: bool,
}

impl Places {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        const OFF: i32 = -1;
        const PAST_MERGE: i32 = -2;
        let line = from_handle::<Line>(self.line).ok_or_else(no_handle)?;
        let rows = last_positions(&Reader(bytes), line.store.len())?;
        let rows = rows.into_iter().map(|at| usize::try_from(at).ok());
        let rows: Vec<_> = rows.collect();
        let mut walked = lock(&line.walked);
        if let Some(last) = rows.iter().copied().flatten().max() {
            walked.walk(last, self.to_merge, &*line.store, &never())?;
        }
        let places = rows.into_iter().map(|at| {
            let place = match at.map_or(Place::Off, |at| walked.place(at)) {
                Place::Line(place) => place as i32,
                Place::PastMerge => PAST_MERGE,
                Place::Off => OFF,
            };
            place.to_le_bytes()
        });
        Ok(packed(places))
    }
}

// MARK: - Log rows

/// `hc_log_window`.
#[repr(C)]
struct Window {
    total: u64,
    count: u32,
    segment_count: u32,
    lanes: u32,
    complete: u32,
}

/// `hc_range`.
#[repr(C)]
#[derive(Clone, Copy)]
struct Range {
    start: u32,
    count: u32,
}

/// `hc_log_row`.
#[repr(C)]
struct Row {
    author_time: i64,
    committer_time: i64,
    hash: [u8; 32],
    parents: Range,
    author_name: Range,
    author_email: Range,
    subject: Range,
    top: Range,
    bottom: Range,
    lane: u32,
    width: u32,
    color: u32,
    hash_len: u32,
}

/// `hc_log_segment`: a `GraphSegment` whose last byte is set too.
#[repr(C)]
struct Segment {
    from: u32,
    to: u32,
    owner: i32,
    color: u8,
    shape: u8,
    dashed: u8,
    reserved: u8,
}

// The layout the header documents.
const _: () = {
    assert!(size_of::<Window>() == 24);
    assert!(offset_of!(Window, total) == 0);
    assert!(offset_of!(Window, count) == 8);
    assert!(offset_of!(Window, segment_count) == 12);
    assert!(offset_of!(Window, lanes) == 16);
    assert!(offset_of!(Window, complete) == 20);

    assert!(size_of::<Range>() == 8);
    assert!(offset_of!(Range, start) == 0);
    assert!(offset_of!(Range, count) == 4);

    assert!(size_of::<Row>() == 112);
    assert!(offset_of!(Row, author_time) == 0);
    assert!(offset_of!(Row, committer_time) == 8);
    assert!(offset_of!(Row, hash) == 16);
    assert!(offset_of!(Row, parents) == 48);
    assert!(offset_of!(Row, author_name) == 56);
    assert!(offset_of!(Row, author_email) == 64);
    assert!(offset_of!(Row, subject) == 72);
    assert!(offset_of!(Row, top) == 80);
    assert!(offset_of!(Row, bottom) == 88);
    assert!(offset_of!(Row, lane) == 96);
    assert!(offset_of!(Row, width) == 100);
    assert!(offset_of!(Row, color) == 104);
    assert!(offset_of!(Row, hash_len) == 108);

    assert!(size_of::<Segment>() == 16);
    assert!(offset_of!(Segment, from) == 0);
    assert!(offset_of!(Segment, to) == 4);
    assert!(offset_of!(Segment, owner) == 8);
    assert!(offset_of!(Segment, color) == 12);
    assert!(offset_of!(Segment, shape) == 13);
    assert!(offset_of!(Segment, dashed) == 14);
    assert!(offset_of!(Segment, reserved) == 15);
};

/// The bytes of one or more `Window`, `Row` or `Segment`.
fn as_bytes<T>(values: &[T]) -> &[u8] {
    // SAFETY: the three types have no padding (their fields add up to the sizes asserted above), so every byte is set.
    unsafe { slice::from_raw_parts(values.as_ptr().cast(), size_of_val(values)) }
}

impl From<&GraphSegment> for Segment {
    fn from(segment: &GraphSegment) -> Self {
        Self {
            from: segment.from,
            to: segment.to,
            owner: segment.owner,
            color: segment.color,
            shape: segment.shape as u8,
            dashed: segment.dashed.into(),
            reserved: 0,
        }
    }
}

/// A window's parts in the order they are written.
pub(crate) struct Parts {
    window: Window,
    rows: Vec<Row>,
    segments: Vec<Segment>,
    text: Vec<u8>,
}

impl Parts {
    pub fn bytes(&self) -> [&[u8]; 4] {
        [
            as_bytes(slice::from_ref(&self.window)),
            as_bytes(&self.rows),
            as_bytes(&self.segments),
            &self.text,
        ]
    }
}

/// `None` when an offset does not fit `u32`.
pub(crate) fn window(store: &LogStore, first: u64, count: u32) -> Option<Parts> {
    let first = usize::try_from(first)
        .unwrap_or(usize::MAX)
        .min(store.len());
    let end = first.saturating_add(count as usize).min(store.len());
    let source = || (first..end).filter_map(|row| store.row(row));

    let segment_count = source()
        .map(|row| row.top().len() + row.bottom().len())
        .sum();
    let segments_at = size_of::<Window>() + (end - first) * size_of::<Row>();
    let text_at = segments_at + segment_count * size_of::<Segment>();
    let mut rows = Vec::with_capacity(end - first);
    let mut segments = Vec::with_capacity(segment_count);
    let mut text = Vec::new();
    let range = |start: usize, count: usize| {
        Some(Range {
            start: u32::try_from(start).ok()?,
            count: u32::try_from(count).ok()?,
        })
    };
    for row in source() {
        let mut half = |half: &[GraphSegment]| {
            let start = segments_at + segments.len() * size_of::<Segment>();
            segments.extend(half.iter().map(Segment::from));
            range(start, half.len())
        };
        let (top, bottom) = (half(row.top())?, half(row.bottom())?);
        let mut add = |bytes: &str| {
            let start = text_at + text.len();
            text.extend_from_slice(bytes.as_bytes());
            range(start, bytes.len())
        };
        let (author_name, author_email) = (add(row.author_name())?, add(row.author_email())?);
        let subject = add(row.subject())?;
        let parents = range(text_at + text.len(), row.parents().len())?;
        for parent in row.parents() {
            text.extend_from_slice(parent.as_bytes());
        }
        let id = row.hash();
        let mut hash = [0; 32];
        hash[..id.as_bytes().len()].copy_from_slice(id.as_bytes());
        rows.push(Row {
            author_time: row.author_time(),
            committer_time: row.committer_time(),
            hash,
            parents,
            author_name,
            author_email,
            subject,
            top,
            bottom,
            lane: row.lane(),
            width: row.width(),
            color: row.color().into(),
            hash_len: id.as_bytes().len() as u32,
        });
    }
    let window = Window {
        total: store.len() as u64,
        count: rows.len() as u32,
        segment_count: segments.len() as u32,
        lanes: store.lanes(),
        complete: store.is_complete().into(),
    };
    Some(Parts {
        window,
        rows,
        segments,
        text,
    })
}
