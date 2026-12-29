// Watches a repo's worktree and git dirs and asks for a refresh of what changed: `Status` for the worktree and the
// index, `Refs` for HEAD, refs and packed-refs. Objects and lock files are ignored, and a burst of changes becomes one
// refresh 250 ms after the last one. Histq's own writes are bracketed (BeginOwnChange/EndOwnChange): the caller
// refreshes once after its write, so the changes the write made never trigger a second refresh, those delivered late
// included (told apart by their change time, as the Mac's pendingChange/changeTime/exactTimes do). Ported from
// RepoWatcher.swift at 6fa6d40 (change times at fa39b0c), with FileSystemWatcher in place of FSEvents (a watcher error,
// such as its buffer overflowing, stands for FSEvents' "must scan subdirs"). The one-shot onGone (the worktree's folder
// gone) ported from RepoWatcher.swift at 76522de.
namespace Histq.Core;

/// <summary>What a refresh reloads. <see cref="Refs"/> also reloads the log when a ref moved.</summary>
[Flags]
public enum RefreshScope
{
    None = 0,
    Status = 1 << 0,
    Refs = 1 << 1,
    Log = 1 << 2,
}

/// <summary>
/// The folders a repo's watcher covers, from <c>git rev-parse</c> run with the read environment: the worktree's top
/// folder; its git dir (<c>.git</c>, or <c>&lt;common&gt;/worktrees/&lt;name&gt;</c> for a linked worktree: HEAD and
/// the index); the repo's shared git dir (refs and packed-refs; the same as the git dir outside a linked worktree).
/// </summary>
public sealed record RepoDirectories
{
    /// <summary>Internal: every instance comes from <see cref="Parse"/> (or a test), so none skips its UNC guard.</summary>
    internal RepoDirectories(string worktree, string gitDir, string commonDir, string? opened = null)
    {
        Worktree = worktree;
        GitDir = gitDir;
        CommonDir = commonDir;
        Opened = opened ?? worktree;
    }

    public string Worktree { get; }

    /// <summary><see cref="Worktree"/> as the folder that was opened names it: through the same links and on the same
    /// drive.</summary>
    public string Opened { get; }

    public string GitDir { get; }

    public string CommonDir { get; }

