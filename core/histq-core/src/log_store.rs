//! The commit history: streams `git log`, parses it, indexes the hashes and lays out the graph.
//!
//! A `LogStore` is one immutable version of a history. A read publishes the first page while git still runs, then the
//! whole log. The versions share their commits and rows in chunks of a few thousand, so a later version copies nothing.
//!
//! Commits and graph rows are separate chunks: a reload can keep the commits it has and lay out the rows again.

use std::borrow::Cow;
use std::collections::HashMap;
use std::fmt;
use std::ops::Deref;
use std::sync::Arc;
use std::thread;
use std::time::{Duration, Instant};

use crate::process::{CancelToken, GitCommand, GitError, Source};

/// The rows of the first version, published before git has finished.
pub const FIRST_PAGE: usize = 500;
/// Also keeps the name ids of a chunk (at most four per commit) within a `u16`.
const CHUNK_ROWS: usize = 8192;
/// A chunk with this much text ends early, so its `u32` offsets cannot overflow with a record of `MAX_RECORD` on top
/// (which grows to three times its size when every byte is invalid UTF-8).
const CHUNK_TEXT_BYTES: usize = 64 << 20;
/// A longer record is no commit to show; it is dropped.
const MAX_RECORD: usize = 1 << 30;

/// The order of the log's commits; both list every commit above its parents.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LogOrder {
    /// Newest committer date first, so the branches interleave.
    Date,
    /// A line of history is listed whole before the next.
    Branch,
}

/// How lanes get their palette index.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LaneColoring {
    /// Each new line takes the next of 8 colors in turn and keeps it to its end, whatever its column.
    Branch,
    /// A line takes its column's color, `lane % 10`.
    Column,
}

/// The `git log` command, without the caller's own arguments. `--exclude` comes before `--all`, which it applies to:
/// stash internals, notes, prefetched refs and a remote's HEAD never become rows. `-z` ends every record with NUL,
/// which git cannot emit inside a name or message in UTF-8, so no commit text can start a record. The fields are
/// separated by `\x1f`, which git does not escape: the fixed-format fields come first and the body last, so a stray
/// `\x1f` cannot shift the hash, parents or dates.
///
/// Two options keep a repository's own config out, whatever environment the caller sends: `log.showSignature` would run
/// its `gpg.program`, and an `i18n.logOutputEncoding` such as UTF-16 would put NULs inside the records.
pub fn log_arguments(order: LogOrder) -> [&'static str; 11] {
    [
        "log",
        "--no-show-signature",
        "--encoding=UTF-8",
        "-z",
        "--exclude=refs/stash",
        "--exclude=refs/notes/*",
        "--exclude=refs/prefetch/*",
        "--exclude=refs/remotes/*/HEAD",
        "--all",
        match order {
            LogOrder::Date => "--date-order",
            LogOrder::Branch => "--topo-order",
        },
        "--format=%H%x1f%P%x1f%at%x1f%ct%x1f%an%x1f%ae%x1f%cn%x1f%ce%x1f%s%x1f%b",
    ]
}

/// A full object name, SHA-1 or SHA-256.
#[derive(Clone, Copy, PartialEq, Eq)]
pub struct Oid {
    /// Zero after `len`.
    bytes: [u8; 32],
    len: u8,
}

impl Oid {
    /// Parses 40 or 64 lowercase hex digits.
    pub fn from_hex(hex: &[u8]) -> Option<Self> {
        if hex.len() != 40 && hex.len() != 64 {
            return None;
        }
        let mut bytes = [0; 32];
        for (byte, [high, low]) in bytes.iter_mut().zip(hex.as_chunks().0) {
            *byte = hex_digit(*high)? << 4 | hex_digit(*low)?;
        }
        Some(Self {
            bytes,
            len: (hex.len() / 2) as u8,
        })
    }

    /// `raw` has 20 or 32 bytes.
    fn from_raw(raw: &[u8]) -> Self {
        let mut bytes = [0; 32];
        bytes[..raw.len()].copy_from_slice(raw);
        Self {
            bytes,
            len: raw.len() as u8,
        }
    }

    pub fn as_bytes(&self) -> &[u8] {
        &self.bytes[..self.len.into()]
    }
}

