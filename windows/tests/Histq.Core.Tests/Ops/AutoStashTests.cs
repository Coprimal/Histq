// Safety tests for auto-stash, each on a private copy of the `graph` fixture (which already holds two stashes): a Stash &
// Checkout whose re-apply conflicts keeps the stash, names it and stays undoable; one on a clean tree never pops an older
// stash; a failed one (refused before the stash push, or failing in git after it) puts the dirty tree back and leaves
// the stashes as they were; a pull whose re-apply conflicts names the kept stash, and one that stops on a conflict
// reports that git holds the changes (abort puts them back, a continue or commit whose re-apply conflicts and a hard
// reset name the kept stash); the plain-apply fallback and an untracked-file collision keep the stash. Stash & Rebase
// goes through with the staged, unstaged and untracked changes back, or changes nothing when a commit does not replay
// cleanly, when the changes do not apply to the rebased branch, or when the branch tracks an untracked file. Security: a
// Stash & Checkout with an untracked junction is refused before `stash push -u` (Windows only), Stash & Rebase (no
// `-u`) is not refused by an unrelated untracked junction (Windows only), and is refused when a changed tracked file
// lies below a folder swapped for a link, as is a pull with git's auto-stash.
// Ported from AutoStashTests.swift at 52c12c9 (a, b, c, e, f, g, h, i, j) and at 888c259 (the pull cases (d): 134,
// 151, 179, 212).
namespace Histq.Core.Tests;

