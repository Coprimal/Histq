// Key feature tests for the readers on a private copy of the `graph` fixture: the history the graph lays out (merges
// keep both parents, stash internals never become rows), the ref labels with their upstream counts and peeled tags, the
// working tree status, and the stash and worktree rows. Ported from RepoReadTests.swift at 6fa6d40; the DiffReader
// cases (a merge's diff is against its first parent, the argument contract, -w, compare, the amend patch) from
// RepoReadTests.swift 175-311 at fa39b0c.
using System.Text;

namespace Histq.Core.Tests;

public sealed class RepoReadTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The fixture copy, its <c>graph</c> repo and the read environment for it (as every automatic read uses).</summary>
    private sealed class Graph : IDisposable
    {
        private Graph(FixtureCopy copy, string repo, Dictionary<string, string> env)
        {
            Copy = copy;
            Repo = repo;
            Env = env;
        }

        public FixtureCopy Copy { get; }

        public string Repo { get; }

        public Dictionary<string, string> Env { get; }

        public GitRunner Runner => Copy.Runner;

        public static async Task<Graph> CreateAsync()
        {
            var copy = await Fixtures.CopyAsync();
            try
            {
                var repo = copy.Repo("graph");
                var env = await GitInvocation.ReadEnvironmentAsync(null, copy.Base, copy.Runner, repo, ct: Token);
                return new Graph(copy, repo, env);
            }
            catch
            {
                copy.Dispose();
                throw;
            }
        }

        /// <summary>The read environment for another repo of the copy (each folder gets its own filter listing).</summary>
        public Task<Dictionary<string, string>> ReadEnvironmentAsync(string repo) =>
            GitInvocation.ReadEnvironmentAsync(null, Copy.Base, Copy.Runner, repo, ct: Token);

        public void Dispose() => Copy.Dispose();
    }

    // The log streams every commit in pages, a merge keeps both parents, and stash internals are no rows.
    [Fact]
    public async Task LogKeepsMergesAndHidesStashInternals()
    {
        using var graph = await Graph.CreateAsync();

        var pages = new List<IReadOnlyList<Commit>>();
        await foreach (var page in LogReader.PagesAsync(graph.Runner, graph.Repo, graph.Env, pageSize: 4, ct: Token))
        {
            pages.Add(page);
        }

        var commits = pages.SelectMany(page => page).ToList();
        var hashes = commits.Select(c => c.Hash).ToHashSet(StringComparer.Ordinal);
        Assert.True(pages.Count > 1);
        Assert.All(pages.SkipLast(1), page => Assert.Equal(4, page.Count));
        Assert.Equal(commits.Count, hashes.Count); // No commit twice.
        var expected = await graph.Copy.GitAsync(["rev-list", "--count", "--exclude=refs/stash", "--all"], graph.Repo, ct: Token);
        Assert.Equal(expected, commits.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var merge = Assert.Single(commits, c => c.Subject == "Merge branch 'develop'");
        var mergeParents = await graph.Copy.GitAsync(["rev-parse", "v1.0^1", "v1.0^2"], graph.Repo, ct: Token);
        Assert.Equal(mergeParents.Split('\n'), merge.Parents);
        Assert.Equal("Histq Fixture", merge.AuthorName);
        Assert.Equal("fixture@histq.invalid", merge.AuthorEmail);

        // The stash's base (main's tip) is a row; the stash commit and its index and untracked commits are not.
        var stashCommits = (await graph.Copy.GitAsync(
            ["rev-parse", "stash@{0}^1", "stash@{0}", "stash@{0}^2", "stash@{0}^3"], graph.Repo, ct: Token)).Split('\n');
        Assert.Equal(4, stashCommits.Length);
        Assert.Contains(stashCommits[0], hashes);
        foreach (var hidden in stashCommits.Skip(1))
        {
            Assert.False(hashes.Contains(hidden), $"stash internal {hidden} is a log row");
        }
    }

    // Refs carry HEAD (branch or detached), upstream ahead/behind counts and the annotated tag's peeled commit.
    [Fact]
    public async Task RefsCarryTrackingAndPeeledTags()
    {
        using var graph = await Graph.CreateAsync();
        var refs = await RefReader.ReadAsync(graph.Runner, graph.Repo, graph.Env, Token);
        var mainTip = await graph.Copy.GitAsync(["rev-parse", "main"], graph.Repo, ct: Token);

        Assert.Equal(new Head.Branch("main", mainTip), refs.Head);
        var branches = refs.LocalBranches.ToDictionary(branch => branch.Name, StringComparer.Ordinal);
        Assert.Equal(
            new HashSet<string>(["main", "develop", "feature", "series", "wt"], StringComparer.Ordinal),
            branches.Keys.ToHashSet(StringComparer.Ordinal));
        var main = branches["main"];
        Assert.True(main.IsHead && main.Upstream == "origin/main" && main.Ahead == 0 && main.Behind == 0);
        var develop = branches["develop"];
        Assert.True(develop.Upstream == "origin/develop" && develop.Ahead == 1 && develop.Behind == 0);
        var feature = branches["feature"];
        Assert.True(feature.Upstream == "origin/feature" && feature.Ahead == 0 && feature.Behind == 1);
        Assert.Null(branches["series"].Upstream);

        Assert.Equal(
            new HashSet<string>(["origin/main", "origin/develop", "origin/feature"], StringComparer.Ordinal),
            refs.RemoteBranches.Select(branch => branch.Name).ToHashSet(StringComparer.Ordinal));
        Assert.All(refs.RemoteBranches, branch => Assert.True(branch.Remote == "origin" && branch.TipDate is not null));
        var mainTime = await graph.Copy.GitAsync(["log", "-1", "--format=%ct", "main"], graph.Repo, ct: Token);
        Assert.NotNull(main.TipDate);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeSeconds(long.Parse(mainTime, System.Globalization.CultureInfo.InvariantCulture)),
            main.TipDate);

        var tags = refs.Tags.ToDictionary(tag => tag.Name, StringComparer.Ordinal);
        var annotated = tags["v1.0"];
        var tagObject = await graph.Copy.GitAsync(["rev-parse", "refs/tags/v1.0"], graph.Repo, ct: Token);
        var tagCommit = await graph.Copy.GitAsync(["rev-parse", "v1.0^{commit}"], graph.Repo, ct: Token);
        Assert.True(annotated.IsAnnotated && annotated.Target == tagObject && annotated.Commit == tagCommit);
        Assert.NotEqual(tagObject, tagCommit);
        var lightweight = tags["v0.1"];
        var lightCommit = await graph.Copy.GitAsync(["rev-parse", "v0.1"], graph.Repo, ct: Token);
        Assert.True(!lightweight.IsAnnotated && lightweight.Target == lightCommit && lightweight.Commit == lightCommit);

        // A rebase stopped on a conflict leaves HEAD detached.
        var rebasing = graph.Copy.Repo("conflict-rebase");
        var rebasingRefs = await RefReader.ReadAsync(
            graph.Runner, rebasing, await graph.ReadEnvironmentAsync(rebasing), Token);
        var rebasingHead = await graph.Copy.GitAsync(["rev-parse", "HEAD"], rebasing, ct: Token);
        Assert.Equal(new Head.Detached(rebasingHead), rebasingRefs.Head);
        Assert.DoesNotContain(rebasingRefs.LocalBranches, branch => branch.IsHead);
    }

    // Status covers staged, unstaged, untracked, the staged rename, a file named -rf and conflicts.
    [Fact]
    public async Task StatusCoversEveryKind()
    {
        using var graph = await Graph.CreateAsync();
        var status = await StatusReader.ReadAsync(graph.Runner, graph.Repo, graph.Env, Token);

        Assert.Equal("main", status.Branch.Name);
        Assert.True(status.Branch.Upstream == "origin/main" && status.Branch.Ahead == 0 && status.Branch.Behind == 0);
        var byPath = status.Entries.ToDictionary(entry => entry.Path, StringComparer.Ordinal);

        var app = byPath["src/app.swift"];
        Assert.True(app.Kind == StatusEntryKind.Ordinary && app.Index == StatusEntryChange.Modified
                    && app.Worktree == StatusEntryChange.Modified);
        Assert.Equal(StatusEntryChange.Added, byPath["staged.txt"].Index);
        Assert.Equal(StatusEntryChange.Modified, byPath["README.md"].Worktree);
        Assert.Equal(StatusEntryChange.Unmodified, byPath["README.md"].Index);
        var rename = byPath["new-name.txt"];
        Assert.True(rename.Kind == StatusEntryKind.Renamed && rename.OriginalPath == "old-name.txt" && rename.Similarity == 100);
        Assert.Equal(StatusEntryChange.Renamed, rename.Index);
        Assert.Equal(StatusEntryKind.Untracked, byPath["-rf"].Kind);
        Assert.Equal(StatusEntryKind.Untracked, byPath["untracked.txt"].Kind);

        Assert.Equal(Paths("src/app.swift", "staged.txt", "new-name.txt"), Paths(status.Staged));
        Assert.Equal(Paths("src/app.swift", "README.md", "no-newline.txt", "image.bin"), Paths(status.Unstaged));
        Assert.Equal(Paths("-rf", "untracked.txt"), Paths(status.Untracked));
        Assert.Empty(status.Conflicted);

        // A merge stopped on conflicts: both-modified, modified/deleted and add/add.
        var conflict = graph.Copy.Repo("conflict");
        var merging = await StatusReader.ReadAsync(graph.Runner, conflict, await graph.ReadEnvironmentAsync(conflict), Token);
        var codes = merging.Conflicted.ToDictionary(
            entry => entry.Path, entry => $"{(char)entry.Index}{(char)entry.Worktree}", StringComparer.Ordinal);
        Assert.Equal(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["long.txt"] = "UU", ["gone.txt"] = "UD", ["add.txt"] = "AA",
            },
            codes);
        Assert.True(merging.Entries.Count == 3 && merging.Staged.Count == 0 && merging.Unstaged.Count == 0);

        // The same conflicts mid-rebase: HEAD is detached.
        var rebasing = graph.Copy.Repo("conflict-rebase");
        var rebaseStatus = await StatusReader.ReadAsync(
            graph.Runner, rebasing, await graph.ReadEnvironmentAsync(rebasing), Token);
        Assert.True(rebaseStatus.Branch.Name is null && rebaseStatus.Branch.Commit is not null);
        Assert.Equal(3, rebaseStatus.Conflicted.Count);
    }

    // Stashes come with their base commit and the linked worktree is found.
    [Fact]
    public async Task StashBasesAndWorktrees()
    {
        using var graph = await Graph.CreateAsync();
        var stashes = await StashWorktreeReader.StashesAsync(graph.Runner, graph.Repo, graph.Env, Token);
        Assert.Equal(2, stashes.Count);
        foreach (var stash in stashes)
        {
            var expected = await graph.Copy.GitAsync(
                ["rev-parse", stash.Selector, $"{stash.Selector}^1"], graph.Repo, ct: Token);
            Assert.Equal(expected, stash.Hash + "\n" + stash.Base);
        }

        Assert.True(stashes[0].Message.EndsWith("scratch with untracked", StringComparison.Ordinal)
                    && stashes[0].OtherParents.Count == 2);
        Assert.True(stashes[1].Message.EndsWith("guide tweaks", StringComparison.Ordinal)
                    && stashes[1].OtherParents.Count == 1);

        var worktrees = await StashWorktreeReader.WorktreesAsync(graph.Runner, graph.Repo, graph.Env, Token);
        Assert.Equal(2, worktrees.Count);
        Assert.True(worktrees[0].IsMain);
        AssertSamePath(graph.Repo, worktrees[0].Path);
        Assert.Equal("refs/heads/main", worktrees[0].Branch);
        var linked = worktrees[1];
        var wtTip = await graph.Copy.GitAsync(["rev-parse", "wt"], graph.Repo, ct: Token);
        Assert.False(linked.IsMain);
        AssertSamePath(graph.Copy.Repo("graph-wt"), linked.Path);
        Assert.True(linked.Branch == "refs/heads/wt" && linked.Head == wtTip && !linked.IsDetached);
    }

    // Security: a worktree whose path is a share, a device or a relative path (a tampered .git/worktrees entry) is left
    // out of the list and counted, never made a native path (a relative one would resolve against the process folder);
    // the main worktree stays the first entry even when it is the one refused.
    [Fact]
    public void WorktreeListRefusesNetworkDeviceAndRelativePaths()
    {
        static byte[] Output(params string[] paths) => Encoding.UTF8.GetBytes(string.Concat(
            paths.Select(path => $"worktree {path}\0HEAD {new string('a', 40)}\0branch refs/heads/b\0\0")));

        var windows = StashWorktreeReader.ParseWorktrees(Output(
            "C:/main", @"\\server\share\wt", "//server/share/wt", @"\\?\C:\wt", @"\\.\pipe\wt", @"\??\C:\wt",
            "relative/wt", "/rooted/wt", "C:drive-relative", "D:/ok"), PathFlavor.Windows);
        Assert.Equal(8, windows.Refused);
        Assert.Equal(
            [StashWorktreeReader.NativePath("C:/main"), StashWorktreeReader.NativePath("D:/ok")],
            windows.Select(worktree => worktree.Path));
        Assert.True(windows[0].IsMain && !windows[1].IsMain);

        var refusedMain = StashWorktreeReader.ParseWorktrees(Output(@"\\server\share\main", "D:/ok"), PathFlavor.Windows);
        Assert.Equal(1, refusedMain.Refused);
        Assert.False(Assert.Single(refusedMain).IsMain);

        // POSIX paths only off Windows: there NativePath would give `/repo/main` a drive.
        if (!OperatingSystem.IsWindows())
        {
            var posix = StashWorktreeReader.ParseWorktrees(Output("/repo/main", "relative/wt", "/repo/wt"), PathFlavor.Posix);
            Assert.Equal(1, posix.Refused);
            Assert.Equal(["/repo/main", "/repo/wt"], posix.Select(worktree => worktree.Path));
        }
    }

    // A merge commit's diff is against its first parent: its files match diff-tree <first parent> <merge>.
    [Fact]
    public async Task MergeCommitDiffIsAgainstFirstParent()
    {
        using var graph = await Graph.CreateAsync();
        // v1.0 = "Merge branch 'develop'": a clean merge, so a combined diff (`--cc`) has no file at all.
        var expected = (await graph.Copy.GitAsync(
            ["diff-tree", "-r", "--name-only", "--no-commit-id", "v1.0^1", "v1.0"], graph.Repo, ct: Token)).Split('\n');
        Assert.NotEmpty(expected);
        var diffs = await DiffReader.CommitAsync("v1.0", graph.Runner, graph.Repo, graph.Env, ct: Token);
        Assert.Equal(expected, diffs.Select(diff => diff.Path));
        Assert.All(diffs, diff => Assert.True(!diff.IsCombined && diff.Hunks.Count > 0));

        var config = await DiffReader.CommitAsync(
            "v1.0", graph.Runner, graph.Repo, graph.Env, ["src/config.swift"], ct: Token);
        var numstat = await graph.Copy.GitAsync(
            ["diff", "--numstat", "v1.0^1", "v1.0", "--", "src/config.swift"], graph.Repo, ct: Token);
        var file = Assert.Single(config);
        Assert.Equal(numstat, $"{file.Additions}\t{file.Deletions}\tsrc/config.swift");
    }

    // Compare arguments keep revisions after --end-of-options and paths after --; a null head is one revision.
    [Fact]
    public void CompareArguments()
    {
        var args = DiffReader.CompareArguments("--output=x", "main", ["-rf"], context: null);
        Assert.Equal("--literal-pathspecs", args[0]);
        var end = args.IndexOf("--end-of-options");
        Assert.True(end >= 0);
        Assert.Equal(["--output=x", "main", "--", "-rf"], args[(end + 1)..]);
        var worktree = DiffReader.CompareArguments("HEAD", null, ["docs/*.md"], context: 3);
        Assert.Equal(["--end-of-options", "HEAD", "--", "docs/*.md"], worktree[^4..]);
        Assert.True(worktree.Contains("-U3") && worktree.Contains("--no-ext-diff") && worktree.Contains("--no-textconv"));

        var files = DiffReader.CompareFilesArguments("--output=x", "main");
        Assert.Equal("diff", files[0]);
        Assert.Equal(["--end-of-options", "--output=x", "main", "--"], files[^4..]);
        foreach (var flag in new[] { "--no-relative", "--no-color", "-z", "-M", "--name-status", "--no-ext-diff", "--no-textconv" })
        {
            var index = files.IndexOf(flag);
            Assert.True(index >= 0 && index < files.Count - 4, flag);
        }

        Assert.Equal(["--end-of-options", "HEAD", "--"], DiffReader.CompareFilesArguments("HEAD", null)[^3..]);
    }

    // -w is passed only when asked, and never to the patch text: a whitespace-only edit still shows there.
    [Fact]
    public async Task WhitespaceIgnoredOnlyWhenAsked()
    {
        Assert.DoesNotContain("-w", DiffReader.CompareArguments("HEAD", null, [], context: null));
        var ignoring = DiffReader.CompareArguments("HEAD", null, [], context: null, ignoringWhitespace: true);
        var end = ignoring.IndexOf("--end-of-options");
        var flag = ignoring.IndexOf("-w");
        Assert.True(flag >= 0 && flag < end);

        using var graph = await Graph.CreateAsync();
        const string path = "src/config.swift";
        var file = Path.Combine(graph.Repo, "src", "config.swift");
        var text = await File.ReadAllTextAsync(file, Token);
        Assert.Contains("    var debug", text, StringComparison.Ordinal);
        await File.WriteAllBytesAsync(
            file, Encoding.UTF8.GetBytes(text.Replace("    var debug", "\tvar debug", StringComparison.Ordinal)), Token);

        Task<IReadOnlyList<FileDiff>> Read(bool ignoring) =>
            DiffReader.UnstagedAsync(graph.Runner, graph.Repo, graph.Env, [path], ignoringWhitespace: ignoring, ct: Token);
        Assert.Equal([path], (await Read(false)).Select(diff => diff.Path));
        Assert.Empty(await Read(true)); // -w hides a whitespace-only edit.
        var patch = await DiffReader.PatchTextAsync(
            DiffReader.PatchSource.Unstaged, graph.Runner, graph.Repo, graph.Env, Token);
        Assert.Contains($"+++ b/{path}", patch, StringComparison.Ordinal);
        Assert.Contains("+\tvar debug", patch, StringComparison.Ordinal);
    }

    // Compare reads two commits as diff-tree does, and the working tree without untracked files.
    [Fact]
    public async Task CompareReadsCommitsAndWorktree()
    {
        using var graph = await Graph.CreateAsync();
        var expected = (await graph.Copy.GitAsync(
            ["diff-tree", "-r", "--name-only", "--no-commit-id", "v1.0^1", "v1.0"], graph.Repo, ct: Token)).Split('\n');
        Assert.NotEmpty(expected);
        var list = await DiffReader.CompareFilesAsync("v1.0^1", "v1.0", graph.Runner, graph.Repo, graph.Env, Token);
        var fields = Fields(list);
        Assert.Equal(expected, Enumerable.Range(0, fields.Count).Where(i => i % 2 == 1).Select(i => fields[i]));

        var config = await DiffReader.CompareAsync(
            "v1.0^1", "v1.0", graph.Runner, graph.Repo, graph.Env, ["src/config.swift"], ct: Token);
        var numstat = await graph.Copy.GitAsync(
            ["diff", "--numstat", "v1.0^1", "v1.0", "--", "src/config.swift"], graph.Repo, ct: Token);
        var file = Assert.Single(config);
        Assert.Equal(numstat, $"{file.Additions}\t{file.Deletions}\tsrc/config.swift");

        var worktree = await DiffReader.CompareFilesAsync("HEAD", null, graph.Runner, graph.Repo, graph.Env, Token);
        var paths = Fields(worktree).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("README.md", paths);
        Assert.DoesNotContain("untracked.txt", paths);
    }

    // The amend patch holds the last commit's changes and the staged ones (the root commit's files on a root).
    [Fact]
    public async Task StagedAgainstParentCoversLastCommit()
    {
        using var graph = await Graph.CreateAsync();

        // A new repo with one commit per file, then `staged.txt` staged.
        async Task<string> MakeRepo(string name, string[] commits)
        {
            var repo = graph.Copy.Repo(name);
            await graph.Copy.GitAsync(["init", "-q", "-b", "main", repo], graph.Copy.Root, ct: Token);
            await graph.Copy.GitAsync(["config", "user.name", "Histq Test"], repo, ct: Token);
            await graph.Copy.GitAsync(["config", "user.email", "test@histq.invalid"], repo, ct: Token);
            foreach (var file in commits.Append("staged.txt"))
            {
                await File.WriteAllBytesAsync(Path.Combine(repo, file), Encoding.UTF8.GetBytes(file + "\n"), Token);
                await graph.Copy.GitAsync(["add", file], repo, ct: Token);
                if (file != "staged.txt")
                {
                    await graph.Copy.GitAsync(["commit", "-q", "-m", file], repo, ct: Token);
                }
            }

            return repo;
        }

        async Task<string> AmendPatch(string repo) =>
            await DiffReader.PatchTextAsync(
                DiffReader.PatchSource.StagedAgainstParent, graph.Runner, repo, await graph.ReadEnvironmentAsync(repo),
                Token);

        var two = await AmendPatch(await MakeRepo("amend-two", ["first.txt", "second.txt"]));
        Assert.Contains("+++ b/second.txt", two, StringComparison.Ordinal);
        Assert.Contains("+++ b/staged.txt", two, StringComparison.Ordinal);
        Assert.DoesNotContain("first.txt", two, StringComparison.Ordinal); // The parent's own files are no change.

        var root = await AmendPatch(await MakeRepo("amend-root", ["first.txt"]));
        Assert.Contains("+++ b/first.txt", root, StringComparison.Ordinal);
        Assert.Contains("+++ b/staged.txt", root, StringComparison.Ordinal);
    }

    /// <summary>The NUL-separated fields of <paramref name="data"/> as UTF-8 text, empty ones dropped.</summary>
    private static List<string> Fields(byte[] data) =>
        [.. Encoding.UTF8.GetString(data).Split('\0', StringSplitOptions.RemoveEmptyEntries)];

    private static HashSet<string> Paths(params string[] paths) => paths.ToHashSet(StringComparer.Ordinal);

    private static HashSet<string> Paths(IEnumerable<StatusEntry> entries) =>
        entries.Select(entry => entry.Path).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The same folder: full paths compared exactly, case-insensitively on Windows (git may report another drive letter
    /// case). The fixture copy's folder has its links resolved and, on Windows, its long name, as git reports it.
    /// </summary>
    private static void AssertSamePath(string expected, string actual)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var left = Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected));
        var right = Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual));
        Assert.True(string.Equals(left, right, comparison), $"{actual} is not {expected}");
    }
}
