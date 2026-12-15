#if HISTQ_QA
// QA builds `-HistqGitHubStub YES -HistqHostingStubKind bbdc`: Bitbucket Data Center's REST 1.0 shapes (10.4) through
// BitbucketDCClient, the repository `PROJ/repo` of `bitbucket.example.com` under the context path `/bitbucket`, answered
// by GitHubStubHandler on that host only (with `X-AUSERNAME: stub` on every answer, as Data Center names the token's
// user). `stub` and `reviewer`, open #1 "Add feature" (`feature` into `main`, by `stub`, approved by `reviewer`, two
// commits, `feature.txt`'s diff, one successful build) with a general thread two replies deep, `stub`'s general
// comment, an open inline thread with `stub`'s reply and a resolved one, open #2 "Fix typo" from `reviewer`'s fork with
// `stub` asked to review, the repository's strategies, default branch and readers, and `/repos` (`PROJ/repo`,
// `~STUB/notes`). #1's comment writes are kept in memory for the run (the Mac's: a comment, a reply at any depth, a new
// inline thread, a resolve or reopen of a root, an edit or delete of `stub`'s own, each with Data Center's version
// checks), and so is its description. With `-HistqStubPageSeed YES` #1 has the Data Center page's extras: `tester`
// asking for changes too (`NEEDS_WORK`, a `REVIEWED` activity), a `RESCOPED` activity adding the second commit, two
// tasks (`blocker-comments`: one open by `reviewer` on comment 806, one resolved by `stub`), a merge veto, and the
// strategies Merge commit, Fast-forward (the default) and Squash.
//
// Differences from the Mac stub (Windows additions, task 14.3; the Mac's routes and data are unchanged otherwise):
// - #1's tasks are writable and kept: `POST .../blocker-comments` (`text`), `GET`/`PUT`/`DELETE
//   .../blocker-comments/<id>` (the `PUT` sets `state` and the `DELETE` takes `?version=N`, each with the task's current
//   version, else Data Center's 409); the list holds the seeded ones (`-HistqStubPageSeed YES` only, as on the Mac) and
//   this run's.
// - The page's writes on #1, none kept (as GitHub's merge and close: #1 reads open again on the reload), each with #1's
//   current version where Data Center asks for one (else 409): `PUT .../participants/stub` (`APPROVED` or
//   `NEEDS_WORK`, answered with `stub` as a participant), `POST .../merge?version=N` (`strategyId` one of the
//   repository's enabled strategies, else 409; answered with #1 merged), the source branch's delete after a merge
//   (`DELETE /bitbucket/rest/branch-utils/latest/projects/PROJ/repos/repo/branches`, 204, counted in
//   <see cref="BranchDeletes"/> for the probe), `POST .../decline` and `.../reopen` (`?version=N`, answered with #1
//   declined or open) and the reviewers' `PUT` of #1 (its description unchanged; answered with #1, nothing kept: a `PUT`
//   that changes the description is the Mac's edit). `POST .../pull-requests` creates #3 (from the sent title, refs and
//   description; kept, with empty lists).
// - `/repos` (the clone picker) gives each repository's `http` clone link as the local bare repository of
//   GitHubStub.HostedClones (the Mac's https://bitbucket.example.com/bitbucket/scm/... links), so no clone picked from
//   the stub can reach the network. BitbucketDCClient keeps only https links on this host, so the picker lists none of
//   them (a Core seam would be needed to list them).
// - The Mac's `shared` client reads `currentUser()` once in a task; here <see cref="Client"/> does the same once, for
//   the Draft capability (HostingStore's version read is bypassed under the stub).
// - `-HistqPRMergeable merged` (GitHubStub's flag) serves #1's own read merged, with its `closedDate` (the lists keep it
//   open, as GitHub's stub does), for the merged box.
// - Swift's JSONSerialization reads are System.Text.Json reads (GitHubStub's helpers).
//
// Ported from GitHubStub.swift (BitbucketDCStub, 2508-2890) at 76522de.
using System.Globalization;
using System.Text.Json.Nodes;
using Histq.Core;

namespace Histq.App;

internal static class BitbucketDCStub
{
    internal static readonly HostedRepository Repository = new("bitbucket.example.com", ["PROJ", "repo"]);

    /// <summary>The token's user, in <c>X-AUSERNAME</c> on every answer.</summary>
    internal const string Username = "stub";

    private const string Api = "/bitbucket/rest/api/latest";
    private const string Repo = Api + "/projects/PROJ/repos/repo";
    private const string Pr1 = Repo + "/pull-requests/1";
    private const string Pr2 = Repo + "/pull-requests/2";
    private const string Pr3 = Repo + "/pull-requests/3";
    private const string BranchUtils = "/bitbucket/rest/branch-utils/latest/projects/PROJ/repos/repo/branches";

    /// <summary>The second commit of #1, and #2's head.</summary>
    private const string StartSha = "3333333333333333333333333333333333333333";

    private const string ForkSha = "7777777777777777777777777777777777777777";

