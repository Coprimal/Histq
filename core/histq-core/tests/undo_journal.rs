//! The undo journal's file: what both apps write comes back, what they refuse is refused, and no history is lost for a
//! cap, a damaged file or one that cannot be read.

use std::path::{Path, PathBuf};
use std::{env, fs, process};

use histq_core::ops::journal::file::{
    Change, Limits, LoadError, append, append_resolve, load, save, update,
};
use histq_core::ops::journal::{Entry, State};
use serde_json::{Value, json};

const LIMITS: Limits = Limits {
    file: None,
    entry: None,
    content_paths: None,
    entries: 50,
};

struct TempFolder(PathBuf);

impl TempFolder {
    fn new(name: &str) -> Self {
        let path = env::temp_dir().join(format!("histq-undo-{name}-{}", process::id()));
        let _ = fs::remove_dir_all(&path);
        fs::create_dir(&path).unwrap();
        Self(path)
    }

    fn journal(&self) -> PathBuf {
        self.0.join("undo.json")
    }
}

impl Drop for TempFolder {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.0);
    }
}

fn id(number: usize) -> String {
    format!("0D2A6B7C-ABCD-4222-8333-{number:012}")
}

/// An entry without any optional field.
fn plain(number: usize) -> Value {
    json!({
        "id": id(number), "kind": "stage", "title": "Stage", "date": "2026-12-29T10:11:12Z", "mode": "index",
        "before": {"head": {}, "refs": [], "index": "a1"}, "after": {"head": {}, "refs": [], "index": "a2"},
    })
}

fn entry(number: usize) -> Entry {
    serde_json::from_value(plain(number)).unwrap()
}

/// With every field of the format.
fn full() -> Value {
    let snapshot = json!({
        "head": {"ref": "refs/heads/main", "commit": "c1"},
        "refs": [
            {"name": "refs/heads/main", "oid": "c1", "upstream": {"remote": "origin", "merge": "refs/heads/main"}},
            {"name": "refs/tags/v1"},
        ],
        "index": "a1",
    });
    let mut discard = plain(1);
    discard["kind"] = json!("discard");
    discard["title"] = json!("Discard \"a/é😀\"\n");
    discard["mode"] = json!("discard");
    discard["before"] = snapshot.clone();
    discard["content"] = json!({
        "stash": "c2", "paths": ["."], "removesUntracked": true,
        "untracked": [
            {"path": "new", "blob": "b1", "kind": "executable"},
            {"path": "link", "blob": "b2", "kind": "symlink", "directory": true},
        ],
    });
    let mut pop = plain(2);
    pop["kind"] = json!("stashPop");
    pop["stash"] = json!({"hash": "c3", "message": "On main: x"});
    pop["dropped"] = json!(false);
    pop["paths"] = json!([{
        "path": "a",
        "before": {},
        "after": {
            "index": {"mode": "100644", "blob": "b3"},
            "file": {"blob": "b4", "kind": "symlink", "directory": true},
        },
    }]);
    let mut resolve = plain(3);
    resolve["kind"] = json!("resolve");
    json!({
        "version": 1, "undo": [discard, pop], "redo": [plain(4)],
        "pending": {
            "kind": "cherryPick", "title": "Cherry-pick", "mode": "carry", "before": snapshot,
            "operation": "cherryPick",
        },
        "resolves": {
            "operation": {"operation": "cherryPick", "stop": "c4", "head": "c1"}, "undo": [resolve], "redo": [],
        },
    })
}

fn write(file: &Path, json: &Value) {
    fs::write(file, serde_json::to_vec(json).unwrap()).unwrap();
}

fn read(file: &Path) -> Value {
    serde_json::from_slice(&fs::read(file).unwrap()).unwrap()
}

fn ids(entries: &[Entry]) -> Vec<String> {
    entries.iter().map(|entry| entry.id.to_string()).collect()
}

/// Loads and saves `json`, and gives what is in the file then.
fn saved(json: &Value, folder: &TempFolder) -> Value {
    let file = folder.journal();
    write(&file, json);
    save(&mut load(&file, LIMITS).unwrap(), &file, LIMITS, false).unwrap();
    let first = fs::read(&file).unwrap();
    save(&mut load(&file, LIMITS).unwrap(), &file, LIMITS, false).unwrap();
    assert_eq!(fs::read(&file).unwrap(), first);
    assert!(!first.contains(&b'\n'));
    serde_json::from_slice(&first).unwrap()
}

