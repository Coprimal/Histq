// Key feature test for the local pull request diff (GitOperations.PullRequestFilesAsync, for hosts with no diff API):
// the branches are fetched without touching a ref or FETCH_HEAD (a stale tracking ref stays stale), and the files and
// patches are those of `git diff <target>...<source>`, read by HostedPullRequestFile.FromDiff. A pull request from a
// fork gets the fork message without a fetch; a commit the fetch did not bring says the pull request changed; a commit
// that is not hex is refused. Local folder remotes only, so every case runs with Git for Windows too.
// Ported from PullRequestDiffTests.swift at 888c259 (90, 119, 132).
namespace Histq.Core.Tests;

public sealed class PullRequestDiffTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A bare <c>origin.git</c> with <c>main</c> and <c>feature</c>, <c>seed</c> (which pushes to it) and
    /// <c>clone</c>, cloned and fetched before <c>seed</c> pushed one more commit to <c>feature</c>: the clone's
    /// <c>origin/feature</c> is stale and <see cref="Source"/> (the new head) is not in the clone. <c>main</c> moved on
    /// after <c>feature</c> forked, so <c>target..source</c> is not <c>target...source</c>.</summary>
    private sealed class Fixture : IDisposable
    {
        private Fixture(Sandbox sandbox, string seed, string clone, string source, string target)
        {
            Sandbox = sandbox;
            Seed = seed;
            Clone = clone;
            Source = source;
            Target = target;
            // Without the guard, which refuses the folder that is the remote here.
            Ops = new GitOperations(
                sandbox.Unguarded, clone, profile: null, sandbox.Base, networkTimeout: TimeSpan.FromSeconds(30));
        }

        public Sandbox Sandbox { get; }

        public string Seed { get; }

        public string Clone { get; }

        public string Source { get; }

        public string Target { get; }

        public GitOperations Ops { get; }

        public byte[]? FetchHead
        {
            get
            {
                var path = Path.Combine(Clone, ".git", "FETCH_HEAD");
                return File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
        }

        public static async Task<Fixture> CreateAsync()
        {
            var sandbox = await Sandbox.CreateAsync();
            try
            {
                var origin = Fixtures.ShellPath(Path.Combine(sandbox.Root, "origin.git"));
                await sandbox.GitAsync(["init", "-q", "--bare", "-b", "main", origin], sandbox.Root);
                var seed = await sandbox.MakeRepoAsync("seed");
                await Write(seed, "moved.txt", string.Concat(Enumerable.Range(1, 20).Select(n => $"line {n}\n")));
                await sandbox.GitAsync(["add", "moved.txt"], seed);
                await sandbox.GitAsync(["commit", "-q", "-m", "moved"], seed);
                await sandbox.GitAsync(["remote", "add", "origin", origin], seed);
                await sandbox.GitAsync(["push", "-q", "origin", "main"], seed);

                await sandbox.GitAsync(["checkout", "-q", "-b", "feature"], seed);
                await Write(seed, "tracked.txt", "hello\nfeature\n");
                await Write(seed, "added.txt", "added\n");
                await sandbox.GitAsync(["add", "tracked.txt", "added.txt"], seed);
                await sandbox.GitAsync(["mv", "moved.txt", "renamed.txt"], seed);
                await sandbox.GitAsync(["commit", "-q", "-m", "feature"], seed);
                await sandbox.GitAsync(["push", "-q", "origin", "feature"], seed);

                await sandbox.GitAsync(["checkout", "-q", "main"], seed);
                await Write(seed, "main-only.txt", "main only\n");
                await sandbox.GitAsync(["add", "main-only.txt"], seed);
                await sandbox.GitAsync(["commit", "-q", "-m", "main moves on"], seed);
                await sandbox.GitAsync(["push", "-q", "origin", "main"], seed);

                var clone = Path.Combine(sandbox.Root, "clone");
                await sandbox.GitAsync(["clone", "-q", origin, Fixtures.ShellPath(clone)], sandbox.Root);
                // Git refuses it too: a pull request's remote is on the network.
                await sandbox.GitAsync(["config", "protocol.file.allow", "always"], clone);
                // A FETCH_HEAD that must stay byte for byte.
                await sandbox.GitAsync(["fetch", "-q", "origin"], clone);

                await sandbox.GitAsync(["checkout", "-q", "feature"], seed);
                await Write(seed, "added.txt", "added\nmore\n");
                await sandbox.GitAsync(["commit", "-q", "-a", "-m", "feature again"], seed);
                await sandbox.GitAsync(["push", "-q", "origin", "feature"], seed);
                var source = await sandbox.GitAsync(["rev-parse", "feature"], seed);
                var target = await sandbox.GitAsync(["rev-parse", "main"], seed);
                return new Fixture(sandbox, seed, clone, source, target);
            }
            catch
            {
                sandbox.Dispose();
                throw;
            }
        }

        public async Task<bool> HasAsync(string sha) =>
            (await Sandbox.Runner.RunAsync(
                ["cat-file", "-e", sha + "^{commit}"], Clone, Sandbox.Base, allowedExitCodes: [0, 1, 128], ct: Token))
            .ExitCode == 0;

        public Task<IReadOnlyList<HostedPullRequestFile>> FilesAsync(
            string sourceCommit, string targetCommit, bool fromFork = false) =>
            Ops.PullRequestFilesAsync("origin", "feature", "main", sourceCommit, targetCommit, fromFork, Token);

        public void Dispose() => Sandbox.Dispose();

        private static Task Write(string repo, string file, string text) =>
            File.WriteAllTextAsync(Path.Combine(repo, file), text, Token);
    }

    /// <summary>Each file's lines of a git diff from its first <c>@@</c> (empty for a file with no hunk), in the diff's
    /// order.</summary>
    private static List<string> Patches(string diff)
    {
        var chunks = new List<List<string>>();
        foreach (var line in diff.Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                chunks.Add([]);
            }
            else if (chunks.Count > 0)
            {
                chunks[^1].Add(line);
            }
        }

        return chunks.Select(lines =>
        {
            var start = lines.FindIndex(line => line.StartsWith("@@", StringComparison.Ordinal));
            if (start < 0)
            {
                return "";
            }

            var body = lines[start..];
            while (body.Count > 0 && body[^1].Length == 0)
            {
                body.RemoveAt(body.Count - 1);
            }

            return string.Join("\n", body);
        }).ToList();
    }

    // The files and patches are git diff target...source, and no ref or FETCH_HEAD changes (Swift 90).
    [Fact]
    public async Task DiffMatchesThreeDotDiffAndLeavesRefs()
    {
        using var fx = await Fixture.CreateAsync();
        var refsBefore = await fx.Sandbox.GitAsync(["for-each-ref"], fx.Clone);
        var fetchHeadBefore = fx.FetchHead;
        Assert.NotNull(fetchHeadBefore);
        Assert.False(await fx.HasAsync(fx.Source), "the clone already had the new head");

        var files = await fx.FilesAsync(fx.Source, fx.Target);

        Assert.True(await fx.HasAsync(fx.Source), "the fetch did not bring the new head");
        Assert.Equal(refsBefore, await fx.Sandbox.GitAsync(["for-each-ref"], fx.Clone));
        Assert.Equal(fetchHeadBefore, fx.FetchHead);

        var range = $"{fx.Target}...{fx.Source}";
        string[] flags = ["--no-color", "--no-ext-diff", "--no-textconv", "-M"];
        var names = await fx.Sandbox.GitAsync(["diff", .. flags, "--name-only", range], fx.Seed);
        var reference = await fx.Sandbox.GitAsync(["diff", .. flags, range], fx.Seed);
        Assert.Equal(names.Split('\n', StringSplitOptions.RemoveEmptyEntries), files.Select(file => file.Filename));
        Assert.Equal(["added.txt", "renamed.txt", "tracked.txt"], files.Select(file => file.Filename));
        Assert.Equal(Patches(reference), files.Select(file => file.Patch ?? ""));
        Assert.Equal("moved.txt", files.First(file => file.Filename == "renamed.txt").PreviousFilename);
        var added = files.First(file => file.Filename == "added.txt");
        Assert.Equal(("added", 2), (added.Status, added.Additions));
    }

    // A pull request from a fork gets the fork message and fetches nothing (Swift 119).
    [Fact]
    public async Task ForkIsSkipped()
    {
        using var fx = await Fixture.CreateAsync();
        var error = await Assert.ThrowsAsync<PullRequestDiffError>(() => fx.FilesAsync(fx.Source, fx.Target, fromFork: true));
        Assert.Equal(new PullRequestDiffError(PullRequestDiffErrorKind.FromFork), error);
        Assert.Equal("Files of pull requests from forks are shown on the web", error.Message);
        Assert.False(await fx.HasAsync(fx.Source), "a fork pull request ran a fetch");
    }

    // A commit the fetch did not bring says the pull request changed; a commit that is not hex is refused (Swift 132).
    [Fact]
    public async Task MissingCommitSaysChanged()
    {
        using var fx = await Fixture.CreateAsync();
        var gone = new string('1', 40);
        Assert.Equal(
            new PullRequestDiffError(PullRequestDiffErrorKind.Changed),
            await Assert.ThrowsAsync<PullRequestDiffError>(() => fx.FilesAsync(gone, fx.Target)));
        Assert.Equal(
            new GitOperationError(GitOperationErrorKind.InvalidObjectID, "--output=x"),
            await Assert.ThrowsAsync<GitOperationError>(() => fx.FilesAsync(fx.Source, "--output=x")));
    }
}
