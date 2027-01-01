//! The complete environment of every git that runs for the user. A child inherits nothing from the app.
//!
//! The profile goes in as command-scope config (`GIT_CONFIG_COUNT`, `GIT_CONFIG_KEY_n`, `GIT_CONFIG_VALUE_n`), which
//! beats `.git/config`, and as `GIT_SSH_COMMAND`. Git never prompts.
//!
//! READS run by themselves, also in a downloaded repository, whose config, attributes and hooks could otherwise make
//! one run a command. So a read has no fsmonitor hook, no signature check (`gpg.program`), no inline submodule diff (a
//! child `git diff` without `--no-ext-diff`), no index refresh, no hooks and no external diff. Every filter and diff
//! driver of the config is an empty command, which git fails to run. No transport may run (`GIT_ALLOW_PROTOCOL` is
//! empty, which beats the repository's `protocol.<name>.allow`; `GIT_NO_LAZY_FETCH` from git 2.44 on), so a partial
//! clone fetches nothing. The log comes in UTF-8: UTF-16 would put NUL bytes into its records.
//!
//! WRITES are user actions and keep git's normal behaviour, so git-lfs and hooks work.
//!
//! A BACKGROUND FETCH is one that nobody clicked. It has only ssh, https and git as transports (no `file`, `ext` or
//! remote helper), no git proxy command, no alternate refs command, no bundle URI, no hooks, no fsmonitor, no
//! submodules, no saved cookies and no maintenance. Its askpass always fails, which also beats the repository's
//! `core.askPass`, its ssh gives up on a dead host, and only the user's own credential helpers run, never
//! interactively: the list is reset behind the repository's entries and filled again. No hooks means those in the
//! config too, which git 2.54 and later run whatever `core.hooksPath` says: `listings::credential_helpers` turns each
//! of them off by its name.
//!
//! A command WITH A TOKEN has a block like that, https as its only transport, no helper but the token's, and redirects
//! on its first request only. No hook runs but, for a push, the one in the folder the host names, and no
//! `gpg.program`. The gate refuses a repository with hooks in its config. Those in the user's own config do run beside
//! a token, as the user's git-lfs does: they are the user's own programs.
//!
//! TOKENS reach git only in these two network accesses. For the usable credential number `n` there are
//! `HISTQ_GIT_TOKEN_n`, `HISTQ_GIT_USER_n` and, for its host alone, a credential helper that prints the two. A
//! credential of Azure DevOps gets an `Authorization: Bearer` header for its host instead, no helper, and no redirects,
//! which could carry the header elsewhere. A token is never in an argument or a file. Nothing here gives one back:
//! `build` names the variables, and the host fills them. Nothing here checks URLs either: pass only the credentials
//! that the gate let through.

pub mod cache;
pub mod gate;
pub mod guard;
pub mod hooks;
pub mod listings;
pub mod signature;

use std::borrow::Cow;
use std::collections::BTreeMap;
use std::error;
use std::fmt;

use serde::{Deserialize, Deserializer, Serialize};

use crate::base::hosts::{HostingKind, is_usable_token, validated_host};
use crate::base::paths::{self, PathRules, is_unc_or_device};
use crate::state::profile::{Profile, Signing, SshKey, read_kind};

pub type Variables = BTreeMap<String, String>;

/// What differs between the systems. The host always says it, so that every system's rules run on every system.
#[derive(Clone, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Platform {
    /// A `core.hooksPath` where no hook can be: `/dev/null` or `NUL`.
    pub hooks_off: String,
    /// `ssh` for the one git finds on its PATH, or a path.
    pub ssh_program: String,
    /// A program that always fails, or `None` when the host cannot find it.
    #[serde(deserialize_with = "nullable")]
    pub ask_pass: Option<String>,
    /// With `Windows`, a key on a share or a device is never used.
    pub unc_rules: PathRules,
    pub path_rules: PathRules,
    /// Whether names of variables that differ only in case are one variable.
    pub ignore_env_case: bool,
    /// What a clone without a token may use; `None` for whatever git allows.
    #[serde(deserialize_with = "nullable")]
    pub clone_protocols: Option<String>,
    /// Where a URL is resolved without the config of any repository.
    pub root_folder: String,
    /// The folder of the git that runs, which `BaseRules::Windows` puts on PATH.
    #[serde(deserialize_with = "nullable")]
    pub git_folder: Option<String>,
}

