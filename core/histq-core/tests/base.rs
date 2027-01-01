//! The rules of `base.rs`, with the cases of the Swift and the C# suite.

use histq_core::base::hosts::{HostingKind, is_usable_token, validated_host};
use histq_core::base::ids::{InvalidObjectId, is_object_id, object_id};
use histq_core::base::paths::{PathRules, is_safe_path};
use histq_core::base::redact::{cut_text, one_line, url_credentials};

#[test]
fn an_object_id_has_4_to_64_hex_digits() {
    for id in ["abcd", "ABCDEF0123456789", &"0".repeat(40), &"f".repeat(64)] {
        assert!(is_object_id(id), "{id}");
        assert_eq!(object_id(id), Ok(id));
    }
    for text in [
        "",
        "abc",
        "abcg",
        "HEAD",
        "-abcd",
        "abcd ",
        "\u{ff11}234",
        &"0".repeat(65),
    ] {
        assert!(!is_object_id(text), "{text}");
        assert_eq!(object_id(text), Err(InvalidObjectId));
    }
}

#[test]
fn a_safe_path_stays_in_the_worktree() {
    use PathRules::{Posix, Windows};
    let both = [
        "",
        "/abs",
        "a/../x",
        "..",
        ".",
        "a//b",
        "a/",
        "./a",
        ".git",
        ".Git/config",
        "sub/.git/hooks/x",
        ".g\u{200C}it",
        "\u{FEFF}.git",
        "a\0b",
    ];
    let windows = [
        r"\abs",
        r"C:\x",
        "c:/x",
        "C:foo",
        r"\\host\share\x",
        "//host/share/x",
        r"\\?\C:\x",
        r"\??\C:\x",
        r"a\..\x",
        r"a\..\..\x",
        r"sub\.git\hooks\x",
        ".git.",
        ".git ",
        "GIT~1",
        "git~2/hooks",
        "notes.txt:hidden",
        "a.txt::$DATA",
        "CON",
        "con.txt",
        "sub/Aux",
        "NUL.tar.gz",
        "COM1",
        "lpt9.log",
        "com\u{B9}",
        "CON .txt",
        "x.",
        "x ",
        "a|b",
        "a\u{1F}b",
    ];
    for path in both {
        assert!(!is_safe_path(path, Posix), "{path:?}");
    }
    for path in both.iter().chain(&windows) {
        assert!(!is_safe_path(path, Windows), "{path:?}");
    }
    let fine = [
        "README.md",
        "src/app.swift",
        "-rf",
        ".gitignore",
        ".github/workflows/x.yml",
        "git~x",
        "git~",
        "CONSOLE",
        "COM10",
        "a..b",
        "..a",
        "\u{e9}t\u{e9}/\u{4f60}",
    ];
    for path in fine {
        assert!(is_safe_path(path, Posix), "{path}");
        assert!(is_safe_path(path, Windows), "{path}");
    }
    assert!(is_safe_path(r"src\app.swift", Windows));
    for path in [r"a\..\x", "CON", "a:b", "x."] {
        assert!(is_safe_path(path, Posix), "{path}");
    }
}

#[test]
fn a_host_is_a_dns_name_with_an_optional_port() {
    let valid = |host| validated_host(host).unwrap();
    assert_eq!(valid("GitHub.com"), "github.com");
    assert_eq!(valid("ghe.Example_1.com:8443"), "ghe.example_1.com:8443");
    assert_eq!(valid(&"a".repeat(253)).len(), 253);
    for host in [
        "",
        ".a",
        "-a",
        "a b",
        "a/b",
        "u@a",
        "*.a",
        "a:",
        "a:0",
        "a:65536",
        "a:+1",
        "a:1:2",
        "a:99999999999",
        "[::1]",
        "\u{e9}.com",
        &"a".repeat(254),
    ] {
        assert_eq!(validated_host(host), None, "{host}");
    }
}

#[test]
fn a_token_is_printable_ascii() {
    assert!(is_usable_token("abc_123!~"));
    for token in ["", "a b", "a\nb", r"a\nb", "a\u{e9}", "a\u{7f}"] {
        assert!(!is_usable_token(token), "{token:?}");
    }
}

