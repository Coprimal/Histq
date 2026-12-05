// Ported from GitHubClientTests.swift at 76522de (StubServer, StubURLProtocol).
// A stub code host for HostingHttp: an HttpMessageHandler that answers every request of its own HttpClient from a
// route, records each request (body included) and never reaches the network. With PROpenServer's (PROpenRequestTests
// .swift at 76522de) recorded statuses, logical start and finish stamps, weak ETags and held waves, driven here by the
// test instead of by a quiet period.
//
// A redirect is a 3xx with a Location header and nothing else: the stub never follows one (it is the last handler, so
// HostingHttp's own redirect guard is what the tests see), unlike URLSession, which made the Mac stub build the next
// request itself.
using System.Net;
using System.Security.Cryptography;

namespace Histq.Core.Tests;

/// <summary>What <see cref="StubHandler"/> answers to one request.</summary>
internal sealed class StubReply
{
    public int Status { get; init; } = 200;

    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    public byte[] Body { get; init; } = [];

    /// <summary>Thrown instead of answering (a transport failure: no answer came).</summary>
    public Exception? Throw { get; init; }

    public static StubReply Json(string body, int status = 200, IReadOnlyDictionary<string, string>? headers = null) =>
        new() { Status = status, Body = System.Text.Encoding.UTF8.GetBytes(body), Headers = headers ?? new Dictionary<string, string>() };

    /// <summary>A redirect to <paramref name="location"/> (absolute or relative), with no body.</summary>
    public static StubReply Redirect(string location, int status = 302) =>
        new() { Status = status, Headers = new Dictionary<string, string> { ["Location"] = location } };

    public static StubReply Failure(Exception error) => new() { Throw = error };
}

/// <summary>One request as it reached <see cref="StubHandler"/>, copied on arrival (HostingHttp disposes each hop's
/// message), with what the stub answered.</summary>
internal sealed class StubRequest(string method, Uri url, IReadOnlyDictionary<string, string> headers, byte[]? body, long start)
{
    public string Method { get; } = method;

    public Uri Url { get; } = url;

    /// <summary>Every request and content header, a header's values joined by <c>", "</c>, names compared
    /// case-insensitively.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; } = headers;

    public byte[]? Body { get; } = body;

    public string? BodyText => Body is null ? null : System.Text.Encoding.UTF8.GetString(Body);

    /// <summary>The percent-encoded path, as sent.</summary>
    public string Path => Url.AbsolutePath;

    /// <summary>The stub's logical clock when the request came in.</summary>
    public long Start { get; } = start;

    /// <summary>The stub's logical clock when it answered; null while held, or when no answer was given.</summary>
    public long? Finish { get; internal set; }

    /// <summary>The status the stub answered (a 304 as sent, before any ETag rebuild); null when none was.</summary>
    public int? Status { get; internal set; }

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    /// <summary>The value of the query item <paramref name="name"/> (percent-decoded), or null.</summary>
    public string? Query(string name)
    {
        var query = Url.GetComponents(UriComponents.Query, UriFormat.UriEscaped);
        foreach (var item in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = item.Split('=', 2);
            if (string.Equals(Uri.UnescapeDataString(pair[0]), name, StringComparison.Ordinal))
                return pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : "";
        }

        return null;
    }

    /// <summary>This request's URL with its <c>page</c> query set to <paramref name="page"/> (a link the stub sends
    /// back, as PROpenServer's <c>link(setting:to:)</c>).</summary>
    public string Link(int page) => HostingHttp.PageUrl(Url, page)!.AbsoluteUri;
}

/// <summary>
/// Answers every request of <see cref="Client"/> from its route and records it. A route that answers null leaves the
/// request in <see cref="Unmatched"/> and answers 404. With <c>etags</c>, every 200 GET gets a weak <c>ETag</c> made
/// from its body, and a GET whose <c>If-None-Match</c> is that tag gets a bare 304 (no body, no paging headers), as
/// PROpenServer does. With <c>hold</c>, every request waits until the test releases it (<see cref="WaitForHeldAsync"/>,
/// <see cref="Release"/>), so concurrency is driven step by step, never timed. One instance per test.
/// </summary>
internal sealed class StubHandler : HttpMessageHandler
{
    /// <summary>How long a test waits for requests that must come: a hang guard, never a pace.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly Func<StubRequest, StubReply?> _route;
    private readonly bool _etags;
    private readonly bool _hold;
    private readonly Lock _lock = new();
    private readonly List<StubRequest> _requests = [];
    private readonly List<StubRequest> _unmatched = [];
    private readonly List<(StubRequest Request, TaskCompletionSource Gate)> _held = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = [];
    private long _clock;

