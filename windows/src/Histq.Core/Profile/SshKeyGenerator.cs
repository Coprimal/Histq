// Backs "Generate key" in the SSH settings: runs `ssh-keygen -t ed25519 -C <comment> -f <path> -N ""` and returns the
// new public key for the user to copy. The key has no passphrase on purpose: `-N <passphrase>` would put the passphrase
// in argv, where any local process can read it, so the UI tells the user to add one later with `ssh-keygen -p -f <path>`.
// The empty `-N` goes through the runner's argument list, which writes an empty argument as `""` on Windows, so both
// Windows' OpenSSH and Git for Windows' ssh-keygen read it as an empty passphrase.
//
// It never replaces a key: an existing private or public key file (even a dangling link, which ssh-keygen would write
// through) or a folder that is a link (a symlink or junction) stops it before anything runs. The comment and path are
// checked first too, so neither can pass for an option nor split the one-line public key, and a UNC or device path is
// refused before anything touches it (ssh would open the server's share). The core does all that (histq_core.h, "NEW
// SSH KEYS"); the checks of the comment and the path are also here, for the dialog. The private key is made owner-only:
// on Windows its inherited access is removed and only the current user keeps full control; elsewhere mode 600. The tool
// path comes from SshTools (tests pass their own). Ported from SSHKeyGenerator.swift at 24127bc.
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Histq.Core;

/// <summary>Why a key was not generated (the cases of <see cref="SshKeyGeneratorError"/>).</summary>
public enum SshKeyGeneratorErrorKind
{
    /// <summary>Starting with <c>-</c>, or containing a control character (a newline would split the public key line).</summary>
    InvalidComment,

    /// <summary>Not absolute, a UNC or device path, a folder, a file name starting with <c>-</c>, or containing a control
    /// character.</summary>
    InvalidPath,

    /// <summary>The private key or its <c>.pub</c> already exists.</summary>
    KeyExists,

    /// <summary>The key's folder is a link (a symlink or junction).</summary>
    ReparsePoint,

    /// <summary>ssh-keygen is not available.</summary>
    ToolNotFound,

    /// <summary>ssh-keygen failed or wrote no readable public key.</summary>
    Failed,
}

/// <summary>Why a key was not generated. Equal when the kind and its value are equal.</summary>
public sealed class SshKeyGeneratorError : Exception, IEquatable<SshKeyGeneratorError>
{
    private SshKeyGeneratorError(SshKeyGeneratorErrorKind kind, string value, string message)
        : base(message)
    {
        Kind = kind;
        Value = value;
    }

    public SshKeyGeneratorErrorKind Kind { get; }

    /// <summary>The comment, path, tool name or ssh-keygen stderr tail the error is about (raw: sanitize to show it).</summary>
    public string Value { get; }

    public static SshKeyGeneratorError InvalidComment(string comment) =>
        new(SshKeyGeneratorErrorKind.InvalidComment, comment, $"The key comment is not allowed: {Shown(comment)}");

    public static SshKeyGeneratorError InvalidPath(string path) =>
        new(SshKeyGeneratorErrorKind.InvalidPath, path, $"The key path is not allowed: {Shown(path)}");

    public static SshKeyGeneratorError KeyExists(string path) =>
        new(SshKeyGeneratorErrorKind.KeyExists, path, $"{Shown(path)} already exists; it is not replaced.");

    public static SshKeyGeneratorError ReparsePoint(string path) =>
        new(SshKeyGeneratorErrorKind.ReparsePoint, path, $"{Shown(path)} is a link; no key is written there.");

    public static SshKeyGeneratorError ToolNotFound(string tool) =>
        new(SshKeyGeneratorErrorKind.ToolNotFound, tool, $"{tool} is not available.");

    public static SshKeyGeneratorError Failed(string detail) =>
        new(SshKeyGeneratorErrorKind.Failed, detail, $"ssh-keygen failed: {Shown(detail)}");