    private static readonly object Gate = new();
    private static readonly Store Notes = new();

    private static readonly (int Status, string Body) NotFound =
        (404, """{"errors": [{"context": null, "message": "Not found", "exceptionName": "com.atlassian.bitbucket.ServiceException"}]}""");

    private static readonly Lazy<BitbucketDCClient> Shared = new(() =>
    {
        var client = new BitbucketDCClient((_, _) => Task.FromResult(GitHubStub.Token), Repository.Host, "bitbucket");
        // One read of the version (the Draft switch needs it), as the Mac's shared client and HostingStore's makeClient.
        _ = Task.Run(async () =>
        {
            try
            {
                await client.CurrentUserAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is HostingError or HttpRequestException or OperationCanceledException)
            {
            }
        });
        return client;
    });

    /// <summary>The tab's stub client: one BitbucketDCClient for the run (bitbucket.example.com under
    /// <c>/bitbucket</c>, the stub's fake token, through HostingHttp.Client: the stub's handler once installed), its
    /// version read once.</summary>
    internal static BitbucketDCClient Client() => Shared.Value;

    /// <summary>How many source branch deletes after a merge the stub answered (Windows-only, for the probe).</summary>
    internal static int BranchDeletes
    {
        get { lock (Gate) return Notes.BranchDeletes; }
    }

    private static string B(bool value) => value ? "true" : "false";

    private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The status and JSON (or, for a diff, text) body for a request to the Data Center host.</summary>
    internal static (int Status, string Body) Reply(string method, Uri url, byte[]? body)
    {
        string path = Uri.UnescapeDataString(url.AbsolutePath);
        string? version = GitHubStub.QueryItem(url, "version");
        if (method != "GET")
            return Write(method, path, body, version);
        switch (path)
        {
            case Api + "/application-properties":
                return (200, """{"version": "10.4.0", "buildNumber": "10004000", "buildDate": "1760000000000", "displayName": "Bitbucket"}""");
            case Api + "/users":
                return GitHubStub.QueryItem(url, "filter") is null ? Page(User, Reviewer) : Page(User);
            case Api + "/repos":
                return Page(RepositoryJson(1, "PROJ", "repo"), RepositoryJson(3, "~STUB", "notes"));
            // All open has #1 and #2; `stub` opened #1 and is asked to review #2.
            case Repo + "/pull-requests":
                return Page(PullRequest(1), PullRequest(2));
            case Api + "/dashboard/pull-requests":
                return GitHubStub.QueryItem(url, "role") == "AUTHOR" ? Page(PullRequest(1)) : Page(PullRequest(2));
            // Windows: `-HistqPRMergeable merged` serves #1 merged here (its closedDate; the lists keep it open, as
            // GitHub's stub does).
            case Pr1:
                return (200, PullRequest(1, GitHubStub.IsMerged ? "MERGED" : "OPEN"));
            case Pr2:
                return (200, PullRequest(2));
            case Pr3:
                return Created3() is null ? NotFound : (200, PullRequest(3));
            case Pr1 + "/activities":
                return Page(Activities());
            // Newest first, as Data Center lists them.
            case Pr1 + "/commits":
                return Page(
                    Commit(GitHubStub.HeadSha, "Finish the feature", Minutes(16 * 60 + 20)),
                    Commit(StartSha, "Start the feature", Minutes(-2 * 24 * 60 + 8 * 60 + 50)));
            case Repo + "/pull-requests/1.diff":
                return (200, Diff + GitHubStub.GeneratedGitDiff(1, "src://", "dst://"));
            case Pr1 + "/merge" when GitHubStub.SeedsPage:
                return (200, """{"canMerge": false, "conflicted": false, "outcome": "CLEAN", "vetoes": [{"summaryMessage": "Resolve all tasks", "detailedMessage": "This pull request has 1 open task. Resolve it to merge."}]}""");
            case Pr1 + "/merge":
                return (200, """{"canMerge": true, "conflicted": false, "outcome": "CLEAN", "vetoes": []}""");
            case Pr1 + "/blocker-comments":
                return Page(Tasks().Select(task => task.Json));
            case Pr2 + "/activities" or Pr2 + "/blocker-comments":
                return Page();
            case Pr2 + "/commits":
                return Page(Commit(ForkSha, "Fix a typo", Minutes(24 * 60 + 9 * 60)));
            case Repo + "/pull-requests/2.diff":
                return (200, "");
            case Pr2 + "/merge":
                return (200, """{"canMerge": false, "conflicted": false, "outcome": "CLEAN", "vetoes": []}""");
            // Windows-only: the created #3's lists.
            case Pr3 + "/activities" or Pr3 + "/blocker-comments" or Pr3 + "/commits":
                return Created3() is null ? NotFound : Page();
            case Repo + "/pull-requests/3.diff":
                return Created3() is null ? NotFound : (200, "");
            case Pr3 + "/merge":
                return Created3() is null ? NotFound : (200, """{"canMerge": true, "conflicted": false, "outcome": "CLEAN", "vetoes": []}""");
            case Repo + "/settings/pull-requests":
                return (200, Settings);
            case Repo + "/default-branch":
                return (200, """{"id": "refs/heads/main", "displayId": "main", "type": "BRANCH", "isDefault": true}""");
            case "/bitbucket/rest/build-status/latest/commits/stats/" + GitHubStub.HeadSha:
                return (200, """{"successful": 1, "failed": 0, "inProgress": 0, "cancelled": 0, "unknown": 0}""");
        }

        if (path.StartsWith(Pr1 + "/comments/", StringComparison.Ordinal))
        {
            lock (Gate)
            {
                return long.TryParse(path[(Pr1.Length + "/comments/".Length)..], NumberStyles.None, CultureInfo.InvariantCulture, out long id)
                    && Notes.Notes.FirstOrDefault(note => note.Id == id) is { } found
                    ? (200, CommentJson(found, Notes.Notes))
                    : NotFound;
            }
        }

        // Windows-only: one task, for its version before a state change or a delete.
        if (path.StartsWith(Pr1 + "/blocker-comments/", StringComparison.Ordinal))
        {
            return long.TryParse(path[(Pr1.Length + "/blocker-comments/".Length)..], NumberStyles.None, CultureInfo.InvariantCulture, out long taskId)
                && Tasks().FirstOrDefault(task => task.Id == taskId).Json is { } task
                ? (200, task)
                : NotFound;
        }

        if (path.StartsWith("/bitbucket/rest/build-status/latest/commits/stats/", StringComparison.Ordinal))
            return (200, """{"successful": 0, "failed": 0, "inProgress": 0, "cancelled": 0, "unknown": 0}""");
        return NotFound;
    }

