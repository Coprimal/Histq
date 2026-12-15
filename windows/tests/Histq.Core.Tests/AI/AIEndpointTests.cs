// Ported from AIEndpointTests.swift at ee39bcc. Security and contract tests for the AI endpoints and the chat client,
// served by StubHandler (no test reaches the network). They guard the API key: it only travels in a header to the
// provider's own host, never over plain http to another machine, never through a redirect to another origin, and no
// error shows it. StubHandler never follows a redirect, so a followed one is AIHttp's own.
namespace Histq.Core.Tests;

public sealed class AIEndpointTests
{
    /// <summary>A made-up key; the tests look for it where it must never be.</summary>
    internal const string Key = "sk-HistqFakeKey0123456789";

    private const string Sse = "data: {\"choices\":[{\"delta\":{\"content\":\"Hello\"}}]}\n\ndata: [DONE]\n\n";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StubReply EventStream(string body) => new()
    {
        Body = System.Text.Encoding.UTF8.GetBytes(body),
        Headers = new Dictionary<string, string> { ["Content-Type"] = "text/event-stream" },
    };

    /// <summary>Every text piece of the client's stream, joined.</summary>
    internal static async Task<string> CollectAsync(AIChatClient client)
    {
        var request = new AIChatRequest("m-1", "Be brief.", [new AIChatMessage(AIChatRole.User, "Hi")]);
        var text = "";
        await foreach (var piece in client.Stream(request, Ct))
            text += piece;
        return text;
    }

    // Base URL validation

    public static TheoryData<string, AIEndpointErrorKind> UnsafeBaseUrls => new()
    {
        { "http://api.example.com/v1", AIEndpointErrorKind.InsecureRemoteHttp },
        { "http://10.0.0.1:8080/v1", AIEndpointErrorKind.InsecureRemoteHttp },
        { "http://192.168.1.20/v1", AIEndpointErrorKind.InsecureRemoteHttp },
        { "http://127.0.0.1.example.com/v1", AIEndpointErrorKind.InsecureRemoteHttp },
        { "http://localhost.example.com/v1", AIEndpointErrorKind.InsecureRemoteHttp },
        { "https://user:pass@api.example.com/v1", AIEndpointErrorKind.CredentialsNotAllowed },
        { "https://user@api.example.com/v1", AIEndpointErrorKind.CredentialsNotAllowed },
        { "http://localhost@api.example.com/v1", AIEndpointErrorKind.CredentialsNotAllowed },
        { "ftp://api.example.com/v1", AIEndpointErrorKind.UnsupportedScheme },
        { "   ", AIEndpointErrorKind.Empty },
        // Windows: Uri would read these as a path separator or escape them; URLComponents refuses them.
        { "https://api.example.com\\v1", AIEndpointErrorKind.InvalidUrl },
        { "https://api.example .com/v1", AIEndpointErrorKind.InvalidUrl },
        { "https://api.example.com/v\u00011", AIEndpointErrorKind.InvalidUrl },
        // Windows: an empty userinfo is found in the text as written.
        { "https://@api.example.com/v1", AIEndpointErrorKind.CredentialsNotAllowed },
        // Windows: an IPv4-mapped IPv6 loopback is not one of the loopback hosts.
        { "http://[::ffff:127.0.0.1]/v1", AIEndpointErrorKind.InsecureRemoteHttp },
    };

    [Theory]
    [MemberData(nameof(UnsafeBaseUrls))]
    public void PlainHttpToAnotherMachineAndCredentialsInTheUrlAreRefused(string raw, AIEndpointErrorKind expected)
    {
        var error = Assert.Throws<AIEndpointError>(() => AIEndpoint.Normalize(raw));
        Assert.Equal(expected, error.Kind);
    }

