//! The regions of a merge as they are packed, and the versions of a file in conflict, read with a real git.

mod host;

use std::path::Path;

use serde_json::{Value, json};

use host::{Probe, TempFolder, call_core, git, git_with, ready, start_op};

#[test]
fn regions_are_packed() {
    let regions = |base: usize, a: usize, bytes: &[u8]| {
        let request = json!({"merge.regions": {"base": base, "a": a}});
        let (status, json, bytes) = call_core(&request, bytes);
        let (numbers, rest) = bytes.as_chunks();
        assert!(rest.is_empty());
        let numbers = numbers.iter().map(|&number| u32::from_le_bytes(number));
        (status, json, numbers.collect::<Vec<_>>())
    };
    let expected = [
        [0, 0, 1, 0, 1, 0, 1],
        [4, 1, 2, 1, 3, 1, 1],
        [0, 2, 3, 3, 4, 1, 2],
    ];
    let packed = regions(6, 8, b"1\n2\n3\n1\na\nb\n3\n1\n3\n");
    assert_eq!(packed, (0, String::new(), expected.concat()));
    assert_eq!(regions(0, 0, b""), (0, String::new(), Vec::new()));
    let invalid = |field: &str| {
        let error = format!(r#"{{"kind":"invalid_message","fields":{{"field":"{field}"}}}}"#);
        (1, error, Vec::new())
    };
    assert_eq!(regions(3, 0, b"1\n"), invalid("base"));
    assert_eq!(regions(1, 2, b"1\n"), invalid("a"));
}

/// The final event: its kind, its JSON and its bytes.
fn source(git: &Value, path: &str, size_limit: Option<i64>) -> (i32, Value, String) {
    let request =
        json!({"merge.source": {"git": git, "path": path, "size_limit": size_limit}}).to_string();
    let probe = Probe::default().leak();
    start_op(&request, b"", probe);
    let (kind, json) = probe.end();
    let event = probe.events.lock().unwrap().pop().unwrap();
    let bytes = String::from_utf8(event.bytes).unwrap();
    (kind, serde_json::from_str(&json).unwrap(), bytes)
}

/// Puts the versions into the index: the base, side A and side B.
fn conflict(repo: &Path, path: &str, versions: [Option<&str>; 3]) {
    for (version, stage) in versions.into_iter().zip(1..) {
        if let Some(text) = version {
            let object = git_with(repo, &["hash-object", "-w", "--stdin"], text);
            let entry = format!("100644 {object} {stage}\t{path}\n");
            git_with(repo, &["update-index", "--index-info"], &entry);
        }
    }
}

#[test]
fn the_versions_of_a_conflict_are_read() {
    let folder = TempFolder::new("merge");
    let repo = &folder.0;
    git(repo, &["init", "-q", "-b", "main"]);
    conflict(repo, "é/text", [Some("one"), Some(""), Some("three")]);
    conflict(repo, "added", [None, Some("a"), Some("bb")]);
    conflict(repo, "deleted", [Some("one"), None, Some("b")]);
    conflict(repo, "binary", [Some("a\0"), Some("b"), Some("c")]);
    conflict(repo, "gone[1]", [Some("a\0"), None, None]);
    conflict(repo, "gone1", [None, Some("no pattern"), None]);
    let ready = &ready(repo);
    let read = |path| source(ready, path, Some(5));
    let done = |json: Value, bytes: &str| (1, json, bytes.into());

    let text = json!({"text": {"base": [0, 3], "a": [3, 0], "b": [3, 5]}});
    assert_eq!(read("é/text"), done(text.clone(), "onethree"));
    assert_eq!(source(ready, "é/text", None), done(text, "onethree"));
    let too_large = json!({"too_large": {"size": 5, "stages": [1, 2, 3]}});
    assert_eq!(source(ready, "é/text", Some(4)), done(too_large, ""));
    let added = json!({"text": {"base": null, "a": [0, 1], "b": [1, 2]}});
    assert_eq!(read("added"), done(added, "abb"));
    let deleted = json!({"modify_delete": {"base": [0, 3], "a": null, "b": [3, 1]}});
    assert_eq!(read("deleted"), done(deleted, "oneb"));
    let too_large = json!({"too_large": {"size": 3, "stages": [1, 3]}});
    assert_eq!(source(ready, "deleted", Some(2)), done(too_large, ""));
    let binary = json!({"binary": {"base": [0, 2], "a": [2, 1], "b": [3, 1]}});
    assert_eq!(read("binary"), done(binary, "a\0bc"));
    let gone = json!({"modify_delete": {"base": [0, 2], "a": null, "b": null}});
    assert_eq!(read("gone[1]"), done(gone, "a\0"));

    // Git lists the files of a folder too.
    for path in ["é", "none"] {
        let error = json!({"kind": "not_conflicted", "fields": {}});
        assert_eq!(read(path), (2, error, String::new()));
    }
}

#[test]
#[cfg(unix)]
fn a_size_that_is_no_number_is_an_error() {
    let script = r#"case "$0" in
        --literal-pathspecs) printf '100644 aa 2\tf\000100644 bb 3\tf\000';;
        *) [ "$2" = aa ] && echo 1 || echo large;;
    esac"#;
    let git = host::fake_git(script);
    let error = json!({"kind": "unreadable_size", "fields": {"object": "bb"}});
    assert_eq!(source(&git, "f", Some(1)), (2, error, String::new()));
}