    /// <summary>The repository's pull request settings: with <c>-HistqStubPageSeed YES</c> Merge commit, Fast-forward
    /// (the default) and Squash; else Merge commit (the default), Squash and Rebase, merge.</summary>
    private static string Settings => GitHubStub.SeedsPage
        ? """
            {"mergeConfig": {"type": "REPOSITORY", "defaultStrategy": {"id": "ff", "name": "Fast-forward"},
             "strategies": [{"id": "no-ff", "name": "Merge commit", "enabled": true},
                            {"id": "ff", "name": "Fast-forward", "enabled": true},
                            {"id": "ff-only", "name": "Fast-forward only", "enabled": false},
                            {"id": "squash", "name": "Squash", "enabled": true}]},
             "requiredApprovers": 0}
            """
        : """
            {"mergeConfig": {"type": "REPOSITORY", "defaultStrategy": {"id": "no-ff", "name": "Merge commit"},
             "strategies": [{"id": "no-ff", "name": "Merge commit", "enabled": true},
                            {"id": "squash", "name": "Squash", "enabled": true},
                            {"id": "rebase-no-ff", "name": "Rebase, merge", "enabled": true}]},
             "requiredApprovers": 0}
            """;

    /// <summary>The ids of the strategies <see cref="Settings"/> enables.</summary>
    private static string[] EnabledStrategies => GitHubStub.SeedsPage ? ["no-ff", "ff", "squash"] : ["no-ff", "squash", "rebase-no-ff"];

    /// <summary>The last page of a list.</summary>
    private static (int Status, string Body) Page(params IEnumerable<string> values)
    {
        List<string> list = [.. values];
        return (200, $$"""{"size": {{N(list.Count)}}, "limit": 100, "start": 0, "isLastPage": true, "values": [{{string.Join(", ", list)}}]}""");
    }

    /// <summary>2026-11-12 00:00 UTC plus <paramref name="minutes"/>, in milliseconds since 1970 (Data Center's
    /// dates).</summary>
    private static long Minutes(int minutes) => 1_794_441_600_000L + minutes * 60_000L;

    private static string Account(string name, int id, string displayName) =>
        $$"""{"name": "{{name}}", "emailAddress": "{{name}}@histq.invalid", "id": {{N(id)}}, "displayName": "{{displayName}}", "active": true, "slug": "{{name}}", "type": "NORMAL"}""";

    private static readonly string User = Account(Username, 1001, "Stub User");
    private static readonly string Reviewer = Account("reviewer", 1002, "Reviewer");
    private static readonly string Tester = Account("tester", 1003, "Tester");

    /// <summary>A repository with its http and ssh clone links (Data Center lowercases the key in them); Windows: the
    /// http link is the local bare repository under GitHubStub.HostedClones.</summary>
    private static string RepositoryJson(int id, string key, string slug)
    {
        string path = $"{key.ToLowerInvariant()}/{slug}.git";
        string local = GitHubStub.JsonText($@"{GitHubStub.HostedClones}\{key.ToLowerInvariant()}\{slug}.git");
        return $$"""
            {"slug": "{{slug}}", "id": {{N(id)}}, "name": "{{slug}}", "public": false, "project": {"key": "{{key}}", "id": {{N(id)}}},
             "links": {"clone": [{"href": "{{local}}", "name": "http"},
                                 {"href": "ssh://git@bitbucket.example.com:7999/{{path}}", "name": "ssh"}]} }
            """;
    }

