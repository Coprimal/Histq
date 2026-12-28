//! The co-authors of hostile messages.

use histq_core::TextRules;
use histq_core::authors::{AGENT_ADDRESSES, AGENT_LOGINS, Limits, co_authors};

const ALL: Limits = Limits {
    lines: None,
    line_length: None,
};

fn emails(body: &str, author: &str, rules: TextRules, limits: Limits) -> String {
    let found = co_authors(body, author, rules, limits).into_iter();
    let found = found.map(|co_author| format!("{}={}", co_author.name, co_author.email));
    found.collect::<Vec<_>>().join(" ")
}

#[test]
fn only_the_trailers_of_the_last_paragraph_count() {
    for (body, expected) in [
        ("", ""),
        ("Co-authored-by: A <a>\n\ntext", ""),
        (
            "x\n\u{3000}\n CO-Authored-By\u{a0}: A <a>\r\nco-authored-by:<b>\nother: C <c>\n \t\n\n",
            "A=a b=b",
        ),
        // The last pair counts, and only when it is one.
        (
            "Co-authored-by: <x> > A <y <a>\nCo-authored-by: > <\nCo-authored-by: A <>",
            "<x> > A <y=a",
        ),
        // Each once, and never the author.
        (
            "Co-authored-by: A <a@B>\nCo-authored-by: B <A@b>\nCo-authored-by: C < Me@x >",
            "A=a@B",
        ),
    ] {
        for rules in [TextRules::Canonical, TextRules::Ordinal] {
            assert_eq!(emails(body, " mE@X ", rules, ALL), expected, "{body:?}");
        }
    }
    // Two spellings of one letter are one email for the Mac only.
    let body = "Co-authored-by: A <\u{e9}>\nCo-authored-by: B <e\u{301}>";
    assert_eq!(
        emails(body, "", TextRules::Canonical, ALL),
        "A=\u{e9}",
        "{body}"
    );
    let both = "A=\u{e9} B=e\u{301}";
    assert_eq!(emails(body, "", TextRules::Ordinal, ALL), both);
}

#[test]
fn a_long_message_is_read_up_to_its_limits() {
    let limits = Limits {
        lines: Some(2),
        line_length: Some(20),
    };
    // 21 UTF-16 units, then 20 without the end of the line.
    let long = "Co-authored-by: \u{1f600}<a>";
    let body = format!("{long}\nCo-authored-by: b<b>\r\nCo-authored-by: <c>");
    assert_eq!(emails(&body, "", TextRules::Ordinal, limits), "b=b");
}

#[test]
fn the_emails_of_agents_are_in_lowercase() {
    for (email, _) in AGENT_ADDRESSES.iter().chain(&AGENT_LOGINS) {
        assert_eq!(*email, email.to_lowercase());
    }
}
