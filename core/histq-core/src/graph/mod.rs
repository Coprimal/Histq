//! The commit graph: lays out lanes and lines (here), and tells what a branch, a worktree or a line reaches (`reach`).

pub mod reach;

use std::collections::{HashMap, HashSet};
use std::{error, fmt};

use crate::base::ids::Oid;
use crate::process::CancelToken;

/// The color of a stash row, another worktree's WIP row, and their lines to their base: outside every lane palette (the
/// apps draw it grey), so such a row never takes a branch's color, and the commit it hangs from never takes the row's.
pub const STASH_COLOR: u8 = 10;

/// A merge with more parents looks their lanes up in a map; for the usual 2 or 3 a scan is faster.
const SMALL_MERGE: usize = 8;

/// The commits between two looks at the cancel token; a row with more than `WIDE` lanes looks each time.
const COMMITS_PER_CHECK: usize = 4096;
const WIDE: usize = 1024;

/// How lanes get their palette index.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LaneColoring {
    /// Each new line takes the next of 8 colors in turn and keeps it to its end, whatever its column.
    Branch,
    /// A line takes its column's color, `lane % 10`.
    Column,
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
    /// The row of the commit the line leaves from; -1 for a line of a synthetic row. A merge's line that joins a lane
    /// already waiting for the same parent keeps that lane's owner below the join.
    pub owner: i32,
    /// The palette index.
    pub color: u8,
    pub shape: SegmentShape,
    /// The line between a synthetic row and its base.
    pub dashed: bool,
}

/// The rows of one `append`.
#[derive(Default)]
pub struct RowChunk {
    /// One per commit, or per synthetic row given.
    pub rows: Vec<GraphRow>,
    /// The hung rows whose base is one of these commits, top first.
    pub hung: Vec<HungRow>,
    /// The segments of all halves. On a straight stretch equal halves of neighbouring rows are the same ones.
    pub segments: Vec<GraphSegment>,
}

/// `log_store::LogRow` has what the fields mean.
#[derive(Clone, Copy)]
pub struct GraphRow {
    pub lane: u32,
    pub width: u32,
    pub top: Half,
    pub bottom: Half,
    pub color: u8,
}

/// A synthetic row laid out right above its base commit.
#[derive(Clone, Copy)]
pub struct HungRow {
    /// The base's place among all commits the layout was fed.
    pub above: u32,
    /// Its place among all rows hung on the layout.
    pub number: u32,
    pub row: GraphRow,
}

/// A range of `RowChunk::segments`.
#[derive(Clone, Copy, Default)]
pub struct Half {
    pub from: u32,
    pub to: u32,
}

