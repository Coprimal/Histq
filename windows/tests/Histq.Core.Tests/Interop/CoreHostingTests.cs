// The app as the host of the core's ops on code hosts: one request without its redirects, the token, the wait, and what
// it does with a request or an error that it does not know. What the core makes of the answers is tested in Rust. The
// Swift side is CoreHostingTests.swift.
using System.Text;

namespace Histq.Core.Tests;

public sealed class CoreHostingTests
{
    private const string Token = "a-made-up-token";

    private static readonly DeviceFlow.DeviceCode Code = new("dev", "U", "https://code.example", 900, 5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The request as the core sends it.</summary>
    private static CoreRequest Asked(string json) => CoreMessage.Decode<CoreRequest>(Encoding.UTF8.GetBytes(json));

    private static string Text(CoreMessage message) => Encoding.UTF8.GetString(message.Json);

    // A request goes out with its secrets, and a redirect is only reported, as an absolute URL.
    [Theory]
    [InlineData("https://code.example/oauth/next", "https://code.example/oauth/next")]
    [InlineData("next?a=b", "https://code.example/oauth/next?a=b")]
    [InlineData("//evil.example/x", "https://evil.example/x")]
    public async Task ARequestGoesOutWithItsSecretsAndARedirectIsOnlyReported(string location, string redirect)
    {
        using var stub = new StubHandler(_ => StubReply.Redirect(location, 307));
        var hosting = new CoreHosting(stub.Client);
        var authorization = $"Bearer {Token}";
        var asked = Asked(
            $$$"""
            {"http":{"load":1,"method":"POST","url":"https://code.example/oauth/token","origin":"https://code.example",
             "headers":[["Accept","text/plain"],["Content-Type","text/x-test"]],
             "authorization":[0,{{{authorization.Length}}}],"body":[{{{authorization.Length}}},3]}}
            """);
        var (isAnswer, answer) = await hosting.AnswerAsync(asked, Encoding.UTF8.GetBytes(authorization + "a=b"), Ct);

        Assert.True(isAnswer);
        var sent = Assert.Single(stub.Requests);
        Assert.Equal("POST", sent.Method);
        Assert.Equal("text/plain", sent.Header("Accept"));
        Assert.Equal("text/x-test", sent.Header("Content-Type"));
        var isAuthorized = sent.Header("Authorization") == authorization;
        Assert.True(isAuthorized);
        Assert.Equal("a=b", sent.BodyText);
        var reply = answer.Decode<Reply>();
        Assert.Equal(307, reply.Status);
        Assert.Equal(redirect, reply.Redirect);
        Assert.Contains(reply.Headers, header => header is ["Location", var value] && value == location);
    }

    private sealed record Reply(int Status, string[][] Headers, string? Redirect = null);

    // A URL that is not on the origin the core named, or not https, is not asked.
    [Theory]
    [InlineData("https://evil.example/", "https://code.example")]
    [InlineData("https://code.example:8443/", "https://code.example")]
    [InlineData("http://code.example/", "https://code.example")]
    [InlineData("http://code.example/", "http://code.example")]
    public async Task AUrlOnAnotherOriginIsNotAsked(string url, string origin)
    {
        using var stub = new StubHandler(_ => StubReply.Json("{}"));
        var hosting = new CoreHosting(stub.Client);
        var asked = Asked(
            $$$"""{"http":{"load":1,"method":"GET","url":"{{{url}}}","origin":"{{{origin}}}","headers":[]}}""");
        var (isAnswer, answer) = await hosting.AnswerAsync(asked, [], Ct);
        Assert.False(isAnswer);
        Assert.Contains("\"host_error\"", Text(answer), StringComparison.Ordinal);
        Assert.Empty(stub.Requests);
    }

    // A sign-in follows a redirect that the core allows, with its form.
    [Fact]
    public async Task ASignInFollowsARedirectThatTheCoreAllows()
    {
        using var stub = new StubHandler(request => request.Path == "/gitlab/oauth/token"
            ? StubReply.Redirect("token2", 307)
            : StubReply.Json($$"""{"access_token": "{{Token}}"}"""));
        var flow = new DeviceFlow("app-id", HostingKind.GitLab, "code.example", "gitlab", client: stub.Client);
        var token = await flow.RefreshAsync("made-up-refresh", Ct);
        var isExpected = token == new DeviceFlow.Token(Token);
        Assert.True(isExpected);
        Assert.Equal(["/gitlab/oauth/token", "/gitlab/oauth/token2"], stub.Requests.Select(request => request.Path));
        Assert.Equal(stub.Requests[0].BodyText, stub.Requests[1].BodyText);
    }

    // An account without a token says so, and the refused token reaches the app.
    [Fact]
    public async Task AnAccountWithoutATokenSaysSo()
    {
        var refused = new List<string?>();
        using var client = new HttpClient();
        var hosting = new CoreHosting(client, token: (rejected, _) =>
        {
            refused.Add(rejected);
            return Task.FromResult(rejected is null ? null : Token);
        });
        var (_, none) = await hosting.AnswerAsync(Asked("""{"token":{"rejected":null}}"""), [], Ct);
        Assert.Equal("""{"token":null}""", Text(none));
        Assert.Empty(none.Bytes);
        var (_, fresh) = await hosting.AnswerAsync(Asked("""{"token":{"rejected":[1,3]}}"""), "-old"u8.ToArray(), Ct);
        Assert.Equal("""{"token":[0,15]}""", Text(fresh));
        Assert.Equal(Encoding.UTF8.GetBytes(Token), fresh.Bytes);
        Assert.Equal([null, "old"], refused);
    }

    // What this host has no answer for is none of its requests: the bridge then answers with no_host.
    [Theory]
    [InlineData("""{"token":{"rejected":null}}""")]
    [InlineData("""{"process_started":{"pid":1}}""")]
    [InlineData("""{"log_layout":{}}""")]
    [InlineData("""{"store_read":{}}""")]
    public void WhatThisHostCannotAnswerIsNotItsOwn(string json)
    {
        using var client = new HttpClient();
        Assert.False(new CoreHosting(client).CanAnswer(Asked(json)));
    }

    /// <summary>Keeps what it is given.</summary>
    private sealed class Store(OAuthRefresher.TokenPair? pair) : IOAuthStore
    {
        public OAuthRefresher.TokenPair? Pair { get; private set; } = pair;

        public Task<OAuthRefresher.TokenPair?> ReadAsync(string key) => Task.FromResult(key == "a" ? Pair : null);

        public Task WriteAsync(OAuthRefresher.TokenPair pair, string key)
        {
            Pair = pair;
            return Task.CompletedTask;
        }
    }

    // A refresher gets the tokens of an account only as bytes, and says what there is not.
    [Fact]
    public async Task ARefresherGetsTheTokensOfAnAccountOnlyAsBytes()
    {
        var pair = new OAuthRefresher.TokenPair("acc", "ref", DateTimeOffset.FromUnixTimeMilliseconds(2250));
        using var client = new HttpClient();
        async Task<string[]> Answer(Store store, string json, string bytes = "")
        {
            var hosting = new CoreHosting(client, accounts: new CoreHosting.Accounts(
                store, (_, token) => Task.FromResult(new DeviceFlow.Token($"new-{token}")),
                () => DateTimeOffset.FromUnixTimeMilliseconds(1500)));
            Assert.True(hosting.CanAnswer(Asked(json)));
            var (isAnswer, answer) = await hosting.AnswerAsync(Asked(json), Encoding.UTF8.GetBytes(bytes), Ct);
            Assert.True(isAnswer);
            return [Text(answer), Encoding.UTF8.GetString(answer.Bytes)];
        }

        const string Read = """{"store_read":{"key":"a"}}""";
        Assert.Equal(["""{"now":1500}""", ""], await Answer(new Store(pair), """{"now":{}}"""));
        Assert.Equal(
            ["""{"pair":{"access_token":[0,3],"refresh_token":[3,3],"expires_at":2250}}""", "accref"],
            await Answer(new Store(pair), Read));
        Assert.Equal(["""{"pair":null}""", ""], await Answer(new Store(null), Read));
        Assert.Equal(
            ["""{"pair":{"access_token":[0,3],"refresh_token":null,"expires_at":null}}""", "acc"],
            await Answer(new Store(new OAuthRefresher.TokenPair("acc")), Read));
        Assert.Equal(
            ["""{"access_token":[0,7],"refresh_token":null,"expires_in":null}""", "new-old"],
            await Answer(new Store(pair), """{"renew":{"key":"a","refresh_token":[1,3]}}""", "-old"));

        var empty = new Store(null);
        const string Write =
            """{"store_write":{"key":"a","pair":{"access_token":[0,3],"refresh_token":[3,3],"expires_at":2250}}}""";
        Assert.Equal(["{}", ""], await Answer(empty, Write, "accref"));
        var isSame = empty.Pair == pair;
        Assert.True(isSame);
    }

    // Every caller of a failed renewal gets the app's own error, also one that says cancelled.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryCallerOfAFailedRenewalGetsTheAppsOwnError(bool isCancel)
    {
        Exception own = isCancel ? new OperationCanceledException() : new FormatException($"quotes {Token}");
        var store = new Store(new OAuthRefresher.TokenPair("acc", "ref", DateTimeOffset.UnixEpoch));
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<DeviceFlow.Token>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresher = new OAuthRefresher(store, (_, _) =>
        {
            asked.TrySetResult();
            return gate.Task;
        });
        var callers = new[] { refresher.TokenAsync("a"), refresher.TokenAsync("a") };
        await asked.Task.WaitAsync(StubHandler.Patience, Ct);
        gate.SetException(own);
        foreach (var caller in callers)
        {
            var error = await Assert.ThrowsAsync<RefresherError>(() => caller.WaitAsync(StubHandler.Patience, Ct));
            Assert.Equal(RefresherErrorKind.RefreshFailed, error.Kind);
            Assert.Same(own, error.InnerException);
        }
    }

    // A renewal by the real sign-in saves its tokens, and no error of it shows one.
    [Theory]
    [InlineData(200)]
    [InlineData(400)]
    [InlineData(503)]
    public async Task ARenewalByTheRealSignInSavesItsTokensAndShowsNone(int status)
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            status == 200
                ? """{"access_token": "fake-access-new", "refresh_token": "fake-refresh-new"}"""
                : """{"error": {"message": "no fake-refresh-old"}}""",
            status));
        var flow = OAuthCodeFlow.BitbucketCloud("app-id", "fake-secret", stub.Client);
        var old = new OAuthRefresher.TokenPair("fake-access-old", "fake-refresh-old", DateTimeOffset.UnixEpoch);
        var store = new Store(old);
        var refresher = new OAuthRefresher(store, (_, token) => flow.RefreshAsync(token));
        if (status == 200)
        {
            var isNew = await refresher.TokenAsync("a") == "fake-access-new";
            var isSaved = store.Pair == new OAuthRefresher.TokenPair("fake-access-new", "fake-refresh-new");
            Assert.True(isNew && isSaved);
            return;
        }

        var error = await Assert.ThrowsAsync<RefresherError>(() => refresher.TokenAsync("a"));
        Assert.Equal(status == 400 ? RefresherErrorKind.ReconnectNeeded : RefresherErrorKind.RefreshFailed, error.Kind);
        var shows = error.ToString().Contains("fake-refresh", StringComparison.Ordinal);
        Assert.False(shows);
        var isKept = store.Pair == old;
        Assert.True(isKept);
    }

    // Without a handle there are no shared loads, and the core is told so.
    [Fact]
    public void AHostWithoutAHandleStartsNoSharedLoad()
    {
        using var client = new HttpClient();
        var load = Asked("""{"start_load":{"load":1}}""").StartLoad!;
        var refusal = new CoreHosting(client).Start(load);
        Assert.NotNull(refusal);
        Assert.Equal("""{"kind":"no_host","fields":{}}""", Text(refusal));
    }

    // A client that is closed while its ops run, or before: each ends with the same error, and none waits for ever.
    [Fact]
    public async Task AClosedClientGivesEveryCallerTheSameError()
    {
        var store = new Store(new OAuthRefresher.TokenPair("acc", "ref", DateTimeOffset.UnixEpoch));
        using var client = new HttpClient();
        var handle = NativeCore.Call(
            CoreMessage.Request("hosting.refresher.new", new { }),
            view => new CoreHandle(view.Decode<HandleReply>().Handle));
        var hosting = new CoreHosting(client, handle: handle, accounts: new CoreHosting.Accounts(
            store, (_, _) => throw new InvalidOperationException(), () => DateTimeOffset.UtcNow));
        Task<CoreMessage> Ask(ulong id) => hosting.RunAsync(
            CoreMessage.Request(
                "hosting.refresher.token",
                new Dictionary<string, object?> { ["handle"] = id, ["key"] = "a", ["rejected"] = null }),
            Ct);

        // As an op that runs: it has the handle open, so the core keeps the client.
        using (var open = CoreHosting.Open(handle))
        {
            handle.Dispose();
            foreach (var caller in new[] { Ask(open.Id), Ask(open.Id) })
                AssertIsClosed(await Assert.ThrowsAsync<HostingError>(() => caller.WaitAsync(StubHandler.Patience, Ct)));
        }

        AssertIsClosed(Assert.Throws<HostingError>(() => CoreHosting.Open(handle)));
    }

    private sealed record HandleReply(ulong Handle);

    private static void AssertIsClosed(HostingError error)
    {
        Assert.Equal(HostingErrorKind.Transport, error.Kind);
        Assert.Equal("the client is closed", error.Text);
    }

    // Others wait for a load that runs alone: an error while the app looks at one of its requests does not end it.
    [Fact]
    public async Task AnErrorWhileALoadIsReportedDoesNotEndIt()
    {
        using var stub = new StubHandler(_ => StubReply.Json("""{"error": "authorization_pending"}"""));
        var hosting = new CoreHosting(stub.Client, (_, _) => Task.CompletedTask);
        // Long enough for two polls. An item comes after each.
        var request = CoreMessage.Request(
            "hosting.device.wait",
            new
            {
                flow = new { kind = "github", host = "code.example", base_path = Array.Empty<string>(), client_id = "app-id" },
                device_code = new[] { 0, 3 }, expires_in = 10, interval = 5,
            },
            "dev"u8.ToArray());
        var items = 0;
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(CoreView item)
        {
            items++;
            throw new FormatException();
        }

        Assert.Null(NativeCore.StartAlone(request, Observe, hosting, ended.SetResult));
        await ended.Task.WaitAsync(StubHandler.Patience, Ct);
        Assert.Equal(2, items);
        Assert.Equal(2, stub.Requests.Count);
    }

    // An error of the app comes out as it was, and tells the core only what it may know.
    [Fact]
    public async Task AnErrorOfTheAppComesOutAsItWas()
    {
        using var stub = new StubHandler(_ => StubReply.Json("{}"));
        var quoting = new FormatException($"quotes {Token}");
        Task Sleep(TimeSpan delay, CancellationToken ct) => throw quoting;
        var flow = new DeviceFlow("app-id", client: stub.Client, sleep: Sleep);
        Assert.Same(quoting, await Assert.ThrowsAsync<FormatException>(() => flow.WaitForTokenAsync(Code, Ct)));
        Assert.Empty(stub.Requests);

        var (isAnswer, answer) = await new CoreHosting(stub.Client, Sleep)
            .AnswerAsync(Asked("""{"wait":{"milliseconds":5}}"""), [], Ct);
        Assert.False(isAnswer);
        Assert.Contains("\"class\":\"other\"", Text(answer), StringComparison.Ordinal);
        Assert.Contains(nameof(FormatException), Text(answer), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, Text(answer), StringComparison.Ordinal);
    }

    // A cancel ends the wait of a sign-in, and no more is asked.
    [Fact]
    public async Task ACancelEndsTheWaitOfASignIn()
    {
        using var stub = new StubHandler(_ => StubReply.Json("""{"error": "authorization_pending"}"""));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiting = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flow = new DeviceFlow("app-id", client: stub.Client, sleep: (delay, ct) =>
        {
            waiting.SetResult(delay);
            ct.Register(stopped.SetResult);
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });
        var token = flow.WaitForTokenAsync(Code, cancel.Token);
        Assert.Equal(TimeSpan.FromSeconds(5), await waiting.Task.WaitAsync(StubHandler.Patience, Ct));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => token);
        // What the app does for the sign-in ends too.
        await stopped.Task.WaitAsync(StubHandler.Patience, Ct);
        Assert.Empty(stub.Requests);
    }
}
