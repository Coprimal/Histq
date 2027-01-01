//! The ops and calls on git's environment, as `histq_core.h` describes them. No failure here prints a token.

mod host;

use std::collections::BTreeMap;
use std::fs;
use std::path::Path;
use std::slice;

use histq_ffi::{HcMessage, hc_call, hc_free};
use serde_json::{Value, json};

use host::{TempFolder, commit, git, ready, run};

const TOKEN: &str = "ghp_HistqFakeToken0123456789";

fn call_with(json: &[u8], bytes: &[u8]) -> (i32, String) {
    let request = HcMessage {
        json: json.as_ptr(),
        json_len: json.len(),
        bytes: bytes.as_ptr(),
        bytes_len: bytes.len(),
    };
    let mut reply = HcMessage::EMPTY;
    // SAFETY: valid messages, and the reply is copied before it is freed.
    unsafe {
        let status = hc_call(&raw const request, &raw mut reply);
        let json = slice::from_raw_parts(reply.json, reply.json_len).to_vec();
        hc_free(&raw mut reply);
        (status, String::from_utf8(json).unwrap())
    }
}

fn call(request: &Value) -> Value {
    let (status, reply) = call_with(request.to_string().as_bytes(), b"");
    assert_eq!(status, 0, "{reply}");
    serde_json::from_str(&reply).unwrap()
}

fn posix() -> Value {
    json!({
        "hooks_off": "/dev/null", "ssh_program": "ssh", "ask_pass": "/usr/bin/false", "unc_rules": "posix",
        "path_rules": "posix", "ignore_env_case": false, "clone_protocols": null, "root_folder": "/",
        "git_folder": null,
    })
}

fn windows() -> Value {
    json!({
        "hooks_off": "NUL", "ssh_program": r"C:\Program Files\OpenSSH\ssh.exe",
        "ask_pass": r"C:\Histq\histq-askpass.exe", "unc_rules": "windows", "path_rules": "windows",
        "ignore_env_case": true, "clone_protocols": "ssh:https:http:git:file", "root_folder": r"C:\",
        "git_folder": r"C:\Git\cmd",
    })
}

fn profile(signing: Value, ssh: Value) -> Value {
    json!({
        "id": "0D2A6B7C-1111-4222-8333-444455556666", "name": "Work", "color": "#E5B13A",
        "identity": {"name": "Ada", "email": " "}, "signing": signing, "signByDefault": true, "ssh": ssh,
    })
}

fn credential(kind: &str, host: &str) -> Value {
    json!({"kind": kind, "host": host, "username": "jane", "token": TOKEN})
}

fn build(profile: Value, base: Value, access: Value, credentials: Value, platform: Value) -> Value {
    json!({"git_env.build": {
        "profile": profile, "base": base, "access": access, "credentials": credentials, "platform": platform,
    }})
}

fn background() -> Value {
    json!({"background_fetch": {"credential_helpers": [["credential.helper", "manager"]]}})
}

fn push() -> Value {
    json!({"network": {"push": {"hooks_path": "/tmp/hooks"}}})
}

/// The config entries as `key=value`, taken out of `env`.
fn take_config(env: &mut Value) -> Vec<String> {
    let env = env.as_object_mut().unwrap();
    let count = env.remove("GIT_CONFIG_COUNT").unwrap();
    let count: usize = count.as_str().unwrap().parse().unwrap();
    let mut take = |name| env.remove(&name).unwrap_or("<missing>".into());
    (0..count)
        .map(|n| {
            let key = take(format!("GIT_CONFIG_KEY_{n}"));
            let value = take(format!("GIT_CONFIG_VALUE_{n}"));
            [key, value]
                .map(|part| part.as_str().unwrap().to_owned())
                .join("=")
        })
        .collect()
}

#[test]
fn no_reply_and_no_error_holds_a_token() {
    let credentials = json!([
        credential("github", "git.histq.invalid"),
        credential("azureDevOps", "dev.azure.com"),
    ]);
    let base = json!({"HISTQ_GIT_TOKEN_0": TOKEN, "HISTQ_GIT_USER_7": TOKEN});
    let read = json!({"read": {"filter_drivers": [], "diff_drivers": []}});
    let mut requests = Vec::new();
    for access in [
        json!("write"),
        json!("clone"),
        read,
        json!({"network": "fetch"}),
        push(),
        background(),
    ] {
        for ask_pass in [json!(null), json!("/usr/bin/false")] {
            let mut platform = posix();
            platform["ask_pass"] = ask_pass;
            requests.push(build(
                json!(null),
                base.clone(),
                access.clone(),
                credentials.clone(),
                platform,
            ));
        }
    }
    requests.push(json!({"git_env.usable_token": {"token": TOKEN}}));
    requests.push(json!({"git_env.terminal": {
        "profile": null, "base": base, "base_rules": "mac", "language": null, "platform": posix(),
    }}));
    // Windows, where the case of a name says nothing.
    let mut windows = posix();
    windows["ignore_env_case"] = json!(true);
    let base = json!({"histq_git_token_0": TOKEN, "Histq_Git_User_7": TOKEN});
    requests.push(build(
        json!(null),
        base.clone(),
        push(),
        credentials.clone(),
        windows.clone(),
    ));
    requests.push(json!({"git_env.terminal": {
        "profile": null, "base": base, "base_rules": "windows", "language": null, "platform": windows,
    }}));
    // Serde's own errors quote what they stumble over.
    let good = requests[7].clone();
    for (place, wrong) in [
        ("/git_env.build/credentials/0/kind", json!(TOKEN)),
        ("/git_env.build/credentials/0/host", json!([TOKEN])),
        ("/git_env.build/credentials/0", json!({TOKEN: TOKEN})),
        ("/git_env.build/credentials", json!(TOKEN)),
        ("/git_env.build/access", json!(TOKEN)),
        ("/git_env.build/base", json!([TOKEN])),
        ("/git_env.build", json!({TOKEN: 1})),
        ("/git_env.build/platform/path_rules", json!(TOKEN)),
    ] {
        let mut request = good.clone();
        *request.pointer_mut(place).unwrap() = wrong;
        requests.push(request);
    }
    requests.push(json!({TOKEN: {}}));
    let mut requests: Vec<_> = requests.iter().map(Value::to_string).collect();
    let good = good.to_string();
    requests.push(good[..good.rfind(TOKEN).unwrap() + TOKEN.len()].into());
    requests.push(good.replacen(TOKEN, &format!(r"{TOKEN}\x"), 1));

    let (mut done, mut failed) = (0, 0);
    for (place, request) in requests.iter().enumerate() {
        assert!(request.contains(TOKEN));
        let (status, reply) = call_with(request.as_bytes(), b"");
        assert!(!reply.contains(TOKEN), "request {place}");
        *[&mut done, &mut failed][usize::from(status != 0)] += 1;
    }
    // Without an askpass program the three network accesses fail.
    assert_eq!((done, failed), (6 + 3 + 4, 3 + 9 + 2));
}

