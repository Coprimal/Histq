//! The calls on the commit search, byte for byte as `histq_core.h` describes them.

mod host;

use std::thread;

use histq_ffi::hc_release;
use serde_json::{Value, json};

use host::call_core;

const NO_HANDLE: &str = r#"{"kind":"no_handle","fields":{}}"#;
const BAD_BYTES: &str = r#"{"kind":"invalid_message","fields":{"field":"bytes"}}"#;

/// `COMMIT_TEXTS`.
fn pack(commits: &[[&str; 3]]) -> Vec<u8> {
    let mut bytes = (commits.len() as u32).to_le_bytes().to_vec();
    for text in commits.iter().flatten() {
        bytes.extend((text.len() as u32).to_le_bytes());
        bytes.extend(text.as_bytes());
    }
    bytes
}

/// The JSON of a reply without bytes, whatever the status.
fn ask(request: &Value, bytes: &[u8]) -> String {
    let (_, json, bytes) = call_core(request, bytes);
    assert!(bytes.is_empty());
    json
}

fn new_search(limit: Option<u32>) -> u64 {
    let request = match limit {
        Some(limit) => json!({"search.new": {"rules": "ordinal", "limit": limit}}),
        None => json!({"search.new": {"rules": "ordinal"}}),
    };
    let reply: Value = serde_json::from_str(&ask(&request, &[])).unwrap();
    reply["handle"].as_u64().unwrap()
}

fn add(search: u64, bytes: &[u8]) -> String {
    ask(&json!({"search.add": {"handle": search}}), bytes)
}

fn find(search: u64, query: &str) -> Vec<i32> {
    let request = json!({"search.find": {"handle": search, "query": query}});
    let (status, json, bytes) = call_core(&request, &[]);
    assert_eq!((status, json.as_str()), (0, ""));
    let (places, rest) = bytes.as_chunks();
    assert!(rest.is_empty());
    places.iter().copied().map(i32::from_le_bytes).collect()
}

const COMMITS: [[&str; 3]; 3] = [
    ["5a5baf0c", "Fix the Café", "In\nthe parser"],
    ["af780d11", "Update docs", ""],
    ["00c0ffee", "Fix docs", ""],
];

#[test]
fn commits_are_added_in_parts_and_found() {
    let search = new_search(None);
    assert_eq!(add(search, &pack(&[])), r#"{"len":0,"truncated":false}"#);
    assert!(find(search, "fix").is_empty());
    assert_eq!(
        add(search, &pack(&COMMITS[..1])),
        r#"{"len":1,"truncated":false}"#
    );
    assert_eq!(
        add(search, &pack(&COMMITS[1..])),
        r#"{"len":3,"truncated":false}"#
    );
    for (query, places) in [
        ("fix", &[0, 2][..]),
        ("PARSER cafe", &[0]),
        ("docs", &[1, 2]),
        ("c0ffee", &[2]),
        (" ", &[]),
    ] {
        assert_eq!(find(search, query), places, "{query}");
    }
    hc_release(search);
}

#[test]
fn a_search_with_a_limit_keeps_the_first_commits() {
    let search = new_search(Some(40));
    let cut = r#"{"len":2,"truncated":true}"#;
    assert_eq!(add(search, &pack(&COMMITS)), cut);
    assert_eq!(add(search, &pack(&[["1234", "x", ""]])), cut);
    assert_eq!(find(search, "docs"), [1]);
    hc_release(search);
}

#[test]
fn wrong_bytes_add_nothing() {
    let search = new_search(None);
    let whole = pack(&COMMITS);
    let behind = [&whole[..], &[0]].concat();
    let too_many = [&4_u32.to_le_bytes(), &whole[4..]].concat();
    let endless = [&u32::MAX.to_le_bytes(), &whole[4..]].concat();
    // The last byte is one of the empty body's length.
    let mut too_long = whole.clone();
    *too_long.last_mut().unwrap() = 0xFF;
    for bytes in [&behind, &too_many, &endless, &too_long] {
        assert_eq!(add(search, bytes), BAD_BYTES);
    }
    let not_utf8 = [&pack(&[["1234", "", ""]])[..8], b"\xFF234", &[0; 8]].concat();
    assert_eq!(add(search, &not_utf8), BAD_BYTES);
    for end in 0..whole.len() {
        assert_eq!(add(search, &whole[..end]), BAD_BYTES, "cut at {end}");
    }
    assert_eq!(add(search, &pack(&[])), r#"{"len":0,"truncated":false}"#);
    hc_release(search);
}

#[test]
fn wrong_handles_and_requests_are_errors() {
    let search = new_search(None);
    let lane: Value = serde_json::from_str(&ask(&json!({"lane.new": {}}), &[])).unwrap();
    let lane = lane["lane"].as_u64().unwrap();
    let with = |search: u64| {
        [
            json!({"search.add": {"handle": search}}),
            json!({"search.find": {"handle": search, "query": "x"}}),
        ]
    };
    let no_log = json!({"search.add_log": {"handle": search, "log": search}});
    let released = with(search);
    for request in with(lane).into_iter().chain([no_log]) {
        assert_eq!(ask(&request, &pack(&[])), NO_HANDLE, "{request}");
    }
    hc_release(search);
    hc_release(lane);
    for request in released {
        assert_eq!(ask(&request, &pack(&[])), NO_HANDLE, "{request}");
    }
    for request in [
        json!({"search.new": {}}),
        json!({"search.new": {"rules": "ordinal", "limit": -1}}),
        json!({"search.find": {"handle": 1}}),
    ] {
        let error = ask(&request, &[]);
        assert!(error.starts_with(r#"{"kind":"invalid_message""#), "{error}");
    }
}

#[test]
fn finds_and_adds_can_run_at_the_same_time() {
    const ADDS: usize = 200;
    let search = new_search(None);
    let bytes = pack(&COMMITS);
    thread::scope(|scope| {
        scope.spawn(|| (0..ADDS).for_each(|_| drop(add(search, &bytes))));
        for _ in 0..4 {
            scope.spawn(|| {
                let mut before = 0;
                while before < ADDS * 2 {
                    // Never a part of an add.
                    let found = find(search, "fix");
                    assert!(found.len() >= before && found.len().is_multiple_of(2));
                    before = found.len();
                }
            });
        }
    });
    hc_release(search);
}
