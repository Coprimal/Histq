// Key feature and security tests for the interactive rebase todo, on a fixture copy whose `graph` repo is first cleaned
// with `git stash -u` and switched to `series` (five commits "Series step 1" to "Series step 5" on top of the v1.0
// merge): reorder + fixup + reword give the expected subjects; a squash runs from a folder whose path holds a space and
// a single quote (shell quoting of the sequence editor and the exec lines); a squash with staged and unstaged changes
// keeps both through it, its undo and redo; with local changes, a rebase that stops at an edit or on a conflict holds
// them until continue or abort, and ones that do not go back cleanly stay in a stash; merge and non-contiguous
// selections are refused; a root commit rebases with `--root`; a todo whose commit was reset away, or to whose branch
// one was added, is refused before git runs; a conflict stop with no local changes throws. The sequence-editor scenario
// of the WindowsGit probe (reorder + squash with its message + reword, then an `edit` stop whose done and todo rows equal
// the written todo, a second run refused while it is stopped) runs here on every OS, with repo-set editors that must
// never run. Security: a rebase over commits that touch a path below a folder link (a junction on Windows), an onto rebase whose target
// tip writes below one, and local changes below one (which `--autostash` stashes and puts back) are refused before git
// runs, and nothing is written into the rebase folder.
// Ported from RebaseTodoTests.swift at d4011a0 (66-246).
namespace Histq.Core.Tests;

