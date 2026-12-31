// Key feature and security tests for the undo journal core, each on a private copy of the dirty `graph` fixture
// (staged, unstaged, renamed, binary and untracked changes, an untracked file named `-rf`): undo of a commit and of a
// discard puts the whole state back (HEAD, branch, index, files), a discard made from a subfolder too; redo replays a
// commit and a discard (refusing once a file it would delete was edited); undo and redo of a stage and an unstage; the
// journals of 0.9.1 that the Rust core wrote again hold the same entries; a stage between two commits is undone in turn,
// and one the index moved on from (a staged line, a terminal `git add`) is skipped, by redo and in the history Undo
// shows too. A message edit of HEAD
// keeps its tree, parents, author and the uncommitted changes and is undone (the M3 exit criterion); one of a stale
// hash throws, and one with commit.gpgSign on signs (a signer that cannot run makes it throw). Security: a tampered
// journal whose untracked file would land in a `.git` folder, on a drive, a share, a device name, an alternate data
// stream or above the worktree, or whose recorded symlink points outside it, is refused and writes nothing. Stashes:
// undo and redo of a save (from a subfolder too), a partial save, a drop, an apply (keeping a staged hunk; a rename)
// and a pop each come back to the same HEAD, index and files; a conflicting apply or pop keeps the stash, and an empty
// push or an apply into a renamed file records nothing; a tampered stash entry (a short hash, `..`, a drive, an
// alternate data stream, `.git`) or a stashed folder swapped for a link is refused. Resolves (M7): undo of a resolved
// file brings back its three stages and markers and redo resolves it again, undo refuses once the file was edited, the
// merge's own undo outlives the resolves, and undo or redo refuse once the file's folder was swapped for a link.
// History operations: every journaled checkout (clean, carried, auto-stashed, tracking, detached), branch
// create/rename/delete, tag create (lightweight, annotated) and delete, merge, rebase, cherry-pick, revert and reset
// (soft, mixed, hard) undoes and redoes to equal HEAD, refs, index and files; a tampered upstream remote or tag is
// refused; a commit made outside Histq, or a stale stage over a checkout, makes undo refuse
// with RepositoryChanged; a stopped merge is pending until its continue records one entry, also across a stash drop,
// apply or pop, and its abort forgets the pending entry; a stash push that ends a stopped merge (a pull's holding
// its auto-stash too) records nothing; an auto-stash records no stash entry. Apply as commits (am): a 2-patch series
// is one entry that undoes and redoes; a stopped series is pending until the continue that completes it records one
// entry, its abort forgets it, and a skip into the next conflicting patch drops the skipped patch's resolves; its
// continue or skip is refused when a remaining patch writes below a link, or when the session holds apply options.
// Ported from UndoJournalTests.swift at fa39b0c (95-235 and 340-424), at 52c12c9 (239, 252, 267, 282, 296, 310, 426,
// 477, 495, 523, 550, 568, 646, 666, 708, 745, 776, 795, 811, 846), at 888c259 (596) and at d4011a0 (859, 879, 892),
// and PatchFileTests.swift at 888c259 (214).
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
        private Repo(
            FixtureCopy copy, string? folder, string fixture = "graph", IReadOnlyDictionary<string, string>? @base = null)
        {
            Copy = copy;
            Folder = copy.Repo(fixture);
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
        /// <param name="fixture">The fixture repo (<c>graph</c>, or <c>conflict</c> with its stopped merge).</param>
        public static async Task<Repo> CreateAsync(string? folder = null, string fixture = "graph") =>
            new(await Fixtures.CopyAsync(), folder, fixture);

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

        /// <summary>Every branch and tag with its value and upstream: with <see cref="StateAsync"/>, a state the
        /// branch and tag operations change.</summary>
        public Task<string> RefsAsync() =>
            GitAsync("for-each-ref", "--format=%(refname) %(objectname) %(upstream)", "refs/heads", "refs/tags");

        /// <summary>Drops the fixture's WIP (the stashes stay).</summary>
        public async Task CleanAsync()
        {
            await GitAsync("reset", "-q", "--hard");
            await GitAsync("clean", "-fdq");
        }

        /// <summary>The stash commits, <c>stash@{0}</c> first.</summary>
        public async Task<string[]> StashesAsync() =>
            (await GitAsync("stash", "list", "--format=%H")).Split('\n', StringSplitOptions.RemoveEmptyEntries);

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

        public Task<Dictionary<string, string>> ReadEnvAsync() =>
            GitInvocation.ReadEnvironmentAsync(null, Copy.Base, Copy.Runner, Folder, ct: Token);

        /// <summary>Stages the first changed line of <paramref name="path"/> as line staging does (PatchBuilder, not
        /// journaled).</summary>
        public async Task StageFirstLineAsync(string path)
        {
            var readEnv = await ReadEnvAsync();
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
        var recorded = fx.Journal.Load().NextUndo;
        Assert.Equal(UndoJournal.Kind.Commit, recorded?.Kind);

        var undone = await fx.Ops.UndoAsync(Token);
        Assert.Equal((recorded?.Id, recorded?.Title, recorded?.Date), (undone.Id, undone.Title, undone.Date));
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

    // Undo of an unstage stages the same content again (a new file, and a file that is also edited since); redo unstages
    // it again. The files never change.
    [Fact]
    public async Task UndoRedoUnstage()
    {
        using var fx = await Repo.CreateAsync();
        var before = await fx.StateAsync();
        await fx.Ops.UnstageAsync(["staged.txt", "src/app.swift"], Token);
        var unstaged = await fx.StateAsync();
        Assert.Contains("?? staged.txt", unstaged[2], StringComparison.Ordinal);
        Assert.Contains(" M src/app.swift", unstaged[2], StringComparison.Ordinal);

        Assert.Equal(UndoJournal.Kind.Unstage, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(UndoJournal.Kind.Unstage, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal(unstaged, await fx.StateAsync());
    }

    // A journal of 0.9.1, of either app, once the Rust core wrote it again.
    [Theory]
    [InlineData("swift")]
    [InlineData("cs")]
    public void JournalWrittenByTheCore(string app)
    {
        var states = new[] { $"{app}-0.9.1.json", $"{app}-0.9.1.rust.json" }.Select(name =>
        {
            var state = new UndoJournal(Path.Combine(AppContext.BaseDirectory, "UndoFixtures", name)).Load();
            Assert.Equal((36, 3), (state.Undo.Count, state.Redo.Count));
            return Encoding.UTF8.GetString(
                SwiftJson.Serialize(state, SwiftJsonFormatting.None, SwiftJson.Iso8601Options));
        }).ToArray();
        Assert.Equal(states[0], states[1]);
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
        // As the app reads it: with the read environment, and without a journal in the operations.
        var reader = new GitOperations(fx.Copy.Runner, fx.Folder, await fx.ReadEnvAsync());
        Assert.Equal("Commit \"First commit\"", (await fx.Journal.LoadAsync(reader)).NextUndo?.Title);
        Assert.Equal(UndoJournal.Kind.Stage, fx.Journal.Load().NextUndo?.Kind);
        Assert.Equal(file, File.ReadAllBytes(fx.Journal.File));
    }

    // Undo of a stash save (from the top or a subfolder) brings back the staged, unstaged, renamed, binary and untracked
    // changes and drops only that stash; redo saves it again (Swift 495, at 52c12c9).
    [Theory]
    [InlineData(null)]
    [InlineData("src")]
    public async Task UndoRedoStashSave(string? folder)
    {
        using var fx = await Repo.CreateAsync(folder);
        var before = await fx.StateAsync();
        string[] paths = ["README.md", "src/app.swift", "image.bin", "staged.txt", "new-name.txt", "untracked.txt", "-rf"];
        var contents = paths.Select(fx.Bytes).ToList();
        var older = await fx.StashesAsync();

        await fx.Ops.StashPushAsync("to undo", ct: Token);
        var saved = await fx.StateAsync();
        var stashes = await fx.StashesAsync();
        Assert.Equal(older, stashes.Skip(1));
        Assert.False(fx.Exists("untracked.txt") || fx.Exists("staged.txt"));
        Assert.Equal(UndoJournal.Kind.StashSave, fx.Journal.Load().NextUndo?.Kind);

        Assert.Equal(UndoJournal.Kind.StashSave, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(before, await fx.StateAsync()); // Staged stays staged, unstaged and untracked come back.
        Assert.Equal(contents, paths.Select(fx.Bytes));
        Assert.Equal(older, await fx.StashesAsync());

        Assert.Equal(UndoJournal.Kind.StashSave, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal(saved, await fx.StateAsync());
        Assert.Equal(stashes, await fx.StashesAsync());
    }

    // A partial stash, undone and redone, leaves another file's staged and unstaged content as they were (Swift 523).
    [Fact]
    public async Task PartialStashKeepsOtherStagedFile()
    {
        using var fx = await Repo.CreateAsync();
        // src/app.swift is staged and edited after (`MM`).
        var staged = await fx.GitAsync("show", ":src/app.swift");
        var app = fx.Bytes("src/app.swift");
        Assert.Equal("src/app.swift", await fx.GitAsync("diff", "--name-only", "--", "src/app.swift"));
        var before = await fx.StateAsync();
        var readme = fx.Bytes("README.md");

        await fx.Ops.StashPushAsync(paths: ["README.md"], ct: Token);
        var saved = await fx.StateAsync();
        Assert.Empty(await fx.GitAsync("diff", "--name-only", "--", "README.md"));
        Assert.Equal(staged, await fx.GitAsync("show", ":src/app.swift"));
        Assert.Equal(app, fx.Bytes("src/app.swift"));

        await fx.Ops.UndoAsync(Token);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(readme, fx.Bytes("README.md"));

        await fx.Ops.RedoAsync(Token);
        Assert.Equal(saved, await fx.StateAsync());
        Assert.Equal(staged, await fx.GitAsync("show", ":src/app.swift"));
        Assert.Equal(app, fx.Bytes("src/app.swift"));
    }

    // A stash push of a path from a subfolder takes its staged and unstaged changes out of the worktree into the new
    // top stash (regression: git 2.54 run from the subfolder saved the stash and left the changes); undo and redo
    // return the same states.
    [Fact]
    public async Task PartialStashFromSubfolder()
    {
        using var fx = await Repo.CreateAsync("src");
        var app = await fx.GitAsync("hash-object", "--", "src/app.swift");
        var before = await fx.StateAsync();
        var older = await fx.StashesAsync();

        await fx.Ops.StashPushAsync(paths: ["app.swift"], ct: Token);
        var saved = await fx.StateAsync();
        Assert.Empty(await fx.GitAsync("status", "--porcelain", "--", "src/app.swift"));
        Assert.Equal(older, (await fx.StashesAsync()).Skip(1));
        Assert.Equal(app, await fx.GitAsync("rev-parse", "stash@{0}:src/app.swift"));
        Assert.Equal(UndoJournal.Kind.StashSave, fx.Journal.Load().NextUndo?.Kind);

        Assert.Equal(UndoJournal.Kind.StashSave, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(older, await fx.StashesAsync());

        Assert.Equal(UndoJournal.Kind.StashSave, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal(saved, await fx.StateAsync());
        Assert.Empty(await fx.GitAsync("status", "--porcelain", "--", "src/app.swift"));
    }

    // A stash push with nothing to stash records nothing (Swift 550; its auto-stash half is AutostashRecordsNoStashEntry).
    [Fact]
    public async Task EmptyStashPushRecordsNothing()
    {
        using var fx = await Repo.CreateAsync();
        await fx.GitAsync("reset", "-q", "--hard");
        await fx.GitAsync("clean", "-fdq");
        var older = await fx.StashesAsync();

        await fx.Ops.StashPushAsync(ct: Token);
        Assert.Equal(older, await fx.StashesAsync());
        Assert.Null(fx.Journal.Load().NextUndo);
    }

    // Undo of a stash drop stores it back at the top with its message; redo drops it again (Swift 477).
    [Fact]
    public async Task UndoRedoStashDrop()
    {
        using var fx = await Repo.CreateAsync();
        var older = await fx.StashesAsync();
        var message = (await fx.GitAsync("log", "-g", "--format=%gs", "refs/stash")).Split('\n')[1];

        await fx.Ops.StashDropAsync(older[1], Token);
        Assert.Equal([older[0]], await fx.StashesAsync());
        Assert.Equal(UndoJournal.Kind.StashDrop, fx.Journal.Load().NextUndo?.Kind);

        Assert.Equal(UndoJournal.Kind.StashDrop, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal([older[1], older[0]], await fx.StashesAsync());
        Assert.Equal(message, await fx.GitAsync("log", "-g", "-1", "--format=%gs", "refs/stash"));
        Assert.Equal(UndoJournal.Kind.StashDrop, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal([older[0]], await fx.StashesAsync());
    }

    // Undo of a stash apply keeps a staged edit in another hunk of the applied file and an unrelated change, and the
    // stash list; redo applies again (Swift 666).
    [Fact]
    public async Task UndoRedoStashApplyKeepsStagedHunk()
    {
        using var fx = await Repo.CreateAsync();
        await fx.GitAsync("reset", "-q", "--hard");
        await fx.GitAsync("clean", "-fdq");
        var lines = Enumerable.Range(1, 60).Select(i => $"line {i}\n").ToList();
        var file = Path.Combine(fx.Folder, "long.txt");
        await File.WriteAllTextAsync(file, string.Concat(lines), Token);
        await fx.GitAsync("add", "--", "long.txt");
        await fx.GitAsync("commit", "-q", "-m", "Long file");
        // The stash edits line 1; then line 50 is staged and README.md edited.
        await File.WriteAllTextAsync(file, "line one\n" + string.Concat(lines.Skip(1)), Token);
        await fx.GitAsync("stash", "push", "-q", "-m", "first line");
        var stashes = await fx.StashesAsync();
        await File.WriteAllTextAsync(file, string.Concat(lines.Take(49).Append("line fifty\n").Concat(lines.Skip(50))), Token);
        await fx.GitAsync("add", "--", "long.txt");
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "README.md"), "unrelated\n", Token);
        var before = await fx.StateAsync();
        var staged = await fx.GitAsync("show", ":long.txt");

        Assert.Equal(new GitOperations.StashApplyOutcome(true, true), await fx.Ops.StashApplyAsync(stashes[0], Token));
        var applied = await fx.StateAsync();
        var both = Encoding.UTF8.GetString(fx.Bytes("long.txt"));
        Assert.StartsWith("line one\n", both, StringComparison.Ordinal);
        Assert.Contains("line fifty\n", both, StringComparison.Ordinal);

        Assert.Equal(UndoJournal.Kind.StashApply, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(staged, await fx.GitAsync("show", ":long.txt"));
        Assert.Equal("unrelated\n"u8.ToArray(), fx.Bytes("README.md"));
        Assert.Equal(stashes, await fx.StashesAsync());

        Assert.Equal(UndoJournal.Kind.StashApply, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal(applied, await fx.StateAsync());
        Assert.Equal(both, Encoding.UTF8.GetString(fx.Bytes("long.txt")));
        Assert.Equal(stashes, await fx.StashesAsync());
    }

    // Undo of a stash apply that renames a file brings the old path back and removes the new one (Swift 708).
    [Fact]
    public async Task UndoStashApplyRename()
    {
        using var fx = await Repo.CreateAsync();
        await fx.GitAsync("reset", "-q", "--hard");
        await fx.GitAsync("clean", "-fdq");
        var guide = fx.Bytes("docs/guide.md");
        await fx.GitAsync("mv", "docs/guide.md", "docs/manual.md");
        await fx.GitAsync("stash", "push", "-q");
        var before = await fx.StateAsync();

        await fx.Ops.StashApplyAsync((await fx.StashesAsync())[0], Token);
        Assert.True(fx.Exists("docs/manual.md") && !fx.Exists("docs/guide.md"));

        await fx.Ops.UndoAsync(Token);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal(guide, fx.Bytes("docs/guide.md"));
        Assert.False(fx.Exists("docs/manual.md"));
    }

    // A stash apply whose edit lands in a file renamed since (merge-ort follows the rename, outside the stash's paths)
    // applies but records nothing (Swift 795).
    [Fact]
    public async Task StashApplyIntoRenamedFileRecordsNothing()
    {
        using var fx = await Repo.CreateAsync();
        await fx.GitAsync("reset", "-q", "--hard");
        await fx.GitAsync("clean", "-fdq");
        await fx.GitAsync("mv", "docs/guide.md", "docs/manual.md");
        await fx.GitAsync("commit", "-q", "-m", "Rename guide");

        // stash@{1} edits docs/guide.md.
        Assert.Equal(
            new GitOperations.StashApplyOutcome(true, false),
            await fx.Ops.StashApplyAsync((await fx.StashesAsync())[1], Token));
        Assert.Equal(" M docs/manual.md", await fx.GitAsync("status", "--porcelain"));
        Assert.Null(fx.Journal.Load().NextUndo);
    }

    // Undo of a stash pop stores the stash back once with its message and removes its untracked file; redo pops it
    // again (Swift 745).
    [Fact]
    public async Task UndoRedoStashPop()
    {
        using var fx = await Repo.CreateAsync();
        await fx.GitAsync("reset", "-q", "--hard");
        await fx.GitAsync("clean", "-fdq");
        var before = await fx.StateAsync();
        var older = await fx.StashesAsync();
        var message = await fx.GitAsync("log", "-g", "-1", "--format=%gs", "refs/stash");

        // stash@{0} edits VERSION and holds the untracked scratch.txt.
        Assert.Equal(new GitOperations.StashApplyOutcome(true, true), await fx.Ops.StashPopAsync(older[0], Token));
        Assert.Equal([older[1]], await fx.StashesAsync());
        Assert.True(fx.Exists("scratch.txt"));
        var popped = await fx.StateAsync();

        Assert.Equal(UndoJournal.Kind.StashPop, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(older, await fx.StashesAsync());
        Assert.Equal(message, await fx.GitAsync("log", "-g", "-1", "--format=%gs", "refs/stash"));
        Assert.Equal(before, await fx.StateAsync());
        Assert.False(fx.Exists("scratch.txt"));
        Assert.Null(fx.Journal.Load().NextUndo);

        Assert.Equal(UndoJournal.Kind.StashPop, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal([older[1]], await fx.StashesAsync());
        Assert.Equal(popped, await fx.StateAsync());
        Assert.Equal(UndoJournal.Kind.StashPop, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(older, await fx.StashesAsync());
    }

    // A conflicting stash apply or pop (from the top or a subfolder) leaves the conflict, keeps the stash, records
    // nothing and is not undoable (Swift 776).
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "src")]
    [InlineData(true, "src")]
    public async Task ConflictingStashApplyKeepsTheStash(bool pop, string? folder)
    {
        using var fx = await Repo.CreateAsync(folder);
        await fx.GitAsync("reset", "-q", "--hard");
        await fx.GitAsync("clean", "-fdq");
        // stash@{0} changes VERSION from 1.0.1 to 1.0.2.
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "VERSION"), "1.0.3\n", Token);
        await fx.GitAsync("commit", "-q", "-a", "-m", "Competing version");
        var older = await fx.StashesAsync();

        var outcome = pop ? await fx.Ops.StashPopAsync(older[0], Token) : await fx.Ops.StashApplyAsync(older[0], Token);
        Assert.Equal(new GitOperations.StashApplyOutcome(false, false), outcome);
        Assert.NotEmpty(await fx.GitAsync("ls-files", "--unmerged"));
        Assert.Equal(older, await fx.StashesAsync());
        Assert.Null(fx.Journal.Load().NextUndo);
    }

    // Undo refuses a tampered stash entry, a short stash hash or a path that leaves the worktree (`..`, a drive, an
    // alternate data stream, a .git folder), and changes nothing (Swift 646; the Windows rules on every host).
    [Theory]
    [InlineData(null)]
    [InlineData("../x")]
    [InlineData(@"a\..\..\x")]
    [InlineData(@"C:\histq-undo-x")]
    [InlineData("C:histq-undo-x")]
    [InlineData("notes.txt:hidden")]
    [InlineData(".git/hooks/x")]
    public async Task UndoRefusesTamperedStash(string? path)
    {
        using var fx = await Repo.CreateAsync();
        await fx.Ops.StashPushAsync(ct: Token);
        var stashes = await fx.StashesAsync();
        fx.Tamper(path is null ? stashes[0] : "README.md", path ?? stashes[0][..12]);
        var state = await fx.StateAsync();
        var journal = File.ReadAllBytes(fx.Journal.File);

        Assert.Equal(
            path is null ? new UndoError(UndoErrorKind.UnreadableJournal) : UndoError.UnsafePath(path),
            await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Equal(state, await fx.StateAsync());
        Assert.Equal(stashes, await fx.StashesAsync());
        Assert.Equal(journal, File.ReadAllBytes(fx.Journal.File));
        Assert.False(fx.Exists(".git/hooks/x") || fx.Exists("a") || fx.Exists("notes.txt"));
        Assert.False(File.Exists(Path.Combine(fx.Copy.Root, "x")));
    }

    // Undo of a stash save refuses once a stashed folder was swapped for a link to an outside folder (a junction on
    // Windows, a folder symlink elsewhere): putting the file back would write through it (security). Refused before
    // anything moves; the outside file keeps its content and the stash stays.
    [Fact]
    public async Task UndoStashSaveRefusesAFolderSwappedForALink()
    {
        using var fx = await Repo.CreateAsync();
        Directory.CreateDirectory(Path.Combine(fx.Folder, "d"));
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "d", "x"), "TRACKED\n", Token);
        await fx.GitAsync("add", "--", "d/x");
        await fx.GitAsync("commit", "-q", "-m", "Add d/x", "--", "d/x");
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "d", "x"), "EDITED\n", Token);
        await fx.Ops.StashPushAsync(ct: Token);
        Assert.Equal(UndoJournal.Kind.StashSave, fx.Journal.Load().NextUndo?.Kind);

        Directory.Delete(Path.Combine(fx.Folder, "d"), recursive: true);
        var outside = Path.Combine(fx.Copy.Folder, "outside-d");
        Directory.CreateDirectory(outside);
        var file = Path.Combine(outside, "x");
        await File.WriteAllTextAsync(file, "OUTSIDE\n", Token);
        Fixtures.MakeFolderLink(Path.Combine(fx.Folder, "d"), outside);
        var stashes = await fx.StashesAsync();

        Assert.Equal(UndoError.UnsafePath("d/x"), await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(file, Token));
        Assert.Equal(stashes, await fx.StashesAsync());
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(Path.Combine(fx.Folder, "d")));
        Assert.NotNull(fx.Journal.Load().NextUndo);
    }

    // History operations (M4).

    // Each journaled checkout, branch, tag, merge, rebase, cherry-pick, revert and reset is undone back to the same HEAD,
    // branch, index, files, branches and tags (local changes too: carried, auto-stashed, thrown away by a hard reset),
    // and redone to the same state it left (Swift 252, 267, 282, 296 and the operations' undo).
    [Theory]
    [InlineData("checkout", UndoJournal.Kind.Checkout)]
    [InlineData("checkout-carry", UndoJournal.Kind.Checkout)]
    [InlineData("checkout-stash", UndoJournal.Kind.Checkout)]
    [InlineData("checkout-tracking", UndoJournal.Kind.Checkout)]
    [InlineData("checkout-commit", UndoJournal.Kind.Checkout)]
    [InlineData("create-branch", UndoJournal.Kind.CreateBranch)]
    [InlineData("create-branch-checkout", UndoJournal.Kind.CreateBranch)]
    [InlineData("rename-branch", UndoJournal.Kind.RenameBranch)]
    [InlineData("delete-branch", UndoJournal.Kind.DeleteBranch)]
    [InlineData("create-tag", UndoJournal.Kind.CreateTag)]
    [InlineData("create-annotated-tag", UndoJournal.Kind.CreateTag)]
    [InlineData("delete-tag", UndoJournal.Kind.DeleteTag)]
    [InlineData("merge", UndoJournal.Kind.Merge)]
    [InlineData("rebase", UndoJournal.Kind.Rebase)]
    [InlineData("cherry-pick", UndoJournal.Kind.CherryPick)]
    [InlineData("revert", UndoJournal.Kind.Revert)]
    [InlineData("reset-soft", UndoJournal.Kind.Reset)]
    [InlineData("reset-mixed", UndoJournal.Kind.Reset)]
    [InlineData("reset-hard", UndoJournal.Kind.Reset)]
    public async Task UndoRedoHistoryOperation(string operation, UndoJournal.Kind kind)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        // side (from main) adds side.txt; main then adds main.txt.
        await fx.GitAsync("switch", "-q", "-c", "side");
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "side.txt"), "side\n", Token);
        await fx.GitAsync("add", "--", "side.txt");
        await fx.GitAsync("commit", "-q", "-m", "Side");
        var side = await fx.GitAsync("rev-parse", "HEAD");
        await fx.GitAsync("switch", "-q", "main");
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "main.txt"), "main\n", Token);
        await fx.GitAsync("add", "--", "main.txt");
        await fx.GitAsync("commit", "-q", "-m", "Main");
        var main = await fx.GitAsync("rev-parse", "HEAD");
        if (operation is "checkout-carry" or "checkout-stash" or "reset-hard")
        {
            await File.WriteAllTextAsync(Path.Combine(fx.Folder, "README.md"), "local readme\n", Token);
        }

        // StateAsync's parts, with a detached HEAD too (`--symbolic-full-name` prints HEAD there), and the refs.
        async Task<string[]> StateAndRefsAsync() =>
        [
            await fx.GitAsync("rev-parse", "HEAD", "--symbolic-full-name", "HEAD"),
            await fx.GitAsync("status", "--porcelain"),
            await fx.GitAsync("diff", "--cached", "--no-ext-diff", "--binary"),
            await fx.GitAsync("diff", "--no-ext-diff", "--binary"),
            await fx.RefsAsync(),
        ];
        var before = await StateAndRefsAsync();

        await (operation switch
        {
            "checkout" => fx.Ops.CheckoutAsync("develop", ct: Token),
            "checkout-carry" => fx.Ops.CheckoutAsync("side", GitOperations.AutostashMode.Carry, Token),
            "checkout-stash" => fx.Ops.CheckoutAsync("side", GitOperations.AutostashMode.Stash, Token),
            "checkout-tracking" => fx.Ops.CheckoutTrackingAsync("origin/feature", "tracking", ct: Token),
            "checkout-commit" => fx.Ops.CheckoutCommitAsync(await fx.GitAsync("rev-parse", "v0.1^{commit}"), Token),
            "create-branch" => fx.Ops.CreateBranchAsync("topic", "side", ct: Token),
            "create-branch-checkout" => fx.Ops.CreateBranchAsync("topic", "side", checkout: true, Token),
            "rename-branch" => fx.Ops.RenameBranchAsync("side", "renamed", Token),
            "delete-branch" => fx.Ops.DeleteBranchAsync("feature", force: true, Token),
            "create-tag" => fx.Ops.CreateTagAsync("lightweight", "side", ct: Token),
            "create-annotated-tag" => fx.Ops.CreateTagAsync("annotated", "HEAD", "Release notes\n", Token),
            "delete-tag" => fx.Ops.DeleteTagAsync("v1.0", Token),
            "merge" => fx.Ops.MergeAsync("side", ct: Token),
            "rebase" => fx.Ops.RebaseAsync("side", ct: Token),
            "cherry-pick" => fx.Ops.CherryPickAsync([side], ct: Token),
            "revert" => fx.Ops.RevertAsync(main, ct: Token),
            "reset-soft" => fx.Ops.ResetAsync("HEAD~1", GitOperations.ResetMode.Soft, Token),
            "reset-mixed" => fx.Ops.ResetAsync("HEAD~1", GitOperations.ResetMode.Mixed, Token),
            _ => fx.Ops.ResetAsync("HEAD~1", GitOperations.ResetMode.Hard, Token),
        });
        var after = await StateAndRefsAsync();
        Assert.NotEqual(before, after);
        Assert.Equal(kind, fx.Journal.Load().NextUndo?.Kind);

        Assert.Equal(kind, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(before, await StateAndRefsAsync());
        Assert.Equal(kind, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal(after, await StateAndRefsAsync());
    }

    // Undo refuses a tampered journal whose deleted branch's upstream is not a remote name, writing nothing (Swift 239).
    [Fact]
    public async Task UndoRefusesBadUpstreamRemote()
    {
        using var fx = await Repo.CreateAsync();
        await fx.Ops.DeleteBranchAsync("feature", force: true, Token);
        fx.Tamper("origin", "ext::sh -c touch% pwned");

        Assert.Equal(
            new UndoError(UndoErrorKind.UnreadableJournal),
            await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Empty(await fx.GitAsync("branch", "--list", "feature"));
        // No branch.feature.* config came back (exit 1: no match).
        var config = await fx.Copy.Runner.RunAsync(
            ["config", "--get-regexp", "^branch\\.feature\\."], fx.Folder, fx.Copy.Base, allowedExitCodes: [0, 1], ct: Token);
        Assert.Equal(1, config.ExitCode);
        Assert.NotNull(fx.Journal.Load().NextUndo);
    }

    // Undo refuses a tampered journal with a bad tag name or tag hash, writing nothing (Swift 310).
    [Theory]
    [InlineData("refs/tags/a..b")]
    [InlineData("refs/tags/-x")]
    [InlineData("refs/tags/x\nupdate refs/heads/main HEAD")]
    [InlineData("not-a-hash")]
    public async Task UndoRefusesBadTag(string bad)
    {
        using var fx = await Repo.CreateAsync();
        var tag = await fx.GitAsync("rev-parse", "refs/tags/v1.0");
        await fx.Ops.DeleteTagAsync("v1.0", Token);
        fx.Tamper(bad.StartsWith("refs/", StringComparison.Ordinal) ? "refs/tags/v1.0" : tag, bad);
        var refs = await fx.GitAsync("for-each-ref");

        Assert.Equal(
            new UndoError(UndoErrorKind.UnreadableJournal),
            await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Equal(refs, await fx.GitAsync("for-each-ref"));
        Assert.NotNull(fx.Journal.Load().NextUndo);
    }

    // Undo refuses, and changes nothing, after a commit made outside Histq (Swift 846).
    [Fact]
    public async Task UndoRefusesAfterOutsideCommit()
    {
        using var fx = await Repo.CreateAsync();
        await fx.Ops.CommitAsync("Journaled commit", ct: Token);
        await fx.GitAsync("commit", "--allow-empty", "-q", "-m", "Terminal commit");
        var outside = await fx.StateAsync();
        var journal = File.ReadAllBytes(fx.Journal.File);

        Assert.Equal(
            new UndoError(UndoErrorKind.RepositoryChanged),
            await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Equal(outside, await fx.StateAsync());
        Assert.Equal(journal, File.ReadAllBytes(fx.Journal.File));
    }

    // A stale stage over a checkout is skipped, but the checkout under it still refuses (the index moved on) and nothing
    // changes (Swift 426).
    [Fact]
    public async Task StaleStageOverCheckoutRefuses()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        await fx.Ops.CheckoutAsync("feature", ct: Token);
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "notes.txt"), "notes\n", Token);
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "more.txt"), "more\n", Token);
        await fx.Ops.StageAsync(["notes.txt"], Token);
        await fx.GitAsync("add", "--", "more.txt");
        var state = await fx.StateAsync();
        var journal = File.ReadAllBytes(fx.Journal.File);

        Assert.Equal(
            new UndoError(UndoErrorKind.RepositoryChanged),
            await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Equal(state, await fx.StateAsync());
        Assert.Equal(journal, File.ReadAllBytes(fx.Journal.File));
    }

    // A merge that stops on a conflict records no entry but a pending one; the continue that completes it records one
    // merge entry, which undo takes back to before the merge and redo replays.
    [Fact]
    public async Task StoppedMergeIsPendingUntilContinue()
    {
        using var fx = await Repo.CreateAsync();
        var main = await ConflictingBranchAsync(fx);

        var error = await Assert.ThrowsAsync<GitError>(() => fx.Ops.MergeAsync("other", ct: Token));
        Assert.Equal(GitErrorKind.Conflict, error.Kind);
        var stopped = fx.Journal.Load();
        Assert.Null(stopped.NextUndo);
        Assert.Equal(UndoJournal.Kind.Merge, stopped.Pending?.Kind);

        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "README.md"), "resolved\n", Token);
        await fx.GitAsync("add", "--", "README.md");
        await fx.Ops.ContinueOperationAsync(RepoState.Operation.Merge, Token);
        var merged = await fx.StateAsync();
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD^1"));
        var done = fx.Journal.Load();
        Assert.Null(done.Pending);
        Assert.Equal([UndoJournal.Kind.Merge], done.Undo.Select(entry => entry.Kind));

        Assert.Equal(UndoJournal.Kind.Merge, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
        Assert.Equal(UndoJournal.Kind.Merge, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal(merged, await fx.StateAsync());
    }

    // The abort of a stopped merge forgets its pending entry and records none.
    [Fact]
    public async Task StoppedMergeAbortForgetsPending()
    {
        using var fx = await Repo.CreateAsync();
        var main = await ConflictingBranchAsync(fx);
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.MergeAsync("other", ct: Token));
        Assert.Equal(UndoJournal.Kind.Merge, fx.Journal.Load().Pending?.Kind);

        await fx.Ops.AbortOperationAsync(RepoState.Operation.Merge, Token);
        var aborted = fx.Journal.Load();
        Assert.Null(aborted.Pending);
        Assert.Null(aborted.NextUndo);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD"));
    }

    // A stash drop while a merge is stopped keeps the merge's pending undo: continue, then undo the merge and the drop in
    // turn (Swift 568).
    [Fact]
    public async Task StashDropDuringMergeKeepsPending()
    {
        using var fx = await Repo.CreateAsync();
        var main = await ConflictingBranchAsync(fx);
        var older = await fx.StashesAsync();
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.MergeAsync("other", ct: Token));

        await fx.Ops.StashDropAsync(older[0], Token);
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "README.md"), "resolved\n", Token);
        await fx.GitAsync("add", "--", "README.md");
        await fx.Ops.ContinueOperationAsync(RepoState.Operation.Merge, Token);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD^1"));

        Assert.Equal(UndoJournal.Kind.Merge, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(UndoJournal.Kind.StashDrop, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(older, await fx.StashesAsync());
    }

    // A stash apply or pop while a merge is stopped keeps the merge's pending undo: continue, then undo the merge and the
    // apply or pop in turn (a popped stash comes back at the top) (Swift 811).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StashApplyDuringMergeKeepsPending(bool pop)
    {
        using var fx = await Repo.CreateAsync();
        var main = await ConflictingBranchAsync(fx);
        var guide = fx.Bytes("docs/guide.md");
        var older = await fx.StashesAsync();
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.MergeAsync("other", ct: Token));
        // A stash applies on an index without conflicts only.
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "README.md"), "resolved\n", Token);
        await fx.GitAsync("add", "--", "README.md");

        // stash@{1} edits docs/guide.md, which the merge leaves alone.
        var outcome = pop ? await fx.Ops.StashPopAsync(older[1], Token) : await fx.Ops.StashApplyAsync(older[1], Token);
        Assert.True(outcome.Applied && outcome.Undoable);
        await fx.Ops.ContinueOperationAsync(RepoState.Operation.Merge, Token);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD^1"));

        Assert.Equal(UndoJournal.Kind.Merge, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(pop ? UndoJournal.Kind.StashPop : UndoJournal.Kind.StashApply, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(pop ? [older[1], older[0]] : older, await fx.StashesAsync());
        Assert.Equal(guide, fx.Bytes("docs/guide.md"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
    }

    // A stash push that ends a stopped merge records nothing; with an auto-stash a pull's stopped merge holds, git's
    // entry stays on top of the pushed one, and the error names it (Swift 596).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StashPushEndingStoppedMergeRecordsNothing(bool autostash)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        // As in AutoStashTests: a local commit on feature conflicts with origin/feature's; README.md is held.
        await fx.GitAsync("switch", "-q", "feature");
        var feature = Path.Combine(fx.Folder, "src", "feature.swift");
        var text = await File.ReadAllTextAsync(feature, Token);
        await File.WriteAllTextAsync(
            feature, text.Replace("print(\"feature\")", "print(\"local\")", StringComparison.Ordinal), Token);
        await fx.GitAsync("commit", "-q", "-am", "Local feature change");
        var older = await fx.StashesAsync();
        var readme = Path.Combine(fx.Folder, "README.md");
        if (autostash)
        {
            await File.WriteAllTextAsync(readme, await File.ReadAllTextAsync(readme, Token) + "local edit\n", Token);
            Assert.Equal(
                GitOperations.PullOutcome.AutostashPending,
                await fx.Ops.PullAsync(GitOperations.PullMode.FastForward, autostash: true, Token));
        }
        else
        {
            await Assert.ThrowsAsync<GitError>(() => fx.Ops.MergeAsync("origin/feature", ct: Token));
        }

        // A push fails on a conflict: resolve it first. Editing README.md again puts the auto-stash's one path in the
        // pushed state too, so only the stash list and the ended merge tell git's entry from this push's.
        await File.WriteAllTextAsync(feature, "resolved\n", Token);
        await fx.GitAsync("add", "--", "src/feature.swift");
        await File.WriteAllTextAsync(readme, "second edit\n", Token);

        var error = await Record.ExceptionAsync(() => fx.Ops.StashPushAsync(ct: Token));
        var stashes = await fx.StashesAsync();
        Assert.Equal(autostash ? GitError.AutostashKept(stashes[0]) : null, error);
        Assert.Equal(older, stashes.Skip(autostash ? 2 : 1));
        if (autostash)
        {
            Assert.Contains("local edit", await fx.GitAsync("show", $"{stashes[0]}:README.md"), StringComparison.Ordinal);
        }

        Assert.DoesNotContain(fx.Journal.Load().Undo, entry => entry.Kind == UndoJournal.Kind.StashSave);
    }

    // A Stash & Checkout records the checkout only, no stash entry (Swift 550, its auto-stash half).
    [Fact]
    public async Task AutostashRecordsNoStashEntry()
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        var older = await fx.StashesAsync();
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "notes.txt"), "notes\n", Token);

        await fx.Ops.CheckoutAsync("develop", GitOperations.AutostashMode.Stash, Token);
        Assert.Equal(older, await fx.StashesAsync());
        Assert.Equal([UndoJournal.Kind.Checkout], fx.Journal.Load().Undo.Select(entry => entry.Kind));
        Assert.Equal("notes\n", await File.ReadAllTextAsync(Path.Combine(fx.Folder, "notes.txt"), Token));
    }

    /// <summary>From a clean tree: <c>other</c> (from main) and main each change README.md differently (a merge of
    /// other conflicts); ends on main and returns its commit.</summary>
    private static async Task<string> ConflictingBranchAsync(Repo fx)
    {
        await fx.CleanAsync();
        await fx.GitAsync("switch", "-q", "-c", "other");
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "README.md"), "other\n", Token);
        await fx.GitAsync("commit", "-qam", "Other");
        await fx.GitAsync("switch", "-q", "main");
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "README.md"), "main\n", Token);
        await fx.GitAsync("commit", "-qam", "Main");
        return await fx.GitAsync("rev-parse", "HEAD");
    }

    // Apply as commits: a 2-patch mail series is one am entry; undo puts HEAD, the index and the files back, redo the
    // two commits (the roadmap exit "apply patch as commits then undo it").
    [Fact]
    public async Task AppliedMailSeriesIsOneEntryThatUndoesAndRedoes()
    {
        using var fx = await Repo.CreateAsync();
        var (series, main) = await MailSeriesAsync(fx, conflicting: false);
        var before = await fx.StateAsync();

        await fx.Ops.ApplyMailboxAsync(series, 2, Token);
        var applied = await fx.StateAsync();
        Assert.Equal("Change b\nChange a", await fx.GitAsync("log", "-2", "--format=%s"));
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD~2"));
        var entry = Assert.Single(fx.Journal.Load().Undo);
        Assert.Equal((UndoJournal.Kind.Am, "Apply 2 patches"), (entry.Kind, entry.Title));

        Assert.Equal(UndoJournal.Kind.Am, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(before, await fx.StateAsync());
        Assert.Equal("a\n", Encoding.UTF8.GetString(fx.Bytes("am-a.txt")));
        Assert.Equal(UndoJournal.Kind.Am, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal(applied, await fx.StateAsync());
        Assert.Equal("A1\n", Encoding.UTF8.GetString(fx.Bytes("am-a.txt")));
    }

    // A series that stops is pending, also when its continue stops again at the next patch; the continue that completes
    // it records one am entry (the series' own title), which undo takes back to before the series and redo replays.
    [Fact]
    public async Task StoppedAmIsPendingUntilContinue()
    {
        using var fx = await Repo.CreateAsync();
        var (series, main) = await MailSeriesAsync(fx, conflicting: true);

        var error = await Assert.ThrowsAsync<GitError>(() => fx.Ops.ApplyMailboxAsync(series, 2, Token));
        Assert.Equal(GitErrorKind.Conflict, error.Kind);
        var stopped = fx.Journal.Load();
        Assert.Null(stopped.NextUndo);
        Assert.Equal(UndoJournal.Kind.Am, stopped.Pending?.Kind);

        await ResolveAsync(fx, "am-a.txt");
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.ContinueOperationAsync(RepoState.Operation.Am, Token));
        Assert.Equal("2", await AmFileAsync(fx, "next"));
        var again = fx.Journal.Load();
        Assert.Null(again.NextUndo);
        Assert.Equal(UndoJournal.Kind.Am, again.Pending?.Kind);

        await ResolveAsync(fx, "am-b.txt");
        await fx.Ops.ContinueOperationAsync(RepoState.Operation.Am, Token);
        var applied = await fx.StateAsync();
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD~2"));
        var done = fx.Journal.Load();
        Assert.Null(done.Pending);
        var entry = Assert.Single(done.Undo);
        Assert.Equal((UndoJournal.Kind.Am, "Apply 2 patches"), (entry.Kind, entry.Title));

        Assert.Equal(UndoJournal.Kind.Am, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
        Assert.Equal(UndoJournal.Kind.Am, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal(applied, await fx.StateAsync());
    }

    // The abort of a stopped series forgets its pending entry and records none.
    [Fact]
    public async Task StoppedAmAbortForgetsPending()
    {
        using var fx = await Repo.CreateAsync();
        var (series, main) = await MailSeriesAsync(fx, conflicting: true);
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.ApplyMailboxAsync(series, 2, Token));
        Assert.Equal(UndoJournal.Kind.Am, fx.Journal.Load().Pending?.Kind);

        await fx.Ops.AbortOperationAsync(RepoState.Operation.Am, Token);
        var aborted = fx.Journal.Load();
        Assert.Null(aborted.Pending);
        Assert.Null(aborted.NextUndo);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
    }

    // A skip into the next conflicting patch drops the skipped patch's resolves: HEAD stays the same across the skip,
    // so only am's patch number (`rebase-apply/next`) tells the two stops apart (PatchFileTests.swift 214 at 888c259;
    // its "Patch 2/2: Change b" conflict label comes with the conflict editor, M7, and is checked as the patch number).
    [Fact]
    public async Task AmSkipIntoTheNextConflictDropsTheResolves()
    {
        using var fx = await Repo.CreateAsync();
        var (series, _) = await MailSeriesAsync(fx, conflicting: true);
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.ApplyMailboxAsync(series, 2, Token));
        await fx.Ops.ResolveAsync("am-a.txt", "resolved\n"u8.ToArray(), Token);
        Assert.NotNull((await fx.Journal.LoadAsync(fx.Ops)).NextResolveUndo);
        var head = await fx.GitAsync("rev-parse", "HEAD");

        await Assert.ThrowsAsync<GitError>(() => fx.Ops.SkipOperationAsync(RepoState.Operation.Am, Token));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal("2", await AmFileAsync(fx, "next"));
        Assert.Equal("am-b.txt", await fx.GitAsync("diff", "--name-only", "--diff-filter=U"));
        var state = await fx.Journal.LoadAsync(fx.Ops);
        Assert.Null(state.NextResolveUndo);
        Assert.Equal(UndoJournal.Kind.Am, state.Pending?.Kind);
    }

    // Security (junctions): the continue or skip of a stopped series whose remaining patch adds j/y, j an untracked
    // link made after the stop (so neither the series' own guard nor HEAD's files name it), is refused before git runs,
    // with the outside folder, the link, HEAD, am's patch number and the journal unchanged. A junction on Windows, a
    // folder symlink elsewhere.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AmContinueOrSkipRefusesARemainingPatchBelowALink(bool skip)
    {
        using var fx = await Repo.CreateAsync();
        var (series, _) = await MailSeriesAsync(fx, conflicting: true, second: "j/y");
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.ApplyMailboxAsync(series, 2, Token));
        var outside = Path.Combine(fx.Copy.Folder, "outside-j");
        Directory.CreateDirectory(outside);
        Fixtures.MakeFolderLink(Path.Combine(fx.Folder, "j"), outside);
        await ResolveAsync(fx, "am-a.txt");
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var journal = File.ReadAllBytes(fx.Journal.File);

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, "j/y"),
            await Assert.ThrowsAsync<GitOperationError>(() => skip
                ? fx.Ops.SkipOperationAsync(RepoState.Operation.Am, Token)
                : fx.Ops.ContinueOperationAsync(RepoState.Operation.Am, Token)));
        Assert.Empty(Directory.GetFileSystemEntries(outside));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(Path.Combine(fx.Folder, "j")));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal("1", await AmFileAsync(fx, "next"));
        Assert.Equal(journal, File.ReadAllBytes(fx.Journal.File));
    }

    // An am session begun with apply options (`--directory`, `-p`: am replays them on resume, moving the paths it writes
    // away from those the listing reads) is refused before git runs, for continue and skip, with HEAD, am's patch
    // number and the journal unchanged.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AmContinueOrSkipRefusesASessionWithApplyOptions(bool skip)
    {
        using var fx = await Repo.CreateAsync();
        var (series, _) = await MailSeriesAsync(fx, conflicting: true);
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.ApplyMailboxAsync(series, 2, Token));
        await File.WriteAllTextAsync(
            await fx.GitAsync("rev-parse", "--path-format=absolute", "--git-path", "rebase-apply/apply-opt"),
            " '--directory=j'", Token);
        await ResolveAsync(fx, "am-a.txt");
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var journal = File.ReadAllBytes(fx.Journal.File);

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.Unsupported, "a git am begun with apply options"),
            await Assert.ThrowsAsync<GitOperationError>(() => skip
                ? fx.Ops.SkipOperationAsync(RepoState.Operation.Am, Token)
                : fx.Ops.ContinueOperationAsync(RepoState.Operation.Am, Token)));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal("1", await AmFileAsync(fx, "next"));
        Assert.Equal(journal, File.ReadAllBytes(fx.Journal.File));
    }

    /// <summary>From a clean tree: <c>am-a.txt</c> and <c>am-b.txt</c> committed on main ("Base"), and the mail series
    /// of a <c>topic</c> branch off it whose patches change am-a.txt ("Change a") and then write
    /// <paramref name="second"/> ("Change b"). Ends on main, which also changes both files when
    /// <paramref name="conflicting"/> (each patch then stops); returns the series and main's commit.</summary>
    private static async Task<(byte[] Series, string Main)> MailSeriesAsync(
        Repo fx, bool conflicting, string second = "am-b.txt")
    {
        await fx.CleanAsync();
        await WriteAsync(fx, "am-a.txt", "a\n");
        await WriteAsync(fx, "am-b.txt", "b\n");
        await fx.GitAsync("add", "--", "am-a.txt", "am-b.txt");
        await fx.GitAsync("commit", "-qm", "Base");
        await fx.GitAsync("switch", "-q", "-c", "topic");
        await WriteAsync(fx, "am-a.txt", "A1\n");
        await fx.GitAsync("commit", "-qam", "Change a");
        await WriteAsync(fx, second, "B1\n");
        await fx.GitAsync("add", "--", second);
        await fx.GitAsync("commit", "-qm", "Change b");
        var readEnv = await GitInvocation.ReadEnvironmentAsync(
            null, fx.Copy.Base, fx.Copy.Runner, fx.Folder, ct: Token);
        var series = await PatchFile.CommitsAsync(
            [await fx.GitAsync("rev-parse", "topic"), await fx.GitAsync("rev-parse", "topic~1")],
            fx.Copy.Runner, fx.Folder, readEnv, Token);
        await fx.GitAsync("switch", "-q", "main");
        if (conflicting)
        {
            await WriteAsync(fx, "am-a.txt", "A2\n");
            await WriteAsync(fx, "am-b.txt", "B2\n");
            await fx.GitAsync("commit", "-qam", "Main");
        }

        return (series, await fx.GitAsync("rev-parse", "HEAD"));
    }

    private static async Task WriteAsync(Repo fx, string path, string text)
    {
        var full = Path.Combine(fx.Folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, text, Token);
    }

    /// <summary>Resolves the conflicted <paramref name="path"/> as a terminal would: its content written, then
    /// <c>git add</c>.</summary>
    private static async Task ResolveAsync(Repo fx, string path)
    {
        await WriteAsync(fx, path, "resolved\n");
        await fx.GitAsync("add", "--", path);
    }

    /// <summary>The file <paramref name="name"/> of the am session (<c>rebase-apply/</c>), trimmed.</summary>
    private static async Task<string> AmFileAsync(Repo fx, string name) =>
        File.ReadAllText(await fx.GitAsync("rev-parse", "--path-format=absolute", "--git-path", "rebase-apply/" + name))
            .Trim();

    // A conflict resolved through GitOperations is recorded in its operation's own lists (the main lists untouched);
    // undo brings its three stages and the markers back and redo resolves it again, the merge still stopped
    // (Swift 859).
    [Fact]
    public async Task ResolveEntryUndoesAndRedoes()
    {
        using var fx = await Repo.CreateAsync(fixture: "conflict");
        var file = Path.Combine(fx.Folder, "long.txt");
        await fx.Ops.ResolveAsync("long.txt", "resolved\n"u8.ToArray(), Token);
        Assert.Equal("M  long.txt", await fx.GitAsync("status", "--porcelain", "--", "long.txt"));

        var state = await fx.Journal.LoadAsync(fx.Ops);
        Assert.Null(state.NextUndo);
        Assert.Equal(UndoJournal.Kind.Resolve, state.NextResolveUndo?.Kind);
        Assert.Equal("Resolve long.txt", state.NextResolveUndo?.Title);

        Assert.Equal(UndoJournal.Kind.Resolve, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal("UU long.txt", await fx.GitAsync("status", "--porcelain", "--", "long.txt"));
        Assert.Equal(3, (await fx.GitAsync("ls-files", "-u", "--", "long.txt")).Split('\n').Length);
        Assert.Contains("<<<<<<< ", await File.ReadAllTextAsync(file, Token), StringComparison.Ordinal);
        Assert.NotNull((await fx.Journal.LoadAsync(fx.Ops)).NextResolveRedo);

        Assert.Equal(UndoJournal.Kind.Resolve, (await fx.Ops.RedoAsync(Token)).Kind);
        Assert.Equal("M  long.txt", await fx.GitAsync("status", "--porcelain", "--", "long.txt"));
        Assert.Equal("resolved\n"u8.ToArray(), fx.Bytes("long.txt"));
        Assert.True(File.Exists(await fx.GitAsync("rev-parse", "--path-format=absolute", "--git-path", "MERGE_HEAD")));

        // No bytes are an empty file; only null deletes it.
        await fx.Ops.ResolveAsync("add.txt", [], Token);
        Assert.Empty(fx.Bytes("add.txt"));
    }

    // Undo of a resolved file refuses and changes nothing once the file was edited (Swift 879).
    [Fact]
    public async Task UndoResolveRefusesAfterEdit()
    {
        using var fx = await Repo.CreateAsync(fixture: "conflict");
        await fx.Ops.ResolveAsync("long.txt", "resolved\n"u8.ToArray(), Token);
        await File.WriteAllTextAsync(Path.Combine(fx.Folder, "long.txt"), "edited\n", Token);
        var edited = await fx.StateAsync();

        Assert.Equal(
            new UndoError(UndoErrorKind.RepositoryChanged),
            await Assert.ThrowsAsync<UndoError>(() => fx.Ops.UndoAsync(Token)));
        Assert.Equal(edited, await fx.StateAsync());
        Assert.Equal("edited\n"u8.ToArray(), fx.Bytes("long.txt"));
    }

    // Resolves undone and redone during a merge Histq started keep the merge's own undo: continue, then undo it whole
    // (Swift 892).
    [Fact]
    public async Task ResolveUndoKeepsMergeUndo()
    {
        using var fx = await Repo.CreateAsync(fixture: "conflict");
        // The fixture's merge started outside Histq (no pending entry): start it again through the journal.
        await fx.GitAsync("merge", "--abort");
        var main = await fx.GitAsync("rev-parse", "HEAD");
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.MergeAsync("feature", ct: Token));

        await fx.Ops.ResolveAsync("long.txt", "first\n"u8.ToArray(), Token);
        Assert.Equal(UndoJournal.Kind.Resolve, (await fx.Ops.UndoAsync(Token)).Kind);
        await fx.Ops.ResolveAsync("long.txt", "second\n"u8.ToArray(), Token);
        await fx.Ops.ResolveAsync("add.txt", "add\n"u8.ToArray(), Token);
        await fx.Ops.ResolveAsync("gone.txt", null, Token);
        await fx.Ops.ContinueOperationAsync(RepoState.Operation.Merge, Token);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD^1"));

        Assert.Equal(UndoJournal.Kind.Merge, (await fx.Ops.UndoAsync(Token)).Kind);
        Assert.Equal(main, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
    }

    // Undo and redo of a resolve refuse once the resolved file's folder was swapped for a link to an outside folder (a
    // junction on Windows, a folder symlink elsewhere): writing the conflict or the resolution back would go through it
    // (security). Refused before anything moves; the outside file, the link and the journal stay.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveStepRefusesAFolderSwappedForALink(bool redo)
    {
        using var fx = await Repo.CreateAsync();
        await fx.CleanAsync();
        var folder = Path.Combine(fx.Folder, "d");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "x"), "base\n", Token);
        await fx.GitAsync("add", "--", "d/x");
        await fx.GitAsync("commit", "-q", "-m", "Add d/x", "--", "d/x");
        await fx.GitAsync("switch", "-q", "-c", "other");
        await File.WriteAllTextAsync(Path.Combine(folder, "x"), "other\n", Token);
        await fx.GitAsync("commit", "-qam", "Other");
        await fx.GitAsync("switch", "-q", "main");
        await File.WriteAllTextAsync(Path.Combine(folder, "x"), "main\n", Token);
        await fx.GitAsync("commit", "-qam", "Main");
        await Assert.ThrowsAsync<GitError>(() => fx.Ops.MergeAsync("other", ct: Token));
        await fx.Ops.ResolveAsync("d/x", "resolved\n"u8.ToArray(), Token);
        Assert.NotNull((await fx.Journal.LoadAsync(fx.Ops)).NextResolveUndo);
        if (redo)
        {
            await fx.Ops.UndoAsync(Token);
            Assert.NotNull((await fx.Journal.LoadAsync(fx.Ops)).NextResolveRedo);
        }

        Directory.Delete(folder, recursive: true);
        var outside = Path.Combine(fx.Copy.Folder, "outside-d");
        Directory.CreateDirectory(outside);
        var file = Path.Combine(outside, "x");
        await File.WriteAllTextAsync(file, "OUTSIDE\n", Token);
        Fixtures.MakeFolderLink(folder, outside);
        var journal = File.ReadAllBytes(fx.Journal.File);

        Assert.Equal(
            UndoError.UnsafePath("d/x"),
            await Assert.ThrowsAsync<UndoError>(() => redo ? fx.Ops.RedoAsync(Token) : fx.Ops.UndoAsync(Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(file, Token));
        Assert.Equal(["x"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(folder));
        Assert.Equal(journal, File.ReadAllBytes(fx.Journal.File));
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

    // The cap holds for a save alone: a file that grew past it, as one of the Mac can, is still read.
    [Fact]
    public void AFileOverItsCapIsStillRead()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var journal = new UndoJournal(Path.Combine(folder, "undo.json"));
            var state = new UndoJournal.State();
            state.UndoEntries.AddRange(Enumerable.Range(0, 6).Select(_ => BigEntry(20_000)));
            File.WriteAllBytes(
                journal.File, SwiftJson.Serialize(state, SwiftJsonFormatting.None, SwiftJson.Iso8601Options));
            Assert.True(new FileInfo(journal.File).Length > UndoJournal.MaxFileSize);

            Assert.Equal(state.Undo.Select(entry => entry.Id), journal.Load().Undo.Select(entry => entry.Id));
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
