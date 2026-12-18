// Where real avatars come from and how one is loaded: the URL rules, the disk cache and the anonymous https fetch of
// AvatarStore.swift at 76522de (AvatarLoader, gitHubEmail, hostedIdentity, HTTPSOnly). Only the email's SHA-256 (to
// gravatar.com), a GitHub id or login (to avatars.githubusercontent.com) or an avatar URL a hosting API gave (on the
// repository's own host, gitlab.com's and bitbucket.org's also on gravatar.com, bitbucket.org's on Atlassian's
// `*.atl-paas.net`) leaves the machine, over https only; a request never carries a token, a cookie or userinfo. The
// drawing, the memory cache and the UI-thread side are the App's AvatarStore and AvatarRenderer.
//
// Not ported (yet): the remote owners' logos (`ownerAvatar`, `owner:<host>/<owner>` identities, gitlab.com's group and
// user API lookups) and the providers' bundled logos; an `owner:` identity loads nothing here.
//
// Windows:
// - A hosted avatar URL is refused with an upper-case scheme, userinfo, a backslash, a non-ASCII character, an
//   explicit port on the gravatar.com and atl-paas.net branches, more than 2048 characters, or anything the token
//   redactor (DisplayText.RedactSecrets) would change (the Mac's URL check accepts userinfo and any port on
//   gravatar.com).
// - The fetch goes through HostingHttp.Client (read at each load, so the QA hosting stub's handler answers and counts it)
//   and tells its own FetchObserver once per load, never HostingHttp.RequestObserver: as on the Mac, whose avatar
//   session is not HostingHTTP's, avatar loads stay out of the hosting request counts and timings. It follows up to
//   HostingHttp.MaxRedirects redirects itself, each to an https URL without userinfo on an ASCII host (the Mac's
//   HTTPSOnly follows any https redirect), and reads at most MaxBytes of a body.
// - A redirect is never followed to another authority whose host is, by name, local or private: an IP literal (v4 or
//   v6), `localhost`, a single label, or a name ending in `.localhost`, `.local` or `.internal` (stricter than the
//   Mac's HTTPSOnly; a public name resolving to a private address is not caught). A first URL there loads: it is the
//   account's own self-managed host, the only private host HostedIdentity accepts.
// - Accepted residual (M13 phase 9, audit.md): the redirect check is by name, never by resolved address, so a public
//   name that resolves (or is rebound by DNS between a check and the connect) to a private address is not caught. There
//   is no seam for a by-address check: the robust fix is a SocketsHttpHandler.ConnectCallback on a dedicated avatar
//   handler, which would bypass HostingHttp.Client, the seam the QA hosting stub answers through. Not fixed in M13.
// - Bitbucket Cloud accounts have no unique login (the nickname, else the display name, which two users may share), so
//   a remembered hosted picture URL is keyed by the account id there (HostedAccountKey), never by the login.
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Histq.Core;

/// <summary>How a real avatar load ended.</summary>
public enum AvatarFetchResult
{
    /// <summary>A 200 with a body of at most <see cref="AvatarSources.MaxBytes"/>.</summary>
    Found,

    /// <summary>A 404: remembered on disk for <see cref="AvatarSources.NotFoundTtl"/>.</summary>
    NotFound,

    /// <summary>Anything else (offline, a timeout, another status, a refused redirect, a body too large): the drawn
    /// avatar stays for the session.</summary>
    Failed,
}

/// <summary>A real avatar load's result: <see cref="Data"/> is the body when <see cref="Result"/> is
/// <see cref="AvatarFetchResult.Found"/>.</summary>
public readonly record struct AvatarFetch(AvatarFetchResult Result, byte[]? Data);

/// <summary>The URL rules and the anonymous fetch of real avatars. Ported from AvatarStore.swift at 76522de
/// (AvatarLoader, AvatarStore.identity, gitHubEmail, hostedIdentity, HTTPSOnly). Thread-safe.</summary>
public static class AvatarSources
{
    /// <summary>Larger downloads are ignored (AvatarLoader.maxBytes).</summary>
    public const int MaxBytes = 1_000_000;

    /// <summary>How long a 404 is believed (AvatarLoader.notFoundTTL).</summary>
    public static readonly TimeSpan NotFoundTtl = TimeSpan.FromDays(7);

