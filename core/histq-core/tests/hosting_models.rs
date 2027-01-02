//! What the clients of the code hosts answer with, and what they know without asking: the models, the facts of a client, and
//! the names in the URLs of remotes and web pages. `golden.json` is read by the suites of both apps too.

use std::collections::HashMap;
use std::fmt::Debug;
use std::sync::{Arc, Mutex};

use histq_core::base::hosts::HostingKind;
use histq_core::hosting::cache::RepositoryKey;
use histq_core::hosting::client::{Client, Method, Options, Reply};
use histq_core::hosting::http::{Answer, Hop};
use histq_core::hosting::models::*;
use histq_core::hosting::remote::{RemoteUrl, WebTarget};
use histq_core::hosting::{HostText, HostingError, HostingHost, Secret};
use histq_core::process::CancelToken;
use serde::de::DeserializeOwned;
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

// MARK: - The golden file

#[derive(Deserialize)]
struct Golden {
    /// By reader: the JSON of a value, what the Mac makes of it, and what Windows does when that is something else.
    decoders: HashMap<String, Vec<Vec<String>>>,
    /// What the core makes of the values that the apps read differently.
    core: HashMap<String, HashMap<String, String>>,
    /// Two of each: one with every field, and one with only those that every code host has.
    models: HashMap<String, [Value; 2]>,
    squash_options: Value,
}

fn golden() -> Golden {
    serde_json::from_str(include_str!("fixtures/hosting/golden.json")).unwrap()
}

