#if HISTQ_QA
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Histq.App.Detail;
using Histq.App.Diff;
using Histq.App.Editor;
using Histq.App.Graph;
using Histq.App.History;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Histq.App
{
    /// <summary>
    /// The workspace QA flags (QA builds only; ported from the Mac's DEBUG <c>-HistqSaveWorkspace</c>, AppState.swift
    /// at 6fa6d40), read at startup by <see cref="App"/>:
    /// <list type="bullet">
    /// <item><c>-HistqOpenWorkspace &lt;file&gt;</c>: once the launch's windows are restored, opens the workspace as
    /// Open Workspace… does (its own window, guarded tabs). Alone, the app then stays up (interactive checks).</item>
    /// <item><c>-HistqSaveWorkspace &lt;file&gt;</c>: once the launch's windows are restored (and the workspace above
    /// is open), waits until the windows' repo key reads and folder checks are applied (at most 10 s), then Save
    /// Workspace As… writes <c>&lt;file&gt;</c> without a picker: the opened workspace, else the front window's (an
    /// Untitled front window makes a new workspace of the Untitled windows). Then the session and the pending writes
    /// are flushed, <c>&lt;stateDir&gt;\Probes\workspace.json</c> is written and the process exits 0; any failure is
    /// written there as <c>error</c> and the process exits non-zero (1, or 3 when the run takes too long).</item>
    /// <item><c>-HistqOpen &lt;dir&gt;</c>: once the launch's windows are restored, the folder opens in a tab of the
    /// front window, as a positional folder argument does (<see cref="OpenFolder"/>, opened by <see cref="App"/>
    /// through <see cref="WindowManager.OpenAtLaunchAsync"/>).</item>
    /// <item><c>-HistqTabPosition left|top</c>: the window's tabs show in the vertical panel (left) or the title bar's
    /// strip (top), over the tab position preference at startup, which it never writes; a View › Move Tabs switch
    /// still writes the preference and wins from then on (ported from the Mac's DEBUG flag, VerticalTabsPanel.swift
    /// at 6fa6d40). Read once, when the first window asks (<see cref="TabPositionFlag"/>).</item>
    /// <item>The tab flags <c>-HistqMoveTab</c>, <c>-HistqSelect</c>, <c>-HistqTabWalk</c> and
    /// <c>-HistqTabClickProbe</c>: see <see cref="QaTabProbes"/>.</item>
    /// <item><c>-HistqRowClickProbe auto|row,row,...|sidebar|sidebar:ref,ref,...|files</c>: graph row clicks, sidebar
    /// ref clicks or the selected commit's file clicks, in the front window's selected repo tab, see
    /// <see cref="QaRowClickProbe"/>.</item>
    /// <item>The repo tab flags <c>-HistqFind</c>, <c>-HistqShowHidden</c>, <c>-HistqScrollProbe</c> (without
    /// <c>-HistqSpikeLog</c>), <c>-HistqRowsProbe</c>, <c>-HistqLoadProbe</c>, <c>-HistqOpenFile</c>,
    /// <c>-HistqDiffScrollProbe</c>, <c>-HistqWatchProbe</c>, <c>-HistqStageFileProbe</c>,
    /// <c>-HistqStageLineProbe</c>, <c>-HistqToolWalk</c>, <c>-HistqEditorRun</c> and <c>-HistqOpRun</c> (with
    /// <c>-HistqSshKey &lt;path&gt;</c> for its fetch steps): see <see cref="QaRepoProbes"/>.</item>
    /// <item><c>-HistqSshProbe &lt;name&gt;</c> and <c>-HistqSshProbeConnect &lt;name&gt;</c> (with
    /// <c>-HistqSshHost &lt;host&gt;</c>): the SSH key, host key and connect checks, see <see cref="QaSshProbe"/>.</item>
    /// <item><c>-HistqNetEnvProbe &lt;name&gt;</c>: the network environments (askpass, token helper, background fetch),
    /// see <see cref="QaNetEnvProbe"/>.</item>
    /// <item><c>-HistqCredentialProbe &lt;name&gt;</c>: the credential store's write, read, list and delete, see
    /// <see cref="QaCredentialProbe"/>.</item>
    /// <item><c>-HistqTrustHost &lt;host&gt;</c>: the Trust Host dialog's scan and trust without clicks (writes the real
    /// known_hosts), see <see cref="QaTrustHostProbe"/>.</item>
    /// <item><c>-HistqOpenSettings &lt;pane&gt;</c>: once the launch's windows are restored, the Settings window opens at
    /// that pane (<c>general</c>, <c>profiles</c>, <c>ssh</c>; unknown: the pane shown last), as Settings… does
    /// (<see cref="WindowManager.OpenSettings"/>), for the VM checks.</item>
    /// <item><c>-HistqAutoFetchSeconds &lt;n&gt;</c>: the auto-fetch timer's period in seconds while an offered interval
    /// is set, and <c>Probes\autofetch.json</c>, see <see cref="QaAutoFetch"/> (read by the tabs, not here).</item>
    /// </list>
    /// workspace.json reads the saved file back as the app opens one and lists each tab of each window with its stored
    /// <c>path</c> / <c>home</c> strings, the native path they resolved to and whether that folder exists (a UNC or
    /// device path is never probed and reads as not existing).
    /// </summary>
    internal sealed class QaFlags
    {
        private const string OpenWorkspaceFlag = "-HistqOpenWorkspace";
        private const string SaveWorkspaceFlag = "-HistqSaveWorkspace";
        private const string TabPositionName = "-HistqTabPosition";
        private const string OpenFolderName = "-HistqOpen";
        private const string OpenSettingsFlag = "-HistqOpenSettings";

        /// <summary>How long the save waits for the repo key reads and folder checks.</summary>
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);

        /// <summary>A save run that has not exited by then fails, so a stuck run never holds the VM chain.</summary>
        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);

        /// <summary>The probes' JSON: camelCase, indented, nulls left out.</summary>
        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly WorkspaceProbe _result = new();
        private readonly Lock _writeLock = new();
        private readonly TraceCapture _trace = new();
        private string _probePath = string.Empty;
        private int _finished;

        /// <summary>The tab flags (<see cref="QaTabProbes"/>); null without any.</summary>
        private readonly QaTabProbes? _tabProbes;

        /// <summary>The row click probe (<see cref="QaRowClickProbe"/>); null without the flag.</summary>
        private readonly QaRowClickProbe? _rowProbe;

        /// <summary>The repo tab flags (<see cref="QaRepoProbes"/>); null without any.</summary>
        private readonly QaRepoProbes? _repoProbes;

        /// <summary>The SSH probe (<see cref="QaSshProbe"/>); null without its flags.</summary>
        private readonly QaSshProbe? _sshProbe;

        /// <summary>The network environment probe (<see cref="QaNetEnvProbe"/>); null without its flag.</summary>
        private readonly QaNetEnvProbe? _netEnvProbe;

        /// <summary>The credential store probe (<see cref="QaCredentialProbe"/>); null without its flag.</summary>
        private readonly QaCredentialProbe? _credentialProbe;

        /// <summary>The Trust Host probe (<see cref="QaTrustHostProbe"/>); null without its flag.</summary>
        private readonly QaTrustHostProbe? _trustHostProbe;

        /// <summary>The Settings pane to open at launch; null without the flag.</summary>
        private readonly string? _openSettings;

        private QaFlags(
            string? openWorkspace, string? saveWorkspace, QaTabProbes? tabProbes, QaRowClickProbe? rowProbe,
            QaRepoProbes? repoProbes, QaSshProbe? sshProbe, QaNetEnvProbe? netEnvProbe,
            QaCredentialProbe? credentialProbe, QaTrustHostProbe? trustHostProbe, string? openSettings)
        {
            _trustHostProbe = trustHostProbe;
            _openSettings = openSettings;
            _repoProbes = repoProbes;
            _sshProbe = sshProbe;
            _netEnvProbe = netEnvProbe;
            _credentialProbe = credentialProbe;
            OpenWorkspace = openWorkspace;
            SaveWorkspace = saveWorkspace;
            _tabProbes = tabProbes;
            _rowProbe = rowProbe;
        }

        /// <summary>The workspace file to open at launch; null without the flag.</summary>
        public string? OpenWorkspace { get; }

        /// <summary>The file to save the workspace to, then exit; null without the flag.</summary>
        public string? SaveWorkspace { get; }

        /// <summary>The <c>-HistqTabPosition</c> value of the launch arguments ("left" or "top"; anything else is
        /// ignored by <see cref="Shell.Tabs.TabPositions"/>), or null without the flag. Read once.</summary>
        public static string? TabPositionFlag { get; } =
            new LaunchFlags(Environment.GetCommandLineArgs().Skip(1).ToList()).String(TabPositionName);

        /// <summary>The <c>-HistqOpen</c> folder of <paramref name="arguments"/> (the launch arguments, without the
        /// program's path), or null without the flag.</summary>
        public static string? OpenFolder(IReadOnlyList<string> arguments) =>
            NonEmpty(new LaunchFlags(arguments).String(OpenFolderName));

        /// <summary>The flags in <paramref name="arguments"/> (the launch arguments, without the program's path).</summary>
        public static QaFlags Read(IReadOnlyList<string> arguments)
        {
            var flags = new LaunchFlags(arguments);
            return new QaFlags(
                NonEmpty(flags.String(OpenWorkspaceFlag)), NonEmpty(flags.String(SaveWorkspaceFlag)),
                QaTabProbes.Read(arguments), QaRowClickProbe.Read(arguments), QaRepoProbes.Read(arguments),
                QaSshProbe.Read(arguments), QaNetEnvProbe.Read(arguments), QaCredentialProbe.Read(arguments),
                QaTrustHostProbe.Read(arguments), NonEmpty(flags.String(OpenSettingsFlag)));
        }

        /// <summary>
        /// Runs the flags given (none: nothing). Call it on the UI thread right after
        /// <see cref="WindowManager.Restore"/> and <see cref="WindowManager.OpenAtLaunchAsync"/>, with their tasks:
        /// nothing starts before the launch's windows are open, and the tab flags (<see cref="QaTabProbes"/>) wait for
        /// the launch's folders and the workspace flags' open too.
        /// </summary>
        public void Start(WindowManager windows, Task restored, Task launched, StatePaths paths)
        {
            Task workspaceRun = StartWorkspace(windows, restored, paths);
            _tabProbes?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _rowProbe?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _repoProbes?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _sshProbe?.Start(paths);
            _netEnvProbe?.Start(paths);
            _credentialProbe?.Start(paths);
            _trustHostProbe?.Start(paths);
            if (_openSettings is { } pane)
                _ = OpenSettingsAsync(windows, restored, pane);
        }

        /// <summary><c>-HistqOpenSettings</c>: Settings at <paramref name="pane"/> once the launch's windows are up. UI
        /// thread (the await resumes there); never faults.</summary>
        private static async Task OpenSettingsAsync(WindowManager windows, Task restored, string pane)
        {
            try
            {
                await restored;
                windows.OpenSettings(pane);
            }
            catch (Exception error)
            {
                Trace.WriteLine($"Histq: {OpenSettingsFlag} failed: {error.Message}");
            }
        }

        /// <summary>The workspace flags' run (none: a completed task); it never faults.</summary>
        private Task StartWorkspace(WindowManager windows, Task restored, StatePaths paths)
        {
            if (OpenWorkspace is null && SaveWorkspace is null)
                return Task.CompletedTask;
            _probePath = Path.Combine(paths.Root, "Probes", "workspace.json");
            if (SaveWorkspace is not null)
            {
                Trace.Listeners.Add(_trace);
                _ = Task.Delay(Watchdog).ContinueWith(
                    _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                    TaskScheduler.Default);
                Application.Current.UnhandledException += (_, e) => Finish(e.Exception.ToString(), 1);
            }

            return RunAsync(windows, restored);
        }

        /// <summary>Never throws: a save run's failure is written to workspace.json and exits; an open-only run's is
        /// logged and the app stays up.</summary>
        private async Task RunAsync(WindowManager windows, Task restored)
        {
            try
            {
                await restored;
                WorkspaceDocument? workspace = null;
                if (OpenWorkspace is { } open)
                {
                    _result.Opened = open;
                    workspace = await windows.QaOpenWorkspaceAsync(open);
                    _result.ReadOnly = workspace.IsReadOnly;
                }

                if (SaveWorkspace is not { } save)
                    return;

                _result.ChecksSettled = await windows.QaSettleAsync(SettleLimit);
                await windows.QaSaveWorkspaceAsAsync(workspace, save);
                _result.Saved = save;
                windows.QaQuit();
                List<ProbeWindow> saved = await Task.Run(() => ReadBack(save));
                _result.Windows = saved;
                _result.TabCount = saved.Sum(window => window.Tabs.Count);
                _result.MissingCount = saved.Sum(window => window.Tabs.Count(tab => !tab.Exists));
                // The probe is written off the UI thread; the process exits back on it.
                if (await Task.Run(() => Record(null)))
                    Environment.Exit(0);
            }
            catch (Exception error) when (SaveWorkspace is not null)
            {
                if (await Task.Run(() => Record(error.ToString())))
                    Environment.Exit(1);
            }
            catch (Exception error)
            {
                Trace.WriteLine($"Histq: {OpenWorkspaceFlag} failed: {error.Message}");
            }
        }

        /// <summary>The saved file read back as the app opens one (<see cref="WorkspaceDocument.Open"/>: 8 MB cap, a
        /// received UNC or device path never probed). Runs on a worker.</summary>
        private static List<ProbeWindow> ReadBack(string path)
        {
            PathFlavor flavor = PathFlavor.Host;
            WorkspaceFile.Resolved resolved = WorkspaceDocument.Open(path).Resolved;
            var windows = new List<ProbeWindow>();
            foreach (WorkspaceFile.LiveWindow window in resolved.Windows)
            {
                var tabs = new List<ProbeTab>();
                foreach (SavedTab tab in window.Tabs)
                {
                    if (tab.Path is not { } tabPath)
                        continue;
                    string native = flavor.Standardized(tabPath);
                    // Resolve keeps the stored strings of every tab it resolved: a miss is a bug, not a probe result.
                    if (!resolved.Originals.TryGetValue(native, out WorkspaceFile.Original? stored))
                        throw new InvalidOperationException($"the saved file has no stored strings for \"{native}\"");
                    tabs.Add(new ProbeTab
                    {
                        StoredPath = stored.Path,
                        StoredHome = stored.Home,
                        Path = native,
                        Exists = !flavor.IsUncOrDevice(native) && Directory.Exists(native),
                        Missing = resolved.Missing.Contains(native),
                    });
                }

                windows.Add(new ProbeWindow { Id = window.Id, Tabs = tabs });
            }

            return windows;
        }

        /// <summary><see cref="Record"/>, then exits with <paramref name="code"/> (the watchdog, an unhandled
        /// exception: any thread).</summary>
        private void Finish(string error, int code)
        {
            if (Record(error))
                Environment.Exit(code);
        }

        /// <summary>Writes workspace.json (with <paramref name="error"/> when there is one); true for the first call
        /// only, which then exits. A failed write is only traced: the exit code still tells.</summary>
        private bool Record(string? error)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return false;
            try
            {
                lock (_writeLock)
                {
                    _result.Ok = error is null;
                    _result.Error = error;
                    _result.Trace = _trace.Lines();
                    Directory.CreateDirectory(Path.GetDirectoryName(_probePath)!);
                    File.WriteAllText(_probePath, JsonSerializer.Serialize(_result, JsonOptions));
                }
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: workspace.json not written: {failure.Message}");
            }

            return true;
        }

        internal static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

        /// <summary>workspace.json.</summary>
        private sealed class WorkspaceProbe
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public string? Opened { get; set; }
            public bool? ReadOnly { get; set; }
            public bool? ChecksSettled { get; set; }
            public string? Saved { get; set; }
            public int? TabCount { get; set; }
            public int? MissingCount { get; set; }
            public List<ProbeWindow>? Windows { get; set; }
            public List<string>? Trace { get; set; }
        }

        private sealed class ProbeWindow
        {
            public Guid Id { get; set; }
            public List<ProbeTab> Tabs { get; set; } = [];
        }

        private sealed class ProbeTab
        {
            public string? StoredPath { get; set; }
            public string? StoredHome { get; set; }
            public string Path { get; set; } = string.Empty;
            public bool Exists { get; set; }
            public bool Missing { get; set; }
        }

        /// <summary>The app's trace lines while a save run is under way (a refused or failed save says why only
        /// there and in a toast), kept for workspace.json.</summary>
        private sealed class TraceCapture : TraceListener
        {
            private const int MaxLines = 200;
            private readonly Lock _gate = new();
            private readonly List<string> _lines = [];
            private readonly StringBuilder _partial = new();

            public override void Write(string? message)
            {
                lock (_gate)
                    _partial.Append(message);
            }

            public override void WriteLine(string? message)
            {
                lock (_gate)
                {
                    _partial.Append(message);
                    if (_lines.Count < MaxLines)
                        _lines.Add(_partial.ToString());
                    _partial.Clear();
                }
            }

            public List<string> Lines()
            {
                lock (_gate)
                    return [.. _lines];
            }
        }
    }

    /// <summary>
    /// The tab QA flags (QA builds only; the M1 exit run, task 13.3). They start once the launch's windows are restored,
    /// its folders opened (positional arguments, <c>-HistqOpen</c>) and a <c>-HistqOpenWorkspace</c> open, after the
    /// repo key reads and folder checks are applied (at most 10 s, <see cref="WindowManager.QaSettleAsync"/>), and run in
    /// this order:
    /// <list type="number">
    /// <item><c>-HistqMoveTab &lt;title&gt;:new</c>: File › New Window from the tab's window, then the tab moves into it
    /// through <see cref="WindowManager.MoveTab"/> (Move Tab to Window ›, a tab dragged onto a window), refused first
    /// when it must stay (<see cref="WindowManager.MoveRefusal"/>; the new window then closes). The outcome, a refusal's
    /// reason among them, is written to <c>&lt;stateDir&gt;\Probes\movetab.json</c>. The new window keeps its Welcome
    /// tab (New Window's), the moved tab after it, selected.</item>
    /// <item><c>-HistqSelect &lt;title&gt;</c>: the tab is pressed as a plain left click presses it (<see cref="Click"/>).</item>
    /// <item><c>-HistqTabWalk &lt;label&gt;</c> (letters, digits, <c>-</c> and <c>_</c>; required): once the checks
    /// above are applied again, the tab model of every window is written to
    /// <c>&lt;stateDir&gt;\Probes\tabwalk-&lt;label&gt;.json</c> (<see cref="WalkProbe"/>; without a valid label,
    /// <c>tabwalk.json</c> with the error).</item>
    /// <item><c>-HistqTabClickProbe &lt;title1,title2,...&gt;</c>: the listed tabs (all in one window, revisits allowed)
    /// are clicked in order, each once the one before shows (or timed out), and each switch is measured in
    /// CompositionTarget.Rendering frames (<see cref="ClickProbe"/>), written to
    /// <c>&lt;stateDir&gt;\Probes\tabclick.json</c>.</item>
    /// </list>
    /// A tab is named by its title (alias, else folder name, "New Tab" for Welcome; ordinal), in every window; no tab or
    /// two tabs with that title is a failure. With <c>-HistqTabWalk</c> or <c>-HistqTabClickProbe</c> the process then
    /// quits as File › Exit saves (<see cref="WindowManager.QaQuit"/>: the session with every window) and exits 0, or 1
    /// when anything failed (a failed move or select fails them too), or 3 when the run is not done in 3 minutes; their
    /// files are always written, with <c>ok</c> and, on failure, <c>error</c>. With only <c>-HistqMoveTab</c> /
    /// <c>-HistqSelect</c> the app stays up (interactive checks).
    /// </summary>
    internal sealed class QaTabProbes
    {
        private const string MoveTabFlag = "-HistqMoveTab";
        private const string SelectFlag = "-HistqSelect";
        private const string TabWalkFlag = "-HistqTabWalk";
        private const string TabClickFlag = "-HistqTabClickProbe";

        /// <summary>The only move destination: a new window.</summary>
        private const string NewWindowSuffix = ":new";

        /// <summary>Frames waited before the first click and after each switch shows, so a switch never measures the
        /// one before's last frames.</summary>
        private const int QuietFrames = 10;

        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);

        /// <summary>A run that has not exited by then fails, so a stuck run never holds the VM chain.</summary>
        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);

        /// <summary>A switch whose tab has not shown by then is recorded as timed out.</summary>
        private static readonly TimeSpan SwitchLimit = TimeSpan.FromSeconds(20);

        /// <summary>How long <see cref="FramesAsync"/> waits for its frames before going on (no frame is drawn).</summary>
        private static readonly TimeSpan FramesLimit = TimeSpan.FromSeconds(5);

        private readonly Lock _gate = new();
        private readonly string? _move;
        private readonly string? _select;
        private readonly bool _walk;
        private readonly string? _walkLabel;
        private readonly string? _clickList;
        private readonly ClickProbe _click = new();
        private string _probes = string.Empty;
        private bool _walkWritten;
        private bool _moveWritten;
        private int _finished;

        private QaTabProbes(string? move, string? select, bool walk, string? walkLabel, string? clickList)
        {
            _move = move;
            _select = select;
            _walk = walk;
            _walkLabel = walkLabel;
            _clickList = clickList;
        }

        /// <summary>The flags run and then exit (<c>-HistqTabWalk</c>, <c>-HistqTabClickProbe</c>).</summary>
        private bool Exits => _walk || _clickList is not null;

        /// <summary>The tab flags in <paramref name="arguments"/>; null without any. A flag given without its value
        /// counts (its probe reports the missing value) for <c>-HistqTabWalk</c> and <c>-HistqTabClickProbe</c>.</summary>
        public static QaTabProbes? Read(IReadOnlyList<string> arguments)
        {
            var flags = new LaunchFlags(arguments);
            string? move = Value(arguments, flags, MoveTabFlag);
            string? select = Value(arguments, flags, SelectFlag);
            bool walk = arguments.Contains(TabWalkFlag);
            string? clickList = Value(arguments, flags, TabClickFlag);
            if (move is null && select is null && !walk && clickList is null)
                return null;
            string? label = walk ? Value(arguments, flags, TabWalkFlag) : null;
            return new QaTabProbes(move, select, walk, label, clickList);
        }

        /// <summary>A flag's value; an empty string when the flag is given without one (or with another flag after
        /// it), null without the flag.</summary>
        private static string? Value(IReadOnlyList<string> arguments, LaunchFlags flags, string name)
        {
            if (!arguments.Contains(name))
                return null;
            string? value = flags.String(name);
            return value is null || value.StartsWith('-') ? string.Empty : value.Trim();
        }

        /// <summary>Runs the flags once <paramref name="ready"/> (never faulting) ends. Call it on the UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _probes = Path.Combine(paths.Root, "Probes");
            if (Exits)
            {
                _ = Task.Delay(Watchdog).ContinueWith(
                    _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                    TaskScheduler.Default);
                Application.Current.UnhandledException += (_, e) => Finish(e.Exception.ToString(), 1);
            }

            _ = RunAsync(windows, ready);
        }

        /// <summary>Never throws: a failure is written to the probe files, then the run exits (with only the move or
        /// the select, it is traced and the app stays up).</summary>
        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                if (_move is not null && await MoveAsync(windows) is { } moveError)
                    failure ??= $"{MoveTabFlag}: {moveError}";
                if (_select is not null && Select(windows) is { } selectError)
                    failure ??= $"{SelectFlag}: {selectError}";
                bool settled = await windows.QaSettleAsync(SettleLimit);
                if (_walk)
                {
                    WalkProbe walk = Walk(windows, settled, failure);
                    await Task.Run(() => WriteWalk(walk));
                    failure ??= walk.Error;
                }

                if (_clickList is not null && await ClickAsync(windows) is { } clickError)
                    failure ??= clickError;
            }
            catch (Exception error)
            {
                failure ??= error.ToString();
                lock (_gate)
                    _click.Error ??= failure;
            }

            if (!Exits)
            {
                if (failure is not null)
                    Trace.WriteLine($"Histq: tab QA flags failed: {failure}");
                return;
            }

            // As File › Exit: the session with every window, the preference writes waited for.
            windows.QaQuit();
            if (await Task.Run(() => Record(failure)))
                Environment.Exit(failure is null ? 0 : 1);
        }

        // -HistqMoveTab

        /// <summary>Moves the named tab to a new window; the error, else null. Writes movetab.json.</summary>
        private async Task<string?> MoveAsync(WindowManager windows)
        {
            var probe = new MoveProbe { Value = _move };
            string value = _move ?? string.Empty;
            try
            {
                if (!value.EndsWith(NewWindowSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    probe.Error = $"\"{value}\" is not <tab title>{NewWindowSuffix} (only a new window is supported)";
                }
                else
                {
                    probe.Tab = value[..^NewWindowSuffix.Length];
                    if (Find(windows, probe.Tab, out string? notFound) is not { } found)
                    {
                        probe.Error = notFound;
                    }
                    else
                    {
                        probe.Refusal = await windows.QaMoveTabToNewWindowAsync(found.Tab.Id, found.Window);
                        probe.Moved = probe.Refusal is null;
                        if (probe.Refusal is { } refusal)
                            probe.Error = $"the move was refused: {refusal}";
                    }
                }
            }
            catch (Exception error)
            {
                probe.Error = error.ToString();
            }

            probe.Ok = probe.Error is null;
            probe.WindowCount = windows.Windows.Count;
            await Task.Run(() => WriteMove(probe));
            return probe.Error;
        }

        // -HistqSelect

        /// <summary>Presses the named tab as a plain left click; the error, else null.</summary>
        private string? Select(WindowManager windows)
        {
            if (Find(windows, _select ?? string.Empty, out string? notFound) is not { } found)
                return notFound;
            Click(found.Window, found.Tab.Id);
            return found.Window.Tabs.SelectedTabId == found.Tab.Id ? null : "the tab was pressed but is not selected";
        }

        /// <summary>
        /// A plain left click on the tab, through the handlers a pointer press runs (TabDragController.OnTabPressed): the
        /// press is held, the shown tabs view picks the tab (<see cref="TabPress.Plain"/>: the multi-selection ends, the
        /// tab is selected and its content swaps in, <see cref="MainWindow.Apply"/>), and the release lets the press go.
        /// No pointer is captured and no drag can start.
        /// </summary>
        private static void Click(MainWindow window, Guid id)
        {
            ITabDragHost host = window.QaTabsHost;
            host.SetPressHeld(true);
            host.Pick(id, TabPress.Plain);
            host.SetPressHeld(false);
        }

        /// <summary>The one tab titled <paramref name="title"/> (ordinal) in the open windows, with its window; null and
        /// <paramref name="error"/> when none or more than one is.</summary>
        private static (MainWindow Window, WindowTabs.Tab Tab)? Find(
            WindowManager windows, string title, out string? error)
        {
            var found = new List<(MainWindow, WindowTabs.Tab)>();
            foreach (MainWindow window in windows.Windows.OrderBy(window => window.Sequence))
            {
                found.AddRange(window.Tabs.Tabs
                    .Where(tab => string.Equals(tab.Title, title, StringComparison.Ordinal))
                    .Select(tab => (window, tab)));
            }

            error = found.Count switch
            {
                1 => null,
                0 => $"no tab is titled \"{title}\"",
                _ => $"{found.Count} tabs are titled \"{title}\"",
            };
            return found.Count == 1 ? found[0] : null;
        }

        // -HistqTabWalk

        /// <summary>The tab model of every window (UI thread; reads the models only).</summary>
        private WalkProbe Walk(WindowManager windows, bool settled, string? failure)
        {
            string? error = failure;
            if (string.IsNullOrEmpty(_walkLabel) || !IsLabel(_walkLabel))
                error ??= $"{TabWalkFlag} needs a label of letters, digits, - and _ (tabwalk-<label>.json)";
            else if (!settled)
                error ??= $"the repo key reads and folder checks were still running after {SettleLimit.TotalSeconds} s";
            // Sorted by their whole JSON: the open order is the activation order, which changes between launches.
            List<WalkWindow> walked = [.. windows.Windows
                .Select(WalkWindow.Of)
                .Select(window => (Window: window, Key: JsonSerializer.Serialize(window, QaFlags.JsonOptions)))
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => entry.Window)];
            return new WalkProbe
            {
                Ok = error is null,
                Error = error,
                ChecksSettled = settled,
                WindowCount = walked.Count,
                Windows = walked,
            };
        }

        private static bool IsLabel(string label) =>
            label.Length <= 40 && !label.StartsWith('-') && label.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

        private string WalkPath =>
            Path.Combine(_probes, string.IsNullOrEmpty(_walkLabel) || !IsLabel(_walkLabel)
                ? "tabwalk.json"
                : $"tabwalk-{_walkLabel}.json");

        // -HistqTabClickProbe

        /// <summary>Clicks the listed tabs in order and measures each switch; the error, else null. Its result stays in
        /// <see cref="_click"/>, written by <see cref="Record"/>.</summary>
        private async Task<string?> ClickAsync(WindowManager windows)
        {
            string[] titles = (_clickList ?? string.Empty)
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            string? error = null;
            MainWindow? window = null;
            var ids = new List<Guid>();
            foreach (string title in titles)
            {
                if (Find(windows, title, out string? notFound) is not { } found)
                {
                    error = notFound;
                    break;
                }

                if (window is not null && window != found.Window)
                {
                    error = $"\"{title}\" is in another window than \"{titles[0]}\": the listed tabs must share one";
                    break;
                }

                window = found.Window;
                ids.Add(found.Tab.Id);
            }

            if (titles.Length == 0)
                error = $"{TabClickFlag} needs a comma-separated list of tab titles";
            if (error is not null || window is null)
                return SetClickError(error ?? "no window");

            TabContentHost content = window.QaContentHost;
            lock (_gate)
            {
                _click.Visits = [.. titles];
                _click.TabPosition = window.TabPosition == TabPosition.Left ? "left" : "top";
                _click.KeptLayouts = WindowTabs.KeptLayouts;
                _click.StartSelected = window.Tabs.SelectedIndex is { } start ? window.Tabs.Tabs[start].Title : null;
                _click.StartMounted = content.QaMountedRepoTitles(window.Tabs);
            }

            // A real click brings its window forward first.
            windows.Show(window);
            await FramesAsync(QuietFrames);
            for (int step = 0; step < ids.Count; step++)
            {
                if (!windows.Windows.Contains(window))
                    return SetClickError("the window closed during the probe");
                Guid id = ids[step];
                if (!window.Tabs.ShownTabs.Contains(id))
                    return SetClickError($"\"{titles[step]}\" is not shown (in a collapsed group, or gone): it cannot be clicked");

                ClickSwitch measured = await MeasureAsync(window, content, id, titles[step], step + 1);
                lock (_gate)
                    _click.Switches.Add(measured);
                if (measured.TimedOut)
                {
                    return SetClickError(
                        $"\"{titles[step]}\" (step {step + 1}) did not show within {SwitchLimit.TotalSeconds} s");
                }

                // The probe measures repo layouts: "Repo not found", Welcome or a failed load would pass as shown.
                if (measured.Content != "repo" || measured.LoadFailed)
                {
                    return SetClickError(measured.LoadFailed
                        ? $"\"{titles[step]}\" (step {step + 1}): its graph load failed"
                        : $"\"{titles[step]}\" (step {step + 1}) shows {measured.Content}, not a repo layout");
                }

                await FramesAsync(QuietFrames);
            }

            lock (_gate)
            {
                _click.MountedLayouts = content.QaMountedLayouts;
                _click.Ok = true;
            }

            return null;
        }

        private string SetClickError(string error)
        {
            lock (_gate)
                _click.Error ??= error;
            return error;
        }

        /// <summary>
        /// Clicks the tab <paramref name="id"/> (<see cref="Click"/>) and counts the frames (distinct
        /// <see cref="RenderingEventArgs.RenderingTime"/>s of CompositionTarget.Rendering, the first after the click being
        /// frame 1) until the tab's view shows it selected and until its content shows: a repo layout visible with its
        /// graph's placeholder gone (rows in, or the load's error), any other content visible. The frames the layout was
        /// visible with its placeholder are counted too. The Rendering handler only reads.
        /// </summary>
        private static async Task<ClickSwitch> MeasureAsync(
            MainWindow window, TabContentHost content, Guid id, string title, int step)
        {
            var result = new ClickSwitch
            {
                Step = step,
                Title = title,
                WasSelected = window.Tabs.SelectedTabId == id,
                WasMounted = content.QaState(id).Kind != "none",
            };
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TimeSpan? previous = null;
            int frames = 0;
            int placeholder = 0;
            int? highlight = null;
            int? shown = null;
            var clock = Stopwatch.StartNew();

            void OnRendering(object? sender, object e)
            {
                try
                {
                    // Rendering can be raised more than once per frame, with the same time.
                    if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                        return;
                    previous = args.RenderingTime;
                    frames++;
                    if (highlight is null && window.QaShowsSelected(id))
                        highlight = frames;
                    if (shown is null)
                    {
                        QaContentState state = content.QaState(id);
                        if (state.Visible && state.Placeholder)
                        {
                            placeholder++;
                        }
                        else if (state.Visible)
                        {
                            shown = frames;
                            result.ClickToShownMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                        }
                    }

                    if (highlight is not null && shown is not null)
                        done.TrySetResult();
                }
                catch (Exception error)
                {
                    done.TrySetException(error);
                }
            }

            CompositionTarget.Rendering += OnRendering;
            try
            {
                Click(window, id);
                // The click's own update: a fresh layout shows its placeholder here, even when its rows are in before
                // the first frame is drawn.
                result.PlaceholderAtClick = content.QaState(id).Placeholder;
                await Task.WhenAny(done.Task, Task.Delay(SwitchLimit));
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
            }

            if (done.Task.IsFaulted)
                throw done.Task.Exception!.InnerException ?? done.Task.Exception;

            QaContentState after = content.QaState(id);
            result.Content = after.Kind;
            result.LoadFailed = after.Failed;
            result.ClickToHighlightFrames = highlight;
            result.ClickToShownFrames = shown;
            result.PlaceholderFrames = placeholder;
            result.Frames = frames;
            result.TimedOut = shown is null || highlight is null;
            result.Selected = window.Tabs.SelectedTabId == id;
            result.MountedLayouts = content.QaMountedLayouts;
            return result;
        }

        /// <summary>Waits for <paramref name="count"/> drawn frames (at most <see cref="FramesLimit"/>).</summary>
        internal static async Task FramesAsync(int count)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TimeSpan? previous = null;
            int frames = 0;

            void OnRendering(object? sender, object e)
            {
                if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                    return;
                previous = args.RenderingTime;
                if (++frames >= count)
                    done.TrySetResult();
            }

            CompositionTarget.Rendering += OnRendering;
            try
            {
                await Task.WhenAny(done.Task, Task.Delay(FramesLimit));
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
            }
        }

        // Probe files.

        /// <summary><see cref="Record"/>, then exits with <paramref name="code"/> (the watchdog, an unhandled exception:
        /// any thread).</summary>
        private void Finish(string error, int code)
        {
            if (Record(error))
                Environment.Exit(code);
        }

        /// <summary>
        /// The run's end: writes the probe files not written yet (a walk or a move that never ran says
        /// <paramref name="error"/>) and tabclick.json; true for the first call only, which then exits. Any thread. A
        /// failed write is only traced: the exit code still tells.
        /// </summary>
        private bool Record(string? error)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return false;
            lock (_gate)
            {
                string reason = error ?? "the run ended before this probe ran";
                if (_walk && !_walkWritten)
                    Write(WalkPath, new WalkProbe { Ok = false, Error = reason });
                if (_move is not null && !_moveWritten)
                    Write(Path.Combine(_probes, "movetab.json"), new MoveProbe { Ok = false, Value = _move, Error = reason });
                if (_clickList is not null)
                {
                    if (error is not null)
                    {
                        _click.Ok = false;
                        _click.Error ??= error;
                    }
                    else if (!_click.Ok)
                    {
                        _click.Error ??= reason;
                    }

                    Write(Path.Combine(_probes, "tabclick.json"), _click);
                }
            }

            return true;
        }

        /// <summary>Writes the walk, unless the run has ended (the watchdog wrote its error). Runs on a worker.</summary>
        private void WriteWalk(WalkProbe walk)
        {
            lock (_gate)
            {
                if (_finished == 1)
                    return;
                Write(WalkPath, walk);
                _walkWritten = true;
            }
        }

        /// <summary>Writes movetab.json, unless the run has ended (the watchdog wrote its error). Runs on a worker.</summary>
        private void WriteMove(MoveProbe move)
        {
            lock (_gate)
            {
                if (_finished == 1)
                    return;
                Write(Path.Combine(_probes, "movetab.json"), move);
                _moveWritten = true;
            }
        }

        private static void Write<T>(string path, T probe)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(probe, QaFlags.JsonOptions));
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(path)} not written: {failure.Message}");
            }
        }

        /// <summary>
        /// tabwalk-&lt;label&gt;.json. <see cref="Windows"/> is the model; it holds nothing that changes from one launch
        /// to the next on its own (no tab or Untitled window ids, no frames, no window order: the windows are sorted by
        /// their own JSON), so a session saved and restored walks the same.
        /// </summary>
        private sealed class WalkProbe
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public bool? ChecksSettled { get; set; }
            public int? WindowCount { get; set; }
            public List<WalkWindow>? Windows { get; set; }
        }

        private sealed class WalkWindow
        {
            /// <summary>The workspace file's identity key; null for an Untitled window.</summary>
            public string? Workspace { get; set; }

            /// <summary>The workspace window's id (from its file); null for an Untitled window, whose id is new each
            /// launch.</summary>
            public Guid? WorkspaceWindowId { get; set; }

            public int? SelectedIndex { get; set; }
            public string? SelectedTitle { get; set; }
            public List<WalkTab> Tabs { get; set; } = [];
            public List<WalkGroup> Groups { get; set; } = [];
            public List<WalkBox> WorktreeBoxes { get; set; } = [];

            /// <summary>The stowed archived tabs, most recently archived first (the popped-out one is in
            /// <see cref="Tabs"/>, <c>popped</c>).</summary>
            public List<WalkSavedTab> Archived { get; set; } = [];

            public List<WalkClosedGroup> ClosedGroups { get; set; } = [];

            public static WalkWindow Of(MainWindow window)
            {
                WindowTabs model = window.Tabs;
                Guid? selected = model.SelectedTabId;
                var walked = new WalkWindow
                {
                    Workspace = window.Workspace?.Key,
                    WorkspaceWindowId = window.Workspace is null ? null : window.WindowId,
                    SelectedIndex = model.SelectedIndex,
                    SelectedTitle = model.SelectedIndex is { } index ? model.Tabs[index].Title : null,
                    Tabs = [.. model.Tabs.Select((tab, index) => new WalkTab
                    {
                        Index = index,
                        Title = tab.Title,
                        Path = tab.Path,
                        Alias = tab.Alias,
                        Emoji = tab.Emoji,
                        IconColor = tab.IconColor,
                        Pinned = tab.Pinned,
                        Popped = tab.Archived,
                        Missing = tab.IsMissing,
                        GroupId = tab.GroupId,
                        RepoKey = tab.RepoKey,
                        Selected = tab.Id == selected,
                    })],
                    Groups = [.. model.ManualGroups.Select(run => new WalkGroup
                    {
                        Id = run.Group.Id,
                        Name = run.Group.Name,
                        Color = run.Group.ColorIndex,
                        Collapsed = run.Group.Collapsed,
                        First = run.First,
                        Last = run.Last,
                    })],
                    WorktreeBoxes = [.. model.WorktreeBoxes.Select(box => new WalkBox
                    {
                        Key = box.Key,
                        First = box.First,
                        Last = box.Last,
                    })],
                    Archived = [.. model.ArchivedTabs.Select(WalkSavedTab.Of)],
                    ClosedGroups = [.. model.ClosedGroups.Select(group => new WalkClosedGroup
                    {
                        Id = group.Id,
                        Name = group.Name,
                        Color = group.Color,
                        Tabs = [.. group.Tabs.Select(WalkSavedTab.Of)],
                    })],
                };
                // Groups in the table with no tab run (none should be) still show, after the runs.
                var runs = walked.Groups.Select(group => group.Id).ToHashSet();
                walked.Groups.AddRange(model.Groups
                    .Where(group => !runs.Contains(group.Id))
                    .OrderBy(group => group.Id)
                    .Select(group => new WalkGroup
                    {
                        Id = group.Id,
                        Name = group.Name,
                        Color = group.ColorIndex,
                        Collapsed = group.Collapsed,
                    }));
                return walked;
            }
        }

        private sealed class WalkTab
        {
            public int Index { get; set; }
            public string Title { get; set; } = string.Empty;
            public string? Path { get; set; }
            public string? Alias { get; set; }
            public string? Emoji { get; set; }
            public int? IconColor { get; set; }
            public bool Pinned { get; set; }

            /// <summary>The archived tab popped out (the last tab).</summary>
            public bool Popped { get; set; }

            /// <summary>Shows "Repo not found".</summary>
            public bool Missing { get; set; }

            public Guid? GroupId { get; set; }
            public string? RepoKey { get; set; }
            public bool Selected { get; set; }
        }

        private sealed class WalkGroup
        {
            public Guid Id { get; set; }
            public string? Name { get; set; }
            public int Color { get; set; }
            public bool Collapsed { get; set; }

            /// <summary>The group's tab run (indices into the window's tabs); null for a group with no run.</summary>
            public int? First { get; set; }

            public int? Last { get; set; }
        }

        private sealed class WalkBox
        {
            public string Key { get; set; } = string.Empty;
            public int First { get; set; }
            public int Last { get; set; }
        }

        private sealed class WalkSavedTab
        {
            public string Title { get; set; } = string.Empty;
            public string? Path { get; set; }
            public string? Alias { get; set; }
            public string? Emoji { get; set; }
            public string? Icon { get; set; }
            public int? IconColor { get; set; }

            public static WalkSavedTab Of(SavedTab tab) => new()
            {
                Title = tab.Title,
                Path = tab.Path,
                Alias = tab.Alias,
                Emoji = tab.Emoji,
                Icon = tab.Icon,
                IconColor = tab.IconColor,
            };
        }

        private sealed class WalkClosedGroup
        {
            public Guid Id { get; set; }
            public string? Name { get; set; }
            public int Color { get; set; }
            public List<WalkSavedTab> Tabs { get; set; } = [];
        }

        /// <summary>movetab.json.</summary>
        private sealed class MoveProbe
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }

            /// <summary>The flag's value as given.</summary>
            public string? Value { get; set; }

            public string? Tab { get; set; }
            public bool Moved { get; set; }

            /// <summary>Why the move was refused (<see cref="WindowManager.MoveRefusal"/>); null when it was not.</summary>
            public string? Refusal { get; set; }

            /// <summary>The open windows after the move (an emptied source window has closed).</summary>
            public int? WindowCount { get; set; }
        }

        /// <summary>tabclick.json.</summary>
        private sealed class ClickProbe
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }

            /// <summary>The titles clicked, in order.</summary>
            public List<string>? Visits { get; set; }

            public string? TabPosition { get; set; }

            /// <summary><see cref="WindowTabs.KeptLayouts"/>.</summary>
            public int? KeptLayouts { get; set; }

            /// <summary>The tab selected before the first click.</summary>
            public string? StartSelected { get; set; }

            /// <summary>The tabs whose repo layout was mounted before the first click.</summary>
            public List<string>? StartMounted { get; set; }

            public List<ClickSwitch> Switches { get; set; } = [];

            /// <summary>The repo layouts mounted in the window after the last switch.</summary>
            public int? MountedLayouts { get; set; }
        }

        private sealed class ClickSwitch
        {
            /// <summary>1 for the first click.</summary>
            public int Step { get; set; }

            public string Title { get; set; } = string.Empty;

            /// <summary>The tab was already selected before the click.</summary>
            public bool WasSelected { get; set; }

            /// <summary>The tab's content was mounted before the click (a kept layout).</summary>
            public bool WasMounted { get; set; }

            /// <summary>"repo", "missing", "welcome" or "none" after the switch.</summary>
            public string Content { get; set; } = string.Empty;

            /// <summary>Frames until the tab's view shows it selected (1: the first frame after the click).</summary>
            public int? ClickToHighlightFrames { get; set; }

            /// <summary>Frames until the tab's content shows (a repo layout without its placeholder).</summary>
            public int? ClickToShownFrames { get; set; }

            /// <summary>Frames drawn with the tab's repo layout visible and its graph placeholder up.</summary>
            public int PlaceholderFrames { get; set; }

            /// <summary>The graph placeholder was up right after the click's update (before any frame).</summary>
            public bool PlaceholderAtClick { get; set; }

            public double? ClickToShownMs { get; set; }

            /// <summary>The frames counted for this switch.</summary>
            public int Frames { get; set; }

            /// <summary>The repo layout shows its load's error instead of the graph.</summary>
            public bool LoadFailed { get; set; }

            public bool Selected { get; set; }
            public bool TimedOut { get; set; }

            /// <summary>The repo layouts mounted in the window after the switch.</summary>
            public int MountedLayouts { get; set; }
        }
    }

    /// <summary>
    /// <c>-HistqRowClickProbe auto|row,row,...|sidebar|sidebar:ref,ref,...</c> (QA builds only; give it a value, or put
    /// it last or before another flag: launch flags are <c>-Name value</c> pairs, so a bare flag before a positional
    /// folder would take the folder as its value): once the launch's windows, folders and workspace flags
    /// are open and the tabs' checks applied, waits (at most 60 s) until the front window's selected tab is a repo
    /// layout whose log is complete, then clicks graph rows one after another through the pointer press's own path
    /// (<see cref="GraphCanvas.PressRow"/>: the focus, then the selection drawn in the same frame): the listed row indices
    /// (0 = the top row; a row off screen is scrolled into view first, not clicked there), or with <c>auto</c> (or no
    /// value) the first 8 commit rows wholly on screen. Each click is measured in CompositionTarget.Rendering frames (the first after the click is
    /// frame 1): <c>clickToHighlightFrames</c> (the frame whose graph draw shows the row selected),
    /// <c>placeholderFrames</c> (frames the detail's placeholder was up), <c>summaryFrames</c> and <c>summaryMs</c> (until
    /// the info card shows the summary), <c>filesMs</c> (until the Files card shows the files, that there are none, or
    /// why they could not be read; null for a row with no Files card, a WIP or worktree row, or when not filled in the
    /// click's time limit; recorded, not part of the criteria), with <c>meetsCriteria</c> (highlight &lt;= 1 frame,
    /// placeholder &lt;= 1 frame, summary &lt;= 300 ms). Written to <c>&lt;stateDir&gt;\Probes\rowclick.json</c> (<c>ok</c>, <c>error</c>, <c>clicks</c>,
    /// <c>allMeetCriteria</c>); then the process quits as File › Exit saves (<see cref="WindowManager.QaQuit"/>) and exits
    /// 0, or 1 when the run failed, or 3 when it is not done in 3 minutes. Use it alone (not with the tab probes, which
    /// exit on their own).
    /// <para>
    /// Sidebar mode, <c>sidebar</c> or <c>sidebar:ref,ref,...</c>: once the sidebar has the refs too, clicks sidebar ref
    /// rows one after another through the row's own click path (<see cref="SidebarView.Click"/>, which a pointer's or the
    /// keyboard's ItemClick calls: the row selected, then the layout's reveal), after showing the row's tab and opening
    /// its card when needed (not measured). The refs are short names (<c>main</c>, <c>origin/main</c>, <c>v1.0</c>; a
    /// local branch first, then a remote branch, then a tag of that name) or full ref names (<c>refs/tags/v1.0</c>);
    /// without a list, the Local, Remote and Tags cards' ref rows in that order (never a folder row of their folder tree),
    /// one per graph row, at most 8; a row inside a collapsed folder is clicked after that folder is opened. Each click is
    /// measured as above against the graph row the click reveals (the same resolution as the layout's: the checked-out
    /// branch's WIP row when it has changes, another worktree's row, else the commit), and each click also records
    /// <c>ref</c> (the full ref name). Here <c>meetsCriteria</c> is <c>clickToHighlightFrames</c> &lt;= 1 only (the graph
    /// draws the ref's row selected in the first frame); the placeholder and summary fields are recorded as well.
    /// rowclick.json then also has <c>mode</c> ("sidebar"; "graph" otherwise) and <c>refs</c> (the refs clicked).
    /// </para>
    /// <para>
    /// Files mode, <c>files</c>: once the selected row's Files card shows its files (a commit or a stash; the first data
    /// selects HEAD in a clean worktree), clicks its file rows one after another (at most 8, never a folder row) through
    /// the row's own click path (<see cref="FileListView"/>'s ItemClick: the row selected, then the session's open file,
    /// whose handler shows the diff in the graph's place). Each click records <c>item</c> ("File:&lt;path&gt;"),
    /// <c>clickToHighlightFrames</c> (the frame the file list shows the row selected), <c>placeholderFrames</c> (here: the
    /// frame the diff first shows this file's placeholder, or already its lines or notice: 1 = the first frame after the
    /// click, the UI rule's "placeholder in the same frame"; a git read can never end within a frame, so the frames the
    /// placeholder stays up are <c>placeholderShownFrames</c>, recorded only), <c>contentFrames</c> and <c>contentMs</c>
    /// (until the diff shows the file's lines or its notice), with <c>meetsCriteria</c> (highlight &lt;= 1 frame,
    /// placeholderFrames &lt;= 1). rowclick.json then has <c>mode</c> "files".
    /// </para>
    /// </summary>
    internal sealed class QaRowClickProbe
    {
        private const string Flag = "-HistqRowClickProbe";

        /// <summary>The rows clicked without a list: the first commit rows on screen.</summary>
        private const int DefaultClicks = 8;

        /// <summary>Frames waited before the first click and after each one.</summary>
        private const int QuietFrames = 10;

        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan ClickLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);

        private const string SidebarMode = "sidebar";
        private const string FilesMode = "files";

        private readonly Lock _gate = new();
        private readonly string _rows;

        /// <summary>Sidebar mode: <see cref="_rows"/> then lists refs.</summary>
        private readonly bool _sidebar;

        /// <summary>Files mode: the selected commit's file rows are clicked.</summary>
        private readonly bool _files;
        private readonly RowClickResult _result = new();
        private string _path = string.Empty;
        private int _finished;

        private QaRowClickProbe(string rows, bool sidebar, bool files = false)
        {
            _rows = rows;
            _sidebar = sidebar;
            _files = files;
            _result.Mode = sidebar ? SidebarMode : files ? FilesMode : "graph";
        }

        /// <summary>The probe when <paramref name="arguments"/> hold the flag (its value optional); else null.</summary>
        public static QaRowClickProbe? Read(IReadOnlyList<string> arguments)
        {
            int at = arguments.ToList().IndexOf(Flag);
            if (at < 0)
                return null;
            string value = at + 1 < arguments.Count && !arguments[at + 1].StartsWith('-') ? arguments[at + 1].Trim() : "";
            if (value.StartsWith(SidebarMode, StringComparison.OrdinalIgnoreCase)
                && (value.Length == SidebarMode.Length || value[SidebarMode.Length] == ':'))
            {
                return new QaRowClickProbe(value.Length > SidebarMode.Length ? value[(SidebarMode.Length + 1)..] : "", true);
            }

            if (string.Equals(value, FilesMode, StringComparison.OrdinalIgnoreCase))
                return new QaRowClickProbe("", false, files: true);

            return new QaRowClickProbe(string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase) ? "" : value, false);
        }

        /// <summary>Runs the probe once <paramref name="ready"/> (never faulting) ends. Call it on the UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _path = Path.Combine(paths.Root, "Probes", "rowclick.json");
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.ToString(), 1);
            _ = RunAsync(windows, ready);
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                failure = await ClickAsync(windows);
            }
            catch (Exception error)
            {
                failure = error.ToString();
            }

            windows.QaQuit();
            if (await Task.Run(() => Record(failure)))
                Environment.Exit(failure is null ? 0 : 1);
        }

        /// <summary>Clicks the rows and measures each click; the error, else null.</summary>
        private async Task<string?> ClickAsync(WindowManager windows)
        {
            var clock = Stopwatch.StartNew();
            RepoLayoutView? layout = null;
            while (clock.Elapsed < LoadLimit)
            {
                if (windows.Windows.Count > 0 && windows.Windows[0] is { } window
                    && window.QaContentHost.QaShownLayout(window.Tabs) is { } shown
                    && (shown.QaLoadFailed || shown.QaGraph.Data?.Snapshot.IsComplete == true))
                {
                    layout = shown;
                    lock (_gate)
                        _result.Tab = window.Tabs.SelectedIndex is { } index ? window.Tabs.Tabs[index].Title : null;
                    break;
                }

                await Task.Delay(100);
            }

            if (layout is null)
                return $"no repo tab with a complete log was shown within {LoadLimit.TotalSeconds} s";
            if (layout.QaLoadFailed)
                return "the repo tab's graph load failed";

            GraphView graph = layout.QaGraph;
            GraphCanvas canvas = graph.Canvas;
            if (_sidebar)
                return await SidebarClickAsync(layout, graph);
            if (_files)
                return await FilesClickAsync(layout);
            await QaTabProbes.FramesAsync(QuietFrames);
            List<long> rows;
            if (_rows.Length > 0)
            {
                rows = [];
                foreach (string part in _rows.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!long.TryParse(part, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long row)
                        || row >= canvas.RowCount)
                    {
                        return $"{Flag}: \"{part}\" is not a row of the graph (0 to {canvas.RowCount - 1})";
                    }

                    rows.Add(row);
                }
            }
            else
            {
                rows = [];
                for (long row = canvas.FirstVisibleRow; row >= 0 && row <= canvas.LastVisibleRow && rows.Count < DefaultClicks; row++)
                {
                    if (graph.ItemAt(row) is { Kind: GraphItemKind.Commit } && canvas.TopOfRow(row) >= 0
                        && canvas.TopOfRow(row) + canvas.RowHeight <= canvas.ViewportHeight)
                    {
                        rows.Add(row);
                    }
                }
            }

            if (rows.Count == 0)
                return "no commit row on screen to click";
            lock (_gate)
                _result.Rows = [.. rows];

            for (int step = 0; step < rows.Count; step++)
            {
                long row = rows[step];
                if (canvas.TopOfRow(row) < 0 || canvas.TopOfRow(row) + canvas.RowHeight > canvas.ViewportHeight)
                {
                    canvas.ScrollIntoView(row);
                    await QaTabProbes.FramesAsync(QuietFrames);
                }

                RowClick click = await MeasureAsync(layout, graph, row, step + 1, () => canvas.PressRow(row), false);
                lock (_gate)
                    _result.Clicks.Add(click);
                if (click.TimedOut)
                    return $"row {row} (step {step + 1}): the selection or the summary did not show within {ClickLimit.TotalSeconds} s";
                await QaTabProbes.FramesAsync(QuietFrames);
            }

            lock (_gate)
            {
                _result.AllMeetCriteria = _result.Clicks.All(click => click.MeetsCriteria);
                _result.Ok = true;
            }

            return null;
        }

        /// <summary>
        /// Clicks the sidebar's refs (sidebar mode) and measures each click against the graph row it reveals; the error,
        /// else null.
        /// </summary>
        private async Task<string?> SidebarClickAsync(RepoLayoutView layout, GraphView graph)
        {
            SidebarView sidebar = layout.QaSidebar;
            var clock = Stopwatch.StartNew();
            while (!sidebar.QaHasRefs && clock.Elapsed < LoadLimit)
                await Task.Delay(100);
            if (!sidebar.QaHasRefs)
                return $"the sidebar had no refs within {LoadLimit.TotalSeconds} s";
            await QaTabProbes.FramesAsync(QuietFrames);

            var rows = new List<SidebarRow>();
            if (_rows.Length > 0)
            {
                foreach (string name in _rows.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (sidebar.QaFind(name) is not { } found)
                        return $"{Flag}: \"{name}\" is not a local branch, remote branch or tag in the sidebar";
                    rows.Add(found);
                }
            }
            else
            {
                // One click per graph row: refs on the same commit (main and origin/main) reveal the same row.
                var targets = new HashSet<long>();
                foreach (SidebarRow row in sidebar.QaRefRows())
                {
                    if (rows.Count >= DefaultClicks)
                        break;
                    if (layout.QaTargetRow(row) is >= 0 and var target && targets.Add(target))
                        rows.Add(row);
                }
            }

            if (rows.Count == 0)
                return "no sidebar ref with a graph row to click";
            lock (_gate)
                _result.Refs = [.. rows.Select(row => row.Key)];

            var revealed = new List<long>();
            for (int step = 0; step < rows.Count; step++)
            {
                SidebarRow row = rows[step];
                if (sidebar.QaPrepare(row))
                    await QaTabProbes.FramesAsync(QuietFrames);
                long target = layout.QaTargetRow(row);
                if (target < 0)
                    return $"{row.Key} (step {step + 1}): its commit has no row in the graph";
                revealed.Add(target);
                lock (_gate)
                    _result.Rows = [.. revealed];

                RowClick click = await MeasureAsync(layout, graph, target, step + 1, () => sidebar.Click(row), true);
                click.Ref = row.Key;
                lock (_gate)
                    _result.Clicks.Add(click);
                if (click.TimedOut)
                    return $"{row.Key} (step {step + 1}): the graph row {target} or the summary did not show within {ClickLimit.TotalSeconds} s";
                await QaTabProbes.FramesAsync(QuietFrames);
            }

            lock (_gate)
            {
                _result.AllMeetCriteria = _result.Clicks.All(click => click.MeetsCriteria);
                _result.Ok = true;
            }

            return null;
        }

        /// <summary>Clicks the selected row's file rows (files mode) and measures each click against the diff it opens;
        /// the error, else null.</summary>
        private async Task<string?> FilesClickAsync(RepoLayoutView layout)
        {
            CommitDetailPanel detail = layout.QaDetail;
            var clock = Stopwatch.StartNew();
            while (!(detail.QaFilesExpected && detail.QaShowsFiles) && clock.Elapsed < LoadLimit)
                await Task.Delay(100);
            if (!(detail.QaFilesExpected && detail.QaShowsFiles))
                return $"the selected row showed no files within {LoadLimit.TotalSeconds} s (select a commit with files)";
            await QaTabProbes.FramesAsync(QuietFrames);

            FileListView list = detail.QaFilesCard.QaList;
            List<FileListRow> rows = [.. list.QaFileRows().Take(DefaultClicks)];
            if (rows.Count == 0)
                return "the selected row's Files card has no file row to click";
            lock (_gate)
                _result.Files = [.. rows.Select(row => row.Path)];

            for (int step = 0; step < rows.Count; step++)
            {
                RowClick click = await MeasureFileAsync(layout, list, rows[step], step + 1);
                lock (_gate)
                    _result.Clicks.Add(click);
                if (click.TimedOut)
                    return $"{rows[step].Path} (step {step + 1}): the row's selection or the diff did not show within {ClickLimit.TotalSeconds} s";
                await QaTabProbes.FramesAsync(QuietFrames);
            }

            lock (_gate)
            {
                _result.AllMeetCriteria = _result.Clicks.All(click => click.MeetsCriteria);
                _result.Ok = true;
            }

            return null;
        }

        /// <summary>
        /// Clicks <paramref name="row"/> through its click path and counts the frames until the file list shows it
        /// selected, until the diff shows the file's placeholder (or already its content) and until it shows the file's
        /// lines or notice. The handler only reads.
        /// </summary>
        private static async Task<RowClick> MeasureFileAsync(
            RepoLayoutView layout, FileListView list, FileListRow row, int step)
        {
            FileChange file = row.File!;
            var result = new RowClick { Step = step, Row = step - 1, Item = "File:" + row.Path };
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TimeSpan? previous = null;
            int frames = 0;
            int shownFrames = 0;
            int? highlight = null;
            int? placeholder = null;
            int? content = null;
            var clock = new Stopwatch();

            bool ForThisFile(DiffView diff) => diff.Target is { } target && target.File == file;

            void OnRendering(object? sender, object e)
            {
                try
                {
                    if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                        return;
                    previous = args.RenderingTime;
                    frames++;
                    if (highlight is null && list.QaShowsSelected(row))
                        highlight = frames;
                    if (layout.QaDiff is { } diff && layout.QaDiffOpen && ForThisFile(diff))
                    {
                        bool showsContent = diff.QaShowsContent;
                        if (placeholder is null && (diff.QaShowsPlaceholder || showsContent))
                            placeholder = frames;
                        if (diff.QaShowsPlaceholder)
                            shownFrames++;
                        if (content is null && showsContent)
                        {
                            content = frames;
                            result.ContentMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                        }
                    }

                    if (highlight is not null && content is not null)
                        done.TrySetResult();
                }
                catch (Exception error)
                {
                    done.TrySetException(error);
                }
            }

            CompositionTarget.Rendering += OnRendering;
            try
            {
                clock.Start();
                list.QaClick(row);
                result.PlaceholderAtClick = layout.QaDiff?.QaShowsPlaceholder == true;
                await Task.WhenAny(done.Task, Task.Delay(ClickLimit));
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
            }

            if (done.Task.IsFaulted)
                throw done.Task.Exception!.InnerException ?? done.Task.Exception;

            result.ClickToHighlightFrames = highlight;
            result.PlaceholderFrames = placeholder ?? 0;
            result.PlaceholderShownFrames = shownFrames;
            result.ContentFrames = content;
            result.Frames = frames;
            result.Selected = list.QaShowsSelected(row);
            result.TimedOut = highlight is null || content is null;
            result.MeetsCriteria = !result.TimedOut && highlight <= 1 && placeholder is <= 1;
            return result;
        }

        /// <summary>
        /// Clicks (<paramref name="press"/>: a graph row's pointer press, a sidebar row's click) and counts the frames
        /// until the graph has drawn <paramref name="row"/> selected and until the detail shows its summary, and the
        /// frames its placeholder was up. The handlers only read. <paramref name="highlightOnly"/>: the criteria are the
        /// highlight's only (sidebar mode).
        /// </summary>
        private static async Task<RowClick> MeasureAsync(
            RepoLayoutView layout, GraphView graph, long row, int step, Action press, bool highlightOnly)
        {
            GraphCanvas canvas = graph.Canvas;
            CommitSummaryView summary = layout.QaSummary;
            CommitDetailPanel detail = layout.QaDetail;
            var result = new RowClick
            {
                Step = step,
                Row = row,
                Item = graph.ItemAt(row) is { } item ? $"{item.Kind}:{item.Id}" : null,
                WasSelected = canvas.SelectedRow == row,
            };
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TimeSpan? previous = null;
            int frames = 0;
            int placeholder = 0;
            int? highlight = null;
            int? shown = null;
            bool filesDone = false;
            var clock = new Stopwatch();

            // The click's row has a Files card (a commit or a stash) and it is not filled yet: the click waits for it
            // too (still within ClickLimit), but its time is not part of the criteria.
            bool Done() => highlight is not null && shown is not null && (filesDone || !detail.QaFilesExpected);

            void OnDrawn(object? sender, GraphDrawInfo info)
            {
                if (highlight is null && info.SelectedRow == row)
                    highlight = Math.Max(1, frames);
                if (Done())
                    done.TrySetResult();
            }

            void OnRendering(object? sender, object e)
            {
                try
                {
                    // Rendering can be raised more than once per frame, with the same time.
                    if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                        return;
                    previous = args.RenderingTime;
                    frames++;
                    // An already selected row is not drawn again: its highlight is the state. Its detail is not
                    // reloaded either: the summary already shows, so its placeholder frames are measured as 0.
                    if (highlight is null && result.WasSelected && canvas.SelectedRow == row)
                        highlight = frames;
                    if (shown is null)
                    {
                        if (summary.QaShowsSummary)
                        {
                            shown = frames;
                            result.SummaryMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                        }
                        else if (summary.QaShowsPlaceholder)
                        {
                            placeholder++;
                        }
                    }

                    if (!filesDone && detail.QaFilesExpected && detail.QaShowsFiles)
                    {
                        filesDone = true;
                        result.FilesMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                    }

                    if (Done())
                        done.TrySetResult();
                }
                catch (Exception error)
                {
                    done.TrySetException(error);
                }
            }

            CompositionTarget.Rendering += OnRendering;
            canvas.DrawCompleted += OnDrawn;
            try
            {
                clock.Start();
                press();
                result.PlaceholderAtClick = summary.QaShowsPlaceholder;
                await Task.WhenAny(done.Task, Task.Delay(ClickLimit));
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
                canvas.DrawCompleted -= OnDrawn;
            }

            if (done.Task.IsFaulted)
                throw done.Task.Exception!.InnerException ?? done.Task.Exception;

            result.ClickToHighlightFrames = highlight;
            result.PlaceholderFrames = placeholder;
            result.SummaryFrames = shown;
            result.Frames = frames;
            result.Selected = canvas.SelectedRow == row;
            result.TimedOut = highlight is null || shown is null;
            result.MeetsCriteria = !result.TimedOut && highlight <= 1
                && (highlightOnly || (placeholder <= 1 && result.SummaryMs <= 300));
            return result;
        }

        private void Finish(string error, int code)
        {
            if (Record(error))
                Environment.Exit(code);
        }

        /// <summary>Writes rowclick.json once (the first call, which then exits). Any thread.</summary>
        private bool Record(string? error)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return false;
            lock (_gate)
            {
                if (error is not null)
                {
                    _result.Ok = false;
                    _result.Error ??= error;
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                    File.WriteAllText(_path, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
                catch (Exception failure)
                {
                    Trace.WriteLine($"Histq: rowclick.json not written: {failure.Message}");
                }
            }

            return true;
        }

        /// <summary>rowclick.json.</summary>
        private sealed class RowClickResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }

            /// <summary>"graph", or "sidebar" (sidebar ref clicks).</summary>
            public string? Mode { get; set; }

            /// <summary>The selected tab's title.</summary>
            public string? Tab { get; set; }

            /// <summary>The rows clicked, in order (sidebar mode: the graph rows the clicks revealed).</summary>
            public List<long>? Rows { get; set; }

            /// <summary>Sidebar mode: the refs clicked, in order (full ref names).</summary>
            public List<string>? Refs { get; set; }

            /// <summary>Files mode: the files clicked, in order (root-relative paths).</summary>
            public List<string>? Files { get; set; }

            public List<RowClick> Clicks { get; set; } = [];

            /// <summary>Every click met the plan's criteria; null when the run did not end.</summary>
            public bool? AllMeetCriteria { get; set; }
        }

        private sealed class RowClick
        {
            /// <summary>1 for the first click.</summary>
            public int Step { get; set; }

            public long Row { get; set; }

            /// <summary>The row's item: "Commit:&lt;sha&gt;", "Stash:&lt;sha&gt;", "Wip:wip", "Worktree:&lt;path&gt;".</summary>
            public string? Item { get; set; }

            /// <summary>Sidebar mode: the ref clicked (full ref name).</summary>
            public string? Ref { get; set; }

            /// <summary>The row was already selected before the click.</summary>
            public bool WasSelected { get; set; }

            /// <summary>The frame whose graph draw first showed the row selected (1: the first after the click).</summary>
            public int? ClickToHighlightFrames { get; set; }

            /// <summary>The detail's placeholder was up right after the click's own update (before any frame).</summary>
            public bool PlaceholderAtClick { get; set; }

            /// <summary>Frames drawn with the detail's placeholder up.</summary>
            public int PlaceholderFrames { get; set; }

            /// <summary>The frame the summary first showed in.</summary>
            public int? SummaryFrames { get; set; }

            /// <summary>From the click to the frame the summary showed in.</summary>
            public double? SummaryMs { get; set; }

            /// <summary>From the click to the frame the Files card showed the files in; null for a row with no Files
            /// card, or not filled within the click's limit.</summary>
            public double? FilesMs { get; set; }

            /// <summary>Files mode: frames drawn with the diff's placeholder up (recorded, not a criterion).</summary>
            public int? PlaceholderShownFrames { get; set; }

            /// <summary>Files mode: the frame, and the time from the click, the diff first showed the file's lines or
            /// its notice in.</summary>
            public int? ContentFrames { get; set; }

            public double? ContentMs { get; set; }

            public int Frames { get; set; }
            public bool Selected { get; set; }
            public bool TimedOut { get; set; }

            /// <summary>clickToHighlightFrames &lt;= 1, placeholderFrames &lt;= 1, summaryMs &lt;= 300; sidebar mode:
            /// clickToHighlightFrames &lt;= 1 only; files mode: clickToHighlightFrames &lt;= 1 and placeholderFrames &lt;= 1
            /// (the frame the diff's placeholder first showed in).</summary>
            public bool MeetsCriteria { get; set; }
        }
    }

    /// <summary>
    /// The repo tab flags (QA builds only), on the front window's shown repo tab (the <c>-HistqOpen</c> folder's). Every
    /// flag takes a value (launch flags are <c>-Name value</c> pairs: a bare flag before a positional folder would take
    /// the folder as its value):
    /// <list type="bullet">
    /// <item><c>-HistqFind "&lt;query&gt;[;next|prev…]"</c>: once the log is complete, the graph search opens as Ctrl+F
    /// does with that query, then each step runs 300 ms apart (for screenshots; the app stays up unless a probe below
    /// runs). With <c>-HistqOpenFile</c> it runs once the file's diff shows, and Ctrl+F's bar there is the file's find
    /// in file.</item>
    /// <item><c>-HistqShowHidden YES</c>: the Local, Remote and Tags cards list their hidden rows, as their eye buttons
    /// do (as the Mac's flag; the graph's view is unchanged).</item>
    /// <item><c>-HistqAuthorFilter &lt;email&gt;</c>: once the log is complete (after <c>-HistqFind</c>), the graph is
    /// filtered by the author of the first loaded commit with that email (trimmed, any case) as Filter by This Author
    /// does: <c>Probes\author-filter.json</c>: <c>email</c> and <c>name</c> (that commit's, raw), <c>redrawMs</c> (the
    /// filter set to the first draw with its rows marked), <c>claims</c> (the branch claims came within 30 s: without
    /// them no branch fades), then, 10 frames later, <c>rows</c>, <c>dimmed</c> and <c>faded</c> (the shown rows drawn
    /// so). The app stays up unless a probe below runs.</item>
    /// <item><c>-HistqFocusLine &lt;hash&gt;</c> (or a rev as <c>-HistqOpenFile</c> takes it): then the branch line
    /// through that commit is focused as a press on its armed line focuses it: <c>Probes\focus-line.json</c>:
    /// <c>hash</c>, <c>lineCommits</c>, <c>redrawMs</c> (to the first draw with the line focused), <c>rows</c>,
    /// <c>dimmed</c> and <c>faded</c> as above. The app stays up unless a probe below runs.</item>
    /// <item><c>-HistqLoadProbe YES</c>: <c>Probes\load.json</c>: <c>firstRowsMs</c> (process start to the first draw
    /// with rows), <c>fullLoadMs</c> (to the first draw of the complete log), <c>commits</c>, <c>rows</c>,
    /// <c>dataBeforeHook</c> (the graph had its rows when the probe hooked it on the first frame its layout existed: a
    /// draw before that frame, if any, is missed and the times are late), and the breakdown, each in ms
    /// from process start (<see cref="QaTimeline"/>; null when the step did not happen): <c>onLaunchedMs</c>,
    /// <c>windowFirstFrameMs</c>, <c>sessionStartMs</c>, <c>gitResolvedMs</c>, <c>readEnvMs</c>, <c>loaderEnvMs</c>,
    /// <c>stashesMs</c>, <c>logSpawnMs</c>, <c>firstPageParsedMs</c>, <c>statusMs</c>, <c>firstPagePostedMs</c>.</item>
    /// <item><c>-HistqRowsProbe &lt;n&gt;|auto</c> (auto: 50): <c>Probes\rows.json</c>: the complete log's first n
    /// commits (no WIP or stash row) as <c>hash</c>, <c>parents</c> (in order) and <c>refs</c> (sorted full ref names at
    /// the commit: local and remote branches, tags at their peeled commit, <c>HEAD</c> when detached there), what
    /// <c>windows/scripts/qa-data.sh check-rows</c> compares with git log.</item>
    /// <item><c>-HistqScrollProbe &lt;seconds&gt;</c> (without <c>-HistqSpikeLog</c>; <c>-HistqScrollPacing
    /// draw|rendering</c>, default draw): the spike's scroll probe on the repo graph (<see
    /// cref="SpikeHarness.RepoScrollProbeAsync"/>), from its top: <c>Probes\scroll.json</c> in spike.json's fields,
    /// checked by <c>qa-data.sh check-scroll</c> (median 17.5, p95 33.4, max 100, draw p95 8 ms).</item>
    /// <item><c>-HistqOpenFile &lt;rev&gt;:&lt;path&gt;</c>: once the log is complete, selects the commit
    /// <c>&lt;rev&gt;</c> names (<c>HEAD</c>, a local branch, a tag, or a commit's hash or its unique prefix of at least 4
    /// characters, among the loaded commits) as a click selects its row, reads its files and opens
    /// <c>&lt;path&gt;</c> (root-relative, as the Files card lists it) as a click on its file row does, then waits (at most
    /// 5 minutes) until the diff shows its lines, its image's versions or its notice. Alone (without a probe below), the
    /// file opens all the same and the app then stays up (interactive Split, Full file, wrap, image and find checks).</item>
    /// <item><c>-HistqDiffScrollProbe &lt;seconds&gt;</c> (with <c>-HistqOpenFile</c>; <c>-HistqScrollPacing</c> as
    /// above): the same scroll probe on the open file's lines (<see cref="SpikeHarness.DiffScrollProbeAsync"/>), from
    /// their top: <c>Probes\diffscroll.json</c> in scroll.json's fields (<c>parsedCommits</c> the diff's rows,
    /// <c>rowHeight</c> its line height), checked by <c>qa-data.sh check-scroll</c>.</item>
    /// <item><c>-HistqWatchProbe YES</c>: once the repo is watched, the app runs <c>git commit --allow-empty
    /// --no-verify -m &lt;marker&gt;</c> in it (GitRunner, the process job, the base environment with a QA identity:
    /// a write, QA only), with the graph at its top: <c>Probes\watch.json</c>: <c>commitMs</c> (the git run),
    /// <c>appearMs</c> (from git's exit to the first draw showing the new commit's row; 0 when drawn first),
    /// <c>meetsCriteria</c> (appearMs &lt;= 1000).</item>
    /// <item><c>-HistqStageFileProbe &lt;path&gt;</c> (a write, QA only: run it in a fresh copy of a write fixture such
    /// as fx-wip): once the log is complete, selects the WIP row as a click does, then stages the Unstaged card's
    /// <c>&lt;path&gt;</c> (root-relative) through its Stage File button's own call: <c>Probes\stagefile.json</c>:
    /// <c>movedAtClick</c> (the panel drew the file in Staged in the click's call), <c>rowMovedFrames</c>
    /// (CompositionTarget.Rendering frames from the click until the drawn Staged card lists it and Unstaged no longer
    /// does; the first frame is 1), <c>writeDoneMs</c> (the click to the write's end), <c>writeSucceeded</c>,
    /// <c>statusMs</c> (the click to the refreshed status listing the file staged), <c>meetsCriteria</c>
    /// (rowMovedFrames &lt;= 1 and the status lists it staged).</item>
    /// <item><c>-HistqStageLineProbe &lt;path&gt;:&lt;line&gt;</c> (a write, QA only: run it alone in a fresh copy of a
    /// write fixture such as fx-wip): once the log is complete, selects the WIP row as a click does, opens the Unstaged
    /// card's <c>&lt;path&gt;</c> (root-relative; split at the last colon) as a click on its row does, waits for its
    /// unstaged diff, selects the added line whose new-file number is <c>&lt;line&gt;</c> as a click on it does, then
    /// presses its hunk's "Stage 1 Line" button through the button's own call (the diff view's apply, the session's
    /// line write): <c>Probes\stageline.json</c>: <c>text</c> (the line, raw), <c>applyingAtClick</c> (the buttons
    /// went busy in the click's call), <c>writeDoneMs</c> (the click to the write's end), <c>writeError</c> (the
    /// session's failure toast, null when the write succeeded), <c>diffReloaded</c> and
    /// <c>reloadMs</c> (the click to the diff read again after the write being shown, its buttons back),
    /// <c>lineLeftUnstaged</c> (the reloaded diff no longer has that line as an added line), <c>cachedChanges</c> (the
    /// added and removed lines of <c>git diff --cached -- &lt;path&gt;</c> afterwards), <c>ok</c> (the write ended
    /// without a failure and the diff reloaded without the line), <c>meetsCriteria</c> (ok and <c>cachedChanges</c> is
    /// exactly <c>+&lt;text&gt;</c>). The probe works in the diff mode shown (Diff, Split or Full file, as last picked).</item>
    /// <item><c>-HistqToolWalk &lt;tool&gt;[,&lt;runs&gt;]</c> (the Mac's flag, RepoSession.runToolWalk at 52c12c9; the
    /// tool <c>history:&lt;path&gt;</c>, <c>history-follow:&lt;path&gt;</c> (Follow renames on), <c>blame:&lt;path&gt;</c>
    /// (root-relative, at HEAD for a history, the working tree for a blame) or <c>reflog</c>; runs 3 by default, after
    /// the last comma): once the log is complete, 500 ms later, the tool opens as its menu item opens it
    /// (<see cref="RepoTabSession.SelectTool"/>), is timed, closes as its close button closes it, 300 ms apart, each run:
    /// <c>Probes\tool-walk.json</c>: <c>spec</c>, <c>measure</c> ("view"), <c>runs</c> (<c>firstRowsMs</c>,
    /// <c>doneMs</c>, a blame's <c>chunksDoneMs</c>, <c>rows</c>) and <c>medianFirstRowsMs</c>, checked by
    /// <c>qa-data.sh check-tool</c>. <c>firstRowsMs</c> is from the select's call to the first frame
    /// (CompositionTarget.Rendering) whose tool view has its first row laid out with an entry (a history, the reflog),
    /// or, for a blame, to the end of its view's first draw with text rows (<see cref="BlameView.FirstRowsDrawn"/>);
    /// <c>doneMs</c> to the state's end (a history, a blame) or to the reflog's first rows; <c>chunksDoneMs</c> (a blame)
    /// to its state's end too, every batch applied; <c>rows</c> the entries (a blame's lines). A failed or refused tool,
    /// or none with entries, fails the run.</item>
    /// <item><c>-HistqEditorRun &lt;path&gt;:&lt;step&gt;[;&lt;step&gt;…]</c> (the Mac's flag, runLaunchEditor at
    /// 52c12c9, with the steps this phase supports): once the log is complete, the working tree file
    /// <c>&lt;path&gt;</c> (root-relative; split at the first colon) opens in the editor as Edit File opens it
    /// (<see cref="RepoTabSession.OpenEditorFor"/>, a clean or untracked file too); once its text shows and the load's
    /// colours are applied, the steps run in order (blank ones skipped): <c>insert@&lt;line&gt;:&lt;text&gt;</c> (the
    /// caret at the start of 1-based line <c>&lt;line&gt;</c>, scrolled into view, then 10 frames later the text typed
    /// as a key types it), <c>delete@&lt;line&gt;</c> (the same, then the character after the caret deleted as Delete
    /// does), <c>undo</c> (Ctrl+Z's undo), <c>state</c> (the text read back from the control), <c>colours</c> (waits
    /// until the last edit's colours are applied; at once when they are), <c>save</c> and <c>keepmine</c> (Save and the
    /// disk notice's Keep Mine, awaited until the editor saves no more), <c>reload</c> (the notice's Reload, until the
    /// new load's text shows), <c>diskchange</c>, <c>wait-file &lt;ms&gt;</c> (until the editor has a disk notice or
    /// a load newer than the last save, keepmine, reload, undo, key or wait-file step left, a reload during a sleep
    /// too),
    /// <c>wait-refresh &lt;ms&gt;</c> (a status refresh asked for, until a status read is applied; its disk check reads
    /// the file on after it, so wait-file follows) and <c>sleep &lt;ms&gt;</c> (the VM changes the file between steps
    /// meanwhile), <c>answer:&lt;save|dontsave|cancel&gt;</c> (the next leave prompt's answer, given without showing
    /// it; queued before its leave step) and <c>leave:&lt;target&gt;</c> (a way out of the edited file as a click
    /// takes it: <c>file:&lt;path&gt;</c> opens the WIP row's file at that path, <c>tool:history</c> the edited file's
    /// File History, <c>esc</c> closes the diff as Esc does; awaited until its prompt's answer is applied, a save
    /// included; an answer it did not use is dropped). A key step waits for the colours of the edit before it, then
    /// for its own. After a leave step only answer and leave steps may follow unless the editor stayed.
    /// <c>Probes\editor-run.json</c>: <c>path</c>,
    /// <c>openToTextMs</c> (from the open's call to the first CompositionTarget.Rendering frame with the editor's text
    /// control holding the loaded text; not its colours), then <c>steps</c>, each with <c>step</c>; a key step with
    /// <c>keyToPaintMs</c> (the key to the next Rendering frame), <c>keyToColoursMs</c> (the key to the colours of its
    /// edit applied on the visible lines, after the editor's 150 ms pause), <c>undoDepthAtKey</c> (the undo depth on
    /// that frame) and <c>undoDepth</c> (once coloured); <c>state</c> with <c>undoDepth</c> and <c>canUndo</c> (read
    /// after the text), <c>length</c> and <c>sha256</c> of the text encoded by the loaded file's codec (its BOM and line ending)
    /// and <c>bytesEqualDisk</c> (those bytes equal the file's on disk now; false when it is gone); <c>save</c> and
    /// <c>keepmine</c> with <c>saved</c> (<c>refused</c> true when not), <c>length</c> and <c>sha256</c> of the file on
    /// disk (none when it is gone) and <c>bytesEqualDisk</c> (the text encoded equals it); <c>wait-file</c> with
    /// <c>reloaded</c>; those, <c>reload</c> and <c>diskchange</c> with <c>diskChange</c> (Modified, Deleted; none
    /// without a notice) and <c>dirty</c>; <c>leave</c> with <c>prompted</c>, <c>answer</c> (the answer given, none
    /// without a prompt), <c>editorStillOpen</c>, <c>dirty</c> and <c>diskChange</c> (none without an editor),
    /// <c>shownFile</c> (the open file's path; none for the graph or a tool) and <c>tool</c> (History, Blame, Reflog;
    /// none). A file the editor refuses (the read's or
    /// the read-back check's notice) writes <c>refused</c> (its kind) and <c>message</c>, runs no step and is
    /// <c>ok</c>: a refusal is an outcome the gate reads. Every wait is bounded; a timeout or an unknown step fails the
    /// run.</item>
    /// <item><c>-HistqOpRun &lt;step&gt;[;&lt;step&gt;…]</c> (a write, QA only: run it alone in a fresh copy of a write
    /// fixture such as fx-wip or fx-stash; the Mac's <c>-HistqUndo</c> / <c>-HistqRedo</c>, runLaunchHistory at
    /// 52c12c9, as steps): once the log is complete and no write runs, the steps run in order on the shown tab (blank
    /// ones skipped; every step is checked before the first runs, an unknown one fails the run), each through the
    /// session's own call as its button or menu item makes it: <c>commit</c> (the index committed as "QA commit": the
    /// fixture has staged changes, or a <c>stage</c> step comes first), <c>amend</c> (HEAD amended with the index as
    /// "QA amend"), <c>edit-message</c> (HEAD's message made "QA edited message"), <c>stage &lt;path&gt;</c>,
    /// <c>unstage &lt;path&gt;</c>, <c>discard &lt;path&gt;</c> (a tracked file's unstaged changes, without the
    /// confirm; each path root-relative, the rest of the step after its first space, never holding <c>;</c>; the
    /// other steps' arguments are split at spaces, so no name or message word holds a space or <c>;</c>, and a last
    /// word <c>checkout</c>, <c>force</c>, <c>stash</c> or <c>carry</c> is the flag, never a name; the whole spec is
    /// one argument, quoted for the shell),
    /// <c>stash-save</c> (Stash: every change, untracked files too),
    /// <c>stash-apply</c>, <c>stash-pop</c>, <c>stash-drop</c> (the newest stash as handed out, the command bar's Pop
    /// one; Drop without its confirm), <c>checkout &lt;ref&gt; [as &lt;local&gt;] [stash|carry]</c> (without the
    /// checkout flow's questions: a local branch; else a remote branch such as <c>origin/feature</c>, checked out as a
    /// new branch tracking it, named <c>&lt;local&gt;</c> or its name without the remote; else any revision detached,
    /// which carries; the changes carried unless <c>stash</c>), <c>branch-create &lt;name&gt; [&lt;from&gt;]
    /// [checkout]</c> (from HEAD when not given), <c>branch-rename &lt;old&gt; &lt;new&gt;</c>, <c>branch-delete
    /// &lt;name&gt; [force]</c> (a refused <c>-d</c> is false with <c>message</c> "not merged"), <c>tag-create
    /// &lt;name&gt; [&lt;at&gt; [message…]]</c> (at HEAD when not given; with words after <c>&lt;at&gt;</c> an annotated
    /// tag of them, joined by single spaces), <c>tag-delete &lt;name&gt;</c>, <c>reset &lt;soft|mixed|hard&gt;
    /// &lt;rev&gt;</c> (the checked-out branch, or a detached HEAD), <c>merge &lt;rev&gt; [ff|ff-only|no-ff]</c> (into
    /// the checked-out branch, "ff", Fast-forward if possible, when not given), <c>ff &lt;branch&gt; &lt;source&gt;</c>
    /// ("Fast-forward X to Y" without a checkout; not journaled, refused when they diverged), <c>rebase
    /// &lt;upstream&gt; [stash]</c> (the checked-out branch; <c>stash</c> is the Stash &amp; Rebase answer), <c>pick
    /// &lt;rev&gt; [&lt;mainline&gt;]</c>, <c>revert &lt;rev&gt; [&lt;mainline&gt;]</c> (a merge's parent, 1-based)
    /// (a merge's, ff's and rebase's revision passed as the menus do: a local or remote branch's full ref, else the
    /// commit id; a pick's or revert's the commit id; one that stops on conflicts is false with its toast and leaves
    /// the operation in progress), <c>continue</c>, <c>abort</c>, <c>skip</c> (the banner's steps without their
    /// confirms, on the operation in progress once the tab shows git's operation and conflicted paths; false without
    /// a call when none is in progress, and a continue with conflicted paths left is false with <c>message</c>
    /// "conflicted: ..." as the banner's Continue is off), <c>resolve &lt;path&gt; &lt;ours|theirs&gt;</c> (QA only,
    /// no App path: <c>checkout --ours|--theirs</c> and <c>add</c> of the path as plain git calls in the write lane,
    /// then the tab's state awaited, so a stop can be continued), <c>undo</c>, <c>redo</c> (as the History capsule,
    /// without a window: no dialog
    /// check; the tooltip is read first, and one that is off is waited for up to 10 s, then the step is false) and
    /// <c>state</c> (git read in the write lane: <c>head</c> (<c>rev-parse --verify HEAD</c>, none when unborn),
    /// <c>headRef</c> (<c>symbolic-ref HEAD</c>, none when detached),
    /// <c>indexTree</c> (<c>write-tree</c>; none with <c>indexError</c> when it refuses, an index with conflicts),
    /// <c>worktree</c> (each tracked and untracked-not-ignored file, <c>ls-files --cached --others
    /// --exclude-standard</c>, sorted, with <c>hash</c> from <c>hash-object --no-filters --stdin-paths</c>, the raw bytes; "missing"
    /// for a tracked file not on disk, "directory" for a gitlink), <c>refs</c> (<c>ref</c>, <c>object</c> and
    /// <c>upstream</c>, none without one, of <c>for-each-ref refs/heads refs/tags refs/stash</c>), <c>stashes</c> (<c>stash list --format=%H</c>, newest
    /// first), <c>operation</c> (Merge, Rebase, Cherry-pick, Revert, Patch Apply; none when none) and
    /// <c>conflicted</c> (<see cref="RepoState.ReadAsync"/>)). The fetch steps (the tab has no profile and no fetch
    /// call yet, so each runs on its own <see cref="GitOperations"/> on the tab's runner and folder, with the write
    /// environment over the tab's base, no undo journal, no credentials and a 45 s network limit; Core takes the write
    /// lane): <c>fetch-all [prune]</c> (<see cref="GitOperations.FetchAllAsync"/>), <c>fetch &lt;remote&gt;
    /// [prune]</c> (<see cref="GitOperations.FetchAsync"/>), <c>fetch-tag &lt;remote&gt; &lt;tag&gt;</c>
    /// (<see cref="GitOperations.FetchTagAsync"/>), <c>remote-tags &lt;remote&gt;</c>
    /// (<see cref="GitOperations.RemoteTagsAsync"/>) and <c>bg-fetch [prune]</c>
    /// (<see cref="GitOperations.BackgroundFetchAllAsync"/>); <c>--prune</c> only with <c>prune</c>, the remote and tag
    /// names checked by Core. <c>-HistqSshKey &lt;path&gt;</c> (a fully qualified path of an existing private key, never
    /// read here) makes their profile a QA one whose ssh key is that file (<see cref="ProfileSshKey.KeyFile"/>); without
    /// it there is no profile (ssh as the user's own). Host keys come from the user's real known_hosts. A fetch step's
    /// typed failure (<see cref="GitError"/>, <see cref="GitOperationError"/>, <see cref="NetworkTokenWithheld"/>,
    /// <see cref="RemoteFetchFailure"/>, <see cref="GitInvocation.BackgroundFetchError"/>) makes it "false" with
    /// <c>errors</c> and the run goes on. After each write step the run waits until the write and
    /// its end's journal read are done, no stash write's refresh is pending, no checkout shows as running and no banner
    /// step runs (<see cref="RepoTabSession.IsWriting"/>, <see cref="RepoTabSession.StashesStale"/>,
    /// <see cref="RepoTabSession.CheckingOut"/>, <see cref="RepoTabSession.RunningOperationStep"/>, checked again on
    /// each WritesChanged, HistoryChanged, OperationStateChanged and Loaded); a stash step reads the newest stash only
    /// then.
    /// <c>Probes\op-run.json</c>: <c>spec</c>, <c>profileId</c> (the tab's profile once it is bound, which the run
    /// awaits before its first step; left out for none) and <c>profileMissing</c> (a workspace tab whose profile this
    /// machine lacks), then <c>steps</c>, each with <c>index</c> (from 0), <c>step</c>,
    /// <c>result</c> ("ok", "false" when the call returned false, "error" for the step that failed the run),
    /// <c>ms</c>, <c>message</c> (an undo's or redo's tooltip, "no stash"), <c>stash</c> (the stash a stash-apply,
    /// -pop or -drop took), <c>toast</c> (the failure or warning toast's title and detail: a conflicting pop's names
    /// the stash and says it is kept) and <c>success</c> (the success toast's title); a <c>state</c> step with
    /// <c>after</c> (the last write step before it; none before the first) and <c>state</c>; a fetch step with
    /// <c>refsBefore</c> and <c>refsAfter</c> (<c>ref</c> and <c>object</c> of <c>for-each-ref refs/remotes
    /// refs/tags</c>), <c>tags</c> (remote-tags and bg-fetch, a RemoteFetchFailure's too: <c>remote</c> and its
    /// <c>tags</c>, each <c>name</c> and peeled <c>object</c>, sorted; none and <c>message</c> "pushes elsewhere" when
    /// remote-tags returns null) and <c>errors</c> (each <c>type</c>, <c>kind</c> (a GitError's or
    /// GitOperationError's kind, a withheld token's reason), <c>gitKind</c> (a withheld token's git error kind),
    /// <c>remote</c> and <c>cause</c> (one entry per failed remote of a RemoteFetchFailure, its error's type),
    /// <c>keyChanged</c> (true for a HostKey GitError ssh reported as a changed key) and the sanitized <c>message</c>,
    /// URL credentials removed); a failed fetch step also records what the app's failure toast would show for the same
    /// exception (these steps bypass the session's runner, so no WriteFailed or HostKeyUntrusted fires and
    /// <c>toast</c> stays empty): <c>failureKinds</c> (each error's kind once, in order, <c>HostKeyChanged</c> for a
    /// changed key), <c>hint</c> (the toast's hint line, <see cref="RepoTabSession.QaFailureHint"/>: sanitized, capped;
    /// none when there is none, and never for bg-fetch, which the app only logs), <c>trustOffered</c> (whether the toast
    /// would offer Trust Host…: <see cref="RepoTabSession.IsUnknownHostKey"/> for fetch-all, fetch and fetch-tag, whose
    /// session calls carry a retry; false for remote-tags, bg-fetch and a changed key) and <c>trustHost</c> (the host ssh
    /// named, <c>name</c> or <c>[name]:port</c>, when offered). <c>ok</c> is true when
    /// every step's result is "ok". <c>qa-data.sh check-oprun</c> checks each op's undo and redo from it,
    /// <c>check-hints</c> the fetch steps' failure kinds, hints and trust offers. Every write and
    /// wait is bounded (2 minutes); a timeout fails the run with the steps done so far.</item>
    /// </list>
    /// The probes run in that order (load, rows, scroll, open file, diff scroll, watch, stage file, stage line, tool
    /// walk, editor run, op run) once the
    /// log is complete, after the author filter and the line focus (which write their error to their own file and stop
    /// the run when they fail); each writes its file (with
    /// <c>ok</c> and <c>error</c>; scroll.json only <c>error</c> on failure). With any probe the process then quits as
    /// File › Exit saves (<see cref="WindowManager.QaQuit"/>) and exits 0, 1 when one failed, 3 when not done in 15
    /// minutes.
    /// </summary>
    internal sealed class QaRepoProbes
    {
        private const string FindFlag = "-HistqFind";
        private const string ShowHiddenFlag = "-HistqShowHidden";
        private const string ScrollFlag = "-HistqScrollProbe";
        private const string SpikeLogFlag = "-HistqSpikeLog";
        private const string PacingFlag = "-HistqScrollPacing";
        private const string RowsFlag = "-HistqRowsProbe";
        private const string LoadFlag = "-HistqLoadProbe";
        private const string WatchFlag = "-HistqWatchProbe";
        private const string OpenFileFlag = "-HistqOpenFile";
        private const string DiffScrollFlag = "-HistqDiffScrollProbe";
        private const string StageFileFlag = "-HistqStageFileProbe";
        private const string StageLineFlag = "-HistqStageLineProbe";
        private const string AuthorFilterFlag = "-HistqAuthorFilter";
        private const string FocusLineFlag = "-HistqFocusLine";
        private const string ToolWalkFlag = "-HistqToolWalk";
        private const string EditorRunFlag = "-HistqEditorRun";
        private const string OpRunFlag = "-HistqOpRun";
        private const string SshKeyFlag = "-HistqSshKey";
        private const string OpCommitMessage = "QA commit";
        private const string OpAmendMessage = "QA amend";
        private const string OpEditMessage = "QA edited message";
        private const int DefaultToolRuns = 3;
        private const int DefaultRows = 50;
        private const int QuietFrames = 10;

        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan WatchLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan StepLimit = TimeSpan.FromMinutes(2);

        /// <summary>The network limit of an op-run fetch step: with its two ref reads it stays within
        /// <see cref="StepLimit"/>, so git is stopped before the run gives up.</summary>
        private static readonly TimeSpan NetLimit = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(15);

        private readonly string? _find;
        private readonly bool _showHidden;
        private readonly double? _scrollSeconds;
        private readonly bool _drawPacing;
        private readonly int? _rows;
        private readonly bool _load;
        private readonly bool _watch;

        /// <summary><c>-HistqOpenFile</c>'s <c>&lt;rev&gt;:&lt;path&gt;</c>; null without it.</summary>
        private string? _openFile;

        /// <summary><c>-HistqDiffScrollProbe</c>'s seconds; null without it.</summary>
        private double? _diffScrollSeconds;

        /// <summary><c>-HistqStageFileProbe</c>'s root-relative path; null without it.</summary>
        private string? _stageFile;

        /// <summary><c>-HistqStageLineProbe</c>'s <c>&lt;path&gt;:&lt;line&gt;</c>; null without it.</summary>
        private string? _stageLine;

        /// <summary><c>-HistqAuthorFilter</c>'s email; null without it.</summary>
        private string? _authorFilter;

        /// <summary><c>-HistqFocusLine</c>'s commit; null without it.</summary>
        private string? _focusLine;

        /// <summary><c>-HistqToolWalk</c>'s spec; null without it.</summary>
        private string? _toolWalk;

        /// <summary><c>-HistqEditorRun</c>'s <c>&lt;path&gt;:&lt;steps&gt;</c>; null without it.</summary>
        private string? _editorRun;

        /// <summary><c>-HistqOpRun</c>'s steps; null without it.</summary>
        private string? _opRun;

        /// <summary><c>-HistqSshKey</c>'s key path (the op-run fetch steps' QA profile); null without it.</summary>
        private string? _sshKey;

        /// <summary>An unknown <c>-HistqScrollPacing</c>: the scroll probe fails with it (exit 1).</summary>
        private string? _pacingError;

        private readonly Lock _gate = new();

        /// <summary>The probe files not written yet, by name (a failure writes its error to each).</summary>
        private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource<LoadResult> _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _folder = string.Empty;
        private int _finished;

        private QaRepoProbes(
            string? find, bool showHidden, double? scrollSeconds, bool drawPacing, int? rows, bool load, bool watch)
        {
            (_find, _showHidden, _scrollSeconds, _drawPacing, _rows, _load, _watch) =
                (find, showHidden, scrollSeconds, drawPacing, rows, load, watch);
        }

        private bool Exits => _load || _rows is not null || _scrollSeconds is not null || _diffScrollSeconds is not null || _watch
            || _stageFile is not null || _stageLine is not null || _toolWalk is not null || _editorRun is not null
            || _opRun is not null;

        /// <summary>The flags of <paramref name="arguments"/>; null without any. A row count that is not a positive
        /// number reads as 50; a pacing other than draw or rendering fails the scroll probe.</summary>
        public static QaRepoProbes? Read(IReadOnlyList<string> arguments)
        {
            var flags = new LaunchFlags(arguments);
            static bool Yes(string? value) => string.Equals(value, "YES", StringComparison.OrdinalIgnoreCase);
            string? find = QaFlags.NonEmpty(flags.String(FindFlag));
            double? scroll = flags.String(SpikeLogFlag) is null && flags.Double(ScrollFlag) is > 0 and var seconds
                ? seconds
                : null;
            string? pacing = flags.String(PacingFlag);
            bool drawPacing = !string.Equals(pacing, "rendering", StringComparison.Ordinal);
            string? pacingError = pacing is null or "draw" or "rendering"
                ? null
                : $"{PacingFlag} must be rendering or draw, not '{pacing}'";
            int? rows = flags.String(RowsFlag) is null ? null : flags.Int(RowsFlag) is > 0 and var count ? count : DefaultRows;
            var probes = new QaRepoProbes(
                find, Yes(flags.String(ShowHiddenFlag)), scroll, drawPacing, rows, Yes(flags.String(LoadFlag)),
                Yes(flags.String(WatchFlag)))
            {
                _pacingError = pacingError,
                _openFile = QaFlags.NonEmpty(flags.String(OpenFileFlag)),
                _diffScrollSeconds = flags.Double(DiffScrollFlag) is > 0 and var diffSeconds ? diffSeconds : null,
                _stageFile = QaFlags.NonEmpty(flags.String(StageFileFlag)),
                _stageLine = QaFlags.NonEmpty(flags.String(StageLineFlag)),
                _authorFilter = QaFlags.NonEmpty(flags.String(AuthorFilterFlag)),
                _focusLine = QaFlags.NonEmpty(flags.String(FocusLineFlag)),
                _toolWalk = QaFlags.NonEmpty(flags.String(ToolWalkFlag)),
                _editorRun = QaFlags.NonEmpty(flags.String(EditorRunFlag)),
                _opRun = QaFlags.NonEmpty(flags.String(OpRunFlag)),
                _sshKey = QaFlags.NonEmpty(flags.String(SshKeyFlag)),
            };
            return find is null && !probes._showHidden && !probes.Exits && probes._openFile is null
                && probes._authorFilter is null && probes._focusLine is null
                ? null
                : probes;
        }

        /// <summary>Runs the flags once <paramref name="ready"/> (never faulting) ends; the load probe watches the graph
        /// from now. Call it on the UI thread right after the windows open.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _folder = Path.Combine(paths.Root, "Probes");
            if (_load)
                _pending.Add("load.json");
            if (_rows is not null)
                _pending.Add("rows.json");
            if (_scrollSeconds is not null)
                _pending.Add("scroll.json");
            if (_diffScrollSeconds is not null)
                _pending.Add("diffscroll.json");
            if (_watch)
                _pending.Add("watch.json");
            if (_stageFile is not null)
                _pending.Add("stagefile.json");
            if (_stageLine is not null)
                _pending.Add("stageline.json");
            if (_toolWalk is not null)
                _pending.Add("tool-walk.json");
            if (_editorRun is not null)
                _pending.Add("editor-run.json");
            if (_opRun is not null)
                _pending.Add("op-run.json");
            if (Exits)
            {
                _ = Task.Delay(Watchdog).ContinueWith(
                    _ => Finish(windows, $"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                    TaskScheduler.Default);
                Application.Current.UnhandledException += (_, e) => Finish(windows, e.Exception.ToString(), 1);
            }

            if (_load)
                WatchLoad(windows);
            _ = RunAsync(windows, ready);
        }

        private static double SinceLaunchMs() => QaTimeline.Now();

        /// <summary>The load probe: hooks the shown repo tab's graph on the first frame it exists, then records its first
        /// draw with rows and its first draw of the complete log.</summary>
        private void WatchLoad(WindowManager windows)
        {
            var result = new LoadResult();
            GraphView? graph = null;
            TimeSpan? previous = null;

            void OnDrawn(object? sender, GraphDrawInfo info)
            {
                if (graph?.Data is not { } data || info.FirstRow < 0)
                    return;
                result.FirstRowsMs ??= SinceLaunchMs();
                if (!data.Snapshot.IsComplete)
                    return;
                result.FullLoadMs = SinceLaunchMs();
                result.Commits = data.Snapshot.Commits.Count;
                result.Rows = data.Snapshot.RowCount;
                graph.Canvas.DrawCompleted -= OnDrawn;
                _loaded.TrySetResult(result);
            }

            void OnRendering(object? sender, object e)
            {
                if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                    return;
                previous = args.RenderingTime;
                if (graph is not null)
                {
                    CompositionTarget.Rendering -= OnRendering;
                    return;
                }

                if (windows.Windows.Count == 0 || windows.Windows[0].QaContentHost.QaShownLayout(windows.Windows[0].Tabs)
                    is not { } layout)
                {
                    return;
                }

                graph = layout.QaGraph;
                result.DataBeforeHook = graph.Data is not null;
                graph.Canvas.DrawCompleted += OnDrawn;
                CompositionTarget.Rendering -= OnRendering;
            }

            CompositionTarget.Rendering += OnRendering;
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            try
            {
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                RepoLayoutView layout = await CompleteLayoutAsync(windows);
                if (_showHidden)
                    layout.QaSidebar.QaShowHidden();
                // With an open file the find goes to its diff, once it shows (below).
                if (_find is not null && _openFile is null)
                    await FindAsync(layout, _find);
                if (_authorFilter is { } email)
                    await ShadeProbeAsync("author-filter.json", () => AuthorFilterAsync(layout, email));
                if (_focusLine is { } line)
                    await ShadeProbeAsync("focus-line.json", () => FocusLineAsync(layout, line));
                // -HistqOpenFile alone (no probe) still opens its file, then the app stays up.
                if (!Exits && _openFile is null)
                    return;
                if (_load)
                {
                    if (await Task.WhenAny(_loaded.Task, Task.Delay(LoadLimit)) != _loaded.Task)
                        throw new TimeoutException($"the load probe saw no complete draw within {LoadLimit.TotalMinutes} minutes");
                    LoadResult load = await _loaded.Task;
                    load.Ok = true;
                    load.OnLaunchedMs = QaTimeline.At("onLaunched");
                    load.WindowFirstFrameMs = QaTimeline.At("windowFirstFrame");
                    load.SessionStartMs = QaTimeline.At("sessionStart");
                    load.GitResolvedMs = QaTimeline.At("gitResolved");
                    load.ReadEnvMs = QaTimeline.At("readEnv");
                    load.LoaderEnvMs = QaTimeline.At("loaderEnv");
                    load.StashesMs = QaTimeline.At("stashes");
                    load.LogSpawnMs = QaTimeline.At("logSpawn");
                    load.FirstPageParsedMs = QaTimeline.At("firstPageParsed");
                    load.StatusMs = QaTimeline.At("status");
                    load.FirstPagePostedMs = QaTimeline.At("firstPagePosted");
                    Write("load.json", load);
                }

                if (_rows is { } count)
                    Write("rows.json", Rows(layout, count));
                if (_scrollSeconds is { } seconds)
                {
                    if (_pacingError is { } pacingError)
                        throw new ArgumentException(pacingError);
                    GraphCanvas canvas = layout.QaGraph.Canvas;
                    canvas.ScrollToRow(0);
                    await QaTabProbes.FramesAsync(QuietFrames);
                    string json = await SpikeHarness.RepoScrollProbeAsync(windows.Windows[0], canvas, seconds, _drawPacing);
                    WriteText("scroll.json", json);
                }

                DiffView? diff = _openFile is { } spec ? await OpenFileAsync(layout, spec) : null;
                if (_find is not null && diff is not null)
                    await FindAsync(layout, _find);
                if (_diffScrollSeconds is { } diffSeconds)
                {
                    if (_pacingError is { } pacingError)
                        throw new ArgumentException(pacingError);
                    if (diff is null)
                        throw new ArgumentException($"{DiffScrollFlag} needs {OpenFileFlag} <rev>:<path>");
                    if (!diff.QaHasLines)
                        throw new InvalidOperationException($"the open file has no lines to scroll ({diff.QaNotice})");
                    DiffTableCanvas lines = diff.Lines;
                    lines.ScrollToFraction(0);
                    await QaTabProbes.FramesAsync(QuietFrames);
                    string json = await SpikeHarness.DiffScrollProbeAsync(windows.Windows[0], lines, diffSeconds, _drawPacing);
                    WriteText("diffscroll.json", json);
                }

                if (_watch)
                    Write("watch.json", await WatchAsync(layout));
                if (_stageFile is { } stagePath)
                    Write("stagefile.json", await StageFileAsync(layout, stagePath));
                if (_stageLine is { } stageLine)
                    Write("stageline.json", await StageLineAsync(layout, stageLine));
                if (_toolWalk is { } toolWalk)
                    await ToolWalkAsync(layout, toolWalk);
                if (_editorRun is { } editorRun)
                    await EditorRunAsync(layout, editorRun);
                if (_opRun is { } opRun)
                    await OpRunAsync(layout, opRun);
            }
            catch (Exception error)
            {
                failure = error.ToString();
            }

            if (!Exits)
            {
                if (failure is not null)
                    Trace.WriteLine($"Histq: repo QA flags failed: {failure}");
                return;
            }

            windows.QaQuit();
            Finish(windows, failure, failure is null ? 0 : 1);
        }

        /// <summary>The front window's shown repo layout once its log is complete; throws when it failed or never came.</summary>
        private static async Task<RepoLayoutView> CompleteLayoutAsync(WindowManager windows)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < LoadLimit)
            {
                if (windows.Windows.Count > 0 && windows.Windows[0] is { } window
                    && window.QaContentHost.QaShownLayout(window.Tabs) is { } layout)
                {
                    if (layout.QaLoadFailed)
                        throw new InvalidOperationException("the repo tab's graph load failed");
                    if (layout.QaGraph.Data?.Snapshot.IsComplete == true)
                        return layout;
                }

                await Task.Delay(50);
            }

            throw new TimeoutException($"no repo tab with a complete log was shown within {LoadLimit.TotalMinutes} minutes");
        }

        /// <summary>
        /// <c>-HistqOpenFile &lt;rev&gt;:&lt;path&gt;</c>: the commit's row selected as a click selects it, its files read,
        /// the file opened as a click on its row opens it (the session's open file), then the diff once it shows the
        /// file's lines (drawn) or its notice. Throws when the commit, the file or the diff does not come.
        /// </summary>
        private static async Task<DiffView> OpenFileAsync(RepoLayoutView layout, string spec)
        {
            int colon = spec.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0 || colon == spec.Length - 1)
                throw new ArgumentException($"{OpenFileFlag} must be <rev>:<path>, not '{spec}'");
            string rev = spec[..colon];
            string path = spec[(colon + 1)..];
            GraphView graph = layout.QaGraph;
            GraphData data = graph.Data ?? throw new InvalidOperationException("the graph has no data");
            string hash = ResolveCommit(data, rev)
                ?? throw new ArgumentException($"{OpenFileFlag}: '{rev}' is not HEAD, a branch, a tag or a loaded commit");
            Commit commit = data.Snapshot.Commits[data.Snapshot.CommitIndex[hash]];
            if (!graph.Select(new GraphItem(GraphItemKind.Commit, hash)))
                throw new InvalidOperationException($"{OpenFileFlag}: the commit {hash} has no row in the graph");
            await QaTabProbes.FramesAsync(QuietFrames);

            RepoTabSession session = layout.QaSession;
            CommitFiles files = await Task.Run(() => session.ReadCommitFilesAsync(
                hash, commit.Parents.Count > 0 ? commit.Parents[0] : null, null, CancellationToken.None));
            FileChange file = files.Files.FirstOrDefault(change => string.Equals(change.Path, path, StringComparison.Ordinal))
                ?? throw new ArgumentException($"{OpenFileFlag}: the commit {hash} did not change '{path}'");
            session.SelectFile(new FileTarget(hash, file));

            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < LoadLimit)
            {
                if (layout.QaDiff is { } diff && layout.QaDiffOpen && diff.QaShowsContent
                    && (!diff.QaHasLines || diff.Lines.ViewportHeight > 0))
                {
                    return diff;
                }

                await Task.Delay(50);
            }

            throw new TimeoutException($"the diff of '{path}' did not show within {LoadLimit.TotalMinutes} minutes");
        }

        /// <summary>The full hash <paramref name="rev"/> names among the loaded commits: HEAD's, a local branch's, a
        /// tag's, or the one commit whose hash starts with it (at least 4 characters); null for none.</summary>
        private static string? ResolveCommit(GraphData data, string rev)
        {
            Refs? refs = data.Refs;
            string? hash;
            if (rev == "HEAD")
            {
                hash = refs?.Head?.Commit ?? data.Snapshot.Status?.Branch.Commit;
            }
            else
            {
                TagRef? tag = refs?.Tags.FirstOrDefault(t => string.Equals(t.Name, rev, StringComparison.Ordinal));
                hash = refs?.LocalBranches.FirstOrDefault(b => string.Equals(b.Name, rev, StringComparison.Ordinal))?.Commit
                    ?? tag?.Commit ?? tag?.Target;
            }

            if (hash is null && rev.Length >= 4)
            {
                List<Commit> matches = [.. data.Snapshot.Commits
                    .Where(commit => commit.Hash.StartsWith(rev, StringComparison.OrdinalIgnoreCase)).Take(2)];
                hash = matches.Count == 1 ? matches[0].Hash : null;
            }

            return hash is not null && data.Snapshot.CommitIndex.ContainsKey(hash) ? hash : null;
        }

        /// <summary><c>-HistqFind</c>: the search opens with the query, then its steps run 300 ms apart.</summary>
        private static async Task FindAsync(RepoLayoutView layout, string spec)
        {
            string[] parts = spec.Split(';');
            await QaTabProbes.FramesAsync(QuietFrames);
            layout.QaSearch.QaFind(parts[0]);
            foreach (string step in parts.Skip(1))
            {
                await Task.Delay(300);
                switch (step.Trim())
                {
                    case "next": layout.QaSearch.QaStep(next: true); break;
                    case "prev": layout.QaSearch.QaStep(next: false); break;
                    default: throw new ArgumentException($"{FindFlag}: unknown step '{step}' (next or prev)");
                }
            }
        }

        /// <summary>Writes <paramref name="run"/>'s result to <paramref name="name"/>, or its failure (these flags stay out
        /// of the exit's error files), then throws the failure on.</summary>
        private async Task ShadeProbeAsync(string name, Func<Task<ShadeResult>> run)
        {
            ShadeResult result;
            try
            {
                result = await run();
            }
            catch (Exception error)
            {
                Write(name, new ProbeFailure { Error = error.Message });
                throw;
            }

            Write(name, result);
        }

        /// <summary><c>-HistqAuthorFilter</c>: the graph filtered by the author of the first loaded commit with that
        /// email (trimmed, any case), as Filter by This Author filters it, timed to the first draw with its rows
        /// marked.</summary>
        private static async Task<ShadeResult> AuthorFilterAsync(RepoLayoutView layout, string email)
        {
            GraphView graph = layout.QaGraph;
            GraphData data = graph.Data ?? throw new InvalidOperationException("the graph has no data");
            string wanted = email.Trim();
            Commit commit = data.Snapshot.Commits.FirstOrDefault(
                    c => string.Equals(c.AuthorEmail.Trim(), wanted, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"{AuthorFilterFlag}: no loaded commit has the author email '{email}'");
            bool marked = false;
            void OnMarked() => marked = graph.Authors.Dimming is not null;
            graph.Authors.DimmingChanged += OnMarked;
            try
            {
                ShadeResult result = await MeasureShadeAsync(
                    graph, () => graph.Authors.Set(commit.AuthorEmail, commit.AuthorName), () => marked,
                    () => graph.QaHasClaims);
                result.Claims = graph.QaHasClaims;
                result.Email = commit.AuthorEmail;
                result.Name = commit.AuthorName;
                return result;
            }
            finally
            {
                graph.Authors.DimmingChanged -= OnMarked;
            }
        }

        /// <summary><c>-HistqFocusLine</c>: the line through the commit focused as a press on its armed line focuses it,
        /// timed to the first draw with it focused.</summary>
        private static async Task<ShadeResult> FocusLineAsync(RepoLayoutView layout, string rev)
        {
            GraphView graph = layout.QaGraph;
            GraphData data = graph.Data ?? throw new InvalidOperationException("the graph has no data");
            string hash = ResolveCommit(data, rev)
                ?? throw new ArgumentException($"{FocusLineFlag}: '{rev}' is not HEAD, a branch, a tag or a loaded commit");
            ShadeResult result = await MeasureShadeAsync(graph, () =>
            {
                if (!graph.QaFocusLine(hash))
                    throw new InvalidOperationException($"{FocusLineFlag}: the commit {hash} has no line to focus");
            }, () => graph.QaLineFocused);
            result.Hash = hash;
            result.LineCommits = graph.QaFocusedCommits;
            return result;
        }

        /// <summary>Runs <paramref name="apply"/> and times it to the first draw once <paramref name="applied"/> holds,
        /// then counts the dimmed and the faded rows once <paramref name="settled"/> holds (at most 30 s; branch fading
        /// waits for its claims) and the graph drew again.</summary>
        private static async Task<ShadeResult> MeasureShadeAsync(
            GraphView graph, Action apply, Func<bool> applied, Func<bool>? settled = null)
        {
            await QaTabProbes.FramesAsync(QuietFrames);
            var drawn = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new Stopwatch();
            void OnDrawn(object? sender, GraphDrawInfo info)
            {
                if (applied())
                    drawn.TrySetResult(clock.Elapsed.TotalMilliseconds);
            }

            graph.Canvas.DrawCompleted += OnDrawn;
            try
            {
                clock.Start();
                apply();
                if (await Task.WhenAny(drawn.Task, Task.Delay(WatchLimit)) != drawn.Task)
                    throw new TimeoutException($"the graph did not draw it within {WatchLimit.TotalSeconds} s");
            }
            finally
            {
                graph.Canvas.DrawCompleted -= OnDrawn;
            }

            double redrawMs = await drawn.Task;
            while (settled?.Invoke() == false && clock.Elapsed < WatchLimit)
                await Task.Delay(50);
            await QaTabProbes.FramesAsync(QuietFrames);
            (long rows, long dimmed, long faded) = graph.QaShadedRows();
            return new ShadeResult
            {
                Ok = true, RedrawMs = Math.Round(redrawMs, 1), Rows = rows, Dimmed = dimmed, Faded = faded,
            };
        }

        /// <summary>The complete log's first <paramref name="count"/> commits with their parents and the raw refs at
        /// each (full names, sorted).</summary>
        private static RowsResult Rows(RepoLayoutView layout, int count)
        {
            GraphData data = layout.QaGraph.Data ?? throw new InvalidOperationException("the graph has no data");
            var refsAt = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            void Add(string? commit, string refName)
            {
                if (commit is null)
                    return;
                if (!refsAt.TryGetValue(commit, out List<string>? list))
                    refsAt[commit] = list = [];
                list.Add(refName);
            }

            if (data.Refs is not { } refs)
                throw new InvalidOperationException("the refs were not read");
            foreach (LocalBranch branch in refs.LocalBranches)
                Add(branch.Commit, branch.RefName);
            foreach (RemoteBranch branch in refs.RemoteBranches)
                Add(branch.Commit, branch.RefName);
            foreach (TagRef tag in refs.Tags)
                Add(tag.Commit ?? tag.Target, tag.RefName);
            if (refs.Head is Head.Detached detached)
                Add(detached.Commit, "HEAD");

            List<RowProbe> rows = [.. data.Snapshot.Commits.Take(count).Select(commit => new RowProbe(
                commit.Hash, commit.Parents,
                [.. (refsAt.GetValueOrDefault(commit.Hash) ?? []).Order(StringComparer.Ordinal)]))];
            return new RowsResult { Ok = true, Count = rows.Count, Rows = rows };
        }

        /// <summary><c>-HistqWatchProbe</c>: an empty commit made by the app itself, then the time until its row is drawn.</summary>
        private static async Task<WatchResult> WatchAsync(RepoLayoutView layout)
        {
            RepoTabSession session = layout.QaSession;
            var clock = Stopwatch.StartNew();
            while (!session.QaWatching)
            {
                if (clock.Elapsed > WatchLimit)
                    throw new TimeoutException($"the repo was not watched within {WatchLimit.TotalSeconds} s");
                await Task.Delay(50);
            }

            if (session.QaGit is not ({ } runner, { } environment))
                throw new InvalidOperationException("the session has no git runner");
            GraphView graph = layout.QaGraph;
            graph.Canvas.ScrollToRow(0);
            await QaTabProbes.FramesAsync(QuietFrames);

            string marker = "histq-watch-probe " + Guid.NewGuid().ToString("N");
            var result = new WatchResult { Marker = marker };
            var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var since = Stopwatch.StartNew();
            double? committedAt = null;

            void OnDrawn(object? sender, GraphDrawInfo info)
            {
                if (graph.Data is not { } data || info.FirstRow < 0)
                    return;
                Commit? commit = data.Snapshot.Commits.Take(64)
                    .FirstOrDefault(c => string.Equals(c.Subject, marker, StringComparison.Ordinal));
                if (commit is null)
                    return;
                long row = graph.RowOf(new GraphItem(GraphItemKind.Commit, commit.Hash));
                if (row < info.FirstRow || row > info.LastRow)
                    return;
                double now = since.Elapsed.TotalMilliseconds;
                result.AppearMs = Math.Round(committedAt is { } end ? Math.Max(0, now - end) : 0, 1);
                result.Hash = commit.Hash;
                shown.TrySetResult();
            }

            graph.Canvas.DrawCompleted += OnDrawn;
            try
            {
                string path = layout.QaPath;
                await Task.Run(() => runner.RunAsync(
                    ["-c", "user.name=Histq QA", "-c", "user.email=qa@histq.invalid", "-c", "commit.gpgSign=false",
                        // No auto-maintenance (gc, commit-graph) competing with the timed reload.
                        "-c", "maintenance.auto=false", "-c", "gc.auto=0",
                        "commit", "--allow-empty", "--no-verify", "-m", marker],
                    path, environment, timeout: WatchLimit));
                committedAt = since.Elapsed.TotalMilliseconds;
                result.CommitMs = Math.Round(committedAt.Value, 1);
                if (await Task.WhenAny(shown.Task, Task.Delay(WatchLimit)) != shown.Task)
                    throw new TimeoutException($"the new commit's row was not drawn within {WatchLimit.TotalSeconds} s");
            }
            finally
            {
                graph.Canvas.DrawCompleted -= OnDrawn;
            }

            result.Ok = true;
            result.MeetsCriteria = result.AppearMs <= 1000;
            return result;
        }

        /// <summary>
        /// <c>-HistqStageFileProbe &lt;path&gt;</c>: the WIP row selected as a click selects it, then the Unstaged card's
        /// Stage File on <paramref name="path"/>, timed from the click: the frames until the drawn cards moved the row,
        /// the write's end, and the refreshed status listing the file staged.
        /// </summary>
        private static async Task<StageFileResult> StageFileAsync(RepoLayoutView layout, string path)
        {
            GraphView graph = layout.QaGraph;
            if (!graph.Select(new GraphItem(GraphItemKind.Wip, "wip")))
                throw new InvalidOperationException($"{StageFileFlag}: the graph has no WIP row (the worktree has no changes)");
            await QaTabProbes.FramesAsync(QuietFrames);
            WipPanel wip = layout.QaWip ?? throw new InvalidOperationException($"{StageFileFlag}: the WIP panel did not show");
            if (!wip.QaUnstagedLists(path))
                throw new ArgumentException($"{StageFileFlag}: '{path}' is not in the Unstaged card");

            var result = new StageFileResult { Path = path };
            var moved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TimeSpan? previous = null;
            int frames = 0;
            int? movedFrames = null;

            void OnRendering(object? sender, object e)
            {
                if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                    return;
                previous = args.RenderingTime;
                frames++;
                if (movedFrames is null && wip.QaStagedLists(path) && !wip.QaUnstagedLists(path))
                {
                    movedFrames = frames;
                    moved.TrySetResult();
                }
            }

            bool StatusStaged() => graph.Data?.Snapshot.Status?.Entries
                .Any(entry => string.Equals(entry.Path, path, StringComparison.Ordinal) && entry.IsStaged) == true;

            CompositionTarget.Rendering += OnRendering;
            var clock = Stopwatch.StartNew();
            try
            {
                Task<bool> write = wip.QaStage(path);
                result.MovedAtClick = wip.QaStagedLists(path) && !wip.QaUnstagedLists(path);
                result.WriteSucceeded = await write;
                result.WriteDoneMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                await Task.WhenAny(moved.Task, Task.Delay(WatchLimit));
                while (!StatusStaged() && clock.Elapsed < WatchLimit)
                    await Task.Delay(20);
                if (StatusStaged())
                    result.StatusMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
            }

            result.RowMovedFrames = movedFrames;
            result.Ok = result.WriteSucceeded && movedFrames is not null && result.StatusMs is not null;
            result.MeetsCriteria = result.Ok && movedFrames <= 1;
            return result;
        }

        /// <summary>
        /// <c>-HistqStageLineProbe &lt;path&gt;:&lt;line&gt;</c>: the WIP row selected and the Unstaged card's file opened as
        /// clicks do, the added line selected as a click selects it, then its hunk's Stage button pressed through the
        /// button's own call, timed from the press: the write's end, the diff read again after it, and what
        /// <c>git diff --cached</c> holds for the file afterwards.
        /// </summary>
        private static async Task<StageLineResult> StageLineAsync(RepoLayoutView layout, string spec)
        {
            int colon = spec.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(spec[(colon + 1)..], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int line) || line <= 0)
            {
                throw new ArgumentException($"{StageLineFlag} must be <path>:<line>, not '{spec}'");
            }

            string path = spec[..colon];
            GraphView graph = layout.QaGraph;
            if (!graph.Select(new GraphItem(GraphItemKind.Wip, "wip")))
                throw new InvalidOperationException($"{StageLineFlag}: the graph has no WIP row (the worktree has no changes)");
            await QaTabProbes.FramesAsync(QuietFrames);
            WipPanel wip = layout.QaWip ?? throw new InvalidOperationException($"{StageLineFlag}: the WIP panel did not show");
            if (!wip.QaOpenUnstaged(path))
                throw new ArgumentException($"{StageLineFlag}: '{path}' is not in the Unstaged card");

            DiffView? diff = null;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < LoadLimit)
            {
                if (layout.QaDiff is { } open && layout.QaDiffOpen && open.QaShowsContent
                    && open.Target is { Wip: DiffSide.Unstaged } target
                    && string.Equals(target.File.Path, path, StringComparison.Ordinal)
                    && (!open.QaHasLines || open.Lines.ViewportHeight > 0))
                {
                    diff = open;
                    break;
                }

                await Task.Delay(50);
            }

            if (diff is null)
                throw new TimeoutException($"the unstaged diff of '{path}' did not show within {LoadLimit.TotalMinutes} minutes");
            if (!diff.QaHasLines)
                throw new InvalidOperationException($"{StageLineFlag}: the unstaged diff of '{path}' has no lines ({diff.QaNotice})");
            await QaTabProbes.FramesAsync(QuietFrames);
            DiffTableCanvas table = diff.Lines;
            int row = table.QaRowOfAddedLine(line);
            if (row < 0)
                throw new ArgumentException($"{StageLineFlag}: new line {line} of '{path}' is not an added line of its unstaged diff");
            int header = table.QaHunkHeaderOf(row);
            int index = -1;
            for (int i = 0; i < table.Actions.Count; i++)
            {
                if (table.Actions[i] == PatchBuilder.Action.Stage)
                    index = i;
            }

            if (header < 0 || index < 0)
                throw new InvalidOperationException($"{StageLineFlag}: the diff of '{path}' offers no Stage button");

            var result = new StageLineResult { Path = path, Line = line, Text = table.QaRowText(row) };
            RepoTabSession session = layout.QaSession;
            // The diff is read again after a failed write too: the session's failure (its toast) is what says so.
            void OnWriteFailed(string title, string detail) => result.WriteError ??= title + ": " + detail;
            session.WriteFailed += OnWriteFailed;
            try
            {
                table.SetRowSelected(row, true, add: false);
                object? before = diff.QaDetail;
                clock.Restart();
                table.InvokeHunkButton(header, index);
                result.ApplyingAtClick = table.IsApplying;
                while (diff.QaLineWriteRunning && clock.Elapsed < WatchLimit)
                    await Task.Delay(5);
                if (!diff.QaLineWriteRunning)
                    result.WriteDoneMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                while ((ReferenceEquals(diff.QaDetail, before) || table.IsApplying) && clock.Elapsed < WatchLimit)
                    await Task.Delay(5);
                result.DiffReloaded = !ReferenceEquals(diff.QaDetail, before) && !table.IsApplying;
                if (result.DiffReloaded)
                {
                    result.ReloadMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                    result.LineLeftUnstaged = table.QaRowOfAddedLine(line) < 0;
                }
            }
            finally
            {
                session.WriteFailed -= OnWriteFailed;
            }

            if (session.QaGit is not ({ } runner, { } environment))
                throw new InvalidOperationException("the session has no git runner");
            string root = session.WorktreeRoot;
            GitResult cached = await Task.Run(() => runner.RunAsync(
                ["diff", "--cached", "--no-color", "--no-ext-diff", "-U0", "--", path], root, environment,
                timeout: WatchLimit));
            result.CachedChanges = [.. cached.Text.Split('\n')
                .Where(text => (text.StartsWith('+') && !text.StartsWith("+++", StringComparison.Ordinal))
                    || (text.StartsWith('-') && !text.StartsWith("---", StringComparison.Ordinal)))
                .Select(text => text.TrimEnd('\r'))];
            result.Ok = result.WriteDoneMs is not null && result.WriteError is null && result.DiffReloaded
                && result.LineLeftUnstaged;
            result.MeetsCriteria = result.Ok && result.CachedChanges.Count == 1
                && string.Equals(result.CachedChanges[0], "+" + result.Text, StringComparison.Ordinal);
            return result;
        }

        /// <summary><c>-HistqToolWalk</c>: the tool timed over its runs (<see cref="MeasureToolAsync"/>), written to
        /// tool-walk.json with the runs done so far and the error when one fails (then thrown on).</summary>
        private async Task ToolWalkAsync(RepoLayoutView layout, string spec)
        {
            var result = new ToolWalkResult { Spec = spec };
            try
            {
                (RepoTool tool, int runs) = ParseToolWalk(spec);
                result.Measure = "view";
                if (!layout.QaSession.HasRows)
                    throw new InvalidOperationException($"{ToolWalkFlag}: the session has no rows");
                await QaTabProbes.FramesAsync(QuietFrames);
                await Task.Delay(500);
                for (int run = 0; run < runs; run++)
                {
                    result.Runs.Add(await MeasureToolAsync(layout, tool));
                    layout.QaSession.CloseTool();
                    await QaTabProbes.FramesAsync(QuietFrames);
                    await Task.Delay(300);
                }

                List<double> first = [.. result.Runs.Select(r => r.FirstRowsMs).Order()];
                int middle = first.Count / 2;
                result.MedianFirstRowsMs = first.Count % 2 == 1
                    ? first[middle]
                    : Math.Round((first[middle - 1] + first[middle]) / 2, 1);
                result.Ok = true;
            }
            catch (Exception error)
            {
                layout.QaSession.CloseTool();
                result.Error = error.Message;
                Write("tool-walk.json", result);
                throw;
            }

            Write("tool-walk.json", result);
        }

        /// <summary><c>-HistqToolWalk</c>'s tool and run count: <c>&lt;kind&gt;[:&lt;path&gt;][,&lt;runs&gt;]</c>, the runs
        /// after the last comma.</summary>
        private static (RepoTool Tool, int Runs) ParseToolWalk(string spec)
        {
            string target = spec;
            int runs = DefaultToolRuns;
            int comma = spec.LastIndexOf(',');
            if (comma >= 0)
            {
                if (!int.TryParse(spec[(comma + 1)..], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out runs) || runs <= 0)
                {
                    throw new ArgumentException(
                        $"{ToolWalkFlag}: the runs after the last comma must be a positive number, in '{spec}'");
                }

                target = spec[..comma];
            }

            int colon = target.IndexOf(':', StringComparison.Ordinal);
            string kind = colon < 0 ? target : target[..colon];
            string? path = colon < 0 || colon == target.Length - 1 ? null : target[(colon + 1)..];
            RepoTool? tool = (kind, path) switch
            {
                ("history", { } file) => new RepoTool.History(file, null, Follow: false),
                ("history-follow", { } file) => new RepoTool.History(file, null, Follow: true),
                ("blame", { } file) => new RepoTool.Blame(file, null),
                ("reflog", null) when colon < 0 => new RepoTool.Reflog(),
                _ => null,
            };
            return (tool ?? throw new ArgumentException(
                $"{ToolWalkFlag} must be history:<path>, history-follow:<path>, blame:<path> or reflog, then "
                + $",<runs>; not '{spec}'"),
                runs);
        }

        /// <summary>
        /// One run of <paramref name="tool"/>: selected as its menu item selects it, timed from that call to the first
        /// frame (distinct <see cref="RenderingEventArgs.RenderingTime"/>s of CompositionTarget.Rendering, whose handler
        /// only reads) in which the tool's view has its first row laid out with an entry (a blame: to its view's first
        /// draw with text rows), and to the state's end (the reflog: its first rows; a blame: also its chunksDoneMs).
        /// Throws on a failed or refused tool, none with entries, or no end within the load limit.
        /// </summary>
        private static async Task<ToolRun> MeasureToolAsync(RepoLayoutView layout, RepoTool tool)
        {
            RepoTabSession session = layout.QaSession;
            var first = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var done = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clock = new Stopwatch();
            var run = new ToolRun();
            UIElement? view = null;
            TimeSpan? previous = null;

            double Elapsed() => Math.Round(clock.Elapsed.TotalMilliseconds, 1);

            void Fail(string message)
            {
                var error = new InvalidOperationException($"{ToolWalkFlag}: {message}");
                first.TrySetException(error);
                done.TrySetException(error);
            }

            void OnChanged(RepoTool? changed)
            {
                if (changed is null || !Equals(changed, tool))
                    return;
                switch (session.ToolState)
                {
                    case ToolContent.History history when history.Done:
                        run.Rows = history.Entries.Count;
                        if (run.Rows == 0)
                            Fail("no commit changed the file");
                        done.TrySetResult(Elapsed());
                        break;
                    case ToolContent.Blame blame:
                        run.Rows = blame.Map.Text.Count;
                        if (blame.Done && run.Rows == 0)
                            Fail("the blame has no lines");
                        if (blame.Done)
                        {
                            run.ChunksDoneMs = Elapsed();
                            done.TrySetResult(run.ChunksDoneMs.Value);
                        }
                        break;
                    case ToolContent.Reflog reflog:
                        run.Rows = reflog.Entries.Count;
                        if (run.Rows == 0)
                            Fail("HEAD has no reflog");
                        break;
                    case ToolContent.Failed failed:
                        Fail("the tool failed: " + failed.Message);
                        break;
                    case ToolContent.Refused refused:
                        Fail("the tool was refused: " + refused.Kind);
                        break;
                }
            }

            void OnRendering(object? sender, object e)
            {
                try
                {
                    // Rendering can be raised more than once per frame, with the same time.
                    if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                        return;
                    previous = args.RenderingTime;
                    if (first.Task.IsCompleted || view is null || !ReferenceEquals(layout.QaToolView, view))
                        return;
                    bool drawn = view switch
                    {
                        FileHistoryView history => history.QaDrawsRows,
                        ReflogView reflog => reflog.QaDrawsRows,
                        _ => false,
                    };
                    if (!drawn)
                        return;
                    double ms = Elapsed();
                    first.TrySetResult(ms);
                    if (tool is RepoTool.Reflog)
                        done.TrySetResult(ms);
                }
                catch (Exception error)
                {
                    first.TrySetException(error);
                    done.TrySetException(error);
                }
            }

            void OnFirstRowsDrawn() => first.TrySetResult(Elapsed());

            session.ToolChanged += OnChanged;
            CompositionTarget.Rendering += OnRendering;
            try
            {
                clock.Start();
                session.SelectTool(tool);
                // Made in the select's own call (the layout's ToolChanged handler), drawn in a later frame.
                view = layout.QaToolView;
                if (view is BlameView blame)
                    blame.FirstRowsDrawn += OnFirstRowsDrawn;
                Task both = Task.WhenAll(first.Task, done.Task);
                if (await Task.WhenAny(both, Task.Delay(LoadLimit)) != both)
                    throw new TimeoutException(
                        $"{ToolWalkFlag}: the tool did not end within {LoadLimit.TotalMinutes} minutes");
                await both;
            }
            finally
            {
                if (view is BlameView blame)
                    blame.FirstRowsDrawn -= OnFirstRowsDrawn;
                CompositionTarget.Rendering -= OnRendering;
                session.ToolChanged -= OnChanged;
            }

            run.FirstRowsMs = await first.Task;
            run.DoneMs = await done.Task;
            return run;
        }

        /// <summary><c>-HistqEditorRun</c>: the file opened in the editor, then its steps, written to editor-run.json with
        /// the steps done so far and the error when one fails (then thrown on).</summary>
        private async Task EditorRunAsync(RepoLayoutView layout, string spec)
        {
            var result = new EditorRunResult();
            RepoTabSession session = layout.QaSession;
            FileEditorView? view = null;
            // The colour passes that raised ColoursApplied, the count that means the last edit's are in, and when that
            // count was reached.
            int applied = 0, wanted = 1;
            long reachedAt = 0;
            void OnColours()
            {
                if (++applied == wanted)
                    reachedAt = Stopwatch.GetTimestamp();
            }

            try
            {
                int colon = spec.IndexOf(':', StringComparison.Ordinal);
                if (colon <= 0)
                    throw new ArgumentException($"{EditorRunFlag} must be <path>:<steps>, not '{spec}'");
                string path = spec[..colon];
                result.Path = path;
                await QaTabProbes.FramesAsync(QuietFrames);

                // The open: the view is taken in the change that made it (after the diff's own handler), so its load's
                // colours are not missed; plain text has them at once, in the view's SetText.
                var clock = new Stopwatch();
                TimeSpan? previous = null;
                double? openMs = null;
                void OnEditorChanged()
                {
                    if (view is not null || session.Editor?.Content is not EditorContent.Text
                        || layout.QaDiff?.QaEditor is not { } shown)
                    {
                        return;
                    }

                    view = shown;
                    view.ColoursApplied += OnColours;
                    if (LanguageTable.LanguageForPath(path) is null)
                        OnColours();
                }

                void OnRendering(object? sender, object e)
                {
                    if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                        return;
                    previous = args.RenderingTime;
                    if (openMs is null && view is not null && ReferenceEquals(layout.QaDiff?.QaEditor, view))
                        openMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                }

                CompositionTarget.Rendering += OnRendering;
                try
                {
                    clock.Start();
                    session.OpenEditorFor(path);
                    session.EditorChanged += OnEditorChanged;
                    while (true)
                    {
                        if (session.Editor is not { } editor)
                            throw new InvalidOperationException($"{EditorRunFlag}: the editor of '{path}' closed");
                        if (editor.Content is EditorContent.Refused refused)
                        {
                            result.Refused = refused.Kind.ToString();
                            result.Message = refused.Message;
                            break;
                        }

                        if (view is not null && openMs is not null && applied >= wanted)
                            break;
                        if (clock.Elapsed > LoadLimit)
                            throw new TimeoutException(
                                $"{EditorRunFlag}: the text of '{path}' did not show within {LoadLimit.TotalMinutes} minutes");
                        await Task.Delay(5);
                    }
                }
                finally
                {
                    session.EditorChanged -= OnEditorChanged;
                    CompositionTarget.Rendering -= OnRendering;
                }

                result.OpenToTextMs = openMs;
                if (result.Refused is not null || view is not { } editorView)
                {
                    result.Ok = true;
                    Write("editor-run.json", result);
                    return;
                }

                // The load the last acting step left: wait-file reports a reload since then (one during a sleep too).
                int? sinceLoad = session.Editor?.LoadId;
                foreach (string part in spec[(colon + 1)..].Split(';'))
                {
                    string step = part.Trim();
                    if (step.Length == 0)
                        continue;
                    // A leave may close the editor: only the answer and leave steps run after it.
                    bool leaveStep = step.StartsWith("answer:", StringComparison.Ordinal)
                        || step.StartsWith("leave:", StringComparison.Ordinal);
                    if (!leaveStep && !ReferenceEquals(layout.QaDiff?.QaEditor, editorView))
                        throw new InvalidOperationException($"{EditorRunFlag}: the editor's text was dropped before '{step}'");
                    var entry = new EditorStep { Step = step };
                    result.Steps.Add(entry);
                    if (step.StartsWith("answer:", StringComparison.Ordinal))
                    {
                        LeaveDialog.QaNextAnswer = step["answer:".Length..] switch
                        {
                            "save" => LeaveAnswer.Save,
                            "dontsave" => LeaveAnswer.DontSave,
                            "cancel" => LeaveAnswer.Cancel,
                            _ => throw new ArgumentException($"{EditorRunFlag}: '{step}' must be answer:<save|dontsave|cancel>"),
                        };
                    }
                    else if (step.StartsWith("leave:", StringComparison.Ordinal))
                    {
                        await LeaveAsync(entry, step["leave:".Length..]);
                    }
                    else if (step.StartsWith("insert@", StringComparison.Ordinal))
                    {
                        int at = step.IndexOf(':', StringComparison.Ordinal);
                        if (at < 0 || at == step.Length - 1)
                            throw new ArgumentException($"{EditorRunFlag}: '{step}' must be insert@<line>:<text>");
                        string text = step[(at + 1)..];
                        await KeyAsync(entry, ParseLine(step["insert@".Length..at], step), () => editorView.TypeText(text));
                    }
                    else if (step.StartsWith("delete@", StringComparison.Ordinal))
                    {
                        await KeyAsync(entry, ParseLine(step["delete@".Length..], step), editorView.QaDeleteForward);
                    }
                    else if (step == "undo")
                    {
                        if (editorView.CanUndoText)
                            wanted = applied + 1;
                        editorView.UndoText();
                    }
                    else if (step == "state")
                    {
                        await StateAsync(entry);
                    }
                    else if (step == "colours")
                    {
                        await ColoursAsync();
                    }
                    else if (step is "save" or "keepmine")
                    {
                        await SaveAsync(entry, step == "save" ? session.SaveEditorAsync() : session.KeepMineAsync());
                    }
                    else if (step == "reload")
                    {
                        await ReloadAsync(entry);
                    }
                    else if (step == "diskchange")
                    {
                        NoteEditor(entry);
                    }
                    else if (StepMs(step, "wait-file ") is { } fileMs)
                    {
                        await WaitFileAsync(entry, fileMs);
                    }
                    else if (StepMs(step, "wait-refresh ") is { } refreshMs)
                    {
                        await WaitRefreshAsync(refreshMs);
                    }
                    else if (StepMs(step, "sleep ") is { } ms)
                    {
                        await Task.Delay(ms);
                    }
                    else
                    {
                        throw new ArgumentException($"{EditorRunFlag}: unknown step '{step}' (insert@<line>:<text>, "
                            + "delete@<line>, undo, state, colours, save, keepmine, reload, diskchange, wait-file <ms>, "
                            + "wait-refresh <ms>, sleep <ms>, answer:<save|dontsave|cancel> or "
                            + "leave:<file:<path>|tool:history|esc>)");
                    }

                    if (step is "save" or "keepmine" or "reload" or "undo" || step.StartsWith("insert@", StringComparison.Ordinal)
                        || step.StartsWith("delete@", StringComparison.Ordinal))
                    {
                        sinceLoad = session.Editor?.LoadId;
                    }
                }

                // Edits not saved by a save or keepmine step stay in the editor; the last one's colours are awaited.
                await ColoursAsync();
                result.Ok = true;

                async Task KeyAsync(EditorStep entry, int line, Action key)
                {
                    // The edit before is coloured first, so a late pass of it never counts for this key.
                    await ColoursAsync();
                    editorView.SelectMatch(LineStart(editorView.CurrentText, line), 0);
                    await QaTabProbes.FramesAsync(QuietFrames);
                    long? paintedAt = null;
                    void OnFrame(object? sender, object e)
                    {
                        if (paintedAt is not null)
                            return;
                        paintedAt = Stopwatch.GetTimestamp();
                        entry.UndoDepthAtKey = editorView.UndoDepth;
                    }

                    wanted = applied + 1;
                    CompositionTarget.Rendering += OnFrame;
                    try
                    {
                        key();
                        await ColoursAsync();
                    }
                    finally
                    {
                        CompositionTarget.Rendering -= OnFrame;
                    }

                    long keyAt = editorView.LastKeyTimestamp;
                    if (paintedAt is not { } painted)
                        throw new InvalidOperationException($"{EditorRunFlag}: no frame was drawn after '{entry.Step}'");
                    entry.KeyToPaintMs = Ms(painted - keyAt);
                    entry.KeyToColoursMs = Ms(reachedAt - keyAt);
                    entry.UndoDepth = editorView.UndoDepth;
                }

                async Task StateAsync(EditorStep entry)
                {
                    if (session.Editor?.Content is not EditorContent.Text loaded)
                        throw new InvalidOperationException($"{EditorRunFlag}: the editor holds no loaded text");
                    byte[] bytes = loaded.Codec.Encode(editorView.GetLfText());
                    // Read after the text: a change event without a change is no undo step once read.
                    entry.UndoDepth = editorView.UndoDepth;
                    entry.CanUndo = editorView.CanUndoText;
                    byte[]? disk = await DiskAsync();
                    entry.BytesEqualDisk = disk is not null && bytes.AsSpan().SequenceEqual(disk);
                    entry.Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    entry.Length = bytes.Length;
                }

                // save, keepmine: the save's end (bounded), then the editor's state and the file on disk (its SHA-256
                // and length; none when it is gone) and whether the text encodes to it.
                async Task SaveAsync(EditorStep entry, Task<bool> save)
                {
                    if (await Task.WhenAny(save, Task.Delay(WatchLimit)) != save)
                        throw new TimeoutException($"{EditorRunFlag}: '{entry.Step}' did not end within {WatchLimit.TotalSeconds} s");
                    entry.Saved = await save;
                    if (entry.Saved == false)
                        entry.Refused = true;
                    var since = Stopwatch.StartNew();
                    while (session.Editor is { Saving: true })
                    {
                        if (since.Elapsed > WatchLimit)
                            throw new TimeoutException($"{EditorRunFlag}: the editor still saves after '{entry.Step}'");
                        await Task.Delay(5);
                    }

                    NoteEditor(entry);
                    if (session.Editor?.Content is not EditorContent.Text loaded)
                        throw new InvalidOperationException($"{EditorRunFlag}: the editor holds no loaded text");
                    byte[] bytes = loaded.Codec.Encode(editorView.GetLfText());
                    if (await DiskAsync() is not { } disk)
                    {
                        entry.BytesEqualDisk = false;
                        return;
                    }

                    entry.BytesEqualDisk = bytes.AsSpan().SequenceEqual(disk);
                    entry.Sha256 = Convert.ToHexStringLower(SHA256.HashData(disk));
                    entry.Length = disk.Length;
                }

                // reload: the notice's Reload drops the view; the new load's view is taken as the open takes it.
                async Task ReloadAsync(EditorStep entry)
                {
                    if (session.Editor is not { Saving: false } before)
                        throw new InvalidOperationException($"{EditorRunFlag}: '{entry.Step}' needs an editor that is not saving");
                    editorView.ColoursApplied -= OnColours;
                    view = null;
                    wanted = applied + 1;
                    session.EditorChanged += OnEditorChanged;
                    try
                    {
                        session.ReloadEditor();
                        var since = Stopwatch.StartNew();
                        while (view is null || session.Editor is not { Content: EditorContent.Text } now
                               || now.LoadId == before.LoadId || applied < wanted)
                        {
                            if (session.Editor?.Content is EditorContent.Refused refused)
                                throw new InvalidOperationException($"{EditorRunFlag}: the reload was refused ({refused.Kind})");
                            if (since.Elapsed > LoadLimit)
                                throw new TimeoutException(
                                    $"{EditorRunFlag}: the reload did not show within {LoadLimit.TotalMinutes} minutes");
                            await Task.Delay(5);
                        }
                    }
                    finally
                    {
                        session.EditorChanged -= OnEditorChanged;
                    }

                    editorView = view;
                    NoteEditor(entry);
                }

                // wait-file: a disk check's outcome, a notice or a reload since the last acting step (bounded).
                async Task WaitFileAsync(EditorStep entry, int ms)
                {
                    var since = Stopwatch.StartNew();
                    while (session.Editor is not { DiskChange: not null } && session.Editor?.LoadId == sinceLoad)
                    {
                        if (since.ElapsedMilliseconds > ms)
                            throw new TimeoutException($"{EditorRunFlag}: '{entry.Step}' saw no change on disk");
                        await Task.Delay(5);
                    }

                    entry.Reloaded = session.Editor?.LoadId != sinceLoad;
                    NoteEditor(entry);
                    // Reported: a later wait-file waits for a newer change.
                    sinceLoad = session.Editor?.LoadId;
                }

                // wait-refresh: a status read asked for now and applied (bounded); its disk check reads on after it.
                async Task WaitRefreshAsync(int ms)
                {
                    int reads = session.StatusReads;
                    session.RefreshStatus();
                    var since = Stopwatch.StartNew();
                    while (session.StatusReads == reads)
                    {
                        if (since.ElapsedMilliseconds > ms)
                            throw new TimeoutException($"{EditorRunFlag}: no status read within {ms} ms");
                        await Task.Delay(5);
                    }
                }

                // leave: the way out as a click takes it (the WIP row's file, File History of the edited file, Esc),
                // its prompt answered by the queued answer (the real prompt shows without one), awaited to its end
                // (bounded); then whether it asked, and the editor, the open file and the tool it left.
                async Task LeaveAsync(EditorStep entry, string target)
                {
                    int asked = LeaveDialog.QaAsked;
                    entry.Answer = LeaveDialog.QaNextAnswer?.ToString();
                    if (target.StartsWith("file:", StringComparison.Ordinal))
                        session.SelectFile(session.WipFileTarget(target["file:".Length..]));
                    else if (target == "tool:history")
                        session.SelectTool(new RepoTool.History(path, null, Follow: false));
                    else if (target == "esc")
                        layout.QaCloseDiff();
                    else
                        throw new ArgumentException($"{EditorRunFlag}: 'leave:{target}' must be leave:<file:<path>|tool:history|esc>");
                    Task leave = session.PendingLeave;
                    if (await Task.WhenAny(leave, Task.Delay(WatchLimit)) != leave)
                        throw new TimeoutException($"{EditorRunFlag}: 'leave:{target}' did not end within {WatchLimit.TotalSeconds} s");
                    entry.Prompted = LeaveDialog.QaAsked != asked;
                    if (!entry.Prompted.Value)
                        entry.Answer = null;
                    // Unused (no prompt): a later leave shows the real one unless answered again.
                    LeaveDialog.QaNextAnswer = null;
                    entry.EditorStillOpen = session.Editor is not null;
                    entry.Dirty = session.Editor?.Dirty;
                    entry.DiskChange = session.Editor?.DiskChange?.ToString();
                    entry.ShownFile = session.OpenFile?.File.Path;
                    entry.Tool = session.OpenTool?.GetType().Name;
                }

                // diskchange (and after the steps above): the editor's notice and unsaved state.
                void NoteEditor(EditorStep entry)
                {
                    if (session.Editor is not { } editor)
                        throw new InvalidOperationException($"{EditorRunFlag}: the editor of '{path}' closed");
                    entry.DiskChange = editor.DiskChange?.ToString();
                    entry.Dirty = editor.Dirty;
                }

                async Task<byte[]?> DiskAsync()
                {
                    string file = Path.Combine(session.WorktreeRoot, path);
                    return await Task.Run(() =>
                    {
                        try
                        {
                            return File.ReadAllBytes(file);
                        }
                        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                        {
                            return (byte[]?)null;
                        }
                    });
                }
            }
            catch (Exception error)
            {
                result.Error = error.Message;
                Write("editor-run.json", result);
                throw;
            }
            finally
            {
                if (view is not null)
                    view.ColoursApplied -= OnColours;
            }

            Write("editor-run.json", result);

            async Task ColoursAsync()
            {
                var since = Stopwatch.StartNew();
                while (applied < wanted)
                {
                    if (since.Elapsed > WatchLimit)
                        throw new TimeoutException(
                            $"{EditorRunFlag}: the colours were not applied within {WatchLimit.TotalSeconds} s");
                    await Task.Delay(5);
                }
            }

            static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 1);

            // "<name><ms>": the milliseconds; null for another step.
            static int? StepMs(string step, string name) =>
                step.StartsWith(name, StringComparison.Ordinal)
                && int.TryParse(step[name.Length..].Trim(), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int ms)
                    ? ms
                    : null;

            static int ParseLine(string value, string step) =>
                int.TryParse(value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int line) && line > 0
                    ? line
                    : throw new ArgumentException($"{EditorRunFlag}: '{step}' needs a line number from 1");

            static int LineStart(string text, int line)
            {
                int at = 0;
                for (int n = 1; n < line; n++)
                {
                    int next = text.IndexOf('\n', at);
                    if (next < 0)
                        throw new ArgumentException($"{EditorRunFlag}: the file has no line {line}");
                    at = next + 1;
                }

                return at;
            }
        }

        /// <summary>The kinds of <c>-HistqOpRun</c>'s steps.</summary>
        private static readonly string[] OpKinds =
        [
            "commit", "amend", "edit-message", "stage", "unstage", "discard", "stash-save", "stash-apply", "stash-pop",
            "stash-drop", "checkout", "branch-create", "branch-rename", "branch-delete", "tag-create", "tag-delete",
            "reset", "merge", "ff", "rebase", "pick", "revert", "continue", "abort", "skip", "resolve", "undo", "redo",
            "state", "fetch-all", "fetch", "fetch-tag", "remote-tags", "bg-fetch",
        ];

        /// <summary>The <c>-HistqOpRun</c> steps that run on their own <see cref="GitOperations"/>
        /// (<see cref="RunFetchStepAsync"/>).</summary>
        private static readonly string[] FetchKinds = ["fetch-all", "fetch", "fetch-tag", "remote-tags", "bg-fetch"];

        /// <summary>One <c>-HistqOpRun</c> step: its text, its kind, the path of a stage, unstage or discard (the rest of
        /// the step) and the rest split at spaces (the arguments of a checkout, branch, tag or reset step).</summary>
        private sealed record OpStepSpec(string Text, string Kind, string? Path, string[] Args);

        /// <summary>A checkout step's <c>&lt;ref&gt; [as &lt;local&gt;] [stash|carry]</c>; null when malformed. The mode
        /// is null when not given (the step carries, as the App's checkouts that do not stash).</summary>
        private static (string Ref, string? Local, GitOperations.AutostashMode? Mode)? OpCheckoutArgs(string[] args)
        {
            if (args.Length == 0)
                return null;
            int i = 1;
            string? local = null;
            if (i < args.Length && args[i] == "as")
            {
                if (i + 1 >= args.Length)
                    return null;
                local = args[i + 1];
                i += 2;
            }

            GitOperations.AutostashMode? mode = null;
            if (i < args.Length)
            {
                mode = args[i] switch
                {
                    "stash" => GitOperations.AutostashMode.Stash,
                    "carry" => GitOperations.AutostashMode.Carry,
                    _ => null,
                };
                if (mode is null)
                    return null;
                i++;
            }

            return i == args.Length ? (args[0], local, mode) : null;
        }

        /// <summary>A branch-create step's <c>&lt;name&gt; [&lt;from&gt;] [checkout]</c> (from HEAD when not given);
        /// null when malformed.</summary>
        private static (string Name, string From, bool Checkout)? OpBranchCreateArgs(string[] args)
        {
            bool checkout = args.Length > 1 && args[^1] == "checkout";
            int rest = args.Length - (checkout ? 1 : 0);
            return rest is 1 or 2 ? (args[0], rest == 2 ? args[1] : "HEAD", checkout) : null;
        }

        /// <summary>A step's arguments fit its kind (<see cref="ParseOpRun"/>).</summary>
        private static bool OpArgsFit(string kind, string? path, string[] args) => kind switch
        {
            "stage" or "unstage" or "discard" => !string.IsNullOrEmpty(path),
            "checkout" => OpCheckoutArgs(args) is not null,
            "branch-create" => OpBranchCreateArgs(args) is not null,
            "branch-rename" => args.Length == 2,
            "branch-delete" => args.Length == 1 || (args.Length == 2 && args[1] == "force"),
            "tag-create" => args.Length >= 1,
            "tag-delete" => args.Length == 1,
            "reset" => args.Length == 2 && args[0] is "soft" or "mixed" or "hard",
            "merge" => args.Length == 1 || (args.Length == 2 && args[1] is "ff" or "ff-only" or "no-ff"),
            "ff" => args.Length == 2,
            "rebase" => args.Length == 1 || (args.Length == 2 && args[1] == "stash"),
            "pick" or "revert" => args.Length == 1 || (args.Length == 2 && OpMainline(args[1]) is not null),
            "resolve" => args.Length == 2 && args[1] is "ours" or "theirs",
            "fetch-all" or "bg-fetch" => args.Length == 0 || (args.Length == 1 && args[0] == "prune"),
            "fetch" => args.Length == 1 || (args.Length == 2 && args[1] == "prune"),
            "fetch-tag" => args.Length == 2,
            "remote-tags" => args.Length == 1,
            _ => args.Length == 0,
        };

        /// <summary>A pick or revert step's mainline parent (1-based); null when <paramref name="text"/> is not a
        /// positive number.</summary>
        private static int? OpMainline(string text) =>
            int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out int mainline) && mainline >= 1
                ? mainline
                : null;

        /// <summary><c>-HistqOpRun</c>: the steps in order (<see cref="RunOpStepAsync"/>, <see cref="ReadOpStateAsync"/>),
        /// each write awaited until the tab is idle again, written to op-run.json with the steps done so far and the error
        /// when one fails (then thrown on).</summary>
        private async Task OpRunAsync(RepoLayoutView layout, string spec)
        {
            var result = new OpRunResult { Spec = spec };
            RepoTabSession session = layout.QaSession;
            OpStep? current = null;
            void OnFailed(string title, string detail)
            {
                if (current is not null)
                    current.Toast ??= title + ": " + detail;
            }

            void OnSucceeded(string title)
            {
                if (current is not null)
                    current.Success ??= title;
            }

            session.WriteFailed += OnFailed;
            session.OperationSucceeded += OnSucceeded;
            try
            {
                List<OpStepSpec> steps = ParseOpRun(spec);
                if (session.QaGit is not ({ } runner, { } environment))
                    throw new InvalidOperationException("the session has no git runner");
                string root = session.WorktreeRoot;
                Profile? profile = steps.Any(step => FetchKinds.Contains(step.Kind, StringComparer.Ordinal))
                    ? FetchProfile(_sshKey)
                    : null;
                await QaTabProbes.FramesAsync(QuietFrames);
                // The tab's profile bound first (out of the write lane), so the steps write with it.
                if (await Task.WhenAny(session.ProfileResolved, Task.Delay(StepLimit)) != session.ProfileResolved)
                {
                    throw new TimeoutException(
                        $"{OpRunFlag}: the tab's profile was not bound {StepLimit.TotalMinutes} minutes after the start");
                }

                result.ProfileId = session.ProfileId;
                result.ProfileMissing = session.MissingProfileName is not null;
                await OpIdleAsync(session, "the start");
                string? after = null;
                for (int index = 0; index < steps.Count; index++)
                {
                    OpStepSpec step = steps[index];
                    current = new OpStep { Index = index, Step = step.Text };
                    result.Steps.Add(current);
                    var clock = Stopwatch.StartNew();
                    if (step.Kind == "state")
                    {
                        current.After = after;
                        current.State = await Task.Run(() => ReadOpStateAsync(runner, environment, root));
                        current.Result = "ok";
                    }
                    else if (FetchKinds.Contains(step.Kind, StringComparer.Ordinal))
                    {
                        OpStep record = current;
                        Task<bool> fetch = Task.Run(() => RunFetchStepAsync(step, record, runner, environment, root, profile));
                        if (await Task.WhenAny(fetch, Task.Delay(StepLimit)) != fetch)
                        {
                            throw new TimeoutException(
                                $"{OpRunFlag}: '{step.Text}' did not end within {StepLimit.TotalMinutes} minutes");
                        }

                        current.Result = await fetch ? "ok" : "false";
                        after = step.Text;
                    }
                    else
                    {
                        bool done = await RunOpStepAsync(session, step, current, (runner, environment, root));
                        await OpIdleAsync(session, $"'{step.Text}'");
                        current.Result = done ? "ok" : "false";
                        after = step.Text;
                    }

                    current.Ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                }

                current = null;
                result.Ok = result.Steps.All(entry => entry.Result == "ok");
            }
            catch (Exception error)
            {
                if (current is not null)
                    current.Result = "error";
                result.Error = error.Message;
                Write("op-run.json", result);
                throw;
            }
            finally
            {
                session.WriteFailed -= OnFailed;
                session.OperationSucceeded -= OnSucceeded;
            }

            Write("op-run.json", result);
        }

        /// <summary><c>-HistqOpRun</c>'s steps, blank ones skipped; throws on an unknown one or a missing or extra
        /// path.</summary>
        private static List<OpStepSpec> ParseOpRun(string spec)
        {
            List<OpStepSpec> steps = [];
            foreach (string part in spec.Split(';'))
            {
                string text = part.Trim();
                if (text.Length == 0)
                    continue;
                int space = text.IndexOf(' ', StringComparison.Ordinal);
                string kind = space < 0 ? text : text[..space];
                string? path = space < 0 ? null : text[(space + 1)..].Trim();
                string[] args = path?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
                if (!OpKinds.Contains(kind, StringComparer.Ordinal) || !OpArgsFit(kind, path, args))
                {
                    throw new ArgumentException($"{OpRunFlag}: '{text}' must be commit, amend, edit-message, stage <path>, "
                        + "unstage <path>, discard <path>, stash-save, stash-apply, stash-pop, stash-drop, "
                        + "checkout <ref> [as <local>] [stash|carry], branch-create <name> [<from>] [checkout], "
                        + "branch-rename <old> <new>, branch-delete <name> [force], tag-create <name> [<at> [message…]], "
                        + "tag-delete <name>, reset <soft|mixed|hard> <rev>, merge <rev> [ff|ff-only|no-ff], "
                        + "ff <branch> <source>, rebase <upstream> [stash], pick <rev> [<mainline>], "
                        + "revert <rev> [<mainline>], continue, abort, skip, resolve <path> <ours|theirs>, undo, redo, "
                        + "state, fetch-all [prune], fetch <remote> [prune], fetch-tag <remote> <tag>, "
                        + "remote-tags <remote> or bg-fetch [prune]");
                }

                steps.Add(new OpStepSpec(text, kind, path, args));
            }

            return steps.Count > 0 ? steps : throw new ArgumentException($"{OpRunFlag} has no steps");
        }

        /// <summary>A write step through the session's own call, awaited (at most <see cref="StepLimit"/>); true when it
        /// went through. An undo or redo that stays off, or a stash step without a stash, is false without a call. A
        /// checkout's ref and a reset's branch are read with <paramref name="git"/> (the refs handed out can lag the
        /// steps before).</summary>
        private static async Task<bool> RunOpStepAsync(
            RepoTabSession session, OpStepSpec step, OpStep record,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            Task<bool> write;
            if (step.Kind is "undo" or "redo")
            {
                bool redo = step.Kind == "redo";
                HistoryAvailability availability = await OpAvailabilityAsync(session, redo);
                record.Message = availability.ToolTip;
                if (!availability.IsEnabled)
                    return false;
                write = redo ? session.RedoAsync(null) : session.UndoAsync(null);
            }
            else if (step.Kind is "stash-apply" or "stash-pop" or "stash-drop")
            {
                if (session.NewestStash is not { } stash)
                {
                    record.Message = "no stash";
                    return false;
                }

                record.Stash = stash.Hash;
                write = step.Kind switch
                {
                    "stash-apply" => session.ApplyStashAsync(stash.Hash, stash.Selector),
                    "stash-pop" => session.PopStashAsync(stash.Hash, stash.Selector),
                    _ => session.DropStashAsync(stash.Hash, stash.Selector),
                };
            }
            else if (step.Kind is "checkout" or "branch-create" or "branch-delete" or "tag-create" or "reset" or "merge"
                     or "ff" or "rebase" or "pick" or "revert" or "resolve")
            {
                write = step.Kind switch
                {
                    "checkout" => OpCheckoutAsync(session, step, git),
                    "branch-create" => OpCreateBranchAsync(session, step, git),
                    "branch-delete" => OpDeleteBranchAsync(session, step.Args[0], step.Args.Length == 2, record),
                    "tag-create" => OpCreateTagAsync(session, step, git),
                    "merge" => OpMergeAsync(session, step, git),
                    "ff" => OpFastForwardAsync(session, step, git),
                    "rebase" => OpRebaseAsync(session, step, git),
                    "pick" or "revert" => OpPickOrRevertAsync(session, step, git),
                    "resolve" => OpResolveAsync(session, step, git, record),
                    _ => OpResetAsync(session, step, git),
                };
            }
            else if (step.Kind is "continue" or "abort" or "skip")
            {
                // The banner's step on the operation it shows: the session's state must be git's first.
                RepoState.Snapshot shown = await OpOperationShownAsync(session, git, $"'{step.Text}'");
                if (!shown.IsOperationInProgress)
                {
                    record.Message = "no operation in progress";
                    return false;
                }

                if (step.Kind == "continue" && shown.ConflictedPaths.Count > 0)
                {
                    // The banner's Continue is off: the step is false without a call.
                    record.Message = "conflicted: " + string.Join(", ", shown.ConflictedPaths);
                    return false;
                }

                write = step.Kind switch
                {
                    "continue" => session.ContinueOperationAsync(shown.Operation),
                    "abort" => session.AbortOperationAsync(shown.Operation),
                    _ => session.SkipOperationAsync(shown.Operation),
                };
            }
            else
            {
                string[] a = step.Args;
                write = step.Kind switch
                {
                    "branch-rename" => session.RenameBranchAsync(a[0], a[1]),
                    "tag-delete" => session.DeleteTagAsync(a[0]),
                    "commit" => session.CommitAsync(OpCommitMessage),
                    "amend" => session.AmendAsync(OpAmendMessage),
                    "edit-message" => session.EditHeadMessageAsync(OpEditMessage),
                    "stage" => session.StageAsync([step.Path!]),
                    "unstage" => session.UnstageAsync([step.Path!]),
                    "discard" => session.DiscardAsync([step.Path!]),
                    "stash-save" => session.StashAllAsync(),
                    _ => throw new ArgumentException($"{OpRunFlag}: unknown step '{step.Text}'"),
                };
            }

            if (await Task.WhenAny(write, Task.Delay(StepLimit)) != write)
                throw new TimeoutException($"{OpRunFlag}: '{step.Text}' did not end within {StepLimit.TotalMinutes} minutes");
            return await write;
        }

        /// <summary>
        /// A checkout step: a local branch (<c>show-ref refs/heads/&lt;ref&gt;</c>) through
        /// <see cref="RepoTabSession.CheckoutBranchAsync"/>; else a remote branch (<c>refs/remotes/&lt;ref&gt;</c>)
        /// through <see cref="RepoTabSession.CheckoutTrackingAsync"/>, as <c>as &lt;local&gt;</c> or its name without the
        /// remote; else any revision (a tag, a hash, <c>HEAD~1</c>) detached through
        /// <see cref="RepoTabSession.CheckoutCommitAsync"/>, which always carries (a <c>stash</c> there is refused).
        /// Without a mode the changes are carried.
        /// </summary>
        private static async Task<bool> OpCheckoutAsync(
            RepoTabSession session, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            (string name, string? local, GitOperations.AutostashMode? given) = OpCheckoutArgs(step.Args)!.Value;
            GitOperations.AutostashMode mode = given ?? GitOperations.AutostashMode.Carry;
            if (local is null && await OpRefExistsAsync(git, "refs/heads/" + name))
                return await session.CheckoutBranchAsync(name, mode);
            if (await OpRefExistsAsync(git, "refs/remotes/" + name))
            {
                RemoteBranch? remote = session.ShownRefs?.RemoteBranches.FirstOrDefault(
                    branch => string.Equals(branch.Name, name, StringComparison.Ordinal));
                int slash = name.IndexOf('/', StringComparison.Ordinal);
                local ??= remote is not null ? CheckoutFlow.LocalName(remote) : slash < 0 ? name : name[(slash + 1)..];
                return await session.CheckoutTrackingAsync(name, local, mode);
            }

            if (local is not null || given == GitOperations.AutostashMode.Stash)
            {
                throw new ArgumentException(
                    $"{OpRunFlag}: '{step.Text}': 'as' needs a remote branch, and a detached checkout cannot stash");
            }

            return await session.CheckoutCommitAsync(name, name);
        }

        /// <summary>A branch-create step, from its revision's commit (as the menu passes it).</summary>
        private static async Task<bool> OpCreateBranchAsync(
            RepoTabSession session, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            (string name, string from, bool checkout) = OpBranchCreateArgs(step.Args)!.Value;
            return await session.CreateBranchAsync(name, await OpCommitOfAsync(git, from, step), checkout);
        }

        /// <summary>A tag-create step, at its revision's commit (as the menu passes it); annotated with the words after
        /// it.</summary>
        private static async Task<bool> OpCreateTagAsync(
            RepoTabSession session, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            string[] a = step.Args;
            string at = await OpCommitOfAsync(git, a.Length > 1 ? a[1] : "HEAD", step);
            return await session.CreateTagAsync(a[0], at, a.Length > 2 ? string.Join(' ', a[2..]) : null);
        }

        /// <summary><paramref name="revision"/>'s commit id (<c>rev-parse --verify &lt;rev&gt;^{commit}</c>); throws
        /// when it names none.</summary>
        private static async Task<string> OpCommitOfAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string revision, OpStepSpec step)
        {
            GitResult result = await git.Runner.RunAsync(
                ["rev-parse", "-q", "--verify", "--end-of-options", revision + "^{commit}"], git.Root, git.Env, null,
                timeout: WatchLimit, allowedExitCodes: [0, 1]);
            return result.ExitCode == 0
                ? result.Text.Trim()
                : throw new ArgumentException($"{OpRunFlag}: '{step.Text}': {revision} names no commit");
        }

        /// <summary>A branch-delete step (<c>-d</c>, or <c>-D</c> with <paramref name="force"/>); a refused <c>-d</c>
        /// is false with <c>message</c> "not merged".</summary>
        private static async Task<bool> OpDeleteBranchAsync(RepoTabSession session, string name, bool force, OpStep record)
        {
            RepoTabSession.DeleteBranchOutcome outcome = await session.DeleteBranchAsync(name, force);
            record.Message = outcome switch
            {
                RepoTabSession.DeleteBranchOutcome.NotMerged => "not merged",
                RepoTabSession.DeleteBranchOutcome.Failed => "failed",
                _ => null,
            };
            return outcome == RepoTabSession.DeleteBranchOutcome.Deleted;
        }

        /// <summary>A reset step: the current branch (<c>symbolic-ref</c>; none when detached) reset to the revision's
        /// commit (as the menu passes it), the revision as its label.</summary>
        private static async Task<bool> OpResetAsync(
            RepoTabSession session, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            GitOperations.ResetMode mode = step.Args[0] switch
            {
                "soft" => GitOperations.ResetMode.Soft,
                "mixed" => GitOperations.ResetMode.Mixed,
                _ => GitOperations.ResetMode.Hard,
            };
            // The full ref name (--short gives heads/x when a tag has the same name): the reset checks HEAD by it.
            GitResult head = await git.Runner.RunAsync(
                ["symbolic-ref", "-q", "HEAD"], git.Root, git.Env, null, timeout: WatchLimit,
                allowedExitCodes: [0, 1]);
            string? branch = head.ExitCode == 0 ? head.Text.Trim()["refs/heads/".Length..] : null;
            return await session.ResetAsync(await OpCommitOfAsync(git, step.Args[1], step), mode, step.Args[1], branch);
        }

        /// <summary>A merge step: the revision (<see cref="OpRevisionAsync"/>, named as given) merged into the checked-out
        /// branch (<c>symbolic-ref</c>; a detached HEAD fails the run) with the mode given, "Fast-forward if possible"
        /// (the menu's first) when none, as the "Merge X into Y" submenu calls it.</summary>
        private static async Task<bool> OpMergeAsync(
            RepoTabSession session, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            string[] a = step.Args;
            string into = await OpCurrentBranchAsync(git)
                ?? throw new ArgumentException($"{OpRunFlag}: '{step.Text}': HEAD is detached, a merge needs a branch");
            GitOperations.MergeMode mode = a.Length < 2
                ? GitOperations.MergeMode.FastForward
                : a[1] switch
                {
                    "ff-only" => GitOperations.MergeMode.FastForwardOnly,
                    "no-ff" => GitOperations.MergeMode.NoFastForward,
                    _ => GitOperations.MergeMode.FastForward,
                };
            return await session.MergeAsync(await OpRevisionAsync(git, a[0], step), a[0], into, mode);
        }

        /// <summary>An ff step: the local branch fast-forwarded to the source (<see cref="OpRevisionAsync"/>, named as
        /// given) without a checkout, as "Fast-forward X to Y"; not journaled, refused when they diverged.</summary>
        private static async Task<bool> OpFastForwardAsync(
            RepoTabSession session, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git) =>
            await session.FastForwardAsync(step.Args[0], await OpRevisionAsync(git, step.Args[1], step), step.Args[1]);

        /// <summary>A rebase step: the checked-out branch rebased onto the upstream (<see cref="OpRevisionAsync"/>),
        /// titled as the menu's "Rebase X onto Y"; <c>stash</c> is the Stash &amp; Rebase prompt's answer (without it
        /// git refuses a dirty tree).</summary>
        private static async Task<bool> OpRebaseAsync(
            RepoTabSession session, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            string[] a = step.Args;
            string current = await OpCurrentBranchAsync(git) ?? "HEAD";
            return await session.RebaseAsync(
                await OpRevisionAsync(git, a[0], step), $"Rebase {current} onto {a[0]}", autostash: a.Length == 2);
        }

        /// <summary>A pick or revert step: the revision's commit (as the commit menu passes it), a merge relative to the
        /// mainline parent given (the menu's question).</summary>
        private static async Task<bool> OpPickOrRevertAsync(
            RepoTabSession session, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            string[] a = step.Args;
            string commit = await OpCommitOfAsync(git, a[0], step);
            int? mainline = a.Length == 2 ? OpMainline(a[1]) : null;
            return step.Kind == "pick"
                ? await session.CherryPickAsync(commit, mainline)
                : await session.RevertAsync(commit, mainline);
        }

        /// <summary>
        /// A resolve step (QA only, no App path: the conflict editor comes in M7): the conflicted file's side as git
        /// names it (<c>checkout --ours|--theirs</c>; in a rebase "ours" is the branch being rebased onto), then
        /// <c>add</c>, both in the write lane as plain git calls (no link check: fixtures only), then the status is read
        /// again and the step waits until the session shows git's operation state. A git refusal is false with
        /// <c>message</c>.
        /// </summary>
        private static async Task<bool> OpResolveAsync(
            RepoTabSession session, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, OpStep record)
        {
            string path = step.Args[0];
            string side = "--" + step.Args[1];
            string? refused = await git.Runner.MutateAsync<string?>(async ct =>
            {
                try
                {
                    await git.Runner.RunAsync(["--literal-pathspecs", "checkout", side, "--", path], git.Root, git.Env,
                        null, timeout: WatchLimit, ct: ct).ConfigureAwait(false);
                    await git.Runner.RunAsync(["--literal-pathspecs", "add", "--", path], git.Root, git.Env, null,
                        timeout: WatchLimit, ct: ct).ConfigureAwait(false);
                    return null;
                }
                catch (GitError error)
                {
                    return error.Message;
                }
            });
            record.Message = refused;
            session.RefreshStatus();
            await OpOperationShownAsync(session, git, $"'{step.Text}'");
            return refused is null;
        }

        /// <summary>A step's revision as the menus pass it: a local or remote branch's full ref
        /// (<c>refs/heads/x</c>, <c>refs/remotes/origin/x</c>: git's merge message names it), else the commit id
        /// (<see cref="OpCommitOfAsync"/>).</summary>
        private static async Task<string> OpRevisionAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string revision, OpStepSpec step)
        {
            foreach (string prefix in new[] { "refs/heads/", "refs/remotes/" })
            {
                if (await OpRefExistsAsync(git, prefix + revision))
                    return prefix + revision;
            }

            return await OpCommitOfAsync(git, revision, step);
        }

        /// <summary>The checked-out branch's name (<c>symbolic-ref</c>); null when HEAD is detached.</summary>
        private static async Task<string?> OpCurrentBranchAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            GitResult head = await git.Runner.RunAsync(
                ["symbolic-ref", "-q", "HEAD"], git.Root, git.Env, null, timeout: WatchLimit, allowedExitCodes: [0, 1]);
            string name = head.Text.Trim();
            return head.ExitCode == 0 && name.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? name["refs/heads/".Length..]
                : null;
        }

        /// <summary>
        /// Git's operation in progress and conflicted paths now (<see cref="RepoState.ReadAsync"/>), once the session
        /// shows the same (<see cref="RepoTabSession.OperationState"/>, the banner's state): when it does not yet, the
        /// status is read again and the step waits (each OperationStateChanged and Loaded) up to
        /// <see cref="SettleLimit"/>; throws after that.
        /// </summary>
        private static async Task<RepoState.Snapshot> OpOperationShownAsync(
            RepoTabSession session, (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git,
            string what)
        {
            RepoState.Snapshot truth = await RepoState.ReadAsync(git.Runner, git.Root, git.Env);
            bool Shown() =>
                session.OperationState is { } shown && shown.Operation == truth.Operation
                && shown.ConflictedPaths.SequenceEqual(truth.ConflictedPaths, StringComparer.Ordinal);
            if (Shown())
                return truth;
            var matched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Check()
            {
                if (Shown())
                    matched.TrySetResult();
            }

            void OnLoaded(GraphData _) => Check();
            session.OperationStateChanged += Check;
            session.Loaded += OnLoaded;
            try
            {
                session.RefreshStatus();
                Check();
                await Task.WhenAny(matched.Task, Task.Delay(SettleLimit));
            }
            finally
            {
                session.OperationStateChanged -= Check;
                session.Loaded -= OnLoaded;
            }

            return Shown()
                ? truth
                : throw new TimeoutException($"{OpRunFlag}: the tab did not show git's {truth.Operation} with "
                    + $"{truth.ConflictedPaths.Count} conflicted paths {SettleLimit.TotalSeconds} s after {what}");
        }

        /// <summary><paramref name="refName"/> (full) exists (<c>show-ref --verify</c>).</summary>
        private static async Task<bool> OpRefExistsAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string refName)
        {
            GitResult result = await git.Runner.RunAsync(
                ["show-ref", "--verify", "--quiet", refName], git.Root, git.Env, null, timeout: WatchLimit,
                allowedExitCodes: [0, 1]);
            return result.ExitCode == 0;
        }

        /// <summary>Undo's (or Redo's) availability without a window; one that is off is waited for (each
        /// HistoryChanged) up to <see cref="SettleLimit"/>, as the journal's titles may not be read yet.</summary>
        private static async Task<HistoryAvailability> OpAvailabilityAsync(RepoTabSession session, bool redo)
        {
            if (session.Availability(redo, null) is { IsEnabled: true } now)
                return now;
            var enabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged()
            {
                if (session.Availability(redo, null).IsEnabled)
                    enabled.TrySetResult();
            }

            session.HistoryChanged += OnChanged;
            try
            {
                OnChanged();
                await Task.WhenAny(enabled.Task, Task.Delay(SettleLimit));
            }
            finally
            {
                session.HistoryChanged -= OnChanged;
            }

            return session.Availability(redo, null);
        }

        /// <summary>Waits until no write of the tab runs (its end's journal read included), no stash write's refresh
        /// is pending, no checkout shows as running (<see cref="RepoTabSession.CheckingOut"/>: until its refs are
        /// handed out) and no banner step runs (<see cref="RepoTabSession.RunningOperationStep"/>: until data read after
        /// it is handed out), checked again on each WritesChanged, HistoryChanged, OperationStateChanged and Loaded;
        /// throws after <see cref="StepLimit"/>.</summary>
        private static async Task OpIdleAsync(RepoTabSession session, string what)
        {
            bool Idle() =>
                !session.IsWriting && !session.StashesStale && session.CheckingOut is null
                && session.RunningOperationStep is null;
            if (Idle())
                return;
            var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Check()
            {
                if (Idle())
                    idle.TrySetResult();
            }

            void OnLoaded(GraphData _) => Check();
            session.WritesChanged += Check;
            session.HistoryChanged += Check;
            session.OperationStateChanged += Check;
            session.Loaded += OnLoaded;
            try
            {
                Check();
                if (await Task.WhenAny(idle.Task, Task.Delay(StepLimit)) != idle.Task)
                {
                    throw new TimeoutException($"{OpRunFlag}: the tab still wrote, or its stashes were not read again, "
                        + $"{StepLimit.TotalMinutes} minutes after {what}");
                }
            }
            finally
            {
                session.WritesChanged -= Check;
                session.HistoryChanged -= Check;
                session.OperationStateChanged -= Check;
                session.Loaded -= OnLoaded;
            }
        }

        /// <summary><c>-HistqOpRun</c>'s <c>state</c>: HEAD, the index as a tree, the worktree's file hashes, the refs,
        /// the stash list, the operation in progress and the conflicted paths, read in the write lane (no write of the
        /// tab between them). Off the UI thread.</summary>
        private static Task<OpState> ReadOpStateAsync(GitRunner runner, IReadOnlyDictionary<string, string> env, string root) =>
            runner.MutateAsync(async _ =>
            {
                Task<GitResult> Git(IReadOnlyList<string> args, byte[]? stdin = null, int[]? allowed = null) =>
                    runner.RunAsync(args, root, env, stdin, timeout: WatchLimit, allowedExitCodes: allowed);
                static string[] Lines(GitResult result) =>
                    result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                var state = new OpState();
                GitResult head = await Git(["rev-parse", "--verify", "-q", "HEAD"], allowed: [0, 1]).ConfigureAwait(false);
                state.Head = head.ExitCode == 0 ? head.Text.Trim() : null;
                GitResult headRef = await Git(["symbolic-ref", "-q", "HEAD"], allowed: [0, 1]).ConfigureAwait(false);
                state.HeadRef = headRef.ExitCode == 0 ? headRef.Text.Trim() : null;
                // write-tree refuses an index with conflicts (a pop that stopped on them).
                GitResult tree = await Git(["write-tree"], allowed: [0, 1, 128]).ConfigureAwait(false);
                if (tree.ExitCode == 0)
                    state.IndexTree = tree.Text.Trim();
                else
                    state.IndexError = tree.StderrTail.Trim();

                // A path with conflicts is listed once per stage.
                GitResult listed = await Git(["ls-files", "-z", "--cached", "--others", "--exclude-standard"])
                    .ConfigureAwait(false);
                List<OpFile> hashed = [];
                foreach (string path in listed.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                {
                    string full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
                    var file = new OpFile { Path = path };
                    if (Directory.Exists(full))
                        file.Hash = "directory";
                    else if (!File.Exists(full))
                        file.Hash = "missing";
                    else
                        hashed.Add(file);
                    state.Worktree.Add(file);
                }

                if (hashed.Count > 0)
                {
                    byte[] input = Encoding.UTF8.GetBytes(string.Concat(hashed.Select(file => file.Path + "\n")));
                    string[] hashes = Lines(await Git(["hash-object", "--no-filters", "--stdin-paths"], input).ConfigureAwait(false));
                    if (hashes.Length != hashed.Count)
                        throw new InvalidOperationException($"{OpRunFlag}: hash-object gave {hashes.Length} hashes for {hashed.Count} files");
                    for (int i = 0; i < hashed.Count; i++)
                        hashed[i].Hash = hashes[i];
                }

                // NUL-separated: a branch without an upstream has an empty last field.
                foreach (string line in Lines(await Git(
                    ["for-each-ref", "--format=%(refname)%00%(objectname)%00%(upstream)", "refs/heads", "refs/tags",
                        "refs/stash"])
                    .ConfigureAwait(false)))
                {
                    string[] fields = line.Split('\0');
                    state.Refs.Add(new OpRef
                    {
                        Ref = fields[0],
                        Object = fields.Length > 1 ? fields[1] : null,
                        Upstream = fields.Length > 2 && fields[2].Length > 0 ? fields[2] : null,
                    });
                }

                state.Stashes = [.. Lines(await Git(["stash", "list", "--format=%H"]).ConfigureAwait(false))];
                RepoState.Snapshot operation = await RepoState.ReadAsync(runner, root, env).ConfigureAwait(false);
                state.Operation = operation.IsOperationInProgress
                    ? RepoTabSession.OperationName(operation.Operation)
                    : null;
                state.Conflicted = [.. operation.ConflictedPaths];
                return state;
            });

        /// <summary>The op-run fetch steps' profile: with <c>-HistqSshKey</c> a QA profile whose ssh key is that file
        /// (fully qualified and existing, else the run fails; the key is never read here), else none.</summary>
        private static Profile? FetchProfile(string? key)
        {
            if (key is null)
                return null;
            if (!Path.IsPathFullyQualified(key) || !File.Exists(key))
                throw new ArgumentException($"{SshKeyFlag} must be the full path of an existing key file");
            return new Profile(
                "QA", "#3B82F6", new ProfileIdentity("Histq QA", "qa@histq.invalid"), ssh: new ProfileSshKey.KeyFile(key));
        }

        /// <summary>
        /// A fetch step (<see cref="FetchKinds"/>) on its own <see cref="GitOperations"/>: the tab's runner and folder,
        /// <paramref name="profile"/>'s write environment over <paramref name="base"/>, no journal, no credentials,
        /// <see cref="NetLimit"/>. Records the remote and tag refs before and after, the tags returned and each typed
        /// failure (then false); any other exception fails the run. Off the UI thread.
        /// </summary>
        private static async Task<bool> RunFetchStepAsync(
            OpStepSpec step, OpStep record, GitRunner runner, IReadOnlyDictionary<string, string> @base, string root,
            Profile? profile)
        {
            var git = (runner, @base, root);
            string[] a = step.Args;
            bool prune = step.Kind switch
            {
                "fetch-all" or "bg-fetch" => a.Length == 1,
                "fetch" => a.Length == 2,
                _ => false,
            };
            var operations = new GitOperations(runner, root, profile, @base, networkTimeout: NetLimit);
            record.RefsBefore = await ReadFetchRefsAsync(git).ConfigureAwait(false);
            bool done = true;
            try
            {
                switch (step.Kind)
                {
                    case "fetch-all":
                        await operations.FetchAllAsync(prune).ConfigureAwait(false);
                        break;
                    case "fetch":
                        await operations.FetchAsync(a[0], prune).ConfigureAwait(false);
                        break;
                    case "fetch-tag":
                        await operations.FetchTagAsync(a[0], a[1]).ConfigureAwait(false);
                        break;
                    case "remote-tags":
                        IReadOnlyDictionary<string, string>? listed = await operations.RemoteTagsAsync(a[0]).ConfigureAwait(false);
                        if (listed is null)
                            record.Message = "pushes elsewhere";
                        else
                            record.Tags = [FetchTags(a[0], listed)];
                        break;
                    default:
                        record.Tags = FetchTagLists(await GitOperations.BackgroundFetchAllAsync(
                            prune, profile, @base, runner, root, timeout: NetLimit).ConfigureAwait(false));
                        break;
                }
            }
            catch (Exception error) when (error is GitError or GitOperationError or NetworkTokenWithheld
                                              or RemoteFetchFailure or GitInvocation.BackgroundFetchError)
            {
                done = false;
                record.Errors = FetchErrors(error);
                if (error is RemoteFetchFailure { Tags.Count: > 0 } failure)
                    record.Tags = FetchTagLists(failure.Tags);
                RecordHint(step, record, error);
            }

            record.RefsAfter = await ReadFetchRefsAsync(git).ConfigureAwait(false);
            return done;
        }

        /// <summary>The remote-tracking branches and tags with their objects (<c>for-each-ref refs/remotes
        /// refs/tags</c>), in git's order.</summary>
        private static async Task<List<OpRef>> ReadFetchRefsAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            GitResult result = await git.Runner.RunAsync(
                ["for-each-ref", "--format=%(refname)%00%(objectname)", "refs/remotes", "refs/tags"], git.Root, git.Env,
                null, timeout: WatchLimit).ConfigureAwait(false);
            return
            [
                .. result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(line => line.Split('\0'))
                    .Select(fields => new OpRef { Ref = fields[0], Object = fields.Length > 1 ? fields[1] : null }),
            ];
        }

        /// <summary>Each remote's tags, by remote name.</summary>
        private static List<OpRemoteTags> FetchTagLists(
            IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> tags) =>
            [.. tags.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => FetchTags(pair.Key, pair.Value))];

        /// <summary>One remote's tags, by name.</summary>
        private static OpRemoteTags FetchTags(string remote, IReadOnlyDictionary<string, string> tags) => new()
        {
            Remote = remote,
            Tags =
            [
                .. tags.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .Select(pair => new OpTag { Name = pair.Key, Object = pair.Value }),
            ],
        };

        /// <summary>A fetch step's typed failure: one entry, or one per failed remote of a
        /// <see cref="RemoteFetchFailure"/>; messages sanitized.</summary>
        private static List<OpFetchError> FetchErrors(Exception error)
        {
            if (error is not RemoteFetchFailure failure)
                return [FetchError(error)];
            List<OpFetchError> errors = [];
            foreach (RemoteFetchFailure.Failure entry in failure.Failures)
            {
                OpFetchError described = FetchError(entry.Error);
                described.Cause = described.Type;
                described.Type = nameof(RemoteFetchFailure);
                described.Remote = entry.Remote;
                errors.Add(described);
            }

            return errors;
        }

        /// <summary>
        /// What the app's failure toast would say for a failed fetch step's <paramref name="error"/> (the step ran on its
        /// own <see cref="GitOperations"/>, so the session's runner raised nothing): <c>failureKinds</c> (each error's
        /// kind, <c>HostKeyChanged</c> for a changed key), <c>hint</c> (<see cref="RepoTabSession.QaFailureHint"/>; none
        /// for bg-fetch, whose failure the app only logs) and <c>trustOffered</c> (<see cref="RepoTabSession.IsUnknownHostKey"/>
        /// for the steps whose session call has a retry, Fetch All, a remote's Fetch and Fetch Tag; never for
        /// remote-tags or bg-fetch, nor for a changed key) with <c>trustHost</c>, the host ssh named.
        /// </summary>
        private static void RecordHint(OpStepSpec step, OpStep record, Exception error)
        {
            record.FailureKinds =
            [
                .. (record.Errors ?? []).Select(entry => entry.KeyChanged == true
                    ? "HostKeyChanged"
                    : entry.Kind ?? entry.Cause ?? entry.Type ?? "unknown").Distinct(StringComparer.Ordinal),
            ];
            if (step.Kind != "bg-fetch")
                record.Hint = RepoTabSession.QaFailureHint(error);
            HostKeyTrust.Host? named = null;
            record.TrustOffered = step.Kind is "fetch-all" or "fetch" or "fetch-tag"
                && RepoTabSession.IsUnknownHostKey(error, out named, out _);
            if (record.TrustOffered == true && named is not null)
                record.TrustHost = DisplayText.Sanitize(named.KnownHostsName, 100);
        }

        private static OpFetchError FetchError(Exception error)
        {
            var described = new OpFetchError
            {
                Type = error.GetType().Name,
                Message = DisplayText.Sanitize(DisplayText.RedactUrlCredentials(error.Message), 500),
            };
            switch (error)
            {
                case GitError git:
                    described.Kind = git.Kind.ToString();
                    if (HostKeyTrust.IsKeyChanged(git))
                        described.KeyChanged = true;
                    break;
                case GitOperationError operation:
                    described.Kind = operation.Kind.ToString();
                    break;
                case NetworkTokenWithheld withheld:
                    described.Kind = withheld.Reason.GetType().Name;
                    described.GitKind = withheld.Error.Kind.ToString();
                    break;
                case GitInvocation.BackgroundFetchError background:
                    described.Message = DisplayText.Sanitize(
                        DisplayText.RedactUrlCredentials($"{error.Message} ({string.Join(", ", background.Keys)})"), 500);
                    break;
            }

            return described;
        }

        private void Write<T>(string name, T result) => WriteText(name, JsonSerializer.Serialize(result, QaFlags.JsonOptions));

        private void WriteText(string name, string json)
        {
            lock (_gate)
            {
                Directory.CreateDirectory(_folder);
                File.WriteAllText(Path.Combine(_folder, name), json);
                _pending.Remove(name);
            }
        }

        /// <summary>Writes <paramref name="error"/> to every probe file not written yet, then exits with
        /// <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(WindowManager windows, string? error, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                if (error is not null)
                {
                    string[] pending;
                    lock (_gate)
                        pending = [.. _pending];
                    foreach (string name in pending)
                        Write(name, new ProbeFailure { Error = error });
                }
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: repo probe files not written: {failure.Message}");
            }

            Environment.Exit(code);
        }

        private sealed class ProbeFailure
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
        }

        private sealed class LoadResult
        {
            public bool Ok { get; set; }
            public double? FirstRowsMs { get; set; }
            public double? FullLoadMs { get; set; }
            public int Commits { get; set; }
            public long Rows { get; set; }
            public bool DataBeforeHook { get; set; }
            public double? OnLaunchedMs { get; set; }
            public double? WindowFirstFrameMs { get; set; }
            public double? SessionStartMs { get; set; }
            public double? GitResolvedMs { get; set; }
            public double? ReadEnvMs { get; set; }
            public double? LoaderEnvMs { get; set; }
            public double? StashesMs { get; set; }
            public double? LogSpawnMs { get; set; }
            public double? FirstPageParsedMs { get; set; }
            public double? StatusMs { get; set; }
            public double? FirstPagePostedMs { get; set; }
        }

        private sealed record RowProbe(string Hash, IReadOnlyList<string> Parents, IReadOnlyList<string> Refs);

        private sealed class RowsResult
        {
            public bool Ok { get; set; }
            public int Count { get; set; }
            public List<RowProbe> Rows { get; set; } = [];
        }

        private sealed class StageFileResult
        {
            public bool Ok { get; set; }
            public string? Path { get; set; }
            public bool MovedAtClick { get; set; }
            public int? RowMovedFrames { get; set; }
            public double? WriteDoneMs { get; set; }
            public bool WriteSucceeded { get; set; }
            public double? StatusMs { get; set; }
            public bool MeetsCriteria { get; set; }
        }

        private sealed class StageLineResult
        {
            public bool Ok { get; set; }
            public string? Path { get; set; }
            public int Line { get; set; }
            public string? Text { get; set; }
            public bool ApplyingAtClick { get; set; }
            public double? WriteDoneMs { get; set; }
            public string? WriteError { get; set; }
            public bool DiffReloaded { get; set; }
            public double? ReloadMs { get; set; }
            public bool LineLeftUnstaged { get; set; }
            public List<string> CachedChanges { get; set; } = [];
            public bool MeetsCriteria { get; set; }
        }

        private sealed class ShadeResult
        {
            public bool Ok { get; set; }
            public string? Email { get; set; }
            public string? Name { get; set; }
            public string? Hash { get; set; }
            public int? LineCommits { get; set; }
            public bool? Claims { get; set; }
            public double RedrawMs { get; set; }
            public long Rows { get; set; }
            public long Dimmed { get; set; }
            public long Faded { get; set; }
        }

        private sealed class ToolWalkResult
        {
            public bool Ok { get; set; }
            public string? Spec { get; set; }
            public string? Measure { get; set; }
            public List<ToolRun> Runs { get; set; } = [];
            public double? MedianFirstRowsMs { get; set; }
            public string? Error { get; set; }
        }

        private sealed class ToolRun
        {
            public double FirstRowsMs { get; set; }
            public double DoneMs { get; set; }
            public double? ChunksDoneMs { get; set; }
            public int Rows { get; set; }
        }

        private sealed class EditorRunResult
        {
            public bool Ok { get; set; }
            public string? Path { get; set; }
            public string? Refused { get; set; }
            public string? Message { get; set; }
            public double? OpenToTextMs { get; set; }
            public List<EditorStep> Steps { get; set; } = [];
            public string? Error { get; set; }
        }

        private sealed class EditorStep
        {
            public string? Step { get; set; }
            public double? KeyToPaintMs { get; set; }
            public double? KeyToColoursMs { get; set; }
            public int? UndoDepthAtKey { get; set; }
            public bool? BytesEqualDisk { get; set; }
            public string? Sha256 { get; set; }
            public int? Length { get; set; }
            public int? UndoDepth { get; set; }
            public bool? CanUndo { get; set; }
            public string? DiskChange { get; set; }
            public bool? Dirty { get; set; }
            public bool? Saved { get; set; }
            public bool? Refused { get; set; }
            public bool? Reloaded { get; set; }
            public bool? Prompted { get; set; }
            public string? Answer { get; set; }
            public bool? EditorStillOpen { get; set; }
            public string? ShownFile { get; set; }
            public string? Tool { get; set; }
        }

        private sealed class OpRunResult
        {
            public bool Ok { get; set; }
            public string? Spec { get; set; }
            public Guid? ProfileId { get; set; }
            public bool? ProfileMissing { get; set; }
            public List<OpStep> Steps { get; set; } = [];
            public string? Error { get; set; }
        }

        private sealed class OpStep
        {
            public int Index { get; set; }
            public string? Step { get; set; }
            public string? Result { get; set; }
            public double? Ms { get; set; }
            public string? Message { get; set; }
            public string? Stash { get; set; }
            public string? Toast { get; set; }
            public string? Success { get; set; }
            public string? After { get; set; }
            public OpState? State { get; set; }
            public List<OpRef>? RefsBefore { get; set; }
            public List<OpRef>? RefsAfter { get; set; }
            public List<OpRemoteTags>? Tags { get; set; }
            public List<OpFetchError>? Errors { get; set; }
            public List<string>? FailureKinds { get; set; }
            public string? Hint { get; set; }
            public bool? TrustOffered { get; set; }
            public string? TrustHost { get; set; }
        }

        private sealed class OpRemoteTags
        {
            public string? Remote { get; set; }
            public List<OpTag> Tags { get; set; } = [];
        }

        private sealed class OpTag
        {
            public string? Name { get; set; }

            /// <summary>The peeled object id the remote lists.</summary>
            public string? Object { get; set; }
        }

        private sealed class OpFetchError
        {
            public string? Type { get; set; }
            public string? Kind { get; set; }
            public string? GitKind { get; set; }
            public string? Remote { get; set; }
            public string? Cause { get; set; }

            /// <summary>True for a HostKey GitError whose key changed (<see cref="HostKeyTrust.IsKeyChanged"/>); none
            /// otherwise.</summary>
            public bool? KeyChanged { get; set; }
            public string? Message { get; set; }
        }

        private sealed class OpState
        {
            public string? Head { get; set; }

            /// <summary>The branch HEAD points to (<c>refs/heads/main</c>); null when detached.</summary>
            public string? HeadRef { get; set; }
            public string? IndexTree { get; set; }
            public string? IndexError { get; set; }
            public List<OpFile> Worktree { get; set; } = [];
            public List<OpRef> Refs { get; set; } = [];
            public List<string> Stashes { get; set; } = [];

            /// <summary>The operation in progress (Merge, Rebase, Cherry-pick, Revert, Patch Apply); null when
            /// none.</summary>
            public string? Operation { get; set; }

            /// <summary>The conflicted paths, top-level relative, in index order (also after a conflicting stash pop,
            /// with no operation).</summary>
            public List<string> Conflicted { get; set; } = [];
        }

        private sealed class OpFile
        {
            public string? Path { get; set; }
            public string? Hash { get; set; }
        }

        private sealed class OpRef
        {
            public string? Ref { get; set; }
            public string? Object { get; set; }

            /// <summary>A branch's upstream (<c>refs/remotes/origin/main</c>); null for none.</summary>
            public string? Upstream { get; set; }
        }

        private sealed class WatchResult
        {
            public bool Ok { get; set; }
            public string? Marker { get; set; }
            public string? Hash { get; set; }
            public double? CommitMs { get; set; }
            public double? AppearMs { get; set; }
            public bool MeetsCriteria { get; set; }
        }
    }

    /// <summary>
    /// The SSH checks (QA builds only), run on a worker as soon as <see cref="QaFlags.Start"/> runs (Core calls only: no
    /// repo tab is needed), then the process exits. <c>&lt;name&gt;</c> is letters, digits, <c>_</c> and <c>-</c> (not
    /// first); the key is <c>%USERPROFILE%\.ssh\histq-qa-&lt;name&gt;</c>, the probe's known_hosts
    /// <c>&lt;stateDir&gt;\known_hosts</c> (never the real one). <c>-HistqSshHost &lt;host&gt;</c> replaces the host
    /// <c>localhost</c>. No JSON holds private key content.
    /// <list type="bullet">
    /// <item><c>-HistqSshProbe &lt;name&gt;</c>: <c>Probes\ssh.json</c>: <c>tools</c> (<see cref="SshTools.Default"/>),
    /// <c>gitSshCommand</c> (the <c>GIT_SSH_COMMAND</c> of <see cref="GitInvocation.Environment"/>, built from the ssh
    /// git runs), then the key generated (<c>generated</c>, <c>publicKey</c>, the private key's access list:
    /// <c>aclProtected</c> (inheritance off), <c>aclRules</c>, <c>ownerOnly</c> (protected, and only Allow rules of the
    /// current user, none inherited), <c>secondGenerate</c> (the error kind of a second generate at the same path,
    /// "generated" when it was not refused)), the host scanned (<c>scanKeys</c>, <c>scanLines</c>) and trusted into the
    /// probe's known_hosts (<c>trusted</c>, <c>knownHostsLines</c>), then a copy of it,
    /// <c>&lt;stateDir&gt;\known_hosts-changed</c>, with a bogus <c>&lt;host&gt; ssh-ed25519 &lt;other key&gt;</c> line
    /// added: <c>changedTrust</c> (the error kind of trusting the scan into it, "trusted" when it was not refused) and
    /// <c>changedFileUnchanged</c> (its bytes the same after).</item>
    /// <item><c>-HistqSshProbeConnect &lt;name&gt;</c> (a later launch on the same state folder, once the public key is
    /// in the host's authorized_keys): runs the resolved ssh with <c>-o BatchMode=yes -o ConnectTimeout=10 -o
    /// UserKnownHostsFile=&lt;probe known_hosts&gt; -o IdentitiesOnly=yes -i &lt;key&gt; &lt;user&gt;@&lt;host&gt;
    /// exit</c> (the user is <see cref="Environment.UserName"/>; 30 s at most): <c>Probes\ssh-connect.json</c>:
    /// <c>program</c>, <c>arguments</c>, <c>exitCode</c>, <c>stderrTail</c> (sanitized).</item>
    /// </list>
    /// Each file has <c>ok</c> and <c>error</c> (sanitized; the checks that failed, or ssh's exit code). The process exits
    /// 0 when ok, 1 otherwise, 2 for a bad name or both flags, 3 when not done in 2 minutes. <c>qa-data.sh check-ssh</c> grades both files.
    /// </summary>
    internal sealed class QaSshProbe
    {
        private const string ProbeFlag = "-HistqSshProbe";
        private const string ConnectFlag = "-HistqSshProbeConnect";
        private const string HostFlag = "-HistqSshHost";
        private const string DefaultHost = "localhost";
        private const string KeyPrefix = "histq-qa-";
        private const int StderrChars = 1000;

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(30);

        private readonly string? _name;
        private readonly bool _connect;
        private readonly string _host;
        private readonly string? _flagError;
        private string _file = string.Empty;
        private int _finished;

        private QaSshProbe(string? name, bool connect, string host, string? flagError)
        {
            _name = name;
            _connect = connect;
            _host = host;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without either flag.</summary>
        public static QaSshProbe? Read(IReadOnlyList<string> arguments)
        {
            bool probe = arguments.Contains(ProbeFlag, StringComparer.Ordinal);
            bool connect = arguments.Contains(ConnectFlag, StringComparer.Ordinal);
            if (!probe && !connect)
                return null;
            var flags = new LaunchFlags(arguments);
            string? name = flags.String(connect ? ConnectFlag : ProbeFlag);
            string host = QaFlags.NonEmpty(flags.String(HostFlag)) ?? DefaultHost;
            string? error = probe && connect
                ? $"give {ProbeFlag} or {ConnectFlag}, not both"
                : IsValidName(name) ? null : $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'";
            return new QaSshProbe(IsValidName(name) ? name : null, connect, host, error);
        }

        private static bool IsValidName(string? name) =>
            name is { Length: > 0 and <= 64 } && name[0] != '-'
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

        /// <summary>Runs the probe on a worker; it writes its file and exits the process.</summary>
        public void Start(StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", _connect ? "ssh-connect.json" : "ssh.json");
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish(new SshFailure { Error = $"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes" }, 3),
                TaskScheduler.Default);
            _ = Task.Run(() => RunAsync(paths));
        }

        private async Task RunAsync(StatePaths paths)
        {
            if (_flagError is not null || _name is null)
            {
                Finish(new SshFailure { Error = DisplayText.Sanitize(_flagError ?? "no name", 500) }, 2);
                return;
            }

            string key = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", KeyPrefix + _name);
            string knownHosts = Path.Combine(paths.Root, "known_hosts");
            if (_connect)
            {
                var connect = new SshConnectResult { Name = _name, Host = _host, KeyPath = key, KnownHosts = knownHosts };
                try
                {
                    await ConnectAsync(connect, key, knownHosts).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    connect.Error = Shown(error);
                }

                if (connect.Error is null && connect.ExitCode != 0)
                    connect.Error = $"ssh exited with {connect.ExitCode}";
                connect.Ok = connect.Error is null;
                Finish(connect, connect.Ok ? 0 : 1);
                return;
            }

            var result = new SshProbeResult { Name = _name, Host = _host, KeyPath = key, KnownHosts = knownHosts };
            try
            {
                await ProbeAsync(result, key, knownHosts).ConfigureAwait(false);
                List<string> failed = FailedChecks(result);
                if (failed.Count > 0)
                    result.Error = "checks failed: " + string.Join(", ", failed);
            }
            catch (Exception error)
            {
                result.Error = Shown(error);
            }

            result.Ok = result.Error is null;
            Finish(result, result.Ok ? 0 : 1);
        }

        /// <summary>ssh.json's steps; an unexpected error ends them (the caller records it).</summary>
        private async Task ProbeAsync(SshProbeResult result, string key, string knownHosts)
        {
            SshTools tools = SshTools.Default;
            result.Tools = new SshToolPaths { Ssh = tools.Ssh, Keygen = tools.Keygen, Keyscan = tools.Keyscan };
            Dictionary<string, string> environment = GitInvocation.BaseEnvironment();
            result.GitSshCommand = GitInvocation.Environment(null, environment)["GIT_SSH_COMMAND"];

            var generator = new SshKeyGenerator(environment);
            string comment = KeyPrefix + _name;
            try
            {
                result.PublicKey = await generator.GenerateAsync(key, comment).ConfigureAwait(false);
                result.Generated = true;
            }
            catch (SshKeyGeneratorError error)
            {
                result.GenerateError = $"{error.Kind}: {DisplayText.Sanitize(error.Message, 500)}";
            }

            if (File.Exists(key))
                ReadAcl(result, key);
            try
            {
                await generator.GenerateAsync(key, comment).ConfigureAwait(false);
                result.SecondGenerate = "generated";
            }
            catch (SshKeyGeneratorError error)
            {
                result.SecondGenerate = error.Kind.ToString();
            }

            var host = new HostKeyTrust.Host(_host);
            HostKeyTrust.Scan scan = await new HostKeyTrust(environment).ScanAsync(host).ConfigureAwait(false);
            result.ScanKeys = [.. scan.Keys.Select(scanned => new ScannedKey { Type = scanned.Type, Fingerprint = scanned.Fingerprint })];
            result.ScanLines = scan.Keys.Count;
            // The path is always given: a null one would write the user's real known_hosts.
            HostKeyTrust.Trust(scan, knownHosts);
            result.Trusted = true;
            result.KnownHostsLines = File.ReadAllLines(knownHosts).Count(line => line.Trim().Length > 0);

            string changed = knownHosts + "-changed";
            File.Copy(knownHosts, changed, overwrite: true);
            File.AppendAllText(changed, $"{host.KnownHostsName} ssh-ed25519 {BogusEd25519Blob()}\n");
            result.ChangedKnownHosts = changed;
            byte[] before = File.ReadAllBytes(changed);
            try
            {
                HostKeyTrust.Trust(scan, changed);
                result.ChangedTrust = "trusted";
            }
            catch (HostKeyTrustError error)
            {
                result.ChangedTrust = error.Kind.ToString();
            }

            result.ChangedFileUnchanged = before.AsSpan().SequenceEqual(File.ReadAllBytes(changed));
        }

        /// <summary>The private key's access list (read only: its content is never opened).</summary>
        private static void ReadAcl(SshProbeResult result, string key)
        {
            FileSecurity security = new FileInfo(key).GetAccessControl();
            using var identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier? user = identity.User;
            List<FileSystemAccessRule> rules =
                [.. security.GetAccessRules(true, true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()];
            result.AclProtected = security.AreAccessRulesProtected;
            result.AclRules = [.. rules.Select(rule =>
                $"{rule.IdentityReference.Value} {rule.FileSystemRights} {rule.AccessControlType}"
                + (rule.IsInherited ? " inherited" : "") + (rule.IdentityReference.Equals(user) ? " (current user)" : ""))];
            result.OwnerOnly = security.AreAccessRulesProtected && rules.Count > 0 && user is not null
                && rules.All(rule => rule.AccessControlType == AccessControlType.Allow && !rule.IsInherited
                                     && rule.IdentityReference.Equals(user));
        }

        /// <summary>A valid ed25519 public key blob (the type, then 32 fixed bytes) that no host has.</summary>
        private static string BogusEd25519Blob()
        {
            byte[] type = Encoding.ASCII.GetBytes("ssh-ed25519");
            var blob = new List<byte>();
            blob.AddRange([0, 0, 0, (byte)type.Length]);
            blob.AddRange(type);
            blob.AddRange([0, 0, 0, 32]);
            blob.AddRange(Enumerable.Repeat((byte)0x42, 32));
            return Convert.ToBase64String([.. blob]);
        }

        private static List<string> FailedChecks(SshProbeResult result)
        {
            var failed = new List<string>();
            if (!result.Generated)
                failed.Add("generated");
            if (result.OwnerOnly is not true)
                failed.Add("ownerOnly");
            if (result.SecondGenerate != nameof(SshKeyGeneratorErrorKind.KeyExists))
                failed.Add("secondGenerate");
            if (result.ScanLines is not > 0)
                failed.Add("scanLines");
            if (!result.Trusted)
                failed.Add("trusted");
            if (result.ChangedTrust != nameof(HostKeyTrustErrorKind.KeyChanged))
                failed.Add("changedTrust");
            if (result.ChangedFileUnchanged is not true)
                failed.Add("changedFileUnchanged");
            return failed;
        }

        /// <summary>ssh-connect.json's run: the key and probe known_hosts of the earlier launch, never generated here.</summary>
        private async Task ConnectAsync(SshConnectResult result, string key, string knownHosts)
        {
            HostKeyTrust.Validate(new HostKeyTrust.Host(_host));
            if (!File.Exists(key))
                throw new FileNotFoundException($"no key at {key}: run {ProbeFlag} {_name} first");
            if (!File.Exists(knownHosts))
                throw new FileNotFoundException($"no probe known_hosts at {knownHosts}: run {ProbeFlag} {_name} on this state folder first");
            string ssh = SshTools.Default.Ssh ?? throw new InvalidOperationException($"{SshTools.FileName(SshTool.Ssh)} is not available");
            result.Program = ssh;
            result.User = Environment.UserName;
            // ssh splits this option's value at spaces (several files), so a path with one is quoted.
            string file = knownHosts.Replace('\\', '/');
            if (file.Any(char.IsWhiteSpace))
                file = $"\"{file}\"";
            List<string> arguments =
            [
                "-o", "BatchMode=yes", "-o", "ConnectTimeout=10", "-o", "UserKnownHostsFile=" + file,
                "-o", "IdentitiesOnly=yes", "-i", key, $"{result.User}@{_host}", "exit",
            ];
            result.Arguments = arguments;
            try
            {
                GitResult run = await new GitRunner(ssh).RunAsync(
                    arguments, Path.GetTempPath(), GitInvocation.BaseEnvironment(), timeout: ConnectLimit,
                    allowedExitCodes: [.. Enumerable.Range(0, 256)]).ConfigureAwait(false);
                result.ExitCode = run.ExitCode;
                result.StderrTail = Tail(run.StderrTail);
            }
            catch (GitError error)
            {
                result.ExitCode = error.ExitCode;
                result.StderrTail = Tail(error.StderrTail);
                result.Error = $"{error.Kind}: {DisplayText.Sanitize(error.Message, 500)}";
            }
        }

        private static string Tail(string text) =>
            DisplayText.Sanitize(text.Length > StderrChars ? text[^StderrChars..] : text, StderrChars);

        private static string Shown(Exception error) =>
            DisplayText.Sanitize($"{error.GetType().Name}: {error.Message}", 500);

        /// <summary>Writes <paramref name="result"/>, then exits with <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(object result, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, JsonSerializer.Serialize(result, result.GetType(), QaFlags.JsonOptions));
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.Message}");
            }

            Environment.Exit(code);
        }

        private sealed class SshFailure
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
        }

        /// <summary>ssh.json.</summary>
        private sealed class SshProbeResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public string Name { get; set; } = string.Empty;
            public string Host { get; set; } = string.Empty;
            public SshToolPaths? Tools { get; set; }
            public string? GitSshCommand { get; set; }
            public string KeyPath { get; set; } = string.Empty;
            public bool Generated { get; set; }
            public string? GenerateError { get; set; }
            public string? PublicKey { get; set; }
            public bool? AclProtected { get; set; }
            public List<string>? AclRules { get; set; }
            public bool? OwnerOnly { get; set; }
            public string? SecondGenerate { get; set; }
            public string KnownHosts { get; set; } = string.Empty;
            public List<ScannedKey>? ScanKeys { get; set; }
            public int? ScanLines { get; set; }
            public bool Trusted { get; set; }
            public int? KnownHostsLines { get; set; }
            public string? ChangedKnownHosts { get; set; }
            public string? ChangedTrust { get; set; }
            public bool? ChangedFileUnchanged { get; set; }
        }

        private sealed class SshToolPaths
        {
            public string? Ssh { get; set; }
            public string? Keygen { get; set; }
            public string? Keyscan { get; set; }
        }

        private sealed class ScannedKey
        {
            public string Type { get; set; } = string.Empty;
            public string Fingerprint { get; set; } = string.Empty;
        }

        /// <summary>ssh-connect.json.</summary>
        private sealed class SshConnectResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public string Name { get; set; } = string.Empty;
            public string Host { get; set; } = string.Empty;
            public string? User { get; set; }
            public string? Program { get; set; }
            public List<string>? Arguments { get; set; }
            public string KeyPath { get; set; } = string.Empty;
            public string KnownHosts { get; set; } = string.Empty;
            public int? ExitCode { get; set; }
            public string? StderrTail { get; set; }
        }
    }

    /// <summary>
    /// <c>-HistqNetEnvProbe &lt;name&gt;</c> (QA builds only): the network environments of the installed app, written
    /// to <c>&lt;stateDir&gt;\Probes\netenv.json</c>, then the process exits (0 when every check passes, 1 otherwise, 2
    /// for a bad flag, 3 when the run takes too long). Through the app's resolved git (<see cref="GitWarmup.GitAsync"/>,
    /// no gitPath preference) and its real base environment:
    /// <list type="number">
    /// <item><c>askPass</c>: the <c>GIT_ASKPASS</c> of a Network(Fetch) environment, which must be histq-askpass.exe
    /// next to Histq.exe.</item>
    /// <item>Probe (a): <c>git credential fill</c> in a Network(Fetch) environment seeded with one in-memory canary
    /// credential for <c>127.0.0.1:&lt;port&gt;</c>: <c>answered</c> (its username and token came back) and
    /// <c>otherHostAnswered</c> (any password for the next port). The token is compared in memory, never written.</item>
    /// <item><c>hostKey</c>: a BackgroundFetch <c>ls-remote ssh://&lt;user&gt;@localhost/C:/HistqQA/remote.git</c>
    /// with the VM's own credential helpers replayed, to the VM's sshd, whose key the real known_hosts does not hold
    /// (the orchestrator sees to that): expected <c>HostKey</c>, with no window.</item>
    /// <item><c>auth</c>: a BackgroundFetch <c>ls-remote</c> to an in-process loopback responder that answers 401
    /// (Basic), with the VM's own helpers (GCM) replayed and, QA only, <c>GIT_ALLOW_PROTOCOL=http</c> and
    /// <c>GCM_ALLOW_UNSAFE_REMOTES=true</c>: expected <c>Auth</c> within 10 s.</item>
    /// </list>
    /// Every error is written as a sanitized <c>error</c>.
    /// </summary>
    internal sealed class QaNetEnvProbe
    {
        private const string Flag = "-HistqNetEnvProbe";
        private const string SshRemote = "localhost/C:/HistqQA/remote.git";
        private const string GitHubUsername = "x-access-token";
        private const int StderrChars = 1000;

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan AuthLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan SshLimit = TimeSpan.FromSeconds(30);

        private readonly string? _name;
        private readonly string? _flagError;
        private string _file = string.Empty;
        private int _finished;

        private QaNetEnvProbe(string? name, string? flagError)
        {
            _name = name;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaNetEnvProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            string? name = new LaunchFlags(arguments).String(Flag);
            bool valid = name is { Length: > 0 and <= 64 } && name[0] != '-'
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            return valid
                ? new QaNetEnvProbe(name, null)
                : new QaNetEnvProbe(null, $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'");
        }

        /// <summary>Runs the probe on a worker; it writes its file and exits the process.</summary>
        public void Start(StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "netenv.json");
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish(
                    new NetEnvResult
                    {
                        Name = _name ?? "",
                        Error = $"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes",
                    },
                    3),
                TaskScheduler.Default);
            _ = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            var result = new NetEnvResult { Name = _name ?? "" };
            if (_flagError is not null)
            {
                result.Error = DisplayText.Sanitize(_flagError, 500);
                Finish(result, 2);
                return;
            }

            try
            {
                await ProbeAsync(result).ConfigureAwait(false);
                List<string> failed = FailedChecks(result);
                if (failed.Count > 0)
                    result.Error = "checks failed: " + string.Join(", ", failed);
            }
            catch (Exception error)
            {
                result.Error = DisplayText.Sanitize($"{error.GetType().Name}: {error.Message}", 500);
            }

            result.Ok = result.Error is null;
            Finish(result, result.Ok ? 0 : 1);
        }

        private static async Task ProbeAsync(NetEnvResult result)
        {
            GitExecutable git = await GitWarmup.GitAsync(null).ConfigureAwait(false);
            result.Git = git.ExecutablePath;
            var runner = new GitRunner(git.ExecutablePath);
            Dictionary<string, string> @base = GitInvocation.BaseEnvironment(gitExecutable: git.ExecutablePath);
            string cwd = Path.GetTempPath();
            GitInvocation.Access fetch = GitInvocation.Access.Network(new GitInvocation.NetworkKind.Fetch());

            // The askpass the network environments run (Core's AskPassProgram is internal).
            string askPass = GitInvocation.Environment(null, @base, fetch)["GIT_ASKPASS"];
            string appFolder = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            result.AskPass = askPass;
            result.AskPassExists = File.Exists(askPass);
            result.AskPassNextToApp = string.Equals(
                    Path.GetDirectoryName(Path.GetFullPath(askPass)), appFolder, StringComparison.OrdinalIgnoreCase)
                && File.Exists(Path.Combine(appFolder, "Histq.exe"));

            await FillAsync(result, runner, @base, cwd, fetch).ConfigureAwait(false);

            Dictionary<string, string> readEnv = GitInvocation.Environment(null, @base, GitInvocation.Access.Read([]));
            IReadOnlyList<GitInvocation.ConfigEntry> helpers =
                await GitInvocation.CredentialHelpersAsync(runner, cwd, readEnv).ConfigureAwait(false);
            result.Helpers = [.. helpers.Select(entry => DisplayText.Sanitize($"{entry.Key}={entry.Value}", 300))];
            Dictionary<string, string> background =
                GitInvocation.Environment(null, @base, GitInvocation.Access.BackgroundFetch(helpers));

            result.HostKey = await LsRemoteAsync(
                runner, cwd, background, $"ssh://{Environment.UserName}@{SshRemote}", SshLimit).ConfigureAwait(false);

            var http = new Dictionary<string, string>(background, GitRunner.EnvironmentKeyComparer)
            {
                // QA only: plain http to the in-process responder, and GCM allowed to answer for it.
                ["GIT_ALLOW_PROTOCOL"] = "http",
                ["GCM_ALLOW_UNSAFE_REMOTES"] = "true",
            };
            await using var responder = UnauthorizedResponder.Start();
            result.Auth = await LsRemoteAsync(
                runner, cwd, http, $"http://127.0.0.1:{responder.Port}/r.git", AuthLimit).ConfigureAwait(false);
            result.Auth.Requests = responder.Requests;
        }

        /// <summary>Probe (a): the seeded token for its host, nothing for the next port. Only booleans are recorded.</summary>
        private static async Task FillAsync(
            NetEnvResult result, GitRunner runner, Dictionary<string, string> @base, string cwd,
            GitInvocation.Access fetch)
        {
            const int port = 47123;
            string canary = $"histq-qa-canary-{Guid.NewGuid():N}";
            var credential = new GitCredential(HostingKind.GitHub, $"127.0.0.1:{port}", "histq-qa", canary);
            Dictionary<string, string> env = GitInvocation.Environment(null, @base, fetch, [credential]);
            result.FillHost = $"127.0.0.1:{port}";
            result.FillSeeded = env.ContainsKey("HISTQ_GIT_TOKEN_0");

            GitResult own = await FillOnceAsync(runner, cwd, env, $"127.0.0.1:{port}").ConfigureAwait(false);
            Dictionary<string, string> fields = Fields(own.Text);
            result.FillExitCode = own.ExitCode;
            result.Answered = own.ExitCode == 0
                && fields.GetValueOrDefault("username") == GitHubUsername
                && fields.GetValueOrDefault("password") == canary;

            GitResult other = await FillOnceAsync(runner, cwd, env, $"127.0.0.1:{port + 1}").ConfigureAwait(false);
            result.OtherHostAnswered = Fields(other.Text).ContainsKey("password")
                || other.Text.Contains(canary, StringComparison.Ordinal);
        }

        private static Task<GitResult> FillOnceAsync(
            GitRunner runner, string cwd, Dictionary<string, string> env, string host) =>
            runner.RunAsync(
                ["credential", "fill"], cwd, env, Encoding.UTF8.GetBytes($"protocol=https\nhost={host}\n\n"),
                TimeSpan.FromSeconds(30), [.. Enumerable.Range(0, 256)]);

        /// <summary>The <c>key=value</c> lines of a credential answer (the last of each key).</summary>
        private static Dictionary<string, string> Fields(string text)
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in text.Split('\n'))
            {
                int equals = line.IndexOf('=', StringComparison.Ordinal);
                if (equals > 0)
                    fields[line[..equals]] = line[(equals + 1)..].TrimEnd('\r');
            }

            return fields;
        }

        /// <summary>One background <c>ls-remote</c>: the kind it failed with ("ok" when it did not) and its time.</summary>
        private static async Task<LsRemoteResult> LsRemoteAsync(
            GitRunner runner, string cwd, Dictionary<string, string> env, string url, TimeSpan limit)
        {
            var run = new LsRemoteResult { Url = DisplayText.Sanitize(url, 300) };
            var clock = Stopwatch.StartNew();
            try
            {
                await runner.RunAsync(["ls-remote", url], cwd, env, timeout: limit).ConfigureAwait(false);
                run.Kind = "ok";
            }
            catch (GitError error)
            {
                run.Kind = error.Kind.ToString();
                run.ExitCode = error.ExitCode;
                string tail = error.StderrTail;
                run.StderrTail = DisplayText.Sanitize(tail.Length > StderrChars ? tail[^StderrChars..] : tail, StderrChars);
            }

            run.ElapsedMs = clock.ElapsedMilliseconds;
            return run;
        }

        private static List<string> FailedChecks(NetEnvResult result)
        {
            var failed = new List<string>();
            if (!result.AskPassExists)
                failed.Add("askPassExists");
            if (!result.AskPassNextToApp)
                failed.Add("askPassNextToApp");
            if (!result.FillSeeded)
                failed.Add("fillSeeded");
            if (!result.Answered)
                failed.Add("answered");
            if (result.OtherHostAnswered)
                failed.Add("otherHostAnswered");
            if (result.HostKey?.Kind != nameof(GitErrorKind.HostKey))
                failed.Add("hostKey");
            if (result.Auth?.Kind != nameof(GitErrorKind.Auth))
                failed.Add("auth");
            if (result.Auth is not { ElapsedMs: < 10_000 })
                failed.Add("authMs");
            return failed;
        }

        /// <summary>Writes <paramref name="result"/>, then exits with <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(NetEnvResult result, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, JsonSerializer.Serialize(result, QaFlags.JsonOptions));
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.Message}");
            }

            Environment.Exit(code);
        }

        /// <summary>netenv.json. Never a token: only whether the seeded one came back.</summary>
        private sealed class NetEnvResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public string Name { get; set; } = string.Empty;
            public string? Git { get; set; }
            public string? AskPass { get; set; }
            public bool AskPassExists { get; set; }
            public bool AskPassNextToApp { get; set; }
            public string? FillHost { get; set; }
            public bool FillSeeded { get; set; }
            public int? FillExitCode { get; set; }
            public bool Answered { get; set; }
            public bool OtherHostAnswered { get; set; }
            public List<string>? Helpers { get; set; }
            public LsRemoteResult? HostKey { get; set; }
            public LsRemoteResult? Auth { get; set; }
        }

        /// <summary>One background ls-remote of netenv.json.</summary>
        private sealed class LsRemoteResult
        {
            public string Url { get; set; } = string.Empty;
            public string? Kind { get; set; }
            public int? ExitCode { get; set; }
            public long ElapsedMs { get; set; }
            public int? Requests { get; set; }
            public string? StderrTail { get; set; }
        }

        /// <summary>
        /// A loopback http responder that answers every request <c>401 Unauthorized</c> with
        /// <c>WWW-Authenticate: Basic realm="histq"</c>, after reading its headers. Dispose it to stop it.
        /// </summary>
        private sealed class UnauthorizedResponder : IAsyncDisposable
        {
            private static readonly byte[] Response = Encoding.ASCII.GetBytes(
                "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"histq\"\r\nContent-Length: 0\r\n"
                + "Connection: close\r\n\r\n");

            private readonly System.Net.Sockets.TcpListener _listener;
            private readonly CancellationTokenSource _stop = new();
            private readonly Task _loop;
            private int _requests;

            private UnauthorizedResponder(System.Net.Sockets.TcpListener listener)
            {
                _listener = listener;
                _loop = Task.Run(() => AcceptAsync(_stop.Token));
            }

            public int Port => ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;

            public int Requests => Volatile.Read(ref _requests);

            public static UnauthorizedResponder Start()
            {
                var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                listener.Start();
                return new UnauthorizedResponder(listener);
            }

            private async Task AcceptAsync(CancellationToken ct)
            {
                while (!ct.IsCancellationRequested)
                {
                    System.Net.Sockets.TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is OperationCanceledException
                                                      or System.Net.Sockets.SocketException or ObjectDisposedException)
                    {
                        return;
                    }

                    using (client)
                    {
                        try
                        {
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            timeout.CancelAfter(TimeSpan.FromSeconds(5));
                            System.Net.Sockets.NetworkStream stream = client.GetStream();
                            var buffer = new byte[4096];
                            var request = new List<byte>();
                            while (!EndsHeaders(request))
                            {
                                int read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                                if (read == 0)
                                    break;
                                request.AddRange(buffer.AsSpan(0, read));
                            }

                            Interlocked.Increment(ref _requests);
                            await stream.WriteAsync(Response, timeout.Token).ConfigureAwait(false);
                        }
                        catch (Exception error) when (error is OperationCanceledException or IOException
                                                          or System.Net.Sockets.SocketException)
                        {
                            // The next connection gets its own answer.
                        }
                    }
                }
            }

            private static bool EndsHeaders(List<byte> request)
            {
                for (int i = 3; i < request.Count; i++)
                {
                    if (request[i - 3] == '\r' && request[i - 2] == '\n' && request[i - 1] == '\r' && request[i] == '\n')
                        return true;
                }

                return false;
            }

            public async ValueTask DisposeAsync()
            {
                await _stop.CancelAsync().ConfigureAwait(false);
                _listener.Stop();
                try
                {
                    await _loop.ConfigureAwait(false);
                }
                catch (Exception error) when (error is OperationCanceledException
                                                  or System.Net.Sockets.SocketException or ObjectDisposedException)
                {
                }

                _stop.Dispose();
            }
        }
    }

    /// <summary>
    /// <c>-HistqCredentialProbe &lt;name&gt;</c> (QA builds only): the app's own <see cref="CredentialStore"/> in its own
    /// process (Credential Manager answers 1312 to a session without a logon), written to
    /// <c>&lt;stateDir&gt;\Probes\credential.json</c>, then the process exits (0 when every check passes, 1 otherwise or
    /// when a step threw, 2 for a bad flag, 3 when the run takes too long). On the target
    /// <c>Histq/qa.&lt;new guid&gt;.example.com</c>: a random secret is written (<c>written</c>, <c>secretLength</c>),
    /// read back (<c>readEqual</c>, <c>readLength</c>), listed under <c>qa.</c> (<c>found</c>), replaced by a second one
    /// and read again (<c>overwriteEqual</c>), deleted with <see cref="ICredentialStore.DeleteProfile"/>
    /// (<c>deleted</c>, the count: 1 expected) and read again (<c>missing</c>); an oversized secret is refused before
    /// Credential Manager is called (<c>refused</c>). A step not reached leaves its field out. A
    /// <see cref="System.ComponentModel.Win32Exception"/> records its <c>win32Error</c> code and <c>failedStep</c> only;
    /// the target is deleted at the end whatever happened (a failure there: <c>cleanupWin32Error</c>). Never a secret,
    /// nor the target's name: only lengths, booleans, counts and Win32 codes.
    /// </summary>
    internal sealed class QaCredentialProbe
    {
        private const string Flag = "-HistqCredentialProbe";
        private const string Kind = "qa";
        private const string Host = "example.com";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(1);

        private readonly string? _name;
        private readonly string? _flagError;
        private string _file = string.Empty;
        private int _finished;

        private QaCredentialProbe(string? name, string? flagError)
        {
            _name = name;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaCredentialProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            string? name = new LaunchFlags(arguments).String(Flag);
            bool valid = name is { Length: > 0 and <= 64 } && name[0] != '-'
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            return valid
                ? new QaCredentialProbe(name, null)
                : new QaCredentialProbe(null, $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'");
        }

        /// <summary>Runs the probe on a worker (Credential Manager blocks); it writes its file and exits the process.</summary>
        public void Start(StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "credential.json");
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish(
                    new CredentialResult
                    {
                        Name = _name ?? "",
                        Error = $"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes",
                    },
                    3),
                TaskScheduler.Default);
            _ = Task.Run(Run);
        }

        private void Run()
        {
            var result = new CredentialResult { Name = _name ?? "" };
            if (_flagError is not null)
            {
                result.Error = DisplayText.Sanitize(_flagError, 500);
                Finish(result, 2);
                return;
            }

            try
            {
                Probe(result);
                List<string> failed = FailedChecks(result);
                if (result.Error is null && failed.Count > 0)
                    result.Error = "checks failed: " + string.Join(", ", failed);
            }
            catch (Exception error)
            {
                result.Error = DisplayText.Sanitize($"{error.GetType().Name}: {error.Message}", 500);
            }

            result.Ok = result.Error is null;
            Finish(result, result.Ok ? 0 : 1);
        }

        /// <summary>The steps; the target is deleted before it returns (Finish's exit skips any finally after it).</summary>
        private static void Probe(CredentialResult result)
        {
            var store = new CredentialStore();
            var profileId = Guid.NewGuid();
            var target = new CredentialTarget(Kind, profileId, Host);
            string step = "write";
            try
            {
                string first = Secret();
                result.SecretLength = first.Length;
                store.Write(target, first);
                result.Written = true;

                step = "read";
                string? back = store.Read(target);
                result.ReadLength = back?.Length;
                result.ReadEqual = string.Equals(back, first, StringComparison.Ordinal);

                step = "list";
                result.Found = store.List(Kind + ".").Any(listed => listed.ProfileId == profileId);

                step = "overwrite";
                string second = Secret();
                store.Write(target, second);
                result.OverwriteEqual = string.Equals(store.Read(target), second, StringComparison.Ordinal);

                step = "deleteProfile";
                result.Deleted = store.DeleteProfile(profileId);

                step = "readDeleted";
                result.Missing = store.Read(target) is null;
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                // The code only: the message is the system's text, and the step says where.
                result.Win32Error = error.NativeErrorCode;
                result.FailedStep = step;
                result.Error = $"Win32 error {error.NativeErrorCode} at '{step}'";
            }
            finally
            {
                Cleanup(store, target, result);
            }

            // No Credential Manager call: the size is checked first, so it runs even when the write above failed.
            try
            {
                store.Write(target, new string('x', CredentialStore.MaxSecretBytes + 1));
                result.Refused = false;
            }
            catch (CredentialTooLargeException)
            {
                result.Refused = true;
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                result.Refused = false;
                result.Win32Error ??= error.NativeErrorCode;
                result.FailedStep ??= "oversized";
            }
            finally
            {
                if (result.Refused != true)
                    Cleanup(store, target, result);
            }
        }

        /// <summary>Deletes the target (gone already is fine); a failure records its code only, never over the first.</summary>
        private static void Cleanup(CredentialStore store, CredentialTarget target, CredentialResult result)
        {
            try
            {
                store.Delete(target);
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                result.CleanupWin32Error ??= error.NativeErrorCode;
            }
        }

        /// <summary>A random 64-character hex secret.</summary>
        private static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        private static List<string> FailedChecks(CredentialResult result)
        {
            var failed = new List<string>();
            if (result.Written != true)
                failed.Add("written");
            if (result.ReadEqual != true)
                failed.Add("readEqual");
            if (result.Found != true)
                failed.Add("found");
            if (result.OverwriteEqual != true)
                failed.Add("overwriteEqual");
            if (result.Deleted != 1)
                failed.Add("deleted");
            if (result.Missing != true)
                failed.Add("missing");
            if (result.Refused != true)
                failed.Add("refused");
            if (result.CleanupWin32Error is not null)
                failed.Add("cleanup");
            return failed;
        }

        /// <summary>Writes <paramref name="result"/>, then exits with <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(CredentialResult result, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, JsonSerializer.Serialize(result, QaFlags.JsonOptions));
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.Message}");
            }

            Environment.Exit(code);
        }

        /// <summary>credential.json. Never a secret or a target name: lengths, booleans, a count and Win32 codes.</summary>
        private sealed class CredentialResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public string Name { get; set; } = string.Empty;
            public int? SecretLength { get; set; }
            public bool? Written { get; set; }
            public int? ReadLength { get; set; }
            public bool? ReadEqual { get; set; }
            public bool? Found { get; set; }
            public bool? OverwriteEqual { get; set; }
            public int? Deleted { get; set; }
            public bool? Missing { get; set; }
            public bool? Refused { get; set; }
            public int? Win32Error { get; set; }
            public string? FailedStep { get; set; }
            public int? CleanupWin32Error { get; set; }
        }
    }

    /// <summary>
    /// <c>-HistqTrustHost &lt;host&gt;</c> (QA builds only): the Trust Host dialog's scan and trust without its clicks,
    /// for the phase 9 ssh scenario, run on a worker as soon as <see cref="QaFlags.Start"/> runs (no tab is needed), then
    /// the process exits. <c>&lt;host&gt;</c> is <c>name</c> or <c>[name]:port</c>, checked by
    /// <see cref="HostKeyTrust.Validate"/>. The keys are scanned as <see cref="RepoTabSession.ScanHostKeyAsync"/> does
    /// (ssh-keyscan of <see cref="SshTools.Default"/> with the base environment a tab's git runs with, built here from the
    /// app's resolved git without the gitPath preference), then written by <see cref="RepoTabSession.TrustHostKeyAsync"/>
    /// as the dialog's Trust Host does: into the user's REAL <c>%USERPROFILE%\.ssh\known_hosts</c> (unlike
    /// <see cref="QaSshProbe"/>; clean it with <c>ssh-keygen -R &lt;host&gt;</c>). Writes
    /// <c>&lt;stateDir&gt;\Probes\trust-host.json</c>: <c>host</c> (as given, sanitized), <c>knownHostsName</c>,
    /// <c>keys</c> (each <c>type</c> and SHA256 <c>fingerprint</c>, sanitized; kept when the trust is refused),
    /// <c>trusted</c>, <c>failedStep</c> (host, git, scan or trust), <c>errorKind</c> (a
    /// <see cref="HostKeyTrustErrorKind"/> such as KeyChanged, NoKeys, ToolNotFound or InvalidHost;
    /// <c>GitError.&lt;kind&gt;</c>; else the exception's type), <c>knownHostsUnchanged</c> (a failed trust step:
    /// known_hosts' bytes the same after, a missing file still missing), <c>ok</c> (trusted) and <c>error</c> (sanitized,
    /// URL credentials removed). Exits 0 when trusted, 1 when not (refused or failed; <c>qa-data.sh check-trust</c> is the
    /// verdict), 2 for a bad host, 3 when not done in 2 minutes.
    /// </summary>
    internal sealed class QaTrustHostProbe
    {
        private const string Flag = "-HistqTrustHost";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(2);

        private readonly string _given;
        private readonly HostKeyTrust.Host? _host;
        private readonly HostKeyTrustError? _flagError;
        private string _file = string.Empty;
        private int _finished;

        private QaTrustHostProbe(string given, HostKeyTrust.Host? host, HostKeyTrustError? flagError)
        {
            _given = given;
            _host = host;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaTrustHostProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            string given = new LaunchFlags(arguments).String(Flag) ?? string.Empty;
            try
            {
                HostKeyTrust.Host host = Parse(given);
                HostKeyTrust.Validate(host);
                return new QaTrustHostProbe(given, host, null);
            }
            catch (HostKeyTrustError error)
            {
                return new QaTrustHostProbe(given, null, error);
            }
        }

        /// <summary><c>name</c>, or <c>[name]:port</c> (a port that is not a number: an invalid host; one out of range
        /// is refused by <see cref="HostKeyTrust.Validate"/>).</summary>
        private static HostKeyTrust.Host Parse(string text)
        {
            if (!text.StartsWith('['))
                return new HostKeyTrust.Host(text);
            int close = text.IndexOf("]:", StringComparison.Ordinal);
            if (close < 2 || !int.TryParse(text.AsSpan(close + 2), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int port))
                throw HostKeyTrustError.InvalidHost(text);
            return new HostKeyTrust.Host(text[1..close], port);
        }

        /// <summary>Runs the probe on a worker; it writes its file and exits the process.</summary>
        public void Start(StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "trust-host.json");
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish(
                    new TrustHostResult
                    {
                        Host = DisplayText.Sanitize(_given, 300),
                        Error = $"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes",
                    },
                    3),
                TaskScheduler.Default);
            _ = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            var result = new TrustHostResult { Host = DisplayText.Sanitize(_given, 300) };
            if (_host is null)
            {
                result.FailedStep = "host";
                result.ErrorKind = _flagError?.Kind.ToString();
                result.Error = Shown(_flagError);
                Finish(result, 2);
                return;
            }

            result.KnownHostsName = DisplayText.Sanitize(_host.KnownHostsName, 300);
            string step = "git";
            try
            {
                GitExecutable git = await GitWarmup.GitAsync(null).ConfigureAwait(false);
                Dictionary<string, string> @base = GitInvocation.BaseEnvironment(gitExecutable: git.ExecutablePath);
                step = "scan";
                HostKeyTrust.Scan scan = await Task.Run(() => new HostKeyTrust(@base).ScanAsync(_host)).ConfigureAwait(false);
                result.Keys =
                [
                    .. scan.Keys.Select(key => new TrustKey
                    {
                        Type = DisplayText.Sanitize(key.Type, 40),
                        Fingerprint = DisplayText.Sanitize(key.Fingerprint, 100),
                    }),
                ];
                step = "trust";
                string knownHosts = HostKeyTrust.DefaultKnownHosts;
                byte[]? before = File.Exists(knownHosts) ? File.ReadAllBytes(knownHosts) : null;
                try
                {
                    await RepoTabSession.TrustHostKeyAsync(scan).ConfigureAwait(false);
                    result.Trusted = true;
                }
                catch (Exception)
                {
                    byte[]? after = File.Exists(knownHosts) ? File.ReadAllBytes(knownHosts) : null;
                    result.KnownHostsUnchanged = before is null ? after is null : after is not null && before.AsSpan().SequenceEqual(after);
                    throw;
                }
            }
            catch (Exception error)
            {
                result.FailedStep = step;
                result.ErrorKind = error switch
                {
                    HostKeyTrustError trust => trust.Kind.ToString(),
                    GitError gitError => "GitError." + gitError.Kind,
                    _ => error.GetType().Name,
                };
                result.Error = Shown(error);
            }

            result.Ok = result.Trusted;
            Finish(result, result.Ok ? 0 : 1);
        }

        private static string Shown(Exception? error) => error is null
            ? "no host"
            : DisplayText.Sanitize(DisplayText.RedactUrlCredentials($"{error.GetType().Name}: {error.Message}"), 500);

        /// <summary>Writes <paramref name="result"/>, then exits with <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(TrustHostResult result, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, JsonSerializer.Serialize(result, QaFlags.JsonOptions));
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.Message}");
            }

            Environment.Exit(code);
        }

        /// <summary>trust-host.json.</summary>
        private sealed class TrustHostResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public string Host { get; set; } = string.Empty;
            public string? KnownHostsName { get; set; }
            public List<TrustKey>? Keys { get; set; }
            public bool Trusted { get; set; }
            public string? FailedStep { get; set; }
            public string? ErrorKind { get; set; }
            public bool? KnownHostsUnchanged { get; set; }
        }

        private sealed class TrustKey
        {
            public string Type { get; set; } = string.Empty;
            public string Fingerprint { get; set; } = string.Empty;
        }
    }

    /// <summary>
    /// <c>-HistqAutoFetchSeconds &lt;n&gt;</c> (QA builds only; n from 5 to 600, anything else reads as absent): every
    /// tab's auto-fetch timer runs every n seconds instead of the interval's minutes, but only while
    /// <see cref="PrefKey.AutoFetchMinutes"/> holds an offered value (<see cref="RepoTabSession.OfferedAutoFetchMinutes"/>:
    /// Off, or a hand-written value, still stops the timer). Read once, from the launch arguments, at the first use.
    /// With the flag, <c>&lt;stateDir&gt;\Probes\autofetch.json</c> (the state dir resolved as Program resolves it) is a
    /// JSON list of this process's auto-fetch events in the order they were recorded, rewritten whole and atomically
    /// (a temp file moved over it) after each one; each event names its tab by the repo folder's name
    /// (<c>folder</c>) and has its UTC <c>time</c> (fixed width: they compare as strings):
    /// <list type="bullet">
    /// <item><c>event: "schedule"</c>: the tab's first interval read (at its start, <c>stopped</c> too when it starts
    /// with Off or a value not offered), then each read that gives a new interval (a change of the preference that
    /// changes it): <c>prefValue</c> (the stored value read), <c>state</c> (<c>started</c> or
    /// <c>stopped</c>), <c>effectivePeriodSeconds</c> (the timer's period; 0 when stopped) and
    /// <c>overrideSeconds</c>.</item>
    /// <item><c>event: "tick"</c>: one timer tick, <c>time</c> its start: <c>result</c> <c>skipped</c> with a
    /// <c>reason</c> (an operation of the tab runs, git not resolved yet, the tab closed during the fetch), or <c>ran</c> with <c>refsBefore</c> and
    /// <c>refsAfter</c> (<c>ref</c> and <c>object</c> of <c>for-each-ref refs/remotes refs/tags</c>), <c>errorKind</c>
    /// (the failure's kind as the tab logs it, never git's words or a URL) and <c>refsError</c> (a refs read that
    /// failed: its type only).</item>
    /// </list>
    /// <c>qa-data.sh check-autofetch</c> grades the file.
    /// </summary>
    internal static class QaAutoFetch
    {
        private const string Flag = "-HistqAutoFetchSeconds";

        private static readonly TimeSpan RefsLimit = TimeSpan.FromSeconds(30);

        /// <summary>The flag's seconds; null without a valid flag.</summary>
        private static readonly int? Seconds = ReadSeconds();

        /// <summary>autofetch.json; null without the flag.</summary>
        private static readonly string? ProbeFile = Seconds is null
            ? null
            : Path.Combine(
                StatePaths.Resolve([.. Environment.GetCommandLineArgs().Skip(1)], Environment.GetEnvironmentVariable).Root,
                "Probes", "autofetch.json");

        private static readonly Lock Gate = new();
        private static readonly Lock WriteGate = new();
        private static readonly List<AutoFetchEvent> Events = [];

        /// <summary>The timer's period while the interval is an offered one; null without the flag.</summary>
        public static TimeSpan? Period => Seconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;

        private static int? ReadSeconds()
        {
            var flags = new LaunchFlags([.. Environment.GetCommandLineArgs().Skip(1)]);
            int? seconds = flags.Int(Flag);
            if (seconds is >= 5 and <= 600)
                return seconds;
            if (flags.String(Flag) is not null)
                Trace.WriteLine($"Histq: {Flag} needs a number of seconds from 5 to 600; ignored");
            return null;
        }

        /// <summary>A schedule event of the tab at <paramref name="path"/>: the interval read from
        /// <paramref name="prefValue"/> started a timer at <paramref name="period"/>, or stopped it (null).</summary>
        public static void Scheduled(string path, int prefValue, TimeSpan? period)
        {
            if (ProbeFile is null)
                return;
            Append(new AutoFetchEvent
            {
                Time = Now(),
                Folder = FolderName(path),
                Event = "schedule",
                PrefValue = prefValue,
                State = period is null ? "stopped" : "started",
                EffectivePeriodSeconds = period?.TotalSeconds ?? 0,
                OverrideSeconds = Seconds,
            });
        }

        /// <summary>A tick of the tab at <paramref name="path"/> that did not fetch, for <paramref name="reason"/>.</summary>
        public static void Skipped(string path, string reason)
        {
            if (ProbeFile is null)
                return;
            Append(new AutoFetchEvent
            {
                Time = Now(),
                Folder = FolderName(path),
                Event = "tick",
                Result = "skipped",
                Reason = reason,
            });
        }

        /// <summary>A tick that fetches starts: its time and the refs before (off the UI thread); null without the
        /// flag. Never throws.</summary>
        public static async Task<AutoFetchEvent?> BeginTickAsync(
            string path, GitRunner? runner, IReadOnlyDictionary<string, string>? @base)
        {
            if (ProbeFile is null)
                return null;
            var tick = new AutoFetchEvent { Time = Now(), Folder = FolderName(path), Event = "tick", Result = "ran" };
            (tick.RefsBefore, tick.RefsError) = await ReadRefsAsync(path, runner, @base);
            return tick;
        }

        /// <summary>The tick <paramref name="tick"/> ended (null: nothing to record): skipped for
        /// <paramref name="skipped"/> when nothing ran, else the refs after and <paramref name="errorKind"/>. Never
        /// throws.</summary>
        public static async Task EndTickAsync(
            AutoFetchEvent? tick, string path, GitRunner? runner, IReadOnlyDictionary<string, string>? @base,
            string? skipped, string? errorKind)
        {
            if (tick is null)
                return;
            if (skipped is not null)
            {
                tick.Result = "skipped";
                tick.Reason = skipped;
                tick.RefsBefore = null;
                tick.RefsError = null;
            }
            else
            {
                tick.ErrorKind = errorKind;
                (List<AutoFetchRef>? after, string? error) = await ReadRefsAsync(path, runner, @base);
                tick.RefsAfter = after;
                tick.RefsError ??= error;
            }

            Append(tick);
        }

        /// <summary>The remote-tracking branches and tags with their objects, in git's order, off the UI thread; or
        /// the read's failure type.</summary>
        private static Task<(List<AutoFetchRef>? Refs, string? Error)> ReadRefsAsync(
            string path, GitRunner? runner, IReadOnlyDictionary<string, string>? @base) =>
            Task.Run<(List<AutoFetchRef>?, string?)>(async () =>
            {
                if (runner is null || @base is null)
                    return (null, "git not resolved");
                try
                {
                    GitResult result = await runner.RunAsync(
                        ["for-each-ref", "--format=%(refname)%00%(objectname)", "refs/remotes", "refs/tags"], path,
                        @base, timeout: RefsLimit).ConfigureAwait(false);
                    return (
                    [
                        .. result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(line => line.Split('\0'))
                            .Select(fields => new AutoFetchRef
                            {
                                Ref = fields[0],
                                Object = fields.Length > 1 ? fields[1] : null,
                            }),
                    ], null);
                }
                catch (Exception error)
                {
                    return (null, error.GetType().Name);
                }
            });

        /// <summary>Adds <paramref name="item"/> to the list, then rewrites autofetch.json off the caller's
        /// thread.</summary>
        private static void Append(AutoFetchEvent item)
        {
            lock (Gate)
                Events.Add(item);
            _ = Task.Run(Write);
        }

        /// <summary>The whole list, written to a temp file moved over autofetch.json (the latest list wins: each write
        /// takes it as it is then). A failure is only traced.</summary>
        private static void Write()
        {
            try
            {
                lock (WriteGate)
                {
                    string json;
                    lock (Gate)
                        json = JsonSerializer.Serialize(Events, QaFlags.JsonOptions);
                    string file = ProbeFile!;
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    string temp = file + ".partial";
                    File.WriteAllText(temp, json);
                    File.Move(temp, file, overwrite: true);
                }
            }
            catch (Exception error)
            {
                Trace.WriteLine($"Histq: autofetch.json not written: {error.GetType().Name}");
            }
        }

        private static string Now() =>
            DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", System.Globalization.CultureInfo.InvariantCulture);

        private static string FolderName(string path) =>
            Path.GetFileName(Path.TrimEndingDirectorySeparator(path));

        /// <summary>One autofetch.json entry.</summary>
        internal sealed class AutoFetchEvent
        {
            public string? Time { get; set; }
            public string? Folder { get; set; }
            public string? Event { get; set; }
            public int? PrefValue { get; set; }
            public string? State { get; set; }
            public double? EffectivePeriodSeconds { get; set; }
            public int? OverrideSeconds { get; set; }
            public string? Result { get; set; }
            public string? Reason { get; set; }
            public List<AutoFetchRef>? RefsBefore { get; set; }
            public List<AutoFetchRef>? RefsAfter { get; set; }
            public string? ErrorKind { get; set; }
            public string? RefsError { get; set; }
        }

        internal sealed class AutoFetchRef
        {
            public string? Ref { get; set; }
            public string? Object { get; set; }
        }
    }

    /// <summary>A tab's content as the click probe reads it (<see cref="TabContentHost.QaState"/>).</summary>
    /// <param name="Kind">"repo", "missing", "welcome", or "none" when nothing is mounted for the tab.</param>
    /// <param name="Visible">The content is Visible (the selected tab's).</param>
    /// <param name="Placeholder">A repo layout whose graph placeholder is up.</param>
    /// <param name="Failed">A repo layout showing its load's error.</param>
    internal readonly record struct QaContentState(string Kind, bool Visible, bool Placeholder, bool Failed);

    /// <summary>What the tab probes read of a window (<see cref="QaTabProbes"/>).</summary>
    public sealed partial class MainWindow
    {
        /// <summary>The tabs view shown now, whose presses pick tabs: the vertical panel or the title bar's strip.</summary>
        internal ITabDragHost QaTabsHost =>
            TabPosition == TabPosition.Left ? VerticalTabs : AppTitleBar.TabStrip;

        /// <summary>The selected tab's area.</summary>
        internal TabContentHost QaContentHost => ContentHost;

        /// <summary>The shown tabs view draws the tab <paramref name="id"/> as selected.</summary>
        internal bool QaShowsSelected(Guid id) =>
            TabPosition == TabPosition.Left ? VerticalTabs.QaShowsSelected(id) : AppTitleBar.TabStrip.QaShowsSelected(id);
    }
}

