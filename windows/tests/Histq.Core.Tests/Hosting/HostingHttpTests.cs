// Ported from GitHubClientTests.swift at 76522de (the redirect, typed-error and device-flow redirect rows).
// HostingHttp.LoadAsync and its status mapping, served by StubHandler (no network). They guard the token: it travels
// only in the Authorization header and only to the request's own origin (a redirect anywhere else is not followed: its
// 3xx comes back and no request reaches the other host), and no error text shows it. The Mac rows run over HostingHttp
// until the clients come in phase 4. Windows rows: the redirect methods, the hop cap, transport failures, the GitLab,
// Bitbucket and OAuth error bodies (checked against HostingHTTP.swift at 76522de, otherMessage), Decode<T>, and the
// clone URL host check (IsHttpsUrlOnHost).
namespace Histq.Core.Tests;

public sealed class HostingHttpTests
{
    /// <summary>A made-up token; the tests look for it where it must never be.</summary>
    private const string Token = "ghp_HistqFakeToken0123456789";

    private static readonly Uri Origin = new("https://api.github.com/");

    private static HttpRequestMessage Request(string url, HttpMethod? method = null, string? body = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Token}");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github.full+json");
        if (body is not null)
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        return request;
    }

    private static Task<HostingResponse> Load(StubHandler stub, HttpRequestMessage request, string? prefix = null) =>
        HostingHttp.LoadAsync(request, stub.Client, prefix, cancellationToken: TestContext.Current.CancellationToken);

    private static string Text(HostingResponse answer) => System.Text.Encoding.UTF8.GetString(answer.Body);

    // Sending

    [Fact]
    public async Task SendsTheRequestWithItsHeadersAndBodyAndCanSendItAgain()
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            """{"id": 1}""", 201, new Dictionary<string, string> { ["X-Total-Pages"] = "3" }));
        using var request = Request("https://api.github.com/repos/octo/hello/issues", HttpMethod.Post, """{"title": "Hi"}""");

        var answer = await Load(stub, request);
        _ = await Load(stub, request);

        Assert.Equal(201, answer.StatusCode);
        Assert.Equal("""{"id": 1}""", Text(answer));
        Assert.Equal("3", answer.Header("x-total-pages"));
        Assert.Equal(new Uri("https://api.github.com/repos/octo/hello/issues"), answer.Url);
        Assert.Equal(2, stub.Requests.Count);
        Assert.All(stub.Requests, sent =>
        {
            Assert.Equal("POST", sent.Method);
            Assert.Equal("""{"title": "Hi"}""", sent.BodyText);
            Assert.Equal($"Bearer {Token}", sent.Header("Authorization"));
            Assert.StartsWith("application/json", sent.Header("Content-Type"), StringComparison.Ordinal);
        });
    }

    // The redirect guard

    public static TheoryData<string, bool> Redirects => new()
    {
        { "https://api.github.com/moved", true },
        { "/moved", true },
        { "https://evil.example/user", false },
        { "http://api.github.com/moved", false },
        { "https://api.github.com:8443/moved", false },
        { "https://api.github.com.evil.example/moved", false },
        { "//evil.example/moved", false },
    };

    [Theory]
    [MemberData(nameof(Redirects))]
    public async Task ARedirectToAnotherOriginIsNotFollowedOneOnTheOriginIs(string target, bool isFollowed)
    {
        using var stub = new StubHandler(request => request.Path == "/user"
            ? StubReply.Redirect(target)
            : StubReply.Json("""{"id": 9, "login": "moved"}"""));
        using var request = Request("https://api.github.com/user");

        var answer = await Load(stub, request);

        if (isFollowed)
        {
            // Positive control: the stub redirects, and the followed hop keeps the token on the origin.
            Assert.Equal(200, answer.StatusCode);
            Assert.Contains("moved", Text(answer), StringComparison.Ordinal);
            Assert.Equal(2, stub.Requests.Count);
            Assert.Equal($"Bearer {Token}", stub.Requests[^1].Header("Authorization"));
            Assert.Equal(new Uri("https://api.github.com/moved"), answer.Url);
        }
        else
        {
            Assert.Equal(302, answer.StatusCode);
            Assert.Equal(target, answer.Header("Location"));
            var only = Assert.Single(stub.Requests);
            Assert.Equal("/user", only.Path);
            // No request, with or without the token, reached the other origin.
            Assert.All(stub.Requests, sent => Assert.True(HostingHttp.IsSameOrigin(sent.Url, Origin)));
            Assert.IsType<HostingError>(HostingHttp.Error(answer));
        }
    }

    public static TheoryData<string, bool> EnterpriseRedirects => new()
    {
        { "https://ghe.example.com/api/v3/moved", true },
        { "https://ghe.example.com/api/graphql", true },
        { "https://ghe.example.com/login", false },
        { "https://ghe.example.com/api/v3/../../login", false },
        { "https://ghe.example.com/api/v3/..%2F..%2Flogin", false },
        { "https://ghe.example.com/apievil/moved", false },
        { "https://ghe.example.com/API/v3/moved", false },
    };

    [Theory]
    [MemberData(nameof(EnterpriseRedirects))]
    public async Task OnEnterpriseASameHostRedirectIsFollowedWithTheTokenOnlyUnderApi(string target, bool isFollowed)
    {
        using var stub = new StubHandler(request => request.Path == "/api/v3/user"
            ? StubReply.Redirect(target)
            : StubReply.Json("""{"id": 9, "login": "moved"}"""));
        using var request = Request("https://ghe.example.com/api/v3/user");

        var answer = await Load(stub, request, "/api");

        if (isFollowed)
        {
            Assert.Equal(200, answer.StatusCode);
            Assert.Equal(2, stub.Requests.Count);
            Assert.Equal($"Bearer {Token}", stub.Requests[^1].Header("Authorization"));
        }
        else
        {
            Assert.Equal(302, answer.StatusCode);
            Assert.Equal(["/api/v3/user"], stub.Requests.Select(sent => sent.Path)); // nothing reaches the target
        }
    }

    [Fact]
    public async Task ATokenPostIsNeverRedirectedOffItsBasePath()
    {
        // GitLab's device flow under a relative root.
        using var stub = new StubHandler(request => request.Path == "/gitlab/oauth/token"
            ? StubReply.Redirect("https://gitlab.example.com/other/oauth/token", 307)
            : StubReply.Json("""{"access_token": "glpat-HistqFakeToken0123456789"}"""));
        using var request = Request("https://gitlab.example.com/gitlab/oauth/token", HttpMethod.Post, "device_code=x");

        var answer = await Load(stub, request, "/gitlab");

        Assert.Equal(307, answer.StatusCode);
        Assert.Equal(["/gitlab/oauth/token"], stub.Requests.Select(sent => sent.Path));
    }

    public static TheoryData<int, string, string, bool> RedirectMethods => new()
    {
        { 307, "POST", "POST", true },
        { 308, "PATCH", "PATCH", true },
        { 302, "PUT", "PUT", true },
        { 301, "POST", "GET", false },
        { 302, "POST", "GET", false },
        { 303, "POST", "GET", false },
        { 303, "PUT", "GET", false },
        { 303, "GET", "GET", false },
    };

    [Theory]
    [MemberData(nameof(RedirectMethods))]
    public async Task AFollowedRedirectKeepsOrDropsTheMethodAndBodyAsBrowsersDo(
        int status, string method, string expectedMethod, bool keepsBody)
    {
        using var stub = new StubHandler(request => request.Path == "/a"
            ? StubReply.Redirect("/b", status)
            : StubReply.Json("{}"));
        using var request = Request(
            "https://api.github.com/a", new HttpMethod(method), method == "GET" ? null : """{"x": 1}""");

        var answer = await Load(stub, request);

        Assert.Equal(200, answer.StatusCode);
        var second = stub.Requests[^1];
        Assert.Equal("/b", second.Path);
        Assert.Equal(expectedMethod, second.Method);
        Assert.Equal(keepsBody ? """{"x": 1}""" : null, second.BodyText);
        Assert.Equal($"Bearer {Token}", second.Header("Authorization"));
    }

    [Fact]
    public async Task ARedirectLoopStopsAfterTenHops()
    {
        using var stub = new StubHandler(_ => StubReply.Redirect("/loop"));
        using var request = Request("https://api.github.com/loop");

        var error = await Assert.ThrowsAsync<HostingError>(() => Load(stub, request));

        Assert.Equal(HostingError.Transport("too many redirects"), error);
        Assert.Equal(HostingHttp.MaxRedirects + 1, stub.Requests.Count);
    }

    [Fact]
    public async Task ARedirectWithoutALocationComesBackAsIs()
    {
        using var stub = new StubHandler(_ => new StubReply { Status = 302 });
        using var request = Request("https://api.github.com/user");

        var answer = await Load(stub, request);

        Assert.Equal(302, answer.StatusCode);
        Assert.Single(stub.Requests);
    }

    // Transport failures and cancellation

    public static TheoryData<string, string> Failures => new()
    {
        { "http", "HTTP error Unknown" },
        { "io", "HTTP error IO" },
        { "timeout", "timed out" },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task ATransportFailureIsAShortCodeNeverTheUrlOrTheToken(string failure, string expected)
    {
        var leak = $"https://x-access-token:{Token}@api.github.com/user failed with Bearer {Token}";
        Exception error = failure switch
        {
            "http" => new HttpRequestException(leak),
            "io" => new IOException(leak),
            _ => new TaskCanceledException(leak),
        };
        using var stub = new StubHandler(_ => StubReply.Failure(error));
        using var request = Request("https://api.github.com/user");

        var thrown = await Assert.ThrowsAsync<HostingError>(() => Load(stub, request));

        Assert.Equal(HostingError.Transport(expected), thrown);
        foreach (var text in new[] { thrown.Message, thrown.Text, thrown.ToString(), thrown.Description("GitLab", "merge request") })
        {
            Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
            Assert.DoesNotContain("api.github.com", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheCallersCancellationIsThrownAsIs()
    {
        using var stub = new StubHandler(_ => StubReply.Json("{}"), hold: true);
        using var request = Request("https://api.github.com/user");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var loading = HostingHttp.LoadAsync(request, stub.Client, cancellationToken: cancel.Token);
        await stub.WaitForHeldAsync(1);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading); // not a HostingError
        Assert.Empty(stub.Held);
    }

    // Typed errors

    public static TheoryData<int, string, string, HostingErrorKind, string?, long?> Errors => new()
    {
        { 401, "", """{"message": "Bad credentials"}""", HostingErrorKind.Unauthorized, null, null },
        {
            403, "X-RateLimit-Remaining: 0|X-RateLimit-Reset: 1800000000", """{"message": "API rate limit exceeded"}""",
            HostingErrorKind.RateLimited, null, 1_800_000_000
        },
        { 403, "X-RateLimit-Remaining: 0", "{}", HostingErrorKind.RateLimited, null, null },
        { 429, "Retry-After: 60", "{}", HostingErrorKind.SecondaryRateLimited, null, 60 },
        { 403, "X-RateLimit-Remaining: 4000|Retry-After: 120", "{}", HostingErrorKind.SecondaryRateLimited, null, 120 },
        { 429, "", "{}", HostingErrorKind.SecondaryRateLimited, null, null },
        { 429, "Retry-After: Wed, 21 Oct 2026 07:28:00 GMT", "{}", HostingErrorKind.SecondaryRateLimited, null, null },
        {
            403, "X-RateLimit-Remaining: 4000", """{"message": "You have exceeded a secondary rate limit."}""",
            HostingErrorKind.SecondaryRateLimited, null, null
        },
        {
            403, "X-RateLimit-Remaining: 4000", """{"message": "Resource not accessible by integration"}""",
            HostingErrorKind.Forbidden, "Resource not accessible by integration", null
        },
        { 404, "", """{"message": "Not Found"}""", HostingErrorKind.NotFound, null, null },
        { 422, "", """{"message": "Validation Failed"}""", HostingErrorKind.ValidationFailed, "Validation Failed", null },
        { 500, "", """{"message": "boom"}""", HostingErrorKind.Http, "boom", 500 },
        { 502, "", "<html>Bad gateway</html>", HostingErrorKind.Http, "", 502 },
        // GitLab, Bitbucket Cloud and Data Center, OAuth bodies.
        {
            422, "", """{"message": {"title": ["is too long", "is bad"], "base": ["x"], "n": 1}}""",
            HostingErrorKind.ValidationFailed, "base: x; title: is too long, is bad", null
        },
        { 422, "", """{"message": ["a", 1, "b"]}""", HostingErrorKind.ValidationFailed, "a, b", null },
        { 400, "", """{"error": {"message": "Bad branch"}}""", HostingErrorKind.Http, "Bad branch", 400 },
        { 400, "", """{"error": "invalid_grant", "error_description": "Expired"}""", HostingErrorKind.Http, "Expired", 400 },
        { 400, "", """{"error": "invalid_grant"}""", HostingErrorKind.Http, "invalid_grant", 400 },
        { 409, "", """{"errors": [{"message": "Out of date"}, {"message": "Other"}]}""", HostingErrorKind.Http, "Out of date", 409 },
    };

    private static HostingError Expected(HostingErrorKind kind, string? text, long? number) => kind switch
    {
        HostingErrorKind.Unauthorized => HostingError.Unauthorized(),
        HostingErrorKind.RateLimited => HostingError.RateLimited(
            number is { } seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null),
        HostingErrorKind.SecondaryRateLimited => HostingError.SecondaryRateLimited((int?)number),
        HostingErrorKind.Forbidden => HostingError.Forbidden(text!),
        HostingErrorKind.NotFound => HostingError.NotFound(),
        HostingErrorKind.ValidationFailed => HostingError.ValidationFailed(text!),
        HostingErrorKind.Http => HostingError.Http((int)number!, text!),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static Dictionary<string, string> Headers(string headers) =>
        headers.Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Select(header => header.Split(": ", 2))
            .ToDictionary(pair => pair[0], pair => pair[1]);

    [Theory]
    [MemberData(nameof(Errors))]
    public async Task HttpFailuresBecomeTypedErrorsAndAreNeverRetried(
        int status, string headers, string body, HostingErrorKind kind, string? text, long? number)
    {
        using var stub = new StubHandler(_ => StubReply.Json(body, status, Headers(headers)));
        using var request = Request("https://api.github.com/user");

        var answer = await Load(stub, request);
        var error = HostingHttp.Error(answer);

        Assert.Equal(Expected(kind, text, number), error);
        Assert.Single(stub.Requests); // Retry-After is told to the caller, never slept on here
    }

    [Fact]
    public void AHostMessageIsCutTo500TextElements()
    {
        var long600 = new string('a', 600);
        var error = HostingHttp.Error(new HostingResponse(
            Origin, 500, System.Text.Encoding.UTF8.GetBytes($$"""{"message": "{{long600}}"}"""),
            new Dictionary<string, string>()));
        Assert.Equal(500, error.Text!.Length);
    }

    // The token never shows in an error

    public static TheoryData<int, string> LeakyBodies => new()
    {
        { 403, $$"""{"message": "token {{Token}} lacks the repo scope"}""" },
        { 422, $$"""{"message": "Authorization: Bearer {{Token}}"}""" },
        { 500, $$"""{"message": "sent Bearer histq-fake-token-0123456789 to the backend"}""" },
        { 500, $$"""{"message": "x-access-token:{{Token}}@github.com"}""" },
        { 422, """{"message": {"token": ["glpat-HistqFakeToken0123456789 is revoked"]}}""" },
        { 400, """{"error": "invalid_grant", "error_description": "refresh_token=histq-fake-refresh-0123456789 expired"}""" },
        { 400, """{"error": {"message": "client_secret=histq-fake-secret-0123456789&code=1"}}""" },
        { 409, $$"""{"errors": [{"message": "github_pat_HistqFakeToken0123456789_abcdef is not allowed"}]}""" },
        { 401, $$"""{"message": "Bad credentials {{Token}}"}""" },
        { 502, $"<html>{Token}</html>" },
    };

    private static readonly string[] Secrets =
    [
        Token, "HistqFakeToken0123456789", "histq-fake-token-0123456789", "histq-fake-refresh-0123456789",
        "histq-fake-secret-0123456789",
    ];

    [Theory]
    [MemberData(nameof(LeakyBodies))]
    public async Task AnErrorTextNeverShowsTheToken(int status, string body)
    {
        using var stub = new StubHandler(_ => StubReply.Json(body, status));
        using var request = Request("https://api.github.com/user");

        var error = HostingHttp.Error(await Load(stub, request));

        foreach (var text in new[]
        {
            error.Message, error.Text ?? "", error.ToString(), error.Description(), error.Description("GitLab", "merge request"),
        })
        {
            foreach (var secret in Secrets)
                Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void EveryErrorFactoryRedactsItsText()
    {
        var leak = $"Authorization: Bearer {Token}";
        HostingError[] errors =
        [
            HostingError.InvalidHost(leak), HostingError.WrongHost(leak), HostingError.Forbidden(leak),
            HostingError.ValidationFailed(leak), HostingError.GraphQL(leak), HostingError.Http(500, leak),
            HostingError.InvalidResponse(leak), HostingError.Transport(leak),
        ];
        Assert.All(errors, error =>
        {
            Assert.DoesNotContain(Token, error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, error.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, error.ToString(), StringComparison.Ordinal);
        });
    }

    // Decode<T>

    [Fact]
    public void DecodeReadsAModel()
    {
        var user = HostingHttp.Decode<HostedUser>("""{"id": 9, "login": "octo", "extra": [1]}"""u8.ToArray());
        Assert.Equal(new HostedUser(9, "octo"), user);
    }

    public static TheoryData<string> BadUsers => new()
    {
        """{"id": 9}""",
        """{"id": 9, "login": null}""",
        """{"id": "9", "login": "octo"}""",
        """{"id": 9, "login": 7}""",
        "null",
        "[]",
        "not json",
        "",
        $$"""{"id": 9, "login": "octo", "token": "{{Token}}",""",
    };

    [Theory]
    [MemberData(nameof(BadUsers))]
    public void DecodeFailsAsInvalidResponseNeverQuotingTheBody(string body)
    {
        var error = Assert.Throws<HostingError>(() => HostingHttp.Decode<HostedUser>(System.Text.Encoding.UTF8.GetBytes(body)));
        Assert.Equal(HostingError.InvalidResponse("unexpected JSON for HostedUser"), error);
        Assert.DoesNotContain(Token, error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DecodeNamesAListAsSwiftDoes()
    {
        var error = Assert.Throws<HostingError>(() => HostingHttp.Decode<List<HostedLabel>>("""[{"color": "fff"}]"""u8.ToArray()));
        Assert.Equal(HostingError.InvalidResponse("unexpected JSON for Array<HostedLabel>"), error);
    }
}

/// <summary>The rows that set the process-wide <see cref="HostingHttp.RequestObserver"/>: in the cache collection,
/// which runs alone.</summary>
[Collection(HostingCacheTests.Collection)]
public sealed class HostingHttpObserverTests
{
    private const string Host = "observer.example";

    private static async Task<List<(string Method, Uri Url, long Start, long End, int Status)>> Observe(Func<Task> work)
    {
        var seen = new List<(string, Uri, long, long, int)>();
        HostingHttp.RequestObserver = (method, url, start, end, status) =>
        {
            if (string.Equals(url.Host, Host, StringComparison.Ordinal))
            {
                lock (seen)
                    seen.Add((method, url, start, end, status));
            }
        };
        try
        {
            await work();
        }
        finally
        {
            HostingHttp.RequestObserver = null;
        }

        return seen;
    }

    [Fact]
    public async Task TheObserverSeesEachLoadOnceWithItsFirstUrlAndFinalStatus()
    {
        using var stub = new StubHandler(request => request.Path == "/a" ? StubReply.Redirect("/b") : StubReply.Json("{}"));
        var seen = await Observe(async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{Host}/a");
            await HostingHttp.LoadAsync(request, stub.Client, cancellationToken: TestContext.Current.CancellationToken);
        });

        var (method, url, start, end, status) = Assert.Single(seen);
        Assert.Equal("POST", method);
        Assert.Equal(new Uri($"https://{Host}/a"), url);
        Assert.Equal(200, status);
        Assert.True(end >= start);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task TheObserverSeesStatusZeroWhenNoAnswerCame()
    {
        using var stub = new StubHandler(_ => StubReply.Failure(new HttpRequestException("down")));
        var seen = await Observe(async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{Host}/a");
            await Assert.ThrowsAsync<HostingError>(() =>
                HostingHttp.LoadAsync(request, stub.Client, cancellationToken: TestContext.Current.CancellationToken));
        });

        Assert.Equal(0, Assert.Single(seen).Status);
    }

    [Fact]
    public async Task TheObserverSeesThe304BeforeTheCacheRebuildsIt()
    {
        using var stub = new StubHandler(_ => StubReply.Json("""{"id": 1}"""), etags: true);
        var key = new HostingCacheKey(Guid.NewGuid(), new HostingAccount(HostingKind.GitHub, Host, "octo"));
        var answers = new List<HostingResponse>();
        var seen = await Observe(async () =>
        {
            for (var read = 0; read < 2; read++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{Host}/a");
                answers.Add(await HostingHttp.LoadAsync(
                    request, stub.Client, cacheKey: key, cancellationToken: TestContext.Current.CancellationToken));
            }
        });

        Assert.Equal([200, 304], seen.Select(entry => entry.Status));
        Assert.Equal([200, 200], answers.Select(answer => answer.StatusCode));
        Assert.Equal(answers[0].Body, answers[1].Body);
    }

    // The QA seam: a client, sign-in flow made without a client of its own after HostingHttp.Client was replaced
    // sends through the replacement (the app's stub flags answer in process), and the default comes back after.
    [Fact]
    public async Task AReplacedSharedClientCarriesTheRequestsOfClientsMadeWithoutOne()
    {
        using var stub = new StubHandler(request => request.Path switch
        {
            "/user" => StubReply.Json("""{"id": 1, "login": "octo"}"""),
            "/login/device/code" => StubReply.Json("""
                {"device_code": "dev", "user_code": "U", "verification_uri": "https://github.com/login/device",
                 "expires_in": 900, "interval": 5}
                """),
            _ => null,
        });
        var original = HostingHttp.Client;
        HostingHttp.Client = stub.Client;
        try
        {
            var user = await new GitHubClient("github.com", "fake-token").CurrentUserAsync(TestContext.Current.CancellationToken);
            var code = await new DeviceFlow("Iv1.test").StartAsync(TestContext.Current.CancellationToken);
            Assert.Equal("octo", user.Login);
            Assert.Equal("U", code.UserCode);
        }
        finally
        {
            HostingHttp.Client = original;
        }

        Assert.Same(original, HostingHttp.Client);
        Assert.Equal(["/user", "/login/device/code"], stub.Requests.Select(request => request.Path));
        Assert.Empty(stub.Unmatched);
    }

    // Windows row (no Mac counterpart: the Mac clones the API's clone_url as is): a listed repository's clone URL is
    // cloned only when it is https on the account's own host with no userinfo, as both System.Uri and git read it.
    [Theory]
    [InlineData("https://github.com/octo/hello.git", "github.com", true)]
    [InlineData("https://GitHub.com/octo/hello.git", "github.com", true)]
    [InlineData("https://github.com/octo/hello.git", "GitHub.com", true)]
    [InlineData("https://ghe.histq.invalid:8443/octo/hello.git", "ghe.histq.invalid:8443", true)]
    [InlineData("https://ghe.histq.invalid/octo/hello.git", "ghe.histq.invalid:8443", false)]
    [InlineData("https://ghe.histq.invalid:8443/octo/hello.git", "ghe.histq.invalid", false)]
    [InlineData("http://github.com/octo/hello.git", "github.com", false)]
    [InlineData("HTTPS://github.com/octo/hello.git", "github.com", false)]
    [InlineData("ssh://git@github.com/octo/hello.git", "github.com", false)]
    [InlineData("git@github.com:octo/hello.git", "github.com", false)]
    [InlineData("ext::sh -c touch% /tmp/x", "github.com", false)]
    [InlineData("https://user@github.com/octo/hello.git", "github.com", false)]
    [InlineData("https://user:pass@github.com/octo/hello.git", "github.com", false)]
    [InlineData("https://github.com@evil.histq.invalid/octo/hello.git", "github.com", false)]
    [InlineData("https://github.com.evil.histq.invalid/octo/hello.git", "github.com", false)]
    [InlineData("https://evil.histq.invalid/github.com/hello.git", "github.com", false)]
    [InlineData("https://github.com./octo/hello.git", "github.com", false)]
    [InlineData("https://github.com\\@evil.histq.invalid/octo/hello.git", "github.com", false)]
    [InlineData("https://evil.histq.invalid\\@github.com/octo/hello.git", "github.com", false)]
    [InlineData("https://g\u0456thub.com/octo/hello.git", "github.com", false)]
    [InlineData("https://github.com", "github.com", false)]
    [InlineData(" https://github.com/octo/hello.git", "github.com", false)]
    [InlineData("https://github.com/octo/hello.git\n", "github.com", false)]
    [InlineData("https://github.com/octo hello.git", "github.com", false)]
    [InlineData("-https://github.com/octo/hello.git", "github.com", false)]
    [InlineData("C:\\HistqQA\\data\\hello.git", "github.com", false)]
    [InlineData("file:///C:/HistqQA/hello.git", "github.com", false)]
    [InlineData("https://github.com/octo/hello.git", "github.com/evil", false)]
    [InlineData("https://github.com/octo/hello.git", "", false)]
    public void ACloneUrlIsHttpsOnTheAccountsHostOnly(string url, string host, bool expected) =>
        Assert.Equal(expected, HostingHttp.IsHttpsUrlOnHost(url, host));
}
