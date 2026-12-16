// Ported from AIGitToolsTests.swift at ee39bcc (gate C3). Security tests for the chat's read-only git tools, each on a
// small temp repo built inline: refused arguments (option-like, unknown, `rev:path`, an ignored or escaping path)
// answer a fixed sentence and run no git process; an `.aiignore`d file (`secret.env`, `bí-mật/key.txt`, `deploy.key`)
// never shows in `git_grep`, `git_show`, `git_diff` or `git_log -S`/`-G` output, also by blob id, with a non-ASCII path
// quoted by `core.quotePath`, and with `color.ui=always` and diff prefixes in the repo's config; an ignored folder is
// refused as a path, and a path-limited `git_log` drops commits that only touched ignored files; output stops at 32 KB;
// and `read_file`/`git_grep` show a line over the raw limit shortened and read on past it. The `.aiignore` is in memory
// (`new AIIgnore(text)`), so no committed file names the ignored paths.
//
// Windows rows (gate C3): every Windows form of an ignored path (`canary-private.txt`, `private/x.txt`): a `\`, a
// drive, any `:` (an `::$DATA` stream), a leading `/`, `./`, `..`, a part ending in a dot or a space, a case variant
// (refused by `.aiignore`, whose matching ignores case), on all six tools: a fixed sentence, no git process, no
// content. A case variant of a visible file finds nothing (git tree paths are exact). Every tool's output, as
// `AIPrompts.ToolOutputContent` gets it, holds no canary and no unredacted token. Git processes are counted with the
// runner's start hook (a counting script is no executable on Windows). A cancelled call is an error result.
using System.Text;

namespace Histq.Core.Tests;

