//! The calls on markdown, byte for byte as `histq_core.h` describes them. What the HTML holds is tested in histq-core.

use std::slice;

use histq_ffi::{HcMessage, hc_call, hc_free};

/// The status, the JSON and the bytes of the reply.
fn call(json: &str, bytes: &[u8]) -> (i32, String, String) {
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
            0 => String::new(),
            _ => String::from_utf8(slice::from_raw_parts(pointer, length).to_vec()).unwrap(),
        };
        let json = copy(reply.json, reply.json_len);
        let bytes = copy(reply.bytes, reply.bytes_len);
        hc_free(&raw mut reply);
        (status, json, bytes)
    }
}

#[track_caller]
fn check(json: &str, bytes: &str, reply: &str, reply_bytes: &str) {
    let expected = (0, reply.to_string(), reply_bytes.to_string());
    assert_eq!(call(json, bytes.as_bytes()), expected, "{json}");
}

const SUGGESTION: &str = "```suggestion:-1+2\né <b>\n```";

#[test]
fn the_messages_keep_their_shape() {
    check(
        r#"{"markdown.html":{"text":[0,10]}}"#,
        "é <b> @me",
        "",
        "<p>é &lt;b&gt; @me</p>\n",
    );
    let request = r#"{"markdown.html":{"text":[4,18],"mentions_at":"https:\/\/h","origin":"https://o","suggestions_from":[]}}"#;
    check(
        request,
        "old\n@me [x](/p) é <b>",
        "",
        "<p><a class=\"mention\" href=\"https://h/me\">@me</a> <a href=\"https://o/p\">x</a> é &lt;b&gt;</p>\n",
    );
    let request = r#"{"markdown.html":{"text":[0,0],"mentions_at":null,"origin":null}}"#;
    check(request, "", "", "");

    // Two blocks: the old lines of the second one only.
    let text = format!("{SUGGESTION}\n{SUGGESTION}");
    let request = format!(
        r#"{{"markdown.html":{{"text":[0,{}],"suggestions_from":[null,[{},3]]}}}}"#,
        text.len(),
        text.len()
    );
    let head = "<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change</div>";
    let add = "<div class=\"add\">é &lt;b&gt;</div></div>\n";
    let html = format!("{head}{add}{head}<div class=\"del\">&amp;é</div>{add}");
    check(&request, &format!("{text}&é"), "", &html);

    check(
        r#"{"markdown.suggestions":{}}"#,
        SUGGESTION,
        r#"{"suggestions":[{"above":1,"below":2,"lines":["é <b>"]}]}"#,
        "",
    );
    check(
        r#"{"markdown.suggestions":{}}"#,
        "",
        r#"{"suggestions":[]}"#,
        "",
    );
    check(
        r#"{"markdown.removing_suggestions":{}}"#,
        &format!("a\r\n{SUGGESTION}\r\né"),
        "",
        "a\r\né",
    );
}

#[test]
fn a_wrong_message_is_an_error() {
    let field = r#"{"kind":"invalid_message","fields":{"field":"bytes"}}"#;
    for (json, bytes) in [
        (r#"{"markdown.html":{"text":[0,3]}}"#, &b"ab"[..]),
        (
            r#"{"markdown.html":{"text":[18446744073709551615,2]}}"#,
            b"ab",
        ),
        (r#"{"markdown.html":{"text":[0,1]}}"#, b"\xFF"),
        (
            r#"{"markdown.html":{"text":[0,1],"suggestions_from":[[1,9]]}}"#,
            b"ab",
        ),
        (
            r#"{"markdown.html":{"text":[0,1],"suggestions_from":[[1,1]]}}"#,
            b"a\xFF",
        ),
        (r#"{"markdown.suggestions":{}}"#, b"\xC3"),
        (r#"{"markdown.removing_suggestions":{}}"#, b"\xC3"),
    ] {
        let expected = (1, field.to_string(), String::new());
        assert_eq!(call(json, bytes), expected, "{json}");
    }
    for json in [
        r#"{"markdown.html":{}}"#,
        r#"{"markdown.html":{"text":[0,0],"mention_at":"x"}}"#,
        r#"{"markdown.suggestions":{"text":[0,0]}}"#,
    ] {
        let (status, error, _) = call(json, b"");
        assert_eq!(status, 1, "{json}");
        assert!(error.starts_with(r#"{"kind":"invalid_message""#), "{error}");
    }
}
