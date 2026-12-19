// Backs the "Trust host" action: ssh runs with `BatchMode=yes`, so an unknown host key fails with a HostKey GitError
// instead of prompting. HostKeyTrust finds the host (from the error or the remote URL), scans its keys with
// `ssh-keyscan`, fingerprints them (SHA256 of the key blob, as `ssh-keygen -lf` prints it) for the user to compare,
// and only when the user confirms appends exactly those lines to known_hosts. It never edits or removes a line, and it
// refuses to add a key when known_hosts already holds a different key of the same type for that host (a changed key
// may be an attack: the user must sort it out by hand). A known_hosts that is a link (a symlink or junction) is refused;
// a missing one is created owner-only. The ssh-keyscan path comes from SshTools (tests pass their own). Ported from
// HostKeyTrust.swift at 24127bc; unlike the Mac, fingerprints are computed here (no `ssh-keygen -lf -` per key) and
// trust checks known_hosts for a changed key.
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Histq.Core;

/// <summary>Why a host was not scanned or trusted (the cases of <see cref="HostKeyTrustError"/>).</summary>
public enum HostKeyTrustErrorKind
{
    /// <summary>Empty, starting with <c>-</c>, or with a character other than ASCII letters, digits, <c>.</c>, <c>-</c>,
    /// <c>_</c> and <c>:</c>.</summary>
    InvalidHost,

    /// <summary>Not in 1-65535.</summary>
    InvalidPort,

    /// <summary>ssh-keyscan printed no usable key for the host.</summary>
    NoKeys,

    /// <summary>ssh-keyscan is not available.</summary>
    ToolNotFound,

    /// <summary>known_hosts already holds a different key of the same type for the host; nothing was written.</summary>
    KeyChanged,

    /// <summary>known_hosts is a link (a symlink or junction); nothing was written.</summary>
    ReparsePoint,
}

/// <summary>Why a host was not scanned or trusted. Equal when the kind and its value are equal.</summary>
public sealed class HostKeyTrustError : Exception, IEquatable<HostKeyTrustError>
{
    private HostKeyTrustError(HostKeyTrustErrorKind kind, string value, string message)
        : base(message)
    {
        Kind = kind;
        Value = value;
    }

    public HostKeyTrustErrorKind Kind { get; }

    /// <summary>The host, port, tool name or path the error is about (raw: sanitize to show it).</summary>
    public string Value { get; }

    public static HostKeyTrustError InvalidHost(string host) =>
        new(HostKeyTrustErrorKind.InvalidHost, host, $"The host name is not allowed: {Shown(host)}");

    public static HostKeyTrustError InvalidPort(int port) =>
        new(HostKeyTrustErrorKind.InvalidPort, port.ToString(CultureInfo.InvariantCulture), $"The port {port} is not allowed.");

    public static HostKeyTrustError NoKeys(string host) =>
        new(HostKeyTrustErrorKind.NoKeys, host, $"{Shown(host)} sent no usable host key.");

    public static HostKeyTrustError ToolNotFound(string tool) =>
        new(HostKeyTrustErrorKind.ToolNotFound, tool, $"{tool} is not available.");

    public static HostKeyTrustError KeyChanged(string host) =>
        new(HostKeyTrustErrorKind.KeyChanged, host,
            $"known_hosts already has a different key for {Shown(host)}; it is not replaced.");

    public static HostKeyTrustError ReparsePoint(string path) =>
        new(HostKeyTrustErrorKind.ReparsePoint, path, $"{Shown(path)} is a link; nothing is written there.");

    private static string Shown(string text) => DisplayText.Sanitize(text, 200);

    public bool Equals(HostKeyTrustError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as HostKeyTrustError);

    public override int GetHashCode() => HashCode.Combine(Kind, StringComparer.Ordinal.GetHashCode(Value));
}

