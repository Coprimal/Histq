//! What goes to a remote: fetches, lists of its tags, and pushes.
//!
//! THE GATE is asked right before each git that reaches a remote, with the config as it is then: `run_gated`, and
//! `background_env` for what nobody clicked. Only a git that it lets through gets a token, that of the host it goes to,
//! in an environment that is made for this one git and lives no longer. Every other git has the environment that the
//! host sent, without a token. After its answer a push still looks for the hook of the repository. A URL that changes
//! behind it leads no token to another host, because git has it for its own host alone. A proxy that somebody sets in
//! that moment still counts for this git.
//!
//! A TOKEN GOES NOWHERE ELSE. No argument has one, git writes no trace that could, and what a git with a token said is
//! cut out of its error.
//!
//! ONE TIME LIMIT is for all gits of an operation that go to a remote, and for what the gate takes. Without any time
//! left none starts.

use std::collections::{BTreeMap, BTreeSet};
use std::ffi::OsString;
use std::path::Path;
use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};

use super::remotes::{require_listed, require_remote};
use super::{NameKind, OpsError, Repo, require_full_id, require_name};
use crate::base::hosts::validated_host;
use crate::git_env::gate::{Attached, Decision, Target, network_token};
use crate::git_env::listings::{
    Gits, ListingError, credential_helpers, fetch_all_remotes, pushes_where_it_fetches,
    remote_group_loop, remote_groups, remote_urls,
};
use crate::git_env::{
    Access, Credential, NetworkKind, Platform, Variables, build, hooks, nullable,
};
use crate::process::{CancelToken, FailureClass, GitError};
use crate::state::profile::Profile;

/// A limit that nobody reaches. The clock cannot count to every number of the host.
const LONGEST: Duration = Duration::from_secs(24 * 60 * 60);

/// How a git reaches a remote. It has no `Debug`, so that nothing can print a token.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Network {
    /// The whole environment of a git without a token.
    pub env: Variables,
    /// What the environment of a git with one starts from, and that of a background fetch.
    pub base: Variables,
    #[serde(deserialize_with = "nullable")]
    pub profile: Option<Profile>,
    pub credentials: Vec<Credential<'static>>,
    pub platform: Platform,
    /// Of the whole operation. With 0 there is no time at all.
    pub timeout_ms: u64,
    /// Where the hook of a push with a token goes. On Unix the core makes this folder, and it goes with the push. On
    /// Windows it is there already, empty, and the host removes it.
    #[serde(deserialize_with = "nullable")]
    pub hooks_folder: Option<String>,
}

