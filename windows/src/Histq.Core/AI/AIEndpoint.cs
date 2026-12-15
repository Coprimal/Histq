// Wire protocols and base-URL validation for the AI providers (ported from Dblore's `AIEndpoint`). A base URL is where
// the API key is sent, so it must be https; plain http is only accepted for this computer itself (a local
// OpenAI-compatible server), where nothing crosses the network. Credentials never go in the URL. Ported from
// AIEndpoint.swift at ee39bcc.
//
// Windows: Swift parses with URLComponents and checks the host as written; here System.Uri parses, and the loopback
// check reads Uri.Host, the host the request is sent to (Uri reads `127.1` or `0177.0.0.1` as 127.0.0.1, which the Mac
// refuses as written; both are this computer). A backslash or whitespace, which URLComponents refuses and Uri would
// turn into a path separator or escape, is refused as an invalid URL, and userinfo is found in the text as written, so
// an empty one (`https://@host`) is refused too. Messages say "this computer" where the Mac's say "this Mac".
using System.Text.RegularExpressions;

namespace Histq.Core;

/// <summary>The wire protocol a provider speaks.</summary>
public enum AIWire
{
    /// <summary>OpenAI's <c>POST /chat/completions</c> (also Gemini's OpenAI-compatible endpoint, xAI and custom
    /// servers).</summary>
    ChatCompletions,

    /// <summary>Anthropic's <c>POST /messages</c>.</summary>
    AnthropicMessages,
}

/// <summary>The cases of <see cref="AIEndpointError"/>, as the Mac enum's.</summary>
public enum AIEndpointErrorKind
{
    Empty,
    InvalidUrl,
    UnsupportedScheme,
    CredentialsNotAllowed,
    MissingHost,
    InsecureRemoteHttp,
}

/// <summary>A base URL <see cref="AIEndpoint.Normalize"/> refused. Equal when the kind is; <see cref="Exception.Message"/>
/// is the Mac's description.</summary>
public sealed class AIEndpointError : Exception, IEquatable<AIEndpointError>
{
    public AIEndpointError(AIEndpointErrorKind kind)
        : base(Describe(kind))
    {
        Kind = kind;
    }

    public AIEndpointErrorKind Kind { get; }

    public static string Describe(AIEndpointErrorKind kind) => kind switch
    {
        AIEndpointErrorKind.Empty => "Enter a base URL.",
        AIEndpointErrorKind.InvalidUrl => "The base URL is not valid.",
        AIEndpointErrorKind.UnsupportedScheme =>
            "The base URL must start with https:// (or http:// for this computer).",
        AIEndpointErrorKind.CredentialsNotAllowed =>
            "Do not put a username or password in the base URL. Use the API key field instead.",
        AIEndpointErrorKind.MissingHost => "The base URL has no host name.",
        _ => "Plain http:// is only allowed for this computer (localhost, 127.0.0.1, ::1). Use https://.",
    };

    public bool Equals(AIEndpointError? other) => other is not null && Kind == other.Kind;

    public override bool Equals(object? obj) => Equals(obj as AIEndpointError);

    public override int GetHashCode() => (int)Kind;

    public override string ToString() => Message;
}

public static partial class AIEndpoint
{
    /// <summary>Endpoint suffixes users commonly paste that are not part of the base URL.</summary>
    private static readonly string[] StrippedSuffixes = ["chat/completions", "messages", "responses", "models"];

