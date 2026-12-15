// OAuth records ported from KeychainStore.swift at 76522de (OAuthKeychainStore's record and the `.oauth` item, named
// `#oauth` here); the `#n` part records are Windows-only (Credential Manager's 2560-byte blob limit). The AI key form
// `Histq/ai.<provider>` is ported from AISettings.swift at ee39bcc (AIKeys: the Keychain account `ai.<provider>`, global,
// no profile; KeychainStore.swift 1-30's "later `ai.<provider>`").
using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
/// <para>
/// The other form is an AI provider's key, <c>Histq/ai.&lt;provider&gt;</c> (<see cref="ForAi"/>; the Mac account
/// <c>ai.&lt;provider&gt;</c>): global, with no profile and no host. It is never a profile target: <see cref="TryParse"/>
/// returns null for it (so <see cref="ICredentialStore.List"/> and <see cref="ICredentialStore.DeleteProfile"/> skip
/// it, and deleting a profile never deletes a key), and no profile target can have the kind <c>ai</c>. Its value is one
/// record of at most <see cref="CredentialStore.MaxSecretBytes"/> (never <c>#n</c> parts) and it has no OAuth record.
/// </para>
/// </summary>
public sealed record CredentialTarget
{
    /// <summary>The prefix of every Histq target (<c>cmdkey /list:Histq/*</c> lists them).</summary>
    public const string Prefix = "Histq/";

    /// <summary>The kind of the AI key form, reserved: no profile target takes it (in any case).</summary>
    public const string AiKind = "ai";

    private const int MaxKindLength = 64;
    private const int MaxHostLength = 253;

    /// <summary>The provider ids <see cref="ForAi"/> takes: the Mac's <c>AIProvider</c> raw values (Core's
    /// <c>AIProviders.All</c>; Platform does not reference Core), compared ordinally.</summary>
    public static IReadOnlyList<string> AiProviders { get; } = ["openAI", "anthropic", "gemini", "xAI", "custom"];

    /// <summary><c>ai</c> for an AI key, else the hosting kind.</summary>
    public string Kind { get; }

    /// <summary><see cref="Guid.Empty"/> for an AI key.</summary>
    public Guid ProfileId { get; }

    /// <summary>Empty for an AI key.</summary>
    public string Host { get; }

    /// <summary>The provider id of an AI key (<see cref="ForAi"/>); null for a profile target.</summary>
    public string? AiProvider { get; }

    /// <summary>An AI key's target (<see cref="ForAi"/>), not a profile's.</summary>
    public bool IsAi => AiProvider is not null;

    /// <summary>The full target name, <c>Histq/&lt;kind&gt;.&lt;PROFILEID&gt;.&lt;host&gt;</c>.</summary>
    public string Name { get; }

    /// <summary>A target for a new credential. Throws <see cref="ArgumentException"/> when the kind or host is invalid.</summary>
    public CredentialTarget(string kind, Guid profileId, string host)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(host);
        if (!IsValidKind(kind)) throw new ArgumentException("The credential kind is not 1 to 64 ASCII letters.", nameof(kind));
        if (IsAiKind(kind)) throw new ArgumentException("The credential kind ai is reserved for the AI keys.", nameof(kind));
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

    private CredentialTarget(string aiProvider)
    {
        Kind = AiKind;
        ProfileId = Guid.Empty;
        Host = string.Empty;
        AiProvider = aiProvider;
        Name = $"{Prefix}{AiKind}.{aiProvider}";
    }

    /// <summary>
    /// The target of <paramref name="provider"/>'s AI key, <c>Histq/ai.&lt;provider&gt;</c> (e.g. <c>ForAi("openAI")</c>).
    /// Throws <see cref="ArgumentException"/> unless the id is one of <see cref="AiProviders"/>.
    /// </summary>
    public static CredentialTarget ForAi(string provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (!AiProviders.Contains(provider, StringComparer.Ordinal))
            throw new ArgumentException("The AI provider is not one of openAI, anthropic, gemini, xAI or custom.", nameof(provider));
        return new CredentialTarget(provider);
    }

