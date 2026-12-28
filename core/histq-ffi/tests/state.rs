//! The calls on workspace files, byte for byte as `histq_core.h` describes them: Swift and C# write and read these by
//! hand.

use std::slice;

use histq_ffi::{HcMessage, hc_call, hc_free};

/// The status and the JSON of the reply.
fn call(json: &[u8], bytes: &[u8]) -> (i32, String) {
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
        let json = slice::from_raw_parts(reply.json, reply.json_len).to_vec();
        hc_free(&raw mut reply);
        (status, String::from_utf8(json).unwrap())
    }
}

const ID: &str = "0D2A6B7C-1111-4222-8333-444455556666";
const NEEDS_NOTHING: &str = r#""is_repository":[],"real_path":[],"link_target":[]"#;

fn file(tabs: &str) -> String {
    format!(
        r#"{{"version":1,"windows":[{{"id":"{ID}","tabs":[{tabs}]}}],"repos":[],"profiles":[]}}"#
    )
}

#[test]
fn a_file_is_read_or_refused_without_a_word_of_it() {
    let read = |file: &[u8]| call(br#"{"workspace.read":{}}"#, file);
    let known = file(r#"{"path":"app"}"#);
    let reply = |is_lossless| format!(r#"{{"file":{known},"lossless":{is_lossless}}}"#);
    assert_eq!(read(known.as_bytes()), (0, reply(true)));
    let newer = file(r#"{"path":"app","badge":"beta"}"#);
    assert_eq!(read(newer.as_bytes()), (0, reply(false)));

    let undecodable = r#"{"kind":"undecodable","fields":{}}"#;
    let version = r#"{"kind":"unsupported_version","fields":{"version":2}}"#;
    for (file, error) in [
        (br#"{"version":2,"tiles":["secret"]}"#.as_slice(), version),
        (br#"{"version":1,"windows":"secret"}"#, undecodable),
        (b"", undecodable),
        (b"\0", undecodable),
        (b"{\"version\":1,\"windows\":\"\xFF\"}", undecodable),
    ] {
        assert_eq!(read(file), (1, error.into()));
    }
}

#[test]
fn the_host_answers_and_calls_again() {
    let file = file(r#"{"path":"../app","home":"~/app"}"#);
    let ask = |answers: &str| {
        let place = r#"{"file":"/ws/team.histqws","home":"/home","rules":"posix"}"#;
        let request = format!(r#"{{"file":{file},"place":{place},"answers":{{{answers}}}}}"#);
        call(
            format!(r#"{{"workspace.resolve":{request}}}"#).as_bytes(),
            b"",
        )
    };
    let needs = |question: &str| {
        let kind = question.split_once('[').unwrap().0;
        let needs = NEEDS_NOTHING.replace(&format!("{kind}[]"), question);
        (0, format!(r#"{{"needs":{{{needs}}}}}"#))
    };
    let link = r#""link_target":{"/ws/team.histqws":null}"#;
    assert_eq!(ask(""), needs(r#""link_target":["/ws/team.histqws"]"#));
    assert_eq!(ask(link), needs(r#""is_repository":["/app"]"#));
    let no = format!(r#"{link},"is_repository":{{"/app":false}}"#);
    assert_eq!(ask(&no), needs(r#""is_repository":["/home/app"]"#));

    let done = |path: &str, missing: &str| {
        let original = r#"{"path":"../app","home":"~/app"}"#;
        let windows = format!(r#"[{{"id":"{ID}","tabs":[{{"path":"{path}"}}]}}]"#);
        let rest = format!(
            r#""carried":{{}},"originals":{{"{path}":{original}}},"repo_order":[],"profile_order":[]"#
        );
        let done = format!(r#""windows":{windows},"views":{{}},"missing":[{missing}],{rest}"#);
        (0, format!(r#"{{"done":{{{done}}}}}"#))
    };
    let yes = format!(r#"{link},"is_repository":{{"/app":true}}"#);
    assert_eq!(ask(&yes), done("/app", ""));
    let last = format!(r#"{no},"is_last":true"#);
    assert_eq!(ask(&last), done("/home/app", r#""/home/app""#));
}

#[test]
fn a_file_is_built_and_saved_elsewhere() {
    let ask = |name: &str, fields: &str, rules: &str| {
        let place = format!(r#"{{"file":"C:\\ws\\a.histqws","home":"C:\\me","rules":"{rules}"}}"#);
        let fields = format!(r#"{fields},"place":{place},"answers":{{"is_last":true}}"#);
        call(
            format!(r#"{{"workspace.{name}":{{{fields}}}}}"#).as_bytes(),
            b"",
        )
    };
    let live = concat!(
        r#""live":{"windows":[{"id":"0D2A6B7C-1111-4222-8333-444455556666","#,
        r#""tabGroups":[{"id":"0D2A6B7C-1111-4222-8333-444455556666","color":2}],"#,
        r#""tabs":[{"path":"c:\\WS\\app","tabGroup":"0D2A6B7C-1111-4222-8333-444455556666"}]}],"#,
        r#""views":{"C:\\ws\\app":{"hideStale":true}},"profiles":[],"carried":{},"originals":{},"#,
        r#""repo_order":[],"profile_order":[]}"#
    );
    let group = format!(r#"[{{"id":"{ID}","color":2}}]"#);
    let tabs = format!(r#"[{{"path":"app","home":"C:\\WS\\app","group":"{ID}"}}]"#);
    let view = r#"{"hidden":[],"solo":[],"pinned":[],"hideStale":true}"#;
    let repos = format!(r#"[{{"path":"app","home":"C:\\ws\\app","view":{view}}}]"#);
    let windows = format!(r#"[{{"id":"{ID}","tabGroups":{group},"tabs":{tabs}}}]"#);
    let done =
        format!(r#"{{"done":{{"version":1,"windows":{windows},"repos":{repos},"profiles":[]}}}}"#);
    assert_eq!(ask("build", live, "windows"), (0, done));

    let old = concat!(
        r#""originals":{"C:\\gone":{"path":"x","home":"~/x"},"C:\\app":{"path":"y"}},"#,
        r#""carried":{"C:\\ws\\lost":{"path":"z"}},"missing":["c:\\gone"]"#
    );
    let done = concat!(
        r#"{"done":{"originals":{"C:\\gone":{"path":"../gone","home":"~/x"}},"#,
        r#""carried":{"C:\\ws\\lost":{"path":"lost"}}}}"#
    );
    assert_eq!(ask("rebase", old, "windows"), (0, done.into()));
    // The rules have one spelling.
    assert_eq!(ask("rebase", old, "Windows").0, 1);
}

#[test]
fn a_wrong_message_is_an_error() {
    let place = r#""place":{"file":"/a","home":"/","rules":"posix"}"#;
    let request = |answers: &str| {
        let fields = format!(r#""file":{},{place},"answers":{answers}"#, file("{}"));
        format!(r#"{{"workspace.resolve":{{{fields}}}}}"#).into_bytes()
    };
    assert_eq!(call(&request(r#"{"link_target":{"/a":null}}"#), b"").0, 0);
    // Without the error a host that misspells one would answer forever.
    let mut wrong = vec![request(r#"{"link_targets":{}}"#)];
    for byte in *b"\0\xFF" {
        for at in [0, 25, 60] {
            let mut damaged = request("{}");
            damaged[at] = byte;
            wrong.push(damaged);
        }
    }
    for request in wrong {
        let (status, error) = call(&request, b"");
        assert_eq!(status, 1);
        assert!(
            error.starts_with(r#"{"kind":"invalid_message","fields":{"column":"#),
            "{error}"
        );
    }
}
