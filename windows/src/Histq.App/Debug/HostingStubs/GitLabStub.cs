#if HISTQ_QA
// QA builds `-HistqGitHubStub YES -HistqHostingStubKind gitlab`: GitHubStub's data in GitLab's REST v4 shapes, for
// GitLabClient, answered by GitHubStubHandler on gitlab.com (the only host it serves under that kind): user `stub`, open
// merge request !1 "Add feature" (`feature` into `main` of the same project, 2 commits, 1 changed file, approved by
// `reviewer`, a head pipeline and 1 commit status) with `reviewer`'s general thread and `stub`'s reply (resolvable,
// open), two diff discussions on `feature.txt` (A on lines 4-6 with `stub`'s reply, unresolved; B on line 10,
// resolved), then `stub`'s comment and a system note, its `detailed_merge_status` as `-HistqPRMergeable
// true|false|null` says (`mergeable`, `conflict`, `checking`), open issue #2 assigned to `stub` with `reviewer`'s
// thread and `stub`'s reply, then `stub`'s note, the project's labels and users. The GraphQL `NoteStates` read gives
// each note's rights (`stub` may edit and delete only its own) and awards (one by `stub`), and !1's and issue #2's own
// global ids and awards (seeded only with `-HistqStubPageSeed YES`; `stub`'s adds and removes kept). A reply to a
// general thread or comment (!1's and issue #2's) and a resolve of a general thread (REST on !1, GraphQL
// `discussionToggleResolve` on issue #2) are kept in memory, so the next load shows them; so are a new diff thread, a
// new general thread ("Start thread"), the draft notes and edits and deletes of notes. The other writes answer as
// GitLab does and change nothing: a note, a reply to A or B, resolve/unresolve of A or B, approve, unapprove, a change
// request (GraphQL), a merge (409 unless pinned to the head), close/reopen, and a create that always makes !3. A rebase
// of !1 answers 202 and then reads as running for one read of !1 and done after it (with a `merge_error` under
// `-HistqStubFailWrites YES`, which lets the rebase itself through). With `-HistqStubPageSeed YES` !1 has the merge
// box's fields (2 commits behind, `stub` may merge, the source branch deleted, no squash), its approvals say approval is
// optional and the project merges with a merge commit, squash off by default; `-HistqPRMergeable blocked` then makes it
// need 2 approvals (1 left), `detailed_merge_status` `not_approved`. Anything else is 404.
//
// Differences from the Mac stub:
// - Windows-only routes (the Mac stub has none on gitlab.com outside /api): GitLab's device flow (DeviceFlow.swift 136,
//   147 at 76522de), `POST /oauth/authorize_device` (a fake device code, user code `STUB-<n>`, verification URI
//   https://gitlab.com/oauth/device without the code in it and no `verification_uri_complete`, interval 1 s) and
//   `POST /oauth/token` (`authorization_pending` in a 400 on a code's first poll, as GitLab answers it, then
//   GitHubStub.Token with no refresh token, so no `#oauth` record is written; a refresh grant gets `invalid_grant`), so
//   `-HistqSignInRun gitlab` drives Add Account › GitLab on the stub. `GET /api/v4/user` is the Mac's route.
// - The Mac's GitLabStub shares GitHubStub's session; here the handler (GitHubStubHandler) is shared and answers only
//   gitlab.com under this kind, refusing (and counting) any other host.
// - JSONSerialization's request reads are System.Text.Json reads (GitHubStub's helpers); a key present with a JSON
//   null counts as present where the Mac tests `json[key] == nil` (Swift reads NSNull as present too).
//
// Ported from GitHubStub.swift (GitLabStub, 1158-2102) at 76522de.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Histq.Core;

namespace Histq.App;

internal static class GitLabStub
{
    internal static readonly HostedRepository Repository = new("gitlab.com", "stub", "stub");

    /// <summary>The device flow's verification page (Windows-only route), without a code in it.</summary>
    internal const string VerificationUri = "https://gitlab.com/oauth/device";

    private const string Project = "/api/v4/projects/stub%2Fstub";
    private const string Mr1 = Project + "/merge_requests/1";
    private const string Mr3 = Project + "/merge_requests/3";
    private const string Issue2 = Project + "/issues/2";

    private static readonly LaunchFlags Flags = new([.. Environment.GetCommandLineArgs().Skip(1)]);

    private static readonly object Gate = new();
    private static readonly Writes Written = new();
    private static readonly Dictionary<string, int> DevicePolls = new(StringComparer.Ordinal);

    /// <summary>The tab's stub client: GitLabClient on gitlab.com with the stub's fake token, through HostingHttp.Client
    /// (the stub's handler once installed).</summary>
    internal static GitLabClient Client() =>
        new((_, _) => Task.FromResult(GitHubStub.Token), Repository.Host);

    private static string B(bool value) => value ? "true" : "false";

