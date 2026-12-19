// Streaming chat with one cloud provider (text, or events with native tool calls), and its model list (ported from
// Dblore's `AIChatClient`, `AIClientFactory` and `AIRedirectGuard`, without OAuth or local models). Ported from
// AIChatClient.swift at ee39bcc.
//
// The API key is a secret: it only ever goes in a request header to the provider's own host. A built-in provider
// always uses its fixed base URL and a custom one must pass `AIEndpoint.Normalize`; a redirect to another origin is not
// followed (a redirected request would carry the header along); every error is scrubbed of the key and of
// DisplayText.RedactSecrets patterns, and ToString (and the debugger) show only the client's provider and host.
//
// Windows: the Mac's URLSession, its redirect delegate (AIRedirectGuard) and its timeouts are AIHttp here, an HTTP
// transport of the AI's own (not HostingHttp, which buffers bodies and carries the hosting tokens): a swappable
// HttpClient whose handler follows no redirect and keeps no cookie, its own request observer and request counter (so a
// probe can count AI requests apart from hosting ones), responses read as soon as their headers arrive, and redirects
// followed by hand, on the request's own origin only, at most 5 hops. A redirect to another origin is never sent: its
// 3xx comes back as the answer and fails as an HTTP error, as on the Mac. URLSession's 60 s idle limit is the client's
// timeout up to the headers, then a 60 s limit on each read of the stream. Swift's enums with values are closed record
// hierarchies; the errors are exceptions. `Stream` and `Events` are async enumerables: cancelling their token (or
// disposing the enumerator) cancels the request, and the token's cancellation is thrown (the Mac's stream ends quietly
// instead, which a C# caller could not tell from a whole answer).
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Histq.Core;

/// <summary>One block of a chat message (Swift's <c>AIContentBlock</c>).</summary>
public abstract record AIContentBlock
{
    private AIContentBlock()
    {
    }

    public sealed record Text(string Value) : AIContentBlock;

    /// <summary>The model asks the app to run a tool.</summary>
    public sealed record ToolUse(AIToolCall Call) : AIContentBlock;

    /// <summary>The app's answer to the tool call with the same id.</summary>
    public sealed record ToolResult(AIToolResult Result) : AIContentBlock;
}

/// <summary>Who wrote a chat message.</summary>
public enum AIChatRole
{
    User,
    Assistant,
}

/// <summary>The Mac raw values of the AI enums.</summary>
public static class AIRawValues
{
    extension(AIChatRole role)
    {
        /// <summary><c>user</c> or <c>assistant</c>.</summary>
        public string RawValue => role == AIChatRole.User ? "user" : "assistant";
    }
}

/// <summary>One chat message. Equal when the role and every block are.</summary>
public sealed record AIChatMessage(AIChatRole Role, IReadOnlyList<AIContentBlock> Blocks)
{
    public AIChatMessage(AIChatRole role, string text)
        : this(role, [new AIContentBlock.Text(text)])
    {
    }

    /// <summary>The text blocks joined, for wires and callers that only send text.</summary>
    public string Text => string.Concat(Blocks.OfType<AIContentBlock.Text>().Select(block => block.Value));

    public bool Equals(AIChatMessage? other) =>
        other is not null && Role == other.Role && Blocks.SequenceEqual(other.Blocks);

    public override int GetHashCode() => HashCode.Combine(Role, Blocks.Count);
}

/// <summary>One chat request. Equal when every field, each message and tool included, is.</summary>
public sealed record AIChatRequest
{
    public AIChatRequest(
        string model, string system, IReadOnlyList<AIChatMessage> messages, int maxTokens = 4096,
        IReadOnlyList<AIToolSpec>? tools = null)
    {
        Model = model;
        System = system;
        Messages = messages;
        MaxTokens = maxTokens;
        Tools = tools ?? [];
    }

    public string Model { get; init; }

    public string System { get; init; }

    public IReadOnlyList<AIChatMessage> Messages { get; init; }

    /// <summary>The answer's token cap. Anthropic requires one; the chat-completions wire only sends it to custom
    /// endpoints (see <c>AIProviderRequests.ChatCompletions</c>).</summary>
    public int MaxTokens { get; init; }

    /// <summary>Tools the model may call; empty sends no tools.</summary>
    public IReadOnlyList<AIToolSpec> Tools { get; init; }

