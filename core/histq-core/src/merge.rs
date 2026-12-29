//! The three-way merge of a file: which lines each side changed, and the three versions of a file in conflict.
//!
//! Side A is ours, stage 2 of the index, and side B theirs, stage 3; the base is stage 1. Lines are git's own bytes and
//! compared as such, so any encoding goes through.

use std::collections::HashMap;
use std::ops::Range;

use crate::diff::command;
use crate::diff::read::{DiffError, read_file};
use crate::process::{CancelToken, GitCommand, GitError, run_together};

// MARK: - Regions

/// The numbers are those of the header.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum RegionKind {
    Unchanged = 0,
    ChangedInA = 1,
    ChangedInB = 2,
    /// Both sides made the same change.
    ChangedInBoth = 3,
    Conflict = 4,
}

/// Places of lines, from 0. The regions of a merge follow each other without a gap in all three versions.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Region {
    pub kind: RegionKind,
    pub base: Range<usize>,
    pub a: Range<usize>,
    pub b: Range<usize>,
}

/// The lines of the base that both sides kept are unchanged. All between two runs of them is one region, so changes of
/// A and B that touch each other are one conflict. A line ends behind its line feed, which the last one may lack. The
/// three versions together have at most `i32::MAX` bytes.
pub fn find_regions(base: &[u8], a: &[u8], b: &[u8]) -> Vec<Region> {
    let mut ids = HashMap::new();
    let [base, a, b] = [base, a, b].map(|text| {
        let lines = text.split_inclusive(|&byte| byte == b'\n');
        let id_of = |line| {
            let next = ids.len() as u32;
            *ids.entry(line).or_insert(next)
        };
        lines.map(id_of).collect::<Vec<u32>>()
    });
    let count = ids.len();
    drop(ids);
    let (in_a, in_b) = (matches(&base, &a, count), matches(&base, &b, count));
    let both = |at: usize| Some((in_a[at]? as usize, in_b[at]? as usize));

    let mut regions = Vec::new();
    let (mut i, mut j, mut k) = (0, 0, 0);
    while i < base.len() || j < a.len() || k < b.len() {
        let run = (i..base.len()).zip(0..);
        let run = run.take_while(|&(at, step)| both(at) == Some((j + step, k + step)));
        let run = run.count();
        let (kind, to) = if run > 0 {
            (RegionKind::Unchanged, (i + run, j + run, k + run))
        } else {
            let mut kept = (i..base.len()).filter_map(|at| both(at).map(|(a, b)| (at, a, b)));
            let to = kept.next().unwrap_or((base.len(), a.len(), b.len()));
            let (base, a, b) = (&base[i..to.0], &a[j..to.1], &b[k..to.2]);
            let kind = if a == base {
                RegionKind::ChangedInB
            } else if b == base {
                RegionKind::ChangedInA
            } else if a == b {
                RegionKind::ChangedInBoth
            } else {
                RegionKind::Conflict
            };
            (kind, to)
        };
        regions.push(Region {
            kind,
            base: i..to.0,
            a: j..to.1,
            b: k..to.2,
        });
        (i, j, k) = to;
    }
    regions
}

/// For each line of `base` its place in `side`, when a minimal diff of the two keeps it. The ids are below `count`.
fn matches(base: &[u32], side: &[u32], count: usize) -> Vec<Option<u32>> {
    // A line that the other version lacks is never kept, so the diff runs on the rest. Then a file with other line ends
    // costs nothing.
    let shared = |lines: &[u32], others: &[u32]| -> (Vec<u32>, Vec<u32>) {
        let mut is_there = vec![false; count];
        for &line in others {
            is_there[line as usize] = true;
        }
        let places = (0..).zip(lines);
        let places = places.filter(|&(_, &line)| is_there[line as usize]);
        places.map(|(place, &line)| (place, line)).unzip()
    };
    let (x_places, x) = shared(base, side);
    let (y_places, y) = shared(side, base);
    let mut kept = vec![None; x.len()];
    diff(&x, &y, 0, &mut kept);
    let mut matches = vec![None; base.len()];
    for (place, kept) in x_places.into_iter().zip(kept) {
        matches[place as usize] = kept.map(|place: u32| y_places[place as usize]);
    }
    matches
}

