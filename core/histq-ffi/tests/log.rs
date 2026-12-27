//! The ops and calls on the log and its graph, as `histq_core.h` describes them: against what the Swift code gave before
//! it moved here (the fixtures of `histq-core`), and a version against what a host gets for its own commits.

mod host;

use std::collections::HashMap;
use std::fmt::Write as _;

use histq_ffi::hc_release;
use serde_json::{Value, json};

use host::call_core;

const NO_HANDLE: &str = r#"{"kind":"no_handle","fields":{}}"#;

fn invalid(field: &str) -> String {
    format!(r#"{{"kind":"invalid_message","fields":{{"field":"{field}"}}}}"#)
}

/// The bytes of a reply without JSON.
fn bytes_of(request: &Value, bytes: &[u8]) -> Vec<u8> {
    let (status, json, bytes) = call_core(request, bytes);
    assert_eq!((status, json.as_str()), (0, ""), "{request}");
    bytes
}

/// The JSON of a reply without bytes.
fn json_of(request: &Value) -> Value {
    let (status, json, bytes) = call_core(request, &[]);
    assert_eq!((status, bytes), (0, Vec::new()), "{request}: {json}");
    serde_json::from_str(&json).unwrap()
}

fn error_of(request: &Value, bytes: &[u8]) -> String {
    let (status, json, bytes) = call_core(request, bytes);
    assert_eq!((status, bytes), (1, Vec::new()), "{request}: {json}");
    json
}

fn u32s(numbers: impl IntoIterator<Item = u32>) -> Vec<u8> {
    numbers.into_iter().flat_map(u32::to_le_bytes).collect()
}

fn i32s(numbers: impl IntoIterator<Item = i32>) -> Vec<u8> {
    numbers.into_iter().flat_map(i32::to_le_bytes).collect()
}

fn i64s(numbers: &[i64]) -> Vec<u8> {
    numbers.iter().flat_map(|one| one.to_le_bytes()).collect()
}

fn read_i32s(bytes: &[u8]) -> Vec<i32> {
    let (numbers, rest) = bytes.as_chunks();
    assert!(rest.is_empty());
    numbers.iter().copied().map(i32::from_le_bytes).collect()
}

fn read_u64s(bytes: &[u8]) -> Vec<u64> {
    let (numbers, rest) = bytes.as_chunks();
    assert!(rest.is_empty());
    numbers.iter().copied().map(u64::from_le_bytes).collect()
}

fn u32_at(bytes: &[u8], at: usize) -> u32 {
    u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap())
}

fn join<T: ToString>(items: impl IntoIterator<Item = T>, separator: &str) -> String {
    let items: Vec<_> = items.into_iter().map(|item| item.to_string()).collect();
    items.join(separator)
}

// MARK: - Packed layouts

/// The bytes of `graph.append`: each commit is its id and those of its parents.
fn pack_ids(commits: &[Vec<impl AsRef<str>>]) -> Vec<u8> {
    let mut bytes = Vec::new();
    for commit in commits {
        bytes.extend(u32s([commit.len() as u32 - 1]));
        for id in commit {
            bytes.extend(u32s([id.as_ref().len() as u32]));
            bytes.extend(id.as_ref().as_bytes());
        }
    }
    bytes
}

/// A graph row: lane, width, color, and the segments of both halves as they are.
#[derive(Clone, Debug, PartialEq)]
struct Row {
    node: [u32; 3],
    top: Vec<u8>,
    bottom: Vec<u8>,
}

impl Row {
    fn read(bytes: &[u8], at: usize) -> Self {
        let half = |at: usize| {
            let (start, count) = (u32_at(bytes, at) as usize, u32_at(bytes, at + 4) as usize);
            bytes[start..start + count * 16].to_vec()
        };
        assert_eq!(u32_at(bytes, at + 12), 0);
        Self {
            node: [0, 4, 8].map(|field| u32_at(bytes, at + field)),
            top: half(at + 16),
            bottom: half(at + 24),
        }
    }
}

/// A row that is no commit: list, number, the commit below it, whether it is at the top.
type Placed = ([u32; 4], Row);

/// Reads `ROWS`.
fn read_graph(bytes: &[u8]) -> (Vec<Row>, Vec<Placed>) {
    let [rows, placed, segments, zero] = [0, 4, 8, 12].map(|at| u32_at(bytes, at) as usize);
    let placed_at = 16 + rows * 32;
    let size = placed_at + placed * 48 + segments * 16;
    assert_eq!((zero, bytes.len()), (0, size));
    let rows = (0..rows).map(|row| Row::read(bytes, 16 + row * 32));
    let placed = (0..placed).map(|row| {
        let at = placed_at + row * 48;
        let place = [0, 4, 8, 12].map(|field| u32_at(bytes, at + field));
        (place, Row::read(bytes, at + 16))
    });
    (rows.collect(), placed.collect())
}

/// `HISTORY` of commits, whose parents are where the last (or the first) commit of that name is.
fn pack_history(commits: &[Vec<&str>], index: &HashMap<&str, i32>) -> Vec<u8> {
    let mut starts = vec![0];
    let mut parents = Vec::new();
    for commit in commits {
        parents.extend((commit[1..].iter()).map(|name| index.get(name).copied().unwrap_or(-1)));
        starts.push(parents.len() as u32);
    }
    [u32s([commits.len() as u32]), u32s(starts), i32s(parents)].concat()
}

fn index<'a>(commits: &[Vec<&'a str>], is_first: bool) -> HashMap<&'a str, i32> {
    let mut index = HashMap::new();
    for (at, commit) in commits.iter().enumerate() {
        let entry = index.entry(commit[0]).or_insert(at as i32);
        if !is_first {
            *entry = at as i32;
        }
    }
    index
}

// MARK: - The golden cases of the graph

fn golden(file: &str, section: &str) -> Vec<Value> {
    let mut golden: Value = serde_json::from_str(file).unwrap();
    serde_json::from_value(golden[section].take()).unwrap()
}

const GRAPH: &str = include_str!("../../histq-core/tests/fixtures/graph.json");
const LOG: &str = include_str!("../../histq-core/tests/fixtures/log.json");

fn text<'a>(value: &'a Value, field: &str) -> &'a str {
    value[field].as_str().unwrap()
}

fn list<'a>(value: &'a Value, field: &str) -> &'a [Value] {
    value[field].as_array().unwrap()
}

/// `"m a s;a b"`: m with the parents a and s, then a with the parent b.
fn read_commits(text: &str) -> Vec<Vec<&str>> {
    let commits = text.split_terminator(';');
    commits.map(|commit| commit.split(' ').collect()).collect()
}

/// FNV-1a, 64 bits.
fn fnv(text: &str) -> u64 {
    text.bytes().fold(0xCBF2_9CE4_8422_2325, |hash, byte| {
        (hash ^ u64::from(byte)).wrapping_mul(0x100_0000_01B3)
    })
}

/// Turns rows into the fixture's text: `lane.color.width|top|bottom`; a half is `=` when it equals the one before it.
#[derive(Default)]
struct Describer {
    last: Option<Vec<u8>>,
}

impl Describer {
    fn row(&mut self, row: &Row) -> String {
        let [top, bottom] = [&row.top, &row.bottom].map(|half| {
            if self.last.as_ref() == Some(half) {
                return "=".to_owned();
            }
            self.last = Some(half.clone());
            join(half.chunks(16).map(describe_segment), ",")
        });
        let [lane, width, color] = row.node;
        format!("{lane}.{color}.{width}|{top}|{bottom}")
    }
}

fn describe_segment(segment: &[u8]) -> String {
    let (from, to) = (u32_at(segment, 0), u32_at(segment, 4));
    let mut text = match segment[13] {
        0 if from == to => from.to_string(),
        1 => format!("{from}>{to}"),
        2 => format!("{from}<{to}"),
        shape => format!("{from}?{to}?{shape}"),
    };
    write!(text, ":{}", segment[12]).unwrap();
    text.extend((segment[14] == 1).then_some('~'));
    match u32_at(segment, 8) as i32 {
        -1 => {}
        owner => write!(text, "@{owner}").unwrap(),
    }
    text
}

fn new_graph(coloring: &str, pinned: &[&str]) -> u64 {
    let request = json!({"graph.new": {"coloring": coloring, "pinned": pinned}});
    json_of(&request)["handle"].as_u64().unwrap()
}

/// `"w:h2 s:- t:x"`: a WIP row on h2, a stash without a base, another worktree's WIP row on x.
fn synthetic(text: &str) -> Value {
    let rows = text.split_whitespace().map(|row| {
        let (kind, base) = row.split_once(':').unwrap();
        let kind = match kind {
            "w" => "wip",
            "s" => "stash",
            _ => "worktree_wip",
        };
        json!({"kind": kind, "base": (base != "-").then_some(base)})
    });
    rows.collect()
}

/// One text per op of a case, as the fixture has them.
fn lay_out(case: &Value, coloring: &str) -> Vec<String> {
    let pinned: Vec<_> = text(case, "pinned").split_whitespace().collect();
    let digest = case["digest"].as_u64().unwrap() as usize;
    let mut graph = new_graph(coloring, &pinned);
    let clone = |graph: u64| -> u64 {
        let clone = json_of(&json!({"graph.clone": {"handle": graph}}));
        clone["handle"].as_u64().unwrap()
    };
    let mut copy = clone(graph);
    let results = list(case, "ops").iter().map(|op| {
        let input = op[1].as_str().unwrap_or_default();
        match op[0].as_str().unwrap() {
            "append" => {
                let rows = synthetic(input);
                let request = json!({"graph.append_synthetic": {"handle": graph, "rows": rows}});
                let (rows, placed) = read_graph(&bytes_of(&request, &[]));
                assert_eq!(placed, []);
                let mut describer = Describer::default();
                join(rows.iter().map(|row| describer.row(row)), ";")
            }
            "hang" => {
                let request = json!({"graph.hang": {"handle": graph, "rows": synthetic(input)}});
                assert!(bytes_of(&request, &[]).is_empty());
                String::new()
            }
            "copy" => {
                hc_release(copy);
                copy = clone(graph);
                String::new()
            }
            "swap" => {
                std::mem::swap(&mut graph, &mut copy);
                String::new()
            }
            _ => {
                let (mut rows, mut hung) = (Vec::new(), Vec::new());
                let (mut describer, mut hung_describer) =
                    (Describer::default(), Describer::default());
                for page in read_commits(input).chunks(3) {
                    let request = json!({"graph.append": {"handle": graph}});
                    let (page, placed) = read_graph(&bytes_of(&request, &pack_ids(page)));
                    rows.extend(page.iter().map(|row| describer.row(row)));
                    hung.extend(placed.iter().map(|([list, number, above, at_top], row)| {
                        assert_eq!((list, at_top), (&1, &0));
                        format!("{above}.{number}.{}", hung_describer.row(row))
                    }));
                }
                let rows = if digest == 0 {
                    rows.join(";")
                } else {
                    let parts = rows.chunks(digest);
                    join(
                        parts.map(|rows| format!("{:016x}", fnv(&rows.join(";")))),
                        " ",
                    )
                };
                let waiting = bytes_of(&json!({"graph.waiting": {"handle": graph}}), &[]);
                let waiting = join(read_i32s(&waiting), " ");
                format!("{rows}#{}#{waiting}", hung.join(";"))
            }
        }
    });
    let results = results.collect();
    hc_release(graph);
    hc_release(copy);
    results
}