    public bool Equals(AIChatRequest? other) =>
        other is not null && string.Equals(Model, other.Model, StringComparison.Ordinal)
        && string.Equals(System, other.System, StringComparison.Ordinal) && Messages.SequenceEqual(other.Messages)
        && MaxTokens == other.MaxTokens && Tools.SequenceEqual(other.Tools);

    public override int GetHashCode() => HashCode.Combine(StringComparer.Ordinal.GetHashCode(Model), Messages.Count);
}

/// <summary>What <see cref="AIChatClient.Events"/> yields (Swift's <c>AIStreamEvent</c>).</summary>
public abstract record AIStreamEvent
{
    private AIStreamEvent()
    {
    }

    public sealed record Text(string Value) : AIStreamEvent;

    /// <summary>A complete tool call (arguments fully assembled).</summary>
    public sealed record ToolCall(AIToolCall Call) : AIStreamEvent;

    /// <summary>The model ended its turn.</summary>
    public sealed record Stop(AIStopReason Reason) : AIStreamEvent;
}

/// <summary>Why the model ended its turn, normalized across wires.</summary>
public abstract record AIStopReason
{
    private AIStopReason()
    {
    }

    public sealed record EndTurn : AIStopReason;

    public sealed record ToolUse : AIStopReason;

    public sealed record MaxTokens : AIStopReason;

    /// <summary>Any other provider value, kept as sent.</summary>
    public sealed record Other(string Value) : AIStopReason;
}

/// <summary>The cases of <see cref="AIClientError"/>, as the Mac enum's.</summary>
public enum AIClientErrorKind
{
    MissingApiKey,

    /// <summary>A key with whitespace, control or non-ASCII characters (it would break the header).</summary>
    InvalidApiKey,

    MissingModel,

    /// <summary>The base URL was refused; <see cref="AIClientError.EndpointKind"/> says why.</summary>
    InvalidEndpoint,

    /// <summary>A non-2xx answer; the text is the provider's error text, without the key.</summary>
    Http,

    /// <summary>An error event inside the stream, without the key.</summary>
    Provider,

    /// <summary>A stream the parser refused.</summary>
    InvalidResponse,

    /// <summary>The request did not complete (offline, timeout, TLS).</summary>
    Transport,
}

/// <summary>
/// An AI request that failed. Equal when the kind and every value are equal. <see cref="Exception.Message"/> is the Mac's
/// description. Every text a case carries goes through <see cref="DisplayText.RedactSecrets"/> when the error is made;
/// the client also replaces its key in it before.
/// </summary>
public sealed class AIClientError : Exception, IEquatable<AIClientError>
{
    private AIClientError(
        AIClientErrorKind kind, string? text = null, int? status = null, AIEndpointErrorKind? endpointKind = null)
        : base(Describe(kind, Redacted(text), status, endpointKind))
    {
        Kind = kind;
        Text = Redacted(text);
        Status = status;
        EndpointKind = endpointKind;
    }

    public AIClientErrorKind Kind { get; }

    /// <summary>The message of <see cref="AIClientErrorKind.Http"/> and <see cref="AIClientErrorKind.Provider"/>, the
    /// detail of <see cref="AIClientErrorKind.InvalidResponse"/> and <see cref="AIClientErrorKind.Transport"/>;
    /// otherwise null. Redacted.</summary>
    public string? Text { get; }

    /// <summary>The status of <see cref="AIClientErrorKind.Http"/>.</summary>
    public int? Status { get; }

    /// <summary>Why <see cref="AIClientErrorKind.InvalidEndpoint"/> refused the base URL.</summary>
    public AIEndpointErrorKind? EndpointKind { get; }

    public static AIClientError MissingApiKey() => new(AIClientErrorKind.MissingApiKey);

    public static AIClientError InvalidApiKey() => new(AIClientErrorKind.InvalidApiKey);

    public static AIClientError MissingModel() => new(AIClientErrorKind.MissingModel);

    public static AIClientError InvalidEndpoint(AIEndpointErrorKind kind) =>
        new(AIClientErrorKind.InvalidEndpoint, endpointKind: kind);

    public static AIClientError Http(int status, string message) =>
        new(AIClientErrorKind.Http, message, status);

    public static AIClientError Provider(string message) => new(AIClientErrorKind.Provider, message);

    public static AIClientError InvalidResponse(string detail) => new(AIClientErrorKind.InvalidResponse, detail);

    public static AIClientError Transport(string detail) => new(AIClientErrorKind.Transport, detail);