namespace Histq.App.Shell
{
    /// <summary>The workspace commands as <see cref="QaFlags"/> drives them, through the same paths as the menus, with
    /// the outcome checked here (those paths report a failure only as a toast and a trace line).</summary>
    internal sealed partial class WindowManager
    {
        /// <summary>Opens the workspace file at <paramref name="path"/> as Open Workspace… does; the open workspace, or
        /// an exception saying why it did not open.</summary>
        internal async Task<WorkspaceDocument> QaOpenWorkspaceAsync(string path)
        {
            await OpenWorkspaceAsync(path, null);
            string key = await Task.Run(() => WorkspaceFile.IdentityKey(path));
            if (OpenWorkspaceAt(key) is { } workspace)
                return workspace;

            // The open reported only a toast: read the file again for the reason.
            string reason = await Task.Run(() =>
            {
                try
                {
                    WorkspaceDocument.Open(path);
                    return "it reads, but no window of it is open";
                }
                catch (Exception error)
                {
                    return Reason(error);
                }
            });
            throw new InvalidOperationException($"\"{path}\" did not open: {reason}");
        }

        /// <summary>Waits until no repo key read or folder check is pending (their results applied to the tabs); false
        /// when some still are after <paramref name="limit"/>.</summary>
        internal async Task<bool> QaSettleAsync(TimeSpan limit)
        {
            var clock = Stopwatch.StartNew();
            while (_pendingChecks > 0)
            {
                if (clock.Elapsed >= limit)
                    return false;
                // Resumes on the UI thread, where the checks apply their results.
                await Task.Delay(50);
            }

            return true;
        }

