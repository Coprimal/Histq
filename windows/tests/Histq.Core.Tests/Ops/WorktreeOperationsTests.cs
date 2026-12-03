// Key feature and security tests for the worktree operations, on private fixture copies of `graph` (its linked worktree
// `graph-wt` is on `wt` with an unstaged CHANGELOG.md edit): a worktree added from a branch checks that branch out (a
// short name, never detached), from a commit it is detached, an option-looking folder name stays a folder; remove
// refuses the main worktree, the caller's own and a dirty one unless forced; prune drops a worktree whose folder is
// gone. A journaled merge run in a linked worktree records into that worktree's journal and undoes there, without
// touching the main worktree. Path rules: the Windows ones (UNC and device paths, an alternate data stream's colon,
// reserved names) checked as strings on every OS. Security (junctions): Git for Windows takes a junction for a plain
// folder, so `git worktree remove` would delete the files it points at; a remove (forced too) of a worktree holding a
// folder link (directly or deeper) or whose folder is one is refused with PathInsideLink and the outside files stay,
// and an add below a link is refused. A junction on Windows, a folder symlink elsewhere (the guard refuses both); on
// Windows a true folder symlink inside the worktree is refused too (the remove is strict, unlike a forced write).
// Ported from WorktreeOperationsTests.swift at 888c259 (35, 68, 94, 126).
namespace Histq.Core.Tests;

