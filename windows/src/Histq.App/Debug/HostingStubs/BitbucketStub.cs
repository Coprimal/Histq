#if HISTQ_QA
// QA builds `-HistqGitHubStub YES -HistqHostingStubKind bitbucket`: GitHubStub's data in Bitbucket Cloud's 2.0 shapes,
// for BitbucketCloudClient, answered by GitHubStubHandler on api.bitbucket.org (the only host it serves under that
// kind): user `stub`, open pull request #1 "Add feature" (`feature` into `main` of the same repository, 2 commits, 1
// changed file, approved by `reviewer`, 1 commit status, 2 Code Insights reports) with `reviewer`'s comment, their
// reply and `stub`'s reply to that, two inline threads on `feature.txt` (A on lines 4-6 with `stub`'s reply,
// unresolved; B on line 10, resolved), a deleted comment with `reviewer`'s live reply, then `stub`'s comment (the
// author's uuid against `/2.0/user` makes `stub`'s comments editable and deletable, each a leaf), and open pull request
// #2 "Fix typo" by `reviewer` from the fork `reviewer/stub` with `stub` as its reviewer (Checkout Locally is unavailable
// for it). Heads are abbreviated to 12 hex digits, as Bitbucket gives them. The Mac's writes, kept in memory for the
// next load: on #1's comments a general comment or a reply (`parent`), a new inline comment (`inline`), a resolve or
// reopen of a top-level one, an edit or delete of any comment; #1's tasks (create, state, delete) and its description.
// With `-HistqStubPageSeed YES` #1 has an open task by `reviewer` on comment 806 and a resolved one by `stub`, and its
// "All tasks resolved" merge check fails (blocking).
//
// Differences from the Mac stub (Windows additions, task 14.3; the Mac's routes and data are unchanged):
// - A resolve or reopen is also answered on the inline roots 811 and 813 (the Mac's only on 801 and 805, so a resolve of
//   thread A was its 404), kept like the general ones: `-HistqPrRun stub` resolves thread A.
// - `GET /2.0/user/workspaces/stub/permissions/repositories` answers `write` on stub/stub (the Mac's 404 left the
//   client asking again on every read of a pull request and the description without its pencil).
// - The page's writes on #1, none kept (as GitHub's merge and close: #1 reads open and unreviewed again on the
//   reload): `POST`/`DELETE .../approve` and `.../request-changes` (answered with `stub` as a participant), `POST
//   .../merge` (200 with #1 merged, never the 202 of a merge queue; the strategy must be one of the destination
//   branch's, else 400; the `close_source_branch` sent is kept in <see cref="LastMergeClosedSource"/> for the probe),
//   `POST .../decline` (200 with #1 declined) and the reviewers' `PUT` of #1 (`title` and `reviewers` without
//   `description`, answered with #1). `POST .../pullrequests` creates #3 (from the sent title, source and destination
//   branches and description; kept, with empty lists).
// - The clone picker's `GET /2.0/user/workspaces` (`stub`) and `GET /2.0/repositories/stub`: stub/stub and
//   stub/dotfiles with their https clone link set to the local bare repository of GitHubStub.HostedClones, so no clone
//   picked from the stub can reach the network. BitbucketCloudClient keeps only https links on bitbucket.org, so the
//   picker lists none of them (a Core seam would be needed to list them).
// - `-HistqPRMergeable merged` (GitHubStub's flag) serves #1's own read merged: `merge_commit`, `closed_by` `stub`, its
//   `updated_on` the merge's date (the lists keep it open, as GitHub's stub does), for the merged box.
// - Swift's JSONSerialization reads are System.Text.Json reads (GitHubStub's helpers).
//
// Ported from GitHubStub.swift (BitbucketStub, 2104-2506) at 76522de.
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Histq.Core;

namespace Histq.App;

internal static class BitbucketStub
{
    internal static readonly HostedRepository Repository = new("bitbucket.org", "stub", "stub");

    /// <summary>The host the client's requests go to.</summary>
    internal const string ApiHost = "api.bitbucket.org";

    private const string Repo = "/2.0/repositories/stub/stub";
    private const string Pr1 = Repo + "/pullrequests/1";
    private const string Pr2 = Repo + "/pullrequests/2";
    private const string Pr3 = Repo + "/pullrequests/3";

    /// <summary>The second commit of #1, and #2's head.</summary>
    private const string StartSha = "3333333333333333333333333333333333333333";

    private const string ForkSha = "7777777777777777777777777777777777777777";

    private static readonly object Gate = new();
    private static readonly Writes Written = new();

    private static readonly (int Status, string Body) NotFound =
        (404, """{"type": "error", "error": {"message": "Resource not found"}}""");

