// Key feature and security tests for the M3 writes, each on a private copy of the `graph` fixture with the hermetic
// environment: an option-like revision or path never becomes an option (an edit of HEAD's message takes object ids
// only, a stage takes `--all` as a path); the file named `-rf` stages and unstages as a path; ignore appends one line
// keeping the file's bytes (CRLF, no final newline) and mode, escapes gitignore's special characters so a name matches
// only itself, writes folder and extension patterns and the exclude file of a linked worktree, and refuses a symlinked
// .gitignore or info folder; a path below a folder link (a junction on Windows) is refused. Regression (review r1
// Critical): a multi-line message with a bidi character comes back byte for byte through an edit of HEAD's message.
// Ported from GitOperationsTests.swift at fa39b0c (87 re-scoped to the M3 operations, 113, 289-400); its branch, tag
// and checkout parts come with those operations in M6.
using System.Text;

namespace Histq.Core.Tests;

public sealed class GitOperationsTests
{
    private const string SymlinkSkip = "Windows refused a symlink (no Developer Mode or admin)";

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

        public GitOperations OpsIn(string cwd) =>
            new(Copy.Runner, cwd, GitInvocation.Environment(null, Copy.Base, GitInvocation.Access.Write));

        public Task<string> GitAsync(params string[] args) => Copy.GitAsync(args, Folder, ct: Token);

        public async Task<string[]> LinesAsync(params string[] args) =>
            (await GitAsync(args)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        public string PathOf(string relative) => Path.Combine(Folder, relative);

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
}
