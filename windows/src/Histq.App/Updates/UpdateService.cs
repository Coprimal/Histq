using System.Diagnostics;
using System.Runtime.InteropServices;
using Histq.App.Shell;
using Histq.Core;
using Histq.Core.Updates;
using Microsoft.UI.Dispatching;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Histq.App.Updates;

/// <summary>Where an update check stands.</summary>
internal enum UpdateState { Idle, Checking, Downloading, Ready, UpToDate, Failed }

/// <summary>
/// Updates through Velopack (the Mac's Sparkle, App/Updater.swift at dc864cb): the GitHub releases of Histq that carry
/// this architecture's Windows feed only (<see cref="WindowsReleasesSource"/>). It is on only in a copy Velopack
/// installed (Setup.exe), by this precedence: a QA build is off (<c>-HistqFakeUpdate</c> only pretends a Ready "9.9.9",
/// with no request); a build Velopack did not install is off; in state-dir mode (<c>HISTQ_DATA_ROOT</c>) it is off, as
/// on the Mac; a <c>UPDATE_URL_OVERRIDE</c> build (the <c>-dev</c> packs, for QA) reads the feed from
/// <c>HISTQ_UPDATE_URL</c> (also in state-dir mode) and is off without it. When on, it checks 10 s after launch and once a
/// day; a found update downloads in the background, then waits as Ready (the Update button and the Help item offer
/// "Install Update and Relaunch"). It installs on the button, or when Histq quits (<see cref="ApplyOnQuit"/>): never at
/// startup (Program turns Velopack's auto-apply off). Velopack's work runs on the thread pool; the state, its events and
/// the toasts are on the UI thread. Logs carry type names only, never a URL or a path.
/// </summary>
internal sealed class UpdateService : IDisposable
{
    /// <summary>The Help item's tooltip and the About line when updates are off (the Mac's).</summary>
    public const string OffTooltip = "Updates are off in this build.";

    private const string RepoUrl = "https://github.com/Coprimal/Histq";
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(1);

    private readonly DispatcherQueue _dispatcher;
    private readonly UpdateManager? _manager;
    private readonly DispatcherQueueTimer _timer;
    private VelopackAsset? _pending;
    private bool _restartOnQuit;
    private bool _exitPending;
    private bool _applied;
    private bool _disposed;

    public UpdateService(StatePaths paths, DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _timer = dispatcher.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += (t, _) =>
        {
            t.Stop();
            _ = CheckAsync(userInitiated: false);
        };
#if HISTQ_QA
        // QA builds never update; -HistqFakeUpdate only shows the Update button (no request, nothing to install).
        _manager = null;
        if (Environment.GetCommandLineArgs().Contains("-HistqFakeUpdate", StringComparer.Ordinal))
        {
            PendingVersion = "9.9.9";
            State = UpdateState.Ready;
        }
        Log("off in a QA build");
#else
        _manager = CreateManager(paths);
#endif
    }

    /// <summary>The state, the pending version or the last result changed. UI thread.</summary>
    public event Action? Changed;

    /// <summary>Install and Relaunch: Histq is to quit, so the updater can replace it. Completes with whether the quit
    /// went ahead (false: cancelled or not entered, so nothing restarts). UI thread.</summary>
    public event Func<Task<bool>>? ExitRequested;

    /// <summary>Shows a toast: the manual check's "up to date" or its failure (set by the app). UI thread.</summary>
    public Action<ToastKind, string, string?>? Notify { get; set; }

    /// <summary>Updates are on in this build (an installed copy that may check); false shows the Help item disabled.</summary>
    public bool IsEnabled => _manager is not null;

    public UpdateState State { get; private set; }

    /// <summary>The downloaded version, sanitized for display; null until one is ready.</summary>
    public string? PendingVersion { get; private set; }

    /// <summary>The Update button shows: an update is Ready (also the fake one of a QA build).</summary>
    public bool UpdateAvailable => State == UpdateState.Ready && PendingVersion is not null;

    /// <summary>The Help item's title (the Mac's menuTitle).</summary>
    public string MenuTitle => UpdateAvailable ? "Install Update and Relaunch" : "Check for Updates…";

