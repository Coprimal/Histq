namespace Histq.Core;

/// <summary>What a confirmation or a sidebar line shows of a remote.</summary>
public static class RemoteDisplay
{
    /// <summary>
    /// What a confirmation shows of a remote's <paramref name="url"/> (raw; the M6 follow-up "confirms show scheme and
    /// host only"): <c>scheme://host[:port]</c> for a URL, an scp-like <c>[user@]host:path</c> as <c>ssh://host</c>, so
    /// its userinfo, a token in its path and its query never show. The host is Core's: <see cref="RemoteUrl.Parse"/>,
    /// else (another scheme, a path it refuses) the authority checked with <see cref="HostingHttp.ValidatedHost"/>. A
    /// local path shows as it is, unless it holds <c>@</c> (null: it may be userinfo). Null when a URL gives no such
    /// host (fail closed: the caller says "its URL"), or for none. The Mac shows the whole URL (GraphMenus.swift 1000-1010 at d4ecc67). Raw: a
    /// <c>DialogText</c> sanitizes it.
    /// </summary>
    public static string? Shown(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        string text = url.Trim();
        int separator = text.IndexOf("://", StringComparison.Ordinal);
        if (separator >= 0)
        {
            string scheme = text[..separator];
            if (scheme.Length == 0 || !scheme.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.'))
                return null;
            string? host = RemoteUrl.Parse(text)?.Host ?? AuthorityHost(text[(separator + 3)..]);
            return host is null ? null : $"{scheme.ToLowerInvariant()}://{host}";
        }

        if (RemoteUrl.Parse(text) is { } scp)
            return "ssh://" + scp.Host;
        // A colon before any slash past a drive letter: scp-like, but not a host Core reads.
        int colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon > 1 && text.IndexOfAny(['/', '\\'], 0, colon) < 0)
            return null;
        // Fail closed: text holding "@" may carry userinfo (token@host), which never shows.
        return text.Contains('@', StringComparison.Ordinal) ? null : text;
    }

    /// <summary>The host of a URL's <paramref name="rest"/> (after <c>scheme://</c>): its authority up to the first
    /// <c>/</c>, <c>?</c> or <c>#</c>, without the userinfo, as <see cref="HostingHttp.ValidatedHost"/> keeps it; null
    /// when it is no plain host.</summary>
    private static string? AuthorityHost(string rest)
    {
        int end = rest.IndexOfAny(['/', '?', '#']);
        string authority = end < 0 ? rest : rest[..end];
        return HostingHttp.ValidatedHost(authority[(authority.LastIndexOf('@') + 1)..]);
    }
}
