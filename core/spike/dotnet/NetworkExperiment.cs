// S7: the core's requests through the host's HttpClient, against today's clients, both on a stub.
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Histq.Core;

namespace CoreSpike;

internal static class NetworkExperiment
{
    private const string Token = "histq-fake-token-0123456789";
    private const string PullsUrl = "https://api.github.com/repos/octo/hello/pulls?state=open&per_page=100";

    /// <summary>The options <c>HostingHttp.Decode</c> reads the models with. Internal, like that method.</summary>
    private static readonly JsonSerializerOptions ModelOptions =
        (JsonSerializerOptions)typeof(HostingHttp)
            .GetProperty("JsonOptions", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    public static async Task<Metrics> S7Async(Side side, string mode, int count)
    {
        var asked = 0;
        var stub = new StubHandler(mode == "pulls" ? ServePulls : ServeChat);
        var host = new CoreHost
        {
            Client = stub.Client,
            Token = async (_, ct) =>
            {
                Interlocked.Increment(ref asked);
                // In the app this ends in the credential store or a refresh, so it is really asynchronous there too.
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
                return Token;
            },
        };
        Metrics metrics;
        switch (mode)
        {
            case "pulls":
                var pulls = side == Side.Rust
                    ? await CorePullsAsync(host).ConfigureAwait(false)
                    : await NativePullsAsync(stub.Client).ConfigureAwait(false);
                metrics = new Metrics { ["result_hash"] = Prove(pulls), ["pulls"] = pulls.Count };
                break;
            case "stream-cancel":
                metrics = await CancelStreamAsync(side, stub, host).ConfigureAwait(false);
                break;
            default:
                var done = await Core.RunAsync(
                    new CoreRequest { TokenLoop = new TokenLoop(count) }.Message(), host).ConfigureAwait(false);
                if (done.Decode(CoreJson.Default.TokensDone).Tokens != count)
                    throw new HarnessException("the core counted other tokens");
                metrics = [];
                break;
        }

        // What ends on other threads gets a moment.
        await Measure.WaitAsync(5, () => Ledger.Alive == 0 && stub.Running == 0).ConfigureAwait(false);
        if (mode != "tokens")
        {
            metrics["requests"] = stub.Requests.Count;
            metrics["requests_hash"] = Prove(stub.Requests);
        }

        metrics["token_callbacks"] = Volatile.Read(ref asked);
        metrics["leaked"] = Ledger.Alive + stub.Running;
        return metrics;
    }

    /// <summary>Method, URL, the headers a server looks at, and the body, in no order: pages 2 and 3 are asked at the
    /// same time.</summary>
    private static string Prove(IReadOnlyList<StubRequest> requests)
    {
        string[] names = ["Accept", "Authorization", "Content-Type", "User-Agent", "X-GitHub-Api-Version"];
        var texts = requests.Select(request => string.Join('\n', [
            request.Method, request.Url, .. names.Select(name => request.Header(name) ?? "-"),
            // The order of an object's keys is not the same.
            request.Body is null ? "-" : Sorted(JsonNode.Parse(request.Body))!.ToJsonString(),
        ]));
        var proof = new Proof();
        foreach (var text in texts.Order(StringComparer.Ordinal))
            proof.Add(text);
        return proof.Hex();
    }

    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject members => new JsonObject(members.OrderBy(member => member.Key, StringComparer.Ordinal)
            .Select(member => KeyValuePair.Create(member.Key, Sorted(member.Value)))),
        JsonArray items => new JsonArray([.. items.Select(Sorted)]),
        _ => node?.DeepClone(),
    };

    // Pull requests

