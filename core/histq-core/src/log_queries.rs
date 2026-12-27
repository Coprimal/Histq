//! Questions about a whole log that a host would else answer by reading every commit: who wrote it, which commits are
//! by some authors, and what a catch-up on some of them has. Rows are places in one version.
//!
//! An author is a name with an email, byte for byte. Who of them are one person is the host's to say.

use std::collections::{HashMap, HashSet};

use crate::graph::reach::{Cancelled, MAX_TIPS, worktree_masks};
use crate::log_store::LogStore;
use crate::process::CancelToken;

/// The token is looked at after so many commits: a look costs about as much as one.
const CHECKED: usize = 4096;

/// A set of places in a list, such as the rows of a log.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Bits {
    count: usize,
    words: Vec<u64>,
}

impl Bits {
    /// Those of `places` that a list of `count` has.
    pub fn new(count: usize, places: impl IntoIterator<Item = usize>) -> Self {
        let words = vec![0; count.div_ceil(64)];
        let mut bits = Self { count, words };
        for place in places {
            bits.insert(place);
        }
        bits
    }

    fn insert(&mut self, place: usize) {
        if place < self.count {
            self.words[place >> 6] |= 1 << (place & 63);
        }
    }

    /// Leaves out what `other`, a set of the same list, does not have.
    fn intersect(&mut self, other: &Self) {
        for (word, other) in self.words.iter_mut().zip(&other.words) {
            *word &= other;
        }
    }

    /// Bit `i & 63` of word `i >> 6` is place `i`'s.
    pub fn words(&self) -> &[u64] {
        &self.words
    }

    /// How many places are in the set.
    pub fn len(&self) -> usize {
        self.words
            .iter()
            .map(|word| word.count_ones() as usize)
            .sum()
    }

    pub fn is_empty(&self) -> bool {
        self.words.iter().all(|&word| word == 0)
    }

    pub fn contains(&self, place: usize) -> bool {
        place < self.count && self.words[place >> 6] >> (place & 63) & 1 != 0
    }

    /// In increasing order.
    pub fn iter(&self) -> impl Iterator<Item = usize> {
        let words = self.words.iter().enumerate();
        words.flat_map(|(at, &word)| ones(word).map(move |bit| (at << 6) + bit))
    }

    /// Behind the last place in the set.
    fn end(&self) -> usize {
        let last = self.words.iter().rposition(|&word| word != 0);
        last.map_or(0, |at| {
            (at << 6) + 64 - self.words[at].leading_zeros() as usize
        })
    }
}

/// The places of the bits that are set.
fn ones(mut word: u64) -> impl Iterator<Item = usize> {
    std::iter::from_fn(move || {
        let bit = (word != 0).then_some(word.trailing_zeros() as usize)?;
        word &= word - 1;
        Some(bit)
    })
}

/// The commits of one name and email.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Author<'a> {
    pub name: &'a str,
    pub email: &'a str,
    pub commits: usize,
}

/// What a catch-up shows, of the commits it was asked about.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CatchUp {
    /// The tips that reach at least one of them, checked or not.
    pub reached: Bits,
    /// How many the checked tips and authors keep.
    pub total: usize,
    /// The first of those, as rows.
    pub picked: Vec<usize>,
}

