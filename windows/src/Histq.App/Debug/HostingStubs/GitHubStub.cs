#if HISTQ_QA
// QA builds `-HistqGitHubStub YES`: the code host side of the app without GitHub. HostingHttp.Client is replaced at
// launch (Install, before any window opens) by a client whose only handler is GitHubStubHandler, so every hosting
// request of the app (the clients, the tab's HostingStore, the Integrations pane's token check, DeviceFlow,
// OAuthCodeFlow and the refresher's renewals, all made without a client of their own) is answered in process from the
// JSON below; no request leaves the process, and one for a host the stub does not serve fails closed (no answer, never
// forwarded) and is counted. The tab's HostingStore uses the repository `stub/stub` on github.com with the fake token
// `histq_stub_fake_token` (StubHost, the Mac's `isStub`). Links the user opens are recorded, not launched
// (BrowserLaunch.RecordOnly). Every request is counted (Ledger): answered by the stub, answered 404 by it, refused
// (a host it does not serve) and bypassed (a HostingHttp load that never reached it), so a probe asserts zero
// requests outside the stub.
//
// The data (the Mac's, unchanged): user `stub`, open pull request #1 "Add feature" (`feature` into `main`, 2 commits,
// 1 changed file, 1 review, 2 comments, 1 check run) by `stub` with two review threads on `feature.txt` in review 701
// (A on lines 4-6 with `stub`'s reply, unresolved; B on line 10, resolved) between `reviewer`'s comment and `stub`'s,
// mergeable as `-HistqPRMergeable true|false|null|merged|behind` says (default true), open issue #2 assigned to `stub`
// with 2 comments, every comment with its node id, reactions and rights, the repository's labels, assignable users and
// collaborators, default branch `main`, the clone picker's `/user/repos`, and the writes of PR #1 and issue #2 (merge,
// a 409 when not pinned to the head, review, comments, close/reopen, a reply to a thread's root, edits and deletes of
// seeded comments, new inline comments, the pending review, reactions, hide/unhide, resolve/unresolve, a create that
// always makes PR #3) kept in memory for the next load, the merged box's Revert of #1 (it opens #3, nothing kept); 404
// for anything else on api.github.com. The flags
// `-HistqStubFailWrites YES`, `-HistqPRDraft YES`, `-HistqStubPageSeed YES`, `-HistqGitHubStubPageSize <n>`,
// `-HistqGitHubStubFiles <n>`, `-HistqPRStubComments <n>` and `-HistqGitHubStubDelay "<ms>[,<path part>=<ms>...]"`
// work as on the Mac.
//
// Differences from the Mac stub:
// - The Mac stub has its own URLSession (GitHubStub.session) used only by the stub's client, the rest of the app still
//   reaching the network; here the shared HostingHttp.Client itself is replaced, so nothing in the app can reach a
//   real host while the flag is on (the VM has internet: a stub run asserts zero non-stub requests).
// - Windows-only routes (not in the Mac stub): GitHub's device flow on github.com, `POST /login/device/code` (a fake
//   device code, user code `STUB-<n>`, verification URI https://github.com/login/device without a code in it,
//   interval 1 s) and `POST /login/oauth/access_token` (`authorization_pending` on a code's first poll, then
//   `histq_stub_fake_token`; the stub sends no refresh token, so no `#oauth` record is written; a refresh grant gets
//   `bad_refresh_token`), so `-HistqSignInRun` drives Add Account on the stub. `GET /user` is the Mac's route.
// - Windows-only routes for the pull request page's sidebar edits on #1 (`POST pulls/1/requested_reviewers`,
//   `POST issues/1/labels`, `POST issues/1/assignees`; the Mac stub answers them on #3 only, for Create PR): answered as
//   #3's, nothing kept, so `-HistqPrRun stub` drives Perform(RequestReviewers / AddLabels / AddAssignees). Every other
//   write of the phase-9 page (merge, update branch, delete and restore branch, review, inline comment, close and
//   reopen, the pending review's GraphQL mutations) is the Mac's route; as on the Mac, a merge or a close is not kept
//   (#1 reads open again on the reload).
// - The clone picker's `GET /user/repos` lists the Mac's five repositories, but each `clone_url` is a local bare
//   repository under C:\HistqQA\data\m8-pr-stub\hosted (HostedClones, made by `qa-data.sh pr-stub-repo`) instead of
//   https://github.com/<owner>/<name>.git, so a clone picked from the stub never reaches the network (task 10.6). The
//   issue routes (#2's detail, comments, timeline, reactions and extras, its comment and close/reopen) and the create
//   (#3, which Windows then opens in panel 2 with the routes #3 already had) are the Mac's.
// - `-HistqHostingStubKind gitlab` (with `-HistqGitHubStub YES`, the Mac's flag scheme) makes the tab's stub GitLab's
//   (GitLabStub, gitlab.com through GitLabClient); under it the handler answers only gitlab.com and refuses (and
//   counts) api.github.com and github.com, where the Mac's protocol answers every stub host whatever the kind. The
//   Welcome clone picker, still GitHub's on the Mac, then lists through the GitLab stub client (StubHost), whose
//   project list the stub answers 404. `-HistqHostingStubKind bitbucket` and `bbdc` (task 14.3, the Mac's flag values)
//   do the same with BitbucketStub (BitbucketCloudClient, answered on api.bitbucket.org alone) and BitbucketDCStub
//   (BitbucketDCClient under `/bitbucket`, answered on bitbucket.example.com alone, `X-AUSERNAME: stub` on each
//   answer); every other host is refused and counted. `-HistqHostingStubKind azure` (task 16.3, the Mac's value) does the
//   same with AzureDevOpsStub (AzureDevOpsClient, answered on dev.azure.com and app.vssps.visualstudio.com, and on
//   login.microsoftonline.com for the Entra token route `POST /organizations/oauth2/v2.0/token` alone, a Windows-only
//   route of the sign-in); every other host and path is refused and counted. Its answers wait for #1's commits to be
//   read in the opened repository first (AzureDevOpsStub.ReadyAsync); the sign-in's access token (SignInToken, over
//   2560 bytes) counts as the stub's, not a foreign one.
// - The request counters (Ledger), the refused-host failure and the foreign token count are Windows additions.
// - Windows: the real avatars' image hosts (phase 18; the Mac stub draws avatars instead of loading them), answered under
//   every kind, GET only: gravatar.com and www.gravatar.com `/avatar/<sha256>` (AvatarPng, an 8 x 8 PNG, for the
//   hashes of the QA fixtures' authors, AvatarAuthors; 404 for any other hash, so both the picture and the miss paths
//   run) and avatars.githubusercontent.com `/u/<id>` or `/<login>` (AvatarPng). They are counted apart
//   (Ledger.AvatarAnswered, by route template and status), never in Answered or the routes, as the avatar loads stay
//   out of the hosting counts; AvatarSources.FetchObserver feeds Ledger.AvatarFetches. A request to any other image
//   host is refused and counted as non-stub, as every other host.
// - The pull request routes the Conversation's open, its re-reads and the reply/resolve/react actions use are the
//   Mac's (pulls/1, its reviews, review comments and replies, commits, files, issue comments, timeline, check-runs,
//   GraphQL thread states, resolve/unresolve, viewer states, reactions); `-HistqPrRun stub` (QaPrRun) drives them at
//   `-HistqGitHubStubDelay 300` and reads DelayMs. As on the Mac, a reply (814) and a resolve answer but are not kept
//   for the next load.
// - A delayed answer waits with Task.Delay (cancelled with its request) instead of a run loop timer.
// - Paging (`-HistqGitHubStubPageSize`) answers api.github.com (`Link`) and, under kind gitlab, gitlab.com
//   (`X-Next-Page`, empty on the last page, and `X-Total-Pages`), as on the Mac.
// - Swift's JSONSerialization request reads are System.Text.Json reads (a number read as Int must fit an int).
//
// Ported from GitHubStub.swift at 76522de.
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Histq.App.Support;
using Histq.Core;

namespace Histq.App;

internal static class GitHubStub
{
    private static readonly LaunchFlags Flags = new([.. Environment.GetCommandLineArgs().Skip(1)]);

    /// <summary>The flag that turns the stub on (<c>-HistqGitHubStub YES</c>, as on the Mac).</summary>
    internal const string Flag = "-HistqGitHubStub";

    /// <summary>QA builds <c>-HistqGitHubStub YES</c>: the stub answers every hosting request.</summary>
    internal static bool IsEnabled { get; } = Yes(Flags.String(Flag));

    internal static readonly HostedRepository Repository = new("github.com", "stub", "stub");

    /// <summary><c>-HistqHostingStubKind gitlab|bitbucket|bbdc|azure</c> (with <see cref="Flag"/> YES, the Mac's
    /// values): the tab's stub is GitLab's (<see cref="GitLabStub"/>, the handler answering only gitlab.com), Bitbucket
    /// Cloud's (<see cref="BitbucketStub"/>, only api.bitbucket.org), Bitbucket Data Center's
    /// (<see cref="BitbucketDCStub"/>, only its host) or Azure DevOps's (<see cref="AzureDevOpsStub"/>, only its hosts
    /// and the Entra token route); any other value or none: GitHub's.</summary>
    internal static HostingKind Kind { get; } = Flags.String("-HistqHostingStubKind") switch
    {
        "gitlab" => HostingKind.GitLab,
        "bitbucket" => HostingKind.BitbucketCloud,
        "bbdc" => HostingKind.BitbucketDataCenter,
        "azure" => HostingKind.AzureDevOps,
        _ => HostingKind.GitHub,
    };

    /// <summary>The stub is on and serves GitLab (<see cref="Kind"/>).</summary>
    internal static bool IsGitLab => IsEnabled && Kind == HostingKind.GitLab;

    /// <summary>The stub is on and serves Bitbucket Cloud or Data Center (<see cref="Kind"/>).</summary>
    internal static bool IsBitbucket =>
        IsEnabled && Kind is HostingKind.BitbucketCloud or HostingKind.BitbucketDataCenter;

    /// <summary>The stub is on and serves Azure DevOps (<see cref="Kind"/>, task 16.3).</summary>
    internal static bool IsAzure => IsEnabled && Kind == HostingKind.AzureDevOps;

    /// <summary>The one host the handler answers under a GitLab or Bitbucket kind; Azure DevOps's API host under its
    /// kind (it also answers the profile host and the Entra token route, <see cref="AzureDevOpsStub.Serves"/>); null
    /// under GitHub's (api.github.com and github.com).</summary>
    internal static string? KindHost => Kind switch
    {
        HostingKind.GitLab => GitLabStub.Repository.Host,
        HostingKind.BitbucketCloud => BitbucketStub.ApiHost,
        HostingKind.BitbucketDataCenter => BitbucketDCStub.Repository.Host,
        HostingKind.AzureDevOps => AzureDevOpsStub.Repository.Host,
        _ => null,
    };

    /// <summary>Never a real token: nothing leaves the stub.</summary>
    internal const string Token = "histq_stub_fake_token";

    /// <summary>Windows: the image hosts the stub answers under every kind (the real avatars' loads).</summary>
    internal static readonly string[] AvatarHosts = ["gravatar.com", "www.gravatar.com", "avatars.githubusercontent.com"];

    /// <summary>Windows: the authors of the QA fixtures whose Gravatar answers <see cref="AvatarPng"/>: the graph and
    /// the other <c>qa-data.sh fixtures</c> repos (fixture@), the perf fixtures (big@, deep@, many@) and
    /// <c>pr-stub-repo</c> (qa-m8@). Any other hash (the author-filter prep's other@) gets a 404.</summary>
    private static readonly HashSet<string> AvatarAuthors = new(
        new[] { "fixture@histq.invalid", "big@histq.invalid", "deep@histq.invalid", "many@histq.invalid", "qa-m8@histq.invalid" }
            .Select(AvatarSources.Hash),
        StringComparer.Ordinal);

    /// <summary>Windows: the stub's avatar picture, an 8 x 8 PNG of one blue (made by a script, not typed).</summary>
    private static readonly byte[] AvatarPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAEUlEQVR42mPQb/uNFTEMLQkAAD5sAXJoqM8AAAAASUVORK5CYII=");

    /// <summary>PR #1's head commit (the stub's check runs belong to it).</summary>
    internal const string HeadSha = "1111111111111111111111111111111111111111";

    internal const string BaseSha = "2222222222222222222222222222222222222222";

    /// <summary>A head PR #1 had before a push: a merge pinned to it gets GitHub's 409.</summary>
    internal const string StaleSha = "6666666666666666666666666666666666666666";

    /// <summary><c>-HistqStubFailWrites YES</c>: every write and GraphQL mutation gets a 500; reads still answer.</summary>
    internal static bool FailsWrites { get; } = Yes(Flags.String("-HistqStubFailWrites"));

    /// <summary><c>-HistqPRDraft YES</c>: #1 is a draft.</summary>
    internal static bool ServesDraft { get; } = Yes(Flags.String("-HistqPRDraft"));

    /// <summary><c>-HistqStubPageSeed YES</c>: the extra data of the host-like pages.</summary>
    internal static bool SeedsPage { get; } = Yes(Flags.String("-HistqStubPageSeed"));

    /// <summary><c>-HistqPRStubComments &lt;n&gt;</c> (at most 600): #1's general comments are n generated ones.</summary>
    internal static int? GeneratedCount { get; } = Flags.Int("-HistqPRStubComments") is { } count && count >= 0
        ? Math.Min(count, 600)
        : null;

