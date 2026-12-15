// Tests for the file history and blame readers: paths and revisions from the repo never become options or pathspec
// magic, a real blame of the `graph` fixture groups lines by commit (at a commit and of the working tree, where an edit
// shows as not committed), `--follow` keeps the old path across a rename, and the streamed reads (history pages,
// incremental blame batches) add up to the whole reads. Ported from FileHistoryBlameTests.swift at 52c12c9. Windows
// addition: a `:(glob)*` path next to the dash and star paths (argument order and a literal read).
namespace Histq.Core.Tests;

public sealed class FileHistoryBlameTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A private copy of the fixtures, its <c>graph</c> repo and the read environment for it.</summary>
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

        public Task<string> GitAsync(IReadOnlyList<string> args) => Copy.GitAsync(args, Repo, ct: Token);

        public void Dispose() => Copy.Dispose();
    }

    // Arguments.

    // History keeps a dash, star or glob-magic path literal after --, the rev after --end-of-options, --follow only
    // when asked.
    [Fact]
    public void HistoryArguments()
    {
        foreach (var path in new[] { "-rf", "docs/*.md", ":(glob)*" })
        {
            var args = FileHistoryReader.Arguments(path, "--all", follow: false);
            Assert.Equal("--literal-pathspecs", args[0]);
            Assert.Equal(["--", path], args.TakeLast(2));
            var end = args.ToList().IndexOf("--end-of-options");
            Assert.True(end >= 0);
            Assert.Equal("--all", args[end + 1]);
            Assert.Contains("--no-ext-diff", args);
            Assert.Contains("--no-textconv", args);
            Assert.DoesNotContain("--follow", args);
        }

        Assert.Equal(
            ["--end-of-options", "HEAD", "--", "a"], FileHistoryReader.Arguments("a", null, follow: false).TakeLast(4));
        var follow = FileHistoryReader.Arguments("a", null, follow: true).ToList();
        Assert.Single(follow, argument => argument == "--follow");
        Assert.True(follow.IndexOf("--follow") < follow.IndexOf("--end-of-options"));
    }

    // Blame resolves the rev after --end-of-options and passes the path after -- without --end-of-options.
    [Fact]
    public void BlameArguments()
    {
        Assert.Equal(
            ["rev-parse", "--verify", "--end-of-options", "--output=x^{commit}"],
            BlameReader.ResolveArguments("--output=x"));
        Assert.Equal(["blame", "--porcelain", "--no-textconv", "--", "-rf"], BlameReader.BlameArguments("-rf", null));
        var oid = new string('a', 40);
        Assert.Equal(
            ["blame", "--porcelain", "--no-textconv", oid, "--", "docs/*.md"],
            BlameReader.BlameArguments("docs/*.md", oid));
        Assert.Equal(
            ["blame", "--incremental", "--no-textconv", "--", ":(glob)*"],
            BlameReader.IncrementalArguments(":(glob)*", null));
    }

    // Real reads.

    // Blame at a commit oid groups the guide's lines by the two commits that wrote them.
    [Fact]
    public async Task BlameAtCommit()
    {
        using var graph = await Graph.CreateAsync();
        var head = await graph.GitAsync(["rev-parse", "HEAD"]);
        var groups = await BlameReader.ReadAsync(
            "docs/guide.md", graph.Runner, graph.Repo, graph.Env, revision: head, ct: Token);

        Assert.Equal(["Add guide", "Link README from guide"], groups.Select(group => group.Summary));
        Assert.All(groups, group => Assert.True(group.IsCommitted && group.AuthorName == "Histq Fixture"));
        Assert.Equal(
            [["# Guide", "", "How to use the fixture."], ["", "See README.md."]],
            groups.Select(group => group.Lines.Select(line => line.Text).ToArray()));
        Assert.Equal([1, 2, 3, 4, 5], groups.SelectMany(group => group.Lines).Select(line => line.FinalLine));
        Assert.Equal([1, 2, 3], groups[0].Lines.Select(line => line.OriginalLine));
        Assert.Equal(await graph.GitAsync(["rev-parse", "v0.1"]), groups[0].Hash);
        Assert.True(groups[0].AuthorDate.ToUnixTimeSeconds() > 0);
    }

    // A working tree blame reports an edited line as not committed.
    [Fact]
    public async Task BlameWorkingTree()
    {
        using var graph = await Graph.CreateAsync();
        var guide = Path.Combine(graph.Repo, "docs", "guide.md");
        await File.AppendAllTextAsync(guide, "local edit\n", Token);

        var groups = await BlameReader.ReadAsync("docs/guide.md", graph.Runner, graph.Repo, graph.Env, ct: Token);
        Assert.Equal(["Add guide", "Link README from guide"], groups.Select(group => group.Summary).Take(2));
        Assert.Equal(3, groups.Count);
        var last = groups[^1];
        Assert.False(last.IsCommitted);
        Assert.Equal("Not Committed Yet", last.AuthorName);
        Assert.Equal(["local edit"], last.Lines.Select(line => line.Text));
        Assert.Equal([6], last.Lines.Select(line => line.FinalLine));
    }

    // Blame refuses a revision that is not a commit.
    [Fact]
    public async Task BlameRejectsOptionRevision()
    {
        using var graph = await Graph.CreateAsync();
        await Assert.ThrowsAsync<GitError>(() => BlameReader.ReadAsync(
            "docs/guide.md", graph.Runner, graph.Repo, graph.Env, revision: "--output=x", ct: Token));
    }

    // --follow lists the commits before a rename with the old path; without it the history starts at the rename.
    [Fact]
    public async Task FollowAcrossRename()
    {
        using var graph = await Graph.CreateAsync();
        // The fixture has `old-name.txt` -> `new-name.txt` staged; commit it in this copy.
        await graph.GitAsync(["commit", "-q", "-m", "Rename old-name"]);

        var followed = await FileHistoryReader.ReadAsync(
            "new-name.txt", graph.Runner, graph.Repo, graph.Env, follow: true, ct: Token);
        Assert.Equal(["Rename old-name", "Initial commit"], followed.Select(entry => entry.Commit.Subject));
        var rename = followed[0];
        Assert.Equal('R', rename.Status);
        Assert.Equal("new-name.txt", rename.Path);
        Assert.Equal("old-name.txt", rename.OldPath);
        var initial = followed[^1];
        Assert.Equal('A', initial.Status);
        Assert.Equal("old-name.txt", initial.Path);
        Assert.Null(initial.OldPath);
        Assert.Equal("Histq Fixture", initial.Commit.AuthorName);
        Assert.Empty(initial.Commit.Parents);

        var plain = await FileHistoryReader.ReadAsync("new-name.txt", graph.Runner, graph.Repo, graph.Env, ct: Token);
        Assert.Equal(["Rename old-name"], plain.Select(entry => entry.Commit.Subject));
        Assert.Equal('A', plain[0].Status);
        Assert.Equal("new-name.txt", plain[0].Path);
    }

    // The streamed pages, one entry each, add up to the whole read: across a rename and a many-file path.
    [Fact]
    public async Task PagesMatchRead()
    {
        using var graph = await Graph.CreateAsync();
        await graph.GitAsync(["commit", "-q", "-m", "Rename old-name"]);

        foreach (var (path, follow) in new[] { ("new-name.txt", true), (".", false) })
        {
            var whole = await FileHistoryReader.ReadAsync(
                path, graph.Runner, graph.Repo, graph.Env, follow: follow, ct: Token);
            var pages = new List<IReadOnlyList<FileHistoryEntry>>();
            await foreach (var page in FileHistoryReader.PagesAsync(
                               path, graph.Runner, graph.Repo, graph.Env, follow: follow, firstPage: 1,
                               interval: TimeSpan.Zero, ct: Token))
            {
                pages.Add(page);
            }

            Assert.True(whole.Count > 1);
            Assert.Equal(whole.Count, pages.Count);
            Assert.Equal(whole, pages.SelectMany(page => page));
        }
    }

    // Incremental groups on the file's own lines give the porcelain blame: a commit's metadata reused in a later group,
    // a multi-line group, an uncommitted line.
    [Fact]
    public async Task IncrementalMatchesPorcelain()
    {
        using var graph = await Graph.CreateAsync();
        var file = Path.Combine(graph.Repo, "blamed.txt");
        await File.WriteAllTextAsync(file, "a1\na2\na3\na4\na5\na6\n", Token);
        await graph.GitAsync(["add", "blamed.txt"]);
        await graph.GitAsync(["commit", "-q", "-m", "Write A", "--", "blamed.txt"]);
        // Lines 3-4 from a second commit: the first commit's lines 1-2 and 5-6 come as two groups.
        await File.WriteAllTextAsync(file, "a1\na2\nb3\nb4\na5\na6\n", Token);
        await graph.GitAsync(["commit", "-q", "-m", "Change B", "--", "blamed.txt"]);
        await File.WriteAllTextAsync(file, "a1\na2\nb3\nb4\na5\na6\nlocal\n", Token);

        var porcelain = await BlameReader.ReadAsync("blamed.txt", graph.Runner, graph.Repo, graph.Env, ct: Token);
        var map = new BlameMap(BlameReader.Lines(await File.ReadAllBytesAsync(file, Token)));
        var batches = 0;
        await foreach (var batch in BlameReader.BatchesAsync(
                           "blamed.txt", graph.Runner, graph.Repo, graph.Env, interval: TimeSpan.Zero, ct: Token))
        {
            map.Apply(batch);
            batches++;
        }

        Assert.Equal(["Write A", "Change B", "Write A"], porcelain.Select(group => group.Summary).Take(3));
        Assert.Equal([2, 2, 2, 1], porcelain.Select(group => group.Lines.Count));
        Assert.True(batches >= 4);
        Assert.Equal(7, map.Blamed);
        Assert.Equal(3, map.Commits.Count);
        // git dates the not-committed lines "now" on each run: the two runs can be a second apart (seen on CI).
        static BlameGroup Undated(BlameGroup group) => group.IsCommitted ? group : group with { AuthorDate = default };
        Assert.Equal(porcelain.Select(Undated), map.Groups.Select(Undated));
    }

    // With log.follow=true in the repo config, Follow off still stops the history at the rename.
    [Fact]
    public async Task FollowConfigIgnoredWhenOff()
    {
        using var graph = await Graph.CreateAsync();
        await graph.GitAsync(["commit", "-q", "-m", "Rename old-name"]);
        await graph.GitAsync(["config", "log.follow", "true"]);

        var plain = await FileHistoryReader.ReadAsync("new-name.txt", graph.Runner, graph.Repo, graph.Env, ct: Token);
        Assert.Equal(["Rename old-name"], plain.Select(entry => entry.Commit.Subject));
        var followed = await FileHistoryReader.ReadAsync(
            "new-name.txt", graph.Runner, graph.Repo, graph.Env, follow: true, ct: Token);
        Assert.Equal(["Rename old-name", "Initial commit"], followed.Select(entry => entry.Commit.Subject));
    }

    // A history path holding a star or glob magic is literal, so it matches no file.
    [Fact]
    public async Task HistoryStarIsLiteral()
    {
        using var graph = await Graph.CreateAsync();
        foreach (var path in new[] { "docs/*.md", ":(glob)*" })
        {
            Assert.Empty(await FileHistoryReader.ReadAsync(path, graph.Runner, graph.Repo, graph.Env, ct: Token));
        }

        var guide = await FileHistoryReader.ReadAsync("docs/guide.md", graph.Runner, graph.Repo, graph.Env, ct: Token);
        Assert.Equal(["Link README from guide", "Add guide"], guide.Select(entry => entry.Commit.Subject));
        Assert.All(guide, entry => Assert.Equal("docs/guide.md", entry.Path));
    }
}