public sealed class RebaseTodoTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A fixture copy whose <c>graph</c> repo is clean and on <c>series</c>.</summary>
    internal sealed class Repo : IDisposable
    {
        private Repo(FixtureCopy copy)
        {
            Copy = copy;
            Folder = copy.Repo("graph");
            Ops = new GitOperations(
                copy.Runner, Folder, GitInvocation.Environment(null, copy.Base, GitInvocation.Access.Write));
        }

        public FixtureCopy Copy { get; }

        public string Folder { get; }

        public GitOperations Ops { get; }

        /// <summary>The commit <c>series</c> starts from (the v1.0 merge).</summary>
        public string Base { get; private set; } = "";

        public static async Task<Repo> CreateAsync()
        {
            var fx = new Repo(await Fixtures.CopyAsync());
            try
            {
                await fx.GitAsync("stash", "-u");
                await fx.GitAsync("switch", "-q", "series");
                fx.Base = await fx.GitAsync("rev-parse", "series~5");
                return fx;
            }
            catch
            {
                fx.Dispose();
                throw;
            }
        }

        public Task<string> GitAsync(params string[] args) => Copy.GitAsync(args, Folder, ct: Token);

        public string PathOf(string relative) => Path.Combine(Folder, relative);

        public Task<Dictionary<string, string>> ReadEnvAsync() =>
            GitInvocation.ReadEnvironmentAsync(null, Copy.Base, Copy.Runner, Folder, ct: Token);

        /// <summary>The subjects of the branch's commits after <see cref="Base"/>, oldest first.</summary>
        public async Task<string[]> SubjectsAsync() =>
            (await GitAsync("log", "--reverse", "--format=%s", $"{Base}..HEAD")).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        /// <summary>Operations on the repo with an undo journal (outside the repo).</summary>
        public GitOperations Journaled() =>
            new(Copy.Runner, Folder, GitInvocation.Environment(null, Copy.Base, GitInvocation.Access.Write),
                new UndoJournal(Path.Combine(Copy.Folder, "undo.json")));

        /// <summary>A staged change to <c>docs/step-1.md</c> and an unstaged one to <c>docs/step-2.md</c>.</summary>
        public async Task DirtyAsync()
        {
            await File.WriteAllTextAsync(PathOf("docs/step-1.md"), "staged\n", Token);
            await GitAsync("add", "docs/step-1.md");
            await File.WriteAllTextAsync(PathOf("docs/step-2.md"), "unstaged\n", Token);
        }

        /// <summary>A new folder for the rebase files inside this copy.</summary>
        public string NewFolder(string name)
        {
            var path = Path.Combine(Copy.Folder, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public Task<RebaseTodo> FromCommitAsync(string commit, IReadOnlyDictionary<string, string> env) =>
            RebaseTodo.FromCommitAsync(commit, Copy.Runner, Folder, env, Token);

        public void Dispose() => Copy.Dispose();
    }

    [Fact]
    public async Task ReorderFixupAndRewordGiveTheExpectedSubjects()
    {
        using var fx = await Repo.CreateAsync();
        var tree = await fx.GitAsync("rev-parse", "HEAD^{tree}");
        var step1 = await fx.GitAsync("rev-parse", "series~4");
        var todo = await fx.FromCommitAsync(step1, await fx.ReadEnvAsync());
        Assert.Equal(Enumerable.Range(1, 5).Select(i => $"Series step {i}"), todo.Items.Select(item => item.Subject));
        Assert.Equal(new RebaseTodo.Base.Parent(fx.Base), todo.Upstream);

        var items = todo.Items.ToList();
        items[1] = items[1] with { Action = RebaseTodo.Action.Fixup };
        items[3] = items[3] with { Action = RebaseTodo.Action.Reword, NewMessage = "Step four, reworded\n\nWith a body." };
        // Step 2 is moved after step 3 and folds into it.
        todo.Items = [items[0], items[2], items[1], items[3], items[4]];
        Assert.Equal(
            GitOperations.RebaseOutcome.Done, await fx.Ops.InteractiveRebaseAsync(todo, fx.NewFolder("rebase"), Token));

        Assert.Equal(["Series step 1", "Series step 3", "Step four, reworded", "Series step 5"], await fx.SubjectsAsync());
        Assert.Equal("Step four, reworded\n\nWith a body.\n", await fx.GitAsync("log", "-1", "--format=%B", "HEAD~1"));
        Assert.Equal("docs/step-2.md\ndocs/step-3.md", await fx.GitAsync("show", "--name-only", "--format=", "HEAD~2"));
        Assert.Equal(tree, await fx.GitAsync("rev-parse", "HEAD^{tree}"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task SquashRunsFromAFolderWithASpaceAndAQuote()
    {
        using var fx = await Repo.CreateAsync();
        string[] selected =
        [
            await fx.GitAsync("rev-parse", "series"), await fx.GitAsync("rev-parse", "series~2"),
            await fx.GitAsync("rev-parse", "series~1"),
        ];
        var todo = await RebaseTodo.SquashAsync(selected, fx.Copy.Runner, fx.Folder, await fx.ReadEnvAsync(), Token);
        const string message = "Series step 3\n\nSeries step 4\n\nSeries step 5";
        Assert.Equal(message, todo.Items[0].NewMessage);
        Assert.Equal(
            [RebaseTodo.Action.Pick, RebaseTodo.Action.Squash, RebaseTodo.Action.Squash],
            todo.Items.Select(item => item.Action));
        // An edited message differs from git's own squash message, so it proves the quoted exec line ran.
        const string edited = "Steps 3 to 5, it's squashed\n\n" + message;
        todo.Items = [todo.Items[0] with { NewMessage = edited }, .. todo.Items.Skip(1)];

        await fx.Ops.InteractiveRebaseAsync(todo, fx.NewFolder("it's a rebase folder"), Token);

        Assert.Equal(["Series step 1", "Series step 2", "Steps 3 to 5, it's squashed"], await fx.SubjectsAsync());
        Assert.Equal(edited + "\n", await fx.GitAsync("log", "-1", "--format=%B"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task SquashWithLocalChangesKeepsThemThroughUndoAndRedo()
    {
        using var fx = await Repo.CreateAsync();
        var ops = fx.Journaled();
        await fx.DirtyAsync();
        var status = await fx.GitAsync("status", "--porcelain", "--untracked-files=no");
        var diff = await fx.GitAsync("diff", "HEAD");
        var stashes = await fx.GitAsync("stash", "list");
        var head = await fx.GitAsync("rev-parse", "HEAD");
        string[] selected = [await fx.GitAsync("rev-parse", "series"), await fx.GitAsync("rev-parse", "series~1")];
        var todo = await RebaseTodo.SquashAsync(selected, fx.Copy.Runner, fx.Folder, await fx.ReadEnvAsync(), Token);

        Assert.Equal(GitOperations.RebaseOutcome.Done, await ops.InteractiveRebaseAsync(todo, fx.NewFolder("rebase"), Token));
        var squashed = await fx.GitAsync("rev-parse", "HEAD");
        Assert.Equal(4, (await fx.SubjectsAsync()).Length);
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain", "--untracked-files=no"));
        Assert.Equal(diff, await fx.GitAsync("diff", "HEAD"));
        Assert.Equal(stashes, await fx.GitAsync("stash", "list"));

        await ops.UndoAsync(Token);
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain", "--untracked-files=no"));
        await ops.RedoAsync(Token);
        Assert.Equal(squashed, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain", "--untracked-files=no"));
        Assert.Equal(diff, await fx.GitAsync("diff", "HEAD"));
    }

    [Fact]
    public async Task EditStopWithLocalChangesHoldsThemUntilContinue()
    {
        using var fx = await Repo.CreateAsync();
        await fx.DirtyAsync();
        var diff = await fx.GitAsync("diff", "HEAD");
        var stashes = await fx.GitAsync("stash", "list");
        var todo = await fx.FromCommitAsync(await fx.GitAsync("rev-parse", "series~1"), await fx.ReadEnvAsync());
        todo.Items = [todo.Items[0] with { Action = RebaseTodo.Action.Edit }, .. todo.Items.Skip(1)];

        var ops = fx.Journaled();
        Assert.Equal(
            GitOperations.RebaseOutcome.AutostashPending,
            await ops.InteractiveRebaseAsync(todo, fx.NewFolder("rebase"), Token));
        Assert.Empty(await fx.GitAsync("status", "--porcelain", "--untracked-files=no"));
        await ops.ContinueOperationAsync(RepoState.Operation.Rebase, Token);

        Assert.Equal(Enumerable.Range(1, 5).Select(i => $"Series step {i}"), await fx.SubjectsAsync());
        Assert.Equal(diff, await fx.GitAsync("diff", "HEAD"));
        Assert.Equal(stashes, await fx.GitAsync("stash", "list"));
    }

    [Fact]
    public async Task ConflictStopWithLocalChangesHoldsThemAndAbortPutsThemBack()
    {
        using var fx = await Repo.CreateAsync();
        foreach (var text in new[] { "first", "second" })
        {
            await File.WriteAllTextAsync(fx.PathOf("clash.txt"), $"{text}\n", Token);
            await fx.GitAsync("add", "clash.txt");
            await fx.GitAsync("commit", "-q", "-m", $"Clash {text}");
        }

        await fx.DirtyAsync();
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var diff = await fx.GitAsync("diff", "HEAD");
        var stashes = await fx.GitAsync("stash", "list");
        var todo = await fx.FromCommitAsync(await fx.GitAsync("rev-parse", "HEAD~1"), await fx.ReadEnvAsync());
        todo.Items = [todo.Items[0] with { Action = RebaseTodo.Action.Drop }, .. todo.Items.Skip(1)];

        Assert.Equal(
            GitOperations.RebaseOutcome.AutostashPending,
            await fx.Ops.InteractiveRebaseAsync(todo, fx.NewFolder("rebase"), Token));
        Assert.Equal("DU clash.txt", await fx.GitAsync("status", "--porcelain", "--untracked-files=no"));
        await fx.Ops.AbortOperationAsync(RepoState.Operation.Rebase, Token);

        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Equal(diff, await fx.GitAsync("diff", "HEAD"));
        Assert.Equal(stashes, await fx.GitAsync("stash", "list"));
    }

    // Without local changes the same conflict stop is thrown (nothing is held), and the rebase stays in progress.
    [Fact]
    public async Task ConflictStopWithoutLocalChangesThrows()
    {
        using var fx = await Repo.CreateAsync();
        foreach (var text in new[] { "first", "second" })
        {
            await File.WriteAllTextAsync(fx.PathOf("clash.txt"), $"{text}\n", Token);
            await fx.GitAsync("add", "clash.txt");
            await fx.GitAsync("commit", "-q", "-m", $"Clash {text}");
        }

        var todo = await fx.FromCommitAsync(await fx.GitAsync("rev-parse", "HEAD~1"), await fx.ReadEnvAsync());
        todo.Items = [todo.Items[0] with { Action = RebaseTodo.Action.Drop }, .. todo.Items.Skip(1)];

        var error = await Assert.ThrowsAsync<GitError>(
            () => fx.Ops.InteractiveRebaseAsync(todo, fx.NewFolder("rebase"), Token));
        Assert.Equal(GitErrorKind.Conflict, error.Kind);
        Assert.Equal(
            RepoState.Operation.Rebase, await RepoState.ReadOperationAsync(fx.Copy.Runner, fx.Folder, fx.Ops.Env, Token));
    }

    // The rebase would follow it, and `subtree` writes files at paths that nothing here checks.
    [Fact]
    public async Task AnotherStrategyInTheConfigIsRefused()
    {
        using var fx = await Repo.CreateAsync();
        var todo = await fx.FromCommitAsync(await fx.GitAsync("rev-parse", "HEAD~1"), await fx.ReadEnvAsync());
        var head = await fx.GitAsync("rev-parse", "HEAD");
        await fx.GitAsync("config", "pull.twohead", "subtree ort");

        Assert.Equal(
            new GitOperationError(
                GitOperationErrorKind.Unsupported, "a merge strategy other than ort, recursive or resolve"),
            await Assert.ThrowsAsync<GitOperationError>(
                () => fx.Ops.InteractiveRebaseAsync(todo, fx.NewFolder("rebase"), Token)));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));

        await fx.GitAsync("config", "pull.twohead", "ort subtree");
        await fx.Ops.InteractiveRebaseAsync(todo, fx.NewFolder("rebase"), Token);
    }

    [Fact]
    public async Task ChangesThatDoNotGoBackCleanlyStayInAStash()
    {
        using var fx = await Repo.CreateAsync();
        // A change to the file the dropped commit adds: putting it back conflicts, so git keeps it in a stash.
        await File.WriteAllTextAsync(fx.PathOf("docs/step-5.md"), "changed\n", Token);
        var stashes = (await fx.GitAsync("stash", "list")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        var todo = await fx.FromCommitAsync(await fx.GitAsync("rev-parse", "series"), await fx.ReadEnvAsync());
        todo.Items = [todo.Items[0] with { Action = RebaseTodo.Action.Drop }];

        var error = await Assert.ThrowsAsync<GitError>(
            () => fx.Ops.InteractiveRebaseAsync(todo, fx.NewFolder("rebase"), Token));

        Assert.Equal(GitErrorKind.AutostashKept, error.Kind);
        Assert.Equal(await fx.GitAsync("rev-parse", "refs/stash"), error.StashHash);
        Assert.Equal(
            stashes + 1, (await fx.GitAsync("stash", "list")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal(Enumerable.Range(1, 4).Select(i => $"Series step {i}"), await fx.SubjectsAsync());
    }

    [Fact]
    public async Task MergeAndNonContiguousSelectionsAreRefused()
    {
        using var fx = await Repo.CreateAsync();
        var env = await fx.ReadEnvAsync();
        var step1 = await fx.GitAsync("rev-parse", "series~4");
        Assert.Equal(
            new RebaseTodoError(RebaseTodoErrorKind.MergeCommit, fx.Base),
            await Assert.ThrowsAsync<RebaseTodoError>(
                () => RebaseTodo.SquashAsync([fx.Base, step1], fx.Copy.Runner, fx.Folder, env, Token)));
        Assert.Equal(
            new RebaseTodoError(RebaseTodoErrorKind.MergeCommit, fx.Base),
            await Assert.ThrowsAsync<RebaseTodoError>(() => fx.FromCommitAsync(fx.Base, env)));
        string[] gapped = [await fx.GitAsync("rev-parse", "series~3"), await fx.GitAsync("rev-parse", "series~1")];
        Assert.Equal(
            new RebaseTodoError(RebaseTodoErrorKind.NonContiguousSelection),
            await Assert.ThrowsAsync<RebaseTodoError>(
                () => RebaseTodo.SquashAsync(gapped, fx.Copy.Runner, fx.Folder, env, Token)));
        Assert.Equal(
            new RebaseTodoError(RebaseTodoErrorKind.InvalidObjectID, "--root"),
            await Assert.ThrowsAsync<RebaseTodoError>(() => fx.FromCommitAsync("--root", env)));
    }

    [Fact]
    public async Task FromTheRootCommitEveryCommitIsRewritten()
    {
        using var fx = await Repo.CreateAsync();
        await fx.GitAsync("switch", "-q", "--orphan", "solo");
        await File.WriteAllTextAsync(fx.PathOf("solo.txt"), "solo\n", Token);
        await fx.GitAsync("add", "solo.txt");
        await fx.GitAsync("commit", "-q", "-m", "Solo root");
        await fx.GitAsync("commit", "-q", "--allow-empty", "-m", "Solo second");
        var root = await fx.GitAsync("rev-parse", "HEAD~1");

        var todo = await fx.FromCommitAsync(root, await fx.ReadEnvAsync());
        Assert.Equal(new RebaseTodo.Base.Root(), todo.Upstream);
        Assert.Equal(["Solo root", "Solo second"], todo.Items.Select(item => item.Subject));

        todo.Items =
        [
            todo.Items[0] with { Action = RebaseTodo.Action.Reword, NewMessage = "Reworded root" },
            todo.Items[1],
        ];
        Assert.Equal(
            GitOperations.RebaseOutcome.Done, await fx.Ops.InteractiveRebaseAsync(todo, fx.NewFolder("rebase"), Token));
        Assert.Equal("Solo second\nReworded root", await fx.GitAsync("log", "--format=%s"));
    }

    // The folder's path goes into the command line and the todo's exec lines, which a line break would end.
    [Theory]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    [InlineData("a\0b")]
    public async Task FolderWithALineBreakIsRefused(string name)
    {
        using var fx = await Repo.CreateAsync();
        var todo = await fx.FromCommitAsync(await fx.GitAsync("rev-parse", "series"), await fx.ReadEnvAsync());
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var folder = Path.Combine(fx.Copy.Folder, name);

        Assert.Equal(
            new RebaseTodoError(RebaseTodoErrorKind.UnsafePath, Path.Combine(folder, "git-rebase-todo")),
            await Assert.ThrowsAsync<RebaseTodoError>(() => fx.Ops.InteractiveRebaseAsync(todo, folder, Token)));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
    }

    // A todo is refused before git runs when a commit was reset away since it was built, which git would bring back, and
    // when one was added, which git would drop.
    [Theory]
    [InlineData("reset", "-q", "--hard", "series~1")]
    [InlineData("commit", "-q", "--allow-empty", "-m", "Added")]
    public async Task TodoThatNoLongerMatchesTheBranchIsRefused(params string[] change)
    {
        using var fx = await Repo.CreateAsync();
        var todo = await fx.FromCommitAsync(await fx.GitAsync("rev-parse", "series~1"), await fx.ReadEnvAsync());
        await fx.GitAsync(change);
        var head = await fx.GitAsync("rev-parse", "HEAD");
        var folder = fx.NewFolder("rebase");

        Assert.Equal(
            new RebaseTodoError(RebaseTodoErrorKind.CommitsChanged),
            await Assert.ThrowsAsync<RebaseTodoError>(() => fx.Ops.InteractiveRebaseAsync(todo, folder, Token)));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
    }

    // The WindowsGit probe's scenario (WindowsGitProbeTests.InteractiveRebaseThroughSequenceEditor), here on every OS
    // with the rebase folders in this copy's folder.
    [Fact]
    public async Task SequenceEditorScenario()
    {
        using var fx = await Repo.CreateAsync();
        await AssertSequenceEditorScenarioAsync(fx, fx.NewFolder("it's the probe"));
    }

    // A rebase from a commit whose range adds j/x and removes it again, with the removal dropped (git would write j/x).
    [Fact]
    public async Task RebaseOverCommitsBelowALinkIsRefused()
    {
        using var fx = await Repo.CreateAsync();
        var added = await CommitTextAsync(fx, "j/x", "TRACKED\n");
        await fx.GitAsync("rm", "-q", "--", "j/x");
        await fx.GitAsync("commit", "-q", "-m", "Remove j/x");
        var todo = await fx.FromCommitAsync(added, await fx.ReadEnvAsync());
        todo.Items = [todo.Items[0], todo.Items[1] with { Action = RebaseTodo.Action.Drop }];
        var outside = LinkOutside(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, todo);
    }

    // An interactive rebase onto a branch whose tip adds j/x (the checkout of the target writes it).
    [Fact]
    public async Task OntoRebaseWhoseTargetWritesBelowALinkIsRefused()
    {
        using var fx = await Repo.CreateAsync();
        await fx.GitAsync("switch", "-q", "-c", "target", fx.Base);
        await CommitTextAsync(fx, "j/x", "TRACKED\n");
        await fx.GitAsync("switch", "-q", "series");
        var todo = await RebaseTodo.OntoAsync(
            await fx.GitAsync("rev-parse", "target"), "target", fx.Copy.Runner, fx.Folder, await fx.ReadEnvAsync(), Token);
        Assert.Equal("Interactive rebase onto target", todo.Title);
        Assert.Equal(5, todo.Items.Count);
        var outside = LinkOutside(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, todo);
    }

    // A tracked file whose folder was swapped for a link shows as changed: `--autostash` would stash it and write it back.
    [Fact]
    public async Task LocalChangesBelowALinkAreRefused()
    {
        using var fx = await Repo.CreateAsync();
        await CommitTextAsync(fx, "j/x", "TRACKED\n");
        var last = await CommitTextAsync(fx, "after.txt", "after\n");
        var todo = await fx.FromCommitAsync(last, await fx.ReadEnvAsync());
        todo.Items = [todo.Items[0] with { Action = RebaseTodo.Action.Reword, NewMessage = "Reworded" }];
        var outside = LinkOutside(fx, "j", "x");

        await AssertRefusedAsync(fx, "j/x", outside, todo);
    }

    /// <summary>
    /// The sequence-editor scenario, rebase folders below <paramref name="root"/> (its path holds a space and an
    /// apostrophe; each run's folder adds a space): the repo sets <c>core.editor</c> and <c>sequence.editor</c> to a
    /// command that leaves a marker, which must never appear (<c>GIT_EDITOR</c> unset, so <c>-c core.editor=true</c>
    /// wins, and <c>GIT_SEQUENCE_EDITOR</c> beats the config). Run 1: reorder + squash with its message file + reword
    /// gives the expected subjects, messages and the same tree. Run 2: a todo that ends with an <c>edit</c> row stops
    /// there; the parsed <c>(command, oid)</c> rows of <c>rebase-merge/done</c> plus <c>git-rebase-todo</c> equal the
    /// written todo; a third run is refused while it is stopped and leaves the folder's files as they were; continue
    /// completes it.
    /// </summary>
    internal static async Task AssertSequenceEditorScenarioAsync(Repo fx, string root)
    {
        Assert.Contains(' ', root);
        Assert.Contains('\'', root);
        Assert.False(fx.Ops.Env.ContainsKey("GIT_EDITOR"), "the write environment sets GIT_EDITOR");
        Assert.False(fx.Ops.Env.ContainsKey("GIT_SEQUENCE_EDITOR"), "the write environment sets GIT_SEQUENCE_EDITOR");
        var marker = Path.Combine(fx.Copy.Folder, "editor-ran");
        var touch = "touch " + GitInvocation.ShellQuoted(Fixtures.ShellPath(marker));
        await fx.GitAsync("config", "core.editor", touch);
        await fx.GitAsync("config", "sequence.editor", touch);
        var tree = await fx.GitAsync("rev-parse", "HEAD^{tree}");

        // Run 1: step 3 reworded and moved before step 2, step 4 squashed into step 2 with a new message.
        var todo = await fx.FromCommitAsync(await fx.GitAsync("rev-parse", "series~4"), await fx.ReadEnvAsync());
        var items = todo.Items.ToList();
        const string reworded = "Step three, reworded\n\nIt's quoted: \"$HOME\" `x` \\n.";
        const string squashed = "Steps 2 and 4, it's squashed\n\nBoth.";
        todo.Items =
        [
            items[0],
            items[2] with { Action = RebaseTodo.Action.Reword, NewMessage = reworded },
            items[1],
            items[3] with { Action = RebaseTodo.Action.Squash, NewMessage = squashed },
            items[4],
        ];
        var first = Path.Combine(root, "run 1");
        Directory.CreateDirectory(first);
        Assert.Equal(GitOperations.RebaseOutcome.Done, await fx.Ops.InteractiveRebaseAsync(todo, first, Token));

        Assert.Equal(
            ["Series step 1", "Step three, reworded", "Steps 2 and 4, it's squashed", "Series step 5"],
            await fx.SubjectsAsync());
        Assert.Equal(reworded + "\n", await fx.GitAsync("log", "-1", "--format=%B", "HEAD~2"));
        Assert.Equal(squashed + "\n", await fx.GitAsync("log", "-1", "--format=%B", "HEAD~1"));
        Assert.Equal("docs/step-2.md\ndocs/step-4.md", await fx.GitAsync("show", "--name-only", "--format=", "HEAD~1"));
        Assert.Equal(tree, await fx.GitAsync("rev-parse", "HEAD^{tree}"));
        Assert.Empty(await fx.GitAsync("status", "--porcelain"));
        Assert.False(File.Exists(marker), "an editor ran");

        // Run 2: the last three commits reordered, the last row an `edit`.
        var second = Path.Combine(root, "run 2");
        Directory.CreateDirectory(second);
        todo = await fx.FromCommitAsync(await fx.GitAsync("rev-parse", "HEAD~2"), await fx.ReadEnvAsync());
        items = todo.Items.ToList();
        todo.Items = [items[2], items[0], items[1] with { Action = RebaseTodo.Action.Edit }];
        Assert.Equal(GitOperations.RebaseOutcome.Done, await fx.Ops.InteractiveRebaseAsync(todo, second, Token));
        Assert.Equal(
            RepoState.Operation.Rebase, await RepoState.ReadOperationAsync(fx.Copy.Runner, fx.Folder, fx.Ops.Env, Token));
        (string, string)[] written =
            [("pick", items[2].Commit), ("pick", items[0].Commit), ("edit", items[1].Commit)];
        Assert.Equal(written, TodoRows(File.ReadAllText(Path.Combine(second, "git-rebase-todo"))));
        var state = Path.Combine(fx.Folder, ".git", "rebase-merge");
        Assert.Equal(
            written,
            TodoRows(File.ReadAllText(Path.Combine(state, "done")) + "\n"
                     + File.ReadAllText(Path.Combine(state, "git-rebase-todo"))));

        // Refused while stopped: the stopped rebase's files stay.
        var files = Fixtures.Snapshot(second);
        Assert.Equal(
            new UndoError(UndoErrorKind.OperationInProgress),
            await Assert.ThrowsAsync<UndoError>(() => fx.Ops.InteractiveRebaseAsync(todo, second, Token)));
        Assert.Equal(files, Fixtures.Snapshot(second));

        await fx.Ops.ContinueOperationAsync(RepoState.Operation.Rebase, Token);
        Assert.Equal(
            ["Series step 1", "Series step 5", "Step three, reworded", "Steps 2 and 4, it's squashed"],
            await fx.SubjectsAsync());
        Assert.Equal(tree, await fx.GitAsync("rev-parse", "HEAD^{tree}"));
        Assert.Equal(
            RepoState.Operation.None, await RepoState.ReadOperationAsync(fx.Copy.Runner, fx.Folder, fx.Ops.Env, Token));
        Assert.False(File.Exists(marker), "an editor ran");
    }

    /// <summary>The <c>(command, oid)</c> of each row of a todo text: blank and <c>#</c> lines skipped, anything after
    /// the id (git's <c># subject</c>) ignored.</summary>
    private static (string, string)[] TodoRows(string text) =>
        text.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries))
            .Select(fields => (fields[0], fields.Length > 1 ? fields[1] : ""))
            .ToArray();

    /// <summary>Runs <paramref name="todo"/>, which must be refused with <see cref="GitOperationErrorKind.PathInsideLink"/>
    /// for <paramref name="path"/> before git runs: the outside file, the link, HEAD and the status stay, no operation is
    /// in progress and nothing was written into the rebase folder.</summary>
    private static async Task AssertRefusedAsync(Repo fx, string path, string outside, RebaseTodo todo)
    {
        var head = await fx.GitAsync("rev-parse", "HEAD", "--symbolic-full-name", "HEAD");
        var status = await fx.GitAsync("status", "--porcelain");
        var folder = fx.NewFolder("rebase");

        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.PathInsideLink, path),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.Ops.InteractiveRebaseAsync(todo, folder, Token)));
        Assert.Equal("OUTSIDE\n", await File.ReadAllTextAsync(outside, Token));
        Assert.Equal(RepoPath.EntryKind.Link, RepoPath.Lstat(fx.PathOf(path.Split('/')[0])));
        Assert.Equal(head, await fx.GitAsync("rev-parse", "HEAD", "--symbolic-full-name", "HEAD"));
        Assert.Equal(status, await fx.GitAsync("status", "--porcelain"));
        Assert.Equal(
            RepoState.Operation.None, await RepoState.ReadOperationAsync(fx.Copy.Runner, fx.Folder, fx.Ops.Env, Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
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

    /// <summary>Swaps the folder <paramref name="name"/> of the repo (if any) for a link to a new folder outside it holding
    /// <paramref name="file"/> ("OUTSIDE\n"), and returns that file's full path.</summary>
    private static string LinkOutside(Repo fx, string name, string file)
    {
        if (Directory.Exists(fx.PathOf(name)))
        {
            Directory.Delete(fx.PathOf(name), recursive: true);
        }

        var outside = Path.Combine(fx.Copy.Folder, $"outside-{name}");
        Directory.CreateDirectory(outside);
        var full = Path.Combine(outside, file);
        File.WriteAllText(full, "OUTSIDE\n");
        Fixtures.MakeFolderLink(fx.PathOf(name), outside);
        return full;
    }
}
