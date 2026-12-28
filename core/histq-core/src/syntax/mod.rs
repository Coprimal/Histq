//! Syntax colours: one generic scanner, driven by a `Language`. It takes one line at a time, and the state at the end of
//! a line starts the next one, so a caller can scan only the lines it shows and keep the state of each.
//!
//! Text is UTF-16, because token offsets are UTF-16 units in both apps.

mod languages;
mod lines;

pub use languages::Language;
pub use lines::{OldLines, Run, TextScan, scan_text};

use crate::TextRules;

/// The numbers cross the C interface, where 6 is plain text.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u32)]
pub enum TokenKind {
    Keyword,
    String,
    Number,
    Comment,
    Type,
    Punctuation,
    /// Only in a `Run`: the gaps between tokens are plain.
    Plain,
}

/// A coloured run of one line.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Token {
    /// UTF-16 units from the start of the line.
    pub start: u32,
    pub length: u32,
    pub kind: TokenKind,
}

/// What is still open at the end of a line. The rules index the lists of the `Language`.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum ScanState {
    #[default]
    Code,
    BlockComment {
        rule: u8,
        /// Counts nested openings.
        depth: u32,
    },
    String {
        rule: u8,
    },
}

impl ScanState {
    /// From the lowest bit: 8 bits what is open, 8 bits the rule, 16 zero, 32 bits the depth. 0 starts a file.
    pub fn pack(self) -> u64 {
        match self {
            Self::Code => 0,
            Self::BlockComment { rule, depth } => 1 | u64::from(rule) << 8 | u64::from(depth) << 32,
            Self::String { rule } => 2 | u64::from(rule) << 8,
        }
    }

    /// `None` for a value that `pack` cannot give for this language.
    pub fn unpack(packed: u64, language: &Language) -> Option<Self> {
        let rule = (packed >> 8) as u8;
        let state = match packed as u8 {
            0 => Self::Code,
            1 => Self::BlockComment {
                rule,
                depth: (packed >> 32) as u32,
            },
            2 => Self::String { rule },
            _ => return None,
        };
        let is_known = match state {
            Self::Code => true,
            Self::BlockComment { rule, depth } => {
                usize::from(rule) < language.block_comments.len() && depth > 0
            }
            Self::String { rule } => language
                .strings
                .get(usize::from(rule))
                .is_some_and(|rule| rule.multiline),
        };
        (is_known && state.pack() == packed).then_some(state)
    }
}

// MARK: - Units

const UNDERSCORE: u16 = b'_' as u16;
const BACKSLASH: u16 = b'\\' as u16;
/// The Kelvin sign, which is canonically equal to `K`: no other unit is equal to a letter of a keyword.
const KELVIN: u16 = 0x212A;

fn is_digit(unit: u16) -> bool {
    (0x30..=0x39).contains(&unit)
}

fn is_upper(unit: u16) -> bool {
    (0x41..=0x5A).contains(&unit)
}

fn is_letter(unit: u16) -> bool {
    is_upper(unit) || (0x61..=0x7A).contains(&unit)
}

fn is_space(unit: u16) -> bool {
    matches!(unit, 0x20 | 0x09 | 0x0D | 0x0C | 0x0B)
}

/// Units that are not ASCII (accented letters, CJK, surrogates) count as part of a word.
fn is_word(unit: u16) -> bool {
    is_letter(unit) || is_digit(unit) || unit == UNDERSCORE || unit >= 0x80
}

fn is_punctuation(unit: u16) -> bool {
    matches!(unit, 0x21..=0x2F | 0x3A..=0x40 | 0x5B..=0x5E | 0x60 | 0x7B..=0x7E)
}

/// An ASCII delimiter begins at `at`.
fn matches_at(text: &[u16], at: usize, delimiter: &str) -> bool {
    let mut bytes = delimiter.bytes().enumerate();
    bytes.all(|(place, byte)| text.get(at + place) == Some(&byte.into()))
}

// MARK: - Scanner

