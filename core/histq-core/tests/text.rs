//! Syntax colours and the fuzzy ranking against what the Swift and C# code gave before it moved here. In the fixtures a
//! result is one value when both gave the same, else Swift's and then C#'s.

use histq_core::TextRules;
use histq_core::fuzzy;
use histq_core::syntax::{Language, OldLines, Run, ScanState, TextScan, scan_line, scan_text};
use serde_json::Value;

const BOTH: [TextRules; 2] = [TextRules::Canonical, TextRules::Ordinal];

fn fixture(text: &str) -> Value {
    serde_json::from_str(text).unwrap()
}

fn list(value: &Value) -> &[Value] {
    value.as_array().unwrap()
}

fn string(value: &Value) -> &str {
    value.as_str().unwrap()
}

fn number(value: &Value) -> usize {
    value.as_u64().unwrap() as usize
}

fn expected(result: &Value, rules: TextRules) -> &str {
    string(match result {
        Value::Array(results) => &results[rules as usize],
        result => result,
    })
}

/// Text with half a surrogate pair is a list of its units.
fn units(text: &Value) -> Vec<u16> {
    match text {
        Value::Array(units) => units.iter().map(|unit| number(unit) as u16).collect(),
        text => string(text).encode_utf16().collect(),
    }
}

fn join<T: ToString>(items: impl IntoIterator<Item = T>, separator: &str) -> String {
    let items: Vec<_> = items.into_iter().map(|item| item.to_string()).collect();
    items.join(separator)
}

fn syntax() -> Value {
    fixture(include_str!("fixtures/syntax.json"))
}

fn language(value: &Value) -> &'static Language {
    Language::named(string(value)).unwrap()
}

#[test]
fn the_languages_and_their_files() {
    let syntax = syntax();
    let names = Language::all().iter().map(|language| language.name);
    assert!(names.eq(list(&syntax["languages"]).iter().map(string)));
    for case in list(&syntax["paths"]) {
        for rules in BOTH {
            let language = Language::for_path(string(&case[0]), rules);
            let name = language.map_or("-", |language| language.name);
            assert_eq!(name, expected(&case[1], rules), "{} {rules:?}", case[0]);
        }
    }
}

/// The state at the end of the line, then `kind:start+length` of each token.
fn describe_line(
    line: &[u16],
    state: &mut ScanState,
    language: &Language,
    rules: TextRules,
) -> String {
    let mut tokens = Vec::new();
    *state = scan_line(line, *state, language, rules, &mut tokens);
    let packed = state.pack();
    assert_eq!(ScanState::unpack(packed, language), Some(*state));
    let tokens = tokens.iter().map(|token| {
        let kind = token.kind as u32;
        format!("{kind}:{}+{}", token.start, token.length)
    });
    format!("{packed} {}", join(tokens, " "))
}

#[test]
fn the_tokens_of_every_language() {
    let syntax = syntax();
    let common = list(&syntax["common"]);
    for rules in BOTH {
        for name in list(&syntax["languages"]) {
            let language = language(name);
            let mut state = ScanState::Code;
            let alone = list(&syntax["alone"][string(name)]);
            let together = list(&syntax["together"][string(name)]);
            assert_eq!((alone.len(), together.len()), (common.len(), common.len()));
            for ((line, alone), together) in common.iter().zip(alone).zip(together) {
                let context = format!("{name} {line} {rules:?}");
                let units = units(line);
                let found = describe_line(&units, &mut ScanState::Code, language, rules);
                assert_eq!(found, expected(alone, rules), "{context}, alone");
                let found = describe_line(&units, &mut state, language, rules);
                assert_eq!(found, expected(together, rules), "{context}, together");
            }
        }
        for sample in list(&syntax["samples"]) {
            let mut state = ScanState::Code;
            for line in list(&sample["lines"]) {
                let language = language(&sample["language"]);
                let found = describe_line(&units(&line[0]), &mut state, language, rules);
                assert_eq!(found, expected(&line[1], rules), "{sample} {rules:?}");
            }
        }
    }
}

/// The line table of a whole text.
#[derive(Default)]
struct Lines {
    starts: Vec<u32>,
    states: Vec<u64>,
    length: u32,
}

/// What the apps' `SyntaxLineScan` does around the core: it sends the text from the changed line on, with the old lines
/// from the one before it, and puts the new line table together. Gives the place where the scan started, too.
fn rescan(
    text: &[u16],
    (language, rules): (&Language, TextRules),
    old: &Lines,
    (prefix, suffix): (usize, usize),
    max_runs: usize,
) -> (u32, TextScan, Lines) {
    let old_length = old.length as usize;
    let prefix = prefix.min(old_length).min(text.len());
    let behind = old
        .starts
        .partition_point(|&start| start as usize <= prefix);
    let line = behind.max(1) - 1;
    let sent = line.saturating_sub(1);
    let start = old.starts[line];
    let state = if line == 0 { 0 } else { old.states[line - 1] };
    let state = ScanState::unpack(state, language).unwrap();
    let old_lines = OldLines {
        starts: &old.starts[sent..],
        states: &old.states[sent..],
        length: old.length,
        unchanged: suffix.min(old_length - prefix).min(text.len() - prefix) as u32,
        max_runs,
    };
    let end = &text[start as usize..];
    let scan = scan_text(end, start, state, language, rules, Some(&old_lines)).unwrap();
    let mut lines = Lines {
        starts: [&old.starts[..line], &scan.starts].concat(),
        states: [&old.states[..line], &scan.states].concat(),
        length: text.len() as u32,
    };
    if let Some(kept) = scan.kept {
        let starts = old.starts[sent + kept..].iter();
        let moved = starts.map(|start| start + lines.length - old.length);
        lines.starts.extend(moved);
        lines.states.extend(&old.states[sent + kept..]);
    }
    (start, scan, lines)
}