fn hex_digit(digit: u8) -> Option<u8> {
    match digit {
        b'0'..=b'9' => Some(digit - b'0'),
        b'a'..=b'f' => Some(digit - b'a' + 10),
        _ => None,
    }
}

impl fmt::Display for Oid {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        self.as_bytes()
            .iter()
            .try_for_each(|byte| write!(f, "{byte:02x}"))
    }
}

impl fmt::Debug for Oid {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        fmt::Display::fmt(self, f)
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum SegmentShape {
    /// Stays in its lane: a lane passing by, or the node's own lane.
    Straight,
    /// Top half only: a child's line coming down lane `from` and bending into the node (`to`).
    BendIn,
    /// Bottom half only: a line leaving the node (`from`) and bending out to lane `to`, towards a merge's other parent.
    BendOut,
}

/// One line piece in one half of a row. A top segment runs from the row's top edge at lane `from` to its center at lane
/// `to`; a bottom segment from the center at lane `from` to the bottom edge at lane `to`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(C)]
pub struct GraphSegment {
    pub from: u32,
    pub to: u32,
    /// The row of the commit the line leaves from; -1 for a line of a row that is no commit. A merge's line that joins
    /// a lane already waiting for the same parent keeps that lane's owner below the join.
    pub owner: i32,
    /// The palette index.
    pub color: u8,
    pub shape: SegmentShape,
    /// The line between a row that is no commit and its base.
    pub dashed: bool,
}

/// How long a read took, for the performance gate.
#[derive(Clone, Copy, Debug, Default)]
pub struct LogTimings {
    pub total: Duration,
    /// From the start to the published first page; `None` when the log is shorter than one.
    pub first_page: Option<Duration>,
    pub index: Duration,
    pub layout: Duration,
}

/// One immutable version of a history. Clones are the same version. Reading it takes no lock and works from any thread.
/// Dropping the last clone returns at once: the memory is freed on a background thread.
#[derive(Clone)]
pub struct LogStore(
    /// Set until `drop`.
    Option<Arc<Version>>,
);

struct Version {
    chunks: Chunks,
    rows: Vec<Arc<RowChunk>>,
    index: HashIndex,
    lanes: u32,
    is_complete: bool,
}

impl Drop for LogStore {
    fn drop(&mut self) {
        if let Some(version) = self.0.take().and_then(Arc::into_inner) {
            // Without a thread the closure, and the version with it, is dropped here.
            let _ = thread::Builder::new()
                .name("histq-log-free".into())
                .spawn(move || drop(version));
        }
    }
}

impl LogStore {
    /// Runs `git log` with `git` (its `args` come first, e.g. `-c` options) and hands each version to `publish`: the
    /// first page while git still runs, then the complete log. A log shorter than a page has only the second.
    pub fn read(
        git: GitCommand,
        order: LogOrder,
        coloring: LaneColoring,
        cancel: &CancelToken,
        publish: impl FnMut(LogStore),
    ) -> Result<LogTimings, GitError> {
        let mut reader = Reader {
            start: Instant::now(),
            publish,
            timings: LogTimings::default(),
            chunks: Chunks::default(),
            rows: Vec::new(),
            index: HashIndex::default(),
            layout: Layout::new(coloring),
        };
        let last = parse_log(git, order, cancel, |chunk| reader.chunk(chunk))?;
        Ok(reader.finish(last))
    }

    fn version(&self) -> &Version {
        self.0.as_ref().expect("set until drop")
    }

    /// The number of commits.
    pub fn len(&self) -> usize {
        self.version().chunks.len
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// False for a first page: more commits follow.
    pub fn is_complete(&self) -> bool {
        self.version().is_complete
    }

    /// The most lanes a row draws in.
    pub fn lanes(&self) -> u32 {
        self.version().lanes
    }

    pub fn row(&self, row: usize) -> Option<LogRow<'_>> {
        let version = self.version();
        let (chunk, at) = version.chunks.locate(row)?;
        Some(LogRow {
            commit: version.chunks.commits[chunk].commit(at),
            graph: &version.rows[chunk],
        })
    }

    /// The row of a commit.
    pub fn find(&self, hash: &Oid) -> Option<usize> {
        let version = self.version();
        version.index.find(hash, &version.chunks)
    }
}

/// One commit. The texts come from the repository and are untrusted.
#[derive(Clone, Copy)]
pub struct Commit<'a> {
    commits: &'a CommitChunk,
    at: usize,
}

