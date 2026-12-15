// Key feature tests for GitOperations.PullBranchAsync: a branch that is not checked out pulled from its upstream without
// a checkout. Fast-forward, in-memory merge and rebase move only the branch; conflicts, a diverged fast-forward-only
// pull, a signed rebase, merge commits to rebase, an older git (injected through GitOperations.GitVersionOverride, never
// a real old git) and a branch checked out in a worktree leave the branch, HEAD, the index and the files as they were.
// Local folder remotes only, so every case runs with Git for Windows too.
// Ported from PullBranchTests.swift at 888c259 (55-204).
namespace Histq.Core.Tests;

public sealed class PullBranchTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary><c>up</c> (the remote, <c>main</c> checked out) and its clone <c>local</c> (<c>main</c> checked out),
    /// whose local <c>dev</c> tracks <c>origin/dev</c>; both start at the same commit.</summary>
    private sealed class Setup : IDisposable
    {
        private Setup(Sandbox sandbox, string up, string local)
        {
            Sandbox = sandbox;
            Up = up;
            Local = local;
            Ops = OpsWith(null);
        }

        public Sandbox Sandbox { get; }

        public string Up { get; }

        public string Local { get; }

        public GitOperations Ops { get; }

        public static async Task<Setup> CreateAsync()
        {
            var sandbox = await Sandbox.CreateAsync();
            try
            {
                var up = await sandbox.MakeRepoAsync("up");
                await sandbox.GitAsync(["branch", "dev"], up);
                var local = Path.Combine(sandbox.Root, "local");
                await sandbox.GitAsync(["clone", "-q", Fixtures.ShellPath(up), Fixtures.ShellPath(local)], sandbox.Root);
                await sandbox.GitAsync(["config", "user.name", "Local"], local);
                await sandbox.GitAsync(["config", "user.email", "local@histq.invalid"], local);
                await sandbox.GitAsync(["branch", "--track", "dev", "origin/dev"], local);
                return new Setup(sandbox, up, local);
            }
            catch
            {
                sandbox.Dispose();
                throw;
            }
        }

        /// <summary>Operations on <c>local</c>; with <paramref name="version"/>, the git version the pull checks.</summary>
        public GitOperations OpsWith(GitVersion? version) =>
            new(Sandbox.Runner, Local, profile: null, Sandbox.Base, networkTimeout: TimeSpan.FromSeconds(30))
            {
                GitVersionOverride = version,
            };

        public Task<string> GitAsync(string repo, params string[] args) => Sandbox.GitAsync(args, repo);

        /// <summary>Commits <paramref name="text"/> to <paramref name="file"/> on <c>dev</c> of <paramref name="repo"/>
        /// without leaving <c>main</c> checked out there.</summary>
        public async Task<string> CommitAsync(string file, string text, string repo, string message)
        {
            await GitAsync(repo, "checkout", "-q", "dev");
            await File.WriteAllTextAsync(Path.Combine(repo, file), text, Token);
            await GitAsync(repo, "add", file);
            await GitAsync(repo, "commit", "-q", "-m", message);
            var hash = await GitAsync(repo, "rev-parse", "HEAD");
            await GitAsync(repo, "checkout", "-q", "main");
            return hash;
        }

        public Task<string> RevAsync(string revision) => GitAsync(Local, "rev-parse", revision);

        /// <summary>HEAD, the checked-out branch, the index's tree and the porcelain status of <c>local</c>.</summary>
        public async Task<string[]> CheckoutAsync() =>
        [
            await RevAsync("HEAD"), await GitAsync(Local, "symbolic-ref", "HEAD"),
            await GitAsync(Local, "write-tree"), await GitAsync(Local, "status", "--porcelain"),
        ];

        public void Dispose() => Sandbox.Dispose();
    }

    // Behind only: every mode fast-forwards dev; up to date changes nothing; HEAD and files stay (Swift 55).
    [Fact]
    public async Task FastForward()
    {
        using var fx = await Setup.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fx.Local, "tracked.txt"), "wip\n", Token);
        var before = await fx.CheckoutAsync();
        var remote = await fx.CommitAsync("b.txt", "b\n", fx.Up, "remote b");

        await fx.Ops.PullBranchAsync("dev", "origin", "dev", GitOperations.PullMode.FastForwardOnly, Token);
        Assert.Equal(remote, await fx.RevAsync("dev"));
        Assert.Equal(remote, await fx.RevAsync("origin/dev"));
        await fx.Ops.PullBranchAsync("dev", "origin", "dev", GitOperations.PullMode.Rebase, Token);
        Assert.Equal(remote, await fx.RevAsync("dev"));
        Assert.Equal(before, await fx.CheckoutAsync());
    }

    // Diverged, fast-forward if possible: a merge commit with pull's message, local then fetched parent (Swift 71).
    [Fact]
    public async Task MergeInMemory()
    {
        using var fx = await Setup.CreateAsync();
        var before = await fx.CheckoutAsync();
        var mine = await fx.CommitAsync("a.txt", "a\n", fx.Local, "local a");
        var remote = await fx.CommitAsync("b.txt", "b\n", fx.Up, "remote b");

        await fx.Ops.PullBranchAsync("dev", "origin", "dev", GitOperations.PullMode.FastForward, Token);
        Assert.Equal(mine, await fx.RevAsync("dev^1"));
        Assert.Equal(remote, await fx.RevAsync("dev^2"));
        var url = await fx.GitAsync(fx.Local, "config", "remote.origin.url");
        Assert.Equal(
            $"Merge branch 'dev' of {url} into dev", await fx.GitAsync(fx.Local, "log", "-1", "--format=%s", "dev"));
        Assert.Equal("a.txt\nb.txt\ntracked.txt", await fx.GitAsync(fx.Local, "ls-tree", "--name-only", "dev"));
        Assert.Equal(before, await fx.CheckoutAsync());
    }

    // Diverged, fast-forward only: refused, dev unchanged (Swift 88).
    [Fact]
    public async Task FastForwardOnlyDiverged()
    {
        using var fx = await Setup.CreateAsync();
        var mine = await fx.CommitAsync("a.txt", "a\n", fx.Local, "local a");
        await fx.CommitAsync("b.txt", "b\n", fx.Up, "remote b");

        var error = await Assert.ThrowsAsync<GitError>(() =>
            fx.Ops.PullBranchAsync("dev", "origin", "dev", GitOperations.PullMode.FastForwardOnly, Token));
        Assert.Equal(GitErrorKind.NonFastForward, error.Kind);
        Assert.Equal(mine, await fx.RevAsync("dev"));
    }

    // Conflicts: merge names the files, rebase does not; dev, HEAD, the index and the files are as they were (Swift 103).
    [Theory]
    [InlineData(GitOperations.PullMode.FastForward)]
    [InlineData(GitOperations.PullMode.Rebase)]
    public async Task Conflicts(GitOperations.PullMode mode)
    {
        using var fx = await Setup.CreateAsync();
        var before = await fx.CheckoutAsync();
        var mine = await fx.CommitAsync("tracked.txt", "local\n", fx.Local, "local edit");
        await fx.CommitAsync("tracked.txt", "remote\n", fx.Up, "remote edit");

        Assert.Equal(
            GitOperationError.PullWouldConflict("dev", mode == GitOperations.PullMode.Rebase ? [] : ["tracked.txt"]),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.PullBranchAsync("dev", "origin", "dev", mode, Token)));
        Assert.Equal(mine, await fx.RevAsync("dev"));
        Assert.Equal(before, await fx.CheckoutAsync());
    }

    // Diverged, rebase: dev's own commit replayed onto the fetched one, HEAD and files unchanged (Swift 121).
    [Fact]
    public async Task RebaseInMemory()
    {
        using var fx = await Setup.CreateAsync();
        var before = await fx.CheckoutAsync();
        await fx.CommitAsync("a.txt", "a\n", fx.Local, "local a");
        var remote = await fx.CommitAsync("b.txt", "b\n", fx.Up, "remote b");

        await fx.Ops.PullBranchAsync("dev", "origin", "dev", GitOperations.PullMode.Rebase, Token);
        Assert.Equal(remote, await fx.RevAsync("dev^"));
        Assert.Equal("local a", await fx.GitAsync(fx.Local, "log", "-1", "--format=%s", "dev"));
        Assert.Equal(before, await fx.CheckoutAsync());
    }

    // Rebase from the fork point: a commit the upstream dropped by a force push does not come back (Swift 135).
    [Fact]
    public async Task RebaseFromForkPoint()
    {
        using var fx = await Setup.CreateAsync();
        await fx.CommitAsync("r1.txt", "r1\n", fx.Up, "remote r1");
        await fx.GitAsync(fx.Local, "fetch", "-q", "origin");
        await fx.GitAsync(fx.Local, "branch", "-f", "dev", "origin/dev");
        await fx.CommitAsync("a.txt", "a\n", fx.Local, "local a");
        // The upstream drops r1 and gets r2 instead.
        await fx.GitAsync(fx.Up, "branch", "-f", "dev", "dev~1");
        var remote = await fx.CommitAsync("r2.txt", "r2\n", fx.Up, "remote r2");

        await fx.Ops.PullBranchAsync("dev", "origin", "dev", GitOperations.PullMode.Rebase, Token);
        Assert.Equal(remote, await fx.RevAsync("dev^"));
        Assert.Equal("local a\nremote r2\ninitial", await fx.GitAsync(fx.Local, "log", "--format=%s", "dev"));
    }

    // A git too old for merge-tree or replay (2.37.1, injected): a diverged merge or rebase needs a checkout; dev
    // unchanged (Swift 152).
    [Theory]
    [InlineData(GitOperations.PullMode.FastForward)]
    [InlineData(GitOperations.PullMode.Rebase)]
    public async Task OldGitNeedsCheckout(GitOperations.PullMode mode)
    {
        using var fx = await Setup.CreateAsync();
        var ops = fx.OpsWith(new GitVersion(2, 37, 1));
        var mine = await fx.CommitAsync("a.txt", "a\n", fx.Local, "local a");
        await fx.CommitAsync("b.txt", "b\n", fx.Up, "remote b");

        var error = await Assert.ThrowsAsync<GitOperationError>(() =>
            ops.PullBranchAsync("dev", "origin", "dev", mode, Token));
        Assert.Equal(GitOperationErrorKind.PullNeedsCheckout, error.Kind);
        Assert.Equal("dev", error.Value);
        Assert.Contains("2.37.1", error.Reason, StringComparison.Ordinal);
        Assert.Equal(mine, await fx.RevAsync("dev"));
    }

    // A rebase where commits are signed, or of merge commits, needs a checkout; dev unchanged (Swift 177).
    [Fact]
    public async Task RebaseNeedsCheckout()
    {
        using var fx = await Setup.CreateAsync();
        await fx.CommitAsync("b.txt", "b\n", fx.Up, "remote b");
        // A merge commit on dev.
        await fx.GitAsync(fx.Local, "checkout", "-q", "-b", "side", "dev");
        await fx.GitAsync(fx.Local, "commit", "-q", "--allow-empty", "-m", "side");
        await fx.GitAsync(fx.Local, "checkout", "-q", "dev");
        await fx.GitAsync(fx.Local, "commit", "-q", "--allow-empty", "-m", "dev");
        await fx.GitAsync(fx.Local, "merge", "-q", "--no-ff", "--no-edit", "side");
        await fx.GitAsync(fx.Local, "checkout", "-q", "main");
        var mine = await fx.RevAsync("dev");

        var merges = await Assert.ThrowsAsync<GitOperationError>(() =>
            fx.Ops.PullBranchAsync("dev", "origin", "dev", GitOperations.PullMode.Rebase, Token));
        Assert.Equal((GitOperationErrorKind.PullNeedsCheckout, "dev"), (merges.Kind, merges.Value));
        await fx.GitAsync(fx.Local, "config", "commit.gpgSign", "true");
        var signed = await Assert.ThrowsAsync<GitOperationError>(() =>
            fx.Ops.PullBranchAsync("dev", "origin", "dev", GitOperations.PullMode.Rebase, Token));
        Assert.Equal((GitOperationErrorKind.PullNeedsCheckout, "dev"), (signed.Kind, signed.Value));
        Assert.Equal(mine, await fx.RevAsync("dev"));
    }

    // A branch checked out in a worktree is refused before the fetch (Swift 204).
    [Fact]
    public async Task CheckedOutInWorktree()
    {
        using var fx = await Setup.CreateAsync();
        var mine = await fx.RevAsync("dev");
        var other = Path.Combine(fx.Sandbox.Root, "other");
        await fx.GitAsync(fx.Local, "worktree", "add", "-q", Fixtures.ShellPath(other), "dev");
        await fx.CommitAsync("b.txt", "b\n", fx.Up, "remote b");

        var error = await Assert.ThrowsAsync<GitError>(() =>
            fx.Ops.PullBranchAsync("dev", "origin", "dev", GitOperations.PullMode.FastForward, Token));
        Assert.Equal(GitErrorKind.Other, error.Kind);
        Assert.Contains("checked out in", error.StderrTail, StringComparison.Ordinal);
        Assert.Equal(mine, await fx.RevAsync("dev"));
        Assert.Equal(mine, await fx.RevAsync("origin/dev"));
    }
}