/// The names are in the users' `profiles.json`.
#[test]
fn a_hosting_kind_keeps_its_saved_name() {
    let names = HostingKind::ALL.map(HostingKind::raw_name);
    let saved = [
        "github",
        "gitlab",
        "bitbucketCloud",
        "bitbucketDataCenter",
        "azureDevOps",
    ];
    assert_eq!(names, saved);
    for kind in HostingKind::ALL {
        assert_eq!(HostingKind::from_raw_name(kind.raw_name()), Some(kind));
    }
    assert_eq!(HostingKind::from_raw_name("GitHub"), None);
}

#[test]
fn a_url_loses_its_user_part() {
    for (text, shown) in [
        ("", ""),
        ("https://u:p@h/x", "https://h/x"),
        ("https://token@h/x", "https://h/x"),
        ("https://u:p@ss@h/x", "https://h/x"),
        ("https://u:p/a@h/x", "https://h/x"),
        ("ssh://git@h:22/x and ftp://u@h", "ssh://h:22/x and ftp://h"),
        ("git@github.com:org/repo.git", "git@github.com:org/repo.git"),
        (
            "https://h/x user@mail and file:///a@b",
            "https://h/x user@mail and file:///a@b",
        ),
        // The user part may hold another scheme, and a refused `:///` does not hide what follows.
        ("a://b://u@h", "a://h"),
        (":///x://u@h", ":///x://h"),
        ("://u:p@h", "://h"),
        ("//u:p@h/x and //token@h/x", "//h/x and //h/x"),
        ("'//u:p/a@ss@h/x'", "'//h/x'"),
        ("//h/a@b //h/x a//b:c@d", "//h/a@b //h/x a//b:c@d"),
        // The number can be a port, so this one stays.
        ("//u:a@b/c@h/x //u:1/a@h", "//h/x //u:1/a@h"),
        ("//token@h/path@v2 //h:8080/a@b", "//h/path@v2 //h:8080/a@b"),
        (
            "url=//u:pw@h remote.origin.url=//u:p=/w@h/x url=u:p@h:x",
            "url=//h remote.origin.url=//h/x h:x",
        ),
        (r"C:\a@b:c C:/a@b:c", r"C:\a@b:c C:/a@b:c"),
        (
            "fatal: 'u:p@h.x:o/r.git' and u:p@ss/w@[::1]:r",
            "fatal: 'h.x:o/r.git' and [::1]:r",
        ),
        // A commit, a file in one, and what ssh says.
        (
            "HEAD:a@2x.png HEAD:a@b: x u@h: no 1:2 git@h:a@2x:b",
            "HEAD:a@2x.png HEAD:a@b: x u@h: no 1:2 git@h:a@2x:b",
        ),
        ("://@", "://"),
        // White space as .NET's `\s`: all of Unicode's.
        ("a://b\u{a0}c@d", "a://b\u{a0}c@d"),
        ("a://b\u{85}c@d", "a://b\u{85}c@d"),
        ("a://b\u{200b}c@d", "a://d"),
        (
            "fatal: 'https://u:p@h/' x\nhttps://v@h\r\n",
            "fatal: 'https://h/' x\nhttps://h\r\n",
        ),
    ] {
        assert_eq!(url_credentials(text), shown, "{text:?}");
        assert_eq!(url_credentials(shown), shown, "again: {text:?}");
    }
}

#[test]
fn one_line_has_nothing_that_moves_the_text_around_it() {
    let harmful = "a\nb\u{61C}c\u{200E}d\u{200F}e\u{202E}f\u{2066}g";
    assert_eq!(
        one_line(harmful),
        "a\u{FFFD}b\u{FFFD}c\u{FFFD}d\u{FFFD}e\u{FFFD}f\u{FFFD}g"
    );
}

#[test]
fn a_cut_text_loses_its_first_line() {
    assert_eq!(cut_text("r:s3cr/et@h\nhttps://u:p@h\n"), "https://h\n");
    assert_eq!(cut_text("s3cret@h\r\nnext"), "\nnext");
    assert_eq!(cut_text("s3cret@h\rnext"), "next");
    assert_eq!(cut_text("s3cret@h"), "");
}