/// Why git got no token.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(tag = "reason", rename_all = "snake_case")]
pub enum Withheld {
    /// As in `Decision`.
    RepoNetworkConfig {
        keys: Vec<String>,
    },
    SubmoduleRecursion {
        keys: Vec<String>,
    },
    RemoteGroup {
        name: String,
    },
    /// No account of the profile is on this host.
    NoAccount {
        host: String,
    },
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct RemoteFailure {
    pub remote: String,
    pub error: OpsError,
}

/// For each remote its tags with the commits, or whatever else they name.
pub type Tags = BTreeMap<String, TagsOfRemote>;
pub type TagsOfRemote = BTreeMap<String, String>;

// MARK: - Fetch

/// Fetches every remote of `git fetch --all`, each through the gate. One that fails does not stop the others. The caller
/// has the turn in the lane, here and in all that follow, but not for the lists of tags.
pub fn fetch_all(repo: &mut Repo, network: &Network, prune: bool) -> Result<(), OpsError> {
    let deadline = network.deadline();
    let remotes = match fetch_all_remotes(&mut repo.gits) {
        Ok(remotes) => remotes,
        Err(ListingError::Git(GitError::Cancelled)) => return Err(GitError::Cancelled.into()),
        // Git says best what is wrong.
        Err(_) => {
            refuse_loop(repo, None)?;
            let args = fetch_args(prune, "--all");
            return run_gated(repo, network, &args, None, deadline).map(drop);
        }
    };
    refuse_loop(repo, Some(&remotes))?;
    let mut failures = Vec::new();
    for remote in &remotes {
        match fetch_one(repo, network, remote, prune, deadline) {
            Ok(()) => {}
            Err(OpsError::Git(GitError::Cancelled)) => return Err(GitError::Cancelled.into()),
            Err(error @ (OpsError::Git(_) | OpsError::TokenWithheld { .. })) => {
                let remote = remote.clone();
                failures.push(RemoteFailure { remote, error });
            }
            Err(error) => return Err(error),
        }
    }
    match failures.pop() {
        None => Ok(()),
        Some(only) if remotes.len() == 1 => Err(only.error),
        Some(last) => {
            failures.push(last);
            let tags = Tags::new();
            Err(OpsError::RemotesFailed { failures, tags })
        }
    }
}

pub fn fetch(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
    prune: bool,
) -> Result<(), OpsError> {
    require_remote(repo, remote)?;
    let deadline = network.deadline();
    refuse_loop(repo, Some(&[remote.into()]))?;
    fetch_one(repo, network, remote, prune, deadline)
}

/// Fetches the tag `name` and nothing else. Never one that stands elsewhere here.
pub fn fetch_tag(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
    name: &str,
) -> Result<(), OpsError> {
    require_name(NameKind::Tag, name)?;
    require_remote(repo, remote)?;
    let refspec = format!("refs/tags/{name}:refs/tags/{name}");
    let args = [
        "fetch",
        "--no-tags",
        "--no-write-fetch-head",
        "--end-of-options",
        remote,
        &refspec,
    ];
    let target = fetch_target(remote);
    run_gated(repo, network, &args, Some(&target), network.deadline()).map(drop)
}

/// The remotes that `fetch_all` goes to.
pub fn fetch_remotes(repo: &mut Repo) -> Result<Vec<String>, OpsError> {
    Ok(fetch_all_remotes(&mut repo.gits)?)
}

fn fetch_one(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
    prune: bool,
    deadline: Instant,
) -> Result<(), OpsError> {
    let args = [&fetch_args(prune, "--end-of-options")[..], &[remote]].concat();
    let target = fetch_target(remote);
    let result = run_gated(repo, network, &args, Some(&target), deadline);
    if let Err(OpsError::Git(error)) = &result
        && is_auth(error)
        && let Some(host) = host_without_account(repo, network, remote)?
    {
        let reason = Withheld::NoAccount { host };
        let error = Box::new(OpsError::Git(error.clone()));
        return Err(OpsError::TokenWithheld { reason, error });
    }
    result.map(drop)
}

fn fetch_args(prune: bool, last: &'static str) -> Vec<&'static str> {
    let prune: &[_] = if prune { &["--prune"] } else { &[] };
    [&["fetch"], prune, &[last]].concat()
}

pub(super) fn fetch_target(remote: &str) -> Target {
    let remotes = vec![remote.into()];
    Target::Fetch { remotes }
}

/// Git would never come to an end, and start more and more processes.
pub(super) fn refuse_loop(repo: &mut Repo, remotes: Option<&[String]>) -> Result<(), OpsError> {
    match remote_group_loop(&mut repo.gits, remotes)? {
        Some(name) => Err(OpsError::RemoteGroupLoop(name)),
        None => Ok(()),
    }
}

/// The host of the first URL of `remote` on which nobody has an account. One whose token cannot be used is still an
/// account.
fn host_without_account(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
) -> Result<Option<String>, GitError> {
    let credentials = network.credentials.iter();
    let known: BTreeSet<_> = credentials
        .filter_map(|credential| validated_host(&credential.host))
        .collect();
    let urls = match remote_urls(&mut repo.gits, remote, false) {
        Ok(urls) => urls,
        Err(ListingError::Git(GitError::Cancelled)) => return Err(GitError::Cancelled),
        // Then git's own error has to do.
        Err(_) => return Ok(None),
    };
    let mut hosts = urls.iter().filter_map(|url| {
        let authority = url.strip_prefix("https://")?.split('/').next()?;
        validated_host(authority.rsplit('@').next()?)
    });
    Ok(hosts.find(|host| !known.contains(host)))
}

// MARK: - Lists of tags

/// The tags that `remote` has. `None` when a push to it goes elsewhere: they would say nothing about that. This needs
/// no turn in the lane.
pub fn remote_tags(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
) -> Result<Option<TagsOfRemote>, OpsError> {
    require_remote(repo, remote)?;
    if !pushes_where_it_fetches(&mut repo.gits, remote)? {
        return Ok(None);
    }
    let args = tag_args(remote);
    let target = fetch_target(remote);
    let output = run_gated(repo, network, &args, Some(&target), network.deadline())?;
    Ok(Some(tags(&output)))
}

fn tag_args(remote: &str) -> [&str; 4] {
    ["ls-remote", "--tags", "--end-of-options", remote]
}

/// The tags of a list of git. An annotated one stands there twice, the second time with what it names.
fn tags(output: &[u8]) -> TagsOfRemote {
    let output = String::from_utf8_lossy(output);
    let (mut tags, mut peeled) = (TagsOfRemote::new(), TagsOfRemote::new());
    for line in output.lines() {
        let Some((id, name)) = line.split_once("\trefs/tags/") else {
            continue;
        };
        match name.strip_suffix("^{}") {
            Some(name) => peeled.insert(name.into(), id.into()),
            None => tags.insert(name.into(), id.into()),
        };
    }
    tags.extend(peeled);
    tags
}

// MARK: - What nobody clicked

/// What the gits of a background operation have in common.
struct Background {
    /// Of a git that only reads the config: a helper with a token never comes into the list of the user's own.
    listing_env: Variables,
    access: Access,
    remotes: Vec<String>,
}

impl Background {
    /// An error when the repository's config could lead the user's credentials elsewhere. A remote with the name of a
    /// group stays out: git would go to its members, which nobody looked at.
    fn new(repo: &mut Repo, network: &Network) -> Result<Self, OpsError> {
        let read = Access::Read {
            filter_drivers: Vec::new(),
            diff_drivers: Vec::new(),
        };
        let base = network.base.clone();
        let listing_env = build(None, base, &read, &[], &network.platform)?.env;
        with_env(&mut repo.gits, &listing_env, |gits| {
            let credential_helpers = credential_helpers(gits)?;
            let groups = remote_groups(gits)?;
            let mut remotes = fetch_all_remotes(gits)?;
            remotes.retain(|remote| !groups.iter().any(|group| group == remote.as_bytes()));
            Ok((credential_helpers, remotes))
        })
        .map(|(credential_helpers, remotes)| Self {
            listing_env: listing_env.clone(),
            access: Access::BackgroundFetch { credential_helpers },
            remotes,
        })
    }

    /// The environment of the gits that go to `remote`, and the credentials in it.
    fn env<'a>(
        &self,
        repo: &mut Repo,
        network: &'a Network,
        remote: &str,
    ) -> Result<(Variables, Vec<Credential<'a>>), OpsError> {
        let credentials = match network.decide(repo, &fetch_target(remote))? {
            Decision::Attach(attached) => network.attached(&attached),
            _ => Vec::new(),
        };
        Ok((network.env_for(&self.access, &credentials)?, credentials))
    }

    /// `None` when a push to `remote` goes elsewhere, and when it did not answer, or not in time: the tags are only an
    /// extra.
    fn tags(
        &self,
        repo: &mut Repo,
        network: &Network,
        remote: &str,
        deadline: Instant,
    ) -> Result<Option<TagsOfRemote>, OpsError> {
        if !self.pushes_where_it_fetches(repo, remote)? {
            return Ok(None);
        }
        let (env, credentials) = self.env(repo, network, remote)?;
        let args = tag_args(remote);
        match run_in(&mut repo.gits, &args, &env, &credentials, deadline) {
            Ok(output) => Ok(Some(tags(&output))),
            Err(GitError::Cancelled) => Err(GitError::Cancelled.into()),
            Err(_) => Ok(None),
        }
    }

    fn pushes_where_it_fetches(&self, repo: &mut Repo, remote: &str) -> Result<bool, OpsError> {
        let answer = with_env(&mut repo.gits, &self.listing_env, |gits| {
            pushes_where_it_fetches(gits, remote)
        });
        match answer {
            Err(ListingError::Git(GitError::Cancelled)) => Err(GitError::Cancelled.into()),
            answer => Ok(answer.unwrap_or(false)),
        }
    }
}

/// Fetches every remote of `git fetch --all`, and lists the tags of each. One that fails does not stop the others, and
/// also the only one is named in the error.
pub fn background_fetch(repo: &mut Repo, network: &Network, prune: bool) -> Result<Tags, OpsError> {
    let background = Background::new(repo, network)?;
    let deadline = network.deadline();
    let (mut tags, mut failures) = (Tags::new(), Vec::new());
    for remote in &background.remotes {
        let mut fetch = || -> Result<(), OpsError> {
            time_left(deadline, repo.gits.cancel)?;
            let (env, credentials) = background.env(repo, network, remote)?;
            let args = [&fetch_args(prune, "--end-of-options")[..], &[remote]].concat();
            run_in(&mut repo.gits, &args, &env, &credentials, deadline)?;
            Ok(())
        };
        match fetch() {
            Ok(()) => {}
            Err(error @ OpsError::Git(_)) if error != GitError::Cancelled.into() => {
                let remote = remote.clone();
                failures.push(RemoteFailure { remote, error });
                continue;
            }
            Err(error) => return Err(error),
        }
        if let Some(listed) = background.tags(repo, network, remote, deadline)? {
            tags.insert(remote.clone(), listed);
        }
    }
    if failures.is_empty() {
        Ok(tags)
    } else {
        Err(OpsError::RemotesFailed { failures, tags })
    }
}

/// The tags of every remote of `git fetch --all`. One that did not answer in time stays out. This needs no turn in the
/// lane.
pub fn background_tags(repo: &mut Repo, network: &Network) -> Result<Tags, OpsError> {
    let background = Background::new(repo, network)?;
    let deadline = network.deadline();
    let mut tags = Tags::new();
    for remote in &background.remotes {
        if time_left(deadline, repo.gits.cancel) == Err(GitError::Timeout) {
            break;
        }
        if let Some(listed) = background.tags(repo, network, remote, deadline)? {
            tags.insert(remote.clone(), listed);
        }
    }
    Ok(tags)
}

// MARK: - Push

#[derive(Clone, Copy)]
pub struct BranchPush<'a> {
    pub remote: &'a str,
    /// The local one.
    pub branch: &'a str,
    /// `None` for the same name.
    pub remote_branch: Option<&'a str>,
    /// Whether the local branch follows it from now on.
    pub set_upstream: bool,
    /// The commit that the branch must still have there: then it is replaced, whatever it is.
    pub lease: Option<&'a str>,
}