    /// <summary>The tab's stub client: BitbucketCloudClient (api.bitbucket.org) with the stub's fake token, through
    /// HostingHttp.Client (the stub's handler once installed).</summary>
    internal static BitbucketCloudClient Client() => new((_, _) => Task.FromResult(GitHubStub.Token));

    /// <summary>The <c>close_source_branch</c> of the last merge of #1 the stub answered (Windows-only, for the
    /// probe); null before one or when it was not sent.</summary>
    internal static bool? LastMergeClosedSource
    {
        get { lock (Gate) return Written.MergeClosedSource; }
    }

    private static string B(bool value) => value ? "true" : "false";

    private static string N(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Short(string sha) => sha[..12];

    /// <summary>The path of <paramref name="url"/>, percent-decoded (the Mac's <c>path(percentEncoded: false)</c>).</summary>
    private static string PathOf(Uri url) => Uri.UnescapeDataString(url.AbsolutePath);

    /// <summary>The status and JSON (or, for a diff, text) body for a request to api.bitbucket.org
    /// (<paramref name="body"/>: the request's).</summary>
    internal static (int Status, string Body) Reply(string method, Uri url, byte[]? body)
    {
        string path = PathOf(url);
        if (method != "GET")
            return Write(method, path, body);
        string? q = GitHubStub.QueryItem(url, "q");
        string head = Short(GitHubStub.HeadSha);
        switch (path)
        {
            case "/2.0/user":
                return (200, User);
            case Repo:
                return (200, """{"uuid": "{r-0001}", "full_name": "stub/stub", "name": "stub", "is_private": true, "mainbranch": {"name": "main"}}""");
            case "/2.0/workspaces/stub/members":
                return Page($$"""{"user": {{User}}}""", $$"""{"user": {{Reviewer}}}""");
            // Windows-only: the token's user may write to stub/stub.
            case "/2.0/user/workspaces/stub/permissions/repositories":
                return Page($$"""{"type": "repository_permission", "permission": "write", "user": {{User}}, "repository": {{RepositoryRef("r-0001", "stub/stub")}}}""");
            // Windows-only: the clone picker's lists.
            case "/2.0/user/workspaces":
                return Page("""{"type": "workspace_access", "workspace": {"type": "workspace", "slug": "stub", "name": "Stub"}}""");
            case "/2.0/repositories/stub":
                return Page(CloneRepository("r-0001", "stub"), CloneRepository("r-0003", "dotfiles"));
            // All open has #1 and #2; `stub` opened #1 and is asked to review #2.
            case Repo + "/pullrequests":
                if (q?.StartsWith("author.uuid", StringComparison.Ordinal) == true)
                    return Page(PullRequest(1));
                if (q?.StartsWith("reviewers.uuid", StringComparison.Ordinal) == true)
                    return Page(PullRequest(2));
                return Page(PullRequest(1), PullRequest(2));
            // Windows: `-HistqPRMergeable merged` serves #1 merged here (its merge commit, closer and date; the lists
            // keep it open, as GitHub's stub does).
            case Pr1:
                return (200, PullRequest(1, GitHubStub.IsMerged ? "MERGED" : "OPEN"));
            case Pr2:
                return (200, PullRequest(2));
            case Pr3:
                return Created3() is null ? NotFound : (200, PullRequest(3));
            case Pr1 + "/comments":
                return Page(Comments());
            // Bitbucket lists a pull request's commits newest first.
            case Pr1 + "/commits":
                return Page(
                    Commit(GitHubStub.HeadSha, "Finish the feature", "2026-11-12T16:20:00", StartSha),
                    Commit(StartSha, "Start the feature", "2026-11-10T08:50:00", GitHubStub.BaseSha));
            case Pr1 + "/diff":
                return (200, Diff + GitHubStub.GeneratedGitDiff(1));
            // #1's history: opened at the first commit, updated with the second, approved by `reviewer`.
            case Pr1 + "/activity":
                return Page(
                    ActivityUpdate("2026-11-10T09:00:00", StartSha, reviewers: false),
                    ActivityUpdate("2026-11-10T09:02:00", StartSha, addsReviewer: true),
                    $$"""{"approval": {"date": "2026-11-12T15:00:00.000000+00:00", "user": {{Reviewer}} } }""",
                    ActivityUpdate("2026-11-12T13:20:00", GitHubStub.HeadSha));
            case Pr1 + "/tasks":
                return Page(Tasks());
            case Pr1 + "/mergeability/checks":
                return Page(
                    """{"type": "git_mergeability_check", "status": "PASSED", "required": true, "blocking": false}""",
                    """{"type": "current_user_permission_check", "status": "PASSED", "required": true}""",
                    """{"type": "standard_merge_check", "name": "1+ approval", "status": "PASSED", "required": true}""",
                    $$"""{"type": "standard_merge_check", "name": "All tasks resolved", "status": "{{(GitHubStub.SeedsPage ? "FAILED" : "PASSED")}}", "required": true, "blocking": {{B(GitHubStub.SeedsPage)}}}""");
            case Pr2 + "/comments" or Pr2 + "/activity" or Pr2 + "/tasks" or Pr2 + "/mergeability/checks":
                return Page();
            case Pr2 + "/commits":
                return Page(Commit(ForkSha, "Fix a typo", "2026-11-13T09:00:00", GitHubStub.BaseSha));
            case Pr2 + "/diff":
                return (200, "");
            // Windows-only: the created #3's lists.
            case Pr3 + "/comments" or Pr3 + "/activity" or Pr3 + "/tasks" or Pr3 + "/mergeability/checks" or Pr3 + "/commits":
                return Created3() is null ? NotFound : Page();
            case Pr3 + "/diff":
                return Created3() is null ? NotFound : (200, "");
        }

        if (path == $"{Repo}/commit/{head}/statuses")
        {
            return Page("""
                {"key": "build", "name": "build", "state": "SUCCESSFUL",
                 "url": "https://bitbucket.org/stub/stub/pipelines/results/901",
                 "created_on": "2026-11-12T16:31:00.000000+00:00", "updated_on": "2026-11-12T16:35:00.000000+00:00"}
                """);
        }

        if (path.StartsWith(Repo + "/commit/", StringComparison.Ordinal) && path.EndsWith("/statuses", StringComparison.Ordinal))
            return Page();
        // The head's Code Insights reports: a passed scan with its page, a failed coverage report without one.
        if (path == $"{Repo}/commit/{head}/reports")
        {
            return Page(
                """{"uuid": "{rep-1}", "title": "Security scan", "result": "PASSED", "report_type": "SECURITY", "reporter": "Scanner", "link": "https://scanner.example/reports/1"}""",
                """{"uuid": "{rep-2}", "title": "Coverage", "result": "FAILED", "report_type": "COVERAGE", "reporter": "Coverage bot"}""");
        }

        if (path.StartsWith(Repo + "/commit/", StringComparison.Ordinal) && path.EndsWith("/reports", StringComparison.Ordinal))
            return Page();
        return NotFound;
    }

    /// <summary>#1's comments: a general thread two replies deep, the inline threads, a deleted comment kept for its
    /// reply, and <c>stub</c>'s comment after the threads, so they sit between general comments by time; then this run's
    /// comments, and its edits and deletions (a deleted comment stays in the list, <c>deleted: true</c>, as Bitbucket
    /// keeps it). With <c>-HistqPRStubComments</c> the general ones are the generated comments instead.</summary>
    private static List<string> Comments()
    {
        HashSet<int> resolved;
        List<string> written;
        Dictionary<int, string> edits;
        HashSet<int> deleted;
        bool reopened813;
        lock (Gate)
        {
            reopened813 = Written.ReopenedSeeds.Contains(813);
            resolved = [.. Written.Resolved];
            written = [.. Written.Comments];
            edits = new Dictionary<int, string>(Written.Edits);
            deleted = [.. Written.Deleted];
        }

        string[] inline =
        [
            Comment(811, Reviewer, "Could the three steps be one sentence?", "14:55",
                inline: """{"path": "feature.txt", "from": null, "to": 6, "start_from": null, "start_to": 4}""",
                resolved: resolved.Contains(811)),
            Comment(812, User, "I kept the list: it reads better.", "16:00", parent: 811,
                inline: """{"path": "feature.txt", "from": null, "to": 6}"""),
            // Windows: B's resolution follows a reopen (the Mac's stays resolved).
            Comment(813, Reviewer, "Show the output flag in the usage too.", "14:57",
                inline: """{"path": "feature.txt", "from": null, "to": 10}""",
                resolved: !reopened813),
        ];
        List<string> comments = GeneratedComments is { } generated
            ? [.. generated, .. inline, .. written]
            :
            [
                Comment(801, Reviewer, "Nice work.", "14:00", resolved: resolved.Contains(801)),
                Comment(806, Reviewer, "One more thing: a test for an empty input?", "14:10", parent: 801),
                Comment(807, User, "Added one in the second commit.", "14:20", parent: 806),
                .. inline,
                Comment(809, Reviewer, "", "15:00", deleted: true),
                Comment(810, Reviewer, "The link I removed is in the docs now.", "15:05", parent: 809),
                Comment(805, User, "Rebased on main; the usage is in the readme too.", "15:30", resolved: resolved.Contains(805)),
                .. written,
            ];
        if (edits.Count == 0 && deleted.Count == 0)
            return comments;
        return [.. comments.Select(json =>
        {
            if (JsonNode.Parse(json) is not JsonObject comment || comment["id"]?.GetValue<int>() is not { } id)
                return json;
            if (deleted.Contains(id))
            {
                comment["deleted"] = true;
                comment["content"] = new JsonObject { ["raw"] = "", ["markup"] = "markdown", ["html"] = "" };
            }
            else if (edits.TryGetValue(id, out string? raw))
            {
                comment["content"] = new JsonObject
                {
                    ["raw"] = raw,
                    ["markup"] = "markdown",
                    ["html"] = $"<p>{GitHubStub.Escape(raw)}</p>",
                };
            }
            else
            {
                return json;
            }

            return comment.ToJsonString();
        })];
    }

    /// <summary><c>-HistqPRStubComments &lt;n&gt;</c>: #1's general comments are n generated ones (GitHubStub's, in
    /// Markdown with their HTML, at the same times), <c>reviewer</c>'s and <c>stub</c>'s by turns; null without the
    /// flag.</summary>
    private static List<string>? GeneratedComments => LazyGenerated.Value;


    /// <summary>What this run wrote on #1: its new general and inline comments (JSON, in order), the top-level ones it
    /// resolved (and, Windows, the seeded resolved roots it reopened), the comments it edited (their new raw body) or
    /// deleted, its tasks with their states and deletions, the last merge's close_source_branch and the created
    /// #3.</summary>
    private sealed class Writes
    {
        public int NextId = 900;
        public readonly List<string> Comments = [];
        public readonly HashSet<int> Resolved = [];
        public readonly HashSet<int> ReopenedSeeds = [];
        public readonly Dictionary<int, string> Edits = [];
        public readonly HashSet<int> Deleted = [];
        public readonly List<(int Id, string Body)> Tasks = [];
        public readonly Dictionary<int, bool> TaskStates = [];
        public readonly HashSet<int> DeletedTasks = [];
        public bool? MergeClosedSource;
        public (string Title, string Source, string Destination, string Description)? Created;
    }

    private static (string Title, string Source, string Destination, string Description)? Created3()
    {
        lock (Gate)
            return Written.Created;
    }

    /// <summary>The writes. The Mac's on #1: its description (<c>PUT</c> with title and reviewers sent back), its tasks,
    /// comment edits and deletes, a new general comment or reply, a new inline comment, a resolve or reopen. Windows
    /// additions (see the header): resolve on the inline roots, approve and request changes, merge, decline, the
    /// reviewers' <c>PUT</c> and the create of #3. Anything else is 404.</summary>
    private static (int Status, string Body) Write(string method, string path, byte[]? body)
    {
        JsonObject json = GitHubStub.Object(body) ?? [];
        string? raw = GitHubStub.Str(GitHubStub.Child(json, "content"), "raw");
        // #1's description (`PUT` with its title and reviewers sent back), kept for the next load.
        if (method == "PUT" && path == Pr1 && GitHubStub.Str(json, "description") is { } text
            && GitHubStub.Str(json, "title") is not null && json["reviewers"] is JsonArray)
        {
            GitHubStub.EditDescription("pr1", text);
            return (200, PullRequest(1));
        }

        // Windows: the reviewers' `PUT` (title and reviewers, no description), answered with #1, not kept.
        if (method == "PUT" && path == Pr1 && GitHubStub.Str(json, "title") is not null && json["reviewers"] is JsonArray
            && !json.ContainsKey("description"))
        {
            return (200, PullRequest(1));
        }

        // #1's tasks: a new one (`content.raw`), a state (`PUT`, `state`) or a delete of a listed one.
        if (method == "POST" && path == Pr1 + "/tasks" && raw is not null)
        {
            int id;
            lock (Gate)
            {
                id = ++Written.NextId;
                Written.Tasks.Add((id, raw));
            }

            return (201, Tasks().FirstOrDefault(task => task.StartsWith($"{{\"id\": {N(id)},", StringComparison.Ordinal)) ?? "{}");
        }

        if (method is "PUT" or "DELETE" && path.StartsWith(Pr1 + "/tasks/", StringComparison.Ordinal)
            && int.TryParse(path[(Pr1.Length + "/tasks/".Length)..], NumberStyles.None, CultureInfo.InvariantCulture, out int taskId)
            && Tasks().FirstOrDefault(task => task.StartsWith($"{{\"id\": {N(taskId)},", StringComparison.Ordinal)) is not null)
        {
            if (method == "DELETE")
            {
                lock (Gate)
                    Written.DeletedTasks.Add(taskId);
                return (204, "");
            }

            if (GitHubStub.Str(json, "state") is not { } state)
                return NotFound;
            lock (Gate)
                Written.TaskStates[taskId] = state == "RESOLVED";
            return (200, Tasks().FirstOrDefault(task => task.StartsWith($"{{\"id\": {N(taskId)},", StringComparison.Ordinal)) ?? "{}");
        }

        if (method is "PUT" or "DELETE" && path.StartsWith(Pr1 + "/comments/", StringComparison.Ordinal)
            && int.TryParse(path[(Pr1.Length + "/comments/".Length)..], NumberStyles.None, CultureInfo.InvariantCulture, out int commentId))
        {
            return EditOrDelete(method, commentId, raw);
        }

        if (method == "POST" && path == Pr1 + "/comments" && !json.ContainsKey("inline") && raw is not null)
        {
            int? parent = GitHubStub.Int(GitHubStub.Child(json, "parent"), "id");
            string created;
            lock (Gate)
            {
                int id = ++Written.NextId;
                string time = "17:" + Math.Min(id - 900, 59).ToString("00", CultureInfo.InvariantCulture);
                created = Comment(id, User, GitHubStub.JsonText(raw), time, parent: parent,
                    html: GitHubStub.JsonText($"<p>{GitHubStub.Escape(raw)}</p>"));
                Written.Comments.Add(created);
            }

            return (201, created);
        }

        // A new inline comment: `inline` as sent (`path`, `to` new side or `from` old side, `start_to`/`start_from`).
        if (method == "POST" && path == Pr1 + "/comments" && GitHubStub.Child(json, "inline") is { } inlineJson
            && raw is { Length: > 0 } && GitHubStub.Str(inlineJson, "path") is { Length: > 0 }
            && (GitHubStub.Int(inlineJson, "to") is not null || GitHubStub.Int(inlineJson, "from") is not null))
        {
            string inline = Sorted(inlineJson);
            string created;
            lock (Gate)
            {
                int id = ++Written.NextId;
                string time = "17:" + Math.Min(id - 900, 59).ToString("00", CultureInfo.InvariantCulture);
                created = Comment(id, User, GitHubStub.JsonText(raw), time, inline: inline,
                    html: GitHubStub.JsonText($"<p>{GitHubStub.Escape(raw)}</p>"));
                Written.Comments.Add(created);
            }

            return (201, created);
        }

        if (WindowsWrite(method, path, json) is { } answered)
            return answered;

        // A resolve or reopen of a top-level comment: the Mac's 801 and 805, and (Windows) the inline roots 811 and 813.
        int[] roots = [801, 805, 811, 813];
        string[] parts = path.Split('/');
        if (!path.StartsWith(Pr1 + "/comments/", StringComparison.Ordinal) || !path.EndsWith("/resolve", StringComparison.Ordinal)
            || parts.Length < 2
            || !int.TryParse(parts[^2], NumberStyles.None, CultureInfo.InvariantCulture, out int root) || !roots.Contains(root))
        {
            return NotFound;
        }

        switch (method)
        {
            case "POST":
                lock (Gate)
                {
                    Written.Resolved.Add(root);
                    Written.ReopenedSeeds.Remove(root);
                }

                return (200, $$"""{"type": "comment_resolution", "user": {{User}}, "created_on": "2026-11-12T17:00:00.000000+00:00"}""");
            case "DELETE":
                lock (Gate)
                {
                    Written.Resolved.Remove(root);
                    if (root == 813)
                        Written.ReopenedSeeds.Add(root);
                }

                return (204, "");
            default:
                return NotFound;
        }
    }

    /// <summary>The Windows-only writes on #1 (none kept) and the create of #3; null for any other request.</summary>
    private static (int Status, string Body)? WindowsWrite(string method, string path, JsonObject json)
    {
        switch (method, path)
        {
            case ("POST", Pr1 + "/approve"):
                return (200, Participant("approved", approved: true));
            case ("POST", Pr1 + "/request-changes"):
                return (200, Participant("changes_requested", approved: false));
            case ("DELETE", Pr1 + "/approve") or ("DELETE", Pr1 + "/request-changes"):
                return (204, "");
            case ("POST", Pr1 + "/merge"):
            {
                string? strategy = GitHubStub.Str(json, "merge_strategy");
                if (strategy is not null && !MergeStrategies.Contains(strategy, StringComparer.Ordinal))
                    return (400, """{"type": "error", "error": {"message": "This merge strategy is not allowed on the destination branch."}}""");
                lock (Gate)
                    Written.MergeClosedSource = json["close_source_branch"] is JsonValue value && value.TryGetValue(out bool closes) ? closes : (bool?)null;
                return (200, PullRequest(1, "MERGED"));
            }

            case ("POST", Pr1 + "/decline"):
                return (200, PullRequest(1, "DECLINED"));
            case ("POST", Repo + "/pullrequests"):
            {
                string? title = GitHubStub.Str(json, "title");
                string? source = GitHubStub.Str(GitHubStub.Child(GitHubStub.Child(json, "source"), "branch"), "name");
                string destination = GitHubStub.Str(GitHubStub.Child(GitHubStub.Child(json, "destination"), "branch"), "name") ?? "main";
                if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(source))
                    return (400, """{"type": "error", "error": {"message": "title and source.branch.name are required"}}""");
                lock (Gate)
                    Written.Created = (title, source, destination, GitHubStub.Str(json, "description") ?? "");
                return (201, PullRequest(3));
            }

            default:
                return null;
        }
    }

