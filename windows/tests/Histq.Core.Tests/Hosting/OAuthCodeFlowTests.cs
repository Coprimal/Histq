// Security tests of the OAuth authorization code flow, served by StubHandler: no test reaches the network. They guard
// the callback (only this sign-in's `state`, only the redirect path), the token requests (only to the token endpoint,
// the secret only in the Basic header, a redirect elsewhere not followed), the PKCE pair, and that no error or
// description ever holds the client secret, even when the server repeats it.
//
// Ported from OAuthCodeFlowTests.swift at 76522de: every row, with the plan's extras folded into them (a fresh state per
// Start in the authorize URL row, the S256 challenge recomputed in the PKCE row, the secret in neither the body nor the
// URL of the exchange and the refresh). The row that no request bypasses the injected handler is in
// DeviceFlowTests.cs (SignInObserverTests), as it sets the process-wide request observer.
using System.Security.Cryptography;
using System.Text;

namespace Histq.Core.Tests;

public sealed class OAuthCodeFlowTests
{
    /// <summary>Made-up client credentials; the tests look for the secret where it must never be.</summary>
    private const string ClientId = "histq-fake-client-id";

    private const string Secret = "histq-fake-secret-0123456789";

    private const string Tokens = """
        {"access_token": "histq-fake-access", "refresh_token": "histq-fake-refresh-2", "expires_in": 7200,
         "token_type": "bearer", "scope": "account repository"}
        """;