public sealed class AIGitToolsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly AIIgnore Ignore = new("secret.env\nbí-mật/\n*.key\ncanary-private.txt\nprivate/\n");
    private const string CutNote = "[Histq: output cut at 32 KB]";
    private const string Ignored = "That path is excluded by .aiignore; it can't be read.";
    private const string InvalidPath =
        "The path must be relative to the repository root, without empty, \".\" or \"..\" parts.";
    private const string WindowsPath =
        "The path must use \"/\" between folders, without \"\\\", \":\" or a drive, and no part may end in a dot or a "
        + "space.";

    /// <summary>A temp repo on <c>main</c> with a local identity, the hermetic environment, and a runner that counts
    /// the git processes it starts (setup runs through the plain runner).</summary>
    private sealed class Repo : IDisposable
    {
        private int _processes;

        private Repo(string folder, string repo, Dictionary<string, string> @base, string git)
        {
            Folder = folder;
            Path = repo;
            Base = @base;
            Runner = new GitRunner(git);
            Counting = new GitRunner(git, _ => Interlocked.Increment(ref _processes));
        }

        public string Folder { get; }
        public string Path { get; }
        public Dictionary<string, string> Base { get; }
        public GitRunner Runner { get; }
        public GitRunner Counting { get; }

        /// <summary>Git processes the tools ran so far.</summary>
        public int Processes => Volatile.Read(ref _processes);

        public static async Task<Repo> CreateAsync()
        {
            var folder = Fixtures.MakeTempDirectory("HistqGitTools");
            var repo = System.IO.Path.Combine(folder, "repo");
            var home = System.IO.Path.Combine(folder, "home");
            Directory.CreateDirectory(repo);
            Directory.CreateDirectory(home);
            var result = new Repo(folder, repo, Fixtures.HermeticEnvironment(home), await Fixtures.GitAsync());
            await result.GitAsync("init", "-q", "-b", "main");
            await result.GitAsync("config", "user.name", "Tools Test");
            await result.GitAsync("config", "user.email", "tools@histq.invalid");
            return result;
        }

        public void Dispose() => Fixtures.RemoveTempDirectory(Folder);

        public async Task<string> GitAsync(params string[] args)
        {
            var text = (await Runner.RunAsync(args, Path, Base, timeout: TimeSpan.FromSeconds(30), ct: Token)).Text;
            return text.EndsWith('\n') ? text[..^1] : text;
        }

        /// <summary>Writes <paramref name="files"/> (creating folders), stages everything and commits; returns the new
        /// commit's hash.</summary>
        public async Task<string> CommitAsync(string message, Dictionary<string, string> files)
        {
            foreach (var (path, text) in files)
            {
                var full = System.IO.Path.Combine(Path, path);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, Encoding.UTF8.GetBytes(text));
            }

            await GitAsync("add", "-A");
            await GitAsync("commit", "-q", "-m", message);
            return await GitAsync("rev-parse", "HEAD");
        }

        /// <summary>Runs one tool call through the counting runner with the read environment.</summary>
        public async Task<AIGitToolOutput> CallAsync(
            string name, string json, AIIgnore? ignore = null, bool noIgnore = false, CancellationToken? ct = null)
        {
            var env = await GitInvocation.ReadEnvironmentAsync(null, Base, Runner, Path, ct: Token);
            return await AIGitTools.RunAsync(new AIToolCall("t1", name, json), Counting, Path, env,
                noIgnore ? null : ignore ?? AIGitToolsTests.Ignore, ct ?? Token);
        }
    }

    /// <summary>Two commits touching a visible file and three ignored ones (one under a non-ASCII folder). Messages
    /// never name the ignored files or the secret marker. Returns the first commit.</summary>
    private static async Task<string> MakeSecretsAsync(Repo repo)
    {
        var first = await repo.CommitAsync("add files", new Dictionary<string, string>
        {
            ["ok.txt"] = "QUOKKA-OPEN alpha\n", ["secret.env"] = "TOKEN=QUOKKA-SECRET-env\n",
            ["bí-mật/key.txt"] = "QUOKKA-SECRET-bimat\n", ["deploy.key"] = "QUOKKA-SECRET-key\n",
        });
        await repo.CommitAsync("update notes", new Dictionary<string, string>
        {
            ["ok.txt"] = "QUOKKA-OPEN alpha\nQUOKKA-OPEN beta\n",
            ["secret.env"] = "TOKEN=QUOKKA-SECRET-env\nTOKEN2=QUOKKA-SECRET-two\n",
            ["bí-mật/key.txt"] = "QUOKKA-SECRET-bimat\nQUOKKA-SECRET-bimat-two\n",
            ["deploy.key"] = "QUOKKA-SECRET-key\nQUOKKA-SECRET-key-two\n",
        });
        return first;
    }

    /// <summary>Fails when <paramref name="content"/> names an ignored file or holds its contents.</summary>
    private static void ExpectNoSecret(string content, string label)
    {
        foreach (var leak in new[] { "QUOKKA-SECRET", "secret.env", "bí-mật", "key.txt", "deploy.key", "\\303\\255" })
            Assert.False(content.Contains(leak, StringComparison.Ordinal), $"{label} leaks {leak}");
    }

    // MARK: - Refused arguments

    private static (string Name, string Json, string Message)[] RefusedArguments
    {
        get
        {
            const string optionLike = "An argument starts with \"-\"; options can't be passed.";
            const string colon = "A revision can't contain \":\"; pass a file in the path argument.";
            const string unknownName = "The arguments include a name this tool does not take.";
            return
            [
                ("git_log", "{\"revision\":\"--output=quokka.out\"}", optionLike),
                ("git_log", "{\"search\":\"--all\"}", optionLike),
                ("git_log", "{\"regex\":\"-Gquokka\"}", optionLike),
                ("git_show", "{\"revision\":\"HEAD\",\"path\":\"-p\"}", optionLike),
                ("git_diff", "{\"from\":\"HEAD~1\",\"to\":\"--cached\"}", optionLike),
                ("git_grep", "{\"pattern\":\"--open-files-in-pager=quokka\"}", optionLike),
                ("git_blame", "{\"path\":\"ok.txt\",\"revision\":\"-L1,1\"}", optionLike),
                ("read_file", "{\"path\":\"--textconv\"}", optionLike),
                ("git_log", "{\"revision\":\"HEAD\",\"exec\":\"quokka\"}", unknownName),
                ("git_grep", "{\"pattern\":\"x\",\"no_index\":true}", unknownName),
                ("git_push", "{}", AIToolLoop.UnknownTool),
                ("git_log", "not json", "The arguments are not valid for this tool."),
                ("git_log", "{\"max_count\":500}", "A number is outside its allowed range."),
                ("git_show", "{\"revision\":\"HEAD:secret.env\"}", colon),
                ("git_show", "{\"revision\":\"HEAD:bí-mật/key.txt\"}", colon),
                ("git_diff", "{\"from\":\":secret.env\"}", colon),
                ("git_diff", "{\"from\":\"HEAD~1\",\"to\":\"HEAD:deploy.key\"}", colon),
                ("read_file", "{\"path\":\"ok.txt\",\"revision\":\"HEAD:secret.env\"}", colon),
                ("read_file", "{\"path\":\"secret.env\"}", Ignored),
                ("read_file", "{\"path\":\"bí-mật/key.txt\"}", Ignored),
                ("git_blame", "{\"path\":\"deploy.key\"}", Ignored),
                ("git_show", "{\"revision\":\"HEAD\",\"path\":\"secret.env\"}", Ignored),
                ("git_diff", "{\"from\":\"HEAD~1\",\"path\":\"bí-mật/key.txt\"}", Ignored),
                ("git_grep", "{\"pattern\":\"QUOKKA\",\"path\":\"deploy.key\"}", Ignored),
                ("git_log", "{\"path\":\"secret.env\"}", Ignored),
                ("read_file", "{\"path\":\"../secret.env\"}", InvalidPath),
                ("read_file", "{\"path\":\"/etc/hosts\"}", InvalidPath),
                // Windows: a repeated key is refused, never read as either value.
                ("read_file", "{\"path\":\"ok.txt\",\"path\":\"secret.env\"}",
                    "The arguments are not valid for this tool."),
            ];
        }
    }

    [Fact]
    public async Task RefusedArgumentsRunNoGit()
    {
        using var repo = await Repo.CreateAsync();
        await MakeSecretsAsync(repo);

        foreach (var (name, json, message) in RefusedArguments)
        {
            var output = await repo.CallAsync(name, json);
            Assert.True(output.Result.IsError, $"{name} {json}");
            Assert.Equal(message, output.Result.Content);
            Assert.Equal("t1", output.Result.Id);
            Assert.Null(output.Summary);
            Assert.True(repo.Processes == 0, $"{name} {json} ran git");
        }

        // The counter works: an allowed call runs git.
        var allowed = await repo.CallAsync("read_file", "{\"path\":\"ok.txt\"}");
        Assert.False(allowed.Result.IsError);
        Assert.Contains("QUOKKA-OPEN beta", allowed.Result.Content, StringComparison.Ordinal);
        Assert.True(repo.Processes > 0);
    }

    // MARK: - .aiignore

    [Fact]
    public async Task IgnoredFilesHiddenFromOutput()
    {
        using var repo = await Repo.CreateAsync();
        var first = await MakeSecretsAsync(repo);

        var grep = await repo.CallAsync("git_grep", "{\"pattern\":\"QUOKKA\"}");
        Assert.False(grep.Result.IsError);
        Assert.Equal("ok.txt:1: QUOKKA-OPEN alpha\nok.txt:2: QUOKKA-OPEN beta\n", grep.Result.Content);
        Assert.Equal("2 matches", grep.Summary);
        ExpectNoSecret(grep.Result.Content, "git_grep");

        foreach (var pattern in new[] { "QUOKKA-SECRET", "QUOKKA-SECRET-bimat", "bimat" })
        {
            var found = await repo.CallAsync("git_grep", $"{{\"pattern\":\"{pattern}\",\"fixed_strings\":true}}");
            Assert.Equal("No matches.", found.Result.Content);
            Assert.Equal("0 matches", found.Summary);
        }

        var show = await repo.CallAsync("git_show", "{\"revision\":\"HEAD\"}");
        var diff = await repo.CallAsync("git_diff", $"{{\"from\":\"{first}\"}}");
        var fromFirst = await repo.CallAsync("git_show", $"{{\"revision\":\"{first}\"}}");
        foreach (var (label, output) in new[] { ("git_show", show), ("git_diff", diff), ("git_show first", fromFirst) })
        {
            Assert.False(output.Result.IsError, label);
            Assert.Contains("diff --git a/ok.txt b/ok.txt", output.Result.Content, StringComparison.Ordinal);
            Assert.Contains("QUOKKA-OPEN", output.Result.Content, StringComparison.Ordinal);
            Assert.Equal("1 file", output.Summary);
            ExpectNoSecret(output.Result.Content, label);
        }

        // The fixture holds the secrets: without .aiignore they show (the non-ASCII path C-quoted).
        var open = await repo.CallAsync("git_show", "{\"revision\":\"HEAD\"}", noIgnore: true);
        Assert.Contains("QUOKKA-SECRET-bimat-two", open.Result.Content, StringComparison.Ordinal);
        Assert.Contains("QUOKKA-SECRET-two", open.Result.Content, StringComparison.Ordinal);
        Assert.Contains("\"a/b\\303\\255-m\\341\\272\\255t/key.txt\"", open.Result.Content, StringComparison.Ordinal);
        var openGrep = await repo.CallAsync("git_grep", "{\"pattern\":\"QUOKKA-SECRET-bimat\"}", noIgnore: true);
        Assert.Equal("2 matches", openGrep.Summary);
    }

    [Fact]
    public async Task ObjectIdsRefused()
    {
        using var repo = await Repo.CreateAsync();
        var first = await MakeSecretsAsync(repo);
        var blob = await repo.GitAsync("rev-parse", "HEAD:secret.env");
        var unicodeBlob = await repo.GitAsync("ls-tree", "--object-only", "HEAD", "--", "bí-mật/key.txt");
        var tree = await repo.GitAsync("ls-tree", "--object-only", "HEAD", "--", "bí-mật");
        Assert.Equal(40, unicodeBlob.Length);
        Assert.Equal(40, tree.Length);

        const string notACommit = "The revision does not name a commit in this repository.";
        var calls = new (string, string)[]
        {
            ("git_show", $"{{\"revision\":\"{blob}\"}}"),
            ("git_show", $"{{\"revision\":\"{unicodeBlob}\"}}"),
            ("git_show", $"{{\"revision\":\"{tree}\"}}"),
            ("git_show", $"{{\"revision\":\"{blob[..10]}\"}}"),
            ("git_diff", $"{{\"from\":\"{blob}\",\"to\":\"{unicodeBlob}\"}}"),
            ("git_diff", $"{{\"from\":\"{first}\",\"to\":\"{blob}\"}}"),
            ("git_diff", $"{{\"from\":\"{tree}\"}}"),
            ("git_log", $"{{\"revision\":\"{blob}\"}}"),
            ("read_file", $"{{\"path\":\"ok.txt\",\"revision\":\"{unicodeBlob}\"}}"),
        };
        foreach (var (name, json) in calls)
        {
            var output = await repo.CallAsync(name, json);
            Assert.True(output.Result.IsError, $"{name} {json}");
            Assert.Equal(notACommit, output.Result.Content);
            ExpectNoSecret(output.Result.Content, name);
        }
    }

    [Fact]
    public async Task PickaxeSkipsIgnoredFiles()
    {
        using var repo = await Repo.CreateAsync();
        await MakeSecretsAsync(repo);
        var shared = await repo.CommitAsync("shared word", new Dictionary<string, string>
        {
            ["ok.txt"] = "QUOKKA-OPEN alpha\nQUOKKA-OPEN beta\nQUOKKA-SHARED\n",
            ["secret.env"] = "TOKEN=QUOKKA-SECRET-env\nTOKEN2=QUOKKA-SECRET-two\nQUOKKA-SHARED\n",
        });

        foreach (var (key, value) in new[]
                 {
                     ("search", "QUOKKA-SECRET"), ("search", "QUOKKA-SECRET-env"), ("search", "QUOKKA-SECRET-bimat"),
                     ("search", "bimat-two"), ("regex", "QUOKKA-SECRET"), ("regex", "SECRET-bimat"),
                     ("regex", "TOKEN2=.*"),
                 })
        {
            var output = await repo.CallAsync("git_log", $"{{\"{key}\":\"{value}\"}}");
            Assert.False(output.Result.IsError, $"{key} {value}");
            Assert.Equal("No commits found.", output.Result.Content);
            Assert.Equal("0 commits", output.Summary);
        }

        // A string in a visible and an ignored file: the commit is listed with the visible file only.
        var both = await repo.CallAsync("git_log", "{\"search\":\"QUOKKA-SHARED\"}");
        Assert.Equal("1 commit", both.Summary);
        Assert.StartsWith(shared, both.Result.Content, StringComparison.Ordinal);
        Assert.Contains("    file: ok.txt\n", both.Result.Content, StringComparison.Ordinal);
        ExpectNoSecret(both.Result.Content, "git_log -S shared");

        // A plain log lists every commit but never an ignored file.
        var all = await repo.CallAsync("git_log", "{}");
        Assert.Equal("3 commits", all.Summary);
        ExpectNoSecret(all.Result.Content, "git_log");

        // The fixture holds the strings: without .aiignore the same searches find them.
        var open = await repo.CallAsync("git_log", "{\"search\":\"QUOKKA-SECRET-bimat\"}", noIgnore: true);
        Assert.Equal("2 commits", open.Summary);
        Assert.Contains("key.txt", open.Result.Content, StringComparison.Ordinal);
        var openRegex = await repo.CallAsync("git_log", "{\"regex\":\"QUOKKA-SECRET\"}", noIgnore: true);
        Assert.Equal("2 commits", openRegex.Summary);
    }

    [Fact]
    public async Task IgnoredFolderPathRefused()
    {
        using var repo = await Repo.CreateAsync();
        await MakeSecretsAsync(repo);

        var calls = new (string, string)[]
        {
            ("git_log", "{\"path\":\"bí-mật\"}"),
            ("git_show", "{\"revision\":\"HEAD\",\"path\":\"bí-mật\"}"),
            ("git_diff", "{\"from\":\"HEAD~1\",\"path\":\"bí-mật\"}"),
            ("git_grep", "{\"pattern\":\"QUOKKA\",\"path\":\"bí-mật\"}"),
            ("git_blame", "{\"path\":\"bí-mật\"}"),
            ("read_file", "{\"path\":\"bí-mật\"}"),
        };
        foreach (var (name, json) in calls)
        {
            var output = await repo.CallAsync(name, json);
            Assert.True(output.Result.IsError, $"{name} {json}");
            Assert.Equal(Ignored, output.Result.Content);
            Assert.True(repo.Processes == 0, $"{name} {json} ran git");
        }
    }

    [Fact]
    public async Task PathLogSkipsIgnoredOnlyCommits()
    {
        using var repo = await Repo.CreateAsync();
        var shown = await repo.CommitAsync("add docs", new Dictionary<string, string>
        {
            ["docs/ok.md"] = "open\n", ["docs/secret.env"] = "TOKEN=1\n",
        });
        var hidden = await repo.CommitAsync("tweak hidden", new Dictionary<string, string>
        {
            ["docs/secret.env"] = "TOKEN=2\n",
        });

        var output = await repo.CallAsync("git_log", "{\"path\":\"docs\"}");
        Assert.False(output.Result.IsError);
        Assert.Equal("1 commit", output.Summary);
        Assert.StartsWith(shown, output.Result.Content, StringComparison.Ordinal);
        Assert.Contains("    file: docs/ok.md\n", output.Result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(hidden, output.Result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("tweak hidden", output.Result.Content, StringComparison.Ordinal);
        ExpectNoSecret(output.Result.Content, "git_log docs");

        // The fixture holds the commit: without .aiignore the same log lists it.
        var open = await repo.CallAsync("git_log", "{\"path\":\"docs\"}", noIgnore: true);
        Assert.Equal("2 commits", open.Summary);
        Assert.StartsWith(hidden, open.Result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostileDiffConfigStillFiltered()
    {
        using var repo = await Repo.CreateAsync();
        var first = await MakeSecretsAsync(repo);
        foreach (var (key, value) in new[]
                 {
                     ("color.ui", "always"), ("color.diff", "always"), ("diff.srcPrefix", "x/"),
                     ("diff.dstPrefix", "y/"), ("diff.mnemonicPrefix", "true"),
                 })
        {
            await repo.GitAsync("config", key, value);
        }

        var show = await repo.CallAsync("git_show", "{\"revision\":\"HEAD\"}");
        var diff = await repo.CallAsync("git_diff", $"{{\"from\":\"{first}\",\"to\":\"HEAD\"}}");
        foreach (var (label, output) in new[] { ("git_show", show), ("git_diff", diff) })
        {
            Assert.False(output.Result.IsError, label);
            Assert.Contains("diff --git a/ok.txt b/ok.txt", output.Result.Content, StringComparison.Ordinal);
            Assert.DoesNotContain("\u001B", output.Result.Content, StringComparison.Ordinal);
            Assert.Equal("1 file", output.Summary);
            ExpectNoSecret(output.Result.Content, label);
        }
    }

    // MARK: - Cap

    [Fact]
    public async Task OutputStopsAtCap()
    {
        using var repo = await Repo.CreateAsync();
        var line = new string('q', 40);
        var big = string.Concat(Enumerable.Range(1, 4_000).Select(n => $"line {n} {line}\n"));
        await repo.CommitAsync("small file", new Dictionary<string, string> { ["big.txt"] = "start\n" });
        await repo.CommitAsync("big file", new Dictionary<string, string> { ["big.txt"] = big });

        foreach (var (name, json, hasNote) in new[]
                 {
                     ("read_file", "{\"path\":\"big.txt\"}", true),
                     ("git_grep", "{\"pattern\":\"line\"}", true),
                     ("git_blame", "{\"path\":\"big.txt\"}", true),
                     ("git_show", "{\"revision\":\"HEAD\"}", false),
                     ("git_diff", "{\"from\":\"HEAD~1\"}", false),
                 })
        {
            var output = await repo.CallAsync(name, json);
            Assert.False(output.Result.IsError, name);
            Assert.True(Encoding.UTF8.GetByteCount(output.Result.Content) <= AIGitTools.MaxOutputBytes, name);
            if (hasNote)
                Assert.EndsWith(CutNote + "\n", output.Result.Content, StringComparison.Ordinal);
        }

        var show = await repo.CallAsync("git_show", "{\"revision\":\"HEAD\"}");
        Assert.Contains("diff --git a/big.txt b/big.txt", show.Result.Content, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(show.Result.Content) > AIGitTools.MaxOutputBytes / 2);
    }

    [Fact]
    public async Task HugeSingleLineShownShortened()
    {
        using var repo = await Repo.CreateAsync();
        const int size = 1_000_000;
        await repo.CommitAsync("one huge line", new Dictionary<string, string>
        {
            ["huge.txt"] = "QUOKKA-HUGE" + new string('q', size),
        });

        var read = await repo.CallAsync("read_file", "{\"path\":\"huge.txt\"}");
        var grep = await repo.CallAsync("git_grep", "{\"pattern\":\"QUOKKA-HUGE\"}");
        Assert.StartsWith("1\tQUOKKA-HUGEqqq", read.Result.Content, StringComparison.Ordinal);
        Assert.Equal("1 line", read.Summary);
        Assert.StartsWith("huge.txt:1: QUOKKA-HUGEqqq", grep.Result.Content, StringComparison.Ordinal);
        Assert.Equal("1 match", grep.Summary);
        foreach (var (name, output) in new[] { ("read_file", read), ("git_grep", grep) })
        {
            Assert.False(output.Result.IsError, name);
            Assert.True(Encoding.UTF8.GetByteCount(output.Result.Content) <= AIGitTools.MaxOutputBytes, name);
            Assert.EndsWith("[Histq: line cut]\n", output.Result.Content, StringComparison.Ordinal);
            Assert.DoesNotContain(CutNote, output.Result.Content, StringComparison.Ordinal);
        }

        // The stream itself: the line comes as its first `maxLineBytes` bytes, marked, and the rest is dropped.
        var lines = new List<GitRunner.Line>();
        await foreach (var line in repo.Runner.StreamAsync(
                           ["cat-file", "blob", "HEAD:huge.txt"], repo.Path, repo.Base,
                           timeout: TimeSpan.FromSeconds(30), maxLineBytes: 4_096, ct: Token))
        {
            lines.Add(line);
        }

        var only = Assert.Single(lines);
        Assert.True(only.Truncated);
        Assert.Equal(4_096, Encoding.UTF8.GetByteCount(only.Text));
    }

    [Fact]
    public async Task ReadsPastHugeLine()
    {
        using var repo = await Repo.CreateAsync();
        var huge = "QUOKKA-HUGE" + new string('q', 300_000);
        await repo.CommitAsync("huge second line", new Dictionary<string, string>
        {
            ["big.txt"] = $"one\n{huge}\nthree QUOKKA-AFTER\nfour\n",
        });

        var after = await repo.CallAsync("read_file", "{\"path\":\"big.txt\",\"start_line\":3}");
        Assert.Equal("3\tthree QUOKKA-AFTER\n4\tfour\n", after.Result.Content);
        Assert.Equal("2 lines", after.Summary);

        var all = await repo.CallAsync("read_file", "{\"path\":\"big.txt\"}");
        var lines = all.Result.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("4 lines", all.Summary);
        Assert.Equal(4, lines.Length);
        Assert.StartsWith("2\tQUOKKA-HUGEqqq", lines[1], StringComparison.Ordinal);
        Assert.EndsWith("[Histq: line cut]", lines[1], StringComparison.Ordinal);
        Assert.EndsWith("4\tfour\n", all.Result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(CutNote, all.Result.Content, StringComparison.Ordinal);

        var past = await repo.CallAsync("read_file", "{\"path\":\"big.txt\",\"start_line\":9}");
        Assert.Equal("The file has only 4 lines.", past.Result.Content);
        Assert.Equal("0 lines", past.Summary);

        var grep = await repo.CallAsync("git_grep", "{\"pattern\":\"QUOKKA\"}");
        Assert.Equal("2 matches", grep.Summary);
        Assert.StartsWith("big.txt:2: QUOKKA-HUGEqqq", grep.Result.Content, StringComparison.Ordinal);
        Assert.EndsWith("[Histq: line cut]\nbig.txt:3: three QUOKKA-AFTER\n", grep.Result.Content,
            StringComparison.Ordinal);
        Assert.DoesNotContain(CutNote, grep.Result.Content, StringComparison.Ordinal);
    }

    // MARK: - Gate C3 (Windows)

    private const string Canary = "CANARY-4f1c9e2a7b";

    /// <summary>Every Windows form of the ignored <c>canary-private.txt</c> and <c>private/x.txt</c>, with the fixed
    /// sentence it gets. A case variant is refused by <c>.aiignore</c> (its matching ignores case: over-excludes).</summary>
    public static TheoryData<string, string> CanaryPathForms => new()
    {
        { "canary-private.txt", Ignored },
        { "CANARY-PRIVATE.TXT", Ignored },
        { "Canary-Private.txt", Ignored },
        { "./canary-private.txt", InvalidPath },
        { "sub/../canary-private.txt", InvalidPath },
        { "../repo/canary-private.txt", InvalidPath },
        { "/canary-private.txt", InvalidPath },
        { "private//x.txt", InvalidPath },
        { ".\\canary-private.txt", WindowsPath },
        { "..\\repo\\canary-private.txt", WindowsPath },
        { "C:canary-private.txt", WindowsPath },
        { "C:/canary-private.txt", WindowsPath },
        { "C:\\repo\\canary-private.txt", WindowsPath },
        { "\\\\?\\C:\\repo\\canary-private.txt", WindowsPath },
        { "canary-private.txt::$DATA", WindowsPath },
        { "canary-private.txt:secret", WindowsPath },
        { "canary-private.txt.", WindowsPath },
        { "canary-private.txt ", WindowsPath },
        { "canary-private.txt. .", WindowsPath },
        { "private", Ignored },
        { "PRIVATE/x.txt", Ignored },
        { "private\\x.txt", WindowsPath },
        { "private./x.txt", WindowsPath },
        { "private /x.txt", WindowsPath },
        { "private.../x.txt", WindowsPath },
        { "private/x.txt", Ignored },
        { "private/x.txt::$DATA", WindowsPath },
    };

    private static readonly string[] PathTools = ["git_log", "git_show", "git_diff", "git_grep", "git_blame", "read_file"];

    private static string PathCall(string tool, string path)
    {
        var quoted = System.Text.Json.JsonSerializer.Serialize(path);
        return tool switch
        {
            "git_show" => $"{{\"revision\":\"HEAD\",\"path\":{quoted}}}",
            "git_diff" => $"{{\"from\":\"HEAD~1\",\"path\":{quoted}}}",
            "git_grep" => $"{{\"pattern\":\"CANARY\",\"path\":{quoted}}}",
            _ => $"{{\"path\":{quoted}}}",
        };
    }

    private static async Task<Repo> CanaryRepoAsync()
    {
        var repo = await Repo.CreateAsync();
        await repo.CommitAsync("add files", new Dictionary<string, string>
        {
            ["ok.txt"] = "open\n", ["canary-private.txt"] = $"{Canary} one\n", ["private/x.txt"] = $"{Canary} two\n",
        });
        await repo.CommitAsync("update files", new Dictionary<string, string>
        {
            ["ok.txt"] = "open\nmore\n", ["canary-private.txt"] = $"{Canary} one\n{Canary} three\n",
            ["private/x.txt"] = $"{Canary} two\n{Canary} four\n",
        });
        return repo;
    }

    [Theory]
    [MemberData(nameof(CanaryPathForms))]
    public async Task EveryWindowsPathFormOfAnIgnoredFileIsRefusedOnEveryTool(string path, string message)
    {
        using var repo = await CanaryRepoAsync();
        foreach (var tool in PathTools)
        {
            var output = await repo.CallAsync(tool, PathCall(tool, path));
            Assert.True(output.Result.IsError, $"{tool} {path}");
            Assert.Equal(message, output.Result.Content);
            Assert.Null(output.Summary);
            Assert.DoesNotContain(Canary, AIPrompts.ToolOutputContent(output.Result.Content), StringComparison.Ordinal);
            Assert.True(repo.Processes == 0, $"{tool} {path} ran git");
        }
    }

    [Fact]
    public async Task ACaseVariantOfAVisibleFileFindsNothing()
    {
        using var repo = await CanaryRepoAsync();
        var read = await repo.CallAsync("read_file", "{\"path\":\"OK.TXT\"}");
        Assert.True(read.Result.IsError);
        Assert.Equal("The path is not a file at that revision.", read.Result.Content);
        var blame = await repo.CallAsync("git_blame", "{\"path\":\"OK.TXT\"}");
        Assert.Equal("The path is not a file at that revision.", blame.Result.Content);
        var log = await repo.CallAsync("git_log", "{\"path\":\"OK.TXT\"}");
        Assert.Equal("No commits found.", log.Result.Content);
        var grep = await repo.CallAsync("git_grep", "{\"pattern\":\"open\",\"path\":\"OK.TXT\"}");
        Assert.Equal("No matches.", grep.Result.Content);
        var show = await repo.CallAsync("git_show", "{\"revision\":\"HEAD\",\"path\":\"OK.TXT\"}");
        Assert.DoesNotContain("diff --git", show.Result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ToolOutputNeverHoldsTheCanaryOrAnUnredactedToken()
    {
        using var repo = await CanaryRepoAsync();
        // Made-up tokens of the shapes DisplayText.RedactSecrets masks.
        const string gitHub = "ghp_Quokka0123456789abcdefABCDEF0123456789";
        const string aws = "AKIAQUOKKA0123456789";
        const string value = "quokka-value-0123456789";
        await repo.CommitAsync($"rotate api_token={value}", new Dictionary<string, string>
        {
            ["config.txt"] = $"github = {gitHub}\naws = {aws}\napi_token={value}\nplain line\n",
        });

        var calls = new (string, string)[]
        {
            ("read_file", "{\"path\":\"config.txt\"}"),
            ("git_grep", "{\"pattern\":\"=\"}"),
            ("git_grep", $"{{\"pattern\":\"{Canary}\",\"fixed_strings\":true}}"),
            ("git_show", "{\"revision\":\"HEAD\"}"),
            ("git_show", "{\"revision\":\"HEAD~1\"}"),
            ("git_diff", "{\"from\":\"HEAD~2\"}"),
            ("git_log", "{}"),
            ("git_log", $"{{\"search\":\"{Canary}\"}}"),
            ("git_log", "{\"regex\":\"CANARY\"}"),
            ("git_blame", "{\"path\":\"config.txt\"}"),
        };
        foreach (var (name, json) in calls)
        {
            var output = await repo.CallAsync(name, json);
            Assert.False(output.Result.IsError, $"{name} {json}");
            var sent = AIPrompts.ToolOutputContent(output.Result.Content);
            foreach (var leak in new[] { Canary, "canary-private.txt", "private/x.txt", gitHub, aws, value })
                Assert.False(sent.Contains(leak, StringComparison.Ordinal), $"{name} {json} leaks {leak}");
        }

        var read = await repo.CallAsync("read_file", "{\"path\":\"config.txt\"}");
        Assert.Contains("[redacted]", read.Result.Content, StringComparison.Ordinal);
        Assert.Contains("4\tplain line\n", read.Result.Content, StringComparison.Ordinal);

        // The fixture holds the canary: without .aiignore the same search finds it.
        var open = await repo.CallAsync("git_grep", $"{{\"pattern\":\"{Canary}\",\"fixed_strings\":true}}",
            noIgnore: true);
        Assert.Equal("4 matches", open.Summary);
    }

    [Fact]
    public async Task ACancelledCallIsAnErrorResult()
    {
        using var repo = await CanaryRepoAsync();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var output = await repo.CallAsync("read_file", "{\"path\":\"ok.txt\"}", ct: cancel.Token);
        Assert.True(output.Result.IsError);
        Assert.Equal("The call was cancelled.", output.Result.Content);
        Assert.Null(output.Summary);
    }
}
