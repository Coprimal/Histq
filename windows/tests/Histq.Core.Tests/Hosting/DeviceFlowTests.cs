// Contract tests for the OAuth device flow of GitHub and GitLab, served by StubHandler with inline JSON and an injected
// sleep that records the waits: no test reaches the network or waits. They guard the polls (only the host's token
// endpoint, the interval, 5 s more on slow_down, the end on expired_token, access_denied or expires_in), GitLab's base
// path and 400 answers, a redirect off that base path, the refresh grant and its rejections, and that no request of a
// sign-in flow bypasses the injected handler and the request observer.
//
// Ported from GitHubClientTests.swift at 76522de: the five device flow rows phase 4 deferred (deviceFlowHonoursSlowDown,
// deviceFlowStops, gitLabDeviceFlow, gitLabDeviceFlowFailures, gitLabRefresh). The plan's extra slow_down and expired
// rows are not added: deviceFlowHonoursSlowDown and deviceFlowStops cover them. SignInObserverTests is a Windows row
// (the plan's "no request bypasses the injected handler"), for DeviceFlow and OAuthCodeFlow.
namespace Histq.Core.Tests;

public sealed class DeviceFlowTests
{
    private const string Token = GitHubClientTests.Token;

    private const string DeviceGrant = "grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A sleep that records each wait and returns at once.</summary>
    private sealed class Sleeps
    {
        private readonly List<TimeSpan> _waits = [];

        public IReadOnlyList<TimeSpan> Waits
        {
            get
            {
                lock (_waits)
                    return [.. _waits];
            }
        }

        public Task Sleep(TimeSpan delay, CancellationToken cancellationToken)
        {
            lock (_waits)
                _waits.Add(delay);
            return Task.CompletedTask;
        }
    }

    private static Task NoSleep(TimeSpan delay, CancellationToken cancellationToken) => Task.CompletedTask;

    private static IReadOnlyList<TimeSpan> Seconds(params int[] values) => [.. values.Select(value => TimeSpan.FromSeconds(value))];

    // The device flow waits the interval, polls through authorization_pending and adds 5 s on slow_down; every request
    // goes to the web host's device endpoints, without Authorization (Mac: deviceFlowHonoursSlowDown).
    [Fact]
    public async Task TheDeviceFlowWaitsTheIntervalAndAddsFiveSecondsOnSlowDown()
    {
        var polls = 0;
        using var stub = new StubHandler(request =>
        {
            if (request.Path == "/login/device/code")
            {
                return StubReply.Json("""
                    {"device_code": "dev123", "user_code": "ABCD-1234", "verification_uri": "https://github.com/login/device",
                     "expires_in": 900, "interval": 5}
                    """);
            }

            return Interlocked.Increment(ref polls) switch
            {
                1 => StubReply.Json("""{"error": "authorization_pending"}"""),
                2 => StubReply.Json("""{"error": "slow_down", "error_description": "Too many requests"}"""),
                _ => StubReply.Json($$"""{"access_token": "{{Token}}", "token_type": "bearer", "scope": "repo"}"""),
            };
        });
        var sleeps = new Sleeps();
        var flow = new DeviceFlow("Iv1.test", client: stub.Client, sleep: sleeps.Sleep);

        var code = await flow.StartAsync(Ct);
        Assert.Equal("ABCD-1234", code.UserCode);
        var token = await flow.WaitForTokenAsync(code, Ct);

        var expected = token == new DeviceFlow.Token(Token);
        Assert.True(expected);
        Assert.Equal(Seconds(5, 5, 10), sleeps.Waits);
        var requests = stub.Requests;
        Assert.Equal(
            ["/login/device/code", "/login/oauth/access_token", "/login/oauth/access_token", "/login/oauth/access_token"],
            requests.Select(request => request.Path));
        Assert.All(requests, request =>
        {
            Assert.Equal("github.com", request.Url.Authority);
            Assert.Null(request.Header("Authorization"));
        });
        Assert.Contains("device_code=dev123", requests[^1].BodyText, StringComparison.Ordinal);
        Assert.Contains(DeviceGrant, requests[^1].BodyText, StringComparison.Ordinal);
    }

    public static TheoryData<string, int, DeviceFlowErrorKind> StopCases => new()
    {
        { "expired_token", 900, DeviceFlowErrorKind.Expired },
        { "access_denied", 900, DeviceFlowErrorKind.AccessDenied },
        { "authorization_pending", 12, DeviceFlowErrorKind.Expired },
    };