/// For a field that may be null but must be there: a host that forgets it would get the weaker rule.
pub fn nullable<'de, T: Deserialize<'de>, D: Deserializer<'de>>(
    deserializer: D,
) -> Result<Option<T>, D::Error> {
    Option::deserialize(deserializer)
}

/// Which variables of the app a git or a terminal gets.
#[derive(Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum BaseRules {
    Mac,
    Windows,
    Linux,
}

/// What a git command may do.
#[derive(Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
pub enum Access {
    /// A user action.
    Write,
    /// A clone that the gate gave no token: a write with the transports of `clone_protocols`.
    Clone,
    /// An automatic read where the config names these drivers.
    Read {
        filter_drivers: Vec<String>,
        diff_drivers: Vec<String>,
    },
    /// A user action that the gate gave a token.
    Network(NetworkKind),
    /// A fetch nobody clicked, with what `listings::credential_helpers` gave: keys and values in git's order.
    BackgroundFetch {
        credential_helpers: Vec<(String, String)>,
    },
}

#[derive(Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
pub enum NetworkKind {
    /// Also a clone.
    Fetch,
    /// `hooks_path` is a folder whose only hook runs the repository's own pre-push hook without the token.
    Push { hooks_path: String },
}

/// An account's token for git over https. It has no `Debug`, so that nothing can print the token.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Credential<'a> {
    #[serde(deserialize_with = "read_kind")]
    pub kind: HostingKind,
    /// With its port, if it has one.
    pub host: Cow<'a, str>,
    pub username: Cow<'a, str>,
    pub token: Cow<'a, str>,
}

impl Credential<'_> {
    /// Its host when git may get it. The host goes into the key of a setting, the token and the user name into the
    /// lines of a credential helper: none of them may say more there than it is. No user name goes to Azure DevOps.
    fn usable_host(&self) -> Option<String> {
        let is_named = self.kind == HostingKind::AzureDevOps || is_safe_username(&self.username);
        validated_host(&self.host).filter(|_| is_named && is_usable_token(&self.token))
    }

    /// What the variable of a `Secret` holds.
    pub(crate) fn secret(&self, form: SecretForm) -> String {
        match (form, self.kind) {
            (SecretForm::Token, _) => self.token.clone().into_owned(),
            (SecretForm::Username, HostingKind::GitHub) => "x-access-token".into(),
            (SecretForm::Username, HostingKind::BitbucketCloud) => "x-token-auth".into(),
            (SecretForm::Username, _) => self.username.clone().into_owned(),
            (SecretForm::Bearer, _) => format!("Authorization: Bearer {}", self.token),
        }
    }
}

/// Nothing that a shell, a URL or the credential protocol could read as more than a name.
pub fn is_safe_username(username: &str) -> bool {
    let is_safe = |byte: u8| byte.is_ascii_graphic() && !b":@/'\"$\\`".contains(&byte);
    !username.is_empty() && username.bytes().all(is_safe)
}

/// The credentials git may get: the place of each in `credentials`, and its valid host. Their order gives the numbers
/// of their variables. Of two for one host only the first one counts.
pub fn usable_credentials(credentials: &[Credential]) -> Vec<(usize, String)> {
    let mut usable: Vec<(usize, String)> = Vec::new();
    for (place, credential) in credentials.iter().enumerate() {
        if let Some(host) = credential.usable_host()
            && !usable.iter().any(|(_, known)| *known == host)
        {
            usable.push((place, host));
        }
    }
    usable
}

