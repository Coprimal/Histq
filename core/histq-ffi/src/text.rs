//! The calls on text: syntax colours, the fuzzy ranking and the fold of the commit search. The header has their messages.

use std::borrow::Cow;

use histq_core::TextRules;
use histq_core::commit_search;
use histq_core::fuzzy;
use histq_core::syntax::{Language, OldLines, ScanState, scan_line, scan_text};
use serde::{Deserialize, Serialize};

use crate::{Error, Message};

/// Text in a request. It is borrowed from the message when it has no escapes.
pub(crate) type Text<'a> = Cow<'a, str>;

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "snake_case")]
pub(crate) enum Rules {
    Canonical,
    Ordinal,
}

impl From<Rules> for TextRules {
    fn from(rules: Rules) -> Self {
        match rules {
            Rules::Canonical => Self::Canonical,
            Rules::Ordinal => Self::Ordinal,
        }
    }
}

/// Reads a byte section from its start.
pub(crate) struct Reader<'a>(pub &'a [u8]);

impl<'a> Reader<'a> {
    pub fn take(&mut self, length: usize) -> Result<&'a [u8], Error> {
        let (taken, rest) = self.0.split_at_checked(length).ok_or_else(bad_bytes)?;
        self.0 = rest;
        Ok(taken)
    }

    /// The next `count` groups of `N` bytes.
    pub fn groups<const N: usize>(&mut self, count: u32) -> Result<&'a [[u8; N]], Error> {
        let length = (count as usize).checked_mul(N).ok_or_else(bad_bytes)?;
        Ok(self.take(length)?.as_chunks().0)
    }

    pub fn number(&mut self) -> Result<u32, Error> {
        Ok(u32::from_le_bytes(self.groups(1)?[0]))
    }

    /// A length and a text.
    pub fn text(&mut self) -> Result<&'a str, Error> {
        let length = self.number()?;
        str::from_utf8(self.take(length as usize)?).map_err(|_| bad_bytes())
    }
}

pub(crate) fn bad_bytes() -> Error {
    Error::invalid_field("bytes")
}

pub(crate) fn too_large() -> Error {
    Error::new("too_large")
}

// MARK: - Syntax

#[derive(Serialize)]
struct Languages {
    languages: Vec<&'static str>,
}

pub(crate) fn languages() -> Message {
    let languages = Language::all().iter().map(|language| language.name);
    let languages = languages.collect();
    Message::new(&Languages { languages }, Vec::new())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct LanguageOf<'a> {
    #[serde(borrow)]
    path: Text<'a>,
    rules: Rules,
}

#[derive(Serialize)]
struct FoundLanguage {
    language: Option<&'static str>,
}

impl LanguageOf<'_> {
    pub fn run(&self) -> Message {
        let language = Language::for_path(&self.path, self.rules.into());
        let language = language.map(|language| language.name);
        Message::new(&FoundLanguage { language }, Vec::new())
    }
}

fn language_named(name: &str) -> Result<&'static Language, Error> {
    Language::named(name).ok_or_else(|| Error::invalid_field("language"))
}

fn state_from(packed: u64, language: &Language) -> Result<ScanState, Error> {
    ScanState::unpack(packed, language).ok_or_else(|| Error::invalid_field("state"))
}

/// Three numbers in a row, for a token or a run.
fn triple(first: u32, second: u32, third: u32) -> [u8; 12] {
    let mut bytes = [0; 12];
    bytes[..4].copy_from_slice(&first.to_le_bytes());
    bytes[4..8].copy_from_slice(&second.to_le_bytes());
    bytes[8..].copy_from_slice(&third.to_le_bytes());
    bytes
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Scan<'a> {
    #[serde(borrow)]
    language: Text<'a>,
    rules: Rules,
}

