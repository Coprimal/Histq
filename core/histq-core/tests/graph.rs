//! The graph against what the Swift code gave before it moved here (`graph.json`; the writer's texts are repeated
//! below), and what Swift had no test for: the lane limit, ordinal names, cancelling, a host's wrong numbers.

use std::collections::HashMap;

use histq_core::TextRules;
use histq_core::base::ids::Oid;
use histq_core::graph::reach::{
    Cancelled, FirstParentLine, HeadReach, History, LaneRow, ParentPositions, Place, claims,
    lane_line, tip_order, worktree_masks,
};
use histq_core::graph::{
    GraphRow, GraphSegment, LaneColoring, Layout, LayoutError, LayoutOptions, RowChunk,
    SegmentShape, SyntheticKind, SyntheticRow,
};
use histq_core::process::CancelToken;
use serde_json::Value;

fn golden(section: &str) -> Vec<Value> {
    let mut golden: Value = serde_json::from_str(include_str!("fixtures/graph.json")).unwrap();
    serde_json::from_value(golden[section].take()).unwrap()
}

fn text<'a>(value: &'a Value, field: &str) -> &'a str {
    value[field].as_str().unwrap()
}

fn list<'a>(value: &'a Value, field: &str) -> &'a [Value] {
    value[field].as_array().unwrap()
}

/// FNV-1a, 64 bits.
fn fnv(text: &str) -> u64 {
    text.bytes().fold(0xCBF2_9CE4_8422_2325, |hash, byte| {
        (hash ^ u64::from(byte)).wrapping_mul(0x100_0000_01B3)
    })
}

fn join<T: ToString>(items: impl IntoIterator<Item = T>, separator: &str) -> String {
    let items: Vec<_> = items.into_iter().map(|item| item.to_string()).collect();
    items.join(separator)
}

// MARK: - Layout

/// What the commit names of a case become; the layout is the same.
#[derive(Clone, Copy, Debug)]
enum Ids {
    Text,
    Sha1,
    Sha256,
}

impl Ids {
    fn id(self, name: &str) -> Oid {
        let digits = join(
            (0..4).map(|part| format!("{:016x}", fnv(&format!("{name}/{part}")))),
            "",
        );
        let hash = |digits: &str| Oid::from_hex(digits.as_bytes()).unwrap();
        match self {
            Self::Text => Oid::from_text(name.as_bytes()),
            Self::Sha1 => hash(&digits[..40]),
            Self::Sha256 => hash(&digits),
        }
    }

    /// `"m a s;a b"`: m with the parents a and s, then a with the parent b.
    fn commits(self, text: &str) -> Vec<Vec<Oid>> {
        let commits = text.split_terminator(';');
        commits
            .map(|commit| commit.split(' ').map(|name| self.id(name)).collect())
            .collect()
    }

    /// `"w:h2 s:- t:x"`: a WIP row on h2, a stash without a base, another worktree's WIP row on x.
    fn synthetic(self, text: &str) -> Vec<SyntheticRow> {
        let rows = text.split_whitespace().map(|row| {
            let (kind, base) = row.split_once(':').unwrap();
            SyntheticRow {
                kind: match kind {
                    "w" => SyntheticKind::Wip,
                    "s" => SyntheticKind::Stash,
                    _ => SyntheticKind::WorktreeWip,
                },
                base: (base != "-").then(|| self.id(base)),
            }
        });
        rows.collect()
    }
}

fn append(
    layout: &mut Layout,
    commits: &[Vec<Oid>],
    cancel: &CancelToken,
) -> Result<RowChunk, LayoutError> {
    let parents = |at: usize| commits[at][1..].iter().copied();
    layout.append(commits.len(), |at| commits[at][0], parents, cancel)
}

