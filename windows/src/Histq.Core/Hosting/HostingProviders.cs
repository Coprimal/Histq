// Which client talks to an account's host, and which account a remote belongs to: the account on the remote's own host
// reads its URL, and only its client (built for that host) ever gets its token.
//
// Ported from GitHubStore.swift at 76522de (`client(for:profileID:token:)`, `remote(in:profile:)`'s account pick and
// `accountHost(forRemoteURL:)`), which lives in the Mac app; the Windows App calls this. Differences from the Swift:
// - The Mac app reads the token, then builds the client; here the caller's token provider is asked once
//   (`rejected: null`) for GitHub, whose client keeps that token as on the Mac, and only once the account's host is
//   a plain host (the client checks the rest of it).
// - Only the GitHub client exists yet. The Bitbucket Cloud and Azure DevOps host checks are in place; GitLab,
//   Bitbucket Cloud, Bitbucket Data Center and Azure DevOps give null until their clients land (phases 11, 13 and 15:
//   each passes the token provider itself, so a renewed token is used at once).
// - `AccountHost` reads only RemoteUrl's host until the Azure DevOps client brings its remote parse (phase 15), which
//   goes first there.
namespace Histq.Core;

public static class HostingProviders
{
    /// <summary>The host of every Bitbucket Cloud account and of its API (BitbucketCloudClient's own in phase
    /// 13).</summary>
    private const string BitbucketCloudHost = "bitbucket.org";

    /// <summary>
    /// The client of <paramref name="account"/>'s kind for the profile <paramref name="profileId"/>, through
    /// <paramref name="client"/> (default <see cref="HostingHttp.Client"/>). GitHub keeps the token
    /// <paramref name="tokenProvider"/> gives once; the other kinds will ask it on each request (an OAuth sign-in
    /// renewed, a token saved again in Settings is used at once). Throws <see cref="HostingError"/> for a bad host or
    /// token (a Bitbucket Cloud or Azure DevOps account on another host than <c>bitbucket.org</c> or
    /// <c>dev.azure.com</c>, a GitHub host that is not plain), and whatever <paramref name="tokenProvider"/> throws.
    /// Null for a kind whose client is not ported yet. Each client keeps the account's entries in the in-memory host
    /// cache under (profile, kind, host, base path, login), never the token.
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
                if (account.Host.ToLowerInvariant() != BitbucketCloudHost)
                    throw HostingError.InvalidHost(account.Host);
                // Phase 13: the Bitbucket Cloud client.
                return null;
            case HostingKind.GitLab:
                // Phase 11: the GitLab client (its host and base path checks are its constructor's).
                return null;
            case HostingKind.BitbucketDataCenter:
                // Phase 13: the Bitbucket Data Center client (its host and base path checks are its constructor's).
                return null;
            case HostingKind.AzureDevOps:
                if (account.Host.ToLowerInvariant() != AzureDevOpsClient.Host)
                    throw HostingError.InvalidHost(account.Host);
                // Phase 15: the Azure DevOps client.
                return null;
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

    /// <summary>The host of the account a remote URL belongs to: the URL's own host (phase 15 adds
    /// <c>dev.azure.com</c> for every Azure DevOps remote, its ssh hosts and the legacy
    /// <c>&lt;org&gt;.visualstudio.com</c> too); null when it names none.</summary>
    public static string? AccountHost(string remoteUrl)
    {
        ArgumentNullException.ThrowIfNull(remoteUrl);
        return RemoteUrl.Parse(remoteUrl)?.Host;
    }
}
