// Histq's public OAuth client ids, baked into the assembly by Histq.App.csproj: each MSBuild property (the Mac's
// project.yml HISTQ_*_CLIENT_ID values by default, overridable with -p:) becomes an AssemblyMetadata attribute read
// here. Ported from KeychainStore.swift at 76522de, HostingTokens' client values (the Mac's Info.plist keys
// HistqGitHubClientID, HistqGitLabClientID, HistqBitbucketClientID/Secret, HistqAzureClientID). An empty or missing
// value leaves that host's sign-in "not configured", as on the Mac. The Bitbucket secret has no default: like the Mac's
// untracked Config/Secrets.xcconfig, it is only ever passed to a build (-p:HistqBitbucketClientSecret=...), never kept
// in source; without it Bitbucket has no client. A secret is never logged.
using System.Reflection;

namespace Histq.App.Support;

internal static class HostingClientIds
{
    /// <summary>The GitHub OAuth App of "Sign in with GitHub" (device flow, public); null when the build has
    /// none.</summary>
    public static string? GitHub { get; } = Value("HistqGitHubClientId");

    /// <summary>The GitLab application of "Sign in with GitLab" on gitlab.com (device flow, public client); null when
    /// the build has none.</summary>
    public static string? GitLab { get; } = Value("HistqGitLabClientId");

    /// <summary>The Microsoft Entra app of "Sign in with Microsoft" for Azure DevOps (a public client: no secret); null
    /// when the build has none.</summary>
    public static string? Azure { get; } = Value("HistqAzureClientId");

    /// <summary>Histq's Bitbucket OAuth client; null when the build lacks the id or the secret. The secret stays in
    /// memory: it goes only into <c>OAuthCodeFlow</c>.</summary>
    public static (string Id, string Secret)? Bitbucket { get; } =
        Value("HistqBitbucketClientId") is { } id && Value("HistqBitbucketClientSecret") is { } secret
            ? (id, secret)
            : null;

    /// <summary>The assembly metadata <paramref name="key"/>, trimmed; null when missing or empty.</summary>
    private static string? Value(string key)
    {
        var value = typeof(HostingClientIds).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }
}
