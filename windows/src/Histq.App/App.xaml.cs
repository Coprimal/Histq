using System.Diagnostics;
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace Histq.App;

/// <summary>
/// The application: dark theme only (App.xaml), the saved session's windows opened once it is read (WindowManager), the
/// launch's folder and workspace arguments opened after them, and the session saved when the last window closes (quit).
/// </summary>
public partial class App : Application
{
    private readonly DispatcherQueue _dispatcher;
    private WindowManager? _windows;

    public App()
    {
        InitializeComponent();
        _dispatcher = DispatcherQueue.GetForCurrentThread();
    }

    /// <summary>The state folder (set by Program).</summary>
    internal StatePaths StatePaths { get; init; } = null!;

    /// <summary>The saved session's read, started by Program off the UI thread.</summary>
    internal Task<SessionStore.Loaded?> SessionLoad { get; init; } = null!;

    /// <summary>The preferences' read, started by Program off the UI thread.</summary>
    internal Task<Preferences> PreferencesLoad { get; init; } = null!;

    /// <summary>The launch's folders and workspace files, checked by Program on a worker.</summary>
    internal Task<IReadOnlyList<(string Path, bool IsWorkspace)>> LaunchEntries { get; init; } = null!;

    /// <summary>The session read at launch, or null when there is none.</summary>
    internal SessionStore.Loaded? LoadedSession { get; private set; }

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
#if HISTQ_QA
        QaTimeline.Mark("onLaunched");
        QaTimeline.WatchFirstFrame();
        // -HistqGitHubStub YES: every hosting request is answered in process, from before the first window opens.
        GitHubStub.InstallIfEnabled();
#endif
        // Program started the reads before XAML; by now they have (nearly always) finished, and no window exists yet.
        // Awaited, never waited on: a slow disk holds back the first window, not the UI thread. The awaits resume on the
        // UI thread (its SynchronizationContext, set by Program).
        LoadedSession = await SessionLoad;

        // Made here, on the UI thread, so its debounce runs on this thread's context.
        // A failed write is reported on the writer thread (during quit's Flush too): logged there in full, one Recovered
        // entry in crash.log (once per kind of error), and shown as a generic toast on the UI thread without waiting for
        // it (the error names the state path and so the user).
        var sessionStore = new SessionStore(SessionStore.In(StatePaths))
        {
            SessionWriteFailed = (message, error) =>
            {
                Trace.WriteLine($"Histq: {message}: {error}");
                CrashLog.Recovered(message, error);
                _dispatcher.TryEnqueue(() => _windows?.ShowSessionWriteFailed());
            },
        };

        Preferences preferences = await PreferencesLoad;
        var recentRepos = new RecentRepos(preferences, PrefKey.RecentRepos);
        _windows = new WindowManager(sessionStore, LoadedSession?.Session.Workspaces, preferences, recentRepos);
        Task restored = _windows.Restore(LoadedSession);
        // A folder or workspace file given on the command line (all builds, as on the Mac) opens once the restored
        // windows are open, in this call when they already are (a QA build's -HistqOpen folder too).
        Task launched = _windows.OpenAtLaunchAsync(restored, LaunchEntries);
#if HISTQ_QA
        // The QA flags (Debug/QaFlags.cs) start once the restored windows are open; the tab probes once the launch's
        // folders are open too.
        QaFlags.Read([.. Environment.GetCommandLineArgs().Skip(1)]).Start(_windows, restored, launched, StatePaths);
#else
        _ = launched;
#endif
    }

    /// <summary>
    /// A second launch on this state folder handed its activation here (on a worker thread): bring the front window
    /// forward. Its arguments (a folder to open) are not handled yet.
    /// </summary>
    internal void OnRedirectedActivation(object? sender, AppActivationArguments args)
    {
        Trace.WriteLine($"Histq: activation redirected from a second launch ({args.Kind}); its arguments are ignored");
        _dispatcher.TryEnqueue(() => _windows?.BringForward());
    }
}