    private static string Shown(string text) => DisplayText.Sanitize(text, 200);

    public bool Equals(SshKeyGeneratorError? other) =>
        other is not null && Kind == other.Kind && string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as SshKeyGeneratorError);

    public override int GetHashCode() => HashCode.Combine(Kind, StringComparer.Ordinal.GetHashCode(Value));
}

/// <summary>Generates ed25519 key pairs with ssh-keygen.</summary>
/// <param name="environment">The complete environment of ssh-keygen (nothing is inherited).</param>
/// <param name="tools">The SSH tools; <see cref="SshTools.Default"/> when null.</param>
public sealed class SshKeyGenerator(IReadOnlyDictionary<string, string> environment, SshTools? tools = null)
{
    private readonly SshTools _tools = tools ?? SshTools.Default;

    /// <summary>
    /// Creates an unencrypted ed25519 key pair at <paramref name="privateKey"/> and <c>privateKey.pub</c> and returns the
    /// public key line (<c>ssh-ed25519 &lt;base64&gt; &lt;comment&gt;</c>, no final newline). <paramref name="privateKey"/>
    /// must be an absolute file path (the UI expands <c>~</c>); a missing folder is created (mode 700 off Windows). Throws
    /// <see cref="SshKeyGeneratorError"/>.
    /// </summary>
    public async Task<string> GenerateAsync(string privateKey, string comment, CancellationToken ct = default)
    {
        ValidateComment(comment);
        ValidatePath(privateKey);
        var wasThere = EntryExists(privateKey);
        try
        {
            return await GeneratePairAsync(privateKey, comment, ct).ConfigureAwait(false);
        }
        catch when (!wasThere)
        {
            // ssh-keygen may have written the key before the cancel or the error.
            RestrictLeftover(privateKey);
            throw;
        }
    }

