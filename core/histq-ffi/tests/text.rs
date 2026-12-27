//! The calls on text, byte for byte as `histq_core.h` describes them: Swift and C# write and read these by hand.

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

fn u64s(numbers: &[u64]) -> Vec<u8> {
    numbers.iter().flat_map(|one| one.to_le_bytes()).collect()
}

fn u32s(numbers: &[u32]) -> Vec<u8> {
    numbers.iter().flat_map(|one| one.to_le_bytes()).collect()
}

fn utf16(text: &str) -> Vec<u8> {
    text.encode_utf16().flat_map(u16::to_le_bytes).collect()
}

const IN_COMMENT: u64 = 1 | 1 << 32;

const SCAN: &str = r#"{"syntax.scan":{"language":"Swift","rules":"canonical"}}"#;

/// `b */ let é = 1`, an empty line, `/* c`.
fn scan_bytes() -> Vec<u8> {
    [
        u64s(&[IN_COMMENT]),
        u32s(&[3, 14, 0, 4]),
        utf16("b */ let é = 1/* c"),
    ]
    .concat()
}

const EDIT: &str = concat!(
    r#"{"syntax.text":{"language":"Swift","rules":"canonical","start":6,"state":4294967297,"#,
    r#""old":{"lines":4,"length":17,"unchanged":10,"max_runs":128}}}"#
);

/// Of `/* a\n\nb */\nif 1\nx` the third line became `b2 */`: the lines from the second one on, then the text from the
/// changed line on.
fn edit_bytes() -> Vec<u8> {
    [
        u64s(&[IN_COMMENT, 0, 0, 0]),
        u32s(&[5, 6, 11, 16]),
        utf16("b2 */\nif 1\nx"),
    ]
    .concat()
}

const RANK: &str = r#"{"fuzzy.rank":{"query":"Ab é","limit":10,"rules":"ordinal"}}"#;

fn rank_bytes() -> Vec<u8> {
    let mut bytes = Vec::new();
    for row in [&["ab é!"][..], &[], &["", "xab", "é"], &["ab"], &["ab é"]] {
        bytes.extend(u32s(&[row.len() as u32]));
        for text in row {
            bytes.extend(u32s(&[text.len() as u32]));
            bytes.extend(text.as_bytes());
        }
    }
    bytes
}

