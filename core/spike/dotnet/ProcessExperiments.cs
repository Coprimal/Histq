// S5 and S6: git with a background child, stopped by a cancel or by the death of the host, with real processes.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using Histq.Core;

namespace CoreSpike;

internal static class ProcessExperiments
{
    /// <summary>Rounds with something left cost 5 s each, and 1,000 of them more than the run's time.</summary>
    private const int MostLeft = 10;

    // S5

    public static async Task<Metrics> S5Async(string mode, int count, int nativeRounds = 10)
    {
        using var folder = new TemporaryFolder();
        var git = await Git.OpenAsync(folder.Path).ConfigureAwait(false);
        var command = Stoppable(mode, git);
        // An ignored SIGINT costs 3 s a round.
        var rounds = await CancelRoundsAsync(
            mode, count, workers: mode == "interrupt-ignored" ? 50 : 1, (onStarted, onText, ct) => Core.RunAsync(
                new CoreRequest { GitStream = command }.Message(), new CoreHost { OnStarted = onStarted },
                item =>
                {
                    if (item.Decode(CoreJson.Default.OutputItem).Stdout is not null)
                        onText(Encoding.UTF8.GetString(item.Bytes));
                }, ct)).ConfigureAwait(false);
        var metrics = Summary(rounds);
        metrics["min_ms"] = rounds.Min(round => round.Ms);
        // The background children that lived on: all of them, except with kill_tree. The Mac's only.
        metrics["children_alive"] = rounds.Count(round => round.ChildLivesOn);
        if (mode != "kill_tree")
            return metrics;

        // Not judged: a few rounds of today's runner on the same command, to compare.
        return metrics.Add(await UnjudgedAsync(async () =>
        {
            var today = await CancelRoundsAsync(mode, nativeRounds, workers: 1, async (onStarted, onText, ct) =>
            {
                var runner = new GitRunner(git.Executable, process => onStarted(process.Id));
                await foreach (var line in runner.StreamAsync(command.Args, git.Cwd, git.Environment, ct: ct).ConfigureAwait(false))
                    onText(line.Text + "\n");
            }).ConfigureAwait(false);
            return Summary(today);
        }).ConfigureAwait(false));
    }

    /// <summary>What today's runner does in the same place. Its problems must not end the run of the core.</summary>
    private static async Task<Metrics> UnjudgedAsync(Func<Task<Metrics>> run)
    {
        var metrics = new Metrics();
        try
        {
            foreach (var (name, value) in await run().ConfigureAwait(false))
                metrics["native_" + name] = value;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"CoreSpike: today's runner: {error}");
            metrics["native_error"] = error.Message;
        }

