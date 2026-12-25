// Runs git in the Rust core (core/histq-core/src/process): an argument list (never a shell), a bounded stderr tail,
// cancellation that kills the whole process tree (Windows has no SIGINT for a child), optional timeouts for reads and a
// serialized lane for writes (no timeout, never killed: see MutateAsync), but for the network commands run inside it
// (fetch and its kin), which carry the network timeout. ChildProcess, at the end, is the runner that came before; only
// GitExecutable still uses it.
using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Histq.Core;

/// <summary>The outcome of a git command that exited with an allowed code.</summary>
/// <param name="stderrCut">The tail is the end of a longer stderr: its first line may be a cut URL
/// (<see cref="DisplayText.RedactUrlCredentials"/>).</param>
public sealed class GitResult(int exitCode, byte[] stdout, string stderrTail, bool stderrCut = false)
{
    public int ExitCode { get; } = exitCode;

    /// <summary>Everything the command wrote to stdout.</summary>
    public byte[] Stdout { get; } = stdout;

    /// <summary>The last 8 KB of stderr, with every URL's userinfo removed (and its first line dropped when cut).</summary>
    public string StderrTail { get; } = DisplayText.RedactUrlCredentials(stderrTail, stderrCut);

    /// <summary><see cref="Stdout"/> decoded as UTF-8 (invalid bytes replaced).</summary>
    public string Text => Encoding.UTF8.GetString(Stdout);
}

/// <summary>The cases of <see cref="GitError"/>.</summary>
public enum GitErrorKind
{
    Auth,
    HostKey,
    NonFastForward,
    Conflict,
    IndexLock,

    /// <summary>The command ran longer than the timeout it was given.</summary>
    Timeout,
    Other,

    /// <summary>The executable could not be started.</summary>
    LaunchFailed,

    /// <summary>An auto-stash could not be put back cleanly: the changes are kept in the stash <see cref="GitError.StashHash"/>.</summary>
    AutostashKept,
}

/// <summary>
/// Why a git command failed. Every kind but <see cref="GitErrorKind.Timeout"/>, <see cref="GitErrorKind.LaunchFailed"/>
/// and <see cref="GitErrorKind.AutostashKept"/> carries the exit code and the last 8 KB of stderr. Every text it carries
/// passes through <see cref="DisplayText.RedactUrlCredentials"/> once, here, so no reader ever sees a URL's userinfo.
/// Equal when the kind, exit code and stderr tail are equal.
/// </summary>
public sealed class GitError : Exception, IEquatable<GitError>
{
    private readonly string _detail;

    private GitError(GitErrorKind kind, int? exitCode, string detail, string message)
        : base(message)
    {
        Kind = kind;
        ExitCode = exitCode;
        _detail = detail;
    }

    public GitErrorKind Kind { get; }

    /// <summary>The exit code (128 + the signal number off Windows when a signal killed git); null for the kinds without one.</summary>
    public int? ExitCode { get; }

    /// <summary>The stderr tail; for <see cref="GitErrorKind.LaunchFailed"/> the launch error, for
    /// <see cref="GitErrorKind.AutostashKept"/> a sentence naming the stash.</summary>
    public string StderrTail => Kind switch
    {
        GitErrorKind.Timeout => "",
        GitErrorKind.AutostashKept => Message,
        _ => _detail,
    };

    /// <summary>The stash commit hash of <see cref="GitErrorKind.AutostashKept"/>, else null.</summary>
    public string? StashHash => Kind == GitErrorKind.AutostashKept ? _detail : null;

    public static GitError Auth(int exit, string stderrTail) => WithExit(GitErrorKind.Auth, exit, stderrTail);

    public static GitError HostKey(int exit, string stderrTail) => WithExit(GitErrorKind.HostKey, exit, stderrTail);

    public static GitError NonFastForward(int exit, string stderrTail) =>
        WithExit(GitErrorKind.NonFastForward, exit, stderrTail);

    public static GitError Conflict(int exit, string stderrTail) => WithExit(GitErrorKind.Conflict, exit, stderrTail);

    public static GitError IndexLock(int exit, string stderrTail) => WithExit(GitErrorKind.IndexLock, exit, stderrTail);

    public static GitError Timeout() => new(GitErrorKind.Timeout, null, "", "git timed out.");

    public static GitError Other(int exit, string stderrTail) => WithExit(GitErrorKind.Other, exit, stderrTail);

    public static GitError LaunchFailed(string message)
    {
        var shown = DisplayText.RedactUrlCredentials(message);
        return new(GitErrorKind.LaunchFailed, null, shown, shown);
    }

    public static GitError AutostashKept(string hash) =>
        new(GitErrorKind.AutostashKept, null, hash, $"Changes kept in stash {hash[..Math.Min(7, hash.Length)]}.");

