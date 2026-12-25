//! The commit history as versions: the commits, an index of their hashes and the graph.
//!
//! A `LogStore` is one immutable version. A read publishes the first commits while git still runs, then the whole log; a
//! reload makes a new version from an old one and the new commits. The versions share their commits and rows in chunks of
//! a few thousand, so a later version copies little.
//!
//! Commits and graph rows are separate chunks: a reload can keep the commits it has and lay out the rows again.

use std::hash::{BuildHasher, RandomState};
use std::ops::Deref;
use std::sync::mpsc::{Receiver, channel};
use std::sync::{Arc, OnceLock};
use std::thread;
use std::time::{Duration, Instant};

use crate::base::ids::Oid;
use crate::graph::reach::{Cancelled, History, LaneRow, ParentPositions};
use crate::graph::{
    GraphRow, GraphSegment, LaneColoring, Layout, LayoutError, LayoutOptions, RowChunk,
    SyntheticRow,
};
use crate::process::{CancelToken, GitCommand, GitError};
use crate::read::log::{
    Commit, CommitChunk, LogOrder, LogQuery, chunks_of, merge_by_date, new_commits, parse_log,
    tips, tips_adding,
};

/// The rows of the first version, published before git has finished.
pub const FIRST_PAGE: usize = 500;

/// What the graph draws besides the commits, and how.
#[derive(Clone, Debug)]
pub struct LayoutInput {
    pub coloring: LaneColoring,
    /// As in `LayoutOptions`.
    pub pinned: Vec<Oid>,
    /// As in `LayoutOptions`.
    pub max_lanes: Option<usize>,
    /// The rows above all commits: the WIP row.
    pub top: Vec<SyntheticRow>,
    /// The rows that hang above their base: stashes, the other worktrees' changes.
    pub hung: Vec<SyntheticRow>,
}

/// Which list of the `LayoutInput` a row comes from.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SyntheticList {
    Top,
    Hung,
}

/// A laid-out row that is no commit.
#[derive(Clone, Copy)]
pub struct PlacedRow<'a> {
    pub list: SyntheticList,
    /// Its place in that list.
    pub number: usize,
    /// The commit it sits right above.
    pub above: usize,
    pub row: GraphRow,
    /// Has the segments of `row`.
    pub chunk: &'a RowChunk,
}

/// Why there is no new version. A cancel is always `GitError::Cancelled`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum LogError<E> {
    Git(GitError),
    /// As in `LayoutError`.
    TooWide {
        lanes: usize,
    },
    /// What kept the caller from giving a `LayoutInput`.
    Input(E),
}

impl<E> LogError<E> {
    /// A cancel ends the caller's own reads too, so what they fail with then says nothing.
    fn input(error: E, cancel: &CancelToken) -> Self {
        if cancel.is_cancelled() {
            return Self::Git(GitError::Cancelled);
        }
        Self::Input(error)
    }
}

impl<E> From<GitError> for LogError<E> {
    fn from(error: GitError) -> Self {
        Self::Git(error)
    }
}

impl<E> From<LayoutError> for LogError<E> {
    fn from(error: LayoutError) -> Self {
        match error {
            LayoutError::Cancelled => Self::Git(GitError::Cancelled),
            LayoutError::TooWide { lanes } => Self::TooWide { lanes },
        }
    }
}

/// How long a read took, for the performance gate.
#[derive(Clone, Copy, Debug, Default)]
pub struct LogTimings {
    pub total: Duration,
    /// From the start to the published first page; `None` when the log is shorter than one.
    pub first_page: Option<Duration>,
    /// With the search for the tips.
    pub index: Duration,
    pub layout: Duration,
}

/// One immutable version of a history. Clones are the same version. Reading it takes no lock and works from any thread.
/// Dropping the last clone returns at once: the memory that no other version shares is freed on a background thread.
#[derive(Clone)]
pub struct LogStore(
    /// Set until `drop`.
    Option<Arc<Version>>,
);

