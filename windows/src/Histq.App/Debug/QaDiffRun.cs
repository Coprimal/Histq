#if HISTQ_QA
// QA builds `-HistqDiffProbe <case>` (M11 task 8.4, gate D1): the diff table's rows kept in place across a quiet reload
// and a comment box, another file at its top, and the wrapped non-ASCII measuring off the UI thread, written to
// `<stateDir>\Probes\diff-<case>.json` and graded by `windows/scripts/qa-data.sh check-diff`. Ported from the Mac's
// catch-up commits 4def734, 6f6274e, 93951ad and d9aef1c (DiffLineTable.swift at d4ecc67), which the Mac checked by
// hand; the frame monitor is QaPaletteRun's.
using System.Diagnostics;
using System.Text.Json;
using Histq.App.Diff;
using Histq.App.Hosting;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Sidebar;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqDiffProbe reload|new-file|comment-box|nonascii-10k</c> (M11 gate D1; QA builds, with
    /// <c>-HistqStateDir</c>, alone): refused (exit 2) without <c>-HistqStateDir</c> or with another case. Once the front
    /// window's repo tab has its log and a second has passed:
    /// <list type="bullet">
    /// <item><c>reload</c> (on fx-diff-nonascii): HEAD's <see cref="WideFile"/> opened as a file row's click opens it,
    /// Wrap Lines on and its measuring done, scrolled to the middle and part way into a row, then read again quietly
    /// (<see cref="DiffView.Reload"/>, as after a stage): the top row and its top before and after (gate: the same row,
    /// its top within 1 epx).</item>
    /// <item><c>new-file</c> (on fx-diff-nonascii): <see cref="WideFile"/> opened and scrolled to the middle, then
    /// <see cref="OtherFile"/> opened (a long file, so a kept offset would show): its top row and offset (gate: row 0,
    /// offset 0).</item>
    /// <item><c>comment-box</c> (with <c>-HistqGitHubStub YES</c> on <c>qa-data.sh pr-stub-repo</c>, as
    /// <c>-HistqPrRun stub</c>): pull request #1 opened by its PRs tab row's click path, Files changed shown, its lines
    /// held a little shorter than their rows (so the stub's short file scrolls, and the box still fits under its line,
    /// which the press would otherwise scroll into view, as the Mac does), scrolled <see cref="BoxScroll"/> epx, then
    /// the "+" press on the first line (the box opens under it): the tops of the rows from the top one to the box's row
    /// before and after (gate: each within 1 epx, the offset kept), with the box's bottom and the held height.</item>
    /// <item><c>nonascii-10k</c> (on fx-diff-nonascii): Wrap Lines on, then <see cref="WideFile"/> (a 10,000-line file of
    /// wrapped CJK, accented Latin and emoji; its diff about 12,000 rows) opened, timed from the click until its
    /// background measuring is done and 300 ms after: the largest gap between two UI frames (gate: under 100 ms), the
    /// rows shown on more than one line, the texts guessed and measured off the UI thread (gate: more than 0).</item>
    /// </list>
    /// Every case records the first row drawn after its action and that row's text (sanitized, at most 80 characters:
    /// a fixture's line), so rows that are laid out but not drawn fail. Records ids, rows, offsets, counts, booleans and
    /// timings; no path beyond the fixed file names, no clipboard. Exit 0 when every step ran, 1 otherwise, 3 on the
    /// watchdog.
    /// </summary>
    internal sealed class QaDiffRun
    {
        private const string Flag = "-HistqDiffProbe";

        /// <summary>fx-diff-nonascii's wrapped non-ASCII file (qa-data.sh; keep in sync).</summary>
        internal const string WideFile = "src/Wide.txt";

        /// <summary>fx-diff-nonascii's other long file.</summary>
        internal const string OtherFile = "src/Other.txt";

        /// <summary>The comment-box case's scroll (epx): part way into the hunk header, above the box's line.</summary>
        private const double BoxScroll = 10;

        private const int StubPullRequest = 1;

        private static readonly string[] Cases = ["reload", "new-file", "comment-box", "nonascii-10k"];
        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromSeconds(120);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(20);

        /// <summary>How long after the measuring ended the frame gaps are still watched.</summary>
        private static readonly TimeSpan AfterWatch = TimeSpan.FromMilliseconds(300);

        private readonly DiffProbe _result = new();
        private readonly Lock _gate = new();
        private readonly string _case;
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;

        private QaDiffRun(string probeCase) => _case = probeCase;

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqDiffProbe</c>.</summary>
        public static QaDiffRun? Read(IReadOnlyList<string> arguments) =>
            new LaunchFlags(arguments).String(Flag) is { } probeCase ? new QaDiffRun(probeCase) : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            string name = Cases.Contains(_case, StringComparer.Ordinal) ? _case : "refused";
            _file = Path.Combine(paths.Root, "Probes", $"diff-{name}.json");
            _result.Case = name;
            if (!paths.IsStateDirMode)
            {
                _ = RefuseAsync(ready, $"refused: {StatePaths.StateDirFlag} <dir> is required: the diff probe runs only "
                    + "in state-dir runs");
                return;
            }

            if (name == "refused")
            {
                _ = RefuseAsync(ready, $"refused: {Flag} takes {string.Join(", ", Cases)}");
                return;
            }

            if (name == "comment-box" && !GitHubStub.IsEnabled)
            {
                _ = RefuseAsync(ready, "refused: comment-box needs the hosting stub (-HistqGitHubStub YES)");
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
                await windows.QaSettleAsync(SettleLimit);

                _step = "tab";
                RepoLayoutView layout = await RepoTabAsync(windows);
                await WaitAsync(() => (layout.QaGraph.Data is not null && !layout.QaShowsPlaceholder)
                    || layout.QaLoadFailed, LoadLimit, "the log did not load");
                if (layout.QaLoadFailed)
                    throw new StepFailed("the log failed to load");
                // Lets the launch's last frames go by, so the run is not timed against them.
                await Task.Delay(TimeSpan.FromSeconds(1));
                Step();

                switch (_case)
                {
                    case "reload":
                        await ReloadAsync(layout);
                        break;
                    case "new-file":
                        await NewFileAsync(layout);
                        break;
                    case "comment-box":
                        await CommentBoxAsync(layout);
                        break;
                    default:
                        await NonAsciiAsync(windows, layout);
                        break;
                }
            }
            catch (Exception error)
            {
                failure = error is StepFailed or TimeoutException or ArgumentException or InvalidOperationException
                    ? $"{_step}: {error.GetType().Name}: {DisplayText.Sanitize(error.Message, 300)}"
                    : $"{_step}: {error.GetType().Name}";
                lock (_gate)
                    _result.FailedStep = _step;
            }

            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

        /// <summary>The wide file wrapped and measured, scrolled into a row in the middle, then read again quietly.</summary>
        private async Task ReloadAsync(RepoLayoutView layout)
        {
            _step = "open";
            DiffView diff = await OpenAsync(layout, WideFile, null);
            diff.QaSetWraps(true);
            DiffTableCanvas lines = diff.Lines;
            await MeasuredAsync(lines);
            Step();

            _step = "scroll";
            lines.ScrollToFraction(0.5);
            // Part way into the top row: its offset inside the row must stay too.
            lines.ScrollByPixels(Math.Max(1, lines.LineHeight / 3));
            await QaTabProbes.FramesAsync(2);
            Place before = PlaceOf(lines);
            lock (_gate)
            {
                _result.Before = before;
                _result.Wraps = lines.Wraps;
                _result.Rows = lines.RowCount;
            }

            if (before.Offset <= 0)
                throw new StepFailed("the lines did not scroll");
            Step();

            _step = "reload";
            object? shown = diff.QaDetail;
            diff.Reload();
            await WaitAsync(() => !ReferenceEquals(diff.QaDetail, shown) && diff.QaShowsContent && !lines.IsMeasuring,
                LoadLimit, "the quiet reload did not show");
            lock (_gate)
                _result.Reloaded = !ReferenceEquals(diff.QaDetail, shown);
            string? text = await DrawnAsync(lines);
            Place after = PlaceOf(lines);
            lock (_gate)
            {
                _result.After = after;
                _result.FirstDrawnText = text;
                _result.Mode = lines.Mode.ToString();
            }

            Step();
        }

        /// <summary>The wide file scrolled to the middle, then the other long file opened.</summary>
        private async Task NewFileAsync(RepoLayoutView layout)
        {
            _step = "open";
            DiffView diff = await OpenAsync(layout, WideFile, null);
            DiffTableCanvas lines = diff.Lines;
            await MeasuredAsync(lines);
            lines.ScrollToFraction(0.5);
            await QaTabProbes.FramesAsync(2);
            Place before = PlaceOf(lines);
            lock (_gate)
                _result.Before = before;
            if (before.Offset <= 0)
                throw new StepFailed("the lines did not scroll");
            Step();

            _step = "other";
            object? shown = diff.QaDetail;
            DiffView other = await OpenAsync(layout, OtherFile, shown);
            await MeasuredAsync(other.Lines);
            string? text = await DrawnAsync(other.Lines);
            Place after = PlaceOf(other.Lines);
            lock (_gate)
            {
                _result.After = after;
                _result.FirstDrawnText = text;
                _result.Rows = other.Lines.RowCount;
                _result.Mode = other.Lines.Mode.ToString();
                _result.ViewportRows = (int)(other.Lines.ViewportHeight / Math.Max(1, other.Lines.LineHeight));
            }

            Step();
        }

        /// <summary>Pull request #1's first file in Files changed, held short and scrolled, then the comment box opened
        /// under its first line.</summary>
        private async Task CommentBoxAsync(RepoLayoutView layout)
        {
            _step = "pull";
            RepoTabSession session = layout.QaSession;
            HostingStore store = session.Hosting;
            var item = new HostedItem.PullRequest(StubPullRequest);
            await WaitAsync(() => store.Connection is HostingConnection.Connected, LoadLimit,
                "the tab did not connect to the stub");
            layout.QaSidebar.ShowTab(SidebarTab.Prs);
            await WaitAsync(() => store.Row(item) is not null, LoadLimit, "#1 did not show in the PRs tab");
            layout.QaSidebar.ClickHosted(item);
            await WaitAsync(() => Equals(session.OpenHosted, item) && layout.QaPullView is PrDetailView
                && session.PullDetail.State.State is LoadableState.Loaded or LoadableState.Failed, LoadLimit,
                "#1's page did not load");
            if (session.PullDetail.State.State != LoadableState.Loaded || layout.QaPullView is not PrDetailView view)
                throw new StepFailed("#1's page failed to load");
            Step();

            _step = "files";
            view.QaSelectTab(PrTab.Files);
            PrFilesTab files = view.QaFiles;
            await WaitAsync(() => files.QaLinesShown, LoadLimit, "the first file's diff did not show in Files changed");
            DiffTableCanvas lines = files.QaTable;
            await WaitAsync(() => lines.ViewportHeight > 0 && lines.QaContentHeight > 0, LoadLimit,
                "the lines were not laid out");
            // Just short enough to scroll BoxScroll: the most room for the box under its line.
            double held = Math.Floor(Math.Min(lines.ViewportHeight, lines.QaContentHeight - BoxScroll - 1));
            if (held < 3 * lines.LineHeight)
                throw new StepFailed("the stub's first file is too short to scroll");
            files.QaHoldLinesHeight(held);
            await WaitAsync(() => Math.Abs(lines.ViewportHeight - held) < 1, LoadLimit,
                "the lines did not take the held height");
            await QaTabProbes.FramesAsync(2);
            lines.ScrollByPixels(BoxScroll);
            await QaTabProbes.FramesAsync(2);
            Place before = PlaceOf(lines);
            lock (_gate)
            {
                _result.Before = before;
                _result.Rows = lines.RowCount;
            }

            if (before.Offset <= 0)
                throw new StepFailed("the lines did not scroll (the stub's first file fits the held height)");
            Step();

            _step = "box";
            bool opened = files.QaCommentOnFirstLine();
            int boxRow = files.QaComposerRow;
            // The box's card measures itself, then its room is set again: a few frames.
            await QaTabProbes.FramesAsync(10);
            boxRow = files.QaComposerRow;
            string? text = await DrawnAsync(lines);
            Place after = PlaceOf(lines);
            var tops = new List<RowTop>();
            for (int row = before.Row; row >= 0 && row <= boxRow; row++)
            {
                double? was = before.Tops.TryGetValue(row, out double top) ? Round(top) : null;
                tops.Add(new RowTop(row, was, Round(lines.TopOfRow(row))));
            }
            lock (_gate)
            {
                _result.BoxOpened = opened;
                _result.BoxRow = boxRow;
                _result.BoxBottom = Round(files.QaComposerBottom);
                _result.HeldHeight = held;
                _result.After = after;
                _result.RowTops = tops;
                _result.FirstDrawnText = text;
            }

            if (!opened || boxRow < 0)
                throw new StepFailed("the comment box did not open under the first line");
            Step();
        }

        /// <summary>Wrap Lines on, then the wide file opened and timed until its measuring is done.</summary>
        private async Task NonAsciiAsync(WindowManager windows, RepoLayoutView layout)
        {
            _step = "wrap";
            await windows.SetPreference(PrefKey.DiffWrapLines, true);
            if (layout.QaDiff is { } existing)
                existing.QaSetWraps(true);
            Step();

            _step = "open";
            using var monitor = new FrameMonitor();
            monitor.Start();
            DiffView diff = await OpenAsync(layout, WideFile, null);
            DiffTableCanvas lines = diff.Lines;
            double shownMs = monitor.Ms;
            int guessed = lines.QaGuessedTexts;
            // The wrapped layout's guesses measured off the UI thread (none measured: nothing went off it).
            await WaitAsync(() => lines.QaMeasuredTexts > 0 && !lines.IsMeasuring, LoadLimit,
                "no wrapped row was measured off the UI thread");
            guessed = Math.Max(guessed, lines.QaGuessedTexts);
            double measuredMs = monitor.Ms;
            await Task.Delay(AfterWatch);
            double maxGapMs = monitor.MaxGapMs;
            int frames = monitor.Frames;
            monitor.Dispose();
            string? text = await DrawnAsync(lines);
            lock (_gate)
            {
                _result.ShownMs = shownMs;
                _result.MeasuredMs = measuredMs;
                _result.MaxGapMs = maxGapMs;
                _result.Frames = frames;
                _result.Wraps = lines.Wraps;
                _result.Rows = lines.RowCount;
                _result.WrappedRows = lines.QaWrappedRows;
                _result.GuessedTexts = guessed;
                _result.MeasuredTexts = lines.QaMeasuredTexts;
                _result.FirstDrawnText = text;
                _result.After = PlaceOf(lines);
                _result.Mode = lines.Mode.ToString();
            }

            Step();
        }

        /// <summary>HEAD's <paramref name="path"/> opened as its file row's click opens it, once it shows other content
        /// than <paramref name="previous"/> (the diff shown before) with its lines laid out.</summary>
        private static async Task<DiffView> OpenAsync(RepoLayoutView layout, string path, object? previous)
        {
            await QaRepoProbes.OpenFileAsync(layout, "HEAD:" + path);
            DiffView? shown = null;
            await WaitAsync(() =>
            {
                shown = layout.QaDiff is { } diff && layout.QaDiffOpen && diff.Target?.File.Path == path
                    && diff.QaShowsContent && diff.QaHasLines && diff.QaDetail is { } detail
                    && !ReferenceEquals(detail, previous) && diff.Lines.ViewportHeight > 0
                        ? diff
                        : null;
                return shown is not null;
            }, LoadLimit, "the file's lines did not show");
            return shown!;
        }

        /// <summary>The lines' background measuring done (none started: at once).</summary>
        private static Task MeasuredAsync(DiffTableCanvas lines) =>
            WaitAsync(() => !lines.IsMeasuring, LoadLimit, "the wrapped rows were not measured");

        /// <summary>The next draw's first row's text (a fixture's line or a hunk header, sanitized, at most 80
        /// characters); null when that draw drew no row.</summary>
        private static async Task<string?> DrawnAsync(DiffTableCanvas lines)
        {
            int first = -1;
            bool drawn = false;
            void OnDrawn(object? sender, DiffDrawInfo info)
            {
                drawn = true;
                first = info.FirstRow;
            }

            lines.DrawCompleted += OnDrawn;
            try
            {
                lines.QaInvalidate();
                await WaitAsync(() => drawn, LoadLimit, "the lines were not drawn");
            }
            finally
            {
                lines.DrawCompleted -= OnDrawn;
            }

            return first >= 0 && lines.QaRowText(first) is { } text ? DisplayText.Sanitize(text, 80) : null;
        }

        /// <summary>The lines' top row, its top (epx from the viewport's top; negative when scrolled into it), the offset,
        /// and the tops of the rows on screen.</summary>
        private static Place PlaceOf(DiffTableCanvas lines)
        {
            int first = lines.FirstVisibleRow;
            var tops = new Dictionary<int, double>();
            for (int row = Math.Max(0, first); first >= 0 && row <= lines.LastVisibleRow; row++)
                tops[row] = lines.TopOfRow(row);
            return new Place(first, first >= 0 ? Round(lines.TopOfRow(first)) : 0, Round(lines.Offset), tops);
        }

        /// <summary>The front window's selected repo tab once its layout and session are mounted.</summary>
        private static async Task<RepoLayoutView> RepoTabAsync(WindowManager windows)
        {
            RepoLayoutView? found = null;
            await WaitAsync(() =>
            {
                if (windows.Windows.FirstOrDefault() is { } window
                    && window.QaContentHost.QaShownLayout(window.Tabs) is { IsLoaded: true, XamlRoot: not null } layout
                    && window.Tabs.SelectedTabId is { } id && window.SessionOf(id) is not null)
                {
                    found = layout;
                }

                return found is not null;
            }, LoadLimit, "no repo tab was shown (open one with -HistqOpen <repo>)");
            return found!;
        }

        private static async Task WaitAsync(Func<bool> done, TimeSpan limit, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed > limit)
                    throw new StepFailed(what);
                await Task.Delay(Poll);
            }
        }

        private static double Round(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

        private void Step()
        {
            lock (_gate)
                _result.Steps.Add(_step);
        }

        /// <summary>Writes the probe file, then exits with <paramref name="code"/>; only the first call (any thread). A
        /// failed write is only traced: the exit code still tells.</summary>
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

        /// <summary>
        /// The UI thread's frames from <see cref="Start"/> (QaPaletteRun's): each distinct CompositionTarget.Rendering
        /// counted, and the largest gap between two of them (from the start to the first one too): a UI-thread hold
        /// shows as a gap. Subscribed while it lives. UI thread.
        /// </summary>
        private sealed class FrameMonitor : IDisposable
        {
            private long _start;
            private long _last;
            private TimeSpan? _previous;
            private bool _subscribed;
            private double _maxGap;

            internal int Frames { get; private set; }

            internal double Ms => Math.Round(Stopwatch.GetElapsedTime(_start).TotalMilliseconds, 1);

            /// <summary>The largest frame gap so far, the time since the last frame included (a hold still going).</summary>
            internal double MaxGapMs => Math.Round(Math.Max(_maxGap, Stopwatch.GetElapsedTime(_last).TotalMilliseconds), 1);

            internal void Start()
            {
                _start = _last = Stopwatch.GetTimestamp();
                CompositionTarget.Rendering += OnRendering;
                _subscribed = true;
            }

            public void Dispose()
            {
                if (_subscribed)
                    CompositionTarget.Rendering -= OnRendering;
                _subscribed = false;
            }

            private void OnRendering(object? sender, object e)
            {
                if (e is not RenderingEventArgs args || args.RenderingTime == _previous)
                    return;
                _previous = args.RenderingTime;
                long now = Stopwatch.GetTimestamp();
                _maxGap = Math.Max(_maxGap, Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds);
                _last = now;
                Frames++;
            }
        }

        /// <summary>A failure of the run's own (its message is a fixed text, written to the probe).</summary>
        private sealed class StepFailed(string message) : Exception(message);

        /// <summary>Where the lines are: the top row (-1: none), its top from the viewport's top (epx), the offset; the
        /// rows on screen's tops (not written).</summary>
        internal sealed record Place(
            int Row, double Top, double Offset,
            [property: System.Text.Json.Serialization.JsonIgnore] Dictionary<int, double> Tops);

        /// <summary>A row's top (epx from the viewport's top) before and after the comment box opened.</summary>
        internal sealed record RowTop(int Row, double? Before, double After);

        /// <summary>Probes\diff-&lt;case&gt;.json.</summary>
        private sealed class DiffProbe
        {
            public string? Case { get; set; }
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public string? Mode { get; set; }
            public bool? Wraps { get; set; }
            public int? Rows { get; set; }
            public int? ViewportRows { get; set; }
            public Place? Before { get; set; }
            public Place? After { get; set; }
            public bool? Reloaded { get; set; }
            public bool? BoxOpened { get; set; }
            public int? BoxRow { get; set; }
            public List<RowTop>? RowTops { get; set; }
            public double? BoxBottom { get; set; }
            public double? HeldHeight { get; set; }
            public double? ShownMs { get; set; }
            public double? MeasuredMs { get; set; }
            public double? MaxGapMs { get; set; }
            public int? Frames { get; set; }
            public int? WrappedRows { get; set; }
            public int? GuessedTexts { get; set; }
            public int? MeasuredTexts { get; set; }
            public string? FirstDrawnText { get; set; }
            public List<string> Steps { get; set; } = [];
        }
    }
}
#endif
