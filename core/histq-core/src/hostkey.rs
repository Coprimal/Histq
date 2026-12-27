//! Backs "Trust Host": ssh runs with `BatchMode=yes`, so a server it does not know fails the command instead of asking.
//! This finds the host, scans its keys with `ssh-keyscan`, and makes the lines for known_hosts once the user has compared
//! the fingerprints. It refuses a key when known_hosts has another one of the same type for that host: that can be an
//! attack, which the user must sort out by hand. The host app reads and writes the file.

use base64::Engine;
use base64::alphabet;
use base64::engine::general_purpose::{GeneralPurpose, GeneralPurposeConfig, STANDARD_NO_PAD};
use hmac::{Hmac, KeyInit, Mac};
use sha1::Sha1;
use sha2::{Digest, Sha256};
use std::time::Duration;

use crate::process::{CancelToken, GitCommand, GitError};

/// The key types asked for, in the words of `ssh-keyscan -t`.
const SCAN_TYPES: &str = "ed25519,ecdsa,rsa";
/// Those types as a key line has them.
const KEY_TYPES: [&str; 5] = [
    "ssh-ed25519",
    "ecdsa-sha2-nistp256",
    "ecdsa-sha2-nistp384",
    "ecdsa-sha2-nistp521",
    "ssh-rsa",
];
const SCAN_TIMEOUT: Duration = Duration::from_secs(20);
const MAX_SCAN_BYTES: usize = 1024 * 1024;

/// As .NET reads base64: padding is required, and what the last character has left over is ignored.
const BASE64: GeneralPurpose = GeneralPurpose::new(
    &alphabet::STANDARD,
    GeneralPurposeConfig::new().with_decode_allow_trailing_bits(true),
);

/// A server. Both parts may come from a remote's URL: untrusted until `validate`.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Host {
    pub name: String,
    /// `None` is the default port 22.
    pub port: Option<i64>,
}

/// A key a server sent.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Key {
    /// `<host> <type> <base64>`, a line of known_hosts.
    pub line: String,
    /// The type in it.
    pub key_type: String,
    /// `SHA256:...`, as `ssh-keygen -lf` prints it.
    pub fingerprint: String,
}

/// Why a host was not scanned or trusted. It names no host: the caller knows which one it asked about.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum HostKeyError {
    /// Empty, a `-` first, or a character that no host name and no IP address has.
    InvalidHost,
    /// Not in 1 to 65535.
    InvalidPort,
    /// `ssh-keyscan` printed no usable key for the host.
    NoKeys,
    /// known_hosts has another key of the same type for the host.
    KeyChanged,
    /// A line that is not exactly one key of the host.
    InvalidLine,
    /// `ssh-keyscan` failed.
    Scan(GitError),
}

impl Host {
    fn new(name: &str, port: Option<i64>) -> Option<Self> {
        // ssh looks for a host in lowercase.
        let name = name.to_lowercase();
        (!name.is_empty()).then_some(Self { name, port })
    }

    /// The host that ssh names when it refuses a key; `None` when it names none, and the remote's URL has to tell.
    pub fn from_error(stderr_tail: &str) -> Option<Self> {
        let token = word_between(stderr_tail, "host key is known for ", " and")
            .or_else(|| word_between(stderr_tail, "Host key for ", " has changed"));
        Self::from_authority(token?)
    }

    /// The host of an ssh URL, `ssh://[user@]host[:port]/path`, or of the short form `[user@]host:path`. `None` for
    /// other transports and for local paths. With `has_drives`, `C:` starts a path, as on Windows; else it is the host
    /// `c`.
    pub fn from_remote_url(url: &str, has_drives: bool) -> Option<Self> {
        for scheme in ["ssh://", "git+ssh://", "ssh+git://"] {
            let start = url.split_at_checked(scheme.len());
            if let Some((_, rest)) = start.filter(|(start, _)| start.eq_ignore_ascii_case(scheme)) {
                let authority = rest.split('/').next().unwrap_or(rest);
                return Self::from_authority(after_user(authority));
            }
        }
        if url.contains("://") {
            return None;
        }
        let colon = short_form_colon(url)?;
        let authority = &url[..colon];
        let is_drive = has_drives && colon == 1 && authority.as_bytes()[0].is_ascii_alphabetic();
        // A colon behind a slash is part of a path.
        if authority.contains('/') || is_drive {
            return None;
        }
        // What follows the colon is a path, never a port: git reads `host:2222` as the folder 2222.
        let name = after_user(authority);
        let bare = name
            .strip_prefix('[')
            .and_then(|name| name.strip_suffix(']'));
        Self::new(bare.unwrap_or(name), None)
    }