    /// <summary><c>PUT</c> (<c>content.raw</c>) or <c>DELETE</c> of #1's comment <paramref name="id"/>, kept for the next
    /// load; a deleted or unknown one is 404.</summary>
    private static (int Status, string Body) EditOrDelete(string method, int id, string? raw)
    {
        static JsonObject? Parsed(string comment) => JsonNode.Parse(comment) as JsonObject;
        static int? Id(JsonObject? comment) =>
            comment?["id"] is JsonValue value && value.TryGetValue(out int number) ? number : null;

        List<string> comments = Comments();
        if (!comments.Any(each => Parsed(each) is { } comment && Id(comment) == id
                && comment["deleted"] is JsonValue deleted && deleted.TryGetValue(out bool isDeleted) && !isDeleted))
        {
            return NotFound;
        }

        if (method == "DELETE")
        {
            lock (Gate)
                Written.Deleted.Add(id);
            return (204, "");
        }

        if (raw is null)
            return (400, """{"type": "error", "error": {"message": "content.raw is missing"}}""");
        lock (Gate)
            Written.Edits[id] = raw;
        return Comments().FirstOrDefault(each => Id(Parsed(each)) == id) is { } edited ? (200, edited) : NotFound;
    }

    /// <summary>A JSON object's text with its keys sorted (the Mac's <c>.sortedKeys</c>).</summary>
    private static string Sorted(JsonObject json)
    {
        var sorted = new JsonObject();
        foreach ((string key, JsonNode? value) in json.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            sorted[key] = value?.DeepClone();
        return sorted.ToJsonString();
    }

    /// <summary>A list page without a <c>next</c>.</summary>
    private static (int Status, string Body) Page(params IEnumerable<string> values) =>
        (200, $$"""{"pagelen": 50, "values": [{{string.Join(", ", values)}}]}""");

    private static string Account(string uuid, string nickname, string name) => $$"""
        {"type": "user", "uuid": "{{{uuid}}}", "nickname": "{{nickname}}", "display_name": "{{name}}",
         "links": {"html": {"href": "https://bitbucket.org/{{uuid}}/"},
                   "avatar": {"href": "https://bitbucket.org/account/{{nickname}}/avatar/"} } }
        """;

    private static readonly string User = Account("u-1001", "stub", "Stub User");
    private static readonly string Reviewer = Account("u-1002", "reviewer", "Reviewer");

    // After User and Reviewer: static fields are initialized in order.
    private static readonly Lazy<List<string>?> LazyGenerated = new(() => GitHubStub.GeneratedCount is { } count
        ? [.. Enumerable.Range(0, count).Select(index =>
        {
            string markdown = GitHubStub.GeneratedMarkdown(index);
            string html = MarkdownHtml.Html(markdown);
            return Comment(10_000 + index, index % 2 == 0 ? Reviewer : User, GitHubStub.JsonText(markdown),
                GitHubStub.GeneratedTime(index), html: GitHubStub.JsonText(html));
        })]
        : null);

    private static string RepositoryRef(string uuid, string fullName) =>
        $$"""{"type": "repository", "uuid": "{{{uuid}}}", "full_name": "{{fullName}}", "name": "stub"}""";

    /// <summary>Windows-only: a repository of <c>stub</c>'s workspace for the clone picker, its https clone link the
    /// local bare repository under GitHubStub.HostedClones.</summary>
    private static string CloneRepository(string uuid, string name) => $$"""
        {"type": "repository", "uuid": "{{{uuid}}}", "full_name": "stub/{{name}}", "name": "{{name}}", "is_private": true,
         "mainbranch": {"name": "main"},
         "links": {"clone": [{"name": "https", "href": "{{GitHubStub.JsonText($@"{GitHubStub.HostedClones}\stub\{name}.git")}}"}]} }
        """;

    /// <summary>The destination branch's strategies, the default first.</summary>
    private static readonly string[] MergeStrategies = ["merge_commit", "squash", "fast_forward"];

    /// <summary>Windows-only: <c>stub</c> as a participant after an approve or a request for changes.</summary>
    private static string Participant(string state, bool approved) => $$"""
        {"type": "participant", "user": {{User}}, "role": "PARTICIPANT", "approved": {{B(approved)}}, "state": "{{state}}",
         "participated_on": "2026-11-12T17:00:00.000000+00:00"}
        """;

    /// <summary>
    /// #1 (from <c>feature</c> of this repository, by <c>stub</c>, approved by <c>reviewer</c>) or #2 (from <c>typo</c>
    /// of the fork <c>reviewer/stub</c>, by <c>reviewer</c>, <c>stub</c> asked to review); Windows: #1 in
    /// <paramref name="state"/> (a merge's answer with its merge commit and closer, or a decline's), and #3 as this
    /// run's create made it.
    /// </summary>
    private static string PullRequest(int id, string state = "OPEN")
    {
        bool fork = id == 2;
        var created = id == 3 ? Created3() : null;
        string title = created?.Title is { } made ? GitHubStub.JsonText(made) : fork ? "Fix typo" : "Add feature";
        string? edited = fork || id == 3 ? null : GitHubStub.EditedDescription("pr1");
        string bodyText = created is { } c ? GitHubStub.JsonText(c.Description)
            : edited is not null ? GitHubStub.JsonText(edited)
            : fork ? "Fixes a typo in the readme." : "Adds the feature branch's work.";
        string html = edited is not null ? GitHubStub.JsonText(GitHubStub.Escape(edited)) : bodyText;
        string head = Short(fork ? ForkSha : GitHubStub.HeadSha);
        string source = fork ? RepositoryRef("r-0002", "reviewer/stub") : RepositoryRef("r-0001", "stub/stub");
        string sourceBranch = created is { } made3 ? GitHubStub.JsonText(made3.Source) : fork ? "typo" : "feature";
        string destinationBranch = created is { } made4 ? GitHubStub.JsonText(made4.Destination) : "main";
        string participants = fork || id == 3 ? "" : $$"""
            {"type": "participant", "user": {{Reviewer}}, "role": "REVIEWER", "approved": true, "state": "approved",
             "participated_on": "2026-11-12T15:00:00.000000+00:00"}
            """;
        string closed = state switch
        {
            "MERGED" => $$""", "merge_commit": {"hash": "{{Short(GitHubStub.BaseSha.Replace('2', '9'))}}"}, "closed_by": {{User}}""",
            "DECLINED" => $$""", "closed_by": {{User}}""",
            _ => "",
        };
        return $$"""
            {"type": "pullrequest", "id": {{N(id)}}, "title": "{{title}}", "state": "{{state}}",
             "draft": {{B(GitHubStub.ServesDraft && !fork && id != 3)}},
             "author": {{(fork ? Reviewer : User)}},
             "summary": {"raw": "{{bodyText}}", "markup": "markdown", "html": "<p>{{html}}</p>"},
             "rendered": {"description": {"raw": "{{bodyText}}", "markup": "markdown", "html": "<p>{{html}}</p>"} },
             "source": {"branch": {"name": "{{sourceBranch}}"}, "commit": {"hash": "{{head}}"},
                        "repository": {{source}}},
             "destination": {"branch": {"name": "{{destinationBranch}}", "merge_strategies": ["merge_commit", "squash", "fast_forward"],
                                        "default_merge_strategy": "merge_commit"},
                             "commit": {"hash": "{{Short(GitHubStub.BaseSha)}}"},
                             "repository": {{RepositoryRef("r-0001", "stub/stub")}} },
             "reviewers": [{{(fork ? User : id == 3 ? "" : Reviewer)}}], "participants": [{{participants}}],
             "close_source_branch": {{B(!fork)}}, "task_count": {{N(fork || id == 3 || !GitHubStub.SeedsPage ? 0 : 1)}},
             "comment_count": {{N(fork || id == 3 ? 0 : 8)}}, "created_on": "2026-11-1{{(fork ? 3 : 0)}}T09:00:00.000000+00:00",
             "updated_on": "2026-11-1{{(fork ? 3 : 2)}}T16:30:00.000000+00:00"{{closed}},
             "links": {"html": {"href": "https://bitbucket.org/stub/stub/pull-requests/{{N(id)}}"} } }
            """;
    }

    /// <summary>A comment at <paramref name="time"/> on 2026-11-12: global, inline (<paramref name="inline"/>), a reply
    /// (<paramref name="parent"/>), a resolved thread's root, or deleted (Bitbucket keeps it in the list,
    /// <c>deleted: true</c>). <paramref name="body"/> (and <paramref name="html"/>, else <c>&lt;p&gt;body&lt;/p&gt;</c>)
    /// go in as JSON text (GitHubStub.JsonText for a written one).</summary>
    private static string Comment(
        int id, string author, string body, string time, int? parent = null, string? inline = null,
        bool resolved = false, bool deleted = false, string? html = null)
    {
        string extra = (parent is { } p ? $$""", "parent": {"id": {{N(p)}}}""" : "")
            + (inline is not null ? $", \"inline\": {inline}" : "")
            + (resolved ? $$""", "resolution": {"user": {{User}}, "created_on": "2026-11-12T16:10:00.000000+00:00"}""" : "");
        string shownHtml = html ?? (body.Length == 0 ? "" : $"<p>{body}</p>");
        return $$"""
            {"type": "pullrequest_comment", "id": {{N(id)}}, "content": {"raw": "{{body}}", "markup": "markdown",
             "html": "{{shownHtml}}"}, "user": {{author}}, "deleted": {{B(deleted)}},
             "pending": false,
             "created_on": "2026-11-12T{{time}}:00.000000+00:00",
             "links": {"html": {"href": "https://bitbucket.org/stub/stub/pull-requests/1#comment-{{N(id)}}"} }{{extra}} }
            """;
    }

    /// <summary>An <c>/activity</c> update: #1 by <c>stub</c> at <paramref name="date"/> with its source at
    /// <paramref name="head"/>, <c>reviewer</c> among its reviewers unless <paramref name="reviewers"/> is false;
    /// <paramref name="addsReviewer"/>: its <c>changes</c> say it added <c>reviewer</c>.</summary>
    private static string ActivityUpdate(string date, string head, bool reviewers = true, bool addsReviewer = false) =>
        $"{{\"update\": {{\"date\": \"{date}.000000+00:00\", \"state\": \"OPEN\", \"title\": \"Add feature\", "
        + $"\"description\": \"Adds the feature branch's work.\", \"author\": {User}, "
        + $"\"source\": {{\"branch\": {{\"name\": \"feature\"}}, \"commit\": {{\"hash\": \"{Short(head)}\"}}}}, "
        + $"\"reviewers\": [{(reviewers ? Reviewer : "")}]"
        + (addsReviewer ? $", \"changes\": {{\"reviewers\": {{\"added\": [{Reviewer}]}}}}" : "") + "}}";

    /// <summary>#1's tasks: with <c>-HistqStubPageSeed YES</c> an open one by <c>reviewer</c> on comment 806 and a
    /// resolved one by <c>stub</c>; then this run's, each as last written, the deleted ones left out.</summary>
    private static List<string> Tasks()
    {
        List<(int Id, string Body)> tasks;
        Dictionary<int, bool> states;
        HashSet<int> deleted;
        lock (Gate)
        {
            tasks = [.. Written.Tasks];
            states = new Dictionary<int, bool>(Written.TaskStates);
            deleted = [.. Written.DeletedTasks];
        }

        (int Id, string Body, bool Resolved, string By, int? Comment)[] seeded = GitHubStub.SeedsPage
            ? [(701, "Add a test for an empty input", false, Reviewer, 806), (702, "Update the readme", true, User, null)]
            : [];
        return [.. seeded.Concat(tasks.Select(task => (task.Id, task.Body, false, User, (int?)null)))
            .Where(task => !deleted.Contains(task.Item1))
            .Select(task =>
            {
                (int id, string text, bool seededResolved, string by, int? comment) = task;
                bool resolved = states.TryGetValue(id, out bool written) ? written : seededResolved;
                return $"{{\"id\": {N(id)}, \"content\": {{\"raw\": \"{GitHubStub.JsonText(text)}\"}}, "
                    + $"\"state\": \"{(resolved ? "RESOLVED" : "UNRESOLVED")}\", \"creator\": {by}, "
                    + "\"created_on\": \"2026-11-12T15:10:00.000000+00:00\""
                    + (resolved ? $$""", "resolved_on": "2026-11-12T15:40:00.000000+00:00", "resolved_by": {{User}}""" : "")
                    + (comment is { } on ? $$""", "comment": {"id": {{N(on)}}}""" : "") + "}";
            })];
    }

    private static string Commit(string sha, string message, string date, string parent) => $$"""
        {"type": "commit", "hash": "{{sha}}", "message": "{{message}}", "date": "{{date}}+00:00",
         "author": {"raw": "Stub User <stub@histq.invalid>", "user": {{User}}}, "parents": [{"hash": "{{parent}}"}],
         "links": {"html": {"href": "https://bitbucket.org/stub/stub/commits/{{sha}}"} } }
        """;

    /// <summary><c>feature.txt</c>'s diff, the same patch as GitHubStub's <c>files</c>, as the git diff Bitbucket
    /// serves. Joined from lines: a line that starts with <c>#</c> in a raw string reads as a directive where
    /// <c>HISTQ_QA</c> is off.</summary>
    internal static readonly string Diff = string.Join("\n",
    [
        "diff --git a/feature.txt b/feature.txt",
        "index 2222222..4444444 100644",
        "--- a/feature.txt",
        "+++ b/feature.txt",
        "@@ -1,5 +1,14 @@",
        " # Feature",
        "-TODO: write the feature",
        "-old line",
        "-another old line",
        "+The feature does three things:",
        "+",
        "+1. reads the input",
        "+2. checks it",
        "+3. writes the output",
        "+",
        "+Usage:",
        "+",
        "+    feature --input file",
        "+",
        "+See the docs for details.",
        "+Done.",
        " End.",
        "",
    ]);
}
#endif