    public static TheoryData<string, string> BaseUrls => new()
    {
        { "http://localhost:11434", "http://localhost:11434/v1" },
        { "http://127.0.0.1:1234/v1/", "http://127.0.0.1:1234/v1" },
        { "http://127.5.6.7/v1/models", "http://127.5.6.7/v1" },
        { "http://[::1]:8080/v1/chat/completions", "http://[::1]:8080/v1" },
        { "HTTPS://api.openai.com/v1/chat/completions?x=1#top", "https://api.openai.com/v1" },
        { "https://api.anthropic.com/v1/messages/", "https://api.anthropic.com/v1" },
        {
            "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
            "https://generativelanguage.googleapis.com/v1beta/openai"
        },
        { "https://openrouter.ai/api/v1/models", "https://openrouter.ai/api/v1" },
        { " https://api.x.ai ", "https://api.x.ai/v1" },
        // Windows: Uri reads the short and octal IPv4 forms as 127.0.0.1, the host the request goes to.
        { "http://127.1", "http://127.0.0.1/v1" },
        { "http://0177.0.0.1", "http://127.0.0.1/v1" },
    };

    [Theory]
    [MemberData(nameof(BaseUrls))]
    public void HttpIsAllowedForThisComputerOnlyAndPastedEndpointSuffixesAreStripped(string raw, string expected) =>
        Assert.Equal(expected, AIEndpoint.Normalize(raw).AbsoluteUri);

    // Windows: the origin a custom server's key is bound to.

    public static TheoryData<string, string, bool> Origins => new()
    {
        { "https://llm.example.com/v1", "https://llm.example.com/api/v2/chat/completions", true },
        { "https://llm.example.com", "https://LLM.Example.com:443/v1/", true },
        { "HTTPS://llm.example.com/v1", "https://llm.example.com/other", true },
        { "http://localhost:11434", "http://localhost:11434/v1/models", true },
        { "http://127.0.0.1/v1", "http://127.0.0.1:80/v1", true },
        { "https://llm.example.com/v1", "https://other.example.com/v1", false },
        { "https://llm.example.com/v1", "https://llm.example.com.evil.test/v1", false },
        { "https://llm.example.com/v1", "https://llm.example.com:8443/v1", false },
        { "https://localhost:8080/v1", "http://localhost:8080/v1", false },
        { "http://localhost:11434/v1", "http://localhost:11435/v1", false },
    };

    [Theory]
    [MemberData(nameof(Origins))]
    public void TheOriginIgnoresThePathAndADefaultPortButNotTheSchemeHostOrPort(string first, string second, bool same)
    {
        var a = AIEndpoint.Origin(first);
        var b = AIEndpoint.Origin(second);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Equal(same, string.Equals(a, b, StringComparison.Ordinal));
    }

