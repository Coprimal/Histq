// Key feature tests for RepoWatcher on a linked worktree (its git dir differs from the common dir): the folders come
// from rev-parse run with the read environment; a change in the worktree, the git dir or the common dir's refs gives
// exactly one debounced refresh of the right scope; objects, git's lock files and Histq's own state folder are
// ignored. Security: a git dir or common dir on a network share or device path (the repo's `.git` or `commondir` file
// names it) is refused before any file system call. Regression: a write Histq brackets as its own change gives no
// watcher refresh (the caller's own refresh is the only one), while a later outside change still does; a Start that
// fails on a later root leaves no watcher running; a worktree folder that is gone (removed, or renamed) gives one gone
// callback, then nothing (at 76522de). Security and regression for the state keys: a UNC or device path is never
// probed, and case variants of one folder give one key on Windows. Ported from RepoWatcher.swift at 6fa6d40.
using System.Collections.Concurrent;

namespace Histq.Core.Tests;

/// <summary>The timing-sensitive file-watching tests run alone, after every parallel test (a heavy parallel load
/// delays macOS FSEvents enough to fail them, also before phase 6).</summary>
[CollectionDefinition(RepoWatcherTests.Collection, DisableParallelization = true)]
public sealed class FileWatchingCollection;

[Collection(Collection)]
public sealed class RepoWatcherTests
{
    /// <summary>The collection of tests that must not run beside these timing-sensitive ones (a heavy load delays the
    /// watcher's events).</summary>
    public const string Collection = "File watching";