impl RowChunk {
    pub fn half(&self, half: Half) -> &[GraphSegment] {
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

    /// The segments added since `from` are the row's bottom half.
    fn row(&mut self, lane: usize, color: u8, top: Half, from: usize) -> GraphRow {
        let bottom = self.half_since(from, top);
        let segments = self.half(top).iter().chain(self.half(bottom));
        let highest = segments.fold(lane as u32, |highest, segment| {
            highest.max(segment.from).max(segment.to)
        });
        GraphRow {
            lane: lane as u32,
            width: highest + 1,
            top,
            bottom,
            color,
        }
    }

    /// Adds a straight segment for every open lane but the `skipped` ones, which are in order.
    fn add_open_lanes(&mut self, lanes: &[Option<Lane>], mut skipped: &[usize]) {
        for (index, lane) in lanes.iter().enumerate() {
            let Some(lane) = lane else { continue };
            if let [next, rest @ ..] = skipped
                && *next == index
            {
                skipped = rest;
                continue;
            }
            self.segments
                .push(lane.segment(SegmentShape::Straight, index, index));
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SyntheticKind {
    /// This worktree's changes.
    Wip,
    Stash,
    /// Another worktree's changes.
    WorktreeWip,
}

/// A row that is no commit, on a lane that leads to its base. The host knows it by its place in the list it gave.
#[derive(Clone, Copy, Debug)]
pub struct SyntheticRow {
    pub kind: SyntheticKind,
    /// The commit the row hangs from (HEAD, the stash's base, the worktree's HEAD); `None` in an unborn repo.
    pub base: Option<Oid>,
}

/// Which kind of edge a lane is waiting along; when several lanes wait for the same commit, the node continues the most
/// important one, so a branch's first-parent chain keeps its lane and color.
#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum Edge {
    FirstParent,
    MergeParent,
    Synthetic,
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
            dashed: self.edge == Edge::Synthetic,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum LayoutError {
    Cancelled,
    /// A row needs this many lanes, more than `LayoutOptions::max_lanes`.
    TooWide {
        lanes: usize,
    },
}

impl fmt::Display for LayoutError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::Cancelled => f.write_str("cancelled"),
            Self::TooWide { lanes } => write!(f, "the graph needs {lanes} lanes"),
        }
    }
}

impl error::Error for LayoutError {}

#[derive(Clone, Debug)]
pub struct LayoutOptions {
    pub coloring: LaneColoring,
    /// The tips of the pinned branches: each tip and its first-parent chain take the lane of its place here, and every
    /// other line goes right of them. A tip that never comes leaves its lane empty.
    pub pinned: Vec<Oid>,
    /// Bounds the time and memory a hostile repository can take: every row has a segment for each open lane. Only the
    /// Windows app has a limit.
    pub max_lanes: Option<usize>,
}

/// Lays out the graph as a fold over the commits: lanes are slots waiting for a parent, so each row needs only the open
/// lanes, never the rows above it. Free slots are reused, which keeps the width bounded by the number of branches open
/// at that point.
///
/// Feed the synthetic rows at the top first, hang the ones that sit above their base, then feed the commits in order, in
/// parts of any size. A clone can be resumed on its own. After an error the state is half-way through a row or a part:
/// drop it.
///
/// A parent that never gets a row (shallow history, a dropped record, a synthetic row fed after its base) keeps its lane
/// open to the end; a duplicate hash is laid out as a new tip.
#[derive(Clone)]
pub struct Layout {
    lanes: Vec<Option<Lane>>,
    coloring: LaneColoring,
    max_lanes: usize,
    /// Lanes `0..reserved` are kept for the pinned branches' first-parent chains.
    reserved: usize,
    /// Each pinned tip's lane, until the tip is laid out.
    pins: HashMap<Oid, usize>,
    /// The next color `LaneColoring::Branch` hands out.
    next_color: u8,
    /// Commits laid out so far.
    placed: i32,
    /// The most lanes a row draws in.
    widest: u32,
    /// Rows hung so far.
    hung: u32,
    /// The hung rows whose base has not come yet, with their numbers, by base; and the numbers of those without one.
    waiting: HashMap<Oid, Vec<(u32, SyntheticRow)>>,
    without_base: Vec<u32>,
    /// Scratch space of `place`: the commit's different parents, the lanes it opened, its lines to its other parents.
    parents: Vec<Oid>,
    opened: Vec<usize>,
    outgoing: Vec<GraphSegment>,
}

impl Layout {
    pub fn new(options: LayoutOptions) -> Self {
        let mut pins = HashMap::new();
        for (lane, &tip) in options.pinned.iter().enumerate() {
            pins.entry(tip).or_insert(lane);
        }
        Self {
            lanes: Vec::new(),
            coloring: options.coloring,
            max_lanes: options.max_lanes.unwrap_or(usize::MAX),
            reserved: options.pinned.len(),
            pins,
            next_color: 0,
            placed: 0,
            widest: 0,
            hung: 0,
            waiting: HashMap::new(),
            without_base: Vec::new(),
            parents: Vec::new(),
            opened: Vec::new(),
            outgoing: Vec::new(),
        }
    }

    /// The most lanes a row draws in so far.
    pub fn widest(&self) -> u32 {
        self.widest
    }

    /// Hangs rows above their base: `append` lays each out right before that commit, in the order given.
    pub fn hang(&mut self, rows: &[SyntheticRow]) {
        for &row in rows {
            match row.base {
                Some(base) => self.waiting.entry(base).or_default().push((self.hung, row)),
                None => self.without_base.push(self.hung),
            }
            self.hung += 1;
        }
    }

    /// The numbers of the hung rows whose base has not come yet, or that have none, in the order they were hung.
    pub fn waiting(&self) -> Vec<u32> {
        let with_base = self.waiting.values().flatten().map(|&(number, _)| number);
        let mut numbers: Vec<_> = with_base.chain(self.without_base.iter().copied()).collect();
        numbers.sort_unstable();
        numbers
    }