/// A variable that is still to fill: by the host, or by the operation that runs the git.
#[derive(Serialize)]
pub struct Secret {
    pub name: String,
    /// The place of the credential in the list that `build` got.
    pub credential: usize,
    pub form: SecretForm,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum SecretForm {
    Token,
    /// `x-access-token` for GitHub, `x-token-auth` for Bitbucket Cloud, else the credential's own user name.
    Username,
    /// `Authorization: Bearer <token>`.
    Bearer,
}

/// An environment without its secrets: their variables are missing, and with one still missing git gives no token away.
#[derive(Serialize)]
pub struct Built {
    pub env: Variables,
    pub secrets: Vec<Secret>,
}

/// There is no askpass program for a network access, where git would fall back to a prompt.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct AskPassMissing;

impl fmt::Display for AskPassMissing {
    fn fmt(&self, f: &mut fmt::Formatter) -> fmt::Result {
        f.write_str("the askpass program is missing")
    }
}

impl error::Error for AskPassMissing {}

/// The variables that carry a credential.
const CREDENTIAL_PREFIXES: [&str; 2] = ["HISTQ_GIT_TOKEN", "HISTQ_GIT_USER_"];

/// Git runs the `gpg.program` of a repository for `log.showSignature`, and for a `%G?` in `format.pretty`, which
/// `git show` and `git log` use when they get no format.
const READ_CONFIG: [(&str, &str); 5] = [
    ("core.fsmonitor", "false"),
    ("log.showSignature", "false"),
    ("format.pretty", "medium"),
    ("diff.submodule", "short"),
    ("diff.autoRefreshIndex", "false"),
];

/// `core.alternateRefsCommand` runs while a fetch looks at the alternates that a downloaded repository brings along:
/// `true` lists none. `fetch.bundleURI` is a URL or a path that a fetch reads before it asks the remote, whatever
/// `GIT_ALLOW_PROTOCOL` says: empty is none.
const BACKGROUND_CONFIG: [(&str, &str); 7] = [
    ("core.fsmonitor", "false"),
    ("core.alternateRefsCommand", "true"),
    ("fetch.bundleURI", ""),
    ("fetch.recurseSubmodules", "false"),
    ("http.saveCookies", "false"),
    ("gc.auto", "0"),
    ("maintenance.auto", "false"),
];

/// `http.followRedirects` is git's default, for a user whose config allows more.
const TOKEN_CONFIG: [(&str, &str); 10] = [
    ("core.fsmonitor", "false"),
    ("core.alternateRefsCommand", "true"),
    ("fetch.bundleURI", ""),
    ("fetch.recurseSubmodules", "false"),
    ("push.recurseSubmodules", "no"),
    ("submodule.recurse", "false"),
    ("http.saveCookies", "false"),
    ("http.followRedirects", "initial"),
    ("gc.auto", "0"),
    ("maintenance.auto", "false"),
];

/// `base` with the profile and what `access` needs. The config entries come after those that `base` already has; the
/// last one counts. The variables of credentials in `base` are dropped, and only the network accesses use
/// `credentials`.
pub fn build(
    profile: Option<&Profile>,
    base: Variables,
    access: &Access,
    credentials: &[Credential],
    platform: &Platform,
) -> Result<Built, AskPassMissing> {
    let mut env = Env::new(base, platform.ignore_env_case);
    env.remove_all(&[], &CREDENTIAL_PREFIXES);
    env.set("GIT_TERMINAL_PROMPT", "0");
    env.set("LC_ALL", "C");
    let mut config =
        profile.map_or_else(Config::default, |profile| profile_config(profile, platform));
    let key = profile.map_or(&SshKey::Agent {}, |profile| &profile.ssh);
    let mut ssh = ssh_command(key, " -o BatchMode=yes", platform);
    let mut tokens = Tokens::default();

    match access {
        Access::Write => {}
        Access::Clone => {
            if let Some(protocols) = &platform.clone_protocols {
                env.set("GIT_ALLOW_PROTOCOL", protocols);
            }
        }
        Access::Read {
            filter_drivers,
            diff_drivers,
        } => {
            env.set("GIT_OPTIONAL_LOCKS", "0");
            env.set("GIT_NO_LAZY_FETCH", "1");
            env.set("GIT_ALLOW_PROTOCOL", "");
            config.add_all(&READ_CONFIG);
            config.add("core.hooksPath", &platform.hooks_off);
            config.add("diff.external", "");
            config.add("i18n.logOutputEncoding", "UTF-8");
            for driver in filter_drivers {
                for variable in ["clean", "smudge", "process"] {
                    config.add(format!("filter.{driver}.{variable}"), "");
                }
                config.add(format!("filter.{driver}.required"), "false");
            }
            for driver in diff_drivers {
                config.add(format!("diff.{driver}.textconv"), "");
                config.add(format!("diff.{driver}.command"), "");
            }
        }
        Access::Network(kind) => {
            never_prompt(&mut env, platform)?;
            // The gate checked the URLs, but the repository's `remote.<name>.vcs` names a helper of its own.
            env.set("GIT_ALLOW_PROTOCOL", "https");
            config.add_all(&TOKEN_CONFIG);
            match kind {
                NetworkKind::Fetch => config.add("core.hooksPath", &platform.hooks_off),
                NetworkKind::Push { hooks_path } => {
                    config.add("core.hooksPath", hooks_path);
                    // A signed push would run `gpg.program`.
                    config.add("push.gpgSign", "false");
                }
            }
            let usable = usable_credentials(credentials);
            if !usable.is_empty() {
                // No other helper may run beside the token.
                config.add("credential.helper", "");
            }
            tokens = Tokens::add(&usable, credentials, &mut config);
        }
        Access::BackgroundFetch { credential_helpers } => {
            never_prompt(&mut env, platform)?;
            env.set("GIT_ALLOW_PROTOCOL", "ssh:https:git");
            env.set("GCM_INTERACTIVE", "never");
            ssh += " -o ConnectTimeout=15 -o ServerAliveInterval=15 -o ServerAliveCountMax=2";
            config.add("core.hooksPath", &platform.hooks_off);
            config.add_all(&BACKGROUND_CONFIG);
            // An empty helper clears the list, with what the repository put on it.
            config.add("credential.helper", "");
            for (key, value) in credential_helpers {
                config.add(key, value);
            }
            config.add("credential.interactive", "never");
            let usable = usable_credentials(credentials);
            if !usable.is_empty() {
                // The gate let every URL through as https.
                env.set("GIT_ALLOW_PROTOCOL", "https");
            }
            tokens = Tokens::add(&usable, credentials, &mut config);
        }
    }

    env.set("GIT_SSH_COMMAND", ssh);
    let first = env.append(config);
    for (entry, credential) in tokens.headers {
        // Missing until the host fills it: with the empty value git would go on without the token.
        let name = format!("GIT_CONFIG_VALUE_{}", first + entry);
        env.remove(&name);
        tokens.secrets.push(Secret {
            name,
            credential,
            form: SecretForm::Bearer,
        });
    }
    Ok(Built {
        env: env.into_variables(),
        secrets: tokens.secrets,
    })
}

/// Git and ssh ask a program that fails, whatever the repository's `core.askPass` says.
fn never_prompt(env: &mut Env, platform: &Platform) -> Result<(), AskPassMissing> {
    let ask_pass = platform.ask_pass.as_ref().ok_or(AskPassMissing)?;
    // Empty: git then ignores every `core.gitProxy`, a command, and connects to a git:// host itself.
    env.set("GIT_PROXY_COMMAND", "");
    env.set("GIT_ASKPASS", ask_pass);
    env.set("SSH_ASKPASS", ask_pass);
    env.set("SSH_ASKPASS_REQUIRE", "never");
    Ok(())
}

/// Where the secrets go.
#[derive(Default)]
struct Tokens {
    secrets: Vec<Secret>,
    /// The places of the headers among the config entries, each with its credential.
    headers: Vec<(usize, usize)>,
}

impl Tokens {
    /// Adds the entries of the credentials: the last ones, so that no helper comes after the reset for a host.
    fn add(usable: &[(usize, String)], credentials: &[Credential], config: &mut Config) -> Self {
        let mut tokens = Self::default();
        for (number, (place, host)) in usable.iter().enumerate() {
            let helper = format!("credential.https://{host}.helper");
            config.add(helper.as_str(), "");
            if credentials[*place].kind == HostingKind::AzureDevOps {
                let http = format!("http.https://{host}/");
                config.add(format!("{http}.followRedirects"), "false");
                config.add(format!("{http}.extraHeader"), "");
                config.add(format!("{http}.extraHeader"), "");
                tokens.headers.push((config.0.len() - 1, *place));
                continue;
            }
            config.add(helper, token_helper(number));
            for (name, form) in [
                ("HISTQ_GIT_TOKEN_", SecretForm::Token),
                ("HISTQ_GIT_USER_", SecretForm::Username),
            ] {
                tokens.secrets.push(Secret {
                    name: format!("{name}{number}"),
                    credential: *place,
                    form,
                });
            }
        }
        tokens
    }
}

/// The credential helper of the credential `number`, a shell function that answers `get` and ignores `store` and
/// `erase`. The shell expands the variables, so neither is in an argument. `printf` prints them as they are, where some
/// `echo`s expand backslashes.
fn token_helper(number: usize) -> String {
    format!(
        "!f() {{ test \"$1\" = get && printf 'username=%s\\npassword=%s\\n' \"$HISTQ_GIT_USER_{number}\" \
         \"$HISTQ_GIT_TOKEN_{number}\"; }}; f"
    )
}

// MARK: - The base

/// What `base` starts from.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Base {
    /// The environment of the app.
    pub inherited: Variables,
    pub base_rules: BaseRules,
    /// `None` for the app's own PATH.
    #[serde(deserialize_with = "nullable")]
    pub path: Option<String>,
    /// `None` for the user's: `USERPROFILE` on Windows, else `user_folder`.
    #[serde(deserialize_with = "nullable")]
    pub home: Option<String>,
    /// The user's folder as the system knows it.
    pub user_folder: String,
    pub platform: Platform,
}

