//! The graph's commit search: which commits of a log a query finds, by the words of their message or a part of the hash.
//!
//! The messages are folded once, into one buffer, and each word of a query is one scan of it: folding a million messages
//! again for every key press would take too long.

use std::collections::TryReserveError;

use memchr::memmem::Finder;
use unicode_normalization::UnicodeNormalization;
use unicode_normalization::char::{
    canonical_combining_class, decompose_canonical, is_combining_mark,
};
use unicode_segmentation::UnicodeSegmentation;

use crate::TextRules;
use crate::fuzzy::add_lowercase;
use crate::graph::reach::Cancelled;
use crate::log_store::LogStore;
use crate::process::CancelToken;

/// The shortest query that also finds a part of a hash. A shorter one is in too many of them.
pub const MIN_HASH_PART: usize = 4;

/// The folded messages and the hashes of a log's commits.
pub struct CommitSearch {
    rules: TextRules,
    /// The most bytes `messages` may take.
    limit: usize,
    /// Each message is followed by a line feed, which no word of a query has: a hit never spans two of them.
    messages: Vec<u8>,
    /// Where each message starts.
    starts: Vec<usize>,
    /// `hash_width` bytes each, a shorter one with zeros behind it.
    hashes: Vec<u8>,
    /// That of the first commit; the hashes of a repository have one length.
    hash_width: usize,
    is_truncated: bool,
}

impl CommitSearch {
    /// `limit` is the most bytes the folded messages may take.
    pub fn new(rules: TextRules, limit: Option<usize>) -> Self {
        Self {
            rules,
            limit: limit.unwrap_or(usize::MAX),
            messages: Vec::new(),
            starts: Vec::new(),
            hashes: Vec::new(),
            hash_width: 0,
            is_truncated: false,
        }
    }

    /// The number of commits that can be found.
    pub fn len(&self) -> usize {
        self.starts.len()
    }

    pub fn is_empty(&self) -> bool {
        self.starts.is_empty()
    }

    /// A commit did not fit, so neither it nor any after it can be found.
    pub fn is_truncated(&self) -> bool {
        self.is_truncated
    }

    /// Adds the next commit of the log. False when it does not fit in the limit or in memory, and from then on for every
    /// other one, so that the commits here are always the first of the log.
    pub fn add(&mut self, hash: &str, subject: &str, body: &str) -> bool {
        if self.is_truncated {
            return false;
        }
        let start = self.messages.len();
        if self.add_message(subject, body).is_none() || self.add_hash(hash).is_none() {
            self.messages.truncate(start);
            self.is_truncated = true;
            return false;
        }
        self.starts.push(start);
        true
    }

    /// Adds every commit of `log`, as `add` does.
    pub fn add_log(&mut self, log: &LogStore) -> bool {
        self.add_log_until(log, &CancelToken::new()) == Ok(true)
    }

    /// `add_log` with a token. After a cancel the search is as it was before.
    pub fn add_log_until(
        &mut self,
        log: &LogStore,
        cancel: &CancelToken,
    ) -> Result<bool, Cancelled> {
        /// Looks for a cancel after so many commits, which take up to 2 ms.
        const CHECKED: usize = 1024;
        let before = (self.messages.len(), self.starts.len(), self.hashes.len());
        let digit = |half: u8| char::from(b"0123456789abcdef"[usize::from(half)]);
        let mut hash = String::new();
        let commits = log.chunks().iter().flat_map(|chunk| chunk.commits());
        for (at, commit) in commits.enumerate() {
            if at.is_multiple_of(CHECKED) && cancel.is_cancelled() {
                self.messages.truncate(before.0);
                self.starts.truncate(before.1);
                self.hashes.truncate(before.2);
                return Err(Cancelled);
            }
            hash.clear();
            for byte in commit.hash().as_bytes() {
                hash.extend([digit(byte >> 4), digit(byte & 15)]);
            }
            if !self.add(&hash, commit.subject(), commit.body()) {
                return Ok(false);
            }
        }
        Ok(true)
    }

    /// `None` when it does not fit; a part of it can be there then.
    fn add_message(&mut self, subject: &str, body: &str) -> Option<()> {
        self.add_text(subject)?;
        if !body.is_empty() {
            self.reserve(1)?;
            self.messages.push(b' ');
            self.add_text(body)?;
        }
        self.reserve(1)?;
        self.messages.push(b'\n');
        Some(())
    }

