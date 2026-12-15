// What a host answered, kept in memory per account for the app's run, never on disk: the body and paging headers of
// each GET that came with an `ETag` (asked again with `If-None-Match`; a 304 answers with them), and the
// repository-wide lists (labels, users, repository info) for 5 minutes. Clients are re-created on each connect, so the
// store is process-wide, keyed by the account (`HostingCacheKey`); a client without a key keeps nothing.
// Ported from HostingCache.swift at 76522de. A list's repository is a HostedRepository, or its host and path segments
// (compared the same way: each string exactly).
using System.Diagnostics;

namespace Histq.Core;

/// <summary>
/// The account a client reads as: its profile, kind, host (lower-cased), base path and login. Never a token or
/// anything made from one, so a renewed token reads the same entries and two accounts never share one. Given to
/// <see cref="HostingHttp.LoadAsync"/> as the account's ETag store (<see cref="HostingCache.Shared"/>).
/// </summary>
public sealed record HostingCacheKey : IHostingAnswerCache
{
    public HostingCacheKey(Guid profileId, HostingAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        ProfileId = profileId;
        Kind = account.Kind;
        Host = account.Host.ToLowerInvariant();
        BasePath = account.BasePath;
        Login = account.Login;
    }

    internal Guid ProfileId { get; }

    internal HostingKind Kind { get; }

    internal string Host { get; }

    internal string? BasePath { get; }

    internal string Login { get; }

    HostingStoredAnswer? IHostingAnswerCache.Stored(HttpRequestMessage request) =>
        HostingCache.Shared.Stored(request, this);

    HostingResponse IHostingAnswerCache.Answer(
        HostingResponse answer, HostingStoredAnswer? stored, HttpRequestMessage request) =>
        HostingCache.Shared.Answer(answer, stored, request, this);
}

/// <summary>The process-wide store of what each account read: ETag answers and repository-wide lists.</summary>
internal sealed class HostingCache
{
    internal static HostingCache Shared { get; } = new();

    /// <summary>The headers a rebuilt 200 gets back: the ones a paged list reads.</summary>
    internal static readonly string[] PagingHeaders = ["Link", "X-Total-Pages", "X-Next-Page"];

    /// <summary>The most bytes of bodies kept; the least recently used go first. A larger body than
    /// <see cref="LargestBody"/> is not kept.</summary>
    internal const int ByteBudget = 32 << 20;

    internal const int LargestBody = 4 << 20;

    /// <summary>How long a repository-wide list is read from memory, and the most lists kept.</summary>
    internal static readonly TimeSpan ListLifetime = TimeSpan.FromSeconds(300);

    internal const int ListLimit = 256;

    private readonly Lock _lock = new();
    private readonly Dictionary<AnswerKey, (HostingStoredAnswer Stored, ulong Used)> _answers = [];
    private long _bytes;
    private ulong _clock;
    private readonly Dictionary<ListKey, (object? Value, long Until)> _lists = [];

    /// <summary>Counts the drops, so a read that started before one is not kept.</summary>
    private ulong _drops;

    private readonly record struct AnswerKey(HostingCacheKey Account, string Url, string? Accept);

    /// <summary>An account's list of one repository (its host and path segments, each compared exactly).</summary>
    private readonly record struct ListKey(HostingCacheKey Account, string RepoHost, string[] RepoPath, string List)
    {
        public bool Equals(ListKey other) =>
            Account.Equals(other.Account) && string.Equals(RepoHost, other.RepoHost, StringComparison.Ordinal)
            && RepoPath.AsSpan().SequenceEqual(other.RepoPath) && string.Equals(List, other.List, StringComparison.Ordinal);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Account);
            hash.Add(RepoHost, StringComparer.Ordinal);
            foreach (var segment in RepoPath)
                hash.Add(segment, StringComparer.Ordinal);
            hash.Add(List, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }

    // ETags