impl<'a> Commit<'a> {
    pub fn hash(&self) -> Oid {
        self.commits.hash(self.at)
    }

    /// First parent first; more than one for a merge.
    pub fn parents(&self) -> impl ExactSizeIterator<Item = Oid> + use<'a> {
        self.commits.parents(self.at)
    }

    /// Unix seconds.
    pub fn author_time(&self) -> i64 {
        self.commits.times[self.at][0]
    }

    /// Unix seconds.
    pub fn committer_time(&self) -> i64 {
        self.commits.times[self.at][1]
    }

    pub fn author_name(&self) -> &'a str {
        self.commits.name(self.at, 0)
    }

    pub fn author_email(&self) -> &'a str {
        self.commits.name(self.at, 1)
    }

    pub fn committer_name(&self) -> &'a str {
        self.commits.name(self.at, 2)
    }

    pub fn committer_email(&self) -> &'a str {
        self.commits.name(self.at, 3)
    }

    pub fn subject(&self) -> &'a str {
        let [subject, _] = self.commits.text_ends[self.at];
        &self.commits.text[self.commits.text_start(self.at)..subject as usize]
    }

    /// Without its final newlines.
    pub fn body(&self) -> &'a str {
        let [subject, body] = self.commits.text_ends[self.at];
        &self.commits.text[subject as usize..body as usize]
    }

    /// Author name and email, committer name and email, as indices into `CommitChunk::names`.
    pub fn people(&self) -> [u16; 4] {
        self.commits.people[self.at]
    }
}

/// One commit with its graph row, borrowed from a `LogStore`.
#[derive(Clone, Copy)]
pub struct LogRow<'a> {
    commit: Commit<'a>,
    graph: &'a RowChunk,
}

impl<'a> Deref for LogRow<'a> {
    type Target = Commit<'a>;

    fn deref(&self) -> &Commit<'a> {
        &self.commit
    }
}

impl<'a> LogRow<'a> {
    /// The node's lane, 0 = leftmost.
    pub fn lane(&self) -> u32 {
        self.graph.rows[self.at].lane
    }

    /// The node's palette index.
    pub fn color(&self) -> u8 {
        self.graph.rows[self.at].color
    }

    /// The number of lanes this row draws in.
    pub fn width(&self) -> u32 {
        self.graph.rows[self.at].width
    }

    /// The lines from the top edge to the center, ordered by `from`.
    pub fn top(&self) -> &'a [GraphSegment] {
        self.graph.half(self.graph.rows[self.at].top)
    }

    /// The lines from the center to the bottom edge: the open lanes, then the node's lines to a merge's other parents.
    pub fn bottom(&self) -> &'a [GraphSegment] {
        self.graph.half(self.graph.rows[self.at].bottom)
    }
}

// MARK: - Commits

/// The commits of consecutive rows, one entry per commit in each list.
#[derive(Default)]
pub struct CommitChunk {
    /// Bytes per hash: 20 or 32.
    hash_len: usize,
    hashes: Vec<u8>,
    /// The parents' hashes of all commits, and where each commit's end in it, in hashes.
    parents: Vec<u8>,
    parent_ends: Vec<u32>,
    /// Author and committer, Unix seconds.
    times: Vec<[i64; 2]>,
    /// Author name and email, committer name and email, as indices into `name_ends`.
    people: Vec<[u16; 4]>,
    /// The different names and emails of this chunk, one after another, and where each ends.
    names: String,
    name_ends: Vec<u32>,
    /// Every subject followed by its body, and where each of the two ends.
    text: String,
    text_ends: Vec<[u32; 2]>,
}

/// Where a list with one end per entry has entry `at`.
fn start(ends: &[u32], at: usize) -> usize {
    if at == 0 { 0 } else { ends[at - 1] as usize }
}

impl CommitChunk {
    pub fn len(&self) -> usize {
        self.times.len()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    pub fn commits(&self) -> impl ExactSizeIterator<Item = Commit<'_>> {
        (0..self.len()).map(|at| self.commit(at))
    }

    /// The different names and emails of these commits; `Commit::people` has their indices.
    pub fn names(&self) -> impl ExactSizeIterator<Item = &str> {
        (0..self.name_ends.len()).map(|id| self.name_at(id as u16))
    }