struct Version {
    commits: Commits,
    graph: Graph,
    /// The commits that no other one has as a parent; empty until the log is complete.
    tips: Vec<Oid>,
    order: LogOrder,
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
    fn new(version: Version) -> Self {
        Self(Some(Arc::new(version)))
    }

    fn version(&self) -> &Version {
        self.0.as_ref().expect("set until drop")
    }

    /// Runs `git log` for `query` (the `args` of `git` come first, e.g. `-c` options), indexes its commits and lays them
    /// out. `layout` runs meanwhile on a thread of its own, so the caller can read there what the graph shows besides the
    /// commits. The first version comes as soon as the first commits and the input are there, with all commits read until
    /// then; none when git has ended by then. The complete one comes last.
    ///
    /// The read ends only after `layout` has: that must end by itself on a cancel, and run its own commands with another
    /// token than `cancel`.
    pub fn read<E: Send>(
        git: GitCommand,
        query: &LogQuery,
        layout: impl FnOnce() -> Result<LayoutInput, E> + Send,
        cancel: &CancelToken,
        publish: impl FnMut(Self),
    ) -> Result<LogTimings, LogError<E>> {
        let mut reader = Reader {
            start: Instant::now(),
            order: query.order,
            publish,
            timings: LogTimings::default(),
            commits: Commits::default(),
            graph: None,
            has_ended: false,
        };
        let (events, received) = channel();
        let input_events = events.clone();
        // What stops git here is no cancel of the caller's.
        cancel.with_child(|stop| {
            thread::scope(|scope| {
                // Whether the read fails, is done or panics.
                let _stop = CancelOnDrop(stop);
                let run_git = move || {
                    let publish = |chunk| drop(events.send(Event::Chunk(chunk)));
                    let last = parse_log(git, query.arguments(), FIRST_PAGE, stop, publish);
                    let _ = events.send(Event::End(last));
                };
                let run_layout = move || drop(input_events.send(Event::Input(layout())));
                let named = |name: &str| thread::Builder::new().name(name.into());
                named("histq-log-git")
                    .spawn_scoped(scope, run_git)
                    .and_then(|_| named("histq-log-input").spawn_scoped(scope, run_layout))
                    .map_err(|error| GitError::LaunchFailed(error.to_string()))?;
                reader.read(&received, cancel)
            })
        })?;
        Ok(reader.timings)
    }

    /// The version after this one, from the commits that are new since; `None` when it takes a whole `read`: this one is
    /// not complete or has another order, or the new commits cannot be proven to be the whole difference (`new_commits`,
    /// which says what `git` is). `query` must have the same hidden refs as the read had.
    ///
    /// By branch the new commits come on top, not always where `git log` has them; by date they are merged in as
    /// `merge_by_date` says. `layout` is only called with the new commits read.
    pub fn reload<E>(
        &self,
        git: impl FnMut() -> GitCommand,
        query: &LogQuery,
        layout: impl FnOnce() -> Result<LayoutInput, E>,
        cancel: &CancelToken,
    ) -> Result<Option<Self>, LogError<E>> {
        let old = self.version();
        if !old.is_complete || query.order != old.order {
            return Ok(None);
        }
        let tips: Vec<_> = old.tips.iter().map(Oid::to_string).collect();
        let mut new = Chunks::default();
        if !new_commits(git, query, &tips, cancel, |chunk| new.push(Arc::new(chunk)))? {
            return Ok(None);
        }
        let hashes: Vec<_> = new.commits().map(|commit| commit.hash()).collect();
        // A repository has hashes of one length.
        let is_new = |hash: &Oid| {
            hash.as_bytes().len() == old.tips[0].as_bytes().len()
                && old.commits.find(hash).is_none()
        };
        if !hashes.iter().all(is_new) {
            return Ok(None);
        }
        let input = layout().map_err(|error| LogError::input(error, cancel))?;

        let commits = if hashes.is_empty() {
            old.commits.clone()
        } else {
            let above = match old.order {
                LogOrder::Branch => vec![0; hashes.len()],
                LogOrder::Date => old.commits.places_by_date(&new),
            };
            Commits::new(old.commits.chunks.with(&new, &above))
        };
        let parents = new.commits().flat_map(|commit| commit.parents());
        let tips = tips_adding(&hashes, parents, &old.tips);
        let candidates = [&hashes[..], &old.tips].concat();
        let version = Version {
            graph: commits.lay_out(input, true, cancel)?,
            commits,
            tips: tips.into_iter().map(|at| candidates[at]).collect(),
            order: old.order,
            is_complete: true,
        };
        Ok(Some(Self::new(version)))
    }

