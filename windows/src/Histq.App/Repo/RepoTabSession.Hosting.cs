// The tab's code host side (the sidebar's PRs tab and the graph's PR chips): the tab's own HostingStore (`let github =
// HostingStore()`, 1315), driven as the Mac's GitHubDriver drives it (App/GitHub/PRListSection.swift 15-62 at 76522de:
// `.task(id: source)` restarts `watch` when the profile, the remotes, the shown tab or the sidebar tab change), read
// again after a done user Fetch All, Fetch or Pull (6607) and, only while the tab shows, after an auto-fetch (1839), and
// stopped with the tab (`github.stop()`, 1605).
// Differences from the Mac:
// - The session drives the store itself (no SwiftUI view): the watch restarts on the UI thread whenever its Source
//   changes (a profile swap, a read of the remotes, the tab shown or hidden, the PRs tab shown or hidden), each watch
//   only after the one before it ended, so a late resolve of an old watch never drops the new one's client.
// - The window's visibility and Settings being open reach no session yet: WindowVisible follows the tab shown, and
//   SettingsOpen is always false. Every sign-in and Disconnect in Settings › Integrations changes the profile's
//   accounts (a sign-in needs the host free), so the profile swap restarts the watch and the token is read again.
// - The app becoming active (the Mac's `refreshIfStale` on didBecomeActive, also with the PRs tab hidden, 6830fd9) is
//   the window activated here (MainWindow: RefreshHostingIfStale on its shown tab, not on every visible window's), so
//   it also comes on a switch between Histq's own windows; the store's StaleAfter bounds it. The tab shown again
//   restarts the watch, which reloads stale lists (RefreshIfStale only when the show restarted nothing).
// - The sidebar lists shown are read from the prefs at each refresh, off the UI thread; a list shown again does not
//   load at once yet (the Mac's `onChange(of: pullRequestLists)`): it comes with the PRs tab (phase 8). SetPrsTabShown
//   is called by the sidebar (SidebarView.ShowTab, and AttachSession when the PRs tab already shows).
// - The store's Changed comes on a thread-pool thread: HostingChanged is raised on the UI thread, at most one queued.
// - QA builds with `-HistqGitHubStub YES` give the Source the GitHub stub's client and repository (the Mac's
//   `isStub`, GitHubDriver), so no profile or token is read.
// - The pull request or issue panel 2 shows (`openHosted` 1269-1275, `selectHosted` 4004-4016, `pullDetail` 1317):
//   SelectHosted closes the open file and tool, records the item and starts the pull request's load in the click's
//   call (Load only reads the store and sets the page's state there; its requests run off the UI thread), then raises
//   HostedChanged, so the layout shows the detail's placeholder in that frame. The Mac closes it inside closeFile and
//   selectFile; here the layout calls CloseHosted where a file or tool opens and on a graph, ref or compare selection
//   (Diff.cs and Tools.cs know nothing of it). The page's Changed comes on any thread: PullDetailChanged is raised on
//   the UI thread, at most one queued. Its actions show in the footer's running status (beginOperation, 1410:
//   BeginRunning, ended on the UI thread); Azure's local diff is PullRequestFilesAsync (`localFiles`, 1411 and
//   pullRequestFiles(of:remote:) 6790), run off the UI thread with no footer status, as the Mac's. An issue has its own
//   page model (IssueDetail, the Mac's `issueDetail`), loaded the same way in the click's call, with its own
//   IssueDetailChanged; opening one closes the other's page.
// - A pull request's Resolve with AI / Resolve manually (ResolvePullRequestConflicts, M11 task 13.1) is ported from
//   RepoSession.swift 6927-7030 at d4ecc67: fetch, fast-forward or refuse, checkout, merge, each its own write, with
//   the click's checks made again on what was read after each.
// Ported from RepoSession.swift at 76522de.
using System.Diagnostics;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Histq.App.Repo;

internal sealed partial class RepoTabSession
{
    // UI thread: the store (made on first use), the source of the running watch, that watch (each one awaits the one
    // before it) and its cancellation, and the PRs tab shown.
    private HostingStore? _hosting;
    private HostingStore.Source? _hostingSource;
    private Task _hostingWatch = Task.CompletedTask;
    private CancellationTokenSource? _hostingCancel;
    private bool _prsTabShown;

    /// <summary>1 while a <see cref="HostingChanged"/> is queued on the UI thread (any thread, Interlocked).</summary>
    private int _hostingChangeQueued;

    // UI thread: the open pull request's page model and its view of the store, made on first use.
    private PullRequestPage? _pullDetail;
    private HostingStorePageHost? _pageHost;

    /// <summary>1 while a <see cref="PullDetailChanged"/> is queued on the UI thread (any thread,
    /// Interlocked).</summary>
    private int _pullChangeQueued;

    // UI thread: the open issue's page model, made on first use.
    private IssuePage? _issueDetail;

    /// <summary>1 while an <see cref="IssueDetailChanged"/> is queued on the UI thread (any thread,
    /// Interlocked).</summary>
    private int _issueChangeQueued;

    /// <summary>The tab's code host repository, its lists and the graph's PR chips (the Mac's
    /// <c>RepoSession.github</c>): its account is the tab profile's for the remote's host, its token read through
    /// <see cref="HostingTokens.AccessTokenAsync"/> off the UI thread. Read its properties on the UI thread after
    /// <see cref="HostingChanged"/>. UI thread.</summary>
    internal HostingStore Hosting
    {
        get
        {
            if (_hosting is null)
            {
                _hosting = new HostingStore(HostingAccessTokenAsync, shownLists: ShownHostingLists);
                _hosting.Changed += OnHostingChanged;
            }

            return _hosting;
        }
    }

