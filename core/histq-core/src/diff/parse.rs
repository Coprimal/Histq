//! Takes the output of `git diff` and `git diff-tree -p` apart, without a copy.
//!
//! The lines of a hunk are counted by its header, so a removed line `-- a/x` never passes for the header of a file.

use std::borrow::Cow;

use memchr::{memchr, memchr_iter};

use super::{Change, FileDiff, Hunk, Line, LineKind, LineRange, quoting};

const HUNK: &[u8] = b"@@";
const DIFF: &[u8] = b"diff ";
const BINARY: [&[u8]; 2] = [b"Binary files ", b"GIT binary patch"];

/// The files of a diff. What stands before the first one is skipped. `ignores_whitespace`: git got `-w`.
pub fn parse(output: &[u8], ignores_whitespace: bool) -> Vec<FileDiff<'_>> {
    let mut lines = Lines::new(output);
    let mut files = Vec::new();
    while let Some(line) = lines.line {
        if let Some(paths) = line.strip_prefix(b"diff --git ") {
            let paths = quoting::header_names(paths);
            files.push(parse_file(&mut lines, paths, false, ignores_whitespace));
        } else if let Some(path) = line
            .strip_prefix(b"diff --cc ")
            .or_else(|| line.strip_prefix(b"diff --combined "))
        {
            let path = quoting::name(path);
            let paths = Some([path.clone(), path]);
            files.push(parse_file(&mut lines, paths, true, ignores_whitespace));
        } else {
            lines.advance();
        }
    }
    files
}

/// The hunks of a patch without the header of a file, as code hosts give it. What stands before each one is skipped.
pub fn parse_hunks(patch: &[u8]) -> Vec<Hunk<'_>> {
    let mut lines = Lines::new(patch);
    let mut hunks = Vec::new();
    while let Some(line) = lines.line {
        if !line.starts_with(HUNK) {
            lines.advance();
            continue;
        }
        let Some(hunk) = parse_hunk(&mut lines) else {
            break;
        };
        hunks.push(hunk);
    }
    hunks
}

/// A text line by line.
struct Lines<'a> {
    text: &'a [u8],
    /// Without its line feed; `None` at the end.
    line: Option<&'a [u8]>,
    /// Where it starts, and where the next one does.
    at: usize,
    next: usize,
}

impl<'a> Lines<'a> {
    fn new(text: &'a [u8]) -> Self {
        let mut lines = Self {
            text,
            line: None,
            at: 0,
            next: 0,
        };
        lines.advance();
        lines
    }

    fn advance(&mut self) {
        self.at = self.next;
        let rest = &self.text[self.at..];
        let end = memchr(b'\n', rest);
        self.line = (!rest.is_empty()).then(|| &rest[..end.unwrap_or(rest.len())]);
        self.next = end.map_or(self.text.len(), |end| self.at + end + 1);
    }
}

/// The file whose `diff ...` is the current line. `paths` are those it names.
fn parse_file<'a>(
    lines: &mut Lines<'a>,
    paths: Option<[Cow<'a, [u8]>; 2]>,
    is_combined: bool,
    ignores_whitespace: bool,
) -> FileDiff<'a> {
    let mut file = FileDiff {
        change: Change::Modified,
        old_path: None,
        new_path: None,
        old_mode: None,
        new_mode: None,
        similarity: None,
        is_binary: false,
        is_combined,
        ignores_whitespace,
        header: b"",
        hunks: Vec::new(),
    };
    let (mut old_name, mut new_name, mut renamed_from, mut renamed_to) = (None, None, None, None);
    let start = lines.at;
    lines.advance();
    while let Some(line) = lines.line {
        file.is_binary = BINARY.iter().any(|start| line.starts_with(start));
        if file.is_binary || line.starts_with(HUNK) || line.starts_with(DIFF) {
            break;
        }
        lines.advance();
        let after = |key: &str| line.strip_prefix(key.as_bytes());
        if let Some(mode) = after("old mode ") {
            file.old_mode = Some(mode);
        } else if let Some(mode) = after("new mode ") {
            file.new_mode = Some(mode);
        } else if let Some(mode) = after("new file mode ") {
            file.change = Change::Added;
            file.new_mode = Some(mode);
        } else if let Some(mode) = after("deleted file mode ") {
            file.change = Change::Deleted;
            file.old_mode = Some(mode);
        } else if let Some(path) = after("rename from ") {
            file.change = Change::Renamed;
            renamed_from = Some(quoting::name(path));
        } else if let Some(path) = after("copy from ") {
            file.change = Change::Copied;
            renamed_from = Some(quoting::name(path));
        } else if let Some(path) = after("rename to ").or_else(|| after("copy to ")) {
            renamed_to = Some(quoting::name(path));
        } else if let Some(score) = after("similarity index ") {
            file.similarity = percent(score);
        } else if let Some(path) = after("--- ") {
            old_name = quoting::patch_name(path, b"a/");
        } else if let Some(path) = after("+++ ") {
            new_name = quoting::patch_name(path, b"b/");
        }
    }
    file.header = &lines.text[start..lines.at];

    if file.is_binary {
        // What follows can be the binary patch itself.
        while lines.line.is_some_and(|line| !line.starts_with(DIFF)) {
            lines.advance();
        }
    }
    while lines.line.is_some_and(|line| line.starts_with(HUNK)) {
        let hunk = if is_combined {
            parse_combined_hunk(lines)
        } else {
            parse_hunk(lines)
        };
        let Some(hunk) = hunk else {
            break;
        };
        file.hunks.push(hunk);
    }

    // Only the first line has the path of a file that is binary, empty or has no other change than its mode.
    let [old_path, new_path] = paths.map_or([None, None], |paths| paths.map(Some));
    if is_combined {
        (file.old_path, file.new_path) = (old_path, new_path);
    } else {
        file.old_path = renamed_from.or(old_name).or(old_path);
        file.new_path = renamed_to.or(new_name).or(new_path);
    }
    match file.change {
        Change::Added => file.old_path = None,
        Change::Deleted => file.new_path = None,
        Change::Modified | Change::Renamed | Change::Copied => {}
    }
    file
}