    /// <summary>#1's version: 3, then 4 once its description was edited.</summary>
    private static int Version1 => GitHubStub.EditedDescription("pr1") is null ? 3 : 4;

    private static (string Title, string Source, string Destination, string Description)? Created3()
    {
        lock (Gate)
            return Notes.Created;
    }

    /// <summary>
    /// #1 (from <c>feature</c> of this repository, by <c>stub</c>, approved by <c>reviewer</c>) or #2 (from <c>typo</c>
    /// of the fork <c>~REVIEWER/repo</c>, by <c>reviewer</c>, <c>stub</c> asked to review); Windows: #1 in
    /// <paramref name="state"/> (a merge's or a decline's answer), and #3 as this run's create made it.
    /// </summary>
    private static string PullRequest(int id, string state = "OPEN")
    {
        bool fork = id == 2;
        var created = id == 3 ? Created3() : null;
        string title = created is { } made ? GitHubStub.JsonText(made.Title) : fork ? "Fix typo" : "Add feature";
        string? edited = fork || id == 3 ? null : GitHubStub.EditedDescription("pr1");
        string body = created is { } c ? GitHubStub.JsonText(c.Description)
            : edited is not null ? GitHubStub.JsonText(edited)
            : fork ? "Fixes a typo in the readme." : "Adds the feature branch's work.";
        const string destination = """{"slug": "repo", "id": 1, "name": "repo", "project": {"key": "PROJ", "id": 1}}""";
        string source = fork ? """{"slug": "repo", "id": 2, "name": "repo", "project": {"key": "~REVIEWER", "id": 2}}""" : destination;
        string reviewerEntry = fork
            ? $$"""{"user": {{User}}, "role": "REVIEWER", "approved": false, "status": "UNAPPROVED"}"""
            : id == 3 ? ""
            : $$"""{"user": {{Reviewer}}, "role": "REVIEWER", "approved": true, "status": "APPROVED"}"""
                + (GitHubStub.SeedsPage ? $$""", {"user": {{Tester}}, "role": "REVIEWER", "approved": false, "status": "NEEDS_WORK"}""" : "");
        int notes;
        lock (Gate)
            notes = Notes.Notes.Count;
        // The Mac's counts (1 open and 1 resolved with the seed), and (Windows) this run's tasks.
        List<(long Id, string Json, bool Resolved)> tasks = id == 1 ? Tasks() : [];
        int openTasks = tasks.Count(task => !task.Resolved);
        int resolvedTasks = tasks.Count(task => task.Resolved);
        string sourceBranch = created is { } made3 ? GitHubStub.JsonText(made3.Source) : fork ? "typo" : "feature";
        string destinationBranch = created is { } made4 ? GitHubStub.JsonText(made4.Destination) : "main";
        bool open = state == "OPEN";
        string closedDate = open ? "" : $", \"closedDate\": {N(Minutes(17 * 60 + 30))}";
        return $$"""
            {"id": {{N(id)}}, "version": {{N(fork || id == 3 ? 0 : Version1)}}, "title": "{{title}}", "description": "{{body}}",
             "state": "{{state}}",
             "open": {{B(open)}}, "closed": {{B(!open)}}, "draft": {{B(GitHubStub.ServesDraft && id == 1)}},
             "createdDate": {{N(Minutes(fork ? 24 * 60 + 9 * 60 : -2 * 24 * 60 + 9 * 60))}},
             "updatedDate": {{N(Minutes(fork ? 24 * 60 + 9 * 60 : 16 * 60 + 30))}}, "locked": false{{closedDate}},
             "fromRef": {"id": "refs/heads/{{sourceBranch}}", "displayId": "{{sourceBranch}}",
                         "latestCommit": "{{(fork ? ForkSha : GitHubStub.HeadSha)}}", "repository": {{source}}},
             "toRef": {"id": "refs/heads/{{destinationBranch}}", "displayId": "{{destinationBranch}}", "latestCommit": "{{GitHubStub.BaseSha}}",
                       "repository": {{destination}}},
             "author": {"user": {{(fork ? Reviewer : User)}}, "role": "AUTHOR", "approved": false, "status": "UNAPPROVED"},
             "reviewers": [{{reviewerEntry}}], "participants": [],
             "properties": {"commentCount": {{N(id == 1 ? notes : 0)}},
                            "openTaskCount": {{N(openTasks)}}, "resolvedTaskCount": {{N(resolvedTasks)}}},
             "links": {"self": [{"href": "https://bitbucket.example.com/bitbucket/projects/PROJ/repos/repo/pull-requests/{{N(id)}}"}]} }
            """;
    }