    /// <summary><see cref="Hosting"/>'s connection, lists, checks, chips or notice changed. UI thread.</summary>
    internal event Action? HostingChanged;

    /// <summary>The sidebar shows the PRs tab (true) or another one: only while it shows do the lists refresh every
    /// <see cref="HostingStore.RefreshInterval"/>. UI thread.</summary>
    internal void SetPrsTabShown(bool shown)
    {
        if (_prsTabShown == shown)
            return;
        _prsTabShown = shown;
        UpdateHosting();
    }

    /// <summary>The pull request or issue panel 2 shows instead of the graph (the Mac's <c>openHosted</c>); null shows
    /// the graph, the open file or the open tool. Never set with <see cref="OpenFile"/> or <see cref="OpenTool"/>. UI
    /// thread.</summary>
    internal HostedItem? OpenHosted { get; private set; }

    /// <summary>A pull request or issue was opened (<see cref="SelectHosted"/>) or closed (null), in that call. UI
    /// thread.</summary>
    internal event Action<HostedItem?>? HostedChanged;

    /// <summary>The open pull request's page model (the Mac's <c>pullDetail</c>), one per tab, its last 8 details kept
    /// for a revisit. Read its properties on the UI thread after <see cref="PullDetailChanged"/>. UI thread.</summary>
    internal PullRequestPage PullDetail
    {
        get
        {
            if (_pullDetail is null)
            {
                _pullDetail = new PullRequestPage(
                    readNewestFirst: ReadActivitySort, saveNewestFirst: SaveActivitySort, beginOperation: BeginPageOperation,
                    localFiles: PullRequestFilesAsync);
                _pullDetail.Changed += OnPullDetailChanged;
            }

            return _pullDetail;
        }
    }

    /// <summary>The open issue's page model (the Mac's <c>issueDetail</c>), one per tab, its last 8 details kept for a
    /// revisit. Read its properties on the UI thread after <see cref="IssueDetailChanged"/>. UI thread.</summary>
    internal IssuePage IssueDetail
    {
        get
        {
            if (_issueDetail is null)
            {
                _issueDetail = new IssuePage(
                    readNewestFirst: ReadActivitySort, saveNewestFirst: SaveActivitySort, beginOperation: BeginPageOperation);
                _issueDetail.Changed += OnIssueDetailChanged;
            }

            return _issueDetail;
        }
    }

    /// <summary><see cref="IssueDetail"/>'s state changed (a load's answer, an action). UI thread, at most one
    /// queued.</summary>
    internal event Action? IssueDetailChanged;

    /// <summary>The last write of the Activity's sort (<see cref="SaveActivitySort"/>), chained so they land in order.</summary>
    private Task _activitySortWrite = Task.CompletedTask;

    /// <summary>The Activity's sort the app keeps (<see cref="PrActivityView.NewestFirstKey"/>), read by each load of a
    /// pull request or issue page.</summary>
    private bool ReadActivitySort() => _preferences.Get<bool>(PrefKey.HostedActivityNewestFirst);

    /// <summary>The Activity's sort toggle: kept for the app, written off the UI thread (a write saves the file).</summary>
    private void SaveActivitySort(bool newestFirst) =>
        _activitySortWrite = _activitySortWrite.ContinueWith(
            _ => _preferences.Set(PrefKey.HostedActivityNewestFirst, newestFirst), CancellationToken.None,
            TaskContinuationOptions.None, TaskScheduler.Default);

#if HISTQ_QA
    /// <summary>QA (<c>-HistqPrRun</c>): the load the last pull request click started (<see cref="SelectHosted"/>),
    /// whose <see cref="PrLoadRun.Completed"/> is the page settled; null before the first. UI thread.</summary>
    internal PrLoadRun? QaLastPullRun { get; private set; }

    /// <summary>QA: the load the last issue click started (<see cref="SelectHosted"/>), ended once its answer is in;
    /// null before the first. UI thread.</summary>
    internal Task? QaLastIssueLoad { get; private set; }

#endif
    /// <summary>The page model's view of <see cref="Hosting"/> (client, repository, list rows, refresh, notice), for
    /// its loads and actions. UI thread.</summary>
    internal IPrPageHost PageHost => _pageHost ??= new HostingStorePageHost(Hosting);

    /// <summary><see cref="PullDetail"/>'s state changed (a load's answer, an action). UI thread, at most one
    /// queued.</summary>
    internal event Action? PullDetailChanged;

