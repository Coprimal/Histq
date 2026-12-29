using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Histq.App.Graph;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI.Dispatching;

namespace Histq.App.Repo;

/// <summary>One line of the footer's Activity log (ActivityEntry, App/Repo/RepoSession.swift 542-552 at d4011a0): an
/// operation's outcome as its toast said it, stamped when it was raised: its <paramref name="Kind"/>, its
/// <paramref name="Title"/>, its <paramref name="Detail"/> (a failure's hint, a warning's text, a success's what changed)
/// and a failure's whole <paramref name="Message"/> (git's output). Plain values, redacted
/// (<see cref="DisplayText.RedactUrlCredentials"/>), not sanitized: the log sanitizes what it shows.</summary>
internal sealed record ActivityEntry(DateTimeOffset Date, ToastKind Kind, string Title, string? Detail, string? Message);

/// <summary>
/// A repo tab's log and graph rows (ported from RepoSession's load pipeline in App/Repo/RepoSession.swift at 6fa6d40:
/// loadLog, loadWorktrees, readWorktrees, refreshWorktrees). Off the UI thread it resolves git
/// (<see cref="GitExecutable.ResolveAsync"/> with the gitPath preference) and loads the log with
/// <see cref="RepoLoader"/> (the read base environment, its driver listing shared through one
/// <see cref="ReadEnvironmentCache"/>): the status and the stashes beside the history, the WIP, other worktrees' and stash
/// rows laid out around the commits, in the commitOrder preference's order and the laneColors preference's coloring.
/// Every git process joins <see cref="ChildProcessJob.Shared"/>, so none outlives the app.
/// <para>
/// The graph gets <see cref="GraphData"/> on the UI thread through <see cref="Loaded"/>: the first page's snapshot as
/// soon as it is laid out, then the complete one, then one per reload; only the latest one waiting is handed out. A
/// failure of the first load is <see cref="Failed"/> (a message for the graph area); a later failure keeps the graph.
/// </para>
/// <para>
/// The refs are read beside each load (<see cref="RefReader"/>, the same read environment) and become the commits'
/// badges (<see cref="RefBadge.For"/>), handed out with the rows: with the first page when they are read by then, with
/// the complete log always. The refs themselves, the worktree list and the snapshot's stashes go out in the same
/// <see cref="GraphData"/>, which the sidebar lists (no read of its own).
/// </para>
/// <para>
/// After the first log, the worktree list is read with each other worktree's change count, in its own folder with its
/// own read environment (never a bare, missing, network or device one); the other worktrees with changes get a WIP row
/// (a reload lays them out). After the first log the repo is watched (<see cref="RepoWatcher"/>, Histq's own state
/// folder ignored): a refs or log change is <see cref="RefreshRefs"/> (the log reloaded, the worktrees read again), a
/// status change <see cref="RefreshStatus"/>; while the tab is hidden (<see cref="SetShown"/>) they are held until it
/// shows, as on the Mac. <see cref="RefreshOnShow"/> (the tab shown again) runs them and reads the worktrees
/// again, as on the Mac (and, when the repo could not be watched, checks the status, the stashes and the refs). Requests
/// queue: one read runs at a time, and requests made meanwhile run once after it.
/// </para>
/// <para>
/// The graph's view (hidden, soloed and pinned branches, hide stale: <see cref="RepoViewState"/>) is the repo layout's:
/// a workspace's own is given at construction, else the folder's own file is read before the first load
/// (<see cref="ViewLoaded"/>); <see cref="SetView"/> hands a changed one over and reloads. Each load reads the log
/// through <see cref="LogFilter.For"/> of the view against the refs (read first when the view is not empty, so a hidden
/// branch never shows); when the refs read with it give another filter, the log is read once more. The badges leave the
/// hidden refs out; <see cref="GraphData.Refs"/> keeps them all (the sidebar lists them). The snapshot keeps every
/// commit's text raw (subject, body, author, email, committer: <see cref="DisplayText.Sanitize"/> is lossy), so the
/// search, Copy Message, Amend and Edit message read it as git wrote it; the graph rows, their UI Automation names, the
/// detail panel and the toasts sanitize it where they draw it. The badges' names are sanitized when they are made.
/// </para>
/// </summary>
internal sealed partial class RepoTabSession : IDisposable
{
    /// <summary>The most lines of git's stderr a message shows (#1).</summary>
    private const int MaxMessageLines = 20;

    /// <summary>The most text elements of one of those lines (#1: a hostile hook can print one huge line).</summary>
    private const int MaxMessageLineLength = 500;

    /// <summary>The driver listings of every tab's read environment (it is keyed by folder, git and environment).</summary>
    private static readonly ReadEnvironmentCache ReadCache = new();

    /// <summary>Puts every git process in the app's job; null when Windows refused to make the job (logged once).</summary>
    private static readonly Lazy<Action<Process>?> OnStarted = new(JoinJob);

    /// <summary>The launch timeline's marks (QA builds: <c>QaTimeline</c>, the load probe's breakdown); null otherwise.</summary>
#if HISTQ_QA
    private static readonly Action<string>? Mark = QaTimeline.Mark;
#else
    private static readonly Action<string>? Mark = null;
#endif

    private readonly string _path;
    private readonly Preferences _preferences;
    /// <summary>Other worktrees' commits fade (graphFadeOtherWorktrees): set on the UI thread, read by the pump.</summary>
    private volatile bool _fadeWorktrees;

    /// <summary>The lane coloring given by <see cref="SetGraphLook"/> (under _gate); null: the laneColors
    /// preference's.</summary>
    private GraphLayout.Coloring? _coloring;
    private readonly string? _ownStateDir;

    /// <summary>The graph's view (under _gate): the layout's last one; null until given or read.</summary>
    private RepoViewState? _view;

    /// <summary>The folder's own view file was read (or not needed): the pump's.</summary>
    private bool _viewRead;

    /// <summary>The view read from the folder's file, waiting for the UI thread (under _gate).</summary>
    private RepoViewState? _pendingView;

    /// <summary>The filter the last log was read with (the pump's): the badges leave its hidden refs out.</summary>
    private LogFilter _filter = LogFilter.None;
    /// <summary>The UI thread's queue (under _gate); null for a session started before its tab exists, whose data waits
    /// until <see cref="Attach"/>.</summary>
    private DispatcherQueue? _dispatcher;
    private readonly CancellationTokenSource _cancel = new();

    /// <summary>Guards the requests and the data waiting for the UI thread.</summary>
    private readonly Lock _gate = new();

    // Requests (under _gate): what the next pass of the pump does, and whether it runs.
    private bool _loadWanted;
    private bool _worktreesWanted;
    private bool _checkWanted;
    private bool _statusWanted;

    // While the tab is hidden (under _gate): it is, and the watcher's and the writes' refreshes held until it shows.
    private bool _hidden;
    private bool _heldLoad;
    private bool _heldStatus;

    // The status reads' serials (under _gate): the last request that reads the status (a load, a status read or a
    // check) and the last ended pass's (the serial when it took its requests). A write's optimistic moves end once a
    // pass that took its refresh ended; a request that does not read the status (the worktrees alone) takes no serial,
    // so it never releases them.
    private int _statusRequests;
    private int _doneSerial;

    /// <summary>A write's moves wait for <see cref="_doneSerial"/> to reach their refresh, or a stash write for its data
    /// (under _gate): a pass that ends then queues a drain, which releases them on the UI thread.</summary>
    private bool _releaseWanted;

    /// <summary>The repo's watcher (under _gate): set once it watches; null before, or when it could not.</summary>
    private RepoWatcher? _watcher;
    private bool _pumping;

    // Waiting for the UI thread (under _gate): the latest data, or the first load's failure; a drain is queued.
    private GraphData? _pending;
    private string? _failure;
    private bool _drainQueued;

    /// <summary>The folder is gone: <see cref="FolderGone"/> waits for the UI thread (under _gate).</summary>
    private bool _gone;

    /// <summary><see cref="FolderGone"/> was raised (UI thread): at most once.</summary>
    private bool _goneRaised;

    /// <summary>The operation in progress and the conflicted paths waiting for the UI thread, when they changed (under
    /// _gate; null: no news).</summary>
    private RepoState.Snapshot? _pendingOperation;

    /// <summary>The operation in progress and the conflicted paths as last read (the pump's); null before the first
    /// read.</summary>
    private RepoState.Snapshot? _operationRead;

    /// <summary>A changed read not handed over yet (the pump's): <see cref="Post"/> moves it to
    /// <see cref="_pendingOperation"/> under the same lock as the data, so both go out in one drain; a pass that posts
    /// no data moves it when it ends (<see cref="PassEnded"/>).</summary>
    private RepoState.Snapshot? _stagedOperation;

    /// <summary>The serial of the pass whose read gave <see cref="_pending"/>'s stashes (under _gate).</summary>
    private int _pendingSerial;

    /// <summary>The serial of the pass whose read gave the stashes last handed out (UI thread): a stash write's
    /// <see cref="StashesStale"/> ends only once it reaches the write's refresh.</summary>
    private int _shownSerial;

    /// <summary>The serial of the last pass that ended (read or failed) as a drain handed it out, with the operation
    /// state it read (UI thread): <see cref="PassesHandedOut"/> tells when it grows.</summary>
    private int _drainedDone;

    /// <summary><see cref="_drainedDone"/> grew. UI thread.</summary>
    private event Action? PassesHandedOut;

    // The pump's own (one pass at a time): git, the loader, the folders, the last complete snapshot and worktrees.
    private RepoLoader? _loader;
    private GitRunner? _runner;
    private IReadOnlyDictionary<string, string>? _base;
    private RepoDirectories? _directories;

    // The pump's own: the running pass's serial, and that of the pass whose read gave _complete's stashes (a pass that
    // only hands out _complete again, or fails, leaves it).
    private int _passSerial;
    private int _readSerial;

