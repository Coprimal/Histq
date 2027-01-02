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
