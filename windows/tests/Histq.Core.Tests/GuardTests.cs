// Security tests for the core's guard as GitRunner uses it: on Windows even a look at \\server\share sends the user's
// credentials there, and git opens every such place that the files of a downloaded repository name. So no git starts for
// a repository that names one: at its open, for the status (the history still loads), for a write, or for a remote that
// Histq asks by itself. The server is `histq.invalid`, a name nobody can have, and the finished gits of the folder show
// that none started. The rules of Windows are asked for, so the tests run on the Mac too.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Histq.Core.Tests;

[Collection(RepoWatcherTests.Collection)]
public sealed class GuardTests
{
    private const string Server = "//histq.invalid/share/repo.git";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A repository whose git file names a server: the open and a commit fail with the file and the place, before any
    // git.
    [Fact]
    public async Task OpenStartsNoGitWhenTheGitFileNamesAServer()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = Path.Combine(sandbox.Root, "open-guard");
        MakeNested(repo);
        var gits = new ConcurrentQueue<string>();
        using var observed = Fixtures.ObserveProcesses("open-guard", (verb, _, _) => gits.Enqueue(verb));

        var error = await Assert.ThrowsAsync<GitError>(() => LoadAsync(Guarded(sandbox), sandbox, repo));
        AssertRefused(error, Path.Combine(repo, ".git"), Server);
        var ops = new GitOperations(
            Guarded(sandbox), repo, GitInvocation.Environment(null, sandbox.Base, GitInvocation.Access.Write));
        error = await Assert.ThrowsAsync<GitError>(() => ops.CommitAsync("Refused", ct: Token));
        AssertRefused(error, Path.Combine(repo, ".git"), Server);
        Assert.Empty(gits);

