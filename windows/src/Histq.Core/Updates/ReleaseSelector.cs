using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Histq.Core.Updates;

/// <summary>One asset of a GitHub release, as the releases API lists it.</summary>
public sealed record GithubAssetInfo(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("browser_download_url")] string? BrowserDownloadUrl,
    [property: JsonPropertyName("content_type")] string? ContentType);

/// <summary>One GitHub release, as the releases API lists it (the fields the update check reads).</summary>
public sealed record GithubReleaseInfo(
    [property: JsonPropertyName("tag_name")] string? TagName,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
    [property: JsonPropertyName("assets")] IReadOnlyList<GithubAssetInfo>? Assets);

/// <summary>
/// Which GitHub releases the Windows update check reads. The macOS and Windows apps share one repository, and the
/// releases made before the Windows port (v0.1 to v0.8.5) are macOS-only and carry no Velopack feed, so the 10 newest
/// releases Velopack's own GitHub source reads may hold no Windows one at all. The check asks for a page of 100 and
/// keeps the releases that carry this channel's feed (<c>releases.win-&lt;arch&gt;.json</c>, so an arm64 feed is never
/// picked on x64), newest first: published (never drafts), no prereleases unless asked, never a QA build (a
/// <c>-dev</c> tag, built to read its feed from an environment variable), at most <see cref="MaxReleases"/>
/// (Velopack's own number; each costs the download of its small feed file).
/// </summary>
public static partial class ReleaseSelector
{
    /// <summary>A QA tag: "-dev" ending the tag or followed by a digit, "." or "+" (not "-devices").</summary>
    [GeneratedRegex(@"-dev(?:[0-9.+]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DevTag();

    public const int MaxReleases = 10;

    /// <summary>The releases API page the check reads (newest first).</summary>
    public const int PageSize = 100;

    /// <summary>The longest version shown (the Mac's pendingVersion).</summary>
    private const int MaxVersionLength = 32;

    /// <summary>
    /// The releases API response. An unreadable one (a captive portal's page, a proxy error) throws
    /// <see cref="JsonException"/>, so the check fails instead of reading as "no update".
    /// </summary>
    public static IReadOnlyList<GithubReleaseInfo> Parse(string json) =>
        [.. (JsonSerializer.Deserialize<List<GithubReleaseInfo?>>(json) ?? throw new JsonException("The releases API returned null.")).OfType<GithubReleaseInfo>()];

    /// <summary>The releases to read for <paramref name="channel"/> (<c>win-x64</c>, <c>win-arm64</c>), newest first.</summary>
    public static IReadOnlyList<GithubReleaseInfo> WindowsReleases(
        IEnumerable<GithubReleaseInfo> releases, string channel, bool includePrereleases) =>
        [.. releases
            .Where(r => !r.Draft && (includePrereleases || !r.Prerelease))
            .Where(r => (r.Assets ?? []).Any(a => string.Equals(a.Name, $"releases.{channel}.json", StringComparison.Ordinal)))
            .Where(r => !(r.TagName is { } tag && DevTag().IsMatch(tag)))
            .OrderByDescending(r => r.PublishedAt ?? DateTimeOffset.MinValue)
            .Take(MaxReleases)];

    /// <summary>
    /// The Mac's pendingVersion: only ASCII letters, digits, '.', '-', '+' and spaces, trimmed, at most 32 characters;
    /// empty is null. The version comes from the feed, so nothing else reaches the UI.
    /// </summary>
    public static string? SanitizedVersion(string raw)
    {
        var kept = new string(raw.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+' or ' ').ToArray()).Trim();
        if (kept.Length > MaxVersionLength)
            kept = kept[..MaxVersionLength].Trim();
        return kept.Length == 0 ? null : kept;
    }
}