    /// <summary>The repo's folders cannot be resolved (a bare or network repo): not tried again.</summary>
    private bool _noDirectories;
    private RepoSnapshot? _complete;
    private IReadOnlyList<WorktreeInfo> _worktrees = [];
    private bool _worktreesRead;
    private WorktreeFade? _fade;
    private Refs? _refs;
    private IReadOnlyDictionary<string, RefBadge[]>? _badges;

    /// <summary>The index of the last refs handed out with data (<see cref="RefIndexOf"/>): made by the pump, read on
    /// the UI thread (Volatile).</summary>
    private RefIndex? _refIndex;
    private int _generation;
    private bool _shownAny;
    private bool _watchTried;

    // UI thread only (a launch session's Start runs on a worker before any UI thread sees it).
    private bool _disposed;
    private bool _started;

    // HEAD's reach (UI thread): the last one computed, and the run in flight with the log and HEAD it is for.
    private HeadReachMap? _reach;
    private (ReachKey Key, CancellationTokenSource Cancel)? _reachRun;

    /// <param name="path">The tab's folder: a repo tab that is not missing (and never a received UNC or device path,
    /// which <see cref="TabContentHost"/> shows as "Repo not found").</param>
    /// <param name="preferences">The app's preferences, read off the UI thread only.</param>
    /// <param name="fadeWorktrees">Other worktrees' commits fade (graphFadeOtherWorktrees): their reach is computed
    /// (<see cref="SetGraphLook"/> changes it).</param>
    /// <param name="ownStateDir">Histq's own state folder: the watcher ignores its changes (a repo holding it).</param>
    /// <param name="dispatcher">The UI thread's queue, where every event is raised; null for a session started at launch,
    /// before its tab exists (<see cref="GitWarmup.Prestart"/>): nothing is raised until <see cref="Attach"/>.</param>
    /// <param name="view">The graph's view the workspace holds for this repo; null to read the folder's own file
    /// (<see cref="RepoViewState.FileFor"/> under <paramref name="ownStateDir"/>).</param>
    public RepoTabSession(
        string path, Preferences preferences, bool fadeWorktrees, string? ownStateDir, DispatcherQueue? dispatcher,
        RepoViewState? view = null)
    {
        _view = view;
        _path = path;
        _preferences = preferences;
        _fadeWorktrees = fadeWorktrees;
        _ownStateDir = ownStateDir;
        _dispatcher = dispatcher;
        // Subscribed first, so logged before any toast handler runs (and before the Notifications level filters it).
        WriteFailed += problem => LogActivity(problem.Kind, problem.Title, problem.Detail, problem.Message);
        OperationSucceeded += (title, detail) => LogActivity(ToastKind.Success, title, detail, null);
    }

    /// <summary>The most outcomes <see cref="Activity"/> keeps (RepoSession.activityLimit at d4011a0).</summary>
    internal const int ActivityLimit = 500;

    /// <summary>The longest failure message an <see cref="ActivityEntry"/> keeps, in text elements (git's stderr can be
    /// long; the log keeps <see cref="ActivityLimit"/> of them).</summary>
    private const int ActivityMessageLength = 20_000;

    private List<ActivityEntry> _activity = [];

    /// <summary>The outcomes of this tab's operations, newest first (the footer's Activity log, ported from
    /// RepoSession.activity at d4011a0): every failure, warning and success toast its writes raised
    /// (<see cref="WriteFailed"/>, <see cref="OperationSucceeded"/>), whatever the Notifications level shows. In memory
    /// for the tab's life once <see cref="UseActivityLog"/> gave it the tab's log, at most <see cref="ActivityLimit"/>.
    /// UI thread.</summary>
    internal IReadOnlyList<ActivityEntry> Activity => _activity;

    /// <summary>
    /// Takes its tab's log (<see cref="Shell.WindowManager"/> keeps one per tab, as the Mac's lives as long as its tab's
    /// RepoSession at d4ecc67; M11 task 10.3): this session's outcomes so far go on top of it, and every later one goes
    /// into it, so a layout unmounted to keep fewer alive (which disposes its session) finds the log again once mounted.
    /// Nothing when it already logs there. UI thread.
    /// </summary>
    internal void UseActivityLog(List<ActivityEntry> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (ReferenceEquals(log, _activity))
            return;
        log.InsertRange(0, _activity);
        if (log.Count > ActivityLimit)
            log.RemoveRange(ActivityLimit, log.Count - ActivityLimit);
        _activity = log;
    }

    /// <summary>An outcome was put on top of <see cref="Activity"/>. UI thread.</summary>
    internal event Action<ActivityEntry>? ActivityLogged;

    /// <summary>The titles of the operations still running, oldest first (the Activity log's running rows), each
    /// redacted (<see cref="DisplayText.RedactUrlCredentials"/>: a checkout's target can hold a URL); raw otherwise
    /// (sanitize to show). UI thread.</summary>
    internal IReadOnlyList<string> RunningTitles =>
        [.. _running.Select(operation => DisplayText.RedactUrlCredentials(operation.Title))];

    /// <summary>Optimize Repository's title: its running status, its toasts and its Activity log entries.</summary>
    internal const string OptimizeTitle = "Optimize repository";

    /// <summary>The Optimize Repository running in this tab; null when none. UI thread.</summary>
    private RunningOperation? _optimizing;

    /// <summary>Optimize Repository runs in this tab: its menu items and palette row are off, as it is outside the write
    /// lane and a second one would redo the work or fail on git's lock (RepoMenus.repository, GraphMenus.swift 1155-1172
    /// at d4ecc67). UI thread.</summary>
    internal bool IsOptimizing => _optimizing is not null;