    public bool Equals(AIClientError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Text, other.Text, StringComparison.Ordinal)
        && Status == other.Status && EndpointKind == other.EndpointKind;

    public override bool Equals(object? obj) => Equals(obj as AIClientError);

    public override int GetHashCode() => HashCode.Combine(Kind, Status, EndpointKind);

    public override string ToString() => $"AIClientError.{Kind}: {Message}";

    private static string? Redacted(string? text) => text is null ? null : DisplayText.RedactSecrets(text);

    private static string Describe(
        AIClientErrorKind kind, string? text, int? status, AIEndpointErrorKind? endpointKind) =>
        kind switch
        {
            AIClientErrorKind.MissingApiKey => "Add an API key in Settings > AI.",
            AIClientErrorKind.InvalidApiKey => "The API key has characters a key cannot have.",
            AIClientErrorKind.MissingModel => "Choose a model in Settings > AI.",
            AIClientErrorKind.InvalidEndpoint =>
                AIEndpointError.Describe(endpointKind ?? AIEndpointErrorKind.InvalidUrl),
            AIClientErrorKind.Http => string.IsNullOrEmpty(text)
                ? FormattableString.Invariant($"The provider answered HTTP {status}.")
                : FormattableString.Invariant($"The provider answered {status}: {text}"),
            AIClientErrorKind.Provider => text ?? "",
            AIClientErrorKind.InvalidResponse => $"Unexpected answer from the provider: {text}",
            _ => $"Could not reach the provider: {text}",
        };
}

/// <summary>One AI request as AIHttp sends it, once per hop. It holds the key in a header: it has no
/// <c>ToString</c> of its own, and nothing logs it.</summary>
internal sealed class AIHttpRequest(
    HttpMethod method, Uri url, IReadOnlyList<KeyValuePair<string, string>> headers, byte[]? body, TimeSpan? timeout)
{
    public HttpMethod Method { get; } = method;

    public Uri Url { get; } = url;

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; } = headers;

    /// <summary>The JSON body (sent as <c>application/json</c>), or null.</summary>
    public byte[]? Body { get; } = body;

    /// <summary>The longest the whole request may take (the model list's 15 s), or null for the transport's own
    /// limits.</summary>
    public TimeSpan? Timeout { get; } = timeout;

    /// <summary>A new message for one hop to <paramref name="url"/> with <paramref name="method"/>: every header, and
    /// the body when <paramref name="withBody"/>.</summary>
    public HttpRequestMessage Message(HttpMethod method, Uri url, bool withBody)
    {
        var message = new HttpRequestMessage(method, url);
        foreach (var (name, value) in Headers)
            message.Headers.TryAddWithoutValidation(name, value);
        if (withBody && Body is not null)
        {
            message.Content = new ByteArrayContent(Body);
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        return message;
    }
}

/// <summary>
/// The AI's HTTP transport (the Mac's URLSession with AIRedirectGuard): sends a request and follows its redirects by
/// hand, on its own origin only. Never shared with HostingHttp.
/// </summary>
public static class AIHttp
{
    /// <summary>The most redirects one request follows; the next one fails as a transport error.</summary>
    internal const int MaxRedirects = 5;

    /// <summary>URLSession's default request timeout: the longest the transport waits for the headers, then for each
    /// read of the body.</summary>
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The longest one streamed answer may run in wall clock, however steadily it sends: a stream past it ends
    /// with the same "timed out" error as an idle one, the text received before it kept as for a cancel.</summary>
    internal static readonly TimeSpan TotalStreamLimit = TimeSpan.FromMinutes(10);

    private static readonly HashSet<int> RedirectStatuses = [301, 302, 303, 307, 308];

    private static long _requests;

    /// <summary>
    /// The default client of every <see cref="AIChatClient"/> made without one (read when the client is made). Its
    /// handler follows no redirect (<see cref="SendAsync"/> does, on the same origin only) and keeps no cookie; it
    /// accepts gzip, deflate and brotli bodies as URLSession does, and sends a loopback request past the system proxy
    /// (<see cref="LoopbackBypassProxy"/>). Test seam: QA builds replace it once at launch, before
    /// any request (the AI stub's in-process handler); shipped builds never set it. A replacement's handler must not
    /// follow redirects either.
    /// </summary>
    public static HttpClient Client { get; set; } = new(Handler(HttpClient.DefaultProxy))
    {
        Timeout = IdleTimeout,
    };