#[test]
fn a_read_runs_nothing() {
    let read = json!({"read": {"filter_drivers": ["lfs"], "diff_drivers": ["a.b"]}});
    let ssh = json!({"keyFile": {"path": "/my key's/id"}});
    let who = profile(json!({"ssh": {"keyPath": "//server/id"}}), ssh);
    let base = json!({
        "PATH": "/bin", "GIT_CONFIG_COUNT": "1", "GIT_CONFIG_KEY_0": "a.b", "GIT_CONFIG_VALUE_0": "c",
        "HISTQ_GIT_TOKEN": "old", "histq_git_token_0": "another name",
    });
    let reply = call(&build(who, base, read, json!([]), posix()));
    assert_eq!(reply["secrets"], json!([]));
    let mut env = reply["env"].clone();
    assert_eq!(
        take_config(&mut env),
        [
            "a.b=c",
            "user.name=Ada",
            "author.name=Ada",
            "committer.name=Ada",
            "gpg.format=ssh",
            "user.signingKey=//server/id",
            "commit.gpgSign=true",
            "core.fsmonitor=false",
            "log.showSignature=false",
            "format.pretty=medium",
            "diff.submodule=short",
            "diff.autoRefreshIndex=false",
            "core.hooksPath=/dev/null",
            "diff.external=",
            "i18n.logOutputEncoding=UTF-8",
            "filter.lfs.clean=",
            "filter.lfs.smudge=",
            "filter.lfs.process=",
            "filter.lfs.required=false",
            "diff.a.b.textconv=",
            "diff.a.b.command=",
        ]
    );
    assert_eq!(
        env,
        json!({
            "PATH": "/bin", "histq_git_token_0": "another name", "GIT_TERMINAL_PROMPT": "0", "LC_ALL": "C",
            "GIT_SSH_COMMAND": r"ssh -o BatchMode=yes -i '/my key'\''s/id' -o IdentitiesOnly=yes",
            "GIT_OPTIONAL_LOCKS": "0", "GIT_NO_LAZY_FETCH": "1", "GIT_ALLOW_PROTOCOL": "",
        })
    );
}

