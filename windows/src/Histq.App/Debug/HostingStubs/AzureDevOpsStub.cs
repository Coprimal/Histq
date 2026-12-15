#if HISTQ_QA
// QA builds `-HistqGitHubStub YES -HistqHostingStubKind azure`: Azure DevOps's REST 7.1 shapes through
// AzureDevOpsClient, the repository `histq-demo/demo/demo` on dev.azure.com (the profile and organizations on
// app.vssps.visualstudio.com), answered by GitHubStubHandler on those two hosts (and on login.microsoftonline.com for
// the Entra token route alone, below). Every request must ask for `api-version` 7.1 (the policy evaluations'
// 7.1-preview.1 too), else 400. `Stub User` (the profile `me`, organization `histq-demo`), open #1 "Add feature"
// (`feature` into `main`, by `Stub User`; `Ada Reviewer` approved (10), `Tess Tester` waits for the author (-5), `Rory
// Required` is required and has not voted; two labels, mergeable, one commit, the files `add.txt`, `gone.txt` and
// `long.txt`, one successful build status and one approved policy) with a general thread two replies deep, a fixed
// thread on `long.txt`'s new side, an active one on its old side and a system vote thread, and open #2 "Fix typo" by
// `Ada Reviewer` with `Stub User` asked to review. #1's `lastMergeTargetCommit` and `lastMergeSourceCommit` are the real
// `origin/main` and `origin/feature` of the first tab's repository (NoteOpened), so a local diff finds them. #1's
// comment writes and both pull requests' votes are kept for the run. With `-HistqStubPageSeed YES` #1 has the Mac's
// page-shot extras (a push, by-design, won't-fix and pending threads, a reviewer joining and voting -5, a rejected
// blocking policy).
//
// Differences from the Mac stub (Windows additions, task 16.3; the Mac's routes and data are unchanged otherwise):
// - The Entra token route `POST login.microsoftonline.com/organizations/oauth2/v2.0/token` (OAuthCodeFlow's exchange
//   and refresh, OAuthCodeFlow.swift 120-128), answered in process: `grant_type=authorization_code` takes only a code
//   this stub's authorize step issued (once), with that step's `client_id` and `redirect_uri` and a `code_verifier`
//   whose S256 is the authorize URL's `code_challenge`; `grant_type=refresh_token` only the refresh token last given
//   (rotated on each use, as Entra does). Each answer carries SignInToken (histq_stub_fake_token and filler, over 2560
//   UTF-8 bytes, so Credential Manager stores it in `#n` parts), a fake refresh token and `expires_in` 3599; anything
//   else is Entra's `invalid_grant` / `invalid_request` / `unsupported_grant_type` in a 400. Every other path on
//   login.microsoftonline.com is not served (the handler refuses and counts it).
// - The authorize step (AuthorizeRecorded): no browser and no request to login.microsoftonline.com. Once the sign-in
//   dialog has opened the authorize URL (BrowserLaunch records it under the stub), the stub reads that recorded URL
//   (endpoint, client_id, response_type, a `http://localhost:<port>` redirect, state, an S256 challenge, the Azure
//   DevOps scopes), issues a fake code and delivers `code` and `state` to the dialog's loopback listener itself: one
//   raw HTTP/1.1 `GET /?code=…&state=… ` on a socket to 127.0.0.1:<port> (the listener binds 127.0.0.1 only, so no
//   firewall prompt). The URL, code and state are never logged or kept past the exchange; the probe reads only
//   booleans and the callback's status (LastAuthorize).
// - The pull request status writes on #1 and #2 (`PATCH {PR}` with `status`; the Mac's PATCH takes a description
//   only): `completed` (the merge: its `lastMergeSourceCommit` must be the current head, else 409; its
//   `completionOptions.mergeStrategy` one of noFastForward, squash, rebase, rebaseMerge, else 400; answered completed
//   with the merge commit, the strategy kept for the probe, LastMergeStrategy), `abandoned` and `active` (answered so).
//   None is kept (as GitHub's merge and close: the pull request reads active again on the reload).
// - The clone picker's `GET /histq-demo/_apis/git/repositories` answers 404 (the Mac lists `demo` with its real
//   https://…dev.azure.com remote URL, which a clone picked from the stub would reach).
// - NoteOpened takes the first tab's git read (the app's resolved git, through the tab's read environment) instead of a
//   folder and /usr/bin/git; the commits are read once on a dev.azure.com request (ReadyAsync, awaited by the handler)
//   and kept only once git read both, as the Mac's.
// - The Mac's `shared` client reads `currentUser()` once in a task; here Client() does the same once.
// - Swift's JSONSerialization reads are System.Text.Json reads (GitHubStub's helpers).
//
// Ported from GitHubStub.swift (AzureDevOpsStub, 2881-3428) at 76522de.
using System.Globalization;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Histq.App.Support;
using Histq.Core;

namespace Histq.App;

internal static class AzureDevOpsStub
{
    internal static readonly HostedRepository Repository = new(AzureDevOpsClient.Host, ["histq-demo", "demo", "demo"]);

    /// <summary>app.vssps.visualstudio.com: the token's user's profile and organizations.</summary>
    internal static readonly string ProfileHost = AzureDevOpsClient.ProfileOrigin.Host;

    /// <summary>Microsoft Entra's host: only its token route is served (<see cref="IsTokenRoute"/>).</summary>
    internal const string LoginHost = "login.microsoftonline.com";

    /// <summary>The token route's path (OAuthCodeFlow.AzureDevOps's token endpoint).</summary>
    internal const string TokenPath = "/organizations/oauth2/v2.0/token";

    private const string AuthorizePath = "/organizations/oauth2/v2.0/authorize";

    /// <summary>The access token the Entra route gives: the stub's fake token and filler, 3036 UTF-8 bytes (over
    /// Credential Manager's 2560-byte blob, so it is stored in parts). Never a real token.</summary>
    internal static readonly string SignInToken =
        GitHubStub.Token + ".azure." + string.Concat(Enumerable.Repeat("0123456789abcdef", 188));

    private const string Repo = "/histq-demo/demo/_apis/git/repositories/demo";
    private const string Pr1 = Repo + "/pullrequests/1";
    private const string Pr2 = Repo + "/pullrequests/2";
    private const string ProjectId = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d";
    private const string RepositoryId = "5f0c6a1e-3b7d-4c2a-9e41-7a2d1c9b8e10";

    /// <summary>#2's head (it is not in the fixture).</summary>
    private const string TypoSha = "7777777777777777777777777777777777777777";

    private static readonly object Gate = new();

    private static readonly (int Status, string Body) NotFound =
        Error(404, "TF401019: The Git repository or the pull request does not exist.");