    /// <summary>
    /// Resolves the folders of the repo at <paramref name="cwd"/>, each as its real path (every link resolved, as the
    /// file system reports changes). <paramref name="env"/> is the read environment for <paramref name="cwd"/>. Throws
    /// <see cref="GitError"/> when <paramref name="cwd"/> is not in a worktree (a plain folder, a bare repo) or a folder
    /// is a network (UNC) or device path that is not on the drive of <paramref name="cwd"/> (see <see cref="Parse"/>).
    /// </summary>
    public static async Task<RepoDirectories> ResolveAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, CancellationToken ct = default)
    {
        var result = await runner.RunAsync(
            ["rev-parse", "--path-format=absolute", "--show-toplevel", "--git-dir", "--git-common-dir", "--show-prefix"],
            cwd, env,
            timeout: TimeSpan.FromSeconds(10), ct: ct).ConfigureAwait(false);
        return Parse(result.Text, result.ExitCode, PathFlavor.Host, WorkspaceDisk.Host.RealPath, cwd, WorkspaceDisk.HostIsLocalRoot);
    }

    /// <summary>
    /// The folders in <c>rev-parse</c>'s <paramref name="output"/>, each made native and resolved with
    /// <paramref name="realPath"/>. The repo is untrusted: a <c>.git</c> file (<c>gitdir: //host/share/x</c>) or a
    /// <c>commondir</c> file can name a network share, and watching or probing a share sends the user's credentials
    /// to its host. So a UNC or device path (<paramref name="flavor"/>'s rules) throws <see cref="GitError"/>, checked
    /// before any file system call and again on the real path (a link can lead to a share); so does a folder whose real
    /// path cannot be had. But on a drive connected to a share git prints the share behind it: when
    /// <paramref name="cwd"/> is on a drive that <paramref name="isLocalRoot"/> says is not local, what is on the share
    /// of the worktree is taken as on that drive, which the user connected.
    /// </summary>
    internal static RepoDirectories Parse(
        string output, int exitCode, PathFlavor flavor, Func<string, string?> realPath, string? cwd = null,
        Func<string, bool>? isLocalRoot = null)
    {
        GitError Refused() => GitError.Other(exitCode, "unexpected rev-parse output");
        var lines = output.Split('\n');
        if (lines.Length < 3)
        {
            throw Refused();
        }

        var opened = cwd is null || lines.Length < 4 ? null : TopOf(cwd, lines[3], flavor);
        // Without a link on the way, a folder of the same name elsewhere is what the drive stands for.
        var hasNoLink = opened is not null
            && realPath(cwd!) is { } realCwd && flavor.KeysEqual(realCwd, flavor.Standardized(cwd!));
        if (hasNoLink && flavor.IsUncOrDevice(lines[0])
            && isLocalRoot?.Invoke(flavor.RootAndParts(opened!).Root) == false)
        {
            lines = OnDrive(lines, opened!, flavor);
        }

        var folders = new string[3];
        for (var i = 0; i < folders.Length; i++)
        {
            if (flavor.IsUncOrDevice(lines[i]))
            {
                throw Refused();
            }

            var native = StashWorktreeReader.NativePath(lines[i]);
            if (flavor.IsUncOrDevice(native) || !flavor.IsAbsolute(native)
                || realPath(native) is not { } real || flavor.IsUncOrDevice(real))
            {
                throw Refused();
            }

            folders[i] = real;
        }

        // Certainly the same folder: by its real path, or on a drive that stands for a folder.
        var isSame = opened is not null
            && ((realPath(opened) is { } realOpened && flavor.KeysEqual(realOpened, folders[0]))
                || (hasNoLink && !flavor.KeysEqual(flavor.RootAndParts(opened).Root, flavor.RootAndParts(folders[0]).Root)
                    && FolderAbove(folders[0], opened, flavor) is not null));
        return new RepoDirectories(folders[0], folders[1], folders[2], isSame ? opened : null);
    }

    /// <summary><paramref name="cwd"/> without <paramref name="prefix"/>, its way from the top of the worktree
    /// (<c>sub/</c>); null when it does not end with it (a link on the way), or is not on a drive.</summary>
    private static string? TopOf(string cwd, string prefix, PathFlavor flavor)
    {
        if (!flavor.IsAbsolute(cwd) || flavor.IsUncOrDevice(cwd))
        {
            return null;
        }

        var (root, parts) = flavor.RootAndParts(cwd);
        var top = parts.Count - flavor.RootAndParts(prefix).Parts.Count;
        if (top < 0)
        {
            return null;
        }

        var opened = flavor.Resolve(root, string.Join('/', parts.Take(top)));
        return flavor.KeysEqual(flavor.Resolve(opened, prefix), flavor.Standardized(cwd)) ? opened : null;
    }

    /// <summary>The folder that the root of <paramref name="onDrive"/>'s drive stands for, when that is
    /// <paramref name="path"/> elsewhere; null when their last parts differ.</summary>
    private static string? FolderAbove(string path, string onDrive, PathFlavor flavor)
    {
        var (root, parts) = flavor.RootAndParts(path);
        var way = flavor.RootAndParts(onDrive).Parts;
        var above = parts.Count - way.Count;
        return above >= 0 && parts.Skip(above).SequenceEqual(way, flavor.KeyComparer)
            ? flavor.Resolve(root, string.Join('/', parts.Take(above)))
            : null;
    }

    /// <summary><paramref name="printed"/>, the worktree first, with each path on the share of the worktree
    /// <paramref name="opened"/> on that one's drive.</summary>
    private static string[] OnDrive(string[] printed, string opened, PathFlavor flavor)
    {
        if (FolderAbove(printed[0], opened, flavor) is not { } share)
        {
            return printed;
        }

        var drive = flavor.RootAndParts(opened).Root;
        return [.. printed.Select(path =>
            flavor.IsUncOrDevice(path) && flavor.Relative(share, path) is { } way && way.Split('/')[0] != ".."
                ? flavor.Resolve(drive, way)
                : path)];
    }
}

