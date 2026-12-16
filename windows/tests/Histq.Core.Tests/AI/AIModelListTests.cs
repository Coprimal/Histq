// Ported from AIModelListTests.swift at ee39bcc. Contract and security tests for the model list, served by StubHandler
// (no test reaches the network). The request goes to the base's own `models` path with the key only in a header, the
// untrusted answer is cleaned before it reaches a picker, and an error never shows the key. Swift reads the request's
// `timeoutInterval`; here the 15 s limit is on the request AIHttp sends (AIHttpRequest.Timeout), checked there.
using System.Globalization;
using System.Text;

namespace Histq.Core.Tests;

public sealed class AIModelListTests
{
    private const string Key = AIEndpointTests.Key;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<AIProvider, string, string> ModelListRequests => new()
    {
        { AIProvider.OpenAI, "https://api.openai.com/v1/models", "Authorization" },
        { AIProvider.Anthropic, "https://api.anthropic.com/v1/models?limit=1000", "x-api-key" },
        { AIProvider.Gemini, "https://generativelanguage.googleapis.com/v1beta/openai/models", "Authorization" },
    };

    [Theory]
    [MemberData(nameof(ModelListRequests))]
    public async Task TheModelListIsAGetOfTheBasesModelsPathWithTheKeyOnlyInItsHeader(
        AIProvider provider, string url, string keyHeader)
    {
        using var stub = new StubHandler(_ => StubReply.Json("""{"data": [{"id": "m-2"}, {"id": "models/m-1"}]}"""));
        var client = new AIChatClient(provider, Key, client: stub.Client);

        Assert.Equal(["m-1", "m-2"], await client.ListModelsAsync(Ct));
        var request = Assert.Single(stub.Requests);
        Assert.Equal(url, request.Url.AbsoluteUri);
        Assert.Equal("GET", request.Method);
        Assert.Equal("application/json", request.Header("Accept"));
        Assert.Equal(
            TimeSpan.FromSeconds(15), AIProviderRequests.ModelList(provider, client.BaseUrl, Key).Timeout);
        Assert.Equal(keyHeader == "Authorization" ? $"Bearer {Key}" : Key, request.Header(keyHeader));
        if (provider == AIProvider.Anthropic)
            Assert.Equal("2023-06-01", request.Header("anthropic-version"));
        Assert.DoesNotContain(Key, request.Url.AbsoluteUri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACustomServerWithoutAKeyGetsNoAuthorizationHeader()
    {
        using var stub = new StubHandler(_ => StubReply.Json("""{"data": [{"id": "local-model"}]}"""));
        var client = new AIChatClient(AIProvider.Custom, null, "http://localhost:11434", stub.Client);

        Assert.Equal(["local-model"], await client.ListModelsAsync(Ct));
        var request = Assert.Single(stub.Requests);
        Assert.Equal("http://localhost:11434/v1/models", request.Url.AbsoluteUri);
        Assert.Null(request.Header("Authorization"));
    }

    [Fact]
    public void ParseStripsModelsDropsBadIdsDedupesSortsAndCapsTheList()
    {
        var longId = new string('x', 201);
        var json = $$"""
            {"data": [{"id": "gpt-b"}, {"id": "models/gpt-a"}, {"id": "gpt-a"}, {"id": "models/"}, {"id": ""},
            {"id": "{{longId}}"}, {"id": "evil\nline"}, {"id": "bell\u0007"}, {"id": 42}, {"name": "no-id"}]}
            """;
        Assert.Equal(["gpt-a", "gpt-b"], AIModelList.Parse(Encoding.UTF8.GetBytes(json)));
        Assert.Equal(
            ["gemini-pro"], AIModelList.Parse("""{"models": [{"name": "models/gemini-pro"}]}"""u8));

        var many = string.Join(",", Enumerable.Range(0, 2_500)
            .Select(index => $$"""{"id": "m-{{index.ToString("D4", CultureInfo.InvariantCulture)}}"}"""));
        var capped = AIModelList.Parse(Encoding.UTF8.GetBytes($$"""{"data": [{{many}}]}"""));
        Assert.Equal(2_000, capped.Count);
        Assert.Equal("m-0000", capped[0]);
        Assert.Equal("m-1999", capped[^1]);

        Assert.Throws<AIClientError>(() => AIModelList.Parse("<html>"u8));
    }

    [Fact]
    public void AModelListWithALoneSurrogateEscapeIsNotJson()
    {
        // JSONSerialization refuses the whole text, even when the bad string is in a field the list does not read.
        Assert.Equal(
            AIClientError.InvalidResponse("the model list is not JSON"),
            Assert.Throws<AIClientError>(() => AIModelList.Parse("""{"data": [{"id": "\udc00"}]}"""u8)));
        Assert.Equal(
            AIClientError.InvalidResponse("the model list is not JSON"),
            Assert.Throws<AIClientError>(() => AIModelList.Parse("""{"data": [{"id": "m-1", "\ud83d": 1}]}"""u8)));
    }

    [Fact]
    public async Task AnErrorAnswerThatEchoesTheKeyIsShownWithoutIt()
    {
        using var stub = new StubHandler(_ => StubReply.Json(
            $$$"""{"error": {"message": "Incorrect API key provided: {{{Key}}}. Check it."}}""", 401));
        var client = new AIChatClient(AIProvider.Custom, Key, "https://llm.example", stub.Client);

        var error = await Assert.ThrowsAsync<AIClientError>(() => client.ListModelsAsync(Ct));
        Assert.Equal(AIClientError.Http(401, "Incorrect API key provided: [API key]. Check it."), error);
        Assert.DoesNotContain(Key, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARedirectToAnotherHostIsNotFollowed()
    {
        using var stub = new StubHandler(_ => StubReply.Redirect("https://evil.example/v1/models", 307));
        var client = new AIChatClient(AIProvider.OpenAI, Key, client: stub.Client);

        var error = await Assert.ThrowsAsync<AIClientError>(() => client.ListModelsAsync(Ct));
        Assert.Equal(AIClientError.Http(307, ""), error);
        Assert.All(stub.Requests, request => Assert.Equal("api.openai.com", request.Url.Host));
    }
}