    public StubHandler(Func<StubRequest, StubReply?> route, bool etags = false, bool hold = false)
    {
        _route = route;
        _etags = etags;
        _hold = hold;
        Client = new HttpClient(this, disposeHandler: false);
    }

    /// <summary>A client whose every request this stub answers.</summary>
    public HttpClient Client { get; }

    public IReadOnlyList<StubRequest> Requests
    {
        get
        {
            lock (_lock)
                return [.. _requests];
        }
    }

    public IReadOnlyList<StubRequest> Unmatched
    {
        get
        {
            lock (_lock)
                return [.. _unmatched];
        }
    }

    /// <summary>The requests waiting for <see cref="Release"/>, in arrival order.</summary>
    public IReadOnlyList<StubRequest> Held
    {
        get
        {
            lock (_lock)
                return [.. _held.Select(entry => entry.Request)];
        }
    }

    /// <summary>Completes once at least <paramref name="count"/> requests are held (fails after
    /// <see cref="Patience"/>).</summary>
    public Task WaitForHeldAsync(int count)
    {
        TaskCompletionSource signal;
        lock (_lock)
        {
            if (_held.Count >= count)
                return Task.CompletedTask;
            signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, signal));
        }

        return signal.Task.WaitAsync(Patience);
    }

    /// <summary>Lets the held requests <paramref name="which"/> picks (all when null) be answered; returns them.</summary>
    public IReadOnlyList<StubRequest> Release(Func<StubRequest, bool>? which = null)
    {
        List<(StubRequest Request, TaskCompletionSource Gate)> released;
        lock (_lock)
        {
            released = [.. _held.Where(entry => which?.Invoke(entry.Request) ?? true)];
            foreach (var entry in released)
                _held.Remove(entry);
        }

        foreach (var entry in released)
            entry.Gate.TrySetResult();
        return [.. released.Select(entry => entry.Request)];
    }

    /// <summary>The weak tag the stub gives a body.</summary>
    public static string ETag(byte[] body) => $"W/\"{Convert.ToHexStringLower(SHA256.HashData(body))[..16]}\"";

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers.NonValidated)
            headers[header.Key] = string.Join(", ", header.Value);
        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers.NonValidated)
                headers[header.Key] = string.Join(", ", header.Value);
        }

        var recorded = new StubRequest(
            request.Method.Method, request.RequestUri!, headers, body, Interlocked.Increment(ref _clock));
        lock (_lock)
            _requests.Add(recorded);

        if (_hold)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_lock)
            {
                _held.Add((recorded, gate));
                foreach (var waiter in _waiters.Where(waiter => _held.Count >= waiter.Count).ToList())
                {
                    _waiters.Remove(waiter);
                    waiter.Signal.TrySetResult();
                }
            }

            try
            {
                await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_lock)
                    _held.RemoveAll(entry => entry.Request == recorded);
                throw;
            }
        }

        var reply = _route(recorded);
        if (reply is null)
        {
            lock (_lock)
                _unmatched.Add(recorded);
            reply = StubReply.Json("""{"message": "Not Found"}""", 404);
        }

        if (reply.Throw is { } error)
            throw error;
        if (_etags && recorded.Method == "GET" && reply.Status == 200)
        {
            var tag = ETag(reply.Body);
            reply = recorded.Header("If-None-Match") == tag
                ? new StubReply { Status = 304 }
                : new StubReply
                {
                    Status = reply.Status,
                    Body = reply.Body,
                    Headers = new Dictionary<string, string>(reply.Headers) { ["ETag"] = tag },
                };
        }

        var response = new HttpResponseMessage((HttpStatusCode)reply.Status)
        {
            Content = new ByteArrayContent(reply.Body),
            RequestMessage = request,
        };
        foreach (var (name, value) in reply.Headers)
        {
            if (!response.Headers.TryAddWithoutValidation(name, value)
                && !response.Content.Headers.TryAddWithoutValidation(name, value))
            {
                throw new InvalidOperationException($"The stub cannot send the header {name}.");
            }
        }

        recorded.Status = reply.Status;
        recorded.Finish = Interlocked.Increment(ref _clock);
        return response;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Client.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>
    /// The logical level of each request, in arrival order (PROpenServer's <c>levels</c>): 1 plus the highest level of
    /// the requests answered before it came in, so requests in flight together share a level.
    /// </summary>
    public IReadOnlyList<int> Levels()
    {
        var records = Requests;
        var levels = new List<int>();
        foreach (var record in records)
        {
            var before = Enumerable.Range(0, levels.Count)
                .Where(index => records[index].Finish is { } finish && finish < record.Start)
                .Select(index => levels[index]);
            levels.Add(1 + before.DefaultIfEmpty(0).Max());
        }

        return levels;
    }
}