    fn add_text(&mut self, text: &str) -> Option<()> {
        // Also for a text that is folded: one that cannot fit is not worth the copies.
        self.reserve(text.len())?;
        if text.is_ascii() {
            append_joined(text.as_bytes(), &mut self.messages);
        } else {
            let mut folded = String::new();
            fold_to(text, self.rules, &mut folded).ok()?;
            self.reserve(folded.len())?;
            append_joined(folded.as_bytes(), &mut self.messages);
        }
        Some(())
    }

    /// Makes room for the hash and the start of one more commit, and adds the hash.
    fn add_hash(&mut self, hash: &str) -> Option<()> {
        if self.is_empty() {
            self.hash_width = hash.len();
        }
        self.starts.try_reserve(1).ok()?;
        self.hashes.try_reserve(self.hash_width).ok()?;
        let end = self.hashes.len() + self.hash_width;
        let hash = hash.bytes().take(self.hash_width);
        self.hashes.extend(hash);
        self.hashes.resize(end, 0);
        Some(())
    }

    /// Makes room for `more` bytes of messages.
    fn reserve(&mut self, more: usize) -> Option<()> {
        let length = self.messages.len();
        let needed = length.checked_add(more)?;
        let capacity = grown_capacity(self.messages.capacity(), needed, self.limit)?;
        self.messages.try_reserve_exact(capacity - length).ok()
    }

    /// The commits that `query` finds, as places in the log, in order. Either the message has every word of it, in any
    /// order and also inside a longer word; or the query is a part of the hash, with at least `MIN_HASH_PART` digits.
    pub fn find(&self, query: &str) -> Vec<u32> {
        // Swift's `whitespacesAndNewlines` has the zero-width space, too.
        let is_space = |one: char| {
            one.is_whitespace() || one == '\u{200B}' && self.rules == TextRules::Canonical
        };
        let query = query.trim_matches(is_space);
        let mut found = self.find_words(query);
        if query.len() >= MIN_HASH_PART && query.bytes().all(|byte| byte.is_ascii_hexdigit()) {
            found.extend(self.find_hash_part(&query.to_ascii_lowercase()));
            found.sort();
            found.dedup();
        }
        found
    }

    fn find_words(&self, query: &str) -> Vec<u32> {
        let mut folded = Vec::new();
        append_joined(fold(query, self.rules).as_bytes(), &mut folded);
        let words = folded.split(|&byte| byte == b' ');
        let mut words = words.filter(|word| !word.is_empty()).map(Finder::new);
        let Some(first) = words.next() else {
            return Vec::new();
        };
        let mut found = self.messages_with(&first);
        for word in words {
            found.retain(|&at| word.find(self.message(at as usize)).is_some());
        }
        found
    }

    fn message(&self, at: usize) -> &[u8] {
        let end = self.starts.get(at + 1).copied();
        &self.messages[self.starts[at]..end.unwrap_or(self.messages.len())]
    }

    fn messages_with(&self, word: &Finder) -> Vec<u32> {
        let mut found = Vec::new();
        // The scan goes on at the start of this message.
        let (mut at, mut start) = (0, 0);
        while let Some(hit) = word.find(&self.messages[start..]) {
            let later = self.starts[at + 1..].iter();
            at += later.take_while(|&&later| later <= start + hit).count();
            found.push(at as u32);
            at += 1;
            let Some(&next) = self.starts.get(at) else {
                break;
            };
            start = next;
        }
        found
    }

    fn find_hash_part(&self, part: &str) -> Vec<u32> {
        let mut found = Vec::new();
        let word = Finder::new(part);
        let mut start = 0;
        while let Some(hit) = word.find(&self.hashes[start..]) {
            let hit = start + hit;
            let at = hit / self.hash_width;
            let next = (at + 1) * self.hash_width;
            // Else it spans two hashes, and another hit can begin before its end.
            let is_whole = hit + part.len() <= next;
            if is_whole {
                found.push(at as u32);
            }
            start = if is_whole { next } else { hit + 1 };
        }
        found
    }
}

