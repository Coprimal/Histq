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
// The rules are the Rust core's (histq-core/src/hosting/refresher.rs), which asks for the store, the token request and the
// time through CoreHosting. Differences from the Mac's OAuthRefresher.swift:
// - TokenAsync takes no cancellation token: no caller of the Mac's cancels it either.
// - Swift's CancellationError (a Forget during the renewal) is OperationCanceledException.
// - The store is IOAuthStore (the Mac's OAuthRefresher.Store protocol); its Windows implementation is the app's
//   Credential Manager records (task 5.4).
using System.Diagnostics;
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

    /// <summary>The core's side: what each account handed out last, its renewal in flight and its mark.</summary>
    private readonly CoreHandle _handle;

    /// <summary>One for all accounts: a caller finds the error of a renewal here that another caller started.</summary>
    private readonly CoreHosting _hosting;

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
        _handle = NativeCore.Call(
            CoreMessage.Request("hosting.refresher.new", new { }), view => new CoreHandle(view.Decode<HandleReply>().Handle));
        _hosting = new CoreHosting(
            HostingHttp.Client, handle: _handle,
            accounts: new CoreHosting.Accounts(store, refresh, now ?? (() => DateTimeOffset.UtcNow)));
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
        var section = new ByteSection();
        using var open = _handle.Open();
        // A dictionary writes its null.
        var request = new Dictionary<string, object?>
        {
            ["handle"] = open.Id, ["key"] = key, ["rejected"] = rejecting is null ? null : section.Add(rejecting),
        };
        var message = await _hosting.RunAsync(
            CoreMessage.Request("hosting.refresher.token", request, section.ToArray()), CancellationToken.None, OwnError)
            .ConfigureAwait(false);
        return message.Text(message.Decode<TokenReply>().AccessToken);
    }

    /// <summary>Drops what the refresher keeps of the account <paramref name="key"/> (its last pair and a reconnect
    /// mark) and stops its renewal in flight: on Disconnect, and around saving a new sign-in.</summary>
    public void Forget(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        NativeCore.Call(
            _handle, handle => CoreMessage.Request("hosting.refresher.forget", new { handle, key }), _ => true);
    }

    private RefresherError OwnError(CoreException error)
    {
        // Any other is the error of the renewal.
        if (error.Kind != "renewal_failed")
            return RefresherError.RefreshFailed(_hosting.ErrorOf(error));
        return error.Fields<FailedFields>().Reason == "store_failed"
            ? RefresherError.StoreFailed()
            : RefresherError.ReconnectNeeded();
    }

    private sealed record HandleReply(ulong Handle);

    private sealed record TokenReply(int[] AccessToken);

    private sealed record FailedFields(string Reason);
}
