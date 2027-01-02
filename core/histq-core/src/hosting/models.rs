//! What the clients of the code hosts answer with. GitHub's names are the names of all of them: an answer of GitHub is read
//! into these types as it is, and the other hosts are mapped to them. What GitHub's JSON does not have is in `extra`, which
//! is written for the apps and never read from a code host.

use std::fmt;

use serde::de::{DeserializeOwned, Error, Visitor};
use serde::{Deserialize, Deserializer, Serialize};

use super::HostingError;
use crate::ops::journal::Date;

/// The JSON of an answer. `name` is what both apps call the type (`HostedUser`, `Array<HostedLabel>`): an error shows it, and
/// nothing of the answer.
pub fn read<T: DeserializeOwned>(answer: &[u8], name: &str) -> Result<T, HostingError> {
    let json = answer.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(answer);
    serde_json::from_slice(json)
        .map_err(|_| HostingError::refused(&format!("unexpected JSON for {name}")))
}

// MARK: - Values

/// A whole number, an id above all. `1.0` and `1e2` are some too, below 2^53: a larger one could have lost its last digits.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize)]
pub struct Whole(pub i64);

impl<'de> Deserialize<'de> for Whole {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Number;

        impl Visitor<'_> for Number {
            type Value = Whole;

            fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
                f.write_str("a whole number")
            }

            fn visit_i64<E: Error>(self, number: i64) -> Result<Whole, E> {
                Ok(Whole(number))
            }

            fn visit_u64<E: Error>(self, number: u64) -> Result<Whole, E> {
                let number = i64::try_from(number);
                number.map(Whole).map_err(|_| E::custom("too large"))
            }

            fn visit_f64<E: Error>(self, number: f64) -> Result<Whole, E> {
                const EXACT: f64 = (1_i64 << 53) as f64;
                if number.fract() == 0.0 && number.abs() < EXACT {
                    return Ok(Whole(number as i64));
                }
                Err(E::custom("not a whole number"))
            }
        }

        deserializer.deserialize_any(Number)
    }
}

/// A number of things, or of a line: 32 bits in both apps.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize)]
pub struct Count(pub i32);

impl<'de> Deserialize<'de> for Count {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let Whole(number) = Whole::deserialize(deserializer)?;
        let number = i32::try_from(number);
        number.map(Self).map_err(|_| D::Error::custom("too large"))
    }
}

/// A date as the apps read it, each with its own parser: `2026-01-02T03:04:05Z`, with up to nine digits of a second when the
/// code host sent some.
#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
pub struct Time(String);

impl Time {
    /// `Z`, `+01:00` or `+0100` behind the time. `None` for a date that does not exist.
    pub fn parse(text: &str) -> Option<Self> {
        let (seconds, rest) = text.split_at_checked("2026-01-02T03:04:05".len())?;
        let (fraction, zone) = match rest.strip_prefix('.') {
            Some(rest) => {
                let end = rest.find(|c: char| !c.is_ascii_digit())?;
                let (digits, zone) = rest.split_at(end);
                (Some(digits).filter(|digits| !digits.is_empty())?, zone)
            }
            None => ("", rest),
        };
        let zone = match zone.split_at_checked(3) {
            Some((hours, minutes)) if minutes.len() == 2 => format!("{hours}:{minutes}"),
            _ => zone.to_owned(),
        };
        let date = Date::parse(&format!("{seconds}{zone}"))?;
        Some(Self::new(date, &fraction[..fraction.len().min(9)]))
    }

    /// Since 1970.
    pub fn from_milliseconds(milliseconds: f64) -> Option<Self> {
        if !milliseconds.is_finite() {
            return None;
        }
        // Apart, since a product in microseconds can have more digits than a double.
        let whole = milliseconds.floor();
        let microseconds = ((milliseconds - whole) * 1000.0).round() as i64;
        let microseconds = (whole as i64)
            .checked_mul(1000)?
            .checked_add(microseconds)?;
        let date = Date::from_seconds(microseconds.div_euclid(1_000_000))?;
        let fraction = format!("{:06}", microseconds.rem_euclid(1_000_000));
        Some(Self::new(date, fraction.trim_end_matches('0')))
    }

