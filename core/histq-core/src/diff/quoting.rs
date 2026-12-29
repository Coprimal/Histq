//! How git writes a path in the header of a diff: between `"` and with C escapes when it has a control character, a
//! `"`, a `\` or a byte that is no ASCII.

use std::borrow::Cow;

/// The path in the quotes at the start of `bytes`, and where the text goes on behind them. `None` without quotes there,
/// or when nothing closes them.
pub fn unquote(bytes: &[u8]) -> Option<(Vec<u8>, usize)> {
    let mut path = Vec::new();
    let mut at = 1;
    bytes.strip_prefix(b"\"")?;
    loop {
        let byte = *bytes.get(at)?;
        at += 1;
        if byte == b'"' {
            return Some((path, at));
        }
        if byte != b'\\' {
            path.push(byte);
            continue;
        }
        let escaped = *bytes.get(at)?;
        at += 1;
        path.push(match escaped {
            b'a' => 0x07,
            b'b' => 0x08,
            b't' => b'\t',
            b'n' => b'\n',
            b'v' => 0x0b,
            b'f' => 0x0c,
            b'r' => b'\r',
            b'0'..=b'3' => {
                let &[second @ b'0'..=b'7', third @ b'0'..=b'7'] = bytes.get(at..at + 2)? else {
                    return None;
                };
                at += 2;
                (escaped - b'0') << 6 | (second - b'0') << 3 | (third - b'0')
            }
            other => other,
        });
    }
}

/// A path as it stands behind `rename from` or `diff --cc`. What is not quoted from its start to its end is the path
/// itself.
pub fn name(bytes: &[u8]) -> Cow<'_, [u8]> {
    match unquote(bytes) {
        Some((path, end)) if end == bytes.len() => path.into(),
        _ => bytes.into(),
    }
}

/// The path behind `---` or `+++`, without `prefix`. `None` for `/dev/null`. Git adds a tab to a path with a space, and
/// quotes one that has a tab itself.
pub fn patch_name<'a>(bytes: &'a [u8], prefix: &[u8]) -> Option<Cow<'a, [u8]>> {
    let bytes = bytes.strip_suffix(b"\t").unwrap_or(bytes);
    (bytes != b"/dev/null").then(|| without(prefix, name(bytes)))
}

/// Both paths of `diff --git a/<old> b/<new>`, from the `a/` on. Unquoted ones can have spaces, so they are only known
/// when they are the same, as git itself reads them; else `None`.
pub fn header_names(bytes: &[u8]) -> Option<[Cow<'_, [u8]>; 2]> {
    let names = |old, new| Some([without(b"a/", old), without(b"b/", new)]);
    if bytes.starts_with(b"\"") {
        let (old, end) = unquote(bytes)?;
        let new = bytes[end..].strip_prefix(b" ")?;
        return names(old.into(), name(new));
    }
    // An unquoted path has no `"`.
    if let Some(at) = bytes.windows(2).position(|pair| pair == b" \"") {
        return names(bytes[..at].into(), name(&bytes[at + 1..]));
    }
    let (old, new) = bytes.split_at_checked(bytes.len() / 2)?;
    let (old, new) = (old.strip_prefix(b"a/")?, new.strip_prefix(b" b/")?);
    (old == new).then(|| [old.into(), new.into()])
}

fn without<'a>(prefix: &[u8], path: Cow<'a, [u8]>) -> Cow<'a, [u8]> {
    if !path.starts_with(prefix) {
        return path;
    }
    match path {
        Cow::Borrowed(path) => path[prefix.len()..].into(),
        Cow::Owned(mut path) => path.split_off(prefix.len()).into(),
    }
}

/// `prefix` and `path` as git writes them, quoted when they need it.
pub fn quoted(path: &[u8], prefix: &[u8]) -> Vec<u8> {
    let bytes = [prefix, path].concat();
    let is_plain = |byte: &u8| matches!(byte, b' '..=b'~') && !matches!(byte, b'"' | b'\\');
    if bytes.iter().all(is_plain) {
        return bytes;
    }
    let mut quoted = vec![b'"'];
    for byte in bytes {
        let letter = match byte {
            0x07 => b'a',
            0x08 => b'b',
            b'\t' => b't',
            b'\n' => b'n',
            0x0b => b'v',
            0x0c => b'f',
            b'\r' => b'r',
            b'"' | b'\\' => byte,
            b' '..=b'~' => {
                quoted.push(byte);
                continue;
            }
            _ => {
                quoted.extend(format!("\\{byte:03o}").bytes());
                continue;
            }
        };
        quoted.extend([b'\\', letter]);
    }
    quoted.push(b'"');
    quoted
}
