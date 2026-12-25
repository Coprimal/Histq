//! The commit search and its fold, against what the Swift and C# code gave before it moved here.

use std::collections::BTreeMap;

use histq_core::TextRules;
use histq_core::commit_search::{CommitSearch, fold, grown_capacity};
use serde_json::Value;

const BOTH: [TextRules; 2] = [TextRules::Canonical, TextRules::Ordinal];

/// Whole hashes: a short one is written in front of zeros.
fn hash(start: &str) -> String {
    format!("{start:0<40}")
}

fn search(rules: TextRules, commits: &[[&str; 3]]) -> CommitSearch {
    let mut search = CommitSearch::new(rules, None);
    for [start, subject, body] in commits {
        assert!(search.add(&hash(start), subject, body));
    }
    assert_eq!(
        (search.len(), search.is_truncated()),
        (commits.len(), false)
    );
    search
}

/// Checks what each query finds, with both rules.
fn check(commits: &[[&str; 3]], cases: &[(&str, &[u32])]) {
    for rules in BOTH {
        let search = search(rules, commits);
        for (query, found) in cases {
            assert_eq!(search.find(query), *found, "{query:?} {rules:?}");
        }
    }
}

// MARK: - Finding

#[test]
fn a_subject_matches_regardless_of_case() {
    let commits = [
        ["1", "Series step 2", ""],
        ["2", "Add config", ""],
        ["3", "SERIES finale", ""],
    ];
    check(
        &commits,
        &[
            ("series", &[0, 2]),
            (" \tSeries\n", &[0, 2]),
            ("", &[]),
            (" \n", &[]),
            ("-_/", &[]),
        ],
    );
}

#[test]
fn separators_match_each_other() {
    let merge = "Merge pull request #79 from IdetaAutomation/urgent-fix-conv-url-in-cluster";
    let commits = [
        ["1", merge, ""],
        ["2", "Urgent  fix for the café", ""],
        ["3", "Urgent release", ""],
    ];
    check(
        &commits,
        &[
            ("urgent fix", &[0, 1]),
            ("URGENT_fix", &[0, 1]),
            ("automation urgent", &[0]),
            ("fix-for the cafe", &[1]),
        ],
    );
}

#[test]
fn every_word_must_be_there_in_any_order() {
    let commits = [
        ["1", "Refactored imports from lib updates", ""],
        ["2", "Update lib versions", ""],
        ["3", "Update docs", ""],
        ["4", "Move library code, a library", ""],
    ];
    check(
        &commits,
        &[
            ("update lib", &[0, 1]),
            ("lib  update", &[0, 1]),
            ("update lib docs", &[]),
            ("lib", &[0, 1, 3]),
        ],
    );
}

#[test]
fn the_body_is_searched_and_no_word_spans_two_commits() {
    let body = "The cluster URL was wrong.\n\nConv\nurl now built per cluster.";
    let commits = [["1", "Fix crash", body], ["2", "Add docs", ""]];
    check(
        &commits,
        &[
            ("cluster url", &[0]),
            ("conv url", &[0]),
            ("crash cluster", &[0]),
            ("cluster docs", &[]),
            ("cluster.add", &[]),
        ],
    );
}

#[test]
fn letters_fold_as_on_the_mac() {
    let commits = [
        ["1", "Fix Straße parsing", ""],
        ["2", "Credit Søren and Łukasz", ""],
        ["3", "Rename strasse helper", ""],
        ["4", "Add the \u{FB01}le picker", ""],
        ["5", "Visit \u{130}STANBUL", ""],
    ];
    check(
        &commits,
        &[
            ("strasse", &[0, 2]),
            ("STRASSE", &[0, 2]),
            ("straße", &[0, 2]),
            ("STRA\u{1E9E}E", &[0, 2]),
            ("SØREN łukasz", &[1]),
            ("soren", &[]),
            ("lukasz", &[]),
            ("file", &[3]),
            ("istanbul", &[4]),
        ],
    );
}