    private static GitError WithExit(GitErrorKind kind, int exit, string stderrTail, bool stderrCut = false) =>
        new(kind, exit, DisplayText.RedactUrlCredentials(stderrTail, stderrCut), $"git exited with code {exit}.");

    /// <summary>
    /// Classifies a failed command from its stderr tail and the end of its stdout (merge, rebase and stash report
    /// <c>CONFLICT (...)</c> on stdout). The kind is read from the whole raw tail; the error keeps it redacted, without
    /// its first line when <paramref name="stderrCut"/> (the tail is the end of a longer stderr).
    /// </summary>
    internal static GitError Classify(int exit, string stderrTail, string stdoutTail, bool stderrCut = false)
    {
        var reply = NativeCore.Call(
            CoreMessage.Request("git.classify", new { stderrTail, stdoutTail }), reply => reply.Decode<Classified>());
        return WithExit(KindOf(reply.Class), exit, stderrTail, stderrCut);
    }

    private sealed record Classified(string Class);

    /// <summary>The kind for a <c>CLASS</c> of histq_core.h.</summary>
    private static GitErrorKind KindOf(string? name) => name switch
    {
        "host_key" => GitErrorKind.HostKey,
        "index_lock" => GitErrorKind.IndexLock,
        "non_fast_forward" => GitErrorKind.NonFastForward,
        "conflict" => GitErrorKind.Conflict,
        "auth" => GitErrorKind.Auth,
        _ => GitErrorKind.Other,
    };

    /// <summary>The error for one of an op that runs a process. Its text never holds an argument or an environment value:
    /// the core puts none into an error.</summary>
    internal static GitError From(CoreException error)
    {
        ErrorFields? fields = null;
        try
        {
            fields = CoreMessage.Decode<ErrorMessage>(Encoding.UTF8.GetBytes(error.Json)).Fields;
        }
        catch (JsonException)
        {
            // An error without a message, such as an op that did not start.
        }

        switch (error.Kind)
        {
            case "timeout":
                return Timeout();
            case "git_failed":
                // The core has left out the first line of a cut tail.
                return WithExit(KindOf(fields?.Class), fields?.ExitCode ?? -1, fields?.StderrTail ?? "");
            case "stdout_too_large":
                return Other(fields?.ExitCode ?? -1, $"git wrote more than {fields?.Limit} bytes.");
            default:
                var reason = fields?.Message ?? (fields?.Field is { } field ? $"{field} is not valid" : error.Kind);
                return LaunchFailed($"The program could not be run: {reason}.");
        }
    }

    private sealed record ErrorMessage(ErrorFields? Fields);

    private sealed record ErrorFields(
        string? Class, int? ExitCode, string? StderrTail, long? Limit, string? Message, string? Field);

    public bool Equals(GitError? other) =>
        other is not null && Kind == other.Kind && ExitCode == other.ExitCode
        && string.Equals(_detail, other._detail, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as GitError);

    public override int GetHashCode() => HashCode.Combine(Kind, ExitCode, StringComparer.Ordinal.GetHashCode(_detail));
}

/// <summary>
/// Runs git commands for one repository. <c>env</c> is always the complete child environment (nothing is inherited
/// from the app), so callers build it with GitInvocation; on Windows its keys are case-insensitive
/// (<see cref="EnvironmentKeyComparer"/>) and two keys that differ only in case fail the launch.
/// </summary>
public sealed class GitRunner
{
    public enum LineSource
    {
        Stdout,
        Stderr,
    }

    /// <summary>
    /// One line of output. Stdout is split on the stream's delimiter (empty lines kept); stderr is split on <c>\n</c>
    /// and <c>\r</c> (progress output), empty lines dropped. <see cref="Truncated"/>: the line was longer than the
    /// stream's <c>maxLineBytes</c>, <see cref="Text"/> is its start and the rest was dropped.
    /// </summary>
    public readonly record struct Line(LineSource Source, string Text, bool Truncated = false);

    /// <summary>
    /// Timing hook (set once at launch in debug and HISTQ_PERF builds, before any process runs): called once per
    /// finished child process with its verb (the first argument after leading <c>-c &lt;key=value&gt;</c>,
    /// <c>-C &lt;dir&gt;</c> and <c>--option</c> arguments), its wall time in ms, its folder's name, its exit code and
    /// the signal that ended it (always null here: Windows has none). Also for a command that was cancelled or timed out.
    /// Null in shipped builds.
    /// </summary>
    public static Action<string, double, string, int, int?>? ProcessObserver { get; set; }

    /// <summary>The comparer of environment keys: case-insensitive on Windows, as the OS treats them.</summary>
    public static StringComparer EnvironmentKeyComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Action<Process>? _onStarted;