#[test]
fn the_messages_keep_their_shape() {
    let (status, json, bytes) = call(SCAN, &scan_bytes());
    assert_eq!((status, json.as_str()), (0, ""));
    let expected = [
        u64s(&[0, 0, IN_COMMENT]),
        u32s(&[4, 0, 1]),
        // A comment, a keyword, punctuation, a number; a comment.
        u32s(&[0, 4, 3, 5, 3, 0, 11, 1, 5, 13, 1, 2]),
        u32s(&[0, 4, 3]),
    ];
    assert_eq!(bytes, expected.concat());

    let text = r#"{"syntax.text":{"language":"Swift","rules":"ordinal"}}"#;
    let (status, json, bytes) = call(text, &utf16("if 1\r\nx"));
    let reply = r#"{"lines":2,"runs":4,"end":7,"kept":null}"#;
    assert_eq!((status, json.as_str()), (0, reply));
    let runs = [0, 2, 0, 2, 1, 6, 3, 1, 2, 4, 3, 6];
    let expected = [u64s(&[0, 0]), u32s(&[0, 6]), u32s(&runs)];
    assert_eq!(bytes, expected.concat());

    // The third of the old lines sent, `if 1`, stays as it was.
    let (status, json, bytes) = call(EDIT, &edit_bytes());
    let reply = r#"{"lines":1,"runs":2,"end":12,"kept":2}"#;
    assert_eq!((status, json.as_str()), (0, reply));
    let expected = [u64s(&[0]), u32s(&[6, 6, 5, 3, 11, 1, 6])];
    assert_eq!(bytes, expected.concat());

    let (status, json, bytes) = call(RANK, &rank_bytes());
    assert_eq!((status, json.as_str(), bytes), (0, "", u32s(&[2, 4, 0])));

    for (request, reply) in [
        (
            r#"{"syntax.language":{"path":"a\/B.TSX","rules":"canonical"}}"#,
            r#"{"language":"JavaScript/TypeScript"}"#,
        ),
        (
            r#"{"syntax.language":{"path":"a.txt","rules":"ordinal"}}"#,
            r#"{"language":null}"#,
        ),
        (
            r#"{"fuzzy.score":{"word":"chk","text":"checkout","rules":"canonical"}}"#,
            r#"{"score":2}"#,
        ),
        (
            r#"{"fuzzy.score":{"word":"id","text":"in d","rules":"canonical"}}"#,
            r#"{"score":null}"#,
        ),
        (
            r#"{"fuzzy.keywords":{"query":" Ab\tİ ","rules":"canonical"}}"#,
            "{\"keywords\":[\"ab\",\"i\u{307}\"]}",
        ),
        (
            r#"{"fuzzy.keywords":{"query":" ","rules":"ordinal"}}"#,
            r#"{"keywords":[]}"#,
        ),
        (
            r#"{"text.fold":{"text":"CAF\u00c9-が","rules":"canonical"}}"#,
            r#"{"text":"cafe-が"}"#,
        ),
        (
            r#"{"text.fold":{"text":"CAF\u00c9-が","rules":"ordinal"}}"#,
            r#"{"text":"cafe-か"}"#,
        ),
    ] {
        assert_eq!(call(request, &[]), (0, reply.into(), Vec::new()));
    }
    let (status, json, _) = call(r#"{"syntax.languages":{}}"#, &[]);
    assert_eq!(status, 0);
    assert!(json.starts_with(r#"{"languages":["Swift","C/C++/Objective-C","Rust","#));
}

#[test]
fn a_wrong_message_is_an_error() {
    let field = |field| format!(r#"{{"kind":"invalid_message","fields":{{"field":"{field}"}}}}"#);
    let line = |state: u64, lengths: &[u32], text: &str| {
        let count = lengths.len() as u32;
        [u64s(&[state]), u32s(&[count]), u32s(lengths), utf16(text)].concat()
    };
    let too_many_lines = [u64s(&[0]), u32s(&[u32::MAX, 0])].concat();
    for bytes in [
        Vec::new(),
        too_many_lines,
        line(0, &[2], "a"),
        line(0, &[1], "ab"),
        line(0, &[u32::MAX, 1], "a"),
        [line(0, &[1], "a"), vec![0]].concat(),
    ] {
        assert_eq!(call(SCAN, &bytes), (1, field("bytes"), Vec::new()));
    }
    assert_eq!(call(SCAN, &line(2 | 1 << 8, &[0], "")).1, field("state"));
    let unknown = SCAN.replace("Swift", "Cobol");
    assert_eq!(call(&unknown, &line(0, &[0], "")).1, field("language"));

    assert_eq!(call(EDIT, &edit_bytes()[1..]).1, field("bytes"));
    let end = r#"{"syntax.text":{"language":"Swift","rules":"canonical","start":4294967295}}"#;
    assert_eq!(
        call(end, &utf16("a")).1,
        r#"{"kind":"too_large","fields":{}}"#
    );

    for bytes in [
        u32s(&[1, 9]),
        u32s(&[u32::MAX]),
        [u32s(&[1, 1]), vec![0xFF]].concat(),
    ] {
        assert_eq!(call(RANK, &bytes).1, field("bytes"));
    }
}

/// Whatever the numbers in a message are, no index comes from them unchecked.
#[test]
fn a_damaged_message_never_panics() {
    for (json, bytes) in [
        (SCAN, scan_bytes()),
        (EDIT, edit_bytes()),
        (RANK, rank_bytes()),
    ] {
        for place in 0..bytes.len() {
            let mut damaged = bytes.clone();
            for value in [0, 1, 0x7F, 0xFF] {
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
    for number in ["0", "5", "19", "4294967295"] {
        for name in ["start", "lines", "length", "unchanged", "max_runs"] {
            let (before, rest) = EDIT.split_once(&format!("\"{name}\":")).unwrap();
            let end = rest.find([',', '}']).unwrap();
            let json = format!("{before}\"{name}\":{number}{}", &rest[end..]);
            let (_, answer, _) = call(&json, &edit_bytes());
            assert!(!answer.contains("panic"), "{json}: {answer}");
        }
    }
}