    /// <summary>Whether the Help item is enabled: a check may start, or a Ready update may install.</summary>
    public bool CanAct => IsEnabled && (CanCheck || UpdateAvailable);

    /// <summary>A check may start now (on, and no check or download running, no update waiting).</summary>
    public bool CanCheck =>
        IsEnabled && State is not (UpdateState.Checking or UpdateState.Downloading or UpdateState.Ready);

    /// <summary>The About line's state text, or null when there is nothing to say yet.</summary>
    public string? StatusText => State switch
    {
        _ when !IsEnabled && !UpdateAvailable => OffTooltip,
        UpdateState.Checking => "Checking for updates…",
        UpdateState.Downloading => "Downloading the update…",
        UpdateState.Ready => $"Update available: {PendingVersion}",
        UpdateState.UpToDate => "Histq is up to date.",
        UpdateState.Failed => "Could not check for updates.",
        _ => null,
    };

    /// <summary>Starts the automatic checks when updates are on. UI thread.</summary>
    public void Start() => Schedule(FirstCheckDelay);

    /// <summary>Check for Updates (Help, About): a check now; the result shows as a toast. UI thread.</summary>
    public void CheckNow()
    {
        if (CanCheck)
            _ = CheckAsync(userInitiated: true);
    }

    /// <summary>
    /// Install Update and Relaunch: Histq quits (<see cref="ExitRequested"/>: history saved, unsaved text asked) and
    /// <see cref="ApplyOnQuit"/> then hands the update to Velopack's updater with a restart. A QA build's fake update
    /// does nothing. UI thread.
    /// </summary>
    public void ApplyAndRestart()
    {
        if (_manager is null || _pending is null || State != UpdateState.Ready || _exitPending)
            return;
        _ = RequestExitAsync();
    }

    /// <summary>Restarts only when the quit really proceeds: a Cancel of the unsaved-text ask leaves a later plain quit plain.</summary>
    private async Task RequestExitAsync()
    {
        _exitPending = true;
        _restartOnQuit = true;
        bool quit = false;
        try
        {
            quit = ExitRequested is { } request && await request();
        }
        catch (Exception error)
        {
            Log($"exit request failed, {error.GetType().Name}");
        }

        _exitPending = false;
        if (!quit)
            _restartOnQuit = false;
    }

