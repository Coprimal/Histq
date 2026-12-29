// Key feature and untrusted-input tests for patch files, each on a small temp repo built inline: applying to the
// working tree gives Applied (unstaged) for a clean patch, Conflicts with unmerged stages for a conflicting one, and
// throws with the tree untouched when git refuses; a conflicting mail series stops as am at patch 1 of 2 and abort
// restores HEAD, while a conflict-free failure leaves no am session (also mid series, keeping unrelated local changes);
// a non-contiguous multi-commit export applies oldest first, and ignores the user's `format.*` config; Validate refuses
// NUL bytes, over-cap input and text without a diff header. Am's 3-way fallback lands a patch at the path HEAD renamed
// its file to. Security (junctions): a patch whose path (a new, changed or deleted file, a rename's source) lies below
// a folder link is refused before git runs, for apply and am, with the outside file, the link, HEAD, the status and the
// journal unchanged; for am also a path only a base64 part of the mail names, and a file of HEAD the 3-way fallback
// would write through a rename, a file of HEAD that is itself a folder link, or a file of HEAD whose path is a real
// folder holding one (a submodule's folder holding one is not refused: git never replaces it). On Windows a true
// symlink at such a path does not block am, a junction there does. A patch path that is not UTF-8 is refused for both
// (UnreadablePath). A junction on Windows, a folder symlink elsewhere (the guards refuse both).
// Ported from PatchFileTests.swift at 888c259 (101-282); 214, "a skip into the next conflicting patch drops the
// skipped patch's resolves", is in UndoJournalTests. The "Patch N/M: <subject>" conflict label (labels come with the
// conflict editor, M7) is checked as am's own patch number instead.
using System.Text;

namespace Histq.Core.Tests;