    /// <summary>
    /// The target <paramref name="name"/> names, or null for a target of another form (another app's, a Histq secret
    /// that is no account token). Positional, as hosts contain dots: the kind up to the first <c>.</c>, a 36-character
    /// GUID, a <c>.</c>, then the rest as <see cref="Host"/>. A name holding <c>#</c> is a target's <c>#oauth</c> or
    /// <c>#n</c> record (<see cref="CredentialStore"/>), never a target: null. An AI key's target
    /// (<c>Histq/ai.&lt;provider&gt;</c>), or any name of the kind <c>ai</c>, is never a profile target: null.
    /// </summary>
    public static CredentialTarget? TryParse(string name)
    {
        if (!name.StartsWith(Prefix, StringComparison.Ordinal) || !IsValidPart(name) || name.Contains('#', StringComparison.Ordinal)) return null;
        var body = name.AsSpan(Prefix.Length);
        var dot = body.IndexOf('.');
        if (dot < 0 || !IsValidKind(body[..dot]) || IsAiKind(body[..dot])) return null;
        var afterKind = body[(dot + 1)..];
        const int guidLength = 36;
        if (afterKind.Length < guidLength + 2 || afterKind[guidLength] != '.') return null;
        if (!Guid.TryParseExact(afterKind[..guidLength], "D", out var profileId)) return null;
        return new CredentialTarget(body[..dot].ToString(), profileId, afterKind[(guidLength + 1)..].ToString(), name);
    }

    /// <summary><c>ai</c> in any case (Credential Manager compares target names case-insensitively).</summary>
    private static bool IsAiKind(ReadOnlySpan<char> kind) => kind.Equals(AiKind, StringComparison.OrdinalIgnoreCase);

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

/// <summary>
/// A secret over <paramref name="limit"/> bytes in UTF-8 was refused: <see cref="CredentialStore.MaxTotalSecretBytes"/>,
/// or <see cref="CredentialStore.MaxSecretBytes"/> for an AI key. It carries no secret text.
/// </summary>
public sealed class CredentialTooLargeException(int limit = CredentialStore.MaxTotalSecretBytes)
    : ArgumentException(string.Create(CultureInfo.InvariantCulture, $"The credential is longer than {limit} bytes."), "secret")
{
    /// <summary>The limit the secret was over, in UTF-8 bytes.</summary>
    public int Limit { get; } = limit;
}

/// <summary>
/// A target's OAuth record (the Mac's <c>.oauth</c> item, <c>OAuthKeychainStore.Record</c>): the refresh token and the
/// access token's expiry, saved as the Mac's JSON (<c>refresh_token</c>, <c>expires_at</c> in seconds since 1970; a
/// null field left out). Only an account signed in with OAuth has one.
/// </summary>
public sealed record OAuthRecord(
    [property: DebuggerBrowsable(DebuggerBrowsableState.Never)] string? RefreshToken,
    DateTimeOffset? ExpiresAt)
{
    public override string ToString() =>
        $"OAuthRecord(refresh: {(RefreshToken is null ? "none" : "set")}, expiresAt: {ExpiresAt?.ToString("O", CultureInfo.InvariantCulture) ?? "none"})";

    internal string ToJson()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (RefreshToken is not null) writer.WriteString("refresh_token", RefreshToken);
            if (ExpiresAt is { } expiresAt) writer.WriteNumber("expires_at", expiresAt.ToUnixTimeMilliseconds() / 1000.0);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>The record of <paramref name="json"/>, or null when it is not one (never a parser message: it may quote the text).</summary>
    internal static OAuthRecord? FromJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            string? refreshToken = null;
            if (root.TryGetProperty("refresh_token", out var refresh))
            {
                if (refresh.ValueKind == JsonValueKind.String) refreshToken = refresh.GetString();
                else if (refresh.ValueKind != JsonValueKind.Null) return null;
            }
            DateTimeOffset? expiresAt = null;
            if (root.TryGetProperty("expires_at", out var expires))
            {
                if (expires.ValueKind == JsonValueKind.Number)
                {
                    if (!expires.TryGetDouble(out var seconds) || !(seconds >= -62_135_596_800 && seconds <= 253_402_300_799))
                        return null;
                    expiresAt = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(seconds * 1000));
                }
                else if (expires.ValueKind != JsonValueKind.Null) return null;
            }
            return new OAuthRecord(refreshToken, expiresAt);
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>
/// The account secrets of Histq's profiles. Every call blocks on Credential Manager: never call it on the UI thread.
/// Errors are <see cref="Win32Exception"/> with the Win32 code only (<c>ERROR_INVALID_DATA</c>, 13, for a secret whose
/// records do not fit together or an OAuth record that is not ours), <see cref="CredentialTooLargeException"/> or
/// <see cref="ArgumentException"/>; none carries secret text.
/// </summary>
public interface ICredentialStore
{
    /// <summary>The secret at <paramref name="target"/>, or null when there is none.</summary>
    string? Read(CredentialTarget target);