fn describe_segment(segment: &GraphSegment) -> String {
    let lanes = match segment.shape {
        SegmentShape::Straight if segment.from == segment.to => segment.from.to_string(),
        SegmentShape::Straight => format!("{}?{}", segment.from, segment.to),
        SegmentShape::BendIn => format!("{}>{}", segment.from, segment.to),
        SegmentShape::BendOut => format!("{}<{}", segment.from, segment.to),
    };
    let dashed = if segment.dashed { "~" } else { "" };
    let owner = match segment.owner {
        -1 => String::new(),
        owner => format!("@{owner}"),
    };
    format!("{lanes}:{}{dashed}{owner}", segment.color)
}

/// Turns rows into text: `lane.color.width|top|bottom`; a half is `=` when it equals the one before it.
#[derive(Default)]
struct Describer {
    last: Option<Vec<GraphSegment>>,
}

impl Describer {
    fn row(&mut self, row: &GraphRow, chunk: &RowChunk) -> String {
        let [top, bottom] = [row.top, row.bottom].map(|half| {
            let half = chunk.half(half);
            if self.last.as_deref() == Some(half) {
                return "=".to_owned();
            }
            self.last = Some(half.to_vec());
            join(half.iter().map(describe_segment), ",")
        });
        format!("{}.{}.{}|{top}|{bottom}", row.lane, row.color, row.width)
    }
}

/// One text per op of a case, as the writer made them.
fn run(case: &Value, coloring: LaneColoring, ids: Ids, page: usize) -> Vec<String> {
    let mut layout = Layout::new(LayoutOptions {
        coloring,
        pinned: text(case, "pinned")
            .split_whitespace()
            .map(|name| ids.id(name))
            .collect(),
        max_lanes: None,
    });
    let digest = case["digest"].as_u64().unwrap() as usize;
    let mut copy = layout.clone();
    let mut results = Vec::new();
    for op in list(case, "ops") {
        let input = op[1].as_str().unwrap_or_default();
        results.push(match op[0].as_str().unwrap() {
            "append" => {
                let chunk = layout.append_synthetic(&ids.synthetic(input)).unwrap();
                let mut rows = Describer::default();
                join(chunk.rows.iter().map(|row| rows.row(row, &chunk)), ";")
            }
            "hang" => {
                layout.hang(&ids.synthetic(input));
                String::new()
            }
            "copy" => {
                copy = layout.clone();
                String::new()
            }
            "swap" => {
                std::mem::swap(&mut layout, &mut copy);
                String::new()
            }
            _ => {
                let (mut row_texts, mut hung_texts) = (Vec::new(), Vec::new());
                let (mut rows, mut hung_rows) = (Describer::default(), Describer::default());
                for page in ids.commits(input).chunks(page) {
                    let chunk = append(&mut layout, page, &CancelToken::new()).unwrap();
                    row_texts.extend(chunk.rows.iter().map(|row| rows.row(row, &chunk)));
                    hung_texts.extend(chunk.hung.iter().map(|hung| {
                        let row = hung_rows.row(&hung.row, &chunk);
                        format!("{}.{}.{row}", hung.above, hung.number)
                    }));
                }
                let rows = if digest == 0 {
                    row_texts.join(";")
                } else {
                    let parts = row_texts.chunks(digest);
                    join(
                        parts.map(|rows| format!("{:016x}", fnv(&rows.join(";")))),
                        " ",
                    )
                };
                let waiting = join(layout.waiting(), " ");
                format!("{rows}#{}#{waiting}", hung_texts.join(";"))
            }
        });
    }
    results
}

#[test]
fn the_layout_is_as_before() {
    for case in golden("layout") {
        for (coloring, field) in [
            (LaneColoring::Branch, "branch"),
            (LaneColoring::Column, "column"),
        ] {
            for ids in [Ids::Text, Ids::Sha1, Ids::Sha256] {
                for page in [1, 3, usize::MAX] {
                    let results = run(&case, coloring, ids, page);
                    let context = format!("{}, {field}, {ids:?}, {page}", case["name"]);
                    assert_eq!(results.len(), list(&case, field).len(), "{context}");
                    for (result, expected) in results.iter().zip(list(&case, field)) {
                        assert_eq!(result, expected.as_str().unwrap(), "{context}");
                    }
                }
            }
        }
    }
}

