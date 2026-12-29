//! Reads git's config format, and knows the keys that name a place.

use std::slice;

use super::refused;
use crate::process::GitError;

/// The keys whose value is the path of a file or folder that git, ssh or curl opens, without their subsection. From
/// `git help config` of git 2.54. Those of programs are left out, and those of commands that the apps never run
/// (`sendemail`, `gitcvs`, `instaweb`, `help`, `man`, `browser`, the graphical tools).
pub(super) const PATHS: [&str; 26] = [
    "blame.ignorerevsfile",
    "bundle.uri",
    "commit.template",
    "core.attributesfile",
    "core.excludesfile",
    "core.hookspath",
    "diff.orderfile",
    "extensions.refstorage",
    "fetch.bundleuri",
    // That of `fetch.fsck` and `receive.fsck`.
    "fetch.skiplist",
    "receive.skiplist",
    "format.outputdirectory",
    "format.signaturefile",
    "fsck.skiplist",
    // Those of `gpg.ssh`.
    "gpg.allowedsignersfile",
    "gpg.revocationfile",
    "http.cookiefile",
    "http.pinnedpubkey",
    "http.sslcainfo",
    "http.sslcapath",
    "http.sslcert",
    "http.sslkey",
    "init.templatedir",
    "mailmap.file",
    "submodule.gitdir",
    "user.signingkey",
];
/// The same for a proxy.
pub(super) const PROXY_PATHS: [&str; 3] = [
    "http.proxysslcainfo",
    "http.proxysslcert",
    "http.proxysslkey",
];

/// The keys that may name a server: the URL or the name of a remote, and a list that git only compares, and only takes
/// from the user's own config.
pub(super) const URLS: [&str; 9] = [
    "branch.pushremote",
    "branch.remote",
    "remote.pushdefault",
    "remote.pushurl",
    "remote.url",
    "safe.directory",
    "submodule.url",
    "url.insteadof",
    "url.pushinsteadof",
];

/// Regular expressions, which can start with two backslashes.
pub(super) const PATTERNS: [&str; 3] = ["diff.funcname", "diff.wordregex", "diff.xfuncname"];

/// In front of a path that may be missing.
pub(super) const OPTIONAL: &str = ":(optional)";
/// In front of a path where git is installed.
pub(super) const GIT_FOLDER: &str = "%(prefix)/";

pub(super) struct Value {
    /// `section.variable` in lowercase, without the subsection.
    pub name: String,
    /// The name of a remote, or the base of a URL. Empty without one.
    pub subsection: String,
    /// Whether there is one: git takes `[include ""]` for another key than `[include]`.
    pub has_subsection: bool,
    /// Whether git reads it for certain, and with this subsection, which only `Check::config` knows.
    pub is_certain: bool,
    pub bytes: Vec<u8>,
    pub has_comment: bool,
}

impl Value {
    pub fn path(&self, file: &str) -> Result<&str, GitError> {
        str::from_utf8(&self.bytes).map_err(|_| refused(file, None))
    }
}

/// The values of a config file as git reads them. Of the variables that have none, which is a yes, only four
/// matter here. `None` when git would stop somewhere in the file: by then it may have opened what stands before that.
pub(super) fn config_values(content: &[u8]) -> Option<Vec<Value>> {
    let content = content.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(content);
    if content.contains(&0) {
        return None;
    }
    let mut lines = Vec::with_capacity(content.len());
    for (at, &byte) in content.iter().enumerate() {
        if byte != b'\r' || content.get(at + 1) != Some(&b'\n') {
            lines.push(byte);
        }
    }

    let mut bytes = Bytes(lines.iter());
    let (mut section, mut subsection) = <(String, Option<String>)>::default();
    let mut values = Vec::new();
    while let Some(&first) = bytes.0.next() {
        match first {
            b'\n' => {}
            _ if is_space(first) => {}
            b'#' | b';' => while bytes.next() != b'\n' {},
            b'[' => (section, subsection) = bytes.section()?,
            _ if first.is_ascii_alphabetic() => {
                let mut name = format!("{section}.");
                let mut byte = first;
                while is_in_name(byte) {
                    name.push(byte.to_ascii_lowercase().into());
                    byte = bytes.next();
                }
                while matches!(byte, b' ' | b'\t') {
                    byte = bytes.next();
                }
                let (bytes, has_comment) = match byte {
                    b'\n'
                        if matches!(
                            &*name,
                            "fetch.all"
                                | "remote.promisor"
                                | "submodule.active"
                                | "submodule.recurse"
                        ) =>
                    {
                        Default::default()
                    }
                    b'\n' => continue,
                    b'=' => bytes.value()?,
                    _ => return None,
                };
                values.push(Value {
                    name,
                    subsection: subsection.clone().unwrap_or_default(),
                    has_subsection: subsection.is_some(),
                    is_certain: false,
                    bytes,
                    has_comment,
                });
            }
            _ => return None,
        }
    }
    Some(values)
}