    /// <summary>A comment of #1: <c>stub</c>'s when <c>Own</c> (only <c>stub</c> may edit and delete its own), at
    /// <c>Minute</c> (see <see cref="Minutes"/>), edited at <c>Updated</c>; its parent (null for a root), its anchor's
    /// JSON (an inline root), its version (each write bumps it) and, for a root, whether its thread is resolved (by
    /// <c>stub</c>, at <c>ResolvedAt</c>).</summary>
    private sealed class Note
    {
        public long Id;
        public bool Own;
        public string Text = "";
        public int Minute;
        public int? Updated;
        public long? Parent;
        public string? Anchor;
        public int Version;
        public bool? Resolved;
        public int ResolvedAt = 16 * 60 + 10;
    }

    /// <summary>#1's comments as this run left them: the general thread two replies deep (801, 806, <c>stub</c>'s 807),
    /// <c>stub</c>'s comment 805, the inline threads (811 on line 6 with <c>stub</c>'s reply 812, open; 813 on line 10,
    /// resolved), then the written ones, numbered from <c>NextId</c>, written at 17:00 plus <c>Ticks</c> minutes; and
    /// (Windows) its written tasks, their states and deletions, the branch deletes and the created #3.</summary>
    private sealed class Store
    {
        public readonly List<Note> Notes =
        [
            new() { Id = 801, Own = false, Text = "Nice work.", Minute = 14 * 60, Resolved = false },
            new() { Id = 806, Own = false, Text = "One more thing: a test for an empty input?", Minute = 14 * 60 + 10, Parent = 801 },
            new() { Id = 807, Own = true, Text = "Added one in the second commit.", Minute = 14 * 60 + 20, Parent = 806 },
            new() { Id = 811, Own = false, Text = "Could the three steps be one sentence?", Minute = 14 * 60 + 55, Anchor = AnchorJson(6), Resolved = false },
            new() { Id = 812, Own = true, Text = "I kept the list: it reads better.", Minute = 16 * 60, Parent = 811 },
            new() { Id = 813, Own = false, Text = "Show the output flag in the usage too.", Minute = 14 * 60 + 57, Anchor = AnchorJson(10), Resolved = true },
            new() { Id = 805, Own = true, Text = "Rebased on main; the usage is in the readme too.", Minute = 15 * 60 + 30, Resolved = false },
        ];

        public long NextId = 950;
        public int Ticks;
        public readonly List<(long Id, string Text, int Minute)> Tasks = [];
        public readonly Dictionary<long, (bool Resolved, int Version, int Minute)> TaskStates = [];
        public readonly HashSet<long> DeletedTasks = [];
        public int BranchDeletes;
        public (string Title, string Source, string Destination, string Description)? Created;

        public int Now()
        {
            Ticks++;
            return 17 * 60 + Math.Min(Ticks, 59);
        }
    }

    /// <summary><paramref name="note"/> as Data Center serves it: its replies nested (oldest first), its thread's state
    /// (a root's), its anchor. Under <see cref="Gate"/>.</summary>
    private static string CommentJson(Note note, List<Note> notes)
    {
        IEnumerable<string> replies = notes.Where(each => each.Parent == note.Id).OrderBy(each => each.Minute)
            .Select(each => CommentJson(each, notes));
        string state = note.Resolved is { } resolved
            ? $", \"threadResolved\": {B(resolved)}"
              + (resolved ? $", \"threadResolvedDate\": {N(Minutes(note.ResolvedAt))}, \"threadResolver\": {User}" : "")
            : "";
        string anchor = note.Anchor is { } a ? $", \"anchor\": {a}" : "";
        return $$"""
            {"properties": {"repositoryId": 1}, "id": {{N(note.Id)}}, "version": {{N(note.Version)}},
             "text": "{{GitHubStub.JsonText(note.Text)}}", "author": {{(note.Own ? User : Reviewer)}},
             "createdDate": {{N(Minutes(note.Minute))}}, "updatedDate": {{N(Minutes(note.Updated ?? note.Minute))}},
             "comments": [{{string.Join(", ", replies)}}],
             "permittedOperations": {"editable": {{B(note.Own)}}, "deletable": {{B(note.Own)}}, "transitionable": true},
             "severity": "NORMAL", "state": "OPEN"{{state}}{{anchor}}}
            """;
    }

    /// <summary>An added line of <c>feature.txt</c>'s new side.</summary>
    private static string AnchorJson(int line) =>
        $$"""{"line": {{N(line)}}, "lineType": "ADDED", "fileType": "TO", "path": "feature.txt", "srcPath": "feature.txt", "diffType": "EFFECTIVE", "orphaned": false}""";

    /// <summary>An activity of #1 at <paramref name="minute"/>: <paramref name="action"/> by <paramref name="actor"/>,
    /// with <paramref name="extra"/> fields.</summary>
    private static string Activity(int id, string action, string actor, int minute, string extra = "") =>
        $$"""{"id": {{N(id)}}, "createdDate": {{N(Minutes(minute))}}, "user": {{actor}}, "action": "{{action}}"{{extra}}}""";

