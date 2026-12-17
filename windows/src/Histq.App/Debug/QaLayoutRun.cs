#if HISTQ_QA
// QA builds `-HistqLayoutProbe <case>` (M11 tasks 1.6 and 2.4): a layout preset's area rects at a fixed client size,
// written to `<stateDir>\Probes\layout-<case>.json` and graded by `windows/scripts/qa-data.sh check-layout`.
using System.Diagnostics;
using System.Text.Json;
using Histq.App.Detail;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Sidebar;
using Histq.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqLayoutProbe &lt;case&gt;</c> (M11 task 1.6, the classic baseline of gate L1; QA builds, alone): refused
    /// (exit 2) without <c>-HistqStateDir</c>, without a case label of letters, digits, <c>-</c> and <c>_</c>, without
    /// <c>-HistqClientSize &lt;w&gt;,&lt;h&gt;</c> (effective pixels), without <c>-HistqLayoutConflicts &lt;dir&gt;</c>
    /// (a fresh fx-conflicts copy) or without a hosting stub flag (<c>-HistqGitHubStub YES</c>: the PR state's tab takes
    /// the stub through its origin and never reaches a real host). On the front window's repo tab (<c>-HistqOpen</c>, a
    /// fresh fx-ops copy): the window is restored if maximized, moved to its monitor's work area and its client area
    /// resized to the size asked (<c>AppWindow.ResizeClient</c>, times the window's scale); the work area, the scale and
    /// the actual client size are recorded first, and an actual size other than the one asked fails the run. Then each
    /// state in turn, measured after two drawn frames and a layout pass: <c>graph</c> (the first data's default
    /// selection), <c>files</c> (HEAD's row selected, its Files card filled), <c>diff</c> (the Files card's first row
    /// clicked, the diff's content shown), <c>terminal</c> (the drawer shown pending, as "Open terminal with each new
    /// tab" shows it: no shell), <c>hostedPr</c> (the PRs tab's #1 clicked once listed, its page loaded) and
    /// <c>conflict</c> (the <c>-HistqLayoutConflicts</c> folder opened in a new tab of the window, the WIP row selected
    /// and <c>lf.txt</c>'s conflict editor shown). Each state lists the areas sidebar, graph, detail, diff,
    /// conflictEditor, hostedPr, terminal and fileList (the commit detail's Files card) as {x, y, w, h} in effective
    /// pixels relative to the window's client area (2 decimals), null when not shown (the element or an ancestor not
    /// Visible, or no size). No screenshot (no shared QA capture helper). Never a path or an environment value: an
    /// unexpected failure records its type only. Exit 0 when every state was measured, 1 otherwise, 3 on the watchdog.
    /// <para>
    /// Task 2.4 (gate L1's matrix): <c>-HistqLayoutPreset &lt;classic|stacked|columns|focus&gt;</c> (default classic)
    /// and <c>-HistqLayoutHide &lt;sidebar|detail&gt;</c> (default both shown). Before anything is applied the run
    /// records what the app read at launch (<c>presetAtStart</c>, <c>stackedSplit</c>, <c>columnsWidths</c>), so a
    /// second launch on the same state folder proves the preset persisted. After the resize, the preset and the side
    /// panels are applied only through the View menu's setters (<see cref="WindowManager.SetLayoutPreset"/>,
    /// <see cref="WindowManager.ToggleSidebar"/>, <see cref="WindowManager.ToggleDetail"/>), each only when it differs
    /// (they toggle), then two frames; the client size is read again (Columns grows a narrower window) and
    /// <c>preset</c>, <c>showSidebar</c>, <c>showDetail</c> recorded. Then the same states; then <c>tabSwitch</c>: the
    /// first tab selected again, HEAD's first file opened, the areas measured, the conflicts tab selected, the detail
    /// toggled off and back on there (<c>changedWhileHidden</c>), the first one again, and the areas and the preset
    /// measured once the diff shows again. In a Focus run, last: the stored
    /// <c>presetBeforeFocus</c> read back once the Focus choice is written, Focus chosen again and the preset it
    /// returned to recorded (<c>focusReturnedTo</c>). <c>presetAtEnd</c>: the preset when the run ends (what the next
    /// launch reads).
    /// </para>
    /// </summary>
    internal sealed class QaLayoutRun
    {
        private const string Flag = "-HistqLayoutProbe";
        private const string ClientSizeFlag = "-HistqClientSize";
        private const string ConflictsFlag = "-HistqLayoutConflicts";
        private const string PresetFlag = "-HistqLayoutPreset";
        private const string HideFlag = "-HistqLayoutHide";
        private const string ConflictFile = "lf.txt";
        private const int StubPullRequest = 1;

        /// <summary>What <see cref="TabSwitchAsync"/> changes while the first tab is hidden: the detail toggled off and
        /// back on through the View menu's setter.</summary>
        private const string ChangedWhileHidden = "toggleDetailOffOn";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan ResizeLimit = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

        private readonly string? _case;
        private readonly (int Width, int Height)? _size;
        private readonly string? _conflicts;
        private readonly string _preset;
        private readonly string? _hide;
        private readonly LayoutProbe _result = new();
        private readonly Lock _gate = new();
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;

        private QaLayoutRun(string? testCase, (int Width, int Height)? size, string? conflicts, string? preset,
            string? hide)
        {
            _case = testCase;
            _size = size;
            _conflicts = conflicts;
            _preset = preset ?? LayoutPreset.Classic.RawValue;
            _hide = hide;
        }

        /// <summary>The preset asked (a known value, see <see cref="Start"/>).</summary>
        private LayoutPreset Preset => LayoutPreset.Resolve(_preset);

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqLayoutProbe</c>.</summary>
        public static QaLayoutRun? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            var flags = new LaunchFlags(arguments);
            return new QaLayoutRun(
                QaFlags.NonEmpty(flags.String(Flag)), flags.Size(ClientSizeFlag),
                QaFlags.NonEmpty(flags.String(ConflictsFlag)), QaFlags.NonEmpty(flags.String(PresetFlag)),
                QaFlags.NonEmpty(flags.String(HideFlag)));
        }

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            bool known = _case is { Length: <= 64 } label
                && label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
            _file = Path.Combine(paths.Root, "Probes", known ? $"layout-{_case}.json" : "layout-refused.json");
            lock (_gate)
            {
                _result.Case = known ? _case : null;
                if (_size is { } size)
                    _result.RequestedClientSize = new Extent(size.Width, size.Height);
            }

            string? refusal = !paths.IsStateDirMode
                ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the layout probe runs only in state-dir runs"
                : !known
                    ? $"refused: {Flag} takes a case label of letters, digits, - and _"
                    : _preset is not ("classic" or "stacked" or "columns" or "focus")
                        ? $"refused: {PresetFlag} takes classic, stacked, columns or focus"
                        : _hide is not (null or "sidebar" or "detail")
                            ? $"refused: {HideFlag} takes sidebar or detail"
                            : _size is null
                                ? $"refused: {ClientSizeFlag} <w>,<h> (effective pixels) is required"
                                : _conflicts is null
                                    ? $"refused: {ConflictsFlag} <fx-conflicts folder> is required"
                                    : !GitHubStub.IsEnabled
                                        ? "refused: a hosting stub flag (-HistqGitHubStub YES) is required"
                                        : null;
            if (refusal is not null)
            {
                _ = RefuseAsync(ready, refusal);
                return;
            }

            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = RunAsync(windows, ready);
        }

        private async Task RefuseAsync(Task ready, string reason)
        {
            await ready;
            lock (_gate)
            {
                _result.Refused = true;
                _result.Refusal = reason;
            }

            await Task.Run(() => Finish(reason, 2, "refused"));
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            try
            {
                // Resumes on the UI thread, as every await below.
                await ready;
                // What the app read at launch, before the run applies anything.
                lock (_gate)
                {
                    _result.PresetAtStart = windows.CurrentLayoutPreset.RawValue;
                    _result.StackedSplit = windows.StackedSplit;
                    _result.ColumnsWidths = windows.ColumnsWidths.Encoded;
                }

                await windows.QaSettleAsync(SettleLimit);

                _step = "tab";
                (MainWindow window, Guid tabId, RepoLayoutView layout) = await RepoTabAsync(windows);
                await LoadedAsync(layout);
                Step();

                _step = "resize";
                await ResizeAsync(window);
                Step();

                _step = "preset";
                await PresetAsync(windows, window);
                Step();

                _step = "graph";
                await WaitAsync(() => layout.QaGraph.SelectedItem is not null, "no row was selected by default");
                await MeasureAsync("graph", window, layout);

                _step = "files";
                await HeadFilesAsync(layout);
                await MeasureAsync("files", window, layout);

                _step = "diff";
                await FirstFileAsync(layout);
                await MeasureAsync("diff", window, layout);
                layout.QaCloseDiff();
                await WaitAsync(() => !layout.QaDiffOpen && layout.QaGraphCard.Visibility == Visibility.Visible,
                    "the diff did not close");

                _step = "terminal";
                window.Terminals.Show(tabId);
                await WaitAsync(() => window.Terminals.StateOf(tabId).Shown && layout.Terminal is not null,
                    "the drawer did not show");
                await MeasureAsync("terminal", window, layout);
                window.Terminals.Close(tabId);
                await WaitAsync(() => window.Terminals.StateOf(tabId) is { Shown: false }, "the drawer did not hide");

                _step = "hostedPr";
                await HostedAsync(window, layout);

                _step = "conflict";
                (Guid conflictTab, RepoLayoutView conflictLayout) = await ConflictAsync(window, layout);

                _step = "tabSwitch";
                await TabSwitchAsync(windows, window, (tabId, layout), (conflictTab, conflictLayout));
                Step();

                if (Preset == LayoutPreset.Focus)
                {
                    _step = "focusMemory";
                    await FocusMemoryAsync(windows);
                    Step();
                }

                lock (_gate)
                    _result.PresetAtEnd = windows.CurrentLayoutPreset.RawValue;
            }
            catch (Exception error)
            {
                failure = error is StepFailed or TimeoutException
                    ? $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}"
                    : $"{_step}: {error.GetType().Name}";
                lock (_gate)
                    _result.FailedStep = _step;
            }

            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

        /// <summary>The work area and scale recorded, then the client area resized to the size asked (effective pixels
        /// times the scale) and the actual size recorded; a size other than the one asked fails.</summary>
        private async Task ResizeAsync(MainWindow window)
        {
            (int width, int height) = _size!.Value;
            double scale = window.Content.XamlRoot?.RasterizationScale is double found && found > 0
                ? found
                : throw new StepFailed("the window has no scale");
            AppWindow app = window.AppWindow;
            RectInt32 work = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Nearest).WorkArea;
            lock (_gate)
            {
                _result.DpiScale = scale;
                _result.WorkArea = new Box(Epx(work.X, scale), Epx(work.Y, scale), Epx(work.Width, scale),
                    Epx(work.Height, scale));
            }

            if (app.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } presenter)
                presenter.Restore();
            app.Move(new PointInt32(work.X, work.Y));
            var target = new SizeInt32((int)Math.Round(width * scale), (int)Math.Round(height * scale));
            // With the content extended into the title bar, ResizeClient leaves the client area off by the caption's
            // height: ask again with that difference taken off (a few tries), and still fail on any other size.
            var ask = target;
            SizeInt32 actual = default;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                SizeInt32 before = app.ClientSize;
                app.ResizeClient(ask);
                var clock = Stopwatch.StartNew();
                while (app.ClientSize == before && before != target && clock.Elapsed < ResizeLimit)
                    await Task.Delay(Poll);
                await QaTabProbes.FramesAsync(2);
                actual = app.ClientSize;
                if (actual == target)
                    break;
                ask = new SizeInt32(ask.Width + target.Width - actual.Width, ask.Height + target.Height - actual.Height);
            }
            lock (_gate)
                _result.ActualClientSize = new Extent(Epx(actual.Width, scale), Epx(actual.Height, scale));
            if (actual != target)
                throw new StepFailed("the client area did not take the size asked (clamped by the screen?)");
        }

        /// <summary>The preset and the side panels asked, applied through the View menu's setters only where they differ
        /// (each toggles), then two frames; the client size read again (Columns grows a narrower window) and what
        /// shows recorded. A preset other than the one asked fails.</summary>
        private async Task PresetAsync(WindowManager windows, MainWindow window)
        {
            if (windows.CurrentLayoutPreset != Preset)
                windows.SetLayoutPreset(Preset);
            if (windows.ShowSidebar != (_hide != "sidebar"))
                windows.ToggleSidebar();
            if (windows.ShowDetail != (_hide != "detail"))
                windows.ToggleDetail();
            await QaTabProbes.FramesAsync(2);
            double scale = window.Content.XamlRoot?.RasterizationScale is double found && found > 0 ? found : 1;
            SizeInt32 actual = window.AppWindow.ClientSize;
            lock (_gate)
            {
                _result.Preset = windows.CurrentLayoutPreset.RawValue;
                _result.ShowSidebar = windows.ShowSidebar;
                _result.ShowDetail = windows.ShowDetail;
                _result.ActualClientSize = new Extent(Epx(actual.Width, scale), Epx(actual.Height, scale));
            }

            if (windows.CurrentLayoutPreset != Preset)
                throw new StepFailed("the preset asked did not apply");
        }

        /// <summary>HEAD's row selected and its Files card filled.</summary>
        private static async Task HeadFilesAsync(RepoLayoutView layout)
        {
            GraphData data = layout.QaGraph.Data ?? throw new StepFailed("the graph has no data");
            string head = data.Refs?.Head?.Commit ?? data.Snapshot.Status?.Branch.Commit
                ?? throw new StepFailed("HEAD has no commit");
            if (!layout.QaGraph.Select(new GraphItem(GraphItemKind.Commit, head)))
                throw new StepFailed("HEAD has no row in the graph");
            CommitDetailPanel detail = layout.QaDetail;
            await WaitAsync(() => detail.QaFilesExpected && detail.QaShowsFiles, "HEAD's files did not show");
        }

        /// <summary>The Files card's first row clicked and the diff's content shown.</summary>
        private static async Task FirstFileAsync(RepoLayoutView layout)
        {
            FileListView list = layout.QaDetail.QaFilesCard.QaList;
            FileListRow row = list.QaFileRows().FirstOrDefault() ?? throw new StepFailed("HEAD changed no file");
            list.QaClick(row);
            await WaitAsync(() => layout.QaDiff is { QaShowsContent: true } && layout.QaDiffOpen, "the diff did not show");
        }

        /// <summary>The first tab selected again with HEAD's first file open, measured; the conflicts tab selected, the
        /// detail toggled off and back on there (the kept first layout gets the change while collapsed), then the first
        /// tab again, and measured with the preset once its diff shows again (the kept layout's placement).</summary>
        private async Task TabSwitchAsync(WindowManager windows, MainWindow window, (Guid Id, RepoLayoutView Layout) first,
            (Guid Id, RepoLayoutView Layout) conflicts)
        {
            RepoLayoutView layout = first.Layout;
            await SelectTabAsync(window, first);
            await HeadFilesAsync(layout);
            await FirstFileAsync(layout);
            await DiffInWindowAsync(window, layout, "the diff did not show before the tab switch");
            SortedDictionary<string, Box?> before = await AreasAsync(window, layout);
            await SelectTabAsync(window, conflicts);
            await QaTabProbes.FramesAsync(2);
            // A layout change while the first tab's layout is kept collapsed: it must re-apply when shown again.
            windows.ToggleDetail();
            await QaTabProbes.FramesAsync(2);
            windows.ToggleDetail();
            await QaTabProbes.FramesAsync(2);
            await SelectTabAsync(window, first);
            await DiffInWindowAsync(window, layout, "the diff did not show again after the tab switch");
            SortedDictionary<string, Box?> after = await AreasAsync(window, layout);
            lock (_gate)
                _result.TabSwitch = new TabSwitchProbe(
                    windows.CurrentLayoutPreset.RawValue, ChangedWhileHidden, before, after);
        }

        /// <summary>Selects <paramref name="tab"/>; done once its kept layout (that instance) is the one shown, loaded
        /// and Visible in the window.</summary>
        private static async Task SelectTabAsync(MainWindow window, (Guid Id, RepoLayoutView Layout) tab)
        {
            window.Apply(model => model.SelectTab(tab.Id));
            await WaitAsync(() => window.Tabs.SelectedTabId == tab.Id
                && ReferenceEquals(window.QaContentHost.QaShownLayout(window.Tabs), tab.Layout)
                && tab.Layout is { IsLoaded: true, XamlRoot: not null, Visibility: Visibility.Visible },
                "the tab's kept layout was not shown again");
        }

        /// <summary>The diff's content shown and its rect in the window (it and its ancestors Visible).</summary>
        private static Task DiffInWindowAsync(MainWindow window, RepoLayoutView layout, string what) =>
            WaitAsync(() => layout.QaDiff is { QaShowsContent: true } diff && layout.QaDiffOpen
                && RectOf(diff, window.Content) is not null, what);

        /// <summary>Focus memory: the stored presetBeforeFocus read back once the Focus choice is written (it is
        /// written first), then Focus chosen again and the preset it returned to recorded.</summary>
        private async Task FocusMemoryAsync(WindowManager windows)
        {
            Preferences preferences = windows.Preferences;
            await WaitAsync(() => preferences.Get<string>(PrefKey.LayoutPreset) == LayoutPreset.Focus.RawValue,
                "the Focus choice was not written");
            string before = LayoutPreset.Resolve(preferences.Get<string>(PrefKey.PresetBeforeFocus)).RawValue;
            windows.SetLayoutPreset(LayoutPreset.Focus);
            await QaTabProbes.FramesAsync(2);
            lock (_gate)
            {
                _result.PresetBeforeFocus = before;
                _result.FocusReturnedTo = windows.CurrentLayoutPreset.RawValue;
            }
        }

        /// <summary>The PRs tab's #1 clicked once the stub lists it, measured once its page loaded, then closed and the
        /// Branches tab shown again.</summary>
        private async Task HostedAsync(MainWindow window, RepoLayoutView layout)
        {
            RepoTabSession session = layout.QaSession;
            HostingStore store = session.Hosting;
            var item = new HostedItem.PullRequest(StubPullRequest);
            await WaitAsync(() => store.Connection is HostingConnection.Connected, "the tab did not connect to the stub");
            layout.QaSidebar.ShowTab(SidebarTab.Prs);
            await WaitAsync(() => store.Row(item) is not null, "#1 did not show in the PRs tab");
            layout.QaSidebar.ClickHosted(item);
            await WaitAsync(() => Equals(session.OpenHosted, item) && layout.QaHostedCard is not null
                && session.PullDetail.State.State is LoadableState.Loaded or LoadableState.Failed,
                "#1's page did not load");
            if (session.PullDetail.State.State != LoadableState.Loaded)
                throw new StepFailed("#1's page failed to load");
            await MeasureAsync("hostedPr", window, layout);
            session.CloseHosted();
            layout.QaSidebar.ShowTab(SidebarTab.Branches);
            await WaitAsync(() => layout.QaHostedCard is null, "#1 did not close");
        }

        /// <summary>The conflicts folder opened in a new tab of the window, its WIP row selected and the conflict
        /// editor of <see cref="ConflictFile"/> shown; the new tab's id and layout.</summary>
        private async Task<(Guid Id, RepoLayoutView Layout)> ConflictAsync(MainWindow window, RepoLayoutView first)
        {
            window.Apply(model => model.OpenTab(_conflicts));
            RepoLayoutView? layout = null;
            await WaitAsync(() =>
            {
                layout = window.QaContentHost.QaShownLayout(window.Tabs);
                return layout is { IsLoaded: true, XamlRoot: not null } && !ReferenceEquals(layout, first);
            }, "the conflicts tab was not shown");
            RepoLayoutView shown = layout!;
            await LoadedAsync(shown);
            await WaitAsync(() => shown.QaGraph.Select(new GraphItem(GraphItemKind.Wip, "wip")), "no WIP row");
            await QaTabProbes.FramesAsync(2);
            shown.QaSession.SelectConflict(ConflictFile);
            await WaitAsync(() => shown.QaConflictEditor is { QaShowsContent: true }, "the conflict editor did not show");
            await MeasureAsync("conflict", window, shown);
            return (window.Tabs.SelectedTabId ?? throw new StepFailed("the conflicts tab is not selected"), shown);
        }

        /// <summary>The layout's first data in: the graph's placeholder gone without a load error.</summary>
        private static async Task LoadedAsync(RepoLayoutView layout)
        {
            await WaitAsync(() => (layout.QaGraph.Data is not null && !layout.QaShowsPlaceholder) || layout.QaLoadFailed,
                "the log did not load");
            if (layout.QaLoadFailed)
                throw new StepFailed("the log failed to load");
        }

        /// <summary>Every area's rect as <see cref="AreasAsync"/> measures it, kept as <paramref name="state"/>.</summary>
        private async Task MeasureAsync(string state, MainWindow window, RepoLayoutView layout)
        {
            SortedDictionary<string, Box?> areas = await AreasAsync(window, layout);
            lock (_gate)
                _result.States[state] = areas;
            Step();
        }

        /// <summary>Two drawn frames and a layout pass, then every area's rect as shown now.</summary>
        private static async Task<SortedDictionary<string, Box?>> AreasAsync(MainWindow window, RepoLayoutView layout)
        {
            await QaTabProbes.FramesAsync(2);
            UIElement root = window.Content;
            root.UpdateLayout();
            var areas = new SortedDictionary<string, Box?>(StringComparer.Ordinal);
            foreach ((string name, FrameworkElement? element) in layout.QaAreas())
                areas[name] = element is null ? null : RectOf(element, root);
            return areas;
        }

        /// <summary><paramref name="element"/>'s rect relative to <paramref name="root"/> (the window's client area) in
        /// effective pixels; null when it or an ancestor is not Visible, it is not in the window, or it has no size.</summary>
        private static Box? RectOf(FrameworkElement element, UIElement root)
        {
            if (element.XamlRoot is null || element.ActualWidth <= 0 || element.ActualHeight <= 0)
                return null;
            for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is UIElement { Visibility: not Visibility.Visible })
                    return null;
                if (ReferenceEquals(node, root))
                {
                    Point origin = element.TransformToVisual(root).TransformPoint(new Point(0, 0));
                    return new Box(Round(origin.X), Round(origin.Y), Round(element.ActualWidth), Round(element.ActualHeight));
                }
            }

            return null;
        }

        private static double Round(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

        private static double Epx(int physical, double scale) => Round(physical / scale);

        /// <summary>The front window's selected repo tab once its layout and session are mounted.</summary>
        private static async Task<(MainWindow Window, Guid TabId, RepoLayoutView Layout)> RepoTabAsync(WindowManager windows)
        {
            (MainWindow, Guid, RepoLayoutView)? found = null;
            await WaitAsync(() =>
            {
                if (windows.Windows.FirstOrDefault() is { } window
                    && window.QaContentHost.QaShownLayout(window.Tabs) is { IsLoaded: true, XamlRoot: not null } layout
                    && window.Tabs.SelectedTabId is { } id && window.SessionOf(id) is not null)
                {
                    found = (window, id, layout);
                }

                return found is not null;
            }, "no repo tab was shown (open one with -HistqOpen <repo>)");
            return found!.Value;
        }

        /// <summary>Polls <paramref name="done"/> on the UI thread until it holds; a timeout after
        /// <see cref="LoadLimit"/> says <paramref name="what"/>.</summary>
        private static async Task WaitAsync(Func<bool> done, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed > LoadLimit)
                    throw new TimeoutException(what);
                await Task.Delay(Poll);
            }
        }

        private void Step()
        {
            lock (_gate)
                _result.Steps.Add(_step);
        }

        /// <summary>Writes layout-&lt;case&gt;.json, then exits with <paramref name="code"/>; only the first call (any
        /// thread). A failed write is only traced: the exit code still tells.</summary>
        private void Finish(string? error, int code, string endedBy)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                lock (_gate)
                {
                    _result.Ok = error is null;
                    _result.Error = error;
                    _result.Exit = code;
                    _result.EndedBy = endedBy;
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>A failure of the run's own (its message is a fixed text, written to the probe).</summary>
        private sealed class StepFailed(string message) : Exception(message);

        /// <summary>A rect in effective pixels.</summary>
        internal sealed record Box(double X, double Y, double W, double H);

        /// <summary>A size in effective pixels.</summary>
        internal sealed record Extent(double W, double H);

        /// <summary>The tab switch: the preset once back, the layout change made while the first tab was hidden, and
        /// the areas before and after it.</summary>
        internal sealed record TabSwitchProbe(
            string Preset, string ChangedWhileHidden, SortedDictionary<string, Box?> Before,
            SortedDictionary<string, Box?> After);

        /// <summary>Probes\layout-&lt;case&gt;.json.</summary>
        private sealed class LayoutProbe
        {
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public string? Case { get; set; }
            public Extent? RequestedClientSize { get; set; }
            public Extent? ActualClientSize { get; set; }
            public Box? WorkArea { get; set; }
            public double? DpiScale { get; set; }
            public string? Preset { get; set; }
            public string? PresetAtStart { get; set; }
            public double? StackedSplit { get; set; }
            public string? ColumnsWidths { get; set; }
            public bool? ShowSidebar { get; set; }
            public bool? ShowDetail { get; set; }
            public TabSwitchProbe? TabSwitch { get; set; }
            public string? PresetBeforeFocus { get; set; }
            public string? FocusReturnedTo { get; set; }
            public string? PresetAtEnd { get; set; }
            public List<string> Steps { get; set; } = [];
            public SortedDictionary<string, SortedDictionary<string, Box?>> States { get; set; } =
                new(StringComparer.Ordinal);
        }
    }
}