    /// <summary>The queue of <see cref="MutateAsync{T}"/>. Many runners never write, so the first write makes it.</summary>
    private CoreHandle? _lane;

    /// <param name="executable">The absolute path of git (<see cref="GitExecutable.ExecutablePath"/>).</param>
    /// <param name="onStarted">Called with each git process right after it starts (the App attaches it to its job
    /// object, so git dies with Histq), on a thread of the core and not for one that has already exited. The process was
    /// looked up by its id: it has no <see cref="Process.StartInfo"/>, and it is disposed after the call. Never wait for
    /// it here: on Windows git runs only once this returns. When it throws, the process tree is killed and the command
    /// fails with <see cref="GitErrorKind.LaunchFailed"/>.</param>
    public GitRunner(string executable, Action<Process>? onStarted = null)
    {
        Executable = executable;
        _onStarted = onStarted;
    }

    public string Executable { get; }

    /// <summary>For tests: called with the arguments and the environment of each command before git starts.</summary>
    internal Action<IReadOnlyList<string>, IReadOnlyDictionary<string, string>>? OnCommand { get; init; }

    /// <summary>
    /// Runs <c>git &lt;args&gt;</c> in <paramref name="cwd"/> to completion. Throws <see cref="GitError"/> unless it
    /// exits with one of <paramref name="allowedExitCodes"/> (<c>[0]</c> by default), <see cref="GitErrorKind.Timeout"/>
    /// once <paramref name="timeout"/> passes (git is then killed), and <see cref="OperationCanceledException"/> when
    /// <paramref name="ct"/> is cancelled (git's process tree is killed first). With <paramref name="maxStdoutBytes"/>,
    /// stdout is collected only up to that many bytes: git is killed as soon as it writes more, and a
    /// <see cref="GitErrorKind.Other"/> error is thrown (memory stays bounded whatever git writes).
    /// </summary>
    public async Task<GitResult> RunAsync(
        IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string> env, byte[]? stdin = null,
        TimeSpan? timeout = null, IReadOnlyCollection<int>? allowedExitCodes = null, int? maxStdoutBytes = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var observer = ProcessObserver;
        var request = Request("git.run", stdin, new GitRequest(Executable, args, cwd, env)
        {
            Stdin = Span(stdin),
            TimeoutMs = Milliseconds(timeout),
            AllowedExitCodes = allowedExitCodes,
            MaxStdoutBytes = maxStdoutBytes,
            ReportStart = _onStarted is not null,
            ReportFinish = observer is not null,
        });
        CoreMessage reply;
        try
        {
            reply = await NativeCore.RunAsync(
                request, ct, observer is null ? null : item => Report(item, observer), Started).ConfigureAwait(false);
        }
        catch (CoreException error)
        {
            throw GitError.From(error);
        }

        var done = reply.Decode<Done>();
        // The byte section is stdout and nothing else.
        return new GitResult(done.ExitCode, reply.Bytes, done.StderrTail);
    }

    /// <summary>
    /// Runs <c>git &lt;args&gt;</c> in <paramref name="cwd"/> and yields its output line by line as it arrives (git
    /// starts on the first <c>MoveNextAsync</c>). The enumeration finishes when git exits 0 and throws
    /// <see cref="GitError"/> otherwise. Ending the enumeration early kills git's process tree; cancelling
    /// <paramref name="ct"/> (or the enumerator's token) kills it too and throws
    /// <see cref="OperationCanceledException"/>. With <paramref name="maxLineBytes"/>, a stdout line longer than that
    /// is yielded as its first <paramref name="maxLineBytes"/> bytes, marked truncated, and the rest of it is dropped
    /// as it arrives (memory stays bounded). Use <c>delimiter: 0</c> for <c>-z</c> output.
    /// </summary>
    public async IAsyncEnumerable<Line> StreamAsync(
        IReadOnlyList<string> args, string cwd, IReadOnlyDictionary<string, string> env, byte[]? stdin = null,
        TimeSpan? timeout = null, byte delimiter = (byte)'\n', int? maxLineBytes = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var observer = ProcessObserver;
        var request = Request("git.stream", stdin, new GitRequest(Executable, args, cwd, env)
        {
            Stdin = Span(stdin),
            TimeoutMs = Milliseconds(timeout),
            Delimiter = delimiter,
            MaxLineBytes = maxLineBytes,
            ReportStart = _onStarted is not null,
            ReportFinish = observer is not null,
        });
        var lines = NativeCore.StreamAsync<Line>(
            request,
            (item, writer) =>
            {
                // Every line has a header, so only the report has no bytes.
                if (!item.Bytes.IsEmpty)
                    ReadLines(item.Bytes, writer);
                else if (observer is not null)
                    Report(item, observer);
            },
            ct, Started, error => error is CoreException core ? GitError.From(core) : error);
        await foreach (var line in lines.ConfigureAwait(false))
        {
            yield return line;
        }
    }