/// The user, and how to reach the agents of ssh and gpg.
const MAC_BASE: &[&str] = &["USER", "LOGNAME", "TMPDIR", "SSH_AUTH_SOCK", "GNUPGHOME"];

/// Also where the user's git config is, the bus of the keyring that credential helpers ask, and the display for the
/// window in which gpg asks for a passphrase.
const LINUX_BASE: &[&str] = &[
    "USER",
    "LOGNAME",
    "TMPDIR",
    "SSH_AUTH_SOCK",
    "GNUPGHOME",
    "XDG_CONFIG_HOME",
    "XDG_RUNTIME_DIR",
    "DBUS_SESSION_BUS_ADDRESS",
    "DISPLAY",
    "WAYLAND_DISPLAY",
    "XAUTHORITY",
];

/// Also what a process needs to start there and to find its folders.
const WINDOWS_BASE: &[&str] = &[
    "SystemRoot",
    "windir",
    "ComSpec",
    "PATHEXT",
    "TEMP",
    "TMP",
    "USERPROFILE",
    "APPDATA",
    "LOCALAPPDATA",
    "HOMEDRIVE",
    "HOMEPATH",
    "ProgramData",
    "SSH_AUTH_SOCK",
    "GNUPGHOME",
];

/// What every environment starts from: PATH, HOME and the few variables of the app that git and its helpers need.
pub fn base(request: Base) -> Variables {
    let is_windows = request.base_rules == BaseRules::Windows;
    let inherited = Env::new(request.inherited, is_windows);
    let names = match request.base_rules {
        BaseRules::Mac => MAC_BASE,
        BaseRules::Windows => WINDOWS_BASE,
        BaseRules::Linux => LINUX_BASE,
    };
    let mut env: Variables = names
        .iter()
        .filter_map(|name| Some(((*name).into(), inherited.get(name)?.into())))
        .collect();
    let profile_folder = env.get("USERPROFILE").cloned();
    let home = request.home.or(profile_folder);
    env.insert("HOME".into(), home.unwrap_or(request.user_folder));
    let mut path = request
        .path
        .unwrap_or_else(|| inherited.get("PATH").unwrap_or_default().into());
    if is_windows
        && let Some(folder) = request.platform.git_folder.as_deref()
        && !folder.is_empty()
        && !has_folder(&path, folder)
    {
        path = match path.as_str() {
            "" => folder.into(),
            path => format!("{};{folder}", path.trim_end_matches(';')),
        };
    }
    env.insert("PATH".into(), path);
    env
}

