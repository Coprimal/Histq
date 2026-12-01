// Key feature and security tests for the M3 writes, each on a private copy of the `graph` fixture with the hermetic
// environment: an option-like revision or path never becomes an option (an edit of HEAD's message takes object ids
// only, a stage takes `--all` as a path); the file named `-rf` stages and unstages as a path; ignore appends one line
// keeping the file's bytes (CRLF, no final newline) and mode, escapes gitignore's special characters so a name matches
// only itself, writes folder and extension patterns and the exclude file of a linked worktree, and refuses a symlinked
// .gitignore or info folder; a path below a folder link (a junction on Windows) is refused, and so is a stash push
// (`-u`, from a subfolder too, or of some paths), an apply or pop, or an Apply This File (a folder path too) that would
// write or remove a file below one. Regression (review r1 Critical): a multi-line message with a bidi character comes
// back byte for byte through an edit of HEAD's message. History operations (M4): a conflicting merge stops with its
// conflicted paths and abort puts HEAD back; a merge is reverted with `-m 1`; a stopped rebase has the upstream as
// stage 2; fast-forward moves a behind branch and refuses a diverged one or another worktree's; the merge modes pass
// their flags, and a merge of unrelated histories gets git's own refusal. Security: checkout (clean and carry; a carried
// changed file too, for a branch, a new branch or a commit), merge and fast-forward of the current branch, cherry-pick,
// revert, a cherry-pick or merge of a change to a file HEAD renamed, rebase onto (a file a replayed commit adds and a
// later one removes too), reset --hard, the continue of a stopped cherry-pick sequence and of a stopped rebase, the
// continue or abort of a rebase holding an auto-stash, and the abort of a stopped merge, rebase or cherry-pick sequence
// with no ORIG_HEAD (which then runs once the link is gone) are each refused when a file they write lies below a folder
// link; the abort of a `git am` with no ORIG_HEAD is refused (git would empty the tree and delete the branch); merge and
// rebase never let git auto-stash from config; a commit concluding a merge is refused when its auto-stash writes below a
// link; a merge, cherry-pick or stash apply leaves a file added in a folder our side renamed where it was (no directory
// rename detection), so a link at the would-be destination folder is never written through.
// Ported from GitOperationsTests.swift at fa39b0c (87 re-scoped to the M3 operations, 113, 289-400) and at 52c12c9
// (38, 66, 160, 206, 248; the conflict labels come with the conflict editor in M7); its remote and force-with-lease
// cases (131, 179) come with those operations in M6.
using System.Text;

namespace Histq.Core.Tests;

public sealed class GitOperationsTests
{
    private const string SymlinkSkip = "Windows refused a symlink (no Developer Mode or admin)";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A fixture copy and the operations on its <c>graph</c> repo (no journal).</summary>
    private sealed class Repo : IDisposable
    {
        private Repo(FixtureCopy copy, string fixture)
        {
            Copy = copy;
            Folder = copy.Repo(fixture);
            Ops = OpsIn(Folder);
        }

        public FixtureCopy Copy { get; }

        public string Folder { get; }

        public GitOperations Ops { get; }

        /// <param name="fixture">The fixture repo (<c>graph</c>, or <c>conflict</c> / <c>conflict-rebase</c> with their
        /// stopped merge and rebase).</param>
        public static async Task<Repo> CreateAsync(string fixture = "graph") => new(await Fixtures.CopyAsync(), fixture);

        public GitOperations OpsIn(string cwd) =>
            new(Copy.Runner, cwd, GitInvocation.Environment(null, Copy.Base, GitInvocation.Access.Write));

        public Task<string> GitAsync(params string[] args) => Copy.GitAsync(args, Folder, ct: Token);

        public async Task<string[]> LinesAsync(params string[] args) =>
            (await GitAsync(args)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        public string PathOf(string relative) => Path.Combine(Folder, relative);

        public Task<RepoState.Snapshot> StateAsync() => RepoState.ReadAsync(Copy.Runner, Folder, Ops.Env, Token);

        /// <summary>Whether <paramref name="revision"/> names a commit.</summary>
        public async Task<bool> ResolvesAsync(string revision) =>
            (await Copy.Runner.RunAsync(
                ["rev-parse", "-q", "--verify", revision + "^{commit}"], Folder, Copy.Base, allowedExitCodes: [0, 1], ct: Token))
            .ExitCode == 0;

        /// <summary>Drops the fixture's WIP (the stashes stay).</summary>
        public async Task CleanAsync()
        {
            await GitAsync("reset", "-q", "--hard");
            await GitAsync("clean", "-fdq");
        }

        public void Dispose() => Copy.Dispose();
    }

