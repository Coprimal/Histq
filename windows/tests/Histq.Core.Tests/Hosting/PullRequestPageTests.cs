// Rows for the pull request page model (PullRequestPage, PrThreads): the threads' REST comments joined with their
// GraphQL states and why resolving is unavailable, the parts each action reads again after it (PRRereads), the last
// 8 details kept for a revisit, and a newer load dropping an older one's answer. The request counts of an open and of the re-reads are PROpenRequestTests' (task 7.6).
// Ported from PRDetailView.swift at 76522de (PRThreads 117, PullRequestAction.rereads 488-519, the detail cache 1410).
// No Mac test spec: the Mac model is App code and no Mac test exercises it; these rows are Windows-only. Served by
// StubHandler with a fake token, an injected clock and wait, so nothing sleeps.
namespace Histq.Core.Tests;

public sealed class PullRequestPageTests
{
    private static readonly HostedRepository Repo = new("github.com", "octo", "hello");
    private const string Head = "1111111111111111111111111111111111111111";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The threads' comments come from REST and only their states from GraphQL: a failed state read keeps the threads
    // and says why resolving is unavailable; states that join no thread say so in the host's name; joined states say
    // nothing.
    [Fact]
    public void ThreadsJoinTheirStatesAndSayWhyResolvingIsUnavailable()
    {
        var comments = Loadable<IReadOnlyList<HostedReviewComment>>.Loaded(
        [
            new HostedReviewComment { Id = 401, Path = "a.txt", Line = 1, PullRequestReviewID = 300 },
            new HostedReviewComment { Id = 402, Path = "a.txt", Line = 1, InReplyToID = 401, PullRequestReviewID = 301 },
        ]);
        var joined = PrThreads.From(
            comments, Loadable<IReadOnlyList<HostedReviewThreadState>>.Loaded([new("T1", false, false, true, false, 401)]),
            "GitHub").Value!;
        var failed = PrThreads.From(
            comments, Loadable<IReadOnlyList<HostedReviewThreadState>>.Failed("GitHub refused the request: no"), "GitHub")
            .Value!;
        var unjoined = PrThreads.From(
            comments, Loadable<IReadOnlyList<HostedReviewThreadState>>.Loaded([new("T9", false, false, true, false, 999)]),
            "GitHub").Value!;

        Assert.Equal([401L], joined.All.Select(thread => thread.Id));
        Assert.Equal([401L, 402L], joined.All[0].Comments.Select(comment => comment.Id));
        Assert.Equal("T1", joined.All[0].State?.Id);
        Assert.Equal([301L], joined.ReplyOnlyReviewIDs);
        Assert.Null(joined.ResolveUnavailable);
        Assert.Equal(("GitHub refused the request: no", true), (failed.ResolveUnavailable, failed.StatesFailed));
        Assert.Single(failed.All);
        Assert.Equal("GitHub did not say which conversations these comments belong to.", unjoined.ResolveUnavailable);
        Assert.False(unjoined.StatesFailed);
    }

    // Each action reads again only the parts it changed; one that may change more (or acts on a pending comment, or
    // edits the description) loads the page again, and only those read the PRs tab's lists again.
    [Fact]
    public void EachActionRereadsOnlyThePartsItChanged()
    {
        var general = new HostedComment { Id = 5 };
        PrReactionTarget Reaction(HostedCommentKind kind, long id) => new(kind, id, null, [], "octo");
        PrCommentTarget Target(HostedCommentKind kind, long id) => new(kind, id, null, "b", "octo", true, true);
        var rows = new (PullRequestAction Action, PrRereads? Rereads)[]
        {
            (new PullRequestAction.Reply(401, "r"), PrRereads.Threads),
            (new PullRequestAction.Resolve(new("T1", false, false, true, false), true), PrRereads.Threads | PrRereads.Pull),
            (new PullRequestAction.Comment("c"), PrRereads.Comments),
            (new PullRequestAction.General(new PrGeneralAction.Reply(general, "r")), PrRereads.Comments),
            (new PullRequestAction.General(new PrGeneralAction.Resolve(general, true)), PrRereads.Comments | PrRereads.Pull),
            (new PullRequestAction.General(new PrGeneralAction.React(Reaction(HostedCommentKind.General, 5), "+1", true)),
                PrRereads.Comments),
            (new PullRequestAction.General(new PrGeneralAction.React(Reaction(HostedCommentKind.Review, 401), "+1", true)),
                PrRereads.Threads),
            (new PullRequestAction.General(new PrGeneralAction.React(
                Reaction(HostedCommentKind.Review, HostedPendingReview.Id(7)), "+1", true)), null),
            (new PullRequestAction.General(new PrGeneralAction.Edit(Target(HostedCommentKind.Review, 401), "e")),
                PrRereads.Threads),
            (new PullRequestAction.General(new PrGeneralAction.Edit(PrCommentTarget.Description("d", null), "e")), null),
            (new PullRequestAction.ItemReaction("+1", true), PrRereads.Reactions),
            (new PullRequestAction.SetTask(7, true), PrRereads.Tasks | PrRereads.Pull),
            (new PullRequestAction.Merge(HostedMergeMethod.Squash, Head), null),
            (new PullRequestAction.SubmitPending(HostedReviewEvent.Comment, ""), null),
        };

        foreach (var (action, rereads) in rows)
        {
            Assert.Equal(rereads, action.Rereads);
            Assert.Equal(rereads is null, action.ChangesList);
        }
    }

