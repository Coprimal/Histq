// Hands out OAuth access tokens and refreshes them, one refresh at a time per account. Rotating refresh tokens
// (GitLab, Bitbucket, Microsoft Entra) are single-use: two refreshes with the same refresh token, or a rotated pair
// that never got saved, lose the account. So:
// - concurrent callers of one account await the same refresh (exactly one token request);
// - the new pair is written through the store before any caller gets the new access token, and a failed write hands
//   out nothing;
// - right before a token request the stored pair is read again (uncached, it may be shared with other processes), and
//   a pair another process already rotated is used as is;
// - a rejected refresh reads the store once more: a usable pair saved meanwhile is used as is, else it retries once with
//   a newer refresh token, else marks the account "reconnect needed": no request is made for that pair again, and the
//   mark clears when the store holds another pair;
// - Forget (Disconnect, a new sign-in) stops a renewal in flight: it sends no request, saves nothing and hands out
//   nothing after that, so the old grant never brings back or overwrites the account.
// No error or ToString holds a token.
//
// Ported from OAuthRefresher.swift at 76522de. Differences from the Swift actor:
// - A class whose state is guarded by a lock, never held across an await. Each step the actor ran between two
//   suspension points is one locked section here, and each section after an await checks that no Forget ran since the
//   renewal began, in the same section as what it writes or hands out.
// - The renewal runs on the thread pool (Task.Run, the Swift unstructured Task), so a caller never stops it between the
//   token request and the save; TokenAsync takes no cancellation token, as the Mac's caller cannot cancel it either.
// - Swift's CancellationError (a Forget during the renewal) is OperationCanceledException.
// - The store is IOAuthStore (the Mac's OAuthRefresher.Store protocol); its Windows implementation is the app's
//   Credential Manager records (task 5.4).
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Histq.Core;

/// <summary>
/// Where the refresher's token pairs live (the app's credential store). <see cref="ReadAsync"/> must not answer from a
/// per-process cache: another process may have rotated the pair.
/// </summary>
public interface IOAuthStore
{
    /// <summary>The stored pair of the account <paramref name="key"/>; null when there is none.</summary>
    Task<OAuthRefresher.TokenPair?> ReadAsync(string key);

    /// <summary>Saves <paramref name="pair"/> as the account <paramref name="key"/>'s.</summary>
    Task WriteAsync(OAuthRefresher.TokenPair pair, string key);
}

/// <summary>The cases of <see cref="RefresherError"/>, as the Mac enum's.</summary>
public enum RefresherErrorKind
{
    /// <summary>The account must be connected again: no pair, no refresh token for an expired or refused access token,
    /// or the host rejected the refresh token.</summary>
    ReconnectNeeded,

    /// <summary>The token request failed without a rejection (offline, timeout, 5xx); the stored pair is kept. The
    /// failure is the <see cref="Exception.InnerException"/>.</summary>
    RefreshFailed,

    /// <summary>The store could not be read, or the refreshed pair could not be saved (then no token was handed out,
    /// and a rotated refresh token is treated as used up).</summary>
    StoreFailed,
}

/// <summary>Why <see cref="OAuthRefresher.TokenAsync"/> handed out no token. Its message never holds a token (the
/// refresh failure's text is redacted).</summary>
public sealed class RefresherError : Exception
{
    private RefresherError(RefresherErrorKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }

    public RefresherErrorKind Kind { get; }

    public static RefresherError ReconnectNeeded() =>
        new(RefresherErrorKind.ReconnectNeeded, "The account's sign-in expired. Connect the account again.");

    public static RefresherError RefreshFailed(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(
            RefresherErrorKind.RefreshFailed,
            $"The sign-in could not be renewed: {DisplayText.RedactSecrets(error.Message)}", error);
    }

    public static RefresherError StoreFailed() =>
        new(
            RefresherErrorKind.StoreFailed,
            "The account's sign-in could not be read or saved in Windows Credential Manager.");
}

/// <summary>Hands out OAuth access tokens and refreshes them, one refresh at a time per account.</summary>
public sealed class OAuthRefresher
{
    /// <summary>An access token expiring sooner than this is refreshed first.</summary>
    public static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(60);

    private readonly IOAuthStore _store;
    private readonly Func<string, string, Task<DeviceFlow.Token>> _refresh;
    private readonly Func<DateTimeOffset> _now;
    private readonly Lock _lock = new();

    /// <summary>The pair each account last handed out.</summary>
    private readonly Dictionary<string, TokenPair> _last = new(StringComparer.Ordinal);

    /// <summary>The refresh running for each account.</summary>
    private readonly Dictionary<string, Task<string>> _inFlight = new(StringComparer.Ordinal);

    /// <summary>The stored pair of each account that needs a reconnect.</summary>
    private readonly Dictionary<string, TokenPair> _marked = new(StringComparer.Ordinal);

