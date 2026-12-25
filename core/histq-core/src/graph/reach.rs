//! What the parents of a log tell: the branch each commit is on, what HEAD and the worktrees reach, the line through a
//! commit. Commits are positions in the log, which lists children above their parents; the host's or the store's own
//! index gives them. A position that comes from a host may lie outside the log.

use std::ops::Range;

use unicode_normalization::UnicodeNormalization;

use crate::TextRules;
use crate::process::CancelToken;

/// The token was cancelled before the answer was there.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Cancelled;

/// Looks at the token every 65,536 steps, the first one included.
fn check(step: usize, cancel: &CancelToken) -> Result<(), Cancelled> {
    if step & 0xFFFF == 0 && cancel.is_cancelled() {
        return Err(Cancelled);
    }
    Ok(())
}

/// The parents of every commit of a log.
pub trait History {
    /// The number of commits.
    fn count(&self) -> usize;

    /// The parents of commit `at`, which is below `count`: first parent first, `None` for one outside the log.
    fn parents(&self, at: usize) -> impl Iterator<Item = Option<usize>>;
}

/// A host's history: commit `i` has the parents `parents[starts[i]..starts[i + 1]]`, -1 for one outside the log.
#[derive(Clone, Copy)]
pub struct ParentPositions<'a> {
    pub starts: &'a [u32],
    pub parents: &'a [i32],
}

impl ParentPositions<'_> {
    /// The first `count` commits as a log of their own.
    pub fn first(self, count: usize) -> Self {
        Self {
            starts: &self.starts[..self.starts.len().min(count + 1)],
            ..self
        }
    }
}

impl History for ParentPositions<'_> {
    fn count(&self) -> usize {
        self.starts.len().saturating_sub(1)
    }

    fn parents(&self, at: usize) -> impl Iterator<Item = Option<usize>> {
        let count = self.count();
        let range = self.starts[at] as usize..self.starts[at + 1] as usize;
        let parents = self.parents.get(range).unwrap_or_default().iter();
        parents.map(move |&parent| usize::try_from(parent).ok().filter(|&at| at < count))
    }
}

// MARK: - Branches

/// The branch tips in the order they claim commits: HEAD's branch, the other local branches by name, then the remote
/// branches by name. A tip is its place in `locals`, or `locals.len()` plus its place in `remotes`.
pub fn tip_order(
    head: Option<&str>,
    locals: &[&str],
    remotes: &[&str],
    rules: TextRules,
) -> Vec<usize> {
    let key = |name: &str| -> Vec<u32> {
        match rules {
            TextRules::Canonical => name.nfc().map(u32::from).collect(),
            TextRules::Ordinal => name.encode_utf16().map(u32::from).collect(),
        }
    };
    let head = head.map(key);
    let mut order: Vec<_> = (0..locals.len() + remotes.len()).collect();
    let (local, remote) = order.split_at_mut(locals.len());
    local.sort_by_cached_key(|&tip| {
        let name = key(locals[tip]);
        (head.as_ref() != Some(&name), name)
    });
    remote.sort_by_cached_key(|&tip| key(remotes[tip - locals.len()]));
    order
}

/// Which branch each commit is on, as an index into `tips` (in `tip_order`); -1 for a commit no branch reaches (only
/// under a tag or a stash). A heuristic, in two passes:
///   1. First-parent walks from the tips in order. A walk stops at a commit an earlier walk claimed.
///   2. In log order, a commit no walk reached takes the claim of its first claimed child: the commits of a side branch
///      that was merged, then deleted, get the branch it was merged into.
pub fn claims(
    history: &impl History,
    tips: &[Option<usize>],
    cancel: &CancelToken,
) -> Result<Vec<i32>, Cancelled> {
    let count = history.count();
    let mut claims = vec![-1; count];
    let mut steps = 0;
    for (tip, &commit) in tips.iter().enumerate() {
        let mut next = commit.filter(|&at| at < count);
        while let Some(at) = next.filter(|&at| claims[at] < 0) {
            check(steps, cancel)?;
            steps += 1;
            claims[at] = tip as i32;
            next = history.parents(at).next().flatten();
        }
    }
    for at in 0..count {
        check(at, cancel)?;
        if claims[at] < 0 {
            continue;
        }
        for parent in history.parents(at).flatten() {
            if parent > at && claims[parent] < 0 {
                claims[parent] = claims[at];
            }
        }
    }
    Ok(claims)
}