    // A revision that looks like an option is refused before git runs, and a path that looks like one is only ever a
    // path (git finds no such file); refs, HEAD and the index stay as they were (Swift 87, re-scoped to M3).
    [Fact]
    public async Task OptionLookingRevisionsAndPathsAreRejected()
    {
        using var fx = await Repo.CreateAsync();
        var refsBefore = await fx.GitAsync("for-each-ref", "--format=%(refname) %(objectname)");
        var indexBefore = await fx.GitAsync("write-tree");

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.InvalidObjectID, "--orphan=evil"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.EditHeadMessageAsync("--orphan=evil", "x", ct: Token)));
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.StageAsync(["--all"], Token));

        Assert.Equal(refsBefore, await fx.GitAsync("for-each-ref", "--format=%(refname) %(objectname)"));
        Assert.Equal("main", await fx.GitAsync("rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal(indexBefore, await fx.GitAsync("write-tree"));
    }

    // The file named -rf stages and unstages as a path, nothing else changes; no paths is refused (Swift 113).
    [Fact]
    public async Task DashFileStagesAsPath()
    {
        using var fx = await Repo.CreateAsync();
        var stagedBefore = await fx.LinesAsync("diff", "--cached", "--name-only");
        Assert.DoesNotContain("-rf", stagedBefore);

        await fx.Ops.StageAsync(["-rf"], Token);
        var staged = await fx.LinesAsync("diff", "--cached", "--name-only");
        Assert.Equal(stagedBefore.Append("-rf").Order(StringComparer.Ordinal), staged.Order(StringComparer.Ordinal));
        Assert.Equal(["untracked.txt"], await fx.LinesAsync("ls-files", "--others", "--exclude-standard"));
        Assert.True(File.Exists(fx.PathOf("-rf")));

        await fx.Ops.UnstageAsync(["-rf"], Token);
        Assert.Equal(stagedBefore, await fx.LinesAsync("diff", "--cached", "--name-only"));
        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.NoPaths),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.StageAsync([], Token)));
    }

    // Ignore appends one line to the top level's .gitignore, keeping its bytes (CRLF, no final newline) and mode, from
    // a subfolder too; the exclude path git gives there is relative to it; a line break is refused (Swift 289).
    [Fact]
    public async Task IgnoreKeepsBytes()
    {
        using var fx = await Repo.CreateAsync();
        var file = fx.PathOf(".gitignore");
        var before = "a\r\nb"u8.ToArray();
        var withX = Encoding.UTF8.GetBytes("a\r\nb\n/x\n");
        var withXY = Encoding.UTF8.GetBytes("a\r\nb\n/x\n/y\n");
        await File.WriteAllBytesAsync(file, before, Token);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var sub = fx.PathOf("sub");
        Directory.CreateDirectory(sub);
        var ops = fx.OpsIn(sub);

        await ops.IgnoreAsync("/x", GitOperations.IgnoreFile.Gitignore, Token);
        Assert.Equal(withX, await File.ReadAllBytesAsync(file, Token));
        await ops.IgnoreAsync("/y", GitOperations.IgnoreFile.Gitignore, Token);
        Assert.Equal(withXY, await File.ReadAllBytesAsync(file, Token));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }

        Assert.False(File.Exists(Path.Combine(sub, ".gitignore")));
        await ops.IgnoreAsync("/z", GitOperations.IgnoreFile.InfoExclude, Token);
        var exclude = await File.ReadAllBytesAsync(fx.PathOf(Path.Combine(".git", "info", "exclude")), Token);
        Assert.Equal("/z\n"u8.ToArray(), exclude[^3..]);

        // A line break would add a second pattern: refused, nothing written.
        await Assert.ThrowsAsync<GitOperationError>(() => ops.IgnoreAsync("a\n*", GitOperations.IgnoreFile.Gitignore, Token));
        Assert.Equal(withXY, await File.ReadAllBytesAsync(file, Token));
    }

    // A file named "#a*b " is escaped so git ignores only it, none of its look-alikes (Swift 320). NTFS forbids `*` and
    // trailing spaces, so those names run off Windows only; the legal look-alikes of "#a[b]" and "a;b" run everywhere.
    [Fact]
    public async Task IgnoreEscapesSpecialNames()
    {
        Assert.Equal(@"/\#a\*b\ ", GitOperations.IgnorePatternForFile("#a*b "));
        using var fx = await Repo.CreateAsync();
        Directory.CreateDirectory(fx.PathOf("sub"));
        List<string> names = ["#a[b]", "#ab", "x#a[b]", "sub/#a[b]", "a;b", "a;bc", "sub/a;b"];
        List<string> ignored = ["#a[b]", "a;b"];
        if (!OperatingSystem.IsWindows())
        {
            names.AddRange(["#a*b ", "#axb ", "#a*b", "#a*b  ", "x#a*b ", "sub/#a*b "]);
            ignored.Add("#a*b ");
        }

        foreach (var name in names)
        {
            await File.WriteAllBytesAsync(fx.PathOf(name), [], Token);
        }

        foreach (var name in ignored)
        {
            await fx.Ops.IgnoreAsync(GitOperations.IgnorePatternForFile(name), GitOperations.IgnoreFile.Gitignore, Token);
        }

        Assert.Equal(
            ignored.Order(StringComparer.Ordinal),
            (await fx.LinesAsync(["check-ignore", "--no-index", "--", .. names])).Order(StringComparer.Ordinal));
    }

    // Folder and extension patterns; the exclude file is the resolved one (a missing info folder is made), a linked
    // worktree's too (Swift 334).
    [Fact]
    public async Task IgnoreFolderExtensionAndExclude()
    {
        Assert.Equal("/build/out/", GitOperations.IgnorePatternForFolder("build/out"));
        Assert.Equal("*.log", GitOperations.IgnorePatternForExtension("log"));
        Assert.Equal(@"/\!x\?\[1]\\", GitOperations.IgnorePatternForFile(@"!x?[1]\"));

        using var fx = await Repo.CreateAsync();
        var info = fx.PathOf(Path.Combine(".git", "info"));
        var exclude = Path.Combine(info, "exclude");
        if (Directory.Exists(info))
        {
            Directory.Delete(info, recursive: true); // A missing info folder is made.
        }

        byte[]? ReadGitignore() => File.Exists(fx.PathOf(".gitignore")) ? File.ReadAllBytes(fx.PathOf(".gitignore")) : null;
        var gitignore = ReadGitignore();

        await fx.Ops.IgnoreAsync(GitOperations.IgnorePatternForExtension("tmp"), GitOperations.IgnoreFile.InfoExclude, Token);
        await fx.Ops.IgnoreAsync(GitOperations.IgnorePatternForFolder("out"), GitOperations.IgnoreFile.InfoExclude, Token);
        Assert.Equal("*.tmp\n/out/\n"u8.ToArray(), await File.ReadAllBytesAsync(exclude, Token));
        Assert.Equal(gitignore, ReadGitignore());
        // A cwd written with a trailing separator still resolves inside the repo.
        await fx.OpsIn(fx.Folder + Path.DirectorySeparatorChar)
            .IgnoreAsync("/trailing", GitOperations.IgnoreFile.InfoExclude, Token);
        Assert.Equal("*.tmp\n/out/\n/trailing\n"u8.ToArray(), await File.ReadAllBytesAsync(exclude, Token));
        foreach (var folder in new[] { "sub", "out", "sub/out" })
        {
            Directory.CreateDirectory(fx.PathOf(folder));
        }

        string[] names = ["a.tmp", "sub/b.tmp", "out/c", "sub/out/d", "keep.tmpx"];
        foreach (var name in names)
        {
            await File.WriteAllBytesAsync(fx.PathOf(name), [], Token);
        }

        Assert.Equal(["a.tmp", "sub/b.tmp", "out/c"], await fx.LinesAsync(["check-ignore", "--no-index", "--", .. names]));

        // The linked worktree graph-wt shares the main repo's info/exclude.
        await fx.OpsIn(fx.Copy.Repo("graph-wt")).IgnoreAsync("/wt-only", GitOperations.IgnoreFile.InfoExclude, Token);
        Assert.Equal("*.tmp\n/out/\n/trailing\n/wt-only\n"u8.ToArray(), await File.ReadAllBytesAsync(exclude, Token));
    }

    // A symlinked .gitignore (dangling too) or info folder is refused and left untouched (Swift 373); skipped where
    // Windows refuses to make a link.
    [Fact]
    public async Task IgnoreRefusesSymlinks()
    {
        using var fx = await Repo.CreateAsync();
        var outside = Path.Combine(fx.Copy.Folder, "outside.txt");
        await File.WriteAllTextAsync(outside, "keep\n", Token);
        var link = fx.PathOf(".gitignore");
        File.Delete(link);
        try
        {
            File.CreateSymbolicLink(link, outside);
        }
        catch (Exception error) when (OperatingSystem.IsWindows() && error is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"{SymlinkSkip}: {error.Message}");
        }

        await Assert.ThrowsAsync<UndoError>(() => fx.Ops.IgnoreAsync("/x", GitOperations.IgnoreFile.Gitignore, Token));
        Assert.Equal(outside, new FileInfo(link).LinkTarget);
        Assert.Equal("keep\n", await File.ReadAllTextAsync(outside, Token));
        File.Delete(outside);
        await Assert.ThrowsAsync<UndoError>(() => fx.Ops.IgnoreAsync("/x", GitOperations.IgnoreFile.Gitignore, Token));
        Assert.False(File.Exists(outside));
        Assert.Equal(outside, new FileInfo(link).LinkTarget);

        var info = fx.PathOf(Path.Combine(".git", "info"));
        if (Directory.Exists(info))
        {
            Directory.Delete(info, recursive: true);
        }

        var elsewhere = Path.Combine(fx.Copy.Folder, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        Directory.CreateSymbolicLink(info, elsewhere);
        await Assert.ThrowsAsync<UndoError>(() => fx.Ops.IgnoreAsync("/x", GitOperations.IgnoreFile.InfoExclude, Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
    }

    // A path below a folder link is refused before git runs (security: Git for Windows takes a junction for a plain
    // folder, lists its files as untracked, and `clean -- junc/keep.txt` deleted the file outside the worktree). On
    // Windows the link is a junction to a folder outside the repo (made without admin rights), the real guard; elsewhere
    // a folder symlink. The pathless discard of everything still runs: it removes the link only, keeps the outside file,
    // and (on Windows, where git lists the junction's file) records no undo entry.
    [Fact]
    public async Task PathsBelowAFolderLinkAreRefused()
    {
        using var fx = await Repo.CreateAsync();
        var outside = Path.Combine(fx.Copy.Folder, "outside");
        Directory.CreateDirectory(outside);
        var keep = Path.Combine(outside, "keep.txt");
        await File.WriteAllTextAsync(keep, "keep\n", Token);
        Fixtures.MakeFolderLink(fx.PathOf("junc"), outside);
        var journal = new UndoJournal(Path.Combine(fx.Copy.Folder, "state", "undo", "graph.json"));
        var ops = new GitOperations(
            fx.Copy.Runner, fx.Folder, GitInvocation.Environment(null, fx.Copy.Base, GitInvocation.Access.Write), journal);
        var index = await fx.GitAsync("write-tree");
        var refused = new GitOperationError(GitOperationErrorKind.PathInsideLink, "junc/keep.txt");

        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(() => ops.RemoveUntrackedAsync(["junc/keep.txt"], Token)));
        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(() => ops.DiscardAsync(["junc/keep.txt"], Token)));
        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(() => ops.StageAsync(["junc/keep.txt"], Token)));
        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(() => ops.UnstageAsync(["junc/keep.txt"], Token)));
        // Git folds `x/..` before looking, whether `x` exists or is a file: refused, as any `..` or empty component.
        foreach (var folded in new[] { "sub/../junc/keep.txt", "README.md/../junc/keep.txt", "junc//keep.txt", "../x" })
        {
            Assert.Equal(
                new GitOperationError(GitOperationErrorKind.PathInsideLink, folded),
                await Assert.ThrowsAsync<GitOperationError>(() => ops.RemoveUntrackedAsync([folded], Token)));
        }

        if (OperatingSystem.IsWindows())
        {
            // `\` separates folders there too.
            Assert.Equal(
                new GitOperationError(GitOperationErrorKind.PathInsideLink, @"sub\..\junc\keep.txt"),
                await Assert.ThrowsAsync<GitOperationError>(() => ops.RemoveUntrackedAsync([@"sub\..\junc\keep.txt"], Token)));
        }

        Assert.Equal("keep\n", await File.ReadAllTextAsync(keep, Token));
        Assert.Equal(index, await fx.GitAsync("write-tree"));
        Assert.Null(journal.Load().NextUndo);

        await ops.DiscardAllAsync(includingUntracked: true, Token);
        Assert.Equal(RepoPath.EntryKind.Missing, RepoPath.Lstat(fx.PathOf("junc")));
        Assert.Equal("keep\n", await File.ReadAllTextAsync(keep, Token));
        if (OperatingSystem.IsWindows())
        {
            // The junction's file cannot be recorded (it lies below a link): the discard runs without an entry.
            Assert.Null(journal.Load().NextUndo);
        }
    }

    // A tracked folder replaced by a link to an outside folder (Git for Windows then shows its files as modified, and
    // `restore .` or `reset --hard` overwrote the outside file, VM-confirmed): both pathless discards are refused
    // before git writes anything, and the outside file keeps its content. A junction on Windows, the real guard; a
    // folder symlink elsewhere, where git sees the tracked file as deleted and the guard refuses just the same.
    [Fact]
    public async Task PathlessDiscardsRefuseATrackedFolderReplacedByALink()
    {
        using var fx = await Repo.CreateAsync();
        Directory.CreateDirectory(fx.PathOf("d"));
        await File.WriteAllTextAsync(fx.PathOf("d/x"), "TRACKED\n", Token);
        await fx.GitAsync("add", "--", "d/x");
        await fx.GitAsync("commit", "-q", "-m", "Add d/x", "--", "d/x");
        Directory.Delete(fx.PathOf("d"), recursive: true);
        var outside = Path.Combine(fx.Copy.Folder, "outside-d");
        Directory.CreateDirectory(outside);
        var file = Path.Combine(outside, "x");
        await File.WriteAllTextAsync(file, "OUTSIDE\n", Token);
        Fixtures.MakeFolderLink(fx.PathOf("d"), outside);
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var refused = new GitOperationError(GitOperationErrorKind.PathInsideLink, "d/x");

        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.DiscardAllUnstagedAsync(Token)));
        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.DiscardAllAsync(includingUntracked: true, Token)));
        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.DiscardAsync(["d/x"], Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(file, Token));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(fx.PathOf("d")));
    }

    // A multi-line message whose body holds a bidi control comes back byte for byte through an edit of HEAD's message
    // (regression, review r1 Critical: the model keeps raw text; only the UI sanitizes it).
    [Fact]
    public async Task EditHeadMessageKeepsBidiBodyBytes()
    {
        using var fx = await Repo.CreateAsync();
        var head = await fx.GitAsync("rev-parse", "HEAD");
        const string message = "Edited subject\n\nFirst body line \u202Eevil\u202C here\n  indented second line\n";

        await fx.Ops.EditHeadMessageAsync(head, message, ct: Token);
        var body = (await fx.Copy.Runner.RunAsync(["log", "-1", "--format=%B"], fx.Folder, fx.Copy.Base, ct: Token)).Stdout;
        Assert.Equal(Encoding.UTF8.GetBytes(message + "\n"), body);
    }

    // `stash push -u` is refused before git runs when an untracked junction lists a file outside the worktree (security:
    // the push would stash it and `clean` would delete it there), also from a subfolder the junction is not in; the
    // file, the junction and the stash list stay. Windows only: elsewhere git lists a folder symlink as one file and
    // stashes the link itself.
    [Theory]
    [InlineData(null)]
    [InlineData("src")]
    public async Task StashPushRefusesAnUntrackedJunction(string? folder)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Git for Windows lists the files below a folder link.");
        using var fx = await Repo.CreateAsync();
        var keep = await LinkOutsideAsync(fx, "junc", "keep.txt");
        var ops = folder is null ? fx.Ops : fx.OpsIn(fx.PathOf(folder));
        var stashes = await fx.GitAsync("stash", "list", "--format=%H");
        var status = await fx.GitAsync("status", "--porcelain");

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, "junc/keep.txt"),
            await Assert.ThrowsAsync<GitOperationError>(() => ops.StashPushAsync("x", ct: Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(keep, Token));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(fx.PathOf("junc")));
        Assert.Equal(stashes, await fx.GitAsync("stash", "list", "--format=%H"));
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain"));
    }

    // A `stash push -u` is refused before git runs when a changed tracked file lies below a folder swapped for a link
    // (security: the push would reset it through the link); the outside file and the stash list stay. A junction on
    // Windows, a folder symlink elsewhere (where git sees the tracked file as deleted and the guard refuses just the
    // same).
    [Fact]
    public async Task StashPushRefusesATrackedFolderSwappedForALink()
    {
        using var fx = await Repo.CreateAsync();
        await CommitFileAsync(fx, "d/x");
        var x = await LinkOutsideAsync(fx, "d", "x");
        var stashes = await fx.GitAsync("stash", "list", "--format=%H");

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, "d/x"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.StashPushAsync(ct: Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(x, Token));
        Assert.Equal(stashes, await fx.GitAsync("stash", "list", "--format=%H"));
    }

    // A stash push of some paths is refused before git runs when a path lies below a folder link, or when a folder path
    // holds a changed tracked file or (Windows, where git lists a junction's files) an untracked file below one
    // (security); the outside files and the stash list stay.
    [Theory]
    [InlineData("junc/keep.txt", "junc/keep.txt")]
    [InlineData("d", "d/x")]
    [InlineData("junc", "junc/keep.txt")]
    public async Task StashPushOfPathsRefusesALink(string path, string refused)
    {
        Assert.SkipWhen(
            path == "junc" && !OperatingSystem.IsWindows(), "Only Git for Windows lists the files below a folder link.");
        using var fx = await Repo.CreateAsync();
        await CommitFileAsync(fx, "d/x");
        var keep = await LinkOutsideAsync(fx, "junc", "keep.txt");
        var x = await LinkOutsideAsync(fx, "d", "x");
        var stashes = await fx.GitAsync("stash", "list", "--format=%H");

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, refused),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.StashPushAsync(paths: [path], ct: Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(keep, Token));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(x, Token));
        Assert.Equal(stashes, await fx.GitAsync("stash", "list", "--format=%H"));
    }

    // An apply or pop of a stash whose tracked or untracked (`^3`) file lies below a folder swapped for a link since is
    // refused before git runs (security: it would write the file outside the worktree); the outside file and the stash
    // stay. A junction on Windows, a folder symlink elsewhere.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StashApplyRefusesFilesBelowALink(bool pop, bool untracked)
    {
        using var fx = await Repo.CreateAsync();
        await fx.GitAsync("reset", "-q", "--hard");
        await fx.GitAsync("clean", "-fdq");
        var path = untracked ? "u/y" : "d/x";
        if (untracked)
        {
            Directory.CreateDirectory(fx.PathOf("u"));
        }
        else
        {
            await CommitFileAsync(fx, path);
        }

        await File.WriteAllTextAsync(fx.PathOf(path), "STASHED\n", Token);
        await fx.GitAsync("stash", "push", "-q", "-u");
        var hash = (await fx.LinesAsync("stash", "list", "--format=%H"))[0];
        var outside = await LinkOutsideAsync(fx, path.Split('/')[0], path.Split('/')[1]);
        var stashes = await fx.GitAsync("stash", "list", "--format=%H");

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, path),
            await Assert.ThrowsAsync<GitOperationError>(() =>
                pop ? fx.Ops.StashPopAsync(hash, Token) : fx.Ops.StashApplyAsync(hash, Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(outside, Token));
        Assert.Equal(stashes, await fx.GitAsync("stash", "list", "--format=%H"));
    }

    // An apply or pop whose stashed file was renamed in the index since the stash's base (staged, not committed) into a
    // folder swapped for a link is refused before git runs: the merge follows the rename and would write the stash's
    // edit there, outside the worktree (security; the index-side listing, not a HEAD one). The outside file and the
    // stash stay. A junction on Windows, a folder symlink elsewhere.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StashApplyRefusesARenameIntoALink(bool pop)
    {
        using var fx = await Repo.CreateAsync();
        await fx.GitAsync("reset", "-q", "--hard");
        await fx.GitAsync("clean", "-fdq");
        await CommitFileAsync(fx, "d/x");
        await File.WriteAllTextAsync(fx.PathOf("d/x"), "STASHED\n", Token);
        await fx.GitAsync("stash", "push", "-q");
        var hash = (await fx.LinesAsync("stash", "list", "--format=%H"))[0];
        Directory.CreateDirectory(fx.PathOf("e"));
        await fx.GitAsync("mv", "d/x", "e/x");
        var outside = await LinkOutsideAsync(fx, "e", "x");
        var stashes = await fx.GitAsync("stash", "list", "--format=%H");

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, "e/x"),
            await Assert.ThrowsAsync<GitOperationError>(() =>
                pop ? fx.Ops.StashPopAsync(hash, Token) : fx.Ops.StashApplyAsync(hash, Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(outside, Token));
        Assert.Equal(stashes, await fx.GitAsync("stash", "list", "--format=%H"));
    }

    // Apply This File is refused before git runs when the path lies below a folder link, when a folder path holds a file
    // of the stash below one (its untracked `^3` files too, which the index lacks), or when it holds a tracked file the
    // stash lacks (`restore` without overlay would remove it) below one (security); the outside files stay. A junction
    // on Windows, a folder symlink elsewhere.
    [Theory]
    [InlineData("d/x", false, "d/x")]
    [InlineData("d", false, "d/x")]
    [InlineData("u", true, "u/y")]
    [InlineData("n", false, "n/z")]
    public async Task StashRestoreFileRefusesALink(string path, bool untracked, string refused)
    {
        using var fx = await Repo.CreateAsync();
        await CommitFileAsync(fx, "d/x");
        await File.WriteAllTextAsync(fx.PathOf("d/x"), "STASHED\n", Token);
        Directory.CreateDirectory(fx.PathOf("u"));
        await File.WriteAllTextAsync(fx.PathOf("u/y"), "STASHED\n", Token);
        await fx.GitAsync("stash", "push", "-q", "-u");
        var hash = (await fx.LinesAsync("stash", "list", "--format=%H"))[0];
        // Committed after the stash: its tree lacks n/z.
        await CommitFileAsync(fx, "n/z");
        string[] outside =
        [
            await LinkOutsideAsync(fx, "d", "x"), await LinkOutsideAsync(fx, "u", "y"), await LinkOutsideAsync(fx, "n", "z"),
        ];

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, refused),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.StashRestoreFileAsync(hash, path, untracked, Token)));
        foreach (var file in outside)
        {
            Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(file, Token));
        }
    }

    // Apply This File writes a tracked file, or an untracked one from `^3`, as the stash has it past the link guards,
    // and leaves the index (with a staged change) as it was.
    [Theory]
    [InlineData("d/x", false)]
    [InlineData("u/y", true)]
    public async Task StashRestoreFileWritesTheStashedFile(string path, bool untracked)
    {
        using var fx = await Repo.CreateAsync();
        await CommitFileAsync(fx, "d/x");
        await File.WriteAllTextAsync(fx.PathOf("d/x"), "STASHED\n", Token);
        Directory.CreateDirectory(fx.PathOf("u"));
        await File.WriteAllTextAsync(fx.PathOf("u/y"), "STASHED\n", Token);
        await fx.GitAsync("stash", "push", "-q", "-u");
        var hash = (await fx.LinesAsync("stash", "list", "--format=%H"))[0];
        await File.WriteAllTextAsync(fx.PathOf("README.md"), "staged\n", Token);
        await fx.GitAsync("add", "--", "README.md");
        var index = await fx.GitAsync("write-tree");

        await fx.Ops.StashRestoreFileAsync(hash, path, untracked, Token);
        Assert.Equal(
            await fx.GitAsync("rev-parse", $"{(untracked ? hash + "^3" : hash)}:{path}"),
            await fx.GitAsync("hash-object", "--", path));
        Assert.Equal(index, await fx.GitAsync("write-tree"));
    }

    // History operations (M4).

    // A conflicting merge stops with the conflicted paths in RepoState, and abort puts HEAD back (Swift 38; the conflict
    // editor's labels come with it in M7).
    [Fact]
    public async Task MergeConflictThenAbort()
    {
        using var fx = await Repo.CreateAsync("conflict");
        // The fixture is stopped in this same merge: abort it first, then merge again.
        await fx.Ops.AbortOperationAsync(RepoState.Operation.Merge, Token);
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
        var head = await fx.GitAsync("rev-parse", "HEAD");

        var error = await Assert.ThrowsAsync<GitError>(() => fx.Ops.MergeAsync("feature", ct: Token));
        Assert.Equal(GitErrorKind.Conflict, error.Kind);
        var merging = await fx.StateAsync();
        Assert.Equal(RepoState.Operation.Merge, merging.Operation);
        Assert.Equal(["add.txt", "gone.txt", "long.txt"], merging.ConflictedPaths.Order(StringComparer.Ordinal));

        await fx.Ops.AbortOperationAsync(RepoState.Operation.Merge, Token);
        var after = await fx.StateAsync();
        Assert.Equal(RepoState.Operation.None, after.Operation);
        Assert.Empty(after.ConflictedPaths);
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
    }

    // Reverting a merge with -m 1 undoes the merged branch's changes on top of HEAD; a parent below 1 is refused before
    // git runs (Swift 66).
    [Fact]
    public async Task RevertMergeWithMainline()
    {
        using var fx = await Repo.CreateAsync();
        // The fixture's index is dirty (staged and untracked WIP): revert refuses until it is stashed.
        await fx.Ops.StashPushAsync("before revert", ct: Token);
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var merge = await fx.GitAsync("rev-parse", "v1.0^{commit}");
        Assert.Equal(3, (await fx.GitAsync("rev-list", "--parents", "-n", "1", merge)).Split(' ').Length);

        await fx.Ops.RevertAsync(merge, mainline: 1, Token);
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD^"));
        Assert.Equal("Revert \"Merge branch 'develop'\"", await fx.GitAsync("log", "-1", "--format=%s"));
        // The develop side (config, feature, changelog) is gone (diff --quiet throws otherwise); main's later VERSION
        // commit stays.
        await fx.GitAsync("diff", "--quiet", $"{merge}^1", "HEAD", "--", "src/config.swift", "src/feature.swift", "CHANGELOG.md");
        Assert.Equal("1.0.1", await fx.GitAsync("show", "HEAD:VERSION"));

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.InvalidMainline, "0"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.RevertAsync(merge, mainline: 0, Token)));
        Assert.Equal("Revert \"Merge branch 'develop'\"", await fx.GitAsync("log", "-1", "--format=%s"));
    }

    // The rebase fixture swaps the sides: stage 2 holds the upstream (main), stage 3 the commit being replayed; abort
    // puts the branch back (Swift 160; the conflict editor's labels come with it in M7).
    [Fact]
    public async Task RebaseStopSwapsSides()
    {
        using var fx = await Repo.CreateAsync("conflict-rebase");
        var state = await fx.StateAsync();
        Assert.Equal(RepoState.Operation.Rebase, state.Operation);
        Assert.Equal(["add.txt", "gone.txt", "long.txt"], state.ConflictedPaths.Order(StringComparer.Ordinal));
        Assert.EndsWith(" Feature changes", await fx.GitAsync("log", "-1", "--format=%h %s", "feature"), StringComparison.Ordinal);
        Assert.Equal(await fx.GitAsync("show", "main:long.txt"), await fx.GitAsync("show", ":2:long.txt"));
        Assert.Equal(await fx.GitAsync("show", "feature:long.txt"), await fx.GitAsync("show", ":3:long.txt"));

        await fx.Ops.AbortOperationAsync(RepoState.Operation.Rebase, Token);
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
        Assert.Equal("feature", await fx.GitAsync("rev-parse", "--abbrev-ref", "HEAD"));
    }

    // Fast-forward moves a behind branch, refuses a diverged one and another worktree's, ff-merges HEAD's (the working
    // tree follows), and refuses option-like names (Swift 206).
    [Fact]
    public async Task FastForwardVariants()
    {
        using var fx = await Repo.CreateAsync();

        // feature is behind origin/feature by 1: it moves there, HEAD stays on main.
        await fx.Ops.FastForwardAsync("feature", "refs/remotes/origin/feature", Token);
        Assert.Equal(await fx.GitAsync("rev-parse", "origin/feature"), await fx.GitAsync("rev-parse", "feature"));
        Assert.Equal("main", await fx.GitAsync("rev-parse", "--abbrev-ref", "HEAD"));

        // develop is ahead of origin/develop: not a fast-forward.
        var develop = await fx.GitAsync("rev-parse", "develop");
        var diverged = await Assert.ThrowsAsync<GitError>(() =>
            fx.Ops.FastForwardAsync("develop", "refs/remotes/origin/develop", Token));
        Assert.Equal(GitErrorKind.NonFastForward, diverged.Kind);
        Assert.Equal(develop, await fx.GitAsync("rev-parse", "develop"));

        // wt is checked out in graph-wt: refused, unchanged.
        var wt = await fx.GitAsync("rev-parse", "wt");
        var next = await fx.GitAsync("commit-tree", "-p", "wt", "-m", "next", "wt^{tree}");
        await fx.GitAsync("update-ref", "refs/heads/wt-next", next);
        await Assert.ThrowsAnyAsync<Exception>(() => fx.Ops.FastForwardAsync("wt", "refs/heads/wt-next", Token));
        Assert.Equal(wt, await fx.GitAsync("rev-parse", "wt"));

        // The checked-out branch: merge --ff-only, the working tree follows.
        await fx.GitAsync("stash", "push", "-q", "-u");
        var main = await fx.GitAsync("rev-parse", "main");
        await fx.GitAsync("reset", "-q", "--hard", "main~1");
        await fx.Ops.FastForwardAsync("main", "refs/remotes/origin/main", Token);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "main"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.InvalidBranchName, "-x"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.FastForwardAsync("-x", "refs/heads/main", Token)));
        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.InvalidBranchName, "+refs/heads/main"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.FastForwardAsync("feature", "+refs/heads/main", Token)));
    }

    // Merge modes pass --ff, --no-ff or --ff-only; IsAncestorAsync tells ancestors and throws on an unknown revision
    // (Swift 248).
    [Fact]
    public async Task MergeModes()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        var @base = await fx.GitAsync("rev-parse", "HEAD");
        await fx.GitAsync("switch", "-q", "-c", "ahead");
        var ahead = await CommitTextAsync(fx, "ahead.txt", "ahead\n");
        await fx.GitAsync("switch", "-q", "main");

        // --ff: HEAD moves to the tip, no new commit.
        await fx.Ops.MergeAsync("ahead", GitOperations.MergeMode.FastForward, Token);
        Assert.Equal(ahead, await fx.GitAsync("rev-parse", "HEAD"));

        // --no-ff on a fast-forwardable branch: a two-parent merge commit.
        await fx.GitAsync("reset", "-q", "--hard", @base);
        await fx.Ops.MergeAsync("ahead", GitOperations.MergeMode.NoFastForward, Token);
        Assert.Equal($"{@base}\n{ahead}", await fx.GitAsync("rev-parse", "HEAD^1", "HEAD^2"));
        Assert.Equal("Merge branch 'ahead' into main", await fx.GitAsync("log", "-1", "--format=%s"));

        // --ff-only on a diverged branch: refused, HEAD unchanged.
        await fx.GitAsync("reset", "-q", "--hard", @base);
        await fx.GitAsync("commit", "-q", "--allow-empty", "-m", "local");
        var local = await fx.GitAsync("rev-parse", "HEAD");
        var error = await Assert.ThrowsAsync<GitError>(() =>
            fx.Ops.MergeAsync("ahead", GitOperations.MergeMode.FastForwardOnly, Token));
        Assert.Equal(GitErrorKind.NonFastForward, error.Kind);
        Assert.Equal(local, await fx.GitAsync("rev-parse", "HEAD"));

        // Unrelated histories: git's own refusal, not the guard's listing failing first (regression: `HEAD...<rev>`
        // has no merge base).
        var orphan = await fx.GitAsync("commit-tree", "-m", "orphan", "HEAD^{tree}");
        var unrelated = await Assert.ThrowsAsync<GitError>(() => fx.Ops.MergeAsync(orphan, ct: Token));
        Assert.Contains("refusing to merge unrelated histories", unrelated.StderrTail, StringComparison.Ordinal);
        Assert.Equal(local, await fx.GitAsync("rev-parse", "HEAD"));

        Assert.True(await fx.Ops.IsAncestorAsync(@base, "ahead", Token));
        Assert.False(await fx.Ops.IsAncestorAsync("ahead", "main", Token));
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.IsAncestorAsync("no-such-rev", "main", Token));
    }

    // Security: every history operation is refused before git runs when a file it writes lies below a folder link (a
    // junction on Windows, which Git for Windows takes for a plain folder, so git would write, overwrite or delete the
    // file it points at; a folder symlink elsewhere). The link `j` is untracked (HEAD has no `j`) unless said otherwise;
    // in every case the outside file, the link, HEAD, the status and the operation in progress stay.

    // A checkout, clean or carrying the changes, of a branch that adds j/x.
    [Theory]
    [InlineData(GitOperations.AutostashMode.None)]
    [InlineData(GitOperations.AutostashMode.Carry)]
    public async Task CheckoutRefusesIncomingFilesBelowALink(GitOperations.AutostashMode mode)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await BranchAddingAsync(fx, "incoming", "j/x");
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fx.Ops.CheckoutAsync("incoming", mode, Token));
    }

    // A carried checkout (of a branch, a new branch or a commit) of a branch that leaves `d` alone, with the tracked
    // d/x changed by its folder swapped for a link (the checkout carries it along; only the changed-files listing names
    // it; regression: create-and-checkout and the commit checkout did not list it).
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CarriedCheckoutRefusesAChangedFileBelowALink(int variant)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await CommitTextAsync(fx, "d/x", "TRACKED\n");
        await BranchAddingAsync(fx, "incoming", "other.txt");
        var incoming = await fx.GitAsync("rev-parse", "incoming");
        var outside = await LinkOutsideAsync(fx, "d", "x");

        await AssertRefusedAsync(fx, "d/x", outside, () => variant switch
        {
            0 => fx.Ops.CheckoutAsync("incoming", GitOperations.AutostashMode.Carry, Token),
            1 => fx.Ops.CreateBranchAsync("fresh", "incoming", checkout: true, Token),
            _ => fx.Ops.CheckoutCommitAsync(incoming, Token),
        });
    }

    // A merge, or a fast-forward of the checked-out branch, to a branch that adds j/x.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergeAndFastForwardRefuseIncomingFilesBelowALink(bool fastForward)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await BranchAddingAsync(fx, "incoming", "j/x");
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fastForward
            ? fx.Ops.FastForwardAsync("main", "refs/heads/incoming", Token)
            : fx.Ops.MergeAsync("incoming", ct: Token));
    }

    // A cherry-pick of a commit that adds j/x, or a revert of one that removed it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CherryPickAndRevertRefuseFilesBelowALink(bool revert)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        string commit;
        if (revert)
        {
            await CommitTextAsync(fx, "j/x", "TRACKED\n");
            commit = await RemoveFileAsync(fx, "j/x");
        }
        else
        {
            await BranchAddingAsync(fx, "incoming", "j/x");
            commit = await fx.GitAsync("rev-parse", "incoming");
        }

        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => revert
            ? fx.Ops.RevertAsync(commit, ct: Token)
            : fx.Ops.CherryPickAsync([commit], ct: Token));
    }

    // A cherry-pick, or a merge, of a commit that changes old/A, which HEAD renamed to d/B (regression: the rename
    // detection writes d/B, which neither `<c>^1 <c>` nor `HEAD...<rev>` lists; only `HEAD <c>` does).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CherryPickAndMergeRefuseARenameOnOurSideIntoALink(bool merge)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await CommitTextAsync(fx, "old/A", "one\ntwo\nthree\nfour\nfive\n");
        await fx.GitAsync("switch", "-q", "-c", "other");
        var commit = await CommitTextAsync(fx, "old/A", "one\ntwo\nTHREE\nfour\nfive\n");
        await fx.GitAsync("switch", "-q", "main");
        Directory.CreateDirectory(fx.PathOf("d"));
        await fx.GitAsync("mv", "--", "old/A", "d/B");
        await fx.GitAsync("commit", "-q", "-m", "Rename old/A to d/B");
        var outside = await LinkOutsideAsync(fx, "d", "B");

        await AssertRefusedAsync(fx, "d/B", outside, () => merge
            ? fx.Ops.MergeAsync("other", ct: Token)
            : fx.Ops.CherryPickAsync([commit], ct: Token));
    }

    // A rebase onto main, where main adds j/x (the checkout of onto) or where the branch replays a commit that adds j/x
    // and a later one that removes it (regression: neither `<merge-base> HEAD` nor `HEAD main` lists it, but the replay
    // writes it in between; only the union of every replayed commit's files does).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebaseOntoRefusesFilesBelowALink(bool replayed)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "-c", "topic");
        if (replayed)
        {
            await CommitTextAsync(fx, "j/x", "TRACKED\n");
            await RemoveFileAsync(fx, "j/x");
        }

        await CommitTextAsync(fx, "topic.txt", "topic\n");
        await fx.GitAsync("switch", "-q", "main");
        await CommitTextAsync(fx, replayed ? "main.txt" : "j/x", "TRACKED\n");
        await fx.GitAsync("switch", "-q", "topic");
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fx.Ops.RebaseAsync("main", ct: Token));
    }

    // A hard reset to a commit that has j/x.
    [Fact]
    public async Task HardResetRefusesFilesBelowALink()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await CommitTextAsync(fx, "j/x", "TRACKED\n");
        await RemoveFileAsync(fx, "j/x");
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fx.Ops.ResetAsync("HEAD~1", GitOperations.ResetMode.Hard, Token));
    }

    // A reset chosen for one branch is refused when HEAD moved to another before the write (a checkout ran first): nothing
    // changes; with HEAD still as expected it resets.
    [Fact]
    public async Task ResetRefusesWhenHeadMoved()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("branch", "other");
        await CommitTextAsync(fx, "README.md", "main\n");
        await fx.GitAsync("switch", "-q", "other");
        var head = (await fx.GitAsync("rev-parse", "HEAD")).Trim();

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.HeadMoved, "refs/heads/main"),
            await Assert.ThrowsAsync<GitOperationError>(() =>
                fx.Ops.ResetAsync("HEAD~1", GitOperations.ResetMode.Hard, "refs/heads/main", Token)));
        Assert.Equal(head, (await fx.GitAsync("rev-parse", "HEAD")).Trim());

        await fx.Ops.ResetAsync("HEAD~1", GitOperations.ResetMode.Soft, "refs/heads/other", Token);
        Assert.NotEqual(head, (await fx.GitAsync("rev-parse", "HEAD")).Trim());
    }

    // The continue of a cherry-pick sequence stopped on its first commit, whose next commit adds j/x.
    [Fact]
    public async Task ContinueOfACherryPickSequenceRefusesFilesBelowALink()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "-c", "picks");
        var first = await CommitTextAsync(fx, "README.md", "picks\n");
        var second = await CommitTextAsync(fx, "j/x", "TRACKED\n");
        await fx.GitAsync("switch", "-q", "main");
        await CommitTextAsync(fx, "README.md", "main\n");
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.CherryPickAsync([first, second], ct: Token));
        Assert.Equal(RepoState.Operation.CherryPick, (await fx.StateAsync()).Operation);
        await File.WriteAllTextAsync(fx.PathOf("README.md"), "resolved\n", Token);
        await fx.GitAsync("add", "--", "README.md");
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fx.Ops.ContinueOperationAsync(RepoState.Operation.CherryPick, Token));
    }

    // The continue of a rebase stopped on its first commit, whose next commits add j/x and remove it again (regression:
    // neither `HEAD <orig-head>` nor `<onto>..<orig-head>` as a net diff lists it; the union of the commits does).
    [Fact]
    public async Task ContinueOfARebaseRefusesFilesBelowALink()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "-c", "topic");
        await CommitTextAsync(fx, "README.md", "topic\n");
        await CommitTextAsync(fx, "j/x", "TRACKED\n");
        await RemoveFileAsync(fx, "j/x");
        await fx.GitAsync("switch", "-q", "main");
        await CommitTextAsync(fx, "README.md", "main\n");
        await fx.GitAsync("switch", "-q", "topic");
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.RebaseAsync("main", ct: Token));
        Assert.Equal(RepoState.Operation.Rebase, (await fx.StateAsync()).Operation);
        await File.WriteAllTextAsync(fx.PathOf("README.md"), "resolved\n", Token);
        await fx.GitAsync("add", "--", "README.md");
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fx.Ops.ContinueOperationAsync(RepoState.Operation.Rebase, Token));
    }

    // The continue or abort of a rebase begun with `--autostash` that stashed a staged new j/x, stopped on a conflict,
    // then j made a link (both put the auto-stash back; regression: no listing named its files).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinueAndAbortOfARebaseRefuseItsAutostashBelowALink(bool abort)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "-c", "topic");
        await CommitTextAsync(fx, "README.md", "topic\n");
        await fx.GitAsync("switch", "-q", "main");
        await CommitTextAsync(fx, "README.md", "main\n");
        await fx.GitAsync("switch", "-q", "topic");
        Directory.CreateDirectory(fx.PathOf("j"));
        await File.WriteAllTextAsync(fx.PathOf("j/x"), "STASHED\n", Token);
        await fx.GitAsync("add", "--", "j/x");
        await Assert.ThrowsAsync<GitError>(() => fx.GitAsync("rebase", "--autostash", "main"));
        Assert.Equal(RepoState.Operation.Rebase, (await fx.StateAsync()).Operation);
        await File.WriteAllTextAsync(fx.PathOf("README.md"), "resolved\n", Token);
        await fx.GitAsync("add", "--", "README.md");
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => abort
            ? fx.Ops.AbortOperationAsync(RepoState.Operation.Rebase, Token)
            : fx.Ops.ContinueOperationAsync(RepoState.Operation.Rebase, Token));
    }

    // A plain commit that concludes a merge begun in a terminal with `--autostash`, which stashed a staged new j/x and
    // stopped on a conflict, then j made a link (git's commit puts MERGE_AUTOSTASH back; regression: no listing named
    // its files).
    [Fact]
    public async Task CommitConcludingAMergeRefusesItsAutostashBelowALink()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "-c", "topic");
        await CommitTextAsync(fx, "README.md", "topic\n");
        await fx.GitAsync("switch", "-q", "main");
        await CommitTextAsync(fx, "README.md", "main\n");
        Directory.CreateDirectory(fx.PathOf("j"));
        await File.WriteAllTextAsync(fx.PathOf("j/x"), "STASHED\n", Token);
        await fx.GitAsync("add", "--", "j/x");
        await Assert.ThrowsAsync<GitError>(() => fx.GitAsync("merge", "--autostash", "topic"));
        Assert.Equal(RepoState.Operation.Merge, (await fx.StateAsync()).Operation);
        await File.WriteAllTextAsync(fx.PathOf("README.md"), "resolved\n", Token);
        await fx.GitAsync("add", "--", "README.md");
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fx.Ops.CommitAsync("Merge topic", ct: Token));
    }

    // Our side renamed old/sub/ to d/sub/, the other side added old/sub/new2 and old/sub/deep/new, and d/sub/deep is a
    // link to a folder outside. Even at git's default (`merge.directoryRenames=conflict`), a merge, cherry-pick or stash
    // apply would move both files into d/sub/ and write d/sub/deep/new, a path no listing names (through the link on
    // Windows; a refusal of the untracked link elsewhere). Directory renames are off: each runs, both files stay below
    // old/sub/, and the outside folder keeps only its own file.
    [Theory]
    [InlineData("merge")]
    [InlineData("cherry-pick")]
    [InlineData("stash apply")]
    public async Task FileAddedInAFolderOurSideRenamedStaysWhereItWas(string operation)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await CommitTextAsync(fx, "old/sub/a", "aaaa\n");
        var @base = await CommitTextAsync(fx, "old/sub/b", "bbbb\n");
        await fx.GitAsync("switch", "-q", "-c", "other");
        Directory.CreateDirectory(fx.PathOf("old/sub/deep"));
        await File.WriteAllTextAsync(fx.PathOf("old/sub/new2"), "new2\n", Token);
        await File.WriteAllTextAsync(fx.PathOf("old/sub/deep/new"), "new\n", Token);
        await fx.GitAsync("add", "--", "old/sub/new2", "old/sub/deep/new");
        string? stash = null;
        if (operation == "stash apply")
        {
            await fx.GitAsync("stash", "push", "-q");
            stash = await fx.GitAsync("rev-parse", "refs/stash");
        }
        else
        {
            await fx.GitAsync("commit", "-q", "-m", "Add below old/sub");
        }

        await fx.GitAsync("switch", "-q", "main");
        Assert.Equal(@base, await fx.GitAsync("rev-parse", "HEAD"));
        Directory.CreateDirectory(fx.PathOf("d"));
        await fx.GitAsync("mv", "old/sub", "d/sub");
        await fx.GitAsync("commit", "-q", "-m", "Rename old/sub to d/sub");
        var outside = Path.Combine(fx.Copy.Folder, "outside-deep");
        Directory.CreateDirectory(outside);
        await File.WriteAllTextAsync(Path.Combine(outside, "seed"), "OUTSIDE\n", Token);
        Fixtures.MakeFolderLink(Path.Combine(fx.Folder, "d", "sub", "deep"), outside);

        switch (operation)
        {
            case "merge":
                await fx.Ops.MergeAsync("other", ct: Token);
                break;
            case "cherry-pick":
                await fx.Ops.CherryPickAsync(["other"], ct: Token);
                break;
            default:
                Assert.True((await fx.Ops.StashApplyAsync(stash!, Token)).Applied);
                break;
        }

        Assert.Equal(["seed"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName));
        Assert.Equal("new2\n", await File.ReadAllTextAsync(fx.PathOf("old/sub/new2"), Token));
        Assert.Equal("new\n", await File.ReadAllTextAsync(fx.PathOf("old/sub/deep/new"), Token));
        Assert.False(File.Exists(fx.PathOf("d/sub/new2")));
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
    }

    // A merge or rebase never lets git auto-stash from config (`merge.autoStash`, `rebase.autoStash`): git's stash,
    // apply and reset of the changes are outside the listings, so git refuses the dirty tree and nothing is stashed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MergeAndRebaseIgnoreAutostashConfig(bool rebase)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("config", "rebase.autoStash", "true");
        await fx.GitAsync("config", "merge.autoStash", "true");
        await fx.GitAsync("switch", "-q", "-c", "topic");
        await CommitTextAsync(fx, "README.md", "topic\n");
        await fx.GitAsync("switch", "-q", "main");
        await CommitTextAsync(fx, "other.txt", "main\n");
        if (rebase)
        {
            await fx.GitAsync("switch", "-q", "topic");
        }

        // Rebase: topic onto main with README.md changed; merge: topic (which changes README.md) into main.
        await File.WriteAllTextAsync(fx.PathOf("README.md"), "dirty\n", Token);
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var stash = await fx.GitAsync("rev-parse", "refs/stash");

        await Assert.ThrowsAsync<GitError>(() => rebase
            ? fx.Ops.RebaseAsync("main", ct: Token)
            : fx.Ops.MergeAsync("topic", ct: Token));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(stash, await fx.GitAsync("rev-parse", "refs/stash"));
        Assert.Equal("dirty\n", await File.ReadAllTextAsync(fx.PathOf("README.md"), Token));
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
    }

    // The abort of a stopped merge (no ORIG_HEAD) that staged j/x, its folder then swapped for a link (the abort resets
    // the staged file); with the link gone, the abort runs without ORIG_HEAD.
    [Fact]
    public async Task AbortOfAMergeRefusesFilesBelowALink()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "-c", "other");
        await CommitTextAsync(fx, "README.md", "other\n");
        await CommitTextAsync(fx, "j/x", "TRACKED\n");
        await fx.GitAsync("switch", "-q", "main");
        var main = await CommitTextAsync(fx, "README.md", "main\n");
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.MergeAsync("other", ct: Token));
        Assert.Equal(RepoState.Operation.Merge, (await fx.StateAsync()).Operation);
        await DropOrigHeadAsync(fx);
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fx.Ops.AbortOperationAsync(RepoState.Operation.Merge, Token));
        await AssertAbortRunsAsync(fx, RepoState.Operation.Merge, outside, main);
    }

    // The abort of a stopped rebase (no ORIG_HEAD) whose original branch has j/x (the abort checks it out again); with
    // the link gone, the abort runs without ORIG_HEAD.
    [Fact]
    public async Task AbortOfARebaseRefusesFilesBelowALink()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "-c", "topic");
        await CommitTextAsync(fx, "README.md", "topic\n");
        var topic = await CommitTextAsync(fx, "j/x", "TRACKED\n");
        await fx.GitAsync("switch", "-q", "main");
        await CommitTextAsync(fx, "README.md", "main\n");
        await fx.GitAsync("switch", "-q", "topic");
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.RebaseAsync("main", ct: Token));
        Assert.Equal(RepoState.Operation.Rebase, (await fx.StateAsync()).Operation);
        await DropOrigHeadAsync(fx);
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fx.Ops.AbortOperationAsync(RepoState.Operation.Rebase, Token));
        await AssertAbortRunsAsync(fx, RepoState.Operation.Rebase, outside, topic);
        Assert.Equal("refs/heads/topic", await fx.GitAsync("symbolic-ref", "HEAD"));
        Assert.Equal("TRACKED\n", await File.ReadAllTextAsync(fx.PathOf("j/x"), Token));
    }

    // The abort of a cherry-pick sequence (no ORIG_HEAD) whose first pick removed j/x and whose second stopped (the
    // abort resets to `sequencer/head`, which has it); with the link gone, the abort runs without ORIG_HEAD.
    [Fact]
    public async Task AbortOfACherryPickSequenceRefusesFilesBelowALink()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await CommitTextAsync(fx, "j/x", "TRACKED\n");
        await fx.GitAsync("switch", "-q", "-c", "picks");
        var first = await RemoveFileAsync(fx, "j/x");
        var second = await CommitTextAsync(fx, "README.md", "picks\n");
        await fx.GitAsync("switch", "-q", "main");
        var main = await CommitTextAsync(fx, "README.md", "main\n");
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.CherryPickAsync([first, second], ct: Token));
        Assert.Equal(RepoState.Operation.CherryPick, (await fx.StateAsync()).Operation);
        Assert.Equal(RepoPath.EntryKind.Missing, RepoPath.Lstat(fx.PathOf("j")));
        await DropOrigHeadAsync(fx);
        var outside = await LinkOutsideAsync(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fx.Ops.AbortOperationAsync(RepoState.Operation.CherryPick, Token));
        await AssertAbortRunsAsync(fx, RepoState.Operation.CherryPick, outside, main);
        Assert.Equal("TRACKED\n", await File.ReadAllTextAsync(fx.PathOf("j/x"), Token));
    }

    // The abort of a stopped `git am` with no ORIG_HEAD is refused before git runs (git would reset the index and files
    // to the empty tree and delete the branch); the branch, HEAD, the files and the stopped am stay.
    [Fact]
    public async Task AbortOfAnAmWithoutOrigHeadIsRefused()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        var patched = await CommitTextAsync(fx, "README.md", "patch\n");
        var patch = Path.Combine(fx.Copy.Folder, "0001.patch");
        await File.WriteAllTextAsync(patch, await fx.GitAsync("format-patch", "-1", "--stdout", patched) + "\n", Token);
        await fx.GitAsync("reset", "-q", "--hard", "HEAD~1");
        var main = await CommitTextAsync(fx, "README.md", "main\n");
        await Assert.ThrowsAsync<GitError>(() => fx.GitAsync("am", patch));
        Assert.Equal(RepoState.Operation.Am, (await fx.StateAsync()).Operation);
        await DropOrigHeadAsync(fx);
        var files = await fx.GitAsync("ls-files");

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.Unsupported, "aborting git am without ORIG_HEAD"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.AbortOperationAsync(RepoState.Operation.Am, Token)));
        Assert.Equal(main, await fx.GitAsync("rev-parse", "refs/heads/main"));
        Assert.Equal("refs/heads/main", await fx.GitAsync("symbolic-ref", "HEAD"));
        Assert.Equal(files, await fx.GitAsync("ls-files"));
        Assert.Equal("main\n", await File.ReadAllTextAsync(fx.PathOf("README.md"), Token));
        Assert.Equal(RepoState.Operation.Am, (await fx.StateAsync()).Operation);
    }

    /// <summary>Runs <paramref name="operation"/>, which must be refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> for <paramref name="path"/>, and checks that the outside file
    /// <paramref name="outside"/>, the link, HEAD, the status and the operation in progress stayed.</summary>
    private static async Task AssertRefusedAsync(Repo fx, string path, string outside, Func<Task> operation)
    {
        var head = await fx.GitAsync("rev-parse", "HEAD", "--symbolic-full-name", "HEAD");
        var status = await fx.GitAsync("status", "--porcelain");
        var state = await fx.StateAsync();
        var link = fx.PathOf(path.Split('/')[0]);

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, path),
            await Assert.ThrowsAsync<GitOperationError>(operation));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(outside, Token));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD", "--symbolic-full-name", "HEAD"));
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain"));
        Assert.Equal(state.Operation, (await fx.StateAsync()).Operation);
    }

    /// <summary>Removes the link <c>j</c> (not the folder it points at) and aborts <paramref name="operation"/>, which
    /// must end it with HEAD at <paramref name="head"/>; <paramref name="outside"/> keeps its content.</summary>
    private static async Task AssertAbortRunsAsync(Repo fx, RepoState.Operation operation, string outside, string head)
    {
        Directory.Delete(fx.PathOf("j"));
        await fx.Ops.AbortOperationAsync(operation, Token);
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(outside, Token));
    }

    /// <summary>Deletes ORIG_HEAD (git writes it on merge and rebase), so the abort runs without it.</summary>
    private static async Task DropOrigHeadAsync(Repo fx)
    {
        File.Delete(fx.PathOf(Path.Combine(".git", "ORIG_HEAD")));
        Assert.False(await fx.ResolvesAsync("ORIG_HEAD"));
    }

    /// <summary>Creates <paramref name="branch"/> from main with one commit adding <paramref name="path"/>
    /// ("TRACKED\n"), and switches back to main.</summary>
    private static async Task BranchAddingAsync(Repo fx, string branch, string path)
    {
        await fx.GitAsync("switch", "-q", "-c", branch);
        await CommitTextAsync(fx, path, "TRACKED\n");
        await fx.GitAsync("switch", "-q", "main");
    }

    /// <summary>Writes <paramref name="text"/> to <paramref name="path"/>, commits only it and returns the commit.</summary>
    private static async Task<string> CommitTextAsync(Repo fx, string path, string text)
    {
        if (Path.GetDirectoryName(path) is { Length: > 0 } folder)
        {
            Directory.CreateDirectory(fx.PathOf(folder));
        }

        await File.WriteAllTextAsync(fx.PathOf(path), text, Token);
        await fx.GitAsync("add", "--", path);
        await fx.GitAsync("commit", "-q", "-m", $"Write {path}", "--", path);
        return await fx.GitAsync("rev-parse", "HEAD");
    }

    /// <summary>Removes <paramref name="path"/> in a commit and returns the commit.</summary>
    private static async Task<string> RemoveFileAsync(Repo fx, string path)
    {
        await fx.GitAsync("rm", "-q", "--", path);
        await fx.GitAsync("commit", "-q", "-m", $"Remove {path}");
        return await fx.GitAsync("rev-parse", "HEAD");
    }

    /// <summary>Commits <paramref name="path"/> (<c>folder/file</c>) holding "TRACKED\n", only it.</summary>
    private static async Task CommitFileAsync(Repo fx, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(fx.PathOf(path))!);
        await File.WriteAllTextAsync(fx.PathOf(path), "TRACKED\n", Token);
        await fx.GitAsync("add", "--", path);
        await fx.GitAsync("commit", "-q", "-m", $"Add {path}", "--", path);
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
