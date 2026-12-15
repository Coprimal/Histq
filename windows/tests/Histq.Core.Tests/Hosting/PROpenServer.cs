// Ported from PROpenRequestTests.swift at 76522de (PROpenServer 404-580, PROpenProtocol 583-637, PROpenRun.route
// 367-401). The wave server as an HttpMessageHandler: it answers every request of its own HttpClient from a route, in
// waves: a request is held until none has come for Quiet, then every held one is answered at once (each finish stamped
// before any answer goes out). It records each request's method, URL, start and finish in one logical order, so a
// request's level never depends on the machine's speed.
//
// How the Swift code maps: PROpenProtocol (a URLProtocol found by a session header) is the handler itself, so there is
// no server table; a request is copied on arrival into a StubRequest (HostingHttp disposes each hop's message), whose
// Start, Finish and Status are this server's stamps; a reply is a StubReply. The weak ETag is StubHandler.ETag (from the
// body's SHA-256) instead of Swift's per-process `hashValue`: both are stable for one run. An unmatched request is
// listed by method and path only (never a header: Authorization holds the fake token).
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Histq.Core.Tests;

internal sealed partial class PROpenServer : HttpMessageHandler
{
    /// <summary>How long no new request must come before a wave is answered.</summary>
    internal static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(200);

    private readonly Func<StubRequest, StubReply?> _routes;
    private readonly Lock _lock = new();
    private readonly List<StubRequest> _records = [];
    private readonly List<(StubRequest Record, StubReply Reply, TaskCompletionSource Gate)> _held = [];
    private readonly List<string> _unmatched = [];
    private long _clock;
    private int _arrivals;
    private long? _conversationEnd;

    public PROpenServer(Func<StubRequest, StubReply?> routes)
    {
        _routes = routes;
        Client = new HttpClient(this, disposeHandler: false);
    }

    /// <summary>A client whose every request this server answers.</summary>
    public HttpClient Client { get; }

    /// <summary>The requests with no canned answer (method and path), since the server started.</summary>
    public IReadOnlyList<string> Unmatched
    {
        get
        {
            lock (_lock)
                return [.. _unmatched];
        }
    }

    /// <summary>The requests since the last <see cref="Reset"/>, in arrival order, with their stamps and statuses.</summary>
    public IReadOnlyList<StubRequest> Records
    {
        get
        {
            lock (_lock)
                return [.. _records];
        }
    }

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

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        StubRequest record;
        StubReply reply;
        int arrival;
        lock (_lock)
        {
            record = new StubRequest(request.Method.Method, request.RequestUri!, headers, body, _clock);
            _clock++;
            var answer = WithETag(_routes(record), record);
            if (answer is null)
                _unmatched.Add($"no canned answer: {record.Method} {record.Path}");
            reply = answer ?? StubReply.Json("{}", 404);
            _records.Add(record);
            _held.Add((record, reply, gate));
            _arrivals++;
            arrival = _arrivals;
        }

