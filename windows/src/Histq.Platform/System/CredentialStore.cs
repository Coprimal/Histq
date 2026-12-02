using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security.Credentials;

// Not Histq.Platform.System: that namespace would hide System for every System.-qualified name under Histq.Platform.
namespace Histq.Platform.SystemServices;

/// <summary>
/// One credential target, <c>Histq/&lt;kind&gt;.&lt;PROFILEID&gt;.&lt;host&gt;</c>: the Mac Keychain account
/// <c>&lt;kind&gt;.&lt;profileID&gt;.&lt;host&gt;</c> (KeychainStore.hostingAccount) under the app's prefix.
/// <see cref="Kind"/> is the <c>HostingKind</c> raw value the Mac saves (<c>github</c>, <c>bitbucketCloud</c>, ...;
/// <c>qa</c> for tests and probes), ASCII letters only; <see cref="ProfileId"/> is written upper-case like the Mac's
/// <c>uuidString</c>; <see cref="Host"/> is kept as the account has it.
/// </summary>
public sealed record CredentialTarget
{
    /// <summary>The prefix of every Histq target (<c>cmdkey /list:Histq/*</c> lists them).</summary>
    public const string Prefix = "Histq/";

    private const int MaxKindLength = 64;
    private const int MaxHostLength = 253;

    public string Kind { get; }
    public Guid ProfileId { get; }
    public string Host { get; }

    /// <summary>The full target name, <c>Histq/&lt;kind&gt;.&lt;PROFILEID&gt;.&lt;host&gt;</c>.</summary>
    public string Name { get; }

    /// <summary>A target for a new credential. Throws <see cref="ArgumentException"/> when the kind or host is invalid.</summary>
    public CredentialTarget(string kind, Guid profileId, string host)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(host);
        if (!IsValidKind(kind)) throw new ArgumentException("The credential kind is not 1 to 64 ASCII letters.", nameof(kind));
        if (!IsValidHost(host)) throw new ArgumentException("The credential host is not a valid host name.", nameof(host));
        Kind = kind;
        ProfileId = profileId;
        Host = host;
        Name = $"{Prefix}{kind}.{profileId.ToString("D").ToUpperInvariant()}.{host}";
    }

    private CredentialTarget(string kind, Guid profileId, string rest, string name)
    {
        Kind = kind;
        ProfileId = profileId;
        Host = rest;
        Name = name;
    }

    /// <summary>
    /// The target <paramref name="name"/> names, or null for a target of another form (another app's, a Histq secret
    /// that is no account token). Positional, as hosts contain dots: the kind up to the first <c>.</c>, a 36-character
    /// GUID, a <c>.</c>, then the rest as <see cref="Host"/>, which may carry a suffix such as the Mac's
    /// <c>.oauth</c> record, so a profile's sweep finds those too.
    /// </summary>
    public static CredentialTarget? TryParse(string name)
    {
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !IsValidPart(name)) return null;
        var body = name.AsSpan(Prefix.Length);
        var dot = body.IndexOf('.');
        if (dot < 0 || !IsValidKind(body[..dot])) return null;
        var afterKind = body[(dot + 1)..];
        const int guidLength = 36;
        if (afterKind.Length < guidLength + 2 || afterKind[guidLength] != '.') return null;
        if (!Guid.TryParseExact(afterKind[..guidLength], "D", out var profileId)) return null;
        return new CredentialTarget(body[..dot].ToString(), profileId, afterKind[(guidLength + 1)..].ToString(), name);
    }

    /// <summary>1 to 64 ASCII letters: no <c>.</c>, so the parse stays unambiguous.</summary>
    private static bool IsValidKind(ReadOnlySpan<char> kind)
    {
        if (kind.Length is 0 or > MaxKindLength) return false;
        foreach (var c in kind)
        {
            if (!char.IsAsciiLetter(c)) return false;
        }
        return true;
    }

    /// <summary>
    /// <c>HostingHttp.ValidatedHost</c>'s set (Core, not referenced here): ASCII letters, digits, <c>.</c>, <c>_</c>
    /// and <c>-</c>, 1 to 253 characters, not starting with <c>.</c> or <c>-</c>, with an optional <c>:port</c> in
    /// 1...65535. No <c>*</c>, control character or <c>/</c> can get in.
    /// </summary>
    private static bool IsValidHost(string host)
    {
        var colon = host.IndexOf(':', StringComparison.Ordinal);
        var name = colon < 0 ? host.AsSpan() : host.AsSpan(0, colon);
        if (name.Length is 0 or > MaxHostLength || name[0] is '.' or '-') return false;
        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')) return false;
        }
        if (colon < 0) return true;
        var port = host.AsSpan(colon + 1);
        if (port.Length is 0 or > 5) return false;
        foreach (var c in port)
        {
            if (!char.IsAsciiDigit(c)) return false;
        }
        return int.Parse(port, provider: null) is >= 1 and <= 65535;
    }

    /// <summary>
    /// Fits a generic target name and holds no <c>*</c> (CredEnumerate's wildcard) and no control character (a null
    /// would cut the name short).
    /// </summary>
    internal static bool IsValidPart(ReadOnlySpan<char> text)
    {
        if (text.Length > PInvoke.CRED_MAX_GENERIC_TARGET_NAME_LENGTH) return false;
        foreach (var c in text)
        {
            if (c == '*' || char.IsControl(c)) return false;
        }
        return true;
    }

    public override string ToString() => Name;
}