    /// This version with its rows laid out anew. A row at the top whose base a complete log does not have gets no line.
    pub fn lay_out(&self, input: LayoutInput, cancel: &CancelToken) -> Result<Self, LayoutError> {
        let version = self.version();
        Ok(Self::new(Version {
            graph: version
                .commits
                .lay_out(input, version.is_complete, cancel)?,
            commits: version.commits.clone(),
            tips: version.tips.clone(),
            order: version.order,
            is_complete: version.is_complete,
        }))
    }

    /// The number of commits.
    pub fn len(&self) -> usize {
        self.version().commits.chunks.len
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// False for a first page: more commits follow.
    pub fn is_complete(&self) -> bool {
        self.version().is_complete
    }

    /// The most lanes a row draws in, the synthetic ones included.
    pub fn lanes(&self) -> u32 {
        self.version().graph.lanes
    }

    pub fn row(&self, row: usize) -> Option<LogRow<'_>> {
        let version = self.version();
        let (chunk, at) = version.commits.chunks.locate(row)?;
        Some(LogRow {
            commit: version.commits.chunks.list[chunk].commit(at),
            graph: &version.graph.rows[chunk],
            at,
        })
    }

    /// The row of a commit.
    pub fn find(&self, hash: &Oid) -> Option<usize> {
        self.version().commits.find(hash)
    }

    pub fn hash(&self, row: usize) -> Option<Oid> {
        self.version().commits.chunks.hash(row)
    }

    /// The commits in log order. Versions share the chunks that no new commit went into.
    pub fn chunks(&self) -> &[Arc<CommitChunk>] {
        &self.version().commits.chunks.list
    }

    /// The commits that no other one has as a parent, which the next `reload` starts from; empty for a first page.
    pub fn tips(&self) -> &[Oid] {
        &self.version().tips
    }

    /// The parents of every commit as rows, for a question that walks the whole log. A complete read has made them.
    /// After a reload the first call does, for every version with the same commits; only then does a cancel matter.
    pub fn parent_rows(&self, cancel: &CancelToken) -> Result<ParentPositions<'_>, Cancelled> {
        self.version().commits.parent_rows(cancel)
    }

    /// The commits of the lane that commit `at` is in, for `lane_line`; none outside the log.
    pub fn lane(&self, at: usize, cancel: &CancelToken) -> Result<Vec<LaneRow>, Cancelled> {
        let Some(lane) = self.row(at).map(|row| row.lane()) else {
            return Ok(Vec::new());
        };
        let Version { commits, graph, .. } = self.version();
        let parents = commits.parent_rows(cancel)?;
        let rows = graph.rows.iter().flat_map(|chunk| &chunk.rows);
        let rows = rows.enumerate().filter(|(_, row)| row.lane == lane);
        let rows = rows.filter_map(|(at, _)| {
            Some(LaneRow {
                at: at as u32,
                indexed_at: commits.indexed_row(at)? as u32,
                first_parent: parents.parents(at).next().flatten().map(|at| at as u32),
            })
        });
        Ok(rows.collect())
    }

    /// The rows above the first commit: those of `LayoutInput::top`, then in a complete log the hung ones whose base it
    /// does not have.
    pub fn top_rows(&self) -> impl Iterator<Item = PlacedRow<'_>> {
        let graph = &self.version().graph;
        let place = |list, number, row: &GraphRow, chunk| PlacedRow {
            list,
            number,
            above: 0,
            row: *row,
            chunk,
        };
        let top = graph.top.rows.iter().enumerate();
        let top = top.map(move |(number, row)| place(SyntheticList::Top, number, row, &*graph.top));
        let left = graph.left_numbers.iter().zip(&graph.left.rows);
        top.chain(left.map(move |(&number, row)| {
            place(SyntheticList::Hung, number as usize, row, &graph.left)
        }))
    }

    /// The hung rows that sit above their base, top first.
    pub fn hung_rows(&self) -> impl Iterator<Item = PlacedRow<'_>> {
        self.version().graph.rows.iter().flat_map(|chunk| {
            chunk.hung.iter().map(|hung| PlacedRow {
                list: SyntheticList::Hung,
                number: hung.number as usize,
                above: hung.above as usize,
                row: hung.row,
                chunk,
            })
        })
    }
}

