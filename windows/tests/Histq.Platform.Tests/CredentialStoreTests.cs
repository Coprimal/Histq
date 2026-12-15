using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Histq.Platform.SystemServices;

namespace Histq.Platform.Tests;

// These run against the real Credential Manager under Histq/qa.<random profile id>.<host> targets (kind qa, never a
// hosting kind, so a real token is never overwritten), deleted in finally or, for the targets of NewTarget, in Dispose
// (the whole profile: every #oauth and #n record too).
public sealed class CredentialStoreTests : IDisposable
{
    private const string WindowsOnly = "The credential tests need Windows Credential Manager.";
    private const int ErrorNoSuchLogonSession = 1312;
    private const int ErrorInvalidData = 13;

    private readonly CredentialStore _store = new();
    private readonly List<Guid> _profiles = [];

    [Fact]
    public void ASecretIsWrittenReadReplacedAndDeleted()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = new CredentialTarget("qa", Guid.NewGuid(), "example.com");
        try
        {
            // The write comes first: on a runner with no logon session it is the call that skips (1312).
            Write(target, "token-first-é漢");
            Assert.Equal("token-first-é漢", _store.Read(target));
            Write(target, "token-second");
            Assert.Equal("token-second", _store.Read(target));

            Assert.True(_store.Delete(target));
            Assert.Null(_store.Read(target));
            Assert.False(_store.Delete(target));
        }
        finally
        {
            Cleanup(target);
        }
    }

    [Fact]
    public void ASecretOverTheTotalLimitIsRefused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = new CredentialTarget("qa", Guid.NewGuid(), "example.com");
        try
        {
            Write(target, "token-kept");
            // Over the limit in UTF-8 bytes, not chars: refused with no secret text, the old secret stays.
            var marker = Guid.NewGuid().ToString("N");
            var tooLong = marker + new string('é', CredentialStore.MaxTotalSecretBytes / 2);
            Assert.True(tooLong.Length < CredentialStore.MaxTotalSecretBytes);
            var error = Assert.Throws<CredentialTooLargeException>(() => _store.Write(target, tooLong));
            Assert.DoesNotContain(marker, error.ToString(), StringComparison.Ordinal);
            Assert.Equal("token-kept", _store.Read(target));
        }
        finally
        {
            Cleanup(target);
        }
    }

    [Fact]
    public void DeletingAProfileRemovesOnlyItsTargets()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var profileA = Guid.NewGuid();
        var profileB = Guid.NewGuid();
        var a1 = new CredentialTarget("qa", profileA, "example.com");
        var a2 = new CredentialTarget("qa", profileA, "git.example.com:8443");
        var b = new CredentialTarget("qa", profileB, "example.com");
        try
        {
            Write(a1, "token-a1");
            Write(a2, "token-a2");
            Write(b, "token-b");
            var prefixA = $"qa.{profileA.ToString("D").ToUpperInvariant()}.";
            Assert.Equal(new[] { a1, a2 }, _store.List(prefixA).OrderBy(t => t.Name, StringComparer.Ordinal));

            Assert.Equal(2, _store.DeleteProfile(profileA));

            Assert.Empty(_store.List(prefixA));
            Assert.Null(_store.Read(a1));
            Assert.Null(_store.Read(a2));
            Assert.Equal("token-b", _store.Read(b));
        }
        finally
        {
            Cleanup(a1, a2, b);
        }
    }

    /// <summary>The UTF-8 size of each secret and the records it takes (DeleteProfile's count).</summary>
    public static TheoryData<int, int> Sizes => new()
    {
        { 40, 1 },
        { CredentialStore.MaxSecretBytes, 1 },
        { CredentialStore.MaxSecretBytes + 1, 2 },
        { CredentialStore.MaxSecretBytes * 3 + 100, 4 },
        { CredentialStore.MaxTotalSecretBytes, CredentialStore.MaxSecretParts },
    };

    [Theory]
    [MemberData(nameof(Sizes))]
    public void ASecretOfAnySizeRoundTripsInItsRecords(int bytes, int records)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = NewTarget();
        var secret = Secret(bytes);
        Assert.Equal(bytes, Encoding.UTF8.GetByteCount(secret));

        Write(target, secret);

        Assert.Equal(secret, _store.Read(target));
        Assert.Equal(new[] { target }, _store.List(ProfilePrefix(target)));
        Assert.Equal(records, _store.DeleteProfile(target.ProfileId));
        Assert.Null(_store.Read(target));
    }

    [Fact]
    public void AShorterRewriteDeletesTheStaleParts()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = NewTarget();
        Write(target, Secret(CredentialStore.MaxSecretBytes * 3 + 1));
        var shorter = Secret(CredentialStore.MaxSecretBytes + 10);

        Write(target, shorter);
        Assert.Equal(shorter, _store.Read(target));
        Write(target, "token-small");
        Assert.Equal("token-small", _store.Read(target));

        // Only the first record is left: no #2 to #4.
        Assert.Equal(1, _store.DeleteProfile(target.ProfileId));
    }

    [Fact]
    public void AnOAuthRecordIsWrittenReadAndDeletedWithItsToken()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = NewTarget();
        Write(target, "token-access");
        Assert.Null(_store.ReadOAuth(target));
        var record = new OAuthRecord("token-refresh-é", DateTimeOffset.FromUnixTimeSeconds(2_000_000_000));

        _store.WriteOAuth(target, record);

        Assert.Equal(record, _store.ReadOAuth(target));
        Assert.Equal("token-access", _store.Read(target));
        Assert.Equal(new[] { target }, _store.List(ProfilePrefix(target)));
        _store.WriteOAuth(target, new OAuthRecord(null, null));
        Assert.Equal(new OAuthRecord(null, null), _store.ReadOAuth(target));

        Assert.True(_store.Delete(target));
        Assert.Null(_store.Read(target));
        Assert.Null(_store.ReadOAuth(target));
        Assert.Equal(0, _store.DeleteProfile(target.ProfileId));
    }

    [Fact]
    public void DeletingTheOAuthRecordKeepsTheToken()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = NewTarget();
        Write(target, "token-pasted");
        _store.WriteOAuth(target, new OAuthRecord("token-refresh", null));

        Assert.True(_store.DeleteOAuth(target));

        Assert.Null(_store.ReadOAuth(target));
        Assert.False(_store.DeleteOAuth(target));
        Assert.Equal("token-pasted", _store.Read(target));
    }

    [Fact]
    public void DeletingAProfileRemovesEveryForm()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = NewTarget();
        var other = new CredentialTarget("qa", target.ProfileId, "git.example.com:8443");
        var token = Secret(CredentialStore.MaxSecretBytes + 1);
        // A refresh token long enough to split the OAuth record too (#oauth, #oauth#2).
        var record = new OAuthRecord(Secret(CredentialStore.MaxSecretBytes), DateTimeOffset.FromUnixTimeSeconds(1_900_000_000));
        Write(target, token);
        _store.WriteOAuth(target, record);
        Write(other, "token-other");

        Assert.Equal(token, _store.Read(target));
        Assert.Equal(record, _store.ReadOAuth(target));
        Assert.Equal(1, _store.List(ProfilePrefix(target)).Count(t => t == target));

        // Token and #2, #oauth and #oauth#2; the profile's other account goes with it.
        Assert.Equal(5, _store.DeleteProfile(target.ProfileId));
        Assert.Empty(_store.List(ProfilePrefix(target)));
        Assert.Null(_store.ReadOAuth(target));
        Assert.Null(_store.Read(other));
    }

    [Fact]
    public void AnM5RecordStillReadsAsItIs()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = NewTarget();
        // One full blob with no comment, as M5 wrote it, even if it looks like a split value's header.
        var secret = "2 5000 0123456789ABCDEF " + new string('x', CredentialStore.MaxSecretBytes - 24);
        RawWrite(target.Name, secret, comment: null);

        Assert.Equal(secret, _store.Read(target));
        Assert.Null(_store.ReadOAuth(target));
        Assert.Equal(new[] { target }, _store.List(ProfilePrefix(target)));
    }

    [Fact]
    public void AMissingOrForeignPartIsNeverAPartialSecret()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = NewTarget();
        var marker = Guid.NewGuid().ToString("N");
        Write(target, marker + Secret(CredentialStore.MaxSecretBytes * 2));

        // A part from another write (another comment) is refused.
        RawWrite(target.Name + "#2", new string('y', CredentialStore.MaxSecretBytes), comment: "3 7712 0000000000000000");
        var foreign = Assert.Throws<Win32Exception>(() => _store.Read(target));
        Assert.Equal(ErrorInvalidData, foreign.NativeErrorCode);
        Assert.DoesNotContain(marker, foreign.ToString(), StringComparison.Ordinal);

        // So is a missing last part.
        Write(target, marker + Secret(CredentialStore.MaxSecretBytes * 2));
        Assert.True(RawDelete(target.Name + "#3"));
        var missing = Assert.Throws<Win32Exception>(() => _store.Read(target));
        Assert.Equal(ErrorInvalidData, missing.NativeErrorCode);
        Assert.DoesNotContain(marker, missing.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void AnOAuthRecordThatIsNotOursFailsWithTheCodeOnly()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = NewTarget();
        var marker = Guid.NewGuid().ToString("N");
        Write(target, "token-access");
        RawWrite(target.Name + "#oauth", "{\"refresh_token\": " + marker, comment: null);

        var error = Assert.Throws<Win32Exception>(() => _store.ReadOAuth(target));

        Assert.Equal(ErrorInvalidData, error.NativeErrorCode);
        Assert.DoesNotContain(marker, error.ToString(), StringComparison.Ordinal);
    }

    // The AI key form, Histq/ai.<provider> (M9 task 6.1). The real store only ever writes Histq/ai.custom, a random fake
    // value, and only when that target does not exist yet (a key there is never overwritten: the test skips); it is
    // deleted in finally, and every other AI target is left as it was.

    [Fact]
    public void AnAIKeyIsWrittenReadAndDeleted()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = CredentialTarget.ForAi("custom");
        Dictionary<string, bool> before = AiPresence();
        Assert.SkipWhen(before["custom"], "Histq/ai.custom exists already: it is never overwritten");
        var fake = "histq-qa-fake-ai-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var written = false;
        try
        {
            Write(target, fake);
            written = true;
            Assert.Equal("Histq/ai.custom", target.Name);
            Assert.True(_store.Contains(target));
            Assert.Equal(fake, _store.Read(target));

            Assert.True(_store.Delete(target));
            written = false;
            Assert.False(_store.Contains(target));
            Assert.Null(_store.Read(target));
        }
        finally
        {
            if (written) Cleanup(target);
        }

        // No Histq/ai. target is left that was not there before (List never shows them: they are read one by one).
        Assert.Equal(before, AiPresence());
    }

    [Fact]
    public void AnAIKeyOverOneBlobIsRefusedAndNeverSplit()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = CredentialTarget.ForAi("custom");
        Assert.SkipWhen(AiPresence()["custom"], "Histq/ai.custom exists already: it is never overwritten");
        var marker = Guid.NewGuid().ToString("N");
        var tooLong = marker + new string('k', CredentialStore.MaxSecretBytes);
        try
        {
            // Refused before anything is written, with no secret text; a profile target would take it in #n parts.
            var error = Assert.Throws<CredentialTooLargeException>(() => _store.Write(target, tooLong));
            Assert.Equal(CredentialStore.MaxSecretBytes, error.Limit);
            Assert.DoesNotContain(marker, error.ToString(), StringComparison.Ordinal);
            Assert.False(_store.Contains(target));
            Assert.False(RawDelete("Histq/ai.custom#2"));
        }
        finally
        {
            Cleanup(target);
        }
    }

    [Fact]
    public void DeletingAProfileNeverDeletesAnAIKey()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = CredentialTarget.ForAi("custom");
        Assert.SkipWhen(AiPresence()["custom"], "Histq/ai.custom exists already: it is never overwritten");
        var profile = NewTarget();
        var written = false;
        try
        {
            Write(target, "histq-qa-fake-ai-" + Guid.NewGuid().ToString("N"));
            written = true;
            Write(profile, "token-profile");

            _store.DeleteProfile(Guid.NewGuid());
            _store.DeleteProfile(Guid.Empty);
            Assert.True(_store.DeleteProfile(profile.ProfileId) >= 1);
            Assert.True(_store.Contains(target));
            Assert.DoesNotContain(_store.List(), listed => listed.IsAi || listed.Name.StartsWith("Histq/ai.", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(_store.List("ai."));
        }
        finally
        {
            if (written) Cleanup(target);
        }
        Assert.False(_store.Contains(target));
    }

    [Fact]
    public void TheAITargetFormIsNoProfileTarget()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        foreach (var provider in CredentialTarget.AiProviders)
        {
            var target = CredentialTarget.ForAi(provider);
            Assert.True(target.IsAi);
            Assert.Equal($"Histq/ai.{provider}", target.Name);
            Assert.Null(CredentialTarget.TryParse(target.Name));
        }
        Assert.Throws<ArgumentException>(() => CredentialTarget.ForAi("openai"));
        Assert.Throws<ArgumentException>(() => CredentialTarget.ForAi("ollama"));
        Assert.Throws<ArgumentException>(() => CredentialTarget.ForAi(""));
        // The kind ai is reserved, in any case: no profile target can share the AI keys' names.
        Assert.Throws<ArgumentException>(() => new CredentialTarget("ai", Guid.NewGuid(), "example.com"));
        Assert.Throws<ArgumentException>(() => new CredentialTarget("AI", Guid.NewGuid(), "example.com"));
        Assert.Null(CredentialTarget.TryParse($"Histq/ai.{Guid.NewGuid().ToString("D").ToUpperInvariant()}.example.com"));
        Assert.Throws<ArgumentException>(() => _store.WriteOAuth(CredentialTarget.ForAi("custom"), new OAuthRecord("x", null)));
        Assert.Throws<ArgumentException>(() => _store.ReadOAuth(CredentialTarget.ForAi("custom")));
    }

    /// <summary>Whether each AI target exists (Contains, never a read; 1312 skips as <see cref="Write"/> does).</summary>
    private Dictionary<string, bool> AiPresence()
    {
        try
        {
            return CredentialTarget.AiProviders.ToDictionary(provider => provider, provider => _store.Contains(CredentialTarget.ForAi(provider)), StringComparer.Ordinal);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == ErrorNoSuchLogonSession)
        {
            Assert.Skip("Credential Manager has no logon session on this runner (1312)");
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var profile in _profiles)
        {
            try
            {
                _store.DeleteProfile(profile);
            }
            catch (Win32Exception)
            {
            }
        }
    }

    /// <summary>A target of a new random profile, deleted with all its records in Dispose.</summary>
    private CredentialTarget NewTarget()
    {
        var profile = Guid.NewGuid();
        _profiles.Add(profile);
        return new CredentialTarget("qa", profile, "example.com");
    }

    private static string ProfilePrefix(CredentialTarget target) =>
        $"qa.{target.ProfileId.ToString("D").ToUpperInvariant()}.";

    /// <summary>
    /// <paramref name="bytes"/> of UTF-8: ASCII with a two-byte <c>é</c> wherever it fits, so one straddles each
    /// 2560-byte part boundary (2559 is odd).
    /// </summary>
    private static string Secret(int bytes)
    {
        var text = new StringBuilder();
        var size = 0;
        while (size < bytes)
        {
            if (bytes - size >= 2 && size % CredentialStore.MaxSecretBytes == CredentialStore.MaxSecretBytes - 1)
            {
                text.Append('é');
                size += 2;
            }
            else
            {
                text.Append((char)('a' + size % 26));
                size++;
            }
        }
        return text.ToString();
    }

    /// <summary>A hosted runner's service session may have no Credential Manager: skip with the reason, never pass.</summary>
    private void Write(CredentialTarget target, string secret)
    {
        try
        {
            _store.Write(target, secret);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == ErrorNoSuchLogonSession)
        {
            Assert.Skip("Credential Manager has no logon session on this runner (1312)");
        }
    }

    /// <summary>Best effort, so a cleanup failure (1312 again) never hides the test's own result.</summary>
    private void Cleanup(params CredentialTarget[] targets)
    {
        foreach (var target in targets)
        {
            try
            {
                _store.Delete(target);
            }
            catch (Win32Exception)
            {
            }
        }
    }

    /// <summary>A record written straight to Credential Manager, as M5's store (or another write) left it.</summary>
    private static void RawWrite(string name, string value, string? comment)
    {
        var blob = Encoding.UTF8.GetBytes(value);
        var data = Marshal.AllocHGlobal(blob.Length);
        try
        {
            Marshal.Copy(blob, 0, data, blob.Length);
            var credential = new RawCredential
            {
                Type = 1, // CRED_TYPE_GENERIC
                TargetName = name,
                Comment = comment,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = data,
                Persist = 2, // CRED_PERSIST_LOCAL_MACHINE
                UserName = "Histq",
            };
            if (!CredWrite(ref credential, 0))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == ErrorNoSuchLogonSession) Assert.Skip("Credential Manager has no logon session on this runner (1312)");
                throw new Win32Exception(error);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(data);
        }
    }

    private static bool RawDelete(string name) => CredDelete(name, 1, 0);

    // CREDENTIALW, its FILETIME as two DWORDs.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RawCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public uint LastWrittenLow;
        public uint LastWrittenHigh;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref RawCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string targetName, uint type, uint flags);
}
