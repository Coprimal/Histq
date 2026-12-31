//! Small rules that several modules need: object ids, paths in a worktree, code hosts, and what a text may show.

pub mod ids {
    use std::error;
    use std::fmt;

    use sha2::{Digest, Sha256};

    /// A text that had to be an object id and is none. It does not say which: the text is untrusted.
    #[derive(Clone, Copy, Debug, PartialEq, Eq)]
    pub struct InvalidObjectId;

    impl fmt::Display for InvalidObjectId {
        fn fmt(&self, f: &mut fmt::Formatter) -> fmt::Result {
            f.write_str("not an object id")
        }
    }

    impl error::Error for InvalidObjectId {}

    /// 4 to 64 ASCII hex digits.
    pub fn is_object_id(text: &str) -> bool {
        (4..=64).contains(&text.len()) && text.bytes().all(|byte| byte.is_ascii_hexdigit())
    }

    /// `text` when it is an object id.
    pub fn object_id(text: &str) -> Result<&str, InvalidObjectId> {
        is_object_id(text).then_some(text).ok_or(InvalidObjectId)
    }

    /// A full object name, SHA-1 or SHA-256; or another text (`from_text`).
    #[derive(Clone, Copy, PartialEq, Eq, Hash)]
    pub struct Oid {
        /// Zero after `len`, but for a text's mark.
        bytes: [u8; 32],
        len: u8,
    }

    impl Oid {
        /// Parses 40 or 64 lowercase hex digits.
        pub fn from_hex(hex: &[u8]) -> Option<Self> {
            if hex.len() != 40 && hex.len() != 64 {
                return None;
            }
            let mut bytes = [0; 32];
            // Looked at once at the end: a log has millions of hashes, and a branch for each digit takes most of the
            // time.
            let mut seen = 0;
            for (byte, [high, low]) in bytes.iter_mut().zip(hex.as_chunks().0) {
                let (high, low) = (
                    HEX_DIGITS[usize::from(*high)],
                    HEX_DIGITS[usize::from(*low)],
                );
                seen |= high | low;
                *byte = high << 4 | low;
            }
            (seen < 16).then_some(Self {
                bytes,
                len: (hex.len() / 2) as u8,
            })
        }

        /// `text` as a hash, or a value that only the same text has and no hash. For the apps' calls that take arrays of
        /// commits, whose tests name them "h3"; a `LogStore` has only hashes.
        pub fn from_text(text: &[u8]) -> Self {
            Self::from_hex(text).unwrap_or_else(|| {
                let mut bytes = [0; 32];
                // A mark in the last byte, which is zero in a SHA-1.
                bytes[31] = 1;
                if let Some(start) = bytes[..31].get_mut(..text.len()) {
                    start.copy_from_slice(text);
                    let len = text.len() as u8;
                    return Self { bytes, len };
                }
                // No hash has the length 0.
                Self {
                    bytes: Sha256::digest(text).into(),
                    len: 0,
                }
            })
        }

        /// `raw` has 20 or 32 bytes.
        pub fn from_raw(raw: &[u8]) -> Self {
            let mut bytes = [0; 32];
            bytes[..raw.len()].copy_from_slice(raw);
            Self {
                bytes,
                len: raw.len() as u8,
            }
        }

        pub fn as_bytes(&self) -> &[u8] {
            &self.bytes[..self.len.into()]
        }

        /// The first four bytes, to place it in a table.
        pub(crate) fn tag(&self) -> u32 {
            u32::from_le_bytes([self.bytes[0], self.bytes[1], self.bytes[2], self.bytes[3]])
        }
    }

    /// The value of each lowercase hex digit, 16 for any other byte.
    const HEX_DIGITS: [u8; 256] = {
        let mut values = [16; 256];
        let mut value = 0;
        while value < 16 {
            values[b"0123456789abcdef"[value] as usize] = value as u8;
            value += 1;
        }
        values
    };