/// `None` when the current line is no header of a hunk. A `\` line says that the one before it has no line feed.
fn parse_hunk<'a>(lines: &mut Lines<'a>) -> Option<Hunk<'a>> {
    let (mut hunk, _) = hunk_header(lines.line?, false)?;
    lines.advance();
    let (LineRange { start: old, count }, new) = (hunk.old, hunk.new);
    let (mut old_line, mut old_left) = (old, count);
    let (mut new_line, mut new_left) = (new.start, new.count);
    while let Some(line) = lines.line {
        let (kind, content) = match line.split_first() {
            Some((b'\\', _)) => {
                mark_last(&mut hunk.lines);
                lines.advance();
                continue;
            }
            // With `diff.suppressBlankEmpty` an empty line has no prefix.
            None => (LineKind::Context, line),
            Some((b' ', content)) => (LineKind::Context, content),
            Some((b'-', content)) => (LineKind::Removed, content),
            Some((b'+', content)) => (LineKind::Added, content),
            Some(_) => break,
        };
        let (is_old, is_new) = (kind != LineKind::Added, kind != LineKind::Removed);
        if (is_old && old_left <= 0) || (is_new && new_left <= 0) {
            break;
        }
        hunk.lines.push(Line {
            kind,
            content,
            old_line: is_old.then_some(old_line),
            new_line: is_new.then_some(new_line),
            no_newline: false,
            markers: b"",
        });
        // No number passes the end of its range, which fits.
        if is_old {
            old_line += 1;
            old_left -= 1;
        }
        if is_new {
            new_line += 1;
            new_left -= 1;
        }
        lines.advance();
    }
    Some(hunk)
}

/// The same for `@@@ -1,3 -1,3 +1,4 @@@`, whose lines have a prefix for each parent. It ends at the first line without
/// them.
fn parse_combined_hunk<'a>(lines: &mut Lines<'a>) -> Option<Hunk<'a>> {
    let (mut hunk, parents) = hunk_header(lines.line?, true)?;
    lines.advance();
    let (mut old_line, mut new_line) = (hunk.old.start, hunk.new.start);
    while let Some(line) = lines.line {
        if line.starts_with(b"\\") {
            mark_last(&mut hunk.lines);
            lines.advance();
            continue;
        }
        let Some((markers, content)) = line.split_at_checked(parents) else {
            break;
        };
        if !markers.iter().all(|marker| b" +-".contains(marker)) {
            break;
        }
        let kind = if markers.contains(&b'-') {
            LineKind::Removed
        } else if markers.contains(&b'+') {
            LineKind::Added
        } else {
            LineKind::Context
        };
        let is_new = kind != LineKind::Removed;
        // A line that only other parents had was not in the first one either.
        let is_old = markers[0] == b'-' || (is_new && markers[0] == b' ');
        hunk.lines.push(Line {
            kind,
            content,
            old_line: is_old.then_some(old_line),
            new_line: is_new.then_some(new_line),
            no_newline: false,
            markers,
        });
        // The counts of the header do not bound these lines.
        old_line = old_line.saturating_add(is_old.into());
        new_line = new_line.saturating_add(is_new.into());
        lines.advance();
    }
    Some(hunk)
}

fn mark_last(lines: &mut [Line<'_>]) {
    if let Some(line) = lines.last_mut() {
        line.no_newline = true;
    }
}

/// A hunk still without lines, and how many parents it has. Around its ranges stand one `@` more than that. The line
/// starts with two of them.
fn hunk_header(line: &[u8], is_combined: bool) -> Option<(Hunk<'_>, usize)> {
    let count = line.iter().take_while(|&&byte| byte == b'@').count();
    if is_combined != (count > 2) {
        return None;
    }
    let (marker, rest) = line.split_at(count);
    let rest = rest.strip_prefix(b" ")?;
    let is_end = |&at: &usize| rest[at + 1..].starts_with(marker);
    let end = memchr_iter(b' ', rest).find(is_end)?;
    let (fields, section) = (&rest[..end], &rest[end + 1 + count..]);

    let mut fields = fields
        .split(|&byte| byte == b' ')
        .filter(|field| !field.is_empty());
    let mut ranges = Vec::new();
    for _ in 1..count {
        ranges.push(range(fields.next()?.strip_prefix(b"-")?)?);
    }
    let new = range(fields.next()?.strip_prefix(b"+")?)?;
    if fields.next().is_some() {
        return None;
    }
    let hunk = Hunk {
        old: ranges[0],
        new,
        section: section.strip_prefix(b" ").unwrap_or(section),
        lines: Vec::new(),
    };
    Some((hunk, count - 1))
}

/// `1,3`, or `1` for `1,1`. `None` when a number or the end of the range does not fit.
fn range(field: &[u8]) -> Option<LineRange> {
    let mut numbers = field.split(|&byte| byte == b',');
    let start = integer(numbers.next()?)?;
    let count = numbers.next().map_or(Some(1), integer)?;
    start.checked_add(count)?;
    Some(LineRange { start, count })
}

fn percent(mut score: &[u8]) -> Option<i32> {
    while let [b'%', rest @ ..] | [rest @ .., b'%'] = score {
        score = rest;
    }
    integer(score)
}

/// Decimal digits, with or without a sign.
fn integer(digits: &[u8]) -> Option<i32> {
    str::from_utf8(digits).ok()?.parse().ok()
}