#[test]
fn the_layout_is_as_before() {
    for case in golden(GRAPH, "layout") {
        for coloring in ["branch", "column"] {
            let expected = list(&case, coloring);
            assert_eq!(lay_out(&case, coloring), expected, "{}", case["name"]);
        }
    }
}

/// The log of a golden case: a version, or what a host sends.
struct Source<'a> {
    store: Option<u64>,
    history: Vec<u8>,
    /// Where the host's own index has a name.
    index: &'a HashMap<&'a str, i32>,
}

impl Source<'_> {
    /// The reply to a question about the log and some tips.
    fn ask(&self, name: &str, mut fields: Value, tips: &[&str]) -> (String, Vec<u8>) {
        let mut bytes = Vec::new();
        if let Some(store) = self.store {
            let hashes = tips.iter().map(|tip| (*tip != "-").then(|| hash_of(tip)));
            fields["tips"] = hashes.collect();
            fields["handle"] = store.into();
        } else {
            let position = |tip| self.index.get(tip).copied().unwrap_or(-1);
            bytes.clone_from(&self.history);
            bytes.extend(i32s(tips.iter().map(position)));
        }
        let (status, json, bytes) = call_core(&json!({ name: fields }), &bytes);
        assert_eq!(status, 0, "{json}");
        (json, bytes)
    }
}

/// The hash that a commit of a golden case has in a store.
fn hash_of(name: &str) -> String {
    format!("{:016x}{:024x}", fnv(name), fnv(&format!("{name}/")))
}

/// Claims, masks and HEAD's reach of a golden case.
fn check_reach(case: &Value, source: &Source, commits: usize) {
    let result = |text: String| match case["digest"].as_bool().unwrap() {
        true => format!("{:016x}", fnv(&text)),
        false => text,
    };
    for branches in list(case, "branches") {
        let names = |field| -> (Vec<&str>, Vec<&str>) {
            let pairs = list(branches, field).iter();
            let pairs = pairs.map(|pair| (pair[0].as_str().unwrap(), pair[1].as_str().unwrap()));
            pairs.unzip()
        };
        let ((locals, local_tips), (remotes, remote_tips)) = (names("locals"), names("remotes"));
        let fields = json!({"head": branches["head"], "locals": locals, "remotes": remotes,
            "rules": "canonical"});
        let tips = [local_tips, remote_tips].concat();
        let (json, claims) = source.ask("graph.claims", fields, &tips);
        assert_eq!(json, json!({"names": branches["names"]}).to_string());
        let claims = read_i32s(&claims).into_iter().map(|claim| match claim {
            -1 => ".".to_owned(),
            claim => claim.to_string(),
        });
        assert_eq!(
            result(join(claims, " ")),
            text(branches, "claims"),
            "{}",
            case["name"]
        );
    }
    for worktrees in list(case, "worktrees") {
        let tips: Vec<_> = worktrees[0].as_str().unwrap().split_whitespace().collect();
        let (json, masks) = source.ask("graph.worktree_masks", json!({}), &tips);
        assert_eq!(json, "");
        let masks = read_u64s(&masks).into_iter().map(|mask| match mask {
            0 => ".".to_owned(),
            mask => format!("{mask:x}"),
        });
        assert_eq!(result(join(masks, " ")), worktrees[1], "{}", case["name"]);
    }
    for head in list(case, "heads") {
        let (json, words) = source.ask("graph.head_reach", json!({}), &[head[0].as_str().unwrap()]);
        assert_eq!(json, "");
        let words = read_u64s(&words);
        assert_eq!(words.len(), commits.div_ceil(64));
        let bits = (0..commits).map(|at| words[at / 64] >> (at % 64) & 1);
        assert_eq!(result(join(bits, "")), head[1], "{}", case["name"]);
    }
}

/// The lines through all commits, each as the fixture has it; `line` gives the one through a commit.
fn check_lines(case: &Value, commits: usize, line: impl Fn(usize) -> Vec<u8>) {
    let mut known = HashMap::new();
    let lines = (0..commits).map(|at| {
        let line = join(read_i32s(&line(at)), ",");
        match known.get(&line) {
            Some(same) => format!("={same}"),
            None => {
                known.insert(line.clone(), at);
                line
            }
        }
    });
    let lines = lines.collect::<Vec<_>>().join(" ");
    let lines = match case["digest"].as_bool().unwrap() {
        true => format!("{:016x}", fnv(&lines)),
        false => lines,
    };
    assert_eq!(lines, text(case, "lines"), "{}", case["name"]);
}

#[test]
fn what_a_hosts_log_reaches_is_as_before() {
    for case in golden(GRAPH, "reach") {
        let commits = read_commits(text(&case, "commits"));
        let index = index(&commits, case["first"].as_bool().unwrap());
        let source = Source {
            store: None,
            history: pack_history(&commits, &index),
            index: &index,
        };
        check_reach(&case, &source, commits.len());

        let pinned: Vec<_> = text(&case, "pinned").split_whitespace().collect();
        let graph = new_graph("branch", &pinned);
        let request = json!({"graph.append": {"handle": graph}});
        let (rows, _) = read_graph(&bytes_of(&request, &pack_ids(&commits)));
        hc_release(graph);
        check_lines(&case, commits.len(), |at| {
            let lane = (0..commits.len()).filter(|&row| rows[row].node[0] == rows[at].node[0]);
            let lane = lane.flat_map(|row| {
                let parent = commits[row].get(1).and_then(|parent| index.get(parent));
                [
                    row as i32,
                    index[commits[row][0]],
                    parent.copied().unwrap_or(-1),
                ]
            });
            bytes_of(&json!({"graph.lane_line": {"at": at}}), &i32s(lane))
        });
    }
}

// MARK: - The golden cases of the log

#[test]
fn the_arguments_are_as_before() {
    for case in golden(LOG, "arguments") {
        let field = |name: &str| case[name].clone();
        let query = json!({"hidden": field("hidden"), "solo": field("solo"),
            "also_from": field("also_from"), "order": field("order")});
        let mut reply = json_of(&json!({"log.arguments": {"query": query}}));
        let arguments = reply["arguments"].as_array_mut().unwrap();
        // The two that Swift does not have.
        let own: Vec<_> = arguments.drain(1..3).collect();
        assert_eq!(own, ["--no-show-signature", "--encoding=UTF-8"]);
        assert_eq!(*arguments, list(&case, "arguments"), "{case}");
    }
}

/// `"m@450 a b;a@3"`: commits with their seconds.
fn read_times(text: &str) -> (Vec<Vec<&str>>, Vec<i64>) {
    let commits = read_commits(text).into_iter().map(|mut commit| {
        let (name, time) = commit[0].split_once('@').unwrap_or((commit[0], "0"));
        commit[0] = name;
        (commit, time.parse::<i64>().unwrap())
    });
    commits.unzip()
}

fn tip_names<'a>(commits: &[Vec<&'a str>], is_first: bool) -> Vec<&'a str> {
    let history = pack_history(commits, &index(commits, is_first));
    let tips = read_i32s(&bytes_of(&json!({"log.tips_of": {}}), &history)).into_iter();
    tips.map(|at| commits[at as usize][0]).collect()
}

#[test]
fn the_tips_and_the_merges_are_as_before() {
    for case in golden(LOG, "tips") {
        let commits = read_commits(case[0].as_str().unwrap());
        let names = tip_names(&commits, case[1].as_bool().unwrap());
        assert_eq!(names.join(" "), case[2], "{case}");
    }
    for case in golden(LOG, "merges") {
        let [(new, new_times), (old, old_times)] =
            [0, 1].map(|field| read_times(case[field].as_str().unwrap()));
        let new_names: Vec<_> = new.iter().map(|commit| commit[0]).collect();
        let names = [new_names.clone(), tip_names(&old, false)].concat();
        let mut bytes = u32s([(names.len() - new.len()) as u32]);
        for tip in &names[new.len()..] {
            bytes.extend(u32s([tip.len() as u32]));
            bytes.extend(tip.as_bytes());
        }
        bytes.extend(pack_ids(&new));
        let tips = read_i32s(&bytes_of(&json!({"log.tips_adding": {}}), &bytes));
        let tips: Vec<_> = tips.iter().map(|&tip| names[tip as usize]).collect();
        assert_eq!(tips.join(" "), case[2], "{case}");

        // As a history, but the parents are positions in the old log.
        let parents = pack_history(&new, &index(&old, false));
        let bytes = [
            u32s([new.len() as u32, old.len() as u32]),
            i64s(&new_times),
            i64s(&old_times),
            parents[4..].to_vec(),
        ];
        let above = read_i32s(&bytes_of(
            &json!({"log.merge_by_date": {}}),
            &bytes.concat(),
        ));
        assert_eq!(above.len(), new.len());
        let mut names: Vec<_> = old.iter().map(|commit| commit[0]).collect();
        for (placed, (above, name)) in above.iter().zip(new_names).enumerate() {
            names.insert(*above as usize + placed, name);
        }
        assert_eq!(names.join(" "), case[3], "{case}");
    }
}

// MARK: - The exact bytes

/// Written and read by hand in Swift and C#, so these are the bytes themselves.
#[test]
fn the_rows_keep_their_layout() {
    let graph = new_graph("branch", &[]);
    let rows = json!([{"kind": "stash", "base": "b"}]);
    let hang = json!({"graph.hang": {"handle": graph, "rows": rows}});
    assert_eq!(call_core(&hang, &[]), (0, String::new(), Vec::new()));
    // m with the parents b and x, then b.
    let commits = b"\x02\0\0\0\x01\0\0\0m\x01\0\0\0b\x01\0\0\0x\0\0\0\0\x01\0\0\0b";
    let request = json!({"graph.append": {"handle": graph}});
    let reply = bytes_of(&request, commits);
    hc_release(graph);

    let segment = |from: u32, to: u32, owner: i32, look: [u8; 4]| {
        [u32s([from, to]), i32s([owner]), look.to_vec()].concat()
    };
    let expected = [
        // 2 rows, a hung one and 11 segments, which start at 16 + 2 * 32 + 48 = 128.
        u32s([2, 1, 11, 0]),
        // m: lane 0, width 2, color 0, no top half, a bottom half of 2.
        u32s([0, 2, 0, 0, 128, 0, 128, 2]),
        // b: width 3, a top half of 3, a bottom half of 1.
        u32s([0, 3, 0, 0, 240, 3, 288, 1]),
        // The stash: a hung row, number 0, above commit 1, not at the top. Lane 2, width 3, color 10.
        u32s([1, 0, 1, 0]),
        u32s([2, 3, 10, 0, 160, 2, 192, 3]),
        // Color, shape, dashed, 0.
        segment(0, 0, 0, [0, 0, 0, 0]),
        segment(0, 1, 0, [1, 2, 0, 0]),
        segment(0, 0, 0, [0, 0, 0, 0]),
        segment(1, 1, 0, [1, 0, 0, 0]),
        segment(0, 0, 0, [0, 0, 0, 0]),
        segment(1, 1, 0, [1, 0, 0, 0]),
        segment(2, 2, -1, [10, 0, 1, 0]),
        segment(0, 0, 0, [0, 0, 0, 0]),
        segment(1, 1, 0, [1, 0, 0, 0]),
        segment(2, 0, -1, [10, 1, 1, 0]),
        segment(1, 1, 0, [1, 0, 0, 0]),
    ];
    assert_eq!(reply, expected.concat());
}

