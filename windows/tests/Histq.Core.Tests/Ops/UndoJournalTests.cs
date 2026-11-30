// Key feature and security tests for the undo journal core, each on a private copy of the dirty `graph` fixture
// (staged, unstaged, renamed, binary and untracked changes, an untracked file named `-rf`): undo of a commit and of a
// discard puts the whole state back (HEAD, branch, index, files), a discard made from a subfolder too; redo replays a
// commit and a discard (refusing once a file it would delete was edited); undo and redo of a stage; a stage between two commits is undone in turn, and one the index moved on from (a
// staged line, a terminal `git add`) is skipped, by redo and in the history Undo shows too. A message edit of HEAD
// keeps its tree, parents, author and the uncommitted changes and is undone (the M3 exit criterion); one of a stale
// hash throws, and one with commit.gpgSign on signs (a signer that cannot run makes it throw). Security: a tampered
// journal whose untracked file would land in a `.git` folder, on a drive, a share, a device name, an alternate data
// stream or above the worktree, or whose recorded symlink points outside it, is refused and writes nothing. Ported
// from UndoJournalTests.swift at fa39b0c (95-235 and 340-424); the branch delete and checkout cases (239, 426) come
// with those operations in M6.
using System.Text;
using System.Text.Json.Nodes;

namespace Histq.Core.Tests;

