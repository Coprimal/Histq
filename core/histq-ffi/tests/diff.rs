//! The ops and calls on diffs and patches: the packed layout, read by the offsets of `histq_core.h`, and its way back
//! into a patch.

mod host;

use std::fs;
use std::path::Path;

use serde_json::{Value, json};

use host::{Probe, TempFolder, call_core, commit, git, ready, start_op};

fn u32_at(bytes: &[u8], at: usize) -> usize {
    u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap()) as usize
}

fn i32_at(bytes: &[u8], at: usize) -> i32 {
    i32::from_le_bytes(bytes[at..at + 4].try_into().unwrap())
}

/// The text of the range at `at`, `-` without one.
fn text(bytes: &[u8], at: usize) -> String {
    let [start, count] = [at, at + 4].map(|at| u32_at(bytes, at));
    if start == 0 {
        assert_eq!(count, 0);
        return "-".into();
    }
    bytes[start..start + count].escape_ascii().to_string()
}

/// The `HUNK`s of the range at `at`, each with its lines.
fn hunks(bytes: &[u8], start: usize, count: usize) -> Vec<String> {
    let hunk = |at: usize| {
        let range = [0, 4, 8, 12].map(|field| i32_at(bytes, at + field));
        let columns = u32_at(bytes, at + 32);
        let mut hunk = format!("{range:?} {}", text(bytes, at + 16));
        for line in 0..u32_at(bytes, at + 28) {
            let at = u32_at(bytes, at + 24) + line * 20;
            let content = u32_at(bytes, at);
            let markers = bytes[content - columns..content].escape_ascii();
            let (old, new) = (i32_at(bytes, at + 8), i32_at(bytes, at + 12));
            let (kind, flags) = (bytes[at + 16], bytes[at + 17]);
            assert_eq!(bytes[at + 18..at + 20], [0, 0]);
            let content = text(bytes, at);
            hunk += &format!("|{markers}{content} {old}/{new} {kind}{flags}");
        }
        hunk
    };
    (0..count).map(|index| hunk(start + index * 36)).collect()
}

fn files(bytes: &[u8]) -> Vec<String> {
    assert_eq!(u32_at(bytes, 4), 0);
    let file = |at: usize| {
        let texts = [0, 8, 16, 24]
            .map(|field| text(bytes, at + field))
            .join(" ");
        let numbers = [48, 52, 56].map(|field| i32_at(bytes, at + field));
        let header = text(bytes, at + 32);
        assert!(header.starts_with("diff ") && header.ends_with(r"\n"));
        let hunks = hunks(bytes, u32_at(bytes, at + 40), u32_at(bytes, at + 44));
        format!("{texts} {numbers:?} {}", hunks.join("||"))
    };
    (0..u32_at(bytes, 0))
        .map(|index| file(8 + index * 60))
        .collect()
}

/// The kind, the JSON and the bytes of an op's final event.
fn finish(request: &Value, bytes: &[u8]) -> (i32, String, Vec<u8>) {
    let probe = Probe::default().leak();
    start_op(&request.to_string(), bytes, probe);
    let (kind, json) = probe.end();
    let event = probe.events.lock().unwrap().pop().unwrap();
    (kind, json, event.bytes)
}

/// The final message of an op without JSON.
fn read(request: &Value) -> Vec<u8> {
    let (kind, json, bytes) = finish(request, b"");
    assert_eq!((kind, json), (1, String::new()), "{request}");
    bytes
}

/// A `DIFF` and the places of some lines, for `patch.build`.
fn build(action: &str, diff: &[u8], lines: &[[u32; 2]]) -> (i32, String, Vec<u8>) {
    let selected = lines
        .as_flattened()
        .iter()
        .flat_map(|number| number.to_le_bytes());
    let bytes: Vec<_> = diff.iter().copied().chain(selected).collect();
    let selected = [diff.len(), lines.len() * 8];
    let request = json!({"patch.build": {"action": action, "selected": selected}});
    call_core(&request, &bytes)
}

fn apply(repo: &Path, action: &str, paths: &[&str], patch: &[u8]) -> (i32, String) {
    let rules = if cfg!(windows) { "windows" } else { "posix" };
    let request = json!({"patch.apply": {"git": ready(repo), "action": action, "paths": paths,
        "links": "refuse", "path_rules": rules}});
    let (kind, json, _) = finish(&request, patch);
    (kind, json)
}