    fn commit(&self, at: usize) -> Commit<'_> {
        Commit { commits: self, at }
    }

    fn hash(&self, at: usize) -> Oid {
        Oid::from_raw(&self.hashes[at * self.hash_len..][..self.hash_len])
    }

    fn parents(&self, at: usize) -> impl ExactSizeIterator<Item = Oid> + use<'_> {
        let from = start(&self.parent_ends, at) * self.hash_len;
        let to = self.parent_ends[at] as usize * self.hash_len;
        // `max`: a chunk without commits has no hash length.
        self.parents[from..to]
            .chunks_exact(self.hash_len.max(1))
            .map(Oid::from_raw)
    }

    fn name(&self, at: usize, field: usize) -> &str {
        self.name_at(self.people[at][field])
    }

    fn name_at(&self, id: u16) -> &str {
        let id = usize::from(id);
        &self.names[start(&self.name_ends, id)..self.name_ends[id] as usize]
    }

    fn text_start(&self, at: usize) -> usize {
        if at == 0 {
            0
        } else {
            self.text_ends[at - 1][1] as usize
        }
    }

    /// Adds the commit of a record; a record without a hash, parents and both dates is none. The body takes everything
    /// after the ninth separator, so a stray one in a name, email or subject only misplaces text.
    fn push(&mut self, record: &[u8], names: &mut NameIds) {
        if record.len() > MAX_RECORD {
            return;
        }
        let record: Cow<str> = String::from_utf8_lossy(record);
        let mut fields = record.splitn(10, '\u{1f}');
        let mut field = || fields.next();
        let (Some(hash), Some(parents), Some(author_time), Some(committer_time)) =
            (field(), field(), field(), field())
        else {
            return;
        };
        let (Some(hash), Some(author_time), Some(committer_time)) = (
            Oid::from_hex(hash.as_bytes()),
            parse_time(author_time),
            parse_time(committer_time),
        ) else {
            return;
        };
        if self.is_empty() {
            self.hash_len = hash.as_bytes().len();
        }
        // A repository has hashes of one length.
        if hash.as_bytes().len() != self.hash_len {
            return;
        }
        let parents_before = self.parents.len();
        for parent in parents.split(' ').filter(|parent| !parent.is_empty()) {
            match Oid::from_hex(parent.as_bytes()) {
                Some(parent) if parent.as_bytes().len() == self.hash_len => {
                    self.parents.extend_from_slice(parent.as_bytes());
                }
                _ => {
                    self.parents.truncate(parents_before);
                    return;
                }
            }
        }
        self.hashes.extend_from_slice(hash.as_bytes());
        self.parent_ends
            .push((self.parents.len() / self.hash_len) as u32);
        self.times.push([author_time, committer_time]);
        let mut people = [0; 4];
        for column in 0..4 {
            let name = field().unwrap_or("");
            // Most commits have the author as committer, or the people of the commit before.
            let before = self.people.last().map(|before| before[column]);
            let same = (column >= 2).then(|| people[column - 2]);
            people[column] = same
                .into_iter()
                .chain(before)
                .find(|&id| self.name_at(id) == name)
                .unwrap_or_else(|| self.name_id(name, names));
        }
        self.people.push(people);
        self.text.push_str(field().unwrap_or(""));
        let subject_end = self.text.len() as u32;
        self.text.push_str(trim_body(field().unwrap_or("")));
        self.text_ends.push([subject_end, self.text.len() as u32]);
    }

    fn name_id(&mut self, name: &str, ids: &mut NameIds) -> u16 {
        if let Some(&id) = ids.get(name) {
            return id;
        }
        let id = self.name_ends.len() as u16;
        self.names.push_str(name);
        self.name_ends.push(self.names.len() as u32);
        ids.insert(name.into(), id);
        id
    }

    fn is_full(&self, rows: usize) -> bool {
        self.len() >= rows
            || self.text.len() + self.names.len() + self.parents.len() > CHUNK_TEXT_BYTES
    }

    fn shrink(&mut self) {
        self.hashes.shrink_to_fit();
        self.parents.shrink_to_fit();
        self.parent_ends.shrink_to_fit();
        self.times.shrink_to_fit();
        self.people.shrink_to_fit();
        self.names.shrink_to_fit();
        self.name_ends.shrink_to_fit();
        self.text.shrink_to_fit();
        self.text_ends.shrink_to_fit();
    }
}

