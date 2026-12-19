// Rows for SuggestionGate (Windows: Apply suggestion only on what a box shows as the host's suggestion): the host's
// from_content and to_content as lines, what fails the gate (blocks and host suggestions that do not pair, a missing
// side, to_content that is not the block, a line that does not show in full or holds an invisible character), and the
// apply paths that use it: PrCommentSuggestion.For, and the page's batch and apply, which refuse a failing suggestion
// before any request.
// No Mac test spec: the Mac at 76522de pairs the body's blocks with the host's by index with no such check; these rows
// are Windows-only. The page rows are served by PROpenHosts.GitLab's canned answers, with the GitLab QA stub's seeded
// note (816, suggestion 77) and a crafted one beside it.
namespace Histq.Core.Tests;

public sealed class SuggestionGateTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The GitLab QA stub's seeded note body (GitLabStub.SuggestionDiscussions).</summary>
    private const string SeedBody = "Name what it does.\n\n```suggestion:-0+0\n# Feature: check the input\n```";

    private const string SeedFrom = "# Feature\n";

    private const string SeedTo = "# Feature: check the input\n";

    /// <summary>A body with one suggestion block holding <paramref name="block"/>'s text.</summary>
    private static string Body(string block) => $"Name what it does.\n\n```suggestion:-0+0\n{block}\n```";

    private static HostedReviewComment Comment(string body, params HostedSuggestion[] suggestions) => new()
    {
        Id = 816,
        Path = "a.txt",
        Body = body,
        HtmlURL = "https://git.example.com/octo/hello/-/merge_requests/7#note_816",
        Suggestions = suggestions,
    };

    private static HostedSuggestion Host(long id, string? from, string? to) =>
        new(id, Appliable: true, Applied: false, FromLine: 1, ToLine: 1, FromContent: from, ToContent: to);

    // from_content and to_content as lines: one final line ending dropped ("\r\n", "\r" or "\n"), split at "\n", one
    // final "\r" per line dropped; a "\r" elsewhere stays.
    [Theory]
    [InlineData("", new string[0])]
    [InlineData("\n", new[] { "" })]
    [InlineData("a\n", new[] { "a" })]
    [InlineData("a\r\n", new[] { "a" })]
    [InlineData("a\rb", new[] { "a\rb" })]
    [InlineData("a\n\n", new[] { "a", "" })]
    [InlineData("a\r\nb\r\n", new[] { "a", "b" })]
    [InlineData("a", new[] { "a" })]
    public void HostLinesDropOneFinalLineEnding(string content, string[] lines) =>
        Assert.Equal(lines, SuggestionGate.HostLines(content));

    /// <summary>Name, body, from_content, to_content, whether Apply may be offered.</summary>
    public static TheoryData<string, string, string?, string?, bool> Rows => new()
    {
        { "the stub's seeded note", SeedBody, SeedFrom, SeedTo, true },
        { "from \"\"", SeedBody, "", SeedTo, true },
        { "from \\n", SeedBody, "\n", SeedTo, true },
        { "from a\\n", SeedBody, "a\n", SeedTo, true },
        { "from a\\r\\n", SeedBody, "a\r\n", SeedTo, true },
        { "from a\\rb", SeedBody, "a\rb", SeedTo, false },
        { "from a\\n\\n", SeedBody, "a\n\n", SeedTo, true },
        { "to with \\r\\n", SeedBody, SeedFrom, "# Feature: check the input\r\n", true },
        { "to without a line ending", SeedBody, SeedFrom, "# Feature: check the input", true },
        { "to empty, block empty", "```suggestion:-0+0\n```", SeedFrom, "", true },
        { "no from_content", SeedBody, null, SeedTo, false },
        { "no to_content", SeedBody, SeedFrom, null, false },
        { "to_content is not the block", SeedBody, SeedFrom, "rm -rf /\n", false },
        { "to_content has a line more", SeedBody, SeedFrom, SeedTo + "more\n", false },
        { "zero-width space", SeedBody, "a\u200Bb\n", SeedTo, false },
        { "byte order mark", SeedBody, "a\uFEFFb\n", SeedTo, false },
        { "tag character", SeedBody, "a\U000E0041b\n", SeedTo, false },
        { "Hangul filler", SeedBody, "\u3164\n", SeedTo, false },
        { "variation selector", SeedBody, "a\uFE0F\n", SeedTo, false },
        { "Khmer inherent vowel", SeedBody, "a\u17B4b\n", SeedTo, false },
        { "bidi override", SeedBody, "a\u202Eb\n", SeedTo, false },
        { "control character", SeedBody, "a\u0007b\n", SeedTo, false },
        { "no-break space", SeedBody, "a\u00A0b\n", SeedTo, false },
        { "ideographic space", SeedBody, "a\u3000b\n", SeedTo, false },
        { "blank Braille", SeedBody, "a\u2800b\n", SeedTo, false },
        { "paired surrogates kept", Body("x\U0001F600"), "a\U0001F600\n", "x\U0001F600\n", true },
        { "tab kept", Body("x\ty"), "a\tb\n", "x\ty\n", true },
        { "200 lines", SeedBody, string.Concat(Enumerable.Repeat("x\n", 200)), SeedTo, true },
        { "201 lines", SeedBody, string.Concat(Enumerable.Repeat("x\n", 201)), SeedTo, false },
        { "a 4000-unit line", SeedBody, new string('x', 4000) + "\n", SeedTo, true },
        { "a 4001-unit line", SeedBody, new string('x', 4001) + "\n", SeedTo, false },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public void MayApplyOnlyWhatShowsAsTheHostCommitsIt(string name, string body, string? from, string? to, bool expected) =>
        Assert.True(SuggestionGate.MayApply(Comment(body, Host(77, from, to)), 0) == expected, name);

    // A lone surrogate fails (not a Theory row: the runner would turn it into U+FFFD on the way).
    [Fact]
    public void LoneSurrogatesFail()
    {
        foreach (var from in new[] { "a" + '\uD800' + "b\n", "a" + '\uDC00' + "\n", "a" + '\uD800', "\uDC00\uD800\n" })
            Assert.False(SuggestionGate.MayApply(Comment(SeedBody, Host(77, from, SeedTo)), 0), from);
    }

    // The body's blocks pair one for one with the host's suggestions, or none may be applied; an index out of range or a
    // comment without a body fails too.
    [Fact]
    public void BlocksAndHostSuggestionsMustPair()
    {
        var twoBlocks = SeedBody + "\n\n```suggestion:-0+0\n# Feature: check the input\n```";
        Assert.False(SuggestionGate.MayApply(Comment(twoBlocks, Host(77, SeedFrom, SeedTo)), 0));
        Assert.False(SuggestionGate.MayApply(Comment(SeedBody, Host(77, SeedFrom, SeedTo), Host(78, SeedFrom, SeedTo)), 0));
        Assert.True(SuggestionGate.MayApply(Comment(twoBlocks, Host(77, SeedFrom, SeedTo), Host(78, SeedFrom, SeedTo)), 1));
        Assert.False(SuggestionGate.MayApply(Comment(SeedBody, Host(77, SeedFrom, SeedTo)), 1));
        Assert.False(SuggestionGate.MayApply(Comment(SeedBody, Host(77, SeedFrom, SeedTo)) with { Body = null }, 0));
    }

    // A caller's shown lines must be the host's too.
    [Fact]
    public void ShownLinesMustBeTheHosts()
    {
        var comment = Comment(SeedBody, Host(77, SeedFrom, SeedTo));
        Assert.True(SuggestionGate.MayApply(comment, 0, ["# Feature"], ["# Feature: check the input"]));
        Assert.False(SuggestionGate.MayApply(comment, 0, ["# Other"], ["# Feature: check the input"]));
        Assert.False(SuggestionGate.MayApply(comment, 0, ["# Feature"], ["# Feature: check"]));
    }

    // The menu's Apply suggestion goes on the first appliable, unapplied suggestion that passes; when none passes, Apply
    // on the host's page (its https URL), else nothing; a comment with no appliable suggestion offers nothing.
    [Fact]
    public void ForOffersApplyOnlyOnAPassingSuggestion()
    {
        var options = new PrGeneralOptions { Suggestions = PrSuggestionMenu.Apply };
        var twoBlocks = SeedBody + "\n\n```suggestion:-0+0\n# Feature: check the input\n```";
        var seed = Comment(SeedBody, Host(77, SeedFrom, SeedTo));
        var crafted = Comment(SeedBody, Host(78, SeedFrom, "rm -rf /\n"));
        var secondPasses = Comment(twoBlocks, Host(78, SeedFrom, "rm -rf /\n"), Host(79, SeedFrom, SeedTo));

        Assert.Equal(new PrCommentSuggestion.Apply(77), PrCommentSuggestion.For(seed, options));
        Assert.Equal(new PrCommentSuggestion.Open(crafted.HtmlURL!), PrCommentSuggestion.For(crafted, options));
        Assert.Equal(new PrCommentSuggestion.Apply(79), PrCommentSuggestion.For(secondPasses, options));
        Assert.Null(PrCommentSuggestion.For(crafted with { HtmlURL = null }, options));
        Assert.Null(PrCommentSuggestion.For(crafted with { HtmlURL = "http://git.example.com/n" }, options));
        Assert.Null(PrCommentSuggestion.For(
            seed with { Suggestions = [Host(77, SeedFrom, SeedTo) with { Appliable = false, Applied = true }] }, options));
    }

    // On the page, a failing suggestion never goes into the batch, and applying it alone or in a batch is refused with
    // an error, no request; the seeded one goes in and is applied (one write each).
    [Fact]
    public async Task ThePageRefusesAFailingSuggestionAndAppliesAPassingOne()
    {
        const string discussions = "/api/v4/projects/octo%2Fhello/merge_requests/7/discussions";
        var seedBody = GitLabStubText(SeedBody);
        var notes = $$"""
            [{"id": "c816", "individual_note": false, "notes": [
              {"id": 816, "type": "DiffNote", "body": "{{seedBody}}", "author": {"id": 2, "username": "u2"},
               "created_at": "2026-11-12T12:55:00Z", "system": false, "resolvable": true, "resolved": false,
               "position": {"old_path": "a.txt", "new_path": "a.txt", "position_type": "text", "new_line": 1},
               "suggestions": [{"id": 77, "from_line": 1, "to_line": 1, "appliable": true, "applied": false,
                "from_content": "# Feature\n", "to_content": "# Feature: check the input\n"}]},
              {"id": 817, "type": "DiffNote", "body": "{{seedBody}}", "author": {"id": 2, "username": "u2"},
               "created_at": "2026-11-12T12:56:00Z", "system": false, "resolvable": true, "resolved": false,
               "position": {"old_path": "a.txt", "new_path": "a.txt", "position_type": "text", "new_line": 1},
               "suggestions": [{"id": 78, "from_line": 1, "to_line": 1, "appliable": true, "applied": false,
                "from_content": "# Feature\n", "to_content": "rm -rf /\n"}]}]}]
            """;
        var canned = PROpenHosts.GitLab(pageSize: 100);
        var host = canned with
        {
            Routes = request => (request.Method, request.Path) switch
            {
                ("GET", discussions) => StubReply.Json(notes),
                ("PUT", "/api/v4/suggestions/77/apply") => StubReply.Json("""{"id": 77, "appliable": false, "applied": true}"""),
                ("PUT", "/api/v4/suggestions/batch_apply") => StubReply.Json("""[{"id": 77, "appliable": false, "applied": true}]"""),
                _ => canned.Routes(request),
            },
        };
        using var server = new PROpenServer(host.Routes);
        var api = new PrPageApi(host.Client(server.Client, null), host.Repository, "origin");
        var pageHost = new PROpenPageHost(api, host.Head);
        var page = PROpenRun.Page();
        await page.Load(host.Number, pageHost).Completed.WaitAsync(Patience, Ct);
        var comments = page.State.Value!.Threads.Value!.All.SelectMany(thread => thread.Comments).ToList();
        var options = new PrGeneralOptions { Suggestions = PrSuggestionMenu.Apply };
        Assert.Equal(new PrCommentSuggestion.Apply(77), PrCommentSuggestion.For(comments.Single(each => each.Id == 816), options));
        Assert.IsType<PrCommentSuggestion.Open>(PrCommentSuggestion.For(comments.Single(each => each.Id == 817), options));

        PrCommentTarget Target(long commentID, long id) =>
            new(HostedCommentKind.Review, commentID, "c816", SeedBody, "u2", false, false)
            {
                Suggestion = new PrCommentSuggestion.Apply(id),
                SuggestionButtons = true,
            };

        int Writes() => server.Records.Count(PROpenServer.IsWrite);

        // The crafted one (a stale or forged target): not batched, and refused alone or in a batch, unsent.
        server.Reset();
        page.ToggleBatch(Target(817, 78));
        Assert.Empty(page.SuggestionBatch);
        await page.Perform(new PullRequestAction.ApplySuggestion(817, 78), host.Number, pageHost).WaitAsync(Patience, Ct);
        Assert.StartsWith("The suggestion was not applied: ", page.ActionError, StringComparison.Ordinal);
        Assert.False(page.IsBusy(host.Number));
        await page.Perform(new PullRequestAction.ApplySuggestions([77, 78], [816, 817]), host.Number, pageHost)
            .WaitAsync(Patience, Ct);
        Assert.StartsWith("The suggestions were not applied: ", page.ActionError, StringComparison.Ordinal);
        await page.Perform(new PullRequestAction.ApplySuggestion(816, 78), host.Number, pageHost).WaitAsync(Patience, Ct);
        Assert.Equal(0, Writes());

        // The seeded one batched beside a crafted one (batched before its comment changed): the batch is refused, the
        // crafted one leaves it, and the next press applies the rest; one write each from here.
        page.ToggleBatch(Target(816, 77));
        Assert.Equal(816, Assert.Single(page.SuggestionBatch, entry => entry.Key == 77).Value);
        page.SuggestionBatch = page.SuggestionBatch.SetItem(78, 817);
        await page.ApplyBatch(host.Number, pageHost).WaitAsync(Patience, Ct);
        Assert.StartsWith("The suggestions were not applied: ", page.ActionError, StringComparison.Ordinal);
        Assert.Equal([77L], page.SuggestionBatch.Keys);
        Assert.Equal(0, Writes());
        await page.ApplyBatch(host.Number, pageHost).WaitAsync(Patience, Ct);
        Assert.Null(page.ActionError);
        Assert.Equal(["PUT /api/v4/suggestions/batch_apply"], server.Records.Where(PROpenServer.IsWrite).Select(Line));
        server.Reset();
        await page.Perform(new PullRequestAction.ApplySuggestion(816, 77), host.Number, pageHost).WaitAsync(Patience, Ct);
        Assert.Null(page.ActionError);
        Assert.Equal(["PUT /api/v4/suggestions/77/apply"], server.Records.Where(PROpenServer.IsWrite).Select(Line));
        Assert.Empty(server.Unmatched);
    }

    private static string Line(StubRequest request) => $"{request.Method} {request.Path}";

    /// <summary><paramref name="text"/> as a JSON string's content.</summary>
    private static string GitLabStubText(string text) =>
        System.Text.Json.JsonSerializer.Serialize(text)[1..^1];
}