    fn new(date: Date, fraction: &str) -> Self {
        let mut text = date.to_string();
        if !fraction.is_empty() {
            text.pop();
            text += &format!(".{fraction}Z");
        }
        Self(text)
    }

    pub fn as_str(&self) -> &str {
        &self.0
    }
}

impl<'de> Deserialize<'de> for Time {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let text = String::deserialize(deserializer)?;
        Self::parse(&text).ok_or_else(|| D::Error::custom("not a date"))
    }
}

// MARK: - Accounts and repositories

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct User {
    pub id: Whole,
    pub login: String,
    pub avatar_url: Option<String>,
    pub html_url: Option<String>,
    /// Only the answers about a single user have it.
    pub name: Option<String>,
    #[serde(skip_deserializing)]
    pub extra: UserExtra,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct UserExtra {
    /// What a request for a review and an assignment name, where it is not the login.
    pub reviewer_id: Option<String>,
}

/// What a new pull request needs to know.
#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct RepositoryInfo {
    pub full_name: Option<String>,
    pub default_branch: String,
    #[serde(skip_deserializing)]
    pub extra: RepositoryInfoExtra,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct RepositoryInfoExtra {
    /// Whether a merge makes a merge commit.
    pub merge_commit: Option<bool>,
    pub squash_option: Option<SquashOption>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum SquashOption {
    Never,
    Always,
    DefaultOn,
    DefaultOff,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct CloneRepository {
    pub id: Whole,
    pub name: String,
    pub full_name: String,
    pub owner: User,
    pub clone_url: String,
    pub private: bool,
    pub fork: Option<bool>,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct Label {
    pub name: String,
    pub color: Option<String>,
    pub description: Option<String>,
}

// MARK: - Pull requests and issues

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct BranchRef {
    /// `owner:branch`. Without one it is a branch of a fork, or of one that is gone.
    pub label: Option<String>,
    #[serde(rename = "ref")]
    pub name: String,
    pub sha: String,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct PullRequest {
    pub id: Whole,
    pub number: Count,
    pub title: String,
    pub state: String,
    pub draft: Option<bool>,
    pub user: Option<User>,
    pub body: Option<String>,
    pub body_html: Option<String>,
    pub html_url: String,
    pub head: BranchRef,
    pub base: BranchRef,
    pub labels: Option<Vec<Label>>,
    pub assignees: Option<Vec<User>>,
    pub requested_reviewers: Option<Vec<User>>,
    pub created_at: Option<Time>,
    pub updated_at: Option<Time>,
    pub merged_at: Option<Time>,
    pub merged: Option<bool>,
    pub mergeable: Option<bool>,
    pub mergeable_state: Option<String>,
    pub commits: Option<Count>,
    pub additions: Option<Count>,
    pub deletions: Option<Count>,
    pub changed_files: Option<Count>,
    #[serde(skip_deserializing)]
    pub extra: PullRequestExtra,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct PullRequestExtra {
    pub reactions: Vec<Reaction>,
    pub merge_details: Option<MergeDetails>,
    pub milestone: Option<Milestone>,
    pub time_stats: Option<TimeStats>,
    pub merged_by: Option<User>,
    pub merge_commit_sha: Option<String>,
    pub viewer_can_push: Option<bool>,
    pub allowed_merge_methods: Option<Vec<MergeMethod>>,
    pub default_merge_method: Option<MergeMethod>,
    pub closes_source_branch: Option<bool>,
    pub open_task_count: Option<Count>,
    pub viewer_can_edit_description: Option<bool>,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum MergeMethod {
    Merge,
    Squash,
    Rebase,
    /// This and the next ones are Bitbucket's.
    FastForward,
    SquashFastForward,
    RebaseFastForward,
    FastForwardIfPossible,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct MergeDetails {
    pub status: Option<String>,
    pub commits_behind: Option<Count>,
    pub viewer_can_merge: Option<bool>,
    pub deletes_source_branch: Option<bool>,
    pub squash_on_merge: Option<bool>,
    pub merge_error: Option<String>,
    pub rebase_in_progress: bool,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Milestone {
    pub title: String,
    /// `2026-01-02`.
    pub due_date: Option<String>,
}

/// In seconds.
#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct TimeStats {
    pub estimate: Count,
    pub spent: Count,
    pub human_estimate: Option<String>,
    pub human_spent: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Reaction {
    pub kind: String,
    pub count: Count,
    pub viewer_reacted: bool,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct Issue {
    pub id: Whole,
    pub number: Count,
    pub title: String,
    pub state: String,
    pub user: Option<User>,
    pub body: Option<String>,
    pub body_html: Option<String>,
    pub html_url: String,
    pub labels: Option<Vec<Label>>,
    pub assignees: Option<Vec<User>>,
    pub comments: Option<Count>,
    pub created_at: Option<Time>,
    pub updated_at: Option<Time>,
    pub closed_at: Option<Time>,
    /// Only a pull request has one: GitHub lists those as issues too.
    pub pull_request: Option<PullRequestLink>,
    pub draft: Option<bool>,
    #[serde(skip_deserializing)]
    pub extra: IssueExtra,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct PullRequestLink {
    pub url: Option<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct IssueExtra {
    pub reactions: Vec<Reaction>,
    pub milestone: Option<Milestone>,
    pub time_stats: Option<TimeStats>,
    pub viewer_can_edit_description: Option<bool>,
}

// MARK: - Comments and reviews

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct Comment {
    pub id: Whole,
    pub user: Option<User>,
    pub body: Option<String>,
    pub body_html: Option<String>,
    pub html_url: Option<String>,
    pub created_at: Option<Time>,
    pub updated_at: Option<Time>,
    /// The `HostKey` of the apps.
    pub node_id: Option<String>,
    pub author_association: Option<String>,
    #[serde(skip_deserializing)]
    pub extra: CommentExtra,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct CommentExtra {
    pub parent_id: Option<Whole>,
    pub resolvable: Option<bool>,
    pub resolved: Option<bool>,
    pub viewer_can_edit: bool,
    pub viewer_can_delete: bool,
    pub reactions: Vec<Reaction>,
    pub resolved_by: Option<User>,
    pub resolved_at: Option<Time>,
    pub thread_status: Option<String>,
    pub is_minimized: bool,
    pub minimized_reason: Option<String>,
    pub viewer_can_minimize: bool,
    pub viewer_can_unminimize: bool,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct Review {
    pub id: Whole,
    pub user: Option<User>,
    pub state: String,
    pub body: Option<String>,
    pub body_html: Option<String>,
    pub html_url: Option<String>,
    pub submitted_at: Option<Time>,
    pub author_association: Option<String>,
    #[serde(skip_deserializing)]
    pub extra: ReviewExtra,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct ReviewExtra {
    pub vote: Option<Count>,
    pub is_required: Option<bool>,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct ReviewComment {
    pub id: Whole,
    pub pull_request_review_id: Option<Whole>,
    pub in_reply_to_id: Option<Whole>,
    pub path: String,
    pub line: Option<Count>,
    pub original_line: Option<Count>,
    pub start_line: Option<Count>,
    pub original_start_line: Option<Count>,
    pub side: Option<String>,
    pub diff_hunk: Option<String>,
    pub body: Option<String>,
    pub body_html: Option<String>,
    pub user: Option<User>,
    pub created_at: Option<Time>,
    pub html_url: Option<String>,
    /// The `HostKey` of the apps.
    pub node_id: Option<String>,
    pub author_association: Option<String>,
    #[serde(skip_deserializing)]
    pub extra: ReviewCommentExtra,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct ReviewCommentExtra {
    pub viewer_can_edit: bool,
    pub viewer_can_delete: bool,
    pub reactions: Vec<Reaction>,
    pub resolved_by: Option<User>,
    pub resolved_at: Option<Time>,
    pub is_pending: bool,
    pub viewer_can_react: Option<bool>,
    pub suggestions: Vec<Suggestion>,
    pub is_minimized: bool,
    pub minimized_reason: Option<String>,
    pub viewer_can_minimize: bool,
    pub viewer_can_unminimize: bool,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Suggestion {
    pub id: Whole,
    pub from_line: Option<Count>,
    pub to_line: Option<Count>,
    pub appliable: bool,
    pub applied: bool,
    pub from_content: Option<String>,
    pub to_content: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct ReviewThreadState {
    pub id: String,
    pub is_resolved: bool,
    pub is_outdated: bool,
    pub viewer_can_resolve: bool,
    pub viewer_can_unresolve: bool,
    pub root_comment_id: Option<Whole>,
    pub status: Option<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct PendingReview {
    pub host_key: Option<String>,
    pub review_id: Option<Whole>,
    pub pull_request_key: Option<String>,
    pub comments: Vec<ReviewComment>,
}

// MARK: - Commits, files and checks

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct Commit {
    pub sha: String,
    pub html_url: Option<String>,
    pub commit: CommitDetails,
    pub author: Option<User>,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct CommitDetails {
    pub message: String,
    pub author: Option<Signature>,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct Signature {
    pub name: Option<String>,
    pub email: Option<String>,
    pub date: Option<Time>,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct PullRequestFile {
    pub filename: String,
    pub status: String,
    pub additions: Count,
    pub deletions: Count,
    pub patch: Option<String>,
    pub previous_filename: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Deserialize, Serialize)]
pub struct CheckRun {
    pub id: Whole,
    pub name: String,
    pub status: String,
    pub conclusion: Option<String>,
    pub html_url: Option<String>,
    pub started_at: Option<Time>,
    pub completed_at: Option<Time>,
}

// MARK: - Boxes beside a pull request or an issue

#[derive(Clone, Debug, Default, PartialEq, Serialize)]
pub struct Approvals {
    pub required: Option<Count>,
    pub left: Option<Count>,
    pub approved_by: Vec<User>,
    pub viewer_can_approve: Option<bool>,
    pub viewer_has_approved: Option<bool>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct TimelineEvent {
    pub id: String,
    pub actor: Option<User>,
    pub created_at: Option<Time>,
    pub text: String,
    pub text_html: Option<String>,
    pub action: Option<String>,
    pub icon: Option<String>,
    pub detail_html: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct IssueExtras {
    pub pin: Option<Pin>,
    #[serde(rename = "type")]
    pub kind: Option<String>,
    pub fields: Vec<IssueField>,
    /// `None` when the token may not read them.
    pub projects: Option<Vec<String>>,
    pub project_count: Option<Count>,
    pub parent: Option<ParentIssue>,
    pub sub_issues: Count,
    pub sub_issues_completed: Count,
    pub blocked_by: Count,
    pub blocking: Count,
    pub viewer_can_update: Option<bool>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Pin {
    pub comment_id: Whole,
    pub pinned_by: Option<User>,
    pub pinned_at: Option<Time>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct IssueField {
    pub name: String,
    pub value: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct ParentIssue {
    pub number: Count,
    pub title: String,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct PullRequestExtras {
    /// `None` when the token may not read them.
    pub projects: Option<Vec<String>>,
    pub project_count: Option<Count>,
    pub closing_issues: Option<Vec<ClosingIssue>>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct ClosingIssue {
    pub number: Count,
    pub title: String,
    pub is_open: bool,
    pub repository: String,
    pub url: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Task {
    pub id: Whole,
    pub body: String,
    pub is_resolved: bool,
    pub creator: Option<User>,
    pub created_at: Option<Time>,
    pub comment_id: Option<Whole>,
    pub resolved_at: Option<Time>,
    pub resolved_by: Option<User>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct Report {
    pub id: String,
    pub title: String,
    pub result: Option<String>,
    pub report_type: Option<String>,
    pub reporter: Option<String>,
    pub link: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
pub struct MergeCheck {
    pub name: String,
    pub status: String,
    pub required: bool,
    pub blocking: bool,
}
