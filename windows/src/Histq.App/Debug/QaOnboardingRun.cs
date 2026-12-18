#if HISTQ_QA
// QA builds `-HistqOnboardingProbe walk|gate` (M12 task 2.6, gate O1 rows a-d and f): the onboarding walked through its
// model with each Next / Back / Skip this step result and its frame time, the git step's state and install guide, the
// tour's demo facts, the keys the onboarding refuses (task 3.4) on its card and its tour, Start using's clean-up and
// Skip onboarding with its confirmation; or the launch gate's outcome and the leftover sweep. Written to `<stateDir>\Probes\onboarding.json` and graded by
// `windows/scripts/qa-data.sh check-onboarding`.
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Histq.App.Onboarding;
using Histq.App.Palette;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqOnboardingProbe walk|gate</c> (M12 task 2.6; QA builds, alone): refused (exit 2) without
    /// <c>-HistqStateDir</c> or with another mode. Sets <see cref="BrowserLaunch.RecordOnly"/> first, so no click of the
    /// run opens a browser.
    /// <list type="bullet">
    /// <item><c>walk</c> (with <c>-HistqOnboarding welcome</c>, or <c>auto</c> on an empty state folder): waits for the
    /// launch's onboarding, rewinds it to its first step, presses the refused keys there (below), then for every step
    /// but the last: Next, Back and Skip this
    /// step, each with the step after it (expected and actual), whether the card's title showed it in the call, the
    /// call's ms and the ms to the next frame. The git step: the card's check result (found, notFound, tooOld,
    /// refused, other) as its body shows it and as <see cref="GitWarmup.GitAsync"/> resolves it, the install guide's
    /// Download Git for Windows, winget line, Choose git… and Check again shown, Download clicked through its
    /// automation peer (recorded, never launched). The tour step, once its demo is made: the marker, HEAD on
    /// <c>main</c>, the merges on main, tag <c>v1.0</c>, one stash, two worktrees with <c>fix/typo</c>, a dirty status,
    /// <c>src/app.swift</c> as the only staged file (git run with the app's git, its global and system config
    /// ignored and no optional locks), and the demo tab (a demo, not in the recent repos, not in the saved tabs), then
    /// the refused keys again. The refused keys (task 3.4, <see cref="Accelerators.Refused(ShortcutCommand,
    /// MainWindow)"/>): Ctrl+W, Ctrl+T, the palette's first key (Ctrl+K by default; Ctrl+Shift+P is not bound) and
    /// Ctrl+Z pressed through the root handler's path (<see cref="Accelerators.QaPress"/>, no key event), each with what
    /// it resolved to, whether it was refused, and the window's state before and after (tab count, selected tab, the
    /// palette or file search, a dialog, the window count, the onboarding and its step); Ctrl+Q and F10 resolved only
    /// (never pressed), refused false. Then
    /// Start using: the onboarding ended, its card gone, <see cref="PrefKey.OnboardingDone"/> true, no demo tab, no
    /// <c>demo-*</c> folder left (polled up to 10 s). Then Skip onboarding: OnboardingDone set back to false, the
    /// onboarding started again at the layout step, Skip onboarding asked and cancelled (still running), asked again
    /// and confirmed through the dialog's primary button: ended, card gone, OnboardingDone true. Last, whether the
    /// global git config (<c>%USERPROFILE%\.gitconfig</c>, <c>%HOME%\.gitconfig</c>, the XDG one) changed since the
    /// start: booleans only.</item>
    /// <item><c>gate</c> (e.g. with <c>-HistqOnboarding auto</c>): once the launch's windows are open and the leftover
    /// sweep is done, what the launch gate did (show: an onboarding runs; markDone: OnboardingDone went from false to
    /// true; stay: neither within 3 s), whether a card shows, the demo tabs, the <c>demo-*</c> folders left in the
    /// state folder's <c>Onboarding</c> folder after the sweep, and the gate recomputed from the same inputs
    /// (INFO).</item>
    /// </list>
    /// Records ids, booleans, counts and timings only (no path, no git output). Exit 0 when every step ran, 1 otherwise,
    /// 3 on the watchdog.
    /// </summary>
    internal sealed class QaOnboardingRun
    {
        private const string Flag = "-HistqOnboardingProbe";
        private const string Walk = "walk";
        private const string Gate = "gate";
        private const string DownloadName = "Download Git for Windows";
        private const string SkipTitle = "Skip the onboarding?";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(6);
        private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan GateLimit = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan GitCheckLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan DemoLimit = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan GoneLimit = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan DialogLimit = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan FrameLimit = TimeSpan.FromSeconds(2);

        private readonly OnboardingProbe _result = new();
        private readonly Lock _gate = new();
        private readonly string _mode;
        private string _file = string.Empty;
        private string _onboardingFolder = string.Empty;
        private string _step = "load";
        private bool _doneAtLaunch;
        private int _finished;

        private QaOnboardingRun(string mode) => _mode = mode;

        /// <summary>The run of <paramref name="arguments"/>; null without <c>-HistqOnboardingProbe</c>.</summary>
        public static QaOnboardingRun? Read(IReadOnlyList<string> arguments) =>
            new LaunchFlags(arguments).String(Flag) is { } mode ? new QaOnboardingRun(mode) : null;

        /// <summary>Runs once <paramref name="ready"/> (never faulting) ends. UI thread; call it before the launch's
        /// onboarding starts (<see cref="QaFlags.Start"/> runs before it), so OnboardingDone is read as the launch read
        /// it.</summary>
        public void Start(WindowManager windows, Task ready, StatePaths paths)
        {
            BrowserLaunch.RecordOnly = true;
            _file = Path.Combine(paths.Root, "Probes", "onboarding.json");
            _onboardingFolder = Path.Combine(paths.Root, "Onboarding");
            _result.Mode = _mode is Walk or Gate ? _mode : null;
            _result.LaunchFlag = LaunchFlagKind(QaFlags.OnboardingFlag);
            if (!paths.IsStateDirMode)
            {
                _ = RefuseAsync(ready, $"refused: {StatePaths.StateDirFlag} <dir> is required: the onboarding probe runs "
                    + "only in state-dir runs");
                return;
            }

            if (_mode is not (Walk or Gate))
            {
                _ = RefuseAsync(ready, $"refused: {Flag} takes {Walk} or {Gate}");
                return;
            }

            // Nothing has written it yet: the launch's onboarding starts after this call.
            _doneAtLaunch = windows.Preferences.Get<bool>(PrefKey.OnboardingDone);
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = _mode == Walk ? RunWalkAsync(windows, ready) : RunGateAsync(windows, ready, paths);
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

        // The gate.

        private async Task RunGateAsync(WindowManager windows, Task ready, StatePaths paths)
        {
            string? failure = null;
            try
            {
                // Resumes on the UI thread, as every await below.
                await ready;
                _step = "sweep";
                await windows.LeftoverSweep;
                Step();

                _step = "decide";
                var gate = new GateProbe { DoneAtLaunch = _doneAtLaunch, SweepDone = windows.LeftoverSweep.IsCompleted };
                long start = Stopwatch.GetTimestamp();
                string decision = "stay";
                while (Stopwatch.GetElapsedTime(start) < GateLimit)
                {
                    if (windows.Windows.Any(window => window.Onboarding is not null))
                    {
                        decision = "show";
                        break;
                    }

                    if (!_doneAtLaunch && await DoneAsync(windows))
                    {
                        decision = "markDone";
                        break;
                    }

                    await Task.Delay(50);
                }

                gate.Decision = decision;
                gate.DecisionMs = decision == "stay" ? null : Ms(start);
                await QaTabProbes.FramesAsync(2);
                gate.CardShown = windows.Windows.Any(window => CardOf(window) is not null);
                gate.OnboardingRunning = windows.Windows.Any(window => window.Onboarding is not null);
                gate.OnboardingDone = await DoneAsync(windows);
                gate.DemoTabs = windows.Windows.Count(window => window.Tabs.DemoTabId is not null);
                gate.RecentRepos = windows.RecentRepos.Paths.Count;
                gate.RecentWorkspaces = windows.RecentWorkspaces.Paths.Count;
                gate.DemoFoldersLeft = await Task.Run(() => DemoFolderCount(_onboardingFolder));
                gate.Computed = Recompute(windows, paths);
                lock (_gate)
                    _result.Gate = gate;
                Step();
            }
            catch (Exception error)
            {
                failure = Failure(error);
            }

            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

        /// <summary>The gate's decision from the inputs the launch gave it (App.StartLaunchOnboardingAsync); off or
        /// forced for a <c>-HistqOnboarding</c> value the gate does not see. INFO: the graded decision is the observed
        /// one.</summary>
        private string Recompute(WindowManager windows, StatePaths paths)
        {
            switch (QaFlags.OnboardingFlag)
            {
                case "off":
                    return "off";
                case null or "auto":
                    break;
                default:
                    if (LaunchFlagKind(QaFlags.OnboardingFlag) is "step" or "tour")
                        return "forced";
                    break;
            }

            var app = (App)Application.Current;
            OnboardingGate.Decision decision = OnboardingGate.Decide(
                done: _doneAtLaunch,
                recentRepos: windows.RecentRepos.Paths.Count,
                recentWorkspaces: windows.RecentWorkspaces.Paths.Count,
                session: app.LoadedSession?.Session,
                stateDirMode: QaFlags.OnboardingFlag != "auto" && paths.IsStateDirMode,
                launchedWithPaths: app.LaunchEntries is { IsCompletedSuccessfully: true, Result.Count: > 0 },
                forced: false);
            return decision switch
            {
                OnboardingGate.Decision.Show => "show",
                OnboardingGate.Decision.MarkDone => "markDone",
                _ => "stay",
            };
        }

        // The walk.

        private async Task RunWalkAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            var walk = new WalkProbe();
            lock (_gate)
                _result.Walk = walk;
            try
            {
                _step = "config";
                (bool present, string digest) configBefore = await Task.Run(GlobalConfig);
                walk.GlobalConfigPresent = configBefore.present;

                await ready;
                _step = "sweep";
                await windows.LeftoverSweep;
                Step();

                _step = "start";
                (MainWindow window, OnboardingModel model) = await WaitForOnboardingAsync(windows)
                    ?? throw new StepFailed("no onboarding started (launch with -HistqOnboarding welcome or auto)");
                walk.StartStep = Id(model.Current);
                while (model.CanGoBack)
                    model.Back();
                await SettleAsync(model);
                IReadOnlyList<OnboardingModel.Step> steps = model.Steps;
                walk.StepList = [.. steps.Select(Id)];
                if (steps.Count < 2)
                    throw new StepFailed("the onboarding has fewer than two steps");
                Step();

                _step = "refusals-card";
                walk.Refusals.Add(await RefusalsAsync(window, model, windows, "card"));
                Step();

                _step = "walk";
                walk.Actions.Add(await ActAsync(window, model, "back", model.Back, steps[0]));
                await SettleAsync(model);
                for (int i = 0; i < steps.Count - 1; i++)
                {
                    OnboardingModel.Step here = steps[i];
                    OnboardingModel.Step after = steps[i + 1];
                    if (model.IsEnded || model.Current != here)
                        throw new StepFailed($"the walk is not on {Id(here)}");
                    await SettleAsync(model);
                    if (here == OnboardingModel.Step.Git && walk.Git is null)
                        walk.Git = await GitFactsAsync(window, model, windows);
                    if (here == OnboardingModel.Step.Tour && walk.Demo is null)
                    {
                        walk.Demo = await DemoFactsAsync(window, model, windows);
                        walk.Refusals.Add(await RefusalsAsync(window, model, windows, "tour"));
                    }

                    walk.Actions.Add(await ActAsync(window, model, "next", model.Next, after));
                    await SettleAsync(model);
                    walk.Actions.Add(await ActAsync(window, model, "back", model.Back, here));
                    await SettleAsync(model);
                    walk.Actions.Add(await ActAsync(window, model, "skip", model.SkipStep, after));
                }

                await SettleAsync(model);
                Step();

                _step = "finish";
                walk.Finish = await FinishAsync(window, model, windows);
                Step();

                _step = "skipall";
                walk.SkipAll = await SkipAllAsync(window, windows);
                Step();

                _step = "config-after";
                (bool present, string digest) configAfter = await Task.Run(GlobalConfig);
                walk.GlobalConfigUnchanged = configBefore.present == configAfter.present
                    && string.Equals(configBefore.digest, configAfter.digest, StringComparison.Ordinal);
                walk.BrowserLaunched = BrowserLaunch.Launched;
                Step();
            }
            catch (Exception error)
            {
                failure = Failure(error);
            }

            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

        /// <summary>The first window's onboarding once the launch started it (at most <see cref="StartLimit"/>).</summary>
        private static async Task<(MainWindow, OnboardingModel)?> WaitForOnboardingAsync(WindowManager windows)
        {
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < StartLimit)
            {
                foreach (MainWindow window in windows.Windows)
                {
                    if (window.Onboarding is { IsEnded: false } model)
                        return (window, model);
                }

                await Task.Delay(50);
            }

            return null;
        }

        /// <summary>On the tour step, waits until its demo is no longer being made (a landing there starts it).</summary>
        private static async Task SettleAsync(OnboardingModel model)
        {
            long start = Stopwatch.GetTimestamp();
            while (!model.IsEnded && model.Current == OnboardingModel.Step.Tour
                   && model.Demo == OnboardingModel.DemoStatus.Creating && Stopwatch.GetElapsedTime(start) < DemoLimit)
                await Task.Delay(100);
            await QaTabProbes.FramesAsync(1);
        }

        /// <summary>One footer action through the model, as the card's button calls it: the step after it, whether the
        /// card's title shows that step in the call, the call's ms and the ms to the next frame.</summary>
        private static async Task<ActionProbe> ActAsync(
            MainWindow window, OnboardingModel model, string action, Action call, OnboardingModel.Step expected)
        {
            string from = Id(model.Current);
            long start = Stopwatch.GetTimestamp();
            Task<double?> frame = NextFrameAsync(start);
            call();
            double callMs = Ms(start);
            string to = model.IsEnded ? "ended" : Id(model.Current);
            bool titled = !model.IsEnded
                && string.Equals(CardTitle(window), OnboardingModel.TitleOf(model.Current), StringComparison.Ordinal);
            double? frameMs = await frame;
            return new ActionProbe(action, from, Id(expected), to, to == Id(expected), titled, callMs, frameMs);
        }

        /// <summary>
        /// The keys the onboarding refuses on the step <paramref name="model"/> is on (<paramref name="where"/>: "card"
        /// or "tour"), pressed through the root handler's path, each with the window's state before and after it; then
        /// Ctrl+Q and F10, resolved only (Ctrl+Q would quit, F10 open the app menu).
        /// </summary>
        private static async Task<RefusalProbe> RefusalsAsync(
            MainWindow window, OnboardingModel model, WindowManager windows, string where)
        {
            var probe = new RefusalProbe { Where = where, Step = Id(model.Current) };
            IReadOnlyList<KeyCombo> palette = windows.Shortcuts.Bindings.Combos(ShortcutCommand.CommandPalette);
            (KeyCombo? Combo, string Expected)[] refused =
            [
                (KeyCombo.Parse("@w"), ShortcutCommand.CloseTab.Id),
                (KeyCombo.Parse("@t"), ShortcutCommand.NewTab.Id),
                (palette.Count > 0 ? palette[0] : null, ShortcutCommand.CommandPalette.Id),
                (KeyCombo.Parse("@z"), "undo"),
            ];
            foreach ((KeyCombo? combo, string expected) in refused)
            {
                if (combo is not { } key)
                {
                    probe.Keys.Add(new KeyProbe(null, expected, null, false, false));
                    continue;
                }

                int windowCount = windows.Windows.Count;
                int tabs = window.Tabs.Tabs.Count;
                Guid? selected = window.Tabs.SelectedTabId;
                OnboardingModel.Step step = model.Current;
                (string? id, bool isRefused) = Accelerators.QaPress(window, key, press: true);
                await QaTabProbes.FramesAsync(2);
                probe.Keys.Add(new KeyProbe(key.Display, expected, id, isRefused, true)
                {
                    TabsBefore = tabs,
                    TabsAfter = window.Tabs.Tabs.Count,
                    SelectedKept = window.Tabs.SelectedTabId == selected,
                    PaletteOpen = CommandPalette.Of(window) is not null,
                    FileSearchOpen = FileSearchModal.Of(window) is not null,
                    DialogOpen = OpenDialog(window) is not null,
                    WindowsKept = windows.Windows.Count == windowCount,
                    OnboardingKept = ReferenceEquals(window.Onboarding, model) && !model.IsEnded,
                    StepKept = model.Current == step,
                });
            }

            foreach ((string stored, string expected) in new[] { ("@q", "exit"), ("f10", "appMenu") })
            {
                KeyCombo key = KeyCombo.Parse(stored) ?? throw new StepFailed($"bad key literal {stored}");
                (string? id, bool isRefused) = Accelerators.QaPress(window, key, press: false);
                probe.Keys.Add(new KeyProbe(key.Display, expected, id, isRefused, false));
            }

            return probe;
        }

        /// <summary>The git step once the card's check ended: its result as the body shows it and as git resolves,
        /// and the install guide's parts; Download clicked when shown (recorded, never launched).</summary>
        private static async Task<GitProbe> GitFactsAsync(MainWindow window, OnboardingModel model, WindowManager windows)
        {
            var probe = new GitProbe();
            long start = Stopwatch.GetTimestamp();
            // Until the body shows a result: the check's line gone and the problem or the found caption shown.
            while (Stopwatch.GetElapsedTime(start) < GitCheckLimit
                   && (ShownNamed(window, "Looking for git") is not null || UiGitState(window) == "unknown"))
                await Task.Delay(50);
            await QaTabProbes.FramesAsync(1);
            probe.CheckEnded = ShownNamed(window, "Looking for git") is null && UiGitState(window) != "unknown";
            probe.CheckMs = probe.CheckEnded ? Ms(start) : null;
            probe.UiState = UiGitState(window);
            Preferences preferences = windows.Preferences;
            probe.State = await Task.Run(() => ResolvedGitStateAsync(preferences));
            probe.GitMissing = model.GitMissing;
            Button? download = ShownNamed(window, DownloadName) as Button;
            probe.DownloadVisible = download is not null;
            probe.WingetShown = ShownNamed(window, "Copy the winget command") is not null;
            probe.ChooseGitShown = ShownNamed(window, "Choose git…") is not null;
            probe.CheckAgainShown = ShownNamed(window, "Check again") is not null;
            probe.InstallGuideShown = probe.DownloadVisible && probe.WingetShown;
            probe.RecordOnly = BrowserLaunch.RecordOnly;
            if (download is not null && BrowserLaunch.RecordOnly)
            {
                int before = BrowserLaunch.Recorded.Count;
                probe.DownloadClicked = Invoke(download);
                await QaTabProbes.FramesAsync(1);
                IReadOnlyList<string> recorded = BrowserLaunch.Recorded;
                probe.DownloadRecorded = recorded.Count == before + 1
                    && recorded[^1].StartsWith("https://git-scm.com/", StringComparison.Ordinal);
            }

            probe.BrowserLaunched = BrowserLaunch.Launched;
            return probe;
        }

        /// <summary>The git step's body: the problem shown (by its title), found (its Settings caption shown), or
        /// unknown.</summary>
        private static string UiGitState(MainWindow window)
        {
            if (ShownNamed(window, "Git was not found") is not null)
                return "notFound";
            if (ShownMatching(window, TooOldTitle()))
                return "tooOld";
            if (ShownNamed(window, "Git on a network share is not used") is not null)
                return "refused";
            if (ShownNamed(window, "The chosen git cannot run") is not null
                || ShownNamed(window, "Git did not report its version") is not null)
                return "other";
            return ShownText(window, "To use another git, set its path in Settings › General.") ? "found" : "unknown";
        }

        /// <summary>The git the app resolves (the gitPath preference, then the search): found, or the error's kind.
        /// Worker thread.</summary>
        private static async Task<string> ResolvedGitStateAsync(Preferences preferences)
        {
            string overridePath = preferences.Get<string>(PrefKey.GitPath);
            if (GitWarmup.IsRefusedOverride(overridePath))
                return "refused";
            try
            {
                await GitWarmup.GitAsync(overridePath).ConfigureAwait(false);
                return "found";
            }
            catch (GitExecutableError error)
            {
                return error.Kind switch
                {
                    GitExecutableErrorKind.NotFound => "notFound",
                    GitExecutableErrorKind.TooOld => "tooOld",
                    _ => "other",
                };
            }
            catch (Exception)
            {
                return "other";
            }
        }

        /// <summary>The tour step once its demo is made (or not): the demo tab and the repository's facts.</summary>
        private async Task<DemoProbe> DemoFactsAsync(MainWindow window, OnboardingModel model, WindowManager windows)
        {
            var probe = new DemoProbe { Available = model.TourAvailable };
            long start = Stopwatch.GetTimestamp();
            while (model.Demo == OnboardingModel.DemoStatus.Creating && Stopwatch.GetElapsedTime(start) < DemoLimit)
                await Task.Delay(100);
            probe.Status = model.Demo switch
            {
                OnboardingModel.DemoStatus.Ready => "ready",
                OnboardingModel.DemoStatus.Failed => "failed",
                OnboardingModel.DemoStatus.Creating => "creating",
                _ => "idle",
            };
            if (model.Demo != OnboardingModel.DemoStatus.Ready)
                return probe;

            WindowTabs.Tab? tab = window.Tabs.Tabs.FirstOrDefault(member => member.IsDemo);
            probe.TabExists = tab is not null;
            probe.TabIsDemo = tab?.IsDemo == true;
            probe.TabSelected = tab is not null && window.Tabs.SelectedTabId == tab.Id;
            probe.InRecents = windows.RecentRepos.Paths.Any(IsInOnboardingFolder);
            probe.InSavedTabs = window.Tabs.SavedTabs.Any(saved => saved.Path is { } path && IsInOnboardingFolder(path));
            if (tab?.Path is not { } repo)
                return probe;

            Preferences preferences = windows.Preferences;
            string onboarding = _onboardingFolder;
            await Task.Run(() => ReadDemoAsync(probe, repo, onboarding, preferences));
            return probe;
        }

        /// <summary>The demo's marker and git facts (booleans and counts only). Worker thread.</summary>
        private static async Task ReadDemoAsync(DemoProbe probe, string repo, string onboarding, Preferences preferences)
        {
            string? @base = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(repo));
            probe.BaseIsDemoFolder = @base is not null
                && string.Equals(Path.GetDirectoryName(@base), Path.TrimEndingDirectorySeparator(onboarding),
                    StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(@base).StartsWith(DemoRepository.BasePrefix, StringComparison.Ordinal);
            probe.MarkerPresent = @base is not null && File.Exists(Path.Combine(@base, DemoRepository.Marker));
            try
            {
                GitExecutable git = await GitWarmup.GitAsync(preferences.Get<string>(PrefKey.GitPath))
                    .ConfigureAwait(false);
                Action<Process>? join = null;
                try
                {
                    join = ChildProcessJob.Shared.Assign;
                }
                catch (Win32Exception)
                {
                    // Runs outside the app's job, as the demo's builder does then.
                }

                var runner = new GitRunner(git.ExecutablePath, join);
                Dictionary<string, string> env = FactEnvironment(git.ExecutablePath);

                async Task<string> Run(params string[] args) =>
                    (await runner.RunAsync(args, repo, env, timeout: TimeSpan.FromSeconds(30)).ConfigureAwait(false))
                    .Text;

                static string[] Lines(string text) =>
                    text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                probe.HeadMain = (await Run("symbolic-ref", "--short", "HEAD")).Trim() == "main";
                probe.Merges = int.TryParse((await Run("rev-list", "--merges", "--count", "main")).Trim(),
                    out int merges) ? merges : null;
                probe.TagV1 = Lines(await Run("tag", "--list", "v1.0")).SequenceEqual(["v1.0"]);
                probe.StashCount = Lines(await Run("stash", "list")).Length;
                string[] worktrees = Lines(await Run("worktree", "list", "--porcelain"));
                probe.WorktreeCount = worktrees.Count(line => line.StartsWith("worktree ", StringComparison.Ordinal));
                probe.WorktreeFixTypo = worktrees.Contains("branch refs/heads/fix/typo")
                    && worktrees.Any(line => line.StartsWith("worktree ", StringComparison.Ordinal)
                        && line.EndsWith(DemoRepository.WorktreeName, StringComparison.OrdinalIgnoreCase));
                probe.StatusDirty = Lines(await Run("status", "--porcelain")).Length > 0;
                string[] staged = Lines(await Run("diff", "--cached", "--name-only"));
                probe.StagedCount = staged.Length;
                probe.StagedIsAppSwift = staged.SequenceEqual(["src/app.swift"]);
            }
            catch (GitError error)
            {
                probe.FactsError = $"GitError:{error.Kind}";
            }
            catch (GitExecutableError error)
            {
                probe.FactsError = $"GitExecutableError:{error.Kind}";
            }
            catch (Exception error)
            {
                probe.FactsError = error.GetType().Name;
            }
        }

        /// <summary>The app's base environment for <paramref name="git"/> without any inherited git variable, with no
        /// global or system config, no optional locks (the demo tab's session runs git there too) and no
        /// prompt.</summary>
        private static Dictionary<string, string> FactEnvironment(string git)
        {
            var env = new Dictionary<string, string>(GitRunner.EnvironmentKeyComparer);
            foreach ((string key, string value) in GitInvocation.BaseEnvironment(gitExecutable: git))
            {
                if (!key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(key, "XDG_CONFIG_HOME", StringComparison.OrdinalIgnoreCase))
                    env[key] = value;
            }

            env["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            env["GIT_CONFIG_NOSYSTEM"] = "1";
            env["GIT_OPTIONAL_LOCKS"] = "0";
            env["GIT_TERMINAL_PROMPT"] = "0";
            env["LC_ALL"] = "C";
            return env;
        }

        /// <summary>Start using on the last step, then what it leaves: the onboarding ended, its card gone,
        /// OnboardingDone, no demo tab, no <c>demo-*</c> folder (polled).</summary>
        private async Task<FinishProbe> FinishAsync(MainWindow window, OnboardingModel model, WindowManager windows)
        {
            var probe = new FinishProbe { OnStep = Id(model.Current) };
            long start = Stopwatch.GetTimestamp();
            Task<double?> frame = NextFrameAsync(start);
            model.StartUsing();
            probe.CallMs = Ms(start);
            probe.FrameMs = await frame;
            while (window.Onboarding is not null && Stopwatch.GetElapsedTime(start) < GoneLimit)
                await Task.Delay(50);
            await QaTabProbes.FramesAsync(1);
            probe.Ended = model.IsEnded && window.Onboarding is null;
            probe.EndedMs = probe.Ended ? Ms(start) : null;
            probe.CardGone = CardOf(window) is null;
            probe.OnboardingDone = await PollDoneAsync(windows, true);
            probe.DemoTabGone = windows.Windows.All(member => member.Tabs.DemoTabId is null);
            string folder = _onboardingFolder;
            long gone = Stopwatch.GetTimestamp();
            int left = await Task.Run(() => DemoFolderCount(folder));
            while (left != 0 && Stopwatch.GetElapsedTime(gone) < GoneLimit)
            {
                await Task.Delay(200);
                left = await Task.Run(() => DemoFolderCount(folder));
            }

            probe.DemoFoldersLeft = left;
            probe.FoldersGoneMs = left == 0 ? Ms(gone) : null;
            return probe;
        }

        /// <summary>Skip onboarding with its confirmation: OnboardingDone set back to false, the onboarding started
        /// again at the layout step, asked and cancelled, then asked and confirmed through the dialog's primary
        /// button.</summary>
        private static async Task<SkipAllProbe> SkipAllAsync(MainWindow window, WindowManager windows)
        {
            var probe = new SkipAllProbe();
            await windows.SetPreference(PrefKey.OnboardingDone, false);
            probe.DoneReset = !await DoneAsync(windows);
            windows.StartOnboarding(window, OnboardingModel.Step.Layout);
            if (window.Onboarding is not { } model)
                return probe;
            probe.Started = true;
            probe.StartStep = Id(model.Current);
            await QaTabProbes.FramesAsync(2);

            ContentDialog? dialog = await AskSkipAllAsync(window, model);
            probe.ConfirmShown = dialog is not null;
            probe.ConfirmTitleOk = dialog is not null
                && string.Equals(AutomationProperties.GetName(dialog), SkipTitle, StringComparison.Ordinal);
            if (dialog is null)
                return probe;
            dialog.Hide();
            await WaitForNoDialogAsync(window);
            await Task.Delay(100);
            probe.CancelKept = !model.IsEnded && ReferenceEquals(window.Onboarding, model)
                && model.Current == OnboardingModel.Step.Layout;

            dialog = await AskSkipAllAsync(window, model);
            probe.ConfirmShownAgain = dialog is not null;
            if (dialog is null)
                return probe;
            Button? primary = null;
            long start = Stopwatch.GetTimestamp();
            while (primary is null && Stopwatch.GetElapsedTime(start) < DialogLimit)
            {
                primary = Descendants(dialog).OfType<Button>()
                    .FirstOrDefault(button => string.Equals(button.Name, "PrimaryButton", StringComparison.Ordinal));
                if (primary is null)
                    await QaTabProbes.FramesAsync(1);
            }

            probe.Accepted = primary is not null && Invoke(primary);
            start = Stopwatch.GetTimestamp();
            while (window.Onboarding is not null && Stopwatch.GetElapsedTime(start) < DialogLimit)
                await Task.Delay(50);
            await QaTabProbes.FramesAsync(1);
            probe.Ended = model.IsEnded && window.Onboarding is null;
            probe.CardGone = CardOf(window) is null;
            probe.OnboardingDone = await PollDoneAsync(windows, true);
            return probe;
        }

        /// <summary>Skip onboarding asked until its confirmation shows (a request while the previous confirmation
        /// still winds down does nothing, so it is asked again each frame); null when none shows within
        /// <see cref="DialogLimit"/>.</summary>
        private static async Task<ContentDialog?> AskSkipAllAsync(MainWindow window, OnboardingModel model)
        {
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < DialogLimit && !model.IsEnded)
            {
                if (OpenDialog(window) is { } dialog)
                    return dialog;
                model.RequestSkipAll();
                await QaTabProbes.FramesAsync(1);
            }

            return null;
        }

        private static async Task WaitForNoDialogAsync(MainWindow window)
        {
            long start = Stopwatch.GetTimestamp();
            while (OpenDialog(window) is not null && Stopwatch.GetElapsedTime(start) < DialogLimit)
                await QaTabProbes.FramesAsync(1);
        }

        private static ContentDialog? OpenDialog(MainWindow window) =>
            window.Content?.XamlRoot is { } root
                ? VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Select(popup => popup.Child).OfType<ContentDialog>()
                    .FirstOrDefault()
                : null;

        // Helpers.

        /// <summary>Clicks <paramref name="button"/> through its automation peer (as UI Automation's Invoke does);
        /// false when it is disabled.</summary>
        private static bool Invoke(Button button)
        {
            if (!button.IsEnabled)
                return false;
            ((IInvokeProvider)new ButtonAutomationPeer(button)).Invoke();
            return true;
        }

        /// <summary>The onboarding's card over <paramref name="window"/>; null when none shows.</summary>
        private static OnboardingCard? CardOf(MainWindow window) =>
            window.Content is Panel root ? root.Children.OfType<OnboardingCard>().FirstOrDefault() : null;

        /// <summary>The card's title (its level 1 heading); null without a card.</summary>
        private static string? CardTitle(MainWindow window) =>
            CardOf(window) is { } card
                ? Descendants(card).OfType<TextBlock>()
                    .FirstOrDefault(text => AutomationProperties.GetHeadingLevel(text) == AutomationHeadingLevel.Level1)
                    ?.Text
                : null;

        /// <summary>The element of the card named <paramref name="name"/> (its automation name) that shows: it and
        /// every parent up to the card visible.</summary>
        private static FrameworkElement? ShownNamed(MainWindow window, string name) =>
            CardOf(window) is { } card
                ? Descendants(card).OfType<FrameworkElement>().FirstOrDefault(element =>
                    string.Equals(AutomationProperties.GetName(element), name, StringComparison.Ordinal)
                    && IsShown(element, card))
                : null;

        private static bool ShownMatching(MainWindow window, Regex pattern) =>
            CardOf(window) is { } card
            && Descendants(card).OfType<FrameworkElement>().Any(element =>
                pattern.IsMatch(AutomationProperties.GetName(element) ?? "") && IsShown(element, card));

        private static bool ShownText(MainWindow window, string text) =>
            CardOf(window) is { } card
            && Descendants(card).OfType<TextBlock>().Any(block =>
                string.Equals(block.Text, text, StringComparison.Ordinal) && IsShown(block, card));

        private static Regex TooOldTitle() => new("^Git .+ is too old$", RegexOptions.CultureInvariant);

        private static bool IsShown(DependencyObject element, DependencyObject top)
        {
            for (DependencyObject? at = element; at is not null; at = VisualTreeHelper.GetParent(at))
            {
                if (at is UIElement { Visibility: not Visibility.Visible })
                    return false;
                if (ReferenceEquals(at, top))
                    return true;
            }

            return false;
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            var pending = new Stack<DependencyObject>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                DependencyObject at = pending.Pop();
                int count = VisualTreeHelper.GetChildrenCount(at);
                for (int i = count - 1; i >= 0; i--)
                {
                    DependencyObject child = VisualTreeHelper.GetChild(at, i);
                    yield return child;
                    pending.Push(child);
                }
            }
        }

        private static async Task<double?> NextFrameAsync(long start)
        {
            var drawn = new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<object>? handler = null;
            handler = (_, _) =>
            {
                CompositionTarget.Rendering -= handler;
                drawn.TrySetResult(Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 1));
            };
            CompositionTarget.Rendering += handler;
            Task first = await Task.WhenAny(drawn.Task, Task.Delay(FrameLimit));
            if (first == drawn.Task)
                return await drawn.Task;
            CompositionTarget.Rendering -= handler;
            return null;
        }

        /// <summary>OnboardingDone as the app holds it (read on a worker: a write holds the preferences' lock).</summary>
        private static Task<bool> DoneAsync(WindowManager windows) =>
            Task.Run(() => windows.Preferences.Get<bool>(PrefKey.OnboardingDone));

        /// <summary>OnboardingDone once it reads <paramref name="value"/> (its write is queued), or as it reads after
        /// <see cref="GoneLimit"/>.</summary>
        private static async Task<bool> PollDoneAsync(WindowManager windows, bool value)
        {
            long start = Stopwatch.GetTimestamp();
            bool done = await DoneAsync(windows);
            while (done != value && Stopwatch.GetElapsedTime(start) < GoneLimit)
            {
                await Task.Delay(50);
                done = await DoneAsync(windows);
            }

            return done;
        }

        /// <summary>The <c>demo-*</c> entries directly in <paramref name="folder"/> (0 when it does not exist).</summary>
        private static int DemoFolderCount(string folder)
        {
            try
            {
                return Directory.Exists(folder)
                    ? Directory.EnumerateFileSystemEntries(folder)
                        .Count(entry => Path.GetFileName(entry).StartsWith(DemoRepository.BasePrefix,
                            StringComparison.Ordinal))
                    : 0;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return -1;
            }
        }

        private bool IsInOnboardingFolder(string path) =>
            path.StartsWith(Path.TrimEndingDirectorySeparator(_onboardingFolder) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether a global git config file exists, and a SHA-256 over the candidates' presence and bytes
        /// (kept in memory, never written). Worker thread.</summary>
        private static (bool Present, string Digest) GlobalConfig()
        {
            var candidates = new List<string>();
            void Add(string? folder, string relative)
            {
                if (!string.IsNullOrWhiteSpace(folder))
                    candidates.Add(Path.Combine(folder.Trim(), relative));
            }

            Add(Environment.GetEnvironmentVariable("USERPROFILE"), ".gitconfig");
            Add(Environment.GetEnvironmentVariable("HOME"), ".gitconfig");
            string? xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (!string.IsNullOrWhiteSpace(xdg))
                Add(xdg, Path.Combine("git", "config"));
            else
                Add(Environment.GetEnvironmentVariable("USERPROFILE"), Path.Combine(".config", "git", "config"));

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            bool present = false;
            foreach (string candidate in candidates)
            {
                byte[]? bytes = null;
                try
                {
                    if (File.Exists(candidate))
                        bytes = File.ReadAllBytes(candidate);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    bytes = [0xFF];
                }

                present |= bytes is not null;
                hash.AppendData(bytes is null ? [0] : [1]);
                hash.AppendData(BitConverter.GetBytes(bytes?.Length ?? 0));
                if (bytes is not null)
                    hash.AppendData(bytes);
            }

            return (present, Convert.ToHexString(hash.GetHashAndReset()));
        }

        /// <summary>The step's <c>-HistqOnboarding</c> id (the Mac's raw value).</summary>
        private static string Id(OnboardingModel.Step step) => step switch
        {
            OnboardingModel.Step.GitHub => "github",
            OnboardingModel.Step.AI => "ai",
            _ => char.ToLowerInvariant(step.ToString()[0]) + step.ToString()[1..],
        };

        /// <summary>The kind of <c>-HistqOnboarding</c> value (never the value itself).</summary>
        private static string? LaunchFlagKind(string? flag) => flag switch
        {
            null => null,
            "off" or "auto" or "tour" => flag,
            _ when flag.StartsWith("tour:", StringComparison.Ordinal) => "tour",
            _ when OnboardingModel.FromLaunchId(flag) is not null => "step",
            _ => "other",
        };

        private static double Ms(long from) => Math.Round(Stopwatch.GetElapsedTime(from).TotalMilliseconds, 1);

        private string Failure(Exception error)
        {
            lock (_gate)
                _result.FailedStep = _step;
            return error is StepFailed
                ? $"{_step}: {error.Message}"
                : $"{_step}: {error.GetType().Name}";
        }

        private void Step()
        {
            lock (_gate)
                _result.Stages.Add(_step);
        }

        /// <summary>Writes onboarding.json, then exits with <paramref name="code"/>; only the first call (any thread).
        /// A failed write is only traced: the exit code still tells.</summary>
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
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException
                                                or InvalidOperationException)
            {
                Trace.WriteLine($"Histq: {Path.GetFileName(_file)} not written: {failure.GetType().Name}");
            }

            Environment.Exit(code);
        }

        /// <summary>A failure of the run's own (its message is a fixed text, written to the probe).</summary>
        private sealed class StepFailed(string message) : Exception(message);

        /// <summary>One Next / Back / Skip this step: the step before and after it, the expected one, whether the
        /// card's title showed it in the call, the call's ms and the ms to the next frame (null: none within 2 s).</summary>
        internal sealed record ActionProbe(
            string Action, string From, string Expected, string To, bool AsExpected, bool CardTitled, double CallMs,
            [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] double? FrameMs);

        /// <summary>The refused keys on one step: where ("card" or "tour") and the step.</summary>
        private sealed class RefusalProbe
        {
            public string? Where { get; set; }
            public string? Step { get; set; }
            public List<KeyProbe> Keys { get; set; } = [];
        }

        /// <summary>One key: its text (null: the command has no key), the id it should resolve to and the one it did,
        /// whether the onboarding refused it, and when pressed the window's state before and after it.</summary>
        internal sealed record KeyProbe(string? Key, string Expected, string? Resolved, bool Refused, bool Pressed)
        {
            public int? TabsBefore { get; init; }
            public int? TabsAfter { get; init; }
            public bool? SelectedKept { get; init; }
            public bool? PaletteOpen { get; init; }
            public bool? FileSearchOpen { get; init; }
            public bool? DialogOpen { get; init; }
            public bool? WindowsKept { get; init; }
            public bool? OnboardingKept { get; init; }
            public bool? StepKept { get; init; }
        }

        /// <summary>The git step.</summary>
        private sealed class GitProbe
        {
            public bool CheckEnded { get; set; }
            public double? CheckMs { get; set; }
            public string? State { get; set; }
            public string? UiState { get; set; }
            public bool GitMissing { get; set; }
            public bool InstallGuideShown { get; set; }
            public bool DownloadVisible { get; set; }
            public bool WingetShown { get; set; }
            public bool ChooseGitShown { get; set; }
            public bool CheckAgainShown { get; set; }
            public bool RecordOnly { get; set; }
            public bool DownloadClicked { get; set; }
            public bool DownloadRecorded { get; set; }
            public int BrowserLaunched { get; set; }
        }

        /// <summary>The tour step's demo.</summary>
        private sealed class DemoProbe
        {
            public bool Available { get; set; }
            public string? Status { get; set; }
            public bool TabExists { get; set; }
            public bool TabIsDemo { get; set; }
            public bool TabSelected { get; set; }
            public bool InRecents { get; set; }
            public bool InSavedTabs { get; set; }
            public bool BaseIsDemoFolder { get; set; }
            public bool MarkerPresent { get; set; }
            public bool? HeadMain { get; set; }
            public int? Merges { get; set; }
            public bool? TagV1 { get; set; }
            public int? StashCount { get; set; }
            public int? WorktreeCount { get; set; }
            public bool? WorktreeFixTypo { get; set; }
            public bool? StatusDirty { get; set; }
            public int? StagedCount { get; set; }
            public bool? StagedIsAppSwift { get; set; }
            public string? FactsError { get; set; }
        }

        /// <summary>Start using and what it leaves.</summary>
        private sealed class FinishProbe
        {
            public string? OnStep { get; set; }
            public double CallMs { get; set; }
            public double? FrameMs { get; set; }
            public bool Ended { get; set; }
            public double? EndedMs { get; set; }
            public bool CardGone { get; set; }
            public bool OnboardingDone { get; set; }
            public bool DemoTabGone { get; set; }
            public int DemoFoldersLeft { get; set; }
            public double? FoldersGoneMs { get; set; }
        }

        /// <summary>Skip onboarding with its confirmation.</summary>
        private sealed class SkipAllProbe
        {
            public bool DoneReset { get; set; }
            public bool Started { get; set; }
            public string? StartStep { get; set; }
            public bool ConfirmShown { get; set; }
            public bool ConfirmTitleOk { get; set; }
            public bool CancelKept { get; set; }
            public bool ConfirmShownAgain { get; set; }
            public bool Accepted { get; set; }
            public bool Ended { get; set; }
            public bool CardGone { get; set; }
            public bool OnboardingDone { get; set; }
        }

        /// <summary>The walk.</summary>
        private sealed class WalkProbe
        {
            public string? StartStep { get; set; }
            public List<string>? StepList { get; set; }
            public List<ActionProbe> Actions { get; set; } = [];
            public List<RefusalProbe> Refusals { get; set; } = [];
            public GitProbe? Git { get; set; }
            public DemoProbe? Demo { get; set; }
            public FinishProbe? Finish { get; set; }
            public SkipAllProbe? SkipAll { get; set; }
            public bool GlobalConfigPresent { get; set; }
            public bool? GlobalConfigUnchanged { get; set; }
            public int? BrowserLaunched { get; set; }
        }

        /// <summary>The launch gate.</summary>
        private sealed class GateProbe
        {
            public bool DoneAtLaunch { get; set; }
            public bool SweepDone { get; set; }
            public string? Decision { get; set; }
            public double? DecisionMs { get; set; }
            public string? Computed { get; set; }
            public bool CardShown { get; set; }
            public bool OnboardingRunning { get; set; }
            public bool OnboardingDone { get; set; }
            public int DemoTabs { get; set; }
            public int RecentRepos { get; set; }
            public int RecentWorkspaces { get; set; }
            public int DemoFoldersLeft { get; set; }
        }

        /// <summary>Probes\onboarding.json.</summary>
        private sealed class OnboardingProbe
        {
            public string? Mode { get; set; }
            public string? LaunchFlag { get; set; }
            public bool Refused { get; set; }
            public string? Refusal { get; set; }
            public bool? Ok { get; set; }
            public string? Error { get; set; }
            public int? Exit { get; set; }
            public string? EndedBy { get; set; }
            public string? FailedStep { get; set; }
            public WalkProbe? Walk { get; set; }
            public GateProbe? Gate { get; set; }
            public List<string> Stages { get; set; } = [];
        }
    }
}
#endif
