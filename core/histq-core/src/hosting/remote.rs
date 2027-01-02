//! Names of repositories: what the URL of a git remote says, and where a repository, its branches, commits, pull requests and
//! issues are on the website of its code host.

use serde::{Deserialize, Serialize};

use super::cache::RepositoryKey;
use super::client::Client;
use super::http::{decoded, has_whole_escapes, segment, strictly_encoded};
use crate::base::hosts::{self, HostingKind};

// MARK: - Remote URLs

/// `https://[user@]host[:port]/path`, `ssh://[user@]host[:port]/path` (also `git+ssh://`, `ssh+git://`) or
/// `[user@]host:path`. Which host gets a token follows from it, so it is the one that git and curl reach.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct RemoteUrl {
    /// In lowercase. Only an `https` URL keeps its port: it is that of the API too.
    pub host: String,
    /// Decoded, without `.git` at the end. None is empty, `.` or `..`, and none has a `/`.
    pub segments: Vec<String>,
    /// A user without a password (`git@`, `org@dev.azure.com`).
    pub has_username: bool,
    /// `user:token@`, which no remote URL should have.
    pub has_password: bool,
}

impl RemoteUrl {
    /// `None` for other schemes and for local paths, and for a host or a path that is not plain. With `has_drives`, `C:`
    /// starts a path, as on Windows; else it is the host `c`.
    pub fn parse(url: &str, has_drives: bool) -> Option<Self> {
        let schemes = ["https://", "ssh://", "git+ssh://", "ssh+git://"];
        let rest = schemes.iter().find_map(|scheme| {
            let (start, rest) = url.split_at_checked(scheme.len())?;
            start
                .eq_ignore_ascii_case(scheme)
                .then_some((*scheme, rest))
        });
        let (authority, path) = match rest {
            Some((_, rest)) => rest.split_once('/')?,
            None => {
                let (authority, path) = url.split_once(':').filter(|_| !url.contains("://"))?;
                let is_drive = has_drives
                    && authority.len() == 1
                    && authority.as_bytes()[0].is_ascii_alphabetic();
                if authority.contains('/') || is_drive {
                    return None;
                }
                (authority, path.strip_prefix('/').unwrap_or(path))
            }
        };
        // A mark behind a delimiter would show another host than the one that is reached.
        if !authority.is_ascii() {
            return None;
        }
        // The last `@`, as git and curl do.
        let (user, host) = match authority.rsplit_once('@') {
            Some((user, host)) => (Some(user), host),
            None => (None, authority),
        };
        let has_api_port = rest.is_some_and(|(scheme, _)| scheme == "https://");
        let host = match host.split_once(':') {
            Some((name, _)) if !has_api_port => name,
            _ => host,
        };

        let path = path.trim_end_matches('/');
        let name_end = path.len().saturating_sub(".git".len());
        let path = match path.split_at_checked(name_end) {
            Some((path, end)) if end.eq_ignore_ascii_case(".git") => path,
            _ => path,
        };
        let name = |segment: &str| {
            let name = Some(segment).filter(|segment| has_whole_escapes(segment));
            let name = String::from_utf8(decoded(name?)).ok()?;
            (!matches!(&*name, "" | "." | "..") && !name.contains('/')).then_some(name)
        };
        Some(Self {
            host: hosts::validated_host(host)?,
            segments: path.split('/').map(name).collect::<Option<_>>()?,
            has_username: user.is_some_and(|user| !user.is_empty() && !user.contains(':')),
            has_password: user.is_some_and(|user| user.contains(':')),
        })
    }
}

// MARK: - Web pages

/// A page of a repository on the website of its code host.
#[derive(Clone, Debug, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum WebTarget {
    Repository,
    Branch(String),
    Commit(String),
    PullRequest(i64),
    Issue(i64),
}