/// <summary>
/// File system watchers on a repo's worktree and git dirs. Changes are classified (<see cref="ScopeOf"/>) and
/// debounced; the callback gets each coalesced scope and the worktree paths behind its
/// <see cref="RefreshScope.Status"/> on a thread-pool thread (callers marshal to their UI thread), or the one-shot gone
/// callback once the worktree's folder is gone. Reads by Histq write nothing in these folders (no optional locks, no
/// index refresh), so a refresh never triggers another one. Dispose it when the repo closes: at most one callback
/// already in flight may still run after it returns, none starts later.
/// </summary>
/// <param name="ownStateDir">Histq's own state folder (its logs), whose changes never count: a repo that contains it
/// (a dotfiles repo in the home folder, a QA run on the Histq checkout) must not refresh on them.</param>
/// <param name="runner">Its guard is told every change in the worktree at once, also those that need no refresh.
/// Only with the worktree on a local drive: a server may leave out changes without an error, and then each command looks
/// at the whole worktree.</param>
/// <param name="isLocalRoot">Whether the root of a drive is that of a local one (null:
/// <see cref="WorkspaceDisk.HostIsLocalRoot"/>).</param>
public sealed class RepoWatcher(
    string? ownStateDir = null, GitRunner? runner = null, Func<string, bool>? isLocalRoot = null) : IDisposable
{
    /// <summary>The quiet time after the last change before the refresh runs.</summary>
    public static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>The most worktree paths handed on with a change; more are not listed (null).</summary>
    public const int MaxPaths = 200;

    /// <summary>Each watcher's buffer: the largest the OS allows, so a burst (a checkout) overflows it rarely.</summary>
    public const int BufferSize = 64 * 1024;

    /// <summary>How long after an own change its late events are told apart by their change time. Later events always
    /// count: a file copied or moved in keeps an older write time, which must not read as covered for good.</summary>
    public static readonly TimeSpan OwnChangeGrace = TimeSpan.FromSeconds(1);

    private readonly string? _ownFiles = ownStateDir is null ? null : WorkspaceDisk.Host.RealPath(ownStateDir) ?? ownStateDir;

    // Every field below is guarded by `_lock`.
    private readonly Lock _lock = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private Timer? _debounce;
    private RepoDirectories? _directories;
    private Action<RefreshScope, IReadOnlyList<string>?>? _onChange;
    private Action? _onGone;
    private RefreshScope _pending;

    /// <summary>
    /// The worktree paths (relative to it, with <c>/</c>) behind the pending <see cref="RefreshScope.Status"/>; null when
    /// it came from anything else (the index, a submodule's state, an overflow) or more than <see cref="MaxPaths"/> paths
    /// changed.
    /// </summary>
    private HashSet<string>? _pendingPaths = new(StringComparer.Ordinal);

    /// <summary>When the last counted change arrived (<see cref="Environment.TickCount64"/>).</summary>
    private long _lastChange;

    private bool _stopped;

    /// <summary>How many own changes are running (<see cref="BeginOwnChange"/>).</summary>
    private int _ownChanges;

    /// <summary>When the last own change ended, in UTC ticks (0: none yet).</summary>
    private long _ownChangeEnd;

    /// <summary>When the last own change ended (<see cref="Environment.TickCount64"/>): change times are compared only
    /// within <see cref="OwnChangeGrace"/> of it.</summary>
    private long _ownChangeEndTick;

    /// <summary>One coarse clock tick (20 ms, in ticks): a write time may be stamped up to this much early, so a change
    /// counts as covered only when it is older than the end of the own change by more than that (an outside write
    /// right after the end still refreshes; an own write in its last tick at worst refreshes once more).</summary>
    private static readonly long CoarseClockTicks = TimeSpan.FromMilliseconds(20).Ticks;

    /// <summary>Whether every watched root keeps exact change times from this machine's clock (NTFS, ReFS, APFS): else
    /// a change's time is unknown and never counts as covered.</summary>
    private bool _exactTimes;

    /// <summary>
    /// Starts watching <paramref name="directories"/> (once; later calls are ignored): one watcher, with its
    /// subfolders, per folder not already inside another (the git dir usually is in the worktree).
    /// <paramref name="onChange"/> gets each coalesced scope and the worktree paths behind its status (null when not
    /// only worktree paths, or too many); it must not throw. <paramref name="onGone"/> runs instead, once, when the
    /// worktree's folder is gone (a worktree removed outside this tab, a deleted repo); nothing is reported after it,
    /// and it must not throw either. Throws when a folder cannot be watched.
    /// </summary>
    public void Start(
        RepoDirectories directories, Action<RefreshScope, IReadOnlyList<string>?> onChange, Action? onGone = null)
    {
        var roots = new List<string>();
        foreach (var path in new[] { directories.Worktree, directories.GitDir, directories.CommonDir })
        {
            if (!roots.Any(root => IsInside(path, root)))
            {
                roots.RemoveAll(root => IsInside(root, path));
                roots.Add(path);
            }
        }

        Exception error;
        List<FileSystemWatcher> failed;
        Timer? debounce;
        lock (_lock)
        {
            if (_stopped || _directories is not null)
            {
                return;
            }

            _directories = directories;
            _onChange = onChange;
            _onGone = onGone;
            _exactTimes = roots.All(HasExactTimes);
            _debounce = new Timer(_ => Fire());
            try
            {
                StartWatchers(roots);
                WatchRoot(directories.Worktree);
                if ((isLocalRoot ?? WorkspaceDisk.HostIsLocalRoot)(PathFlavor.Host.RootAndParts(directories.Worktree).Root))
                {
                    runner?.Watch(directories.Opened, directories.Worktree);
                }

                return;
            }
            catch (Exception caught)
            {
                // A root that cannot be watched: none stays live, and a later Start may try again.
                error = caught;
                failed = [.. _watchers];
                _watchers.Clear();
                debounce = _debounce;
                _debounce = null;
                _directories = null;
                _onChange = null;
                _onGone = null;
                _pending = RefreshScope.None;
            }
        }

        // Outside the lock: a handler in flight waits for it.
        foreach (var watcher in failed)
        {
            watcher.Dispose();
        }

        debounce?.Dispose();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }

    /// <summary>Creates and starts one watcher per root, each kept in <see cref="_watchers"/> as soon as it is made.
    /// Under <see cref="_lock"/>.</summary>
    private void StartWatchers(List<string> roots)
    {
        foreach (var root in roots)
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = BufferSize,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                    | NotifyFilters.Size | NotifyFilters.Attributes,
            };
            // A folder's own "changed" (Windows reports one for the folder a file was added to or removed from) is
            // no change of its own: the file's event counts, so a lock file made in refs/heads stays ignored.
            watcher.Changed += (_, e) =>
            {
                if (!Directory.Exists(e.FullPath))
                {
                    Received(e.FullPath);
                }
            };
            watcher.Created += (_, e) => Received(e.FullPath);
            watcher.Deleted += (_, e) => Received(e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                Received(e.OldFullPath);
                Received(e.FullPath);
            };
            // Changes were dropped (the buffer overflowed) or the folder went away: reload everything.
            watcher.Error += (_, e) => Failed(e.GetException());
            _watchers.Add(watcher);
            watcher.EnableRaisingEvents = true;
        }
    }

    /// <summary>
    /// One more watcher, best effort, on the worktree folder's name in its parent: a watcher on a folder sees nothing
    /// when that folder itself is renamed or deleted, so without it a repo renamed while open would never read as gone
    /// (FSEvents' WatchRoot, RepoWatcher.swift at 76522de). Kept in <see cref="_watchers"/>. Under <see cref="_lock"/>.
    /// </summary>
    private void WatchRoot(string worktree)
    {
        if (Path.GetDirectoryName(worktree) is not { Length: > 0 } parent)
        {
            return;
        }

        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(parent, Path.GetFileName(worktree))
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.DirectoryName,
            };
            watcher.Renamed += (_, _) => Received(null);
            watcher.Deleted += (_, _) => Received(null);
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or PlatformNotSupportedException)
        {
            // Not raising events yet: no handler can be in flight.
            watcher?.Dispose();
        }
    }

    /// <summary>
    /// Marks the start of a write by Histq in the repo (a stage, a commit, a discard). Until the matching
    /// <see cref="EndOwnChange"/> no change counts; at the end the pending refresh is dropped, and a change delivered
    /// within <see cref="OwnChangeGrace"/> after it counts only when it was made after the end. The caller refreshes
    /// once right after <see cref="EndOwnChange"/>, with both <see cref="RefreshScope.Status"/> and
    /// <see cref="RefreshScope.Refs"/> (the scopes dropped here): that refresh reads every change made before it. Calls
    /// nest.
    /// </summary>
    public void BeginOwnChange()
    {
        lock (_lock)
        {
            _ownChanges++;
        }
    }

    /// <summary>Marks the end of the write <see cref="BeginOwnChange"/> started (call it in a <c>finally</c>), right
    /// before the caller's own refresh.</summary>
    public void EndOwnChange()
    {
        lock (_lock)
        {
            if (_ownChanges == 0 || --_ownChanges > 0)
            {
                return;
            }

            _ownChangeEnd = DateTime.UtcNow.Ticks;
            _ownChangeEndTick = Environment.TickCount64;
            _pending = RefreshScope.None;
            _pendingPaths = new HashSet<string>(StringComparer.Ordinal);
        }
    }

    /// <summary>Stops the watchers and drops a pending refresh. Idempotent; also stops a later <see cref="Start"/>.</summary>
    public void Dispose()
    {
        List<FileSystemWatcher> watchers;
        Timer? debounce;
        lock (_lock)
        {
            _stopped = true;
            _onChange = null;
            _onGone = null;
            if (_directories is not null)
            {
                // Before the watchers stop.
                runner?.Watch(null);
            }

            watchers = [.. _watchers];
            _watchers.Clear();
            debounce = _debounce;
            _debounce = null;
        }

        // Outside the lock: a handler in flight waits for it.
        foreach (var watcher in watchers)
        {
            watcher.Dispose();
        }

        debounce?.Dispose();
    }

    /// <summary>
    /// The refresh a change at <paramref name="path"/> needs: git-dir paths first (only HEAD, refs, packed-refs, the
    /// index, the merge, cherry-pick and revert heads and a submodule's state count; objects, logs, worktrees and the
    /// rest are ignored), then any other worktree path is <see cref="RefreshScope.Status"/>. git's lock files
    /// (<c>*.lock</c> in a git dir) never count: git renames a lock over the real file, which is the event that matters.
    /// A worktree file such as <c>Cargo.lock</c> does. Histq's own files (<paramref name="ownFiles"/>) never count.
    /// </summary>
    internal static RefreshScope ScopeOf(string path, RepoDirectories directories, string? ownFiles)
    {
        if (ownFiles is not null && IsInside(path, ownFiles))
        {
            return RefreshScope.None;
        }

        foreach (var dir in new[] { directories.GitDir, directories.CommonDir })
        {
            if (RelativePath(path, dir) is not { } relative)
            {
                continue;
            }

            if (relative.EndsWith(".lock", StringComparison.Ordinal))
            {
                return RefreshScope.None;
            }

            switch (relative)
            {
                case "HEAD" or "packed-refs":
                    return RefreshScope.Refs;
                case "index":
                    return RefreshScope.Status;
                // A merge, cherry-pick or revert started or ended: the status shows the conflicts.
                case "MERGE_HEAD" or "CHERRY_PICK_HEAD" or "REVERT_HEAD":
                    return RefreshScope.Status;
                default:
                    if (relative.StartsWith("refs/", StringComparison.Ordinal))
                    {
                        return RefreshScope.Refs;
                    }

                    // A submodule's HEAD, index or refs moved: its row's state changes. Only in this worktree's git dir
                    // (a linked worktree keeps its own `modules/`).
                    return string.Equals(dir, directories.GitDir, StringComparison.Ordinal) && IsSubmoduleState(relative)
                        ? RefreshScope.Status
                        : RefreshScope.None;
            }
        }

        return IsInside(path, directories.Worktree) ? RefreshScope.Status : RefreshScope.None;
    }

    /// <summary>
    /// Adds the scope of <paramref name="path"/> (null: everything) and restarts the debounce. A change during an own
    /// change, or delivered just after one and made before it ended, is covered by the refresh that follows it and does
    /// not count.
    /// </summary>
    private void Received(string? path)
    {
        TellGuard(path);
        // Read outside the lock (a file system call); only needed just after an own change.
        var changed = path is not null && Volatile.Read(ref _exactTimes) && Volatile.Read(ref _ownChangeEnd) != 0
            && Environment.TickCount64 - Volatile.Read(ref _ownChangeEndTick) <= (long)OwnChangeGrace.TotalMilliseconds
            ? ChangeTime(path)
            : long.MaxValue;
        lock (_lock)
        {
            if (_stopped || _directories is not { } directories || _debounce is null)
            {
                return;
            }

            if (_ownChanges > 0 || changed <= _ownChangeEnd - CoarseClockTicks)
            {
                return;
            }

            if (path is null)
            {
                _pending |= RefreshScope.Status | RefreshScope.Refs;
                _pendingPaths = null;
            }
            else
            {
                var found = ScopeOf(path, directories, _ownFiles);
                if (found == RefreshScope.None)
                {
                    return;
                }

                _pending |= found;
                if (found.HasFlag(RefreshScope.Status) && _pendingPaths is { } paths)
                {
                    // A worktree file, not the index or a submodule's state in a git dir. An ignore or attributes file
                    // changes other paths' status even when it is ignored itself, and a leading `:` would be read as
                    // pathspec magic by `git check-ignore`: these are not listed.
                    var inGitDir = IsInside(path, directories.GitDir) || IsInside(path, directories.CommonDir);
                    var name = Path.GetFileName(path);
                    if (!inGitDir && name is not (".gitignore" or ".gitattributes")
                        && RelativePath(path, directories.Worktree) is { Length: > 0 } relative
                        && !relative.StartsWith(':') && paths.Count < MaxPaths)
                    {
                        paths.Add(relative);
                    }
                    else
                    {
                        _pendingPaths = null;
                    }
                }
            }

            _lastChange = Environment.TickCount64;
            _debounce.Change(DebounceInterval, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>A watcher dropped changes, or it stopped for good after any other error.</summary>
    internal void Failed(Exception error)
    {
        if (error is not InternalBufferOverflowException)
        {
            runner?.Watch(null);
        }

        Received(null);
    }

    /// <summary>A change at <paramref name="path"/> (null: anywhere). What is outside the worktree, such as the git dir
    /// of a linked one, the guard looks at before every git, and in <c>.git</c> git writes all the time.</summary>
    private void TellGuard(string? path)
    {
        if (runner is null || Volatile.Read(ref _directories) is not { } directories)
        {
            return;
        }

        if (path is null)
        {
            runner.Changed(null);
        }
        else if (RelativePath(path, directories.Worktree) is { Length: > 0 } relative
            && !relative.StartsWith(".git/", StringComparison.Ordinal))
        {
            runner.Changed(relative);
        }
    }

    /// <summary>
    /// On a timer thread: hands the coalesced scope on once the changes have been quiet for the interval, or the gone
    /// callback, once, when the worktree's folder is gone (checked after the debounce, so a folder removed and made
    /// again at once does not count). Ported from RepoWatcher.swift at 76522de.
    /// </summary>
    private void Fire()
    {
        Action<RefreshScope, IReadOnlyList<string>?>? onChange;
        RefreshScope scope;
        List<string>? paths;
        string worktree;
        lock (_lock)
        {
            if (_stopped || _pending == RefreshScope.None || _onChange is null || _debounce is null
                || _directories is null)
            {
                return;
            }

            // A change that came in while this tick was already queued: wait for the rest of its quiet time.
            var quiet = Environment.TickCount64 - _lastChange;
            if (quiet < (long)DebounceInterval.TotalMilliseconds)
            {
                _debounce.Change(DebounceInterval - TimeSpan.FromMilliseconds(quiet), Timeout.InfiniteTimeSpan);
                return;
            }

            worktree = _directories.Worktree;
        }

        // Outside the lock (a file system call). Gone also when it cannot be read at all: a folder being deleted while
        // a watcher holds it open reads as denied on Windows until the watcher lets go.
        var gone = !Directory.Exists(worktree);
        Action? onGone = null;
        lock (_lock)
        {
            // Stopped, or another tick fired, meanwhile.
            if (_stopped || _pending == RefreshScope.None || _onChange is null)
            {
                return;
            }

            if (gone)
            {
                // Nothing is reported after it: the watchers stay until Dispose, but every later change is dropped.
                onGone = _onGone;
                _stopped = true;
                _onChange = null;
                _onGone = null;
                _pending = RefreshScope.None;
                _pendingPaths = null;
                onChange = null;
                scope = RefreshScope.None;
                paths = null;
            }
            else
            {
                scope = _pending;
                paths = _pendingPaths?.Order(StringComparer.Ordinal).ToList();
                onChange = _onChange;
                _pending = RefreshScope.None;
                _pendingPaths = new HashSet<string>(StringComparer.Ordinal);
            }
        }

        if (onChange is null)
        {
            onGone?.Invoke();
            return;
        }

        onChange(scope, paths);
    }

    /// <summary>
    /// <c>modules/&lt;name&gt;/HEAD</c>, <c>modules/&lt;name&gt;/index</c> or <c>modules/&lt;name&gt;/refs/…</c>, nested
    /// submodules' too (<c>&lt;name&gt;</c> may hold slashes, so no depth is assumed). Their reflogs (<c>logs/HEAD</c>,
    /// <c>logs/refs/…</c>) match too: git writes them with the HEAD or ref they follow, inside the same debounce.
    /// </summary>
    private static bool IsSubmoduleState(string relative)
    {
        if (!relative.StartsWith("modules/", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts[^1] is "HEAD" or "index" || parts[..^1].Contains("refs", StringComparer.Ordinal);
    }

    /// <summary>
    /// <paramref name="path"/> relative to <paramref name="root"/>, with <c>/</c> between its parts ("" for the root
    /// itself), or null when it is outside.
    /// </summary>
    private static string? RelativePath(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.Ordinal))
        {
            return "";
        }

        var separator = Path.DirectorySeparatorChar;
        var prefix = root.EndsWith(separator) ? root : root + separator;
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var relative = path[prefix.Length..];
        return separator == '/' ? relative : relative.Replace(separator, '/');
    }

    /// <summary>
    /// When <paramref name="path"/> last changed, in UTC ticks: its last write time, which every write sets from the
    /// clock (a rename, move or copy keeps the file's older one, so within <see cref="OwnChangeGrace"/> such a change
    /// can read as covered; after it, every change counts); its folder's when it is gone, which the removal set.
    /// <see cref="long.MaxValue"/> when neither can be read.
    /// </summary>
    private static long ChangeTime(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists || Directory.Exists(path))
            {
                return File.GetLastWriteTimeUtc(path).Ticks;
            }

            var folder = Path.GetDirectoryName(path);
            return folder is not null && Directory.Exists(folder) ? Directory.GetLastWriteTimeUtc(folder).Ticks : long.MaxValue;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return long.MaxValue;
        }
    }

    /// <summary>Whether the volume of <paramref name="root"/> keeps exact change times from this clock (a connected
    /// drive has the server's).</summary>
    private static bool HasExactTimes(string root)
    {
        try
        {
            var drive = new DriveInfo(root);
            return drive.DriveType != DriveType.Network && drive.DriveFormat is var format
                && (format.Equals("NTFS", StringComparison.OrdinalIgnoreCase)
                    || format.Equals("ReFS", StringComparison.OrdinalIgnoreCase)
                    || format.Equals("apfs", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or inside it.</summary>
    private static bool IsInside(string path, string root) => RelativePath(path, root) is not null;
}