pub fn push_branch(repo: &mut Repo, network: &Network, push: &BranchPush) -> Result<(), OpsError> {
    if let Some(lease) = push.lease {
        require_full_id(lease)?;
    }
    require_name(NameKind::Branch, push.branch)?;
    let target = push.remote_branch.unwrap_or(push.branch);
    require_name(NameKind::Branch, target)?;
    require_listed(repo, push.remote)?;
    let lease = push.lease;
    let lease = lease.map(|lease| format!("--force-with-lease=refs/heads/{target}:{lease}"));
    let refspec = format!("refs/heads/{}:refs/heads/{target}", push.branch);
    let mut args = vec!["push"];
    if push.set_upstream {
        args.push("-u");
    }
    args.extend(lease.as_deref());
    args.extend(["--end-of-options", push.remote, &refspec]);
    run_push(repo, network, &args, push.remote, network.deadline())
}

/// Every branch and tag there becomes what it is here, and what is not here goes.
pub fn push_mirror(repo: &mut Repo, network: &Network, remote: &str) -> Result<(), OpsError> {
    require_listed(repo, remote)?;
    let args = ["push", "--mirror", "--end-of-options", remote];
    run_push(repo, network, &args, remote, network.deadline())
}

pub fn push_tag(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
    name: &str,
) -> Result<(), OpsError> {
    require_name(NameKind::Tag, name)?;
    require_listed(repo, remote)?;
    let refspec = format!("refs/tags/{name}:refs/tags/{name}");
    push_refspec(repo, network, remote, &refspec, network.deadline())
}