/// <summary>Scans a host's keys and appends them to known_hosts once the user trusts them.</summary>
/// <param name="environment">The complete environment of ssh-keyscan (nothing is inherited).</param>
/// <param name="tools">The SSH tools; <see cref="SshTools.Default"/> when null.</param>
public sealed partial class HostKeyTrust(IReadOnlyDictionary<string, string> environment, SshTools? tools = null)
{
    /// <param name="Port">null = the default port 22.</param>
    public sealed record Host(string Name, int? Port = null)
    {
        /// <summary>How known_hosts names it: <c>name</c>, or <c>[name]:port</c> for another port.</summary>
        public string KnownHostsName =>
            Port is { } port && port != 22 ? string.Create(CultureInfo.InvariantCulture, $"[{Name}]:{port}") : Name;
    }

    /// <summary>A host found for a failed fetch, with the remote it came from (null when ssh named the host).</summary>
    public sealed record RemoteHost(string? Remote, Host Host);

    /// <summary>Finds the host(s) a Trust Host dialog may scan, off the UI thread: none (Histq cannot tell), one (the
    /// guess, said with its remote), or one per ssh remote when ssh named none and several remotes have one (no
    /// guess: the user picks).</summary>
    public delegate Task<IReadOnlyList<RemoteHost>> Resolver(CancellationToken ct);

    /// <param name="Line">The known_hosts line (<c>&lt;host&gt; &lt;type&gt; &lt;base64&gt;</c>), appended as is by
    /// <see cref="Trust"/>.</param>
    /// <param name="Fingerprint"><c>SHA256:...</c>, as <c>ssh-keygen -lf</c> prints it.</param>
    public sealed record Key(string Line, string Type, string Fingerprint)
    {
        /// <summary>The base64 key blob (the line's last field).</summary>
        public string Blob => Line[(Line.LastIndexOf(' ') + 1)..];
    }

    public sealed record Scan(Host Host, IReadOnlyList<Key> Keys);

    /// <summary>The key types asked for, in <c>ssh-keyscan -t</c> order.</summary>
    internal const string ScanTypes = "ed25519,ecdsa,rsa";

    internal static readonly HashSet<string> AllowedKeyTypes = new(StringComparer.Ordinal)
    {
        "ssh-ed25519", "ecdsa-sha2-nistp256", "ecdsa-sha2-nistp384", "ecdsa-sha2-nistp521", "ssh-rsa",
    };

    private readonly SshTools _tools = tools ?? SshTools.Default;