    /// <summary>3 pages of 100. Refuses a request that today's client would not send.</summary>
    private static StubReply ServePulls(StubRequest request)
    {
        var page = request.Url switch
        {
            PullsUrl => 1,
            PullsUrl + "&page=2" => 2,
            PullsUrl + "&page=3" => 3,
            _ => 0,
        };
        if (page == 0 || request.Method != "GET" || request.Header("Accept") != "application/vnd.github.full+json"
            || request.Header("X-GitHub-Api-Version") != "2022-11-28" || request.Header("User-Agent") != "Histq"
            || request.Header("Authorization") != $"Bearer {Token}")
        {
            return StubReply.Json("""{"message":"unexpected request"}""", 400);
        }

        static string Link(int page, string rel) =>
            $"<https://api.github.com/repositories/1/pulls?state=open&per_page=100&page={page}>; rel=\"{rel}\"";
        List<string> links = [];
        if (page < 3)
            links.AddRange([Link(page + 1, "next"), Link(3, "last")]);
        if (page > 1)
            links.Add(Link(1, "first"));
        var pulls = Enumerable.Range((page - 1) * 100 + 1, 100).Select(PullJson);
        return StubReply.Json(
            $"[{string.Join(',', pulls)}]", headers: new Dictionary<string, string> { ["Link"] = string.Join(", ", links) });
    }

    private static string PullJson(int number)
    {
        var isMerged = number % 7 == 0;
        var user = number % 11 == 0
            ? "null" : """{"id": 1, "login": "octo", "avatar_url": "https://avatars.example/u/1"}""";
        var state = isMerged ? "closed" : "open";
        var draft = number % 3 == 0 ? "true" : "false";
        var body = number % 5 == 0 ? "null" : "\"Line 1\\r\\nLine 2\"";
        var merged = isMerged ? "\"2026-11-03T10:00:00Z\"" : "null";
        return $$"""
            {"id": {{9_000_000_000 + number}}, "number": {{number}}, "title": "PR {{number}}: \"Xin chào\" 👋 \u00e9",
             "state": "{{state}}", "draft": {{draft}},
             "html_url": "https://github.com/octo/hello/pull/{{number}}", "locked": false,
             "user": {{user}},
             "head": {"label": "octo:feature", "ref": "feature/{{number}}", "sha": "aaaa"},
             "base": {"ref": "main", "sha": "bbbb", "repo": {"id": 5} },
             "body": {{body}}, "body_html": "<p>Hi</p>",
             "created_at": "2026-11-01T10:00:00Z", "updated_at": "2026-11-02T10:00:00Z",
             "merged_at": {{merged}},
             "labels": [{"name": "bug", "color": "ff0000", "description": null}],
             "assignees": [{"id": 2, "login": "hubot"}], "requested_reviewers": []}
            """;
    }

    private static async Task<IReadOnlyList<HostedPullRequest>> NativePullsAsync(HttpClient client)
    {
        var repo = new HostedRepository("github.com", ["octo", "hello"]);
        return await new GitHubClient("github.com", Token, client)
            .PullRequestsAsync(repo, HostedListState.Open).ConfigureAwait(false);
    }

    private sealed record PullsDone([property: JsonPropertyName("pulls")] IReadOnlyList<HostedPullRequest> Pulls);

    private static async Task<IReadOnlyList<HostedPullRequest>> CorePullsAsync(CoreHost host)
    {
        var done = await Core.RunAsync(
            new CoreRequest { GithubPulls = new Pulls("octo", "hello", "open") }.Message(), host).ConfigureAwait(false);
        return JsonSerializer.Deserialize<PullsDone>(done.Json.Span, ModelOptions)!.Pulls;
    }

    private static string Prove(IReadOnlyList<HostedPullRequest> pulls)
    {
        var proof = new Proof();
        foreach (var pull in pulls)
            proof.Add(JsonSerializer.Serialize(pull, ModelOptions));
        return proof.Hex();
    }

    // The AI stream

    private static readonly JsonNode ExpectedChat = JsonNode.Parse(
        """
        {"model": "m-1", "stream": true,
         "messages": [{"role": "system", "content": "Be brief."}, {"role": "user", "content": "Why?"}]}
        """)!;

