//! The colours of a whole text, and the state at the end of each line. An edit scans again from its own line and stops at
//! the first line behind it that ends in the state the last scan had there: from there on the old colours are right.

use super::{Language, ScanState, TokenKind, scan_line};
use crate::TextRules;

const LINE_FEED: u16 = 0x0A;
const CARRIAGE_RETURN: u16 = 0x0D;

/// A coloured run of a text. The runs of a scan cover all it scanned, plain gaps and line breaks included, and neighbours
/// differ in kind.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Run {
    /// UTF-16 units from the start of the text.
    pub start: u32,
    pub length: u32,
    pub kind: TokenKind,
}

/// The last scan of a text, before it changed. Lines can be left out: at the start those before the line that ends where
/// the new scan starts, at the end any number.
#[derive(Clone, Copy, Debug)]
pub struct OldLines<'a> {
    /// Where each line started in the old text, in order.
    pub starts: &'a [u32],
    /// The state at the end of each of these lines, packed.
    pub states: &'a [u64],
    /// The units of the old text.
    pub length: u32,
    /// How many units at the end of the text did not change.
    pub unchanged: u32,
    /// With more runs than this the scan goes on to the end.
    pub max_runs: usize,
}

#[derive(Debug, Default, PartialEq, Eq)]
pub struct TextScan {
    pub runs: Vec<Run>,
    /// Of the lines scanned.
    pub starts: Vec<u32>,
    pub states: Vec<u64>,
    /// Where the runs end: the start of a line, or the text's end.
    pub end: u32,
    /// The old lines from here on follow the scanned ones, moved by the change of length. `None` when the scan reached
    /// the text's end.
    pub kept: Option<usize>,
}

/// Scans the end of a text, from a line that starts at `start` with `state` as the state of the line before it. The whole
/// text: 0 and `ScanState::Code`. `None` when the text has 4G units or more.
pub fn scan_text(
    text: &[u16],
    start: u32,
    state: ScanState,
    language: &Language,
    rules: TextRules,
    old: Option<&OldLines>,
) -> Option<TextScan> {
    let length = u32::try_from(text.len()).ok()?.checked_add(start)?;
    let mut scan = TextScan {
        end: start,
        ..TextScan::default()
    };
    let mut state = state;
    let mut tokens = Vec::new();
    // Places in `text`. Those in the scan are `start` more, which fits.
    let mut line = 0;
    loop {
        let line_break = text[line..].iter().position(|&unit| unit == LINE_FEED);
        let end = line_break.map_or(text.len(), |length| line + length);
        // The CR of a CRLF is not scanned.
        let content = match &text[line..end] {
            [content @ .., CARRIAGE_RETURN] => content,
            content => content,
        };
        tokens.clear();
        state = scan_line(content, state, language, rules, &mut tokens);
        let line_start = start + line as u32;
        scan.starts.push(line_start);
        scan.states.push(state.pack());
        for token in &tokens {
            scan.fill(line_start + token.start);
            scan.add(token.length, token.kind);
        }
        if line_break.is_none() {
            scan.fill(length);
            return Some(scan);
        }
        line = end + 1;
        let next = start + line as u32;
        scan.fill(next);
        if let Some(old) = old
            && scan.runs.len() <= old.max_runs
            && let Some(kept) = old.same_line(next, length, scan.states[scan.states.len() - 1])
        {
            scan.kept = Some(kept);
            return Some(scan);
        }
    }
}

impl TextScan {
    /// The gap up to `end` is plain.
    fn fill(&mut self, end: u32) {
        self.add(end - self.end, TokenKind::Plain);
    }

    fn add(&mut self, length: u32, kind: TokenKind) {
        if length == 0 {
            return;
        }
        match self.runs.last_mut() {
            Some(last) if last.kind == kind => last.length += length,
            _ => self.runs.push(Run {
                start: self.end,
                length,
                kind,
            }),
        }
        self.end += length;
    }
}

impl OldLines<'_> {
    /// The old line that starts where the line at `next` does now, when its line break is in the unchanged end and the
    /// line before it ended in the same state.
    fn same_line(&self, next: u32, length: u32, state: u64) -> Option<usize> {
        let behind = length - next;
        // The line break itself did not change either.
        if behind >= self.unchanged {
            return None;
        }
        let line = self
            .starts
            .binary_search(&self.length.checked_sub(behind)?)
            .ok()?;
        let before = line.checked_sub(1)?;
        (self.states.get(before) == Some(&state)).then_some(line)
    }
}
