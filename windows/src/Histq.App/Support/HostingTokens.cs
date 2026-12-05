// The code host tokens API clients and git get for a profile, read from the credential store.
// Ported from KeychainStore.swift at 76522de (HostingTokens' accessToken(for:profileID:rejecting:), credentials(for:)
// and renew, and OAuthKeychainStore): the token is the item `<kind>.<PROFILEID>.<host>` (KeychainStore.hostingAccount);
// an account with a `#oauth` record (the Mac's `.oauth` item: an OAuth sign-in's refresh token and expiry, never a
// token for git) gets its token through the app's one `Refresher`, which renews it before it expires and after a 401;
// any other token (a pasted one) is handed out as stored. Differences from the Mac:
// - Nothing is cached per process: every call reads Credential Manager (the Mac's token and `.oauth` caches are not
//   ported), so a token saved or deleted outside Histq is seen at once. The refresher keeps the pair it handed out.
// - The store is passed by each caller; the refresher's store reads and writes through the one its account last came
//   with (the same Credential Manager).
// - Credential Manager has no update-only write: the refresher's store checks that the record and the token are still
//   there right before writing each, so a Disconnect during a refresh fails the save (nothing is handed out), but one
//   between that check and the write can leave the renewed item behind.
// - The DEBUG `-HistqExpireHostingTokens` flag and the `hosting refresh` timing lines are not ported.
// - SaveAsync and DeleteAsync (the Mac's save and delete, for Settings › Integrations) take the store too; DeleteAsync
//   tries the token (with its `#n` parts) and the `#oauth` record each on its own, as the Mac tries both items.
// Tokens, refresh tokens and secrets are never logged: a failure says the host and the Win32 code, the HTTP status, the
// refresher's case or the error's type only.
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Histq.Core;
using Histq.Platform.SystemServices;

namespace Histq.App.Support;

internal static class HostingTokens
{
    /// <summary>The host of every Bitbucket Cloud account (BitbucketCloudClient's own in phase 13).</summary>
    private const string BitbucketCloudHost = "bitbucket.org";

    /// <summary>ERROR_NOT_FOUND: what a refresher write gets for a record or token that is gone (the Mac's
    /// errSecItemNotFound).</summary>
    private const int ErrorNotFound = 1168;

    /// <summary>The account, target and store behind each refresher key (the token's target name), for the refresher's
    /// store and its token request (host, base path, client id).</summary>
    private static readonly
        ConcurrentDictionary<string, (HostingAccount Account, CredentialTarget Target, ICredentialStore Store)>
        OAuthAccounts = new(StringComparer.Ordinal);

    /// <summary>The refresher of every OAuth account, keyed by the token's target name. Saving or deleting an
    /// account's token must <see cref="OAuthRefresher.Forget"/> it, as the Mac's save and delete do.</summary>
    public static readonly OAuthRefresher Refresher = new(new OAuthCredentialStore(), RenewAsync);

