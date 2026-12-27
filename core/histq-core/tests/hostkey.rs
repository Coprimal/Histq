//! Host keys, with the cases of the Swift and the C# suite. Never the network, never the user's `~/.ssh`.

use histq_core::hostkey::{Host, HostKeyError, Key, addition, is_key_changed, key_lines};

/// Throwaway public keys, and what `ssh-keygen -lf` printed for them.
const ED25519: &str = "AAAAC3NzaC1lZDI1NTE5AAAAIOB+nUDtLwdFZYYsbnJH8/UNCVVeBQ4jTW1WUfpDDSw8";
const ED25519_FINGERPRINT: &str = "SHA256:4r9GRfs8Y10BfeMYa4x+mfaBSsYXynVU7SJRrk6PebU";
const OTHER_ED25519: &str = "AAAAC3NzaC1lZDI1NTE5AAAAILEBjGIOw4sbEQxPl971rxUHwqKoOD39jJwZcm75IRAA";
const ECDSA: &str = "AAAAE2VjZHNhLXNoYTItbmlzdHAyNTYAAAAIbmlzdHAyNTYAAABBBF4lhDY2oZ5kpyckl6Maz9tfhjZkmluONVMZaSe0vIQaezV1SHYmcxVV500nbijszx9dVBWYQuNugtC8QPKoY9I=";
const ECDSA_FINGERPRINT: &str = "SHA256:MfBfp7Me++gpx1O6yNxO/GNyt9hqCGcAn4Le2gSj+2s";

fn host(name: &str, port: Option<i64>) -> Host {
    Host {
        name: name.into(),
        port,
    }
}

fn example() -> Host {
    host("example.com", Some(2222))
}

fn example_lines() -> [String; 2] {
    [
        format!("[example.com]:2222 ssh-ed25519 {ED25519}"),
        format!("[example.com]:2222 ecdsa-sha2-nistp256 {ECDSA}"),
    ]
}

#[test]
fn ssh_names_the_host_it_refuses() {
    let unknown = |token: &str| {
        let error = format!(
            "No ED25519 host key is known for {token} and you have requested strict checking.\r\n\
             Host key verification failed.\r\nfatal: Could not read from remote repository.\n"
        );
        assert!(!is_key_changed(&error));
        Host::from_error(&error)
    };
    assert_eq!(unknown("[example.com]:2222"), Some(example()));
    assert_eq!(unknown("Example.COM:2222"), Some(example()));
    assert_eq!(unknown("Example.com"), Some(host("example.com", None)));
    assert_eq!(unknown("2001:DB8::1"), Some(host("2001:db8::1", None)));
    assert_eq!(unknown("[::1]:22"), Some(host("::1", Some(22))));
    assert_eq!(unknown("[]:22"), None);

    let changed = "@    WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!     @\n\
        Host key for example.org has changed and you have requested strict checking.\n\
        Host key verification failed.\n";
    assert!(is_key_changed(changed));
    assert!(is_key_changed("x has changed and you have y"));
    assert_eq!(Host::from_error(changed), Some(host("example.org", None)));

    for other in [
        "",
        "Permission denied (publickey).",
        "host key is known for ",
        "host key is known for example.com",
        "host key is known for example.com or",
        "host key is known for  and",
    ] {
        assert_eq!(Host::from_error(other), None, "{other}");
    }
    // The first place that fits.
    let twice = "host key is known for a or host key is known for b and";
    assert_eq!(Host::from_error(twice), Some(host("b", None)));
}