    /// <summary>Whether a secret is at <paramref name="target"/>, without reading it into a string (the Mac's
    /// <c>contains</c>).</summary>
    bool Contains(CredentialTarget target);

    /// <summary>Creates or replaces the secret at <paramref name="target"/>; its OAuth record stays. An AI key over
    /// <see cref="CredentialStore.MaxSecretBytes"/> is refused (<see cref="CredentialTooLargeException"/>): it is never
    /// split.</summary>
    void Write(CredentialTarget target, string secret);

    /// <summary>Deletes the secret at <paramref name="target"/> and its OAuth record; false when there was no secret.</summary>
    bool Delete(CredentialTarget target);

    /// <summary>The OAuth record next to the secret at <paramref name="target"/>, or null when there is none. An AI
    /// key has none: <see cref="ArgumentException"/>.</summary>
    OAuthRecord? ReadOAuth(CredentialTarget target);

    /// <summary>Creates or replaces the OAuth record next to the secret at <paramref name="target"/>. An AI key has
    /// none: <see cref="ArgumentException"/>.</summary>
    void WriteOAuth(CredentialTarget target, OAuthRecord record);

    /// <summary>Deletes only the OAuth record of <paramref name="target"/> (a pasted token saved over an OAuth sign-in); false when there was none.</summary>
    bool DeleteOAuth(CredentialTarget target);

    /// <summary>
    /// The Histq targets whose name starts with <c>Histq/</c> + <paramref name="prefix"/> (empty: all), parsed;
    /// targets of another form (the AI keys among them), and the <c>#oauth</c> and <c>#n</c> records, are left out. The
    /// prefix holds no <c>*</c> or control character.
    /// </summary>
    IReadOnlyList<CredentialTarget> List(string prefix = "");

    /// <summary>
    /// Deletes every record of the profile <paramref name="profileId"/> (any kind and host: secrets, OAuth records and
    /// their parts); returns how many records. An AI key belongs to no profile and is never deleted here.
    /// </summary>
    int DeleteProfile(Guid profileId);
}

/// <summary>
/// Account secrets in Windows Credential Manager (macOS <c>KeychainStore</c>): generic credentials named by
/// <see cref="CredentialTarget"/>, the secret as UTF-8, persisted for this user on this machine (not roamed).
/// Credential Manager compares target names case-insensitively.
/// <para>
/// Records of a target <c>T</c>: <c>T</c> itself, <c>T#oauth</c> for its <see cref="OAuthRecord"/>, and for a value over
/// <see cref="MaxSecretBytes"/> (one blob) the parts <c>T#2</c>…<c>T#n</c> (<c>T#oauth#2</c>… for an OAuth record),
/// at most <see cref="MaxSecretParts"/> records in all. No target name holds <c>#</c> (kind, GUID and host exclude it),
/// so a <c>#</c> suffix is never part of a host. A value of one blob is written as M5 did: the blob alone, no comment.
/// A split value's records each carry the comment <c>&lt;parts&gt; &lt;bytes&gt; &lt;write id&gt;</c>: a read joins them only
/// when every part is there with the same comment and its exact size, else fails (never a partial or mixed secret).
/// The first record is written last and deleted first, so a reader racing a write or delete sees the old value, a
/// failure, or none.
/// </para>
/// <para>
/// The managed and native buffers holding a secret are zeroed after use, enumerated blobs included, and every buffer
/// Credential Manager returns is released with <c>CredFree</c>; the returned string itself cannot be zeroed.
/// </para>
/// </summary>
public sealed class CredentialStore : ICredentialStore
{
    /// <summary>One record's blob: CRED_MAX_CREDENTIAL_BLOB_SIZE (5*512). A longer value is split.</summary>
    public const int MaxSecretBytes = (int)PInvoke.CRED_MAX_CREDENTIAL_BLOB_SIZE;