// MARK: - Worktrees and HEAD

/// The most worktrees told apart (one bit each); later ones are left out.
pub const MAX_TIPS: usize = 64;

/// Bit `k` of a commit's mask is set when `tips[k]` reaches it.
pub fn worktree_masks(
    history: &impl History,
    tips: &[Option<usize>],
    cancel: &CancelToken,
) -> Result<Vec<u64>, Cancelled> {
    let mut masks = vec![0; history.count()];
    for (bit, tip) in tips.iter().take(MAX_TIPS).enumerate() {
        if let Some(mask) = tip.and_then(|at| masks.get_mut(at)) {
            *mask |= 1 << bit;
        }
    }
    for at in 0..masks.len() {
        check(at, cancel)?;
        let mask = masks[at];
        if mask == 0 {
            continue;
        }
        for parent in history.parents(at).flatten().filter(|&parent| parent > at) {
            masks[parent] |= mask;
        }
    }
    Ok(masks)
}

/// The commits HEAD reaches, one bit each.
#[derive(Clone, Debug, Default)]
pub struct HeadReach {
    count: usize,
    words: Vec<u64>,
}

impl HeadReach {
    /// A head outside the log reaches nothing.
    pub fn new(
        history: &impl History,
        head: Option<usize>,
        cancel: &CancelToken,
    ) -> Result<Self, Cancelled> {
        let count = history.count();
        let mut words = vec![0_u64; count.div_ceil(64)];
        let Some(head) = head.filter(|&at| at < count) else {
            return Ok(Self { count, words });
        };
        words[head >> 6] |= 1 << (head & 63);
        let mut at = head;
        let mut steps = 0;
        while at < count {
            // Only a reached commit reaches its parents, which come after it: a word with no bit left from here has none
            // to come.
            let rest = words[at >> 6] >> (at & 63);
            if rest == 0 {
                at = (at | 63) + 1;
                continue;
            }
            at += rest.trailing_zeros() as usize;
            check(steps, cancel)?;
            steps += 1;
            for parent in history.parents(at).flatten().filter(|&parent| parent > at) {
                words[parent >> 6] |= 1 << (parent & 63);
            }
            at += 1;
        }
        Ok(Self { count, words })
    }

    /// Bit `i & 63` of word `i >> 6` is commit `i`'s.
    pub fn words(&self) -> &[u64] {
        &self.words
    }

    /// False outside the log.
    pub fn contains(&self, at: usize) -> bool {
        at < self.count && self.words[at >> 6] >> (at & 63) & 1 != 0
    }

    /// The runs of reached commits within `range`, in order.
    pub fn runs(&self, range: Range<usize>) -> Vec<Range<usize>> {
        let mut runs = Vec::new();
        let end = range.end.min(self.count);
        let mut at = range.start;
        while at < end
            && let Some(from) = self.next(true, at, end)
        {
            at = self.next(false, from, end).unwrap_or(end);
            runs.push(from..at);
        }
        runs
    }

    /// The first commit from `from` on, before `end` (at most `count`), whose bit is `is_set`.
    fn next(&self, is_set: bool, from: usize, end: usize) -> Option<usize> {
        let bits = |word: usize| {
            if is_set {
                self.words[word]
            } else {
                !self.words[word]
            }
        };
        let mut word = from >> 6;
        let mut rest = bits(word) & u64::MAX << (from & 63);
        while rest == 0 {
            word += 1;
            if word << 6 >= end {
                return None;
            }
            rest = bits(word);
        }
        Some((word << 6) + rest.trailing_zeros() as usize).filter(|&at| at < end)
    }
}

// MARK: - Lines

/// A commit of one lane.
#[derive(Clone, Copy, Debug)]
pub struct LaneRow {
    pub at: u32,
    /// Where the index has this commit's hash: `at`, unless the log lists the hash twice.
    pub indexed_at: u32,
    /// Where the index has its first parent; `None` outside the log.
    pub first_parent: Option<u32>,
}

