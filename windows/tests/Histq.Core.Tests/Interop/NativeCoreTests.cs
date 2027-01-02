// The bridge to the Rust core: a result, an error and a cancel come out as .NET's own, what a write did counts more
// than a cancel, a stream delivers its items, and an op the consumer gave up is stopped and freed. The counterpart of
// HistqCore's CoreBridgeTests.swift. Fake gits are bash scripts (`bash -c`), so the same tests run on the Mac and on
// Windows.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Histq.Core.Tests;

public sealed class NativeCoreTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The <c>GIT</c> of histq_core.h.</summary>
    private sealed record Git(
        string Program, string[] Args, string Cwd, IReadOnlyDictionary<string, string> Env, string StopMode = "kill_tree",
        bool ReportStart = false);

    private sealed record Reply(int ExitCode, int[] Stdout);

    private sealed record LogQuery(string Order = "date");

    private sealed record LogCommits(Git Git, LogQuery Query, int FirstRows);

    private sealed record LogArguments(LogQuery Query);

    private sealed record LogFind(ulong Handle, string Hash);

    // The library beside the tests is the one scripts/build-core.sh wrote last.
    [Fact]
    public void BuildInfoIsTheOneOfTheLastBuild()
    {
        var target = OperatingSystem.IsWindows()
            ? "windows-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
            : "host";
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "scripts", "make-fixtures.sh")))
        {
            folder = folder.Parent ?? throw new DirectoryNotFoundException("The tests run outside the repository.");
        }

        var written = File.ReadAllText(Path.Combine(folder.FullName, "core", "out", target, "build-info.txt"));
        var info = JsonSerializer.Deserialize<Dictionary<string, string>>(NativeCore.BuildInfo)!;
        Assert.StartsWith($"hash={info["hash"]}\n", written, StringComparison.Ordinal);
        Assert.Equal("release", info["profile"]);
    }

    // An op gives git's output, and a failing git an error that does not print its stderr.
    [Fact]
    public async Task RunGivesTheOutputOrAnErrorThatDoesNotPrintIt()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var work = Path.Combine(folder, "not-a-repo");
            Directory.CreateDirectory(work);
            var env = Fixtures.HermeticEnvironment(folder);
            env["GIT_CEILING_DIRECTORIES"] = folder;
            var git = await Fixtures.GitAsync();

            var message = await NativeCore.RunAsync(
                CoreMessage.Request("git.run", new Git(git, ["--version"], work, env)), Token);
            var reply = message.Decode<Reply>();
            Assert.Equal(0, reply.ExitCode);
            Assert.Equal([0, message.Bytes.Length], reply.Stdout);
            Assert.StartsWith("git version", Encoding.UTF8.GetString(message.Bytes), StringComparison.Ordinal);

            var error = await Assert.ThrowsAsync<CoreException>(() => NativeCore.RunAsync(
                CoreMessage.Request("git.run", new Git(git, ["rev-parse", "--git-dir"], work, env)), Token));
            Assert.Equal("git_failed", error.Kind);
            Assert.Contains("not a git repository", error.Json, StringComparison.Ordinal);
            Assert.DoesNotContain("not a git repository", error.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A stream delivers its items, and a call answers or throws the error of the core.
    [Fact]
    public async Task StreamDeliversItemsAndACallAnswers()
    {
        using var copy = await Fixtures.CopyAsync();
        var repo = copy.Repo("graph");
        var head = await copy.GitAsync(["rev-parse", "HEAD"], repo, ct: Token);
        var git = new Git(await Fixtures.GitAsync(), [], repo, copy.Base);

        var sizes = new List<int>();
        await foreach (var size in NativeCore.StreamAsync<int>(
                           CoreMessage.Request("log.commits", new LogCommits(git, new LogQuery(), FirstRows: 4)),
                           (item, writer) => writer.TryWrite(item.Decode<Dictionary<string, int>>()["commits"]), Token))
        {
            sizes.Add(size);
        }

        Assert.Equal(4, sizes[0]);
        var expected = await copy.GitAsync(["rev-list", "--count", "--exclude=refs/stash", "--all"], repo, ct: Token);
        Assert.Equal(expected, sizes.Sum().ToString(CultureInfo.InvariantCulture));

        var arguments = NativeCore.Call(
            CoreMessage.Request("log.arguments", new LogArguments(new LogQuery())),
            reply => reply.Decode<Dictionary<string, string[]>>())["arguments"];
        Assert.Equal("log", arguments[0]);

        var error = Assert.Throws<CoreException>(() => NativeCore.Call(
            CoreMessage.Request("log.find", new LogFind(ulong.MaxValue, head)), _ => true));
        Assert.Equal("no_handle", error.Kind);
    }

    // Cancelling the token stops git and throws OperationCanceledException, once git is gone.
    [Fact]
    public async Task CancelStopsGit()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var request = await ScriptAsync("git.run", "while :; do echo beat >> beats; sleep 0.05; done", folder);
            var beats = Path.Combine(folder, "beats");
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

            var run = NativeCore.RunAsync(request, cancel.Token);
            Assert.True(await Poll(() => Length(beats) > 0), "the script did not start");
            await cancel.CancelAsync();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Limit, Token));
            Assert.Equal(cancel.Token, error.CancellationToken);
            Assert.True(await IsSilent(beats), "the script still runs after the final event");
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // The core waits for an answer to what it asks the host: it gets one also when nobody here wants to know.
    [Fact]
    public async Task AHostRequestIsAnsweredWithoutAHandler()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var git = new Git(
                await Fixtures.BashAsync(), ["-c", "exit 0"], folder, Fixtures.HermeticEnvironment(folder),
                ReportStart: true);
            var message = await NativeCore.RunAsync(CoreMessage.Request("git.run", git), Token).WaitAsync(Limit, Token);
            Assert.Equal(0, message.Decode<Reply>().ExitCode);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // Any other request is refused when nobody here takes it: an empty answer would be taken for one. Also with a host for
    // hosting ops, which has no answer to this request.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostRequestThatNobodyTakesIsRefused(bool hasHosting)
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            using var client = new HttpClient();
            var git = new Git(
                await Fixtures.BashAsync(), ["-c", "exec sleep 60"], folder, Fixtures.HermeticEnvironment(folder));
            var read = NativeCore.RunAsync(
                CoreMessage.Request("log.read", new { git, query = new LogQuery() }), Token,
                hosting: hasHosting ? new CoreHosting(client) : null);
            var error = await Assert.ThrowsAsync<CoreException>(() => read.WaitAsync(Limit, Token));
            Assert.Equal("no_host", error.Kind);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // Git fails by itself while the token is already cancelled: the caller gets the cancel, not git's failure.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelWinsOverAFailure(bool stream)
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var request = await ScriptAsync(
                stream ? "git.stream" : "git.run", "until [ -e go ]; do sleep 0.01; done; exit 1", folder);
            using var cancel = new CancellationTokenSource();

            Task run = stream
                ? NativeCore.StreamAsync<int>(request, (_, _) => { }, cancel.Token).GetAsyncEnumerator(cancel.Token)
                    .MoveNextAsync().AsTask()
                : NativeCore.RunAsync(request, cancel.Token);
            // The last callback registered runs first. Until it returns, the bridge's own one cannot stop git, so git
            // reaches its failure; and the failure reaches the caller with the token cancelled.
            var ended = false;
            using var first = cancel.Token.Register(() =>
            {
                File.WriteAllText(Path.Combine(folder, "go"), "");
                ended = ((IAsyncResult)run).AsyncWaitHandle.WaitOne(Limit);
            });
            cancel.Cancel();

            Assert.True(ended, "the op did not end by itself");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A cancel right after a write ended hands on its reply or its own error.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task WhatAWriteDidWinsOverACancel(int exitCode)
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var request = await ScriptAsync(
                "git.run", $"until [ -e go ]; do sleep 0.01; done; exit {exitCode}", folder);
            using var cancel = new CancellationTokenSource();

            var write = NativeCore.WriteAsync(request, cancel.Token);
            // As in CancelWinsOverAFailure: the token is cancelled, but the op ends by itself.
            var ended = false;
            using var first = cancel.Token.Register(() =>
            {
                File.WriteAllText(Path.Combine(folder, "go"), "");
                ended = ((IAsyncResult)write).AsyncWaitHandle.WaitOne(Limit);
            });
            cancel.Cancel();

            Assert.True(ended, "the op did not end by itself");
            if (exitCode == 0)
            {
                Assert.Equal(0, (await write).Decode<Reply>().ExitCode);
            }
            else
            {
                Assert.Equal("git_failed", (await Assert.ThrowsAsync<CoreException>(() => write)).Kind);
            }
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A write that a cancel stopped, or that never started, is a cancelled one.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteCanBeCancelled(bool started)
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var request = await ScriptAsync("git.run", "touch ran && exec sleep 60", folder);
            var ran = Path.Combine(folder, "ran");
            using var cancel = new CancellationTokenSource();
            if (!started)
            {
                cancel.Cancel();
            }

            var write = NativeCore.WriteAsync(request, cancel.Token);
            if (started)
            {
                Assert.True(await Poll(() => File.Exists(ran)), "the script did not start");
                cancel.Cancel();
            }

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(Limit, Token));
            Assert.Equal(started, File.Exists(ran));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // What a handler here throws ends a write too, and comes out as it is.
    [Fact]
    public async Task AWriteHandsOnWhatItsHandlerThrew()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var git = new Git(
                await Fixtures.BashAsync(), ["-c", "exec sleep 60"], folder, Fixtures.HermeticEnvironment(folder),
                ReportStart: true);
            var write = NativeCore.WriteAsync(
                CoreMessage.Request("git.run", git), Token,
                onHostRequest: _ => throw new FormatException("the handler's own"));
            await Assert.ThrowsAsync<FormatException>(() => write.WaitAsync(Limit, Token));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A consumer that stops early ends the op, and the op is freed.
    [Fact]
    public async Task AbandonedStreamEndsAndFreesTheOp()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var request = await ScriptAsync(
                "git.stream", "while :; do echo tick; echo beat >> beats; sleep 0.05; done", folder);

            var probe = await ReadOneItemAsync(request);
            Assert.True(await Poll(() =>
            {
                GC.Collect();
                return !probe.IsAlive;
            }), "the op is still alive");
            Assert.True(await IsSilent(Path.Combine(folder, "beats")), "the script still runs");
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    /// <summary>Leaves the stream after its first item. The op owns <c>onItem</c>, so the object lives as long as the
    /// op; a method of its own, so nothing here still refers to it.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> ReadOneItemAsync(CoreMessage request)
    {
        var probe = new object();
        await foreach (var size in NativeCore.StreamAsync<int>(request, (item, writer) =>
                       {
                           writer.TryWrite(item.Bytes.Length);
                           GC.KeepAlive(probe);
                       }, Token))
        {
            Assert.True(size > 0);
            break;
        }

        return new WeakReference(probe);
    }

    /// <summary>A request that runs the bash <paramref name="script"/> in <paramref name="folder"/> as git.</summary>
    private static async Task<CoreMessage> ScriptAsync(string name, string script, string folder) =>
        CoreMessage.Request(name, new Git(
            await Fixtures.BashAsync(), ["-c", script], folder, Fixtures.HermeticEnvironment(folder)));

    private static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    /// <summary>Nothing is written to <paramref name="path"/> for half a second.</summary>
    private static async Task<bool> IsSilent(string path)
    {
        var before = Length(path);
        await Task.Delay(TimeSpan.FromMilliseconds(500), Token);
        return Length(path) == before;
    }

    /// <summary>Waits up to 10 s.</summary>
    private static async Task<bool> Poll(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), Token);
        }

        return condition();
    }
}
