// GitOperations.CloneAsync over "clone.run" of histq_core.h: which lines are progress, what it refuses, and what a clone
// that was stopped leaves. The rules themselves are tested in core/histq-core/tests/clone.rs, a clone with a token in
// NetworkTokenTests, and one of a local path on Windows in WindowsGitProbeTests.
namespace Histq.Core.Tests;

public sealed class CloneTests : IDisposable
{
    private const string NoScript = "Windows cannot run a script as git.";

    private static readonly Dictionary<string, string> Env = new() { ["PATH"] = "/usr/bin:/bin" };

    private readonly string _folder = Fixtures.MakeTempDirectory("HistqClone");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Fixtures.RemoveTempDirectory(_folder);

    /// <summary>A git that runs <paramref name="script"/>, with the new folder in <c>$NEW</c>.</summary>
    private GitRunner Git(string script)
    {
        var git = Path.Combine(_folder, "git");
        Fixtures.WriteScript("NEW=$5\n" + script, git);
        return new GitRunner(git);
    }

    [Fact]
    public async Task OnlyStderrIsProgress()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoScript);
        var git = Git("echo out; printf 'a: 1%%\\ra: 2%%\\nlast' >&2");
        var lines = new List<string>();

        await GitOperations.CloneAsync("x", Path.Combine(_folder, "new"), git, Env, lines.Add, ct: Token);
        Assert.Equal(["a: 1%", "a: 2%", "last"], lines);
    }

    [Fact]
    public async Task RefusesBeforeGitRuns()
    {
        var git = new GitRunner(Path.Combine(_folder, "no-git"));
        Task Clone(string destination) =>
            GitOperations.CloneAsync("x", destination, git, Env, _ => { }, ct: Token);

        var error = await Assert.ThrowsAsync<IOException>(() => Clone(_folder));
        Assert.Equal($"{_folder} already exists, so nothing was cloned into it.", error.Message);
        var orphan = Path.Combine(_folder, "missing", "new");
        error = await Assert.ThrowsAsync<IOException>(() => Clone(orphan));
        Assert.Equal($"{orphan} cannot be cloned into: its parent folder must exist.", error.Message);
    }

    // Never "no limit".
    [Fact]
    public async Task ATimeLimitOfZeroIsNoTime()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoScript);
        var clone = GitOperations.CloneAsync(
            "x", Path.Combine(_folder, "new"), Git("exec sleep 60"), Env, _ => { }, TimeSpan.Zero, Token);
        Assert.Equal(GitError.Timeout(), await Assert.ThrowsAsync<GitError>(() => clone));
    }

    // Cancel stops git, not only the wait for it, and what git had made is gone or named.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelLeavesNothingOrSaysSo(bool holdsLink)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoScript);
        var destination = Path.Combine(_folder, "new");
        var link = holdsLink ? "ln -s \"$PWD\" \"$NEW/link\"; " : "";
        var git = Git($"mkdir -p \"$NEW/.git\"; {link}echo started >&2; exec sleep 60");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var clone = GitOperations.CloneAsync("x", destination, git, Env, _ => cancel.Cancel(), ct: cancel.Token);
        if (holdsLink)
        {
            var left = await Assert.ThrowsAsync<CloneLeftError>(() => clone);
            Assert.IsAssignableFrom<OperationCanceledException>(left.Error);
            Assert.Contains($"it holds a link: {destination}/link", left.Message, StringComparison.Ordinal);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => clone);
        }

        Assert.Equal(holdsLink, Directory.Exists(destination));
    }
}