/// <summary>A secret over <see cref="CredentialStore.MaxSecretBytes"/> in UTF-8 was refused. It carries no secret text.</summary>
public sealed class CredentialTooLargeException()
    : ArgumentException($"The credential is longer than {CredentialStore.MaxSecretBytes} bytes.", "secret");

/// <summary>
/// The account secrets of Histq's profiles. Every call blocks on Credential Manager: never call it on the UI thread.
/// Errors are <see cref="Win32Exception"/> with the Win32 code only, <see cref="CredentialTooLargeException"/> or
/// <see cref="ArgumentException"/>; none carries secret text.
/// </summary>
public interface ICredentialStore
{
    /// <summary>The secret at <paramref name="target"/>, or null when there is none.</summary>
    string? Read(CredentialTarget target);

    /// <summary>Creates or replaces the secret at <paramref name="target"/>.</summary>
    void Write(CredentialTarget target, string secret);

    /// <summary>Deletes the secret at <paramref name="target"/>; false when there was none.</summary>
    bool Delete(CredentialTarget target);

    /// <summary>
    /// The Histq targets whose name starts with <c>Histq/</c> + <paramref name="prefix"/> (empty: all), parsed;
    /// targets of another form are left out. The prefix holds no <c>*</c> or control character.
    /// </summary>
    IReadOnlyList<CredentialTarget> List(string prefix = "");

    /// <summary>Deletes every target of the profile <paramref name="profileId"/> (any kind and host); returns how many.</summary>
    int DeleteProfile(Guid profileId);
}

/// <summary>
/// Account secrets in Windows Credential Manager (macOS <c>KeychainStore</c>): generic credentials named by
/// <see cref="CredentialTarget"/>, the secret as a UTF-8 blob of at most <see cref="MaxSecretBytes"/> bytes, persisted
/// for this user on this machine (not roamed). Credential Manager compares target names case-insensitively.
/// <para>
/// The managed and native buffers holding a secret are zeroed after use, enumerated blobs included, and every buffer
/// Credential Manager returns is released with <c>CredFree</c>; the returned string itself cannot be zeroed.
/// </para>
/// </summary>
public sealed class CredentialStore : ICredentialStore
{
    /// <summary>CRED_MAX_CREDENTIAL_BLOB_SIZE (5*512).</summary>
    public const int MaxSecretBytes = (int)PInvoke.CRED_MAX_CREDENTIAL_BLOB_SIZE;