    /// <summary>The handler of <see cref="Client"/>: no redirect, no cookie, every body encoding, and
    /// <paramref name="systemProxy"/> for every host but a loopback one (see <see cref="LoopbackBypassProxy"/>).</summary>
    internal static SocketsHttpHandler Handler(IWebProxy systemProxy) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        UseProxy = true,
        Proxy = new LoopbackBypassProxy(systemProxy),
    };

    /// <summary>
    /// Timing hook (set once at launch in debug and QA builds, before any request): called once per request sent (each
    /// redirect hop is one), when its headers came or it failed, with its method, its URL (never a header), its start
    /// and end in <see cref="HostingHttp.NowNanoseconds"/> and the answer's HTTP status (0 when none came). Null in
    /// shipped builds.
    /// </summary>
    public static Action<string, Uri, long, long, int>? RequestObserver { get; set; }

    /// <summary>The requests the AI transport sent since launch (each redirect hop is one), whatever their
    /// client.</summary>
    public static long RequestCount => Interlocked.Read(ref _requests);

    /// <summary>
    /// Sends <paramref name="request"/> through <paramref name="client"/> and returns the answer once its headers came
    /// (the body is still to read). A 301, 302, 303, 307 or 308 to the request's own origin (scheme, host and port) is
    /// followed with the same headers: 307 and 308 keep the method and body; 303, and 301 or 302 after a POST, become a
    /// GET without a body. A redirect to another origin is never sent: its 3xx comes back as the answer. Throws
    /// <see cref="AIClientError"/> (transport, a short code: never an exception's message) when no answer came, and the
    /// caller's cancellation as is.
    /// </summary>
    internal static async Task<HttpResponseMessage> SendAsync(
        AIHttpRequest request, HttpClient client, CancellationToken cancellationToken)
    {
        var origin = request.Url;
        var method = request.Method;
        var url = origin;
        for (var redirects = 0; ; redirects++)
        {
            using var hop = request.Message(method, url, method == request.Method);
            var response = await ObservedAsync(hop, client, cancellationToken).ConfigureAwait(false);
            if (!RedirectStatuses.Contains((int)response.StatusCode)
                || response.Headers.Location is not { } location
                || !Uri.TryCreate(url, location, out var target)
                || !HostingHttp.IsSameOrigin(origin, target))
            {
                return response;
            }

            var status = (int)response.StatusCode;
            response.Dispose();
            if (redirects == MaxRedirects)
                throw AIClientError.Transport("too many redirects");
            method = RedirectMethod(method, status);
            url = target;
        }
    }

    /// <summary>The short code of a failure without an answer (never the exception's message, which can hold the
    /// URL).</summary>
    internal static AIClientError TransportError(Exception error) => error switch
    {
        HttpRequestException http => AIClientError.Transport($"HTTP error {http.HttpRequestError}"),
        OperationCanceledException => AIClientError.Transport("timed out"),
        _ => AIClientError.Transport("HTTP error IO"),
    };

    private static async Task<HttpResponseMessage> ObservedAsync(
        HttpRequestMessage hop, HttpClient client, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requests);
        var observer = RequestObserver;
        var start = observer is null ? 0 : HostingHttp.NowNanoseconds();
        var status = 0;
        try
        {
            var response = await client.SendAsync(hop, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            status = (int)response.StatusCode;
            return response;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            throw TransportError(error);
        }
        finally
        {
            observer?.Invoke(hop.Method.Method, hop.RequestUri!, start, HostingHttp.NowNanoseconds(), status);
        }
    }

    /// <summary>The method a redirect's request uses: GET after a 303 (but for HEAD), and after a 301 or 302 to a POST,
    /// as URLSession does; the same otherwise.</summary>
    private static HttpMethod RedirectMethod(HttpMethod method, int status) =>
        (status == 303 && method != HttpMethod.Head) || (status is 301 or 302 && method == HttpMethod.Post)
            ? HttpMethod.Get
            : method;
}

/// <summary>
/// Windows: the system proxy for every host but a loopback one. A custom endpoint may use plain http only on a loopback
/// host (<see cref="AIEndpoint.Normalize"/>), so its key would cross the network in clear text if a configured proxy
/// carried that request; a loopback request therefore always goes direct. Every other host is the inner proxy's call
/// (<see cref="HttpClient.DefaultProxy"/> in shipped builds).
/// </summary>
internal sealed class LoopbackBypassProxy(IWebProxy inner) : IWebProxy
{
    public ICredentials? Credentials
    {
        get => inner.Credentials;
        set => inner.Credentials = value;
    }

