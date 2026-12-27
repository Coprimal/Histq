// The log the core holds (`LogStore`) against the same log as arrays, on real repositories: what `LogReader.PagesAsync`
// reads and `GraphLayout` lays out, and every question about a log that a `RepoSnapshot` of either answers. Then what only
// the store has: the layout asked for meanwhile, versions, windows and lists, and who frees them. The counterpart of
// HistqCore's LogStoreTests.swift.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace Histq.Core.Tests;

public sealed class LogStoreTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    private const string NoScripts = "Windows starts no script as git.";

    /// <summary>The hash of no commit.</summary>
    private static readonly string Gone = new('e', 40);

    private static readonly LogStore.Layout Plain = new(GraphLayout.Coloring.Branch, [], [], []);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The two logs

    /// <summary>A log as arrays, laid out as the app did.</summary>
    /// <param name="isWhole">Laid out with all commits known, so a top row whose base is missing gets no line.</param>
    private static RepoSnapshot Arrays(
        IReadOnlyList<Commit> commits, LogStore.Layout layout, bool isWhole, bool isComplete = true)
    {
        var index = commits.Select((commit, at) => (commit.Hash, at)).ToDictionary(
            entry => entry.Hash, entry => entry.at, StringComparer.Ordinal);
        var graph = new GraphLayout(layout.Pinned, layout.Coloring);
        var top = graph.Append(layout.Top.Select(row =>
            isWhole && row.Base is { } hash && !index.ContainsKey(hash) ? row with { Base = null } : row).ToList()).ToList();
        var below = graph.Copy();
        graph.Hang(layout.Hung);
        var rows = graph.Append(commits, Token);
        if (isComplete)
        {
            top.AddRange(below.Append(graph.Waiting.Select(row => row with { Base = null }).ToList()));
        }

        var hung = graph.Hung.ToArray();
        return new RepoSnapshot
        {
            Commits = commits, Rows = rows, CommitIndex = index, SyntheticRows = top, Hung = hung, IsComplete = isComplete,
            Lanes = rows.Concat(top).Concat(hung.Select(row => row.Row)).Select(row => row.Width).DefaultIfEmpty(0).Max(),
        };
    }

    private static RepoSnapshot Of(LogStore log) => new() { Store = log, IsComplete = log.IsComplete };

    private static void AssertEqual(RepoSnapshot arrays, LogStore store)
    {
        var log = Of(store);
        var all = Enumerable.Range(0, arrays.Commits.Count).ToArray();
        Assert.Equal(arrays.IsComplete, log.IsComplete);
        Assert.Equal(all.Length, store.Count);
        Assert.Equal((all.Length, all.Length, all.Length), (log.Commits.Count, log.Rows.Count, log.CommitIndex.Count));
        // One by one through the windows, then in a loop past them.
        Assert.Equal(arrays.Commits, all.Select(at => log.Commits[at]));
        Assert.Equal(arrays.Rows, all.Select(at => log.Rows[at]));
        Assert.Equal(arrays.Commits, log.Commits);
        Assert.Equal(arrays.Rows, log.Rows);
        Assert.Equal(arrays.SyntheticRows, log.SyntheticRows);
        Assert.Equal(arrays.Hung, log.Hung);
        Assert.Equal(arrays.Lanes, log.Lanes);
        Assert.All(arrays.Commits, commit => Assert.Equal(arrays.CommitIndex[commit.Hash], log.CommitIndex[commit.Hash]));
        Assert.Equal(arrays.CommitIndex.OrderBy(pair => pair.Value), log.CommitIndex);
        Assert.Equal(log.CommitIndex.Select(pair => pair.Key), log.CommitIndex.Keys);
        Assert.Equal(all, log.CommitIndex.Values);
    }

    // A random repository

    /// <summary>A repository with branches, merges and several authors, made from a fixed seed.</summary>
    private sealed class TestRepo : IDisposable
    {
        public static readonly string[] Branches = ["main", "side", "topic/a", "topic/b", "old", "release"];

        /// <summary>The same person can have two emails, and two the same name.</summary>
        private static readonly string[] Authors =
        [
            "Ann <ann@histq.invalid>", "Ann <ann.long.address@histq.invalid>", "Bob <bob@histq.invalid>",
            "Jörg Müller <jörg@histq.invalid>", "Bob <other.bob@histq.invalid>", "Eve <>",
        ];

        private TestRepo(Sandbox sandbox, string folder, Dictionary<string, string> env, int seed)
        {
            (Sandbox, Folder, Env, Random) = (sandbox, folder, env, new Random(seed));
        }

        public Sandbox Sandbox { get; }

        public string Folder { get; }

        public IReadOnlyDictionary<string, string> Env { get; }

        public Random Random { get; }

        /// <summary>In the order they were made.</summary>
        public List<string> Hashes { get; } = [];

        /// <summary>Each branch's commit, as its place in <see cref="Hashes"/>.</summary>
        public int?[] Tips { get; } = new int?[Branches.Length];

        public static async Task<TestRepo> CreateAsync(int commits, int seed, bool isBare = false, string name = "random")
        {
            var sandbox = await Sandbox.CreateAsync();
            try
            {
                var folder = Path.Combine(sandbox.Root, name);
                await sandbox.GitAsync(
                    ["init", "-q", "-b", "main", .. isBare ? ["--bare"] : Array.Empty<string>(), folder], sandbox.Root);
                var env = await GitInvocation.ReadEnvironmentAsync(null, sandbox.Base, sandbox.Runner, folder, ct: Token);
                var repo = new TestRepo(sandbox, folder, env, seed);
                if (commits > 0)
                {
                    await repo.AddAsync(commits);
                }

                return repo;
            }
            catch
            {
                sandbox.Dispose();
                throw;
            }
        }

        /// <summary>Adds commits to random branches; about a quarter are merges.</summary>
        public async Task AddAsync(int count)
        {
            var start = Hashes.Count;
            var stream = new StringBuilder();
            string Data(string text) => $"data {Encoding.UTF8.GetByteCount(text)}\n{text}\n";
            string Name(int commit) => commit < start ? Hashes[commit] : $":{commit + 1}";
            for (var number = start; number < start + count; number++)
            {
                // The first ones give each branch a commit.
                var branch = number < Branches.Length ? number : Random.Next(Branches.Length);
                int? first = number == 0 ? null : Tips[branch] ?? Random.Next(number);
                var second = number > 1 && Random.Next(4) == 0 ? Random.Next(number) : first;
                Tips[branch] = number;
                // Some seconds are equal, some clocks are wrong.
                var time = 1_700_000_000 + (number * 30) + Random.Next(-200, 201);
                var body = number % 3 == 0 ? $"\n\nBody of {number}\n  über two lines\n\n" : "";
                // One that takes a window more room than others.
                var subject = number == 10
                    ? string.Concat(Enumerable.Repeat("long ", 20_000)) + "end"
                    : $"Step {number}";
                stream.Append(CultureInfo.InvariantCulture, $"commit refs/heads/{Branches[branch]}\nmark :{number + 1}\n");
                stream.Append(CultureInfo.InvariantCulture, $"author {Pick(Authors)} {time - 5000} +0100\n");
                stream.Append(CultureInfo.InvariantCulture, $"committer {Pick(Authors)} {time} +0000\n");
                stream.Append(Data($"{subject} of topic-{branch}{body}"));
                if (first is { } parent)
                {
                    stream.Append(CultureInfo.InvariantCulture, $"from {Name(parent)}\n");
                }

                if (second is { } other && other != first)
                {
                    stream.Append(CultureInfo.InvariantCulture, $"merge {Name(other)}\n");
                }

                stream.Append('\n');
            }

            var marks = Path.Combine(Sandbox.Root, "marks");
            await Sandbox.GitAsync(
                ["fast-import", "--quiet", "--force", $"--export-marks={Fixtures.ShellPath(marks)}"], Folder,
                Encoding.UTF8.GetBytes(stream.ToString()));
            Hashes.AddRange((await File.ReadAllLinesAsync(marks, Token)).Select(line => line.Split(' '))
                .OrderBy(line => int.Parse(line[0][1..], CultureInfo.InvariantCulture)).Select(line => line[1]));
        }

        public T Pick<T>(IReadOnlyList<T> all) => all[Random.Next(all.Count)];

        public string TipOf(int branch) => Hashes[Tips[branch]!.Value];

        public async Task<List<Commit>> CommitsAsync(LogReader.LogQuery? query = null)
        {
            query ??= Query();
            var commits = new List<Commit>();
            await foreach (var page in LogReader.PagesAsync(
                               Sandbox.Runner, Folder, Env, alsoFrom: query.AlsoFrom, hidden: query.Hidden,
                               solo: query.Solo, order: query.Order == "date" ? LogReader.Order.Date : LogReader.Order.Branch,
                               ct: Token))
            {
                commits.AddRange(page);
            }

            return commits;
        }

        public Task<LogStore> ReadAsync(
            LogStore.Layout? layout = null, LogReader.LogQuery? query = null, GitRunner? runner = null) =>
            LogStore.ReadAsync(
                runner ?? Sandbox.Runner, Folder, Env, query ?? Query(), _ => Task.FromResult(layout ?? Plain), ct: Token);

        public Task<LogStore?> ReloadAsync(
            LogStore log, LogStore.Layout? layout = null, LogReader.Order order = LogReader.Order.Date) =>
            log.ReloadAsync(
                Sandbox.Runner, Folder, Env, Query(order), _ => Task.FromResult(layout ?? Plain), Token);

        /// <summary>What the graph shows besides the commits: every kind of row, two at the same commit, one at a commit
        /// that the log does not have.</summary>
        public LogStore.Layout Layout(
            GraphLayout.Coloring coloring = GraphLayout.Coloring.Branch, params string[] pinned) => new(
            coloring, pinned,
            [new GraphSyntheticRow(GraphSyntheticRowKind.Wip, "wip", TipOf(0))],
            [
                new GraphSyntheticRow(GraphSyntheticRowKind.WorktreeWip, "/wt", TipOf(1)),
                new GraphSyntheticRow(GraphSyntheticRowKind.Stash, "s1", Hashes[Random.Next(6)]),
                new GraphSyntheticRow(GraphSyntheticRowKind.Stash, "s2", Gone),
                new GraphSyntheticRow(GraphSyntheticRowKind.Stash, "s3", TipOf(1)),
            ]);

        /// <summary>A runner whose <c>git log</c> goes on with <paramref name="end"/> after its output, so that the first
        /// page always comes.</summary>
        public GitRunner SlowRunner(string end) =>
            ScriptRunner($"'{Sandbox.Runner.Executable}' \"$@\" || exit; [ \"$1\" = log ] || exit 0; {end}");

        public GitRunner ScriptRunner(string script)
        {
            var path = Path.Combine(Sandbox.Root, "bin", "script-git");
            Fixtures.WriteScript(script, path);
            return new GitRunner(path);
        }

        public void Dispose() => Sandbox.Dispose();
    }

    private static LogReader.LogQuery Query(
        LogReader.Order order = LogReader.Order.Date, IReadOnlyList<string>? hidden = null,
        IReadOnlyList<string>? solo = null, IReadOnlyList<string>? alsoFrom = null) =>
        LogReader.Query(hidden, solo, alsoFrom, order);

    // Versions

    [Theory]
    [InlineData(LogReader.Order.Date, GraphLayout.Coloring.Branch)]
    [InlineData(LogReader.Order.Date, GraphLayout.Coloring.Column)]
    [InlineData(LogReader.Order.Branch, GraphLayout.Coloring.Branch)]
    [InlineData(LogReader.Order.Branch, GraphLayout.Coloring.Column)]
    public async Task AReadEqualsTheArrays(LogReader.Order order, GraphLayout.Coloring coloring)
    {
        using var repo = await TestRepo.CreateAsync(300, seed: 7);
        foreach (var pinned in new string[][] { [], [repo.TipOf(2), repo.Hashes[40]] })
        {
            var layout = repo.Layout(coloring, pinned);
            var log = await repo.ReadAsync(layout, Query(order));
            Assert.Equal((3, 2), (log.Hung.Count, log.SyntheticRows.Count));
            var commits = await repo.CommitsAsync(Query(order));
            AssertEqual(Arrays(commits, layout, isWhole: true), log);
            var index = Of(log).CommitIndex;
            Assert.Equal(
                LogReader.Tips(commits, index).ToHashSet(StringComparer.Ordinal),
                log.Tips.ToHashSet(StringComparer.Ordinal));
        }

        var some = repo.Layout(coloring);
        foreach (var query in new[]
                 {
                     Query(order, hidden: ["refs/heads/side", "refs/heads/old"], alsoFrom: [repo.TipOf(1)]),
                     Query(order, solo: ["refs/heads/topic/a"]),
                 })
        {
            AssertEqual(Arrays(await repo.CommitsAsync(query), some, isWhole: true), await repo.ReadAsync(some, query));
        }
    }

    // The WIP row whose base is not in the log loses its line and its base, whether read or laid out again.
    [Fact]
    public async Task LaidOutAgain()
    {
        using var repo = await TestRepo.CreateAsync(150, seed: 3);
        var commits = await repo.CommitsAsync();
        var log = await repo.ReadAsync();
        var layout = repo.Layout(GraphLayout.Coloring.Column, repo.TipOf(3));
        var again = await log.LayOutAsync(layout, Token);
        AssertEqual(Arrays(commits, layout, isWhole: true), again);
        AssertEqual(Arrays(commits, Plain, isWhole: true), log);
        Assert.Same(log.Commits, again.Commits);
        Assert.True(Of(log).HasSameCommits(Of(again)));

        var missing = layout with { Top = [new GraphSyntheticRow(GraphSyntheticRowKind.Wip, "wip", Gone)] };
        var expected = Arrays(commits, missing, isWhole: true);
        Assert.Equal(new GraphSyntheticRow(GraphSyntheticRowKind.Wip, "wip", null), expected.SyntheticRows[0].Node.SyntheticRow);
        AssertEqual(expected, await repo.ReadAsync(missing));
        AssertEqual(expected, await log.LayOutAsync(missing, Token));
    }

    [Theory]
    [InlineData(LogReader.Order.Date)]
    [InlineData(LogReader.Order.Branch)]
    public async Task AReloadEqualsTheArrays(LogReader.Order order)
    {
        using var repo = await TestRepo.CreateAsync(200, seed: 11);
        var old = Arrays(await repo.CommitsAsync(Query(order)), Plain, isWhole: true);
        var log = await repo.ReadAsync(query: Query(order));
        await repo.AddAsync(90);
        var delta = await LogReader.NewCommitsAsync(
            repo.Sandbox.Runner, repo.Folder, repo.Env, LogReader.Tips(old.Commits, old.CommitIndex), [], [], order, Token);
        Assert.Equal(90, delta?.Count);
        var commits = order == LogReader.Order.Date
            ? LogReader.MergedByDate(delta!, old.Commits, old.CommitIndex)
            : [.. delta!, .. old.Commits];
        var layout = repo.Layout();
        var expected = Arrays(commits, layout, isWhole: true);

        var reloaded = await repo.ReloadAsync(log, layout, order);
        Assert.NotNull(reloaded);
        AssertEqual(expected, reloaded);
        AssertEqual(old, log);
        Assert.False(Of(log).HasSameCommits(Of(reloaded)));

        var same = await repo.ReloadAsync(reloaded, layout, order);
        Assert.NotNull(same);
        AssertEqual(expected, same);
        Assert.True(Of(reloaded).HasSameCommits(Of(same)));
        Assert.Same(reloaded.Commits, same.Commits);
        Assert.Same(reloaded.CommitIndex, same.CommitIndex);
    }

    // For another order or a deleted branch only a whole read will do.
    [Fact]
    public async Task ReloadIsNullWhenItCannotTell()
    {
        using var repo = await TestRepo.CreateAsync(60, seed: 5);
        var log = await repo.ReadAsync();
        Assert.Null(await repo.ReloadAsync(log, order: LogReader.Order.Branch));
        var tree = await repo.Sandbox.GitAsync(["rev-parse", repo.Hashes[0] + "^{tree}"], repo.Folder);
        var tip = await repo.Sandbox.GitAsync(
            ["-c", "user.name=A", "-c", "user.email=a@histq.invalid", "commit-tree", "-m", "alone", "-p", repo.Hashes[0],
                tree], repo.Folder);
        await repo.Sandbox.GitAsync(["update-ref", "refs/heads/alone", tip], repo.Folder);
        var more = await repo.ReloadAsync(log);
        Assert.Equal(log.Count + 1, more?.Count);
        await repo.Sandbox.GitAsync(["update-ref", "-d", "refs/heads/alone"], repo.Folder);
        Assert.Null(await repo.ReloadAsync(more!));
    }

    [Fact]
    public async Task ALongLogComesAsAFirstPageAndThenWhole()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoScripts);
        using var repo = await TestRepo.CreateAsync(1300, seed: 21);
        var layout = repo.Layout();
        var go = Path.Combine(repo.Sandbox.Root, "go");
        // At least 60 s, then git fails.
        var slow = repo.SlowRunner(
            $"n=0; until [ -e '{go}' ]; do [ $((n += 1)) -le 6000 ] || exit 1; sleep 0.01; done");
        LogStore? page = null;
        var log = await LogStore.ReadAsync(
            slow, repo.Folder, repo.Env, Query(), _ => Task.FromResult(layout),
            async first =>
            {
                await File.WriteAllTextAsync(go, "", Token);
                // Longer than git takes from here: the read waits for it.
                await Task.Delay(500, Token);
                page = first;
            }, Token);
        Assert.NotNull(page);
        Assert.False(page.IsComplete);
        Assert.InRange(page.Count, 500, 1299);
        var commits = await repo.CommitsAsync();
        AssertEqual(Arrays(commits, layout, isWhole: true), log);
        AssertEqual(Arrays(commits[..page.Count], layout, isWhole: false, isComplete: false), page);
        Assert.Empty(page.Tips);
        Assert.Null(await repo.ReloadAsync(page));

        // The loader gives both too.
        File.Delete(go);
        var pages = new List<RepoSnapshot>();
        var marks = new List<string>();
        var loaded = await new RepoLoader(slow, repo.Folder, repo.Sandbox.Base, mark: marks.Add).LoadAsync(
            1, LogFilter.None, [], LogReader.Order.Date, GraphLayout.Coloring.Branch,
            first =>
            {
                File.WriteAllText(go, "");
                pages.Add(first);
                return Task.CompletedTask;
            }, Token);
        Assert.False(Assert.Single(pages).IsComplete);
        Assert.InRange(pages[0].Commits.Count, 500, 1299);
        Assert.Equal((true, 1300), (loaded.IsComplete, loaded.Commits.Count));
        Assert.Equal(["loaderEnv", "stashes", "logSpawn", "status", "firstPageParsed", "firstPagePosted"], marks);
    }

    // The layout, errors and cancels

    [Fact]
    public async Task WhatTheLayoutThrowsTheReadThrows()
    {
        using var repo = await TestRepo.CreateAsync(20, seed: 1);
        var log = await repo.ReadAsync();
        var runner = repo.Sandbox.Runner;
        foreach (var error in new Exception[]
                 {
                     new InvalidOperationException("no status"),
                     // One of git's stays one of git's, and a cancel that nobody asked for is no success.
                     await Assert.ThrowsAsync<GitError>(() => runner.RunAsync(["no-such-command"], repo.Folder, repo.Env, ct: Token)),
                     new OperationCanceledException("not asked for"),
                 })
        {
            Assert.Same(error, await Record.ExceptionAsync(() => LogStore.ReadAsync(
                runner, repo.Folder, repo.Env, Query(), _ => Task.FromException<LogStore.Layout>(error), ct: Token)));
            // Thrown before there is a task, or later.
            Assert.Same(error, await Record.ExceptionAsync(() => log.ReloadAsync(
                runner, repo.Folder, repo.Env, Query(), _ => throw error, Token)));
            Assert.Same(error, await Record.ExceptionAsync(() => log.ReloadAsync(
                runner, repo.Folder, repo.Env, Query(),
                async _ =>
                {
                    await Task.Delay(20, Token);
                    throw error;
                }, Token)));
        }
    }

    [Fact]
    public async Task AGitThatFailsIsAGitError()
    {
        using var repo = await TestRepo.CreateAsync(3, seed: 1);
        var missing = new GitRunner(Path.Combine(repo.Sandbox.Root, "bin", "no-git"));
        Assert.Equal(
            GitErrorKind.LaunchFailed, (await Assert.ThrowsAsync<GitError>(() => repo.ReadAsync(runner: missing))).Kind);
        var elsewhere = Path.Combine(repo.Sandbox.Root, "bin");
        var error = await Assert.ThrowsAsync<GitError>(() => LogStore.ReadAsync(
            repo.Sandbox.Runner, elsewhere, repo.Env, Query(), _ => Task.FromResult(Plain), ct: Token));
        Assert.Equal(128, error.ExitCode);
    }

    // Too many lanes: the error of the layout as arrays, whoever meets it.
    [Fact]
    public async Task TooManyLanesIsTheErrorOfTheGraph()
    {
        using var repo = await TestRepo.CreateAsync(20, seed: 1);
        var log = await repo.ReadAsync();
        var rows = Enumerable.Range(0, GraphLayout.MaxLanes + 1)
            .Select(n => new GraphSyntheticRow(GraphSyntheticRowKind.Wip, $"{n}", $"{n:x40}")).ToList();
        var expected = Assert.Throws<GraphTooWideException>(() => new GraphLayout().Append(rows));
        var wide = Plain with
        {
            Pinned = Enumerable.Range(0, GraphLayout.MaxLanes + 1).Select(n => $"{n:x40}").ToList(), Top = rows,
        };
        Assert.True(expected.Lanes > GraphLayout.MaxLanes);
        await Assert.ThrowsAsync<GraphTooWideException>(() => repo.ReadAsync(wide));
        await Assert.ThrowsAsync<GraphTooWideException>(() => repo.ReloadAsync(log, wide));
    }

    // A cancel ends a read and a reload whose layout waits, and cancels what the layout waits for.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACancelEndsTheLayout(bool isReload)
    {
        using var repo = await TestRepo.CreateAsync(20, seed: 1);
        var log = await repo.ReadAsync();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<LogStore.Layout> WaitAsync(CancellationToken stop)
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            ended.SetResult(stop.IsCancellationRequested);
            return Plain;
        }

        Task run = isReload
            ? (Task)log.ReloadAsync(repo.Sandbox.Runner, repo.Folder, repo.Env, Query(), WaitAsync, cancel.Token)
            : LogStore.ReadAsync(repo.Sandbox.Runner, repo.Folder, repo.Env, Query(), WaitAsync, ct: cancel.Token);
        await started.Task.WaitAsync(Limit, Token);
        await cancel.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Limit, Token));
        Assert.Equal(cancel.Token, error.CancellationToken);
        Assert.True(await ended.Task.WaitAsync(Limit, Token));
    }

    // Git fails while the layout is still made: the error is git's, once the layout is there.
    [Fact]
    public async Task AFailedReadWaitsForTheLayout()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoScripts);
        using var repo = await TestRepo.CreateAsync(3, seed: 1);
        var hasFailed = Path.Combine(repo.Sandbox.Root, "has-failed");
        var failing = repo.ScriptRunner($"echo 'fatal: broken' >&2; touch '{hasFailed}'; exit 128");
        var isMade = false;
        var error = await Assert.ThrowsAsync<GitError>(() => LogStore.ReadAsync(
            failing, repo.Folder, repo.Env, Query(),
            async _ =>
            {
                isMade = await Poll(() => File.Exists(hasFailed));
                return Plain;
            }, ct: Token));
        Assert.Equal((128, true), (error.ExitCode, isMade));
    }

    [Fact]
    public async Task ACancelStopsGitAfterTheFirstPage()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), NoScripts);
        using var repo = await TestRepo.CreateAsync(700, seed: 1);
        var pidFile = Path.Combine(repo.Sandbox.Root, "pid");
        var runner = repo.SlowRunner($"echo $$ > '{pidFile}.new'; mv '{pidFile}.new' '{pidFile}'; exec sleep 300");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var page = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = LogStore.ReadAsync(
            runner, repo.Folder, repo.Env, Query(), _ => Task.FromResult(Plain),
            first =>
            {
                page.SetResult(first.Count);
                return Task.CompletedTask;
            }, cancel.Token);
        Assert.InRange(await page.Task.WaitAsync(Limit, Token), 500, 700);
        Assert.True(await Poll(() => File.Exists(pidFile)));
        using var git = System.Diagnostics.Process.GetProcessById(
            int.Parse(await File.ReadAllTextAsync(pidFile, Token), CultureInfo.InvariantCulture));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Limit, Token));
        await git.WaitForExitAsync(Token).WaitAsync(Limit, Token);
    }

    // The core's other questions come through beside the layout, and its reports beside the versions.
    [Fact]
    public async Task ProcessesAreSeen()
    {
        using var repo = await TestRepo.CreateAsync(20, seed: 1, name: "log-store-processes");
        var (runner, count) = repo.Sandbox.CountingRunner();
        var seen = new List<string>();
        using (Fixtures.ObserveProcesses("log-store-processes", (verb, exitCode, _) =>
               {
                   lock (seen)
                   {
                       seen.Add($"{verb} {exitCode}");
                   }
               }))
        {
            var log = await repo.ReadAsync(runner: runner);
            Assert.True(count() > 0);
            Assert.Contains("log 0", seen);
            var before = (Started: count(), Seen: seen.Count);
            Assert.NotNull(await log.ReloadAsync(
                runner, repo.Folder, repo.Env, Query(), _ => Task.FromResult(Plain), Token));
            Assert.True(count() > before.Started && seen.Count > before.Seen);
        }
    }

    // Windows and lists

    [Fact]
    public async Task WindowsAtTheirBordersAndForManyReaders()
    {
        using var repo = await TestRepo.CreateAsync(1500, seed: 2);
        var arrays = Arrays(await repo.CommitsAsync(), Plain, isWhole: true);
        var log = await repo.ReadAsync();
        for (var border = 0; border < 1500; border += 64)
        {
            foreach (var at in new[] { border - 1, border, border + 1 }.Where(at => at is >= 0 and < 1500))
            {
                Assert.Equal(arrays.Commits[at], log.Commits[at]);
                Assert.Equal(arrays.Rows[at], log.Rows[at]);
            }
        }

        Assert.Equal(arrays.Commits[1499], log.Commits[1499]);
        foreach (var at in new[] { -1, 1500, int.MinValue, int.MaxValue })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => log.Commits[at]);
            Assert.Throws<ArgumentOutOfRangeException>(() => log.Rows[at]);
            Assert.Throws<ArgumentOutOfRangeException>(() => log.HashesAt([0, at]));
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(seed => Task.Run(
            () =>
            {
                var random = new Random(seed);
                for (var i = 0; i < 2000; i++)
                {
                    var at = random.Next(1500);
                    Assert.Equal(arrays.Commits[at], log.Commits[at]);
                    Assert.Equal(arrays.Rows[at], log.Rows[at]);
                }
            }, Token)));
    }

    // What is shown stays in the windows: a loop over all does not push it out, nor do other places before there are 16.
    [Fact]
    public void WindowsUsedLastStay()
    {
        var reads = new List<(int First, int Count)>();
        var list = new WindowList<int>(10_000, (first, count) =>
        {
            reads.Add((first, count));
            return Enumerable.Range(first, Math.Min(count, 10_000 - first)).ToArray();
        });
        Assert.Equal((100, 64), (list[100], list[64]));
        Assert.Equal([(64, 64)], reads);
        Assert.Equal(Enumerable.Range(0, 10_000), list);
        reads.Clear();
        for (var window = 2; window < 17; window++)
        {
            Assert.Equal(window * 64, list[window * 64]);
            Assert.Equal(100, list[100]);
        }

        Assert.Equal(15, reads.Count);
        // One too many: the one used longest ago goes, which is not the one just read.
        Assert.Equal(9_999, list[9_999]);
        reads.Clear();
        Assert.Equal((100, 3 * 64), (list[100], list[3 * 64]));
        Assert.Empty(reads);
        Assert.Equal(2 * 64, list[2 * 64]);
        Assert.Equal([(128, 64)], reads);
    }

    [Fact]
    public async Task ListsOfAnySize()
    {
        using var repo = await TestRepo.CreateAsync(400, seed: 9);
        var commits = await repo.CommitsAsync();
        var store = await repo.ReadAsync();
        var all = commits.Select(commit => commit.Hash).ToArray();
        foreach (var log in new[] { Of(store), Arrays(commits, Plain, isWhole: true) })
        {
            Assert.Equal([all[399], all[0], all[0], all[17]], log.HashesAt([399, 0, 0, 17]));
            Assert.Equal(all, log.HashesAt([.. Enumerable.Range(0, 400)]));
            Assert.Empty(log.HashesAt([]));
            Assert.Empty(log.IndicesOf([]));

            string[] others =
            [
                "", "main", Gone, all[3].ToUpperInvariant(), new string('a', 64), all[3][1..], all[3][1..] + "g",
                new string('é', 20), new string('é', 40),
            ];
            var none = others.Select(_ => -1);
            Assert.Equal([.. none, 7, .. none], log.IndicesOf([.. others, all[7], .. others]));
            Assert.Equal(Enumerable.Range(0, 400).Reverse(), log.IndicesOf(all.Reverse().ToArray()));
            Assert.All(others, hash =>
            {
                Assert.False(log.CommitIndex.ContainsKey(hash));
                Assert.Throws<KeyNotFoundException>(() => log.CommitIndex[hash]);
            });
        }

        int[] some = [0, 1, 63, 64, 200, 263, 264, 399];
        Assert.Equal(some.Select(at => commits[at]), store.CommitsAt(some, Token));
        Assert.Empty(store.CommitsAt([], Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARepositoryWithoutCommits(bool isBare)
    {
        using var repo = await TestRepo.CreateAsync(0, seed: 0, isBare);
        var layout = Plain with
        {
            Top = [new GraphSyntheticRow(GraphSyntheticRowKind.Wip, "wip", null)],
            Hung = [new GraphSyntheticRow(GraphSyntheticRowKind.WorktreeWip, "/wt", Gone)],
        };
        var unborn = await repo.ReadAsync(layout);
        AssertEqual(Arrays([], layout, isWhole: true), unborn);
        Assert.Equal(2, unborn.SyntheticRows.Count);
        AssertEqual(Arrays([], layout, isWhole: true), await unborn.LayOutAsync(layout, Token));

        var refs = new Refs(new Head.Unborn("main"), [], [], []);
        foreach (var log in new[] { Of(unborn), new RepoSnapshot() })
        {
            Assert.Empty(log.Tips);
            Assert.False(log.CommitIndex.ContainsKey(Gone));
            Assert.Equal(0, HeadReach.Of(log, Gone, Token).Count);
            Assert.Empty(WorktreeReach.Masks(log, [Gone], Token));
            Assert.Empty(BranchAttribution.Claims(log, refs, Token).Claims);
            Assert.Empty(LaneLine.Commits(0, log));
            Assert.Equal([FirstParentLine.Place.Off], FirstParentLine.Places([0], Gone, log));
            using var index = await CommitSearch.Index.CreateAsync(log, [], Token);
            Assert.Equal(0, index.Count);
            Assert.Empty(await log.AuthorsAsync(Token));
            Assert.Empty(await log.RowsByAsync([], Token));
            var selection = await CatchUp.SelectAsync(
                log, CatchUp.Candidates.First(10), [new CatchUp.BranchTip("main", "refs/heads/main", Gone, true)],
                new HashSet<string>(), [], null, null, (email, _) => email, ct: Token);
            Assert.Equal((0, 0, 0), (selection.Total, selection.Branches.Count, selection.Authors.Count));
        }

        // The loader never shows a first page of it, and reads it whole after the first commit.
        var loader = new RepoLoader(repo.Sandbox.Runner, repo.Folder, repo.Sandbox.Base);
        Task<RepoSnapshot> LoadAsync(Func<RepoSnapshot, Task>? firstPage) => loader.LoadAsync(
            1, LogFilter.None, [], LogReader.Order.Date, GraphLayout.Coloring.Branch, firstPage, Token);
        var empty = await LoadAsync(_ => throw new InvalidOperationException("a first page"));
        Assert.Equal((true, 0), (empty.IsComplete, empty.Commits.Count));
        await repo.AddAsync(9);
        var reloaded = await loader.ReloadAsync(
            empty, 2, LogFilter.None, [], LogReader.Order.Date, GraphLayout.Coloring.Branch, Token);
        Assert.Equal(await repo.CommitsAsync(), reloaded.Commits);
    }

    // Questions about the whole log

    [Fact]
    public async Task ReachMasksClaimsAndLinesEqualTheArrays()
    {
        using var repo = await TestRepo.CreateAsync(500, seed: 13);
        var arrays = Arrays(await repo.CommitsAsync(), Plain, isWhole: true);
        var log = Of(await repo.ReadAsync());
        var commits = arrays.Commits;

        foreach (var head in new[] { commits[0].Hash, commits[77].Hash, commits[499].Hash, Gone, "no hash", null })
        {
            var (reach, old) = (HeadReach.Of(log, head, Token), HeadReach.Of(arrays, head, Token));
            Assert.Equal(old.Count, reach.Count);
            Assert.Equal(old.Runs(0, 500), reach.Runs(0, 500));
        }

        string?[] tips = [commits[3].Hash, null, Gone, "no hash", .. Enumerable.Range(0, 70).Select(n => commits[n * 7].Hash)];
        Assert.Equal(WorktreeReach.Masks(arrays, tips, Token), WorktreeReach.Masks(log, tips, Token));

        var refs = await RefReader.ReadAsync(repo.Sandbox.Runner, repo.Folder, repo.Env, Token);
        Assert.Equal(6, refs.LocalBranches.Count);
        var (names, claims) = BranchAttribution.Claims(log, refs, Token);
        var (oldNames, oldClaims) = BranchAttribution.Claims(arrays, refs, Token);
        Assert.Equal(oldNames, names);
        Assert.Equal(oldClaims, claims);
        Assert.True(claims.Distinct().Count() > 3);

        Assert.Empty(LaneLine.Commits(-1, log));
        Assert.Empty(LaneLine.Commits(500, log));
        for (var at = 0; at < 500; at += 7)
        {
            Assert.Equal(LaneLine.Commits(at, arrays).Order(), LaneLine.Commits(at, log).Order());
        }

        foreach (var head in new[] { commits[0].Hash, commits[30].Hash, Gone, "no hash" })
        {
            foreach (var toMerge in new[] { true, false })
            {
                Assert.All(
                    FirstParentLine.Places([-1, 500, int.MaxValue], head, log, toMerge),
                    place => Assert.Equal(FirstParentLine.Place.Off, place));
                // In steps, as one menu asks after the other.
                foreach (var last in new[] { 40, 499 })
                {
                    var rows = Enumerable.Range(0, last + 1).ToList();
                    Assert.Equal(
                        FirstParentLine.Places(rows, head, arrays, toMerge), FirstParentLine.Places(rows, head, log, toMerge));
                }
            }
        }
    }

    [Fact]
    public async Task ACancelledQuestionHasNoAnswer()
    {
        using var repo = await TestRepo.CreateAsync(70, seed: 4);
        var store = await repo.ReadAsync();
        var refs = await RefReader.ReadAsync(repo.Sandbox.Runner, repo.Folder, repo.Env, Token);
        var cancelled = new CancellationToken(canceled: true);
        foreach (var log in new[] { Of(store), Arrays(await repo.CommitsAsync(), Plain, isWhole: true) })
        {
            var head = log.Commits[0].Hash;
            var reach = HeadReach.Of(log, head, cancelled);
            Assert.Equal(70, reach.Count);
            Assert.Empty(reach.Runs(0, 70));
            Assert.Equal(new ulong[70], WorktreeReach.Masks(log, [head], cancelled));
            Assert.Equal(Enumerable.Repeat(-1, 70), BranchAttribution.Claims(log, refs, cancelled).Claims);
            using var index = await CommitSearch.Index.CreateAsync(log, [], cancelled);
            Assert.Equal(0, index.Count);
            Assert.Empty(CommitSearch.Matches(index, "step", Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => log.AuthorsAsync(cancelled));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => log.RowsByAsync([], cancelled));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CatchUp.SelectAsync(
                log, CatchUp.Candidates.First(9), [], new HashSet<string>(), [], null, null, (email, _) => email,
                ct: cancelled));
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.LayOutAsync(Plain, cancelled));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LogStore.ReadAsync(
            repo.Sandbox.Runner, repo.Folder, repo.Env, Query(), _ => Task.FromResult(Plain), ct: cancelled));

        // At any moment of one that runs: the answer or the cancel, never anything else.
        var authors = await store.AuthorsAsync(null, Token);
        for (var round = 0; round < 100; round++)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var (question, layout) = (store.AuthorsAsync(null, cancel.Token), store.LayOutAsync(Plain, cancel.Token));
            Thread.SpinWait(round * 200);
            await cancel.CancelAsync();
            try
            {
                Assert.Equal(authors, await question);
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                Assert.Equal(70, (await layout).Rows.Count);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    [Fact]
    public async Task TheSearchFindsTheSame()
    {
        using var repo = await TestRepo.CreateAsync(500, seed: 17);
        var commits = await repo.CommitsAsync();
        var log = Of(await repo.ReadAsync());
        Commit[] stashes =
        [
            .. new[] { "WIP on main: Step 7", "On side: über" }.Select((message, at) => new Commit(
                new string((char)('0' + at), 40), [], "", "", DateTimeOffset.MinValue, DateTimeOffset.MinValue, message, "")),
        ];
        using var old = await CommitSearch.Index.CreateAsync(Arrays(commits, Plain, isWhole: true), stashes, Token);
        using var index = await CommitSearch.Index.CreateAsync(log, stashes, Token);
        Assert.Equal((502, 502), (old.Count, index.Count));
        foreach (var query in new[] { "step 7", "uber", "topic 3", "WIP", "0000", commits[9].Hash[..6], "nothing", "" })
        {
            Assert.Equal(CommitSearch.Matches(old, query, Token), CommitSearch.Matches(index, query, Token));
        }

        Assert.Equal([500], CommitSearch.Matches(index, "wip", Token));
        using var alone = await CommitSearch.Index.CreateAsync(log, [], Token);
        Assert.Equal(500, alone.Count);
    }

    // The authors come in the order of their first commit, then the rows of some of them.
    [Fact]
    public async Task AuthorsAndTheirRows()
    {
        using var repo = await TestRepo.CreateAsync(300, seed: 19);
        var arrays = Arrays(await repo.CommitsAsync(), Plain, isWhole: true);
        var log = Of(await repo.ReadAsync());
        var authors = await log.AuthorsAsync(Token);
        Assert.Equal(6, authors.Count);
        Assert.Equal(300, authors.Sum(author => author.Count));
        Assert.Equal(await arrays.AuthorsAsync(Token), authors);
        foreach (var some in new[] { authors.Skip(1).Take(2).ToList(), [], authors })
        {
            var rows = await log.RowsByAsync(some, Token);
            Assert.Equal(await arrays.RowsByAsync(some, Token), rows);
            Assert.Equal(some.Sum(author => author.Count), rows.Count(isBy => isBy));
        }
    }

    // Whatever the filters.
    [Theory]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(102)]
    [InlineData(103)]
    public async Task ACatchUpSelectsTheSame(int seed)
    {
        using var repo = await TestRepo.CreateAsync(260, seed);
        var random = repo.Random;
        var arrays = Arrays(await repo.CommitsAsync(), Plain, isWhole: true);
        var log = Of(await repo.ReadAsync());
        var allTips = TestRepo.Branches
            .Select((name, at) => new CatchUp.BranchTip(name, $"refs/heads/{name}", repo.TipOf(at), IsHead: at == 0))
            // More than one word of them.
            .Concat(Enumerable.Range(0, 80).Select(n => new CatchUp.BranchTip(
                $"origin/{n}", $"refs/remotes/origin/{n}", n == 40 ? "no hash" : repo.Pick(repo.Hashes)))).ToList();
        List<string> Some(IEnumerable<string> all, int share) => all.Where(_ => random.Next(100) < share).ToList();
        for (var round = 0; round < 40; round++)
        {
            // Without refs there is none, and no tip here is in the log.
            var tips = round switch { 36 => [], 37 => [allTips[46]], _ => allTips };
            var names = tips.Select(tip => tip.RefName).ToList();
            var hidden = Some(names, round % 3 == 0 ? 0 : 20).ToHashSet();
            var solo = round % 5 == 0 ? Some(names, 10) : [];
            var branches = round % 4 == 0 ? null : Some(names, new[] { 100, 60, 5 }[round % 3]).ToHashSet();
            var authors = round % 2 == 0
                ? null
                : Some(["ann", "bob", "eve", "jörg müller", "nobody"], 50).ToHashSet();
            var cap = new[] { 400, 5, 0 }[round % 3];
            var count = random.Next(301);
            var candidates = round % 4 < 2
                ? CatchUp.Candidates.First(count)
                : CatchUp.Candidates.At(Enumerable.Range(0, count).Select(_ => random.Next(-5, 270)).ToArray());
            Assert.Equal(count, candidates.Count);
            Task<CatchUp.Selection> SelectAsync(RepoSnapshot from) => CatchUp.SelectAsync(
                from, candidates, tips, hidden, solo, branches, authors,
                (email, name) => name.Length == 0 ? email : name.ToLowerInvariant(), cap, Token);
            var (selection, old) = (await SelectAsync(log), await SelectAsync(arrays));
            Assert.Equal(old.Branches, selection.Branches);
            Assert.Equal(old.Authors, selection.Authors);
            Assert.Equal(old.Commits, selection.Commits);
            Assert.Equal(old.Legend, selection.Legend);
            Assert.Equal(old.Total, selection.Total);
        }
    }

    // Who frees what

    private static ulong IdOf(LogStore log)
    {
        var id = 0UL;
        log.Ask(
            handle =>
            {
                id = handle;
                return CoreMessage.Request("log.tips", new { handle });
            },
            _ => true);
        return id;
    }

    private static bool IsGone(ulong version)
    {
        try
        {
            return NativeCore.Call(CoreMessage.Request("log.tips", new { handle = version }), _ => false);
        }
        catch (CoreException error) when (error.Kind == "no_handle")
        {
            return true;
        }
    }

    /// <summary>Waits up to 20 s.</summary>
    private static async Task<bool> Poll(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
        {
            await Task.Delay(20, Token);
        }

        return condition();
    }

    private static Task<bool> AreCollectedAsync(IReadOnlyList<ulong> versions) => Poll(() =>
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        return versions.All(IsGone);
    });

    // A version whose op was cancelled, or failed on this side, is given back at once.
    [Fact]
    public async Task AVersionThatComesTooLateIsGivenBack()
    {
        using var repo = await TestRepo.CreateAsync(20, seed: 1);
        var log = await repo.ReadAsync();
        CoreHandle? late = null;
        CoreHandle Take(CoreMessage reply) =>
            late = new CoreHandle(reply.Decode<Dictionary<string, Dictionary<string, object>>>()["version"]["handle"]
                .ToString() is { } id ? ulong.Parse(id, CultureInfo.InvariantCulture) : 0);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => log.AskAsync(
            id => CoreMessage.Request("log.lay_out", new { handle = id, layout = new { coloring = "branch" } }),
            reply =>
            {
                cancel.Cancel();
                return Take(reply);
            },
            cancel.Token));
        Assert.True(late is { IsClosed: true, IsInvalid: false });
        Assert.True(IsGone(late.Id));
    }

    // The elements a consumer leaves in a stream are freed by the collector, and so is every version nobody uses.
    [Fact]
    public async Task TheCollectorFreesWhatIsLost()
    {
        using var repo = await TestRepo.CreateAsync(50, seed: 6);
        Assert.True(await AreCollectedAsync([await LoseAStreamAsync(repo)]));

        var versions = await UseVersionsAsync(repo);
        Assert.Equal(5, versions.Distinct().Count());
        Assert.True(await AreCollectedAsync(versions));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<ulong> LoseAStreamAsync(TestRepo repo)
    {
        var id = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = CoreMessage.Request(
            "log.read",
            new { git = repo.Sandbox.Runner.LogRequest(repo.Folder, repo.Env, isObserved: false), query = Query() });
        await foreach (var _ in NativeCore.StreamAsync<CoreHandle>(
                           request, (item, writer) =>
                           {
                               var handle = item.Decode<Dictionary<string, Dictionary<string, object>>>()["version"]["handle"];
                               var owner = new CoreHandle(ulong.Parse(handle.ToString()!, CultureInfo.InvariantCulture));
                               writer.TryWrite(owner);
                               writer.TryWrite(owner);
                               id.TrySetResult(owner.Id);
                           }, Token,
                           logLayout: _ => Task.FromResult(CoreMessage.Of(new { coloring = "branch" }))))
        {
            break;
        }

        return await id.Task;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<List<ulong>> UseVersionsAsync(TestRepo repo)
    {
        var log = await repo.ReadAsync();
        var versions = new List<ulong> { IdOf(log) };
        for (var round = 0; round < 4; round++)
        {
            if (round == 2)
            {
                await repo.AddAsync(5);
            }

            log = (await repo.ReloadAsync(log, repo.Layout()))!;
            versions.Add(IdOf(log));
            // Something that keeps the version alive in the core.
            _ = FirstParentLine.Places([3], log.Commits[0].Hash, Of(log));
        }

        return versions;
    }

    // The commits of an old version live on in the next one with the same ones, but its graph need not.
    [Fact]
    public async Task TheSameCommitsKeepNoOldVersion()
    {
        using var repo = await TestRepo.CreateAsync(50, seed: 6);
        var (commits, first, latest) = await LayOutTwiceAsync(repo);
        Assert.True(await AreCollectedAsync([first]));
        Assert.Equal(50, commits.Count);
        Assert.Equal(await repo.CommitsAsync(), commits);
        Assert.False(IsGone(IdOf(latest)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(IReadOnlyList<Commit>, ulong First, LogStore Latest)> LayOutTwiceAsync(TestRepo repo)
    {
        var log = await repo.ReadAsync();
        return (log.Commits, IdOf(log), await log.LayOutAsync(repo.Layout(), Token));
    }

    // Old snapshots are read while newer ones come and go, and the collector runs all the time.
    [Fact]
    public async Task AnOldSnapshotStaysReadable()
    {
        using var repo = await TestRepo.CreateAsync(600, seed: 8);
        var arrays = Arrays(await repo.CommitsAsync(), Plain, isWhole: true);
        var log = await repo.ReadAsync();
        var old = Of(log);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var collector = Task.Run(
            () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
            }, Token);
        var readers = Enumerable.Range(0, 3).Select(seed => Task.Run(
            async () =>
            {
                var random = new Random(seed);
                do
                {
                    var at = random.Next(600);
                    Assert.Equal(arrays.Commits[at], old.Commits[at]);
                    Assert.Equal(arrays.Rows[at], old.Rows[at]);
                    Assert.Equal(at, old.CommitIndex[arrays.Commits[at].Hash]);
                    Assert.Equal(600, (await old.AuthorsAsync(Token)).Sum(author => author.Count));
                    using var index = await CommitSearch.Index.CreateAsync(old, [], Token);
                    Assert.Equal(600, index.Count);
                }
                while (!stop.IsCancellationRequested);
            }, Token)).ToList();
        for (var round = 0; round < 12; round++)
        {
            if (round % 4 == 3)
            {
                await repo.AddAsync(3);
            }

            log = (await repo.ReloadAsync(log, repo.Layout()))!;
        }

        await stop.CancelAsync();
        await Task.WhenAll([collector, .. readers]).WaitAsync(Limit, Token);
        AssertEqual(arrays, old.Store!);
        Assert.Equal(609, log.Count);
    }

    // A search index can be disposed while it is searched: those searches end well, later ones throw.
    [Fact]
    public async Task ADisposedIndexThrows()
    {
        using var repo = await TestRepo.CreateAsync(300, seed: 8);
        var log = Of(await repo.ReadAsync());
        for (var round = 0; round < 20; round++)
        {
            var index = await CommitSearch.Index.CreateAsync(log, [], Token);
            var expected = CommitSearch.Matches(index, "step", Token);
            // One message is another one.
            Assert.Equal(299, expected.Length);
            using var started = new CountdownEvent(3);
            var searches = Enumerable.Range(0, 3).Select(_ => Task.Run(
                () =>
                {
                    Assert.Equal(expected, CommitSearch.Matches(index, "step", Token));
                    started.Signal();
                    Exception? error = null;
                    while (error is null)
                    {
                        error = Record.Exception(
                            () => Assert.Equal(expected, CommitSearch.Matches(index, "step", Token)));
                    }

                    Assert.IsType<ObjectDisposedException>(error);
                }, Token)).ToList();
            started.Wait(Limit, Token);
            index.Dispose();
            index.Dispose();
            await Task.WhenAll(searches).WaitAsync(Limit, Token);
        }

        // The log does not need the index, nor the index the log.
        Assert.Equal(300, log.Commits.Count(commit => commit.Subject.Length > 0));
        using var array = new CommitSearch.Index(log.Commits, Token);
        array.Dispose();
        Assert.Throws<ObjectDisposedException>(() => CommitSearch.Matches(array, "step", Token));
    }
}