    /// <summary>The entry of a GET: the account, the absolute URL and the <c>Accept</c> header as sent; null for
    /// another method.</summary>
    private static AnswerKey? Key(HttpRequestMessage request, HostingCacheKey account)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri is not { IsAbsoluteUri: true } url)
            return null;
        var accept = request.Headers.NonValidated.TryGetValues("Accept", out var values)
            ? string.Join(", ", values)
            : null;
        return new AnswerKey(account, url.AbsoluteUri, accept);
    }

    /// <summary>What <paramref name="account"/> last read for this GET with an <c>ETag</c>; null for another method
    /// or none.</summary>
    internal HostingStoredAnswer? Stored(HttpRequestMessage request, HostingCacheKey account)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (Key(request, account) is not { } key)
            return null;
        lock (_lock)
        {
            if (!_answers.TryGetValue(key, out var entry))
                return null;
            _clock++;
            _answers[key] = (entry.Stored, _clock);
            return entry.Stored;
        }
    }

    /// <summary><paramref name="answer"/> as the caller gets it: a 304 to the request that sent
    /// <paramref name="stored"/>'s <c>ETag</c> becomes a 200 with <paramref name="stored"/>'s body and paging headers;
    /// a 200 GET with an <c>ETag</c> is kept for the next one. Anything else passes unchanged.</summary>
    internal HostingResponse Answer(
        HostingResponse answer, HostingStoredAnswer? stored, HttpRequestMessage request, HostingCacheKey account)
    {
        ArgumentNullException.ThrowIfNull(answer);
        ArgumentNullException.ThrowIfNull(request);
        if (Key(request, account) is not { } key || request.RequestUri is not { } url)
            return answer;
        if (answer.StatusCode == 304 && stored is not null)
            return new HostingResponse(url, 200, stored.Body, stored.Headers);
        if (answer.StatusCode != 200 || answer.Header("ETag") is not { } etag || answer.Body.Length > LargestBody)
            return answer;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in PagingHeaders)
        {
            if (answer.Header(name) is { } value)
                headers[name] = value;
        }

        var entry = new HostingStoredAnswer(etag, answer.Body, headers);
        lock (_lock)
        {
            _clock++;
            _bytes += answer.Body.Length - (_answers.TryGetValue(key, out var before) ? before.Stored.Body.Length : 0);
            _answers[key] = (entry, _clock);
            while (_bytes > ByteBudget && _answers.Count > 0)
            {
                var oldest = _answers.MinBy(pair => pair.Value.Used);
                _bytes -= oldest.Value.Stored.Body.Length;
                _answers.Remove(oldest.Key);
            }
        }

        return answer;
    }

    // Repository-wide lists

    /// <summary>
    /// <paramref name="account"/>'s <paramref name="list"/> of the repository <paramref name="repoHost"/> /
    /// <paramref name="repoPath"/> read in the last <see cref="ListLifetime"/>, else <paramref name="read"/>'s (kept
    /// when it succeeds and no list was dropped while it ran). Without an account: <paramref name="read"/>'s, nothing
    /// kept.
    /// </summary>
    internal async Task<T> ListAsync<T>(
        HostingCacheKey? account, string list, string repoHost, IReadOnlyList<string> repoPath, Func<Task<T>> read)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(repoHost);
        ArgumentNullException.ThrowIfNull(repoPath);
        ArgumentNullException.ThrowIfNull(read);
        if (account is null)
            return await read().ConfigureAwait(false);

        var key = new ListKey(account, repoHost, [.. repoPath], list);
        var now = Stopwatch.GetTimestamp();
        (object? Value, long Until) kept;
        bool found;
        ulong drops;
        lock (_lock)
        {
            found = _lists.TryGetValue(key, out kept);
            drops = _drops;
        }

        if (found && kept.Until > now && kept.Value is T hit)
            return hit;
        var value = await read().ConfigureAwait(false);
        lock (_lock)
        {
            if (_drops != drops)
                return value;
            _lists[key] = (value, Stopwatch.GetTimestamp() + (long)(ListLifetime.TotalSeconds * Stopwatch.Frequency));
            if (_lists.Count <= ListLimit)
                return value;
            foreach (var expired in _lists.Where(pair => pair.Value.Until <= now).Select(pair => pair.Key).ToList())
                _lists.Remove(expired);
            while (_lists.Count > ListLimit)
                _lists.Remove(_lists.MinBy(pair => pair.Value.Until).Key);
        }

        return value;
    }

    /// <summary><see cref="ListAsync{T}(HostingCacheKey?, string, string, IReadOnlyList{string}, Func{Task{T}})"/> for
    /// the repository <paramref name="repo"/>.</summary>
    internal Task<T> ListAsync<T>(HostingCacheKey? account, string list, HostedRepository repo, Func<Task<T>> read)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return ListAsync(account, list, repo.Host, repo.Path, read);
    }

    /// <summary>Drops <paramref name="account"/>'s <paramref name="lists"/> of the repository
    /// <paramref name="repoHost"/> / <paramref name="repoPath"/>, after a write that changes them.</summary>
    internal void Forget(
        IEnumerable<string> lists, HostingCacheKey? account, string repoHost, IReadOnlyList<string> repoPath)
    {
        ArgumentNullException.ThrowIfNull(lists);
        ArgumentNullException.ThrowIfNull(repoHost);
        ArgumentNullException.ThrowIfNull(repoPath);
        if (account is null)
            return;
        string[] path = [.. repoPath];
        string[] names = [.. lists];
        lock (_lock)
        {
            _drops++;
            foreach (var list in names)
                _lists.Remove(new ListKey(account, repoHost, path, list));
        }
    }

    /// <summary>Drops <paramref name="account"/>'s <paramref name="lists"/> of the repository <paramref name="repo"/>,
    /// after a write that changes them.</summary>
    internal void Forget(IEnumerable<string> lists, HostingCacheKey? account, HostedRepository repo)
    {
        ArgumentNullException.ThrowIfNull(repo);
        Forget(lists, account, repo.Host, repo.Path);
    }
}