    public Uri? GetProxy(Uri destination) => IsBypassed(destination) ? null : inner.GetProxy(destination);

    public bool IsBypassed(Uri host) => AIEndpoint.IsLoopback(host.Host) || inner.IsBypassed(host);
}

/// <summary>
/// Streaming chat with one provider, and its model list. Made once per request batch with the key read for it; the key
/// is kept only in a private field and sent only in the provider's auth header. <see cref="ToString"/> shows the
/// provider, the host and whether a key is set, never the key.
/// </summary>
[DebuggerDisplay("{ToString(),nq}")]
public sealed class AIChatClient
{
    /// <summary>Max bytes of an error response body that are read.</summary>
    internal const int ErrorBodyLimit = 4096;

    /// <summary>The longest error message kept from a response body, in text elements.</summary>
    internal const int MaxMessageCharacters = 500;

    /// <summary>Max bytes of a model list; a bigger answer is refused, not cut.</summary>
    internal const int ModelListBodyLimit = 4 * 1024 * 1024;

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly string _apiKey;

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly HttpClient _client;

    /// <summary>
    /// <paramref name="customBaseUrl"/> is used only by <see cref="AIProvider.Custom"/>: a built-in provider always talks
    /// to its own default base URL, so its key can never be sent elsewhere. <paramref name="apiKey"/> is trimmed; an
    /// empty key is refused unless the provider takes none. <paramref name="client"/> defaults to
    /// <see cref="AIHttp.Client"/> as it is now; its handler must not follow redirects. Throws
    /// <see cref="AIClientError"/>.
    /// </summary>
    public AIChatClient(AIProvider provider, string? apiKey, string? customBaseUrl = null, HttpClient? client = null)
    {
        var raw = provider == AIProvider.Custom ? customBaseUrl ?? "" : provider.DefaultBaseUrl;
        try
        {
            BaseUrl = AIEndpoint.Normalize(raw);
        }
        catch (AIEndpointError error)
        {
            throw AIClientError.InvalidEndpoint(error.Kind);
        }

        var key = apiKey?.Trim() ?? "";
        if (key.Length == 0)
        {
            if (provider.RequiresApiKey)
                throw AIClientError.MissingApiKey();
        }
        else if (!IsUsableApiKey(key))
        {
            throw AIClientError.InvalidApiKey();
        }

        Provider = provider;
        _apiKey = key;
        _client = client ?? AIHttp.Client;
    }

    public AIProvider Provider { get; }

    /// <summary>The normalized base URL every request goes to.</summary>
    public Uri BaseUrl { get; }

    /// <summary>Printable ASCII without spaces: anything else would break or split the header it goes in.</summary>
    public static bool IsUsableApiKey(string key) => key.Length > 0 && key.All(c => c is > ' ' and < '\u007F');

    public override string ToString() =>
        $"AIChatClient({Provider.RawValue}, {BaseUrl.Host}, key: {(_apiKey.Length == 0 ? "none" : "set")})";

    /// <summary>Streams the answer's text pieces. Errors are <see cref="AIClientError"/>s without the key.</summary>
    public async IAsyncEnumerable<string> Stream(
        AIChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var http = HttpRequest(request);
        await foreach (var delta in DeltasAsync(http, new AISSEParser(Provider.Wire), cancellationToken)
                           .ConfigureAwait(false))
        {
            if (delta is AIStreamDelta.Text text)
                yield return text.Value;
        }
    }

    /// <summary>
    /// The answer as events: text pieces, complete tool calls (only to the names in the request's tools; a refused call
    /// fails with <see cref="AIClientErrorKind.InvalidResponse"/>) and one stop: the provider's reason, or end-turn at
    /// <c>[DONE]</c> / <c>message_stop</c> when none arrived. A body that ends without <c>[DONE]</c> /
    /// <c>message_stop</c> and without a provider reason (which <see cref="Stream"/> accepts too) ends with no stop;
    /// the caller decides what that means. Errors and cancellation behave as in <see cref="Stream"/>.
    /// </summary>
    public async IAsyncEnumerable<AIStreamEvent> Events(
        AIChatRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var http = HttpRequest(request);
        var parser = new AISSEParser(Provider.Wire, request.Tools.Select(tool => tool.Name));
        await foreach (var delta in DeltasAsync(http, parser, cancellationToken).ConfigureAwait(false))
        {
            switch (delta)
            {
                case AIStreamDelta.Text text:
                    yield return new AIStreamEvent.Text(text.Value);
                    break;
                case AIStreamDelta.ToolCall call:
                    yield return new AIStreamEvent.ToolCall(call.Call);
                    break;
                case AIStreamDelta.Stop stop:
                    yield return new AIStreamEvent.Stop(stop.Reason);
                    break;
            }
        }
    }

