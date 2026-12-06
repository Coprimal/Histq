// What the hosting clients, the sign-in flows and the git network code share: loading with the redirect guard, status
// mapping, `Link` paging, and the host and token checks. Ported from HostingHTTP.swift at 76522de (validatedHost and
// isUsableToken first came at 24127bc) and AzureDevOpsClient.swift at 24127bc (host). The ETag store is HostingCache,
// through IHostingAnswerCache. Decode<T> reads the Hosted* models as Swift's JSONDecoder with `.iso8601` dates does: a
// missing non-optional field, a null in one, a wrong type or a date that is not ISO 8601 with an offset fails the whole
// value. Not emulated: Swift also reads a whole number written as `1.0` or `1e2` into an Int, and rolls an
// out-of-range date field over (`02-30` is March 1st), both of which fail here; and it refuses a null inside a list,
// which System.Text.Json keeps as a null element.
//
// The redirect guard (the Mac SameOriginRedirects delegate) lives in LoadAsync: the shared client's handler never
// follows a redirect, and LoadAsync follows one only on the request's own origin (and under allowedPathPrefix when one
// is given), with the request's headers, Authorization included. A redirect anywhere else is not followed: its 3xx
// comes back as the answer, which the caller maps to an error, so the token never leaves the origin.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Histq.Core;

/// <summary>What a code host answered: the final URL, the status, the body and the headers (raw, a header's values
/// joined by <c>", "</c>, names compared case-insensitively).</summary>
public sealed class HostingResponse(Uri url, int statusCode, byte[] body, IReadOnlyDictionary<string, string> headers)
{
    public Uri Url { get; } = url;

    public int StatusCode { get; } = statusCode;

    public byte[] Body { get; } = body;

    public IReadOnlyDictionary<string, string> Headers { get; } = headers;

    /// <summary>The value of the header <paramref name="name"/>, or null.</summary>
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>A GET's answer kept with its <c>ETag</c>: the body and the paging headers a list reads (the Mac
/// <c>HostingCache.Stored</c>).</summary>
internal sealed record HostingStoredAnswer(string ETag, byte[] Body, IReadOnlyDictionary<string, string> Headers);

/// <summary>
/// An account's ETag store, as <see cref="HostingHttp.LoadAsync"/> uses it (HostingCache, task 3.3, fills it per
/// account key): what the account last read for a GET with an <c>ETag</c>, and the answer the caller gets.
/// </summary>
internal interface IHostingAnswerCache
{
    /// <summary>What the account last read for this GET with an <c>ETag</c>; null for another method or none.</summary>
    HostingStoredAnswer? Stored(HttpRequestMessage request);

    /// <summary><paramref name="answer"/> as the caller gets it: a 304 to the request that sent
    /// <paramref name="stored"/>'s <c>ETag</c> becomes a 200 with its body and paging headers; a 200 GET with an
    /// <c>ETag</c> is kept for the next one. Anything else passes unchanged.</summary>
    HostingResponse Answer(HostingResponse answer, HostingStoredAnswer? stored, HttpRequestMessage request);
}

/// <summary>What the hosting clients and the git network code share: loading with the redirect guard, status mapping,
/// <c>Link</c> paging, and the host and token checks.</summary>
public static partial class HostingHttp
{
    /// <summary>Requests at a time for the pages after the first of a list whose first page told the page count.</summary>
    internal const int PagesInFlight = 4;

    /// <summary>The most redirects one load follows; the next one fails as a transport error. (URLSession's own cap,
    /// which the Mac relies on, is not in its source.)</summary>
    internal const int MaxRedirects = 10;

    /// <summary>The longest host message an error keeps, in text elements.</summary>
    private const int MaxMessageLength = 500;

    private static readonly HashSet<int> RedirectStatuses = [301, 302, 303, 307, 308];

