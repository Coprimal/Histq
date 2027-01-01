//! Decides which command may carry an account's token. It never touches the network, and any doubt means no token.
//!
//! A command gets tokens only when every URL it contacts, after the rewrites that git applies, is `https://<host>/...`
//! for the host of one of the credentials, and the repository's own config has nothing that could send them elsewhere.
//! It gets those of the hosts it contacts and no other.

use std::collections::BTreeMap;
use std::fs;
use std::io;
use std::path::Path;

use serde::{Deserialize, Serialize};

use super::guard::OWN_WORK_TREE;
use super::listings::{
    Gits, ListingError, NO_MATCH, Submodules, entry, line, network_config, records, remote_groups,
    remote_names, remote_urls,
};
use super::{Access, Credential, Platform, Variables, build, usable_credentials};
use crate::base::hosts::{AZURE_DEVOPS, HostingKind, validated_host};
use crate::base::paths::PathRules;
use crate::process::{CancelToken, GitCommand, GitError};

/// What a command contacts.
#[derive(Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
pub enum Target {
    /// Every fetch URL of each of these remotes.
    Fetch { remotes: Vec<String> },
    /// Every push URL of this remote.
    Push { remote: String },
    /// There is no repository yet.
    Clone { url: String },
    /// A fetch or a clone of the submodule at this path of the worktree, as `.gitmodules` has it, but not of those in
    /// it: the URL that the repository's config gives it and, once it has a git folder, every fetch URL of that
    /// repository.
    Submodule { path: String },
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Decision {
    /// These credentials and no other.
    Attach(Vec<Attached>),
    /// No credential is usable.
    NoToken {},
    /// The repository's own config has these keys, each of which could send a token elsewhere or run a command that
    /// sees it.
    RepoNetworkConfig { keys: Vec<String> },
    /// `git fetch <name>` would fetch the remote group with that name, whose URLs nobody checked.
    RemoteGroup { name: String },
    /// A URL is on no credential's host, or there is none.
    OtherUrl {},
    /// Git did not tell everything.
    LookupFailed {},
    /// The repository has submodules, and these keys make git go into them. A command with a token never does, so it
    /// would not do what the user has set.
    SubmoduleRecursion { keys: Vec<String> },
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Attached {
    /// The place of the credential in the request.
    pub credential: usize,
    /// For which host git gets it. That of an Azure DevOps account can be another than its own.
    pub host: String,
}

/// The gits of `new_git` run with `base` as a read, so they have no transport.
///
/// The only error is `GitError::Cancelled`.
pub fn network_token(
    target: &Target,
    credentials: &[Credential],
    base: Variables,
    platform: &Platform,
    new_git: &mut dyn FnMut() -> GitCommand,
    cancel: &CancelToken,
) -> Result<Decision, GitError> {
    let access = Access::Read {
        filter_drivers: Vec::new(),
        diff_drivers: Vec::new(),
    };
    let read = build(None, base, &access, &[], platform).map_err(|_| Doubt);
    let decision = read.and_then(|read| {
        let mut new = || {
            let mut git = new_git();
            let env = read.env.iter();
            git.env = env
                .map(|(name, value)| (name.into(), value.into()))
                .collect();
            git
        };
        let mut gits = Gits {
            new: &mut new,
            cancel,
        };
        decide(&mut gits, target, credentials, platform)
    });
    // Also when the cancel came behind the last git: a cancelled gate gives no token.
    if cancel.is_cancelled() {
        return Err(GitError::Cancelled);
    }
    Ok(decision.unwrap_or(Decision::LookupFailed {}))
}

/// Something could not be found out.
struct Doubt;

impl From<ListingError> for Doubt {
    fn from(_: ListingError) -> Self {
        Self
    }
}

fn decide(
    gits: &mut Gits,
    target: &Target,
    credentials: &[Credential],
    platform: &Platform,
) -> Result<Decision, Doubt> {
    let usable = usable_credentials(credentials);
    if usable.is_empty() {
        return Ok(Decision::NoToken {});
    }
    if !matches!(target, Target::Clone { .. }) {
        let keys = network_config(gits)?.repo_keys;
        if !keys.is_empty() {
            return Ok(Decision::RepoNetworkConfig { keys });
        }
    }
    let urls = match target {
        Target::Clone { url } => rewritten(gits, url, platform)?.into(),
        Target::Fetch { remotes } => {
            let groups = remote_groups(gits)?;
            let is_group = |remote: &&String| groups.iter().any(|name| name == remote.as_bytes());
            if let Some(name) = remotes.iter().find(is_group).cloned() {
                return Ok(Decision::RemoteGroup { name });
            }
            let mut urls = Vec::new();
            for remote in remotes {
                urls.extend(remote_urls(gits, remote, false)?);
            }
            urls
        }
        Target::Push { remote } => remote_urls(gits, remote, true)?,
        Target::Submodule { path } => match submodule(gits, path, platform)? {
            None => return Ok(Decision::OtherUrl {}),
            Some(submodule) if !submodule.repo_keys.is_empty() => {
                let keys = submodule.repo_keys;
                return Ok(Decision::RepoNetworkConfig { keys });
            }
            Some(submodule) => submodule.urls,
        },
    };
    let Some(attached) = attached(&urls, &usable, credentials) else {
        return Ok(Decision::OtherUrl {});
    };
    if matches!(target, Target::Fetch { .. } | Target::Push { .. }) {
        let keys = submodule_recursion(gits)?;
        if !keys.is_empty() {
            return Ok(Decision::SubmoduleRecursion { keys });
        }
    }
    Ok(Decision::Attach(attached))
}

/// The credentials of the hosts that `urls` reach, in their own order; `None` when one is on no host of theirs, and
/// without any. `usable` as `usable_credentials` gives it.
fn attached(
    urls: &[String],
    usable: &[(usize, String)],
    credentials: &[Credential],
) -> Option<Vec<Attached>> {
    if urls.is_empty() {
        return None;
    }
    let kind = |place: usize| credentials[place].kind;
    let mut is_reached = vec![false; usable.len()];
    let mut legacy: Vec<Attached> = Vec::new();
    for url in urls {
        let found = usable.iter().position(|(place, host)| {
            // The clone links of these have the user's name in them. Elsewhere such a name picks one of the user's own
            // logins, which the token must not replace.
            let allows_username = match kind(*place) {
                HostingKind::BitbucketCloud
                | HostingKind::BitbucketDataCenter
                | HostingKind::AzureDevOps => true,
                HostingKind::GitHub | HostingKind::GitLab => false,
            };
            is_token_url(url, host, allows_username)
        });
        if let Some(at) = found {
            is_reached[at] = true;
            continue;
        }
        let host = visual_studio_host(url)?;
        let (credential, _) = *usable.iter().find(|(place, host)| {
            kind(*place) == HostingKind::AzureDevOps && host == AZURE_DEVOPS
        })?;
        if !legacy.iter().any(|attached| attached.host == host) {
            legacy.push(Attached { credential, host });
        }
    }
    let reached = usable.iter().zip(is_reached);
    let reached = reached.filter(|(_, is_reached)| *is_reached);
    let reached = reached.map(|((credential, host), _)| Attached {
        credential: *credential,
        host: host.clone(),
    });
    Some(reached.chain(legacy).collect())
}

/// The host of `https://<organization>.visualstudio.com/...`, where the organizations of Azure DevOps still answer.
/// `None` for all else on that domain, such as `vs-ssh` and `app.vssps`.
fn visual_studio_host(url: &str) -> Option<String> {
    let authority = url.strip_prefix("https://")?.split('/').next()?;
    let host = authority.rsplit('@').next()?.to_ascii_lowercase();
    let organization = host.strip_suffix(".visualstudio.com")?;
    let is_label = (1..=63).contains(&organization.len())
        && (organization.bytes()).all(|byte| byte.is_ascii_alphanumeric() || byte == b'-')
        && !organization.starts_with('-')
        && !organization.ends_with('-');
    (is_label && organization != "vs-ssh" && is_token_url(url, &host, true)).then_some(host)
}

/// Whether git may send the token of `host` (as `validated_host` gives it) to `url`: exactly `https://<host>/...`, with
/// a lowercase scheme, the same port or none, and only printable ASCII. What is before the first `/` must be the host,
/// so `?`, `#`, `%`, `\` and a dot at its end all fail. `allows_username` also lets a bare user name through, as in the
/// clone links of Bitbucket and Azure DevOps: no password, no second `@` and nothing percent-encoded.
pub fn is_token_url(url: &str, host: &str, allows_username: bool) -> bool {
    let is_printable = url.bytes().all(|byte| byte.is_ascii_graphic());
    let Some((mut authority, _)) = url
        .strip_prefix("https://")
        .filter(|_| is_printable)
        .and_then(|rest| rest.split_once('/'))
    else {
        return false;
    };
    if allows_username && let Some((user, rest)) = authority.split_once('@') {
        let is_plain =
            |byte: u8| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-');
        if user.is_empty() || !user.bytes().all(is_plain) {
            return false;
        }
        authority = rest;
    }
    validated_host(authority).is_some_and(|validated| validated == host)
}

// MARK: - URLs

/// `url` and what the user's rewrites make of it. Git finds that out in a folder where no repository's config applies.
fn rewritten(gits: &mut Gits, url: &str, platform: &Platform) -> Result<[String; 2], Doubt> {
    let args = ["ls-remote", "--get-url", "--end-of-options", url];
    let output = gits.inside(&platform.root_folder, |gits| gits.run(&args))?;
    let rewritten = output.strip_suffix(b"\n").ok_or(Doubt)?;
    Ok([url.into(), String::from_utf8_lossy(rewritten).into_owned()])
}

struct Submodule {
    urls: Vec<String>,
    /// As in `NetworkConfig`, of the submodule's own repository.
    repo_keys: Vec<String>,
}

/// What a fetch of the submodule at `path` contacts. `None` when there is none, when git would refuse its path or its
/// name, or when it has no URL.
fn submodule(gits: &mut Gits, path: &str, platform: &Platform) -> Result<Option<Submodule>, Doubt> {
    // `\` is a second separator on Windows, and `:` ends the name of a drive or starts that of a stream.
    let has_other_separator =
        |text: &str| platform.path_rules == PathRules::Windows && text.contains(['\\', ':']);
    let is_dots = |part: &str| part == "." || part == "..";
    if path.is_empty()
        || path.starts_with('/')
        || path.split('/').any(is_dots)
        || has_other_separator(path)
    {
        return Ok(None);
    }
    let top = line(&gits.run(&["rev-parse", "--show-toplevel"])?)?;
    let file = format!("{top}/.gitmodules");
    let pattern = r"^submodule\..*\.path$";
    // `--file` leaves out what that file includes, as git does with it.
    let args = ["config", "-z", "--file", &file, "--get-regexp", pattern];
    let listing = gits.run_allowing(&args, &NO_MATCH)?;
    let mut names = Vec::new();
    for record in records(&listing)? {
        let (key, value) = entry(record);
        if value == Some(path.as_bytes()) {
            let name = key.strip_prefix(b"submodule.");
            names.extend(name.and_then(|name| name.strip_suffix(b".path")));
        }
    }
    let [name] = names[..] else {
        return Ok(None);
    };
    let name = str::from_utf8(name).map_err(|_| Doubt)?;
    if name.is_empty() || name.split('/').any(|part| part == "..") || has_other_separator(name) {
        return Ok(None);
    }

    let configured = Submodules::read(gits)?;
    if configured.places(name) {
        // Git can take a repository there that is not looked at below.
        return Err(Doubt);
    }
    let mut urls = Vec::new();
    for (other, url) in &configured.urls {
        if other == name.as_bytes() {
            let url = String::from_utf8_lossy(url);
            urls.extend(rewritten(gits, &url, platform)?);
        }
    }
    if urls.is_empty() {
        return Ok(None);
    }

    // Its own repository, when there is one: in the worktree, or in the git folder, where an update takes it from. When
    // that is broken, git finds the one around it.
    let checked_out = format!("{top}/{path}");
    let is_checked_out = exists(&format!("{checked_out}/.git"))?;
    let (folder, asks_for) = if is_checked_out {
        (checked_out, "--show-toplevel")
    } else {
        let git_path = format!("modules/{name}");
        let folder = line(&gits.run(&[
            "rev-parse",
            "--path-format=absolute",
            "--git-path",
            &git_path,
        ])?)?;
        if !exists(&folder)? {
            let repo_keys = Vec::new();
            return Ok(Some(Submodule { urls, repo_keys }));
        }
        (folder, "--absolute-git-dir")
    };
    // A relative one would count from the folder of this process.
    if !Path::new(&folder).is_absolute() {
        return Err(Doubt);
    }
    let mut new = || {
        let mut git = (gits.new)();
        if !is_checked_out {
            let (name, value) = OWN_WORK_TREE;
            git.env.push((name.into(), value.into()));
        }
        git
    };
    let mut gits = Gits {
        new: &mut new,
        cancel: gits.cancel,
    };
    gits.inside(&folder, |gits| {
        if line(&gits.run(&["rev-parse", asks_for])?)? != folder {
            return Err(Doubt);
        }
        let repo_keys = network_config(gits)?.repo_keys;
        for remote in remote_names(gits)? {
            urls.extend(remote_urls(gits, &remote, false)?);
        }
        Ok(Some(Submodule { urls, repo_keys }))
    })
}

/// Whether anything is there, also a link that leads nowhere.
fn exists(path: &str) -> Result<bool, Doubt> {
    match fs::symlink_metadata(path) {
        Ok(_) => Ok(true),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(false),
        Err(_) => Err(Doubt),
    }
}

// MARK: - Recursion

/// The keys that make a fetch or a push go into submodules, when the repository has any.
fn submodule_recursion(gits: &mut Gits) -> Result<Vec<String>, Doubt> {
    let pattern = r"^(submodule\..*|fetch\.recursesubmodules|push\.recursesubmodules)$";
    let output = gits.run_allowing(&["config", "-z", "--get-regexp", pattern], &NO_MATCH)?;
    let mut is_on = BTreeMap::new();
    let mut has_submodules = false;
    for record in records(&output)? {
        let (key, value) = entry(record);
        match key {
            b"submodule.recurse" | b"fetch.recursesubmodules" | b"push.recursesubmodules" => {
                // Without a value it is on. The last one counts.
                let value = value.map(<[u8]>::to_ascii_lowercase);
                let is_off = matches!(
                    value.as_deref(),
                    Some(b"" | b"0" | b"no" | b"off" | b"false")
                );
                is_on.insert(String::from_utf8_lossy(key).into_owned(), !is_off);
            }
            // `submodule.<name>.<variable>`. `submodule.fetchJobs` and the like say nothing.
            _ => {
                let dots = key.iter().filter(|&&byte| byte == b'.').count();
                has_submodules |= key == b"submodule.active" || dots > 1;
            }
        }
    }
    if !has_submodules {
        has_submodules = match gits.run(&["rev-parse", "--show-toplevel"]) {
            Ok(top) => exists(&format!("{}/.gitmodules", line(&top)?))?,
            // Git says so itself: there is no worktree.
            Err(ListingError::Git(GitError::Failed { signal: None, .. })) => false,
            Err(_) => return Err(Doubt),
        };
    }
    is_on.retain(|_, is_on| *is_on && has_submodules);
    Ok(is_on.into_keys().collect())
}