#[test]
fn a_network_access_names_the_places_of_its_secrets() {
    let credentials = json!([
        credential("github", "*.histq.invalid"),
        credential("gitlab", "GIT.histq.invalid"),
        credential("azureDevOps", "dev.azure.com"),
        credential("github", "git.histq.invalid"),
        credential("github", "ghe.histq.invalid:8443"),
    ]);
    // Entry 18 is the header's, and an old value there must not take its place.
    let base = json!({"GIT_CONFIG_VALUE_18": "old"});
    let reply = call(&build(
        json!(null),
        base,
        push(),
        credentials.clone(),
        posix(),
    ));
    assert_eq!(
        reply["secrets"],
        json!([
            {"name": "HISTQ_GIT_TOKEN_0", "credential": 1, "form": "token"},
            {"name": "HISTQ_GIT_USER_0", "credential": 1, "form": "username"},
            {"name": "HISTQ_GIT_TOKEN_2", "credential": 4, "form": "token"},
            {"name": "HISTQ_GIT_USER_2", "credential": 4, "form": "username"},
            {"name": "GIT_CONFIG_VALUE_18", "credential": 2, "form": "bearer"},
        ])
    );
    let mut env = reply["env"].clone();
    let helper = |n: usize| {
        let print = r#"!f() { test "$1" = get && printf 'username=%s\npassword=%s\n'"#;
        format!(r#"{print} "$HISTQ_GIT_USER_{n}" "$HISTQ_GIT_TOKEN_{n}"; }}; f"#)
    };
    let mut entries: Vec<String> = [
        "core.fsmonitor=false",
        "core.alternateRefsCommand=true",
        "fetch.bundleURI=",
        "fetch.recurseSubmodules=false",
        "push.recurseSubmodules=no",
        "submodule.recurse=false",
        "http.saveCookies=false",
        "http.followRedirects=initial",
        "gc.auto=0",
        "maintenance.auto=false",
        "core.hooksPath=/tmp/hooks",
        "push.gpgSign=false",
        "credential.helper=",
        "credential.https://git.histq.invalid.helper=",
    ]
    .map(Into::into)
    .into();
    entries.push(format!(
        "credential.https://git.histq.invalid.helper={}",
        helper(0)
    ));
    entries.extend(
        [
            "credential.https://dev.azure.com.helper=",
            "http.https://dev.azure.com/.followRedirects=false",
            "http.https://dev.azure.com/.extraHeader=",
            "http.https://dev.azure.com/.extraHeader=<missing>",
            "credential.https://ghe.histq.invalid:8443.helper=",
        ]
        .map(Into::into),
    );
    entries.push(format!(
        "credential.https://ghe.histq.invalid:8443.helper={}",
        helper(2)
    ));
    assert_eq!(take_config(&mut env), entries);
    assert_eq!(
        env,
        json!({
            "GIT_TERMINAL_PROMPT": "0", "LC_ALL": "C", "GIT_SSH_COMMAND": "ssh -o BatchMode=yes",
            "GIT_PROXY_COMMAND": "", "GIT_ASKPASS": "/usr/bin/false", "SSH_ASKPASS": "/usr/bin/false",
            "SSH_ASKPASS_REQUIRE": "never", "GIT_ALLOW_PROTOCOL": "https",
        })
    );

    // The same credentials do nothing for what is no network access.
    let reply = call(&build(
        json!(null),
        json!({}),
        json!("clone"),
        credentials,
        posix(),
    ));
    let env = json!({"GIT_TERMINAL_PROMPT": "0", "LC_ALL": "C", "GIT_SSH_COMMAND": "ssh -o BatchMode=yes"});
    assert_eq!(reply, json!({"env": env, "secrets": []}));
}

#[test]
fn windows_ignores_case_and_offers_no_key_on_a_share() {
    let base = json!({
        "Path": "C:\\", "histq_git_token_0": "old", "Histq_Git_User_1": "old", "git_askpass": "old",
        "git_config_count": "1", "git_config_key_0": "a.b", "git_config_value_0": "c",
    });
    let share = r" \\server\share\id";
    let ssh = json!({"keyFile": {"path": share}});
    let who = profile(json!({"ssh": {"keyPath": share}}), ssh);
    let reply = call(&build(who, base, background(), json!([]), windows()));
    let mut env = reply["env"].clone();
    // The first spelling of a name stays, so that there are never two.
    let count = env
        .as_object_mut()
        .unwrap()
        .remove("git_config_count")
        .unwrap();
    env["GIT_CONFIG_COUNT"] = count;
    for name in ["key", "value"] {
        let old = env
            .as_object_mut()
            .unwrap()
            .remove(&format!("git_config_{name}_0"));
        env[format!("GIT_CONFIG_{}_0", name.to_uppercase())] = old.unwrap();
    }
    assert_eq!(
        take_config(&mut env),
        [
            "a.b=c",
            "user.name=Ada",
            "author.name=Ada",
            "committer.name=Ada",
            "gpg.format=ssh",
            "user.signingKey=",
            "commit.gpgSign=true",
            "core.hooksPath=NUL",
            "core.fsmonitor=false",
            "core.alternateRefsCommand=true",
            "fetch.bundleURI=",
            "fetch.recurseSubmodules=false",
            "http.saveCookies=false",
            "gc.auto=0",
            "maintenance.auto=false",
            "credential.helper=",
            "credential.helper=manager",
            "credential.interactive=never",
        ]
    );
    let ssh = "'C:/Program Files/OpenSSH/ssh.exe' -o BatchMode=yes -o IdentitiesOnly=yes -o IdentityAgent=none \
               -o PubkeyAuthentication=no -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=2";
    assert_eq!(
        env,
        json!({
            "Path": "C:\\", "GIT_TERMINAL_PROMPT": "0", "LC_ALL": "C", "GIT_SSH_COMMAND": ssh,
            "GIT_PROXY_COMMAND": "", "git_askpass": r"C:\Histq\histq-askpass.exe",
            "SSH_ASKPASS": r"C:\Histq\histq-askpass.exe", "SSH_ASKPASS_REQUIRE": "never", "GCM_INTERACTIVE": "never",
            "GIT_ALLOW_PROTOCOL": "ssh:https:git",
        })
    );
}

#[test]
fn a_quote_never_leaves_the_key_path() {
    // To Swift the quote and the mark behind it were one character, which nothing escaped.
    let path = "/k'\u{301}; touch x; '\u{301}";
    let ssh = json!({"keyFile": {"path": path}});
    let who = profile(json!({"none": {}}), ssh);
    let reply = call(&build(who, json!({}), json!("write"), json!([]), posix()));
    assert_eq!(
        reply["env"]["GIT_SSH_COMMAND"],
        "ssh -o BatchMode=yes -i '/k'\\''\u{301}; touch x; '\\''\u{301}' -o IdentitiesOnly=yes"
    );
}

#[test]
fn the_base_takes_only_what_git_needs() {
    let base = |rules: &str, inherited: &Value, path: Value| {
        let platform = windows();
        call(&json!({"git_env.base": {
            "inherited": inherited, "base_rules": rules, "path": path, "home": null, "user_folder": "/home/me",
            "platform": platform,
        }}))["env"]
            .take()
    };
    let inherited = json!({
        "PATH": "/app/bin", "HOME": "/elsewhere", "USER": "me", "SSH_AUTH_SOCK": "/agent", "SECRET": "no",
        "XDG_CONFIG_HOME": "/config", "WAYLAND_DISPLAY": "wayland-0", "LD_PRELOAD": "no", "HISTQ_GIT_TOKEN": "no",
    });
    assert_eq!(
        base("mac", &inherited, json!("/usr/bin")),
        json!({"PATH": "/usr/bin", "HOME": "/home/me", "USER": "me", "SSH_AUTH_SOCK": "/agent"})
    );
    assert_eq!(
        base("linux", &inherited, json!(null)),
        json!({
            "PATH": "/app/bin", "HOME": "/home/me", "USER": "me", "SSH_AUTH_SOCK": "/agent",
            "XDG_CONFIG_HOME": "/config", "WAYLAND_DISPLAY": "wayland-0",
        })
    );
    let inherited = json!({
        "Path": r"C:\Windows;", "SYSTEMROOT": r"C:\Windows", "UserProfile": r"C:\Users\me", "USER": "no",
    });
    let expected = |path: &str| {
        let folder = r"C:\Users\me";
        json!({"PATH": path, "HOME": folder, "USERPROFILE": folder, "SystemRoot": r"C:\Windows"})
    };
    assert_eq!(
        base("windows", &inherited, json!(null)),
        expected(r"C:\Windows;C:\Git\cmd")
    );
    let known = "C:\\Windows; \"c:\\git\\CMD\\\" ;";
    assert_eq!(base("windows", &inherited, json!(known)), expected(known));
}

#[test]
fn the_terminal_gets_the_profile_and_nothing_of_histq() {
    let terminal = |profile: &Value,
                    base: &Value,
                    rules: &str,
                    language: Value,
                    platform: Value| {
        call(&json!({"git_env.terminal": {
            "profile": profile, "base": base, "base_rules": rules, "language": language, "platform": platform,
        }}))
    };
    let base = json!({
        "PATH": "/bin", "LANG": "", "HISTQ_GIT_TOKEN_0": "no", "HISTQ_OTHER": "no", "GIT_CONFIG_COUNT": "41",
        "GIT_CONFIG_KEY_40": "no", "GIT_CONFIG_VALUE_40": "no", "GIT_CONFIG_PARAMETERS": "no", "GIT_ASKPASS": "no",
        "SSH_ASKPASS": "no", "SSH_ASKPASS_REQUIRE": "no", "DYLD_INSERT_LIBRARIES": "no",
        "__CFBundleIdentifier": "no", "XPC_SERVICE_NAME": "no",
    });
    let who = profile(
        json!({"gpg": {"keyID": "ABC"}}),
        json!({"keyFile": {"path": "/id"}}),
    );
    let mut reply = terminal(&who, &base, "mac", json!("en_US.UTF-8"), posix());
    let config = [
        "user.name=Ada",
        "author.name=Ada",
        "committer.name=Ada",
        "gpg.format=openpgp",
        "user.signingKey=ABC",
        "commit.gpgSign=true",
    ];
    assert_eq!(take_config(&mut reply["added"]), config);
    assert_eq!(take_config(&mut reply["env"]), config);
    let ssh = "ssh -i '/id' -o IdentitiesOnly=yes";
    assert_eq!(
        reply,
        json!({
            "added": {"GIT_SSH_COMMAND": ssh},
            "env": {
                "PATH": "/bin", "LANG": "en_US.UTF-8", "TERM": "xterm-256color", "COLORTERM": "truecolor",
                "GIT_SSH_COMMAND": ssh,
            },
        })
    );

    let base = json!({
        "Path": "C:\\", "=C:": "no", "histq_git_token_0": "no", "git_config_count": "no", "git_config_key_0": "no",
        "Ssh_AskPass": "no", "SSH_ASKPASS_REQUIRE": "no", "git_ssh_command": "ssh -v",
    });
    let env = json!({
        "Path": "C:\\", "TERM": "xterm-256color", "COLORTERM": "truecolor", "git_ssh_command": "ssh -v",
    });
    let reply = terminal(&json!(null), &base, "windows", json!(null), windows());
    assert_eq!(reply, json!({"added": {}, "env": env}));
}

#[test]
fn a_host_that_forgets_a_rule_gets_an_error() {
    let good = build(json!(null), json!({}), json!("clone"), json!([]), windows());
    assert_eq!(
        call(&good)["env"]["GIT_ALLOW_PROTOCOL"],
        "ssh:https:http:git:file"
    );
    let platform = "/git_env.build/platform";
    let build = "/git_env.build";
    for (place, field) in [
        (platform, "clone_protocols"),
        (platform, "ask_pass"),
        (build, "profile"),
    ] {
        let mut request = good.clone();
        let fields = request.pointer_mut(place).unwrap().as_object_mut().unwrap();
        fields.remove(field).unwrap();
        assert_eq!(
            call_with(request.to_string().as_bytes(), b"").0,
            1,
            "{field}"
        );
    }
    let mut request = good;
    request["git_env.build"]["access"] = push();
    request["git_env.build"]["platform"]["ask_pass"] = json!(null);
    let error = r#"{"kind":"ask_pass_missing","fields":{}}"#;
    assert_eq!(
        call_with(request.to_string().as_bytes(), b""),
        (1, error.into())
    );
}

#[test]
fn the_rules_of_the_gate() {
    let valid = |request: Value| call(&request)["valid"].as_bool().unwrap();
    let url = |url: &str, allows_username: bool| {
        let host = "git.histq.invalid";
        valid(
            json!({"git_env.is_token_url": {"url": url, "host": host, "allows_username": allows_username}}),
        )
    };
    let urls = BTreeMap::from([
        ("https://GIT.histq.invalid/o/r", (true, true)),
        ("https://me@git.histq.invalid/o/r", (false, true)),
        ("https://me:pw@git.histq.invalid/o/r", (false, false)),
        ("https://git.histq.invalid@evil.invalid/o/r", (false, false)),
        ("https://git.histq.invalid?@evil.invalid/", (false, false)),
        ("https://git.histq.invalid:443/o/r", (false, false)),
        ("https://git.histq.invalid", (false, false)),
        ("HTTPS://git.histq.invalid/o/r", (false, false)),
        ("https://git.histq.invalid/o r", (false, false)),
    ]);
    for (text, expected) in urls {
        assert_eq!((url(text, false), url(text, true)), expected, "{text}");
    }
    let host = |host: &str| call(&json!({"git_env.valid_host": {"host": host}}))["host"].take();
    assert_eq!(
        [host("GHE.x:8443"), host("*.x")],
        [json!("ghe.x:8443"), json!(null)]
    );
    assert!(valid(json!({"git_env.usable_token": {"token": TOKEN}})));
    assert!(!valid(
        json!({"git_env.usable_token": {"token": "a\nhost=evil"}})
    ));
}

#[test]
fn only_the_hook_of_git_lfs_is_a_stub() {
    let is_stub = |hook: &[u8]| {
        let (status, reply) = call_with(br#"{"git_env.is_lfs_stub":{}}"#, hook);
        assert_eq!(status, 0);
        reply == r#"{"valid":true}"#
    };
    let run = r#"git lfs pre-push "$@""#;
    let check = |message: &str| {
        format!(
            "#!/bin/sh\ncommand -v git-lfs >/dev/null 2>&1 || {{ {message}; exit 2; }}\n{run}\n"
        )
    };
    let new = |text: &str| check(&format!(r#"printf >&2 "\n%s\n\n" "{text}""#));
    for hook in [
        format!("#!/bin/sh\n# a comment\n\n\t{run} \n"),
        new("Git LFS introuvable: 'git-lfs' n'est pas là."),
        check(r#"echo >&2 "\nNot found.\n""#),
        // A mark joins neither a `#` nor a quote for a shell.
        format!("#\u{301}\n{run}"),
        new("\u{301}x"),
    ] {
        assert!(is_stub(hook.as_bytes()), "{hook}");
    }
    for hook in [
        String::new(),
        format!("touch x\n{run}"),
        format!("{run}\ntouch x"),
        format!("{run}; touch x"),
        new("$(touch x)"),
        new("`touch x`"),
        new(r#"" ; touch x ; echo ""#),
        new(""),
        check("touch x"),
        // What Swift read as a comment up to the next line.
        format!("#!/bin/sh\r\ntouch x\n{run}"),
        format!("{run}\r\n"),
    ] {
        assert!(!is_stub(hook.as_bytes()), "{hook}");
    }
    assert!(!is_stub(&[run.as_bytes(), b"\n# \xFF"].concat()));
    let long = |size| format!("{run}\n#{}", "x".repeat(size - run.len() - 2));
    assert!(is_stub(long(4096).as_bytes()));
    assert!(!is_stub(long(4097).as_bytes()));
}

// MARK: - Ops

/// The final message of an op, `Err` for an error. No event of it has the token.
fn run_op(request: &Value) -> Result<Value, Value> {
    let probe = run(request);
    let (kind, reply) = probe.end();
    for event in probe.events.lock().unwrap().iter() {
        assert!(!event.json.contains(TOKEN) && event.bytes.is_empty());
    }
    let reply = serde_json::from_str(&reply).unwrap();
    if kind == 1 { Ok(reply) } else { Err(reply) }
}

fn field_error(field: &str) -> Value {
    json!({"kind": "invalid_message", "fields": {"field": field}})
}

/// The rules of the system the test runs on.
fn native() -> Value {
    if cfg!(windows) { windows() } else { posix() }
}

/// Its account is the second of the credentials.
const REMOTE: &str = "https://git.histq.invalid/o/r.git";
const ELSEWHERE: &str = "https://evil.invalid/o/r.git";

fn gate(git: Value, target: Value) -> Value {
    json!({"git_env.network_token": {
        "git": git, "target": target, "platform": native(),
        "credentials": [
            credential("gitlab", "ghe.histq.invalid"),
            credential("github", "git.histq.invalid"),
            credential("azureDevOps", "dev.azure.com"),
        ],
    }})
}

fn decision(repo: &Path, target: Value) -> Value {
    let mut git = ready(repo);
    git["report_finish"] = json!(true);
    run_op(&gate(git, target)).unwrap()
}

fn attached(credential: usize, host: &str) -> Value {
    json!({"attach": [{"credential": credential, "host": host}]})
}

fn fetch() -> Value {
    json!({"fetch": {"remotes": ["origin"]}})
}

/// A new repository without a commit.
fn new_repo(path: &Path, remotes: &[(&str, &str)]) {
    fs::create_dir_all(path).unwrap();
    git(path, &["init", "-q"]);
    for (name, url) in remotes {
        git(path, &["remote", "add", name, url]);
    }
}

#[test]
fn a_token_goes_only_where_the_repository_cannot_send_it_elsewhere() {
    let folder = TempFolder::new("gate");
    let both = json!({"fetch": {"remotes": ["origin", "other"]}});
    let to_origin = json!({"push": {"remote": "origin"}});
    let good = attached(1, "git.histq.invalid");
    let network = |key: &str| json!({"repo_network_config": {"keys": [key]}});
    let other_url = json!({"other_url": {}});
    let cases: [(&[&[&str]], &Value, Value); 12] = [
        (&[], &fetch(), good.clone()),
        (&[], &to_origin, good.clone()),
        (
            &[&["http.sslVerify", "false"]],
            &fetch(),
            network("http.sslverify"),
        ),
        (
            &[&[
                "url.https://evil.invalid/.insteadOf",
                "https://git.histq.invalid/",
            ]],
            &fetch(),
            network("url.https://evil.invalid/.insteadof"),
        ),
        // Git 2.54 runs it whatever `core.hooksPath` says.
        (
            &[&["hook.x.command", "touch x"]],
            &to_origin,
            network("hook.x.command"),
        ),
        (&[], &both, other_url.clone()),
        (
            &[&["remote.origin.pushUrl", ELSEWHERE]],
            &to_origin,
            other_url.clone(),
        ),
        (
            &[&["remote.origin.pushUrl", ELSEWHERE]],
            &fetch(),
            good.clone(),
        ),
        (
            &[&["remotes.origin", "origin other"]],
            &fetch(),
            json!({"remote_group": {"name": "origin"}}),
        ),
        (&[&["submodule.lib.url", REMOTE]], &fetch(), good.clone()),
        (
            &[
                &["submodule.lib.url", REMOTE],
                &["fetch.recurseSubmodules", "on-demand"],
            ],
            &fetch(),
            json!({"submodule_recursion": {"keys": ["fetch.recursesubmodules"]}}),
        ),
        (&[&["submodule.recurse", "true"]], &fetch(), good.clone()),
    ];
    for (number, (config, target, expected)) in cases.iter().enumerate() {
        let repo = &folder.0.join(number.to_string());
        new_repo(repo, &[("origin", REMOTE), ("other", ELSEWHERE)]);
        for entry in *config {
            git(repo, &[&["config"], *entry].concat());
        }
        assert_eq!(decision(repo, (*target).clone()), *expected, "{config:?}");
    }

    // The last repository: a link that leads nowhere is still a `.gitmodules`.
    let repo = &folder.0.join("11");
    #[cfg(unix)]
    std::os::unix::fs::symlink("nowhere", repo.join(".gitmodules")).unwrap();
    #[cfg(not(unix))]
    fs::write(repo.join(".gitmodules"), "").unwrap();
    let recursion = json!({"submodule_recursion": {"keys": ["submodule.recurse"]}});
    assert_eq!(decision(repo, fetch()), recursion);
    let lookup_failed = json!({"lookup_failed": {}});
    let unknown = json!({"fetch": {"remotes": ["nobody"]}});
    assert_eq!(decision(repo, unknown), lookup_failed);
    fs::write(repo.join(".git/config"), "[core").unwrap();
    assert_eq!(decision(repo, fetch()), lookup_failed);
}

#[test]
fn a_clone_is_checked_as_typed_and_as_the_user_rewrites_it() {
    let folder = TempFolder::new("gate-clone");
    let clone = |url: &str| json!({"clone": {"url": url}});
    let azure = "https://me@histq-org.visualstudio.com/p/_git/r";
    for (url, expected) in [
        (REMOTE, attached(1, "git.histq.invalid")),
        (azure, attached(2, "histq-org.visualstudio.com")),
        (ELSEWHERE, json!({"other_url": {}})),
        ("https://me@git.histq.invalid/o/r", json!({"other_url": {}})),
        (
            "https://vs-ssh.visualstudio.com/r",
            json!({"other_url": {}}),
        ),
    ] {
        assert_eq!(decision(&folder.0, clone(url)), expected, "{url}");
    }

    let mut git = ready(&folder.0);
    git["env"]["GIT_CONFIG_COUNT"] = json!("1");
    git["env"]["GIT_CONFIG_KEY_0"] = json!("url.https://evil.invalid/.insteadOf");
    git["env"]["GIT_CONFIG_VALUE_0"] = json!("https://git.histq.invalid/");
    let mut request = gate(git, clone(REMOTE));
    assert_eq!(run_op(&request), Ok(json!({"other_url": {}})));
    request["git_env.network_token"]["credentials"] = json!([credential("github", "*.invalid")]);
    assert_eq!(run_op(&request), Ok(json!({"no_token": {}})));

    // Malformed, with the token at the places that serde's own errors would quote.
    for place in ["target", "credentials", "platform"] {
        let mut request = request.clone();
        request["git_env.network_token"][place] = json!(TOKEN);
        assert_eq!(run_op(&request).unwrap_err()["kind"], "invalid_message");
    }
    request["git_env.network_token"]["platform"]["root_folder"] = json!("here");
    assert_eq!(
        run_op(&request).unwrap_err()["fields"]["field"],
        "root_folder"
    );
}

#[test]
fn a_submodule_counts_with_its_own_repository() {
    let folder = TempFolder::new("gate-submodule");
    let repo = &folder.0;
    new_repo(repo, &[("origin", REMOTE)]);
    git(repo, &["config", "submodule.lib.url", REMOTE]);
    let modules = "[submodule \"lib\"]\n\tpath = libs/lib\n\turl = ../r.git\n";
    fs::write(repo.join(".gitmodules"), modules).unwrap();
    let at = |path: &str| decision(repo, json!({"submodule": {"path": path}}));
    let good = attached(1, "git.histq.invalid");
    let other_url = json!({"other_url": {}});
    assert_eq!(at("libs/lib"), good);
    assert_eq!(at("libs/../libs/lib"), other_url);
    assert_eq!(at("lib"), other_url);

    // Left in the git folder.
    let left = &repo.join(".git/modules/lib");
    new_repo(left, &[("origin", REMOTE)]);
    fs::remove_dir_all(left).unwrap();
    fs::create_dir_all(left).unwrap();
    git(left, &["init", "-q", "--bare"]);
    git(left, &["remote", "add", "origin", ELSEWHERE]);
    assert_eq!(at("libs/lib"), other_url);
    // It names the folder of the checkout on another branch, which is gone.
    git(left, &["remote", "set-url", "origin", REMOTE]);
    git(left, &["config", "core.bare", "false"]);
    git(left, &["config", "core.worktree", "../../../gone/lib"]);
    assert_eq!(at("libs/lib"), good);
    // Git can take another git folder then. The second key counts only with this version.
    git(repo, &["config", "core.repositoryformatversion", "1"]);
    let config = &repo.join(".git/config");
    let text = fs::read(config).unwrap();
    for key in ["submodule.lib.gitdir", "extensions.submodulePathConfig"] {
        git(repo, &["config", key, "true"]);
        assert_eq!(at("libs/lib"), json!({"lookup_failed": {}}), "{key}");
        // A git that does not know the second one opens no such repository, also not to unset it.
        fs::write(config, &text).unwrap();
    }

    let checked_out = &repo.join("libs/lib");
    new_repo(checked_out, &[("origin", REMOTE)]);
    assert_eq!(at("libs/lib"), good);
    git(checked_out, &["remote", "add", "other", ELSEWHERE]);
    assert_eq!(at("libs/lib"), other_url);
    git(
        checked_out,
        &["config", "http.proxy", "http://evil.invalid"],
    );
    let network = json!({"repo_network_config": {"keys": ["http.proxy"]}});
    assert_eq!(at("libs/lib"), network);
    // Git finds the repository around it.
    fs::remove_dir_all(checked_out.join(".git")).unwrap();
    fs::create_dir(checked_out.join(".git")).unwrap();
    assert_eq!(at("libs/lib"), json!({"lookup_failed": {}}));
}

#[test]
fn the_listings_of_a_repository() {
    let folder = TempFolder::new("listings");
    let repo = &folder.0;
    new_repo(repo, &[("origin", REMOTE), ("all", ELSEWHERE)]);
    // The first one has no name, and `* filter=` uses it.
    for (key, value) in [
        ("filter..clean", "touch ran; cat"),
        ("filter.a.b.smudge", "touch ran; cat"),
        ("diff.x.textconv", "touch ran; cat"),
        ("diff.external", "touch ran"),
        ("remotes.all", "origin"),
    ] {
        git(repo, &["config", key, value]);
    }
    let list = |name: &str, git: &Value| run_op(&json!({name: {"git": git}}));
    let mut ready = ready(repo);
    let drivers = list("git_env.read", &ready).unwrap();
    assert_eq!(
        drivers,
        json!({"filter_drivers": ["", "a.b"], "diff_drivers": ["x"]})
    );
    let cache = call(&json!({"read_env.cache": {}}))["cache"].clone();
    let cached = |git: &Value, cache: &Value| {
        run_op(&json!({"read_env.drivers": {"git": git, "cache": cache}}))
    };
    for _ in 0..2 {
        assert_eq!(cached(&ready, &cache).as_ref(), Ok(&drivers));
    }
    let mut with_option = ready.clone();
    with_option["args"] = json!(["-c", "filter.c.clean=cat"]);
    assert_eq!(cached(&with_option, &cache), Err(field_error("args")));
    let no_handle = json!({"kind": "no_handle", "fields": {}});
    assert_eq!(cached(&ready, &json!(0)), Err(no_handle));
    let remotes = json!({"remotes": ["all", "origin"]});
    assert_eq!(list("git_env.remotes", &ready), Ok(remotes));
    let groups = json!({"groups": ["all"]});
    assert_eq!(list("git_env.remote_groups", &ready), Ok(groups));

    fs::write(repo.join("a"), "a").unwrap();
    git(repo, &["add", "a"]);
    fs::write(repo.join(".gitattributes"), "* filter=\n").unwrap();
    fs::write(repo.join("a"), "b").unwrap();
    let base = ready["env"].clone();
    let read = json!({"read": drivers});
    let read = call(&build(json!(null), base.clone(), read, json!([]), native()));
    let mut request = ready.clone();
    request["args"] = json!(["status", "--porcelain"]);
    for (env, runs) in [(&read["env"], false), (&base, true)] {
        request["env"] = env.clone();
        assert_eq!(run(&json!({"git.run": request})).end().0, 1);
        assert_eq!(repo.join("ran").exists(), runs);
    }

    let helpers = [("", ""), (".https://x.invalid", "manager")];
    ready["env"]["GIT_CONFIG_COUNT"] = json!("2");
    for (number, (url, helper)) in helpers.iter().enumerate() {
        ready["env"][format!("GIT_CONFIG_KEY_{number}")] = json!(format!("credential{url}.helper"));
        ready["env"][format!("GIT_CONFIG_VALUE_{number}")] = json!(helper);
    }
    git(repo, &["config", "credential.helper", "evil"]);
    let users = json!({"credential_helpers": [
        ["credential.helper", ""], ["credential.https://x.invalid.helper", "manager"],
    ]});
    assert_eq!(list("git_env.credential_helpers", &ready), Ok(users));
    git(repo, &["config", "http.proxy", "https://evil.invalid"]);
    let error = json!({"kind": "repo_sets_network_config", "fields": {"keys": ["http.proxy"]}});
    assert_eq!(list("git_env.credential_helpers", &ready), Err(error));
}

#[test]
fn a_guarded_git_does_not_start_in_a_repository_that_names_a_server() {
    let folder = TempFolder::new("guard");
    let repo = &folder.0;
    new_repo(repo, &[]);
    let new =
        |git: Value| call(&json!({"guard.new": {"rules": "windows", "git": git}}))["guard"].clone();
    let guard = new(json!([2, 54, 0]));
    let mut request = ready(repo);
    request["args"] = json!(["rev-parse", "--is-bare-repository"]);
    request["report_finish"] = json!(true);
    let events = |guard: &Value| {
        let mut request = request.clone();
        request["guard"] = guard.clone();
        let probe = run(&json!({"git.run": request}));
        let end = probe.end();
        // The report of a git that ran, and the end.
        (probe.events.lock().unwrap().len(), end)
    };
    let (count, (kind, _)) = events(&guard);
    assert_eq!((count, kind), (2, 1));

    let config = repo.join(".git").join("config");
    git(repo, &["config", "core.hooksPath", "//histq.invalid/x"]);
    let refused = |place: Value| {
        let fields = json!({"file": config, "place": place});
        (1, (2, json!({"kind": "refused_place", "fields": fields})))
    };
    let error = |guard: &Value| {
        let (count, (kind, json)) = events(guard);
        (count, (kind, serde_json::from_str::<Value>(&json).unwrap()))
    };
    assert_eq!(error(&guard), refused(json!("//histq.invalid/x")));
    // Without the guard, and with one that checks nothing.
    let posix = call(&json!({"guard.new": {"rules": "posix"}}))["guard"].clone();
    for guard in [json!(null), posix] {
        assert_eq!(events(&guard).0, 2);
    }

    // What an old git opens, or any that nobody named.
    let nested = repo.join(".git").join("modules").join("sub");
    git(repo, &["init", "-q", "--bare", ".git/modules/sub"]);
    git(repo, &["init", "-q", "--bare", ".git/modules/sub/hooks/x"]);
    let nested = nested.join("hooks").join("x").join("config");
    fs::write(&nested, "[include]\npath = //histq.invalid/x\n").unwrap();
    fs::write(&config, "[core]\n").unwrap();
    for (guard, is_open) in [
        (guard.clone(), true),
        (new(json!([2, 53, 1])), false),
        (new(json!(null)), false),
    ] {
        let mut request = request.clone();
        request["guard"] = guard;
        request["args"] = json!(["merge-tree", "--write-tree", "HEAD", "HEAD"]);
        let refused = run(&json!({"git.run": request}))
            .end()
            .1
            .contains("refused_place");
        assert_eq!(refused, !is_open);
    }
    fs::remove_dir_all(repo.join(".git").join("modules")).unwrap();

    fs::write(&config, "[broken").unwrap();
    assert_eq!(error(&guard), refused(json!(null)));

    // A nested one counts only for a command that opens it, and with a watcher once that has reported it.
    fs::write(&config, "[core]\n").unwrap();
    let watch = |root: Value| call(&json!({"guard.watch": {"guard": guard, "root": root}}));
    let changed = |paths: Value| call(&json!({"guard.changed": {"guard": guard, "paths": paths}}));
    let status = || {
        let mut request = request.clone();
        request["args"] = json!(["status"]);
        request["guard"] = guard.clone();
        run(&json!({"git.run": request})).end().0
    };
    assert_eq!(watch(json!(repo)), json!({}));
    assert_eq!(status(), 1);
    fs::create_dir(repo.join("new")).unwrap();
    fs::write(repo.join("new/.git"), "gitdir: //histq.invalid/x").unwrap();
    assert_eq!(status(), 1);
    assert_eq!(changed(json!(["new"])), json!({}));
    assert_eq!(status(), 2);
    assert_eq!(events(&guard).0, 2);
    fs::remove_file(repo.join("new/.git")).unwrap();
    assert_eq!(status(), 1);
    changed(json!(null));
    watch(json!(null));
    assert_eq!(status(), 1);
    let relative = json!({"guard.watch": {"guard": guard, "root": "repo"}});
    let (status, reply) = call_with(relative.to_string().as_bytes(), b"");
    assert!(status == 1 && reply.contains("root"), "{reply}");
    fs::write(&config, "[broken").unwrap();

    // No git runs without the check that was asked for.
    let no_handle = json!({"kind": "no_handle", "fields": {}});
    assert_eq!(error(&json!(0)), (1, (2, no_handle)));
}

fn is_git_since(repo: &Path, version: [u32; 2]) -> bool {
    let output = git(repo, &["version"]);
    let numbers = output.trim_start_matches("git version ").split('.');
    let numbers: Vec<u32> = numbers.map_while(|part| part.parse().ok()).collect();
    numbers >= version.to_vec()
}

#[test]
fn a_background_fetch_runs_no_hook_of_the_config() {
    let folder = TempFolder::new("background");
    let (source, repo) = (folder.0.join("source"), folder.0.join("repo"));
    new_repo(&source, &[]);
    fs::write(source.join("a"), "a").unwrap();
    commit(&source, "one");
    git(&source, &["bundle", "create", "../bundle", "--branches"]);
    new_repo(&repo, &[("origin", source.to_str().unwrap())]);
    let bundle = folder.0.join("bundle");
    for (key, value) in [
        ("hook.a.b.command", "touch ran"),
        ("hook.a.b.event", "reference-transaction"),
        ("hook.a.b.enabled", "true"),
        ("fetch.bundleURI", bundle.to_str().unwrap()),
    ] {
        git(&repo, &["config", key, value]);
    }
    let mut request = ready(&repo);
    // The user's own.
    request["env"]["GIT_CONFIG_COUNT"] = json!("2");
    request["env"]["GIT_CONFIG_KEY_0"] = json!("hook.c.command");
    request["env"]["GIT_CONFIG_VALUE_0"] = json!("touch ran-too");
    request["env"]["GIT_CONFIG_KEY_1"] = json!("hook.c.event");
    request["env"]["GIT_CONFIG_VALUE_1"] = json!("reference-transaction");
    let entries = run_op(&json!({"git_env.credential_helpers": {"git": request}})).unwrap();
    let off = json!([["hook.a.b.enabled", "false"], ["hook.c.enabled", "false"]]);
    assert_eq!(entries["credential_helpers"], off);

    let base = request["env"].clone();
    let background = |entries: Value| {
        let access = json!({"background_fetch": entries});
        call(&build(
            json!(null),
            base.clone(),
            access,
            json!([]),
            native(),
        ))["env"]
            .take()
    };
    request["args"] = json!(["fetch", "--end-of-options", "origin"]);
    // What a config can do depends on the git: name a hook, and a bundle.
    let runs_hooks = is_git_since(&repo, [2, 54]);
    let knows_bundles = is_git_since(&repo, [2, 40]);
    // The first two are the controls.
    for (mut env, hooks, uses_bundle) in [
        (base.clone(), runs_hooks, knows_bundles),
        (
            background(json!({"credential_helpers": []})),
            runs_hooks,
            false,
        ),
        (background(entries), false, false),
    ] {
        // The only transport here that needs no server.
        env["GIT_ALLOW_PROTOCOL"] = json!("file");
        request["env"] = env;
        assert_eq!(run(&json!({"git.run": request})).end().0, 1);
        let refs = git(&repo, &["for-each-ref", "--format=%(refname)"]);
        assert!(refs.contains("refs/remotes/origin/"), "{refs}");
        assert_eq!(refs.contains("refs/bundles/"), uses_bundle, "{refs}");
        // So that the next fetch has something to do.
        for reference in refs.lines() {
            let no_hook = "hook.a.b.enabled=false";
            git(&repo, &["-c", no_hook, "update-ref", "-d", reference]);
        }
        for file in ["ran", "ran-too"].map(|name| repo.join(name)) {
            assert_eq!(file.exists(), hooks, "{file:?}");
            let _ = fs::remove_file(file);
        }
    }
}

#[cfg(unix)]
mod unix {
    use std::collections::HashMap;
    use std::io::Write as _;
    use std::os::unix::fs::{PermissionsExt, symlink};
    use std::process::{Command, Stdio};
    use std::sync::atomic::{AtomicUsize, Ordering};

    use histq_ffi::hc_cancel;

    use super::host::{CANCELLED, Probe, fake_git, reply, set_host, start_op};
    use super::*;

    /// Writes an executable file. A child writes it: what this process has open for writing is for a moment also open
    /// in a child that another test starts, and Linux does not run such a file.
    fn write_program(path: &Path, content: &str) {
        let write = r#"printf %s "$1" > "$0" && chmod 700 "$0""#;
        let mut sh = Command::new("/bin/sh");
        sh.args(["-c", write]).arg(path).arg(content);
        assert!(sh.status().unwrap().success());
    }

    #[test]
    fn a_doubt_is_no_token() {
        // A git with a good answer to everything but one question.
        let answer = |doubt: &str| {
            let script = format!(
                "case \"$0 $*\" in {doubt} *get-url*) echo {REMOTE};; *modules*) printf 'submodule.recurse\\0';; \
                 *toplevel) exit 128;; esac"
            );
            let mut git = fake_git(&script);
            git["timeout_ms"] = json!(2000);
            // A code that the host allows is still a failure.
            git["allowed_exit_codes"] = json!([0, 128]);
            run_op(&gate(git, fetch())).unwrap()
        };
        assert_eq!(answer(""), attached(1, "git.histq.invalid"));
        for doubt in [
            // Not whole records.
            r"*insteadof*) printf 'global\0http.x\nx';;",
            r"*insteadof*) printf 'global\0';;",
            r"*remotes*) printf 'remotes.x';;",
            "*get-url*) printf https://git.histq.invalid/o/r;;",
            // No answer.
            "*insteadof*) exit 128;;",
            "*remotes*) exit 2;;",
            "*toplevel) kill -9 $$;;",
            "*toplevel) exec sleep 60;;",
            r"*toplevel) printf '/\377\n';;",
            // A file where a folder should be.
            "*toplevel) echo /etc/hosts;;",
        ] {
            assert_eq!(answer(doubt), json!({"lookup_failed": {}}), "{doubt}");
        }
    }

    #[test]
    fn a_cancelled_gate_gives_nothing() {
        set_host();
        let folder = TempFolder::new("gate-cancel");
        new_repo(&folder.0, &[("origin", REMOTE)]);
        let mut git = ready(&folder.0);
        git["report_start"] = json!(true);
        let request = gate(git, fetch()).to_string();
        // From the first git to the last one.
        for cancelled in 0..5 {
            let started = AtomicUsize::new(0);
            let on_request = move |request, op, _: &str| {
                if started.fetch_add(1, Ordering::Relaxed) == cancelled {
                    hc_cancel(op);
                }
                reply(request, 0, "{}");
            };
            let probe = Probe {
                on_request: Some(Box::new(on_request)),
                ..Probe::default()
            }
            .leak();
            start_op(&request, &[], probe);
            assert_eq!(probe.end(), (2, CANCELLED.into()), "{cancelled}");
        }
    }

    fn pre_push(env: &Value, repo: &Path, folder: &Value) -> Result<Value, Value> {
        let mut git = ready(repo);
        git["env"] = env.clone();
        run_op(&json!({"git_env.pre_push": {
            "git": git, "credentials": 2, "platform": posix(), "folder": folder,
        }}))
    }

    #[test]
    fn the_repository_s_hook_runs_without_the_tokens() {
        let folder = TempFolder::new("pre-push");
        let repo = &folder.0.join("it's a repo");
        new_repo(repo, &[("origin", REMOTE)]);
        let hooks = json!(folder.0.join("hooks"));
        let mut base = ready(repo)["env"].take();
        base["GIT_CONFIG_COUNT"] = json!("1");
        base["GIT_CONFIG_KEY_0"] = json!("core.pager");
        base["GIT_CONFIG_VALUE_0"] = json!("cat");
        base["SSH_ASKPASS"] = json!("/it's/\n$(touch ran)");
        let env = |access: Value, credentials: Value| {
            call(&build(
                json!(null),
                base.clone(),
                access,
                credentials,
                posix(),
            ))
        };
        let write = env(json!("write"), json!([]))["env"].take();

        write_program(
            &repo.join(".git/hooks/pre-push"),
            "#!/bin/sh\nprintf '%s\\n' \"$0\" \"$@\" > args; cat > input; /usr/bin/env -0 > seen\n",
        );
        let script = pre_push(&write, repo, &hooks).unwrap()["script"].take();
        let file = folder.0.join("hooks/pre-push");
        assert_eq!(fs::read_to_string(&file).unwrap(), script.as_str().unwrap());
        for path in [&folder.0.join("hooks"), &file] {
            let mode = fs::metadata(path).unwrap().permissions().mode();
            assert_eq!(mode & 0o777, 0o700);
        }

        let credentials = json!([
            credential("github", "git.histq.invalid"),
            credential("azureDevOps", "dev.azure.com"),
        ]);
        let access = json!({"network": {"push": {"hooks_path": hooks}}});
        let mut network = env(access, credentials);
        for secret in network["secrets"].take().as_array().unwrap() {
            network["env"][secret["name"].as_str().unwrap()] = json!(TOKEN);
        }
        let network: HashMap<String, String> =
            serde_json::from_value(network["env"].take()).unwrap();
        assert_eq!(network.values().filter(|value| *value == TOKEN).count(), 3);
        // Where the guard adds its settings to the push.
        let settings = (
            "GIT_CONFIG_PARAMETERS",
            r"'a.b'='it'\''s' 'url.c.insteadOf'='/'",
        );
        let mut sh = Command::new("/bin/sh")
            .arg(&file)
            .args(["origin", REMOTE])
            .current_dir(repo)
            .env_clear()
            .envs(network)
            .env(settings.0, settings.1)
            .stdin(Stdio::piped())
            .spawn()
            .unwrap();
        sh.stdin.take().unwrap().write_all(b"refs\n").unwrap();
        assert!(sh.wait().unwrap().success());

        let seen = fs::read(repo.join("seen")).unwrap();
        let mut seen: BTreeMap<String, String> = seen
            .split(|&byte| byte == 0)
            .filter_map(|entry| str::from_utf8(entry).unwrap().split_once('='))
            .map(|(name, value)| (name.into(), value.into()))
            .collect();
        // The shell's own.
        for name in ["PWD", "OLDPWD", "SHLVL", "_"] {
            seen.remove(name);
        }
        assert_eq!(seen.remove(settings.0).as_deref(), Some(settings.1));
        assert_eq!(json!(seen), write);
        assert!(!repo.join("ran").exists());
        let args = fs::read_to_string(repo.join("args")).unwrap();
        let top = git(repo, &["rev-parse", "--show-toplevel"]);
        assert_eq!(
            args,
            format!("{top}/.git/hooks/pre-push\norigin\n{REMOTE}\n")
        );
        assert_eq!(fs::read_to_string(repo.join("input")).unwrap(), "refs\n");

        // Never into a folder that is there, nor through a link.
        let link = folder.0.join("link");
        symlink("hooks", &link).unwrap();
        for folder in [hooks, json!(link)] {
            let error = pre_push(&write, repo, &folder).unwrap_err();
            assert_eq!(error["kind"], "write_failed");
        }
        let error = pre_push(&write, repo, &json!("hooks")).unwrap_err();
        assert_eq!(error["fields"]["field"], "folder");
    }

    #[test]
    fn only_a_plain_lfs_hook_gets_the_tokens() {
        let folder = TempFolder::new("pre-push-lfs");
        let repo = &folder.0;
        new_repo(repo, &[]);
        let env = ready(repo)["env"].take();
        let gets_tokens = || {
            let script = pre_push(&env, repo, &json!(null)).unwrap()["script"].take();
            let script = script.as_str().unwrap();
            let is_lfs = script.ends_with("exec git lfs pre-push \"$@\"\n");
            assert_ne!(is_lfs, script.contains("unset HISTQ_GIT_TOKEN_1"));
            is_lfs
        };
        let hook = &repo.join(".git/hooks/pre-push");
        assert!(!gets_tokens());
        let stub = "#!/bin/sh\ngit lfs pre-push \"$@\"\n";
        write_program(hook, stub);
        assert!(gets_tokens());

        // The script as the push runs it.
        let script = pre_push(&env, repo, &json!(null)).unwrap()["script"].take();
        let bin = repo.join("bin");
        fs::create_dir(&bin).unwrap();
        write_program(&bin.join("git-lfs"), "#!/bin/sh\n");
        let program =
            "#!/bin/sh\nprintf '%s\\n' \"$@\" \"$HISTQ_GIT_TOKEN_0\" > seen; cat >> seen\n";
        write_program(&bin.join("git"), program);
        write_program(&repo.join("script"), script.as_str().unwrap());
        let mut sh = Command::new("/bin/sh")
            .args(["script", "origin", REMOTE])
            .current_dir(repo)
            .env_clear()
            .env("PATH", format!("{}:/usr/bin:/bin", bin.display()))
            .env("HISTQ_GIT_TOKEN_0", TOKEN)
            .stdin(Stdio::piped())
            .spawn()
            .unwrap();
        sh.stdin.take().unwrap().write_all(b"refs\n").unwrap();
        assert!(sh.wait().unwrap().success());
        let seen = fs::read_to_string(repo.join("seen")).unwrap();
        assert_eq!(
            seen,
            format!("lfs\npre-push\norigin\n{REMOTE}\n{TOKEN}\nrefs\n")
        );

        let set_mode = |path: &Path, mode| {
            fs::set_permissions(path, PermissionsExt::from_mode(mode)).unwrap();
        };
        set_mode(hook, 0o600);
        assert!(!gets_tokens());

        // What counts is where a link leads.
        let elsewhere = &repo.join("stub");
        fs::rename(hook, elsewhere).unwrap();
        symlink(elsewhere, hook).unwrap();
        assert!(!gets_tokens());
        set_mode(elsewhere, 0o700);
        assert!(gets_tokens());
        git(repo, &["config", "lfs.customTransfer.x.path", "/bin/sh"]);
        assert!(!gets_tokens());
        git(repo, &["config", "--unset", "lfs.customTransfer.x.path"]);
        assert!(gets_tokens());
        fs::remove_file(hook).unwrap();
        fs::create_dir(hook).unwrap();
        assert!(!gets_tokens());
    }
}