    // The device flow stops on expired_token, access_denied, and once expires_in has passed (the time slept counts)
    // (Mac: deviceFlowStops).
    [Theory]
    [MemberData(nameof(StopCases))]
    public async Task TheDeviceFlowStopsOnExpiredDeniedOrOnceExpiresInHasPassed(
        string answer, int expiresIn, DeviceFlowErrorKind expected)
    {
        using var stub = new StubHandler(_ => StubReply.Json($$"""{"error": "{{answer}}"}"""));
        var flow = new DeviceFlow("Iv1.test", client: stub.Client, sleep: NoSleep);
        var code = new DeviceFlow.DeviceCode("dev", "U", "https://github.com/login/device", expiresIn, 5);

        var error = await Assert.ThrowsAsync<DeviceFlowError>(() => flow.WaitForTokenAsync(code, Ct));

        Assert.Equal(expected, error.Kind);
        Assert.Equal(expiresIn == 12 ? 3 : 1, stub.Requests.Count);
    }

    // A host's interval, slow_down interval and expires_in are clamped: no wait over MaxPollInterval, no polling past
    // MaxExpiresIn (Windows row: the Mac takes them as sent).
    [Fact]
    public async Task TheHostsIntervalAndExpiresInAreClamped()
    {
        var polls = 0;
        using var stub = new StubHandler(_ => Interlocked.Increment(ref polls) == 1
            ? StubReply.Json("""{"error": "slow_down", "interval": 2000000000}""")
            : StubReply.Json("""{"error": "authorization_pending"}"""));
        var sleeps = new Sleeps();
        var flow = new DeviceFlow("Iv1.test", client: stub.Client, sleep: sleeps.Sleep);
        var code = new DeviceFlow.DeviceCode("dev", "U", "https://github.com/login/device", int.MaxValue, 60 * 86400);

        var error = await Assert.ThrowsAsync<DeviceFlowError>(() => flow.WaitForTokenAsync(code, Ct));

        Assert.Equal(DeviceFlowErrorKind.Expired, error.Kind);
        int count = DeviceFlow.MaxExpiresIn / DeviceFlow.MaxPollInterval;
        Assert.Equal(Enumerable.Repeat(TimeSpan.FromSeconds(DeviceFlow.MaxPollInterval), count), sleeps.Waits);
        Assert.Equal(count, stub.Requests.Count);
    }

    public static TheoryData<string, string?, int?> GitLabTokens => new()
    {
        { """, "refresh_token": "glrt-refresh01", "expires_in": 7200""", "glrt-refresh01", 7200 },
        { "", null, null },
    };