    /// <summary>#1's activities, newest first: each thread's root as it is now (replies nested, an inline one with its
    /// <c>commentAnchor</c>), <c>reviewer</c>'s approval, and the opening.</summary>
    private static List<string> Activities()
    {
        List<(int Minute, string Json)> threads;
        lock (Gate)
        {
            threads = [.. Notes.Notes.Where(note => note.Parent is null).Select(root => (root.Minute, Activity(
                (int)(10_000 + root.Id), "COMMENTED", root.Own ? User : Reviewer, root.Minute,
                $", \"commentAction\": \"ADDED\", \"comment\": {CommentJson(root, Notes.Notes)}"
                + (root.Anchor is { } anchor ? $", \"commentAnchor\": {anchor}" : ""))))];
        }

        (int Minute, string Json)[] others =
        [
            (15 * 60, Activity(904, "APPROVED", Reviewer, 15 * 60)),
            (-2 * 24 * 60 + 9 * 60, Activity(900, "OPENED", User, -2 * 24 * 60 + 9 * 60)),
        ];
        return [.. threads.Concat(others).Concat(SeededActivities).OrderByDescending(each => each.Minute).Select(each => each.Json)];
    }

    /// <summary>With <c>-HistqStubPageSeed YES</c>: <c>stub</c> adding the second commit (a rescope), then
    /// <c>tester</c> asking for changes.</summary>
    private static readonly (int Minute, string Json)[] SeededActivities = !GitHubStub.SeedsPage ? [] :
    [
        (16 * 60 + 20, Activity(905, "RESCOPED", User, 16 * 60 + 20,
            $$""", "fromHash": "{{GitHubStub.HeadSha}}", "previousFromHash": "{{StartSha}}", "added": {"commits": [{"id": "{{GitHubStub.HeadSha}}", "displayId": "{{GitHubStub.HeadSha[..11]}}", "message": "Finish the feature"}], "total": 1}, "removed": {"commits": [], "total": 0}""")),
        (16 * 60 + 40, Activity(906, "REVIEWED", Tester, 16 * 60 + 40)),
    ];

    /// <summary>#1's tasks (<c>blocker-comments</c>), each with its id, JSON and state: with
    /// <c>-HistqStubPageSeed YES</c> an open one by <c>reviewer</c> on comment 806 and one <c>stub</c> resolved (the
    /// Mac's); then (Windows) this run's, each as last written, the deleted ones left out.</summary>
    private static List<(long Id, string Json, bool Resolved)> Tasks()
    {
        List<(long Id, string Text, int Minute)> written;
        Dictionary<long, (bool Resolved, int Version, int Minute)> states;
        HashSet<long> deleted;
        lock (Gate)
        {
            written = [.. Notes.Tasks];
            states = new Dictionary<long, (bool, int, int)>(Notes.TaskStates);
            deleted = [.. Notes.DeletedTasks];
        }

        (long Id, string Text, string Author, int Created, bool Resolved, int Version, int Updated, long? Parent)[] seeded =
            GitHubStub.SeedsPage
                ?
                [
                    (901, "Add a test for an empty input", Reviewer, 15 * 60 + 10, false, 0, 15 * 60 + 10, 806),
                    (902, "Update the readme", User, 15 * 60 + 12, true, 1, 15 * 60 + 40, null),
                ]
                : [];
        var all = seeded.Concat(written.Select(task => (task.Id, task.Text, User, task.Minute, false, 0, task.Minute, (long?)null)));
        var result = new List<(long Id, string Json, bool Resolved)>();
        foreach ((long id, string text, string author, int created, bool seededResolved, int seededVersion, int seededUpdated, long? parent) in all)
        {
            if (deleted.Contains(id))
                continue;
            (bool resolved, int version, int updated) = states.TryGetValue(id, out var state)
                ? (state.Resolved, state.Version, state.Minute)
                : (seededResolved, seededVersion, seededUpdated);
            string json = $$"""{"id": {{N(id)}}, "version": {{N(version)}}, "text": "{{GitHubStub.JsonText(text)}}", "author": {{author}}, """
                + $"\"createdDate\": {N(Minutes(created))}, \"updatedDate\": {N(Minutes(updated))}, "
                + $"\"severity\": \"BLOCKER\", \"state\": \"{(resolved ? "RESOLVED" : "OPEN")}\""
                + (resolved ? $", \"resolvedDate\": {N(Minutes(updated))}, \"resolver\": {User}" : "")
                + (parent is { } on ? $", \"parent\": {{\"id\": {N(on)}}}" : "") + "}";
            result.Add((id, json, resolved));
        }

        return result;
    }