    impl fmt::Display for Oid {
        fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
            self.as_bytes()
                .iter()
                .try_for_each(|byte| write!(f, "{byte:02x}"))
        }
    }

    impl fmt::Debug for Oid {
        fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
            fmt::Display::fmt(self, f)
        }
    }
}

pub mod paths {
    use std::fs;
    use std::iter;

    use serde::Deserialize;
    use unicode_normalization::UnicodeNormalization;

    /// Which system's rules a path follows. The caller chooses, so all are tested on every system.
    #[derive(Clone, Copy, Debug, PartialEq, Eq, Deserialize)]
    #[serde(rename_all = "lowercase")]
    pub enum PathRules {
        Posix,
        /// As `Posix`, but keys compare as Swift's `String` does, and `/private` goes as in Foundation
        /// (`without_private`).
        MacOs,
        Windows,
    }

    impl PathRules {
        /// Those of the system this runs on.
        pub const HOST: Self = if cfg!(windows) {
            Self::Windows
        } else if cfg!(target_os = "macos") {
            Self::MacOs
        } else {
            Self::Posix
        };
    }

    /// Names of devices on Windows, with any extension.
    const RESERVED: [&str; 30] = [
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "COM1", "COM2", "COM3", "COM4", "COM5",
        "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³", "LPT1", "LPT2", "LPT3", "LPT4",
        "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    ];

    /// Whether a relative path stays inside the worktree and out of every repository's `.git`, a nested one too: not
    /// empty, no NUL, not absolute, no empty, `.` or `..` component, none that names `.git`. Windows also splits at `\`
    /// and refuses any colon (a drive, a data stream), device names, a dot or a space at the end of a component, the
    /// short names of `.git`, and the characters NTFS forbids.
    pub fn is_safe_path(path: &str, rules: PathRules) -> bool {
        let is_windows = rules == PathRules::Windows;
        // An absolute path starts with an empty component, or has the colon of a drive.
        !path.contains('\0')
            && path
                .split(|c| c == '/' || (is_windows && c == '\\'))
                .all(|part| {
                    !matches!(part, "" | "." | "..")
                        && !is_dot_git(part)
                        && (!is_windows || is_windows_name(part))
                })
    }

    /// In any case, and with the code points that HFS+ ignores in a name, as git's `is_hfs_dotgit`.
    pub(crate) fn is_dot_git(part: &str) -> bool {
        let is_ignored = |c: &char| matches!(c, '\u{200C}'..='\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{206A}'..='\u{206F}' | '\u{FEFF}');
        let visible = part.chars().filter(|c| !is_ignored(c));
        visible.map(|c| c.to_ascii_lowercase()).eq(".git".chars())
    }

    pub(crate) fn is_windows_name(part: &str) -> bool {
        let is_forbidden =
            |c: char| c < ' ' || matches!(c, ':' | '<' | '>' | '"' | '|' | '?' | '*');
        let stem = part.split('.').next().unwrap_or(part).trim_end_matches(' ');
        // What Windows may call `.git` in 8.3 form.
        let short_name = part
            .split_at_checked(4)
            .filter(|(name, _)| name.eq_ignore_ascii_case("git~"));
        let is_short_git = short_name.is_some_and(|(_, number)| {
            !number.is_empty() && number.bytes().all(|byte| byte.is_ascii_digit())
        });
        !part.contains(is_forbidden)
            && !part.ends_with(['.', ' '])
            && !RESERVED.iter().any(|name| stem.eq_ignore_ascii_case(name))
            && !is_short_git
    }

    // Paths as text, for the workspace files: only `without_private` looks at the disk. An absolute Windows path has a
    // drive (`C:\`) or two leading separators, `/` or `\`; `\x` and `C:x` are relative.

    /// A path that Windows may open on a server or a device: two leading separators, or `\??\`. Even a look at one can
    /// send the user's credentials to the server it names.
    pub fn is_unc_or_device(path: &str, rules: PathRules) -> bool {
        let separators = path.chars().take_while(|c| is_separator(*c, rules));
        rules == PathRules::Windows && (separators.count() >= 2 || path.starts_with(r"\??\"))
    }

    pub fn is_absolute(path: &str, rules: PathRules) -> bool {
        !root(path, rules).0.is_empty()
    }

    /// The one form of an absolute path: no empty, `.` or `..` component (a `..` drops the one before it as written, and
    /// nothing at the root), no separator at the end, and on Windows `\` and an uppercase drive.
    pub fn standardized(path: &str, rules: PathRules) -> String {
        without_private(lexical(path, rules), rules)
    }

    /// `path` as an absolute path: under `folder` when it is relative.
    pub fn resolve(folder: &str, path: &str, rules: PathRules) -> String {
        if is_absolute(path, rules) {
            standardized(path, rules)
        } else {
            without_private(under(folder, path, rules), rules)
        }
    }

    /// The folder that holds `path`; the root for the root itself.
    pub fn parent(path: &str, rules: PathRules) -> String {
        let path = lexical(path, rules);
        let (root, mut names) = split(&path, rules);
        names.pop();
        joined(&root, &names, rules)
    }

    /// `target` relative to `folder`, always with `/` (`.` for the folder itself), and how many leading components they
    /// share, the root among them. `None` when they share none, as on two drives.
    pub fn relative(folder: &str, target: &str, rules: PathRules) -> Option<(String, usize)> {
        let (from, to) = (components(folder, rules), components(target, rules));
        let pairs = from.iter().zip(&to);
        let common = pairs
            .take_while(|(one, other)| key(one, rules) == key(other, rules))
            .count();
        if common == 0 {
            return None;
        }
        let up = iter::repeat_n("..", from.len() - common);
        let names: Vec<_> = up.chain(to[common..].iter().map(String::as_str)).collect();
        Some((joined("", &names, PathRules::Posix), common))
    }

    /// `~` or `~/x` under `home`; `None` for any other text. What follows is always relative, so it never names another
    /// root.
    pub fn expand_home(home: &str, stored: &str, rules: PathRules) -> Option<String> {
        let rest = stored.strip_prefix('~')?;
        if rest.is_empty() {
            return Some(standardized(home, rules));
        }
        let rest = rest.strip_prefix(|c| is_separator(c, rules))?;
        Some(without_private(under(home, rest, rules), rules))
    }

    /// `absolute` as `~` or `~/x` when it is in `home`, which is no root; else as it is.
    pub fn tilde(home: &str, absolute: &str, rules: PathRules) -> String {
        let depth = components(home, rules).len();
        match relative(home, absolute, rules) {
            Some((path, common)) if depth > 1 && common == depth => match path.as_str() {
                "." => "~".into(),
                path => format!("~/{path}"),
            },
            _ => absolute.into(),
        }
    }

    /// The same for all paths that are one key: canonically equal ones on the Mac, and those that differ only in case on
    /// Windows. As .NET's `OrdinalIgnoreCase`, each character has one uppercase character at most. Rust knows it for all
    /// characters but the 27 Greek ones with a small iota below ("ᾳ"), which keep their case here.
    pub fn key(path: &str, rules: PathRules) -> String {
        match rules {
            PathRules::Posix => path.into(),
            PathRules::MacOs => path.nfc().collect(),
            PathRules::Windows => path.chars().map(uppercase).collect(),
        }
    }

    fn uppercase(character: char) -> char {
        let mut uppercase = character.to_uppercase();
        match (uppercase.next(), uppercase.next()) {
            // To .NET these are not "I" and "S".
            (Some(one), None) if !matches!(character, 'ı' | 'ſ') => one,
            _ => character,
        }
    }

    pub(crate) fn is_separator(character: char, rules: PathRules) -> bool {
        character == '/' || (character == '\\' && rules == PathRules::Windows)
    }

    fn lexical(path: &str, rules: PathRules) -> String {
        let (root, names) = split(path, rules);
        joined(&root, &names, rules)
    }

    /// `relative` under `folder`, also when it looks absolute.
    fn under(folder: &str, relative: &str, rules: PathRules) -> String {
        let (root, mut names) = split(folder, rules);
        add(&mut names, relative, !root.is_empty(), rules);
        joined(&root, &names, rules)
    }

    /// Foundation drops `/private` when the rest exists, but not before these names. So `/private/tmp/x` is `/tmp/x`, and
    /// stays as it is while there is no such file.
    fn without_private(path: String, rules: PathRules) -> String {
        const KEPT: [&str; 12] = [
            "Applications",
            "Library",
            "System",
            "Users",
            "Volumes",
            "bin",
            "cores",
            "dev",
            "opt",
            "private",
            "sbin",
            "usr",
        ];
        let rest = path.strip_prefix("/private").filter(|rest| {
            let mut names = rest.split('/');
            names.next() == Some("") && names.next().is_some_and(|name| !KEPT.contains(&name))
        });
        match rest {
            Some(rest) if rules == PathRules::MacOs && fs::metadata(rest).is_ok() => rest.into(),
            _ => path,
        }
    }

    /// The root of an absolute path in its standard form (`/`, `C:\`, `\\server\share\`, `\\?\C:\`), empty for a relative
    /// one, and the names after it.
    fn split(path: &str, rules: PathRules) -> (String, Vec<&str>) {
        let (root, rest) = root(path, rules);
        let mut names = Vec::new();
        add(&mut names, rest, !root.is_empty(), rules);
        (root, names)
    }

    fn components(path: &str, rules: PathRules) -> Vec<String> {
        let (root, names) = split(path, rules);
        let root = Some(root).filter(|root| !root.is_empty());
        root.into_iter()
            .chain(names.into_iter().map(Into::into))
            .collect()
    }

    /// Adds the components of `path`. A `..` stays only at the start of a relative path.
    fn add<'a>(names: &mut Vec<&'a str>, path: &'a str, is_rooted: bool, rules: PathRules) {
        for name in path.split(|c| is_separator(c, rules)) {
            match name {
                "" | "." => {}
                ".." if names.last().is_some_and(|last| *last != "..") => {
                    names.pop();
                }
                ".." if is_rooted => {}
                name => names.push(name),
            }
        }
    }

    fn joined(root: &str, names: &[&str], rules: PathRules) -> String {
        if root.is_empty() && names.is_empty() {
            return ".".into();
        }
        let separator = match rules {
            PathRules::Windows => r"\",
            PathRules::Posix | PathRules::MacOs => "/",
        };
        format!("{root}{}", names.join(separator))
    }

    pub(crate) fn root(path: &str, rules: PathRules) -> (String, &str) {
        if rules != PathRules::Windows {
            let root = if path.starts_with('/') { "/" } else { "" };
            return (root.into(), path);
        }
        let is_separator = |c| is_separator(c, rules);
        if let [drive, b':', b'/' | b'\\', ..] = path.as_bytes()
            && drive.is_ascii_alphabetic()
        {
            let drive = char::from(drive.to_ascii_uppercase());
            return (format!(r"{drive}:\"), &path[3..]);
        }
        let share = path.strip_prefix(is_separator);
        let Some(mut rest) = share.and_then(|share| share.strip_prefix(is_separator)) else {
            return (String::new(), path);
        };
        // The server and the share, or `?` and the drive.
        let mut root = r"\\".to_owned();
        for _ in 0..2 {
            rest = rest.trim_start_matches(is_separator);
            let (name, after) = rest.split_at(rest.find(is_separator).unwrap_or(rest.len()));
            if !name.is_empty() {
                root += name;
                root.push('\\');
            }
            rest = after;
        }
        (root, rest)
    }
}

pub mod hosts {
    /// The host of every Azure DevOps Services account and of its API.
    pub const AZURE_DEVOPS: &str = "dev.azure.com";

    /// Which code host an account is on.
    #[derive(Clone, Copy, Debug, PartialEq, Eq)]
    pub enum HostingKind {
        GitHub,
        GitLab,
        /// `bitbucket.org`.
        BitbucketCloud,
        /// A server of its own.
        BitbucketDataCenter,
        /// Azure DevOps Services.
        AzureDevOps,
    }

    impl HostingKind {
        pub const ALL: [Self; 5] = [
            Self::GitHub,
            Self::GitLab,
            Self::BitbucketCloud,
            Self::BitbucketDataCenter,
            Self::AzureDevOps,
        ];

        /// The name in the saved profiles: never change one.
        pub fn raw_name(self) -> &'static str {
            match self {
                Self::GitHub => "github",
                Self::GitLab => "gitlab",
                Self::BitbucketCloud => "bitbucketCloud",
                Self::BitbucketDataCenter => "bitbucketDataCenter",
                Self::AzureDevOps => "azureDevOps",
            }
        }

        pub fn from_raw_name(name: &str) -> Option<Self> {
            Self::ALL.into_iter().find(|kind| kind.raw_name() == name)
        }
    }

    /// `host` in lowercase when it is a DNS name (ASCII letters, digits, `.`, `_` and `-`, no `.` or `-` first) with an
    /// optional `:port`. The strict set keeps it safe in a URL and in the key of a git setting
    /// (`credential.https://<host>.helper`), where `*` is a wildcard, and `/` or `@` would change the URL.
    pub fn validated_host(host: &str) -> Option<String> {
        let (name, port) = match host.split_once(':') {
            Some((name, port)) => (name, Some(port)),
            None => (host, None),
        };
        let is_name = (1..=253).contains(&name.len())
            && !name.starts_with(['.', '-'])
            && (name.bytes())
                .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'));
        let is_port = |port: &str| {
            port.bytes().all(|byte| byte.is_ascii_digit())
                && (port
                    .parse()
                    .is_ok_and(|port: u32| (1..=65535).contains(&port)))
        };
        (is_name && port.is_none_or(is_port)).then(|| host.to_ascii_lowercase())
    }

    /// Printable ASCII without spaces and backslashes: a newline would end the HTTP header or the credential helper's
    /// line, and an `echo` that expands backslashes could print `\n` as one.
    pub fn is_usable_token(token: &str) -> bool {
        !token.is_empty() && (token.bytes()).all(|byte| byte.is_ascii_graphic() && byte != b'\\')
    }
}

pub mod redact {
    /// `text` without the user part of every URL, so that no password or token in one is shown. It ends at the last `@`
    /// before white space: a password may hold an `@` or a `/`, and a URL without a user part but with an `@` in its
    /// path loses the text before that. `file:///a@b` and `git@host:path` have no secret and stay.
    ///
    /// The same for what is written like one without a scheme: `//user@host` and `user:password@host:path`, also behind
    /// a `=`.
    pub fn url_credentials(text: &str) -> String {
        let mut shown = String::with_capacity(text.len());
        for word in text.split_inclusive(char::is_whitespace) {
            if word.contains("://") {
                shown.push_str(&with_scheme(word));
            } else {
                let (before, address) = without_scheme(word);
                shown.push_str(before);
                shown.push_str(address);
            }
        }
        shown
    }

    /// `word` in two parts, without the user part that was between them.
    fn without_scheme(word: &str) -> (&str, &str) {
        // Each one looks at the rest of the word, and a repository can bring a very long one.
        let values = word.match_indices('=').map(|(at, _)| at + 1).take(64);
        for start in [0].into_iter().chain(values) {
            let text = word[start..].trim_start_matches(['\'', '"', '(', '<']);
            if let Some((slashes, shown)) = without_user(text) {
                let before = word.len() - text.len() + slashes.len();
                return (&word[..before], shown);
            }
        }
        (word, "")
    }

    /// What comes before the user part at the start of `text` and behind it; `None` when there is none.
    fn without_user(text: &str) -> Option<(&str, &str)> {
        if let Some(address) = text.strip_prefix("//") {
            let host = address.split('/').next().unwrap_or_default();
            if let Some((user, _)) = host.rsplit_once('@') {
                // A password may hold an `@` and a `/`.
                let end = address.rfind('@').filter(|_| user.contains(':'));
                return Some(("//", &address[end.unwrap_or(user.len()) + 1..]));
            }
            // Behind the colon comes a port, or a password with a `/` in it.
            let (_, port) = host.split_once(':')?;
            let is_port = !port.is_empty() && port.bytes().all(|byte| byte.is_ascii_digit());
            let (_, host) = address.rsplit_once('@').filter(|_| !is_port)?;
            return Some(("//", host));
        }
        let (user, rest) = text.split_once(':')?;
        // `C:\x` is a path.
        let is_drive = user.len() == 1 && rest.starts_with(['/', '\\']);
        if user.is_empty() || user.contains(['@', '/']) || is_drive {
            return None;
        }
        let mut ends = rest.rmatch_indices('@').map(|(at, _)| at);
        let end = ends.find(|&at| at > 0 && is_host_and_path(&rest[at + 1..]))?;
        Some(("", &rest[end + 1..]))
    }

    /// Whether `text` is `host:path`, and not a host alone with a colon behind it, as in a message.
    fn is_host_and_path(text: &str) -> bool {
        let is_name = |c: char| c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | '_');
        let rest = match text.strip_prefix('[') {
            Some(address) => address.split_once(']').map(|(_, rest)| rest),
            None => Some(text.trim_start_matches(is_name)).filter(|rest| rest.len() < text.len()),
        };
        let path = rest.and_then(|rest| rest.strip_prefix(':'));
        path.is_some_and(|path| path.starts_with(|c: char| !c.is_whitespace()))
    }

    fn with_scheme(text: &str) -> String {
        let mut shown = String::with_capacity(text.len());
        let mut rest = text;
        while let Some(at) = rest.find("://") {
            let (before, after) = rest.split_at(at + "://".len());
            shown.push_str(before);
            rest = after;
            if after.starts_with('/') {
                continue;
            }
            let end = after.find(char::is_whitespace).unwrap_or(after.len());
            let (url, next) = after.split_at(end);
            shown.push_str(url.rsplit_once('@').map_or(url, |(_, host)| host));
            rest = next;
        }
        shown.push_str(rest);
        shown
    }

    /// `text` from a file that nobody trusts, for one line of a message: without the user part of every URL, with
    /// U+FFFD for each character that would move the text around it, and cut when it is very long.
    pub fn one_line(text: &str) -> String {
        const LONGEST: usize = 1000;
        let is_harmful = |c: char| {
            c.is_control()
                || matches!(c, '\u{61C}' | '\u{200E}' | '\u{200F}' | '\u{2028}'..='\u{202E}'
                    | '\u{2066}'..='\u{2069}')
        };
        let shown = url_credentials(text).replace(is_harmful, "\u{FFFD}");
        match shown.char_indices().nth(LONGEST) {
            Some((end, _)) => format!("{}…", &shown[..end]),
            None => shown,
        }
    }

    /// `url_credentials` for the end of a longer text. Its first line may start inside a URL, where nothing shows that a
    /// password follows, so that line goes: everything when there is no other.
    pub fn cut_text(text: &str) -> String {
        let (_, rest) = text.split_once(['\n', '\r']).unwrap_or_default();
        url_credentials(rest)
    }
}