    /// <summary>The whole load's limit (the Mac session's timeoutIntervalForResource).</summary>
    internal static readonly TimeSpan LoadTimeout = TimeSpan.FromSeconds(20);

    /// <summary>One request's limit (the Mac session's timeoutIntervalForRequest).</summary>
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Windows: the longest hosted avatar URL accepted.</summary>
    internal const int MaxUrlLength = 2048;

    private const string GitHubNoReply = "@users.noreply.github.com";

    private static readonly HashSet<int> RedirectStatuses = [301, 302, 303, 307, 308];

    /// <summary>
    /// Windows: the avatar fetches' hook (set once at launch in QA builds, before any load; null in shipped builds):
    /// called once per <see cref="FetchAsync"/> that sent a request, as it ends, with its first URL and the final HTTP
    /// status (0 when none came). Kept apart from <see cref="HostingHttp.RequestObserver"/>, so avatar loads never count
    /// as hosting requests.
    /// </summary>
    public static Action<Uri, int>? FetchObserver { get; set; }

    /// <summary>The trimmed, lowercased email (<c>name:</c> and the name when there is none): what the hash, the caches
    /// and the files use (AvatarStore.identity).</summary>
    public static string Identity(string email, string name)
    {
        string trimmed = email.Trim().ToLowerInvariant();
        return trimmed.Length == 0 ? "name:" + name : trimmed;
    }

    /// <summary>GitHub's noreply address of the account (<c>&lt;id&gt;+&lt;login&gt;@</c>, <c>&lt;login&gt;@</c>
    /// without the id): <see cref="Url"/> builds the avatar's URL from it (AvatarStore.gitHubEmail).</summary>
    public static string GitHubEmail(string login, long? id) =>
        (id is { } number ? number.ToString(CultureInfo.InvariantCulture) + "+" : "") + login + GitHubNoReply;

    /// <summary>The identity of the GitHub account <paramref name="login"/> of github.com (<paramref name="id"/>, its
    /// user id, when known): what AvatarStore keys its picture by and names when it arrives.</summary>
    public static string GitHubIdentity(string login, long? id) => Identity(GitHubEmail(login, id), login);

    /// <summary>Whether a GitHub bot (<c>dependabot[bot]@users.noreply.github.com</c>): its avatar loads in every mode,
    /// sending only the bot's login to GitHub.</summary>
    public static bool IsGitHubBot(string identity) =>
        identity.EndsWith("[bot]" + GitHubNoReply, StringComparison.Ordinal);

    /// <summary>Whether a hosting provider's own address (<c>noreply@</c>, <c>no-reply@</c> or <c>commits-noreply@</c>
    /// github.com, gitlab.com, bitbucket.org, codeberg.org or dev.azure.com; AvatarStore.provider(of:)): it shows the
    /// provider's mark, never a loaded avatar or an emoji.</summary>
    public static bool IsProviderAddress(string identity)
    {
        int at = identity.LastIndexOf('@');
        return at >= 0 && identity[..at] is "noreply" or "no-reply" or "commits-noreply"
            && identity[(at + 1)..] is "github.com" or "gitlab.com" or "bitbucket.org" or "codeberg.org" or "dev.azure.com";
    }

    /// <summary>Whether an author's identity may load a real avatar: not without an email (<c>name:</c>), not a
    /// provider's own address (<see cref="IsProviderAddress"/>), and not when the email spells an owner or avatar URL
    /// identity (<c>owner:</c>, <c>avatar:</c>), which never loads that URL.</summary>
    public static bool IsAuthorLoadable(string identity) =>
        !identity.StartsWith("name:", StringComparison.Ordinal) && !identity.StartsWith("owner:", StringComparison.Ordinal)
        && !identity.StartsWith("avatar:", StringComparison.Ordinal) && !IsProviderAddress(identity);

