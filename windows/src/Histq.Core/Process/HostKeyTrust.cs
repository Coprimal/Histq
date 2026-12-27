// Backs the "Trust host" action: ssh runs with `BatchMode=yes`, so an unknown host key fails with a HostKey GitError
// instead of prompting. The Rust core (core/histq-core/src/hostkey.rs) finds the host (from the error or the remote
// URL), scans its keys with `ssh-keyscan`, fingerprints them for the user to compare, and makes the bytes to append to
// known_hosts. It refuses a key when known_hosts already holds a different key of the same type for that host (a changed
// key may be an attack: the user must sort it out by hand). Only when the user confirms does this file append those
// bytes; it never edits or removes a line. A known_hosts that is a link (a symlink or junction) is refused; a missing one
// is created owner-only. The ssh-keyscan path comes from SshTools (tests pass their own).
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;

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
public sealed class HostKeyTrust(IReadOnlyDictionary<string, string> environment, SshTools? tools = null)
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
    public static Host? HostFromGitError(GitError error) => ReadError(error)?.Host;

    /// <summary>True when ssh reported a changed key (a possible attack): the UI must warn instead of offering a plain
    /// "Trust host".</summary>
    public static bool IsKeyChanged(GitError error) => ReadError(error)?.KeyChanged ?? false;

    private static ErrorReply? ReadError(GitError error) =>
        error.Kind == GitErrorKind.HostKey
            ? NativeCore.Call(
                CoreMessage.Request("hostkey.from_error", new { error.StderrTail }), reply => reply.Decode<ErrorReply>())
            : null;

    private sealed record ErrorReply(Host? Host, bool KeyChanged);

    /// <summary>
    /// The ssh host of a remote URL: <c>ssh://[user@]host[:port]/path</c> (also <c>git+ssh://</c>, <c>ssh+git://</c>,
    /// <c>[v6]</c> hosts) or scp-like <c>[user@]host:path</c>. Null for other transports and local paths.
    /// </summary>
    public static Host? HostFromRemoteUrl(string url) =>
        // A drive letter starts a path on every OS here, not only on Windows.
        NativeCore.Call(
            CoreMessage.Request("hostkey.from_url", new { url, drives = true }), reply => reply.Decode<UrlReply>()).Host;

    private sealed record UrlReply(Host? Host);

    /// <summary>
    /// Throws unless <paramref name="host"/> is safe to pass to ssh-keyscan and to write into known_hosts. Only host-name
    /// and IP characters are allowed (<c>:</c> for an IPv6 literal), so a written line can never carry known_hosts
    /// pattern syntax (<c>*</c>, <c>?</c>, <c>!</c>, <c>[</c>, <c>]</c>, <c>|</c>, <c>@</c>, <c>,</c>, <c>#</c>) or
    /// whitespace.
    /// </summary>
    public static void Validate(Host host)
    {
        try
        {
            NativeCore.Call(CoreMessage.Request("hostkey.check", new { host.Name, host.Port }), _ => true);
        }
        catch (CoreException error)
        {
            throw From(error, host);
        }
    }

    // Scan and trust.

    /// <summary>Scans the host's keys and fingerprints them. Writes nothing.</summary>
    public async Task<Scan> ScanAsync(Host host, CancellationToken ct = default)
    {
        Validate(host);
        var keyscan = _tools.Keyscan ?? throw HostKeyTrustError.ToolNotFound(SshTools.FileName(SshTool.Keyscan));
        GitRunner.RequireLaunchable(keyscan, environment);
        CoreMessage reply;
        try
        {
            reply = await NativeCore.RunAsync(CoreMessage.Request("hostkey.scan", new
            {
                program = keyscan,
                cwd = Path.GetTempPath(),
                env = environment,
                stopMode = "kill_tree",
                host = new { host.Name, host.Port },
            }), ct).ConfigureAwait(false);
        }
        catch (CoreException error)
        {
            throw From(error, host);
        }

        return new Scan(host, reply.Decode<ScanReply>().Keys);
    }

    private sealed record ScanReply(Key[] Keys);

    /// <summary>
    /// Appends the scan's lines to <paramref name="knownHosts"/> (<see cref="DefaultKnownHosts"/> when null), creating it
    /// owner-only (and its folder, mode 700 off Windows) when missing. Existing bytes are never changed; a missing final
    /// newline is added before the new lines. Throws <see cref="HostKeyTrustError"/> and writes nothing when the file is a
    /// link, or already holds a different key of a scanned type for the host.
    /// </summary>
    public static void Trust(Scan scan, string? knownHosts = null)
    {
        // A Scan can be built by hand. The core checks its host, that it has keys, and that each line is one key of the
        // host: here already, so that a wrong scan creates no file. The type beside a line is not in it.
        Addition(scan, []);
        if (scan.Keys.Any(key => key.Line.Split(' ')[1] != key.Type))
        {
            throw new ArgumentException(NotALine, nameof(scan));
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
        stream.Write(Addition(scan, existing));
    }

    // Helpers.

    private const string NotALine = "A key is not a known_hosts line for the scanned host.";

    /// <summary>What to append to a known_hosts that holds <paramref name="existing"/>.</summary>
    private static byte[] Addition(Scan scan, byte[] existing)
    {
        try
        {
            return NativeCore.Call(
                CoreMessage.Request("hostkey.addition", new
                {
                    host = new { scan.Host.Name, scan.Host.Port },
                    lines = scan.Keys.Select(key => key.Line),
                }, existing),
                reply => reply.Bytes.ToArray());
        }
        catch (CoreException error)
        {
            throw error.Kind == "invalid_message" ? new ArgumentException(NotALine, nameof(scan)) : From(error, scan.Host);
        }
    }

    /// <summary>The core's error as one of this file; one of the scan's process is a <see cref="GitError"/>.</summary>
    private static Exception From(CoreException error, Host host) => error.Kind switch
    {
        "invalid_host" => HostKeyTrustError.InvalidHost(host.Name),
        "invalid_port" => HostKeyTrustError.InvalidPort(host.Port ?? 22),
        "no_keys" => HostKeyTrustError.NoKeys(host.KnownHostsName),
        "key_changed" => HostKeyTrustError.KeyChanged(host.KnownHostsName),
        _ => GitError.From(error),
    };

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
}
