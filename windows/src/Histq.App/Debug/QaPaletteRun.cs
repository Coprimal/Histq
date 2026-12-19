#if HISTQ_QA
// QA builds `-HistqPaletteProbe <case>` (M11 task 6.4, gate P1; after the Mac's DEBUG -HistqPaletteType probe, c6b60ad,
// HistqApp.swift paletteProbe): the command palette's opening and typing, the file search's load and typing, and (M11
// task 9.1, the Mac's filter-50k stall gate) HEAD's Files card filter typed into, timed on the UI thread, written to
// `<stateDir>\Probes\palette-<case>.json` and graded by `windows/scripts/qa-data.sh check-palette`.
using System.Diagnostics;
using System.Text.Json;
using Histq.App.Detail;
using Histq.App.Graph;
using Histq.App.Palette;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqPaletteProbe open|type|refs|file-search|file-filter</c> (M11 gate P1 and the phase 9 filter-50k gate; QA
    /// builds, with <c>-HistqStateDir</c>, alone):
    /// refused (exit 2) without <c>-HistqStateDir</c> or with another case. Once the front window's repo tab has its rows
    /// (<c>type</c>, <c>file-search</c> and <c>file-filter</c> need one, e.g. <c>-HistqOpen &lt;fx-many-refs&gt;</c> or
    /// <c>&lt;fx-many-files&gt;</c>; <c>open</c> takes a Welcome tab too) and a second has passed:
    /// <list type="bullet">
    /// <item><c>open</c>: the palette opened through its key's path (<see cref="Accelerators.Run(ShortcutCommand,
    /// MainWindow)"/>) and closed again, four times: each opening's call time, the frame its first row was realized in
    /// (<c>realizedFrame</c>: the CompositionTarget.Rendering events between the call and the row's container getting its
    /// content; 0 or 1 is the opening frame) and its ms, the rows shown, and the largest gap between two frames in the
    /// next 300 ms (<c>maxGapMs</c>: the UI thread's longest hold), then what its realized rows draw (read from their
    /// visual trees: <c>firstRowTitle</c>, the first row's title element's text, and <c>typeNameShown</c>, any row drawn
    /// as an item's type name).</item>
    /// <item><c>type</c>: one opening as above, the whole snapshot waited for (its rows and ms), then the fixed text
    /// <see cref="TypedText"/> typed one character at a time into the field (as typing sets its text): per key the
    /// call's ms, the ms until its rank is in, the rows, and the largest frame gap from the key until 200 ms after it
    /// or its rank, whichever is later; then what the rows draw, as for <c>open</c> (top-level <c>firstRowTitle</c>,
    /// <c>typeNameShown</c>).</item>
    /// <item><c>refs</c> (the per-ref rows, M13 task 8.2; needs a repo tab, e.g. <c>-HistqOpen &lt;fx-many-refs&gt;</c>):
    /// HEAD's commit selected, the palette's whole snapshot built (<see cref="PaletteCommands.Snapshot"/>: the menus
    /// recorded lazily) and its menu rows counted per source (the working tree's, the commit's, the open file's, the
    /// stashes', the checked-out and other branches', the remote branches', the tags', the Remotes), against the refs the
    /// repo has; the rows in the Mac's order, no "Checkout ..." duplicate, the Merge choices of every other branch listed;
    /// then the "Copy › Branch Name" row of the checked-out branch run and the clipboard read back.</item>
    /// <item><c>file-search</c>: Repository › File History…'s path (the file search in History mode): the placeholder
    /// placed in the opening's call (it shows only once something is typed: INFO), the opening's largest frame gap, the
    /// files' load time and count (INFO), then <see cref="FileQuery"/> typed as above and what its rows draw.</item>
    /// <item><c>file-filter</c>: HEAD's row selected (its click path) and its Files card's rows waited for (the files
    /// listed: <c>files</c>; on fx-many-files 50,000 in a tree), then <see cref="FileQuery"/> typed into the card's
    /// search field as above, each key's rank being the list's rows made again (off the UI thread past
    /// <see cref="FileListView.InlineLimit"/> files), and the first file row's name.</item>
    /// </list>
    /// Records ids, counts, booleans and timings, and the first drawn row's title (a fixture's row, sanitized, at most 80
    /// characters); no other path or typed text beyond the fixed strings. Exit 0 when every
    /// step ran, 1 otherwise, 3 on the watchdog.
    /// </summary>
    internal sealed class QaPaletteRun
    {
        private const string Flag = "-HistqPaletteProbe";

        /// <summary>The palette's typed text on fx-many-refs (its local branches are feature/bNNNN).</summary>
        internal const string TypedText = "checkout b0123";

        /// <summary>The file search's typed text on fx-many-files (pkgNN/modNN/fileNN.txt).</summary>
        internal const string FileQuery = "mod12 file07";

        private const int OpenRounds = 4;

        private static readonly string[] Cases = ["open", "type", "refs", "file-search", "file-filter"];
        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromSeconds(120);
        private static readonly TimeSpan RankLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(20);

        /// <summary>How long after an opening its frame gaps are watched.</summary>
        private static readonly TimeSpan OpenWatch = TimeSpan.FromMilliseconds(300);

        /// <summary>How long after a key its frame gaps are watched at least (the Mac's 200 ms).</summary>
        private static readonly TimeSpan KeyWatch = TimeSpan.FromMilliseconds(200);

        private readonly PaletteProbe _result = new();
        private readonly Lock _gate = new();
        private readonly string _case;
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;

        private QaPaletteRun(string probeCase) => _case = probeCase;

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqPaletteProbe</c>.</summary>
        public static QaPaletteRun? Read(IReadOnlyList<string> arguments) =>
            new LaunchFlags(arguments).String(Flag) is { } probeCase ? new QaPaletteRun(probeCase) : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            string name = Cases.Contains(_case, StringComparer.Ordinal) ? _case : "refused";
            _file = Path.Combine(paths.Root, "Probes", $"palette-{name}.json");
            _result.Case = name;
            if (!paths.IsStateDirMode)
            {
                _ = RefuseAsync(ready, $"refused: {StatePaths.StateDirFlag} <dir> is required: the palette probe runs "
                    + "only in state-dir runs");
                return;
            }

            if (name == "refused")
            {
                _ = RefuseAsync(ready, $"refused: {Flag} takes {string.Join(", ", Cases)}");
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
                MainWindow window = windows.Windows.FirstOrDefault() ?? throw new StepFailed("no window");
                bool needsRepo = _case != "open";
                await WaitAsync(() => window.SelectedSession is not { } session
                    ? !needsRepo
                    : session.HasRows && session.ShownRefs is not null && window.SelectedMenuHost is not null, LoadLimit,
                    "no repo tab's rows loaded (open one with -HistqOpen <repo>)");
                lock (_gate)
                {
                    _result.RepoTab = window.SelectedSession is not null;
                    _result.Branches = window.SelectedSession?.ShownRefs is { } refs
                        ? refs.LocalBranches.Count + refs.RemoteBranches.Count
                        : null;
                }

                // Lets the launch's last frames go by, so the opening is not timed against them (as the Mac's probe).
                await Task.Delay(TimeSpan.FromSeconds(1));
                Step();

                switch (_case)
                {
                    case "open":
                        await OpenRoundsAsync(window);
                        break;
                    case "type":
                        await TypeAsync(window);
                        break;
                    case "file-filter":
                        await FileFilterAsync(window);
                        break;
                    case "refs":
                        await RefsAsync(window);
                        break;
                    default:
                        await FileSearchAsync(window);
                        break;
                }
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

        private async Task OpenRoundsAsync(MainWindow window)
        {
            var rounds = new List<OpenProbe>();
            for (int round = 1; round <= OpenRounds; round++)
            {
                _step = $"open {round}";
                (OpenProbe probe, CommandPalette palette) = await OpenAsync(window, round);
                rounds.Add(probe);
                Accelerators.Run(ShortcutCommand.CommandPalette, window);
                if (!palette.QaClosed)
                    throw new StepFailed("the palette's key did not close it");
                await Task.Delay(500);
                Step();
            }

            lock (_gate)
                _result.Opens = rounds;
        }

        /// <summary>One opening through the palette key's path, timed: the call, its first row's frame, its frame
        /// gaps.</summary>
        private async Task<(OpenProbe Probe, CommandPalette Palette)> OpenAsync(MainWindow window, int round)
        {
            using var monitor = new FrameMonitor();
            CommandPalette? opened = null;
            int? realizedFrame = null;
            double? realizedMs = null;
            void OnRealized()
            {
                if (realizedFrame is null)
                {
                    realizedFrame = monitor.Frames;
                    realizedMs = monitor.Ms;
                }
            }

            CommandPalette.QaOpened = palette =>
            {
                opened = palette;
                palette.QaList.QaRowRealized += OnRealized;
            };
            try
            {
                monitor.Start();
                Accelerators.Run(ShortcutCommand.CommandPalette, window);
                double callMs = monitor.Ms;
                CommandPalette palette = opened ?? throw new StepFailed("the palette did not open");
                await monitor.WatchAsync(OpenWatch);
                palette.QaList.QaRowRealized -= OnRealized;
                // Read the frame figures before the probe's own walk of the rows, so its cost is never counted.
                double maxGapMs = monitor.MaxGapMs;
                int frames = monitor.Frames;
                monitor.Dispose();
                (string title, bool typeName) = palette.QaList.QaShown();
                return (new OpenProbe(round, callMs, realizedFrame, realizedMs, palette.QaModel.Ranked.Count,
                    maxGapMs, frames, Title(title), typeName), palette);
            }
            finally
            {
                CommandPalette.QaOpened = null;
            }
        }

        private async Task TypeAsync(MainWindow window)
        {
            _step = "open";
            (OpenProbe open, CommandPalette palette) = await OpenAsync(window, 1);
            lock (_gate)
                _result.Opens = [open];
            Step();

            _step = "snapshot";
            long start = Stopwatch.GetTimestamp();
            await WaitAsync(() => palette.QaModel.Count is not null, LoadLimit, "the palette's snapshot was not built");
            lock (_gate)
            {
                _result.SnapshotRows = palette.QaModel.Count;
                _result.SnapshotMs = Ms(start);
            }

            Step();

            _step = "keys";
            List<KeyProbe> keys = await TypeKeysAsync(TypedText, palette.QaType,
                () => palette.QaModel.IsRankFresh, () => palette.QaModel.Ranked.Count);
            lock (_gate)
            {
                _result.Keys = keys;
                _result.MaxKeyGapMs = keys.Max(key => key.MaxGapMs);
                (string title, bool typeName) = palette.QaList.QaShown();
                _result.FirstRowTitle = Title(title);
                _result.TypeNameShown = typeName;
            }

            Step();
            _step = "close";
            palette.Close(restoreFocus: true);
            Step();
        }

        private async Task FileSearchAsync(MainWindow window)
        {
            _step = "open";
            using (var monitor = new FrameMonitor())
            {
                FileSearchModal? opened = null;
                FileSearchModal.QaOpened = modal => opened = modal;
                try
                {
                    monitor.Start();
                    // Repository › File History… and Ctrl+Shift+H take this path.
                    Accelerators.Run(ShortcutCommand.FileHistory, window);
                    double callMs = monitor.Ms;
                    FileSearchModal modal = opened ?? throw new StepFailed("the file search did not open");
                    bool placeholder = modal.QaPlaceholderPlaced && modal.QaFiles is null;
                    await monitor.WatchAsync(OpenWatch);
                    lock (_gate)
                    {
                        _result.PlaceholderPlacedInCall = placeholder;
                        _result.Opens =
                            [new OpenProbe(1, callMs, null, null, 0, monitor.MaxGapMs, monitor.Frames, null, null)];
                    }
                }
                finally
                {
                    FileSearchModal.QaOpened = null;
                }
            }

            FileSearchModal search = FileSearchModal.Of(window) ?? throw new StepFailed("the file search closed");
            Step();

            _step = "load";
            await WaitAsync(() => search.QaFiles is not null || search.QaLoadError is not null, LoadLimit,
                "the files were not read");
            if (search.QaLoadError is not null)
                throw new StepFailed("the files could not be read");
            lock (_gate)
            {
                _result.FileLoadMs = search.LoadMs is { } ms ? Math.Round(ms, 1) : null;
                _result.Files = search.FileCount;
            }

            Step();

            _step = "keys";
            PaletteModel files = search.QaFiles!;
            List<KeyProbe> keys = await TypeKeysAsync(FileQuery, search.QaType, () => files.IsRankFresh,
                () => files.Ranked.Count);
            lock (_gate)
            {
                _result.Keys = keys;
                _result.MaxKeyGapMs = keys.Max(key => key.MaxGapMs);
                (string title, bool typeName) = search.QaList.QaShown();
                _result.FirstRowTitle = Title(title);
                _result.TypeNameShown = typeName;
            }

            Step();
            _step = "close";
            search.Close(restoreFocus: true);
            Step();
        }

        /// <summary>The palette's whole snapshot with HEAD's commit selected: its per-ref rows counted and checked, then
        /// the checked-out branch's Copy › Branch Name row run (the refs case).</summary>
        private async Task RefsAsync(MainWindow window)
        {
            _step = "select";
            if (window.SelectedMenuHost is not RepoLayoutView layout || window.SelectedSession?.ShownRefs is not { } refs)
                throw new StepFailed("the selected tab has no repo layout");
            GraphData data = layout.QaGraph.Data ?? throw new StepFailed("the graph has no data");
            string head = data.Refs?.Head?.Commit ?? throw new StepFailed("HEAD has no commit");
            if (!layout.QaGraph.Select(new GraphItem(GraphItemKind.Commit, head)))
                throw new StepFailed("HEAD has no row in the graph");
            string current = (refs.Head as Head.Branch)?.Name ?? throw new StepFailed("HEAD is not on a branch");
            Step();

            _step = "snapshot";
            long start = Stopwatch.GetTimestamp();
            (_, Task<PaletteSnapshot> full) = PaletteCommands.Snapshot(window);
            IReadOnlyList<PaletteItem> items = (await full).Items;
            double snapshotMs = Ms(start);
            Step();

            _step = "rows";
            int others = refs.LocalBranches.Count - 1;
            // Each other local branch has two Merge submenus (X into current, current into X), each remote branch one;
            // three choices each.
            // Only the first PaletteCommands.MaxRefMenus refs have menu rows (the checked-out branch counts as one).
            int localMenus = Math.Min(others, PaletteCommands.MaxRefMenus - 1);
            int remoteMenus = Math.Min(refs.RemoteBranches.Count, PaletteCommands.MaxRefMenus - 1 - localMenus);
            int mergeFloor = 3 * (2 * localMenus + remoteMenus);
            string[] kinds = ["Working tree", "Commit ", "File ", "Stash ", "Branch ", "Remote branch ", "Tag ", "Remotes"];
            var counts = new int[kinds.Length];
            int last = -1;
            bool ordered = true;
            int merges = 0;
            int duplicates = 0;
            PaletteItem? copy = null;
            foreach (PaletteItem item in items.Where(item => item.Section == PaletteSection.Operations))
            {
                int kind = Array.FindIndex(kinds, text => item.Detail.StartsWith(text, StringComparison.Ordinal));
                if (kind < 0)
                    throw new StepFailed("an Operations row has an unknown source");
                counts[kind]++;
                ordered &= kind >= last;
                last = kind;
                if (item.Title.StartsWith("Merge ", StringComparison.Ordinal) && item.Title.EndsWith(')'))
                    merges++;
                if (item.Title.StartsWith("Checkout ", StringComparison.Ordinal)
                    && !item.Title.EndsWith("(Detached)…", StringComparison.Ordinal))
                    duplicates++;
                if (item.Title == "Copy › Branch Name" && item.Detail == $"Branch {current}")
                    copy = item;
            }

            Step();

            _step = "run";
            PaletteItem row = copy ?? throw new StepFailed("no Copy › Branch Name row for the checked-out branch");
            bool ran = false;
            if (row.IsEnabled)
            {
                row.Run();
                ran = true;
            }

            bool? copied = await ClipboardIsAsync(current);
            lock (_gate)
            {
                _result.Refs = new RefsProbe(
                    refs.LocalBranches.Count, refs.RemoteBranches.Count, refs.Tags.Count, data.Snapshot.Stashes.Count,
                    layout.QaSession.Remotes.Count, items.Count, counts[0], counts[1], counts[2], counts[3],
                    counts[4], counts[5], counts[6], counts[7], merges, mergeFloor, duplicates, ordered, ran, copied,
                    snapshotMs);
            }

            Step();
        }

        /// <summary>Whether the clipboard's text is <paramref name="expected"/>; null when it cannot be read (another
        /// app holds it, no focus).</summary>
        private static async Task<bool?> ClipboardIsAsync(string expected)
        {
            try
            {
                var content = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
                if (!content.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
                    return false;
                return string.Equals(await content.GetTextAsync(), expected, StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>HEAD's Files card: its rows, then <see cref="FileQuery"/> typed into its filter (the file-filter
        /// case).</summary>
        private async Task FileFilterAsync(MainWindow window)
        {
            _step = "files";
            if (window.SelectedMenuHost is not RepoLayoutView layout)
                throw new StepFailed("the selected tab has no repo layout");
            GraphData data = layout.QaGraph.Data ?? throw new StepFailed("the graph has no data");
            string head = data.Refs?.Head?.Commit ?? throw new StepFailed("HEAD has no commit");
            if (!layout.QaGraph.Select(new GraphItem(GraphItemKind.Commit, head)))
                throw new StepFailed("HEAD has no row in the graph");
            CommitDetailPanel detail = layout.QaDetail;
            FilesCard card = detail.QaFilesCard;
            FileListView list = card.QaList;
            await WaitAsync(() => detail.QaFilesExpected && detail.QaShowsFiles && !list.IsBuilding && list.RowCount > 0,
                LoadLimit, "HEAD's files did not show");
            lock (_gate)
                _result.Files = list.QaFileCount;
            // The rows' first frames go by before the typing is timed.
            await Task.Delay(TimeSpan.FromSeconds(1));
            Step();

            _step = "keys";
            List<KeyProbe> keys = await TypeKeysAsync(FileQuery, card.QaFilter, () => !list.IsBuilding,
                () => list.QaFileRows().Count());
            lock (_gate)
            {
                _result.Keys = keys;
                _result.MaxKeyGapMs = keys.Max(key => key.MaxGapMs);
                _result.FirstRowTitle = list.QaFileRows().FirstOrDefault() is { } first ? Title(first.Name) : null;
                _result.TypeNameShown = false;
            }

            Step();
        }

        /// <summary><paramref name="text"/> typed one character at a time through <paramref name="type"/>, each key
        /// timed until its rank is in (<paramref name="fresh"/>) and at least <see cref="KeyWatch"/> after it.</summary>
        private static async Task<List<KeyProbe>> TypeKeysAsync(
            string text, Action<string> type, Func<bool> fresh, Func<int> rows)
        {
            var keys = new List<KeyProbe>();
            for (int count = 1; count <= text.Length; count++)
            {
                using var monitor = new FrameMonitor();
                monitor.Start();
                type(text[..count]);
                double callMs = monitor.Ms;
                double? rankMs = null;
                while (monitor.Elapsed < RankLimit)
                {
                    if (fresh())
                    {
                        rankMs = monitor.Ms;
                        break;
                    }

                    await Task.Delay(Poll);
                }

                TimeSpan rest = KeyWatch - monitor.Elapsed;
                if (rest > TimeSpan.Zero)
                    await monitor.WatchAsync(rest);
                keys.Add(new KeyProbe(count, callMs, rankMs, fresh(), rows(), monitor.MaxGapMs, monitor.Frames));
            }

            return keys;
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

        /// <summary>A drawn row's title as recorded: sanitized, at most 80 characters.</summary>
        private static string Title(string title) => DisplayText.Sanitize(title, 80);

        private static double Ms(long from) => Math.Round(Stopwatch.GetElapsedTime(from).TotalMilliseconds, 1);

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
        /// The UI thread's frames from <see cref="Start"/>: each distinct CompositionTarget.Rendering counted, and the
        /// largest gap between two of them (from the start to the first one too): a UI-thread hold shows as a gap.
        /// Subscribed while it lives. UI thread.
        /// </summary>
        private sealed class FrameMonitor : IDisposable
        {
            private long _start;
            private long _last;
            private TimeSpan? _previous;
            private bool _subscribed;

            internal int Frames { get; private set; }

            internal TimeSpan Elapsed => Stopwatch.GetElapsedTime(_start);

            internal double Ms => Math.Round(Elapsed.TotalMilliseconds, 1);

            /// <summary>The largest frame gap so far, the time since the last frame included (a hold still going).</summary>
            internal double MaxGapMs => Math.Round(Math.Max(_maxGap, Stopwatch.GetElapsedTime(_last).TotalMilliseconds), 1);

            private double _maxGap;

            internal void Start()
            {
                _start = _last = Stopwatch.GetTimestamp();
                CompositionTarget.Rendering += OnRendering;
                _subscribed = true;
            }

            /// <summary>Lets the frames come for <paramref name="time"/> (the awaits resume on the UI thread).</summary>
            internal Task WatchAsync(TimeSpan time) => Task.Delay(time);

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

        /// <summary>One opening: the call's ms, the frame and ms its first row was realized at (null: not within the
        /// watch, or none for the file search), the rows shown, the largest frame gap, the frames seen, and the first
        /// drawn row's title and whether a row drew a type name (null for the file search, which lists once typed).</summary>
        internal sealed record OpenProbe(
            int Round, double CallMs, int? RealizedFrame, double? RealizedMs, int Rows, double MaxGapMs, int Frames,
            string? FirstRowTitle, bool? TypeNameShown);

        /// <summary>One key: the characters typed so far, the call's ms, the ms until its rank was in (null: not within
        /// the limit), whether it was in when timed, the rows, the largest frame gap and the frames seen.</summary>
        internal sealed record KeyProbe(
            int Typed, double CallMs, double? RankMs, bool Fresh, int Rows, double MaxGapMs, int Frames);

        /// <summary>The refs case's figures: the repo's refs, the snapshot's rows and the menu rows per source (all
        /// Operations rows), the Merge rows against their floor, the "Checkout ..." duplicates, whether the sources
        /// follow the Mac's order, and the Copy › Branch Name row run (<c>Copied</c> null: the clipboard was not
        /// readable).</summary>
        internal sealed record RefsProbe(
            int LocalBranches, int RemoteBranches, int Tags, int Stashes, int Remotes, int SnapshotRows, int WipRows,
            int CommitRows, int FileRows, int StashRows, int BranchRows, int RemoteBranchRows, int TagRows,
            int RemotesRows, int MergeRows, int MergeRowsFloor, int CheckoutDuplicates, bool OrderOk, bool CopyRan,
            bool? Copied, double SnapshotMs);

        /// <summary>Probes\palette-&lt;case&gt;.json.</summary>
        private sealed class PaletteProbe
        {
            public string? Case { get; set; }
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public bool? RepoTab { get; set; }
            public int? Branches { get; set; }
            public List<OpenProbe>? Opens { get; set; }
            public int? SnapshotRows { get; set; }
            public double? SnapshotMs { get; set; }
            public bool? PlaceholderPlacedInCall { get; set; }
            public double? FileLoadMs { get; set; }
            public int? Files { get; set; }
            public RefsProbe? Refs { get; set; }
            public List<KeyProbe>? Keys { get; set; }
            public double? MaxKeyGapMs { get; set; }
            public string? FirstRowTitle { get; set; }
            public bool? TypeNameShown { get; set; }
            public List<string> Steps { get; set; } = [];
        }
    }
}
#endif
