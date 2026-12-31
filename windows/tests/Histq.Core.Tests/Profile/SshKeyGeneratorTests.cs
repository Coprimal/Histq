// Security tests for SshKeyGenerator, with the real ssh-keygen (SshTools.Default: /usr/bin on the Mac, Windows' OpenSSH
// or Git's usr\bin on CI) writing histq-qa-* keys into a temp folder with its own HOME, never ~/.ssh: an existing
// private or public key file (or a dangling link) is never replaced; an option-looking or multi-line comment, an unsafe
// path and a UNC or device path are refused before anything runs; a key folder that is a link is refused; a new pair
// matches (`ssh-keygen -y`) and its private key is owner-only, also one that a failed or cancelled run leaves. No
// assertion ever reads private key bytes. Ported from SSHKeyGeneratorTests.swift at 24127bc.
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Histq.Core.Tests;

public sealed class SshKeyGeneratorTests
{
    private const string Comment = "me@histq.invalid";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // An existing private key, public key or (off Windows) dangling symlink stops generation and stays as it was.
    [Fact]
    public async Task RefusesToOverwrite()
    {
        using var sandbox = new Sandbox();
        Directory.CreateDirectory(sandbox.Keys);
        var old = "old key\n"u8.ToArray();

        var privateKey = sandbox.Key("histq-qa-private-exists");
        File.WriteAllBytes(privateKey, old);
        var error = await Assert.ThrowsAsync<SshKeyGeneratorError>(
            () => sandbox.Generator.GenerateAsync(privateKey, Comment, Token));
        Assert.Equal(SshKeyGeneratorError.KeyExists(privateKey), error);
        Assert.Equal(old, File.ReadAllBytes(privateKey));
        Assert.False(File.Exists(privateKey + ".pub"));

        var pubOnly = sandbox.Key("histq-qa-pub-exists");
        File.WriteAllBytes(pubOnly + ".pub", old);
        error = await Assert.ThrowsAsync<SshKeyGeneratorError>(
            () => sandbox.Generator.GenerateAsync(pubOnly, Comment, Token));
        Assert.Equal(SshKeyGeneratorError.KeyExists(pubOnly + ".pub"), error);
        Assert.Equal(old, File.ReadAllBytes(pubOnly + ".pub"));
        Assert.False(File.Exists(pubOnly));

        if (!OperatingSystem.IsWindows())
        {
            var link = sandbox.Key("histq-qa-dangling");
            var target = Path.Combine(sandbox.Folder, "outside-target");
            File.CreateSymbolicLink(link, target);
            error = await Assert.ThrowsAsync<SshKeyGeneratorError>(
                () => sandbox.Generator.GenerateAsync(link, Comment, Token));
            Assert.Equal(SshKeyGeneratorError.KeyExists(link), error);
            Assert.False(File.Exists(target));
        }
    }

    // Option-looking or multi-line comments, unsafe paths and UNC or device paths are refused before anything runs.
    [Fact]
    public async Task UnsafeInputAndUncPathsRefused()
    {
        using var sandbox = new Sandbox();
        var key = sandbox.Key("histq-qa-id");
        foreach (var comment in new[] { "-N", "-oProxyCommand=x", Comment + "\nssh-ed25519 AAAA evil", "a\rb", "a\0b" })
        {
            var error = await Assert.ThrowsAsync<SshKeyGeneratorError>(
                () => sandbox.Generator.GenerateAsync(key, comment, Token));
            Assert.Equal(SshKeyGeneratorError.InvalidComment(comment), error);
        }

        var sep = Path.DirectorySeparatorChar;
        string[] paths =
        [
            $"{sandbox.Folder}{sep}-f", $"{sandbox.Folder}{sep}-N", $"{sandbox.Folder}{sep}a\nb", $"{sandbox.Folder}{sep}",
            "relative/histq-qa-id", @"\\server\share\histq-qa-id", "//server/share/histq-qa-id", @"\\?\C:\keys\histq-qa-id",
            @"\\.\C:\keys\histq-qa-id", "//?/C:/keys/histq-qa-id", @" \\server\share\histq-qa-id",
        ];
        foreach (var path in paths)
        {
            var error = await Assert.ThrowsAsync<SshKeyGeneratorError>(
                () => sandbox.Generator.GenerateAsync(path, Comment, Token));
            Assert.Equal(SshKeyGeneratorError.InvalidPath(path), error);
        }

        Assert.True(SshKeyGenerator.IsUncOrDevicePath("//server/share/histq-qa-id"));
        Assert.False(SshKeyGenerator.IsUncOrDevicePath(key));
        Assert.False(Directory.Exists(sandbox.Keys), "nothing ran");
    }