impl History for LogStore {
    fn count(&self) -> usize {
        self.len()
    }

    /// Does not make the parents' rows: a short walk is not worth them.
    fn parents(&self, at: usize) -> impl Iterator<Item = Option<usize>> {
        let commits = &self.version().commits;
        let made = commits.parents.get().map(|parents| parents.of(at));
        let found = made.is_none().then(|| commits.find_parents(at));
        let made = made.unwrap_or_default().iter();
        let made = made.map(|&parent| usize::try_from(parent).ok());
        made.chain(found.into_iter().flatten())
    }
}

/// One commit with its graph row, borrowed from a `LogStore`.
#[derive(Clone, Copy)]
pub struct LogRow<'a> {
    commit: Commit<'a>,
    graph: &'a RowChunk,
    at: usize,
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

/// The commits of a version. Chunks differ in length: the first page is one.
#[derive(Clone, Default)]
struct Chunks {
    list: Vec<Arc<CommitChunk>>,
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
        Some(self.list[chunk].hash(at))
    }

    fn push(&mut self, chunk: Arc<CommitChunk>) {
        self.starts.push(self.len);
        self.len += chunk.len();
        self.list.push(chunk);
    }

    fn commits(&self) -> impl Iterator<Item = Commit<'_>> {
        self.list.iter().flat_map(|chunk| chunk.commits())
    }

    /// These commits with new ones, each right above the old row in `above`, which increases. A chunk that gets none is
    /// shared, the others are made anew with what they get.
    fn with(&self, new: &Self, above: &[usize]) -> Self {
        let mut result = Self::default();
        let mut new = new.commits().zip(above).peekable();
        for (at, (chunk, &start)) in self.list.iter().zip(&self.starts).enumerate() {
            let is_last = at + 1 == self.list.len();
            let end = start + chunk.len();
            let mut commits = Vec::new();
            let mut rest = start;
            while let Some((commit, &above)) = new.next_if(|&(_, &above)| above < end || is_last) {
                commits.extend((rest..above).map(|row| chunk.commit(row - start)));
                commits.push(commit);
                rest = above;
            }
            if commits.is_empty() {
                result.push(chunk.clone());
                continue;
            }
            commits.extend((rest..end).map(|row| chunk.commit(row - start)));
            for chunk in chunks_of(&commits) {
                result.push(Arc::new(chunk));
            }
        }
        result
    }
}

/// Commits and where each is.
#[derive(Clone, Default)]
struct Commits {
    chunks: Chunks,
    index: Arc<HashIndex>,
    /// Shared by all versions with exactly these commits. Empty until a question about the whole log needs them.
    parents: Arc<OnceLock<ParentRows>>,
}

impl Commits {
    fn new(chunks: Chunks) -> Self {
        let mut index = HashIndex::default();
        index.reserve(chunks.len);
        for chunk in 0..chunks.list.len() {
            index.add(chunk, &chunks);
        }
        Self {
            chunks,
            index: Arc::new(index),
            parents: Arc::default(),
        }
    }

    fn push(&mut self, chunk: Arc<CommitChunk>) {
        self.chunks.push(chunk);
        // Those of a published version stay: they lack the new commits.
        self.parents = Arc::default();
        // Copies it when a published version has it.
        Arc::make_mut(&mut self.index).add(self.chunks.list.len() - 1, &self.chunks);
    }

    fn find(&self, hash: &Oid) -> Option<usize> {
        self.index.find(hash, &self.chunks)
    }