        /// <summary>
        /// Save Workspace As… to <paramref name="path"/> without a picker: <paramref name="workspace"/> (written there
        /// and rebound to it), else the front window's workspace, else every Untitled window joins a new workspace
        /// there. Throws when the workspace did not end up at <paramref name="path"/>.
        /// </summary>
        internal async Task QaSaveWorkspaceAsAsync(WorkspaceDocument? workspace, string path)
        {
            if (_windows.Count == 0)
                throw new InvalidOperationException("no window is open");
            MainWindow window;
            if (workspace is not null)
            {
                window = _windows.Find(member => member.Workspace == workspace)
                    ?? throw new InvalidOperationException("the workspace has no window open");
            }
            else
            {
                window = _windows[0];
                workspace = OpenWorkspaceOf(window);
                if (window.Workspace is not null && workspace is null)
                    throw new InvalidOperationException("the front window's workspace is closing");
            }

            if (workspace is not null)
            {
                if (!_workspaces.Contains(workspace) || workspace.IsClosing)
                    throw new InvalidOperationException("the workspace closed before it was saved");
                await RebindWorkspaceAsync(window, workspace, path);
            }
            else
            {
                await SaveUntitledAsAsync(window, path);
                workspace = window.Workspace;
            }

            string key = await Task.Run(() => WorkspaceFile.IdentityKey(path));
            if (workspace is null || !_workspaces.Contains(workspace) || !PathFlavor.Host.KeysEqual(workspace.Key, key))
                throw new IOException($"Save Workspace As to \"{path}\" did not complete (see trace for the reason)");
        }

