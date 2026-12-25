using System.Diagnostics;
using Histq.App.Onboarding;
using Histq.App.Shell;
using Histq.App.Updates;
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
    private UpdateService? _updates;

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

    /// <summary>The updater (Updates/UpdateService.cs), made at launch; null before it. UI thread.</summary>
    internal UpdateService? Updates => _updates;

    protected override async void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
#if HISTQ_QA
        QaTimeline.Mark("onLaunched");
        QaTimeline.WatchFirstFrame();
        // -HistqGitHubStub YES: every hosting request is answered in process, from before the first window opens.
        GitHubStub.InstallIfEnabled();
#endif
        // Demo repositories an earlier run left behind (a quit or crash during the tour) are removed on a worker, never
        // following a link (DemoRepository.Remove's checks); only the tour's demo creation waits for it
        // (OnboardingModel), the onboarding's card shows at once.
        StatePaths paths = StatePaths;
        Task leftoverSweep = Task.Run(() => SweepLeftoverDemos(paths));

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
        // Read here, before any preference write is queued (a write holds the preferences' lock while it saves).
        bool onboardingDone = preferences.Get<bool>(PrefKey.OnboardingDone);
        var recentRepos = new RecentRepos(preferences, PrefKey.RecentRepos);
        // Made before the windows (their quit hook applies a Ready update); its toasts go to the front window.
        var updates = new UpdateService(StatePaths, _dispatcher);
        _updates = updates;
        _windows = new WindowManager(sessionStore, LoadedSession?.Session.Workspaces, preferences, recentRepos)
        {
            LeftoverSweep = leftoverSweep,
            QuitHook = updates.ApplyOnQuit,
        };
        updates.Notify = (kind, title, detail) =>
        {
            if (_windows?.Windows is [var front, ..])
                front.ShowToast(kind, title, detail, null);
        };
        updates.ExitRequested += () => _windows?.QuitAllAsync() ?? Task.FromResult(false);
        Task restored = _windows.Restore(LoadedSession);
        // A folder or workspace file given on the command line (all builds, as on the Mac) opens once the restored
        // windows are open, in this call when they already are (a QA build's -HistqOpen folder too).
        Task launched = _windows.OpenAtLaunchAsync(restored, LaunchEntries);
#if HISTQ_QA
        // The QA flags (Debug/QaFlags.cs) start once the restored windows are open; the tab probes once the launch's
        // folders are open too.
        QaFlags.Read([.. Environment.GetCommandLineArgs().Skip(1)]).Start(_windows, restored, launched, StatePaths);