    private static readonly string Basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ClientId}:{Secret}"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OAuthCodeFlow Bitbucket(StubHandler stub) => OAuthCodeFlow.BitbucketCloud(ClientId, Secret, stub.Client);

    /// <summary>The query items of <paramref name="url"/>, percent-decoded (the first of a repeated name).</summary>
    private static Dictionary<string, string> Query(Uri url) =>
        Pairs(url.GetComponents(UriComponents.Query, UriFormat.UriEscaped));

    /// <summary>The form body of <paramref name="request"/>, percent-decoded.</summary>
    private static Dictionary<string, string> Form(StubRequest? request) => Pairs(request?.BodyText ?? "");

    private static Dictionary<string, string> Pairs(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in text.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split('=', 2);
            result.TryAdd(Uri.UnescapeDataString(parts[0]), parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
        }

        return result;
    }

    // The authorize URL is Bitbucket's, with the registered redirect URI and a fresh URL-safe state for each Start,
    // without PKCE (Mac: authorizeURL).
    [Fact]
    public void TheAuthorizeUrlIsBitbucketsWithAFreshUrlSafeStateWithoutPkce()
    {
        using var stub = new StubHandler(_ => StubReply.Json("{}"));
        var flow = Bitbucket(stub);
        var first = flow.Start();
        var second = flow.Start();

        Assert.StartsWith("https://bitbucket.org/site/oauth2/authorize?", first.Url.AbsoluteUri, StringComparison.Ordinal);
        var query = Query(first.Url);
        Assert.Equal(ClientId, query["client_id"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("http://127.0.0.1:47823/callback", query["redirect_uri"]);
        var state = query["state"];
        Assert.Equal(43, state.Length);
        Assert.All(state, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_', $"{c}"));
        Assert.NotEqual(state, Query(second.Url)["state"]);
        Assert.False(query.ContainsKey("code_challenge"));
        Assert.False(query.ContainsKey("code_challenge_method"));
        Assert.False(query.ContainsKey("client_secret"));
        Assert.DoesNotContain(Secret, first.Url.AbsoluteUri, StringComparison.Ordinal);
        Assert.Empty(stub.Requests);
    }

    public static TheoryData<string> RejectedCallbacks => new()
    {
        "/callback?code=abc",
        "/callback?code=abc&state=",
        "/callback?code=abc&state={other}",
        "/callback?code=abc&state={state}x",
        "/callback?code=abc&state={state}&state={other}",
        "/callback?code=abc&state={other}&state={state}",
        "/callback/?code=abc&state={state}",
        "/other?code=abc&state={state}",
        "/callbackx?code=abc&state={state}",
        "//evil.example/callback?code=abc&state={state}",
        "http://127.0.0.1:47823/callback?code=abc&state={state}",
        "/callback?state={state}",
        "/callback?code=&state={state}",
        "/callback?code=a%20b&state={state}",
        "/callback?error=access_denied&state={other}",
        "/callback?error=access_denied",
    };

    // A callback with a missing, repeated or wrong state, on another path, or without a usable code is rejected
    // (Mac: callbackRejected). `{state}` is this sign-in's state, `{other}` another sign-in's.
    [Theory]
    [MemberData(nameof(RejectedCallbacks))]
    public void ACallbackThatIsNotThisSignInsIsRejected(string pattern)
    {
        using var stub = new StubHandler(_ => StubReply.Json("{}"));
        var flow = Bitbucket(stub);
        var attempt = flow.Start();
        var state = Query(attempt.Url)["state"];
        var other = Query(flow.Start().Url)["state"];
        var target = pattern.Replace("{state}", state, StringComparison.Ordinal)
            .Replace("{other}", other, StringComparison.Ordinal);

        var error = Assert.Throws<CodeFlowError>(() => flow.CodeFromCallback(target, attempt));

        Assert.Equal(CodeFlowError.InvalidCallback(), error);
    }

    // The same sign-in's callback gives its code, or its OAuth error (Mac: callbackRejected's last two checks).
    [Fact]
    public void ThisSignInsCallbackGivesItsCodeOrItsError()
    {
        using var stub = new StubHandler(_ => StubReply.Json("{}"));
        var flow = Bitbucket(stub);
        var attempt = flow.Start();
        var state = Query(attempt.Url)["state"];

        Assert.Equal("abc123", flow.CodeFromCallback($"/callback?code=abc123&state={state}", attempt));
        Assert.Equal(
            CodeFlowError.AccessDenied(),
            Assert.Throws<CodeFlowError>(() => flow.CodeFromCallback($"/callback?error=access_denied&state={state}", attempt)));
    }

    // The code exchange goes only to the token endpoint, the secret only in the Basic header: never in the form or
    // the URL, of the exchange or of a refresh (Mac: exchangeOnlyToTokenEndpoint, plus the plan's refresh and URL
    // checks).
    [Fact]
    public async Task TheCodeExchangeGoesOnlyToTheTokenEndpointWithTheSecretOnlyInTheBasicHeader()
    {
        using var stub = new StubHandler(_ => StubReply.Json(Tokens));
        var flow = Bitbucket(stub);
        var attempt = flow.Start();

        var token = await flow.ExchangeAsync("the-code", attempt, Ct);
        _ = await flow.RefreshAsync("histq-fake-refresh", Ct);

        Assert.Equal(new DeviceFlow.Token("histq-fake-access", "histq-fake-refresh-2", 7200), token);
        Assert.Equal(2, stub.Requests.Count);
        Assert.All(stub.Requests, request =>
        {
            Assert.Equal("https://bitbucket.org/site/oauth2/access_token", request.Url.AbsoluteUri);
            Assert.Equal("POST", request.Method);
            Assert.Equal($"Basic {Basic}", request.Header("Authorization"));
            Assert.DoesNotContain(Secret, request.BodyText ?? "", StringComparison.Ordinal);
            Assert.DoesNotContain(Secret, request.Url.OriginalString, StringComparison.Ordinal);
            Assert.DoesNotContain(Basic, request.BodyText ?? "", StringComparison.Ordinal);
            Assert.False(Form(request).ContainsKey("client_secret"));
            Assert.False(Form(request).ContainsKey("client_id"), "a confidential client names itself in the header");
        });
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["code"] = "the-code",
                ["redirect_uri"] = "http://127.0.0.1:47823/callback",
            },
            Form(stub.Requests[0]));
    }

    // A token request redirected to another host is not followed (Mac: redirectNotFollowed).
    [Fact]
    public async Task ATokenRequestRedirectedToAnotherHostIsNotFollowed()
    {
        using var stub = new StubHandler(request => request.Url.Host == "bitbucket.org"
            ? StubReply.Redirect("https://evil.example/site/oauth2/access_token")
            : StubReply.Json(Tokens));
        var flow = Bitbucket(stub);

        await Assert.ThrowsAsync<HostingError>(() => flow.ExchangeAsync("the-code", flow.Start(), Ct));
        await Assert.ThrowsAsync<HostingError>(() => flow.RefreshAsync("histq-fake-refresh", Ct));

        Assert.Equal(2, stub.Requests.Count);
        Assert.All(stub.Requests, request => Assert.Equal("bitbucket.org", request.Url.Host));
    }

    // A refresh sends the refresh token; a rejection throws as the refresher expects: 400 and an error in a 200 are
    // Http 400, 401 is Unauthorized (Mac: refresh).
    [Fact]
    public async Task ARefreshSendsTheRefreshTokenAndARejectionThrowsAsTheRefresherExpects()
    {
        var answers = new Queue<(int Status, string Body)>(
        [
            (200, Tokens),
            (400, """{"error": "invalid_grant", "error_description": "Invalid refresh_token"}"""),
            (401, """{"error": "invalid_client"}"""),
            (200, """{"error": "invalid_grant"}"""),
        ]);
        using var stub = new StubHandler(_ =>
        {
            lock (answers)
            {
                var (status, body) = answers.Dequeue();
                return StubReply.Json(body, status);
            }
        });
        var flow = Bitbucket(stub);

        var token = await flow.RefreshAsync("histq-fake-refresh", Ct);
        Assert.Equal("histq-fake-refresh-2", token.RefreshToken);
        Assert.Equal(
            new Dictionary<string, string> { ["grant_type"] = "refresh_token", ["refresh_token"] = "histq-fake-refresh" },
            Form(stub.Requests[0]));

        Assert.Equal(
            HostingError.Http(400, "Invalid refresh_token"),
            await Assert.ThrowsAsync<HostingError>(() => flow.RefreshAsync("histq-fake-refresh", Ct)));
        Assert.Equal(
            HostingError.Unauthorized(),
            await Assert.ThrowsAsync<HostingError>(() => flow.RefreshAsync("histq-fake-refresh", Ct)));
        Assert.Equal(
            HostingError.Http(400, "invalid_grant"),
            await Assert.ThrowsAsync<HostingError>(() => flow.RefreshAsync("histq-fake-refresh", Ct)));
    }

    // The client secret never appears in an error or a description, even when the server repeats it, nor in the
    // flow's or the attempt's (Mac: secretNeverShown).
    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(500)]
    [InlineData(200)]
    public async Task TheClientSecretNeverAppearsInAnErrorOrADescription(int status)
    {
        using var stub = new StubHandler(request =>
        {
            var echo = $"{request.Header("Authorization")} {Secret}";
            return StubReply.Json(
                $$"""{"error": "{{echo}}", "error_description": "{{echo}}", "message": "{{echo}}"}""", status);
        });
        var flow = Bitbucket(stub);
        var attempt = flow.Start();
        var texts = GitHubClientTests.Descriptions(flow).Concat(GitHubClientTests.Descriptions(attempt)).ToList();
        foreach (var request in new Func<Task>[]
                 {
                     () => flow.ExchangeAsync("the-code", attempt, Ct),
                     () => flow.RefreshAsync("histq-fake-refresh", Ct),
                 })
        {
            var error = await Record.ExceptionAsync(request);
            Assert.NotNull(error);
            texts.AddRange(GitHubClientTests.Descriptions(error));
            if (error is CodeFlowError flowError)
                texts.Add(flowError.Description("Bitbucket"));
        }

        Assert.Equal(2, stub.Requests.Count);
        Assert.DoesNotContain(texts, text => text.Contains(Secret, StringComparison.Ordinal));
        Assert.DoesNotContain(texts, text => text.Contains(Basic, StringComparison.Ordinal));
    }

    // With PKCE the verifier sent with the code matches the S256 challenge of the authorize URL:
    // base64url(SHA-256(verifier)) without padding; a public client names itself in the form, with no Authorization
    // (Mac: pkce).
    [Fact]
    public async Task WithPkceTheVerifierMatchesTheS256ChallengeOfTheAuthorizeUrl()
    {
        using var stub = new StubHandler(_ => StubReply.Json(Tokens));
        var flow = new OAuthCodeFlow(
            new Uri("https://login.example.test/authorize"), new Uri("https://login.example.test/token"), ClientId,
            new Uri("http://127.0.0.1:50000/callback"), scopes: ["a", "b"], usesPkce: true, client: stub.Client);
        var attempt = flow.Start();
        var query = Query(attempt.Url);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("a b", query["scope"]);

        _ = await flow.ExchangeAsync("the-code", attempt, Ct);

        var form = Form(stub.Requests[0]);
        var verifier = form["code_verifier"];
        Assert.InRange(verifier.Length, 43, 128);
        var digest = Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        Assert.Equal(digest, query["code_challenge"]);
        Assert.NotEqual(verifier, query["code_challenge"]);
        Assert.Equal(ClientId, form["client_id"]);
        Assert.Null(stub.Requests[0].Header("Authorization"));
    }

    // Azure DevOps signs in with Entra as a public client: PKCE, scope, a localhost redirect without a path
    // (Mac: azureDevOps).
    [Fact]
    public async Task AzureDevOpsSignsInWithEntraAsAPublicClient()
    {
        const string Scope = "499b84ac-1321-427f-aa17-267ca6975798/.default offline_access";
        const string TokenUrl = "https://login.microsoftonline.com/organizations/oauth2/v2.0/token";
        using var stub = new StubHandler(_ => StubReply.Json(Tokens));
        var flow = OAuthCodeFlow.AzureDevOps(ClientId, 50123, stub.Client);
        var attempt = flow.Start();
        var query = Query(attempt.Url);

        Assert.StartsWith(
            "https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize?", attempt.Url.AbsoluteUri,
            StringComparison.Ordinal);
        Assert.Equal(ClientId, query["client_id"]);
        Assert.Equal("http://localhost:50123", query["redirect_uri"]);
        Assert.Equal(Scope, query["scope"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal("/", flow.CallbackPath);
        Assert.Equal("abc123", flow.CodeFromCallback($"/?code=abc123&state={query["state"]}", attempt));

        _ = await flow.ExchangeAsync("the-code", attempt, Ct);
        _ = await flow.RefreshAsync("histq-fake-refresh", Ct);

        Assert.Equal(2, stub.Requests.Count);
        Assert.All(stub.Requests, request =>
        {
            Assert.Equal(TokenUrl, request.Url.AbsoluteUri);
            Assert.Null(request.Header("Authorization"));
        });
        var exchange = Form(stub.Requests[0]);
        Assert.Equal("authorization_code", exchange["grant_type"]);
        Assert.Equal("http://localhost:50123", exchange["redirect_uri"]);
        Assert.Equal(ClientId, exchange["client_id"]);
        Assert.True(exchange.ContainsKey("code_verifier"));
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["refresh_token"] = "histq-fake-refresh", ["client_id"] = ClientId,
                ["scope"] = Scope,
            },
            Form(stub.Requests[1]));
        Assert.Equal(CodeFlowError.MissingClient(), Assert.Throws<CodeFlowError>(() => OAuthCodeFlow.AzureDevOps(" ")));
    }

    public static TheoryData<string, string, string> RefusedEndpoints => new()
    {
        { "https://example.test/token", "http://example.test/token", "http://127.0.0.1:47823/callback" },
        { "https://example.test/token", "https://user@example.test/token", "http://127.0.0.1:47823/callback" },
        { "https://example.test/token", "https://example.test/t?x=1", "http://127.0.0.1:47823/callback" },
        { "http://example.test/token", "https://example.test/token", "http://127.0.0.1:47823/callback" },
        { "https://user@example.test/token", "https://example.test/token", "http://127.0.0.1:47823/callback" },
        { "https://example.test/t?x=1", "https://example.test/token", "http://127.0.0.1:47823/callback" },
        { "https://example.test/token", "https://example.test/token", "http://0.0.0.0:47823/callback" },
        { "https://example.test/token", "https://example.test/token", "http://localhost:47823/callback" },
        { "https://example.test/token", "https://example.test/token", "https://127.0.0.1:47823/callback" },
        { "https://example.test/token", "https://example.test/token", "http://127.0.0.1/callback" },
        { "https://example.test/token", "https://example.test/token", "http://evil.example:47823/callback" },
    };

    // Endpoints must be https without userinfo or a query, the redirect a 127.0.0.1 port (Mac: refusedSetups, the
    // endpoint and redirect half).
    [Theory]
    [MemberData(nameof(RefusedEndpoints))]
    public void EndpointsMustBeHttpsAndTheRedirectALoopbackPort(string authorize, string token, string redirect)
    {
        Assert.Throws<HostingError>(() =>
            new OAuthCodeFlow(new Uri(authorize), new Uri(token), "id", new Uri(redirect), clientSecret: "s"));
    }

    // The client must be complete: an empty id or a blank secret is refused (Mac: refusedSetups, the client half).
    [Fact]
    public void TheClientMustBeComplete()
    {
        var https = new Uri("https://example.test/token");
        var loopback = new Uri("http://127.0.0.1:47823/callback");

        Assert.Equal(
            CodeFlowError.MissingClient(),
            Assert.Throws<CodeFlowError>(() => new OAuthCodeFlow(https, https, "id", loopback, clientSecret: " ")));
        Assert.Equal(
            CodeFlowError.MissingClient(),
            Assert.Throws<CodeFlowError>(() => new OAuthCodeFlow(https, https, "", loopback, clientSecret: "s")));
        Assert.Equal(
            CodeFlowError.MissingClient(),
            Assert.Throws<CodeFlowError>(() => OAuthCodeFlow.BitbucketCloud(ClientId, "")));
    }
}