        /// <summary>Quits as File › Exit does before its windows close: the session (with every window) and every
        /// changed workspace file are written, and the preference writes waited for. The windows stay; the caller
        /// exits the process.</summary>
        internal void QaQuit()
        {
            _quitting = true;
            _store.Flush();
            FlushWrites();
        }

        /// <summary>
        /// <c>-HistqMoveTab &lt;title&gt;:new</c>: File › New Window from <paramref name="source"/> (in its workspace, as
        /// <see cref="NewWindow"/>), then the tab <paramref name="id"/> moves there through <see cref="MoveTab"/>, as Move
        /// Tab to Window › does. Null once moved (an emptied source window closed on its next turn); else why not, and the
        /// new window closes again.
        /// </summary>
        internal async Task<string?> QaMoveTabToNewWindowAsync(Guid id, MainWindow source)
        {
            var before = _windows.ToHashSet();
            NewWindow(source);
            if (_windows.Find(window => !before.Contains(window)) is not { } destination)
                return "File › New Window opened no window";

            string? refusal = MoveRefusal(id, source, destination);
            if (refusal is null && !MoveTab(id, source, destination))
                refusal = "MoveTab did not move it (see the toast in its window)";
            if (refusal is not null)
            {
                destination.Close();
                return refusal;
            }

            // A source left with no tab closes on a later turn: wait for it, so the walk never sees it.
            var clock = Stopwatch.StartNew();
            while (_windows.Exists(window => window.Tabs.Tabs.Count == 0) && clock.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(50);
            return null;
        }
    }