    /// <summary>
    /// <c>avatar:&lt;url&gt;</c> for an https <paramref name="url"/> (as given: paths are case-sensitive) on
    /// <paramref name="host"/> (with its port, if any; <see cref="HostingHttp.IsHttpsUrlOnHost"/>), gitlab.com's and
    /// bitbucket.org's also on gravatar.com (or a subdomain), bitbucket.org's on Atlassian's avatar service
    /// <c>*.atl-paas.net</c>; null for any other URL (AvatarStore.hostedIdentity). Windows: also null for a URL with
    /// an upper-case scheme, userinfo, a backslash, a space or a non-ASCII character, an explicit port on the gravatar.com and atl-paas.net
    /// branches, more than <see cref="MaxUrlLength"/> characters, or a token-shaped part
    /// (<see cref="DisplayText.RedactSecrets"/>).
    /// </summary>
    public static string? HostedIdentity(string? url, string host)
    {
        if (url is null || url.Length > MaxUrlLength || RawAuthority(url) is not { } authority
            || !string.Equals(DisplayText.RedactSecrets(url), url, StringComparison.Ordinal)
            || !Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) || parsed.Scheme != Uri.UriSchemeHttps
            || parsed.UserInfo.Length > 0 || parsed.Host.Length == 0)
        {
            return null;
        }

        string lowered = host.ToLowerInvariant();
        if (HostingHttp.IsHttpsUrlOnHost(url, lowered))
            return "avatar:" + url;

        // The raw host and the parsed one must agree, so the two parsers never read different hosts.
        string avatarHost = parsed.Host.ToLowerInvariant();
        if (authority.Contains(':', StringComparison.Ordinal)
            || !string.Equals(authority.ToLowerInvariant(), avatarHost, StringComparison.Ordinal))
        {
            return null;
        }