    /// Where each of the `new` commits goes in date order, as `merge_by_date` gives it.
    fn places_by_date(&self, new: &Chunks) -> Vec<usize> {
        let new: Vec<_> = new.commits().collect();
        let times: Vec<_> = new.iter().map(|commit| commit.committer_time()).collect();
        let parents = |at: usize| new[at].parents().filter_map(|parent| self.find(&parent));
        let old_times = self.chunks.commits().map(|commit| commit.committer_time());
        merge_by_date(&times, parents, self.chunks.len, old_times)
    }

    fn lay_out(
        &self,
        input: LayoutInput,
        is_complete: bool,
        cancel: &CancelToken,
    ) -> Result<Graph, LayoutError> {
        let mut graph = GraphLayout::new(input, is_complete.then_some(self))?;
        for chunk in &self.chunks.list {
            graph.add(chunk, cancel)?;
        }
        if is_complete {
            graph.finish()
        } else {
            Ok(graph.graph)
        }
    }

    /// Makes the parents' rows on the way: finding them is nearly all of the work.
    fn tips(&self, cancel: &CancelToken) -> Result<Vec<Oid>, Cancelled> {
        let tips = tips(&self.parent_rows(cancel)?).into_iter();
        Ok(tips.filter_map(|row| self.chunks.hash(row)).collect())
    }

    fn find_parents(&self, at: usize) -> impl Iterator<Item = Option<usize>> {
        let place = self.chunks.locate(at).into_iter();
        let parents = place.flat_map(|(chunk, at)| self.chunks.list[chunk].parents(at));
        parents.map(|parent| self.find(&parent))
    }

    fn parent_rows(&self, cancel: &CancelToken) -> Result<ParentPositions<'_>, Cancelled> {
        let made = match self.parents.get() {
            Some(made) => made,
            None => {
                // Not inside of the cell: that could not be cancelled, and a second thread would wait.
                let new = ParentRows::new(self, cancel)?;
                self.parents.get_or_init(|| new)
            }
        };
        Ok(ParentPositions {
            starts: &made.starts,
            parents: &made.parents,
        })
    }

    /// The row that `find` gives for the commit at `row`: the same, unless the log lists its hash twice.
    fn indexed_row(&self, row: usize) -> Option<usize> {
        if self.index.used == self.chunks.len {
            return Some(row);
        }
        self.find(&self.chunks.hash(row)?)
    }
}

/// The parents of every commit, as `ParentPositions` has them.
struct ParentRows {
    starts: Vec<u32>,
    parents: Vec<i32>,
}

impl ParentRows {
    /// Looks for a cancel after so many parents, which take about 0.5 ms.
    const CHECKED: usize = 4096;

    fn new(commits: &Commits, cancel: &CancelToken) -> Result<Self, Cancelled> {
        let chunks = &commits.chunks;
        let count = chunks.list.iter().map(|chunk| chunk.parent_count()).sum();
        let mut starts = Vec::with_capacity(chunks.len + 1);
        let mut parents = Vec::with_capacity(count);
        starts.push(0);
        for chunk in &chunks.list {
            for at in 0..chunk.len() {
                for parent in chunk.parents(at) {
                    if parents.len().is_multiple_of(Self::CHECKED) && cancel.is_cancelled() {
                        return Err(Cancelled);
                    }
                    parents.push(commits.find(&parent).map_or(-1, |row| row as i32));
                }
                starts.push(parents.len() as u32);
            }
        }
        Ok(Self { starts, parents })
    }

    /// None for a row over the end.
    fn of(&self, at: usize) -> &[i32] {
        let rest = self.starts.get(at..).unwrap_or_default();
        let Some(&[start, end]) = rest.first_chunk() else {
            return &[];
        };
        &self.parents[start as usize..end as usize]
    }
}

/// A hash table from commit to row with open addressing. A slot holds the first four bytes of the hash, which also give
/// its place, above the row; the full hash is compared in the chunks.
#[derive(Clone)]
struct HashIndex {
    /// A power of two of them, at most half used.
    slots: Vec<u64>,
    used: usize,
    /// Odd and random: else a repository could have hashes made to share a place, and each would walk past all others.
    multiplier: u64,
}

