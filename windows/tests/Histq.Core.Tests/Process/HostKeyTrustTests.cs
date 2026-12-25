// Security tests for HostKeyTrust, never touching the network or the user's ~/.ssh: every known_hosts is a temp file
// passed explicitly, and the ssh-keyscan that runs is a fake (a script, so off Windows only) printing fixed public keys
// with a comment and junk. Option-looking, whitespace and pattern hosts are refused before ssh-keyscan runs; scan passes
// the Mac's arguments and keeps only the host's allowed key lines, with the fingerprints `ssh-keygen -lf` prints; trust
// appends exactly the scanned lines, leaves existing bytes identical, creates a missing file owner-only and refuses (writing
// nothing) when the host already has a different key of that type; the host is parsed from the Mac's ssh stderr forms.
// Ported from HostKeyTrustTests.swift at 24127bc.
using System.Text;

namespace Histq.Core.Tests;

public sealed class HostKeyTrustTests
{
    /// <summary>Throwaway public keys (made once with ssh-keygen; public halves only) and what `ssh-keygen -lf` printed.</summary>
    private const string Ed25519 = "AAAAC3NzaC1lZDI1NTE5AAAAIOB+nUDtLwdFZYYsbnJH8/UNCVVeBQ4jTW1WUfpDDSw8";

    private const string Ed25519Fingerprint = "SHA256:4r9GRfs8Y10BfeMYa4x+mfaBSsYXynVU7SJRrk6PebU";

    private const string OtherEd25519 = "AAAAC3NzaC1lZDI1NTE5AAAAILEBjGIOw4sbEQxPl971rxUHwqKoOD39jJwZcm75IRAA";

    private const string Ecdsa =
        "AAAAE2VjZHNhLXNoYTItbmlzdHAyNTYAAAAIbmlzdHAyNTYAAABBBF4lhDY2oZ5kpyckl6Maz9tfhjZkmluONVMZaSe0vIQaezV1SHYmcxVV500nbijszx9dVBWYQuNugtC8QPKoY9I=";

    private const string EcdsaFingerprint = "SHA256:MfBfp7Me++gpx1O6yNxO/GNyt9hqCGcAn4Le2gSj+2s";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly HostKeyTrust.Host Example = new("example.com", 2222);

    private static readonly string[] Lines =
        [$"[example.com]:2222 ssh-ed25519 {Ed25519}", $"[example.com]:2222 ecdsa-sha2-nistp256 {Ecdsa}"];

    private static readonly HostKeyTrust.Scan ExampleScan = new(Example,
        [new(Lines[0], "ssh-ed25519", Ed25519Fingerprint), new(Lines[1], "ecdsa-sha2-nistp256", EcdsaFingerprint)]);

    // A host starting with -, or with whitespace or known_hosts pattern syntax, is refused before ssh-keyscan runs (the
    // tool path does not exist, so a run would fail differently).
    [Fact]
    public async Task OptionWhitespaceAndPatternHostsRefused()
    {
        using var folder = new TempFolder();
        var trust = new HostKeyTrust(Fixtures.HermeticEnvironment(folder.Path),
            new SshTools(null, null, Path.Combine(folder.Path, "no-keyscan")));
        foreach (var name in new[] { "-oProxyCommand=touch /tmp/pwned", "-p", "example.com evil.com", "exa\tmple.com", "a\nb",
                                     "", "evil.com,example.com", "*", "h?st", "!evil.com", "[x]", "a|b", "git@example.com" })
        {
            var error = await Assert.ThrowsAsync<HostKeyTrustError>(
                () => trust.ScanAsync(new HostKeyTrust.Host(name), Token));
            Assert.Equal(HostKeyTrustError.InvalidHost(name), error);
        }

        var fromUrl = HostKeyTrust.HostFromRemoteUrl("-oProxyCommand=x:repo.git");
        Assert.NotNull(fromUrl);
        await Assert.ThrowsAsync<HostKeyTrustError>(() => trust.ScanAsync(fromUrl, Token));
        var badPort = await Assert.ThrowsAsync<HostKeyTrustError>(
            () => trust.ScanAsync(Example with { Port = 70000 }, Token));
        Assert.Equal(HostKeyTrustError.InvalidPort(70000), badPort);
    }