    [Fact]
    public void TheOriginIsSchemeHostAndAnExplicitPortOnly()
    {
        Assert.Equal("https://llm.example.com", AIEndpoint.Origin("https://LLM.example.com:443/v1/chat/completions"));
        Assert.Equal("http://localhost:11434", AIEndpoint.Origin("http://localhost:11434"));
        Assert.Equal("http://[::1]:8080", AIEndpoint.Origin("http://[::1]:8080/v1"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://api.example.com/v1")]
    [InlineData("https://user@api.example.com/v1")]
    [InlineData("api.example.com")]
    public void ABaseUrlNormalizeRefusesHasNoOrigin(string raw) => Assert.Null(AIEndpoint.Origin(raw));

    // Requests

    public static TheoryData<AIProvider, string, string> ProviderRequests => new()
    {
        { AIProvider.OpenAI, "https://api.openai.com/v1/chat/completions", "Authorization" },
        { AIProvider.Anthropic, "https://api.anthropic.com/v1/messages", "x-api-key" },
        {
            AIProvider.Gemini, "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
            "Authorization"
        },
        { AIProvider.XAI, "https://api.x.ai/v1/chat/completions", "Authorization" },
        { AIProvider.Custom, "http://localhost:11434/v1/chat/completions", "Authorization" },
    };

    [Theory]
    [MemberData(nameof(ProviderRequests))]
    public async Task EachProviderStreamsFromItsOwnChatUrlWithTheKeyOnlyInItsHeader(
        AIProvider provider, string url, string keyHeader)
    {
        var sse = provider == AIProvider.Anthropic
            ? "event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\","
              + "\"text\":\"Hello\"}}\n\nevent: message_stop\ndata: {\"type\":\"message_stop\"}\n\n"
            : Sse;
        using var stub = new StubHandler(_ => EventStream(sse));
        // A custom URL given to a built-in provider is ignored, so its key cannot be sent there.
        var client = new AIChatClient(
            provider, Key, provider == AIProvider.Custom ? "http://localhost:11434" : "https://evil.example", stub.Client);

        Assert.Equal("Hello", await CollectAsync(client));
        var request = Assert.Single(stub.Requests);
        Assert.Equal(url, request.Url.AbsoluteUri);
        Assert.Equal("POST", request.Method);
        Assert.Equal(keyHeader == "Authorization" ? $"Bearer {Key}" : Key, request.Header(keyHeader));
        Assert.DoesNotContain(Key, request.Url.AbsoluteUri, StringComparison.Ordinal);
        var body = request.BodyText ?? "";
        Assert.DoesNotContain(Key, body, StringComparison.Ordinal);
        Assert.Contains("\"stream\":true", body, StringComparison.Ordinal);
        Assert.DoesNotContain(Key, client.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AKeyWithWhitespaceOrControlCharactersIsRefusedAndABuiltInProviderNeedsOne()
    {
        Assert.Equal(
            AIClientError.InvalidApiKey(),
            Assert.Throws<AIClientError>(() => new AIChatClient(AIProvider.OpenAI, "sk-a\r\nX-Evil: 1")));
        Assert.Equal(
            AIClientError.MissingApiKey(),
            Assert.Throws<AIClientError>(() => new AIChatClient(AIProvider.Anthropic, "  ")));
        Assert.Equal(
            AIClientError.InvalidEndpoint(AIEndpointErrorKind.InsecureRemoteHttp),
            Assert.Throws<AIClientError>(() =>
                new AIChatClient(AIProvider.Custom, null, "http://lan-box.example:8080")));
    }

    // Redirects and errors

    public static TheoryData<string, bool> Redirects => new()
    {
        { "https://api.openai.com/v1/moved", true },
        { "https://evil.example/v1/chat/completions", false },
        { "http://api.openai.com/v1/moved", false },
    };

    [Theory]
    [MemberData(nameof(Redirects))]
    public async Task ARedirectToAnotherHostOrToPlainHttpIsNotFollowedOneOnTheSameOriginIs(string target, bool isFollowed)
    {
        using var stub = new StubHandler(request => request.Path == "/v1/chat/completions"
            ? StubReply.Redirect(target, 307)
            : EventStream(Sse));
        var client = new AIChatClient(AIProvider.OpenAI, Key, client: stub.Client);

        if (isFollowed)
        {
            // Positive control: the stub redirects.
            Assert.Equal("Hello", await CollectAsync(client));
            Assert.Equal(2, stub.Requests.Count);
        }
        else
        {
            var error = await Assert.ThrowsAsync<AIClientError>(() => CollectAsync(client));
            Assert.Equal(AIClientError.Http(307, ""), error);
            Assert.Single(stub.Requests);
        }

        Assert.All(stub.Requests, request =>
        {
            Assert.Equal("api.openai.com", request.Url.Host);
            Assert.Equal("https", request.Url.Scheme);
        });
    }

    [Fact]
    public async Task AnErrorAnswerThatEchoesTheKeyIsShownWithoutIt()
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            $$$"""{"error": {"message": "Incorrect API key provided: {{{Key}}}. Check it."}}""", 401));
        var client = new AIChatClient(AIProvider.Custom, Key, "https://llm.example", stub.Client);

        var error = await Assert.ThrowsAsync<AIClientError>(() => CollectAsync(client));
        Assert.Equal(AIClientError.Http(401, "Incorrect API key provided: [API key]. Check it."), error);
        Assert.DoesNotContain(Key, error.Message, StringComparison.Ordinal);
    }
}