/// The ids of a chunk's names while it is filled.
type NameIds = HashMap<Box<str>, u16>;

/// A Unix time as git prints it. One that does not fit is cut to the range, never an error.
fn parse_time(text: &str) -> Option<i64> {
    let (sign, digits) = match text.strip_prefix('-') {
        Some(digits) => (-1, digits),
        None => (1, text),
    };
    if digits.is_empty() || !digits.bytes().all(|digit| digit.is_ascii_digit()) {
        return None;
    }
    Some(sign * digits.parse().unwrap_or(i64::MAX))
}

/// Without the final newlines, up to a CRLF: Swift, whose rule this is, reads that as one character.
fn trim_body(mut body: &str) -> &str {
    while let Some(rest) = body.strip_suffix('\n') {
        if rest.ends_with('\r') {
            break;
        }
        body = rest;
    }
    body
}

/// The commits of a version. Chunks differ in length: the first page is one.
#[derive(Clone, Default)]
struct Chunks {
    commits: Vec<Arc<CommitChunk>>,
    /// The first row of each chunk.
    starts: Vec<usize>,
    len: usize,
}

impl Chunks {
    /// The chunk of `row` and its place in it.
    fn locate(&self, row: usize) -> Option<(usize, usize)> {
        if row >= self.len {
            return None;
        }
        let chunk = self.starts.partition_point(|&start| start <= row) - 1;
        Some((chunk, row - self.starts[chunk]))
    }

    fn hash(&self, row: usize) -> Option<Oid> {
        let (chunk, at) = self.locate(row)?;
        Some(self.commits[chunk].hash(at))
    }

    fn push(&mut self, chunk: Arc<CommitChunk>) {
        self.starts.push(self.len);
        self.len += chunk.len();
        self.commits.push(chunk);
    }
}

// MARK: - Index

/// A hash table from commit to row with open addressing. A slot holds the first four bytes of the hash, which also give
/// its place, above the row; the full hash is compared in the chunks.
#[derive(Clone, Default)]
struct HashIndex {
    /// A power of two of them, at most half used.
    slots: Vec<u64>,
    used: usize,
}

const EMPTY: u64 = u64::MAX;

fn tag(hash: &Oid) -> u32 {
    u32::from_le_bytes([hash.bytes[0], hash.bytes[1], hash.bytes[2], hash.bytes[3]])
}

impl HashIndex {
    /// The slot of `hash`, or the empty one where it belongs. There must be slots.
    fn slot(&self, hash: &Oid, chunks: &Chunks) -> usize {
        let mask = self.slots.len() - 1;
        let tag = tag(hash);
        let mut at = tag as usize & mask;
        while self.slots[at] != EMPTY {
            let slot = self.slots[at];
            if (slot >> 32) as u32 == tag && chunks.hash(slot as u32 as usize) == Some(*hash) {
                break;
            }
            at = (at + 1) & mask;
        }
        at
    }

    fn find(&self, hash: &Oid, chunks: &Chunks) -> Option<usize> {
        if self.slots.is_empty() {
            return None;
        }
        let slot = self.slots[self.slot(hash, chunks)];
        (slot != EMPTY).then_some(slot as u32 as usize)
    }

    /// Adds the commits of the last chunk of `chunks`. Of two rows with one hash the later counts.
    fn add_last(&mut self, chunks: &Chunks) {
        let (Some(chunk), Some(&start)) = (chunks.commits.last(), chunks.starts.last()) else {
            return;
        };
        self.reserve(chunk.len());
        for at in 0..chunk.len() {
            let hash = chunk.hash(at);
            let slot = self.slot(&hash, chunks);
            self.used += usize::from(self.slots[slot] == EMPTY);
            self.slots[slot] = u64::from(tag(&hash)) << 32 | (start + at) as u64;
        }
    }

    fn reserve(&mut self, more: usize) {
        let size = ((self.used + more) * 2).next_power_of_two();
        if size <= self.slots.len() {
            return;
        }
        let mut slots = vec![EMPTY; size];
        for &slot in self.slots.iter().filter(|&&slot| slot != EMPTY) {
            let mut at = (slot >> 32) as usize & (size - 1);
            while slots[at] != EMPTY {
                at = (at + 1) & (size - 1);
            }
            slots[at] = slot;
        }
        self.slots = slots;
    }
}