    /// `host`, `host:port` or `[host]:port`. A bare IPv6 address has more than one colon.
    fn from_authority(authority: &str) -> Option<Self> {
        let bracketed = authority.strip_prefix('[');
        if let Some((name, rest)) = bracketed.and_then(|rest| rest.split_once(']')) {
            return Self::new(name, rest.strip_prefix(':').and_then(port));
        }
        match authority.split_once(':') {
            Some((name, digits)) if port(digits).is_some() => Self::new(name, port(digits)),
            _ => Self::new(authority, None),
        }
    }

    /// Whether the host is safe as an argument and in known_hosts: only the characters of host names and IP addresses,
    /// so none of the file's own (`*?![]|@,#`) and no white space.
    pub fn validate(&self) -> Result<(), HostKeyError> {
        let is_allowed =
            |byte: u8| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'-' | b'_' | b':');
        if self.name.is_empty() || self.name.starts_with('-') || !self.name.bytes().all(is_allowed)
        {
            return Err(HostKeyError::InvalidHost);
        }
        if self.port.is_some_and(|port| !(1..=65535).contains(&port)) {
            return Err(HostKeyError::InvalidPort);
        }
        Ok(())
    }

    /// How known_hosts names it.
    pub fn known_hosts_name(&self) -> String {
        match self.port {
            Some(port) if port != 22 => format!("[{}]:{port}", self.name),
            _ => self.name.clone(),
        }
    }
}

/// The first word that stands between `before` and `after`.
fn word_between<'a>(text: &'a str, before: &str, after: &str) -> Option<&'a str> {
    text.match_indices(before).find_map(|(at, _)| {
        let rest = &text[at + before.len()..];
        let (word, rest) = rest.split_at(rest.find(char::is_whitespace)?);
        (!word.is_empty() && rest.starts_with(after)).then_some(word)
    })
}

fn after_user(authority: &str) -> &str {
    authority
        .rsplit_once('@')
        .map_or(authority, |(_, host)| host)
}

/// The colon that ends the host of the short form: the first one, or for a host in brackets, which has colons of its
/// own, the first one behind them.
fn short_form_colon(url: &str) -> Option<usize> {
    let first = url.find(':')?;
    let host = url[..first].rfind('@').map_or(0, |at| at + 1);
    let close = url[host..]
        .starts_with('[')
        .then(|| url[host..].find(']'))
        .flatten();
    match close {
        Some(close) => {
            let close = host + close;
            url[close..].find(':').map(|colon| close + colon)
        }
        None => Some(first),
    }
}

/// Only digits, and only as many as a port of either app can hold.
fn port(digits: &str) -> Option<i64> {
    let is_number = !digits.is_empty() && digits.bytes().all(|byte| byte.is_ascii_digit());
    let port: i32 = is_number.then(|| digits.parse().ok())??;
    Some(port.into())
}

/// Whether ssh says that the key has changed, which can be an attack: the user must be warned, and not just asked.
pub fn is_key_changed(stderr_tail: &str) -> bool {
    stderr_tail.contains("REMOTE HOST IDENTIFICATION HAS CHANGED")
        || stderr_tail.contains("has changed and you have")
}

/// Asks the server for its keys. `keyscan` is `ssh-keyscan` with its folder, its environment and its stop mode; the host
/// is checked before it runs.
pub fn scan(
    mut keyscan: GitCommand,
    host: &Host,
    cancel: &CancelToken,
) -> Result<Vec<Key>, HostKeyError> {
    host.validate()?;
    let mut args = vec!["-T".to_owned(), "5".into()];
    if let Some(port) = host.port {
        args.extend(["-p".into(), port.to_string()]);
    }
    args.extend(["-t", SCAN_TYPES, "--", &host.name].map(Into::into));
    keyscan.args = args.into_iter().map(Into::into).collect();
    keyscan.timeout = Some(SCAN_TIMEOUT);
    // 1: no key of one of the types.
    keyscan.allowed_exit_codes = vec![0, 1];
    keyscan.max_stdout_bytes = Some(MAX_SCAN_BYTES);
    let output = keyscan.run(cancel).map_err(HostKeyError::Scan)?;
    let keys = key_lines(&String::from_utf8_lossy(&output.stdout), host);
    if keys.is_empty() {
        return Err(HostKeyError::NoKeys);
    }
    Ok(keys)
}