#[test]
fn a_journal_comes_back_as_it_was() {
    let folder = TempFolder::new("round-trip");
    let expected = full();
    assert_eq!(saved(&expected, &folder), expected);
    let empty = json!({"version": 1, "undo": [], "redo": []});
    assert_eq!(saved(&empty, &folder), empty);

    // One form of each value is written, though more are read.
    let mut other = full();
    let entry = &mut other["undo"][0];
    entry["id"] = json!(id(1).to_lowercase());
    entry["date"] = json!("2026-12-30T00:11:12+14:00");
    entry["added"] = json!({"later": [null, 1.5]});
    entry["dropped"] = Value::Null;
    assert_eq!(saved(&other, &folder), expected);

    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let mode = fs::metadata(folder.journal()).unwrap().permissions().mode();
        assert_eq!(mode & 0o777, 0o600);
    }
}

/// The journals of 0.9.1, from real operations of the Swift and of the C# app. Edited by hand: one id in lower case in
/// each, and in the C# one `directory`, three times. Both apps' suites check that the `.rust.json` files, which are what
/// a save makes of them, hold the same entries. None of the four is ever made again.
#[test]
fn journals_of_0_9_1_come_back() {
    let folder = TempFolder::new("0.9.1");
    // Inside of the program, which also runs on a machine without these files.
    let fixtures = [
        [
            include_str!("fixtures/undo/swift-0.9.1.json"),
            include_str!("fixtures/undo/swift-0.9.1.rust.json"),
        ],
        [
            include_str!("fixtures/undo/cs-0.9.1.json"),
            include_str!("fixtures/undo/cs-0.9.1.rust.json"),
        ],
    ];
    for fixture in fixtures {
        let [journal, expected] = fixture.map(|text| serde_json::from_str(text).unwrap());
        let is_same = saved(&journal, &folder) == expected;
        assert!(is_same, "{}", journal["undo"][0]["title"]);
    }
}