        return metrics;
    }

    /// <summary>
    /// A command that says the pid of its background child ("child 124") and then waits. The child holds git's pipes
    /// open, as an ssh master does, and on the Mac would end on a SIGINT. Both end by themselves after 4 min.
    /// </summary>
    private static GitCommand Stoppable(string mode, Git git)
    {
        if (OperatingSystem.IsWindows())
        {
            // The child is a copy of the shell, whose Windows pid is not its own $$. A program the shell starts leaves
            // every job that lets it, so /usr/bin/sleep (the place of ssh) is out of reach for a job alone.
            return git.Command(
                "-c",
                "alias.wait=!( read w </proc/self/winpid; echo child $w; i=0; while [ $i -lt 240 ]; do /usr/bin/sleep 1; "
                + "i=$((i+1)); done ) & exec /usr/bin/sleep 240",
                "wait") with { ReportStart = true };
        }

        const string Child =
            """/usr/bin/perl -e '$SIG{INT} = "DEFAULT"; $| = 1; print "child $$\n"; exec "/bin/sleep", "240"' &""";
        return mode == "interrupt-ignored"
            // Git itself does not ignore it, so a shell stands in.
            ? git.Command("-c", $"trap '' INT; {Child} exec /bin/sleep 240") with
            {
                Program = "/bin/sh", StopMode = "interrupt", ReportStart = true,
            }
            : git.Command("-c", $"alias.wait=!{Child} exec /bin/sleep 240", "wait") with
            {
                StopMode = mode, ReportStart = true,
            };
    }

    /// <param name="IsLeft">On Windows any descendant of git counts, which is more than the protocol asks for:
    /// <paramref name="IsPairLeft"/> is git and its child alone.</param>
    private sealed record Round(
        bool IsHang, bool IsNativeError, bool IsLeft, bool IsPairLeft, bool ChildLivesOn, double Ms, string[] LeftNames);

    private static Metrics Summary(IReadOnlyList<Round> rounds) => new()
    {
        ["rounds"] = rounds.Count, ["hangs"] = rounds.Count(round => round.IsHang),
        ["wrong_errors"] = rounds.Count(round => !round.IsNativeError), ["left"] = rounds.Count(round => round.IsLeft),
        ["left_git_or_child"] = rounds.Count(round => round.IsPairLeft),
        ["left_names"] = string.Join(' ', rounds.SelectMany(round => round.LeftNames).Distinct().Order()),
        ["max_ms"] = rounds.Max(round => round.Ms),
    };

    /// <summary>Runs a command: tells the pid of its git before that does anything, and what it prints.</summary>
    private delegate Task Run(Action<int> onStarted, Action<string> onText, CancellationToken ct);

    private static async Task<List<Round>> CancelRoundsAsync(string mode, int count, int workers, Run run)
    {
        var started = 0;
        var rounds = new List<Round>();
        async Task WorkAsync()
        {
            while (Interlocked.Increment(ref started) <= count)
            {
                var round = await CancelRoundAsync(mode, run).ConfigureAwait(false);
                lock (rounds)
                {
                    rounds.Add(round);
                    if (rounds.Any(round => round.IsHang) || rounds.Count(round => round.IsLeft) >= MostLeft)
                        return;
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, workers).Select(_ => WorkAsync())).ConfigureAwait(false);
        return rounds;
    }

    private static async Task<Round> CancelRoundAsync(string mode, Run run)
    {
        using var watch = OperatingSystem.IsWindows() ? new JobWatch() : null;
        using var cancel = new CancellationTokenSource();
        RunningProcess? git = null;
        var output = new StringBuilder();
        var task = Task.Run(() => run(
            pid =>
            {
                Volatile.Write(ref git, RunningProcess.Find(pid));
                if (OperatingSystem.IsWindows())
                    watch!.Adopt(pid);
            },
            text =>
            {
                lock (output)
                    output.Append(text);
            },
            cancel.Token));
        RunningProcess? child = null;
        try
        {
            await Measure.WaitAsync(30, () => task.IsCompleted || Printed("child", output) is not null).ConfigureAwait(false);
            child = Printed("child", output) is { } pid ? RunningProcess.Find(pid) : null;
            var isUp = git is { } found && child is not null && !task.IsCompleted
                && (OperatingSystem.IsWindows() ? watch!.Holds(found.Pid, child.Pid) : found.Parent == Environment.ProcessId);
            if (!isUp)
            {
                cancel.Cancel();
                await Measure.WaitAsync(30, () => task.IsCompleted).ConfigureAwait(false);
                throw new HarnessException($"git and its child did not both run: \"{output}\" {task.Exception?.InnerException}");
            }

            var start = Stopwatch.GetTimestamp();
            cancel.Cancel();
            var hasEnded = await Measure.WaitAsync(30, () => task.IsCompleted).ConfigureAwait(false);
            bool IsPairThere() => git!.IsThere(asZombie: true) || (mode == "kill_tree" && child!.IsThere());
            var isGone = await Measure.WaitAsync(5, () =>
                OperatingSystem.IsWindows() ? watch!.Witness.Pids().Length == 0 : !IsPairThere()).ConfigureAwait(false);
            var ms = Measure.MsSince(start);
            string[] left = [];
            if (!isGone)
            {
                left = OperatingSystem.IsWindows() ? watch!.Names() : ["left"];
                Console.Error.WriteLine($"CoreSpike: still there after a cancel: {string.Join(", ", left)}");
            }

            return new Round(!hasEnded, task.IsCanceled, !isGone, !isGone && IsPairThere(), child!.IsThere(), ms, left);
        }
        finally
        {
            foreach (var process in new[] { child, git })
            {
                // The witness does it on Windows.
                if (!OperatingSystem.IsWindows())
                    process?.Kill();
                process?.Dispose();
            }
        }
    }

    /// <summary>The pid a process printed behind its name, once the line is whole.</summary>
    private static int? Printed(string name, StringBuilder output)
    {
        string text;
        lock (output)
            text = output.ToString();
        var lines = text.Split('\n')[..^1];
        return lines.FirstOrDefault(line => line.StartsWith(name + " ", StringComparison.Ordinal)) is { } line
            ? int.Parse(line.AsSpan(name.Length + 1).Trim(), CultureInfo.InvariantCulture) : null;
    }

    /// <summary>The job of the app around one git, and around that a job no process can leave, which tells what is left
    /// and ends it. New ones for each git: a process that is in a job can enter only an empty one, or one below its own.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class JobWatch : IDisposable
    {
        private readonly Job _app = Job.App();

        public Job Witness { get; } = Job.Witness();

        public void Adopt(int pid)
        {
            Witness.Adopt(pid);
            _app.Adopt(pid);
        }

        public bool Holds(params int[] pids) => pids.All(Witness.Pids().Contains);

        public string[] Names() => ProcessExperiments.Names(Witness);

        public void Dispose()
        {
            _app.Dispose();
            Witness.Dispose();
        }
    }

    [SupportedOSPlatform("windows")]
    private static string[] Names(Job job) => [.. job.Pids().Select(pid =>
    {
        using var process = RunningProcess.Find(pid);
        try
        {
            return process?.Name ?? "gone";
        }
        catch (InvalidOperationException)
        {
            return "gone";
        }
    })];

    // S6

    [SupportedOSPlatform("windows")]
    public static async Task<Metrics> S6Async(string mode, int count)
    {
        using var folder = new TemporaryFolder();
        // When this process is in a job of somebody else already, some of what follows can fail for that reason.
        var metrics = new Metrics { ["in_job"] = Job.IsInOne() };
        if (mode == "on-started")
            return metrics.Add(await OnStartedAsync(folder.Path, count).ConfigureAwait(false));
        metrics.Add(await KillHostAsync(Side.Rust, folder.Path).ConfigureAwait(false));
        return metrics.Add(await UnjudgedAsync(() => KillHostAsync(Side.Native, folder.Path)).ConfigureAwait(false));
    }

    /// <summary>Starts this program as the host of <see cref="HostAsync"/>, kills it alone, and counts what stays.</summary>
    [SupportedOSPlatform("windows")]
    private static async Task<Metrics> KillHostAsync(Side side, string folder)
    {
        using var witness = Job.Witness();
        using var host = Self.Start("host", "--side", side.ToString().ToLowerInvariant(), "--repo", folder);
        // The host starts nothing before it reads this line, so that all it starts is in the job.
        if (!witness.Assign(host))
            throw new HarnessException("the host ended at once");
        await host.StandardInput.WriteLineAsync("go").ConfigureAwait(false);
        await host.StandardInput.FlushAsync().ConfigureAwait(false);
        var output = new StringBuilder();
        host.OutputDataReceived += (_, line) =>
        {
            lock (output)
                output.Append(line.Data).Append('\n');
        };
        host.BeginOutputReadLine();
        await Measure.WaitAsync(30, () => host.HasExited || Printed("git", output) is not null && Printed("child", output) is not null)
            .ConfigureAwait(false);
        using var git = Printed("git", output) is { } gitPid ? RunningProcess.Find(gitPid) : null;
        using var child = Printed("child", output) is { } childPid ? RunningProcess.Find(childPid) : null;
        var held = witness.Pids();
        var hasRun = !host.HasExited && git is not null && child is not null && held.Contains(git.Pid) && held.Contains(child.Pid);
        // TerminateProcess, of this one alone.
        host.Kill();
        var isGone = await Measure.WaitAsync(5, () => witness.Pids().Length == 0).ConfigureAwait(false);
        var left = isGone ? [] : Names(witness);
        if (!isGone)
            Console.Error.WriteLine($"CoreSpike: still there after the {side} host died: {string.Join(", ", left)}");
        return new Metrics { ["git_ran"] = hasRun, ["left"] = left.Length };
    }

    /// <summary>The app that gets killed: one long git with a child, in the app's job, which only the end of this process
    /// closes.</summary>
    [SupportedOSPlatform("windows")]
    public static async Task HostAsync(Side side, string folder)
    {
        if (await Console.In.ReadLineAsync().ConfigureAwait(false) != "go")
            throw new HarnessException("no word to go");
        var git = await Git.OpenAsync(folder).ConfigureAwait(false);
        // Everything here stays in the job, since the app's lets out what a shell starts, today too: the shell and its
        // copy, which runs a new short sleep each second. For 4 min.
        var command = git.Command(
            "-c",
            "alias.wait=!( read w </proc/self/winpid; echo child $w; i=0; while [ $i -lt 240 ]; do /usr/bin/sleep 1; "
            + "i=$((i+1)); done ) & wait",
            "wait") with { ReportStart = true };
        using var job = Job.App();
        void OnStarted(int pid)
        {
            job.Adopt(pid);
            Say($"git {pid}");
        }

        if (side == Side.Rust)
        {
            // Chunk by chunk as they are: a line can be spread over two.
            using var output = Console.OpenStandardOutput();
            await Core.RunAsync(
                new CoreRequest { GitStream = command }.Message(), new CoreHost { OnStarted = OnStarted },
                item =>
                {
                    output.Write(item.Bytes);
                    output.Flush();
                }).ConfigureAwait(false);
            return;
        }

        var runner = new GitRunner(git.Executable, process =>
        {
            job.Assign(process);
            Say($"git {process.Id}");
        });
        await foreach (var line in runner.StreamAsync(command.Args, git.Cwd, git.Environment).ConfigureAwait(false))
            Say(line.Text);
    }

    private static void Say(string line)
    {
        Console.Out.WriteLine(line);
        Console.Out.Flush();
    }

    [SupportedOSPlatform("windows")]
    private static async Task<Metrics> OnStartedAsync(string folder, int count)
    {
        var git = await Git.OpenAsync(folder).ConfigureAwait(false);
        // One job for all of them, as in the app.
        using var job = Job.App();
        int reported = 0, failed = 0, earlyExits = 0;
        var isLate = false;
        var host = new CoreHost
        {
            OnStarted = pid =>
            {
                Process? early = null;
                if (isLate)
                {
                    // The core starts git suspended and waits for the answer, so a git that ends first can only be made:
                    // it is let go here, and its open handle keeps the pid from being used again.
                    early = Process.GetProcessById(pid);
                    Job.Resume(early);
                    if (!early.WaitForExit(30_000))
                        throw new HarnessException("git did not exit");
                }

                using (early)
                {
                    if (!job.Adopt(pid))
                        earlyExits++;
                    reported++;
                }
            },
        };
        var request = new CoreRequest { GitRun = git.Command("--version") with { ReportStart = true } }.Message();
        var errors = new Dictionary<string, int>();
        for (var run = 0; run < count; run++)
        {
            isLate = run % 2 == 1;
            try
            {
                var reply = await Core.RunAsync(request, host).ConfigureAwait(false);
                if (!Encoding.UTF8.GetString(reply.Bytes.Span).StartsWith("git version ", StringComparison.Ordinal))
                    throw new HarnessException("not git's version");
            }
            catch (Exception error)
            {
                failed++;
                errors[error.Message] = errors.GetValueOrDefault(error.Message) + 1;
            }
        }

        foreach (var (error, times) in errors.OrderByDescending(error => error.Value).Take(5))
            Console.Error.WriteLine($"CoreSpike: {times} times: {error}");
        return new Metrics
        {
            ["runs"] = count, ["reported"] = reported, ["failed"] = failed, ["early_exits"] = earlyExits,
        };
    }
}

/// <summary>This program, started a second time.</summary>
internal static class Self
{
    public static Process Start(params string[] arguments)
    {
        var program = Environment.ProcessPath ?? throw new HarnessException("no program");
        var info = new ProcessStartInfo(program)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        };
        // `dotnet run` and `dotnet CoreSpike.dll` have dotnet as their program or not, depending on the start.
        if (Path.GetFileNameWithoutExtension(program).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Self).Assembly.Location);
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new HarnessException("this program did not start again");
    }
}

/// <summary>An empty folder of this process, deleted at the end.</summary>
internal sealed class TemporaryFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("histq-spike-").FullName;

    public void Dispose()
    {
        try
        {
            // Git writes its objects read-only, which Windows does not delete.
            foreach (var file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(Path, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"CoreSpike: could not delete {Path}: {error.Message}");
        }
    }
}
