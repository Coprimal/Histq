// `--self-test`: the plumbing and every experiment on small inputs, without a fixture and without the network. It goes on
// after a problem, so that one run in the VM tells all of them.
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Histq.Core;

namespace CoreSpike;

internal static class SelfTest
{
    private const int CommitCount = 1300;

    private static int s_problems;

    /// <summary><paramref name="inOneProcess"/> measures both peaks in this process, which must fail: it shows that the
    /// check of the pids works.</summary>
    public static async Task<bool> RunAsync(bool inOneProcess)
    {
        using var folder = new TemporaryFolder();
        var repo = Path.Combine(folder.Path, "repo");
        await MakeRepoAsync(repo).ConfigureAwait(false);

        await PartAsync("peaks", () => CheckPeaksAsync(repo, inOneProcess)).ConfigureAwait(false);
        await PartAsync("library", () =>
        {
            CheckLibrary();
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        await PartAsync("git", () => CheckGitAsync(repo)).ConfigureAwait(false);
        await PartAsync("log", () => CheckLogAsync(repo)).ConfigureAwait(false);
        await PartAsync("S8 and S11", () =>
        {
            CheckCalls(folder.Path);
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        await PartAsync("S7", CheckNetworkAsync).ConfigureAwait(false);
        await PartAsync("S5", CheckCancelAsync).ConfigureAwait(false);
        await PartAsync("S6", CheckHostAsync).ConfigureAwait(false);

        await Measure.WaitAsync(5, () => Ledger.Alive == 0).ConfigureAwait(false);
        Check(Ledger.Alive == 0, "nothing of the core is left");
        Say(s_problems == 0 ? "self-test passed" : $"self-test FAILED: {s_problems} problems");
        return s_problems == 0;
    }

    private static async Task PartAsync(string name, Func<Task> body)
    {
        try
        {
            await body().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Check(false, $"{name}: {error}");
        }
    }

    private static void Check(bool isTrue, string what)
    {
        if (!isTrue)
            s_problems++;
        Say($"{(isTrue ? "ok  " : "FAIL")}  {what}");
    }

    private static void Say(string line) => Console.Out.WriteLine(line);

    // Peaks

    /// <summary>S3 has no C# side, so this looks at the peak that S10 reports beside its times.</summary>
    private static async Task CheckPeaksAsync(string repo, bool inOneProcess)
    {
        var answers = new List<JsonNode>();
        foreach (var side in new[] { Side.Rust, Side.Native })
        {
            var line = inOneProcess
                ? Encoding.UTF8.GetString(
                    Program.Report("S10", side, "stream", await LogExperiments.S10Async(side, repo).ConfigureAwait(false)))
                : await RunSelfAsync(
                    "run", "S10", "--side", side.ToString().ToLowerInvariant(), "--mode", "stream", "--repo", repo).ConfigureAwait(false);
            answers.Add(JsonNode.Parse(line)!);
        }

        var metrics = answers.Select(answer => answer["metrics"]!).ToList();
        Check(metrics.All(run => (int)run["lines"]! == CommitCount), $"S10: {CommitCount} commits on both sides");
        Check((string)metrics[0]["result_hash"]! == (string)metrics[1]["result_hash"]!, "S10: the same commits on both sides");
        Check(metrics.All(run => (double)run["peak_mb"]! > 1), "both sides have a peak");
        var pids = answers.Select(answer => (int)answer["pid"]!).ToList();
        Check(pids[0] != pids[1], $"the peaks come from two processes, pids {pids[0]} and {pids[1]}");
    }

    /// <summary>The last line another process of this program prints.</summary>
    private static async Task<string> RunSelfAsync(params string[] arguments)
    {
        using var process = Self.Start(arguments);
        process.StandardInput.Close();
        var output = await process.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await process.WaitForExitAsync().ConfigureAwait(false);
        return process.ExitCode == 0
            ? output.TrimEnd().Split('\n')[^1]
            : throw new HarnessException($"{string.Join(' ', arguments)} exited with {process.ExitCode}");
    }

    // Bridge

    private static unsafe void CheckLibrary([CallerFilePath] string source = "")
    {
        var info = Path.Combine(Path.GetDirectoryName(source) ?? "", "../../out/spike/host/build-info.txt");
        var loaded = Core.BuildHash();
        if (File.Exists(info))
        {
            var built = File.ReadLines(info).First(line => line.StartsWith("hash=", StringComparison.Ordinal))[5..];
            Check(built == loaded, $"the newest library is loaded, {loaded}");
        }
        else
        {
            Say($"skip  whether the newest library is loaded: not on the machine that built it, {loaded}");
        }

        Check(
            sizeof(HcMessage) == 32 && sizeof(HcLogWindow) == 24 && sizeof(HcLogRow) == 112 && sizeof(HcLogSegment) == 16
            && Marshal.OffsetOf<HcLogRow>(nameof(HcLogRow.Lane)) == 96, "the structs are as large as the header says");

        const string Text = "Xin chào 👋\n\"quoted\"";
        var bytes = Enumerable.Range(0, 256).Select(value => (byte)value).ToArray();
        var request = CallExperiments.Request(Text, bytes);
        var reply = Core.Call(request.Json.Span, request.Bytes.Span, view =>
            new CoreMessage(view.Json.ToArray(), view.Bytes.ToArray()));
        Check(reply.Decode(CoreJson.Default.Echo).Text == Text && reply.Bytes.Span.SequenceEqual(bytes), "echo with text and bytes");
        var kind = "";
        try
        {
            Core.Call("""{"no.such.call":1}"""u8, [], _ => 0);
        }
        catch (CoreException error)
        {
            kind = error.Kind;
        }

        Check(kind == "invalid_message", "an unknown call fails");
    }

    private static async Task CheckGitAsync(string repo)
    {
        var git = await Git.OpenAsync(repo).ConfigureAwait(false);
        CoreMessage Run(params string[] args) => new CoreRequest { GitRun = git.Command(args) }.Message();
        var head = await Core.RunAsync(Run("rev-parse", "HEAD")).ConfigureAwait(false);
        var native = await git.Runner.RunAsync(["rev-parse", "HEAD"], git.Cwd, git.Environment).ConfigureAwait(false);
        Check(head.Bytes.Span.SequenceEqual(native.Stdout) && head.Bytes.Length == 41, "git.run gives git's output");
        var kind = "";
        try
        {
            await Core.RunAsync(Run("rev-parse", "--verify", "nothing")).ConfigureAwait(false);
        }
        catch (CoreException error)
        {
            kind = error.Kind;
        }

        Check(kind == "git_failed", "a failed git is an error");

        // A callback of the host that throws ends the op, not the process.
        var throwing = new CoreHost { OnStarted = _ => throw new InvalidOperationException("no") };
        var refused = new CoreRequest { GitRun = git.Command("--version") with { ReportStart = true } }.Message();
        var hasFailed = false;
        try
        {
            await Core.RunAsync(refused, throwing).ConfigureAwait(false);
        }
        catch (CoreException)
        {
            hasFailed = true;
        }

        Check(hasFailed, "a host that refuses the git is an error");
        var isOwnError = false;
        try
        {
            await Core.RunAsync(
                new CoreRequest { GitStream = git.Command("log") }.Message(),
                onItem: _ => throw new InvalidOperationException("no")).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            isOwnError = true;
        }

        Check(isOwnError, "an item the host cannot read ends the op with the host's error");

        // Cancelled at every stage of the start, also before the op has an id.
        var others = 0;
        for (var round = 0; round < 200; round++)
        {
            using var cancel = new CancellationTokenSource();
            var task = Task.Run(() => Core.RunAsync(Run("log", "--all"), ct: cancel.Token));
            if (round % 4 > 0)
                await Task.Delay(TimeSpan.FromMicroseconds(round * 20)).ConfigureAwait(false);
            cancel.Cancel();
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                if (error is not OperationCanceledException)
                    others++;
            }
        }

        Check(others == 0, "200 cancels around the start of an op: no other error, no hang");

        // A consumer that leaves the loop.
        var stopped = Volatile.Read(ref Ledger.CancelledOps);
        var yes = OperatingSystem.IsWindows() ? "while :; do echo y; done" : "/usr/bin/yes";
        var endless = new CoreRequest { GitStream = git.Command("-c", $"alias.endless=!{yes}", "endless") }.Message();
        await foreach (var _ in Core.StreamAsync<int>(endless, (item, writer) => writer.TryWrite(item.Bytes.Length)).ConfigureAwait(false))
            break;
        Check(
            await Measure.WaitAsync(5, () => Volatile.Read(ref Ledger.CancelledOps) > stopped).ConfigureAwait(false),
            "leaving a stream's loop cancels its op");
    }

    // Experiments

    private static void CheckSame(string name, Metrics rust, Metrics native, params string[] keys)
    {
        foreach (var key in keys)
            Check(rust.Text(key) == native.Text(key), $"{name}: the same {key} on both sides");
    }

    private static async Task CheckLogAsync(string repo)
    {
        var finished = await LogExperiments.S4Async("finished", repo, 500, 60).ConfigureAwait(false);
        Check(finished.Int("reads") == 500 && finished.Int("window_rows") == 60, "S4: 500 windows of 60 rows");
        // So small a log can be complete before the first read.
        var streaming = await LogExperiments.S4Async("streaming", repo, 500, 60).ConfigureAwait(false);
        Check(streaming.Int("first_page_changes") == 0 && streaming.Int("first_page_rows") == 500, "S4: the first page never changes");

        // The rows of the core are the rows of today's reader and layout.
        var git = await Git.OpenAsync(repo).ConfigureAwait(false);
        var versions = new List<LogVersion>();
        await foreach (var version in LogExperiments.StoreLog(git).ConfigureAwait(false))
            versions.Add(version);
        Check(Volatile.Read(ref Ledger.Handles) == versions.Count && versions.Count == 2, "the leak check sees a handle that is held");
        var layout = new GraphLayout(coloring: GraphLayout.Coloring.Branch);
        var native = new Proof();
        await foreach (var page in LogReader.PagesAsync(git.Runner, git.Cwd, git.Environment, order: LogReader.Order.Date).ConfigureAwait(false))
        {
            foreach (var (commit, row) in page.Zip(layout.Append(page)))
                native.Add(commit, row);
        }

        var rust = new Proof();
        var window = new WindowReader().Read(versions[^1], 0, versions[^1].Total);
        foreach (var (commit, row) in window.Commits.Zip(window.Rows))
            rust.Add(commit, row);
        Check(window.Rows.Length == CommitCount && rust.Hex() == native.Hex(), "S4: the rows are those of today's reader and layout");
        foreach (var version in versions)
            version.Handle.Dispose();
    }

    private static void CheckCalls(string folder)
    {
        var file = Path.Combine(folder, "Test.swift");
        const string Source =
            """""
            /* open /* nested
            still */ one deep
            */ import Foundation // done
            let text = """
                multi "line" \(1 + 2) chào 👋
                """ + "end"
            @MainActor struct Greeter<T: Sendable> { var x = 0xFF_u8, y = 1.5e3 }
            #if DEBUG

            """"";
        var source = Source.ReplaceLineEndings("\n");
        File.WriteAllText(file, source.ReplaceLineEndings("\r\n") + source + source);
        CheckSame("S8", CallExperiments.S8(Side.Rust, file), CallExperiments.S8(Side.Native, file), "result_hash");
        var echo = CallExperiments.S11(100, 200);
        Check(echo.Int("calls") == 100 && echo.Int("message_bytes") == 200, "S11: 100 echo calls of 200 bytes");
    }

    private static async Task CheckNetworkAsync()
    {
        foreach (var (mode, requests) in new[] { ("pulls", 3), ("stream-cancel", 1) })
        {
            var rust = await NetworkExperiment.S7Async(Side.Rust, mode, 1).ConfigureAwait(false);
            var native = await NetworkExperiment.S7Async(Side.Native, mode, 1).ConfigureAwait(false);
            CheckSame($"S7 {mode}", rust, native, "result_hash", "requests_hash");
            Metrics[] both = [rust, native];
            Check(both.All(side => side.Int("requests") == requests), $"S7 {mode}: {requests} requests");
            Check(both.All(side => side.Int("leaked") == 0), $"S7 {mode}: nothing left");
            if (mode == "pulls")
            {
                Check(both.All(side => side.Int("pulls") == 300), "S7 pulls: 300 pull requests");
                continue;
            }

            foreach (var key in new[] { "native_cancel", "stream_stopped" })
                Check(both.All(side => side.Flag(key)), $"S7 {mode}: {key} on both sides");
        }

        var tokens = await NetworkExperiment.S7Async(Side.Rust, "tokens", 100).ConfigureAwait(false);
        Check(tokens.Int("token_callbacks") == 100 && tokens.Int("leaked") == 0, "S7 tokens: 100 callbacks");
    }

    private static async Task CheckCancelAsync()
    {
        foreach (var (mode, count) in new[] { ("interrupt", 5), ("interrupt-ignored", 2), ("kill_tree", 5) })
        {
            if (OperatingSystem.IsWindows() && mode != "kill_tree")
            {
                Say($"skip  S5 {mode}: Windows has no SIGINT for a child");
                continue;
            }

            var metrics = await ProcessExperiments.S5Async(mode, count, nativeRounds: 2).ConfigureAwait(false);
            var isClean = metrics.Int("rounds") == count && metrics.Int("hangs") == 0 && metrics.Int("wrong_errors") == 0
                && metrics.Int("left") == 0;
            var children = mode == "kill_tree" ? 0 : count;
            Check(
                isClean && metrics.Int("children_alive") == children,
                $"S5 {mode}: {count} cancels, {children} background children live on {metrics.Text("left_names")}");
            if (mode == "kill_tree")
                Check(IsZero(metrics, "native_left"), "S5 kill_tree: today's runner too");
        }
    }

    /// <summary>False when today's runner had an error instead.</summary>
    private static bool IsZero(Metrics metrics, string name) => metrics.TryGetValue(name, out var value) && value is 0;

    private static async Task CheckHostAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            Say("skip  S6: Job Objects are Windows' own");
            return;
        }

        var killed = await ProcessExperiments.S6Async("host-killed", 1).ConfigureAwait(false);
        Check(killed.Flag("git_ran") && killed.Int("left") == 0, "S6 host-killed: no git is left");
        Check(IsZero(killed, "native_left"), "S6 host-killed: today's runner too");
        var started = await ProcessExperiments.S6Async("on-started", 10).ConfigureAwait(false);
        Check(
            started.Int("reported") == 10 && started.Int("failed") == 0 && started.Int("early_exits") == 5,
            "S6 on-started: 10 runs, 5 looked up too late");
    }

    // A small repository

    /// <summary>Five lines of history with merges, equal dates, long and short names in several scripts, and awkward
    /// messages.</summary>
    private static async Task MakeRepoAsync(string path)
    {
        var git = (await GitExecutable.ResolveAsync().ConfigureAwait(false)).ExecutablePath;
        var runner = new GitRunner(git);
        var environment = new Dictionary<string, string>(GitInvocation.BaseEnvironment(gitExecutable: git), GitRunner.EnvironmentKeyComparer)
        {
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            ["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null",
        };
        var input = new StringBuilder();
        var tips = new int?[5];
        string[] names = ["Ann", "Nguyễn Văn A", "A name of more than fifteen bytes", "山田太郎"];
        for (var mark = 1; mark <= CommitCount; mark++)
        {
            var line = mark * mark % 5;
            var time = 1_700_000_000 + mark / 3 * 60;
            var message = (mark % 6) switch
            {
                0 => $"Subject {mark}\n\nA body\nof two lines\n\n",
                1 => "Tab\t and \u001F separator 👋",
                2 => "",
                _ => $"Commit {mark}",
            };
            input.Append(CultureInfo.InvariantCulture, $"commit refs/heads/line{line}\nmark :{mark}\n");
            input.Append(CultureInfo.InvariantCulture, $"author {names[mark % 4]} <a{mark % 3}@example.com> {time - 30} +0100\n");
            input.Append(CultureInfo.InvariantCulture, $"committer Committer {mark % 2} of this repository <c@example.com> {time} +0000\n");
            input.Append(CultureInfo.InvariantCulture, $"data {Encoding.UTF8.GetByteCount(message)}\n{message}\n");
            if (tips[line] is { } tip)
            {
                input.Append(CultureInfo.InvariantCulture, $"from :{tip}\n");
                foreach (var (every, distance) in new[] { (7, 1), (70, 3) })
                {
                    if (mark % every == 0 && tips[(line + distance) % 5] is { } other)
                        input.Append(CultureInfo.InvariantCulture, $"merge :{other}\n");
                }
            }

            input.Append('\n');
            tips[line] = mark;
        }

        await runner.RunAsync(["init", "-q", "-b", "line1", path], Path.GetDirectoryName(path)!, environment).ConfigureAwait(false);
        await runner.RunAsync(["fast-import", "--quiet"], path, environment, Encoding.UTF8.GetBytes(input.ToString())).ConfigureAwait(false);
    }
}