#[test]
fn a_remote_url_names_its_ssh_host() {
    for (url, name, port, known_as) in [
        (
            "ssh://git@host.example:2222/x.git",
            "host.example",
            Some(2222),
            "[host.example]:2222",
        ),
        (
            "ssh://git@Host.EXAMPLE/x.git",
            "host.example",
            None,
            "host.example",
        ),
        ("SSH://host.example", "host.example", None, "host.example"),
        ("ssh://h:22/x.git", "h", Some(22), "h"),
        ("git+ssh://u:p@s@h/x", "h", None, "h"),
        ("ssh+git://h/x@y", "h", None, "h"),
        ("ssh://git@[::1]:22/x.git", "::1", Some(22), "::1"),
        (
            "ssh://git@[::1]:2200/x.git",
            "::1",
            Some(2200),
            "[::1]:2200",
        ),
        ("ssh://[::1]/x.git", "::1", None, "::1"),
        ("ssh://h:/x", "h:", None, "h:"),
        ("ssh://h:+22/x", "h:+22", None, "h:+22"),
        (
            "ssh://h:99999999999/x",
            "h:99999999999",
            None,
            "h:99999999999",
        ),
        // Behind the short form's colon comes a path, never a port.
        (
            "git@Host.Example:2222/x.git",
            "host.example",
            None,
            "host.example",
        ),
        ("host.example:x/y@z", "host.example", None, "host.example"),
        ("git@[::1]:team/repo.git", "::1", None, "::1"),
        ("[::1]:repo.git", "::1", None, "::1"),
        (
            "-oProxyCommand=x:repo.git",
            "-oproxycommand=x",
            None,
            "-oproxycommand=x",
        ),
    ] {
        for has_drives in [false, true] {
            let found = Host::from_remote_url(url, has_drives);
            let found = found.unwrap_or_else(|| panic!("no host in {url}"));
            assert_eq!(found, host(name, port), "{url}");
            assert_eq!(found.known_hosts_name(), known_as);
        }
    }
    for url in [
        "",
        "https://github.com/x.git",
        "file:///x",
        "ssh:///x",
        "ssh://git@/x",
        "./a:b",
        "/a:b",
        "a/b",
        ":x",
        "git@:x",
        "[]:x",
        "[::1]",
    ] {
        assert_eq!(Host::from_remote_url(url, true), None, "{url}");
        assert_eq!(Host::from_remote_url(url, false), None, "{url}");
    }
    // A drive on Windows, a host elsewhere.
    for url in [r"C:\x", "C:/x", "c:/Users/me/repo.git"] {
        assert_eq!(Host::from_remote_url(url, true), None, "{url}");
        assert_eq!(Host::from_remote_url(url, false), Some(host("c", None)));
    }
}

const BAD_NAMES: [&str; 14] = [
    "-oProxyCommand=touch /tmp/pwned",
    "-p",
    "example.com evil.com",
    "exa\tmple.com",
    "a\nb",
    "",
    "evil.com,example.com",
    "*",
    "h?st",
    "!evil.com",
    "[x]",
    "a|b",
    "git@example.com",
    "h\u{f6}st",
];

#[test]
fn a_host_with_other_characters_is_refused() {
    for name in BAD_NAMES {
        let result = host(name, None).validate();
        assert_eq!(result, Err(HostKeyError::InvalidHost), "{name:?}");
    }
    for port in [0, -1, 65536, 70000, i64::MAX] {
        let result = host("a", Some(port)).validate();
        assert_eq!(result, Err(HostKeyError::InvalidPort));
    }
    for (name, port) in [("a-b_c.D", None), ("::1", Some(1)), ("a", Some(65535))] {
        assert_eq!(host(name, port).validate(), Ok(()));
    }
}

#[test]
fn only_the_key_lines_of_the_host_count() {
    let [ed25519, ecdsa] = example_lines();
    let upper = ed25519.replace("example", "EXAMPLE");
    let printed = [
        "# example.com:2222 SSH-2.0-OpenSSH_9.9",
        &ed25519,
        &format!("evil.example ssh-ed25519 {ED25519}"),
        &format!("example.com ssh-ed25519 {ED25519}"),
        "[example.com]:2222 ssh-dss AAAA",
        "[example.com]:2222 ssh-ed25519 AAAA\tevil",
        &format!("{ed25519} comment"),
        &format!(" {ed25519}"),
        &ecdsa,
        &upper,
        "not a key line at all",
    ];
    let key = |line: &str, key_type: &str, fingerprint: &str| Key {
        line: line.into(),
        key_type: key_type.into(),
        fingerprint: fingerprint.into(),
    };
    let expected = [
        key(&ed25519, "ssh-ed25519", ED25519_FINGERPRINT),
        key(&ecdsa, "ecdsa-sha2-nistp256", ECDSA_FINGERPRINT),
        key(&upper, "ssh-ed25519", ED25519_FINGERPRINT),
    ];
    for end in ["\n", "\r\n", "\r"] {
        assert_eq!(key_lines(&printed.join(end), &example()), expected);
    }
}

/// As .NET's `Base64.IsValid`, for a text without white space.
#[test]
fn a_key_must_be_base64() {
    let accepts = |blob: &str| {
        let line = format!("h ssh-rsa {blob}");
        !key_lines(&line, &host("h", None)).is_empty()
    };
    // The last two have bits that belong to no byte.
    for blob in ["AAAA", "AA==", "AAA=", "+/+/", "AB==", "AAB="] {
        assert!(accepts(blob), "{blob}");
    }
    for blob in [
        "",
        "A",
        "AA",
        "AAA",
        "AAAAA",
        "A===",
        "====",
        "AA=",
        "AA=A",
        "AA==AAAA",
        "AA-_",
        "AAA\u{e9}",
        "AAAA====",
    ] {
        assert!(!accepts(blob), "{blob}");
    }
}