#[derive(Clone, Copy, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum RefKind {
    Branch,
    Tag,
}

/// Deletes the branch or the tag `name` there.
pub fn delete(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
    kind: RefKind,
    name: &str,
) -> Result<(), OpsError> {
    let (kind, folder) = match kind {
        RefKind::Branch => (NameKind::Branch, "heads"),
        RefKind::Tag => (NameKind::Tag, "tags"),
    };
    require_name(kind, name)?;
    require_listed(repo, remote)?;
    let refspec = format!(":refs/{folder}/{name}");
    push_refspec(repo, network, remote, &refspec, network.deadline())
}

/// Pushes what is known here of the branch `name` there as `new_name`, then deletes `name` there. When the second push
/// fails, or does not start any more, both are there.
pub fn rename_branch(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
    name: &str,
    new_name: &str,
) -> Result<(), OpsError> {
    require_name(NameKind::Branch, name)?;
    require_name(NameKind::Branch, new_name)?;
    if name == new_name {
        // The second push would delete it.
        let (what, value) = (NameKind::Branch, new_name.into());
        return Err(OpsError::InvalidName { what, value });
    }
    require_listed(repo, remote)?;
    let deadline = network.deadline();
    let copy = format!("refs/remotes/{remote}/{name}:refs/heads/{new_name}");
    push_refspec(repo, network, remote, &copy, deadline)?;
    push_refspec(
        repo,
        network,
        remote,
        &format!(":refs/heads/{name}"),
        deadline,
    )
}