        bool isGravatar = avatarHost == "gravatar.com" || avatarHost.EndsWith(".gravatar.com", StringComparison.Ordinal);
        bool gravatar = lowered is "gitlab.com" or "bitbucket.org" && isGravatar;
        // Bitbucket Cloud's accounts: their avatars are on Atlassian's avatar service.
        bool atlassian = lowered == "bitbucket.org" && avatarHost.EndsWith(".atl-paas.net", StringComparison.Ordinal);
        return gravatar || atlassian ? "avatar:" + url : null;
    }

    /// <summary>
    /// The key a hosted account's picture URL is remembered and looked up by (<paramref name="host"/> lowercased).
    /// Bitbucket Cloud (bitbucket.org): <c>host|id:&lt;id&gt;</c>, and null without an id, because a login there (the
    /// nickname, else the display name) is not unique, so an account known only by it keeps its drawn avatar. Any other
    /// host (its logins are unique): <c>host|login:&lt;login lowercased&gt;</c>, null for an empty login.
    /// </summary>
    public static string? HostedAccountKey(string host, string login, long? id)
    {
        string lowered = host.ToLowerInvariant();
        if (lowered == "bitbucket.org")
            return id is > 0 ? lowered + "|id:" + id.Value.ToString(CultureInfo.InvariantCulture) : null;
        return login.Length == 0 ? null : lowered + "|login:" + login.ToLowerInvariant();
    }

    /// <summary>The lowercase hex SHA-256 of <paramref name="identity"/>: Gravatar's key and the cache files' name.</summary>
    public static string Hash(string identity) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));

    /// <summary>
    /// The avatar's URL at <paramref name="pixels"/> (AvatarLoader.url): Gravatar by hash
    /// (<c>https://gravatar.com/avatar/&lt;hash&gt;?s=&lt;pixels&gt;&amp;d=404</c>), or for a GitHub noreply address the
    /// GitHub avatar by id (<c>&lt;id&gt;+&lt;login&gt;@</c>, an id of 1 to 20 ASCII digits) or by login (a bot without
    /// its id loses its <c>[bot]</c>), or an account's avatar URL (<c>avatar:&lt;https URL&gt;</c>). Null for a
    /// <c>name:</c> or <c>owner:</c> identity, a GitHub address with neither a valid id nor a valid login, or an avatar
    /// URL that is not https (Windows: or has userinfo, a non-ASCII host (<see cref="IsFetchable"/>) or a
    /// non-printable character). A private or local host is allowed here: only a redirect to one is refused.
    /// </summary>
    public static Uri? Url(string identity, int pixels)
    {
        if (identity.StartsWith("name:", StringComparison.Ordinal) || identity.StartsWith("owner:", StringComparison.Ordinal))
            return null;
        string size = Math.Max(1, pixels).ToString(CultureInfo.InvariantCulture);
        if (identity.StartsWith("avatar:", StringComparison.Ordinal))
        {
            string text = identity["avatar:".Length..];
            return RawAuthority(text) is not null && Uri.TryCreate(text, UriKind.Absolute, out Uri? url) && IsFetchable(url)
                ? url
                : null;
        }

        if (!identity.EndsWith(GitHubNoReply, StringComparison.Ordinal))
            return new Uri($"https://gravatar.com/avatar/{Hash(identity)}?s={size}&d=404");

        string local = identity[..^GitHubNoReply.Length];
        string? id = null;
        string login = local;
        int plus = local.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            id = local[..plus];
            login = local[(plus + 1)..];
        }

        if (id is { Length: >= 1 and <= 20 } && id.All(char.IsAsciiDigit))
            return new Uri($"https://avatars.githubusercontent.com/u/{id}?s={size}");
        // A bot without its id (`github-actions[bot]@`): the account of the same name has its picture.
        if (login.EndsWith("[bot]", StringComparison.Ordinal))
            login = login[..^"[bot]".Length];
        return IsValidLogin(login) ? new Uri($"https://avatars.githubusercontent.com/{login}?s={size}") : null;
    }

    /// <summary><c>[A-Za-z0-9-]{1,39}</c> (AvatarLoader.isValidLogin).</summary>
    internal static bool IsValidLogin(string login) =>
        login.Length is >= 1 and <= 39 && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    /// <summary>Whether <paramref name="url"/> may be requested: absolute https, no userinfo, an ASCII host (the Mac's
    /// HTTPSOnly, plus the Windows userinfo and host checks). A local host passes: a start URL there is the account's
    /// own; a redirect to one from another authority is refused apart (<see cref="IsLocalHost"/>).</summary>
    internal static bool IsFetchable(Uri url) =>
        url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0 && url.Host.Length > 0
        && url.Host.All(char.IsAscii) && string.Equals(url.IdnHost, url.Host, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Windows: whether <paramref name="url"/>'s host is an IP literal (IPv4 or IPv6, bracketed or not),
    /// <c>localhost</c>, a single label (no dot: an intranet name), or ends in <c>.localhost</c>, <c>.local</c> or
    /// <c>.internal</c>. Stricter than the Mac's
    /// HTTPSOnly: a redirect never takes a load to such a host from another one (a blind GET to a loopback or private
    /// host). A URL that starts there is the account's own (a self-managed host on a private name or address, which
    /// <see cref="HostedIdentity"/> allows only as the account's host) and loads.
    /// </summary>
    private static bool IsLocalHost(Uri url)
    {
        if (url.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6)
            return true;
        string host = url.Host.TrimEnd('.').ToLowerInvariant();
        return host.Length == 0 || !host.Contains('.', StringComparison.Ordinal)
            || IPAddress.TryParse(host.Trim('[', ']'), out _) || host == "localhost"
            || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal);
    }

    /// <summary>The authority of <paramref name="url"/> as written (after <c>https://</c>, up to the first <c>/</c>,
    /// <c>?</c> or <c>#</c>), when the text is printable ASCII without a backslash or space, starts with
    /// <c>https://</c> and its authority has no userinfo; null otherwise.</summary>
    private static string? RawAuthority(string url)
    {
        const string scheme = "https://";
        if (!url.StartsWith(scheme, StringComparison.Ordinal) || !url.All(c => c is >= '!' and <= '~' and not '\\'))
            return null;
        string rest = url[scheme.Length..];
        int end = rest.IndexOfAny(['/', '?', '#']);
        string authority = end < 0 ? rest : rest[..end];
        return authority.Length == 0 || authority.Contains('@', StringComparison.Ordinal) ? null : authority;
    }

    /// <summary>
    /// GETs <paramref name="url"/> with <paramref name="client"/> (<see cref="HostingHttp.Client"/> when null, read now),
    /// anonymously: no <c>Authorization</c>, no cookie (the client's handler keeps none). Follows up to
    /// <see cref="HostingHttp.MaxRedirects"/> redirects, each only to a URL <see cref="IsFetchable"/> accepts; a 404 is
    /// <see cref="AvatarFetchResult.NotFound"/>, a 200 whose body (and <c>Content-Length</c>) is at most
    /// <see cref="MaxBytes"/> is <see cref="AvatarFetchResult.Found"/>, anything else
    /// <see cref="AvatarFetchResult.Failed"/>. Tells <see cref="FetchObserver"/> once, as the load ends, with
    /// <paramref name="url"/> and the final status (0 when none came). Gives up after
    /// <see cref="LoadTimeout"/> (<see cref="RequestTimeout"/> per request). Throws only
    /// <paramref name="cancellationToken"/>'s cancellation. Any thread.
    /// </summary>
    public static async Task<AvatarFetch> FetchAsync(
        Uri url, HttpClient? client = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!IsFetchable(url))
            return new(AvatarFetchResult.Failed, null);
        client ??= HostingHttp.Client;
        Action<Uri, int>? observer = FetchObserver;
        int status = 0;
        try
        {
            using var load = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            load.CancelAfter(LoadTimeout);
            Uri current = url;
            for (int redirects = 0; ; redirects++)
            {
                using var hop = CancellationTokenSource.CreateLinkedTokenSource(load.Token);
                hop.CancelAfter(RequestTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, current);
                using HttpResponseMessage response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, hop.Token).ConfigureAwait(false);
                status = (int)response.StatusCode;
                if (RedirectStatuses.Contains(status))
                {
                    if (redirects == HostingHttp.MaxRedirects || response.Headers.Location is not { } location
                        || !Uri.TryCreate(current, location, out Uri? target) || !IsFetchable(target)
                        || (IsLocalHost(target) && !string.Equals(target.Authority, url.Authority, StringComparison.OrdinalIgnoreCase)))
                    {
                        return new(AvatarFetchResult.Failed, null);
                    }

                    current = target;
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                    return new(AvatarFetchResult.NotFound, null);
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > MaxBytes)
                    return new(AvatarFetchResult.Failed, null);
                byte[]? body = await ReadCappedAsync(response.Content, hop.Token).ConfigureAwait(false);
                return body is null ? new(AvatarFetchResult.Failed, null) : new(AvatarFetchResult.Found, body);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException
            or InvalidOperationException or UriFormatException)
        {
            return new(AvatarFetchResult.Failed, null);
        }
        finally
        {
            observer?.Invoke(url, status);
        }
    }

    /// <summary>The body when it is at most <see cref="MaxBytes"/>; null when longer.</summary>
    private static async Task<byte[]?> ReadCappedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[16 * 1024];
        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                return buffer.ToArray();
            if (buffer.Length + read > MaxBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
    }

    /// <summary>
    /// The real avatar of <paramref name="identity"/> at <paramref name="pixels"/> (AvatarLoader.load): the disk cache's
    /// file when <paramref name="decode"/> takes it, else nothing while a 404 is remembered, else the network
    /// (<see cref="Url"/>, <see cref="FetchAsync"/>): a 404 is remembered, a body <paramref name="decode"/> takes is
    /// written to the cache (and the 404 forgotten). Null: the drawn avatar stays. <paramref name="decode"/> gets bytes
    /// of at most <see cref="MaxBytes"/> and returns null for bytes it refuses. Throws only
    /// <paramref name="cancellationToken"/>'s cancellation. Off the UI thread.
    /// </summary>
    public static async Task<T?> LoadAsync<T>(
        string identity, int pixels, AvatarDiskCache cache, Func<byte[], CancellationToken, Task<T?>> decode,
        HttpClient? client = null, CancellationToken cancellationToken = default)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(decode);
        if (cache.Read(identity, pixels) is { } stored && await decode(stored, cancellationToken).ConfigureAwait(false) is { } image)
            return image;
        if (cache.IsKnownMissing(identity, DateTimeOffset.UtcNow) || Url(identity, pixels) is not { } url)
            return null;

        AvatarFetch fetched = await FetchAsync(url, client, cancellationToken).ConfigureAwait(false);
        if (fetched.Result == AvatarFetchResult.NotFound)
        {
            cache.MarkMissing(identity);
            return null;
        }

        if (fetched.Data is not { } data || await decode(data, cancellationToken).ConfigureAwait(false) is not { } decoded)
            return null;
        cache.Store(identity, pixels, data);
        return decoded;
    }
}