    /// <summary>
    /// Validates and normalizes a user-entered base URL: trims it, refuses userinfo and non-https (http only for
    /// loopback), strips a pasted endpoint suffix, drops any query or fragment, and adds <c>/v1</c> to a bare host. Only
    /// a bare host gets <c>/v1</c>: a path the user gave is kept as is, so a base such as Gemini's
    /// <c>/v1beta/openai</c> or OpenRouter's <c>/api/v1</c> is not turned into a wrong one. Throws
    /// <see cref="AIEndpointError"/>.
    /// </summary>
    public static Uri Normalize(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        var trimmed = raw.Trim().TrimEnd('/');
        if (trimmed.Length == 0)
            throw new AIEndpointError(AIEndpointErrorKind.Empty);
        if (trimmed.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\'))
            throw new AIEndpointError(AIEndpointErrorKind.InvalidUrl);

        // A scheme as RFC 3986 spells it; none (`api.example.com`) is no http(s) scheme, as on the Mac.
        var scheme = SchemePattern().Match(trimmed) is { Success: true } match
            ? match.Groups[1].Value.ToLowerInvariant()
            : null;
        if (scheme is not ("http" or "https"))
            throw new AIEndpointError(AIEndpointErrorKind.UnsupportedScheme);
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new AIEndpointError(AIEndpointErrorKind.InvalidUrl);
        if (Authority(trimmed).Contains('@', StringComparison.Ordinal) || uri.UserInfo.Length > 0)
            throw new AIEndpointError(AIEndpointErrorKind.CredentialsNotAllowed);
        if (uri.Host.Length == 0)
            throw new AIEndpointError(AIEndpointErrorKind.MissingHost);
        if (scheme == "http" && !IsLoopback(uri.Host))
            throw new AIEndpointError(AIEndpointErrorKind.InsecureRemoteHttp);

        var path = uri.AbsolutePath.TrimEnd('/');
        foreach (var suffix in StrippedSuffixes)
        {
            if (path == suffix || path.EndsWith("/" + suffix, StringComparison.Ordinal))
            {
                path = path[..^suffix.Length].TrimEnd('/');
                break;
            }
        }

        if (path.Length == 0)
            path = "/v1";
        var server = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        return Uri.TryCreate(server + (path.StartsWith('/') ? path : "/" + path), UriKind.Absolute, out var normalized)
            ? normalized
            : throw new AIEndpointError(AIEndpointErrorKind.InvalidUrl);
    }

    /// <summary>
    /// The origin (scheme, host and port) <paramref name="raw"/> normalizes to, as <c>https://host</c> or
    /// <c>https://host:8443</c> (scheme and host lower case, a default port left out); null when
    /// <see cref="Normalize"/> refuses it. Windows: a custom server's key is bound to the origin it was saved for, and
    /// only sent while the base URL's origin is that same string (compared ordinally); the Mac has no such binding.
    /// </summary>
    public static string? Origin(string raw)
    {
        try
        {
            return Normalize(raw).GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        }
        catch (AIEndpointError)
        {
            return null;
        }
    }

    /// <summary>The streaming chat endpoint of <paramref name="baseUrl"/> for <paramref name="wire"/>.</summary>
    public static Uri ChatUrl(Uri baseUrl, AIWire wire) =>
        Append(baseUrl, wire == AIWire.ChatCompletions ? "chat/completions" : "messages");

    /// <summary><paramref name="baseUrl"/> with <paramref name="path"/> appended to its path (Swift's
    /// <c>appendingPathComponent</c>; a relative <c>Uri</c> would replace the base's last segment).</summary>
    internal static Uri Append(Uri baseUrl, string path)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        var server = baseUrl.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        return new Uri(server + baseUrl.AbsolutePath.TrimEnd('/') + "/" + path);
    }

    /// <summary>
    /// <c>localhost</c>, an IPv4 literal in 127.0.0.0/8, or <c>::1</c> (with or without brackets). Narrower than
    /// Dblore, which also took private-network addresses: those are other machines, so plain http to them would send the
    /// key over the network in clear text.
    /// </summary>
    internal static bool IsLoopback(string rawHost)
    {
        var host = rawHost.Trim('[', ']').ToLowerInvariant();
        if (host is "localhost" or "::1" or "0:0:0:0:0:0:0:1")
            return true;
        var parts = host.Split('.');
        if (parts.Length != 4)
            return false;
        foreach (var part in parts)
        {
            // Strict decimal octets: no empty part, no leading zero (some resolvers read those as octal).
            if (part.Length is < 1 or > 3 || (part.Length > 1 && part[0] == '0') || !part.All(char.IsAsciiDigit)
                || int.Parse(part, System.Globalization.CultureInfo.InvariantCulture) > 255)
            {
                return false;
            }
        }

        return parts[0] == "127";
    }

    /// <summary>The authority of <paramref name="url"/> as written: after <c>://</c> up to the first <c>/</c>,
    /// <c>?</c> or <c>#</c>.</summary>
    private static string Authority(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal);
        if (start < 0)
            return "";
        var rest = url[(start + 3)..];
        var end = rest.IndexOfAny(['/', '?', '#']);
        return end < 0 ? rest : rest[..end];
    }

    [GeneratedRegex(@"^([A-Za-z][A-Za-z0-9+.-]*):", RegexOptions.CultureInvariant)]
    private static partial Regex SchemePattern();
}