public sealed class WorktreeOperationsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A fixture copy and the operations on its <c>graph</c> repo (no journal).</summary>
    private sealed class Repo : IDisposable
    {
        private Repo(FixtureCopy copy)
        {
            Copy = copy;
            Folder = copy.Repo("graph");
            Ops = OpsIn(Folder);
        }

        public FixtureCopy Copy { get; }

        public string Folder { get; }

        public GitOperations Ops { get; }

        public static async Task<Repo> CreateAsync() => new(await Fixtures.CopyAsync());

        public GitOperations OpsIn(string cwd, UndoJournal? journal = null) =>
            new(Copy.Runner, cwd, GitInvocation.Environment(null, Copy.Base, GitInvocation.Access.Write), journal);

        public Task<string> GitAsync(params string[] args) => Copy.GitAsync(args, Folder, ct: Token);

        public string InRoot(string name) => Path.Combine(Copy.Root, name);

        public async Task<WorktreeList> WorktreesAsync()
        {
            var env = await GitInvocation.ReadEnvironmentAsync(null, Copy.Base, Copy.Runner, Folder, ct: Token);
            return await StashWorktreeReader.WorktreesAsync(Copy.Runner, Folder, env, Token);
        }

        /// <summary>The listed worktree at <paramref name="path"/> (the fixture root has its links resolved).</summary>
        public async Task<Worktree?> ListedAsync(string path) =>
            (await WorktreesAsync()).FirstOrDefault(
                entry => string.Equals(entry.Path, path, PathFlavor.Host.KeyComparison));

        public void Dispose() => Copy.Dispose();
    }

    // Swift 35.
    [Fact]
    public async Task AddWorktreesFromABranchACommitAndANewBranch()
    {
        using var fx = await Repo.CreateAsync();

        var fromBranch = fx.InRoot("-wt series");
        await fx.Ops.AddWorktreeAsync(fromBranch, new GitOperations.WorktreeSource.Branch("series"), ct: Token);
        var series = Assert.IsType<Worktree>(await fx.ListedAsync(fromBranch));
        Assert.Equal("refs/heads/series", series.Branch);
        Assert.False(series.IsDetached);

        var commit = await fx.GitAsync("rev-parse", "develop");
        var detached = fx.InRoot("wt-detached");
        await fx.Ops.AddWorktreeAsync(detached, new GitOperations.WorktreeSource.Commit(commit), ct: Token);
        var entry = Assert.IsType<Worktree>(await fx.ListedAsync(detached));
        Assert.True(entry.IsDetached);
        Assert.Equal(commit, entry.Head);

        var newBranch = fx.InRoot("wt-new");
        await fx.Ops.AddWorktreeAsync(newBranch, new GitOperations.WorktreeSource.Commit(commit), "topic", Token);
        Assert.Equal("refs/heads/topic", (await fx.ListedAsync(newBranch))?.Branch);

        // A branch checked out elsewhere, a name that is not a local branch, and a folder that exists are refused.
        await Assert.ThrowsAnyAsync<Exception>(
            () => fx.Ops.AddWorktreeAsync(fx.InRoot("again"), new GitOperations.WorktreeSource.Branch("wt"), ct: Token));
        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.InvalidBranchName, "origin/main"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.AddWorktreeAsync(
                fx.InRoot("remote"), new GitOperations.WorktreeSource.Branch("origin/main"), ct: Token)));
        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.InvalidWorktreePath, detached),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.AddWorktreeAsync(
                detached, new GitOperations.WorktreeSource.Branch("feature"), ct: Token)));
        Assert.Equal(5, (await fx.WorktreesAsync()).Count);
    }

    // Swift 68.
    [Fact]
    public void AddArgumentsEndOptionsAndRefuseInjectedValues()
    {
        var parent = Fixtures.MakeTempDirectory("HistqWorktreeArgs");
        try
        {
            var path = Path.Combine(parent, $"histq-wt-args-{Guid.NewGuid():N}");
            var develop = new GitOperations.WorktreeSource.Branch("develop");
            var commit = new GitOperations.WorktreeSource.Commit("abc1234");
            Assert.Equal(
                ["worktree", "add", "--end-of-options", path, "develop"],
                GitOperations.AddWorktreeArguments(path, develop, null));
            Assert.Equal(
                ["worktree", "add", "--detach", "--end-of-options", path, "abc1234"],
                GitOperations.AddWorktreeArguments(path, commit, null));
            Assert.Equal(
                ["worktree", "add", "-b", "x", "--end-of-options", path, "abc1234"],
                GitOperations.AddWorktreeArguments(path, commit, "x"));
            Assert.Equal(
                ["worktree", "remove", "--force", "--end-of-options", path],
                GitOperations.RemoveWorktreeArguments(path, force: true));
            Assert.Equal(
                ["worktree", "remove", "--end-of-options", path], GitOperations.RemoveWorktreeArguments(path, force: false));

            Assert.Equal(
                new GitOperationError(GitOperationErrorKind.InvalidBranchName, "--force"),
                Assert.Throws<GitOperationError>(() => GitOperations.AddWorktreeArguments(path, commit, "--force")));
            Assert.Equal(
                new GitOperationError(GitOperationErrorKind.InvalidBranchName, "-b"),
                Assert.Throws<GitOperationError>(() => GitOperations.AddWorktreeArguments(
                    path, new GitOperations.WorktreeSource.Branch("-b"), null)));
            Assert.Equal(
                new GitOperationError(GitOperationErrorKind.InvalidObjectID, "HEAD~1"),
                Assert.Throws<GitOperationError>(() => GitOperations.AddWorktreeArguments(
                    path, new GitOperations.WorktreeSource.Commit("HEAD~1"), null)));
            var separator = Path.DirectorySeparatorChar;
            string[] bad =
            [
                "relative/wt", $"{parent}{separator}a{separator}..{separator}wt", $"{parent}{separator}wt\nx",
                Path.Combine(parent, $"missing-{Guid.NewGuid():N}", "wt"), Path.GetPathRoot(parent)!,
                path + separator, parent,
            ];
            foreach (var invalid in bad)
            {
                Assert.Equal(
                    new GitOperationError(GitOperationErrorKind.InvalidWorktreePath, invalid),
                    Assert.Throws<GitOperationError>(() => GitOperations.AddWorktreeArguments(invalid, develop, null)));
            }
        }
        finally
        {
            Fixtures.RemoveTempDirectory(parent);
        }
    }

    // The string rules of a new worktree's path, by each OS's rules on every OS: Windows takes a drive path only (no
    // UNC, device or drive-relative path), no colon beyond the drive (an alternate data stream), no reserved device name.
    [Theory]
    [InlineData(PathFlavor.Windows, @"C:\work\wt", true)]
    [InlineData(PathFlavor.Windows, "C:/work/-wt series", true)]
    [InlineData(PathFlavor.Windows, @"d:\wt", true)]
    [InlineData(PathFlavor.Windows, @"\\server\share\wt", false)]
    [InlineData(PathFlavor.Windows, "//server/share/wt", false)]
    [InlineData(PathFlavor.Windows, @"\\?\C:\work\wt", false)]
    [InlineData(PathFlavor.Windows, @"\\.\pipe\wt", false)]
    [InlineData(PathFlavor.Windows, @"\??\C:\work\wt", false)]
    [InlineData(PathFlavor.Windows, @"C:\work\wt:stream", false)]
    [InlineData(PathFlavor.Windows, @"C:\work\wt::$DATA", false)]
    [InlineData(PathFlavor.Windows, @"C:\work\CON", false)]
    [InlineData(PathFlavor.Windows, @"C:\work\nul.txt", false)]
    [InlineData(PathFlavor.Windows, @"C:\LPT1\wt", false)]
    [InlineData(PathFlavor.Windows, @"C:\work\wt.", false)]
    [InlineData(PathFlavor.Windows, @"C:\work\wt ", false)]
    [InlineData(PathFlavor.Windows, @"C:\work\w?t", false)]
    [InlineData(PathFlavor.Windows, "C:wt", false)]
    [InlineData(PathFlavor.Windows, @"\work\wt", false)]
    [InlineData(PathFlavor.Windows, "/work/wt", false)]
    [InlineData(PathFlavor.Windows, @"C:\", false)]
    [InlineData(PathFlavor.Windows, @"C:\work\", false)]
    [InlineData(PathFlavor.Windows, @"C:\work\\wt", false)]
    [InlineData(PathFlavor.Windows, @"C:\work\..\wt", false)]
    [InlineData(PathFlavor.Windows, "C:/work/./wt", false)]
    [InlineData(PathFlavor.Windows, "C:\\work\\w\u0001t", false)]
    [InlineData(PathFlavor.Windows, "C:\\work\\w\u202Et", false)]
    [InlineData(PathFlavor.Posix, "/work/wt", true)]
    [InlineData(PathFlavor.Posix, "/work/w:t", true)]
    [InlineData(PathFlavor.Posix, "/", false)]
    [InlineData(PathFlavor.Posix, "/work/", false)]
    [InlineData(PathFlavor.Posix, "work/wt", false)]
    [InlineData(PathFlavor.Posix, "/work//wt", false)]
    [InlineData(PathFlavor.Posix, "/work/../wt", false)]
    [InlineData(PathFlavor.Posix, "/work/wt\nx", false)]
    [InlineData(PathFlavor.Posix, "", false)]
    public void WorktreePathRules(PathFlavor flavor, string path, bool valid) =>
        Assert.Equal(valid, GitOperations.IsWorktreePathText(path, flavor));

    // Swift 94.
    [Fact]
    public async Task RemoveRefusesTheMainTheCurrentAndADirtyOneAndPruneDropsAGoneOne()
    {
        using var fx = await Repo.CreateAsync();
        var worktrees = await fx.WorktreesAsync();
        var main = Assert.Single(worktrees, entry => entry.IsMain);
        var linked = Assert.Single(worktrees, entry => !entry.IsMain);

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.MainWorktree, main.Path),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RemoveWorktreeAsync(main.Path, ct: Token)));
        var inLinked = fx.OpsIn(fx.InRoot("graph-wt"));
        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.CurrentWorktree, linked.Path),
            await Assert.ThrowsAsync<GitOperationError>(() => inLinked.RemoveWorktreeAsync(linked.Path, ct: Token)));
        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.NotAWorktree, fx.Copy.Folder),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RemoveWorktreeAsync(fx.Copy.Folder, ct: Token)));

        // graph-wt has an unstaged edit: git refuses without force, and the folder stays.
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.RemoveWorktreeAsync(linked.Path, ct: Token));
        Assert.True(Directory.Exists(linked.Path));
        await fx.Ops.RemoveWorktreeAsync(linked.Path, force: true, Token);
        Assert.False(Directory.Exists(linked.Path));
        Assert.Single(await fx.WorktreesAsync());

        var gone = fx.InRoot("wt-gone");
        await fx.Ops.AddWorktreeAsync(gone, new GitOperations.WorktreeSource.Branch("feature"), ct: Token);
        Fixtures.RemoveTempDirectory(gone);
        Assert.True((await fx.WorktreesAsync())[^1].IsPrunable);
        await fx.Ops.PruneWorktreesAsync(Token);
        Assert.Single(await fx.WorktreesAsync());
    }

    // Swift 126.
    [Fact]
    public async Task AJournaledMergeInALinkedWorktreeRecordsAndUndoesThere()
    {
        using var fx = await Repo.CreateAsync();
        var linked = fx.InRoot("graph-wt");
        var changelog = await File.ReadAllBytesAsync(Path.Combine(linked, "CHANGELOG.md"), Token);
        var status = await fx.GitAsync("status", "--porcelain");

        // wt-next: a child of wt with the same tree, so graph-wt's unstaged CHANGELOG.md edit never overlaps.
        var wt = await fx.GitAsync("rev-parse", "wt");
        var next = await fx.GitAsync("commit-tree", "-p", "wt", "-m", "next", "wt^{tree}");
        await fx.GitAsync("update-ref", "refs/heads/wt-next", next);

        var journal = new UndoJournal(Path.Combine(fx.Copy.Folder, "state", "undo", "graph-wt.json"));
        var ops = fx.OpsIn(linked, journal);
        await ops.MergeAsync("refs/heads/wt-next", GitOperations.MergeMode.FastForwardOnly, Token);

        Assert.Equal(next, await fx.GitAsync("rev-parse", "wt"));
        Assert.Equal("main", await fx.GitAsync("rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain"));
        var undo = Assert.Single(journal.Load().Undo);
        Assert.Equal(UndoJournal.Kind.Merge, undo.Kind);

        Assert.Equal(UndoJournal.Kind.Merge, (await ops.UndoAsync(Token)).Kind);
        Assert.Equal(wt, await fx.GitAsync("rev-parse", "wt"));
        Assert.Equal(changelog, await File.ReadAllBytesAsync(Path.Combine(linked, "CHANGELOG.md"), Token));
        Assert.Equal("main", await fx.GitAsync("rev-parse", "--abbrev-ref", "HEAD"));
    }

    // Security: a folder link inside a linked worktree (right inside it, or two folders down) to a folder outside the
    // repo. Git for Windows takes the junction for a plain folder, so `worktree remove --force` would delete the
    // outside files: the remove is refused with PathInsideLink naming the link, forced or not, before git runs; the
    // outside file, the link and the worktree stay. Once the link is gone the forced remove runs.
    [Theory]
    [InlineData("junc")]
    [InlineData("src/deep/junc")]
    public async Task RemoveRefusesAWorktreeHoldingAFolderLink(string relative)
    {
        using var fx = await Repo.CreateAsync();
        var linked = Assert.Single(await fx.WorktreesAsync(), entry => !entry.IsMain);
        var link = Path.Combine(linked.Path, Path.Combine(relative.Split('/')));
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var keep = MakeLinkOutside(fx, link);
        var refused = new GitOperationError(GitOperationErrorKind.PathInsideLink, link);

        Assert.Equal(
            refused,
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RemoveWorktreeAsync(linked.Path, force: true, Token)));
        Assert.Equal(
            refused, await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RemoveWorktreeAsync(linked.Path, ct: Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(keep, Token));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
        Assert.Equal(2, (await fx.WorktreesAsync()).Count);

        Directory.Delete(link);
        await fx.Ops.RemoveWorktreeAsync(linked.Path, force: true, Token);
        Assert.False(Directory.Exists(linked.Path));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(keep, Token));
    }

    // Security (Windows, true symlink): the remove stays strict, unlike a forced write (RepoPath.FirstLinkIn without
    // allowTrueSymlinks): a true folder symlink (IO_REPARSE_TAG_SYMLINK) inside a linked worktree to a folder outside
    // the repo is refused with PathInsideLink naming the link, forced or not, before git runs; the outside file, the
    // link and the worktree stay. A junction at the same place is classified as no true symlink and found by the walk
    // either way. Skipped off Windows (only Windows tells a true symlink from a junction) and where Windows refuses a
    // symlink.
    [Fact]
    public async Task RemoveRefusesAWorktreeHoldingATrueSymlink()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows tells a true symlink from a junction.");
        using var fx = await Repo.CreateAsync();
        var linked = Assert.Single(await fx.WorktreesAsync(), entry => !entry.IsMain);
        var outside = Path.Combine(fx.Copy.Folder, "outside-true-symlink");
        Directory.CreateDirectory(outside);
        var keep = Path.Combine(outside, "keep.txt");
        File.WriteAllText(keep, "OUTSIDE\n");
        var link = Path.Combine(linked.Path, "sym");
        Fixtures.MakeFolderLink(link, outside);
        Assert.False(RepoPath.IsWindowsSymlink(link));
        Assert.Equal(link, RepoPath.FirstLinkIn(linked.Path, allowTrueSymlinks: true));
        Directory.Delete(link);
        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"Windows refused a folder symlink (no Developer Mode or admin): {error.Message}");
        }

        Assert.True(RepoPath.IsWindowsSymlink(link));
        Assert.Null(RepoPath.FirstLinkIn(linked.Path, allowTrueSymlinks: true));
        Assert.Equal(link, RepoPath.FirstLinkIn(linked.Path));
        var refused = new GitOperationError(GitOperationErrorKind.PathInsideLink, link);

        Assert.Equal(
            refused,
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RemoveWorktreeAsync(linked.Path, force: true, Token)));
        Assert.Equal(
            refused, await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RemoveWorktreeAsync(linked.Path, ct: Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(keep, Token));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
        Assert.Equal(2, (await fx.WorktreesAsync()).Count);
    }

    // Security: a worktree whose folder was swapped for a link to another folder (git lists it by the link's path) is
    // refused with PathInsideLink naming the folder, forced too; the folder it points at keeps its files.
    [Fact]
    public async Task RemoveRefusesAWorktreeFolderThatIsALink()
    {
        using var fx = await Repo.CreateAsync();
        var folder = fx.InRoot("wt-swap");
        await fx.Ops.AddWorktreeAsync(folder, new GitOperations.WorktreeSource.Branch("feature"), ct: Token);
        var real = fx.InRoot("wt-swap-real");
        Directory.Move(folder, real);
        Fixtures.MakeFolderLink(folder, real);
        Assert.NotNull(await fx.ListedAsync(folder));

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, folder),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RemoveWorktreeAsync(folder, force: true, Token)));
        Assert.True(File.Exists(Path.Combine(real, "README.md")));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(folder));
    }

    // Security: a new worktree below a folder link (its parent, or a folder above it) is refused with PathInsideLink
    // before git runs; nothing is written in the folder the link points at.
    [Theory]
    [InlineData("wt")]
    [InlineData("deeper/wt")]
    public async Task AddRefusesAPathBelowALink(string relative)
    {
        using var fx = await Repo.CreateAsync();
        var link = fx.InRoot("linked-parent");
        var keep = MakeLinkOutside(fx, link);
        var outside = Path.GetDirectoryName(keep)!;
        if (relative.Contains('/', StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.Combine(outside, "deeper"));
        }

        var before = Directory.GetFileSystemEntries(outside, "*", SearchOption.AllDirectories);
        var path = Path.Combine(link, Path.Combine(relative.Split('/')));
        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, path),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.AddWorktreeAsync(
                path, new GitOperations.WorktreeSource.Branch("feature"), ct: Token)));
        Assert.Equal(before, Directory.GetFileSystemEntries(outside, "*", SearchOption.AllDirectories));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(keep, Token));
        Assert.Single(await fx.WorktreesAsync(), entry => !entry.IsMain);
    }

    // The walk RepoPath.FirstLinkIn: a missing folder and a tree of real folders (a hidden one too) have no link; a folder
    // link anywhere below is found, the folder itself when it is a link or a file; a file link is fine.
    [Fact]
    public void FirstLinkInWalksEveryFolderBelow()
    {
        var root = Fixtures.MakeTempDirectory("HistqFirstLinkIn");
        try
        {
            var tree = Path.Combine(root, "tree");
            var hidden = Path.Combine(tree, ".hidden");
            Directory.CreateDirectory(Path.Combine(hidden, "deep"));
            Directory.CreateDirectory(Path.Combine(tree, "a", "b"));
            File.WriteAllText(Path.Combine(tree, "a", "b", "file.txt"), "x");
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(hidden, FileAttributes.Directory | FileAttributes.Hidden | FileAttributes.System);
            }

            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            Assert.Null(RepoPath.FirstLinkIn(Path.Combine(root, "missing")));
            Assert.Null(RepoPath.FirstLinkIn(tree));
            Assert.Equal(Path.Combine(tree, "a", "b", "file.txt"), RepoPath.FirstLinkIn(Path.Combine(tree, "a", "b", "file.txt")));

            if (TryFileLink(Path.Combine(tree, "a", "file-link"), Path.Combine(tree, "a", "b", "file.txt")))
            {
                Assert.Null(RepoPath.FirstLinkIn(tree));
            }

            var link = Path.Combine(hidden, "deep", "junc");
            Fixtures.MakeFolderLink(link, outside);
            Assert.Equal(link, RepoPath.FirstLinkIn(tree));
            Assert.Equal(link, RepoPath.FirstLinkIn(link));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    /// <summary>Makes the folder link <paramref name="link"/> to a new folder outside the repo holding <c>keep.txt</c>
    /// ("OUTSIDE\n"), and returns that file's full path.</summary>
    private static string MakeLinkOutside(Repo fx, string link)
    {
        var outside = Path.Combine(fx.Copy.Folder, $"outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        var keep = Path.Combine(outside, "keep.txt");
        File.WriteAllText(keep, "OUTSIDE\n");
        Fixtures.MakeFolderLink(link, outside);
        return keep;
    }

    /// <summary>A file symlink; false when Windows refuses it (no Developer Mode or admin).</summary>
    private static bool TryFileLink(string link, string target)
    {
        try
        {
            File.CreateSymbolicLink(link, target);
            return true;
        }
        catch (Exception error) when (OperatingSystem.IsWindows() && error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