namespace Histq.App.Repo
{
    /// <summary>What the layout probe measures of a repo layout (<see cref="QaLayoutRun"/>).</summary>
    public sealed partial class RepoLayoutView
    {
        /// <summary>The graph's card.</summary>
        internal FrameworkElement QaGraphCard => _graphCard;

        /// <summary>The open pull request's or issue's card while it shows; null otherwise.</summary>
        internal FrameworkElement? QaHostedCard => IsHostedOpen ? _hostedCard!.Card : null;

        /// <summary>The probe's areas by name (an element not made yet: null).</summary>
        internal IEnumerable<(string Name, FrameworkElement? Element)> QaAreas() =>
        [
            ("sidebar", SidebarPanel), ("graph", _graphCard), ("detail", DetailPanel), ("diff", _diff),
            ("conflictEditor", _conflictEditor), ("hostedPr", _hostedCard?.Card), ("terminal", _terminal),
            ("fileList", _detail.QaFilesCardBorder),
        ];
    }
}

namespace Histq.App.Detail
{
    /// <summary>What the layout probe measures of the commit detail (<see cref="QaLayoutRun"/>).</summary>
    internal sealed partial class CommitDetailPanel
    {
        /// <summary>The Files card's border.</summary>
        internal FrameworkElement QaFilesCardBorder => _filesCard;
    }
}
#endif