fn push_refspec(
    repo: &mut Repo,
    network: &Network,
    remote: &str,
    refspec: &str,
    deadline: Instant,
) -> Result<(), OpsError> {
    let args = ["push", "--end-of-options", remote, refspec];
    run_push(repo, network, &args, remote, deadline)
}

fn run_push(
    repo: &mut Repo,
    network: &Network,
    args: &[&str],
    remote: &str,
    deadline: Instant,
) -> Result<(), OpsError> {
    let target = Target::Push {
        remote: remote.into(),
    };
    run_gated(repo, network, args, Some(&target), deadline).map(drop)
}

// MARK: - The gated run

impl Network {
    pub(super) fn deadline(&self) -> Instant {
        Instant::now() + Duration::from_millis(self.timeout_ms).min(LONGEST)
    }

    /// The same for gits with these `variables` and no other value for one of them.
    pub(super) fn with(&self, variables: &[(&str, &str)]) -> Self {
        let with = |all: &Variables| {
            let mut all = all.clone();
            for (name, value) in variables {
                if self.platform.ignore_env_case {
                    all.retain(|other, _| !other.eq_ignore_ascii_case(name));
                }
                all.insert((*name).into(), (*value).into());
            }
            all
        };
        let credentials = self.credentials.iter().map(|credential| Credential {
            kind: credential.kind,
            host: credential.host.to_string().into(),
            username: credential.username.to_string().into(),
            token: credential.token.to_string().into(),
        });
        Self {
            env: with(&self.env),
            base: with(&self.base),
            profile: self.profile.clone(),
            credentials: credentials.collect(),
            platform: self.platform.clone(),
            timeout_ms: self.timeout_ms,
            hooks_folder: self.hooks_folder.clone(),
        }
    }

    /// What the gate says for a git that goes to `target`.
    pub(super) fn decide(&self, repo: &mut Repo, target: &Target) -> Result<Decision, GitError> {
        let base = self.base.clone();
        let cancel = repo.gits.cancel;
        let new = &mut *repo.gits.new;
        network_token(target, &self.credentials, base, &self.platform, new, cancel)
    }

