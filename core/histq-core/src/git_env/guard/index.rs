//! Reads the names in a git index, which git looks at as they are written there.
//!
//! Git itself lets no name in that leads out of the worktree, but it does not check those of one that somebody made
//! by hand. The format is that of `gitformat-index` and of git's own reader (`read-cache.c`, `split-index.c`, `dir.c`).
//! What git would read in another way than this is refused, and so is everything that does not end where it should.

use std::collections::HashMap;
use std::sync::Mutex;
use std::time::{Duration, SystemTime};

use memchr::memchr;

use crate::base::paths::is_dot_git;
use crate::git_env::signature::{Signature, look};
use crate::process::lock;

/// Where an entry has its mode and its object, after the times and the size.
const MODE: usize = 24;
const OBJECT: usize = 40;
const SPARSE_FOLDER: u32 = 0o040_000;
const SUBMODULE: u32 = 0o160_000;
/// The part of a mode by which git knows a submodule. A sparse folder it only knows by the whole.
const KIND: u32 = 0o170_000;
/// What has an `EOIE` in front of its content, and that content as git looks for it, also with SHA-256.
const HEADER: usize = 8;
const END: usize = 4 + 20;

/// Why an index is refused: for a name in it, or because it cannot be read for certain.
pub(super) type Refusal = Option<String>;

/// The end of the name of its shared index, when it has one, and whether there may be a submodule in this one. `hash`
/// is the length of a hash. A file that git reads no name of has neither.
pub(super) fn read(content: &[u8], hash: usize) -> Result<(Option<String>, bool), Refusal> {
    let is_read = content.len() >= 12 + hash
        && content.starts_with(b"DIRC")
        && matches!(number(content, 4), Some(2..=4));
    if !is_read {
        return Ok((None, false));
    }
    let content = &content[..content.len() - hash];
    let is_compressed = number(content, 4) == Some(4);
    let count = number(content, 8).ok_or(None)?;

    let mut at = 12;
    let mut previous = Vec::new();
    let (mut has_unnamed, mut has_submodule) = (false, false);
    // Where git can start to read; `None` for an entry whose name needs the one before it.
    let mut starts = Vec::new();
    for _ in 0..count {
        let entry = Entry::read(content, at, hash).ok_or(None)?;
        let mode = number(content, at + MODE);
        let is_folder = mode == Some(SPARSE_FOLDER);
        has_submodule |= is_folder || mode.is_some_and(|mode| mode & KIND == SUBMODULE);
        let mut start = Some(at);
        let name = if is_compressed {
            let (removed, rest) = varint(content, entry.name).ok_or(None)?;
            // In the first one git takes no notice of it.
            if !starts.is_empty() {
                let kept = previous.len().checked_sub(removed).ok_or(None)?;
                previous.truncate(kept);
            }
            start = start.filter(|_| previous.is_empty());
            let added = text(content, rest).ok_or(None)?;
            previous.extend_from_slice(added);
            at = rest + added.len() + 1;
            &previous[..]
        } else {
            let name = text(content, entry.name).ok_or(None)?;
            at += (entry.name - at + name.len() + 8) & !7;
            name
        };
        starts.push(start);
        if entry.length != 0xFFF && entry.length != name.len() {
            return Err(None);
        }
        has_unnamed |= name.is_empty();
        let path = name.strip_suffix(b"/").filter(|_| is_folder);
        if !name.is_empty() && !is_inside(path.unwrap_or(name)) {
            return Err(shown(name));
        }
    }

    let end = at;
    let mut shared = None;
    let mut last = None;
    while at < content.len() {
        let size = number(content, at + 4).ok_or(None)? as usize;
        let kind = &content[at..at + 4];
        let data = content[at + HEADER..].get(..size).ok_or(None)?;
        match kind {
            b"link" => {
                let base = data.get(..hash).ok_or(None)?;
                let name: String = base.iter().map(|byte| format!("{byte:02x}")).collect();
                if base.iter().any(|byte| *byte != 0) && shared.replace(name).is_some() {
                    return Err(None);
                }
            }
            b"UNTR" => untracked(data, hash)?,
            // With several threads git trusts these two.
            b"EOIE" if number(data, 0) != Some(end as u32) => return Err(None),
            b"IEOT" if !is_table_right(data, &starts) => return Err(None),
            _ => {}
        }
        last = Some(at);
        at += HEADER + size;
    }
    // Git looks for this one from the end of the file, also inside of another extension.
    if let Some(start) = content.len().checked_sub(HEADER + END)
        && content[start..].starts_with(b"EOIE")
        && last != Some(start)
    {
        return Err(None);
    }
    // One of a split index only says that an entry of the shared one looks different.
    if at != content.len() || (has_unnamed && shared.is_none()) {
        return Err(None);
    }
    Ok((shared, has_submodule))
}