    /// <summary>What the tab click probe reads of a window's tab content (<see cref="QaTabProbes"/>).</summary>
    public sealed partial class TabContentHost
    {
        /// <summary>The repo layouts mounted now (the shown one and the kept ones).</summary>
        internal int QaMountedLayouts => _mounted.Values.Count(mounted => mounted.Kind == ContentKind.Repo);

        /// <summary>The titles of the tabs of <paramref name="tabs"/> whose repo layout is mounted, in tab order.</summary>
        internal List<string> QaMountedRepoTitles(WindowTabs tabs) =>
            [.. tabs.Tabs
                .Where(tab => _mounted.TryGetValue(tab.Id, out Mounted? mounted) && mounted.Kind == ContentKind.Repo)
                .Select(tab => tab.Title)];

        /// <summary>The selected tab's repo layout when it is mounted (<see cref="QaRowClickProbe"/>); null otherwise.</summary>
        internal RepoLayoutView? QaShownLayout(WindowTabs tabs) =>
            tabs.SelectedTabId is { } id && _mounted.TryGetValue(id, out Mounted? mounted)
                ? mounted.Element as RepoLayoutView
                : null;

        /// <summary>The tab <paramref name="id"/>'s mounted content as it stands now; reads only (a Rendering handler
        /// calls it).</summary>
        internal QaContentState QaState(Guid id)
        {
            if (!_mounted.TryGetValue(id, out Mounted? mounted))
                return new QaContentState("none", false, false, false);
            bool visible = mounted.Element.Visibility == Visibility.Visible;
            if (mounted.Element is RepoLayoutView layout)
                return new QaContentState("repo", visible, layout.QaShowsPlaceholder, layout.QaLoadFailed);
            string kind = mounted.Kind switch
            {
                ContentKind.Missing => "missing",
                ContentKind.Checking => "checking",
                _ => "welcome",
            };
            return new QaContentState(kind, visible, false, false);
        }
    }
}

namespace Histq.App.Shell.Tabs
{
    /// <summary>The tab click probe's highlight check (<see cref="QaTabProbes"/>).</summary>
    public sealed partial class TabStrip
    {
        /// <summary>The tab's element draws it selected.</summary>
        internal bool QaShowsSelected(Guid id) => _tabViews.TryGetValue(id, out TabItemView? view) && view.IsSelected;
    }

