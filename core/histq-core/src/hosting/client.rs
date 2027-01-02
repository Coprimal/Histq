//! The client of one account on a code host: where it asks, and what its code host can do.

use serde::{Deserialize, Serialize};

use super::device::is_success;
use super::http::{self, Answer, ApiUrl, Authorization, Loaded, Plus, Request, load};
use super::models::{MergeMethod, User, read};
use super::{HostText, HostingError, HostingHost};
use crate::base::hosts::{self, HostingKind};

/// It holds no token: the host app gives one for each call.
#[derive(Debug)]
pub struct Client {
    pub(super) kind: HostingKind,
    /// In lowercase, with the port if it has one.
    pub(super) host: String,
    /// The folder of a GitLab or a Bitbucket Data Center that is not at the root of its host.
    pub(super) base_path: Vec<String>,
    api: ApiUrl,
}

impl Client {
    pub fn new(kind: HostingKind, host: &str, base_path: &[&str]) -> Result<Self, HostingError> {
        let invalid = || HostingError::InvalidHost(HostText::new(host, &[]));
        let host = hosts::validated_host(host).ok_or_else(invalid)?;
        let has_base_path = matches!(kind, HostingKind::GitLab | HostingKind::BitbucketDataCenter);
        let is_name = |name: &&str| {
            let is_kept = |byte: u8| byte.is_ascii_alphanumeric() || b"-_.~".contains(&byte);
            !name.is_empty() && name.bytes().all(is_kept)
        };
        let (origin, path) = match kind {
            HostingKind::GitHub if host == "github.com" => ("https://api.github.com".into(), ""),
            HostingKind::GitHub => (format!("https://{host}"), "api/v3"),
            HostingKind::GitLab => (format!("https://{host}"), "api/v4"),
            HostingKind::BitbucketCloud if host == "bitbucket.org" => {
                ("https://api.bitbucket.org".into(), "2.0")
            }
            HostingKind::BitbucketDataCenter => (format!("https://{host}"), "rest/api/latest"),
            HostingKind::AzureDevOps if host == hosts::AZURE_DEVOPS => {
                (format!("https://{host}"), "")
            }
            _ => return Err(invalid()),
        };
        if !base_path.iter().all(is_name) || !(has_base_path || base_path.is_empty()) {
            return Err(invalid());
        }
        let names = path.split('/').filter(|name| !name.is_empty());
        let names: Vec<_> = base_path.iter().copied().chain(names).collect();
        // Refuses `.` and `..`.
        let api = ApiUrl::parse(&origin).and_then(|url| url.join(&names, &[], Plus::Kept).ok());
        Ok(Self {
            kind,
            api: api.ok_or_else(invalid)?,
            host,
            base_path: base_path.iter().map(|&name| name.into()).collect(),
        })
    }

    pub fn facts(&self) -> Facts {
        use Capability::*;
        use MergeMethod::{Merge, Rebase, Squash};
        const ALL: &[MergeMethod] = &[Merge, Squash, Rebase];
        const DELETES_BRANCH: &[MergeOption] = &[MergeOption::DeleteSourceBranch];
        match self.kind {
            HostingKind::GitHub => Facts {
                capabilities: bits(&[
                    Labels,
                    Assignees,
                    Issues,
                    RequestChanges,
                    ResolveThreads,
                    Draft,
                    Reopen,
                    ReviewRequests,
                    EditComments,
                    DeleteComments,
                    Reactions,
                    NewInlineComments,
                    MultiLineInlineComments,
                    ItemReactions,
                    TimelineEvents,
                    UpdateBranch,
                    DeleteHeadBranch,
                    IssueExtras,
                    PullRequestExtras,
                    EditDescription,
                    PendingReviews,
                    Suggestions,
                    HideComments,
                    EditPendingComments,
                    RevertPullRequest,
                ]),
                merge_methods: ALL,
                merge_options: &[],
                reaction_kinds: &[
                    "+1", "-1", "laugh", "hooray", "confused", "heart", "rocket", "eyes",
                ],
                // An Enterprise server does not know the others.
                hide_reasons: if self.host == "github.com" {
                    &[
                        "ABUSE",
                        "DUPLICATE",
                        "LOW_QUALITY",
                        "OFF_TOPIC",
                        "OUTDATED",
                        "RESOLVED",
                        "SPAM",
                    ]
                } else {
                    &["DUPLICATE", "OFF_TOPIC", "OUTDATED", "RESOLVED"]
                },
            },
            HostingKind::GitLab => Facts {
                capabilities: bits(&[
                    Labels,
                    Assignees,
                    Issues,
                    RequestChanges,
                    ResolveThreads,
                    Draft,
                    Reopen,
                    ReviewRequests,
                    Unapprove,
                    GeneralReplies,
                    ResolveGeneralThreads,
                    EditComments,
                    DeleteComments,
                    Reactions,
                    NewInlineComments,
                    MultiLineInlineComments,
                    ItemReactions,
                    RebaseSourceBranch,
                    StartThreads,
                    TimelineEvents,
                    EditDescription,
                    PendingReviews,
                    Suggestions,
                    ApplySuggestions,
                    EditPendingComments,
                ]),
                merge_methods: &[Merge, Squash],
                merge_options: DELETES_BRANCH,
                reaction_kinds: &[
                    "thumbsup",
                    "thumbsdown",
                    "laughing",
                    "tada",
                    "confused",
                    "heart",
                    "rocket",
                    "eyes",
                ],
                hide_reasons: &[],
            },
            HostingKind::BitbucketCloud => Facts {
                capabilities: bits(&[
                    RequestChanges,
                    ResolveThreads,
                    Draft,
                    ReviewRequests,
                    Unapprove,
                    GeneralReplies,
                    ResolveGeneralThreads,
                    EditComments,
                    DeleteComments,
                    NewInlineComments,
                    MultiLineInlineComments,
                    TimelineEvents,
                    Tasks,
                    MergeChecks,
                    Reports,
                    EditDescription,
                ]),
                merge_methods: ALL,
                merge_options: DELETES_BRANCH,
                reaction_kinds: &[],
                hide_reasons: &[],
            },
            HostingKind::BitbucketDataCenter => Facts {
                // From version 8.18 on it has drafts too, which only an answer of the server tells.
                capabilities: bits(&[
                    RequestChanges,
                    ResolveThreads,
                    Reopen,
                    ReviewRequests,
                    GeneralReplies,
                    ResolveGeneralThreads,
                    EditComments,
                    DeleteComments,
                    NewInlineComments,
                    TimelineEvents,
                    Tasks,
                    MergeChecks,
                    EditDescription,
                ]),
                merge_methods: ALL,
                merge_options: DELETES_BRANCH,
                reaction_kinds: &[],
                hide_reasons: &[],
            },
            HostingKind::AzureDevOps => Facts {
                capabilities: bits(&[
                    Labels,
                    RequestChanges,
                    ResolveThreads,
                    Draft,
                    Reopen,
                    ReviewRequests,
                    Unapprove,
                    GeneralReplies,
                    ResolveGeneralThreads,
                    EditComments,
                    DeleteComments,
                    Reactions,
                    NewInlineComments,
                    MultiLineInlineComments,
                    TimelineEvents,
                    MergeChecks,
                    EditDescription,
                ]),
                merge_methods: ALL,
                merge_options: &[],
                reaction_kinds: &["+1"],
                hide_reasons: &[],
            },
        }
    }