public sealed class AutoStashTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A fixture copy and journaled operations on its <c>graph</c> repo; the journal file lives outside the
    /// repo.</summary>
    private sealed class Repo : IDisposable
    {
        private Repo(FixtureCopy copy)
        {
            Copy = copy;
            Folder = copy.Repo("graph");
            Journal = new UndoJournal(Path.Combine(copy.Folder, "state", "undo", "graph.json"));
            Ops = new GitOperations(
                copy.Runner, Folder, GitInvocation.Environment(null, copy.Base, GitInvocation.Access.Write), Journal);
        }

        public FixtureCopy Copy { get; }

        public string Folder { get; }

        public UndoJournal Journal { get; }

        public GitOperations Ops { get; }

        public static async Task<Repo> CreateAsync() => new(await Fixtures.CopyAsync());

        public Task<string> GitAsync(params string[] args) => Copy.GitAsync(args, Folder, ct: Token);

        public string PathOf(string relative) => Path.Combine(Folder, relative);

        /// <summary>Drops the fixture's WIP (the stashes stay).</summary>
        public async Task CleanAsync()
        {
            await GitAsync("reset", "-q", "--hard");
            await GitAsync("clean", "-fdq");
        }

        public Task WriteAsync(string path, string text) => File.WriteAllTextAsync(PathOf(path), text, Token);

        public Task<string> ReadAsync(string path) => File.ReadAllTextAsync(PathOf(path), Token);

        public async Task<string[]> StashesAsync() =>
            (await GitAsync("stash", "list", "--format=%H")).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        public Task<string> UnmergedAsync() => GitAsync("ls-files", "--unmerged");

        /// <summary>HEAD, its branch, the status and both diffs (as in <c>UndoJournalTests</c>).</summary>
        public async Task<string[]> StateAsync() =>
        [
            await GitAsync("rev-parse", "HEAD"),
            await GitAsync("symbolic-ref", "-q", "HEAD"),
            await GitAsync("status", "--porcelain"),
            await GitAsync("diff", "--cached", "--no-ext-diff", "--binary"),
            await GitAsync("diff", "--no-ext-diff", "--binary"),
        ];

        /// <summary>Runs <paramref name="operation"/>, which must throw <see cref="GitErrorKind.AutostashKept"/>, and
        /// returns the kept stash's hash.</summary>
        public static async Task<string> KeptAsync(Func<Task> operation)
        {
            var error = await Assert.ThrowsAsync<GitError>(operation);
            Assert.Equal(GitErrorKind.AutostashKept, error.Kind);
            return Assert.IsType<string>(error.StashHash);
        }

        public void Dispose() => Copy.Dispose();
    }

    // (a) A Stash & Checkout whose re-apply conflicts keeps the stash, names it and records the checkout; once the
    // conflicted file is reset, undo goes back to main and the edit pops back from the kept stash.
    [Fact]
    public async Task CheckoutConflictKeepsStash()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        var older = await fx.StashesAsync();
        // develop adds another line at the end of CHANGELOG.md.
        await fx.WriteAsync("CHANGELOG.md", await fx.ReadAsync("CHANGELOG.md") + "- local edit\n");

        var hash = await Repo.KeptAsync(() => fx.Ops.CheckoutAsync("develop", GitOperations.AutostashMode.Stash, Token));
        Assert.Equal(hash, await fx.GitAsync("rev-parse", "refs/stash"));
        Assert.Equal(older.Prepend(hash), await fx.StashesAsync());
        Assert.Equal("refs/heads/develop", await fx.GitAsync("symbolic-ref", "HEAD"));
        Assert.NotEmpty(await fx.UnmergedAsync());
        Assert.Equal(UndoJournal.Kind.Checkout, fx.Journal.Load().NextUndo?.Kind);

        await fx.GitAsync("checkout", "HEAD", "--", "CHANGELOG.md");
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
        Assert.Equal(UndoJournal.Kind.Checkout, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal("refs/heads/main", await fx.GitAsync("symbolic-ref", "HEAD"));
        await fx.Ops.StashPopAsync(hash, Token);
        Assert.EndsWith("- local edit\n", await fx.ReadAsync("CHANGELOG.md"), StringComparison.Ordinal);
        Assert.Equal(older, await fx.StashesAsync());
    }

    // (a) A cancel that comes while a Stash & Checkout runs does not stop it, and does not hide which stash has the
    // changes when they do not come back cleanly.
    [Fact]
    public async Task CancelledCheckoutNamesTheKeptStash()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.WriteAsync("CHANGELOG.md", await fx.ReadAsync("CHANGELOG.md") + "- local edit\n");
        using var cancel = new CancellationTokenSource();
        // Cancelled by the first git of the checkout, so not while it still waits in the lane.
        var runner = new GitRunner(fx.Copy.Runner.Executable, _ => cancel.Cancel());
        var ops = new GitOperations(runner, fx.Folder, fx.Ops.Env, fx.Journal);

        var hash = await Repo.KeptAsync(
            () => ops.CheckoutAsync("develop", GitOperations.AutostashMode.Stash, cancel.Token));
        Assert.True(cancel.IsCancellationRequested);
        Assert.Equal(hash, await fx.GitAsync("rev-parse", "refs/stash"));
        Assert.Contains("- local edit", await fx.GitAsync("show", $"{hash}:CHANGELOG.md"), StringComparison.Ordinal);
        Assert.Equal("refs/heads/develop", await fx.GitAsync("symbolic-ref", "HEAD"));
        Assert.Equal(UndoJournal.Kind.Checkout, fx.Journal.Load().NextUndo?.Kind);
    }

    // (b) A Stash & Checkout on a clean tree never pops an older, unrelated stash.
    [Fact]
    public async Task CleanCheckoutLeavesOlderStash()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        var older = await fx.StashesAsync();

        await fx.Ops.CheckoutAsync("develop", GitOperations.AutostashMode.Stash, Token);
        Assert.Equal("refs/heads/develop", await fx.GitAsync("symbolic-ref", "HEAD"));
        Assert.Equal(older, await fx.StashesAsync());
        Assert.Empty(await fx.GitAsync("status", "--porcelain", "--untracked-files=all"));
        Assert.False(File.Exists(fx.PathOf("scratch.txt")));
    }

    // (c) A Stash & Checkout that fails on the fixture's dirty tree (staged, unstaged, renamed, binary and untracked
    // changes, an untracked `-rf`) throws and leaves the tree and the stashes as before: a missing branch (refused before
    // the stash push) and a branch checked out in another worktree (git fails after the push; the stash pops back).
    [Theory]
    [InlineData("does-not-exist")]
    [InlineData("wt")]
    public async Task FailedCheckoutRestoresTree(string branch)
    {
        using var fx = await Repo.CreateAsync();
        var before = await fx.StateAsync();
        string[] paths = ["README.md", "src/app.swift", "image.bin", "untracked.txt", "-rf"];
        var contents = paths.Select(path => File.ReadAllBytes(fx.PathOf(path))).ToList();
        var older = await fx.StashesAsync();

        var error = await Assert.ThrowsAsync<GitError>(() => fx.Ops.CheckoutAsync(branch, GitOperations.AutostashMode.Stash, Token));
        Assert.NotEqual(GitErrorKind.AutostashKept, error.Kind);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(contents, paths.Select(path => File.ReadAllBytes(fx.PathOf(path))));
        Assert.Equal(older, await fx.StashesAsync());
    }

    // Pull with git's own auto-stash (the fixture's feature is one commit behind origin/feature, which changes the line
    // `print("feature")` of src/feature.swift).

    // (d) A fast-forward pull whose re-apply conflicts names the stash git kept.
    [Fact]
    public async Task PullConflictKeepsStash()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "feature");
        var older = await fx.StashesAsync();
        await fx.WriteAsync("src/feature.swift", LocalFeature(await fx.ReadAsync("src/feature.swift")));

        var hash = await Repo.KeptAsync(() => fx.Ops.PullAsync(GitOperations.PullMode.FastForward, autostash: true, Token));
        Assert.Equal(older.Prepend(hash), await fx.StashesAsync());
        Assert.Equal(await fx.GitAsync("rev-parse", "origin/feature"), await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Contains("print(\"local\")", await fx.GitAsync("show", $"{hash}:src/feature.swift"), StringComparison.Ordinal);
    }

    // (d) A pull that stops on a conflict reports that git holds the changes, and abort puts them back.
    [Theory]
    [InlineData(GitOperations.PullMode.FastForward)]
    [InlineData(GitOperations.PullMode.Rebase)]
    public async Task StoppedPullHoldsAutostash(GitOperations.PullMode mode)
    {
        using var fx = await Repo.CreateAsync();
        await LocalFeatureCommitAsync(fx);
        var local = await fx.GitAsync("rev-parse", "HEAD");
        var older = await fx.StashesAsync();
        var readme = await fx.ReadAsync("README.md") + "local edit\n";
        await fx.WriteAsync("README.md", readme);

        Assert.Equal(GitOperations.PullOutcome.AutostashPending, await fx.Ops.PullAsync(mode, autostash: true, Token));
        Assert.Equal(older, await fx.StashesAsync());
        Assert.NotEqual(readme, await fx.ReadAsync("README.md"));
        Assert.NotEmpty(await fx.UnmergedAsync());

        await fx.Ops.AbortOperationAsync(Operation(mode), Token);
        Assert.Equal(readme, await fx.ReadAsync("README.md"));
        Assert.Equal(local, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(older, await fx.StashesAsync());
    }

    // (d) Finishing a stopped pull (continue, or a commit) whose held changes conflict on re-apply names the stash git
    // kept; the resolution also stages a README.md edit that conflicts with the held local one.
    [Theory]
    [InlineData(GitOperations.PullMode.FastForward, false)]
    [InlineData(GitOperations.PullMode.Rebase, false)]
    [InlineData(GitOperations.PullMode.FastForward, true)]
    public async Task FinishedPullKeepsStash(GitOperations.PullMode mode, bool commit)
    {
        using var fx = await Repo.CreateAsync();
        var feature = await LocalFeatureCommitAsync(fx);
        var older = await fx.StashesAsync();
        var readme = await fx.ReadAsync("README.md");
        await fx.WriteAsync("README.md", readme + "local edit\n");

        Assert.Equal(GitOperations.PullOutcome.AutostashPending, await fx.Ops.PullAsync(mode, autostash: true, Token));
        await fx.WriteAsync("src/feature.swift", feature);
        await fx.WriteAsync("README.md", readme + "other edit\n");
        await fx.GitAsync("add", "src/feature.swift", "README.md");

        var hash = await Repo.KeptAsync(() => commit
            ? fx.Ops.CommitAsync("Merge origin/feature", ct: Token)
            : fx.Ops.ContinueOperationAsync(Operation(mode), Token));
        Assert.Equal(older.Prepend(hash), await fx.StashesAsync());
        Assert.Contains("local edit", await fx.GitAsync("show", $"{hash}:README.md"), StringComparison.Ordinal);
        Assert.Contains("other edit", await fx.GitAsync("show", "HEAD:README.md"), StringComparison.Ordinal);
    }

    // (d) A hard reset that ends a stopped pull names the stash git saved its held changes in.
    [Fact]
    public async Task ResetStoppedPullKeepsStash()
    {
        using var fx = await Repo.CreateAsync();
        await LocalFeatureCommitAsync(fx);
        var older = await fx.StashesAsync();
        var readme = await fx.ReadAsync("README.md");
        await fx.WriteAsync("README.md", readme + "local edit\n");

        Assert.Equal(
            GitOperations.PullOutcome.AutostashPending,
            await fx.Ops.PullAsync(GitOperations.PullMode.FastForward, autostash: true, Token));
        var hash = await Repo.KeptAsync(() => fx.Ops.ResetAsync("HEAD", GitOperations.ResetMode.Hard, Token));
        Assert.Equal(older.Prepend(hash), await fx.StashesAsync());
        Assert.Contains("local edit", await fx.GitAsync("show", $"{hash}:README.md"), StringComparison.Ordinal);
        Assert.Equal(readme, await fx.ReadAsync("README.md"));
    }

    // (e) When `apply --index` refuses, the plain-apply fallback runs and the stash is still kept (only its ^2 holds the
    // staged-only line).
    [Fact]
    public async Task PlainApplyFallbackKeepsStash()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        var original = Enumerable.Range(1, 12).Select(n => $"{n}\n").ToArray();
        await fx.WriteAsync("lines.txt", string.Concat(original));
        await fx.GitAsync("add", "lines.txt");
        await fx.GitAsync("commit", "-q", "-m", "Add lines");
        await fx.GitAsync("switch", "-q", "-c", "other");
        var other = original.ToArray();
        other[0] = "one on other\n";
        await fx.WriteAsync("lines.txt", string.Concat(other));
        await fx.GitAsync("commit", "-q", "-am", "Change line 1");
        await fx.GitAsync("switch", "-q", "main");
        // Line 2 is staged only (the worktree has it as committed); line 11 is an unstaged edit.
        var staged = original.ToArray();
        staged[1] = "staged only\n";
        await fx.WriteAsync("lines.txt", string.Concat(staged));
        await fx.GitAsync("add", "lines.txt");
        var worktree = original.ToArray();
        worktree[10] = "eleven local\n";
        await fx.WriteAsync("lines.txt", string.Concat(worktree));
        var older = await fx.StashesAsync();

        var hash = await Repo.KeptAsync(() => fx.Ops.CheckoutAsync("other", GitOperations.AutostashMode.Stash, Token));
        Assert.Equal(older.Prepend(hash), await fx.StashesAsync());
        Assert.Empty(await fx.UnmergedAsync());
        // The plain apply put back the worktree edit, not the staged-only line.
        var expected = other.ToArray();
        expected[10] = "eleven local\n";
        Assert.Equal(string.Concat(expected), await fx.ReadAsync("lines.txt"));
        Assert.Empty(await fx.GitAsync("diff", "--cached"));
        Assert.Contains("staged only", await fx.GitAsync("show", $"{hash}^2:lines.txt"), StringComparison.Ordinal);
    }

    // (f) A re-apply that collides with an untracked file the branch tracks keeps the stash and that file.
    [Fact]
    public async Task UntrackedCollisionKeepsStash()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "-c", "other");
        await fx.WriteAsync("collide.txt", "theirs\n");
        await fx.GitAsync("add", "collide.txt");
        await fx.GitAsync("commit", "-q", "-m", "Track collide.txt");
        await fx.GitAsync("switch", "-q", "main");
        await fx.WriteAsync("collide.txt", "mine\n");
        var older = await fx.StashesAsync();

        var hash = await Repo.KeptAsync(() => fx.Ops.CheckoutAsync("other", GitOperations.AutostashMode.Stash, Token));
        Assert.Equal(older.Prepend(hash), await fx.StashesAsync());
        Assert.Empty(await fx.UnmergedAsync());
        Assert.Equal("theirs\n", await fx.ReadAsync("collide.txt"));
        Assert.Equal("mine", await fx.GitAsync("show", $"{hash}^3:collide.txt"));
    }

    // Rebase with stashed changes: it goes through, or nothing changes.

    // (g) A Stash & Rebase with staged, unstaged and untracked changes moves the branch and puts them all back (the
    // untracked file never left); undo, on the tree the rebase left, takes the branch back.
    [Fact]
    public async Task RebaseAutostashClean()
    {
        using var fx = await Repo.CreateAsync();
        await TopicBehindMainAsync(fx, ("CHANGELOG.md", "main changelog\n"));
        await fx.WriteAsync("README.md", "staged readme\n");
        await fx.GitAsync("add", "README.md");
        await fx.WriteAsync("src/app.swift", "unstaged app\n");
        await fx.WriteAsync("scratch-local.txt", "scratch\n");
        var staged = await fx.GitAsync("diff", "--cached", "--binary");
        var unstaged = await fx.GitAsync("diff", "--binary");
        var older = await fx.StashesAsync();
        var original = await fx.GitAsync("rev-parse", "HEAD");

        await fx.Ops.RebaseAsync("main", autostash: true, Token);
        Assert.Equal(await fx.GitAsync("rev-parse", "main"), await fx.GitAsync("rev-parse", "HEAD~1"));
        Assert.Equal("topic\n", await fx.ReadAsync("topic.txt"));
        Assert.Equal(staged, await fx.GitAsync("diff", "--cached", "--binary"));
        Assert.Equal(unstaged, await fx.GitAsync("diff", "--binary"));
        Assert.Equal("scratch\n", await fx.ReadAsync("scratch-local.txt"));
        Assert.Equal(older, await fx.StashesAsync());
        Assert.Equal(UndoJournal.Kind.Rebase, fx.Journal.Load().NextUndo?.Kind);

        await fx.GitAsync("reset", "-q", "--hard");
        Assert.Equal(UndoJournal.Kind.Rebase, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(original, await fx.GitAsync("rev-parse", "HEAD"));
    }

    // (h) A Stash & Rebase whose commit does not replay cleanly is aborted: branch, changes and stashes as before.
    [Fact]
    public async Task RebaseAutostashReplayConflict()
    {
        using var fx = await Repo.CreateAsync();
        await TopicBehindMainAsync(fx, ("topic.txt", "main\n"));
        await fx.WriteAsync("README.md", "staged readme\n");
        await fx.GitAsync("add", "README.md");
        await fx.WriteAsync("src/app.swift", "unstaged app\n");
        var before = await fx.StateAsync();
        var older = await fx.StashesAsync();

        Assert.Equal(
            GitOperationError.RebaseWouldConflict(["topic.txt"], localChanges: false),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RebaseAsync("main", autostash: true, Token)));
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(older, await fx.StashesAsync());
        Assert.Empty(await fx.UnmergedAsync());
        Assert.Null(fx.Journal.Load().NextUndo);
    }

    // (i) A Stash & Rebase whose local changes conflict with the rebased branch is reset: everything as before.
    [Fact]
    public async Task RebaseAutostashReapplyConflict()
    {
        using var fx = await Repo.CreateAsync();
        await TopicBehindMainAsync(fx, ("README.md", "main readme\n"));
        await fx.WriteAsync("README.md", "local readme\n");
        await fx.WriteAsync("src/app.swift", "staged app\n");
        await fx.GitAsync("add", "src/app.swift");
        var before = await fx.StateAsync();
        var older = await fx.StashesAsync();

        Assert.Equal(
            GitOperationError.RebaseWouldConflict(["README.md"], localChanges: true),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RebaseAsync("main", autostash: true, Token)));
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal("local readme\n", await fx.ReadAsync("README.md"));
        Assert.Equal(older, await fx.StashesAsync());
        Assert.Null(fx.Journal.Load().NextUndo);
    }

    // (j) A Stash & Rebase onto a branch that tracks one of the untracked files fails with everything as before.
    [Fact]
    public async Task RebaseAutostashUntrackedCollision()
    {
        using var fx = await Repo.CreateAsync();
        await TopicBehindMainAsync(fx, ("collide.txt", "theirs\n"));
        await fx.WriteAsync("collide.txt", "mine\n");
        await fx.WriteAsync("README.md", "local readme\n");
        var before = await fx.StateAsync();
        var older = await fx.StashesAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => fx.Ops.RebaseAsync("main", autostash: true, Token));
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal("mine\n", await fx.ReadAsync("collide.txt"));
        Assert.Equal(older, await fx.StashesAsync());
    }

    // A Stash & Rebase while an earlier rebase is stopped is refused, as while any other operation is: nothing is stashed
    // then, because that could end it.
    [Fact]
    public async Task RebaseAutostashDuringAStoppedRebaseIsRefused()
    {
        using var fx = await Repo.CreateAsync();
        await TopicBehindMainAsync(fx, ("topic.txt", "main\n"));
        var stopped = await Assert.ThrowsAsync<GitError>(() => fx.Ops.RebaseAsync("main", ct: Token));
        Assert.Equal(GitErrorKind.Conflict, stopped.Kind);
        await fx.WriteAsync("topic.txt", "resolved\n");
        await fx.GitAsync("add", "topic.txt");
        var status = await fx.GitAsync("status", "--porcelain");
        var older = await fx.StashesAsync();

        Assert.Equal(
            new GitOperationError(
                GitOperationErrorKind.Unsupported,
                "stashing your changes first while a rebase is in progress"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RebaseAsync("main", autostash: true, Token)));
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain"));
        Assert.Equal(older, await fx.StashesAsync());

        await fx.Ops.ContinueOperationAsync(RepoState.Operation.Rebase, Token);
        Assert.Equal("refs/heads/topic", await fx.GitAsync("symbolic-ref", "HEAD"));
        Assert.Equal("resolved", await fx.GitAsync("show", "HEAD:topic.txt"));
    }

    // Security.

    // A Stash & Checkout is refused before `stash push -u` when an untracked junction lists a file outside the worktree
    // (the push would stash it and remove it there); the file, the junction, the stashes, HEAD and the status stay.
    // Windows only: elsewhere git lists a folder symlink as one file and stashes the link itself.
    [Fact]
    public async Task StashCheckoutRefusesAnUntrackedJunction()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Git for Windows lists the files below a folder link.");
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.WriteAsync("README.md", "local readme\n");
        var keep = await LinkOutsideAsync(fx, "junc", "keep.txt");
        var stashes = await fx.StashesAsync();
        var status = await fx.GitAsync("status", "--porcelain");

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, "junc/keep.txt"),
            await Assert.ThrowsAsync<GitOperationError>(() =>
                fx.Ops.CheckoutAsync("develop", GitOperations.AutostashMode.Stash, Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(keep, Token));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(fx.PathOf("junc")));
        Assert.Equal(stashes, await fx.StashesAsync());
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain"));
        Assert.Equal("refs/heads/main", await fx.GitAsync("symbolic-ref", "HEAD"));
    }

    // Stash & Rebase stashes without `-u`, so an unrelated untracked junction (which Git for Windows lists file by file)
    // neither refuses it nor moves: the rebase goes through, the local change comes back, and the junction and the file
    // it points at stay. Windows only: elsewhere git never lists the files below a folder symlink.
    [Fact]
    public async Task StashRebaseLeavesAnUnrelatedUntrackedJunction()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Git for Windows lists the files below a folder link.");
        using var fx = await Repo.CreateAsync();
        await TopicBehindMainAsync(fx, ("CHANGELOG.md", "main changelog\n"));
        await fx.WriteAsync("README.md", "local readme\n");
        var keep = await LinkOutsideAsync(fx, "junc", "keep.txt");
        var older = await fx.StashesAsync();

        await fx.Ops.RebaseAsync("main", autostash: true, Token);
        Assert.Equal(await fx.GitAsync("rev-parse", "main"), await fx.GitAsync("rev-parse", "HEAD~1"));
        Assert.Equal("local readme\n", await fx.ReadAsync("README.md"));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(keep, Token));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(fx.PathOf("junc")));
        Assert.Equal(older, await fx.StashesAsync());
    }

    // A Stash & Rebase is refused before the stash push when a changed tracked file lies below a folder swapped for a
    // link (the push, the trial `apply --index` and the roll-back's `reset --hard` would write it through the link); the
    // outside file, HEAD and the stashes stay. A junction on Windows, a folder symlink elsewhere (where git sees the
    // tracked file as deleted and the guard refuses just the same).
    [Fact]
    public async Task StashRebaseRefusesAChangedFileBelowALink()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        // On main before topic forks, so no replayed commit and no `HEAD main` lists it: only the changed files do.
        Directory.CreateDirectory(fx.PathOf("d"));
        await fx.WriteAsync("d/x", "TRACKED\n");
        await fx.GitAsync("add", "--", "d/x");
        await fx.GitAsync("commit", "-q", "-m", "Add d/x", "--", "d/x");
        await TopicBehindMainAsync(fx, ("CHANGELOG.md", "main changelog\n"));
        var x = await LinkOutsideAsync(fx, "d", "x");
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var older = await fx.StashesAsync();

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, "d/x"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RebaseAsync("main", autostash: true, Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(x, Token));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(older, await fx.StashesAsync());
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(fx.PathOf("d")));
    }

    // A pull with git's auto-stash is refused before the merge or rebase when a changed tracked file lies below a folder
    // swapped for a link (git would stash it and put it back through the link); the fetched commit leaves `d` alone, so
    // only the changed-files listing names it. The outside file, HEAD, the stashes and the link stay. A junction on
    // Windows, a folder symlink elsewhere (where git sees the tracked file as deleted and the guard refuses just the
    // same).
    [Theory]
    [InlineData(GitOperations.PullMode.FastForward)]
    [InlineData(GitOperations.PullMode.Rebase)]
    public async Task AutostashPullRefusesAChangedFileBelowALink(GitOperations.PullMode mode)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        // feature and origin/feature both have d/x; origin/feature is one commit (other.txt) ahead.
        await fx.GitAsync("switch", "-q", "feature");
        await fx.GitAsync("reset", "-q", "--hard", "origin/feature");
        foreach (var path in new[] { "d/x", "other.txt" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fx.PathOf(path))!);
            await fx.WriteAsync(path, "TRACKED\n");
            await fx.GitAsync("add", "--", path);
            await fx.GitAsync("commit", "-q", "-m", $"Add {path}", "--", path);
            await fx.GitAsync("push", "-q", "origin", "feature");
        }

        await fx.GitAsync("reset", "-q", "--hard", "HEAD~1");
        var x = await LinkOutsideAsync(fx, "d", "x");
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var older = await fx.StashesAsync();

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, "d/x"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.PullAsync(mode, autostash: true, Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(x, Token));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(older, await fx.StashesAsync());
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(fx.PathOf("d")));
        Assert.False(File.Exists(fx.PathOf("other.txt")));
    }

    /// <summary><paramref name="feature"/> (src/feature.swift) with the line origin/feature changes edited.</summary>
    private static string LocalFeature(string feature) =>
        feature.Replace("print(\"feature\")", "print(\"local\")", StringComparison.Ordinal);

    /// <summary>From a clean tree: on feature, a local commit that conflicts with origin/feature's (so a pull stops on
    /// it); returns src/feature.swift as it was before.</summary>
    private static async Task<string> LocalFeatureCommitAsync(Repo fx)
    {
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "feature");
        var feature = await fx.ReadAsync("src/feature.swift");
        await fx.WriteAsync("src/feature.swift", LocalFeature(feature));
        await fx.GitAsync("commit", "-q", "-am", "Local feature change");
        return feature;
    }

    private static RepoState.Operation Operation(GitOperations.PullMode mode) =>
        mode == GitOperations.PullMode.Rebase ? RepoState.Operation.Rebase : RepoState.Operation.Merge;

    /// <summary>From a clean tree: <c>topic</c> (from main) adds topic.txt, then main gets <paramref name="main"/> (path,
    /// content) as one commit; ends on topic.</summary>
    private static async Task TopicBehindMainAsync(Repo fx, params (string Path, string Text)[] main)
    {
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "-c", "topic");
        await fx.WriteAsync("topic.txt", "topic\n");
        await fx.GitAsync("add", "topic.txt");
        await fx.GitAsync("commit", "-q", "-m", "Add topic.txt");
        await fx.GitAsync("switch", "-q", "main");
        foreach (var (path, text) in main)
        {
            await fx.WriteAsync(path, text);
        }

        await fx.GitAsync(["add", "--", .. main.Select(change => change.Path)]);
        await fx.GitAsync("commit", "-q", "-m", "Main change");
        await fx.GitAsync("switch", "-q", "topic");
    }

    /// <summary>Swaps the folder <paramref name="name"/> of the repo (if any) for a link to a new folder outside it
    /// holding <paramref name="file"/> ("OUTSIDE\n"), and returns that file's full path.</summary>
    private static async Task<string> LinkOutsideAsync(Repo fx, string name, string file)
    {
        if (Directory.Exists(fx.PathOf(name)))
        {
            Directory.Delete(fx.PathOf(name), recursive: true);
        }

        var outside = Path.Combine(fx.Copy.Folder, $"outside-{name}");
        Directory.CreateDirectory(outside);
        var full = Path.Combine(outside, file);
        await File.WriteAllTextAsync(full, "OUTSIDE\n", Token);
        Fixtures.MakeFolderLink(fx.PathOf(name), outside);
        return full;
    }
}