fn scan(text: &[u16], (language, rules): (&Language, TextRules)) -> (TextScan, Lines) {
    let scan = scan_text(text, 0, ScanState::Code, language, rules, None).unwrap();
    assert_eq!(scan.kept, None);
    let lines = Lines {
        starts: scan.starts.clone(),
        states: scan.states.clone(),
        length: text.len() as u32,
    };
    (scan, lines)
}

fn describe_runs(start: u32, scan: &TextScan) -> String {
    let describe = |run: &Run| format!("{}:{}+{}", run.kind as u32, run.start, run.length);
    let runs = join(scan.runs.iter().map(describe), " ");
    format!("{start}..{} | {runs}", scan.end)
}

fn describe(start: u32, scan: &TextScan, lines: &Lines) -> String {
    let (starts, states) = (join(&lines.starts, ","), join(&lines.states, ","));
    let runs = describe_runs(start, scan);
    format!("{runs} | {} {starts} {states}", lines.length)
}

#[test]
fn a_text_and_its_edits() {
    let syntax = syntax();
    for rules in BOTH {
        for case in list(&syntax["texts"]) {
            let how = (language(&case["language"]), rules);
            let (first, mut old) = scan(&units(&case["text"]), how);
            assert_eq!(describe(0, &first, &old), expected(&case["scan"], rules));
            for step in list(&case["steps"]) {
                let text = units(&step["text"]);
                let (full, lines) = scan(&text, how);
                let table = describe(0, &full, &lines);
                assert_eq!(table, expected(&step["scan"], rules));
                let change = (number(&step["prefix"]), number(&step["suffix"]));
                for (name, max_runs) in [("rescan", usize::MAX), ("rescan_4", 4)] {
                    let (start, scan, spliced) = rescan(&text, how, &old, change, max_runs);
                    let runs = describe_runs(start, &scan);
                    assert_eq!(runs, expected(&step[name], rules), "{step} {name}");
                    assert_eq!(
                        (&spliced.starts, &spliced.states),
                        (&lines.starts, &lines.states)
                    );
                }
                old = lines;
            }
        }
        // The change says less or more than what happened to the text.
        for case in list(&syntax["lies"]) {
            let how = (language(&case["language"]), rules);
            let (_, old) = scan(&units(&case["old"]), how);
            let change = (number(&case["prefix"]), number(&case["suffix"]));
            let (start, scan, lines) = rescan(&units(&case["new"]), how, &old, change, usize::MAX);
            let found = describe(start, &scan, &lines);
            assert_eq!(found, expected(&case["rescan"], rules), "{case}");
        }
    }
}

#[test]
fn the_ranking() {
    let fuzzy = fixture(include_str!("fixtures/fuzzy.json"));
    for rules in BOTH {
        for case in list(&fuzzy["keywords"]) {
            let words = fuzzy::keywords(string(&case[0]), rules);
            let hex =
                |word: &String| join(word.encode_utf16().map(|unit| format!("{unit:x}")), "+");
            let words = join(words.iter().map(hex), ",");
            assert_eq!(words, expected(&case[1], rules), "{case} {rules:?}");
        }
        for case in list(&fuzzy["scores"]) {
            let texts = list(&fuzzy["haystacks"]).iter().map(string);
            let scores = texts.map(|text| {
                let hit = fuzzy::hit(string(&case[0]), text, rules);
                hit.map_or(0, |hit| hit as u32)
            });
            assert_eq!(
                join(scores, ""),
                expected(&case[1], rules),
                "{case} {rules:?}"
            );
        }
        for case in list(&fuzzy["ranks"]) {
            let rows = list(&case["rows"]).iter();
            let rows: Vec<Vec<_>> = rows
                .map(|row| list(row).iter().map(string).collect())
                .collect();
            let limit = number(&case["limit"]);
            for query in list(&case["queries"]) {
                let rows = rows.iter().map(Vec::as_slice);
                let ranked = fuzzy::rank(rows, string(&query[0]), limit, rules);
                let context = format!("{} {rules:?}", query[0]);
                assert_eq!(join(ranked, ","), expected(&query[1], rules), "{context}");
            }
        }
    }
}

/// A host's number that no scan gives must not reach the scanner, which uses it as an index.
#[test]
fn a_state_of_another_language_is_refused() {
    let [swift, json] = ["Swift", "JSON"].map(|name| Language::named(name).unwrap());
    let open_comment = 1 | 1 << 32;
    assert!(ScanState::unpack(open_comment, json).is_some());
    // An unknown construct, a rule too many, depth 0, a string that ends with its line, bits that mean nothing.
    for (packed, language) in [
        (3, swift),
        (open_comment | 1 << 8, swift),
        (1, swift),
        (2, json),
        (2 | 1 << 8, swift),
        (2 | 1 << 32, swift),
        (open_comment | 1 << 16, swift),
        (1 << 8, swift),
        (u64::MAX, swift),
    ] {
        assert_eq!(ScanState::unpack(packed, language), None, "{packed:x}");
    }
}
