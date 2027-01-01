// Key feature and security tests for InitRepositoryAsync: it makes a repository in an empty folder, in a folder that
// already holds files (left untouched and untracked) and in a missing folder whose parent exists; it refuses a missing
// parent, a UNC path and the protected Windows folders before git runs, creating nothing. The rule itself is tested in the
// core (init.rs and tests/init.rs of histq-core), also for links. The refusal tests use a runner whose git does not exist,
// so a broken guard fails without running git.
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
            // `//x` is a plain absolute path on POSIX; the rule itself is checked in the core.
            return;
        }

        var error = await Assert.ThrowsAsync<IOException>(
            () => GitOperations.InitRepositoryAsync(path, NoGit(), new Dictionary<string, string>(), Token));

        Assert.Contains(
            OperatingSystem.IsWindows() ? "network and device paths" : "not a full path", error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task InitRepositoryRefusesTheWindowsAndProfileFoldersBeforeGitRuns()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // The environment's folders are read on Windows only; the rule is checked in the core.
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