    /// The credentials that the gate gave, each for the host for which it gave it, and no other.
    fn attached(&self, attached: &[Attached]) -> Vec<Credential<'_>> {
        let credentials = attached.iter().map(|attached| {
            let credential = &self.credentials[attached.credential];
            Credential {
                kind: credential.kind,
                host: attached.host.clone().into(),
                username: (&*credential.username).into(),
                token: (&*credential.token).into(),
            }
        });
        credentials.collect()
    }

    /// The environment of a git with these credentials.
    fn env_for(&self, access: &Access, credentials: &[Credential]) -> Result<Variables, OpsError> {
        let (profile, base) = (self.profile.as_ref(), self.base.clone());
        let mut built = build(profile, base, access, credentials, &self.platform)?;
        if !built.secrets.is_empty() {
            // Those that the user has set for the app: git and curl would write into them what they send.
            let is_trace = |name: &str| {
                let name = name.to_ascii_uppercase();
                name.starts_with("GIT_TRACE") || name == "GIT_CURL_VERBOSE"
            };
            built.env.retain(|name, _| !is_trace(name));
            // The config of the user can ask for these too, and this is stronger.
            for name in ["GIT_TRACE2", "GIT_TRACE2_EVENT", "GIT_TRACE2_PERF"] {
                built.env.insert(name.into(), "0".into());
            }
        }
        for secret in built.secrets {
            let value = credentials[secret.credential].secret(secret.form);
            built.env.insert(secret.name, value);
        }
        Ok(built.env)
    }
}

/// Runs the git for `args`, which goes to `target`, with the tokens that the gate gives it. Without a `target` nobody
/// knows where it goes, so it gets none.
pub(super) fn run_gated(
    repo: &mut Repo,
    network: &Network,
    args: &[&str],
    target: Option<&Target>,
    deadline: Instant,
) -> Result<Vec<u8>, OpsError> {
    time_left(deadline, repo.gits.cancel)?;
    let decision = match target {
        Some(target) => network.decide(repo, target)?,
        None => Decision::LookupFailed {},
    };
    let asked = Asked::ByUser;
    run_decided(repo, network, args, target, decision, asked, deadline)
}

/// Whether the user asked for what a git gets. One that nobody asked for uses no protocol that git allows only to a
/// user, when the rules say so. That of a submodule never does: its URL comes with the repository.
#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Asked {
    ByUser,
    ByNobody,
}

/// As `run_gated`, after the gate has said its decision for this git.
pub(super) fn run_decided(
    repo: &mut Repo,
    network: &Network,
    args: &[&str],
    target: Option<&Target>,
    decision: Decision,
    asked: Asked,
    deadline: Instant,
) -> Result<Vec<u8>, OpsError> {
    let is_limited = matches!(target, Some(Target::Submodule { .. }))
        || (asked == Asked::ByNobody && !repo.rules.protocol_from_user);
    let limit = |mut env: Variables| {
        if is_limited {
            env.insert("GIT_PROTOCOL_FROM_USER".into(), "0".into());
        }
        env
    };
    let Decision::Attach(attached) = decision else {
        let env = limit(network.env.clone());
        let result = run_in(&mut repo.gits, args, &env, &[], deadline);
        return result.map_err(|error| withheld(decision, error));
    };
    let credentials = network.attached(&attached);
    let hooks_folder;
    let access = if let Some(Target::Push { .. }) = target {
        hooks_folder = HooksFolder::new(repo, network, credentials.len())?;
        let hooks_path = hooks_folder.0.into();
        Access::Network(NetworkKind::Push { hooks_path })
    } else {
        Access::Network(NetworkKind::Fetch)
    };
    let env = limit(network.env_for(&access, &credentials)?);
    Ok(run_in(&mut repo.gits, args, &env, &credentials, deadline)?)
}

/// The error of a git that the gate gave no token. The user can only do something about a config that kept it back.
fn withheld(decision: Decision, error: GitError) -> OpsError {
    let reason = match decision {
        _ if !is_auth(&error) => return error.into(),
        Decision::RepoNetworkConfig { keys } => Withheld::RepoNetworkConfig { keys },
        Decision::SubmoduleRecursion { keys } => Withheld::SubmoduleRecursion { keys },
        Decision::RemoteGroup { name } => Withheld::RemoteGroup { name },
        Decision::Attach(_)
        | Decision::NoToken {}
        | Decision::OtherUrl {}
        | Decision::LookupFailed {} => return error.into(),
    };
    let error = Box::new(error.into());
    OpsError::TokenWithheld { reason, error }
}

