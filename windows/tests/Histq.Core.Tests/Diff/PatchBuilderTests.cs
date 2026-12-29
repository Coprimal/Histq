// Key feature tests for line staging on a private copy of the `graph` fixture: staging some of a file's changed lines
// puts exactly those lines in the index and unstaging reverses it, line by line; a file without a final newline
// round-trips through stage, unstage and discard; reverting a commit's hunk never deletes a file the commit added; an
// unusual path survives the diff parser and a rebuilt patch header; a read on a partial clone that misses an object
// throws the typed error the UI turns into a user-initiated fetch; a whitespace-filtered diff builds no patch; a line
// write to a file below a folder link (a junction on Windows) is refused before git runs. Ported
// from PatchBuilderTests.swift (51-219) at fa39b0c (the opt-in benchmark is not ported). The CRLF case (the M3 gate)
// is new: a repo of its own with core.autocrlf=true, as Git for Windows installs it, where a line is staged and
// another discarded and the working tree keeps its CRLF line ends.
using System.Text;

namespace Histq.Core.Tests;

public sealed class PatchBuilderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The fixture copy, its <c>graph</c> repo, the read environment and the write environment for it.</summary>
    private sealed class Repo : IDisposable
    {
        private Repo(FixtureCopy copy, string repo, Dictionary<string, string> readEnv)
        {
            Copy = copy;
            Folder = repo;
            ReadEnv = readEnv;
            WriteEnv = GitInvocation.Environment(null, copy.Base, GitInvocation.Access.Write);
        }

        public FixtureCopy Copy { get; }

        public string Folder { get; }

        public Dictionary<string, string> ReadEnv { get; }

        public Dictionary<string, string> WriteEnv { get; }

        public static async Task<Repo> CreateAsync()
        {
            var copy = await Fixtures.CopyAsync();
            try
            {
                var repo = copy.Repo("graph");
                var env = await GitInvocation.ReadEnvironmentAsync(null, copy.Base, copy.Runner, repo, ct: Token);
                return new Repo(copy, repo, env);
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        public async Task<FileDiff> UnstagedAsync(string path) =>
            Assert.Single(await DiffReader.UnstagedAsync(Copy.Runner, Folder, ReadEnv, [path], ct: Token));

        public async Task<FileDiff> StagedAsync(string path) =>
            Assert.Single(await DiffReader.StagedAsync(Copy.Runner, Folder, ReadEnv, [path], ct: Token));

        /// <summary>Through the session's guarded apply (<see cref="PatchBuilder.ApplyInsideAsync"/>).</summary>
        public Task ApplyAsync(FileDiff file, IEnumerable<DiffLineID> lines, PatchBuilder.Action action) =>
            PatchBuilder.ApplyInsideAsync(
                file, PatchBuilder.Patch(file, lines, action), action, Copy.Runner, Folder, WriteEnv, Token);

        /// <summary>The exact bytes of a blob (<c>:path</c> is the index).</summary>
        public async Task<byte[]> BlobAsync(string @object) =>
            (await Copy.Runner.RunAsync(["cat-file", "blob", @object], Folder, Copy.Base, ct: Token)).Stdout;

        /// <summary>The <c>+</c>/<c>-</c> lines of <c>git diff [args] -- path</c>, file headers excluded.</summary>
        public async Task<List<string>> ChangedLinesAsync(string[] args, string path) =>
            ChangedLines(await Copy.GitAsync(["diff", .. args, "--", path], Folder, ct: Token));

        public void Dispose() => Copy.Dispose();
    }

    // Git for Windows writes a name that is not UTF-8 under another one, so its links cannot be checked: refused.
    [Fact]
    public async Task ALineOfAFileWhoseNameIsNotUtf8IsRefused()
    {
        using var fx = await Repo.CreateAsync();
        var file = Assert.Single(DiffReader.Parse(
            "diff --git \"a/x\\206/y\" \"b/x\\206/y\"\n--- \"a/x\\206/y\"\n+++ \"b/x\\206/y\"\n@@ -1 +1 @@\n-a\n+b\n"u8.ToArray()));

        var error = await Assert.ThrowsAsync<GitOperationError>(
            () => fx.ApplyAsync(file, file.ChangedLineIDs, PatchBuilder.Action.Discard));
        Assert.Equal(new GitOperationError(GitOperationErrorKind.UnreadablePath, @"x\206/y"), error);
    }

    // Staging 2 of 4 changed lines leaves exactly those lines in the index, and unstaging reverses it line by line.
    [Fact]
    public async Task StageTwoOfFourLinesThenUnstage()
    {
        using var fx = await Repo.CreateAsync();
        var head = await fx.BlobAsync("HEAD:README.md");
        const string oldLine = "It has merges, tags, stashes and a remote.";
        const string newLine = "It has merges, tags, stashes and a remote (edited).";

        var file = await fx.UnstagedAsync("README.md");
        var changed = file.ChangedLineIDs;
        Assert.Equal(4, changed.Count);
        DiffLine Line(DiffLineID id) => file.Hunks[id.Hunk].Lines[id.Line];
        var removed = changed.First(id => Line(id).Kind == DiffLineKind.Removed);
        var added = changed.First(id => Line(id).Kind == DiffLineKind.Added);
        Assert.Equal(oldLine, Line(removed).Text);
        Assert.Equal(newLine, Line(added).Text);

        await fx.ApplyAsync(file, [removed, added], PatchBuilder.Action.Stage);
        Assert.Equal(["-" + oldLine, "+" + newLine], await fx.ChangedLinesAsync(["--cached"], "README.md"));
        var replaced = Encoding.UTF8.GetString(head).Replace(oldLine + "\n", newLine + "\n", StringComparison.Ordinal);
        Assert.Equal(Encoding.UTF8.GetBytes(replaced), await fx.BlobAsync(":README.md"));
        Assert.Equal(2, (await fx.UnstagedAsync("README.md")).ChangedLineIDs.Count); // The other 2 lines stay unstaged.

        // Unstage the added line alone (reverse: the unselected removal is dropped), then the removal.
        var staged = await fx.StagedAsync("README.md");
        var stagedAdded = staged.ChangedLineIDs.First(id => staged.Hunks[id.Hunk].Lines[id.Line].Kind == DiffLineKind.Added);
        await fx.ApplyAsync(staged, [stagedAdded], PatchBuilder.Action.Unstage);
        Assert.Equal(["-" + oldLine], await fx.ChangedLinesAsync(["--cached"], "README.md"));
        var rest = await fx.StagedAsync("README.md");
        await fx.ApplyAsync(rest, rest.ChangedLineIDs, PatchBuilder.Action.Unstage);
        Assert.Equal(head, await fx.BlobAsync(":README.md"));
        Assert.Empty(await fx.ChangedLinesAsync(["--cached"], "README.md"));
        Assert.Equal(4, (await fx.UnstagedAsync("README.md")).ChangedLineIDs.Count); // The working tree is untouched.
    }

    // A file without a final newline round-trips through partial stage, unstage and discard.
    [Fact]
    public async Task NoFinalNewlineRoundTrips()
    {
        using var fx = await Repo.CreateAsync();
        const string path = "no-newline.txt";
        var worktree = Path.Combine(fx.Folder, path);
        var mixed = "first line\nsecond line edited\nlast line without newline"u8.ToArray();
        var file = await fx.UnstagedAsync(path);
        var lastLine = file.Hunks[^1].Lines[^1];
        Assert.True(lastLine.NoNewlineAtEnd && lastLine.Kind == DiffLineKind.Added);

        // The second-line pair: the unselected old last line becomes context and keeps its marker.
        var second = LinesStartingWith(file, "second");
        Assert.Equal(2, second.Count);
        await fx.ApplyAsync(file, second, PatchBuilder.Action.Stage);
        Assert.Equal(mixed, await fx.BlobAsync($":{path}"));

        var rest = await fx.UnstagedAsync(path);
        await fx.ApplyAsync(rest, rest.ChangedLineIDs, PatchBuilder.Action.Stage);
        Assert.Equal(await File.ReadAllBytesAsync(worktree, Token), await fx.BlobAsync($":{path}"));

        var staged = await fx.StagedAsync(path);
        var last = LinesStartingWith(staged, "last");
        Assert.Equal(2, last.Count);
        await fx.ApplyAsync(staged, last, PatchBuilder.Action.Unstage);
        Assert.Equal(mixed, await fx.BlobAsync($":{path}"));

        var unstaged = await fx.UnstagedAsync(path);
        await fx.ApplyAsync(unstaged, unstaged.ChangedLineIDs, PatchBuilder.Action.Discard);
        Assert.Equal(mixed, await File.ReadAllBytesAsync(worktree, Token));
        Assert.Empty(await DiffReader.UnstagedAsync(fx.Copy.Runner, fx.Folder, fx.ReadEnv, [path], ct: Token));
    }

    // Reverting a commit's hunk undoes its lines in the working tree, and never deletes a file the commit added.
    [Fact]
    public async Task RevertCommitHunk()
    {
        using var fx = await Repo.CreateAsync();
        const string name = "revert.txt";
        var file = Path.Combine(fx.Folder, name);
        var original = string.Concat(Enumerable.Range(1, 12).Select(n => $"line {n}\n"));
        await File.WriteAllBytesAsync(file, Encoding.UTF8.GetBytes(original), Token);
        await fx.Copy.GitAsync(["add", "--", name], fx.Folder, ct: Token);
        await fx.Copy.GitAsync(["commit", "-q", "-m", "add", "--", name], fx.Folder, ct: Token);
        var edited = original.Replace("line 3\n", "line 3 edited\n", StringComparison.Ordinal)
            .Replace("line 11\n", "line 11 edited\n", StringComparison.Ordinal);
        await File.WriteAllBytesAsync(file, Encoding.UTF8.GetBytes(edited), Token);
        await fx.Copy.GitAsync(["commit", "-q", "-am", "edit"], fx.Folder, ct: Token);
        async Task<FileDiff> Commit(string revision) =>
            Assert.Single(await DiffReader.CommitAsync(
                revision, fx.Copy.Runner, fx.Folder, fx.ReadEnv, [name], context: 1, ct: Token));

        // The edit's second hunk alone: line 11 comes back, line 3 keeps its edit.
        var edit = await Commit("HEAD");
        Assert.Equal(2, edit.Hunks.Count);
        await fx.ApplyAsync(edit, edit.ChangedLineIDsInHunk(1), PatchBuilder.Action.Revert);
        Assert.Equal(
            edited.Replace("line 11 edited\n", "line 11\n", StringComparison.Ordinal),
            Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file, Token)));

        // The commit that added the file: its one hunk empties the file, which stays (a plain modification patch).
        await fx.Copy.GitAsync(["checkout", "-q", "HEAD~1", "--", name], fx.Folder, ct: Token);
        var added = await Commit("HEAD~1");
        await fx.ApplyAsync(added, added.ChangedLineIDs, PatchBuilder.Action.Revert);
        Assert.True(File.Exists(file));
        Assert.Empty(await File.ReadAllBytesAsync(file, Token));
    }

    // Security (phase 6 requirement): a file below a folder link is refused before git apply runs, for a revert of a
    // commit's lines and a discard of unstaged lines alike, and the file the link points at keeps its content. On Windows
    // the link is a junction to a folder outside the repo (Git for Windows takes it for a plain folder, lists `junc/x` as
    // modified, and git apply would write the outside file), the real guard; elsewhere a folder symlink, where git sees
    // `junc/x` as deleted and the guard refuses just the same.
    [Fact]
    public async Task LineWritesBelowAFolderLinkAreRefused()
    {
        using var fx = await Repo.CreateAsync();
        var folder = Path.Combine(fx.Folder, "junc");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "x"), "one\ntwo\n", Token);
        await fx.Copy.GitAsync(["add", "--", "junc/x"], fx.Folder, ct: Token);
        await fx.Copy.GitAsync(["commit", "-q", "-m", "Add junc/x", "--", "junc/x"], fx.Folder, ct: Token);
        var commit = Assert.Single(await DiffReader.CommitAsync(
            "HEAD", fx.Copy.Runner, fx.Folder, fx.ReadEnv, ["junc/x"], ct: Token));
        Directory.Delete(folder, recursive: true);
        var outside = Path.Combine(fx.Copy.Folder, "outside-junc");
        Directory.CreateDirectory(outside);
        var target = Path.Combine(outside, "x");
        await File.WriteAllTextAsync(target, "OUTSIDE\n", Token);
        Fixtures.MakeFolderLink(folder, outside);
        var unstaged = await fx.UnstagedAsync("junc/x");
        var refused = new GitOperationError(GitOperationErrorKind.PathInsideLink, "junc/x");

        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(() =>
            fx.ApplyAsync(commit, commit.ChangedLineIDsInHunk(0).Take(1), PatchBuilder.Action.Revert)));
        Assert.Equal(refused, await Assert.ThrowsAsync<GitOperationError>(() =>
            fx.ApplyAsync(unstaged, unstaged.ChangedLineIDs, PatchBuilder.Action.Discard)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(target, Token));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(folder));
    }

    // A path with unusual characters round-trips through the diff and a partial patch: a tab, a quote, a space and
    // non-ASCII off Windows (the Mac's name); on Windows, where NTFS forbids a tab and `"`, the legal look-alikes: a
    // leading `-`, a space, `#`, `[`, `]`, `'`, `;` and non-ASCII.
    [Fact]
    public async Task UnusualPathRoundTrips()
    {
        using var fx = await Repo.CreateAsync();
        var name = OperatingSystem.IsWindows() ? "-odd #na[me] 'x; ö.txt" : "odd\tna\"me ö.txt";
        var file = Path.Combine(fx.Folder, name);
        var original = Enumerable.Range(1, 20).Select(n => $"line {n}\n").ToList();
        await File.WriteAllBytesAsync(file, Encoding.UTF8.GetBytes(string.Concat(original)), Token);
        await fx.Copy.GitAsync(["--literal-pathspecs", "add", "--", name], fx.Folder, ct: Token);
        await fx.Copy.GitAsync(["--literal-pathspecs", "commit", "-q", "-m", "odd name", "--", name], fx.Folder, ct: Token);
        var edited = original.ToList();
        edited[17] = "line 18 edited\n";
        edited.InsertRange(2, ["new a\n", "new b\n"]);
        await File.WriteAllBytesAsync(file, Encoding.UTF8.GetBytes(string.Concat(edited)), Token);

        var diff = await fx.UnstagedAsync(name);
        Assert.Equal(name, diff.Path);
        Assert.Equal(2, diff.Hunks.Count);
        // One of the two inserted lines (the second hunk's new start shifts by 1) and the whole second hunk.
        var newA = diff.ChangedLineIDsInHunk(0)[0];
        await fx.ApplyAsync(diff, [newA, .. diff.ChangedLineIDsInHunk(1)], PatchBuilder.Action.Stage);
        var expected = original.ToList();
        expected[17] = "line 18 edited\n";
        expected.Insert(2, "new a\n");
        Assert.Equal(Encoding.UTF8.GetBytes(string.Concat(expected)), await fx.BlobAsync($":{name}"));

        var staged = await fx.StagedAsync(name);
        Assert.Equal(name, staged.Path);
        Assert.Equal(2, staged.Hunks.Count);
        await fx.ApplyAsync(staged, staged.ChangedLineIDsInHunk(1), PatchBuilder.Action.Unstage);
        var unstaged = original.ToList();
        unstaged.Insert(2, "new a\n");
        Assert.Equal(Encoding.UTF8.GetBytes(string.Concat(unstaged)), await fx.BlobAsync($":{name}"));
    }

    // A read that misses an object of a partial clone throws DiffReadError instead of fetching.
    [Fact]
    public async Task PartialCloneMissingObjectIsTyped()
    {
        using var fx = await Repo.CreateAsync();
        await fx.Copy.GitAsync(["config", "uploadpack.allowFilter", "true"], fx.Folder, ct: Token);
        var clone = Path.Combine(fx.Copy.Folder, "partial");
        await fx.Copy.GitAsync(
            ["clone", "-q", "--filter=blob:none", "--no-checkout", "--", FileUrl(fx.Folder), clone], fx.Copy.Folder,
            ct: Token);
        // The remote it lacks objects of is a folder.
        var unguarded = Fixtures.Unguarded(fx.Copy.Runner.Executable);
        var env = await GitInvocation.ReadEnvironmentAsync(null, fx.Copy.Base, unguarded, clone, ct: Token);

        await Assert.ThrowsAsync<DiffReadError>(() =>
            DiffReader.CommitAsync("HEAD", unguarded, clone, env, ct: Token));
        await Assert.ThrowsAsync<DiffReadError>(() =>
            DiffReader.FileAsync("HEAD", "README.md", unguarded, clone, env, Token));
        // Control: the full repo reads the same objects.
        Assert.NotEmpty(await DiffReader.FileAsync("HEAD", "README.md", fx.Copy.Runner, fx.Folder, fx.ReadEnv, Token));
    }

    // A diff read with whitespace ignored is marked and refuses to build a patch.
    [Fact]
    public async Task WhitespaceFilteredDiffRefusesPatch()
    {
        using var fx = await Repo.CreateAsync();
        var plain = await fx.UnstagedAsync("README.md");
        Assert.False(plain.IgnoresWhitespace);
        var filtered = Assert.Single(await DiffReader.UnstagedAsync(
            fx.Copy.Runner, fx.Folder, fx.ReadEnv, ["README.md"], ignoringWhitespace: true, ct: Token));
        Assert.True(filtered.IgnoresWhitespace);
        var error = Assert.Throws<PatchBuilder.BuildError>(() =>
            PatchBuilder.Patch(filtered, filtered.ChangedLineIDs, PatchBuilder.Action.Stage));
        Assert.Equal(PatchBuilder.BuildErrorKind.WhitespaceFiltered, error.Kind);
    }

    // The M3 gate: with core.autocrlf=true (Git for Windows' default) a CRLF file's blob holds LF, the diff shows only
    // the two changed lines (no CR), staging the first puts exactly that line in the index, and discarding the other
    // reverts only it while every line of the working tree keeps its CRLF.
    [Fact]
    public async Task CrlfFileStagesAndDiscardsLinesWithAutocrlf()
    {
        using var sandbox = await Sandbox.CreateAsync();
        var repo = Path.Combine(sandbox.Root, "crlf");
        await sandbox.GitAsync(["init", "-q", "-b", "main", repo], sandbox.Root);
        await sandbox.GitAsync(["config", "user.name", "Histq Test"], repo);
        await sandbox.GitAsync(["config", "user.email", "test@histq.invalid"], repo);
        // In the repo's own config (the global and system ones are off) and before the file is added.
        await sandbox.GitAsync(["config", "core.autocrlf", "true"], repo);
        const string name = "crlf.txt";
        var file = Path.Combine(repo, name);
        var lines = Enumerable.Range(1, 9).Select(n => $"line {n}").ToArray();
        await File.WriteAllBytesAsync(file, Joined(lines, "\r\n"), Token);
        await sandbox.GitAsync(["add", "--", name], repo);
        await sandbox.GitAsync(["commit", "-q", "-m", "add"], repo);
        async Task<byte[]> IndexBlob() =>
            (await sandbox.Runner.RunAsync(["cat-file", "-p", $":{name}"], repo, sandbox.Base, ct: Token)).Stdout;
        Assert.Equal(Joined(lines, "\n"), await IndexBlob()); // The blob holds LF: autocrlf converted the CRLF.

        var edited = lines.ToArray();
        edited[1] = "line 2 edited";
        edited[6] = "line 7 edited";
        await File.WriteAllBytesAsync(file, Joined(edited, "\r\n"), Token);
        var readEnv = await GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, sandbox.Runner, repo, ct: Token);
        var writeEnv = GitInvocation.Environment(null, sandbox.Base, GitInvocation.Access.Write);
        async Task<IReadOnlyList<FileDiff>> Unstaged() =>
            await DiffReader.UnstagedAsync(sandbox.Runner, repo, readEnv, [name], ct: Token);
        async Task<List<string>> CachedLines() =>
            ChangedLines((await sandbox.Runner.RunAsync(
                ["diff", "--cached", "--", name], repo, sandbox.Base, ct: Token)).Text);
        // A refused patch fails with git's own reason and the half it belongs to (the gate treats them apart).
        async Task Apply(FileDiff diff, IEnumerable<DiffLineID> ids, PatchBuilder.Action action, string half)
        {
            try
            {
                await PatchBuilder.ApplyAsync(
                    PatchBuilder.Patch(diff, ids, action), action, sandbox.Runner, repo, writeEnv, Token);
            }
            catch (GitError error)
            {
                Assert.Fail($"CRLF gate, {half} half: git apply failed: {error.StderrTail}");
            }
        }

        var diff = Assert.Single(await Unstaged());
        Assert.Equal(["-line 2", "+line 2 edited", "-line 7", "+line 7 edited"], Changed(diff));
        Assert.All(diff.Hunks.SelectMany(hunk => hunk.Lines), line => Assert.DoesNotContain((byte)'\r', line.Content));

        // Stage half: the first changed line (its removal and addition).
        await Apply(diff, diff.ChangedLineIDs.Take(2), PatchBuilder.Action.Stage, "stage");
        var cached = await CachedLines();
        Assert.True(
            cached.SequenceEqual(["-line 2", "+line 2 edited"], StringComparer.Ordinal),
            $"CRLF gate, stage half: git diff --cached shows [{string.Join(" | ", cached)}]");
        var stagedLines = lines.ToArray();
        stagedLines[1] = "line 2 edited";
        var stagedBlob = await IndexBlob();
        Assert.True(
            Joined(stagedLines, "\n").AsSpan().SequenceEqual(stagedBlob),
            "CRLF gate, stage half: the index blob is not the LF file with only line 2 edited");

        // Discard half: the other changed line, in the working tree.
        var rest = Assert.Single(await Unstaged());
        Assert.Equal(["-line 7", "+line 7 edited"], Changed(rest));
        await Apply(rest, rest.ChangedLineIDs, PatchBuilder.Action.Discard, "discard");
        var worktree = await File.ReadAllBytesAsync(file, Token);
        Assert.True(
            Joined(stagedLines, "\r\n").AsSpan().SequenceEqual(worktree),
            "CRLF gate, discard half: the working tree is not the CRLF file with only line 2 edited: "
            + Encoding.UTF8.GetString(worktree).Replace("\r", "\\r", StringComparison.Ordinal)
                .Replace("\n", "\\n", StringComparison.Ordinal));
        Assert.Empty(await Unstaged());
        Assert.Equal(["-line 2", "+line 2 edited"], await CachedLines());
    }

    /// <summary>The ids of the changed lines of <paramref name="file"/> whose text starts with <paramref name="prefix"/>.</summary>
    private static List<DiffLineID> LinesStartingWith(FileDiff file, string prefix) =>
        file.ChangedLineIDs
            .Where(id => file.Hunks[id.Hunk].Lines[id.Line].Text.StartsWith(prefix, StringComparison.Ordinal))
            .ToList();

    /// <summary>The changed lines of <paramref name="file"/> as <c>-text</c> / <c>+text</c>, in order.</summary>
    private static List<string> Changed(FileDiff file) =>
        file.ChangedLineIDs.Select(id => file.Hunks[id.Hunk].Lines[id.Line])
            .Select(line => (line.Kind == DiffLineKind.Added ? "+" : "-") + line.Text).ToList();

    /// <summary>The <c>+</c>/<c>-</c> lines of diff output, file headers excluded (a CR stays in its line).</summary>
    private static List<string> ChangedLines(string diff) =>
        diff.Split('\n')
            .Where(line => (line.StartsWith('+') || line.StartsWith('-'))
                           && !line.StartsWith("+++ ", StringComparison.Ordinal)
                           && !line.StartsWith("--- ", StringComparison.Ordinal))
            .ToList();

    /// <summary>Each of <paramref name="lines"/> followed by <paramref name="end"/>, as UTF-8.</summary>
    private static byte[] Joined(IEnumerable<string> lines, string end) =>
        Encoding.UTF8.GetBytes(string.Concat(lines.Select(line => line + end)));

    /// <summary>A <c>file://</c> URL git takes for <paramref name="path"/>: <c>file:///C:/...</c> on Windows.</summary>
    private static string FileUrl(string path) =>
        "file://" + (OperatingSystem.IsWindows() ? "/" + path.Replace('\\', '/') : path);
}