    /// <summary>The provider's model ids (<see cref="AIModelList.Parse"/>), through the same redirect guard as
    /// <see cref="Stream"/>, within 15 s. Errors are <see cref="AIClientError"/>s without the key; the caller's
    /// cancellation is thrown as is.</summary>
    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var request = AIProviderRequests.ModelList(Provider, BaseUrl, _apiKey);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(request.Timeout ?? AIProviderRequests.ModelListTimeout);
        try
        {
            using var response = await AIHttp.SendAsync(request, _client, limit.Token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw await HttpErrorAsync(response, stream, limit.Token).ConfigureAwait(false);
            var body = await ReadAsync(stream, ModelListBodyLimit + 1, limit.Token).ConfigureAwait(false);
            if (body.Length > ModelListBodyLimit)
                throw AIClientError.InvalidResponse("the model list is over 4 MB");
            return AIModelList.Parse(body);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            throw AIHttp.TransportError(error);
        }
    }

    /// <summary>The request's HTTP form, its model trimmed; throws <see cref="AIClientErrorKind.MissingModel"/> for an
    /// empty one.</summary>
    private AIHttpRequest HttpRequest(AIChatRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var model = request.Model.Trim();
        if (model.Length == 0)
            throw AIClientError.MissingModel();
        return AIProviderRequests.Make(request with { Model = model }, Provider, BaseUrl, _apiKey);
    }