    /// <summary>
    /// Histq is ending (the last window closed): a Ready update is handed to Velopack's updater, which waits for the
    /// exit, applies it silently and restarts Histq only after <see cref="ApplyAndRestart"/>. Once; never throws. UI thread.
    /// </summary>
    public void ApplyOnQuit()
    {
        if (_manager is null || _pending is null || State != UpdateState.Ready || _applied)
            return;
        _applied = true;
        try
        {
            _manager.WaitExitThenApplyUpdates(_pending, silent: true, restart: _restartOnQuit);
            Log($"applying {PendingVersion} after exit");
        }
        catch (Exception error)
        {
            Log($"not applied, {error.GetType().Name}");
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
    }

    /// <summary>
    /// Checks the feed, then downloads a newer version. A failure is logged with its type only and shown as
    /// <see cref="UpdateState.Failed"/>; an automatic check that fails says nothing until the user looks.
    /// </summary>
    private async Task CheckAsync(bool userInitiated)
    {
        if (_manager is not { } manager || !CanCheck)
            return;
        SetState(UpdateState.Checking);
        try
        {
            UpdateInfo? update = await Task.Run(manager.CheckForUpdatesAsync);
            if (_disposed)
                return;
            if (update is null)
            {
                Log("up to date");
                SetState(UpdateState.UpToDate);
                if (userInitiated)
                    Notify?.Invoke(ToastKind.Success, "Histq is up to date", null);
                return;
            }

            SetState(UpdateState.Downloading);
            await Task.Run(() => manager.DownloadUpdatesAsync(update));
            if (_disposed)
                return;
            _pending = update.TargetFullRelease;
            PendingVersion = ReleaseSelector.SanitizedVersion(_pending.Version.ToString());
            Log($"{PendingVersion} ready");
            if (PendingVersion is null)
                Fail(userInitiated);
            else
                SetState(UpdateState.Ready);
        }
        catch (Exception error)
        {
            Log($"check failed{(userInitiated ? "" : " (automatic)")}, {error.GetType().Name}");
            if (!_disposed)
                Fail(userInitiated);
        }
        finally
        {
            if (!_disposed && State != UpdateState.Ready)
                Schedule(CheckInterval);
        }
    }

    private void Fail(bool userInitiated)
    {
        SetState(UpdateState.Failed);
        if (userInitiated)
            Notify?.Invoke(ToastKind.Failure, "Could not check for updates", "Check your internet connection and try again.");
    }

    /// <summary>Sets the state and raises <see cref="Changed"/> on the UI thread (a continuation may run elsewhere).</summary>
    private void SetState(UpdateState state)
    {
        void Apply()
        {
            State = state;
            Changed?.Invoke();
        }

        if (_dispatcher.HasThreadAccess)
            Apply();
        else
            _dispatcher.TryEnqueue(Apply);
    }

    /// <summary>The next automatic check after <paramref name="delay"/>, while updates are on and nothing is ready.</summary>
    private void Schedule(TimeSpan delay)
    {
        _timer.Stop();
        if (!IsEnabled || State == UpdateState.Ready)
            return;
        _timer.Interval = delay;
        _timer.Start();
    }

#if !HISTQ_QA
    /// <summary>The manager when this build may update (the precedence in the class summary), else null; never throws.</summary>
    private static UpdateManager? CreateManager(StatePaths paths)
    {
        try
        {
            // Asked before any source exists: a build Velopack did not install builds none.
            if (VelopackLocator.Current.CurrentlyInstalledVersion is null)
            {
                Log("off, not an installed copy");
                return null;
            }

#if UPDATE_URL_OVERRIDE
            if (Environment.GetEnvironmentVariable("HISTQ_UPDATE_URL") is not { Length: > 0 } url)
            {
                Log("off, override build without HISTQ_UPDATE_URL");
                return null;
            }

            IUpdateSource source = new SimpleWebSource(url);
#else
            if (paths.IsStateDirMode)
            {
                Log("off, state-dir mode");
                return null;
            }

            IUpdateSource source = new WindowsReleasesSource(RepoUrl, $"win-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}");
#endif
            var manager = new UpdateManager(source);
            return manager.IsInstalled ? manager : null;
        }
        catch (Exception error)
        {
            // A broken install or an unreadable feed URL: no updates, never a failed launch.
            Log($"not available, {error.GetType().Name}");
            return null;
        }
    }
#endif

    private static void Log(string message) => Trace.WriteLine($"Histq: updates: {message}");
}

/// <summary>
/// Velopack's GitHub source over the releases that carry this channel's feed only (<see cref="ReleaseSelector"/>):
/// Velopack's own reads the 10 newest releases, which the macOS-only releases of the shared repository can fill.
/// Anonymous (the public API), so assets come by their browser download URLs, as in Velopack.
/// </summary>
internal sealed class WindowsReleasesSource(string repoUrl, string channel)
    : GithubSource(repoUrl, accessToken: null, prerelease: false)
{
    protected override async Task<GithubRelease[]> GetReleases(bool includePrereleases)
    {
        var url = new Uri(GetApiBaseUrl(RepoUri), $"repos{RepoUri.AbsolutePath}/releases?per_page={ReleaseSelector.PageSize}");
        string json = await Downloader.DownloadString(url.ToString(), GetRequestHeaders("application/vnd.github.v3+json"))
            .ConfigureAwait(false);
        return [.. ReleaseSelector.WindowsReleases(ReleaseSelector.Parse(json), channel, includePrereleases).Select(r => new GithubRelease
        {
            Name = r.Name ?? r.TagName,
            Prerelease = r.Prerelease,
            PublishedAt = r.PublishedAt?.UtcDateTime,
            Assets = [.. (r.Assets ?? []).Select(a => new GithubReleaseAsset
            {
                Name = a.Name,
                Url = a.Url,
                BrowserDownloadUrl = a.BrowserDownloadUrl,
                ContentType = a.ContentType,
            })],
        })];
    }
}
