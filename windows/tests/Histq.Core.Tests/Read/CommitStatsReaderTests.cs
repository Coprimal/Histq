// Ported from CommitStatsReaderTests.swift at ee39bcc. AI Catch Up's numstat reader, on one temp repo with a modify, a
// rename with an edit and a merge: a rename is one entry with its old path and only its changed lines (never a whole
// delete plus add), and a merge is flagged with no files.
//
// Windows row: paths with spaces, quotes and non-ASCII characters, and a rename between two of them, come back exactly as
// committed (`-z` output, never git's quoted form); they are committed through the index, as NTFS cannot hold a `"`. And
// the parser alone on hand-built bytes: a binary entry, a rename whose old path starts with `\x1e`, a path with a tab,
// and a commit with no entries before another.
using System.Text;

namespace Histq.Core.Tests;

public sealed class CommitStatsReaderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A temp repo on <c>main</c> with a local identity and the hermetic environment.</summary>
    private sealed class Repo : IDisposable
    {
        private Repo(string folder, string path, Dictionary<string, string> @base, GitRunner runner)
        {
            Folder = folder;
            Path = path;
            Base = @base;
            Runner = runner;
        }

        public string Folder { get; }

        public string Path { get; }

        public Dictionary<string, string> Base { get; }

        public GitRunner Runner { get; }

        public static async Task<Repo> CreateAsync()
        {
            var folder = Fixtures.MakeTempDirectory("HistqCommitStats");
            var path = System.IO.Path.Combine(folder, "repo");
            var home = System.IO.Path.Combine(folder, "home");
            Directory.CreateDirectory(path);
            Directory.CreateDirectory(home);
            var repo = new Repo(folder, path, Fixtures.HermeticEnvironment(home), new GitRunner(await Fixtures.GitAsync()));
            await repo.GitAsync("init", "-q", "-b", "main");
            await repo.GitAsync("config", "user.name", "Stats Test");
            await repo.GitAsync("config", "user.email", "stats@histq.invalid");
            return repo;
        }

        public void Dispose() => Fixtures.RemoveTempDirectory(Folder);

        public async Task<string> GitAsync(params string[] args)
        {
            var text = (await Runner.RunAsync(args, Path, Base, timeout: TimeSpan.FromSeconds(30), ct: Token)).Text;
            return text.EndsWith('\n') ? text[..^1] : text;
        }

        /// <summary>Writes <paramref name="files"/>, stages everything and commits; returns the new commit's hash.</summary>
        public async Task<string> CommitAsync(string message, Dictionary<string, string> files)
        {
            foreach (var (name, text) in files)
                File.WriteAllBytes(System.IO.Path.Combine(Path, name), Encoding.UTF8.GetBytes(text));
            await GitAsync("add", "-A");
            await GitAsync("commit", "-q", "-m", message);
            return await GitAsync("rev-parse", "HEAD");
        }

        /// <summary>Writes <paramref name="text"/> as a blob; returns its id.</summary>
        public async Task<string> BlobAsync(string text) =>
            (await Runner.RunAsync(
                ["hash-object", "-w", "--stdin"], Path, Base, stdin: Encoding.UTF8.GetBytes(text),
                timeout: TimeSpan.FromSeconds(30), ct: Token)).Text.Trim();

        public Task<string> IndexAsync(params string[] args) =>
            GitAsync(["-c", "core.protectNTFS=false", "update-index", .. args]);

        public async Task<IReadOnlyDictionary<string, CommitStats>> StatsAsync(params string[] hashes)
        {
            var env = await GitInvocation.ReadEnvironmentAsync(null, Base, Runner, Path, ct: Token);
            return await CommitStatsReader.ReadAsync(hashes, Runner, Path, env, Token);
        }
    }

    [Fact]
    public async Task ModifyRenameMerge()
    {
        using var repo = await Repo.CreateAsync();
        var lines = Enumerable.Range(1, 20).Select(index => $"line {index}\n").ToList();
        await repo.CommitAsync("base", new() { ["a.txt"] = "one\ntwo\n", ["b.txt"] = string.Concat(lines) });
        var modify = await repo.CommitAsync("modify", new() { ["a.txt"] = "one\nTWO\n" });
        await repo.GitAsync("mv", "b.txt", "c.txt");
        var edited = lines.ToList();
        edited[9] = "line ten\n";
        var rename = await repo.CommitAsync("rename", new() { ["c.txt"] = string.Concat(edited) });
        await repo.GitAsync("checkout", "-q", "-b", "side");
        await repo.CommitAsync("side", new() { ["d.txt"] = "side\n" });
        await repo.GitAsync("checkout", "-q", "main");
        await repo.GitAsync("merge", "-q", "--no-ff", "-m", "merge side", "side");
        var merge = await repo.GitAsync("rev-parse", "HEAD");

        var stats = await repo.StatsAsync(modify, rename, merge);

        Assert.Equal(new CommitStats([new CommitStats.File("a.txt", null, 1, 1, false)]), stats[modify]);
        Assert.Equal(new CommitStats([new CommitStats.File("c.txt", "b.txt", 1, 1, false)]), stats[rename]);
        Assert.Equal(new CommitStats([], isMerge: true), stats[merge]);
    }

    /// <summary>The parser alone, on bytes laid out as git writes them: a binary entry, a rename whose old path starts
    /// with the record separator, a path holding a tab, then a commit with no entries right before another one.</summary>
    [Fact]
    public void ParseHandBuiltOutput()
    {
        var a = new string('a', 40);
        var b = new string('b', 40);
        var c = new string('c', 40);
        var p = new string('f', 40);
        var output = Encoding.UTF8.GetBytes(
            $"\u001e{a}\u001f{p}\0\n-\t-\timg.png\0"
            + "3\t1\t\0\u001eold.txt\0new.txt\0"
            + "1\t0\ta\tb.txt\0"
            + $"\u001e{b}\u001f{p}\0"
            + $"\u001e{c}\u001f{p} {a}\0\n2\t0\tc.txt\0");

        var stats = CommitStatsReader.Parse(output);

        Assert.Equal(3, stats.Count);
        Assert.Equal(
            new CommitStats(
            [
                new CommitStats.File("img.png", null, 0, 0, true),
                new CommitStats.File("new.txt", "\u001eold.txt", 3, 1, false),
                new CommitStats.File("a\tb.txt", null, 1, 0, false),
            ]),
            stats[a]);
        Assert.Equal(new CommitStats(), stats[b]);
        Assert.Equal(new CommitStats([new CommitStats.File("c.txt", null, 2, 0, false)], isMerge: true), stats[c]);
    }

    [Fact]
    public async Task OddPathsComeBackExactly()
    {
        using var repo = await Repo.CreateAsync();
        const string spaced = "dir with space/a \"quoted\" name.txt";
        const string accented = "\u00E9cole \U0001F9A6.txt";
        const string moved = "renamed '\u00E9cole'.txt";
        // Through the index, as NTFS cannot hold a `"` in a name (protectNTFS off for these index writes).
        var lines = await repo.BlobAsync(string.Concat(Enumerable.Range(1, 20).Select(index => $"line {index}\n")));
        await repo.IndexAsync("--add", "--cacheinfo", $"100644,{await repo.BlobAsync("one\n")},{spaced}");
        await repo.IndexAsync("--add", "--cacheinfo", $"100644,{lines},{accented}");
        await repo.GitAsync("commit", "-q", "-m", "base");
        await repo.IndexAsync("--force-remove", accented);
        await repo.IndexAsync("--add", "--cacheinfo", $"100644,{lines},{moved}");
        await repo.IndexAsync("--cacheinfo", $"100644,{await repo.BlobAsync("one\ntwo\n")},{spaced}");
        await repo.GitAsync("commit", "-q", "-m", "odd");
        var change = await repo.GitAsync("rev-parse", "HEAD");

        var stats = await repo.StatsAsync(change);

        Assert.Equal(
            new CommitStats(
            [
                new CommitStats.File(spaced, null, 1, 0, false),
                new CommitStats.File(moved, accented, 0, 0, false),
            ]),
            stats[change]);
    }
}
