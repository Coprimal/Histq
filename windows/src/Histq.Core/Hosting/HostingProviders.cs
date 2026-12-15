// Which client talks to an account's host, and which account a remote belongs to: the account on the remote's own host
// reads its URL, and only its client (built for that host) ever gets its token.
//
// Ported from GitHubStore.swift at 76522de (`client(for:profileID:token:)`, `remote(in:profile:)`'s account pick and
// `accountHost(forRemoteURL:)`), which lives in the Mac app; the Windows App calls this. Differences from the Swift:
// - The Mac app reads the token, then builds the client; here the caller's token provider is asked once
//   (`rejected: null`), and only once the account's host is a plain host (the client checks the rest of it): GitHub's
//   client keeps that token as on the Mac; GitLab's, Bitbucket Cloud's, Bitbucket Data Center's and Azure DevOps's are
//   built first (their host and base path checks), then the provider is asked once only to tell an account without a
//   token (the Mac's makeClient gives no client then), and the client asks the provider itself on every request, so a
//   renewed token is used at once (the Mac hands Azure DevOps's client the account's token provider too).
namespace Histq.Core;

public static class HostingProviders
{
    /// <summary>
    /// The client of <paramref name="account"/>'s kind for the profile <paramref name="profileId"/>, through
    /// <paramref name="client"/> (default <see cref="HostingHttp.Client"/>). GitHub keeps the token
    /// <paramref name="tokenProvider"/> gives once; GitLab, Bitbucket and Azure DevOps ask it on each request (an
    /// OAuth sign-in renewed, a token saved again in Settings is used at once), after one ask here that tells an
    /// account without a token. Throws <see cref="HostingError"/> for a bad host or token (a Bitbucket Cloud or Azure
    /// DevOps account on another host than <c>bitbucket.org</c> or <c>dev.azure.com</c>, a GitHub host that is not
    /// plain, a GitLab or Bitbucket Data Center host or base path that is not plain), and whatever
    /// <paramref name="tokenProvider"/> throws (no token stored, a sign-in to renew). Null for an unknown kind. Each
    /// client keeps the account's entries in the in-memory host cache under (profile, kind, host, base path, login),
    /// never the token.
    /// </summary>
    public static async Task<IHostingProvider?> ForAsync(
        HostingAccount account, Guid profileId, HostingTokenProvider tokenProvider, HttpClient? client = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        var cacheKey = new HostingCacheKey(profileId, account);
        switch (account.Kind)
        {
            case HostingKind.GitHub:
                // The host is checked before the token is asked for, as Bitbucket Cloud's and Azure DevOps's are.
                if (HostingHttp.ValidatedHost(account.Host) is null)
                    throw HostingError.InvalidHost(account.Host);
                var token = await tokenProvider(null, ct).ConfigureAwait(false);
                return new GitHubClient(account.Host, token, client, cacheKey);
            case HostingKind.BitbucketCloud:
            {
                if (account.Host.ToLowerInvariant() != BitbucketCloudClient.Host)
                    throw HostingError.InvalidHost(account.Host);
                // The client only ever sends the token under https://api.bitbucket.org/2.0.
                var cloud = new BitbucketCloudClient(tokenProvider, client, cacheKey);
                _ = await tokenProvider(null, ct).ConfigureAwait(false);
                return cloud;
            }
            case HostingKind.GitLab:
            {
                // The host and base path are checked (the constructor) before the token is asked for; the client only
                // ever sends it to its own API base and GraphQL URL.
                var gitLab = new GitLabClient(tokenProvider, account.Host, account.BasePath, client, cacheKey);
                _ = await tokenProvider(null, ct).ConfigureAwait(false);
                return gitLab;
            }
            case HostingKind.BitbucketDataCenter:
            {
                // The host and base path are checked (the constructor) before the token is asked for; the client only
                // ever sends it under its own REST bases (api, build-status, branch-utils) there.
                var dataCenter = new BitbucketDCClient(tokenProvider, account.Host, account.BasePath, client, cacheKey);
                _ = await tokenProvider(null, ct).ConfigureAwait(false);
                return dataCenter;
            }
            case HostingKind.AzureDevOps:
            {
                if (account.Host.ToLowerInvariant() != AzureDevOpsClient.Host)
                    throw HostingError.InvalidHost(account.Host);
                // The client only ever sends the token under https://dev.azure.com/<org> and
                // https://app.vssps.visualstudio.com/_apis (the token's user's profile and organizations).
                var azure = new AzureDevOpsClient(tokenProvider, client, cacheKey);
                _ = await tokenProvider(null, ct).ConfigureAwait(false);
                return azure;
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// The repository <paramref name="remoteUrl"/> names and the account of <paramref name="profile"/> on its host
    /// (<see cref="AccountHost"/>, <see cref="Profile.AccountForHost"/>): that account's kind and base path read the
    /// URL. Null when the profile has no account on the remote's host or the URL names no repository there; no other
    /// account is tried, so a token only ever goes to the account on the remote's own host.
    /// </summary>
    public static (HostedRepository Repository, HostingAccount Account)? RepositoryFor(string remoteUrl, Profile profile)
    {
        ArgumentNullException.ThrowIfNull(remoteUrl);
        ArgumentNullException.ThrowIfNull(profile);
        if (AccountHost(remoteUrl) is not { } host || profile.AccountForHost(host) is not { } account)
            return null;
        return account.Kind.RepositoryFromRemoteUrl(remoteUrl, account.BasePath) is { } repository
            ? (repository, account)
            : null;
    }

    /// <summary>The host of the account a remote URL belongs to: <c>dev.azure.com</c> for every Azure DevOps remote
    /// (its ssh hosts and the legacy <c>&lt;org&gt;.visualstudio.com</c> too), else the URL's own host; null when it
    /// names none.</summary>
    public static string? AccountHost(string remoteUrl)
    {
        ArgumentNullException.ThrowIfNull(remoteUrl);
        return AzureDevOpsClient.RepositoryFromRemoteUrl(remoteUrl)?.Host ?? RemoteUrl.Parse(remoteUrl)?.Host;
    }
}