fn is_space(byte: u8) -> bool {
    matches!(byte, b' ' | b'\t' | b'\n' | b'\r')
}

fn is_in_name(byte: u8) -> bool {
    byte.is_ascii_alphanumeric() || byte == b'-'
}

struct Bytes<'a>(slice::Iter<'a, u8>);

impl Bytes<'_> {
    /// The end of the file counts as the end of a line.
    fn next(&mut self) -> u8 {
        self.0.next().copied().unwrap_or(b'\n')
    }

    /// The two parts of `[name]`, `[name.subsection]` or `[name "subsection"]`.
    fn section(&mut self) -> Option<(String, Option<String>)> {
        let mut name = String::new();
        let mut quoted = None;
        loop {
            let mut byte = self.next();
            match byte {
                b']' if name.is_empty() => return None,
                b']' => break,
                _ if is_space(byte) => {
                    while byte != b'\n' && is_space(byte) {
                        byte = self.next();
                    }
                    if byte != b'"' {
                        return None;
                    }
                    let quoted = quoted.insert(Vec::new());
                    loop {
                        byte = self.next();
                        if byte == b'"' {
                            break;
                        }
                        if byte == b'\\' {
                            byte = self.next();
                        }
                        if byte == b'\n' {
                            return None;
                        }
                        quoted.push(byte);
                    }
                    if self.next() != b']' {
                        return None;
                    }
                    break;
                }
                _ if is_in_name(byte) || byte == b'.' => {
                    name.push(byte.to_ascii_lowercase().into());
                }
                _ => return None,
            }
        }
        let quoted = quoted.map(|quoted| String::from_utf8_lossy(&quoted).into_owned());
        Some(match (name.split_once('.'), quoted) {
            (Some((name, rest)), Some(quoted)) => (name.into(), Some(format!("{rest}.{quoted}"))),
            (Some((name, rest)), None) => (name.into(), Some(rest.into())),
            (None, quoted) => (name, quoted),
        })
    }

    /// What follows a `=`, and whether a comment comes behind it.
    fn value(&mut self) -> Option<(Vec<u8>, bool)> {
        let mut value = Vec::new();
        // Without the spaces at its end.
        let mut length = 0;
        let mut is_quoted = false;
        let mut has_comment = false;
        loop {
            let mut byte = self.next();
            match byte {
                b'\n' if is_quoted => return None,
                b'\n' => break,
                _ if is_space(byte) && !is_quoted => {
                    if !value.is_empty() {
                        value.push(byte);
                    }
                    continue;
                }
                b'#' | b';' if !is_quoted => {
                    has_comment = true;
                    while self.next() != b'\n' {}
                    break;
                }
                b'"' => {
                    is_quoted = !is_quoted;
                    // Spaces before a quote are no longer at the end.
                    length = value.len();
                    continue;
                }
                b'\\' => {
                    byte = match self.next() {
                        b'\n' => {
                            length = value.len();
                            continue;
                        }
                        b't' => b'\t',
                        b'b' => 8,
                        b'n' => b'\n',
                        byte @ (b'\\' | b'"') => byte,
                        _ => return None,
                    };
                }
                _ => {}
            }
            value.push(byte);
            length = value.len();
        }
        value.truncate(length);
        Some((value, has_comment))
    }
}