#endif
        _ = StartLaunchOnboardingAsync(_windows, launched, onboardingDone);
        updates.Start();
        _ = Task.Run(LogRustCore);
    }

    /// <summary>Logs which Rust core this launch runs, or why it could not be loaded, and loads the languages. Worker
    /// thread, since the first use loads the DLL and warms up JSON, which a click would wait for; never throws.</summary>
    private static void LogRustCore()
    {
        try
        {
            Trace.WriteLine($"Histq: Rust core: {NativeCore.BuildInfo}");
            _ = LanguageTable.LanguageForPath("");
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: Rust core not loaded: {error.Message}");
        }
    }

    /// <summary>The launch's sweep of leftover <c>demo-*</c> folders in the state folder's <c>Onboarding</c> folder.
    /// Worker thread; never throws.</summary>
    private static void SweepLeftoverDemos(StatePaths paths)
    {
        try
        {
            DemoRepository.RemoveLeftovers(paths.Directory("Onboarding"));
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: leftover demos not swept ({error.GetType().Name})");
        }
    }

    /// <summary>
    /// The launch's onboarding (the Mac's startLaunchOnboarding, HistqApp.swift at dc864cb), once the restored windows
    /// and the launch's folders are open (<paramref name="launched"/>) and the leftover demos are swept. Without a QA
    /// <c>-HistqOnboarding</c> flag (always in other builds) the first-run gate decides (<see cref="OnboardingGate"/>):
    /// it shows at Welcome on a truly empty state, marks an existing user done without any UI, and stays off for a
    /// state-dir run or a launch with folders. The flag: <c>off</c> does nothing, a step or the tour opens there,
    /// <c>auto</c> runs the gate as if no state dir were set. It starts on the front window, never when a window runs
    /// one already. Its inputs were read at launch (<paramref name="done"/>, the session) or are UI-thread state (the
    /// recent lists): no file read here. UI thread (the awaits resume there); never faults.
    /// </summary>
    private async Task StartLaunchOnboardingAsync(WindowManager windows, Task launched, bool done)
    {
        try
        {
            await launched;
            await windows.LeftoverSweep;
            OnboardingModel.Step step = OnboardingModel.Step.Welcome;
            string? stop = null;
            bool requested = false;
            bool auto = false;
#if HISTQ_QA
            switch (QaFlags.OnboardingFlag)
            {
                case null:
                    break;
                case "off":
                    return;
                case "auto":
                    auto = true;
                    break;
                case "tour":
                    (step, requested) = (OnboardingModel.Step.Tour, true);
                    break;
                case string tour when tour.StartsWith("tour:", StringComparison.Ordinal) && tour.Length > 5:
                    (step, stop, requested) = (OnboardingModel.Step.Tour, tour[5..], true);
                    break;
                case string id when id.All(char.IsAsciiLetterOrDigit):
                    // A step this build does not know does nothing (Mac parity).
                    if (OnboardingModel.FromLaunchId(id) is not { } named)
                        return;
                    (step, requested) = (named, true);
                    break;
                default:
                    Trace.WriteLine("Histq: -HistqOnboarding: unknown value, ignored");
                    break;
            }
#endif
            if (!requested)
            {
                OnboardingGate.Decision decision = OnboardingGate.Decide(
                    done: done,
                    recentRepos: windows.RecentRepos.Paths.Count,
                    recentWorkspaces: windows.RecentWorkspaces.Paths.Count,
                    session: LoadedSession?.Session,
                    stateDirMode: !auto && StatePaths.IsStateDirMode,
                    launchedWithPaths: LaunchEntries is { IsCompletedSuccessfully: true, Result.Count: > 0 },
                    forced: false);
                switch (decision)
                {
                    case OnboardingGate.Decision.MarkDone:
                        _ = windows.SetPreference(PrefKey.OnboardingDone, true);
                        return;
                    case OnboardingGate.Decision.Stay:
                        return;
                }
            }

            if (windows.Windows.Any(window => window.Onboarding is not null) || windows.Windows is not [var first, ..])
                return;
            windows.StartOnboarding(first, step, stop);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Launch onboarding (not started)", error);
        }
    }

    /// <summary>
    /// A second launch on this state folder handed its activation here (on a worker thread): the front window comes
    /// forward at once, and the launch's folders and workspace files open as at a first launch (the same checks and
    /// skips), except while an onboarding runs, which only gets its window forward.
    /// </summary>
    internal void OnRedirectedActivation(object? sender, AppActivationArguments args)
    {
        try
        {
            Task<IReadOnlyList<(string Path, bool IsWorkspace)>>? entries = null;
            if (args is { Kind: ExtendedActivationKind.Launch, Data: Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs launch })
            {
                List<string> arguments = [.. CommandLine.Split(launch.Arguments)];
                // The arguments come without the program name; if one is there anyway, it is not a folder to open.
                if (arguments is [var first, ..] && Environment.ProcessPath is { } exe
                    && string.Equals(Path.GetFileName(first), Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase))
                    arguments.RemoveAt(0);
                IReadOnlyList<string> paths = LaunchFlags.Positional(arguments);
                if (paths.Count > 0)
                    entries = Task.Run(() => WindowManager.LaunchEntries(paths));
            }
            _dispatcher.TryEnqueue(() =>
            {
                if (_windows is not { } windows)
                    return;
                windows.BringForward();
                if (entries is not null && !windows.Windows.Any(window => window.Onboarding is not null))
                    _ = windows.OpenAtLaunchAsync(Task.CompletedTask, entries);
            });
        }
        catch (Exception error)
        {
            CrashLog.Recovered("OnRedirectedActivation (second launch's arguments not opened)", error);
            _dispatcher.TryEnqueue(() => _windows?.BringForward());
        }
    }
}