/// What the host gets from `diff.read` is what it sends to `patch.build`, and that patch applies.
#[test]
fn a_diff_goes_to_the_host_and_back_into_the_index() {
    let folder = TempFolder::new("diff");
    let repo = &folder.0;
    git(repo, &["init", "-q", "-b", "main"]);
    git(repo, &["config", "core.autocrlf", "false"]);
    fs::write(repo.join("é"), "one\r\ntwo\nthree").unwrap();
    commit(repo, "Add");
    fs::write(repo.join("é"), "ONE\r\ntwo\nTHREE").unwrap();
    let ready = ready(repo);

    let request = json!({"diff.read": {"git": ready, "source": "unstaged"}});
    let diff = read(&request);
    let expected = concat!(
        r"\xc3\xa9 \xc3\xa9 - - [0, 2, 0] [1, 3, 1, 3] ",
        r"|one\r 1/0 21|ONE\r 0/1 12|two 2/2 03|three 3/0 25|THREE 0/3 16"
    );
    assert_eq!(files(&diff), [expected]);
    let places = [[0, 3], [0, 4], [0, 2]];
    let (status, json, patch) = build("stage", &diff, &places);
    assert_eq!((status, &json[..]), (0, ""));
    assert_eq!(apply(repo, "stage", &["é", "é"], &patch), (1, "{}".into()));
    let file = |revision: &str| {
        read(&json!({"diff.file": {"git": ready, "revision": revision, "path": "é"}}))
    };
    assert_eq!(file(""), b"one\r\ntwo\nTHREE");
    assert_eq!(file("HEAD"), b"one\r\ntwo\nthree");
    // It does not fit any more.
    let (kind, json) = apply(repo, "stage", &[], &patch);
    assert!(
        kind == 2 && json.starts_with(r#"{"kind":"git_failed""#),
        "{json}"
    );

    // Only the options that a source has reach git.
    let staged = json!({"diff.read": {"git": ready, "source": "staged", "paths": ["é"], "context": 1,
        "ignores_whitespace": true}});
    let staged = read(&staged);
    let expected =
        r"\xc3\xa9 \xc3\xa9 - - [0, 2, 8] [2, 2, 2, 2] one|two 2/2 03|three 3/0 25|THREE 0/3 16";
    assert_eq!(files(&staged), [expected]);
    let refused = build("unstage", &staged, &places).1;
    assert_eq!(refused, r#"{"kind":"whitespace_filtered","fields":{}}"#);

    let hash = commit(repo, "Edit");
    let compare = json!({"base": "HEAD~", "head": null});
    let names =
        read(&json!({"diff.compare_files": {"git": ready, "base": "HEAD~", "head": "HEAD"}}));
    assert_eq!(names, "M\0é\0".as_bytes());
    let count = |source: Value| {
        files(&read(
            &json!({"diff.read": {"git": ready, "source": source}}),
        ))
        .len()
    };
    assert_eq!(count(json!({"compare": compare})), 1);
    assert_eq!(count(json!({"commit": hash})), 1);
    let branch = json!({"branch": {"base": "HEAD~", "head": "HEAD"}});
    let patch = read(&json!({"diff.patch_text": {"git": ready, "source": branch}}));
    assert!(patch.starts_with(b"diff --git \"a/\\303\\251\""));

    // Patch files.
    let mails = read(&json!({"patch_file.commits": {"git": ready, "hashes": [hash]}}));
    let (_, json, _) = call_core(&json!({"patch_file.validate": {}}), &mails);
    assert_eq!(json, r#"{"needs_newline":false}"#);
    let count = |bytes: &[u8]| call_core(&json!({"patch_file.mails": {}}), bytes);
    let expected = r#"{"is_mailbox":true,"mail_count":1}"#.into();
    assert_eq!(count(&mails), (0, expected, Vec::new()));
    let expected = r#"{"is_mailbox":false,"mail_count":0}"#.into();
    assert_eq!(count(b"\xff\0"), (0, expected, Vec::new()));
    let list = json!({"patch_file.paths": {"git": ready}});
    let rename = b"diff --git a/a b/b\nsimilarity index 100%\nrename from a\nrename to b\n";
    let listed = finish(&list, &[&mails[..], rename].concat());
    assert_eq!(listed, (1, String::new(), "é\0b\0a\0é\0".into()));
    let rules = json!({"git": ready, "links": "refuse", "path_rules": "posix"});
    let preview = json!({"patch_file.preview": rules});
    let (kind, json, _) = finish(&preview, &mails);
    let preview: Value = serde_json::from_str(&json).unwrap();
    assert_eq!(
        (kind, &preview["is_mailbox"], &preview["mail_count"]),
        (1, &json!(true), &json!(1))
    );
    // It is there already, which only a merge sees.
    assert_eq!(preview["verdict"], "three_way");
    let file = json!({"path": "é", "additions": 2, "deletions": 2, "is_binary": false});
    assert_eq!(preview["files"], json!([file]));
    let nothing = (
        2,
        r#"{"kind":"nothing_to_export","fields":{}}"#.into(),
        Vec::new(),
    );
    let request =
        json!({"patch_file.working_tree": {"git": ready, "part": "all", "untracked": []}});
    assert_eq!(finish(&request, b""), nothing);
    let request = json!({"patch_file.file": {"git": ready, "path": "é", "original_path": null,
        "source": {"commit": "HEAD"}}});
    let invalid = r#"{"kind":"invalid_object_id","fields":{"index":0}}"#;
    assert_eq!(finish(&request, b"").1, invalid);
}

#[test]
#[cfg(unix)]
fn a_link_on_the_way_is_named() {
    let folder = TempFolder::new("diff-link");
    std::os::unix::fs::symlink("..", folder.0.join("link")).unwrap();
    let refused = r#"{"kind":"path_inside_link","fields":{"path":"link/a"}}"#;
    assert_eq!(
        apply(&folder.0, "discard", &["b", "link/a"], b""),
        (2, refused.into())
    );
}

#[test]
fn hunks_and_combined_diffs_are_packed() {
    let (status, _, bytes) = call_core(
        &json!({"diff.parse_hunks": {}}),
        b"x\n@@ -1,2 +1 @@ f()\n-a\n \n\\ No\n",
    );
    assert_eq!((status, u32_at(&bytes, 0), u32_at(&bytes, 4)), (0, 1, 0));
    assert_eq!(hunks(&bytes, 8, 1), ["[1, 2, 1, 1] f()|a 1/0 21| 2/1 07"]);

    let diff = b"diff --cc \"a\\tb\"\n@@@ -1 -2,0 +3,2 @@@\n +a\n--b\n";
    let (_, _, bytes) = call_core(&json!({"diff.parse": {}}), diff);
    let expected = r"a\tb a\tb - - [0, 2, 4] [1, 1, 3, 2] | +a 1/3 13|--b 2/0 21";
    assert_eq!(files(&bytes), [expected]);
    let refused = build("stage", &bytes, &[[0, 0]]).1;
    assert_eq!(refused, r#"{"kind":"combined_diff","fields":{}}"#);
}

/// Every place in a host's message is checked, so a wrong one is an error of that message.
#[test]
fn a_broken_diff_is_no_patch() {
    let diff = b"diff --git a/a b/a\n--- a/a\n+++ b/a\n@@ -1 +1 @@\n-a\n+b\n";
    let (_, _, whole) = call_core(&json!({"diff.parse": {}}), diff);
    let is_refused = |bytes: &[u8]| {
        let (status, json, _) = build("stage", bytes, &[[0, 0]]);
        let is_invalid = json == r#"{"kind":"invalid_message","fields":{"field":"bytes"}}"#;
        assert!(status == 0 || !json.contains("panic"), "{json}");
        is_invalid
    };
    assert!(!is_refused(&whole));
    let records = 8 + 60 + 36 + 2 * 20;
    // Without the texts behind them too, as their ranges end somewhere else then.
    assert!((0..=records).all(|end| is_refused(&whole[..end])));
    for at in 0..records {
        let mut bytes = whole.clone();
        bytes[at] = 0xff;
        is_refused(&bytes);
    }
    // Hunks that share their lines would make gigabytes out of a message like this.
    let hunk = |line: usize| format!("@@ -{line} +{line} @@\n-a\n+b\n");
    let hunks: String = (1..=100).map(hunk).collect();
    let diff = format!("diff --git a/a b/a\n--- a/a\n+++ b/a\n{hunks}");
    let (_, _, mut shared) = call_core(&json!({"diff.parse": {}}), diff.as_bytes());
    assert!(!is_refused(&shared));
    let lines_at = (8 + 60 + 100 * 36_u32).to_le_bytes();
    let range = [lines_at, 200_u32.to_le_bytes()].concat();
    for hunk in 0..100 {
        shared[8 + 60 + hunk * 36 + 24..][..8].copy_from_slice(&range);
    }
    assert!(is_refused(&shared));
    let (_, _, none) = call_core(&json!({"diff.parse": {}}), b"");
    assert!(is_refused(&none));
    let odd = json!({"patch.build": {"action": "stage", "selected": [0, 7]}});
    assert_eq!(call_core(&odd, &whole).0, 1);
}

#[test]
fn quoted_paths_are_read() {
    let call = |request: Value, bytes: &[u8]| {
        let (status, json, bytes) = call_core(&request, bytes);
        assert_eq!(status, 0, "{json}");
        (json, bytes.escape_ascii().to_string())
    };
    let name = |json: &str, bytes: &str| (json.to_owned(), bytes.to_owned());
    let old = json!({"diff.unquote": {"prefix": "a/"}});
    assert_eq!(
        call(old.clone(), b"\"a/\\303\\251 \"\t"),
        name(r#"{"name":[0,3]}"#, r"\xc3\xa9 ")
    );
    assert_eq!(
        call(old.clone(), b"/dev/null"),
        name(r#"{"name":null}"#, "")
    );
    assert_eq!(call(old, b""), name(r#"{"name":[0,0]}"#, ""));
    let plain = json!({"diff.unquote": {}});
    assert_eq!(call(plain, b"a/b\t"), name(r#"{"name":[0,4]}"#, r"a/b\t"));

    let start = json!({"diff.unquote_start": {}});
    let read = call(start.clone(), br#""a\"b" c"#);
    assert_eq!(read, name(r#"{"name":[0,3],"end":6}"#, r#"a\"b"#));
    for text in ["\"a", "a\"b\"", ""] {
        let none = name(r#"{"name":null,"end":null}"#, "");
        assert_eq!(call(start.clone(), text.as_bytes()), none);
    }

    let names = json!({"diff.header_names": {}});
    let read = call(names.clone(), br#"a/x "b/y\\z""#);
    assert_eq!(read, name(r#"{"names":[[0,1],[1,3]]}"#, r"xy\\z"));
    assert_eq!(call(names, b"a/x b/y"), name(r#"{"names":null}"#, ""));
}
