#if HISTQ_QA
// QA builds `-HistqSettingsProbe reveal-all` (M11 task 5.4): every Settings search row with a reveal id searched, its
// result clicked and its row checked on its page, written to `<stateDir>\Probes\settings-reveal.json` and graded by
// `windows/scripts/qa-data.sh check-settings`.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Histq.App.Graph;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqSettingsProbe reveal-all</c> (M11 task 5.4; QA builds, alone): refused (exit 2) without
    /// <c>-HistqStateDir</c> or with another mode. Opens Settings, then for every row of
    /// <see cref="SettingsSearch.All"/> with a reveal id: its title (else its group) typed in the search field
    /// (<see cref="SettingsWindow.QaSearch"/>), its result clicked through the click's path
    /// (<see cref="SettingsWindow.QaOpenHit"/>), then on its page: whether the pane switched in the click's call, the ms
    /// from the click to its page shown with its rows (<c>paneMs</c>, the first frame) and to the reveal's end
    /// (<c>revealMs</c>), the level the reveal landed at, and the row's place once the scroll settled: tagged by its
    /// pane (else <c>missing</c>), shown now (else <c>hidden</c>: a row the state hides, such as another AI provider's,
    /// whose reveal answered at the group or page level) and inside the page's viewport (<c>inView</c>).
    /// <c>notRevealed</c> counts the listed rows that are not hidden and whose page or reveal did not answer within the
    /// wait, or whose reveal did not land on the row. M13 task 8.4 adds <c>parity</c>, the new Appearance rows driven
    /// through their controls on the open page: a sidebar section hidden (<c>hideTab</c>, <c>hideCard</c>, both stored)
    /// and moved (<c>reorderCards</c>, stored), an author emoji set (<c>emojiDrawn</c>, listed, stored) and removed from
    /// its row, a default image picked (<c>defaultImageStored</c>, <c>defaultImageOnTab</c>) and cleared. <c>noRowId</c> counts the rows without a reveal id (they reveal
    /// their group or page). Records ids, booleans and timings only. Exit 0 when every step ran, 1 otherwise, 3 on the
    /// watchdog.
    /// </summary>
    internal sealed class QaSettingsRun
    {
        private const string Flag = "-HistqSettingsProbe";
        private const string RevealAll = "reveal-all";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

        /// <summary>How long a revealed row may take to scroll into view (the scroll animates).</summary>
        private static readonly TimeSpan ScrollLimit = TimeSpan.FromSeconds(2);

        private readonly SettingsProbe _result = new();
        private readonly Lock _gate = new();
        private readonly string _mode;
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;

        private QaSettingsRun(string mode) => _mode = mode;

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqSettingsProbe</c>.</summary>
        public static QaSettingsRun? Read(IReadOnlyList<string> arguments) =>
            new LaunchFlags(arguments).String(Flag) is { } mode ? new QaSettingsRun(mode) : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "settings-reveal.json");
            if (!paths.IsStateDirMode)
            {
                _ = RefuseAsync(ready, $"refused: {StatePaths.StateDirFlag} <dir> is required: the settings probe runs "
                    + "only in state-dir runs");
                return;
            }

            if (!string.Equals(_mode, RevealAll, StringComparison.Ordinal))
            {
                _ = RefuseAsync(ready, $"refused: {Flag} takes {RevealAll}");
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

                _step = "open";
                windows.OpenSettings("general");
                SettingsWindow settings = windows.QaSettings ?? throw new StepFailed("Settings did not open");
                Step();

                _step = "rows";
                var rows = new List<RowProbe>();
                foreach (SettingsSearchItem item in SettingsSearch.All)
                {
                    if (item.RowId is not null)
                        rows.Add(await RevealAsync(settings, item));
                }

                lock (_gate)
                {
                    _result.Rows = rows;
                    _result.Total = rows.Count;
                    _result.NoRowId = SettingsSearch.All.Count(item => item.RowId is null);
                    _result.Missing = rows.Count(row => !row.Tagged);
                    _result.Hidden = rows.Count(IsHidden);
                    _result.NotRevealed = rows.Count(row => row.Listed && !IsHidden(row)
                        && (row.PaneMs is null || row.RevealMs is null || row.Level != "row"));
                    _result.NotInView = rows.Count(row => row.Shown && !row.InView);
                    _result.NotListed = rows.Count(row => !row.Listed);
                    _result.NotSwitched = rows.Count(row => row.Listed && !row.SwitchedInCall);
                    _result.MaxPaneMs = rows.Max(row => row.PaneMs);
                    _result.MaxRevealMs = rows.Max(row => row.RevealMs);
                }

                Step();

                _step = "parity";
                ParityProbe parity = await ParityAsync(windows, settings);
                lock (_gate)
                    _result.Parity = parity;
                Step();

                _step = "close";
                settings.Close();
                Step();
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

        /// <summary>One row: searched, its result clicked, then timed and placed on its page.</summary>
        private static async Task<RowProbe> RevealAsync(SettingsWindow settings, SettingsSearchItem item)
        {
            string rowId = item.RowId!;
            settings.QaSearch(item.Title ?? item.Group ?? item.Pane);
            bool listed = settings.QaHits.Contains(item);
            var revealed = new TaskCompletionSource<SettingsWindow.QaRevealResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRevealed(SettingsWindow.QaRevealResult result)
            {
                if (string.Equals(result.PaneId, item.Pane, StringComparison.Ordinal)
                    && string.Equals(result.RowId, rowId, StringComparison.Ordinal))
                    revealed.TrySetResult(result);
            }

            SettingsWindow.QaRevealed += OnRevealed;
            try
            {
                long clickAt = Stopwatch.GetTimestamp();
                if (!listed || !settings.QaOpenHit(item))
                    return new RowProbe(item.Pane, rowId, false, false, null, null, null, false, false, false);
                bool switched = settings.QaShowsPane(item.Pane);

                double? paneMs = null;
                while (paneMs is null && Stopwatch.GetElapsedTime(clickAt) < WaitLimit)
                {
                    if (settings.QaPageShown(item.Pane))
                        paneMs = Ms(clickAt);
                    else
                        await QaTabProbes.FramesAsync(1);
                }

                SettingsWindow.QaRevealResult? result = null;
                double? revealMs = null;
                try
                {
                    result = await revealed.Task.WaitAsync(WaitLimit);
                    revealMs = Ms(clickAt);
                }
                catch (TimeoutException)
                {
                }

                // The scroll may animate: the row's place once it is in view, or as it is after ScrollLimit.
                long settleAt = Stopwatch.GetTimestamp();
                SettingsWindow.QaRowPlace place = settings.QaRow(item.Pane, rowId);
                while (place is { Shown: true, InView: false } && Stopwatch.GetElapsedTime(settleAt) < ScrollLimit)
                {
                    await QaTabProbes.FramesAsync(1);
                    place = settings.QaRow(item.Pane, rowId);
                }

                return new RowProbe(item.Pane, rowId, true, switched, paneMs, revealMs, result?.Level, place.Tagged,
                    place.Shown, place.InView);
            }
            finally
            {
                SettingsWindow.QaRevealed -= OnRevealed;
            }
        }

        /// <summary>A row the state hides: its page shown and its reveal answered, at the group or page level.</summary>
        private static bool IsHidden(RowProbe row) =>
            row is { Tagged: true, Shown: false, PaneMs: not null, RevealMs: not null, Level: "group" or "pane" };

        /// <summary>The Appearance rows added in M13 task 8.3, each driven as a click does and checked where it lands: the
        /// manager's sections, the preference (written on a worker, so polled), an open sidebar's layout (a sidebar made
        /// here takes the manager's sections as a live one does), the graph's emoji and a tab icon's default image.
        /// Everything is put back.</summary>
        private static async Task<ParityProbe> ParityAsync(WindowManager windows, SettingsWindow settings)
        {
            windows.OpenSettings("appearance");
            long shownAt = Stopwatch.GetTimestamp();
            while (!settings.QaPageShown("appearance") && Stopwatch.GetElapsedTime(shownAt) < WaitLimit)
                await QaTabProbes.FramesAsync(1);
            if (settings.QaContent("appearance") is not AppearancePane pane || !settings.QaPageShown("appearance"))
                throw new StepFailed("the Appearance page did not show");
            await QaTabProbes.FramesAsync(2);

            var parity = new ParityProbe();
            var sidebar = new SidebarView(windows.SidebarSections);

            // Hide Tags (its tab) and Remote (a card): the manager's sections, the preference, the sidebar's layout.
            Toggle(pane, "Tags");
            Toggle(pane, "Remote");
            sidebar.ApplySections(windows.SidebarSections);
            (IReadOnlyList<SidebarTab> tabs, IReadOnlyList<string> cards) = sidebar.QaLayout;
            parity.HideTab = !windows.SidebarSections.Tabs.Contains(SidebarTab.Tags) && !tabs.Contains(SidebarTab.Tags);
            parity.HideCard = !cards.Contains("Remote") && cards.Contains("Local");
            parity.HiddenStored = await PrefIsAsync<string>(windows, PrefKey.HiddenSidebarSections,
                value => value == "remote,tags");

            // Remote shown again, Worktrees moved up: before Remote in the order preference and in the stacked cards.
            Toggle(pane, "Remote");
            Invoke(pane, "Move Worktrees up");
            sidebar.ApplySections(windows.SidebarSections);
            parity.ReorderCards = sidebar.QaLayout.BranchCards.SequenceEqual(["Local", "Worktrees", "Remote", "Stashes"]);
            parity.OrderStored = await PrefIsAsync<string>(windows, PrefKey.SidebarSectionOrder,
                value => value.StartsWith("local,worktrees,remote,", StringComparison.Ordinal));
            await QaTabProbes.FramesAsync(2);

            Invoke(pane, "Move Worktrees down");
            Toggle(pane, "Tags");
            parity.Restored = windows.SidebarSections.Hidden.Count == 0
                && await PrefIsAsync<string>(windows, PrefKey.HiddenSidebarSections, value => value.Length == 0)
                && await PrefIsAsync<string>(windows, PrefKey.SidebarSectionOrder,
                    value => value.StartsWith("local,remote,worktrees,", StringComparison.Ordinal));
            await QaTabProbes.FramesAsync(2);

            // An author emoji: kept by the manager as Set Author Emoji… keeps it, listed, drawn, stored, then removed
            // from its row.
            const string author = "qa-author@example.com";
            windows.SetAuthorEmoji(author, "🙂");
            await QaTabProbes.FramesAsync(2);
            parity.EmojiDrawn = AvatarRenderer.EmojiOf(windows.GraphLook.AuthorEmojis, author, string.Empty) == "🙂";
            parity.EmojiListed = pane.QaAuthorRows == 1
                && pane.QaFind<Button>($"Edit the emoji of {author}") is not null;
            parity.EmojiStored = await PrefIsAsync<Dictionary<string, string>>(windows, PrefKey.AuthorEmojis,
                value => value.TryGetValue(author, out string? emoji) && emoji == "🙂");
            Invoke(pane, $"Remove the emoji of {author}");
            parity.EmojiRemoved = pane.QaAuthorRows == 0
                && !windows.GraphLook.AuthorEmojis.ContainsKey(author)
                && await PrefIsAsync<Dictionary<string, string>>(windows, PrefKey.AuthorEmojis,
                    value => !value.ContainsKey(author));

            // A default image: picked in the library, stored, and what a book tab shows; then cleared.
            string image = CustomIcon.Ref(new string('a', 64) + ".png");
            pane.QaPickDefaultImage(image);
            parity.DefaultImageStored = await PrefIsAsync<string>(windows, PrefKey.DefaultTabEmoji,
                value => value == image);
            var icon = new TabIcon();
            icon.Update(new TabIconState(null, TabGlyph.Book, null, false, null, null,
                await Task.Run(() => windows.Preferences.Get<string>(PrefKey.DefaultTabEmoji)), -1));
            parity.DefaultImageOnTab = icon.ShownName == "Custom icon";
            pane.QaPickDefaultImage(null);
            parity.DefaultImageCleared = await PrefIsAsync<string>(windows, PrefKey.DefaultTabEmoji,
                value => value.Length == 0);
            return parity;
        }

        /// <summary>A section's switch flipped on the page (its Toggled handler writes).</summary>
        private static void Toggle(AppearancePane pane, string name)
        {
            ToggleSwitch toggle = pane.QaFind<ToggleSwitch>(name) ?? throw new StepFailed($"no switch {name}");
            toggle.IsOn = !toggle.IsOn;
        }

        /// <summary>A named button clicked through UI Automation's Invoke.</summary>
        private static void Invoke(AppearancePane pane, string name)
        {
            Button button = pane.QaFind<Button>(name) ?? throw new StepFailed($"no button {name}");
            ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
        }

        /// <summary>Whether preference <paramref name="key"/> becomes a value <paramref name="expected"/> accepts within
        /// the wait (it is written on a worker, and read off the UI thread).</summary>
        private static async Task<bool> PrefIsAsync<T>(WindowManager windows, PrefKey key, Func<T, bool> expected)
        {
            long at = Stopwatch.GetTimestamp();
            while (true)
            {
                if (expected(await Task.Run(() => windows.Preferences.Get<T>(key))))
                    return true;
                if (Stopwatch.GetElapsedTime(at) >= WaitLimit)
                    return false;
                await QaTabProbes.FramesAsync(1);
            }
        }

        private static double Ms(long from) => Math.Round(Stopwatch.GetElapsedTime(from).TotalMilliseconds, 1);

        private void Step()
        {
            lock (_gate)
                _result.Steps.Add(_step);
        }

        /// <summary>Writes settings-reveal.json, then exits with <paramref name="code"/>; only the first call (any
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

        /// <summary>One row's reveal: listed among the results, the pane switched in the click's call, the ms to its
        /// page shown and to the reveal's end (null: not within the wait), the reveal's level, and the row's
        /// place.</summary>
        internal sealed record RowProbe(
            string Pane, string RowId, bool Listed, bool SwitchedInCall,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? PaneMs,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? RevealMs,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Level,
            bool Tagged, bool Shown, bool InView);

        /// <summary>The M13 task 8.4 figures (see <see cref="ParityAsync"/>), every one a pass when true.</summary>
        internal sealed class ParityProbe
        {
            public bool HideTab { get; set; }
            public bool HideCard { get; set; }
            public bool HiddenStored { get; set; }
            public bool ReorderCards { get; set; }
            public bool OrderStored { get; set; }
            public bool Restored { get; set; }
            public bool EmojiDrawn { get; set; }
            public bool EmojiListed { get; set; }
            public bool EmojiStored { get; set; }
            public bool EmojiRemoved { get; set; }
            public bool DefaultImageStored { get; set; }
            public bool DefaultImageOnTab { get; set; }
            public bool DefaultImageCleared { get; set; }
        }

        /// <summary>Probes\settings-reveal.json.</summary>
        private sealed class SettingsProbe
        {
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public int? Total { get; set; }
            public int? NoRowId { get; set; }
            public int? Missing { get; set; }
            public int? Hidden { get; set; }
            public int? NotRevealed { get; set; }
            public int? NotInView { get; set; }
            public int? NotListed { get; set; }
            public int? NotSwitched { get; set; }
            public double? MaxPaneMs { get; set; }
            public double? MaxRevealMs { get; set; }
            public List<RowProbe>? Rows { get; set; }
            public ParityProbe? Parity { get; set; }
            public List<string> Steps { get; set; } = [];
        }
    }
}
#endif
