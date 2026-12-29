//! The regions of a merge against what the C# app gave before (`fixtures/merge.json`), and what must hold for any three
//! texts. The versions of a file in conflict are tested with a real git in `histq-ffi/tests/merge.rs`.

use std::hint::black_box;
use std::time::Instant;

use histq_core::merge::{Region, RegionKind, find_regions};
use serde_json::{Value, json};

/// The fixture has a character for each byte.
fn bytes(text: &Value) -> Vec<u8> {
    let text = text.as_str().unwrap_or_default();
    let bytes = text.chars().map(u8::try_from);
    bytes.collect::<Result<_, _>>().unwrap()
}

#[test]
fn regions_are_those_of_the_golden_file() {
    let golden: Value = serde_json::from_str(include_str!("fixtures/merge.json")).unwrap();
    let cases = golden["cases"].as_array().unwrap();
    assert!(cases.len() > 100);
    for case in cases {
        let [base, a, b] = ["base", "a", "b"].map(|side| bytes(&case[side]));
        let regions = find_regions(&base, &a, &b).into_iter().map(|region| {
            let Region { kind, base, a, b } = region;
            json!([
                kind as u8, base.start, base.end, a.start, a.end, b.start, b.end
            ])
        });
        let regions = Value::Array(regions.collect());
        assert_eq!(regions, case["regions"], "{}", case["name"]);
    }
}

/// xorshift64.
struct Random(u64);

impl Random {
    fn below(&mut self, limit: usize) -> usize {
        self.0 ^= self.0 << 13;
        self.0 ^= self.0 >> 7;
        self.0 ^= self.0 << 17;
        (self.0 % limit as u64) as usize
    }

    /// `lines` with some of them replaced, deleted or added.
    fn edited(&mut self, lines: &[usize], edits: usize, letters: usize) -> Vec<usize> {
        let mut edited = lines.to_vec();
        for _ in 0..edits {
            let start = self.below(edited.len() + 1);
            let end = (start + self.below(3)).min(edited.len());
            let new: Vec<_> = (0..self.below(3)).map(|_| self.below(letters)).collect();
            edited.splice(start..end, new);
        }
        edited
    }
}

fn text(lines: &[usize]) -> Vec<u8> {
    let lines = lines.iter().map(|line| format!("line {line}\n"));
    lines.collect::<String>().into()
}

#[test]
fn regions_hold_what_their_kinds_say() {
    let mut random = Random(6);
    for round in 0..5_000 {
        // Few letters give many equal lines, and so many minimal diffs.
        let letters = [2, 4, 100][round % 3];
        let count = random.below(40);
        let base: Vec<_> = (0..count).map(|_| random.below(letters)).collect();
        let [a, b] = [(); 2].map(|()| {
            let edits = random.below(8);
            random.edited(&base, edits, letters)
        });
        let regions = find_regions(&text(&base), &text(&a), &text(&b));
        let mut end = (0, 0, 0);
        let mut was_unchanged = false;
        for region in &regions {
            let start = (region.base.start, region.a.start, region.b.start);
            assert_eq!(start, end, "{regions:?}");
            end = (region.base.end, region.a.end, region.b.end);
            let base = &base[region.base.clone()];
            let (a, b) = (&a[region.a.clone()], &b[region.b.clone()]);
            assert!(!(base.is_empty() && a.is_empty() && b.is_empty()));
            let is_as_named = match region.kind {
                RegionKind::Unchanged => a == base && b == base,
                RegionKind::ChangedInA => a != base && b == base,
                RegionKind::ChangedInB => a == base,
                RegionKind::ChangedInBoth => a != base && a == b,
                RegionKind::Conflict => a != base && b != base && a != b,
            };
            assert!(is_as_named, "{region:?}: {base:?} {a:?} {b:?}");
            let is_unchanged = region.kind == RegionKind::Unchanged;
            assert!(!(is_unchanged && was_unchanged), "{regions:?}");
            was_unchanged = is_unchanged;
        }
        assert_eq!(end, (base.len(), a.len(), b.len()));
    }
}

/// `cargo test --release -p histq-core --test merge -- --ignored --nocapture`
#[test]
#[ignore = "a measurement: needs a release build"]
fn regions_benchmark() {
    const LINES: usize = 40_000;
    let mut random = Random(7);
    let time = |name: &str, sides: [Vec<usize>; 3]| {
        let [base, a, b] = sides.map(|lines| text(&lines));
        let times = (0..3).map(|_| {
            let start = Instant::now();
            black_box(find_regions(&base, &a, &b));
            start.elapsed()
        });
        println!("{name}: {:?}", times.min().unwrap());
    };
    // Every fifth line is one of a few, as blank lines and braces are.
    let line = |at: usize| if at.is_multiple_of(5) { at % 7 } else { at };
    let base: Vec<_> = (0..LINES).map(line).collect();
    let [a, b] = [(); 2].map(|()| random.edited(&base, 2_000, 2 * LINES));
    time("2000 scattered changes on both sides", [base.clone(), a, b]);
    let mut shuffled = |mut lines: Vec<usize>| {
        for at in (1..lines.len()).rev() {
            lines.swap(at, random.below(at + 1));
        }
        lines
    };
    let distinct: Vec<_> = (0..LINES).collect();
    let [a, b] = [(); 2].map(|()| shuffled(distinct.clone()));
    time("all lines in another order", [distinct, a, b]);
}