fn layout(max_lanes: Option<usize>) -> Layout {
    Layout::new(LayoutOptions {
        coloring: LaneColoring::Branch,
        pinned: Vec::new(),
        max_lanes,
    })
}

#[test]
fn a_hung_row_shares_its_halves_with_its_neighbours() {
    let mut layout = layout(None);
    layout.hang(&Ids::Text.synthetic("s:c"));
    let commits = Ids::Text.commits("a b;b c;c d");
    let chunk = append(&mut layout, &commits, &CancelToken::new()).unwrap();
    let hung = &chunk.hung[0].row;
    assert_eq!(hung.top.from, chunk.rows[1].bottom.from);
    assert_eq!(chunk.segments.len(), 7);
}

/// The numbers of the C# `TooWideGraphThrows`, and the two other places that open lanes.
#[test]
fn a_row_over_the_lane_limit_is_an_error() {
    const MAX: usize = 4096;
    let octopus = |parents: usize| {
        let names = (0..parents).map(|parent| format!(" p{parent}"));
        Ids::Text.commits(&format!("o{}", join(names, "")))
    };
    let cancel = CancelToken::new();
    let lay_out = |parents| append(&mut layout(Some(MAX)), &octopus(parents), &cancel);

    let chunk = lay_out(200).unwrap();
    let row = chunk.rows[0];
    assert_eq!((row.width, chunk.half(row.top).len()), (200, 0));
    let bends: Vec<_> = chunk.half(row.bottom)[1..]
        .iter()
        .map(|segment| (segment.shape, segment.to))
        .collect();
    let expected: Vec<_> = (1..200).map(|to| (SegmentShape::BendOut, to)).collect();
    assert_eq!(bends, expected);

    let too_wide = |lanes| Some(LayoutError::TooWide { lanes });
    assert_eq!(lay_out(MAX).err(), None);
    assert_eq!(lay_out(MAX + 1).err(), too_wide(MAX + 1));
    assert_eq!(
        append(&mut layout(None), &octopus(MAX + 1), &cancel).err(),
        None
    );

    let mut synthetic = layout(Some(1));
    let rows = Ids::Text.synthetic("w:a s:a");
    assert_eq!(synthetic.append_synthetic(&rows).err(), too_wide(2));
    // The lanes kept for pins count, also when no pin has come.
    let mut pinned = Layout::new(LayoutOptions {
        coloring: LaneColoring::Branch,
        pinned: ["x", "y", "z"].map(|name| Ids::Text.id(name)).into(),
        max_lanes: Some(2),
    });
    let first = append(&mut pinned.clone(), &octopus(1), &cancel);
    assert_eq!(first.err(), too_wide(3));
    let pin = append(&mut pinned, &Ids::Text.commits("z"), &cancel);
    assert_eq!(pin.err(), too_wide(3));
}

#[test]
fn a_text_id_equals_only_itself() {
    let sha1 = "0123456789abcdef0123456789abcdef01234567";
    let sha256 = format!("{sha1}89abcdef0123456789abcdef");
    for hash in [sha1, &sha256] {
        let id = Oid::from_text(hash.as_bytes());
        assert_eq!(Some(id), Oid::from_hex(hash.as_bytes()));
        assert_eq!(id.to_string(), *hash);
    }

    for byte in (0..=u8::MAX).filter(|byte| !b"0123456789abcdef".contains(byte)) {
        for place in [0, 39] {
            let mut hash = [b'0'; 40];
            hash[place] = byte;
            assert_eq!(Oid::from_hex(&hash), None);
        }
    }

    // The bytes of a hash as a text, texts that differ only in length or case, and texts too long to keep.
    let zeros = [0; 32];
    let mut ids = vec![
        Oid::from_hex(&[b'0'; 40]).unwrap(),
        Oid::from_hex(&[b'0'; 64]).unwrap(),
        Oid::from_text(sha1.to_uppercase().as_bytes()),
        Oid::from_text(sha1.as_bytes()),
        Oid::from_text(&sha1.as_bytes()[..39]),
        Oid::from_text(b"h3"),
        Oid::from_text(b"H3"),
        Oid::from_text(&[b'x'; 100]),
        Oid::from_text(&[b'x'; 101]),
    ];
    ids.extend((0..=32).map(|length| Oid::from_text(&zeros[..length])));
    for (place, id) in ids.iter().enumerate() {
        assert_eq!(ids.iter().position(|other| other == id), Some(place));
        // It must not panic; what it says does not matter.
        let _ = id.to_string();
    }
    assert_eq!(Oid::from_text(&[b'x'; 100]), Oid::from_text(&[b'x'; 100]));
}