    /// Runs `method`. `loaded` gets its requests, also when it fails.
    pub fn call(
        &self,
        host: &dyn HostingHost,
        loaded: &mut Vec<Loaded>,
        _options: &Options,
        method: &Method,
    ) -> Result<Reply, HostingError> {
        match (self.kind, method) {
            (HostingKind::GitHub, Method::CurrentUser {}) => {
                let answer = self.get(host, loaded, &["user"])?;
                read(&answer.body, "HostedUser").map(Reply::User)
            }
            // Until their clients move here.
            _ => Err(HostingError::refused("not in the core yet")),
        }
    }

    /// Asks GitHub.
    fn get(
        &self,
        host: &dyn HostingHost,
        loaded: &mut Vec<Loaded>,
        path: &[&str],
    ) -> Result<Answer, HostingError> {
        // Enterprise serves its web pages on the same origin, and GraphQL beside the folder of the API.
        let scope = match self.api.path() {
            "/" => self.api.clone(),
            _ => ApiUrl::parse(&format!("{}/api", self.api.origin())).unwrap_or(self.api.clone()),
        };
        let headers = vec![
            // With `body_html`, GitHub's own HTML.
            ("Accept", "application/vnd.github.full+json".into()),
            ("X-GitHub-Api-Version", "2022-11-28".into()),
            ("User-Agent", "Histq".into()),
        ];
        let token = host.token(None)?;
        let authorization = token.as_ref().map(Authorization::bearer).transpose()?;
        let url = self.api.join(path, &[], Plus::Kept)?;
        let request =
            Request::new(http::Method::Get, url, scope, headers).authorized(authorization);
        let answer = load(host, loaded, &request)?;
        if !is_success(&answer) {
            return Err(request.failure(&answer));
        }
        Ok(answer)
    }
}

/// The limits of a call, which the apps set.
#[derive(Debug, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Options {}

/// What `Client::call` can do. Each code host adds its own when its client moves here.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "snake_case", deny_unknown_fields)]
pub enum Method {
    CurrentUser {},
}

/// What a `Method` brings.
#[derive(Debug, PartialEq, Serialize)]
#[serde(untagged)]
pub enum Reply {
    User(User),
}

// MARK: - Facts

/// What the apps ask of a client without a request.
#[derive(Debug, Serialize)]
pub struct Facts {
    /// The bits of `HostingCapabilities`, which both apps number alike.
    pub capabilities: u64,
    pub merge_methods: &'static [MergeMethod],
    pub merge_options: &'static [MergeOption],
    /// As the code host names and sorts them.
    pub reaction_kinds: &'static [&'static str],
    /// Why a comment can be hidden.
    pub hide_reasons: &'static [&'static str],
}

fn bits(capabilities: &[Capability]) -> u64 {
    (capabilities.iter()).fold(0, |bits, &capability| bits | 1 << capability as u32)
}

/// In the order of the bits.
#[derive(Clone, Copy)]
enum Capability {
    Labels,
    Assignees,
    Issues,
    RequestChanges,
    ResolveThreads,
    Draft,
    Reopen,
    ReviewRequests,
    Unapprove,
    GeneralReplies,
    ResolveGeneralThreads,
    EditComments,
    DeleteComments,
    Reactions,
    NewInlineComments,
    MultiLineInlineComments,
    ItemReactions,
    RebaseSourceBranch,
    StartThreads,
    TimelineEvents,
    UpdateBranch,
    DeleteHeadBranch,
    IssueExtras,
    PullRequestExtras,
    Tasks,
    MergeChecks,
    Reports,
    EditDescription,
    PendingReviews,
    Suggestions,
    ApplySuggestions,
    HideComments,
    EditPendingComments,
    RevertPullRequest,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum MergeOption {
    DeleteSourceBranch,
}