/// <summary>
/// Real avatars on disk (AvatarLoader's files): <c>&lt;hash&gt;-&lt;pixels&gt;.img</c> holds a loaded avatar as it
/// came, <c>&lt;hash&gt;.404</c> marks a 404 for <see cref="AvatarSources.NotFoundTtl"/> from its write time
/// (<see cref="AvatarSources.Hash"/> of the identity: no email in a file name). The folder is created on the first
/// write. Every failure is ignored (a miss). Ported from AvatarStore.swift at 76522de; <see cref="Trim"/> is Windows
/// only. Thread-safe.
/// </summary>
public sealed partial class AvatarDiskCache(string directory)
{
    /// <summary>The cache's folder.</summary>
    public string Directory { get; } = directory;

    /// <summary>The cached avatar's bytes; null when there is none, it is larger than
    /// <see cref="AvatarSources.MaxBytes"/>, or it cannot be read.</summary>
    public byte[]? Read(string identity, int pixels)
    {
        try
        {
            var file = new FileInfo(ImageFile(identity, pixels));
            return file.Exists && file.Length <= AvatarSources.MaxBytes ? File.ReadAllBytes(file.FullName) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether a 404 for <paramref name="identity"/> was marked less than
    /// <see cref="AvatarSources.NotFoundTtl"/> before <paramref name="now"/>.</summary>
    public bool IsKnownMissing(string identity, DateTimeOffset now)
    {
        try
        {
            var marker = new FileInfo(MarkerFile(identity));
            return marker.Exists && now - new DateTimeOffset(marker.LastWriteTimeUtc, TimeSpan.Zero) < AvatarSources.NotFoundTtl;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Writes the loaded avatar (atomically) and forgets a 404 marked before.</summary>
    public void Store(string identity, int pixels, byte[] data)
    {
        try
        {
            AtomicFile.Write(ImageFile(identity, pixels), data);
            File.Delete(MarkerFile(identity));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Marks a 404 now (an empty marker file, its write time the mark's).</summary>
    public void MarkMissing(string identity)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            string marker = MarkerFile(identity);
            File.WriteAllBytes(marker, []);
            File.SetLastWriteTimeUtc(marker, DateTime.UtcNow);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal string ImageFile(string identity, int pixels) =>
        Path.Combine(Directory, $"{AvatarSources.Hash(identity)}-{pixels.ToString(CultureInfo.InvariantCulture)}.img");

    internal string MarkerFile(string identity) => Path.Combine(Directory, AvatarSources.Hash(identity) + ".404");

    /// <summary>
    /// Windows: the cache's trim (the Mac's has no size cap). 404 markers older than
    /// <see cref="AvatarSources.NotFoundTtl"/> before <paramref name="now"/> go; when its pictures take more than
    /// <paramref name="cap"/> bytes, the oldest written go until they take at most <paramref name="target"/>. Only the
    /// folder's own files whose names the cache writes (<see cref="CacheName"/>), never a subfolder, a link or a
    /// device, nothing for a folder that is itself a link. A file that can't be read or deleted is left. Returns the
    /// pictures' bytes left. Any thread.
    /// </summary>
    public long Trim(long cap, long target, DateTimeOffset now)
    {
        var folder = new DirectoryInfo(Directory);
        if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return 0;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device,
        };
        var pictures = new List<FileInfo>();
        long total = 0;
        foreach (FileInfo file in folder.EnumerateFiles("*", options))
        {
            if (!CacheName().IsMatch(file.Name))
                continue;
            if (file.Name.EndsWith(".404", StringComparison.Ordinal))
            {
                if (now - new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero) >= AvatarSources.NotFoundTtl)
                    TryDelete(file);
                continue;
            }

            pictures.Add(file);
            total += file.Length;
        }

        if (total <= cap)
            return total;
        foreach (FileInfo file in pictures.OrderBy(file => file.LastWriteTimeUtc))
        {
            if (total <= target)
                break;
            long length = file.Length;
            if (TryDelete(file))
                total -= length;
        }

        return total;
    }

    private static bool TryDelete(FileInfo file)
    {
        try
        {
            file.Delete();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The cache's own file names: a picture (<c>&lt;hash&gt;-&lt;pixels&gt;.img</c>) and a 404 marker
    /// (<c>&lt;hash&gt;.404</c>).</summary>
    [GeneratedRegex(@"^[0-9a-f]{64}(-[0-9]{1,4}\.img|\.404)$", RegexOptions.CultureInvariant)]
    private static partial Regex CacheName();
}