#[test]
fn the_lines_of_a_scan_are_appended_as_they_are() {
    let lines = example_lines();
    let text = format!("{}\n{}\n", lines[0], lines[1]);
    let add = |known_hosts: &[u8]| {
        let addition = addition(&example(), &lines, known_hosts).unwrap();
        String::from_utf8(addition).unwrap()
    };
    assert_eq!(add(b""), text);
    assert_eq!(add(b"# a comment\n"), text);
    // Without a final newline; a hash that is none, and bytes that are no UTF-8.
    let existing = b"|1|abc=|def= ssh-ed25519 AAAAC3Nza\n# \xff\nold.example ssh-rsa AAAAB3Nza";
    assert_eq!(add(existing), format!("\n{text}"));

    let error = |host: &Host, lines: &[&str]| addition(host, lines, b"").unwrap_err();
    assert_eq!(error(&example(), &[]), HostKeyError::NoKeys);
    let line = lines[0].as_str();
    assert_eq!(error(&host("*", None), &[line]), HostKeyError::InvalidHost);
    // Every line must be one key of this host and nothing else.
    for bad in [
        "",
        "# comment",
        &format!("{line}\n"),
        &format!("{line}\n{line}"),
        &format!("{line}\nevil.example ssh-rsa AAAA"),
        "[example.com]:2222 ssh-dss AAAA",
        "evil.example ssh-rsa AAAA",
    ] {
        assert_eq!(
            error(&example(), &[line, bad]),
            HostKeyError::InvalidLine,
            "{bad:?}"
        );
    }
}

#[test]
fn a_changed_key_is_refused() {
    let lines = example_lines();
    let is_changed = |known_hosts: String| {
        let result = addition(&example(), &lines, known_hosts.as_bytes());
        match result {
            Ok(_) => false,
            Err(HostKeyError::KeyChanged) => true,
            Err(error) => panic!("{error:?}"),
        }
    };
    // How the file may name the host.
    for names in [
        "[example.com]:2222",
        "[EXAMPLE.com]:2222,other.example",
        "other.example,[example.com]:2222",
        "[*.com]:2222",
        "[example.co?]:2222",
        "*",
        "*,!other.example",
        "!other.example,*:2222",
        "[e*m*e.c*]:2*",
    ] {
        let line = |key| format!("# other\n{names} ssh-ed25519 {key}\n");
        assert!(is_changed(line(OTHER_ED25519)), "{names}");
        assert!(!is_changed(line(ED25519)), "{names}");
    }
    // Lines that are not for it.
    for names in [
        "example.com",
        "[example.com]:22",
        "[example.com]:22222",
        "*,![example.com]:2222",
        "![example.com]:2222,*",
        "![example.com]:2222",
        "[?.example.com]:2222",
        "[example.com]:222?2",
        "@cert-authority *",
        "@revoked *",
        "#*",
        "",
    ] {
        let line = format!("{names} ssh-ed25519 {OTHER_ED25519}\n");
        assert!(!is_changed(line), "{names}");
    }
    let name = "[example.com]:2222";
    // Tabs, more spaces, a comment, and the CR of a Windows editor.
    let spaced = format!(" \t{name}\t ssh-ed25519  {OTHER_ED25519} me@home\r\n");
    assert!(is_changed(spaced));
    assert!(!is_changed(format!("{name} ssh-ed25519 {ED25519}\r\n")));
    // Another type is no other key of the same type.
    assert!(!is_changed(format!("{name} ssh-rsa {OTHER_ED25519}\n")));
    assert!(!is_changed(format!("{name} ssh-ed25519\n")));
}

#[cfg(unix)]
mod tools {
    use super::*;
    use std::os::unix::fs::PermissionsExt;
    use std::path::{Path, PathBuf};
    use std::process::Command;
    use std::{env, fs, process};

    use histq_core::hostkey::scan;
    use histq_core::process::{CancelToken, FailureClass, GitCommand, GitError, StopMode};

    /// Removed at the end of the test.
    struct Folder(PathBuf);

    impl Folder {
        fn new(name: &str) -> Self {
            let folder = env::temp_dir().join(format!("histq-hostkey-{name}-{}", process::id()));
            let _ = fs::remove_dir_all(&folder);
            fs::create_dir(&folder).unwrap();
            Self(folder)
        }
    }