impl Client {
    /// `None` for a repository on another host, for a page that the code host does not have, and for a name that leads
    /// somewhere else.
    pub fn web_url(&self, repository: &RepositoryKey, target: &WebTarget) -> Option<String> {
        let RepositoryKey { host, path } = repository;
        let path: Vec<_> = path.iter().map(String::as_str).collect();
        if host.to_ascii_lowercase() != self.host || !path.iter().all(is_name) {
            return None;
        }
        // Where GitHub has an owner with a `/`, it is one name.
        let owner = path
            .split_last()
            .map_or(String::new(), |(_, owner)| owner.join("/"));
        let mut names: Vec<&str> = self.base_path.iter().map(String::as_str).collect();
        match (self.kind, &path[..]) {
            (HostingKind::GitHub, [_, .., name]) => names.extend([&*owner, name]),
            (HostingKind::GitLab, [_, _, ..]) => {
                names.extend(&path);
                if !matches!(target, WebTarget::Repository) {
                    names.push("-");
                }
            }
            (HostingKind::BitbucketCloud, [_, _]) => names.extend(&path),
            (HostingKind::BitbucketDataCenter, [project, name]) => {
                let owner = match project.strip_prefix('~') {
                    Some(user) => ["users", user],
                    None => ["projects", project],
                };
                names.extend(owner);
                names.extend(["repos", name]);
            }
            (HostingKind::AzureDevOps, [organization, project, name]) => {
                names.extend([organization, project, "_git", name]);
            }
            _ => return None,
        }

        let (branch, commit, pull_request, issue) = match self.kind {
            HostingKind::GitHub => ("tree", "commit", "pull", Some("issues")),
            HostingKind::GitLab => ("tree", "commit", "merge_requests", Some("issues")),
            HostingKind::BitbucketCloud => ("src", "commits", "pull-requests", None),
            HostingKind::BitbucketDataCenter => ("browse", "commits", "pull-requests", None),
            HostingKind::AzureDevOps => ("", "commit", "pullrequest", None),
        };
        let number;
        let mut query = String::new();
        match target {
            WebTarget::Repository if self.kind == HostingKind::BitbucketDataCenter => {
                names.push(branch);
            }
            WebTarget::Repository => {}
            WebTarget::Branch(name) => match self.kind {
                _ if name.is_empty() => return None,
                HostingKind::BitbucketDataCenter => {
                    names.push(branch);
                    query = format!("?at={}", strictly_encoded(&format!("refs/heads/{name}")));
                }
                HostingKind::AzureDevOps => {
                    query = format!("?version=GB{}", strictly_encoded(name));
                }
                _ => {
                    names.push(branch);
                    names.extend(name.split('/'));
                }
            },
            WebTarget::Commit(hash) => {
                if !hash.bytes().all(|byte| byte.is_ascii_hexdigit()) {
                    return None;
                }
                names.extend([commit, hash]);
            }
            WebTarget::PullRequest(id) => {
                number = id.to_string();
                names.extend([pull_request, &number]);
            }
            WebTarget::Issue(id) => {
                number = id.to_string();
                names.extend([issue?, &number]);
            }
        }
        let names: Option<Vec<_>> = (names.iter())
            .map(|name| is_name(name).then(|| segment(name)))
            .collect();
        Some(format!(
            "https://{host}/{}{query}",
            names?.join("/"),
            host = self.host
        ))
    }

    /// The ref of the repository that has the head of the pull request `number`, without its `refs/`. Its head is `branch`,
    /// with a `label` when it is in the same repository. `None` when it cannot be fetched from there: a fork's, on a code
    /// host that keeps no ref of its own for a pull request.
    pub fn checkout_ref(&self, number: i64, label: Option<&str>, branch: &str) -> Option<String> {
        match self.kind {
            HostingKind::GitHub => Some(format!("pull/{number}/head")),
            HostingKind::GitLab => Some(format!("merge-requests/{number}/head")),
            _ if label.is_none() || branch.is_empty() => None,
            _ => Some(format!("heads/{branch}")),
        }
    }
}

fn is_name(name: &&str) -> bool {
    !matches!(*name, "" | "." | "..")
}