    /// <summary>
    /// Shows <paramref name="item"/> in panel 2 now (a click on its row in the PRs tab; RepoSession.selectHosted): the
    /// open file and tool close, a pull request's or an issue's load starts (<see cref="PullDetail"/> or
    /// <see cref="IssueDetail"/> is Loading, or shows its kept detail, when this returns; its absolute dates in
    /// <paramref name="dateFormat"/>, the dateFormat preference, null or empty for its default) and
    /// <see cref="HostedChanged"/> is raised before this returns, so the placeholder shows in the click's frame. The
    /// same item again loads it again. Leaving the editor's unsaved text, or the conflict editor's unsaved ticks, asks
    /// first: the open then waits for Save or Don't Save and is dropped by Cancel. UI thread.
    /// </summary>
    internal void SelectHosted(HostedItem item, string? dateFormat)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_disposed)
            return;
        FlushConflictEdits?.Invoke();
        if (LeaveAsks)
        {
            LeaveThen(() => SelectHosted(item, dateFormat));
            return;
        }

        NoteSelection();
        if (OpenFile is not null)
            SelectFile(null);
        CloseTool();
        OpenHosted = item;
        string? format = string.IsNullOrWhiteSpace(dateFormat) ? null : dateFormat;
        if (item is HostedItem.PullRequest pull)
        {
            _issueDetail?.Close();
            PullRequestPage page = PullDetail;
            page.DateFormat = format;
#if HISTQ_QA
            QaLastPullRun = page.Load(pull.Number, PageHost);
#else
            _ = page.Load(pull.Number, PageHost);
#endif
        }
        else
        {
            _pullDetail?.Close();
            IssuePage page = IssueDetail;
            page.DateFormat = format;
#if HISTQ_QA
            QaLastIssueLoad = page.Load(item.Number, PageHost);
#else
            _ = page.Load(item.Number, PageHost);
#endif
        }

        HostedChanged?.Invoke(item);
    }

    /// <summary>Closes the open pull request or issue (another selection, a file or tool opened, Esc): a load still on
    /// its way is dropped and <see cref="HostedChanged"/> is raised with null in this call. UI thread.</summary>
    internal void CloseHosted()
    {
        if (OpenHosted is null)
            return;
        OpenHosted = null;
        _pullDetail?.Close();
        _issueDetail?.Close();
        HostedChanged?.Invoke(null);
    }

    /// <summary>
    /// "Push &lt;branch&gt; and Create Pull Request…"'s push (RepoMenus.pullRequestEntry and pushBeforePullRequest,
    /// GraphMenus.swift 1283-1322 at 76522de): <paramref name="branch"/> to <paramref name="remote"/> (the hosting
    /// remote) as <paramref name="remoteBranch"/> (null: the same name), with <c>-u</c> when
    /// <paramref name="setUpstream"/>, titled "Push &lt;branch&gt; to &lt;remote&gt;/&lt;name&gt;", through the push
    /// flow (footer status, the rejection's Force Push offer, the toasts). True once it went through and the refs read
    /// after it are handed out (or <see cref="CheckoutHold"/> passed), so the form opened next finds the new remote
    /// branch; false for a refused push. UI thread; returns there.
    /// </summary>
    internal async Task<bool> PushForPullRequestAsync(string branch, string remote, string? remoteBranch, bool setUpstream)
    {
        if (_disposed)
            return false;
        var push = new PushWrite(branch, remote, remoteBranch, setUpstream, null);
        if (!await RunPushAsync(push, $"Push {branch} to {push.Destination}") || _disposed)
            return false;
        int serial;
        lock (_gate)
            serial = _statusRequests;
        await ShownAfterAsync(serial);
        return !_disposed;
    }

    /// <summary>The template the host's own Create form starts with, at <paramref name="ref"/> (a full ref;
    /// <see cref="PullRequestTemplate"/>, GitLab's <c>Default.md</c> alone; RepoSession.pullRequestTemplate at 76522de),
    /// read off the UI thread with the read environment; null when there is none or it can't be read. Never
    /// throws.</summary>
    internal Task<string?> PullRequestTemplateAsync(string @ref, HostingKind kind) =>
        ReadQuietlyAsync("pull request template", (runner, env, ct) =>
            PullRequestTemplate.ReadAsync(@ref, runner, _path, env, kind: kind, defaultOnly: true, ct: ct));

    /// <summary>The subjects of the commits a pull request from <paramref name="head"/> into <paramref name="base"/>
    /// would have, newest first, at most <paramref name="limit"/> (both full refs, the remote-tracking branches the host
    /// compares; RepoSession.commitSubjects at 76522de), read off the UI thread; null when git cannot read them. Never
    /// throws.</summary>
    internal Task<IReadOnlyList<string>?> CommitSubjectsAsync(string @base, string head, int limit) =>
        ReadQuietlyAsync<IReadOnlyList<string>>("commit subjects", async (runner, env, ct) =>
        {
            GitResult result = await runner.RunAsync(
                ["log", "-z", "--no-show-signature", "--format=%s",
                    "--max-count=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "--end-of-options", $"{@base}..{head}", "--"], _path, env, ct: ct).ConfigureAwait(false);
            return result.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        });

    // Resolve with AI / Resolve manually (RepoSession.swift 6927-7030 resolvePullRequestConflicts at d4ecc67).

    /// <summary>"Merge &lt;base&gt; into &lt;head&gt;": the running entry of a pull request's resolve
    /// (<see cref="ResolvePullRequestConflicts"/>), so its merge box shows it busy from the click on (resolveTitle,
    /// PRDetailView.swift 5864).</summary>
    internal static string ResolveTitle(string @base, string head) => $"Merge {@base} into {head}";

    /// <summary>Whether an operation titled <paramref name="title"/> is running (the Mac's <c>running.contains { $0.title
    /// == title }</c>). UI thread.</summary>
    internal bool IsRunning(string title) => _running.Any(operation => string.Equals(operation.Title, title, StringComparison.Ordinal));

    /// <summary>The oldest operation still running (raw: shown sanitized), whatever started it; null when none (the
    /// Mac's <c>running.first</c>). UI thread.</summary>
    internal string? FirstRunningTitle => _running.Count > 0 ? _running[0].Title : null;

    /// <summary>
    /// A pull request's Resolve with AI / Resolve manually (its merge box; resolvePullRequestConflicts): fetches every
    /// remote without pruning (only that refreshes <c>&lt;remote&gt;/&lt;base&gt;</c>), checks out <paramref name="head"/>
    /// (tracking <c>&lt;remote&gt;/&lt;head&gt;</c> when there is no local branch) and merges
    /// <c>&lt;remote&gt;/&lt;base&gt;</c> into it, so the conflicts the host reports show here. A local
    /// <paramref name="head"/> that is only behind <c>&lt;remote&gt;/&lt;head&gt;</c> is fast-forwarded first; one with
    /// commits of its own is refused, never merged into. The click's checks (a clean tree, no operation in progress,
    /// nothing else running) are made again on the status and refs read after the fetch and after the checkout: a stop is
    /// a warning toast "&lt;title&gt; not started". Each step is its own write (journaled as the Core journals it; the
    /// banner can abort the merge). A merge that stops on conflicts is the expected outcome: a warning toast, then the
    /// conflict editor opens on the first conflicted file (with <paramref name="withAI"/>, the first one both sides still
    /// have, UU or AA) and, with <paramref name="withAI"/>, Suggest All starts over <paramref name="root"/>'s window once
    /// that file has loaded and its <c>.aiignore</c> check allows it (<see cref="SetPendingAIBatch"/>). "&lt;title&gt;"
    /// (<see cref="ResolveTitle"/>) is running from this call until the last step ended. The caller checks that the pull
    /// request is from this repository. UI thread; never throws.
    /// <para>
    /// Windows: the branches are taken from the refs handed out (a full ref name, never the host's string, reaches git);
    /// a base or head the remote does not list after the fetch is a refusal. The fetch's Trust Host runs a plain Fetch All
    /// again (resolve again after it). The conflicted paths are the status read after the merge (its refresh, or
    /// <see cref="CheckoutHold"/> at most).
    /// </para>
    /// </summary>
    internal void ResolvePullRequestConflicts(
        string head, string @base, string remote, int number, bool withAI, XamlRoot? root)
    {
        if (_disposed)
            return;
        string title = ResolveTitle(@base, head);
        RunningOperation operation = BeginRunning(title);
        _ = ResolvePullRequestConflictsAsync(head, @base, remote, number, withAI, root, title, operation);
    }

    private async Task ResolvePullRequestConflictsAsync(
        string head, string @base, string remote, int number, bool withAI, XamlRoot? root, string title,
        RunningOperation operation)
    {
        string timing = $"resolve pr {number.ToString(System.Globalization.CultureInfo.InvariantCulture)} {(withAI ? "ai" : "manual")}";
        string noun = Hosting.Kind.PullRequestNoun.ToLowerInvariant();
        try
        {
            // Why the next step must not run, read on the status and refs handed out after the last write, whose refresh
            // is `refresh`. Never on older ones: that refresh can fail, or take longer than ShownAfterAsync waits.
            (string Reason, string Detail)? Refusal(int refresh)
            {
                if (_running.Any(other => !ReferenceEquals(other, operation)))
                    return ("busy", "Another operation started meanwhile: resolve again once it has finished.");
                if (OperationState is { IsOperationInProgress: true })
                {
                    return ("in-progress", "A merge, rebase, cherry-pick, revert or patch apply is in progress: "
                        + "finish or abort it, then resolve again.");
                }

                if (_shownSerial < refresh || ShownStatus is not { } status)
                    return ("unreadable", "Histq couldn't read the changes in time: resolve again.");
                if (status.Refusal is { } refused)
                    return ("unreadable", "Histq couldn't read the changes: " + refused.StderrTail);
                if (status.Conflicted.Count > 0 || status.Staged.Count > 0 || status.Unstaged.Count > 0)
                {
                    return ("dirty", "The working tree has uncommitted changes: commit or stash them, then resolve again.");
                }

                return null;
            }

            // A hidden tab holds a write's own refresh: asked for here, or nothing newer would come until it shows.
            async Task ReadAfterAsync(int refresh)
            {
                bool hidden;
                lock (_gate)
                    hidden = _hidden;
                if (hidden && !_disposed)
                    RefreshRefs();
                await ShownAfterAsync(refresh);
            }

            void Refuse((string Reason, string Detail) refusal)
            {
                QaPullRequestResolve($"{timing} refused {refusal.Reason}");
                if (!_disposed)
                    WriteFailed?.Invoke(Warning(title + " not started", refusal.Detail));
                // What the card shows follows a repair.
                if (refusal.Reason == "unreadable")
                    RefreshStatus();
            }

            OperationResult<bool> fetched = await RunAsync(
                FetchOperation(title, new FetchRetry(null, FetchAllAsync)) with { ShowsSuccess = false },
                async (ops, ct) =>
                {
                    await ops.FetchAllAsync(prune: false, ct).ConfigureAwait(false);
                    return true;
                });
            if (!fetched.Done || _disposed)
            {
                QaPullRequestResolve($"{timing} failed");
                return;
            }

            _ = RelistRemoteTagsAsync(null, null);
            await ReadAfterAsync(fetched.Refresh);
            if (Refusal(fetched.Refresh) is { } afterFetch)
            {
                Refuse(afterFetch);
                return;
            }

            // Read after the fetch: its refresh read the refs again, so the tip is the pull request's head as pushed.
            Refs? refs = ShownRefs;
            LocalBranch? local = refs?.LocalBranches.FirstOrDefault(
                branch => string.Equals(branch.Name, head, StringComparison.Ordinal));
            RemoteBranch? tip = refs?.RemoteBranches.FirstOrDefault(
                branch => string.Equals(branch.Name, $"{remote}/{head}", StringComparison.Ordinal));
            RemoteBranch? target = refs?.RemoteBranches.FirstOrDefault(
                branch => string.Equals(branch.Name, $"{remote}/{@base}", StringComparison.Ordinal));
            if (tip is null || target is null)
            {
                Refuse(("missing", $"{remote}/{(tip is null ? head : @base)} is not in this repository after the fetch: "
                    + "check the remote, then resolve again."));
                return;
            }

            if (local is not null && !string.Equals(local.Commit, tip.Commit, StringComparison.Ordinal))
            {
                bool diverged = false;
                OperationResult<bool> forwarded = await RunAsync(
                    new RepoOperation(title)
                    {
                        MovesSubmodules = ShownRefs?.Head is Head.Branch current
                            && string.Equals(current.Name, head, StringComparison.Ordinal),
                        // Its own commits: a refusal, not a failure.
                        OffersInstead = error => diverged = error is GitError { Kind: GitErrorKind.NonFastForward },
                    },
                    async (ops, ct) =>
                    {
                        // As the Mac's `merge-base --is-ancestor local tip`: the checked-out branch moves with
                        // `merge --ff-only`, which says "Already up to date" for a branch only ahead of the tip. The
                        // local branch is read again here, in the write: a commit added outside Histq since the refs
                        // were read is never merged into.
                        if (!await ops.IsAncestorAsync("refs/heads/" + head, tip.Commit, ct).ConfigureAwait(false))
                            throw GitError.NonFastForward(1, $"{head} has commits that are not on {remote}/{head}.");
                        await ops.FastForwardAsync(head, tip.RefName, ct).ConfigureAwait(false);
                        return true;
                    });
                if (diverged)
                {
                    Refuse(("diverged", $"The local branch {head} has commits that are not on {remote}/{head}: pull and "
                        + "push it (or reset it) first, then resolve again."));
                    return;
                }

                if (!forwarded.Done || _disposed)
                {
                    QaPullRequestResolve($"{timing} failed");
                    return;
                }

                await ReadAfterAsync(forwarded.Refresh);
                // An edit or another write started during that wait must not be carried onto the head.
                if (Refusal(forwarded.Refresh) is { } afterForward)
                {
                    Refuse(afterForward);
                    return;
                }
            }

            // The tree is clean (checked after the fetch, again after a fast-forward): the checkout carries nothing.
            OperationResult<bool> checkedOut = await RunAsync(
                new RepoOperation(title) { Busy = [new WriteKey(WriteAction.Checkout)], MovesSubmodules = true },
                async (ops, ct) =>
                {
                    if (local is not null)
                        await ops.CheckoutAsync(head, GitOperations.AutostashMode.Carry, ct).ConfigureAwait(false);
                    else
                        await ops.CheckoutTrackingAsync(tip.RefName, head, GitOperations.AutostashMode.Carry, ct).ConfigureAwait(false);
                    return true;
                });
            if (!checkedOut.Done || _disposed)
            {
                QaPullRequestResolve($"{timing} failed");
                return;
            }

            await ReadAfterAsync(checkedOut.Refresh);
            if (Refusal(checkedOut.Refresh) is { } afterCheckout)
            {
                Refuse(afterCheckout);
                return;
            }

            bool conflicted = false;
            OperationResult<bool> merged = await RunAsync(
                new RepoOperation(title)
                {
                    NeedsProfile = true,
                    MovesSubmodules = true,
                    // The expected outcome: its own toast and the conflict editor below, not the failure toast.
                    OffersInstead = error => conflicted = error is GitError { Kind: GitErrorKind.Conflict },
                },
                async (ops, ct) =>
                {
                    await ops.MergeAsync(target.RefName, null, "refs/heads/" + head, ct).ConfigureAwait(false);
                    return true;
                });
            if (_disposed)
                return;
            if (merged.Done)
            {
                QaPullRequestResolve($"{timing} clean");
                OperationSucceeded?.Invoke(title, $"Merged {@base} into {head} with no conflicts. Push to update the {noun}.");
                return;
            }

            if (!conflicted)
            {
                QaPullRequestResolve($"{timing} failed");
                return;
            }

            // The status read after the merge: the conflicted paths are its own.
            await ReadAfterAsync(merged.Refresh);
            IReadOnlyList<StatusEntry> paths = ShownStatus?.Conflicted ?? [];
            if (_disposed || paths.Count == 0)
            {
                QaPullRequestResolve($"{timing} stopped 0");
                return;
            }

            QaPullRequestResolve($"{timing} stopped {paths.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            string count = paths.Count == 1
                ? "1 conflict"
                : $"{paths.Count.ToString(System.Globalization.CultureInfo.CurrentCulture)} conflicts";
            WriteFailed?.Invoke(Warning(title + " stopped on conflicts",
                $"{count} — resolve them, commit, then push to update the {noun}."));
            // Suggest All needs both sides as text: with AI, the first path both sides still have (UU or AA, never a
            // modify/delete; a binary one only shows once loaded), else the first: its load then says AI has nothing
            // to suggest.
            StatusEntry opened = withAI
                ? paths.FirstOrDefault(entry => entry.Index == entry.Worktree && entry.Index != StatusEntryChange.Deleted)
                    ?? paths[0]
                : paths[0];
            SetPendingAIBatch(withAI ? opened.Path : null, root);
            SelectConflict(opened.Path);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.ResolvePullRequestConflicts", error);
        }
        finally
        {
            EndRunning(operation);
        }
    }

    /// <summary>QA: how a pull request's resolve ended (the Mac's <c>UITiming.content</c> lines: <c>resolve pr &lt;n&gt;
    /// ai|manual refused &lt;reason&gt;|clean|stopped &lt;count&gt;|failed</c>). UI thread.</summary>
    partial void QaPullRequestResolve(string outcome);

    /// <summary>A warning toast of a hosting action (the Mac's <c>postToast(.warning(…))</c>: a created pull request
    /// whose follow-ups failed). UI thread.</summary>
    internal void WarnHosted(string title, string detail)
    {
        if (!_disposed)
            WriteFailed?.Invoke(Warning(title, detail));
    }

    /// <summary>
    /// The merged box's Revert (PRDetailView.swift revert() at ee39bcc, 0b17218): the host opens a pull request that
    /// reverts merged pull request <paramref name="number"/> (<see cref="IHostingProvider.RevertPullRequestAsync"/>,
    /// run off the UI thread). Once it is in, the lists refresh, the new pull request opens in panel 2 and a success toast
    /// names it ("Opened #3", "It reverts #1."); a failure is a failure toast in the host's words
    /// (<see cref="PullRequestPage.Message"/>: a token never shows in it). Returns the new pull request's number, null
    /// when it failed, no account is connected or the tab closed. UI thread; returns there; never throws.
    /// </summary>
    internal async Task<int?> RevertPullRequestAsync(int number)
    {
        if (_disposed || Hosting.Api is not { } api)
            return null;
        HostingKind kind = api.Client.Kind;
        string reverted = kind.Reference(new HostedItem.PullRequest(number));
        CancellationToken token = _cancel.Token;
        try
        {
            int created = await Task.Run(
                () => api.Client.RevertPullRequestAsync(number, api.Repository, token), CancellationToken.None);
            if (_disposed)
                return null;
            _ = Hosting.RefreshNow();
            SelectHosted(new HostedItem.PullRequest(created), PullDetail.DateFormat);
            OperationSucceeded?.Invoke(
                $"Opened {kind.Reference(new HostedItem.PullRequest(created))}", $"It reverts {reverted}.");
            return created;
        }
        catch (Exception error)
        {
            if (!_disposed)
            {
                WriteFailed?.Invoke(new WriteProblem(
                    ToastKind.Failure, $"Revert {reverted} failed", null, PullRequestPage.Message(error, kind)));
            }

            return null;
        }
    }

    /// <summary>Runs the git read <paramref name="read"/> on a thread-pool thread with the runner and the read
    /// environment; null when git is not resolved yet, the read fails or the tab closed (another failure is recorded as
    /// <paramref name="what"/>).</summary>
    private Task<T?> ReadQuietlyAsync<T>(
        string what, Func<GitRunner, Dictionary<string, string>, CancellationToken, Task<T?>> read)
        where T : class =>
        Task.Run(async () =>
        {
            if (_runner is not { } runner || _disposed)
                return null;
            try
            {
                CancellationToken token = _cancel.Token;
                Dictionary<string, string> env = await ReadEnvironmentAsync(_path, token).ConfigureAwait(false);
                return await read(runner, env, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is GitError or OperationCanceledException or ObjectDisposedException)
            {
                return null;
            }
            catch (Exception error)
            {
                CrashLog.Recovered($"RepoTabSession {what} (not read)", error);
                return null;
            }
        });

    /// <summary>The tab was shown or hidden (<see cref="SetShown"/>): the watch restarts with it, and the restart reloads
    /// stale lists as the tab shows. UI thread.</summary>
    private void HostingShownChanged(bool shown)
    {
        if (!UpdateHosting() && shown && !_disposed)
            _ = Hosting.RefreshIfStale();
    }

    /// <summary>The profile was swapped (any thread): the store takes it on the UI thread.</summary>
    private void QueueHostingUpdate()
    {
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        dispatcher?.TryEnqueue(() => UpdateHosting());
    }

    /// <summary>
    /// Restarts the watch when its source changed: the profile the writes use now (read once, its id and accounts),
    /// the remotes as last read with their fetch URLs, the tab shown and the PRs tab shown. The new watch starts once
    /// the cancelled one ended, off the UI thread. True when it restarted. UI thread.
    /// </summary>
    private bool UpdateHosting()
    {
        if (_disposed)
            return false;
        Profile? profile;
        bool loaded, shown;
        lock (_gate)
        {
            profile = _profile;
            loaded = _profileApplied > 0;
            shown = !_hidden;
        }

        List<HostingRemote> remotes = [];
        foreach (string name in _remoteNames ?? [])
        {
            if (_remoteUrls.GetValueOrDefault(name) is { } url)
                remotes.Add(new HostingRemote(name, url));
        }

        HostingStore.StubHost? stub = null;
#if HISTQ_QA
        stub = GitHubStub.StubHost;
        // Azure DevOps's stub (task 16.3) reads #1's commits in the first tab's repository (the Mac's noteOpened),
        // once git is resolved for it (the stub's first list read may come before; at most 10 s).
        if (GitHubStub.IsAzure)
        {
            AzureDevOpsStub.NoteOpened(async arguments =>
            {
                for (int wait = 0; _runner is null && !_disposed && wait < 100; wait++)
                    await Task.Delay(100).ConfigureAwait(false);
                return await ReadQuietlyAsync<string>("stub commits", async (runner, env, ct) =>
                    (await runner.RunAsync(arguments, _path, env, ct: ct).ConfigureAwait(false)).Text).ConfigureAwait(false);
            });
        }
#endif
        var source = new HostingStore.Source(
            loaded, profile?.Id, profile?.Accounts ?? [], remotes, RemotesKnown: _remoteNames is not null,
            SettingsOpen: false, WindowVisible: shown, ListsShown: _prsTabShown, IsShown: shown, Stub: stub);
        if (source == _hostingSource)
            return false;
        _hostingSource = source;
        _hostingCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        _hostingCancel = cancel;
        CancellationToken ct = cancel.Token;
        HostingStore store = Hosting;
        Task previous = _hostingWatch;
        _hostingWatch = Task.Run(async () =>
        {
            await previous.ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;
            try
            {
                await store.WatchAsync(source, profile, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception error)
            {
                // Its kind only: a host's answer may quote the request.
                Trace.WriteLine($"Histq: the code host's lists not watched: {error.GetType().Name}");
            }
        }, CancellationToken.None);
        return true;
    }

    /// <summary>A fetch or pull went through: the lists are read again (a pull request opened meanwhile gets its
    /// chip), also with the PRs tab hidden. A user's Fetch All, Fetch or Pull reads them whether the tab shows or not
    /// (RepoSession.swift 6607 at 76522de); an auto-fetch (<paramref name="autoFetch"/>) only in the shown tab, a hidden
    /// one reloads its stale lists as it shows again (1839). UI thread.</summary>
    private void RefreshHostingAfterFetch(bool autoFetch = false)
    {
        bool shown;
        lock (_gate)
            shown = !_hidden;
        if ((shown || !autoFetch) && !_disposed && _hosting is { } store)
            _ = store.RefreshNow();
    }

    /// <summary>The window was activated (the Mac's <c>refreshIfStale</c> on didBecomeActive, 6830fd9): the shown tab
    /// reloads its lists, and so the graph's chips, when they are older than <see cref="HostingStore.StaleAfter"/>,
    /// also with the PRs tab hidden. Never blocks: the reads run off the UI thread. UI thread.</summary>
    internal void RefreshHostingIfStale()
    {
        bool shown;
        lock (_gate)
            shown = !_hidden;
        if (shown && !_disposed && _hosting is { } store)
            _ = store.RefreshIfStale();
    }

    /// <summary>The tab closed: the watch is cancelled (the store's Stop does not end it) and the store stops, its
    /// answers in flight dropped. UI thread.</summary>
    private void StopHosting()
    {
        _hostingCancel?.Cancel();
        _hostingCancel = null;
        OpenHosted = null;
        if (_pullDetail is { } page)
        {
            page.Changed -= OnPullDetailChanged;
            page.Close();
        }

        if (_issueDetail is { } issue)
        {
            issue.Changed -= OnIssueDetailChanged;
            issue.Close();
        }

        if (_hosting is not { } store)
            return;
        store.Changed -= OnHostingChanged;
        store.Stop();
    }

    /// <summary>The page model's footer operation (RepoSession.beginOperation, set on pullDetail at 1410): an action's
    /// title shows in <see cref="RunningTitle"/> from its start (on the UI thread; a start on another thread is queued
    /// there) until the returned action runs (any thread, once; the end is queued to the UI thread after the start).
    /// </summary>
    private Action BeginPageOperation(string title)
    {
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        if (dispatcher is null)
            return static () => { };
        // UI thread only: the operation shown, until its end.
        RunningOperation? running = null;

        void Begin()
        {
            if (!_disposed)
                running = BeginRunning(title);
        }

        void End()
        {
            if (running is not { } operation)
                return;
            running = null;
            EndRunning(operation);
        }

        if (dispatcher.HasThreadAccess)
            Begin();
        else
            dispatcher.TryEnqueue(Begin);
        int ended = 0;
        return () =>
        {
            if (Interlocked.Exchange(ref ended, 1) == 1)
                return;
            if (dispatcher.HasThreadAccess)
                End();
            else
                dispatcher.TryEnqueue(End);
        };
    }

    /// <summary>The local diff's network operation: the profile's account tokens through the token gate, as a fetch
    /// gets them.</summary>
    private static readonly RepoOperation PullRequestDiffOperation = new("Diff pull request") { IsNetwork = true };

    /// <summary>
    /// An Azure DevOps pull request's files with their patches (Azure serves none), for the page's Files tab
    /// (<see cref="PullRequestPage"/>'s <c>localFiles</c>; RepoSession.pullRequestFiles(of:remote:) 6790-6815): its two
    /// branches fetched from <paramref name="remote"/> and diffed here (<see cref="GitOperations.PullRequestFilesAsync"/>:
    /// no ref or FETCH_HEAD moves), off the UI thread, once the tab's profile is resolved, with the operations of a
    /// network write (the profile's tokens only where the gate lets them go). A failure is the tab's line: git's words
    /// (redacted and sanitized line by line), Histq's own, or "The source branch is no longer on the host." when git
    /// says the head branch is gone. Anything else throws, and the page says the files could not be diffed. The page's
    /// load or the tab closing cancels it while it waits for the lane, never a running git. Any thread.
    /// </summary>
    private Task<Loadable<IReadOnlyList<HostedPullRequestFile>>> PullRequestFilesAsync(
        HostedPullRequest pull, string remote, CancellationToken ct) =>
        Task.Run(async () =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cancel.Token);
            CancellationToken token = linked.Token;
            try
            {
                await ProfileResolved.WaitAsync(token).ConfigureAwait(false);
                GitOperations ops = await WriteOperationsAsync(PullRequestDiffOperation).ConfigureAwait(false);
                IReadOnlyList<HostedPullRequestFile> files = await ops.PullRequestFilesAsync(
                    remote, pull.Head.Ref, pull.Base.Ref, pull.Head.Sha, pull.Base.Sha, fromFork: pull.Head.Label is null,
                    token).ConfigureAwait(false);
                return Loadable<IReadOnlyList<HostedPullRequestFile>>.Loaded(files);
            }
            catch (Exception error) when (PullRequestFilesMessage(error, pull.Head.Ref) is { } message)
            {
                return Loadable<IReadOnlyList<HostedPullRequestFile>>.Failed(message);
            }
        }, CancellationToken.None);

    /// <summary>The Files tab's line for a failed local diff (RepoSession.message(for:) with the gone branch's words);
    /// null for a failure Histq does not expect (the page then says the files could not be diffed).</summary>
    private static string? PullRequestFilesMessage(Exception error, string head)
    {
        switch (error)
        {
            case PullRequestDiffError diff:
                return diff.Message;
            case GitError or NetworkTokenWithheld:
                // git's words for a branch the host deleted: "fatal: couldn't find remote ref refs/heads/<branch>".
                string raw = error is GitError git ? git.StderrTail : error.Message;
                string suffix = "couldn't find remote ref refs/heads/" + head;
                bool gone = raw.Split('\n').Any(line => line.TrimEnd('\r').EndsWith(suffix, StringComparison.Ordinal));
                return gone ? "The source branch is no longer on the host." : WriteMessage(error);
            case GitOperationError or GitExecutableError or ProfileMissingError or AskPassMissingError
                or InvalidOperationException:
                return WriteMessage(error);
            default:
                return null;
        }
    }

    /// <summary>The page model changed (any thread, also inside Load and Close on the UI thread):
    /// <see cref="PullDetailChanged"/> is queued on the UI thread, once until it ran.</summary>
    private void OnPullDetailChanged()
    {
        if (Interlocked.Exchange(ref _pullChangeQueued, 1) == 1)
            return;
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        if (dispatcher is null || !dispatcher.TryEnqueue(RaisePullDetailChanged))
            Volatile.Write(ref _pullChangeQueued, 0);
    }

    private void RaisePullDetailChanged()
    {
        Volatile.Write(ref _pullChangeQueued, 0);
        if (_disposed)
            return;
        try
        {
            PullDetailChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.PullDetailChanged", error);
        }
    }

    /// <summary>The issue page model changed (any thread, also inside Load and Close on the UI thread):
    /// <see cref="IssueDetailChanged"/> is queued on the UI thread, once until it ran.</summary>
    private void OnIssueDetailChanged()
    {
        if (Interlocked.Exchange(ref _issueChangeQueued, 1) == 1)
            return;
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        if (dispatcher is null || !dispatcher.TryEnqueue(RaiseIssueDetailChanged))
            Volatile.Write(ref _issueChangeQueued, 0);
    }

    private void RaiseIssueDetailChanged()
    {
        Volatile.Write(ref _issueChangeQueued, 0);
        if (_disposed)
            return;
        try
        {
            IssueDetailChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.IssueDetailChanged", error);
        }
    }

    /// <summary>The token seam (<see cref="HostingAccessToken"/>): the account's token from the profiles' credential
    /// store, off the UI thread; null before the profiles are bound. Never logged.</summary>
    private Task<string?> HostingAccessTokenAsync(
        HostingAccount account, Guid profileId, string? rejected, CancellationToken cancellationToken)
    {
        ProfileLibrary? library;
        lock (_gate)
            library = _profiles;
        return library is null
            ? Task.FromResult<string?>(null)
            : HostingTokens.AccessTokenAsync(account, profileId, library.Credentials, rejected).WaitAsync(cancellationToken);
    }

    /// <summary>The PRs tab's lists the sidebar shows (the Mac's <c>SidebarSections.pullRequestLists</c>), read from
    /// the prefs; called by the store off the UI thread.</summary>
    private IReadOnlyCollection<HostingList> ShownHostingLists()
    {
        IReadOnlyList<SidebarSectionId> ids = SidebarSections.Read(_preferences).Ids(SidebarTab.Prs);
        return [.. HostingLists.All.Where(list => ids.Any(id => id.Name() == list.RawValue))];
    }

    /// <summary>The store changed (any thread): <see cref="HostingChanged"/> is queued on the UI thread, once until it
    /// ran.</summary>
    private void OnHostingChanged()
    {
        if (Interlocked.Exchange(ref _hostingChangeQueued, 1) == 1)
            return;
        DispatcherQueue? dispatcher;
        lock (_gate)
            dispatcher = _dispatcher;
        if (dispatcher is null || !dispatcher.TryEnqueue(RaiseHostingChanged))
            Volatile.Write(ref _hostingChangeQueued, 0);
    }

    private void RaiseHostingChanged()
    {
        Volatile.Write(ref _hostingChangeQueued, 0);
        if (_disposed)
            return;
        try
        {
            HostingChanged?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("RepoTabSession.HostingChanged", error);
        }
    }
}