    /// <summary>The tab click probe's highlight check (<see cref="QaTabProbes"/>).</summary>
    public sealed partial class VerticalTabsPanel
    {
        /// <summary>The tab's row, or its pinned cell, draws it selected.</summary>
        internal bool QaShowsSelected(Guid id) =>
            (_rows.TryGetValue(id, out VerticalTabRow? row) && row.IsSelected) || _grid.QaShowsSelected(id);
    }

    /// <summary>The tab click probe's highlight check (<see cref="QaTabProbes"/>).</summary>
    internal sealed partial class VerticalPinnedGrid
    {
        /// <summary>The tab's pinned cell draws it selected.</summary>
        internal bool QaShowsSelected(Guid id) => _cells.TryGetValue(id, out VerticalPinnedCell? cell) && cell.IsSelected;
    }
}

namespace Histq.App.Repo
{
    /// <summary>What the tab click probe reads of a repo layout (<see cref="QaTabProbes"/>).</summary>
    public sealed partial class RepoLayoutView
    {
        /// <summary>The graph's placeholder is up (no rows yet, no error).</summary>
        internal bool QaShowsPlaceholder => GraphPlaceholder.Visibility == Visibility.Visible;

        /// <summary>The graph area shows the load's error.</summary>
        internal bool QaLoadFailed => GraphFailure.Visibility == Visibility.Visible;