    // GitLab's device flow asks under the base path, polls through 400 answers and reads optional fields; the token's
    // descriptions never show it (Mac: gitLabDeviceFlow).
    [Theory]
    [MemberData(nameof(GitLabTokens))]
    public async Task GitLabsDeviceFlowAsksUnderTheBasePathAndPollsThrough400Answers(
        string extra, string? refreshToken, int? expiresIn)
    {
        var polls = 0;
        using var stub = new StubHandler(request =>
        {
            if (request.Path == "/gitlab/oauth/authorize_device")
            {
                return StubReply.Json("""
                    {"device_code": "dev123", "user_code": "ABCD-1234", "verification_uri": "https://gitlab.example.com/gitlab/oauth/device",
                     "verification_uri_complete": "https://gitlab.example.com/gitlab/oauth/device?user_code=ABCD-1234",
                     "expires_in": 300, "interval": 5}
                    """);
            }

            return Interlocked.Increment(ref polls) switch
            {
                1 => StubReply.Json("""{"error": "authorization_pending", "error_description": "Pending"}""", 400),
                2 => StubReply.Json("""{"error": "slow_down"}""", 400),
                _ => StubReply.Json($$"""{"access_token": "{{Token}}", "token_type": "Bearer"{{extra}}}"""),
            };
        });
        var sleeps = new Sleeps();
        var flow = new DeviceFlow(
            "app-id", HostingKind.GitLab, "GitLab.example.com", "/gitlab/", client: stub.Client, sleep: sleeps.Sleep);

        var code = await flow.StartAsync(Ct);
        var token = await flow.WaitForTokenAsync(code, Ct);

        Assert.Equal("https://gitlab.example.com/gitlab/oauth/device?user_code=ABCD-1234", code.VerificationUriComplete);
        var expected = token == new DeviceFlow.Token(Token, refreshToken, expiresIn);
        Assert.True(expected);
        Assert.DoesNotContain(Token, token.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("glrt-", token.ToString(), StringComparison.Ordinal);
        Assert.Equal(Seconds(5, 5, 10), sleeps.Waits);
        var requests = stub.Requests;
        Assert.Equal(
            ["https://gitlab.example.com/gitlab/oauth/authorize_device", .. Enumerable.Repeat("https://gitlab.example.com/gitlab/oauth/token", 3)],
            requests.Select(request => request.Url.AbsoluteUri));
        Assert.All(requests, request =>
        {
            Assert.Equal("POST", request.Method);
            Assert.Equal("application/json", request.Header("Accept"));
            Assert.Equal("application/x-www-form-urlencoded", request.Header("Content-Type"));
            Assert.Null(request.Header("Authorization"));
        });
        Assert.Equal("client_id=app-id&scope=api%20read_user%20read_repository%20write_repository", requests[0].BodyText);
        Assert.Equal($"client_id=app-id&device_code=dev123&{DeviceGrant}", requests[^1].BodyText);
    }

    // GitLab's device flow fails on a 400 with another error code, a 404 is NotFound, and it never follows a redirect
    // off its base path (Mac: gitLabDeviceFlowFailures).
    [Fact]
    public async Task GitLabsDeviceFlowFailsOnAnother400ErrorAndNeverFollowsARedirectOffItsBasePath()
    {
        var code = new DeviceFlow.DeviceCode("dev", "U", "https://gitlab.example.com/oauth/device", 300, 5);
        using var denied = new StubHandler(_ => StubReply.Json("""{"error": "access_denied"}""", 400));
        var deniedFlow = new DeviceFlow("app-id", HostingKind.GitLab, "gitlab.example.com", client: denied.Client, sleep: NoSleep);
        Assert.Equal(
            DeviceFlowError.AccessDenied(),
            await Assert.ThrowsAsync<DeviceFlowError>(() => deniedFlow.WaitForTokenAsync(code, Ct)));

        using var invalid = new StubHandler(_ => StubReply.Json("""{"error": "invalid_grant"}""", 400));
        var invalidFlow = new DeviceFlow("app-id", HostingKind.GitLab, "gitlab.example.com", client: invalid.Client, sleep: NoSleep);
        Assert.Equal(
            DeviceFlowError.Failed("invalid_grant", null),
            await Assert.ThrowsAsync<DeviceFlowError>(() => invalidFlow.WaitForTokenAsync(code, Ct)));

        using var missing = new StubHandler(_ => StubReply.Json("""{"status": 404, "error": "Not Found"}""", 404));
        var missingFlow = new DeviceFlow("app-id", HostingKind.GitLab, "gitlab.example.com", client: missing.Client, sleep: NoSleep);
        Assert.Equal(HostingError.NotFound(), await Assert.ThrowsAsync<HostingError>(() => missingFlow.StartAsync(Ct)));

        using var redirected = new StubHandler(request => request.Path == "/gitlab/oauth/token"
            ? StubReply.Redirect("https://gitlab.example.com/other/oauth/token", 307)
            : StubReply.Json($$"""{"access_token": "{{Token}}"}"""));
        var flow = new DeviceFlow(
            "app-id", HostingKind.GitLab, "gitlab.example.com", "gitlab", client: redirected.Client, sleep: NoSleep);
        await Assert.ThrowsAsync<HostingError>(() => flow.WaitForTokenAsync(code, Ct));
        Assert.Equal(["/gitlab/oauth/token"], redirected.Requests.Select(request => request.Path));
    }

    // GitLab's refresh posts the refresh grant under the base path, and a 400 or 401 is the rejection the refresher
    // reads (Mac: gitLabRefresh).
    [Fact]
    public async Task GitLabsRefreshPostsTheRefreshGrantAndA400Or401IsARejection()
    {
        using var stub = new StubHandler(request =>
        {
            var body = request.BodyText ?? "";
            if (body.Contains("refresh_token=fake-refresh-dead", StringComparison.Ordinal))
                return StubReply.Json("""{"error": "invalid_grant", "error_description": "The grant is invalid."}""", 400);
            if (body.Contains("refresh_token=fake-refresh-401", StringComparison.Ordinal))
                return StubReply.Json("""{"error": "invalid_client"}""", 401);
            return StubReply.Json($$"""{"access_token": "{{Token}}", "refresh_token": "fake-refresh-next", "expires_in": 7200}""");
        });
        var flow = new DeviceFlow(
            "app-id", HostingKind.GitLab, "GitLab.example.com", "/gitlab/", client: stub.Client, sleep: NoSleep);

        var token = await flow.RefreshAsync("fake-refresh-old", Ct);
        var expected = token == new DeviceFlow.Token(Token, "fake-refresh-next", 7200);
        Assert.True(expected);
        var request = stub.Requests[0];
        Assert.Equal("https://gitlab.example.com/gitlab/oauth/token", request.Url.AbsoluteUri);
        Assert.Equal("POST", request.Method);
        Assert.Null(request.Header("Authorization"));
        Assert.Equal("application/x-www-form-urlencoded", request.Header("Content-Type"));
        var body = request.BodyText == "client_id=app-id&grant_type=refresh_token&refresh_token=fake-refresh-old";
        Assert.True(body);

        Assert.Equal(
            HostingError.Http(400, "The grant is invalid."),
            await Assert.ThrowsAsync<HostingError>(() => flow.RefreshAsync("fake-refresh-dead", Ct)));
        Assert.Equal(
            HostingError.Unauthorized(),
            await Assert.ThrowsAsync<HostingError>(() => flow.RefreshAsync("fake-refresh-401", Ct)));
    }
}

/// <summary>No request of a sign-in flow bypasses the injected handler: each one reaches the stub and the process-wide
/// <see cref="HostingHttp.RequestObserver"/> (so the app's stub flags route it and its request counter sees it). In the
/// cache collection, which runs alone, as it sets the observer.</summary>
[Collection(HostingCacheTests.Collection)]
public sealed class SignInObserverTests
{
    private const string Host = "signin-observer.example";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Every request of DeviceFlow (start, polls, refresh) and OAuthCodeFlow (exchange, refresh) goes through the
    // injected handler and is seen once by the request observer, with the same URL.
    [Fact]
    public async Task NoSignInRequestBypassesTheInjectedHandlerOrTheObserver()
    {
        var polls = 0;
        using var stub = new StubHandler(request => request.Path switch
        {
            "/login/device/code" => StubReply.Json("""
                {"device_code": "dev", "user_code": "U", "verification_uri": "https://signin-observer.example/login/device",
                 "expires_in": 900, "interval": 5}
                """),
            "/login/oauth/access_token" when request.BodyText?.Contains("device_code", StringComparison.Ordinal) == true
                && Interlocked.Increment(ref polls) == 1 => StubReply.Json("""{"error": "authorization_pending"}"""),
            "/login/oauth/access_token" or "/token" => StubReply.Json(
                """{"access_token": "fake-access", "refresh_token": "fake-refresh", "expires_in": 600}"""),
            _ => null,
        });
        var seen = new List<Uri>();
        HostingHttp.RequestObserver = (_, url, _, _, _) =>
        {
            if (string.Equals(url.Host, Host, StringComparison.Ordinal))
            {
                lock (seen)
                    seen.Add(url);
            }
        };
        try
        {
            var device = new DeviceFlow("Iv1.test", host: Host, client: stub.Client, sleep: (_, _) => Task.CompletedTask);
            var code = await device.StartAsync(Ct);
            _ = await device.WaitForTokenAsync(code, Ct);
            _ = await device.RefreshAsync("fake-refresh", Ct);
            var codeFlow = new OAuthCodeFlow(
                new Uri($"https://{Host}/authorize"), new Uri($"https://{Host}/token"), "client",
                new Uri("http://127.0.0.1:50000/callback"), clientSecret: "fake-secret", client: stub.Client);
            _ = await codeFlow.ExchangeAsync("the-code", codeFlow.Start(), Ct);
            _ = await codeFlow.RefreshAsync("fake-refresh", Ct);
        }
        finally
        {
            HostingHttp.RequestObserver = null;
        }

        Assert.Equal(6, stub.Requests.Count);
        Assert.Empty(stub.Unmatched);
        Assert.Equal(stub.Requests.Select(request => request.Url), seen);
    }

    // The code is used up and the refresh token replaced once the host has answered: a cancel after that loses no tokens.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TokensThatCameBeforeACancelAreNotLost(bool isExchange)
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            """{"access_token": "fake-access", "refresh_token": "fake-refresh-2"}"""));
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var flow = new OAuthCodeFlow(
            new Uri($"https://{Host}/authorize"), new Uri($"https://{Host}/token"), "client",
            new Uri("http://127.0.0.1:50000/callback"), clientSecret: "fake-secret", client: stub.Client);
        // Comes after the answer and before the op ends.
        HostingHttp.RequestObserver = (_, url, _, _, _) =>
        {
            if (string.Equals(url.Host, Host, StringComparison.Ordinal))
                cancel.Cancel();
        };
        try
        {
            var token = await (isExchange
                ? flow.ExchangeAsync("fake-code", flow.Start(), cancel.Token)
                : flow.RefreshAsync("fake-refresh", cancel.Token));
            var hasAll = token == new DeviceFlow.Token("fake-access", "fake-refresh-2");
            Assert.True(hasAll && cancel.IsCancellationRequested);
        }
        finally
        {
            HostingHttp.RequestObserver = null;
        }
    }
}