impl LogStore {
    /// The authors of the commits in `rows`, in the order of their first one there.
    pub fn authors(&self, rows: &Bits, cancel: &CancelToken) -> Result<Vec<Author<'_>>, Cancelled> {
        let mut authors = Vec::new();
        let mut places = HashMap::new();
        let mut counts = Vec::new();
        let place = |name, email| {
            *places.entry((name, email)).or_insert_with(|| {
                authors.push((name, email));
                authors.len() - 1
            })
        };
        self.by_author(rows, cancel, place, |_, place| {
            if place == counts.len() {
                counts.push(0);
            }
            counts[place] += 1;
        })?;
        let authors = authors.into_iter().zip(counts);
        let authors = authors.map(|((name, email), commits)| Author {
            name,
            email,
            commits,
        });
        Ok(authors.collect())
    }

    /// Those of `rows` whose commit is by one of `authors`, names with emails.
    pub fn rows_by(
        &self,
        authors: &HashSet<(&str, &str)>,
        rows: &Bits,
        cancel: &CancelToken,
    ) -> Result<Bits, Cancelled> {
        let mut by_them = Bits::new(self.len(), []);
        let is_one = |name, email| authors.contains(&(name, email));
        self.by_author(rows, cancel, is_one, |row, is_one| {
            if is_one {
                by_them.insert(row);
            }
        })?;
        Ok(by_them)
    }

    /// Hands every one of `rows` to `each`, with what `of` gives for the name and email of its author. `of` is asked
    /// once for all commits of an author in a chunk.
    fn by_author<'a, T: Copy>(
        &'a self,
        rows: &Bits,
        cancel: &CancelToken,
        mut of: impl FnMut(&'a str, &'a str) -> T,
        mut each: impl FnMut(usize, T),
    ) -> Result<(), Cancelled> {
        let mut rows = rows.iter().enumerate().peekable();
        let mut start = 0;
        for chunk in self.chunks() {
            let mut known = HashMap::new();
            let end = start + chunk.len();
            while let Some((step, row)) = rows.next_if(|&(_, row)| row < end) {
                if step.is_multiple_of(CHECKED) && cancel.is_cancelled() {
                    return Err(Cancelled);
                }
                let commit = chunk.commit(row - start);
                let [name, email, ..] = commit.people();
                let author = known.entry((name, email));
                let author =
                    author.or_insert_with(|| of(commit.author_name(), commit.author_email()));
                each(row, *author);
            }
            start = end;
        }
        Ok(())
    }

    /// What a catch-up on `candidates` has. `tips` are the rows of the branches it may show, `None` for one outside the
    /// log; `checked`, places in `tips`, and `authors`, as in `rows_by`, are the ones to show, all without them.
    ///
    /// While every tip that reaches a candidate is checked, the candidates that none reaches count too: those that are
    /// only under a tag or a detached HEAD.
    pub fn catch_up(
        &self,
        candidates: &Bits,
        tips: &[Option<usize>],
        checked: Option<&Bits>,
        authors: Option<&HashSet<(&str, &str)>>,
        cap: usize,
        cancel: &CancelToken,
    ) -> Result<CatchUp, Cancelled> {
        let is_checked = |tip| checked.is_none_or(|checked| checked.contains(tip));
        let mut reached = Bits::new(tips.len(), []);
        let mut under_checked = Bits::new(self.len(), []);
        self.for_tips(candidates.end(), tips, cancel, |tips, masks| {
            let checked = tips.iter().enumerate();
            let checked = checked.map(|(bit, &(tip, _))| u64::from(is_checked(tip)) << bit);
            let checked = checked.fold(0, |all, one| all | one);
            let mut all = 0;
            for (step, row) in candidates.iter().enumerate() {
                if step.is_multiple_of(CHECKED) && cancel.is_cancelled() {
                    return Err(Cancelled);
                }
                all |= masks[row];
                if masks[row] & checked != 0 {
                    under_checked.insert(row);
                }
            }
            ones(all).for_each(|bit| reached.insert(tips[bit].0));
            Ok(())
        })?;

        let mut kept = candidates.clone();
        if !reached.iter().all(is_checked) {
            kept.intersect(&under_checked);
        }
        if let Some(authors) = authors {
            kept = self.rows_by(authors, &kept, cancel)?;
        }
        Ok(CatchUp {
            reached,
            total: kept.len(),
            picked: kept.iter().take(cap).collect(),
        })
    }

    /// Which of `tips` reach each of `rows`: for every row the words of a `Bits` of the tips, one row after another.
    pub fn tips_of(
        &self,
        rows: &[usize],
        tips: &[Option<usize>],
        cancel: &CancelToken,
    ) -> Result<Vec<u64>, Cancelled> {
        let words = tips.len().div_ceil(64);
        let mut found = vec![0; rows.len() * words];
        let end = rows.iter().max().map_or(0, |last| last + 1);
        self.for_tips(end, tips, cancel, |tips, masks| {
            for (at, &row) in rows.iter().enumerate() {
                if at.is_multiple_of(CHECKED) && cancel.is_cancelled() {
                    return Err(Cancelled);
                }
                for (tip, _) in ones(masks[row]).map(|bit| tips[bit]) {
                    found[at * words + (tip >> 6)] |= 1 << (tip & 63);
                }
            }
            Ok(())
        })?;
        Ok(found)
    }

    /// Hands the tips among the first `end` rows to `each`, as places in `tips` with their rows, 64 at a time: so there
    /// is one word for a row, however many branches a repository has. Bit `k` of a row's mask is set when the `k`th of
    /// them reaches it. A tip further down reaches none of these rows, for the parents always come below.
    fn for_tips(
        &self,
        end: usize,
        tips: &[Option<usize>],
        cancel: &CancelToken,
        mut each: impl FnMut(&[(usize, usize)], &[u64]) -> Result<(), Cancelled>,
    ) -> Result<(), Cancelled> {
        let history = self.parent_rows(cancel)?.first(end);
        let tips = tips.iter().enumerate();
        let tips = tips.filter_map(|(place, tip)| Some((place, tip.filter(|&row| row < end)?)));
        let tips: Vec<_> = tips.collect();
        for tips in tips.chunks(MAX_TIPS) {
            let rows: Vec<_> = tips.iter().map(|&(_, row)| Some(row)).collect();
            each(tips, &worktree_masks(&history, &rows, cancel)?)?;
        }
        Ok(())
    }
}