// MARK: - Reach

/// A history as a host sends it.
struct Host {
    names: Vec<String>,
    index: HashMap<String, usize>,
    starts: Vec<u32>,
    parents: Vec<i32>,
}

impl Host {
    fn new(commits: &[Vec<&str>], is_first_indexed: bool) -> Self {
        let mut index = HashMap::new();
        for (at, commit) in commits.iter().enumerate() {
            let entry = index.entry(commit[0].to_owned()).or_insert(at);
            if !is_first_indexed {
                *entry = at;
            }
        }
        let mut starts = vec![0];
        let mut parents = Vec::new();
        for commit in commits {
            parents.extend(
                commit[1..]
                    .iter()
                    .map(|&parent| index.get(parent).map_or(-1, |&at| at as i32)),
            );
            starts.push(parents.len() as u32);
        }
        Self {
            names: commits.iter().map(|commit| commit[0].to_owned()).collect(),
            index,
            starts,
            parents,
        }
    }

    fn history(&self) -> ParentPositions<'_> {
        ParentPositions {
            starts: &self.starts,
            parents: &self.parents,
        }
    }

    fn find(&self, name: &str) -> Option<usize> {
        self.index.get(name).copied()
    }
}

fn check_branches(case: &Value, host: &Host, result: &dyn Fn(String) -> String) {
    for branches in list(case, "branches") {
        let context = format!("{} {branches}", case["name"]);
        let pairs = |field| -> (Vec<&str>, Vec<&str>) {
            let pairs = list(branches, field).iter();
            pairs
                .map(|pair| (pair[0].as_str().unwrap(), pair[1].as_str().unwrap()))
                .unzip()
        };
        let (locals, local_tips) = pairs("locals");
        let (remotes, remote_tips) = pairs("remotes");
        let head = branches["head"].as_str();
        let order = tip_order(head, &locals, &remotes, TextRules::Canonical);
        let (names, tips) = (
            [locals, remotes].concat(),
            [local_tips, remote_tips].concat(),
        );
        let ordered: Vec<_> = order.iter().map(|&tip| names[tip]).collect();
        assert_eq!(ordered, list(branches, "names"), "{context}");
        let tips: Vec<_> = order.iter().map(|&tip| host.find(tips[tip])).collect();
        let claims = claims(&host.history(), &tips, &CancelToken::new()).unwrap();
        let claims = claims.iter().map(|&claim| match claim {
            -1 => ".".to_owned(),
            claim => claim.to_string(),
        });
        assert_eq!(
            result(join(claims, " ")),
            text(branches, "claims"),
            "{context}"
        );
    }
}

fn check_worktrees(case: &Value, host: &Host, result: &dyn Fn(String) -> String) {
    for worktrees in list(case, "worktrees") {
        let tips = worktrees[0].as_str().unwrap().split_whitespace();
        let tips: Vec<_> = tips.map(|tip| host.find(tip)).collect();
        let masks = worktree_masks(&host.history(), &tips, &CancelToken::new()).unwrap();
        let masks = masks.iter().map(|&mask| match mask {
            0 => ".".to_owned(),
            mask => format!("{mask:x}"),
        });
        assert_eq!(
            result(join(masks, " ")),
            worktrees[1],
            "{} {worktrees}",
            case["name"]
        );
    }
}