        /// <summary>The graph (<see cref="QaRowClickProbe"/>).</summary>
        internal GraphView QaGraph => _graph;

        /// <summary>The detail's info card (<see cref="QaRowClickProbe"/>).</summary>
        internal CommitSummaryView QaSummary => _detail.Summary;

        /// <summary>The detail panel (<see cref="QaRowClickProbe"/>' files card).</summary>
        internal CommitDetailPanel QaDetail => _detail;

        /// <summary>The sidebar (<see cref="QaRowClickProbe"/>).</summary>
        internal SidebarView QaSidebar => _sidebar;

        /// <summary>The graph row a click on <paramref name="row"/> reveals now (the same resolution as the click's);
        /// -1 for none.</summary>
        internal long QaTargetRow(SidebarRow row) => Resolve(row.Targets) is { } item ? _graph.RowOf(item) : -1;

        /// <summary>The search bar Ctrl+F opens now (<see cref="QaRepoProbes"/>): the open diff's find in file, else the
        /// graph search.</summary>
        internal GraphSearchBar QaSearch => IsDiffOpen ? _diff!.FindBar : _search;

        /// <summary>The tab's session and folder (<see cref="QaRepoProbes"/>' watch probe).</summary>
        internal RepoTabSession QaSession => _session;

        internal string QaPath => _path;

