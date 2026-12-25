//! Small rules that several modules need: object ids, paths in a worktree, code hosts, and what a text may show.

pub mod ids {
    use std::error;
    use std::fmt;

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
}

pub mod paths {
    /// Which system's rules a path follows. The caller chooses, so both are tested on every system.
    #[derive(Clone, Copy, Debug, PartialEq, Eq)]
    pub enum PathRules {
        Posix,
        Windows,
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
    fn is_dot_git(part: &str) -> bool {
        let is_ignored = |c: &char| matches!(c, '\u{200C}'..='\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{206A}'..='\u{206F}' | '\u{FEFF}');
        let visible = part.chars().filter(|c| !is_ignored(c));
        visible.map(|c| c.to_ascii_lowercase()).eq(".git".chars())
    }

    fn is_windows_name(part: &str) -> bool {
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
    pub fn url_credentials(text: &str) -> String {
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

    /// `url_credentials` for the end of a longer text. Its first line may start inside a URL, where nothing shows that a
    /// password follows, so that line goes: everything when there is no other.
    pub fn cut_text(text: &str) -> String {
        let (_, rest) = text.split_once(['\n', '\r']).unwrap_or_default();
        url_credentials(rest)
    }
}