impl Default for HashIndex {
    fn default() -> Self {
        Self {
            slots: Vec::new(),
            used: 0,
            multiplier: RandomState::new().hash_one(0) | 1,
        }
    }
}

const EMPTY: u64 = u64::MAX;

impl HashIndex {
    /// Where the search for `tag` starts among `count` slots: the high bits of the product, on which all bits of the tag
    /// have a say.
    fn place(&self, tag: u32, count: usize) -> usize {
        let product = u64::from(tag).wrapping_mul(self.multiplier);
        // In two steps, for a single slot takes none of the 64 bits.
        (product >> (count as u64).leading_zeros() >> 1) as usize
    }

    /// The slot of `hash`, or the empty one where it belongs. There must be slots.
    fn slot(&self, hash: &Oid, chunks: &Chunks) -> usize {
        let mask = self.slots.len() - 1;
        let tag = hash.tag();
        let mut at = self.place(tag, self.slots.len());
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

    /// Adds the commits of one chunk of `chunks`. Of two rows with one hash the later counts.
    fn add(&mut self, chunk: usize, chunks: &Chunks) {
        let (chunk, start) = (&chunks.list[chunk], chunks.starts[chunk]);
        self.reserve(chunk.len());
        for at in 0..chunk.len() {
            let hash = chunk.hash(at);
            let slot = self.slot(&hash, chunks);
            self.used += usize::from(self.slots[slot] == EMPTY);
            self.slots[slot] = u64::from(hash.tag()) << 32 | (start + at) as u64;
        }
    }

    fn reserve(&mut self, more: usize) {
        let size = ((self.used + more) * 2).next_power_of_two();
        if size <= self.slots.len() {
            return;
        }
        let mut slots = vec![EMPTY; size];
        for &slot in self.slots.iter().filter(|&&slot| slot != EMPTY) {
            let mut at = self.place((slot >> 32) as u32, size);
            while slots[at] != EMPTY {
                at = (at + 1) & (size - 1);
            }
            slots[at] = slot;
        }
        self.slots = slots;
    }
}

// MARK: - Graph

/// The rows of a version.
#[derive(Clone, Default)]
struct Graph {
    top: Arc<RowChunk>,
    /// Like the chunks of the commits.
    rows: Vec<Arc<RowChunk>>,
    /// The hung rows whose base a complete log does not have, and their numbers.
    left: Arc<RowChunk>,
    left_numbers: Vec<u32>,
    lanes: u32,
}

/// Lays out a `Graph`.
struct GraphLayout {
    layout: Layout,
    /// As it was below the top rows. The rows that are left are laid out with it: they open no lane, so the commits' rows
    /// stay as they are.
    below_top: Layout,
    hung: Vec<SyntheticRow>,
    graph: Graph,
}

impl GraphLayout {
    /// `complete`: the whole log, when that is known already.
    fn new(mut input: LayoutInput, complete: Option<&Commits>) -> Result<Self, LayoutError> {
        for row in &mut input.top {
            // Its line would run to the end.
            row.base = row
                .base
                .filter(|base| complete.is_none_or(|commits| commits.find(base).is_some()));
        }
        let mut layout = Layout::new(LayoutOptions {
            coloring: input.coloring,
            pinned: input.pinned,
            max_lanes: input.max_lanes,
        });
        let top = layout.append_synthetic(&input.top)?;
        let below_top = layout.clone();
        layout.hang(&input.hung);
        let graph = Graph {
            top: Arc::new(top),
            lanes: layout.widest(),
            ..Graph::default()
        };
        Ok(Self {
            layout,
            below_top,
            hung: input.hung,
            graph,
        })
    }

    fn add(&mut self, chunk: &CommitChunk, cancel: &CancelToken) -> Result<(), LayoutError> {
        let (hash, parents) = (|at| chunk.hash(at), |at| chunk.parents(at));
        let rows = self.layout.append(chunk.len(), hash, parents, cancel)?;
        self.graph.rows.push(Arc::new(rows));
        self.graph.lanes = self.layout.widest();
        Ok(())
    }