// MARK: - Graph

/// The graph rows of consecutive commits.
#[derive(Default)]
pub struct RowChunk {
    pub rows: Vec<GraphRow>,
    /// The segments of all halves. On a straight stretch equal halves of neighbouring rows are the same ones.
    pub segments: Vec<GraphSegment>,
}

/// `LogRow` has what the fields mean.
#[derive(Clone, Copy)]
pub struct GraphRow {
    pub lane: u32,
    pub width: u32,
    pub top: Half,
    pub bottom: Half,
    pub color: u8,
}

/// A range of `RowChunk::segments`.
#[derive(Clone, Copy, Default)]
pub struct Half {
    pub from: u32,
    pub to: u32,
}

impl RowChunk {
    fn half(&self, half: Half) -> &[GraphSegment] {
        &self.segments[half.from as usize..half.to as usize]
    }

    /// The segments added since `from`, or `known` when they are the same ones.
    fn half_since(&mut self, from: usize, known: Half) -> Half {
        if self.segments[from..] == *self.half(known) {
            self.segments.truncate(from);
            return known;
        }
        Half {
            from: from as u32,
            to: self.segments.len() as u32,
        }
    }
}

/// Which kind of edge a lane is waiting along; when several lanes wait for the same commit, the node continues the most
/// important one, so a branch's first-parent chain keeps its lane and color.
#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Edge {
    FirstParent,
    MergeParent,
}

#[derive(Clone, Copy)]
struct Lane {
    waiting_for: Oid,
    owner: i32,
    color: u8,
    edge: Edge,
}

impl Lane {
    fn segment(&self, shape: SegmentShape, from: usize, to: usize) -> GraphSegment {
        GraphSegment {
            from: from as u32,
            to: to as u32,
            owner: self.owner,
            color: self.color,
            shape,
            dashed: false,
        }
    }
}

/// Lays out the graph as a fold over the commits: lanes are slots waiting for a parent, so each row needs only the open
/// lanes, never the rows above it. Free slots are reused, which keeps the width bounded by the number of branches open
/// at that point.
///
/// A parent that never gets a row (shallow history, a dropped record) keeps its lane open to the end; a duplicate hash
/// is laid out as a new tip.
pub struct Layout {
    lanes: Vec<Option<Lane>>,
    coloring: LaneColoring,
    /// The next color `LaneColoring::Branch` hands out.
    next_color: u8,
    /// Commits laid out so far.
    placed: i32,
    /// The most lanes a row draws in.
    widest: u32,
    /// Scratch space of `place`: the commit's different parents, the lanes it opened, its lines to its other parents.
    parents: Vec<Oid>,
    opened: Vec<usize>,
    outgoing: Vec<GraphSegment>,
}

impl Layout {
    pub fn new(coloring: LaneColoring) -> Self {
        Self {
            lanes: Vec::new(),
            coloring,
            next_color: 0,
            placed: 0,
            widest: 0,
            parents: Vec::new(),
            opened: Vec::new(),
            outgoing: Vec::new(),
        }
    }

    /// The rows of the next `count` commits, in the log's order: `hash` and `parents` give those of the nth.
    pub fn append<P: Iterator<Item = Oid>>(
        &mut self,
        count: usize,
        hash: impl Fn(usize) -> Oid,
        parents: impl Fn(usize) -> P,
    ) -> RowChunk {
        let mut chunk = RowChunk::default();
        chunk.rows.reserve_exact(count);
        chunk.segments.reserve(count);
        for at in 0..count {
            let row = self.place(hash(at), parents(at), &mut chunk);
            chunk.rows.push(row);
        }
        chunk.segments.shrink_to_fit();
        chunk
    }