    /// <summary><c>-HistqGitHubStubFiles &lt;n&gt;</c>: how many files #1 changes; null without the flag.</summary>
    private static readonly int? FileCount = Flags.Int("-HistqGitHubStubFiles");

    private static readonly string? MergeableFlag = Flags.String("-HistqPRMergeable");

    private static readonly JsonSerializerOptions TextOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly object Gate = new();

    /// <summary>The descriptions this run edited, by item (<c>pr1</c>, <c>issue2</c>).</summary>
    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.Ordinal);

    private static readonly Writes Written = new();

    private static readonly Lazy<HostingStore.StubHost?> LazyStubHost = new(() =>
        !IsEnabled ? null
        : Kind switch
        {
            HostingKind.GitLab => new HostingStore.StubHost(GitLabStub.Client(), GitLabStub.Repository),
            HostingKind.BitbucketCloud => new HostingStore.StubHost(BitbucketStub.Client(), BitbucketStub.Repository),
            HostingKind.BitbucketDataCenter => new HostingStore.StubHost(BitbucketDCStub.Client(), BitbucketDCStub.Repository),
            HostingKind.AzureDevOps => new HostingStore.StubHost(AzureDevOpsStub.Client(), AzureDevOpsStub.Repository),
            _ => new HostingStore.StubHost(new GitHubClient(Repository.Host, Token), Repository),
        });

    private static int s_installed;

    private static bool Yes(string? value) => string.Equals(value, "YES", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// With <c>-HistqGitHubStub YES</c>, routes every hosting request to the stub: HostingHttp.Client becomes the stub's
    /// client, HostingHttp.RequestObserver feeds <see cref="Ledger"/>, and BrowserLaunch records links instead of
    /// opening them. Call once at launch, before any window opens; nothing without the flag. UI thread.
    /// </summary>
    internal static void InstallIfEnabled()
    {
        if (!IsEnabled || Interlocked.Exchange(ref s_installed, 1) == 1)
            return;
        HostingHttp.Client = new HttpClient(new GitHubStubHandler(), disposeHandler: true);
        HostingHttp.RequestObserver = (method, url, _, _, _) => Ledger.Observe(method, url);
        // Before any window opens: the graph's first draw can start avatar loads.
        AvatarSources.FetchObserver = Ledger.AvatarFetched;
        BrowserLaunch.RecordOnly = true;
    }

    /// <summary>The tab's stub client and repository (the Mac's <c>GitHubStub.hosting()</c>: GitHub's, or GitLab's,
    /// Bitbucket's, Data Center's or Azure DevOps's by <see cref="Kind"/>), one instance for the run; null without the
    /// flag. Read after
    /// <see cref="InstallIfEnabled"/>.</summary>
    internal static HostingStore.StubHost? StubHost => LazyStubHost.Value;

    /// <summary><paramref name="text"/> as the inside of a JSON string literal.</summary>
    internal static string JsonText(string text)
    {
        string quoted = JsonSerializer.Serialize(text, TextOptions);
        return quoted.Length >= 2 ? quoted[1..^1] : "";
    }

    /// <summary>Escapes text for an HTML text node or a quoted attribute value (the Mac's HostedHTML.escape).</summary>
    internal static string Escape(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (char character in text)
        {
            result.Append(character switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&#39;",
                _ => character.ToString(),
            });
        }

        return result.ToString();
    }

    /// <summary>The description <paramref name="item"/> was edited to this run; null while it is the seed's.</summary>
    internal static string? EditedDescription(string item)
    {
        lock (Gate)
            return Descriptions.GetValueOrDefault(item);
    }

    /// <summary>Keeps <paramref name="text"/> as <paramref name="item"/>'s description for the next load.</summary>
    internal static void EditDescription(string item, string text)
    {
        lock (Gate)
            Descriptions[item] = text;
    }

    /// <summary>The text of a description write's JSON body (<paramref name="key"/>: GitHub's <c>body</c>, else
    /// <c>description</c>); null without one.</summary>
    internal static string? DescriptionWrite(byte[]? body, string key = "description") => Str(Object(body), key);

    /// <summary>Whether a request is a write: anything but a GET, except a GraphQL query (a read sent as a POST).</summary>
    internal static bool IsWrite(string method, Uri url, byte[]? body)
    {
        if (method == "GET")
            return false;
        if (!url.AbsolutePath.EndsWith("/graphql", StringComparison.Ordinal))
            return true;
        return (Str(Object(body), "query") ?? "").Trim().StartsWith("mutation", StringComparison.Ordinal);
    }

    // JSON reads (the Mac's JSONSerialization casts).

    internal static JsonObject? Object(byte[]? body)
    {
        if (body is null || body.Length == 0)
            return null;
        try
        {
            return JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? Str(JsonObject? json, string key) =>
        json?[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    internal static int? Int(JsonObject? json, string key) =>
        json?[key] is JsonValue value && value.GetValueKind() == JsonValueKind.Number && value.TryGetValue(out int number)
            ? number
            : null;

    internal static JsonObject? Child(JsonObject? json, string key) => json?[key] as JsonObject;

    // The routes.

    private static readonly (int Status, string Body) NotFound = (404, """{"message": "Not Found"}""");

    /// <summary>The status and JSON body for a request to api.github.com (<paramref name="body"/>: the request's).</summary>
    internal static (int Status, string Body) Reply(string method, Uri url, byte[]? body)
    {
        string repo = $"/repos/{Repository.Owner}/{Repository.Name}";
        if (url.Host != "api.github.com")
            return NotFound;
        string path = url.AbsolutePath;
        // The PR detail's actions answer as GitHub does, so their flows run in a stub launch.
        switch (method)
        {
            case "PUT" when path == $"{repo}/pulls/1/merge":
                // GitHub refuses a merge pinned to another head than the current one.
                if (Str(Object(body), "sha") != HeadSha)
                    return (409, """{"message": "Head branch was modified. Review and try the merge again."}""");
                return (200, $$"""{"sha": "{{HeadSha}}", "merged": true, "message": "Merged"}""");
            case "PUT" when path == $"{repo}/pulls/1/update-branch":
                return (202, """{"message": "Updating pull request branch.", "url": "https://github.com/stub/stub/pull/1"}""");
            // The head branch of #1, `feature`: deleted and restored for the rest of the run (the merged box).
            case "DELETE" when path == $"{repo}/git/refs/heads/feature":
                lock (Gate)
                    Written.HeadBranchDeleted = true;
                return (204, "");
            case "POST" when path == $"{repo}/git/refs":
                lock (Gate)
                    Written.HeadBranchDeleted = false;
                return (201, $$"""{"ref": "refs/heads/feature", "object": {"sha": "{{HeadSha}}"} }""");
            case "POST" when path == $"{repo}/pulls/1/reviews":
                return (200, Review);
            case "POST" when path == $"{repo}/issues/1/comments":
                return (201, ConversationComment(PullSeed[0], 1));
            case "PATCH" when path == $"{repo}/issues/1":
                return (200, PullAsIssue);
            // #1's and #2's description (`body`), kept for the next load.
            case "PATCH" when path == $"{repo}/pulls/1":
                if (DescriptionWrite(body, "body") is not { } text)
                    return (422, """{"message": "Validation Failed"}""");
                EditDescription("pr1", text);
                return (200, Pull(1, full: true));
            case "POST" when path == $"{repo}/issues/2/comments":
                return (201, ConversationComment(IssueSeed[1], 2));
            case "PATCH" when path == $"{repo}/issues/2":
                if (DescriptionWrite(body, "body") is { } issueText)
                    EditDescription("issue2", issueText);
                return (200, Issue);
            // A create always makes #3, whatever the form sent; its follow-ups succeed.
            case "POST" when path == $"{repo}/pulls":
                return (201, Pull(3, full: true));
            case "POST" when path == $"{repo}/pulls/3/requested_reviewers":
                return (201, Pull(3, full: true));
            case "POST" when path == $"{repo}/issues/3/labels":
                return (200, $"[{Labels}]");
            case "POST" when path == $"{repo}/issues/3/assignees":
                return (201, Pull(3, full: true));
            // Windows-only: #1's sidebar edits (the Mac stub answers them on #3 only), answered as #3's; nothing kept.
            case "POST" when path == $"{repo}/pulls/1/requested_reviewers":
                return (201, Pull(1, full: true));
            case "POST" when path == $"{repo}/issues/1/labels":
                return (200, $"[{Labels}]");
            case "POST" when path == $"{repo}/issues/1/assignees":
                return (201, Pull(1, full: true));
            case "POST" when path == $"{repo}/pulls/1/comments":
                return NewReviewComment(body);
            // GitHub refuses a reply to a reply or to an unknown comment: only the two roots take one.
            case "POST" when path.StartsWith($"{repo}/pulls/1/comments/", StringComparison.Ordinal)
                && path.EndsWith("/replies", StringComparison.Ordinal):
                string[] segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (!int.TryParse(segments[^2], NumberStyles.None, CultureInfo.InvariantCulture, out int root)
                    || root is not (811 or 813))
                {
                    return NotFound;
                }

                return (201, ReviewComment(814, 703, root, "Thanks, done.", "17:00"));
            case "PATCH" or "DELETE" when path.StartsWith($"{repo}/issues/comments/", StringComparison.Ordinal)
                || path.StartsWith($"{repo}/pulls/comments/", StringComparison.Ordinal):
                return Write(method, path[(repo.Length + 1)..], body);
            case "POST" when path == "/graphql":
                return GraphQL(body);
            case "GET":
                break;
            default:
                return NotFound;
        }

        if (path == "/user")
            return (200, User);
        if (path == "/user/repos")
            return (200, UserRepos);
        if (path == repo)
            return (200, """{"full_name": "stub/stub", "default_branch": "main"}""");
        if (path == $"{repo}/labels")
            return (200, $"[{Labels}]");
        if (path == $"{repo}/assignees" || path == $"{repo}/collaborators")
            return (200, $"[{User}, {Reviewer}]");
        if (path == $"{repo}/pulls")
            return (200, $"[{Pull(1, full: false)}]");
        if (path == $"{repo}/pulls/1")
            return (200, Pull(1, full: true));
        if (path == $"{repo}/git/ref/heads/feature")
        {
            lock (Gate)
            {
                if (Written.HeadBranchDeleted)
                    return NotFound;
            }

            return (200, $$"""{"ref": "refs/heads/feature", "object": {"sha": "{{HeadSha}}"} }""");
        }

        if (path == $"{repo}/pulls/1/reviews")
            return (200, $"[{Review}, {ReplyReview}]");
        if (path == $"{repo}/pulls/1/comments")
            return (200, ReviewComments());
        if (path == $"{repo}/pulls/1/commits")
            return (200, Commits);
        if (path == $"{repo}/pulls/1/files")
            return (200, Appending([.. GeneratedFiles(1).Select(GeneratedFile)], Files));
        if (path == $"{repo}/pulls/3")
            return (200, Pull(3, full: true));
        if (path == $"{repo}/pulls/3/reviews" || path == $"{repo}/pulls/3/comments" || path == $"{repo}/pulls/3/files"
            || path == $"{repo}/issues/3/comments")
        {
            return (200, "[]");
        }

        if (path == $"{repo}/pulls/3/commits")
            return (200, $"[{CreatedCommit}]");
        if (path == $"{repo}/issues")
            return (200, $"[{Issue}, {PullAsIssue}]");
        if (path == $"{repo}/issues/1")
            return (200, PullAsIssue);
        if (path == $"{repo}/issues/2")
            return (200, Issue);
        if (path == $"{repo}/issues/1/comments")
            return (200, $"[{PullComments()}]");
        if (path == $"{repo}/issues/2/comments")
            return (200, "[" + string.Join(", ", WrittenSeeds(IssueSeed).Select(seed => ConversationComment(seed, 2))) + "]");
        // The history entries (`-HistqStubPageSeed YES` only; GitHub's timeline also lists the comments and reviews,
        // which the client leaves out).
        if (path.StartsWith($"{repo}/issues/", StringComparison.Ordinal) && path.EndsWith("/timeline", StringComparison.Ordinal))
        {
            if (!SeedsPage)
                return (200, "[]");
            return (200, path == $"{repo}/issues/1/timeline" ? PullTimeline
                : path == $"{repo}/issues/2/timeline" ? IssueTimeline : "[]");
        }

        if (path == $"{repo}/commits/{HeadSha}/check-runs" || path == $"{repo}/commits/feature/check-runs")
            return (200, $$"""{"total_count": 1, "check_runs": [{{CheckRun}}]}""");
        if (path.StartsWith($"{repo}/commits/", StringComparison.Ordinal) && path.EndsWith("/check-runs", StringComparison.Ordinal))
            return (200, """{"total_count": 0, "check_runs": []}""");
        if (path == "/search/issues")
        {
            string q = QueryItem(url, "q") ?? "";
            if (!q.Contains($"repo:{Repository.FullName}", StringComparison.Ordinal))
                return (200, Search([]));
            if (q.Contains("author:@me", StringComparison.Ordinal))
                return (200, Search([PullAsIssue]));
            if (q.Contains("assignee:@me", StringComparison.Ordinal))
                return (200, Search([Issue]));
            // `stub` opened #1, so no pull request asks them for a review: the card's empty state.
            return (200, Search([]));
        }

        return NotFound;
    }

    /// <summary>The value of the query item <paramref name="name"/> (percent-decoded), or null.</summary>
    internal static string? QueryItem(Uri url, string name)
    {
        string query = url.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        foreach (string item in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = item.Split('=', 2);
            if (string.Equals(Uri.UnescapeDataString(pair[0]), name, StringComparison.Ordinal))
                return pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : "";
        }

        return null;
    }

    // Windows-only: GitHub's device flow on github.com.

    /// <summary>The device flow's verification page, without a code in it.</summary>
    internal const string VerificationUri = "https://github.com/login/device";

    private static readonly Dictionary<string, int> DevicePolls = new(StringComparer.Ordinal);

    /// <summary>
    /// GitHub's device flow (Windows-only routes, not in the Mac stub): <c>POST /login/device/code</c> gives a fake
    /// device code and user code (interval 1 s); <c>POST /login/oauth/access_token</c> answers
    /// <c>authorization_pending</c> to a code's first poll, then <see cref="Token"/> (no refresh token); an unknown
    /// code is <c>incorrect_device_code</c>, a refresh <c>bad_refresh_token</c>,
    /// a missing client id <c>incorrect_client_credentials</c>, each in a 200 as GitHub sends them. 404 otherwise.
    /// </summary>
    internal static (int Status, string Body) WebReply(string method, Uri url, byte[]? body)
    {
        if (url.Host != "github.com" || method != "POST")
            return NotFound;
        Dictionary<string, string> form = Form(body);
        if (url.AbsolutePath is "/login/device/code" or "/login/oauth/access_token"
            && string.IsNullOrEmpty(form.GetValueOrDefault("client_id")))
        {
            return (200, """{"error": "incorrect_client_credentials", "error_description": "The client_id is not valid."}""");
        }

        switch (url.AbsolutePath)
        {
            case "/login/device/code":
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
            case "/login/oauth/access_token":
                string grant = form.GetValueOrDefault("grant_type") ?? "";
                if (grant == "refresh_token")
                    return (200, """{"error": "bad_refresh_token", "error_description": "The refresh token passed is incorrect or expired."}""");
                if (grant != "urn:ietf:params:oauth:grant-type:device_code")
                    return (200, """{"error": "unsupported_grant_type", "error_description": "The grant type is not supported."}""");
                int polls;
                lock (Gate)
                {
                    string device = form.GetValueOrDefault("device_code") ?? "";
                    if (!DevicePolls.TryGetValue(device, out polls))
                        return (200, """{"error": "incorrect_device_code", "error_description": "The device_code provided is not valid."}""");
                    DevicePolls[device] = polls + 1;
                }

                return polls == 0
                    ? (200, """{"error": "authorization_pending", "error_description": "The authorization request is still pending."}""")
                    : (200, $$"""{"access_token": "{{Token}}", "token_type": "bearer", "scope": "repo,read:org,workflow"}""");
            default:
                return NotFound;
        }
    }

    /// <summary>An <c>application/x-www-form-urlencoded</c> body's fields (the first of each name).</summary>
    internal static Dictionary<string, string> Form(byte[]? body)
    {
        var form = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body is null)
            return form;
        foreach (string item in Encoding.UTF8.GetString(body).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = item.Split('=', 2);
            string name = Uri.UnescapeDataString(pair[0].Replace('+', ' '));
            form.TryAdd(name, pair.Length == 2 ? Uri.UnescapeDataString(pair[1].Replace('+', ' ')) : "");
        }

        return form;
    }

    // What this run wrote.

    /// <summary>What this run wrote to the seeded comments: their new bodies (raw markdown) and the deleted ones, by
    /// REST path after the repository (<c>issues/comments/&lt;id&gt;</c>, <c>pulls/comments/&lt;id&gt;</c>), whether
    /// <c>stub</c> has each reaction it added or removed (by node id and REST content), #1's head branch, the new
    /// inline comments, the pending review and the hidden comments. Under <see cref="Gate"/>.</summary>
    private sealed class Writes
    {
        public Dictionary<string, string> Edits { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Deleted { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, bool>> Reactions { get; } = new(StringComparer.Ordinal);
        public bool HeadBranchDeleted { get; set; }
        public List<NewComment> Inline { get; } = [];
        public bool PendingExists { get; set; } = SeedsPage;
        public bool PendingSeedKept { get; set; } = SeedsPage;
        public List<PendingComment> Pending { get; } = [];
        public Dictionary<int, string> PendingEdits { get; } = new();
        public HashSet<int> PendingDeleted { get; } = [];
        public Dictionary<string, string> Minimized { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Unminimized { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, bool> ReactionsOf(string node) =>
            Reactions.TryGetValue(node, out Dictionary<string, bool>? written) ? written : new Dictionary<string, bool>();
    }

    /// <summary>A comment of the pending review: on a line (<see cref="ReplyTo"/> null) or a reply to thread A or B's
    /// root.</summary>
    private sealed record PendingComment(int Id, string Path, int Line, string Side, int? StartLine, int? ReplyTo, string Body);

    /// <summary>A new inline comment on #1 as it was posted.</summary>
    private sealed record NewComment(int Id, string Path, int Line, string Side, int? StartLine, string? StartSide, string Body);

    /// <summary>A reaction kind (REST content), its count, and whether <c>stub</c> gave one of them.</summary>
    private sealed record Reaction(string Kind, int Count, bool Mine);

    /// <summary>A seeded conversation comment: <c>stub</c>'s when <see cref="Own"/>, else <c>reviewer</c>'s, at
    /// <see cref="Time"/> on 2026-11-12.</summary>
    private sealed record Seed(int Id, bool Own, string Body, string Time, IReadOnlyList<Reaction> Reactions);

    /// <summary>The pending review's comments as they are now. Under <see cref="Gate"/>.</summary>
    private static List<PendingComment> LivePending(Writes writes) =>
        [.. (writes.PendingSeedKept ? new[] { PendingSeed } : Array.Empty<PendingComment>()).Concat(writes.Pending)
            .Where(comment => !writes.PendingDeleted.Contains(comment.Id))
            .Select(comment => writes.PendingEdits.TryGetValue(comment.Id, out string? body) ? comment with { Body = body } : comment)];

    /// <summary>The node id of a live pending comment's thread (<c>PRRT_stub&lt;id&gt;</c> for a line comment).</summary>
    private static string PendingThreadId(PendingComment comment) => $"PRRT_stub{comment.Id}";

    /// <summary>The seeded pending comment: on feature.txt's new line 2, written at 13:10.</summary>
    private static readonly PendingComment PendingSeed = new(
        840, "feature.txt", 2, "RIGHT", null, null, "Pending: say what the three things are for.");

    private const string PendingReviewId = "PRR_stubpending";

    private static readonly (int Status, string Body) UnknownNode =
        (200, """{"data": null, "errors": [{"message": "Could not resolve to a node with this id."}]}""");

    /// <summary>GitHub's pending review mutations and read, kept in memory for the next load; null for another
    /// operation. Submitting publishes its line comments as new inline comments (in no review).</summary>
    private static (int Status, string Body)? PendingGraphQL(string query, JsonObject input)
    {
        static (int, string) ReviewAnswer(string field) =>
            (200, $$"""{"data": {"{{field}}": {"pullRequestReview": {"id": "{{PendingReviewId}}"} } } }""");

        PendingComment? Add(JsonObject comment, int? replyTo = null, PendingComment? root = null)
        {
            if (Str(comment, "body") is not { Length: > 0 } body)
                return null;
            string path = Str(comment, "path") ?? root?.Path ?? "feature.txt";
            int line = Int(comment, "line") ?? root?.Line ?? (replyTo == 811 ? 6 : 10);
            string side = Str(comment, "side") ?? root?.Side ?? "RIGHT";
            int? startLine = Int(comment, "startLine");
            lock (Gate)
            {
                var added = new PendingComment(850 + Written.Pending.Count, path, line, side, startLine, replyTo, body);
                Written.Pending.Add(added);
                return added;
            }
        }

        if (query.Contains("ReadPendingReview", StringComparison.Ordinal))
            return (200, PendingReview());
        if (query.Contains("StartPendingReview", StringComparison.Ordinal))
        {
            lock (Gate)
                Written.PendingExists = true;
            foreach (JsonObject thread in (input["threads"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                _ = Add(thread);
            return ReviewAnswer("addPullRequestReview");
        }

        bool exists;
        lock (Gate)
            exists = Written.PendingExists && Str(input, "pullRequestReviewId") == PendingReviewId;
        if (query.Contains("AddPendingThread", StringComparison.Ordinal))
        {
            if (!exists || Add(input) is null)
                return UnknownNode;
            return (200, """{"data": {"addPullRequestReviewThread": {"thread": {"id": "PRRT_stubpending"}}}}""");
        }

        if (query.Contains("AddPendingReply", StringComparison.Ordinal))
        {
            string threadId = Str(input, "pullRequestReviewThreadId") ?? "";
            PendingComment? pendingRoot;
            lock (Gate)
                pendingRoot = LivePending(Written).FirstOrDefault(comment => comment.ReplyTo is null && PendingThreadId(comment) == threadId);
            int? root = threadId == ThreadA ? 811 : threadId == ThreadB ? 813 : pendingRoot?.Id;
            if (!exists || root is null || Add(input, root, pendingRoot) is null)
                return UnknownNode;
            return (200, """{"data": {"addPullRequestReviewThreadReply": {"comment": {"id": "PRRC_stubpending"}}}}""");
        }

        // One pending comment edited or deleted by its node id (`PRRC_stub<id>`), the review kept.
        bool edit = query.Contains("EditPendingComment", StringComparison.Ordinal);
        if (edit || query.Contains("DeletePendingComment", StringComparison.Ordinal))
        {
            string nodeId = Str(input, edit ? "pullRequestReviewCommentId" : "id") ?? "";
            string? text = Str(input, "body");
            bool found;
            lock (Gate)
            {
                PendingComment? comment = Written.PendingExists
                    ? LivePending(Written).FirstOrDefault(each => $"PRRC_stub{each.Id}" == nodeId)
                    : null;
                found = comment is not null && (!edit || text is { Length: > 0 });
                if (found && edit)
                    Written.PendingEdits[comment!.Id] = text!;
                else if (found)
                    Written.PendingDeleted.Add(comment!.Id);
            }

            if (!found)
                return UnknownNode;
            return edit
                ? (200, $$"""{"data": {"updatePullRequestReviewComment": {"pullRequestReviewComment": {"id": "{{nodeId}}"} } } }""")
                : (200, """{"data": {"deletePullRequestReviewComment": {"clientMutationId": null}}}""");
        }

        bool submit = query.Contains("SubmitPendingReview", StringComparison.Ordinal);
        if (!submit && !query.Contains("DiscardPendingReview", StringComparison.Ordinal))
            return null;
        if (!exists)
            return UnknownNode;
        lock (Gate)
        {
            if (submit)
            {
                foreach (PendingComment comment in LivePending(Written).Where(each => each.ReplyTo is null))
                {
                    Written.Inline.Add(new NewComment(
                        830 + Written.Inline.Count, comment.Path, comment.Line, comment.Side, comment.StartLine,
                        comment.StartLine is null ? null : comment.Side, comment.Body));
                }
            }

            Written.PendingExists = false;
            Written.PendingSeedKept = false;
            Written.Pending.Clear();
            Written.PendingEdits.Clear();
            Written.PendingDeleted.Clear();
        }

        return ReviewAnswer(submit ? "submitPullRequestReview" : "deletePullRequestReview");
    }

    /// <summary><c>ReadPendingReview</c>: #1's node id and <c>stub</c>'s pending review with its comments (none
    /// without one), each with its diff hunk down to its line, <c>stub</c>'s rights and the reactions it gave.</summary>
    private static string PendingReview()
    {
        lock (Gate)
        {
            if (!Written.PendingExists)
                return """{"data": {"repository": {"pullRequest": {"id": "PR_stub1", "reviews": {"nodes": []}}}}}""";
            string[] rows =
            [
                "@@ -1,5 +1,14 @@", " # Feature", "-TODO: write the feature", "-old line", "-another old line",
                "+The feature does three things:", "+", "+1. reads the input", "+2. checks it", "+3. writes the output",
                "+", "+Usage:", "+", "+    feature --input file",
            ];
            IEnumerable<string> comments = LivePending(Written).Select(comment =>
            {
                // New line n is row n + 3 of the hunk (header, one context line, three removed lines before line 2).
                string hunk = string.Join("\n", rows.Take(Math.Min(rows.Length, Math.Max(2, comment.Line + 4))));
                string reply = comment.ReplyTo is { } replyTo ? $$"""{"fullDatabaseId": "{{replyTo}}"}""" : "null";
                string start = comment.StartLine?.ToString(CultureInfo.InvariantCulture) ?? "null";
                List<Reaction> mine = Reacted([], Written.ReactionsOf($"PRRC_stub{comment.Id}"));
                string groups = string.Join(", ", ReactionNames.Select(name =>
                {
                    int count = mine.FirstOrDefault(each => each.Kind == name.Kind)?.Count ?? 0;
                    return $$"""{"content": "{{name.GraphQL}}", "viewerHasReacted": {{Bool(count > 0)}}, "reactors": {"totalCount": {{count}}} }""";
                }));
                string created = comment.Id == PendingSeed.Id
                    ? "2026-11-12T13:10"
                    : $"2026-11-12T17:2{Math.Min(comment.Id % 10, 9)}";
                return $$"""
                    {"id": "PRRC_stub{{comment.Id}}", "fullDatabaseId": "{{comment.Id}}", "body": "{{JsonText(comment.Body)}}",
                     "bodyHTML": "<p>{{JsonText(Escape(comment.Body))}}</p>", "path": "{{JsonText(comment.Path)}}",
                     "diffHunk": "{{JsonText(hunk)}}", "line": {{comment.Line}}, "originalLine": {{comment.Line}},
                     "startLine": {{start}}, "originalStartLine": {{start}},
                     "createdAt": "{{created}}:00Z",
                     "author": {"login": "stub", "avatarUrl": "https://avatars.githubusercontent.com/u/1001",
                                "databaseId": 1001},
                     "viewerCanUpdate": true, "viewerCanDelete": true, "viewerCanReact": true,
                     "reactionGroups": [{{groups}}], "replyTo": {{reply}} }
                    """;
            });
            return $$"""{"data": {"repository": {"pullRequest": {"id": "PR_stub1", "reviews": {"nodes": [{"id": "{{PendingReviewId}}", "fullDatabaseId": "790", "comments": {"nodes": [{{string.Join(", ", comments)}}]} }]} } } } }""";
        }
    }

    /// <summary><c>POST /pulls/1/comments</c>: a new inline comment by <c>stub</c> on the head, kept for the next load
    /// and answered with it (201); one without a body, a path, a line or a side, on another commit or with the
    /// closing-down <c>position</c>, is GitHub's 422.</summary>
    private static (int Status, string Body) NewReviewComment(byte[]? body)
    {
        JsonObject json = Object(body) ?? new JsonObject();
        if (Str(json, "body") is not { Length: > 0 } text || Str(json, "path") is not { } path || Int(json, "line") is not { } line
            || Str(json, "side") is not ("LEFT" or "RIGHT") || Str(json, "commit_id") != HeadSha || json.ContainsKey("position"))
        {
            return (422, """{"message": "Validation Failed"}""");
        }

        string side = Str(json, "side")!;
        NewComment comment;
        lock (Gate)
        {
            comment = new NewComment(
                830 + Written.Inline.Count, path, line, side, Int(json, "start_line"), Str(json, "start_side"), text);
            Written.Inline.Add(comment);
        }

        return (201, WrittenReviewComment(comment));
    }

    /// <summary>A new inline comment as GitHub lists it: by <c>stub</c>, in no review the stub lists, at 17:3n on
    /// 2026-11-12 (after every seed).</summary>
    private static string WrittenReviewComment(NewComment comment)
    {
        string startSide = comment.StartSide ?? comment.Side;
        string start = comment.StartLine is { } startLine
            ? $"\"start_line\": {startLine}, \"original_start_line\": {startLine}, \"start_side\": \"{startSide}\""
            : "\"start_line\": null, \"original_start_line\": null, \"start_side\": null";
        string time = "17:" + (30 + Math.Min(comment.Id - 830, 29)).ToString("00", CultureInfo.InvariantCulture);
        return $$"""
            {"id": {{comment.Id}}, "node_id": "PRRC_stub{{comment.Id}}", "pull_request_review_id": null,
             "author_association": "OWNER",
             "path": "{{JsonText(comment.Path)}}", {{start}}, "line": {{comment.Line}}, "original_line": {{comment.Line}},
             "side": "{{comment.Side}}", "commit_id": "{{HeadSha}}", "original_commit_id": "{{HeadSha}}",
             "user": {{User}}, "body": "{{JsonText(comment.Body)}}",
             "body_html": "<p>{{JsonText(Escape(comment.Body))}}</p>",
             "html_url": "https://github.com/stub/stub/pull/1#discussion_r{{comment.Id}}",
             "created_at": "2026-11-12T{{time}}:00Z", "updated_at": "2026-11-12T{{time}}:00Z"}
            """;
    }

    /// <summary><c>PATCH</c> (<c>{body}</c>) or <c>DELETE</c> (204) of a seeded conversation comment or review
    /// comment (811 to 813), kept for the next load; a deleted or unknown one is 404, as on GitHub.</summary>
    private static (int Status, string Body) Write(string method, string path, byte[]? body)
    {
        int id = int.TryParse(path.Split('/')[^1], NumberStyles.None, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;
        bool known = path.StartsWith("issues/", StringComparison.Ordinal)
            ? PullSeed.Concat(IssueSeed).Any(seed => seed.Id == id)
            : id is >= 811 and <= 813;
        lock (Gate)
        {
            if (!known || Written.Deleted.Contains(path))
                return NotFound;
            if (method == "DELETE")
            {
                Written.Deleted.Add(path);
                return (204, "");
            }
        }

        if (Str(Object(body), "body") is not { } text)
            return (422, """{"message": "Body is required"}""");
        lock (Gate)
            Written.Edits[path] = text;
        return (200, $$"""{"id": {{id}}}""");
    }

    /// <summary><paramref name="seeds"/> with this run's writes: deleted ones left out, edited ones with their new
    /// body, reactions written applied.</summary>
    private static List<Seed> WrittenSeeds(IEnumerable<Seed> seeds)
    {
        lock (Gate)
        {
            var result = new List<Seed>();
            foreach (Seed seed in seeds)
            {
                string path = $"issues/comments/{seed.Id}";
                if (Written.Deleted.Contains(path))
                    continue;
                result.Add(seed with
                {
                    Body = Written.Edits.GetValueOrDefault(path) ?? seed.Body,
                    Reactions = Reacted(seed.Reactions, Written.ReactionsOf($"IC_stub{seed.Id}")),
                });
            }

            return result;
        }
    }

    /// <summary><paramref name="reactions"/> with <c>stub</c>'s written ones: one added counts it once more, one
    /// removed once less; a kind left at 0 goes.</summary>
    private static List<Reaction> Reacted(IEnumerable<Reaction> reactions, Dictionary<string, bool> written)
    {
        List<Reaction> result = [.. reactions];
        foreach ((string kind, bool mine) in written.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            int index = result.FindIndex(each => each.Kind == kind);
            if (index >= 0)
            {
                if (result[index].Mine == mine)
                    continue;
                result[index] = result[index] with { Count = result[index].Count + (mine ? 1 : -1), Mine = mine };
            }
            else if (mine)
            {
                result.Add(new Reaction(kind, 1, true));
            }
        }

        return [.. result.Where(each => each.Count > 0)];
    }

    /// <summary>The REST base of the stub's comments, for their <c>reactions</c> rollup's <c>url</c>.</summary>
    private const string ReactionsBase = "https://api.github.com/repos/stub/stub";

    /// <summary>GitHub's <c>reactions</c> rollup of a comment at <paramref name="url"/>: counts only.</summary>
    private static string Rollup(string url, IReadOnlyList<Reaction> reactions)
    {
        string counts = string.Join(", ", ReactionNames.Select(name =>
            $"\"{name.Kind}\": {reactions.FirstOrDefault(each => each.Kind == name.Kind)?.Count ?? 0}"));
        return $$"""{"url": "{{url}}/reactions", "total_count": {{reactions.Sum(each => each.Count)}}, {{counts}} }""";
    }

    /// <summary>GraphQL <c>addReaction</c> or <c>removeReaction</c> of <c>stub</c>'s on a seeded comment, kept for the
    /// next load; an unknown node or content gets 200 with <c>errors</c>, as on GitHub.</summary>
    private static (int Status, string Body) SetReaction(JsonObject? variables, bool added)
    {
        string subject = Str(variables, "subjectId") ?? "";
        string? content = Str(variables, "content");
        string? rest = ReactionNames.FirstOrDefault(name => name.GraphQL == content).Kind;
        if (ViewerState(subject) is null || rest is null)
            return (200, """{"data": null, "errors": [{"type": "NOT_FOUND", "message": "Could not resolve to a node."}]}""");
        lock (Gate)
        {
            if (!Written.Reactions.TryGetValue(subject, out Dictionary<string, bool>? kinds))
                Written.Reactions[subject] = kinds = new Dictionary<string, bool>(StringComparer.Ordinal);
            kinds[rest] = added;
        }

        string field = added ? "addReaction" : "removeReaction";
        return (200, $$"""{"data": {"{{field}}": {"reaction": {"content": "{{content}}"} } } }""");
    }

    private const string User = """
        {"id": 1001, "login": "stub", "name": "Stub User", "html_url": "https://github.com/stub",
         "avatar_url": "https://avatars.githubusercontent.com/u/1001"}
        """;

    /// <summary>Where <c>qa-data.sh pr-stub-repo</c> makes a local bare repository for each entry of
    /// <see cref="UserRepos"/>: <c>&lt;HostedClones&gt;\&lt;owner&gt;\&lt;name&gt;.git</c> in the VM.</summary>
    internal const string HostedClones = @"C:\HistqQA\data\m8-pr-stub\hosted";

    /// <summary>The clone picker: <c>stub</c>'s own repositories and an organization's, sorted by full name. Windows
    /// only: each <c>clone_url</c> is the local bare repository <c>qa-data.sh pr-stub-repo</c> makes under
    /// <see cref="HostedClones"/> (the Mac's is https://github.com/&lt;owner&gt;/&lt;name&gt;.git), so a clone picked from
    /// the stub never reaches the network.</summary>
    private static readonly string UserRepos = "[" + string.Join(", ", new (string Owner, string Name, bool Private)[]
    {
        ("acme", "api-gateway", true), ("acme", "design-system", false), ("acme", "infra", true),
        ("stub", "dotfiles", false), ("stub", "stub", false),
    }.Select((repo, index) => $$"""
        {"id": {{5000 + index}}, "name": "{{repo.Name}}", "full_name": "{{repo.Owner}}/{{repo.Name}}", "private": {{Bool(repo.Private)}},
         "fork": false, "clone_url": "{{JsonText($@"{HostedClones}\{repo.Owner}\{repo.Name}.git")}}",
         "owner": {"id": {{(repo.Owner == "stub" ? 1001 : 2001)}}, "login": "{{repo.Owner}}"} }
        """)) + "]";

    private const string Reviewer = """
        {"id": 1002, "login": "reviewer", "html_url": "https://github.com/reviewer",
         "avatar_url": "https://avatars.githubusercontent.com/u/1002"}
        """;

    /// <summary><c>-HistqPRMergeable true|false|null|merged|behind</c> (default true): PR #1's <c>mergeable</c> with
    /// the <c>mergeable_state</c> GitHub gives with it; <c>merged</c>: #1 is already merged.</summary>
    private static string Mergeable => MergeableFlag switch
    {
        "false" => "\"mergeable\": false, \"mergeable_state\": \"dirty\"",
        "null" or "merged" => "\"mergeable\": null, \"mergeable_state\": \"unknown\"",
        "behind" => "\"mergeable\": true, \"mergeable_state\": \"behind\"",
        _ => "\"mergeable\": true, \"mergeable_state\": \"clean\"",
    };

    /// <summary><c>-HistqPRMergeable merged</c>: #1 is already merged (Bitbucket's stubs serve it so too, task 14.3).</summary>
    internal static bool IsMerged => MergeableFlag == "merged";

    private static string Bool(bool value) => value ? "true" : "false";

    /// <summary>PR #1, or #3 as a create makes it (the fixture's one commit on <c>origin/feature</c> past
    /// <c>origin/main</c>).</summary>
    private static string Pull(int number, bool full)
    {
        bool created = number == 3;
        string detail = !full ? ""
            : created ? """, "merged": false, "mergeable": true, "commits": 1, "additions": 1, "deletions": 0, "changed_files": 0"""
            : IsMerged ? $$""", "merged": true, "merged_at": "2026-11-12T17:00:00Z", {{Mergeable}}, "commits": 2, "additions": 12, "deletions": 3, "changed_files": {{ChangedFiles}}"""
                + $", \"merged_by\": {User}, \"merge_commit_sha\": \"6666666666666666666666666666666666666666\""
            : $$""", "merged": false, {{Mergeable}}, "commits": 2, "additions": 12, "deletions": 3, "changed_files": {{ChangedFiles}}""";
        string title = created ? "Polish feature (pushed)" : "Add feature";
        string body = created ? "Polishes the feature." : "Adds the feature branch's work.";
        string? edited = created ? null : EditedDescription("pr1");
        string bodies = edited is not null
            ? $"\"body\": \"{JsonText(edited)}\", \"body_html\": \"<p>{JsonText(Escape(edited))}</p>\""
            : $"\"body\": \"{body}\", \"body_html\": \"<p>{body}</p>\"";
        string repoPart = full ? """, "repo": {"permissions": {"push": true}}""" : "";
        string labels = created ? "" : """{"name": "enhancement", "color": "a2eeef", "description": "New feature"}""";
        return $$"""
            {"id": {{500 + number}}, "number": {{number}}, "title": "{{title}}",
             "state": "{{(IsMerged && !created && full ? "closed" : "open")}}", "draft": {{Bool(ServesDraft && !created)}},
             "html_url": "https://github.com/stub/stub/pull/{{number}}", "user": {{User}},
             {{bodies}},
             "head": {"label": "stub:feature", "ref": "feature", "sha": "{{(created ? CreatedSha : HeadSha)}}"},
             "base": {"label": "stub:main", "ref": "main", "sha": "{{BaseSha}}"{{repoPart}} },
             "labels": [{{labels}}],
             "assignees": [{{User}}], "requested_reviewers": [{{Reviewer}}],
             "created_at": "2026-11-10T09:00:00Z", "updated_at": "2026-11-12T16:30:00Z"{{detail}} }
            """;
    }

    /// <summary>PR #3's head commit.</summary>
    private const string CreatedSha = "5555555555555555555555555555555555555555";

    private static readonly string CreatedCommit = $$"""
        {"sha": "{{CreatedSha}}", "html_url": "https://github.com/stub/stub/commit/5555555",
         "commit": {"message": "Polish feature (pushed)", "author": {"name": "Stub User", "email": "stub@histq.invalid",
                    "date": "2026-11-12T17:00:00Z"} }, "author": {{User}} }
        """;

    private const string Labels = """
        {"name": "enhancement", "color": "a2eeef", "description": "New feature"},
        {"name": "bug", "color": "d73a4a", "description": "Something is not working"},
        {"name": "documentation", "color": "0075ca"}
        """;

    /// <summary>PR #1 as the issues API and search return it: issue-shaped, with <c>pull_request</c> and
    /// <c>draft</c>.</summary>
    private static string PullAsIssue => $$"""
        {"id": 501, "number": 1, "title": "Add feature", "state": "open", "draft": {{Bool(ServesDraft)}},
         "html_url": "https://github.com/stub/stub/pull/1", "user": {{User}}, "comments": 2,
         "body": "Adds the feature branch's work.", "labels": [{"name": "enhancement", "color": "a2eeef"}],
         "assignees": [{{User}}], "created_at": "2026-11-10T09:00:00Z", "updated_at": "2026-11-12T16:30:00Z",
         "pull_request": {"url": "https://api.github.com/repos/stub/stub/pulls/1"} }
        """;

    /// <summary>Issue #2, with the description this run edited.</summary>
    private static string Issue
    {
        get
        {
            string bodies = EditedDescription("issue2") is { } edited
                ? $"\"body\": \"{JsonText(edited)}\", \"body_html\": \"<p>{JsonText(Escape(edited))}</p>\""
                : "\"body\": \"Steps: open an empty folder.\", \"body_html\": \"<p>Steps: open an empty folder.</p>\"";
            return $$"""
                {"id": 602, "number": 2, "title": "Crash when opening an empty repository", "state": "open",
                 "html_url": "https://github.com/stub/stub/issues/2", "user": {{Reviewer}}, "comments": 2,
                 {{bodies}},
                 "labels": [{"name": "bug", "color": "d73a4a"}], "assignees": [{{User}}],
                 "created_at": "2026-11-11T08:00:00Z", "updated_at": "2026-11-12T10:00:00Z"}
                """;
        }
    }

    private static readonly string Review = $$"""
        {"id": 701, "user": {{Reviewer}}, "state": "APPROVED", "body": "Looks good.", "body_html": "<p>Looks good.</p>",
         "author_association": "COLLABORATOR",
         "html_url": "https://github.com/stub/stub/pull/1#pullrequestreview-701", "submitted_at": "2026-11-12T15:00:00Z"}
        """;

    /// <summary>The review GitHub made for <c>stub</c>'s reply 812 in thread A, as it lists it: commented, without
    /// text of its own. The timeline hides it, as GitHub does.</summary>
    private static readonly string ReplyReview = $$"""
        {"id": 702, "user": {{User}}, "state": "COMMENTED", "body": "", "body_html": "", "author_association": "OWNER",
         "html_url": "https://github.com/stub/stub/pull/1#pullrequestreview-702",
         "submitted_at": "2026-11-12T16:00:00Z"}
        """;

    /// <summary>PR #1's conversation comments: <c>reviewer</c>'s 801 before review 701's threads (a +1 by
    /// <c>stub</c>) and <c>stub</c>'s 805 after them.</summary>
    private static readonly Seed[] PullSeed =
    [
        new(801, false, "Nice work.", "14:00", [new("+1", 2, true), new("rocket", 1, false)]),
        new(805, true, "Rebased on main; the usage is in the readme too.", "15:30", [new("heart", 1, false)]),
    ];

    /// <summary>Issue #2's comments: <c>reviewer</c>'s 820 (a +1 by <c>stub</c>), then <c>stub</c>'s 802.</summary>
    private static readonly Seed[] IssueSeed =
    [
        new(820, false, "It also happens on a fresh clone.", "10:00", [new("+1", 1, true)]),
        new(802, true, "I can reproduce it on 0.1.", "11:00", []),
    ];

    /// <summary>PR #1's timeline: its two commits by the same author, a comment (left out by the client), the review
    /// request, a label, the self-assignment, a rename and a force push.</summary>
    private static readonly string PullTimeline = "[" + string.Join(", ",
        $$"""{"event": "committed", "sha": "3333333333333333333333333333333333333333", "message": "Start the feature", "author": {"name": "Stub User", "date": "2026-11-10T08:50:00Z"} }""",
        $$"""{"event": "committed", "sha": "{{HeadSha}}", "message": "Finish the feature\n\nDetails", "author": {"name": "Stub User", "date": "2026-11-12T13:20:00Z"} }""",
        $$"""{"id": 9001, "event": "commented", "actor": {{Reviewer}}, "created_at": "2026-11-12T14:00:00Z"}""",
        $$"""{"id": 9002, "event": "review_requested", "actor": {{User}}, "created_at": "2026-11-12T13:30:00Z", "requested_reviewer": {{Reviewer}} }""",
        $$"""{"id": 9003, "event": "labeled", "actor": {{User}}, "created_at": "2026-11-12T13:31:00Z", "label": {"name": "enhancement", "color": "84b6eb"} }""",
        $$"""{"id": 9004, "event": "assigned", "actor": {{User}}, "created_at": "2026-11-12T13:32:00Z", "assignee": {{User}} }""",
        $$"""{"id": 9005, "event": "renamed", "actor": {{User}}, "created_at": "2026-11-12T13:33:00Z", "rename": {"from": "Feature", "to": "Add feature"} }""",
        $$"""{"id": 9006, "event": "head_ref_force_pushed", "actor": {{User}}, "created_at": "2026-11-12T15:40:00Z"}""") + "]";

    /// <summary>Issue #2's timeline: a label and an assignment.</summary>
    private static readonly string IssueTimeline = "[" + string.Join(", ",
        $$"""{"id": 9101, "event": "labeled", "actor": {{Reviewer}}, "created_at": "2026-11-12T09:01:00Z", "label": {"name": "bug", "color": "d73a4a"} }""",
        $$"""{"id": 9102, "event": "assigned", "actor": {{User}}, "created_at": "2026-11-12T09:02:00Z", "assignee": {{User}} }""") + "]";

    /// <summary>The node ids of PR #1 and issue #2, by number, for their own reactions.</summary>
    private static readonly Dictionary<string, int> ItemNumbers = new(StringComparer.Ordinal) { ["PR_stub1"] = 1, ["I_stub2"] = 2 };

    /// <summary>PR #1's and issue #2's own reactions: none unless <c>-HistqStubPageSeed YES</c>.</summary>
    private static List<Reaction> ItemSeed(int number)
    {
        if (!SeedsPage)
            return [];
        return number == 1 ? [new("+1", 3, true), new("heart", 1, false)] : [new("+1", 1, true)];
    }

    /// <summary>GraphQL <c>repository.issueOrPullRequest(number:)</c> with its node id and reaction groups, the writes
    /// of this run applied: PR #1 and issue #2; another number is null.</summary>
    private static (int Status, string Body) ItemReactions(int number)
    {
        string? node = ItemNumbers.FirstOrDefault(entry => entry.Value == number).Key;
        if (node is null)
            return (200, """{"data": {"repository": {"issueOrPullRequest": null}}}""");
        List<Reaction> reactions;
        lock (Gate)
            reactions = Reacted(ItemSeed(number), Written.ReactionsOf(node));
        string groups = string.Join(", ", reactions.Select(reaction =>
        {
            string content = ReactionNames.FirstOrDefault(name => name.Kind == reaction.Kind).GraphQL ?? "";
            return $$"""{"content": "{{content}}", "viewerHasReacted": {{Bool(reaction.Mine)}}, "reactors": {"totalCount": {{reaction.Count}}} }""";
        }));
        string typename = number == 1 ? "PullRequest" : "Issue";
        return (200, $$"""{"data": {"repository": {"issueOrPullRequest": {"__typename": "{{typename}}", "id": "{{node}}", "reactionGroups": [{{groups}}]} } } }""");
    }

    /// <summary>GitHub's reactions, in its picker's order: REST <c>content</c> and GraphQL
    /// <c>ReactionContent</c>.</summary>
    private static readonly (string Kind, string GraphQL)[] ReactionNames =
    [
        ("+1", "THUMBS_UP"), ("-1", "THUMBS_DOWN"), ("laugh", "LAUGH"), ("hooray", "HOORAY"),
        ("confused", "CONFUSED"), ("heart", "HEART"), ("rocket", "ROCKET"), ("eyes", "EYES"),
    ];

    /// <summary>A seeded comment as <c>issues/&lt;number&gt;/comments</c> lists it, with its node id and GitHub's
    /// <c>reactions</c> rollup.</summary>
    private static string ConversationComment(Seed seed, int number)
    {
        string page = number == 1 ? "pull/1" : $"issues/{number}";
        return $$"""
            {"id": {{seed.Id}}, "node_id": "IC_stub{{seed.Id}}", "user": {{(seed.Own ? User : Reviewer)}},
             "author_association": "{{(seed.Own ? "OWNER" : "COLLABORATOR")}}",
             "body": "{{JsonText(seed.Body)}}", "body_html": "<p>{{JsonText(Escape(seed.Body))}}</p>",
             "html_url": "https://github.com/stub/stub/{{page}}#issuecomment-{{seed.Id}}",
             "created_at": "2026-11-12T{{seed.Time}}:00Z", "updated_at": "2026-11-12T{{seed.Time}}:00Z",
             "reactions": {{Rollup($"{ReactionsBase}/issues/comments/{seed.Id}", seed.Reactions)}} }
            """;
    }

    /// <summary>PR #1's issue comments: the seeds with this run's writes, or the generated ones.</summary>
    private static string PullComments() =>
        GeneratedComments ?? string.Join(", ", WrittenSeeds(PullSeed).Select(seed => ConversationComment(seed, 1)));

    private const string GeneratedLine = "let total = items.map { $0.price * $0.count }.reduce(0, +); ";

    /// <summary><c>-HistqPRStubComments &lt;n&gt;</c>: PR #1's issue comments are n generated ones, a minute apart
    /// from 12:00; every third has a long line of code; <c>stub</c>'s (every second) are its to edit and
    /// delete.</summary>
    private static readonly string? GeneratedComments = GeneratedCount is not { } total ? null : string.Join(", ",
        Enumerable.Range(0, total).Select(index =>
        {
            int id = 10_000 + index;
            string text = $"Comment {index + 1} of a long conversation.";
            string code = index % 3 != 2 ? "" : "<pre><code>" + string.Concat(Enumerable.Repeat(GeneratedLine, 4)) + "</code></pre>";
            string date = string.Create(CultureInfo.InvariantCulture, $"2026-11-12T{12 + index / 60:00}:{index % 60:00}:00Z");
            bool reviewer = index % 2 == 0;
            return $$"""
                {"id": {{id}}, "node_id": "IC_stub{{id}}", "user": {{(reviewer ? Reviewer : User)}},
                 "author_association": "{{(reviewer ? "COLLABORATOR" : "OWNER")}}",
                 "body": "{{text}}",
                 "body_html": "<p>{{text}}</p>{{code}}",
                 "html_url": "https://github.com/stub/stub/pull/1#issuecomment-{{id}}",
                 "created_at": "{{date}}", "updated_at": "{{date}}"}
                """;
        }));

    /// <summary>The generated comment <paramref name="index"/> as Markdown (GitLab's and Bitbucket's stubs).</summary>
    internal static string GeneratedMarkdown(int index)
    {
        string text = $"Comment {index + 1} of a long conversation.";
        if (index % 3 != 2)
            return text;
        return text + "\n\n```\n" + string.Concat(Enumerable.Repeat(GeneratedLine, 4)) + "\n```";
    }

    /// <summary>The generated comment <paramref name="index"/>'s time on 2026-11-12 ("HH:mm").</summary>
    internal static string GeneratedTime(int index) =>
        string.Create(CultureInfo.InvariantCulture, $"{12 + index / 60:00}:{index % 60:00}");

    /// <summary>The paths of the files <c>-HistqGitHubStubFiles</c> adds after a stub's <paramref name="own"/> files of
    /// #1: none without the flag, or when n is not over <paramref name="own"/>.</summary>
    internal static List<string> GeneratedFiles(int own)
    {
        if (FileCount is not { } count || count <= own)
            return [];
        return [.. Enumerable.Range(own + 1, count - own).Select(index =>
            string.Create(CultureInfo.InvariantCulture, $"generated-{index:0000}.txt"))];
    }

    /// <summary>A generated file's patch: its one added line.</summary>
    internal const string GeneratedHunk = "@@ -0,0 +1 @@\n+A generated line.";

    /// <summary>The generated files as a git diff's text (Bitbucket's).</summary>
    internal static string GeneratedGitDiff(int own, string oldPrefix = "a/", string newPrefix = "b/") =>
        string.Concat(GeneratedFiles(own).Select(path =>
            $"diff --git {oldPrefix}{path} {newPrefix}{path}\nnew file mode 100644\nindex 0000000..5555555\n--- /dev/null\n"
            + $"+++ {newPrefix}{path}\n{GeneratedHunk}\n"));

    /// <summary><paramref name="array"/> (a JSON array's text) with <paramref name="items"/> after its own.</summary>
    internal static string Appending(IReadOnlyList<string> items, string array)
    {
        int end = array.LastIndexOf(']');
        if (items.Count == 0 || end < 0)
            return array;
        string own = array[..end].Trim();
        return own + (own.EndsWith('[') ? "" : ", ") + string.Join(", ", items) + array[end..];
    }

    /// <summary>PR #1's inline review comments on <c>feature.txt</c>: thread A (root 811 on lines 4-6, unresolved)
    /// with <c>stub</c>'s reply 812, and thread B (root 813 on line 10, resolved); with this run's edits and
    /// deletions, then the suggestion seed and the new inline comments.</summary>
    private static string ReviewComments()
    {
        (int Id, int Review, int? Root, string Body, string Time)[] seeds =
        [
            (811, 701, null, "Could the three steps be one sentence?", "14:55"),
            (812, 702, 811, "I kept the list: it reads better.", "16:00"),
            (813, 701, null, "Show the output flag in the usage too.", "14:57"),
        ];
        lock (Gate)
        {
            var comments = new List<string>();
            foreach (var seed in seeds)
            {
                string path = $"pulls/comments/{seed.Id}";
                if (!Written.Deleted.Contains(path))
                    comments.Add(ReviewComment(seed.Id, seed.Review, seed.Root, Written.Edits.GetValueOrDefault(path) ?? seed.Body, seed.Time));
            }

            comments.AddRange(SuggestionSeed());
            comments.AddRange(Written.Inline.Select(WrittenReviewComment));
            return "[" + string.Join(", ", comments) + "]";
        }
    }

    /// <summary>With <c>-HistqStubPageSeed YES</c>, <c>reviewer</c>'s suggested change on <c>feature.txt</c>'s line 1
    /// (thread C, open, in no review: it shows at 13:05), with the <c>body_html</c> github.com renders for a
    /// suggestion block. Under <see cref="Gate"/>.</summary>
    private static List<string> SuggestionSeed()
    {
        if (!SeedsPage || Written.Deleted.Contains("pulls/comments/815"))
            return [];
        const string body = "Name what it does.\n\n```suggestion\n# Feature: check the input\n```";
        static string Row(string kind, string text) =>
            $$"""<tr class=\"border-0\"><td class=\"blob-num blob-num-{{kind}} text-right border-0 px-2 py-1 lh-default\" """
            + $$"""data-line-number=\"1\"></td><td class=\"border-0 px-2 py-1 blob-code-inner blob-code-{{kind}} """
            + $$"""js-blob-code-{{kind}} blob-code-marker-{{kind}}\">{{text}}</td></tr>""";
        string html = """<p>Name what it does.</p>\n<div class=\"my-2 border rounded-2 js-suggested-changes-blob diff-view """
            + """js-check-hidden-unicode\" id=\"\"><div class=\"f6 p-2 lh-condensed border-bottom d-flex\"><div """
            + """class=\"flex-auto flex-items-center color-fg-muted\">Suggested change</div></div><div itemprop=\"text\" """
            + """class=\"blob-wrapper data file rounded-0\"><table class=\"d-table tab-size mb-0 width-full\" """
            + """data-paste-markdown-skip=\"\"><tbody>"""
            + Row("deletion", "# Feature")
            + Row("addition", """# Feature<span class=\"x x-first x-last\">: check the input</span>""")
            + """</tbody></table></div><div class=\"js-apply-changes\"></div></div>""";
        const string hunk = """@@ -1,5 +1,14 @@\n # Feature""";
        string text = Written.Edits.GetValueOrDefault("pulls/comments/815") ?? body;
        return [$$"""
            {"id": 815, "node_id": "PRRC_stub815", "pull_request_review_id": null, "author_association": "COLLABORATOR",
             "path": "feature.txt", "start_line": null, "original_start_line": null, "start_side": null, "line": 1,
             "original_line": 1, "side": "RIGHT", "diff_hunk": "{{hunk}}", "commit_id": "{{HeadSha}}",
             "original_commit_id": "{{HeadSha}}", "user": {{Reviewer}},
             "body": "{{JsonText(text)}}", "body_html": "{{html}}",
             "html_url": "https://github.com/stub/stub/pull/1#discussion_r815",
             "created_at": "2026-11-12T13:05:00Z", "updated_at": "2026-11-12T13:05:00Z"}
            """];
    }

    /// <summary>A comment of thread A (root 811: lines 4-6) or B (root 813: line 10), by <c>reviewer</c> for a root and
    /// <c>stub</c> for a reply; its <c>diff_hunk</c> is GitHub's, down to the commented line; its reactions are the
    /// ones <c>stub</c> gave it in this run.</summary>
    private static string ReviewComment(int id, int review, int? root, string body, string time)
    {
        List<Reaction> reactions;
        lock (Gate)
            reactions = Reacted([], Written.ReactionsOf($"PRRC_stub{id}"));
        bool onList = (root ?? id) == 811;
        string lines = onList
            ? "\"start_line\": 4, \"original_start_line\": 4, \"start_side\": \"RIGHT\", \"line\": 6, \"original_line\": 6"
            : "\"start_line\": null, \"original_start_line\": null, \"start_side\": null, \"line\": 10, \"original_line\": 10";
        string hunk = onList ? ListHunk : ListHunk + """\n+\n+Usage:\n+\n+    feature --input file""";
        string reply = root is { } rootId ? $" \"in_reply_to_id\": {rootId}," : "";
        return $$"""
            {"id": {{id}}, "node_id": "PRRC_stub{{id}}", "pull_request_review_id": {{review}},{{reply}}
             "author_association": "{{(root is null ? "COLLABORATOR" : "OWNER")}}",
             "path": "feature.txt", {{lines}},
             "side": "RIGHT", "diff_hunk": "{{hunk}}", "commit_id": "{{HeadSha}}", "original_commit_id": "{{HeadSha}}",
             "user": {{(root is null ? Reviewer : User)}}, "body": "{{JsonText(body)}}",
             "body_html": "<p>{{JsonText(Escape(body))}}</p>",
             "html_url": "https://github.com/stub/stub/pull/1#discussion_r{{id}}",
             "created_at": "2026-11-12T{{time}}:00Z", "updated_at": "2026-11-12T{{time}}:00Z",
             "reactions": {{Rollup($"{ReactionsBase}/pulls/comments/{id}", reactions)}} }
            """;
    }

    /// <summary><c>feature.txt</c>'s hunk in <see cref="Files"/> down to new line 6, the end of the numbered
    /// list.</summary>
    private const string ListHunk = """@@ -1,5 +1,14 @@\n # Feature\n-TODO: write the feature\n-old line"""
        + """\n-another old line\n+The feature does three things:\n+\n+1. reads the input\n+2. checks it"""
        + """\n+3. writes the output""";

    /// <summary>The GraphQL node ids of threads A and B.</summary>
    private const string ThreadA = "PRRT_stub811";
    private const string ThreadB = "PRRT_stub813";

    /// <summary>The GraphQL node id of the seeded suggestion's thread.</summary>
    private const string SuggestionThread = "PRRT_stub815";

    /// <summary>The review comments <c>stub</c> wrote: its reply 812 in thread A and the reply 814 a reply
    /// posts.</summary>
    private static readonly HashSet<int> OwnReviewComments = [812, 814];

    /// <summary>GitHub's GraphQL API, matched by the operation's name in the query. Like GitHub, an unknown operation
    /// or thread gets 200 with <c>errors</c>.</summary>
    private static (int Status, string Body) GraphQL(byte[]? body)
    {
        JsonObject? request = Object(body);
        string query = Str(request, "query") ?? "";
        JsonObject? variables = Child(request, "variables");
        JsonObject input = Child(variables, "input") ?? new JsonObject();
        if (PendingGraphQL(query, input) is { } answer)
            return answer;
        if (query.Contains("CommentViewerStates", StringComparison.Ordinal))
        {
            List<string> ids = variables?["ids"] is JsonArray array
                ? [.. array.OfType<JsonValue>().Select(item => item.TryGetValue(out string? id) ? id : null).OfType<string>()]
                : [];
            return CommentViewerStates(ids);
        }

        if (query.Contains("ItemReactions", StringComparison.Ordinal))
            return ItemReactions(Int(variables, "number") ?? 0);
        // The issue page's extras (`-HistqStubPageSeed YES`: issue #2 with comment 820 pinned, a type, a field set and
        // one unset, two sub-issues); the projects' titles refused as without `read:project`, their count read.
        if (query.Contains("IssueExtras", StringComparison.Ordinal))
        {
            if (!SeedsPage)
                return (200, """{"data": {"repository": {"pinnedIssueFields": {"nodes": []}, "issue": {"viewerCanUpdate": true}}}}""");
            return (200, """
                {"data": {"repository": {"pinnedIssueFields": {"nodes": [{"name": "Priority"}]},
                 "issue": {"viewerCanUpdate": true,
                 "issueType": {"name": "Bug", "pinnedFields": [{"name": "Priority"}, {"name": "Effort"}]},
                 "pinnedIssueComment": {"pinnedAt": "2026-11-13T09:00:00Z",
                 "pinnedBy": {"login": "stub", "avatarUrl": null, "databaseId": 1},
                 "issueComment": {"databaseId": 820}}, "parent": null,
                 "subIssuesSummary": {"total": 2, "completed": 1},
                 "issueDependenciesSummary": {"blockedBy": 0, "blocking": 1},
                 "issueFieldValues": {"nodes": [{"value": "High", "field": {"name": "Priority"}}]}}}}}
                """);
        }

        // PR #1 closes issue #2 (`-HistqStubPageSeed YES`).
        if (query.Contains("PullRequestExtras", StringComparison.Ordinal))
        {
            string nodes = SeedsPage
                ? """{"number": 2, "title": "Crash when opening an empty repository", "state": "OPEN", "url": null, "repository": {"nameWithOwner": "stub/stub"}}"""
                : "";
            return (200, $$"""{"data": {"repository": {"pullRequest": {"closingIssuesReferences": {"nodes": [{{nodes}}]} } } } }""");
        }

        // The merged box's Revert of #1 (`-HistqPRMergeable merged`, the Mac's route): #1's node id, then GitHub opens
        // #3, the create form's pull request. Nothing is kept.
        if (query.Contains("PullRequestNodeID", StringComparison.Ordinal))
            return (200, """{"data": {"repository": {"pullRequest": {"id": "PR_stub1"}}}}""");
        if (query.Contains("RevertPullRequest", StringComparison.Ordinal))
            return (200, """{"data": {"revertPullRequest": {"revertPullRequest": {"number": 3}}}}""");
        if (query.Contains("ItemProjects", StringComparison.Ordinal))
            return (200, """{"errors": [{"type": "INSUFFICIENT_SCOPES", "message": "needs read:project"}]}""");
        if (query.Contains("ItemProjectCount", StringComparison.Ordinal))
            return (200, """{"data": {"repository": {"issueOrPullRequest": {"projectItems": {"totalCount": 1}}}}}""");
        // `Contains` is case-sensitive: `UnminimizeComment` does not contain `MinimizeComment`.
        bool unminimize = query.Contains("UnminimizeComment", StringComparison.Ordinal);
        if (unminimize || query.Contains("MinimizeComment", StringComparison.Ordinal))
            return SetMinimized(variables, hidden: !unminimize);
        // Neither name contains the other.
        if (query.Contains("AddReaction", StringComparison.Ordinal) || query.Contains("RemoveReaction", StringComparison.Ordinal))
            return SetReaction(variables, query.Contains("AddReaction", StringComparison.Ordinal));
        bool unresolve = query.Contains("UnresolveReviewThread", StringComparison.Ordinal);
        if (unresolve || query.Contains("ResolveReviewThread", StringComparison.Ordinal))
        {
            string? id = Str(variables, "threadId");
            if (id is not (ThreadA or ThreadB))
                return UnknownNode;
            string field = unresolve ? "unresolveReviewThread" : "resolveReviewThread";
            return (200, $$"""{"data": {"{{field}}": {"thread": {"isResolved": {{Bool(!unresolve)}}} } } }""");
        }

        if (!query.Contains("ReviewThreadStates", StringComparison.Ordinal))
            return (200, """{"data": null, "errors": [{"message": "Unknown operation."}]}""");
        // GitHub lets the viewer resolve only an unresolved thread and unresolve only a resolved one. The roots' ids are
        // in `fullDatabaseId`, a string for A and a number for B, so both threads joining proves each form decodes. The
        // pending review's line comments have their own threads too, their first comment PENDING.
        var threads = new List<(string Id, string Root, bool Resolved, string State)>
        {
            (ThreadA, "\"811\"", false, "SUBMITTED"),
            (ThreadB, "813", true, "SUBMITTED"),
        };
        if (SeedsPage)
            threads.Add((SuggestionThread, "\"815\"", false, "SUBMITTED"));
        lock (Gate)
        {
            if (Written.PendingExists)
            {
                threads.AddRange(LivePending(Written).Where(comment => comment.ReplyTo is null)
                    .Select(comment => (PendingThreadId(comment), $"\"{comment.Id}\"", false, "PENDING")));
            }
        }

        string nodeList = string.Join(", ", threads.Select(thread => $$"""
            {"id": "{{thread.Id}}", "isResolved": {{Bool(thread.Resolved)}}, "isOutdated": false, "viewerCanResolve": {{Bool(!thread.Resolved)}},
             "viewerCanUnresolve": {{Bool(thread.Resolved)}},
             "comments": {"nodes": [{"fullDatabaseId": {{thread.Root}}, "state": "{{thread.State}}"}]} }
            """));
        return (200, $$"""{"data": {"repository": {"pullRequest": {"reviewThreads": {"nodes": [{{nodeList}}], "pageInfo": {"hasNextPage": false, "endCursor": null} } } } } }""");
    }

    /// <summary><c>CommentViewerStates</c>: the asked node ids' comments as <c>nodes(ids:)</c> answers them, in the
    /// order asked, with <c>stub</c>'s rights and reactions; with <c>-HistqStubPageSeed YES</c> also their hidden state.
    /// An unknown id is null with a <c>NOT_FOUND</c> error.</summary>
    private static (int Status, string Body) CommentViewerStates(IReadOnlyList<string> ids)
    {
        string nodes = string.Join(", ", ids.Select(nodeId =>
        {
            if (ViewerState(nodeId) is not { } state)
                return "null";
            string groups = string.Join(", ", ReactionNames.Select(name =>
                $$"""{"content": "{{name.GraphQL}}", "viewerHasReacted": {{Bool(state.Mine.Contains(name.Kind))}} }"""));
            string hidden = !SeedsPage ? ""
                : HiddenState(nodeId) is { } reason
                    ? $$""", "isMinimized": true, "minimizedReason": "{{reason}}", "viewerCanMinimize": false, "viewerCanUnminimize": true"""
                    : """, "isMinimized": false, "minimizedReason": null, "viewerCanMinimize": true, "viewerCanUnminimize": false""";
            return $$"""
                {"__typename": "{{state.Typename}}", "fullDatabaseId": "{{state.Id}}", "viewerCanUpdate": {{Bool(state.Own)}},
                 "viewerCanDelete": {{Bool(state.Own)}}, "reactionGroups": [{{groups}}]{{hidden}} }
                """;
        }));
        List<string> errors = [.. ids.Where(id => ViewerState(id) is null).Select(id =>
            $$"""{"type": "NOT_FOUND", "path": ["nodes"], "message": "Could not resolve to a node with the global id of '{{JsonText(id)}}'."}""")];
        string tail = errors.Count == 0 ? "" : $", \"errors\": [{string.Join(", ", errors)}]";
        return (200, $$"""{"data": {"nodes": [{{nodes}}]}{{tail}} }""");
    }

    /// <summary>With <c>-HistqStubPageSeed YES</c>, <c>reviewer</c>'s comment 801 on #1 hidden as outdated.</summary>
    private static readonly Dictionary<string, string> HiddenSeed = new(StringComparer.Ordinal) { ["IC_stub801"] = "outdated" };

    /// <summary>A comment's hidden reason as GitHub reads it back: the seed's or this run's; null while it
    /// shows.</summary>
    private static string? HiddenState(string nodeId)
    {
        lock (Gate)
        {
            if (Written.Minimized.TryGetValue(nodeId, out string? reason))
                return reason;
            return Written.Unminimized.Contains(nodeId) ? null : HiddenSeed.GetValueOrDefault(nodeId);
        }
    }

    /// <summary>GraphQL <c>minimizeComment</c> (with a github.com classifier) or <c>unminimizeComment</c> of a seeded
    /// comment, kept for the next load; an unknown node or classifier gets 200 with <c>errors</c>.</summary>
    private static (int Status, string Body) SetMinimized(JsonObject? variables, bool hidden)
    {
        string subject = Str(variables, "subjectId") ?? "";
        string classifier = Str(variables, "classifier") ?? "";
        string[] classifiers = ["ABUSE", "DUPLICATE", "LOW_QUALITY", "OFF_TOPIC", "OUTDATED", "RESOLVED", "SPAM"];
        if (ViewerState(subject) is not { } state || !state.Typename.EndsWith("Comment", StringComparison.Ordinal)
            || (hidden && !classifiers.Contains(classifier)))
        {
            return (200, """{"data": null, "errors": [{"type": "NOT_FOUND", "message": "Could not resolve to a node."}]}""");
        }

        lock (Gate)
        {
            if (hidden)
            {
                Written.Minimized[subject] = classifier.ToLowerInvariant().Replace('_', '-');
                Written.Unminimized.Remove(subject);
            }
            else
            {
                Written.Minimized.Remove(subject);
                Written.Unminimized.Add(subject);
            }
        }

        string field = hidden ? "minimizeComment" : "unminimizeComment";
        string payload = hidden ? "minimizedComment" : "unminimizedComment";
        return (200, $$"""{"data": {"{{field}}": {"{{payload}}": {"isMinimized": {{Bool(hidden)}}} } } }""");
    }

    /// <summary>A node id's comment (a conversation comment, a review comment 811 to 814, PR #1 or issue #2, or a live
    /// pending comment): its type name, database id, whether <c>stub</c> wrote it, and the REST names of the
    /// reactions it gave.</summary>
    private static (string Typename, int Id, bool Own, List<string> Mine)? ViewerState(string nodeId)
    {
        lock (Gate)
        {
            if (nodeId.StartsWith("IC_stub", StringComparison.Ordinal) && ParseId(nodeId["IC_stub".Length..]) is { } id)
            {
                if (id >= 10_000)
                    return ("IssueComment", id, (id - 10_000) % 2 != 0, []);
                if (PullSeed.Concat(IssueSeed).FirstOrDefault(seed => seed.Id == id) is not { } seed)
                    return null;
                return ("IssueComment", id, seed.Own, MineOf(Reacted(seed.Reactions, Written.ReactionsOf(nodeId))));
            }

            if (ItemNumbers.TryGetValue(nodeId, out int number))
            {
                return (number == 1 ? "PullRequest" : "Issue", number, false,
                    MineOf(Reacted(ItemSeed(number), Written.ReactionsOf(nodeId))));
            }

            if (nodeId.StartsWith("PRRC_stub", StringComparison.Ordinal) && ParseId(nodeId["PRRC_stub".Length..]) is { } reviewId)
            {
                if (reviewId is >= 811 and <= 814)
                {
                    return ("PullRequestReviewComment", reviewId, OwnReviewComments.Contains(reviewId),
                        MineOf(Reacted([], Written.ReactionsOf(nodeId))));
                }

                // A live comment of `stub`'s pending review: its own (a reaction on it goes by this node id).
                if (Written.PendingExists && LivePending(Written).Any(comment => comment.Id == reviewId))
                    return ("PullRequestReviewComment", reviewId, true, MineOf(Reacted([], Written.ReactionsOf(nodeId))));
            }

            return null;
        }

        static int? ParseId(string text) =>
            int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) ? value : null;

        static List<string> MineOf(List<Reaction> reactions) => [.. reactions.Where(each => each.Mine).Select(each => each.Kind)];
    }

    private const string CheckRun = """
        {"id": 901, "name": "build", "status": "completed", "conclusion": "success",
         "html_url": "https://github.com/stub/stub/runs/901",
         "started_at": "2026-11-12T16:31:00Z", "completed_at": "2026-11-12T16:35:00Z"}
        """;

    private static readonly string Commits = $$"""
        [{"sha": "3333333333333333333333333333333333333333", "html_url": "https://github.com/stub/stub/commit/3333333",
          "commit": {"message": "Start the feature", "author": {"name": "Stub User", "email": "stub@histq.invalid",
                     "date": "2026-11-10T08:50:00Z"} }, "author": {{User}} },
         {"sha": "{{HeadSha}}", "html_url": "https://github.com/stub/stub/commit/1111111",
          "commit": {"message": "Finish the feature", "author": {"name": "Stub User", "email": "stub@histq.invalid",
                     "date": "2026-11-12T16:20:00Z"} }, "author": {{User}} }]
        """;

    private const string Files = """
        [{"sha": "4444444444444444444444444444444444444444", "filename": "feature.txt", "status": "modified",
          "additions": 12, "deletions": 3, "changes": 15,
          "patch": "@@ -1,5 +1,14 @@\n # Feature\n-TODO: write the feature\n-old line\n-another old line\n+The feature does three things:\n+\n+1. reads the input\n+2. checks it\n+3. writes the output\n+\n+Usage:\n+\n+    feature --input file\n+\n+See the docs for details.\n+Done.\n End."}]
        """;

    /// <summary>A <c>-HistqGitHubStubFiles</c> file of #1, added with one line.</summary>
    private static string GeneratedFile(string path) =>
        $$"""{"sha": "{{CreatedSha}}", "filename": "{{path}}", "status": "added", "additions": 1, "deletions": 0, "changes": 1, "patch": "{{JsonText(GeneratedHunk)}}"}""";

    /// <summary>#1's <c>changed_files</c>: <c>feature.txt</c> and the generated files.</summary>
    private static int ChangedFiles => 1 + GeneratedFiles(1).Count;

    private static string Search(IReadOnlyList<string> items) =>
        $$"""{"total_count": {{items.Count}}, "incomplete_results": false, "items": [{{string.Join(", ", items)}}]}""";

    /// <summary>Windows: whether <paramref name="method"/> <paramref name="url"/> is an avatar image request the stub
    /// answers (GET, https on the default port, on <see cref="AvatarHosts"/>), under every kind.</summary>
    internal static bool IsAvatarRequest(string method, Uri url) =>
        method == "GET" && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort
        && AvatarHosts.Contains(url.Host, StringComparer.Ordinal);

    /// <summary>Windows: <paramref name="url"/>'s route template, its host and the kind of path only (never a hash, an
    /// id, a login or a query): <c>gravatar.com/avatar/:hash</c>, <c>avatars.githubusercontent.com/u/:id</c> or
    /// <c>/:login</c>, else <c>&lt;host&gt;/:path</c>.</summary>
    internal static string AvatarRoute(Uri url)
    {
        string path = url.AbsolutePath;
        return url.Host switch
        {
            "gravatar.com" or "www.gravatar.com" when path.StartsWith("/avatar/", StringComparison.Ordinal) =>
                url.Host + "/avatar/:hash",
            "avatars.githubusercontent.com" => path.StartsWith("/u/", StringComparison.Ordinal)
                ? url.Host + "/u/:id"
                : url.Host + "/:login",
            _ => url.Host + "/:path",
        };
    }

    /// <summary>Windows: the answer to an avatar request (<see cref="IsAvatarRequest"/>): <see cref="AvatarPng"/> for
    /// a fixture author's Gravatar hash (<see cref="AvatarAuthors"/>) and for a GitHub id or login, 404 for anything
    /// else.</summary>
    internal static (int Status, byte[] Body) AvatarReply(Uri url)
    {
        string[] parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool found = url.Host == "avatars.githubusercontent.com"
            ? parts is ["u", var id] ? id.Length is >= 1 and <= 20 && id.All(char.IsAsciiDigit)
                : parts is [var login] && login.Length is >= 1 and <= 39
                    && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            : parts is ["avatar", var hash] && AvatarAuthors.Contains(hash);
        return found ? (200, AvatarPng) : (404, []);
    }

    // The request counters.

    /// <summary>
    /// Every hosting request of a stub run, counted (Windows addition): <see cref="Answered"/> by the stub (its 404s in
    /// <see cref="NotFound"/> too), <see cref="Refused"/> (it reached the stub for a host the stub does not serve: no
    /// answer, never forwarded) and <see cref="Bypassed"/> (a HostingHttp load that never reached the stub: sent
    /// through another client). A HostingHttp load is matched to the stub's record of it by method and URL (the stub
    /// never redirects, so one load is one request). A load cancelled before it reached the stub also counts as
    /// bypassed (the observer still sees it). <see cref="ForeignToken"/>: requests whose Authorization carried anything
    /// but the stub's token. Never a header's or a body's value.
    /// </summary>
    internal static class Ledger
    {
        private static readonly object LedgerGate = new();
        private static readonly Dictionary<string, int> Received = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, int> RefusedKeys = new(StringComparer.Ordinal);
        private static readonly SortedDictionary<string, int> Routes = new(StringComparer.Ordinal);
        private static int s_answered;
        private static int s_notFound;
        private static int s_refused;
        private static int s_bypassed;
        private static int s_observed;
        private static int s_foreignToken;
        private static readonly SortedDictionary<string, int> AvatarRoutes = new(StringComparer.Ordinal);
        private static readonly SortedDictionary<string, int> AvatarFetchRoutes = new(StringComparer.Ordinal);
        private static int s_avatarAnswered;
        private static int s_avatarFetches;

        private static string Key(string method, Uri url) => method + " " + url.AbsoluteUri;

        /// <summary>Windows: the stub answered an avatar request with <paramref name="status"/> (not in
        /// <see cref="Answered"/> or the routes).</summary>
        internal static void AvatarArrived(Uri url, int status)
        {
            lock (LedgerGate)
            {
                string route = $"GET {AvatarRoute(url)} {status.ToString(CultureInfo.InvariantCulture)}";
                AvatarRoutes[route] = AvatarRoutes.GetValueOrDefault(route) + 1;
                s_avatarAnswered++;
            }
        }

        /// <summary>Windows: AvatarSources.FetchObserver: an avatar load's request ended with <paramref name="status"/>
        /// (0: none came, a refused host among them).</summary>
        internal static void AvatarFetched(Uri url, int status)
        {
            lock (LedgerGate)
            {
                string route = $"GET {AvatarRoute(url)} {status.ToString(CultureInfo.InvariantCulture)}";
                AvatarFetchRoutes[route] = AvatarFetchRoutes.GetValueOrDefault(route) + 1;
                s_avatarFetches++;
            }
        }

        /// <summary>Avatar requests the stub answered.</summary>
        internal static int AvatarAnswered
        {
            get { lock (LedgerGate) return s_avatarAnswered; }
        }

        /// <summary>Avatar loads that sent a request (AvatarSources.FetchObserver), answered or not.</summary>
        internal static int AvatarFetches
        {
            get { lock (LedgerGate) return s_avatarFetches; }
        }

        /// <summary>The avatar requests the stub answered, by <c>GET &lt;route template&gt; &lt;status&gt;</c>.</summary>
        internal static IReadOnlyDictionary<string, int> AvatarAnsweredRoutes
        {
            get { lock (LedgerGate) return new SortedDictionary<string, int>(AvatarRoutes, StringComparer.Ordinal); }
        }

        /// <summary>The avatar loads' requests, by <c>GET &lt;route template&gt; &lt;status&gt;</c>.</summary>
        internal static IReadOnlyDictionary<string, int> AvatarFetchedRoutes
        {
            get { lock (LedgerGate) return new SortedDictionary<string, int>(AvatarFetchRoutes, StringComparer.Ordinal); }
        }

        /// <summary>A request reached the stub for a host it serves (counted before it is answered).</summary>
        internal static void Arrived(string method, Uri url, bool foreignToken)
        {
            lock (LedgerGate)
            {
                string key = Key(method, url);
                Received[key] = Received.GetValueOrDefault(key) + 1;
                string route = $"{method} {url.Host}{url.AbsolutePath}";
                Routes[route] = Routes.GetValueOrDefault(route) + 1;
                s_answered++;
                if (foreignToken)
                    s_foreignToken++;
            }
        }

        /// <summary>The stub answered 404.</summary>
        internal static void AnsweredNotFound()
        {
            lock (LedgerGate)
                s_notFound++;
        }

        /// <summary>A request reached the stub for a host it does not serve: it fails without an answer.</summary>
        internal static void Refuse(string method, Uri url)
        {
            lock (LedgerGate)
            {
                string key = Key(method, url);
                RefusedKeys[key] = RefusedKeys.GetValueOrDefault(key) + 1;
                s_refused++;
            }
        }

        /// <summary>HostingHttp.RequestObserver: a load ended. Not matched to a request the stub saw: bypassed.</summary>
        internal static void Observe(string method, Uri url)
        {
            lock (LedgerGate)
            {
                s_observed++;
                string key = Key(method, url);
                if (Take(Received, key) || Take(RefusedKeys, key))
                    return;
                s_bypassed++;
            }
        }

        private static bool Take(Dictionary<string, int> keys, string key)
        {
            if (!keys.TryGetValue(key, out int count) || count <= 0)
                return false;
            if (count == 1)
                keys.Remove(key);
            else
                keys[key] = count - 1;
            return true;
        }

        internal static int Answered
        {
            get { lock (LedgerGate) return s_answered; }
        }

        internal static int NotFound
        {
            get { lock (LedgerGate) return s_notFound; }
        }

        internal static int Refused
        {
            get { lock (LedgerGate) return s_refused; }
        }

        internal static int Bypassed
        {
            get { lock (LedgerGate) return s_bypassed; }
        }

        /// <summary>The requests outside the stub: refused and bypassed.</summary>
        internal static int NonStub
        {
            get { lock (LedgerGate) return s_refused + s_bypassed; }
        }

        /// <summary>HostingHttp loads that ended.</summary>
        internal static int Observed
        {
            get { lock (LedgerGate) return s_observed; }
        }

        internal static int ForeignToken
        {
            get { lock (LedgerGate) return s_foreignToken; }
        }

        /// <summary>The routes the stub answered (<c>METHOD host/path</c>, no query) with their counts.</summary>
        internal static IReadOnlyDictionary<string, int> AnsweredRoutes
        {
            get { lock (LedgerGate) return new SortedDictionary<string, int>(Routes, StringComparer.Ordinal); }
        }

        /// <summary>How many times the stub answered <paramref name="route"/> (<c>METHOD host/path</c>).</summary>
        internal static int Count(string route)
        {
            lock (LedgerGate)
                return Routes.GetValueOrDefault(route);
        }
    }
}

/// <summary>
/// Answers every request of the stub's client itself (the Mac's GitHubStubProtocol): the last handler, with no inner
/// handler, so it can never pass a request on. api.github.com gets <see cref="GitHubStub.Reply"/>, github.com
/// <see cref="GitHubStub.WebReply"/>; under <c>-HistqHostingStubKind gitlab</c> gitlab.com alone gets
/// <see cref="GitLabStub.Reply"/>, under <c>bitbucket</c> api.bitbucket.org alone <see cref="BitbucketStub.Reply"/>,
/// under <c>bbdc</c> bitbucket.example.com alone <see cref="BitbucketDCStub.Reply"/>, under <c>azure</c> dev.azure.com,
/// app.vssps.visualstudio.com and the Entra token route alone <see cref="AzureDevOpsStub.Reply"/> (each https on the
/// default port only); any other host fails as a transport error without an answer and is counted
/// (<see cref="GitHubStub.Ledger.Refuse"/>).
/// </summary>
internal sealed class GitHubStubHandler : HttpMessageHandler
{
    /// <summary><c>-HistqGitHubStubDelay "&lt;ms&gt;[,&lt;path part&gt;=&lt;ms&gt;...]"</c>: every stub answer comes ms
    /// late, or the ms of the first path part its URL's path contains; none: at once.</summary>
    private static readonly (int All, (string Part, int Ms)[] Parts) Delays = ReadDelays();

    /// <summary>The ms every answer waits (<c>-HistqGitHubStubDelay</c>'s value for all paths; 0 without one), for
    /// the probe JSON of <see cref="QaPrRun"/> (its first-content gate holds at 300).</summary>
    internal static int DelayMs => Delays.All;

    /// <summary>Some path part has a delay of its own (<c>-HistqGitHubStubDelay "300,files=900"</c>).</summary>
    internal static bool HasPartDelays => Delays.Parts.Length > 0;

    /// <summary><c>-HistqGitHubStubPageSize &lt;n&gt;</c>: the items of a list page; null without the flag.</summary>
    private static readonly int? PageSize =
        new LaunchFlags([.. Environment.GetCommandLineArgs().Skip(1)]).Int("-HistqGitHubStubPageSize") is { } size && size > 0
            ? size
            : null;

    private static (int, (string, int)[]) ReadDelays()
    {
        int all = 0;
        var parts = new List<(string, int)>();
        string flag = new LaunchFlags([.. Environment.GetCommandLineArgs().Skip(1)]).String("-HistqGitHubStubDelay") ?? "";
        foreach (string item in flag.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] pair = item.Split('=', 2).Select(part => part.Trim()).ToArray();
            if (pair.Length == 2 && int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out int ms))
                parts.Add((pair[0], ms));
            else if (int.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out int every))
                all = every;
        }

        return (all, [.. parts]);
    }

    /// <summary>Whether the stub answers <paramref name="method"/> <paramref name="url"/>: https on the default port, on
    /// api.github.com or github.com, on the kind's one host alone (gitlab.com, api.bitbucket.org,
    /// bitbucket.example.com), or under kind azure on Azure DevOps's hosts and the Entra token route alone; and
    /// (Windows) an avatar image GET under every kind (<see cref="GitHubStub.IsAvatarRequest"/>).</summary>
    private static bool Serves(string method, Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort
        && (GitHubStub.IsAvatarRequest(method, url)
            || (GitHubStub.Kind == HostingKind.AzureDevOps ? AzureDevOpsStub.Serves(method, url)
                : GitHubStub.KindHost is { } host ? url.Host == host
                : url.Host is "api.github.com" or "github.com"));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri url = request.RequestUri ?? throw new HttpRequestException(HttpRequestError.Unknown, "no URL");
        string method = request.Method.Method;
        if (!Serves(method, url))
        {
            GitHubStub.Ledger.Refuse(method, url);
            throw new HttpRequestException(HttpRequestError.ConnectionError, "the hosting stub does not serve this host");
        }

        // Windows: an avatar's picture, answered at once and counted apart (never in the hosting counts).
        if (GitHubStub.IsAvatarRequest(method, url))
        {
            (int status, byte[] image) = GitHubStub.AvatarReply(url);
            GitHubStub.Ledger.AvatarArrived(url, status);
            var answer = new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new ByteArrayContent(image),
                RequestMessage = request,
            };
            if (status == 200)
                answer.Content.Headers.TryAddWithoutValidation("Content-Type", "image/png");
            return answer;
        }

        byte[]? body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        string? authorization = request.Headers.TryGetValues("Authorization", out IEnumerable<string>? values)
            ? string.Join(", ", values)
            : null;
        // Azure DevOps's sign-in token (task 16.3) is the stub's too.
        bool foreignToken = authorization is not null && authorization != $"Bearer {GitHubStub.Token}"
            && authorization != $"token {GitHubStub.Token}" && authorization != $"Bearer {AzureDevOpsStub.SignInToken}";
        GitHubStub.Ledger.Arrived(method, url, foreignToken);

        bool gitLab = url.Host == GitLabStub.Repository.Host;
        bool cloud = url.Host == BitbucketStub.ApiHost;
        bool dataCenter = url.Host == BitbucketDCStub.Repository.Host;
        bool azure = GitHubStub.Kind == HostingKind.AzureDevOps;
        // Azure's answers name #1's commits as the opened repository has them: read once, first.
        if (azure && url.Host == AzureDevOpsStub.Repository.Host)
            await AzureDevOpsStub.ReadyAsync(cancellationToken).ConfigureAwait(false);
        (int Status, string Body) reply;
        // The writes of the API hosts fail; the sign-in's OAuth routes and GitLab's rebase (which fails later, through
        // its merge_error) are let through, as on the Mac (Bitbucket Cloud's failure in its own error shape).
        if (GitHubStub.FailsWrites && GitHubStub.IsWrite(method, url, body)
            && (url.Host == "api.github.com" || cloud || dataCenter
                || (azure && !AzureDevOpsStub.IsTokenRoute(method, url))
                || (gitLab && !GitLabStub.IsOAuth(url) && !GitLabStub.IsRebase(method, url))))
        {
            reply = cloud
                ? (500, """{"type": "error", "error": {"message": "Stub write failure"}}""")
                : (500, """{"message": "Stub write failure"}""");
        }
        else
        {
            reply = azure ? AzureDevOpsStub.Reply(method, url, body)
                : gitLab ? GitLabStub.Reply(method, url, body)
                : cloud ? BitbucketStub.Reply(method, url, body)
                : dataCenter ? BitbucketDCStub.Reply(method, url, body)
                : url.Host == "github.com" ? GitHubStub.WebReply(method, url, body)
                : GitHubStub.Reply(method, url, body);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // Data Center names the token's user on every answer (its CurrentUserAsync reads it).
        if (dataCenter)
            headers["X-AUSERNAME"] = BitbucketDCStub.Username;
        if (Page(reply, url, method) is { } page)
        {
            reply = (reply.Status, page.Body);
            foreach ((string name, string value) in page.Headers)
                headers[name] = value;
        }

        int delay = Delays.Parts.FirstOrDefault(part => url.AbsolutePath.Contains(part.Part, StringComparison.Ordinal)) is
            { Part: not null } found ? found.Ms : Delays.All;
        if (delay > 0)
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        if (reply.Status == 404)
            GitHubStub.Ledger.AnsweredNotFound();

        var response = new HttpResponseMessage((HttpStatusCode)reply.Status)
        {
            Content = new ByteArrayContent(Encoding.UTF8.GetBytes(reply.Body)),
            RequestMessage = request,
        };
        response.Content.Headers.TryAddWithoutValidation("Content-Type", "application/json");
        foreach ((string name, string value) in headers)
            response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    /// <summary>With <c>-HistqGitHubStubPageSize</c>, the page <paramref name="url"/>'s <c>page</c> query asks (1
    /// without) of an api.github.com or gitlab.com GET's list (a JSON array, or GitHub's <c>items</c> or
    /// <c>check_runs</c> list in its object), and the headers to the next and last pages: GitHub's <c>Link</c>, GitLab's
    /// <c>X-Next-Page</c> (empty on the last page) and <c>X-Total-Pages</c>; null for any other answer.</summary>
    private static (string Body, (string Name, string Value)[] Headers)? Page((int Status, string Body) reply, Uri url, string method)
    {
        bool gitLab = url.Host == GitLabStub.Repository.Host;
        if (PageSize is not { } size || method != "GET" || reply.Status != 200 || !(gitLab || url.Host == "api.github.com"))
            return null;
        JsonNode? json;
        try
        {
            json = JsonNode.Parse(reply.Body);
        }
        catch (JsonException)
        {
            return null;
        }

        string? key = !gitLab && json is JsonObject found
            ? new[] { "items", "check_runs" }.FirstOrDefault(name => found[name] is JsonArray)
            : null;
        if ((key is null ? json as JsonArray : json![key] as JsonArray) is not { } items)
            return null;
        int number = Math.Max(int.TryParse(GitHubStub.QueryItem(url, "page"), NumberStyles.None, CultureInfo.InvariantCulture, out int asked) ? asked : 1, 1);
        int last = Math.Max((items.Count + size - 1) / size, 1);
        var slice = new JsonArray([.. items.Skip((number - 1) * size).Take(size).Select(item => item?.DeepClone())]);
        JsonNode paged = slice;
        if (key is not null)
        {
            var copy = (JsonObject)json!.DeepClone();
            copy[key] = slice;
            paged = copy;
        }

        if (gitLab)
        {
            return (paged.ToJsonString(),
            [
                ("X-Next-Page", number < last ? (number + 1).ToString(CultureInfo.InvariantCulture) : ""),
                ("X-Total-Pages", last.ToString(CultureInfo.InvariantCulture)),
            ]);
        }

        // The request's URL with only `page` changed: the client checks the link's origin.
        string Link(int page, string rel)
        {
            string query = url.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
            IEnumerable<string> kept = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(item => item.Split('=', 2)[0] != "page");
            string target = url.GetLeftPart(UriPartial.Path) + "?"
                + string.Join("&", kept.Append(string.Create(CultureInfo.InvariantCulture, $"page={page}")));
            return $"<{target}>; rel=\"{rel}\"";
        }

        List<string> links = number < last ? [Link(number + 1, "next")] : [];
        links.Add(Link(last, "last"));
        return (paged.ToJsonString(), [("Link", string.Join(", ", links))]);
    }
}
#endif