/// Whether a PATH of Windows has `folder`.
fn has_folder(path: &str, folder: &str) -> bool {
    let key = |folder: &str| paths::key(folder.trim_end_matches(['\\', '/']), PathRules::Windows);
    let wanted = key(folder);
    path.split(';')
        .any(|entry| key(entry.trim().trim_matches('"')) == wanted)
}

// MARK: - The terminal

#[derive(Serialize)]
pub struct Terminal {
    /// What the profile adds.
    pub added: Variables,
    /// Everything.
    pub env: Variables,
}

/// The environment of the user's shell in a terminal: `base`, the app's own, without what belongs to Histq or to a git
/// it runs, then the type of the terminal, `language` when there is no `LANG`, and the profile as config from 0 on. Git
/// and ssh may prompt there. With the SSH agent there is no ssh command, so that the user's own one counts. It has no
/// variable of Histq, no credential helper and no askpass program.
pub fn terminal(
    profile: Option<&Profile>,
    base: Variables,
    base_rules: BaseRules,
    language: Option<&str>,
    platform: &Platform,
) -> Terminal {
    let mut added = Env::new(Variables::new(), platform.ignore_env_case);
    if let Some(profile) = profile {
        if let SshKey::KeyFile { .. } = profile.ssh {
            added.set("GIT_SSH_COMMAND", ssh_command(&profile.ssh, "", platform));
        }
        added.append(profile_config(profile, platform));
    }
    let added = added.into_variables();

    let mut env = Env::new(base, platform.ignore_env_case);
    // The askpass programs would make every prompt in the shell fail.
    env.remove_all(
        &[
            "GIT_CONFIG_COUNT",
            "GIT_CONFIG_PARAMETERS",
            "GIT_ASKPASS",
            "SSH_ASKPASS",
            "SSH_ASKPASS_REQUIRE",
        ],
        &["HISTQ_", "GIT_CONFIG_KEY_", "GIT_CONFIG_VALUE_"],
    );
    match base_rules {
        // How the app was launched.
        BaseRules::Mac => env.remove_all(&["__CFBundleIdentifier", "XPC_SERVICE_NAME"], &["DYLD_"]),
        // The names of the current folders of the drives (`=C:`), which the console refuses.
        BaseRules::Windows => env.remove_all(&[], &["="]),
        BaseRules::Linux => {}
    }
    env.set("TERM", "xterm-256color");
    env.set("COLORTERM", "truecolor");
    if let Some(language) = language
        && env.get("LANG").is_none_or(str::is_empty)
    {
        env.set("LANG", language);
    }
    for (name, value) in &added {
        env.set(name, value);
    }
    Terminal {
        added,
        env: env.into_variables(),
    }
}