    /// The rows of the complete log.
    fn finish(mut self) -> Result<Graph, LayoutError> {
        self.graph.left_numbers = self.layout.waiting();
        let numbers = self.graph.left_numbers.iter();
        let rows = numbers.map(|&number| SyntheticRow {
            base: None,
            ..self.hung[number as usize]
        });
        let rows: Vec<_> = rows.collect();
        self.graph.left = Arc::new(self.below_top.append_synthetic(&rows)?);
        self.graph.lanes = self.graph.lanes.max(self.below_top.widest());
        Ok(self.graph)
    }
}

// MARK: - Reading

struct CancelOnDrop<'a>(&'a CancelToken);

impl Drop for CancelOnDrop<'_> {
    fn drop(&mut self) {
        self.0.cancel();
    }
}

enum Event<E> {
    Chunk(CommitChunk),
    /// Git has ended; the commits left over, which may be none.
    End(Result<CommitChunk, GitError>),
    Input(Result<LayoutInput, E>),
}

/// Turns the events of a read into versions.
struct Reader<P> {
    start: Instant,
    order: LogOrder,
    publish: P,
    timings: LogTimings,
    commits: Commits,
    /// Of all `commits`; `None` until the input is there.
    graph: Option<GraphLayout>,
    has_ended: bool,
}

impl<P: FnMut(LogStore)> Reader<P> {
    fn read<E>(
        &mut self,
        events: &Receiver<Event<E>>,
        cancel: &CancelToken,
    ) -> Result<(), LogError<E>> {
        // They stop early only when a thread panicked, which the end of the scope passes on.
        for event in events {
            match event {
                Event::Chunk(chunk) => self.add(chunk, cancel)?,
                Event::End(last) => {
                    self.has_ended = true;
                    let last = last?;
                    if !last.is_empty() {
                        self.add(last, cancel)?;
                    }
                }
                Event::Input(input) => {
                    let input = input.map_err(|error| LogError::input(error, cancel))?;
                    let start = Instant::now();
                    let mut graph = GraphLayout::new(input, None)?;
                    for chunk in &self.commits.chunks.list {
                        graph.add(chunk, cancel)?;
                    }
                    self.graph = Some(graph);
                    self.timings.layout += start.elapsed();
                }
            }
            let Some(graph) = &self.graph else { continue };
            if self.has_ended {
                return Ok(self.finish(cancel)?);
            }
            if self.timings.first_page.is_none() && self.commits.chunks.len > 0 {
                let graph = graph.graph.clone();
                self.timings.first_page = Some(self.start.elapsed());
                self.publish(self.commits.clone(), graph, Vec::new(), false);
            }
        }
        Ok(())
    }

    /// Indexes a chunk, and lays it out when that is possible.
    fn add(&mut self, chunk: CommitChunk, cancel: &CancelToken) -> Result<(), LayoutError> {
        let chunk = Arc::new(chunk);
        let start = Instant::now();
        self.commits.push(chunk.clone());
        let indexed = Instant::now();
        self.timings.index += indexed - start;
        if let Some(graph) = &mut self.graph {
            graph.add(&chunk, cancel)?;
        }
        self.timings.layout += indexed.elapsed();
        Ok(())
    }

    fn finish(&mut self, cancel: &CancelToken) -> Result<(), LayoutError> {
        let Some(graph) = self.graph.take() else {
            return Ok(());
        };
        let graph = graph.finish()?;
        let commits = std::mem::take(&mut self.commits);
        let start = Instant::now();
        let tips = commits.tips(cancel).map_err(|_| LayoutError::Cancelled)?;
        self.timings.index += start.elapsed();
        self.timings.total = self.start.elapsed();
        self.publish(commits, graph, tips, true);
        Ok(())
    }

    fn publish(&mut self, commits: Commits, graph: Graph, tips: Vec<Oid>, is_complete: bool) {
        (self.publish)(LogStore::new(Version {
            commits,
            graph,
            tips,
            order: self.order,
            is_complete,
        }));
    }
}