    /// <summary>The most records one value is split into.</summary>
    public const int MaxSecretParts = 16;

    /// <summary>The longest value in UTF-8 bytes (40 KB).</summary>
    public const int MaxTotalSecretBytes = MaxSecretBytes * MaxSecretParts;

    private const string OAuthSuffix = "#oauth";

    // Credential Manager ignores a generic credential's user name; cmdkey shows it.
    private const string UserName = "Histq";

    public string? Read(CredentialTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return ReadValue(target.Name);
    }

    public bool Contains(CredentialTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return HasRecord(target.Name);
    }

    public void Write(CredentialTarget target, string secret)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(secret);
        // An AI key is one record: refused before anything is written, never split into #n parts.
        if (target.IsAi && Encoding.UTF8.GetByteCount(secret) > MaxSecretBytes) throw new CredentialTooLargeException(MaxSecretBytes);
        WriteValue(target.Name, secret);
    }

    public bool Delete(CredentialTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        var deleted = DeleteValue(target.Name);
        DeleteValue(target.Name + OAuthSuffix);
        return deleted;
    }

    public OAuthRecord? ReadOAuth(CredentialTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        RefuseAi(target);
        if (ReadValue(target.Name + OAuthSuffix) is not { } json) return null;
        return OAuthRecord.FromJson(json) ?? throw Corrupt();
    }