/// In microseconds since 1970, counted here once more.
fn shown(time: Option<&Time>) -> String {
    let Some(time) = time else {
        return "none".into();
    };
    let text = time.as_str().strip_suffix('Z').unwrap();
    let (text, fraction) = text.split_once('.').unwrap_or((text, "0"));
    let parts: Vec<i64> = text
        .split(['-', 'T', ':'])
        .map(|part| part.parse().unwrap())
        .collect();
    let [year, month, day, hour, minute, second] = parts[..] else {
        panic!("{text}");
    };
    let is_leap = |year: i64| year % 4 == 0 && (year % 100 != 0 || year % 400 == 0);
    let february = if is_leap(year) { 29 } else { 28 };
    let months = [31, february, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
    let years = |last: i64| last * 365 + last / 4 - last / 100 + last / 400;
    let days =
        years(year - 1) - years(1969) + months[..month as usize - 1].iter().sum::<i64>() + day - 1;
    let seconds = ((days * 24 + hour) * 60 + minute) * 60 + second;
    let fraction: f64 = format!("0.{fraction}").parse().unwrap();
    format!("{}", seconds * 1_000_000 + (fraction * 1e6).round() as i64)
}

fn read_as<T: DeserializeOwned>(json: &str, shown: impl Fn(T) -> String) -> String {
    match read(json.as_bytes(), "HostedThing") {
        Ok(value) => shown(value),
        Err(error) => {
            let text = HostText::new("unexpected JSON for HostedThing", &[]);
            assert_eq!(error, HostingError::InvalidResponse(text));
            "refused".into()
        }
    }
}

fn reading(reader: &str, text: &str) -> String {
    #[derive(Deserialize)]
    struct Timestamp {
        at: Option<f64>,
    }
    match reader {
        "github_date" => read_as(&format!(r#"{{"date":{text}}}"#), |value: Signature| {
            shown(value.date.as_ref())
        }),
        "gitlab_date" => {
            let text: Option<String> = serde_json::from_str(text).unwrap();
            shown(text.and_then(|text| Time::parse(&text)).as_ref())
        }
        "milliseconds" => read_as(&format!(r#"{{"at":{text}}}"#), |value: Timestamp| {
            shown(value.at.and_then(Time::from_milliseconds).as_ref())
        }),
        "id" => read_as(&format!(r#"{{"login":"a","id":{text}}}"#), |value: User| {
            value.id.0.to_string()
        }),
        "count" => read_as(
            &format!(r#"{{"filename":"a","status":"b","deletions":0,"additions":{text}}}"#),
            |value: PullRequestFile| value.additions.0.to_string(),
        ),
        "flag" => read_as(
            &format!(
                r#"{{"id":1,"name":"a","full_name":"a","clone_url":"a","owner":{{"id":1,"login":"a"}},"private":{text}}}"#
            ),
            |value: CloneRepository| value.private.to_string(),
        ),
        "text" => read_as(&format!(r#"{{"name":{text}}}"#), |value: Label| {
            let scalars: Vec<_> = (value.name.chars())
                .map(|c| format!("{:x}", u32::from(c)))
                .collect();
            format!("text {}", scalars.join(" "))
        }),
        "list" => read_as(text, |value: Vec<Label>| {
            let names: Vec<_> = value.into_iter().map(|label| label.name).collect();
            format!("[{}]", names.join(","))
        }),
        _ => panic!("{reader}"),
    }
}

#[test]
fn dates_numbers_texts_and_lists_are_read_as_ruled() {
    let golden = golden();
    assert_eq!(golden.decoders.len(), 8);
    for (reader, rows) in &golden.decoders {
        assert!(!rows.is_empty());
        for row in rows {
            let expected = match &row[..] {
                [_, both] => both,
                [text, ..] => &golden.core[reader][text],
                [] => panic!("{reader}"),
            };
            assert_eq!(reading(reader, &row[0]), *expected, "{reader}: {}", row[0]);
        }
    }
}

#[test]
fn a_date_crosses_in_utc_with_the_digits_that_the_code_host_sent() {
    for (text, expected) in [
        ("2026-01-02T03:04:05Z", "2026-01-02T03:04:05Z"),
        ("2024-03-01T00:30:00.120+0100", "2024-02-29T23:30:00.120Z"),
        (
            "2026-12-31T23:30:00.123456789-01:00",
            "2027-01-01T00:30:00.123456789Z",
        ),
        (
            "2026-01-02T03:04:05.12345678912Z",
            "2026-01-02T03:04:05.123456789Z",
        ),
        ("0001-01-01T00:00:00Z", "0001-01-01T00:00:00Z"),
    ] {
        let time = Time::parse(text);
        assert_eq!(time.as_ref().map(Time::as_str), Some(expected));
    }
    for (milliseconds, expected) in [
        (1_767_323_045_000.0, "2026-01-02T03:04:05Z"),
        (1_767_323_045_120.0, "2026-01-02T03:04:05.12Z"),
        (-1.0, "1969-12-31T23:59:59.999Z"),
    ] {
        let time = Time::from_milliseconds(milliseconds);
        assert_eq!(time.as_ref().map(Time::as_str), Some(expected));
    }
    for milliseconds in [f64::NAN, f64::INFINITY, f64::NEG_INFINITY] {
        assert_eq!(Time::from_milliseconds(milliseconds), None);
    }
}

/// A name that the model has is refused twice, any other may repeat.
#[test]
fn a_name_twice_in_an_object() {
    for (json, expected) in [
        (r#"{"id":1,"login":"a","login":"b"}"#, "refused"),
        (r#"{"id":1,"login":"a","login":null}"#, "refused"),
        (
            r#"{"id":1,"login":"a","other":1,"other":{"id":2,"id":3}}"#,
            "a",
        ),
    ] {
        assert_eq!(read_as(json, |user: User| user.login), expected, "{json}");
        let label = format!(r#"{{"sha":"a","commit":{{"message":""}},"author":{json}}}"#);
        let nested = read_as(&label, |commit: Commit| commit.author.unwrap().login);
        assert_eq!(nested, expected, "{label}");
    }
}

fn is_whole(value: &Value) -> bool {
    match value {
        Value::Null => false,
        Value::Array(items) => !items.is_empty(),
        Value::Object(fields) => fields.values().all(is_whole),
        _ => true,
    }
}

/// Both models of `name`, as GitHub sends them. What is in `extra` is not read from there: a code host could have a field of
/// that name.
fn check<T>(name: &str, set_extra: impl Fn(&mut T))
where
    T: Clone + Debug + PartialEq + DeserializeOwned + Serialize,
{
    let models = &golden().models[name];
    for (at, model) in models.iter().enumerate() {
        let mut value: T = read(model.to_string().as_bytes(), name).unwrap();
        if at == 0 {
            let mut plain = model.clone();
            if let Some(fields) = plain.as_object_mut() {
                fields.remove("extra");
            }
            assert_eq!(read(plain.to_string().as_bytes(), name), Ok(value.clone()));
            set_extra(&mut value);
        }
        // Nested users have theirs too.
        let (mut sent, mut expected) = (serde_json::to_value(&value).unwrap(), model.clone());
        forget_reviewer_ids(&mut sent);
        forget_reviewer_ids(&mut expected);
        assert_eq!(sent, expected, "{name}");
    }
}

#[test]
fn what_a_code_host_calls_extra_is_not_read() {
    let user = br#"{"id":1,"login":"a","extra":{"reviewer_id":"x"}}"#;
    let user: User = read(user, "user").unwrap();
    assert_eq!(user.extra.reviewer_id, None);
    let info = br#"{"full_name":null,"default_branch":"","extra":{"merge_commit":true}}"#;
    let info: RepositoryInfo = read(info, "repository_info").unwrap();
    assert_eq!(info.extra.merge_commit, None);
}

/// `check` reads the users of a model from GitHub's names, which have none.
fn forget_reviewer_ids(value: &mut Value) {
    match value {
        Value::Array(items) => items.iter_mut().for_each(forget_reviewer_ids),
        Value::Object(fields) => {
            if fields.contains_key("login") {
                fields["extra"] = json!({"reviewer_id": null});
            }
            fields.values_mut().for_each(forget_reviewer_ids);
        }
        _ => {}
    }
}

/// Both models of `name`, for one that is only ever made here.
fn check_sent<T: Serialize>(name: &str, models: [T; 2]) {
    let sent = models.map(|model| serde_json::to_value(model).unwrap());
    assert_eq!(sent, golden().models[name], "{name}");
}

fn text(text: &str) -> Option<String> {
    Some(text.into())
}

fn user(id: i64) -> User {
    User {
        id: Whole(id),
        login: format!("user-{id}"),
        avatar_url: Some(format!("https://avatars.example.com/{id}")),
        html_url: Some(format!("https://git.example.com/user-{id}")),
        name: Some(format!("User {id}")),
        extra: UserExtra {
            reviewer_id: Some(format!("reviewer-{id}")),
        },
    }
}

fn time(day: u32) -> Option<Time> {
    Time::parse(&format!("2026-01-{day:02}T03:04:05Z"))
}

fn reaction(number: i32) -> Reaction {
    Reaction {
        kind: format!("kind-{number}"),
        count: Count(number),
        viewer_reacted: number % 2 == 1,
    }
}

fn set_extra_of_review_comment(comment: &mut ReviewComment) {
    comment.extra = ReviewCommentExtra {
        viewer_can_edit: true,
        viewer_can_delete: false,
        reactions: vec![reaction(1), reaction(2)],
        resolved_by: Some(user(2)),
        resolved_at: time(2),
        is_pending: true,
        viewer_can_react: Some(false),
        suggestions: vec![
            Suggestion {
                id: Whole(5),
                from_line: Some(Count(9)),
                to_line: Some(Count(11)),
                appliable: true,
                applied: false,
                from_content: text("old"),
                to_content: text("new"),
            },
            Suggestion {
                id: Whole(6),
                from_line: None,
                to_line: None,
                appliable: false,
                applied: true,
                from_content: None,
                to_content: None,
            },
        ],
        is_minimized: true,
        minimized_reason: text("OUTDATED"),
        viewer_can_minimize: false,
        viewer_can_unminimize: true,
    };
}

#[test]
fn the_models_of_github_are_read_and_sent_under_the_same_names() {
    let golden = golden();
    assert_eq!(golden.models.len(), 21);
    for (name, [whole, _]) in &golden.models {
        // Only these have a field that is empty in the first one.
        let has_gap = ["pull_request", "issue", "review_comment", "pending_review"];
        let is_listed = has_gap.contains(&&**name) || name.ends_with("extras");
        assert!(is_whole(whole) || is_listed, "{name}");
    }

    check::<User>("user", |user| {
        user.extra.reviewer_id = text("reviewer-1");
    });
    let [whole, _] = &golden.models["user"];
    assert_eq!(serde_json::to_value(user(1)).unwrap(), *whole);
    check::<RepositoryInfo>("repository_info", |info| {
        info.extra = RepositoryInfoExtra {
            merge_commit: Some(false),
            squash_option: Some(SquashOption::DefaultOn),
        };
    });
    let options = [
        SquashOption::Never,
        SquashOption::Always,
        SquashOption::DefaultOn,
        SquashOption::DefaultOff,
    ];
    assert_eq!(json!(options), golden.squash_options);
    check::<CloneRepository>("clone_repository", |_| {});
    check::<Label>("label", |_| {});
    check::<PullRequest>("pull_request", |pull| {
        pull.extra = PullRequestExtra {
            reactions: vec![reaction(3)],
            merge_details: Some(MergeDetails {
                status: text("mergeable"),
                commits_behind: Some(Count(2)),
                viewer_can_merge: Some(true),
                deletes_source_branch: Some(false),
                squash_on_merge: Some(true),
                merge_error: text("Error"),
                rebase_in_progress: true,
            }),
            milestone: Some(Milestone {
                title: "Milestone 1".into(),
                due_date: text("2026-03-04"),
            }),
            time_stats: Some(TimeStats {
                estimate: Count(3600),
                spent: Count(1800),
                human_estimate: text("1h"),
                human_spent: text("30m"),
            }),
            merged_by: Some(user(5)),
            merge_commit_sha: text("cccc3333"),
            viewer_can_push: Some(true),
            allowed_merge_methods: Some(vec![
                MergeMethod::Merge,
                MergeMethod::Squash,
                MergeMethod::Rebase,
                MergeMethod::FastForward,
                MergeMethod::SquashFastForward,
                MergeMethod::RebaseFastForward,
                MergeMethod::FastForwardIfPossible,
            ]),
            default_merge_method: Some(MergeMethod::SquashFastForward),
            closes_source_branch: Some(false),
            open_task_count: Some(Count(4)),
            viewer_can_edit_description: Some(true),
        };
    });
    check::<Issue>("issue", |issue| {
        issue.extra = IssueExtra {
            reactions: vec![reaction(1)],
            milestone: Some(Milestone {
                title: "Milestone 2".into(),
                due_date: None,
            }),
            time_stats: Some(TimeStats {
                spent: Count(60),
                ..TimeStats::default()
            }),
            viewer_can_edit_description: Some(false),
        };
    });
    check::<Comment>("comment", |comment| {
        comment.extra = CommentExtra {
            parent_id: Some(Whole(3000)),
            resolvable: Some(true),
            resolved: Some(false),
            viewer_can_edit: false,
            viewer_can_delete: true,
            reactions: vec![reaction(2)],
            resolved_by: Some(user(2)),
            resolved_at: time(3),
            thread_status: text("active"),
            is_minimized: true,
            minimized_reason: text("SPAM"),
            viewer_can_minimize: true,
            viewer_can_unminimize: false,
        };
    });
    check::<Review>("review", |review| {
        review.extra = ReviewExtra {
            vote: Some(Count(-5)),
            is_required: Some(true),
        };
    });
    check::<ReviewComment>("review_comment", set_extra_of_review_comment);
    check::<Commit>("commit", |_| {});
    check::<PullRequestFile>("pull_request_file", |_| {});
    check::<CheckRun>("check_run", |_| {});
}

#[test]
fn the_models_that_no_code_host_sends_are_sent_with_every_field() {
    check_sent(
        "approvals",
        [
            Approvals {
                required: Some(Count(2)),
                left: Some(Count(1)),
                approved_by: vec![user(1)],
                viewer_can_approve: Some(true),
                viewer_has_approved: Some(false),
            },
            Approvals::default(),
        ],
    );
    let event = |id: &str| TimelineEvent {
        id: id.into(),
        actor: None,
        created_at: None,
        text: String::new(),
        text_html: None,
        action: None,
        icon: None,
        detail_html: None,
    };
    check_sent(
        "timeline_event",
        [
            TimelineEvent {
                actor: Some(user(1)),
                created_at: time(1),
                text: "Text".into(),
                text_html: text("<p>Text</p>"),
                action: text("closed"),
                icon: text("icon"),
                detail_html: text("<p>Detail</p>"),
                ..event("event-1")
            },
            event("event-2"),
        ],
    );
    check_sent(
        "review_thread_state",
        [
            ReviewThreadState {
                id: "thread-1".into(),
                is_resolved: true,
                is_outdated: false,
                viewer_can_resolve: false,
                viewer_can_unresolve: true,
                root_comment_id: Some(Whole(4001)),
                status: text("fixed"),
            },
            ReviewThreadState {
                id: "thread-2".into(),
                is_resolved: false,
                is_outdated: true,
                viewer_can_resolve: true,
                viewer_can_unresolve: false,
                root_comment_id: None,
                status: None,
            },
        ],
    );
    let comment = &golden().models["review_comment"][0];
    let mut comment: ReviewComment = read(comment.to_string().as_bytes(), "").unwrap();
    comment.user = Some(user(1));
    set_extra_of_review_comment(&mut comment);
    check_sent(
        "pending_review",
        [
            PendingReview {
                host_key: text("review-1"),
                review_id: Some(Whole(8001)),
                pull_request_key: text("pull-1"),
                comments: vec![comment],
            },
            PendingReview::default(),
        ],
    );
    let field = |name: &str, value| IssueField {
        name: name.into(),
        value,
    };
    check_sent(
        "issue_extras",
        [
            IssueExtras {
                pin: Some(Pin {
                    comment_id: Whole(7001),
                    pinned_by: Some(user(1)),
                    pinned_at: time(1),
                }),
                kind: text("Bug"),
                fields: vec![field("Field 1", text("Value")), field("Field 2", None)],
                projects: Some(vec!["Project 1".into()]),
                project_count: Some(Count(1)),
                parent: Some(ParentIssue {
                    number: Count(3),
                    title: "Parent".into(),
                }),
                sub_issues: Count(4),
                sub_issues_completed: Count(2),
                blocked_by: Count(5),
                blocking: Count(6),
                viewer_can_update: Some(true),
            },
            IssueExtras {
                pin: None,
                kind: None,
                fields: Vec::new(),
                projects: None,
                project_count: None,
                parent: None,
                sub_issues: Count(0),
                sub_issues_completed: Count(0),
                blocked_by: Count(0),
                blocking: Count(0),
                viewer_can_update: None,
            },
        ],
    );
    let closing = |number, title: &str, is_open, url| ClosingIssue {
        number: Count(number),
        title: title.into(),
        is_open,
        repository: "team/app".into(),
        url,
    };
    check_sent(
        "pull_request_extras",
        [
            PullRequestExtras {
                projects: Some(vec!["Project 1".into()]),
                project_count: Some(Count(1)),
                closing_issues: Some(vec![
                    closing(3, "Issue", true, text("https://git.example.com/issues/3")),
                    closing(4, "Other", false, None),
                ]),
            },
            PullRequestExtras {
                projects: None,
                project_count: None,
                closing_issues: None,
            },
        ],
    );
    check_sent(
        "task",
        [
            Task {
                id: Whole(9001),
                body: "Task".into(),
                is_resolved: true,
                creator: Some(user(1)),
                created_at: time(1),
                comment_id: Some(Whole(3001)),
                resolved_at: time(2),
                resolved_by: Some(user(2)),
            },
            Task {
                id: Whole(9002),
                body: String::new(),
                is_resolved: false,
                creator: None,
                created_at: None,
                comment_id: None,
                resolved_at: None,
                resolved_by: None,
            },
        ],
    );
    check_sent(
        "report",
        [
            Report {
                id: "report-1".into(),
                title: "Coverage".into(),
                result: text("PASSED"),
                report_type: text("COVERAGE"),
                reporter: text("Reporter"),
                link: text("https://ci.example.com/report-1"),
            },
            Report {
                id: "report-2".into(),
                title: String::new(),
                result: None,
                report_type: None,
                reporter: None,
                link: None,
            },
        ],
    );
    check_sent(
        "merge_check",
        [
            MergeCheck {
                name: "Builds".into(),
                status: "FAILED".into(),
                required: true,
                blocking: false,
            },
            MergeCheck {
                name: String::new(),
                status: "PENDING".into(),
                required: false,
                blocking: true,
            },
        ],
    );
}

// MARK: - Clients

fn client(kind: HostingKind, host: &str, base_path: &[&str]) -> Client {
    Client::new(kind, host, base_path).unwrap()
}

#[test]
fn a_client_is_only_for_a_plain_host_and_folder() {
    use HostingKind::*;
    for (kind, host, base_path) in [
        (GitHub, "", &[][..]),
        (GitHub, "github.com/x", &[]),
        (GitHub, "user@github.com", &[]),
        (GitHub, "github.com:0", &[]),
        (GitHub, "ghe.example.com", &["x"]),
        (GitLab, "git.example.com", &[""]),
        (GitLab, "git.example.com", &["a", ".."]),
        (GitLab, "git.example.com", &["."]),
        (GitLab, "git.example.com", &["a/b"]),
        (GitLab, "git.example.com", &["a b"]),
        (GitLab, "git.example.com", &["a%2Fb"]),
        (GitLab, "git.example.com", &["é"]),
        (BitbucketCloud, "bitbucket.example.com", &[]),
        (BitbucketCloud, "bitbucket.org:8443", &[]),
        (BitbucketCloud, "bitbucket.org", &["x"]),
        (AzureDevOps, "azure.example.com", &[]),
    ] {
        let error = Client::new(kind, host, base_path).err();
        let expected = HostingError::InvalidHost(HostText::new(host, &[]));
        assert_eq!(error, Some(expected), "{kind:?} {host} {base_path:?}");
    }
    assert!(Client::new(GitLab, "GIT.example.com:8443", &["a.b", "c-d_~"]).is_ok());
}

/// The lists of both apps, in the order of the bits.
#[test]
fn the_facts_of_a_client_are_those_of_both_apps() {
    const NAMES: [&str; 34] = [
        "labels",
        "assignees",
        "issues",
        "requestChanges",
        "resolveThreads",
        "draft",
        "reopen",
        "reviewRequests",
        "unapprove",
        "generalReplies",
        "resolveGeneralThreads",
        "editComments",
        "deleteComments",
        "reactions",
        "newInlineComments",
        "multiLineInlineComments",
        "itemReactions",
        "rebaseSourceBranch",
        "startThreads",
        "timelineEvents",
        "updateBranch",
        "deleteHeadBranch",
        "issueExtras",
        "pullRequestExtras",
        "tasks",
        "mergeChecks",
        "reports",
        "editDescription",
        "pendingReviews",
        "suggestions",
        "applySuggestions",
        "hideComments",
        "editPendingComments",
        "revertPullRequest",
    ];
    let rows = [
        (
            client(HostingKind::GitHub, "github.com", &[]),
            "labels assignees issues requestChanges resolveThreads draft reopen reviewRequests editComments deleteComments \
             reactions newInlineComments multiLineInlineComments itemReactions timelineEvents updateBranch \
             deleteHeadBranch issueExtras pullRequestExtras editDescription pendingReviews suggestions hideComments \
             editPendingComments revertPullRequest",
            json!({
                "merge_methods": ["merge", "squash", "rebase"],
                "merge_options": [],
                "reaction_kinds": ["+1", "-1", "laugh", "hooray", "confused", "heart", "rocket", "eyes"],
                "hide_reasons": ["ABUSE", "DUPLICATE", "LOW_QUALITY", "OFF_TOPIC", "OUTDATED", "RESOLVED", "SPAM"],
            }),
        ),
        (
            client(HostingKind::GitLab, "gitlab.com", &[]),
            "labels assignees issues requestChanges resolveThreads draft reopen reviewRequests unapprove generalReplies \
             resolveGeneralThreads editComments deleteComments reactions newInlineComments multiLineInlineComments \
             itemReactions rebaseSourceBranch startThreads timelineEvents editDescription pendingReviews suggestions \
             applySuggestions editPendingComments",
            json!({
                "merge_methods": ["merge", "squash"],
                "merge_options": ["deleteSourceBranch"],
                "reaction_kinds": [
                    "thumbsup", "thumbsdown", "laughing", "tada", "confused", "heart", "rocket", "eyes"
                ],
                "hide_reasons": [],
            }),
        ),
        (
            client(HostingKind::BitbucketCloud, "bitbucket.org", &[]),
            "requestChanges resolveThreads draft reviewRequests unapprove generalReplies resolveGeneralThreads \
             editComments deleteComments newInlineComments multiLineInlineComments timelineEvents tasks mergeChecks \
             reports editDescription",
            json!({
                "merge_methods": ["merge", "squash", "rebase"],
                "merge_options": ["deleteSourceBranch"],
                "reaction_kinds": [],
                "hide_reasons": [],
            }),
        ),
        (
            client(HostingKind::BitbucketDataCenter, "bb.example.com", &[]),
            "requestChanges resolveThreads reopen reviewRequests generalReplies resolveGeneralThreads editComments \
             deleteComments newInlineComments timelineEvents tasks mergeChecks editDescription",
            json!({
                "merge_methods": ["merge", "squash", "rebase"],
                "merge_options": ["deleteSourceBranch"],
                "reaction_kinds": [],
                "hide_reasons": [],
            }),
        ),
        (
            client(HostingKind::AzureDevOps, "dev.azure.com", &[]),
            "labels requestChanges resolveThreads draft reopen reviewRequests unapprove generalReplies \
             resolveGeneralThreads editComments deleteComments reactions newInlineComments multiLineInlineComments \
             timelineEvents mergeChecks editDescription",
            json!({
                "merge_methods": ["merge", "squash", "rebase"],
                "merge_options": [],
                "reaction_kinds": ["+1"],
                "hide_reasons": [],
            }),
        ),
    ];
    for (client, capabilities, mut expected) in rows {
        let bits = capabilities.split_whitespace().map(|name| {
            let bit = NAMES.iter().position(|other| *other == name);
            1_u64 << bit.unwrap()
        });
        expected["capabilities"] = bits.sum::<u64>().into();
        let facts = serde_json::to_value(client.facts()).unwrap();
        assert_eq!(facts, expected, "{client:?}");
    }
    let enterprise = client(HostingKind::GitHub, "ghe.example.com", &[]).facts();
    let reasons = ["DUPLICATE", "OFF_TOPIC", "OUTDATED", "RESOLVED"];
    assert_eq!(enterprise.hide_reasons, reasons);
}

/// A host app with one answer.
struct Site {
    answer: Answer,
    token: Option<&'static str>,
    sent: Mutex<Vec<String>>,
    cancel: CancelToken,
}

impl HostingHost for Site {
    fn token(&self, rejected: Option<&Secret>) -> Result<Option<Secret>, HostingError> {
        assert!(rejected.is_none());
        Ok(self.token.map(Secret::new))
    }

    fn http(&self, hop: &Hop) -> Result<Answer, HostingError> {
        let headers = hop
            .headers
            .iter()
            .map(|(name, value)| format!("{name}: {value}"));
        let authorization = hop.authorization.map(|value| value.expose().to_owned());
        let request = format!("{} {}", hop.method.name(), hop.url.as_str());
        let lines: Vec<_> = [request]
            .into_iter()
            .chain(headers)
            .chain(authorization)
            .collect();
        self.sent.lock().unwrap().push(lines.join("\n"));
        Ok(self.answer.clone())
    }

    fn wait(&self, _: u64) -> Result<(), HostingError> {
        unreachable!()
    }

    fn start_load(&self, _: u64) -> Result<(), HostingError> {
        unreachable!()
    }

    fn cancel_token(&self) -> &CancelToken {
        &self.cancel
    }

    fn child(&self, _: CancelToken, _: u64) -> Arc<dyn HostingHost> {
        unreachable!()
    }

    fn drop_requests(&self, _: u64) {}
}

#[test]
fn a_call_asks_with_the_token_of_the_app_and_answers_with_a_model() {
    const TOKEN: &str = "histq-fake-token";
    let options: Options = serde_json::from_value(json!({})).unwrap();
    let method: Method = serde_json::from_value(json!({"current_user": {}})).unwrap();
    let call = |client: &Client, token, status, body: &str| {
        let site = Site {
            answer: Answer {
                status,
                body: body.into(),
                ..Answer::default()
            },
            token,
            sent: Mutex::default(),
            cancel: CancelToken::new(),
        };
        let mut loaded = Vec::new();
        let reply = client.call(&site, &mut loaded, &options, &method);
        let sent = site.sent.into_inner().unwrap();
        assert_eq!(loaded.len(), sent.len());
        (reply, sent)
    };
    let github = client(HostingKind::GitHub, "GitHub.com", &[]);
    let enterprise = client(HostingKind::GitHub, "ghe.example.com:8443", &[]);
    let model = golden().models["user"][0].to_string();
    for (client, token, url) in [
        (&github, Some(TOKEN), "https://api.github.com/user"),
        (&github, None, "https://api.github.com/user"),
        (
            &enterprise,
            Some(TOKEN),
            "https://ghe.example.com:8443/api/v3/user",
        ),
    ] {
        let (reply, sent) = call(client, token, 200, &model);
        let Ok(Reply::User(user)) = reply else {
            panic!("{url}");
        };
        assert_eq!(user.login, "user-1");
        let authorization = token.map_or(String::new(), |token| format!("\nBearer {token}"));
        let request = format!(
            "GET {url}\nAccept: application/vnd.github.full+json\nX-GitHub-Api-Version: 2022-11-28\nUser-Agent: Histq\
             {authorization}"
        );
        assert_eq!(sent, [request]);
    }

    let unexpected = HostText::new("unexpected JSON for HostedUser", &[]);
    let (reply, _) = call(&github, Some(TOKEN), 200, r#"{"login":"a"}"#);
    assert_eq!(reply, Err(HostingError::InvalidResponse(unexpected)));
    let (reply, _) = call(&github, Some(TOKEN), 401, "{}");
    assert_eq!(reply, Err(HostingError::Unauthorized));
    let (reply, _) = call(
        &github,
        Some(TOKEN),
        403,
        &format!(r#"{{"message":"{TOKEN}"}}"#),
    );
    let Err(HostingError::Forbidden(text)) = reply else {
        panic!("{reply:?}");
    };
    assert!(!text.as_str().contains(TOKEN));
    // Nothing is sent with a token that would break the header.
    let (reply, sent) = call(&github, Some("a\nb"), 200, &model);
    assert_eq!(reply, Err(HostingError::InvalidToken));
    assert!(sent.is_empty());
    // Until it moves here.
    let (reply, sent) = call(
        &client(HostingKind::GitLab, "gitlab.com", &[]),
        None,
        200,
        "",
    );
    assert!(reply.is_err() && sent.is_empty());

    for refused in [
        json!({"current_user": {"x": 1}}),
        json!({"other": {}}),
        json!({}),
    ] {
        assert!(serde_json::from_value::<Method>(refused).is_err());
    }
    assert!(serde_json::from_value::<Options>(json!({"x": 1})).is_err());
}

// MARK: - Remote URLs

/// Host, segments, whether there is a user alone, and whether there is a password.
type Parsed<'a> = Option<(&'a str, &'a [&'a str], bool, bool)>;

fn check_remote(url: &str, has_drives: bool, expected: Parsed) {
    let parsed = RemoteUrl::parse(url, has_drives);
    let expected = expected.map(|(host, segments, has_username, has_password)| RemoteUrl {
        host: host.into(),
        segments: segments.iter().map(|&segment| segment.into()).collect(),
        has_username,
        has_password,
    });
    assert_eq!(parsed, expected, "{url:?} {has_drives}");
}

/// The rows of `RemoteURLTests` of both apps, which agree but for a drive.
#[test]
fn a_remote_url_gives_its_host_and_its_decoded_names() {
    let rows: &[(&str, Parsed)] = &[
        (
            "git@ghe.example.com:Team/app.git",
            Some(("ghe.example.com", &["Team", "app"], true, false)),
        ),
        (
            "org-1@GHE.Example.com:/team/my.repo",
            Some(("ghe.example.com", &["team", "my.repo"], true, false)),
        ),
        (
            "https://github.com/octo/hello.git",
            Some(("github.com", &["octo", "hello"], false, false)),
        ),
        (
            "https://user@ghe.example.com:8443/team/app/",
            Some(("ghe.example.com:8443", &["team", "app"], true, false)),
        ),
        (
            "ssh://git@ghe.example.com:2222/team/app.git",
            Some(("ghe.example.com", &["team", "app"], true, false)),
        ),
        (
            "https://user:tok@github.com/o/r",
            Some(("github.com", &["o", "r"], false, true)),
        ),
        // The host is behind the last `@`, the one that ssh and curl reach.
        (
            "https://github.com@evil.example/o/r",
            Some(("evil.example", &["o", "r"], true, false)),
        ),
        (
            "https://gitlab.com/group/sub/proj.git",
            Some(("gitlab.com", &["group", "sub", "proj"], false, false)),
        ),
        (
            "https://bitbucket.example.com/scm/PROJ/repo.git",
            Some((
                "bitbucket.example.com",
                &["scm", "PROJ", "repo"],
                false,
                false,
            )),
        ),
        (
            "https://bitbucket.example.com/scm/~user/repo.git",
            Some((
                "bitbucket.example.com",
                &["scm", "~user", "repo"],
                false,
                false,
            )),
        ),
        (
            "https://org@dev.azure.com/org/project/_git/repo",
            Some((
                "dev.azure.com",
                &["org", "project", "_git", "repo"],
                true,
                false,
            )),
        ),
        (
            "git@ssh.dev.azure.com:v3/org/project/repo",
            Some((
                "ssh.dev.azure.com",
                &["v3", "org", "project", "repo"],
                true,
                false,
            )),
        ),
        (
            "https://dev.azure.com/org/My%20Project/_git/my%20repo",
            Some((
                "dev.azure.com",
                &["org", "My Project", "_git", "my repo"],
                false,
                false,
            )),
        ),
        // No test of the apps has these, and both read them so.
        (
            "GIT+SSH://host.example/a.GIT//",
            Some(("host.example", &["a"], false, false)),
        ),
        (
            "ssh+git://@host.example:x/a.git.git",
            Some(("host.example", &["a.git"], false, false)),
        ),
        (
            "host.example:2222/a",
            Some(("host.example", &["2222", "a"], false, false)),
        ),
        (
            "https://host.example/%C3%A9/%00",
            Some(("host.example", &["é", "\0"], false, false)),
        ),
        // A wildcard, a space, no host behind the `@`, a `-` in front.
        ("https://*.example.com/o/r", None),
        ("git@ho st:o/r", None),
        ("git@:o/r", None),
        ("https://u@/o/r", None),
        ("git@-oops:o/r", None),
        // Empty, `.` and `..`, an encoded `/`, and what does not decode.
        ("https://github.com//o/r", None),
        ("https://github.com/o//r", None),
        ("https://github.com/", None),
        ("https://github.com", None),
        ("https://github.com/.git", None),
        ("https://github.com/./r", None),
        ("https://github.com/o/..", None),
        ("https://github.com/o/%2E%2E", None),
        ("https://github.com/o/r%2Fx", None),
        ("https://github.com/o/r%", None),
        ("https://github.com/o/r%2", None),
        ("https://github.com/o/r%zz", None),
        ("https://github.com/o/r%FF", None),
        // Other transports and local paths.
        ("http://github.com/o/r", None),
        ("file:///tmp/o/r", None),
        ("/srv/repo:x", None),
        ("../repo", None),
        ("", None),
        // Only ASCII in front of the path.
        ("https://jürgen@github.com/o/r", None),
        ("jürgen@github.com:o/r", None),
        ("https://jürgen.example/o/r", None),
        (
            "https://j%C3%BCrgen@github.com/o/r",
            Some(("github.com", &["o", "r"], true, false)),
        ),
        // A mark would join the delimiter before it.
        ("git\u{301}@github.com:o/r", None),
        ("https://u\u{301}@github.com/o/r", None),
        ("https://evil.example\u{301}@github.com/o/r", None),
        ("ssh://git@github.com:22\u{301}/o/r", None),
        ("git@github.com\u{301}:o/r", None),
        // A letter that is an ASCII one in lowercase.
        ("https://git\u{212A}.example/o/r", None),
        ("http\u{17F}://github.com/o/r", None),
        (
            "https://evil.example/\u{301}@github.com/o/r",
            Some((
                "evil.example",
                &["\u{301}@github.com", "o", "r"],
                false,
                false,
            )),
        ),
    ];
    for (url, expected) in rows {
        check_remote(url, false, *expected);
        check_remote(url, true, *expected);
    }
    for (url, segments) in [
        ("C:/x", &["x"][..]),
        ("c:/Users/me/repo.git", &["Users", "me", "repo"]),
        (r"C:\x", &[r"\x"]),
        ("C:x", &["x"]),
    ] {
        check_remote(url, false, Some(("c", segments, false, false)));
        check_remote(url, true, None);
    }
    // Only a letter alone is a drive.
    check_remote("1:x", true, Some(("1", &["x"], false, false)));
    check_remote("u@c:x", true, Some(("c", &["x"], true, false)));
}

// MARK: - Web pages

fn page(client: &Client, host: &str, path: &[&str], target: &WebTarget) -> Option<String> {
    let repository = RepositoryKey {
        host: host.into(),
        path: path.iter().map(|&name| name.into()).collect(),
    };
    client.web_url(&repository, target)
}

#[test]
fn a_page_is_where_its_code_host_has_it() {
    use WebTarget::*;
    let branch = |name: &str| Branch(name.into());
    let commit = |hash: &str| Commit(hash.into());
    let targets = [
        Repository,
        branch("feat/x y#2"),
        commit("0123abCD"),
        PullRequest(12),
        Issue(7),
    ];
    let rows = [
        (
            client(HostingKind::GitHub, "github.com", &[]),
            ("GitHub.com", &["octo", "hello.world"][..]),
            "https://github.com/octo/hello.world",
            [
                "",
                "/tree/feat/x%20y%232",
                "/commit/0123abCD",
                "/pull/12",
                "/issues/7",
            ],
        ),
        (
            client(HostingKind::GitHub, "GHE.example.com:8443", &[]),
            ("ghe.example.com:8443", &["a", "b", "c d"]),
            "https://ghe.example.com:8443/a%2Fb/c%20d",
            [
                "",
                "/tree/feat/x%20y%232",
                "/commit/0123abCD",
                "/pull/12",
                "/issues/7",
            ],
        ),
        (
            client(HostingKind::GitLab, "git.example.com", &["gitlab", "x"]),
            ("git.example.com", &["group", "sub", "proj"]),
            "https://git.example.com/gitlab/x/group/sub/proj",
            [
                "",
                "/-/tree/feat/x%20y%232",
                "/-/commit/0123abCD",
                "/-/merge_requests/12",
                "/-/issues/7",
            ],
        ),
        (
            client(HostingKind::BitbucketCloud, "bitbucket.org", &[]),
            ("bitbucket.org", &["ws", "repo"]),
            "https://bitbucket.org/ws/repo",
            [
                "",
                "/src/feat/x%20y%232",
                "/commits/0123abCD",
                "/pull-requests/12",
                "none",
            ],
        ),
        (
            client(HostingKind::BitbucketDataCenter, "example.com", &["bb"]),
            ("example.com", &["PROJ", "repo"]),
            "https://example.com/bb/projects/PROJ/repos/repo",
            [
                "/browse",
                "/browse?at=refs%2Fheads%2Ffeat%2Fx%20y%232",
                "/commits/0123abCD",
                "/pull-requests/12",
                "none",
            ],
        ),
        (
            client(HostingKind::BitbucketDataCenter, "example.com", &[]),
            ("example.com", &["~jdoe", "repo"]),
            "https://example.com/users/jdoe/repos/repo",
            [
                "/browse",
                "/browse?at=refs%2Fheads%2Ffeat%2Fx%20y%232",
                "/commits/0123abCD",
                "/pull-requests/12",
                "none",
            ],
        ),
        (
            client(HostingKind::AzureDevOps, "dev.azure.com", &[]),
            ("dev.azure.com", &["org", "My Project", "repo"]),
            "https://dev.azure.com/org/My%20Project/_git/repo",
            [
                "",
                "?version=GBfeat%2Fx%20y%232",
                "/commit/0123abCD",
                "/pullrequest/12",
                "none",
            ],
        ),
    ];
    for (client, (host, path), base, pages) in &rows {
        for (target, expected) in targets.iter().zip(pages) {
            let expected = (*expected != "none").then(|| format!("{base}{expected}"));
            assert_eq!(
                page(client, host, path, target),
                expected,
                "{client:?} {target:?}"
            );
        }
        for bad in ["", "xyz", "abc/def", "../abc", "abc;x", "\u{FF10}\u{FF11}"] {
            assert_eq!(
                page(client, host, path, &commit(bad)),
                None,
                "{client:?} {bad}"
            );
        }
        assert_eq!(page(client, host, path, &branch("")), None, "{client:?}");
        // Another host, and every name that is none.
        assert_eq!(page(client, "evil.example", path, &Repository), None);
        for at in 0..path.len() {
            for bad in ["", ".", ".."] {
                let mut path = path.to_vec();
                path[at] = bad;
                assert_eq!(page(client, host, &path, &Repository), None, "{path:?}");
            }
        }
        assert_eq!(page(client, host, &path[1..2], &Repository), None);
        assert_eq!(page(client, host, &[], &Repository), None);
        // A branch that is part of the path must not lead out of it.
        let in_path = ["..", "../../evil", "a/../b", "a/./b", "a//b"];
        for bad in in_path.iter().filter(|_| !pages[1].contains('?')) {
            assert_eq!(page(client, host, path, &branch(bad)), None, "{bad}");
        }
    }
    for (client, (host, path), ..) in &rows[3..] {
        let longer = [path, &["x"][..]].concat();
        assert_eq!(page(client, host, &longer, &Repository), None);
    }
    let (data_center, (host, _), ..) = &rows[5];
    assert_eq!(page(data_center, host, &["~", "repo"], &Repository), None);
}

#[test]
fn a_pull_request_is_checked_out_from_the_ref_that_its_code_host_keeps() {
    for (kind, host, own, fork) in [
        (HostingKind::GitHub, "github.com", "pull/7/head", true),
        (
            HostingKind::GitLab,
            "gitlab.com",
            "merge-requests/7/head",
            true,
        ),
        (
            HostingKind::BitbucketCloud,
            "bitbucket.org",
            "heads/feat/x",
            false,
        ),
        (
            HostingKind::BitbucketDataCenter,
            "bb.example.com",
            "heads/feat/x",
            false,
        ),
        (
            HostingKind::AzureDevOps,
            "dev.azure.com",
            "heads/feat/x",
            false,
        ),
    ] {
        let client = client(kind, host, &[]);
        let checkout = client.checkout_ref(7, Some("octo:feat/x"), "feat/x");
        assert_eq!(checkout.as_deref(), Some(own));
        for (label, branch) in [(None, "feat/x"), (Some("octo:"), "")] {
            let checkout = client.checkout_ref(7, label, branch);
            assert_eq!(checkout.as_deref(), fork.then_some(own));
        }
    }
}