/// Puts the place in `y` of each line of `x` that a minimal diff keeps into `kept`; `y` starts at `y_start`. What both
/// have at the start and the end is kept. The rest is cut in two where a minimal diff has its middle, and each half is
/// done in turn, which takes little memory (Myers, "An O(ND) Difference Algorithm", section 4b).
fn diff(x: &[u32], y: &[u32], y_start: u32, kept: &mut [Option<u32>]) {
    let start = x.iter().zip(y).take_while(|(x, y)| x == y).count();
    let (x_rest, y_rest) = (&x[start..], &y[start..]);
    let ends = x_rest.iter().rev().zip(y_rest.iter().rev());
    let end = ends.take_while(|(x, y)| x == y).count();
    let (x_end, y_end) = (x.len() - end, y.len() - end);
    for (kept, place) in kept[..start].iter_mut().zip(y_start..) {
        *kept = Some(place);
    }
    for (kept, place) in kept[x_end..].iter_mut().zip(y_start + y_end as u32..) {
        *kept = Some(place);
    }
    let (x, y, kept) = (&x[start..x_end], &y[start..y_end], &mut kept[start..x_end]);
    let y_start = y_start + start as u32;
    if x.is_empty() || y.is_empty() {
        return;
    }
    let Some((x_cut, y_cut)) = middle(x, y) else {
        return;
    };
    // Never expected, but with a part as large as the whole this would not end.
    let is_whole = |x_size, y_size| x_size == x.len() && y_size == y.len();
    if x_cut > x.len() || y_cut > y.len() || is_whole(x_cut, y_cut) || (x_cut, y_cut) == (0, 0) {
        return;
    }
    let (kept_before, kept_behind) = kept.split_at_mut(x_cut);
    diff(&x[..x_cut], &y[..y_cut], y_start, kept_before);
    let y_start = y_start + y_cut as u32;
    diff(&x[x_cut..], &y[y_cut..], y_start, kept_behind);
}

/// One of the two paths that look for the middle of a diff. On a diagonal the place in `x` minus that in `y` is `k`.
struct Path {
    /// How far in `x` it came on each diagonal, -1 where it was not.
    ends: Vec<i32>,
    /// The diagonals at both sides that have left the lines.
    below: isize,
    above: isize,
}

/// Where a path from the start and one from the end of a minimal diff meet. `None` when no line is the same. Neither is
/// empty, and they have no common start or end.
///
/// Where a file has the same line several times there can be more than one minimal diff. Which one this takes shows in
/// the conflict editor, so it goes through the diagonals in the order that the C# app had.
fn middle(x: &[u32], y: &[u32]) -> Option<(usize, usize)> {
    let (x_len, y_len) = (x.len().cast_signed(), y.len().cast_signed());
    let most = (x_len + y_len + 1) / 2;
    let new_path = || {
        let mut ends = vec![-1; (2 * most + 2).cast_unsigned()];
        ends[(most + 1).cast_unsigned()] = 0;
        Path {
            ends,
            below: 0,
            above: 0,
        }
    };
    let place = |k: isize| (most + k).cast_unsigned();
    let (mut forward, mut backward) = (new_path(), new_path());
    let delta = x_len - y_len;
    let meets_forward = delta % 2 != 0;
    for step in 0..most {
        for is_forward in [true, false] {
            let (path, other) = match is_forward {
                true => (&mut forward, &backward),
                false => (&mut backward, &forward),
            };
            let mut k = path.below - step;
            while k <= step - path.above {
                let (left, right) = (path.ends[place(k - 1)], path.ends[place(k + 1)]);
                let is_down = k == -step || (k != step && left < right);
                let mut end = if is_down { right } else { left + 1 } as isize;
                while end < x_len && end - k < y_len {
                    let (at_x, at_y) = match is_forward {
                        true => (end, end - k),
                        false => (x_len - 1 - end, y_len - 1 - (end - k)),
                    };
                    if x[at_x.cast_unsigned()] != y[at_y.cast_unsigned()] {
                        break;
                    }
                    end += 1;
                }
                path.ends[place(k)] = end as i32;
                if end > x_len {
                    path.above += 2;
                } else if end - k > y_len {
                    path.below += 2;
                } else if is_forward == meets_forward
                    && let Some(&met) = other.ends.get(place(delta - k))
                    && met != -1
                    && end + met as isize >= x_len
                {
                    let (x, k) = match is_forward {
                        true => (end, k),
                        false => (met as isize, delta - k),
                    };
                    return Some((x.cast_unsigned(), (x - k).cast_unsigned()));
                }
                k += 2;
            }
        }
    }
    None
}