/// What stands in front of a name.
struct Entry {
    /// `0xFFF` for any longer one.
    length: usize,
    /// Where it starts, or in a compressed index the number in front of it.
    name: usize,
}

impl Entry {
    fn read(content: &[u8], at: usize, hash: usize) -> Option<Self> {
        let flags = at + OBJECT + hash;
        let word = |at| Some(u16::from_be_bytes(*content.get(at..)?.first_chunk()?));
        let first = word(flags)?;
        let is_extended = first & 0x4000 != 0;
        // Git knows two of them.
        if is_extended && word(flags + 2)? & !0x6000 != 0 {
            return None;
        }
        Some(Self {
            length: usize::from(first & 0xFFF),
            name: flags + if is_extended { 4 } else { 2 },
        })
    }
}

/// Whether git reads the same entries when it starts at those the table names, each time as if none was before.
fn is_table_right(data: &[u8], starts: &[Option<usize>]) -> bool {
    let mut next = 0;
    let blocks = data.get(4..).map(|data| data.as_chunks::<8>());
    let Some((blocks, [])) = blocks.filter(|_| number(data, 0) == Some(1)) else {
        return false;
    };
    for block in blocks {
        let [start, count] = [0, 4].map(|at| number(block, at).map(|number| number as usize));
        if count != Some(0) && (start.is_none() || starts.get(next) != Some(&start)) {
            return false;
        }
        next += count.unwrap_or_default();
    }
    blocks.is_empty() || next == starts.len()
}

/// The names in an untracked cache, of folders and of what is untracked there. What follows them holds none.
fn untracked(data: &[u8], hash: usize) -> Result<(), Refusal> {
    let (length, start) = varint(data, 0).ok_or(None)?;
    // How two files look, the flags and two hashes.
    let ignored = start.checked_add(length).ok_or(None)? + 2 * 36 + 4 + 2 * hash;
    let mut at = ignored + text(data, ignored).ok_or(None)?.len() + 1;
    // The last byte is only its end.
    if at + 1 == data.len() {
        return Ok(());
    }
    let mut count;
    (count, at) = varint(data, at).ok_or(None)?;
    let mut pending = usize::from(count > 0);
    let mut is_top = true;
    while pending > 0 {
        let (names, folders);
        (names, at) = varint(data, at).ok_or(None)?;
        (folders, at) = varint(data, at).ok_or(None)?;
        count = count.checked_sub(1).ok_or(None)?;
        pending = (pending - 1).checked_add(folders).ok_or(None)?;
        let mut name = text(data, at).ok_or(None)?;
        // That of the top is empty.
        if !(is_top && name.is_empty()) && !is_inside(name) {
            return Err(shown(name));
        }
        is_top = false;
        at += name.len() + 1;
        for _ in 0..names {
            name = text(data, at).ok_or(None)?;
            // That of a folder ends with one.
            if !is_inside(name.strip_suffix(b"/").unwrap_or(name)) {
                return Err(shown(name));
            }
            at += name.len() + 1;
        }
    }
    if count == 0 { Ok(()) } else { Err(None) }
}

/// Whether the paths in `MERGE_RR` stay in the worktree. In front of each stand a hash and which of its variants it is.
pub(super) fn read_conflicts(content: &[u8], hash: usize) -> Result<(), Refusal> {
    let content = content.strip_suffix(b"\0").unwrap_or(content);
    if content.is_empty() {
        return Ok(());
    }
    for record in content.split(|byte| *byte == 0) {
        let tab = memchr(b'\t', record).ok_or(None)?;
        let (id, path) = (&record[..tab], &record[tab + 1..]);
        let (id, variant) = id.split_at_checked(2 * hash).ok_or(None)?;
        let is_variant = match variant.split_first() {
            Some((b'.', number)) => !number.is_empty() && number.iter().all(u8::is_ascii_digit),
            Some(_) => false,
            None => true,
        };
        if !is_variant || !id.iter().all(u8::is_ascii_hexdigit) {
            return Err(None);
        }
        if !is_inside(path) {
            return Err(shown(path));
        }
    }
    Ok(())
}