    // A revisit shows the kept detail at once while it loads again; only the last 8 pull requests are kept, so the
    // ninth one back starts from loading.
    [Fact]
    public async Task TheLastEightDetailsShowAtOnceOnARevisit()
    {
        using var stub = new StubHandler(Route);
        var host = new Host(new PrPageApi(GitHubClientTests.Client(stub), Repo, "origin"));
        var page = new PullRequestPage(now: () => DateTimeOffset.UnixEpoch, sleep: (_, _) => Task.CompletedTask);

        for (var number = 1; number <= 9; number++)
        {
            var run = page.Load(number, host);
            Assert.Equal(LoadableState.Loading, page.State.State);
            await run.Completed.WaitAsync(StubHandler.Patience, Ct);
            Assert.Equal(number, page.State.Value?.Pull.Number);
            Assert.Equal(LoadableState.Loaded, page.State.Value?.Files.State);
        }

        var evicted = page.Load(1, host);
        Assert.Equal(LoadableState.Loading, page.State.State);
        await evicted.Completed.WaitAsync(StubHandler.Patience, Ct);
        var kept = page.Load(5, host);
        Assert.Equal(5, page.State.Value?.Pull.Number);
        await kept.Completed.WaitAsync(StubHandler.Patience, Ct);
        Assert.DoesNotContain(stub.Unmatched, request => request.Path != "/graphql");
    }

    // A load the user left for another pull request never puts its answer in, however late it comes.
    [Fact]
    public async Task ANewerLoadDropsAnOlderLoadsAnswer()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stub = new StubHandler(request =>
        {
            if (request.Method == "GET" && request.Path == "/repos/octo/hello/pulls/1")
            {
                arrived.TrySetResult();
                Hold(open.Task);
            }

            return Route(request);
        });
        var host = new Host(new PrPageApi(GitHubClientTests.Client(stub), Repo, "origin"));
        var page = new PullRequestPage(now: () => DateTimeOffset.UnixEpoch, sleep: (_, _) => Task.CompletedTask);

        var older = page.Load(1, host);
        await arrived.Task.WaitAsync(StubHandler.Patience, Ct);
        await page.Load(2, host).Completed.WaitAsync(StubHandler.Patience, Ct);
        open.TrySetResult();
        await older.Completed.WaitAsync(StubHandler.Patience, Ct);

        Assert.Equal(LoadableState.Loaded, page.State.State);
        Assert.Equal(2, page.State.Value?.Pull.Number);
        Assert.Null(page.ActionError);
    }

    /// <summary>Holds the stub's thread until <paramref name="open"/> completes (bounded by
    /// <see cref="StubHandler.Patience"/>).</summary>
    private static void Hold(Task open) => open.Wait(StubHandler.Patience);

    /// <summary>A pull request numbered by its path, with one comment, review and review comment; GraphQL is left
    /// unanswered (its parts may fail on their own).</summary>
    private static StubReply? Route(StubRequest request)
    {
        const string user = """{"id": 1, "login": "octo"}""";
        var segments = request.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (request.Path == "/user")
            return StubReply.Json(user);
        // The push right the pull request does not nest (GitHubClient.PullRequestAsync).
        if (request.Path == "/repos/octo/hello")
            return StubReply.Json("""{"permissions": {"push": true}}""");
        if (segments is not ["repos", "octo", "hello", var kind, var number, .. var rest])
            return null;
        return (kind, rest) switch
        {
            ("pulls", []) => StubReply.Json($$"""
                {"id": {{number}}, "number": {{number}}, "title": "T", "state": "open", "mergeable": true,
                 "html_url": "https://github.com/octo/hello/pull/{{number}}", "user": {{user}},
                 "head": {"label": "octo:feature", "ref": "feature", "sha": "{{Head}}"},
                 "base": {"label": "octo:main", "ref": "main", "sha": "2222222222222222222222222222222222222222"}
                }
                """),
            ("issues", ["comments"]) => StubReply.Json($$"""[{"id": 101, "user": {{user}}, "body": "c"}]"""),
            ("issues", ["timeline"]) => StubReply.Json("[]"),
            ("pulls", ["reviews"]) => StubReply.Json($$"""[{"id": 300, "user": {{user}}, "state": "COMMENTED"}]"""),
            ("pulls", ["comments"]) => StubReply.Json(
                $$"""[{"id": 401, "pull_request_review_id": 300, "path": "a.txt", "line": 1, "user": {{user}}}]"""),
            ("pulls", ["commits"]) => StubReply.Json("[]"),
            ("commits", ["check-runs"]) => StubReply.Json("""{"total_count": 0, "check_runs": []}"""),
            ("pulls", ["files"]) => StubReply.Json("""[{"filename": "a.txt", "status": "modified", "additions": 1, "deletions": 1}]"""),
            _ => null,
        };
    }

    private sealed class Host(PrPageApi api) : IPrPageHost
    {
        public PrPageApi? Api => api;

        public string? RowHeadSha(int number) => Head;

        public HostedPullRequest? OpenPull(int number) => null;

        public void RefreshLists()
        {
        }

        public void ShowActionNotice(string notice)
        {
        }
    }
}