        if (!OperatingSystem.IsWindows())
        {
            // Without the guard one does start. Never on Windows, where it would go to the server.
            await Assert.ThrowsAsync<GitError>(
                () => LoadAsync(new GitRunner(Git(sandbox), rules: PathFlavor.Posix), sandbox, repo));
            Assert.NotEmpty(gits);
        }
    }

    // A repository nested in the worktree names a server: the history loads, only the status is refused, and a repair
    // brings the changes back.
    [Fact]
    public async Task HistoryLoadsAndStatusIsRefusedWhenANestedRepositoryNamesAServer()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("nested-guard");
        await File.WriteAllTextAsync(Path.Combine(repo, "tracked.txt"), "stashed\n", Token);
        await sandbox.GitAsync(["stash", "push", "-q"], repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "tracked.txt"), "changed\n", Token);
        var nested = Path.Combine(repo, "lib", "nested");
        MakeNested(nested);
        var runner = Guarded(sandbox);
        var gits = new ConcurrentQueue<string>();
        using var observed = Fixtures.ObserveProcesses("nested-guard", (verb, _, _) => gits.Enqueue(verb));

        var snapshot = await LoadAsync(runner, sandbox, repo);
        // The commit and the stash's base are one.
        Assert.Single(snapshot.Commits);
        Assert.Single(snapshot.Stashes);
        AssertRefused(snapshot.Status?.Refusal, Path.Combine(nested, ".git"), Server);
        // The row that leads to the reason.
        Assert.Single(snapshot.Synthetic, row => row.Kind == GraphSyntheticRowKind.Wip);
        Assert.DoesNotContain("status", gits);
        Assert.Contains("log", gits);

        var loader = new RepoLoader(runner, repo, sandbox.Base);
        var (refused, stashes) = await loader.StatusAndStashesAsync(Token);
        Assert.Equal(snapshot.Status, refused);
        Assert.Equal(snapshot.Stashes, stashes);

        Directory.Delete(nested, recursive: true);
        var (repaired, _) = await loader.StatusAndStashesAsync(Token);
        Assert.Null(repaired.Refusal);
        Assert.NotEqual(refused, repaired);
        Assert.Equal(["tracked.txt"], repaired.Unstaged.Select(entry => entry.Path));
        Assert.Contains("status", gits);
    }

    // A write goes into nested repositories too: none starts, and the index stays as it is.
    [Fact]
    public async Task WriteIsRefusedWhenANestedRepositoryNamesAServer()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("write-guard");
        await File.WriteAllTextAsync(Path.Combine(repo, "tracked.txt"), "changed\n", Token);
        var nested = Path.Combine(repo, "nested");
        MakeNested(nested);
        var index = await File.ReadAllBytesAsync(Path.Combine(repo, ".git", "index"), Token);
        var gits = new ConcurrentQueue<string>();
        using var observed = Fixtures.ObserveProcesses("write-guard", (verb, _, _) => gits.Enqueue(verb));
        var ops = new GitOperations(Guarded(sandbox), repo, null, sandbox.Base);

        AssertRefused(
            await Assert.ThrowsAsync<GitError>(() => ops.StageAsync(["tracked.txt"], Token)),
            Path.Combine(nested, ".git"), Server);
        Assert.DoesNotContain("add", gits);
        Assert.Equal(index, await File.ReadAllBytesAsync(Path.Combine(repo, ".git", "index"), Token));

        Directory.Delete(nested, recursive: true);
        await ops.StageAsync(["tracked.txt"], Token);
        Assert.Contains("add", gits);
    }

    // The tags listed by themselves when a repository opens never go to a remote that is a path; a listing the user asks
    // for does.
    [Fact]
    public async Task OnlyTheUserGoesToARemoteThatIsAPath()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("remote-guard");
        await sandbox.GitAsync(["remote", "add", "origin", Server], repo);
        var gits = new ConcurrentQueue<string>();
        using var observed = Fixtures.ObserveProcesses("remote-guard", (verb, _, _) => gits.Enqueue(verb));

        async Task ListAsync(GitRunner runner)
        {
            try
            {
                await GitOperations.BackgroundRemoteTagsAsync(null, sandbox.Base, runner, repo, ct: Token);
            }
            catch (RemoteFetchFailure)
            {
            }
        }

        await ListAsync(Guarded(sandbox));
        Assert.NotEmpty(gits);
        Assert.DoesNotContain("ls-remote", gits);
        if (!OperatingSystem.IsWindows())
        {
            await ListAsync(new GitRunner(Git(sandbox), rules: PathFlavor.Posix));
            Assert.Contains("ls-remote", gits);
        }

        // The user's own choice, here a folder of this computer that is missing.
        gits.Clear();
        await sandbox.GitAsync(["remote", "set-url", "origin", Path.Combine(sandbox.Root, "missing.git")], repo);
        var asked = await Assert.ThrowsAsync<GitError>(
            () => new GitOperations(Guarded(sandbox), repo, null, sandbox.Base).RemoteTagsAsync("origin", ct: Token));
        Assert.NotEqual(GitErrorKind.RefusedPlace, asked.Kind);
        Assert.Contains("ls-remote", gits);
    }

    // The files of a pull request and the look for its branch after a merge are not the user's own choice of a remote:
    // one that is a path, or that the repository's `insteadOf` turns into one, is refused (here a missing folder of this
    // computer).
    [Theory]
    [InlineData("fetch", false)]
    [InlineData("fetch", true)]
    [InlineData("ls-remote", false)]
    [InlineData("ls-remote", true)]
    public async Task PullRequestNeverGoesToARemoteThatIsAPath(string verb, bool insteadOf)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("pull-guard");
        const string Host = "https://code.histq.invalid/";
        var missing = Fixtures.ShellPath(Path.Combine(sandbox.Root, "missing")) + "/";
        await sandbox.GitAsync(["remote", "add", "origin", (insteadOf ? Host : missing) + "repo.git"], repo);
        if (insteadOf)
        {
            await sandbox.GitAsync(["config", $"url.{missing}.insteadOf", Host], repo);
        }

        var head = await sandbox.GitAsync(["rev-parse", "HEAD"], repo);
        var gits = new ConcurrentQueue<string>();
        using var observed = Fixtures.ObserveProcesses("pull-guard", (started, _, _) => gits.Enqueue(started));
        var ops = new GitOperations(Guarded(sandbox), repo, null, sandbox.Base);

        var error = await Assert.ThrowsAsync<GitError>(() => verb == "fetch"
            ? ops.PullRequestFilesAsync("origin", "feature", "main", head, head, fromFork: false, Token)
            : ops.PruneRemoteBranchIfDeletedAsync("origin", "feature", Token));
        Assert.Equal(GitErrorKind.RefusedPlace, error.Kind);
        Assert.NotEmpty(gits);
        Assert.DoesNotContain(verb, gits);
    }

    // Both still go to a remote on the network: over https with a token and without one, and over ssh.
    [Theory]
    [InlineData("https", true)]
    [InlineData("https", false)]
    [InlineData("ssh", false)]
    public async Task PullRequestGoesToARemoteOnTheNetwork(string scheme, bool hasToken)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), TokenSandbox.FakeTransportSkip);
        using var box = await TokenSandbox.CreateAsync(transport: true, userHelper: true);
        var sandbox = box.Sandbox;
        // An ssh that runs the command here.
        var ssh = Path.Combine(box.FakeBin, "ssh");
        Fixtures.WriteScript(
            $"for command; do :; done\ntouch '{sandbox.Marker}'\nexec sh -c \"git ${{command#git-}}\"", ssh);
        GitInvocation.SshToolsOverride.Value = new SshTools(ssh, null, null);
        var source = await sandbox.MakeRepoAsync("source");
        await sandbox.GitAsync(["checkout", "-q", "-b", "feature"], source);
        await File.WriteAllTextAsync(Path.Combine(source, "added.txt"), "added\n", Token);
        await sandbox.GitAsync(["add", "added.txt"], source);
        await sandbox.GitAsync(["commit", "-q", "-m", "feature"], source);
        var repo = await sandbox.MakeRepoAsync("network-guard");
        await sandbox.GitAsync(["remote", "add", "origin", $"{scheme}://{GitInvocationTests.TokenHost}{source}"], repo);
        var ops = new GitOperations(
            Guarded(sandbox), repo, hasToken ? NetworkTokenTests.TokenProfile : null, box.Base,
            credentials: hasToken ? NetworkTokenTests.Credentials : null);

        var files = await ops.PullRequestFilesAsync(
            "origin", "feature", "main", await sandbox.GitAsync(["rev-parse", "feature"], source),
            await sandbox.GitAsync(["rev-parse", "main"], source), fromFork: false, Token);
        Assert.Equal(["added.txt"], files.Select(file => file.Filename));
        await sandbox.GitAsync(["update-ref", "refs/remotes/origin/gone", "HEAD"], repo);
        Assert.False(await ops.PruneRemoteBranchIfDeletedAsync("origin", "feature", Token));
        Assert.True(await ops.PruneRemoteBranchIfDeletedAsync("origin", "gone", Token));
        Assert.Equal(scheme == "ssh", sandbox.MarkerExists);
        Assert.Equal(hasToken, box.TransportGotToken);
    }

    // A fast-forward of another branch fetches from the repository itself, so it asks no submodule for anything, also not
    // one whose own remote is a path.
    [Fact]
    public async Task FastForwardAsksNoSubmodule()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("source");
        var repo = await sandbox.MakeRepoAsync("forward-guard");
        await sandbox.GitAsync(["branch", "topic"], repo);
        await sandbox.AddSubmoduleAsync(source, "lib", repo);

        await new GitOperations(Guarded(sandbox), repo, null, sandbox.Base).FastForwardAsync("topic", "refs/heads/main", Token);
        Assert.Equal(
            await sandbox.GitAsync(["rev-parse", "main"], repo), await sandbox.GitAsync(["rev-parse", "topic"], repo));
    }

    // While a watcher runs, the guard looks only at what was reported since the last command; what is not known for
    // certain (an overflow, too many paths, a watcher that stopped) makes it look at everything again.
    [Theory]
    [InlineData("reported")]
    [InlineData("overflow")]
    [InlineData("many")]
    [InlineData("half a character")]
    [InlineData("stopped")]
    public async Task ChangesReportedByTheWatcherReachTheGuard(string report)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("changes-guard");
        var runner = Guarded(sandbox);
        var loader = new RepoLoader(runner, repo, sandbox.Base);
        runner.Watch(repo);
        Assert.Null((await loader.StatusAndStashesAsync(Token)).Status.Refusal);

        MakeNested(Path.Combine(repo, "lib"));
        // Nobody said so: the guard goes by the watcher.
        Assert.Null((await loader.StatusAndStashesAsync(Token)).Status.Refusal);
        switch (report)
        {
            case "reported":
                runner.Changed("lib/.git");
                break;
            case "overflow":
                runner.Changed(null);
                break;
            case "many":
                for (var index = 0; index <= RepoWatcher.MaxPaths; index++)
                {
                    runner.Changed($"file{index}");
                }

                break;
            case "half a character":
                runner.Changed("\uD800");
                break;
            default:
                runner.Watch(null);
                break;
        }

        // Refused until it is repaired, also when nothing more is reported.
        Assert.NotNull((await loader.StatusAndStashesAsync(Token)).Status.Refusal);
        Assert.NotNull((await loader.StatusAndStashesAsync(Token)).Status.Refusal);
    }

    // One request to the core commits with many gits. A nested repository that names a server appears while the first of
    // them runs, and only the watcher tells: the commit itself never starts.
    [Fact]
    public async Task ChangeReportedInTheMiddleOfAnOperationReachesTheGuard()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("middle-guard");
        await File.WriteAllTextAsync(Path.Combine(repo, "tracked.txt"), "changed\n", Token);
        await sandbox.GitAsync(["add", "tracked.txt"], repo);
        var head = await sandbox.GitAsync(["rev-parse", "HEAD"], repo);
        var gits = new ConcurrentQueue<string>();
        using var observed = Fixtures.ObserveProcesses("middle-guard", (verb, _, _) => gits.Enqueue(verb));
        var isReported = 1;
        GitRunner runner = null!;
        runner = new GitRunner(
            Git(sandbox),
            onStarted: _ =>
            {
                if (Interlocked.Exchange(ref isReported, 1) == 0)
                {
                    MakeNested(Path.Combine(repo, "lib"));
                    runner.Changed("lib/.git");
                    // The core waits for this return before it goes on to the next git.
                    SpinWait.SpinUntil(() => Untold(runner) is { Count: 0 }, TimeSpan.FromSeconds(10));
                }
            },
            rules: PathFlavor.Windows);
        runner.Watch(repo);
        // The guard goes through the whole worktree once, and from here on by the watcher.
        Assert.Null((await new RepoLoader(runner, repo, sandbox.Base).StatusAndStashesAsync(Token)).Status.Refusal);
        gits.Clear();
        Volatile.Write(ref isReported, 0);
        var ops = new GitOperations(runner, repo, null, sandbox.Base);

        AssertRefused(
            await Assert.ThrowsAsync<GitError>(() => ops.CommitAsync("Refused", ct: Token)),
            Path.Combine(repo, "lib", ".git"), Server);
        Assert.NotEmpty(gits);
        Assert.DoesNotContain("commit", gits);
        Assert.Equal(head, await sandbox.GitAsync(["rev-parse", "HEAD"], repo));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_changed")]
    private static extern ref HashSet<string>? Untold(GitRunner runner);

    // The watcher tells the guard at once, also what needs no refresh (here a change during a write of Histq's own).
    [Fact]
    public async Task WatcherTellsTheGuard()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("watched-guard");
        var runner = Guarded(sandbox);
        var loader = new RepoLoader(runner, repo, sandbox.Base);
        async Task<bool> IsRefusedAsync() => (await loader.StatusAndStashesAsync(Token)).Status.Refusal is not null;
        using var watcher = new RepoWatcher(runner: runner);
        watcher.Start(new RepoDirectories(repo, Path.Combine(repo, ".git"), Path.Combine(repo, ".git")), (_, _) => { });
        await Task.Delay(TimeSpan.FromSeconds(2), Token); // The watcher runs before the first change.
        Assert.False(await IsRefusedAsync());

        watcher.BeginOwnChange();
        MakeNested(Path.Combine(repo, "lib"));
        for (var tries = 0; tries < 50 && !await IsRefusedAsync(); tries++)
        {
            await Task.Delay(100, Token);
        }

        Assert.True(await IsRefusedAsync());

        // Without a watcher everything is looked at.
        watcher.Dispose();
        Directory.Delete(Path.Combine(repo, "lib"), recursive: true);
        Assert.False(await IsRefusedAsync());
        MakeNested(Path.Combine(repo, "other"));
        Assert.True(await IsRefusedAsync());
    }

    // The server of a connected drive may leave out changes without an error, so there the guard goes by no watcher and
    // each command looks at the whole worktree. Here the watcher looks at another folder, so it reports nothing.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyAWatcherOfALocalDriveCountsForTheGuard(bool isLocal)
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("drive-guard");
        var other = Path.Combine(sandbox.Root, "other");
        Directory.CreateDirectory(other);
        var runner = Guarded(sandbox);
        var loader = new RepoLoader(runner, repo, sandbox.Base);
        var roots = new List<string>();
        using var watcher = new RepoWatcher(runner: runner, isLocalRoot: root =>
        {
            roots.Add(root);
            return isLocal;
        });
        watcher.Start(new RepoDirectories(other, other, other, opened: repo), (_, _) => { });
        Assert.Equal([Path.GetPathRoot(other)!], roots);
        Assert.Null((await loader.StatusAndStashesAsync(Token)).Status.Refusal);

        MakeNested(Path.Combine(repo, "lib"));
        Assert.Equal(!isLocal, (await loader.StatusAndStashesAsync(Token)).Status.Refusal is not null);
    }

    // A worktree opened through a link has two names: the reads run in the folder that was opened, the writes in the real
    // one. The guard goes by the watcher for both, also when a folder below the top was opened.
    [Theory]
    [InlineData("")]
    [InlineData("sub")]
    public async Task WatcherOfALinkedWorktreeReachesTheGuard(string below)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The links of Windows are read by Histq.Platform.");
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("linked-guard");
        Directory.CreateDirectory(Path.Combine(repo, "sub"));
        var link = Path.Combine(sandbox.Root, "link");
        Fixtures.MakeFolderLink(link, repo);
        var runner = Guarded(sandbox);
        var directories = await RepoDirectories.ResolveAsync(runner, Path.Combine(link, below), sandbox.Base, Token);
        Assert.Equal(repo, directories.Worktree);
        Assert.Equal(link, directories.Opened);

        runner.Watch(directories.Opened, directories.Worktree);
        async Task<bool> IsRefusedAsync(string folder) =>
            (await new RepoLoader(runner, Path.Combine(folder, below), sandbox.Base).StatusAndStashesAsync(Token))
            .Status.Refusal is not null;
        async Task<(bool Linked, bool Real)> AreRefusedAsync() => (await IsRefusedAsync(link), await IsRefusedAsync(repo));

        Assert.Equal((false, false), await AreRefusedAsync());
        MakeNested(Path.Combine(repo, "lib"));
        // Nobody said so: neither goes through the whole worktree.
        Assert.Equal((false, false), await AreRefusedAsync());
        runner.Changed("lib/.git");
        Assert.Equal((true, true), await AreRefusedAsync());
        Directory.Delete(Path.Combine(repo, "lib"), recursive: true);
        runner.Changed("lib");
        Assert.Equal((false, false), await AreRefusedAsync());

        // Without a watcher both look at everything.
        runner.Watch(null);
        MakeNested(Path.Combine(repo, "lib"));
        Assert.Equal((true, true), await AreRefusedAsync());
    }

    // A refused status says nothing about the files, so an open conflict or diff stays as it is; the first status after
    // the repair is followed, also when the file has no change any more.
    [Fact]
    public void RefusedStatusKeepsWhatIsOpen()
    {
        var branch = new WorkingStatusBranch(null, "main", null, null, null);
        var conflict = new StatusEntry(
            StatusEntryKind.Unmerged, "both.txt", Index: StatusEntryChange.Unmerged, Worktree: StatusEntryChange.Unmerged);
        var edit = new StatusEntry(StatusEntryKind.Ordinary, "edited.txt", Worktree: StatusEntryChange.Modified);
        var known = new WorkingStatus(branch, [conflict, edit]);
        var refused = new WorkingStatus(branch, []) { Refusal = GitError.RefusedPlace("lib/.git", Server) };
        foreach (var file in new[]
                 {
                     new FileChange(FileChangeKind.Conflicted, "both.txt"), new FileChange(FileChangeKind.Modified, "edited.txt"),
                 })
        {
            Assert.False(WorkingStatus.HasOtherEntry(known, refused, file));
            Assert.False(WorkingStatus.HasOtherEntry(refused, refused, file));
            Assert.True(WorkingStatus.HasOtherEntry(refused, known, file));
            Assert.True(WorkingStatus.HasOtherEntry(refused, new WorkingStatus(branch, []), file));
            // Without a refusal, as ever.
            Assert.False(WorkingStatus.HasOtherEntry(known, new WorkingStatus(branch, [conflict, edit]), file));
            Assert.True(WorkingStatus.HasOtherEntry(known, new WorkingStatus(branch, []), file));
        }
    }

    // An undo that is refused says why, not that the repository changed, and changes nothing; it works after the repair.
    [Fact]
    public async Task UndoReportsTheRefusal()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = await sandbox.MakeRepoAsync("undo-guard");
        var journal = new UndoJournal(Path.Combine(sandbox.Root, "undo.json"));
        var ops = new GitOperations(
            Guarded(sandbox), repo, GitInvocation.Environment(null, sandbox.Base, GitInvocation.Access.Write), journal);
        var before = await sandbox.GitAsync(["rev-parse", "HEAD"], repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "tracked.txt"), "changed\n", Token);
        await ops.StageAsync(["tracked.txt"], Token);
        await ops.CommitAsync("Second", ct: Token);
        var after = await sandbox.GitAsync(["rev-parse", "HEAD"], repo);
        var nested = Path.Combine(repo, "nested");
        MakeNested(nested);

        AssertRefused(
            await Assert.ThrowsAsync<GitError>(() => ops.UndoAsync(Token)), Path.Combine(nested, ".git"), Server);
        Assert.Equal(after, await sandbox.GitAsync(["rev-parse", "HEAD"], repo));

        Directory.Delete(nested, recursive: true);
        await ops.UndoAsync(Token);
        Assert.Equal(before, await sandbox.GitAsync(["rev-parse", "HEAD"], repo));
    }

    // A submodule whose status is refused is reported as failed with the reason, not passed over as not checked out.
    [Fact]
    public async Task SubmoduleUpdateReportsTheRefusal()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var source = await sandbox.MakeRepoAsync("source");
        var old = await sandbox.GitAsync(["rev-parse", "HEAD"], source);
        var repo = await sandbox.MakeRepoAsync("super-guard");
        var sub = await sandbox.AddSubmoduleAsync(source, "sub", repo);
        await sandbox.GitAsync(["checkout", "-q", "--detach"], sub);
        var before = await SubmoduleReader.RecordedAsync(sandbox.Runner, repo, sandbox.Base, "HEAD", Token);
        await sandbox.GitAsync(["commit", "-q", "--allow-empty", "-m", "two"], source);
        var @new = await sandbox.GitAsync(["rev-parse", "HEAD"], source);
        await sandbox.GitAsync(["update-index", "--cacheinfo", $"160000,{@new},sub"], repo);
        var nested = Path.Combine(sub, "nested");
        MakeNested(nested);

        var ops = new GitOperations(Guarded(sandbox), repo, null, sandbox.Base);
        var result = await ops.AutoUpdateSubmodulesAsync(before, sandbox.Base, Token);
        Assert.Empty(result.Updated);
        var failure = Assert.Single(result.Failed);
        Assert.Equal("sub", failure.Path);
        Assert.Contains(Server, failure.Message, StringComparison.Ordinal);
        Assert.Equal(old, await sandbox.GitAsync(["rev-parse", "HEAD"], sub));
    }

    // The file and the place come from a repository: no control character or direction mark of theirs is shown.
    [Fact]
    public void RefusalShowsNoControlCharacters()
    {
        var error = GitError.RefusedPlace("a\u202Eb\n/.git", "//histq.invalid/\u001B[2Jx\u2066y");
        Assert.Equal(
            "ab /.git names a place that may be on another computer (//histq.invalid/ [2Jxy). Git was not started.",
            error.StderrTail);
        Assert.Equal(error.StderrTail, error.Message);
        Assert.Equal(
            "ab may name a place on another computer. Git was not started.",
            GitError.RefusedPlace("a\u200Fb", null).StderrTail);
    }

    private static GitExecutable Git(Sandbox sandbox) => new(sandbox.Runner.Executable, new GitVersion(2, 54));

    private static GitRunner Guarded(Sandbox sandbox) => new(Git(sandbox), rules: PathFlavor.Windows);

    private static Task<RepoSnapshot> LoadAsync(GitRunner runner, Sandbox sandbox, string repo) =>
        new RepoLoader(runner, repo, sandbox.Base).LoadAsync(
            1, new LogFilter(), [], LogReader.Order.Date, GraphLayout.Coloring.Branch, ct: Token);

    /// <summary>A folder whose git file names the server.</summary>
    private static void MakeNested(string folder)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, ".git"), $"gitdir: {Server}\n");
    }

    private static void AssertRefused(GitError? error, string file, string place)
    {
        Assert.Equal(GitErrorKind.RefusedPlace, error?.Kind);
        Assert.Contains(file, error!.Message, StringComparison.Ordinal);
        Assert.Contains(place, error.StderrTail, StringComparison.Ordinal);
    }
}
