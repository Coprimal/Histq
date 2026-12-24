//! S8: syntax colours, one line at a time, ported from `SyntaxScanner.swift`, `SyntaxLines.swift` and
//! `LanguageTable.swift`. The state at the end of a line starts the next one, so a caller can scan only the lines it
//! shows and keep the state of each.
//!
//! Text is UTF-16, because token offsets are UTF-16 units in both apps. So far only Swift source: phase 6 adds the other
//! languages, and with them the fields of `Language` that Swift does not use (single-line and raw string rules,
//! character literals, built-in types, keys, tags, line prefixes, case-insensitive keywords).

use std::ops::Range;
use std::sync::LazyLock;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u32)]
pub enum TokenKind {
    Keyword,
    String,
    Number,
    Comment,
    Type,
    Punctuation,
}

/// A coloured run of one line. The gaps between tokens are plain.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Token {
    /// UTF-16 units from the start of the line.
    pub start: u32,
    pub length: u32,
    pub kind: TokenKind,
}

/// What is still open at the end of a line. The rules index the lists of `Language`.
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

    /// `None` for a value `pack` cannot give for this language.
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

// MARK: - Languages

struct StringRule {
    open: Vec<u16>,
    close: Vec<u16>,
    /// An unclosed one goes on in the next line; otherwise it ends with its line.
    multiline: bool,
}

/// Block comments nest.
struct BlockComment {
    open: Vec<u16>,
    close: Vec<u16>,
}

pub struct Language {
    line_comments: Vec<Vec<u16>>,
    block_comments: Vec<BlockComment>,
    /// Longest delimiters first.
    strings: Vec<StringRule>,
    /// Sorted.
    keywords: Vec<&'static str>,
    /// Units that start an attribute or directive: the whole word is a keyword.
    directive_prefixes: Vec<u16>,
}

fn units(text: &str) -> Vec<u16> {
    text.encode_utf16().collect()
}

fn words(text: &'static str) -> Vec<&'static str> {
    let mut words: Vec<_> = text.split_ascii_whitespace().collect();
    words.sort_unstable();
    words
}

static SWIFT: LazyLock<Language> = LazyLock::new(|| {
    let quoted = |quotes, multiline| StringRule {
        open: units(quotes),
        close: units(quotes),
        multiline,
    };
    Language {
        line_comments: vec![units("//")],
        block_comments: vec![BlockComment {
            open: units("/*"),
            close: units("*/"),
        }],
        strings: vec![quoted("\"\"\"", true), quoted("\"", false)],
        keywords: words(
            "actor any as associatedtype async await break case catch class continue convenience default defer \
             deinit didSet do dynamic else enum extension fallthrough false fileprivate final for func get guard \
             if import in indirect infix init inout internal is isolated lazy let mutating nil nonisolated \
             nonmutating open operator optional override package postfix precedencegroup prefix private \
             protocol public repeat required rethrows return self Self set some static struct subscript super \
             switch throw throws true try typealias unowned var weak where while willSet consuming borrowing \
             sending",
        ),
        directive_prefixes: units("@#"),
    }
});

impl Language {
    pub fn named(name: &str) -> Option<&'static Self> {
        (name == "swift").then(|| &*SWIFT)
    }

    fn is_keyword(&self, word: &[u16]) -> bool {
        let units = word.iter().copied();
        self.keywords
            .binary_search_by(|keyword| keyword.encode_utf16().cmp(units.clone()))
            .is_ok()
    }
}

// MARK: - Scanner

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

const UNDERSCORE: u16 = b'_' as u16;

/// Units that are not ASCII (accented letters, CJK, surrogates) count as part of a word.
fn is_word(unit: u16) -> bool {
    is_letter(unit) || is_digit(unit) || unit == UNDERSCORE || unit >= 0x80
}

fn is_punctuation(unit: u16) -> bool {
    matches!(unit, 0x21..=0x2F | 0x3A..=0x40 | 0x5B..=0x5E | 0x60 | 0x7B..=0x7E)
}

/// Adds the tokens of one line, without its line break, to `tokens`: in order, not overlapping. Takes the state at the
/// end of the line before and returns the one at the end of this line. A line has less than 4G units.
pub fn scan_line(
    text: &[u16],
    state: ScanState,
    language: &Language,
    tokens: &mut Vec<Token>,
) -> ScanState {
    let mut scanner = Scanner {
        text,
        language,
        tokens,
        state,
    };
    let mut at = match state {
        ScanState::Code => 0,
        ScanState::BlockComment { rule, depth } => scanner.block_comment(0, 0, rule, depth),
        ScanState::String { rule } => scanner.string(0, 0, rule),
    };
    while at < text.len() {
        at = scanner.step(at);
    }
    scanner.state
}

