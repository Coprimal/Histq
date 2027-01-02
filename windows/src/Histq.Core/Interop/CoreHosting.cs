// The app as the host of the ops on code hosts (HOSTING in core/histq-ffi/include/histq_core.h): it sends one request at a
// time, gives a token, waits, reads and saves the tokens of a sign-in, and starts a load that several callers share. Which
// URL may get a token, redirects, pages and the texts of errors are the core's. The Swift side is HistqCore's
// Interop/CoreHosting.swift.
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Histq.Core;

/// <summary>What the core asks for, by its only key. A byte field is its offset and length.</summary>
internal sealed record CoreRequest(
    Dictionary<string, string>? LogLayout = null, CoreRequest.Process? ProcessStarted = null,
    CoreRequest.HttpHop? Http = null, CoreRequest.AskedToken? Token = null, CoreRequest.Pause? Wait = null,
    CoreRequest.SharedLoad? StartLoad = null, Dictionary<string, string>? Now = null, CoreRequest.Stored? StoreRead = null,
    CoreRequest.Save? StoreWrite = null, CoreRequest.Renewal? Renew = null)
{
    public sealed record Process(int Pid);

    /// <param name="Headers">Name and value of each.</param>
    public sealed record HttpHop(
        ulong Load, string Method, string Url, string Origin, string[][] Headers, int[]? Authorization = null,
        int[]? Body = null);

    public sealed record AskedToken(int[]? Rejected = null);

    public sealed record Pause(long Milliseconds);

    public sealed record SharedLoad(ulong Load);

    public sealed record Stored(string Key);

    public sealed record Save(string Key, Pair Pair);

    /// <summary>The <c>PAIR</c> of histq_core.h.</summary>
    /// <param name="ExpiresAt">In milliseconds since 1970.</param>
    public sealed record Pair(int[] AccessToken, int[]? RefreshToken = null, long? ExpiresAt = null);

    public sealed record Renewal(string Key, int[] RefreshToken);
}

/// <summary>Makes the byte section of a message.</summary>
internal sealed class ByteSection
{
    private readonly MemoryStream _bytes = new();

    /// <summary>Adds <paramref name="text"/> and gives its offset and length.</summary>
    public int[] Add(string text) => Add(Encoding.UTF8.GetBytes(text));

    /// <inheritdoc cref="Add(string)"/>
    public int[] Add(byte[] part)
    {
        var start = (int)_bytes.Length;
        _bytes.Write(part);
        return [start, part.Length];
    }

    public byte[] ToArray() => _bytes.ToArray();
}