    // A key folder that is a link (a junction on Windows, a symlink elsewhere) is refused and nothing is written through it.
    [Fact]
    public async Task LinkedFolderRefused()
    {
        using var sandbox = new Sandbox();
        var target = Path.Combine(sandbox.Folder, "elsewhere");
        Directory.CreateDirectory(target);
        Fixtures.MakeFolderLink(sandbox.Keys, target);

        var error = await Assert.ThrowsAsync<SshKeyGeneratorError>(
            () => sandbox.Generator.GenerateAsync(sandbox.Key("histq-qa-linked"), Comment, Token));

        Assert.Equal(SshKeyGeneratorErrorKind.ReparsePoint, error.Kind);
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    // A new ed25519 pair: the returned line is the .pub, `ssh-keygen -y` derives the same key from the private key, and
    // the private key is owner-only (mode 600 and a 700 folder off Windows, a protected user-only access list on Windows).
    [Fact]
    public async Task GeneratesMatchingOwnerOnlyPair()
    {
        using var sandbox = new Sandbox();
        var key = sandbox.Key("histq-qa-generated");

        var publicKey = await sandbox.Generator.GenerateAsync(key, Comment, Token);

        Assert.StartsWith("ssh-ed25519 ", publicKey, StringComparison.Ordinal);
        Assert.EndsWith(" " + Comment, publicKey, StringComparison.Ordinal);
        Assert.Equal(publicKey, File.ReadAllText(key + ".pub").Trim());
        var derived = await new GitRunner(sandbox.Tools.Keygen!).RunAsync(
            ["-y", "-f", key], sandbox.Folder, sandbox.Environment, ct: Token);
        Assert.Equal(KeyPart(publicKey), KeyPart(derived.Text));
        OwnerOnly.AssertFile(key);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(sandbox.Keys));
        }
    }

    // A run that fails or is cancelled after ssh-keygen wrote the key leaves an owner-only key, and the first error
    // counts. A key that was there before keeps its access. A shell script stands in for ssh-keygen.
    [Fact]
    public async Task LeftoverKeyIsOwnerOnly()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows cannot start the fake ssh-keygen, a #!/bin/sh script.");
        using var sandbox = new Sandbox();
        var keygen = Path.Combine(sandbox.Folder, "bin", "ssh-keygen");
        // The sixth argument is the path.
        Fixtures.WriteScript(
            "umask 022\necho key > \"$6\"\ncase \"$6\" in *slow) exec sleep 60;; esac\nexit 3", keygen);
        var generator = new SshKeyGenerator(sandbox.Environment, new SshTools(null, keygen, null));

        var failed = sandbox.Key("histq-qa-failed");
        var error = await Assert.ThrowsAsync<SshKeyGeneratorError>(
            () => generator.GenerateAsync(failed, Comment, Token));
        Assert.Equal(SshKeyGeneratorErrorKind.Failed, error.Kind);
        OwnerOnly.AssertFile(failed);

        var slow = sandbox.Key("histq-qa-slow");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = generator.GenerateAsync(slow, Comment, cancel.Token);
        while (!File.Exists(slow))
        {
            Assert.False(run.IsCompleted);
            await Task.Delay(10, Token);
        }

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        OwnerOnly.AssertFile(slow);

        if (!OperatingSystem.IsWindows())
        {
            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
            File.SetUnixFileMode(slow, mode);
            await Assert.ThrowsAsync<SshKeyGeneratorError>(() => generator.GenerateAsync(slow, Comment, Token));
            Assert.Equal(mode, File.GetUnixFileMode(slow));
        }
    }

    /// <summary>The type and base64 fields of a public key line (the comment dropped).</summary>
    private static string KeyPart(string line) => string.Join(' ', line.Trim().Split(' ').Take(2));

    /// <summary>A temp folder with its own HOME, the machine's ssh-keygen and a keys folder (not made yet).</summary>
    private sealed class Sandbox : IDisposable
    {
        public Sandbox()
        {
            var home = Path.Combine(Folder, "home");
            Directory.CreateDirectory(home);
            Environment = Fixtures.HermeticEnvironment(home);
            Assert.NotNull(Tools.Keygen);
            Generator = new SshKeyGenerator(Environment, Tools);
        }

        public string Folder { get; } = Fixtures.MakeTempDirectory("HistqSshKey");

        public SshTools Tools { get; } = SshTools.Default;

        public Dictionary<string, string> Environment { get; }

        public SshKeyGenerator Generator { get; }

        public string Keys => Path.Combine(Folder, "keys");

        public string Key(string name) => Path.Combine(Keys, name);

        public void Dispose() => Fixtures.RemoveTempDirectory(Folder);
    }
}

/// <summary>Checks that a file is readable and writable by its owner only.</summary>
internal static class OwnerOnly
{
    /// <summary>Mode 600 off Windows; on Windows an access list with inheritance off and one rule: the current user, full
    /// control.</summary>
    public static void AssertFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            AssertWindowsAcl(path, isInherited: false);
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    /// <summary>Windows only: the same one rule, from the access list of the file's folder.</summary>
    public static void AssertInheritedFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            AssertWindowsAcl(path, isInherited: true);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void AssertWindowsAcl(string path, bool isInherited)
    {
        var security = new FileInfo(path).GetAccessControl();
        Assert.Equal(!isInherited, security.AreAccessRulesProtected);
        var rule = Assert.Single(security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
        using var identity = WindowsIdentity.GetCurrent();
        Assert.Equal(identity.User, rule.IdentityReference);
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
        Assert.Equal(isInherited, rule.IsInherited);
    }
}
