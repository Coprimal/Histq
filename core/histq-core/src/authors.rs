//! Who a commit names besides its author: the co-authors in its message, and which emails belong to an AI coding agent.

use std::collections::HashSet;

use crate::TextRules;
use crate::fuzzy::normalized;
use crate::shortcuts::lowercase;

/// The addresses that agents sign with, each with its agent. An agent is known by its email only, never by its name: a
/// person can be called Claude. The sources are each vendor's default trailer and the registry of
/// github.com/baiwumm/ai-commit-trailer (2026-12). Not here are the no-reply addresses of a whole company, such as
/// `noreply@google.com`, which other tools commit with too; JetBrains documents its own for Junie.
pub const AGENT_ADDRESSES: [(&str, &str); 17] = [
    ("noreply@anthropic.com", "claude"),
    ("noreply@openai.com", "codex"),
    ("cursoragent@cursor.com", "cursor"),
    ("copilot@github.com", "copilot"),
    ("noreply@cognition.ai", "devin"),
    ("windsurf@codeium.ai", "windsurf"),
    ("amp@ampcode.com", "amp"),
    ("aider@aider.chat", "aider"),
    ("noreply@opencode.ai", "opencode"),
    ("noreply@jetbrains.com", "junie"),
    ("noreply@kiro.dev", "kiro"),
    ("noreply@qwen.ai", "qwen"),
    ("noreply@cline.bot", "cline"),
    ("noreply@roocode.com", "roocode"),
    ("noreply@kilocode.ai", "kilocode"),
    ("noreply+goose@block.xyz", "goose"),
    ("openhands@all-hands.dev", "openhands"),
];

/// Behind the login, or behind `<id>+<login>`, in the address that GitHub gives an account.
pub const GITHUB_SUFFIX: &str = "@users.noreply.github.com";

/// The GitHub accounts of agents, in lowercase.
pub const AGENT_LOGINS: [(&str, &str); 12] = [
    ("claude[bot]", "claude"),
    ("chatgpt-codex-connector[bot]", "codex"),
    ("cursoragent", "cursor"),
    ("cursor[bot]", "cursor"),
    ("copilot", "copilot"),
    ("copilot-swe-agent[bot]", "copilot"),
    ("gemini-code-assist[bot]", "gemini"),
    ("google-labs-jules[bot]", "jules"),
    ("devin-ai-integration[bot]", "devin"),
    ("opencode-agent[bot]", "opencode"),
    ("trae-agent", "trae"),
    ("openhands-agent", "openhands"),
];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct CoAuthor<'a> {
    /// The email when the line has no name.
    pub name: &'a str,
    pub email: &'a str,
}

/// How much of a message is read.
#[derive(Clone, Copy, Debug)]
pub struct Limits {
    /// The first ones of the last paragraph.
    pub lines: Option<usize>,
    /// In UTF-16 units. A longer line is skipped.
    pub line_length: Option<usize>,
}

/// Those of the `Co-authored-by: Name <email>` lines in the last paragraph of `body`, where git looks for trailers too.
/// Each email comes once, whatever its case, and that of the author never.
pub fn co_authors<'a>(
    body: &'a str,
    author_email: &str,
    rules: TextRules,
    limits: Limits,
) -> Vec<CoAuthor<'a>> {
    let is_blank = |line: &&str| line.chars().all(char::is_whitespace);
    let lines = body.rsplit('\n').skip_while(is_blank);
    let paragraph: Vec<_> = lines.take_while(|line| !is_blank(line)).collect();
    let paragraph = paragraph.into_iter().rev();

    let key = |email: &str| normalized(&lowercase(email, rules), rules).into_owned();
    let mut seen = HashSet::from([key(trimmed(author_email, rules))]);
    let co_authors = paragraph
        .take(limits.lines.unwrap_or(usize::MAX))
        .filter(|line| {
            let line = line.strip_suffix('\r').unwrap_or(line);
            limits
                .line_length
                .is_none_or(|limit| line.encode_utf16().nth(limit).is_none())
        })
        .filter_map(|line| {
            let (token, value) = line.split_once(':')?;
            if !trimmed(token, rules).eq_ignore_ascii_case("co-authored-by") {
                return None;
            }
            let (open, close) = (value.rfind('<')?, value.rfind('>')?);
            let email = trimmed(value.get(open + 1..close)?, rules);
            let name = trimmed(&value[..open], rules);
            let name = if name.is_empty() { email } else { name };
            let is_new = !email.is_empty() && seen.insert(key(email));
            is_new.then_some(CoAuthor { name, email })
        });
    co_authors.collect()
}

/// Without the spaces and tabs around it.
fn trimmed(text: &str, rules: TextRules) -> &str {
    text.trim_matches(|one: char| match one {
        // Whitespace that is no space.
        '\n'..='\r' | '\u{85}' | '\u{2028}' | '\u{2029}' => false,
        // For Foundation a space.
        '\u{200B}' => rules == TextRules::Canonical,
        _ => one.is_whitespace(),
    })
}
