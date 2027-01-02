// A git remote URL split into the host it reaches and the path that names the repository. The host decides where a
// token goes, so it is the strict `HostingHttp.ValidatedHost` form; the userinfo only identifies, it is never kept.
// Ported from RemoteURL.swift at 888c259. Like the Mac it slices the string itself and never uses System.Uri (which
// would fold `/./` and `/..` and decode escapes its own way). Differences from Foundation, handled to give the Mac's
// answer:
// - Percent decoding: Swift's `removingPercentEncoding` is nil for a `%` without two hex digits or for bytes that are
//   not UTF-8, where Uri.UnescapeDataString keeps them as they are; `PercentDecoded` below is strict like Foundation.
// - Case: Swift's `lowercased()` against the ASCII literals `https://` and `.git` only ever matches ASCII letters, so
//   the checks here fold ASCII only (OrdinalIgnoreCase would also fold U+017F to `s`).
// Not emulated: Swift searches for `/`, `:` and `@` by Character, so one followed by a combining mark is no delimiter
// on the Mac, where this searches UTF-16 chars as git and curl do (`https://evil.example/́@github.com/o/r` is
// github.com on the Mac, evil.example here: the host git connects to).
// Windows-only refusals (roadmap M6 follow-up, not in RemoteURL.swift at 76522de): a one-letter drive (`C:\x`,
// `C:/x`) is a local path, as git reads it on Windows, not scp host `c`; and an authority (userinfo, host and port)
// holding any non-ASCII char gives nothing, so a combining mark can never bend it.
using System.Buffers;
using System.Text;

namespace Histq.Core;

/// <summary>
/// The host and path of <c>https://[user@]host[:port]/path</c>, <c>ssh://[user@]host[:port]/path</c> (also
/// <c>git+ssh://</c>, <c>ssh+git://</c>) and the scp-like <c>[user@]host:path</c> (a colon before any slash). An https
/// URL keeps its port (it is the API's port too); an ssh port is dropped. The userinfo is everything before the last
/// <c>@</c> of the authority (the host ssh and curl reach).
/// </summary>
public sealed record RemoteUrl
{
    private static readonly string[] Schemes = ["https://", "ssh://", "git+ssh://", "ssh+git://"];
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Lowercase, from <see cref="HostingHttp.ValidatedHost"/>.</summary>
    public required string Host { get; init; }

    /// <summary>
    /// The percent-decoded path segments, without a trailing <c>/</c> or <c>.git</c>: never empty, <c>.</c>,
    /// <c>..</c> or holding <c>/</c>.
    /// </summary>
    public required IReadOnlyList<string> Segments { get; init; }

    /// <summary>A userinfo with a user name only (<c>git@</c>, <c>org@dev.azure.com</c>).</summary>
    public bool HasUsername { get; init; }

    /// <summary>A userinfo with a password (<c>user:token@</c>), which a remote URL should not carry.</summary>
    public bool HasPassword { get; init; }

    /// <summary>
    /// Null for other schemes, local paths, a host <see cref="HostingHttp.ValidatedHost"/> refuses, an empty path,
    /// and an empty, <c>.</c>, <c>..</c> or undecodable segment.
    /// </summary>
    public static RemoteUrl? Parse(string url)
    {
        var lower = AsciiLower(url);
        string authority;
        string path;
        var keepsPort = false;
        var scheme = Schemes.FirstOrDefault(s => lower.StartsWith(s, StringComparison.Ordinal));
        if (scheme is not null)
        {
            var rest = url[scheme.Length..];
            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            if (slash < 0)
            {
                return null;
            }

            authority = rest[..slash];
            path = rest[(slash + 1)..];
            keepsPort = scheme == "https://";
        }
        else
        {
            var colon = url.IndexOf(':', StringComparison.Ordinal);
            if (url.Contains("://", StringComparison.Ordinal) || colon < 0 || url[..colon].Contains('/', StringComparison.Ordinal)
                || IsDriveLetter(url, colon))
            {
                return null;
            }

            authority = url[..colon];
            path = url[(colon + 1)..];
            if (path.StartsWith('/'))
            {
                path = path[1..];
            }
        }

        if (!authority.All(char.IsAscii))
        {
            return null;
        }

        string? userinfo = null;
        var at = authority.LastIndexOf('@');
        if (at >= 0)
        {
            userinfo = authority[..at];
            authority = authority[(at + 1)..];
        }

        if (!keepsPort && authority.IndexOf(':', StringComparison.Ordinal) is var portColon and >= 0)
        {
            authority = authority[..portColon];
        }

        if (HostingHttp.ValidatedHost(authority) is not { } host)
        {
            return null;
        }

        path = path.TrimEnd('/');
        if (AsciiLower(path).EndsWith(".git", StringComparison.Ordinal))
        {
            path = path[..^4];
        }

        var segments = new List<string>();
        foreach (var raw in path.Split('/'))
        {
            if (PercentDecoded(raw) is not { } segment || segment.Length == 0 || segment is "." or ".."
                || segment.Contains('/', StringComparison.Ordinal))
            {
                return null;
            }

            segments.Add(segment);
        }

        return new RemoteUrl
        {
            Host = host,
            Segments = segments,
            HasPassword = userinfo?.Contains(':', StringComparison.Ordinal) ?? false,
            HasUsername = userinfo is { Length: > 0 } && !userinfo.Contains(':', StringComparison.Ordinal),
        };
    }

    public bool Equals(RemoteUrl? other) =>
        other is not null && Host == other.Host && Segments.SequenceEqual(other.Segments)
        && HasUsername == other.HasUsername && HasPassword == other.HasPassword;

    public override int GetHashCode() => HashCode.Combine(Host, Segments.Count, HasUsername, HasPassword);

    /// <summary>
    /// True when the scp-like colon at <paramref name="colon"/> ends a one-letter drive (<c>C:\x</c>, <c>C:/x</c>,
    /// <c>C:x</c>): git on Windows reads that as a local path, never as ssh host <c>c</c>.
    /// </summary>
    internal static bool IsDriveLetter(string url, int colon) => colon == 1 && char.IsAsciiLetter(url[0]);

    /// <summary>ASCII letters lower-cased, every other char kept.</summary>
    private static string AsciiLower(string text) =>
        string.Create(text.Length, text, (chars, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                chars[i] = char.IsAsciiLetterUpper(source[i]) ? (char)(source[i] + 32) : source[i];
            }
        });

    /// <summary>
    /// Foundation's <c>removingPercentEncoding</c>: every <c>%XX</c> becomes its byte and the bytes must be UTF-8; null
    /// for a <c>%</c> without two hex digits, bytes that are not UTF-8 or a lone surrogate.
    /// </summary>
    internal static string? PercentDecoded(string text)
    {
        if (!text.Contains('%', StringComparison.Ordinal))
        {
            return text;
        }

        var bytes = new List<byte>(text.Length);
        Span<byte> encoded = stackalloc byte[4];
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '%')
            {
                if (i + 2 >= text.Length || !char.IsAsciiHexDigit(text[i + 1]) || !char.IsAsciiHexDigit(text[i + 2]))
                {
                    return null;
                }

                bytes.Add(Convert.FromHexString(text.AsSpan(i + 1, 2))[0]);
                i += 2;
                continue;
            }

            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var consumed) != OperationStatus.Done)
            {
                return null;
            }

            bytes.AddRange(encoded[..rune.EncodeToUtf8(encoded)]);
            i += consumed - 1;
        }

        try
        {
            return StrictUtf8.GetString(bytes.ToArray());
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