    /// <summary>Streams the SSE answer of <paramref name="request"/> through <paramref name="parser"/>. Each read is
    /// handed over line by line (at each LF or CR, and at its end), so text reaches the caller as soon as its event is
    /// whole, and the deltas of the lines before a refused one are yielded before its error, as on the Mac. A
    /// <c>Done</c> delta ends it (and closes the response).</summary>
    private async IAsyncEnumerable<AIStreamDelta> DeltasAsync(
        AIHttpRequest request, AISSEParser parser, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var response = await AIHttp.SendAsync(request, _client, cancellationToken).ConfigureAwait(false);
        var stream = await OpenAsync(response, cancellationToken).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            var buffer = new byte[16_384];
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                var read = await ReadNextAsync(stream, buffer, clock, cancellationToken).ConfigureAwait(false);
                var start = 0;
                for (var index = 0; index < Math.Max(read, 1); index++)
                {
                    if (read > 0 && buffer[index] is not (0x0A or 0x0D) && index < read - 1)
                        continue;
                    var (deltas, error) = Feed(parser, buffer, start, read == 0 ? 0 : index + 1 - start, read == 0);
                    start = index + 1;
                    foreach (var delta in deltas)
                    {
                        if (delta is AIStreamDelta.Done)
                            yield break;
                        // No text after Stop: the Mac checks the cancellation at each byte.
                        cancellationToken.ThrowIfCancellationRequested();
                        yield return delta;
                    }

                    if (error is not null)
                        throw error;
                }

                if (read == 0)
                    yield break;
            }
        }
    }

    /// <summary>The body of a 2xx answer; throws the scrubbed HTTP error of any other, whose body is read within the
    /// idle limit.</summary>
    private async Task<Stream> OpenAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return stream;
            await using (stream.ConfigureAwait(false))
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                idle.CancelAfter(AIHttp.IdleTimeout);
                throw await HttpErrorAsync(response, stream, idle.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            throw AIHttp.TransportError(error);
        }
    }

    /// <summary>The next read of the body into <paramref name="buffer"/> (0 at its end), within the idle limit
    /// and what is left of <see cref="AIHttp.TotalStreamLimit"/> on <paramref name="clock"/>. Transport errors become
    /// <see cref="AIClientError"/>s.</summary>
    private static async Task<int> ReadNextAsync(
        Stream stream, byte[] buffer, System.Diagnostics.Stopwatch clock, CancellationToken cancellationToken)
    {
        var left = AIHttp.TotalStreamLimit - clock.Elapsed;
        if (left <= TimeSpan.Zero)
            throw AIClientError.Transport("timed out");
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(left < AIHttp.IdleTimeout ? left : AIHttp.IdleTimeout);
        try
        {
            return await stream.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            throw AIHttp.TransportError(error);
        }
    }

    /// <summary>The deltas of <paramref name="length"/> bytes of <paramref name="buffer"/> from
    /// <paramref name="start"/> (and of the parser's end when <paramref name="finish"/>), or the scrubbed
    /// <see cref="AIClientError"/> the parser's refusal becomes, with no delta.</summary>
    private (IReadOnlyList<AIStreamDelta> Deltas, AIClientError? Error) Feed(
        AISSEParser parser, byte[] buffer, int start, int length, bool finish)
    {
        try
        {
            return (finish ? parser.Finish() : parser.Consume(buffer.AsSpan(start, length)), null);
        }
        catch (AIStreamError error)
        {
            return ([], error.Kind == AIStreamErrorKind.Provider
                ? AIClientError.Provider(Scrubbed(error.Text, _apiKey))
                : AIClientError.InvalidResponse(error.Message));
        }
    }

    /// <summary>The HTTP error of a non-2xx answer: its first <see cref="ErrorBodyLimit"/> bytes' message,
    /// scrubbed.</summary>
    private async Task<AIClientError> HttpErrorAsync(
        HttpResponseMessage response, Stream stream, CancellationToken cancellationToken)
    {
        var body = await ReadAsync(stream, ErrorBodyLimit, cancellationToken).ConfigureAwait(false);
        return AIClientError.Http((int)response.StatusCode, Scrubbed(ErrorMessage(body), _apiKey));
    }

    /// <summary>The body's first <paramref name="limit"/> bytes (or all of a shorter one).</summary>
    private static async Task<byte[]> ReadAsync(Stream stream, int limit, CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        var buffer = new byte[Math.Min(limit, 81_920)];
        while (body.Length < limit)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - body.Length)),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;
            body.Write(buffer, 0, read);
        }

        return body.ToArray();
    }

    /// <summary><c>error.message</c>, <c>error</c> (a string) or <c>message</c> of a JSON body, else the raw text,
    /// trimmed.</summary>
    internal static string ErrorMessage(byte[] body)
    {
        var message = Encoding.UTF8.GetString(body).Trim();
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            // A lone surrogate escape anywhere: JSONSerialization refuses the whole body, so it is shown as text.
            if (root.ValueKind != JsonValueKind.Object || !AISSEParser.IsValidText(root))
                return message;
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var text)
                    && text.ValueKind == JsonValueKind.String)
                {
                    return text.GetString()!;
                }

                if (error.ValueKind == JsonValueKind.String)
                    return error.GetString()!;
            }

            return root.TryGetProperty("message", out var other) && other.ValueKind == JsonValueKind.String
                ? other.GetString()!
                : message;
        }
        catch (JsonException)
        {
            return message;
        }
    }

    /// <summary><paramref name="text"/> with every occurrence of the key replaced (as written, case-sensitive; and,
    /// ignoring case, URL-escaped, JSON-escaped and with an escaped slash), then the <see cref="DisplayText.RedactSecrets"/> patterns, then cut to 500 text elements. Providers
    /// usually mask a key they echo, but a custom server may not, and its message is shown in the UI. The key is replaced
    /// before the cut, so a cut through the key never leaves its first part behind.</summary>
    internal static string Scrubbed(string text, string secret)
    {
        var clean = text;
        if (secret.Length > 0)
        {
            string json = JsonEncodedText.Encode(secret).Value;
            // Windows: escaped forms as other servers write them too: lowercase hex (%2b, \u002b) and an escaped
            // slash (PHP's \/), so the escaped forms match ignoring case.
            string[] forms = [secret, Uri.EscapeDataString(secret), json, json.Replace("/", "\\/", StringComparison.Ordinal),
                secret.Replace("/", "\\/", StringComparison.Ordinal)];
            foreach (var form in forms.Distinct(StringComparer.Ordinal).OrderByDescending(form => form.Length))
            {
                clean = clean.Replace(form, "[API key]",
                    ReferenceEquals(form, secret) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            }
        }

        return DisplayText.Capped(DisplayText.RedactSecrets(clean), MaxMessageCharacters);
    }
}
