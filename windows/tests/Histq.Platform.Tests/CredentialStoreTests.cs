using System.ComponentModel;
using Histq.Platform.SystemServices;

namespace Histq.Platform.Tests;

// These run against the real Credential Manager under Histq/qa.<random profile id>.<host> targets (kind qa, never a
// hosting kind, so a real token is never overwritten), deleted in finally.
public sealed class CredentialStoreTests
{
    private const string WindowsOnly = "The credential tests need Windows Credential Manager.";
    private const int ErrorNoSuchLogonSession = 1312;

    private readonly CredentialStore _store = new();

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
    public void ASecretOverTheBlobLimitIsRefused()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), WindowsOnly);
        var target = new CredentialTarget("qa", Guid.NewGuid(), "example.com");
        try
        {
            Write(target, "token-kept");
            // Over the limit in UTF-8 bytes, not chars: refused with no secret text, the old secret stays.
            var marker = Guid.NewGuid().ToString("N");
            var tooLong = marker + new string('é', CredentialStore.MaxSecretBytes / 2);
            Assert.True(tooLong.Length < CredentialStore.MaxSecretBytes);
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
}