/// The commits on the line through commit `at`, in log order: the first-parent edges that stay in its lane, up and down,
/// as the layout draws them. The line stops above a fork point in another lane and at a parent outside the log. `rows`
/// are the commits of that lane, in log order; without `at` among them there is no line.
pub fn lane_line(rows: &[LaneRow], at: u32, cancel: &CancelToken) -> Result<Vec<u32>, Cancelled> {
    let find = |from: usize, at: u32| {
        // Mostly the next one: the first parent continues the lane.
        if rows.get(from).is_some_and(|row| row.at == at) {
            return Some(from);
        }
        let found = rows[from..].binary_search_by_key(&at, |row| row.at);
        found.ok().map(|found| from + found)
    };
    let Some(start) = find(0, at) else {
        return Ok(Vec::new());
    };
    let mut line = Vec::new();
    let mut top = rows[start].indexed_at;
    for (step, row) in rows[..start].iter().rev().enumerate() {
        check(step, cancel)?;
        if row.first_parent == Some(top) {
            line.push(row.at);
            top = row.indexed_at;
        }
    }
    line.reverse();
    let mut next = Some(start);
    while let Some(bottom) = next {
        check(line.len(), cancel)?;
        line.push(rows[bottom].at);
        // A parent always comes after its child.
        next = rows[bottom]
            .first_parent
            .and_then(|parent| find(bottom + 1, parent));
    }
    Ok(line)
}

/// Where a commit lies from HEAD's first-parent line.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Place {
    /// On the line before its first merge: so many first parents below HEAD (HEAD is 0).
    Line(usize),
    /// On the line, at its first merge or below it.
    PastMerge,
    /// Not on the line: another branch, merged in through a second parent, or not in the log.
    Off,
}

/// HEAD and its first parents, walked only as deep as a question needs: where an interactive rebase can start (down to
/// the first merge) and what a squash folds.
#[derive(Clone, Debug)]
pub struct FirstParentLine {
    head: Option<usize>,
    /// HEAD and the first parents walked so far, increasing.
    chain: Vec<usize>,
    /// `chain`'s position of the first merge; `None` while none was walked.
    first_merge: Option<usize>,
    /// The line ended: a root commit, or a parent not in the log.
    is_whole: bool,
}

impl FirstParentLine {
    pub fn new(head: Option<usize>) -> Self {
        Self {
            head,
            chain: Vec::new(),
            first_merge: None,
            is_whole: false,
        }
    }

    /// Walks on until the line reaches or passes commit `past`, or ends; with `to_merge`, stops at the first merge. The
    /// history may have grown at its end since the last walk. A cancelled walk can go on later.
    pub fn walk(
        &mut self,
        past: usize,
        to_merge: bool,
        history: &impl History,
        cancel: &CancelToken,
    ) -> Result<(), Cancelled> {
        let mut steps = 0;
        while !self.is_whole
            && self.chain.last().is_none_or(|&last| last < past)
            && !(to_merge && self.first_merge.is_some())
        {
            check(steps, cancel)?;
            steps += 1;
            let last = self.chain.last().copied();
            let next = match last {
                Some(last) if last < history.count() => history.parents(last).next().flatten(),
                Some(_) => None,
                None => self.head,
            };
            let Some(at) =
                next.filter(|&at| at < history.count() && last.is_none_or(|last| at > last))
            else {
                self.is_whole = true;
                break;
            };
            if self.first_merge.is_none() && history.parents(at).nth(1).is_some() {
                self.first_merge = Some(self.chain.len());
            }
            self.chain.push(at);
        }
        Ok(())
    }

    /// Where commit `at` lies, once `walk` went past it without `to_merge`.
    pub fn place(&self, at: usize) -> Place {
        match self.chain.binary_search(&at) {
            Ok(place) if self.first_merge.is_none_or(|merge| place < merge) => Place::Line(place),
            Ok(_) => Place::PastMerge,
            Err(_) => Place::Off,
        }
    }

    /// Commit `at`'s place on the line before its first merge; `None` when it is not there. Needs a `walk` past it with
    /// `to_merge` first.
    pub fn line_position(&self, at: usize) -> Option<usize> {
        match self.place(at) {
            Place::Line(place) => Some(place),
            Place::PastMerge | Place::Off => None,
        }
    }
}