    public void WriteOAuth(CredentialTarget target, OAuthRecord record)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(record);
        RefuseAi(target);
        WriteValue(target.Name + OAuthSuffix, record.ToJson());
    }

    public bool DeleteOAuth(CredentialTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return DeleteValue(target.Name + OAuthSuffix);
    }

    public IReadOnlyList<CredentialTarget> List(string prefix = "")
    {
        ArgumentNullException.ThrowIfNull(prefix);
        // CredEnumerate takes only a trailing *.
        if (!CredentialTarget.IsValidPart(prefix) || CredentialTarget.Prefix.Length + prefix.Length + 1 > PInvoke.CRED_MAX_GENERIC_TARGET_NAME_LENGTH)
            throw new ArgumentException("The prefix holds * or a control character, or is too long.", nameof(prefix));
        var targets = new List<CredentialTarget>();
        foreach (var name in Names(CredentialTarget.Prefix + prefix))
        {
            if (CredentialTarget.TryParse(name) is { } target) targets.Add(target);
        }
        return targets;
    }

    public int DeleteProfile(Guid profileId)
    {
        var deleted = 0;
        // First records first, as a single delete does: a reader sees no secret rather than a broken one. By the count
        // of #: a secret, then its #oauth record and #n parts, then the #oauth record's #oauth#n parts.
        foreach (var name in Names(CredentialTarget.Prefix).OrderBy(name => name.Count(c => c == '#')))
        {
            // A record of a target: the target's name, then #oauth or #n.
            var hash = name.IndexOf('#', StringComparison.Ordinal);
            if (hash >= 0 && !IsRecordSuffix(name.AsSpan(hash))) continue;
            // An AI key (Histq/ai.<provider>) parses to null: it belongs to no profile and is never deleted here.
            var target = CredentialTarget.TryParse(hash < 0 ? name : name[..hash]);
            // A record already gone (another window deleting the same profile) is not an error.
            if (target?.ProfileId == profileId && DeleteName(name)) deleted++;
        }
        return deleted;
    }

    /// <summary>An AI key has no OAuth record.</summary>
    private static void RefuseAi(CredentialTarget target)
    {
        if (target.IsAi) throw new ArgumentException("An AI key has no OAuth record.", nameof(target));
    }

    /// <summary>Whether the record named <paramref name="name"/> exists; its blob is zeroed in Credential Manager's
    /// buffer and never copied.</summary>
    private static unsafe bool HasRecord(string name)
    {
        if (!PInvoke.CredRead(name, CRED_TYPE.CRED_TYPE_GENERIC, out var credential))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == (int)WIN32_ERROR.ERROR_NOT_FOUND) return false;
            throw new Win32Exception(error);
        }
        try
        {
            CryptographicOperations.ZeroMemory(new Span<byte>(credential->CredentialBlob, (int)credential->CredentialBlobSize));
            return true;
        }
        finally
        {
            PInvoke.CredFree(credential);
        }
    }

    /// <summary>The value named <paramref name="name"/> joined from its records; null when its first record is missing.</summary>
    private static string? ReadValue(string name)
    {
        if (ReadRecord(name, out var first) is not { } comment)
        {
            if (first is null) return null;
            // One blob, as M5 wrote every secret.
            try
            {
                return Encoding.UTF8.GetString(first);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(first);
            }
        }

        byte[]? joined = null;
        try
        {
            var (parts, size) = ParseComment(comment);
            if (first!.Length != PartLength(size, 1)) throw Corrupt();
            joined = GC.AllocateUninitializedArray<byte>(size, pinned: true);
            first.CopyTo(joined, 0);
            for (var part = 2; part <= parts; part++)
            {
                byte[]? blob = null;
                try
                {
                    if (ReadRecord(PartName(name, part), out blob) != comment || blob is null || blob.Length != PartLength(size, part))
                        throw Corrupt();
                    blob.CopyTo(joined, (part - 1) * MaxSecretBytes);
                }
                finally
                {
                    if (blob is not null) CryptographicOperations.ZeroMemory(blob);
                }
            }
            return Encoding.UTF8.GetString(joined);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(first);
            if (joined is not null) CryptographicOperations.ZeroMemory(joined);
        }
    }

    /// <summary>Writes the value named <paramref name="name"/>: its parts, then its first record, then drops parts left over from a longer value.</summary>
    private static void WriteValue(string name, string secret)
    {
        var size = Encoding.UTF8.GetByteCount(secret);
        if (size > MaxTotalSecretBytes) throw new CredentialTooLargeException();
        var parts = Math.Max(1, (size + MaxSecretBytes - 1) / MaxSecretBytes);

        // Pinned, so the GC never leaves a copy of the secret behind before it is zeroed.
        var blob = GC.AllocateUninitializedArray<byte>(size, pinned: true);
        try
        {
            Encoding.UTF8.GetBytes(secret, blob);
            string? comment = parts == 1
                ? null
                : string.Create(CultureInfo.InvariantCulture, $"{parts} {size} {RandomNumberGenerator.GetHexString(16)}");
            for (var part = parts; part >= 2; part--)
                WriteRecord(PartName(name, part), blob.AsSpan((part - 1) * MaxSecretBytes, PartLength(size, part)), comment);
            WriteRecord(name, blob.AsSpan(0, PartLength(size, 1)), comment);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
        DeleteParts(name, after: parts);
    }

    /// <summary>Deletes the value named <paramref name="name"/>, first record first; false when that was missing.</summary>
    private static bool DeleteValue(string name)
    {
        var deleted = DeleteName(name);
        DeleteParts(name, after: 1);
        return deleted;
    }

    /// <summary>Deletes the parts <c>#n</c> of <paramref name="name"/> with n over <paramref name="after"/>.</summary>
    private static void DeleteParts(string name, int after)
    {
        foreach (var record in Names(name + "#"))
        {
            if (PartNumber(record.AsSpan(name.Length + 1)) > after) DeleteName(record);
        }
    }

    /// <summary>
    /// Reads one record: its blob (pinned, the caller zeroes it) and comment. Null blob and comment when there is no
    /// such record.
    /// </summary>
    private static unsafe string? ReadRecord(string name, out byte[]? blob)
    {
        if (!PInvoke.CredRead(name, CRED_TYPE.CRED_TYPE_GENERIC, out var credential))
        {
            var error = Marshal.GetLastPInvokeError();
            blob = null;
            if (error == (int)WIN32_ERROR.ERROR_NOT_FOUND) return null;
            throw new Win32Exception(error);
        }
        try
        {
            var native = new Span<byte>(credential->CredentialBlob, (int)credential->CredentialBlobSize);
            blob = GC.AllocateUninitializedArray<byte>(native.Length, pinned: true);
            native.CopyTo(blob);
            CryptographicOperations.ZeroMemory(native);
            var comment = credential->Comment.Value is null ? null : credential->Comment.ToString();
            return string.IsNullOrEmpty(comment) ? null : comment;
        }
        finally
        {
            PInvoke.CredFree(credential);
        }
    }

    private static unsafe void WriteRecord(string name, ReadOnlySpan<byte> blob, string? comment)
    {
        fixed (char* targetName = name)
        fixed (char* userName = UserName)
        fixed (char* commentText = comment)
        fixed (byte* data = blob)
        {
            var credential = new CREDENTIALW
            {
                Type = CRED_TYPE.CRED_TYPE_GENERIC,
                TargetName = new PWSTR(targetName),
                Comment = new PWSTR(commentText),
                UserName = new PWSTR(userName),
                CredentialBlob = data,
                CredentialBlobSize = (uint)blob.Length,
                Persist = CRED_PERSIST.CRED_PERSIST_LOCAL_MACHINE,
            };
            if (!PInvoke.CredWrite(credential, 0)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>The generic target names starting with <paramref name="prefix"/> (no <c>*</c> in it).</summary>
    private static unsafe List<string> Names(string prefix)
    {
        if (!PInvoke.CredEnumerate(prefix + "*", out var count, out var credentials))
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == (int)WIN32_ERROR.ERROR_NOT_FOUND) return [];
            throw new Win32Exception(error);
        }
        try
        {
            var names = new List<string>();
            for (var i = 0; i < count; i++)
            {
                var credential = credentials[i];
                // Enumeration returns every blob too: zero them before the buffer goes back.
                CryptographicOperations.ZeroMemory(new Span<byte>(credential->CredentialBlob, (int)credential->CredentialBlobSize));
                if (credential->Type == CRED_TYPE.CRED_TYPE_GENERIC) names.Add(credential->TargetName.ToString());
            }
            return names;
        }
        finally
        {
            PInvoke.CredFree(credentials);
        }
    }

    private static bool DeleteName(string name)
    {
        if (PInvoke.CredDelete(name, CRED_TYPE.CRED_TYPE_GENERIC)) return true;
        var error = Marshal.GetLastPInvokeError();
        if (error == (int)WIN32_ERROR.ERROR_NOT_FOUND) return false;
        throw new Win32Exception(error);
    }

    private static string PartName(string name, int part) => name + "#" + part.ToString(CultureInfo.InvariantCulture);

    /// <summary>The bytes of part <paramref name="part"/> (from 1) of a value of <paramref name="size"/> bytes.</summary>
    private static int PartLength(int size, int part) => Math.Min(MaxSecretBytes, size - (part - 1) * MaxSecretBytes);

    /// <summary>n for a part suffix <c>n</c> (2 to <see cref="MaxSecretParts"/>, no leading zero), else 0.</summary>
    private static int PartNumber(ReadOnlySpan<char> suffix)
    {
        if (suffix.Length is 0 or > 2 || suffix[0] == '0') return 0;
        foreach (var c in suffix)
        {
            if (!char.IsAsciiDigit(c)) return 0;
        }
        var part = int.Parse(suffix, CultureInfo.InvariantCulture);
        return part is >= 2 and <= MaxSecretParts ? part : 0;
    }

    /// <summary>Whether <paramref name="suffix"/> (from the first <c>#</c>) is <c>#oauth</c>, <c>#n</c> or <c>#oauth#n</c>.</summary>
    private static bool IsRecordSuffix(ReadOnlySpan<char> suffix)
    {
        if (suffix.StartsWith(OAuthSuffix, StringComparison.OrdinalIgnoreCase)) suffix = suffix[OAuthSuffix.Length..];
        return suffix.IsEmpty || (suffix[0] == '#' && PartNumber(suffix[1..]) > 0);
    }

    /// <summary>The part count and byte size of a split value's comment, checked against each other.</summary>
    private static (int Parts, int Size) ParseComment(string comment)
    {
        var fields = comment.Split(' ');
        if (fields.Length != 3
            || !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var parts)
            || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size)
            || parts is < 2 or > MaxSecretParts
            || size <= (parts - 1) * MaxSecretBytes || size > parts * MaxSecretBytes)
            throw Corrupt();
        return (parts, size);
    }

    /// <summary>A secret whose records do not fit together; the code only.</summary>
    private static Win32Exception Corrupt() => new((int)WIN32_ERROR.ERROR_INVALID_DATA);
}