/// Whether `name` stays in the worktree as Windows reads it, whatever else is wrong with it: git in WSL lets in names
/// such as `aux.c`, `x.` or `a/b:c`, and it may be no text at all.
pub(super) fn is_inside(name: &[u8]) -> bool {
    let is_separator = |byte: &u8| matches!(byte, b'/' | b'\\');
    let first = name.split(is_separator).next().unwrap_or_default();
    // Any single letter can be a drive.
    let drive = memchr(b':', first).map(|end| String::from_utf8_lossy(&first[..end]));
    drive.is_none_or(|drive| drive.chars().count() > 1) && name.split(is_separator).all(is_plain)
}

/// Whether Windows reads `part` as a name, and not as `.`, `..` or the git folder. It drops dots and spaces at the end,
/// and a colon starts the name of a stream.
fn is_plain(part: &[u8]) -> bool {
    let part = &part[..memchr(b':', part).unwrap_or(part.len())];
    let end = part.iter().rposition(|byte| !matches!(byte, b'.' | b' '));
    let Some(end) = end else {
        return false;
    };
    let part = &part[..=end];
    let is_short = part.split_at_checked(4).is_some_and(|(name, number)| {
        name.eq_ignore_ascii_case(b"git~")
            && !number.is_empty()
            && number.iter().all(u8::is_ascii_digit)
    });
    !is_short && !str::from_utf8(part).is_ok_and(is_dot_git)
}

fn shown(name: &[u8]) -> Refusal {
    Some(String::from_utf8_lossy(name).into_owned())
}

fn number(data: &[u8], at: usize) -> Option<u32> {
    Some(u32::from_be_bytes(*data.get(at..)?.first_chunk()?))
}

/// What stands from `at` to the next NUL.
fn text(data: &[u8], at: usize) -> Option<&[u8]> {
    let data = data.get(at..)?;
    Some(&data[..memchr(0, data)?])
}

/// A number as git packs it, and where it ends.
fn varint(data: &[u8], mut at: usize) -> Option<(usize, usize)> {
    let mut value = 0_usize;
    loop {
        let byte = *data.get(at)?;
        at += 1;
        value = value.checked_mul(128)?.checked_add((byte & 127).into())?;
        if byte & 128 == 0 {
            return Some((value, at));
        }
        value = value.checked_add(1)?;
    }
}

// MARK: - What is remembered

/// For a clock that was set back, and a file system that counts in whole seconds: as the cache of the drivers.
pub(super) const MARGIN: Duration = Duration::from_secs(2);
/// With more, all are read again.
const CAPACITY: usize = 4_096;

/// The indexes that passed, as they looked. Never one that was refused.
#[derive(Default)]
pub(super) struct Passed(Mutex<HashMap<(String, usize), Files>>);

/// An index, and its shared one if it has one.
type Files = Vec<(String, Signature)>;

impl Passed {
    /// Whether `file` still looks as it did, and its shared index too.
    pub fn has(&self, file: &str, hash: usize) -> bool {
        let known = lock(&self.0).get(&(file.into(), hash)).cloned();
        let is_same = |(file, old): &(String, Signature)| look(file).as_ref() == Some(old);
        known.is_some_and(|files| files.iter().all(is_same))
    }

    /// `files` are the index and its shared one, as they looked before they were read, which began at `start`.
    pub fn add(&self, hash: usize, files: Vec<(String, Option<Signature>)>, start: SystemTime) {
        let Some(since) = start.checked_sub(MARGIN) else {
            return;
        };
        let certain = files.into_iter().map(|(file, signature)| {
            let signature = signature.filter(|found| !found.is_newer_than(since))?;
            Some((file, signature))
        });
        let Some(files) = certain.collect::<Option<Files>>() else {
            return;
        };
        let mut known = lock(&self.0);
        if known.len() >= CAPACITY {
            known.clear();
        }
        if let Some((file, _)) = files.first() {
            known.insert((file.clone(), hash), files);
        }
    }
}