    fn place(
        &mut self,
        hash: Oid,
        parents: impl Iterator<Item = Oid>,
        out: &mut RowChunk,
    ) -> GraphRow {
        // Lanes waiting for this commit end at its node; the node continues the best of them.
        let mut best: Option<(usize, Lane)> = None;
        for (index, lane) in self.lanes.iter().enumerate() {
            if let Some(lane) = lane
                && lane.waiting_for == hash
                && best.is_none_or(|(_, best)| lane.edge < best.edge)
            {
                best = Some((index, *lane));
            }
        }
        let node = best.map_or_else(|| self.free_slot(), |(index, _)| index);
        let color = match (self.coloring, best) {
            (LaneColoring::Branch, Some((_, lane))) => lane.color,
            _ => self.new_color(node),
        };
        let top_start = out.segments.len();
        for (index, slot) in self.lanes.iter_mut().enumerate() {
            let Some(lane) = slot else { continue };
            if lane.waiting_for != hash {
                out.segments
                    .push(lane.segment(SegmentShape::Straight, index, index));
                continue;
            }
            let shape = if index == node {
                SegmentShape::Straight
            } else {
                SegmentShape::BendIn
            };
            out.segments.push(lane.segment(shape, index, node));
            *slot = None;
        }
        let before = out.rows.last().map_or(Half::default(), |row| row.bottom);
        let top = out.half_since(top_start, before);

        // The first parent continues the node's lane; the others join a lane already waiting for them, or open one.
        self.parents.clear();
        for parent in parents {
            if !self.parents.contains(&parent) {
                self.parents.push(parent);
            }
        }
        self.opened.clear();
        self.outgoing.clear();
        let owner = self.placed;
        for at in 0..self.parents.len() {
            let parent = self.parents[at];
            if at == 0 {
                self.lanes[node] = Some(Lane {
                    waiting_for: parent,
                    owner,
                    color,
                    edge: Edge::FirstParent,
                });
                continue;
            }
            let joined = self
                .lanes
                .iter()
                .position(|lane| lane.is_some_and(|lane| lane.waiting_for == parent));
            let target = joined.unwrap_or_else(|| {
                let target = self.free_slot();
                self.lanes[target] = Some(Lane {
                    waiting_for: parent,
                    owner,
                    color: self.new_color(target),
                    edge: Edge::MergeParent,
                });
                self.opened.push(target);
                target
            });
            if let Some(lane) = self.lanes[target] {
                self.outgoing.push(GraphSegment {
                    owner,
                    ..lane.segment(SegmentShape::BendOut, node, target)
                });
            }
        }
        while let Some(None) = self.lanes.last() {
            self.lanes.pop();
        }

        let bottom_start = out.segments.len();
        for (index, lane) in self.lanes.iter().enumerate() {
            if let Some(lane) = lane
                && !self.opened.contains(&index)
            {
                out.segments
                    .push(lane.segment(SegmentShape::Straight, index, index));
            }
        }
        out.segments.extend_from_slice(&self.outgoing);
        let bottom = out.half_since(bottom_start, top);
        self.placed += 1;

        let highest = out.half(top).iter().chain(out.half(bottom));
        let highest = highest.fold(node as u32, |highest, segment| {
            highest.max(segment.from).max(segment.to)
        });
        let width = highest + 1;
        self.widest = self.widest.max(width);
        GraphRow {
            lane: node as u32,
            width,
            top,
            bottom,
            color,
        }
    }

    /// The leftmost free slot; the slot stays free until it is set.
    fn free_slot(&mut self) -> usize {
        let free = self.lanes.iter().position(Option::is_none);
        free.unwrap_or_else(|| {
            self.lanes.push(None);
            self.lanes.len() - 1
        })
    }

    /// The color of a new line in column `lane`.
    fn new_color(&mut self, lane: usize) -> u8 {
        match self.coloring {
            LaneColoring::Branch => {
                let color = self.next_color;
                self.next_color = (color + 1) % 8;
                color
            }
            LaneColoring::Column => (lane % 10) as u8,
        }
    }
}

// MARK: - Reading

/// Runs `git log` as `LogStore::read` does and hands its commits to `publish` as git writes them, the first `FIRST_PAGE`
/// early. For a caller that keeps the commits itself: they are not indexed or laid out.
pub fn read_commits(
    git: GitCommand,
    order: LogOrder,
    cancel: &CancelToken,
    mut publish: impl FnMut(CommitChunk),
) -> Result<(), GitError> {
    let last = parse_log(git, order, cancel, &mut publish)?;
    if !last.is_empty() {
        publish(last);
    }
    Ok(())
}