    // The Mac's ssh stderr forms name the host; only the changed-key form counts as changed.
    [Fact]
    public void HostFromMacStderrForms()
    {
        var unknown = GitError.HostKey(128,
            "No ED25519 host key is known for [example.com]:2222 and you have requested strict checking.\r\n"
            + "Host key verification failed.\r\nfatal: Could not read from remote repository.\n");
        var changed = GitError.HostKey(128,
            "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\n"
            + "@    WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!     @\n"
            + "Host key for example.org has changed and you have requested strict checking.\n"
            + "Host key verification failed.\n");

        Assert.Equal(Example, HostKeyTrust.HostFromGitError(unknown));
        Assert.Equal(new HostKeyTrust.Host("example.org"), HostKeyTrust.HostFromGitError(changed));
        Assert.Null(HostKeyTrust.HostFromGitError(GitError.Auth(128, "Permission denied (publickey).")));
        Assert.False(HostKeyTrust.IsKeyChanged(unknown));
        Assert.True(HostKeyTrust.IsKeyChanged(changed));
        Assert.Equal(Example, HostKeyTrust.HostFromRemoteUrl("ssh://git@example.com:2222/team/repo.git"));
        Assert.Equal(new HostKeyTrust.Host("example.org"), HostKeyTrust.HostFromRemoteUrl("git@example.org:team/repo.git"));
    }

    // What reaches known_hosts: one lower-case host and port, `[host]:port` for a port other than 22 (as ssh-keyscan and
    // ssh match it); an scp-like path is never read as a port.
    [Theory]
    [InlineData("ssh://git@host.example:2222/x.git", "host.example", 2222, "[host.example]:2222")]
    [InlineData("ssh://git@Host.EXAMPLE/x.git", "host.example", null, "host.example")]
    [InlineData("ssh://git@host.example:22/x.git", "host.example", 22, "host.example")]
    [InlineData("ssh://git@[::1]:22/x.git", "::1", 22, "::1")]
    [InlineData("ssh://git@[::1]:2200/x.git", "::1", 2200, "[::1]:2200")]
    [InlineData("git@Host.Example:2222/team/repo.git", "host.example", null, "host.example")]
    [InlineData("git@[::1]:team/repo.git", "::1", null, "::1")]
    public void HostFromRemoteUrlIsCanonical(string url, string name, int? port, string knownHostsName)
    {
        HostKeyTrust.Host? host = HostKeyTrust.HostFromRemoteUrl(url);

        Assert.Equal(new HostKeyTrust.Host(name, port), host);
        Assert.Equal(knownHostsName, host!.KnownHostsName);
    }

    [Fact]
    public void HostFromGitErrorReadsPlainHostPortAndUpperCase()
    {
        var error = GitError.HostKey(128,
            "No ED25519 host key is known for Example.COM:2222 and you have requested strict checking.\n");

        Assert.Equal(Example, HostKeyTrust.HostFromGitError(error));
    }

    // A one-letter drive is a local path on Windows, never scp host `c` (roadmap M6 follow-up).
    [Theory]
    [InlineData("C:\\x")]
    [InlineData("C:/x")]
    [InlineData("c:/Users/me/repo.git")]
    public void HostFromDriveLetterPathIsNull(string url) => Assert.Null(HostKeyTrust.HostFromRemoteUrl(url));

    // Scan passes the Mac's arguments and keeps only the host's allowed key lines, CRLF output included, with the
    // fingerprints ssh-keygen prints. A shell script stands in for ssh-keyscan, which Windows cannot run.
    [Fact]
    public async Task ScanKeepsOnlyTheHostsKeyLines()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The fake ssh-keyscan is a #!/bin/sh script, which Windows cannot start.");
        using var folder = new TempFolder();
        var argsFile = Path.Combine(folder.Path, "keyscan-args");
        var output = Path.Combine(folder.Path, "keyscan-output");
        string[] printed =
        [
            "# example.com:2222 SSH-2.0-OpenSSH_9.9", Lines[0], "evil.example ssh-ed25519 " + Ed25519,
            "[example.com]:2222 ssh-dss AAAA", "[example.com]:2222 ssh-ed25519 AAAA\tevil", Lines[1], "not a key line at all",
        ];
        File.WriteAllText(output, string.Join("\r\n", printed) + "\r\n");
        var keyscan = Path.Combine(folder.Path, "bin", "ssh-keyscan");
        Fixtures.WriteScript($"printf '%s\\n' \"$@\" > '{argsFile}'\ncat '{output}'", keyscan);
        var trust = new HostKeyTrust(Fixtures.HermeticEnvironment(folder.Path), new SshTools(null, null, keyscan));