fn check_heads(case: &Value, host: &Host, result: &dyn Fn(String) -> String) {
    let count = host.names.len();
    for head in list(case, "heads") {
        let context = format!("{} {head}", case["name"]);
        let at = host.find(head[0].as_str().unwrap());
        let reach = HeadReach::new(&host.history(), at, &CancelToken::new()).unwrap();
        let bits = (0..count).map(|at| u8::from(reach.contains(at)));
        assert_eq!(result(join(bits, "")), head[1], "{context}");
        let words = reach.words().iter().enumerate();
        let from_words = words.flat_map(|(word, bits)| {
            (0..64)
                .filter(move |bit| bits >> bit & 1 != 0)
                .map(move |bit| word * 64 + bit)
        });
        assert!(
            from_words.eq((0..count).filter(|&at| reach.contains(at))),
            "{context}"
        );
        assert!(!reach.contains(count) && !reach.contains(usize::MAX));
        for (range, expected) in list(case, "ranges").iter().zip(head[2].as_array().unwrap()) {
            // A range that starts above the log is cut on the host's side.
            let end = |place: usize| usize::try_from(range[place].as_i64().unwrap()).unwrap_or(0);
            let runs = reach.runs(end(0)..end(1));
            let runs = runs.iter().map(|run| format!("{}-{}", run.start, run.end));
            assert_eq!(join(runs, " "), *expected, "{context} {range}");
        }
    }
}

fn check_lines(
    case: &Value,
    host: &Host,
    commits: &[Vec<&str>],
    result: &dyn Fn(String) -> String,
) {
    let mut layout = Layout::new(LayoutOptions {
        coloring: LaneColoring::Branch,
        pinned: text(case, "pinned")
            .split_whitespace()
            .map(|name| Ids::Text.id(name))
            .collect(),
        max_lanes: None,
    });
    let ids: Vec<Vec<_>> = commits
        .iter()
        .map(|commit| commit.iter().map(|name| Ids::Text.id(name)).collect())
        .collect();
    let chunk = append(&mut layout, &ids, &CancelToken::new()).unwrap();
    let rows_of = |lane: u32| -> Vec<LaneRow> {
        let of_lane = (0..commits.len()).filter(|&at| chunk.rows[at].lane == lane);
        let rows = of_lane.map(|at| LaneRow {
            at: at as u32,
            indexed_at: host.index[&host.names[at]] as u32,
            first_parent: host
                .history()
                .parents(at)
                .next()
                .flatten()
                .map(|parent| parent as u32),
        });
        rows.collect()
    };
    let mut known = HashMap::new();
    let lines = (0..commits.len()).map(|at| {
        let rows = rows_of(chunk.rows[at].lane);
        let line = lane_line(&rows, at as u32, &CancelToken::new()).unwrap();
        let line = join(line, ",");
        match known.get(&line) {
            Some(same) => format!("={same}"),
            None => {
                known.insert(line.clone(), at);
                line
            }
        }
    });
    let lines: Vec<_> = lines.collect();
    assert_eq!(
        result(lines.join(" ")),
        text(case, "lines"),
        "{}",
        case["name"]
    );
    let outside = lane_line(&rows_of(0), commits.len() as u32, &CancelToken::new());
    assert_eq!(outside, Ok(Vec::new()));
}