fn is_auth(error: &GitError) -> bool {
    let class = FailureClass::Auth;
    matches!(error, GitError::Failed { class: is, .. } if *is == class)
}

/// The folder with the hook of one push with a token.
struct HooksFolder<'a>(&'a str);

impl<'a> HooksFolder<'a> {
    fn new(repo: &mut Repo, network: &'a Network, credentials: usize) -> Result<Self, OpsError> {
        let Some(folder) = network.hooks_folder.as_deref() else {
            // The hook of the repository would not run, or would see the token.
            return Err(OpsError::Unsupported(
                "a push without a hooks_folder".into(),
            ));
        };
        // Where git finds the hook, and what the hook sees.
        let (profile, base) = (network.profile.as_ref(), network.base.clone());
        let env = build(profile, base, &Access::Write, &[], &network.platform)?.env;
        let script = with_env(&mut repo.gits, &env, |gits| {
            let credentials = u32::try_from(credentials).unwrap_or(u32::MAX);
            hooks::pre_push_script(gits, env.clone(), credentials, &network.platform)
        })?;
        #[cfg(unix)]
        let written = hooks::write_hooks_folder(Path::new(folder), &script);
        #[cfg(not(unix))]
        let written = hooks::fill_hooks_folder(Path::new(folder), &script);
        written.map_err(|error| OpsError::Disk {
            path: folder.into(),
            error: error.to_string(),
        })?;
        Ok(Self(folder))
    }
}

#[cfg(unix)]
impl Drop for HooksFolder<'_> {
    fn drop(&mut self) {
        // What stays behind holds no secret.
        let _ = std::fs::remove_dir_all(self.0);
    }
}

/// Runs the git for `args` with `env`, which has the tokens of `credentials`, in the time that is left.
fn run_in(
    gits: &mut Gits,
    args: &[&str],
    env: &Variables,
    credentials: &[Credential],
    deadline: Instant,
) -> Result<Vec<u8>, GitError> {
    let left = time_left(deadline, gits.cancel)?;
    let mut git = with_env(gits, env, |gits| gits.command(args));
    git.timeout = Some(left);
    // What a push sent is on the server, also when the cancel or the end of the time came before git was gone.
    let has_pushed = Arc::new(AtomicBool::new(false));
    if args[0] == "push" {
        let (has_pushed, hook) = (Arc::clone(&has_pushed), git.on_finished.take());
        git.on_finished = Some(Box::new(move |finished| {
            has_pushed.store(finished.exit_code == 0, Ordering::Relaxed);
            if let Some(hook) = hook {
                hook(finished);
            }
        }));
    }
    match git.run(gits.cancel) {
        Ok(output) => Ok(output.stdout),
        Err(_) if has_pushed.load(Ordering::Relaxed) => Ok(Vec::new()),
        Err(error) => Err(without_tokens(error, credentials)),
    }
}

/// A server, or a program that git started, can have said what it got.
fn without_tokens(mut error: GitError, credentials: &[Credential]) -> GitError {
    if let GitError::Failed { stderr_tail, .. } = &mut error {
        for credential in credentials {
            *stderr_tail = stderr_tail.replace(&*credential.token, "***");
        }
    }
    error
}

/// An error when there is none: git takes no limit for one without an end.
pub(super) fn time_left(deadline: Instant, cancel: &CancelToken) -> Result<Duration, GitError> {
    if cancel.is_cancelled() {
        return Err(GitError::Cancelled);
    }
    let left = deadline.saturating_duration_since(Instant::now());
    if left.is_zero() {
        return Err(GitError::Timeout);
    }
    Ok(left)
}

/// Runs `work` with gits that have `env` and no other variable.
fn with_env<T>(gits: &mut Gits, env: &Variables, work: impl FnOnce(&mut Gits) -> T) -> T {
    let text = |text: &String| OsString::from(text);
    let mut new = || {
        let mut git = (gits.new)();
        let variables = env.iter();
        git.env = variables
            .map(|(name, value)| (text(name), text(value)))
            .collect();
        git
    };
    work(&mut Gits {
        new: &mut new,
        cancel: gits.cancel,
    })
}
