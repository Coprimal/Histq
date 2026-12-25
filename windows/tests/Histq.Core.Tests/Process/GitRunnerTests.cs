// Key feature tests for the process layer: a failing git command surfaces its exit code and stderr tail, allowed exit
// codes and stdin reach the caller, a capped run fails once git writes more stdout than its cap, cancelling a stream
// really stops the child process and its children, a stream cuts an over-long line (yielded before EOF) and resumes at
// the next one, NUL-split output keeps non-ASCII text, a timeout kills git, writes run one at a time in call order,
// GitExecutable rejects a git older than 2.36 while accepting 2.36 itself, and the stderr of a failed ssh or https
// login and of a refused host key maps to Auth and HostKey. Every command that ran is reported once, no URL's userinfo
// leaves with stderr, the hook for a started git may fail, and a write cancelled in the lane blocks nobody. Fake gits
// are bash scripts (`bash -c`), so the same tests run on the Mac and on Windows.
using System.Collections.Concurrent;
using System.Diagnostics;

namespace Histq.Core.Tests;

public sealed class GitRunnerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A failing command throws GitError with its exit code and stderr tail.
    [Fact]
    public async Task FailingCommandReportsExitCodeAndStderrTail()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var work = Path.Combine(folder, "not-a-repo");
            Directory.CreateDirectory(work);
            var env = Fixtures.HermeticEnvironment(folder);
            // Never discover a repo above the temp folder, whatever the machine's temp path is inside.
            env["GIT_CEILING_DIRECTORIES"] = folder;

            var runner = new GitRunner(await Fixtures.GitAsync());
            var error = await Assert.ThrowsAsync<GitError>(() =>
                runner.RunAsync(["rev-parse", "--git-dir"], work, env, timeout: TimeSpan.FromSeconds(30), ct: Token));
            Assert.Equal(128, error.ExitCode);
            Assert.Contains("not a git repository", error.StderrTail, StringComparison.Ordinal);
            Assert.Equal(GitError.Other(128, error.StderrTail), error);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // An allowed non-zero exit code is a result, not an error.
    [Fact]
    public async Task AllowedExitCodeIsAResult()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var env = Fixtures.HermeticEnvironment(folder);
            var runner = new GitRunner(await Fixtures.GitAsync());
            string[] args = ["config", "--get", "histq.no-such-key"];

            var result = await runner.RunAsync(args, folder, env, allowedExitCodes: [0, 1], ct: Token);
            Assert.Equal(1, result.ExitCode);
            Assert.Empty(result.Stdout);

            var error = await Assert.ThrowsAsync<GitError>(() => runner.RunAsync(args, folder, env, ct: Token));
            Assert.Equal(1, error.ExitCode);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A capped run keeps at most that many stdout bytes: git writing more is killed and fails the run.
    [Fact]
    public async Task StdoutOverItsCapFailsTheRun()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var env = Fixtures.HermeticEnvironment(folder);
            var runner = new GitRunner(await Fixtures.GitAsync());

            var error = await Assert.ThrowsAsync<GitError>(() =>
                runner.RunAsync(["--version"], folder, env, maxStdoutBytes: 4, ct: Token));
            Assert.Equal(GitErrorKind.Other, error.Kind);
            Assert.Contains("more than 4 bytes", error.StderrTail, StringComparison.Ordinal);

            var result = await runner.RunAsync(["--version"], folder, env, maxStdoutBytes: 4096, ct: Token);
            Assert.StartsWith("git version", result.Text, StringComparison.Ordinal);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // Stdin reaches git (in a copy of the fixture repos).
    [Fact]
    public async Task StdinReachesGit()
    {
        using var copy = await Fixtures.CopyAsync();
        var repo = copy.Repo("graph");
        var content = "stdin from Histq\n"u8.ToArray();

        var hash = await copy.GitAsync(["hash-object", "-w", "--stdin"], repo, content, Token);
        Assert.Matches("^[0-9a-f]{40}$", hash);
        Assert.Equal("stdin from Histq", await copy.GitAsync(["cat-file", "-p", hash], repo, ct: Token));
    }

    // Cancelling the stream's consumer kills the child process and its children (the whole tree).
    [Fact]
    public async Task CancellingStreamTerminatesChild()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            // The child prints forever; its background subshell (a grandchild) appends to a heartbeat file.
            var heartbeat = Path.Combine(folder, "heartbeat");
            const string script = """
                ( while :; do echo beat >> "$1"; sleep 0.1; done ) &
                while :; do echo tick; done
                """;
            var env = Fixtures.HermeticEnvironment(folder);
            var childId = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new GitRunner(await Fixtures.BashAsync(), process => childId.TrySetResult(process.Id));
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var consumer = Task.Run(async () =>
            {
                await foreach (var _ in runner.StreamAsync(
                                   ["-c", script, "sh", Fixtures.ShellPath(heartbeat)], folder, env, ct: cancel.Token))
                {
                    ready.TrySetResult();
                }
            }, Token);

            await ready.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
            var child = await childId.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.True(IsRunning(child), "the child runs before the cancel");
            Assert.True(await Poll(TimeSpan.FromSeconds(5), () => Task.FromResult(Length(heartbeat) > 0)),
                "the grandchild never wrote its heartbeat");

            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consumer);
            Assert.True(await Poll(TimeSpan.FromSeconds(5), () => Task.FromResult(!IsRunning(child))),
                "the child process is still running 5 s after the cancel");
            Assert.True(await Poll(TimeSpan.FromSeconds(5), async () =>
            {
                var before = Length(heartbeat);
                await Task.Delay(TimeSpan.FromMilliseconds(500), Token);
                return Length(heartbeat) == before;
            }), "the grandchild still writes its heartbeat 5 s after the cancel");
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A stream cuts a stdout line at maxLineBytes, drops its rest and resumes at the next line.
    [Fact]
    public async Task StreamCutsLongLineAndResumes()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            const string script = """
                head -c 1000000 /dev/zero | tr '\0' q
                printf '\nshort\n'
                """;
            var env = Fixtures.HermeticEnvironment(folder);

            var lines = new List<GitRunner.Line>();
            await foreach (var line in new GitRunner(await Fixtures.BashAsync()).StreamAsync(
                               ["-c", script], folder, env, timeout: TimeSpan.FromSeconds(30), maxLineBytes: 4_096,
                               ct: Token))
            {
                if (line.Source == GitRunner.LineSource.Stdout)
                {
                    lines.Add(line);
                }
            }

            Assert.Equal(2, lines.Count);
            Assert.True(lines[0].Truncated);
            Assert.Equal(new string('q', 4_096), lines[0].Text);
            Assert.Equal("short", lines[1].Text);
            Assert.False(lines[1].Truncated);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A cut line is yielded while git is still writing it, before any delimiter or EOF.
    [Fact]
    public async Task StreamYieldsCutLineBeforeEOF()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            // Shell builtins only: one endless line.
            const string script = "while :; do printf 'qqqqqqqqqqqqqqqq'; done";
            var env = Fixtures.HermeticEnvironment(folder);

            GitRunner.Line? first = null;
            await foreach (var line in new GitRunner(await Fixtures.BashAsync()).StreamAsync(
                               ["-c", script], folder, env, timeout: TimeSpan.FromSeconds(30), maxLineBytes: 4_096,
                               ct: Token))
            {
                first = line;
                break;
            }

            Assert.NotNull(first);
            Assert.Equal(GitRunner.LineSource.Stdout, first.Value.Source);
            Assert.True(first.Value.Truncated);
            Assert.Equal(4_096, first.Value.Text.Length);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A NUL-delimited stream (-z output) splits on NUL only and decodes each entry as UTF-8.
    [Fact]
    public async Task StreamSplitsOnNulAndKeepsNonAsciiText()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            // ASCII-only script: "a\nb", "café", "日本/ü.txt" as UTF-8 octal escapes.
            const string script = @"printf 'a\nb\0caf\303\251\0\346\227\245\346\234\254/\303\274.txt\0'";
            var env = Fixtures.HermeticEnvironment(folder);

            var lines = new List<string>();
            await foreach (var line in new GitRunner(await Fixtures.BashAsync()).StreamAsync(
                               ["-c", script], folder, env, timeout: TimeSpan.FromSeconds(30), delimiter: 0, ct: Token))
            {
                lines.Add(line.Text);
            }

            Assert.Equal(["a\nb", "café", "日本/ü.txt"], lines);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A command that runs past its timeout is killed and fails with GitError.Timeout.
    [Fact]
    public async Task TimeoutKillsTheCommand()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var env = Fixtures.HermeticEnvironment(folder);
            var runner = new GitRunner(await Fixtures.BashAsync());
            var clock = Stopwatch.StartNew();

            var error = await Assert.ThrowsAsync<GitError>(() =>
                runner.RunAsync(["-c", "sleep 30"], folder, env, timeout: TimeSpan.FromMilliseconds(300), ct: Token));
            Assert.Equal(GitErrorKind.Timeout, error.Kind);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // Writes run one at a time in call order, and a failing one does not block the lane.
    [Fact]
    public async Task MutateRunsWritesInCallOrder()
    {
        var runner = new GitRunner(Fixtures.NullDevice);
        var order = new ConcurrentQueue<string>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = runner.MutateAsync(async _ =>
        {
            order.Enqueue("first start");
            await gate.Task;
            order.Enqueue("first end");
            throw new InvalidOperationException("first failed");
        }, Token);
        var second = runner.MutateAsync(async _ =>
        {
            order.Enqueue("second");
            await Task.Yield();
            return 2;
        }, Token);
        var third = runner.MutateAsync(_ =>
        {
            order.Enqueue("third");
            return Task.CompletedTask;
        }, Token);

        await Task.Delay(TimeSpan.FromMilliseconds(100), Token);
        Assert.Equal(["first start"], order);
        gate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        Assert.Equal(2, await second);
        await third;
        Assert.Equal(["first start", "first end", "second", "third"], order);
    }

    // Queued writes run in call order; one cancelled while it waits throws at once, never runs and blocks nobody.
    [Fact]
    public async Task ACancelledWriteLeavesTheLane()
    {
        var runner = new GitRunner(Fixtures.NullDevice);
        var ran = new ConcurrentQueue<int>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = new CancellationTokenSource();
        var writes = Enumerable.Range(0, 40).Select(index => runner.MutateAsync(async ct =>
        {
            Assert.Equal(index == 20, ct == cancel.Token);
            if (index == 0)
                await gate.Task;
            ran.Enqueue(index);
        }, index == 20 ? cancel.Token : Token)).ToArray();

        await cancel.CancelAsync();
        // The first write still holds the lane, so this does not wait for it.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => writes[20].WaitAsync(Limit, Token));
        Assert.Empty(ran);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.MutateAsync(_ => Task.CompletedTask, cancel.Token));
        gate.SetResult();
        await Task.WhenAll(writes.Where((_, index) => index != 20)).WaitAsync(Limit, Token);
        Assert.Equal(Enumerable.Range(0, 40).Where(index => index != 20), ran);
    }

    // A cancel that comes together with the turn: the write ran or was cancelled, never both, and the next one runs.
    [Fact]
    public async Task ACancelThatRacesTheTurnBlocksNobody()
    {
        var runner = new GitRunner(Fixtures.NullDevice);
        for (var round = 0; round < 300; round++)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var cancel = new CancellationTokenSource();
            var active = 0;
            var ran = false;
            var first = runner.MutateAsync(async _ =>
            {
                Interlocked.Increment(ref active);
                await gate.Task;
                Interlocked.Decrement(ref active);
            }, Token);
            var second = runner.MutateAsync(_ =>
            {
                ran = true;
                Assert.Equal(1, Interlocked.Increment(ref active));
                Interlocked.Decrement(ref active);
                return Task.CompletedTask;
            }, cancel.Token);
            var third = runner.MutateAsync(_ =>
            {
                Assert.Equal(1, Interlocked.Increment(ref active));
                Interlocked.Decrement(ref active);
                return Task.CompletedTask;
            }, Token);

            // Both orders come up when the cancel waits a little longer every round.
            var delay = round * 5;
            await Task.WhenAll(Task.Run(gate.SetResult, Token), Task.Run(() =>
            {
                Thread.SpinWait(delay);
                cancel.Cancel();
            }, Token));
            await first.WaitAsync(Limit, Token);
            await third.WaitAsync(Limit, Token);
            await Task.WhenAny(second);
            Assert.Equal(ran ? TaskStatus.RanToCompletion : TaskStatus.Canceled, second.Status);
        }
    }

    // Every git that ran is reported once, however it ended, with nothing but its verb; a stream left early too.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryFinishedCommandIsReported(bool stream)
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var reports = new ConcurrentQueue<(string Verb, int ExitCode, int? Signal)>();
            using var observation = Fixtures.ObserveProcesses(
                Path.GetFileName(folder), (verb, exitCode, signal) => reports.Enqueue((verb, exitCode, signal)));
            var runner = new GitRunner(await Fixtures.BashAsync());
            var env = Fixtures.HermeticEnvironment(folder);
            const string endless = "while :; do echo tick; echo beat >> beats; sleep 0.05; done";
            // What a killed git ends with.
            var killed = OperatingSystem.IsWindows() ? 1 : 137;

            async Task RunAsync(string script, TimeSpan? timeout, CancellationToken ct)
            {
                // bash takes "status" for its own name.
                string[] args = ["-c", script, "status", "s3cret"];
                if (!stream)
                {
                    await runner.RunAsync(args, folder, env, timeout: timeout, ct: ct);
                    return;
                }

                await foreach (var _ in runner.StreamAsync(args, folder, env, timeout: timeout, ct: ct))
                {
                }
            }

            async Task ExpectReportAsync(int exitCode)
            {
                // Before the command ends for its caller, but a cancelled stream does not wait for git.
                Assert.True(await Poll(TimeSpan.FromSeconds(10), () => Task.FromResult(!reports.IsEmpty)), "no report");
                Assert.Equal([("status", exitCode, null)], reports);
                reports.Clear();
            }

            await RunAsync("echo out", null, Token);
            Assert.Single(reports);
            await ExpectReportAsync(0);
            var failed = await Assert.ThrowsAsync<GitError>(() => RunAsync("exit 3", null, Token));
            Assert.Equal(GitError.Other(3, ""), failed);
            Assert.Single(reports);
            await ExpectReportAsync(3);
            var late = await Assert.ThrowsAsync<GitError>(
                () => RunAsync(endless, TimeSpan.FromMilliseconds(300), Token));
            Assert.Equal(GitErrorKind.Timeout, late.Kind);
            Assert.Single(reports);
            await ExpectReportAsync(killed);

            var beats = Path.Combine(folder, "beats");
            File.Delete(beats);
            using var cancel = new CancellationTokenSource();
            var run = RunAsync(endless, null, cancel.Token);
            Assert.True(await Poll(TimeSpan.FromSeconds(10), () => Task.FromResult(Length(beats) > 0)), "git did not start");
            Assert.Empty(reports);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            await ExpectReportAsync(killed);

            if (stream)
            {
                await foreach (var _ in runner.StreamAsync(["-c", endless, "status"], folder, env, ct: Token))
                {
                    break;
                }

                await ExpectReportAsync(killed);
            }
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A git that ends before the hook looks at it counts as started.
    [Fact]
    public async Task AGitThatExitsAtOnceCountsAsStarted()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var env = Fixtures.HermeticEnvironment(folder);
            var started = 0;
            var runner = new GitRunner(await Fixtures.BashAsync(), process =>
            {
                Assert.True(process.Id > 0);
                // Off Windows, where git waits for this hook, it has exited afterwards.
                Thread.Sleep(started++ % 2 * 100);
            });
            for (var i = 0; i < 20; i++)
            {
                var result = await runner.RunAsync(["-c", "echo out"], folder, env, timeout: Limit, ct: Token);
                Assert.Equal("out\n", result.Text);
            }

            Assert.Equal(20, started);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // When the hook throws, git and its children are killed, and the error has the hook's message.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AThrowingStartedHookKillsGit(bool stream)
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var env = Fixtures.HermeticEnvironment(folder);
            var beats = Path.Combine(folder, "beats");
            var child = 0;
            var runner = new GitRunner(await Fixtures.BashAsync(), process =>
            {
                child = process.Id;
                if (!OperatingSystem.IsWindows())
                    Assert.True(SpinWait.SpinUntil(() => Length(beats) > 0, Limit), "the grandchild did not start");
                throw new InvalidOperationException("The job is full.");
            });
            string[] args = ["-c", "( while :; do echo beat >> beats; sleep 0.05; done ) & wait"];

            var error = await Assert.ThrowsAsync<GitError>(async () =>
            {
                if (!stream)
                {
                    await runner.RunAsync(args, folder, env, ct: Token).WaitAsync(Limit, Token);
                    return;
                }

                await foreach (var _ in runner.StreamAsync(args, folder, env, ct: Token))
                {
                }
            });

            Assert.Equal(GitError.LaunchFailed("The job is full."), error);
            Assert.True(child > 0);
            Assert.False(IsRunning(child), "git still runs");
            var before = Length(beats);
            await Task.Delay(TimeSpan.FromMilliseconds(500), Token);
            Assert.Equal(before, Length(beats));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // The stderr tail of an error and of a result has no user part of a URL and no token.
    [Fact]
    public async Task StderrTailHidesCredentials()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            const string script = "echo \"fatal: 'https://ann:s3cret@example.com/a.git/' ghp_0123456789abcdefghij\" >&2; exit $1";
            var env = Fixtures.HermeticEnvironment(folder);
            var runner = new GitRunner(await Fixtures.BashAsync());

            var error = await Assert.ThrowsAsync<GitError>(
                () => runner.RunAsync(["-c", script, "sh", "1"], folder, env, ct: Token));
            var result = await runner.RunAsync(["-c", script, "sh", "0"], folder, env, ct: Token);
            foreach (var tail in new[] { error.StderrTail, result.StderrTail })
            {
                Assert.Equal("fatal: 'https://example.com/a.git/' ghp_[redacted]\n", tail);
            }
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // A git that cannot be started is LaunchFailed, whose text names no argument and no value of the environment.
    [Fact]
    public async Task ALaunchFailureNamesNoSecret()
    {
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var env = new Dictionary<string, string>(Fixtures.HermeticEnvironment(folder), StringComparer.Ordinal)
            {
                ["TOKEN"] = "s3cret",
            };
            async Task ExpectAsync(string executable, string cwd, string message)
            {
                var error = await Assert.ThrowsAsync<GitError>(
                    () => new GitRunner(executable).RunAsync(["s3cret"], cwd, env, ct: Token));
                Assert.Equal(GitErrorKind.LaunchFailed, error.Kind);
                Assert.Contains(message, error.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("s3cret", error.ToString(), StringComparison.Ordinal);
            }

            await ExpectAsync("git", folder, "git is not an absolute path");
            await ExpectAsync(Path.Combine(folder, "no-git"), folder, "could not be run");
            await ExpectAsync(await Fixtures.BashAsync(), Path.Combine(folder, "no-folder"), "could not be run");
            if (OperatingSystem.IsWindows())
            {
                env["Token"] = "s3cret";
                await ExpectAsync(await Fixtures.BashAsync(), folder, "twice (keys differ only in case)");
            }
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // GitExecutable rejects git 2.35.1 as too old and accepts git 2.36.0.
    [Fact]
    public async Task ExecutableEnforcesMinimumVersion()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Fake gits are shell scripts, which Windows cannot run as git.exe.");
        var folder = Fixtures.MakeTempDirectory();
        try
        {
            var old = Path.Combine(folder, "old", "git");
            var current = Path.Combine(folder, "current", "git");
            Fixtures.WriteScript("echo 'git version 2.35.1'", old);
            Fixtures.WriteScript("echo 'git version 2.36.0'", current);

            var error = await Assert.ThrowsAsync<GitExecutableError>(() =>
                GitExecutable.ResolveAsync(overridePath: old, ct: Token));
            Assert.Equal(GitExecutableError.TooOld(new GitVersion(2, 35, 1)), error);
            var accepted = await GitExecutable.ResolveAsync(overridePath: current, ct: Token);
            Assert.Equal(new GitVersion(2, 36, 0), accepted.Version);
            Assert.Equal(current, accepted.ExecutablePath);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // Failed logins: ssh's refused key, an https remote that needs a user (git never prompts), a refused password.
    public static TheoryData<string> AuthStderr => new()
    {
        "git@github.com: Permission denied (publickey).\r\nfatal: Could not read from remote repository.\n\n"
        + "Please make sure you have the correct access rights\nand the repository exists.\n",
        "fatal: could not read Username for 'https://x': terminal prompts disabled\n",
        "fatal: could not read Password for 'https://user@x': terminal prompts disabled\n",
        "remote: Invalid username or password.\nfatal: Authentication failed for 'https://x/repo.git/'\n",
        "fatal: unable to get password from user\n",
    };

    // A failed login is Auth.
    [Theory]
    [MemberData(nameof(AuthStderr))]
    public void AuthStderrIsAuth(string stderr) =>
        Assert.Equal(GitErrorKind.Auth, GitError.Classify(128, stderr, "").Kind);

    // A host key ssh refuses: unknown under BatchMode, changed, or of no type both sides offer.
    public static TheoryData<string> HostKeyStderr => new()
    {
        "Host key verification failed.\r\nfatal: Could not read from remote repository.\n\n"
        + "Please make sure you have the correct access rights\nand the repository exists.\n",
        "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\r\n"
        + "@    WARNING: REMOTE HOST IDENTIFICATION HAS CHANGED!     @\r\n"
        + "@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@\r\n"
        + "Host key verification failed.\r\nfatal: Could not read from remote repository.\n",
        "Unable to negotiate with 10.0.0.1 port 22: no matching host key type found. Their offer: ssh-dss\r\n"
        + "fatal: Could not read from remote repository.\n",
    };

    // A refused host key is HostKey, even when the same stderr also says the read failed.
    [Theory]
    [MemberData(nameof(HostKeyStderr))]
    public void HostKeyStderrIsHostKey(string stderr) =>
        Assert.Equal(GitErrorKind.HostKey, GitError.Classify(128, stderr, "").Kind);

    // Helpers.

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>True while the process <paramref name="id"/> exists and has not exited.</summary>
    private static bool IsRunning(int id)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    /// <summary>Checks <paramref name="condition"/> every 50 ms until it holds (true) or <paramref name="limit"/> passes (false).</summary>
    private static async Task<bool> Poll(TimeSpan limit, Func<Task<bool>> condition)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < limit)
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), Token);
        }

        return await condition();
    }
}