fn check_walks(
    case: &Value,
    host: &Host,
    commits: &[Vec<&str>],
    result: &dyn Fn(String) -> String,
) {
    let is_first_indexed = case["first"].as_bool().unwrap();
    for walk in list(case, "walks") {
        let steps = walk[1].as_str().unwrap().split_whitespace();
        let mut line = FirstParentLine::new(host.find(walk[0].as_str().unwrap()));
        for (step, expected) in steps.zip(walk[2].as_array().unwrap()) {
            let context = format!("{} {} {step}", case["name"], walk[0]);
            // `7/20`: the log has only 20 commits yet.
            let (past, log) = step.split_once('/').unwrap_or((step, ""));
            let log = log.parse().unwrap_or(commits.len());
            let log = Host::new(&commits[..log], is_first_indexed);
            let to_merge = past.ends_with('m');
            let past = past.trim_end_matches('m').parse().unwrap();
            line.walk(past, to_merge, &log.history(), &CancelToken::new())
                .unwrap();
            let places = (0..commits.len()).map(|at| {
                let (place, position) = (line.place(at), line.line_position(at));
                match place {
                    Place::Line(number) => {
                        assert_eq!(position, Some(number), "{context}");
                        return number.to_string();
                    }
                    Place::PastMerge => assert_eq!(position, None, "{context}"),
                    Place::Off => assert_eq!(position, None, "{context}"),
                }
                (if place == Place::Off { "." } else { "p" }).to_owned()
            });
            assert_eq!(result(join(places, " ")), *expected, "{context}");
        }
    }
}

#[test]
fn what_a_history_reaches_is_as_before() {
    for case in golden("reach") {
        let is_digest = case["digest"].as_bool().unwrap();
        let result = |text: String| match is_digest {
            true => format!("{:016x}", fnv(&text)),
            false => text,
        };
        let commits = text(&case, "commits").split_terminator(';');
        let commits: Vec<Vec<_>> = commits.map(|commit| commit.split(' ').collect()).collect();
        let host = Host::new(&commits, case["first"].as_bool().unwrap());
        check_branches(&case, &host, &result);
        check_worktrees(&case, &host, &result);
        check_heads(&case, &host, &result);
        check_lines(&case, &host, &commits, &result);
        check_walks(&case, &host, &commits, &result);
    }
}

/// C# sorts with `CompareOrdinal`: by UTF-16 units, where a character outside the basic plane comes before U+E000, and
/// only the same text is HEAD's name.
#[test]
fn ordinal_names_sort_by_utf16_units() {
    let locals = ["\u{FF5E}", "\u{1F600}", "f", "\u{E9}", "e\u{301}"];
    let remotes = ["o/b", "o/B", "o/a"];
    let order = tip_order(Some("\u{E9}"), &locals, &remotes, TextRules::Ordinal);
    assert_eq!(order, [3, 4, 2, 1, 0, 6, 7, 5]);
    let order = tip_order(None, &locals, &remotes, TextRules::Canonical);
    assert_eq!(order, [2, 3, 4, 0, 1, 6, 7, 5]);
}

/// Every loop looks at the token before its first step; the layout is also cancelled on the way.
#[test]
fn a_cancelled_token_ends_every_loop() {
    let (cancel, never) = (CancelToken::new(), CancelToken::new());
    cancel.cancel();
    let host = Host::new(&[vec!["a", "b"], vec!["b"]], false);
    let history = host.history();
    let tips = [Some(0)];
    assert_eq!(claims(&history, &tips, &cancel), Err(Cancelled));
    assert_eq!(worktree_masks(&history, &tips, &cancel), Err(Cancelled));
    assert!(HeadReach::new(&history, Some(0), &cancel).is_err());
    let rows = [0, 1].map(|at| LaneRow {
        at,
        indexed_at: at,
        first_parent: (at == 0).then_some(1),
    });
    assert_eq!(lane_line(&rows, 0, &cancel), Err(Cancelled));
    let mut line = FirstParentLine::new(Some(0));
    assert_eq!(line.walk(2, false, &history, &cancel), Err(Cancelled));
    assert_eq!(line.walk(2, false, &history, &never), Ok(()));
    assert_eq!(line.place(1), Place::Line(1));

    let commits = Ids::Text.commits("a b;b");
    let error = append(&mut layout(None), &commits, &cancel).err();
    assert_eq!(error, Some(LayoutError::Cancelled));

    // Cancelled on the way.
    let late = CancelToken::new();
    let hash = |at: usize| Oid::from_text(&at.to_le_bytes());
    let fed = std::cell::Cell::new(0);
    let parents = |at: usize| {
        fed.set(at);
        if at == 1000 {
            late.cancel();
        }
        [hash(at + 1)].into_iter()
    };
    let error = layout(None).append(1_000_000, hash, parents, &late).err();
    assert_eq!(error, Some(LayoutError::Cancelled));
    assert!(fed.get() < 5000, "{}", fed.get());
}

