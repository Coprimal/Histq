//! The parser, the quoting and the patches against what both apps gave before (`fixtures/diff.json`).

use std::collections::HashSet;

use histq_core::diff::parse::{parse, parse_hunks};
use histq_core::diff::patch::{Action, BuildError, build};
use histq_core::diff::quoting::{patch_name, quoted};
use histq_core::diff::{Change, FileDiff, Hunk, LineKind};
use serde_json::{Value, json};

/// The fixture has a character for each byte.
fn bytes(text: &Value) -> Vec<u8> {
    let bytes = text.as_str().unwrap().chars().map(u8::try_from);
    bytes.collect::<Result<_, _>>().unwrap()
}

fn latin(bytes: &[u8]) -> String {
    bytes.iter().copied().map(char::from).collect()
}

fn hunk_json(hunk: &Hunk<'_>) -> Value {
    let lines = hunk.lines.iter().map(|line| {
        let kind = match line.kind {
            LineKind::Context => " ",
            LineKind::Added => "+",
            LineKind::Removed => "-",
        };
        let markers = (!line.markers.is_empty()).then(|| latin(line.markers));
        let content = latin(line.content);
        json!([
            kind,
            content,
            line.old_line,
            line.new_line,
            line.no_newline,
            markers
        ])
    });
    json!({
        "range": [hunk.old.start, hunk.old.count, hunk.new.start, hunk.new.count],
        "section": String::from_utf8_lossy(hunk.section),
        "lines": lines.collect::<Vec<_>>(),
    })
}

fn file_json(file: &FileDiff<'_>) -> Value {
    let change = match file.change {
        Change::Added => "added",
        Change::Deleted => "deleted",
        Change::Modified => "modified",
        Change::Renamed => "renamed",
        Change::Copied => "copied",
    };
    let header = file.header.strip_suffix(b"\n").unwrap_or(file.header);
    let header = header.split(|&byte| byte == b'\n').map(latin);
    json!({
        "change": change,
        "old_path": file.old_path.as_deref().map(latin),
        "new_path": file.new_path.as_deref().map(latin),
        "old_mode": file.old_mode.map(String::from_utf8_lossy),
        "new_mode": file.new_mode.map(String::from_utf8_lossy),
        "similarity": file.similarity,
        "binary": file.is_binary,
        "combined": file.is_combined,
        "ignores_whitespace": file.ignores_whitespace,
        "header": header.collect::<Vec<_>>(),
        "hunks": file.hunks.iter().map(hunk_json).collect::<Vec<_>>(),
    })
}

fn patch_json(file: &FileDiff<'_>, action: &Value, selected: &Value) -> Value {
    let action: Action = serde_json::from_value(action.clone()).unwrap();
    let selected: HashSet<(u32, u32)> = serde_json::from_value(selected.clone()).unwrap();
    let error = match build(file, &selected, action) {
        Ok(patch) => return latin(&patch).into(),
        Err(error) => error,
    };
    json!({"error": match error {
        BuildError::WhitespaceFiltered => "whitespaceFiltered",
        BuildError::CombinedDiff => "combinedDiff",
        BuildError::BinaryFile => "binaryFile",
        BuildError::HunkOutOfRange => "hunkOutOfRange",
        BuildError::EmptySelection => "emptySelection",
    }})
}

#[test]
fn the_golden_cases_are_unchanged() {
    let mut golden: Value = serde_json::from_str(include_str!("fixtures/diff.json")).unwrap();
    let (mut cases, mut patches) = (0, 0);
    for case in golden["cases"].as_array_mut().unwrap() {
        let kind = case["kind"].as_str().unwrap();
        let name = format!("{kind}: {}", case["name"]);
        let input = bytes(&case["input"]);
        let output = match kind {
            "hunks" => parse_hunks(&input).iter().map(hunk_json).collect(),
            "quote" => latin(&quoted(&input, b"a/")).into(),
            "patch_name" => patch_name(&input, b"a/").as_deref().map(latin).into(),
            "parse" => {
                let ignores_whitespace = case["ignores_whitespace"] == true;
                let files = parse(&input, ignores_whitespace);
                let read = files.iter().map(|file| {
                    let mut json = file_json(file);
                    json["patches"] = Value::Null;
                    json
                });
                let read: Value = read.collect();
                // Where the apps differ, C# counts.
                let expected = if case["output"].is_null() {
                    "csharp"
                } else {
                    "output"
                };
                for (file, expected) in files.iter().zip(case[expected].as_array_mut().unwrap()) {
                    let expected = expected["patches"].take();
                    for patch in expected.as_array().into_iter().flatten() {
                        let built = patch_json(file, &patch[0], &patch[1]);
                        assert_eq!(built, patch[2], "{name}, {} {}", patch[0], patch[1]);
                        patches += 1;
                    }
                }
                for file in case[expected].as_array_mut().unwrap() {
                    file["patches"] = Value::Null;
                }
                read
            }
            _ => panic!("{name}"),
        };
        let expected = case.get("output").unwrap_or(&case["csharp"]);
        assert_eq!(output, *expected, "{name}");
        cases += 1;
    }
    assert_eq!((cases, patches), (158, 2728));
}