    /// <summary>Bumped by <see cref="Forget"/>: a renewal that began before it stops at its next step.</summary>
    private readonly Dictionary<string, int> _generations = new(StringComparer.Ordinal);

    /// <summary>
    /// A refresher reading and saving pairs through <paramref name="store"/>. <paramref name="refresh"/> is the host's
    /// token request of the account <c>key</c> with a refresh token (<c>(key, refreshToken)</c>): it throws
    /// <see cref="HostingError"/> <see cref="HostingErrorKind.Unauthorized"/> (401) or
    /// <see cref="HostingErrorKind.Http"/> 400 when the token endpoint rejects the grant (<c>invalid_grant</c>), which
    /// is what <see cref="HostingHttp.Error"/> makes of those answers (<see cref="DeviceFlow.RefreshAsync"/>,
    /// <see cref="OAuthCodeFlow.RefreshAsync"/>); any other error counts as transient. <paramref name="now"/> is the
    /// clock (default the system's).
    /// </summary>
    public OAuthRefresher(
        IOAuthStore store, Func<string, string, Task<DeviceFlow.Token>> refresh, Func<DateTimeOffset>? now = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(refresh);
        _store = store;
        _refresh = refresh;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>An account's tokens as the store keeps them. Its ToString and debugger views never show the
    /// tokens.</summary>
    /// <param name="ExpiresAt">When the access token expires; null when the host did not say.</param>
    [DebuggerDisplay("{ToString(),nq}")]
    public sealed record TokenPair(
        [property: DebuggerBrowsable(DebuggerBrowsableState.Never)] string AccessToken,
        [property: DebuggerBrowsable(DebuggerBrowsableState.Never)] string? RefreshToken = null,
        DateTimeOffset? ExpiresAt = null)
    {
        public override string ToString()
        {
            var expiry = ExpiresAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss '+0000'", CultureInfo.InvariantCulture)
                ?? "none";
            return $"OAuthRefresher.TokenPair(refresh: {(RefreshToken is null ? "none" : "set")}, expiresAt: {expiry})";
        }
    }

    /// <summary>
    /// The access token of the account <paramref name="key"/>. <paramref name="rejecting"/> is the caller's one retry
    /// after a 401: the access token the host refused, which is never handed out again. A refresh runs only while that
    /// token is still the current one: when another caller or process already replaced it, the current token comes
    /// back without a request. Throws <see cref="RefresherError"/>, or <see cref="OperationCanceledException"/> when
    /// <see cref="Forget"/> ran during the renewal.
    /// </summary>
    public async Task<string> TokenAsync(string key, string? rejecting = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        // A refresh that hands back the refused token itself (it read that token as fresh) is not this caller's: it
        // starts its own, once, which later callers with the same refused token join.
        Task<string>? joined = null;
        while (true)
        {
            Task<string> task;
            bool own;
            lock (_lock)
            {
                if (_inFlight.TryGetValue(key, out var running) && running != joined)
                {
                    task = running;
                    own = false;
                }
                else
                {
                    if (!_marked.ContainsKey(key) && _last.TryGetValue(key, out var pair) && IsFresh(pair)
                        && pair.AccessToken != rejecting)
                    {
                        return pair.AccessToken;
                    }

                    // On the thread pool, so a caller never stops a refresh between the token request and the save.
                    task = Task.Run(() => RenewAsync(key, rejecting));
                    _inFlight[key] = task;
                    own = true;
                }
            }

            if (!own)
            {
                joined = task;
                var token = await task.ConfigureAwait(false);
                if (token != rejecting)
                    return token;
                continue;
            }

            try
            {
                return await task.ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    if (_inFlight.TryGetValue(key, out var current) && current == task)
                        _inFlight.Remove(key);
                }
            }
        }
    }