/// Hands every full chunk to `full` while git runs, and returns the last one, which may be empty.
fn parse_log(
    mut git: GitCommand,
    order: LogOrder,
    cancel: &CancelToken,
    full: impl FnMut(CommitChunk),
) -> Result<CommitChunk, GitError> {
    git.args
        .extend(log_arguments(order).iter().map(|&argument| argument.into()));
    let mut parser = Parser {
        pending: Vec::new(),
        chunk: CommitChunk::default(),
        names: NameIds::default(),
        chunk_rows: FIRST_PAGE,
        full,
    };
    git.stream(cancel, |source, bytes| {
        if source == Source::Stdout {
            parser.feed(bytes);
        }
    })?;
    Ok(parser.finish())
}

/// Turns git's output into chunks of commits.
struct Parser<F> {
    /// The start of a record whose end has not come yet.
    pending: Vec<u8>,
    /// The chunk being filled, and its names.
    chunk: CommitChunk,
    names: NameIds,
    /// The most rows of the chunk being filled: a page for the first one.
    chunk_rows: usize,
    full: F,
}

impl<F: FnMut(CommitChunk)> Parser<F> {
    fn feed(&mut self, mut bytes: &[u8]) {
        while let Some(end) = bytes.iter().position(|&byte| byte == 0) {
            if self.pending.is_empty() {
                self.record(&bytes[..end]);
            } else {
                let mut record = std::mem::take(&mut self.pending);
                record.extend_from_slice(&bytes[..end]);
                self.record(&record);
                record.clear();
                self.pending = record;
            }
            bytes = &bytes[end + 1..];
        }
        // A record that is too long is dropped, so its rest need not be kept.
        if self.pending.len() <= MAX_RECORD {
            self.pending.extend_from_slice(bytes);
        }
    }

    fn record(&mut self, record: &[u8]) {
        self.chunk.push(record, &mut self.names);
        if self.chunk.is_full(self.chunk_rows) {
            self.chunk_rows = CHUNK_ROWS;
            let chunk = self.take_chunk();
            (self.full)(chunk);
        }
    }

    fn take_chunk(&mut self) -> CommitChunk {
        let mut chunk = std::mem::take(&mut self.chunk);
        self.names.clear();
        chunk.shrink();
        chunk
    }

    fn finish(mut self) -> CommitChunk {
        let last = std::mem::take(&mut self.pending);
        self.chunk.push(&last, &mut self.names);
        self.take_chunk()
    }
}

/// Turns the chunks into versions.
struct Reader<P> {
    start: Instant,
    publish: P,
    timings: LogTimings,
    /// What the versions are made of.
    chunks: Chunks,
    rows: Vec<Arc<RowChunk>>,
    index: HashIndex,
    layout: Layout,
}

impl<P: FnMut(LogStore)> Reader<P> {
    /// Takes a chunk while git still runs; the first one is published.
    fn chunk(&mut self, chunk: CommitChunk) {
        let first = self.chunks.len == 0;
        self.add(chunk);
        if first {
            let version = self.version(self.index.clone(), false);
            self.timings.first_page = Some(self.start.elapsed());
            (self.publish)(version);
        }
    }

    /// Indexes and lays out a chunk.
    fn add(&mut self, chunk: CommitChunk) {
        let chunk = Arc::new(chunk);
        self.chunks.push(chunk.clone());
        let start = Instant::now();
        self.index.add_last(&self.chunks);
        let indexed = Instant::now();
        let rows = self
            .layout
            .append(chunk.len(), |at| chunk.hash(at), |at| chunk.parents(at));
        self.rows.push(Arc::new(rows));
        self.timings.index += indexed - start;
        self.timings.layout += indexed.elapsed();
    }

    fn version(&self, index: HashIndex, is_complete: bool) -> LogStore {
        LogStore(Some(Arc::new(Version {
            chunks: self.chunks.clone(),
            rows: self.rows.clone(),
            index,
            lanes: self.layout.widest,
            is_complete,
        })))
    }

    fn finish(mut self, last: CommitChunk) -> LogTimings {
        if !last.is_empty() {
            self.add(last);
        }
        let index = std::mem::take(&mut self.index);
        let version = self.version(index, true);
        self.timings.total = self.start.elapsed();
        (self.publish)(version);
        self.timings
    }
}