    /// <summary>Text after text, each event cut inside a character, for as long as the client listens.</summary>
    private static StubReply ServeChat(StubRequest request)
    {
        if (request.Url != "https://api.openai.com/v1/chat/completions" || request.Method != "POST"
            || request.Header("Content-Type") != "application/json" || request.Header("Accept") != "text/event-stream"
            || request.Header("Authorization") != $"Bearer {Token}" || request.Body is null
            || !JsonNode.DeepEquals(JsonNode.Parse(request.Body), ExpectedChat))
        {
            return StubReply.Json("""{"error":{"message":"unexpected request"}}""", 400);
        }

        return new StubReply
        {
            Headers = new Dictionary<string, string> { ["Content-Type"] = "text/event-stream" },
            Endless = piece =>
            {
                var text = $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{piece / 2} chào 👋 \"}}}}]}}\n\n";
                var bytes = Encoding.UTF8.GetBytes(text);
                // The first half ends after two of the four bytes of the hand.
                var cut = Array.LastIndexOf(bytes, (byte)0xF0) + 2;
                return piece % 2 == 0 ? bytes[..cut] : bytes[cut..];
            },
        };
    }

    private static IAsyncEnumerable<string> CoreTexts(CoreHost host, CancellationToken ct) => Core.StreamAsync<string>(
        new CoreRequest { AiStream = new Chat("m-1", "Be brief.", "Why?") }.Message(),
        (item, writer) =>
        {
            if (item.Decode(CoreJson.Default.TextItem).Text is { } text)
                writer.TryWrite(text);
        },
        host: host, ct: ct);

    private static async Task<Metrics> CancelStreamAsync(Side side, StubHandler stub, CoreHost host)
    {
        using var cancel = new CancellationTokenSource();
        var texts = side == Side.Rust
            ? CoreTexts(host, cancel.Token)
            : new AIChatClient(AIProvider.OpenAI, Token, client: stub.Client).Stream(
                new AIChatRequest("m-1", "Be brief.", [new AIChatMessage(AIChatRole.User, "Why?")]), cancel.Token);
        var cancelled = Volatile.Read(ref Ledger.CancelledOps);
        var received = new List<string>();
        int Received()
        {
            lock (received)
                return received.Count;
        }

        var reader = Task.Run(async () =>
        {
            await foreach (var text in texts.ConfigureAwait(false))
            {
                lock (received)
                    received.Add(text);
            }
        });
        await Measure.WaitAsync(30, () => Received() >= 5 || reader.IsCompleted).ConfigureAwait(false);
        cancel.Cancel();
        var isNative = false;
        try
        {
            await reader.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            isNative = true;
        }

        string[] atError;
        lock (received)
            atError = [.. received];
        var start = Stopwatch.GetTimestamp();
        var hasStopped = await Measure.WaitAsync(5, () => stub.Stopped == 1 && stub.Running == 0).ConfigureAwait(false);
        var stopMs = Measure.MsSince(start);
        if (side == Side.Rust)
        {
            // The core must have ended the op with its own "cancelled", not only the C# stream.
            isNative = isNative && await Measure.WaitAsync(
                5, () => Volatile.Read(ref Ledger.CancelledOps) == cancelled + 1).ConfigureAwait(false);
        }

        // Nothing more, neither from the server nor to the caller.
        var pieces = stub.Pieces;
        await Task.Delay(200).ConfigureAwait(false);
        hasStopped = hasStopped && stub.Pieces == pieces && Received() == atError.Length;
        if (atError.Length < 5)
            throw new HarnessException($"only {atError.Length} texts came");
        var proof = new Proof();
        foreach (var text in atError.Take(5))
            proof.Add(text);
        return new Metrics
        {
            ["result_hash"] = proof.Hex(), ["native_cancel"] = isNative, ["stream_stopped"] = hasStopped,
            ["stop_ms"] = stopMs, ["texts"] = atError.Length,
        };
    }
}
