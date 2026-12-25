//! Fuzzy ranking of a list's rows. Each word of the query must hit one of a row's texts: as the whole text, a prefix, a
//! word start, anywhere, or as an abbreviation in order ("chk" in "checkout"). A row's score is the sum of its words'
//! best hits.
//!
//! Positions and lengths count characters as a reader sees them (grapheme clusters).

use std::borrow::Cow;
use std::cmp::Reverse;

use unicode_normalization::char::{canonical_combining_class, is_combining_mark};
use unicode_normalization::{IsNormalized, UnicodeNormalization, is_nfc_quick};
use unicode_segmentation::UnicodeSegmentation;

use crate::TextRules;

/// Higher is a stronger hit. The numbers cross the C interface; only their order counts.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
#[repr(u32)]
pub enum Hit {
    Abbreviation = 2,
    Contains = 3,
    WordStart = 4,
    Prefix = 5,
    Exact = 6,
}

/// The words of a query, lowercased. An empty query has none.
pub fn keywords(query: &str, rules: TextRules) -> Vec<String> {
    let mut words = vec![String::new()];
    // To Swift, a space with a mark on it is one character, and still a space.
    let mut add = |piece: &str| match piece.chars().next() {
        Some(first) if first.is_whitespace() => words.push(String::new()),
        _ => {
            let word = words.last_mut().expect("starts with one");
            piece
                .chars()
                .for_each(|one| add_lowercase(one, word, rules));
        }
    };
    match rules {
        TextRules::Canonical => query.graphemes(true).for_each(&mut add),
        TextRules::Ordinal => query.split_inclusive(|_| true).for_each(&mut add),
    }
    words.retain(|word| !word.is_empty());
    words
}

/// Not `str::to_lowercase`, which knows the other sigma at the end of a word: the apps do not.
pub(crate) fn add_lowercase(character: char, word: &mut String, rules: TextRules) {
    let lowercase = character.to_lowercase();
    // Only the capital I with a dot gives two.
    if rules == TextRules::Ordinal && lowercase.len() > 1 {
        word.push(character);
    } else {
        word.extend(lowercase);
    }
}

/// The places of the rows that every word of `query` hits, the best score first, at most `limit`. On equal scores the
/// shorter first text (the title) wins, as the tighter match, then the order of the rows. A row is its texts, already
/// lowercased. An empty query gives the first rows.
pub fn rank<'a>(
    rows: impl Iterator<Item = &'a [&'a str]>,
    query: &str,
    limit: usize,
    rules: TextRules,
) -> Vec<usize> {
    let words = keywords(query, rules);
    if words.is_empty() {
        return rows.take(limit).enumerate().map(|(row, _)| row).collect();
    }
    let words: Vec<_> = words.iter().map(|word| normalized(word, rules)).collect();
    let words: Vec<_> = words.iter().map(|word| Text::new(word, rules)).collect();
    let mut hits = Vec::new();
    // Of each word, in any text of the row.
    let mut best = vec![None; words.len()];
    for (row, texts) in rows.enumerate() {
        best.fill(None);
        let mut title = 0;
        for (place, text) in texts.iter().enumerate() {
            let text = normalized(text, rules);
            let text = Text::new(&text, rules);
            if place == 0 {
                title = text.len();
            }
            for (best, word) in best.iter_mut().zip(&words) {
                *best = (*best).max(word.hit(&text, rules));
            }
        }
        let score: Option<u32> = best.iter().map(|hit| hit.map(|hit| hit as u32)).sum();
        if let Some(score) = score {
            hits.push((Reverse(score), title, row));
        }
    }
    hits.sort_unstable();
    hits.truncate(limit);
    hits.into_iter().map(|(_, _, row)| row).collect()
}

/// The best hit of one word in one text, both lowercased.
pub fn hit(word: &str, text: &str, rules: TextRules) -> Option<Hit> {
    let (word, text) = (normalized(word, rules), normalized(text, rules));
    Text::new(&word, rules).hit(&Text::new(&text, rules), rules)
}

/// `text` in the form in which equal characters have equal bytes.
pub(crate) fn normalized(text: &str, rules: TextRules) -> Cow<'_, str> {
    let is_normal = rules == TextRules::Ordinal
        || text.is_ascii()
        || is_nfc_quick(text.chars()) == IsNormalized::Yes;
    if is_normal {
        text.into()
    } else {
        text.nfc().collect()
    }
}