    /// <summary>
    /// Runs <paramref name="body"/> after every write queued before it has finished, so writes in one repository run
    /// one at a time, in call order. A failing or cancelled body does not block the lane. Never call it from inside a
    /// body of the same runner: the inner call waits for the outer one (deadlock).
    /// </summary>
    /// <remarks>
    /// The write policy (every write runs here): a write never gets a timeout and is never killed, since a git stopped
    /// halfway can leave the index or a ref half written; so a body runs its commands without a timeout and without
    /// <paramref name="ct"/>, which cancels only a write still waiting in the lane. A write that finds another git's
    /// <c>index.lock</c> fails with <see cref="GitErrorKind.IndexLock"/>, which is reported to the user; Histq never
    /// deletes <c>index.lock</c> (its owner may still be writing). The one exception: a network command inside the lane
    /// (a fetch, <see cref="GitOperations.NetworkExecAsync"/>, or a background fetch) carries the network timeout and
    /// is stopped after it, since a dead host would otherwise hold the lane forever.
    /// </remarks>
    public async Task<T> MutateAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Nothing is awaited before this, so the order of the calls is the order of the writes.
        var (ticket, isReady) = EnterLane();
        // Every path ends the turn or leaves the lane here, and none before the body has ended.
        using (ticket)
        {
            if (!isReady)
            {
                try
                {
                    await NativeCore.RunAsync(CoreMessage.Request("lane.wait", new { ticket = ticket.Id }), ct)
                        .ConfigureAwait(false);
                }
                catch (CoreException error)
                {
                    throw GitError.From(error);
                }
            }

            ct.ThrowIfCancellationRequested();
            return await body(ct).ConfigureAwait(false);
        }
    }

    /// <summary><see cref="MutateAsync{T}"/> for a body without a result.</summary>
    public Task MutateAsync(Func<CancellationToken, Task> body, CancellationToken ct = default) =>
        MutateAsync(async token =>
        {
            await body(token).ConfigureAwait(false);
            return true;
        }, ct);

    /// <summary>Takes the place behind all other writes; ready when there are none.</summary>
    private (CoreHandle Ticket, bool IsReady) EnterLane()
    {
        // Two first writes at once can make two lanes: both take the one that is kept, and the other one is given back.
        var lane = LazyInitializer.EnsureInitialized(ref _lane, static () => NativeCore.Call(
            CoreMessage.Request("lane.new", new { }), reply => new CoreHandle(reply.Decode<NewLane>().Lane)));
        var entered = NativeCore.Call(CoreMessage.Request("lane.enter", new { lane = lane.Id }), reply =>
        {
            var (ticket, isReady) = reply.Decode<Entered>();
            return (new CoreHandle(ticket), isReady);
        });
        GC.KeepAlive(lane);
        return entered;
    }

    private sealed record NewLane(ulong Lane);

    private sealed record Entered(ulong Ticket, bool Ready);

    /// <summary>The message for one command, unless it cannot be launched.</summary>
    private CoreMessage Request(string name, byte[]? stdin, GitRequest git)
    {
        RequireLaunchable(git.Program, git.Env);
        OnCommand?.Invoke(git.Args, git.Env);
        return CoreMessage.Request(name, git, stdin);
    }

    /// <summary>Throws <see cref="GitErrorKind.LaunchFailed"/> for a program or an environment that must not reach the
    /// core. Never a bare name, for which the OS would search; and of two keys that differ only in case the core would
    /// silently keep one.</summary>
    internal static void RequireLaunchable(string executable, IReadOnlyDictionary<string, string> env)
    {
        if (!Path.IsPathFullyQualified(executable))
        {
            throw GitError.LaunchFailed($"{executable} is not an absolute path.");
        }

        var keys = new HashSet<string>(EnvironmentKeyComparer);
        foreach (var key in env.Keys)
        {
            if (!keys.Add(key))
            {
                throw GitError.LaunchFailed($"The environment sets {key} twice (keys differ only in case).");
            }
        }
    }

    /// <summary>All of <paramref name="stdin"/>: it is the request's byte section.</summary>
    private static int[]? Span(byte[]? stdin) => stdin is null ? null : [0, stdin.Length];

    private static long? Milliseconds(TimeSpan? timeout) =>
        timeout is { } limit && limit != Timeout.InfiniteTimeSpan
            ? (long)Math.Ceiling(Math.Max(limit.TotalMilliseconds, 0))
            : null;

    /// <summary>The <c>GIT</c> of histq_core.h. Always <c>kill_tree</c>, also where the tests run on the Mac.</summary>
    private sealed record GitRequest(
        string Program, IReadOnlyList<string> Args, string Cwd, IReadOnlyDictionary<string, string> Env)
    {
        public string StopMode => "kill_tree";
        public int[]? Stdin { get; init; }
        public long? TimeoutMs { get; init; }
        public IReadOnlyCollection<int>? AllowedExitCodes { get; init; }
        public bool ReportStart { get; init; }
        public bool ReportFinish { get; init; }
        public int? MaxStdoutBytes { get; init; }
        public byte? Delimiter { get; init; }
        public int? MaxLineBytes { get; init; }
    }

    private sealed record Done(int ExitCode, string StderrTail);

    /// <summary>Decodes <c>LINES</c> of histq_core.h right from the core's memory: a log has a million of them. Stops once
    /// nobody reads them.</summary>
    private static void ReadLines(ReadOnlySpan<byte> bytes, ChannelWriter<Line> lines)
    {
        const int header = 8;
        while (!bytes.IsEmpty)
        {
            var end = checked(header + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes));
            var line = new Line(
                bytes[4] == 0 ? LineSource.Stdout : LineSource.Stderr, Encoding.UTF8.GetString(bytes[header..end]),
                Truncated: bytes[5] != 0);
            if (!lines.TryWrite(line))
            {
                return;
            }

            bytes = bytes[end..];
        }
    }

    /// <summary>Hands the <c>FINISHED</c> of histq_core.h to <paramref name="observer"/>. It comes before the final event,
    /// so also before the caller of the command goes on.</summary>
    private static void Report(CoreView item, Action<string, double, string, int, int?> observer)
    {
        var finished = item.Decode<FinishedItem>().Finished;
        observer(finished.Verb, finished.Ms, finished.Folder, finished.ExitCode, null);
    }

    private sealed record FinishedItem(Finished Finished);

    private sealed record Finished(string Verb, double Ms, string Folder, int ExitCode);

    /// <summary>Gives the process of a <c>process_started</c> request to the caller's hook. The id stays git's until this
    /// returns, and a throw kills git.</summary>
    private void Started(CoreView request)
    {
        if (_onStarted is null)
        {
            return;
        }

        var pid = request.Decode<StartRequest>().ProcessStarted.Pid;
        Process? process = null;
        try
        {
            try
            {
                process = Process.GetProcessById(pid);
                // Opened now, so that nothing the hook does with the process throws because git ended meanwhile. Elsewhere
                // it would only start a poll for the exit.
                if (OperatingSystem.IsWindows())
                {
                    _ = process.SafeHandle;
                }
            }
            catch (Exception error) when (
                error is ArgumentException or InvalidOperationException || process?.HasExited == true)
            {
                // It has already exited, which counts as started: there is nothing left to hold on to.
                return;
            }

            _onStarted(process);
        }
        catch (Exception error)
        {
            throw GitError.LaunchFailed(error.Message);
        }
        finally
        {
            process?.Dispose();
        }
    }

    private sealed record StartRequest(StartedProcess ProcessStarted);

    private sealed record StartedProcess(int Pid);
}