/// <summary>What a client or a sign-in gives its ops. Each load that they share keeps it alive.</summary>
/// <param name="sleep">The wait between two requests, <see cref="Task.Delay(TimeSpan, CancellationToken)"/> when
/// null.</param>
/// <param name="token">The account's token, null for none. It gets the one that the code host has just refused.</param>
/// <param name="handle">What the shared loads belong to.</param>
/// <param name="accounts">What an <see cref="OAuthRefresher"/> was made with.</param>
internal sealed class CoreHosting(
    HttpClient client, Func<TimeSpan, CancellationToken, Task>? sleep = null,
    Func<string?, CancellationToken, Task<string?>>? token = null, CoreHandle? handle = null,
    CoreHosting.Accounts? accounts = null)
{
    internal sealed record Accounts(
        IOAuthStore Store, Func<string, string, Task<DeviceFlow.Token>> Refresh, Func<DateTimeOffset> Now);

    /// <summary>A caller that waits for a shared load gets its error from another op, maybe much later.</summary>
    private const int KeptErrors = 64;

    private readonly Func<TimeSpan, CancellationToken, Task> _sleep = sleep ?? Task.Delay;

    private readonly Lock _gate = new();

    /// <summary>What was thrown here, oldest first: the core knows each by its number.</summary>
    private readonly Queue<(ulong Id, Exception Error)> _errors = new();

    private ulong _lastError;

    /// <summary>Start and last answer of each request with its redirects, for
    /// <see cref="HostingHttp.RequestObserver"/>.</summary>
    private readonly Dictionary<ulong, (long Start, long? End)> _times = [];

    // Ops

    /// <summary><see cref="NativeCore.RunAsync(CoreMessage, CancellationToken, Action{CoreView}, Action{CoreView}, CoreHosting)"/>
    /// with this host. <paramref name="ownError"/> makes an error of the op's own kinds; the others are the same for
    /// all.</summary>
    public async Task<CoreMessage> RunAsync(
        CoreMessage request, CancellationToken ct, Func<CoreException, Exception?>? ownError = null)
    {
        try
        {
            return await NativeCore.RunAsync(request, ct, Observe, hosting: this).ConfigureAwait(false);
        }
        catch (CoreException error)
        {
            ExceptionDispatchInfo.Throw(ownError?.Invoke(error) ?? ErrorOf(error));
            return null!;
        }
    }

    /// <summary><see cref="NativeCore.WriteAsync"/> with this host, as <see cref="RunAsync"/>.</summary>
    public async Task<CoreMessage> WriteAsync(
        CoreMessage request, CancellationToken ct, Func<CoreException, Exception?>? ownError = null)
    {
        try
        {
            return await NativeCore.WriteAsync(request, ct, Observe, hosting: this).ConfigureAwait(false);
        }
        catch (CoreException error)
        {
            ExceptionDispatchInfo.Throw(ownError?.Invoke(error) ?? ErrorOf(error));
            return null!;
        }
    }

    /// <summary>The error of an op that is none of its own kinds.</summary>
    public Exception ErrorOf(CoreException error)
    {
        switch (error.Kind)
        {
            case "host_error":
                var native = error.Fields<NativeError>();
                lock (_gate)
                {
                    foreach (var (id, kept) in _errors)
                    {
                        if (id == native.Id)
                            return kept;
                    }
                }

                return HostingError.Transport(native.Text);
            case "hosting_failed" when HostingFailure(error.Fields<HostingFields>()) is { } failure:
                return failure;
            default:
                // A panic, or no thread left.
                return HostingError.Transport(error.Kind);
        }
    }

    /// <summary>Reports a request that ended, before the op does.</summary>
    private void Observe(CoreView item)
    {
        if (HostingHttp.RequestObserver is not { } observer)
            return;
        var loaded = item.Decode<LoadedItem>().Loaded;
        (long Start, long? End) times;
        lock (_gate)
        {
            // None for one that the core did not send.
            if (!_times.Remove(loaded.Load, out times))
                return;
        }

        observer(
            loaded.Method, new Uri(loaded.Url), times.Start, times.End ?? HostingHttp.NowNanoseconds(), loaded.Status);
    }

    // Answers

    /// <summary>Whether <see cref="AnswerAsync"/> has an answer to <paramref name="request"/>.</summary>
    public bool CanAnswer(CoreRequest request) =>
        request.Http is not null || request.Wait is not null || (request.Token is not null && token is not null)
        || (accounts is not null
            && (request.Now ?? request.StoreRead ?? request.StoreWrite ?? (object?)request.Renew) is not null);

    /// <summary>The answer to <paramref name="request"/>, whose byte section is <paramref name="bytes"/>, or why there is
    /// none. It throws nothing.</summary>
    public async Task<(bool IsAnswer, CoreMessage Message)> AnswerAsync(
        CoreRequest request, byte[] bytes, CancellationToken ct)
    {
        try
        {
            if (request.Http is { } http)
                return (true, await SendAsync(http, bytes, ct).ConfigureAwait(false));
            if (request.Wait is { } wait)
            {
                await _sleep(TimeSpan.FromMilliseconds(wait.Milliseconds), ct).ConfigureAwait(false);
                return (true, CoreMessage.Of(new { }));
            }

            if (request.Token is null)
                return (true, await AnswerAsync(request, bytes, accounts!).ConfigureAwait(false));
            var rejected = request.Token.Rejected is { } span ? Encoding.UTF8.GetString(Part(bytes, span)) : null;
            var value = await token!(rejected, ct).ConfigureAwait(false);
            var data = value is null ? null : Encoding.UTF8.GetBytes(value);
            // A dictionary writes its null, which says that the account has no token.
            return (true, CoreMessage.Of(
                new Dictionary<string, int[]?> { ["token"] = data is null ? null : [0, data.Length] }, data));
        }
        catch (Exception error)
        {
            return (false, Keep(error));
        }
    }

    /// <summary>What only a refresher asks.</summary>
    private static async Task<CoreMessage> AnswerAsync(CoreRequest request, byte[] bytes, Accounts accounts)
    {
        string Text(int[] span) => Encoding.UTF8.GetString(Part(bytes, span));
        if (request.StoreRead is { } read)
        {
            var section = new ByteSection();
            // Dictionaries write their nulls, which say what the account does not have.
            var pair = await accounts.Store.ReadAsync(read.Key).ConfigureAwait(false) is { } stored
                ? new Dictionary<string, object?>
                {
                    ["access_token"] = section.Add(stored.AccessToken),
                    ["refresh_token"] = stored.RefreshToken is { } refresh ? section.Add(refresh) : null,
                    ["expires_at"] = stored.ExpiresAt?.ToUnixTimeMilliseconds(),
                }
                : null;
            return CoreMessage.Of(new Dictionary<string, object?> { ["pair"] = pair }, section.ToArray());
        }

        if (request.StoreWrite is { Pair: var tokens } write)
        {
            await accounts.Store.WriteAsync(
                new OAuthRefresher.TokenPair(
                    Text(tokens.AccessToken), tokens.RefreshToken is { } refresh ? Text(refresh) : null,
                    tokens.ExpiresAt is { } time ? DateTimeOffset.FromUnixTimeMilliseconds(time) : null),
                write.Key).ConfigureAwait(false);
            return CoreMessage.Of(new { });
        }

        return request.Renew is { } renew
            ? (await accounts.Refresh(renew.Key, Text(renew.RefreshToken)).ConfigureAwait(false)).ToMessage()
            : CoreMessage.Of(new { now = accounts.Now().ToUnixTimeMilliseconds() });
    }

    /// <summary>Starts the shared load as an op of its own, which nobody cancels and which keeps this object until it has
    /// ended. Gives the reason when it could not.</summary>
    public CoreMessage? Start(CoreRequest.SharedLoad load)
    {
        if (handle is null)
            return NativeCore.NoHost;
        CoreHandle.Use open;
        try
        {
            open = Open(handle);
        }
        catch (HostingError error)
        {
            // All who wait for the load get it.
            return Keep(error);
        }

        return NativeCore.StartAlone(
            CoreMessage.Request("hosting.load", new { handle = open.Id, load = load.Load }), Observe, this,
            onEnd: open.Dispose);
    }

    /// <summary><see cref="CoreHandle.Open"/> for an op of a client. One that was disposed gives an error that every caller
    /// of a client expects.</summary>
    public static CoreHandle.Use Open(CoreHandle handle)
    {
        try
        {
            return handle.Open();
        }
        catch (ObjectDisposedException)
        {
            throw HostingError.Transport("the client is closed");
        }
    }

    /// <summary>The answer that stands for <paramref name="error"/>, which <see cref="ErrorOf"/> finds again.</summary>
    private CoreMessage Keep(Exception error)
    {
        ulong id;
        lock (_gate)
        {
            id = ++_lastError;
            _errors.Enqueue((id, error));
            if (_errors.Count > KeptErrors)
                _errors.Dequeue();
        }

        if (error is HostingError hosting)
        {
            return CoreMessage.Error("host_error", new
            {
                id, @class = "hosting", kind = KindNames[(int)hosting.Kind], status = hosting.Status,
                text = hosting.Text ?? "",
            });
        }

        // Not its message, which could quote anything.
        return CoreMessage.Error("host_error", new
        {
            id, @class = error is OperationCanceledException ? "cancelled" : "other", text = error.GetType().Name,
        });
    }

    /// <summary>One request, without its redirects.</summary>
    private async Task<CoreMessage> SendAsync(CoreRequest.HttpHop request, byte[] bytes, CancellationToken ct)
    {
        // The core has checked the URL. This is a second look, with the parser that decides where the request goes.
        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var url)
            || !Uri.TryCreate(request.Origin, UriKind.Absolute, out var origin)
            || url.Scheme != Uri.UriSchemeHttps || !HostingHttp.IsSameOrigin(url, origin))
        {
            throw HostingError.InvalidResponse("a URL on another host");
        }

        using var hop = new HttpRequestMessage(new HttpMethod(request.Method), url);
        if (request.Body is { } body)
            hop.Content = new ByteArrayContent(Part(bytes, body).ToArray());
        foreach (var header in request.Headers)
        {
            // .NET keeps the headers of the body apart.
            if (!hop.Headers.TryAddWithoutValidation(header[0], header[1]))
                hop.Content?.Headers.TryAddWithoutValidation(header[0], header[1]);
        }

        if (request.Authorization is { } authorization)
            hop.Headers.TryAddWithoutValidation("Authorization", Encoding.UTF8.GetString(Part(bytes, authorization)));

        if (HostingHttp.RequestObserver is not null)
        {
            var start = HostingHttp.NowNanoseconds();
            lock (_gate)
                _times[request.Load] = (_times.TryGetValue(request.Load, out var before) ? before.Start : start, null);
        }

        try
        {
            using var response = await client.SendAsync(hop, HttpCompletionOption.ResponseContentRead, ct)
                .ConfigureAwait(false);
            var data = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var headers = Pairs(response.Headers).Concat(Pairs(response.Content.Headers)).ToArray();
            var location = headers
                .FirstOrDefault(header => header[0].Equals("Location", StringComparison.OrdinalIgnoreCase))?[1];
            // Only told: the core decides, and asks for that URL itself.
            var redirect = location is not null && Uri.TryCreate(url, location, out var target) ? target.AbsoluteUri : null;
            return CoreMessage.Of(new { status = (int)response.StatusCode, headers, redirect }, data);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw HostingError.Transport("timed out");
        }
        catch (HttpRequestException error)
        {
            // Never the message, which can hold the URL.
            throw HostingError.Transport($"HTTP error {error.HttpRequestError}");
        }
        catch (IOException)
        {
            throw HostingError.Transport("HTTP error IO");
        }
        finally
        {
            lock (_gate)
            {
                // Not for one that Observe has already reported, after a cancel.
                if (_times.TryGetValue(request.Load, out var times))
                    _times[request.Load] = (times.Start, HostingHttp.NowNanoseconds());
            }
        }
    }

    private static IEnumerable<string[]> Pairs(HttpHeaders headers) =>
        headers.NonValidated.Select(header => new[] { header.Key, string.Join(", ", header.Value) });

    private static ReadOnlySpan<byte> Part(byte[] bytes, int[] span) => bytes.AsSpan(span[0], span[1]);

    // Models

    /// <summary>For a model as the core sends it: under GitHub's names, and in "extra" what <see cref="HostingHttp.Decode"/>
    /// does not read from a code host, which are the members with <see cref="JsonIgnoreAttribute"/>.</summary>
    public static JsonSerializerOptions ModelOptions { get; } = new(HostingHttp.JsonOptions)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ReadExtra } },
        Converters =
        {
            new JsonStringEnumConverter<HostedMergeMethod>(JsonNamingPolicy.CamelCase),
            new JsonStringEnumConverter<HostedSquashOption>(JsonNamingPolicy.SnakeCaseLower),
        },
    };

    private static void ReadExtra(JsonTypeInfo type)
    {
        var members = type.Type.GetProperties()
            .Where(member => member.CanWrite && member.IsDefined(typeof(JsonIgnoreAttribute), inherit: false))
            .Select(member => (Member: member, Name: JsonNamingPolicy.SnakeCaseLower.ConvertName(member.Name)))
            .ToArray();
        if (type.Kind != JsonTypeInfoKind.Object || members.Length == 0)
            return;
        var extra = type.CreateJsonPropertyInfo(typeof(JsonElement), "extra");
        extra.IsRequired = true;
        extra.Set = (model, value) =>
        {
            var fields = (JsonElement)value!;
            foreach (var (member, name) in members)
            {
                if (fields.ValueKind != JsonValueKind.Object || !fields.TryGetProperty(name, out var field))
                    throw new JsonException($"no {name} in extra");
                member.SetValue(model, field.Deserialize(member.PropertyType, ModelOptions));
            }
        };
        type.Properties.Add(extra);
    }

    // Errors

    /// <summary>By <see cref="HostingErrorKind"/>.</summary>
    private static readonly string[] KindNames =
    [
        "invalid_host", "invalid_token", "wrong_host", "unauthorized", "forbidden", "not_found", "rate_limited",
        "secondary_rate_limited", "validation_failed", "head_changed", "graphql", "http", "invalid_response", "transport",
    ];

    /// <summary>Null for a kind that this app does not know.</summary>
    private static HostingError? HostingFailure(HostingFields fields)
    {
        var text = fields.Text ?? "";
        return fields.Kind switch
        {
            "invalid_host" => HostingError.InvalidHost(text),
            "invalid_token" => HostingError.InvalidToken(),
            "wrong_host" => HostingError.WrongHost(text),
            "unauthorized" => HostingError.Unauthorized(),
            "forbidden" => HostingError.Forbidden(text),
            "not_found" => HostingError.NotFound(),
            "rate_limited" => HostingError.RateLimited(
                fields.ResetsAt is { } reset ? DateTimeOffset.FromUnixTimeMilliseconds(reset) : null),
            "secondary_rate_limited" => HostingError.SecondaryRateLimited(fields.RetryAfterSeconds),
            "validation_failed" => HostingError.ValidationFailed(text),
            "head_changed" => HostingError.HeadChanged(),
            "graphql" => HostingError.GraphQL(text),
            "http" => HostingError.Http(fields.Status ?? 0, text),
            "invalid_response" => HostingError.InvalidResponse(text),
            "transport" => HostingError.Transport(text),
            _ => null,
        };
    }

    private sealed record NativeError(ulong Id, string Text);

    private sealed record HostingFields(
        string Kind, string? Text = null, int? Status = null, long? ResetsAt = null, int? RetryAfterSeconds = null);

    private sealed record LoadedItem(LoadedRequest Loaded);

    private sealed record LoadedRequest(ulong Load, string Method, string Url, int Status);
}
