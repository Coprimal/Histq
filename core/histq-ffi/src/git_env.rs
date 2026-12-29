//! The ops and calls on git's environment. The header has their messages.
//!
//! A credential comes in with a request and never goes out: not in a reply, and not in an error, whose text holds
//! nothing of a request.

use std::collections::{BTreeMap, BTreeSet};
use std::mem;
use std::path::Path;

use histq_core::base::hosts;
use histq_core::base::paths::PathRules;
use histq_core::git_env::cache::DriverCache;
use histq_core::git_env::gate::{self, Target};
use histq_core::git_env::guard::Guard;
use histq_core::git_env::listings::{self, Gits, ListingError};
use histq_core::git_env::{
    self, Access, AskPassMissing, BaseRules, Credential, Platform, Variables, hooks, nullable,
};
use histq_core::ssh_key::{self, KeyError, NewKey};
use histq_core::state::profile::Profile;
use histq_core::toolchain::GitVersion;
use serde::{Deserialize, Serialize};

use crate::process::{Git, StopModeName, command_without_folder, no_handle};
use crate::text::Text;
use crate::{Error, Message, Op, from_handle, new_handle};

// MARK: - Environments

impl From<AskPassMissing> for Error {
    fn from(_: AskPassMissing) -> Self {
        Self::new("ask_pass_missing")
    }
}

#[derive(Serialize)]
struct Env {
    env: Variables,
}

pub(crate) fn base(request: git_env::Base) -> Message {
    let env = git_env::base(request);
    Message::new(&Env { env }, Vec::new())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Build<'a> {
    #[serde(deserialize_with = "nullable")]
    profile: Option<Profile>,
    base: Variables,
    access: Access,
    #[serde(borrow)]
    credentials: Vec<Credential<'a>>,
    platform: Platform,
}

impl Build<'_> {
    pub fn run(self) -> Result<Message, Error> {
        let built = git_env::build(
            self.profile.as_ref(),
            self.base,
            &self.access,
            &self.credentials,
            &self.platform,
        )?;
        Ok(Message::new(&built, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct Terminal {
    #[serde(deserialize_with = "nullable")]
    profile: Option<Profile>,
    base: Variables,
    base_rules: BaseRules,
    #[serde(deserialize_with = "nullable")]
    language: Option<String>,
    platform: Platform,
}

impl Terminal {
    pub fn run(self) -> Message {
        let terminal = git_env::terminal(
            self.profile.as_ref(),
            self.base,
            self.base_rules,
            self.language.as_deref(),
            &self.platform,
        );
        Message::new(&terminal, Vec::new())
    }
}

// MARK: - Rules

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct ValidHost<'a> {
    #[serde(borrow)]
    host: Text<'a>,
}

#[derive(Serialize)]
struct Host {
    host: Option<String>,
}

impl ValidHost<'_> {
    pub fn run(&self) -> Message {
        let host = hosts::validated_host(&self.host);
        Message::new(&Host { host }, Vec::new())
    }
}

#[derive(Serialize)]
struct Answer {
    valid: bool,
}

fn answer(valid: bool) -> Message {
    Message::new(&Answer { valid }, Vec::new())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct UsableToken<'a> {
    #[serde(borrow)]
    token: Text<'a>,
}

impl UsableToken<'_> {
    pub fn run(&self) -> Message {
        answer(hosts::is_usable_token(&self.token))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct IsTokenUrl<'a> {
    #[serde(borrow)]
    url: Text<'a>,
    #[serde(borrow)]
    host: Text<'a>,
    allows_username: bool,
}

impl IsTokenUrl<'_> {
    pub fn run(&self) -> Message {
        let is_token_url = gate::is_token_url;
        answer(is_token_url(&self.url, &self.host, self.allows_username))
    }
}

/// `hook` is the content of the file.
pub(crate) fn is_lfs_stub(hook: &[u8]) -> Message {
    answer(hooks::is_lfs_stub(hook))
}

// MARK: - Listings