/// <summary>
/// One child process with both pipes drained concurrently (so neither can fill up and block it). With an
/// <c>onLine</c>, output is delivered as lines; without it, stdout is collected whole. <see cref="WaitAsync"/>
/// completes once the process has exited and both pipes reached EOF, or 2 s after the exit when a grandchild (an ssh
/// ControlMaster, a credential helper) still holds a pipe open.
/// </summary>
internal sealed class ChildProcess
{
    internal sealed record Outcome(int ExitCode, byte[] Stdout, byte[] StdoutTail, byte[] StderrTail, bool TimedOut)
    {
        public string StderrText => Encoding.UTF8.GetString(StderrTail);

        /// <summary>The stderr tail reached its cap, so it may be the end of a longer stderr whose first line was cut.</summary>
        public bool StderrCut => StderrTail.Length >= TailBytes;

        /// <summary>Collected stdout went over its byte cap: the process was killed and <see cref="Stdout"/> is cut.</summary>
        public bool StdoutOverCap { get; init; }

        /// <summary>The error for this outcome, null when the process exited with an allowed code.</summary>
        public GitError? Error(IReadOnlyCollection<int> allowed)
        {
            if (TimedOut)
            {
                return GitError.Timeout();
            }

            return allowed.Contains(ExitCode)
                ? null
                : GitError.Classify(ExitCode, StderrText, Encoding.UTF8.GetString(StdoutTail), StderrCut);
        }
    }

    internal const int TailBytes = 8 * 1024;

    /// <summary>A stderr line longer than this is not useful progress; it is dropped to bound memory.</summary>
    internal const int MaxStderrLineBytes = 64 * 1024;