        /// <summary>The open file's diff (made at the first open; <see cref="QaRowClickProbe"/>' files mode,
        /// <see cref="QaRepoProbes"/>' open file).</summary>
        internal DiffView? QaDiff => _diff;

        /// <summary>A diff shows in the graph's place.</summary>
        internal bool QaDiffOpen => IsDiffOpen;

        /// <summary>The WIP row's panel (made at the first WIP selection; <see cref="QaRepoProbes"/>' stage file).</summary>
        internal WipPanel? QaWip => _wipDetail;

        /// <summary>The open tool's view while it shows in the graph's place; null otherwise (<see cref="QaRepoProbes"/>'
        /// tool walk).</summary>
        internal UIElement? QaToolView => IsToolOpen ? _toolCard!.Child : null;

        /// <summary>Esc's close of the open diff (<see cref="QaRepoProbes"/>' editor run <c>leave:esc</c>).</summary>
        internal void QaCloseDiff() => CloseDiff(focusGraph: true);
    }

    /// <summary>What the watch probe reads of a session (<see cref="QaRepoProbes"/>).</summary>
    internal sealed partial class RepoTabSession
    {
        /// <summary>The repo is watched (its watcher started).</summary>
        internal bool QaWatching
        {
            get
            {
                lock (_gate)
                    return _watcher is not null;
            }
        }

        /// <summary>The session's git runner (in the app's process job) and base environment; nulls before they are
        /// set up.</summary>
        internal (GitRunner? Runner, IReadOnlyDictionary<string, string>? Environment) QaGit => (_runner, _base);
    }
}

namespace Histq.App.Detail
{
    /// <summary>What the stage file probe reads and drives of the WIP panel (<see cref="QaRepoProbes"/>).</summary>
    public sealed partial class WipPanel
    {
        /// <summary>The Unstaged card as drawn lists <paramref name="path"/>.</summary>
        internal bool QaUnstagedLists(string path) =>
            _unstagedFiles.Any(file => string.Equals(file.Path, path, StringComparison.Ordinal));

        /// <summary>The Staged card as drawn lists <paramref name="path"/>.</summary>
        internal bool QaStagedLists(string path) =>
            _stagedFiles.Any(file => string.Equals(file.Path, path, StringComparison.Ordinal));

        /// <summary>The Stage File button of the Unstaged card's <paramref name="path"/>: the same call its click makes.</summary>
        internal Task<bool> QaStage(string path) =>
            Stage([.. _unstagedFiles.Where(file => string.Equals(file.Path, path, StringComparison.Ordinal))]);

        /// <summary>A click on the Unstaged card's <paramref name="path"/> row: its unstaged diff opens (the same call
        /// the row's click makes); false when the card does not list it.</summary>
        internal bool QaOpenUnstaged(string path)
        {
            if (_unstagedFiles.FirstOrDefault(file => string.Equals(file.Path, path, StringComparison.Ordinal)) is not { } file)
                return false;
            _session.SelectFile(Target(file, staged: false));
            return true;
        }
    }
}

namespace Histq.App.Graph
{
    /// <summary>What the repo probes drive and read of the graph (<see cref="QaRepoProbes"/>).</summary>
    public sealed partial class GraphView
    {
        /// <summary>The line through the commit <paramref name="hash"/> armed as the pointer's dwell arms it, then
        /// focused as a press on it focuses it (<see cref="ToggleLineFocus"/>); no pointer rests there, so it is disarmed
        /// again. False when the commit is not in the shown log, has no line, or its line was focused (the press brought
        /// the rest back).</summary>
        internal bool QaFocusLine(string hash)
        {
            if (_source is not { } source || !source.Data.Snapshot.CommitIndex.TryGetValue(hash, out int index)
                || LineThrough(hash) is not { } line)
            {
                return false;
            }

            _lines.Armed = line;
            _armedAnchor = hash;
            bool focused = ToggleLineFocus(new GraphLineHit(index, -1)) && _lines.Focused is not null;
            DisarmLine();
            return focused;
        }

        /// <summary>The shown rows' branch claims are in (branches fade under a dimming only then).</summary>
        internal bool QaHasClaims => _source?.Claims is not null;

        /// <summary>A line is focused.</summary>
        internal bool QaLineFocused => _lines.Focused is not null;

        /// <summary>The focused line's commits; 0 for none.</summary>
        internal int QaFocusedCommits => _lines.Focused?.Count ?? 0;

        /// <summary>The shown rows, and how many of them draw dimmed and faded now.</summary>
        internal (long Rows, long Dimmed, long Faded) QaShadedRows()
        {
            if (_source is not { } source)
                return (0, 0, 0);
            long dimmed = 0, faded = 0;
            for (long row = 0; row < source.Count; row++)
            {
                if (source.IsDimmed(row))
                    dimmed++;
                if (source.IsFaded(row))
                    faded++;
            }

            return (source.Count, dimmed, faded);
        }
    }

    /// <summary>What the repo probes drive of a search bar, the graph's or the open diff's (<see cref="QaRepoProbes"/>).</summary>
    public sealed partial class GraphSearchBar
    {
        /// <summary>Opens the search as Ctrl+F does, with <paramref name="query"/> typed in its field.</summary>
        internal void QaFind(string query)
        {
            Open();
            QueryBox.Text = query;
        }

        /// <summary>Enter (next match) or Shift+Enter (previous).</summary>
        internal void QaStep(bool next)
        {
            if (next)
                _search.Next();
            else
                _search.Previous();
        }
    }
}

namespace Histq.App.Sidebar
{
    /// <summary>What the row click probe's sidebar mode reads and drives (<see cref="QaRowClickProbe"/>).</summary>
    public sealed partial class SidebarView
    {
        /// <summary><c>-HistqShowHidden YES</c>: the Local, Remote and Tags cards list their hidden rows, as their eyes do.</summary>
        internal void QaShowHidden()
        {
            foreach (Card card in new[] { _local, _remote, _tags })
            {
                card.ShowsHidden = true;
                ApplyFilter(card);
                UpdateCard(card);
            }
        }

        /// <summary>The refs came (the Local, Remote and Tags cards have rows).</summary>
        internal bool QaHasRefs => _refs is not null;

        /// <summary>The Local, Remote and Tags cards' ref rows, in that order (all of them, not through a filter; never a
        /// folder row, which only the shown lists hold).</summary>
        internal IEnumerable<SidebarRow> QaRefRows() =>
            new[] { _local, _remote, _tags }.SelectMany(card => card.Rows ?? []);

        /// <summary>The ref row named <paramref name="name"/>: a full ref name, else a local branch, a remote branch or a
        /// tag of that short name, in that order; null for none.</summary>
        internal SidebarRow? QaFind(string name)
        {
            List<SidebarRow> rows = [.. QaRefRows()];
            foreach (string key in new[] { name, "refs/heads/" + name, "refs/remotes/" + name, "refs/tags/" + name })
            {
                if (rows.Find(row => string.Equals(row.Key, key, StringComparison.Ordinal)) is { } found)
                    return found;
            }

            return null;
        }

        /// <summary>Shows <paramref name="row"/>'s tab, opens its card, closes its filter and opens the folders it sits in,
        /// so the row is listed as a pointer would click it; true when anything changed.</summary>
        internal bool QaPrepare(SidebarRow row)
        {
            Card card = row.Kind switch
            {
                SidebarRowKind.Local => _local,
                SidebarRowKind.Remote => _remote,
                SidebarRowKind.Tag => _tags,
                SidebarRowKind.Worktree => _worktrees,
                _ => _stashes,
            };
            SidebarTab tab = row.Kind == SidebarRowKind.Tag ? SidebarTab.Tags : SidebarTab.Branches;
            bool changed = false;
            if (Tab != tab)
            {
                ShowTab(tab);
                changed = true;
            }

            if (card.Searching)
            {
                CloseSearch(card);
                changed = true;
            }

            if (!card.Expanded)
            {
                ToggleExpanded(card);
                changed = true;
            }

            if (row.TreeName is { } treeName)
            {
                string prefix = row.Kind switch
                {
                    SidebarRowKind.Local => "refs/heads/",
                    SidebarRowKind.Tag => "refs/tags/",
                    _ => "refs/remotes/" + row.Group + "/",
                };
                bool opened = false;
                foreach (RefTreeRow<string>.Folder folder in RefTree.Rows([treeName], name => name).OfType<RefTreeRow<string>.Folder>())
                    opened |= _collapsedFolders.Remove(prefix + folder.Id);
                if (opened)
                {
                    ApplyFilter(card);
                    changed = true;
                }
            }

            return changed;
        }
    }
}

namespace Histq.App.Detail
{
    /// <summary>What the row click probe reads of the detail panel (<see cref="QaRowClickProbe"/>' filesMs).</summary>
    internal sealed partial class CommitDetailPanel
    {
        /// <summary>The selected row has a Files card (a commit or a stash).</summary>
        internal bool QaFilesExpected => _filesCard.Visibility == Visibility.Visible;

        /// <summary>The Files card shows the files, that there are none, or why they could not be read (not its
        /// placeholder).</summary>
        internal bool QaShowsFiles => _files.Filled;

        /// <summary>The Files card (<see cref="QaRowClickProbe"/>' files mode).</summary>
        internal FilesCard QaFilesCard => _files;
    }

    /// <summary>What the row click probe's files mode reads of a files card.</summary>
    internal sealed partial class FilesCard
    {
        internal FileListView QaList => _list;
    }

    /// <summary>What the row click probe's files mode reads and drives of a file list.</summary>
    internal sealed partial class FileListView
    {
        /// <summary>The file rows shown (never a folder row), in order.</summary>
        internal IEnumerable<FileListRow> QaFileRows() => _rows.Where(row => row.File is not null);

        /// <summary>A click on <paramref name="row"/> as the list's ItemClick handles it: the row selected, then
        /// <see cref="FileClicked"/>.</summary>
        internal void QaClick(FileListRow row)
        {
            _selectedPath = row.Path;
            SyncSelection();
            FileClicked?.Invoke(row.File!);
        }

        /// <summary>The list shows <paramref name="row"/> selected.</summary>
        internal bool QaShowsSelected(FileListRow row) => ReferenceEquals(_list.SelectedItem, row);
    }
}

namespace Histq.App.Diff
{
    /// <summary>What the probes read of the open file's diff (<see cref="QaRowClickProbe"/>, <see cref="QaRepoProbes"/>).</summary>
    public sealed partial class DiffView
    {
        /// <summary>The lines' skeleton is up.</summary>
        internal bool QaShowsPlaceholder => Placeholder.Visibility == Visibility.Visible;

        /// <summary>The file's lines (rows to draw), its image's versions or its notice show, not the skeleton.</summary>
        internal bool QaShowsContent =>
            Placeholder.Visibility != Visibility.Visible
            && (NoticePanel.Visibility == Visibility.Visible || Images.Visibility == Visibility.Visible
                || Table.RowCount > 0);

        /// <summary>The loaded diff has lines.</summary>
        internal bool QaHasLines => _detail is { Content: FileDiffContent.Sections };

        /// <summary>The notice shown instead of lines; null for none.</summary>
        internal string? QaNotice => NoticePanel.Visibility == Visibility.Visible ? NoticeText.Text : null;

        /// <summary>The diff shown (a new one after each read); null for none.</summary>
        internal object? QaDetail => _detail;

        /// <summary>A hunk or line write runs (from the button's press to the write's end).</summary>
        internal bool QaLineWriteRunning => _lineWrite;

        /// <summary>The editor's text view holding a loaded text; null for none (<see cref="QaRepoProbes"/>' editor
        /// run).</summary>
        internal FileEditorView? QaEditor => _editor;
    }

    /// <summary>What the stage line probe reads of the open file's lines (<see cref="QaRepoProbes"/>).</summary>
    public sealed partial class DiffTableCanvas
    {
        /// <summary>The row of the added line whose new-file number is <paramref name="newLine"/> (a Split pair's new
        /// side); -1 for none.</summary>
        internal int QaRowOfAddedLine(int newLine)
        {
            for (int r = 0; r < _rows.Count; r++)
            {
                if ((_rows[r].Single ?? _rows[r].New) is { Kind: DiffRowKind.Added } row && row.NewLine == newLine)
                    return r;
            }

            return -1;
        }

        /// <summary>The hunk header row above <paramref name="row"/>; -1 for none.</summary>
        internal int QaHunkHeaderOf(int row)
        {
            for (int r = Math.Min(row, _rows.Count - 1); r >= 0; r--)
            {
                if (_rows[r].HunkHeader is not null)
                    return r;
            }

            return -1;
        }

        /// <summary>The text of <paramref name="row"/>'s line (a Split pair's new side), raw; null for none.</summary>
        internal string? QaRowText(int row) =>
            row >= 0 && row < _rows.Count ? (_rows[row].Single ?? _rows[row].New)?.Text : null;
    }
}

namespace Histq.App.History
{
    /// <summary>What the tool walk reads of a file history (<see cref="QaRepoProbes"/>).</summary>
    internal sealed partial class FileHistoryView
    {
        /// <summary>The list shows and its first row is laid out with an entry.</summary>
        internal bool QaDrawsRows => _list.Visibility == Visibility.Visible && _rows.Count > 0
            && _list.ContainerFromIndex(0)
                is Microsoft.UI.Xaml.Controls.ListViewItem { ActualHeight: > 0, Content: HistoryRowView };
    }

    /// <summary>What the tool walk reads of the reflog (<see cref="QaRepoProbes"/>).</summary>
    internal sealed partial class ReflogView
    {
        /// <summary>The list shows and its first row is laid out with an entry.</summary>
        internal bool QaDrawsRows => _list.Visibility == Visibility.Visible && _entries is { Count: > 0 }
            && _list.ContainerFromIndex(0)
                is Microsoft.UI.Xaml.Controls.ListViewItem { ActualHeight: > 0, Content: ReflogRowView };
    }
}

namespace Histq.App.Editor
{
    /// <summary>What the editor run drives of the editor's text (<see cref="QaRepoProbes"/>).</summary>
    internal sealed partial class FileEditorView
    {
        /// <summary>The character after the caret deleted as the Delete key deletes it (the editor run's delete): the
        /// key's time, then the control's own edit, read and coloured as a typed key's.</summary>
        internal void QaDeleteForward()
        {
            LastKeyTimestamp = Stopwatch.GetTimestamp();
            Microsoft.UI.Text.ITextSelection selection = _box.Document.Selection;
            selection.SetRange(selection.StartPosition, selection.StartPosition + 1);
            selection.SetText(Microsoft.UI.Text.TextSetOptions.None, string.Empty);
        }
    }
}
#endif