/// The characters of a text.
enum Text<'a> {
    /// One byte each. Most rows are like that, and it is many times faster.
    Ascii(&'a [u8]),
    Other(Vec<&'a str>),
}

impl<'a> Text<'a> {
    fn new(text: &'a str, rules: TextRules) -> Self {
        // A CRLF is one character.
        if text.is_ascii() && !text.contains('\r') {
            return Self::Ascii(text.as_bytes());
        }
        Self::Other(characters(text, rules))
    }

    fn len(&self) -> usize {
        match self {
            Self::Ascii(text) => text.len(),
            Self::Other(text) => text.len(),
        }
    }

    /// The hit of this word in `text`.
    fn hit(&self, text: &Text, rules: TextRules) -> Option<Hit> {
        let is_letter = |character: &&str| {
            let first = character.chars().next();
            first.is_some_and(|first| is_letter(first, rules))
        };
        match (self, text) {
            (Self::Ascii(word), Text::Ascii(text)) => {
                find(word, text, |byte| byte.is_ascii_alphabetic())
            }
            (Self::Ascii(word), Text::Other(text)) => {
                let word = str::from_utf8(word).expect("ASCII");
                let word: Vec<_> = word.split_inclusive(|_| true).collect();
                find(&word, text, is_letter)
            }
            // One of its characters is not ASCII, or a CRLF.
            (Self::Other(_), Text::Ascii(_)) => None,
            (Self::Other(word), Text::Other(text)) => find(word, text, is_letter),
        }
    }
}

/// The characters of a text as each app counts them.
pub(crate) fn characters(text: &str, rules: TextRules) -> Vec<&str> {
    let mut characters = Vec::with_capacity(text.len());
    for character in text.graphemes(true) {
        match rules {
            TextRules::Canonical => characters.push(character),
            TextRules::Ordinal => push_conjunct(&mut characters, character),
        }
    }
    characters
}

/// .NET does not join the consonants of an Indic conjunct into one character, as Unicode does since version 15.1: a
/// consonant behind a virama starts another one.
fn push_conjunct<'a>(characters: &mut Vec<&'a str>, conjunct: &'a str) {
    const VIRAMA: u8 = 9;
    // Letters that belong to the character before them, as marks do.
    let is_mark = |one| {
        is_combining_mark(one) || matches!(one, '\u{E33}' | '\u{EB3}' | '\u{FF9E}' | '\u{FF9F}')
    };
    let (mut start, mut is_joined) = (0, false);
    for (at, one) in conjunct.char_indices() {
        if is_joined && one.is_alphabetic() && !is_mark(one) {
            characters.push(&conjunct[start..at]);
            (start, is_joined) = (at, false);
        }
        is_joined |= canonical_combining_class(one) == VIRAMA;
    }
    characters.push(&conjunct[start..]);
}

fn is_letter(character: char, rules: TextRules) -> bool {
    // What Unicode calls alphabetic besides the letters: many marks, and letters in circles and squares.
    let is_other = || {
        is_combining_mark(character)
            || matches!(character, '\u{24B6}'..='\u{24E9}' | '\u{1F130}'..='\u{1F189}')
    };
    character.is_alphabetic() && (rules == TextRules::Canonical || !is_other())
}

fn find<T: PartialEq>(word: &[T], text: &[T], is_letter: impl Fn(&T) -> bool) -> Option<Hit> {
    if word == text || word.is_empty() {
        return Some(Hit::Exact);
    }
    let last = text.len().checked_sub(word.len())?;
    let mut best = None;
    for at in 0..=last {
        // The first character alone rules out most places.
        if text[at] != word[0] || !text[at..].starts_with(word) {
            continue;
        }
        if at == 0 {
            return Some(Hit::Prefix);
        }
        if !is_letter(&text[at - 1]) {
            return Some(Hit::WordStart);
        }
        best = Some(Hit::Contains);
    }
    best.or_else(|| is_abbreviation(word, text).then_some(Hit::Abbreviation))
}

/// The word's characters appear in order and close together, so the scattered letters of a long title are no hit. Two
/// letters stay together: "id" still means id.
fn is_abbreviation<T: PartialEq>(word: &[T], text: &[T]) -> bool {
    if word.len() <= 2 {
        return false;
    }
    let position = |from: usize, character: &T| {
        let place = text[from..].iter().position(|one| one == character);
        place.map(|place| from + place)
    };
    let mut start = 0;
    while let Some(first) = position(start, &word[0]) {
        let mut rest = word[1..].iter();
        let Some(last) = rest.try_fold(first, |last, character| position(last + 1, character))
        else {
            // Nor from a later start.
            return false;
        };
        if last - first < word.len() * 3 {
            return true;
        }
        start = first + 1;
    }
    false
}
