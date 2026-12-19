// Key feature and security tests for InitRepositoryAsync: it makes a repository in an empty folder, in a folder that
// already holds files (left untouched and untracked) and in a missing folder whose parent exists; it refuses a missing
// parent and a UNC path before git runs, creating nothing. The drive root, device path and user profile refusals are
// checked on the pure string rule (both flavors, a stand-in profile), so no test ever hands a real root or the real
// profile to git; the refusal tests use a runner whose git does not exist, so a broken guard fails without running git.
// Ported from GitOperations.swift at dc864cb (initRepository 1748; the Mac has no test for it).
namespace Histq.Core.Tests;

public sealed class InitRepositoryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task InitRepositoryCreatesARepositoryInAnEmptyFolder()
    {
        var temp = Fixtures.MakeTempDirectory("HistqInit");
        try
        {
            var folder = Path.Combine(temp, "empty");
            Directory.CreateDirectory(folder);
            var (runner, env) = await GitIn(temp);

            await GitOperations.InitRepositoryAsync(folder, runner, env, Token);

            Assert.Equal(folder, await TopLevel(runner, folder, env), ignoreCase: OperatingSystem.IsWindows());
        }
        finally
        {
            Fixtures.RemoveTempDirectory(temp);
        }
    }

    [Fact]
    public async Task InitRepositoryKeepsTheFilesOfAFolderThatHoldsSome()
    {
        var temp = Fixtures.MakeTempDirectory("HistqInit");
        try
        {
            var folder = Path.Combine(temp, "project");
            Directory.CreateDirectory(Path.Combine(folder, "src"));
            await File.WriteAllTextAsync(Path.Combine(folder, "README.md"), "# Project\n", Token);
            await File.WriteAllTextAsync(Path.Combine(folder, "src", "main.c"), "int main(void) { return 0; }\n", Token);
            var before = Fixtures.Snapshot(folder);
            var (runner, env) = await GitIn(temp);

            await GitOperations.InitRepositoryAsync(folder, runner, env, Token);

            Assert.Equal(folder, await TopLevel(runner, folder, env), ignoreCase: OperatingSystem.IsWindows());
            var after = Fixtures.Snapshot(folder)
                .Where(entry => entry != ".git" && !entry.StartsWith(".git" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                .ToArray();
            Assert.Equal(before, after);
            var status = (await runner.RunAsync(["status", "--porcelain"], folder, env, ct: Token)).Text;
            Assert.Equal(["?? README.md", "?? src/"], status.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(temp);
        }
    }

    [Fact]
    public async Task InitRepositoryCreatesAMissingFolderWhoseParentExists()
    {
        var temp = Fixtures.MakeTempDirectory("HistqInit");
        try
        {
            var folder = Path.Combine(temp, "new-repo");
            var (runner, env) = await GitIn(temp);

            await GitOperations.InitRepositoryAsync(folder + Path.DirectorySeparatorChar, runner, env, Token);

            Assert.True(Directory.Exists(folder));
            Assert.Equal(folder, await TopLevel(runner, folder, env), ignoreCase: OperatingSystem.IsWindows());
        }
        finally
        {
            Fixtures.RemoveTempDirectory(temp);
        }
    }

    [Fact]
    public async Task InitRepositoryRefusesAMissingParentAndCreatesNothing()
    {
        var temp = Fixtures.MakeTempDirectory("HistqInit");
        try
        {
            var parent = Path.Combine(temp, "missing");
            var folder = Path.Combine(parent, "repo");

            var error = await Assert.ThrowsAsync<IOException>(
                () => GitOperations.InitRepositoryAsync(folder, NoGit(), new Dictionary<string, string>(), Token));

            Assert.Contains("parent folder must exist", error.Message, StringComparison.Ordinal);
            Assert.False(Directory.Exists(parent));
            Assert.Empty(Directory.EnumerateFileSystemEntries(temp));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(temp);
        }
    }

    [Theory]
    [InlineData(@"\\histq-test.invalid\share\repo")]
    [InlineData("//histq-test.invalid/share/repo")]
    public async Task InitRepositoryRefusesAUncPathBeforeGitRuns(string path)
    {
        if (!OperatingSystem.IsWindows() && path.StartsWith('/'))
        {
            // `//x` is a plain absolute path on POSIX; the rule itself is checked in the theory below.
            return;
        }

        var error = await Assert.ThrowsAsync<IOException>(
            () => GitOperations.InitRepositoryAsync(path, NoGit(), new Dictionary<string, string>(), Token));

        Assert.Contains(
            OperatingSystem.IsWindows() ? "network and device paths" : "not a full path", error.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"\\histq-test.invalid\share\repo", "NetworkOrDevicePath")]
    [InlineData("//histq-test.invalid/share/repo", "NetworkOrDevicePath")]
    [InlineData(@"\\?\C:\repo", "NetworkOrDevicePath")]
    [InlineData(@"\\.\C:\repo", "NetworkOrDevicePath")]
    [InlineData(@"\??\C:\repo", "NetworkOrDevicePath")]
    [InlineData(@"C:\", "DriveRoot")]
    [InlineData("C:/", "DriveRoot")]
    [InlineData(@"d:\", "DriveRoot")]
    [InlineData(@"C:\Projects\..", "DriveRoot")]
    [InlineData(@"C:\Users\me", "UserProfile")]
    [InlineData(@"c:\users\ME\", "UserProfile")]
    [InlineData(@"C:\Users\me\Projects\..", "UserProfile")]
    [InlineData("C:", "NotFullPath")]
    [InlineData("C:repo", "NotFullPath")]
    [InlineData(@"\repo", "NotFullPath")]
    [InlineData("repo", "NotFullPath")]
    [InlineData("", "NotFullPath")]
    [InlineData(@"C:\Users\me\Projects\app", "None")]
    [InlineData(@"C:\Users", "None")]
    [InlineData(@"D:\repo", "None")]
    public void InitDestinationRuleOnWindows(string path, string expected)
    {
        Assert.Equal(expected, GitOperations.InitDestinationRefusal(path, @"C:\Users\me", PathFlavor.Windows).ToString());
    }

    [Theory]
    [InlineData("/", "DriveRoot")]
    [InlineData("/home/..", "DriveRoot")]
    [InlineData("/home/me", "UserProfile")]
    [InlineData("/home/me/", "UserProfile")]
    [InlineData("repo", "NotFullPath")]
    [InlineData("/home/me/projects/app", "None")]
    [InlineData("/home/ME", "None")]
    public void InitDestinationRuleOnPosix(string path, string expected)
    {
        Assert.Equal(expected, GitOperations.InitDestinationRefusal(path, "/home/me", PathFlavor.Posix).ToString());
    }

    private static readonly (IReadOnlyList<string> Roots, IReadOnlyList<string> Exact) Protected =
        ([@"C:\Windows", @"C:\Program Files", @"C:\Program Files (x86)"],
            [@"C:\ProgramData", @"C:\Users\me\AppData\Roaming", @"C:\Users\me\AppData\Local"]);

    [Theory]
    [InlineData(@"C:\Windows", "ProtectedFolder")]
    [InlineData(@"c:\windows\System32", "ProtectedFolder")]
    [InlineData(@"C:\Windows\..\Windows\Temp", "ProtectedFolder")]
    [InlineData(@"C:\Program Files", "ProtectedFolder")]
    [InlineData(@"C:\Program Files (x86)\Tool", "ProtectedFolder")]
    [InlineData(@"C:\ProgramData", "ProtectedFolder")]
    [InlineData(@"C:\Users\me\AppData\Roaming", "ProtectedFolder")]
    [InlineData(@"C:\Users\me\AppData\Local\", "ProtectedFolder")]
    [InlineData(@"C:\Users\me", "UserProfile")]
    [InlineData(@"C:\ProgramData\app", "None")]
    [InlineData(@"C:\Users\me\AppData\Local\app", "None")]
    [InlineData(@"C:\Windows2", "None")]
    [InlineData(@"C:\Users\me\Projects\app", "None")]
    public void InitDestinationRuleRefusesProtectedWindowsFolders(string path, string expected)
    {
        Assert.Equal(
            expected, GitOperations.InitDestinationRefusal(path, @"C:\Users\me", PathFlavor.Windows, Protected).ToString());
    }

    [Fact]
    public async Task InitRepositoryRefusesTheWindowsAndProfileFoldersBeforeGitRuns()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The environment's folders are read on Windows only; the rule is checked above on any host.
        }

        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var path in new[] { windows, Path.Combine(windows, "Temp"), profile })
        {
            await Assert.ThrowsAsync<IOException>(
                () => GitOperations.InitRepositoryAsync(path, NoGit(), new Dictionary<string, string>(), Token));
        }
    }

    [Fact]
    public async Task InitRepositoryRefusesTheAppDataRootsAndProgramDataBeforeGitRuns()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
                     Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.ProgramFiles,
                 })
        {
            var error = await Assert.ThrowsAsync<IOException>(
                () => GitOperations.InitRepositoryAsync(
                    Environment.GetFolderPath(folder), NoGit(), new Dictionary<string, string>(), Token));
            Assert.Contains("protected system folder", error.Message, StringComparison.Ordinal);
        }
    }

    // Security: a folder named through a link (a symlink here, a junction in the Windows run) that leads to a protected
    // folder is refused like that folder, also when the folder to make is not there yet; an ordinary subfolder is not.
    [Fact]
    public void InitDestinationIsRefusedThroughALinkToAProtectedFolder()
    {
        var temp = Fixtures.MakeTempDirectory("HistqInit");
        try
        {
            var system = Path.Combine(temp, "system");
            Directory.CreateDirectory(Path.Combine(system, "inner"));
            var plain = Path.Combine(temp, "plain");
            Directory.CreateDirectory(Path.Combine(plain, "inner"));
            var link = Path.Combine(temp, "x");
            Fixtures.MakeFolderLink(link, system);
            // Core tests run without Histq.Platform's reader (the app sets it at launch): on Windows read the junction's
            // target here, for this test's links only.
            var previous = WorkspaceDisk.WindowsReparseReader;
            if (OperatingSystem.IsWindows())
            {
                WorkspaceDisk.WindowsReparseReader = path =>
                    path.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && new FileInfo(path).LinkTarget is { } target
                        ? ReparseDataTests.Junction(target.StartsWith(@"\??\", StringComparison.Ordinal) ? target : @"\??\" + target)
                        : null;
            }

            try
            {
                AssertRefusedThroughLink(temp, system, plain, link);
            }
            finally
            {
                WorkspaceDisk.WindowsReparseReader = previous;
            }
        }
        finally
        {
            Fixtures.RemoveTempDirectory(temp);
        }
    }

    private static void AssertRefusedThroughLink(string temp, string system, string plain, string link)
    {
        var guarded = ((IReadOnlyList<string>)[WorkspaceDisk.Host.RealPath(system)!], (IReadOnlyList<string>)[]);

        foreach (var path in new[] { link, Path.Combine(link, "inner"), Path.Combine(link, "not-made-yet") })
        {
            Assert.Equal(
                GitOperations.InitRefusal.ProtectedFolder,
                GitOperations.ResolvedDestinationRefusal(path, null, PathFlavor.Host, guarded));
        }

        Assert.Equal(
            GitOperations.InitRefusal.None,
            GitOperations.ResolvedDestinationRefusal(Path.Combine(plain, "inner"), null, PathFlavor.Host, guarded));
        Assert.Equal(
            GitOperations.InitRefusal.None,
            GitOperations.ResolvedDestinationRefusal(Path.Combine(plain, "new"), null, PathFlavor.Host, guarded));
    }

    /// <summary>A runner and a hermetic environment (HOME in <paramref name="temp"/>).</summary>
    private static async Task<(GitRunner Runner, Dictionary<string, string> Env)> GitIn(string temp)
    {
        var home = Path.Combine(temp, "home");
        Directory.CreateDirectory(home);
        return (new GitRunner(await Fixtures.GitAsync()), Fixtures.HermeticEnvironment(home));
    }

    /// <summary>A runner whose git does not exist: a refusal that failed to stop the call would not run git.</summary>
    private static GitRunner NoGit() => new(Path.Combine(Path.GetTempPath(), $"histq-no-git-{Guid.NewGuid():N}"));

    private static async Task<string> TopLevel(GitRunner runner, string folder, IReadOnlyDictionary<string, string> env)
    {
        var text = (await runner.RunAsync(["rev-parse", "--show-toplevel"], folder, env, ct: Token)).Text.Trim();
        return Path.GetFullPath(text);
    }
}