#[test]
fn refuses_what_is_no_journal_of_version_1() {
    let folder = TempFolder::new("refusals");
    let file = folder.journal();
    let refused = |data: &[u8], what: &str| {
        fs::write(&file, data).unwrap();
        let result = load(&file, LIMITS);
        assert!(matches!(result, Err(LoadError::Undecodable)), "{what}");
    };

    let required = [
        "/version",
        "/undo",
        "/redo",
        "/undo/0/id",
        "/undo/0/kind",
        "/undo/0/title",
        "/undo/0/date",
        "/undo/0/mode",
        "/undo/0/before",
        "/undo/0/after",
        "/undo/0/before/head",
        "/undo/0/before/refs",
        "/undo/0/before/index",
        "/undo/0/before/refs/0/name",
        "/undo/0/before/refs/0/upstream/remote",
        "/undo/0/before/refs/0/upstream/merge",
        "/undo/0/content/paths",
        "/undo/0/content/untracked",
        "/undo/0/content/removesUntracked",
        "/undo/0/content/untracked/0/path",
        "/undo/0/content/untracked/0/blob",
        "/undo/0/content/untracked/0/kind",
        "/undo/1/stash/hash",
        "/undo/1/stash/message",
        "/undo/1/paths/0/path",
        "/undo/1/paths/0/before",
        "/undo/1/paths/0/after",
        "/undo/1/paths/0/after/index/mode",
        "/undo/1/paths/0/after/index/blob",
        "/undo/1/paths/0/after/file/blob",
        "/undo/1/paths/0/after/file/kind",
        "/pending/kind",
        "/pending/title",
        "/pending/mode",
        "/pending/before",
        "/pending/operation",
        "/resolves/operation",
        "/resolves/undo",
        "/resolves/redo",
        "/resolves/operation/operation",
    ];
    for path in required {
        let mut json = full();
        *json.pointer_mut(path).unwrap() = Value::Null;
        refused(
            &serde_json::to_vec(&json).unwrap(),
            &format!("null at {path}"),
        );
        let (parent, name) = path.rsplit_once('/').unwrap();
        let parent = json.pointer_mut(parent).unwrap().as_object_mut();
        parent.unwrap().remove(name).unwrap();
        refused(&serde_json::to_vec(&json).unwrap(), &format!("no {path}"));
    }

    let wrong = [
        ("/version", json!(2)),
        ("/version", json!("1")),
        ("/undo/0", Value::Null),
        ("/redo/0", Value::Null),
        ("/resolves/undo/0", Value::Null),
        ("/undo/0/before/refs/0", Value::Null),
        ("/undo/0/content/paths/0", Value::Null),
        ("/undo/0/content/untracked/0", Value::Null),
        ("/undo/1/paths/0", Value::Null),
        ("/undo/0/kind", json!("push")),
        ("/undo/0/kind", json!("Discard")),
        ("/undo/0/mode", json!("other")),
        ("/undo/0/content/untracked/0/kind", json!("folder")),
        ("/undo/0/id", json!("0D2A6B7CABCD42228333000000000001")),
        ("/undo/0/date", json!(1_798_000_000)),
        ("/undo/0/date", json!("2026-12-29T10:11:12.5Z")),
        ("/undo/0/date", json!("2026-12-29T10:11:12")),
        ("/undo/0/date", json!("2026-02-29T10:11:12Z")),
        ("/undo/0/date", json!("2026-12-29T24:00:00Z")),
        ("/undo/0/date", json!("+026-12-29T10:11:12Z")),
        ("/undo/0/date", json!("2026-12-29T10:11:12+01:60")),
        ("/undo/0/date", json!("2026-12-29T10:11:12+-1:00")),
        ("/undo/0/date", json!("2026-12-29T10:11:12+01:-1")),
        // In UTC it is in the year 10000, which could not be read again.
        ("/undo/0/date", json!("9999-12-31T23:59:59-01:00")),
        ("/undo/0/date", json!("2026-12-29T10:11:1é")),
        (
            "/undo/0/date",
            json!("2026-12-29T10:11:12+01:9223372036854775807"),
        ),
    ];
    for (path, value) in wrong {
        let mut json = full();
        let what = format!("{value} at {path}");
        *json.pointer_mut(path).unwrap() = value;
        refused(&serde_json::to_vec(&json).unwrap(), &what);
    }

    refused(b"", "an empty file");
    refused(b"null", "null");
    refused(b"\xFF\xFE{\0}\0", "UTF-16");
    let latin = b"{\"version\":1,\"undo\":[],\"redo\":[],\"other\":\"\xE9\"}";
    refused(latin, "Latin-1 in an unknown key");
    refused("[".repeat(1_000_000).as_bytes(), "deep lists");
    let deep = format!(r#"{{"undo":[{}"#, r#"{"before":"#.repeat(200_000));
    refused(deep.as_bytes(), "deep objects");
}

#[test]
fn the_caps_drop_the_oldest_entries_only() {
    let folder = TempFolder::new("caps");
    let file = folder.journal();
    let journal: State = serde_json::from_value(full()).unwrap();
    let limits = Limits {
        entries: 2,
        ..LIMITS
    };

    let mut state = journal.clone();
    assert!(append(&mut state, entry(5), limits, true));
    assert_eq!(ids(&state.undo), [id(2), id(5)]);
    assert!(state.redo.is_empty() && state.pending.is_some());
    assert!(append(&mut state, entry(6), limits, false));
    assert!(state.pending.is_none() && state.resolves.is_some());

    // The resolved files have their own list, which belongs to one operation.
    let mut state = journal.clone();
    let operation = state.resolves.clone().unwrap().operation;
    for number in [5, 6] {
        assert!(append_resolve(
            &mut state,
            operation.clone(),
            entry(number),
            limits
        ));
    }
    let mut next = operation;
    next.stop = Some("c5".into());
    assert_eq!(ids(&state.resolves.as_ref().unwrap().undo), [id(5), id(6)]);
    assert!(append_resolve(&mut state, next, entry(7), limits));
    assert_eq!(ids(&state.resolves.as_ref().unwrap().undo), [id(7)]);
    assert_eq!(
        (&state.undo, &state.pending),
        (&journal.undo, &journal.pending)
    );

    // An entry over its cap changes nothing.
    let size = serde_json::to_vec(&entry(5)).unwrap().len() as u64;
    let limits = |entry| Limits {
        entry: Some(entry),
        ..LIMITS
    };
    let mut state = journal.clone();
    assert!(!append(&mut state, entry(5), limits(size - 1), false));
    let operation = journal.resolves.clone().unwrap().operation;
    assert!(!append_resolve(
        &mut state,
        operation,
        entry(5),
        limits(size - 1)
    ));
    assert_eq!(state, journal);
    assert!(append(&mut state, entry(5), limits(size), false));

    // The file: the oldest to undo go first, then the oldest to redo.
    let mut whole = State {
        undo: (0..3).map(entry).collect(),
        redo: (3..6).map(entry).collect(),
        pending: journal.pending.clone(),
        ..State::default()
    };
    save(&mut whole, &file, LIMITS, false).unwrap();
    let length = fs::metadata(&file).unwrap().len();
    let check = |cap: u64, is_new: bool, undo: &[usize], redo: &[usize]| {
        let mut state = whole.clone();
        let limits = Limits {
            file: Some(cap),
            ..LIMITS
        };
        save(&mut state, &file, limits, is_new).unwrap();
        assert!(fs::metadata(&file).unwrap().len() <= cap);
        let state = load(&file, limits).unwrap();
        let expected =
            |numbers: &[usize]| numbers.iter().map(|&number| id(number)).collect::<Vec<_>>();
        assert_eq!(
            (ids(&state.undo), ids(&state.redo)),
            (expected(undo), expected(redo))
        );
        assert_eq!(state.pending, whole.pending);
    };
    check(length, false, &[0, 1, 2], &[3, 4, 5]);
    check(length - 1, false, &[1, 2], &[3, 4, 5]);
    check(length - 3 * size, true, &[2], &[4, 5]);
    check(length - 3 * size - 3, false, &[], &[4, 5]);
    // Longer than the cap says, it is still read.
    write(&file, &full());
    let limits = Limits {
        file: Some(100),
        ..LIMITS
    };
    assert_eq!(load(&file, limits).unwrap(), journal);
    save(&mut whole, &file, limits, true).unwrap_err();
    assert_eq!(read(&file), full());
    assert_eq!(fs::read_dir(&folder.0).unwrap().count(), 1);
}

#[test]
fn a_recording_loses_no_file_that_it_cannot_read() {
    let folder = TempFolder::new("unreadable");
    let file = folder.0.join("undo/repo.json");
    let kept = folder.0.join("undo/repo.json.unreadable");
    let record = |number| {
        update(&file, LIMITS, |state| {
            assert!(append(state, entry(number), LIMITS, false));
            Change::NewEntry
        })
    };
    assert_eq!(load(&file, LIMITS).unwrap(), State::default());
    assert!(record(1).unwrap());
    assert!(record(2).unwrap());
    assert_eq!(ids(&load(&file, LIMITS).unwrap().undo), [id(1), id(2)]);
    assert!(!kept.exists());

    let mut newer = full();
    newer["version"] = json!(2);
    write(&file, &newer);
    // Nothing to save, so the file stays where it is.
    assert!(!update(&file, LIMITS, |_| Change::Nothing).unwrap());
    assert_eq!(read(&file), newer);
    assert!(record(3).unwrap());
    assert_eq!(read(&kept), newer);
    assert_eq!(ids(&load(&file, LIMITS).unwrap().undo), [id(3)]);
    // The first one stays.
    fs::write(&file, "damaged").unwrap();
    assert!(record(4).unwrap());
    assert_eq!(read(&kept), newer);
    assert_eq!(ids(&load(&file, LIMITS).unwrap().undo), [id(4)]);

    // There, but not to be read.
    fs::remove_file(&file).unwrap();
    fs::remove_file(&kept).unwrap();
    fs::create_dir(&file).unwrap();
    assert!(matches!(load(&file, LIMITS), Err(LoadError::Unreadable(_))));
    record(5).unwrap_err();
    assert!(file.is_dir() && !kept.exists());
}

#[cfg(unix)]
#[test]
fn a_link_is_read_through_and_replaced_by_a_save() {
    let folder = TempFolder::new("link");
    let (file, target) = (folder.journal(), folder.0.join("target.json"));
    write(&target, &full());
    std::os::unix::fs::symlink(&target, &file).unwrap();
    let mut state = load(&file, LIMITS).unwrap();
    append(&mut state, entry(5), LIMITS, false);
    save(&mut state, &file, LIMITS, true).unwrap();
    assert!(!fs::symlink_metadata(&file).unwrap().is_symlink());
    assert_eq!(load(&file, LIMITS).unwrap(), state);
    assert_eq!(read(&target), full());
}