/// How many bytes a buffer of `current` bytes grows to, so that it holds `needed`: at least twice as many, but no more
/// than `limit`. `None` when that is too little.
pub fn grown_capacity(current: usize, needed: usize, limit: usize) -> Option<usize> {
    if needed > limit {
        return None;
    }
    if needed <= current {
        return Some(current);
    }
    Some(current.saturating_mul(2).max(needed).min(limit))
}

/// Appends `text` with its ASCII letters in lowercase and one space for every run of what separates words, so that
/// "urgent fix", "urgent-fix" and "URGENT_fix" find each other.
fn append_joined(text: &[u8], to: &mut Vec<u8>) {
    let start = to.len();
    to.extend_from_slice(text);
    let added = &mut to[start..];
    let mut length = 0;
    let mut was_separator = false;
    for at in 0..added.len() {
        let byte = added[at];
        let is_separator = matches!(byte, b' ' | b'\t' | b'\n' | b'\r' | b'-' | b'_' | b'/');
        if is_separator && was_separator {
            continue;
        }
        was_separator = is_separator;
        added[length] = if is_separator {
            b' '
        } else {
            byte.to_ascii_lowercase()
        };
        length += 1;
    }
    to.truncate(start + length);
}

// MARK: - Folding

/// `text` without case and diacritics, as each app has always folded it.
///
/// `Canonical` is what Foundation's `folding(options: [.caseInsensitive, .diacriticInsensitive])` gives, down to its
/// oddities: only Latin, Greek and Cyrillic letters, and what else is below U+0510, lose their marks. `Ordinal` is the C#
/// app's own fold: every script loses its nonspacing marks, so there "か" finds "が".
pub fn fold(text: &str, rules: TextRules) -> String {
    let mut folded = String::new();
    fold_to(text, rules, &mut folded).expect("memory");
    folded
}

/// Appends the folded `text`. An error when there is no memory for a text of its length.
fn fold_to(text: &str, rules: TextRules, folded: &mut String) -> Result<(), TryReserveError> {
    folded.try_reserve(text.len())?;
    match rules {
        TextRules::Canonical => fold_canonical(text, folded),
        TextRules::Ordinal => fold_ordinal(text, folded),
    }
    Ok(())
}

fn fold_canonical(text: &str, folded: &mut String) {
    /// The first character that is no longer Latin, Greek or Cyrillic.
    const OTHER_SCRIPTS: char = '\u{510}';
    // The last base with the marks it keeps, which go into the order of their classes.
    let mut run = Vec::new();
    let add_run = |run: &mut Vec<char>, folded: &mut String| {
        run.sort_by_key(|&one| canonical_combining_class(one));
        folded.extend(run.drain(..));
    };
    let mut parts = Vec::new();
    let mut letters = String::new();
    // Whether the last base loses all its marks; `None` before the first base, which can itself be a mark.
    let mut loses_marks = None::<bool>;
    let mut loses_next_simple = false;
    for character in text.chars() {
        parts.clear();
        decompose_canonical(character, |part| parts.push(part));
        let is_simple = parts[0] < OTHER_SCRIPTS;
        if let Some(loses_marks) = loses_marks
            && is_extend(character)
        {
            if !(loses_marks || is_simple && loses_next_simple) {
                run.append(&mut parts);
            }
            loses_next_simple = false;
            continue;
        }
        add_run(&mut run, folded);
        let base = if is_simple { parts[0] } else { character };
        letters.clear();
        match expansion(base) {
            Some(text) => letters.push_str(text),
            None => add_lowercase(base, &mut letters, TextRules::Canonical),
        }
        // Not `is_simple`: a ligature can become Latin letters, and "Ⱥ" a letter from further up.
        loses_marks = Some(letters.starts_with(|first| first < OTHER_SCRIPTS));
        // Right behind a base of another script, and only when that has no other case.
        loses_next_simple = letters.chars().eq([base]);
        run.extend(letters.chars());
    }
    add_run(&mut run, folded);
}