    /// <summary>Drops what the refresher keeps of the account <paramref name="key"/> (its last pair and a reconnect
    /// mark) and stops its renewal in flight: on Disconnect, and around saving a new sign-in.</summary>
    public void Forget(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_lock)
        {
            _last.Remove(key);
            _marked.Remove(key);
            _inFlight.Remove(key);
            _generations[key] = _generations.GetValueOrDefault(key) + 1;
        }
    }

    private async Task<string> RenewAsync(string key, string? rejecting)
    {
        int generation;
        lock (_lock)
            generation = _generations.GetValueOrDefault(key);
        var stored = await ReadAsync(key, generation).ConfigureAwait(false);
        string refreshToken;
        lock (_lock)
        {
            Check(key, generation);
            if (_marked.TryGetValue(key, out var mark))
            {
                if (stored == mark)
                    throw RefresherError.ReconnectNeeded();
                _marked.Remove(key);
            }

            if (IsFresh(stored) && stored.AccessToken != rejecting)
            {
                _last[key] = stored;
                return stored.AccessToken;
            }

            refreshToken = stored.RefreshToken ?? throw RefresherError.ReconnectNeeded();
        }

        try
        {
            return await RefreshAndSaveAsync(key, generation, stored, refreshToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (IsRejection(error))
        {
        }

        var again = await ReadAsync(key, generation).ConfigureAwait(false);
        string? newer;
        lock (_lock)
        {
            Check(key, generation);
            // Another process rotated the pair: its access token is used, not spent on one more rotation.
            if (IsFresh(again) && again.AccessToken != rejecting)
            {
                _last[key] = again;
                return again.AccessToken;
            }

            newer = again.RefreshToken is { } candidate && candidate != refreshToken ? candidate : null;
        }

        if (newer is not null)
        {
            try
            {
                return await RefreshAndSaveAsync(key, generation, again, newer).ConfigureAwait(false);
            }
            catch (HostingError error) when (IsRejection(error))
            {
            }

            Reject(key, generation, await ReadAsync(key, generation).ConfigureAwait(false), newer);
        }

        Reject(key, generation, again, refreshToken);
        throw new UnreachableException();
    }

    /// <summary>Requests a new pair with <paramref name="refreshToken"/> (the one of the stored pair
    /// <paramref name="stored"/>) and saves it before returning its access token. Nothing is sent, saved or handed out
    /// once <see cref="Forget"/> ran since <paramref name="generation"/>.</summary>
    private async Task<string> RefreshAndSaveAsync(string key, int generation, TokenPair stored, string refreshToken)
    {
        lock (_lock)
            Check(key, generation);
        DeviceFlow.Token token;
        try
        {
            token = await _refresh(key, refreshToken).ConfigureAwait(false);
        }
        catch (HostingError error) when (IsRejection(error))
        {
            throw;
        }
        catch (Exception error)
        {
            throw RefresherError.RefreshFailed(error);
        }

        TokenPair pair;
        lock (_lock)
        {
            // A Disconnect or a new sign-in while the request ran: the old grant's pair is dropped.
            Check(key, generation);
            // RFC 6749 section 6: without a new refresh token the old one stays valid.
            pair = new TokenPair(
                token.AccessToken, token.RefreshToken ?? refreshToken,
                token.ExpiresIn is { } seconds ? _now().AddSeconds(seconds) : null);
        }

        try
        {
            await _store.WriteAsync(pair, key).ConfigureAwait(false);
        }
        catch (Exception)
        {
            lock (_lock)
            {
                Check(key, generation);
                _last.Remove(key);
                // A rotated refresh token is used up and its successor is lost: never send the stored one again.
                if (token.RefreshToken is { } rotated && rotated != refreshToken)
                    _marked[key] = stored;
            }

            throw RefresherError.StoreFailed();
        }

        lock (_lock)
        {
            Check(key, generation);
            _last[key] = pair;
            return pair.AccessToken;
        }
    }

    /// <summary>Marks <paramref name="stored"/> when it still holds the refused <paramref name="refreshToken"/> (a pair
    /// saved since, by a reconnect, is not), and throws <see cref="RefresherErrorKind.ReconnectNeeded"/>.</summary>
    [DoesNotReturn]
    private void Reject(string key, int generation, TokenPair stored, string refreshToken)
    {
        lock (_lock)
        {
            Check(key, generation);
            if (stored.RefreshToken == refreshToken)
                _marked[key] = stored;
            _last.Remove(key);
        }

        throw RefresherError.ReconnectNeeded();
    }

    /// <summary>The stored pair, read while no <see cref="Forget"/> ran since <paramref name="generation"/>.</summary>
    private async Task<TokenPair> ReadAsync(string key, int generation)
    {
        TokenPair? pair;
        try
        {
            pair = await _store.ReadAsync(key).ConfigureAwait(false);
        }
        catch (Exception)
        {
            throw RefresherError.StoreFailed();
        }

        lock (_lock)
            Check(key, generation);
        return pair ?? throw RefresherError.ReconnectNeeded();
    }

    /// <summary>Throws <see cref="OperationCanceledException"/> when <see cref="Forget"/> ran since
    /// <paramref name="generation"/> was taken. Called under the lock.</summary>
    private void Check(string key, int generation)
    {
        if (_generations.GetValueOrDefault(key) != generation)
            throw new OperationCanceledException();
    }

    private bool IsFresh(TokenPair pair) => pair.ExpiresAt is not { } expiresAt || expiresAt - _now() > ExpiryMargin;

    private static bool IsRejection(HostingError error) =>
        error.Kind == HostingErrorKind.Unauthorized || (error.Kind == HostingErrorKind.Http && error.Status == 400);
}