    /// <summary><c>%USERPROFILE%\.ssh\known_hosts</c> (<c>~/.ssh/known_hosts</c> off Windows).</summary>
    public static string DefaultKnownHosts =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "known_hosts");

    // Finding the host.

    /// <summary>
    /// The host of a <see cref="GitErrorKind.HostKey"/> error (<c>No &lt;type&gt; host key is known for &lt;host&gt; and
    /// ...</c>, <c>Host key for &lt;host&gt; has changed ...</c>); null for other errors or when ssh did not name it (use
    /// the remote URL then).
    /// </summary>
    public static Host? HostFromGitError(GitError error)
    {
        if (error.Kind != GitErrorKind.HostKey)
        {
            return null;
        }

        foreach (var pattern in new[] { KnownForPattern(), ChangedPattern() })
        {
            var match = pattern.Match(error.StderrTail);
            if (match.Success)
            {
                return ParseHostToken(match.Groups[1].Value);
            }
        }

        return null;
    }

    /// <summary>True when ssh reported a changed key (a possible attack): the UI must warn instead of offering a plain
    /// "Trust host".</summary>
    public static bool IsKeyChanged(GitError error) =>
        error.Kind == GitErrorKind.HostKey
        && (error.StderrTail.Contains("REMOTE HOST IDENTIFICATION HAS CHANGED", StringComparison.Ordinal)
            || error.StderrTail.Contains("has changed and you have", StringComparison.Ordinal));

    /// <summary>
    /// The ssh host of a remote URL: <c>ssh://[user@]host[:port]/path</c> (also <c>git+ssh://</c>, <c>ssh+git://</c>,
    /// <c>[v6]</c> hosts) or scp-like <c>[user@]host:path</c>. Null for other transports and local paths.
    /// </summary>
    public static Host? HostFromRemoteUrl(string url)
    {
        foreach (var scheme in new[] { "ssh://", "git+ssh://", "ssh+git://" })
        {
            if (!url.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = url[scheme.Length..];
            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            if (slash >= 0)
            {
                rest = rest[..slash];
            }

            var at = rest.LastIndexOf('@');
            return ParseAuthority(at >= 0 ? rest[(at + 1)..] : rest);
        }

        if (url.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        // scp-like: a colon before any slash; `./a:b`, `/a:b` and a one-letter drive (`C:\x`, `C:/x`) are paths.
        // A bracketed host (`git@[::1]:path`) holds colons of its own: the path starts after its `]`. The part after
        // the host is a path, never a port (git reads `host:2222` as the folder 2222).
        var colon = ScpColon(url);
        if (colon < 0 || url.AsSpan(0, colon).Contains('/') || RemoteUrl.IsDriveLetter(url, colon))
        {
            return null;
        }

        var authority = url[..colon];
        var userAt = authority.LastIndexOf('@');
        if (userAt >= 0)
        {
            authority = authority[(userAt + 1)..];
        }

        if (authority.Length >= 2 && authority.StartsWith('[') && authority.EndsWith(']'))
        {
            authority = authority[1..^1];
        }

        return authority.Length == 0 ? null : new Host(authority.ToLowerInvariant());
    }

    /// <summary>The index of the colon that ends the host of an scp-like URL: the first one, or the first after the
    /// closing <c>]</c> of a bracketed host (the one in the user part is skipped); -1 when there is none.</summary>
    private static int ScpColon(string url)
    {
        var start = url.LastIndexOf('@', Math.Max(url.IndexOf(':', StringComparison.Ordinal), 0)) + 1;
        if (start < url.Length && url[start] == '[' && url.IndexOf(']', start) is var close and > 0)
        {
            return url.IndexOf(':', close);
        }

        return url.IndexOf(':', StringComparison.Ordinal);
    }

    /// <summary>
    /// Throws unless <paramref name="host"/> is safe to pass to ssh-keyscan and to write into known_hosts. Only host-name
    /// and IP characters are allowed (<c>:</c> for an IPv6 literal), so a written line can never carry known_hosts
    /// pattern syntax (<c>*</c>, <c>?</c>, <c>!</c>, <c>[</c>, <c>]</c>, <c>|</c>, <c>@</c>, <c>,</c>, <c>#</c>) or
    /// whitespace.
    /// </summary>
    public static void Validate(Host host)
    {
        var name = host.Name;
        if (name.Length == 0 || name.StartsWith('-')
            || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ':'))
        {
            throw HostKeyTrustError.InvalidHost(name);
        }

        if (host.Port is { } port && port is < 1 or > 65535)
        {
            throw HostKeyTrustError.InvalidPort(port);
        }
    }

    // Scan and trust.

    /// <summary>Scans the host's keys and fingerprints them. Writes nothing.</summary>
    public async Task<Scan> ScanAsync(Host host, CancellationToken ct = default)
    {
        Validate(host);
        var keyscan = _tools.Keyscan ?? throw HostKeyTrustError.ToolNotFound(SshTools.FileName(SshTool.Keyscan));
        List<string> args = ["-T", "5"];
        if (host.Port is { } port)
        {
            args.AddRange(["-p", port.ToString(CultureInfo.InvariantCulture)]);
        }

        args.AddRange(["-t", ScanTypes, "--", host.Name]);
        var output = await new GitRunner(keyscan).RunAsync(
            args, Path.GetTempPath(), environment, timeout: TimeSpan.FromSeconds(20), allowedExitCodes: [0, 1],
            maxStdoutBytes: 1024 * 1024, ct: ct).ConfigureAwait(false);
        var keys = KeyLines(output.Text, host)
            .Select(line => new Key(line.Line, line.Type, Fingerprint(line.Line.Split(' ')[2])))
            .ToList();
        return keys.Count > 0 ? new Scan(host, keys) : throw HostKeyTrustError.NoKeys(host.KnownHostsName);
    }

    /// <summary>
    /// Appends the scan's lines to <paramref name="knownHosts"/> (<see cref="DefaultKnownHosts"/> when null), creating it
    /// owner-only (and its folder, mode 700 off Windows) when missing. Existing bytes are never changed; a missing final
    /// newline is added before the new lines. Throws <see cref="HostKeyTrustError"/> and writes nothing when the file is a
    /// link, or already holds a different key of a scanned type for the host.
    /// </summary>
    public static void Trust(Scan scan, string? knownHosts = null)
    {
        Validate(scan.Host);
        if (scan.Keys.Count == 0)
        {
            throw HostKeyTrustError.NoKeys(scan.Host.KnownHostsName);
        }

        // A Scan can be built by hand: each line must still be one key line for this host, as ScanAsync keeps them.
        if (scan.Keys.Any(key => KeyLines(key.Line, scan.Host) is not [var line] || line != (key.Line, key.Type)))
        {
            throw new ArgumentException("A key is not a known_hosts line for the scanned host.", nameof(scan));
        }

        var path = knownHosts ?? DefaultKnownHosts;
        if (SshKeyGenerator.IsUncOrDevicePath(path))
        {
            throw new ArgumentException($"{path} is a UNC or device path.", nameof(knownHosts));
        }

        if (SshKeyGenerator.EntryExists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
        {
            throw HostKeyTrustError.ReparsePoint(path);
        }

        var folder = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using var stream = OpenOrCreateOwnerOnly(path);
        var existing = new byte[stream.Length];
        stream.ReadExactly(existing);
        if (HasChangedKey(Encoding.UTF8.GetString(existing), scan))
        {
            throw HostKeyTrustError.KeyChanged(scan.Host.KnownHostsName);
        }

        var text = string.Join('\n', scan.Keys.Select(key => key.Line)) + "\n";
        if (existing.Length > 0 && existing[^1] != (byte)'\n')
        {
            text = "\n" + text;
        }

        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    // Helpers.

    /// <summary>
    /// The lines of ssh-keyscan output naming exactly <paramref name="host"/> with an allowed key type and a base64 key,
    /// with their type; comments and anything else are dropped. Lines end at <c>\n</c> or <c>\r</c> (Windows' tools may
    /// print CRLF).
    /// </summary>
    internal static IReadOnlyList<(string Line, string Type)> KeyLines(string output, Host host)
    {
        var result = new List<(string, string)>();
        foreach (var raw in output.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = raw.Split(' ');
            if (fields.Length == 3 && string.Equals(fields[0], host.KnownHostsName, StringComparison.OrdinalIgnoreCase)
                && AllowedKeyTypes.Contains(fields[1]) && IsBase64(fields[2]))
            {
                result.Add((raw, fields[1]));
            }
        }

        return result;
    }

    /// <summary><c>SHA256:</c> and the unpadded base64 of the SHA-256 of the key blob, as <c>ssh-keygen -lf</c> prints it.</summary>
    internal static string Fingerprint(string blob) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(blob))).TrimEnd('=');

    /// <summary>
    /// Whether a line of <paramref name="knownHosts"/> names the scan's host (a plain or <c>*</c>/<c>?</c> pattern, case
    /// ignored, <c>!</c> negations honoured, or a hashed <c>|1|salt|hash</c> entry) with one of the scanned key types and
    /// a different key: ssh would then report the host key as changed. Marker lines (<c>@cert-authority</c>,
    /// <c>@revoked</c>) and comments are skipped.
    /// </summary>
    internal static bool HasChangedKey(string knownHosts, Scan scan)
    {
        var name = scan.Host.KnownHostsName.ToLowerInvariant();
        foreach (var raw in knownHosts.Split('\n'))
        {
            var fields = raw.Split([' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || fields[0].StartsWith('#') || fields[0].StartsWith('@') || !HostsMatch(fields[0], name))
            {
                continue;
            }

            if (scan.Keys.Any(key => string.Equals(key.Type, fields[1], StringComparison.Ordinal)
                                     && !string.Equals(key.Blob, fields[2], StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether the comma-separated <paramref name="patterns"/> of a known_hosts line match the lower-case
    /// <paramref name="name"/>: one positive pattern matches and no negated one does.</summary>
    private static bool HostsMatch(string patterns, string name)
    {
        var matched = false;
        foreach (var pattern in patterns.Split(','))
        {
            if (pattern.StartsWith("|1|", StringComparison.Ordinal))
            {
                matched |= HashedMatch(pattern, name);
                continue;
            }

            var negated = pattern.StartsWith('!');
            if (!GlobMatch(negated ? pattern[1..].ToLowerInvariant() : pattern.ToLowerInvariant(), name))
            {
                continue;
            }

            if (negated)
            {
                return false;
            }

            matched = true;
        }

        return matched;
    }

    /// <summary>A hashed entry <c>|1|&lt;salt&gt;|&lt;hash&gt;</c>: HMAC-SHA1 of the name keyed with the salt.</summary>
    private static bool HashedMatch(string pattern, string name)
    {
        var parts = pattern.Split('|');
        if (parts.Length != 4)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var hash = Convert.FromBase64String(parts[3]);
            return CryptographicOperations.FixedTimeEquals(HMACSHA1.HashData(salt, Encoding.UTF8.GetBytes(name)), hash);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Whether <paramref name="text"/> matches <paramref name="pattern"/>, where <c>*</c> is any run and
    /// <c>?</c> any one character.</summary>
    private static bool GlobMatch(string pattern, string text)
    {
        int p = 0, t = 0, star = -1, resume = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                resume = t;
            }
            else if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == text[t]))
            {
                p++;
                t++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                t = ++resume;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;
    }

    /// <summary>Plain base64 (letters, digits, <c>+</c>, <c>/</c>, padding): no whitespace, which the decoders skip.</summary>
    private static bool IsBase64(string text) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '+' or '/' or '=')
        && System.Buffers.Text.Base64.IsValid(text);

    /// <summary>Opens <paramref name="path"/> to read and append, creating it owner-only when missing (in one step: the
    /// access list or mode is set as the file is made).</summary>
    private static FileStream OpenOrCreateOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return OpenOrCreateWindows(path);
        }

        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.Read,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }

    [SupportedOSPlatform("windows")]
    private static FileStream OpenOrCreateWindows(string path) =>
        new FileInfo(path).Create(
            FileMode.OpenOrCreate, FileSystemRights.Read | FileSystemRights.Write, FileShare.Read, 4096, FileOptions.None,
            OwnerOnlyFile.Security());

    /// <summary><c>host</c>, <c>[host]:port</c>, or <c>host:port</c> (one colon only: a bare IPv6 address has several).
    /// The name is lower case, as ssh matches known_hosts.</summary>
    private static Host? ParseHostToken(string token)
    {
        if (token.StartsWith('[') && token.IndexOf(']', StringComparison.Ordinal) is var close and > 0)
        {
            var name = token[1..close];
            var rest = token[(close + 1)..];
            int? port = rest.StartsWith(':') && int.TryParse(rest.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value
                : null;
            return name.Length == 0 ? null : new Host(name.ToLowerInvariant(), port);
        }

        return ParseAuthority(token);
    }

    /// <summary><c>host</c>, <c>host:port</c> or <c>[v6]:port</c> (the authority of an ssh URL), lower case.</summary>
    private static Host? ParseAuthority(string authority)
    {
        if (authority.StartsWith('[') && authority.Contains(']', StringComparison.Ordinal))
        {
            return ParseHostToken(authority);
        }

        var parts = authority.Split(':');
        if (parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port))
        {
            return parts[0].Length == 0 ? null : new Host(parts[0].ToLowerInvariant(), port);
        }

        return authority.Length == 0 ? null : new Host(authority.ToLowerInvariant());
    }

    [GeneratedRegex(@"host key is known for (\S+) and")]
    private static partial Regex KnownForPattern();

    [GeneratedRegex(@"Host key for (\S+) has changed")]
    private static partial Regex ChangedPattern();
}
