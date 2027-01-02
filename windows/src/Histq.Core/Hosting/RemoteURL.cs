// A git remote URL split into the host it reaches and the path that names the repository. The host decides where a
// token goes, so it is the strict `HostingHttp.ValidatedHost` form; the userinfo only identifies, it is never kept.
// The rules are the Rust core's (histq-core/src/hosting/remote.rs), as on the Mac but for one: a one-letter drive
// (`C:\x`, `C:/x`) is a local path, as git reads it on Windows, not scp host `c`.
// PercentDecoded is for the checks of URLs in HostingHttp. Swift's `removingPercentEncoding`, which the Mac uses there,
// is nil for a `%` without two hex digits or for bytes that are not UTF-8, where Uri.UnescapeDataString keeps them as they
// are; PercentDecoded is as strict.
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
        var reply = NativeCore.Call(
            CoreMessage.Request("hosting.remote_url", new { url, drives = true }), view => view.Decode<Reply>());
        return reply.Remote is not { } remote ? null : new RemoteUrl
        {
            Host = remote.Host,
            Segments = remote.Segments,
            HasUsername = remote.HasUsername,
            HasPassword = remote.HasPassword,
        };
    }

    private sealed record Reply(Remote? Remote);

    private sealed record Remote(string Host, string[] Segments, bool HasUsername, bool HasPassword);

    public bool Equals(RemoteUrl? other) =>
        other is not null && Host == other.Host && Segments.SequenceEqual(other.Segments)
        && HasUsername == other.HasUsername && HasPassword == other.HasPassword;

    public override int GetHashCode() => HashCode.Combine(Host, Segments.Count, HasUsername, HasPassword);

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
