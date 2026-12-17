#if HISTQ_QA
// QA builds `-HistqShortcutProbe YES` (M11 task 3.4, gate K1): every default key resolved through the dispatcher's QA
// seam, written to `<stateDir>\Probes\shortcuts.json` and graded by `windows/scripts/qa-data.sh check-shortcuts`.
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Xaml;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqShortcutProbe YES</c> (M11 task 3.4, gate K1; QA builds, alone): refused (exit 2) without
    /// <c>-HistqStateDir</c>. Waits for the stored keys (<see cref="ShortcutStore.Loaded"/>; a state with overrides
    /// fails: the run needs the defaults), then, record-only through <see cref="Accelerators.QaResolve"/> (nothing
    /// runs): <c>commands</c>, one row per default key of every shown command (Global: context root; the Commit group:
    /// wip and root; Table and In Context keys: root, where they must not resolve), with <c>pending</c> on the commands
    /// whose action comes later (<see cref="Accelerators.IsPending"/>) and <c>unbound</c> the commands with no default
    /// key; <c>fixedKeys</c> (Undo, Redo, Exit, F10, Shift+F10 at root); <c>terminal</c> (M10's app-kept keys and a few
    /// plain Ctrl keys with a terminal page focused); <c>text</c> (Ctrl+Alt chords, Undo, Find and Save with text
    /// focused). <c>override</c>: New Tab set to Ctrl+Shift+K through the store (its key, the old keys and the File
    /// menu's New Tab text, read from the title bar), then reset. <c>paneOverride</c> (M11 task 7.1): the same key given
    /// to New Tab's first cap in Settings › Keyboard Shortcuts through the pane's own path
    /// (<see cref="ShortcutsPane.QaRecord"/>: the cap records, then takes the key as a typed one), read back (store,
    /// File menu, the pane's cap and its reset arrow), reset through the row's reset arrow and read again; Settings is
    /// closed after. <c>conflict</c>: the reason Ctrl+C is refused and the
    /// command Ctrl+O collides with, for New Tab (asked, never set). <c>executed</c>: Ctrl+Tab and Ctrl+1 resolved and
    /// run (<see cref="Accelerators.Run(ShortcutCommand, MainWindow)"/>, no key event) on the front window after a
    /// second tab is opened and the first selected, then View › Stacked Layout run as its menu item does (it has no
    /// default key); each with its before and after (shown tab index, preset). At the end every override is reset
    /// (waited for in the stored preferences) and the preset put back. Never a path or an environment value: an
    /// unexpected failure records its type only. Exit 0 when every step ran, 1 otherwise, 3 on the watchdog.
    /// </summary>
    internal sealed class QaShortcutRun
    {
        private const string Flag = "-HistqShortcutProbe";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

        /// <summary>M10's app-kept keys (the only ones that leave a focused terminal page), then plain Ctrl keys that
        /// stay the shell's.</summary>
        private static readonly string[] TerminalKeys =
        [
            "@`", "@tab", "$@tab", "$@n", "$@t", "$@w", "@,", "@1", "@2", "@3", "@4", "@5", "@6", "@7", "@8", "@9",
            "@w", "@c", "@t", "@z", "f10",
        ];

        private static readonly string[] FixedKeys = ["@z", "@y", "$@z", "@q", "f10", "$f10"];

        private static readonly string[] TextKeys = ["~@f", "~@j", "@z", "@f", "@s"];

        private static readonly KeyCombo OverrideKey = Key("$@k");

        private readonly ShortcutProbe _result = new();
        private readonly Lock _gate = new();
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqShortcutProbe</c>.</summary>
        public static QaShortcutRun? Read(IReadOnlyList<string> arguments) =>
            arguments.Contains(Flag, StringComparer.Ordinal) ? new QaShortcutRun() : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "shortcuts.json");
            if (!paths.IsStateDirMode)
            {
                _ = RefuseAsync(ready, $"refused: {StatePaths.StateDirFlag} <dir> is required: the shortcut probe runs "
                    + "only in state-dir runs");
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
            ShortcutStore store = windows.Shortcuts;
            LayoutPreset? presetBefore = null;
            try
            {
                // Resumes on the UI thread, as every await below.
                await ready;
                await store.Loaded;
                await windows.QaSettleAsync(SettleLimit);
                lock (_gate)
                    _result.OverridesAtStart = store.Bindings.Overrides.Count;
                if (store.Bindings.Overrides.Count > 0)
                    throw new StepFailed("the state has shortcut overrides (use a fresh state folder)");

                _step = "window";
                MainWindow window = await FrontWindowAsync(windows);
                presetBefore = windows.CurrentLayoutPreset;
                Step();

                _step = "commands";
                Commands(store.Bindings);
                Step();

                _step = "contexts";
                lock (_gate)
                {
                    _result.FixedKeys = Rows(store.Bindings, FixedKeys, "root");
                    _result.Terminal = Rows(store.Bindings, TerminalKeys, "terminal");
                    _result.Text = Rows(store.Bindings, TextKeys, "text");
                }

                Step();

                _step = "override";
                Override(store, window);
                Step();

                _step = "paneOverride";
                await PaneOverrideAsync(windows, store, window);
                Step();

                _step = "conflict";
                lock (_gate)
                {
                    _result.Conflict = new ConflictProbe(
                        Key("@c").Display, store.Bindings.Refusal(Key("@c"), ShortcutCommand.NewTab),
                        Key("@o").Display, store.Bindings.Conflict(Key("@o"), ShortcutCommand.NewTab)?.Id);
                }

                Step();

                _step = "executed";
                await ExecutedAsync(windows, window, store);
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

            try
            {
                // Every override reset and the preset put back, whatever failed above.
                store.ResetAll();
                if (presetBefore is { } preset && windows.CurrentLayoutPreset != preset)
                    windows.SetLayoutPreset(preset);
                await WaitAsync(() => windows.Preferences.Get<Dictionary<string, string[]>>(PrefKey.KeyboardShortcuts)
                    is null or { Count: 0 }, "the reset overrides were not written");
                lock (_gate)
                    _result.OverridesAtEnd = store.Bindings.Overrides.Count;
            }
            catch (Exception error)
            {
                failure ??= $"reset: {error.GetType().Name}";
            }

            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

        /// <summary>One row per default key of every shown command, resolved where it works and, for the Commit group,
        /// Table and In Context keys, at the root too (where none of them may resolve).</summary>
        private void Commands(ShortcutBindings bindings)
        {
            var rows = new List<KeyRow>();
            var unbound = new List<string>();
            foreach (ShortcutCommand command in ShortcutCommands.All)
            {
                if (command.IsHidden)
                    continue;
                if (command.Defaults.Count == 0)
                {
                    unbound.Add(command.Id);
                    continue;
                }

                string scope = command.Scope switch
                {
                    ShortcutScope.Table => "table",
                    ShortcutScope.Context => "context",
                    _ => command.Group == ShortcutGroup.Commit ? "commit" : "global",
                };
                bool? pending = Accelerators.IsPending(command) ? true : null;
                foreach (KeyCombo combo in command.Defaults)
                {
                    if (scope == "commit")
                        rows.Add(Row(bindings, combo, "wip") with { Id = command.Id, Scope = scope });
                    rows.Add(Row(bindings, combo, "root") with
                    {
                        Id = command.Id,
                        Scope = scope,
                        Pending = scope == "global" ? pending : null,
                    });
                }
            }

            lock (_gate)
            {
                _result.Commands = rows;
                _result.Unbound = unbound;
            }
        }

        /// <summary>New Tab set to <see cref="OverrideKey"/>, read back (keys, store text, File menu text), reset and
        /// read back again.</summary>
        private void Override(ShortcutStore store, MainWindow window)
        {
            ShortcutBindings bindings = store.Bindings;
            var probe = new OverrideProbe
            {
                Combo = OverrideKey.Display,
                Refusal = bindings.Refusal(OverrideKey, ShortcutCommand.NewTab),
                ConflictWith = bindings.Conflict(OverrideKey, ShortcutCommand.NewTab)?.Id,
            };
            store.Set(ShortcutCommand.NewTab, [OverrideKey]);
            probe.AfterSet = ReadNewTab(store, window);
            store.Reset(ShortcutCommand.NewTab);
            probe.AfterReset = ReadNewTab(store, window);
            lock (_gate)
                _result.Override = probe;
        }

        /// <summary>Settings opened on Keyboard Shortcuts; New Tab's first key set to <see cref="OverrideKey"/> as a
        /// recorded key, read back, reset through the row's arrow and read again; Settings closed.</summary>
        private async Task PaneOverrideAsync(WindowManager windows, ShortcutStore store, MainWindow window)
        {
            ShortcutsPane? pane = null;
            void OnCreated(ShortcutsPane created) => pane = created;
            ShortcutsPane.QaCreated += OnCreated;
            try
            {
                windows.OpenSettings("shortcuts");
                await WaitAsync(() => pane is { IsContentShown: true },
                    "the Keyboard Shortcuts pane did not show its rows");
            }
            finally
            {
                ShortcutsPane.QaCreated -= OnCreated;
            }

            var probe = new PaneOverrideProbe
            {
                Combo = OverrideKey.Display,
                Opened = string.Equals(windows.QaSettings?.SelectedPane, "shortcuts", StringComparison.Ordinal),
                Recorded = pane!.QaRecord(ShortcutCommand.NewTab, 0, OverrideKey),
            };
            probe.AfterSet = ReadPane(store, window, pane);
            pane.QaReset(ShortcutCommand.NewTab);
            probe.AfterReset = ReadPane(store, window, pane);
            windows.QaSettings?.Close();
            lock (_gate)
                _result.PaneOverride = probe;
        }

        private static PaneRead ReadPane(ShortcutStore store, MainWindow window, ShortcutsPane pane) => new(
            store.Display(ShortcutCommand.NewTab), window.QaTitleBar.QaShortcutText(ShortcutCommand.NewTab),
            pane.QaCapText(ShortcutCommand.NewTab), pane.QaResetShown(ShortcutCommand.NewTab));

        private static NewTabRead ReadNewTab(ShortcutStore store, MainWindow window) => new(
            Accelerators.QaResolve(store.Bindings, OverrideKey, "root"),
            Accelerators.QaResolve(store.Bindings, Key("@t"), "root"),
            Accelerators.QaResolve(store.Bindings, Key("@n"), "root"),
            store.Display(ShortcutCommand.NewTab), window.QaTitleBar.QaShortcutText(ShortcutCommand.NewTab));

        /// <summary>A second tab opened and the first selected; Ctrl+Tab and Ctrl+1 resolved and run; View › Stacked
        /// Layout run. Each recorded with its before and after.</summary>
        private async Task ExecutedAsync(WindowManager windows, MainWindow window, ShortcutStore store)
        {
            int count = window.Tabs.ShownTabs.Count;
            window.Apply(model => model.OpenTab(null));
            await WaitAsync(() => window.Tabs.ShownTabs.Count > count, "a second tab did not open");
            Guid first = window.Tabs.ShownTabs[0];
            window.Apply(model => model.SelectTab(first));
            await WaitAsync(() => window.Tabs.SelectedTabId == first, "the first tab was not selected");
            await QaTabProbes.FramesAsync(2);

            var rows = new List<ExecutedRow>();
            foreach (string stored in (string[])["@tab", "@1"])
            {
                KeyCombo combo = Key(stored);
                string before = ShownIndex(window);
                string? resolved = Accelerators.QaResolve(store.Bindings, combo, "root");
                if (resolved is not null && ShortcutCommands.FromId(resolved) is { } command)
                    Accelerators.Run(command, window);
                await QaTabProbes.FramesAsync(2);
                rows.Add(new ExecutedRow(combo.Display, combo.Display, resolved, before, ShownIndex(window)));
            }

            string presetBefore = windows.CurrentLayoutPreset.RawValue;
            Accelerators.Run(ShortcutCommand.LayoutStacked, window);
            await QaTabProbes.FramesAsync(2);
            rows.Add(new ExecutedRow(ShortcutCommand.LayoutStacked.Id, null, null, presetBefore,
                windows.CurrentLayoutPreset.RawValue));
            lock (_gate)
                _result.Executed = rows;
        }

        /// <summary>The selected tab's index among the shown tabs ("-1": none).</summary>
        private static string ShownIndex(MainWindow window)
        {
            IReadOnlyList<Guid> shown = window.Tabs.ShownTabs;
            for (int index = 0; index < shown.Count; index++)
            {
                if (shown[index] == window.Tabs.SelectedTabId)
                    return index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return "-1";
        }

        private static List<KeyRow> Rows(ShortcutBindings bindings, string[] keys, string context) =>
            keys.Select(stored => Row(bindings, Key(stored), context)).ToList();

        private static KeyRow Row(ShortcutBindings bindings, KeyCombo combo, string context) =>
            new(context, combo.Display, Accelerators.QaResolve(bindings, combo, context));

        /// <summary>The front window once it has a selected tab.</summary>
        private static async Task<MainWindow> FrontWindowAsync(WindowManager windows)
        {
            MainWindow? found = null;
            await WaitAsync(() =>
            {
                found = windows.Windows.FirstOrDefault(window => window.Tabs.SelectedTabId is not null);
                return found is not null;
            }, "no window with a tab");
            return found!;
        }

        /// <summary>Polls <paramref name="done"/> on the UI thread until it holds; a timeout after
        /// <see cref="WaitLimit"/> says <paramref name="what"/>.</summary>
        private static async Task WaitAsync(Func<bool> done, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed > WaitLimit)
                    throw new TimeoutException(what);
                await Task.Delay(Poll);
            }
        }

        /// <summary>A literal of this file; a typo throws at once.</summary>
        private static KeyCombo Key(string stored) =>
            KeyCombo.Parse(stored) ?? throw new InvalidOperationException($"Bad shortcut literal {stored}");

        private void Step()
        {
            lock (_gate)
                _result.Steps.Add(_step);
        }

        /// <summary>Writes shortcuts.json, then exits with <paramref name="code"/>; only the first call (any thread). A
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

        /// <summary>A failure of the run's own (its message is a fixed text, written to the probe).</summary>
        private sealed class StepFailed(string message) : Exception(message);

        /// <summary>A key resolved in a context: <c>resolved</c> is always written (null: nothing).</summary>
        internal sealed record KeyRow(
            string Context, string Combo,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Resolved)
        {
            public string? Id { get; init; }
            public string? Scope { get; init; }
            public bool? Pending { get; init; }
        }

        /// <summary>New Tab's keys as read: what the override key, Ctrl+T and Ctrl+N resolve to, the store's text and
        /// the File menu's.</summary>
        internal sealed record NewTabRead(
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? OverrideResolves,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? CtrlTResolves,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? CtrlNResolves,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Display,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? MenuText);

        internal sealed class OverrideProbe
        {
            public string Combo { get; set; } = string.Empty;
            [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
            public string? Refusal { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
            public string? ConflictWith { get; set; }
            public NewTabRead? AfterSet { get; set; }
            public NewTabRead? AfterReset { get; set; }
        }

        /// <summary>New Tab's keys as Settings › Keyboard Shortcuts left them: the store's text, the File menu's, the
        /// pane's first cap and whether its reset arrow shows.</summary>
        internal sealed record PaneRead(
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Display,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? MenuText,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? PaneText,
            bool ResetShown);

        internal sealed class PaneOverrideProbe
        {
            public string Combo { get; set; } = string.Empty;
            public bool Opened { get; set; }
            public bool Recorded { get; set; }
            public PaneRead? AfterSet { get; set; }
            public PaneRead? AfterReset { get; set; }
        }

        /// <summary>Asked for New Tab, never set: why <c>reserved</c> is refused, and the command <c>conflict</c> has
        /// already.</summary>
        internal sealed record ConflictProbe(
            string Reserved, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ReservedRefusal,
            string Conflict, [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ConflictWith);

        /// <summary>A command run for real: its key (none: run as its menu item), what the key resolved to, and the
        /// shown tab index or the preset before and after.</summary>
        internal sealed record ExecutedRow(
            string Name, string? Combo,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Resolved, string Before,
            string After);

        /// <summary>Probes\shortcuts.json.</summary>
        private sealed class ShortcutProbe
        {
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public int? OverridesAtStart { get; set; }
            public int? OverridesAtEnd { get; set; }
            public List<KeyRow>? Commands { get; set; }
            public List<string>? Unbound { get; set; }
            public List<KeyRow>? FixedKeys { get; set; }
            public List<KeyRow>? Terminal { get; set; }
            public List<KeyRow>? Text { get; set; }
            public OverrideProbe? Override { get; set; }
            public PaneOverrideProbe? PaneOverride { get; set; }
            public ConflictProbe? Conflict { get; set; }
            public List<ExecutedRow>? Executed { get; set; }
            public List<string> Steps { get; set; } = [];
        }
    }
}

namespace Histq.App.Shell
{
    /// <summary>What the shortcut probe reads of the app menu (<see cref="QaShortcutRun"/>).</summary>
    public sealed partial class TitleBar
    {
        /// <summary>The shortcut text the app menu's item of <paramref name="command"/> shows; null without
        /// one.</summary>
        internal string? QaShortcutText(ShortcutCommand command)
        {
            foreach ((Microsoft.UI.Xaml.Controls.MenuFlyoutItem item, ShortcutCommand keyed) in _keyed)
            {
                if (keyed == command)
                    return item.KeyboardAcceleratorTextOverride;
            }

            return null;
        }
    }
}
#endif