/// The keys of `host` in the output of `ssh-keyscan`. Comments, other hosts and other types are left out.
pub fn key_lines(output: &str, host: &Host) -> Vec<Key> {
    let name = host.known_hosts_name();
    let key = |line: &str| {
        let mut fields = line.split(' ');
        let (Some(names), Some(key_type), Some(blob), None) =
            (fields.next(), fields.next(), fields.next(), fields.next())
        else {
            return None;
        };
        let is_wanted = names.eq_ignore_ascii_case(&name) && KEY_TYPES.contains(&key_type);
        Some(Key {
            line: line.to_owned(),
            key_type: key_type.to_owned(),
            fingerprint: is_wanted.then(|| fingerprint(blob))??,
        })
    };
    // The tools of Windows may end a line with both.
    output.split(['\n', '\r']).filter_map(key).collect()
}

/// `None` when `blob` is not base64.
fn fingerprint(blob: &str) -> Option<String> {
    let key = BASE64.decode(blob).ok().filter(|key| !key.is_empty())?;
    let hash = STANDARD_NO_PAD.encode(Sha256::digest(key));
    Some(format!("SHA256:{hash}"))
}

/// What to append to `known_hosts`, the present content of the file, for the lines of a scan. The lines have been in the
/// host app meanwhile, so each is checked again.
pub fn addition(
    host: &Host,
    lines: &[impl AsRef<str>],
    known_hosts: &[u8],
) -> Result<Vec<u8>, HostKeyError> {
    host.validate()?;
    if lines.is_empty() {
        return Err(HostKeyError::NoKeys);
    }
    let mut keys = Vec::new();
    for line in lines {
        match key_lines(line.as_ref(), host).as_slice() {
            [key] if key.line == line.as_ref() => keys.push(key.clone()),
            _ => return Err(HostKeyError::InvalidLine),
        }
    }
    if has_changed_key(&String::from_utf8_lossy(known_hosts), host, &keys) {
        return Err(HostKeyError::KeyChanged);
    }
    let mut addition = Vec::new();
    if known_hosts.last().is_some_and(|&last| last != b'\n') {
        addition.push(b'\n');
    }
    for key in keys {
        addition.extend_from_slice(key.line.as_bytes());
        addition.push(b'\n');
    }
    Ok(addition)
}

/// Whether a line for `host` has another key of the type of one of `keys`. Comments and lines with a marker
/// (`@cert-authority`, `@revoked`) do not count.
fn has_changed_key(known_hosts: &str, host: &Host, keys: &[Key]) -> bool {
    let name = host.known_hosts_name().to_ascii_lowercase();
    known_hosts.split('\n').any(|line| {
        let mut fields = line
            .split([' ', '\t', '\r'])
            .filter(|field| !field.is_empty());
        let (Some(names), Some(key_type), Some(blob)) =
            (fields.next(), fields.next(), fields.next())
        else {
            return false;
        };
        !names.starts_with(['#', '@'])
            && names_host(names, &name)
            && keys
                .iter()
                .any(|key| key.key_type == key_type && key.line.rsplit(' ').next() != Some(blob))
    })
}

/// Whether the comma-separated patterns of a line name the host: one of them does, and none with a `!` does.
fn names_host(patterns: &str, name: &str) -> bool {
    let mut is_named = false;
    for pattern in patterns.split(',') {
        if let Some(hashed) = pattern.strip_prefix("|1|") {
            is_named |= is_hash_of(hashed, name);
        } else if let Some(pattern) = pattern.strip_prefix('!') {
            if matches_glob(pattern, name) {
                return false;
            }
        } else {
            is_named |= matches_glob(pattern, name);
        }
    }
    is_named
}

/// `<salt>|<hash>`: the HMAC-SHA1 of the name with the salt as its key.
fn is_hash_of(hashed: &str, name: &str) -> bool {
    let Some((salt, hash)) = hashed.split_once('|') else {
        return false;
    };
    let (Ok(salt), Ok(hash)) = (BASE64.decode(salt), BASE64.decode(hash)) else {
        return false;
    };
    Hmac::<Sha1>::new_from_slice(&salt)
        .is_ok_and(|mac| mac.chain_update(name).verify_slice(&hash).is_ok())
}

/// `*` is any run and `?` any one character of `name`, which is lowercase ASCII.
fn matches_glob(pattern: &str, name: &str) -> bool {
    let pattern = pattern.to_ascii_lowercase();
    let (pattern, name) = (pattern.as_bytes(), name.as_bytes());
    let (mut p, mut n) = (0, 0);
    // The last star, and where its run ends so far.
    let mut star = None;
    while n < name.len() {
        match pattern.get(p) {
            Some(b'*') => {
                star = Some((p, n));
                p += 1;
            }
            Some(&byte) if byte == b'?' || byte == name[n] => {
                p += 1;
                n += 1;
            }
            _ => {
                let Some((at, end)) = star else {
                    return false;
                };
                star = Some((at, end + 1));
                (p, n) = (at + 1, end + 1);
            }
        }
    }
    pattern[p..].iter().all(|&byte| byte == b'*')
}