    // Credential Manager ignores a generic credential's user name; cmdkey shows it.
    private const string UserName = "Histq";

    public unsafe string? Read(CredentialTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!PInvoke.CredRead(target.Name, CRED_TYPE.CRED_TYPE_GENERIC, out var credential))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == (int)WIN32_ERROR.ERROR_NOT_FOUND) return null;
            throw new Win32Exception(error);
        }
        try
        {
            var blob = new Span<byte>(credential->CredentialBlob, (int)credential->CredentialBlobSize);
            var secret = Encoding.UTF8.GetString(blob);
            CryptographicOperations.ZeroMemory(blob);
            return secret;
        }
        finally
        {
            PInvoke.CredFree(credential);
        }
    }

    public unsafe void Write(CredentialTarget target, string secret)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secret);
        var size = Encoding.UTF8.GetByteCount(secret);
        if (size > MaxSecretBytes) throw new CredentialTooLargeException();

        // Pinned, so the GC never leaves a copy of the secret behind before it is zeroed.
        var blob = GC.AllocateUninitializedArray<byte>(size, pinned: true);
        try
        {
            Encoding.UTF8.GetBytes(secret, blob);
            fixed (char* targetName = target.Name)
            fixed (char* userName = UserName)
            fixed (byte* data = blob)
            {
                var credential = new CREDENTIALW
                {
                    Type = CRED_TYPE.CRED_TYPE_GENERIC,
                    TargetName = new PWSTR(targetName),
                    UserName = new PWSTR(userName),
                    CredentialBlob = data,
                    CredentialBlobSize = (uint)size,
                    Persist = CRED_PERSIST.CRED_PERSIST_LOCAL_MACHINE,
                };
                if (!PInvoke.CredWrite(credential, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    public bool Delete(CredentialTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return DeleteName(target.Name);
    }

    public unsafe IReadOnlyList<CredentialTarget> List(string prefix = "")
    {
        ArgumentNullException.ThrowIfNull(prefix);
        // CredEnumerate takes only a trailing *.
        if (!CredentialTarget.IsValidPart(prefix) || CredentialTarget.Prefix.Length + prefix.Length + 1 > PInvoke.CRED_MAX_GENERIC_TARGET_NAME_LENGTH)
            throw new ArgumentException("The prefix holds * or a control character, or is too long.", nameof(prefix));
        if (!PInvoke.CredEnumerate(CredentialTarget.Prefix + prefix + "*", out var count, out var credentials))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == (int)WIN32_ERROR.ERROR_NOT_FOUND) return [];
            throw new Win32Exception(error);
        }
        try
        {
            var targets = new List<CredentialTarget>();
            for (var i = 0; i < count; i++)
            {
                var credential = credentials[i];
                // Enumeration returns every blob too: zero them before the buffer goes back.
                CryptographicOperations.ZeroMemory(new Span<byte>(credential->CredentialBlob, (int)credential->CredentialBlobSize));
                if (credential->Type != CRED_TYPE.CRED_TYPE_GENERIC) continue;
                if (CredentialTarget.TryParse(credential->TargetName.ToString()) is { } target) targets.Add(target);
            }
            return targets;
        }
        finally
        {
            PInvoke.CredFree(credentials);
        }
    }

    public int DeleteProfile(Guid profileId)
    {
        var deleted = 0;
        foreach (var target in List())
        {
            // A target already gone (another window deleting the same profile) is not an error.
            if (target.ProfileId == profileId && DeleteName(target.Name)) deleted++;
        }
        return deleted;
    }

    private static bool DeleteName(string name)
    {
        if (PInvoke.CredDelete(name, CRED_TYPE.CRED_TYPE_GENERIC)) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == (int)WIN32_ERROR.ERROR_NOT_FOUND) return false;
        throw new Win32Exception(error);
    }
}