    private async Task<string> GeneratePairAsync(string privateKey, string comment, CancellationToken ct)
    {
        KeygenReply result;
        try
        {
            if (_tools.Keygen is { } keygen)
            {
                GitRunner.RequireLaunchable(keygen, environment);
            }

            var reply = await NativeCore.RunAsync(CoreMessage.Request("ssh_key.generate", new
            {
                program = _tools.Keygen,
                env = environment,
                stopMode = "kill_tree",
                path = privateKey,
                pathRules = OperatingSystem.IsWindows() ? "windows" : "posix",
                comment,
                refuseLinkFolder = true,
            }), ct).ConfigureAwait(false);
            result = reply.Decode<KeygenReply>();
        }
        catch (GitError error)
        {
            throw Failed(error);
        }
        catch (CoreException error)
        {
            throw From(error, privateKey, comment);
        }

        if (result.ExitCode != 0)
        {
            throw SshKeyGeneratorError.Failed(string.IsNullOrWhiteSpace(result.StderrTail)
                ? $"ssh-keygen exited with {result.ExitCode}"
                : result.StderrTail);
        }

        // Before anything else: ssh-keygen on Windows leaves the access that the folder gives.
        OwnerOnlyFile.Restrict(privateKey);
        var publicKey = privateKey + ".pub";
        string text;
        try
        {
            text = await File.ReadAllTextAsync(publicKey, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw SshKeyGeneratorError.Failed($"no public key at {publicKey}");
        }

        return text.Trim();
    }

    /// <summary>Never throws: the error that ended the run counts. A link is not ssh-keygen's.</summary>
    private static void RestrictLeftover(string privateKey)
    {
        try
        {
            if (new FileInfo(privateKey) is { Exists: true, LinkTarget: null })
            {
                OwnerOnlyFile.Restrict(privateKey);
            }
        }
        catch (Exception)
        {
        }
    }

    private sealed record KeygenReply(int ExitCode, string StderrTail);

    private sealed record ErrorReply(ErrorFields Fields);

    private sealed record ErrorFields(string? Path, string? Message);

    private static Exception From(CoreException error, string privateKey, string comment)
    {
        // Not for every kind: an op that did not start has no message.
        ErrorFields Fields() => CoreMessage.Decode<ErrorReply>(Encoding.UTF8.GetBytes(error.Json)).Fields;
        return error.Kind switch
        {
            "invalid_comment" => SshKeyGeneratorError.InvalidComment(comment),
            "invalid_path" => SshKeyGeneratorError.InvalidPath(privateKey),
            "key_exists" => SshKeyGeneratorError.KeyExists(Fields().Path ?? privateKey),
            "link_folder" => SshKeyGeneratorError.ReparsePoint(Path.GetDirectoryName(privateKey)!),
            "program_missing" => SshKeyGeneratorError.ToolNotFound(SshTools.FileName(SshTool.Keygen)),
            "disk_failed" => new IOException(Fields().Message),
            _ => Failed(GitError.From(error)),
        };
    }

    private static SshKeyGeneratorError Failed(GitError error) =>
        SshKeyGeneratorError.Failed(error.StderrTail.Length > 0 ? error.StderrTail : error.Message);

    // Validation.

    /// <summary>
    /// Throws unless <paramref name="comment"/> is safe as the <c>-C</c> value and as the last field of the public key
    /// line. Empty is allowed (ssh-keygen then writes no comment).
    /// </summary>
    public static void ValidateComment(string comment)
    {
        if (comment.StartsWith('-') || HasControlCharacter(comment))
        {
            throw SshKeyGeneratorError.InvalidComment(comment);
        }
    }

    /// <summary>
    /// Throws unless <paramref name="path"/> is a fully qualified file path that is not a UNC or device path
    /// (<see cref="IsUncOrDevicePath"/>), has no control character, and whose file name does not start with <c>-</c>.
    /// Pure string work: nothing on disk (or on a server) is touched.
    /// </summary>
    public static void ValidatePath(string path)
    {
        var name = path.Length == 0 || IsSeparator(path[^1]) ? "" : Path.GetFileName(path);
        if (IsUncOrDevicePath(path) || !Path.IsPathFullyQualified(path) || name.Length == 0 || name.StartsWith('-')
            || HasControlCharacter(path))
        {
            throw SshKeyGeneratorError.InvalidPath(path);
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> (spaces around it ignored) is a UNC or device path by the Windows rules on every
    /// OS: <c>\\server\share</c>, <c>//server/share</c>, <c>\\?\</c>, <c>\\.\</c>, <c>\??\</c>. A key path, a known_hosts
    /// path or any other path ssh would open must never be one: opening it reaches that server over SMB. Pure string
    /// work.
    /// </summary>
    public static bool IsUncOrDevicePath(string path) => PathFlavor.Windows.IsUncOrDevice(path.Trim());

    private static bool IsSeparator(char c) => c == '/' || (OperatingSystem.IsWindows() && c == '\\');

    /// <summary>C0 controls, DEL and C1 controls (a NUL, <c>\r</c> or <c>\n</c> included).</summary>
    private static bool HasControlCharacter(string text) =>
        text.Any(c => c < 0x20 || c == 0x7F || c is >= '\u0080' and <= '\u009F');

    /// <summary>True when anything is at <paramref name="path"/>, a dangling link included (unlike <c>File.Exists</c>).</summary>
    internal static bool EntryExists(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }
}

/// <summary>Makes a file readable and writable by its owner only (the private key, a new known_hosts).</summary>
internal static class OwnerOnlyFile
{
    /// <summary>
    /// On Windows replaces the file's access list with one rule (the current user, full control) and turns inheritance
    /// off; elsewhere sets mode 600.
    /// </summary>
    public static void Restrict(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            new FileInfo(path).SetAccessControl(Security());
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>The owner-only access list: no inherited rules, the current user with full control.</summary>
    [SupportedOSPlatform("windows")]
    public static FileSecurity Security()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using var identity = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new FileSystemAccessRule(
            identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
