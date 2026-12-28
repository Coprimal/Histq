//! The calls on tabs, shortcuts, icons and authors, byte for byte as `histq_core.h` describes them: Swift and C# write
//! and read these by hand.

use std::slice;

use histq_ffi::{HcMessage, hc_call, hc_free};

/// The status, the JSON and the bytes of the reply.
fn call(json: &str, bytes: &[u8]) -> (i32, String, Vec<u8>) {
    let request = HcMessage {
        json: json.as_ptr(),
        json_len: json.len(),
        bytes: bytes.as_ptr(),
        bytes_len: bytes.len(),
    };
    let mut reply = HcMessage::EMPTY;
    // SAFETY: valid messages, and the reply is copied before it is freed.
    unsafe {
        let status = hc_call(&raw const request, &raw mut reply);
        let copy = |pointer: *const u8, length| match length {
            0 => Vec::new(),
            _ => slice::from_raw_parts(pointer, length).to_vec(),
        };
        let json = String::from_utf8(copy(reply.json, reply.json_len)).unwrap();
        let bytes = copy(reply.bytes, reply.bytes_len);
        hc_free(&raw mut reply);
        (status, json, bytes)
    }
}

fn u32s(numbers: &[u32]) -> Vec<u8> {
    numbers.iter().flat_map(|one| one.to_le_bytes()).collect()
}

const NONE: u32 = u32::MAX;

/// Two tabs of repo 0, the second one pinned, with a tab of group 0 between them, and an archived one.
fn tabs() -> Vec<u8> {
    u32s(
        &[
            [0, 0, NONE, 0],
            [1, NONE, 0, 0],
            [2, 0, NONE, 1],
            [3, 1, NONE, 2],
        ]
        .concat(),
    )
}

const TAB: [u32; 3] = [0, 1, NONE];