    /// <summary>Long enough for the file system to deliver a change and the 250 ms debounce to pass, with margin.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WatchesWorktreeGitDirAndCommonDir()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        var linked = Path.Combine(sandbox.Root, "linked");
        await sandbox.GitAsync(["worktree", "add", "-q", "-b", "linked", linked], repo);
        var env = await GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, sandbox.Runner, linked, ct: Token);
        var directories = await RepoDirectories.ResolveAsync(sandbox.Runner, linked, env, Token);
        var commonDir = Path.Combine(repo, ".git");
        Assert.Equal(new RepoDirectories(linked, Path.Combine(commonDir, "worktrees", "linked"), commonDir), directories);

        var state = Path.Combine(linked, "state");
        Directory.CreateDirectory(state);
        var events = new ConcurrentQueue<(RefreshScope Scope, IReadOnlyList<string>? Paths)>();
        using var watcher = new RepoWatcher(state);
        watcher.Start(directories, (scope, paths) => events.Enqueue((scope, paths)));
        await Task.Delay(Settle, Token); // The watchers are running before the first write.
        events.Clear();

        // Ignored: an object, git's lock files, Histq's own files.
        Directory.CreateDirectory(Path.Combine(commonDir, "objects", "ab"));
        await File.WriteAllTextAsync(Path.Combine(commonDir, "objects", "ab", "cdef"), "x", Token);
        await File.WriteAllTextAsync(Path.Combine(commonDir, "refs", "heads", "main.lock"), "x", Token);
        await File.WriteAllTextAsync(Path.Combine(directories.GitDir, "index.lock"), "x", Token);
        await File.WriteAllTextAsync(Path.Combine(state, "refresh.log"), "x", Token);
        await Task.Delay(Settle, Token);
        Assert.Empty(events);

        // One worktree file written in a burst: one status refresh naming it.
        var file = Path.Combine(linked, "notes.txt");
        for (var i = 0; i < 3; i++)
        {
            await File.WriteAllTextAsync(file, $"draft {i}\n", Token);
            await Task.Delay(30, Token);
        }

        var change = await OneAsync(events);
        Assert.Equal(RefreshScope.Status, change.Scope);
        Assert.Equal(["notes.txt"], change.Paths);

        // The linked worktree's own git dir: its HEAD.
        var head = Path.Combine(directories.GitDir, "HEAD");
        await File.WriteAllTextAsync(head, await File.ReadAllTextAsync(head, Token), Token);
        Assert.Equal(RefreshScope.Refs, (await OneAsync(events)).Scope);

        // The common dir: a ref, then packed-refs.
        var main = Path.Combine(commonDir, "refs", "heads", "main");
        await File.WriteAllTextAsync(main, await File.ReadAllTextAsync(main, Token), Token);
        Assert.Equal(RefreshScope.Refs, (await OneAsync(events)).Scope);
        await File.WriteAllTextAsync(Path.Combine(commonDir, "packed-refs"), "# pack-refs with: peeled\n", Token);
        Assert.Equal(RefreshScope.Refs, (await OneAsync(events)).Scope);
    }

    // A UNC or device path in rev-parse's output, or a real path that leads to one, is refused; the share is never
    // touched.
    [Theory]
    [InlineData(@"\\server\share\main\.git\worktrees\w", @"C:/main/.git", null)]
    [InlineData("//server/share/main/.git/worktrees/w", @"C:/main/.git", null)]
    [InlineData(@"C:/main/.git/worktrees/w", @"\\?\C:\main\.git", null)]
    [InlineData(@"C:/main/.git/worktrees/w", @"\\.\pipe\x", null)]
    [InlineData(@"C:/main/.git/worktrees/w", @"C:/main/.git", @"\\server\share\main\.git")]
    public void RefusesNetworkGitDirs(string gitDir, string commonDir, string? linkedTo)
    {
        var probed = new List<string>();
        string? RealPath(string path)
        {
            probed.Add(path);
            return linkedTo is not null && path == StashWorktreeReader.NativePath(commonDir) ? linkedTo : path;
        }

        var output = $"C:/w\n{gitDir}\n{commonDir}\n";
        Assert.Throws<GitError>(() => RepoDirectories.Parse(output, 0, PathFlavor.Windows, RealPath));
        Assert.DoesNotContain(probed, path => PathFlavor.Windows.IsUncOrDevice(path));
        // The same layout on local paths resolves (made native on Windows).
        Assert.Equal(
            new RepoDirectories(
                StashWorktreeReader.NativePath("C:/w"), StashWorktreeReader.NativePath("C:/main/.git/worktrees/w"),
                StashWorktreeReader.NativePath("C:/main/.git")),
            RepoDirectories.Parse("C:/w\nC:/main/.git/worktrees/w\nC:/main/.git\n", 0, PathFlavor.Windows, path => path));
    }

    // On a drive connected to a share git prints the share behind it. What is on that share is taken as on the drive the
    // user connected, also when it stands for the repo itself or a folder below the top was opened.
    [Theory]
    [InlineData(@"Z:\repo", "//server/share/repo", "", @"Z:\repo")]
    [InlineData(@"z:\Repo\", "//server/share/repo", "", @"Z:\Repo")]
    [InlineData(@"Z:\repo\repo", "//server/share/repo", "repo/", @"Z:\repo")]
    [InlineData(@"Z:\a\repo\b", "//server/share/folder/a/repo", "b/", @"Z:\a\repo")]
    [InlineData(@"Z:\", "//server/share/repo", "", @"Z:\")]
    [InlineData(@"Z:\b", "//server/share/repo", "b/", @"Z:\")]
    public void ConnectedDriveStandsForItsShare(string cwd, string printed, string prefix, string worktree)
    {
        var probed = new List<string>();
        string? RealPath(string path)
        {
            probed.Add(path);
            return PathFlavor.Windows.Standardized(path);
        }

        var directories = RepoDirectories.Parse(
            $"{printed}\n{printed}/.git\n{printed}/.git\n{prefix}\n", 0, PathFlavor.Windows, RealPath, cwd,
            isLocalRoot: _ => false);
        Assert.Equal(worktree, directories.Worktree, ignoreCase: true);
        Assert.Equal(worktree, directories.Opened);
        var gitDir = PathFlavor.Windows.Resolve(directories.Worktree, ".git");
        Assert.Equal((gitDir, gitDir), (directories.GitDir, directories.CommonDir));
        Assert.DoesNotContain(probed, path => PathFlavor.Windows.IsUncOrDevice(path));
    }

    // Only what is on the drive the user connected: a repo opened as a share, a git dir on another share or outside the
    // connected folder, a folder that a link leads elsewhere, and a repo on a local drive whose own config names a share
    // as its worktree are refused, and no share is touched.
    [Theory]
    [InlineData("//server/share/repo", "//server/share/repo", "//server/share/repo/.git", false)]
    [InlineData(@"Z:\repo", "//server/share/repo", "//other/share/repo/.git", false)]
    [InlineData(@"Z:\repo", "//server/share/repo", "//server/share2/repo/.git", false)]
    [InlineData(@"Z:\repo", "//server/share/folder/repo", "//server/share/main/.git", false)]
    [InlineData(@"Z:\repo", "//server/share/other", "//server/share/other/.git", false)]
    [InlineData(@"Z:\repo", "//server/share/repo", "//server/share/repo/.git", true)]
    [InlineData(@"C:\repo", "//server/share/repo", "//server/share/repo/.git", false)]
    [InlineData(@"C:\repo", "//server/share/repo", "C:/repo/.git", false)]
    public void OnlyTheConnectedShareIsTaken(string cwd, string printed, string gitDir, bool isLink)
    {
        var probed = new List<string>();
        string? RealPath(string path)
        {
            probed.Add(path);
            return isLink ? @"C:\elsewhere" : path;
        }

        Assert.Throws<GitError>(() => RepoDirectories.Parse(
            $"{printed}\n{gitDir}\n{gitDir}\n\n", 0, PathFlavor.Windows, RealPath, cwd,
            isLocalRoot: root => root == @"C:\"));
        Assert.DoesNotContain(probed, path => PathFlavor.Windows.IsUncOrDevice(path));
    }

    // The guard needs the worktree as the folder that was opened names it: on a drive that stands for a folder (`subst`)
    // that is not the folder git prints. When it is not certain, it is git's.
    [Theory]
    [InlineData(@"S:\repo\b", "C:/work/repo", "b/", null, @"S:\repo")]
    [InlineData(@"S:\", "C:/work/repo", "", null, @"S:\")]
    [InlineData(@"D:\repo\b", "C:/work/repo", "b/", @"D:\repo\b", null)] // The link is `b`, in another repo.
    [InlineData(@"C:\WORK~1\repo", "C:/work/repo", "", null, null)]
    [InlineData(@"D:\link\b", "C:/work/repo", "b/", @"D:\link", @"D:\link")]
    public void OpenedNamesTheWorktreeAsItWasOpened(
        string cwd, string printed, string prefix, string? link, string? opened)
    {
        string RealPath(string path) => link is not null && path.StartsWith(link, StringComparison.Ordinal)
            ? PathFlavor.Windows.Resolve(printed, link.EndsWith('b') ? "b" : path[link.Length..].TrimStart('\\'))
            : PathFlavor.Windows.Standardized(path);

        var directories = RepoDirectories.Parse(
            $"{printed}\n{printed}/.git\n{printed}/.git\n{prefix}\n", 0, PathFlavor.Windows, RealPath, cwd);
        Assert.Equal(PathFlavor.Windows.Standardized(printed), directories.Worktree);
        Assert.Equal(opened ?? directories.Worktree, directories.Opened);
    }

    // A write bracketed as Histq's own change (a file and the index, the events delivered after its end included)
    // gives no watcher refresh, so the caller's own refresh is the only one; a change made afterwards still counts
    // (regression #22).
    [Fact]
    public async Task OwnWriteGivesOneRefresh()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        var env = await GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, sandbox.Runner, repo, ct: Token);
        var directories = await RepoDirectories.ResolveAsync(sandbox.Runner, repo, env, Token);
        var events = new ConcurrentQueue<(RefreshScope Scope, IReadOnlyList<string>? Paths)>();
        using var watcher = new RepoWatcher();
        watcher.Start(directories, (scope, paths) => events.Enqueue((scope, paths)));
        await Task.Delay(Settle, Token);
        events.Clear();

        var refreshes = 0;
        watcher.BeginOwnChange();
        try
        {
            await File.WriteAllTextAsync(Path.Combine(repo, "staged.txt"), "staged\n", Token);
            await sandbox.GitAsync(["add", "--", "staged.txt"], repo);
            // Past the coarse clock tick a write time may be stamped early by: these writes are clearly older.
            await Task.Delay(100, Token);
            // A last write whose events the watcher delivers after the end (it ends right after): told apart by its
            // write time, well before the end.
            var last = Path.Combine(repo, "last.txt");
            await File.WriteAllTextAsync(last, "last\n", Token);
            File.SetLastWriteTimeUtc(last, DateTime.UtcNow - TimeSpan.FromSeconds(1));
        }
        finally
        {
            watcher.EndOwnChange();
        }

        refreshes++; // The caller's own refresh.
        await Task.Delay(Settle, Token);
        Assert.Equal(1, refreshes + events.Count);

        // Past the grace time a file moved in counts, though it keeps a write time older than the own change.
        var outside = Path.Combine(sandbox.Root, "later.txt");
        await File.WriteAllTextAsync(outside, "later\n", Token);
        File.SetLastWriteTimeUtc(outside, DateTime.UtcNow - TimeSpan.FromDays(1));
        File.Move(outside, Path.Combine(repo, "later.txt"));
        var change = await OneAsync(events);
        Assert.Equal(RefreshScope.Status, change.Scope);
        Assert.Equal(["later.txt"], change.Paths);
    }

    // A Start whose later root cannot be watched throws and leaves no watcher running; a later Start works (regression
    // #23).
    [Fact]
    public async Task FailedStartLeavesNoLiveWatcher()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        var env = await GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, sandbox.Runner, repo, ct: Token);
        var directories = await RepoDirectories.ResolveAsync(sandbox.Runner, repo, env, Token);
        var missing = Path.Combine(sandbox.Root, "missing", "gitdir");
        var events = new ConcurrentQueue<(RefreshScope Scope, IReadOnlyList<string>? Paths)>();
        using var watcher = new RepoWatcher();

        Assert.ThrowsAny<Exception>(() => watcher.Start(
            new RepoDirectories(repo, missing, missing), (scope, paths) => events.Enqueue((scope, paths))));
        await File.WriteAllTextAsync(Path.Combine(repo, "unwatched.txt"), "x\n", Token);
        await Task.Delay(Settle, Token);
        Assert.Empty(events);

        watcher.Start(directories, (scope, paths) => events.Enqueue((scope, paths)));
        await Task.Delay(Settle, Token);
        events.Clear();
        await File.WriteAllTextAsync(Path.Combine(repo, "watched.txt"), "x\n", Token);
        Assert.Equal(["watched.txt"], (await OneAsync(events)).Paths);
    }

    // A linked worktree removed outside its tab gives one gone callback after the debounce and no refresh;
    // nothing is reported after it, a later change in the still-watched common dir included (bug regression: the tab
    // shows "Repo not found" once). Ported from RepoWatcher.swift at 76522de.
    [Fact]
    public async Task GoneWorktreeFiresOnce()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        var linked = Path.Combine(sandbox.Root, "linked");
        await sandbox.GitAsync(["worktree", "add", "-q", "-b", "linked", linked], repo);
        var env = await GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, sandbox.Runner, linked, ct: Token);
        var directories = await RepoDirectories.ResolveAsync(sandbox.Runner, linked, env, Token);
        var events = new ConcurrentQueue<(RefreshScope Scope, IReadOnlyList<string>? Paths)>();
        var gone = 0;
        using var watcher = new RepoWatcher();
        watcher.Start(
            directories, (scope, paths) => events.Enqueue((scope, paths)), () => Interlocked.Increment(ref gone));
        await Task.Delay(Settle, Token);
        events.Clear();

        // Removed from the main worktree: its folder and its git dir go (the git dir's HEAD is in the watched common
        // dir).
        await sandbox.GitAsync(["worktree", "remove", "--force", linked], repo);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Volatile.Read(ref gone) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Token);
        }

        await Task.Delay(Settle, Token);
        Assert.Equal(1, Volatile.Read(ref gone));
        Assert.Empty(events);

        // The common dir is still watched: a ref moved there reports nothing more.
        var main = Path.Combine(repo, ".git", "refs", "heads", "main");
        await File.WriteAllTextAsync(main, await File.ReadAllTextAsync(main, Token), Token);
        await Task.Delay(Settle, Token);
        Assert.Equal(1, Volatile.Read(ref gone));
        Assert.Empty(events);
    }

    // A plain repo's folder renamed while watched (its own watcher sees nothing of it) gives one gone callback and no
    // refresh, through the watcher on its name in its parent (bug regression). Ported from RepoWatcher.swift at
    // 76522de.
    [Fact]
    public async Task RenamedRepoIsGone()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("repo");
        var env = await GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, sandbox.Runner, repo, ct: Token);
        var directories = await RepoDirectories.ResolveAsync(sandbox.Runner, repo, env, Token);
        var events = new ConcurrentQueue<(RefreshScope Scope, IReadOnlyList<string>? Paths)>();
        var gone = 0;
        using var watcher = new RepoWatcher();
        watcher.Start(
            directories, (scope, paths) => events.Enqueue((scope, paths)), () => Interlocked.Increment(ref gone));
        await Task.Delay(Settle, Token);
        events.Clear();

        Directory.Move(repo, Path.Combine(sandbox.Root, "renamed"));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Volatile.Read(ref gone) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Token);
        }

        await Task.Delay(Settle, Token);
        Assert.Equal(1, Volatile.Read(ref gone));
        Assert.Empty(events);
    }

    // A UNC or device path keys as its standardized form and is never probed (security #5); a local path keys as its
    // real path in its case on disk.
    [Theory]
    [InlineData(@"\\server\share\repo", @"\\server\share\repo")]
    [InlineData("//server/share/repo", @"\\server\share\repo")]
    [InlineData(@"\\?\C:\repo", @"\\?\C:\repo")]
    [InlineData(@"\??\C:\repo", @"\??\C:\repo")]
    public void UncRepoKeyIsNeverProbed(string path, string expected)
    {
        var probed = new List<string>();
        string? RealPath(string candidate)
        {
            probed.Add(candidate);
            return candidate;
        }

        Assert.Equal(expected, RepoKeys.RepoKey(path, PathFlavor.Windows, RealPath, real => real.ToUpperInvariant()));
        Assert.Empty(probed);
        Assert.Equal(@"C:\REPO", RepoKeys.RepoKey("c:/repo", PathFlavor.Windows, RealPath, real => real.ToUpperInvariant()));
        Assert.Equal([@"C:\repo"], probed);
    }

    // Case variants of one folder give one key, in the folder's case on disk (regression #21); Windows only, where names
    // fold case and the key reads the case on disk.
    [Fact]
    public void CaseVariantsGiveOneKey()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows folds the case of names on disk here.");
        var root = Fixtures.MakeTempDirectory();
        try
        {
            var folder = Path.Combine(root, "CaseRepo");
            Directory.CreateDirectory(folder);
            var variant = Path.Combine(root, "caserepo");
            Assert.Equal(RepoKeys.RepoKey(folder), RepoKeys.RepoKey(variant));
            Assert.EndsWith("CaseRepo", RepoKeys.RepoKey(variant), StringComparison.Ordinal);
            Assert.Equal(RepoKeys.StateKey(folder), RepoKeys.StateKey(variant.ToUpperInvariant()));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    /// <summary>Waits for the next refresh, then checks no second one follows for the same change.</summary>
    private static async Task<(RefreshScope Scope, IReadOnlyList<string>? Paths)> OneAsync(
        ConcurrentQueue<(RefreshScope Scope, IReadOnlyList<string>? Paths)> events)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (events.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, Token);
        }

        await Task.Delay(Settle, Token);
        var change = Assert.Single(events);
        events.Clear();
        return change;
    }
}