    /// <summary>
    /// The hosting clients' default client: every client, sign-in flow and refresher made without a client of its own
    /// reads it when it is made. Its handler follows no redirect (<see cref="LoadAsync"/> does, on the same origin
    /// only), keeps no cookie, and has no response cache (HttpClient has none), so a reload right after a write is
    /// fresh. Like URLSession, it accepts gzip, deflate and brotli bodies. Test seam: QA builds replace it once at
    /// launch, before any request (the app's hosting stub flags give a client whose handler answers in process), as
    /// <see cref="RequestObserver"/> is set; shipped builds never set it. A replacement's handler must not follow
    /// redirects either.
    /// </summary>
    public static HttpClient Client { get; set; } = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
    });

    /// <summary>
    /// Timing hook (set once at launch in debug and QA builds, before any request): called once per
    /// <see cref="LoadAsync"/>, as it ends, with the request's method, its URL (the app counts its host and keeps only
    /// its path's API words), its start and end in <see cref="NowNanoseconds"/> and the answer's HTTP status (the raw
    /// one, a 304 before the ETag store rebuilds it; 0 when none came: a transport error or a cancel). Null in shipped
    /// builds.
    /// </summary>
    public static Action<string, Uri, long, long, int>? RequestObserver { get; set; }

    /// <summary>A monotonic clock in nanoseconds, the time base of <see cref="RequestObserver"/>.</summary>
    public static long NowNanoseconds() =>
        (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000_000 / Stopwatch.Frequency);

    /// <summary>
    /// Sends <paramref name="request"/> (never the message itself: a copy per hop, so the caller may send it again)
    /// through <paramref name="client"/>, whose handler must not follow redirects (<see cref="Client"/>'s does not), and
    /// follows a 301, 302, 303, 307 or 308 itself: only to the request's own origin and, with
    /// <paramref name="allowedPathPrefix"/> (a percent-encoded path such as <c>/gitlab/api/v4</c>), only to a path under
    /// it (<see cref="IsPath"/>), so a host under a relative root never sends the token elsewhere on its origin. A
    /// followed redirect keeps the request's headers, <c>Authorization</c> included; one that is not followed comes back
    /// as the answer (its 3xx), which the caller maps to an error. 307 and 308 keep the method and body; 303, and 301
    /// or 302 after a POST, become a GET without a body. With <paramref name="cacheKey"/> (an account's ETag store), a
    /// GET that account read before with an <c>ETag</c> sends it as <c>If-None-Match</c>, and a 304 comes back as a 200
    /// with the body and paging headers read then; the timing hook still sees the 304. Throws
    /// <see cref="HostingError"/> <see cref="HostingErrorKind.Transport"/> (a short code, never the URL or a header)
    /// when no answer came, and the caller's cancellation as is.
    /// </summary>
    internal static async Task<HostingResponse> LoadAsync(
        HttpRequestMessage request, HttpClient client, string? allowedPathPrefix = null,
        IHostingAnswerCache? cacheKey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(client);
        if (request.RequestUri is not { IsAbsoluteUri: true } url)
            throw new ArgumentException("The request needs an absolute URL.", nameof(request));

        var stored = cacheKey?.Stored(request);
        var answer = await ObservedAsync(request, url, client, allowedPathPrefix, stored?.ETag, cancellationToken)
            .ConfigureAwait(false);
        return cacheKey is null ? answer : cacheKey.Answer(answer, stored, request);
    }

    /// <summary><see cref="SendAsync"/> through the timing hook, when one is set.</summary>
    private static async Task<HostingResponse> ObservedAsync(
        HttpRequestMessage request, Uri url, HttpClient client, string? allowedPathPrefix, string? etag,
        CancellationToken cancellationToken)
    {
        if (RequestObserver is not { } observer)
            return await SendAsync(request, url, client, allowedPathPrefix, etag, cancellationToken).ConfigureAwait(false);

        var start = NowNanoseconds();
        var status = 0;
        try
        {
            var answer = await SendAsync(request, url, client, allowedPathPrefix, etag, cancellationToken)
                .ConfigureAwait(false);
            status = answer.StatusCode;
            return answer;
        }
        finally
        {
            observer(request.Method.Method, url, start, NowNanoseconds(), status);
        }
    }

    /// <summary><see cref="LoadAsync"/>'s request and its redirects, without the timing hook or the ETag store.</summary>
    private static async Task<HostingResponse> SendAsync(
        HttpRequestMessage request, Uri origin, HttpClient client, string? allowedPathPrefix, string? etag,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var method = request.Method;
        var url = origin;
        for (var redirects = 0; ; redirects++)
        {
            using var hop = Copy(request, method, url, method == request.Method ? body : null, etag);
            var answer = await ReceiveAsync(hop, client, cancellationToken).ConfigureAwait(false);
            if (!RedirectStatuses.Contains(answer.StatusCode)
                || answer.Header("Location") is not { } location
                || !Uri.TryCreate(url, location, out var target)
                || !IsSameOrigin(origin, target)
                || (allowedPathPrefix is not null && !IsPath(target, allowedPathPrefix)))
            {
                return answer;
            }

            if (redirects == MaxRedirects)
                throw HostingError.Transport("too many redirects");
            method = RedirectMethod(method, answer.StatusCode);
            url = target;
        }
    }

    /// <summary>The method a redirect's request uses: GET after a 303 (but for HEAD), and after a 301 or 302 to a
    /// POST, as browsers and URLSession do; the same otherwise.</summary>
    private static HttpMethod RedirectMethod(HttpMethod method, int status) =>
        (status == 303 && method != HttpMethod.Head) || (status is 301 or 302 && method == HttpMethod.Post)
            ? HttpMethod.Get
            : method;

    /// <summary>A new message for one hop: <paramref name="request"/>'s headers and version, <paramref name="body"/>
    /// with its content headers, and <c>If-None-Match</c> set to <paramref name="etag"/> when there is one.</summary>
    private static HttpRequestMessage Copy(
        HttpRequestMessage request, HttpMethod method, Uri url, byte[]? body, string? etag)
    {
        var copy = new HttpRequestMessage(method, url)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy,
        };
        foreach (var header in request.Headers.NonValidated)
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        if (etag is not null)
        {
            copy.Headers.Remove("If-None-Match");
            copy.Headers.TryAddWithoutValidation("If-None-Match", etag);
        }

        if (body is not null && request.Content is not null)
        {
            copy.Content = new ByteArrayContent(body);
            foreach (var header in request.Content.Headers.NonValidated)
            {
                if (!string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    copy.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return copy;
    }

    /// <summary>One hop's answer, its body read whole. A failure without an answer is a transport error with a short
    /// code: never the exception's message, which can hold the URL.</summary>
    private static async Task<HostingResponse> ReceiveAsync(
        HttpRequestMessage hop, HttpClient client, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.SendAsync(hop, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            var data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers.NonValidated)
                Add(headers, header.Key, header.Value);
            foreach (var header in response.Content.Headers.NonValidated)
                Add(headers, header.Key, header.Value);
            return new HostingResponse(hop.RequestUri!, (int)response.StatusCode, data, headers);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw HostingError.Transport("timed out");
        }
        catch (HttpRequestException error)
        {
            throw HostingError.Transport($"HTTP error {error.HttpRequestError}");
        }
        catch (IOException)
        {
            throw HostingError.Transport("HTTP error IO");
        }
    }

    private static void Add(Dictionary<string, string> headers, string name, IEnumerable<string> values)
    {
        var value = string.Join(", ", values);
        headers[name] = headers.TryGetValue(name, out var before) ? $"{before}, {value}" : value;
    }

    /// <summary>
    /// The error of a non-2xx answer. 401 is auth; a 403 or 429 is the primary rate limit with
    /// <c>X-RateLimit-Remaining: 0</c>, a secondary one with <c>Retry-After</c>, a 429 or GitHub's "secondary rate
    /// limit" message, and otherwise a plain refusal; 404 not found, 422 refused fields, any other status as is. The
    /// host's message is redacted, then cut to 500 text elements.
    /// </summary>
    internal static HostingError Error(HostingResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var text = BodyMessage(response.Body);
        var message = DisplayText.Capped(DisplayText.RedactSecrets(text), MaxMessageLength);
        var status = response.StatusCode;
        switch (status)
        {
            case 401:
                return HostingError.Unauthorized();
            case 403 or 429:
                if (response.Header("X-RateLimit-Remaining") == "0")
                {
                    var reset = ParseDouble(response.Header("X-RateLimit-Reset"));
                    return HostingError.RateLimited(reset is { } seconds ? DateFromUnixSeconds(seconds) : null);
                }

                if (ParseInt(response.Header("Retry-After")) is { } retry)
                    return HostingError.SecondaryRateLimited(retry);
                if (status == 429 || message.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase))
                    return HostingError.SecondaryRateLimited(null);
                return HostingError.Forbidden(message);
            case 404:
                return HostingError.NotFound();
            case 422:
                return HostingError.ValidationFailed(message);
            default:
                return HostingError.Http(status, message);
        }
    }

    /// <summary>
    /// How the Hosted* models are read and written (Swift's <c>JSONDecoder</c>/<c>JSONEncoder</c> with
    /// <c>.iso8601</c> dates): a required member must be there and a non-nullable one must not be null, a null optional
    /// is not written, and dates are ISO 8601 with <c>Z</c> or an offset (written in UTC, whole seconds). Names are
    /// matched exactly; unknown ones are skipped.
    /// </summary>
    internal static JsonSerializerOptions JsonOptions { get; } = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new Iso8601DateConverter() },
    };

    /// <summary>
    /// <paramref name="data"/> read as <typeparamref name="T"/> (<see cref="JsonOptions"/>). Any failure, a top-level
    /// <c>null</c> included, throws <see cref="HostingError"/> <see cref="HostingErrorKind.InvalidResponse"/>
    /// "unexpected JSON for &lt;T&gt;", with T as Swift prints it (<c>HostedUser</c>, <c>Array&lt;HostedLabel&gt;</c>):
    /// never the parser's own text, which can quote the body.
    /// </summary>
    internal static T Decode<T>(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        try
        {
            var value = JsonSerializer.Deserialize<T>(data, JsonOptions);
            if (value is not null)
                return value;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException)
        {
        }

        throw HostingError.InvalidResponse($"unexpected JSON for {SwiftTypeName(typeof(T))}");
    }

    /// <summary><paramref name="type"/> as Swift's <c>"\(T.self)"</c> prints the type it maps to: a list is
    /// <c>Array&lt;...&gt;</c>, a set <c>Set&lt;...&gt;</c>, a dictionary <c>Dictionary&lt;K, V&gt;</c>, a nullable
    /// value <c>Optional&lt;...&gt;</c>, the integers <c>Int</c>, and any other type its own name (a nested type's
    /// without its parent's, as Swift prints it).</summary>
    internal static string SwiftTypeName(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return $"Optional<{SwiftTypeName(underlying)}>";
        if (type.IsArray)
            return $"Array<{SwiftTypeName(type.GetElementType()!)}>";
        if (type == typeof(int) || type == typeof(long))
            return "Int";
        if (type == typeof(string))
            return "String";
        if (type == typeof(bool))
            return "Bool";
        if (type == typeof(double))
            return "Double";
        if (!type.IsGenericType)
            return type.Name;

        var definition = type.GetGenericTypeDefinition();
        var arguments = type.GetGenericArguments().Select(SwiftTypeName).ToArray();
        if (definition == typeof(List<>) || definition == typeof(IReadOnlyList<>) || definition == typeof(IList<>)
            || definition == typeof(IEnumerable<>) || definition == typeof(ICollection<>)
            || definition == typeof(IReadOnlyCollection<>))
        {
            return $"Array<{arguments[0]}>";
        }

        if (definition == typeof(HashSet<>) || definition == typeof(ISet<>) || definition == typeof(IReadOnlySet<>))
            return $"Set<{arguments[0]}>";
        if (definition == typeof(Dictionary<,>) || definition == typeof(IDictionary<,>)
            || definition == typeof(IReadOnlyDictionary<,>))
        {
            return $"Dictionary<{arguments[0]}, {arguments[1]}>";
        }

        var name = type.Name;
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        return $"{(tick < 0 ? name : name[..tick])}<{string.Join(", ", arguments)}>";
    }

    /// <summary>
    /// Dates as Swift's <c>.iso8601</c> strategy reads them: <c>YYYY-MM-DDTHH:MM:SS</c>, optional fractional seconds,
    /// then <c>Z</c> or an offset (<c>+02:00</c> or <c>+0200</c>); anything else (no offset, a space or a lowercase
    /// <c>t</c>, an impossible date) fails. Written in UTC with whole seconds and <c>Z</c>, as Swift writes them.
    /// </summary>
    private sealed partial class Iso8601DateConverter : JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String || reader.GetString() is not { } text
                || InternetDateTime().Match(text) is not { Success: true } match)
            {
                throw new JsonException("not an ISO 8601 date");
            }

            var fraction = match.Groups["fraction"].Value;
            var zone = match.Groups["zone"].Value;
            var normalized = match.Groups["date"].Value
                + (fraction.Length == 0 ? "" : "." + fraction[..Math.Min(fraction.Length, 7)].PadRight(7, '0'))
                + (zone == "Z" ? "+00:00" : zone.Length == 5 ? $"{zone[..3]}:{zone[3..]}" : zone);
            var format = fraction.Length == 0 ? "yyyy-MM-dd'T'HH:mm:sszzz" : "yyyy-MM-dd'T'HH:mm:ss.fffffffzzz";
            return DateTimeOffset.TryParseExact(
                normalized, format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date
                : throw new JsonException("not an ISO 8601 date");
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

        [GeneratedRegex(
            @"^(?<date>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})(?:\.(?<fraction>[0-9]+))?(?<zone>Z|[+-][0-9]{2}:?[0-9]{2})\z",
            RegexOptions.CultureInvariant)]
        private static partial Regex InternetDateTime();
    }

    /// <summary>An error body's <c>message</c> when it is a string, else <see cref="OtherMessage"/>.</summary>
    private static string BodyMessage(byte[] data)
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            var body = document.RootElement;
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String)
            {
                return message.GetString() ?? "";
            }

            return OtherMessage(body);
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>
    /// The message of an error body whose <c>message</c> is not a string (GitLab): an object's fields as
    /// <c>field: msg1, msg2</c> (sorted, joined by <c>; </c>), an array's strings, else the <c>message</c> of an
    /// <c>error</c> object (Bitbucket Cloud), <c>error_description</c>, <c>error</c>, or the first <c>message</c> of an
    /// <c>errors</c> array (Bitbucket Data Center); empty otherwise.
    /// </summary>
    private static string OtherMessage(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return "";

        static string? Text(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Array => string.Join(
                ", ",
                value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString())),
            _ => null,
        };

        var hasMessage = body.TryGetProperty("message", out var message);
        if (hasMessage && message.ValueKind == JsonValueKind.Object)
        {
            return string.Join(
                "; ",
                message.EnumerateObject()
                    .OrderBy(field => field.Name, StringComparer.Ordinal)
                    .Select(field => Text(field.Value) is { } text ? $"{field.Name}: {text}" : null)
                    .OfType<string>());
        }

        if (hasMessage && Text(message) is { } plain)
            return plain;
        if (body.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("message", out var errorMessage) && errorMessage.ValueKind == JsonValueKind.String)
        {
            return errorMessage.GetString() ?? "";
        }

        if (body.TryGetProperty("error_description", out var description) && description.ValueKind == JsonValueKind.String)
            return description.GetString() ?? "";
        if (body.TryGetProperty("error", out var code) && code.ValueKind == JsonValueKind.String)
            return code.GetString() ?? "";
        if (body.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
            && errors.EnumerateArray().All(item => item.ValueKind == JsonValueKind.Object)
            && errors.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } first
            && first.TryGetProperty("message", out var firstMessage) && firstMessage.ValueKind == JsonValueKind.String)
        {
            return firstMessage.GetString() ?? "";
        }

        return "";
    }

    /// <summary>A whole number as Swift's <c>Int(String)</c> reads it: ASCII digits with an optional sign, nothing
    /// else.</summary>
    private static int? ParseInt(string? text) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static double? ParseDouble(string? text) =>
        double.TryParse(
            text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;

    /// <summary>The instant <paramref name="seconds"/> after 1970-01-01 UTC; null when it cannot be one.</summary>
    private static DateTimeOffset? DateFromUnixSeconds(double seconds)
    {
        var milliseconds = seconds * 1000;
        const double Min = -62_135_596_800_000; // 0001-01-01
        const double Max = 253_402_300_799_999; // 9999-12-31
        return milliseconds is >= Min and <= Max ? DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds) : null;
    }

    /// <summary>The <c>rel="next"</c> URL of a <c>Link</c> header (<c>&lt;url&gt;; rel="next", &lt;url&gt;;
    /// rel="last"</c>), as written: possibly relative or on another origin, which the caller refuses
    /// (<see cref="IsSameOrigin"/>).</summary>
    internal static Uri? NextLink(string? header) => Link(header, "next");

    /// <summary>The page count a <c>Link</c> header's <c>rel="last"</c> URL tells (its <c>page</c> query, a whole number
    /// above 0), when that URL is on <paramref name="origin"/>'s origin and, with <paramref name="allowedPathPrefix"/>,
    /// under that path (<see cref="IsPath"/>), as a followed <c>next</c> must be; null otherwise. The URL itself is
    /// never loaded.</summary>
    internal static int? LastPage(string? header, Uri origin, string? allowedPathPrefix = null)
    {
        if (Link(header, "last") is not { } last || !IsSameOrigin(last, origin)
            || (allowedPathPrefix is not null && !IsPath(last, allowedPathPrefix)))
        {
            return null;
        }

        var value = QueryItems(last).FirstOrDefault(item => string.Equals(item.Name, "page", StringComparison.Ordinal)).Value;
        return ParseInt(value) is { } page && page > 0 ? page : null;
    }

    /// <summary><paramref name="url"/> with its <c>page</c> query set to <paramref name="page"/> (every <c>page</c>
    /// item dropped, the new one last), its other query items kept as encoded; null for a relative URL.</summary>
    internal static Uri? PageUrl(Uri url, int page)
    {
        if (!url.IsAbsoluteUri)
            return null;
        var query = url.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        var items = query.Length == 0
            ? []
            : query.Split('&').Where(item => !string.Equals(item.Split('=', 2)[0], "page", StringComparison.Ordinal));
        var text = url.GetLeftPart(UriPartial.Path) + "?"
            + string.Join("&", items.Append(string.Create(CultureInfo.InvariantCulture, $"page={page}")))
            + url.Fragment;
        return Uri.TryCreate(text, UriKind.Absolute, out var result) ? result : null;
    }

    /// <summary>
    /// Pages 2...<paramref name="last"/> of the page-numbered list whose page 1 <paramref name="first"/> asked, in page
    /// order: each URL is <paramref name="first"/> with only <c>page</c> changed (<see cref="PageUrl"/>, never a link the
    /// host sent), at most <see cref="PagesInFlight"/> requests at a time, a new one starting as one ends. The first
    /// failure cancels the others and is thrown. Empty when <paramref name="last"/> is below 2.
    /// </summary>
    internal static async Task<IReadOnlyList<HostingResponse>> LaterPagesAsync(
        Uri first, int last, Func<Uri, CancellationToken, Task<HostingResponse>> load,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(load);
        if (last < 2)
            return [];
        var urls = Enumerable.Range(2, last - 1).Select(page => PageUrl(first, page)).OfType<Uri>().ToArray();
        var answers = new HostingResponse[urls.Length];
        var options = new ParallelOptions { MaxDegreeOfParallelism = PagesInFlight, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(
            Enumerable.Range(0, urls.Length), options,
            async (index, token) => answers[index] = await load(urls[index], token).ConfigureAwait(false))
            .ConfigureAwait(false);
        return answers;
    }

    /// <summary>The URL of a <c>Link</c> header's first link whose <c>rel</c> names <paramref name="rel"/> (null when
    /// that link's URL does not parse).</summary>
    private static Uri? Link(string? header, string rel)
    {
        if (header is null)
            return null;
        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = part.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(field => field.Trim()).ToArray();
            if (fields.Length == 0 || fields[0] is not ['<', .., '>'] target)
                continue;
            var matches = fields.Skip(1).Any(field =>
            {
                var pair = field.Split('=', 2, StringSplitOptions.RemoveEmptyEntries).Select(item => item.Trim()).ToArray();
                return pair.Length == 2 && string.Equals(pair[0], "rel", StringComparison.OrdinalIgnoreCase)
                    && pair[1].Trim('"').Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(rel, StringComparer.Ordinal);
            });
            if (matches)
                return Uri.TryCreate(target[1..^1], UriKind.RelativeOrAbsolute, out var url) ? url : null;
        }

        return null;
    }

    /// <summary>The query items of <paramref name="url"/>, names and values percent-decoded; a value is null for an
    /// item without <c>=</c>.</summary>
    private static IEnumerable<(string Name, string? Value)> QueryItems(Uri url)
    {
        var query = url.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        if (query.Length == 0)
            yield break;
        foreach (var item in query.Split('&'))
        {
            var pair = item.Split('=', 2);
            yield return (Uri.UnescapeDataString(pair[0]), pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : null);
        }
    }

    /// <summary>
    /// <paramref name="host"/> lower-cased when it is a DNS name (ASCII letters, digits, <c>.</c>, <c>_</c> and
    /// <c>-</c>, 1 to 253 characters, not starting with <c>.</c> or <c>-</c>) with an optional <c>:port</c> of ASCII
    /// digits in 1...65535; null otherwise. The strict set keeps it safe in a URL and in a git config key
    /// (<c>credential.https://&lt;host&gt;.helper</c>), where <c>*</c> would be a wildcard and <c>/</c> or <c>@</c>
    /// would change the URL.
    /// </summary>
    public static string? ValidatedHost(string host)
    {
        var colon = host.IndexOf(':', StringComparison.Ordinal);
        var name = colon < 0 ? host : host[..colon];
        var nameOK = name.Length is > 0 and <= 253 && name[0] != '.' && name[0] != '-'
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
        if (!nameOK)
        {
            return null;
        }

        if (colon >= 0)
        {
            var port = host[(colon + 1)..];
            if (port.Length == 0 || !port.All(char.IsAsciiDigit) || !int.TryParse(port, out var number) || number is < 1 or > 65535)
            {
                return null;
            }
        }

        return host.ToLowerInvariant();
    }

    /// <summary>
    /// Whether a code host's <paramref name="url"/> (a repository's <c>clone_url</c>) may be cloned as an account on
    /// <paramref name="host"/> (the account's host, its web host: <c>github.com</c>, never the API's): both parsers must
    /// agree. System.Uri reads it as absolute <c>https</c> with no userinfo and its IDN-normalised host and port equal to
    /// <paramref name="host"/> once validated (<see cref="ValidatedHost"/>, a default port counts as none); and the raw
    /// text is <c>https://&lt;host&gt;/...</c> as git reads it (<see cref="GitInvocation.IsTokenUrl"/>: printable ASCII,
    /// the authority up to the first <c>/</c>, no userinfo). A non-ASCII host is refused, as ValidatedHost refuses it.
    /// Windows-only (the Mac clones the API's <c>clone_url</c> as is).
    /// </summary>
    public static bool IsHttpsUrlOnHost(string url, string host)
    {
        if (ValidatedHost(host) is not { } expected || !GitInvocation.IsTokenUrl(url, expected)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0)
        {
            return false;
        }

        var authority = uri.IsDefaultPort ? uri.IdnHost : $"{uri.IdnHost}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";
        return ValidatedHost(authority) == expected;
    }

    /// <summary>
    /// Printable ASCII without spaces or backslashes, and not empty: a newline would end the HTTP header (or a
    /// credential helper's line), and an <c>echo</c> that expands backslashes could print <c>\n</c> as one. GitHub
    /// tokens have neither.
    /// </summary>
    public static bool IsUsableToken(string token) =>
        token.Length > 0 && token.All(c => c is >= '!' and <= '~' and not '\\');

    /// <summary>Whether both URLs are absolute with the same scheme, host and port (a default port counts as
    /// given).</summary>
    internal static bool IsSameOrigin(Uri a, Uri b) =>
        a.IsAbsoluteUri && b.IsAbsoluteUri && string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    /// <summary>
    /// Whether <paramref name="url"/>'s path (as sent, percent-encoded) is <paramref name="prefix"/> (percent-encoded)
    /// plus whole segments, none of them, nor any <c>/</c>-separated part of one percent-decoded, <c>.</c> or
    /// <c>..</c>, so <c>/api/v4evil</c>, <c>/api/v4/../x</c> or <c>/api/v4/..%2Fx</c> is not under <c>/api/v4</c> (an
    /// encoded project path such as <c>group%2Fproj</c> is).
    /// </summary>
    internal static bool IsPath(Uri url, string prefix)
    {
        var bases = prefix.Split('/');
        var path = url.AbsolutePath.Split('/');
        if (path.Length < bases.Length || !path.AsSpan(0, bases.Length).SequenceEqual(bases))
            return false;
        return !path.Skip(bases.Length).Any(segment =>
            Uri.UnescapeDataString(segment).Split('/').Any(part => part is "." or ".."));
    }
}

/// <summary>
/// Azure DevOps Services (<c>dev.azure.com</c>). Only its host for now, for the git network code; the hosting milestone
/// (M8) replaces this with the full client, keeping <see cref="Host"/>.
/// </summary>
public static class AzureDevOpsClient
{
    /// <summary>The host of every Azure DevOps Services account and of its API.</summary>
    public const string Host = "dev.azure.com";
}
