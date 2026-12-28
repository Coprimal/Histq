//! The ops and calls on git's environment. The header has their messages.
//!
//! A credential comes in with a request and never goes out: not in a reply, and not in an error, whose text holds
//! nothing of a request.

use std::collections::BTreeSet;
use std::mem;
use std::path::Path;

use histq_core::base::hosts;
use histq_core::git_env::gate::{self, Target};
use histq_core::git_env::listings::{self, Gits, ListingError};
use histq_core::git_env::{
    self, Access, AskPassMissing, BaseRules, Credential, Platform, Variables, hooks, nullable,
};
use histq_core::state::profile::Profile;
use serde::{Deserialize, Serialize};

use crate::process::Git;
use crate::text::Text;
use crate::{Error, Message, Op};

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
