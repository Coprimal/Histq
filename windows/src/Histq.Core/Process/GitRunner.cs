// Runs git in the Rust core (core/histq-core/src/process): an argument list (never a shell), a bounded stderr tail,
// cancellation that kills the whole process tree (Windows has no SIGINT for a child), optional timeouts for reads and a
// serialized lane for writes (no timeout, never killed: see MutateAsync), but for the network commands run inside it
// (fetch and its kin), which carry the network timeout.
using System.Buffers.Binary;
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

    /// <summary>No git started: a file of the repository names a place that may be on another computer.</summary>
    RefusedPlace,
}

/// <summary>
/// Why a git command failed. Every kind but <see cref="GitErrorKind.Timeout"/>, <see cref="GitErrorKind.LaunchFailed"/>,
/// <see cref="GitErrorKind.AutostashKept"/> and <see cref="GitErrorKind.RefusedPlace"/> carries the exit code and the
/// last 8 KB of stderr. Every text it carries passes through <see cref="DisplayText.RedactUrlCredentials"/> once, here,
/// so no reader ever sees a URL's userinfo. Equal when the kind, exit code and stderr tail are equal.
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
    /// <see cref="GitErrorKind.AutostashKept"/> a sentence naming the stash, for
    /// <see cref="GitErrorKind.RefusedPlace"/> one naming the file and the place.</summary>
    public string StderrTail => Kind switch
    {
        GitErrorKind.Timeout => "",
        GitErrorKind.AutostashKept => Message,
        _ => _detail,
    };

    /// <summary>The stash commit hash of <see cref="GitErrorKind.AutostashKept"/> (empty when git did not say which:
    /// unless the changes are in the working tree, it is the newest one), else null.</summary>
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
        new(GitErrorKind.AutostashKept, null, hash, hash.Length == 0
            ? "Your changes may be in the newest stash."
            : $"Changes kept in stash {hash[..Math.Min(7, hash.Length)]}.");

    /// <param name="file">The file that names <paramref name="place"/>, the name of a variable, or <c>arguments</c> for a
    /// remote of the command.</param>
    /// <param name="place">Null when it cannot be told.</param>
    public static GitError RefusedPlace(string file, string? place)
    {
        // Both can come from a file of the repository.
        var (from, to) = (DisplayText.Sanitize(file), place is null ? null : DisplayText.Sanitize(place));
        var shown = DisplayText.RedactUrlCredentials((from, to) switch
        {
            ("arguments", _) => "The remote may be a folder on another computer. Git was not started.",
            (_, null) => $"{from} may name a place on another computer. Git was not started.",
            _ => $"{from} names a place that may be on another computer ({to}). Git was not started.",
        });
        return new(GitErrorKind.RefusedPlace, null, shown, shown);
    }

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

    /// <summary>The error for one of an op that runs a process; one of an op on a repository goes through
    /// <see cref="OperationErrors.From"/>. Its text never holds an argument or an environment value:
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
            case "refused_place":
                return RefusedPlace(fields?.File ?? "a file", fields?.Place);
            case "autostash_kept":
                return AutostashKept(fields?.Hash ?? "");
            case "listing_malformed":
                return Other(0, "git wrote something unexpected.");
            default:
                var reason = fields?.Message ?? (fields?.Field is { } field ? $"{field} is not valid" : error.Kind);
                return LaunchFailed($"The program could not be run: {reason}.");
        }
    }

    private sealed record ErrorMessage(ErrorFields? Fields);

    private sealed record ErrorFields(
        string? Class, int? ExitCode, string? StderrTail, long? Limit, string? Message, string? Field, string? File,
        string? Place, string? Hash);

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
    /// finished command of a <see cref="GitRunner"/> with its verb (the first argument after leading <c>-c
    /// &lt;key=value&gt;</c>, <c>-C &lt;dir&gt;</c> and <c>--option</c> arguments), its wall time in ms, its folder's
    /// name, its exit code and the signal that ended it (always null here: Windows has none). Also for a command that
    /// was cancelled or timed out. Null in shipped builds.
    /// </summary>
    public static Action<string, double, string, int, int?>? ProcessObserver { get; set; }

    /// <summary>The comparer of environment keys: case-insensitive on Windows, as the OS treats them.</summary>
    public static StringComparer EnvironmentKeyComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Action<Process>? _onStarted;

    /// <summary>The queue of <see cref="MutateAsync{T}"/>. Many runners never write, so the first write makes it.</summary>
    private CoreHandle? _lane;

    /// <summary>What the core's guard goes by: it checks a repository before each git, and by other rules than those of
    /// Windows it lets everything through.</summary>
    private readonly PathFlavor _rules;

    private readonly Lock _guardLock = new();

    /// <summary>The guard, made with the first command or <see cref="Watch"/>. Under <see cref="_guardLock"/>.</summary>
    private CoreHandle? _guard;

    /// <summary>A second one for commands in <see cref="_realRoot"/>: each knows its worktree by one name only. Under
    /// <see cref="_guardLock"/>.</summary>
    private CoreHandle? _realGuard;

    private string? _realRoot;

    /// <summary>What <see cref="Changed"/> told and the guard does not know yet; null when anything may have changed. Under
    /// <see cref="_guardLock"/>.</summary>
    private HashSet<string>? _changed = new(StringComparer.Ordinal);

    /// <summary>Whether <see cref="TellChangesSoonAsync"/> will tell it. Under <see cref="_guardLock"/>.</summary>
    private bool _tellsSoon;

    /// <summary>For the git that <see cref="GitExecutable"/> found, whose version makes the guard's checks quicker. For
    /// another git make another runner.</summary>
    /// <param name="onStarted">As for <see cref="GitRunner(string, Action{Process}?)"/>.</param>
    /// <param name="rules">The path rules of the guard: the host's, but a test can ask for those of Windows.</param>
    public GitRunner(GitExecutable git, Action<Process>? onStarted = null, PathFlavor? rules = null)
        : this(git.ExecutablePath, onStarted)
    {
        Version = git.Version;
        _rules = rules ?? PathFlavor.Host;
    }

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
        _rules = PathFlavor.Host;
    }

    public string Executable { get; }

    /// <summary>The git's version; null = not known. For the guard that counts as an old one, which makes some commands
    /// slower.</summary>
    internal GitVersion? Version { get; }

    /// <summary>For tests: called with the arguments and the environment of each command before git starts, but not for
    /// a <see cref="LogRequest"/>, whose arguments the core makes.</summary>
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
                    ReadLines(item.Bytes, writer.TryWrite);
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
    /// (such as a fetch, a pull or a push) carries the network timeout and is stopped after it, since a dead host would
    /// otherwise hold the lane forever.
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

    /// <summary>A watcher now reports with <see cref="Changed"/> all that changes in the worktree
    /// <paramref name="root"/>, so the guard looks only there; null when it stopped, and then each command goes through
    /// the whole worktree. The root as the folders of the commands name it, and as <paramref name="realRoot"/> its real
    /// path, which the folders of others name.</summary>
    internal void Watch(string? root, string? realRoot = null)
    {
        lock (_guardLock)
        {
            // Nothing is watched before the first call.
            if (root is null && _guard is null)
            {
                return;
            }

            static string? Text(string? path) => path is not null && RepoPath.IsText(path) ? path : null;
            Tell(_guard ??= NewGuard(), "guard.watch", "root", Text(root));
            _realRoot = realRoot is null || PathFlavor.Host.KeysEqual(realRoot, root!) ? null : realRoot;
            if (_realRoot is not null)
            {
                _realGuard ??= NewGuard();
            }

            Tell(_realGuard, "guard.watch", "root", Text(_realRoot));
            _changed = new(StringComparer.Ordinal);
        }
    }

    /// <summary>The watcher saw a change at <paramref name="path"/>, relative to the watched worktree with <c>/</c>; null
    /// when anything may have changed. The guard is told soon, and at the latest right before the next command.</summary>
    internal void Changed(string? path)
    {
        lock (_guardLock)
        {
            // One request can run many gits, and each must be checked with what changed since the one before.
            if (!_tellsSoon)
            {
                _tellsSoon = true;
                _ = TellChangesSoonAsync();
            }

            // JSON cannot hold half a character.
            if (path is null || !RepoPath.IsText(path) || _changed?.Count >= RepoWatcher.MaxPaths)
            {
                _changed = null;
            }

            _changed?.Add(path!);
        }
    }

    /// <summary>Collects for a moment, since changes come in bursts, and never holds up the watcher.</summary>
    private async Task TellChangesSoonAsync()
    {
        await Task.Delay(20).ConfigureAwait(false);
        lock (_guardLock)
        {
            _tellsSoon = false;
            TellChanges();
        }
    }

    /// <summary>Under <see cref="_guardLock"/>.</summary>
    private void TellChanges()
    {
        if (_changed is { Count: 0 })
        {
            return;
        }

        Tell(_guard, "guard.changed", "paths", _changed);
        Tell(_realGuard, "guard.changed", "paths", _changed);
        _changed = new(StringComparer.Ordinal);
    }

    /// <summary>The number of the guard for a command in <paramref name="cwd"/>, once the guard knows what changed. This
    /// runner keeps it.</summary>
    private ulong Guard(string cwd)
    {
        lock (_guardLock)
        {
            TellChanges();
            var isReal = _realRoot is { } root
                && PathFlavor.Host.Relative(root, cwd)?.Split('/')[0] is { } way && way != "..";
            return (isReal ? _realGuard! : _guard ??= NewGuard()).Id;
        }
    }

    /// <summary>Nothing to tell to one that is not made yet: it knows nothing. Under <see cref="_guardLock"/>.</summary>
    private static void Tell(CoreHandle? guard, string name, string key, object? value)
    {
        if (guard is not null)
        {
            // A dictionary, because a null must be sent.
            NativeCore.Call(
                CoreMessage.Request(name, new Dictionary<string, object?> { ["guard"] = guard.Id, [key] = value }),
                static _ => true);
        }
    }

    private CoreHandle NewGuard() => NativeCore.Call(
        CoreMessage.Request(
            "guard.new",
            new
            {
                rules = RepoPath.Rules(_rules),
                git = Version is { } version ? new[] { version.Major, version.Minor, version.Patch } : null,
            }),
        reply => new CoreHandle(reply.Decode<MadeGuard>().Guard));

    private sealed record MadeGuard(ulong Guard);

    private sealed record NewLane(ulong Lane);

    private sealed record Entered(ulong Ticket, bool Ready);

    /// <summary>The message for one command, unless it cannot be launched.</summary>
    private CoreMessage Request(string name, byte[]? stdin, GitRequest git)
    {
        RequireLaunchable(git.Program, git.Env);
        OnCommand?.Invoke(git.Args, git.Env);
        return CoreMessage.Request(name, git with { Guard = Guard(git.Cwd) }, stdin);
    }

    /// <summary>The <c>GIT</c> of an op of the log or a reader, which makes the arguments of its git commands itself,
    /// unless they cannot be launched. The op's host requests go to <see cref="Started"/>, and when
    /// <paramref name="isObserved"/> its items without bytes to <see cref="Report"/>.</summary>
    internal GitRequest LogRequest(string cwd, IReadOnlyDictionary<string, string> env, bool isObserved)
    {
        RequireLaunchable(Executable, env);
        return new GitRequest(Executable, [], cwd, env)
        {
            ReportStart = _onStarted is not null,
            ReportFinish = isObserved,
            Guard = Guard(cwd),
        };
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

    /// <summary>A time limit as the core takes it; null = none.</summary>
    internal static long? Milliseconds(TimeSpan? timeout) =>
        timeout is { } limit && limit != Timeout.InfiniteTimeSpan
            ? (long)Math.Ceiling(Math.Max(limit.TotalMilliseconds, 0))
            : null;

    /// <summary>The <c>GIT</c> of histq_core.h. Always <c>kill_tree</c>, also where the tests run on the Mac.</summary>
    internal sealed record GitRequest(
        string Program, IReadOnlyList<string> Args, string Cwd, IReadOnlyDictionary<string, string> Env)
    {
        public string StopMode => "kill_tree";
        public ulong? Guard { get; init; }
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
    /// <paramref name="take"/> wants no more.</summary>
    internal static void ReadLines(ReadOnlySpan<byte> bytes, Func<Line, bool> take)
    {
        const int header = 8;
        while (!bytes.IsEmpty)
        {
            var end = checked(header + (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes));
            var line = new Line(
                bytes[4] == 0 ? LineSource.Stdout : LineSource.Stderr, Encoding.UTF8.GetString(bytes[header..end]),
                Truncated: bytes[5] != 0);
            if (!take(line))
            {
                return;
            }

            bytes = bytes[end..];
        }
    }

    /// <summary>Hands the <c>FINISHED</c> of histq_core.h to <paramref name="observer"/>. It comes before the final event,
    /// so also before the caller of the command goes on.</summary>
    internal static void Report(CoreView item, Action<string, double, string, int, int?> observer)
    {
        var finished = item.Decode<FinishedItem>().Finished;
        observer(finished.Verb, finished.Ms, finished.Folder, finished.ExitCode, null);
    }

    private sealed record FinishedItem(Finished Finished);

    private sealed record Finished(string Verb, double Ms, string Folder, int ExitCode);

    /// <summary>Gives the process of a <c>process_started</c> request to the caller's hook. The id stays git's until this
    /// returns, and a throw kills git.</summary>
    internal void Started(CoreView request)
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

/// <summary>What a git process left behind, as the tests of the redaction build it: the processes themselves run in the
/// Rust core.</summary>
internal static class ChildProcess
{
    internal sealed record Outcome(int ExitCode, byte[] Stdout, byte[] StdoutTail, byte[] StderrTail, bool TimedOut)
    {
        public string StderrText => Encoding.UTF8.GetString(StderrTail);

        /// <summary>The stderr tail reached its cap, so it may be the end of a longer stderr whose first line was cut.</summary>
        public bool StderrCut => StderrTail.Length >= TailBytes;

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
}