impl Scan<'_> {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let language = language_named(&self.language)?;
        let mut bytes = Reader(bytes);
        let state = u64::from_le_bytes(bytes.groups(1)?[0]);
        let mut state = state_from(state, language)?;
        let count = bytes.number()?;
        let lengths = bytes.groups(count)?;

        let mut line = Vec::new();
        // About what code has. A line alone is so short that growing would take as long as the scan.
        let mut tokens = Vec::with_capacity(bytes.0.len() / 8);
        let mut ends = Vec::with_capacity(lengths.len());
        for &length in lengths {
            let units = bytes.groups(u32::from_le_bytes(length))?;
            line.clear();
            line.extend(units.iter().copied().map(u16::from_le_bytes));
            let before = tokens.len();
            state = scan_line(&line, state, language, self.rules.into(), &mut tokens);
            ends.push((state.pack(), (tokens.len() - before) as u32));
        }
        if !bytes.0.is_empty() {
            return Err(bad_bytes());
        }

        let mut reply = Vec::with_capacity(ends.len() * 12 + tokens.len() * 12);
        reply.extend(ends.iter().flat_map(|(state, _)| state.to_le_bytes()));
        reply.extend(ends.iter().flat_map(|(_, count)| count.to_le_bytes()));
        for token in &tokens {
            let token = triple(token.start, token.length, token.kind as u32);
            reply.extend_from_slice(&token);
        }
        Ok(Message {
            json: Vec::new(),
            bytes: reply,
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ScanText<'a> {
    #[serde(borrow)]
    language: Text<'a>,
    rules: Rules,
    #[serde(default)]
    start: u32,
    #[serde(default)]
    state: u64,
    old: Option<Old>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Old {
    lines: u32,
    length: u32,
    unchanged: u32,
    max_runs: Option<usize>,
}

#[derive(Serialize)]
struct Scanned {
    lines: usize,
    runs: usize,
    end: u32,
    kept: Option<usize>,
}

impl ScanText<'_> {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let language = language_named(&self.language)?;
        let state = state_from(self.state, language)?;
        let mut bytes = Reader(bytes);
        let lines = self.old.as_ref().map_or(0, |old| old.lines);
        let states = bytes.groups(lines)?.iter().copied();
        let states: Vec<_> = states.map(u64::from_le_bytes).collect();
        let starts = bytes.groups(lines)?.iter().copied();
        let starts: Vec<_> = starts.map(u32::from_le_bytes).collect();
        let old = self.old.as_ref().map(|old| OldLines {
            starts: &starts,
            states: &states,
            length: old.length,
            unchanged: old.unchanged,
            max_runs: old.max_runs.unwrap_or(usize::MAX),
        });
        let (units, rest) = bytes.0.as_chunks();
        if !rest.is_empty() {
            return Err(bad_bytes());
        }
        let units: Vec<_> = units.iter().copied().map(u16::from_le_bytes).collect();

        let rules = self.rules.into();
        let scan = scan_text(&units, self.start, state, language, rules, old.as_ref());
        let scan = scan.ok_or_else(too_large)?;
        let mut reply = Vec::with_capacity(scan.states.len() * 12 + scan.runs.len() * 12);
        reply.extend(scan.states.iter().flat_map(|state| state.to_le_bytes()));
        reply.extend(scan.starts.iter().flat_map(|start| start.to_le_bytes()));
        for run in &scan.runs {
            reply.extend_from_slice(&triple(run.start, run.length, run.kind as u32));
        }
        let scanned = Scanned {
            lines: scan.states.len(),
            runs: scan.runs.len(),
            end: scan.end,
            kept: scan.kept,
        };
        Ok(Message::new(&scanned, reply))
    }
}

// MARK: - Fuzzy ranking

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Rank<'a> {
    #[serde(borrow)]
    query: Text<'a>,
    limit: usize,
    rules: Rules,
}

impl Rank<'_> {
    pub fn run(&self, bytes: &[u8]) -> Result<Message, Error> {
        let mut bytes = Reader(bytes);
        let mut texts = Vec::new();
        let mut counts = Vec::new();
        while !bytes.0.is_empty() {
            let count = bytes.number()?;
            for _ in 0..count {
                texts.push(bytes.text()?);
            }
            counts.push(count as usize);
        }
        let mut rest = &texts[..];
        let rows = counts.iter().map(|&count| {
            let (row, behind) = rest.split_at(count);
            rest = behind;
            row
        });
        let ranked = fuzzy::rank(rows, &self.query, self.limit, self.rules.into());
        let mut reply = Vec::with_capacity(ranked.len() * 4);
        for row in ranked {
            let row = u32::try_from(row).map_err(|_| too_large())?;
            reply.extend_from_slice(&row.to_le_bytes());
        }
        Ok(Message {
            json: Vec::new(),
            bytes: reply,
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Score<'a> {
    #[serde(borrow)]
    word: Text<'a>,
    #[serde(borrow)]
    text: Text<'a>,
    rules: Rules,
}

#[derive(Serialize)]
struct Scored {
    score: Option<u32>,
}

impl Score<'_> {
    pub fn run(&self) -> Message {
        let hit = fuzzy::hit(&self.word, &self.text, self.rules.into());
        let score = hit.map(|hit| hit as u32);
        Message::new(&Scored { score }, Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Keywords<'a> {
    #[serde(borrow)]
    query: Text<'a>,
    rules: Rules,
}

#[derive(Serialize)]
struct FoundKeywords {
    keywords: Vec<String>,
}

impl Keywords<'_> {
    pub fn run(&self) -> Message {
        let keywords = fuzzy::keywords(&self.query, self.rules.into());
        Message::new(&FoundKeywords { keywords }, Vec::new())
    }
}

// MARK: - Folding

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Fold<'a> {
    #[serde(borrow)]
    text: Text<'a>,
    rules: Rules,
}

#[derive(Serialize)]
struct Folded {
    text: String,
}

impl Fold<'_> {
    pub fn run(&self) -> Message {
        let text = commit_search::fold(&self.text, self.rules.into());
        Message::new(&Folded { text }, Vec::new())
    }
}