    internal static readonly TimeSpan EofGracePeriod = TimeSpan.FromSeconds(2);

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _executable;
    private readonly IReadOnlyList<string> _arguments;
    private readonly string? _cwd;
    private readonly IReadOnlyDictionary<string, string> _environment;
    private readonly byte[]? _stdin;
    private readonly TimeSpan? _timeout;
    private readonly byte? _delimiter;
    private readonly Action<GitRunner.Line>? _onLine;
    private readonly int? _maxLineBytes;
    private readonly Action<Process>? _onStarted;

    /// <summary>The most stdout bytes collected (no delimiter only); null for no cap.</summary>
    private readonly int? _maxStdoutBytes;

    private readonly Lock _lock = new();
    private readonly MemoryStream _collected = new();
    private readonly MemoryStream _pendingStdout = new();
    private readonly MemoryStream _pendingStderr = new();
    private readonly MemoryStream _stdoutTail = new();
    private readonly MemoryStream _stderrTail = new();

    /// <summary>A stdout line went over <c>maxLineBytes</c>: its start was emitted, the rest is dropped up to its delimiter.</summary>
    private bool _droppingStdoutLine;

    /// <summary>Collected stdout went over <see cref="_maxStdoutBytes"/>: nothing more is kept and the process is killed.</summary>
    private bool _stdoutOverCap;

    private Process? _process;
    private bool _stopRequested;
    private bool _exited;
    private bool _timedOut;
    private bool _finished;
    private Task<Outcome>? _run;

    /// <summary><paramref name="delimiter"/> and <paramref name="onLine"/> go together: both null collects stdout,
    /// both set streams lines.</summary>
    internal ChildProcess(
        string executable, IReadOnlyList<string> arguments, string? cwd, IReadOnlyDictionary<string, string> environment,
        byte[]? stdin, TimeSpan? timeout, byte? delimiter, Action<GitRunner.Line>? onLine, int? maxLineBytes,
        Action<Process>? onStarted, int? maxStdoutBytes = null)
    {
        _executable = executable;
        _arguments = arguments;
        _cwd = cwd;
        _environment = environment;
        _stdin = stdin;
        _timeout = timeout;
        _delimiter = delimiter;
        _onLine = onLine;
        _maxLineBytes = maxLineBytes;
        _onStarted = onStarted;
        _maxStdoutBytes = maxStdoutBytes;
    }

    /// <summary>The exceptions <see cref="Start"/> throws when the process cannot be started.</summary>
    internal static bool IsLaunchError(Exception error) =>
        error is Win32Exception or InvalidOperationException or IOException or ArgumentException
            or PlatformNotSupportedException or UnauthorizedAccessException;

    /// <summary>
    /// Runs a short command to completion with an empty stdin and returns its outcome (stdout collected), or null when
    /// it cannot be started. It is killed once <paramref name="timeout"/> passes or <paramref name="ct"/> is cancelled
    /// (then <see cref="OperationCanceledException"/>).
    /// </summary>
    internal static async Task<Outcome?> CaptureAsync(
        string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment,
        TimeSpan timeout, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var child = new ChildProcess(executable, arguments, cwd: null, environment, stdin: null, timeout,
            delimiter: null, onLine: null, maxLineBytes: null, onStarted: null);
        try
        {
            child.Start();
        }
        catch (Exception error) when (IsLaunchError(error))
        {
            return null;
        }

        Outcome outcome;
        using (ct.Register(child.Stop))
        {
            outcome = await child.WaitAsync().ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        return outcome;
    }

    /// <summary>Launches the process. A <see cref="Stop"/> that arrived earlier takes effect right after the launch.</summary>
    internal void Start()
    {
        // Never a bare name: the OS would search the current directory or PATH for it.
        if (!Path.IsPathFullyQualified(_executable))
        {
            throw new ArgumentException($"{_executable} is not an absolute path.");
        }

        var info = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
        };
        if (_cwd is not null)
        {
            info.WorkingDirectory = _cwd;
        }

        foreach (var argument in _arguments)
        {
            info.ArgumentList.Add(argument);
        }

        // ProcessStartInfo starts from this process's environment (case-insensitive keys on Windows); only the
        // caller's may reach git.
        info.Environment.Clear();
        foreach (var (key, value) in _environment)
        {
            if (info.Environment.ContainsKey(key))
            {
                throw new ArgumentException($"The environment sets {key} twice (keys differ only in case).");
            }

            info.Environment[key] = value;
        }

        var process = new Process { StartInfo = info };
        var started = Stopwatch.GetTimestamp();
        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            throw;
        }

        if (_onStarted is not null)
        {
            try
            {
                _onStarted(process);
            }
            catch (Exception error)
            {
                Kill(process);
                process.Dispose();
                throw new InvalidOperationException(error.Message, error);
            }
        }

        bool stopNow;
        lock (_lock)
        {
            _process = process;
            stopNow = _stopRequested;
        }