        var scan = await trust.ScanAsync(Example, Token);

        Assert.Equal("-T\n5\n-p\n2222\n-t\ned25519,ecdsa,rsa\n--\nexample.com\n", File.ReadAllText(argsFile));
        Assert.Equal(ExampleScan.Host, scan.Host);
        Assert.Equal(ExampleScan.Keys, scan.Keys);
    }

    // Trust appends exactly the scanned lines after existing bytes (a missing final newline added first), and writes
    // nothing when the host already has a different key of a scanned type.
    [Fact]
    public void TrustAppendsAndRefusesAChangedKey()
    {
        using var folder = new TempFolder();
        var knownHosts = Path.Combine(folder.Path, "ssh", "known_hosts");
        Directory.CreateDirectory(Path.GetDirectoryName(knownHosts)!);
        // No final newline, a comment and a hashed entry: all must stay as they are.
        var existing = Encoding.UTF8.GetBytes(
            "|1|abc=|def= ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIExisting\n# keep me\nold.example ssh-rsa AAAAB3Nza");
        File.WriteAllBytes(knownHosts, existing);

        HostKeyTrust.Trust(ExampleScan, knownHosts);

        var appended = Encoding.UTF8.GetBytes("\n" + string.Join('\n', Lines) + "\n");
        Assert.Equal([.. existing, .. appended], File.ReadAllBytes(knownHosts));

        var changed = Encoding.UTF8.GetBytes($"# other\n[EXAMPLE.com]:2222,other.example ssh-ed25519 {OtherEd25519}\n");
        File.WriteAllBytes(knownHosts, changed);
        var error = Assert.Throws<HostKeyTrustError>(() => HostKeyTrust.Trust(ExampleScan, knownHosts));
        Assert.Equal(HostKeyTrustError.KeyChanged("[example.com]:2222"), error);
        Assert.Equal(changed, File.ReadAllBytes(knownHosts));
    }

    // A scan built by hand, with a line that is no key of its host or another type beside it, is refused before any file
    // or folder is made.
    [Fact]
    public void TrustRefusesAWrongScanAndCreatesNothing()
    {
        using var folder = new TempFolder();
        var knownHosts = Path.Combine(folder.Path, "new-ssh", "known_hosts");
        var key = ExampleScan.Keys[0];

        foreach (var wrong in new[]
                 {
                     key with { Line = "evil.example ssh-ed25519 " + Ed25519 },
                     key with { Line = key.Line + "\nevil.example ssh-ed25519 " + Ed25519 },
                     key with { Line = "" },
                     key with { Type = "ssh-rsa" },
                 })
        {
            Assert.Throws<ArgumentException>(
                () => HostKeyTrust.Trust(new HostKeyTrust.Scan(Example, [key, wrong]), knownHosts));
        }

        Assert.Equal(
            HostKeyTrustError.NoKeys("[example.com]:2222"),
            Assert.Throws<HostKeyTrustError>(
                () => HostKeyTrust.Trust(new HostKeyTrust.Scan(Example, []), knownHosts)));
        Assert.False(Directory.Exists(Path.GetDirectoryName(knownHosts)));
    }

    // A missing known_hosts (and its folder) is created owner-only with exactly the scanned lines.
    [Fact]
    public void TrustCreatesAMissingFileOwnerOnly()
    {
        using var folder = new TempFolder();
        var knownHosts = Path.Combine(folder.Path, "new-ssh", "known_hosts");

        HostKeyTrust.Trust(ExampleScan, knownHosts);

        Assert.Equal(string.Join('\n', Lines) + "\n", File.ReadAllText(knownHosts));
        OwnerOnly.AssertFile(knownHosts);
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = Fixtures.MakeTempDirectory("HistqHostKey");

        public void Dispose() => Fixtures.RemoveTempDirectory(Path);
    }
}