/// Where the two apps have always differed.
#[test]
fn only_ordinal_drops_the_marks_of_every_script() {
    let commits = [["1", "ガギグ", ""], ["2", "zero\u{200B}", ""]];
    let [canonical, ordinal] = BOTH.map(|rules| search(rules, &commits));
    assert_eq!(
        (canonical.find("カ"), ordinal.find("カ")),
        (vec![], vec![0])
    );
    let query = "\u{200B}zero\u{200B}";
    assert_eq!(
        (canonical.find(query), ordinal.find(query)),
        (vec![1], vec![])
    );
}

#[test]
fn four_hex_digits_find_any_part_of_a_hash() {
    let commits = [
        ["5a5baf0c0ffee", "Polish feature", ""],
        ["af780d", "Update changelog", ""],
        [
            "00000000000000000000000000000000c0ffee12",
            "Release 780d",
            "",
        ],
    ];
    check(
        &commits,
        &[
            ("5a5b", &[0]),
            ("5a5", &[]),
            ("c0ffee", &[0, 2]),
            // By hash, and by message.
            ("780D", &[1, 2]),
            ("ee12", &[2]),
            ("ee12 release", &[]),
            // From the end of one hash to the start of the next.
            ("00af", &[]),
            ("0000000000", &[0, 1, 2]),
        ],
    );
}

#[test]
fn hashes_have_the_length_of_the_first() {
    for rules in BOTH {
        let mut search = CommitSearch::new(rules, None);
        for hash in ["aaaaaa", "bbbb", "ccccccdddd", ""] {
            assert!(search.add(hash, "", ""));
        }
        let queries = ["aaaa", "bbbb", "cccccc", "dddd", "aaaaaaa"];
        let found = queries.map(|query| search.find(query));
        assert_eq!(found, [vec![0], vec![1], vec![2], vec![], vec![]]);
    }
    let mut search = CommitSearch::new(TextRules::Ordinal, None);
    assert!(search.find("abcd").is_empty());
    assert!(search.add("", "x", "") && search.add("abcd", "y", ""));
    assert_eq!((search.find("abcd"), search.find("y")), (vec![], vec![1]));
}

// MARK: - The limit

#[test]
fn a_buffer_grows_up_to_its_limit() {
    const LIMIT: usize = 1000;
    for (current, needed, grown) in [
        (64, 10, Some(64)),
        (64, 64, Some(64)),
        (64, 65, Some(128)),
        (64, 900, Some(900)),
        (600, 601, Some(LIMIT)),
        (501, LIMIT, Some(LIMIT)),
        (600, LIMIT + 1, None),
        (LIMIT, usize::MAX, None),
    ] {
        assert_eq!(
            grown_capacity(current, needed, LIMIT),
            grown,
            "{current} {needed}"
        );
    }
    let half = usize::MAX / 2 + 1;
    assert_eq!(grown_capacity(half, half + 1, usize::MAX), Some(usize::MAX));
}

#[test]
fn a_commit_that_does_not_fit_ends_the_search() {
    // The messages end at 6, 17 and 23 bytes.
    for (limit, count) in [(0, 0), (5, 0), (6, 1), (16, 1), (17, 2), (22, 2), (23, 3)] {
        for rules in BOTH {
            let mut search = CommitSearch::new(rules, Some(limit));
            let commits = [
                ["aaaa1", "First", ""],
                ["bbbb2", "Sécond", "Bod"],
                ["cccc3", "Third", ""],
            ];
            let mut fit = commits
                .iter()
                .map(|[start, subject, body]| search.add(&hash(start), subject, body));
            assert!(fit.by_ref().take(count).all(|fit| fit));
            assert!(fit.all(|fit| !fit), "limit {limit}");
            // One that would fit by itself is refused, too.
            assert!(!search.add(&hash("dddd4"), "", ""));
            assert_eq!((search.len(), search.is_truncated()), (count, true));
            for (at, queries) in [["first", "aaaa1"], ["second", "bbbb2"], ["third", "cccc3"]]
                .iter()
                .enumerate()
            {
                let expected = if at < count { vec![at as u32] } else { vec![] };
                assert_eq!(
                    queries.map(|query| search.find(query)),
                    [expected.clone(), expected],
                    "limit {limit}"
                );
            }
            // No part of the message that did not fit.
            assert_eq!(search.find("bod").len(), usize::from(count > 1));
            assert_eq!(search.find("sec").len(), usize::from(count > 1));
        }
    }
}

