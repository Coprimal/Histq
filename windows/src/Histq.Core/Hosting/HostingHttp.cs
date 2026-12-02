// The host and token checks the git network code needs. Ported from HostingHTTP.swift at 24127bc (validatedHost,
// isUsableToken) and AzureDevOpsClient.swift at 24127bc (host). The rest of HostingHTTP (loading with the redirect
// guard, status mapping, JSON, `Link`) and the Azure DevOps client come with the hosting milestone (M8).
namespace Histq.Core;

/// <summary>What the hosting clients and the git network code share: the host and token checks.</summary>
public static class HostingHttp
{
    /// <summary>
    /// <paramref name="host"/> lower-cased when it is a DNS name (ASCII letters, digits, <c>.</c>, <c>_</c> and
    /// <c>-</c>, 1 to 253 characters, not starting with <c>.</c> or <c>-</c>) with an optional <c>:port</c> of ASCII
    /// digits in 1...65535; null otherwise. The strict set keeps it safe in a URL and in a git config key
    /// (<c>credential.https://&lt;host&gt;.helper</c>), where <c>*</c> would be a wildcard and <c>/</c> or <c>@</c>
    /// would change the URL.
    /// </summary>
    public static string? ValidatedHost(string host)
    {
        var colon = host.IndexOf(':', StringComparison.Ordinal);
        var name = colon < 0 ? host : host[..colon];
        var nameOK = name.Length is > 0 and <= 253 && name[0] != '.' && name[0] != '-'
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
        if (!nameOK)
        {
            return null;
        }

        if (colon >= 0)
        {
            var port = host[(colon + 1)..];
            if (port.Length == 0 || !port.All(char.IsAsciiDigit) || !int.TryParse(port, out var number) || number is < 1 or > 65535)
            {
                return null;
            }
        }

        return host.ToLowerInvariant();
    }

    /// <summary>
    /// Printable ASCII without spaces or backslashes, and not empty: a newline would end the HTTP header (or a
    /// credential helper's line), and an <c>echo</c> that expands backslashes could print <c>\n</c> as one. GitHub
    /// tokens have neither.
    /// </summary>
    public static bool IsUsableToken(string token) =>
        token.Length > 0 && token.All(c => c is >= '!' and <= '~' and not '\\');
}

/// <summary>
/// Azure DevOps Services (<c>dev.azure.com</c>). Only its host for now, for the git network code; the hosting milestone
/// (M8) replaces this with the full client, keeping <see cref="Host"/>.
/// </summary>
public static class AzureDevOpsClient
{
    /// <summary>The host of every Azure DevOps Services account and of its API.</summary>
    public const string Host = "dev.azure.com";
}