// MARK: - The profile

/// The identity and the signing. `author.*` and `committer.*` too: the repository's own would beat `user.*`. A blank
/// name or email is left out, so that git takes the user's own.
fn profile_config(profile: &Profile, platform: &Platform) -> Config {
    let mut config = Config::default();
    let identity = &profile.identity;
    for scope in ["user", "author", "committer"] {
        for (variable, value) in [("name", &identity.name), ("email", &identity.email)] {
            if !is_blank(value) {
                config.add(format!("{scope}.{variable}"), value);
            }
        }
    }
    let (format, key) = match &profile.signing {
        Signing::Gpg { key_id } if !is_blank(key_id) => ("openpgp", key_id.as_str()),
        // `ssh-keygen` would open a key on a share. Without any key git refuses to sign, and the commit fails.
        Signing::Ssh { key_path } if is_unc_or_device(key_path.trim(), platform.unc_rules) => {
            ("ssh", "")
        }
        Signing::Ssh { key_path } if !is_blank(key_path) => ("ssh", key_path.as_str()),
        _ => {
            config.add("commit.gpgSign", "false");
            return config;
        }
    };
    config.add("gpg.format", format);
    config.add("user.signingKey", key);
    config.add("commit.gpgSign", profile.sign_by_default.to_string());
    config
}

fn is_blank(text: &str) -> bool {
    text.trim().is_empty()
}