/// The lines of `text`, each without its LF or CRLF. There is always a last one, maybe empty.
pub fn lines(text: &[u16]) -> impl Iterator<Item = Range<usize>> {
    let mut next = Some(0);
    std::iter::from_fn(move || {
        let start = next?;
        let break_at = text[start..].iter().position(|&unit| unit == 0x0A);
        next = break_at.map(|length| start + length + 1);
        let end = break_at.map_or(text.len(), |length| start + length);
        Some(match text[start..end].last() {
            Some(0x0D) => start..end - 1,
            _ => start..end,
        })
    })
}

struct Scanner<'a> {
    text: &'a [u16],
    language: &'a Language,
    tokens: &'a mut Vec<Token>,
    state: ScanState,
}

/// The place of the first rule whose opening is at `at`.
fn opening<'r>(
    text: &[u16],
    at: usize,
    mut opens: impl Iterator<Item = &'r Vec<u16>>,
) -> Option<usize> {
    opens.position(|open| text[at..].starts_with(open))
}

impl Scanner<'_> {
    /// Scans what starts at `at`, which is in code, and returns where the next thing starts, always behind `at`.
    fn step(&mut self, at: usize) -> usize {
        let (text, language) = (self.text, self.language);
        let unit = text[at];
        if is_space(unit) {
            return at + 1;
        }
        if opening(text, at, language.line_comments.iter()).is_some() {
            return self.emit(at, text.len(), TokenKind::Comment);
        }
        if let Some(rule) = self.block_comment_at(at) {
            let body = at + language.block_comments[rule].open.len();
            return self.block_comment(body, at, rule as u8, 1);
        }
        if let Some(rule) = self.string_at(at) {
            let body = at + language.strings[rule].open.len();
            return self.string(body, at, rule as u8);
        }
        if is_digit(unit) {
            return self.number(at);
        }
        if (is_word(unit) || language.directive_prefixes.contains(&unit))
            && let Some(end) = self.word(at)
        {
            return end;
        }
        if is_punctuation(unit) {
            let more = text[at + 1..].iter().enumerate();
            // A run stops where a comment or string starts: `);//`, `=("`.
            let end = more
                .take_while(|&(more, &unit)| {
                    is_punctuation(unit) && !self.starts_construct(at + 1 + more)
                })
                .count();
            return self.emit(at, at + 1 + end, TokenKind::Punctuation);
        }
        at + 1
    }

    fn block_comment_at(&self, at: usize) -> Option<usize> {
        let rules = self.language.block_comments.iter();
        opening(self.text, at, rules.map(|rule| &rule.open))
    }

    fn string_at(&self, at: usize) -> Option<usize> {
        let rules = self.language.strings.iter();
        opening(self.text, at, rules.map(|rule| &rule.open))
    }

    fn starts_construct(&self, at: usize) -> bool {
        opening(self.text, at, self.language.line_comments.iter()).is_some()
            || self.block_comment_at(at).is_some()
            || self.string_at(at).is_some()
    }

    /// Scans a comment's body from `at` to its close or the line's end, and emits it from `start`.
    fn block_comment(&mut self, mut at: usize, start: usize, rule: u8, mut depth: u32) -> usize {
        let comment = &self.language.block_comments[usize::from(rule)];
        while at < self.text.len() {
            let rest = &self.text[at..];
            if rest.starts_with(&comment.close) {
                at += comment.close.len();
                depth -= 1;
                if depth == 0 {
                    self.state = ScanState::Code;
                    return self.emit(start, at, TokenKind::Comment);
                }
            } else if rest.starts_with(&comment.open) {
                at += comment.open.len();
                depth = depth.saturating_add(1);
            } else {
                at += 1;
            }
        }
        self.state = ScanState::BlockComment { rule, depth };
        self.emit(start, self.text.len(), TokenKind::Comment)
    }

    /// Scans a string's body from `at` to its close or the line's end, and emits it from `start`.
    fn string(&mut self, mut at: usize, start: usize, rule: u8) -> usize {
        let literal = &self.language.strings[usize::from(rule)];
        while at < self.text.len() {
            if self.text[at] == u16::from(b'\\') {
                at += 2;
            } else if self.text[at..].starts_with(&literal.close) {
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

    /// `42`, `2.5`, `0x1F`, `1_000`, `1e9`: digits, letters and `_`, and one `.` when a digit follows, so `1..5` keeps
    /// its operator.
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
        self.emit(at, end, TokenKind::Number)
    }

    /// An identifier, keyword, type or directive; `None` when no word follows a directive's prefix.
    fn word(&mut self, at: usize) -> Option<usize> {
        let first = self.text[at];
        let is_directive = self.language.directive_prefixes.contains(&first);
        let rest = self.text[at + 1..].iter();
        let end = at + 1 + rest.take_while(|&&unit| is_word(unit)).count();
        if is_directive && end == at + 1 {
            return None;
        }
        if is_directive || self.language.is_keyword(&self.text[at..end]) {
            self.emit(at, end, TokenKind::Keyword);
        } else if is_upper(first) {
            self.emit(at, end, TokenKind::Type);
        }
        Some(end)
    }

    /// Returns `end`.
    fn emit(&mut self, start: usize, end: usize, kind: TokenKind) -> usize {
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

#[cfg(test)]
mod tests {
    use crate::testing::call_core;
    use serde_json::json;

    const SAMPLE: &str = r##"@MainActor func greet(_ name: String) -> Int { // hi 👋
    let été = 0x1F + 2.5e3...10, s = "a \"b\" \\", t = """
  raw // not a comment "still"
  end\""" """ + "open
/* one /* two */ still
*/ */ case x = 1..<5;//done
#if os(macOS) @ self.Type_2["k"]=("v")/**/
"##;

    /// Written by a throwaway Swift program from `SyntaxScanner.scan`: kind:start+length, then "open" when the line ends
    /// inside a comment or string.
    const EXPECTED: [&str; 8] = [
        "0:0+10 0:11+4 5:21+1 5:28+1 4:30+6 5:36+1 5:38+2 4:41+3 5:45+1 3:47+8",
        "0:4+3 5:12+1 2:14+4 5:19+1 2:21+5 5:26+3 2:29+2 5:31+1 5:35+1 1:37+12 5:49+1 5:53+1 1:55+3 open",
        "1:0+30 open",
        "1:0+13 5:14+1 1:16+5",
        "3:0+22 open",
        "3:0+2 5:3+2 0:6+4 5:13+1 2:15+1 5:16+3 2:19+1 5:20+1 3:21+6",
        "0:0+3 5:6+1 5:12+1 5:14+1 0:16+4 5:20+1 4:21+6 5:27+1 1:28+3 5:31+3 1:34+3 5:37+1 3:38+4",
        "",
    ];

    /// The state at the end of each line, and its tokens as above.
    fn describe(scan: &[u8]) -> Vec<(u64, String)> {
        let number = |at: usize| u32::from_le_bytes(scan[at..at + 4].try_into().unwrap()) as usize;
        let tokens_at = 8 + number(0) * 16;
        assert_eq!(scan.len(), tokens_at + number(4) * 12);
        let mut token = 0;
        let lines = (0..number(0)).map(|line| {
            let at = 8 + line * 16;
            let state = u64::from_le_bytes(scan[at..at + 8].try_into().unwrap());
            let mut parts = Vec::new();
            while token < number(at + 12) {
                let at = tokens_at + token * 12;
                parts.push(format!(
                    "{}:{}+{}",
                    number(at + 8),
                    number(at),
                    number(at + 4)
                ));
                token += 1;
            }
            parts.extend((state != 0).then(|| "open".into()));
            (state, parts.join(" "))
        });
        lines.collect()
    }

    fn request(state: u64, text: &str) -> Vec<u8> {
        let units = text.encode_utf16().flat_map(u16::to_le_bytes);
        state.to_le_bytes().into_iter().chain(units).collect()
    }

    #[test]
    fn the_tokens_equal_swifts_line_by_line_and_in_one_call() {
        let mut state = 0;
        for (line, expected) in SAMPLE.split('\n').zip(EXPECTED) {
            let message = json!({"syntax.line": {"language": "swift"}});
            let (status, _, scan) = call_core(&message, &request(state, line));
            assert_eq!(status, 0);
            let [(end, tokens)] = &describe(&scan)[..] else {
                panic!("one line");
            };
            assert_eq!(tokens, expected, "{line}");
            state = *end;
        }
        let message = json!({"syntax.lines": {"language": "swift"}});
        let text = SAMPLE.replace('\n', "\r\n");
        let (_, _, scan) = call_core(&message, &request(0, &text));
        let lines = describe(&scan).into_iter().map(|(_, tokens)| tokens);
        assert_eq!(lines.collect::<Vec<_>>(), EXPECTED);
    }
}
