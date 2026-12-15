#if HISTQ_QA
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Histq.App.Conflict;
using Histq.App.Detail;
using Histq.App.Diff;
using Histq.App.Editor;
using Histq.App.Graph;
using Histq.App.History;
using Histq.App.Rebase;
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
    /// <item><c>-HistqPushProbe &lt;name&gt;</c> with <c>-HistqPushRepo &lt;folder&gt;</c> and <c>-HistqPushUrl &lt;ssh
    /// url&gt;</c>: the push gate over ssh (a seeded canary credential withheld, the hook, a stale lease), see
    /// <see cref="QaPushProbe"/>.</item>
    /// <item><c>-HistqCloneProbe &lt;name&gt;</c> with <c>-HistqCloneUrl &lt;url&gt;</c> and <c>-HistqCloneDest
    /// &lt;folder&gt;</c> (and <c>-HistqSshKey &lt;path&gt;</c> for an ssh URL): a clone with the app's environment,
    /// see <see cref="QaCloneProbe"/>.</item>
    /// <item><c>-HistqToastProbe &lt;name&gt;</c> (with a repo tab, alone): the toast levels, kinds, titles,
    /// durations, the Copy text's redaction, the footer's running status timing and a closed tab's cards, see
    /// <see cref="QaToastProbe"/>.</item>
    /// <item><c>-HistqSyncProbe &lt;name&gt;</c> (with a repo tab whose <c>origin</c> is a local bare repository,
    /// alone): Pull (fast-forward only), Push, a rejected push and its Force Push offer, a first push, with the
    /// footer's click timing, see <see cref="QaSyncProbe"/>.</item>
    /// <item><c>-HistqWorktreeProbe &lt;name&gt;</c> (with a repo tab that has a <c>main</c> branch, alone): a
    /// worktree added, opened in a tab, merged into from the main tab, undone in its own tab, removed, and a Checkout
    /// File, with the footer's click timing, see <see cref="QaWorktreeProbe"/>.</item>
    /// <item><c>-HistqSubmoduleProbe &lt;name&gt;</c> (with a repo tab on a branch whose first submodule is checked out,
    /// alone): the submodule auto-update after a checkout that moves its gitlink, with the preference on and off, see
    /// <see cref="QaSubmoduleProbe"/>.</item>
    /// <item><c>-HistqCloneDialogProbe &lt;name&gt;</c> with <c>-HistqCloneUrl &lt;url&gt;</c> and <c>-HistqCloneDest
    /// &lt;folder&gt;</c> (and <c>-HistqSshKey &lt;path&gt;</c> for an ssh URL; alone): Repository › Clone… with its
    /// submodules, opened in a tab, and a failing clone of a URL with a password (no userinfo shown), see
    /// <see cref="QaCloneDialogProbe"/>.</item>
    /// <item><c>-HistqPatchProbe &lt;name&gt;</c> (with a repo tab on a fresh fx-ops copy, alone): Copy as Patch and
    /// Save as Patch of two commits, the branch reset back by raw git, the saved series applied as commits, undone and
    /// redone, a conflicting mailbox's am banner and Abort, with the footer's click timing, see
    /// <see cref="QaPatchProbe"/>.</item>
    /// <item><c>-HistqHtmlRun auto|interactive</c> (with <c>-HistqStateDir</c>, alone): the locked-down WebView2 page on
    /// canned pages in a window of its own (M8 hard gate 1; <c>-HistqHtmlNoBrowserArgs</c> starts WebView2 without
    /// its browser arguments), see <see cref="QaHtmlRun"/>.</item>
    /// <item><c>-HistqGitHubStub YES</c>: every hosting request is answered in process by the GitHub stub (installed by
    /// <see cref="App"/> before any window opens; zero requests leave the process), see <see cref="GitHubStub"/>, with
    /// <c>-HistqGitHubStubDelay "&lt;ms&gt;[,&lt;path part&gt;=&lt;ms&gt;...]"</c> and the Mac's other stub flags;
    /// <c>-HistqHostingStubKind gitlab</c> makes it GitLab's (<see cref="GitLabStub"/>, gitlab.com only), <c>bitbucket</c>
    /// Bitbucket Cloud's (<see cref="BitbucketStub"/>, api.bitbucket.org only) and <c>bbdc</c> Bitbucket Data Center's
    /// (<see cref="BitbucketDCStub"/>, bitbucket.example.com only).</item>
    /// <item><c>-HistqSignInRun github|gitlab</c> (with <c>-HistqGitHubStub YES</c>, for gitlab with
    /// <c>-HistqHostingStubKind gitlab</c>, and <c>-HistqStateDir</c>, alone): Settings › Integrations › Add Account ›
    /// GitHub or GitLab on the stub, then Disconnect; refused without the stub of its host; see
    /// <see cref="QaSignInRun"/>.</item>
    /// <item><c>-HistqPrRun stub</c> (with <c>-HistqGitHubStub YES</c>, <c>-HistqStateDir</c> and a repo tab) or
    /// <c>-HistqPrRun real:2</c> (no stub flag, the persistent profile's demo repo): a PRs tab row's click, the
    /// Conversation's placeholder and content timing, reply/resolve (and react on the stub) with their request counts;
    /// on the stub only, then the page steps (tab switches, inline comment, review, sidebar edits, close/reopen, merge;
    /// the repo from <c>qa-data.sh pr-stub-repo</c>, its origin a local bare repo; on GitLab's stub its own steps:
    /// approve/unapprove, award, Start thread, the Activity's sort, merge with Squash commits; on Bitbucket's no react,
    /// then approve, request changes, tasks, decline (and Data Center's reopen), merge with Close source branch); real
    /// mode cleans up its own reply and resolve; see <see cref="QaPrRun"/>.</item>
    /// <item><c>-HistqOpenSettings &lt;pane&gt;</c>: once the launch's windows are restored, the Settings window opens at
    /// that pane (<c>general</c>, <c>profiles</c>, <c>ssh</c>, <c>integrations</c>; unknown: the pane shown last), as Settings… does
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

        /// <summary>The persistent sign-in profile's fixed id (M8: <c>C:\HistqQA\persist\m8-github</c>, seeded by
        /// <c>windows/scripts/qa-data.sh persist-profile</c>, which prints the same id; its token lives in Credential
        /// Manager under <c>Histq/github.&lt;this id&gt;.github.com</c>). No stub run ever uses it
        /// (<see cref="QaSignInRun"/>).</summary>
        internal const string PersistentProfileIdText = "5C0E7A92-3F41-4B8D-9A6E-21D7B4F08C35";

        /// <summary><see cref="PersistentProfileIdText"/> as a GUID.</summary>
        internal static readonly Guid PersistentProfileId = new(PersistentProfileIdText);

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

        /// <summary>The push probe (<see cref="QaPushProbe"/>); null without its flag.</summary>
        private readonly QaPushProbe? _pushProbe;

        /// <summary>The toast probe (<see cref="QaToastProbe"/>); null without its flag.</summary>
        private readonly QaToastProbe? _toastProbe;

        /// <summary>The clone probe (<see cref="QaCloneProbe"/>); null without its flag.</summary>
        private readonly QaCloneProbe? _cloneProbe;

        /// <summary>The sync probe (<see cref="QaSyncProbe"/>); null without its flag.</summary>
        private readonly QaSyncProbe? _syncProbe;

        /// <summary>The worktree probe (<see cref="QaWorktreeProbe"/>); null without its flag.</summary>
        private readonly QaWorktreeProbe? _worktreeProbe;

        /// <summary>The submodule probe (<see cref="QaSubmoduleProbe"/>); null without its flag.</summary>
        private readonly QaSubmoduleProbe? _submoduleProbe;

        /// <summary>The Clone dialog probe (<see cref="QaCloneDialogProbe"/>); null without its flag.</summary>
        private readonly QaCloneDialogProbe? _cloneDialogProbe;

        /// <summary>The patch probe (<see cref="QaPatchProbe"/>); null without its flag.</summary>
        private readonly QaPatchProbe? _patchProbe;

        /// <summary>The WebView2 page run (<see cref="QaHtmlRun"/>); null without its flag.</summary>
        private readonly QaHtmlRun? _htmlRun;

        /// <summary>The stub sign-in run (<see cref="QaSignInRun"/>); null without its flag.</summary>
        private readonly QaSignInRun? _signInRun;

        /// <summary>The pull request run (<see cref="QaPrRun"/>); null without its flag.</summary>
        private readonly QaPrRun? _prRun;

        /// <summary>The Settings pane to open at launch; null without the flag.</summary>
        private readonly string? _openSettings;

        private QaFlags(
            string? openWorkspace, string? saveWorkspace, QaTabProbes? tabProbes, QaRowClickProbe? rowProbe,
            QaRepoProbes? repoProbes, QaSshProbe? sshProbe, QaNetEnvProbe? netEnvProbe,
            QaCredentialProbe? credentialProbe, QaTrustHostProbe? trustHostProbe, QaPushProbe? pushProbe,
            QaToastProbe? toastProbe, QaCloneProbe? cloneProbe, QaSyncProbe? syncProbe, QaWorktreeProbe? worktreeProbe,
            QaSubmoduleProbe? submoduleProbe, QaCloneDialogProbe? cloneDialogProbe, QaPatchProbe? patchProbe,
            QaHtmlRun? htmlRun, QaSignInRun? signInRun, QaPrRun? prRun, string? openSettings)
        {
            _htmlRun = htmlRun;
            _signInRun = signInRun;
            _prRun = prRun;
            _patchProbe = patchProbe;
            _submoduleProbe = submoduleProbe;
            _cloneDialogProbe = cloneDialogProbe;
            _cloneProbe = cloneProbe;
            _syncProbe = syncProbe;
            _worktreeProbe = worktreeProbe;
            _trustHostProbe = trustHostProbe;
            _pushProbe = pushProbe;
            _toastProbe = toastProbe;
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
                QaTrustHostProbe.Read(arguments), QaPushProbe.Read(arguments), QaToastProbe.Read(arguments),
                QaCloneProbe.Read(arguments), QaSyncProbe.Read(arguments), QaWorktreeProbe.Read(arguments),
                QaSubmoduleProbe.Read(arguments), QaCloneDialogProbe.Read(arguments), QaPatchProbe.Read(arguments),
                QaHtmlRun.Read(arguments), QaSignInRun.Read(arguments), QaPrRun.Read(arguments),
                NonEmpty(flags.String(OpenSettingsFlag)));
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
            _toastProbe?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _syncProbe?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _worktreeProbe?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _submoduleProbe?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _cloneDialogProbe?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _patchProbe?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _htmlRun?.Start(Task.WhenAll(restored, launched, workspaceRun), paths);
            _signInRun?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _prRun?.Start(windows, Task.WhenAll(restored, launched, workspaceRun), paths);
            _sshProbe?.Start(paths);
            _netEnvProbe?.Start(paths);
            _credentialProbe?.Start(paths);
            _trustHostProbe?.Start(paths);
            _pushProbe?.Start(paths);
            _cloneProbe?.Start(paths);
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
    /// <item><c>-HistqConflictRun &lt;path&gt;:&lt;step&gt;[;&lt;step&gt;…]</c> (the Mac's "conflict tick" timing, from a
    /// tick to the output view's update; the write steps below write the file and the index, so run them only in a fresh
    /// fixture copy): once the log is complete, the WIP row is
    /// selected as a click selects it, then the conflicted working tree file <c>&lt;path&gt;</c> (root-relative; split at
    /// the first colon) opens in the conflict editor as a click on its WIP row opens it
    /// (<see cref="RepoTabSession.SelectConflict"/>); once its cards show, the steps run in order (blank ones skipped;
    /// every step is checked before the first runs, an unknown one fails the run): <c>tick@&lt;n&gt;[:a|b]</c> and
    /// <c>untick@&lt;n&gt;[:a|b]</c> (side A when not given: conflict <c>n</c>'s (0-based) tick box on that side, as
    /// its click ticks it, <see cref="ConflictTickRequest"/> with line -1), <c>tick-all[:a|b]</c> (one side's header
    /// box, as on the Mac: every conflict line of side A when not given; the other side is a second step),
    /// <c>edit@&lt;region&gt;:&lt;text&gt;</c> (region <c>region</c>'s (0-based, into <see cref="ThreeWayMerge.Regions"/>,
    /// not a conflict index) edit box applied with <c>&lt;text&gt;</c> as its text, through the box's own Apply path,
    /// <see cref="ConflictOutputView.QaTimeEdit"/>; the text runs to the step's end, <c>\n</c> a line break, <c>\\</c> a
    /// backslash, no <c>;</c>; timed as <c>editMs</c>, never a tick) and <c>state</c> (no change). Each step's text
    /// check is read in its call, then 10 frames pass before the next. <c>Probes\conflict-run.json</c>: <c>spec</c>,
    /// <c>path</c>, <c>placeholderAtSelect</c> (the editor showed its placeholder when the select's call returned,
    /// before any CompositionTarget.Rendering), <c>placeholderFrame</c> (1 then; else the 1-based Rendering frame after
    /// the select in which the editor first showed its placeholder or its cards), <c>loadMs</c> (the select's call to
    /// the first Rendering frame with the cards shown), <c>regions</c> (the conflicts,
    /// <see cref="ThreeWayMerge.ConflictCount"/>), <c>loadMismatch</c> (Output's rows against the session's merge once
    /// loaded, <see cref="ConflictOutputView.QaMismatch"/>: each row's own line, terminator included, against
    /// <see cref="ThreeWayMerge.OutputLines"/>), <c>output</c> (<c>rows</c>: Output is drawn rows; check-conflict grades
    /// outputScroll of a run that writes it), <c>outputScroll</c> (Output's scroll link after the load's jump, read each
    /// frame until aligned, at most 120: <c>found</c> (Output shows rows), <c>settled</c> (always: a move applies in its
    /// call), <c>offsetAfterLoad</c>, <c>scrollableHeight</c>, <c>pitch</c>, <c>topLine</c>, <c>paneATopLine</c>,
    /// <c>expectedTopLine</c> (pane A's top line mapped into Output, clamped), <c>jumpTopLine</c> (the load's jump line
    /// in Output, clamped) and <c>aligned</c> (found, settled, and Output's top line within half a line of either)),
    /// <c>longRowMs</c> (<c>a</c>, <c>b</c>, <c>output</c>: one cold draw of each pane's and Output's longest row,
    /// <see cref="ConflictLinePane.QaTimeRowDraw"/>, <see cref="ConflictOutputView.QaTimeRowDraw"/>),
    /// <c>longRowLength</c> (<c>a</c>, <c>b</c>, <c>output</c>: that line's UTF-16 units, its line break left out) and
    /// <c>longRowCut</c> (drawn cut with the LongLine mark), then <c>steps</c>, each with <c>step</c>, <c>ok</c>,
    /// <c>error</c>, <c>mismatch</c> (as loadMismatch, read right after the step), a tick's <c>tickMs</c>
    /// (<see cref="ConflictOutputView.QaTimeTick"/>: from the tick's call (Output's open edit box applied, the model's
    /// tick) to Output's rows rebuilt and its canvas invalidated; the panes' redraw after it and the next frame's draw
    /// are not timed) or an edit's <c>editMs</c> and <c>region</c>, <c>patch</c> (regions, lines; none: nothing changed,
    /// which fails a tick step), <c>lines</c> (the Output lines whose rows were put in) and <c>settleMs</c> (the step's
    /// call to the second frame after it: the text check and the next layout and render included);
    /// <c>ticks</c>, <c>medianTickMs</c>, <c>maxTickMs</c> (edit steps never count) and <c>mismatch</c> (the load's and
    /// the steps' mismatches counted). <c>ok</c> is true when every step is. A conflict or region index past the last
    /// fails its step, as does an edit on a file that is not UTF-8, on a region too large for an edit box, or with the
    /// text the region already has; a read that fails, a file that is not a text conflict (unless every step works on
    /// a chooser: state and the write steps), or a timeout fails the run. Checked by <c>qa-data.sh check-conflict</c>.
    /// The write steps (task 4.5 of M7), each through the editor's own path: <c>save</c> (the header's Save, Output's
    /// open box applied first, the save prompt answered Save Output when conflicts are left), <c>chunks</c> (the save
    /// prompt's Create Conflict Chunks), <c>take:a|b</c> (a binary or too large conflict's Take A or B), <c>keep</c>
    /// (Keep File of a file deleted on one side), <c>delete</c> (its Delete File), <c>mergetool[:&lt;tool&gt;]</c>
    /// (Open in external merge tool; with a tool, <see cref="PrefKey.MergeTool"/> is set to it for the step and put back
    /// after) and <c>leave[:save|dont|cancel]</c> (the close button, the leave prompt answered as given, Cancel when not
    /// given). A write step's entry has <c>write</c> (true), <c>done</c> (the session's write went through),
    /// <c>dirty</c> (unsaved ticks or edits before it), <c>prompted</c> (the save prompt for save, the leave prompt for
    /// leave), <c>answer</c>, <c>tool</c>, <c>stagesBefore</c> and <c>stagesAfter</c> (<c>ls-files -u</c> of the path:
    /// <c>&lt;stage&gt;:&lt;blob&gt;</c>), <c>unmerged</c> (stages left after it), <c>indexBlob</c> (the path's stage-0
    /// blob after it; none when the index has no entry), <c>expectedBlob</c> (the blob of the bytes the step writes,
    /// <c>hash-object --no-filters</c>, or the stage it takes: 2 for take:a, 3 for take:b and mergetool, the side that
    /// has the file for keep), <c>indexMatches</c>, <c>worktreeMatches</c> (chunks: the file's bytes equal the
    /// labelled-marker output), <c>fileExists</c>, <c>editorStillOpen</c> and <c>shownFile</c> (leave), and <c>ok</c>:
    /// save, take, keep and mergetool resolved with indexMatches; chunks still unmerged on the same stages with
    /// worktreeMatches; delete resolved with no index entry and no file; leave prompted exactly when dirty, the editor
    /// closed unless Cancel kept it, and resolved with indexMatches for save, still unmerged otherwise. The run also has
    /// <c>chooser</c> (a chooser's kind: binary, modify-delete, too-large, too-large-deleted; none for a text conflict),
    /// <c>wipSelected</c> (the WIP panel's Conflicted card's selected row once the editor opened) and each step's
    /// <c>shows</c> (cards, chooser:&lt;kind&gt;, placeholder, notice or closed). Checked by <c>qa-data.sh
    /// check-conflict-writes</c>.</item>
    /// <item><c>-HistqLongLineRun &lt;path&gt;</c> (reads only): once the log is complete, HEAD's change to
    /// <c>&lt;path&gt;</c> opens as <c>-HistqOpenFile HEAD:&lt;path&gt;</c> opens it; once its lines show, one cold
    /// draw of its longest line's row is timed in the diff table, in the mode shown (a Split pair's two halves),
    /// wrapped or not as shown; then the file's blame opens as its menu item opens it
    /// (<see cref="RepoTabSession.SelectTool"/>, which closes the diff) and, once its rows are all made and drawn, one
    /// cold draw of its longest line's row (gutter and text) is timed. Each draw: a new renderer made before the clock
    /// starts (no cached layout), the row at the top-left into an offscreen target at the canvas's DPI, its own row
    /// height, the clock stopped once the drawing session is closed. <c>Probes\long-line.json</c>: <c>spec</c>,
    /// <c>path</c>, <c>diffRowMs</c>, <c>diffRowLength</c> (UTF-16 units), <c>diffRowCut</c> (drawn cut with the
    /// LongLine mark), <c>diffMode</c>, <c>diffWraps</c>, <c>blameRowMs</c>, <c>blameRowLength</c> and
    /// <c>blameRowCut</c>. Checked with a long-conflict run's <c>longRowMs.a</c> by <c>qa-data.sh
    /// check-longline</c>.</item>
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
    /// "conflicted: ..." as the banner's Continue is off), <c>resolve &lt;path&gt; &lt;ours|theirs&gt;</c> (the
    /// side's stage, 2 or 3, read through <see cref="ConflictSource"/> and resolved by
    /// <see cref="GitOperations.ResolveAsync"/> on the tab's operations, journaled while an operation is stopped, then
    /// the tab's state awaited, so a stop can be continued), <c>undo</c>, <c>redo</c> (as the History capsule,
    /// without a window: no dialog
    /// check; the tooltip is read first, and one that is off is waited for up to 10 s, then the step is false) and
    /// <c>state</c> (git read in the write lane: <c>head</c> (<c>rev-parse --verify HEAD</c>, none when unborn),
    /// <c>headRef</c> (<c>symbolic-ref HEAD</c>, none when detached),
    /// <c>indexTree</c> (<c>write-tree</c>; none with <c>indexError</c> when it refuses, an index with conflicts),
    /// <c>worktree</c> (each tracked and untracked-not-ignored file, <c>ls-files --cached --others
    /// --exclude-standard</c>, sorted, with <c>hash</c> from <c>hash-object --no-filters --stdin-paths</c>, the raw bytes; "missing"
    /// for a tracked file not on disk, "directory" for a gitlink), <c>refs</c> (<c>ref</c>, <c>object</c> and
    /// <c>upstream</c>, none without one, of <c>for-each-ref refs/heads refs/tags refs/stash</c>), <c>stashes</c> (<c>stash list --format=%H</c>, newest
    /// first), <c>operation</c> (Merge, Rebase, Cherry-pick, Revert, Patch Apply; none when none),
    /// <c>conflicted</c> (<see cref="RepoState.ReadAsync"/>), <c>unmerged</c> (<c>ls-files -u -z</c>: each
    /// stage's <c>mode</c>, <c>blob</c>, <c>stage</c> and <c>path</c>, in index order), <c>dirty</c> (<c>status
    /// --porcelain</c> lists a change), then, once the graph shows that HEAD and its WIP row exactly when dirty (up to
    /// 10 s), the graph's <c>selected</c> row (<c>wip</c>, a commit's full id, <c>stash &lt;id&gt;</c>,
    /// <c>worktree</c>, <c>multiple</c> or <c>none</c>), <c>wipRow</c> (the WIP row shows) and <c>selectionSettled</c>,
    /// which <c>qa-data.sh check-oprun</c> checks against the Mac's dropVanishedSelection).
    /// The fetch steps (the tab has no profile and no fetch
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
    /// <c>errors</c> and the run goes on. The pull steps (no session call exists for them yet, so each runs on the
    /// tab's own operations with the tab's profile, its account tokens and its undo journal,
    /// <see cref="RepoTabSession.QaOperationsAsync"/>, so an undo or redo after them steps that journal; Core takes the
    /// write lane; <c>&lt;mode&gt;</c> is <c>fastForward</c>, <c>fastForwardOnly</c> or <c>rebase</c>):
    /// <c>pull &lt;mode&gt; [autostash]</c> (<see cref="GitOperations.PullAsync"/>: the checked-out branch from its
    /// upstream; with <c>autostash</c> git's auto-stash), <c>pull-branch &lt;branch&gt; &lt;mode&gt;</c>
    /// (<see cref="GitOperations.PullBranchAsync"/>: a branch that is not checked out, from its upstream as the branch
    /// menu's Pull does: the upstream's short name, read when the step runs, cut at its first <c>/</c> into the remote
    /// and the remote's branch; false with <c>message</c> "no upstream" and no call without one), <c>fetch-refspec
    /// &lt;remote&gt; &lt;refspec&gt;</c> (<see cref="GitOperations.FetchRefspecAsync"/>, e.g.
    /// <c>pull/12/head:pr/12</c>) and <c>prune-if-deleted &lt;remote&gt; &lt;branch&gt;</c>
    /// (<see cref="GitOperations.PruneRemoteBranchIfDeletedAsync"/>); the names and the refspec checked by Core. A pull
    /// that stops on conflicts with the local changes kept by git (outcome AutostashPending) is "false"; a prune that
    /// keeps the ref is "ok". A pull step's typed failure (<see cref="GitError"/>, <see cref="GitOperationError"/>,
    /// <see cref="NetworkTokenWithheld"/>) makes it "false" with <c>errors</c> and the run goes on. The remote and
    /// upstream steps run the same way (core steps: no session call exists for them until the remote dialogs; local
    /// config writes, no journal entry, Core takes the write lane and checks the names and URLs, a refusal is "false"
    /// with <c>errors</c>): <c>remote-add &lt;name&gt; &lt;url&gt;</c> (<see cref="GitOperations.AddRemoteAsync"/>),
    /// <c>remote-rename &lt;name&gt; &lt;new&gt;</c> (<see cref="GitOperations.RenameRemoteAsync"/>), <c>remote-url
    /// &lt;name&gt; &lt;url&gt;</c> (<see cref="GitOperations.SetRemoteUrlAsync"/>), <c>remote-remove &lt;name&gt;</c>
    /// (<see cref="GitOperations.RemoveRemoteAsync"/>) and <c>set-upstream &lt;branch&gt; &lt;upstream&gt;</c>
    /// (<see cref="GitOperations.SetUpstreamAsync"/>, e.g. <c>set-upstream main origin/main</c>); a URL is the rest of
    /// the step after the name's first space (it may hold spaces or a drive colon, never <c>;</c>), e.g.
    /// <c>remote-add up C:\HistqQA\remote.git</c> or <c>remote-url up ssh://thi@localhost/C:/HistqQA/remote.git</c>.
    /// The remote menus' network writes run through the session's own calls (their confirms live in the menus, so
    /// none is asked; a refusal or git failure is "false" with <c>errors</c> from
    /// <see cref="RepoTabSession.QaOperationFailed"/> and the failure toast): <c>push-tag &lt;remote&gt; &lt;tag&gt;</c>
    /// (<see cref="RepoTabSession.PushTagAsync"/>), <c>delete-remote-tag &lt;remote&gt; &lt;tag&gt;</c>
    /// (<see cref="RepoTabSession.DeleteRemoteTagAsync"/>), <c>delete-remote-branch &lt;remote&gt; &lt;branch&gt;</c>
    /// (<see cref="RepoTabSession.DeleteRemoteBranchAsync"/>, the branch's name on the remote), <c>delete-both
    /// &lt;branch&gt;</c> (<see cref="RepoTabSession.DeleteBranchAndRemoteAsync"/>: the local branch, then its upstream
    /// on the remote, the remote and its branch from the upstream's short name read when the step runs, cut at its
    /// first <c>/</c> as pull-branch does; false with <c>message</c> "no upstream" and no call without one; the menu's
    /// same-commit and not-checked-out conditions are not checked: git's own <c>branch -d</c> refuses) and
    /// <c>push-mirror &lt;remote&gt;</c> (<see cref="RepoTabSession.PushMirrorAsync"/>); and one core step,
    /// <c>rename-remote-branch &lt;remote&gt; &lt;name&gt; &lt;new&gt;</c>
    /// (<see cref="GitOperations.RenameRemoteBranchAsync"/>: no session call exists; it pushes
    /// <c>refs/remotes/&lt;remote&gt;/&lt;name&gt;</c>, so that ref must be there).
    /// The worktree, checkout-file and patch steps are core steps too (no session call exists for them until the
    /// worktree and patch UI; on the tab's own operations with its undo journal, so an <c>undo</c> or <c>redo</c> after
    /// <c>am</c> steps its entry; Core takes the write lane, checks the paths, names and patches, and refuses a write
    /// below a folder link; a refusal or git failure, a <see cref="PatchFile.InputError"/> or an
    /// <see cref="UndoError"/> is "false" with <c>errors</c>): <c>worktree-add &lt;source&gt; &lt;path&gt;</c>
    /// (<see cref="GitOperations.AddWorktreeAsync"/>; the source is an existing local branch's short name, else any
    /// revision checked out detached, or <c>new:&lt;name&gt;@&lt;rev&gt;</c> for a new branch started there, cut at
    /// the first <c>@</c>; a revision is resolved to its commit id before the call, as
    /// <see cref="GitOperations.WorktreeSource.Commit"/> takes an object id, and one that names no commit fails the
    /// run; the path is absolute and its parent must exist), <c>worktree-remove [force] &lt;path&gt;</c>
    /// (<see cref="GitOperations.RemoveWorktreeAsync"/>; the path as the app lists it, native: <c>C:\a\wt one</c>, not
    /// <c>C:/a/wt one</c>), <c>worktree-prune</c> (<see cref="GitOperations.PruneWorktreesAsync"/>),
    /// <c>checkout-file &lt;rev&gt; &lt;path&gt;</c> (<see cref="GitOperations.CheckoutFilesAsync"/>, one path
    /// relative to the worktree's top folder; not journaled), <c>apply-patch &lt;file&gt;</c>
    /// (<see cref="GitOperations.ApplyPatchToWorkingTreeAsync"/>; Conflicts is "false") and <c>am &lt;file&gt;</c>
    /// (<see cref="GitOperations.ApplyMailboxAsync"/>, the count from <see cref="PatchFile.MailCount"/>; a file that is
    /// not a mailbox is "false" with <c>message</c> "not a mailbox" and no call). A path or file is the rest of the step
    /// after the arguments before it (it may hold spaces or a drive colon, never <c>;</c>), e.g. <c>worktree-add
    /// ff-target C:\HistqQA\state\wt one</c>; a patch file is a full path (else the run fails), read whole, one larger
    /// than <see cref="PatchFile.MaxBytes"/> refused unread, and one that cannot be read fails the run.
    /// The submodule steps are core steps too (no session call exists for them until the submodule panel; on the tab's
    /// own operations with its profile and account tokens, so an update's fetch inside a submodule gets a token only
    /// through the gate (<c>NetworkTarget.Submodule</c>) and ssh uses the tab's profile key; <c>-HistqSshKey</c> is not
    /// used by them; nothing journaled; Core takes the write lane, checks the URLs and paths and refuses a submodule
    /// folder below, at or holding a link; a refusal (<see cref="SubmoduleOperationError"/>,
    /// <see cref="GitOperationError"/>), a git failure or a <see cref="SubmoduleUpdateFailure"/> is "false" with
    /// <c>errors</c>): <c>submodule-list</c> (<see cref="SubmoduleReader.ListAsync"/>, a read with no call),
    /// <c>submodule-update [init] [&lt;path&gt;]</c> (<see cref="GitOperations.UpdateSubmodulesAsync"/>, recursive;
    /// every submodule without a path; <c>init</c> runs <c>submodule init</c> first), <c>submodule-sync
    /// [&lt;path&gt;]</c> (<see cref="GitOperations.SyncSubmodulesAsync"/>), <c>submodule-add &lt;path&gt;
    /// &lt;url&gt;</c> (<see cref="GitOperations.AddSubmoduleAsync"/>, recursive, the remote's default branch),
    /// <c>submodule-remove [force] &lt;path&gt;</c> (<see cref="GitOperations.RemoveSubmoduleAsync"/>),
    /// <c>submodule-url &lt;path&gt; &lt;url&gt;</c> (<see cref="GitOperations.SetSubmoduleUrlAsync"/>) and
    /// <c>submodule-branch &lt;path&gt; &lt;branch&gt;</c> (<see cref="GitOperations.SetSubmoduleBranchAsync"/>). A
    /// submodule path is relative to the top folder with <c>/</c>; the path of an update, sync or remove is the rest of
    /// the step (it may hold spaces), the URL of an add or url step the rest after the path (so that path holds no
    /// space), e.g. <c>submodule-add libs/sub ssh://thi@localhost/C:/HistqQA/sub.git</c>.
    /// The conflict tool steps (no session call exists for them until the rebase editor and the conflict editor, so
    /// they run on the tab's operations like the pull steps, with <c>refsBefore</c> and <c>refsAfter</c>; then the
    /// status is read again and the step waits until the tab shows git's operation state, as a resolve does; a refusal
    /// or a git failure is "false" with <c>message</c> and <c>errors</c>): <c>rebase-i &lt;commit&gt;
    /// [order=&lt;i,j,…&gt;] &lt;action,action,…&gt;</c> (<see cref="GitOperations.InteractiveRebaseAsync"/>,
    /// journaled as a rebase: Interactive Rebase from Here on the commit, whose rows are the commit and every commit
    /// after it on the first-parent line, oldest first; <c>order=</c>, the optional second word, lists the rows'
    /// 0-based positions (oldest first) in their new order; then one action per row in that order: <c>pick</c>,
    /// <c>reword=&lt;subject&gt;</c> (the new message, <c>_</c> for spaces, no comma), <c>squash</c>, <c>fixup</c>,
    /// <c>drop</c>, <c>edit</c>; a group with squash rows takes <see cref="RebaseTodo.DefaultSquashMessage"/>, as there
    /// is no message input; <c>outcome</c> Done or AutostashPending, the latter "false" as a pull's; a conflict without
    /// a pending auto-stash is "false" with <c>message</c>; the rebase folder, <see cref="StatePaths.RebaseFolder"/> of
    /// the state folder, is recreated empty only when no operation is in progress), e.g. <c>rebase-i HEAD~2
    /// pick,squash,reword=qa_reword</c>, <c>rebase-i HEAD~1 order=1,0 pick,pick</c>; <c>merge-tool &lt;path&gt;
    /// [&lt;tool&gt;]</c> (<see cref="GitOperations.RunMergeToolAsync"/>: git's mergetool on one conflicted path, the
    /// tool from git's config without a name; not journaled).
    /// The step's text in the JSON (<c>spec</c>, <c>step</c>, <c>after</c>, <c>error</c>) has its URL credentials
    /// removed. After each write step the run waits until the write and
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
    /// named, <c>name</c> or <c>[name]:port</c>, when offered); a pull step with <c>refsBefore</c> and
    /// <c>refsAfter</c> (first <c>HEAD</c> with HEAD's commit, no object when unborn, then <c>ref</c> and <c>object</c>
    /// of <c>for-each-ref refs/heads refs/remotes refs/tags refs/stash</c>; a refused pull or pull-branch has still
    /// fetched, so its remote-tracking refs can move while HEAD and <c>refs/heads</c> stay; a <c>state</c> step around
    /// it shows the files), <c>outcome</c> (a pull's Done or AutostashPending, a prune-if-deleted's "pruned" or
    /// "kept"; none otherwise), <c>errors</c> (as a fetch step's) and <c>message</c> ("no upstream"); no toast fields
    /// (failureKinds, hint, trust); a remote or upstream step with the same <c>refsBefore</c>, <c>refsAfter</c> and
    /// <c>errors</c>, a remote step also with <c>remotesBefore</c> and <c>remotesAfter</c> (<c>git remote -v</c>: each
    /// <c>name</c>, <c>url</c>, URL credentials removed and sanitized, and <c>direction</c>, fetch or push, in git's
    /// order) and a set-upstream step with <c>upstreamBefore</c> and <c>upstreamAfter</c> (the branch's upstream as a
    /// full ref, <c>refs/remotes/origin/main</c>; none without one); a remote menus step (push-tag, delete-remote-tag,
    /// delete-remote-branch, delete-both, push-mirror, rename-remote-branch) with the same <c>refsBefore</c>,
    /// <c>refsAfter</c> and <c>errors</c>, and <c>remoteRefs</c> (each <c>remote</c> with <c>before</c> and
    /// <c>after</c>: <c>ref</c> and <c>object</c> of <c>ls-remote --refs &lt;remote&gt;</c> in the tab's base
    /// environment, heads, tags and any other ref such as those a mirror push writes, no peeled lines; or
    /// <c>beforeError</c> / <c>afterError</c>, sanitized, URL credentials removed, when the listing fails; the step's
    /// remote, and for push-mirror <c>origin</c> too); a push-tag, delete-remote-tag or push-mirror step (each lists
    /// its remote's tags again after it went through) also with <c>tagsGenerationBefore</c> and
    /// <c>tagsGenerationAfter</c> (<see cref="RepoTabSession.RemoteTagsGenerationOf"/> of its remote before the call
    /// and once the wait ended), <c>tagsListed</c> (each <see cref="RepoTabSession.RemoteTagsListed"/> seen during the
    /// step, any remote: <c>remote</c>, <c>generation</c>, <c>landed</c>), <c>tagsRelisted</c> (true when a listing of
    /// its remote newer than <c>tagsGenerationBefore</c> landed within 20 s of the call's end; false on a timeout or a
    /// call that did not go through, which lists nothing) and <c>guardOk</c> (false when a listing landed carrying a
    /// generation lower than one already landed for the same remote during the run); a worktree, checkout-file or patch
    /// step with the same <c>refsBefore</c>, <c>refsAfter</c> and <c>errors</c> (a <see cref="PatchFile.InputError"/>'s or
    /// <see cref="UndoError"/>'s kind as <c>kind</c>), <c>statusBefore</c> and <c>statusAfter</c> (the tab's worktree's
    /// <c>status --porcelain=v1 --untracked-files=all</c> lines, sanitized), <c>journal</c> (the tab's journal after
    /// it: <c>undo</c> and <c>redo</c>, each entry's <c>kind</c> (Am, ...) and sanitized <c>title</c>, oldest first, the
    /// last being the one Undo or Redo steps; none with <c>journalError</c> when it cannot be read); a worktree step
    /// also with <c>worktreesBefore</c> and <c>worktreesAfter</c> (as the app lists them, <c>worktree list --porcelain
    /// -z</c>, the main one first: each native <c>path</c>, <c>head</c>, <c>branch</c> (full ref; none when detached),
    /// <c>detached</c>, <c>main</c> and <c>prunable</c> (git's reason; none otherwise)) and a worktree-add step with
    /// <c>source</c> (<c>branch:&lt;x&gt;</c>, <c>commit:&lt;id&gt;</c> or <c>new:&lt;name&gt;@&lt;id&gt;</c>); an
    /// apply-patch step with <c>outcome</c> (Applied, Merged or Conflicts); an am step with <c>mails</c>; a
    /// checkout-file step with <c>fileBlob</c> (the file's blob at the revision), <c>fileHash</c> (<c>hash-object</c> of
    /// the file on disk) and <c>fileMatches</c>; a submodule-list step with <c>submodules</c> (each <c>path</c>,
    /// <c>name</c>, <c>url</c> (URL credentials removed), <c>branch</c> (the configured one), <c>state</c>
    /// (NotInitialized, NotCheckedOut or CheckedOut), <c>recorded</c> (the commit the index records), <c>head</c> and
    /// <c>headBranch</c> (when checked out; no branch when detached), <c>changes</c> and <c>moved</c>; all
    /// sanitized); a submodule write step with the same <c>refsBefore</c>, <c>refsAfter</c>, <c>errors</c> (a
    /// <see cref="SubmoduleOperationError"/>'s kind as <c>kind</c>), <c>statusBefore</c>, <c>statusAfter</c> and
    /// <c>journal</c>, and <c>submodulesBefore</c> and <c>submodulesAfter</c> (as <c>submodules</c>),
    /// <c>gitmodulesBefore</c> and <c>gitmodulesAfter</c> (<c>.gitmodules</c>'s <c>key=value</c> entries, URL
    /// credentials removed; none when the file is not there), <c>submoduleConfigBefore</c> and
    /// <c>submoduleConfigAfter</c> (the repo's own <c>submodule.*</c> entries, the same way), <c>skipped</c> (an
    /// update's submodules left for their update mode: <c>path</c>, <c>mode</c>) and <c>submoduleFailures</c> (an
    /// update's or add's failed submodules: <c>path</c>, git's sanitized <c>message</c>); a submodule-remove step also
    /// with <c>folderBefore</c> and <c>folderAfter</c> (the submodule's folder exists) and <c>modulesBefore</c> and
    /// <c>modulesAfter</c> (its <c>.git/modules/&lt;name&gt;</c> exists; none when the path was no listed submodule).
    /// <c>ok</c> is true when
    /// every step's result is "ok". <c>qa-data.sh check-oprun</c> checks each op's undo and redo from it,
    /// <c>check-hints</c> the fetch steps' failure kinds, hints and trust offers. Every write and
    /// wait is bounded (2 minutes); a timeout fails the run with the steps done so far.</item>
    /// <item><c>-HistqRebaseRun &lt;base&gt;:[order=&lt;i,j,…&gt;;]&lt;action&gt;,&lt;action&gt;,…</c> (a write, QA only: run
    /// it alone in a fresh copy of a write fixture such as fx-ops; no space in it, so PowerShell 5 passes it as one
    /// argument): once the log is complete and the tab's profile is bound, the commit <c>&lt;base&gt;</c> names (a
    /// revision: <c>HEAD~3</c>, a branch, a full or short hash) is selected in the graph as a click selects it, and its
    /// "Interactive Rebase from Here…" item is clicked through the item's own call (<see cref="GraphMenus.OpenRebaseFromHere"/>,
    /// after the menu's <see cref="RepoTabSession.RebaseUnavailableReason"/>, which fails the run when it is off); once the
    /// sheet's rows show, they are arranged as a user does in the sheet (<see cref="InteractiveRebaseView"/>'s own row
    /// paths): <c>order=</c> (optional, then <c>;</c>) lists the rows' 0-based positions (oldest first) in their new order
    /// (each moved as Alt+Up / Alt+Down moves it), then one action per row in that order, comma-separated, as the op-run
    /// rebase-i step's words: <c>pick</c>, <c>reword=&lt;message&gt;</c> (typed into the row's editor; <c>_</c> for
    /// spaces, no comma or semicolon), <c>squash</c>, <c>fixup</c>, <c>drop</c>, <c>edit</c> (a squash row keeps git's
    /// combined message, as the sheet has no editor for it); then Start as its button starts it, the sheet closing.
    /// The message travels to git only in the rebase folder's files (Core's <c>exec … commit --amend --only -F</c>),
    /// never in an argument. After the write: Undo, then Redo, each as the command bar's (<see cref="RepoTabSession.UndoAsync"/>,
    /// <see cref="RepoTabSession.RedoAsync"/>), each awaited until the tab is idle. E.g. on a fresh fx-ops copy (main's
    /// first parents: "Change conflict.txt on main", "Change pick.txt on main", "Change revert.txt to v2" and "… v3" on
    /// the root commit; app.txt changed in the working tree, so git's auto-stash runs):
    /// <c>HEAD~3:order=1,0,2,3;reword=QA_reworded,pick,pick,squash</c> (reorder, reword, squash) gives the subjects "QA
    /// reworded", "Change conflict.txt on main", "Change revert.txt to v2". <c>Probes\rebase-run.json</c>: <c>spec</c>,
    /// <c>base</c> (the commit's full id), <c>upstream</c> (its parent; none for a root), <c>skeletonAtOpen</c> (the sheet
    /// showed its skeleton rows when the click's call returned), <c>skeletonFrame</c> (the 1-based
    /// CompositionTarget.Rendering frame after the click whose sheet has its skeleton in the visual tree) and
    /// <c>sheetSkeletonMs</c> (the click's call to that frame), <c>listMs</c> (the click to the rows shown),
    /// <c>rows</c> (the sheet's rows as read: <c>commit</c>, <c>subject</c>, sanitized), <c>arranged</c> (the rows as
    /// started: <c>commit</c>, <c>action</c>, <c>subject</c>), <c>expectedSubjects</c> (oldest first: each kept row's
    /// subject, a reword's new first line; squash, fixup and drop rows none), <c>problem</c> (why Start was off; the run
    /// fails then), <c>done</c> and <c>outcome</c> (the write: Done or AutostashPending), <c>startToRefreshMs</c> (Start's
    /// call to the first Rendering frame after the refresh read after the write was handed out: the graph's rows and
    /// the banner change in that drain), <c>bannerShown</c> and <c>bannerTitle</c> (then), <c>operation</c> (git's
    /// operation in progress once idle; none when the rebase completed), <c>subjects</c> (<c>git log --reverse
    /// --format=%s &lt;upstream&gt;..HEAD</c>, sanitized), <c>journalTitle</c> (what Undo then names, sanitized),
    /// <c>undoDone</c>, <c>undoRestored</c> (the state after Undo equals the state before the rebase: HEAD, its branch,
    /// the index tree, the worktree files' hashes, the branch and tag refs and the stashes, as the op-run's
    /// <c>state</c>), <c>redoDone</c>, <c>redoRestored</c> (the state after Redo equals the state after the rebase),
    /// <c>rebaseFolderLeft</c> (the tab's rebase folder still exists 5 s after the redo), <c>toasts</c> (the failure and
    /// warning toasts raised meanwhile) and <c>ok</c> (done, outcome Done, no operation, the subjects as expected, the
    /// journal title "Interactive rebase", undo and redo restored, the folder gone, the skeleton at the click). Checked
    /// by <c>qa-data.sh check-rebase</c>. Every wait is bounded (2 minutes); a timeout fails the run.</item>
    /// <item><c>-HistqOpenActivityLog YES</c> (MainView.swift 281-288 at d4011a0): after the other probes (an op run's
    /// steps, so its outcomes are logged), the footer's Activity log opens on the selected tab as its button opens it
    /// (<see cref="MainWindow.OpenActivityLog"/>) and, once every row is built, <c>Probes\activity-log.json</c> gets
    /// <c>modalShown</c> (the dialog opened), <c>rowsAtOpen</c> (the rows built in the click's call),
    /// <c>sessionEntries</c> (the session's log length), <c>entries</c> (the rows' outcomes, newest first:
    /// <c>title</c>, <c>outcome</c> success, warning or failure, <c>detail</c> and a failure's <c>message</c>, as the
    /// session stored them, only sanitized, so the grader sees what its redaction kept) and <c>ok</c> (shown, every
    /// outcome listed). Alone it opens the log and leaves it up (no file unless another probe runs); with a probe it
    /// closes it before the quit. E.g. <c>-HistqOpRun "branch-create qa-activity;checkout
    /// https://qa:qa-secret@example.invalid/x" -HistqOpenActivityLog YES</c> on a fresh fx-ops copy, checked by
    /// <c>qa-data.sh check-activity</c>.</item>
    /// </list>
    /// The probes run in that order (load, rows, scroll, open file, diff scroll, watch, stage file, stage line, tool
    /// walk, editor run, conflict run, long-line run, op run, rebase run, activity log) once the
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
        private const string ConflictRunFlag = "-HistqConflictRun";
        private const string LongLineRunFlag = "-HistqLongLineRun";
        private const string RebaseRunFlag = "-HistqRebaseRun";
        private const string ActivityLogFlag = "-HistqOpenActivityLog";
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

        /// <summary><c>-HistqConflictRun</c>'s <c>&lt;path&gt;:&lt;steps&gt;</c>; null without it.</summary>
        private string? _conflictRun;

        /// <summary><c>-HistqLongLineRun</c>'s root-relative path; null without it.</summary>
        private string? _longLineRun;

        /// <summary><c>-HistqRebaseRun</c>'s <c>&lt;base&gt;:&lt;actions&gt;</c>; null without it.</summary>
        private string? _rebaseRun;

        /// <summary><c>-HistqOpenActivityLog YES</c>: the Activity log opens after the other probes.</summary>
        private bool _openActivityLog;

        /// <summary><c>-HistqSshKey</c>'s key path (the op-run fetch steps' QA profile); null without it.</summary>
        private string? _sshKey;

        /// <summary>An unknown <c>-HistqScrollPacing</c>: the scroll probe fails with it (exit 1).</summary>
        private string? _pacingError;

        private readonly Lock _gate = new();

        /// <summary>The probe files not written yet, by name (a failure writes its error to each).</summary>
        private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
        private readonly TaskCompletionSource<LoadResult> _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _folder = string.Empty;

        /// <summary>The app's state folders (an op-run rebase-i step's rebase folder); set by
        /// <see cref="Start"/>.</summary>
        private StatePaths? _paths;
        private int _finished;

        private QaRepoProbes(
            string? find, bool showHidden, double? scrollSeconds, bool drawPacing, int? rows, bool load, bool watch)
        {
            (_find, _showHidden, _scrollSeconds, _drawPacing, _rows, _load, _watch) =
                (find, showHidden, scrollSeconds, drawPacing, rows, load, watch);
        }

        private bool Exits => _load || _rows is not null || _scrollSeconds is not null || _diffScrollSeconds is not null || _watch
            || _stageFile is not null || _stageLine is not null || _toolWalk is not null || _editorRun is not null
            || _opRun is not null || _conflictRun is not null || _longLineRun is not null || _rebaseRun is not null;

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
                _conflictRun = QaFlags.NonEmpty(flags.String(ConflictRunFlag)),
                _longLineRun = QaFlags.NonEmpty(flags.String(LongLineRunFlag)),
                _rebaseRun = QaFlags.NonEmpty(flags.String(RebaseRunFlag)),
                _openActivityLog = Yes(flags.String(ActivityLogFlag)),
                _sshKey = QaFlags.NonEmpty(flags.String(SshKeyFlag)),
            };
            return find is null && !probes._showHidden && !probes.Exits && probes._openFile is null
                && probes._authorFilter is null && probes._focusLine is null && !probes._openActivityLog
                ? null
                : probes;
        }

        /// <summary>Runs the flags once <paramref name="ready"/> (never faulting) ends; the load probe watches the graph
        /// from now. Call it on the UI thread right after the windows open.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _folder = Path.Combine(paths.Root, "Probes");
            _paths = paths;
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
            if (_conflictRun is not null)
                _pending.Add("conflict-run.json");
            if (_longLineRun is not null)
                _pending.Add("long-line.json");
            if (_opRun is not null)
                _pending.Add("op-run.json");
            if (_rebaseRun is not null)
                _pending.Add("rebase-run.json");
            if (_openActivityLog && Exits)
                _pending.Add("activity-log.json");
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
                // -HistqOpenFile alone (no probe) still opens its file, then the app stays up; so does the Activity log.
                if (!Exits && _openFile is null && !_openActivityLog)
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
                if (_conflictRun is { } conflictRun)
                    await ConflictRunAsync(windows, layout, conflictRun);
                if (_longLineRun is { } longLineRun)
                    await LongLineRunAsync(layout, longLineRun);
                if (_opRun is { } opRun)
                    await OpRunAsync(layout, opRun);
                if (_rebaseRun is { } rebaseRun)
                    await RebaseRunAsync(layout, rebaseRun);
                if (_openActivityLog)
                {
                    ActivityLogResult activity = await ActivityLogRunAsync(windows, layout);
                    if (Exits)
                        Write("activity-log.json", activity);
                }
            }
            catch (Exception error)
            {
                // An op-run step's text (in its parse or timeout message) may hold a URL with credentials.
                failure = DisplayText.RedactUrlCredentials(error.ToString());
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
            void OnWriteFailed(WriteProblem problem) => result.WriteError ??= ToastText(problem);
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

        /// <summary><c>-HistqConflictRun</c>: the file's conflict editor opened as its WIP row's click opens it, then
        /// its steps, written to conflict-run.json with the steps done so far and the error when one fails (then thrown
        /// on).</summary>
        private async Task ConflictRunAsync(WindowManager windows, RepoLayoutView layout, string spec)
        {
            var result = new ConflictRunResult { Spec = spec };
            try
            {
                int colon = spec.IndexOf(':', StringComparison.Ordinal);
                if (colon <= 0)
                    throw new ArgumentException($"{ConflictRunFlag} must be <path>:<steps>, not '{spec}'");
                string path = spec[..colon];
                result.Path = path;
                List<ConflictStepSpec> steps = ParseConflictRun(spec[(colon + 1)..]);
                RepoTabSession session = layout.QaSession;
                if (!layout.QaGraph.Select(new GraphItem(GraphItemKind.Wip, "wip")))
                    throw new InvalidOperationException($"{ConflictRunFlag}: the graph has no WIP row (no conflict in progress)");
                await QaTabProbes.FramesAsync(QuietFrames);

                // A chooser (binary, too large, modify/delete) opens only for a run of state and write steps.
                bool needsText = steps.Any(step => step.Kind is ConflictStepKind.Tick or ConflictStepKind.Untick
                    or ConflictStepKind.TickAll or ConflictStepKind.Edit);
                ConflictEditorView editor = await OpenConflictAsync(layout, path, result, allowChooser: !needsText);
                await QaTabProbes.FramesAsync(QuietFrames);
                ConflictDocument document = editor.Document!;
                result.Chooser = ChooserKind(document.Source.Content);
                result.WipSelected = layout.QaWip?.QaConflictedSelectedPath;
                if (document.Merge is not null)
                {
                    ThreeWayMerge loaded = CurrentMerge(layout, editor, "the load");
                    result.Regions = loaded.ConflictCount;
                    result.LoadMismatch = editor.Output.QaMismatch(loaded);
                    result.OutputScroll = await OutputScrollAsync(editor, loaded);

                    // One cold draw of each pane's longest row and Output's (the long-conflict gate reads side A's).
                    result.LongRowMs = new ConflictPaneTimes
                    {
                        A = DrawMs(editor.PaneA.QaTimeRowDraw()),
                        B = DrawMs(editor.PaneB.QaTimeRowDraw()),
                        Output = DrawMs(editor.Output.QaTimeRowDraw()),
                    };
                    (int Length, bool Cut)? outputRow = editor.Output.QaLongestRow();
                    result.LongRowLength = new ConflictPaneLengths
                    {
                        A = LongestLength(document.ARows, loaded.ALines),
                        B = LongestLength(document.BRows, loaded.BLines),
                        Output = outputRow?.Length,
                    };
                    result.LongRowCut = new ConflictPaneCuts
                    {
                        A = LongestCut(document.ARows),
                        B = LongestCut(document.BRows),
                        Output = outputRow?.Cut,
                    };
                }
                else
                {
                    // No Output rows: check-conflict-writes grades this run, never the tick gate's scroll check.
                    result.Output = null;
                }

                // The draws' garbage settles before the first timed step.
                await QaTabProbes.FramesAsync(QuietFrames);
                foreach (ConflictStepSpec step in steps)
                {
                    var entry = new ConflictStep { Step = step.Text };
                    result.Steps.Add(entry);
                    if (IsConflictWrite(step.Kind))
                    {
                        await ConflictWriteStepAsync(windows, layout, editor, step, entry);
                        entry.Shows = ConflictShows(layout, editor);
                        await QaTabProbes.FramesAsync(QuietFrames);
                        continue;
                    }

                    if (step.Kind == ConflictStepKind.State
                        && (!ReferenceEquals(layout.QaConflictEditor, editor) || editor.Document is not { Merge: not null }))
                    {
                        // A chooser, or the editor closed by an earlier write: what shows is the state.
                        entry.Shows = ConflictShows(layout, editor);
                        entry.Ok = true;
                        await QaTabProbes.FramesAsync(QuietFrames);
                        continue;
                    }

                    ThreeWayMerge merge = CurrentMerge(layout, editor, step.Text);
                    using var settle = new SettleClock();
                    switch (step.Kind)
                    {
                        case ConflictStepKind.State:
                            entry.Shows = ConflictShows(layout, editor);
                            entry.Ok = true;
                            break;
                        case ConflictStepKind.Edit:
                            Edit(layout, editor, merge, step, entry);
                            break;
                        default:
                            Tick(editor, session, merge, step, entry);
                            break;
                    }

                    // Read at once (a tick or an edit rebuilds the rows in its call), then frames before the next clock.
                    entry.Mismatch = editor.Output.QaMismatch(CurrentMerge(layout, editor, step.Text));
                    await QaTabProbes.FramesAsync(QuietFrames);
                    if (entry.TickMs is not null || entry.EditMs is not null)
                        entry.SettleMs = settle.Ms;
                }

                List<double> ticks = [.. result.Steps.Where(s => s.TickMs is not null).Select(s => s.TickMs!.Value).Order()];
                result.Ticks = ticks.Count;
                if (ticks.Count > 0)
                {
                    int middle = ticks.Count / 2;
                    result.MedianTickMs = ticks.Count % 2 == 1
                        ? ticks[middle]
                        : Math.Round((ticks[middle - 1] + ticks[middle]) / 2, 2);
                    result.MaxTickMs = ticks[^1];
                }

                result.Mismatch = result.LoadMismatch.GetValueOrDefault() + result.Steps.Sum(s => s.Mismatch ?? 0);
                result.Ok = result.Steps.All(s => s.Ok);
            }
            catch (Exception error)
            {
                result.Error = error.Message;
                Write("conflict-run.json", result);
                throw;
            }

            Write("conflict-run.json", result);

            static double? DrawMs(double ms) => ms < 0 ? null : Math.Round(ms, 2);

            static int? LongestLength(ConflictPaneRows? rows, IReadOnlyList<string> lines) =>
                rows is { LongestRow: >= 0 and var row } && row < lines.Count ? lines[row].TrimEnd('\n').TrimEnd('\r').Length : null;

            static bool? LongestCut(ConflictPaneRows? rows) =>
                rows is { LongestRow: >= 0 and var row } ? rows.Paints[row].IsCut : null;
        }

        /// <summary>
        /// The conflict editor of <paramref name="path"/> opened as its WIP row's click opens it
        /// (<see cref="RepoTabSession.SelectConflict"/>), timed from the select's call: the placeholder when the call
        /// returned, else the first CompositionTarget.Rendering frame (distinct <see cref="RenderingEventArgs.RenderingTime"/>s,
        /// the first after the call being 1) that shows the placeholder or the cards; the load to the first frame that
        /// shows the cards (or, with <paramref name="allowChooser"/>, a chooser card). Throws when the editor does not
        /// open, the read fails, the file is not a text conflict (without <paramref name="allowChooser"/>), or nothing
        /// shows within the load limit.
        /// </summary>
        private static async Task<ConflictEditorView> OpenConflictAsync(
            RepoLayoutView layout, string path, ConflictRunResult result, bool allowChooser)
        {
            RepoTabSession session = layout.QaSession;
            var clock = new Stopwatch();
            TimeSpan? previous = null;
            int frames = 0;
            ConflictEditorView? editor = null;

            void OnRendering(object? sender, object e)
            {
                if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                    return;
                previous = args.RenderingTime;
                frames++;
                if (editor is null)
                    return;
                bool content = editor.QaShowsContent;
                if (result.PlaceholderFrame is null && (editor.IsLoading || content))
                    result.PlaceholderFrame = frames;
                if (result.LoadMs is null && content)
                    result.LoadMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            }

            // Hooked before the select: no frame runs during its call, so frame 1 is the first one after it.
            CompositionTarget.Rendering += OnRendering;
            try
            {
                clock.Start();
                session.SelectConflict(path);
                // Made and shown in the select's own call (the layout's FileSelected handler).
                editor = layout.QaConflictEditor
                    ?? throw new InvalidOperationException($"{ConflictRunFlag}: the conflict editor of '{path}' did not open");
                result.PlaceholderAtSelect = editor.IsLoading && session.Conflict is ConflictState.Loading;
                if (result.PlaceholderAtSelect)
                    result.PlaceholderFrame = 1;
                while (result.LoadMs is null)
                {
                    switch (session.Conflict)
                    {
                        case ConflictState.Failed failed:
                            throw new InvalidOperationException(
                                $"{ConflictRunFlag}: the stages of '{path}' were not read: {DisplayText.Sanitize(failed.Message, 500)}");
                        case ConflictState.Loaded { Document.Merge: null } when !allowChooser:
                            throw new InvalidOperationException($"{ConflictRunFlag}: '{path}' is not a text conflict");
                        case null:
                            throw new InvalidOperationException($"{ConflictRunFlag}: the conflict of '{path}' was dropped");
                    }

                    if (!ReferenceEquals(layout.QaConflictEditor, editor))
                        throw new InvalidOperationException($"{ConflictRunFlag}: the conflict editor of '{path}' closed");
                    if (clock.Elapsed > LoadLimit)
                        throw new TimeoutException(
                            $"{ConflictRunFlag}: the conflict of '{path}' did not show within {LoadLimit.TotalMinutes} minutes");
                    await Task.Delay(5);
                }
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
            }

            return editor;
        }

        /// <summary>The session's merge, still the one the editor shows; throws when the editor or its load is gone
        /// before <paramref name="what"/>.</summary>
        private static ThreeWayMerge CurrentMerge(RepoLayoutView layout, ConflictEditorView editor, string what) =>
            ReferenceEquals(layout.QaConflictEditor, editor) && editor.Document is { Merge: { } merge } document
            && layout.QaSession.Conflict is ConflictState.Loaded { Document: var loaded } && ReferenceEquals(loaded, document)
                ? merge
                : throw new InvalidOperationException($"{ConflictRunFlag}: the conflict editor's load was dropped before '{what}'");

        /// <summary>One tick step through the editor's own tick path (<see cref="ConflictEditorView.QaTick"/>), timed by
        /// Output; a conflict index past the last, a refused tick or one that changed nothing fails the step.</summary>
        private static void Tick(
            ConflictEditorView editor, RepoTabSession session, ThreeWayMerge merge, ConflictStepSpec step, ConflictStep entry)
        {
            if (step.Kind != ConflictStepKind.TickAll && step.Conflict >= merge.ConflictCount)
            {
                entry.Error = $"no conflict {step.Conflict}: the file has {merge.ConflictCount}";
                return;
            }

            Func<bool> tick = step.Kind == ConflictStepKind.TickAll
                ? () => session.SetConflictTickedAll(true, step.Side)
                : () => session.SetConflictTicked(
                    new ConflictTickRequest(step.Side, step.Kind == ConflictStepKind.Tick, step.Conflict, -1));
            if (editor.QaTick(tick) is not { } timed)
            {
                entry.Error = "the editor no longer shows the session's load";
                return;
            }

            entry.TickMs = Math.Round(timed.Ms, 2);
            entry.Patch = timed.Path;
            entry.Lines = timed.Lines;
            if (!timed.Changed)
                entry.Error = "the session refused the tick";
            else if (timed.Path == "none")
                entry.Error = "the tick changed nothing in Output";
            else
                entry.Ok = true;
        }

        /// <summary>One region edit step through Output's box Apply path (<see cref="ConflictEditorView.QaEdit"/>),
        /// timed as <c>editMs</c> (never a tick); ok when it applied and region <c>n</c> is then an edited region of the
        /// session's merge. A region index past the last, a file that is not UTF-8, a region too large for a box or a
        /// text it already has fails the step.</summary>
        private static void Edit(
            RepoLayoutView layout, ConflictEditorView editor, ThreeWayMerge merge, ConflictStepSpec step, ConflictStep entry)
        {
            entry.Region = step.Conflict;
            if (step.Conflict >= merge.Regions.Count)
            {
                entry.Error = $"no region {step.Conflict}: the file has {merge.Regions.Count}";
                return;
            }

            if (editor.QaEdit(step.Conflict, step.EditText ?? "") is not { } timed)
            {
                entry.Error = "the editor no longer shows the session's load";
                return;
            }

            if (timed.Error is not null)
            {
                entry.Error = timed.Error;
                return;
            }

            entry.EditMs = Math.Round(timed.Ms, 2);
            entry.Patch = timed.Path;
            entry.Lines = timed.Lines;
            ThreeWayMerge after = CurrentMerge(layout, editor, step.Text);
            if (ReferenceEquals(after, merge) || !after.Regions[step.Conflict].IsManual)
                entry.Error = $"the session's merge did not take the edit of region {step.Conflict}";
            else
                entry.Ok = true;
        }

        /// <summary>The conflict run's steps that write the file or the index (and leave, which may).</summary>
        private static bool IsConflictWrite(ConflictStepKind kind) =>
            kind is ConflictStepKind.Save or ConflictStepKind.Chunks or ConflictStepKind.Take or ConflictStepKind.Keep
                or ConflictStepKind.Delete or ConflictStepKind.MergeTool or ConflictStepKind.Leave;

        /// <summary>A chooser's kind for conflict-run.json (<c>chooser</c>); null for a text conflict.</summary>
        private static string? ChooserKind(ConflictContent content) => content switch
        {
            ConflictContent.Binary => "binary",
            ConflictContent.ModifyDelete => "modify-delete",
            ConflictContent.TooLarge { Stages: var stages } when stages.Contains(2) && stages.Contains(3) => "too-large",
            ConflictContent.TooLarge => "too-large-deleted",
            _ => null,
        };

        /// <summary>What the editor shows now (a step's <c>shows</c>): closed once another file, the graph or a tool
        /// took its place.</summary>
        private static string ConflictShows(RepoLayoutView layout, ConflictEditorView editor)
        {
            if (!ReferenceEquals(layout.QaConflictEditor, editor))
                return "closed";
            string shows = editor.QaShows;
            return shows == "chooser" && editor.Document is { } document
                ? "chooser:" + ChooserKind(document.Source.Content)
                : shows;
        }

        /// <summary>
        /// One write step of the conflict run (see the flag's doc): the path's unmerged stages read, the write started
        /// through the editor's own path (a prompt answered by its queued answer) and awaited (at most
        /// <see cref="StepLimit"/>), then the index and the file read back and graded into <c>ok</c>. A step the open
        /// conflict does not offer (take on a text conflict, keep on a binary one) fails with its reason. Git runs off
        /// the UI thread with the session's runner and base environment.
        /// </summary>
        private static async Task ConflictWriteStepAsync(
            WindowManager windows, RepoLayoutView layout, ConflictEditorView editor, ConflictStepSpec step, ConflictStep entry)
        {
            RepoTabSession session = layout.QaSession;
            entry.Write = true;
            if (session.QaGit is not ({ } runner, { } environment))
                throw new InvalidOperationException("the session has no git runner");
            if (!ReferenceEquals(layout.QaConflictEditor, editor)
                || session.Conflict is not ConflictState.Loaded { Document: var document }
                || !ReferenceEquals(editor.Document, document))
            {
                entry.Error = $"the conflict editor no longer shows a load before '{step.Text}'";
                return;
            }

            string root = session.WorktreeRoot;
            string path = document.Target.File.Path;
            Dictionary<int, string> before = await Task.Run(() => UnmergedStagesAsync(runner, environment, root, path));
            entry.StagesBefore = StageList(before);
            entry.Dirty = session.IsConflictDirty;
            ConflictContent content = document.Source.Content;
            byte[]? expected = null;
            int expectedStage = 0;
            byte[]? expectedFile = null;
            int saveAsked = ConflictDialogs.QaSaveAsked;
            int leaveAsked = ConflictDialogs.QaLeaveAsked;
            string? previousTool = null;
            Task<bool>? write = null;
            switch (step.Kind)
            {
                case ConflictStepKind.Save when document.Merge is not null:
                    // The header's Save: Output's open box applied, then the bytes it writes.
                    editor.QaFlushEdits();
                    expected = document.Merge!.OutputData;
                    ConflictDialogs.QaNextSave = ConflictSaveAnswer.SaveOutput;
                    write = session.SaveConflictAsync();
                    break;
                case ConflictStepKind.Chunks when document.Merge is not null:
                    editor.QaFlushEdits();
                    expectedFile = document.Merge!.OutputDataWithConflictMarkers(
                        new ConflictLabels("HEAD", document.Source.Labels.B));
                    write = session.SaveConflictChunksAsync();
                    break;
                case ConflictStepKind.Take:
                    expectedStage = step.Side == ThreeWayMerge.Side.A ? 2 : 3;
                    write = content switch
                    {
                        ConflictContent.Binary binary =>
                            session.KeepConflictAsync(expectedStage == 2 ? binary.A : binary.B, "Saving…"),
                        ConflictContent.TooLarge { Stages: var stages } when stages.Contains(2) && stages.Contains(3) =>
                            session.KeepConflictStageAsync(expectedStage, "Saving…"),
                        _ => null,
                    };
                    break;
                case ConflictStepKind.Keep:
                    switch (content)
                    {
                        case ConflictContent.ModifyDelete { A: var a, B: var b } when (a ?? b) is { } kept:
                            expectedStage = a is not null ? 2 : 3;
                            write = session.KeepConflictAsync(kept, "Keeping…");
                            break;
                        case ConflictContent.TooLarge { Stages: var stages } when stages.Contains(2) != stages.Contains(3):
                            expectedStage = stages.Contains(2) ? 2 : 3;
                            write = session.KeepConflictStageAsync(expectedStage, "Keeping…");
                            break;
                    }

                    break;
                case ConflictStepKind.Delete
                    when content is ConflictContent.ModifyDelete
                        || (content is ConflictContent.TooLarge { Stages: var left } && left.Contains(2) != left.Contains(3)):
                    write = session.DeleteConflictFileAsync();
                    break;
                case ConflictStepKind.MergeTool:
                    // The qa tool of fx-conflicts stages side B (theirs).
                    expectedStage = 3;
                    if (step.Arg is { } tool)
                    {
                        previousTool = await Task.Run(() => windows.Preferences.Get<string>(PrefKey.MergeTool)) ?? "";
                        await windows.SetPreference(PrefKey.MergeTool, tool);
                        entry.Tool = tool;
                    }

                    write = session.OpenMergeToolAsync();
                    break;
                case ConflictStepKind.Leave:
                {
                    LeaveAnswer answer = step.Arg switch
                    {
                        "save" => LeaveAnswer.Save,
                        "dont" => LeaveAnswer.DontSave,
                        _ => LeaveAnswer.Cancel,
                    };
                    entry.Answer = step.Arg;
                    editor.QaFlushEdits();
                    entry.Dirty = session.IsConflictDirty;
                    if (answer == LeaveAnswer.Save && document.Merge is { } merge)
                    {
                        expected = merge.OutputData;
                        ConflictDialogs.QaNextSave = ConflictSaveAnswer.SaveOutput;
                    }

                    ConflictDialogs.QaNextLeave = answer;
                    // The close button's click: the layout's close, which asks first when there are unsaved choices.
                    editor.QaClose();
                    write = WaitLeaveAsync(session);
                    break;
                }
            }

            if (write is null)
            {
                entry.Error = $"'{step.Text}' is not a choice of this conflict ({ChooserKind(content) ?? "text"})";
                return;
            }

            try
            {
                if (await Task.WhenAny(write, Task.Delay(StepLimit)) != write)
                    throw new TimeoutException($"{ConflictRunFlag}: '{step.Text}' did not end within {StepLimit.TotalMinutes} minutes");
                entry.Done = await write;
            }
            finally
            {
                ConflictDialogs.QaNextSave = null;
                ConflictDialogs.QaNextLeave = null;
                if (previousTool is not null)
                    await windows.SetPreference(PrefKey.MergeTool, previousTool);
            }

            entry.Prompted = step.Kind == ConflictStepKind.Leave
                ? ConflictDialogs.QaLeaveAsked > leaveAsked
                : step.Kind == ConflictStepKind.Save ? ConflictDialogs.QaSaveAsked > saveAsked : null;
            if (step.Kind == ConflictStepKind.Leave)
            {
                entry.EditorStillOpen = layout.QaConflictEditor is not null;
                entry.ShownFile = session.OpenFile?.File.Path;
            }

            // Chunks reads the file's stages again: the next step works on that load.
            if (step.Kind == ConflictStepKind.Chunks)
            {
                var clock = Stopwatch.StartNew();
                while (session.Conflict is ConflictState.Loading && clock.Elapsed < LoadLimit)
                    await Task.Delay(5);
            }

            (Dictionary<int, string> after, string? blob, string? expectedBlob) = await Task.Run(async () =>
            {
                Dictionary<int, string> stages = await UnmergedStagesAsync(runner, environment, root, path).ConfigureAwait(false);
                string? indexBlob = await IndexBlobAsync(runner, environment, root, path).ConfigureAwait(false);
                string? wanted = expected is not null
                    ? await HashAsync(runner, environment, root, expected).ConfigureAwait(false)
                    : expectedStage != 0 ? before.GetValueOrDefault(expectedStage) : null;
                return (stages, indexBlob, wanted);
            });
            entry.StagesAfter = StageList(after);
            entry.Unmerged = after.Count > 0;
            entry.IndexBlob = blob;
            entry.ExpectedBlob = expectedBlob;
            if (expectedBlob is not null)
                entry.IndexMatches = blob is not null && string.Equals(blob, expectedBlob, StringComparison.Ordinal);
            // Read back without following a link or a junction on the way (the fixture's path is git's).
            string full = RepoPath.SafeFileForRead(root, path);
            entry.FileExists = File.Exists(full);
            if (expectedFile is not null)
                entry.WorktreeMatches = entry.FileExists == true && File.ReadAllBytes(full).AsSpan().SequenceEqual(expectedFile);

            bool done = entry.Done == true;
            bool resolved = entry.Unmerged == false;
            (bool ok, string why) = step.Kind switch
            {
                ConflictStepKind.Chunks => (done && entry.Unmerged == true && entry.WorktreeMatches == true
                    && entry.StagesAfter.SequenceEqual(entry.StagesBefore),
                    "chunks must leave the same stages unmerged and the labelled-marker output on disk"),
                ConflictStepKind.Delete => (done && resolved && blob is null && entry.FileExists == false,
                    "delete must leave no index entry and no file"),
                ConflictStepKind.Leave => LeaveOk(entry, step.Arg),
                _ => (done && resolved && entry.IndexMatches == true,
                    "the path must be resolved with the expected blob staged"),
            };
            entry.Ok = ok;
            if (!ok)
                entry.Error ??= why;

            static (bool, string) LeaveOk(ConflictStep entry, string? answer)
            {
                bool dirty = entry.Dirty == true;
                bool closed = entry.EditorStillOpen == false;
                bool expectClosed = !dirty || answer != "cancel";
                bool written = answer == "save" && dirty;
                bool ok = entry.Done == true && entry.Prompted == dirty && closed == expectClosed
                    && (written ? entry.Unmerged == false && entry.IndexMatches == true : entry.Unmerged == true);
                return (ok, "leave must ask exactly when there are unsaved choices, close unless Cancel kept it, and "
                    + "write only for Save");
            }
        }

        /// <summary>The leave the close started (<see cref="RepoTabSession.PendingLeave"/>; none without unsaved
        /// choices): true once it ends.</summary>
        private static async Task<bool> WaitLeaveAsync(RepoTabSession session)
        {
            await session.PendingLeave;
            return true;
        }

        /// <summary>The unmerged stages of <paramref name="path"/> (<c>ls-files -u</c>): stage to blob.</summary>
        private static async Task<Dictionary<int, string>> UnmergedStagesAsync(
            GitRunner runner, IReadOnlyDictionary<string, string> env, string root, string path)
        {
            var stages = new Dictionary<int, string>();
            GitResult listed = await runner.RunAsync(
                ["--literal-pathspecs", "ls-files", "-u", "-z", "--", path], root, env, timeout: StepLimit).ConfigureAwait(false);
            foreach ((string mode, string blob, string stage) in IndexRecords(listed.Text))
            {
                _ = mode;
                if (int.TryParse(stage, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int number))
                {
                    stages[number] = blob;
                }
            }

            return stages;
        }

        /// <summary>The stage-0 blob the index has for <paramref name="path"/>; null when it has none.</summary>
        private static async Task<string?> IndexBlobAsync(
            GitRunner runner, IReadOnlyDictionary<string, string> env, string root, string path)
        {
            GitResult listed = await runner.RunAsync(
                ["--literal-pathspecs", "ls-files", "-s", "-z", "--", path], root, env, timeout: StepLimit).ConfigureAwait(false);
            return IndexRecords(listed.Text).Where(record => record.Stage == "0").Select(record => record.Blob).FirstOrDefault();
        }

        /// <summary>The blob id of <paramref name="bytes"/> as written (<c>hash-object --no-filters --stdin</c>).</summary>
        private static async Task<string> HashAsync(
            GitRunner runner, IReadOnlyDictionary<string, string> env, string root, byte[] bytes) =>
            (await runner.RunAsync(["hash-object", "--no-filters", "--stdin"], root, env, bytes, timeout: StepLimit)
                .ConfigureAwait(false)).Text.Trim();

        /// <summary><c>ls-files -s -z</c> / <c>-u -z</c> records: "&lt;mode&gt; &lt;blob&gt; &lt;stage&gt;\t&lt;path&gt;".</summary>
        private static IEnumerable<(string Mode, string Blob, string Stage)> IndexRecords(string text)
        {
            foreach (string entry in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                int tab = entry.IndexOf('\t', StringComparison.Ordinal);
                string[] fields = tab < 0 ? [] : entry[..tab].Split(' ');
                if (fields.Length != 3)
                    throw new InvalidOperationException($"{ConflictRunFlag}: ls-files gave an unreadable record");
                yield return (fields[0], fields[1], fields[2]);
            }
        }

        private static List<string> StageList(Dictionary<int, string> stages) =>
            [.. stages.OrderBy(stage => stage.Key).Select(stage => $"{stage.Key}:{stage.Value}")];

        /// <summary>The frames the conflict run waits for Output's scroll link after the load.</summary>
        private const int ScrollFrames = 120;

        /// <summary>Output's top line this close (in lines) to pane A's mapped one is aligned.</summary>
        private const double AlignTolerance = 0.5;

        /// <summary>
        /// Output's scroll link once the load's jump has run (<see cref="ConflictEditorView"/> jumps every pane to the
        /// current conflict after the load, at a low priority): read each frame until aligned, at most
        /// <see cref="ScrollFrames"/> frames, the last reading kept. Each reading takes Output's offset directly (never
        /// <see cref="ConflictOutputView.TopLine"/>) and compares Output's top line with pane A's mapped into Output
        /// (<see cref="ThreeWayMerge.MapLine"/>, the line ScrollSync puts it on), clamped to Output's last top line; the
        /// load's jump line (the current conflict's start in Output less <see cref="ScrollSync.JumpContext"/>, clamped)
        /// is aligned too (conflicts closer together than that map pane A's top elsewhere).
        /// </summary>
        private static async Task<ConflictOutputScroll> OutputScrollAsync(ConflictEditorView editor, ThreeWayMerge merge)
        {
            ConflictOutputScroll reading = ReadOutputScroll(editor, merge);
            for (int frame = 0; frame < ScrollFrames && !reading.Aligned; frame++)
            {
                await QaTabProbes.FramesAsync(1);
                reading = ReadOutputScroll(editor, merge);
            }

            return reading;
        }

        /// <summary>One reading of <see cref="OutputScrollAsync"/>.</summary>
        private static ConflictOutputScroll ReadOutputScroll(ConflictEditorView editor, ThreeWayMerge merge)
        {
            (bool found, double offset, double scrollable, double pitch, bool settled) = editor.Output.QaScroll();
            double paneA = Math.Max(0, editor.PaneA.TopLine);
            int line = (int)Math.Floor(paneA);
            double expected = merge.MapLine(line, ThreeWayMerge.Pane.A, ThreeWayMerge.Pane.Output) + (paneA - line);
            int current = editor.Document?.Current ?? -1;
            double jump = current >= 0 && current < merge.ConflictCount
                ? Math.Max(0, merge.ConflictStart(current, ThreeWayMerge.Pane.Output) - ScrollSync.JumpContext)
                : expected;
            double top = pitch > 0 ? offset / pitch : double.NaN;
            if (found && pitch > 0)
            {
                double last = Math.Max(0, scrollable / pitch);
                expected = Math.Clamp(expected, 0, last);
                jump = Math.Clamp(jump, 0, last);
            }

            return new ConflictOutputScroll
            {
                Found = found,
                Settled = settled,
                OffsetAfterLoad = Math.Round(offset, 2),
                ScrollableHeight = Math.Round(scrollable, 2),
                Pitch = Math.Round(pitch, 3),
                TopLine = double.IsFinite(top) ? Math.Round(top, 3) : null,
                PaneATopLine = Math.Round(paneA, 3),
                ExpectedTopLine = Math.Round(expected, 3),
                JumpTopLine = Math.Round(jump, 3),
                Aligned = found && settled && double.IsFinite(top)
                    && (Math.Abs(top - expected) < AlignTolerance || Math.Abs(top - jump) < AlignTolerance),
            };
        }

        /// <summary>The time from its making (just before a step's tick) to the second frame after it: the tick, the
        /// step's text read (<c>mismatch</c>), and the layout and render pass of the frame after the tick.</summary>
        private sealed class SettleClock : IDisposable
        {
            private readonly long _started = Stopwatch.GetTimestamp();
            private TimeSpan? _previous;
            private int _frames;

            public SettleClock() => CompositionTarget.Rendering += OnRendering;

            /// <summary>The milliseconds to the second frame; null when it has not come.</summary>
            public double? Ms { get; private set; }

            public void Dispose() => CompositionTarget.Rendering -= OnRendering;

            private void OnRendering(object? sender, object e)
            {
                if (e is not RenderingEventArgs args || args.RenderingTime == _previous)
                    return;
                _previous = args.RenderingTime;
                if (++_frames == 2)
                    Ms = Math.Round(Stopwatch.GetElapsedTime(_started).TotalMilliseconds, 2);
            }
        }

        /// <summary><c>-HistqConflictRun</c>'s steps, blank ones skipped; throws on an unknown one. An <c>edit@</c>
        /// step is read before the side suffix: its text runs from the colon after the region index to the step's end
        /// (<c>\n</c> a line break, <c>\\</c> a backslash).</summary>
        private static List<ConflictStepSpec> ParseConflictRun(string steps)
        {
            var parsed = new List<ConflictStepSpec>();
            foreach (string part in steps.Split(';'))
            {
                string text = part.Trim();
                if (text.Length == 0)
                    continue;
                if (text.StartsWith("edit@", StringComparison.Ordinal))
                {
                    int split = text.IndexOf(':', "edit@".Length);
                    if (split < 0 || Index(text["edit@".Length..split]) is not { } region)
                        throw new ArgumentException($"{ConflictRunFlag}: '{text}' must be edit@<region>:<text>");
                    parsed.Add(new ConflictStepSpec(
                        text, ConflictStepKind.Edit, ThreeWayMerge.Side.A, region, Unescape(text[(split + 1)..])));
                    continue;
                }

                // Steps whose colon is followed by an argument, not a side.
                if (text == "mergetool" || text.StartsWith("mergetool:", StringComparison.Ordinal))
                {
                    string? tool = text.Length > "mergetool".Length ? text["mergetool:".Length..] : null;
                    if (tool is { Length: 0 })
                        throw new ArgumentException($"{ConflictRunFlag}: '{text}' must be mergetool[:<tool>]");
                    parsed.Add(new ConflictStepSpec(text, ConflictStepKind.MergeTool, ThreeWayMerge.Side.B, -1, Arg: tool));
                    continue;
                }

                if (text == "leave" || text.StartsWith("leave:", StringComparison.Ordinal))
                {
                    string answer = text.Length > "leave".Length ? text["leave:".Length..] : "cancel";
                    if (answer is not ("save" or "dont" or "cancel"))
                        throw new ArgumentException($"{ConflictRunFlag}: '{text}' must be leave[:save|dont|cancel]");
                    parsed.Add(new ConflictStepSpec(text, ConflictStepKind.Leave, ThreeWayMerge.Side.A, -1, Arg: answer));
                    continue;
                }

                string head = text;
                ThreeWayMerge.Side side = ThreeWayMerge.Side.A;
                int colon = text.LastIndexOf(':');
                if (colon > 0 && text[(colon + 1)..] is "a" or "b")
                {
                    side = text[(colon + 1)..] == "a" ? ThreeWayMerge.Side.A : ThreeWayMerge.Side.B;
                    head = text[..colon];
                }

                ConflictStepSpec? step = head switch
                {
                    "state" when head == text => new ConflictStepSpec(text, ConflictStepKind.State, side, -1),
                    "save" when head == text => new ConflictStepSpec(text, ConflictStepKind.Save, side, -1),
                    "chunks" when head == text => new ConflictStepSpec(text, ConflictStepKind.Chunks, side, -1),
                    "keep" when head == text => new ConflictStepSpec(text, ConflictStepKind.Keep, side, -1),
                    "delete" when head == text => new ConflictStepSpec(text, ConflictStepKind.Delete, side, -1),
                    "take" when head != text => new ConflictStepSpec(text, ConflictStepKind.Take, side, -1),
                    "tick-all" => new ConflictStepSpec(text, ConflictStepKind.TickAll, side, -1),
                    _ when head.StartsWith("tick@", StringComparison.Ordinal)
                        && Index(head["tick@".Length..]) is { } n => new ConflictStepSpec(text, ConflictStepKind.Tick, side, n),
                    _ when head.StartsWith("untick@", StringComparison.Ordinal)
                        && Index(head["untick@".Length..]) is { } n => new ConflictStepSpec(text, ConflictStepKind.Untick, side, n),
                    _ => null,
                };
                parsed.Add(step ?? throw new ArgumentException(
                    $"{ConflictRunFlag}: '{text}' must be tick@<n>[:a|b], untick@<n>[:a|b], tick-all[:a|b], "
                    + "edit@<region>:<text>, state, save, chunks, take:a|b, keep, delete, mergetool[:<tool>] or "
                    + "leave[:save|dont|cancel]"));
            }

            return parsed;

            static int? Index(string value) =>
                int.TryParse(value, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int n)
                    ? n
                    : null;

            static string Unescape(string value)
            {
                var text = new StringBuilder(value.Length);
                for (int i = 0; i < value.Length; i++)
                {
                    if (value[i] == '\\' && i + 1 < value.Length && value[i + 1] is 'n' or '\\')
                    {
                        text.Append(value[i + 1] == 'n' ? '\n' : '\\');
                        i++;
                    }
                    else
                    {
                        text.Append(value[i]);
                    }
                }

                return text.ToString();
            }
        }

        /// <summary><c>-HistqLongLineRun</c>: one cold draw of the file's longest row in HEAD's diff, then in its blame,
        /// written to long-line.json with what was measured so far and the error when one fails (then thrown on).</summary>
        private async Task LongLineRunAsync(RepoLayoutView layout, string path)
        {
            var result = new LongLineResult { Spec = path, Path = path };
            RepoTabSession session = layout.QaSession;
            try
            {
                DiffView diff = await OpenFileAsync(layout, "HEAD:" + path);
                if (!diff.QaHasLines)
                    throw new InvalidOperationException($"{LongLineRunFlag}: HEAD's diff of '{path}' has no lines ({diff.QaNotice})");
                await QaTabProbes.FramesAsync(QuietFrames);
                var row = diff.Lines.QaTimeLongestRowDraw()
                    ?? throw new InvalidOperationException($"{LongLineRunFlag}: HEAD's diff of '{path}' has no line row");
                result.DiffRowMs = Math.Round(row.Ms, 2);
                result.DiffRowLength = row.Length;
                result.DiffRowCut = row.Cut;
                result.DiffMode = row.Mode;
                result.DiffWraps = row.Wraps;

                // The blame, as its menu item opens it (the select closes the diff first).
                var tool = new RepoTool.Blame(path, null);
                session.SelectTool(tool);
                var clock = Stopwatch.StartNew();
                BlameView? view = null;
                while (true)
                {
                    view ??= layout.QaToolView as BlameView;
                    switch (session.ToolState)
                    {
                        case ToolContent.Failed failed:
                            throw new InvalidOperationException(
                                $"{LongLineRunFlag}: the blame failed: {DisplayText.Sanitize(failed.Message, 500)}");
                        case ToolContent.Refused refused:
                            throw new InvalidOperationException($"{LongLineRunFlag}: the blame was refused: {refused.Kind}");
                    }

                    if (!Equals(session.OpenTool, tool))
                        throw new InvalidOperationException($"{LongLineRunFlag}: the blame of '{path}' closed");
                    if (session.ToolState is ToolContent.Blame { Done: true } && view is not null
                        && ReferenceEquals(layout.QaToolView, view) && view.QaCanvas.QaRowsDrawn)
                    {
                        break;
                    }

                    if (clock.Elapsed > LoadLimit)
                        throw new TimeoutException(
                            $"{LongLineRunFlag}: the blame of '{path}' did not show within {LoadLimit.TotalMinutes} minutes");
                    await Task.Delay(20);
                }

                await QaTabProbes.FramesAsync(QuietFrames);
                var blame = view.QaCanvas.QaTimeLongestRowDraw()
                    ?? throw new InvalidOperationException($"{LongLineRunFlag}: the blame of '{path}' has no row");
                result.BlameRowMs = Math.Round(blame.Ms, 2);
                result.BlameRowLength = blame.Length;
                result.BlameRowCut = blame.Cut;
                session.CloseTool();
                result.Ok = true;
            }
            catch (Exception error)
            {
                result.Error = error.Message;
                Write("long-line.json", result);
                throw;
            }

            Write("long-line.json", result);
        }

        /// <summary>The kinds of <c>-HistqOpRun</c>'s steps.</summary>
        private static readonly string[] OpKinds =
        [
            "commit", "amend", "edit-message", "stage", "unstage", "discard", "stash-save", "stash-apply", "stash-pop",
            "stash-drop", "checkout", "branch-create", "branch-rename", "branch-delete", "tag-create", "tag-delete",
            "reset", "merge", "ff", "rebase", "pick", "revert", "continue", "abort", "skip", "resolve", "undo", "redo",
            "state", "fetch-all", "fetch", "fetch-tag", "remote-tags", "bg-fetch", "pull", "pull-branch", "fetch-refspec",
            "prune-if-deleted", "remote-add", "remote-rename", "remote-url", "remote-remove", "set-upstream",
            "push-tag", "delete-remote-tag", "delete-remote-branch", "delete-both", "push-mirror", "rename-remote-branch",
            "worktree-add", "worktree-remove", "worktree-prune", "checkout-file", "apply-patch", "am", "submodule-list",
            "submodule-update", "submodule-sync", "submodule-add", "submodule-remove", "submodule-url",
            "submodule-branch", "rebase-i", "merge-tool",
        ];

        /// <summary>The <c>-HistqOpRun</c> steps that run on their own <see cref="GitOperations"/>
        /// (<see cref="RunFetchStepAsync"/>).</summary>
        private static readonly string[] FetchKinds = ["fetch-all", "fetch", "fetch-tag", "remote-tags", "bg-fetch"];

        /// <summary>The <c>-HistqOpRun</c> steps that run on the tab's own operations, no session call
        /// (<see cref="RunCoreStepAsync"/>).</summary>
        private static readonly string[] CoreKinds =
        [
            "pull", "pull-branch", "fetch-refspec", "prune-if-deleted", "remote-add", "remote-rename", "remote-url",
            "remote-remove", "set-upstream", "rename-remote-branch", "worktree-add", "worktree-remove", "worktree-prune",
            "checkout-file", "apply-patch", "am", "submodule-list", "submodule-update", "submodule-sync",
            "submodule-add", "submodule-remove", "submodule-url", "submodule-branch", "rebase-i", "merge-tool",
        ];

        /// <summary>The core steps that end with the tab showing git's operation state (the status read again
        /// first, as a resolve step does).</summary>
        private static readonly string[] ConflictToolKinds = ["rebase-i", "merge-tool"];

        /// <summary>The core steps that write submodules (their JSON records the submodules, <c>.gitmodules</c> and the
        /// repo's <c>submodule.*</c> config before and after); declared before <see cref="TreeKinds"/>, which spreads
        /// it.</summary>
        private static readonly string[] SubmoduleWriteKinds =
        [
            "submodule-update", "submodule-sync", "submodule-add", "submodule-remove", "submodule-url",
            "submodule-branch",
        ];

        /// <summary>The core steps that change a worktree, its files, the worktree list or the submodules (their JSON
        /// records <c>statusBefore</c>, <c>statusAfter</c> and <c>journal</c>).</summary>
        private static readonly string[] TreeKinds =
        [
            "worktree-add", "worktree-remove", "worktree-prune", "checkout-file", "apply-patch", "am",
            .. SubmoduleWriteKinds,
        ];

        /// <summary>The core steps that change the worktree list (their JSON records <c>worktreesBefore</c> and
        /// <c>worktreesAfter</c>).</summary>
        private static readonly string[] WorktreeKinds = ["worktree-add", "worktree-remove", "worktree-prune"];

        /// <summary>The <c>-HistqOpRun</c> steps of the remote menus that run through the session's own network writes
        /// (<see cref="RunRemoteWriteStepAsync"/>).</summary>
        private static readonly string[] RemoteWriteKinds =
            ["push-tag", "delete-remote-tag", "delete-remote-branch", "delete-both", "push-mirror"];

        /// <summary>The remote write steps after which the session lists the remote's tags again (their JSON records
        /// the remote-tags generations and listings).</summary>
        private static readonly string[] TagsRelistKinds = ["push-tag", "delete-remote-tag", "push-mirror"];

        /// <summary>How long a tag step waits for its remote's tags to be listed again after the call.</summary>
        private static readonly TimeSpan RelistLimit = TimeSpan.FromSeconds(20);

        /// <summary>The <c>-HistqOpRun</c> steps that change a remote (their JSON records <c>remotesBefore</c> and
        /// <c>remotesAfter</c>).</summary>
        private static readonly string[] RemoteKinds = ["remote-add", "remote-rename", "remote-url", "remote-remove"];

        /// <summary>One <c>-HistqOpRun</c> step: its text, its kind, the path of a stage, unstage or discard or the file
        /// of an apply-patch or am (the rest of the step) and the rest split at spaces (the arguments of a checkout,
        /// branch, tag or reset step).</summary>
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
            "pull" => (args.Length == 1 || (args.Length == 2 && args[1] == "autostash")) && OpPullMode(args[0]) is not null,
            "pull-branch" => args.Length == 2 && OpPullMode(args[1]) is not null,
            "fetch-refspec" or "prune-if-deleted" => args.Length == 2,
            "remote-add" or "remote-url" => args.Length >= 2,
            "remote-rename" or "set-upstream" => args.Length == 2,
            "remote-remove" => args.Length == 1,
            "push-tag" or "delete-remote-tag" or "delete-remote-branch" => args.Length == 2,
            "delete-both" or "push-mirror" => args.Length == 1,
            "rename-remote-branch" => args.Length == 3,
            "worktree-add" => args.Length >= 2
                && (!args[0].StartsWith("new:", StringComparison.Ordinal) || OpNewWorktreeBranch(args[0]) is not null),
            "worktree-remove" => args.Length >= 1 && (args[0] != "force" || args.Length >= 2),
            "checkout-file" => args.Length >= 2,
            "apply-patch" or "am" => !string.IsNullOrEmpty(path),
            "submodule-update" or "submodule-sync" => true,
            "submodule-add" or "submodule-url" => args.Length >= 2,
            "submodule-remove" => args.Length >= 1 && (args[0] != "force" || args.Length >= 2),
            "submodule-branch" => args.Length == 2,
            "rebase-i" => OpRebaseArgs(args) is not null,
            "merge-tool" => args.Length is 1 or 2,
            _ => args.Length == 0,
        };

        /// <summary>A worktree-add step's <c>new:&lt;name&gt;@&lt;rev&gt;</c> cut at its first <c>@</c> (the branch name
        /// holds none, the revision may: <c>new:x@main@{1}</c>); null when the name or the revision is empty.</summary>
        private static (string Name, string Revision)? OpNewWorktreeBranch(string text)
        {
            int at = text.IndexOf('@', StringComparison.Ordinal);
            return at > "new:".Length && at < text.Length - 1 ? (text["new:".Length..at], text[(at + 1)..]) : null;
        }

        /// <summary>A rebase-i step's <c>&lt;commit&gt; [order=&lt;i,j,…&gt;] &lt;action,action,…&gt;</c> after its
        /// commit: the order (0-based positions of the rows, oldest first; null when not given) and the actions, one
        /// per row in the todo's order, each with a reword's new subject (<c>_</c> for spaces); null when malformed.
        /// The counts are checked when the step runs (<see cref="OpInteractiveRebaseAsync"/>).</summary>
        private static (int[]? Order, (RebaseTodo.Action Action, string? Subject)[] Actions)? OpRebaseArgs(
            string[] args)
        {
            int[]? order = null;
            if (args.Length == 3 && args[1].StartsWith("order=", StringComparison.Ordinal))
            {
                string[] positions = args[1]["order=".Length..].Split(',');
                order = new int[positions.Length];
                for (int i = 0; i < positions.Length; i++)
                {
                    if (!int.TryParse(positions[i], System.Globalization.NumberStyles.None,
                            System.Globalization.CultureInfo.InvariantCulture, out order[i]))
                        return null;
                }
            }
            else if (args.Length != 2)
            {
                return null;
            }

            List<(RebaseTodo.Action, string?)> actions = [];
            foreach (string word in args[^1].Split(','))
            {
                (RebaseTodo.Action, string?)? action = word switch
                {
                    "pick" => (RebaseTodo.Action.Pick, null),
                    "squash" => (RebaseTodo.Action.Squash, null),
                    "fixup" => (RebaseTodo.Action.Fixup, null),
                    "drop" => (RebaseTodo.Action.Drop, null),
                    "edit" => (RebaseTodo.Action.Edit, null),
                    _ when word.StartsWith("reword=", StringComparison.Ordinal) && word.Length > "reword=".Length =>
                        (RebaseTodo.Action.Reword, word["reword=".Length..].Replace('_', ' ')),
                    _ => null,
                };
                if (action is not { } known)
                    return null;
                actions.Add(known);
            }

            return (order, [.. actions]);
        }

        /// <summary>A pull step's mode by its stored preference name; null for another word.</summary>
        private static GitOperations.PullMode? OpPullMode(string text) => text switch
        {
            "fastForward" => GitOperations.PullMode.FastForward,
            "fastForwardOnly" => GitOperations.PullMode.FastForwardOnly,
            "rebase" => GitOperations.PullMode.Rebase,
            _ => null,
        };

        /// <summary>A pick or revert step's mainline parent (1-based); null when <paramref name="text"/> is not a
        /// positive number.</summary>
        private static int? OpMainline(string text) =>
            int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                out int mainline) && mainline >= 1
                ? mainline
                : null;

        /// <summary>A failure's or a warning's toast as one text for the probes' JSON: "&lt;title&gt;: &lt;detail&gt;",
        /// then git's whole message on the next lines, all of it redacted (a title can hold a URL).</summary>
        private static string ToastText(WriteProblem problem) => DisplayText.RedactUrlCredentials(
            problem.Title + ": " + string.Join("\n", new[] { problem.Detail, problem.Message }.OfType<string>()));

        /// <summary><c>-HistqOpenActivityLog YES</c>: the selected tab's Activity log opened as the footer's button opens
        /// it, read once every row is built; closed again when the run exits. Throws when it does not open or its rows
        /// do not come within <see cref="StepLimit"/>.</summary>
        private async Task<ActivityLogResult> ActivityLogRunAsync(WindowManager windows, RepoLayoutView layout)
        {
            var result = new ActivityLogResult();
            MainWindow window = windows.Windows[0];
            RepoTabSession session = layout.QaSession;
            ActivityLogDialog? opened = null;
            void OnOpened(ActivityLogDialog dialog) => opened ??= dialog;
            ActivityLogDialog.QaOpened += OnOpened;
            try
            {
                await QaTabProbes.FramesAsync(QuietFrames);
                if (!ReferenceEquals(window.SelectedSession, session))
                    throw new InvalidOperationException($"{ActivityLogFlag}: the probed tab is not the selected one");
                window.OpenActivityLog();
                ActivityLogDialog log = opened
                    ?? throw new InvalidOperationException($"{ActivityLogFlag}: the Activity log did not open (another dialog is up?)");
                result.RowsAtOpen = log.QaRowCount;
                if (await Task.WhenAny(log.QaShown, Task.Delay(StepLimit)) != log.QaShown)
                    throw new TimeoutException($"{ActivityLogFlag}: the Activity log did not show within {StepLimit.TotalMinutes} minutes");
                if (await Task.WhenAny(log.QaBuilt, Task.Delay(StepLimit)) != log.QaBuilt)
                    throw new TimeoutException($"{ActivityLogFlag}: its rows were not built within {StepLimit.TotalMinutes} minutes");
                await QaTabProbes.FramesAsync(1);
                result.ModalShown = true;
                result.SessionEntries = session.Activity.Count;
                // As stored, only sanitized: the grader checks what the session's redaction kept.
                result.Entries = [.. log.QaEntries.Select(entry => new ActivityLogRow
                {
                    Title = DisplayText.Sanitize(entry.Title, 500),
                    Outcome = entry.Kind switch
                    {
                        ToastKind.Success => "success",
                        ToastKind.Warning => "warning",
                        _ => "failure",
                    },
                    Detail = entry.Detail is { } detail ? DisplayText.Sanitize(detail, 2000) : null,
                    Message = entry.Message is { } message ? DisplayText.Sanitize(message, 2000) : null,
                })];
                result.Ok = result.Entries.Count == result.SessionEntries && log.QaRowCount == result.SessionEntries;
                if (Exits)
                    log.QaClose();
            }
            catch (Exception error)
            {
                result.Error = DisplayText.RedactUrlCredentials(error.Message);
                if (Exits)
                    Write("activity-log.json", result);
                throw;
            }
            finally
            {
                ActivityLogDialog.QaOpened -= OnOpened;
            }

            return result;
        }

        /// <summary><c>-HistqRebaseRun</c>: the rebase sheet opened from the graph menu's item on the base commit, its
        /// rows arranged and started as a user does, then Undo and Redo, written to rebase-run.json with what was read
        /// so far and the error when it fails (then thrown on).</summary>
        private async Task RebaseRunAsync(RepoLayoutView layout, string spec)
        {
            var result = new RebaseRunResult { Spec = spec };
            RepoTabSession session = layout.QaSession;
            InteractiveRebaseView? opened = null;
            void OnOpened(InteractiveRebaseView view) => opened ??= view;
            void OnFailed(WriteProblem problem) => result.Toasts.Add(ToastText(problem));
            InteractiveRebaseView.QaOpened += OnOpened;
            session.WriteFailed += OnFailed;
            try
            {
                (string revision, int[]? order, (RebaseTodo.Action Action, string? Subject)[] actions) = ParseRebaseRun(spec);
                if (session.QaGit is not ({ } runner, { } environment))
                    throw new InvalidOperationException("the session has no git runner");
                string root = session.WorktreeRoot;
                await QaTabProbes.FramesAsync(QuietFrames);
                if (await Task.WhenAny(session.ProfileResolved, Task.Delay(StepLimit)) != session.ProfileResolved)
                {
                    throw new TimeoutException(
                        $"{RebaseRunFlag}: the tab's profile was not bound {StepLimit.TotalMinutes} minutes after the start");
                }

                await OpIdleAsync(session, "the start");
                (string hash, string? upstream) = await Task.Run(() => RebaseBaseAsync(runner, environment, root, revision));
                result.Base = hash;
                result.Upstream = upstream;
                GraphView graph = layout.QaGraph;
                if (!graph.Select(new GraphItem(GraphItemKind.Commit, hash)))
                    throw new InvalidOperationException($"{RebaseRunFlag}: the commit {hash} has no row in the graph");
                await QaTabProbes.FramesAsync(QuietFrames);
                GraphData data = graph.Data ?? throw new InvalidOperationException("the graph has no data");
                if (session.RebaseUnavailableReason(hash, data) is { } reason)
                    throw new InvalidOperationException($"{RebaseRunFlag}: Interactive Rebase from Here is off: {reason}");
                OpState before = await Task.Run(() => ReadOpStateAsync(runner, environment, root));

                // The menu item's click: the sheet opens in its call, its skeleton up.
                var clock = Stopwatch.StartNew();
                GraphMenus.OpenRebaseFromHere(layout, hash);
                InteractiveRebaseView view = opened
                    ?? throw new InvalidOperationException($"{RebaseRunFlag}: the rebase sheet did not open (another dialog is up?)");
                result.SkeletonAtOpen = view.QaShowsSkeleton;
                for (int frame = 1; frame <= 300; frame++)
                {
                    await QaTabProbes.FramesAsync(1);
                    if (view.QaSkeleton.IsLoaded || !view.QaShowsSkeleton)
                    {
                        result.SkeletonFrame = frame;
                        result.SheetSkeletonMs = Math.Round(clock.Elapsed.TotalMilliseconds, 2);
                        break;
                    }
                }

                if (await Task.WhenAny(view.QaLoaded, Task.Delay(StepLimit)) != view.QaLoaded)
                    throw new TimeoutException($"{RebaseRunFlag}: the sheet's rows did not show within {StepLimit.TotalMinutes} minutes");
                result.ListMs = Math.Round(clock.Elapsed.TotalMilliseconds, 2);
                if (view.QaLoadError is { } loadError)
                    throw new InvalidOperationException($"{RebaseRunFlag}: the sheet could not read the commits: {loadError}");
                IReadOnlyList<RebaseTodo.Item> rows = view.QaRows;
                result.Rows = [.. rows.Select(row => new RebaseRunRow
                {
                    Commit = row.Commit, Subject = DisplayText.Sanitize(row.Subject, 200),
                })];
                await QaTabProbes.FramesAsync(QuietFrames);

                // Arranged as a user does: the rows moved one by one, then each row's action (and a reword's message).
                if (order is not null)
                {
                    if (!order.Order().SequenceEqual(Enumerable.Range(0, rows.Count)))
                        throw new ArgumentException($"{RebaseRunFlag}: order= must list each position 0 to {rows.Count - 1} once");
                    for (int i = 0; i < order.Length; i++)
                    {
                        string wanted = rows[order[i]].Commit;
                        int at = view.QaRows.ToList().FindIndex(row => string.Equals(row.Commit, wanted, StringComparison.Ordinal));
                        view.QaMove(at, i);
                    }
                }

                if (actions.Length != rows.Count)
                    throw new ArgumentException($"{RebaseRunFlag}: {actions.Length} actions for {rows.Count} rows");
                for (int i = 0; i < actions.Length; i++)
                {
                    view.QaSetAction(i, actions[i].Action);
                    if (actions[i].Action == RebaseTodo.Action.Reword && actions[i].Subject is { } message)
                        view.QaSetMessage(i, message);
                }

                await QaTabProbes.FramesAsync(QuietFrames);
                IReadOnlyList<RebaseTodo.Item> arranged = view.QaRows;
                result.Arranged = [.. arranged.Select(row => new RebaseRunRow
                {
                    Commit = row.Commit, Action = row.Action.ToString(), Subject = DisplayText.Sanitize(row.Subject, 200),
                })];
                result.ExpectedSubjects = [.. arranged.Select(row => row.Action switch
                {
                    RebaseTodo.Action.Pick or RebaseTodo.Action.Edit => row.Subject,
                    RebaseTodo.Action.Reword => (row.NewMessage ?? "").Split('\n')[0].Trim(),
                    _ => null,
                }).OfType<string>().Select(subject => DisplayText.Sanitize(subject, 200))];
                result.Problem = view.QaProblem;
                if (result.Problem is not null)
                    throw new InvalidOperationException($"{RebaseRunFlag}: Start is off: {result.Problem}");

                // Start as its button starts it; timed to the first frame after the refresh read after the write.
                var start = Stopwatch.StartNew();
                Task<OperationResult<GitOperations.RebaseOutcome>> run = view.QaStart()
                    ?? throw new InvalidOperationException($"{RebaseRunFlag}: Start did not start");
                if (await Task.WhenAny(run, Task.Delay(StepLimit)) != run)
                    throw new TimeoutException($"{RebaseRunFlag}: the rebase did not end within {StepLimit.TotalMinutes} minutes");
                OperationResult<GitOperations.RebaseOutcome> written = await run;
                result.Done = written.Done;
                result.Outcome = written.Done ? written.Value.ToString() : null;
                await session.QaShownAfterAsync(written.Refresh);
                await QaTabProbes.FramesAsync(1);
                result.StartToRefreshMs = Math.Round(start.Elapsed.TotalMilliseconds, 2);
                result.BannerShown = layout.QaBanner.QaShown;
                result.BannerTitle = result.BannerShown ? layout.QaBanner.QaTitle : null;
                await OpIdleAsync(session, "the rebase");
                OpState after = await Task.Run(() => ReadOpStateAsync(runner, environment, root));
                result.Operation = after.Operation;
                result.Subjects = await Task.Run(() => RebaseSubjectsAsync(runner, environment, root, upstream));
                result.JournalTitle = session.History.Undo is { } title ? DisplayText.Sanitize(title, 200) : null;

                // Undo and Redo as the command bar runs them (no window root: the probe shows no dialog).
                result.UndoDone = await session.UndoAsync(null);
                await OpIdleAsync(session, "the undo");
                OpState undone = await Task.Run(() => ReadOpStateAsync(runner, environment, root));
                result.UndoRestored = SameRebaseState(before, undone);
                result.RedoDone = await session.RedoAsync(null);
                await OpIdleAsync(session, "the redo");
                OpState redone = await Task.Run(() => ReadOpStateAsync(runner, environment, root));
                result.RedoRestored = SameRebaseState(after, redone);

                string folder = _paths!.RebaseFolder(root);
                var wait = Stopwatch.StartNew();
                while (Directory.Exists(folder) && wait.Elapsed < TimeSpan.FromSeconds(5))
                    await Task.Delay(100);
                result.RebaseFolderLeft = Directory.Exists(folder);
                result.Ok = result.Done && result.Outcome == nameof(GitOperations.RebaseOutcome.Done)
                    && result.Operation is null && result.Subjects.SequenceEqual(result.ExpectedSubjects, StringComparer.Ordinal)
                    && result.JournalTitle == "Interactive rebase" && result.UndoDone && result.UndoRestored
                    && result.RedoDone && result.RedoRestored && !result.RebaseFolderLeft && result.SkeletonAtOpen;
            }
            catch (Exception error)
            {
                result.Error = DisplayText.RedactUrlCredentials(error.Message);
                Write("rebase-run.json", result);
                throw;
            }
            finally
            {
                InteractiveRebaseView.QaOpened -= OnOpened;
                session.WriteFailed -= OnFailed;
            }

            Write("rebase-run.json", result);
        }

        /// <summary><c>-HistqRebaseRun</c>'s <c>&lt;base&gt;:[order=&lt;i,j,…&gt;;]&lt;actions&gt;</c>: the base revision,
        /// the order (null when not given) and the actions as the op-run rebase-i step reads them
        /// (<see cref="OpRebaseArgs"/>); throws on a malformed spec.</summary>
        private static (string Base, int[]? Order, (RebaseTodo.Action Action, string? Subject)[] Actions) ParseRebaseRun(
            string spec)
        {
            int colon = spec.IndexOf(':', StringComparison.Ordinal);
            string[] parts = colon > 0 ? spec[(colon + 1)..].Split(';') : [];
            string[]? args = parts switch
            {
                [var only] when only.Length > 0 => [spec[..colon], only],
                [var first, var second] when first.StartsWith("order=", StringComparison.Ordinal) && second.Length > 0 =>
                    [spec[..colon], first, second],
                _ => null,
            };
            return args is not null && OpRebaseArgs(args) is { } parsed
                ? (args[0], parsed.Order, parsed.Actions)
                : throw new ArgumentException(
                    $"{RebaseRunFlag} must be <base>:[order=<i,j,...>;]<pick|reword=<message>|squash|fixup|drop|edit,...>, "
                    + $"not '{spec}'");
        }

        /// <summary>The full id of the commit <paramref name="revision"/> names and its first parent (null for a root
        /// commit), with the tab's base environment. Off the UI thread.</summary>
        private static async Task<(string Commit, string? Upstream)> RebaseBaseAsync(
            GitRunner runner, IReadOnlyDictionary<string, string> env, string root, string revision)
        {
            GitResult resolved = await runner.RunAsync(
                ["rev-parse", "-q", "--verify", "--end-of-options", revision + "^{commit}"], root, env, null,
                timeout: WatchLimit, allowedExitCodes: [0, 1]).ConfigureAwait(false);
            string commit = resolved.Text.Trim();
            if (resolved.ExitCode != 0 || !GitOperations.IsObjectID(commit))
                throw new ArgumentException($"{RebaseRunFlag}: {revision} names no commit");
            GitResult parents = await runner.RunAsync(
                ["rev-list", "--parents", "-n", "1", "--end-of-options", commit], root, env, null, timeout: WatchLimit)
                .ConfigureAwait(false);
            string? upstream = parents.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault();
            return (commit, upstream);
        }

        /// <summary>The subjects of <c>&lt;upstream&gt;..HEAD</c> (every commit of HEAD for none), oldest first,
        /// sanitized. Off the UI thread.</summary>
        private static async Task<List<string>> RebaseSubjectsAsync(
            GitRunner runner, IReadOnlyDictionary<string, string> env, string root, string? upstream)
        {
            GitResult log = await runner.RunAsync(
                ["log", "-z", "--reverse", "--no-show-signature", "--format=%s", "--end-of-options",
                 upstream is null ? "HEAD" : upstream + "..HEAD"], root, env, null, timeout: WatchLimit)
                .ConfigureAwait(false);
            return [.. log.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(subject => DisplayText.Sanitize(subject.Trim('\n'), 200))];
        }

        /// <summary>The parts of two op-run states an undo or a redo of a rebase puts back: HEAD and its branch, the
        /// index tree, the worktree files' hashes, the branch and tag refs (with their upstreams) and the stashes.</summary>
        private static bool SameRebaseState(OpState a, OpState b)
        {
            static string Key(OpState state) => JsonSerializer.Serialize(new
            {
                state.Head,
                state.HeadRef,
                state.IndexTree,
                Worktree = state.Worktree.Select(file => $"{file.Path}:{file.Hash}"),
                Refs = state.Refs.Select(item => $"{item.Ref}:{item.Object}:{item.Upstream}"),
                state.Stashes,
                state.Operation,
            });
            return string.Equals(Key(a), Key(b), StringComparison.Ordinal);
        }

        /// <summary><c>-HistqOpRun</c>: the steps in order (<see cref="RunOpStepAsync"/>, <see cref="ReadOpStateAsync"/>),
        /// each write awaited until the tab is idle again, written to op-run.json with the steps done so far and the error
        /// when one fails (then thrown on).</summary>
        private async Task OpRunAsync(RepoLayoutView layout, string spec)
        {
            var result = new OpRunResult { Spec = DisplayText.RedactUrlCredentials(spec) };
            RepoTabSession session = layout.QaSession;
            OpStep? current = null;
            void OnFailed(WriteProblem problem)
            {
                if (current is not null)
                    current.Toast ??= ToastText(problem);
            }

            void OnSucceeded(string title, string? detail)
            {
                if (current is not null)
                    current.Success ??= title;
            }

            var tagsWatch = new OpTagsWatch();
            session.WriteFailed += OnFailed;
            session.OperationSucceeded += OnSucceeded;
            session.RemoteTagsListed += tagsWatch.OnListed;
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
                    current = new OpStep { Index = index, Step = DisplayText.RedactUrlCredentials(step.Text) };
                    result.Steps.Add(current);
                    var clock = Stopwatch.StartNew();
                    if (step.Kind == "state")
                    {
                        current.After = after;
                        current.State = await Task.Run(() => ReadOpStateAsync(runner, environment, root));
                        await RecordSelectionAsync(layout, current.State);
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
                        after = DisplayText.RedactUrlCredentials(step.Text);
                    }
                    else if (CoreKinds.Contains(step.Kind, StringComparer.Ordinal))
                    {
                        OpStep record = current;
                        string rebaseFolder = _paths!.RebaseFolder(root);
                        Task<bool> core = Task.Run(
                            () => RunCoreStepAsync(session, step, record, (runner, environment, root), rebaseFolder));
                        if (await Task.WhenAny(core, Task.Delay(StepLimit)) != core)
                        {
                            throw new TimeoutException(
                                $"{OpRunFlag}: '{step.Text}' did not end within {StepLimit.TotalMinutes} minutes");
                        }

                        current.Result = await core ? "ok" : "false";
                        if (ConflictToolKinds.Contains(step.Kind, StringComparer.Ordinal))
                        {
                            session.RefreshStatus();
                            await OpOperationShownAsync(session, (runner, environment, root), $"'{step.Text}'");
                        }

                        await OpIdleAsync(session, $"'{step.Text}'");
                        after = DisplayText.RedactUrlCredentials(step.Text);
                    }
                    else if (RemoteWriteKinds.Contains(step.Kind, StringComparer.Ordinal))
                    {
                        bool done = await RunRemoteWriteStepAsync(session, step, current, (runner, environment, root), tagsWatch);
                        current.Result = done ? "ok" : "false";
                        after = DisplayText.RedactUrlCredentials(step.Text);
                    }
                    else
                    {
                        bool done = await RunOpStepAsync(session, step, current, (runner, environment, root));
                        await OpIdleAsync(session, $"'{step.Text}'");
                        current.Result = done ? "ok" : "false";
                        after = DisplayText.RedactUrlCredentials(step.Text);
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
                // A step's text (in a parse or timeout message) may hold a URL with credentials.
                result.Error = DisplayText.RedactUrlCredentials(error.Message);
                Write("op-run.json", result);
                throw;
            }
            finally
            {
                session.WriteFailed -= OnFailed;
                session.OperationSucceeded -= OnSucceeded;
                session.RemoteTagsListed -= tagsWatch.OnListed;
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
                        + "remote-tags <remote>, bg-fetch [prune], pull <fastForward|fastForwardOnly|rebase> [autostash], "
                        + "pull-branch <branch> <fastForward|fastForwardOnly|rebase>, fetch-refspec <remote> <refspec>, "
                        + "prune-if-deleted <remote> <branch>, remote-add <name> <url>, remote-rename <name> <new>, "
                        + "remote-url <name> <url>, remote-remove <name>, set-upstream <branch> <upstream>, "
                        + "push-tag <remote> <tag>, delete-remote-tag <remote> <tag>, "
                        + "delete-remote-branch <remote> <branch>, delete-both <branch>, push-mirror <remote>, "
                        + "rename-remote-branch <remote> <name> <new>, worktree-add <branch|commit|new:<name>@<rev>> <path>, "
                        + "worktree-remove [force] <path>, worktree-prune, checkout-file <rev> <path>, "
                        + "apply-patch <file>, am <file>, submodule-list, submodule-update [init] [<path>], "
                        + "submodule-sync [<path>], "
                        + "submodule-add <path> <url>, submodule-remove [force] <path>, submodule-url <path> <url>, "
                        + "submodule-branch <path> <branch>, "
                        + "rebase-i <commit> [order=<i,j,...>] <pick|reword=<subject>|squash|fixup|drop|edit,...> "
                        + "or merge-tool <path> [<tool>]");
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
        /// A resolve step, as the conflict editor's take-a-side resolve: the conflicted file's side as git names it,
        /// read through <see cref="ConflictSource.StageAsync"/> (<c>ours</c> stage 2, <c>theirs</c> stage 3; in a rebase
        /// "ours" is the branch being rebased onto), then <see cref="GitOperations.ResolveAsync"/> on the tab's own
        /// operations (<see cref="RepoTabSession.QaOperationsAsync"/>; no session call exists for it yet) off the UI
        /// thread, so it is journaled and an undo or redo after it steps it; then the status is read again and the step
        /// waits until the session shows git's operation state. A refusal (git, a path below a link, a write) is false
        /// with <c>message</c>.
        /// </summary>
        private static async Task<bool> OpResolveAsync(
            RepoTabSession session, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, OpStep record)
        {
            string path = step.Args[0];
            int stage = step.Args[1] == "ours" ? 2 : 3;
            string? refused = await Task.Run(async () =>
            {
                try
                {
                    byte[] content = await ConflictSource.StageAsync(stage, path, git.Runner, git.Root, git.Env)
                        .ConfigureAwait(false);
                    GitOperations operations = await session.QaOperationsAsync().ConfigureAwait(false);
                    await operations.ResolveAsync(path, content).ConfigureAwait(false);
                    return null;
                }
                catch (Exception error) when (error is GitError or GitOperationError or UndoError or IOException
                                                  or UnauthorizedAccessException)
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

        /// <summary>The longest an op-run state waits for the graph to show git's HEAD before it reads the
        /// selection.</summary>
        private static readonly TimeSpan SelectionLimit = TimeSpan.FromSeconds(10);

        /// <summary>
        /// An op-run state's selection (phase 6.3, dropVanishedSelection): once the graph shows complete data with git's
        /// HEAD (<paramref name="state"/>'s), the WIP row exactly when git's status has changes (a stash save, a discard
        /// or a reset that cleans the tree without moving HEAD), and no vanished selection waits for its row (bounded by
        /// <see cref="SelectionLimit"/>; <c>selectionSettled</c> says which), two frames later, the selected row as
        /// <see cref="OpState.Selected"/> says it and whether the WIP row shows. UI thread.
        /// </summary>
        private static async Task RecordSelectionAsync(RepoLayoutView layout, OpState state)
        {
            GraphView graph = layout.QaGraph;
            var clock = Stopwatch.StartNew();
            bool settled = false;
            while (clock.Elapsed < SelectionLimit)
            {
                if (graph.Data is { Snapshot.IsComplete: true } data && !layout.QaSelectionPending
                    && string.Equals(data.Snapshot.Status?.Branch.Commit ?? data.Refs?.Head.Commit, state.Head,
                        StringComparison.Ordinal)
                    && (graph.RowOf(new GraphItem(GraphItemKind.Wip, "wip")) >= 0) == state.Dirty)
                {
                    settled = true;
                    break;
                }

                await Task.Delay(50);
            }

            await QaTabProbes.FramesAsync(2);
            state.SelectionSettled = settled;
            state.WipRow = graph.RowOf(new GraphItem(GraphItemKind.Wip, "wip")) >= 0;
            state.Selected = graph.SelectedItems.Count > 1
                ? "multiple"
                : graph.SelectedItem switch
                {
                    null => "none",
                    { Kind: GraphItemKind.Wip } => "wip",
                    { Kind: GraphItemKind.Commit } item => item.Id,
                    { Kind: GraphItemKind.Stash } item => "stash " + item.Id,
                    _ => "worktree",
                };
        }

        /// <summary>Waits until no write of the tab runs (its end's journal read included), no stash write's refresh
        /// is pending, no checkout shows as running (<see cref="RepoTabSession.CheckingOut"/>: until its refs are
        /// handed out) and no banner step runs (<see cref="RepoTabSession.RunningOperationStep"/>: until data read after
        /// it is handed out), checked again on each WritesChanged, HistoryChanged, OperationStateChanged and Loaded;
        /// throws after <see cref="StepLimit"/>.</summary>
        internal static async Task OpIdleAsync(RepoTabSession session, string what)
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
        /// the stash list, the operation in progress, the conflicted paths and the unmerged stages, read in the write
        /// lane (no write of the tab between them). Off the UI thread.</summary>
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
                // The working tree has changes (the WIP row's rule), as git's own status says it, with StatusReader's
                // flags (every untracked file, a submodule's inner changes left out).
                GitResult status = await Git(
                    ["--no-optional-locks", "status", "--porcelain", "-z", "--untracked-files=all",
                     "--ignore-submodules=dirty"]).ConfigureAwait(false);
                state.Dirty = status.Text.Length > 0;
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
                // "<mode> <blob> <stage>\t<path>", one record per stage.
                foreach (string entry in (await Git(["ls-files", "-u", "-z"]).ConfigureAwait(false)).Text
                    .Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    int tab = entry.IndexOf('\t', StringComparison.Ordinal);
                    string[] fields = tab < 0 ? [] : entry[..tab].Split(' ');
                    if (fields.Length != 3)
                        throw new InvalidOperationException($"{OpRunFlag}: ls-files -u gave an unreadable record");
                    state.Unmerged.Add(new OpStage
                    {
                        Mode = fields[0],
                        Blob = fields[1],
                        Stage = int.Parse(fields[2], System.Globalization.CultureInfo.InvariantCulture),
                        Path = entry[(tab + 1)..],
                    });
                }

                return state;
            });

        /// <summary>The op-run fetch steps' profile: with <c>-HistqSshKey</c> a QA profile whose ssh key is that file
        /// (fully qualified and existing, else the run fails; the key is never read here), else none.</summary>
        internal static Profile? FetchProfile(string? key)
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

        /// <summary>
        /// A core step (<see cref="CoreKinds"/>: pull, remote, worktree, checkout-file, patch, submodule and conflict
        /// tool steps) on
        /// the tab's own operations with its profile, account tokens and undo journal
        /// (<see cref="RepoTabSession.QaOperationsAsync"/>; no session call exists for these yet), Core taking
        /// the write lane. A pull-branch step pulls the branch from its upstream as the branch menu's Pull does: the
        /// upstream's short name, read when the step runs, cut at its first <c>/</c> into the remote and its branch;
        /// without one it is false with <c>message</c> "no upstream" and no call. Records HEAD and the local, remote,
        /// tag and stash refs before and after, the outcome (a pull's <see cref="GitOperations.PullOutcome"/>, a prune's
        /// "pruned" or "kept") and each typed failure (then false); a pull whose auto-stash git keeps on a stop
        /// (AutostashPending) is false too, a prune that keeps the ref true. A worktree, checkout-file or patch step
        /// (<see cref="TreeKinds"/>) also records the status before and after and the journal after, a worktree step the
        /// worktree list before and after, a checkout-file step its file's blob and hash. A submodule-list step only
        /// reads the submodules (<see cref="SubmoduleReader.ListAsync"/> in the tab's base environment); a submodule
        /// write step (<see cref="SubmoduleWriteKinds"/>, update recursive and add recursive with no branch, as the
        /// app's menus and Add dialog do) also records the submodules, <c>.gitmodules</c> and the repo's
        /// <c>submodule.*</c> config before and after, an update's skipped and failed submodules, and a remove whether
        /// the submodule's folder and its git folder exist before and after. A rebase-i step
        /// (<see cref="OpInteractiveRebaseAsync"/>, in <paramref name="rebaseFolder"/>) records its outcome (false for
        /// AutostashPending), a merge-tool step runs git's mergetool on its path; their typed failures (a
        /// <see cref="RebaseTodoError"/> too) are also their <c>message</c>. Any other exception fails the run. Off the
        /// UI thread.
        /// </summary>
        private static async Task<bool> RunCoreStepAsync(
            RepoTabSession session, OpStepSpec step, OpStep record,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string rebaseFolder)
        {
            string[] a = step.Args;
            if (step.Kind == "submodule-list")
            {
                record.Submodules = OpSubmodules(await SubmoduleReader.ListAsync(git.Runner, git.Root, git.Env)
                    .ConfigureAwait(false));
                return true;
            }

            (string Remote, string Branch)? upstream = null;
            if (step.Kind == "pull-branch")
            {
                upstream = await ReadUpstreamAsync(git, a[0]).ConfigureAwait(false);
                if (upstream is null)
                {
                    record.Message = "no upstream";
                    return false;
                }
            }

            GitOperations operations = await session.QaOperationsAsync().ConfigureAwait(false);
            record.RefsBefore = await ReadCoreRefsAsync(git).ConfigureAwait(false);
            bool remotes = RemoteKinds.Contains(step.Kind, StringComparer.Ordinal);
            if (remotes)
                record.RemotesBefore = await ReadRemotesAsync(git).ConfigureAwait(false);
            if (step.Kind == "set-upstream")
                record.UpstreamBefore = await ReadUpstreamRefAsync(git, a[0]).ConfigureAwait(false);
            if (step.Kind == "rename-remote-branch")
                record.RemoteRefs = await ReadRemoteRefsBeforeAsync(git, [a[0]]).ConfigureAwait(false);
            bool tree = TreeKinds.Contains(step.Kind, StringComparer.Ordinal);
            bool worktrees = WorktreeKinds.Contains(step.Kind, StringComparer.Ordinal);
            if (worktrees)
                record.WorktreesBefore = await ReadWorktreesAsync(git).ConfigureAwait(false);
            if (tree)
                record.StatusBefore = await ReadStatusAsync(git).ConfigureAwait(false);
            bool submodules = SubmoduleWriteKinds.Contains(step.Kind, StringComparer.Ordinal);
            (string Folder, string? Modules)? removal = null;
            if (submodules)
            {
                IReadOnlyList<Submodule> before = await SubmoduleReader.ListAsync(git.Runner, git.Root, git.Env)
                    .ConfigureAwait(false);
                record.SubmodulesBefore = OpSubmodules(before);
                record.GitmodulesBefore = await ReadGitmodulesAsync(git).ConfigureAwait(false);
                record.SubmoduleConfigBefore = await ReadSubmoduleConfigAsync(git).ConfigureAwait(false);
                if (step.Kind == "submodule-remove")
                {
                    removal = await OpRemovalFoldersAsync(git, OpSubmoduleRemovePath(step), before)
                        .ConfigureAwait(false);
                    record.FolderBefore = Directory.Exists(removal.Value.Folder);
                    record.ModulesBefore = removal.Value.Modules is { } modules ? Directory.Exists(modules) : null;
                }
            }

            bool done = true;
            try
            {
                switch (step.Kind)
                {
                    case "pull":
                        GitOperations.PullOutcome outcome = await operations
                            .PullAsync(OpPullMode(a[0])!.Value, autostash: a.Length == 2).ConfigureAwait(false);
                        record.Outcome = outcome.ToString();
                        done = outcome == GitOperations.PullOutcome.Done;
                        break;
                    case "pull-branch":
                        await operations.PullBranchAsync(a[0], upstream!.Value.Remote, upstream.Value.Branch,
                            OpPullMode(a[1])!.Value).ConfigureAwait(false);
                        break;
                    case "fetch-refspec":
                        await operations.FetchRefspecAsync(a[0], a[1]).ConfigureAwait(false);
                        break;
                    case "prune-if-deleted":
                        record.Outcome = await operations.PruneRemoteBranchIfDeletedAsync(a[0], a[1]).ConfigureAwait(false)
                            ? "pruned"
                            : "kept";
                        break;
                    case "remote-add":
                        await operations.AddRemoteAsync(a[0], OpRestAfterFirst(step)).ConfigureAwait(false);
                        break;
                    case "remote-rename":
                        await operations.RenameRemoteAsync(a[0], a[1]).ConfigureAwait(false);
                        break;
                    case "remote-url":
                        await operations.SetRemoteUrlAsync(a[0], OpRestAfterFirst(step)).ConfigureAwait(false);
                        break;
                    case "remote-remove":
                        await operations.RemoveRemoteAsync(a[0]).ConfigureAwait(false);
                        break;
                    case "rename-remote-branch":
                        await operations.RenameRemoteBranchAsync(a[1], a[2], a[0]).ConfigureAwait(false);
                        break;
                    case "set-upstream":
                        await operations.SetUpstreamAsync(a[0], a[1]).ConfigureAwait(false);
                        break;
                    case "worktree-add":
                        (GitOperations.WorktreeSource source, string? newBranch, record.Source) =
                            await OpWorktreeSourceAsync(git, step).ConfigureAwait(false);
                        await operations.AddWorktreeAsync(OpRestAfterFirst(step), source, newBranch).ConfigureAwait(false);
                        break;
                    case "worktree-remove":
                        bool force = a[0] == "force";
                        await operations.RemoveWorktreeAsync(force ? OpRestAfterFirst(step) : step.Path!, force)
                            .ConfigureAwait(false);
                        break;
                    case "worktree-prune":
                        await operations.PruneWorktreesAsync().ConfigureAwait(false);
                        break;
                    case "checkout-file":
                        await operations.CheckoutFilesAsync([OpRestAfterFirst(step)], a[0]).ConfigureAwait(false);
                        break;
                    case "apply-patch":
                        GitOperations.PatchApplyOutcome applied = await operations
                            .ApplyPatchToWorkingTreeAsync(await OpPatchBytesAsync(step).ConfigureAwait(false))
                            .ConfigureAwait(false);
                        record.Outcome = applied.ToString();
                        done = applied != GitOperations.PatchApplyOutcome.Conflicts;
                        break;
                    case "am":
                        byte[] mailbox = await OpPatchBytesAsync(step).ConfigureAwait(false);
                        int mails = PatchFile.MailCount(mailbox);
                        record.Mails = mails;
                        if (!PatchFile.IsMailbox(mailbox))
                        {
                            record.Message = "not a mailbox";
                            done = false;
                            break;
                        }

                        await operations.ApplyMailboxAsync(mailbox, mails).ConfigureAwait(false);
                        break;
                    case "submodule-update":
                        (bool initialize, string? only) = OpSubmoduleUpdateArgs(step);
                        record.Skipped = OpSkipped(await operations
                            .UpdateSubmodulesAsync(only is null ? [] : [only], initialize, recursive: true)
                            .ConfigureAwait(false));
                        break;
                    case "submodule-sync":
                        await operations.SyncSubmodulesAsync(step.Path is null ? [] : [step.Path])
                            .ConfigureAwait(false);
                        break;
                    case "submodule-add":
                        await operations.AddSubmoduleAsync(OpRestAfterFirst(step), a[0], branch: null, recursive: true)
                            .ConfigureAwait(false);
                        break;
                    case "submodule-remove":
                        await operations.RemoveSubmoduleAsync(OpSubmoduleRemovePath(step), force: a[0] == "force")
                            .ConfigureAwait(false);
                        break;
                    case "submodule-url":
                        await operations.SetSubmoduleUrlAsync(a[0], OpRestAfterFirst(step)).ConfigureAwait(false);
                        break;
                    case "submodule-branch":
                        await operations.SetSubmoduleBranchAsync(a[0], a[1]).ConfigureAwait(false);
                        break;
                    case "rebase-i":
                        GitOperations.RebaseOutcome rebased = await OpInteractiveRebaseAsync(
                            operations, step, git, rebaseFolder).ConfigureAwait(false);
                        record.Outcome = rebased.ToString();
                        done = rebased == GitOperations.RebaseOutcome.Done;
                        break;
                    case "merge-tool":
                        await operations.RunMergeToolAsync(a[0], a.Length == 2 ? a[1] : null).ConfigureAwait(false);
                        break;
                    default:
                        throw new ArgumentException($"{OpRunFlag}: unknown core step '{step.Text}'");
                }
            }
            catch (Exception error) when (error is GitError or GitOperationError or NetworkTokenWithheld
                                              or PatchFile.InputError or UndoError or SubmoduleOperationError
                                              or SubmoduleUpdateFailure or RebaseTodoError)
            {
                done = false;
                record.Errors = FetchErrors(error);
                if (ConflictToolKinds.Contains(step.Kind, StringComparer.Ordinal))
                    record.Message = error.Message;
                if (error is SubmoduleUpdateFailure failure)
                {
                    record.SubmoduleFailures =
                    [
                        .. failure.Failures.Select(entry => new OpSubmoduleFailure
                        {
                            Path = DisplayText.Sanitize(entry.Path, 500),
                            Message = DisplayText.Sanitize(DisplayText.RedactUrlCredentials(entry.Message), 500),
                        }),
                    ];
                    record.Skipped = OpSkipped(failure.Skipped);
                }
            }

            record.RefsAfter = await ReadCoreRefsAsync(git).ConfigureAwait(false);
            if (remotes)
                record.RemotesAfter = await ReadRemotesAsync(git).ConfigureAwait(false);
            if (step.Kind == "set-upstream")
                record.UpstreamAfter = await ReadUpstreamRefAsync(git, a[0]).ConfigureAwait(false);
            if (record.RemoteRefs is { } listed)
                await ReadRemoteRefsAfterAsync(git, listed, [a[0]]).ConfigureAwait(false);
            if (worktrees)
                record.WorktreesAfter = await ReadWorktreesAsync(git).ConfigureAwait(false);
            if (submodules)
            {
                record.SubmodulesAfter = OpSubmodules(await SubmoduleReader.ListAsync(git.Runner, git.Root, git.Env)
                    .ConfigureAwait(false));
                record.GitmodulesAfter = await ReadGitmodulesAsync(git).ConfigureAwait(false);
                record.SubmoduleConfigAfter = await ReadSubmoduleConfigAsync(git).ConfigureAwait(false);
            }

            if (removal is { } removed)
            {
                record.FolderAfter = Directory.Exists(removed.Folder);
                record.ModulesAfter = removed.Modules is { } modules ? Directory.Exists(modules) : null;
            }

            if (tree)
            {
                record.StatusAfter = await ReadStatusAsync(git).ConfigureAwait(false);
                (record.Journal, record.JournalError) = ReadJournal(operations);
            }

            if (step.Kind == "checkout-file")
                await ReadCheckedOutFileAsync(git, a[0], OpRestAfterFirst(step), record).ConfigureAwait(false);
            return done;
        }

        /// <summary>
        /// A rebase-i step, as "Interactive Rebase from Here" on the commit (<see cref="OpCommitOfAsync"/>) with the
        /// todo edited as the step says (<see cref="OpRebaseArgs"/>): the rows are the commit and every commit after it
        /// on the first-parent line, oldest first (<see cref="RebaseTodo.FromCommitAsync"/>), put in the order given,
        /// then the i-th action set on the i-th row; a reword's subject is its new message, and a group with squash
        /// rows gets <see cref="RebaseTodo.DefaultSquashMessage"/> of its kept row's message and the squash rows'
        /// (fixups left out), as Squash N Commits does. A count that does not fit the rows fails the run. The rebase
        /// folder is recreated empty only when no operation is in progress (else
        /// <see cref="GitOperations.InteractiveRebaseAsync"/> refuses it and a stopped rebase still needs its message
        /// files), as the Mac's RepoSession does (6514-6523).
        /// </summary>
        private static async Task<GitOperations.RebaseOutcome> OpInteractiveRebaseAsync(
            GitOperations operations, OpStepSpec step,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string folder)
        {
            (int[]? order, (RebaseTodo.Action Action, string? Subject)[] actions) = OpRebaseArgs(step.Args)!.Value;
            string commit = await OpCommitOfAsync(git, step.Args[0], step).ConfigureAwait(false);
            RebaseTodo todo = await RebaseTodo.FromCommitAsync(commit, git.Runner, git.Root, git.Env)
                .ConfigureAwait(false);
            List<RebaseTodo.Item> rows = [.. todo.Items];
            if (order is not null)
            {
                if (!order.Order().SequenceEqual(Enumerable.Range(0, rows.Count)))
                {
                    throw new ArgumentException(
                        $"{OpRunFlag}: '{step.Text}': order= must list each position 0 to {rows.Count - 1} once");
                }

                rows = [.. order.Select(position => rows[position])];
            }

            if (actions.Length != rows.Count)
            {
                throw new ArgumentException(
                    $"{OpRunFlag}: '{step.Text}': {actions.Length} actions for {rows.Count} rows");
            }

            int kept = -1;
            List<string> folded = [];
            for (int i = 0; i < rows.Count; i++)
            {
                (RebaseTodo.Action action, string? subject) = actions[i];
                rows[i] = rows[i] with { Action = action, NewMessage = subject };
                if (action is RebaseTodo.Action.Pick or RebaseTodo.Action.Reword or RebaseTodo.Action.Edit)
                {
                    kept = i;
                    folded = [subject ?? rows[i].Message];
                }
                else if (action == RebaseTodo.Action.Squash && kept >= 0)
                {
                    folded.Add(rows[i].Message);
                    rows[kept] = rows[kept] with { NewMessage = RebaseTodo.DefaultSquashMessage(folded) };
                }
            }

            todo.Items = rows;
            if (!(await RepoState.ReadAsync(git.Runner, git.Root, git.Env).ConfigureAwait(false)).IsOperationInProgress)
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
                Directory.CreateDirectory(folder);
            }

            return await operations.InteractiveRebaseAsync(todo, folder).ConfigureAwait(false);
        }

        /// <summary>
        /// A worktree-add step's source: <c>new:&lt;name&gt;@&lt;rev&gt;</c> is a new branch <c>&lt;name&gt;</c> started at
        /// the revision's commit; else an existing local branch (<c>refs/heads/&lt;x&gt;</c>), else any revision (a tag,
        /// <c>HEAD~1</c>, a hash) detached at its commit. A revision is resolved to its commit id here
        /// (<see cref="OpCommitOfAsync"/>; throws when it names none), since <see cref="GitOperations.WorktreeSource.Commit"/>
        /// takes an object id only. With the source as the JSON's <c>source</c>: <c>branch:&lt;x&gt;</c>,
        /// <c>commit:&lt;id&gt;</c> or <c>new:&lt;name&gt;@&lt;id&gt;</c>.
        /// </summary>
        private static async Task<(GitOperations.WorktreeSource Source, string? NewBranch, string Shown)> OpWorktreeSourceAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, OpStepSpec step)
        {
            string text = step.Args[0];
            if (text.StartsWith("new:", StringComparison.Ordinal))
            {
                (string name, string revision) = OpNewWorktreeBranch(text)!.Value;
                string start = await OpCommitOfAsync(git, revision, step).ConfigureAwait(false);
                return (new GitOperations.WorktreeSource.Commit(start), name, $"new:{name}@{start}");
            }

            if (await OpRefExistsAsync(git, "refs/heads/" + text).ConfigureAwait(false))
                return (new GitOperations.WorktreeSource.Branch(text), null, "branch:" + text);
            string id = await OpCommitOfAsync(git, text, step).ConfigureAwait(false);
            return (new GitOperations.WorktreeSource.Commit(id), null, "commit:" + id);
        }

        /// <summary>An apply-patch or am step's file (the rest of the step): a fully qualified path (else the run
        /// fails), read whole; one larger than <see cref="PatchFile.MaxBytes"/> is refused unread
        /// (<see cref="PatchFile.InputError"/>, the step false). A file that cannot be read fails the run.</summary>
        private static async Task<byte[]> OpPatchBytesAsync(OpStepSpec step)
        {
            string file = step.Path!;
            if (!Path.IsPathFullyQualified(file))
                throw new ArgumentException($"{OpRunFlag}: '{step.Text}': the patch file must be a full path");
            if (new FileInfo(file).Length > PatchFile.MaxBytes)
                throw new PatchFile.InputError(PatchFile.InputErrorKind.TooLarge);
            return await File.ReadAllBytesAsync(file).ConfigureAwait(false);
        }

        /// <summary>A submodule-update step's <c>[init] [&lt;path&gt;]</c>: whether to initialize first and the one
        /// path (the rest of the step after <c>init</c>); null for every submodule.</summary>
        private static (bool Initialize, string? Path) OpSubmoduleUpdateArgs(OpStepSpec step)
        {
            if (step.Args.Length == 0)
                return (false, null);
            if (step.Args[0] != "init")
                return (false, step.Path);
            return (true, step.Args.Length == 1 ? null : OpRestAfterFirst(step));
        }

        /// <summary>A submodule-remove step's path: the rest of the step after <c>force</c>, else the whole
        /// rest.</summary>
        private static string OpSubmoduleRemovePath(OpStepSpec step) =>
            step.Args[0] == "force" ? OpRestAfterFirst(step) : step.Path!;

        /// <summary>
        /// A submodule-remove step's folders: the submodule's worktree folder and its git folder
        /// (<see cref="GitOperations.ModulesFolder"/> of its name in <paramref name="listed"/>, below the folder git
        /// keeps <c>modules</c> in, <c>rev-parse --git-path modules</c>); no git folder when the path is not listed or
        /// its name is refused.
        /// </summary>
        private static async Task<(string Folder, string? Modules)> OpRemovalFoldersAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string path,
            IReadOnlyList<Submodule> listed)
        {
            string folder = Path.Combine(git.Root, path.Replace('/', Path.DirectorySeparatorChar));
            Submodule? submodule =
                listed.FirstOrDefault(entry => string.Equals(entry.Path, path, StringComparison.Ordinal));
            if (submodule is null)
                return (folder, null);
            GitResult result = await git.Runner.RunAsync(
                ["rev-parse", "--path-format=absolute", "--git-path", "modules"], git.Root, git.Env, null,
                timeout: WatchLimit).ConfigureAwait(false);
            string modules = Path.GetFullPath(result.Text.TrimEnd('\n', '\r'));
            string? gitDir = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(modules));
            if (gitDir is null)
                return (folder, null);
            try
            {
                return (folder, GitOperations.ModulesFolder(submodule.Name, gitDir));
            }
            catch (SubmoduleOperationError)
            {
                return (folder, null);
            }
        }

        /// <summary>The submodules as <see cref="SubmoduleReader.ListAsync"/> lists them, for the JSON (names, paths,
        /// URLs and branches sanitized, URL credentials removed).</summary>
        private static List<OpSubmodule> OpSubmodules(IReadOnlyList<Submodule> listed) =>
        [
            .. listed.Select(submodule => new OpSubmodule
            {
                Path = DisplayText.Sanitize(submodule.Path, 500),
                Name = DisplayText.Sanitize(submodule.Name, 500),
                Url = submodule.Url is null
                    ? null
                    : DisplayText.Sanitize(DisplayText.RedactUrlCredentials(submodule.Url), 500),
                Branch = submodule.Branch is null ? null : DisplayText.Sanitize(submodule.Branch, 200),
                State = submodule.State.GetType().Name,
                Recorded = submodule.RecordedCommit,
                Head = (submodule.State as SubmoduleState.CheckedOut)?.Head,
                HeadBranch = (submodule.State as SubmoduleState.CheckedOut)?.Branch is { } branch
                    ? DisplayText.Sanitize(branch, 200)
                    : null,
                Changes = submodule.ChangeCount,
                Moved = submodule.IsMoved,
            }),
        ];

        /// <summary>The submodules an update skipped for their update mode, for the JSON (paths and modes
        /// sanitized).</summary>
        private static List<OpSkippedSubmodule> OpSkipped(IReadOnlyList<SkippedSubmodule> skipped) =>
        [
            .. skipped.Select(entry => new OpSkippedSubmodule
            {
                Path = DisplayText.Sanitize(entry.Path, 500),
                Mode = DisplayText.Sanitize(entry.Mode, 200),
            }),
        ];

        /// <summary><c>.gitmodules</c>'s entries (<c>config -z --file .gitmodules --list</c>, each
        /// <c>key=value</c>, URL credentials removed, sanitized), in file order; null when the file is not
        /// there.</summary>
        private static async Task<List<string>?> ReadGitmodulesAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git) =>
            File.Exists(Path.Combine(git.Root, ".gitmodules"))
                ? await ReadConfigEntriesAsync(git, ["config", "-z", "--file", ".gitmodules", "--list"])
                    .ConfigureAwait(false)
                : null;

        /// <summary>The repo's own <c>submodule.*</c> config entries (<c>config -z --local --get-regexp</c>, each
        /// <c>key=value</c>, URL credentials removed, sanitized); empty when there are none.</summary>
        private static Task<List<string>> ReadSubmoduleConfigAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git) =>
            ReadConfigEntriesAsync(git, ["config", "-z", "--local", "--get-regexp", "^submodule\\."]);

        /// <summary>The entries a <c>config -z</c> listing prints (<c>key</c>, newline, <c>value</c>, NUL), each as
        /// <c>key=value</c>, URL credentials removed, sanitized; exit 1 (no entry) is an empty list.</summary>
        private static async Task<List<string>> ReadConfigEntriesAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string[] args)
        {
            GitResult result = await git.Runner.RunAsync(
                args, git.Root, git.Env, null, timeout: WatchLimit, allowedExitCodes: [0, 1]).ConfigureAwait(false);
            return
            [
                .. result.Text.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry =>
                {
                    int newline = entry.IndexOf('\n', StringComparison.Ordinal);
                    string line = newline < 0 ? entry : entry[..newline] + "=" + entry[(newline + 1)..];
                    return DisplayText.Sanitize(DisplayText.RedactUrlCredentials(line), 500);
                }),
            ];
        }

        /// <summary>The worktrees as the app lists them (<see cref="StashWorktreeReader.WorktreesAsync"/>: <c>worktree
        /// list --porcelain -z</c>, native paths, the main one first).</summary>
        internal static async Task<List<OpWorktree>> ReadWorktreesAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            WorktreeList listed = await StashWorktreeReader.WorktreesAsync(git.Runner, git.Root, git.Env)
                .ConfigureAwait(false);
            return
            [
                .. listed.Select(worktree => new OpWorktree
                {
                    Path = DisplayText.Sanitize(worktree.Path, 500),
                    Head = worktree.Head,
                    Branch = worktree.Branch is null ? null : DisplayText.Sanitize(worktree.Branch, 200),
                    Detached = worktree.IsDetached,
                    Main = worktree.IsMain,
                    Prunable = worktree.PrunableReason is null ? null : DisplayText.Sanitize(worktree.PrunableReason, 200),
                }),
            ];
        }

        /// <summary>The tab's worktree's status lines (<c>status --porcelain=v1 --untracked-files=all</c>, sanitized,
        /// without optional locks: the read never rewrites the index), in git's order.</summary>
        private static async Task<List<string>> ReadStatusAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            GitResult result = await git.Runner.RunAsync(
                ["--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=all"], git.Root, git.Env, null,
                timeout: WatchLimit)
                .ConfigureAwait(false);
            return
            [
                .. result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => DisplayText.Sanitize(line.TrimEnd('\r'), 500))
                    .Where(line => line.Length > 0),
            ];
        }

        /// <summary>The journal the step wrote to (<see cref="GitOperations.Journal"/>, the tab's): its undo and redo
        /// entries' kinds and titles, oldest first (the last of each is the one Undo or Redo steps); none with
        /// <c>journalError</c> when there is no journal or it cannot be read.</summary>
        internal static (OpJournal? Journal, string? Error) ReadJournal(GitOperations operations)
        {
            if (operations.Journal is not { } journal)
                return (null, "no journal");
            try
            {
                UndoJournal.State state = journal.Load();
                return (new OpJournal
                {
                    Undo = [.. state.Undo.Select(OpJournalEntryOf)],
                    Redo = [.. state.Redo.Select(OpJournalEntryOf)],
                }, null);
            }
            catch (UndoError error)
            {
                return (null, error.Kind.ToString());
            }
        }

        private static OpJournalEntry OpJournalEntryOf(UndoJournal.Entry entry) =>
            new() { Kind = entry.Kind.ToString(), Title = DisplayText.Sanitize(entry.Title, 200) };

        /// <summary>A checkout-file step's file after it: <c>fileBlob</c> (<c>rev-parse &lt;rev&gt;:&lt;path&gt;</c>, the
        /// path with <c>/</c>; none when the revision has no such file), <c>fileHash</c> (<c>hash-object</c> of the file
        /// on disk, with the repo's filters; none when it is not there) and <c>fileMatches</c> (both there and
        /// equal).</summary>
        private static async Task ReadCheckedOutFileAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string revision, string path,
            OpStep record)
        {
            GitResult blob = await git.Runner.RunAsync(
                ["rev-parse", "-q", "--verify", "--end-of-options", revision + ":" + path.Replace('\\', '/')], git.Root,
                git.Env, null, timeout: WatchLimit, allowedExitCodes: [0, 1, 128]).ConfigureAwait(false);
            GitResult hash = await git.Runner.RunAsync(
                ["hash-object", "--", path], git.Root, git.Env, null, timeout: WatchLimit, allowedExitCodes: [0, 128])
                .ConfigureAwait(false);
            record.FileBlob = blob.ExitCode == 0 ? blob.Text.Trim() : null;
            record.FileHash = hash.ExitCode == 0 ? hash.Text.Trim() : null;
            record.FileMatches = record.FileBlob is not null && record.FileBlob == record.FileHash;
        }

        /// <summary>
        /// A remote menus step (<see cref="RemoteWriteKinds"/>) through the session's own network write, as the menu
        /// calls it once confirmed, awaited (at most <see cref="StepLimit"/>), then until the tab is idle. A delete-both
        /// step takes the remote and its branch from the local branch's upstream (<see cref="ReadUpstreamAsync"/>); false
        /// with <c>message</c> "no upstream" and no call without one. Records the local refs and the remote's refs
        /// (<c>ls-remote</c>; for push-mirror <c>origin</c>'s too) before and after, the typed failure the session
        /// raised (<see cref="RepoTabSession.QaOperationFailed"/>), and for a step that lists its remote's tags again
        /// (<see cref="TagsRelistKinds"/>) the remote-tags generations, the listings seen (<paramref name="tags"/>) and
        /// whether the listing after the call landed within <see cref="RelistLimit"/>. UI thread (the session's calls and
        /// its remote-tags state live there).
        /// </summary>
        private static async Task<bool> RunRemoteWriteStepAsync(
            RepoTabSession session, OpStepSpec step, OpStep record,
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, OpTagsWatch tags)
        {
            string[] a = step.Args;
            string remote;
            Func<Task<bool>> call;
            switch (step.Kind)
            {
                case "push-tag":
                    remote = a[0];
                    call = () => session.PushTagAsync(a[0], a[1]);
                    break;
                case "delete-remote-tag":
                    remote = a[0];
                    call = () => session.DeleteRemoteTagAsync(a[0], a[1]);
                    break;
                case "delete-remote-branch":
                    remote = a[0];
                    call = () => session.DeleteRemoteBranchAsync(a[0], a[1]);
                    break;
                case "delete-both":
                    if (await ReadUpstreamAsync(git, a[0]) is not { } upstream)
                    {
                        record.Message = "no upstream";
                        return false;
                    }

                    remote = upstream.Remote;
                    call = () => session.DeleteBranchAndRemoteAsync(a[0], upstream.Remote, upstream.Branch);
                    break;
                case "push-mirror":
                    remote = a[0];
                    call = () => session.PushMirrorAsync(a[0]);
                    break;
                default:
                    throw new ArgumentException($"{OpRunFlag}: unknown remote step '{step.Text}'");
            }

            string[] listedRemotes = step.Kind == "push-mirror" && remote != "origin" ? [remote, "origin"] : [remote];
            record.RemoteRefs = await ReadRemoteRefsBeforeAsync(git, listedRemotes);
            record.RefsBefore = await ReadCoreRefsAsync(git);
            bool relists = TagsRelistKinds.Contains(step.Kind, StringComparer.Ordinal);
            int generationBefore = session.RemoteTagsGenerationOf(remote);
            if (relists)
            {
                record.TagsGenerationBefore = generationBefore;
                record.TagsListed = [];
                record.GuardOk = true;
                tags.Step = record;
            }

            void OnOperationFailed(string _, Exception error) => (record.Errors ??= []).AddRange(FetchErrors(error));
            session.QaOperationFailed += OnOperationFailed;
            bool done;
            try
            {
                Task<bool> write = call();
                if (await Task.WhenAny(write, Task.Delay(StepLimit)) != write)
                {
                    throw new TimeoutException(
                        $"{OpRunFlag}: '{step.Text}' did not end within {StepLimit.TotalMinutes} minutes");
                }

                done = await write;
                await OpIdleAsync(session, $"'{step.Text}'");
                if (relists)
                {
                    // The call lists the remote's tags again only once it went through (fire and forget: it lands
                    // after the call returned, with a generation newer than the one before the call).
                    record.TagsRelisted = done && await tags.LandedAsync(remote, generationBefore, RelistLimit);
                    record.TagsGenerationAfter = session.RemoteTagsGenerationOf(remote);
                }
            }
            finally
            {
                session.QaOperationFailed -= OnOperationFailed;
                tags.Step = null;
            }

            record.RefsAfter = await ReadCoreRefsAsync(git);
            await ReadRemoteRefsAfterAsync(git, record.RemoteRefs, listedRemotes);
            return done;
        }

        /// <summary>Each of <paramref name="remotes"/>'s refs before a step (<see cref="ReadRemoteRefsAsync"/>).</summary>
        private static async Task<List<OpRemoteRefs>> ReadRemoteRefsBeforeAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string[] remotes)
        {
            List<OpRemoteRefs> listed = [];
            foreach (string remote in remotes)
            {
                (List<OpRef>? refs, string? error) = await ReadRemoteRefsAsync(git, remote).ConfigureAwait(false);
                listed.Add(new OpRemoteRefs
                {
                    Remote = DisplayText.Sanitize(remote, 200), Before = refs, BeforeError = error,
                });
            }

            return listed;
        }

        /// <summary>Each of <paramref name="remotes"/>'s refs after a step, into <paramref name="listed"/> (same
        /// order).</summary>
        private static async Task ReadRemoteRefsAfterAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, List<OpRemoteRefs> listed,
            string[] remotes)
        {
            for (int i = 0; i < remotes.Length && i < listed.Count; i++)
                (listed[i].After, listed[i].AfterError) = await ReadRemoteRefsAsync(git, remotes[i]).ConfigureAwait(false);
        }

        /// <summary><paramref name="remote"/>'s refs (<c>ls-remote --refs</c>: no peeled lines, no HEAD) with their
        /// objects, in git's order, in the tab's base environment with <see cref="NetLimit"/>; null with git's message
        /// (URL credentials removed, sanitized) when the listing fails.</summary>
        private static async Task<(List<OpRef>? Refs, string? Error)> ReadRemoteRefsAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string remote)
        {
            try
            {
                GitResult result = await git.Runner.RunAsync(
                    ["ls-remote", "--refs", "--end-of-options", remote], git.Root, git.Env, null, timeout: NetLimit)
                    .ConfigureAwait(false);
                return (
                [
                    .. result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(line => line.Split('\t'))
                        .Where(fields => fields.Length == 2)
                        .Select(fields => new OpRef { Ref = fields[1], Object = fields[0] }),
                ], null);
            }
            catch (GitError error)
            {
                return (null, DisplayText.Sanitize(DisplayText.RedactUrlCredentials(error.Message), 500));
            }
        }

        /// <summary>
        /// <see cref="RepoTabSession.RemoteTagsListed"/> over a whole <c>-HistqOpRun</c>: the newest generation that
        /// landed for each remote, and the listings seen during the tag step running (<see cref="Step"/>), whose
        /// <c>guardOk</c> turns false when a listing lands with a generation lower than one already landed for its
        /// remote. UI thread.
        /// </summary>
        private sealed class OpTagsWatch
        {
            private readonly Dictionary<string, int> _newestLanded = new(StringComparer.Ordinal);
            private readonly List<(string Remote, int Generation, bool Landed)> _seen = [];

            /// <summary>The tag step whose listings are recorded now; null between them.</summary>
            internal OpStep? Step { get; set; }

            internal void OnListed(string remote, int generation, bool landed)
            {
                bool older = landed && _newestLanded.TryGetValue(remote, out int newest) && generation < newest;
                if (landed && !older)
                    _newestLanded[remote] = generation;
                _seen.Add((remote, generation, landed));
                if (Step is not { } step)
                    return;
                (step.TagsListed ??= []).Add(new OpTagsListing
                {
                    Remote = DisplayText.Sanitize(remote, 200), Generation = generation, Landed = landed,
                });
                if (older)
                    step.GuardOk = false;
            }

            /// <summary>Waits (at most <paramref name="limit"/>) until a listing of <paramref name="remote"/> newer than
            /// <paramref name="generation"/> has landed; false on the timeout.</summary>
            internal async Task<bool> LandedAsync(string remote, int generation, TimeSpan limit)
            {
                var since = Stopwatch.StartNew();
                while (!_seen.Any(entry => entry.Landed && entry.Generation > generation
                                           && string.Equals(entry.Remote, remote, StringComparison.Ordinal)))
                {
                    if (since.Elapsed > limit)
                        return false;
                    await Task.Delay(25);
                }

                return true;
            }
        }

        /// <summary>The local <paramref name="branch"/>'s upstream as the remote and its branch, from the upstream's short
        /// name (<c>origin/feature</c>) cut at its first <c>/</c>, as the graph's refs name a remote branch's remote; null
        /// without an upstream, or for one that is a local branch.</summary>
        private static async Task<(string Remote, string Branch)?> ReadUpstreamAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string branch)
        {
            string reference = "refs/heads/" + branch;
            GitResult result = await git.Runner.RunAsync(
                ["for-each-ref", "--format=%(refname)%00%(upstream:short)", reference], git.Root, git.Env, null,
                timeout: WatchLimit).ConfigureAwait(false);
            // The pattern also matches the branches below it (refs/heads/<branch>/x): only the exact ref counts.
            foreach (string line in result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string[] fields = line.Split('\0');
                if (fields[0] != reference || fields.Length < 2)
                    continue;
                int slash = fields[1].IndexOf('/', StringComparison.Ordinal);
                return slash > 0 && slash < fields[1].Length - 1 ? (fields[1][..slash], fields[1][(slash + 1)..]) : null;
            }

            return null;
        }

        /// <summary>A remote-add or remote-url step's URL: the rest of the step after its first argument (the name),
        /// whatever it holds (spaces, a drive colon).</summary>
        private static string OpRestAfterFirst(OpStepSpec step)
        {
            string rest = step.Path!;
            return rest[(rest.IndexOf(' ', StringComparison.Ordinal) + 1)..].TrimStart();
        }

        /// <summary>The local <paramref name="branch"/>'s upstream as a full ref (<c>refs/remotes/origin/main</c>), none
        /// without one (<c>for-each-ref</c>, the exact ref only).</summary>
        private static async Task<string?> ReadUpstreamRefAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string branch)
        {
            string reference = "refs/heads/" + branch;
            GitResult result = await git.Runner.RunAsync(
                ["for-each-ref", "--format=%(refname)%00%(upstream)", reference], git.Root, git.Env, null,
                timeout: WatchLimit).ConfigureAwait(false);
            foreach (string line in result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string[] fields = line.Split('\0');
                if (fields[0] == reference)
                    return fields.Length > 1 && fields[1].Length > 0 ? fields[1] : null;
            }

            return null;
        }

        /// <summary>The remotes as <c>git remote -v</c> lists them: each <c>name</c>, <c>url</c> (URL credentials removed,
        /// sanitized) and <c>direction</c> (fetch, push), in git's order.</summary>
        private static async Task<List<OpRemote>> ReadRemotesAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            GitResult result = await git.Runner.RunAsync(
                ["remote", "-v"], git.Root, git.Env, null, timeout: WatchLimit).ConfigureAwait(false);
            List<OpRemote> remotes = [];
            foreach (string line in result.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int tab = line.IndexOf('\t', StringComparison.Ordinal);
                if (tab <= 0)
                    continue;
                string rest = line[(tab + 1)..];
                int open = rest.LastIndexOf(" (", StringComparison.Ordinal);
                int close = open < 0 ? -1 : rest.IndexOf(')', open);
                remotes.Add(new OpRemote
                {
                    Name = DisplayText.Sanitize(line[..tab], 200),
                    Url = DisplayText.Sanitize(DisplayText.RedactUrlCredentials(open < 0 ? rest : rest[..open]), 500),
                    Direction = close < 0 ? null : rest[(open + 2)..close],
                });
            }

            return remotes;
        }

        /// <summary>A pull step's refs: HEAD's commit as the ref <c>HEAD</c> (no object when unborn), then the local
        /// branches, remote-tracking branches, tags and stash (<see cref="ReadRefsAsync"/>).</summary>
        private static async Task<List<OpRef>> ReadCoreRefsAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git)
        {
            GitResult head = await git.Runner.RunAsync(
                ["rev-parse", "--verify", "-q", "HEAD"], git.Root, git.Env, null, timeout: WatchLimit,
                allowedExitCodes: [0, 1]).ConfigureAwait(false);
            List<OpRef> refs = [new OpRef { Ref = "HEAD", Object = head.ExitCode == 0 ? head.Text.Trim() : null }];
            refs.AddRange(await ReadRefsAsync(git, ["refs/heads", "refs/remotes", "refs/tags", "refs/stash"])
                .ConfigureAwait(false));
            return refs;
        }

        /// <summary>The remote-tracking branches and tags with their objects (<c>for-each-ref refs/remotes
        /// refs/tags</c>), in git's order.</summary>
        private static Task<List<OpRef>> ReadFetchRefsAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git) =>
            ReadRefsAsync(git, ["refs/remotes", "refs/tags"]);

        /// <summary>The refs under <paramref name="patterns"/> with their objects (<c>for-each-ref</c>), in git's
        /// order.</summary>
        private static async Task<List<OpRef>> ReadRefsAsync(
            (GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root) git, string[] patterns)
        {
            GitResult result = await git.Runner.RunAsync(
                ["for-each-ref", "--format=%(refname)%00%(objectname)", .. patterns], git.Root, git.Env,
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
                case PatchFile.InputError input:
                    described.Kind = input.Kind.ToString();
                    break;
                case UndoError undo:
                    described.Kind = undo.Kind.ToString();
                    break;
                case SubmoduleOperationError submodule:
                    described.Kind = submodule.Kind.ToString();
                    break;
                case RebaseTodoError todo:
                    described.Kind = todo.Kind.ToString();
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

        private enum ConflictStepKind
        {
            Tick,
            Untick,
            TickAll,
            State,
            Edit,
            Save,
            Chunks,
            Take,
            Keep,
            Delete,
            MergeTool,
            Leave,
        }

        /// <summary>One <c>-HistqConflictRun</c> step: its text, its kind, the side (A when not given; take's side), a
        /// tick's conflict index or an edit's region index (-1 for the others), an edit's box text, and mergetool's tool
        /// or leave's answer.</summary>
        private sealed record ConflictStepSpec(
            string Text, ConflictStepKind Kind, ThreeWayMerge.Side Side, int Conflict, string? EditText = null,
            string? Arg = null);

        /// <summary>rebase-run.json (<see cref="RebaseRunAsync"/>).</summary>
        private sealed class RebaseRunResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public string? Spec { get; set; }
            public string? Base { get; set; }
            public string? Upstream { get; set; }
            public bool SkeletonAtOpen { get; set; }
            public int? SkeletonFrame { get; set; }
            public double? SheetSkeletonMs { get; set; }
            public double? ListMs { get; set; }
            public List<RebaseRunRow> Rows { get; set; } = [];
            public List<RebaseRunRow> Arranged { get; set; } = [];
            public List<string> ExpectedSubjects { get; set; } = [];
            public string? Problem { get; set; }
            public bool Done { get; set; }
            public string? Outcome { get; set; }
            public double? StartToRefreshMs { get; set; }
            public bool BannerShown { get; set; }
            public string? BannerTitle { get; set; }
            public string? Operation { get; set; }
            public List<string> Subjects { get; set; } = [];
            public string? JournalTitle { get; set; }
            public bool UndoDone { get; set; }
            public bool UndoRestored { get; set; }
            public bool RedoDone { get; set; }
            public bool RedoRestored { get; set; }
            public bool RebaseFolderLeft { get; set; }
            public List<string> Toasts { get; set; } = [];
        }

        /// <summary>activity-log.json (<c>-HistqOpenActivityLog</c>).</summary>
        private sealed class ActivityLogResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public bool ModalShown { get; set; }
            public int? RowsAtOpen { get; set; }
            public int? SessionEntries { get; set; }
            public List<ActivityLogRow> Entries { get; set; } = [];
        }

        /// <summary>An Activity log row in activity-log.json: its title, outcome (success, warning, failure), detail and
        /// a failure's message, as stored (redacted), sanitized.</summary>
        private sealed class ActivityLogRow
        {
            public string? Title { get; set; }
            public string? Outcome { get; set; }
            public string? Detail { get; set; }
            public string? Message { get; set; }
        }

        /// <summary>A rebase sheet's row in rebase-run.json: its commit, its action (as started; none as read) and its
        /// subject (sanitized).</summary>
        private sealed class RebaseRunRow
        {
            public string? Commit { get; set; }
            public string? Action { get; set; }
            public string? Subject { get; set; }
        }

        private sealed class ConflictRunResult
        {
            public bool Ok { get; set; }
            public string? Spec { get; set; }
            public string? Path { get; set; }
            public bool PlaceholderAtSelect { get; set; }
            public int? PlaceholderFrame { get; set; }
            public double? LoadMs { get; set; }
            public int? Regions { get; set; }
            public int? LoadMismatch { get; set; }

            /// <summary>What Output is: <c>rows</c> (the Win2D rows of fallback C); none for a chooser. check-conflict
            /// grades <c>outputScroll</c> of a run that writes it.</summary>
            public string? Output { get; set; } = "rows";

            /// <summary>The chooser's kind (binary, modify-delete, too-large, too-large-deleted); none for a text
            /// conflict.</summary>
            public string? Chooser { get; set; }

            /// <summary>The WIP panel's Conflicted card's selected row once the editor opened.</summary>
            public string? WipSelected { get; set; }
            public ConflictOutputScroll? OutputScroll { get; set; }
            public ConflictPaneTimes? LongRowMs { get; set; }
            public ConflictPaneLengths? LongRowLength { get; set; }
            public ConflictPaneCuts? LongRowCut { get; set; }
            public List<ConflictStep> Steps { get; set; } = [];
            public int Ticks { get; set; }
            public double? MedianTickMs { get; set; }
            public double? MaxTickMs { get; set; }
            public int? Mismatch { get; set; }
            public string? Error { get; set; }
        }

        private sealed class ConflictPaneTimes
        {
            public double? A { get; set; }
            public double? B { get; set; }

            /// <summary>Output's longest row, drawn as Output draws it (written as null without rows).</summary>
            [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
            public double? Output { get; set; }
        }

        private sealed class ConflictPaneLengths
        {
            public int? A { get; set; }
            public int? B { get; set; }
            public int? Output { get; set; }
        }

        private sealed class ConflictPaneCuts
        {
            public bool? A { get; set; }
            public bool? B { get; set; }
            public bool? Output { get; set; }
        }

        private sealed class ConflictStep
        {
            public string? Step { get; set; }
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public double? TickMs { get; set; }

            /// <summary>An <c>edit@</c> step's time (never a tick: not in <c>ticks</c> or <c>medianTickMs</c>) and its
            /// region.</summary>
            public double? EditMs { get; set; }
            public int? Region { get; set; }
            public string? Patch { get; set; }
            public int? Lines { get; set; }
            public double? SettleMs { get; set; }
            public int? Mismatch { get; set; }

            /// <summary>What shows after the step: cards, chooser:&lt;kind&gt;, placeholder, notice or closed.</summary>
            public string? Shows { get; set; }

            // A write step's record (ConflictWriteStepAsync).
            public bool? Write { get; set; }
            public bool? Done { get; set; }
            public bool? Dirty { get; set; }
            public bool? Prompted { get; set; }
            public string? Answer { get; set; }
            public string? Tool { get; set; }
            public List<string>? StagesBefore { get; set; }
            public List<string>? StagesAfter { get; set; }
            public bool? Unmerged { get; set; }
            public string? IndexBlob { get; set; }
            public string? ExpectedBlob { get; set; }
            public bool? IndexMatches { get; set; }
            public bool? WorktreeMatches { get; set; }
            public bool? FileExists { get; set; }
            public bool? EditorStillOpen { get; set; }
            public string? ShownFile { get; set; }
        }

        /// <summary>conflict-run.json's <c>outputScroll</c> (<see cref="OutputScrollAsync"/>).</summary>
        private sealed class ConflictOutputScroll
        {
            public bool Found { get; set; }
            public bool Settled { get; set; }
            public double OffsetAfterLoad { get; set; }
            public double ScrollableHeight { get; set; }
            public double Pitch { get; set; }
            public double? TopLine { get; set; }
            public double PaneATopLine { get; set; }
            public double ExpectedTopLine { get; set; }
            public double JumpTopLine { get; set; }
            public bool Aligned { get; set; }
        }

        private sealed class LongLineResult
        {
            public bool Ok { get; set; }
            public string? Spec { get; set; }
            public string? Path { get; set; }
            public double? DiffRowMs { get; set; }
            public int? DiffRowLength { get; set; }
            public bool? DiffRowCut { get; set; }
            public string? DiffMode { get; set; }
            public bool? DiffWraps { get; set; }
            public double? BlameRowMs { get; set; }
            public int? BlameRowLength { get; set; }
            public bool? BlameRowCut { get; set; }
            public string? Error { get; set; }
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

            /// <summary>A pull step's outcome: a pull's or a rebase-i's Done or AutostashPending, a prune's "pruned" or
            /// "kept", an apply-patch's Applied, Merged or Conflicts; none otherwise.</summary>
            public string? Outcome { get; set; }

            /// <summary>A worktree-add step's source as resolved: <c>branch:&lt;x&gt;</c>, <c>commit:&lt;id&gt;</c> or
            /// <c>new:&lt;name&gt;@&lt;id&gt;</c>.</summary>
            public string? Source { get; set; }

            /// <summary>A worktree step's worktrees before and after it (as the app lists them, the main one
            /// first).</summary>
            public List<OpWorktree>? WorktreesBefore { get; set; }
            public List<OpWorktree>? WorktreesAfter { get; set; }

            /// <summary>A worktree, checkout-file, patch or submodule write step's status lines (<c>status
            /// --porcelain=v1 --untracked-files=all</c>) before and after it.</summary>
            public List<string>? StatusBefore { get; set; }
            public List<string>? StatusAfter { get; set; }

            /// <summary>A worktree, checkout-file, patch or submodule write step's journal after it; none with
            /// <c>journalError</c> (the <see cref="UndoErrorKind"/>, or "no journal") when it cannot be read.</summary>
            public OpJournal? Journal { get; set; }
            public string? JournalError { get; set; }

            /// <summary>An am step's mail count (<see cref="PatchFile.MailCount"/>).</summary>
            public int? Mails { get; set; }

            /// <summary>A checkout-file step's file at the revision (blob id), on disk after it (<c>hash-object</c>)
            /// and whether they are equal.</summary>
            public string? FileBlob { get; set; }
            public string? FileHash { get; set; }
            public bool? FileMatches { get; set; }

            /// <summary>A remote step's remotes before and after it (<c>git remote -v</c>, URL credentials
            /// removed).</summary>
            public List<OpRemote>? RemotesBefore { get; set; }
            public List<OpRemote>? RemotesAfter { get; set; }

            /// <summary>A set-upstream step's branch's upstream before and after it (a full ref); none without
            /// one.</summary>
            public string? UpstreamBefore { get; set; }
            public string? UpstreamAfter { get; set; }

            /// <summary>A remote menus step's remotes' refs before and after it (<c>ls-remote --refs</c>).</summary>
            public List<OpRemoteRefs>? RemoteRefs { get; set; }

            /// <summary>A tag step's remote's remote-tags generation before the call and once the wait ended.</summary>
            public int? TagsGenerationBefore { get; set; }
            public int? TagsGenerationAfter { get; set; }

            /// <summary>The remote-tags listings that ended during a tag step, any remote, in order.</summary>
            public List<OpTagsListing>? TagsListed { get; set; }

            /// <summary>A tag step's remote was listed again (a generation newer than before the call landed) within
            /// the wait.</summary>
            public bool? TagsRelisted { get; set; }

            /// <summary>No listing landed during a tag step with a generation lower than one already landed for the
            /// same remote in the run.</summary>
            public bool? GuardOk { get; set; }

            /// <summary>A submodule-list step's submodules (<see cref="SubmoduleReader.ListAsync"/>).</summary>
            public List<OpSubmodule>? Submodules { get; set; }

            /// <summary>A submodule write step's submodules before and after it.</summary>
            public List<OpSubmodule>? SubmodulesBefore { get; set; }
            public List<OpSubmodule>? SubmodulesAfter { get; set; }

            /// <summary>A submodule-update step's submodules skipped for their update mode (also on a
            /// failure).</summary>
            public List<OpSkippedSubmodule>? Skipped { get; set; }

            /// <summary>A submodule-update (or add) step's failed submodules
            /// (<see cref="SubmoduleUpdateFailure"/>).</summary>
            public List<OpSubmoduleFailure>? SubmoduleFailures { get; set; }

            /// <summary>A submodule write step's <c>.gitmodules</c> entries (<c>key=value</c>) before and after it;
            /// none when the file is not there.</summary>
            public List<string>? GitmodulesBefore { get; set; }
            public List<string>? GitmodulesAfter { get; set; }

            /// <summary>A submodule write step's <c>submodule.*</c> entries of the repo's own config before and after
            /// it.</summary>
            public List<string>? SubmoduleConfigBefore { get; set; }
            public List<string>? SubmoduleConfigAfter { get; set; }

            /// <summary>A submodule-remove step: whether the submodule's worktree folder exists before and after
            /// it.</summary>
            public bool? FolderBefore { get; set; }
            public bool? FolderAfter { get; set; }

            /// <summary>A submodule-remove step: whether its git folder (<c>.git/modules/&lt;name&gt;</c>) exists
            /// before and after it; none when the path was not listed as a submodule.</summary>
            public bool? ModulesBefore { get; set; }
            public bool? ModulesAfter { get; set; }
        }

        private sealed class OpSubmodule
        {
            /// <summary>From the repository root, with <c>/</c>, sanitized.</summary>
            public string? Path { get; set; }
            public string? Name { get; set; }

            /// <summary>The <c>.gitmodules</c> URL, URL credentials removed, sanitized.</summary>
            public string? Url { get; set; }

            /// <summary>The branch <c>.gitmodules</c> configures; none without one.</summary>
            public string? Branch { get; set; }

            /// <summary>NotInitialized, NotCheckedOut or CheckedOut.</summary>
            public string? State { get; set; }

            /// <summary>The commit the parent's index records.</summary>
            public string? Recorded { get; set; }

            /// <summary>The checked-out commit; none unless checked out.</summary>
            public string? Head { get; set; }

            /// <summary>The checked-out branch's short name; none when detached or not checked out.</summary>
            public string? HeadBranch { get; set; }

            /// <summary>The submodule's status entries, untracked files included.</summary>
            public int Changes { get; set; }

            /// <summary>Checked out on another commit than the recorded one.</summary>
            public bool Moved { get; set; }
        }

        private sealed class OpSkippedSubmodule
        {
            public string? Path { get; set; }

            /// <summary>The configured update mode (rebase, merge, none, !command), sanitized.</summary>
            public string? Mode { get; set; }
        }

        private sealed class OpSubmoduleFailure
        {
            public string? Path { get; set; }

            /// <summary>Git's message, URL credentials removed, sanitized.</summary>
            public string? Message { get; set; }
        }

        internal sealed class OpWorktree
        {
            /// <summary>The native path, sanitized.</summary>
            public string? Path { get; set; }
            public string? Head { get; set; }

            /// <summary>The checked-out branch's full ref; none when detached.</summary>
            public string? Branch { get; set; }
            public bool Detached { get; set; }
            public bool Main { get; set; }

            /// <summary>Why git would prune it (its folder is gone); none otherwise.</summary>
            public string? Prunable { get; set; }
        }

        internal sealed class OpJournal
        {
            /// <summary>Oldest first: the last is the entry Undo steps.</summary>
            public List<OpJournalEntry> Undo { get; set; } = [];

            /// <summary>Oldest first: the last is the entry Redo steps.</summary>
            public List<OpJournalEntry> Redo { get; set; } = [];
        }

        internal sealed class OpJournalEntry
        {
            /// <summary>The <see cref="UndoJournal.Kind"/>, e.g. Am.</summary>
            public string? Kind { get; set; }

            /// <summary>The title the Undo and Redo labels show, sanitized.</summary>
            public string? Title { get; set; }
        }

        private sealed class OpRemoteRefs
        {
            public string? Remote { get; set; }
            public List<OpRef>? Before { get; set; }
            public List<OpRef>? After { get; set; }

            /// <summary>Why the listing before (or after) failed: git's message, URL credentials removed,
            /// sanitized.</summary>
            public string? BeforeError { get; set; }
            public string? AfterError { get; set; }
        }

        private sealed class OpTagsListing
        {
            public string? Remote { get; set; }
            public int Generation { get; set; }
            public bool Landed { get; set; }
        }

        private sealed class OpRemote
        {
            public string? Name { get; set; }

            /// <summary>The URL, URL credentials removed, sanitized.</summary>
            public string? Url { get; set; }

            /// <summary>fetch or push.</summary>
            public string? Direction { get; set; }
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

            /// <summary>git's <c>status --porcelain</c> lists a change (the worktree has a WIP row's changes).</summary>
            public bool Dirty { get; set; }

            /// <summary>An op-run state's graph selection (<see cref="RecordSelectionAsync"/>): <c>wip</c>, a commit's full
            /// id, <c>stash &lt;id&gt;</c>, <c>worktree</c>, <c>multiple</c> or <c>none</c>; null outside an op-run
            /// state.</summary>
            public string? Selected { get; set; }

            /// <summary>An op-run state's graph shows the WIP row (the worktree has changes); null outside an op-run
            /// state.</summary>
            public bool? WipRow { get; set; }

            /// <summary>An op-run state's graph had caught up with git (its data complete, with git's HEAD, the WIP row
            /// shown exactly when <see cref="Dirty"/>, no vanished selection waiting) before the selection was read; false
            /// when <see cref="SelectionLimit"/> passed first.</summary>
            public bool? SelectionSettled { get; set; }

            /// <summary>The conflicted paths, top-level relative, in index order (also after a conflicting stash pop,
            /// with no operation).</summary>
            public List<string> Conflicted { get; set; } = [];

            /// <summary>The unmerged index entries (<c>ls-files -u</c>), one per stage, in index order.</summary>
            public List<OpStage> Unmerged { get; set; } = [];
        }

        /// <summary>One unmerged index entry: its mode, blob, stage (1 base, 2 ours, 3 theirs) and path.</summary>
        private sealed class OpStage
        {
            public string? Mode { get; set; }
            public string? Blob { get; set; }
            public int Stage { get; set; }
            public string? Path { get; set; }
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
                store.Write(target, new string('x', CredentialStore.MaxTotalSecretBytes + 1));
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
    /// <c>-HistqPushProbe &lt;name&gt; -HistqPushRepo &lt;folder&gt; -HistqPushUrl &lt;ssh url&gt;</c> (QA builds only):
    /// the M6 push gate from the installed app, run on a worker as soon as <see cref="QaFlags.Start"/> runs (no tab is
    /// needed), written to <c>&lt;stateDir&gt;\Probes\push.json</c>, then the process exits (0 when every check passes,
    /// 1 otherwise or when a step threw, 2 for a bad flag, 3 when not done in 3 minutes). <c>&lt;folder&gt;</c> is the top
    /// of a fresh fx-ops copy (fully qualified, existing) whose only push URL of <c>origin</c> must be
    /// <c>&lt;ssh url&gt;</c> (an <c>ssh://</c> URL, e.g. <c>ssh://thi@localhost/C:/HistqQA/remote.git</c>; the probe
    /// checks it, never sets it). Its profile is the one a tab of that folder gets (<see cref="ProfileStore.ProfileForRepo"/>
    /// of the state folder's profiles.json: the remembered one, else the default; none fails): its write environment
    /// carries the ssh key. Steps:
    /// <list type="number">
    /// <item>A canary token is written to the credential store as <c>Histq/qa.&lt;profile id&gt;.localhost</c> and read
    /// back (<c>credentialPresent</c>), then given to <see cref="GitOperations"/> as a GitHub credential for
    /// <c>localhost</c>. The gate's decision for the push to origin (<c>decision</c>, expected <c>OtherUrl</c>: no token
    /// for an ssh URL) and, as the control, for <c>https://localhost/...</c> (<c>controlDecision</c> <c>Attach</c>,
    /// <c>controlHoldsCanary</c>).</item>
    /// <item>The probe writes the repo's pre-push hook (where <c>rev-parse --git-path hooks/pre-push</c> says): it
    /// dumps its environment and touches a marker in <c>Probes</c>. A new commit on the current branch
    /// (<c>commit-tree</c>, <c>pushedSha</c>) is pushed with <see cref="GitOperations.PushAsync"/>; the remote ref
    /// (<c>ls-remote</c> in the profile's write environment) before (<c>remoteBefore</c>) and after
    /// (<c>remoteAfterPush</c>, <c>pushed</c>); <c>hookRan</c>, <c>hookEnvDumped</c>, <c>hookSawCanary</c> and
    /// <c>hookHistqVarCount</c> (<c>HISTQ_GIT_*</c> variables); the dump is deleted once read.</item>
    /// <item>The branch rewritten (<c>rewrittenSha</c>, a sibling of the pushed commit) and pushed with a lease on
    /// <c>remoteBefore</c> (<c>leaseSha</c>), stale since the push: <c>leaseErrorKind</c> (expected
    /// <c>NonFastForward</c>), <c>remoteAfterLease</c> (expected the pushed commit), <c>leaseRefused</c>.</item>
    /// </list>
    /// The credential is deleted whatever happened, before the file is written (the watchdog's exit too):
    /// <c>credentialGone</c> (read again: missing), <c>cleanupWin32Error</c>. Records kinds, shas, booleans and a count;
    /// a run that stopped says where in <c>failedStep</c>, <c>errorKind</c> and a sanitized <c>error</c> (URL credentials
    /// removed). Never the token: the text is checked for it before it is written. <c>qa-data.sh check-push</c> grades
    /// the file.
    /// </summary>
    internal sealed class QaPushProbe
    {
        private const string Flag = "-HistqPushProbe";
        private const string RepoFlag = "-HistqPushRepo";
        private const string UrlFlag = "-HistqPushUrl";
        private const string Kind = "qa";
        private const string Host = "localhost";
        private const string CanaryPrefix = "histq-qa-canary-";
        private const string Remote = "origin";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan NetLimit = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan GitLimit = TimeSpan.FromSeconds(30);

        private readonly string? _name;
        private readonly string? _repo;
        private readonly string? _url;
        private readonly string? _flagError;
        private readonly Lock _cleanupGate = new();
        private string _root = string.Empty;
        private string _file = string.Empty;
        private string _dump = string.Empty;
        private string _marker = string.Empty;
        private string _step = "git";
        private (CredentialStore Store, CredentialTarget Target)? _seeded;
        private volatile string? _canary;
        private int _finished;

        private QaPushProbe(string? name, string? repo, string? url, string? flagError)
        {
            _name = name;
            _repo = repo;
            _url = url;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaPushProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            var flags = new LaunchFlags(arguments);
            string? name = flags.String(Flag);
            string? repo = flags.String(RepoFlag);
            string? url = flags.String(UrlFlag);
            bool validName = name is { Length: > 0 and <= 64 } && name[0] != '-'
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            if (!validName)
                return new QaPushProbe(null, null, null, $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'");
            if (repo is null || !Path.IsPathFullyQualified(repo) || !Directory.Exists(repo))
                return new QaPushProbe(name, null, null, $"{RepoFlag} must be the full path of an existing folder");
            bool validUrl = url is { Length: > 0 and <= 300 }
                && url.StartsWith("ssh://", StringComparison.Ordinal)
                && url.All(c => c is > ' ' and < '\x7f' and not '\'' and not '"' and not '\\');
            if (!validUrl)
                return new QaPushProbe(name, null, null, $"{UrlFlag} must be an ssh:// URL without spaces or quotes");
            return new QaPushProbe(name, Path.GetFullPath(repo), url, null);
        }

        /// <summary>Runs the probe on a worker; it writes its file and exits the process.</summary>
        public void Start(StatePaths paths)
        {
            _root = paths.Root;
            string probes = Path.Combine(paths.Root, "Probes");
            _file = Path.Combine(probes, "push.json");
            _dump = Path.Combine(probes, "push-hook-env");
            _marker = Path.Combine(probes, "push-hook-ran");
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish(
                    new PushResult
                    {
                        Name = _name ?? "",
                        FailedStep = _step,
                        Error = $"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes",
                    },
                    3),
                TaskScheduler.Default);
            _ = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            var result = new PushResult { Name = _name ?? "" };
            if (_flagError is not null)
            {
                result.Error = DisplayText.Sanitize(_flagError, 500);
                Finish(result, 2);
                return;
            }

            try
            {
                await ProbeAsync(result).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                result.FailedStep = _step;
                result.ErrorKind = error switch
                {
                    GitError gitError => "GitError." + gitError.Kind,
                    GitOperationError operationError => "GitOperationError." + operationError.Kind,
                    System.ComponentModel.Win32Exception win32 => "Win32." + win32.NativeErrorCode,
                    _ => error.GetType().Name,
                };
                result.Error = DisplayText.Sanitize(
                    DisplayText.RedactUrlCredentials($"{error.GetType().Name}: {error.Message}"), 500);
            }

            Cleanup(result);
            List<string> failed = FailedChecks(result);
            if (result.Error is null && failed.Count > 0)
                result.Error = "checks failed: " + string.Join(", ", failed);
            result.Ok = result.Error is null;
            Finish(result, result.Ok ? 0 : 1);
        }

        private async Task ProbeAsync(PushResult result)
        {
            string repo = _repo!;
            GitExecutable git = await GitWarmup.GitAsync(null).ConfigureAwait(false);
            var runner = new GitRunner(git.ExecutablePath);
            Dictionary<string, string> @base = GitInvocation.BaseEnvironment(gitExecutable: git.ExecutablePath);

            _step = "profile";
            Profile? profile = ProfileStore.Load(ProfileStore.FileFor(_root)).ProfileForRepo(repo);
            result.ProfileFound = profile is not null;
            if (profile is null)
                throw new InvalidOperationException("no profile for the repo in the state folder's profiles.json");
            result.ProfileSshKey = profile.Ssh is ProfileSshKey.KeyFile;
            Dictionary<string, string> writeEnv = GitInvocation.Environment(profile, @base, GitInvocation.Access.Write);

            _step = "origin";
            string[] urls = Lines(await GitAsync(runner, repo, writeEnv, "remote", "get-url", "--push", "--all", Remote)
                .ConfigureAwait(false));
            result.OriginMatches = urls.Length == 1 && urls[0] == _url;
            if (result.OriginMatches != true)
                throw new InvalidOperationException($"the push URL of {Remote} is not the {UrlFlag} URL");

            _step = "credential";
            var store = new CredentialStore();
            var target = new CredentialTarget(Kind, profile.Id, Host);
            string canary = CanaryPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            _canary = canary;
            // Under the gate: a watchdog exit that already started its cleanup stops the write here, else waits for it
            // and deletes what it wrote.
            lock (_cleanupGate)
            {
                if (Volatile.Read(ref _finished) == 1)
                    throw new OperationCanceledException("the run is finishing");
                _seeded = (store, target);
                store.Write(target, canary);
            }

            string? back = store.Read(target);
            result.CredentialPresent = string.Equals(back, canary, StringComparison.Ordinal);
            if (result.CredentialPresent != true)
                throw new InvalidOperationException("the seeded credential did not read back");
            GitCredential[] credentials = [new GitCredential(HostingKind.GitHub, Host, "histq-qa", back!)];

            _step = "gate";
            GitInvocation.TokenDecision decision = await GitInvocation.NetworkTokenAsync(
                new GitInvocation.NetworkTarget.Push(Remote), credentials, @base, runner, repo).ConfigureAwait(false);
            result.Decision = decision.GetType().Name;
            GitInvocation.TokenDecision control = await GitInvocation.NetworkTokenAsync(
                new GitInvocation.NetworkTarget.CloneUrl($"https://{Host}/histq-qa/probe.git"), credentials, @base,
                runner, repo).ConfigureAwait(false);
            result.ControlDecision = control.GetType().Name;
            result.ControlHoldsCanary = control is GitInvocation.TokenDecision.Attach attach
                && attach.Credentials.Any(credential => string.Equals(credential.Token, canary, StringComparison.Ordinal));

            _step = "hook";
            string hook = (await GitAsync(
                runner, repo, writeEnv, "rev-parse", "--path-format=absolute", "--git-path", "hooks/pre-push")
                .ConfigureAwait(false)).Trim();
            Directory.CreateDirectory(Path.GetDirectoryName(_dump)!);
            File.Delete(_dump);
            File.Delete(_marker);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(hook))!);
            File.WriteAllText(
                hook, $"#!/bin/sh\nenv > {ShellQuoted(_dump)}\ntouch {ShellQuoted(_marker)}\nexit 0\n");

            _step = "commit";
            string branch = (await GitAsync(runner, repo, writeEnv, "symbolic-ref", "--short", "HEAD")
                .ConfigureAwait(false)).Trim();
            string parent = (await GitAsync(runner, repo, writeEnv, "rev-parse", "--verify", "HEAD^{commit}")
                .ConfigureAwait(false)).Trim();
            string pushed = await CommitAsync(runner, repo, writeEnv, parent, "histq push probe").ConfigureAwait(false);
            await GitAsync(runner, repo, writeEnv, "update-ref", "refs/heads/" + branch, pushed, parent).ConfigureAwait(false);
            result.PushedSha = pushed;

            _step = "remoteBefore";
            var ops = new GitOperations(runner, repo, profile, @base, credentials: credentials, networkTimeout: NetLimit);
            string? before = await RemoteRefAsync(runner, repo, ops.NetworkEnv, branch).ConfigureAwait(false);
            result.RemoteBefore = before;
            if (before is null)
                throw new InvalidOperationException("the remote has no such branch");

            _step = "push";
            await ops.PushAsync(branch, Remote).ConfigureAwait(false);
            result.RemoteAfterPush = await RemoteRefAsync(runner, repo, ops.NetworkEnv, branch).ConfigureAwait(false);
            result.Pushed = result.RemoteAfterPush == pushed && pushed != before;
            result.HookRan = File.Exists(_marker);
            result.HookEnvDumped = File.Exists(_dump);
            ReadDump(result, canary);

            _step = "lease";
            string rewritten = await CommitAsync(runner, repo, writeEnv, parent, "histq push probe rewritten")
                .ConfigureAwait(false);
            await GitAsync(runner, repo, writeEnv, "update-ref", "refs/heads/" + branch, rewritten, pushed)
                .ConfigureAwait(false);
            result.RewrittenSha = rewritten;
            result.LeaseSha = before;
            try
            {
                await ops.PushAsync(branch, Remote, forceWithLease: before).ConfigureAwait(false);
                result.LeaseErrorKind = "none";
            }
            catch (GitError error)
            {
                result.LeaseErrorKind = error.Kind.ToString();
            }

            ReadDump(result, canary);
            result.RemoteAfterLease = await RemoteRefAsync(runner, repo, ops.NetworkEnv, branch).ConfigureAwait(false);
            result.LeaseRefused = result.LeaseErrorKind == nameof(GitErrorKind.NonFastForward)
                && result.RemoteAfterLease == pushed;
        }

        /// <summary>Checks the hook's env dump, if any, for the canary and <c>HISTQ_GIT_*</c> (adding to what an earlier
        /// read found), then deletes it.</summary>
        private void ReadDump(PushResult result, string canary)
        {
            if (!File.Exists(_dump))
                return;
            string text = File.ReadAllText(_dump);
            File.Delete(_dump);
            result.HookSawCanary = result.HookSawCanary == true || text.Contains(canary, StringComparison.Ordinal);
            result.HookHistqVarCount = (result.HookHistqVarCount ?? 0) + text.Split('\n')
                .Count(line => line.StartsWith("HISTQ_GIT_", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>A commit with <paramref name="parent"/>'s tree on top of it (no hook runs); its sha.</summary>
        private static async Task<string> CommitAsync(
            GitRunner runner, string repo, IReadOnlyDictionary<string, string> env, string parent, string message) =>
            (await GitAsync(runner, repo, env, "commit-tree", "-p", parent, "-m", message, parent + "^{tree}")
                .ConfigureAwait(false)).Trim();

        /// <summary>The sha of <c>refs/heads/&lt;branch&gt;</c> on the remote (<c>ls-remote</c>); null when it has none.</summary>
        private static async Task<string?> RemoteRefAsync(
            GitRunner runner, string repo, IReadOnlyDictionary<string, string> env, string branch)
        {
            GitResult listed = await runner.RunAsync(
                ["ls-remote", "--end-of-options", Remote, "refs/heads/" + branch], repo, env, timeout: NetLimit)
                .ConfigureAwait(false);
            return Lines(listed.Text).Select(line => line.Split('\t')).FirstOrDefault(fields => fields.Length == 2)?[0];
        }

        private static async Task<string> GitAsync(
            GitRunner runner, string repo, IReadOnlyDictionary<string, string> env, params string[] args) =>
            (await runner.RunAsync(args, repo, env, timeout: GitLimit).ConfigureAwait(false)).Text;

        private static string[] Lines(string text) =>
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        /// <summary><paramref name="path"/> in single quotes for the hook's sh, with forward slashes; refused when it holds
        /// a quote.</summary>
        private static string ShellQuoted(string path) => path.Contains('\'', StringComparison.Ordinal)
            ? throw new InvalidOperationException("the state folder's path holds a single quote")
            : "'" + path.Replace('\\', '/') + "'";

        /// <summary>Deletes the seeded credential (once; any thread) and records whether it is gone; a Win32 failure
        /// records its code only. Also deletes a dump left behind.</summary>
        private void Cleanup(PushResult result)
        {
            (CredentialStore Store, CredentialTarget Target)? seeded;
            lock (_cleanupGate)
            {
                seeded = _seeded;
                _seeded = null;
            }

            try
            {
                if (_dump.Length > 0)
                    File.Delete(_dump);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }

            if (seeded is not { } entry)
                return;
            try
            {
                entry.Store.Delete(entry.Target);
                result.CredentialGone = entry.Store.Read(entry.Target) is null;
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                result.CredentialGone = false;
                result.CleanupWin32Error = error.NativeErrorCode;
            }
        }

        private static List<string> FailedChecks(PushResult result)
        {
            var failed = new List<string>();
            if (result.ProfileFound != true)
                failed.Add("profileFound");
            if (result.OriginMatches != true)
                failed.Add("originMatches");
            if (result.CredentialPresent != true)
                failed.Add("credentialPresent");
            if (result.Decision != nameof(GitInvocation.TokenDecision.OtherUrl))
                failed.Add("decision");
            if (result.ControlDecision != nameof(GitInvocation.TokenDecision.Attach) || result.ControlHoldsCanary != true)
                failed.Add("controlDecision");
            if (result.Pushed != true)
                failed.Add("pushed");
            if (result.HookRan != true || result.HookEnvDumped != true)
                failed.Add("hookRan");
            if (result.HookSawCanary != false || result.HookHistqVarCount != 0)
                failed.Add("hookEnv");
            if (result.LeaseRefused != true)
                failed.Add("leaseRefused");
            if (result.CredentialGone != true)
                failed.Add("credentialGone");
            return failed;
        }

        /// <summary>Deletes the credential, writes <paramref name="result"/> (never with the token in it), then exits with
        /// <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(PushResult result, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            Cleanup(result);
            try
            {
                string text = JsonSerializer.Serialize(result, QaFlags.JsonOptions);
                // The prefix stays, so check-push still fails on it; the value never reaches the file.
                if (_canary is { } canary)
                    text = text.Replace(canary, CanaryPrefix + "REMOVED", StringComparison.Ordinal);
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, text);
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>push.json: kinds, shas, booleans and a count (and a sanitized error); never the token.</summary>
        private sealed class PushResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public string Name { get; set; } = string.Empty;
            public string? FailedStep { get; set; }
            public string? ErrorKind { get; set; }
            public bool? ProfileFound { get; set; }
            public bool? ProfileSshKey { get; set; }
            public bool? OriginMatches { get; set; }
            public bool? CredentialPresent { get; set; }
            public string? Decision { get; set; }
            public string? ControlDecision { get; set; }
            public bool? ControlHoldsCanary { get; set; }
            public string? RemoteBefore { get; set; }
            public string? PushedSha { get; set; }
            public string? RemoteAfterPush { get; set; }
            public bool? Pushed { get; set; }
            public bool? HookRan { get; set; }
            public bool? HookEnvDumped { get; set; }
            public bool? HookSawCanary { get; set; }
            public int? HookHistqVarCount { get; set; }
            public string? LeaseSha { get; set; }
            public string? RewrittenSha { get; set; }
            public string? LeaseErrorKind { get; set; }
            public string? RemoteAfterLease { get; set; }
            public bool? LeaseRefused { get; set; }
            public bool? CredentialGone { get; set; }
            public int? CleanupWin32Error { get; set; }
        }
    }

    /// <summary>
    /// <c>-HistqCloneProbe &lt;name&gt; -HistqCloneUrl &lt;url&gt; -HistqCloneDest &lt;dest&gt;</c> (QA builds only;
    /// with <c>-HistqSshKey &lt;path&gt;</c> for an ssh URL): a clone as the Clone dialog will run one
    /// (<see cref="GitOperations.CloneAsync"/> called directly, no tab is needed), run on a worker as soon as
    /// <see cref="QaFlags.Start"/> runs, written to <c>&lt;stateDir&gt;\Probes\clone.json</c>, then the process exits (0
    /// when the clone went through and its HEAD is the remote's, 1 otherwise or when a step threw, 2 for a bad flag, 3
    /// when not done in 4 minutes; <c>exit</c> in the file). The URL and the folder are flags of their own, not values after
    /// <c>-HistqCloneProbe</c>: a bare launch argument that is an existing folder opens as a tab (Program's positional
    /// arguments), so a local remote such as <c>C:\HistqQA\remote.git</c> would open. <c>&lt;dest&gt;</c> is one argument
    /// (a folder with spaces quoted for the shell; PowerShell 5 passes <c>'"C:\a b"'</c>); Core refuses one that is not
    /// fully qualified, exists, or whose parent folder is missing (an IOException, recorded). The environment is the
    /// app's: git of the gitPath preference with its base environment, then <see cref="GitInvocation.CloneEnvironmentAsync"/>
    /// with the default profile of the state folder's profiles.json (as the Mac's clone opens it with no profile picked;
    /// none when there is none) and its account tokens from the credential store
    /// (<see cref="Support.HostingTokens.CredentialsAsync"/>), so a token is attached only when the gate attaches it.
    /// <c>-HistqSshKey</c> (a fully qualified path of an existing private key, never read here) replaces that profile by
    /// a QA one whose ssh key is that file and which has no accounts, so an ssh clone runs without a prompt (host keys
    /// from the user's real known_hosts). <c>-HistqStateDir</c> is not required (nothing in the state folder changes);
    /// give it to read a QA state's profiles and preferences. The clone is given <see cref="CloneLimit"/>; a clone that
    /// fails or is stopped leaves the folder as git left it (delete it before the next run). clone.json: <c>name</c>,
    /// <c>url</c> (URL credentials removed, sanitized), <c>dest</c> (sanitized), <c>profile</c> (<c>sshKey</c>,
    /// <c>default</c> or <c>none</c>), <c>credentialCount</c> (tokens handed to the gate, never their values),
    /// <c>cloned</c>, <c>elapsedMs</c> (the clone call alone), <c>progressLines</c> (non-blank stderr lines handed to the
    /// progress callback) and <c>lastProgress</c> (the last one, URL credentials removed, sanitized), <c>head</c> and
    /// <c>headRef</c> of the clone (<c>rev-parse --verify HEAD</c>, <c>symbolic-ref HEAD</c>), <c>remoteHead</c>
    /// (<c>ls-remote &lt;url&gt; HEAD</c> in the clone's environment; <c>remoteHeadError</c>, sanitized, when it fails),
    /// <c>headMatches</c>; a run that stopped says where in <c>failedStep</c> (git, profile, env, clone, head,
    /// remoteHead), with <c>errorType</c>, <c>errorKind</c> (a GitError's or GitOperationError's kind, a withheld
    /// token's reason), <c>gitExitCode</c> (a GitError's) and a sanitized <c>error</c> (URL credentials removed; a
    /// bad flag, the <c>-HistqSshKey</c> path too, is exit 2 with only <c>error</c>). Never a token.
    /// </summary>
    internal sealed class QaCloneProbe
    {
        private const string Flag = "-HistqCloneProbe";
        private const string UrlFlag = "-HistqCloneUrl";
        private const string DestFlag = "-HistqCloneDest";
        private const string SshKeyFlag = "-HistqSshKey";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(4);

        /// <summary>The clone's time limit, under the watchdog's.</summary>
        private static readonly TimeSpan CloneLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan NetLimit = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan GitLimit = TimeSpan.FromSeconds(30);

        private readonly string? _name;
        private readonly string? _url;
        private readonly string? _dest;
        private readonly string? _sshKey;
        private readonly string? _flagError;
        private string _file = string.Empty;
        private string _step = "git";
        private int _progressLines;
        private string? _lastProgress;
        private int _finished;

        private QaCloneProbe(string? name, string? url, string? dest, string? sshKey, string? flagError)
        {
            _name = name;
            _url = url;
            _dest = dest;
            _sshKey = sshKey;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaCloneProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            var flags = new LaunchFlags(arguments);
            string? name = flags.String(Flag);
            bool validName = name is { Length: > 0 and <= 64 } && name[0] != '-'
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            if (!validName)
                return new QaCloneProbe(null, null, null, null, $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'");
            string? url = QaFlags.NonEmpty(flags.String(UrlFlag));
            if (url is null)
                return new QaCloneProbe(name, null, null, null, $"{UrlFlag} must be given");
            string? dest = QaFlags.NonEmpty(flags.String(DestFlag));
            if (dest is null)
                return new QaCloneProbe(name, url, null, null, $"{DestFlag} must be given");
            string? key = QaFlags.NonEmpty(flags.String(SshKeyFlag));
            if (key is not null && (!Path.IsPathFullyQualified(key) || !File.Exists(key)))
                return new QaCloneProbe(name, url, dest, null, $"{SshKeyFlag} must be the full path of an existing key file");
            return new QaCloneProbe(name, url, dest, key, null);
        }

        /// <summary>Runs the probe on a worker; it writes its file and exits the process.</summary>
        public void Start(StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "clone.json");
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish(
                    new CloneResult
                    {
                        Name = _name ?? "",
                        FailedStep = _step,
                        ProgressLines = Volatile.Read(ref _progressLines),
                        Error = $"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes",
                    },
                    3),
                TaskScheduler.Default);
            _ = Task.Run(() => RunAsync(paths));
        }

        private async Task RunAsync(StatePaths paths)
        {
            var result = new CloneResult
            {
                Name = _name ?? "",
                Url = _url is null ? null : DisplayText.Sanitize(DisplayText.RedactUrlCredentials(_url), 500),
                Dest = _dest is null ? null : DisplayText.Sanitize(_dest, 500),
            };
            if (_flagError is not null)
            {
                result.Error = DisplayText.Sanitize(DisplayText.RedactUrlCredentials(_flagError), 500);
                Finish(result, 2);
                return;
            }

            try
            {
                await ProbeAsync(paths, result).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                result.FailedStep = _step;
                result.ErrorType = error.GetType().Name;
                result.ErrorKind = error switch
                {
                    GitError gitError => gitError.Kind.ToString(),
                    GitOperationError operationError => operationError.Kind.ToString(),
                    NetworkTokenWithheld withheld => withheld.Reason.GetType().Name,
                    _ => null,
                };
                if (error is GitError { ExitCode: { } gitExit })
                    result.GitExitCode = gitExit;
                result.Error = DisplayText.Sanitize(DisplayText.RedactUrlCredentials(error.Message), 500);
            }

            result.ProgressLines = Volatile.Read(ref _progressLines);
            result.LastProgress = Volatile.Read(ref _lastProgress);
            result.Ok = result.Error is null && result.Cloned == true && result.HeadMatches == true;
            Finish(result, result.Ok ? 0 : 1);
        }

        private async Task ProbeAsync(StatePaths paths, CloneResult result)
        {
            string url = _url!;
            string dest = _dest!;
            Preferences preferences = Preferences.Load(Preferences.In(paths));
            GitExecutable git = await GitWarmup.GitAsync(preferences.Get<string>(PrefKey.GitPath)).ConfigureAwait(false);
            var runner = new GitRunner(git.ExecutablePath);
            Dictionary<string, string> @base = GitInvocation.BaseEnvironment(gitExecutable: git.ExecutablePath);

            _step = "profile";
            Profile? profile;
            if (_sshKey is not null)
            {
                profile = QaRepoProbes.FetchProfile(_sshKey);
                result.Profile = "sshKey";
            }
            else
            {
                profile = ProfileStore.Load(ProfileStore.FileFor(paths.Root)).DefaultProfile;
                result.Profile = profile is null ? "none" : "default";
            }

            IReadOnlyList<GitCredential> credentials =
                await Support.HostingTokens.CredentialsAsync(profile, new CredentialStore()).ConfigureAwait(false);
            result.CredentialCount = credentials.Count;

            _step = "env";
            Dictionary<string, string> env = await GitInvocation.CloneEnvironmentAsync(
                url, profile, @base, credentials, runner).ConfigureAwait(false);

            _step = "clone";
            var clock = Stopwatch.StartNew();
            await GitOperations.CloneAsync(url, dest, runner, env, OnProgress, CloneLimit).ConfigureAwait(false);
            result.ElapsedMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            result.Cloned = true;

            _step = "head";
            string folder = Path.TrimEndingDirectorySeparator(dest);
            GitResult head = await runner.RunAsync(
                ["rev-parse", "--verify", "-q", "HEAD"], folder, env, null, timeout: GitLimit, allowedExitCodes: [0, 1])
                .ConfigureAwait(false);
            result.Head = head.ExitCode == 0 ? head.Text.Trim() : null;
            GitResult headRef = await runner.RunAsync(
                ["symbolic-ref", "-q", "HEAD"], folder, env, null, timeout: GitLimit, allowedExitCodes: [0, 1])
                .ConfigureAwait(false);
            result.HeadRef = headRef.ExitCode == 0 ? headRef.Text.Trim() : null;

            _step = "remoteHead";
            try
            {
                // In the clone's parent, where the clone ran, so a relative local URL means the same folder.
                GitResult listed = await runner.RunAsync(
                    ["ls-remote", "--end-of-options", url, "HEAD"], Path.GetDirectoryName(folder)!, env, null,
                    timeout: NetLimit)
                    .ConfigureAwait(false);
                result.RemoteHead = listed.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(line => line.Split('\t'))
                    .FirstOrDefault(fields => fields.Length == 2 && fields[1] == "HEAD")?[0];
            }
            catch (GitError error)
            {
                result.RemoteHeadError = DisplayText.Sanitize(
                    DisplayText.RedactUrlCredentials($"{error.Kind}: {error.Message}"), 500);
            }

            result.HeadMatches = result.Head is not null && result.Head == result.RemoteHead;
        }

        /// <summary>A progress line from the clone's stream (any thread): counted when not blank, the last one kept
        /// redacted.</summary>
        private void OnProgress(string line)
        {
            string text = line.Trim();
            if (text.Length == 0)
                return;
            Interlocked.Increment(ref _progressLines);
            Volatile.Write(ref _lastProgress, DisplayText.Sanitize(DisplayText.RedactUrlCredentials(text), 300));
        }

        /// <summary>Writes <paramref name="result"/>, then exits with <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(CloneResult result, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            result.Exit = code;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, JsonSerializer.Serialize(result, QaFlags.JsonOptions));
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>clone.json: kinds, shas, counts and redacted texts; never a token.</summary>
        private sealed class CloneResult
        {
            public bool Ok { get; set; }

            /// <summary>The process's exit code (0, 1, 2, 3).</summary>
            public int Exit { get; set; }
            public string? Error { get; set; }
            public string Name { get; set; } = string.Empty;
            public string? Url { get; set; }
            public string? Dest { get; set; }
            public string? FailedStep { get; set; }
            public string? ErrorType { get; set; }
            public string? ErrorKind { get; set; }

            /// <summary>Git's exit code when a GitError stopped the run (none for a timeout or a start failure).</summary>
            public int? GitExitCode { get; set; }
            public string? Profile { get; set; }
            public int? CredentialCount { get; set; }
            public bool? Cloned { get; set; }
            public double? ElapsedMs { get; set; }
            public int ProgressLines { get; set; }
            public string? LastProgress { get; set; }
            public string? Head { get; set; }
            public string? HeadRef { get; set; }
            public string? RemoteHead { get; set; }
            public string? RemoteHeadError { get; set; }
            public bool? HeadMatches { get; set; }
        }
    }

    /// <summary>
    /// <c>-HistqToastProbe &lt;name&gt;</c> (QA builds only; with a repo tab, e.g. <c>-HistqOpen &lt;fresh fx-ops
    /// copy&gt;</c>; run it alone): the phase-2 failure surface in the installed app, on the front window's selected
    /// repo tab once its log is complete, written to <c>&lt;stateDir&gt;\Probes\toasts.json</c>, then the process quits
    /// as File › Exit saves and exits (0 when every check passes, 1 otherwise or when a step threw, 2 for a bad name or
    /// no QA state folder, 3 when not done in 3 minutes). The exit code is advisory (<see cref="FailedChecks"/> checks
    /// less than the grader): <c>qa-data.sh check-toasts</c> on the file is the verdict. <c>-HistqStateDir
    /// &lt;dir&gt;</c> (or <c>HISTQ_DATA_ROOT</c>, <see cref="StatePaths.IsStateDirMode"/>) is required: the levels step
    /// changes the ToastLevel preference, so the probe refuses to run on the real <c>%APPDATA%\Histq</c> (exit 2; only
    /// <c>Probes\toasts.json</c> with that error is written there), and puts the stored level back before it quits (also
    /// after a failed step, the watchdog or an unhandled exception, as far as the exit lets it). Nothing is written to
    /// the repository: each operation's write does nothing, waits or throws. Steps:
    /// <list type="number">
    /// <item><c>running</c> (3 runs): an operation whose write waits <see cref="RunningHold"/> is started as a click
    /// starts one (<see cref="RepoTabSession.RunAsync(RepoOperation, Func{GitOperations, CancellationToken, Task})"/> on
    /// the UI thread); in that same turn the footer's running status is read (<c>titleAtClick</c>,
    /// <c>spinnerAtClick</c>), then each drawn frame: <c>titleFrame</c> and <c>titleMs</c> (the first frame showing
    /// the title, 1 = the first after the click), <c>spinnerMs</c> (the click to the first frame with the ring shown; null when it never
    /// showed) and, once the operation ended, <c>hiddenAfter</c>. <c>spinnerDelayMs</c> is the SpinnerDelay
    /// resource.</item>
    /// <item><c>levels</c>, for the ToastLevel <c>all</c> then <c>errors</c> (set through
    /// <see cref="WindowManager.SetPreference"/> as Settings does; <c>levelApplied</c> once the window's toasts follow
    /// it): a success (an operation with <see cref="RepoOperation.ShowsSuccess"/>), a failure (a write throwing a
    /// <see cref="GitErrorKind.Auth"/> <see cref="GitError"/> whose stderr holds a seeded
    /// <c>https://qa:&lt;password&gt;@host/qa.git/</c> line, so its hint and the redacted message come from the
    /// app's own path) and a warning (a write whose value the operation's warning turns into one) are raised one after
    /// another through the tab's session; their cards are timed until they close (<c>durationMs</c>, polled every
    /// <see cref="Poll"/>), then an action card (a success with an action, the only kind "errors" could hide) is shown
    /// through <see cref="MainWindow.ShowToast(ToastKind, string, string?, string?, ToastAction?, object?)"/> and
    /// checked still up after <see cref="ActionWait"/>. Each toast records its <c>role</c>, the <c>operation</c>
    /// title raised, the event's <c>kind</c> and <c>title</c>, <c>raised</c>, <c>shown</c> (a card with exactly those
    /// texts, kind and owner is up: <see cref="ToastHost.QaFind"/>), <c>look</c> (the kind its icon's colour draws),
    /// <c>hasDetail</c>, <c>hasAction</c>, <c>hasCopy</c> and, for a card with a message, the Copy text built by the
    /// card's own builder: <c>copyHasTitle</c>, <c>copyHasHost</c> (the seeded URL's host and path kept) and
    /// <c>copyHasUserinfo</c> (a URL's userinfo or the seeded password left in it); then <c>autoDismiss</c>,
    /// <c>durationMs</c> or, for the action card, <c>stillShown</c> and <c>shownForMs</c>. <c>held</c>: the pointer
    /// held the cards' timers at some poll (the durations then run long).</item>
    /// <item><c>close</c>: with the last action card still up, a Welcome tab is opened (the window stays) and the repo
    /// tab closed as its close button closes it: <c>ownedBefore</c>, <c>ownedAfter</c> (the cards owned by its layout,
    /// at most <see cref="CloseLimit"/> after), <c>layoutClosed</c>, <c>closeMs</c>.</item>
    /// </list>
    /// Records kinds, titles, booleans, counts and timings only: never the seeded password, a message or a Copy text.
    /// <c>qa-data.sh check-toasts</c> grades the file.
    /// </summary>
    internal sealed class QaToastProbe
    {
        private const string Flag = "-HistqToastProbe";
        private const int RunningRuns = 3;

        /// <summary>The seeded stderr: git's refused sign-in naming a URL with userinfo.</summary>
        private const string SeededStderr =
            "remote: Invalid username or password.\nfatal: Authentication failed for 'https://qa:" + SeededPassword
            + "@host/qa.git/'\n";

        private const string SeededPassword = "secret";

        /// <summary>What the redacted message must still hold of the seeded URL.</summary>
        private const string SeededHost = "://host/qa.git/";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan LevelLimit = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan RunningHold = TimeSpan.FromMilliseconds(800);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

        /// <summary>The timed cards' longest wait: 6 s and some slack.</summary>
        private static readonly TimeSpan DismissLimit = TimeSpan.FromSeconds(9);

        /// <summary>How long the action card must stay: past a failure's 6 s.</summary>
        private static readonly TimeSpan ActionWait = TimeSpan.FromSeconds(6.5);

        private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(5);

        /// <summary>How long an exit waits for the ToastLevel restore (queued after the other preference writes).</summary>
        private static readonly TimeSpan RestoreLimit = TimeSpan.FromSeconds(3);

        private readonly string? _name;
        private readonly string? _flagError;
        private readonly ToastsResult _result = new();
        private readonly Stopwatch _clock = new();
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;
        private bool _stateDirMode;
        private WindowManager? _manager;

        /// <summary>What <see cref="_result"/>'s lists and close are changed (UI thread) and serialized
        /// (<see cref="Finish"/>, any thread) under.</summary>
        private readonly object _resultGate = new();

        /// <summary>The ToastLevel stored before the levels step; null until read. Set on the UI thread, read by
        /// <see cref="RestoreLevel"/> on any thread.</summary>
        private volatile string? _savedLevel;

        /// <summary>The restore's write once queued (<see cref="RestoreLevel"/>); null before.</summary>
        private Task? _restore;

        private readonly object _restoreGate = new();

        /// <summary>The toasts raised but not yet seen in an event, by the title of their operation. UI thread.</summary>
        private readonly Dictionary<string, ProbeToast> _awaiting = new(StringComparer.Ordinal);

        private QaToastProbe(string? name, string? flagError)
        {
            _name = name;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaToastProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            string? name = new LaunchFlags(arguments).String(Flag);
            bool valid = name is { Length: > 0 and <= 64 } && name[0] != '-'
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            return valid
                ? new QaToastProbe(name, null)
                : new QaToastProbe(null, $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'");
        }

        /// <summary>Runs the probe once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "toasts.json");
            _stateDirMode = paths.IsStateDirMode;
            _manager = windows;
            _result.Name = _name ?? string.Empty;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1);
            _ = RunAsync(windows, ready);
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            if (_flagError is not null)
            {
                await Task.Run(() => Finish(_flagError, 2));
                return;
            }

            if (!_stateDirMode)
            {
                await Task.Run(() => Finish(
                    $"{StatePaths.StateDirFlag} <dir> is required: the probe changes the ToastLevel preference and "
                    + "must not run on the real state folder", 2));
                return;
            }

            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                await ProbeAsync(windows);
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {error.Message}";
            }
            finally
            {
                // Before QaQuit waits for the preference writes, so the stored level is what is saved.
                await RestoreLevel();
            }

            if (failure is null && FailedChecks() is { Count: > 0 } failed)
                failure = "checks failed: " + string.Join(", ", failed);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1));
        }

        private async Task ProbeAsync(WindowManager windows)
        {
            (MainWindow window, RepoLayoutView layout) = await LayoutAsync(windows);
            Guid tab = window.Tabs.SelectedTabId ?? throw new InvalidOperationException("no tab is selected");
            RepoTabSession session = layout.QaSession;
            ToastHost host = window.QaToasts;
            _clock.Start();
            session.WriteFailed += OnWriteFailed;
            session.OperationSucceeded += OnSucceeded;
            try
            {
                _step = "running";
                for (int run = 1; run <= RunningRuns; run++)
                {
                    ProbeRunning running = await RunningAsync(window, session, $"QA toast running {run}");
                    lock (_resultGate)
                        _result.Running.Add(running);
                }

                _step = "level read";
                _savedLevel = await Task.Run(() => windows.Preferences.Get<string>(PrefKey.ToastLevel));
                foreach (string level in new[] { "all", "errors" })
                {
                    _step = "level " + level;
                    host.DismissOwned(layout);
                    ProbeLevel probed = await LevelAsync(windows, window, layout, host, level);
                    lock (_resultGate)
                        _result.Levels.Add(probed);
                }
            }
            finally
            {
                session.WriteFailed -= OnWriteFailed;
                session.OperationSucceeded -= OnSucceeded;
            }

            _step = "close";
            ProbeClose close = await CloseAsync(windows, window, layout, host, tab);
            lock (_resultGate)
                _result.Close = close;
        }

        /// <summary>The front window and its shown repo layout once its log is complete; throws when it failed or never
        /// came.</summary>
        internal static async Task<(MainWindow Window, RepoLayoutView Layout)> LayoutAsync(WindowManager windows)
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
                        return (window, layout);
                }

                await Task.Delay(Poll);
            }

            throw new TimeoutException($"no repo tab with a complete log was shown within {LoadLimit.TotalSeconds} s");
        }

        /// <summary>One click → running status timing: the operation started as a click starts it, the footer read in
        /// that turn, then frame by frame until it ended and the footer hid.</summary>
        private static async Task<ProbeRunning> RunningAsync(MainWindow window, RepoTabSession session, string title)
        {
            var result = new ProbeRunning
            {
                Operation = title,
                SpinnerDelayMs = Theme.PaletteResources.TimeSpan("SpinnerDelay").TotalMilliseconds,
            };
            await QaTabProbes.FramesAsync(2);
            var clock = new Stopwatch();
            TimeSpan? previous = null;
            int frames = 0;

            void OnRendering(object? sender, object e)
            {
                if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                    return;
                previous = args.RenderingTime;
                frames++;
                (string? shown, bool spinner) = window.QaRunningStatus;
                if (result.TitleFrame is null && shown is not null && shown.StartsWith(title, StringComparison.Ordinal))
                {
                    result.TitleFrame = frames;
                    result.TitleMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                }
                if (result.SpinnerMs is null && spinner)
                {
                    result.SpinnerMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                    result.SpinnerFrame = frames;
                }
            }

            CompositionTarget.Rendering += OnRendering;
            try
            {
                clock.Start();
                Task<bool> run = session.RunAsync(
                    new RepoOperation(title), (_, ct) => Task.Delay(RunningHold, ct));
                // The click's turn: nothing was drawn since the call.
                (string? atClick, bool spinnerAtClick) = window.QaRunningStatus;
                result.TitleAtClick = atClick is not null && atClick.StartsWith(title, StringComparison.Ordinal);
                result.SpinnerAtClick = spinnerAtClick;
                result.Done = await run;
                result.EndMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                await QaTabProbes.FramesAsync(2);
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
            }

            result.HiddenAfter = window.QaRunningStatus.Title is null;
            return result;
        }

        /// <summary>One level: its success, failure and warning through the session, timed until they close, then the
        /// action card kept past <see cref="ActionWait"/>.</summary>
        private async Task<ProbeLevel> LevelAsync(
            WindowManager windows, MainWindow window, RepoLayoutView layout, ToastHost host, string level)
        {
            var result = new ProbeLevel { Level = level };
            await windows.SetPreference(PrefKey.ToastLevel, level);
            var wait = Stopwatch.StartNew();
            bool errorsOnly = level == "errors";
            while (ToastHost.QaErrorsOnly != errorsOnly && wait.Elapsed < LevelLimit)
                await Task.Delay(Poll);
            result.LevelApplied = ToastHost.QaErrorsOnly == errorsOnly;
            if (!result.LevelApplied)
                throw new TimeoutException($"the toasts did not follow the level {level} within {LevelLimit.TotalSeconds} s");

            RepoTabSession session = layout.QaSession;
            ProbeToast success = Expect("success", $"QA toast success ({level})");
            await session.RunAsync(new RepoOperation(success.Operation) { ShowsSuccess = true }, (_, _) => Task.CompletedTask);
            Look(host, layout, success);
            ProbeToast failure = Expect("failure", $"QA toast failure ({level})");
            await session.RunAsync(
                new RepoOperation(failure.Operation), (_, _) => throw GitError.Auth(128, SeededStderr));
            Look(host, layout, failure);
            ProbeToast warning = Expect("warning", $"QA toast warning ({level})");
            await session.RunAsync(
                new RepoOperation(warning.Operation), (_, _) => Task.FromResult(true),
                _ => "QA toast warning detail");
            Look(host, layout, warning);
            ProbeToast[] timed = [success, failure, warning];
            result.Toasts.AddRange(timed);
            foreach (ProbeToast toast in timed)
                _awaiting.Remove(toast.Operation);

            // The cards close on their own: each timed from its event to the poll that no longer finds it.
            wait.Restart();
            while (wait.Elapsed < DismissLimit && timed.Any(toast => toast.Shown && toast.DurationMs is null))
            {
                await Task.Delay(Poll);
                result.Held |= host.QaHeld;
                foreach (ProbeToast toast in timed.Where(toast => toast.Shown && toast.DurationMs is null))
                {
                    if (!host.QaFind(toast.Kind, toast.Title, toast.Detail, toast.Message, layout).Shown)
                        toast.DurationMs = Math.Round(Now() - toast.EventMs, 1);
                }
            }

            foreach (ProbeToast toast in timed.Where(toast => toast.Shown))
                toast.AutoDismiss = toast.DurationMs is not null;

            // Raised alone: with the three above it would push the oldest out (at most 3 cards).
            var action = new ProbeToast
            {
                Role = "action",
                Operation = $"QA toast action ({level})",
                Kind = ToastKind.Success,
                Raised = true,
            };
            action.Title = action.Operation;
            action.EventMs = Now();
            window.ShowToast(ToastKind.Success, action.Title, null, null, new ToastAction("QA", () => false), layout);
            Look(host, layout, action);
            result.Toasts.Add(action);
            wait.Restart();
            while (wait.Elapsed < ActionWait && host.QaFind(action.Kind, action.Title, null, null, layout).Shown)
            {
                await Task.Delay(Poll);
                result.Held |= host.QaHeld;
            }

            action.StillShown = host.QaFind(action.Kind, action.Title, null, null, layout).Shown;
            action.ShownForMs = Math.Round(Now() - action.EventMs, 1);
            action.AutoDismiss = !action.StillShown;
            return result;
        }

        /// <summary>A toast about to be raised through the session: its event fills in its kind and texts.</summary>
        private ProbeToast Expect(string role, string operation)
        {
            var toast = new ProbeToast { Role = role, Operation = operation };
            _awaiting[operation] = toast;
            return toast;
        }

        /// <summary>The session's failure or warning (after the layout's handler made its card): its kind and texts.</summary>
        private void OnWriteFailed(WriteProblem problem)
        {
            string operation = problem.Kind == ToastKind.Failure && problem.Title.EndsWith(" failed", StringComparison.Ordinal)
                ? problem.Title[..^" failed".Length]
                : problem.Title;
            if (!_awaiting.TryGetValue(operation, out ProbeToast? toast))
                return;
            toast.Raised = true;
            toast.EventMs = Now();
            toast.Kind = problem.Kind;
            toast.Title = problem.Title;
            toast.Detail = problem.Detail;
            toast.Message = problem.Message;
        }

        /// <summary>The session's success (after the layout's handler).</summary>
        private void OnSucceeded(string title, string? detail)
        {
            if (!_awaiting.TryGetValue(title, out ProbeToast? toast))
                return;
            toast.Raised = true;
            toast.EventMs = Now();
            toast.Kind = ToastKind.Success;
            toast.Title = title;
        }

        /// <summary>What the card of <paramref name="toast"/> shows now, if it is up; its Copy text checked here and
        /// never kept.</summary>
        private static void Look(ToastHost host, RepoLayoutView layout, ProbeToast toast)
        {
            toast.HasDetail = !string.IsNullOrWhiteSpace(toast.Detail);
            if (!toast.Raised)
                return;
            (bool shown, ToastKind? look, bool hasAction, string? copy) =
                host.QaFind(toast.Kind, toast.Title, toast.Detail, toast.Message, layout);
            toast.Shown = shown;
            if (!shown)
                return;
            toast.Look = look?.ToString();
            toast.HasAction = hasAction;
            toast.HasCopy = copy is not null;
            if (copy is null)
                return;
            toast.CopyHasTitle = copy.StartsWith(DisplayText.Sanitize(toast.Title), StringComparison.Ordinal);
            toast.CopyHasHost = copy.Contains(SeededHost, StringComparison.Ordinal);
            toast.CopyHasUserinfo = copy.Contains(SeededPassword, StringComparison.Ordinal)
                || !string.Equals(DisplayText.RedactUrlCredentials(copy), copy, StringComparison.Ordinal);
        }

        /// <summary>The repo tab closed as its close button closes it, a Welcome tab opened first so the window stays;
        /// then its layout's cards until none is left (at most <see cref="CloseLimit"/>).</summary>
        private static async Task<ProbeClose> CloseAsync(
            WindowManager windows, MainWindow window, RepoLayoutView layout, ToastHost host, Guid tab)
        {
            var result = new ProbeClose { OwnedBefore = host.QaOwned(layout) };
            window.Apply(model => model.OpenTab(null));
            var clock = Stopwatch.StartNew();
            await windows.CloseTabsAsync(window, [tab], model => model.CloseTab(tab));
            while (clock.Elapsed < CloseLimit && (!layout.QaClosed || host.QaOwned(layout) > 0))
                await Task.Delay(Poll);
            result.CloseMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            result.OwnedAfter = host.QaOwned(layout);
            result.LayoutClosed = layout.QaClosed;
            result.TabGone = window.Tabs.Tabs.All(other => other.Id != tab);
            return result;
        }

        private double Now() => _clock.Elapsed.TotalMilliseconds;

        /// <summary>The checks of <c>qa-data.sh check-toasts</c> in short, for the exit code; the grader is the
        /// verdict.</summary>
        private List<string> FailedChecks()
        {
            var failed = new List<string>();
            if (_result.Running.Count != RunningRuns || _result.Running.Any(run =>
                    !run.Done || !run.TitleAtClick || run.SpinnerAtClick || run.TitleFrame != 1
                    || run.SpinnerMs is not { } spinner || spinner < run.SpinnerDelayMs || !run.HiddenAfter))
            {
                failed.Add("running");
            }

            if (_result.Levels.Count != 2)
                failed.Add("levels");
            foreach (ProbeLevel level in _result.Levels)
            {
                bool errors = level.Level == "errors";
                foreach (ProbeToast toast in level.Toasts)
                {
                    bool hidden = errors && toast.Role == "success";
                    bool ok = toast.Raised && toast.Shown != hidden && (hidden || toast.Look == toast.Kind.ToString())
                        && toast.Role switch
                        {
                            "success" => hidden || toast.DurationMs is >= 2700 and <= 4500,
                            "failure" => toast.HasDetail && toast.HasCopy && toast.CopyHasHost == true
                                && toast.CopyHasUserinfo == false && toast.DurationMs is >= 5700 and <= 7500,
                            "warning" => toast.HasDetail && toast.DurationMs is >= 5700 and <= 7500,
                            _ => toast.HasAction && toast.StillShown == true,
                        };
                    if (!ok)
                        failed.Add($"{level.Level}.{toast.Role}");
                }
            }

            if (_result.Close is not { OwnedBefore: > 0, OwnedAfter: 0, LayoutClosed: true })
                failed.Add("close");
            return failed;
        }

        /// <summary>Puts back the ToastLevel read before the levels step, once (nothing before that read): queued after
        /// every preference write, so the probe's own level never outlives it. A later call gets the same write, so
        /// <see cref="Finish"/> also waits for a restore still queued. The task never faults.</summary>
        private Task RestoreLevel()
        {
            lock (_restoreGate)
            {
                if (_restore is null && _savedLevel is { } saved && _manager is { } manager)
                    _restore = manager.SetPreference(PrefKey.ToastLevel, saved);
                return _restore ?? Task.CompletedTask;
            }
        }

        /// <summary>Puts the stored ToastLevel back when the run did not (the watchdog, an unhandled exception), writes
        /// toasts.json (with <paramref name="error"/>, sanitized; a snapshot taken under <see cref="_resultGate"/>), then
        /// exits with <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(string? error, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                if (!RestoreLevel().Wait(RestoreLimit))
                    Trace.WriteLine("Histq: the toast probe's ToastLevel restore still running at exit");
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: the toast probe's ToastLevel not restored: {failure.GetType().Name}");
            }

            try
            {
                string text;
                lock (_resultGate)
                {
                    _result.Error = error is null
                        ? null
                        : DisplayText.Sanitize(DisplayText.RedactUrlCredentials(error), 500)
                            .Replace(SeededPassword, "REMOVED", StringComparison.Ordinal);
                    _result.Ok = error is null;
                    text = JsonSerializer.Serialize(_result, QaFlags.JsonOptions);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, text);
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>toasts.json: kinds, titles, booleans, counts and timings; never a message or a Copy text.</summary>
        private sealed class ToastsResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public string Name { get; set; } = string.Empty;
            public List<ProbeRunning> Running { get; set; } = [];
            public List<ProbeLevel> Levels { get; set; } = [];
            public ProbeClose? Close { get; set; }
        }

        private sealed class ProbeRunning
        {
            public string Operation { get; set; } = string.Empty;
            public bool Done { get; set; }
            public bool TitleAtClick { get; set; }
            public bool SpinnerAtClick { get; set; }
            public int? TitleFrame { get; set; }
            public double? TitleMs { get; set; }
            public double? SpinnerMs { get; set; }
            public int? SpinnerFrame { get; set; }
            public double SpinnerDelayMs { get; set; }
            public double? EndMs { get; set; }
            public bool HiddenAfter { get; set; }
        }

        private sealed class ProbeLevel
        {
            public string Level { get; set; } = string.Empty;
            public bool LevelApplied { get; set; }
            public bool Held { get; set; }
            public List<ProbeToast> Toasts { get; set; } = [];
        }

        private sealed class ProbeToast
        {
            public string Role { get; set; } = string.Empty;
            public string Operation { get; set; } = string.Empty;

            [JsonConverter(typeof(JsonStringEnumConverter<ToastKind>))]
            public ToastKind Kind { get; set; }

            public string Title { get; set; } = string.Empty;
            public bool Raised { get; set; }
            public bool Shown { get; set; }
            public string? Look { get; set; }
            public bool HasDetail { get; set; }
            public bool HasAction { get; set; }
            public bool HasCopy { get; set; }
            public bool? CopyHasTitle { get; set; }
            public bool? CopyHasHost { get; set; }
            public bool? CopyHasUserinfo { get; set; }
            public bool? AutoDismiss { get; set; }
            public double? DurationMs { get; set; }
            public bool? StillShown { get; set; }
            public double? ShownForMs { get; set; }

            /// <summary>The probe's clock at the toast's event. Not written.</summary>
            [JsonIgnore]
            public double EventMs { get; set; }

            /// <summary>The event's detail and message, to find the card. Never written.</summary>
            [JsonIgnore]
            public string? Detail { get; set; }

            [JsonIgnore]
            public string? Message { get; set; }
        }

        private sealed class ProbeClose
        {
            public int OwnedBefore { get; set; }
            public int OwnedAfter { get; set; }
            public bool LayoutClosed { get; set; }
            public bool TabGone { get; set; }
            public double CloseMs { get; set; }
        }
    }

    /// <summary>
    /// <c>-HistqSyncProbe &lt;name&gt;</c> (QA builds only; with a repo tab, e.g. <c>-HistqOpen &lt;fresh fx-ops
    /// copy&gt;</c>; run it alone): the phase-6 Pull and Push flows of the installed app, on the front window's selected
    /// repo tab once its log is complete, each run through the session's own call and, where the footer's timing is
    /// measured, through the Sync capsule button's click (its <c>ButtonAutomationPeer</c> invoke runs the same Click
    /// handler a press runs), written to <c>&lt;stateDir&gt;\Probes\sync.json</c>, then the process quits as File › Exit
    /// saves and exits (0 when every check passes, 1 otherwise or when a step threw, 2 for a bad name or no QA state
    /// folder, 3 when not done in 5 minutes). <c>-HistqStateDir &lt;dir&gt;</c> (or <c>HISTQ_DATA_ROOT</c>) is required:
    /// the pull step changes the PullMode preference (put back before the exit, also after a failed step, the watchdog
    /// or an unhandled exception, as far as the exit lets it).
    /// <para>Preconditions (checked first, <c>preconditions</c>; any miss fails the run before a write): HEAD on a
    /// branch whose upstream is <c>origin/&lt;same name&gt;</c>, the branch at its remote-tracking commit, a clean tree
    /// (no staged, unstaged or conflicted entry: a dirty one takes the auto-stash path), <c>origin</c>'s URL a local
    /// bare repository (a path or a <c>file://</c> URL, e.g. <c>C:\HistqQA\remote.git</c>; the probe moves its branch
    /// itself), that bare repository's branch ahead of the local one (the fixture's "one extra commit"), and auto-fetch
    /// off (AutoFetchMinutes not an offered interval, e.g. <c>preferences.json</c> <c>{"autoFetchMinutes":0}</c>: a
    /// fetch between the remote's move and the rejected push would turn its hint into the offer).</para>
    /// Steps, in order (every commit is a <c>commit-tree</c> of its parent's tree, so the tree stays clean; the identity
    /// is the repo's <c>user.name</c> / <c>user.email</c>, else "Histq QA" / <c>qa@histq.invalid</c>):
    /// <list type="number">
    /// <item><c>pull</c>: PullMode set to <c>fastForwardOnly</c> (read back), then the Pull button clicked (the preferred
    /// mode): HEAD moves to the remote's commit, the remote-tracking ref too.</item>
    /// <item><c>push</c>: a new local commit on the branch (<c>update-ref</c>), once the tab shows it 1 ahead, the Push
    /// button clicked: the remote's branch moves to it.</item>
    /// <item><c>push-rejected</c>: the bare repository's branch moved on by a commit of its own (<c>commit-tree</c> and
    /// <c>update-ref</c> run in the bare repository, so the fixture's remote-tracking ref stays stale) and a different
    /// local commit made: the Push button clicked, git refuses it as not a fast-forward and, the branch not behind its
    /// stale remote-tracking ref, no offer is asked: the failure toast with the push hint; the remote unchanged.</item>
    /// <item><c>fetch</c>: Fetch All (the session call the Fetch button makes), until the tab shows the branch 1 ahead
    /// and 1 behind.</item>
    /// <item><c>push-lease</c>: the Push button clicked again, the sync prompt answered Force Push when it is the Force
    /// Push offer (its secondary button "Pull"): the push with a lease on the fetched commit replaces the remote's
    /// commit.</item>
    /// <item><c>push-new-branch</c>: a new local branch <c>histq-sync-&lt;name&gt;-&lt;hex&gt;</c> (no upstream, unique
    /// per run) pushed as the branch menu's Push does (<see cref="RepoTabSession.PushAsync"/>), the first-push dialog
    /// answered (the request's default remote, the same name, upstream on): the remote gets the branch, its upstream is
    /// set. The branch stays, locally and on the remote.</item>
    /// </list>
    /// The prompts (<see cref="RepoTabSession.AskSync"/>, <see cref="RepoTabSession.AskPushNewBranch"/>) are answered by
    /// the probe instead of their dialogs, at once (a completed task), and recorded; any other prompt is answered "no
    /// answer" (null, as Esc). The session's own delegates are put back afterwards. Each step records <c>before</c> and
    /// <c>after</c> (<c>head</c>, <c>branch</c>, <c>tracking</c>, <c>remote</c> from <c>ls-remote</c>, <c>upstream</c>),
    /// the commits the probe <c>made</c>, its <c>toasts</c> (kind, title, detail: the success outcome or the failure's
    /// hint, git's message), the <c>errorKinds</c> each failed operation threw (also a rejection turned into an offer),
    /// the <c>prompts</c> asked and their answers, the first-push request, and <c>timing</c>: <c>titleAtClick</c> (the
    /// footer's running status read in the click's own turn shows the operation), <c>runningChangedFrames</c> and
    /// <c>runningChangedMs</c> (frames drawn and time from the click to the session's first RunningChanged for it: 0
    /// frames when the click's handler ran in its turn), <c>titleFrame</c> and <c>titleMs</c> (the first frame showing
    /// it), <c>spinnerMs</c>; then <c>failed</c>, the checks the step missed. Every text recorded is sanitized with URL
    /// credentials removed.
    /// </summary>
    internal sealed class QaSyncProbe
    {
        private const string Flag = "-HistqSyncProbe";
        private const string Remote = "origin";
        private const string PullModeValue = "fastForwardOnly";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan ShownLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan GitLimit = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan RestoreLimit = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

        private readonly string? _name;
        private readonly string? _flagError;
        private readonly SyncResult _result = new();
        private string _file = string.Empty;
        private string _step = "load";
        private int _finished;
        private bool _stateDirMode;
        private WindowManager? _manager;

        /// <summary>What <see cref="_result"/> is changed (UI thread) and serialized (<see cref="Finish"/>, any thread)
        /// under.</summary>
        private readonly object _resultGate = new();

        /// <summary>The PullMode stored before the pull step; null until read.</summary>
        private volatile string? _savedPullMode;

        private Task? _restore;
        private readonly object _restoreGate = new();

        /// <summary>The step running: the events, prompts and errors go to it. UI thread.</summary>
        private SyncStep? _current;

        /// <summary>The titles that end <see cref="_current"/>'s wait (a toast whose title starts with one); null: the
        /// step ends with its own call's task. UI thread.</summary>
        private string[]? _endsOn;

        private TaskCompletionSource? _ended;

        /// <summary>The answer of a sync prompt in the step running. UI thread.</summary>
        private Func<SyncPrompt, ConfirmChoice?> _answer = _ => null;

        private QaSyncProbe(string? name, string? flagError)
        {
            _name = name;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaSyncProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            string? name = new LaunchFlags(arguments).String(Flag);
            bool valid = name is { Length: > 0 and <= 64 } && name[0] != '-'
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            return valid
                ? new QaSyncProbe(name, null)
                : new QaSyncProbe(null, $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'");
        }

        /// <summary>Runs the probe once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "sync.json");
            _stateDirMode = paths.IsStateDirMode;
            _manager = windows;
            _result.Name = _name ?? string.Empty;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1);
            _ = RunAsync(windows, ready);
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            if (_flagError is not null)
            {
                await Task.Run(() => Finish(_flagError, 2));
                return;
            }

            if (!_stateDirMode)
            {
                await Task.Run(() => Finish(
                    $"{StatePaths.StateDirFlag} <dir> is required: the probe changes the PullMode preference and must "
                    + "not run on the real state folder", 2));
                return;
            }

            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                await ProbeAsync(windows);
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {error.Message}";
                lock (_resultGate)
                    _result.FailedStep = _step;
            }
            finally
            {
                // Before QaQuit waits for the preference writes, so the stored mode is what is saved.
                await RestorePullMode();
            }

            if (failure is null && FailedChecks() is { Count: > 0 } failed)
                failure = "checks failed: " + string.Join(", ", failed);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1));
        }

        private async Task ProbeAsync(WindowManager windows)
        {
            (MainWindow window, RepoLayoutView layout) = await QaToastProbe.LayoutAsync(windows);
            RepoTabSession session = layout.QaSession;
            if (!ReferenceEquals(window.SelectedSession, session))
                throw new InvalidOperationException("the command bar does not follow the shown repo tab's session");
            if (session.QaGit is not ({ } runner, { } environment))
                throw new InvalidOperationException("the session has no git runner");
            var git = new SyncGit(runner, environment, session.WorktreeRoot);
            Shell.CommandBar bar = window.QaCommandBar;

            _step = "profile";
            if (await Task.WhenAny(session.ProfileResolved, Task.Delay(StepLimit)) != session.ProfileResolved)
                throw new TimeoutException($"the tab's profile was not bound within {StepLimit.TotalMinutes} minutes");
            await QaRepoProbes.OpIdleAsync(session, "the start");

            Func<SyncPrompt, Task<ConfirmChoice?>>? askSync = session.AskSync;
            Func<PushNewBranchRequest, Task<PushNewBranchAnswer?>>? askPushNewBranch = session.AskPushNewBranch;
            session.AskSync = AskSync;
            session.AskPushNewBranch = AskPushNewBranch;
            session.WriteFailed += OnWriteFailed;
            session.OperationSucceeded += OnSucceeded;
            session.QaOperationFailed += OnOperationFailed;
            try
            {
                await StepsAsync(windows, window, session, git, bar);
            }
            finally
            {
                session.AskSync = askSync;
                session.AskPushNewBranch = askPushNewBranch;
                session.WriteFailed -= OnWriteFailed;
                session.OperationSucceeded -= OnSucceeded;
                session.QaOperationFailed -= OnOperationFailed;
            }
        }

        private async Task StepsAsync(
            WindowManager windows, MainWindow window, RepoTabSession session, SyncGit git, Shell.CommandBar bar)
        {
            _step = "preconditions";
            (string branch, string bare, (string Name, string Email) identity) =
                await PreconditionsAsync(windows, session, git);
            string name = _name!;
            string upstream = $"{Remote}/{branch}";

            // 1. Pull (fast-forward only) through the Pull button: the preferred mode.
            _step = "pull";
            _savedPullMode = await Task.Run(() => windows.Preferences.Get<string>(PrefKey.PullMode));
            await windows.SetPreference(PrefKey.PullMode, PullModeValue);
            bool modeSet = string.Equals(
                await Task.Run(() => windows.Preferences.Get<string>(PrefKey.PullMode)), PullModeValue,
                StringComparison.Ordinal);
            SyncStep pull = NewStep("pull", "Pull button (PullMode fastForwardOnly)", branch);
            pull.PullModeSet = modeSet;
            if (!modeSet)
                throw new InvalidOperationException("the PullMode preference did not read back as " + PullModeValue);
            await StepAsync(pull, window, session, git, "Pull", ["Pull"], await ClickWhenEnabledAsync(bar.QaPullButton, pull));
            await RestorePullMode();

            // 2. A new local commit, pushed through the Push button.
            _step = "push";
            string pulled = pull.After?.Head ?? throw new InvalidOperationException("no HEAD after the pull");
            string pushed = await git.CommitAsync(identity, pulled, $"histq sync probe {name}: push");
            await git.UpdateRefAsync("refs/heads/" + branch, pushed, pulled);
            await WaitShownAsync(session, refs => Local(refs, branch) is { Ahead: 1, Behind: 0 } local
                && local.Commit == pushed, "the new commit 1 ahead");
            SyncStep push = NewStep("push", "Push button", branch);
            push.Made = [pushed];
            await StepAsync(push, window, session, git, PushTitle(session, branch), ["Push ", "Force push "],
                await ClickWhenEnabledAsync(bar.QaPushButton, push));

            // 3. The remote moved on, a different local commit: rejected, the hint (the remote-tracking ref is stale).
            _step = "push-rejected";
            string remoteMoved = await git.BareCommitAsync(bare, identity, pushed, $"histq sync probe {name}: remote");
            await git.BareUpdateRefAsync(bare, "refs/heads/" + branch, remoteMoved, pushed);
            string diverged = await git.CommitAsync(identity, pushed, $"histq sync probe {name}: local");
            await git.UpdateRefAsync("refs/heads/" + branch, diverged, pushed);
            await WaitShownAsync(session, refs => Local(refs, branch) is { Ahead: 1, Behind: 0 } local
                && local.Commit == diverged && Tracking(refs, upstream)?.Commit == pushed, "the diverged commit 1 ahead");
            SyncStep rejected = NewStep("push-rejected", "Push button", branch);
            rejected.Made = [remoteMoved, diverged];
            _answer = _ => null;
            await StepAsync(rejected, window, session, git, PushTitle(session, branch), ["Push ", "Force push "],
                await ClickWhenEnabledAsync(bar.QaPushButton, rejected));

            // 4. Fetch All: the branch now 1 ahead and 1 behind its remote-tracking ref.
            _step = "fetch";
            SyncStep fetch = NewStep("fetch", "FetchAllAsync (the Fetch button's call)", branch);
            await StepAsync(fetch, window, session, git, "Fetch", null, () => session.FetchAllAsync());
            await WaitShownAsync(session, refs => Local(refs, branch) is { Ahead: 1, Behind: 1 }
                && Tracking(refs, upstream)?.Commit == remoteMoved, "the branch 1 ahead and 1 behind");
            fetch.Shown = true;

            // 5. Push again: the Force Push offer accepted, the lease push replaces the remote's commit.
            _step = "push-lease";
            SyncStep lease = NewStep("push-lease", "Push button, Force Push offer answered Force Push", branch);
            _answer = prompt => prompt.Secondary == "Pull"
                && prompt.Title.ToString().StartsWith("Force push ", StringComparison.Ordinal)
                    ? ConfirmChoice.Primary
                    : null;
            await StepAsync(lease, window, session, git, PushTitle(session, branch), ["Force push ", "Push "],
                await ClickWhenEnabledAsync(bar.QaPushButton, lease));
            _answer = _ => null;

            // 6. A new branch's first push, as the branch menu's Push: the first-push dialog answered.
            _step = "push-new-branch";
            string probeBranch = $"histq-sync-{name}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
            lock (_resultGate)
                _result.ProbeBranch = probeBranch;
            if (await git.LsRemoteAsync(probeBranch) is not null)
                throw new InvalidOperationException("the remote already has the probe's branch");
            await git.TextAsync("branch", "--no-track", probeBranch, diverged);
            await WaitShownAsync(session, refs => Local(refs, probeBranch) is { Upstream: null }, "the new branch");
            SyncStep first = NewStep("push-new-branch", "PushAsync (the branch menu's Push), first-push dialog answered",
                probeBranch);
            await StepAsync(first, window, session, git, $"Push {probeBranch} to {Remote}/{probeBranch}",
                ["Push "], () => session.PushAsync(probeBranch));
        }

        /// <summary>Checks what the run needs before any write (<c>preconditions</c>); throws on the first miss after
        /// recording all. The branch, the bare repository's folder and the commit identity.</summary>
        private async Task<(string Branch, string Bare, (string Name, string Email) Identity)> PreconditionsAsync(
            WindowManager windows, RepoTabSession session, SyncGit git)
        {
            var pre = new SyncPreconditions();
            lock (_resultGate)
                _result.Preconditions = pre;
            string? branch = (session.ShownRefs?.Head as Head.Branch)?.Name;
            pre.Branch = branch is null ? null : Shown(branch);
            if (branch is null)
                throw new InvalidOperationException("HEAD is not on a branch");
            lock (_resultGate)
                _result.Branch = Shown(branch);
            string? upstream = await git.UpstreamAsync(branch);
            pre.Upstream = upstream is null ? null : Shown(upstream);
            pre.UpstreamIsOrigin = upstream == $"refs/remotes/{Remote}/{branch}";
            pre.DefaultRemote = session.DefaultRemote is { } remote ? Shown(remote) : null;

            string url = (await git.TextAsync("remote", "get-url", Remote)).Trim();
            pre.OriginUrl = Shown(url);
            string? bare = LocalFolder(url, git.Root);
            pre.OriginLocal = bare is not null;
            pre.OriginBare = bare is not null
                && string.Equals((await git.BareTextAsync(bare, "rev-parse", "--is-bare-repository")).Trim(), "true",
                    StringComparison.Ordinal);

            string? local = await git.RevAsync("refs/heads/" + branch);
            string? tracking = await git.RevAsync($"refs/remotes/{Remote}/{branch}");
            string? remoteTip = await git.LsRemoteAsync(branch);
            pre.InSync = local is not null && local == tracking;
            pre.RemoteAhead = bare is not null && local is not null && remoteTip is not null && remoteTip != local
                && await git.BareIsAncestorAsync(bare, local, remoteTip);
            WorkingStatus? status = session.ShownStatus;
            pre.CleanTree = status is null
                || (status.Staged.Count == 0 && status.Unstaged.Count == 0 && status.Conflicted.Count == 0);
            // An auto-fetch between the remote's move and the rejected push would turn its hint into the offer.
            int autoFetch = await Task.Run(() => windows.Preferences.Get<int>(PrefKey.AutoFetchMinutes));
            pre.AutoFetchOff = !RepoTabSession.OfferedAutoFetchMinutes.Contains(autoFetch);

            var missing = new List<string>();
            if (!pre.UpstreamIsOrigin)
                missing.Add($"the branch's upstream is not {Remote}/{branch}");
            if (!pre.OriginLocal || !pre.OriginBare)
                missing.Add($"{Remote}'s URL is not a local bare repository");
            if (!pre.InSync)
                missing.Add("the branch is not at its remote-tracking commit");
            if (!pre.RemoteAhead)
                missing.Add($"{Remote}'s branch is not ahead of the local one");
            if (!pre.CleanTree)
                missing.Add("the tree has staged, unstaged or conflicted changes");
            if (pre.DefaultRemote != Remote)
                missing.Add($"the tab's default remote is not {Remote}");
            if (!pre.AutoFetchOff)
                missing.Add("auto-fetch is on (seed preferences.json with autoFetchMinutes 0)");
            pre.Ok = missing.Count == 0;
            if (missing.Count > 0)
                throw new InvalidOperationException(string.Join("; ", missing));

            string userName = (await git.ConfigAsync("user.name")) ?? "Histq QA";
            string userEmail = (await git.ConfigAsync("user.email")) ?? "qa@histq.invalid";
            return (branch, bare!, (userName, userEmail));
        }

        private SyncStep NewStep(string id, string via, string branch)
        {
            var step = new SyncStep { Id = id, Via = via, Branch = Shown(branch) };
            step.RawBranch = branch;
            lock (_resultGate)
                _result.Steps.Add(step);
            return step;
        }

        /// <summary>The Push button's operation title for <paramref name="branch"/> (RunPushAsync's).</summary>
        private static string PushTitle(RepoTabSession session, string branch) =>
            session.PushTargetOf(branch) is { RemoteBranch: { } remoteBranch } target
                ? $"Push {branch} to {target.Remote}/{remoteBranch}"
                : $"Push {branch}";

        /// <summary>A click on <paramref name="button"/> as a press makes it: its automation peer's invoke raises Click
        /// (refused, with the reason, when the button is off).</summary>
        private static Func<Task?> Click(Microsoft.UI.Xaml.Controls.Button button, SyncStep step) => () =>
        {
            step.Timing.EnabledAtClick = button.IsEnabled;
            if (!button.IsEnabled)
                throw new InvalidOperationException($"the {button.Name} is off");
            new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(button).Invoke();
            return null;
        };

        /// <summary><see cref="Click"/> once <paramref name="button"/> is on (at most <see cref="ShownLimit"/>: the bar
        /// follows the session's data).</summary>
        private static async Task<Func<Task?>> ClickWhenEnabledAsync(Microsoft.UI.Xaml.Controls.Button button, SyncStep step)
        {
            var clock = Stopwatch.StartNew();
            while (!button.IsEnabled && clock.Elapsed < ShownLimit)
                await Task.Delay(Poll);
            return Click(button, step);
        }

        /// <summary>
        /// One step: the refs before, then <paramref name="act"/> (a click, or a session call whose task it returns) with
        /// the footer watched from that turn (<see cref="ClickWatch"/>), then the wait for its end: the first toast whose
        /// title starts with one of <paramref name="endsOn"/> (null: the call's task), the tab idle again, the refs
        /// after. A step that does not end within <see cref="StepLimit"/> throws.
        /// </summary>
        private async Task StepAsync(
            SyncStep step, MainWindow window, RepoTabSession session, SyncGit git, string expectedTitle,
            string[]? endsOn, Func<Task?> act)
        {
            step.Timing.ExpectedTitle = Shown(expectedTitle);
            step.Before = await RefsAsync(git, step.RawBranch);
            await QaTabProbes.FramesAsync(2);
            var clock = Stopwatch.StartNew();
            _ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _endsOn = endsOn;
            _current = step;
            Task? call;
            using (var watch = new ClickWatch(window, session, expectedTitle, step.Timing))
            {
                watch.Start();
                call = act();
                watch.AtClick();
                Task end = endsOn is null ? call ?? Task.CompletedTask : _ended.Task;
                if (await Task.WhenAny(end, Task.Delay(StepLimit)) != end)
                    throw new TimeoutException($"{step.Id} did not end within {StepLimit.TotalMinutes} minutes");
                if (call is Task<bool> returned)
                {
                    if (await Task.WhenAny(returned, Task.Delay(StepLimit)) != returned)
                        throw new TimeoutException($"{step.Id}'s call did not return within {StepLimit.TotalMinutes} minutes");
                    step.Returned = await returned;
                }

                step.Ended = true;
                await QaRepoProbes.OpIdleAsync(session, step.Id);
                await QaTabProbes.FramesAsync(2);
            }

            _current = null;
            _endsOn = null;
            step.Ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            step.After = await RefsAsync(git, step.RawBranch);
        }

        /// <summary>The probe's sync prompt: recorded, answered by <see cref="_answer"/> at once.</summary>
        private Task<ConfirmChoice?> AskSync(SyncPrompt prompt)
        {
            ConfirmChoice? answer = _answer(prompt);
            _current?.Prompts.Add(new SyncPromptRecord
            {
                Title = Shown(prompt.Title.ToString()),
                Button = Shown(prompt.Button),
                Secondary = prompt.Secondary is { } secondary ? Shown(secondary) : null,
                Answer = answer?.ToString() ?? "none",
            });
            return Task.FromResult(answer);
        }

        /// <summary>The probe's first-push dialog: recorded, answered at once with the request's default remote, the
        /// same name and upstream on (none without a default remote).</summary>
        private Task<PushNewBranchAnswer?> AskPushNewBranch(PushNewBranchRequest request)
        {
            PushNewBranchAnswer? answer = request.DefaultRemote is { } remote
                ? new PushNewBranchAnswer(remote, request.Branch, true)
                : null;
            if (_current is { } step)
            {
                step.PushNewBranch = new SyncPushNewBranch
                {
                    Branch = Shown(request.Branch),
                    Remotes = [.. request.Remotes.Select(Shown)],
                    DefaultRemote = request.DefaultRemote is { } shown ? Shown(shown) : null,
                    AnswerRemote = answer is null ? null : Shown(answer.Remote),
                    AnswerBranch = answer is null ? null : Shown(answer.RemoteBranch),
                    AnswerSetUpstream = answer?.SetUpstream,
                };
            }

            return Task.FromResult(answer);
        }

        private void OnWriteFailed(WriteProblem problem) => Toast(problem.Kind, problem.Title, problem.Detail, problem.Message);

        private void OnSucceeded(string title, string? detail) => Toast(ToastKind.Success, title, detail, null);

        /// <summary>A toast of the step running: recorded; the step's end when its title starts with one of
        /// <see cref="_endsOn"/>.</summary>
        private void Toast(ToastKind kind, string title, string? detail, string? message)
        {
            if (_current is not { } step)
                return;
            step.Toasts.Add(new SyncToast
            {
                Kind = kind.ToString(),
                Title = Shown(title),
                Detail = detail is null ? null : Shown(detail),
                Message = message is null ? null : Shown(message),
                Ms = step.Timing.Since(),
            });
            if (_endsOn is { } ends && ends.Any(prefix => title.StartsWith(prefix, StringComparison.Ordinal)))
                _ended?.TrySetResult();
        }

        /// <summary>A failed operation's exception (<see cref="RepoTabSession.QaOperationFailed"/>), also one an offer
        /// takes over: its kind.</summary>
        private void OnOperationFailed(string operation, Exception error) =>
            _current?.ErrorKinds.Add(new SyncError { Operation = Shown(operation), Kind = ErrorKind(error) });

        private static string ErrorKind(Exception error) => error switch
        {
            GitError gitError => "GitError." + gitError.Kind,
            GitOperationError operationError => "GitOperationError." + operationError.Kind,
            NetworkTokenWithheld withheld => "NetworkTokenWithheld." + withheld.Reason.GetType().Name,
            _ => error.GetType().Name,
        };

        /// <summary>Waits until the tab's refs as handed out satisfy <paramref name="shown"/>; throws after
        /// <see cref="ShownLimit"/>.</summary>
        private static async Task WaitShownAsync(RepoTabSession session, Func<Refs, bool> shown, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!(session.ShownRefs is { } refs && shown(refs)))
            {
                if (clock.Elapsed > ShownLimit)
                    throw new TimeoutException($"the tab did not show {what} within {ShownLimit.TotalSeconds} s");
                await Task.Delay(Poll);
            }
        }

        private static LocalBranch? Local(Refs refs, string branch) =>
            refs.LocalBranches.FirstOrDefault(local => string.Equals(local.Name, branch, StringComparison.Ordinal));

        private static RemoteBranch? Tracking(Refs refs, string name) =>
            refs.RemoteBranches.FirstOrDefault(remote => string.Equals(remote.Name, name, StringComparison.Ordinal));

        /// <summary>HEAD, the branch, its remote-tracking ref, the remote's branch (<c>ls-remote</c>) and the branch's
        /// upstream.</summary>
        private static async Task<SyncRefs> RefsAsync(SyncGit git, string branch) => new()
        {
            Head = await git.RevAsync("HEAD"),
            Branch = await git.RevAsync("refs/heads/" + branch),
            Tracking = await git.RevAsync($"refs/remotes/{Remote}/{branch}"),
            Remote = await git.LsRemoteAsync(branch),
            Upstream = await git.UpstreamAsync(branch) is { } upstream ? Shown(upstream) : null,
        };

        /// <summary>The folder of a local remote URL (a fully qualified path, a <c>file://</c> URL, or a path relative to
        /// the worktree <paramref name="root"/> as git reads one) when it exists; null otherwise (any other URL).</summary>
        private static string? LocalFolder(string url, string root)
        {
            string? path = url.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                ? Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.LocalPath : null
                : Path.IsPathFullyQualified(url) ? url
                : url.Length > 0 && !url.Contains(':', StringComparison.Ordinal) && !Path.IsPathRooted(url)
                    ? Path.Combine(root, url)
                    : null;
            return path is not null && Directory.Exists(path) ? Path.GetFullPath(path) : null;
        }

        private static string Shown(string text) => DisplayText.Sanitize(DisplayText.RedactUrlCredentials(text), 500);

        /// <summary>The checks, each step's misses in its <c>failed</c>; the names of the steps that missed any.</summary>
        private List<string> FailedChecks()
        {
            lock (_resultGate)
            {
                var failed = new List<string>();
                if (_result.Preconditions is not { Ok: true })
                    failed.Add("preconditions");
                string hint = RepoTabSession.PushFailureHint(GitError.NonFastForward(1, string.Empty)) ?? string.Empty;
                SyncStep? pull = Find("pull");
                SyncStep? push = Find("push");
                SyncStep? rejected = Find("push-rejected");
                SyncStep? fetch = Find("fetch");
                SyncStep? lease = Find("push-lease");
                SyncStep? first = Find("push-new-branch");
                if (pull is null || push is null || rejected is null || fetch is null || lease is null || first is null)
                    failed.Add("steps");

                if (pull is not null)
                {
                    Check(pull, "pullModeSet", pull.PullModeSet == true);
                    Check(pull, "success", pull.Toasts.Any(toast => toast is { Kind: "Success", Title: "Pull" }));
                    Check(pull, "headMoved", pull.Before?.Remote is { } remote && pull.Before.Head != remote
                        && pull.After?.Head == remote);
                    Check(pull, "trackingMoved", pull.After?.Tracking is { } tracking && tracking == pull.Before?.Remote);
                    CheckClickFrame(pull);
                }

                if (push is not null)
                {
                    string? made = push.Made?.FirstOrDefault();
                    Check(push, "success", push.Toasts.Any(toast => toast.Kind == "Success")
                        && push.Toasts.All(toast => toast.Kind == "Success"));
                    Check(push, "remoteMoved", made is not null && push.Before?.Remote != made && push.After?.Remote == made);
                    Check(push, "trackingMoved", made is not null && push.After?.Tracking == made);
                    CheckClickFrame(push);
                }

                if (rejected is not null)
                {
                    string? remoteMoved = rejected.Made?.ElementAtOrDefault(0);
                    string? diverged = rejected.Made?.ElementAtOrDefault(1);
                    Check(rejected, "failure", rejected.Toasts.Any(toast => toast.Kind == "Failure"));
                    Check(rejected, "hint", rejected.Toasts.Any(toast => toast.Kind == "Failure" && toast.Detail == hint));
                    Check(rejected, "nonFastForward",
                        rejected.ErrorKinds.Any(error => error.Kind == "GitError." + GitErrorKind.NonFastForward));
                    Check(rejected, "noPrompt", rejected.Prompts.Count == 0);
                    Check(rejected, "remoteKept", remoteMoved is not null && rejected.After?.Remote == remoteMoved);
                    Check(rejected, "branchKept", diverged is not null && rejected.After?.Branch == diverged);
                    CheckClickFrame(rejected);
                }

                if (fetch is not null)
                {
                    Check(fetch, "done", fetch.Returned == true && fetch.Shown == true);
                    Check(fetch, "trackingMoved", rejected?.Made?.ElementAtOrDefault(0) is { } moved
                        && fetch.After?.Tracking == moved);
                    CheckClickFrame(fetch);
                }

                if (lease is not null)
                {
                    string? diverged = rejected?.Made?.ElementAtOrDefault(1);
                    Check(lease, "offer", lease.Prompts.Count == 1 && lease.Prompts[0] is { Secondary: "Pull", Answer: "Primary" });
                    Check(lease, "nonFastForward",
                        lease.ErrorKinds.Any(error => error.Kind == "GitError." + GitErrorKind.NonFastForward));
                    Check(lease, "success", lease.Toasts.Any(toast => toast.Kind == "Success"
                        && toast.Title.StartsWith("Force push ", StringComparison.Ordinal))
                        && lease.Toasts.All(toast => toast.Kind == "Success"));
                    Check(lease, "remoteReplaced", diverged is not null && lease.After?.Remote == diverged);
                    Check(lease, "trackingMoved", diverged is not null && lease.After?.Tracking == diverged);
                    CheckClickFrame(lease);
                }

                if (first is not null)
                {
                    string? diverged = rejected?.Made?.ElementAtOrDefault(1);
                    Check(first, "dialog", first.PushNewBranch is { DefaultRemote: Remote, AnswerRemote: Remote, AnswerSetUpstream: true }
                        && first.PushNewBranch.AnswerBranch == first.Branch);
                    Check(first, "returned", first.Returned == true);
                    Check(first, "success", first.Toasts.Any(toast => toast.Kind == "Success")
                        && first.Toasts.All(toast => toast.Kind == "Success"));
                    Check(first, "remoteCreated", first.Before?.Remote is null && diverged is not null
                        && first.After?.Remote == diverged);
                    Check(first, "upstreamSet", first.Before?.Upstream is null
                        && first.After?.Upstream == Shown($"refs/remotes/{Remote}/{first.RawBranch}")
                        && first.After?.Tracking == diverged);
                }

                failed.AddRange(_result.Steps.Where(step => step.Failed.Count > 0).Select(step => step.Id));
                return failed;
            }

            SyncStep? Find(string id) => _result.Steps.FirstOrDefault(step => step.Id == id);
        }

        private static void Check(SyncStep step, string check, bool ok)
        {
            if (!ok && !step.Failed.Contains(check))
                step.Failed.Add(check);
        }

        /// <summary>The UI rule: the running status shows in the click's own turn (the step's operation, no prompt
        /// before it), and the first frame drawn after it shows it.</summary>
        private static void CheckClickFrame(SyncStep step)
        {
            SyncTiming timing = step.Timing;
            Check(step, "titleAtClick", timing.TitleAtClick);
            Check(step, "runningChangedInClick", timing.RunningChangedFrames == 0);
            Check(step, "titleFrame", timing.TitleFrame == 1);
        }

        /// <summary>Puts back the PullMode read before the pull step, once (nothing before that read); a later call
        /// gets the same write. The task never faults.</summary>
        private Task RestorePullMode()
        {
            lock (_restoreGate)
            {
                if (_restore is null && _savedPullMode is { } saved && _manager is { } manager)
                    _restore = manager.SetPreference(PrefKey.PullMode, saved);
                return _restore ?? Task.CompletedTask;
            }
        }

        /// <summary>Puts the stored PullMode back when the run did not, writes sync.json (with <paramref name="error"/>,
        /// sanitized, URL credentials removed), then exits with <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(string? error, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                if (!RestorePullMode().Wait(RestoreLimit))
                    Trace.WriteLine("Histq: the sync probe's PullMode restore still running at exit");
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: the sync probe's PullMode not restored: {failure.GetType().Name}");
            }

            try
            {
                string text;
                lock (_resultGate)
                {
                    _result.Error = error is null ? null : Shown(error);
                    _result.Ok = error is null;
                    _result.Exit = code;
                    text = JsonSerializer.Serialize(_result, QaFlags.JsonOptions);
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, text);
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>
        /// The footer watched from a click's turn: what it shows in that turn (<see cref="AtClick"/>), the frames drawn
        /// until the session's first RunningChanged for the operation and the first frame showing its title, and the
        /// ring's first frame. UI thread.
        /// </summary>
        internal sealed class ClickWatch : IDisposable
        {
            private readonly MainWindow _window;
            private readonly RepoTabSession _session;
            private readonly string _title;
            private readonly string _shownTitle;
            private readonly SyncTiming _timing;
            private TimeSpan? _previous;
            private int _frames;
            private bool _started;

            public ClickWatch(MainWindow window, RepoTabSession session, string title, SyncTiming timing)
            {
                _window = window;
                _session = session;
                _title = title;
                _shownTitle = DisplayText.Sanitize(title);
                _timing = timing;
                _timing.SpinnerDelayMs = Theme.PaletteResources.TimeSpan("SpinnerDelay").TotalMilliseconds;
            }

            public void Start()
            {
                CompositionTarget.Rendering += OnRendering;
                _session.RunningChanged += OnRunningChanged;
                _started = true;
                _timing.Clock.Start();
            }

            /// <summary>The click's turn: nothing was drawn since <see cref="Start"/>.</summary>
            public void AtClick()
            {
                (string? shown, bool spinner) = _window.QaRunningStatus;
                _timing.StatusAtClick = shown is null ? null : Shown(shown);
                _timing.TitleAtClick = Matches(shown);
                _timing.SpinnerAtClick = spinner;
                _timing.FramesAtClick = _frames;
            }

            private bool Matches(string? shown) => shown is not null && shown.StartsWith(_shownTitle, StringComparison.Ordinal);

            private void OnRunningChanged()
            {
                if (_timing.RunningChangedMs is null && _session.RunningTitle is { } running
                    && running.StartsWith(_title, StringComparison.Ordinal))
                {
                    _timing.RunningChangedMs = _timing.Since();
                    _timing.RunningChangedFrames = _frames;
                }
            }

            private void OnRendering(object? sender, object e)
            {
                if (e is not RenderingEventArgs args || args.RenderingTime == _previous)
                    return;
                _previous = args.RenderingTime;
                _frames++;
                (string? shown, bool spinner) = _window.QaRunningStatus;
                if (_timing.TitleFrame is null && Matches(shown))
                {
                    _timing.TitleFrame = _frames;
                    _timing.TitleMs = _timing.Since();
                }

                if (_timing.SpinnerMs is null && spinner)
                    _timing.SpinnerMs = _timing.Since();
            }

            public void Dispose()
            {
                if (!_started)
                    return;
                CompositionTarget.Rendering -= OnRendering;
                _session.RunningChanged -= OnRunningChanged;
                _started = false;
            }
        }

        /// <summary>The probe's git: the tab's runner and base environment in its worktree, and its <c>origin</c>'s bare
        /// repository (<c>--git-dir</c>). Each call resumes off the UI thread's context only inside.</summary>
        internal sealed record SyncGit(GitRunner Runner, IReadOnlyDictionary<string, string> Env, string Root)
        {
            public async Task<string> TextAsync(params string[] args) =>
                (await Runner.RunAsync(args, Root, Env, timeout: GitLimit).ConfigureAwait(false)).Text;

            public async Task<string> BareTextAsync(string bare, params string[] args) =>
                (await Runner.RunAsync(["--git-dir=" + bare, .. args], bare, Env, timeout: GitLimit)
                    .ConfigureAwait(false)).Text;

            /// <summary>The commit <paramref name="reference"/> names; null when it names none.</summary>
            public async Task<string?> RevAsync(string reference)
            {
                GitResult result = await Runner.RunAsync(
                    ["rev-parse", "--verify", "-q", reference + "^{commit}"], Root, Env, timeout: GitLimit,
                    allowedExitCodes: [0, 1]).ConfigureAwait(false);
                return result.ExitCode == 0 && result.Text.Trim() is { Length: > 0 } sha ? sha : null;
            }

            /// <summary>The sha of <c>refs/heads/&lt;branch&gt;</c> on <c>origin</c> (<c>ls-remote</c>); null when it has
            /// none.</summary>
            public async Task<string?> LsRemoteAsync(string branch)
            {
                string listed = await TextAsync("ls-remote", "--end-of-options", Remote, "refs/heads/" + branch)
                    .ConfigureAwait(false);
                return listed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(line => line.Split('\t'))
                    .FirstOrDefault(fields => fields.Length == 2 && fields[1] == "refs/heads/" + branch)?[0];
            }

            /// <summary>The branch's upstream as a full ref; null without one (<c>for-each-ref</c>, the exact ref
            /// only).</summary>
            public async Task<string?> UpstreamAsync(string branch)
            {
                string reference = "refs/heads/" + branch;
                string text = await TextAsync("for-each-ref", "--format=%(refname)%00%(upstream)", reference)
                    .ConfigureAwait(false);
                foreach (string line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string[] fields = line.Split('\0');
                    if (fields[0] == reference)
                        return fields.Length > 1 && fields[1].Length > 0 ? fields[1] : null;
                }

                return null;
            }

            /// <summary>The repo's own config value of <paramref name="key"/>; null when unset or empty.</summary>
            public async Task<string?> ConfigAsync(string key)
            {
                GitResult result = await Runner.RunAsync(
                    ["config", "--get", key], Root, Env, timeout: GitLimit, allowedExitCodes: [0, 1])
                    .ConfigureAwait(false);
                return result.ExitCode == 0 && result.Text.Trim() is { Length: > 0 } value ? value : null;
            }

            /// <summary>A commit with <paramref name="parent"/>'s tree on top of it (no hook runs); its sha.</summary>
            public async Task<string> CommitAsync((string Name, string Email) identity, string parent, string message) =>
                (await TextAsync(
                    "-c", "user.name=" + identity.Name, "-c", "user.email=" + identity.Email,
                    "commit-tree", "-p", parent, "-m", message, parent + "^{tree}").ConfigureAwait(false)).Trim();

            public Task UpdateRefAsync(string reference, string value, string old) =>
                TextAsync("update-ref", reference, value, old);

            /// <summary><see cref="CommitAsync"/> in the bare repository.</summary>
            public async Task<string> BareCommitAsync(
                string bare, (string Name, string Email) identity, string parent, string message) =>
                (await BareTextAsync(bare,
                    "-c", "user.name=" + identity.Name, "-c", "user.email=" + identity.Email,
                    "commit-tree", "-p", parent, "-m", message, parent + "^{tree}").ConfigureAwait(false)).Trim();

            public Task BareUpdateRefAsync(string bare, string reference, string value, string old) =>
                BareTextAsync(bare, "update-ref", reference, value, old);

            /// <summary><paramref name="ancestor"/> is an ancestor of <paramref name="commit"/> in the bare repository
            /// (false when it lacks either).</summary>
            public async Task<bool> BareIsAncestorAsync(string bare, string ancestor, string commit) =>
                (await Runner.RunAsync(
                    ["--git-dir=" + bare, "merge-base", "--is-ancestor", ancestor, commit], bare, Env,
                    timeout: GitLimit, allowedExitCodes: [0, 1, 128]).ConfigureAwait(false)).ExitCode == 0;
        }

        /// <summary>sync.json: shas, kinds, sanitized titles and texts, booleans and timings.</summary>
        private sealed class SyncResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public int Exit { get; set; }
            public string Name { get; set; } = string.Empty;
            public string? FailedStep { get; set; }
            public string? Branch { get; set; }
            public string? ProbeBranch { get; set; }
            public SyncPreconditions? Preconditions { get; set; }
            public List<SyncStep> Steps { get; set; } = [];
        }

        private sealed class SyncPreconditions
        {
            public bool Ok { get; set; }
            public string? Branch { get; set; }
            public string? Upstream { get; set; }
            public bool UpstreamIsOrigin { get; set; }
            public string? DefaultRemote { get; set; }
            public string? OriginUrl { get; set; }
            public bool OriginLocal { get; set; }
            public bool OriginBare { get; set; }
            public bool InSync { get; set; }
            public bool RemoteAhead { get; set; }
            public bool CleanTree { get; set; }
            public bool AutoFetchOff { get; set; }
        }

        private sealed class SyncStep
        {
            public string Id { get; set; } = string.Empty;
            public string Via { get; set; } = string.Empty;
            public string Branch { get; set; } = string.Empty;
            public bool? PullModeSet { get; set; }
            public List<string>? Made { get; set; }
            public SyncRefs? Before { get; set; }
            public SyncRefs? After { get; set; }
            public bool Ended { get; set; }
            public bool? Returned { get; set; }
            public bool? Shown { get; set; }
            public double? Ms { get; set; }
            public List<SyncToast> Toasts { get; set; } = [];
            public List<SyncError> ErrorKinds { get; set; } = [];
            public List<SyncPromptRecord> Prompts { get; set; } = [];
            public SyncPushNewBranch? PushNewBranch { get; set; }
            public SyncTiming Timing { get; set; } = new();
            public List<string> Failed { get; set; } = [];

            /// <summary>The branch as git names it. Not written (<see cref="Branch"/> is its shown form).</summary>
            [JsonIgnore]
            public string RawBranch { get; set; } = string.Empty;
        }

        private sealed class SyncRefs
        {
            public string? Head { get; set; }
            public string? Branch { get; set; }
            public string? Tracking { get; set; }
            public string? Remote { get; set; }
            public string? Upstream { get; set; }
        }

        private sealed class SyncToast
        {
            public string Kind { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string? Detail { get; set; }
            public string? Message { get; set; }
            public double? Ms { get; set; }
        }

        private sealed class SyncError
        {
            public string Operation { get; set; } = string.Empty;
            public string Kind { get; set; } = string.Empty;
        }

        private sealed class SyncPromptRecord
        {
            public string Title { get; set; } = string.Empty;
            public string Button { get; set; } = string.Empty;
            public string? Secondary { get; set; }
            public string Answer { get; set; } = string.Empty;
        }

        private sealed class SyncPushNewBranch
        {
            public string Branch { get; set; } = string.Empty;
            public List<string> Remotes { get; set; } = [];
            public string? DefaultRemote { get; set; }
            public string? AnswerRemote { get; set; }
            public string? AnswerBranch { get; set; }
            public bool? AnswerSetUpstream { get; set; }
        }

        internal sealed class SyncTiming
        {
            public string ExpectedTitle { get; set; } = string.Empty;
            public bool? EnabledAtClick { get; set; }
            public string? StatusAtClick { get; set; }
            public bool TitleAtClick { get; set; }
            public bool SpinnerAtClick { get; set; }
            public int? FramesAtClick { get; set; }
            public double? RunningChangedMs { get; set; }
            public int? RunningChangedFrames { get; set; }
            public int? TitleFrame { get; set; }
            public double? TitleMs { get; set; }
            public double? SpinnerMs { get; set; }
            public double SpinnerDelayMs { get; set; }

            /// <summary>Runs from the click. Not written.</summary>
            [JsonIgnore]
            public Stopwatch Clock { get; } = new();

            public double Since() => Math.Round(Clock.Elapsed.TotalMilliseconds, 1);
        }
    }

    /// <summary>
    /// <c>-HistqWorktreeProbe &lt;name&gt;</c> (QA builds only; with a repo tab, e.g. <c>-HistqOpen &lt;fresh fx-ops
    /// copy&gt;</c>; run it alone): the phase-10 worktree flows of the installed app on the front window's selected repo
    /// tab (the main tab) once its log is complete, each through the call its menu item or dialog makes, written to
    /// <c>&lt;stateDir&gt;\Probes\worktree.json</c>, then the process quits as File › Exit saves and exits (0 when every
    /// check passes, 1 otherwise or when a step threw, 2 for a bad name or no QA state folder, 3 when not done in 5
    /// minutes). <c>-HistqStateDir &lt;dir&gt;</c> (or <c>HISTQ_DATA_ROOT</c>) is required: the worktree is made in
    /// <c>&lt;stateDir&gt;\wt &lt;name&gt;</c> (a space in its path) and the app's recent repos get it. No preference is
    /// changed.
    /// <para>Preconditions (checked first, <c>preconditions</c>; any miss fails the run before a write): the repo has a
    /// <c>main</c> branch, the folder <c>wt &lt;name&gt;</c> is not in the state folder yet, the probe's branch
    /// <c>histq-wt-&lt;name&gt;-&lt;hex&gt;</c> (unique per run) does not exist. A dirty tree is fine.</para>
    /// Steps, in order (the commit is a <c>commit-tree</c> of its parent's tree, so no tree changes; the identity is the
    /// repo's <c>user.name</c> / <c>user.email</c>, else "Histq QA" / <c>qa@histq.invalid</c>):
    /// <list type="number">
    /// <item><c>add</c> (main tab): the Add Worktree dialog's submit without its dialog
    /// (<see cref="RepoTabSession.PrepareAddWorktreeAsync"/>: the state folder, <c>wt &lt;name&gt;</c>, start the branch
    /// <c>main</c>, the new branch; then <see cref="RepoTabSession.AddWorktreeAsync"/>): listed with the new branch at
    /// <c>main</c>'s commit, its folder made.</item>
    /// <item><c>open</c>: the worktree row's Open in New Tab (<see cref="WindowManager.OpenWorktree"/>, the listed path):
    /// its tab selected in the call's own turn, one more tab, its log loaded (<c>loadedMs</c>).</item>
    /// <item><c>merge</c> (main tab selected again): <c>main</c> moved on by a commit (<c>update-ref</c>), then the branch
    /// menu's "Merge main into &lt;branch&gt;" › Fast-forward if possible
    /// (<see cref="WindowManager.MergeInWorktreeAsync"/>, titled as RefMenus titles it): the worktree's branch and HEAD at
    /// the new commit, the worktree tab's Undo on (its label), its journal one entry longer, the main tab's journal
    /// unchanged.</item>
    /// <item><c>undo</c> (worktree tab selected): its session's Undo (<see cref="RepoTabSession.UndoAsync"/>, the Undo
    /// button's call): the branch and HEAD back, the entry in its redo list, the main tab's journal unchanged.</item>
    /// <item><c>remove</c> (main tab): the worktree row's Remove (<see cref="WindowManager.RemoveWorktreeAsync"/>, not
    /// forced; the menu's confirmation is the caller's): not listed any more, its folder deleted, its tab closed (the tab
    /// count as before <c>open</c>). A refusal is recorded (the failure toast's text, git's message), never retried with
    /// force; the worktree tab is not closed first, so a folder held open by it shows here.</item>
    /// <item><c>checkout-file</c> (main tab): Checkout File from This Commit (<see cref="RepoTabSession.CheckoutVersionAsync"/>)
    /// of a regular file that is clean in the status and differs between HEAD and one of its 30 newest ancestors: the
    /// file on disk (<c>hash-object</c>, the repo's filters) is that commit's blob. <c>skipped</c> (with the reason,
    /// not a failure) when no such file is found. It leaves the file changed (staged) in the fixture copy.</item>
    /// </list>
    /// Each step records <c>worktreesBefore</c> / <c>worktreesAfter</c> (as the app lists them), <c>refsBefore</c> /
    /// <c>refsAfter</c> (<c>main</c>, the probe's <c>branch</c>, the main worktree's <c>head</c>, the worktree's
    /// <c>worktreeHead</c>, none once its folder is gone), <c>tabsBefore</c> / <c>tabsAfter</c> (every window's tabs),
    /// <c>toasts</c> (<c>tab</c> main or worktree, kind, title, detail, git's message), <c>errors</c> (each failed
    /// operation's exception kind and message), the journals (<c>mainJournal…</c>, <c>worktreeJournal…</c>: each tab's
    /// own, read through its operations), and <c>timing</c> as <see cref="QaSyncProbe"/>'s (the footer's running status
    /// in the click's own turn, the frames to the session's RunningChanged and to the first frame showing it); then
    /// <c>failed</c>, the checks the step missed. Every text recorded is sanitized.
    /// </summary>
    internal sealed class QaWorktreeProbe
    {
        private const string Flag = "-HistqWorktreeProbe";
        private const string MainBranch = "main";
        private const string MainRef = "refs/heads/" + MainBranch;

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan ShownLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

        private readonly string? _name;
        private readonly string? _flagError;
        private readonly WorktreeResult _result = new();
        private string _file = string.Empty;
        private string _stateRoot = string.Empty;
        private string _step = "load";
        private int _finished;
        private bool _stateDirMode;

        /// <summary>What <see cref="_result"/> is changed (UI thread) and serialized (<see cref="Finish"/>, any thread)
        /// under.</summary>
        private readonly object _resultGate = new();

        /// <summary>The step running: the toasts and errors go to it. UI thread.</summary>
        private WorktreeStep? _current;

        /// <summary>The probe's branch (raw) and the worktree's path as the list has it; empty until known.</summary>
        private string _branch = string.Empty;
        private string _worktreePath = string.Empty;

        /// <summary>Takes the probe's handlers off a session it listens to (<see cref="Listen"/>). UI thread.</summary>
        private readonly List<Action> _listening = [];

        private QaWorktreeProbe(string? name, string? flagError)
        {
            _name = name;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaWorktreeProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            string? name = new LaunchFlags(arguments).String(Flag);
            bool valid = name is { Length: > 0 and <= 64 } && name[0] != '-'
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            return valid
                ? new QaWorktreeProbe(name, null)
                : new QaWorktreeProbe(null, $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'");
        }

        /// <summary>Runs the probe once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "worktree.json");
            _stateRoot = paths.Root;
            _stateDirMode = paths.IsStateDirMode;
            _result.Name = _name ?? string.Empty;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1);
            _ = RunAsync(windows, ready);
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            if (_flagError is not null)
            {
                await Task.Run(() => Finish(_flagError, 2));
                return;
            }

            if (!_stateDirMode)
            {
                await Task.Run(() => Finish(
                    $"{StatePaths.StateDirFlag} <dir> is required: the probe makes its worktree in the state folder and "
                    + "must not run on the real one", 2));
                return;
            }

            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                await ProbeAsync(windows);
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {error.Message}";
                lock (_resultGate)
                    _result.FailedStep = _step;
            }

            if (failure is null && FailedChecks() is { Count: > 0 } failed)
                failure = "checks failed: " + string.Join(", ", failed);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1));
        }

        private async Task ProbeAsync(WindowManager windows)
        {
            (MainWindow window, RepoLayoutView layout) = await QaToastProbe.LayoutAsync(windows);
            RepoTabSession main = layout.QaSession;
            if (!ReferenceEquals(window.SelectedSession, main))
                throw new InvalidOperationException("the command bar does not follow the shown repo tab's session");
            if (windows.TabOf(main) is not { } found)
                throw new InvalidOperationException("the shown repo tab's session has no tab");
            if (main.QaGit is not ({ } runner, { } environment))
                throw new InvalidOperationException("the session has no git runner");
            var git = new QaSyncProbe.SyncGit(runner, environment, main.WorktreeRoot);

            _step = "profile";
            if (await Task.WhenAny(main.ProfileResolved, Task.Delay(StepLimit)) != main.ProfileResolved)
                throw new TimeoutException($"the tab's profile was not bound within {StepLimit.TotalMinutes} minutes");
            await QaRepoProbes.OpIdleAsync(main, "the start");

            try
            {
                Listen(main, "main");
                await StepsAsync(windows, window, found.Id, main, git);
            }
            finally
            {
                foreach (Action stop in _listening)
                    stop();
                _listening.Clear();
            }
        }

        private async Task StepsAsync(
            WindowManager windows, MainWindow window, Guid mainTab, RepoTabSession main, QaSyncProbe.SyncGit git)
        {
            _step = "preconditions";
            string name = _name!;
            string folderName = $"wt {name}";
            string branch = $"histq-wt-{name}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
            _branch = branch;
            var pre = new WorktreePreconditions();
            lock (_resultGate)
            {
                _result.Preconditions = pre;
                _result.Branch = Shown(branch);
            }

            string? start = await git.RevAsync(MainRef);
            pre.Main = start;
            pre.Head = (main.ShownRefs?.Head as Head.Branch)?.Name is { } head ? Shown(head) : null;
            string folder = Path.Combine(_stateRoot, folderName);
            pre.Folder = Shown(folder);
            pre.FolderFree = !Directory.Exists(folder) && !File.Exists(folder);
            pre.BranchFree = await git.RevAsync("refs/heads/" + branch) is null;
            var missing = new List<string>();
            if (start is null)
                missing.Add($"the repo has no {MainBranch} branch");
            if (!pre.FolderFree)
                missing.Add($"{folder} already exists (use a fresh state folder or another name)");
            if (!pre.BranchFree)
                missing.Add($"the branch {branch} already exists");
            pre.Ok = missing.Count == 0;
            if (missing.Count > 0)
                throw new InvalidOperationException(string.Join("; ", missing));
            string userName = (await git.ConfigAsync("user.name")) ?? "Histq QA";
            string userEmail = (await git.ConfigAsync("user.email")) ?? "qa@histq.invalid";

            // 1. Add: the dialog's submit (start the branch main, a new branch), folder with a space.
            _step = "add";
            WorktreeStep add = NewStep("add", "PrepareAddWorktreeAsync + AddWorktreeAsync (the Add Worktree dialog's submit)");
            add.Expected = start;
            await SelectAsync(window, mainTab, main);
            (WorktreeAdd? request, string? problem) = await main.PrepareAddWorktreeAsync(
                _stateRoot, folderName, new WorktreeStart.Branch(MainBranch), branch);
            add.Problem = problem is null ? null : Shown(problem);
            if (request is null)
                throw new InvalidOperationException("the add was refused: " + problem);
            // Its HEAD is read once the folder is there; the listed path replaces it below.
            _worktreePath = request.Path;
            add.Returned = await TimedAsync(add, windows, window, main, git, "Add worktree " + folderName,
                () => main.AddWorktreeAsync(request));
            Worktree? listed = (await StashWorktreeReader.WorktreesAsync(git.Runner, git.Root, git.Env))
                .FirstOrDefault(each => string.Equals(each.Branch, "refs/heads/" + branch, StringComparison.Ordinal));
            add.Listed = listed is not null;
            add.FolderExists = Directory.Exists(request.Path);
            if (listed is null)
                throw new InvalidOperationException("the new worktree is not listed");
            _worktreePath = listed.Path;
            string listedName = PathFlavor.Host.LastComponent(listed.Path);
            lock (_resultGate)
                _result.WorktreePath = Shown(listed.Path);

            // 2. Open in New Tab: selected in the call's turn, then its log.
            _step = "open";
            WorktreeStep open = NewStep("open", "WindowManager.OpenWorktree (the worktree row's Open in New Tab)");
            RepoTabSession worktree = await OpenAsync(open, windows, window, main, git);
            Guid worktreeTab = window.Tabs.SelectedTabId ?? throw new InvalidOperationException("no tab selected");
            Listen(worktree, "worktree");
            if (await Task.WhenAny(worktree.ProfileResolved, Task.Delay(StepLimit)) != worktree.ProfileResolved)
                throw new TimeoutException("the worktree tab's profile was not bound");
            await QaRepoProbes.OpIdleAsync(worktree, "the worktree tab's start");

            // 3. main moved on, then merged into the worktree's branch from the main tab.
            _step = "merge";
            string moved = await git.CommitAsync((userName, userEmail), start!, $"histq worktree probe {name}: main");
            await git.UpdateRefAsync(MainRef, moved, start!);
            WorktreeStep merge = NewStep("merge",
                "WindowManager.MergeInWorktreeAsync from the main tab (Merge main into <branch>, fast-forward if possible)");
            merge.Made = [moved];
            merge.Expected = moved;
            await SelectAsync(window, mainTab, main);
            merge.WorktreeTabMounted = ReferenceEquals(window.SessionOf(worktreeTab), worktree);
            (merge.MainJournalBefore, merge.MainJournalBeforeError) = await JournalAsync(main);
            (merge.WorktreeJournalBefore, merge.WorktreeJournalBeforeError) = await JournalAsync(worktree);
            string title = $"Merge {MainBranch} into {branch} (in worktree {listedName})";
            RepoTabSession.MergeInWorktreeOutcome merged = await TimedAsync(merge, windows, window, main, git, title,
                () => windows.MergeInWorktreeAsync(main, _worktreePath, branch, MainRef,
                    GitOperations.MergeMode.FastForward, title));
            merge.Outcome = merged.ToString();
            HistoryAvailability undoable = await AvailabilityAsync(worktree);
            merge.UndoEnabled = undoable.IsEnabled;
            merge.UndoLabel = Shown(undoable.ToolTip);
            (merge.MainJournalAfter, merge.MainJournalAfterError) = await JournalAsync(main);
            (merge.WorktreeJournalAfter, merge.WorktreeJournalAfterError) = await JournalAsync(worktree);

            // 4. Undo in the worktree's own tab.
            _step = "undo";
            WorktreeStep undo = NewStep("undo", "the worktree tab's UndoAsync (the Undo button's call)");
            undo.Expected = start;
            await SelectAsync(window, worktreeTab, worktree);
            await AvailabilityAsync(worktree);
            undo.Returned = await TimedAsync(undo, windows, window, worktree, git, "Undo ", () => worktree.UndoAsync(null));
            (undo.MainJournalAfter, undo.MainJournalAfterError) = await JournalAsync(main);
            (undo.WorktreeJournalAfter, undo.WorktreeJournalAfterError) = await JournalAsync(worktree);
            undo.RedoLabel = Shown(worktree.Availability(true, null).ToolTip);

            // 5. Remove from the main tab: unlisted, folder gone, its tab closed.
            _step = "remove";
            WorktreeStep remove = NewStep("remove", "WindowManager.RemoveWorktreeAsync from the main tab (not forced)");
            await SelectAsync(window, mainTab, main);
            RepoTabSession.RemoveWorktreeOutcome removed = await TimedAsync(remove, windows, window, main, git,
                "Remove worktree " + listedName, () => windows.RemoveWorktreeAsync(main, _worktreePath, false));
            remove.Outcome = removed.ToString();
            remove.Listed = remove.WorktreesAfter?.Any(each => each.Branch == Shown("refs/heads/" + branch)) == true;
            remove.FolderExists = Directory.Exists(_worktreePath);
            remove.WorktreeTabs = windows.Windows.Sum(each => each.Tabs.WorktreeTabIds(_worktreePath).Count);
            remove.WorktreeTabClosed = windows.TabOf(worktree) is null;

            // 6. Checkout File from This Commit in the main tab.
            _step = "checkout-file";
            WorktreeStep checkout = NewStep("checkout-file", "CheckoutVersionAsync (Checkout File from This Commit)");
            if (await CheckoutCandidateAsync(git) is not ({ } file, { } revision))
            {
                checkout.Skipped = "no regular file clean in the status differs between HEAD and its 30 newest ancestors";
                return;
            }

            checkout.File = Shown(file);
            checkout.Revision = revision;
            await SelectAsync(window, mainTab, main);
            checkout.Returned = await TimedAsync(checkout, windows, window, main, git,
                $"Checkout {file[(file.LastIndexOf('/') + 1)..]} from ", () => main.CheckoutVersionAsync(file, revision));
            GitResult blob = await git.Runner.RunAsync(
                ["rev-parse", "-q", "--verify", "--end-of-options", revision + ":" + file], git.Root, git.Env,
                timeout: StepLimit, allowedExitCodes: [0, 1, 128]);
            GitResult hash = await git.Runner.RunAsync(
                ["hash-object", "--", file], git.Root, git.Env, timeout: StepLimit, allowedExitCodes: [0, 128]);
            checkout.FileBlob = blob.ExitCode == 0 ? blob.Text.Trim() : null;
            checkout.FileHash = hash.ExitCode == 0 ? hash.Text.Trim() : null;
            checkout.FileMatches = checkout.FileBlob is { Length: > 0 } wanted && wanted == checkout.FileHash;
        }

        /// <summary>The <c>open</c> step: the call's own turn read (the worktree's tab selected, a session mounted for
        /// it), then the wait for its log; its session.</summary>
        private async Task<RepoTabSession> OpenAsync(
            WorktreeStep step, WindowManager windows, MainWindow window, RepoTabSession main, QaSyncProbe.SyncGit git)
        {
            step.WorktreesBefore = await QaRepoProbes.ReadWorktreesAsync((git.Runner, git.Env, git.Root));
            step.RefsBefore = await RefsAsync(git);
            step.TabsBefore = TabCount(windows);
            await QaTabProbes.FramesAsync(2);
            var clock = Stopwatch.StartNew();
            _current = step;
            windows.OpenWorktree(main, _worktreePath);
            IReadOnlyList<Guid> ids = window.Tabs.WorktreeTabIds(_worktreePath);
            step.SelectedAtClick = window.Tabs.SelectedTabId is { } selected && ids.Contains(selected);
            step.SessionAtClick = window.SelectedSession is { } shown && !ReferenceEquals(shown, main);
            RepoTabSession? opened = null;
            while (opened is null)
            {
                if (clock.Elapsed > LoadLimit)
                    throw new TimeoutException($"the worktree's tab did not load within {LoadLimit.TotalSeconds} s");
                if (window.QaContentHost.QaShownLayout(window.Tabs) is { } layout && !ReferenceEquals(layout.QaSession, main)
                    && window.Tabs.SelectedTabId is { } id && window.Tabs.WorktreeTabIds(_worktreePath).Contains(id))
                {
                    if (layout.QaLoadFailed)
                        throw new InvalidOperationException("the worktree tab's graph load failed");
                    if (layout.QaGraph.Data?.Snapshot.IsComplete == true)
                        opened = layout.QaSession;
                }

                if (opened is null)
                    await Task.Delay(Poll);
            }

            step.LoadedMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            step.Ended = true;
            await QaTabProbes.FramesAsync(2);
            _current = null;
            step.Ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            step.TabsAfter = TabCount(windows);
            step.WorktreeTabs = windows.Windows.Sum(each => each.Tabs.WorktreeTabIds(_worktreePath).Count);
            step.SameWindow = windows.TabOf(opened)?.Window == window;
            step.WorktreesAfter = await QaRepoProbes.ReadWorktreesAsync((git.Runner, git.Env, git.Root));
            step.RefsAfter = await RefsAsync(git);
            return opened;
        }

        /// <summary>
        /// One timed step on <paramref name="session"/>'s tab (selected): the worktrees, refs and tabs before, then
        /// <paramref name="act"/> with the footer watched from that turn (<see cref="QaSyncProbe.ClickWatch"/>), its task
        /// awaited (at most <see cref="StepLimit"/>), the tab idle again, then the same after. The task's value.
        /// </summary>
        private async Task<T> TimedAsync<T>(
            WorktreeStep step, WindowManager windows, MainWindow window, RepoTabSession session, QaSyncProbe.SyncGit git,
            string expectedTitle, Func<Task<T>> act)
        {
            var timing = new QaSyncProbe.SyncTiming { ExpectedTitle = Shown(expectedTitle) };
            step.Timing = timing;
            step.TabSelected = ReferenceEquals(window.SelectedSession, session);
            step.WorktreesBefore = await QaRepoProbes.ReadWorktreesAsync((git.Runner, git.Env, git.Root));
            step.RefsBefore = await RefsAsync(git);
            step.TabsBefore = TabCount(windows);
            await QaTabProbes.FramesAsync(2);
            var clock = Stopwatch.StartNew();
            _current = step;
            T value;
            using (var watch = new QaSyncProbe.ClickWatch(window, session, expectedTitle, timing))
            {
                watch.Start();
                Task<T> call = act();
                watch.AtClick();
                if (await Task.WhenAny(call, Task.Delay(StepLimit)) != call)
                    throw new TimeoutException($"{step.Id} did not end within {StepLimit.TotalMinutes} minutes");
                value = await call;
                step.Ended = true;
                await QaRepoProbes.OpIdleAsync(session, step.Id);
                await QaTabProbes.FramesAsync(2);
            }

            _current = null;
            step.Ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            step.TabsAfter = TabCount(windows);
            step.WorktreesAfter = await QaRepoProbes.ReadWorktreesAsync((git.Runner, git.Env, git.Root));
            step.RefsAfter = await RefsAsync(git);
            return value;
        }

        /// <summary>Selects tab <paramref name="id"/> as a tab click does and waits until <paramref name="session"/> is
        /// the window's selected one (the footer follows it).</summary>
        private static async Task SelectAsync(MainWindow window, Guid id, RepoTabSession session)
        {
            if (!ReferenceEquals(window.SelectedSession, session))
                window.Apply(model => model.SelectTab(id));
            var clock = Stopwatch.StartNew();
            while (!ReferenceEquals(window.SelectedSession, session))
            {
                if (clock.Elapsed > ShownLimit)
                    throw new TimeoutException("the tab's session was not selected");
                await Task.Delay(Poll);
            }

            await QaTabProbes.FramesAsync(2);
        }

        /// <summary>Undo's availability without a window, waited for (polled) up to <see cref="SettleLimit"/>: the
        /// worktree tab reads its journal's titles after its refs.</summary>
        private static async Task<HistoryAvailability> AvailabilityAsync(RepoTabSession session)
        {
            var clock = Stopwatch.StartNew();
            while (!session.Availability(false, null).IsEnabled && clock.Elapsed < SettleLimit)
                await Task.Delay(Poll);
            return session.Availability(false, null);
        }

        /// <summary>The tab's own journal, read through its operations (<see cref="RepoTabSession.QaOperationsAsync"/>),
        /// off the UI thread.</summary>
        private static async Task<(QaRepoProbes.OpJournal? Journal, string? Error)> JournalAsync(RepoTabSession session)
        {
            try
            {
                return await Task.Run(async () => QaRepoProbes.ReadJournal(await session.QaOperationsAsync()));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return (null, error.GetType().Name);
            }
        }

        /// <summary>A regular file that is clean in the status and differs between HEAD and one of its 30 newest
        /// ancestors (the newest such): its path (with <c>/</c>) and that commit; null when none.</summary>
        private static async Task<(string File, string Revision)?> CheckoutCandidateAsync(QaSyncProbe.SyncGit git)
        {
            string status = await git.TextAsync("--no-optional-locks", "status", "--porcelain=v1", "-z", "--untracked-files=no");
            var dirty = new HashSet<string>(StringComparer.Ordinal);
            foreach (string entry in status.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                dirty.Add(entry.Length > 3 ? entry[3..] : entry);
            string[] commits = (await git.TextAsync("rev-list", "--max-count=30", "HEAD"))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string commit in commits.Skip(1))
            {
                string changed = await git.TextAsync(
                    "diff", "-z", "--name-only", "--no-renames", "--diff-filter=M", commit, "HEAD", "--");
                foreach (string file in changed.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (dirty.Contains(file))
                        continue;
                    string tree = await git.TextAsync("--literal-pathspecs", "ls-tree", "-z", "HEAD", "--", file);
                    string[] fields = tree.Split('\0', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split('\t') ?? [];
                    if (fields.Length == 2 && fields[1] == file
                        && (fields[0].StartsWith("100644 blob ", StringComparison.Ordinal)
                            || fields[0].StartsWith("100755 blob ", StringComparison.Ordinal)))
                    {
                        return (file, commit);
                    }
                }
            }

            return null;
        }

        private WorktreeStep NewStep(string id, string via)
        {
            var step = new WorktreeStep { Id = id, Via = via };
            lock (_resultGate)
                _result.Steps.Add(step);
            return step;
        }

        private static int TabCount(WindowManager windows) => windows.Windows.Sum(window => window.Tabs.Tabs.Count);

        /// <summary><c>main</c>, the probe's branch, the main worktree's HEAD and the worktree's HEAD (none once its
        /// folder is gone or before it exists).</summary>
        private async Task<WorktreeRefs> RefsAsync(QaSyncProbe.SyncGit git)
        {
            var refs = new WorktreeRefs
            {
                Main = await git.RevAsync(MainRef),
                Branch = _branch.Length == 0 ? null : await git.RevAsync("refs/heads/" + _branch),
                Head = await git.RevAsync("HEAD"),
            };
            if (_worktreePath.Length > 0 && Directory.Exists(_worktreePath))
            {
                try
                {
                    refs.WorktreeHead = await (git with { Root = _worktreePath }).RevAsync("HEAD");
                }
                catch (Exception error) when (error is GitError or IOException)
                {
                    refs.WorktreeHeadError = Shown(error.Message);
                }
            }

            return refs;
        }

        /// <summary>Records <paramref name="session"/>'s toasts and errors as <paramref name="tab"/>'s.</summary>
        private void Listen(RepoTabSession session, string tab)
        {
            session.WriteFailed += OnWriteFailed;
            session.OperationSucceeded += OnSucceeded;
            session.QaOperationFailed += OnOperationFailed;

            void OnWriteFailed(WriteProblem problem) =>
                Toast(tab, problem.Kind, problem.Title, problem.Detail, problem.Message);

            void OnSucceeded(string title, string? detail) => Toast(tab, ToastKind.Success, title, detail, null);

            void OnOperationFailed(string operation, Exception error) =>
                _current?.Errors.Add(new WorktreeError
                {
                    Tab = tab,
                    Operation = Shown(operation),
                    Kind = error switch
                    {
                        GitError gitError => "GitError." + gitError.Kind,
                        GitOperationError operationError => "GitOperationError." + operationError.Kind,
                        UndoError undoError => "UndoError." + undoError.Kind,
                        _ => error.GetType().Name,
                    },
                    Message = Shown(error.Message),
                });

            _listening.Add(() =>
            {
                session.WriteFailed -= OnWriteFailed;
                session.OperationSucceeded -= OnSucceeded;
                session.QaOperationFailed -= OnOperationFailed;
            });
        }

        /// <summary>A toast of the step running: recorded.</summary>
        private void Toast(string tab, ToastKind kind, string title, string? detail, string? message)
        {
            if (_current is not { } step)
                return;
            step.Toasts.Add(new WorktreeToast
            {
                Tab = tab,
                Kind = kind.ToString(),
                Title = Shown(title),
                Detail = detail is null ? null : Shown(detail),
                Message = message is null ? null : Shown(message),
                Ms = step.Timing?.Since(),
            });
        }

        private static string Shown(string text) => DisplayText.Sanitize(DisplayText.RedactUrlCredentials(text), 500);

        /// <summary>The checks, each step's misses in its <c>failed</c>; the names of the steps that missed any.</summary>
        private List<string> FailedChecks()
        {
            lock (_resultGate)
            {
                var failed = new List<string>();
                if (_result.Preconditions is not { Ok: true })
                    failed.Add("preconditions");
                WorktreeStep? add = Find("add");
                WorktreeStep? open = Find("open");
                WorktreeStep? merge = Find("merge");
                WorktreeStep? undo = Find("undo");
                WorktreeStep? remove = Find("remove");
                WorktreeStep? checkout = Find("checkout-file");
                if (add is null || open is null || merge is null || undo is null || remove is null || checkout is null)
                    failed.Add("steps");

                if (add is not null)
                {
                    Check(add, "returned", add.Returned == true);
                    Check(add, "success", add.Toasts.Any(toast => toast.Kind == "Success")
                        && add.Toasts.All(toast => toast.Kind == "Success"));
                    Check(add, "listed", add.Listed == true
                        && add.WorktreesAfter?.Count == add.WorktreesBefore?.Count + 1);
                    Check(add, "folderMade", add.FolderExists == true);
                    Check(add, "branchAtMain", add.Expected is not null && add.RefsAfter?.Branch == add.Expected
                        && add.RefsAfter?.WorktreeHead == add.Expected);
                    CheckClickFrame(add);
                }

                if (open is not null)
                {
                    Check(open, "selectedAtClick", open.SelectedAtClick == true);
                    Check(open, "sessionAtClick", open.SessionAtClick == true);
                    Check(open, "loaded", open.Ended && open.LoadedMs is not null);
                    Check(open, "oneTabMore", open.TabsAfter == open.TabsBefore + 1 && open.WorktreeTabs == 1);
                    Check(open, "sameWindow", open.SameWindow == true);
                }

                if (merge is not null)
                {
                    Check(merge, "merged", merge.Outcome == nameof(RepoTabSession.MergeInWorktreeOutcome.Merged));
                    Check(merge, "success", merge.Toasts.Any(toast => toast.Kind == "Success" && toast.Tab == "main")
                        && merge.Toasts.All(toast => toast.Kind == "Success"));
                    Check(merge, "branchMoved", merge.Expected is not null && merge.RefsBefore?.Branch != merge.Expected
                        && merge.RefsAfter?.Branch == merge.Expected && merge.RefsAfter?.WorktreeHead == merge.Expected);
                    Check(merge, "worktreeTabMounted", merge.WorktreeTabMounted == true);
                    Check(merge, "undoInWorktreeTab", merge.UndoEnabled == true
                        && merge.UndoLabel?.StartsWith("Undo ", StringComparison.Ordinal) == true);
                    Check(merge, "worktreeJournal", merge.WorktreeJournalBefore is { } before
                        && merge.WorktreeJournalAfter is { } after && after.Undo.Count == before.Undo.Count + 1
                        && after.Undo[^1].Kind == nameof(UndoJournal.Kind.Merge));
                    Check(merge, "mainJournalKept", merge.MainJournalBeforeError is null
                        && Same(merge.MainJournalBefore, merge.MainJournalAfter));
                    CheckClickFrame(merge);
                }

                if (undo is not null)
                {
                    string? mergedTitle = merge?.WorktreeJournalAfter?.Undo.LastOrDefault()?.Title;
                    Check(undo, "returned", undo.Returned == true);
                    Check(undo, "success", undo.Toasts.Any(toast => toast.Kind == "Success" && toast.Tab == "worktree")
                        && undo.Toasts.All(toast => toast.Kind == "Success"));
                    Check(undo, "branchBack", undo.Expected is not null && undo.RefsAfter?.Branch == undo.Expected
                        && undo.RefsAfter?.WorktreeHead == undo.Expected);
                    Check(undo, "worktreeJournal", merge?.WorktreeJournalAfter is { } merged
                        && undo.WorktreeJournalAfter is { } after && after.Undo.Count == merged.Undo.Count - 1
                        && after.Redo.Count == merged.Redo.Count + 1 && mergedTitle is not null
                        && after.Redo[^1].Title == mergedTitle);
                    Check(undo, "mainJournalKept", merge is not null && merge.MainJournalBeforeError is null
                        && Same(merge.MainJournalBefore, undo.MainJournalAfter));
                    CheckClickFrame(undo);
                }

                if (remove is not null)
                {
                    Check(remove, "removed", remove.Outcome == nameof(RepoTabSession.RemoveWorktreeOutcome.Removed));
                    Check(remove, "success", remove.Toasts.Any(toast => toast.Kind == "Success")
                        && remove.Toasts.All(toast => toast.Kind == "Success"));
                    Check(remove, "unlisted", remove.Listed == false
                        && remove.WorktreesAfter?.Count == remove.WorktreesBefore?.Count - 1);
                    Check(remove, "folderDeleted", remove.FolderExists == false);
                    Check(remove, "tabClosed", remove.WorktreeTabClosed == true && remove.WorktreeTabs == 0
                        && open?.TabsBefore is { } count && remove.TabsAfter == count);
                    CheckClickFrame(remove);
                }

                if (checkout is not null && checkout.Skipped is null)
                {
                    Check(checkout, "returned", checkout.Returned == true);
                    Check(checkout, "success", checkout.Toasts.Any(toast => toast.Kind == "Success")
                        && checkout.Toasts.All(toast => toast.Kind == "Success"));
                    Check(checkout, "fileMatches", checkout.FileMatches == true);
                    CheckClickFrame(checkout);
                }

                failed.AddRange(_result.Steps.Where(step => step.Failed.Count > 0).Select(step => step.Id));
                return failed;
            }

            WorktreeStep? Find(string id) => _result.Steps.FirstOrDefault(step => step.Id == id);
        }

        /// <summary>Two journal reads hold the same entries (both read).</summary>
        private static bool Same(QaRepoProbes.OpJournal? first, QaRepoProbes.OpJournal? second) =>
            first is not null && second is not null
            && JsonSerializer.Serialize(first, QaFlags.JsonOptions) == JsonSerializer.Serialize(second, QaFlags.JsonOptions);

        private static void Check(WorktreeStep step, string check, bool ok)
        {
            if (!ok && !step.Failed.Contains(check))
                step.Failed.Add(check);
        }

        /// <summary>The UI rule: the step ran in its tab (selected), the running status shows in the click's own turn,
        /// and the first frame drawn after it shows it.</summary>
        private static void CheckClickFrame(WorktreeStep step)
        {
            QaSyncProbe.SyncTiming? timing = step.Timing;
            Check(step, "tabSelected", step.TabSelected == true);
            Check(step, "titleAtClick", timing?.TitleAtClick == true);
            Check(step, "runningChangedInClick", timing?.RunningChangedFrames == 0);
            Check(step, "titleFrame", timing?.TitleFrame == 1);
        }

        /// <summary>Writes worktree.json (with <paramref name="error"/>, sanitized), then exits with
        /// <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(string? error, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                string? text = null;
                lock (_resultGate)
                {
                    _result.Error = error is null ? null : Shown(error);
                    _result.Ok = error is null;
                    _result.Exit = code;
                }

                // From the watchdog the UI thread may still change a step's lists (not all under the gate): a
                // serialization that met one changing is tried again, so worktree.json is written on that path too.
                for (int attempt = 1; text is null; attempt++)
                {
                    try
                    {
                        lock (_resultGate)
                            text = JsonSerializer.Serialize(_result, QaFlags.JsonOptions);
                    }
                    catch (InvalidOperationException) when (attempt < 5)
                    {
                        Thread.Sleep(50);
                    }
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, text);
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>worktree.json: shas, kinds, sanitized titles, paths and texts, booleans, counts and timings.</summary>
        private sealed class WorktreeResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public int Exit { get; set; }
            public string Name { get; set; } = string.Empty;
            public string? FailedStep { get; set; }
            public string? Branch { get; set; }
            public string? WorktreePath { get; set; }
            public WorktreePreconditions? Preconditions { get; set; }
            public List<WorktreeStep> Steps { get; set; } = [];
        }

        private sealed class WorktreePreconditions
        {
            public bool Ok { get; set; }
            public string? Main { get; set; }
            public string? Head { get; set; }
            public string? Folder { get; set; }
            public bool FolderFree { get; set; }
            public bool BranchFree { get; set; }
        }

        private sealed class WorktreeStep
        {
            public string Id { get; set; } = string.Empty;
            public string Via { get; set; } = string.Empty;
            public string? Skipped { get; set; }
            public string? Problem { get; set; }

            /// <summary>The commit the step should leave the probe's branch (and the worktree's HEAD) at; none for open,
            /// remove and checkout-file.</summary>
            public string? Expected { get; set; }
            public List<string>? Made { get; set; }
            public bool? TabSelected { get; set; }
            public bool Ended { get; set; }
            public bool? Returned { get; set; }
            public string? Outcome { get; set; }
            public double? Ms { get; set; }
            public List<QaRepoProbes.OpWorktree>? WorktreesBefore { get; set; }
            public List<QaRepoProbes.OpWorktree>? WorktreesAfter { get; set; }
            public WorktreeRefs? RefsBefore { get; set; }
            public WorktreeRefs? RefsAfter { get; set; }
            public int? TabsBefore { get; set; }
            public int? TabsAfter { get; set; }

            /// <summary>The worktree's tabs, every window (open: after it; remove: after it).</summary>
            public int? WorktreeTabs { get; set; }
            public bool? Listed { get; set; }
            public bool? FolderExists { get; set; }
            public bool? SelectedAtClick { get; set; }
            public bool? SessionAtClick { get; set; }
            public double? LoadedMs { get; set; }
            public bool? SameWindow { get; set; }
            public bool? WorktreeTabMounted { get; set; }
            public bool? WorktreeTabClosed { get; set; }
            public bool? UndoEnabled { get; set; }
            public string? UndoLabel { get; set; }
            public string? RedoLabel { get; set; }
            public QaRepoProbes.OpJournal? MainJournalBefore { get; set; }
            public string? MainJournalBeforeError { get; set; }
            public QaRepoProbes.OpJournal? MainJournalAfter { get; set; }
            public string? MainJournalAfterError { get; set; }
            public QaRepoProbes.OpJournal? WorktreeJournalBefore { get; set; }
            public string? WorktreeJournalBeforeError { get; set; }
            public QaRepoProbes.OpJournal? WorktreeJournalAfter { get; set; }
            public string? WorktreeJournalAfterError { get; set; }
            public string? File { get; set; }
            public string? Revision { get; set; }
            public string? FileBlob { get; set; }
            public string? FileHash { get; set; }
            public bool? FileMatches { get; set; }
            public List<WorktreeToast> Toasts { get; set; } = [];
            public List<WorktreeError> Errors { get; set; } = [];
            /// <summary>The click timing of a step run through <see cref="TimedAsync"/>; none for open.</summary>
            public QaSyncProbe.SyncTiming? Timing { get; set; }
            public List<string> Failed { get; set; } = [];
        }

        private sealed class WorktreeRefs
        {
            public string? Main { get; set; }
            public string? Branch { get; set; }
            public string? Head { get; set; }
            public string? WorktreeHead { get; set; }
            public string? WorktreeHeadError { get; set; }
        }

        private sealed class WorktreeToast
        {
            public string Tab { get; set; } = string.Empty;
            public string Kind { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string? Detail { get; set; }
            public string? Message { get; set; }
            public double? Ms { get; set; }
        }

        private sealed class WorktreeError
        {
            public string Tab { get; set; } = string.Empty;
            public string Operation { get; set; } = string.Empty;
            public string Kind { get; set; } = string.Empty;
            public string Message { get; set; } = string.Empty;
        }
    }

    /// <summary>
    /// <c>-HistqSubmoduleProbe &lt;name&gt;</c> (QA builds only; with a repo tab on a branch that has a checked-out
    /// submodule, e.g. <c>-HistqOpen &lt;fresh fx-ops copy with the phase 9 submodule&gt;</c>; run it alone): the phase-11
    /// auto-update of the submodules after a write that moves a gitlink, on the front window's selected repo tab once its
    /// log is complete, written to <c>&lt;stateDir&gt;\Probes\submodules.json</c>, then the process quits as File › Exit
    /// saves and exits (0 when every check passes, 1 otherwise or when a step threw, 2 for a bad name or no QA state
    /// folder, 3 when not done in 6 minutes). <c>-HistqStateDir &lt;dir&gt;</c> (or <c>HISTQ_DATA_ROOT</c>) is required:
    /// the probe changes <see cref="PrefKey.AutoUpdateSubmodules"/> (through <see cref="WindowManager.SetPreference"/>, as
    /// Settings does) and puts the stored value back before it quits (also after a failed step or the watchdog, as far as
    /// the exit lets it).
    /// <para>Preconditions (<c>preconditions</c>; any miss fails the run before a write): HEAD is on a branch, and the
    /// first top-level submodule of the session's list is checked out, clean and on its recorded commit; one on a branch
    /// (as <c>git submodule add</c> leaves it, which the auto-update leaves alone) is detached first on the same commit
    /// (<c>detachedByProbe</c>). Made
    /// without changing a file of either worktree: in the submodule a commit with its HEAD's tree on top of HEAD
    /// (<c>commit-tree</c>; nothing to fetch), in the repo a commit on top of HEAD whose only change moves that gitlink to
    /// it (a temporary index in the state folder: <c>read-tree</c>, <c>update-index --cacheinfo</c>, <c>write-tree</c>,
    /// <c>commit-tree</c>; no ref). The identity is the repo's <c>user.name</c> / <c>user.email</c>, else "Histq QA" /
    /// <c>qa@histq.invalid</c>.</para>
    /// Steps, each a checkout as the graph's menu runs it (<see cref="RepoTabSession.CheckoutCommitAsync"/> forward to
    /// the made commit, <see cref="RepoTabSession.CheckoutBranchAsync"/> back to the branch, the changes carried):
    /// <c>on-forward</c> and <c>on-back</c> with the preference on (the submodule follows: its HEAD at the new commit, then
    /// back at the recorded one, waited for up to <see cref="FollowLimit"/>), <c>off-forward</c> and <c>off-back</c> with
    /// it off (its HEAD stays on the recorded commit, read <see cref="StayWait"/> after the tab is idle). Each step
    /// records <c>autoUpdate</c>, <c>returned</c>, <c>expected</c>, <c>headBefore</c> / <c>headAfter</c> (the
    /// submodule's HEAD), <c>followed</c> (<c>headAfter</c> is <c>expected</c>), <c>waitedMs</c>, <c>submodules</c> (the
    /// reader's list after it: name, path, state, recorded commit, HEAD, moved, change count), <c>sessionCount</c> (the
    /// tab's own list), <c>toasts</c> (kind, title, detail) and <c>errors</c>; then <c>failed</c>. <c>prefStored</c> /
    /// <c>prefRestored</c>. Every text recorded is sanitized with its URLs' userinfo removed.
    /// </summary>
    internal sealed class QaSubmoduleProbe
    {
        private const string Flag = "-HistqSubmoduleProbe";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(6);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan ListLimit = TimeSpan.FromSeconds(60);

        /// <summary>How long a step with the preference on waits for the submodule to follow.</summary>
        private static readonly TimeSpan FollowLimit = TimeSpan.FromSeconds(60);

        /// <summary>How long a step with the preference off waits, once the tab is idle, before it reads the submodule.</summary>
        private static readonly TimeSpan StayWait = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan RestoreLimit = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);

        private readonly string? _name;
        private readonly string? _flagError;
        private readonly SubmoduleResult _result = new();
        private readonly object _resultGate = new();
        private readonly object _restoreGate = new();
        private readonly List<Action> _listening = [];
        private string _file = string.Empty;
        private string _stateRoot = string.Empty;
        private string _step = "load";
        private int _finished;
        private bool _stateDirMode;
        private WindowManager? _manager;

        /// <summary>The stored preference before the probe changed it; null until read.</summary>
        private bool? _savedPref;
        private Task? _restore;

        /// <summary>The step running: the toasts and errors go to it. UI thread.</summary>
        private SubmoduleStep? _current;

        private QaSubmoduleProbe(string? name, string? flagError)
        {
            _name = name;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaSubmoduleProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            string? name = new LaunchFlags(arguments).String(Flag);
            bool valid = name is { Length: > 0 and <= 64 } && name[0] != '-'
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            return valid
                ? new QaSubmoduleProbe(name, null)
                : new QaSubmoduleProbe(null, $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'");
        }

        /// <summary>Runs the probe once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "submodules.json");
            _stateRoot = paths.Root;
            _stateDirMode = paths.IsStateDirMode;
            _manager = windows;
            _result.Name = _name ?? string.Empty;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1);
            _ = RunAsync(windows, ready);
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            if (_flagError is not null)
            {
                await Task.Run(() => Finish(_flagError, 2));
                return;
            }

            if (!_stateDirMode)
            {
                await Task.Run(() => Finish(
                    $"{StatePaths.StateDirFlag} <dir> is required: the probe changes the autoUpdateSubmodules preference "
                    + "and must not run on the real state folder", 2));
                return;
            }

            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                await ProbeAsync(windows);
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {error.Message}";
                lock (_resultGate)
                    _result.FailedStep = _step;
            }
            finally
            {
                foreach (Action stop in _listening)
                    stop();
                _listening.Clear();
                // Before QaQuit waits for the preference writes, so the stored value is what is saved.
                await RestorePref();
                lock (_resultGate)
                    _result.PrefRestored = _savedPref is null || _restore is { IsCompletedSuccessfully: true };
            }

            if (failure is null && FailedChecks() is { Count: > 0 } failed)
                failure = "checks failed: " + string.Join(", ", failed);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1));
        }

        private async Task ProbeAsync(WindowManager windows)
        {
            (MainWindow window, RepoLayoutView layout) = await QaToastProbe.LayoutAsync(windows);
            RepoTabSession session = layout.QaSession;
            if (session.QaGit is not ({ } runner, { } environment))
                throw new InvalidOperationException("the session has no git runner");
            var git = new QaSyncProbe.SyncGit(runner, environment, session.WorktreeRoot);

            _step = "profile";
            if (await Task.WhenAny(session.ProfileResolved, Task.Delay(StepLimit)) != session.ProfileResolved)
                throw new TimeoutException($"the tab's profile was not bound within {StepLimit.TotalMinutes} minutes");
            await QaRepoProbes.OpIdleAsync(session, "the start");

            _step = "preconditions";
            var pre = new SubmodulePreconditions();
            lock (_resultGate)
                _result.Preconditions = pre;
            string? branch = (session.ShownRefs?.Head as Head.Branch)?.Name;
            pre.Branch = branch is null ? null : Shown(branch);
            var clock = Stopwatch.StartNew();
            session.LoadSubmodules();
            while (session.Submodules is null && session.SubmodulesFailure is null && clock.Elapsed < ListLimit)
                await Task.Delay(Poll);
            IReadOnlyList<Submodule> list = session.Submodules ?? [];
            Submodule? submodule = list.FirstOrDefault(each => !SubmoduleDetail.IsNestedIn(each.Path, list));
            string? folder = submodule is null ? null : session.SubmoduleFolder(submodule.Path);
            pre.Path = submodule is null ? null : Shown(submodule.Path);
            pre.Recorded = submodule?.RecordedCommit;
            pre.Head = (submodule?.State as SubmoduleState.CheckedOut)?.Head;
            pre.Detached = submodule?.State is SubmoduleState.CheckedOut { Branch: null };
            if (submodule is { State: SubmoduleState.CheckedOut { Branch: not null }, ChangeCount: 0, IsMoved: false }
                && folder is not null)
            {
                // `git submodule add` leaves it on a branch, where the auto-update leaves it alone: detached first, on
                // the same commit (no file changes).
                await (git with { Root = folder }).TextAsync("checkout", "--detach");
                pre.DetachedByProbe = true;
                pre.Detached = true;
            }

            pre.Clean = submodule?.ChangeCount == 0;
            pre.ListFailure = session.SubmodulesFailure is { } listFailure ? Shown(listFailure) : null;
            bool stored = await Task.Run(() => windows.Preferences.Get<bool>(PrefKey.AutoUpdateSubmodules));
            pre.PrefStored = stored;
            var missing = new List<string>();
            if (branch is null)
                missing.Add("HEAD is not on a branch");
            if (submodule is null || folder is null)
                missing.Add("the repo has no top-level submodule");
            else if (pre.Head is null)
                missing.Add($"{submodule.Path} is not checked out");
            else if (pre.Detached != true || pre.Clean != true || submodule.IsMoved)
                missing.Add($"{submodule.Path} must be detached, clean and on its recorded commit");
            pre.Ok = missing.Count == 0;
            if (missing.Count > 0)
                throw new InvalidOperationException(string.Join("; ", missing));
            string path = submodule!.Path;
            string recorded = submodule.RecordedCommit;
            SubmoduleSnapshot Snapshot(Submodule each) => new()
            {
                Name = Shown(each.Name),
                Path = Shown(each.Path),
                State = each.State switch
                {
                    SubmoduleState.CheckedOut => "checkedOut",
                    SubmoduleState.NotCheckedOut => "notCheckedOut",
                    _ => "notInitialized",
                },
                Recorded = each.RecordedCommit,
                Head = (each.State as SubmoduleState.CheckedOut)?.Head,
                Moved = each.IsMoved,
                Changes = each.ChangeCount,
            };

            _step = "make";
            string userName = (await git.ConfigAsync("user.name")) ?? "Histq QA";
            string userEmail = (await git.ConfigAsync("user.email")) ?? "qa@histq.invalid";
            var sub = git with { Root = folder! };
            string moved = await sub.CommitAsync((userName, userEmail), recorded, $"histq submodule probe {_name}");
            string head = await git.RevAsync("HEAD") ?? throw new InvalidOperationException("HEAD names no commit");
            string index = Path.Combine(_stateRoot, $"submodule-probe-{_name}.index");
            string commit;
            try
            {
                var temporary = git with { Env = new Dictionary<string, string>(git.Env) { ["GIT_INDEX_FILE"] = index } };
                await temporary.TextAsync("read-tree", "HEAD");
                await temporary.TextAsync("update-index", "--cacheinfo", $"160000,{moved},{path}");
                string tree = (await temporary.TextAsync("write-tree")).Trim();
                commit = (await git.TextAsync(
                    "-c", "user.name=" + userName, "-c", "user.email=" + userEmail,
                    "commit-tree", "-p", head, "-m", $"histq submodule probe {_name}: move {path}", tree)).Trim();
            }
            finally
            {
                File.Delete(index);
            }

            lock (_resultGate)
            {
                _result.SubmoduleCommit = moved;
                _result.Commit = commit;
                _result.Head = head;
            }

            Listen(session);
            string label = commit[..Math.Min(7, commit.Length)];
            foreach ((string id, bool on, bool forward) in new[]
            {
                ("on-forward", true, true), ("on-back", true, false), ("off-forward", false, true), ("off-back", false, false),
            })
            {
                _step = id;
                var step = new SubmoduleStep { Id = id, AutoUpdate = on };
                lock (_resultGate)
                    _result.Steps.Add(step);
                if (await Task.Run(() => windows.Preferences.Get<bool>(PrefKey.AutoUpdateSubmodules)) != on)
                {
                    lock (_restoreGate)
                        _savedPref ??= stored;
                    await windows.SetPreference(PrefKey.AutoUpdateSubmodules, on);
                }

                // With it on the submodule follows the commit HEAD records; with it off it stays on the recorded one.
                step.Expected = on && forward ? moved : recorded;
                step.HeadBefore = await sub.RevAsync("HEAD");
                var stepClock = Stopwatch.StartNew();
                _current = step;
                Task<bool> checkout = forward
                    ? session.CheckoutCommitAsync(commit, label)
                    : session.CheckoutBranchAsync(branch!, GitOperations.AutostashMode.Carry);
                if (await Task.WhenAny(checkout, Task.Delay(StepLimit)) != checkout)
                    throw new TimeoutException($"{id}: the checkout did not end within {StepLimit.TotalMinutes} minutes");
                step.Returned = await checkout;
                await QaRepoProbes.OpIdleAsync(session, id);
                if (on)
                {
                    while (await sub.RevAsync("HEAD") != step.Expected && stepClock.Elapsed < FollowLimit)
                        await Task.Delay(Poll);
                }
                else
                {
                    await Task.Delay(StayWait);
                }

                // The auto-update is an operation of its own, after the checkout's.
                await QaRepoProbes.OpIdleAsync(session, id);
                step.HeadAfter = await sub.RevAsync("HEAD");
                step.Followed = step.HeadAfter == step.Expected;
                step.WaitedMs = Math.Round(stepClock.Elapsed.TotalMilliseconds, 1);
                step.RepoHead = await git.RevAsync("HEAD");
                step.Submodules = [.. (await SubmoduleReader.ListAsync(git.Runner, git.Root, git.Env)).Select(Snapshot)];
                step.SessionCount = session.Submodules?.Count;
                _current = null;
            }
        }

        /// <summary>Records <paramref name="session"/>'s toasts and errors in the step running.</summary>
        private void Listen(RepoTabSession session)
        {
            session.WriteFailed += OnWriteFailed;
            session.OperationSucceeded += OnSucceeded;
            session.QaOperationFailed += OnOperationFailed;

            void OnWriteFailed(WriteProblem problem) => Toast(problem.Kind, problem.Title, problem.Detail);

            void OnSucceeded(string title, string? detail) => Toast(ToastKind.Success, title, detail);

            void OnOperationFailed(string operation, Exception error) =>
                _current?.Errors.Add(Shown($"{Shown(operation)}: {error.GetType().Name}: {error.Message}"));

            _listening.Add(() =>
            {
                session.WriteFailed -= OnWriteFailed;
                session.OperationSucceeded -= OnSucceeded;
                session.QaOperationFailed -= OnOperationFailed;
            });
        }

        private void Toast(ToastKind kind, string title, string? detail)
        {
            if (_current is not { } step)
                return;
            step.Toasts.Add(new SubmoduleToast
            {
                Kind = kind.ToString(),
                Title = Shown(title),
                Detail = detail is null ? null : Shown(detail),
            });
        }

        private static string Shown(string text) => DisplayText.Sanitize(DisplayText.RedactUrlCredentials(text), 500);

        /// <summary>The checks, each step's misses in its <c>failed</c>; the names of the steps that missed any.</summary>
        private List<string> FailedChecks()
        {
            lock (_resultGate)
            {
                var failed = new List<string>();
                if (_result.Preconditions is not { Ok: true })
                    failed.Add("preconditions");
                if (_result.Steps.Count != 4)
                    failed.Add("steps");
                if (_result.PrefRestored != true)
                    failed.Add("prefRestored");
                foreach (SubmoduleStep step in _result.Steps)
                {
                    Check(step, "returned", step.Returned == true);
                    Check(step, "followed", step.Followed == true);
                    bool updated = step.Toasts.Any(toast => toast.Kind == nameof(ToastKind.Success)
                        && toast.Title.StartsWith("Updated ", StringComparison.Ordinal));
                    // Forward with it on: the update's own toast names it; with it off nothing runs.
                    if (step.AutoUpdate && step.Id.EndsWith("forward", StringComparison.Ordinal))
                        Check(step, "updatedToast", updated);
                    if (!step.AutoUpdate)
                        Check(step, "noUpdate", !updated);
                    // No failure and no warning (a submodule left alone or failed is one).
                    Check(step, "noFailure", step.Errors.Count == 0
                        && step.Toasts.All(toast => toast.Kind == nameof(ToastKind.Success)));
                }

                failed.AddRange(_result.Steps.Where(step => step.Failed.Count > 0).Select(step => step.Id));
                return failed;
            }
        }

        private static void Check(SubmoduleStep step, string check, bool ok)
        {
            if (!ok && !step.Failed.Contains(check))
                step.Failed.Add(check);
        }

        /// <summary>Puts back the preference read before the first step changed it, once (nothing before that): queued
        /// after every preference write. The task never faults.</summary>
        private Task RestorePref()
        {
            lock (_restoreGate)
            {
                if (_restore is null && _savedPref is { } saved && _manager is { } manager)
                    _restore = manager.SetPreference(PrefKey.AutoUpdateSubmodules, saved);
                return _restore ?? Task.CompletedTask;
            }
        }

        /// <summary>Puts the preference back when the run did not, writes submodules.json (with
        /// <paramref name="error"/>, sanitized), then exits with <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(string? error, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                if (!RestorePref().Wait(RestoreLimit))
                    Trace.WriteLine("Histq: the submodule probe's preference restore still running at exit");
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: the submodule probe's preference not restored: {failure.GetType().Name}");
            }

            try
            {
                string? text = null;
                lock (_resultGate)
                {
                    _result.Error = error is null ? null : Shown(error);
                    _result.Ok = error is null;
                    _result.Exit = code;
                }

                for (int attempt = 1; text is null; attempt++)
                {
                    try
                    {
                        lock (_resultGate)
                            text = JsonSerializer.Serialize(_result, QaFlags.JsonOptions);
                    }
                    catch (InvalidOperationException) when (attempt < 5)
                    {
                        Thread.Sleep(50);
                    }
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, text);
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>submodules.json: shas, kinds, sanitized names, titles and texts, booleans, counts and timings.</summary>
        private sealed class SubmoduleResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public int Exit { get; set; }
            public string Name { get; set; } = string.Empty;
            public string? FailedStep { get; set; }
            public SubmodulePreconditions? Preconditions { get; set; }

            /// <summary>The repo's HEAD before the steps, the commit made in the submodule and the one made in the repo
            /// (which records the submodule at it).</summary>
            public string? Head { get; set; }
            public string? SubmoduleCommit { get; set; }
            public string? Commit { get; set; }
            public List<SubmoduleStep> Steps { get; set; } = [];
            public bool? PrefRestored { get; set; }
        }

        private sealed class SubmodulePreconditions
        {
            public bool Ok { get; set; }
            public string? Branch { get; set; }
            public string? Path { get; set; }
            public string? Recorded { get; set; }
            public string? Head { get; set; }
            public bool? Detached { get; set; }

            /// <summary>It was on a branch and the probe detached it (same commit).</summary>
            public bool? DetachedByProbe { get; set; }
            public bool? Clean { get; set; }
            public string? ListFailure { get; set; }
            public bool? PrefStored { get; set; }
        }

        private sealed class SubmoduleStep
        {
            public string Id { get; set; } = string.Empty;
            public bool AutoUpdate { get; set; }
            public bool? Returned { get; set; }
            public string? Expected { get; set; }
            public string? HeadBefore { get; set; }
            public string? HeadAfter { get; set; }
            public bool? Followed { get; set; }
            public double? WaitedMs { get; set; }
            public string? RepoHead { get; set; }
            public List<SubmoduleSnapshot>? Submodules { get; set; }
            public int? SessionCount { get; set; }
            public List<SubmoduleToast> Toasts { get; set; } = [];
            public List<string> Errors { get; set; } = [];
            public List<string> Failed { get; set; } = [];
        }

        private sealed class SubmoduleSnapshot
        {
            public string Name { get; set; } = string.Empty;
            public string Path { get; set; } = string.Empty;
            public string State { get; set; } = string.Empty;
            public string? Recorded { get; set; }
            public string? Head { get; set; }
            public bool Moved { get; set; }
            public int Changes { get; set; }
        }

        private sealed class SubmoduleToast
        {
            public string Kind { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string? Detail { get; set; }
        }
    }

    /// <summary>
    /// <c>-HistqCloneDialogProbe &lt;name&gt; -HistqCloneUrl &lt;url&gt; -HistqCloneDest &lt;dest&gt;</c> (QA builds
    /// only; with <c>-HistqSshKey &lt;path&gt;</c> for an ssh URL; run it alone): the phase-11 Repository › Clone… flow of
    /// the installed app on the front window, written to <c>&lt;stateDir&gt;\Probes\clonedialog.json</c>, then the
    /// process quits as File › Exit saves and exits (0 when every check passes, 1 otherwise or when a step threw, 2 for
    /// a bad flag or no QA state folder, 3 when not done in 8 minutes). The URL and the folder are flags of their own,
    /// not values after <c>-HistqCloneDialogProbe</c>: a bare launch argument that is an existing folder opens as a tab
    /// (<see cref="LaunchFlags.Positional"/> gives a flag one value), so a local remote such as
    /// <c>C:\HistqQA\remote.git</c> would open. <c>&lt;dest&gt;</c> is a fully qualified folder that does not exist yet
    /// (a space in it is fine; PowerShell 5 passes <c>'"C:\a b"'</c>). <c>-HistqStateDir &lt;dir&gt;</c> (or
    /// <c>HISTQ_DATA_ROOT</c>) is required: the clone opens in a tab and goes into the recent repos. The clone runs as
    /// the state folder's default profile (as the menu's clone does), or with <c>-HistqSshKey</c> (a fully qualified
    /// existing private key, never read here) as a QA profile with that key and no accounts, so an ssh clone runs
    /// without a prompt; the VM passes the key, it does not seed profiles.json.
    /// <para>Each run opens the dialog as the menu item does (<see cref="WindowManager.CloneAsync"/>), fills it as a user
    /// would (the URL, the location and the folder name from the destination, "Clone submodules" on) and presses Clone
    /// (<see cref="CloneForm"/>'s own start, the button's); its progress lines are read where the dialog shows them (the
    /// form's only writer of its progress text) and its toasts where the flow raises them (then found on the window's
    /// toast host).</para>
    /// <list type="number">
    /// <item><c>clone</c>: <c>&lt;url&gt;</c> into <c>&lt;dest&gt;</c>: <c>dialogAtClick</c> (the dialog made in the
    /// call's own turn), <c>cloneEnabled</c>, <c>startingAtSubmit</c> / <c>inputsOffAtSubmit</c> (the press's own turn),
    /// <c>ms</c>, <c>lineCount</c> and <c>lastLine</c> (as shown), <c>toasts</c> (kind, title, detail, message: as
    /// raised, redacted and sanitized), then the tab: <c>tabOpened</c> (the window's selected tab is the clone, its log
    /// loaded: <c>loadedMs</c>), <c>tabsBefore</c> / <c>tabsAfter</c>, its <c>head</c> and <c>headRef</c>,
    /// <c>originHead</c> (<c>refs/remotes/origin/HEAD</c>), <c>headMatchesOrigin</c>, <c>submodules</c> (the reader's
    /// list: name, path, state, recorded commit, HEAD, moved, change count), <c>submodulesCheckedOut</c> (at least one,
    /// all checked out on their recorded commit) and <c>submoduleWarning</c> (a "Cloning submodules failed"
    /// toast).</item>
    /// <item><c>userinfo</c>: a clone of <c>https://qa:&lt;random&gt;@127.0.0.1:&lt;closed port&gt;/x.git</c> (a port
    /// bound and released first, so the connection is refused without any network) into
    /// <c>&lt;stateDir&gt;\clone-userinfo &lt;name&gt;</c>, with one seeded git-like line holding that URL pushed
    /// through the dialog's progress text right after the press (so the redaction is exercised even when git prints no
    /// URL). Booleans and counts only, never a text (README Secrets): <c>lineCount</c>, <c>rawLinesWithUserinfo</c>
    /// (lines given to the dialog that held the userinfo), <c>seededShown</c>, <c>shownLinesWithUserinfo</c>,
    /// <c>errorTextUserinfoShown</c>, <c>failureToast</c> (a "Clone failed" failure toast raised), <c>toastShown</c> (that
    /// card is up), <c>toastUserinfoShown</c> (its title, detail or message), <c>copyUserinfoShown</c> (its Copy text),
    /// <c>userinfoShown</c> (any of them; false expected) and <c>folderLeft</c> (the destination exists after).</item>
    /// <item><c>cancel</c>: a clone of <c>https://127.0.0.1:&lt;port&gt;/x.git</c> from a loopback listener that accepts
    /// and never answers (git waits in its handshake) into <c>&lt;stateDir&gt;\clone-cancel &lt;name&gt;</c>; once git
    /// made its <c>.git</c> folder (<c>gitFolderBeforeStop</c>, waited for up to <see cref="StopWait"/>) Cancel is
    /// pressed: <c>stoppingShown</c>, then the outcome (<c>Stopped</c>), <c>folderLeft</c> (false: the unfinished
    /// folder removed) and no toast. <c>skipped</c> (not graded, but recorded) when the clone ended by itself first or
    /// no <c>.git</c> folder came in time.</item>
    /// </list>
    /// A run that stopped says where in <c>failedStep</c>; every step lists <c>failed</c>, the checks it missed.
    /// </summary>
    internal sealed partial class QaCloneDialogProbe
    {
        private const string Flag = "-HistqCloneDialogProbe";
        private const string UrlFlag = "-HistqCloneUrl";
        private const string DestFlag = "-HistqCloneDest";
        private const string SshKeyFlag = "-HistqSshKey";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(8);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan FlowLimit = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan FillWait = TimeSpan.FromMilliseconds(400);

        /// <summary>How long the cancel step waits for git's <c>.git</c> folder before it presses Cancel.</summary>
        private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan GitLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

        private readonly string? _name;
        private readonly string? _url;
        private readonly string? _dest;
        private readonly string? _sshKey;
        private readonly string? _flagError;
        private readonly CloneDialogResult _result = new();
        private readonly object _resultGate = new();
        private string _file = string.Empty;
        private string _stateRoot = string.Empty;
        private string _step = "load";
        private int _finished;
        private bool _stateDirMode;

        /// <summary>The userinfo step's password, kept out of the written error text; null before.</summary>
        private volatile string? _secret;

        /// <summary>The toasts the clone flow raised during the step running (raw texts, never written out as such).
        /// UI thread.</summary>
        private List<(ToastKind Kind, string Title, string? Detail, string? Message)>? _toasts;

        private QaCloneDialogProbe(string? name, string? url, string? dest, string? sshKey, string? flagError)
        {
            _name = name;
            _url = url;
            _dest = dest;
            _sshKey = sshKey;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaCloneDialogProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            var flags = new LaunchFlags(arguments);
            string? name = flags.String(Flag);
            bool validName = name is { Length: > 0 and <= 64 } && name[0] != '-'
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            if (!validName)
                return new QaCloneDialogProbe(null, null, null, null, $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'");
            string? url = QaFlags.NonEmpty(flags.String(UrlFlag));
            if (url is null)
                return new QaCloneDialogProbe(name, null, null, null, $"{UrlFlag} must be given");
            string? dest = QaFlags.NonEmpty(flags.String(DestFlag));
            if (dest is null || !Path.IsPathFullyQualified(dest))
                return new QaCloneDialogProbe(name, url, null, null, $"{DestFlag} must be given as a full path");
            string? key = QaFlags.NonEmpty(flags.String(SshKeyFlag));
            if (key is not null && (!Path.IsPathFullyQualified(key) || !File.Exists(key)))
                return new QaCloneDialogProbe(name, url, dest, null, $"{SshKeyFlag} must be the full path of an existing key file");
            return new QaCloneDialogProbe(name, url, dest, key, null);
        }

        /// <summary>Runs the probe once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "clonedialog.json");
            _stateRoot = paths.Root;
            _stateDirMode = paths.IsStateDirMode;
            _result.Name = _name ?? string.Empty;
            _result.Url = _url is null ? null : Shown(_url);
            _result.Dest = _dest is null ? null : Shown(_dest);
            _result.Profile = _sshKey is null ? "default" : "sshKey";
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1);
            _ = RunAsync(windows, ready);
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            if (_flagError is not null)
            {
                await Task.Run(() => Finish(_flagError, 2));
                return;
            }

            if (!_stateDirMode)
            {
                await Task.Run(() => Finish(
                    $"{StatePaths.StateDirFlag} <dir> is required: the clone opens in a tab and goes into the recent "
                    + "repos, which must not be the real state folder's", 2));
                return;
            }

            string? failure = null;
            WindowManager.QaCloneToastRaised += OnToast;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                await ProbeAsync(windows);
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {error.Message}";
                lock (_resultGate)
                    _result.FailedStep = _step;
            }
            finally
            {
                WindowManager.QaCloneToastRaised -= OnToast;
            }

            if (failure is null && FailedChecks() is { Count: > 0 } failed)
                failure = "checks failed: " + string.Join(", ", failed);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1));
        }

        private void OnToast(MainWindow window, ToastKind kind, string title, string? detail, string? message) =>
            _toasts?.Add((kind, title, detail, message));

        private async Task ProbeAsync(WindowManager windows)
        {
            if (windows.Windows.Count == 0)
                throw new InvalidOperationException("no window is open");
            MainWindow window = windows.Windows[0];
            Func<CancellationToken, Task<CloneContext>>? context = _sshKey is null
                ? null
                : ct => SshContextAsync(windows, ct);

            // A fresh state folder opens on the Welcome tab alone: nothing to settle, so the window's content may not
            // be in its XamlRoot yet, and CloneAsync then shows no dialog.
            _step = "window";
            var waited = Stopwatch.StartNew();
            while (window.Content?.XamlRoot is not { } root || DialogGate.IsShowing(root))
            {
                if (waited.Elapsed >= SettleLimit)
                    throw new InvalidOperationException(window.Content?.XamlRoot is null
                        ? "the window's content has no XamlRoot"
                        : "another dialog is up in the window");
                await Task.Delay(Poll);
            }

            // 1. The clone, with its submodules, opened in a tab.
            _step = "clone";
            string folder = Path.TrimEndingDirectorySeparator(_dest!);
            var clone = new CloneDialogStep { Id = "clone" };
            lock (_resultGate)
                _result.Steps.Add(clone);
            (CloneForm form, var toasts) = await DialogRunAsync(clone, windows, window, context, _url!, folder, null);
            List<(string Raw, string Shown)> lines = form.QaLines();
            clone.LastLine = lines.Count > 0 ? Shown(lines[^1].Shown) : null;
            clone.Toasts = [.. toasts.Select(toast => new CloneDialogToast
            {
                Kind = toast.Kind.ToString(),
                Title = Shown(toast.Title),
                Detail = toast.Detail is null ? null : Shown(toast.Detail),
                Message = toast.Message is null ? null : Shown(toast.Message),
            })];
            clone.SubmoduleWarning = toasts.Any(toast => toast.Kind == ToastKind.Warning
                && string.Equals(toast.Title, "Cloning submodules failed", StringComparison.Ordinal));

            _step = "tab";
            var clock = Stopwatch.StartNew();
            RepoLayoutView? layout = null;
            while (layout is null)
            {
                if (clock.Elapsed > LoadLimit)
                    throw new TimeoutException($"the clone's tab did not load within {LoadLimit.TotalSeconds} s");
                if (window.Tabs.SelectedIndex is { } index && window.Tabs.Tabs[index].Path is { } path
                    && PathFlavor.Host.KeysEqual(PathFlavor.Host.Standardized(path), PathFlavor.Host.Standardized(folder))
                    && window.QaContentHost.QaShownLayout(window.Tabs) is { } shown)
                {
                    if (shown.QaLoadFailed)
                        throw new InvalidOperationException("the clone's tab failed to load");
                    if (shown.QaGraph.Data?.Snapshot.IsComplete == true)
                        layout = shown;
                }

                if (layout is null)
                    await Task.Delay(Poll);
            }

            clone.TabOpened = true;
            clone.LoadedMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            clone.TabsAfter = window.Tabs.Tabs.Count;

            _step = "head";
            if (layout.QaSession.QaGit is not ({ } runner, { } environment))
                throw new InvalidOperationException("the clone's session has no git runner");
            var git = new QaSyncProbe.SyncGit(runner, environment, folder);
            clone.Head = await git.RevAsync("HEAD");
            GitResult headRef = await runner.RunAsync(
                ["symbolic-ref", "-q", "HEAD"], folder, environment, null, timeout: GitLimit, allowedExitCodes: [0, 1]);
            clone.HeadRef = headRef.ExitCode == 0 ? Shown(headRef.Text.Trim()) : null;
            clone.OriginHead = await git.RevAsync("refs/remotes/origin/HEAD");
            clone.HeadMatchesOrigin = clone.Head is not null && clone.Head == clone.OriginHead;

            _step = "submodules";
            IReadOnlyList<Submodule> submodules = await SubmoduleReader.ListAsync(runner, folder, environment);
            clone.Submodules = [.. submodules.Select(each => new CloneDialogSubmodule
            {
                Name = Shown(each.Name),
                Path = Shown(each.Path),
                State = each.State switch
                {
                    SubmoduleState.CheckedOut => "checkedOut",
                    SubmoduleState.NotCheckedOut => "notCheckedOut",
                    _ => "notInitialized",
                },
                Recorded = each.RecordedCommit,
                Head = (each.State as SubmoduleState.CheckedOut)?.Head,
                Moved = each.IsMoved,
                Changes = each.ChangeCount,
            })];
            clone.SubmodulesCheckedOut = submodules.Count > 0
                && submodules.All(each => each.State is SubmoduleState.CheckedOut && !each.IsMoved);

            // 2. A failing clone of a URL with a password: no userinfo shown anywhere.
            _step = "userinfo";
            var userinfo = new CloneDialogStep { Id = "userinfo" };
            lock (_resultGate)
                _result.Steps.Add(userinfo);
            string secret = "s" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
            _secret = secret;
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            string url = string.Create(
                System.Globalization.CultureInfo.InvariantCulture, $"https://qa:{secret}@127.0.0.1:{port}/x.git");
            string seed = $"fatal: unable to access '{url}/': seeded by the probe";
            string failing = Path.Combine(_stateRoot, $"clone-userinfo {_name}");
            if (Directory.Exists(failing) || File.Exists(failing))
                throw new InvalidOperationException($"{failing} already exists (use a fresh state folder or another name)");
            (CloneForm failForm, var failToasts) = await DialogRunAsync(userinfo, windows, window, null, url, failing, seed);
            List<(string Raw, string Shown)> failLines = failForm.QaLines();
            userinfo.RawLinesWithUserinfo = failLines.Count(line => HasUserinfo(line.Raw, secret));
            userinfo.ShownLinesWithUserinfo = failLines.Count(line => HasUserinfo(line.Shown, secret));
            userinfo.SeededShown = failLines.Any(line => string.Equals(line.Raw, seed, StringComparison.Ordinal));
            userinfo.ErrorTextUserinfoShown = HasUserinfo(failForm.QaErrorText, secret);
            int found = failToasts.FindIndex(
                each => each.Kind == ToastKind.Failure && string.Equals(each.Title, "Clone failed", StringComparison.Ordinal));
            (ToastKind Kind, string Title, string? Detail, string? Message)? failed = found < 0 ? null : failToasts[found];
            userinfo.FailureToast = failed is not null;
            userinfo.Toasts = [.. failToasts.Select(each => new CloneDialogToast
            {
                Kind = each.Kind.ToString(),
                Title = Shown(each.Title),
            })];
            if (failed is { } raised)
            {
                userinfo.ToastUserinfoShown = HasUserinfo(raised.Title, secret) || HasUserinfo(raised.Detail, secret)
                    || HasUserinfo(raised.Message, secret);
                (bool cardShown, _, _, string? copy) =
                    window.QaToasts.QaFind(raised.Kind, raised.Title, raised.Detail, raised.Message, null);
                userinfo.ToastShown = cardShown;
                userinfo.CopyUserinfoShown = HasUserinfo(copy, secret);
            }

            userinfo.UserinfoShown = userinfo.ShownLinesWithUserinfo > 0 || userinfo.ErrorTextUserinfoShown == true
                || userinfo.ToastUserinfoShown == true || userinfo.CopyUserinfoShown == true;
            userinfo.FolderLeft = Directory.Exists(failing);

            // 3. Cancel while git waits on a server that never answers: git stops and its folder is removed.
            _step = "cancel";
            var cancel = new CloneDialogStep { Id = "cancel" };
            lock (_resultGate)
                _result.Steps.Add(cancel);
            string stopped = Path.Combine(_stateRoot, $"clone-cancel {_name}");
            if (Directory.Exists(stopped) || File.Exists(stopped))
                throw new InvalidOperationException($"{stopped} already exists (use a fresh state folder or another name)");
            var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            var held = new List<System.Net.Sockets.TcpClient>();
            silent.Start();
            try
            {
                int silentPort = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // Accepted and never answered: git's TLS handshake waits.
                        while (true)
                        {
                            System.Net.Sockets.TcpClient client = await silent.AcceptTcpClientAsync();
                            lock (held)
                                held.Add(client);
                        }
                    }
                    catch (Exception error) when (error is System.Net.Sockets.SocketException or ObjectDisposedException
                                                      or InvalidOperationException)
                    {
                        // The listener stopped.
                    }
                });
                string silentUrl = string.Create(
                    System.Globalization.CultureInfo.InvariantCulture, $"https://127.0.0.1:{silentPort}/x.git");
                (_, var cancelToasts) = await DialogRunAsync(cancel, windows, window, null, silentUrl, stopped, null, async form =>
                {
                    // Git makes the folder and its .git before it reaches the server.
                    var wait = Stopwatch.StartNew();
                    while (!Directory.Exists(Path.Combine(stopped, ".git")) && wait.Elapsed < StopWait
                           && form.QaOutcome is null)
                    {
                        await Task.Delay(Poll);
                    }

                    if (form.QaOutcome is not null || !Directory.Exists(Path.Combine(stopped, ".git")))
                    {
                        cancel.Skipped = form.QaOutcome is null
                            ? "git made no .git folder in time; stopped anyway"
                            : "the clone ended by itself before Cancel";
                    }

                    cancel.GitFolderBeforeStop = Directory.Exists(Path.Combine(stopped, ".git"));
                    form.QaStop();
                    cancel.StoppingShown = string.Equals(
                        form.QaLineText, CloneFlow.ShownProgress("Stopping…"), StringComparison.Ordinal);
                });
                cancel.Toasts = [.. cancelToasts.Select(each => new CloneDialogToast
                {
                    Kind = each.Kind.ToString(),
                    Title = Shown(each.Title),
                })];
                cancel.FolderLeft = Directory.Exists(stopped);
            }
            finally
            {
                silent.Stop();
                lock (held)
                {
                    foreach (System.Net.Sockets.TcpClient client in held)
                        client.Dispose();
                }
            }
        }

        /// <summary>
        /// One Clone dialog run on <paramref name="window"/>: opened as the menu item opens it, filled, Clone pressed
        /// (then <paramref name="seed"/>, when given, shown through the form's progress text in the same turn, and
        /// <paramref name="during"/> run while the clone runs), the flow awaited (at most <see cref="FlowLimit"/>;
        /// Cancel then, and the run fails). A form whose Clone is off closes and fails the run with its problem. The
        /// form and the toasts the flow raised.
        /// </summary>
        private async Task<(CloneForm Form, List<(ToastKind Kind, string Title, string? Detail, string? Message)> Toasts)>
            DialogRunAsync(
                CloneDialogStep step, WindowManager windows, MainWindow window,
                Func<CancellationToken, Task<CloneContext>>? context, string url, string folder, string? seed,
                Func<CloneForm, Task>? during = null)
        {
            step.FolderBefore = Directory.Exists(folder) || File.Exists(folder);
            step.TabsBefore = window.Tabs.Tabs.Count;
            var toasts = new List<(ToastKind Kind, string Title, string? Detail, string? Message)>();
            CloneForm? form = null;
            void OnOpened(CloneForm opened) => form = opened;
            CloneForm.QaOpened += OnOpened;
            Task flow;
            try
            {
                flow = windows.CloneAsync(window, context);
            }
            finally
            {
                CloneForm.QaOpened -= OnOpened;
            }

            step.DialogAtClick = form is not null;
            if (form is null)
                throw new InvalidOperationException("the Clone dialog did not open (another dialog is up?)");
            await QaTabProbes.FramesAsync(2);
            form.QaFill(url, Path.GetDirectoryName(folder)!, Path.GetFileName(folder), submodules: true);
            // TextChanged comes after the change: the form settles first.
            await Task.Delay(FillWait);
            await QaTabProbes.FramesAsync(2);
            step.CloneEnabled = form.QaCloneEnabled;
            if (step.CloneEnabled != true)
            {
                string problem = Shown(form.QaErrorText);
                form.QaStop();
                await flow;
                throw new InvalidOperationException($"{step.Id}: Clone is off: {problem}");
            }

            _toasts = toasts;
            var clock = Stopwatch.StartNew();
            _ = form.QaSubmitAsync();
            step.StartingAtSubmit = form.QaStatusShown
                && string.Equals(form.QaLineText, CloneFlow.ShownProgress("Starting…"), StringComparison.Ordinal);
            step.InputsOffAtSubmit = !form.QaInputsEnabled;
            if (seed is not null)
                form.QaShow(seed);
            if (during is not null)
                await during(form);
            if (await Task.WhenAny(flow, Task.Delay(FlowLimit)) != flow)
            {
                form.QaStop();
                throw new TimeoutException($"{step.Id}: the clone did not end within {FlowLimit.TotalMinutes} minutes");
            }

            await flow;
            // A toast raised after the flow's tab open is in this turn already.
            _toasts = null;
            step.Ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            step.LineCount = form.QaLines().Count;
            step.Outcome = form.QaOutcome;
            step.FolderAfter = Directory.Exists(folder);
            step.TabsAfter = window.Tabs.Tabs.Count;
            return (form, toasts);
        }

        /// <summary>The clone's context with <c>-HistqSshKey</c>: git of the gitPath preference, a QA profile with the
        /// key, no accounts. Off the UI thread.</summary>
        private async Task<CloneContext> SshContextAsync(WindowManager windows, CancellationToken ct)
        {
            GitExecutable git = await GitWarmup.GitAsync(windows.Preferences.Get<string>(PrefKey.GitPath), ct)
                .ConfigureAwait(false);
            return new CloneContext(
                new GitRunner(git.ExecutablePath), QaRepoProbes.FetchProfile(_sshKey),
                GitInvocation.BaseEnvironment(gitExecutable: git.ExecutablePath), []);
        }

        /// <summary><paramref name="text"/> holds the seeded password or any URL userinfo (<c>scheme://…@</c>).</summary>
        private static bool HasUserinfo(string? text, string secret) =>
            text is not null && (text.Contains(secret, StringComparison.Ordinal) || UserinfoPattern().IsMatch(text));

        private static string Shown(string text) => DisplayText.Sanitize(DisplayText.RedactUrlCredentials(text), 500);

        /// <summary>The checks, each step's misses in its <c>failed</c>; the names of the steps that missed any.</summary>
        private List<string> FailedChecks()
        {
            lock (_resultGate)
            {
                var failed = new List<string>();
                CloneDialogStep? clone = _result.Steps.FirstOrDefault(step => step.Id == "clone");
                CloneDialogStep? userinfo = _result.Steps.FirstOrDefault(step => step.Id == "userinfo");
                if (clone is null || userinfo is null)
                    failed.Add("steps");
                if (clone is not null)
                {
                    Check(clone, "dialogAtClick", clone.DialogAtClick == true);
                    Check(clone, "cloneEnabled", clone.CloneEnabled == true);
                    Check(clone, "startingAtSubmit", clone.StartingAtSubmit == true && clone.InputsOffAtSubmit == true);
                    Check(clone, "cloned", clone.Outcome == nameof(CloneOutcome.Cloned));
                    Check(clone, "tabOpened", clone.TabOpened == true);
                    Check(clone, "headMatchesOrigin", clone.HeadMatchesOrigin == true);
                    Check(clone, "submodulesCheckedOut", clone.SubmodulesCheckedOut == true);
                    Check(clone, "noWarning", clone.SubmoduleWarning != true
                        && clone.Toasts?.All(toast => toast.Kind == nameof(ToastKind.Success)) != false);
                }

                if (userinfo is not null)
                {
                    Check(userinfo, "dialogAtClick", userinfo.DialogAtClick == true);
                    Check(userinfo, "startingAtSubmit", userinfo.StartingAtSubmit == true);
                    Check(userinfo, "failed", userinfo.Outcome == nameof(CloneOutcome.Failed));
                    Check(userinfo, "failureToast", userinfo.FailureToast == true && userinfo.ToastShown == true);
                    Check(userinfo, "seededShown", userinfo.SeededShown == true);
                    Check(userinfo, "noUserinfo", userinfo.UserinfoShown == false);
                    Check(userinfo, "folderRemoved", userinfo.FolderLeft == false);
                }

                CloneDialogStep? cancel = _result.Steps.FirstOrDefault(step => step.Id == "cancel");
                if (cancel is null && userinfo is not null)
                    failed.Add("steps");
                if (cancel is not null)
                {
                    Check(cancel, "dialogAtClick", cancel.DialogAtClick == true);
                    // Graded only when Cancel stopped a git that had made its folder.
                    if (cancel.Skipped is null)
                    {
                        Check(cancel, "stoppingShown", cancel.StoppingShown == true);
                        Check(cancel, "stopped", cancel.Outcome == nameof(CloneOutcome.Stopped));
                        Check(cancel, "folderRemoved", cancel.FolderLeft == false);
                        Check(cancel, "noToast", cancel.Toasts is null or { Count: 0 });
                    }
                }

                failed.AddRange(_result.Steps.Where(step => step.Failed.Count > 0).Select(step => step.Id));
                return failed;
            }
        }

        private static void Check(CloneDialogStep step, string check, bool ok)
        {
            if (!ok && !step.Failed.Contains(check))
                step.Failed.Add(check);
        }

        /// <summary>Writes clonedialog.json (with <paramref name="error"/>, sanitized), then exits with
        /// <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(string? error, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                string? text = null;
                lock (_resultGate)
                {
                    _result.Error = error is null ? null : Shown(error);
                    if (_result.Error is not null && _secret is { } secret)
                        _result.Error = _result.Error.Replace(secret, "REMOVED", StringComparison.Ordinal);
                    _result.Ok = error is null;
                    _result.Exit = code;
                }

                for (int attempt = 1; text is null; attempt++)
                {
                    try
                    {
                        lock (_resultGate)
                            text = JsonSerializer.Serialize(_result, QaFlags.JsonOptions);
                    }
                    catch (InvalidOperationException) when (attempt < 5)
                    {
                        Thread.Sleep(50);
                    }
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, text);
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"[A-Za-z][A-Za-z0-9+.\-]*://[^\s/@]*@")]
        private static partial System.Text.RegularExpressions.Regex UserinfoPattern();

        /// <summary>clonedialog.json: shas, kinds, sanitized names and titles, booleans, counts and timings; the userinfo
        /// step holds no text from git or a toast.</summary>
        private sealed class CloneDialogResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public int Exit { get; set; }
            public string Name { get; set; } = string.Empty;
            public string? Url { get; set; }
            public string? Dest { get; set; }
            public string? Profile { get; set; }
            public string? FailedStep { get; set; }
            public List<CloneDialogStep> Steps { get; set; } = [];
        }

        private sealed class CloneDialogStep
        {
            public string Id { get; set; } = string.Empty;
            public bool? DialogAtClick { get; set; }
            public bool? CloneEnabled { get; set; }
            public bool? StartingAtSubmit { get; set; }
            public bool? InputsOffAtSubmit { get; set; }
            public string? Outcome { get; set; }
            public double? Ms { get; set; }
            public int? LineCount { get; set; }
            public string? LastLine { get; set; }
            public bool? FolderBefore { get; set; }
            public bool? FolderAfter { get; set; }
            public int? TabsBefore { get; set; }
            public int? TabsAfter { get; set; }
            public List<CloneDialogToast>? Toasts { get; set; }
            public bool? TabOpened { get; set; }
            public double? LoadedMs { get; set; }
            public string? Head { get; set; }
            public string? HeadRef { get; set; }
            public string? OriginHead { get; set; }
            public bool? HeadMatchesOrigin { get; set; }
            public List<CloneDialogSubmodule>? Submodules { get; set; }
            public bool? SubmodulesCheckedOut { get; set; }
            public bool? SubmoduleWarning { get; set; }
            public int? RawLinesWithUserinfo { get; set; }
            public int? ShownLinesWithUserinfo { get; set; }
            public bool? SeededShown { get; set; }
            public bool? ErrorTextUserinfoShown { get; set; }
            public bool? FailureToast { get; set; }
            public bool? ToastShown { get; set; }
            public bool? ToastUserinfoShown { get; set; }
            public bool? CopyUserinfoShown { get; set; }
            public bool? UserinfoShown { get; set; }
            public bool? FolderLeft { get; set; }

            /// <summary>The cancel step: why its checks were not graded (the clone ended first, or git made no .git
            /// folder in time); null when they were.</summary>
            public string? Skipped { get; set; }
            public bool? GitFolderBeforeStop { get; set; }
            public bool? StoppingShown { get; set; }
            public List<string> Failed { get; set; } = [];
        }

        private sealed class CloneDialogToast
        {
            public string Kind { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public string? Detail { get; set; }
            public string? Message { get; set; }
        }

        private sealed class CloneDialogSubmodule
        {
            public string Name { get; set; } = string.Empty;
            public string Path { get; set; } = string.Empty;
            public string State { get; set; } = string.Empty;
            public string? Recorded { get; set; }
            public string? Head { get; set; }
            public bool Moved { get; set; }
            public int Changes { get; set; }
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

    /// <summary>
    /// <c>-HistqPatchProbe &lt;name&gt;</c> (QA builds only; with a repo tab on a fresh fx-ops copy, e.g. <c>-HistqOpen
    /// &lt;copy&gt;</c>; run it alone): the phase-12 patch flows of the installed app on the front window's selected repo
    /// tab once its log is complete, each through the call its menu item or dialog button makes, written to
    /// <c>&lt;stateDir&gt;\Probes\patch.json</c>, then the process quits as File › Exit saves and exits (0 when every
    /// check passes, 1 otherwise or when a step threw, 2 for a bad name or no QA state folder, 3 when not done in 5
    /// minutes). <c>-HistqStateDir &lt;dir&gt;</c> (or <c>HISTQ_DATA_ROOT</c>) is required: the saved patch is written to
    /// <c>&lt;stateDir&gt;\Probes\patch &lt;name&gt;.patch</c> (a space in its path) and deleted at the end. No preference
    /// is changed; the fixture copy is left with the series applied again (redo).
    /// <para>Preconditions (checked first, <c>preconditions</c>; any miss fails the run before a write): HEAD on a branch
    /// whose two newest commits have one parent each, nothing staged, no conflicted file, no operation in progress, a
    /// <c>conflict</c> branch whose tip HEAD does not contain (fx-ops: its change of conflict.txt), no patch file
    /// yet. fx-ops' unstaged app.txt is fine.</para>
    /// Steps, in order:
    /// <list type="number">
    /// <item><c>copy</c>: Copy 2 Commits as Patch of HEAD and HEAD~1 (<see cref="RepoTabSession.CopyPatchAsync"/>), then
    /// the clipboard's text read back: its UTF-8 byte count, LF only, its mail count.</item>
    /// <item><c>save</c>: Save 2 Commits as Patch… without its picker (<see cref="RepoTabSession.QaSavePatchAsync"/>, the
    /// export the picked file gets): the file's byte count, LF only, its mail count, the same bytes as the clipboard's.</item>
    /// <item><c>reset</c>: <c>git reset --keep HEAD~2</c> run raw (the tab sees it through its watcher).</item>
    /// <item><c>preview</c>: the Apply Patch dialog's read of the saved file (<see cref="RepoTabSession.ReadPatchFileAsync"/>):
    /// its verdict kind, file count, mailbox and mail count.</item>
    /// <item><c>apply</c>: Apply as Commits (<see cref="RepoTabSession.ApplyPatchCommitsAsync"/>): two commits on the reset
    /// HEAD whose tree is the first HEAD's, the journal's last entry an <c>Am</c> titled "Apply 2 patches", Undo's
    /// label.</item>
    /// <item><c>undo</c> and <c>redo</c>: the Undo and Redo buttons' calls (<see cref="RepoTabSession.UndoAsync"/>,
    /// <see cref="RepoTabSession.RedoAsync"/>): HEAD back at the reset commit, then at the applied one again.</item>
    /// <item><c>conflict</c>: Copy as Patch of the <c>conflict</c> branch's tip, Apply Patch from Clipboard's read
    /// (<see cref="RepoTabSession.ReadClipboardPatchAsync"/>), Apply as Commits: it stops, the am is in progress and the
    /// banner shows "Applying patch 1/1: &lt;subject&gt; onto &lt;branch&gt;" with Skip (its text recorded).</item>
    /// <item><c>abort</c>: the banner's Abort once confirmed (<see cref="RepoTabSession.AbortOperationAsync"/>): HEAD back,
    /// no operation in progress, the banner gone.</item>
    /// </list>
    /// Never recorded: a patch's text, a path or a commit's subject. Each step records shas (<c>headBefore</c>,
    /// <c>headAfter</c>), byte counts and LF-only flags, mail and file counts, the journal's counts and its last entries'
    /// kinds and titles (Histq's own), the toasts' kinds and titles, the errors' kinds, the banner's title (Histq's words
    /// and the branch), <c>ms</c> and <c>timing</c> as <see cref="QaSyncProbe"/>'s (the footer's running status in the
    /// click's own turn, the frames to the session's RunningChanged and to the first frame showing it); then
    /// <c>failed</c>, the checks the step missed.
    /// </summary>
    internal sealed class QaPatchProbe
    {
        private const string Flag = "-HistqPatchProbe";
        private const string ConflictRef = "refs/heads/conflict";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan ShownLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan GitLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

        private readonly string? _name;
        private readonly string? _flagError;
        private readonly PatchResult _result = new();
        private string _file = string.Empty;
        private string _patchFile = string.Empty;
        private string _step = "load";
        private int _finished;
        private bool _stateDirMode;

        /// <summary>What <see cref="_result"/> is changed (UI thread) and serialized (<see cref="Finish"/>, any thread)
        /// under.</summary>
        private readonly object _resultGate = new();

        /// <summary>The step running: the toasts and errors go to it. UI thread.</summary>
        private PatchStep? _current;

        /// <summary>Takes the probe's handlers off the session (<see cref="Listen"/>). UI thread.</summary>
        private readonly List<Action> _listening = [];

        private QaPatchProbe(string? name, string? flagError)
        {
            _name = name;
            _flagError = flagError;
        }

        /// <summary>The probe of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaPatchProbe? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            string? name = new LaunchFlags(arguments).String(Flag);
            bool valid = name is { Length: > 0 and <= 64 } && name[0] != '-'
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
            return valid
                ? new QaPatchProbe(name, null)
                : new QaPatchProbe(null, $"the name must be 1-64 letters, digits, _ or - (not first), not '{name}'");
        }

        /// <summary>Runs the probe once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "patch.json");
            _patchFile = Path.Combine(paths.Root, "Probes", $"patch {_name ?? "x"}.patch");
            _stateDirMode = paths.IsStateDirMode;
            _result.Name = _name ?? string.Empty;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1);
            _ = RunAsync(windows, ready);
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            if (_flagError is not null)
            {
                await Task.Run(() => Finish(_flagError, 2));
                return;
            }

            if (!_stateDirMode)
            {
                await Task.Run(() => Finish(
                    $"{StatePaths.StateDirFlag} <dir> is required: the probe writes its patch file in the state folder "
                    + "and must not run on the real one", 2));
                return;
            }

            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                await ProbeAsync(windows);
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {error.Message}";
                lock (_resultGate)
                    _result.FailedStep = _step;
            }
            finally
            {
                try
                {
                    File.Delete(_patchFile);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Left in the state folder: the next run's precondition says so.
                }
            }

            if (failure is null && FailedChecks() is { Count: > 0 } failed)
                failure = "checks failed: " + string.Join(", ", failed);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1));
        }

        private async Task ProbeAsync(WindowManager windows)
        {
            (MainWindow window, RepoLayoutView layout) = await QaToastProbe.LayoutAsync(windows);
            RepoTabSession session = layout.QaSession;
            if (!ReferenceEquals(window.SelectedSession, session))
                throw new InvalidOperationException("the command bar does not follow the shown repo tab's session");
            if (session.QaGit is not ({ } runner, { } environment))
                throw new InvalidOperationException("the session has no git runner");
            var git = new QaSyncProbe.SyncGit(runner, environment, session.WorktreeRoot);

            _step = "profile";
            if (await Task.WhenAny(session.ProfileResolved, Task.Delay(StepLimit)) != session.ProfileResolved)
                throw new TimeoutException($"the tab's profile was not bound within {StepLimit.TotalMinutes} minutes");
            await QaRepoProbes.OpIdleAsync(session, "the start");

            try
            {
                Listen(session);
                await StepsAsync(window, layout, session, git);
            }
            finally
            {
                foreach (Action stop in _listening)
                    stop();
                _listening.Clear();
            }
        }

        private async Task StepsAsync(MainWindow window, RepoLayoutView layout, RepoTabSession session, QaSyncProbe.SyncGit git)
        {
            _step = "preconditions";
            var pre = new PatchPreconditions();
            lock (_resultGate)
                _result.Preconditions = pre;
            string? head = await git.RevAsync("HEAD");
            string? parent = await git.RevAsync("HEAD~1");
            string? start = await git.RevAsync("HEAD~2");
            string? conflictTip = await git.RevAsync(ConflictRef);
            pre.Head = head;
            pre.Base = start;
            pre.Conflict = conflictTip;
            pre.Branch = session.ShownRefs?.Head is Head.Branch branch ? Shown(branch.Name) : null;
            pre.NoMerges = start is not null
                && (await git.TextAsync("rev-list", "--count", "--min-parents=2", start + "..HEAD")).Trim() == "0";
            pre.Staged = (await RunAsync(git, ["diff", "--cached", "--quiet"], [0, 1])).ExitCode == 1;
            pre.Conflicted = session.ShownStatus?.Conflicted.Count ?? 0;
            pre.OperationInProgress = session.OperationState?.IsOperationInProgress == true;
            pre.ConflictOutsideHead = conflictTip is not null
                && (await RunAsync(git, ["merge-base", "--is-ancestor", conflictTip, "HEAD"], [0, 1])).ExitCode == 1;
            pre.PatchFileFree = !File.Exists(_patchFile) && !Directory.Exists(_patchFile);
            var missing = new List<string>();
            if (head is null || parent is null || start is null || pre.Branch is null)
                missing.Add("HEAD is not on a branch with two commits before it");
            if (!pre.NoMerges)
                missing.Add("a merge is among HEAD's two newest commits");
            if (pre.Staged || pre.Conflicted > 0 || pre.OperationInProgress)
                missing.Add("something is staged or conflicted, or an operation is in progress");
            if (!pre.ConflictOutsideHead)
                missing.Add($"no {ConflictRef} outside HEAD");
            if (!pre.PatchFileFree)
                missing.Add($"{_patchFile} already exists (use a fresh state folder or another name)");
            pre.Ok = missing.Count == 0;
            if (missing.Count > 0)
                throw new InvalidOperationException(string.Join("; ", missing));
            string headTree = await TreeAsync(git, head!);

            // 1. Copy 2 Commits as Patch (graph order: newest first), then the clipboard read back.
            _step = "copy";
            var series = new PatchExport.Commits([head!, parent!]);
            PatchStep copy = NewStep("copy", "CopyPatchAsync (Copy 2 Commits as Patch)");
            await TimedAsync(copy, window, session, git, "Copy as Patch", async () =>
            {
                await session.CopyPatchAsync(series);
                return true;
            });
            string? text = await ClipboardTextAsync();
            byte[] copied = text is null ? [] : Encoding.UTF8.GetBytes(text);
            copy.Bytes = copied.Length;
            copy.LfOnly = text is not null && !text.Contains('\r', StringComparison.Ordinal);
            copy.Mails = PatchFile.MailCount(copied);

            // 2. Save 2 Commits as Patch… to the probe's file (the picker's part skipped).
            _step = "save";
            PatchStep save = NewStep("save", "QaSavePatchAsync (Save 2 Commits as Patch… once its file is picked)");
            // A picked file's folder exists; the probe's own Probes folder is made only by Finish otherwise.
            Directory.CreateDirectory(Path.GetDirectoryName(_patchFile)!);
            await TimedAsync(save, window, session, git, "Save as Patch", async () =>
            {
                await session.QaSavePatchAsync(series, _patchFile);
                return true;
            });
            byte[] saved = File.Exists(_patchFile) ? await File.ReadAllBytesAsync(_patchFile) : [];
            save.Bytes = saved.Length;
            save.LfOnly = saved.Length > 0 && Array.IndexOf(saved, (byte)'\r') < 0;
            save.Mails = PatchFile.MailCount(saved);
            save.SameAsClipboard = saved.Length > 0 && saved.AsSpan().SequenceEqual(copied);

            // 3. The branch two commits back, by raw git; the tab follows through its watcher.
            _step = "reset";
            PatchStep reset = NewStep("reset", "git reset --keep HEAD~2 (raw)");
            reset.HeadBefore = head;
            // An unzipped fixture's index holds stale stat data, which reset --keep takes as local changes.
            await git.TextAsync("update-index", "-q", "--refresh");
            var clock = Stopwatch.StartNew();
            await git.TextAsync("reset", "-q", "--keep", start!);
            await WaitAsync(() => session.ShownRefs?.Head?.Commit == start, ShownLimit, "the tab did not show the reset");
            await QaRepoProbes.OpIdleAsync(session, "reset");
            reset.Ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            reset.HeadAfter = await git.RevAsync("HEAD");

            // 4. The Apply Patch dialog's read of the saved file.
            _step = "preview";
            PatchStep preview = NewStep("preview", "ReadPatchFileAsync (Apply Patch…'s preview)");
            clock.Restart();
            PatchPreviewLoad load = await session.ReadPatchFileAsync(_patchFile);
            preview.Ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            Record(preview, load);
            if (load is not { Data: { } data, Preview: { } read })
                throw new InvalidOperationException("the saved patch has no preview");

            // 5. Apply as Commits.
            _step = "apply";
            PatchStep apply = NewStep("apply", "ApplyPatchCommitsAsync (Apply as Commits)");
            apply.Returned = await TimedAsync(apply, window, session, git, RepoTabSession.ApplyCommitsTitle(read.MailCount),
                () => session.ApplyPatchCommitsAsync(data, read.MailCount));
            apply.Commits = int.TryParse((await git.TextAsync("rev-list", "--count", start! + "..HEAD")).Trim(),
                System.Globalization.CultureInfo.InvariantCulture, out int commits) ? commits : null;
            apply.TreeMatches = apply.HeadAfter is { } applied && await TreeAsync(git, applied) == headTree;
            await JournalAsync(apply, session);
            apply.UndoLabel = Shown((await AvailabilityAsync(session, redo: false)).ToolTip);

            // 6. Undo, 7. Redo.
            _step = "undo";
            PatchStep undo = NewStep("undo", "UndoAsync (the Undo button's call)");
            undo.Returned = await TimedAsync(undo, window, session, git, "Undo ", () => session.UndoAsync(null));
            await JournalAsync(undo, session);
            undo.RedoLabel = Shown((await AvailabilityAsync(session, redo: true)).ToolTip);

            _step = "redo";
            PatchStep redo = NewStep("redo", "RedoAsync (the Redo button's call)");
            redo.Returned = await TimedAsync(redo, window, session, git, "Redo ", () => session.RedoAsync(null));
            redo.TreeMatches = redo.HeadAfter is { } redone && await TreeAsync(git, redone) == headTree;
            await JournalAsync(redo, session);

            // 8. A conflicting one-patch mailbox from the clipboard: the am stops, the banner shows.
            _step = "conflict";
            PatchStep conflict = NewStep("conflict",
                "CopyPatchAsync of the conflict branch's tip, ReadClipboardPatchAsync, ApplyPatchCommitsAsync");
            await session.CopyPatchAsync(new PatchExport.Commits([conflictTip!]));
            await QaRepoProbes.OpIdleAsync(session, "the conflict's copy");
            clock.Restart();
            PatchPreviewLoad mail = await session.ReadClipboardPatchAsync();
            conflict.PreviewMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            Record(conflict, mail);
            if (mail is not { Data: { } mailData, Preview: { } mailPreview })
                throw new InvalidOperationException("the clipboard's mailbox has no preview");
            clock.Restart();
            conflict.Returned = await TimedAsync(conflict, window, session, git,
                RepoTabSession.ApplyCommitsTitle(mailPreview.MailCount),
                () => session.ApplyPatchCommitsAsync(mailData, mailPreview.MailCount));
            OperationBanner banner = layout.QaBanner;
            await WaitAsync(
                () => session.OperationState is { Operation: RepoState.Operation.Am } && banner.QaShown
                    && banner.QaTitle.StartsWith("Applying patch 1/", StringComparison.Ordinal),
                ShownLimit, "the am banner did not show its counters");
            conflict.BannerMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            conflict.BannerText = Shown(banner.QaTitle);
            conflict.BannerSkip = banner.QaSkipShown;
            conflict.Operation = session.OperationState?.Operation.ToString();
            conflict.ConflictedFiles = session.OperationState?.ConflictedPaths.Count;

            // 9. The banner's Abort (its confirmation answered).
            _step = "abort";
            PatchStep abort = NewStep("abort", "AbortOperationAsync(Am) (the banner's Abort, confirmed)");
            abort.Returned = await TimedAsync(abort, window, session, git,
                RepoTabSession.StepTitle(RepoTabSession.OperationStep.Abort, RepoState.Operation.Am),
                () => session.AbortOperationAsync(RepoState.Operation.Am));
            await WaitAsync(() => session.OperationState is { IsOperationInProgress: false } && !banner.QaShown,
                ShownLimit, "the banner did not go after the abort");
            abort.Operation = session.OperationState?.Operation.ToString();
            abort.BannerShown = banner.QaShown;
        }

        /// <summary>
        /// One timed step on <paramref name="session"/>'s tab: HEAD before, then <paramref name="act"/> with the footer
        /// watched from that turn (<see cref="QaSyncProbe.ClickWatch"/>), its task awaited (at most
        /// <see cref="StepLimit"/>), the tab idle again, then HEAD after. The task's value.
        /// </summary>
        private async Task<T> TimedAsync<T>(
            PatchStep step, MainWindow window, RepoTabSession session, QaSyncProbe.SyncGit git, string expectedTitle,
            Func<Task<T>> act)
        {
            var timing = new QaSyncProbe.SyncTiming { ExpectedTitle = Shown(expectedTitle) };
            step.Timing = timing;
            step.TabSelected = ReferenceEquals(window.SelectedSession, session);
            step.HeadBefore = await git.RevAsync("HEAD");
            await QaTabProbes.FramesAsync(2);
            var clock = Stopwatch.StartNew();
            _current = step;
            T value;
            using (var watch = new QaSyncProbe.ClickWatch(window, session, expectedTitle, timing))
            {
                watch.Start();
                Task<T> call = act();
                watch.AtClick();
                if (await Task.WhenAny(call, Task.Delay(StepLimit)) != call)
                    throw new TimeoutException($"{step.Id} did not end within {StepLimit.TotalMinutes} minutes");
                value = await call;
                step.Ended = true;
                await QaRepoProbes.OpIdleAsync(session, step.Id);
                await QaTabProbes.FramesAsync(2);
            }

            _current = null;
            step.Ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            step.HeadAfter = await git.RevAsync("HEAD");
            return value;
        }

        /// <summary>A patch read's shape: its byte count, LF only, its mail count, the verdict's kind, the file count,
        /// whether it failed (never its words: they may quote the patch).</summary>
        private static void Record(PatchStep step, PatchPreviewLoad load)
        {
            step.HasError = load.Error is not null;
            step.Bytes = load.Data?.Length;
            step.LfOnly = load.Data is { Length: > 0 } bytes && Array.IndexOf(bytes, (byte)'\r') < 0;
            step.Mails = load.Preview?.MailCount;
            step.IsMailbox = load.Preview?.IsMailbox;
            step.Files = load.Preview?.Files.Count;
            step.Verdict = load.Preview?.Result switch
            {
                PatchPreview.Verdict.Clean => "clean",
                PatchPreview.Verdict.ThreeWay => "threeWay",
                PatchPreview.Verdict.Fails => "fails",
                _ => null,
            };
        }

        /// <summary>The tab's journal after a step (read through its operations, off the UI thread): its counts and
        /// its last undo and redo entries' kinds and titles.</summary>
        private static async Task JournalAsync(PatchStep step, RepoTabSession session)
        {
            try
            {
                (QaRepoProbes.OpJournal? journal, string? error) =
                    await Task.Run(async () => QaRepoProbes.ReadJournal(await session.QaOperationsAsync()));
                step.JournalError = error;
                if (journal is null)
                    return;
                step.UndoEntries = journal.Undo.Count;
                step.RedoEntries = journal.Redo.Count;
                step.LastUndo = journal.Undo.LastOrDefault();
                step.LastRedo = journal.Redo.LastOrDefault();
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                step.JournalError = error.GetType().Name;
            }
        }

        /// <summary>Undo's (or Redo's) availability without a window, waited for (polled) up to
        /// <see cref="SettleLimit"/>: the tab reads its journal's titles after its write.</summary>
        private static async Task<HistoryAvailability> AvailabilityAsync(RepoTabSession session, bool redo)
        {
            var clock = Stopwatch.StartNew();
            while (!session.Availability(redo, null).IsEnabled && clock.Elapsed < SettleLimit)
                await Task.Delay(Poll);
            return session.Availability(redo, null);
        }

        private static async Task WaitAsync(Func<bool> done, TimeSpan limit, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed > limit)
                    throw new TimeoutException(what);
                await Task.Delay(Poll);
            }
        }

        /// <summary>The clipboard's text now (null: none). UI thread.</summary>
        private static async Task<string?> ClipboardTextAsync()
        {
            global::Windows.ApplicationModel.DataTransfer.DataPackageView content =
                global::Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            return content.Contains(global::Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)
                ? await content.GetTextAsync()
                : null;
        }

        private static Task<GitResult> RunAsync(QaSyncProbe.SyncGit git, string[] args, int[] allowed) =>
            git.Runner.RunAsync(args, git.Root, git.Env, timeout: GitLimit, allowedExitCodes: allowed);

        private static async Task<string> TreeAsync(QaSyncProbe.SyncGit git, string commit) =>
            (await git.TextAsync("rev-parse", "--verify", "-q", commit + "^{tree}")).Trim();

        private PatchStep NewStep(string id, string via)
        {
            var step = new PatchStep { Id = id, Via = via };
            lock (_resultGate)
                _result.Steps.Add(step);
            return step;
        }

        /// <summary>Records the session's toasts (kind and title only: a detail or git's message may quote the patch)
        /// and its operations' error kinds.</summary>
        private void Listen(RepoTabSession session)
        {
            session.WriteFailed += OnWriteFailed;
            session.OperationSucceeded += OnSucceeded;
            session.QaOperationFailed += OnOperationFailed;

            void OnWriteFailed(WriteProblem problem) => Toast(problem.Kind, problem.Title);

            void OnSucceeded(string title, string? detail) => Toast(ToastKind.Success, title);

            void OnOperationFailed(string operation, Exception error) =>
                _current?.Errors.Add(error switch
                {
                    GitError gitError => "GitError." + gitError.Kind,
                    GitOperationError operationError => "GitOperationError." + operationError.Kind,
                    UndoError undoError => "UndoError." + undoError.Kind,
                    _ => error.GetType().Name,
                });

            _listening.Add(() =>
            {
                session.WriteFailed -= OnWriteFailed;
                session.OperationSucceeded -= OnSucceeded;
                session.QaOperationFailed -= OnOperationFailed;
            });
        }

        private void Toast(ToastKind kind, string title)
        {
            if (_current is not { } step)
                return;
            step.Toasts.Add(new PatchToast { Kind = kind.ToString(), Title = Shown(title), Ms = step.Timing?.Since() });
        }

        private static string Shown(string text) => DisplayText.Sanitize(DisplayText.RedactUrlCredentials(text), 500);

        /// <summary>The checks, each step's misses in its <c>failed</c>; the names of the steps that missed any.</summary>
        private List<string> FailedChecks()
        {
            lock (_resultGate)
            {
                var failed = new List<string>();
                PatchPreconditions? pre = _result.Preconditions;
                if (pre is not { Ok: true })
                    failed.Add("preconditions");
                string[] ids = ["copy", "save", "reset", "preview", "apply", "undo", "redo", "conflict", "abort"];
                if (ids.Any(id => Find(id) is null))
                    failed.Add("steps");

                if (Find("copy") is { } copy)
                {
                    Check(copy, "success", OnlySuccess(copy, "Copied patch"));
                    Check(copy, "text", copy.Bytes > 0 && copy.LfOnly == true && copy.Mails == 2);
                    CheckClickFrame(copy);
                }

                if (Find("save") is { } save)
                {
                    Check(save, "success", OnlySuccess(save, "Saved patch"));
                    Check(save, "file", save.Bytes > 0 && save.LfOnly == true && save.Mails == 2);
                    Check(save, "sameAsClipboard", save.SameAsClipboard == true);
                    CheckClickFrame(save);
                }

                if (Find("reset") is { } reset)
                    Check(reset, "headBack", pre?.Base is { } start && reset.HeadAfter == start);

                if (Find("preview") is { } preview)
                {
                    Check(preview, "read", preview.HasError == false && preview.IsMailbox == true && preview.Mails == 2
                        && preview.Files > 0 && preview.LfOnly == true);
                    Check(preview, "clean", preview.Verdict == "clean");
                }

                PatchStep? apply = Find("apply");
                if (apply is not null)
                {
                    Check(apply, "returned", apply.Returned == true);
                    Check(apply, "success", OnlySuccess(apply, "Apply 2 patches"));
                    Check(apply, "twoCommits", apply.Commits == 2 && apply.HeadAfter != pre?.Base);
                    Check(apply, "treeMatches", apply.TreeMatches == true);
                    Check(apply, "journal", apply.LastUndo is { Kind: nameof(UndoJournal.Kind.Am), Title: "Apply 2 patches" });
                    Check(apply, "undoLabel", apply.UndoLabel == "Undo Apply 2 patches");
                    CheckClickFrame(apply);
                }

                if (Find("undo") is { } undo)
                {
                    Check(undo, "returned", undo.Returned == true);
                    Check(undo, "success", OnlySuccess(undo, "Undo Apply 2 patches"));
                    Check(undo, "headBack", pre?.Base is { } start && undo.HeadAfter == start);
                    Check(undo, "journal", undo.LastRedo is { Kind: nameof(UndoJournal.Kind.Am), Title: "Apply 2 patches" }
                        && apply?.UndoEntries is { } entries && undo.UndoEntries == entries - 1);
                    Check(undo, "redoLabel", undo.RedoLabel == "Redo Apply 2 patches");
                    CheckClickFrame(undo);
                }

                if (Find("redo") is { } redo)
                {
                    Check(redo, "returned", redo.Returned == true);
                    Check(redo, "success", OnlySuccess(redo, "Redo Apply 2 patches"));
                    Check(redo, "headAgain", apply?.HeadAfter is { } applied && redo.HeadAfter == applied);
                    Check(redo, "treeMatches", redo.TreeMatches == true);
                    Check(redo, "journal", redo.LastUndo is { Kind: nameof(UndoJournal.Kind.Am), Title: "Apply 2 patches" });
                    CheckClickFrame(redo);
                }

                if (Find("conflict") is { } conflict)
                {
                    Check(conflict, "read", conflict.HasError == false && conflict.IsMailbox == true && conflict.Mails == 1
                        && conflict.LfOnly == true);
                    Check(conflict, "stopped", conflict.Returned == false
                        && conflict.Toasts.Count == 1 && conflict.Toasts[0].Kind == nameof(ToastKind.Failure)
                        && conflict.Toasts[0].Title == "Apply patch stopped on conflicts");
                    Check(conflict, "am", conflict.Operation == nameof(RepoState.Operation.Am) && conflict.ConflictedFiles > 0);
                    Check(conflict, "banner", pre?.Branch is { } branch && conflict.BannerText is { } bannerText
                        && bannerText.StartsWith("Applying patch 1/1", StringComparison.Ordinal)
                        && bannerText.EndsWith($" onto {branch}", StringComparison.Ordinal)
                        && conflict.BannerSkip == true);
                    Check(conflict, "headKept", conflict.HeadAfter == conflict.HeadBefore);
                    CheckClickFrame(conflict);
                }

                if (Find("abort") is { } abort)
                {
                    Check(abort, "returned", abort.Returned == true);
                    Check(abort, "success", OnlySuccess(abort, "Abort Patch Apply"));
                    Check(abort, "headBack", Find("conflict")?.HeadBefore is { } before && abort.HeadAfter == before);
                    Check(abort, "noOperation", abort.Operation == nameof(RepoState.Operation.None) && abort.BannerShown == false);
                    CheckClickFrame(abort);
                }

                failed.AddRange(_result.Steps.Where(step => step.Failed.Count > 0).Select(step => step.Id));
                return failed;
            }

            PatchStep? Find(string id) => _result.Steps.FirstOrDefault(step => step.Id == id);
        }

        /// <summary>A success toast titled <paramref name="title"/>, and only success toasts (a submodule auto-update
        /// after a write may add its own).</summary>
        private static bool OnlySuccess(PatchStep step, string title) =>
            step.Toasts.Any(toast => toast.Kind == nameof(ToastKind.Success) && toast.Title == title)
            && step.Toasts.All(toast => toast.Kind == nameof(ToastKind.Success));

        private static void Check(PatchStep step, string check, bool ok)
        {
            if (!ok && !step.Failed.Contains(check))
                step.Failed.Add(check);
        }

        /// <summary>The UI rule: the step ran in its tab (selected), the running status shows in the click's own turn,
        /// and the first frame drawn after it shows it.</summary>
        private static void CheckClickFrame(PatchStep step)
        {
            QaSyncProbe.SyncTiming? timing = step.Timing;
            Check(step, "tabSelected", step.TabSelected == true);
            Check(step, "titleAtClick", timing?.TitleAtClick == true);
            Check(step, "runningChangedInClick", timing?.RunningChangedFrames == 0);
            Check(step, "titleFrame", timing?.TitleFrame == 1);
        }

        /// <summary>Writes patch.json (with <paramref name="error"/>, sanitized), then exits with
        /// <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(string? error, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            try
            {
                string? text = null;
                lock (_resultGate)
                {
                    _result.Error = error is null ? null : Shown(error);
                    _result.Ok = error is null;
                    _result.Exit = code;
                }

                // From the watchdog the UI thread may still change a step's lists (not all under the gate): a
                // serialization that met one changing is tried again, so patch.json is written on that path too.
                for (int attempt = 1; text is null; attempt++)
                {
                    try
                    {
                        lock (_resultGate)
                            text = JsonSerializer.Serialize(_result, QaFlags.JsonOptions);
                    }
                    catch (InvalidOperationException) when (attempt < 5)
                    {
                        Thread.Sleep(50);
                    }
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllText(_file, text);
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>patch.json: shas, kinds, Histq's titles, counts, flags and timings; never a patch's text.</summary>
        private sealed class PatchResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public int Exit { get; set; }
            public string Name { get; set; } = string.Empty;
            public string? FailedStep { get; set; }
            public PatchPreconditions? Preconditions { get; set; }
            public List<PatchStep> Steps { get; set; } = [];
        }

        private sealed class PatchPreconditions
        {
            public bool Ok { get; set; }
            public string? Head { get; set; }
            public string? Base { get; set; }
            public string? Conflict { get; set; }
            public string? Branch { get; set; }
            public bool NoMerges { get; set; }
            public bool Staged { get; set; }
            public int Conflicted { get; set; }
            public bool OperationInProgress { get; set; }
            public bool ConflictOutsideHead { get; set; }
            public bool PatchFileFree { get; set; }
        }

        private sealed class PatchStep
        {
            public string Id { get; set; } = string.Empty;
            public string Via { get; set; } = string.Empty;
            public bool? TabSelected { get; set; }
            public bool Ended { get; set; }
            public bool? Returned { get; set; }
            public double? Ms { get; set; }
            public string? HeadBefore { get; set; }
            public string? HeadAfter { get; set; }

            /// <summary>A patch's UTF-8 byte count (the clipboard's text, the saved file, a read's data).</summary>
            public int? Bytes { get; set; }
            public bool? LfOnly { get; set; }
            public int? Mails { get; set; }
            public bool? SameAsClipboard { get; set; }
            public bool? HasError { get; set; }
            public bool? IsMailbox { get; set; }
            public int? Files { get; set; }
            public string? Verdict { get; set; }
            public double? PreviewMs { get; set; }
            public int? Commits { get; set; }
            public bool? TreeMatches { get; set; }
            public int? UndoEntries { get; set; }
            public int? RedoEntries { get; set; }
            public QaRepoProbes.OpJournalEntry? LastUndo { get; set; }
            public QaRepoProbes.OpJournalEntry? LastRedo { get; set; }
            public string? JournalError { get; set; }
            public string? UndoLabel { get; set; }
            public string? RedoLabel { get; set; }
            public string? Operation { get; set; }
            public int? ConflictedFiles { get; set; }
            public string? BannerText { get; set; }
            public bool? BannerSkip { get; set; }
            public bool? BannerShown { get; set; }
            public double? BannerMs { get; set; }
            public List<PatchToast> Toasts { get; set; } = [];
            public List<string> Errors { get; set; } = [];
            public QaSyncProbe.SyncTiming? Timing { get; set; }
            public List<string> Failed { get; set; } = [];
        }

        private sealed class PatchToast
        {
            public string Kind { get; set; } = string.Empty;
            public string Title { get; set; } = string.Empty;
            public double? Ms { get; set; }
        }
    }

    /// <summary>
    /// <c>-HistqSignInRun github|gitlab</c> (QA builds only; with <c>-HistqGitHubStub YES</c>, for gitlab also
    /// <c>-HistqHostingStubKind gitlab</c>, and <c>-HistqStateDir</c>, alone): Settings › Integrations › Add Account ›
    /// GitHub (github.com) or GitLab (gitlab.com) on the stub, through the pane's and the dialog's own code paths, then
    /// Disconnect, written to <c>&lt;stateDir&gt;\Probes\signin.json</c>; the process then quits as File › Exit saves and
    /// exits (0 when every check passes, 1 otherwise or when a step threw, 2 for a bad kind or a refusal, 3 when not done
    /// in 3 minutes). <c>qa-data.sh check-signin</c> on the file is the verdict.
    /// <para>
    /// It refuses (<c>refused</c> true, its reason, zero requests, exit 2) before anything else unless a hosting stub
    /// flag is on (<see cref="GitHubStub.IsEnabled"/>) with the stub's kind (<see cref="GitHubStub.Kind"/>,
    /// <c>-HistqHostingStubKind</c>) the run's, so it never starts a real device flow (the stub refuses every other
    /// host), and unless <c>-HistqStateDir</c> (or <c>HISTQ_DATA_ROOT</c>) is given: it writes profiles.json.
    /// </para>
    /// Steps (each in <c>steps</c> with its ms since the run began, after the launch's windows settled):
    /// <list type="number">
    /// <item><c>window</c>: the front window's content has its XamlRoot (a fresh state folder opens on the Welcome tab
    /// alone).</item>
    /// <item><c>seed</c>: a profile with a fresh random id (never <see cref="QaFlags.PersistentProfileId"/>) is added
    /// through the profile library; its own Credential Manager targets (<c>Histq/&lt;kind&gt;.&lt;probe id&gt;.*</c>) and
    /// the persistent profile's github.com target are read first (the latter only to compare it afterwards, in
    /// memory).</item>
    /// <item><c>settings</c>: Settings opens at Integrations (<see cref="Shell.WindowManager.OpenSettings"/>) on the probe's
    /// profile, its window's XamlRoot ready and the pane built showing that profile.</item>
    /// <item><c>dialogOpened</c>: Add Account › GitHub as its menu item picks it; the dialog opened.</item>
    /// <item><c>codeShown</c>: Sign In (its button's automation invoke): the stub's device code shows
    /// (<c>userCodeShown</c>, a boolean; never the code or a token).</item>
    /// <item><c>open</c>: "Open github.com/login/device" (GitLab: "Open gitlab.com/oauth/device"; its button's invoke):
    /// BrowserLaunch records the URL (<c>openRecorded</c>) and launches nothing.</item>
    /// <item><c>signedIn</c>: the dialog closed on its own and the profile has the account of the kind's host
    /// (<c>accountLogin</c>); the token reads through HostingTokens (<c>tokenReadable</c>, <c>tokenLength</c>,
    /// <c>tokenIsStubToken</c>) and its target is listed (<c>ownTargetListed</c>).</item>
    /// <item><c>paneChecked</c>: the pane's token row says Stored once its GET /user check answered (GitLab's
    /// <c>GET /api/v4/user</c>; <c>paneTokenStored</c>).</item>
    /// <item><c>disconnected</c>: Disconnect through the pane's code path after its confirmation (the confirmation dialog
    /// itself is not shown); the account left the profile.</item>
    /// </list>
    /// Then: <c>ownTargetsAfter</c> (the probe id's targets listed: 0), <c>ownTokenAfter</c> and <c>ownOAuthAfter</c>
    /// (its target on the kind's host and <c>#oauth</c> record read: false), <c>persistentPresentBefore</c>,
    /// <c>persistentPresentAfter</c> and <c>persistentUnchanged</c> (its secret and <c>#oauth</c> presence the same,
    /// compared in memory), the request counts (<c>requests</c>: answered by the stub, its 404s, refused, bypassed,
    /// non-stub, foreign tokens, the routes answered; <c>avatarRequests</c> and <c>webViewRequests</c> 0: no such path
    /// runs in this flow yet), BrowserLaunch's records and launches, and <c>cleanupDeleted</c> (a final
    /// DeleteProfile of the probe id on every exit path, 0 when Disconnect left nothing). Never a token, a device code or
    /// a secret: lengths, booleans, counts, routes and timings only.
    /// </summary>
    internal sealed class QaSignInRun
    {
        private const string Flag = "-HistqSignInRun";

        /// <summary>The persistent profile's host (its github.com target is compared before and after).</summary>
        private const string PersistentHost = "github.com";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);
        private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(2);

        private readonly string? _kind;
        private readonly string? _flagError;
        private readonly SignInResult _result = new();
        private readonly object _resultGate = new();
        private readonly Stopwatch _clock = new();
        private string _file = string.Empty;
        private string _step = "load";
        private bool _stateDirMode;
        private int _finished;
        private int _cleaned;

        /// <summary>The probe's own profile id once seeded, and the store its targets live in (any thread).</summary>
        private volatile ICredentialStore? _credentials;
        private Guid? _probeId;

        private QaSignInRun(string? kind, string? flagError)
        {
            _kind = kind;
            _flagError = flagError;
        }

        /// <summary>The run's host kind: GitLab for <c>gitlab</c>, else GitHub.</summary>
        private HostingKind Kind => _kind == "gitlab" ? HostingKind.GitLab : HostingKind.GitHub;

        /// <summary>The account's host: gitlab.com or github.com.</summary>
        private string AccountHost => Kind == HostingKind.GitLab ? GitLabStub.Repository.Host : "github.com";

        /// <summary>The verification page the stub sends (Open records it).</summary>
        private string VerificationUri => Kind == HostingKind.GitLab ? GitLabStub.VerificationUri : GitHubStub.VerificationUri;

        /// <summary>The token check's route in the stub's ledger (the dialog's and the pane's GET of the token's
        /// user).</summary>
        private string UserRoute => Kind == HostingKind.GitLab ? "GET gitlab.com/api/v4/user" : "GET api.github.com/user";

        /// <summary>The run of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaSignInRun? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            string? kind = new LaunchFlags(arguments).String(Flag);
            return kind is "github" or "gitlab"
                ? new QaSignInRun(kind, null)
                : new QaSignInRun(null, $"the kind must be github or gitlab (the hosts with a stub yet), not '{DisplayText.Sanitize(kind, 64)}'");
        }

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "signin.json");
            _stateDirMode = paths.IsStateDirMode;
            _result.Kind = _kind ?? string.Empty;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1);
            _ = RunAsync(windows, ready);
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            if (_flagError is not null)
            {
                await Task.Run(() => Finish(_flagError, 2));
                return;
            }

            // Before anything else, so a refused run makes no request and starts no device flow.
            string? refusal = !GitHubStub.IsEnabled
                ? $"refused: a hosting stub flag ({GitHubStub.Flag} YES) is required; without it the sign-in would reach the real host"
                : GitHubStub.Kind != Kind
                    ? $"refused: {Flag} {_kind} needs the hosting stub of its host (-HistqHostingStubKind {(Kind == HostingKind.GitLab ? "gitlab" : "none or github")}); the stub serves another host"
                : !_stateDirMode
                    ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the run writes profiles.json, which must not be the real state folder's"
                    : null;
            if (refusal is not null)
            {
                lock (_resultGate)
                    _result.Refused = true;
                await Task.Run(() => Finish(refusal, 2));
                return;
            }

            string? failure = null;
            try
            {
                // Resumes on the UI thread (its SynchronizationContext), as every await below.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                _clock.Start();
                await ProbeAsync(windows);
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {error.Message}";
                lock (_resultGate)
                    _result.FailedStep = _step;
            }

            await Task.Run(Cleanup);
            RecordCounts();
            if (failure is null && FailedChecks() is { Count: > 0 } failed)
                failure = "checks failed: " + string.Join(", ", failed);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1));
        }

        private async Task ProbeAsync(WindowManager windows)
        {
            if (windows.Windows.Count == 0)
                throw new InvalidOperationException("no window is open");
            MainWindow window = windows.Windows[0];

            _step = "window";
            await WaitAsync(() => window.Content?.XamlRoot is not null, SettleLimit, "the window's content has no XamlRoot");
            Step("window");

            _step = "seed";
            Settings.ProfileLibrary library = windows.ProfileLibrary;
            if (await library.LoadedAsync() is null)
                throw new InvalidOperationException("the profiles were not read");
            ICredentialStore credentials = library.Credentials;
            Guid id;
            do
            {
                id = Guid.NewGuid();
            }
            while (id == QaFlags.PersistentProfileId);
            (bool Present, byte[]? Digest, bool OAuth) before = await Task.Run(() => Persistent(credentials));
            int ownBefore = await Task.Run(() => OwnTargets(credentials, id));
            // The id first: Cleanup (any thread) reads the volatile store, then the id.
            _probeId = id;
            _credentials = credentials;
            lock (_resultGate)
            {
                _result.ProbeIdIsPersistent = id == QaFlags.PersistentProfileId;
                _result.PersistentPresentBefore = before.Present;
                _result.OwnTargetsBefore = ownBefore;
            }

            var profile = new Profile(
                "Sign-in probe", Settings.ProfileColors.Hexes[0], new ProfileIdentity("Histq QA", "qa@histq.invalid"), id: id);
            _ = library.UpdateAsync(latest => latest.Upsert(profile));
            if (library.Store?.ProfileById(id) is null)
                throw new InvalidOperationException("the probe's profile was not added");
            Step("seed");

            _step = "settings";
            Settings.IntegrationsPane? pane = null;
            Action<Settings.IntegrationsPane> created = made => pane = made;
            Settings.IntegrationsPane.QaCreated += created;
            Settings.SettingsWindow settings;
            try
            {
                windows.OpenSettings("integrations");
                settings = windows.QaSettings ?? throw new InvalidOperationException("the Settings window did not open");
                settings.ProfileId = id;
                await WaitAsync(
                    () => settings.Content?.XamlRoot is not null && pane?.QaShownId == id, StepLimit,
                    "the Integrations pane did not show the probe's profile");
            }
            finally
            {
                Settings.IntegrationsPane.QaCreated -= created;
            }

            Settings.IntegrationsPane integrations = pane ?? throw new InvalidOperationException("the pane was not built");
            Step("settings");

            _step = "add";
            Settings.HostingAddKind kind = Settings.HostingAddKind.All.First(
                each => each.Kind == Kind && each.Host == AccountHost && !each.TypedClientId);
            if (!kind.CanSignIn)
                throw new InvalidOperationException($"this build has no {kind.Title} client id: its sign-in is not offered");
            XamlRoot root = settings.Content!.XamlRoot!;
            await WaitAsync(() => !Shell.Dialogs.DialogGate.IsShowing(root), SettleLimit, "another dialog is up in Settings");
            Settings.SignInDialog? dialog = null;
            bool opened = false;
            Action<Settings.SignInDialog> made = shown =>
            {
                dialog = shown;
                shown.Opened += (_, _) => opened = true;
            };
            Settings.SignInDialog.QaOpened += made;
            try
            {
                // The Add Account menu item's own handler (its _shownId is the probe's profile, checked here).
                if (integrations.QaShownId != id)
                    throw new InvalidOperationException("the pane shows another profile");
                integrations.QaAdd(kind);
                await WaitAsync(() => opened, StepLimit, "the Add Account dialog did not open");
            }
            finally
            {
                Settings.SignInDialog.QaOpened -= made;
            }

            Settings.SignInDialog signIn = dialog ?? throw new InvalidOperationException("the dialog was not made");
            Step("dialogOpened");

            _step = "signIn";
            if (!signIn.QaSignInEnabled)
                throw new InvalidOperationException("Sign In is not enabled");
            signIn.QaSignIn();
            await WaitAsync(() => signIn.QaUserCodeShown || signIn.QaClosed || signIn.QaErrorText is not null, StepLimit,
                "no device code showed");
            if (signIn.QaErrorText is { } signInError)
                throw new InvalidOperationException($"the dialog failed: {signInError}");
            lock (_resultGate)
                _result.UserCodeShown = signIn.QaUserCodeShown;
            Step("codeShown");

            _step = "open";
            int recordedBefore = Support.BrowserLaunch.Recorded.Count;
            bool recorded = false;
            if (signIn.QaUserCodeShown)
            {
                signIn.QaOpen();
                try
                {
                    // The Click may be raised on a later turn: a bounded wait for its record.
                    await WaitAsync(
                        () => Support.BrowserLaunch.Recorded.Skip(recordedBefore)
                            .Contains(VerificationUri, StringComparer.Ordinal),
                        OpenLimit, "the verification page was not recorded");
                    recorded = true;
                }
                catch (TimeoutException)
                {
                }
            }

            lock (_resultGate)
                _result.OpenRecorded = recorded;

            Step("open");

            _step = "signedIn";
            await WaitAsync(
                () => signIn.QaClosed || signIn.QaErrorText is not null, StepLimit, "the dialog did not finish the sign-in");
            if (signIn.QaErrorText is { } finishError)
                throw new InvalidOperationException($"the dialog failed: {finishError}");
            await WaitAsync(
                () => library.Store?.ProfileById(id)?.AccountForHost(AccountHost) is not null, StepLimit,
                $"the profile has no {AccountHost} account");
            HostingAccount account = library.Store!.ProfileById(id)!.AccountForHost(AccountHost)!;
            (bool Readable, int? Length, bool IsStub) token = await Task.Run(async () =>
            {
                string? read = await Support.HostingTokens.AccessTokenAsync(account, id, credentials).ConfigureAwait(false);
                return (read is not null, read?.Length, string.Equals(read, GitHubStub.Token, StringComparison.Ordinal));
            });
            int ownListed = await Task.Run(() => OwnTargets(credentials, id));
            lock (_resultGate)
            {
                _result.SignedIn = true;
                _result.AccountLogin = DisplayText.Sanitize(account.Login, 64);
                _result.TokenReadable = token.Readable;
                _result.TokenLength = token.Length;
                _result.TokenIsStubToken = token.IsStub;
                _result.OwnTargetListed = ownListed > 0;
            }

            Step("signedIn");

            _step = "paneChecked";
            // The dialog's own GET /user, then the pane's check of the saved token.
            try
            {
                await WaitAsync(
                    () => integrations.QaTokenState(AccountHost) == Settings.TokenState.Stored
                        && GitHubStub.Ledger.Count(UserRoute) >= 2,
                    StepLimit, "the pane did not check the token");
                lock (_resultGate)
                    _result.PaneTokenStored = true;
            }
            catch (TimeoutException)
            {
                lock (_resultGate)
                    _result.PaneTokenStored = false;
            }

            Step("paneChecked");

            _step = "disconnect";
            await integrations.QaDisconnectAsync(id, account);
            await WaitAsync(
                () => library.Store?.ProfileById(id)?.AccountForHost(AccountHost) is null, StepLimit,
                "the account is still in the profile");
            lock (_resultGate)
                _result.DisconnectError = integrations.QaErrorShown;
            Step("disconnected");

            _step = "after";
            (int Own, bool Token, bool OAuth, (bool Present, byte[]? Digest, bool OAuth) Persistent) after = await Task.Run(() =>
            {
                var target = new CredentialTarget(Support.HostingTokens.RawKind(Kind), id, AccountHost);
                return (OwnTargets(credentials, id), credentials.Read(target) is not null, credentials.ReadOAuth(target) is not null,
                    Persistent(credentials));
            });
            lock (_resultGate)
            {
                _result.OwnTargetsAfter = after.Own;
                _result.OwnTokenAfter = after.Token;
                _result.OwnOAuthAfter = after.OAuth;
                _result.PersistentPresentAfter = after.Persistent.Present;
                _result.PersistentUnchanged = before.Present == after.Persistent.Present && before.OAuth == after.Persistent.OAuth
                    && (before.Digest is null ? after.Persistent.Digest is null
                        : after.Persistent.Digest is not null && CryptographicOperations.FixedTimeEquals(before.Digest, after.Persistent.Digest));
            }
        }

        /// <summary>The persistent profile's github.com target: whether it is there, its secret's SHA-256 (kept in
        /// memory only, never written) and whether it has an <c>#oauth</c> record. Worker thread.</summary>
        private static (bool Present, byte[]? Digest, bool OAuth) Persistent(ICredentialStore credentials)
        {
            var target = new CredentialTarget(
                Support.HostingTokens.RawKind(HostingKind.GitHub), QaFlags.PersistentProfileId, PersistentHost);
            string? secret = credentials.Read(target);
            return (secret is not null, secret is null ? null : SHA256.HashData(Encoding.UTF8.GetBytes(secret)),
                credentials.ReadOAuth(target) is not null);
        }

        /// <summary>How many targets (any kind and host) the profile <paramref name="id"/> has. Worker thread.</summary>
        private static int OwnTargets(ICredentialStore credentials, Guid id) =>
            credentials.List().Count(target => target.ProfileId == id);

        /// <summary>Deletes every record of the probe's profile (once, any thread, every exit path): Credential Manager
        /// is per Windows user, so nothing of a stub run may stay. The count is recorded (0 when Disconnect left
        /// nothing).</summary>
        private void Cleanup()
        {
            if (_credentials is not { } credentials || _probeId is not { } id || Interlocked.Exchange(ref _cleaned, 1) == 1)
                return;
            try
            {
                int deleted = credentials.DeleteProfile(id);
                lock (_resultGate)
                    _result.CleanupDeleted = deleted;
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                lock (_resultGate)
                    _result.CleanupWin32Error = error.NativeErrorCode;
            }
        }

        /// <summary>Waits until <paramref name="done"/> (read on the UI thread), polling; throws
        /// <see cref="TimeoutException"/> with <paramref name="what"/> after <paramref name="limit"/>.</summary>
        private static async Task WaitAsync(Func<bool> done, TimeSpan limit, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed >= limit)
                    throw new TimeoutException($"{what} within {limit.TotalSeconds} s");
                await Task.Delay(Poll);
            }
        }

        private void Step(string id)
        {
            lock (_resultGate)
                _result.Steps.Add(new SignInStep { Id = id, Ms = Math.Round(_clock.Elapsed.TotalMilliseconds, 1) });
        }

        private List<string> FailedChecks()
        {
            lock (_resultGate)
            {
                var failed = new List<string>();
                void Need(bool ok, string name)
                {
                    if (!ok)
                        failed.Add(name);
                }

                Need(_result.ProbeIdIsPersistent == false, "probeIdIsPersistent");
                Need(_result.OwnTargetsBefore == 0, "ownTargetsBefore");
                Need(_result.UserCodeShown == true, "userCodeShown");
                Need(_result.OpenRecorded == true, "openRecorded");
                Need(_result.SignedIn == true, "signedIn");
                Need(_result.TokenReadable == true, "tokenReadable");
                Need(_result.TokenIsStubToken == true, "tokenIsStubToken");
                Need(_result.OwnTargetListed == true, "ownTargetListed");
                Need(_result.PaneTokenStored == true, "paneTokenStored");
                Need(_result.DisconnectError == false, "disconnectError");
                Need(_result.OwnTargetsAfter == 0, "ownTargetsAfter");
                Need(_result.OwnTokenAfter == false, "ownTokenAfter");
                Need(_result.OwnOAuthAfter == false, "ownOAuthAfter");
                Need(_result.PersistentPresentBefore != true || _result.PersistentPresentAfter == true, "persistentPresentAfter");
                Need(_result.PersistentUnchanged == true, "persistentUnchanged");
                Need(_result.CleanupDeleted == 0, "cleanupDeleted");
                Need(_result.CleanupWin32Error is null, "cleanupWin32Error");
                Need(_result.Requests.Answered > 0, "requestsAnswered");
                Need(_result.Requests.NonStub == 0, "nonStubRequests");
                Need(_result.Requests.ForeignToken == 0, "foreignTokenRequests");
                Need(_result.AvatarRequests == 0 && _result.WebViewRequests == 0, "avatarOrWebViewRequests");
                Need(_result.BrowserLaunched == 0, "browserLaunched");
                return failed;
            }
        }

        /// <summary>The request counts and the browser's records as they are now.</summary>
        private void RecordCounts()
        {
            lock (_resultGate)
            {
                _result.Requests = new SignInRequests
                {
                    Answered = GitHubStub.Ledger.Answered,
                    NotFound = GitHubStub.Ledger.NotFound,
                    Refused = GitHubStub.Ledger.Refused,
                    Bypassed = GitHubStub.Ledger.Bypassed,
                    NonStub = GitHubStub.Ledger.NonStub,
                    Observed = GitHubStub.Ledger.Observed,
                    ForeignToken = GitHubStub.Ledger.ForeignToken,
                    Routes = new SortedDictionary<string, int>(
                        GitHubStub.Ledger.AnsweredRoutes.ToDictionary(), StringComparer.Ordinal),
                };
                _result.AvatarRequests = 0;
                _result.WebViewRequests = 0;
                _result.BrowserRecorded = [.. Support.BrowserLaunch.Recorded.Select(url => DisplayText.Sanitize(url, 200))];
                _result.BrowserLaunched = Support.BrowserLaunch.Launched;
            }
        }

        /// <summary>Writes signin.json (the counts as they are, the probe's targets deleted first), then exits with
        /// <paramref name="code"/>; once. Any thread.</summary>
        private void Finish(string? error, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            Cleanup();
            try
            {
                RecordCounts();
                lock (_resultGate)
                {
                    // Never a token: the error is redacted, and the stub's fake token is cut out too.
                    _result.Error = error is null
                        ? null
                        : DisplayText.Sanitize(DisplayText.RedactSecrets(error), 500)
                            .Replace(GitHubStub.Token, "<token>", StringComparison.Ordinal);
                    _result.Ok = error is null;
                    _result.Exit = code;
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    File.WriteAllText(_file, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                }
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>signin.json: booleans, lengths, counts, routes and timings; never a token, a code or a secret.</summary>
        private sealed class SignInResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public int Exit { get; set; }
            public string Kind { get; set; } = string.Empty;
            public bool Refused { get; set; }
            public string? FailedStep { get; set; }
            public bool? ProbeIdIsPersistent { get; set; }
            public int? OwnTargetsBefore { get; set; }
            public bool? PersistentPresentBefore { get; set; }
            public bool? UserCodeShown { get; set; }
            public bool? OpenRecorded { get; set; }
            public bool? SignedIn { get; set; }
            public string? AccountLogin { get; set; }
            public bool? TokenReadable { get; set; }
            public int? TokenLength { get; set; }
            public bool? TokenIsStubToken { get; set; }
            public bool? OwnTargetListed { get; set; }
            public bool? PaneTokenStored { get; set; }
            public bool? DisconnectError { get; set; }
            public int? OwnTargetsAfter { get; set; }
            public bool? OwnTokenAfter { get; set; }
            public bool? OwnOAuthAfter { get; set; }
            public bool? PersistentPresentAfter { get; set; }
            public bool? PersistentUnchanged { get; set; }
            public int? CleanupDeleted { get; set; }
            public int? CleanupWin32Error { get; set; }
            public SignInRequests Requests { get; set; } = new();
            public int AvatarRequests { get; set; }
            public int WebViewRequests { get; set; }
            public List<string> BrowserRecorded { get; set; } = [];
            public int BrowserLaunched { get; set; }
            public List<SignInStep> Steps { get; set; } = [];
        }

        private sealed class SignInRequests
        {
            public int Answered { get; set; }
            public int NotFound { get; set; }
            public int Refused { get; set; }
            public int Bypassed { get; set; }
            public int NonStub { get; set; }
            public int Observed { get; set; }
            public int ForeignToken { get; set; }
            public SortedDictionary<string, int> Routes { get; set; } = new(StringComparer.Ordinal);
        }

        private sealed class SignInStep
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
        }
    }

    /// <summary>
    /// <c>-HistqPrRun stub|real:2</c> (QA builds only; with <c>-HistqStateDir</c>, a repo tab shown, alone): a pull
    /// request opened by its PRs tab row's click path (<see cref="SidebarView.ClickHosted"/>), its Conversation's
    /// placeholder and content timing, its open's requests, then actions through the page model's own
    /// <see cref="PullRequestPage.Perform(PullRequestAction, int, IPrPageHost, Action?)"/>, written to
    /// <c>&lt;stateDir&gt;\Probes\pr.json</c>; the process then quits as File › Exit saves and exits (0 when every check
    /// passes, 1 otherwise or when a step threw, 2 for a refusal, 3 when not done in 5 minutes). <c>qa-data.sh
    /// check-pr</c> on the file is the verdict. Ported from scripts/perf-ux.sh's pr-open, pr-reply, pr-resolve and
    /// pr-react scenarios at 76522de (stub delay 300); the Mac's launch-time actions exist only while
    /// <c>GitHubStub.isEnabled</c> (PRDetailView.swift 811-818, 852-853), and so does every stub mode here.
    /// <para>
    /// <c>stub</c>: refused (<c>refused</c> true, its reason, no request made, exit 2) unless a hosting stub flag is on
    /// (<see cref="GitHubStub.IsEnabled"/>; the later hosts' stub flags join it) and <c>-HistqStateDir</c> is given.
    /// It opens the stub's #1, replies "QA reply" to its first review thread, resolves its first unresolved one and
    /// toggles the first reaction of its first general comment with one (the Mac's <c>reply</c>, <c>resolve</c> and
    /// <c>react</c>). The stub keeps neither the reply nor the resolve (Mac parity): a step passes on its write going
    /// through (no action error) and its counts.
    /// Then the page steps of task 9.5 (stub mode only; <c>pageSteps</c>, each write in <c>requests.actions</c> with its
    /// route, status, re-reads and ms): the Commits, Checks, Files changed and Conversation tabs each selected through
    /// the tab button's click path (<c>tabs</c>: whether the tab's content or its part's loading card shows when the
    /// click's call returns, frame 1, and its ms); an inline comment (Files changed: the "+" press on the first file's
    /// first line opens the box, then the comment posted as the box's Comment posts it, PostInline's NewInline; whether
    /// its optimistic thread was in the page model at once and its card placed under the line before the host
    /// answered); a Comment review as the Conversation's composer in Review mode sends it; the sidebar edits through
    /// Perform (AddAssignees, RequestReviewers, AddLabels: GitHub's page has no edit UI for them, PrSideColumn); close
    /// and reopen (Perform SetOpen); and last the merge: the method picked (squash) and Merge's click with its
    /// confirmation answered by the merge box's QA hook (only while the GitHub stub flag is on), its merged box seen,
    /// refused (recorded, nothing merged) when the repo's <c>origin</c> is not a local path, since the merge's prune runs
    /// <c>git ls-remote</c> against it (<c>qa-data.sh pr-stub-repo</c> makes a repo with a local bare origin). A step
    /// that cannot run records why (<c>pageSteps.notRun</c>) and the run goes on. The stub keeps neither the merge nor
    /// the close (Mac parity): #1 reads open again after each reload. Never a comment's or review's text in pr.json.
    /// Before the merge, the phase-10 steps of task 10.6 (stub mode only, under the same stub-flag guard; <c>phase10</c>,
    /// a failed step in <c>pageSteps.notRun</c>): <c>issue</c> (issue #2's PRs tab row clicked: the issue view's
    /// placeholder at frame 1, its content ms and the open's requests, then a comment, <c>requests.actions.issueComment</c>);
    /// <c>createPr</c> (<c>origin/feature</c>'s menu lists "Create Pull Request from origin/feature…" enabled, its click's call
    /// opens the form, whose description the pr-stub-repo template's marker line filled, Create pressed as its button
    /// does, <c>requests.actions.createPr</c>, and the stub's #3 open in panel 2); <c>chip</c> (panel 2 back to the
    /// graph, another row selected, a press on #1's drawn chip through the canvas's press path: #1 opens in the press's
    /// call, the selection unchanged); <c>refresh</c> (Fetch All in its own flow: the refresh it starts reads the open
    /// pull requests). Only booleans, counts, routes and timings: never the description's text.
    /// </para>
    /// <para>
    /// <c>stub</c> under <c>-HistqHostingStubKind gitlab</c> (GitLabStub on gitlab.com; pr.json <c>host</c> "gitlab";
    /// refused, like every stub mode, without the stub flag): the same open of !1 (placeholder at frame 1, first content
    /// ms, the open's requests) and the same reply ("QA reply" on diff thread A), resolve (A) and react (toggling the
    /// first reaction of its first general comment, a GraphQL award) with their re-reads, then GitLab's page steps
    /// instead of GitHub's (task 12.3; <c>pageSteps</c> and <c>gitLab</c>, each write in <c>requests.actions</c>): the
    /// tabs as above; <c>approve</c> (as the approval box's Approve sends it, a Review with Approve and no text) and
    /// <c>unapprove</c> (as Revoke approval sends it; the stub keeps neither, so Revoke never shows); <c>award</c> (the
    /// award bar's first emoji toggled, as its button sends it; kept by the stub, checked after the re-read);
    /// <c>startThread</c> (the comment box's Start thread with "QA thread"; kept, checked after the re-read);
    /// <c>activitySort</c> (the shown Activity controls' sort button pressed through its click path: the new order in
    /// the click's call and in the page, then pressed again to put it back; no request); and last the merge with the
    /// Squash commits option ticked by the merge box's QA hook (GitLab stub only) and its merged box seen. GitHub's
    /// inline, review, sidebar, close/reopen and phase-10 steps do not run. It fails at the reply under
    /// <c>-HistqStubPageSeed YES</c>: the seed's suggestion thread is then the first one and takes no reply on the stub
    /// (the Mac's 404).
    /// </para>
    /// <para>
    /// <c>stub</c> under <c>-HistqHostingStubKind bitbucket</c> or <c>bbdc</c> (BitbucketStub on api.bitbucket.org,
    /// BitbucketDCStub on bitbucket.example.com; pr.json <c>host</c> "bitbucket" or "bbdc"; refused, like every stub
    /// mode, without the stub flag; task 14.3): the same open of #1 (placeholder at frame 1, first content ms, the open's
    /// requests), reply ("QA reply" on inline thread A) and resolve (A) with their re-reads, no react (Bitbucket has no
    /// reactions), then Bitbucket's page steps instead of GitHub's (<c>pageSteps</c> and <c>bitbucket</c>, each write in
    /// <c>requests.actions</c>): the tabs Files, Commits and Overview; <c>approve</c> and <c>requestChanges</c> as the
    /// header's buttons send them (whether Approve was offered recorded; the stub keeps neither); the Tasks card's
    /// <c>taskCreate</c>, <c>taskResolve</c> and <c>taskDelete</c> (each checked after its re-read: the stub keeps them);
    /// <c>decline</c> and, on Data Center, <c>reopen</c> (the stub keeps neither); and last the merge with squash picked
    /// and Close source branch ticked through the checkbox's QA hook, its merged box seen, and what the stub received
    /// (Cloud's close_source_branch, Data Center's branch delete). It fails under <c>-HistqStubPageSeed YES</c> (the
    /// seed's open task, and Data Center's veto, block the merge).
    /// </para>
    /// <para>
    /// <c>real:2</c>: the only QA path that writes to a real host. Refused (as above) when any hosting stub flag is on
    /// (the modes stay apart), when the value is not exactly <c>real:2</c>, without <c>-HistqStateDir</c>, when the
    /// tab's <c>origin</c> fetch URL is not exactly (ordinal) <c>https://github.com/Coprimal/histq-deep-demo</c> or the
    /// same with <c>.git</c>, or when the tab's connected repository is not github.com Coprimal/histq-deep-demo through
    /// <c>origin</c>. It opens PR #2 and fails without a write when the viewer has a pending review there, the thread
    /// states did not load, no review thread is unresolved or the first unresolved one cannot be resolved by the
    /// viewer. Else it replies <see cref="ReplyBody"/> on that thread, resolves it, then deletes its own reply (the one
    /// comment of the thread that was not there before, by the viewer, with that body) and unresolves the thread. Once
    /// the reply may exist, the clean-up runs on every exit path (a failed step, the watchdog, an unhandled exception;
    /// bounded), each outcome checked on the page's state after it and recorded (<c>cleanup.replyDeleted</c>,
    /// <c>cleanup.threadUnresolved</c>: ok, failed, notFound, ambiguous, pending or notNeeded). The thread's node id and
    /// the reply id are written to pr.json as soon as they are known, so a crash still leaves them for a manual
    /// clean-up. Never a create, merge, close or label, never another pull request or repository. BrowserLaunch only
    /// records.
    /// </para>
    /// <para>
    /// Requests are counted by the async flow that made them (an <see cref="AsyncLocal{T}"/> phase set around the
    /// row's click and around each Perform, read by a <see cref="HostingHttp.RequestObserver"/> chained after the
    /// stub's): the open's (<c>requests.perOpen</c>: from the click until the page settled; the PRs tab's list loads and
    /// every other request of the tab left out), those made by the first content frame (<c>atFirstContent</c>), and per
    /// action the write (the phase's first request other than a GET) and the re-reads after it (<c>rereads</c>); the
    /// clean-up's apart. Each request is kept as method, route template (owner, repository, numbers and hashes as
    /// <c>:x</c>, no query) and status only; <c>hosts</c> counts every hosting request since the run started, by host.
    /// The "only api.github.com and github.com" rule of real mode is a check of that ledger after the fact, not a
    /// guard: what keeps the writes on the demo repository is that they go only through the tab's client, whose
    /// connected repository and host were verified before the first one.
    /// "Settled" is the click's own load ending: the <see cref="PrLoadRun.Completed"/> of the load the row's click
    /// started (<see cref="RepoTabSession.QaLastPullRun"/>), every part and the mergeability re-poll in.
    /// </para>
    /// Timing (<c>timing</c>): <c>placeholderAtClick</c> (the view's skeleton shows when the click's call returns:
    /// frame 1), the frames and ms to the placeholder and to the content (the skeleton gone and the Conversation shown:
    /// the Mac's <c>conversationShown</c>, not WebView2's paint), and <c>settledMs</c>. <c>webView</c>: the counters of
    /// the WebView2 pages in the view's tree at the end (requests denied with a local 403 never leave the process).
    /// Never a token, a header or a comment's text: ids, booleans, counts, routes and timings only.
    /// </summary>
    internal sealed class QaPrRun
    {
        internal const string Flag = "-HistqPrRun";

        /// <summary>The fixed body of the real mode's reply (deleted again by the run).</summary>
        internal const string ReplyBody = "Histq Windows QA probe reply (auto-deleted)";

        private const string StubValue = "stub";
        private const string RealValue = "real:2";
        private const int StubNumber = 1;
        private const int RealNumber = 2;
        private const string StubReplyBody = "QA reply";
        private const string StubInlineBody = "QA inline comment";
        private const string StubReviewBody = "QA review";
        private const string StubLabel = "bug";

        /// <summary>The stub's open issue (GitHubStub's #2) and the comment the issue step posts on it.</summary>
        private const int StubIssue = 2;
        private const string StubIssueComment = "QA issue comment";

        /// <summary>The stub's pull request head branch (GitHubStub's #1; a create there always makes #3).</summary>
        private const string StubHead = "feature";

        /// <summary>The line of the pr-stub-repo fixture's <c>.github/pull_request_template.md</c> (qa-data.sh).</summary>
        private const string TemplateMarker = "Histq QA pull request template marker";

        /// <summary>The body of GitLab's Start thread step (task 12.3).</summary>
        private const string StubThreadBody = "QA thread";

        /// <summary>The stub's other user (GitHubStub.Reviewer), whom the sidebar steps assign and ask to review.</summary>
        private static readonly HostedUser StubReviewer = new(1002, "reviewer");

        /// <summary>The page steps' writes (task 9.5), graded in stub mode: each ok and answered 2xx.</summary>
        private static readonly string[] PageWrites =
            ["inline", "review", "assignees", "reviewers", "labels", "close", "reopen", "merge"];

        /// <summary>The phase-10 steps' writes (task 10.6), graded in stub mode: each ok and answered 2xx.</summary>
        private static readonly string[] Phase10Writes = ["issueComment", "createPr"];

        /// <summary>GitLab's page steps' writes (task 12.3), graded in stub mode on GitLab: each ok and answered 2xx.</summary>
        private static readonly string[] GitLabWrites = ["approve", "unapprove", "award", "startThread", "merge"];

        /// <summary>GitLab's open of !1 at <c>-HistqGitHubStubDelay 300</c>: 17 requests, each route once (derived from
        /// the Core page's GitLab call set: PROpenRequestTests' 17 GitLab routes with the discussions in one page; the
        /// Mac's total 19 reads them in 3 pages of 2; the merge request and its approvals are read once only because
        /// their shared in-flight read is joined while the stub's answer waits).</summary>
        private const int GitLabPerOpen = 17;

        /// <summary>The re-reads after reply / resolve / react on GitLab (the Core rows: the 76522de client shares the
        /// merge request's read, so a reply and a resolve read the merge request, the discussions and their GraphQL note
        /// states, 3 each; a general comment's award reads the discussions and their note states, 2).</summary>
        private static readonly (string Phase, int Rereads)[] GitLabRereads = [("reply", 3), ("resolve", 3), ("react", 2)];

        /// <summary>Bitbucket's page steps' writes (task 14.3), graded in stub mode on a Bitbucket stub: each ok and
        /// answered 2xx. Data Center also reopens (Cloud cannot reopen a declined pull request: its client refuses it
        /// unsent).</summary>
        private static readonly string[] BitbucketWrites =
            ["approve", "requestChanges", "taskCreate", "taskResolve", "taskDelete", "decline", "merge"];

        /// <summary>The body of Bitbucket's task step (task 14.3).</summary>
        private const string StubTaskBody = "QA task";

        /// <summary>
        /// Bitbucket's open of #1 at <c>-HistqGitHubStubDelay 300</c> (task 14.3), derived by driving the Core clients and
        /// page through the stub's handler (a console harness, as for GitLab): Cloud 14 requests (the pull request, its
        /// commits and its tasks read twice each, as the page's parts read them, with the comments, activity, merge
        /// checks, diff, the head's statuses and reports, the token's user and its permission once; the user's uuid and
        /// permission are not shared by the reads that ask for them), Data Center 10 (the pull request, commits, diff,
        /// activities, tasks, merge status, settings, the head's build stats, application-properties and the user read
        /// once each). Without a delay the shared reads are not joined: Cloud 16, Data Center 11, so the open is graded
        /// only at delay 300. The plan's older figures (Cloud 14, Data Center 10) agree.
        /// </summary>
        private const int BitbucketCloudPerOpen = 14;

        private const int BitbucketDCPerOpen = 10;

        /// <summary>The re-reads after reply / resolve on Bitbucket (the Core rows OnBitbucketEachActionRereadsOnlyItsParts
        /// at 76522de, the harness the same at delay 0 and 300): a reply reads the threads (Cloud's comments, Data
        /// Center's activities) once, a resolve also the pull request and its merge checks (Cloud: 3; Data Center: the
        /// activities, the pull request, its merge status and the settings, 4; its PUT's version read before the write is
        /// not a re-read). The plan's reply 2 / resolve 5 predates the clients' shared thread reads.</summary>
        private static readonly (string Phase, int Rereads)[] BitbucketCloudRereads = [("reply", 1), ("resolve", 3)];

        private static readonly (string Phase, int Rereads)[] BitbucketDCRereads = [("reply", 1), ("resolve", 4)];

        /// <summary>Bitbucket's tabs (Overview, Files, Commits; no Checks) in the order the page steps select them.</summary>
        private static readonly (PrTab Tab, string Name)[] BitbucketTabs =
            [(PrTab.Files, "files"), (PrTab.Commits, "commits"), (PrTab.Conversation, "conversation")];

        /// <summary>The tabs the page steps select, in order, with their names in pr.json.</summary>
        private static readonly (PrTab Tab, string Name)[] PageTabs =
            [(PrTab.Commits, "commits"), (PrTab.Checks, "checks"), (PrTab.Files, "files"), (PrTab.Conversation, "conversation")];
        private const string Remote = "origin";

        /// <summary>The only origins real mode runs on (ordinal, the fetch URL as <c>git remote -v</c> reports
        /// it).</summary>
        private static readonly string[] RealOrigins =
            ["https://github.com/Coprimal/histq-deep-demo", "https://github.com/Coprimal/histq-deep-demo.git"];

        private static readonly HostedRepository RealRepository = new("github.com", "Coprimal", "histq-deep-demo");

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan LoadLimit = TimeSpan.FromMinutes(2);
        private static readonly TimeSpan PageLimit = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan ActionLimit = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan CleanupLimit = TimeSpan.FromSeconds(150);
        private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

        /// <summary>The first-content gate at stub delay 300 (the Mac's 686 ms × 2).</summary>
        private const double ContentLimitMs = 1372;

        /// <summary>The phase of the async flow a hosting request is made in; null: not the run's.</summary>
        private static readonly AsyncLocal<string?> s_phase = new();

        private readonly string? _mode;
        private readonly int? _number;
        private readonly string? _flagError;
        private readonly PrResult _result = new();
        private readonly object _resultGate = new();
        private readonly object _recordsGate = new();
        private readonly List<Record> _records = [];
        private readonly SortedDictionary<string, int> _hosts = new(StringComparer.Ordinal);
        private readonly Stopwatch _clock = new();
        private readonly Stopwatch _sinceStart = new();
        private string _file = string.Empty;
        private volatile string _step = "load";
        private bool _stateDirMode;
        private int _observed;
        private long _lastUntaggedMs;
        private long _lastAnyMs;
        private int _finished;

        /// <summary>1 once the main path recorded the counts it graded: Finish keeps them (QaQuit then stops the tab's
        /// store, whose loads cancelled by the quit are not the run's).</summary>
        private int _countsFinal;

        // Real mode's write state, read by the clean-up on any thread; under _resultGate.
        private PullRequestPage? _page;
        private IPrPageHost? _pageHost;
        private long? _rootId;
        private HostedReviewThreadState? _threadState;
        private HashSet<long>? _commentsBefore;
        private string? _viewer;
        private bool _replyAttempted;
        private long? _replyId;
        private string? _replyHostKey;
        private bool _replyAmbiguous;
        private bool _resolveAttempted;
        private bool _resolveWrote;
        private Task? _cleanup;
        private int _writesInFlight;

        private QaPrRun(string? mode, int? number, string? flagError)
        {
            _mode = mode;
            _number = number;
            _flagError = flagError;
        }

        private bool IsReal => _mode == "real";

        /// <summary>Stub mode on GitLab's stub (<c>-HistqHostingStubKind gitlab</c>).</summary>
        private bool IsGitLab => _mode == "stub" && GitHubStub.IsGitLab;

        /// <summary>Stub mode on a Bitbucket stub (<c>-HistqHostingStubKind bitbucket</c> or <c>bbdc</c>, task 14.3).</summary>
        private bool IsBitbucket => _mode == "stub" && GitHubStub.IsBitbucket;

        /// <summary>Stub mode on Bitbucket Data Center's stub (<c>bbdc</c>).</summary>
        private bool IsBitbucketDC => IsBitbucket && GitHubStub.Kind == HostingKind.BitbucketDataCenter;

        /// <summary>pr.json's <c>host</c>: github, gitlab, bitbucket or bbdc (the stub kind's flag value).</summary>
        private string HostName => IsGitLab ? "gitlab" : IsBitbucketDC ? "bbdc" : IsBitbucket ? "bitbucket" : "github";

        /// <summary>The run of <paramref name="arguments"/>; null without the flag.</summary>
        public static QaPrRun? Read(IReadOnlyList<string> arguments)
        {
            if (!arguments.Contains(Flag, StringComparer.Ordinal))
                return null;
            string? value = new LaunchFlags(arguments).String(Flag);
            if (value == StubValue)
                return new QaPrRun("stub", StubNumber, null);
            if (value == RealValue)
                return new QaPrRun("real", RealNumber, null);
            if (value is not null && value.StartsWith("real:", StringComparison.Ordinal))
            {
                return new QaPrRun("real", null,
                    $"refused: real mode acts only on pull request #2 ({Flag} {RealValue}), not '{DisplayText.Sanitize(value[5..], 32)}'");
            }

            return new QaPrRun(null, null,
                $"refused: the mode must be {StubValue} or {RealValue}, not '{DisplayText.Sanitize(value, 64)}'");
        }

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread, after the hosting stub's
        /// install (App), so the observer chained here runs after the stub's ledger.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            _file = Path.Combine(paths.Root, "Probes", "pr.json");
            _stateDirMode = paths.IsStateDirMode;
            _sinceStart.Start();
            lock (_resultGate)
            {
                _result.Mode = _mode ?? "invalid";
                _result.Number = _number;
                _result.Host = HostName;
            }

            // Chained, never replaced: under a stub flag the stub's ledger is fed first.
            Action<string, Uri, long, long, int>? previous = HostingHttp.RequestObserver;
            HostingHttp.RequestObserver = (method, url, start, end, status) =>
            {
                previous?.Invoke(method, url, start, end, status);
                Observe(method, url, status);
            };
            if (IsReal)
                Support.BrowserLaunch.RecordOnly = true;
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3),
                TaskScheduler.Default);
            // In the handler itself, before the process goes: Finish blocks it until the clean-up ended (which needs
            // nothing of the UI thread: Perform runs off it and only queues to it).
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1);
            _ = RunAsync(windows, ready);
        }

        private async Task RunAsync(WindowManager windows, Task ready)
        {
            // Before anything else: a refused run makes no request.
            string? refusal = _flagError
                ?? (_mode == "stub" && !GitHubStub.IsEnabled
                    ? $"refused: a hosting stub flag ({GitHubStub.Flag} YES) is required for {Flag} {StubValue}; without it the run would reach the real host"
                    : IsReal && GitHubStub.IsEnabled
                        ? $"refused: {Flag} {RealValue} runs without any hosting stub flag ({GitHubStub.Flag} is on)"
                        : !_stateDirMode
                            ? $"refused: {StatePaths.StateDirFlag} <dir> is required: the run writes Probes\\pr.json under it"
                            : null);
            if (refusal is not null)
            {
                await Task.Run(() => Refuse(refusal));
                return;
            }

            string? failure = null;
            try
            {
                // Resumes on the UI thread, as every await below without ConfigureAwait.
                await ready;
                await windows.QaSettleAsync(SettleLimit);
                _step = "layout";
                RepoLayoutView layout = await LayoutAsync(windows);
                RepoTabSession session = layout.QaSession;
                if (IsReal && await RealRefusalAsync(session) is { } refused)
                {
                    await Task.Run(() => Refuse(refused));
                    return;
                }

                _clock.Start();
                try
                {
                    if (IsReal)
                        await RealAsync(layout, session);
                    else
                        await StubAsync(layout, session);
                }
                finally
                {
                    RecordWebView(layout);
                }
            }
            catch (Exception error)
            {
                failure = $"{_step}: {error.GetType().Name}: {error.Message}";
                lock (_resultGate)
                    _result.FailedStep = _step;
            }

            if (IsReal)
            {
                try
                {
                    await CleanupOnceAsync().WaitAsync(CleanupLimit);
                }
                catch (TimeoutException)
                {
                    failure ??= $"cleanup: not done within {CleanupLimit.TotalSeconds} s";
                }
            }

            RecordCounts();
            Volatile.Write(ref _countsFinal, 1);
            if (failure is null && FailedChecks() is { Count: > 0 } failed)
                failure = "checks failed: " + string.Join(", ", failed);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1));
        }

        /// <summary>Real mode's guards on the open tab, before any request of the run: its origin's fetch URL, then its
        /// connected repository. The refusal's reason, or null to go on. UI thread.</summary>
        private async Task<string?> RealRefusalAsync(RepoTabSession session)
        {
            _step = "origin";
            await WaitAsync(() => session.RemoteNames is not null, LoadLimit, "the repo's remotes were not read");
            string? origin = session.RemoteUrlOf(Remote);
            // Never the URL itself in the reason: it may hold a password.
            if (origin is null || !RealOrigins.Contains(origin, StringComparer.Ordinal))
                return $"refused: the open repo's origin is not exactly {RealOrigins[0]} or {RealOrigins[1]}";
            _step = "connect";
            HostingStore store = session.Hosting;
            await WaitAsync(() => store.Connection is HostingConnection.Connected, LoadLimit,
                "the tab did not connect to github.com (no account on the tab's profile?)");
            if (store.Api is not { } api || api.Remote != Remote || api.Client.Kind != HostingKind.GitHub
                || api.Repository.Path.Count != 2
                || !string.Equals(api.Repository.Host, RealRepository.Host, StringComparison.Ordinal)
                || !string.Equals(api.Repository.Owner, RealRepository.Owner, StringComparison.Ordinal)
                || !string.Equals(api.Repository.Name, RealRepository.Name, StringComparison.Ordinal))
            {
                return $"refused: the tab's connected repository is not github.com {RealRepository.Owner}/{RealRepository.Name} through {Remote}";
            }

            return null;
        }

        // The stub run.

        private async Task StubAsync(RepoLayoutView layout, RepoTabSession session)
        {
            lock (_resultGate)
            {
                _result.StubDelayMs = GitHubStubHandler.DelayMs;
                _result.StubPartDelays = GitHubStubHandler.HasPartDelays;
            }

            PullRequestPage page = session.PullDetail;
            IPrPageHost host = session.PageHost;
            if (IsGitLab && GitHubStub.SeedsPage)
                throw new InvalidOperationException("-HistqStubPageSeed YES: the seed's suggestion thread comes first and takes no reply on GitLab's stub; run without it");
            if (IsBitbucket && GitHubStub.SeedsPage)
                throw new InvalidOperationException("-HistqStubPageSeed YES: the seed's open task (and Data Center's veto) blocks the merge step on Bitbucket's stub; run without it");
            await OpenAsync(layout, session, StubNumber);

            _step = "reply";
            HostedReviewThread first = Detail(page, StubNumber).Threads.Value?.All.FirstOrDefault()
                ?? throw new InvalidOperationException("the stub's pull request has no review thread");
            await ActionAsync("reply", page, host, StubNumber, new PullRequestAction.Reply(first.Id, StubReplyBody));

            _step = "resolve";
            HostedReviewThreadState state = Detail(page, StubNumber).Threads.Value?.All
                .Select(thread => thread.State).FirstOrDefault(each => each is { IsResolved: false })
                ?? throw new InvalidOperationException("the stub's pull request has no unresolved review thread");
            await ActionAsync("resolve", page, host, StubNumber, new PullRequestAction.Resolve(state, true));

            // Bitbucket has no reactions: its page steps follow the resolve.
            if (IsBitbucket)
            {
                await BitbucketPageStepsAsync(layout, session, page, host);
                return;
            }

            _step = "react";
            HostedComment comment = Detail(page, StubNumber).Comments
                .FirstOrDefault(each => each.Reactions.Any(reaction => reaction.Count > 0))
                ?? throw new InvalidOperationException("the stub's pull request has no general comment with a reaction");
            HostedReaction reaction = comment.Reactions.First(each => each.Count > 0);
            var target = new PrReactionTarget(
                HostedCommentKind.General, comment.Id, comment.HostKey, comment.Reactions, comment.User?.Login ?? "ghost");
            await ActionAsync("react", page, host, StubNumber,
                new PullRequestAction.General(new PrGeneralAction.React(target, reaction.Kind, !reaction.ViewerReacted)));

            if (IsGitLab)
                await GitLabPageStepsAsync(layout, session, page, host);
            else
                await PageStepsAsync(layout, session, page, host);
        }

        // The stub run's GitLab page steps (task 12.3).

        /// <summary>GitLab's page steps after react (stub mode on GitLab's stub only): tabs, approve and unapprove, the
        /// award bar, Start thread, the Activity's sort, then the merge with Squash commits ticked. Each step catches its
        /// own failure, records why under <c>pageSteps.notRun</c> and the next one runs. UI thread.</summary>
        private async Task GitLabPageStepsAsync(RepoLayoutView layout, RepoTabSession session, PullRequestPage page, IPrPageHost host)
        {
            if (!IsGitLab)
                return;
            var steps = new PrPageSteps { OriginKind = OriginKind(session.RemoteUrlOf(Remote)) };
            var gitLab = new PrGitLabSteps();
            lock (_resultGate)
            {
                _result.PageSteps = steps;
                _result.GitLab = gitLab;
            }

            if (layout.QaPullView is not Histq.App.Hosting.PrDetailView view)
            {
                lock (_resultGate)
                    steps.NotRun["all"] = "the merge request view is not shown";
                return;
            }

            await PageStepAsync(steps, "tabs", () => TabsAsync(view, page, steps));
            await PageStepAsync(steps, "approve", async () =>
            {
                PullRequestDetail detail = Detail(page, StubNumber);
                bool approved = detail.Approvals?.ViewerHasApproved ?? detail.ViewerApproved;
                lock (_resultGate)
                    gitLab.ApproveOffered = detail.IsOpen && !approved && detail.Approvals?.ViewerCanApprove != false;
                await ActionAsync("approve", page, host, StubNumber, new PullRequestAction.Review(HostedReviewEvent.Approve, ""));
            });
            await PageStepAsync(steps, "unapprove", () => ActionAsync(
                "unapprove", page, host, StubNumber, new PullRequestAction.Unapprove()));
            await PageStepAsync(steps, "award", () => AwardAsync(page, host, gitLab));
            await PageStepAsync(steps, "startThread", async () =>
            {
                await ActionAsync("startThread", page, host, StubNumber, new PullRequestAction.StartThread(StubThreadBody));
                bool kept = Detail(page, StubNumber).Comments.Any(comment => !PrPlaceholderID.IsPlaceholder(comment.Id)
                    && comment.Body is not null && string.Equals(comment.Body.Trim(), StubThreadBody, StringComparison.Ordinal));
                lock (_resultGate)
                    gitLab.ThreadKept = kept;
            });
            await PageStepAsync(steps, "activitySort", () => ActivitySortAsync(view, page, gitLab));
            await PageStepAsync(steps, "merge", () => MergeAsync(view, page, steps));
        }

        /// <summary>The award bar's first emoji toggled as its button sends it (an ItemReaction: added when
        /// <c>stub</c> has none of it, else removed), then whether the re-read shows it so (the stub keeps it). UI
        /// thread.</summary>
        private async Task AwardAsync(PullRequestPage page, IPrPageHost host, PrGitLabSteps gitLab)
        {
            PullRequestDetail detail = Detail(page, StubNumber);
            string kind = detail.ReactionKinds.FirstOrDefault()
                ?? throw new InvalidOperationException("the merge request offers no award emoji");
            bool add = !detail.Pull.Reactions.Any(each => each.Kind == kind && each.ViewerReacted);
            lock (_resultGate)
            {
                gitLab.AwardKind = DisplayText.Sanitize(kind, 32);
                gitLab.AwardAdded = add;
            }

            await ActionAsync("award", page, host, StubNumber, new PullRequestAction.ItemReaction(kind, add));
            bool kept = Detail(page, StubNumber).Pull.Reactions.Any(each => each.Kind == kind && each.ViewerReacted) == add;
            lock (_resultGate)
                gitLab.AwardKept = kept;
        }

        /// <summary>The Activity's sort: the shown controls' sort button's click through what its Click calls (the new
        /// order in the button and in the page model when the click's call returns: frame 1), then again to put the
        /// order back; neither makes a request (the page rebuilds its Activity from what it holds; counted in the flow
        /// <c>activitySort</c>). UI thread.</summary>
        private async Task ActivitySortAsync(Histq.App.Hosting.PrDetailView view, PullRequestPage page, PrGitLabSteps gitLab)
        {
            view.QaSelectTab(PrTab.Conversation);
            await WaitAsync(() => view.QaShowsTab(PrTab.Conversation) && !page.IsBusy(StubNumber)
                    && view.QaConversation.QaActivityNewestFirst is not null,
                PageLimit, "the Conversation shows no Activity controls");
            Histq.App.Hosting.PrConversationTab conversation = view.QaConversation;
            bool was = conversation.QaActivityNewestFirst!.Value;
            var clock = Stopwatch.StartNew();
            bool pressed = Tagged("activitySort", () => conversation.QaSortActivity());
            double ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            bool atClick = pressed && conversation.QaActivityNewestFirst == !was && page.ActivityView.NewestFirst == !was;
            lock (_resultGate)
            {
                gitLab.SortPressed = pressed;
                gitLab.SortAtClick = atClick;
                gitLab.SortMs = ms;
            }

            if (!pressed)
                throw new InvalidOperationException("the Activity's sort button does not show");
            // A few frames in the new order (the page rebuilds off the UI thread), then back.
            await Task.Delay(TimeSpan.FromMilliseconds(250));
            Tagged("activitySort", () => conversation.QaSortActivity());
            await Task.Delay(TimeSpan.FromMilliseconds(250));
            lock (_resultGate)
            {
                gitLab.SortRestored = conversation.QaActivityNewestFirst == was && page.ActivityView.NewestFirst == was;
                gitLab.SortRequests = Count("activitySort");
            }

            Step("activitySort");
        }

        // The stub run's Bitbucket page steps (task 14.3).

        /// <summary>Bitbucket's page steps after resolve (stub mode on a Bitbucket stub only): tabs (Files, Commits,
        /// Overview), the header's Approve and Request changes (each as its button sends it: a Review without text; the
        /// stub keeps neither), the Tasks card's create, resolve and delete (as the card sends them, through Perform),
        /// decline (and on Data Center reopen; the stub keeps neither), then the merge with the squash strategy and Close
        /// source branch ticked through the checkbox's QA hook. Each step catches its own failure, records why under
        /// <c>pageSteps.notRun</c> and the next one runs. UI thread.</summary>
        private async Task BitbucketPageStepsAsync(RepoLayoutView layout, RepoTabSession session, PullRequestPage page, IPrPageHost host)
        {
            if (!IsBitbucket)
                return;
            var steps = new PrPageSteps { OriginKind = OriginKind(session.RemoteUrlOf(Remote)) };
            var bitbucket = new PrBitbucketSteps();
            lock (_resultGate)
            {
                _result.PageSteps = steps;
                _result.Bitbucket = bitbucket;
            }

            if (layout.QaPullView is not Histq.App.Hosting.PrDetailView view)
            {
                lock (_resultGate)
                    steps.NotRun["all"] = "the pull request view is not shown";
                return;
            }

            await PageStepAsync(steps, "tabs", () => TabsAsync(view, page, steps, BitbucketTabs));
            await PageStepAsync(steps, "approve", async () =>
            {
                view.QaSelectTab(PrTab.Conversation);
                PullRequestDetail detail = Detail(page, StubNumber);
                lock (_resultGate)
                    bitbucket.ApproveOffered = view.QaReviewButtonsShown && detail.IsOpen && !detail.ViewerApproved;
                await ActionAsync("approve", page, host, StubNumber, new PullRequestAction.Review(HostedReviewEvent.Approve, ""));
            });
            await PageStepAsync(steps, "requestChanges", () => ActionAsync(
                "requestChanges", page, host, StubNumber, new PullRequestAction.Review(HostedReviewEvent.RequestChanges, "")));
            await PageStepAsync(steps, "tasks", () => TasksAsync(page, host, bitbucket));
            await PageStepAsync(steps, "decline", () => ActionAsync(
                "decline", page, host, StubNumber, new PullRequestAction.SetOpen(false)));
            if (IsBitbucketDC)
            {
                await PageStepAsync(steps, "reopen", () => ActionAsync(
                    "reopen", page, host, StubNumber, new PullRequestAction.SetOpen(true)));
            }

            await PageStepAsync(steps, "merge", () => MergeAsync(view, page, steps));
        }

        /// <summary>The Tasks card's writes as it sends them: a new task (kept by the stub, checked after the re-read),
        /// its resolve (checked resolved after the re-read), then its delete (checked gone). UI thread.</summary>
        private async Task TasksAsync(PullRequestPage page, IPrPageHost host, PrBitbucketSteps bitbucket)
        {
            await ActionAsync("taskCreate", page, host, StubNumber, new PullRequestAction.CreateTask(StubTaskBody));
            HostedTask task = Detail(page, StubNumber).Tasks?.FirstOrDefault(each =>
                    string.Equals(each.Body, StubTaskBody, StringComparison.Ordinal))
                ?? throw new InvalidOperationException("the new task does not show after the re-read");
            lock (_resultGate)
                bitbucket.TaskKept = true;
            await ActionAsync("taskResolve", page, host, StubNumber, new PullRequestAction.SetTask(task.Id, true));
            bool resolved = Detail(page, StubNumber).Tasks?.FirstOrDefault(each => each.Id == task.Id)?.IsResolved == true;
            lock (_resultGate)
                bitbucket.TaskResolvedKept = resolved;
            await ActionAsync("taskDelete", page, host, StubNumber, new PullRequestAction.DeleteTask(task.Id));
            bool gone = Detail(page, StubNumber).Tasks?.All(each => each.Id != task.Id) == true;
            lock (_resultGate)
                bitbucket.TaskDeletedGone = gone;
        }

        // The stub run's page steps (task 9.5).

        /// <summary>The page steps after react, stub mode only: tabs, inline comment, review, sidebar edits, close and
        /// reopen, merge (last: its prune's retry may still wait when the run quits). Each step catches its own failure,
        /// records why under <c>pageSteps.notRun</c> and the next one runs. UI thread.</summary>
        private async Task PageStepsAsync(RepoLayoutView layout, RepoTabSession session, PullRequestPage page, IPrPageHost host)
        {
            if (IsReal || !GitHubStub.IsEnabled)
                return;
            var steps = new PrPageSteps { OriginKind = OriginKind(session.RemoteUrlOf(Remote)) };
            lock (_resultGate)
                _result.PageSteps = steps;
            if (layout.QaPullView is not Histq.App.Hosting.PrDetailView view)
            {
                lock (_resultGate)
                    steps.NotRun["all"] = "the pull request view is not shown";
                return;
            }

            await PageStepAsync(steps, "tabs", () => TabsAsync(view, page, steps));
            await PageStepAsync(steps, "inline", () => InlineAsync(view, page, host, steps));
            await PageStepAsync(steps, "review", () => ReviewAsync(view, page, host));
            await PageStepAsync(steps, "assignees", () => ActionAsync(
                "assignees", page, host, StubNumber, new PullRequestAction.AddAssignees([StubReviewer])));
            await PageStepAsync(steps, "reviewers", () => ActionAsync(
                "reviewers", page, host, StubNumber, new PullRequestAction.RequestReviewers([StubReviewer])));
            await PageStepAsync(steps, "labels", () => ActionAsync(
                "labels", page, host, StubNumber, new PullRequestAction.AddLabels([StubLabel])));
            await PageStepAsync(steps, "close", () => ActionAsync(
                "close", page, host, StubNumber, new PullRequestAction.SetOpen(false)));
            await PageStepAsync(steps, "reopen", () => ActionAsync(
                "reopen", page, host, StubNumber, new PullRequestAction.SetOpen(true)));
            await Phase10StepsAsync(layout, session, steps);
            await PageStepAsync(steps, "merge", async () =>
            {
                // The phase-10 steps leave another item open when one failed: #1 back through its row first.
                await ShowStubPullAsync(layout, session, page);
                await MergeAsync(view, page, steps);
            });
        }

        /// <summary>Runs one page step after the requests of the one before quieted (a list load of the PRs tab that the
        /// next action's refresh cancels would count as bypassed); its failure recorded, never thrown.</summary>
        private async Task PageStepAsync(PrPageSteps steps, string name, Func<Task> step)
        {
            _step = name;
            try
            {
                await QuietAsync(all: true);
                await step();
            }
            catch (Exception error)
            {
                string reason = DisplayText.Sanitize(DisplayText.RedactSecrets($"{error.GetType().Name}: {error.Message}"), 300)
                    .Replace(GitHubStub.Token, "<token>", StringComparison.Ordinal);
                lock (_resultGate)
                    steps.NotRun[name] = reason;
                Step(name + "-failed");
            }
        }

        /// <summary>Each tab selected through its button's click path, in <see cref="PageTabs"/>' order: whether it shows
        /// (its content or its part's loading card) when the click's call returns, the call's ms, whether its part was
        /// loaded, and the requests the switch made. UI thread.</summary>
        private async Task TabsAsync(
            Histq.App.Hosting.PrDetailView view, PullRequestPage page, PrPageSteps steps,
            IReadOnlyList<(PrTab Tab, string Name)>? tabs = null)
        {
            foreach ((PrTab tab, string name) in tabs ?? PageTabs)
            {
                string phase = "tab-" + name;
                _step = phase;
                PullRequestDetail detail = Detail(page, StubNumber);
                bool? partLoaded = tab switch
                {
                    PrTab.Commits => detail.Commits.State == LoadableState.Loaded,
                    PrTab.Checks => detail.Checks.State == LoadableState.Loaded,
                    PrTab.Files => detail.Files.State == LoadableState.Loaded,
                    _ => null,
                };
                var clock = Stopwatch.StartNew();
                Tagged(phase, () =>
                {
                    view.QaSelectTab(tab);
                    return 0;
                });
                double ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                bool atClick = view.QaShowsTab(tab);
                // A few frames in the tab before the next click (it renders; a part it starts may ask for data).
                await Task.Delay(TimeSpan.FromMilliseconds(250));
                lock (_resultGate)
                {
                    steps.Tabs.Add(new PrTabStep
                    {
                        Tab = name,
                        AtClick = atClick,
                        Ms = ms,
                        PartLoaded = partLoaded,
                        Requests = Count(phase),
                    });
                }

                Step(phase);
            }
        }

        /// <summary>Files changed: the "+" press on the first file's first line (the box shows in the press's call), then
        /// the comment posted as the box's Comment posts it (PostInline: NewInline at the box's line, on the head the
        /// patch was loaded at); its optimistic thread in the page model when Perform returns and its card placed under
        /// the line before the host answered, then whether the reload brought it from the stub. UI thread.</summary>
        private async Task InlineAsync(
            Histq.App.Hosting.PrDetailView view, PullRequestPage page, IPrPageHost host, PrPageSteps steps)
        {
            var inline = new PrInlineStep();
            lock (_resultGate)
                steps.Inline = inline;
            view.QaSelectTab(PrTab.Files);
            Histq.App.Hosting.PrFilesTab files = view.QaFiles;
            await WaitAsync(() => files.QaLinesShown, PageLimit, "the first file's diff did not show in Files changed");
            bool opened = files.QaCommentOnFirstLine();
            lock (_resultGate)
                inline.ComposerAtClick = opened;
            if (!opened || page.InlineComposer is not { } composer)
                throw new InvalidOperationException("the comment box did not open under the first line");
            PullRequestDetail detail = Detail(page, StubNumber);
            PrFile file = detail.Files.Value?.FirstOrDefault(each => each.Id == composer.Path)
                ?? throw new InvalidOperationException("the comment box's file is not in the files");
            var added = PrNewInline.From(composer, file.File, detail.Pull.Head.Sha, StubInlineBody);
            files.QaOptimisticCardShown = false;
            bool optimisticThread = false;
            await ActionAsync("inline", page, host, StubNumber, new PullRequestAction.NewInline(added), started: () =>
                optimisticThread = page.State.Value?.Threads.Value?.All.Any(thread => PrPlaceholderID.IsOptimistic(thread.Id)) == true);
            bool kept = Detail(page, StubNumber).Threads.Value?.All.Any(thread => thread.Comments.Any(comment =>
                !PrPlaceholderID.IsPlaceholder(comment.Id) && comment.Body is not null
                && string.Equals(comment.Body.Trim(), StubInlineBody, StringComparison.Ordinal))) == true;
            lock (_resultGate)
            {
                inline.OptimisticThread = optimisticThread;
                inline.OptimisticCard = files.QaOptimisticCardShown;
                inline.KeptAfterReload = kept;
            }
        }

        /// <summary>A Comment review with a text, as the Conversation's composer in Review mode sends it (Submit:
        /// Perform Review; an approval is not offered on GitHub's layout); the composer back in Comment mode after.
        /// UI thread.</summary>
        private async Task ReviewAsync(Histq.App.Hosting.PrDetailView view, PullRequestPage page, IPrPageHost host)
        {
            view.QaSelectTab(PrTab.Conversation);
            if (Detail(page, StubNumber).HasPending)
                throw new InvalidOperationException("the stub shows a pending review: the composer would submit it instead");
            page.Composer = PrComposer.Review;
            page.ReviewEvent = HostedReviewEvent.Comment;
            try
            {
                await ActionAsync("review", page, host, StubNumber,
                    new PullRequestAction.Review(HostedReviewEvent.Comment, StubReviewBody));
            }
            finally
            {
                page.Composer = PrComposer.Comment;
            }
        }

        /// <summary>
        /// The merge, last: squash picked as the method menu picks it, then Merge's click with its confirmation answered
        /// by the merge box's QA hook (GitHub stub flag only), its success callback (the prune) and the run's own; the
        /// merged box seen (latched by the box; the stub's reload brings #1 back open). Refused, nothing merged, when the
        /// repo's origin is not a local path: the prune after the merge runs <c>git ls-remote</c> against it. UI thread.
        /// </summary>
        private async Task MergeAsync(Histq.App.Hosting.PrDetailView view, PullRequestPage page, PrPageSteps steps)
        {
            var merge = new PrMergeStep { Method = HostedMergeMethod.Squash.RawValue };
            lock (_resultGate)
                steps.Merge = merge;
            if (steps.OriginKind == "network")
                throw new InvalidOperationException("the repo's origin is not a local path: the merge's prune would run git ls-remote against it; nothing merged");
            view.QaSelectTab(PrTab.Conversation);
            await WaitAsync(() => view.QaShowsTab(PrTab.Conversation) && page.State.Value is { IsOpen: true, IsMerged: false } shown
                    && shown.Pull.Number == StubNumber && !page.IsBusy(StubNumber),
                PageLimit, "#1 does not show open in the Conversation");
            Histq.App.Hosting.PrMergeBox box = view.QaMerge;
            // Bitbucket (task 14.3): Close source branch ticked as its click ticks it (Cloud's is ticked already as #1
            // was created; Data Center's starts unticked), so the merge sends it.
            int branchDeletes = BitbucketDCStub.BranchDeletes;
            if (IsBitbucket)
            {
                bool? ticked = box.QaChooseCloseSource(true);
                lock (_resultGate)
                    merge.CloseSourceShown = ticked;
            }

            box.QaMergedBoxShown = false;
            int succeeded = 0;
            bool started = false;
            string? shownMethod = null;
            await PhaseAsync("merge", page, StubNumber, wrote =>
            {
                Task? run = box.QaMerge(HostedMergeMethod.Squash, () =>
                {
                    wrote();
                    Interlocked.Exchange(ref succeeded, 1);
                });
                started = run is not null;
                shownMethod = box.QaShownMethod;
                return run;
            });
            lock (_resultGate)
            {
                merge.Started = started;
                merge.MethodShown = shownMethod;
                merge.MergedBoxShown = box.QaMergedBoxShown;
                merge.AfterSuccess = Volatile.Read(ref succeeded) == 1;
                // What the stub received: Cloud's close_source_branch, Data Center's branch delete after the merge.
                if (IsBitbucket)
                {
                    merge.CloseSourceSent = IsBitbucketDC
                        ? BitbucketDCStub.BranchDeletes > branchDeletes
                        : BitbucketStub.LastMergeClosedSource == true;
                }
            }
        }

        // The stub run's phase-10 steps (task 10.6).

        /// <summary>
        /// The phase-10 steps, stub mode only (before the merge, so its prune never meets the fetch): the issue open and
        /// a comment on it, Create Pull Request from the menu entry's path, the chip's click, and the refresh after Fetch
        /// All (<c>phase10</c>; each failure in <c>pageSteps.notRun</c> under its name). UI thread.
        /// </summary>
        private async Task Phase10StepsAsync(RepoLayoutView layout, RepoTabSession session, PrPageSteps steps)
        {
            if (IsReal || !GitHubStub.IsEnabled)
                return;
            var phase10 = new PrPhase10();
            lock (_resultGate)
                _result.Phase10 = phase10;
            await PageStepAsync(steps, "issue", () => IssueStepAsync(layout, session, phase10));
            await PageStepAsync(steps, "createPr", () => CreatePrStepAsync(layout, session, phase10));
            await PageStepAsync(steps, "chip", () => ChipStepAsync(layout, session, phase10));
            await PageStepAsync(steps, "refresh", () => RefreshStepAsync(session, phase10));
        }

        /// <summary>Issue #2 opened by its PRs tab row's click path (the Assigned card lists it): the issue view's
        /// placeholder in the click's own call (frame 1), the frames and ms to its content, the open's requests (click
        /// until its load ended); then a comment through the page model (<c>requests.actions.issueComment</c>; the stub
        /// answers it without keeping it). UI thread.</summary>
        private async Task IssueStepAsync(RepoLayoutView layout, RepoTabSession session, PrPhase10 phase10)
        {
            var step = new PrIssueStep { Number = StubIssue };
            lock (_resultGate)
                phase10.Issue = step;
            HostingStore store = session.Hosting;
            var item = new HostedItem.Issue(StubIssue);
            layout.QaSidebar.ShowTab(SidebarTab.Prs);
            await WaitAsync(() => store.Row(item) is not null, LoadLimit, $"issue #{StubIssue} did not show in the PRs tab's lists");
            lock (_resultGate)
                step.RowListed = true;
            await QuietAsync(all: true);

            IssuePage page = session.IssueDetail;
            Histq.App.Hosting.IssueDetailView? View() => layout.QaIssueView as Histq.App.Hosting.IssueDetailView;
            Task? before = session.QaLastIssueLoad;
            OpenWatch watch = await WatchOpenAsync(
                "issue-open",
                () =>
                {
                    layout.QaSidebar.ClickHosted(item);
                    return true;
                },
                () => Equals(session.OpenHosted, item) && View() is { ShowsPlaceholder: true },
                () => Equals(session.OpenHosted, item) && View() is { ShowsPlaceholder: false }
                    && page.State is { State: LoadableState.Loaded, Value: { } detail } && detail.Issue.Number == StubIssue,
                () => page.State.State == LoadableState.Failed);
            Task? load = ReferenceEquals(session.QaLastIssueLoad, before) ? null : session.QaLastIssueLoad;
            lock (_resultGate)
            {
                step.PlaceholderAtClick = watch.PlaceholderAtClick;
                step.ContentAtClick = watch.ContentAtClick;
                step.PlaceholderFrames = watch.PlaceholderFrames;
                step.ContentFrames = watch.ContentFrames;
                step.ContentMs = watch.ContentMs;
            }

            if (page.State is { State: LoadableState.Failed })
                throw new InvalidOperationException($"issue #{StubIssue} did not load");
            if (watch.ContentFrames is null)
                throw new TimeoutException($"issue #{StubIssue} did not show within {PageLimit.TotalSeconds} s");
            if (load is null)
                throw new InvalidOperationException($"the click on issue #{StubIssue} started no load");
            await load.WaitAsync(PageLimit);
            List<Record> open = Records("issue-open");
            lock (_resultGate)
            {
                step.SettledMs = Math.Round(watch.Clock.Elapsed.TotalMilliseconds, 1);
                step.Requests = open.Count;
                step.Routes = [.. open.Select(record => record.Text)];
            }

            Step("issue-open");
            await QuietAsync(all: true);
            await PhaseAsync(
                "issueComment", () => page.IsBusy(StubIssue), () => page.ActionError,
                $"another action of issue #{StubIssue} still runs",
                wrote => page.Perform(new IssueAction.Comment(StubIssueComment), StubIssue, session.PageHost).ContinueWith(
                    _ =>
                    {
                        if (page.ActionError is null)
                            wrote();
                    },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default),
                cleanup: false, started: null);
        }

        /// <summary>
        /// Create Pull Request on the stub: the remote branch <c>origin/feature</c>'s menu (RefMenus.Ref) lists "Create
        /// Pull Request from origin/feature…" (RefMenus.PullRequestEntry's title) enabled, then its click's own call
        /// opens the form; its description filled from
        /// the template on <c>origin/main</c> (the marker line of <c>qa-data.sh pr-stub-repo</c>; only booleans in
        /// pr.json); Create pressed as its button presses it (<c>requests.actions.createPr</c>: the stub always makes
        /// #3); the new pull request open in panel 2 (content shown, its load ended). The form is closed on any exit.
        /// UI thread.
        /// </summary>
        private async Task CreatePrStepAsync(RepoLayoutView layout, RepoTabSession session, PrPhase10 phase10)
        {
            var step = new PrCreateStep();
            lock (_resultGate)
                phase10.CreatePr = step;
            if (session.Hosting.Api is not { Remote: var remote })
                throw new InvalidOperationException("the tab is not connected to the stub");
            string branch = $"{remote}/{StubHead}";
            var head = new RefMenus.MenuRef(SidebarRowKind.Remote, branch);
            var actions = new TabContextMenu.MenuActions(new Microsoft.UI.Xaml.Controls.MenuFlyout());
            // The entry's title as RefMenus words it ("Create Pull Request from origin/feature…"), then that entry
            // looked up in the branch's own menu.
            string text = RefMenus.PullRequestEntry(head, null, layout, actions).Text;
            Microsoft.UI.Xaml.Controls.MenuFlyoutItem? entry = RefMenus.Ref(SidebarRowKind.Remote, branch, layout, actions)
                .OfType<Microsoft.UI.Xaml.Controls.MenuFlyoutItem>()
                .FirstOrDefault(each => string.Equals(each.Text, text, StringComparison.Ordinal));
            lock (_resultGate)
            {
                step.EntryListed = entry is not null;
                step.EntryEnabled = entry?.IsEnabled;
            }

            if (entry is not { IsEnabled: true })
                throw new InvalidOperationException($"{branch}'s menu has no enabled Create Pull Request entry from it");
            if (Histq.App.Hosting.CreatePrDialog.QaShown is not null)
                throw new InvalidOperationException("a Create form is up already");

            Histq.App.Hosting.CreatePrDialog.QaForm? form = null;
            try
            {
                Tagged("createPrOpen", () =>
                {
                    RefMenus.QaOpenCreatePullRequest(head, null, layout);
                    return 0;
                });
                await WaitAsync(() => (form = Histq.App.Hosting.CreatePrDialog.QaShown) is { } shown && shown.Opened(),
                    PageLimit, "the Create form did not open");
                lock (_resultGate)
                    step.DialogShown = true;
                await WaitAsync(() => form!.TemplateRead(), PageLimit, "the form's template read did not end");
                string description = form!.Description();
                lock (_resultGate)
                {
                    step.TemplateRead = true;
                    step.DescriptionPrefilled = description.Length > 0;
                    step.TemplateMarker = description.Contains(TemplateMarker, StringComparison.Ordinal);
                }

                await WaitAsync(() => form.Dialog.IsPrimaryButtonEnabled, PageLimit, "Create stayed disabled");
                // The form's lists in first: the form's close cancels a read still on its way (counted as bypassed).
                await QuietAsync(all: true);
                PullRequestPage page = session.PullDetail;
                PrLoadRun? before = session.QaLastPullRun;
                var clock = Stopwatch.StartNew();
                Phase write = await PhaseAsync("createPr", () => false, () => null, "", wrote =>
                    form.Dialog.QaPressPrimary()?.ContinueWith(
                        _ =>
                        {
                            if (form.Created() is not null)
                                wrote();
                        },
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default),
                    cleanup: false, started: null);
                int? created = form.Created();
                lock (_resultGate)
                    step.Number = created;
                if (write.Ok != true || created is not { } number)
                    throw new InvalidOperationException("Create did not go through (the form stayed open with the stub's refusal)");

                var item = new HostedItem.PullRequest(number);
                Histq.App.Hosting.PrDetailView? View() => layout.QaPullView as Histq.App.Hosting.PrDetailView;
                await WaitAsync(() => Equals(session.OpenHosted, item) && View() is { ShowsPlaceholder: false }
                        && page.State is { State: LoadableState.Loaded, Value: { } detail } && detail.Pull.Number == number,
                    PageLimit, $"#{number} did not open in panel 2");
                double openMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                if (!ReferenceEquals(session.QaLastPullRun, before) && session.QaLastPullRun is { } run)
                    await run.Completed.WaitAsync(PageLimit);
                List<Record> opened = Records("createPrOpen");
                lock (_resultGate)
                {
                    step.OpenedInPanel = true;
                    step.OpenMs = openMs;
                    step.OpenRequests = opened.Count;
                    step.OpenRoutes = [.. opened.Select(record => record.Text)];
                }

                Step("createPr-opened");
            }
            finally
            {
                // Never left up: the merge's confirmation and any other dialog need the window's dialog gate.
                if (form is not null && ReferenceEquals(Histq.App.Hosting.CreatePrDialog.QaShown, form))
                    form.Dialog.Hide();
            }
        }

        /// <summary>
        /// The chip's click: panel 2 back to the graph (the open item closed), a frame that drew #1's chip on the
        /// <c>origin/feature</c> badge waited for, another row selected first, then a left press on the chip through
        /// the canvas's press path: #1 opens in the press's own call (its placeholder or content), the graph's selection
        /// unchanged by the press, its content shown and its load ended. A badge drawn cut (no chip) fails the step.
        /// UI thread.
        /// </summary>
        private async Task ChipStepAsync(RepoLayoutView layout, RepoTabSession session, PrPhase10 phase10)
        {
            var step = new PrChipStep { Number = StubNumber };
            lock (_resultGate)
                phase10.Chip = step;
            session.CloseHosted();
            GraphView graph = layout.QaGraph;
            GraphCanvas canvas = graph.Canvas;
            await WaitAsync(() => canvas.QaChipPoint(StubNumber) is not null || canvas.QaChipCut(StubNumber), PageLimit,
                $"no frame drew #{StubNumber}'s chip");
            if (canvas.QaChipPoint(StubNumber) is not { } chip)
            {
                lock (_resultGate)
                    step.Cut = true;
                throw new InvalidOperationException($"#{StubNumber}'s badge is drawn cut, without its chip: nothing to press");
            }

            lock (_resultGate)
            {
                step.Drawn = true;
                step.Cut = false;
                step.Row = chip.Row;
            }

            // Another row than the chip's selected, as a click selects it: the press must leave it so.
            long other = chip.Row == 0 ? 1 : 0;
            if (graph.ItemAt(other) is { } otherItem)
                graph.Select(otherItem);
            await Task.Delay(TimeSpan.FromMilliseconds(250));

            PullRequestPage page = session.PullDetail;
            var item = new HostedItem.PullRequest(StubNumber);
            Histq.App.Hosting.PrDetailView? View() => layout.QaPullView as Histq.App.Hosting.PrDetailView;
            long selectedBefore = canvas.SelectedRow;
            int countBefore = canvas.SelectedRows.Count;
            long selectedAfter = -2;
            int countAfter = -1;
            bool openedAtPress = false;
            bool pressed = false;
            PrLoadRun? before = session.QaLastPullRun;
            OpenWatch watch = await WatchOpenAsync(
                "chip",
                () =>
                {
                    pressed = canvas.QaPressChip(StubNumber);
                    selectedAfter = canvas.SelectedRow;
                    countAfter = canvas.SelectedRows.Count;
                    openedAtPress = Equals(session.OpenHosted, item);
                    return pressed;
                },
                () => Equals(session.OpenHosted, item) && View() is { ShowsPlaceholder: true },
                () => Equals(session.OpenHosted, item) && View() is { ShowsPlaceholder: false }
                    && page.State is { State: LoadableState.Loaded, Value: { } detail } && detail.Pull.Number == StubNumber,
                () => page.State.State == LoadableState.Failed);
            lock (_resultGate)
            {
                step.Pressed = pressed;
                step.OpenedAtPress = openedAtPress;
                step.PlaceholderAtPress = watch.PlaceholderAtClick || watch.ContentAtClick;
                step.ContentMs = watch.ContentMs;
                step.SelectedBefore = selectedBefore;
                step.SelectedAfter = selectedAfter;
                step.SelectionUnchanged = selectedBefore == selectedAfter && countBefore == countAfter
                    && selectedBefore >= 0 && selectedBefore != chip.Row;
            }

            if (!pressed)
                throw new InvalidOperationException($"the press found no chip of #{StubNumber}");
            if (watch.ContentFrames is null)
                throw new TimeoutException($"#{StubNumber} did not show within {PageLimit.TotalSeconds} s after the chip's press");
            if (!ReferenceEquals(session.QaLastPullRun, before) && session.QaLastPullRun is { } run)
                await run.Completed.WaitAsync(PageLimit);
            lock (_resultGate)
                step.Requests = Count("chip");
            Step("chip");
        }

        /// <summary>Fetch All (the tab's user operation, on the fixture's local origin) in its own flow: once it went
        /// through, the store's refresh it starts reads the open pull requests (<c>GET /repos/:x/:x/pulls</c> in that
        /// flow; the store's own watch is not counted). UI thread.</summary>
        private async Task RefreshStepAsync(RepoTabSession session, PrPhase10 phase10)
        {
            var step = new PrRefreshStep();
            lock (_resultGate)
                phase10.Refresh = step;
            var clock = Stopwatch.StartNew();
            bool ok = await Tagged("fetch", () => session.FetchAllAsync()).WaitAsync(ActionLimit);
            lock (_resultGate)
                step.FetchOk = ok;
            if (!ok)
                throw new InvalidOperationException("Fetch All did not go through");
            try
            {
                await WaitAsync(() => OpenPullReads("fetch") > 0, IdleLimit, "no open pull request read after the fetch");
            }
            finally
            {
                await QuietAsync(all: true);
                List<Record> records = Records("fetch");
                lock (_resultGate)
                {
                    step.PullsAfterFetch = OpenPullReads("fetch");
                    step.Requests = records.Count;
                    step.Routes = [.. records.Select(record => record.Text)];
                    step.Ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                }
            }

            Step("refresh");
        }

        /// <summary>The open pull requests' list reads (<c>GET /repos/:x/:x/pulls</c>, answered) in the flow
        /// <paramref name="phase"/>.</summary>
        private int OpenPullReads(string phase) =>
            Records(phase).Count(record => record.Method == "GET" && record.Route == "/repos/:x/:x/pulls"
                && record.Status is >= 200 and < 300);

        /// <summary>#1 shown in panel 2 again through its row's click (not the chip's, so the merge never depends on the
        /// chip step) unless it is open and loaded already. UI thread.</summary>
        private async Task ShowStubPullAsync(RepoLayoutView layout, RepoTabSession session, PullRequestPage page)
        {
            var item = new HostedItem.PullRequest(StubNumber);
            if (Equals(session.OpenHosted, item) && page.State is { State: LoadableState.Loaded, Value: { } shown }
                && shown.Pull.Number == StubNumber)
            {
                return;
            }

            if (Histq.App.Hosting.CreatePrDialog.QaShown is { } form)
                form.Dialog.Hide();
            layout.QaSidebar.ShowTab(SidebarTab.Prs);
            await WaitAsync(() => session.Hosting.Row(item) is not null, LoadLimit, $"#{StubNumber} did not show in the PRs tab's lists");
            PrLoadRun? before = session.QaLastPullRun;
            Tagged("reshow", () =>
            {
                layout.QaSidebar.ClickHosted(item);
                return 0;
            });
            await WaitAsync(() => page.State is { State: LoadableState.Loaded, Value: { } detail } && detail.Pull.Number == StubNumber,
                PageLimit, $"#{StubNumber} did not load again");
            if (!ReferenceEquals(session.QaLastPullRun, before) && session.QaLastPullRun is { } run)
                await run.Completed.WaitAsync(PageLimit);
        }

        /// <summary>
        /// Runs <paramref name="click"/> (true when it started an open) in the flow <paramref name="phase"/> and counts
        /// the frames until <paramref name="placeholder"/> and then <paramref name="content"/> hold (or
        /// <paramref name="failed"/>, or <see cref="PageLimit"/>), as <see cref="OpenAsync"/> does for the row's click;
        /// <c>PlaceholderAtClick</c> and <c>ContentAtClick</c> are read when the click's call returns (frame 1). UI
        /// thread.
        /// </summary>
        private static async Task<OpenWatch> WatchOpenAsync(
            string phase, Func<bool> click, Func<bool> placeholder, Func<bool> content, Func<bool> failed)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var watch = new OpenWatch();
            TimeSpan? previous = null;

            void OnRendering(object? sender, object e)
            {
                try
                {
                    if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                        return;
                    previous = args.RenderingTime;
                    watch.Frames++;
                    bool shows = content();
                    if (watch.PlaceholderFrames is null && (shows || placeholder()))
                        watch.PlaceholderFrames = watch.Frames;
                    if (watch.ContentFrames is null && shows)
                    {
                        watch.ContentFrames = watch.Frames;
                        watch.ContentMs = Math.Round(watch.Clock.Elapsed.TotalMilliseconds, 1);
                        done.TrySetResult();
                    }
                    else if (failed())
                    {
                        done.TrySetResult();
                    }
                }
                catch (Exception error)
                {
                    done.TrySetException(error);
                }
            }

            CompositionTarget.Rendering += OnRendering;
            try
            {
                watch.Clock.Start();
                bool started = Tagged(phase, click);
                watch.PlaceholderAtClick = placeholder();
                watch.ContentAtClick = content();
                if (started)
                    await Task.WhenAny(done.Task, Task.Delay(PageLimit));
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
            }

            if (done.Task.IsFaulted)
                throw done.Task.Exception!.InnerException ?? done.Task.Exception;
            return watch;
        }

        /// <summary>An open watched by <see cref="WatchOpenAsync"/>: its clock (from the click) and frame counts.</summary>
        private sealed class OpenWatch
        {
            public Stopwatch Clock { get; } = new();
            public int Frames { get; set; }
            public bool PlaceholderAtClick { get; set; }
            public bool ContentAtClick { get; set; }
            public int? PlaceholderFrames { get; set; }
            public int? ContentFrames { get; set; }
            public double? ContentMs { get; set; }
        }

        /// <summary>What a remote URL is, never the URL itself: "none", "local" (a drive path, a rooted path or
        /// <c>file://</c>), else "network" (http, ssh, git, scp-like, UNC, relative).</summary>
        internal static string OriginKind(string? url)
        {
            if (url is null)
                return "none";
            string text = url.Trim();
            if (text.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                return "local";
            if (text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] is '\\' or '/')
                return "local";
            return text.StartsWith('/') && !text.StartsWith("//", StringComparison.Ordinal) ? "local" : "network";
        }

        // The real run.

        private async Task RealAsync(RepoLayoutView layout, RepoTabSession session)
        {
            PullRequestPage page = session.PullDetail;
            IPrPageHost host = session.PageHost;
            await OpenAsync(layout, session, RealNumber);

            _step = "pick";
            PullRequestDetail detail = Detail(page, RealNumber);
            if (detail.HasPending)
                throw new InvalidOperationException("the viewer has a pending review on #2: a reply would go into it; nothing written");
            string viewer = detail.Viewer?.Login is { Length: > 0 } login
                ? login
                : throw new InvalidOperationException("the token's user is not known; nothing written");
            PrThreads threads = detail.Threads.Value
                ?? throw new InvalidOperationException("the review threads did not load; nothing written");
            if (threads.StatesFailed || threads.ResolveUnavailable is not null)
                throw new InvalidOperationException("the review threads' states did not load; nothing written");
            HostedReviewThread thread = threads.All.FirstOrDefault(each => each.State is { IsResolved: false })
                ?? throw new InvalidOperationException("no review thread of #2 is unresolved; nothing written");
            HostedReviewThreadState state = thread.State!;
            lock (_resultGate)
            {
                _result.ThreadNodeId = DisplayText.Sanitize(state.Id, 100);
                _result.ThreadViewerCanResolve = state.ViewerCanResolve;
            }

            if (!state.ViewerCanResolve)
                throw new InvalidOperationException("the viewer cannot resolve the first unresolved thread; nothing written");
            if (page.ActionError is not null || page.IsBusy(RealNumber))
                throw new InvalidOperationException("the page shows an action error or runs an action; nothing written");
            lock (_resultGate)
            {
                _page = page;
                _pageHost = host;
                _rootId = thread.Id;
                _threadState = state;
                _commentsBefore = [.. thread.Comments.Select(comment => comment.Id)];
                _viewer = viewer;
                // From here on the clean-up runs on every exit path.
                _replyAttempted = true;
                _result.Cleanup = new PrCleanup { ReplyDeleted = "pending", ThreadUnresolved = "notNeeded" };
            }

            WriteSnapshot();

            _step = "reply";
            Phase reply = await ActionAsync("reply", page, host, RealNumber, new PullRequestAction.Reply(thread.Id, ReplyBody));
            (long? replyId, string? hostKey, int matches) = FindReply();
            if (matches == 0 && reply.Ok != true)
            {
                // The write may still have gone through (an error after it reached the host): one quiet reload, then
                // look again.
                await Tagged("replyLookup", () => page.Reload(host).Completed).WaitAsync(PageLimit);
                (replyId, hostKey, matches) = FindReply();
            }

            KeepReply(replyId, hostKey, matches);
            WriteSnapshot();
            if (reply.Ok != true)
                throw new InvalidOperationException("the reply was not posted" + (matches > 0 ? " (yet a new reply of the viewer's shows)" : ""));
            if (matches != 1)
                throw new InvalidOperationException($"the posted reply shows {matches} times on the thread after its re-read");

            _step = "resolve";
            HostedReviewThreadState current = CurrentThread()?.State ?? state;
            lock (_resultGate)
            {
                _resolveAttempted = true;
                _result.Cleanup!.ThreadUnresolved = "pending";
            }

            Phase resolve = await ActionAsync("resolve", page, host, RealNumber, new PullRequestAction.Resolve(current, true));
            lock (_resultGate)
                _resolveWrote = resolve.Wrote == true;
            if (resolve.Ok != true)
                throw new InvalidOperationException("the thread was not resolved");
            if (CurrentThread()?.State?.IsResolved != true)
                throw new InvalidOperationException("the thread does not read resolved after its re-read");
        }

        /// <summary>The thread's comments now: the one comment that was not there before, by the viewer, with a host id
        /// (not a placeholder) and <see cref="ReplyBody"/> as its raw body (GitHub's <c>full+json</c> sends it; a
        /// comment without a body never matches, so it is never deleted): its id and host key, and how many
        /// matched.</summary>
        private (long? Id, string? HostKey, int Matches) FindReply()
        {
            HashSet<long>? before;
            string? viewer;
            lock (_resultGate)
                (before, viewer) = (_commentsBefore, _viewer);
            if (before is null || viewer is null || CurrentThread() is not { } thread)
                return (null, null, 0);
            List<HostedReviewComment> found =
            [
                .. thread.Comments.Where(comment => !before.Contains(comment.Id) && !PrPlaceholderID.IsPlaceholder(comment.Id)
                    && !comment.IsPending && string.Equals(comment.User?.Login, viewer, StringComparison.Ordinal)
                    && comment.Body is not null && string.Equals(comment.Body.Trim(), ReplyBody, StringComparison.Ordinal)),
            ];
            return found.Count == 1 ? (found[0].Id, found[0].HostKey, 1) : (null, null, found.Count);
        }

        private void KeepReply(long? id, string? hostKey, int matches)
        {
            lock (_resultGate)
            {
                if (matches == 1)
                {
                    _replyId = id;
                    _replyHostKey = hostKey;
                    _result.ReplyId = id;
                }
                else if (matches > 1)
                {
                    _replyAmbiguous = true;
                }
            }
        }

        /// <summary>The run's thread as the page shows it now; null when it does not show.</summary>
        private HostedReviewThread? CurrentThread()
        {
            PullRequestPage? page;
            long? root;
            lock (_resultGate)
                (page, root) = (_page, _rootId);
            if (page is null || root is not { } id || page.State.Value is not { } detail || detail.Pull.Number != RealNumber)
                return null;
            return detail.Threads.Value?.All.FirstOrDefault(thread => thread.Id == id);
        }

        /// <summary>Real writes of the main flow whose Perform has not ended (under <see cref="_resultGate"/>, marked
        /// together with the check that the clean-up has not started, so the two exclude each other).</summary>
        private int WritesInFlight
        {
            get
            {
                lock (_resultGate)
                    return _writesInFlight;
            }
        }

        /// <summary>The real mode's clean-up, once (any thread, every exit path): deletes the run's reply and unresolves
        /// the thread when the run resolved it (or may have), each outcome checked on the page's state after it.</summary>
        private Task CleanupOnceAsync()
        {
            lock (_resultGate)
                return _cleanup ??= Task.Run(CleanupAsync);
        }

        private async Task CleanupAsync()
        {
            PullRequestPage? page;
            IPrPageHost? host;
            bool replyAttempted;
            lock (_resultGate)
                (page, host, replyAttempted) = (_page, _pageHost, _replyAttempted);
            if (page is null || host is null || !replyAttempted)
                return;
            _step = "cleanup";
            try
            {
                // A real write still in flight (a watchdog's or an exception's clean-up) ends first: its reply may land
                // after it, and the lookup below must see it. No new real write starts once the clean-up has.
                try
                {
                    await WaitAsync(() => WritesInFlight == 0 && !page.IsBusy(RealNumber), ActionLimit, "a write of #2 still runs")
                        .ConfigureAwait(false);
                }
                catch (TimeoutException error)
                {
                    NoteCleanupError(error);
                }

                // Each branch on its own: a failure in one is recorded and the other is still tried.
                try
                {
                    await DeleteReplyAsync(page, host).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    NoteCleanupError(error);
                    SetCleanupIfPending(reply: "failed");
                }

                try
                {
                    await UnresolveAsync(page, host).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    NoteCleanupError(error);
                    SetCleanupIfPending(thread: "failed");
                }
            }
            finally
            {
                WriteSnapshot();
            }
        }

        /// <summary>The clean-up's reply branch: the reply looked up again when it is not known yet (a quiet reload),
        /// then deleted and checked gone from the thread. Any thread.</summary>
        private async Task DeleteReplyAsync(PullRequestPage page, IPrPageHost host)
        {
            long? replyId;
            string? hostKey, viewer;
            bool ambiguous;
            lock (_resultGate)
                (replyId, hostKey, viewer, ambiguous) = (_replyId, _replyHostKey, _viewer, _replyAmbiguous);
            if (replyId is null && !ambiguous)
            {
                // Not found yet (a step failed before it was looked for, or the write ended after): one quiet reload,
                // then look again.
                await Tagged("replyLookup", () => page.Reload(host).Completed).WaitAsync(PageLimit).ConfigureAwait(false);
                (long? found, string? key, int matches) = FindReply();
                KeepReply(found, key, matches);
                (replyId, hostKey, ambiguous) = (found, key, matches > 1);
            }

            if (replyId is not { } id)
            {
                SetCleanup(reply: ambiguous ? "ambiguous" : "notFound");
                return;
            }

            var target = new PrCommentTarget(HostedCommentKind.Review, id, hostKey, "", viewer ?? "ghost", false, true);
            Phase deleted = await ActionAsync(
                "deleteReply", page, host, RealNumber,
                new PullRequestAction.General(new PrGeneralAction.Delete(target)), cleanup: true).ConfigureAwait(false);
            bool gone = CurrentThread() is { } shown && shown.Comments.All(comment => comment.Id != id);
            SetCleanup(reply: deleted.Ok == true && gone ? "ok" : "failed");
        }

        /// <summary>The clean-up's thread branch: only when the run attempted the resolve; unresolves the thread (it was
        /// unresolved before the run) unless the resolve clearly did not happen, then checks it reads unresolved. Any
        /// thread.</summary>
        private async Task UnresolveAsync(PullRequestPage page, IPrPageHost host)
        {
            bool resolveAttempted, resolveWrote;
            HostedReviewThreadState? saved;
            lock (_resultGate)
                (resolveAttempted, resolveWrote, saved) = (_resolveAttempted, _resolveWrote, _threadState);
            if (!resolveAttempted)
                return;
            HostedReviewThreadState? state = CurrentThread()?.State;
            if (!resolveWrote && state is { IsResolved: false })
            {
                SetCleanup(thread: "notNeeded");
                return;
            }

            Phase unresolved = await ActionAsync(
                "unresolve", page, host, RealNumber, new PullRequestAction.Resolve((state ?? saved)!, false), cleanup: true)
                .ConfigureAwait(false);
            SetCleanup(thread: unresolved.Ok == true && CurrentThread()?.State?.IsResolved == false ? "ok" : "failed");
        }

        /// <summary>A clean-up failure, redacted and short: the first one, the later ones appended (at most 300
        /// characters).</summary>
        private void NoteCleanupError(Exception error)
        {
            string text = DisplayText.Sanitize(DisplayText.RedactSecrets($"{error.GetType().Name}: {error.Message}"), 200);
            lock (_resultGate)
            {
                _result.CleanupError = _result.CleanupError is null
                    ? text
                    : DisplayText.Sanitize(_result.CleanupError + "; " + text, 300);
            }
        }

        /// <summary>A clean-up branch that threw: its outcome "failed" unless it got one already.</summary>
        private void SetCleanupIfPending(string? reply = null, string? thread = null)
        {
            lock (_resultGate)
            {
                if (_result.Cleanup is not { } cleanup)
                    return;
                if (reply is not null && cleanup.ReplyDeleted == "pending")
                    cleanup.ReplyDeleted = reply;
                if (thread is not null && cleanup.ThreadUnresolved == "pending")
                    cleanup.ThreadUnresolved = thread;
            }
        }

        private void SetCleanup(string? reply = null, string? thread = null)
        {
            lock (_resultGate)
            {
                _result.Cleanup ??= new PrCleanup();
                if (reply is not null)
                    _result.Cleanup.ReplyDeleted = reply;
                if (thread is not null)
                    _result.Cleanup.ThreadUnresolved = thread;
            }
        }

        // The open and the actions.

        /// <summary>
        /// Clicks pull request <paramref name="number"/>'s PRs tab row through its click path once the tab is
        /// connected, the row listed and the tab's other requests quiet, and counts the frames until the view shows its
        /// placeholder and its Conversation; then waits until the page settled. Throws when the page fails or does not
        /// come. UI thread.
        /// </summary>
        private async Task OpenAsync(RepoLayoutView layout, RepoTabSession session, int number)
        {
            _step = "row";
            HostingStore store = session.Hosting;
            var item = new HostedItem.PullRequest(number);
            await WaitAsync(() => store.Connection is HostingConnection.Connected, LoadLimit, "the tab did not connect to its code host");
            // The PRs tab shown restarts the store's watch, which cancels its loads in flight (the stub's ledger counts
            // a load cancelled before it reached the stub as bypassed): quiet first.
            await QuietAsync();
            layout.QaSidebar.ShowTab(SidebarTab.Prs);
            await WaitAsync(() => store.Row(item) is not null, LoadLimit, $"#{number} did not show in the PRs tab's lists");
            Step("row");
            // The tab's own reads (lists, checks) quiet down first; they are never counted either way.
            await QuietAsync();

            _step = "open";
            PullRequestPage page = session.PullDetail;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TimeSpan? previous = null;
            int frames = 0;
            int? placeholder = null;
            int? content = null;
            double? contentMs = null;
            int? atContent = null;
            var clock = new Stopwatch();

            Histq.App.Hosting.PrDetailView? View() => layout.QaPullView as Histq.App.Hosting.PrDetailView;

            bool ShowsContent() =>
                Equals(session.OpenHosted, item) && View() is { ShowsPlaceholder: false }
                && page.State is { State: LoadableState.Loaded, Value: { } detail } && detail.Pull.Number == number
                && page.Tab == PrTab.Conversation;

            void OnRendering(object? sender, object e)
            {
                try
                {
                    if (e is not RenderingEventArgs args || args.RenderingTime == previous)
                        return;
                    previous = args.RenderingTime;
                    frames++;
                    bool shows = ShowsContent();
                    if (placeholder is null && (shows || View() is { ShowsPlaceholder: true }))
                        placeholder = frames;
                    if (content is null && shows)
                    {
                        content = frames;
                        contentMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                        atContent = Count("open");
                        done.TrySetResult();
                    }
                    else if (page.State.State == LoadableState.Failed)
                    {
                        done.TrySetResult();
                    }
                }
                catch (Exception error)
                {
                    done.TrySetException(error);
                }
            }

            bool atClick, contentAtClick;
            double placeholderMs;
            PrLoadRun? before = session.QaLastPullRun;
            PrLoadRun? run;
            CompositionTarget.Rendering += OnRendering;
            try
            {
                clock.Start();
                _ = Tagged("open", () =>
                {
                    layout.QaSidebar.ClickHosted(item);
                    return 0;
                });
                placeholderMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
                // The load the click started (a leave prompt or a disposed tab starts none).
                run = ReferenceEquals(session.QaLastPullRun, before) ? null : session.QaLastPullRun;
                // The view is made inside the click (the first pull request opened).
                atClick = Equals(session.OpenHosted, item) && View() is { ShowsPlaceholder: true };
                contentAtClick = ShowsContent();
                await Task.WhenAny(done.Task, Task.Delay(PageLimit));
            }
            finally
            {
                CompositionTarget.Rendering -= OnRendering;
            }

            if (done.Task.IsFaulted)
                throw done.Task.Exception!.InnerException ?? done.Task.Exception;
            lock (_resultGate)
            {
                _result.Timing = new PrTiming
                {
                    PlaceholderAtClick = atClick,
                    ContentAtClick = contentAtClick,
                    PlaceholderMs = placeholderMs,
                    PlaceholderFrames = placeholder,
                    ContentFrames = content,
                    ContentMs = contentMs,
                    Frames = frames,
                };
                _result.Requests.AtFirstContent = atContent;
            }

            if (page.State is { State: LoadableState.Failed } failed)
                throw new InvalidOperationException($"#{number} did not load: {failed.Message}");
            if (content is null)
                throw new TimeoutException($"the Conversation of #{number} did not show within {PageLimit.TotalSeconds} s");
            Step("content");

            // Settled: the click's own load ended (every part and the mergeability re-poll in; Completed never
            // faults). No tail wait: every request of the open is in by then, and the slots' rebuild that follows makes
            // no hosting request (avatars are initials until phase 18).
            _step = "settle";
            if (run is null)
                throw new InvalidOperationException($"the click on #{number} started no load");
            await run.Completed.WaitAsync(PageLimit);
            lock (_resultGate)
                _result.Timing.SettledMs = Math.Round(clock.Elapsed.TotalMilliseconds, 1);
            Step("settled");
            _ = Detail(page, number);
        }

        /// <summary>Waits until no hosting request outside the run's flows (with <paramref name="all"/>: no hosting
        /// request at all, the run's own list refreshes included) ended for <see cref="Quiet"/> (at most
        /// <see cref="IdleLimit"/>, then goes on: they are not counted anyway).</summary>
        private async Task QuietAsync(bool all = false)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < IdleLimit)
            {
                long last = all ? Interlocked.Read(ref _lastAnyMs) : Interlocked.Read(ref _lastUntaggedMs);
                if (_sinceStart.ElapsedMilliseconds - last >= Quiet.TotalMilliseconds)
                    return;
                await Task.Delay(Poll);
            }
        }

        /// <summary>
        /// Runs <paramref name="action"/> through the page model (its write, then its re-read) in the flow
        /// <paramref name="phase"/>, after any action of the pull request ended; records the phase: whether the write
        /// went through (Perform's success callback), the action error the page shows (redacted), the requests, the
        /// write's route and the re-reads after it. Never throws for the action's own failure (see <see cref="Phase.Ok"/>).
        /// </summary>
        /// <param name="started">Runs right after Perform returned (its optimistic change made), before the write's
        /// answer.</param>
        private Task<Phase> ActionAsync(
            string phase, PullRequestPage page, IPrPageHost host, int number, PullRequestAction action, bool cleanup = false,
            Action? started = null) =>
            PhaseAsync(phase, page, number, wrote => page.Perform(action, number, host, wrote), cleanup, started);

        /// <summary>
        /// <see cref="ActionAsync"/> with its own start: <paramref name="start"/> gets the success callback to hand to
        /// the Perform it makes (a view's click path, as the merge box's) and returns its task, or null when it started
        /// none (recorded as not started, not ok).
        /// </summary>
        private Task<Phase> PhaseAsync(
            string phase, PullRequestPage page, int number, Func<Action, Task?> start, bool cleanup = false,
            Action? started = null) =>
            PhaseAsync(phase, () => page.IsBusy(number), () => page.ActionError, $"another action of #{number} still runs",
                start, cleanup, started);

        /// <summary><see cref="PhaseAsync(string, PullRequestPage, int, Func{Action, Task?}, bool, Action?)"/> for any
        /// page model: <paramref name="busy"/> (waited for first, <paramref name="busyWhat"/> when it does not end) and
        /// <paramref name="actionError"/> (read after the run) are its own.</summary>
        private async Task<Phase> PhaseAsync(
            string phase, Func<bool> busy, Func<string?> actionError, string busyWhat, Func<Action, Task?> start,
            bool cleanup, Action? started)
        {
            // A write of the main flow never starts once the clean-up has (a watchdog's or an unhandled exception's), and
            // one that starts is marked in flight under the same lock: the clean-up waits for it to end before it looks
            // for the reply.
            if (!cleanup)
            {
                lock (_resultGate)
                {
                    if (_cleanup is not null)
                        throw new OperationCanceledException($"{phase}: the clean-up has started");
                    _writesInFlight++;
                }
            }

            var wrote = new System.Runtime.CompilerServices.StrongBox<int>(0);
            var clock = new Stopwatch();
            Task? run;
            try
            {
                await WaitAsync(() => !busy(), ActionLimit, $"{phase}: {busyWhat}");
                clock.Start();
                run = Tagged(phase, () => start(() => Volatile.Write(ref wrote.Value, 1)));
            }
            catch
            {
                if (!cleanup)
                    EndWrite();
                throw;
            }

            if (run is null)
            {
                if (!cleanup)
                    EndWrite();
                var none = new Phase { Ok = false, Wrote = false, Error = "not started" };
                lock (_resultGate)
                    (cleanup ? _result.Requests.Cleanup : _result.Requests.Actions)[phase] = none;
                Step(phase);
                return none;
            }

            started?.Invoke();
            if (!cleanup)
                _ = run.ContinueWith(_ => EndWrite(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            bool timedOut = false;
            try
            {
                await run.WaitAsync(ActionLimit);
            }
            catch (TimeoutException)
            {
                timedOut = true;
            }

            string? error = actionError();
            List<Record> records = Records(phase);
            int write = records.FindIndex(record => record.Method != "GET");
            var result = new Phase
            {
                Wrote = Volatile.Read(ref wrote.Value) == 1,
                Total = records.Count,
                WriteRoute = write >= 0 ? records[write].Text : null,
                WriteStatus = write >= 0 ? records[write].Status : null,
                Rereads = write >= 0 ? records.Count - write - 1 : null,
                Routes = [.. records.Select(record => record.Text)],
                Error = error is null ? (timedOut ? $"not done within {ActionLimit.TotalSeconds} s" : null)
                    : DisplayText.Sanitize(DisplayText.RedactSecrets(error), 300),
                Ms = Math.Round(clock.Elapsed.TotalMilliseconds, 1),
            };
            result.Ok = result.Wrote == true && error is null && !timedOut;
            lock (_resultGate)
                (cleanup ? _result.Requests.Cleanup : _result.Requests.Actions)[phase] = result;
            Step(phase);
            return result;
        }

        private void EndWrite()
        {
            lock (_resultGate)
                _writesInFlight--;
        }

        /// <summary>Starts <paramref name="start"/> in the flow <paramref name="phase"/>: every request it starts (also
        /// on the tasks it starts) is the phase's; the caller's flow is left as it was.</summary>
        private static T Tagged<T>(string phase, Func<T> start)
        {
            string? saved = s_phase.Value;
            s_phase.Value = phase;
            try
            {
                return start();
            }
            finally
            {
                s_phase.Value = saved;
            }
        }

        /// <summary>The detail of <paramref name="number"/> as the page shows it; throws when it is not loaded.</summary>
        private static PullRequestDetail Detail(PullRequestPage page, int number) =>
            page.State is { State: LoadableState.Loaded, Value: { } detail } && detail.Pull.Number == number
                ? detail
                : throw new InvalidOperationException($"#{number} is not loaded ({page.State.State})");

        /// <summary>The front window's shown repo layout once it has one (its graph not needed: the demo repo has no
        /// commit); throws when none came.</summary>
        private static async Task<RepoLayoutView> LayoutAsync(WindowManager windows)
        {
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < LoadLimit)
            {
                if (windows.Windows.Count > 0 && windows.Windows[0] is { } window
                    && window.QaContentHost.QaShownLayout(window.Tabs) is { } layout)
                {
                    return layout;
                }

                await Task.Delay(Poll);
            }

            throw new TimeoutException($"no repo tab was shown within {LoadLimit.TotalMinutes} minutes (open one with -HistqOpen <dir>)");
        }

        /// <summary>The WebView2 pages in the pull request view's tree now (parked ones left out): their counters
        /// summed (requests seen, documents served, requests denied with a local 403: none leaves the process). UI
        /// thread.</summary>
        private void RecordWebView(RepoLayoutView layout)
        {
            if (layout.QaPullView is not Histq.App.Hosting.PrDetailView view)
                return;
            var pages = new List<Histq.App.Hosting.HostedHtmlView>();
            var pending = new Stack<DependencyObject>([view.Element]);
            while (pending.Count > 0)
            {
                DependencyObject node = pending.Pop();
                if (node is Histq.App.Hosting.HostedHtmlView page)
                    pages.Add(page);
                for (int index = VisualTreeHelper.GetChildrenCount(node) - 1; index >= 0; index--)
                    pending.Push(VisualTreeHelper.GetChild(node, index));
            }

            lock (_resultGate)
            {
                _result.WebView = new PrWebView
                {
                    Pages = pages.Count,
                    RequestsSeen = pages.Sum(page => page.Counters.RequestsSeen),
                    DocumentsServed = pages.Sum(page => page.Counters.DocumentsServed),
                    RequestsDenied = pages.Sum(page => page.Counters.RequestsDenied),
                    LinksHandedOff = pages.Sum(page => page.Counters.LinksHandedOff),
                };
            }
        }

        // The request ledger.

        /// <summary>HostingHttp.RequestObserver (any thread, once per load as it ends): the host counted; a load in one
        /// of the run's flows kept as method, route template and status. Never a header, a body or a query.</summary>
        private void Observe(string method, Uri url, int status)
        {
            try
            {
                string? phase = s_phase.Value;
                string host = url.Host.ToLowerInvariant();
                lock (_recordsGate)
                {
                    _observed++;
                    _hosts[host] = _hosts.GetValueOrDefault(host) + 1;
                    if (phase is not null)
                        _records.Add(new Record(phase, method, Template(url), status));
                }

                if (phase is null)
                    Interlocked.Exchange(ref _lastUntaggedMs, _sinceStart.ElapsedMilliseconds);
                Interlocked.Exchange(ref _lastAnyMs, _sinceStart.ElapsedMilliseconds);
            }
            catch (Exception error)
            {
                Trace.WriteLine($"Histq: {Flag} observer: {error.GetType().Name}");
            }
        }

        /// <summary>The URL's path with the repository's owner and name, numbers, hashes and branch or user names as
        /// <c>:x</c> (as the Mac's PROpenRequestTests name routes); no query, no host.</summary>
        internal static string Template(Uri url)
        {
            string[] parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int index = 0; index < parts.Length; index++)
            {
                string part = parts[index];
                string? before = index > 0 ? parts[index - 1] : null;
                bool named = (parts[0] == "repos" && index is 1 or 2)
                    || before is "heads" or "tags" or "users" or "orgs"
                    || part.All(char.IsAsciiDigit)
                    || (part.Length is 40 or 64 && part.All(char.IsAsciiHexDigit))
                    || !part.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
                if (named)
                    parts[index] = ":x";
            }

            return "/" + string.Join("/", parts);
        }

        private List<Record> Records(string phase)
        {
            lock (_recordsGate)
                return [.. _records.Where(record => record.Phase == phase)];
        }

        private int Count(string phase)
        {
            lock (_recordsGate)
                return _records.Count(record => record.Phase == phase);
        }

        // The result.

        private void Step(string id)
        {
            lock (_resultGate)
                _result.Steps.Add(new PrStep { Id = id, Ms = Math.Round(_clock.Elapsed.TotalMilliseconds, 1) });
        }

        private List<string> FailedChecks()
        {
            lock (_resultGate)
            {
                var failed = new List<string>();
                void Need(bool ok, string name)
                {
                    if (!ok)
                        failed.Add(name);
                }

                PrRequests requests = _result.Requests;
                Need(_result.Timing.PlaceholderAtClick == true, "placeholderAtClick");
                Need(_result.Timing.ContentMs is not null, "contentMs");
                Need(_result.BrowserLaunched == 0, "browserLaunched");
                if (IsReal)
                {
                    Need(requests.PerOpen is >= 10 and <= 17, "perOpen");
                    foreach (string phase in new[] { "reply", "resolve" })
                    {
                        Need(requests.Actions.GetValueOrDefault(phase) is { Ok: true, Rereads: >= 2 and <= 4 }, phase);
                    }

                    Need(_result.Cleanup is { ReplyDeleted: "ok", ThreadUnresolved: "ok" }, "cleanup");
                    Need(_result.ReplyId is not null && _result.ThreadNodeId is not null, "ids");
                    Need(requests.Hosts.Keys.All(host => host is "api.github.com" or "github.com"), "hosts");
                }
                else if (IsGitLab)
                {
                    // No first-content gate: the 1372 ms one is GitHub's (the Mac's pr-open 686 ms x 2); GitLab's is
                    // recorded only. Its open and re-read counts are the derived ones (see GitLabPerOpen); the open's
                    // only at delay 300 (without a delay the shared merge request and approvals reads are not joined).
                    if (_result.StubDelayMs == 300 && _result.StubPartDelays == false)
                        Need(requests.PerOpen == GitLabPerOpen, $"perOpen {GitLabPerOpen}");
                    foreach ((string phase, int rereads) in GitLabRereads)
                    {
                        Need(requests.Actions.GetValueOrDefault(phase) is { Ok: true } done && done.Rereads == rereads,
                            $"{phase} rereads {rereads}");
                    }

                    Need(requests.NonStub == 0 && requests.Bypassed == 0 && requests.Refused == 0
                        && requests.ForeignToken == 0, "nonStubRequests");
                    Need(requests.Hosts.Keys.All(host => host == GitLabStub.Repository.Host), "hosts");

                    // GitLab's page steps (task 12.3).
                    PrPageSteps? steps = _result.PageSteps;
                    PrGitLabSteps? gitLab = _result.GitLab;
                    Need(steps is not null && steps.OriginKind != "network", "pageSteps.originKind");
                    foreach ((_, string name) in PageTabs)
                    {
                        Need(steps?.Tabs.FirstOrDefault(each => each.Tab == name) is { AtClick: true }, $"tab {name} at click");
                    }

                    foreach (string phase in GitLabWrites)
                    {
                        Need(requests.Actions.GetValueOrDefault(phase) is { Ok: true, WriteStatus: >= 200 and < 300 }, phase);
                    }

                    Need(gitLab is { ApproveOffered: true }, "approve offered");
                    Need(gitLab is { AwardKept: true }, "award kept");
                    Need(gitLab is { ThreadKept: true }, "startThread kept");
                    Need(gitLab is { SortPressed: true, SortAtClick: true, SortRestored: true, SortRequests: 0 }, "activity sort");
                    Need(steps?.Merge is { Started: true, MergedBoxShown: true, MethodShown: "squash" }, "merge shown");
                    Need(steps is { NotRun.Count: 0 }, "pageSteps.notRun");
                }
                else if (IsBitbucket)
                {
                    // Bitbucket's stub runs (task 14.3): the derived counts (see BitbucketCloudPerOpen); no first-content
                    // gate (1372 ms is GitHub's), recorded only; the open's count only at delay 300.
                    bool dataCenter = IsBitbucketDC;
                    int perOpen = dataCenter ? BitbucketDCPerOpen : BitbucketCloudPerOpen;
                    if (_result.StubDelayMs == 300 && _result.StubPartDelays == false)
                        Need(requests.PerOpen == perOpen, $"perOpen {perOpen}");
                    foreach ((string phase, int rereads) in dataCenter ? BitbucketDCRereads : BitbucketCloudRereads)
                    {
                        Need(requests.Actions.GetValueOrDefault(phase) is { Ok: true } done && done.Rereads == rereads,
                            $"{phase} rereads {rereads}");
                    }

                    Need(requests.NonStub == 0 && requests.Bypassed == 0 && requests.Refused == 0
                        && requests.ForeignToken == 0, "nonStubRequests");
                    string stubHost = GitHubStub.KindHost ?? "";
                    Need(requests.Hosts.Count > 0 && requests.Hosts.Keys.All(host => host == stubHost), "hosts");

                    // Bitbucket's page steps.
                    PrPageSteps? steps = _result.PageSteps;
                    PrBitbucketSteps? bitbucket = _result.Bitbucket;
                    Need(steps is not null && steps.OriginKind != "network", "pageSteps.originKind");
                    foreach ((_, string name) in BitbucketTabs)
                    {
                        Need(steps?.Tabs.FirstOrDefault(each => each.Tab == name) is { AtClick: true }, $"tab {name} at click");
                    }

                    foreach (string phase in dataCenter ? [.. BitbucketWrites, "reopen"] : BitbucketWrites)
                    {
                        Need(requests.Actions.GetValueOrDefault(phase) is { Ok: true, WriteStatus: >= 200 and < 300 }, phase);
                    }

                    Need(bitbucket is { ApproveOffered: true }, "approve offered");
                    Need(bitbucket is { TaskKept: true, TaskResolvedKept: true, TaskDeletedGone: true }, "tasks kept");
                    Need(steps?.Merge is { Started: true, MergedBoxShown: true, MethodShown: "squash" }, "merge shown");
                    Need(steps?.Merge is { CloseSourceShown: true, CloseSourceSent: true }, "merge closes the source branch");
                    Need(steps is { NotRun.Count: 0 }, "pageSteps.notRun");
                }
                else
                {
                    if (_result.StubDelayMs == 300 && _result.StubPartDelays == false)
                        Need(_result.Timing.ContentMs <= ContentLimitMs, "contentMs<=1372");
                    foreach ((string phase, int rereads) in new[] { ("reply", 3), ("resolve", 4), ("react", 2) })
                    {
                        Need(requests.Actions.GetValueOrDefault(phase) is { Ok: true } done && done.Rereads == rereads,
                            $"{phase} rereads {rereads}");
                    }

                    Need(requests.NonStub == 0 && requests.Bypassed == 0 && requests.Refused == 0
                        && requests.ForeignToken == 0, "nonStubRequests");

                    // The page steps (task 9.5).
                    PrPageSteps? steps = _result.PageSteps;
                    Need(steps is not null && steps.OriginKind != "network", "pageSteps.originKind");
                    foreach ((_, string name) in PageTabs)
                    {
                        Need(steps?.Tabs.FirstOrDefault(each => each.Tab == name) is { AtClick: true }, $"tab {name} at click");
                    }

                    foreach (string phase in PageWrites)
                    {
                        Need(requests.Actions.GetValueOrDefault(phase) is { Ok: true, WriteStatus: >= 200 and < 300 }, phase);
                    }

                    Need(steps?.Inline is { ComposerAtClick: true, OptimisticThread: true, OptimisticCard: true }, "inline shown");
                    Need(steps?.Merge is { Started: true, MergedBoxShown: true, MethodShown: "squash" }, "merge shown");

                    // The phase-10 steps (task 10.6).
                    PrPhase10? phase10 = _result.Phase10;
                    Need(phase10?.Issue is { PlaceholderAtClick: true, ContentMs: not null }, "issue open");
                    Need(phase10?.CreatePr is { EntryEnabled: true, TemplateMarker: true, OpenedInPanel: true }, "createPr shown");
                    Need(phase10?.Chip is { OpenedAtPress: true, SelectionUnchanged: true, ContentMs: not null }, "chip opens");
                    Need(phase10?.Refresh is { FetchOk: true, PullsAfterFetch: > 0 }, "refresh after fetch");
                    foreach (string phase in Phase10Writes)
                    {
                        Need(requests.Actions.GetValueOrDefault(phase) is { Ok: true, WriteStatus: >= 200 and < 300 }, phase);
                    }
                }

                return failed;
            }
        }

        /// <summary>The request counts as they are now.</summary>
        private void RecordCounts()
        {
            Dictionary<string, List<Record>> byPhase;
            SortedDictionary<string, int> hosts;
            int observed;
            lock (_recordsGate)
            {
                byPhase = _records.GroupBy(record => record.Phase).ToDictionary(group => group.Key, group => group.ToList());
                hosts = new SortedDictionary<string, int>(_hosts, StringComparer.Ordinal);
                observed = _observed;
            }

            lock (_resultGate)
            {
                PrRequests requests = _result.Requests;
                List<Record> open = byPhase.GetValueOrDefault("open") ?? [];
                requests.PerOpen = _result.Timing.ContentFrames is null && open.Count == 0 ? null : open.Count;
                requests.OpenRoutes = [.. open.Select(record => record.Text)];
                requests.ReplyLookup = byPhase.GetValueOrDefault("replyLookup")?.Count;
                requests.Probe = byPhase.Values.Sum(list => list.Count);
                requests.Observed = observed;
                requests.Hosts = hosts;
                if (GitHubStub.IsEnabled)
                {
                    requests.Answered = GitHubStub.Ledger.Answered;
                    requests.NotFound = GitHubStub.Ledger.NotFound;
                    requests.Refused = GitHubStub.Ledger.Refused;
                    requests.Bypassed = GitHubStub.Ledger.Bypassed;
                    requests.NonStub = GitHubStub.Ledger.NonStub;
                    requests.ForeignToken = GitHubStub.Ledger.ForeignToken;
                }

                _result.BrowserRecorded = [.. Support.BrowserLaunch.Recorded.Select(url => DisplayText.Sanitize(url, 200))];
                _result.BrowserLaunched = Support.BrowserLaunch.Launched;
            }
        }

        /// <summary>A refusal: written (no request was made by the run; the tab's own reads are in
        /// <c>requests.observed</c>) and exit 2. Off the UI thread.</summary>
        private void Refuse(string reason)
        {
            lock (_resultGate)
                _result.Refused = true;
            Finish(reason, 2);
        }

        /// <summary>pr.json as it stands, the run still going (<c>ok</c> false, <c>error</c> "running"), so the ids
        /// are on disk before the next write. Any thread; never throws.</summary>
        private void WriteSnapshot()
        {
            if (Volatile.Read(ref _finished) == 1)
                return;
            RecordCounts();
            Write("running: " + _step, null);
        }

        /// <summary>Real mode's clean-up first (bounded, when the run may have written), then pr.json, then exits with
        /// <paramref name="code"/>; once. Any thread (on the UI thread it blocks it while the clean-up runs on the
        /// pool).</summary>
        private void Finish(string? error, int code)
        {
            if (Interlocked.Exchange(ref _finished, 1) == 1)
                return;
            if (IsReal)
            {
                try
                {
                    if (!CleanupOnceAsync().Wait(CleanupLimit))
                        error ??= $"cleanup: not done within {CleanupLimit.TotalSeconds} s";
                }
                catch (Exception failure)
                {
                    error ??= $"cleanup: {failure.GetType().Name}";
                }
            }

            try
            {
                if (Volatile.Read(ref _countsFinal) == 0)
                    RecordCounts();
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Flag} counts not read: {failure.GetType().Name}");
            }

            Write(error, code);
            Environment.Exit(code);
        }

        /// <summary>Writes pr.json: <paramref name="code"/> null is a snapshot (not ok, the run going on). Never
        /// throws.</summary>
        private void Write(string? error, int? code)
        {
            try
            {
                lock (_resultGate)
                {
                    // Never a token: the error is redacted, and the stub's fake token is cut out too.
                    _result.Error = error is null
                        ? null
                        : DisplayText.Sanitize(DisplayText.RedactSecrets(error), 500)
                            .Replace(GitHubStub.Token, "<token>", StringComparison.Ordinal);
                    _result.Ok = code == 0 && error is null;
                    _result.Exit = code;
                    Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                    string temp = _file + ".partial";
                    File.WriteAllText(temp, JsonSerializer.Serialize(_result, QaFlags.JsonOptions));
                    File.Move(temp, _file, overwrite: true);
                }
            }
            catch (Exception failure)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }
        }

        /// <summary>Waits until <paramref name="done"/> (read on the caller's thread), polling; throws
        /// <see cref="TimeoutException"/> with <paramref name="what"/> after <paramref name="limit"/>.</summary>
        private static async Task WaitAsync(Func<bool> done, TimeSpan limit, string what)
        {
            var clock = Stopwatch.StartNew();
            while (!done())
            {
                if (clock.Elapsed >= limit)
                    throw new TimeoutException($"{what} within {limit.TotalSeconds} s");
                await Task.Delay(Poll);
            }
        }

        /// <summary>One hosting request of a run's flow: its phase, method, route template and status.</summary>
        private sealed record Record(string Phase, string Method, string Route, int Status)
        {
            public string Text => $"{Method} {Route} {Status.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        }

        /// <summary>pr.json: ids, booleans, counts, routes and timings; never a token, a header or a comment's
        /// text.</summary>
        private sealed class PrResult
        {
            public bool Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string Mode { get; set; } = string.Empty;
            public string Host { get; set; } = "github";
            public int? Number { get; set; }
            public bool Refused { get; set; }
            public string? FailedStep { get; set; }
            public int? StubDelayMs { get; set; }
            public bool? StubPartDelays { get; set; }
            public PrTiming Timing { get; set; } = new();
            public PrRequests Requests { get; set; } = new();
            public string? ThreadNodeId { get; set; }
            public bool? ThreadViewerCanResolve { get; set; }
            public long? ReplyId { get; set; }
            public PrCleanup? Cleanup { get; set; }
            public string? CleanupError { get; set; }
            public PrWebView? WebView { get; set; }
            public PrPageSteps? PageSteps { get; set; }
            public PrPhase10? Phase10 { get; set; }
            public PrGitLabSteps? GitLab { get; set; }
            public PrBitbucketSteps? Bitbucket { get; set; }
            public List<string> BrowserRecorded { get; set; } = [];
            public int BrowserLaunched { get; set; }
            public List<PrStep> Steps { get; set; } = [];
        }

        private sealed class PrTiming
        {
            public bool? PlaceholderAtClick { get; set; }
            public bool? ContentAtClick { get; set; }
            public double? PlaceholderMs { get; set; }
            public int? PlaceholderFrames { get; set; }
            public int? ContentFrames { get; set; }
            public double? ContentMs { get; set; }
            public double? SettledMs { get; set; }
            public int? Frames { get; set; }
        }

        private sealed class PrRequests
        {
            public int? PerOpen { get; set; }
            public int? AtFirstContent { get; set; }
            public List<string> OpenRoutes { get; set; } = [];
            public SortedDictionary<string, Phase> Actions { get; set; } = new(StringComparer.Ordinal);
            public SortedDictionary<string, Phase> Cleanup { get; set; } = new(StringComparer.Ordinal);
            public int? ReplyLookup { get; set; }
            public int Probe { get; set; }
            public int Observed { get; set; }
            public SortedDictionary<string, int> Hosts { get; set; } = new(StringComparer.Ordinal);
            public int? Answered { get; set; }
            public int? NotFound { get; set; }
            public int? Refused { get; set; }
            public int? Bypassed { get; set; }
            public int? NonStub { get; set; }
            public int? ForeignToken { get; set; }
        }

        private sealed class Phase
        {
            public bool? Ok { get; set; }
            public bool? Wrote { get; set; }
            public int Total { get; set; }
            public string? WriteRoute { get; set; }
            public int? WriteStatus { get; set; }
            public int? Rereads { get; set; }
            public List<string> Routes { get; set; } = [];
            public string? Error { get; set; }
            public double? Ms { get; set; }
        }

        /// <summary>The stub run's page steps (task 9.5); the writes themselves are in <c>requests.actions</c>.</summary>
        private sealed class PrPageSteps
        {
            /// <summary>"none", "local" or "network": what the repo's origin is (never its URL).</summary>
            public string OriginKind { get; set; } = "none";
            public List<PrTabStep> Tabs { get; set; } = [];
            public PrInlineStep? Inline { get; set; }
            public PrMergeStep? Merge { get; set; }

            /// <summary>The steps that could not run, with why.</summary>
            public SortedDictionary<string, string> NotRun { get; set; } = new(StringComparer.Ordinal);
        }

        private sealed class PrTabStep
        {
            public string Tab { get; set; } = string.Empty;
            public bool AtClick { get; set; }
            public double Ms { get; set; }
            public bool? PartLoaded { get; set; }
            public int Requests { get; set; }
        }

        private sealed class PrInlineStep
        {
            public bool? ComposerAtClick { get; set; }
            public bool? OptimisticThread { get; set; }
            public bool? OptimisticCard { get; set; }
            public bool? KeptAfterReload { get; set; }
        }

        private sealed class PrMergeStep
        {
            public string Method { get; set; } = string.Empty;
            public string? MethodShown { get; set; }
            public bool? Started { get; set; }
            public bool? MergedBoxShown { get; set; }
            public bool? AfterSuccess { get; set; }

            /// <summary>Bitbucket (task 14.3): the Close source branch checkbox showed ticked after its QA click (null:
            /// it did not show).</summary>
            public bool? CloseSourceShown { get; set; }

            /// <summary>Bitbucket: the merge took the source branch with it (Cloud's close_source_branch true as the
            /// stub received it, Data Center's branch delete after the merge answered).</summary>
            public bool? CloseSourceSent { get; set; }
        }

        /// <summary>The stub run's Bitbucket page steps (task 14.3); their writes are in <c>requests.actions</c>
        /// (<c>approve</c>, <c>requestChanges</c>, <c>taskCreate</c>, <c>taskResolve</c>, <c>taskDelete</c>,
        /// <c>decline</c>, Data Center's <c>reopen</c>, <c>merge</c>), a step that failed in
        /// <c>pageSteps.notRun</c>.</summary>
        private sealed class PrBitbucketSteps
        {
            /// <summary>The header offered Approve: its buttons shown, #1 open and not approved by the token's user.</summary>
            public bool? ApproveOffered { get; set; }

            /// <summary>The new task shows after its create's re-read (the stub keeps it).</summary>
            public bool? TaskKept { get; set; }

            /// <summary>The task reads resolved after its resolve's re-read.</summary>
            public bool? TaskResolvedKept { get; set; }

            /// <summary>The task is gone after its delete's re-read.</summary>
            public bool? TaskDeletedGone { get; set; }
        }

        /// <summary>The stub run's GitLab page steps (task 12.3); their writes are in <c>requests.actions</c>
        /// (<c>approve</c>, <c>unapprove</c>, <c>award</c>, <c>startThread</c>, <c>merge</c>), a step that failed in
        /// <c>pageSteps.notRun</c>.</summary>
        private sealed class PrGitLabSteps
        {
            /// <summary>The approval box would offer Approve (open, not approved by the token's user, may approve).</summary>
            public bool? ApproveOffered { get; set; }
            public string? AwardKind { get; set; }
            public bool? AwardAdded { get; set; }

            /// <summary>The award reads as toggled after the action's re-read (the stub keeps it).</summary>
            public bool? AwardKept { get; set; }

            /// <summary>The new thread shows after the action's re-read (the stub keeps it).</summary>
            public bool? ThreadKept { get; set; }
            public bool? SortPressed { get; set; }

            /// <summary>The new order in the sort button and the page model when the click's call returned.</summary>
            public bool? SortAtClick { get; set; }
            public double? SortMs { get; set; }
            public bool? SortRestored { get; set; }

            /// <summary>Hosting requests the two presses made (none: the sort is the page's own).</summary>
            public int? SortRequests { get; set; }
        }

        /// <summary>The stub run's phase-10 steps (task 10.6); their writes are in <c>requests.actions</c>
        /// (<c>issueComment</c>, <c>createPr</c>), a step that failed in <c>pageSteps.notRun</c>.</summary>
        private sealed class PrPhase10
        {
            public PrIssueStep? Issue { get; set; }
            public PrCreateStep? CreatePr { get; set; }
            public PrChipStep? Chip { get; set; }
            public PrRefreshStep? Refresh { get; set; }
        }

        private sealed class PrIssueStep
        {
            public int Number { get; set; }
            public bool? RowListed { get; set; }
            public bool? PlaceholderAtClick { get; set; }
            public bool? ContentAtClick { get; set; }
            public int? PlaceholderFrames { get; set; }
            public int? ContentFrames { get; set; }
            public double? ContentMs { get; set; }
            public double? SettledMs { get; set; }

            /// <summary>The open's requests: from the click until its load ended.</summary>
            public int? Requests { get; set; }
            public List<string> Routes { get; set; } = [];
        }

        private sealed class PrCreateStep
        {
            public bool? EntryListed { get; set; }
            public bool? EntryEnabled { get; set; }
            public bool? DialogShown { get; set; }
            public bool? TemplateRead { get; set; }
            public bool? DescriptionPrefilled { get; set; }
            public bool? TemplateMarker { get; set; }
            public int? Number { get; set; }
            public bool? OpenedInPanel { get; set; }

            /// <summary>From Create's press until the new pull request's content showed.</summary>
            public double? OpenMs { get; set; }

            /// <summary>The form's flow: the default branch, the lists, then the lists' refresh and the new pull
            /// request's load after the create.</summary>
            public int? OpenRequests { get; set; }
            public List<string> OpenRoutes { get; set; } = [];
        }

        private sealed class PrChipStep
        {
            public int Number { get; set; }
            public bool? Drawn { get; set; }
            public bool? Cut { get; set; }
            public long? Row { get; set; }
            public bool? Pressed { get; set; }
            public bool? OpenedAtPress { get; set; }
            public bool? PlaceholderAtPress { get; set; }
            public double? ContentMs { get; set; }
            public long? SelectedBefore { get; set; }
            public long? SelectedAfter { get; set; }
            public bool? SelectionUnchanged { get; set; }
            public int? Requests { get; set; }
        }

        private sealed class PrRefreshStep
        {
            public bool? FetchOk { get; set; }

            /// <summary>The open pull requests' reads in the fetch's own flow (the refresh it started).</summary>
            public int? PullsAfterFetch { get; set; }
            public int? Requests { get; set; }
            public List<string> Routes { get; set; } = [];
            public double? Ms { get; set; }
        }

        private sealed class PrWebView
        {
            public int Pages { get; set; }
            public int RequestsSeen { get; set; }
            public int DocumentsServed { get; set; }
            public int RequestsDenied { get; set; }
            public int LinksHandedOff { get; set; }
        }

        private sealed class PrCleanup
        {
            public string ReplyDeleted { get; set; } = "notNeeded";
            public string ThreadUnresolved { get; set; } = "notNeeded";
        }

        private sealed class PrStep
        {
            public string Id { get; set; } = string.Empty;
            public double Ms { get; set; }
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

        /// <summary>The window's toasts (<see cref="QaToastProbe"/>).</summary>
        internal ToastHost QaToasts => Toasts;

        /// <summary>The window's command bar (<see cref="QaSyncProbe"/> clicks its Sync capsule).</summary>
        internal Shell.CommandBar QaCommandBar => AppCommandBar;

        /// <summary>The shown tabs view draws the tab <paramref name="id"/> as selected.</summary>
        internal bool QaShowsSelected(Guid id) =>
            TabPosition == TabPosition.Left ? VerticalTabs.QaShowsSelected(id) : AppTitleBar.TabStrip.QaShowsSelected(id);
    }
}

namespace Histq.App.Shell
{
    /// <summary>The Sync capsule's buttons <see cref="QaSyncProbe"/> clicks.</summary>
    public sealed partial class CommandBar
    {
        internal Microsoft.UI.Xaml.Controls.Button QaPullButton => PullButton;

        internal Microsoft.UI.Xaml.Controls.Button QaPushButton => PushButton;
    }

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

    /// <summary>What the toast probe reads of a window's cards (<see cref="QaToastProbe"/>).</summary>
    public sealed partial class ToastHost
    {
        /// <summary>The level hides success cards now ("errors", as read off the UI thread).</summary>
        internal static bool QaErrorsOnly => s_errorsOnly;

        /// <summary>The pointer over the cards holds their timers.</summary>
        internal bool QaHeld => _held;

        /// <summary>The cards of <paramref name="owner"/> up now.</summary>
        internal int QaOwned(object owner) => _cards.Count(card => ReferenceEquals(card.Owner, owner));

        /// <summary>
        /// The card that <see cref="Show(ToastKind, string, string?, string?, ToastAction?, object?, string?)"/> with
        /// these raw texts (no key) made, if it is up now: the texts normalized as <see cref="Add"/> stores them, so a hit
        /// is that very card. Its look (the kind its icon's colour draws; null for none of the three), whether it has an
        /// action, and the text its Copy button copies (<see cref="CopyText"/> of its own texts; null without a
        /// message).
        /// </summary>
        internal (bool Shown, ToastKind? Look, bool HasAction, string? CopyText) QaFind(
            ToastKind kind, string title, string? detail, string? message, object? owner)
        {
            title = DisplayText.Sanitize(title, TitleLimit);
            detail = string.IsNullOrWhiteSpace(detail) ? null : SanitizeLines(DisplayText.RedactUrlCredentials(detail));
            message = kind != ToastKind.Failure || string.IsNullOrWhiteSpace(message)
                ? null
                : DisplayText.RedactUrlCredentials(message).Trim();
            if (_cards.Find(card => card.Same(kind, title, detail, message, owner, null)) is not { } found)
                return (false, null, false, null);
            return (true, QaLook(found), found.HasAction, message is null ? null : CopyText(title, detail, message));
        }

        /// <summary>The kind <paramref name="card"/>'s icon draws: its lane colour (the card's success, warning and
        /// failure lanes).</summary>
        private static ToastKind? QaLook(Card card)
        {
            if (card.View.Child is not Microsoft.UI.Xaml.Controls.Grid { Children.Count: > 0 } grid
                || grid.Children[0] is not Microsoft.UI.Xaml.Controls.FontIcon { Foreground: SolidColorBrush brush })
            {
                return null;
            }

            if (brush.Color.Equals(TabColors.Lane(2)))
                return ToastKind.Success;
            if (brush.Color.Equals(TabColors.Lane(1)))
                return ToastKind.Warning;
            return brush.Color.Equals(TabColors.Lane(6)) ? ToastKind.Failure : null;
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

        /// <summary>A vanished selection still waits for its target's row (<see cref="ReplaceVanished"/>).</summary>
        internal bool QaSelectionPending => _vanished is not null;

        /// <summary>The detail's info card (<see cref="QaRowClickProbe"/>).</summary>
        internal CommitSummaryView QaSummary => _detail.Summary;

        /// <summary>The detail panel (<see cref="QaRowClickProbe"/>' files card).</summary>
        internal CommitDetailPanel QaDetail => _detail;

        /// <summary>The sidebar (<see cref="QaRowClickProbe"/>).</summary>
        internal SidebarView QaSidebar => _sidebar;

        /// <summary>The open pull request's view, made with the first pull request opened (<see cref="QaPrRun"/>);
        /// null before.</summary>
        internal IHostedDetailView? QaPullView => _pullView;

        /// <summary>The open issue's view, made with the first issue opened (<see cref="QaPrRun"/>' issue step); null
        /// before.</summary>
        internal IHostedDetailView? QaIssueView => _issueView;

        /// <summary>The graph row a click on <paramref name="row"/> reveals now (the same resolution as the click's);
        /// -1 for none.</summary>
        internal long QaTargetRow(SidebarRow row) => Resolve(row.Targets) is { } item ? _graph.RowOf(item) : -1;

        /// <summary>The search bar Ctrl+F opens now (<see cref="QaRepoProbes"/>): the open diff's find in file, else the
        /// graph search.</summary>
        internal GraphSearchBar QaSearch => IsDiffOpen ? _diff!.FindBar : _search;

        /// <summary>The tab's session and folder (<see cref="QaRepoProbes"/>' watch probe).</summary>
        internal RepoTabSession QaSession => _session;

        /// <summary>Unmounted (<see cref="Close"/> ran; <see cref="QaToastProbe"/>).</summary>
        internal bool QaClosed => _closed;

        internal string QaPath => _path;

        /// <summary>The open file's diff (made at the first open; <see cref="QaRowClickProbe"/>' files mode,
        /// <see cref="QaRepoProbes"/>' open file).</summary>
        internal DiffView? QaDiff => _diff;

        /// <summary>A diff shows in the graph's place.</summary>
        internal bool QaDiffOpen => IsDiffOpen;

        /// <summary>The conflict editor while it shows in the graph's place; null otherwise (<see cref="QaRepoProbes"/>'
        /// conflict run).</summary>
        internal ConflictEditorView? QaConflictEditor => IsConflictOpen ? _conflictEditor : null;

        /// <summary>The WIP row's panel (made at the first WIP selection; <see cref="QaRepoProbes"/>' stage file).</summary>
        internal WipPanel? QaWip => _wipDetail;

        /// <summary>The open tool's view while it shows in the graph's place; null otherwise (<see cref="QaRepoProbes"/>'
        /// tool walk).</summary>
        internal UIElement? QaToolView => IsToolOpen ? _toolCard!.Child : null;

        /// <summary>Esc's close of the open diff (<see cref="QaRepoProbes"/>' editor run <c>leave:esc</c>).</summary>
        internal void QaCloseDiff() => CloseDiff(focusGraph: true);

        /// <summary>The operation banner (<see cref="QaPatchProbe"/>).</summary>
        internal OperationBanner QaBanner => _banner;
    }

    /// <summary>What the patch probe reads of the operation banner (<see cref="QaPatchProbe"/>).</summary>
    internal sealed partial class OperationBanner
    {
        /// <summary>The banner shows (an operation in progress).</summary>
        internal bool QaShown => Visibility == Visibility.Visible;

        /// <summary>The title line as shown.</summary>
        internal string QaTitle => _title.Text;

        /// <summary>The Skip button shows.</summary>
        internal bool QaSkipShown => _skip.Visibility == Visibility.Visible;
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

        /// <summary>Ends once data read after the refresh <paramref name="refresh"/> was handed out (or its pass's end),
        /// as a write's own toasts wait for it (<see cref="ShownAfterAsync"/>; the rebase run's refresh timing).</summary>
        internal Task QaShownAfterAsync(int refresh) => ShownAfterAsync(refresh);

        /// <summary>The operations an op-run pull step runs on (<see cref="QaRepoProbes"/>): the tab's own
        /// (<see cref="OperationsWithProfile"/>, with its undo journal) with the account tokens of the profile they were
        /// made with (<see cref="NetworkOperationsAsync"/>), as a network write gets them; every such step fetches. Off
        /// the UI thread, after <see cref="ProfileResolved"/>; never inside the write lane.</summary>
        internal Task<GitOperations> QaOperationsAsync()
        {
            (GitOperations ops, Profile? profile, _) = OperationsWithProfile();
            return NetworkOperationsAsync(ops, profile);
        }

        /// <summary>Save as Patch… without its picker (<see cref="QaPatchProbe"/>): the export the picked file gets,
        /// to <paramref name="path"/>.</summary>
        internal Task QaSavePatchAsync(PatchExport target, string path) => SavePatchToAsync(target, path);

        /// <summary>An operation's write threw (raised by <see cref="RunAsync{T}"/> before its failure toast or the
        /// offer that takes its place): its title and the exception, for <see cref="QaSyncProbe"/>'s error kinds. UI
        /// thread.</summary>
        internal event Action<string, Exception>? QaOperationFailed;
    }
}

namespace Histq.App.Detail
{
    /// <summary>What the stage file probe reads and drives of the WIP panel (<see cref="QaRepoProbes"/>).</summary>
    public sealed partial class WipPanel
    {
        /// <summary>The Conflicted card's selected row's path (the open conflicted file's); null for none.</summary>
        internal string? QaConflictedSelectedPath => _conflicted.List.QaSelectedPath;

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

    /// <summary>What <see cref="QaPrRun"/>' chip step reads and presses of the graph's pull request chips.</summary>
    public sealed partial class GraphCanvas
    {
        /// <summary>The middle of pull request <paramref name="number"/>'s chip as the last frame drew it (its row and
        /// the point in the canvas); null when no frame drew it.</summary>
        internal (long Row, Windows.Foundation.Point Point)? QaChipPoint(int number) =>
            _disposedRenderers || _badges.QaChipPoint(number) is not { } chip
                ? null
                : (chip.Row, new Windows.Foundation.Point(chip.X, TopOfRow(chip.Row) + chip.Y));

        /// <summary>The last frame drew pull request <paramref name="number"/>'s badge cut, without its chip.</summary>
        internal bool QaChipCut(int number) => !_disposedRenderers && _badges.QaChipCut(number);

        /// <summary>A left press on pull request <paramref name="number"/>'s drawn chip through the press's own path
        /// (<see cref="PressPullRequest"/>: the hit test, then <see cref="PullRequestPressed"/>); false when no chip of
        /// it is drawn or the press found none.</summary>
        internal bool QaPressChip(int number) => QaChipPoint(number) is { } chip && PressPullRequest(chip.Point);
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
                SidebarRowKind.Submodule => _submodules,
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

        /// <summary>The selected row's path as the list shows it; null for none.</summary>
        internal string? QaSelectedPath => (_list.SelectedItem as FileListRow)?.Path;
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

        /// <summary>
        /// The long-line run's diff draw (<see cref="QaRepoProbes"/>): the time (ms) of one draw of the row holding the
        /// longest line (raw text) as <see cref="OnDraw"/> draws it in the mode shown (a Split pair's two halves and
        /// its separator), wrapped as shown, at the top-left (no sideways scroll) and its laid-out height, into an
        /// offscreen target at the canvas's DPI: a new renderer (made before the clock starts, so no layout is cached)
        /// draws it, and the clock stops once the drawing session is closed (Win2D sends the work then). With that
        /// line's length (UTF-16 units), whether it is drawn cut with the LongLine mark, the mode and the wrap. Null
        /// without a line row. UI thread.
        /// </summary>
        internal (double Ms, int Length, bool Cut, string Mode, bool Wraps)? QaTimeLongestRowDraw()
        {
            if (_section is not { } section)
                return null;
            int best = -1;
            DiffRow? longest = null;
            for (int r = 0; r < _rows.Count; r++)
            {
                DiffTableRow row = _rows[r];
                foreach (DiffRow? line in (ReadOnlySpan<DiffRow?>)[row.Single, row.Old, row.New])
                {
                    if (line is { IsLine: true } && (longest is null || line.Text.Length > longest.Text.Length))
                    {
                        longest = line;
                        best = r;
                    }
                }
            }

            if (longest is null)
                return null;
            DiffTableRow chosen = _rows[best];
            float width = (float)Math.Max(ViewportWidth, 800);
            float dpi = (float)(96 * (XamlRoot?.RasterizationScale ?? 1));
            using var renderer = new DiffLineRenderer(_fontSize);
            DiffMetrics m = renderer.Metrics;
            float height = (float)Math.Max(_layout.HeightOf(best), m.LineHeight);
            float numberWidth = (float)m.NumberWidth(section.LargestLine);
            float signWidth = (float)m.SignWidth;
            float half = MathF.Floor(width / 2);
            float wrapWidth = _layoutColumns > 0 ? (float)m.WrapWidth(_layoutColumns) : 0;
            var unified = new DiffCell(
                0, width, 0, numberWidth, 2 * numberWidth, 2 * numberWidth + signWidth, wrapWidth, false);
            var left = new DiffCell(0, half, 0, float.NaN, numberWidth, numberWidth + signWidth, wrapWidth, true);
            var right = new DiffCell(
                half, width, half, float.NaN, half + numberWidth, half + numberWidth + signWidth, wrapWidth, true);
            using var target = new Microsoft.Graphics.Canvas.CanvasRenderTarget(
                Microsoft.Graphics.Canvas.CanvasDevice.GetSharedDevice(), width, height, dpi);
            long started = Stopwatch.GetTimestamp();
            using (Microsoft.Graphics.Canvas.CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Clear(Microsoft.UI.Colors.Transparent);
                if (chosen.Single is { } single)
                {
                    renderer.DrawLine(
                        ds, DiffLineRenderer.Key(best, 0), single, single.OldNumber, single.NewNumber, unified, 0, height,
                        default);
                }
                else
                {
                    if (chosen.Old is { } old)
                        renderer.DrawLine(ds, DiffLineRenderer.Key(best, 1), old, old.OldNumber, null, left, 0, height, default);
                    if (chosen.New is { } added)
                        renderer.DrawLine(
                            ds, DiffLineRenderer.Key(best, 2), added, added.NewNumber, null, right, 0, height, default);
                    if (_mode == DiffMode.Split)
                        renderer.DrawSeparator(ds, half, 0, height);
                }
            }

            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return (ms, longest.Text.Length, longest.Paint.IsCut, _mode.ToString(), _wraps);
        }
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

    /// <summary>The blame's table (<see cref="QaRepoProbes"/>' long-line run).</summary>
    internal sealed partial class BlameView
    {
        internal BlameCanvas QaCanvas => _canvas;
    }

    /// <summary>What the long-line run reads and times of a blame's table (<see cref="QaRepoProbes"/>).</summary>
    internal sealed partial class BlameCanvas
    {
        /// <summary>Every row of the map is made and the first text rows were drawn.</summary>
        internal bool QaRowsDrawn => _firstRowsDrawn && _rows is { Count: > 0 } rows && rows.Built >= rows.Count;

        /// <summary>
        /// The time (ms) of one draw of the row of the longest line (of the rows made) as <see cref="DrawRows"/> draws
        /// it: its gutter's texts when its commit's are known (as a run's first line) and its number and text, wrapped
        /// as shown, at the top-left (no sideways scroll) and its laid-out height, into an offscreen target at the
        /// canvas's DPI; a new renderer (made before the clock starts, so no layout is cached) draws the text, and the
        /// clock stops once the drawing session is closed. With that line's length (UTF-16 units) and whether it is
        /// drawn cut with the LongLine mark. Null without a row. UI thread.
        /// </summary>
        internal (double Ms, int Length, bool Cut)? QaTimeLongestRowDraw()
        {
            if (_map is not { } map || _rows is not { } rows)
                return null;
            int count = Math.Min(Math.Min(rows.Built, rows.Count), map.Text.Count);
            int best = -1;
            for (int r = 0; r < count; r++)
            {
                if (best < 0 || map.Text[r].Length > map.Text[best].Length)
                    best = r;
            }

            if (best < 0)
                return null;
            float width = (float)Math.Max(ViewportWidth, 800);
            float dpi = (float)(96 * (XamlRoot?.RasterizationScale ?? 1));
            using var renderer = new DiffLineRenderer(_fontSize);
            DiffMetrics m = renderer.Metrics;
            float lineHeight = (float)m.LineHeight;
            float height = (float)Math.Max(_layout.HeightOf(best), lineHeight);
            float gutter = GutterWidth;
            float numberWidth = (float)m.NumberWidth(map.Text.Count);
            float wrapWidth = _layoutColumns > 0 ? (float)m.WrapWidth(_layoutColumns) : 0;
            var cell = new DiffCell(
                0, width, gutter, float.NaN, gutter + numberWidth, gutter + numberWidth + Gap, wrapWidth, false);
            int owner = best < map.Owners.Count ? map.Owners[best] : -1;
            using var target = new Microsoft.Graphics.Canvas.CanvasRenderTarget(
                Microsoft.Graphics.Canvas.CanvasDevice.GetSharedDevice(), width, height, dpi);
            long started = Stopwatch.GetTimestamp();
            using (Microsoft.Graphics.Canvas.CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Clear(Microsoft.UI.Colors.Transparent);
                if (owner >= 0 && owner < _commits.Count)
                    DrawGutter(ds, _commits[owner], 0, 0, lineHeight, DiffPalette.Current);
                renderer.DrawText(
                    ds, DiffLineRenderer.Key(best, 0), rows.Paints[best], rows.Tokens[best], rows.Numbers[best], cell, 0,
                    height);
            }

            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return (ms, map.Text[best].Length, rows.Paints[best].IsCut);
        }
    }
}

namespace Histq.App.Conflict
{
    using Microsoft.Graphics.Canvas;

    /// <summary>What the conflict run reads and drives of the conflict editor (<see cref="QaRepoProbes"/>).</summary>
    internal sealed partial class ConflictEditorView
    {
        /// <summary>The cards (A | B over Output) or a chooser card show a load, not the placeholder.</summary>
        internal bool QaShowsContent =>
            (_content.Visibility == Visibility.Visible || _chooser.Visibility == Visibility.Visible)
            && _document is not null && !IsLoading;

        /// <summary>What shows: placeholder, cards, chooser, notice or none.</summary>
        internal string QaShows =>
            IsLoading ? "placeholder"
            : _content.Visibility == Visibility.Visible ? "cards"
            : _chooser.Visibility == Visibility.Visible ? "chooser"
            : _notice.Visibility == Visibility.Visible ? "notice"
            : "none";

        /// <summary>Output's open edit box applied, as the header's Save applies it first.</summary>
        internal void QaFlushEdits() => _output.FlushEdits();

        /// <summary>The close button's click (the layout's close: asks first when there are unsaved choices).</summary>
        internal void QaClose() => CloseRequested?.Invoke();

        /// <summary>
        /// A tick through the editor's own path (<see cref="OnTickRequested"/>, <see cref="OnTickAllClicked"/>):
        /// Output's open edit box applied, <paramref name="tick"/> (the session's tick of its merge, in place), Output's
        /// rows updated (<see cref="ShowMerge"/>'s first half), all inside <see cref="ConflictOutputView.QaTimeTick"/>'s
        /// clock; then the panes and the tick-all boxes shown, outside it. <c>Changed</c>: the session took the tick.
        /// Null when the editor no longer shows the session's load. UI thread.
        /// </summary>
        internal (double Ms, string Path, int Lines, bool Changed)? QaTick(Func<bool> tick)
        {
            ArgumentNullException.ThrowIfNull(tick);
            if (!IsCurrent(out ConflictDocument? document))
                return null;
            bool changed = false;
            (double ms, string path, int lines) = _output.QaTimeTick(() =>
            {
                _output.FlushEdits();
                changed = tick();
                return document.Merge!;
            });
            if (changed)
                ShowPanes(document);
            else if (document.Merge is { } merge)
                ShowTickAll(merge);
            return (ms, path, lines, changed);
        }

        /// <summary>A region edit through Output's own Apply path (<see cref="ConflictOutputView.QaTimeEdit"/>): the
        /// session takes the edited merge and the panes show it (<see cref="OnOutputMergeChanged"/>) inside the clock.
        /// Null when the editor no longer shows the session's load. UI thread.</summary>
        internal (double Ms, string Path, int Lines, string? Error)? QaEdit(int region, string boxText) =>
            IsCurrent(out _) ? _output.QaTimeEdit(region, boxText) : null;
    }

    /// <summary>What the conflict run reads and times in Output (<see cref="QaRepoProbes"/>).</summary>
    internal sealed partial class ConflictOutputView
    {
        /// <summary>A tick timed for the probe (<c>tickMs</c>): <paramref name="tick"/> makes the new merge (the
        /// model's tick), then <see cref="Show"/> rebuilds the rows it changed and invalidates the canvas; the clock
        /// stops when it returns (the draw of the next frame is not in it). <c>Path</c>: <c>regions</c> (bounded by
        /// the changed regions), <c>lines</c> (every line compared), <c>none</c> (nothing changed); <c>Lines</c>: the
        /// Output lines whose rows were put in (after the trim). UI thread.</summary>
        internal (double Ms, string Path, int Lines) QaTimeTick(Func<ThreeWayMerge> tick)
        {
            ArgumentNullException.ThrowIfNull(tick);
            _qaPath = "none";
            _qaLines = 0;
            long started = Stopwatch.GetTimestamp();
            Show(tick());
            return (Stopwatch.GetElapsedTime(started).TotalMilliseconds, _qaPath, _qaLines);
        }

        /// <summary>
        /// A region edit timed for the probe (<c>editMs</c>, never a tick): an open box closed unapplied, then
        /// <paramref name="boxText"/> applied to region <paramref name="region"/> as its box's Apply applies it
        /// (<see cref="ApplyBoxText"/>: the text mapped, <see cref="ThreeWayMerge.SetManualText"/> on a copy, the rows
        /// rebuilt, <see cref="MergeChanged"/> raised and handled); the clock stops when it returns. <c>Error</c>: why
        /// nothing was applied (not editable, no such region, too large for a box, the text it already has); null when
        /// applied. UI thread.
        /// </summary>
        internal (double Ms, string Path, int Lines, string? Error) QaTimeEdit(int region, string boxText)
        {
            ArgumentNullException.ThrowIfNull(boxText);
            _qaPath = "none";
            _qaLines = 0;
            CloseEdit(apply: false);
            string? error = !_editable
                ? "Output is not editable (the file is not UTF-8)"
                : _shown is not { } shown || region < 0 || region >= shown.Regions.Count
                    ? $"no region {region}: Output has {_shown?.Regions.Count ?? 0}"
                    : !RegionEdit.CanOpen(shown, region)
                        ? $"region {region} is too large for an edit box"
                        : null;
            if (error is not null)
                return (double.NaN, _qaPath, _qaLines, error);
            long started = Stopwatch.GetTimestamp();
            bool applied = ApplyBoxText(RegionEdit.Open(_shown!, region), boxText);
            double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            return (ms, _qaPath, _qaLines, applied ? null : $"the edit changed nothing (region {region} already has that text)");
        }

        /// <summary>Whether Output's rows differ from <paramref name="merge"/>'s Output (the probe's
        /// <c>mismatch</c>): 0 when each row's own line, terminator included, is the merge's line, in order; else
        /// 1.</summary>
        internal int QaMismatch(ThreeWayMerge merge)
        {
            ArgumentNullException.ThrowIfNull(merge);
            return _rows is { } rows && rows.Matches(merge.OutputLines) ? 0 : 1;
        }

        /// <summary>Output's scroll for the probe's <c>outputScroll</c>: whether it shows rows (and draws), its offset,
        /// its scroll range, the row pitch and settled (always: a move applies in its call).</summary>
        internal (bool Found, double Offset, double ScrollableHeight, double Pitch, bool Settled) QaScroll() =>
            (_rows is not null && _attached, _offset, MaxOffset, LineHeight, true);

        /// <summary>The longest row's line length (UTF-16 units, its line break left out) and whether it draws cut;
        /// null without rows.</summary>
        internal (int Length, bool Cut)? QaLongestRow()
        {
            if (_rows is not { } rows || rows.LongestRow() is not (>= 0 and var row))
                return null;
            ConflictOutputRow line = rows[row];
            return (line.Source.Length - RegionEdit.TerminatorLength(line.Source), line.Paint.IsCut);
        }

        /// <summary>
        /// QA probe: the time (ms) of one draw of the longest row (<see cref="ConflictOutputRows.LongestRow"/>) as
        /// Output draws it at the top-left, into an offscreen target at the canvas's DPI: a new renderer (made before
        /// the clock starts, so no layout is cached) draws its band, number and text, and the clock stops once the
        /// drawing session is closed (Win2D sends the work then). -1 without rows. UI thread.
        /// </summary>
        internal double QaTimeRowDraw()
        {
            if (_rows is not { } rows || _shown is not { } merge || rows.LongestRow() is not (>= 0 and var row))
                return -1;
            float width = (float)Math.Max(ViewportWidth, 800);
            float dpi = (float)(96 * (XamlRoot?.RasterizationScale ?? 1));
            int region = merge.RegionContaining(row, ThreeWayMerge.Pane.Output) ?? 0;
            int fromA = FromA(merge, merge.Regions[region]);
            using var renderer = new DiffLineRenderer(_fontSize);
            using var target = new CanvasRenderTarget(
                CanvasDevice.GetSharedDevice(), width, (float)renderer.Metrics.LineHeight, dpi);
            long started = Stopwatch.GetTimestamp();
            using (CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Clear(Microsoft.UI.Colors.Transparent);
                DrawRow(ds, renderer, rows, merge, row, region, fromA, 0, width, 0);
            }

            return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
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
namespace Histq.App.Shell
{
    /// <summary>The clone flow's toasts, for <see cref="QaCloneDialogProbe"/>.</summary>
    internal sealed partial class WindowManager
    {
        /// <summary>A toast the clone flow raised in a window (its raw texts, as given to the toast host). UI
        /// thread.</summary>
        internal static event Action<MainWindow, ToastKind, string, string?, string?>? QaCloneToastRaised;

        partial void QaCloneToast(MainWindow window, ToastKind kind, string title, string? detail, string? message) =>
            QaCloneToastRaised?.Invoke(window, kind, title, detail, message);
    }
}

namespace Histq.App.Shell.Dialogs
{
    /// <summary>What <see cref="QaPrRun"/>' Create Pull Request step presses in a form.</summary>
    internal sealed partial class OperationFormDialog
    {
        /// <summary>The action, as its button's click runs it (<see cref="OnPrimaryClick"/>): with a
        /// <see cref="Check"/> the check then the close once it passed (the returned task), else the close at once; null
        /// while the action is disabled.</summary>
        internal Task? QaPressPrimary()
        {
            if (!IsPrimaryButtonEnabled)
                return null;
            if (Check is null)
            {
                _submitted = true;
                Hide();
                return Task.CompletedTask;
            }

            return CheckThenSubmitAsync();
        }
    }

    /// <summary>What <see cref="QaCloneDialogProbe"/> reads and drives in the Clone dialog.</summary>
    internal sealed partial class CloneForm
    {
        /// <summary>A Clone dialog's form, as it is made (before it shows). UI thread.</summary>
        internal static Action<CloneForm>? QaOpened;

        /// <summary>Each line the progress text showed: the raw line given and the text shown (memory only).</summary>
        private readonly List<(string Raw, string Shown)> _qaLines = [];

        partial void QaShownLine(string raw, string shown) => _qaLines.Add((raw, shown));

        internal List<(string Raw, string Shown)> QaLines() => [.. _qaLines];

        internal string QaLineText => _line.Text;

        internal string QaErrorText => _error.Text;

        internal bool QaStatusShown => _status.Visibility == Visibility.Visible;

        internal bool QaInputsEnabled => _url.IsEnabled && _name.IsEnabled && _choose.IsEnabled && _submodules.IsEnabled;

        internal bool QaCloneEnabled => Dialog.IsPrimaryButtonEnabled;

        /// <summary>The outcome's kind once the clone ended (<c>Cloned</c>, <c>Failed</c>, <c>Stopped</c>); null
        /// before or without one.</summary>
        internal string? QaOutcome => Run is { IsCompletedSuccessfully: true } run ? run.Result.GetType().Name : null;

        /// <summary>Fills the form as typing does: the URL (its repository name proposed at once), the location, the
        /// folder name and "Clone submodules".</summary>
        internal void QaFill(string url, string parent, string name, bool submodules)
        {
            // The URL source first: with a connected GitHub account the form may have made GitHub its source already
            // (task 10.5's default), which hides the URL box.
            SetSource(null);
            UpdateSources();
            _url.Text = url;
            OnUrlChanged();
            SetParent(parent);
            _name.Text = name;
            _submodules.IsChecked = submodules;
        }

        /// <summary>Clone, as the button presses it.</summary>
        internal Task QaSubmitAsync() => StartAsync();

        /// <summary>A line through the progress text's only writer.</summary>
        internal void QaShow(string raw) => ShowLine(raw);

        /// <summary>Cancel, as the button presses it while the clone runs.</summary>
        internal void QaStop() => Stop();
    }
}
namespace Histq.App.Shell
{
    /// <summary>The Settings window <see cref="QaSignInRun"/> drives.</summary>
    internal sealed partial class WindowManager
    {
        /// <summary>The Settings window while it is open (<see cref="OpenSettings"/>); null otherwise. UI thread.</summary>
        internal Histq.App.Settings.SettingsWindow? QaSettings => _settings;
    }
}

namespace Histq.App.Settings
{
    /// <summary>What <see cref="QaSignInRun"/> drives in Settings › Integrations, through the pane's own code
    /// paths.</summary>
    internal sealed partial class IntegrationsPane
    {
        /// <summary>A pane was built (UI thread): the run takes it.</summary>
        internal static Action<IntegrationsPane>? QaCreated;

        /// <summary>The profile the pane shows (Add Account adds to it); null for none.</summary>
        internal Guid? QaShownId => _shownId;

        /// <summary>Add Account › <paramref name="kind"/>, as its menu item picks it.</summary>
        internal void QaAdd(HostingAddKind kind) => Add(kind);

        /// <summary>Disconnect, as its button runs it once the user confirmed (the confirmation itself is not
        /// shown).</summary>
        internal Task QaDisconnectAsync(Guid profileId, HostingAccount account) => DisconnectAsync(profileId, account);

        /// <summary>The token line of the account on <paramref name="host"/>.</summary>
        internal TokenState QaTokenState(string host) => _tokens.GetValueOrDefault(host, TokenState.Loading);

        /// <summary>The accounts group shows an error line (a Disconnect that failed).</summary>
        internal bool QaErrorShown => _error.Visibility == Visibility.Visible;
    }

    /// <summary>What <see cref="QaSignInRun"/> reads and presses in Add Account.</summary>
    internal sealed partial class SignInDialog
    {
        /// <summary>An Add Account dialog, as it is made (before it shows). UI thread.</summary>
        internal static Action<SignInDialog>? QaOpened;

        /// <summary>Sign In shows and can be pressed.</summary>
        internal bool QaSignInEnabled => _signIn.IsEnabled && _signInRow.Visibility == Visibility.Visible;

        /// <summary>Sign In, through its button's automation invoke (the same Click).</summary>
        internal void QaSignIn() => new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(_signIn).Invoke();

        /// <summary>The device code shows (never read out here).</summary>
        internal bool QaUserCodeShown => _userCodeText.Length > 0 && _codeGroup.Visibility == Visibility.Visible;

        /// <summary>"Open github.com/login/device", through its button's automation invoke.</summary>
        internal void QaOpen() => new Microsoft.UI.Xaml.Automation.Peers.ButtonAutomationPeer(_open).Invoke();

        /// <summary>The dialog closed (a finished connection closes it).</summary>
        internal bool QaClosed => _closed;

        /// <summary>The dialog's error line (Histq's redacted wording), or null while none shows.</summary>
        internal string? QaErrorText => _error.Visibility == Visibility.Visible ? _error.Text : null;
    }
}
#endif