const CALLS: [(&str, &[u32]); 4] = [
    (r#"{"tabs.normalized":{}}"#, &[]),
    (r#"{"tabs.segments":{}}"#, &[]),
    (r#"{"tabs.destinations":{}}"#, &TAB),
    (r#"{"tabs.move":{}}"#, &[0, 1, NONE, 0, 0]),
];

#[test]
fn the_tab_messages_keep_their_shape() {
    let ask = |json, drag: &[u32], tabs: &[u8]| {
        let (status, json, bytes) = call(json, &[&u32s(drag), tabs].concat());
        assert_eq!((status, json.as_str()), (0, ""));
        let (numbers, rest) = bytes.as_chunks::<4>();
        assert!(rest.is_empty());
        let numbers = numbers.iter().map(|one| u32::from_le_bytes(*one));
        numbers.collect::<Vec<_>>()
    };
    let order = [0, NONE, 1, 2, NONE, 1, 1, 0, 0, 3, NONE, 0];
    assert_eq!(ask(CALLS[0].0, &[], &tabs()), order);
    assert_eq!(ask(r#"{"tabs.archive":{}}"#, &[], &tabs()), [3]);

    let normalized = u32s(
        &[
            [0, 0, NONE, 1],
            [2, 0, NONE, 1],
            [1, NONE, 0, 0],
            [4, 1, 0, 0],
        ]
        .concat(),
    );
    let segments = ask(CALLS[1].0, &[], &normalized);
    assert_eq!(segments, [NONE, 2, 0, 1, 0, 1]);

    // Tab 1 out of its group: before or behind what is left of it.
    assert_eq!(ask(CALLS[2].0, &TAB, &normalized), [2, 3]);
    let behind = [0, NONE, 1, 1, NONE, 1, 3, 0, 0, 2, NONE, 0];
    let to = |index: i64| [0, 1, NONE, index as u32, (index >> 32) as u32];
    assert_eq!(ask(CALLS[3].0, &to(3), &normalized), behind);
    let unchanged = [0, NONE, 1, 1, NONE, 1, 2, 0, 0, 3, 0, 0];
    for index in [1, -1, 3 + (1 << 32), i64::MIN] {
        assert_eq!(ask(CALLS[3].0, &to(index), &normalized), unchanged);
    }
}

#[test]
fn the_shortcut_and_icon_messages_keep_their_shape() {
    let (status, json, _) = call(r#"{"shortcuts.catalog":{"table":"macos"}}"#, &[]);
    assert_eq!(status, 0);
    assert!(json.starts_with(r#"{"groups":[{"id":"app","title":"App"},{"id":"file","title":"#));
    for part in [
        r#""commands":[{"id":"settings","title":"Settings…","group":"app","scope":"global","defaults":[{"modifiers":1,"stored":"@,","display":"⌘,","key":","}]},"#,
        r#""reserved":[{"modifiers":1,"stored":"@"#,
    ] {
        assert!(json.contains(part), "{part} is not in {json}");
    }

    let combo = r#"{"modifiers":3,"stored":"$@é","display":"Ctrl+Shift+É","key":"é"}"#;
    let not_loaded = r#"{"unknown":["@k"],"pull":null,"fetch":[null]}"#;
    for (request, reply) in [
        (
            r#""shortcuts.parse":{"table":"windows","stored":"\u0024@é"}"#,
            format!(r#"{{"combo":{combo}}}"#),
        ),
        (
            r#""shortcuts.parse":{"table":"macos","stored":""}"#,
            r#"{"combo":null}"#.into(),
        ),
        (
            r#""shortcuts.key":{"table":"windows","combo":{"modifiers":3,"key":"é"}}"#,
            format!(r#"{{"combo":{combo}}}"#),
        ),
        (
            r#""shortcuts.key":{"table":"linux","combo":{"modifiers":0,"key":"K"}}"#,
            r#"{"combo":null}"#.into(),
        ),
        (
            r#""shortcuts.load":{"table":"windows","overrides":{"push":["$@é"],"stash":[]}}"#,
            format!(
                r#"{{"overrides":{{"push":{{"stored":["$@é"],"combos":[{combo}]}},"stash":{{"stored":[],"combos":[]}}}}}}"#
            ),
        ),
        (
            &format!(r#""shortcuts.load":{{"table":"windows","overrides":{not_loaded}}}"#),
            r#"{"overrides":{}}"#.into(),
        ),
        (
            r#""shortcuts.set":{"table":"windows","command":"push","combos":[{"modifiers":3,"key":"é"}]}"#,
            format!(r#"{{"override":{{"stored":["$@é"],"combos":[{combo}]}}}}"#),
        ),
        (
            r#""shortcuts.set":{"table":"macos","command":"settings","combos":[{"modifiers":1,"key":","}]}"#,
            r#"{"override":null}"#.into(),
        ),
        (
            r#""shortcuts.refusal":{"table":"windows","command":"push","combo":{"modifiers":0,"key":"é"}}"#,
            r#"{"refusal":"Add Ctrl to this key."}"#.into(),
        ),
        (
            r#""shortcuts.refusal":{"table":"windows","command":"push","combo":{"modifiers":1,"key":"é"}}"#,
            r#"{"refusal":null}"#.into(),
        ),
        (
            r#""shortcuts.conflict":{"table":"windows","command":"push","combo":{"modifiers":1,"key":"é"},"overrides":{"pull":["@é"]}}"#,
            r#"{"command":"pull"}"#.into(),
        ),
        (
            r#""shortcuts.conflict":{"table":"windows","command":"pull","combo":{"modifiers":1,"key":"é"},"overrides":{"pull":["@é"]}}"#,
            r#"{"command":null}"#.into(),
        ),
        (
            r#""icons.rules":{}"#,
            concat!(
                r#"{"max_bytes":524288,"min_side":16,"max_side":512,"prefix":"icon:","#,
                r#""bitmap_extensions":["png","jpg","webp"],"svg_extension":"svg"}"#
            )
            .into(),
        ),
        (
            r#""icons.message":"unreadable""#,
            r#"{"message":"The image could not be read."}"#.into(),
        ),
        (
            r#""icons.message":{"too_large":{"bytes":524289}}"#,
            r#"{"message":"The image is 513 KB; the limit is 512 KB."}"#.into(),
        ),
    ] {
        let answer = call(&format!("{{{request}}}"), &[]);
        assert_eq!(answer, (0, reply, Vec::new()), "{request}");
    }

    let name = format!("{}.png", "0f".repeat(32));
    let ask = |reference: &[u8]| call(r#"{"icons.file_name":{}}"#, reference);
    let found = ask(format!("icon:{name}").as_bytes());
    assert_eq!(found, (0, String::new(), name.into_bytes()));
    for reference in [&b""[..], b"icon:../a.png", b"icon:\xFF"] {
        assert_eq!(ask(reference), (0, String::new(), Vec::new()));
    }

    let png = |side: u32| [b"\x89PNG\r\n\x1A\n\0\0\0\x0DIHDR", &side.to_be_bytes()[..]].concat();
    let png = |width, height: u32| [&png(width)[..], &height.to_be_bytes()].concat();
    for (file, reply) in [
        (
            png(16, 512),
            r#"{"bitmap":{"extension":"png","width":16,"height":512},"problem":null}"#,
        ),
        (
            png(15, 16),
            concat!(
                r#"{"bitmap":{"extension":"png","width":15,"height":16},"#,
                r#""problem":{"size_out_of_range":{"width":15,"height":16}}}"#
            ),
        ),
        (png(16, 0), r#"{"bitmap":null,"problem":"unreadable"}"#),
        (
            Vec::new(),
            r#"{"bitmap":null,"problem":"unsupported_type"}"#,
        ),
    ] {
        let answer = call(r#"{"icons.sniff":{}}"#, &file);
        assert_eq!(answer, (0, reply.into(), Vec::new()));
    }
}

#[test]
fn the_author_messages_keep_their_shape() {
    let (status, agents, _) = call(r#"{"authors.agents":{}}"#, b"");
    assert_eq!(status, 0);
    for part in [
        r#"{"addresses":{"aider@aider.chat":"aider""#,
        r#""github_suffix":"@users.noreply.github.com""#,
        r#""github_logins":{"chatgpt-codex-connector[bot]":"codex""#,
    ] {
        assert!(agents.contains(part), "{agents}");
    }

    let request = r#"{"authors.co_authors":{"author_email":"me@x","rules":"ordinal",
        "max_lines":null,"max_line_length":null}}"#;
    let body = "Co-authored-by: A \"B\" <a@x>\nCo-authored-by: <b@x>\nCo-authored-by: <me@x>";
    let reply = r#"{"co_authors":[{"name":"A \"B\"","email":"a@x"},{"name":"b@x","email":"b@x"}]}"#;
    assert_eq!(
        call(request, body.as_bytes()),
        (0, reply.into(), Vec::new())
    );
    assert_eq!(call(request, b"\xff").0, 1);
}

#[test]
fn a_wrong_message_is_an_error() {
    let field = |field| format!(r#"{{"kind":"invalid_message","fields":{{"field":"{field}"}}}}"#);
    for (json, drag) in CALLS {
        let mut tabs = tabs();
        let whole = [u32s(drag), tabs.clone()].concat();
        assert_eq!(call(json, &whole).0, 0);
        assert_eq!(call(json, &whole[1..]).1, field("bytes"));
        assert_eq!(call(json, &whole[4..]).1, field("bytes"));
        tabs[12] = 4;
        let unknown_flag = [u32s(drag), tabs].concat();
        assert_eq!(call(json, &unknown_flag).1, field("bytes"));
    }
    let unknown_kind = [u32s(&[3, 0, NONE]), tabs()].concat();
    assert_eq!(call(CALLS[2].0, &unknown_kind).1, field("bytes"));

    let refusal = |table, command, modifiers, key| {
        let combo = format!(r#"{{"modifiers":{modifiers},"key":"{key}"}}"#);
        let request = format!(r#""table":"{table}","command":"{command}","combo":{combo}"#);
        call(&format!(r#"{{"shortcuts.refusal":{{{request}}}}}"#), &[])
    };
    assert_eq!(refusal("macos", "push", 8, "k").0, 0);
    assert_eq!(refusal("windows", "push", 8, "k").1, field("modifiers"));
    assert_eq!(refusal("macos", "push", 16, "k").1, field("modifiers"));
    assert_eq!(refusal("macos", "push", 1, "").1, field("key"));
    assert_eq!(refusal("macos", "none", 1, "k").1, field("command"));
    assert_eq!(refusal("beos", "push", 1, "k").0, 1);
}

/// Whatever the numbers in a message are, no index comes from them unchecked.
#[test]
fn a_damaged_message_never_panics() {
    for (json, drag) in CALLS {
        let bytes = [u32s(drag), tabs()].concat();
        for place in 0..bytes.len() {
            let mut damaged = bytes.clone();
            for value in [0, 1, 2, 0x7F, 0xFF] {
                damaged[place] = value;
                let (_, answer, _) = call(json, &damaged);
                assert!(
                    !answer.contains("panic"),
                    "{json} {place} {value}: {answer}"
                );
            }
            let (_, answer, _) = call(json, &bytes[..place]);
            assert!(!answer.contains("panic"), "{json} cut at {place}: {answer}");
        }
    }
}