    impl Drop for Folder {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    fn keygen(args: &[&str], file: &Path) -> String {
        let mut command = Command::new("/usr/bin/ssh-keygen");
        let output = command.args(args).arg("-f").arg(file).output().unwrap();
        assert!(output.status.success(), "{output:?}");
        String::from_utf8(output.stdout).unwrap()
    }

    #[test]
    fn a_fingerprint_is_the_one_of_ssh_keygen() {
        let folder = Folder::new("keygen");
        for key_type in ["ed25519", "ecdsa", "rsa"] {
            let file = folder.0.join(key_type);
            keygen(&["-q", "-t", key_type, "-N", "", "-C", ""], &file);
            let file = file.with_extension("pub");
            let public = fs::read_to_string(&file).unwrap();
            let keys = key_lines(&format!("h {}\n", public.trim()), &host("h", None));
            // `256 SHA256:... no comment (ED25519)`
            let printed = keygen(&["-l", "-E", "sha256"], &file);
            assert_eq!(keys.len(), 1);
            assert_eq!(printed.split(' ').nth(1), Some(&*keys[0].fingerprint));
        }
    }

    /// `ssh-keygen -H` replaces the names by hashes.
    #[test]
    fn a_hashed_name_is_found() {
        let folder = Folder::new("hashed");
        let file = folder.0.join("known_hosts");
        let hashed = |name: &str, key: &str| {
            fs::write(&file, format!("{name} ssh-ed25519 {key}\n")).unwrap();
            keygen(&["-H"], &file);
            let text = fs::read(&file).unwrap();
            assert!(text.starts_with(b"|1|"));
            addition(&example(), &example_lines(), &text)
        };
        let name = "[example.com]:2222";
        assert_eq!(
            hashed(name, OTHER_ED25519).unwrap_err(),
            HostKeyError::KeyChanged
        );
        assert!(hashed(name, ED25519).is_ok());
        assert!(hashed("example.com", OTHER_ED25519).is_ok());
    }

    /// An `ssh-keyscan` that writes down its arguments and runs `script`.
    fn fake_keyscan(folder: &Folder, script: &str) -> GitCommand {
        let program = folder.0.join("ssh-keyscan");
        let args = folder.0.join("args");
        let script = format!(
            "#!/bin/sh\nprintf '%s\\n' \"$@\" > '{}'\n{script}\n",
            args.display()
        );
        fs::write(&program, script).unwrap();
        fs::set_permissions(&program, fs::Permissions::from_mode(0o700)).unwrap();
        let mut command = GitCommand::new(program, &folder.0, StopMode::KillTree);
        command.env = vec![("PATH".into(), "/usr/bin:/bin".into())];
        command
    }

    #[test]
    fn a_scan_asks_for_the_keys_of_the_host() {
        let folder = Folder::new("scan");
        let args = || fs::read_to_string(folder.0.join("args"));
        let cancel = CancelToken::new();
        let [line, _] = example_lines();

        // Refused before anything runs.
        let run = |script: &str, host: &Host| scan(fake_keyscan(&folder, script), host, &cancel);
        for name in BAD_NAMES {
            let error = run("", &host(name, None)).unwrap_err();
            assert_eq!(error, HostKeyError::InvalidHost);
        }
        let error = run("", &host("a", Some(70000))).unwrap_err();
        assert_eq!(error, HostKeyError::InvalidPort);
        assert!(args().is_err(), "it ran");

        let print = format!("echo '# comment'; echo '{line}'; echo '{line} evil'; exit 1");
        let keys = run(&print, &example()).unwrap();
        assert_eq!(keys.len(), 1);
        assert_eq!(
            (&keys[0].line, &*keys[0].fingerprint),
            (&line, ED25519_FINGERPRINT)
        );
        assert_eq!(
            args().unwrap(),
            "-T\n5\n-p\n2222\n-t\ned25519,ecdsa,rsa\n--\nexample.com\n"
        );
        assert_eq!(
            run(&print, &host("Example.com", None)).unwrap_err(),
            HostKeyError::NoKeys
        );
        assert_eq!(
            args().unwrap(),
            "-T\n5\n-t\ned25519,ecdsa,rsa\n--\nExample.com\n"
        );

        let failed = GitError::Failed {
            class: FailureClass::Other,
            exit_code: 2,
            signal: None,
            stderr_tail: "no\n".into(),
        };
        assert_eq!(
            run("echo no >&2; exit 2", &example()).unwrap_err(),
            HostKeyError::Scan(failed)
        );
        assert_eq!(
            run("exec yes", &example()).unwrap_err(),
            HostKeyError::Scan(GitError::TooMuchOutput {
                limit: 1024 * 1024,
                exit_code: 137
            })
        );
    }
}