    /// Lays out synthetic rows here, each on a new lane that leads down to its base.
    pub fn append_synthetic(&mut self, rows: &[SyntheticRow]) -> Result<RowChunk, LayoutError> {
        let mut chunk = RowChunk::default();
        let mut before = Half::default();
        for &row in rows {
            let row = self.place_synthetic(row, before, &mut chunk)?;
            before = row.bottom;
            chunk.rows.push(row);
        }
        Ok(chunk)
    }

    /// The rows of the next `count` commits, in the log's order: `hash` and `parents` give those of the nth.
    pub fn append<P: Iterator<Item = Oid>>(
        &mut self,
        count: usize,
        hash: impl Fn(usize) -> Oid,
        parents: impl Fn(usize) -> P,
        cancel: &CancelToken,
    ) -> Result<RowChunk, LayoutError> {
        let mut chunk = RowChunk::default();
        chunk.rows.reserve_exact(count);
        chunk.segments.reserve(count);
        let mut before = Half::default();
        let check = |at: usize, lanes: usize| {
            if (at.is_multiple_of(COMMITS_PER_CHECK) || lanes > WIDE) && cancel.is_cancelled() {
                return Err(LayoutError::Cancelled);
            }
            Ok(())
        };
        for at in 0..count {
            check(at, self.lanes.len())?;
            let hash = hash(at);
            if !self.waiting.is_empty()
                && let Some(rows) = self.waiting.remove(&hash)
            {
                for (number, row) in rows {
                    check(at, self.lanes.len())?;
                    let row = self.place_synthetic(row, before, &mut chunk)?;
                    before = row.bottom;
                    chunk.hung.push(HungRow {
                        above: self.placed as u32,
                        number,
                        row,
                    });
                }
            }
            let row = self.place(hash, parents(at), before, &mut chunk)?;
            before = row.bottom;
            chunk.rows.push(row);
        }
        chunk.segments.shrink_to_fit();
        Ok(chunk)
    }

    /// `before` is the bottom half of the row above, when that is in `out` too.
    fn place_synthetic(
        &mut self,
        row: SyntheticRow,
        before: Half,
        out: &mut RowChunk,
    ) -> Result<GraphRow, LayoutError> {
        let lane = self.free_slot(0)?;
        let color = match row.kind {
            SyntheticKind::Wip => self.new_color(lane),
            SyntheticKind::Stash | SyntheticKind::WorktreeWip => STASH_COLOR,
        };
        let top_start = out.segments.len();
        out.add_open_lanes(&self.lanes, &[]);
        let top = out.half_since(top_start, before);
        if let Some(base) = row.base {
            self.lanes[lane] = Some(Lane {
                waiting_for: base,
                owner: -1,
                color,
                edge: Edge::Synthetic,
            });
        }
        self.trim_free_slots();
        let bottom_start = out.segments.len();
        out.add_open_lanes(&self.lanes, &[]);
        let row = out.row(lane, color, top, bottom_start);
        self.widest = self.widest.max(row.width);
        Ok(row)
    }

