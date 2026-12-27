//! The fields, numbers and dates of git's output, as bytes: a combining character does not hide the separator before it.

/// What is before the first `separator` and what is after it.
pub(super) fn split_once(bytes: &[u8], separator: u8) -> Option<(&[u8], &[u8])> {
    let at = bytes.iter().position(|&byte| byte == separator)?;
    Some((&bytes[..at], &bytes[at + 1..]))
}

/// What is between the separators, without the empty ones.
pub(super) fn words(bytes: &[u8], separator: u8) -> impl Iterator<Item = &[u8]> {
    let words = bytes.split(move |&byte| byte == separator);
    words.filter(|word| !word.is_empty())
}

/// The first word that has a space behind it, and all that follows that space.
pub(super) fn first_word(bytes: &[u8]) -> Option<(&[u8], &[u8])> {
    let start = bytes.iter().position(|&byte| byte != b' ')?;
    split_once(&bytes[start..], b' ')
}

/// The only line of a command, without its end.
pub(super) fn only_line(mut bytes: &[u8]) -> &[u8] {
    while let [rest @ .., b'\n' | b'\r'] = bytes {
        bytes = rest;
    }
    bytes
}

/// Decimal digits, with or without a sign. A number that does not fit is none.
pub(super) fn integer(bytes: &[u8]) -> Option<i64> {
    str::from_utf8(bytes).ok()?.parse().ok()
}

/// A Unix time as git prints it. One that does not fit is cut to the range, never an error.
pub(super) fn time(text: &[u8]) -> Option<i64> {
    let (sign, digits) = match text {
        [b'-', digits @ ..] => (-1, digits),
        _ => (1, text),
    };
    if digits.is_empty() || !digits.iter().all(u8::is_ascii_digit) {
        return None;
    }
    Some(sign * integer(digits).unwrap_or(i64::MAX))
}