/// Adds the tokens of one line, without its line break, to `tokens`: in order, not overlapping. Takes the state at the
/// end of the line before and returns the one at the end of this line. A line has less than 4G units.
pub fn scan_line(
    text: &[u16],
    state: ScanState,
    language: &Language,
    rules: TextRules,
    tokens: &mut Vec<Token>,
) -> ScanState {
    let mut scanner = Scanner {
        text,
        language,
        rules,
        tokens,
        state,
    };
    let mut at = match state {
        ScanState::Code => match language.line_prefix_kind(text) {
            Some(kind) => scanner.emit(0, text.len(), kind),
            None => 0,
        },
        ScanState::BlockComment { rule, depth } => scanner.block_comment(0, 0, rule, depth),
        ScanState::String { rule } => scanner.string(0, 0, rule),
    };
    while at < text.len() {
        at = scanner.step(at);
    }
    scanner.state
}

struct Scanner<'a> {
    text: &'a [u16],
    language: &'a Language,
    rules: TextRules,
    tokens: &'a mut Vec<Token>,
    state: ScanState,
}

/// What begins at a place in code.
enum Construct {
    LineComment,
    BlockComment(usize),
    String(usize),
}

impl Scanner<'_> {
    /// Scans what starts at `at`, which is in code, and returns where the next thing starts, always behind `at`.
    fn step(&mut self, at: usize) -> usize {
        let (text, language) = (self.text, self.language);
        let unit = text[at];
        if is_space(unit) {
            return at + 1;
        }
        match self.construct_at(at) {
            Some(Construct::LineComment) => return self.emit(at, text.len(), TokenKind::Comment),
            Some(Construct::BlockComment(rule)) => {
                let body = at + language.block_comments[rule].open.len();
                return self.block_comment(body, at, rule as u8, 1);
            }
            Some(Construct::String(rule)) => {
                let literal = &language.strings[rule];
                if !literal.is_character {
                    return self.string(at + literal.open.len(), at, rule as u8);
                }
                // The last rule of every language that has one, so no other string can start here.
                if let Some(end) = self.character_end(at + 1, literal.close) {
                    return self.emit(at, end, TokenKind::String);
                }
            }
            None => {}
        }
        if is_digit(unit) {
            return self.number(at);
        }
        if (is_word(unit) || language.starts_identifier(unit) || language.is_directive(unit))
            && let Some(end) = self.word(at)
        {
            return end;
        }
        if is_punctuation(unit) {
            let more = text[at + 1..].iter().enumerate();
            // A run stops where a comment or string starts: `);//`, `=("`.
            let more = more
                .take_while(|&(more, &unit)| {
                    is_punctuation(unit) && self.construct_at(at + 1 + more).is_none()
                })
                .count();
            let end = at + 1 + more;
            if language.highlights_punctuation {
                self.emit(at, end, TokenKind::Punctuation);
            }
            return end;
        }
        at + 1
    }

    /// Also for a character literal that never closes.
    fn construct_at(&self, at: usize) -> Option<Construct> {
        let (text, language) = (self.text, self.language);
        if !language.may_open(text[at]) {
            return None;
        }
        let is_open = |delimiter: &str| matches_at(text, at, delimiter);
        let may_comment =
            !language.line_comments_after_space_only || at == 0 || is_space(text[at - 1]);
        if may_comment && language.line_comments.iter().any(|open| is_open(open)) {
            return Some(Construct::LineComment);
        }
        let mut comments = language.block_comments.iter();
        if let Some(rule) = comments.position(|rule| is_open(rule.open)) {
            return Some(Construct::BlockComment(rule));
        }
        let mut strings = language.strings.iter();
        let rule = strings.position(|rule| is_open(rule.open))?;
        Some(Construct::String(rule))
    }

    /// Scans a comment's body from `at` to its close or the line's end, and emits it from `start`.
    fn block_comment(&mut self, mut at: usize, start: usize, rule: u8, mut depth: u32) -> usize {
        let comment = &self.language.block_comments[usize::from(rule)];
        while at < self.text.len() {
            if matches_at(self.text, at, comment.close) {
                at += comment.close.len();
                depth -= 1;
                if depth == 0 {
                    self.state = ScanState::Code;
                    return self.emit(start, at, TokenKind::Comment);
                }
            } else if comment.nests && matches_at(self.text, at, comment.open) {
                at += comment.open.len();
                depth = depth.saturating_add(1);
            } else {
                at += 1;
            }
        }
        self.state = ScanState::BlockComment { rule, depth };
        self.emit(start, self.text.len(), TokenKind::Comment)
    }

    /// Scans a string's body from `at` to its close or the line's end, and emits it from `start`. An unclosed one ends
    /// here, unless its rule goes on in the next line.
    fn string(&mut self, mut at: usize, start: usize, rule: u8) -> usize {
        let literal = &self.language.strings[usize::from(rule)];
        while at < self.text.len() {
            if literal.escapes && self.text[at] == BACKSLASH {
                at += 2;
            } else if matches_at(self.text, at, literal.close) {
                self.state = ScanState::Code;
                return self.emit(start, at + literal.close.len(), TokenKind::String);
            } else {
                at += 1;
            }
        }
        self.state = if literal.multiline {
            ScanState::String { rule }
        } else {
            ScanState::Code
        };
        self.emit(start, self.text.len(), TokenKind::String)
    }

    /// The end of a character literal whose body starts at `at`: one character or one escape sequence, then `close`.
    /// `None` when it does not close that way, as a Rust lifetime `'a`.
    fn character_end(&self, at: usize, close: &str) -> Option<usize> {
        let closes_at = |at| matches_at(self.text, at, close).then_some(at + close.len());
        let first = *self.text.get(at)?;
        if first == BACKSLASH {
            // `\n`, `\x41`, `\u{1F600}`: it closes within a short distance.
            return (at + 2..=at + 12).find_map(closes_at);
        }
        let is_high = |unit| (0xD800..0xDC00).contains(&unit);
        let is_low = |unit| (0xDC00..0xE000).contains(&unit);
        let next = self.text.get(at + 1).copied();
        let is_pair = is_high(first)
            // Swift replaces a surrogate without its other half; C# takes it for a whole pair.
            && (self.rules == TextRules::Ordinal || next.is_some_and(is_low));
        closes_at(at + if is_pair { 2 } else { 1 })
    }

    /// `42`, `2.5`, `0x1F`, `1_000`, `10px`, `1e9`: digits, letters and `_`, and one `.` when a digit follows, so `1..5`
    /// keeps its operator.
    fn number(&mut self, at: usize) -> usize {
        let text = self.text;
        let mut end = at + 1;
        let mut saw_dot = false;
        while let Some(&unit) = text.get(end) {
            let is_dot = unit == u16::from(b'.')
                && !saw_dot
                && text.get(end + 1).is_some_and(|&next| is_digit(next));
            if !is_dot && !is_letter(unit) && !is_digit(unit) && unit != UNDERSCORE {
                break;
            }
            saw_dot |= is_dot;
            end += 1;
        }
        if self.language.highlights_numbers {
            self.emit(at, end, TokenKind::Number);
        }
        end
    }

    /// An identifier, keyword, type or directive; `None` when no word follows a prefix (a lone `@` or `$`).
    fn word(&mut self, at: usize) -> Option<usize> {
        let first = self.text[at];
        let is_directive = self.language.is_directive(first);
        let is_prefixed = is_directive || self.language.starts_identifier(first);
        let is_part = |&&unit: &&u16| is_word(unit) || self.language.continues_identifier(unit);
        let end = at + 1 + self.text[at + 1..].iter().take_while(is_part).count();
        if is_prefixed && end == at + 1 {
            return None;
        }
        if let Some(kind) = self.word_kind(at, end, is_directive) {
            self.emit(at, end, kind);
        }
        Some(end)
    }

    fn word_kind(&self, start: usize, end: usize, is_directive: bool) -> Option<TokenKind> {
        let (text, language) = (self.text, self.language);
        if let Some(kind) = language.word_kind(&text[start..end], self.rules) {
            return Some(kind);
        }
        let unit_is = |at: usize, byte: u8| text[at] == u16::from(byte);
        let is_key = || {
            end < text.len()
                && unit_is(end, b':')
                && text.get(end + 1).is_none_or(|&next| is_space(next))
        };
        let is_tag = || {
            start > 0 && unit_is(start - 1, b'<')
                || start > 1 && unit_is(start - 1, b'/') && unit_is(start - 2, b'<')
        };
        if is_directive || language.colon_keys && is_key() || language.tag_keywords && is_tag() {
            return Some(TokenKind::Keyword);
        }
        (language.capitalized_types && is_upper(text[start])).then_some(TokenKind::Type)
    }

    /// Returns `end`. An escape at the end of a line can point behind it.
    fn emit(&mut self, start: usize, end: usize, kind: TokenKind) -> usize {
        let end = end.min(self.text.len());
        if end > start {
            self.tokens.push(Token {
                start: start as u32,
                length: (end - start) as u32,
                kind,
            });
        }
        end
    }
}