    /// <summary>
    /// The writes. The Mac's on #1: its description (<c>PUT</c> with its current version, title and reviewers, a new
    /// description kept; a stale version is 409), a comment (<c>text</c>; with <c>parent</c> a reply at any depth, with
    /// <c>anchor</c> a new inline thread, answered 201), and on a listed comment a <c>PUT</c> with its current
    /// <c>version</c> and <c>threadResolved</c> (a root's) or <c>text</c> (<c>stub</c>'s), its version bumped, or a
    /// <c>DELETE ...?version=N</c> of <c>stub</c>'s (204); a stale version or a comment with replies is 409, another's
    /// edit or delete 403. Windows additions: see the header. Anything else is 404.
    /// </summary>
    private static (int Status, string Body) Write(string method, string path, byte[]? body, string? version)
    {
        JsonObject json = GitHubStub.Object(body) ?? [];
        if (method == "PUT" && path == Pr1 && GitHubStub.Str(json, "description") is { } text
            && GitHubStub.Str(json, "title") is not null && json["reviewers"] is JsonArray)
        {
            if (GitHubStub.Int(json, "version") != Version1)
                return Error(409, "You are attempting to modify a pull request based on out-of-date information.");
            // Windows: the description unchanged is the reviewers' write, answered and not kept.
            string current = GitHubStub.EditedDescription("pr1") ?? "Adds the feature branch's work.";
            if (text == current)
                return (200, PullRequest(1));
            GitHubStub.EditDescription("pr1", text);
            return (200, PullRequest(1));
        }

        if (WindowsWrite(method, path, json, version) is { } answered)
            return answered;

        if (method == "POST" && path == Pr1 + "/comments" && GitHubStub.Str(json, "text") is { Length: > 0 } comment)
        {
            long? parent = GitHubStub.Int(GitHubStub.Child(json, "parent"), "id");
            string? anchor = null;
            if (GitHubStub.Child(json, "anchor") is { } sent)
            {
                if (GitHubStub.Str(sent, "path") is not { Length: > 0 } || GitHubStub.Int(sent, "line") is null)
                    return Error(400, "The anchor needs a path and a line.");
                var merged = new JsonObject();
                foreach ((string key, JsonNode? value) in sent.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    merged[key] = value?.DeepClone();
                if (!merged.ContainsKey("orphaned"))
                    merged["orphaned"] = false;
                var sorted = new JsonObject();
                foreach ((string key, JsonNode? value) in merged.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    sorted[key] = value?.DeepClone();
                anchor = sorted.ToJsonString();
            }

            lock (Gate)
            {
                if (parent is { } parentId && !Notes.Notes.Any(note => note.Id == parentId))
                    return NotFound;
                var note = new Note
                {
                    Id = ++Notes.NextId,
                    Own = true,
                    Text = comment,
                    Minute = Notes.Now(),
                    Parent = parent,
                    Anchor = anchor,
                    Resolved = parent is null ? false : null,
                };
                Notes.Notes.Add(note);
                return (201, CommentJson(note, Notes.Notes));
            }
        }

        if (method is not ("PUT" or "DELETE") || !path.StartsWith(Pr1 + "/comments/", StringComparison.Ordinal)
            || !long.TryParse(path[(Pr1.Length + "/comments/".Length)..], NumberStyles.None, CultureInfo.InvariantCulture, out long id))
        {
            return NotFound;
        }

        int? sentVersion = method == "DELETE"
            ? int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out int asked) ? asked : null
            : GitHubStub.Int(json, "version");
        bool? threadResolved = json["threadResolved"] is JsonValue flag && flag.TryGetValue(out bool isResolved) ? isResolved : null;
        string? newText = GitHubStub.Str(json, "text");
        lock (Gate)
        {
            int index = Notes.Notes.FindIndex(note => note.Id == id);
            if (index < 0)
                return NotFound;
            Note note = Notes.Notes[index];
            if (sentVersion != note.Version)
                return Error(409, "You are attempting to modify a comment based on out-of-date information.");
            if (method == "DELETE")
            {
                if (!note.Own)
                    return Error(403, "You are not permitted to delete this comment.");
                if (Notes.Notes.Any(each => each.Parent == id))
                    return Error(409, "The comment has replies");
                Notes.Notes.RemoveAt(index);
                return (204, "");
            }

            if (threadResolved is { } resolved)
            {
                if (note.Parent is not null)
                    return Error(409, "Only a thread's first comment can be resolved.");
                note.Resolved = resolved;
                note.ResolvedAt = Notes.Now();
            }
            else if (newText is not null)
            {
                if (!note.Own)
                    return Error(403, "You are not permitted to edit this comment.");
                note.Text = newText;
                note.Updated = Notes.Now();
            }
            else
            {
                return Error(400, "Nothing to change.");
            }

            note.Version++;
            return (200, CommentJson(note, Notes.Notes));
        }
    }

    /// <summary>The Windows-only writes (see the header); null for any other request.</summary>
    private static (int Status, string Body)? WindowsWrite(string method, string path, JsonObject json, string? version)
    {
        int? asked = int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;
        switch (method, path)
        {
            case ("PUT", Pr1 + "/participants/" + Username):
            {
                string? status = GitHubStub.Str(json, "status");
                if (status is not ("APPROVED" or "NEEDS_WORK" or "UNAPPROVED"))
                    return Error(400, "The status must be APPROVED, NEEDS_WORK or UNAPPROVED.");
                return (200, $$"""{"user": {{User}}, "role": "PARTICIPANT", "approved": {{B(status == "APPROVED")}}, "status": "{{status}}", "lastReviewedCommit": "{{GitHubStub.HeadSha}}"}""");
            }

            case ("POST", Pr1 + "/merge"):
            {
                if (asked != Version1)
                    return Error(409, "You are attempting to modify a pull request based on out-of-date information.");
                if (GitHubStub.Str(json, "strategyId") is { } strategy && !EnabledStrategies.Contains(strategy, StringComparer.Ordinal))
                    return Error(409, "This merge strategy is not enabled for the repository.");
                if (GitHubStub.SeedsPage)
                    return Error(409, "This pull request has 1 open task. Resolve it to merge.");
                return (200, PullRequest(1, "MERGED"));
            }

            case ("DELETE", BranchUtils):
                if (GitHubStub.Str(json, "name") != "refs/heads/feature")
                    return Error(400, "Only the source branch of #1 can be deleted here.");
                lock (Gate)
                    Notes.BranchDeletes++;
                return (204, "");
            case ("POST", Pr1 + "/decline") or ("POST", Pr1 + "/reopen"):
                if (asked != Version1)
                    return Error(409, "You are attempting to modify a pull request based on out-of-date information.");
                return (200, PullRequest(1, path.EndsWith("/decline", StringComparison.Ordinal) ? "DECLINED" : "OPEN"));
            case ("POST", Pr1 + "/blocker-comments"):
            {
                if (GitHubStub.Str(json, "text") is not { Length: > 0 } text)
                    return Error(400, "A task needs a text.");
                long id;
                lock (Gate)
                {
                    id = ++Notes.NextId;
                    Notes.Tasks.Add((id, text, Notes.Now()));
                }

                return (201, Tasks().First(task => task.Id == id).Json);
            }

            case ("POST", Repo + "/pull-requests"):
            {
                string? title = GitHubStub.Str(json, "title");
                string? source = GitHubStub.Str(GitHubStub.Child(json, "fromRef"), "id");
                string? target = GitHubStub.Str(GitHubStub.Child(json, "toRef"), "id");
                const string heads = "refs/heads/";
                if (string.IsNullOrEmpty(title) || source?.StartsWith(heads, StringComparison.Ordinal) != true
                    || target?.StartsWith(heads, StringComparison.Ordinal) != true)
                {
                    return Error(400, "A pull request needs a title and two branches.");
                }

                lock (Gate)
                    Notes.Created = (title, source[heads.Length..], target[heads.Length..], GitHubStub.Str(json, "description") ?? "");
                return (201, PullRequest(3));
            }
        }

        // A task's state or delete, with its current version.
        if (method is not ("PUT" or "DELETE") || !path.StartsWith(Pr1 + "/blocker-comments/", StringComparison.Ordinal)
            || !long.TryParse(path[(Pr1.Length + "/blocker-comments/".Length)..], NumberStyles.None, CultureInfo.InvariantCulture, out long taskId))
        {
            return null;
        }

        string? taskJson = Tasks().FirstOrDefault(task => task.Id == taskId).Json;
        if (taskJson is null || JsonNode.Parse(taskJson) is not JsonObject current)
            return NotFound;
        int currentVersion = GitHubStub.Int(current, "version") ?? 0;
        int? sent = method == "DELETE" ? asked : GitHubStub.Int(json, "version");
        if (sent != currentVersion)
            return Error(409, "You are attempting to modify a task based on out-of-date information.");
        if (method == "DELETE")
        {
            lock (Gate)
                Notes.DeletedTasks.Add(taskId);
            return (204, "");
        }

        if (GitHubStub.Str(json, "state") is not ({ } state and ("RESOLVED" or "OPEN")))
            return Error(400, "The state must be RESOLVED or OPEN.");
        lock (Gate)
            Notes.TaskStates[taskId] = (state == "RESOLVED", currentVersion + 1, Notes.Now());
        return (200, Tasks().First(task => task.Id == taskId).Json);
    }

    /// <summary>A Data Center error answer with <paramref name="message"/>.</summary>
    private static (int Status, string Body) Error(int status, string message) =>
        (status, $$"""{"errors": [{"context": null, "message": "{{message}}", "exceptionName": null}]}""");

    private static string Commit(string sha, string message, long milliseconds) =>
        $$"""{"id": "{{sha}}", "displayId": "{{sha[..11]}}", "message": "{{message}}", "author": {{User}}, "authorTimestamp": {{N(milliseconds)}}, "parents": []}""";

    /// <summary><c>feature.txt</c>'s diff (BitbucketStub's) with Data Center's <c>src://</c> and <c>dst://</c> path
    /// prefixes.</summary>
    private static readonly string Diff = BitbucketStub.Diff
        .Replace("a/feature.txt b/feature.txt", "src://feature.txt dst://feature.txt", StringComparison.Ordinal)
        .Replace("--- a/", "--- src://", StringComparison.Ordinal)
        .Replace("+++ b/", "+++ dst://", StringComparison.Ordinal);
}
#endif