/// Git runs it with a shell, so the paths are quoted. A key on a share or a device offers no key at all: ssh would open
/// it there, and must not sign in with another account's key instead.
fn ssh_command(key: &SshKey, options: &str, platform: &Platform) -> String {
    let quoted = |path: &str| quoted_path(path, platform.path_rules);
    let program = match platform.ssh_program.as_str() {
        "ssh" => "ssh".into(),
        path => quoted(path),
    };
    match key {
        SshKey::Agent {} => format!("{program}{options}"),
        SshKey::KeyFile { path } if is_unc_or_device(path.trim(), platform.unc_rules) => format!(
            "{program}{options} -o IdentitiesOnly=yes -o IdentityAgent=none -o PubkeyAuthentication=no"
        ),
        SshKey::KeyFile { path } => {
            format!(
                "{program}{options} -i {} -o IdentitiesOnly=yes",
                quoted(path)
            )
        }
    }
}

/// `path` as one word for a POSIX shell, which on Windows wants `/` in it.
pub(crate) fn quoted_path(path: &str, rules: PathRules) -> String {
    match rules {
        PathRules::Windows => shell_quoted(&path.replace('\\', "/")),
        PathRules::Posix | PathRules::MacOs => shell_quoted(path),
    }
}

/// As one word for a POSIX shell.
pub fn shell_quoted(text: &str) -> String {
    format!("'{}'", text.replace('\'', r"'\''"))
}

// MARK: - Variables

/// Config entries: keys and values in git's order.
#[derive(Default)]
struct Config(Vec<(String, String)>);

impl Config {
    fn add(&mut self, key: impl Into<String>, value: impl Into<String>) {
        self.0.push((key.into(), value.into()));
    }

    fn add_all(&mut self, entries: &[(&str, &str)]) {
        for (key, value) in entries {
            self.add(*key, *value);
        }
    }
}

/// Variables whose names may ignore case. One that is set again keeps its first spelling, so that there are never two.
struct Env {
    ignore_case: bool,
    /// The name and the value, by the name as it compares.
    variables: BTreeMap<String, (String, String)>,
}

impl Env {
    fn new(variables: Variables, ignore_case: bool) -> Self {
        let mut env = Self {
            ignore_case,
            variables: BTreeMap::new(),
        };
        for (name, value) in variables {
            env.set(&name, value);
        }
        env
    }

    fn key(&self, name: &str) -> String {
        let rules = match self.ignore_case {
            true => PathRules::Windows,
            false => PathRules::Posix,
        };
        paths::key(name, rules)
    }

    fn get(&self, name: &str) -> Option<&str> {
        let (_, value) = self.variables.get(&self.key(name))?;
        Some(value)
    }

    fn set(&mut self, name: &str, value: impl Into<String>) {
        let entry = self.variables.entry(self.key(name));
        entry.or_insert_with(|| (name.into(), String::new())).1 = value.into();
    }

    fn remove(&mut self, name: &str) {
        self.variables.remove(&self.key(name));
    }

    /// Removes the variables with these names and those whose names start like this.
    fn remove_all(&mut self, names: &[&str], prefixes: &[&str]) {
        let keys = |names: &[&str]| -> Vec<_> { names.iter().map(|name| self.key(name)).collect() };
        let (names, prefixes) = (keys(names), keys(prefixes));
        self.variables.retain(|key, _| {
            !names.contains(key) && !prefixes.iter().any(|prefix| key.starts_with(prefix))
        });
    }

    /// How many config entries there are. A count that git would not take is none: a number below 0 would hide the
    /// first entries that are added.
    fn config_count(&self) -> usize {
        let count = self.get("GIT_CONFIG_COUNT");
        let count = count.and_then(|count| count.parse::<i32>().ok());
        count.and_then(|count| count.try_into().ok()).unwrap_or(0)
    }

    /// Adds the entries after those that are there, and gives the number of the first one.
    fn append(&mut self, config: Config) -> usize {
        let first = self.config_count();
        let mut next: usize = first;
        for (key, value) in config.0 {
            self.set(&format!("GIT_CONFIG_KEY_{next}"), key);
            self.set(&format!("GIT_CONFIG_VALUE_{next}"), value);
            next += 1;
        }
        if next > 0 {
            self.set("GIT_CONFIG_COUNT", next.to_string());
        }
        first
    }

    fn into_variables(self) -> Variables {
        self.variables.into_values().collect()
    }
}