    /// <summary>The <c>HostingKind</c> raw value the Mac saves and names its items with.</summary>
    public static string RawKind(HostingKind kind) => kind switch
    {
        HostingKind.GitHub => "github",
        HostingKind.GitLab => "gitlab",
        HostingKind.BitbucketCloud => "bitbucketCloud",
        HostingKind.BitbucketDataCenter => "bitbucketDataCenter",
        HostingKind.AzureDevOps => "azureDevOps",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The token's target of <paramref name="account"/> of profile <paramref name="profileId"/>. Throws
    /// <see cref="ArgumentException"/> when the account's host is not a valid host.</summary>
    public static CredentialTarget Target(HostingAccount account, Guid profileId) =>
        new(RawKind(account.Kind), profileId, account.Host);

    /// <summary>
    /// The access token of <paramref name="account"/> of profile <paramref name="profileId"/> for an API client or
    /// git: through <see cref="Refresher"/> for an account with an OAuth record, else the token as stored.
    /// <paramref name="rejecting"/> is the token a 401 just refused (a stored token is read again anyway). Null when a
    /// plain token is missing. Reads <paramref name="store"/> off the UI thread. Throws <see cref="ArgumentException"/>
    /// (the host is not valid), <see cref="Win32Exception"/>, <see cref="RefresherError"/>
    /// (<see cref="RefresherErrorKind.ReconnectNeeded"/>: the sign-in cannot be renewed) or
    /// <see cref="OperationCanceledException"/> (the account was forgotten during a renewal).
    /// </summary>
    public static Task<string?> AccessTokenAsync(
        HostingAccount account, Guid profileId, ICredentialStore store, string? rejecting = null) =>
        Task.Run(() => AccessTokenCoreAsync(account, profileId, store, rejecting));

    /// <summary>
    /// What git gets for <paramref name="profile"/>: one credential per account of the profile that has a usable token
    /// (<see cref="HostingHttp.IsUsableToken"/>), for the account's host, an OAuth one renewed first when it is about
    /// to expire; an account whose token is missing, unusable or cannot be had is left out (logged). Empty without a
    /// profile. Reads <paramref name="store"/> off the UI thread; never faults.
    /// </summary>
    public static Task<IReadOnlyList<GitCredential>> CredentialsAsync(Profile? profile, ICredentialStore store)
    {
        if (profile is null || profile.Accounts.Count == 0) return Task.FromResult<IReadOnlyList<GitCredential>>([]);
        return Task.Run<IReadOnlyList<GitCredential>>(async () =>
        {
            var credentials = new List<GitCredential>();
            foreach (var account in profile.Accounts)
            {
                if (await TokenForGitAsync(account, profile.Id, store).ConfigureAwait(false) is { } token)
                    credentials.Add(new GitCredential(account.Kind, account.Host, Username(account), token));
            }
            return credentials;
        });
    }

    /// <summary>
    /// Saves a connection's <paramref name="token"/> for <paramref name="account"/> of profile
    /// <paramref name="profileId"/>; with a <paramref name="refreshToken"/> or an <paramref name="expiresIn"/> (seconds,
    /// an OAuth sign-in) also its <c>#oauth</c> record, else deletes an earlier sign-in's record first, so the refresher
    /// can neither hand out nor renew the old pair. The record goes before the token, so a failed save never leaves the
    /// new token next to the earlier sign-in's record. The refresher forgets the account before (a renewal in flight
    /// saves nothing over the new items) and after. Off the UI thread. Throws <see cref="ArgumentException"/> (the host
    /// is not valid), <see cref="Win32Exception"/> or <see cref="CredentialTooLargeException"/>.
    /// </summary>
    public static Task SaveAsync(
        HostingAccount account, Guid profileId, ICredentialStore store, string token, string? refreshToken = null,
        int? expiresIn = null) => Task.Run(() =>
    {
        var target = Target(account, profileId);
        Refresher.Forget(target.Name);
        try
        {
            if (refreshToken is not null || expiresIn is not null)
            {
                var expiresAt = expiresIn is { } seconds ? DateTimeOffset.UtcNow.AddSeconds(seconds) : (DateTimeOffset?)null;
                store.WriteOAuth(target, new OAuthRecord(refreshToken, expiresAt));
            }
            else
            {
                store.DeleteOAuth(target);
            }

            store.Write(target, token);
        }
        finally
        {
            Refresher.Forget(target.Name);
        }
    });

    /// <summary>
    /// Deletes the token of <paramref name="account"/> of profile <paramref name="profileId"/> (with its <c>#n</c>
    /// parts) and its <c>#oauth</c> record, both tried, and the refresher forgets it, first (git stops getting the
    /// token even if a delete fails) and again after. Only this account's records: the profile's other hosts keep
    /// theirs. Off the UI thread. Throws <see cref="ArgumentException"/> (the host is not valid: no record can have
    /// it) or the first delete's <see cref="Win32Exception"/>.
    /// </summary>
    public static Task DeleteAsync(HostingAccount account, Guid profileId, ICredentialStore store) => Task.Run(() =>
    {
        var target = Target(account, profileId);
        Refresher.Forget(target.Name);
        Exception? failure = null;
        try
        {
            store.Delete(target);
        }
        catch (Exception error)
        {
            failure = error;
        }

        try
        {
            store.DeleteOAuth(target);
        }
        catch (Exception error)
        {
            failure ??= error;
        }

        Refresher.Forget(target.Name);
        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    });

    /// <summary>
    /// The username git sends with the token: the account's <c>gitUsername</c>, else <c>x-access-token</c> for GitHub,
    /// <c>oauth2</c> for GitLab, <c>x-token-auth</c> for Bitbucket Cloud and the login for Bitbucket Data Center (the
    /// name its HTTP access tokens go with) and Azure DevOps (whose token reaches git as a Bearer header without it).
    /// One <see cref="GitCredential.IsSafeUsername"/> rejects gets the credential dropped by GitInvocation.
    /// </summary>
    public static string Username(HostingAccount account) => account.GitUsername ?? account.Kind switch
    {
        HostingKind.GitHub => "x-access-token",
        HostingKind.GitLab => "oauth2",
        HostingKind.BitbucketCloud => "x-token-auth",
        _ => account.Login,
    };

    private static async Task<string?> AccessTokenCoreAsync(
        HostingAccount account, Guid profileId, ICredentialStore store, string? rejecting)
    {
        var target = Target(account, profileId);
        if (store.ReadOAuth(target) is null) return store.Read(target);
        OAuthAccounts[target.Name] = (account, target, store);
        return await Refresher.TokenAsync(target.Name, rejecting).ConfigureAwait(false);
    }

    private static async Task<string?> TokenForGitAsync(HostingAccount account, Guid profileId, ICredentialStore store)
    {
        string? token;
        try
        {
            token = await AccessTokenCoreAsync(account, profileId, store, rejecting: null).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            // The host came from profiles.json and failed the target's check: not written to the log as it is.
            Trace.WriteLine("Histq: no token for git: an account's host is not a valid host name");
            return null;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: no token of {account.Host} for git: {LogReason(error)}");
            return null;
        }

        if (token is null) return null;
        if (HostingHttp.IsUsableToken(token)) return token;
        Trace.WriteLine($"Histq: the token of {account.Host} is not usable by git");
        return null;
    }

    /// <summary>What a log says of a failure to get a token: the refresher's case, an HTTP status, the Win32 code or
    /// the error's type, never an error's text (a refresh failure's may quote a server).</summary>
    private static string LogReason(Exception error) => error switch
    {
        RefresherError { Kind: RefresherErrorKind.ReconnectNeeded } => "reconnect needed",
        RefresherError { Kind: RefresherErrorKind.StoreFailed } => "Credential Manager read or save failed",
        RefresherError { InnerException: { } cause } => $"refresh failed ({LogReason(cause)})",
        HostingError { Kind: HostingErrorKind.Http, Status: { } status } => $"HTTP {status}",
        Win32Exception win32 => $"Win32 error {win32.NativeErrorCode}",
        _ => error.GetType().Name,
    };

    /// <summary>
    /// The token request of the refresher key <paramref name="key"/>. GitLab: the account's own OAuth application
    /// (<see cref="HostingAccount.OAuthClientID"/>, the one its token came from) first, else Histq's; Bitbucket Cloud:
    /// Histq's client with its secret; Azure DevOps: Histq's Entra app (the refresh token rotates: the refresher saves
    /// the new pair first). Without a client, for an account this process never handed out, for GitHub (whose OAuth
    /// App tokens never expire) or for Bitbucket Data Center (tokens only), the grant cannot be renewed: a rejection
    /// (<see cref="HostingErrorKind.Unauthorized"/>), so the account needs a reconnect.
    /// </summary>
    private static async Task<DeviceFlow.Token> RenewAsync(string key, string refreshToken)
    {
        if (!OAuthAccounts.TryGetValue(key, out var entry)) throw HostingError.Unauthorized();
        var account = entry.Account;
        switch (account.Kind)
        {
            case HostingKind.GitLab:
                var clientId = (string.IsNullOrWhiteSpace(account.OAuthClientID) ? null : account.OAuthClientID)
                    ?? HostingClientIds.GitLab ?? throw HostingError.Unauthorized();
                var deviceFlow = new DeviceFlow(clientId, HostingKind.GitLab, account.Host, account.BasePath);
                return await deviceFlow.RefreshAsync(refreshToken).ConfigureAwait(false);
            case HostingKind.BitbucketCloud
                when string.Equals(account.Host, BitbucketCloudHost, StringComparison.OrdinalIgnoreCase)
                    && HostingClientIds.Bitbucket is { } bitbucket:
                return await OAuthCodeFlow.BitbucketCloud(bitbucket.Id, bitbucket.Secret)
                    .RefreshAsync(refreshToken).ConfigureAwait(false);
            case HostingKind.AzureDevOps
                when string.Equals(account.Host, AzureDevOpsClient.Host, StringComparison.OrdinalIgnoreCase)
                    && HostingClientIds.Azure is { } azureId:
                // A refresh needs no redirect: the flow's random port is never used.
                return await OAuthCodeFlow.AzureDevOps(azureId).RefreshAsync(refreshToken).ConfigureAwait(false);
            default:
                throw HostingError.Unauthorized();
        }
    }

    /// <summary>
    /// The refresher's token pairs in Credential Manager: the account's token (what git and the API clients use) and
    /// its <c>#oauth</c> record, through the store the account last came with. Always read uncached, since another
    /// Histq process may have rotated the pair. A write saves the record first, so a torn write leaves the new refresh
    /// token (the old one may be used up), then the token. Both are updates only: a record or token that is gone (a
    /// Disconnect while the refresh ran) is never written again, and the write fails. Blocking calls, off the UI
    /// thread.
    /// </summary>
    private sealed class OAuthCredentialStore : IOAuthStore
    {
        /// <summary>Null when the token or the record is missing; a failed read or a record that is not ours
        /// throws.</summary>
        public Task<OAuthRefresher.TokenPair?> ReadAsync(string key) => Task.Run(() =>
        {
            var (_, target, store) = OAuthAccounts[key];
            if (store.Read(target) is not { } accessToken || store.ReadOAuth(target) is not { } record)
                return (OAuthRefresher.TokenPair?)null;
            return new OAuthRefresher.TokenPair(accessToken, record.RefreshToken, record.ExpiresAt);
        });

        public Task WriteAsync(OAuthRefresher.TokenPair pair, string key) => Task.Run(() =>
        {
            var (_, target, store) = OAuthAccounts[key];
            if (store.ReadOAuth(target) is null) throw new Win32Exception(ErrorNotFound);
            store.WriteOAuth(target, new OAuthRecord(pair.RefreshToken, pair.ExpiresAt));
            if (store.Read(target) is null) throw new Win32Exception(ErrorNotFound);
            store.Write(target, pair.AccessToken);
        });
    }
}
