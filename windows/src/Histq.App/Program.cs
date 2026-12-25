using System.Security.Cryptography;
using System.Text;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Velopack;

namespace Histq.App;

/// <summary>
/// The entry point (the csproj defines DISABLE_XAML_GENERATED_MAIN): one instance per state folder (a second launch on
/// the same folder hands its activation to the first and exits), the saved session read off the UI thread while XAML
/// starts, then what the generated Main does. Velopack's hooks run before all of it. QA builds start
/// <c>SpikeHarness</c> with the launch arguments.
/// </summary>
public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // First, before anything else: Velopack runs its install, update and uninstall hooks here and exits. The startup
        // auto-apply is off so a second launch cannot replace the running instance (updates apply on the Update button or
        // on quit). The hooks write and remove the .histqws association (per user, only for Velopack's own layout).
        VelopackApp.Build()
            .SetAutoApplyOnStartup(false)
            .OnAfterInstallFastCallback(_ => RegisterAssociation())
            .OnAfterUpdateFastCallback(_ => RegisterAssociation())
            .OnBeforeUninstallFastCallback(_ => Histq.Platform.SystemServices.FileAssociation.Unregister())
            .Run();
        WinRT.ComWrappersSupport.InitializeComWrappers();
        // Before the first git starts: its processes inherit the mode, so a stopped clone shows no system error box.
        Histq.Platform.SystemServices.ErrorDialogs.SuppressCriticalErrorBoxes();

#if HISTQ_QA
        IReadOnlyList<string> stateArguments = args;
#else
        // Builds without QA flags ignore -HistqStateDir (StatePaths.Resolve).
        IReadOnlyList<string> stateArguments = [];
#endif
        StatePaths paths = StatePaths.Resolve(stateArguments, Environment.GetEnvironmentVariable);
        CrashLog.Install(paths);
        // Links are read from their reparse data (a link to a share is refused before anything follows it), before the
        // first path check below.
        WorkspaceDisk.WindowsReparseReader = Histq.Platform.IO.ReparsePoint.Read;

        AppInstance instance = AppInstance.FindOrRegisterForKey(InstanceKey(paths));
        if (!instance.IsCurrent)
        {
            // The redirect runs on a worker and Main waits for it (a pumping wait on this STA thread), as in the
            // Windows App SDK's single-instance sample.
            AppActivationArguments activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            Task.Run(() => instance.RedirectActivationToAsync(activation).AsTask()).Wait();
            return;
        }

        // The first window asks the Rust core for its keys, its tabs' order and their icons.
        _ = Task.Run(WarmUpRustCore);

        // Load probes every tab's folder on disk: a worker reads it while XAML starts; OnLaunched waits for it before
        // it makes the first window.
        Task<SessionStore.Loaded?> sessionLoad = Task.Run(() =>
        {
            paths.Prepare();
            return SessionStore.Load(SessionStore.In(paths));
        });
        // The preferences (the recent repos), read on a worker once the state folder exists.
        Task<Preferences> preferencesLoad = sessionLoad.ContinueWith(
            _ => Preferences.Load(Preferences.In(paths)),
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);

        // The launch's folders (and workspace files), checked on a worker while XAML starts, so OnLaunched can open them
        // in the same call as the restored windows; once the preferences (gitPath) are read too, git is resolved and each
        // launch folder's session starts (its log read) while XAML starts, its tab taking it over (GitWarmup).
        List<string> launchPaths = [.. LaunchFlags.Positional(args)];
#if HISTQ_QA
        if (QaFlags.OpenFolder(args) is { } openFolder)
            launchPaths.Add(openFolder);
        // -HistqGitSearch none: git is searched in no folder (a real NotFound when no gitPath is set). Set here, before
        // the warm-up below resolves git, since that resolution is kept.
        if (string.Equals(new LaunchFlags(args).String("-HistqGitSearch"), "none", StringComparison.Ordinal))
            GitWarmup.OverrideSearchDirectories([]);
#endif
        Task<IReadOnlyList<(string Path, bool IsWorkspace)>> launchEntries =
            Task.Run(() => WindowManager.LaunchEntries(launchPaths));
        _ = Task.WhenAll(preferencesLoad, launchEntries).ContinueWith(
            _ =>
            {
                if (!preferencesLoad.IsCompletedSuccessfully || !launchEntries.IsCompletedSuccessfully)
                    return;
                Preferences preferences = preferencesLoad.Result;
                _ = GitWarmup.GitAsync(preferences.Get<string>(PrefKey.GitPath));
                foreach ((string path, bool isWorkspace) in launchEntries.Result)
                {
                    if (!isWorkspace)
                        GitWarmup.Prestart(path, preferences, paths.Root);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);

        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            // Application.Current keeps it alive, as in the XAML-generated Main.
            var app = new App
            {
                StatePaths = paths, SessionLoad = sessionLoad, PreferencesLoad = preferencesLoad, LaunchEntries = launchEntries,
            };
            CrashLog.Watch(app);
            instance.Activated += app.OnRedirectedActivation;
#if HISTQ_QA
            // Loads its dump at once; waits for the main window (OnLaunched) before it touches it.
            SpikeHarness.Start(args);
#endif
        });
    }

    /// <summary>Logs which Rust core this launch runs, or why it could not be loaded, and makes the first calls: they
    /// load the DLL, warm up JSON and get what never changes. Worker thread, so the UI thread waits at most for the rest
    /// of a call already under way; never throws.</summary>
    private static void WarmUpRustCore()
    {
        try
        {
            System.Diagnostics.Trace.WriteLine($"Histq: Rust core: {NativeCore.BuildInfo}");
            _ = ShortcutCommands.Reserved;
            _ = KeyCombo.Parse("@k");
            _ = CustomIcon.Prefix;
            _ = LanguageTable.LanguageForPath("");
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.WriteLine($"Histq: Rust core not loaded: {error.Message}");
        }
    }

    /// <summary>
    /// Writes the association for the installed exe, only when this process runs from Velopack's layout
    /// (<c>...\Histq\current\Histq.exe</c>); anything else (a hook run from another folder) writes nothing.
    /// </summary>
    private static void RegisterAssociation()
    {
        string? exe = Environment.ProcessPath;
        string? folder = Path.GetFileName(Path.GetDirectoryName(exe));
        if (exe is not null && string.Equals(folder, "current", StringComparison.OrdinalIgnoreCase))
            Histq.Platform.SystemServices.FileAssociation.Register(exe);
        else
            System.Diagnostics.Trace.WriteLine($"Histq: association not written, the hook runs from {exe}");
    }

    /// <summary>
    /// The single-instance key of a state folder: a hash of its full path without a trailing separator, case-folded
    /// (Windows paths are case-insensitive), so <c>C:\X</c> and <c>c:\x\</c> share one instance. A hash, as the key
    /// names a system object, where a backslash is not allowed.
    /// </summary>
    private static string InstanceKey(StatePaths paths)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.Root)).ToUpperInvariant();
        return "Histq-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)), 0, 16);
    }
}