// MARK: - The fold

fn golden() -> Value {
    serde_json::from_str(include_str!("fixtures/fold.json")).unwrap()
}

fn characters(hex: &str) -> String {
    let codes = hex.split(' ').filter(|code| !code.is_empty());
    let codes = codes.map(|code| u32::from_str_radix(code, 16).unwrap());
    codes.map(|code| char::from_u32(code).unwrap()).collect()
}

/// The characters whose fold between `before` and `after` is not what `list` has: every assigned character, and those
/// that are not in the list stay as they are.
fn differences(golden: &Value, list: &str, rules: TextRules, [before, after]: [char; 2]) -> String {
    let changed = golden[list].as_str().unwrap().lines().map(|line| {
        let (character, folded) = line.split_once(' ').unwrap_or((line, ""));
        (characters(character), characters(folded))
    });
    let changed: BTreeMap<_, _> = changed.collect();
    let ranges = golden["assigned"].as_str().unwrap().split(' ');
    let assigned = ranges.flat_map(|range| {
        let (first, last) = range.split_once('-').unwrap_or((range, range));
        let [first, last] = [first, last].map(|code| characters(code).chars().next().unwrap());
        first..=last
    });
    let mut count = 0;
    let different = assigned.filter(|character| {
        count += 1;
        let same = character.to_string();
        let folded = changed.get(&same).unwrap_or(&same);
        fold(&format!("{before}{character}{after}"), rules) != format!("{before}{folded}{after}")
    });
    let different = different.collect();
    assert_eq!(count, 159_865);
    different
}

/// `fold.json` was written by throwaway programs: Foundation's `folding` and the C# `CommitSearch.Fold` over every
/// character that Unicode 17 has assigned, but for the private ones.
#[test]
fn every_character_folds_as_before() {
    let golden = golden();
    let differences = |list, rules, around| differences(&golden, list, rules, around);
    assert_eq!(
        differences("swift_after_a", TextRules::Canonical, ['a', 'b']),
        ""
    );
    assert_eq!(
        differences("swift_after_kana", TextRules::Canonical, ['か', 'か']),
        ""
    );
    // The marks that came with Unicode 17. .NET 10 does not know their category yet and keeps them.
    let new: String = ('\u{1ACF}'..='\u{1ADD}')
        .chain('\u{1AE0}'..='\u{1AEB}')
        .collect();
    assert_eq!(differences("dotnet", TextRules::Ordinal, ['a', 'b']), new);
}

/// What Foundation gave for texts where one character is not enough to see the rule.
#[test]
fn canonical_folds_marks_in_their_context() {
    for (text, folded) in [
        // Latin loses all marks, also behind another one and those of other scripts.
        ("41 64b 3099 62", "61 62"),
        ("fb01 301 301", "66 69"),
        // Another script loses a Latin mark right behind the letter only, and none when the letter has two cases.
        ("958 301 323", "958 323"),
        ("304b 200c 301 61", "304b 200c 301 61"),
        ("2c12 323", "2c42 323"),
        // "Ⱦ" becomes a letter from behind Cyrillic.
        ("23e 3099 1f3fb 304b", "2c66 1f3fb 3099 304b"),
        // Kept marks go into the order of their classes, with the character they belong to.
        ("1100 93c 323 64b 200c", "1100 200c 93c 64b 323"),
        ("93c 200c 130", "200c 93c 69"),
        // A mark at the start is a letter like others.
        ("301 301 61", "301 61"),
        ("345 a84a", "3b9 a84a"),
    ] {
        let actual = fold(&characters(text), TextRules::Canonical);
        assert_eq!(
            actual,
            characters(folded),
            "{text}: {}",
            actual.escape_unicode()
        );
    }
}