// MARK: - The versions of a file in conflict

/// The base, side A and side B. `None` where the index has no such stage: a side deleted the file, or both added it.
pub type Stages = [Option<Vec<u8>>; 3];

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum Content {
    /// Both sides have the file.
    Text(Stages),
    /// Both sides have it, and one of the versions has a zero byte.
    Binary(Stages),
    /// A side is missing.
    ModifyDelete(Stages),
    /// The size of the largest version, which is over the limit, and the numbers of the stages. None was read.
    TooLarge { size: i64, stages: Vec<u8> },
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum SourceError {
    NotConflicted,
    /// Git gave no number for the size of this object.
    UnreadableSize {
        object: String,
    },
    Read(DiffError),
}

impl From<DiffError> for SourceError {
    fn from(error: DiffError) -> Self {
        Self::Read(error)
    }
}

impl From<GitError> for SourceError {
    fn from(error: GitError) -> Self {
        Self::Read(error.into())
    }
}

/// Reads the versions of `path`, from the root of the worktree. With a `size_limit` in bytes it asks for the sizes
/// first.
pub fn read_source(
    new_git: &mut dyn FnMut() -> GitCommand,
    path: &str,
    size_limit: Option<i64>,
    cancel: &CancelToken,
) -> Result<Content, SourceError> {
    let args = ["--literal-pathspecs", "ls-files", "-u", "-z", "--", path];
    let output = command(new_git, &args, &[0]).run(cancel)?;
    let objects = stage_objects(&output.stdout, path);
    if objects.iter().all(Option::is_none) {
        return Err(SourceError::NotConflicted);
    }
    if let Some(limit) = size_limit {
        let size = largest_size(new_git, &objects, cancel)?;
        if size > limit {
            let stages = (1..).zip(&objects).filter(|(_, object)| object.is_some());
            let stages = stages.map(|(stage, _)| stage).collect();
            return Ok(Content::TooLarge { size, stages });
        }
    }
    let mut stages = Stages::default();
    for (at, revision) in [":1", ":2", ":3"].into_iter().enumerate() {
        if objects[at].is_some() {
            stages[at] = Some(read_file(new_git, revision, path, cancel)?);
        }
    }
    let is_binary = stages.iter().flatten().any(|stage| stage.contains(&0));
    Ok(match (&stages, is_binary) {
        ([_, Some(_), Some(_)], false) => Content::Text(stages),
        ([_, Some(_), Some(_)], true) => Content::Binary(stages),
        _ => Content::ModifyDelete(stages),
    })
}

/// The object of each stage in `<mode> <object> <stage>\t<path>` records. Those of other paths are there too when
/// `path` is a folder.
fn stage_objects(output: &[u8], path: &str) -> [Option<String>; 3] {
    let mut objects = [None, None, None];
    for record in output.split(|&byte| byte == 0) {
        let Some(tab) = record.iter().position(|&byte| byte == b'\t') else {
            continue;
        };
        if record[tab + 1..] != *path.as_bytes() {
            continue;
        }
        let entry = String::from_utf8_lossy(&record[..tab]);
        let words: Vec<_> = entry.split_ascii_whitespace().collect();
        if let [_, object, stage] = words[..]
            && let Some(at) = ["1", "2", "3"].iter().position(|&number| number == stage)
        {
            objects[at] = Some(object.into());
        }
    }
    objects
}

/// A size that cannot be read is an error: taken for 0 it would let a huge file through.
fn largest_size(
    new_git: &mut dyn FnMut() -> GitCommand,
    objects: &[Option<String>; 3],
    cancel: &CancelToken,
) -> Result<i64, SourceError> {
    let [base, a, b] = objects.each_ref().map(|object| {
        let object = object.as_ref();
        let git = object.map(|object| command(new_git, &["cat-file", "-s", object], &[0]));
        move |cancel: &CancelToken| git.map(|git| git.run(cancel)).transpose()
    });
    // At once, because on Windows each start of a git takes long.
    let (base, a, b) = run_together(cancel, base, a, b)?;
    let mut largest = 0;
    for (object, output) in objects.iter().zip([base, a, b]) {
        if let (Some(object), Some(output)) = (object, output) {
            let text = String::from_utf8_lossy(&output.stdout);
            let size = text.trim().parse().map_err(|_| {
                let object = object.clone();
                SourceError::UnreadableSize { object }
            })?;
            largest = largest.max(size);
        }
    }
    Ok(largest)
}
