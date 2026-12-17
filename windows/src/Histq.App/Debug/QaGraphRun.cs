#if HISTQ_QA
// QA builds `-HistqGraphProbe drop` (M11 task 11.3; after the Mac's DEBUG menu probe's "drop" entries, GraphMenus.swift
// 1820-1823 and debugItem at d4ecc67): the drop menu a branch badge dropped on another opens (RefMenus.Drop), built for
// a fixed list of source and target refs of fx-ops with the menu's own builder (as a drop builds it), its entries
// written to `<stateDir>\Probes\graph-drop.json` and graded by `windows/scripts/qa-data.sh check-graph`.
using System.Diagnostics;
using System.Text.Json;
using Histq.App.Shell;
using Histq.App.Sidebar;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqGraphProbe drop</c> (M11 task 11.3; QA builds, with <c>-HistqStateDir</c> and <c>-HistqOpen
    /// &lt;fx-ops&gt;</c>, alone): refused (exit 2) without <c>-HistqStateDir</c> or with another case. Once the front
    /// window's repo tab has its refs (and its worktree list, read for at most <see cref="WorktreeLimit"/>), each pair
    /// of <see cref="Pairs"/> (<c>local:</c>, <c>remote:</c> or <c>tag:</c> and a ref name, source then target) has its
    /// drop menu built through <see cref="RefMenus.Build"/> and <see cref="RefMenus.Drop"/>, exactly as a drop on a
    /// badge builds it (nothing runs: no item is clicked, no menu is shown), and its entries recorded: each item's title,
    /// whether it is enabled, its tooltip and a submenu's item titles (separators counted apart). Also the checked-out
    /// branch and the worktrees' folder names (for the worktree run: a copy whose <c>ff-target</c> is checked out in a
    /// linked worktree, <c>qa-data.sh check-graph --worktree &lt;folder&gt;</c>). Records ref names of the fixture,
    /// fixed titles and the worktrees' folder names only (sanitized, at most 120 characters each); no path. Exit 0 when
    /// every pair was built, 1 otherwise, 3 on the watchdog.
    /// </summary>
    internal sealed class QaGraphRun
    {
        private const string Flag = "-HistqGraphProbe";

        /// <summary>The source and target of each drop, on fx-ops (HEAD main; feature tracks origin/feature; ff-target
        /// 4 behind main; the tag pick-stops): the Mac's rule per kind (onto a local branch Merge and Fast-forward, from a
        /// local branch Rebase, always Create Pull Request), and the drops that show no menu (the same ref, a tag, a ref
        /// the repo does not have).</summary>
        internal static readonly string[] Pairs =
        [
            "local:feature>local:main",
            "local:main>local:ff-target",
            "remote:origin/feature>local:feature",
            "local:feature>remote:origin/main",
            "remote:origin/feature>remote:origin/main",
            "local:main>local:main",
            "tag:pick-stops>local:main",
            "local:qa-no-such-branch>local:main",
        ];

        private static readonly string[] Cases = ["drop"];
        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromSeconds(120);
        private static readonly TimeSpan WorktreeLimit = TimeSpan.FromSeconds(20);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(20);

        private readonly GraphProbe _result = new();
        private readonly Lock _gate = new();
        private readonly string _case;
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;

        private QaGraphRun(string probeCase) => _case = probeCase;

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqGraphProbe</c>.</summary>
        public static QaGraphRun? Read(IReadOnlyList<string> arguments) =>
            new LaunchFlags(arguments).String(Flag) is { } probeCase ? new QaGraphRun(probeCase) : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            string name = Cases.Contains(_case, StringComparer.Ordinal) ? _case : "refused";
            _file = Path.Combine(paths.Root, "Probes", $"graph-{name}.json");
            _result.Case = name;
            if (!paths.IsStateDirMode)
            {
                _ = RefuseAsync(ready, $"refused: {StatePaths.StateDirFlag} <dir> is required: the graph probe runs "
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
                await WaitAsync(() => window.SelectedSession is { HasRows: true, ShownRefs: not null }
                    && window.SelectedMenuHost is { Refs: not null }, LoadLimit,
                    "no repo tab's refs loaded (open fx-ops with -HistqOpen <repo>)");
                IRepoMenuHost host = window.SelectedMenuHost ?? throw new StepFailed("no menu host");

                // The worktree list comes after the refs; a drop onto a branch another worktree holds reads it.
                _step = "worktrees";
                var clock = Stopwatch.StartNew();
                while (host.Worktrees.Count == 0 && clock.Elapsed < WorktreeLimit)
                    await Task.Delay(Poll);
                lock (_gate)
                {
                    _result.Current = host.Refs?.Head is Head.Branch head ? Text(head.Name) : null;
                    _result.Worktrees = [.. host.Worktrees.Where(info => !info.IsCurrent).Select(info => Text(info.Name))];
                }

                foreach (string pair in Pairs)
                {
                    _step = "drop " + pair;
                    DropProbe drop = Build(pair, host);
                    lock (_gate)
                        _result.Drops.Add(drop);
                }

                lock (_gate)
                    _result.Steps.Add("drops");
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

        /// <summary>The drop menu of <paramref name="pair"/> ("kind:name>kind:name") as a drop builds it, recorded.</summary>
        private static DropProbe Build(string pair, IRepoMenuHost host)
        {
            string[] ends = pair.Split('>');
            if (ends.Length != 2 || RefOf(ends[0]) is not { } source || RefOf(ends[1]) is not { } target)
                throw new StepFailed("a pair does not read as kind:name>kind:name");
            MenuFlyout? menu = RefMenus.Build(actions => RefMenus.Drop(source, target, host, actions));
            var entries = new List<EntryProbe>();
            int separators = 0;
            foreach (MenuFlyoutItemBase item in menu?.Items ?? [])
            {
                switch (item)
                {
                    case MenuFlyoutSeparator:
                        separators++;
                        break;
                    case MenuFlyoutSubItem submenu:
                        entries.Add(new EntryProbe(Text(submenu.Text), submenu.IsEnabled, null,
                            [.. submenu.Items.OfType<MenuFlyoutItem>().Select(child => Text(child.Text))],
                            [.. submenu.Items.OfType<MenuFlyoutItem>().Select(child => child.IsEnabled)],
                            submenu.Items.OfType<MenuFlyoutItem>().Select(TipOf).FirstOrDefault()));
                        break;
                    case MenuFlyoutItem entry:
                        entries.Add(new EntryProbe(Text(entry.Text), entry.IsEnabled, TipOf(entry), null, null, null));
                        break;
                }
            }

            return new DropProbe(pair, menu is not null, entries, separators);
        }

        /// <summary>"local:x", "remote:x" or "tag:x" as the menu's ref; null for anything else.</summary>
        private static RefMenus.MenuRef? RefOf(string text)
        {
            int colon = text.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon == text.Length - 1)
                return null;
            string name = text[(colon + 1)..];
            return text[..colon] switch
            {
                "local" => new RefMenus.MenuRef(SidebarRowKind.Local, name),
                "remote" => new RefMenus.MenuRef(SidebarRowKind.Remote, name),
                "tag" => new RefMenus.MenuRef(SidebarRowKind.Tag, name),
                _ => null,
            };
        }

        private static string? TipOf(MenuFlyoutItem item) =>
            ToolTipService.GetToolTip(item) is string tip ? Text(tip) : null;

        /// <summary>A title, a tooltip or a name as recorded: sanitized, at most 120 characters.</summary>
        private static string Text(string text) => DisplayText.Sanitize(text, 120);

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

        /// <summary>A failure of the run's own (its message is a fixed text, written to the probe).</summary>
        private sealed class StepFailed(string message) : Exception(message);

        /// <summary>One menu item: its title, enabled, tooltip (a submenu: its first choice's), and a submenu's choices'
        /// titles and enabled states (null for a plain item).</summary>
        internal sealed record EntryProbe(
            string Title, bool Enabled, string? ToolTip, List<string>? Items, List<bool>? ItemsEnabled,
            string? ItemToolTip);

        /// <summary>One drop: its pair, whether a menu was built (none: no entry), its entries in order, and its
        /// separators.</summary>
        internal sealed record DropProbe(string Pair, bool Menu, List<EntryProbe> Entries, int Separators);

        /// <summary>Probes\graph-&lt;case&gt;.json.</summary>
        private sealed class GraphProbe
        {
            public string? Case { get; set; }
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public string? Current { get; set; }
            public List<string>? Worktrees { get; set; }
            public List<DropProbe> Drops { get; set; } = [];
            public List<string> Steps { get; set; } = [];
        }
    }
}
#endif