impl From<ListingError> for Error {
    fn from(error: ListingError) -> Self {
        match error {
            ListingError::Git(error) => error.into(),
            ListingError::Malformed => Self::new("listing_malformed"),
            ListingError::FilterDriverNotUtf8 => Self::new("filter_driver_not_utf8"),
            ListingError::DiffDriverNotUtf8 => Self::new("diff_driver_not_utf8"),
            ListingError::CredentialHelperNotUtf8 => Self::new("credential_helper_not_utf8"),
            ListingError::RepoSetsNetworkConfig { keys } => {
                Self::new("repo_sets_network_config").with("keys", keys)
            }
        }
    }
}

/// Runs `list` with gits that have the options of `git`.
fn list<T>(
    git: Git,
    op: &Op,
    request: &Message,
    list: impl FnOnce(&mut Gits) -> Result<T, ListingError>,
) -> Result<T, Error> {
    git.refuse_all_but_log_options()?;
    git.run_with(op, request, |new| {
        let cancel = op.cancel();
        Ok(list(&mut Gits { new, cancel })?)
    })
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct List {
    git: Git,
}

#[derive(Serialize)]
struct Helpers {
    credential_helpers: Vec<(String, String)>,
}

#[derive(Serialize)]
struct Remotes {
    remotes: Vec<String>,
}

#[derive(Serialize)]
struct RemoteGroups {
    groups: BTreeSet<String>,
}

impl List {
    pub fn drivers(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let drivers = list(self.git, op, request, listings::read_drivers)?;
        Ok(Message::new(&drivers, Vec::new()))
    }

    pub fn credential_helpers(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let credential_helpers = list(self.git, op, request, listings::credential_helpers)?;
        Ok(Message::new(&Helpers { credential_helpers }, Vec::new()))
    }

    pub fn remotes(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let remotes = list(self.git, op, request, listings::remote_names)?;
        Ok(Message::new(&Remotes { remotes }, Vec::new()))
    }

    pub fn remote_groups(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let names = list(self.git, op, request, listings::remote_groups)?;
        let names = names.iter().map(|name| String::from_utf8_lossy(name));
        let groups = names.map(Into::into).collect();
        Ok(Message::new(&RemoteGroups { groups }, Vec::new()))
    }
}

// MARK: - The guard

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct NewGuard {
    rules: PathRules,
    git: Option<[i32; 3]>,
}

#[derive(Serialize)]
struct GuardHandle {
    guard: u64,
}

impl NewGuard {
    pub fn run(&self) -> Message {
        let git = self.git.map(|[major, minor, patch]| GitVersion {
            major,
            minor,
            patch,
        });
        let guard = new_handle(Guard::new(self.rules, git));
        Message::new(&GuardHandle { guard }, Vec::new())
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct WatchGuard {
    guard: u64,
    #[serde(deserialize_with = "nullable")]
    root: Option<String>,
}

impl WatchGuard {
    pub fn run(&self) -> Result<Message, Error> {
        let root = self.root.as_deref();
        if root.is_some_and(|root| !Path::new(root).is_absolute()) {
            return Err(Error::invalid_field("root"));
        }
        let guard = from_handle::<Guard>(self.guard).ok_or_else(no_handle)?;
        guard.watch(root);
        Ok(Message::new(&Nothing {}, Vec::new()))
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct GuardChanges<'a> {
    guard: u64,
    #[serde(borrow, deserialize_with = "nullable")]
    paths: Option<Vec<Text<'a>>>,
}

impl GuardChanges<'_> {
    pub fn run(&self) -> Result<Message, Error> {
        let guard = from_handle::<Guard>(self.guard).ok_or_else(no_handle)?;
        let paths = self.paths.as_ref();
        let paths: Option<Vec<&str>> =
            paths.map(|paths| paths.iter().map(|path| &**path).collect());
        guard.changed(paths.as_deref());
        Ok(Message::new(&Nothing {}, Vec::new()))
    }
}

#[derive(Serialize)]
struct Nothing {}

// MARK: - The drivers that are remembered

#[derive(Serialize)]
struct NewCache {
    cache: u64,
}

pub(crate) fn new_driver_cache() -> Message {
    let cache = new_handle(DriverCache::new());
    Message::new(&NewCache { cache }, Vec::new())
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CachedDrivers {
    git: Git,
    cache: u64,
}

impl CachedDrivers {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        // An option could be config, and the cache would not know.
        if !self.git.args.is_empty() {
            return Err(Error::invalid_field("args"));
        }
        let cache = from_handle::<DriverCache>(self.cache).ok_or_else(no_handle)?;
        let drivers = list(self.git, op, request, |gits| cache.drivers(gits))?;
        Ok(Message::new(&drivers, Vec::new()))
    }
}

// MARK: - The gate

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct NetworkToken<'a> {
    /// Its environment is the base.
    git: Git,
    target: Target,
    #[serde(borrow)]
    credentials: Vec<Credential<'a>>,
    platform: Platform,
}

impl NetworkToken<'_> {
    pub fn run(mut self, op: &Op, request: &Message) -> Result<Message, Error> {
        self.git.refuse_all_but_log_options()?;
        // It would count from the folder of this process, which can be in a repository.
        if !Path::new(&self.platform.root_folder).is_absolute() {
            return Err(Error::invalid_field("root_folder"));
        }
        let base = mem::take(&mut self.git.env);
        let decision = self.git.run_with(op, request, |new| {
            Ok(gate::network_token(
                &self.target,
                &self.credentials,
                base,
                &self.platform,
                new,
                op.cancel(),
            )?)
        })?;
        Ok(Message::new(&decision, Vec::new()))
    }
}

// MARK: - The pre-push hook

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct PrePush {
    /// Its environment is the one of a write.
    git: Git,
    /// How many the push gets.
    credentials: u32,
    platform: Platform,
    /// The folder to make.
    #[serde(deserialize_with = "nullable")]
    folder: Option<String>,
}

#[derive(Serialize)]
struct Script {
    script: String,
}

impl PrePush {
    pub fn run(self, op: &Op, request: &Message) -> Result<Message, Error> {
        let folder = self.folder.as_deref().map(Path::new);
        if folder.is_some_and(|folder| cfg!(not(unix)) || !folder.is_absolute()) {
            return Err(Error::invalid_field("folder"));
        }
        let env = self.git.env.clone();
        let script = list(self.git, op, request, |gits| {
            hooks::pre_push_script(gits, env, self.credentials, &self.platform)
        })?;
        #[cfg(unix)]
        if let Some(folder) = folder {
            // The host does not look for what a cancelled op left behind.
            if op.cancel().is_cancelled() {
                return Err(Error::cancelled());
            }
            hooks::write_hooks_folder(folder, &script)
                .map_err(|error| Error::new("write_failed").with("message", error.to_string()))?;
        }
        Ok(Message::new(&Script { script }, Vec::new()))
    }
}

// MARK: - A new SSH key

impl From<KeyError> for Error {
    fn from(error: KeyError) -> Self {
        match error {
            KeyError::InvalidComment => Self::new("invalid_comment"),
            KeyError::InvalidPath => Self::new("invalid_path"),
            KeyError::KeyExists { path } => Self::new("key_exists").with("path", path),
            KeyError::NoProgram => Self::new("program_missing"),
            KeyError::LinkFolder => Self::new("link_folder"),
            KeyError::Disk(message) => Self::new("disk_failed").with("message", message),
            KeyError::Keygen(error) => error.into(),
        }
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct GenerateKey {
    /// `None` when the host has none.
    program: Option<String>,
    env: BTreeMap<String, String>,
    stop_mode: StopModeName,
    path: String,
    path_rules: PathRules,
    comment: String,
    refuse_link_folder: bool,
}

#[derive(Serialize)]
struct Generated {
    exit_code: i32,
    stderr_tail: String,
}

impl GenerateKey {
    pub fn run(self, op: &Op) -> Result<Message, Error> {
        let keygen = match self.program {
            Some(program) => Some(command_without_folder(program, self.env, &self.stop_mode)?),
            None => None,
        };
        let key = NewKey {
            path: &self.path,
            rules: self.path_rules,
            comment: &self.comment,
            refuse_link_folder: self.refuse_link_folder,
        };
        let output = ssh_key::generate(&key, keygen, op.cancel())?;
        let generated = Generated {
            exit_code: output.exit_code,
            stderr_tail: output.stderr_tail,
        };
        Ok(Message::new(&generated, Vec::new()))
    }
}