    private static string N(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static readonly (int Status, string Body) NotFound = (404, """{"message": "404 Not Found"}""");

    /// <summary>GitLab's own rebase of !1 (<c>PUT .../rebase</c>): let through <c>-HistqStubFailWrites YES</c>, which
    /// fails it later through <c>merge_error</c>, as GitLab reports a rebase that failed.</summary>
    internal static bool IsRebase(string method, Uri url) =>
        method == "PUT" && url.Host == Repository.Host && url.AbsolutePath == Mr1 + "/rebase";

    /// <summary>A Windows-only OAuth route of the stub (the sign-in's device flow): never failed by
    /// <c>-HistqStubFailWrites</c>.</summary>
    internal static bool IsOAuth(Uri url) =>
        url.Host == Repository.Host && url.AbsolutePath.StartsWith("/oauth/", StringComparison.Ordinal);

    /// <summary>The status and JSON body for a request to gitlab.com (<paramref name="body"/>: the request's).</summary>
    internal static (int Status, string Body) Reply(string method, Uri url, byte[]? body)
    {
        if (url.Host != Repository.Host)
            return NotFound;
        if (IsOAuth(url))
            return OAuthReply(method, url, body);
        string query = url.Query.TrimStart('?');
        JsonObject json = GitHubStub.Object(body) ?? [];
        string path = url.AbsolutePath;
        string? graphQuery = GitHubStub.Str(json, "query");
        switch (method)
        {
            case "PUT" when path == Mr1 + "/rebase":
                lock (Gate)
                    Written.RebaseReads = 1;
                return (202, """{"rebase_in_progress": true}""");
            case "PUT" when path == Mr1 + "/merge":
                if (GitHubStub.Str(json, "sha") != GitHubStub.HeadSha)
                    return (409, """{"message": "SHA does not match HEAD of source branch"}""");
                return (200, MergeRequest(1, full: true));
            case "POST" when path == Mr1 + "/approve":
                if (json.ContainsKey("sha") && GitHubStub.Str(json, "sha") != GitHubStub.HeadSha)
                    return (409, """{"message": "SHA does not match HEAD of source branch"}""");
                return (201, $$"""{"approved": true, "approved_by": [{{Approver(Reviewer)}}, {{Approver(User)}}]}""");
            case "POST" when path == Mr1 + "/unapprove":
                return (201, $$"""{"approved": true, "approved_by": [{{Approver(Reviewer)}}]}""");
            case "POST" when path == "/api/graphql":
                if (graphQuery?.Contains("NoteStates", StringComparison.Ordinal) == true)
                    return NoteStates(json);
                if (graphQuery?.Contains("discussionToggleResolve", StringComparison.Ordinal) == true)
                    return ToggleResolve(json);
                // Neither name contains the other.
                if (graphQuery is not null && (graphQuery.Contains("awardEmojiAdd", StringComparison.Ordinal)
                    || graphQuery.Contains("awardEmojiRemove", StringComparison.Ordinal)))
                {
                    return SetAward(json, added: graphQuery.Contains("awardEmojiAdd", StringComparison.Ordinal));
                }

                if (graphQuery?.Contains("mergeRequestRequestChanges", StringComparison.Ordinal) != true)
                    return NotFound;
                return (200, """{"data": {"mergeRequestRequestChanges": {"errors": [], "mergeRequest": {"iid": "1"}}}}""");
            case "POST" when path == Mr1 + "/notes":
                return (201, Note(803, User, "Thanks.", "17:00"));
            case "POST" when path == Mr1 + "/discussions":
                return !json.ContainsKey("position") ? NewThread(json, Mr1) : NewDiffDiscussion(json);
            case "POST" when path == Issue2 + "/discussions":
                return NewThread(json, Issue2);
            // A `description` (the description's edit) is kept for the next load.
            case "PUT" when path == Mr1:
                if (GitHubStub.Str(json, "description") is { } text)
                    GitHubStub.EditDescription("pr1", text);
                return (200, MergeRequest(1, full: true));
            case "POST" when path == Issue2 + "/notes":
                return (201, Note(804, User, "Thanks.", "17:00"));
            case "PUT" when path == Issue2:
                if (GitHubStub.Str(json, "description") is { } issueText)
                    GitHubStub.EditDescription("issue2", issueText);
                return (200, Issue);
            // A create always makes !3, whatever the form sent; its follow-ups (reviewers, labels, assignees) succeed.
            case "POST" when path == Project + "/merge_requests":
                return (201, MergeRequest(3, full: true));
            case "PUT" when path == Mr3:
                return (200, MergeRequest(3, full: true));
            case "POST" when path.StartsWith(Mr1 + "/discussions/", StringComparison.Ordinal)
                && path.EndsWith("/notes", StringComparison.Ordinal):
            {
                string id = path.Split('/')[^2];
                if (MrGeneral.Contains(id))
                    return ReplyToGeneral(id, json);
                if (id != ThreadA && id != ThreadB)
                    return NotFound;
                return (201, DiffNote(814, User, "Thanks, done.", onList: id == ThreadA, resolved: id == ThreadB, "17:00"));
            }

            case "POST" when path.StartsWith(Issue2 + "/discussions/", StringComparison.Ordinal)
                && path.EndsWith("/notes", StringComparison.Ordinal):
            {
                string id = path.Split('/')[^2];
                return IssueGeneral.Contains(id) ? ReplyToGeneral(id, json) : NotFound;
            }

            case "PUT" or "DELETE" when path.StartsWith(Mr1 + "/notes/", StringComparison.Ordinal)
                || path.StartsWith(Issue2 + "/notes/", StringComparison.Ordinal):
            {
                List<SeedDiscussion> discussions = path.StartsWith(Mr1, StringComparison.Ordinal) ? MrDiscussions() : IssueDiscussions();
                int id = int.TryParse(path.Split('/')[^1], NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
                return EditOrDelete(method, id, json, discussions);
            }

            case "PUT" when path.StartsWith(Mr1 + "/discussions/", StringComparison.Ordinal):
            {
                string id = path[(Mr1 + "/discussions/").Length..];
                bool resolved = query.Contains("resolved=true", StringComparison.Ordinal);
                if (id == GeneralThread)
                {
                    lock (Gate)
                        Written.Resolved[id] = resolved;
                    return (200, MrDiscussions()[0].Json);
                }

                if (id != ThreadA && id != ThreadB)
                    return NotFound;
                return (200, Discussion(id, resolved).Json);
            }

            case var _ when path.StartsWith(Mr1 + "/draft_notes", StringComparison.Ordinal):
                return DraftNotes(method, path[(Mr1 + "/draft_notes").Length..], json);
            // The seeded suggestion in a batch (`ids: [77]`), as its own apply.
            case "PUT" when path == "/api/v4/suggestions/batch_apply" && GitHubStub.SeedsPage:
                if (json["ids"] is not JsonArray ids || ids.Count != 1 || ids[0] is not JsonValue only
                    || !only.TryGetValue(out int first) || first != 77)
                {
                    return (400, """{"message": "A suggestion is not applicable."}""");
                }

                return ApplySuggestion()
                    ? (200, """[{"id": 77, "from_line": 1, "to_line": 1, "appliable": false, "applied": true}]""")
                    : (400, """{"message": "A suggestion is not applicable."}""");
            // The seeded suggestion (`-HistqStubPageSeed YES`), applied once: GitLab answers an applied one with 400.
            case "PUT" when path == "/api/v4/suggestions/77/apply" && GitHubStub.SeedsPage:
                return ApplySuggestion()
                    ? (200, """{"id": 77, "from_line": 1, "to_line": 1, "appliable": false, "applied": true}""")
                    : (400, """{"message": "A suggestion is not applicable."}""");
            case "GET":
                break;
            default:
                return NotFound;
        }

        switch (path)
        {
            case "/api/v4/user":
                return (200, User);
            case Project:
            {
                string rules = GitHubStub.SeedsPage ? """, "merge_method": "merge", "squash_option": "default_off" """ : "";
                return (200, $$"""
                    {"id": 3001, "name": "stub", "path_with_namespace": "stub/stub", "default_branch": "main",
                     "visibility": "private", "http_url_to_repo": "https://gitlab.com/stub/stub.git"{{rules}}}
                    """);
            }

            case Project + "/labels":
                return (200, $"[{Labels}]");
            case Project + "/users":
                return (200, $"[{User}, {Reviewer}]");
            // The badges' roles (`-HistqStubPageSeed YES` only): `stub` owns the project, `reviewer` is a developer.
            case Project + "/members/all":
                return (200, !GitHubStub.SeedsPage ? "[]"
                    : """[{"id": 1001, "username": "stub", "access_level": 50}, {"id": 1002, "username": "reviewer", "access_level": 30}]""");
            // The open list and My MRs (`author_id`) have !1; no merge request asks `stub` for a review.
            case Project + "/merge_requests":
            {
                bool open = query.Contains("state=opened", StringComparison.Ordinal)
                    && !query.Contains("reviewer_id=", StringComparison.Ordinal);
                return (200, open ? $"[{MergeRequest(1, full: false)}]" : "[]");
            }

            case Mr1:
                return (200, MergeRequest(1, full: true));
            case Mr1 + "/notes":
                return (200, $"[{Note(801, Reviewer, "Nice work.", "14:00")}, {SystemNote}]");
            case Mr1 + "/discussions":
                return (200, "[" + string.Join(", ", MrDiscussions().Select(each => each.Json)) + "]");
            case Mr1 + "/approvals":
                return (200, $$"""{"approved": true, "approved_by": [{{Approver(Reviewer)}}]{{ApprovalRules}}}""");
            case Mr1 + "/reviewers":
                return (200, $$"""[{"user": {{Reviewer}}, "state": "approved", "created_at": "2026-11-10T09:00:00Z"}]""");
            // GitLab lists a merge request's commits newest first.
            case Mr1 + "/commits":
                return (200, $"[{Commit(GitHubStub.HeadSha, "Finish the feature", "2026-11-12T16:20:00Z")}, "
                    + $"{Commit("3333333333333333333333333333333333333333", "Start the feature", "2026-11-10T08:50:00Z")}]");
            case Mr1 + "/diffs":
                return (200, GitHubStub.Appending([.. GitHubStub.GeneratedFiles(1).Select(GeneratedDiff)], Diffs));
            case Mr1 + "/resource_state_events" or Mr1 + "/resource_label_events" or Mr1 + "/resource_milestone_events":
                return (200, GitHubStub.SeedsPage ? ResourceEvents(path) : "[]");
            case Issue2 + "/resource_label_events" when GitHubStub.SeedsPage:
                return (200, IssueLabelEvents);
            // Another item's resource events are none, as GitLab answers an item without any.
            case var _ when path.EndsWith("/resource_state_events", StringComparison.Ordinal)
                || path.EndsWith("/resource_label_events", StringComparison.Ordinal)
                || path.EndsWith("/resource_milestone_events", StringComparison.Ordinal):
                return (200, "[]");
            case Mr3:
                return (200, MergeRequest(3, full: true));
            case Mr3 + "/notes" or Mr3 + "/discussions" or Mr3 + "/diffs" or Mr3 + "/reviewers":
                return (200, "[]");
            case Mr3 + "/approvals":
                return (200, """{"approved": false, "approved_by": []}""");
            case Mr3 + "/commits":
                return (200, $"[{Commit(CreatedSha, "Polish feature (pushed)", "2026-11-12T17:00:00Z")}]");
            case Project + "/repository/commits/" + GitHubStub.HeadSha + "/statuses":
                return (200, """
                    [{"id": 901, "name": "build", "status": "success", "allow_failure": false,
                      "target_url": "https://gitlab.com/stub/stub/-/jobs/901",
                      "started_at": "2026-11-12T16:31:00Z", "finished_at": "2026-11-12T16:35:00Z"}]
                    """);
            case var _ when path.StartsWith(Project + "/repository/commits/", StringComparison.Ordinal)
                && path.EndsWith("/statuses", StringComparison.Ordinal):
                return (200, "[]");
            case Project + "/issues":
                return (200, $"[{Issue}]");
            case Issue2:
                return (200, Issue);
            case Issue2 + "/notes":
                return (200, $"[{Note(802, User, "I can reproduce it on 0.1.", "11:00")}]");
            case Issue2 + "/discussions":
                return (200, "[" + string.Join(", ", IssueDiscussions().Select(each => each.Json)) + "]");
            default:
                return NotFound;
        }
    }

    /// <summary>The seeded suggestion 77 applied now: true the first time, false once it was (GitLab's 400).</summary>
    private static bool ApplySuggestion()
    {
        lock (Gate)
        {
            bool applied = Written.SuggestionApplied;
            Written.SuggestionApplied = true;
            return !applied;
        }
    }

    // Windows-only: GitLab's device flow on gitlab.com.

    /// <summary>
    /// GitLab's device flow (Windows-only routes, not in the Mac stub): <c>POST /oauth/authorize_device</c> gives a fake
    /// device code and user code (interval 1 s, no <c>verification_uri_complete</c>: the probe's recorded link never
    /// holds the code); <c>POST /oauth/token</c> answers <c>authorization_pending</c> (in a 400, as GitLab does) to a
    /// code's first poll, then <see cref="GitHubStub.Token"/> (no refresh token); an unknown code or a refresh is
    /// <c>invalid_grant</c>, another grant <c>unsupported_grant_type</c>, a missing client id <c>invalid_client</c>
    /// (401). 404 otherwise.
    /// </summary>
    private static (int Status, string Body) OAuthReply(string method, Uri url, byte[]? body)
    {
        if (method != "POST")
            return NotFound;
        Dictionary<string, string> form = GitHubStub.Form(body);
        if (url.AbsolutePath is "/oauth/authorize_device" or "/oauth/token"
            && string.IsNullOrEmpty(form.GetValueOrDefault("client_id")))
        {
            return (401, """{"error": "invalid_client", "error_description": "Client authentication failed due to unknown client."}""");
        }

        switch (url.AbsolutePath)
        {
            case "/oauth/authorize_device":
                int number;
                string code;
                lock (Gate)
                {
                    number = DevicePolls.Count + 1;
                    code = $"stub-device-{number:0000}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}";
                    DevicePolls[code] = 0;
                }

                return (200, $$"""
                    {"device_code": "{{code}}", "user_code": "STUB-{{number:0000}}", "verification_uri": "{{VerificationUri}}",
                     "expires_in": 900, "interval": 1}
                    """);
            case "/oauth/token":
                string grant = form.GetValueOrDefault("grant_type") ?? "";
                if (grant == "refresh_token")
                    return (400, """{"error": "invalid_grant", "error_description": "The provided authorization grant is invalid, expired, revoked, does not match the redirection URI used in the authorization request, or was issued to another client."}""");
                if (grant != "urn:ietf:params:oauth:grant-type:device_code")
                    return (400, """{"error": "unsupported_grant_type", "error_description": "The authorization grant type is not supported by the authorization server."}""");
                int polls;
                lock (Gate)
                {
                    string device = form.GetValueOrDefault("device_code") ?? "";
                    if (!DevicePolls.TryGetValue(device, out polls))
                        return (400, """{"error": "invalid_grant", "error_description": "The device code is not valid."}""");
                    DevicePolls[device] = polls + 1;
                }

                return polls == 0
                    ? (400, """{"error": "authorization_pending", "error_description": "The authorization request is still pending."}""")
                    : (200, $$"""{"access_token": "{{GitHubStub.Token}}", "token_type": "Bearer", "scope": "api read_user read_repository write_repository", "created_at": 1763000000}""");
            default:
                return NotFound;
        }
    }

    // The users and the merge request.

    private const string User = """
        {"id": 1001, "username": "stub", "name": "Stub User", "web_url": "https://gitlab.com/stub",
         "avatar_url": "https://gitlab.com/uploads/-/system/user/avatar/1001/avatar.png"}
        """;

    private const string Reviewer = """
        {"id": 1002, "username": "reviewer", "name": "Reviewer", "web_url": "https://gitlab.com/reviewer",
         "avatar_url": "https://gitlab.com/uploads/-/system/user/avatar/1002/avatar.png"}
        """;

    private static string Approver(string user) => $$"""{"user": {{user}}, "approved_at": "2026-11-12T15:00:00Z"}""";

    /// <summary><c>-HistqPRMergeable</c> (default true) as <c>detailed_merge_status</c>: <c>mergeable</c>,
    /// <c>conflict</c>, or <c>checking</c>; with <c>-HistqStubPageSeed YES</c> also <c>blocked</c>,
    /// <c>not_approved</c> (2 approvals required); <c>-HistqPRDraft YES</c> makes a mergeable !1
    /// <c>draft_status</c>.</summary>
    private static readonly string MergeStatus = Flags.String("-HistqPRMergeable") switch
    {
        "false" => "conflict",
        "null" => "checking",
        "blocked" when GitHubStub.SeedsPage => "not_approved",
        _ => GitHubStub.ServesDraft ? "draft_status" : "mergeable",
    };

    /// <summary>With <c>-HistqStubPageSeed YES</c>, !1's approvals' Enterprise Edition fields: none required
    /// (optional), or 2 with 1 left when <c>-HistqPRMergeable blocked</c>; <c>stub</c> may approve and has not. Empty
    /// without the seed.</summary>
    private static readonly string ApprovalRules = !GitHubStub.SeedsPage ? ""
        : MergeStatus == "not_approved"
            ? """, "approvals_required": 2, "approvals_left": 1, "user_can_approve": true, "user_has_approved": false"""
            : """, "approvals_required": 0, "approvals_left": 0, "user_can_approve": true, "user_has_approved": false""";

    /// <summary>!1's merge box fields: with <c>-HistqStubPageSeed YES</c> 2 commits behind, <c>stub</c> may merge, the
    /// source branch deleted on merge, no squash; once a rebase started, <c>rebase_in_progress</c> for one read
    /// (<see cref="Writes.RebaseReads"/>), then done, with a <c>merge_error</c> under
    /// <c>-HistqStubFailWrites YES</c>.</summary>
    private static string MergeBoxFields()
    {
        string seeded = !GitHubStub.SeedsPage ? ""
            : """, "diverged_commits_count": 2, "user": {"can_merge": true}, "force_remove_source_branch": true, "squash_on_merge": false""";
        bool? running;
        lock (Gate)
        {
            if (Written.RebaseReads is not { } reads)
            {
                running = null;
            }
            else
            {
                if (reads > 0)
                    Written.RebaseReads = reads - 1;
                running = reads > 0;
            }
        }

        if (running is not { } isRunning)
            return seeded;
        string error = !isRunning && GitHubStub.FailsWrites
            ? "\"Rebase failed: the stub cannot rebase. Please rebase locally\""
            : "null";
        return seeded + $", \"rebase_in_progress\": {B(isRunning)}, \"merge_error\": {error}";
    }

    /// <summary>!3's head commit.</summary>
    private const string CreatedSha = "5555555555555555555555555555555555555555";

    /// <summary>!1, or !3 as a create makes it; <paramref name="full"/> is the single merge request (label names, the
    /// head pipeline, the merge box's fields), else a list's row (labels with details).</summary>
    private static string MergeRequest(int iid, bool full)
    {
        bool created = iid == 3;
        string title = created ? "Polish feature (pushed)" : "Add feature";
        string body = created ? "Polishes the feature." : "Adds the feature branch's work.";
        string head = created ? CreatedSha : GitHubStub.HeadSha;
        string? edited = created ? null : GitHubStub.EditedDescription("pr1");
        string bodies = edited is not null
            ? $"\"description\": \"{GitHubStub.JsonText(edited)}\", \"description_html\": \"<p>{GitHubStub.JsonText(GitHubStub.Escape(edited))}</p>\""
            : $"\"description\": \"{body}\", \"description_html\": \"<p>{body}</p>\"";
        string labels = created ? "" : full ? "\"enhancement\""
            : """{"name": "enhancement", "color": "#a2eeef", "description": "New feature"}""";
        string pipeline = !full || created ? "" : $$"""
            , "head_pipeline": {"id": 9001, "status": "success", "ref": "refs/merge-requests/1/head", "sha": "{{head}}",
             "web_url": "https://gitlab.com/stub/stub/-/pipelines/9001", "created_at": "2026-11-12T16:30:00Z",
             "started_at": "2026-11-12T16:31:00Z", "finished_at": "2026-11-12T16:36:00Z"}
            """;
        string box = created || !full ? "" : MergeBoxFields();
        string sidebar = created || !full ? "" : MergeRequestSidebar;
        return $$"""
            {"id": {{N(500 + iid)}}, "iid": {{N(iid)}}, "title": "{{title}}", {{bodies}},
             "state": "opened", "draft": {{B(GitHubStub.ServesDraft && !created)}},
             "author": {{User}},
             "assignees": [{{User}}], "reviewers": [{{Reviewer}}], "labels": [{{labels}}],
             "web_url": "https://gitlab.com/stub/stub/-/merge_requests/{{N(iid)}}", "source_branch": "feature",
             "target_branch": "main", "source_project_id": 3001, "target_project_id": 3001, "sha": "{{head}}",
             "diff_refs": {"base_sha": "{{GitHubStub.BaseSha}}", "head_sha": "{{head}}",
                           "start_sha": "{{GitHubStub.BaseSha}}"},
             "created_at": "2026-11-10T09:00:00Z", "updated_at": "2026-11-12T16:30:00Z",
             "detailed_merge_status": "{{(created ? "mergeable" : MergeStatus)}}",
             "changes_count": "{{N(created ? 1 : 1 + GitHubStub.GeneratedFiles(1).Count)}}",
             "user_notes_count": {{N(created ? 0 : 6)}}{{pipeline}}{{box}}{{sidebar}}}
            """;
    }

    /// <summary>With <c>-HistqStubPageSeed YES</c>, !1's sidebar fields: milestone 1.0 (the one its milestone event
    /// sets) and 1h 30m estimated, 45m spent. Empty without the seed.</summary>
    private static readonly string MergeRequestSidebar = !GitHubStub.SeedsPage ? ""
        : """, "milestone": {"id": 61, "iid": 1, "title": "1.0", "due_date": "2026-12-01"}, "time_stats": {"time_estimate": 5400, "total_time_spent": 2700, "human_time_estimate": "1h 30m", "human_total_time_spent": "45m"}""";

    private const string Labels = """
        {"id": 1, "name": "enhancement", "color": "#a2eeef", "description": "New feature"},
        {"id": 2, "name": "bug", "color": "#d73a4a", "description": "Something is not working"},
        {"id": 3, "name": "documentation", "color": "#0075ca"}
        """;

    /// <summary>Issue #2; with <c>-HistqStubPageSeed YES</c> its sidebar fields too: no milestone, and time tracking
    /// with neither an estimate nor time spent.</summary>
    private static string Issue
    {
        get
        {
            string description = GitHubStub.EditedDescription("issue2") is { } edited
                ? GitHubStub.JsonText(edited)
                : "Steps: open an empty folder.";
            string seeded = !GitHubStub.SeedsPage ? ""
                : """, "milestone": null, "time_stats": {"time_estimate": 0, "total_time_spent": 0, "human_time_estimate": null, "human_total_time_spent": null}""";
            return $$"""
                {"id": 602, "iid": 2, "title": "Crash when opening an empty repository", "state": "opened",
                 "description": "{{description}}", "author": {{Reviewer}}, "assignees": [{{User}}],
                 "labels": [{"name": "bug", "color": "#d73a4a"}], "web_url": "https://gitlab.com/stub/stub/-/issues/2",
                 "user_notes_count": 3, "created_at": "2026-11-11T08:00:00Z", "updated_at": "2026-11-12T10:00:00Z"{{seeded}}}
                """;
        }
    }

    // The notes and discussions.

    /// <summary>A plain note (a comment) at <paramref name="time"/> on 2026-11-12, or a general thread's note
    /// (<c>DiscussionNote</c>, resolvable) when <paramref name="resolved"/> is given. <paramref name="body"/> goes in as
    /// JSON text (<see cref="GitHubStub.JsonText"/> for a written one).</summary>
    private static string Note(int id, string author, string body, string time, bool? resolved = null)
    {
        string kind = resolved is { } isResolved
            ? $"\"type\": \"DiscussionNote\", \"resolvable\": true, \"resolved\": {B(isResolved)}"
            : "\"type\": null, \"resolvable\": false";
        return $$"""
            {"id": {{N(id)}}, {{kind}}, "body": "{{body}}", "author": {{author}}, "created_at": "2026-11-12T{{time}}:00Z",
             "system": false}
            """;
    }

    /// <summary>An award: its emoji name and the awarding user's id.</summary>
    private sealed record Award(string Name, int User);

    /// <summary>A seeded note: its REST JSON with what GitLab's GraphQL adds: its global id's type (<c>Note</c>,
    /// <c>DiscussionNote</c>, <c>DiffNote</c>), whether <c>stub</c> may edit and delete it (its own), whether it may be
    /// resolved, its awards and a system note's GraphQL action and icon (seeded ones only).</summary>
    private sealed record SeedNote(
        int Id, string Json, string Type, bool Admin, bool Resolvable, IReadOnlyList<Award>? Awards = null,
        (string Action, string Icon)? System = null)
    {
        public IReadOnlyList<Award> AwardList => Awards ?? [];
    }

    /// <summary>A seeded discussion: its REST id (the last segment of its global id), whether it is a lone comment, and
    /// GraphQL's <c>resolved</c>.</summary>
    private sealed record SeedDiscussion(string Id, bool Individual, bool Resolved, IReadOnlyList<SeedNote> Notes)
    {
        public string Json =>
            $"{{\"id\": \"{Id}\", \"individual_note\": {B(Individual)}, \"notes\": [{string.Join(", ", Notes.Select(note => note.Json))}]}}";
    }

    /// <summary>A general note: <c>stub</c>'s when <paramref name="own"/>, else <c>reviewer</c>'s, in a resolvable
    /// thread (open unless <paramref name="resolved"/>) when <paramref name="threaded"/>, else a lone comment.</summary>
    private static SeedNote GeneralNote(
        int id, bool own, string body, string time, bool threaded, bool resolved = false, IReadOnlyList<Award>? awards = null)
    {
        string json = Note(id, own ? User : Reviewer, body, time, threaded ? resolved : null);
        return new SeedNote(id, json, threaded ? "DiscussionNote" : "Note", own, threaded, awards);
    }

    /// <summary>The ids of !1's and issue #2's general threads, and of their lone general comments (805, 802).</summary>
    private const string GeneralThread = "c801c801c801c801c801c801c801c801c801c801";
    private const string IssueThread = "c820c820c820c820c820c820c820c820c820c820";
    private const string MrComment = "0000000000000000000000000000000000000805";
    private const string IssueComment = "0000000000000000000000000000000000000802";

    /// <summary>The general discussions a reply may go to, !1's and issue #2's.</summary>
    private static readonly HashSet<string> MrGeneral = new(StringComparer.Ordinal) { GeneralThread, MrComment };
    private static readonly HashSet<string> IssueGeneral = new(StringComparer.Ordinal) { IssueThread, IssueComment };

    /// <summary>What this run wrote, read by each load (so the next load after a write shows it). Under
    /// <see cref="Gate"/>.</summary>
    private sealed class Writes
    {
        public int NextId { get; set; } = 900;

        /// <summary>The replies to the general discussions (id and body as JSON text), by discussion id.</summary>
        public Dictionary<string, List<(int Id, string Body)>> Replies { get; } = new(StringComparer.Ordinal);

        /// <summary>The general threads resolved or reopened, by discussion id.</summary>
        public Dictionary<string, bool> Resolved { get; } = new(StringComparer.Ordinal);

        /// <summary>The notes edited (their new raw body) and deleted, by note id, on !1 and issue #2.</summary>
        public Dictionary<int, string> Edits { get; } = [];
        public HashSet<int> Deleted { get; } = [];

        /// <summary>Whether <c>stub</c> (user 1001) has each award it added or removed, by note id and emoji name.</summary>
        public Dictionary<int, Dictionary<string, bool>> Awards { get; } = [];

        /// <summary>The same on !1 or issue #2 itself, by its global id's <c>&lt;Type&gt;/&lt;id&gt;</c>.</summary>
        public Dictionary<string, Dictionary<string, bool>> ItemAwards { get; } = new(StringComparer.Ordinal);

        /// <summary>The new diff discussions on !1, in order.</summary>
        public List<SeedDiscussion> DiffDiscussions { get; } = [];

        /// <summary>The new general threads ("Start thread"), by item path, in order.</summary>
        public Dictionary<string, List<SeedDiscussion>> Threads { get; } = new(StringComparer.Ordinal);

        /// <summary>Once a rebase of !1 started: how many more reads of !1 still find it running (null: none).</summary>
        public int? RebaseReads { get; set; }

        /// <summary><c>stub</c>'s draft notes on !1: the seed's (<c>-HistqStubPageSeed YES</c>) until published or
        /// deleted, and the ones added since, as GitLab lists them.</summary>
        public bool DraftSeedKept { get; set; } = GitHubStub.SeedsPage;
        public List<(int Id, string Json)> Drafts { get; } = [];

        /// <summary>The seeded suggestion 77 was applied.</summary>
        public bool SuggestionApplied { get; set; }
    }

    /// <summary>The seeded draft note: on feature.txt's new line 2, the first added line.</summary>
    private static readonly (int Id, string Json) DraftSeed = (41, $$$"""
        {"id": 41, "author_id": 1001, "merge_request_id": 501, "resolve_discussion": false, "discussion_id": null,
         "note": "Pending: say what the three things are for.", "commit_id": null, "line_code": null,
         "position": {"base_sha": "{{{GitHubStub.BaseSha}}}", "start_sha": "{{{GitHubStub.BaseSha}}}",
                      "head_sha": "{{{GitHubStub.HeadSha}}}", "old_path": "feature.txt", "new_path": "feature.txt",
                      "position_type": "text", "old_line": null, "new_line": 2, "line_range": null}}
        """);

    /// <summary>A JSON object's text with its keys sorted (JSONSerialization's <c>.sortedKeys</c>).</summary>
    private static string Sorted(JsonObject json) =>
        new JsonObject(json.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => KeyValuePair.Create(pair.Key, pair.Value?.DeepClone()))).ToJsonString();

    /// <summary>
    /// !1's draft notes (<paramref name="rest"/> is the path after <c>draft_notes</c>): <c>GET</c> lists them,
    /// <c>POST</c> adds one by <c>stub</c> (GitLab's 400 without a note or with a position not on !1's diff),
    /// <c>PUT /&lt;id&gt;</c> replaces one's <c>note</c> (404 when unknown, 400 without a note), <c>DELETE /&lt;id&gt;</c>
    /// deletes one (404 when unknown), <c>POST /bulk_publish</c> publishes them (each diff note becomes a new diff
    /// thread) and empties the list. Kept for the next load.
    /// </summary>
    private static (int Status, string Body) DraftNotes(string method, string rest, JsonObject json)
    {
        List<(int Id, string Json)> Listed()
        {
            lock (Gate)
                return [.. (Written.DraftSeedKept ? new[] { DraftSeed } : []).Concat(Written.Drafts)];
        }

        int? IdOf() => rest.Length > 1 && int.TryParse(rest[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int id)
            ? id
            : null;

        switch (method)
        {
            case "GET" when rest.Length == 0:
                return (200, "[" + string.Join(", ", Listed().Select(each => each.Json)) + "]");
            case "POST" when rest.Length == 0:
            {
                if (GitHubStub.Str(json, "note") is not { Length: > 0 } note)
                    return (400, """{"message": "400 Bad request - note is missing"}""");
                JsonObject? position = GitHubStub.Child(json, "position");
                if (position is not null && (GitHubStub.Str(position, "head_sha") != GitHubStub.HeadSha
                    || GitHubStub.Str(position, "position_type") != "text"))
                {
                    return (400, """{"message": "400 Bad request - position is invalid"}""");
                }

                string positionJson = position is null ? "null" : Sorted(position);
                string discussion = GitHubStub.Str(json, "in_reply_to_discussion_id") is { } replyTo
                    ? $"\"{GitHubStub.JsonText(replyTo)}\""
                    : "null";
                (int Id, string Json) draft;
                lock (Gate)
                {
                    Written.NextId++;
                    int id = Written.NextId;
                    draft = (id, $$"""
                        {"id": {{N(id)}}, "author_id": 1001, "merge_request_id": 501, "discussion_id": {{discussion}},
                         "note": "{{GitHubStub.JsonText(note)}}", "position": {{positionJson}}}
                        """);
                    Written.Drafts.Add(draft);
                }

                return (201, draft.Json);
            }

            case "POST" when rest == "/bulk_publish":
                foreach ((_, string text) in Listed())
                {
                    if (JsonNode.Parse(text) is not JsonObject draft || GitHubStub.Child(draft, "position") is not { } position)
                        continue;
                    _ = NewDiffDiscussion(new JsonObject
                    {
                        ["body"] = draft["note"]?.DeepClone() ?? "",
                        ["position"] = position.DeepClone(),
                    });
                }

                lock (Gate)
                {
                    Written.DraftSeedKept = false;
                    Written.Drafts.Clear();
                }

                return (204, "");
            case "PUT":
            {
                if (GitHubStub.Str(json, "note") is not { Length: > 0 } note)
                    return (400, """{"message": "400 Bad request - note is missing"}""");
                int? id = IdOf();
                lock (Gate)
                {
                    // The seed, once edited, is kept as an added draft in its place (first), with the new note.
                    if (id == DraftSeed.Id && Written.DraftSeedKept)
                    {
                        Written.DraftSeedKept = false;
                        Written.Drafts.Insert(0, DraftSeed);
                    }

                    int index = Written.Drafts.FindIndex(each => each.Id == id);
                    if (index < 0 || JsonNode.Parse(Written.Drafts[index].Json) is not JsonObject draft)
                        return NotFound;
                    draft["note"] = note;
                    Written.Drafts[index] = (Written.Drafts[index].Id, Sorted(draft));
                    return (200, Written.Drafts[index].Json);
                }
            }

            case "DELETE":
            {
                int? id = IdOf();
                lock (Gate)
                {
                    if (id == DraftSeed.Id && Written.DraftSeedKept)
                    {
                        Written.DraftSeedKept = false;
                        return (204, "");
                    }

                    int index = Written.Drafts.FindIndex(each => each.Id == id);
                    if (index < 0)
                        return NotFound;
                    Written.Drafts.RemoveAt(index);
                    return (204, "");
                }
            }

            default:
                return NotFound;
        }
    }

    /// <summary><c>POST .../merge_requests/1/discussions</c> with a <c>position</c>: a new diff thread by <c>stub</c> on
    /// the head, kept for the next load and answered with it (201); one without a body, or whose shas or paths are not
    /// !1's diff, is GitLab's 400.</summary>
    private static (int Status, string Body) NewDiffDiscussion(JsonObject json)
    {
        JsonObject? position = GitHubStub.Child(json, "position");
        if (GitHubStub.Str(json, "body") is not { Length: > 0 } body || position is null
            || GitHubStub.Str(position, "position_type") != "text" || GitHubStub.Str(position, "base_sha") != GitHubStub.BaseSha
            || GitHubStub.Str(position, "start_sha") != GitHubStub.BaseSha
            || GitHubStub.Str(position, "head_sha") != GitHubStub.HeadSha || GitHubStub.Str(position, "old_path") is null
            || GitHubStub.Str(position, "new_path") is null
            || (GitHubStub.Int(position, "old_line") is null && GitHubStub.Int(position, "new_line") is null))
        {
            return (400, """{"message": "400 Bad request - position is invalid"}""");
        }

        string positionJson = Sorted(position);
        SeedDiscussion discussion;
        lock (Gate)
        {
            Written.NextId++;
            int id = Written.NextId;
            string note = $$"""
                {"id": {{N(id)}}, "type": "DiffNote", "body": "{{GitHubStub.JsonText(body)}}", "author": {{User}},
                 "created_at": "2026-11-12T{{ReplyTime(id)}}:00Z", "system": false, "resolvable": true,
                 "resolved": false, "position": {{positionJson}}}
                """;
            discussion = new SeedDiscussion(
                "d" + id.ToString("D39", CultureInfo.InvariantCulture), false, false,
                [new SeedNote(id, note, "DiffNote", true, true)]);
            Written.DiffDiscussions.Add(discussion);
        }

        return (201, discussion.Json);
    }

    /// <summary><c>POST .../discussions</c> with only a body (GitLab's "Start thread"): a new resolvable general thread
    /// by <c>stub</c> on <paramref name="item"/> (!1 or issue #2), kept for the next load and answered with it (201);
    /// one without a body is GitLab's 400.</summary>
    private static (int Status, string Body) NewThread(JsonObject json, string item)
    {
        if (GitHubStub.Str(json, "body") is not { Length: > 0 } body)
            return (400, """{"message": "400 Bad request - body is missing"}""");
        SeedDiscussion discussion;
        lock (Gate)
        {
            Written.NextId++;
            int id = Written.NextId;
            SeedNote note = GeneralNote(id, own: true, GitHubStub.JsonText(body), ReplyTime(id), threaded: true);
            discussion = new SeedDiscussion("e" + id.ToString("D39", CultureInfo.InvariantCulture), false, false, [note]);
            if (!Written.Threads.TryGetValue(item, out List<SeedDiscussion>? threads))
                Written.Threads[item] = threads = [];
            threads.Add(discussion);
        }

        return (201, discussion.Json);
    }

    /// <summary><c>PUT .../notes/&lt;id&gt;</c> (<c>{body}</c>, answered with the note) or <c>DELETE</c> (204) of a note
    /// of <paramref name="discussions"/> (seeded or written, not a system note), kept for the next load; another one is
    /// 404.</summary>
    private static (int Status, string Body) EditOrDelete(string method, int id, JsonObject json, List<SeedDiscussion> discussions)
    {
        if (id == 850 || !discussions.Any(discussion => discussion.Notes.Any(note => note.Id == id)))
            return NotFound;
        if (method == "DELETE")
        {
            lock (Gate)
                Written.Deleted.Add(id);
            return (204, "");
        }

        if (GitHubStub.Str(json, "body") is not { } body)
            return (400, """{"message": "body is missing"}""");
        lock (Gate)
            Written.Edits[id] = body;
        SeedNote? found = discussions.SelectMany(discussion => discussion.Notes).FirstOrDefault(note => note.Id == id);
        return (200, found is not null ? Edited(found.Json, body) : $"{{\"id\": {N(id)}}}");
    }

    /// <summary>A note's JSON with <paramref name="body"/> as its body (any text: the JSON is written again).</summary>
    private static string Edited(string json, string body)
    {
        if (JsonNode.Parse(json) is not JsonObject note)
            return json;
        note["body"] = body;
        return note.ToJsonString();
    }

    /// <summary><paramref name="discussion"/> with this run's edits and deletions: null once its last note is deleted,
    /// as GitLab drops it.</summary>
    private static SeedDiscussion? WithEdits(SeedDiscussion discussion)
    {
        Dictionary<int, string> edits;
        HashSet<int> deleted;
        lock (Gate)
            (edits, deleted) = (new Dictionary<int, string>(Written.Edits), [.. Written.Deleted]);
        List<SeedNote> notes =
        [
            .. discussion.Notes.Where(note => !deleted.Contains(note.Id))
                .Select(note => edits.TryGetValue(note.Id, out string? body) ? note with { Json = Edited(note.Json, body) } : note),
        ];
        return notes.Count == 0 ? null : discussion with { Notes = notes };
    }

    /// <summary>A reply by <c>stub</c> to the general discussion <paramref name="id"/>, kept for the next load; answered
    /// with its note.</summary>
    private static (int Status, string Body) ReplyToGeneral(string id, JsonObject json)
    {
        string body = GitHubStub.JsonText(GitHubStub.Str(json, "body") ?? "");
        int noteId;
        bool resolved;
        lock (Gate)
        {
            Written.NextId++;
            noteId = Written.NextId;
            if (!Written.Replies.TryGetValue(id, out List<(int, string)>? replies))
                Written.Replies[id] = replies = [];
            replies.Add((noteId, body));
            resolved = Written.Resolved.GetValueOrDefault(id);
        }

        bool threaded = id is GeneralThread or IssueThread;
        return (201, GeneralNote(noteId, own: true, body, ReplyTime(noteId), threaded, resolved).Json);
    }

    /// <summary>A written note's time on 2026-11-12: after every seeded note, in the order they were written.</summary>
    private static string ReplyTime(int id) => "17:" + Math.Min(id - 900, 59).ToString("00", CultureInfo.InvariantCulture);

    /// <summary>GraphQL <c>awardEmojiAdd</c> or <c>awardEmojiRemove</c> (<paramref name="added"/>) of <c>stub</c>'s on a
    /// note of !1 or issue #2 (by its global id, whose last segment is the note id) or on !1 or issue #2 itself, kept for
    /// the next load; another note gets the payload's <c>errors</c>.</summary>
    private static (int Status, string Body) SetAward(JsonObject json, bool added)
    {
        JsonObject variables = GitHubStub.Child(json, "variables") ?? [];
        string field = added ? "awardEmojiAdd" : "awardEmojiRemove";
        string awardable = GitHubStub.Str(variables, "awardableId") ?? "";
        string? name = GitHubStub.Str(variables, "name");
        // !1 or issue #2 itself (the global ids NoteStates gives them).
        if (awardable == ItemId(mergeRequest: true) || awardable == ItemId(mergeRequest: false))
        {
            if (string.IsNullOrEmpty(name))
                return (200, AwardPayload(field, "\"Name is not a valid emoji name\""));
            string key = awardable["gid://gitlab/".Length..];
            lock (Gate)
            {
                if (!Written.ItemAwards.TryGetValue(key, out Dictionary<string, bool>? written))
                    Written.ItemAwards[key] = written = new(StringComparer.Ordinal);
                written[name] = added;
            }

            return (200, AwardPayload(field, ""));
        }

        int? id = int.TryParse(awardable.Split('/')[^1], NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : null;
        bool known = id is { } noteId
            && MrDiscussions().Concat(IssueDiscussions()).Any(discussion => discussion.Notes.Any(note => note.Id == noteId));
        if (id is not { } target || !known || string.IsNullOrEmpty(name))
            return (200, AwardPayload(field, "\"Not found\""));
        lock (Gate)
        {
            if (!Written.Awards.TryGetValue(target, out Dictionary<string, bool>? written))
                Written.Awards[target] = written = new(StringComparer.Ordinal);
            written[name] = added;
        }

        return (200, AwardPayload(field, ""));
    }

    /// <summary>An award mutation's answer: its payload's <c>errors</c> (JSON strings, "" for none).</summary>
    private static string AwardPayload(string field, string errors) =>
        "{\"data\": {\"" + field + "\": {\"errors\": [" + errors + "]}}}";

    /// <summary><paramref name="note"/>'s awards with <c>stub</c>'s written ones.</summary>
    private static List<Award> Awarded(SeedNote note)
    {
        Dictionary<string, bool> written;
        lock (Gate)
            written = Written.Awards.TryGetValue(note.Id, out Dictionary<string, bool>? found) ? new(found) : [];
        return WithWritten(note.AwardList, written);
    }

    /// <summary><paramref name="awards"/> with <c>stub</c>'s <paramref name="written"/> ones (by emoji name, added or
    /// removed): one added once, one removed gone.</summary>
    private static List<Award> WithWritten(IReadOnlyList<Award> awards, Dictionary<string, bool> written)
    {
        List<Award> result = [.. awards];
        foreach ((string name, bool added) in written.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var mine = new Award(name, 1001);
            if (added && !result.Contains(mine))
                result.Add(mine);
            if (!added)
                result.RemoveAll(award => award == mine);
        }

        return result;
    }

    /// <summary>!1's or issue #2's GraphQL global id (by their REST ids, 501 and 602).</summary>
    private static string ItemId(bool mergeRequest) =>
        mergeRequest ? "gid://gitlab/MergeRequest/501" : "gid://gitlab/Issue/602";

    /// <summary>!1's or issue #2's own awards: with <c>-HistqStubPageSeed YES</c> a thumbsup and a tada by
    /// <c>reviewer</c> on !1 and a thumbsup by <c>reviewer</c> on #2 (none without it), then this run's by
    /// <c>stub</c>.</summary>
    private static List<Award> ItemAwards(bool mergeRequest)
    {
        IReadOnlyList<Award> seeded = !GitHubStub.SeedsPage ? []
            : mergeRequest ? [new("thumbsup", 1002), new("tada", 1002)] : [new("thumbsup", 1002)];
        string key = ItemId(mergeRequest)["gid://gitlab/".Length..];
        Dictionary<string, bool> written;
        lock (Gate)
            written = Written.ItemAwards.TryGetValue(key, out Dictionary<string, bool>? found) ? new(found) : [];
        return WithWritten(seeded, written);
    }

    /// <summary>GraphQL <c>discussionToggleResolve</c> on issue #2's thread (by its global id), kept for the next
    /// load.</summary>
    private static (int Status, string Body) ToggleResolve(JsonObject json)
    {
        JsonObject variables = GitHubStub.Child(json, "variables") ?? [];
        if (GitHubStub.Str(variables, "id") != $"gid://gitlab/Discussion/{IssueThread}"
            || variables["resolve"] is not JsonValue value || value.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            return (200, """{"data": {"discussionToggleResolve": null}, "errors": [{"message": "Not found"}]}""");
        }

        bool resolve = value.GetValue<bool>();
        lock (Gate)
            Written.Resolved[IssueThread] = resolve;
        return (200, "{\"data\": {\"discussionToggleResolve\": {\"errors\": [], \"discussion\": {\"resolved\": "
            + B(resolve) + "}}}}");
    }

    /// <summary><paramref name="discussion"/> with the replies this run wrote to it, after its own notes.</summary>
    private static SeedDiscussion WithReplies(SeedDiscussion discussion)
    {
        List<(int Id, string Body)> replies;
        lock (Gate)
            replies = Written.Replies.TryGetValue(discussion.Id, out List<(int, string)>? found) ? [.. found] : [];
        if (replies.Count == 0)
            return discussion;
        bool threaded = discussion.Id is GeneralThread or IssueThread;
        IEnumerable<SeedNote> notes = replies.Select(reply =>
            GeneralNote(reply.Id, own: true, reply.Body, ReplyTime(reply.Id), threaded, discussion.Resolved));
        return discussion with { Individual = false, Notes = [.. discussion.Notes.Concat(notes)] };
    }

    /// <summary>!1's discussions in GitLab's order: <c>reviewer</c>'s thread 801 (a thumbsup by <c>stub</c> and one by
    /// <c>reviewer</c>) with <c>stub</c>'s reply 806, diff discussions A and B, <c>stub</c>'s comment 805 after them (a
    /// heart by <c>reviewer</c>), and the push's system note; with this run's writes (its new diff threads last). With
    /// <c>-HistqPRStubComments</c> the general ones are the generated comments instead.</summary>
    private static List<SeedDiscussion> MrDiscussions()
    {
        List<SeedDiscussion> diffWritten, threads;
        bool resolved;
        lock (Gate)
        {
            diffWritten = [.. Written.DiffDiscussions];
            threads = Written.Threads.TryGetValue(Mr1, out List<SeedDiscussion>? found) ? [.. found] : [];
            resolved = Written.Resolved.GetValueOrDefault(GeneralThread);
        }

        if (GeneratedDiscussions is { } generated)
        {
            return [.. generated.Concat([Discussion(ThreadA, false), Discussion(ThreadB, true)]).Concat(diffWritten)
                .Select(WithEdits).OfType<SeedDiscussion>()];
        }

        List<SeedDiscussion> all =
        [
            WithReplies(new SeedDiscussion(GeneralThread, false, resolved,
            [
                GeneralNote(801, own: false, "Nice work.", "14:00", threaded: true, resolved,
                    [new("thumbsup", 1001), new("thumbsup", 1002)]),
                GeneralNote(806, own: true, "Thanks for the quick review.", "14:10", threaded: true, resolved),
            ])),
            Discussion(ThreadA, false),
            Discussion(ThreadB, true),
            WithReplies(new SeedDiscussion(MrComment, true, false,
            [
                GeneralNote(805, own: true, "Rebased on main; the usage is in the readme too.", "15:30", threaded: false,
                    awards: [new("heart", 1002)]),
            ])),
            new SeedDiscussion("0000000000000000000000000000000000000850", true, false,
            [
                new SeedNote(850, SystemNote, "Note", false, false, System: GitHubStub.SeedsPage ? ("commit", "commit") : null),
            ]),
            .. PageSeedDiscussions,
            .. SuggestionDiscussions(),
            .. diffWritten,
            .. threads,
        ];
        return [.. all.Select(WithEdits).OfType<SeedDiscussion>()];
    }

    /// <summary>With <c>-HistqStubPageSeed YES</c>, <c>reviewer</c>'s suggested change on <c>feature.txt</c>'s line 1
    /// (discussion C, open, at 12:55), its suggestion 77 appliable by <c>stub</c> until applied.</summary>
    private static List<SeedDiscussion> SuggestionDiscussions()
    {
        if (!GitHubStub.SeedsPage)
            return [];
        bool applied;
        lock (Gate)
            applied = Written.SuggestionApplied;
        string body = GitHubStub.JsonText("Name what it does.\n\n```suggestion:-0+0\n# Feature: check the input\n```");
        string json = $$"""
            {"id": 816, "type": "DiffNote", "body": "{{body}}", "author": {{Reviewer}},
             "created_at": "2026-11-12T12:55:00Z", "system": false, "resolvable": true, "resolved": false,
             "position": {"base_sha": "{{GitHubStub.BaseSha}}", "start_sha": "{{GitHubStub.BaseSha}}",
              "head_sha": "{{GitHubStub.HeadSha}}", "old_path": "feature.txt", "new_path": "feature.txt",
              "position_type": "text", "old_line": 1, "new_line": 1},
             "suggestions": [{"id": 77, "from_line": 1, "to_line": 1, "appliable": {{B(!applied)}}, "applied": {{B(applied)}},
              "from_content": "# Feature\n", "to_content": "# Feature: check the input\n"}]}
            """;
        return [new SeedDiscussion("c816c816c816c816c816c816c816c816c816c816", false, false, [new SeedNote(816, json, "DiffNote", false, true)])];
    }

    /// <summary>With <c>-HistqStubPageSeed YES</c>, !1's Activity, first in time: <c>stub</c> asking <c>reviewer</c>
    /// for a review (a system note), <c>reviewer</c>'s thread 860 with 4 replies, resolved by <c>stub</c>, and
    /// <c>reviewer</c>'s lone comment 865; later more system notes with GraphQL's action and icon: <c>reviewer</c>'s
    /// approval, a push with GitLab's own body (a commit list in HTML and a compare link), and <c>stub</c> resolving all
    /// threads. None without the flag.</summary>
    private static readonly List<SeedDiscussion> PageSeedDiscussions = !GitHubStub.SeedsPage ? [] :
    [
        SeedSystemNote(870, User, "requested review from @reviewer", "13:00", ("reviewer", "user")),
        new SeedDiscussion("c860c860c860c860c860c860c860c860c860c860", false, true,
        [
            GeneralNote(860, own: false, "Should the usage show the short flag too?", "13:20", threaded: true, resolved: true),
            GeneralNote(861, own: true, "Both, I think.", "13:25", threaded: true, resolved: true),
            GeneralNote(862, own: false, "Then the readme needs it too.", "13:30", threaded: true, resolved: true),
            GeneralNote(863, own: true, "Added there as well.", "13:35", threaded: true, resolved: true),
            GeneralNote(864, own: false, "Looks good now.", "13:40", threaded: true, resolved: true),
        ]),
        new SeedDiscussion("0000000000000000000000000000000000000865", true, false,
        [
            GeneralNote(865, own: false, "Ready for another look.", "13:45", threaded: false),
        ]),
        SeedSystemNote(871, Reviewer, "approved this merge request", "15:40", ("approved", "check")),
        SeedSystemNote(872, User, @"added 1 commit\n\n<ul><li>2222222 - Finish the feature</li></ul>"
            + @"\n\n[Compare with previous version](/stub/stub/-/merge_requests/1/diffs?diff_id=2)", "16:21", ("commit", "commit")),
        SeedSystemNote(873, User, "resolved all threads", "16:40", ("discussion", "comment")),
    ];

    /// <summary>A seeded system note alone in its discussion, with its GraphQL action and icon;
    /// <paramref name="body"/> goes in as JSON text.</summary>
    private static SeedDiscussion SeedSystemNote(int id, string author, string body, string time, (string Action, string Icon) system)
    {
        string json = $$"""
            {"id": {{N(id)}}, "type": null, "body": "{{body}}", "author": {{author}},
             "created_at": "2026-11-12T{{time}}:00Z", "system": true, "resolvable": false}
            """;
        return new SeedDiscussion(id.ToString("D40", CultureInfo.InvariantCulture), true, false,
            [new SeedNote(id, json, "Note", false, false, System: system)]);
    }

    /// <summary>With <c>-HistqStubPageSeed YES</c>, !1's resource events (<paramref name="path"/> names the list):
    /// <c>stub</c> closing and reopening it, adding the <c>enhancement</c> label and setting milestone 1.0.</summary>
    private static string ResourceEvents(string path)
    {
        if (path.EndsWith("resource_state_events", StringComparison.Ordinal))
        {
            return $$$"""
                [{"id": 31, "user": {{{User}}}, "created_at": "2026-11-12T16:45:00Z", "resource_type": "MergeRequest",
                  "resource_id": 501, "state": "closed"},
                 {"id": 32, "user": {{{User}}}, "created_at": "2026-11-12T16:47:00Z", "resource_type": "MergeRequest",
                  "resource_id": 501, "state": "reopened"}]
                """;
        }

        if (path.EndsWith("resource_label_events", StringComparison.Ordinal))
        {
            return $$$"""
                [{"id": 41, "user": {{{User}}}, "created_at": "2026-11-12T16:50:00Z", "resource_type": "MergeRequest",
                  "resource_id": 501, "action": "add",
                  "label": {"id": 1, "name": "enhancement", "color": "#a2eeef", "description": "New feature"}}]
                """;
        }

        return $$$"""
            [{"id": 51, "user": {{{User}}}, "created_at": "2026-11-12T16:55:00Z", "resource_type": "MergeRequest",
              "resource_id": 501, "action": "add", "milestone": {"id": 61, "iid": 1, "title": "1.0"}}]
            """;
    }

    /// <summary><c>-HistqPRStubComments &lt;n&gt;</c>: !1's general discussions are n lone comments (GitHubStub's
    /// generated ones in Markdown), <c>reviewer</c>'s and <c>stub</c>'s by turns; null without the flag.</summary>
    private static readonly List<SeedDiscussion>? GeneratedDiscussions = GitHubStub.GeneratedCount is { } count
        ? [.. Enumerable.Range(0, count).Select(index =>
        {
            int id = 10_000 + index;
            bool own = index % 2 == 1;
            string body = GitHubStub.JsonText(GitHubStub.GeneratedMarkdown(index));
            string json = Note(id, own ? User : Reviewer, body, GitHubStub.GeneratedTime(index));
            return new SeedDiscussion(id.ToString("D40", CultureInfo.InvariantCulture), true, false,
                [new SeedNote(id, json, "Note", own, false)]);
        })]
        : null;

    /// <summary>With <c>-HistqStubPageSeed YES</c>, issue #2's history: <c>reviewer</c> adding the <c>bug</c> label as
    /// they open it.</summary>
    private static readonly string IssueLabelEvents = $$$"""
        [{"id": 42, "user": {{{Reviewer}}}, "created_at": "2026-11-11T08:01:00Z", "resource_type": "Issue",
          "resource_id": 602, "action": "add", "label": {"id": 2, "name": "bug", "color": "#d73a4a"}}]
        """;

    private static readonly List<SeedDiscussion> IssuePageSeedDiscussions = !GitHubStub.SeedsPage ? [] :
    [
        SeedSystemNote(875, User, "assigned to @stub", "09:30", ("assignee", "user")),
        SeedSystemNote(876, User, "changed the description", "10:45", ("description", "pencil")),
    ];

    /// <summary>Issue #2's discussions: <c>reviewer</c>'s thread 820 (a thumbsup by <c>stub</c>) with <c>stub</c>'s
    /// reply 821, then <c>stub</c>'s comment 802 (with <c>-HistqStubPageSeed YES</c> the seeded system notes too); with
    /// this run's writes.</summary>
    private static List<SeedDiscussion> IssueDiscussions()
    {
        bool resolved;
        List<SeedDiscussion> threads;
        lock (Gate)
        {
            resolved = Written.Resolved.GetValueOrDefault(IssueThread);
            threads = Written.Threads.TryGetValue(Issue2, out List<SeedDiscussion>? found) ? [.. found] : [];
        }

        List<SeedDiscussion> all =
        [
            WithReplies(new SeedDiscussion(IssueThread, false, resolved,
            [
                GeneralNote(820, own: false, "It also happens on a fresh clone.", "10:00", threaded: true, resolved,
                    [new("thumbsup", 1001)]),
                GeneralNote(821, own: true, "Thanks, I am on it.", "10:30", threaded: true, resolved),
            ])),
            WithReplies(new SeedDiscussion(IssueComment, true, false,
            [
                GeneralNote(802, own: true, "I can reproduce it on 0.1.", "11:00", threaded: false),
            ])),
            .. IssuePageSeedDiscussions,
            .. threads,
        ];
        return [.. all.Select(WithEdits).OfType<SeedDiscussion>()];
    }

    /// <summary>
    /// <c>NoteStates</c>: !1's or issue #2's discussions (another item's are none) on one page, with what GraphQL adds to
    /// REST: global ids whose last segment is the REST id, each discussion's <c>resolved</c>, each note's rights and its
    /// awards with the user's global id (this run's by <c>stub</c> included), and the item's own global id and awards
    /// (another item has its id, <c>500 + iid</c> or <c>600 + iid</c>, and none).
    /// </summary>
    private static (int Status, string Body) NoteStates(JsonObject json)
    {
        bool isIssue = GitHubStub.Str(json, "query")?.Contains("issue(iid:", StringComparison.Ordinal) == true;
        string? iid = GitHubStub.Str(GitHubStub.Child(json, "variables"), "iid");
        bool known = iid == (isIssue ? "2" : "1");
        List<SeedDiscussion> discussions = !known ? [] : isIssue ? IssueDiscussions() : MrDiscussions();
        int number = int.TryParse(iid, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        string itemId = known ? ItemId(mergeRequest: !isIssue)
            : $"gid://gitlab/{(isIssue ? "Issue" : "MergeRequest")}/{N((isIssue ? 600 : 500) + number)}";
        static string AwardJson(Award award) =>
            $$$"""{"name": "{{{award.Name}}}", "user": {"id": "gid://gitlab/User/{{{N(award.User)}}}"}}""";
        IEnumerable<string> itemAwards = (known ? ItemAwards(mergeRequest: !isIssue) : []).Select(AwardJson);
        IEnumerable<string> nodes = discussions.Select(discussion =>
        {
            string notes = string.Join(", ", discussion.Notes.Select(note =>
            {
                string awards = string.Join(", ", Awarded(note).Select(AwardJson));
                string system = note.System is { } meta
                    ? $", \"systemNoteIconName\": \"{meta.Icon}\", \"systemNoteMetadata\": {{\"action\": \"{meta.Action}\"}}"
                    : "";
                return $$"""
                    {"id": "gid://gitlab/{{note.Type}}/{{N(note.Id)}}",
                     "userPermissions": {"adminNote": {{B(note.Admin)}}, "resolveNote": {{B(note.Resolvable)}}},
                     "awardEmoji": {"nodes": [{{awards}}]}{{system}}}
                    """;
            }));
            // With the page seed, a resolved discussion says who resolved it (`stub`) and when.
            string resolver = discussion.Resolved && GitHubStub.SeedsPage
                ? "\"resolvedAt\": \"2026-11-12T16:40:00Z\", \"resolvedBy\": {\"id\": \"gid://gitlab/User/1001\", "
                    + "\"username\": \"stub\", \"name\": \"Stub User\"}, "
                : "";
            return $"{{\"id\": \"gid://gitlab/Discussion/{discussion.Id}\", \"resolved\": {B(discussion.Resolved)}, "
                + resolver + "\"notes\": {\"nodes\": [" + notes + "]}}";
        });
        return (200, $"{{\"data\": {{\"project\": {{\"{(isIssue ? "issue" : "mergeRequest")}\": {{\"id\": \"{itemId}\", "
            + "\"awardEmoji\": {\"nodes\": [" + string.Join(", ", itemAwards) + "]}, \"discussions\": {\"nodes\": ["
            + string.Join(", ", nodes) + "], \"pageInfo\": {\"hasNextPage\": false, \"endCursor\": null}}}}}}");
    }

    /// <summary>GitLab's own note of a push: never a comment. With <c>-HistqStubPageSeed YES</c>, GitLab's real body:
    /// the commit list in HTML and the compare link.</summary>
    private static readonly string SystemNoteBody = !GitHubStub.SeedsPage ? "added 1 commit"
        : $@"added 1 commit\n\n<ul><li>{GitHubStub.HeadSha} - Finish the feature &amp; <code>main</code></li></ul>"
            + @"\n\n[Compare with previous version](/stub/stub/-/merge_requests/1/diffs?diff_id=2)";

    private static readonly string SystemNote = $$"""
        {"id": 850, "type": null, "body": "{{SystemNoteBody}}", "author": {{User}},
         "created_at": "2026-11-12T16:20:00Z", "system": true, "resolvable": false}
        """;

    /// <summary>The ids of diff discussions A and B.</summary>
    private const string ThreadA = "a811a811a811a811a811a811a811a811a811a811";
    private const string ThreadB = "b813b813b813b813b813b813b813b813b813b813";

    /// <summary>Discussion A (root 811 by <c>reviewer</c> on lines 4-6 with <c>stub</c>'s reply 812) or B (root 813 on
    /// line 10), every note <paramref name="resolved"/> as given.</summary>
    private static SeedDiscussion Discussion(string id, bool resolved)
    {
        SeedNote Seed(int noteId, bool own, string body, bool onList, string time) =>
            new(noteId, DiffNote(noteId, own ? User : Reviewer, body, onList, resolved, time), "DiffNote", own, true);
        IReadOnlyList<SeedNote> notes = id == ThreadA
            ?
            [
                Seed(811, own: false, "Could the three steps be one sentence?", onList: true, "14:55"),
                Seed(812, own: true, "I kept the list: it reads better.", onList: true, "16:00"),
            ]
            : [Seed(813, own: false, "Show the output flag in the usage too.", onList: false, "14:57")];
        return new SeedDiscussion(id, false, resolved, notes);
    }

    /// <summary>A note on <c>feature.txt</c> at the head: new lines 4-6 (the numbered list) or new line 10 (the usage
    /// line).</summary>
    private static string DiffNote(int id, string author, string body, bool onList, bool resolved, string time)
    {
        string range = !onList ? ""
            : """, "line_range": {"start": {"type": "new", "old_line": null, "new_line": 4}, "end": {"type": "new", "old_line": null, "new_line": 6}}""";
        string resolver = resolved && GitHubStub.SeedsPage
            ? $" \"resolved_by\": {User}, \"resolved_at\": \"2026-11-12T16:40:00Z\","
            : "";
        return $$$"""
            {"id": {{{N(id)}}}, "type": "DiffNote", "body": "{{{body}}}", "author": {{{author}}},
             "created_at": "2026-11-12T{{{time}}}:00Z", "system": false, "resolvable": true, "resolved": {{{B(resolved)}}},{{{resolver}}}
             "position": {"base_sha": "{{{GitHubStub.BaseSha}}}", "start_sha": "{{{GitHubStub.BaseSha}}}",
              "head_sha": "{{{GitHubStub.HeadSha}}}", "old_path": "feature.txt", "new_path": "feature.txt",
              "position_type": "text", "old_line": null, "new_line": {{{N(onList ? 6 : 10)}}}{{{range}}}}}
            """;
    }

    private static string Commit(string sha, string title, string date) => $$"""
        {"id": "{{sha}}", "short_id": "{{sha[..8]}}", "title": "{{title}}", "message": "{{title}}",
         "author_name": "Stub User", "author_email": "stub@histq.invalid", "authored_date": "{{date}}",
         "web_url": "https://gitlab.com/stub/stub/-/commit/{{sha}}"}
        """;

    /// <summary><c>feature.txt</c>'s diff, the same patch as GitHubStub's files.</summary>
    private const string Diffs = """
        [{"old_path": "feature.txt", "new_path": "feature.txt", "a_mode": "100644", "b_mode": "100644",
          "new_file": false, "renamed_file": false, "deleted_file": false, "generated_file": false,
          "collapsed": false, "too_large": false,
          "diff": "@@ -1,5 +1,14 @@\n # Feature\n-TODO: write the feature\n-old line\n-another old line\n+The feature does three things:\n+\n+1. reads the input\n+2. checks it\n+3. writes the output\n+\n+Usage:\n+\n+    feature --input file\n+\n+See the docs for details.\n+Done.\n End."}]
        """;

    /// <summary>A <c>-HistqGitHubStubFiles</c> file's diff, added with one line.</summary>
    private static string GeneratedDiff(string path) =>
        $$"""{"old_path": "{{path}}", "new_path": "{{path}}", "a_mode": "0", "b_mode": "100644", "new_file": true, "renamed_file": false, "deleted_file": false, "generated_file": false, "collapsed": false, "too_large": false, "diff": "{{GitHubStub.JsonText(GitHubStub.GeneratedHunk)}}"}""";
}
#endif