public sealed class PatchFileTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A temp repo on <c>main</c> with a local identity, journaled operations on it (the journal file outside
    /// the repo) and the hermetic environment.</summary>
    private sealed class Repo : IDisposable
    {
        private Repo(string folder, GitRunner runner)
        {
            Folder = folder;
            Path = System.IO.Path.Combine(folder, "repo");
            var home = System.IO.Path.Combine(folder, "home");
            Directory.CreateDirectory(Path);
            Directory.CreateDirectory(home);
            Base = Fixtures.HermeticEnvironment(home);
            Runner = runner;
            Journal = new UndoJournal(System.IO.Path.Combine(folder, "state", "undo.json"));
            Ops = new GitOperations(
                runner, Path, GitInvocation.Environment(null, Base, GitInvocation.Access.Write), Journal);
        }

        public string Folder { get; }

        public string Path { get; }

        public IReadOnlyDictionary<string, string> Base { get; }

        public GitRunner Runner { get; }

        public UndoJournal Journal { get; }

        public GitOperations Ops { get; }

        public static async Task<Repo> CreateAsync()
        {
            var folder = Fixtures.MakeTempDirectory("HistqPatch");
            var repo = new Repo(folder, new GitRunner(await Fixtures.GitAsync()));
            await repo.GitAsync("init", "-q", "-b", "main");
            await repo.GitAsync("config", "user.name", "Patch Test");
            await repo.GitAsync("config", "user.email", "patch@histq.invalid");
            return repo;
        }

        public void Dispose() => Fixtures.RemoveTempDirectory(Folder);

        /// <summary>Runs git in the repo; its stdout without the final newline.</summary>
        public async Task<string> GitAsync(params string[] args)
        {
            var text = (await Runner.RunAsync(args, Path, Base, timeout: TimeSpan.FromSeconds(30), ct: Token)).Text;
            return text.EndsWith('\n') ? text[..^1] : text;
        }

        public string PathOf(string relative) => System.IO.Path.Combine(Path, relative);

        public void Write(string relative, string text)
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathOf(relative))!);
            File.WriteAllBytes(PathOf(relative), Encoding.UTF8.GetBytes(text));
        }

        public string Read(string relative) => Encoding.UTF8.GetString(File.ReadAllBytes(PathOf(relative)));

        /// <summary>Writes <paramref name="files"/>, stages everything and commits; returns the new commit's hash.</summary>
        public async Task<string> CommitAsync(string message, params (string Path, string Text)[] files)
        {
            foreach (var (path, text) in files)
            {
                Write(path, text);
            }

            await GitAsync("add", "-A");
            await GitAsync("commit", "-q", "-m", message);
            return await GitAsync("rev-parse", "HEAD");
        }

        public Task<Dictionary<string, string>> ReadEnvAsync() =>
            GitInvocation.ReadEnvironmentAsync(null, Base, Runner, Path, ct: Token);

        public async Task<RepoState.Snapshot> StateAsync() =>
            await RepoState.ReadAsync(Runner, Path, await ReadEnvAsync(), Token);

        /// <summary>The mail series of <paramref name="hashes"/> (graph order, newest first).</summary>
        public async Task<byte[]> ExportAsync(params string[] hashes) =>
            await PatchFile.CommitsAsync(hashes, Runner, Path, await ReadEnvAsync(), Token);

        /// <summary>The content of the git-dir file <paramref name="name"/>, trimmed.</summary>
        public async Task<string> GitFileAsync(string name) =>
            File.ReadAllText(await GitAsync("rev-parse", "--path-format=absolute", "--git-path", name)).Trim();
    }

    /// <summary><c>f.txt</c> is five lines; <c>Text((index, value))</c> changes one of them.</summary>
    private static string Text((int Index, string Value)? change = null)
    {
        string[] lines = ["a", "b", "c", "d", "e"];
        if (change is { } replaced)
        {
            lines[replaced.Index] = replaced.Value;
        }

        return string.Join('\n', lines) + "\n";
    }

    /// <summary>A repo with <c>f.txt</c> committed on main and a patch changing its line 2 to "B" (made from a side
    /// commit, so its blobs exist for a 3-way merge), the tree back on main.</summary>
    private static async Task<(Repo Fx, byte[] Patch)> RepoWithPatchAsync()
    {
        var fx = await Repo.CreateAsync();
        await fx.CommitAsync("Base", ("f.txt", Text()));
        await fx.GitAsync("checkout", "-q", "-b", "topic");
        await fx.CommitAsync("Change b", ("f.txt", Text((1, "B"))));
        var patch = Encoding.UTF8.GetBytes(await fx.GitAsync("diff", "main", "topic") + "\n");
        await fx.GitAsync("checkout", "-q", "main");
        return (fx, patch);
    }

    // Apply to the working tree.

    // Swift 101.
    [Fact]
    public async Task ACleanPatchAppliesToTheWorkingTreeUnstaged()
    {
        var (fx, patch) = await RepoWithPatchAsync();
        using var _ = fx;

        Assert.Equal(GitOperations.PatchApplyOutcome.Applied, await fx.Ops.ApplyPatchToWorkingTreeAsync(patch, Token));
        Assert.Equal(Text((1, "B")), fx.Read("f.txt"));
        Assert.Equal("f.txt", await fx.GitAsync("diff", "--name-only"));
        Assert.Empty(await fx.GitAsync("diff", "--cached", "--name-only"));
    }

    // Swift 112.
    [Fact]
    public async Task AConflictingPatchFallsBackToA3WayMergeAndLeavesUnmergedStages()
    {
        var (fx, patch) = await RepoWithPatchAsync();
        using var _ = fx;
        await fx.CommitAsync("Other b", ("f.txt", Text((1, "X"))));

        Assert.Equal(GitOperations.PatchApplyOutcome.Conflicts, await fx.Ops.ApplyPatchToWorkingTreeAsync(patch, Token));
        Assert.Equal(3, (await fx.GitAsync("ls-files", "-u", "--", "f.txt")).Split('\n').Length);
        Assert.Equal(["f.txt"], (await fx.StateAsync()).ConflictedPaths);
    }

    // Swift 124.
    [Fact]
    public async Task APatchGitRefusesThrowsAndLeavesTheTreeUnchanged()
    {
        var (fx, patch) = await RepoWithPatchAsync();
        using var _ = fx;
        fx.Write("f.txt", Text((1, "X")));
        var status = await fx.GitAsync("status", "--porcelain");

        await Assert.ThrowsAsync<GitError>(() => fx.Ops.ApplyPatchToWorkingTreeAsync(patch, Token));
        Assert.Equal(Text((1, "X")), fx.Read("f.txt"));
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain"));
        Assert.Empty(await fx.GitAsync("ls-files", "-u"));
    }

    // Apply as commits.

    // Swift 139; the "Patch 1/2: Change a" label is checked as am's own patch number (labels come in M7).
    [Fact]
    public async Task AConflictingMailSeriesStopsAsAmAndAbortRestoresHead()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CommitAsync("Base", ("a.txt", "a\n"), ("b.txt", "b\n"));
        await fx.GitAsync("checkout", "-q", "-b", "topic");
        var one = await fx.CommitAsync("Change a", ("a.txt", "A1\n"));
        var two = await fx.CommitAsync("Change b", ("b.txt", "B1\n"));
        var series = await fx.ExportAsync(two, one);
        await fx.GitAsync("checkout", "-q", "main");
        var head = await fx.CommitAsync("Main", ("a.txt", "A2\n"));

        var error = await Assert.ThrowsAsync<GitError>(() => fx.Ops.ApplyMailboxAsync(series, 2, Token));
        Assert.Equal(GitErrorKind.Conflict, error.Kind);
        var stopped = await fx.StateAsync();
        Assert.Equal(RepoState.Operation.Am, stopped.Operation);
        Assert.Equal(["a.txt"], stopped.ConflictedPaths);
        Assert.Equal("1", await fx.GitFileAsync("rebase-apply/next"));
        Assert.Equal("2", await fx.GitFileAsync("rebase-apply/last"));

        await fx.Ops.AbortOperationAsync(RepoState.Operation.Am, Token);
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
    }

    // Swift 167: the patch comes from an unrelated repo, so its preimage blob is missing here and 3-way cannot run.
    [Fact]
    public async Task AnAmThatFailsWithoutConflictsThrowsAndLeavesNoAmSession()
    {
        using var other = await Repo.CreateAsync();
        await other.CommitAsync("Other base", ("f.txt", "one\ntwo\n"));
        var foreign = await other.ExportAsync(await other.CommitAsync("Foreign", ("f.txt", "one\nTWO\n")));

        using var fx = await Repo.CreateAsync();
        var head = await fx.CommitAsync("Base", ("f.txt", "other\ncontent\n"));

        await Assert.ThrowsAsync<GitError>(() => fx.Ops.ApplyMailboxAsync(foreign, 1, Token));
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
    }

    // Swift 185: patch 1 adds a new file (applies anywhere); patch 2 edits a file whose preimage blob is missing here.
    [Fact]
    public async Task ASeriesWhoseSecondPatchFailsWithoutConflictsIsAbortedAndKeepsUnrelatedLocalChanges()
    {
        using var other = await Repo.CreateAsync();
        await other.CommitAsync("Other base", ("f.txt", "one\ntwo\n"));
        var one = await other.CommitAsync("Add n", ("n.txt", "new\n"));
        var two = await other.CommitAsync("Foreign", ("f.txt", "one\nTWO\n"));
        var series = await other.ExportAsync(two, one);

        using var fx = await Repo.CreateAsync();
        var head = await fx.CommitAsync("Base", ("f.txt", "other\ncontent\n"), ("u.txt", "unrelated\n"));
        fx.Write("u.txt", "unrelated edit\n");
        fx.Write("x.txt", "untracked\n");

        await Assert.ThrowsAsync<GitError>(() => fx.Ops.ApplyMailboxAsync(series, 2, Token));
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        // Patch 1 was committed before patch 2 stopped the am, and the abort undid it.
        Assert.Contains("am: Add n", await fx.GitAsync("reflog", "--format=%gs"), StringComparison.Ordinal);
        Assert.Equal("unrelated edit\n", fx.Read("u.txt"));
        Assert.Equal("untracked\n", fx.Read("x.txt"));
        Assert.False(File.Exists(fx.PathOf("n.txt")));
        Assert.Equal(" M u.txt\n?? x.txt", await fx.GitAsync("status", "--porcelain"));
    }

    // Swift 239.
    [Fact]
    public async Task ANonContiguousSelectionGivenNewestFirstExportsASeriesThatLandsOldestFirst()
    {
        using var fx = await Repo.CreateAsync();
        var @base = await fx.CommitAsync("Base", ("base.txt", "base\n"));
        var one = await fx.CommitAsync("One", ("one.txt", "1\n"));
        await fx.CommitAsync("Two", ("two.txt", "2\n"));
        var three = await fx.CommitAsync("Three", ("three.txt", "3\n"));

        var series = await fx.ExportAsync(three, one);
        Assert.True(PatchFile.IsMailbox(series));
        Assert.Equal(2, PatchFile.MailCount(series));

        await fx.GitAsync("checkout", "-q", "-b", "target", @base);
        await fx.Ops.ApplyMailboxAsync(series, PatchFile.MailCount(series), Token);
        Assert.Equal("One\nThree", await fx.GitAsync("log", "--reverse", "--format=%s", $"{@base}..HEAD"));
        Assert.Equal("base.txt\none.txt\nthree.txt", await fx.GitAsync("ls-files"));
    }

    // Swift 258.
    [Fact]
    public async Task AnExportIgnoresFormatConfigAndStillApplies()
    {
        using var fx = await Repo.CreateAsync();
        await fx.GitAsync("config", "format.coverLetter", "true");
        await fx.GitAsync("config", "format.signOff", "true");
        await fx.GitAsync("config", "format.useAutoBase", "true");
        var @base = await fx.CommitAsync("Base", ("base.txt", "base\n"));
        var one = await fx.CommitAsync("One", ("one.txt", "1\n"));
        var two = await fx.CommitAsync("Two", ("two.txt", "2\n"));

        var series = await fx.ExportAsync(two, one);
        var text = Encoding.UTF8.GetString(series);
        Assert.Equal(2, PatchFile.MailCount(series));
        Assert.DoesNotContain("Signed-off-by:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("base-commit:", text, StringComparison.Ordinal);

        await fx.GitAsync("checkout", "-q", "-b", "target", @base);
        await fx.Ops.ApplyMailboxAsync(series, PatchFile.MailCount(series), Token);
        Assert.Equal("One\nTwo", await fx.GitAsync("log", "--reverse", "--format=%s", $"{@base}..HEAD"));
    }

    // Untrusted input.

    // Swift 282.
    [Fact]
    public void ValidateRefusesNulBytesOverCapInputAndTextWithoutADiffHeader()
    {
        var diff = Encoding.UTF8.GetBytes("diff --git a/f b/f\n--- a/f\n+++ b/f\n@@ -1 +1 @@\n-a\n+b\n");
        Assert.Equal(diff, PatchFile.Validate(diff));
        Assert.Equal(
            new PatchFile.InputError(PatchFile.InputErrorKind.NotText),
            Assert.Throws<PatchFile.InputError>(() => PatchFile.Validate([.. diff, 0])));
        Assert.Equal(
            new PatchFile.InputError(PatchFile.InputErrorKind.TooLarge),
            Assert.Throws<PatchFile.InputError>(() => PatchFile.Validate(new byte[PatchFile.MaxBytes + 1])));
        Assert.Equal(
            new PatchFile.InputError(PatchFile.InputErrorKind.NoDiff),
            Assert.Throws<PatchFile.InputError>(() => PatchFile.Validate(Encoding.UTF8.GetBytes("just some text\n"))));
    }

    // Am's 3-way fallback follows a rename on HEAD's side (rename detection stays on, as on the Mac): a patch for
    // old/f lands at new/f, which HEAD renamed it to.
    [Fact]
    public async Task AmLandsAPatchAtThePathHeadRenamedItsFileTo()
    {
        using var fx = await RenamedOnHeadAsync();
        var series = await fx.ExportAsync(await fx.GitAsync("rev-parse", "topic"));

        await fx.Ops.ApplyMailboxAsync(series, 1, Token);
        Assert.Equal("Edit f", await fx.GitAsync("log", "-1", "--format=%s"));
        Assert.Equal(Lines(9, "NINE").Replace("\n2\n", "\nTWO\n", StringComparison.Ordinal), fx.Read("new/f"));
        Assert.False(File.Exists(fx.PathOf("old/f")));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
    }

    // Security (junctions).

    // Apply: a patch that changes j/x, adds j/new, or renames j/x away (its source only `apply -R` lists) is refused.
    [Theory]
    [InlineData("change", "j/x")]
    [InlineData("add", "j/new")]
    [InlineData("rename-source", "j/x")]
    public async Task ApplyRefusesAPatchBelowALink(string change, string refused)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CommitAsync("Base", ("j/x", "TRACKED\n"), ("top.txt", "top\n"));
        await fx.GitAsync("checkout", "-q", "-b", "topic");
        switch (change)
        {
            case "change":
                await fx.CommitAsync("Change x", ("j/x", "CHANGED\n"));
                break;
            case "add":
                await fx.CommitAsync("Add new", ("j/new", "NEW\n"));
                break;
            default:
                await fx.GitAsync("mv", "j/x", "k");
                await fx.GitAsync("commit", "-q", "-m", "Rename x");
                break;
        }

        var patch = Encoding.UTF8.GetBytes(await fx.GitAsync("diff", "-M", "main", "topic") + "\n");
        await fx.GitAsync("checkout", "-q", "main");
        var outside = LinkOutside(fx, "j", "x");

        await AssertRefusedAsync(fx, refused, outside, () => fx.Ops.ApplyPatchToWorkingTreeAsync(patch, Token));
    }

    // Am: a mail series that changes j/x is refused.
    [Fact]
    public async Task AmRefusesAPatchBelowALink()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CommitAsync("Base", ("j/x", "TRACKED\n"));
        await fx.GitAsync("checkout", "-q", "-b", "topic");
        var change = await fx.CommitAsync("Change x", ("j/x", "CHANGED\n"));
        var series = await fx.ExportAsync(change);
        await fx.GitAsync("checkout", "-q", "main");
        var outside = LinkOutside(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, () => fx.Ops.ApplyMailboxAsync(series, 1, Token));
    }

    // Preview: a new file below a link, or on Windows on a server, fails before git looks at the place (there a look
    // sends the user's credentials). The server is a name that nobody can have.
    [Theory]
    [InlineData("j/new")]
    [InlineData(@"\\\\server.invalid\\share\\x")]
    [InlineData(@"\\\\server.invalid\\share/x")]
    public async Task PreviewFailsForAPathThatLeavesTheWorktree(string quoted)
    {
        Assert.SkipUnless(
            OperatingSystem.IsWindows() || !quoted.StartsWith('\\'), "Only on Windows this name is that of a server.");
        using var fx = await Repo.CreateAsync();
        LinkOutside(fx, "j", "x");
        var patch = Encoding.UTF8.GetBytes(
            $"diff --git \"a/{quoted}\" \"b/{quoted}\"\nnew file mode 100644\n--- /dev/null\n+++ \"b/{quoted}\"\n"
            + "@@ -0,0 +1 @@\n+new\n");

        var preview = await PatchFile.PreviewAsync(patch, fx.Runner, fx.Path, await fx.ReadEnvAsync(), Token);
        var fails = Assert.IsType<PatchPreview.Verdict.Fails>(preview.Result);
        Assert.Contains("invalid path", fails.Message, StringComparison.Ordinal);
    }

    // Am: a mail whose plain part holds a harmless diff and whose base64 part adds j/y (j an untracked link): only
    // `mailinfo` decodes that part (as am does), a listing of the raw mailbox sees ok.txt alone. Refused.
    [Fact]
    public async Task AmRefusesAPathOnlyABase64PartOfTheMailNames()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CommitAsync("Base", ("f.txt", "base\n"));
        var outside = LinkOutside(fx, "j", "x");
        var hidden = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "diff --git a/j/y b/j/y\nnew file mode 100644\n--- /dev/null\n+++ b/j/y\n@@ -0,0 +1 @@\n+pwned\n"));
        var mail = Encoding.UTF8.GetBytes(
            "From 0000000000000000000000000000000000000000 Mon Sep 17 00:00:00 2001\n"
            + "From: A <a@histq.invalid>\nDate: Mon, 1 Jan 2024 00:00:00 +0000\nSubject: [PATCH] Decoy\n"
            + "MIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=\"XX\"\n\n"
            + "--XX\nContent-Type: text/plain; charset=UTF-8\nContent-Transfer-Encoding: 8bit\n\n---\n"
            + "diff --git a/ok.txt b/ok.txt\nnew file mode 100644\n--- /dev/null\n+++ b/ok.txt\n@@ -0,0 +1 @@\n+ok\n\n"
            + "--XX\nContent-Type: text/plain; charset=UTF-8\nContent-Transfer-Encoding: base64\n\n"
            + hidden + "\n--XX--\n");
        Assert.Equal("1\t0\tok.txt\0", (await fx.Runner.RunAsync(["apply", "--numstat", "-z"], fx.Path, fx.Base, mail, ct: Token)).Text);

        await AssertRefusedAsync(fx, "j/y", outside, () => fx.Ops.ApplyMailboxAsync(mail, 1, Token));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(outside)!, "y")));
    }

    // Am: HEAD renamed old/f to new/f, and new is a link: the 3-way fallback would write the patch for old/f to new/f
    // (AmLandsAPatchAtThePathHeadRenamedItsFileTo), so HEAD's files are checked too. Refused.
    [Fact]
    public async Task AmRefusesWhenAFileOfHeadAFallbackRenameWouldWriteLiesBelowALink()
    {
        using var fx = await RenamedOnHeadAsync();
        var series = await fx.ExportAsync(await fx.GitAsync("rev-parse", "topic"));
        var outside = LinkOutside(fx, "new", "f");

        await AssertRefusedAsync(fx, "new/f", outside, () => fx.Ops.ApplyMailboxAsync(series, 1, Token));
    }

    // Security (strict decode): a patch whose header names a quoted path that is not UTF-8 (`"x\206/y"`) is refused
    // (UnreadablePath) before git runs, for apply and am (as a mail), naming the path as git quotes it: Git for Windows
    // writes such a name as another one (`x86/y`) than a lossy decode gives (`x\uFFFD/y`), so the link guard would
    // check the wrong entry. Nothing is written, HEAD, the status, the operation in progress and the journal stay.
    [Theory]
    [InlineData(@"x\206/y")]
    [InlineData(@"caf\351/y")]
    public async Task ApplyAndAmRefuseAPatchWhosePathIsNotUTF8(string quoted)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CommitAsync("Base", ("f.txt", "base\n"));
        var diff = $"diff --git \"a/{quoted}\" \"b/{quoted}\"\nnew file mode 100644\n--- /dev/null\n+++ \"b/{quoted}\"\n"
            + "@@ -0,0 +1 @@\n+pwned\n";
        var mail = Encoding.UTF8.GetBytes(
            "From 0000000000000000000000000000000000000000 Mon Sep 17 00:00:00 2001\n"
            + "From: A <a@histq.invalid>\nDate: Mon, 1 Jan 2024 00:00:00 +0000\nSubject: [PATCH] Add\n\n---\n" + diff);
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var entries = (await fx.Journal.LoadAsync(fx.Ops)).Undo.Count;
        var refused = new GitOperationError(GitOperationErrorKind.UnreadablePath, quoted);

        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(
            () => fx.Ops.ApplyPatchToWorkingTreeAsync(Encoding.UTF8.GetBytes(diff), Token)));
        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.ApplyMailboxAsync(mail, 1, Token)));
        Assert.Equal([".git", "f.txt"], Directory.GetFileSystemEntries(fx.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
        Assert.Equal(entries, (await fx.Journal.LoadAsync(fx.Ops)).Undo.Count);
    }

    // Security (leaf link): HEAD tracks the file d/j and the working tree has a folder link there instead. Am's 3-way
    // fallback replaces whatever is at a file of HEAD (Git for Windows would walk a junction as a plain folder and delete
    // what it points at), so am of a patch for another file is refused naming d/j; the outside file and the link stay.
    [Fact]
    public async Task AmRefusesWhenAFileOfHeadIsAFolderLink()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CommitAsync("Base", ("d/j", "TRACKED\n"), ("f.txt", "base\n"));
        await fx.GitAsync("checkout", "-q", "-b", "topic");
        var change = await fx.CommitAsync("Change f", ("f.txt", "changed\n"));
        var series = await fx.ExportAsync(change);
        await fx.GitAsync("checkout", "-q", "main");
        var link = Path.Combine(fx.PathOf("d"), "j");
        File.Delete(link);
        var outside = Path.Combine(fx.Folder, "outside-j");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "x"), "OUTSIDE\n");
        Fixtures.MakeFolderLink(link, outside);
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var entries = (await fx.Journal.LoadAsync(fx.Ops)).Undo.Count;

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, "d/j"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.ApplyMailboxAsync(series, 1, Token)));
        Assert.Equal("OUTSIDE\n", File.ReadAllText(Path.Combine(outside, "x")));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
        Assert.Equal("base\n", fx.Read("f.txt"));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
        Assert.Equal(entries, (await fx.Journal.LoadAsync(fx.Ops)).Undo.Count);
    }

    // Security (real folder at a file's path): HEAD tracks the file a and the working tree has a real folder a/ there
    // holding a folder link a/j to a folder outside. Am's 3-way fallback replaces whatever is at a file of HEAD, so it
    // would remove the folder a (Git for Windows walks the junction as a plain folder and deletes what it points at):
    // am of a patch for another file is refused naming the link a/j; the outside file, the link, HEAD and the journal
    // stay.
    [Fact]
    public async Task AmRefusesWhenAFileOfHeadIsARealFolderHoldingALink()
    {
        using var fx = await Repo.CreateAsync();
        var series = await HeadFileAndPatchAsync(fx, "a");
        File.Delete(fx.PathOf("a"));
        var outside = Path.Combine(fx.Folder, "outside-a-j");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "x"), "OUTSIDE\n");
        var link = Path.Combine(fx.PathOf("a"), "j");
        Directory.CreateDirectory(fx.PathOf("a"));
        Fixtures.MakeFolderLink(link, outside);
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var entries = (await fx.Journal.LoadAsync(fx.Ops)).Undo.Count;

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, "a/j"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.ApplyMailboxAsync(series, 1, Token)));
        Assert.Equal("OUTSIDE\n", File.ReadAllText(Path.Combine(outside, "x")));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
        Assert.Equal("base\n", fx.Read("f.txt"));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(RepoState.Operation.None, (await fx.StateAsync()).Operation);
        Assert.Equal(entries, (await fx.Journal.LoadAsync(fx.Ops)).Undo.Count);
    }

    // Security (gitlink): HEAD has a submodule entry sub (a gitlink, mode 160000) whose folder holds a folder link
    // sub/j to a folder outside. Git never replaces a submodule's folder with a file, so the HEAD listing does not walk
    // it: am of a patch for another file applies, and the link and the outside file stay.
    [Fact]
    public async Task AmIsNotRefusedForALinkInASubmoduleFolder()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CommitAsync("Base", ("f.txt", "base\n"));
        var commit = await fx.GitAsync("rev-parse", "HEAD");
        await fx.GitAsync("update-index", "--add", "--cacheinfo", $"160000,{commit},sub");
        await fx.GitAsync("commit", "-q", "-m", "Add sub");
        await fx.GitAsync("checkout", "-q", "-b", "topic");
        fx.Write("f.txt", "changed\n");
        await fx.GitAsync("add", "--", "f.txt");
        await fx.GitAsync("commit", "-q", "-m", "Change f");
        var series = await fx.ExportAsync(await fx.GitAsync("rev-parse", "HEAD"));
        await fx.GitAsync("checkout", "-q", "main");
        var outside = Path.Combine(fx.Folder, "outside-sub-j");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "x"), "OUTSIDE\n");
        Directory.CreateDirectory(fx.PathOf("sub"));
        var link = Path.Combine(fx.PathOf("sub"), "j");
        Fixtures.MakeFolderLink(link, outside);

        await fx.Ops.ApplyMailboxAsync(series, 1, Token);
        Assert.Equal("Change f", await fx.GitAsync("log", "-1", "--format=%s"));
        Assert.Equal("changed\n", fx.Read("f.txt"));
        Assert.Equal($"160000 commit {commit}\tsub", await fx.GitAsync("ls-tree", "HEAD", "--", "sub"));
        Assert.Equal("OUTSIDE\n", File.ReadAllText(Path.Combine(outside, "x")));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
    }

    // Security (Windows, true symlink): Git for Windows reports a true symlink (IO_REPARSE_TAG_SYMLINK) as a symlink
    // and removes the link itself, so one does not block am of a patch for another file, at a file of HEAD (leaf: d/j,
    // a regular file or a symlink, mode 120000, in HEAD) or inside a real folder at a file of HEAD (walk: a/j); a
    // junction at the same place still does. Skipped off Windows (a folder symlink there stands in for a junction) and
    // where Windows refuses to make a symlink.
    [Theory]
    [InlineData("d/j", "d/j", false)]
    [InlineData("d/j", "d/j", true)]
    [InlineData("a", "a/j", false)]
    public async Task AmIsNotBlockedByATrueSymlinkWhereAJunctionIsRefused(string tracked, string linkPath, bool headLink)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows tells a true symlink from a junction.");
        using var fx = await Repo.CreateAsync();
        var series = await HeadFileAndPatchAsync(fx, tracked, headLink ? "../outside" : null);
        File.Delete(fx.PathOf(tracked));
        var outside = Path.Combine(fx.Folder, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "x"), "OUTSIDE\n");
        // Native separators: mklink (a cmd built-in) would read `/j` as a switch.
        var link = Path.GetFullPath(fx.PathOf(linkPath));
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        Fixtures.MakeFolderLink(link, outside);
        Assert.False(RepoPath.IsWindowsSymlink(link));

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, linkPath),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.ApplyMailboxAsync(series, 1, Token)));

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
        await fx.Ops.ApplyMailboxAsync(series, 1, Token);
        Assert.Equal("Change f", await fx.GitAsync("log", "-1", "--format=%s"));
        Assert.Equal("changed\n", fx.Read("f.txt"));
        Assert.Equal("OUTSIDE\n", File.ReadAllText(Path.Combine(outside, "x")));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
    }

    /// <summary>Commits <paramref name="tracked"/> ("TRACKED\n") and <c>f.txt</c> ("base\n") on main (then, with
    /// <paramref name="symlinkTarget"/>, <paramref name="tracked"/> as a symlink to it, mode 120000, in the index only),
    /// and returns the mail series of a <c>topic</c> commit "Change f" that only changes <c>f.txt</c> (staged alone);
    /// main stays checked out.</summary>
    private static async Task<byte[]> HeadFileAndPatchAsync(Repo fx, string tracked, string? symlinkTarget = null)
    {
        await fx.CommitAsync("Base", (tracked, "TRACKED\n"), ("f.txt", "base\n"));
        if (symlinkTarget is not null)
        {
            var blob = (await fx.Runner.RunAsync(
                ["hash-object", "-w", "--stdin"], fx.Path, fx.Base, Encoding.UTF8.GetBytes(symlinkTarget), ct: Token)).Text.Trim();
            await fx.GitAsync("update-index", "--cacheinfo", $"120000,{blob},{tracked}");
            await fx.GitAsync("commit", "-q", "-m", "Link");
        }

        await fx.GitAsync("checkout", "-q", "-b", "topic");
        fx.Write("f.txt", "changed\n");
        await fx.GitAsync("add", "--", "f.txt");
        await fx.GitAsync("commit", "-q", "-m", "Change f");
        var series = await fx.ExportAsync(await fx.GitAsync("rev-parse", "HEAD"));
        await fx.GitAsync("checkout", "-q", "main");
        return series;
    }

    /// <summary>Ten numbered lines, line <paramref name="line"/> (1-based) replaced by <paramref name="value"/>.</summary>
    private static string Lines(int line = 0, string value = "") =>
        string.Concat(Enumerable.Range(1, 10).Select(n => (n == line ? value : n.ToString(System.Globalization.CultureInfo.InvariantCulture)) + "\n"));

    /// <summary>A repo whose <c>topic</c> edits line 2 of <c>old/f</c> while <c>main</c> (checked out) renamed it to
    /// <c>new/f</c> and changed line 9.</summary>
    private static async Task<Repo> RenamedOnHeadAsync()
    {
        var fx = await Repo.CreateAsync();
        await fx.CommitAsync("Base", ("old/f", Lines()));
        await fx.GitAsync("checkout", "-q", "-b", "topic");
        await fx.CommitAsync("Edit f", ("old/f", Lines(2, "TWO")));
        await fx.GitAsync("checkout", "-q", "main");
        Directory.CreateDirectory(fx.PathOf("new"));
        await fx.GitAsync("mv", "old/f", "new/f");
        fx.Write("new/f", Lines(9, "NINE"));
        await fx.GitAsync("add", "-A");
        await fx.GitAsync("commit", "-q", "-m", "Move f");
        return fx;
    }

    /// <summary>Swaps the folder <paramref name="name"/> of the repo (if any) for a link to a new folder outside it
    /// holding <paramref name="file"/> ("OUTSIDE\n"), and returns that file's full path.</summary>
    private static string LinkOutside(Repo fx, string name, string file)
    {
        if (Directory.Exists(fx.PathOf(name)))
        {
            Directory.Delete(fx.PathOf(name), recursive: true);
        }

        var outside = Path.Combine(fx.Folder, $"outside-{name}");
        Directory.CreateDirectory(outside);
        var full = Path.Combine(outside, file);
        File.WriteAllText(full, "OUTSIDE\n");
        Fixtures.MakeFolderLink(fx.PathOf(name), outside);
        return full;
    }

    /// <summary>Runs <paramref name="operation"/>, which must be refused with
    /// <see cref="GitOperationErrorKind.PathInsideLink"/> for <paramref name="path"/>, and checks that the outside file
    /// <paramref name="outside"/>, the link, HEAD, the status, the operation in progress and the journal stayed.</summary>
    private static async Task AssertRefusedAsync(Repo fx, string path, string outside, Func<Task> operation)
    {
        var head = await fx.GitAsync("rev-parse", "HEAD", "--symbolic-full-name", "HEAD");
        var status = await fx.GitAsync("status", "--porcelain");
        var state = await fx.StateAsync();
        var entries = (await fx.Journal.LoadAsync(fx.Ops)).Undo.Count;
        var link = fx.PathOf(path.Split('/')[0]);

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, path),
            await Assert.ThrowsAsync<GitOperationError>(operation));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(outside, Token));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(link));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD", "--symbolic-full-name", "HEAD"));
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain"));
        Assert.Equal(state.Operation, (await fx.StateAsync()).Operation);
        Assert.Equal(entries, (await fx.Journal.LoadAsync(fx.Ops)).Undo.Count);
    }
}