#[test]
fn a_hosts_wrong_numbers_are_outside_the_log() {
    // Commit 0 has the parents 7, -9 and 1, commit 1 a range that ends before it starts, commit 2 one past the list.
    let history = ParentPositions {
        starts: &[0, 3, 2, u32::MAX],
        parents: &[7, i32::MIN, 1],
    };
    let parents: Vec<Vec<_>> = (0..3).map(|at| history.parents(at).collect()).collect();
    assert_eq!(parents, [vec![None, None, Some(1)], vec![], vec![]]);
    let never = CancelToken::new();
    let tips = [Some(usize::MAX), Some(3), None, Some(0)];
    assert_eq!(claims(&history, &tips, &never), Ok(vec![3, 3, -1]));
    assert_eq!(worktree_masks(&history, &tips, &never), Ok(vec![8, 8, 0]));
    let reach = HeadReach::new(&history, Some(usize::MAX), &never).unwrap();
    assert!(reach.runs(0..usize::MAX).is_empty());
    let mut line = FirstParentLine::new(Some(usize::MAX));
    line.walk(usize::MAX, false, &history, &never).unwrap();
    assert_eq!(line.place(usize::MAX), Place::Off);
    let row = |at, first_parent| LaneRow {
        at,
        indexed_at: u32::MAX,
        first_parent: Some(first_parent),
    };
    let rows = [row(5, u32::MAX), row(2, 0), row(2, 2), row(u32::MAX, 2)];
    for at in [0, 2, 5, u32::MAX] {
        assert!(lane_line(&rows, at, &never).unwrap().len() <= rows.len());
    }
}

/// A store gives the same parents as a host's arrays, so every answer above holds for it.
#[cfg(unix)]
#[test]
fn a_store_is_a_history() {
    use histq_core::log_store::{LayoutInput, LogStore};
    use histq_core::process::{GitCommand, StopMode};
    use histq_core::read::log::{LogOrder, LogQuery};

    let cases = golden("reach");
    let case = cases
        .iter()
        .find(|case| case["name"] == "random 1")
        .unwrap();
    let commits = text(case, "commits").split(';');
    let commits: Vec<Vec<_>> = commits.map(|commit| commit.split(' ').collect()).collect();
    let records = commits.iter().map(|commit| {
        let ids: Vec<_> = commit
            .iter()
            .map(|name| Ids::Sha1.id(name).to_string())
            .collect();
        format!("{}\x1f{}\x1f1\x1f1\0", ids[0], ids[1..].join(" "))
    });
    let mut command = GitCommand::new("/bin/sh", "/", StopMode::KillTree);
    // The log's own arguments follow, which `cat` does not get.
    command.args = vec!["-c".into(), "/bin/cat".into()];
    command.stdin = Some(join(records, "").into());
    let mut store = None;
    let query = LogQuery {
        hidden: Vec::new(),
        solo: Vec::new(),
        also_from: Vec::new(),
        order: LogOrder::Date,
    };
    let input = || {
        Ok::<_, ()>(LayoutInput {
            coloring: LaneColoring::Branch,
            pinned: Vec::new(),
            max_lanes: None,
            top: Vec::new(),
            hung: Vec::new(),
        })
    };
    LogStore::read(command, &query, input, &CancelToken::new(), |version| {
        store = Some(version);
    })
    .unwrap();

    let (store, host) = (store.unwrap(), Host::new(&commits, false));
    assert_eq!(store.count(), commits.len());
    for at in 0..commits.len() {
        assert!(
            store.parents(at).eq(host.history().parents(at)),
            "commit {at}"
        );
    }
}