/// `HISTORY` of m with the parents b and x, then b: x is outside the log.
fn history() -> Vec<u8> {
    [u32s([2]), u32s([0, 2, 2]), i32s([1, -1])].concat()
}

#[test]
fn the_questions_keep_their_layout() {
    let claims = json!({"graph.claims": {"head": "main", "locals": ["a", "main"],
        "remotes": ["o/x"], "rules": "ordinal"}});
    let bytes = [history(), i32s([1, 1, -1])].concat();
    let (status, json, bytes) = call_core(&claims, &bytes);
    assert_eq!(
        (status, json.as_str()),
        (0, r#"{"names":["main","a","o/x"]}"#)
    );
    assert_eq!(bytes, i32s([-1, 0]));
    let masks = json!({"graph.worktree_masks": {}});
    let bytes = bytes_of(&masks, &[history(), i32s([1, 0])].concat());
    assert_eq!(bytes, [2, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0]);
    let reach = json!({"graph.head_reach": {}});
    let bytes = bytes_of(&reach, &[history(), i32s([1])].concat());
    assert_eq!(bytes, [2, 0, 0, 0, 0, 0, 0, 0]);
    // Commits 3 and 9 of a lane; the parent of 9 is outside the log.
    let line = json!({"graph.lane_line": {"at": 9}});
    assert_eq!(bytes_of(&line, &i32s([3, 3, 9, 9, 9, -1])), i32s([3, 9]));
    // Any number is only looked for.
    let line = json!({"graph.lane_line": {"at": i32::MAX}});
    let bytes = bytes_of(&line, &i32s([i32::MAX; 3]));
    assert_eq!(bytes, i32s([i32::MAX]));
    assert_eq!(bytes_of(&json!({"log.tips_of": {}}), &history()), i32s([0]));
    // The tips b and c, then a new m with the parents b and x: m and c are left, 0 and 2 of m, b and c.
    let bytes = b"\x02\0\0\0\x01\0\0\0b\x01\0\0\0c\x02\0\0\0\x01\0\0\0m\x01\0\0\0b\x01\0\0\0x";
    let request = json!({"log.tips_adding": {}});
    assert_eq!(bytes_of(&request, bytes), i32s([0, 2]));
    // New commits of the times 10 and 5, the first on the second old one, between old ones of 7 and 3.
    let bytes = [
        u32s([2, 2]),
        i64s(&[10, 5]),
        i64s(&[7, 3]),
        u32s([0, 1, 1]),
        i32s([1]),
    ];
    let request = json!({"log.merge_by_date": {}});
    assert_eq!(bytes_of(&request, &bytes.concat()), i32s([0, 1]));
}

// MARK: - Wrong input

/// Every message that says too much, too little or something wrong is an error, and nothing panics or allocates what a
/// number in it asks for.
#[test]
fn a_wrong_message_is_an_error() {
    let claims = |count: usize| {
        json!({"graph.claims": {"head": null, "locals": vec!["a"; count], "remotes": [],
            "rules": "canonical"}})
    };
    let masks = json!({"graph.worktree_masks": {}});
    let reach = json!({"graph.head_reach": {}});
    let line = json!({"graph.lane_line": {"at": 0}});
    let (tips, adding) = (json!({"log.tips_of": {}}), json!({"log.tips_adding": {}}));
    let merge = json!({"log.merge_by_date": {}});
    let graph = new_graph("branch", &[]);
    let append = json!({"graph.append": {"handle": graph}});
    let max = u32::MAX;
    let odd = |mut bytes: Vec<u8>| {
        bytes.push(0);
        bytes
    };
    let with_history = |numbers: &[i32]| [history(), i32s(numbers.iter().copied())].concat();
    for (request, bytes) in [
        // No commit count, more commits or parents than there are bytes.
        (&tips, Vec::new()),
        (&tips, u32s([max])),
        (&tips, u32s([max - 1, 0])),
        (&tips, u32s([1, 0, max])),
        // Starts that go back or do not begin at 0, a parent behind or before the log, bytes behind the history.
        (&tips, u32s([2, 0, 2, 1, 0])),
        (&tips, u32s([1, 1, 1, 0])),
        (&tips, u32s([1, 0, 1, 1])),
        (&tips, [u32s([1, 0, 1]), i32s([-2])].concat()),
        (&tips, with_history(&[0])),
        (&masks, with_history(&[2])),
        (&masks, odd(with_history(&[0]))),
        (&reach, with_history(&[i32::MIN])),
        // A lane row that is cut, not in order, or has a position below 0.
        (&line, i32s([0, 0])),
        (&line, odd(Vec::new())),
        (&line, i32s([1, 1, -1, 1, 1, -1])),
        (&line, i32s([0, -1, -1])),
        (&line, i32s([0, 0, -2])),
        (&merge, u32s([0])),
        (&merge, u32s([max, max])),
        (&merge, [u32s([0, 1]), i64s(&[5])].concat()),
        // A parent of a new commit must be in the old log.
        (
            &merge,
            [u32s([1, 1]), i64s(&[5, 5]), u32s([0, 1, 1])].concat(),
        ),
        (&adding, u32s([max])),
        (&adding, u32s([0, 0, 4])),
        (&append, u32s([max, 0, 0])),
        (&append, u32s([0, max])),
        (&append, odd(u32s([0, 0]))),
    ] {
        assert_eq!(
            error_of(request, &bytes),
            invalid("bytes"),
            "{request} {bytes:?}"
        );
    }
    // Refused before the layout changed, so it goes on.
    assert_eq!(
        read_graph(&bytes_of(&append, &pack_ids(&[vec!["a"]])))
            .0
            .len(),
        1
    );

    // Another number of tips than of names, and other than one HEAD.
    for (request, bytes) in [
        (&claims(1), with_history(&[])),
        (&claims(1), with_history(&[0, 0])),
        (&reach, with_history(&[])),
        (&reach, with_history(&[0, 0])),
    ] {
        assert_eq!(error_of(request, &bytes), invalid("tips"), "{request}");
    }
    // Hashes without a version, and a version without hashes.
    let request = json!({"graph.head_reach": {"tips": [null]}});
    assert_eq!(error_of(&request, &[]), invalid("handle"));
    let request = json!({"graph.head_reach": {"handle": 1}});
    assert_eq!(error_of(&request, &[]), invalid("tips"));

    // Misspelled, negative or missing.
    for request in [
        json!({"log.arguments": {"query": {"order": "date", "hide": []}}}),
        json!({"log.commits_at": {"handle": graph, "first": -1, "count": 1}}),
        json!({"graph.new": {"pinned": []}}),
        json!({"graph.append": {"handle": graph, "hash_len": 40}}),
        json!({"graph.hang": {"handle": graph, "rows": [{"kind": "row", "base": null}]}}),
        json!({"graph.waiting": {}}),
    ] {
        let error = error_of(&request, &[]);
        assert!(
            error.starts_with(r#"{"kind":"invalid_message","fields":{"column":"#),
            "{error}"
        );
    }

    // A handle that is released, or of something else.
    let hash = "0".repeat(40);
    let lane = json_of(&json!({"lane.new": {}}))["lane"].as_u64().unwrap();
    let of_a_version = |handle: u64| {
        [
            json!({"log.find": {"handle": handle, "hash": hash}}),
            json!({"log.tips": {"handle": handle}}),
            json!({"log.commits_at": {"handle": handle, "first": 0, "count": 1}}),
            json!({"log.synthetic": {"handle": handle}}),
            json!({"graph.worktree_masks": {"handle": handle, "tips": []}}),
            json!({"graph.lane_line": {"handle": handle, "at": 0}}),
            json!({"graph.first_parents": {"handle": handle, "head": hash}}),
            json!({"graph.places": {"line": handle, "to_merge": false}}),
        ]
    };
    let of_a_graph = |handle: u64| {
        [
            json!({"graph.append": {"handle": handle}}),
            json!({"graph.append_synthetic": {"handle": handle, "rows": []}}),
            json!({"graph.hang": {"handle": handle, "rows": []}}),
            json!({"graph.clone": {"handle": handle}}),
            json!({"graph.waiting": {"handle": handle}}),
        ]
    };
    let mut requests = [of_a_version(graph), of_a_version(lane)].concat();
    requests.extend(of_a_graph(lane));
    hc_release(graph);
    hc_release(lane);
    requests.extend(of_a_graph(graph));
    for request in requests {
        assert_eq!(error_of(&request, &[]), NO_HANDLE, "{request}");
    }
}

/// The state of a layout that failed is half-way through a row.
#[test]
fn a_failed_layout_is_not_used_again() {
    let request = json!({"graph.new": {"coloring": "branch", "max_lanes": 2}});
    let graph = json_of(&request)["handle"].as_u64().unwrap();
    let append = json!({"graph.append": {"handle": graph}});
    let error = error_of(&append, &pack_ids(&[vec!["a", "b", "c", "d"]]));
    assert_eq!(error, r#"{"kind":"graph_too_wide","fields":{"lanes":3}}"#);
    for request in [append, json!({"graph.clone": {"handle": graph}})] {
        let error = error_of(&request, &[]);
        assert_eq!(error, r#"{"kind":"graph_failed","fields":{}}"#);
    }
    hc_release(graph);
}

#[cfg(unix)]
mod unix {
    use std::ffi::c_void;
    use std::ops::Range;
    use std::path::{Path, PathBuf};
    use std::sync::Mutex;
    use std::sync::mpsc::channel;
    use std::time::{Duration, Instant};
    use std::{env, fs, process, thread};

    use histq_ffi::{HcMessage, hc_cancel, hc_start};

    use super::*;
    use crate::host::{
        CANCELLED, LAYOUT_REQUEST, Probe, Window, assert_one_final_event, fake_git, read_rows,
        reply, run, set_host, start_op, view,
    };

    /// A folder of this test, removed at its end.
    struct TempFolder(PathBuf);

    impl TempFolder {
        fn new(name: &str) -> Self {
            let path = env::temp_dir().join(format!("histq-ffi-log-{name}-{}", process::id()));
            let _ = fs::remove_dir_all(&path);
            fs::create_dir_all(&path).unwrap();
            Self(path)
        }
    }

    impl Drop for TempFolder {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    /// No user or system config, no prompts, no signing.
    fn hermetic_environment(home: &Path) -> HashMap<String, String> {
        let environment = [
            ("PATH", "/usr/bin:/bin:/usr/sbin:/sbin"),
            ("HOME", home.to_str().unwrap()),
            ("GIT_CONFIG_GLOBAL", "/dev/null"),
            ("GIT_CONFIG_NOSYSTEM", "1"),
            ("GIT_TERMINAL_PROMPT", "0"),
            ("LC_ALL", "C"),
            ("GIT_CONFIG_COUNT", "2"),
            ("GIT_CONFIG_KEY_0", "commit.gpgSign"),
            ("GIT_CONFIG_VALUE_0", "false"),
            ("GIT_CONFIG_KEY_1", "tag.gpgSign"),
            ("GIT_CONFIG_VALUE_1", "false"),
        ];
        let environment = environment.iter();
        let environment = environment.map(|(name, value)| ((*name).into(), (*value).into()));
        environment.collect()
    }

    fn git(repo: &Path) -> Value {
        json!({"program": "/usr/bin/git", "args": [], "cwd": repo,
            "env": hermetic_environment(repo), "stop_mode": "kill_tree"})
    }

    /// Git that lists what a file holds.
    fn listing(file: &Path) -> Value {
        fake_git(&format!("exec cat '{}'", file.display()))
    }

    /// The items of an op that are no bytes, and its final event.
    fn items(probe: &Probe) -> Vec<Value> {
        let events = probe.events.lock().unwrap();
        let items = events.iter().filter(|event| event.kind == 0);
        items
            .map(|event| serde_json::from_str(&event.json).unwrap())
            .collect()
    }

    /// The versions that a read sent.
    fn versions(probe: &Probe) -> Vec<Value> {
        let (kind, json) = probe.end();
        assert_eq!(kind, 1, "{json}");
        let items = items(probe).into_iter();
        items.map(|mut item| item["version"].take()).collect()
    }

    /// The complete version and the number of its commits; the first page is released.
    fn read_store(git: &Value, query: &Value, layout: &Value) -> (u64, usize) {
        let probe = Probe::laying_out(layout).leak();
        let request = json!({"log.read": {"git": git, "query": query}});
        start_op(&request.to_string(), &[], probe);
        let mut versions = versions(probe);
        let store = versions.pop().unwrap();
        assert_eq!(store["complete"], true);
        for first in versions {
            hc_release(first["handle"].as_u64().unwrap());
        }
        let count = store["count"].as_u64().unwrap() as usize;
        (store["handle"].as_u64().unwrap(), count)
    }

    // MARK: - A version against the golden cases

    #[test]
    fn what_a_version_reaches_is_as_before() {
        let folder = TempFolder::new("reach");
        let file = folder.0.join("log");
        for case in golden(GRAPH, "reach") {
            // A version always finds the last commit of a name.
            if case["first"].as_bool().unwrap() {
                continue;
            }
            let commits = read_commits(text(&case, "commits"));
            let records = commits.iter().map(|commit| {
                let hashes: Vec<_> = commit.iter().map(|name| hash_of(name)).collect();
                format!("{}\x1f{}\x1f1\x1f1\0", hashes[0], hashes[1..].join(" "))
            });
            fs::write(&file, join(records, "")).unwrap();
            let pinned = text(&case, "pinned").split_whitespace().map(hash_of);
            let layout = json!({"coloring": "branch", "pinned": pinned.collect::<Vec<_>>()});
            let query = json!({"order": "date"});
            let (store, count) = read_store(&listing(&file), &query, &layout);
            assert_eq!(count, commits.len());

            let index = index(&commits, false);
            let source = Source {
                store: Some(store),
                history: Vec::new(),
                index: &index,
            };
            check_reach(&case, &source, count);
            check_lines(&case, count, |at| {
                let request = json!({"graph.lane_line": {"at": at, "handle": store}});
                bytes_of(&request, &[])
            });
            if !case["digest"].as_bool().unwrap() {
                check_places(&case, store, count);
            }
            hc_release(store);
        }
    }

    /// Asks for HEAD's first parents as deep as each step of a golden walk goes.
    fn check_places(case: &Value, store: u64, count: usize) {
        for walk in list(case, "walks") {
            let head = hash_of(walk[0].as_str().unwrap());
            let request = json!({"graph.first_parents": {"handle": store, "head": head}});
            let line = json_of(&request)["line"].as_u64().unwrap();
            // From `7/20` on the log grows, which a version does not.
            let steps = walk[1].as_str().unwrap().split_whitespace();
            let steps = steps.take_while(|step| !step.contains('/'));
            for (step, expected) in steps.zip(walk[2].as_array().unwrap()) {
                let past: usize = step.trim_end_matches('m').parse().unwrap();
                let rows = count.min(past + 1);
                let to_merge = step.ends_with('m');
                let request = json!({"graph.places": {"line": line, "to_merge": to_merge}});
                let places = bytes_of(&request, &i32s(0..rows as i32));
                let places = read_i32s(&places).into_iter().map(|place| match place {
                    -1 => ".".to_owned(),
                    -2 => "p".to_owned(),
                    place => place.to_string(),
                });
                let expected = expected.as_str().unwrap().split_whitespace();
                let expected = join(expected.take(rows), " ");
                assert_eq!(join(places, " "), expected, "{} {walk}", case["name"]);
            }
            let request = json!({"graph.places": {"line": line, "to_merge": false}});
            assert_eq!(bytes_of(&request, &i32s([-1])), i32s([-1]));
            assert_eq!(error_of(&request, &i32s([count as i32])), invalid("bytes"));
            assert_eq!(error_of(&request, &[0]), invalid("bytes"));
            hc_release(line);
            assert_eq!(error_of(&request, &[]), NO_HANDLE);
        }
    }

    // MARK: - A version against the commits it has

    /// A commit as a host reads it from `COMMITS`.
    #[derive(Clone, Debug, PartialEq)]
    struct Commit {
        /// Its own hash, then its parents'.
        hashes: Vec<String>,
        times: [i64; 2],
        /// Subject, body, author name and email, committer name and email.
        texts: [String; 6],
    }

    /// Reads `COMMITS`.
    fn read_batch(bytes: &[u8]) -> Vec<Commit> {
        let [count, names, hash_len, zero] = [0, 4, 8, 12].map(|at| u32_at(bytes, at) as usize);
        assert_eq!(zero, 0);
        let names_at = 16 + count * 64;
        assert!(bytes.len() >= names_at + names * 8);
        let text = |at: usize, size: usize| {
            let (start, count) = (u32_at(bytes, at) as usize, u32_at(bytes, at + 4) as usize);
            str::from_utf8(&bytes[start..start + count * size]).unwrap()
        };
        let commits = (0..count).map(|row| {
            let at = 16 + row * 64;
            let time = |at: usize| i64::from_le_bytes(bytes[at..at + 8].try_into().unwrap());
            let mut hashes = vec![text(at + 16, 1).to_owned()];
            let parents = text(at + 24, hash_len).as_bytes().chunks(hash_len);
            hashes.extend(parents.map(|parent| str::from_utf8(parent).unwrap().to_owned()));
            let name = |field: usize| text(names_at + u32_at(bytes, at + field) as usize * 8, 1);
            let [subject, body] = [text(at + 32, 1), text(at + 40, 1)];
            let texts = [subject, body, name(48), name(52), name(56), name(60)];
            Commit {
                hashes,
                times: [time(at), time(at + 8)],
                texts: texts.map(Into::into),
            }
        });
        commits.collect()
    }

    /// The commits of the items of an op, and how many each item has.
    fn batches(probe: &Probe) -> (Vec<Commit>, Vec<usize>) {
        let (mut commits, mut sizes) = (Vec::new(), Vec::new());
        for event in probe.events.lock().unwrap().iter() {
            if event.kind == 0 && event.json.starts_with(r#"{"commits":"#) {
                let batch = read_batch(&event.bytes);
                assert_eq!(event.json, format!(r#"{{"commits":{}}}"#, batch.len()));
                sizes.push(batch.len());
                commits.extend(batch);
            }
        }
        (commits, sizes)
    }

    fn commits_at(store: u64, first: u64, count: u64) -> Vec<Commit> {
        let request = json!({"log.commits_at": {"handle": store, "first": first, "count": count}});
        read_batch(&bytes_of(&request, &[]))
    }

    /// A row of `hc_log_rows`.
    fn row_of(window: &Window, row: usize) -> Row {
        let at = window.row(row);
        Row {
            node: [96, 100, 104].map(|field| window.u32(at + field)),
            top: window.range(at + 80, 16).to_vec(),
            bottom: window.range(at + 88, 16).to_vec(),
        }
    }

    /// Checks a version's rows for commits that a host laid out itself: `top`, then `hung`, whose second row has no base
    /// in the log. Gives the host's rows.
    fn compare_rows(
        store: u64,
        commits: &[Commit],
        pinned: &str,
        top: &Value,
        hung: &Value,
    ) -> Vec<Row> {
        let graph = new_graph("column", &[pinned]);
        let append_synthetic = |graph: u64, rows: &Value| {
            let request = json!({"graph.append_synthetic": {"handle": graph, "rows": rows}});
            read_graph(&bytes_of(&request, &[])).0.remove(0)
        };
        let wip = append_synthetic(graph, top);
        // The row without its base goes to the top, too, and leaves the others as they are.
        let clone = json_of(&json!({"graph.clone": {"handle": graph}}));
        let clone = clone["handle"].as_u64().unwrap();
        let left = append_synthetic(clone, &json!([{"kind": "stash", "base": null}]));
        hc_release(clone);
        bytes_of(&json!({"graph.hang": {"handle": graph, "rows": hung}}), &[]);
        let ids: Vec<_> = commits.iter().map(|commit| commit.hashes.clone()).collect();
        let request = json!({"graph.append": {"handle": graph}});
        let (rows, placed) = read_graph(&bytes_of(&request, &pack_ids(&ids)));
        let waiting = json!({"graph.waiting": {"handle": graph}});
        assert_eq!(bytes_of(&waiting, &[]), u32s([1]));
        hc_release(graph);

        let at_top = [([0, 0, 0, 1], wip), ([1, 1, 0, 1], left)];
        let expected = [&at_top[..], &placed].concat();
        let synthetic = bytes_of(&json!({"log.synthetic": {"handle": store}}), &[]);
        assert_eq!(read_graph(&synthetic), (Vec::new(), expected));
        for first in (0..commits.len()).step_by(700) {
            let window = Window::new(&read_rows(store, first as u64, 700).unwrap());
            let count = window.u32(8) as usize;
            assert_eq!(count, 700.min(commits.len() - first));
            for row in 0..count {
                assert_eq!(row_of(&window, row), rows[first + row]);
                let subject = window.range(window.row(row) + 72, 1);
                assert_eq!(subject, commits[first + row].texts[0].as_bytes());
            }
        }
        rows
    }

    /// Asks everything about a log twice: from the positions a host has, and from the version.
    fn compare_answers(store: u64, commits: &[Commit], rows: &[Row]) {
        let names = commits
            .iter()
            .map(|commit| commit.hashes.iter().map(String::as_str).collect());
        let names: Vec<Vec<_>> = names.collect();
        let index = index(&names, false);
        let history = pack_history(&names, &index);
        let tips = read_i32s(&bytes_of(&json!({"log.tips_of": {}}), &history));
        let tips: Vec<_> = tips.iter().map(|&at| names[at as usize][0]).collect();
        let reply = json_of(&json!({"log.tips": {"handle": store}}));
        assert_eq!(reply, json!({ "tips": tips }));

        let last = names.len() - 1;
        let two = [names[last][0], names[1][0]];
        let branches = json!({"head": "b", "locals": ["a"], "remotes": ["b"], "rules": "ordinal"});
        for (name, fields, tips) in [
            ("graph.claims", branches, &two[..]),
            ("graph.worktree_masks", json!({}), &two),
            ("graph.head_reach", json!({}), &two[1..]),
        ] {
            let positions = i32s(tips.iter().map(|tip| index[tip]));
            let expected = call_core(
                &json!({ name: fields }),
                &[&history[..], &positions].concat(),
            );
            assert_eq!(expected.0, 0);
            let mut fields = fields;
            fields["handle"] = store.into();
            fields["tips"] = json!(tips);
            assert_eq!(call_core(&json!({ name: fields }), &[]), expected);
        }
        for at in [0, 1, last / 2, last] {
            let lane = (0..names.len()).filter(|&row| rows[row].node[0] == rows[at].node[0]);
            let lane = lane.flat_map(|row| {
                let parent = names[row].get(1).and_then(|parent| index.get(parent));
                [row as i32, row as i32, parent.copied().unwrap_or(-1)]
            });
            let line = bytes_of(&json!({"graph.lane_line": {"at": at}}), &i32s(lane));
            assert!(!line.is_empty());
            let request = json!({"graph.lane_line": {"at": at, "handle": store}});
            assert_eq!(bytes_of(&request, &[]), line);
        }
    }

    /// Reads a log for a host that keeps the commits, and into a version, and compares the two.
    fn compare(git: &Value, query: &Value, first_rows: usize) -> (u64, Vec<Commit>) {
        let request =
            json!({"log.commits": {"git": git, "query": query, "first_rows": first_rows}});
        let probe = run(&request);
        let (commits, sizes) = batches(probe);
        let total = json!({"total": commits.len()}).to_string();
        assert_eq!(probe.end(), (1, total));
        assert_eq!(sizes[0], first_rows);
        assert!(sizes[1..].iter().all(|&size| size <= 8192));

        let hash = |at: usize| commits[at].hashes[0].clone();
        let top = json!([{"kind": "wip", "base": hash(2)}]);
        let hung = json!([
            {"kind": "stash", "base": hash(commits.len() - 1)},
            {"kind": "stash", "base": "f".repeat(40)},
            {"kind": "worktree_wip", "base": hash(3)},
            {"kind": "stash", "base": hash(3)},
        ]);
        let pinned = hash(1);
        let layout = json!({"coloring": "column", "pinned": [pinned], "top": top, "hung": hung});
        let (store, count) = read_store(git, query, &layout);
        assert_eq!(count, commits.len());
        assert_eq!(commits_at(store, 0, u64::MAX), commits);
        let rows = compare_rows(store, &commits, &pinned, &top, &hung);
        compare_answers(store, &commits, &rows);
        (store, commits)
    }

    /// The `graph` repo of `scripts/make-fixtures.sh`.
    #[test]
    fn a_version_of_a_real_repo_gives_what_its_commits_give() {
        let folder = TempFolder::new("graph");
        let script = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../scripts/make-fixtures.sh");
        let made = process::Command::new("/bin/bash")
            .arg(script)
            .arg(folder.0.join("fx"))
            .arg("--portable")
            .env_clear()
            .envs(hermetic_environment(&folder.0))
            .output()
            .unwrap();
        assert!(made.status.success());
        for order in ["date", "branch"] {
            let query = json!({"order": order});
            let (store, _) = compare(&git(&folder.0.join("fx/graph")), &query, 5);
            hc_release(store);
        }
    }

    /// `count` commits, numbered down to the root 1, with a merge every 7.
    fn records(count: usize) -> String {
        // The first bytes place a hash in the index, so they must differ.
        let hash = |number: usize| -> String { format!("{number:040x}").chars().rev().collect() };
        let commits = (1..=count).rev().map(|number| {
            let mut parents = Vec::new();
            parents.extend((number > 1).then(|| hash(number - 1)));
            parents.extend((number > 5 && number % 7 == 0).then(|| hash(number - 5)));
            format!(
                "{}\x1f{}\x1f{}\x1f{number}\x1fAda {}\x1fa@b\x1fEve\x1fe@b\x1fNo. {number}\x1fa\n\nb\n\0",
                hash(number),
                parents.join(" "),
                number - 1,
                number % 50,
            )
        });
        join(commits, "")
    }

    #[test]
    fn a_long_log_gives_the_same_in_every_part() {
        let folder = TempFolder::new("long");
        let file = folder.0.join("log");
        fs::write(&file, records(17_000)).unwrap();
        let (store, commits) = compare(&listing(&file), &json!({"order": "date"}), 100);
        // Across chunks, over the end, behind it, and nothing.
        for (first, count, rows) in [
            (400, 9_000, 400..9_400),
            (499, 2, 499..501),
            (16_999, u64::MAX, 16_999..17_000),
            (17_000, 5, 0..0),
            (u64::MAX, u64::MAX, 0..0),
            (3, 0, 0..0),
        ] {
            assert_eq!(commits_at(store, first, count), commits[rows]);
        }
        hc_release(store);
    }

    #[test]
    fn a_search_of_a_version_finds_what_one_of_its_commits_finds() {
        let folder = TempFolder::new("search");
        let file = folder.0.join("log");
        fs::write(&file, records(9_000)).unwrap();
        let layout = json!({"coloring": "branch"});
        let (store, count) = read_store(&listing(&file), &json!({"order": "date"}), &layout);
        let commits = commits_at(store, 0, count as u64);
        let mut texts = u32s([count as u32]);
        for commit in &commits {
            for text in [&commit.hashes[0], &commit.texts[0], &commit.texts[1]] {
                texts.extend(u32s([text.len() as u32]));
                texts.extend(text.as_bytes());
            }
        }

        let new = json!({"search.new": {"rules": "canonical"}});
        let [by_log, by_texts] = [(); 2].map(|()| json_of(&new)["handle"].as_u64().unwrap());
        let add_log = json!({"search.add_log": {"handle": by_log, "log": store}});
        let added = json!({"len": count, "truncated": false});
        assert_eq!(json_of(&add_log), added);
        let (status, reply, _) = call_core(&json!({"search.add": {"handle": by_texts}}), &texts);
        assert_eq!((status, reply), (0, added.to_string()));
        let foreign = json!({"search.add_log": {"handle": store, "log": store}});
        assert_eq!(error_of(&foreign, &[]), NO_HANDLE);
        // Each search has its own copy.
        let released = json!({"search.add_log": {"handle": by_log, "log": store}});
        hc_release(store);
        for (query, count) in [
            ("no. 8765", 1),
            ("B a", 9_000),
            (&commits[70].hashes[0][..9], 1),
        ] {
            let found = [by_log, by_texts].map(|search| {
                bytes_of(
                    &json!({"search.find": {"handle": search, "query": query}}),
                    &[],
                )
            });
            assert_eq!(found[0], found[1], "{query}");
            assert_eq!(read_i32s(&found[0]).len(), count, "{query}");
        }
        hc_release(by_log);
        hc_release(by_texts);
        assert_eq!(error_of(&released, &[]), NO_HANDLE);
    }

    // MARK: - Many commits at once

    /// The kind of an op's final event, its JSON and its bytes.
    fn ask_op(request: &Value, bytes: &[u8]) -> (i32, String, Vec<u8>) {
        let probe = Probe::default().leak();
        start_op(&request.to_string(), bytes, probe);
        let (kind, json) = probe.end();
        let events = probe.events.lock().unwrap();
        assert_eq!(events.len(), 1);
        (kind, json, events[0].bytes.clone())
    }

    fn u64s(numbers: &[u64]) -> Vec<u8> {
        numbers.iter().flat_map(|it| it.to_le_bytes()).collect()
    }

    /// `AUTHOR_NAMES`.
    fn pack_authors(authors: &[[&str; 2]]) -> Vec<u8> {
        let texts = authors.iter().flatten();
        let texts = texts.map(|text| [&u32s([text.len() as u32]), text.as_bytes()].concat());
        texts.collect::<Vec<_>>().concat()
    }

    /// Six commits and their hashes: 0, 1 and 2 are on one line, 1 and 3 on another, and both start at 4, above 5.
    fn small_store(name: &str) -> (u64, Vec<String>) {
        let folder = TempFolder::new(name);
        let file = folder.0.join("log");
        let hashes: Vec<_> = (0..6).map(|row| hash_of(&format!("small {row}"))).collect();
        let parents = [&[2][..], &[3], &[4], &[4], &[5], &[]];
        let authors = [
            "Ada\x1fa@b",
            "Zo\u{eb}\x1f",
            "Ada\x1fa@b",
            "Ada\x1fe@x",
            "\x1f",
            "Zo\u{eb}\x1f",
        ];
        let records = (0..6).map(|row| {
            let parents = join(parents[row].iter().map(|&row: &usize| &hashes[row]), " ");
            let (hash, author) = (&hashes[row], authors[row]);
            format!("{hash}\x1f{parents}\x1f1\x1f1\x1f{author}\x1f\x1f\x1f\x1f\0")
        });
        fs::write(&file, join(records, "")).unwrap();
        let layout = json!({"coloring": "branch"});
        let (store, _) = read_store(&listing(&file), &json!({"order": "date"}), &layout);
        (store, hashes)
    }

    #[test]
    fn the_authors_and_their_commits_keep_their_layout() {
        let (store, _) = small_store("authors");
        let all = ask_op(&json!({"log.authors": {"handle": store}}), &[]);
        // Four authors, so the texts start at 4 + 4 * 20.
        let expected = [
            u32s([4]),
            u32s([84, 3, 87, 3, 2]),
            u32s([90, 4, 94, 0, 2]),
            u32s([94, 3, 97, 3, 1]),
            u32s([100, 0, 100, 0, 1]),
            "Adaa@bZo\u{eb}Adae@x".into(),
        ];
        assert_eq!(all, (1, String::new(), expected.concat()));
        // Row 4, then twice row 1, and what is no row; behind a byte that is not theirs.
        let request = json!({"log.authors": {"handle": store, "candidates": {"rows": [1, 28]}}});
        let rows = [vec![9], i32s([4, 1, -1, 6, 1, i32::MAX, i32::MIN])].concat();
        let expected = [
            u32s([2]),
            u32s([44, 4, 48, 0, 1]),
            u32s([48, 0, 48, 0, 1]),
            "Zo\u{eb}".into(),
        ];
        assert_eq!(ask_op(&request, &rows).2, expected.concat());
        for (candidates, count) in [
            (json!({"first": 0}), 0),
            (json!({"first": 2}), 2),
            (json!({"first": u64::MAX}), 4),
            (json!({"rows": [0, 0]}), 0),
        ] {
            let request = json!({"log.authors": {"handle": store, "candidates": candidates}});
            let (kind, _, bytes) = ask_op(&request, &[]);
            assert_eq!((kind, u32_at(&bytes, 0)), (1, count), "{request}");
        }

        for (authors, count, word) in [
            (&[["Ada", "a@b"], ["Zo\u{eb}", ""]][..], 4, 0b10_0111),
            (&[["", ""], ["Ada", "a@B"], ["", ""]], 1, 0b01_0000),
            (&[["Zoe\u{308}", ""]], 0, 0),
            (&[], 0, 0),
        ] {
            let bytes = pack_authors(authors);
            let request = json!({"log.rows_by": {"handle": store, "authors": [0, bytes.len()]}});
            let expected = (1, format!(r#"{{"count":{count}}}"#), u64s(&[word]));
            assert_eq!(ask_op(&request, &bytes), expected, "{authors:?}");
        }
        hc_release(store);
    }

    #[test]
    fn a_catch_up_keeps_its_layout() {
        let (store, hashes) = small_store("catch-up");
        let missing = "0".repeat(40);
        // 70 tips, which need two words; the others are the root's, below the candidates, or not in the log.
        let mut tips = vec![&hashes[5]; 70];
        (tips[3], tips[4], tips[66]) = (&hashes[2], &missing, &hashes[1]);
        let mut fields =
            json!({"handle": store, "candidates": {"first": 4}, "tips": tips, "cap": 3});
        let picked =
            |total: usize, picked: usize| format!(r#"{{"total":{total},"picked":{picked}}}"#);
        let (_, json, bytes) = ask_op(&json!({"log.catch_up": fields}), &[]);
        assert_eq!(json, picked(4, 3));
        let expected = [
            u64s(&[1 << 3, 1 << 2]),
            // No branch has commit 0.
            u64s(&[0, 0]),
            u64s(&[0, 1 << 2]),
            u64s(&[1 << 3, 0]),
            i32s([0, 1, 2]),
        ];
        assert_eq!(bytes, expected.concat());

        // One of the two that reach something, and one author; the rows as a list.
        fields["checked"] = json!([66, 66, 0]);
        let authors = pack_authors(&[["Ada", "e@x"], ["Ada", "a@b"]]);
        let rows = i32s([3, 2, 0, 3, 99, -1]);
        fields["candidates"] = json!({"rows": [authors.len(), rows.len()]});
        fields["authors"] = json!([0, authors.len()]);
        let bytes = [&authors[..], &rows].concat();
        let expected = [u64s(&[1 << 3, 1 << 2]), u64s(&[0, 1 << 2]), i32s([3])];
        let expected = (1, picked(1, 1), expected.concat());
        assert_eq!(ask_op(&json!({"log.catch_up": fields}), &bytes), expected);

        // All 70 reach a candidate, so the core looks at them in two groups.
        let tips: Vec<_> = (0..70).map(|tip| &hashes[tip % 4]).collect();
        let on = |rows: &[usize], tips: Range<usize>| -> Vec<u8> {
            let bits = |word: usize| {
                let tips = tips.clone().filter(|tip| rows.contains(&(tip % 4)));
                let tips = tips.filter(|tip| tip / 64 == word);
                tips.map(|tip| 1 << (tip % 64)).sum()
            };
            u64s(&[bits(0), bits(1)])
        };
        let mut fields =
            json!({"handle": store, "candidates": {"first": 4}, "tips": tips, "cap": 4});
        let expected = [
            on(&[0, 1, 2, 3], 0..70),
            on(&[0], 0..70),
            on(&[1], 0..70),
            on(&[0, 2], 0..70),
            on(&[1, 3], 0..70),
            i32s([0, 1, 2, 3]),
        ];
        let expected = (1, picked(4, 4), expected.concat());
        assert_eq!(ask_op(&json!({"log.catch_up": fields}), &[]), expected);
        // Only one of the second group.
        fields["checked"] = json!([65]);
        let expected = [
            on(&[0, 1, 2, 3], 0..70),
            on(&[1], 65..66),
            on(&[1], 65..66),
            i32s([1, 3]),
        ];
        let expected = (1, picked(2, 2), expected.concat());
        assert_eq!(ask_op(&json!({"log.catch_up": fields}), &[]), expected);

        // Without tips, candidates or a cap there is less to say.
        for (candidates, tips, cap, total, expected) in [
            (4, &tips[..0], 9, 4, i32s([0, 1, 2, 3])),
            (0, &tips[..1], 9, 0, u64s(&[0])),
            (6, &tips[..1], 0, 6, u64s(&[1])),
        ] {
            let request = json!({"log.catch_up": {"handle": store,
                "candidates": {"first": candidates}, "tips": tips, "cap": cap}});
            let expected = (1, picked(total, total.min(cap)), expected);
            assert_eq!(ask_op(&request, &[]), expected);
        }
        hc_release(store);
    }

    /// Cancels the op after growing parts of the time it takes. It ends as ever when a cancel comes too late, but one must
    /// come in time.
    fn check_cancels(request: &Value, bytes: &[u8]) {
        let start = Instant::now();
        let expected = ask_op(request, bytes);
        let mut time = start.elapsed();
        assert_eq!(expected.0, 1, "{}", expected.1);
        let (mut cancelled, mut step) = (0, 0);
        while step < 8 || cancelled == 0 {
            assert!(step < 2000, "no cancel came in time");
            let probe = Probe::default().leak();
            let start = Instant::now();
            let op = start_op(&request.to_string(), bytes, probe);
            let tenths = step % 8 + 1;
            thread::sleep(time * tenths / 10);
            hc_cancel(op);
            let (kind, json) = probe.end();
            if kind == 2 {
                assert_eq!(json, CANCELLED);
                // An early one can come before the op has started to answer.
                cancelled += u32::from(tenths > 3);
            } else {
                let bytes = probe.events.lock().unwrap()[0].bytes.clone();
                assert!((kind, json, bytes) == expected, "another answer");
                // The first one can have been slow.
                time = time.min(start.elapsed());
            }
            step += 1;
        }
    }

    #[test]
    fn a_cancel_ends_a_question_that_is_being_answered() {
        let folder = TempFolder::new("question-cancels");
        let file = folder.0.join("log");
        fs::write(&file, records(100_000)).unwrap();
        let layout = json!({"coloring": "branch"});
        let (store, _) = read_store(&listing(&file), &json!({"order": "date"}), &layout);
        check_cancels(&json!({"log.authors": {"handle": store}}), &[]);
        let authors = pack_authors(&[["Ada 7", "a@b"], ["Ada 9", "a@b"]]);
        let span = json!([0, authors.len()]);
        check_cancels(
            &json!({"log.rows_by": {"handle": store, "authors": span}}),
            &authors,
        );
        let tips = (0..200).map(|tip| commits_at(store, tip * 500, 1)[0].hashes[0].clone());
        let tips: Vec<_> = tips.collect();
        let request = json!({"log.catch_up": {"handle": store, "candidates": {"first": 100_000},
            "tips": tips, "authors": span, "cap": 400}});
        check_cancels(&request, &authors);
        hc_release(store);
    }

    #[test]
    fn many_rows_and_hashes_are_looked_up_at_once() {
        let folder = TempFolder::new("lookups");
        let file = folder.0.join("log");
        fs::write(&file, records(9_000)).unwrap();
        let layout = json!({"coloring": "branch"});
        let (store, count) = read_store(&listing(&file), &json!({"order": "date"}), &layout);
        let commits = commits_at(store, 0, count as u64);
        let raw = |rows: &[usize]| -> Vec<u8> {
            let hashes = rows.iter().map(|&row| commits[row].hashes[0].as_bytes());
            let digits = hashes.flat_map(|hash| hash.as_chunks::<2>().0);
            let bytes = digits.map(|it| u8::from_str_radix(str::from_utf8(it).unwrap(), 16));
            bytes.collect::<Result<_, _>>().unwrap()
        };
        let all: Vec<_> = (0..count).collect();
        let twenty = r#"{"hash_len":20}"#.to_owned();
        // Across chunks, over the end, behind it, and nothing.
        for (first, length, rows) in [
            (0, count as u64, 0..count),
            (499, 2, 499..501),
            (8_999, u64::MAX, 8_999..9_000),
            (u64::MAX, u64::MAX, 0..0),
            (3, 0, 0..0),
        ] {
            let range = json!({"first": first, "count": length});
            let request = json!({"log.hashes_at": {"handle": store, "range": range}});
            let expected = (0, twenty.clone(), raw(&all[rows]));
            assert_eq!(call_core(&request, &[]), expected, "{range}");
        }
        let request = json!({"log.hashes_at": {"handle": store}});
        let rows = [8_999, 0, 499, 500, 500];
        let bytes = i32s(rows.map(|row| row as i32));
        assert_eq!(call_core(&request, &bytes), (0, twenty, raw(&rows)));
        for wrong in [&[-1][..], &[9_000], &[1, i32::MIN], &[i32::MAX]] {
            let bytes = i32s(wrong.iter().copied());
            assert_eq!(error_of(&request, &bytes), invalid("bytes"), "{wrong:?}");
        }
        assert_eq!(error_of(&request, &[0; 5]), invalid("bytes"));

        let find_all =
            |length: usize| json!({"log.find_all": {"handle": store, "hash_len": length}});
        let every = bytes_of(&find_all(20), &raw(&all));
        assert_eq!(every, i32s(0..count as i32));
        let some = [&raw(&rows)[..], &[7; 20], &raw(&[1])].concat();
        let found = [8_999, 0, 499, 500, 500, -1, 1];
        assert_eq!(bytes_of(&find_all(20), &some), i32s(found));
        // A SHA-256 repository's hashes are not in this one.
        assert_eq!(bytes_of(&find_all(32), &[0; 64]), i32s([-1, -1]));
        assert!(bytes_of(&find_all(20), &[]).is_empty());
        assert_eq!(error_of(&find_all(20), &[0; 39]), invalid("bytes"));
        for length in [0, 19, 40, usize::MAX] {
            assert_eq!(error_of(&find_all(length), &[]), invalid("hash_len"));
        }
        hc_release(store);
    }

    /// Damaged bytes, spans and fields of the ops above.
    #[test]
    fn a_wrong_question_is_an_error() {
        let (store, hashes) = small_store("wrong-questions");
        let pair = pack_authors(&[["Ada", "a@b"]]);
        let not_utf8 = [u32s([1]), vec![0xFF], u32s([0])].concat();
        let too_long = [u32s([u32::MAX]), vec![0; 8]].concat();
        let odd = i32s([1, 2]);
        let huge = json!([u64::MAX, u64::MAX]);
        let ask = |name: &str, fields: Value, bytes: &[u8]| {
            let mut all = json!({"handle": store});
            if name == "log.catch_up" {
                all = json!({"handle": store, "candidates": {"first": 1}, "tips": [], "cap": 1});
            }
            for (field, value) in fields.as_object().unwrap() {
                all[field] = value.clone();
            }
            let (kind, json, bytes) = ask_op(&json!({ name: all }), bytes);
            assert_eq!((kind, bytes.len()), (2, 0), "{name} {fields}");
            json
        };
        for name in ["log.authors", "log.catch_up"] {
            for span in [json!([0, 7]), json!([0, 9]), json!([9, 0]), huge.clone()] {
                let fields = json!({"candidates": {"rows": span}});
                assert_eq!(ask(name, fields, &odd), invalid("bytes"), "{name} {span}");
            }
        }
        for name in ["log.rows_by", "log.catch_up"] {
            for bytes in [
                &not_utf8,
                &too_long,
                &pair[..5].to_vec(),
                &pair[..7].to_vec(),
            ] {
                let fields = json!({"authors": [0, bytes.len()]});
                assert_eq!(ask(name, fields, bytes), invalid("bytes"), "{name}");
            }
            let fields = json!({"authors": huge});
            assert_eq!(ask(name, fields, &pair), invalid("bytes"));
        }
        for tip in ["", "abc", &hashes[0].to_uppercase(), &hashes[0][1..]] {
            let fields = json!({"tips": [hashes[0], tip]});
            assert_eq!(ask("log.catch_up", fields, &[]), invalid("tips"), "{tip}");
        }
        for checked in [1, usize::MAX] {
            let fields = json!({"tips": [hashes[0]], "checked": [checked]});
            assert_eq!(ask("log.catch_up", fields, &[]), invalid("checked"));
        }
        for (name, fields) in [
            ("log.authors", json!({"candidates": {"first": -1}})),
            ("log.authors", json!({"candidates": {"last": 1}})),
            (
                "log.authors",
                json!({"candidates": {"first": 1, "rows": [0, 0]}}),
            ),
            ("log.authors", json!({"tips": []})),
            ("log.rows_by", json!({})),
            ("log.catch_up", json!({"candidates": null})),
            ("log.catch_up", json!({"checked": [-1]})),
            ("log.catch_up", json!({"cap": -1})),
            ("log.catch_up", json!({"tips": [null]})),
        ] {
            let error = ask(name, fields, &[]);
            assert!(error.starts_with(r#"{"kind":"invalid_message""#), "{error}");
        }

        let with = |handle: u64| {
            let catch_up =
                json!({"handle": handle, "candidates": {"first": 1}, "tips": [], "cap": 1});
            let ops = [
                json!({"log.authors": {"handle": handle}}),
                json!({"log.rows_by": {"handle": handle, "authors": [0, 0]}}),
                json!({"log.catch_up": catch_up}),
                json!({"search.add_log": {"handle": handle, "log": store}}),
            ];
            let calls = [
                json!({"log.hashes_at": {"handle": handle}}),
                json!({"log.find_all": {"handle": handle, "hash_len": 20}}),
            ];
            (ops, calls)
        };
        let graph = new_graph("branch", &[]);
        for handle in [graph, store] {
            if handle == store {
                hc_release(store);
            }
            let (ops, calls) = with(handle);
            for request in ops {
                let expected = (2, NO_HANDLE.to_owned(), Vec::new());
                assert_eq!(ask_op(&request, &[]), expected, "{request}");
            }
            for request in calls {
                assert_eq!(error_of(&request, &[]), NO_HANDLE, "{request}");
            }
        }
        hc_release(graph);
    }

    /// The op finds what the call does. A cancelled one adds all commits or none; one must be cancelled in time.
    #[test]
    fn a_log_is_added_to_a_search_by_an_op() {
        let folder = TempFolder::new("search-op");
        let file = folder.0.join("log");
        fs::write(&file, records(9_000)).unwrap();
        let layout = json!({"coloring": "branch"});
        let (store, _) = read_store(&listing(&file), &json!({"order": "date"}), &layout);
        for (limit, len, truncated) in [(None, 9_000, false), (Some(1000), 76, true)] {
            let new = json!({"search.new": {"rules": "canonical", "limit": limit}});
            let [by_op, by_call] = [(); 2].map(|()| json_of(&new)["handle"].as_u64().unwrap());
            let add = |search: u64| json!({"search.add_log": {"handle": search, "log": store}});
            let (kind, json, bytes) = ask_op(&add(by_op), &[]);
            assert_eq!((kind, bytes.len()), (1, 0));
            let (status, reply, _) = call_core(&add(by_call), &[]);
            assert_eq!((status, &reply), (0, &json));
            let added = format!(r#"{{"len":{len},"truncated":{truncated}}}"#);
            assert_eq!(json, added);
            let found = [by_op, by_call].map(|search| {
                let find = json!({"search.find": {"handle": search, "query": "no. 89"}});
                bytes_of(&find, &[])
            });
            assert_eq!(found[0], found[1]);
            hc_release(by_op);
            hc_release(by_call);
        }

        let (mut cancelled, mut step) = (0, 0);
        while step < 20 || cancelled == 0 {
            assert!(step < 2000, "no cancel came in time");
            let new = json!({"search.new": {"rules": "canonical"}});
            let search = json_of(&new)["handle"].as_u64().unwrap();
            let probe = Probe::default().leak();
            let request = json!({"search.add_log": {"handle": search, "log": store}});
            let op = start_op(&request.to_string(), &[], probe);
            thread::sleep(Duration::from_micros(step % 20 * 100));
            hc_cancel(op);
            let find = json!({"search.find": {"handle": search, "query": "b"}});
            let found = match probe.end() {
                (1, json) => {
                    assert_eq!(json, r#"{"len":9000,"truncated":false}"#);
                    9_000
                }
                end => {
                    assert_eq!(end, (2, CANCELLED.into()));
                    // One at once comes before the op runs.
                    cancelled += usize::from(step % 20 != 0);
                    0
                }
            };
            assert_eq!(bytes_of(&find, &[]).len(), found * 4);
            hc_release(search);
            step += 1;
        }
        hc_release(store);
    }

    /// The bytes themselves, as Swift and C# read them.
    #[test]
    fn the_commits_keep_their_layout() {
        let folder = TempFolder::new("layout");
        let file = folder.0.join("log");
        let (a, b, c) = ("a".repeat(40), "b".repeat(40), "c".repeat(40));
        let first =
            format!("{a}\x1f{b} {c}\x1f-1\x1f2\x1fAda\x1fa@b\x1fAda\x1fe@b\x1fS\u{e9}\x1fbody\n");
        fs::write(&file, format!("{first}\0{b}\x1f\x1f3\x1f4\x1fAda\0")).unwrap();
        let request = json!({"log.commits":
            {"git": listing(&file), "query": {"order": "date"}, "first_rows": 500}});
        let probe = run(&request);
        assert_eq!(probe.end(), (1, r#"{"total":2}"#.into()));
        let events = probe.events.lock().unwrap();
        assert_eq!(events.len(), 2);
        assert_eq!(events[0].json, r#"{"commits":2}"#);
        // 2 commits and 4 names, so the texts start at 16 + 2 * 64 + 4 * 8 = 176.
        let expected = [
            u32s([2, 4, 40, 0]),
            i64s(&[-1, 2]),
            // Hash, parents, subject, body; author name and email, committer name and email.
            u32s([176, 40, 216, 2, 296, 3, 299, 4]),
            u32s([0, 1, 0, 2]),
            i64s(&[3, 4]),
            u32s([303, 40, 343, 0, 343, 0, 343, 0]),
            u32s([0, 3, 3, 3]),
            u32s([343, 3, 346, 3, 349, 3, 352, 0]),
            format!("{a}{b}{c}S\u{e9}body{b}Adaa@be@b").into(),
        ];
        assert_eq!(events[0].bytes, expected.concat());
    }

    /// What git wrote before it was stopped is dropped. The runner does that: the check of `Batches::send` only comes into
    /// play when a cancel meets a batch that is being made, which no test can time.
    #[test]
    fn no_commits_come_after_a_cancel() {
        let folder = TempFolder::new("cancelled");
        let file = folder.0.join("log");
        // More than git's pipe holds, so git still runs while the host has the first batch.
        let commit = |number| format!("{number:040x}\x1f\x1f1\x1f1\x1f\x1f\x1f\x1f\x1f\x1f\0");
        fs::write(&file, join((0..50_000).map(commit), "")).unwrap();
        let probe = Probe {
            on_item: Some(|op| {
                thread::sleep(Duration::from_millis(200));
                hc_cancel(op);
            }),
            ..Probe::default()
        };
        let probe = probe.leak();
        let request = json!({"log.commits": {"git": listing(&file), "query": {"order": "date"},
            "first_rows": 1}});
        start_op(&request.to_string(), &[], probe);
        assert_eq!(probe.end(), (2, CANCELLED.into()));
        assert_eq!(batches(probe).1, [1]);
    }

    /// The core has its own use for it.
    #[test]
    fn stdin_is_refused() {
        let mut git = fake_git("exit 0");
        git["stdin"] = json!([0, 0]);
        let query = json!({"order": "date"});
        for request in [
            json!({"log.commits": {"git": git, "query": query, "first_rows": 1}}),
            json!({"log.new_commits": {"git": git, "query": query, "tips": []}}),
            json!({"log.reload": {"handle": 0, "git": git, "query": query}}),
        ] {
            assert_eq!(run(&request).end(), (2, invalid("stdin")), "{request}");
        }
    }

    // MARK: - The host's part

    #[test]
    fn a_read_waits_for_the_hosts_layout() {
        set_host();
        let folder = TempFolder::new("late");
        let file = folder.0.join("log");
        fs::write(&file, records(3)).unwrap();
        let request = json!({"log.read": {"git": listing(&file), "query": {"order": "date"}}});
        // Starts a read whose layout request the host leaves open.
        let start = || {
            let (sender, requests) = channel();
            let sender = Mutex::new(sender);
            let probe = Probe {
                on_request: Some(Box::new(move |request, _, json| {
                    assert_eq!(json, LAYOUT_REQUEST);
                    sender.lock().unwrap().send(request).unwrap();
                })),
                ..Probe::default()
            };
            let probe = probe.leak();
            let op = start_op(&request.to_string(), &[], probe);
            let layout = requests.recv_timeout(Duration::from_secs(30)).unwrap();
            // Time for git to end.
            thread::sleep(Duration::from_millis(100));
            assert!(probe.events.lock().unwrap().is_empty());
            (op, probe, layout)
        };

        let (_, probe, layout) = start();
        reply(layout, 0, r#"{"coloring":"branch"}"#);
        let versions = versions(probe);
        let handle = versions[0]["handle"].as_u64().unwrap();
        let version = json!({"handle": handle, "count": 3, "lanes": 1, "complete": true});
        assert_eq!(versions, [version]);
        let (_, json) = probe.end();
        let times: Value = serde_json::from_str(&json).unwrap();
        assert!(times["total_us"].is_u64() && times["first_page_us"].is_null());
        hc_release(handle);

        let failure = r#"{"kind":"status_failed","fields":{"code":3}}"#;
        let (_, probe, layout) = start();
        reply(layout, 1, failure);
        assert_eq!(probe.end(), (2, failure.into()));
        let (_, probe, layout) = start();
        reply(layout, 0, r#"{"coloring":"red"}"#);
        let (kind, json) = probe.end();
        assert_eq!(kind, 2);
        assert!(json.starts_with(r#"{"kind":"invalid_message""#), "{json}");
        let (_, probe, layout) = start();
        reply(layout, 0, r#"{"coloring":"branch","max_lanes":0}"#);
        let error = r#"{"kind":"graph_too_wide","fields":{"lanes":1}}"#;
        assert_eq!(probe.end(), (2, error.into()));

        let (op, probe, layout) = start();
        hc_cancel(op);
        assert_eq!(probe.end(), (2, CANCELLED.into()));
        reply(layout, 0, r#"{"coloring":"branch"}"#);
        assert_one_final_event(&[(op, probe)]);
    }

    // MARK: - New commits

    struct Repo(PathBuf);

    impl Repo {
        fn run(&self, args: &[&str]) -> String {
            let output = process::Command::new("/usr/bin/git")
                .args(args)
                .current_dir(&self.0)
                .env_clear()
                .envs(hermetic_environment(&self.0))
                .output()
                .unwrap();
            assert!(output.status.success(), "{args:?}");
            String::from_utf8(output.stdout).unwrap().trim_end().into()
        }

        /// The hash of a new commit on HEAD.
        fn commit(&self, subject: &str) -> String {
            let name = ["-c", "user.name=Ada", "-c", "user.email=a@b"];
            let commit = ["commit", "-q", "--allow-empty", "-m", subject];
            self.run(&[&name[..], &commit].concat());
            self.run(&["rev-parse", "HEAD"])
        }
    }

    /// The verbs of the gits whose ends an op reported, as its last items.
    fn verbs(probe: &Probe) -> Vec<String> {
        let items = items(probe).into_iter();
        let verbs = items.skip_while(|item| item["finished"].is_null());
        verbs
            .map(|item| text(&item["finished"], "verb").to_owned())
            .collect()
    }

    #[test]
    fn only_what_is_new_is_read_when_that_is_proven() {
        let folder = TempFolder::new("reload");
        let repo = Repo(folder.0.join("repo"));
        fs::create_dir(&repo.0).unwrap();
        repo.run(&["init", "-q", "-b", "main"]);
        let old = ["one", "two"].map(|subject| repo.commit(subject));
        let query = json!({"order": "branch"});
        let layout = json!({"coloring": "branch"});
        let mut git = git(&repo.0);
        let (store, count) = read_store(&git, &query, &layout);
        assert_eq!(count, 2);

        git["report_start"] = true.into();
        git["report_finish"] = true.into();
        let start = |request: &Value| {
            let probe = Probe::laying_out(&layout).leak();
            start_op(&request.to_string(), &[], probe);
            let (kind, json) = probe.end();
            assert_eq!(kind, 1, "{json}");
            (probe, serde_json::from_str::<Value>(&json).unwrap())
        };
        let read_new =
            || start(&json!({"log.new_commits": {"git": git, "query": query, "tips": [old[1]]}}));
        let reload =
            || start(&json!({"log.reload": {"handle": store, "git": git, "query": query}}));
        let proven = ["for-each-ref", "rev-list", "log"];

        // Nothing is new.
        let (probe, done) = read_new();
        assert_eq!(
            (batches(probe).1, done),
            (vec![], json!({"complete": true}))
        );
        let (_, mut same) = reload();
        let same = same["version"].take();
        assert_eq!(
            (&same["count"], &same["complete"]),
            (&json!(2), &json!(true))
        );
        hc_release(same["handle"].as_u64().unwrap());

        let new = repo.commit("three");
        let (probe, done) = read_new();
        assert_eq!(
            (verbs(probe), done),
            (proven.map(Into::into).into(), json!({"complete": true}))
        );
        let (commits, sizes) = batches(probe);
        assert_eq!(sizes, [1]);
        assert_eq!(commits[0].hashes, [new.as_str(), old[1].as_str()]);
        assert_eq!(commits[0].texts, ["three", "", "Ada", "a@b", "Ada", "a@b"]);
        let (probe, mut next) = reload();
        assert_eq!(verbs(probe), proven);
        let next = next["version"].take();
        assert_eq!(next["count"], 3);
        let next = next["handle"].as_u64().unwrap();
        assert_eq!(commits_at(next, 0, 1), commits);
        assert_eq!(commits_at(next, 1, 2), commits_at(store, 0, 2));
        // Count, lanes, complete.
        let window = Window::new(&read_rows(next, 0, 9).unwrap());
        assert_eq!([8, 16, 20].map(|at| window.u32(at)), [3, 1, 1]);

        let hung = json!({"coloring": "branch", "hung": [{"kind": "stash", "base": old[0]}]});
        let request = json!({"log.lay_out": {"handle": next, "layout": hung}});
        let (_, laid_out) = start(&request);
        let laid_out = &laid_out["version"];
        assert_eq!(
            (&laid_out["count"], &laid_out["lanes"]),
            (&json!(3), &json!(2))
        );
        hc_release(laid_out["handle"].as_u64().unwrap());
        hc_release(next);

        // An old commit is gone, so nothing is proven.
        repo.run(&["reset", "-q", "--hard", &old[0]]);
        let (probe, done) = read_new();
        assert_eq!(
            (verbs(probe), done),
            (
                proven[..2].iter().map(|verb| (*verb).into()).collect(),
                json!({"complete": false})
            )
        );
        assert_eq!(reload().1, json!({"version": null}));

        hc_release(store);
        for request in [
            json!({"log.reload": {"handle": store, "git": git, "query": query}}),
            json!({"log.lay_out": {"handle": store, "layout": layout}}),
        ] {
            assert_eq!(run(&request).end(), (2, NO_HANDLE.into()));
        }
    }

    // MARK: - Benchmarks

    /// `HISTQ_BIG_FIXTURE=<repo> cargo test --release -p histq-ffi --test log -- --ignored --nocapture <name>`, one name
    /// at a time: the peak memory is that of the process.
    fn big_fixture() -> Value {
        let repo = env::var_os("HISTQ_BIG_FIXTURE").expect("HISTQ_BIG_FIXTURE names a repository");
        git(Path::new(&repo))
    }

    fn peak_memory_mb() -> i64 {
        // SAFETY: an all-zero rusage is valid, and it is valid for the call.
        let usage = unsafe {
            let mut usage: libc::rusage = std::mem::zeroed();
            libc::getrusage(libc::RUSAGE_SELF, &raw mut usage);
            usage
        };
        // Bytes on macOS, kilobytes elsewhere.
        let unit = if cfg!(target_os = "macos") { 1 } else { 1024 };
        (usage.ru_maxrss * unit) >> 20
    }

    /// Reads the log's batches with a host that keeps nothing of them but what `keep` takes, and gives its time.
    fn read_batches(keep: impl FnMut(&[u8]) + Send) -> Duration {
        type Keep<'a> = Box<dyn FnMut(&[u8]) + Send + 'a>;
        struct Host<'a> {
            keep: Mutex<Keep<'a>>,
            end: Mutex<std::sync::mpsc::Sender<i32>>,
        }
        unsafe extern "C" fn on_event(
            context: *mut c_void,
            _: u64,
            kind: i32,
            message: *const HcMessage,
        ) {
            // SAFETY: the context outlives the op, whose end is waited for, and the message is valid.
            let (host, message) = unsafe { (&*context.cast::<Host>(), &*message) };
            if kind == 0 {
                // SAFETY: as above; a batch has bytes.
                let bytes = unsafe { std::slice::from_raw_parts(message.bytes, message.bytes_len) };
                host.keep.lock().unwrap()(bytes);
            } else {
                host.end.lock().unwrap().send(kind).unwrap();
            }
        }
        let (end, ended) = channel();
        let host = Host {
            keep: Mutex::new(Box::new(keep)),
            end: Mutex::new(end),
        };
        let query = json!({"order": "date"});
        let request =
            json!({"log.commits": {"git": big_fixture(), "query": query, "first_rows": 500}});
        let request = request.to_string();
        let request = view(&request, &[]);
        let start = Instant::now();
        // SAFETY: a valid message, and a context that lives until the final event has come.
        let op = unsafe {
            let context = (&raw const host).cast_mut().cast();
            hc_start(&raw const request, Some(on_event), context)
        };
        assert_ne!(op, 0);
        assert_eq!(ended.recv().unwrap(), 1);
        let time = start.elapsed();
        // The callback may still be returning.
        drop(host.end.lock().unwrap());
        time
    }

    #[test]
    #[ignore = "a benchmark: needs HISTQ_BIG_FIXTURE and a release build"]
    fn commits_benchmark() {
        let (mut commits, mut bytes) = (0, 0);
        let time = read_batches(|batch| {
            commits += u32_at(batch, 0);
            bytes += batch.len();
        });
        println!(
            "log.commits: {commits} commits, {} MB in {time:.0?}, peak memory {} MB",
            bytes >> 20,
            peak_memory_mb()
        );
    }

    fn timed<T>(name: &str, run: impl FnOnce() -> T) -> T {
        let start = Instant::now();
        let result = run();
        println!("{name}: {:.1?}", start.elapsed());
        result
    }

    /// Of a call whose JSON says something, too.
    fn reply_bytes(request: &Value, bytes: &[u8]) -> Vec<u8> {
        let (status, _, bytes) = call_core(request, bytes);
        assert_eq!(status, 0);
        bytes
    }

    #[test]
    #[ignore = "a benchmark: needs HISTQ_BIG_FIXTURE and a release build"]
    fn graph_benchmark() {
        let (mut pages, mut commits) = (Vec::new(), Vec::new());
        read_batches(|batch| {
            let batch: Vec<_> = read_batch(batch).into_iter().map(|it| it.hashes).collect();
            pages.push(pack_ids(&batch));
            commits.extend(batch);
        });
        let graph = new_graph("branch", &[]);
        let request = json!({"graph.append": {"handle": graph}});
        let mut lanes = Vec::new();
        let mut time = Duration::ZERO;
        for page in &pages {
            let start = Instant::now();
            let rows = bytes_of(&request, page);
            time += start.elapsed();
            lanes.extend((0..u32_at(&rows, 0) as usize).map(|row| u32_at(&rows, 16 + row * 32)));
        }
        println!("graph.append: {} commits in {time:.1?}", lanes.len());

        let names = commits
            .iter()
            .map(|commit| commit.iter().map(String::as_str).collect());
        let names: Vec<Vec<_>> = names.collect();
        let index = index(&names, false);
        let history = pack_history(&names, &index);
        let (store, count) = read_store(
            &big_fixture(),
            &json!({"order": "date"}),
            &json!({"coloring": "branch"}),
        );
        assert_eq!(count, names.len());
        let head = names[0][0];
        let branches = json!({"head": "a", "locals": ["a"], "remotes": [], "rules": "canonical"});
        for (name, fields) in [
            ("graph.claims", branches),
            ("graph.worktree_masks", json!({})),
            ("graph.head_reach", json!({})),
        ] {
            let bytes = [&history[..], &i32s([0])].concat();
            let request = json!({ name: fields });
            let expected = timed(&format!("{name} from positions"), || {
                call_core(&request, &bytes)
            });
            let mut fields = fields;
            (fields["handle"], fields["tips"]) = (store.into(), json!([head]));
            let request = json!({ name: fields });
            let reply = timed(&format!("{name} from a version"), || {
                call_core(&request, &[])
            });
            assert!(reply == expected);
        }
        for at in [0, count / 2] {
            let request = json!({"graph.lane_line": {"handle": store, "at": at}});
            let line = timed("graph.lane_line from a version", || bytes_of(&request, &[]));
            println!("  through commit {at}: {} commits", line.len() / 4);
        }
        let request = json!({"graph.first_parents": {"handle": store, "head": head}});
        let line = json_of(&request)["line"].as_u64().unwrap();
        let request = json!({"graph.places": {"line": line, "to_merge": false}});
        for name in ["graph.places, first", "graph.places, again"] {
            timed(name, || bytes_of(&request, &i32s([count as i32 - 1])));
        }
        let request = json!({"log.commits_at": {"handle": store, "first": count / 2, "count": 60}});
        timed("log.commits_at, 60 rows", || bytes_of(&request, &[]));
        timed("hc_log_rows, 60 rows", || {
            read_rows(store, count as u64 / 2, 60).unwrap()
        });

        let range = json!({"first": 0, "count": count});
        let request = json!({"log.hashes_at": {"handle": store, "range": range}});
        let hashes = timed("log.hashes_at, all in a range", || {
            reply_bytes(&request, &[])
        });
        let rows = i32s(0..count as i32);
        let request = json!({"log.hashes_at": {"handle": store}});
        let listed = timed("log.hashes_at, all in a list", || {
            reply_bytes(&request, &rows)
        });
        assert!(listed == hashes);
        let request = json!({"log.find_all": {"handle": store, "hash_len": 20}});
        let found = timed("log.find_all, all", || bytes_of(&request, &hashes));
        assert!(found == rows);

        let candidates = json!({"first": count});
        let tips = vec![head; 100];
        let catch_up = json!({"handle": store, "candidates": candidates, "tips": tips, "cap": 400});
        let search = json_of(&json!({"search.new": {"rules": "canonical"}}));
        for request in [
            json!({"log.authors": {"handle": store}}),
            json!({"log.catch_up": catch_up}),
            json!({"search.add_log": {"handle": search["handle"], "log": store}}),
        ] {
            let name = request.as_object().unwrap().keys().next().unwrap().clone();
            assert_eq!(timed(&name, || ask_op(&request, &[])).0, 1);
        }
    }
}