    private static readonly Lazy<AzureDevOpsClient> Shared = new(() =>
    {
        var client = new AzureDevOpsClient((_, _) => Task.FromResult(GitHubStub.Token));
        // The profile read once (the PR lists and the vote need its id), as the Mac's shared client.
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

    /// <summary>The tab's stub client: one AzureDevOpsClient for the run (the stub's fake token, through
    /// HostingHttp.Client: the stub's handler once installed), its profile read once.</summary>
    internal static AzureDevOpsClient Client() => Shared.Value;

    /// <summary>Whether the stub answers <paramref name="method"/> <paramref name="url"/> under kind azure (https on the
    /// default port is checked by the handler): dev.azure.com, app.vssps.visualstudio.com, and the Entra token route
    /// alone on login.microsoftonline.com.</summary>
    internal static bool Serves(string method, Uri url) =>
        url.Host == Repository.Host || url.Host == ProfileHost || IsTokenRoute(method, url);

    /// <summary><c>POST login.microsoftonline.com/organizations/oauth2/v2.0/token</c>.</summary>
    internal static bool IsTokenRoute(string method, Uri url) =>
        method == "POST" && url.Host == LoginHost && url.AbsolutePath == TokenPath;

    private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string B(bool value) => value ? "true" : "false";

    // The opened repository's commits.

    /// <summary>The first tab's git read (arguments → stdout, null when git failed); null before a tab opened.</summary>
    private static Func<IReadOnlyList<string>, Task<string?>>? s_git;

    private static (string Base, string Head)? s_commits;

    private static Task? s_read;

    /// <summary>The first tab's git read (RepoTabSession, as the Mac's noteOpened takes the first tab's folder): #1's
    /// commits are read through it.</summary>
    internal static void NoteOpened(Func<IReadOnlyList<string>, Task<string?>> git)
    {
        ArgumentNullException.ThrowIfNull(git);
        lock (Gate)
            s_git ??= git;
    }

    /// <summary>Reads <c>origin/main</c> and <c>origin/feature</c> of the opened repository once (read-only, no
    /// network), before a dev.azure.com answer is made; kept only when git read both (else GitHubStub's fake ids,
    /// read again on the next request). Waits at most 15 s (the tab's read waits up to 10 s for its git); never throws
    /// but for <paramref name="ct"/>.</summary>
    internal static async Task ReadyAsync(CancellationToken ct)
    {
        Task read;
        lock (Gate)
        {
            if (s_commits is not null || s_git is not { } git)
                return;
            read = s_read ??= Task.Run(() => ReadCommitsAsync(git));
        }

        try
        {
            await read.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private static async Task ReadCommitsAsync(Func<IReadOnlyList<string>, Task<string?>> git)
    {
        string? text = null;
        try
        {
            text = await git(["rev-parse", "origin/main^{commit}", "origin/feature^{commit}"]).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
        }

        string[] ids = (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lock (Gate)
        {
            if (ids.Length == 2 && ids.All(id => id.Length == 40 && id.All(char.IsAsciiHexDigit)))
                s_commits = (ids[0], ids[1]);
            s_read = null;
        }
    }

    /// <summary>#1's base and head: the opened repository's, or GitHubStub's fake ids until they are read.</summary>
    private static (string Base, string Head) Commits
    {
        get
        {
            lock (Gate)
                return s_commits ?? (GitHubStub.BaseSha, GitHubStub.HeadSha);
        }
    }

    // Answers.

    /// <summary>The status and JSON body for a request to dev.azure.com, app.vssps.visualstudio.com or the Entra token
    /// route (<paramref name="body"/>: the request's).</summary>
    internal static (int Status, string Body) Reply(string method, Uri url, byte[]? body)
    {
        if (url.Host == LoginHost)
            return IsTokenRoute(method, url) ? TokenReply(body) : NotFound;
        if (GitHubStub.QueryItem(url, "api-version")?.StartsWith("7.1", StringComparison.Ordinal) != true)
            return Error(400, "No api-version was supplied for the GET request.");
        // The client writes `pullrequests`, Azure's own links `pullRequests`: both are the same segment.
        string path = Uri.UnescapeDataString(url.AbsolutePath)
            .Replace("/pullrequests", "/pullrequests", StringComparison.OrdinalIgnoreCase);
        if (method != "GET")
            return url.Host == ProfileHost ? NotFound : Write(method, path, body);
        if (url.Host == ProfileHost)
        {
            return path switch
            {
                "/_apis/profile/profiles/me" => (200, Profile),
                "/_apis/accounts" when GitHubStub.QueryItem(url, "memberId") == Me.Id => List(
                    """{"accountId": "0b5c8a2e-6f1d-4e3a-9b7c-2d4e6f8a0c1e", "accountName": "histq-demo", "accountUri": "https://vssps.dev.azure.com/histq-demo/"}"""),
                _ => NotFound,
            };
        }

        string head = Commits.Head;
        switch (path)
        {
            // Windows: the clone picker's list is not served (its remote URL would reach dev.azure.com).
            case "/histq-demo/_apis/git/repositories":
                return NotFound;
            case Repo:
                return (200, RepositoryJson);
            // All open has #1 and #2; `Stub User` opened #1 and is asked to review #2. None is closed.
            case Repo + "/pullrequests":
                if (GitHubStub.QueryItem(url, "searchCriteria.creatorId") == Me.Id)
                    return List(PullRequest(1));
                if (GitHubStub.QueryItem(url, "searchCriteria.reviewerId") == Me.Id)
                    return List(PullRequest(2));
                return List(PullRequest(1), PullRequest(2));
            case Pr1:
                return (200, PullRequest(1));
            case Pr2:
                return (200, PullRequest(2));
            case Pr1 + "/commits":
                return List(Commit(head, "Feature changes", "2026-11-20T08:40:00Z"));
            case Pr2 + "/commits":
                return List(Commit(TypoSha, "Fix a typo", "2026-11-21T10:05:00Z"));
            case Pr1 + "/iterations":
                return List("""{"id": 1}""", """{"id": 2}""");
            case Pr2 + "/iterations":
                return List("""{"id": 1}""");
            case Pr1 + "/iterations/2/changes":
                List<string> added = [.. GitHubStub.GeneratedFiles(3).Select((generated, index) =>
                    $$"""{"changeTrackingId": {{N(index + 4)}}, "changeId": {{N(index + 4)}}, "item": {"path": "/{{generated}}"}, "changeType": "add"}""")];
                return (200, GitHubStub.Appending(added, Changes));
            case Pr2 + "/iterations/1/changes":
                return (200, """{"changeEntries": []}""");
            case Pr1 + "/threads":
                lock (Gate)
                    return List(Written.Threads.Select(ThreadJson));
            case Pr2 + "/threads" or Pr1 + "/statuses" or Pr2 + "/statuses" or "/histq-demo/demo/_apis/policy/configurations":
                return List();
            case "/histq-demo/demo/_apis/policy/evaluations":
                // With `-HistqStubPageSeed YES` also a rejected blocking policy: a failed merge check.
                if (GitHubStub.QueryItem(url, "artifactId") != $"vstfs:///CodeReview/CodeReviewId/{ProjectId}/1")
                    return List();
                return GitHubStub.SeedsPage ? List(Policy, RejectedPolicy) : List(Policy);
        }

        if (path.StartsWith(Repo + "/commits/", StringComparison.Ordinal) && path.EndsWith("/statuses", StringComparison.Ordinal))
            return path == $"{Repo}/commits/{head}/statuses" ? List(BuildStatus) : List();
        return NotFound;
    }

    /// <summary>An Azure DevOps error answer with <paramref name="message"/>, its exception <paramref name="type"/>
    /// (<c>typeName</c> and <c>typeKey</c>).</summary>
    private static (int Status, string Body) Error(
        int status, string message, string type = "Microsoft.TeamFoundation.Git.Server.GitItemNotFoundException") =>
        (status, $$"""{"$id": "1", "innerException": null, "message": "{{message}}", "typeName": "{{type}}", "typeKey": "{{type.Split('.')[^1]}}", "errorCode": 0, "eventId": 3000}""");

    /// <summary>A list answer.</summary>
    private static (int Status, string Body) List(params IEnumerable<string> values)
    {
        List<string> list = [.. values];
        return (200, $$"""{"count": {{N(list.Count)}}, "value": [{{string.Join(", ", list)}}]}""");
    }

    // Data.

    /// <summary>A person of the stub: the profile <c>me</c> and the reviewers.</summary>
    private sealed record Person(string Id, string Name)
    {
        public string Json =>
            $$"""{"displayName": "{{Name}}", "url": "https://spsprodweu5.vssps.visualstudio.com/A0/_apis/Identities/{{Id}}", "id": "{{Id}}", "descriptor": "aad.SGlzdHE"}""";

        public string Reviewer(int vote, bool required = false) =>
            $$"""{"reviewerUrl": "https://dev.azure.com/histq-demo/_apis/git/repositories/{{RepositoryId}}/reviewers/{{Id}}", "vote": {{N(vote)}}, "hasDeclined": false, "isRequired": {{B(required)}}, "displayName": "{{Name}}", "id": "{{Id}}"}""";
    }

    private static readonly Person Me = new("1d2e3f40-5a6b-4c7d-8e9f-0a1b2c3d4e5f", "Stub User");
    private static readonly Person Ada = new("2a3b4c5d-6e7f-4a8b-9c0d-1e2f3a4b5c6d", "Ada Reviewer");
    private static readonly Person Tess = new("3b4c5d6e-7f80-4b9c-8d1e-2f3a4b5c6d7e", "Tess Tester");
    private static readonly Person Rory = new("4c5d6e7f-8091-4cad-9e2f-3a4b5c6d7e8f", "Rory Required");

    /// <summary>The run's threads, votes and completion (after the people it names: static fields start in order).</summary>
    private static readonly Store Written = new();

    private static readonly string Profile = $$"""
        {"displayName": "{{Me.Name}}", "publicAlias": "{{Me.Id}}", "emailAddress": "stub@histq.invalid",
         "coreRevision": 1, "timeStamp": "2026-11-01T10:00:00.1234567+00:00", "id": "{{Me.Id}}", "revision": 1}
        """;

    private const string ProjectJson = $$"""{"id": "{{ProjectId}}", "name": "demo", "state": "wellFormed", "visibility": "private"}""";

    private const string RepositoryJson = $$"""
        {"id": "{{RepositoryId}}", "name": "demo", "project": {{ProjectJson}}, "defaultBranch": "refs/heads/main",
         "remoteUrl": "https://histq-demo@dev.azure.com/histq-demo/demo/_git/demo",
         "sshUrl": "git@ssh.dev.azure.com:v3/histq-demo/demo/demo", "isDisabled": false, "isFork": false}
        """;

    /// <summary>
    /// #1 (from <c>feature</c>, by <c>Stub User</c>, three reviewers, two labels) or #2 (from <c>typo</c>, by <c>Ada
    /// Reviewer</c>, <c>Stub User</c> asked to review); Windows: in <paramref name="status"/> (a status write's
    /// answer: <c>completed</c> with its <c>closedDate</c> and merge commit, <c>abandoned</c> with its
    /// <c>closedDate</c>).
    /// </summary>
    private static string PullRequest(int id, string status = "active")
    {
        bool first = id == 1;
        (string @base, string head) = Commits;
        const string seed = "Adds the feature branch's work.\n\n- `add.txt` is new\n- `gone.txt` is removed\n- `long.txt` says feature";
        string description = first ? GitHubStub.EditedDescription("pr1") ?? seed : "Fixes a typo in the readme.";
        List<string> reviewers;
        lock (Gate)
        {
            reviewers = [.. (Written.Reviewers.GetValueOrDefault(id) ?? [])
                .Select(each => each.Person.Reviewer(each.Vote, each.Required))];
        }

        string labels = first
            ? """[{"id": "6d1f0e2a-1111-4c2b-8a3d-5e6f7a8b9c0d", "name": "enhancement", "active": true}, {"id": "6d1f0e2a-2222-4c2b-8a3d-5e6f7a8b9c0d", "name": "docs", "active": true}]"""
            : "[]";
        string closed = status == "active" ? "" : ", \"closedDate\": \"2026-11-22T12:00:00.1234567Z\"";
        string mergeCommit = status == "completed"
            ? """, "lastMergeCommit": {"commitId": "8888888888888888888888888888888888888888"}"""
            : "";
        return $$"""
            {"repository": {"id": "{{RepositoryId}}", "name": "demo", "project": {{ProjectJson}}},
             "pullRequestId": {{N(id)}}, "codeReviewId": {{N(id)}}, "status": "{{status}}", "createdBy": {{(first ? Me : Ada).Json}},
             "creationDate": "{{(first ? "2026-11-20T09:00:00.1234567Z" : "2026-11-21T10:10:00.1234567Z")}}"{{closed}},
             "title": "{{(first ? "Add feature" : "Fix typo")}}", "description": "{{GitHubStub.JsonText(description)}}",
             "sourceRefName": "refs/heads/{{(first ? "feature" : "typo")}}", "targetRefName": "refs/heads/main",
             "mergeStatus": "succeeded", "isDraft": {{B(first && GitHubStub.ServesDraft)}},
             "lastMergeSourceCommit": {"commitId": "{{(first ? head : TypoSha)}}"},
             "lastMergeTargetCommit": {"commitId": "{{@base}}"}{{mergeCommit}},
             "reviewers": [{{string.Join(", ", reviewers)}}], "labels": {{labels}},
             "url": "https://dev.azure.com/histq-demo/{{ProjectId}}/_apis/git/repositories/{{RepositoryId}}/pullRequests/{{N(id)}}",
             "supportsIterations": true}
            """;
    }

    private static string Commit(string sha, string message, string date) =>
        $$$"""{"commitId": "{{{sha}}}", "comment": "{{{message}}}", "author": {"name": "{{{Me.Name}}}", "email": "stub@histq.invalid", "date": "{{{date}}}"}, "committer": {"name": "{{{Me.Name}}}", "email": "stub@histq.invalid", "date": "{{{date}}}"}}""";

    /// <summary>#1's last iteration's files, as Azure lists them (paths with a leading <c>/</c>).</summary>
    private const string Changes = """
        {"changeEntries": [
          {"changeTrackingId": 1, "changeId": 1, "item": {"path": "/add.txt"}, "changeType": "add"},
          {"changeTrackingId": 2, "changeId": 2, "item": {"path": "/gone.txt"}, "changeType": "delete"},
          {"changeTrackingId": 3, "changeId": 3, "item": {"path": "/long.txt"}, "changeType": "edit"}]}
        """;

    /// <summary><see cref="Changes"/>' change tracking ids by path.</summary>
    private static readonly Dictionary<string, int> TrackingIds = new(StringComparer.Ordinal)
    {
        ["/add.txt"] = 1,
        ["/gone.txt"] = 2,
        ["/long.txt"] = 3,
    };

    /// <summary>A comment of a thread of #1: its id in the thread, the one it answers (0 for none), its author (only the
    /// author may edit or delete it), its dates, its type, who liked it and whether it was deleted (Azure keeps it,
    /// marked).</summary>
    private sealed class Note
    {
        public int Id;
        public int Parent;
        public required Person Author;
        public required string Text;
        public required string Date;
        public string? Updated;
        public string Type = "text";
        public List<Person> Liked = [];
        public bool Deleted;
    }

    /// <summary>A thread of #1: its status (null for a system thread), its <c>threadContext</c> JSON (a file's), its
    /// properties.</summary>
    private sealed class CommentThread
    {
        public int Id;
        public string? Status;
        public string? Context;
        public string Properties = "{}";
        public string Date = "2026-11-21T09:00:00.1234567Z";
        public List<Note> Notes = [];
    }

    private sealed record Reviewer(Person Person, int Vote, bool Required = false);

    /// <summary>
    /// #1's threads as this run left them: a general one two replies deep (<c>Ada Reviewer</c>'s root, liked by
    /// <c>Stub User</c>; <c>Stub User</c>'s reply; <c>Ada Reviewer</c>'s answer to it), a fixed one on line 10 of
    /// <c>long.txt</c>'s new side with a reply, an active one on line 40 of its old side and <c>Ada Reviewer</c>'s vote,
    /// then the written ones, written on 2026-11-22 at 11:00 plus <c>Ticks</c> minutes; each pull request's reviewers
    /// and votes; and (Windows) the merge strategy last completed with. Under <see cref="Gate"/>.
    /// </summary>
    private sealed class Store
    {
        public List<CommentThread> Threads { get; } =
        [
            new CommentThread
            {
                Id = 1, Status = "active", Notes =
                [
                    new Note { Id = 1, Author = Ada, Text = "Looks good overall. Could the readme mention the new file?", Date = "2026-11-21T09:00:00.1234567Z", Liked = [Me] },
                    new Note { Id = 2, Parent = 1, Author = Me, Text = "Added a line in the second push.", Date = "2026-11-21T09:30:00.1234567Z" },
                    new Note { Id = 3, Parent = 2, Author = Ada, Text = "Thanks, that reads well.", Date = "2026-11-21T09:35:00.1234567Z" },
                ],
            },
            new CommentThread
            {
                Id = 2, Status = "fixed", Context = Context("right", 10), Notes =
                [
                    new Note { Id = 1, Author = Tess, Text = "Should this line say feature too?", Date = "2026-11-21T09:10:00.1234567Z" },
                    new Note { Id = 2, Parent = 1, Author = Me, Text = "Yes, it does now.", Date = "2026-11-21T09:40:00.1234567Z" },
                ],
            },
            new CommentThread
            {
                Id = 3, Status = "active", Context = Context("left", 40), Notes =
                [
                    new Note { Id = 1, Author = Ada, Text = "The old wording here was clearer.", Date = "2026-11-21T09:15:00.1234567Z" },
                ],
            },
            new CommentThread
            {
                Id = 4, Status = null,
                Properties = $$$"""{"CodeReviewThreadType": {"$type": "System.String", "$value": "VoteUpdate"}, "CodeReviewVoteResult": {"$type": "System.String", "$value": "10"}, "CodeReviewVotedByTfId": {"$type": "System.String", "$value": "{{{Ada.Id}}}"}, "CodeReviewVotedByDisplayName": {"$type": "System.String", "$value": "{{{Ada.Name}}}"}}""",
                Notes = [new Note { Id = 1, Author = Ada, Text = $"{Ada.Name} voted 10", Date = "2026-11-21T09:50:00.1234567Z", Type = "system" }],
            },
            .. PageSeedThreads(),
        ];

        public Dictionary<int, List<Reviewer>> Reviewers { get; } = new()
        {
            [1] = [new Reviewer(Ada, 10), new Reviewer(Tess, -5), new Reviewer(Rory, 0, Required: true)],
            [2] = [new Reviewer(Me, 0)],
        };

        public int Ticks;

        /// <summary>Windows: the <c>mergeStrategy</c> of the last completion answered; null before one.</summary>
        public string? LastMergeStrategy;

        public string Now()
        {
            Ticks++;
            return $"2026-11-22T11:{Math.Min(Ticks, 59).ToString("00", CultureInfo.InvariantCulture)}:00.1234567Z";
        }
    }

    /// <summary>Windows (for the probe): the <c>mergeStrategy</c> of the last completion the stub answered.</summary>
    internal static string? LastMergeStrategy
    {
        get { lock (Gate) return Written.LastMergeStrategy; }
    }

    /// <summary>With <c>-HistqStubPageSeed YES</c>, #1's extra threads for the page's shot: <c>Stub User</c> pushing a
    /// commit, a by-design general thread (<c>Ada Reviewer</c>), a won't-fix one on <c>add.txt</c>'s line 1 (<c>Rory
    /// Required</c>, a reply), a pending general one (<c>Tess Tester</c>), <c>Tess Tester</c> joining as a reviewer, then
    /// waiting for the author (-5).</summary>
    private static List<CommentThread> PageSeedThreads() => !GitHubStub.SeedsPage ? [] :
    [
        SystemThread(5, "RefUpdate", Me, "2026-11-20T15:00:00.1234567Z", $"{Me.Name} pushed 1 commit",
            "\"CodeReviewRefNewCommitsCount\": {\"$type\": \"System.String\", \"$value\": \"1\"}"),
        new CommentThread
        {
            Id = 6, Status = "byDesign", Date = "2026-11-21T10:00:00.1234567Z",
            Notes = [new Note { Id = 1, Author = Ada, Text = "Why is gone.txt removed rather than emptied?", Date = "2026-11-21T10:00:00.1234567Z" }],
        },
        new CommentThread
        {
            Id = 7, Status = "wontFix", Context = Context("right", 1, "/add.txt"), Date = "2026-11-21T10:30:00.1234567Z",
            Notes =
            [
                new Note { Id = 1, Author = Rory, Text = "Could this file start with a header?", Date = "2026-11-21T10:30:00.1234567Z" },
                new Note { Id = 2, Parent = 1, Author = Me, Text = "It stays one line on purpose.", Date = "2026-11-21T10:45:00.1234567Z" },
            ],
        },
        new CommentThread
        {
            Id = 8, Status = "pending", Date = "2026-11-21T11:00:00.1234567Z",
            Notes = [new Note { Id = 1, Author = Tess, Text = "Waiting on the docs review before I vote again.", Date = "2026-11-21T11:00:00.1234567Z" }],
        },
        SystemThread(9, "ReviewersUpdate", Tess, "2026-11-22T09:55:00.1234567Z", $"{Tess.Name} joined as a reviewer",
            $$"""
            "CodeReviewReviewersUpdatedAddedTfId": {"$type": "System.String", "$value": "{{Tess.Id}}"}, "CodeReviewReviewersUpdatedAddedDisplayName": {"$type": "System.String", "$value": "{{Tess.Name}}"}
            """),
        SystemThread(10, "VoteUpdate", Tess, "2026-11-22T10:00:00.1234567Z", $"{Tess.Name} voted -5",
            "\"CodeReviewVoteResult\": {\"$type\": \"System.String\", \"$value\": \"-5\"}", prefix: "CodeReviewVotedBy"),
    ];

    /// <summary>A system thread of <paramref name="type"/> by <paramref name="person"/> (named by the type's
    /// <c>…ByTfId</c> / <c>…ByDisplayName</c> properties, or <paramref name="prefix"/>'s), its one system comment
    /// <paramref name="text"/> at <paramref name="date"/>, with the <paramref name="extra"/> properties.</summary>
    private static CommentThread SystemThread(int id, string type, Person person, string date, string text, string extra, string? prefix = null)
    {
        string by = prefix ?? (type == "RefUpdate" ? "CodeReviewRefUpdatedBy" : "CodeReviewReviewersUpdatedBy");
        return new CommentThread
        {
            Id = id,
            Status = null,
            Properties = $$"""{"CodeReviewThreadType": {"$type": "System.String", "$value": "{{type}}"}, "{{by}}TfId": {"$type": "System.String", "$value": "{{person.Id}}"}, "{{by}}DisplayName": {"$type": "System.String", "$value": "{{person.Name}}"}, {{extra}}}""",
            Date = date,
            Notes = [new Note { Id = 1, Author = person, Text = text, Date = date, Type = "system" }],
        };
    }

    private static string CommentJson(Note note) =>
        $$"""
        {"id": {{N(note.Id)}}, "parentCommentId": {{N(note.Parent)}}, "author": {{note.Author.Json}},
         "content": "{{GitHubStub.JsonText(note.Text)}}", "publishedDate": "{{note.Date}}",
         "lastUpdatedDate": "{{note.Updated ?? note.Date}}", "lastContentUpdatedDate": "{{note.Updated ?? note.Date}}",
         "commentType": "{{note.Type}}", "usersLiked": [{{string.Join(", ", note.Liked.Select(person => person.Json))}}],
         "isDeleted": {{B(note.Deleted)}}}
        """;

    private static string ThreadJson(CommentThread thread)
    {
        string updated = thread.Notes.Count == 0
            ? thread.Date
            : thread.Notes.Select(note => note.Updated ?? note.Date).Max(StringComparer.Ordinal)!;
        string status = thread.Status is { } value ? $"\"status\": \"{value}\", " : "";
        string context = thread.Context is { } file ? $"\"threadContext\": {file}, " : "";
        return $$"""
            {"id": {{N(thread.Id)}}, "publishedDate": "{{thread.Date}}", "lastUpdatedDate": "{{updated}}",
             "comments": [{{string.Join(", ", thread.Notes.Select(note => CommentJson(note)))}}],
             {{status}}{{context}}"properties": {{thread.Properties}}, "identities": null, "isDeleted": false}
            """;
    }

    /// <summary>Line <paramref name="line"/> of <paramref name="path"/>'s (<c>long.txt</c>'s) new (<c>right</c>) or
    /// old (<c>left</c>) side.</summary>
    private static string Context(string side, int line, string path = "/long.txt") =>
        $$$"""{"filePath": "{{{path}}}", "{{{side}}}FileStart": {"line": {{{N(line)}}}, "offset": 1}, "{{{side}}}FileEnd": {"line": {{{N(line)}}}, "offset": 26}}""";

    /// <summary><c>CommentThreadStatus</c> by number, as a write may send it.</summary>
    private static readonly string[] Statuses = ["unknown", "active", "fixed", "wontFix", "closed", "byDesign", "pending"];

    // Writes.

    /// <summary>
    /// The writes, kept for the run: #1's description (<c>PATCH {PR}</c>); on #1, <c>POST .../threads</c> (a new thread
    /// by <c>Stub User</c>, its <c>status</c> a number or a name; with a <c>threadContext</c> on a file, whose
    /// <c>pullRequestThreadContext.changeTrackingId</c> must be the file's in <see cref="Changes"/>),
    /// <c>POST .../threads/&lt;t&gt;/comments</c> (a reply to <c>parentCommentId</c>), <c>PATCH .../threads/&lt;t&gt;</c>
    /// (its <c>status</c>), <c>PATCH</c> or <c>DELETE .../threads/&lt;t&gt;/comments/&lt;c&gt;</c> (<c>Stub User</c>'s
    /// own only, else 403; a delete marks it deleted) and <c>POST</c> or <c>DELETE</c> its <c>likes</c>; on #1 or #2,
    /// <c>PUT .../reviewers/&lt;guid&gt;</c> (<c>vote</c>; a new reviewer is added). Windows: <c>PATCH {PR}</c> with a
    /// <c>status</c> on #1 or #2 (<see cref="SetStatus"/>, not kept). Anything else is 404.
    /// </summary>
    private static (int Status, string Body) Write(string method, string path, byte[]? body)
    {
        JsonObject json = GitHubStub.Object(body) ?? [];
        // #1's description (`PATCH {PR}`), kept for the next load.
        if (method == "PATCH" && path == Pr1 && GitHubStub.Str(json, "description") is { } text)
        {
            GitHubStub.EditDescription("pr1", text);
            return (200, PullRequest(1));
        }

        // Windows: completion, abandon and reactivate (`PATCH {PR}` with a status).
        if (method == "PATCH" && (path == Pr1 || path == Pr2) && json.ContainsKey("status"))
            return SetStatus(path == Pr1 ? 1 : 2, json);
        string[] parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] @base = [.. Repo.Split('/', StringSplitOptions.RemoveEmptyEntries), "pullrequests"];
        if (parts.Length <= @base.Length + 1 || !parts.Take(@base.Length).SequenceEqual(@base, StringComparer.Ordinal)
            || !int.TryParse(parts[@base.Length], NumberStyles.None, CultureInfo.InvariantCulture, out int number))
        {
            return NotFound;
        }

        string[] rest = parts[(@base.Length + 1)..];
        if (method == "PUT" && rest.Length == 2 && rest[0] == "reviewers")
            return Vote(number, rest[1], GitHubStub.Int(json, "vote"));
        if (number != 1 || rest[0] != "threads")
            return NotFound;
        int? Id(int index) =>
            index < rest.Length && int.TryParse(rest[index], NumberStyles.None, CultureInfo.InvariantCulture, out int id) ? id : null;
        switch (method, rest.Length)
        {
            case ("POST", 1):
                return NewThread(json);
            case ("PATCH", 2):
            {
                if (Id(1) is not { } id || GitHubStub.Str(json, "status") is not { } status || !Statuses.Contains(status))
                    return Error(400, "The thread status is not valid.");
                lock (Gate)
                {
                    if (Written.Threads.FirstOrDefault(each => each.Id == id) is not { } thread)
                        return NotFound;
                    thread.Status = status;
                    return (200, ThreadJson(thread));
                }
            }

            case ("POST", 3) when rest[2] == "comments":
            {
                if (Id(1) is not { } id || GitHubStub.Str(json, "content") is not { Length: > 0 } content)
                    return Error(400, "The comment needs content.");
                int parent = GitHubStub.Int(json, "parentCommentId") ?? 0;
                lock (Gate)
                {
                    if (Written.Threads.FirstOrDefault(each => each.Id == id) is not { } thread)
                        return NotFound;
                    if (parent != 0 && thread.Notes.All(note => note.Id != parent))
                        return NotFound;
                    var note = new Note
                    {
                        Id = thread.Notes.Select(each => each.Id).DefaultIfEmpty(0).Max() + 1,
                        Parent = parent,
                        Author = Me,
                        Text = content,
                        Date = Written.Now(),
                    };
                    thread.Notes.Add(note);
                    return (200, CommentJson(note));
                }
            }

            case ("PATCH", 4) or ("DELETE", 4) or ("POST", 5) or ("DELETE", 5):
                if (rest[2] != "comments" || Id(1) is not { } threadId || Id(3) is not { } local
                    || (rest.Length == 5 && rest[4] != "likes"))
                {
                    return NotFound;
                }

                return Change(method, threadId, local, like: rest.Length == 5, GitHubStub.Str(json, "content"));
            default:
                return NotFound;
        }
    }

    /// <summary>A new active (or the sent status's) thread by <c>Stub User</c> with the sent comments, numbered from
    /// 1.</summary>
    private static (int Status, string Body) NewThread(JsonObject json)
    {
        List<(int Parent, string Text)> sent = json["comments"] is JsonArray comments
            ? [.. comments.Select(item => item as JsonObject)
                .Select(item => (GitHubStub.Int(item, "parentCommentId") ?? 0, GitHubStub.Str(item, "content") ?? ""))]
            : [];
        if (sent.Count == 0 || sent.Any(comment => comment.Text.Length == 0))
            return Error(400, "The thread needs a comment.");
        string status = GitHubStub.Int(json, "status") is { } index && index >= 0 && index < Statuses.Length
            ? Statuses[index]
            : GitHubStub.Str(json, "status") ?? "active";
        string? context = null;
        if (GitHubStub.Child(json, "threadContext") is { } file)
        {
            string? path = GitHubStub.Str(file, "filePath");
            int? tracking = GitHubStub.Int(GitHubStub.Child(json, "pullRequestThreadContext"), "changeTrackingId");
            if (path is null || tracking is null || TrackingIds.GetValueOrDefault(path) != tracking)
                return Error(400, "The thread's file is not in the pull request's last iteration.");
            context = file.ToJsonString();
        }

        lock (Gate)
        {
            string date = Written.Now();
            var thread = new CommentThread
            {
                Id = Written.Threads.Select(each => each.Id).DefaultIfEmpty(0).Max() + 1,
                Status = status,
                Context = context,
                Date = date,
                Notes = [.. sent.Select((comment, index) => new Note
                {
                    Id = index + 1, Parent = comment.Parent, Author = Me, Text = comment.Text, Date = date,
                })],
            };
            Written.Threads.Add(thread);
            return (200, ThreadJson(thread));
        }
    }

    /// <summary>An edit (<paramref name="text"/>) or a delete of <c>Stub User</c>'s own comment, or (<paramref
    /// name="like"/>) a like added or taken back.</summary>
    private static (int Status, string Body) Change(string method, int threadId, int local, bool like, string? text)
    {
        lock (Gate)
        {
            if (Written.Threads.FirstOrDefault(each => each.Id == threadId) is not { } thread
                || thread.Notes.FirstOrDefault(each => each.Id == local && !each.Deleted) is not { } note)
            {
                return NotFound;
            }

            if (like)
            {
                note.Liked.RemoveAll(person => person.Id == Me.Id);
                if (method == "POST")
                    note.Liked.Add(Me);
                return (200, "");
            }

            if (note.Author.Id != Me.Id)
            {
                return Error(403, $"You do not have permission to {(method == "DELETE" ? "delete" : "edit")} this comment.",
                    "Microsoft.TeamFoundation.Framework.Server.UnauthorizedRequestException");
            }

            if (method == "DELETE")
            {
                note.Deleted = true;
                return (200, "");
            }

            if (string.IsNullOrEmpty(text))
                return Error(400, "The comment needs content.");
            note.Text = text;
            note.Updated = Written.Now();
            return (200, CommentJson(note));
        }
    }

    /// <summary>The vote of reviewer <paramref name="id"/> on pull request <paramref name="number"/>, a new reviewer
    /// added; 400 for an unknown vote or person.</summary>
    private static (int Status, string Body) Vote(int number, string id, int? vote)
    {
        if (vote is not (-10 or -5 or 0 or 5 or 10))
            return Error(400, "The vote is not valid.");
        if (new[] { Me, Ada, Tess, Rory }.FirstOrDefault(person => string.Equals(person.Id, id, StringComparison.OrdinalIgnoreCase)) is not { } person)
            return Error(400, "The reviewer is not a member of this project.");
        lock (Gate)
        {
            if (!Written.Reviewers.TryGetValue(number, out List<Reviewer>? reviewers))
                return NotFound;
            int index = reviewers.FindIndex(each => each.Person.Id == person.Id);
            if (index < 0)
            {
                reviewers.Add(new Reviewer(person, vote.Value));
                return (200, person.Reviewer(vote.Value));
            }

            reviewers[index] = reviewers[index] with { Vote = vote.Value };
            return (200, person.Reviewer(vote.Value, reviewers[index].Required));
        }
    }

    /// <summary>
    /// Windows: <c>PATCH {PR}</c> with a <c>status</c> on #1 or #2, none kept. <c>completed</c> (the merge): its
    /// <c>lastMergeSourceCommit.commitId</c> must be the pull request's head (else Azure's 409) and its
    /// <c>completionOptions.mergeStrategy</c> one of Azure's four (else 400); answered completed with its merge commit,
    /// the strategy kept for the probe. <c>abandoned</c> and <c>active</c> are answered so; any other status is 400.
    /// </summary>
    private static (int Status, string Body) SetStatus(int number, JsonObject json)
    {
        switch (GitHubStub.Str(json, "status"))
        {
            case "completed":
                string head = number == 1 ? Commits.Head : TypoSha;
                string? sent = GitHubStub.Str(GitHubStub.Child(json, "lastMergeSourceCommit"), "commitId");
                if (!string.Equals(sent, head, StringComparison.OrdinalIgnoreCase))
                {
                    return Error(409, "TF401181: The pull request cannot be completed because its source branch was updated.",
                        "Microsoft.TeamFoundation.Git.Server.GitPullRequestStaleException");
                }

                string? strategy = GitHubStub.Str(GitHubStub.Child(json, "completionOptions"), "mergeStrategy");
                if (strategy is not ("noFastForward" or "squash" or "rebase" or "rebaseMerge"))
                    return Error(400, "The merge strategy is not valid.", "System.ArgumentException");
                lock (Gate)
                    Written.LastMergeStrategy = strategy;
                return (200, PullRequest(number, "completed"));
            case "abandoned":
                return (200, PullRequest(number, "abandoned"));
            case "active":
                return (200, PullRequest(number));
            default:
                return Error(400, "The pull request status is not valid.", "System.ArgumentException");
        }
    }

    private const string BuildStatus = """
        {"id": 1, "state": "succeeded", "description": "Build succeeded", "context": {"name": "build", "genre": "ci"},
         "creationDate": "2026-11-20T08:50:00.1234567Z", "updatedDate": "2026-11-20T08:55:00.1234567Z"}
        """;

    private const string RejectedPolicy = """
        {"evaluationId": "b1c2d3e4-0002-4a5b-8c6d-7e8f9a0b1c2d", "status": "rejected",
         "configuration": {"isEnabled": true, "isBlocking": true, "type": {"displayName": "Comment requirements"}},
         "startedDate": "2026-11-21T09:50:00.1234567Z", "completedDate": "2026-11-21T09:50:00.1234567Z"}
        """;

    private const string Policy = """
        {"evaluationId": "b1c2d3e4-0001-4a5b-8c6d-7e8f9a0b1c2d", "status": "approved",
         "configuration": {"isEnabled": true, "isBlocking": true, "type": {"displayName": "Minimum number of reviewers"}},
         "startedDate": "2026-11-21T09:50:00.1234567Z", "completedDate": "2026-11-21T09:50:00.1234567Z"}
        """;

    // Windows-only: Microsoft Entra's sign-in, without a browser.

    /// <summary>What the authorize step found in the recorded URL (booleans only), how the loopback listener answered
    /// its callback (null: not delivered) and whether the step ended (<c>Finished</c>: refused, or its callback
    /// answered or failed).</summary>
    internal sealed record AuthorizeCheck(
        bool Endpoint, bool ClientId, bool ResponseCode, bool LoopbackRedirect, bool State, bool S256Challenge,
        bool Scopes, int? CallbackStatus, bool Finished = false);

    /// <summary>A code the authorize step issued, with what its exchange must send again.</summary>
    private sealed record Grant(string ClientId, string RedirectUri, string Challenge);

    private static readonly Dictionary<string, Grant> Grants = new(StringComparer.Ordinal);
    private static AuthorizeCheck? s_lastAuthorize;
    private static string? s_refreshToken;
    private static int s_refreshes;
    private static int s_exchanges;
    private static int s_tokenRefusals;

    /// <summary>The last authorize step's findings; null before one.</summary>
    internal static AuthorizeCheck? LastAuthorize
    {
        get { lock (Gate) return s_lastAuthorize; }
    }

    /// <summary>The token route's answers: codes exchanged, refresh tokens used (each rotated), and refusals.</summary>
    internal static (int Exchanges, int Refreshes, int Refusals) TokenGrants
    {
        get { lock (Gate) return (s_exchanges, s_refreshes, s_tokenRefusals); }
    }

    /// <summary>
    /// The stub's authorize step (Windows-only): under kind azure with BrowserLaunch recording, the last recorded link is
    /// read as Microsoft's authorize URL; when it is one (OAuthCodeFlow.AzureDevOps's endpoint, client id, code
    /// response, <c>http://localhost:&lt;port&gt;</c> redirect, state, S256 challenge, the Azure DevOps scopes) a fake
    /// code is issued and <c>code</c> and <c>state</c> go to the loopback listener in one raw GET to 127.0.0.1:&lt;port&gt;,
    /// on a worker. Call right after the sign-in opened the URL (the listener runs by then). Nothing otherwise.
    /// </summary>
    internal static void AuthorizeRecorded()
    {
        if (!GitHubStub.IsEnabled || GitHubStub.Kind != HostingKind.AzureDevOps || !BrowserLaunch.RecordOnly)
            return;
        IReadOnlyList<string> recorded = BrowserLaunch.Recorded;
        if (recorded.Count == 0 || !Uri.TryCreate(recorded[^1], UriKind.Absolute, out Uri? url))
            return;
        _ = Task.Run(() => AuthorizeAsync(url));
    }

    private static async Task AuthorizeAsync(Uri url)
    {
        string? clientId = GitHubStub.QueryItem(url, "client_id");
        string? redirect = GitHubStub.QueryItem(url, "redirect_uri");
        string? state = GitHubStub.QueryItem(url, "state");
        string? challenge = GitHubStub.QueryItem(url, "code_challenge");
        string[] scopes = (GitHubStub.QueryItem(url, "scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool endpoint = url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.Host == LoginHost && url.AbsolutePath == AuthorizePath;
        int port = 0;
        bool loopback = redirect is not null && redirect.StartsWith("http://localhost:", StringComparison.Ordinal)
            && int.TryParse(redirect["http://localhost:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is > 0 and <= 65535;
        var check = new AuthorizeCheck(
            endpoint,
            ClientId: clientId is not null && clientId == HostingClientIds.Azure,
            ResponseCode: GitHubStub.QueryItem(url, "response_type") == "code",
            LoopbackRedirect: loopback,
            State: !string.IsNullOrEmpty(state),
            S256Challenge: !string.IsNullOrEmpty(challenge) && GitHubStub.QueryItem(url, "code_challenge_method") == "S256",
            Scopes: OAuthCodeFlow.AzureDevOpsScopes.All(scope => scopes.Contains(scope, StringComparer.Ordinal)),
            CallbackStatus: null);
        bool ok = check is { Endpoint: true, ClientId: true, ResponseCode: true, LoopbackRedirect: true, State: true, S256Challenge: true, Scopes: true };
        string code = $"{GitHubStub.Token}.code.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
        lock (Gate)
        {
            s_lastAuthorize = check with { Finished = !ok };
            if (ok)
                Grants[code] = new Grant(clientId!, redirect!, challenge!);
        }

        if (!ok)
            return;
        int? status = null;
        try
        {
            status = await CallbackAsync(port, $"/?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state!)}")
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is SocketException or IOException or TimeoutException or OperationCanceledException
                                          or ObjectDisposedException)
        {
        }

        lock (Gate)
            s_lastAuthorize = check with { CallbackStatus = status, Finished = true };
    }

    /// <summary>One <c>GET <paramref name="target"/></c> on a socket to 127.0.0.1:<paramref name="port"/> (the
    /// browser's return to the listener); the answer's status code, null when it sent no status line.</summary>
    private static async Task<int?> CallbackAsync(int port, string target)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(System.Net.IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
        NetworkStream stream = client.GetStream();
        byte[] request = Encoding.ASCII.GetBytes(
            $"GET {target} HTTP/1.1\r\nHost: localhost:{port.ToString(CultureInfo.InvariantCulture)}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request, timeout.Token).ConfigureAwait(false);
        var answer = new MemoryStream();
        var buffer = new byte[4096];
        while (answer.Length < 16_384)
        {
            int read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            if (read == 0)
                break;
            answer.Write(buffer, 0, read);
        }

        string head = Encoding.ASCII.GetString(answer.ToArray());
        string[] line = head.Split("\r\n", 2)[0].Split(' ');
        return line.Length >= 2 && line[0].StartsWith("HTTP/", StringComparison.Ordinal)
            && int.TryParse(line[1], NumberStyles.None, CultureInfo.InvariantCulture, out int status)
                ? status
                : null;
    }

    /// <summary>The Entra token route: the code exchange and the refresh (see the file's header).</summary>
    private static (int Status, string Body) TokenReply(byte[]? body)
    {
        Dictionary<string, string> form = GitHubStub.Form(body);
        string? clientId = form.GetValueOrDefault("client_id");
        string[] scopes = (form.GetValueOrDefault("scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        lock (Gate)
        {
            if (string.IsNullOrEmpty(clientId) || clientId != HostingClientIds.Azure)
                return Refuse("invalid_request", "AADSTS900144: The request body must contain a valid 'client_id'.");
            if (!OAuthCodeFlow.AzureDevOpsScopes.All(scope => scopes.Contains(scope, StringComparer.Ordinal)))
                return Refuse("invalid_scope", "AADSTS70011: The provided value for the input parameter 'scope' is not valid.");
            switch (form.GetValueOrDefault("grant_type"))
            {
                case "authorization_code":
                    string code = form.GetValueOrDefault("code") ?? "";
                    // A code is used once.
                    if (!Grants.Remove(code, out Grant? grant) || grant.ClientId != clientId
                        || form.GetValueOrDefault("redirect_uri") != grant.RedirectUri
                        || form.GetValueOrDefault("code_verifier") is not { Length: > 0 } verifier
                        || Challenge(verifier) != grant.Challenge)
                    {
                        return Refuse("invalid_grant", "AADSTS70008: The provided authorization code or refresh token has expired or is not valid.");
                    }

                    s_exchanges++;
                    return TokenAnswer();
                case "refresh_token":
                    if (s_refreshToken is null || form.GetValueOrDefault("refresh_token") != s_refreshToken)
                        return Refuse("invalid_grant", "AADSTS70000: The provided refresh token is not valid.");
                    s_refreshes++;
                    return TokenAnswer();
                default:
                    return Refuse("unsupported_grant_type", "AADSTS70003: The app requested an unsupported grant type.");
            }
        }
    }

    /// <summary>Entra's error answer (400), counted. Under <see cref="Gate"/>.</summary>
    private static (int Status, string Body) Refuse(string error, string description)
    {
        s_tokenRefusals++;
        return (400, $$"""{"error": "{{error}}", "error_description": "{{description}}", "error_codes": [70008]}""");
    }

    /// <summary>A token answer: <see cref="SignInToken"/> and a new refresh token (the last one is used up). Under
    /// <see cref="Gate"/>.</summary>
    private static (int Status, string Body) TokenAnswer()
    {
        s_refreshToken = $"{GitHubStub.Token}.refresh.{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
        return (200, $$"""
            {"token_type": "Bearer", "scope": "499b84ac-1321-427f-aa17-267ca6975798/user_impersonation",
             "expires_in": 3599, "ext_expires_in": 3599, "access_token": "{{SignInToken}}", "refresh_token": "{{s_refreshToken}}"}
            """);
    }

    /// <summary>PKCE S256: the verifier's SHA-256 in base64url without padding.</summary>
    private static string Challenge(string verifier) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
#endif