    /// `before` as in `place_synthetic`.
    fn place(
        &mut self,
        hash: Oid,
        parents: impl Iterator<Item = Oid>,
        before: Half,
        out: &mut RowChunk,
    ) -> Result<GraphRow, LayoutError> {
        // Lanes waiting for this commit end at its node; the node continues the best of them. Among the lines of
        // synthetic rows, this worktree's WIP's (colored) wins over a grey one's.
        let mut best: Option<(usize, Lane)> = None;
        for (index, lane) in self.lanes.iter().enumerate() {
            if let Some(lane) = lane
                && lane.waiting_for == hash
                && best.is_none_or(|(_, best)| {
                    lane.edge < best.edge || lane.edge == best.edge && best.color == STASH_COLOR
                })
            {
                best = Some((index, *lane));
            }
        }
        // A pinned tip moves to its reserved lane, unless it continues a lane further left (another pin's).
        let pin = if self.pins.is_empty() {
            None
        } else {
            self.pins.remove(&hash)
        };
        let node = match (best, pin) {
            (Some((index, _)), Some(pin)) => index.min(pin),
            (Some((index, _)), None) => index,
            (None, Some(pin)) => pin,
            (None, None) => self.free_slot(0)?,
        };
        if node >= self.lanes.len() {
            self.grow(node + 1)?;
        }
        let color = match (self.coloring, best) {
            // A tip, or a commit only grey rows hang from, gets its own color.
            (LaneColoring::Branch, Some((_, lane))) if lane.color != STASH_COLOR => lane.color,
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
        let top = out.half_since(top_start, before);

        // The first parent continues the node's lane; the others join a lane already waiting for them, or open one.
        self.parents.clear();
        self.parents.extend(parents);
        let is_wide = self.parents.len() > SMALL_MERGE;
        remove_repeated(&mut self.parents);
        self.opened.clear();
        self.outgoing.clear();
        let owner = self.placed;
        if let Some(&first) = self.parents.first() {
            self.lanes[node] = Some(Lane {
                waiting_for: first,
                owner,
                color,
                edge: Edge::FirstParent,
            });
        }
        // The leftmost lane waiting for each commit. A lane opened below waits for a parent that does not come again.
        let waiting_in: Option<HashMap<Oid, usize>> = is_wide.then(|| {
            let lanes = self.lanes.iter().enumerate().rev();
            let lanes = lanes.filter_map(|(index, lane)| lane.map(|lane| (index, lane)));
            lanes
                .filter(|(_, lane)| lane.edge != Edge::Synthetic)
                .map(|(index, lane)| (lane.waiting_for, index))
                .collect()
        });
        for at in 1..self.parents.len() {
            let parent = self.parents[at];
            let joined = match &waiting_in {
                Some(waiting_in) => waiting_in.get(&parent).copied(),
                None => self.lanes.iter().position(|lane| {
                    lane.is_some_and(|lane| {
                        lane.waiting_for == parent && lane.edge != Edge::Synthetic
                    })
                }),
            };
            let (target, color) = match joined.and_then(|index| Some((index, self.lanes[index]?))) {
                Some((index, lane)) => (index, lane.color),
                None => {
                    // Slots left of the last one opened are taken.
                    let index = self.free_slot(self.opened.last().map_or(0, |last| last + 1))?;
                    let color = self.new_color(index);
                    self.lanes[index] = Some(Lane {
                        waiting_for: parent,
                        owner,
                        color,
                        edge: Edge::MergeParent,
                    });
                    self.opened.push(index);
                    (index, color)
                }
            };
            self.outgoing.push(GraphSegment {
                from: node as u32,
                to: target as u32,
                owner,
                color,
                shape: SegmentShape::BendOut,
                dashed: false,
            });
        }
        self.trim_free_slots();

        let bottom_start = out.segments.len();
        out.add_open_lanes(&self.lanes, &self.opened);
        out.segments.extend_from_slice(&self.outgoing);
        let row = out.row(node, color, top, bottom_start);
        self.placed += 1;
        self.widest = self.widest.max(row.width);
        Ok(row)
    }

    /// The leftmost free slot from `from` on, right of the reserved lanes; it stays free until it is set.
    fn free_slot(&mut self, from: usize) -> Result<usize, LayoutError> {
        if self.lanes.len() < self.reserved {
            self.grow(self.reserved)?;
        }
        let from = from.max(self.reserved);
        if let Some(free) = self.lanes[from..].iter().position(Option::is_none) {
            return Ok(from + free);
        }
        self.grow(self.lanes.len() + 1)?;
        Ok(self.lanes.len() - 1)
    }

    /// Adds free slots up to `count`.
    fn grow(&mut self, count: usize) -> Result<(), LayoutError> {
        if count > self.max_lanes {
            return Err(LayoutError::TooWide { lanes: count });
        }
        self.lanes.resize(count, None);
        Ok(())
    }

    fn trim_free_slots(&mut self) {
        while let Some(None) = self.lanes.last() {
            self.lanes.pop();
        }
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

/// Keeps the first of equal parents.
fn remove_repeated(parents: &mut Vec<Oid>) {
    if parents.len() > SMALL_MERGE {
        let mut seen = HashSet::with_capacity(parents.len());
        parents.retain(|parent| seen.insert(*parent));
        return;
    }
    for at in (1..parents.len()).rev() {
        if parents[..at].contains(&parents[at]) {
            parents.remove(at);
        }
    }
}