    /// <summary>
    /// Optimize Repository, confirmed by the caller (the Mac's Write.optimizeRepository, RepoSession.swift 6436-6438 and
    /// 6727-6729 at d4ecc67): <see cref="GitOperations.OptimizeRepositoryAsync"/> off the UI thread, outside the write
    /// lane and not through <see cref="RunAsync{T}"/>, so the tab's other writes run meanwhile, Undo and Redo stay as
    /// they are and the last not-undoable reason is kept (it changes nothing undo covers). Its title shows in
    /// <see cref="RunningTitle"/> from the click's frame; then a success toast ("Repository optimized: …") or the
    /// failure's. Nothing when one already runs or the tab closed. True when it went through. UI thread; returns there.
    /// </summary>
    internal async Task<bool> OptimizeRepositoryAsync()
    {
        if (_disposed || _optimizing is not null)
            return false;
        var operation = new RepoOperation(OptimizeTitle);
        RunningOperation running = BeginRunning(OptimizeTitle);
        _optimizing = running;
        try
        {
            CancellationToken ct = _cancel.Token;
            await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                // Before the operations: the tab's write environment follows its profile.
                await ProfileResolved.WaitAsync(ct).ConfigureAwait(false);
                GitOperations ops = await WriteOperationsAsync(operation).ConfigureAwait(false);
                await ops.OptimizeRepositoryAsync().ConfigureAwait(false);
            }, CancellationToken.None);
            if (!_disposed)
                OperationSucceeded?.Invoke(OptimizeTitle, "Repository optimized: history and the graph load faster.");
            return true;
        }
        catch (Exception error)
        {
            if (!_disposed && error is not OperationCanceledException)
                WriteFailed?.Invoke(Failure(operation, error));
            return false;
        }
        finally
        {
            _optimizing = null;
            EndRunning(running);
        }
    }

    /// <summary>
    /// Adds an outcome on top of <see cref="Activity"/>, dropping the oldest past <see cref="ActivityLimit"/>
    /// (logActivity at d4011a0). Stored redacted (<see cref="DisplayText.RedactUrlCredentials"/> on the raw text, the
    /// toast's own path, so no URL's userinfo is kept), the message only for a failure, as the toast keeps it. Raw
    /// otherwise: the Activity log sanitizes what it shows. UI thread.
    /// </summary>
    private void LogActivity(ToastKind kind, string title, string? detail, string? message)
    {
        string? kept = kind != ToastKind.Failure || string.IsNullOrWhiteSpace(message)
            ? null
            : DisplayText.Capped(DisplayText.RedactUrlCredentials(message).Trim(), ActivityMessageLength);
        var entry = new ActivityEntry(
            DateTimeOffset.Now, kind, DisplayText.RedactUrlCredentials(title),
            string.IsNullOrWhiteSpace(detail) ? null : DisplayText.RedactUrlCredentials(detail), kept);
        _activity.Insert(0, entry);
        if (_activity.Count > ActivityLimit)
            _activity.RemoveRange(ActivityLimit, _activity.Count - ActivityLimit);
        try
        {
            ActivityLogged?.Invoke(entry);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.ActivityLogged", error);
        }
    }

    /// <summary>
    /// The UI thread's queue for a session started without one (at launch): what it read meanwhile is raised from now
    /// on. Hook the events first. UI thread; nothing for a session that has its queue.
    /// </summary>
    public void Attach(DispatcherQueue dispatcher)
    {
        bool queue;
        lock (_gate)
        {
            if (_dispatcher is not null)
                return;
            _dispatcher = dispatcher;
            queue = !_drainQueued
                && (_pending is not null || _failure is not null || _pendingView is not null
                    || _pendingOperation is not null || _gone);
            if (queue)
                _drainQueued = true;
        }

        if (queue)
            Enqueue();
    }

    /// <summary>The graph's rows, worktrees and fading: a first page, a complete log or a reload. UI thread.</summary>
    public event Action<GraphData>? Loaded;

    /// <summary>The refs of the last data handed out (<see cref="Loaded"/>) that had them (a first page may not); null
    /// before. The command bar's branch capsule reads them when its tab is selected again. UI thread.</summary>
    internal Refs? ShownRefs { get; private set; }

    /// <summary>The log of the last data handed out (<see cref="Loaded"/>); null before. Catch Up looks the clicked
    /// commit up in it at the click (the Mac's <c>log.value</c>). UI thread.</summary>
    internal RepoSnapshot? ShownSnapshot { get; private set; }

    /// <summary>The first rows were handed out (git is resolved then): the tools may be selected
    /// (<see cref="SelectTool"/>). UI thread.</summary>
    internal bool HasRows { get; private set; }

    /// <summary>The first load failed: the message to show (sanitized). UI thread.</summary>
    public event Action<string>? Failed;

    /// <summary>The repo's folder is gone (a worktree removed outside this tab, a deleted repo): seen by the watcher,
    /// or by the first pass of a tab first shown after. Raised once, last in its drain: the tab then shows "Repo not
    /// found" and this session is disposed. UI thread. Ported from RepoSession.folderGone, RepoSession.swift at
    /// 76522de.</summary>
    internal event Action? FolderGone;

    /// <summary>The folder's own saved view, read before the first load when none was given (raised before the first
    /// <see cref="Loaded"/>); not raised when <see cref="SetView"/> came first. UI thread.</summary>
    public event Action<RepoViewState>? ViewLoaded;

    /// <summary>The commits HEAD reaches in the last log handed out, for the graph's Shift press; null until computed,
    /// and maybe for an older log or HEAD while a new one is (<see cref="HeadReachMap.IsFor"/>). UI thread.</summary>
    public HeadReachMap? Reach => _reach;

    /// <summary>The graph's view changed (a Hide, Solo, Pin, Show All…): the log is read again through it. UI
    /// thread.</summary>
    public void SetView(RepoViewState view)
    {
        lock (_gate)
            _view = view;
        Request(load: true);
    }

    /// <summary>Settings › Appearance changed the fading (<paramref name="fade"/>, graphFadeOtherWorktrees) or the lane
    /// coloring (<paramref name="coloring"/>, given here since its preference may not be written yet): the log is read
    /// again, quietly (a hidden tab's waits until it shows), so the faded commits and the lanes' colors follow. UI
    /// thread.</summary>
    public void SetGraphLook(bool fade, GraphLayout.Coloring coloring)
    {
        _fadeWorktrees = fade;
        lock (_gate)
            _coloring = coloring;
        Request(load: true, holdWhileHidden: true);
    }

    /// <summary>Starts the load on a worker and the auto-fetch timer (RepoTabSession.Network.cs); at most once. Call on
    /// the UI thread after hooking the events.</summary>
    public void Start()
    {
        if (_started || _disposed)
            return;
        _started = true;
        Mark?.Invoke("sessionStart");
        Request(load: true, worktrees: true);
        StartAutoFetch();
    }

    /// <summary>The refs changed (a commit, a checkout, a branch or worktree added or removed): reloads the log and
    /// reads the worktrees again. Any thread.</summary>
    public void RefreshRefs() => Request(load: true, worktrees: true);

    /// <summary>The working tree or the index changed: reads the status and the stashes again; a WIP or stash row that
    /// comes or goes reloads the log, other changes only update the WIP row's counts. Any thread.</summary>
    public void RefreshStatus() => Request(status: true);

    /// <summary>The tab is shown again: reads the worktrees again (another worktree's files may have changed in its
    /// own tab; the watcher follows only this worktree's), as on the Mac. Without a watcher (it could not start), it also
    /// checks the status, the stashes and the refs. Any thread.</summary>
    public void RefreshOnShow()
    {
        bool watching, load, status;
        lock (_gate)
        {
            watching = _watcher is not null;
            (load, status) = (_heldLoad, _heldStatus);
            _heldLoad = _heldStatus = false;
        }

        Request(load: load, worktrees: true, check: !watching, status: status);
    }

    /// <summary>The tab is shown (true) or hidden: while hidden, the watcher's refreshes are held, as on the Mac, and
    /// run once <see cref="RefreshOnShow"/> comes; the code host's lists follow it too (RepoTabSession.Hosting.cs). A
    /// hidden tab's AI result card closes and its job stops (<see cref="CloseAI"/>; the card is over the window, not in
    /// the tab). UI thread.</summary>
    public void SetShown(bool shown)
    {
        if (!shown)
            CloseAI();
        lock (_gate)
            _hidden = !shown;
        HostingShownChanged(shown);
    }

    /// <summary>Stops the AI chat's turn, the reads (their git processes are killed), the auto-fetch timer and the code
    /// host's store, and raises nothing more. UI thread; the tab closed, or its layout was unmounted (keep-alive) or its
    /// window closed.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        // First: the chat's running turn stops before its stream sends anything more.
        DisposeAIChat();
        StopReach();
        StopTool();
        RepoWatcher? watcher;
        lock (_gate)
        {
            // Not disposed itself: the pump may still read its token.
            _cancel.Cancel();
            watcher = _watcher;
            _watcher = null;
            // The log is freed even when something still holds the session; a running pump drops its own as it ends.
            if (!_pumping)
                _complete = null;
        }

        ShownSnapshot = null;
        _reach = null;
        StopAutoFetch();
        StopHosting();
        watcher?.Dispose();
    }

    /// <summary>
    /// Queues a pass with these reads; returns the status serial a pass must have taken to have read the status after
    /// this call (a request without a status read leaves the serial as it is). With
    /// <paramref name="holdWhileHidden"/> (a write's own refresh, #25; the watcher's callback holds its own the same
    /// way) a hidden tab holds the load and the status read until <see cref="RefreshOnShow"/>, whose request then has
    /// that serial or a later one.
    /// </summary>
    private int Request(
        bool load = false, bool worktrees = false, bool check = false, bool status = false, bool holdWhileHidden = false)
    {
        int serial;
        lock (_gate)
        {
            if (!_started || _cancel.IsCancellationRequested)
                return _statusRequests + 1;
            if (holdWhileHidden && _hidden)
            {
                _heldLoad |= load;
                _heldStatus |= status;
                return _statusRequests + 1;
            }

            serial = load || status || check ? ++_statusRequests : _statusRequests;
            _loadWanted |= load;
            _worktreesWanted |= worktrees;
            _checkWanted |= check;
            _statusWanted |= status;
            if (_pumping)
                return serial;
            _pumping = true;
        }

        CancellationToken ct = _cancel.Token;
        _ = Task.Run(() => PumpAsync(ct), CancellationToken.None);
        return serial;
    }

    /// <summary>Runs the requests one pass at a time until none is left. Never throws.</summary>
    private async Task PumpAsync(CancellationToken ct)
    {
        while (true)
        {
            bool load, worktrees, check, status;
            int serial;
            lock (_gate)
            {
                (load, worktrees, check, status) = (_loadWanted, _worktreesWanted, _checkWanted, _statusWanted);
                _loadWanted = _worktreesWanted = _checkWanted = _statusWanted = false;
                if (ct.IsCancellationRequested || !(load || worktrees || check || status))
                {
                    _pumping = false;
                    if (ct.IsCancellationRequested)
                        _complete = null;
                    return;
                }

                serial = _statusRequests;
            }

            _passSerial = serial;
            try
            {
                await PassAsync(load, worktrees, check, status, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                if (ct.IsCancellationRequested)
                    continue;
                if (_complete is null && !_shownAny)
                    PostFailure(Message(error));
                else
                    Debug.WriteLine($"RepoTabSession: refresh failed: {error.Message}");
            }
            finally
            {
                PassEnded(serial);
            }
        }
    }

    /// <summary>A pass ended (read or failed): a write's moves waiting for it are released on the UI thread.</summary>
    private void PassEnded(int serial)
    {
        RepoState.Snapshot? staged = _stagedOperation;
        _stagedOperation = null;
        lock (_gate)
        {
            _doneSerial = serial;
            // A changed operation that went out with no data (a pass that posted none) is handed out now.
            if (staged is not null)
                _pendingOperation = staged;
            if (!(_releaseWanted || _pendingOperation is not null) || _drainQueued)
                return;
            _drainQueued = true;
        }

        Enqueue();
    }

    /// <summary>One pass: the log (first load or reload; the watcher starts beside the first one), the status check,
    /// then the worktrees; a change in the other worktrees with changes reloads the log once more.</summary>
    private async Task PassAsync(bool load, bool worktrees, bool check, bool status, CancellationToken ct)
    {
        // Set up once: a folder already gone (a tab first shown after it went) runs no git. Ported from
        // RepoSession.swift at 76522de.
        if (_loader is null && !Directory.Exists(_path))
        {
            PostFolderGone();
            return;
        }

        await PrepareAsync(ct).ConfigureAwait(false);
        ReadView();
        if (_complete is null)
            load = true;
        // The status read next reads the operation beside it: read once per pass.
        if (!load && check && _complete is not null
            && await ChangedAsync(_complete, readOperation: !status, ct).ConfigureAwait(false))
        {
            load = true;
        }

        if (!load && status && _complete is not null && await StatusChangedAsync(_complete, ct).ConfigureAwait(false))
            load = true;
        // The watcher starts beside the first load, so a change made while it reads is queued for the next pass.
        Task watching = _watchTried ? Task.CompletedTask : StartWatcherAsync(ct);
        try
        {
            if (load)
                await LoadAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await watching.ConfigureAwait(false);
        }

        if (!worktrees || _complete is null)
            return;
        // Null: this worktree's folder is not known this pass (a timeout); the list waits for the next read.
        if (await ReadWorktreesAsync(ct).ConfigureAwait(false) is not { } list)
            return;
        bool rowsChanged = !Dirty(list).SequenceEqual(_complete.Worktrees);
        // The first list read is handed out even when it is empty: the sidebar's Worktrees card waits for it.
        bool listChanged = !list.SequenceEqual(_worktrees) || !_worktreesRead;
        Volatile.Write(ref _worktrees, list);
        _worktreesRead = true;
        if (rowsChanged)
        {
            await LoadAsync(ct).ConfigureAwait(false);
        }
        else if (listChanged)
        {
            // Only counts or worktrees without a row changed: the same rows, other labels, badges and reach.
            _fade = Fade(_complete, ct);
            _badges = Badges();
            Post(Data(_complete, _fade));
        }
    }

    /// <summary>
    /// Resolves git (the app's shared resolution, <see cref="GitWarmup"/>, started at launch), its runner and the read
    /// base environment, once; then reads the folder's read environment once, so the log, the refs and the watcher that
    /// start next all find it cached instead of each listing it at the same time.
    /// </summary>
    private async Task PrepareAsync(CancellationToken ct)
    {
        if (_loader is not null)
            return;
        GitExecutable git = await GitWarmup.GitAsync(_preferences.Get<string>(PrefKey.GitPath), ct).ConfigureAwait(false);
        Mark?.Invoke("gitResolved");
        var runner = new GitRunner(git, OnStarted.Value);
        Dictionary<string, string> @base = GitInvocation.BaseEnvironment(gitExecutable: git.ExecutablePath);
        _runner = runner;
        _base = @base;
        await ReadEnvironmentAsync(_path, ct).ConfigureAwait(false);
        Mark?.Invoke("readEnv");
        _loader = new RepoLoader(runner, _path, @base, ReadCache, Mark);
    }

    /// <summary>Reads the folder's own view file once, unless a view was given or set; it goes to the UI thread before
    /// the first rows.</summary>
    private void ReadView()
    {
        if (_viewRead)
            return;
        _viewRead = true;
        lock (_gate)
        {
            if (_view is not null)
                return;
        }

        RepoViewState read = _ownStateDir is null
            ? RepoViewState.Empty
            : RepoViewState.Load(RepoViewState.FileFor(_ownStateDir, _path));
        lock (_gate)
        {
            if (_view is not null)
                return;
            _view = read;
            _pendingView = read;
            if (_drainQueued)
                return;
            _drainQueued = true;
        }

        Enqueue();
    }

    /// <summary>What the graph leaves out for <paramref name="view"/> against the last refs; none before they are read.</summary>
    private LogFilter FilterFor(RepoViewState view) =>
        view.Equals(RepoViewState.Empty) || _refs is not { } refs ? LogFilter.None : LogFilter.For(view, refs);

    /// <summary>
    /// Loads the log through the view's filter (<see cref="LoadOnceAsync"/>); when the refs read beside it give another
    /// filter (a branch made, deleted or moved), once more with the new one.
    /// </summary>
    private async Task LoadAsync(CancellationToken ct)
    {
        RepoViewState view;
        lock (_gate)
            view = _view ?? RepoViewState.Empty;
        LogFilter used = await LoadOnceAsync(view, ct).ConfigureAwait(false);
        if (!FilterFor(view).Equals(used))
            await LoadOnceAsync(view, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Loads the log once: the whole history the first time (its first page handed out as soon as it is laid out), else a
    /// reload from the last complete snapshot (only the new commits when that can be proven safe). Returns the filter it
    /// was read with.
    /// </summary>
    private async Task<LogFilter> LoadOnceAsync(RepoViewState view, CancellationToken ct)
    {
        int generation = ++_generation;
        LogReader.Order order = RepoLoader.OrderFrom(_preferences.Get<string>(PrefKey.CommitOrder));
        GraphLayout.Coloring? given;
        lock (_gate)
            given = _coloring;
        GraphLayout.Coloring coloring = given ?? RepoLoader.ColoringFrom(_preferences.Get<string>(PrefKey.LaneColors));
        IReadOnlyList<Worktree> dirty = Dirty(_worktrees);
        RepoSnapshot? previous = _complete;
        RepoSnapshot snapshot;
        // The refs beside the log: the first page has the badges only when they are read by then (it never waits for
        // them), the complete log always.
        Task<Refs?> refs = ReadRefsAsync(ct);
        // The operation in progress beside them: with the first page when read by then, with the complete log always.
        Task<RepoState.Snapshot?> operation = ReadOperationStateAsync(ct);
        // A saved view needs the refs before the log: a hidden branch never shows, even on the first page.
        if (!view.Equals(RepoViewState.Empty) && _refs is null)
            _refs = await refs.ConfigureAwait(false);
        LogFilter filter = FilterFor(view);
        _filter = filter;
        if (previous is null)
        {
            snapshot = await _loader!.LoadAsync(
                generation, filter, dirty, order, coloring,
                firstPage: page =>
                {
                    if (refs.IsCompletedSuccessfully)
                    {
                        _refs = refs.Result ?? _refs;
                        _badges = Badges();
                    }

                    if (operation.IsCompletedSuccessfully)
                        StageOperation(operation.Result);
                    _shownAny = true;
                    Post(Data(page, null));
                    return Task.CompletedTask;
                },
                ct).ConfigureAwait(false);
        }
        else
        {
            snapshot = await _loader!.ReloadAsync(previous, generation, filter, dirty, order, coloring, ct)
                .ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        _refs = await refs.ConfigureAwait(false) ?? _refs;
        _badges = Badges();
        StageOperation(await operation.ConfigureAwait(false));
        _complete = snapshot;
        _readSerial = _passSerial;
        _shownAny = true;
        _fade = Fade(_complete, ct);
        Post(Data(_complete, _fade));
        return filter;
    }

    /// <summary>The status, the stash list or the refs are not those <paramref name="snapshot"/> and its badges were
    /// made from. Unchanged, the operation in progress is read too with <paramref name="readOperation"/> (false: the
    /// pass's status read reads it next).</summary>
    private async Task<bool> ChangedAsync(RepoSnapshot snapshot, bool readOperation, CancellationToken ct)
    {
        // As the loader reads them: a bare repo's are an empty status and no stash, the same each time (the status
        // compares by value, entry by entry), so only its refs can tell a change.
        Task<(WorkingStatus Status, IReadOnlyList<Stash> Stashes)> read = _loader!.StatusAndStashesAsync(ct);
        Task<Refs?> refs = ReadRefsAsync(ct);
        await Task.WhenAll(read, refs).ConfigureAwait(false);
        (WorkingStatus status, IReadOnlyList<Stash> stashes) = await read.ConfigureAwait(false);
        bool changed = !Equals(status, snapshot.Status)
            || !stashes.SequenceEqual(snapshot.Stashes)
            || await refs.ConfigureAwait(false) is { } readRefs && !readRefs.Equals(_refs);
        // A reload reads the operation beside the log; else it is read here, after the status (it goes out when the
        // pass ends).
        if (!changed && readOperation)
            StageOperation(await ReadOperationStateAsync(ct).ConfigureAwait(false));
        return changed;
    }

    /// <summary>
    /// The status and stashes read again: true when the WIP or stash rows they give are not <paramref name="snapshot"/>'s
    /// (the log is reloaded); else a changed status (the WIP row's counts) is handed out with the same rows.
    /// </summary>
    private async Task<bool> StatusChangedAsync(RepoSnapshot snapshot, CancellationToken ct)
    {
        // As the loader reads them (a bare repo: an empty status, no stash), with the operation in progress beside
        // them: it is handed out with the status's data, so the banner changes with the WIP's Conflicted card. An
        // operation can also stop or end with the same status (an empty cherry-pick): then it goes out alone.
        Task<(WorkingStatus Status, IReadOnlyList<Stash> Stashes)> read = _loader!.StatusAndStashesAsync(ct);
        Task<RepoState.Snapshot?> operation = ReadOperationStateAsync(ct);
        await Task.WhenAll(read, operation).ConfigureAwait(false);
        (WorkingStatus status, IReadOnlyList<Stash> stashes) = await read.ConfigureAwait(false);
        StageOperation(await operation.ConfigureAwait(false));
        if (!RepoLoader.SyntheticRows(status, stashes, snapshot.Worktrees).SequenceEqual(snapshot.Synthetic)
            || !stashes.SequenceEqual(snapshot.Stashes))
        {
            return true;
        }

        if (!Equals(status, snapshot.Status))
        {
            _complete = snapshot with { Status = status };
            _readSerial = _passSerial;
            Post(Data(_complete, _fade));
        }
        else
        {
            // The same entries: a file's content may still have changed (the open editor's disk check).
            EnqueueStatusRead();
        }

        return false;
    }

    /// <summary>
    /// Starts watching the repo's worktree and git dirs (<see cref="RepoWatcher"/>), once: a refs or log change reloads
    /// the log and the worktrees, a status change reads the status again. A repo that cannot be watched is not, without
    /// a word (as on the Mac); the tab then refreshes only when shown again. Folders not resolved this time (a timeout,
    /// git not started) are tried again by the next pass.
    /// </summary>
    private async Task StartWatcherAsync(CancellationToken ct)
    {
        _watchTried = true;
        try
        {
            Dictionary<string, string> env = await ReadEnvironmentAsync(_path, ct).ConfigureAwait(false);
            if (await DirectoriesAsync(env, ct).ConfigureAwait(false) is not { } directories)
            {
                // Not resolved this time (a timeout, git not started or refused): the next pass tries again.
                _watchTried = _noDirectories;
                return;
            }

            var watcher = new RepoWatcher(_ownStateDir, _runner);
            watcher.Start(directories, OnWatcherChange, PostFolderGone);
            lock (_gate)
            {
                if (!_cancel.IsCancellationRequested)
                {
                    _watcher = watcher;
                    return;
                }
            }

            watcher.Dispose();
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Debug.WriteLine($"RepoTabSession: the repo is not watched: {error.Message}");
        }
    }

    /// <summary>The watcher's callback (a pool thread; never throws): queues the refresh its scope needs.</summary>
    private void OnWatcherChange(RefreshScope scope, IReadOnlyList<string>? paths)
    {
        bool load = (scope & (RefreshScope.Refs | RefreshScope.Log)) != 0;
        bool status = !load && (scope & RefreshScope.Status) != 0;
        lock (_gate)
        {
            if (_hidden)
            {
                _heldLoad |= load;
                _heldStatus |= status;
                return;
            }
        }

        if (load)
            RefreshRefs();
        else if (status)
            RefreshStatus();
    }

    /// <summary>The operation in progress and the conflicted paths (<see cref="RepoState.ReadAsync"/>, two git processes)
    /// with the read environment; null when they could not be read (the banner keeps the last ones) or the repo has no
    /// worktree folder to read them in (a bare or network repo). Throws only a cancellation.</summary>
    private async Task<RepoState.Snapshot?> ReadOperationStateAsync(CancellationToken ct)
    {
        if (_noDirectories)
            return null;
        try
        {
            Dictionary<string, string> env = await ReadEnvironmentAsync(_path, ct).ConfigureAwait(false);
            return await RepoState.ReadAsync(_runner!, _path, env, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Debug.WriteLine($"RepoTabSession: the operation in progress not read: {error.Message}");
            return null;
        }
    }

    /// <summary>Keeps <paramref name="read"/> for the UI thread when its operation, its conflicted paths or its labels
    /// differ from the last read (the snapshot's record equality compares the list by reference, so never that): it
    /// goes out with the next data posted, or when the pass ends. Null (not read) changes nothing. The pump's.</summary>
    private void StageOperation(RepoState.Snapshot? read)
    {
        if (read is null || SameOperation(read, _operationRead))
            return;
        _operationRead = read;
        _stagedOperation = read;
    }

    /// <summary>The same operation with the same conflicted paths, in the same order, and the same labels (the banner's
    /// title names them: a rebase that goes on to its next stop replays another commit).</summary>
    internal static bool SameOperation(RepoState.Snapshot? a, RepoState.Snapshot? b) =>
        a is null || b is null
            ? a is null && b is null
            : a.Operation == b.Operation && a.ConflictedPaths.SequenceEqual(b.ConflictedPaths, StringComparer.Ordinal)
              && a.Labels == b.Labels;

    /// <summary>The refs and HEAD (<see cref="RefReader"/>) with the read environment; null when they could not be
    /// read (the graph keeps the last badges). Throws only a cancellation.</summary>
    private async Task<Refs?> ReadRefsAsync(CancellationToken ct)
    {
        try
        {
            Dictionary<string, string> env = await ReadEnvironmentAsync(_path, ct).ConfigureAwait(false);
            return await RefReader.ReadAsync(_runner!, _path, env, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Debug.WriteLine($"RepoTabSession: refs not read: {error.Message}");
            return null;
        }
    }

    /// <summary>The badges of the last refs read but those the log's filter hides, with the branches checked out in the
    /// other worktrees (and in the linked ones) marked; null before the refs are read.</summary>
    private IReadOnlyDictionary<string, RefBadge[]>? Badges()
    {
        if (_refs is not { } all)
            return null;
        IReadOnlySet<string> hidden = _filter.Hidden;
        Refs refs = hidden.Count == 0
            ? all
            : all with
            {
                LocalBranches = [.. all.LocalBranches.Where(branch => !hidden.Contains(branch.RefName))],
                RemoteBranches = [.. all.RemoteBranches.Where(branch => !hidden.Contains(branch.RefName))],
                Tags = [.. all.Tags.Where(tag => !hidden.Contains(tag.RefName))],
            };
        var other = new HashSet<string>(StringComparer.Ordinal);
        var linked = new HashSet<string>(StringComparer.Ordinal);
        foreach (WorktreeInfo info in _worktrees)
        {
            if (info.Worktree.Branch is not { } branch)
                continue;
            if (!info.IsCurrent)
                other.Add(branch);
            if (!info.Worktree.IsMain)
                linked.Add(branch);
        }

        return RefBadge.For(refs, other, linked);
    }

    /// <summary>
    /// <c>git worktree list</c> here, then each other worktree's status in its own folder, with the read environment
    /// built for that folder. A worktree whose status cannot be read gets no counts rather than failing the list; bare,
    /// missing (prunable), network and device ones are not read. The tab's own worktree is the one whose real path is
    /// this repo's top folder (none in a bare or network repo, whose top folder is not resolved).
    /// </summary>
    private async Task<IReadOnlyList<WorktreeInfo>?> ReadWorktreesAsync(CancellationToken ct)
    {
        Dictionary<string, string> env = await ReadEnvironmentAsync(_path, ct).ConfigureAwait(false);
        // A bare repo (no top folder) or a network one (never probed): no worktree is this tab's own. Folders not
        // resolved this time (a timeout): no list, rather than one with this tab's own worktree as another's.
        RepoDirectories? directories = await DirectoriesAsync(env, ct).ConfigureAwait(false);
        if (directories is null && !_noDirectories)
            return null;
        string? current = directories?.Worktree;
        WorktreeList list = await StashWorktreeReader.WorktreesAsync(_runner!, _path, env, ct).ConfigureAwait(false);
        if (list.Refused > 0)
            Debug.WriteLine($"RepoTabSession: {list.Refused} worktree(s) with a network, device or relative path left out");
        WorktreeInfo[] infos = await Task.WhenAll(list.Select(worktree => InfoAsync(worktree, current, ct)))
            .ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return infos;
    }

    private async Task<WorktreeInfo> InfoAsync(Worktree worktree, string? current, CancellationToken ct)
    {
        PathFlavor flavor = PathFlavor.Host;
        if (!MayProbe(worktree.Path) || LocalWorktreeFolder(worktree) is not { } real)
            return new WorktreeInfo(worktree, false, null);
        if (current is not null && flavor.KeysEqual(real, current))
            return new WorktreeInfo(worktree, true, null);
        if (!Directory.Exists(real))
            return new WorktreeInfo(worktree, false, null);
        try
        {
            Dictionary<string, string> env = await ReadEnvironmentAsync(real, ct).ConfigureAwait(false);
            WorkingStatus status = await StatusReader.ReadAsync(_runner!, real, env, ct).ConfigureAwait(false);
            return new WorktreeInfo(worktree, false, WorktreeChanges.Of(status));
        }
        catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new WorktreeInfo(worktree, false, null);
        }
    }

    /// <summary>
    /// <paramref name="worktree"/>'s folder as a local real path, as RepoLoader.LocalFolder makes the repo's own: null
    /// for a bare or missing (prunable) worktree, a network, device or relative path (checked as strings first, the
    /// native path absolute: <see cref="StashWorktreeReader.IsRefusedPath"/>), or a real path that is one or cannot be
    /// had (a link can lead to a share). The list is the repo's own (untrusted): such a folder is never probed or
    /// opened. Off the UI thread (it resolves links on disk).
    /// </summary>
    private static string? LocalWorktreeFolder(Worktree worktree)
    {
        PathFlavor flavor = PathFlavor.Host;
        if (worktree.IsBare || worktree.IsPrunable || StashWorktreeReader.IsRefusedPath(worktree.Path, flavor))
            return null;
        string? real = WorkspaceDisk.Host.RealPath(worktree.Path);
        return real is null || flavor.IsUncOrDevice(real) || !flavor.IsAbsolute(real) ? null : real;
    }

    /// <summary>
    /// Another worktree's status (readWorktreeStatus in App/Repo/RepoSession.swift at fa39b0c), read in its own folder
    /// with the read environment built for it, for its read-only changes panel: only a worktree of the list this
    /// session read last at <paramref name="path"/> that is not this tab's own, and only when its folder is a local one (<see cref="LocalWorktreeFolder"/>) that exists. Returns its real
    /// folder (the root its files' paths are relative to) with the status. Throws <see cref="ArgumentException"/> for a
    /// refused worktree, <see cref="GitError"/> when git fails, and <see cref="OperationCanceledException"/> when
    /// <paramref name="ct"/> is cancelled or the session is disposed. Any thread; only after the first rows.
    /// </summary>
    internal async Task<(string Root, WorkingStatus Status)> ReadWorktreeStatusAsync(string path, CancellationToken ct)
    {
        // The pump replaces the list as a whole (never changes one in place): its last one, from any thread.
        IReadOnlyList<WorktreeInfo> worktrees = Volatile.Read(ref _worktrees);
        WorktreeInfo? info = worktrees.FirstOrDefault(w => string.Equals(w.Path, path, StringComparison.Ordinal));
        if (info is null || info.IsCurrent || !MayProbe(info.Worktree.Path)
            || LocalWorktreeFolder(info.Worktree) is not { } real || !Directory.Exists(real))
            throw new ArgumentException("Histq doesn't read this worktree's folder.", nameof(path));

        GitRunner runner = _runner ?? throw new InvalidOperationException("git is not resolved yet");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        Dictionary<string, string> env = await ReadEnvironmentAsync(real, token).ConfigureAwait(false);
        WorkingStatus status = await StatusReader.ReadAsync(runner, real, env, token).ConfigureAwait(false);
        return (real, status);
    }

    /// <summary>The most bytes of <c>git ls-files -z</c> read for the file search: bounded memory whatever the
    /// index holds.</summary>
    private const int MaxTrackedFilesBytes = 64 * 1024 * 1024;

    /// <summary>
    /// The worktree's tracked files (<c>git ls-files -z</c> in its top folder), relative to it as the tools and the
    /// editor take them (trackedFiles, App/Repo/RepoSession.swift 4130-4140 at d4ecc67): the palette's File History…,
    /// Blame… and Edit File… search them. Throws <see cref="InvalidOperationException"/> before git is resolved,
    /// <see cref="GitError"/> when git fails, <see cref="OperationCanceledException"/> when <paramref name="ct"/> is
    /// cancelled or the session is disposed. Off the UI thread.
    /// </summary>
    internal async Task<IReadOnlyList<string>> ReadTrackedFilesAsync(CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
        CancellationToken token = linked.Token;
        (GitRunner runner, Dictionary<string, string> env, string top) = await PatchContextAsync(token).ConfigureAwait(false);
        GitResult result = await runner.RunAsync(["ls-files", "-z"], top, env, maxStdoutBytes: MaxTrackedFilesBytes,
            ct: token).ConfigureAwait(false);
        return System.Text.Encoding.UTF8.GetString(result.Stdout).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Edit File…'s files (editablePaths, FileSearchModal.swift 1022-1045 at d4ecc67): <paramref name="tracked"/> and the
    /// status's untracked files, less those the editor never opens, told from what is at hand as
    /// <see cref="CanEdit"/> tells them (no read): submodules, conflicted files, files deleted in the working tree or the
    /// index, untracked folders and images (<see cref="ImageSniff.IsImagePath"/>). A file its read refuses (binary, not
    /// UTF-8, too large, a link) stays: the editor then says why. Pure: any thread.
    /// </summary>
    internal static List<string> EditablePaths(
        IReadOnlyList<string> tracked, WorkingStatus? status, IReadOnlyList<Submodule>? submodules)
    {
        IReadOnlyList<StatusEntry> entries = status?.Entries ?? [];
        // Each path's entry, looked up once (the first, as EntryOf takes it): no scan of the status per file.
        var changed = new Dictionary<string, StatusEntry>(StringComparer.Ordinal);
        foreach (StatusEntry entry in entries)
            changed.TryAdd(entry.Path, entry);
        var skipped = new HashSet<string>((submodules ?? []).Select(submodule => submodule.Path), StringComparer.Ordinal);
        IEnumerable<string> untracked = entries.Where(entry => entry.Kind == StatusEntryKind.Untracked).Select(entry => entry.Path);
        var paths = new List<string>(tracked.Count);
        foreach (string path in tracked.Concat(untracked))
        {
            if (skipped.Contains(path) || path.EndsWith('/') || ImageSniff.IsImagePath(path))
                continue;
            if (changed.TryGetValue(path, out StatusEntry? entry)
                && (entry.Kind == StatusEntryKind.Unmerged || entry.IsSubmodule
                    || entry.Worktree == StatusEntryChange.Deleted || entry.Index == StatusEntryChange.Deleted))
                continue;
            paths.Add(path);
        }

        return paths;
    }

    /// <summary>
    /// The repo's folders (<see cref="RepoDirectories"/>), resolved once; null for a bare repo (no top folder) or a
    /// network or device one (refused, never probed; one on a connected drive is not), which is remembered for the
    /// session's life: it is not tried again. A timeout or a git that could not start, or that the guard refused, is only
    /// this pass's null: the next pass tries again.
    /// </summary>
    private async Task<RepoDirectories?> DirectoriesAsync(IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        if (_directories is not null || _noDirectories)
            return _directories;
        try
        {
            _directories = await RepoDirectories.ResolveAsync(_runner!, _path, env, ct).ConfigureAwait(false);
        }
        catch (GitError error) when (error.Kind is not (GitErrorKind.Timeout or GitErrorKind.LaunchFailed
            or GitErrorKind.RefusedPlace))
        {
            _noDirectories = true;
        }
        catch (GitError error)
        {
            Debug.WriteLine($"RepoTabSession: the repo's folders not resolved this time: {error.Message}");
        }

        return _directories;
    }

    private Task<Dictionary<string, string>> ReadEnvironmentAsync(string cwd, CancellationToken ct) =>
        GitInvocation.ReadEnvironmentAsync(null, _base!, _runner!, cwd, ReadCache, ct);

    /// <summary>The other worktrees whose changes get a graph row, in <c>git worktree list</c> order.</summary>
    private static List<Worktree> Dirty(IReadOnlyList<WorktreeInfo> worktrees) =>
        worktrees.Where(info => !info.IsCurrent && info.IsDirty).Select(info => info.Worktree).ToList();

    /// <summary>
    /// Which worktrees reach each commit of <paramref name="snapshot"/> (<see cref="WorktreeReach"/>), with this
    /// worktree's HEAD as the last tip: the graph fades the commits only another worktree reaches. Null when the fading
    /// is off, the log is not complete, or no other worktree has a HEAD (then nothing fades).
    /// </summary>
    private WorktreeFade? Fade(RepoSnapshot snapshot, CancellationToken ct)
    {
        if (!_fadeWorktrees || !snapshot.IsComplete)
            return null;
        List<string?> tips = _worktrees.Where(info => !info.IsCurrent && !info.Worktree.IsBare)
            .Take(WorktreeReach.MaxTips - 1).Select(info => info.Worktree.Head).ToList();
        if (!tips.Any(tip => tip is not null))
            return null;
        string? head = snapshot.Status?.Branch.Commit ?? _worktrees.FirstOrDefault(info => info.IsCurrent)?.Worktree.Head;
        int headBit = tips.Count;
        tips.Add(head);
        ulong[] masks = WorktreeReach.Masks(snapshot, tips, ct);
        return new WorktreeFade(masks, 1UL << headBit);
    }

    /// <summary>The graph's and the sidebar's data for <paramref name="snapshot"/>: the worktrees, badges and refs as
    /// read last.</summary>
    private GraphData Data(RepoSnapshot snapshot, WorktreeFade? fade)
    {
        // The refs' index goes out beside them, made here off the UI thread when they changed (813dc7c: RefIndex).
        if (_refs is { } refs && !ReferenceEquals(Volatile.Read(ref _refIndex)?.Refs, refs))
            Volatile.Write(ref _refIndex, new RefIndex(refs));
        return new(snapshot, _worktrees, fade, _badges, _refs, _worktreesRead);
    }

    /// <summary><paramref name="refs"/>' index (<see cref="RefIndex"/>): the one made with the data that brought them,
    /// else (refs from elsewhere) one made now. UI thread.</summary>
    internal RefIndex RefIndexOf(Refs refs) =>
        Volatile.Read(ref _refIndex) is { } index && ReferenceEquals(index.Refs, refs) ? index : new RefIndex(refs);

    /// <summary>Hands <paramref name="data"/> to the UI thread, in place of any data still waiting, with a changed
    /// operation read before it (<see cref="StageOperation"/>). The pump's.</summary>
    private void Post(GraphData data)
    {
        RepoState.Snapshot? staged = _stagedOperation;
        _stagedOperation = null;
        lock (_gate)
        {
            if (staged is not null)
                _pendingOperation = staged;
            _pending = data;
            _pendingSerial = _readSerial;
            if (_drainQueued)
                return;
            _drainQueued = true;
        }

        Enqueue();
    }

    /// <summary>The folder is gone (the watcher's pool thread, or a pass): <see cref="FolderGone"/> is raised on the UI
    /// thread, even while the tab is hidden. Any thread.</summary>
    private void PostFolderGone()
    {
        lock (_gate)
        {
            _gone = true;
            if (_drainQueued)
                return;
            _drainQueued = true;
        }

        Enqueue();
    }

    private void PostFailure(string message)
    {
        lock (_gate)
        {
            _failure = message;
            if (_drainQueued)
                return;
            _drainQueued = true;
        }

        Enqueue();
    }

    private void Enqueue()
    {
        DispatcherQueue? dispatcher;
        lock (_gate)
        {
            dispatcher = _dispatcher;
            // No UI thread yet (a launch session): Attach queues the drain.
            if (dispatcher is null)
            {
                _drainQueued = false;
                return;
            }
        }

        if (!dispatcher.TryEnqueue(Drain))
        {
            // The UI thread is shutting down: nothing is shown any more.
            lock (_gate)
                _drainQueued = false;
        }
    }

    /// <summary>UI thread: raises the waiting data or failure (with data, the open editor's file is checked on disk),
    /// then releases a write's moves whose refresh a pass that ended took and the stash writes whose refresh read the
    /// stashes handed out, unless disposed.</summary>
    private void Drain()
    {
        GraphData? data;
        string? failure;
        RepoViewState? view;
        RepoState.Snapshot? operation;
        int done, dataSerial;
        bool gone;
        lock (_gate)
        {
            (data, failure, view, done, dataSerial) = (_pending, _failure, _pendingView, _doneSerial, _pendingSerial);
            operation = _pendingOperation;
            gone = _gone;
            _gone = false;
            _pending = null;
            _failure = null;
            _pendingView = null;
            _pendingOperation = null;
            _drainQueued = false;
        }

        if (_disposed)
            return;
        bool operationChanged = false;
        try
        {
            if (view is not null)
                ViewLoaded?.Invoke(view);
            // Set before the data is raised, told after it: the banner changes in the frame the rows and the WIP do.
            operationChanged = operation is not null && SetOperationState(operation);
            if (data is not null)
            {
                _shownSerial = dataSerial;
                HasRows = true;
                ShownStatus = data.Snapshot.Status;
                NewestStash = data.Snapshot.Stashes.Count > 0 ? data.Snapshot.Stashes[0] : null;
                ShownRefs = data.Refs ?? ShownRefs;
                ShownSnapshot = data.Snapshot;
                if (data.Refs is not null)
                    ListRemoteTagsOnOpen();
                LoadSubmodulesAfter(data);
                Loaded?.Invoke(data);
                UpdateReach(data);
                NoteStatusRead();
                RequestHistory();
            }
            else if (failure is not null)
                Failed?.Invoke(failure);
        }
        catch (Exception error)
        {
            // A dispatcher callback that throws ends the app; the graph keeps what it shows.
            CrashLog.Recovered("RepoTabSession.Drain (rows not shown)", error);
        }

        // Apart from the data's handlers: one that throws never leaves the banner, the moves or a step's wait behind.
        try
        {
            if (operationChanged)
                RaiseOperationStateChanged();
            ReleaseMoves(done);
            if (done > _drainedDone)
            {
                // The operation state of every pass up to `done` went out in this drain or an earlier one.
                _drainedDone = done;
                PassesHandedOut?.Invoke();
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.Drain (operation state)", error);
        }

        // Last: its handler unmounts the tab's layout, which disposes this session.
        if (!gone || _goneRaised || _disposed)
            return;
        _goneRaised = true;
        try
        {
            FolderGone?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.Drain (folder gone)", error);
        }
    }

    /// <summary>
    /// Computes <see cref="Reach"/> for <paramref name="data"/>'s log and HEAD off the UI thread, unless it (or the run
    /// in flight) is for them already; a newer log or HEAD cancels the run before it, whose partial result is dropped
    /// (updateHeadReach in App/Repo/RepoSession.swift at 52c12c9). UI thread.
    /// </summary>
    private void UpdateReach(GraphData data)
    {
        RepoSnapshot snapshot = data.Snapshot;
        string? head = data.Refs?.Head.Commit;
        var key = new ReachKey(snapshot.Generation, snapshot.Commits.Count, head);
        if (_reach is { } reach && reach.IsFor(snapshot, head))
        {
            // The map is current: a run for another HEAD would only replace it with a stale one.
            if (_reachRun?.Key != key)
                StopReach();
            return;
        }

        if (_reachRun?.Key == key)
            return;
        StopReach();
        var cancel = new CancellationTokenSource();
        CancellationToken ct = cancel.Token;
        _reachRun = (key, cancel);
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        _ = Task.Run(() =>
        {
            var computed = HeadReach.Of(snapshot, head, ct);
            // Cancelled, it is partial: never used.
            if (ct.IsCancellationRequested)
                return;
            dispatcher?.TryEnqueue(() =>
            {
                // A newer log or HEAD came meanwhile (its run cancelled this one), or the tab closed.
                if (ct.IsCancellationRequested || _disposed)
                    return;
                _reach = new HeadReachMap(computed, head, key.Generation);
                _reachRun = null;
                cancel.Dispose();
            });
        }, CancellationToken.None);
    }

    /// <summary>Cancels the reach's run in flight, if any. UI thread.</summary>
    private void StopReach()
    {
        if (_reachRun is not { } run)
            return;
        run.Cancel.Cancel();
        run.Cancel.Dispose();
        _reachRun = null;
    }

    /// <summary>The log (its load and length) and HEAD a reach is computed for.</summary>
    private readonly record struct ReachKey(int Generation, int Count, string? Head);

    /// <summary>What the graph area says for a failed load (RepoSession.message(for:) at 6fa6d40, the kinds a log read
    /// can meet), sanitized line by line. An unexpected failure is logged to crash.log.</summary>
    private static string Message(Exception error)
    {
        string message = error switch
        {
            GitError { Kind: GitErrorKind.Other } git when git.StderrTail.Contains("not a git repository", StringComparison.Ordinal)
                => "This folder is not a git repository.",
            GitError git => string.IsNullOrWhiteSpace(git.StderrTail) ? "git failed." : git.StderrTail,
            GitExecutableError or GitInvocation.ReadSafetyError or GraphTooWideException => error.Message,
            _ => Unexpected(error),
        };
        return CappedLines(message);
    }

    /// <summary><paramref name="message"/> (git's stderr, or Histq's own words) trimmed, sanitized line by line, at most
    /// <see cref="MaxMessageLines"/> lines of at most <see cref="MaxMessageLineLength"/> characters each (#1).</summary>
    internal static string CappedLines(string message) => CappedLines(message, MaxMessageLines, MaxMessageLineLength);

    /// <summary><paramref name="message"/> trimmed, its first <paramref name="maxLines"/> lines each sanitized and cut to
    /// <paramref name="maxLineLength"/> text elements (an ellipsis ends a cut one); the lines left out are counted on a
    /// last line, "…and 3 more lines". git's own lines are kept as it wrote them, its "error:" and "hint:" lines too (as
    /// the Mac's toast shows git's message).</summary>
    internal static string CappedLines(string message, int maxLines, int maxLineLength)
    {
        string[] lines = message.Trim().Split('\n');
        IEnumerable<string> shown = lines.Take(maxLines)
            .Select(line => DisplayText.Sanitize(line.TrimEnd('\r'), maxLineLength));
        int more = lines.Length - maxLines;
        if (more > 0)
        {
            shown = shown.Append(
                more == 1 ? "…and 1 more line" : string.Create(CultureInfo.InvariantCulture, $"…and {more} more lines"));
        }

        return string.Join("\n", shown);
    }

    private static string Unexpected(Exception error)
    {
        CrashLog.Recovered("RepoTabSession.Load (history not read)", error);
        return "Histq couldn't read the history: " + error.Message;
    }

    // The tab's profile (RepoSession.swift at 24127bc: profile, missingProfile, resolveProfile, setProfile and
    // writeProfile, 1645-1720). The session keeps the profile's id and reads the profile from the library by it, under
    // _gate (never in the write lane), at each bind, pick and library change: a Settings edit reaches the next write, and
    // a deleted profile falls back to the default one (in an Untitled window only).

    /// <summary>Completed by the first profile bind or pick that ran (whatever it found, also when it failed or the tab
    /// closed); never faults.</summary>
    private readonly TaskCompletionSource _profileResolved = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // UI thread: the window's scope (a workspace window's embedded profiles: its tab keeps a missing profile id as
    // missing; null for an Untitled window), the profile choices asked for (numbered: an older one never replaces a
    // newer one; counted under _gate, as a swap off the UI thread reads it), and the latest choice once one is known.
    private IReadOnlyList<Profile>? _workspaceProfiles;
    private int _profileRequests;
    private bool _profileChosen;
    private Guid? _profileChoice;

    // UI thread: the opener's profile a worktree opened from a tab takes (InheritProfile) while the bind has not read
    // the repo's yet; whether the choice in place is the bind's own (not a saved one or a pick); and, once the bind
    // read the library, whether the repo has a profile remembered (null: not read).
    private (Guid? Id, bool Set) _inheritedProfile;
    private bool _profileFromRepo;
    private bool? _repoProfileRemembered;

    // Under _gate: the library (set by BindProfileAsync), then what the writes use now (swapped under _gate, never in
    // the write lane): the choice it came from, the id, the profile, the id of a missing workspace profile, and a
    // generation that tells OperationsWithProfile its operations are stale.
    private ProfileLibrary? _profiles;
    private int _profileApplied;
    private Guid? _profileId;
    private Profile? _profile;
    private string? _missingProfile;
    private int _profileGeneration;

    /// <summary>
    /// Ends once the tab's profile is first bound (<see cref="BindProfileAsync"/>) or picked
    /// (<see cref="SetProfileAsync(Guid?)"/>), also when that failed (no profile then, logged) or the tab closed. Every
    /// write, auto-fetch and remote-tags listing awaits it first, so none runs with a profile not resolved yet. It is
    /// completed outside the write lane, whatever the lane runs; await it before entering the lane (never in a
    /// <see cref="GitRunner.MutateAsync{T}"/> body: the lane would wait for the library's read). Any thread.
    /// </summary>
    internal Task ProfileResolved => _profileResolved.Task;

    /// <summary>The id of the tab's profile as the writes use it now; null for none. Any thread.</summary>
    internal Guid? ProfileId
    {
        get { lock (_gate) return _profileId; }
    }

    /// <summary>The profile the writes use now (<see cref="ProfileId"/>'s profile, or the default profile when it was
    /// deleted, in an Untitled window); null for none. Any thread.</summary>
    internal Profile? CurrentProfile
    {
        get { lock (_gate) return _profile; }
    }

    /// <summary>The name of the tab's profile when this machine's library does not have its id (or could not be read) in
    /// a workspace window's tab: the workspace file's name for it, else the id (RepoSession.MissingProfile.name; raw:
    /// sanitize it to show it); null otherwise. The writes that need a profile are refused while it
    /// is set (<see cref="ProfileMissingError"/>). Any thread.</summary>
    internal string? MissingProfileName
    {
        get { lock (_gate) return _missingProfile; }
    }

    /// <summary>
    /// Binds the tab's profile when its layout takes the session: <paramref name="saved"/> (the tab's own choice:
    /// <see cref="SavedProfile.None"/> is no profile, never a fallback), else the profile remembered for the repo, falling
    /// back to the library's default profile (<see cref="ProfileStore.ProfileForRepo"/>, read off the UI thread once the
    /// library is read), else none. <paramref name="workspace"/>: the profiles the tab's workspace window embeds (null
    /// for an Untitled window); in a workspace window an id the library lacks is a missing profile, never the default
    /// one. Returns the choice the repo resolved to, for the tab to
    /// save (as the Mac saves a resolved tab's profile); null when <paramref name="saved"/> was given, a pick came first,
    /// or the library could not be read. <see cref="ProfileResolved"/> ends with it whatever happens. UI thread.
    /// </summary>
    internal async Task<SavedProfile?> BindProfileAsync(
        SavedProfile? saved, ProfileLibrary library, IReadOnlyList<Profile>? workspace)
    {
        lock (_gate)
            _profiles = library;
        _workspaceProfiles = workspace;
        if (saved is { } chosen)
        {
            await SetProfileAsync(chosen.ProfileId);
            return null;
        }

        int request;
        lock (_gate)
            request = ++_profileRequests;
        Guid? id = null;
        bool known = false;
        bool remembered = true;
        try
        {
            if (await library.LoadedAsync() is not null)
            {
                string path = _path;
                (id, remembered) = await Task.Run(() =>
                {
                    ProfileStore? store = library.Store;
                    // Whether the repo remembers a profile at all (a deleted one too: the Mac's inheritProfile).
                    bool has = store is null || store.RepoProfiles.ContainsKey(ProfileStore.RepoKey(path));
                    return (store?.ProfileForRepo(path)?.Id, has);
                });
                known = true;
            }
        }
        catch (Exception error)
        {
            // ProfileForRepo reads the disk (the repo's key): the tab then has no profile, and resolves again next time.
            Trace.WriteLine($"Histq: the repo's profile not read: {error.GetType().Name}");
        }

        if (_disposed)
        {
            _profileResolved.TrySetResult();
            return null;
        }

        // A pick (or a restore) while the repo's profile was read wins (the Mac's `guard !profileResolved`).
        if (!IsNewestProfileRequest(request) || _profileChosen)
            return null;
        // A worktree opened from a tab takes the opener's profile unless it remembers one (InheritProfile).
        if (known && !remembered && _inheritedProfile.Set)
            id = _inheritedProfile.Id;
        _inheritedProfile = default;
        _repoProfileRemembered = known ? remembered : null;
        _profileChosen = true;
        _profileChoice = id;
        _profileFromRepo = true;
        await ApplyProfileAsync(request, id, library, workspace);
        return known ? new SavedProfile(id) : null;
    }

    /// <summary>
    /// A worktree opened from another tab (<see cref="WindowManager.OpenWorktree"/>, the Mac's
    /// <c>inheritProfile</c> called from <c>WindowModel.openTab(_:opener:)</c> at ee39bcc) takes that tab's profile
    /// <paramref name="id"/> (null: none), unless the repo remembers a profile of its own; the repo's remembered
    /// profile is left as it is (nothing is remembered for the worktree). While <see cref="BindProfileAsync"/> has not read the
    /// repo's profile yet, it takes this one in its place (and returns it for the tab to save); when it already put the
    /// repo's in place (and no pick came since), the swap runs now and the choice is returned for the caller to save on
    /// the tab (<see cref="WindowTabs.SetProfile"/>). Null otherwise: the tab's own saved choice or a pick wins. UI
    /// thread.
    /// </summary>
    internal SavedProfile? InheritProfile(Guid? id)
    {
        if (_disposed)
            return null;
        if (!_profileChosen)
        {
            _inheritedProfile = (id, true);
            return null;
        }

        if (!_profileFromRepo || _repoProfileRemembered != false)
            return null;
        _ = SetProfileAsync(id);
        return new SavedProfile(id);
    }

    /// <summary>
    /// The tab's profile becomes <paramref name="id"/> (null: none): the next write to start uses it. The swap runs under
    /// the session's lock, never in the write lane: it does not wait for a write in flight (that write keeps the
    /// operations it captured), and it drops the kept operations, so the next write makes them with the new profile's
    /// environment and reads the new missing-profile state. When the library is read already, the swap is done when
    /// this returns; otherwise when the task ends. The caller saves the choice (<see cref="WindowTabs.SetProfile"/>,
    /// <see cref="ProfileStore.Remember"/>). Only after <see cref="BindProfileAsync"/>. UI thread; the task ends once
    /// the swap ran (or the tab closed); never faults.
    /// </summary>
    internal Task SetProfileAsync(Guid? id)
    {
        ProfileLibrary library;
        int request;
        lock (_gate)
        {
            library = _profiles ?? throw new InvalidOperationException("the session's profile is not bound yet");
            request = ++_profileRequests;
        }

        _profileChosen = true;
        _profileChoice = id;
        _profileFromRepo = false;
        return ApplyProfileAsync(request, id, library, _workspaceProfiles);
    }

    /// <summary><see cref="SetProfileAsync(Guid?)"/> with a tab's saved choice.</summary>
    internal Task SetProfileAsync(SavedProfile profile) => SetProfileAsync(profile.ProfileId);

    /// <summary>
    /// The library changed (an edit, a delete, an import): the tab's profile is read again by its id, in the window's
    /// scope <paramref name="workspace"/> as it is now (as for <see cref="BindProfileAsync"/>; a deleted one falls back
    /// to the default profile in an Untitled window, and is missing in a workspace window's tab). Swapped as
    /// <see cref="SetProfileAsync(Guid?)"/> does (under the session's lock, not waiting for a write in flight), so the
    /// next write uses the new state. Nothing before the first choice is known (the bind's own read gives it). UI
    /// thread; never faults.
    /// </summary>
    internal Task RefreshProfileAsync(IReadOnlyList<Profile>? workspace)
    {
        _workspaceProfiles = workspace;
        ProfileLibrary? library;
        lock (_gate)
            library = _profiles;
        if (!_profileChosen || library is null || _disposed)
            return Task.CompletedTask;
        int request;
        lock (_gate)
            request = ++_profileRequests;
        return ApplyProfileAsync(request, _profileChoice, library, workspace);
    }

    /// <summary>Once the library is read, swaps in choice <paramref name="request"/> under the session's lock, never in
    /// the write lane (on the calling thread when the library was read already); a newer choice already in wins.
    /// <see cref="ProfileResolved"/> ends after it when it is the newest choice asked for (also when it failed) or the
    /// tab closed: an older choice never lets a write start before a pick made meanwhile is in (that pick's own apply
    /// ends it). Never faults.</summary>
    private async Task ApplyProfileAsync(
        int request, Guid? id, ProfileLibrary library, IReadOnlyList<Profile>? workspace)
    {
        try
        {
            await library.LoadedAsync().ConfigureAwait(false);
            // The tab closed: nothing writes any more.
            if (!_cancel.IsCancellationRequested)
                SwapProfile(request, id, library.Store, workspace);
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: the tab's profile not set: {error.GetType().Name}");
        }
        finally
        {
            if (IsNewestProfileRequest(request) || _cancel.IsCancellationRequested)
                _profileResolved.TrySetResult();
        }
    }

    /// <summary>Whether <paramref name="request"/> is the newest profile choice asked for. Any thread.</summary>
    private bool IsNewestProfileRequest(int request)
    {
        lock (_gate)
            return request == _profileRequests;
    }

    /// <summary>Makes choice <paramref name="request"/> (unless a newer one is in already) what the writes use, read
    /// from <paramref name="store"/> (null: not read), and drops the kept operations. Memory only, under _gate, never in
    /// the write lane: a write that starts after it reads the new state; the code host's store takes it on the UI
    /// thread (<see cref="QueueHostingUpdate"/>). Any thread.</summary>
    private void SwapProfile(int request, Guid? id, ProfileStore? store, IReadOnlyList<Profile>? workspace)
    {
        Profile? profile = null;
        string? missing = null;
        if (id is { } wanted)
        {
            profile = store?.ProfileById(wanted);
            if (profile is null)
            {
                // A workspace tab never falls back to this machine's default identity.
                if (workspace is not null)
                    missing = MissingName(wanted, workspace);
                else
                    profile = store?.DefaultProfile;
            }
        }

        lock (_gate)
        {
            if (request < _profileApplied)
                return;
            _profileApplied = request;
            _profileId = id;
            _profile = profile;
            _missingProfile = missing;
            _profileGeneration++;
            _operations = null;
        }

        QueueHostingUpdate();
    }

    /// <summary>The workspace file's name for profile <paramref name="id"/>, trimmed, else the id (upper case, as the
    /// Mac's <c>uuidString</c>); raw (sanitize it to show it). The command bar's profile chip names a missing profile
    /// with it too.</summary>
    internal static string MissingName(Guid id, IReadOnlyList<Profile> workspace) =>
        workspace.FirstOrDefault(profile => profile.Id == id)?.Name.Trim() is { Length: > 0 } name
            ? name
            : id.ToString("D").ToUpperInvariant();

    private static Action<Process>? JoinJob()
    {
        try
        {
            return ChildProcessJob.Shared.Assign;
        }
        catch (Win32Exception error)
        {
            CrashLog.Recovered("ChildProcessJob (git runs outside the job)", error);
            return null;
        }
    }
}

/// <summary>
/// <see cref="Core.Refs"/>' branches by name and its refs by the commit they point at (ported from RefIndex in
/// App/Repo/RepoSession.swift at d4ecc67, 813dc7c; by commit for the commit menu's own refs), so a menu finds them
/// without scanning thousands of refs. The first branch of a name wins, as a scan did; the refs at a commit keep the
/// refs' order. Made once per refs read, off the UI thread (<see cref="RepoTabSession.RefIndexOf"/>); never changed after.
/// </summary>
internal sealed class RefIndex
{
    private static readonly (List<LocalBranch> Local, List<RemoteBranch> Remote, List<TagRef> Tags) None = ([], [], []);

    private readonly Dictionary<string, LocalBranch> _local = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RemoteBranch> _remote = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (List<LocalBranch> Local, List<RemoteBranch> Remote, List<TagRef> Tags)> _at =
        new(StringComparer.Ordinal);

    internal RefIndex(Refs refs)
    {
        Refs = refs;
        foreach (LocalBranch branch in refs.LocalBranches)
        {
            _local.TryAdd(branch.Name, branch);
            At(branch.Commit).Local.Add(branch);
        }

        foreach (RemoteBranch branch in refs.RemoteBranches)
        {
            _remote.TryAdd(branch.Name, branch);
            At(branch.Commit).Remote.Add(branch);
        }

        foreach (TagRef tag in refs.Tags)
            At(tag.Commit ?? tag.Target).Tags.Add(tag);
    }

    /// <summary>The refs indexed.</summary>
    internal Refs Refs { get; }

    /// <summary>The local branches by short name.</summary>
    internal IReadOnlyDictionary<string, LocalBranch> Local => _local;

    /// <summary>The remote branches by short name (<c>origin/main</c>).</summary>
    internal IReadOnlyDictionary<string, RemoteBranch> Remote => _remote;

    /// <summary>The local and remote branches and the tags (peeled to their commit) at <paramref name="commit"/>, in the
    /// refs' order.</summary>
    internal (IReadOnlyList<LocalBranch> Local, IReadOnlyList<RemoteBranch> Remote, IReadOnlyList<TagRef> Tags) RefsAt(
        string commit) =>
        _at.TryGetValue(commit, out var refs) ? (refs.Local, refs.Remote, refs.Tags) : (None.Local, None.Remote, None.Tags);

    private (List<LocalBranch> Local, List<RemoteBranch> Remote, List<TagRef> Tags) At(string commit)
    {
        if (!_at.TryGetValue(commit, out var refs))
        {
            refs = ([], [], []);
            _at[commit] = refs;
        }

        return refs;
    }
}
