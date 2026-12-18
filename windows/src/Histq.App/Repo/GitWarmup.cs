using System.Diagnostics;
using Histq.Core;

namespace Histq.App.Repo;

/// <summary>
/// What a repo tab needs before its log can be read, started as early as the launch allows: the git executable (one
/// resolution, <c>git --version</c>, shared by every tab and the Welcome page's check) and, for a folder given at launch,
/// its whole session (<see cref="Prestart"/>: read environment, stashes, log), on a worker while XAML starts and the
/// window is made, as the phase 5 spike loaded its log beside the UI's start. Any thread unless said.
/// </summary>
internal static class GitWarmup
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, RepoTabSession> LaunchSessions = new(PathFlavor.Host.KeyComparer);

    /// <summary>The most launch folders whose session starts at launch; the others start when their tab mounts.</summary>
    private const int MaxLaunchSessions = 3;

    /// <summary>The launch's folders are open: no more launch session starts.</summary>
    private static bool _launchClosed;

    /// <summary>The launch sessions started (taken ones too).</summary>
    private static int _launchStarted;

    /// <summary>The last resolution and the gitPath preference it was for.</summary>
    private static (string Override, Task<GitExecutable> Task)? _git;

#if HISTQ_QA
    /// <summary>QA builds: the folders searched for git in place of <see cref="GitExecutable.DefaultDirectories"/>
    /// when no gitPath is set; null searches as usual. <c>-HistqGitSearch none</c> sets it empty (Program.Main, before
    /// the launch's warm-up resolves git), so the search finds nothing and a real
    /// <see cref="GitExecutableErrorKind.NotFound"/> results.</summary>
    private static IReadOnlyList<string>? s_searchDirectories;

    /// <summary>QA builds: replaces the search list (<c>-HistqGitSearch none</c>); set before the first
    /// <see cref="GitAsync"/>, so the kept resolution honours it.</summary>
    public static void OverrideSearchDirectories(IReadOnlyList<string> directories)
    {
        lock (Gate)
        {
            s_searchDirectories = directories;
            _git = null;
        }
    }
#endif

    /// <summary>
    /// Whether the gitPath preference <paramref name="overridePath"/> is a UNC or device path (<c>\\server\share\git.exe</c>):
    /// never run, nor checked on disk (the Welcome page says so, and Choose git… does not save one).
    /// </summary>
    public static bool IsRefusedOverride(string? overridePath) =>
        PathFlavor.Host.IsUncOrDevice(overridePath?.Trim() ?? "");

    /// <summary>
    /// The git of the gitPath preference <paramref name="overridePath"/>: the shared resolution while it is for the same
    /// preference and has not failed (its executable still there); else a new one. Throws as
    /// <see cref="GitExecutable.ResolveAsync"/>; a refused override (<see cref="IsRefusedOverride"/>) fails at once as
    /// not executable, with nothing probed.
    /// </summary>
    public static Task<GitExecutable> GitAsync(string? overridePath, CancellationToken ct = default)
    {
        string key = overridePath?.Trim() ?? "";
        if (IsRefusedOverride(key))
        {
            Task<GitExecutable> refused = Task.FromException<GitExecutable>(GitExecutableError.NotExecutable(key));
            // Marked observed: the launch's warm-up drops it, and an unobserved fault would be logged to crash.log.
            _ = refused.Exception;
            return refused;
        }
        lock (Gate)
        {
            if (_git is not { } known || !string.Equals(known.Override, key, StringComparison.Ordinal)
                || known.Task.IsFaulted || known.Task.IsCanceled
                || (known.Task.IsCompletedSuccessfully && !File.Exists(known.Task.Result.ExecutablePath)))
            {
#if HISTQ_QA
                IReadOnlyList<string>? directories = s_searchDirectories;
                Task<GitExecutable> resolution = Task.Run(() => GitExecutable.ResolveAsync(overridePath, directories));
#else
                Task<GitExecutable> resolution = Task.Run(() => GitExecutable.ResolveAsync(overridePath));
#endif
                // A failure is marked observed (callers still get it): the launch's warm-up drops its task, and with no
                // git found nobody else may wait on this one before the next call replaces it, so its fault would be
                // logged to crash.log.
                _ = resolution.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                _git = (key, resolution);
            }

            return _git.Value.Task.WaitAsync(ct);
        }
    }

    /// <summary>
    /// Starts the session of a launch folder (a launch argument: an existing local folder) right away, on a worker while
    /// XAML starts and the window is made: git resolved, its read environment listed and its log read before its tab
    /// exists. The tab takes it (<see cref="TakeSession"/>) and attaches it to the UI thread, which then gets what it read
    /// meanwhile. Once per folder (as its tab names it: <see cref="PathFlavor.Standardized"/>, as
    /// <see cref="WindowTabs.OpenTab"/> stores it), for the first <see cref="MaxLaunchSessions"/> folders; nothing after
    /// <see cref="ReleaseLaunchSessions"/>. Never throws.
    /// </summary>
    public static void Prestart(string folder, Preferences preferences, string stateRoot)
    {
        if (PathFlavor.Host.IsUncOrDevice(folder))
            return;
        folder = PathFlavor.Host.Standardized(folder);
        lock (Gate)
        {
            if (_launchClosed || LaunchSessions.ContainsKey(folder) || _launchStarted >= MaxLaunchSessions)
                return;
            _launchStarted++;
            try
            {
                var session = new RepoTabSession(
                    folder, preferences, preferences.Get<bool>(PrefKey.GraphFadeOtherWorktrees), stateRoot, null);
                LaunchSessions[folder] = session;
                session.Start();
            }
            catch (Exception error)
            {
                Debug.WriteLine($"GitWarmup: {folder} not started at launch: {error.Message}");
            }
        }
    }

    /// <summary>The launch session of <paramref name="folder"/>, handed over once (the caller hooks its events, then
    /// attaches it); null when there is none. UI thread.</summary>
    public static RepoTabSession? TakeSession(string folder)
    {
        string key = PathFlavor.Host.Standardized(folder);
        lock (Gate)
            return LaunchSessions.Remove(key, out RepoTabSession? session) ? session : null;
    }

    /// <summary>The launch is over (its folders opened or skipped): the launch sessions no tab took stop, and no more
    /// start. UI thread.</summary>
    public static void ReleaseLaunchSessions()
    {
        List<RepoTabSession> left;
        lock (Gate)
        {
            _launchClosed = true;
            left = [.. LaunchSessions.Values];
            LaunchSessions.Clear();
        }

        foreach (RepoTabSession session in left)
            session.Dispose();
    }
}