fn fold_ordinal(text: &str, folded: &mut String) {
    let mut lowercase = String::with_capacity(text.len());
    for character in text.chars() {
        add_lowercase(character, &mut lowercase, TextRules::Ordinal);
    }
    let bases = lowercase.nfd().filter(|&one| !is_nonspacing_mark(one));
    let letters = bases.flat_map(|base| {
        let letters = expansion(base);
        let base = letters.is_none().then_some(base);
        letters.unwrap_or_default().chars().chain(base)
    });
    folded.extend(letters.nfc());
}

/// Unicode's `Grapheme_Extend`, and the skin tones of emoji.
fn is_extend(character: char) -> bool {
    // All that are no marks.
    let is_other = matches!(
        character,
        '\u{200C}' | '\u{FF9E}' | '\u{FF9F}' | '\u{1F3FB}'..='\u{1F3FF}' | '\u{E0020}'..='\u{E007F}'
    );
    is_other || is_combining_mark(character) && joins_a_letter(character)
}

/// Only these characters, and the joiner U+200D, make one legacy grapheme cluster with a letter before them.
fn joins_a_letter(character: char) -> bool {
    let mut bytes = [b'a'; 5];
    let length = character.encode_utf8(&mut bytes[1..]).len();
    let pair = str::from_utf8(&bytes[..=length]).expect("two characters");
    pair.graphemes(false).nth(1).is_none()
}

/// Whether .NET gives the character the category Mn. The C# code asked for each UTF-16 unit, so no character above U+FFFF
/// is one.
fn is_nonspacing_mark(character: char) -> bool {
    /// The marks of the other two categories that join a letter: the enclosing ones, then the spacing ones. Those that
    /// decompose are not here.
    const OTHER_MARKS: &str = "\u{488}\u{489}\u{1ABE}\u{20DD}\u{20DE}\u{20DF}\u{20E0}\u{20E2}\u{20E3}\u{20E4}\u{A670}\
        \u{A671}\u{A672}\
        \u{9BE}\u{9D7}\u{B3E}\u{B57}\u{BBE}\u{BD7}\u{CC2}\u{CD5}\u{CD6}\u{D3E}\u{D57}\u{DCF}\u{DDF}\u{1715}\u{1734}\
        \u{1B35}\u{1B44}\u{1BAA}\u{1BF2}\u{1BF3}\u{302E}\u{302F}\u{A953}\u{A9C0}";
    character <= '\u{FFFF}'
        && is_combining_mark(character)
        && joins_a_letter(character)
        && !OTHER_MARKS.contains(character)
}

/// What full case folding changes further than lowercasing does. The marks are gone before, so no character with one is
/// here.
fn expansion(character: char) -> Option<&'static str> {
    Some(match character {
        '\u{B5}' => "\u{3BC}",         // micro sign
        '\u{DF}' | '\u{1E9E}' => "ss", // sharp s
        '\u{149}' => "\u{2BC}n",       // n behind an apostrophe
        '\u{17F}' => "s",              // long s
        '\u{345}' => "\u{3B9}",        // iota below, without a letter above it
        '\u{3C2}' => "\u{3C3}",        // final sigma
        '\u{3D0}' => "\u{3B2}",        // beta symbol
        '\u{3D1}' => "\u{3B8}",        // theta symbol
        '\u{3D5}' => "\u{3C6}",        // phi symbol
        '\u{3D6}' => "\u{3C0}",        // pi symbol
        '\u{3F0}' => "\u{3BA}",        // kappa symbol
        '\u{3F1}' => "\u{3C1}",        // rho symbol
        '\u{3F5}' => "\u{3B5}",        // epsilon symbol
        '\u{587}' => "\u{565}\u{582}", // Armenian ligatures, here and at the end
        '\u{1E9A}' => "a\u{2BE}",      // a with a half ring
        '\u{FB00}' => "ff",            // Latin ligatures
        '\u{FB01}' => "fi",
        '\u{FB02}' => "fl",
        '\u{FB03}' => "ffi",
        '\u{FB04}' => "ffl",
        '\u{FB05}' | '\u{FB06}' => "st",
        '\u{FB13}' => "\u{574}\u{576}",
        '\u{FB14}' => "\u{574}\u{565}",
        '\u{FB15}' => "\u{574}\u{56B}",
        '\u{FB16}' => "\u{57E}\u{576}",
        '\u{FB17}' => "\u{574}\u{56D}",
        _ => return None,
    })
}