        _run = RunAsync(process, started);
        if (stopNow)
        {
            Kill(process);
        }
    }

    /// <summary>Kills the process tree. No-op once it exited.</summary>
    internal void Stop()
    {
        Process? process;
        lock (_lock)
        {
            if (_exited || _stopRequested)
            {
                return;
            }

            _stopRequested = true;
            process = _process;
        }

        if (process is not null)
        {
            Kill(process);
        }
    }

    internal Task<Outcome> WaitAsync() => _run ?? throw new InvalidOperationException("The process was not started.");

    private async Task<Outcome> RunAsync(Process process, long started)
    {
        // The only WaitForExitAsync on this process: concurrent calls can lose an Exited handler.
        var exited = process.WaitForExitAsync(CancellationToken.None);
        var exitGrace = AfterExitAsync(exited);
        _ = Task.Run(() => WriteStdinAsync(process));
        using var timer = _timeout is TimeSpan timeout ? new CancellationTokenSource(timeout) : null;
        using var timeoutRegistration = timer?.Token.Register(TimeoutFired) ?? default;
        var stdout = PumpAsync(process.StandardOutput.BaseStream, exitGrace, GitRunner.LineSource.Stdout);
        var stderr = PumpAsync(process.StandardError.BaseStream, exitGrace, GitRunner.LineSource.Stderr);
        await exited.ConfigureAwait(false);
        lock (_lock)
        {
            _exited = true;
        }

        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        var exitCode = process.ExitCode;
        Outcome outcome;
        lock (_lock)
        {
            _finished = true;
            _process = null;
            outcome = new Outcome(exitCode, _collected.ToArray(), Tail(_stdoutTail), Tail(_stderrTail), _timedOut)
            {
                StdoutOverCap = _stdoutOverCap,
            };
        }

        process.Dispose();
        if (GitRunner.ProcessObserver is { } observer)
        {
            Observe(observer, exitCode, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }

        return outcome;
    }

    /// <summary>Completes <see cref="EofGracePeriod"/> after <paramref name="exited"/>.</summary>
    private static async Task AfterExitAsync(Task exited)
    {
        await exited.ConfigureAwait(false);
        await Task.Delay(EofGracePeriod).ConfigureAwait(false);
    }

    private void TimeoutFired()
    {
        lock (_lock)
        {
            if (_exited)
            {
                return;
            }

            _timedOut = true;
        }

        Stop();
    }

    /// <summary>
    /// Writes stdin off the reading path (git may read it only after writing output), then closes it; with no data it
    /// is closed at once, so git reads EOF as from the null device instead of the app's own stdin.
    /// </summary>
    private async Task WriteStdinAsync(Process process)
    {
        try
        {
            if (_stdin is { Length: > 0 } data)
            {
                await process.StandardInput.BaseStream.WriteAsync(data).ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // git exited before reading everything.
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Already gone.
            }
        }
    }

    /// <summary>
    /// Reads <paramref name="stream"/> as bytes until EOF, or until <paramref name="exitGrace"/> completes (a
    /// grandchild that inherited the pipe keeps it open; the pending read is then abandoned), then flushes the
    /// unterminated last line of <paramref name="source"/>.
    /// </summary>
    private async Task PumpAsync(Stream stream, Task exitGrace, GitRunner.LineSource source)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var read = stream.ReadAsync(buffer).AsTask();
                if (await Task.WhenAny(read, exitGrace).ConfigureAwait(false) != read)
                {
                    _ = read.ContinueWith(task => task.Exception, TaskScheduler.Default);
                    break;
                }

                var count = await read.ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }

                bool overCap;
                lock (_lock)
                {
                    Read(buffer.AsSpan(0, count), source);
                    overCap = _stdoutOverCap;
                }

                if (overCap)
                {
                    Stop();
                    break;
                }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            // A broken pipe ends the output like EOF.
        }

        lock (_lock)
        {
            Flush(source);
        }
    }

    /// <summary>Takes one chunk of output. Lock held, so lines keep their order and none is emitted after the outcome.</summary>
    private void Read(ReadOnlySpan<byte> data, GitRunner.LineSource source)
    {
        if (_finished)
        {
            return;
        }

        if (source == GitRunner.LineSource.Stderr)
        {
            AppendTail(data, _stderrTail);
            if (_onLine is null)
            {
                return;
            }

            EmitLines(data, _pendingStderr, source, "\n\r"u8);
            if (_pendingStderr.Length > MaxStderrLineBytes)
            {
                _pendingStderr.SetLength(0);
            }

            return;
        }

        AppendTail(data, _stdoutTail);
        if (_delimiter is not byte delimiter)
        {
            if (_maxStdoutBytes is int cap && _collected.Length + data.Length > cap)
            {
                _stdoutOverCap = true;
            }
            else if (!_stdoutOverCap)
            {
                _collected.Write(data);
            }

            return;
        }

        if (_droppingStdoutLine)
        {
            var end = data.IndexOf(delimiter);
            if (end < 0)
            {
                return;
            }

            _droppingStdoutLine = false;
            data = data[(end + 1)..];
        }

        EmitLines(data, _pendingStdout, source, [delimiter]);
        if (_maxLineBytes is int maxLineBytes && _pendingStdout.Length > maxLineBytes)
        {
            Emit(Pending(_pendingStdout), source); // Cut to maxLineBytes there.
            _pendingStdout.SetLength(0);
            _droppingStdoutLine = true;
        }
    }

    /// <summary>
    /// Emits every complete line of <paramref name="pending"/> followed by <paramref name="data"/> (a line ends at any
    /// byte of <paramref name="ends"/>) and keeps the unterminated rest in <paramref name="pending"/>.
    /// </summary>
    private void EmitLines(
        ReadOnlySpan<byte> data, MemoryStream pending, GitRunner.LineSource source, ReadOnlySpan<byte> ends)
    {
        while (true)
        {
            var end = data.IndexOfAny(ends);
            if (end < 0)
            {
                break;
            }

            if (pending.Length == 0)
            {
                Emit(data[..end], source);
            }
            else
            {
                pending.Write(data[..end]);
                Emit(Pending(pending), source);
                pending.SetLength(0);
            }

            data = data[(end + 1)..];
        }

        pending.Write(data);
    }

    /// <summary>A stdout line longer than <c>maxLineBytes</c> (complete or not) is emitted as its start, marked truncated.</summary>
    private void Emit(ReadOnlySpan<byte> line, GitRunner.LineSource source)
    {
        if (_onLine is null || (source == GitRunner.LineSource.Stderr && line.IsEmpty))
        {
            return;
        }

        if (source == GitRunner.LineSource.Stdout && _maxLineBytes is int maxLineBytes && line.Length > maxLineBytes)
        {
            _onLine(new GitRunner.Line(source, Encoding.UTF8.GetString(line[..maxLineBytes]), Truncated: true));
            return;
        }

        _onLine(new GitRunner.Line(source, Encoding.UTF8.GetString(line)));
    }

    /// <summary>Emits the unterminated last line of <paramref name="source"/>, if any. Lock held.</summary>
    private void Flush(GitRunner.LineSource source)
    {
        if (_onLine is null || _finished)
        {
            return;
        }

        var pending = source == GitRunner.LineSource.Stdout ? _pendingStdout : _pendingStderr;
        if (pending.Length > 0)
        {
            Emit(Pending(pending), source);
        }

        pending.SetLength(0);
    }

    private static ReadOnlySpan<byte> Pending(MemoryStream pending) =>
        pending.GetBuffer().AsSpan(0, (int)pending.Length);

    /// <summary>Appends to <paramref name="tail"/>, keeping at least its last <see cref="TailBytes"/>.</summary>
    private static void AppendTail(ReadOnlySpan<byte> data, MemoryStream tail)
    {
        if (data.Length >= TailBytes)
        {
            tail.SetLength(0);
            tail.Write(data[^TailBytes..]);
            return;
        }

        tail.Write(data);
        if (tail.Length > 2 * TailBytes)
        {
            var kept = tail.GetBuffer().AsSpan((int)tail.Length - TailBytes, TailBytes).ToArray();
            tail.SetLength(0);
            tail.Write(kept);
        }
    }

    /// <summary>The last <see cref="TailBytes"/> of <paramref name="tail"/>.</summary>
    private static byte[] Tail(MemoryStream tail)
    {
        var length = (int)Math.Min(tail.Length, TailBytes);
        return tail.GetBuffer().AsSpan((int)tail.Length - length, length).ToArray();
    }

    /// <summary>Reports this finished process to <paramref name="observer"/> (only its verb: other arguments can hold
    /// remote URLs).</summary>
    private void Observe(Action<string, double, string, int, int?> observer, int exitCode, double ms)
    {
        var index = 0;
        while (index < _arguments.Count
               && (_arguments[index].StartsWith("--", StringComparison.Ordinal) || _arguments[index] == "-c"
                   || _arguments[index] == "-C"))
        {
            index += _arguments[index].StartsWith("--", StringComparison.Ordinal) ? 1 : 2;
        }

        var verb = index < _arguments.Count ? _arguments[index] : _arguments.Count > 0 ? _arguments[0] : "";
        var folder = _cwd is null ? "" : Path.GetFileName(Path.TrimEndingDirectorySeparator(_cwd));
        observer(verb, ms, folder.Length > 0 ? folder : "-", exitCode, null);
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException
                                          or AggregateException or ObjectDisposedException)
        {
            // Already exited.
        }
    }
}