        _ = Task.Delay(Quiet, CancellationToken.None).ContinueWith(
            _ => Release(arrival), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        await gate.Task.WaitAsync(cancellationToken).ConfigureAwait(false);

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
                throw new InvalidOperationException($"The server cannot send the header {name}.");
            }
        }

        return response;
    }

    /// <summary>A GET's 200 with a weak <c>ETag</c> made from its body, or a 304 without a body or paging headers when
    /// the request's <c>If-None-Match</c> is that tag. Clients without a cache key never send one.</summary>
    private static StubReply? WithETag(StubReply? reply, StubRequest request)
    {
        if (reply is null || request.Method != "GET" || reply.Status != 200)
            return reply;
        var etag = StubHandler.ETag(reply.Body);
        if (request.Header("If-None-Match") == etag)
            return new StubReply { Status = 304, Headers = new Dictionary<string, string> { ["ETag"] = etag } };
        return new StubReply
        {
            Status = reply.Status,
            Body = reply.Body,
            Headers = new Dictionary<string, string>(reply.Headers) { ["ETag"] = etag },
        };
    }

    /// <summary>Answers the held requests when no request came since arrival number <paramref name="arrival"/>.</summary>
    private void Release(int arrival)
    {
        List<TaskCompletionSource> gates;
        lock (_lock)
        {
            if (_arrivals != arrival || _held.Count == 0)
                return;
            foreach (var entry in _held)
            {
                entry.Record.Finish = _clock;
                entry.Record.Status = entry.Reply.Status;
                _clock++;
            }

            gates = [.. _held.Select(entry => entry.Gate)];
            _held.Clear();
        }

        foreach (var gate in gates)
            gate.TrySetResult();
    }

    /// <summary>The page's fetch returned: what finished by now is what it awaited.</summary>
    public void MarkConversation()
    {
        lock (_lock)
            _conversationEnd = _clock;
    }

    /// <summary>Forgets the requests so far (the warm-up's, a previous open's).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _records.Clear();
            _conversationEnd = null;
        }
    }

    /// <summary>Each record's level: 1 + the highest level of the records that finished before it started.</summary>
    private static List<int> Levels(IReadOnlyList<StubRequest> records)
    {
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

    /// <summary>The Mac's report: <c>pr-open &lt;host&gt; total= distinct= depth= conversation-depth= not-modified=</c>,
    /// then one <c>pr-open-route</c> line per route, sorted (ordinal, as Swift's string sort).</summary>
    public IReadOnlyList<string> Report(string host)
    {
        List<StubRequest> records;
        long? end;
        lock (_lock)
        {
            records = [.. _records];
            end = _conversationEnd;
        }

        var levels = Levels(records);
        var conversation = Enumerable.Range(0, records.Count)
            .Where(index => records[index].Finish is { } finish && finish < (end ?? -1))
            .Select(index => levels[index]).DefaultIfEmpty(0).Max();
        var routes = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var index = 0; index < records.Count; index++)
        {
            var key = records[index].Method + " " + Route(records[index].Url);
            if (!routes.TryGetValue(key, out var found))
                routes[key] = found = [];
            found.Add(levels[index]);
        }

        var depth = levels.DefaultIfEmpty(0).Max();
        var notModified = records.Count(record => record.Status == 304);
        var lines = new List<string>
        {
            FormattableString.Invariant(
                $"pr-open {host} total={records.Count} distinct={routes.Count} depth={depth} ")
            + FormattableString.Invariant($"conversation-depth={conversation} not-modified={notModified}"),
        };
        foreach (var route in routes.Keys.Order(StringComparer.Ordinal))
        {
            var found = routes[route];
            var shown = string.Join(
                ",", found.Distinct().Order().Select(level => level.ToString(CultureInfo.InvariantCulture)));
            lines.Add(FormattableString.Invariant($"pr-open-route {host} {route} count={found.Count} levels={shown}"));
        }

        return lines;
    }

    /// <summary>The API words a route keeps, as the app's <c>http</c> timing lines: every other segment, and every
    /// segment before Azure's <c>_apis</c>, is <c>:x</c>, and a masked segment keeps a <c>.diff</c> suffix.</summary>
    internal static readonly HashSet<string> RouteWords = new(StringComparer.Ordinal)
    {
        "api", "v3", "v4", "rest", "latest", "1.0", "2.0", "graphql", "_apis", "search", "user", "users", "repos",
        "repositories", "repository", "projects", "workspaces", "teams", "orgs", "groups", "members", "accounts",
        "profile", "profiles", "pulls", "pullrequests", "pullrequest", "pull-requests", "merge_requests", "issues",
        "comments", "replies",
        "reviews", "requested_reviewers", "reviewers", "files", "diff", "diffs", "diffstat", "changes", "iterations",
        "threads", "commits", "commit", "timeline", "events", "activity", "activities", "discussions", "notes",
        "draft_notes", "bulk_publish", "suggestions", "apply", "batch_apply", "approvals", "approve", "unapprove",
        "rebase", "merge", "update-branch", "decline", "reopen", "request-changes", "resolve", "labels", "assignees",
        "collaborators", "participants", "reactions", "award_emoji", "likes", "statuses", "checks", "check-runs",
        "check_suites", "reports", "mergeability", "tasks", "task-status", "blocker-comments", "settings",
        "permission", "permissions", "branches", "default-branch", "dashboard", "application-properties",
        "build-status", "branch-utils", "stats", "git", "ref", "refs", "heads", "all", "policy", "evaluations",
        "configurations", "resource_label_events", "resource_milestone_events", "resource_state_events", "src", "raw",
    };

    /// <summary>The route of <paramref name="url"/>: its percent-encoded path with every segment that is no API word
    /// (or comes before Azure's last <c>_apis</c>) as <c>:x</c> (<c>:x.diff</c> for one ending in <c>.diff</c>).</summary>
    internal static string Route(Uri url)
    {
        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var apis = Math.Max(Array.LastIndexOf(segments, "_apis"), 0);
        return "/" + string.Join("/", segments.Select((segment, index) =>
            index >= apis && RouteWords.Contains(segment) ? segment
            : segment.EndsWith(".diff", StringComparison.Ordinal) ? ":x.diff"
            : ":x"));
    }

    /// <summary>The GraphQL operation's name of <paramref name="request"/> (<c>query NoteStates(…)</c> →
    /// <c>NoteStates</c>); null for another request.</summary>
    internal static string? Operation(StubRequest request)
    {
        if (request.Body is null)
            return null;
        try
        {
            using var json = JsonDocument.Parse(request.Body);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("query", out var query) || query.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var match = OperationPattern().Match(query.GetString()!);
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether <paramref name="request"/> writes: any method but GET, apart from a GraphQL query.</summary>
    internal static bool IsWrite(StubRequest request) =>
        request.Method != "GET"
        && !(request.Path.EndsWith("/graphql", StringComparison.Ordinal)
            && request.BodyText is { } text && !text.Contains("mutation", StringComparison.Ordinal));

    [GeneratedRegex(@"(?:query|mutation)\s+(\w+)")]
    private static partial Regex OperationPattern();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Client.Dispose();
        base.Dispose(disposing);
    }
}