public sealed class UndoJournalTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A fixture copy and journaled operations on its <c>graph</c> repo; the journal file lives outside the
    /// repo.</summary>
    private sealed class Repo : IDisposable
    {
        private Repo(FixtureCopy copy, string? folder, IReadOnlyDictionary<string, string>? @base = null)
        {
            Copy = copy;
            Folder = copy.Repo("graph");
            Journal = new UndoJournal(Path.Combine(copy.Folder, "state", "undo", "graph.json"));
            Ops = new GitOperations(
                copy.Runner, folder is null ? Folder : Path.Combine(Folder, folder),
                GitInvocation.Environment(null, @base ?? copy.Base, GitInvocation.Access.Write), Journal);
        }

        public FixtureCopy Copy { get; }

        public string Folder { get; }

        public UndoJournal Journal { get; }

        public GitOperations Ops { get; }

        /// <param name="folder">The operations run in this subfolder of the repo (as when a subfolder was opened).</param>
        public static async Task<Repo> CreateAsync(string? folder = null) => new(await Fixtures.CopyAsync(), folder);

        /// <summary>Operations on the same copy and journal with another base environment.</summary>
        public GitOperations WithBase(IReadOnlyDictionary<string, string> @base) =>
            new(Copy.Runner, Folder, GitInvocation.Environment(null, @base, GitInvocation.Access.Write), Journal);

        public Task<string> GitAsync(params string[] args) => Copy.GitAsync(args, Folder, ct: Token);

        /// <summary>HEAD, the branch it is on, the status and both diffs: equal states mean the index and the files came
        /// back too, not just the commit.</summary>
        public async Task<string[]> StateAsync() =>
        [
            await GitAsync("rev-parse", "HEAD"),
            await GitAsync("symbolic-ref", "-q", "HEAD"),
            await GitAsync("status", "--porcelain"),
            await GitAsync("diff", "--cached", "--no-ext-diff", "--binary"),
            await GitAsync("diff", "--no-ext-diff", "--binary"),
        ];

        public byte[] Bytes(string path) => File.ReadAllBytes(Path.Combine(Folder, path));

        public bool Exists(string path) => RepoPath.Lstat(Path.Combine(Folder, path)) != RepoPath.EntryKind.Missing;

        /// <summary>Edits the journal file as an attacker could: every string value <paramref name="old"/> becomes
        /// <paramref name="replacement"/>.</summary>
        public void Tamper(string old, string replacement) =>
            Edit(node => Swap(node, old, replacement));

        /// <summary>Edits the journal file's JSON in place.</summary>
        public void Edit(Action<JsonNode> change)
        {
            var json = JsonNode.Parse(File.ReadAllBytes(Journal.File))!;
            change(json);
            File.WriteAllText(Journal.File, json.ToJsonString());
        }

        /// <summary>Stages the first changed line of <paramref name="path"/> as line staging does (PatchBuilder, not
        /// journaled).</summary>
        public async Task StageFirstLineAsync(string path)
        {
            var readEnv = await GitInvocation.ReadEnvironmentAsync(null, Copy.Base, Copy.Runner, Folder, ct: Token);
            var file = Assert.Single(await DiffReader.UnstagedAsync(Copy.Runner, Folder, readEnv, [path], ct: Token));
            var patch = PatchBuilder.Patch(file, file.ChangedLineIDs.Take(1), PatchBuilder.Action.Stage);
            await PatchBuilder.ApplyAsync(patch, PatchBuilder.Action.Stage, Copy.Runner, Folder, Ops.Env, Token);
        }

        public void Dispose() => Copy.Dispose();

        private static void Swap(JsonNode node, string old, string replacement)
        {
            switch (node)
            {
                case JsonObject obj:
                    foreach (var key in obj.Select(pair => pair.Key).ToList())
                    {
                        if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text) && text == old)
                        {
                            obj[key] = replacement;
                        }
                        else if (obj[key] is { } child)
                        {
                            Swap(child, old, replacement);
                        }
                    }

                    break;
                case JsonArray array:
                    for (var i = 0; i < array.Count; i++)
                    {
                        if (array[i] is JsonValue value && value.TryGetValue<string>(out var text) && text == old)
                        {
                            array[i] = replacement;
                        }
                        else if (array[i] is { } child)
                        {
                            Swap(child, old, replacement);
                        }
                    }

                    break;
            }
        }
    }

    // Undo of a commit moves the branch back and the committed changes are staged again (Swift 95).
    [Fact]
    public async Task UndoCommit()
    {
        using var fx = await Repo.CreateAsync();
        var before = await fx.StateAsync();

        await fx.Ops.CommitAsync("Commit to undo", ct: Token);
        Assert.Equal("Commit to undo", await fx.GitAsync("log", "-1", "--format=%s"));
        Assert.Equal(UndoJournal.Kind.Commit, fx.Journal.Load().NextUndo?.Kind);

        var undone = await fx.Ops.UndoAsync(Token);
        Assert.Equal(UndoJournal.Kind.Commit, undone.Kind);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(undone.Id, fx.Journal.Load().NextRedo?.Id);
    }

    // A message edit of HEAD keeps its tree, parents, author and the uncommitted changes; undo puts HEAD back (Swift
    // 111, the M3 exit criterion).
    [Fact]
    public async Task EditHeadMessageKeepsChanges()
    {
        using var fx = await Repo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "VERSION"), "1.0.2\n", Token);
        await fx.GitAsync("add", "--", "VERSION");
        var guide = Encoding.UTF8.GetString(fx.Bytes("docs/guide.md"));
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "docs", "guide.md"), guide + "unstaged\n", Token);
        var before = await fx.StateAsync();
        var head = before[0];
        string[] authorFormat = ["log", "-1", "--format=%an%x00%ae%x00%ad", "--date=raw"];
        var author = await fx.GitAsync(authorFormat);
        var tree = await fx.GitAsync("rev-parse", "HEAD^{tree}");
        var parents = await fx.GitAsync("log", "-1", "--format=%P");
        // HEAD's author is not the repo's identity, so a copied author is not just the default one.
        var fields = author.Split('\0');
        Assert.False((await fx.GitAsync("var", "GIT_AUTHOR_IDENT")).StartsWith($"{fields[0]} <{fields[1]}>", StringComparison.Ordinal));

        await fx.Ops.EditHeadMessageAsync(head, "Edited subject\n\nBody", ct: Token);
        Assert.Equal("Edited subject", await fx.GitAsync("log", "-1", "--format=%s"));
        Assert.NotEqual(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(tree, await fx.GitAsync("rev-parse", "HEAD^{tree}"));
        Assert.Equal(parents, await fx.GitAsync("log", "-1", "--format=%P"));
        Assert.Equal(author, await fx.GitAsync(authorFormat));
        Assert.Equal(before.Skip(1), (await fx.StateAsync()).Skip(1)); // Staged and unstaged stay as they were.
        Assert.Equal(UndoJournal.Kind.Amend, fx.Journal.Load().NextUndo?.Kind);

        await fx.Ops.UndoAsync(Token);
        Assert.Equal(before, await fx.StateAsync());
    }

    // A message edit of a commit that is no longer HEAD throws and changes nothing (Swift 142).
    [Fact]
    public async Task EditHeadMessageRefusesStaleHash()
    {
        using var fx = await Repo.CreateAsync();
        var parent = await fx.GitAsync("rev-parse", "HEAD~1");
        var before = await fx.StateAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => fx.Ops.EditHeadMessageAsync(parent, "Edited subject", ct: Token));
        Assert.Equal(before, await fx.StateAsync());
    }

    // A message edit of HEAD signs when commit.gpgSign is true (commit-tree alone ignores it): with a signer that cannot
    // run, the edit throws and changes nothing (Swift 153).
    [Fact]
    public async Task EditHeadMessageSignsByDefault()
    {
        using var fx = await Repo.CreateAsync();
        // The fixture base turns signing off at command scope (key 0); turn it on there, and make signing fail.
        var @base = new Dictionary<string, string>(fx.Copy.Base, GitRunner.EnvironmentKeyComparer);
        Assert.Equal("commit.gpgSign", @base["GIT_CONFIG_KEY_0"]);
        @base["GIT_CONFIG_VALUE_0"] = "true";
        await fx.GitAsync("config", "gpg.program", "histq-no-such-signer");
        var ops = fx.WithBase(@base);
        var before = await fx.StateAsync();

        // ProfileDefault reads commit.gpgSign and passes --gpg-sign, so git tries the signer.
        await Assert.ThrowsAnyAsync<Exception>(() => ops.EditHeadMessageAsync(before[0], "Edited subject", ct: Token));
        Assert.Equal(before, await fx.StateAsync());
    }

    // Undo of a discard of everything brings back the tracked and untracked files and the index (Swift 172).
    [Fact]
    public async Task UndoDiscard()
    {
        using var fx = await Repo.CreateAsync();
        var before = await fx.StateAsync();
        string[] paths = ["README.md", "src/app.swift", "image.bin", "untracked.txt", "-rf"];
        var contents = paths.Select(fx.Bytes).ToList();

        await fx.Ops.DiscardAllAsync(includingUntracked: true, Token);
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));

        await fx.Ops.UndoAsync(Token);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(contents, paths.Select(fx.Bytes));
    }

    // Redo of an undone discard of everything throws the tracked and untracked changes away again (the redo path that
    // deletes files, guarded by the content check).
    [Fact]
    public async Task RedoDiscard()
    {
        using var fx = await Repo.CreateAsync();
        await fx.Ops.DiscardAllAsync(includingUntracked: true, Token);
        await fx.Ops.UndoAsync(Token);
        Assert.NotEmpty(await fx.GitAsync("status", "--porcelain"));

        Assert.Equal(UndoJournal.Kind.Discard, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
        Assert.Null(fx.Journal.Load().NextRedo);
    }

    // Redo of a discard refuses once an untracked file it would delete was edited since the undo, and the file stays.
    [Fact]
    public async Task RedoDiscardRefusesEditedUntrackedFile()
    {
        using var fx = await Repo.CreateAsync();
        await fx.Ops.DiscardAllAsync(includingUntracked: true, Token);
        await fx.Ops.UndoAsync(Token);
        var edited = Path.Combine(fx.Folder, "untracked.txt");
        await File.WriteAllTextAsync(edited, "edited after the undo\n", Token);
        var state = await fx.StateAsync();

        Assert.Equal(
            new UndoError(UndoErrorKind.RepositoryChanged),
            await Assert.ThrowsAsync<UndoError>(() => fx.Ops.RedoAsync(Token)));
        Assert.Equal("edited after the undo\n", await File.ReadAllTextAsync(edited, Token));
        Assert.Equal(state, await fx.StateAsync());
        Assert.NotNull(fx.Journal.Load().NextRedo);
    }

    // Undo of a discard of everything made from a subfolder brings back the changes outside it too (Swift 188).
    [Fact]
    public async Task UndoDiscardFromSubfolder()
    {
        using var fx = await Repo.CreateAsync("src");
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "src", "new.txt"), "untracked in src\n", Token);
        var before = await fx.StateAsync();
        string[] paths = ["README.md", "no-newline.txt", "image.bin", "src/app.swift", "src/new.txt", "untracked.txt", "-rf"];
        var contents = paths.Select(fx.Bytes).ToList();

        await fx.Ops.DiscardAllAsync(includingUntracked: true, Token);
        // `reset --hard` reset the whole worktree, `clean` only the subfolder.
        Assert.Equal(
            ["?? -rf", "?? untracked.txt"],
            (await fx.GitAsync("status", "--porcelain")).Split('\n').Order(StringComparer.Ordinal));

        await fx.Ops.UndoAsync(Token);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(contents, paths.Select(fx.Bytes));
    }

    // Undo of a discard of one file made from a subfolder brings that file back (Swift 206).
    [Fact]
    public async Task UndoPartialDiscardFromSubfolder()
    {
        using var fx = await Repo.CreateAsync("src");
        var before = await fx.StateAsync();
        var readme = fx.Bytes("README.md");
        var app = fx.Bytes("src/app.swift");

        await fx.Ops.DiscardAsync(["app.swift"], Token);
        Assert.NotEqual(app, fx.Bytes("src/app.swift"));
        Assert.Equal(readme, fx.Bytes("README.md"));

        await fx.Ops.UndoAsync(Token);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(app, fx.Bytes("src/app.swift"));
    }

    // Undo refuses a tampered journal whose untracked file would land in a .git folder (Swift 223), or, by the Windows
    // rules every host applies to the journal, on a drive, a share or a device, in an alternate data stream, under a
    // reserved device name, with a trailing dot, as GIT~1, or above the worktree through `\` (security), writing nothing.
    [Theory]
    [InlineData(".GIT/hooks/x")]
    [InlineData("sub/.git/hooks/x")]
    [InlineData(".git./hooks/x")]
    [InlineData("GIT~1/hooks/x")]
    [InlineData("notes.txt:hidden")]
    [InlineData("CON")]
    [InlineData("sub/aux.txt")]
    [InlineData("x.")]
    [InlineData(@"C:\histq-undo-x")]
    [InlineData("C:histq-undo-x")]
    [InlineData(@"\\host\share\x")]
    [InlineData(@"\\?\C:\histq-undo-x")]
    [InlineData(@"a\..\x")]
    [InlineData(@"a\..\..\x")]
    [InlineData("../x")]
    public async Task UndoRefusesUnsafeUntrackedPath(string path)
    {
        using var fx = await Repo.CreateAsync();
        // A discard that also moved the index: a refusal after `read-tree` would show in the state.
        await fx.Ops.DiscardAllAsync(includingUntracked: true, Token);
        fx.Tamper("untracked.txt", path);
        var after = await fx.StateAsync();

        Assert.Equal(UndoError.UnsafePath(path), await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Equal(after, await fx.StateAsync());
        Assert.False(fx.Exists(".git/hooks/x") || fx.Exists("sub") || fx.Exists("a") || fx.Exists("untracked.txt"));
        Assert.False(File.Exists(Path.Combine(fx.Copy.Root, "x")));
        Assert.NotNull(fx.Journal.Load().NextUndo);
    }

    // Undo refuses a tampered journal whose recorded untracked symlink points at a share, a device, an absolute path or
    // above the worktree (security): checked before anything moves, so nothing is written, on every host.
    [Theory]
    [InlineData(@"\\host\share\x")]
    [InlineData("//host/share/x")]
    [InlineData(@"\\?\C:\Windows")]
    [InlineData(@"\??\C:\Windows")]
    [InlineData(@"C:\Windows")]
    [InlineData("C:Windows")]
    [InlineData("/etc/passwd")]
    [InlineData("../outside")]
    [InlineData("a/../../outside")]
    [InlineData(@"a\..\..\outside")]
    public async Task UndoRefusesUnsafeSymlinkTarget(string target)
    {
        using var fx = await Repo.CreateAsync();
        await fx.Ops.DiscardAllAsync(includingUntracked: true, Token);
        var blob = await fx.Copy.GitAsync(["hash-object", "-w", "--stdin"], fx.Folder, Encoding.UTF8.GetBytes(target), Token);
        fx.Edit(json =>
        {
            var file = json["undo"]![0]!["content"]!["untracked"]!.AsArray()
                .Single(item => (string?)item!["path"] == "untracked.txt")!;
            file["kind"] = "symlink";
            file["blob"] = blob;
        });
        var after = await fx.StateAsync();

        Assert.Equal(
            UndoError.UnsafePath("untracked.txt"), await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Equal(after, await fx.StateAsync());
        Assert.False(fx.Exists("untracked.txt"));
        Assert.NotNull(fx.Journal.Load().NextUndo);
    }

    // Undo refuses a tampered journal whose tracked path (restored from the recorded stash) would leave the worktree
    // or enter a .git (security), writing nothing.
    [Theory]
    [InlineData(".git/hooks/x")]
    [InlineData(@"C:\x")]
    [InlineData(@"a\..\x")]
    [InlineData("../x")]
    [InlineData("CON")]
    public async Task UndoRefusesUnsafeTrackedPath(string path)
    {
        using var fx = await Repo.CreateAsync();
        await fx.Ops.DiscardAllAsync(includingUntracked: true, Token);
        fx.Edit(json => json["undo"]![0]!["content"]!["paths"]!.AsArray()[0] = path);
        var after = await fx.StateAsync();

        Assert.Equal(UndoError.UnsafePath(path), await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Equal(after, await fx.StateAsync());
        Assert.False(fx.Exists(".git/hooks/x") || fx.Exists("a") || fx.Exists("untracked.txt"));
        Assert.NotNull(fx.Journal.Load().NextUndo);
    }

    // Undo of a discard refuses once a tracked folder was swapped for a link to an outside folder (a junction on
    // Windows, a folder symlink elsewhere): the stash restore would write through it (security, review r4). Refused
    // before anything moves; the outside file keeps its content.
    [Fact]
    public async Task UndoDiscardRefusesAFolderSwappedForALink()
    {
        using var fx = await Repo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fx.Folder, "d"));
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "d", "x"), "TRACKED\n", Token);
        await fx.GitAsync("add", "--", "d/x");
        await fx.GitAsync("commit", "-q", "-m", "Add d/x", "--", "d/x");
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "d", "x"), "EDITED\n", Token);
        await fx.Ops.DiscardAllAsync(includingUntracked: true, Token);

        Directory.Delete(Path.Combine(fx.Folder, "d"), recursive: true);
        var outside = Path.Combine(fx.Copy.Folder, "outside-d");
        Directory.CreateDirectory(outside);
        var file = Path.Combine(outside, "x");
        await File.WriteAllTextAsync(file, "OUTSIDE\n", Token);
        Fixtures.MakeFolderLink(Path.Combine(fx.Folder, "d"), outside);
        var state = await fx.StateAsync();

        Assert.Equal(UndoError.UnsafePath("d/x"), await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Equal(state, await fx.StateAsync());
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(file, Token));
        Assert.NotNull(fx.Journal.Load().NextUndo);
    }

    // On Windows an untracked link to a folder comes back as a folder link with the same target, and redo removes the
    // link again while the folder it points at stays (regression, review r1: it came back as a file link). Skipped
    // off Windows and where Windows refuses to make the link.
    [Fact]
    public async Task UndoRedoDiscardOfFolderLink()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows tells a folder link from a file link.");
        using var fx = await Repo.CreateAsync();
        var link = Path.Combine(fx.Folder, "src-link");
        try
        {
            Directory.CreateSymbolicLink(link, "src");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Assert.Skip($"Windows refused a folder symlink (no Developer Mode or admin): {error.Message}");
        }

        // Core tests run without Histq.Platform's reader: read this test's links from their target.
        var previous = WorkspaceDisk.WindowsReparseReader;
        WorkspaceDisk.WindowsReparseReader = path =>
            path.StartsWith(fx.Folder, StringComparison.OrdinalIgnoreCase) && new FileInfo(path).LinkTarget is { } target
                ? ReparseDataTests.Symlink(target, relative: true)
                : null;
        try
        {
            await fx.Ops.DiscardAllAsync(includingUntracked: true, Token);
            Assert.False(fx.Exists("src-link"));

            await fx.Ops.UndoAsync(Token);
            var restored = new DirectoryInfo(link);
            Assert.True(restored.Attributes.HasFlag(FileAttributes.Directory | FileAttributes.ReparsePoint));
            Assert.Equal("src", restored.LinkTarget);

            await fx.Ops.RedoAsync(Token);
            Assert.False(fx.Exists("src-link"));
            Assert.True(File.Exists(Path.Combine(fx.Folder, "src", "app.swift")));
        }
        finally
        {
            WorkspaceDisk.WindowsReparseReader = previous;
        }
    }

    // An untracked file whose name the Windows rules refuse (the journal's rules on every host) is removed all the
    // same, without an undo entry, so it never blocks the history later; off Windows only, where such a name exists.
    [Theory]
    [InlineData("a.")]
    [InlineData("CON")]
    public async Task RemovingAnUnrecordableFileRecordsNothing(string name)
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows cannot make a file with this name.");
        using var fx = await Repo.CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, name), "x\n", Token);

        await fx.Ops.RemoveUntrackedAsync([name], Token);
        Assert.False(fx.Exists(name));
        Assert.Null(fx.Journal.Load().NextUndo);
    }

    // A stage between two commits is undone in turn: commit, stage, commit (Swift 340).
    [Fact]
    public async Task UndoCommitsAcrossStaging()
    {
        using var fx = await Repo.CreateAsync();
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var stagedBefore = await fx.GitAsync("diff", "--cached", "--name-only");
        Assert.DoesNotContain("README.md", stagedBefore, StringComparison.Ordinal);

        await fx.Ops.CommitAsync("First commit", ct: Token);
        // Journaled too: its entry sits between the two commits.
        await fx.Ops.StageAsync(["README.md"], Token);
        await fx.Ops.CommitAsync("Second commit", ct: Token);

        Assert.Equal("Commit \"Second commit\"", (await fx.Ops.UndoAsync(Token)).Title);
        Assert.Equal(UndoJournal.Kind.Stage, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal("Commit \"First commit\"", (await fx.Ops.UndoAsync(Token)).Title);
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(stagedBefore, await fx.GitAsync("diff", "--cached", "--name-only"));
    }

    // Undo of a stage puts the index back; redo stages again (Swift 360).
    [Fact]
    public async Task UndoRedoStage()
    {
        using var fx = await Repo.CreateAsync();
        var before = await fx.GitAsync("write-tree");
        await fx.Ops.StageAsync(["README.md"], Token);
        var staged = await fx.GitAsync("write-tree");
        Assert.NotEqual(before, staged);

        Assert.Equal(UndoJournal.Kind.Stage, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(before, await fx.GitAsync("write-tree"));
        Assert.Equal(UndoJournal.Kind.Stage, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal(staged, await fx.GitAsync("write-tree"));
    }

    // A stage the index moved on from (a staged line, a terminal git add) is skipped: undo takes the commit under it
    // (Swift 375).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UndoSkipsStaleStage(bool lineStage)
    {
        using var fx = await Repo.CreateAsync();
        var head = await fx.GitAsync("rev-parse", "HEAD");
        await fx.Ops.CommitAsync("First commit", ct: Token);
        await fx.Ops.StageAsync(["no-newline.txt"], Token);
        if (lineStage)
        {
            await fx.StageFirstLineAsync("README.md");
        }
        else
        {
            await fx.GitAsync("add", "--", "README.md");
        }

        var index = await fx.GitAsync("write-tree");

        Assert.Equal("Commit \"First commit\"", (await fx.Ops.UndoAsync(Token)).Title);
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(index, await fx.GitAsync("write-tree")); // What was staged stays staged.
        Assert.Null(fx.Journal.Load().NextUndo);
        Assert.Equal(UndoJournal.Kind.Commit, fx.Journal.Load().NextRedo?.Kind);
    }

    // Redo skips an undone stage the index moved on from and redoes the commit under it (Swift 393).
    [Fact]
    public async Task RedoSkipsStaleStage()
    {
        using var fx = await Repo.CreateAsync();
        await fx.Ops.StageAsync(["README.md"], Token);
        await fx.Ops.CommitAsync("Staged commit", ct: Token);
        var committed = await fx.GitAsync("rev-parse", "HEAD");
        await fx.Ops.UndoAsync(Token);
        Assert.Equal(UndoJournal.Kind.Stage, (await fx.Ops.UndoAsync(Token)).Kind);
        await fx.GitAsync("add", "--", "no-newline.txt");
        var index = await fx.GitAsync("write-tree");

        Assert.Equal("Commit \"Staged commit\"", (await fx.Ops.RedoAsync(Token)).Title);
        Assert.Equal(committed, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(index, await fx.GitAsync("write-tree"));
        Assert.Null(fx.Journal.Load().NextRedo);
    }

    // The history Undo shows names the commit under a stale stage, and a fresh stage as itself; reading drops nothing
    // from the file (Swift 411).
    [Fact]
    public async Task HistorySkipsStaleStage()
    {
        using var fx = await Repo.CreateAsync();
        await fx.Ops.CommitAsync("First commit", ct: Token);
        await fx.Ops.StageAsync(["no-newline.txt"], Token);
        Assert.Equal(UndoJournal.Kind.Stage, (await fx.Journal.LoadAsync(fx.Ops)).NextUndo?.Kind);

        await fx.StageFirstLineAsync("README.md");
        var file = File.ReadAllBytes(fx.Journal.File);
        Assert.Equal("Commit \"First commit\"", (await fx.Journal.LoadAsync(fx.Ops)).NextUndo?.Title);
        Assert.Equal(UndoJournal.Kind.Stage, fx.Journal.Load().NextUndo?.Kind);
        Assert.Equal(file, File.ReadAllBytes(fx.Journal.File));
    }
}

/// <summary>
/// The journal's size caps (regression, review r2), on hand-made entries. They serialize megabytes, so they run in the
/// collection of the file-watching tests, never beside them: the load would delay the watcher's events past their
/// settle time.
/// </summary>
[Collection(RepoWatcherTests.Collection)]
public sealed class UndoJournalSizeTests
{
    // A save that would pass MaxFileSize drops the oldest entries but never the one just added, and the file reads
    // back (regression, review r2).
    [Fact]
    public void SaveKeepsTheFileUnderItsCap()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var journal = new UndoJournal(Path.Combine(folder, "undo.json"));
            var state = new UndoJournal.State();
            // About 1.7 MB each (under MaxEntrySize), 10 MB together.
            state.UndoEntries.AddRange(Enumerable.Range(0, 6).Select(_ => BigEntry(20_000)));
            var oldest = state.UndoEntries[0].Id;
            var added = state.UndoEntries[^1];
            Assert.True(
                SwiftJson.Serialize(state, SwiftJsonFormatting.None, SwiftJson.Iso8601Options).Length > UndoJournal.MaxFileSize);

            journal.Save(state, added);
            Assert.True(new FileInfo(journal.File).Length <= UndoJournal.MaxFileSize);
            var loaded = journal.Load();
            Assert.Equal(added.Id, loaded.NextUndo?.Id);
            Assert.InRange(loaded.Undo.Count, 1, 5);
            Assert.DoesNotContain(loaded.Undo, entry => entry.Id == oldest);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // An entry larger than MaxEntrySize is not appended and the history stays as it was, redo list and pending
    // operation included (regression, review r2).
    [Fact]
    public void AppendRefusesAnOversizeEntry()
    {
        var journal = new UndoJournal(Path.Combine(Path.GetTempPath(), $"HistqUnused-{Guid.NewGuid():N}.json"));
        var state = new UndoJournal.State();
        var kept = BigEntry(1);
        var redo = BigEntry(1);
        state.UndoEntries.Add(kept);
        state.RedoEntries.Add(redo);
        state.Pending = new UndoJournal.Pending(UndoJournal.Kind.Commit, "Commit", UndoJournal.Mode.Index, kept.Before, "merge");

        Assert.False(journal.Append(BigEntry(30_000), state));
        Assert.Equal([kept.Id], state.Undo.Select(entry => entry.Id));
        Assert.Equal([redo.Id], state.Redo.Select(entry => entry.Id));
        Assert.NotNull(state.Pending);
        Assert.True(journal.Append(BigEntry(1), state));
    }

    /// <summary>A discard entry recording <paramref name="files"/> untracked files (about 85 bytes each in the file).</summary>
    private static UndoJournal.Entry BigEntry(int files)
    {
        var oid = new string('a', 40);
        var snapshot = new UndoJournal.Snapshot(new UndoJournal.Head("refs/heads/main", oid), [], oid);
        var untracked = Enumerable.Range(0, files)
            .Select(i => new UndoJournal.UntrackedFile($"files/{i:D6}.txt", oid, UndoJournal.FileKind.Regular)).ToList();
        return new UndoJournal.Entry(
            Guid.NewGuid(), UndoJournal.Kind.Discard, "Discard all changes", DateTimeOffset.UtcNow, UndoJournal.Mode.Discard,
            snapshot, snapshot, new UndoJournal.Content(["."], untracked, RemovesUntracked: true));
    }
}
