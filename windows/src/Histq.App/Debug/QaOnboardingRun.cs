#if HISTQ_QA
// QA builds `-HistqOnboardingProbe walk|gate` (M12 task 2.6, gate O1 rows a-d and f): the onboarding walked through its
// model with each Next / Back / Skip this step result and its frame time, the git step's state and install guide, the
// tour's demo facts, the keys the onboarding refuses (task 3.4) on its card and its tour, Start using's clean-up and
// Skip onboarding with its confirmation; or the launch gate's outcome and the leftover sweep. Written to `<stateDir>\Probes\onboarding.json` and graded by
// `windows/scripts/qa-data.sh check-onboarding`. M12 task 6.2 (gate O1 row e): with the GitHub and AI stubs and the
// memory keychain, the walk's accounts section connects GitHub through the stub's device flow, clones the stub's first
// listed repository from the clone step and saves the fake AI key from the AI step. M12 task 7.5 (gate T1):
// `-HistqOnboardingProbe tour` walks the tour's spotlight stops with the popover's Next, recording each stop's target,
// hole and popover rects with a fresh read of the target, a mid-tour resize, the demo's HEAD / refs / index before and
// after, Done to the finish step, then Back on a fresh tour's first stop (graded by `qa-data.sh check-tour`).
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Histq.App.AI;
using Histq.App.Onboarding;
using Histq.App.Palette;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Support;
using Histq.Core;
using Histq.Platform.SystemServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Rect = Windows.Foundation.Rect;

namespace Histq.App
{
    /// <summary>
    /// <c>-HistqOnboardingProbe walk|gate|tour</c> (M12 tasks 2.6 and 7.5; QA builds, alone): refused (exit 2) without
    /// <c>-HistqStateDir</c>, with another mode, or for <c>tour</c> without <c>-HistqOnboarding tour</c> or
    /// <c>tour:&lt;id&gt;</c>. Sets <see cref="BrowserLaunch.RecordOnly"/> first, so no click of the
    /// run opens a browser.
    /// <list type="bullet">
    /// <item><c>walk</c> (with <c>-HistqOnboarding welcome</c>, or <c>auto</c> on an empty state folder): waits for the
    /// launch's onboarding, rewinds it to its first step, records the steps it shows (<c>stepListAtStart</c>), presses
    /// the refused keys there (below), then for every step but the last: Next, Back and Skip this
    /// step, each with the step after it (expected from the model's step list as it is then, actual), whether the
    /// card's title showed it in the call, the call's ms and the ms to the next frame; <c>stepList</c> is the list as
    /// walked (the clone step joins it once the accounts section connected GitHub), with
    /// <see cref="OnboardingModel.GitHubConnected"/> as the walk began and before Start using. The git step: the card's check result (found, notFound, tooOld,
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
    /// start: booleans only.
    /// <para>
    /// The accounts section (task 6.2, gate O1 row e): only with <c>-HistqGitHubStub YES</c> (its GitHub kind),
    /// <c>-HistqAIStub YES</c> and <c>-HistqKeychain memory</c>; otherwise recorded as skipped with the reason, and
    /// nothing of it runs (no sign-in, no key saved). On the GitHub step: whether the clone step showed before an
    /// account, a probe profile added through the profile library when the step has none; refused (a failed part, no
    /// sign-in, nothing deleted, the clone and AI parts not run) when GitHub was connected before or the step's profile
    /// was there before the run (only a profile the probe seeded or the profile step's Next added in this run); then
    /// Add GitHub Account clicked through its automation peer and the stub's device flow driven as the M8 sign-in run
    /// does (<see cref="SignInDialog.QaOpened"/>: Sign In, the code shown, Open recorded, the dialog closed): the account on
    /// the profile and listed on the step, <see cref="OnboardingModel.GitHubConnected"/>, the clone step shown right
    /// after GitHub. On the clone step: the form's GitHub list loaded, its first listed repository picked (the stub's
    /// local bare repositories under <see cref="GitHubStub.HostedClones"/>), the location <c>&lt;stateDir&gt;\onboarding-clone</c>
    /// with the folder <c>o1e-clone</c>, the step's Clone clicked, and the outcome (waited for up to
    /// <see cref="CloneLimit"/>); after Start using, the clone opened in a tab (pending), or the running clone adopted by
    /// a Welcome tab. On the AI step (the provider's key the stub seeded removed first, in the memory store only): the
    /// fake key typed into the key box and Save clicked: the box emptied, the key stored, and the memory keychain read
    /// back and compared in memory (booleans only). At the end, the AI stub's and the hosting stub's request counters,
    /// and the GitHub step's profile's Credential Manager records deleted (the sign-in stores the stub's token there;
    /// also on the watchdog and crash paths, and once more when the sign-in dialog closes after those), with the count
    /// left. Never a key, a token, a code or a path.
    /// </para></item>
    /// <item><c>gate</c> (e.g. with <c>-HistqOnboarding auto</c>): once the launch's windows are open and the leftover
    /// sweep is done, what the launch gate did (show: an onboarding runs; markDone: OnboardingDone went from false to
    /// true; stay: neither within 3 s), whether a card shows, the demo tabs, the <c>demo-*</c> folders left in the
    /// state folder's <c>Onboarding</c> folder after the sweep, and the gate recomputed from the same inputs
    /// (INFO).</item>
    /// <item><c>tour</c> (task 7.5, gate T1; with <c>-HistqOnboarding tour</c> or <c>tour:&lt;id&gt;</c>, the context set
    /// by the launch's preferences): waits for the tour's first stop, records the context (layout preset, tab position,
    /// Show AI features, workspace window), the stop list it gives (<see cref="TourStops.Stops"/>), the first stop and
    /// the layer's hole padding, and the demo's HEAD, a digest of <c>for-each-ref</c> and its index's size, time and
    /// digest. Then for every stop, once the layer's target rect agrees with a fresh <see cref="SpotlightTargets.RectOf"/>
    /// on two frames in a row (at most 2 s): the stop id, index and count, the layer's target, hole and popover rects
    /// (RootGrid coordinates, epx), that fresh read, the target's own element through <c>TransformToVisual</c> when it is
    /// one element, the popover's own bounds, the window's size and the context; then the popover's Next (Done on the
    /// last stop, after the git facts are read again). On the graph stop (or the last one when the tour has none
    /// shown): the window restored when maximized, made smaller with <c>AppWindow.Resize</c> and given its size back,
    /// the stop recorded after each. After Done: the finish step reached, the layer down, the card's title. Last, the
    /// card's Back from the finish step starts a fresh tour, and the popover's Back on its first stop: the step reached
    /// (expected: the one before the tour), the step as the layer went down, the card, the demo tab and the
    /// <c>demo-*</c> folders before and after (polled up to 10 s).</item>
    /// </list>
    /// Records ids, booleans, counts and timings only (no path, no git output). Exit 0 when every step ran, 1 otherwise,
    /// 3 on the watchdog. A part of the accounts section that could not run is recorded in it (<c>failedPart</c>,
    /// <c>error</c>) and does not stop the walk or change the exit code, so the run's rows a-d stay graded; row e
    /// grades it.
    /// </summary>
    internal sealed class QaOnboardingRun
    {
        private const string Flag = "-HistqOnboardingProbe";
        private const string Walk = "walk";
        private const string Gate = "gate";
        private const string Tour = "tour";
        private const string DownloadName = "Download Git for Windows";
        private const string SkipTitle = "Skip the onboarding?";
        private const string AddAccountName = "Add GitHub Account";
        private const string CloneParent = "onboarding-clone";
        private const string CloneName = "o1e-clone";

        private static readonly TimeSpan Watchdog = TimeSpan.FromMinutes(9);
        private static readonly TimeSpan StepLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan ListLimit = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan CloneLimit = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan OpenLimit = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan ShortLimit = TimeSpan.FromSeconds(5);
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
        private string _stateRoot = string.Empty;
        private string _step = "load";
        private bool _doneAtLaunch;
        private int _finished;

        /// <summary>The accounts section's record (null before the walk starts it).</summary>
        private AccountsProbe? _accounts;

        /// <summary>The clone step's form the section started its clone in, and the folder it clones to.</summary>
        private CloneFormView? _cloneForm;

        private string? _cloneFolder;

        /// <summary>The GitHub step's profile the sign-in added its account to, and the store its token went to: its
        /// records are deleted once (any thread; the id first, then the volatile store).</summary>
        private Guid _signedProfile;

        private volatile ICredentialStore? _signedCredentials;
        private int _cleaned;

        /// <summary>The profile ids as the walk began (null: the store was not read), and the profile the section
        /// seeded: the sign-in runs only on a profile made during this run, so the clean-up never deletes the records
        /// of a profile that was there before.</summary>
        private HashSet<Guid>? _profilesAtStart;

        private Guid? _seededProfile;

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
            _stateRoot = paths.Root;
            _result.Mode = _mode is Walk or Gate or Tour ? _mode : null;
            _result.LaunchFlag = LaunchFlagKind(QaFlags.OnboardingFlag);
            if (!paths.IsStateDirMode)
            {
                _ = RefuseAsync(ready, $"refused: {StatePaths.StateDirFlag} <dir> is required: the onboarding probe runs "
                    + "only in state-dir runs");
                return;
            }

            if (_mode is not (Walk or Gate or Tour))
            {
                _ = RefuseAsync(ready, $"refused: {Flag} takes {Walk}, {Gate} or {Tour}");
                return;
            }

            if (_mode == Tour && LaunchFlagKind(QaFlags.OnboardingFlag) != "tour")
            {
                _ = RefuseAsync(ready, $"refused: {Flag} {Tour} needs -HistqOnboarding tour or tour:<id>");
                return;
            }

            // Nothing has written it yet: the launch's onboarding starts after this call.
            _doneAtLaunch = windows.Preferences.Get<bool>(PrefKey.OnboardingDone);
            _ = Task.Delay(Watchdog).ContinueWith(
                _ => Finish($"watchdog: the run did not finish in {Watchdog.TotalMinutes} minutes", 3, "watchdog"),
                TaskScheduler.Default);
            Application.Current.UnhandledException += (_, e) => Finish(e.Exception.GetType().Name, 1, "crash");
            _ = _mode switch
            {
                Walk => RunWalkAsync(windows, ready),
                Tour => RunTourAsync(windows, ready),
                _ => RunGateAsync(windows, ready, paths),
            };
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
                // The steps the model shows now; the walk takes each expectation from it, and reads it again once the
                // accounts section connected GitHub (the clone step joins right after it).
                IReadOnlyList<OnboardingModel.Step> steps = model.Steps;
                walk.StepListAtStart = [.. steps.Select(Id)];
                walk.StepList = walk.StepListAtStart;
                walk.GitHubConnectedAtStart = model.GitHubConnected;
                if (steps.Count < 2)
                    throw new StepFailed("the onboarding has fewer than two steps");
                AccountsProbe accounts = AccountsFor();
                lock (_gate)
                {
                    _accounts = accounts;
                    walk.Accounts = accounts;
                }

                // Before any Next: the profile step's Next may add one. The store as it is now (LoadedAsync gives the
                // first read's).
                if (accounts.Enabled && await windows.ProfileLibrary.LoadedAsync() is not null
                    && windows.ProfileLibrary.Store is { } before)
                    _profilesAtStart = [.. before.Profiles.Select(profile => profile.Id)];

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
                    if (model.IsEnded || model.Current != here)
                        throw new StepFailed($"the walk is not on {Id(here)}");
                    await SettleAsync(model);
                    if (here == OnboardingModel.Step.Git && walk.Git is null)
                        walk.Git = await GitFactsAsync(window, model, windows);
                    if (here == OnboardingModel.Step.Tour && walk.Demo is null)
                    {
                        walk.Demo = await DemoFactsAsync(window, model, windows);
                        // The tour opens its spotlight once the demo shows its graph: wait for it (bounded), so the
                        // refusals and the Next below always meet the spotlight's first stop, never a tour still opening.
                        await UntilAsync(() => model.IsEnded || model.Current != here || !model.TourStarting,
                            TourOpenLimit);
                        walk.TourSpotlightShown = window.Spotlight.IsShown;
                        walk.Refusals.Add(await RefusalsAsync(window, model, windows, "tour"));
                    }

                    if (accounts.Enabled)
                    {
                        if (here == OnboardingModel.Step.GitHub && !accounts.ConnectRan)
                        {
                            accounts.ConnectRan = true;
                            await PartAsync(accounts, "github", () => ConnectAsync(window, model, windows, accounts));
                            await SettleAsync(model);
                            steps = StepsAfter(model, steps, i);
                            walk.StepList = [.. steps.Select(Id)];
                        }
                        else if (here == OnboardingModel.Step.Clone && accounts.Clone is null
                                 && !accounts.ConnectRefused)
                        {
                            accounts.Clone = new CloneProbe();
                            await PartAsync(accounts, "clone", () => CloneAsync(window, model, accounts.Clone));
                        }
                        else if (here == OnboardingModel.Step.AI && accounts.AiKey is null && !accounts.ConnectRefused)
                        {
                            accounts.AiKey = new AIKeyProbe();
                            await PartAsync(accounts, "ai", () => SaveKeyAsync(window, accounts.AiKey));
                        }

                        if (model.IsEnded || model.Current != here)
                            throw new StepFailed($"the accounts section left {Id(here)}");
                        await SettleAsync(model);
                    }

                    OnboardingModel.Step after = steps[i + 1];
                    walk.Actions.Add(await ActAsync(window, model, "next", model.Next, after));
                    await SettleAsync(model);
                    walk.Actions.Add(await ActAsync(window, model, "back", model.Back, here));
                    await SettleAsync(model);
                    walk.Actions.Add(await ActAsync(window, model, "skip", model.SkipStep, after));
                }

                await SettleAsync(model);
                Step();

                _step = "finish";
                walk.GitHubConnectedAtEnd = model.GitHubConnected;
                // Where the section's clone is as the onboarding ends: waiting to open, or still running.
                if (accounts.Clone is { } clone && _cloneForm is { } form && _cloneFolder is { } folder)
                {
                    clone.PendingAtEnd = model.PendingClones.Any(pending => SameFolder(pending, folder));
                    clone.RunningAtEnd = form.IsBusy;
                }

                walk.Finish = await FinishAsync(window, model, windows);
                if (accounts.Clone is { } cloned)
                    await PartAsync(accounts, "opened", () => ClonedOpenedAsync(window, windows, cloned));
                Step();

                _step = "skipall";
                walk.SkipAll = await SkipAllAsync(window, windows);
                Step();

                _step = "config-after";
                (bool present, string digest) configAfter = await Task.Run(GlobalConfig);
                walk.GlobalConfigUnchanged = configBefore.present == configAfter.present
                    && string.Equals(configBefore.digest, configAfter.digest, StringComparison.Ordinal);
                walk.BrowserLaunched = BrowserLaunch.Launched;
                if (accounts.Enabled)
                    accounts.Requests = Requests();
                Step();
            }
            catch (Exception error)
            {
                failure = Failure(error);
            }

            await Task.Run(CleanupCredentials);
            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

        // The tour (M12 task 7.5, gate T1).

        /// <summary>How long the tour's first stop gets to show after the launch's onboarding started (the demo is made,
        /// then the tour waits for its graph).</summary>
        private static readonly TimeSpan TourOpenLimit = TimeSpan.FromSeconds(120);

        /// <summary>How long a stop's hole gets to follow a fresh read of its target (two equal frames in a row).</summary>
        private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(2);

        /// <summary>How long the window gets to take a size asked.</summary>
        private static readonly TimeSpan ResizeLimit = TimeSpan.FromSeconds(3);

        private async Task RunTourAsync(WindowManager windows, Task ready)
        {
            string? failure = null;
            var tour = new TourProbe { HolePadding = SpotlightPlacement.HolePadding, LaunchStop = LaunchStop() };
            lock (_gate)
                _result.Tour = tour;
            try
            {
                await ready;
                _step = "sweep";
                await windows.LeftoverSweep;
                Step();

                _step = "start";
                (MainWindow window, OnboardingModel model) = await WaitForOnboardingAsync(windows)
                    ?? throw new StepFailed("no onboarding started (launch with -HistqOnboarding tour or tour:<id>)");
                tour.StartStep = Id(model.Current);
                if (model.Current != OnboardingModel.Step.Tour)
                    throw new StepFailed("the onboarding did not start on the tour step");
                SpotlightLayer layer = window.Spotlight;
                await UntilAsync(() => model.IsEnded || model.Current != OnboardingModel.Step.Tour || layer.IsShown,
                    TourOpenLimit);
                tour.DemoStatus = DemoStatusId(model.Demo);
                if (!layer.IsShown)
                    throw new StepFailed("the tour's first stop did not show");
                var root = (FrameworkElement)window.Content;
                tour.Scale = root.XamlRoot?.RasterizationScale;
                tour.WindowPosition = new PointBox(window.AppWindow.Position.X, window.AppWindow.Position.Y);
                tour.Context = ContextOf(windows, window);
                tour.StopList = [.. TourStops.Stops(
                    new TourContext(windows.CurrentLayoutPreset, windows.CurrentTabPosition, AISetup.Shared.ShowFeatures,
                        window.Workspace is not null), windows.Shortcuts).Select(stop => stop.Id)];
                tour.FirstStop = layer.Target?.Id();
                tour.FirstIndex = layer.Index;
                string repo = window.Tabs.Tabs.FirstOrDefault(tab => tab.IsDemo)?.Path
                    ?? throw new StepFailed("no demo tab with a folder");
                Step();

                _step = "git-before";
                Preferences preferences = windows.Preferences;
                tour.GitBefore = await Task.Run(() => GitSnapshotAsync(repo, preferences));
                Step();

                _step = "stops";
                for (int guard = 0; ; guard++)
                {
                    if (guard > 64)
                        throw new StepFailed("the tour showed more than 64 stops");
                    TourStopProbe stop = await StopAsync(window, windows, layer);
                    tour.Stops.Add(stop);
                    bool last = layer.Index >= layer.Count - 1;
                    if (tour.Resize is null && (stop.StopId == SpotlightTarget.Graph.Id() || last))
                    {
                        _step = "resize";
                        tour.Resize = await ResizeAsync(window, windows, layer);
                        _step = "stops";
                    }

                    if (last)
                    {
                        // Before Done: Done leaves the tour, which removes the demo.
                        _step = "git-after";
                        tour.GitAfter = await Task.Run(() => GitSnapshotAsync(repo, preferences));
                        _step = "stops";
                    }

                    string label = last ? "Done" : "Next";
                    Button button = PopoverButton(layer, label)
                        ?? throw new StepFailed($"the popover shows no {label} button");
                    int index = layer.Index;
                    long start = Stopwatch.GetTimestamp();
                    if (!Invoke(button))
                        throw new StepFailed($"the popover's {label} is disabled");
                    bool moved = await UntilAsync(
                        () => model.IsEnded || model.Current != OnboardingModel.Step.Tour || !layer.IsShown
                              || layer.Index != index, StepLimit);
                    if (!moved)
                        throw new StepFailed($"{label} on stop {index} did not move the spotlight");
                    if (model.IsEnded || model.Current != OnboardingModel.Step.Tour || !layer.IsShown)
                    {
                        tour.LeftBy = label;
                        tour.LeftMs = Ms(start);
                        break;
                    }

                    stop.NextMs = Ms(start);
                }

                Step();

                _step = "finish";
                await UntilAsync(() => model.IsEnded || model.Current == OnboardingModel.Step.Finish, ShortLimit);
                await QaTabProbes.FramesAsync(1);
                tour.Finish = new TourFinishProbe
                {
                    Step = model.IsEnded ? "ended" : Id(model.Current),
                    Reached = !model.IsEnded && model.Current == OnboardingModel.Step.Finish,
                    LayerHidden = !layer.IsShown,
                    CardTitleOk = string.Equals(CardTitle(window), OnboardingModel.TitleOf(OnboardingModel.Step.Finish),
                        StringComparison.Ordinal),
                    DemoTabGone = window.Tabs.DemoTabId is null,
                };
                Step();

                _step = "back-first";
                tour.BackFromFirst = await BackFromFirstAsync(window, model, layer);
                Step();
            }
            catch (Exception error)
            {
                failure = Failure(error);
            }

            windows.QaQuit();
            await Task.Run(() => Finish(failure, failure is null ? 0 : 1, "finished"));
        }

        /// <summary>The <c>tour:&lt;id&gt;</c> launch's stop id when it names a target (unknown: "unknown"); null for a
        /// plain <c>tour</c> launch. Never the raw value.</summary>
        private static string? LaunchStop()
        {
            string? flag = QaFlags.OnboardingFlag;
            if (flag is null || !flag.StartsWith("tour:", StringComparison.Ordinal))
                return null;
            return SpotlightTargets.TryParse(flag[5..], out SpotlightTarget target) ? target.Id() : "unknown";
        }

        private static string DemoStatusId(OnboardingModel.DemoStatus status) => status switch
        {
            OnboardingModel.DemoStatus.Ready => "ready",
            OnboardingModel.DemoStatus.Failed => "failed",
            OnboardingModel.DemoStatus.Creating => "creating",
            _ => "idle",
        };

        /// <summary>What decides the tour's stops, as the window reads it (WindowManager.TourHostOf).</summary>
        private static TourContextProbe ContextOf(WindowManager windows, MainWindow window) => new()
        {
            Layout = windows.CurrentLayoutPreset.RawValue,
            TabPosition = windows.CurrentTabPosition == TabPosition.Left ? "left" : "top",
            ShowsAI = AISetup.Shared.ShowFeatures,
            HasWorkspace = window.Workspace is not null,
        };

        /// <summary>
        /// The stop the spotlight shows now, once its hole follows a fresh read of its target: on each frame (at most
        /// <see cref="SettleLimit"/>) <see cref="SpotlightTargets.RectOf"/> is read again and compared with the layer's
        /// <see cref="SpotlightLayer.TargetRect"/>, until they agree (±0.5 epx) on two frames in a row. Records the layer's
        /// target, hole and popover rects, that fresh read (<c>rectAgain</c>), the target's own element through
        /// <c>TransformToVisual</c> when it is a single element (<c>elementRect</c>), the popover's own bounds, the
        /// window's size and the context.
        /// </summary>
        private static async Task<TourStopProbe> StopAsync(MainWindow window, WindowManager windows, SpotlightLayer layer)
        {
            var root = (FrameworkElement)window.Content;
            long start = Stopwatch.GetTimestamp();
            Rect? fresh = null;
            int frames = 0;
            int agreed = 0;
            while (agreed < 2 && Stopwatch.GetElapsedTime(start) < SettleLimit)
            {
                await QaTabProbes.FramesAsync(1);
                frames++;
                fresh = layer.Target is { } target ? SpotlightTargets.RectOf(target, window) : null;
                agreed = Near(fresh, layer.TargetRect) ? agreed + 1 : 0;
            }

            (Rect? element, int parts) = layer.Target is { } shown ? ElementRect(window, root, shown) : (null, 0);
            TourContextProbe context = ContextOf(windows, window);
            return new TourStopProbe
            {
                StopId = layer.Target?.Id(),
                Index = layer.Index,
                Count = layer.Count,
                TargetRect = Box(layer.TargetRect),
                HoleRect = Box(layer.HoleRect),
                PopoverRect = Box(layer.PopoverRect),
                RectAgain = Box(fresh),
                ElementRect = Box(element),
                ElementParts = parts,
                PopoverActual = Box(PopoverBounds(layer, root)),
                WindowSize = new SizeBox(Round(root.ActualWidth), Round(root.ActualHeight)),
                ContextLayout = context.Layout,
                ContextTabPosition = context.TabPosition,
                Settled = agreed >= 2,
                SettleFrames = frames,
                SettleMs = Ms(start),
            };
        }

        /// <summary>Both null, or both rects within 0.5 epx on every edge.</summary>
        private static bool Near(Rect? a, Rect? b)
        {
            if (a is not { } x || b is not { } y)
                return a is null && b is null;
            return Math.Abs(x.X - y.X) <= 0.5 && Math.Abs(x.Y - y.Y) <= 0.5
                && Math.Abs(x.X + x.Width - (y.X + y.Width)) <= 0.5 && Math.Abs(x.Y + x.Height - (y.Y + y.Height)) <= 0.5;
        }

        /// <summary>
        /// The target's own element in <paramref name="root"/>'s coordinates through <c>TransformToVisual</c>, when it
        /// is a single shown element (a command bar item, the tab strip, the vertical tabs, the graph's card, the detail
        /// panel; a sidebar or WIP panel target with one card shown); null for the WIP row (drawn on a canvas) or a target
        /// of several shown parts. With the count of its shown parts.
        /// </summary>
        private static (Rect? Rect, int Parts) ElementRect(MainWindow window, FrameworkElement root, SpotlightTarget target)
        {
            IReadOnlyList<FrameworkElement> parts = target switch
            {
                SpotlightTarget.TabStrip => [window.SpotlightTitleBar.TabStrip],
                SpotlightTarget.VerticalTabs => [window.SpotlightVerticalTabs],
                SpotlightTarget.WipRow => [],
                _ when window.CommandBar.SpotlightItem(target) is { } item => [item],
                _ when window.SelectedMenuHost is RepoLayoutView layout => layout.SpotlightParts(target),
                _ => [],
            };
            List<FrameworkElement> shown =
                [.. parts.Where(part => part.ActualWidth > 0 && part.ActualHeight > 0 && IsShown(part, root))];
            if (shown.Count != 1)
                return (null, shown.Count);
            FrameworkElement only = shown[0];
            return (only.TransformToVisual(root).TransformBounds(new Rect(0, 0, only.ActualWidth, only.ActualHeight)), 1);
        }

        /// <summary>The popover's own bounds in <paramref name="root"/>'s coordinates (the layer's card: a Border holding
        /// the popover's panel); null when not found.</summary>
        private static Rect? PopoverBounds(SpotlightLayer layer, FrameworkElement root)
        {
            Border? popover = layer.Children.OfType<Border>().FirstOrDefault(border => border.Child is StackPanel);
            return popover is { ActualWidth: > 0, ActualHeight: > 0 }
                ? popover.TransformToVisual(root).TransformBounds(new Rect(0, 0, popover.ActualWidth, popover.ActualHeight))
                : null;
        }

        /// <summary>The popover's shown button labelled <paramref name="label"/> (Back, Next, Done).</summary>
        private static Button? PopoverButton(SpotlightLayer layer, string label) =>
            Descendants(layer).OfType<Button>().FirstOrDefault(button =>
                (string.Equals(AutomationProperties.GetName(button), label, StringComparison.Ordinal)
                 || (button.Content is string content && string.Equals(content, label, StringComparison.Ordinal)))
                && IsShown(button, layer));

        /// <summary>
        /// The mid-tour resize on the stop shown now: a maximized window is restored first; then the window
        /// (<c>AppWindow.Resize</c>) made smaller within the screen, the stop recorded once laid out, then the size it had
        /// again, the stop recorded again; a window maximized at the start is maximized again after.
        /// </summary>
        private static async Task<TourResizeProbe> ResizeAsync(MainWindow window, WindowManager windows, SpotlightLayer layer)
        {
            var root = (FrameworkElement)window.Content;
            AppWindow app = window.AppWindow;
            var probe = new TourResizeProbe { StopId = layer.Target?.Id() };
            if (app.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } maximized)
            {
                probe.MaximizedAtStart = true;
                SizeInt32 was = app.Size;
                maximized.Restore();
                await UntilAsync(() => app.Size != was, ResizeLimit);
                await QaTabProbes.FramesAsync(2);
            }

            SizeInt32 original = app.Size;
            probe.Original = new SizeBox(Round(root.ActualWidth), Round(root.ActualHeight));
            var smaller = new SizeInt32(
                Math.Max((int)(original.Width * 0.8), Math.Min(original.Width, 960)),
                Math.Max((int)(original.Height * 0.85), Math.Min(original.Height, 600)));
            probe.Smaller = await ResizedStopAsync(window, windows, layer, app, smaller);
            probe.Restored = await ResizedStopAsync(window, windows, layer, app, original);
            if (probe.MaximizedAtStart && app.Presenter is OverlappedPresenter presenter)
            {
                SizeInt32 was = app.Size;
                presenter.Maximize();
                await UntilAsync(() => app.Size != was, ResizeLimit);
                await QaTabProbes.FramesAsync(2);
                probe.Remaximized = presenter.State == OverlappedPresenterState.Maximized;
            }

            return probe;
        }

        /// <summary>The window resized to <paramref name="size"/> (physical pixels), then the shown stop once laid
        /// out.</summary>
        private static async Task<TourStopProbe> ResizedStopAsync(
            MainWindow window, WindowManager windows, SpotlightLayer layer, AppWindow app, SizeInt32 size)
        {
            var root = (FrameworkElement)window.Content;
            (double width, double height) = (root.ActualWidth, root.ActualHeight);
            app.Resize(size);
            await UntilAsync(() => root.ActualWidth != width || root.ActualHeight != height, ResizeLimit);
            await QaTabProbes.FramesAsync(2);
            return await StopAsync(window, windows, layer);
        }

        /// <summary>
        /// Back on the first stop of a fresh tour, as the Mac: from the finish step the card's Back goes to the tour step
        /// again (its demo made again, its first stop shown); then the popover's Back. Records the step reached (and the
        /// step as the layer went down, so the card it brings back shows that step), the step expected (the one before
        /// the tour in the onboarding's list), the card, the demo tab, and the <c>demo-*</c> folders before and after
        /// (polled up to <see cref="GoneLimit"/>).
        /// </summary>
        private async Task<TourBackProbe> BackFromFirstAsync(MainWindow window, OnboardingModel model, SpotlightLayer layer)
        {
            var probe = new TourBackProbe();
            if (model.IsEnded || model.Current != OnboardingModel.Step.Finish)
                throw new StepFailed("not on the finish step after the tour");
            model.Back();
            probe.RestartStep = Id(model.Current);
            await UntilAsync(() => model.IsEnded || model.Current != OnboardingModel.Step.Tour || layer.IsShown,
                TourOpenLimit);
            if (!layer.IsShown)
                throw new StepFailed("the fresh tour's first stop did not show");
            await QaTabProbes.FramesAsync(2);
            probe.FirstStop = layer.Target?.Id();
            probe.FirstIndex = layer.Index;
            IReadOnlyList<OnboardingModel.Step> steps = model.Steps;
            int at = IndexOf(steps, OnboardingModel.Step.Tour);
            probe.ExpectedStep = at > 0 ? Id(steps[at - 1]) : null;
            string folder = _onboardingFolder;
            probe.DemoFoldersBefore = await Task.Run(() => DemoFolderCount(folder));
            probe.DemoTabBefore = window.Tabs.DemoTabId is not null;

            string? stepAtHide = null;
            void OnShownChanged()
            {
                if (!layer.IsShown)
                    stepAtHide ??= model.IsEnded ? "ended" : Id(model.Current);
            }

            layer.ShownChanged += OnShownChanged;
            try
            {
                Button back = PopoverButton(layer, "Back") ?? throw new StepFailed("the popover shows no Back button");
                long start = Stopwatch.GetTimestamp();
                if (!Invoke(back))
                    throw new StepFailed("the popover's Back is disabled");
                bool left = await UntilAsync(
                    () => model.IsEnded || model.Current != OnboardingModel.Step.Tour, StepLimit);
                probe.LeftMs = left ? Ms(start) : null;
            }
            finally
            {
                layer.ShownChanged -= OnShownChanged;
            }

            await QaTabProbes.FramesAsync(1);
            probe.StepAfter = model.IsEnded ? "ended" : Id(model.Current);
            probe.StepAtHide = stepAtHide;
            probe.LayerHidden = !layer.IsShown;
            probe.CardShown = CardOf(window) is not null;
            probe.CardTitleOk = !model.IsEnded
                && string.Equals(CardTitle(window), OnboardingModel.TitleOf(model.Current), StringComparison.Ordinal);
            probe.DemoTabGone = window.Tabs.DemoTabId is null;
            long gone = Stopwatch.GetTimestamp();
            int count = await Task.Run(() => DemoFolderCount(folder));
            while (count != 0 && Stopwatch.GetElapsedTime(gone) < GoneLimit)
            {
                await Task.Delay(200);
                count = await Task.Run(() => DemoFolderCount(folder));
            }

            probe.DemoFoldersLeft = count;
            probe.FoldersGoneMs = count == 0 ? Ms(gone) : null;
            return probe;
        }

        /// <summary>The demo repository's HEAD, a SHA-256 over <c>git for-each-ref</c> (object and ref name per line)
        /// with the ref count, and its index file's size, modified time and SHA-256: read-only git (no status, no
        /// optional locks), so the probe itself never changes them. Worker thread.</summary>
        private static async Task<GitSnapshotProbe> GitSnapshotAsync(string repo, Preferences preferences)
        {
            var probe = new GitSnapshotProbe();
            try
            {
                Func<string[], Task<string>> run = await FactGitAsync(repo, preferences).ConfigureAwait(false);
                string head = (await run(["rev-parse", "--verify", "HEAD"]).ConfigureAwait(false)).Trim();
                probe.Head = HexId().IsMatch(head) ? head : null;
                string refs = await run(["for-each-ref", "--format=%(objectname) %(refname)"]).ConfigureAwait(false);
                probe.RefCount = refs.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
                probe.RefsDigest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(refs)));
                string index = (await run(["rev-parse", "--git-path", "index"]).ConfigureAwait(false)).Trim();
                var file = new FileInfo(Path.GetFullPath(Path.Combine(repo, index)));
                probe.IndexExists = file.Exists;
                if (file.Exists)
                {
                    probe.IndexSize = file.Length;
                    probe.IndexMtimeTicks = file.LastWriteTimeUtc.Ticks;
                    probe.IndexDigest = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(file.FullName)
                        .ConfigureAwait(false)));
                }
            }
            catch (GitError error)
            {
                probe.Error = $"GitError:{error.Kind}";
            }
            catch (GitExecutableError error)
            {
                probe.Error = $"GitExecutableError:{error.Kind}";
            }
            catch (Exception error)
            {
                probe.Error = error.GetType().Name;
            }

            return probe;
        }

        private static Regex HexId() => new("^[0-9a-f]{40}([0-9a-f]{24})?$", RegexOptions.CultureInvariant);

        private static double Round(double value) => Math.Round(value, 2);

        private static RectBox? Box(Rect? rect) =>
            rect is { } r ? new RectBox(Round(r.X), Round(r.Y), Round(r.Width), Round(r.Height)) : null;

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
                Func<string[], Task<string>> run = await FactGitAsync(repo, preferences).ConfigureAwait(false);

                Task<string> Run(params string[] args) => run(args);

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

        /// <summary>Runs git in <paramref name="repo"/> as the probe's facts are read (<see cref="FactEnvironment"/>), with
        /// the app's git, in the app's job when it can; each call returns git's output. Worker thread.</summary>
        private static async Task<Func<string[], Task<string>>> FactGitAsync(string repo, Preferences preferences)
        {
            GitExecutable git = await GitWarmup.GitAsync(preferences.Get<string>(PrefKey.GitPath)).ConfigureAwait(false);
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
            return async args =>
                (await runner.RunAsync(args, repo, env, timeout: TimeSpan.FromSeconds(30)).ConfigureAwait(false)).Text;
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

        // The accounts section (task 6.2, O1 row e).

        /// <summary>The section's record: enabled only with the GitHub stub (its GitHub kind), the AI stub and the
        /// memory keychain, so no part of it can reach a real host, a provider or a stored key; else why not.</summary>
        private static AccountsProbe AccountsFor()
        {
            string? skipped = !GitHubStub.IsEnabled
                ? $"no {GitHubStub.Flag} YES"
                : GitHubStub.Kind != HostingKind.GitHub
                    ? "the hosting stub serves another host than GitHub"
                    : !AIStub.IsEnabled
                        ? "no -HistqAIStub YES"
                        : !AIKeys.IsInMemory
                            ? "no -HistqKeychain memory"
                            : null;
            return new AccountsProbe { Enabled = skipped is null, Skipped = skipped };
        }

        /// <summary>Runs one part of the section; a failure is recorded in the section (<c>failedPart</c> and its fixed
        /// text or type) and the walk goes on, so rows a-d of the same run stay graded.</summary>
        private async Task PartAsync(AccountsProbe probe, string part, Func<Task> run)
        {
            try
            {
                await run();
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    probe.FailedPart ??= part;
                    probe.Error ??= error is StepFailed ? $"{part}: {error.Message}" : $"{part}: {error.GetType().Name}";
                }
            }
        }

        /// <summary>The model's step list once the section connected GitHub on step <paramref name="index"/>: the steps
        /// up to it must be the ones walked.</summary>
        private static IReadOnlyList<OnboardingModel.Step> StepsAfter(
            OnboardingModel model, IReadOnlyList<OnboardingModel.Step> walked, int index)
        {
            IReadOnlyList<OnboardingModel.Step> now = model.Steps;
            if (now.Count <= index + 1 || !now.Take(index + 1).SequenceEqual(walked.Take(index + 1)))
                throw new StepFailed("the step list changed before the current step");
            return now;
        }

        /// <summary>The GitHub step: the clone step hidden before, a probe profile when the step has none, then Add
        /// GitHub Account and the stub's device flow as the M8 sign-in run drives it; the account on the profile and
        /// on the step, and the clone step shown after GitHub.</summary>
        private async Task ConnectAsync(MainWindow window, OnboardingModel model, WindowManager windows, AccountsProbe probe)
        {
            probe.CloneHiddenBefore = !model.Steps.Contains(OnboardingModel.Step.Clone);
            probe.ConnectedBefore = model.GitHubConnected;
            // Refused before anything changes: no sign-in, no seeded profile, nothing for the clean-up to delete.
            if (probe.ConnectedBefore)
                throw Refuse(probe, "GitHub was connected before the sign-in: the section signs in only on a profile "
                    + "made in this run");
            ProfileLibrary library = windows.ProfileLibrary;
            // The store as it is now (LoadedAsync gives the first read's): the profile step's Next may have added one.
            if (await library.LoadedAsync() is null || library.Store is not { } loaded)
                throw new StepFailed("the profiles were not read");
            if (OnboardingModel.GitHubProfile(loaded) is null)
            {
                Guid id;
                do
                {
                    id = Guid.NewGuid();
                }
                while (id == QaFlags.PersistentProfileId);
                var seeded = new Profile(
                    "Onboarding probe", ProfileColors.Hexes[0], new ProfileIdentity("Histq QA", "qa@histq.invalid"), id: id);
                _ = library.UpdateAsync(latest => latest.Upsert(seeded));
                _seededProfile = id;
                probe.ProfileSeeded = true;
            }

            if (library.Store is not { } store || OnboardingModel.GitHubProfile(store) is not { } profile)
                throw new StepFailed("the GitHub step has no profile");
            // Never the persistent QA profile's records, nor those of a profile that was there before the run: the
            // clean-up deletes every record of this profile. A profile the probe seeded or the profile step's Next added
            // in this run has a new id, so only this run's records can be under it.
            if (profile.Id == QaFlags.PersistentProfileId)
                throw Refuse(probe, "the GitHub step's profile is the persistent QA profile");
            if (profile.Id != _seededProfile)
            {
                if (_profilesAtStart is not { } before)
                    throw Refuse(probe, "the profiles were not read as the walk began: the section signs in only on a "
                        + "profile made in this run");
                if (before.Contains(profile.Id))
                    throw Refuse(probe, "the GitHub step's profile existed before the run: the section signs in only "
                        + "on a profile made in this run");
            }

            _signedProfile = profile.Id;
            _signedCredentials = library.Credentials;

            HostingAddKind kind = HostingAddKind.All.First(each => each.Kind == HostingKind.GitHub
                && string.Equals(each.Host, "github.com", StringComparison.OrdinalIgnoreCase));
            if (!kind.CanSignIn)
                throw new StepFailed("this build has no GitHub client id: its sign-in is not offered");
            Button? add = null;
            if (!await UntilAsync(() => (add = ShownNamed(window, AddAccountName) as Button) is { IsEnabled: true },
                    ShortLimit))
                throw new StepFailed("Add GitHub Account is not shown");

            long start = Stopwatch.GetTimestamp();
            SignInDialog? dialog = null;
            bool opened = false;
            Action<SignInDialog> made = shown =>
            {
                dialog = shown;
                shown.Opened += (_, _) => opened = true;
            };
            SignInDialog.QaOpened += made;
            try
            {
                probe.AddClicked = Invoke(add!);
                probe.DialogOpened = await UntilAsync(() => opened, StepLimit);
            }
            finally
            {
                SignInDialog.QaOpened -= made;
            }

            if (dialog is not { } signIn || !probe.DialogOpened)
                throw new StepFailed("the Add Account dialog did not open");
            try
            {
                if (!signIn.QaSignInEnabled)
                    throw new StepFailed("Sign In is not enabled");
                signIn.QaSignIn();
                await UntilAsync(() => signIn.QaUserCodeShown || signIn.QaClosed || signIn.QaErrorText is not null,
                    StepLimit);
                if (signIn.QaErrorText is not null)
                    throw new StepFailed("the Add Account dialog showed an error before the code");
                probe.UserCodeShown = signIn.QaUserCodeShown;
                if (signIn.QaUserCodeShown)
                {
                    int recordedBefore = BrowserLaunch.Recorded.Count;
                    signIn.QaOpen();
                    // The Click may be raised on a later turn.
                    probe.OpenRecorded = await UntilAsync(
                        () => BrowserLaunch.Recorded.Skip(recordedBefore)
                            .Contains(GitHubStub.VerificationUri, StringComparer.Ordinal),
                        TimeSpan.FromSeconds(2));
                }

                await UntilAsync(() => signIn.QaClosed || signIn.QaErrorText is not null, StepLimit);
                if (signIn.QaErrorText is not null)
                    throw new StepFailed("the Add Account dialog showed an error");
                probe.DialogClosed = signIn.QaClosed;
            }
            finally
            {
                if (!signIn.QaClosed)
                    signIn.Hide();
                // The watchdog (or a crash) cleaned up while the dialog ran: a token stored since is deleted too.
                if (Volatile.Read(ref _finished) == 1)
                    await Task.Run(DeleteSignedCredentials);
            }

            Guid profileId = profile.Id;
            probe.SignedIn = await UntilAsync(
                () => library.Store?.ProfileById(profileId)?.AccountForHost("github.com") is not null, StepLimit);
            probe.SignInMs = Ms(start);
            // The step lists it once the model's Changed refreshed the body.
            probe.AccountListed = await UntilAsync(() => ShownMatching(window, AccountRowName()), ShortLimit);
            probe.GitHubConnected = model.GitHubConnected;
            IReadOnlyList<OnboardingModel.Step> steps = model.Steps;
            int github = IndexOf(steps, OnboardingModel.Step.GitHub);
            int clone = IndexOf(steps, OnboardingModel.Step.Clone);
            probe.CloneShownAfter = clone >= 0;
            probe.CloneAfterGitHub = github >= 0 && clone == github + 1;
        }

        /// <summary>Marks the section refused (its later parts do not run) and returns the failure to throw.</summary>
        private static StepFailed Refuse(AccountsProbe probe, string message)
        {
            probe.ConnectRefused = true;
            return new StepFailed($"refused: {message}");
        }

        /// <summary>The clone step: the form's GitHub list, its first listed repository picked, a folder of the state
        /// folder, the step's Clone clicked, and its outcome (or still running after <see cref="CloneLimit"/>).</summary>
        private async Task CloneAsync(MainWindow window, OnboardingModel model, CloneProbe probe)
        {
            // The card's: the step's body made it as it showed.
            CloneFormView form = model.CloneForm();
            probe.SourceGitHub = form.QaIsGitHubSource;
            long listStart = Stopwatch.GetTimestamp();
            probe.ListLoaded = await UntilAsync(() => form.QaListLoaded, ListLimit);
            probe.ListMs = Ms(listStart);
            probe.ListState = form.QaListState;
            if (!probe.ListLoaded)
                throw new StepFailed("the account's repository list did not load");
            HostingAccount? account = form.QaListAccount;
            probe.Listed = form.QaListed.Count;
            await UntilAsync(() => form.QaShownRepos.Count > 0, ShortLimit);
            IReadOnlyList<HostedCloneRepository> shown = form.QaShownRepos;
            probe.Shown = shown.Count;
            HostedCloneRepository first = shown.FirstOrDefault(repo =>
                    account is null || CloneRepos.CloneRefusal(repo.CloneURL, account) is null)
                ?? throw new StepFailed("the list shows no repository that can be cloned");
            probe.PickedIsHosted = first.CloneURL.StartsWith(GitHubStub.HostedClones + @"\", StringComparison.Ordinal);
            form.QaPickRepo(first);
            probe.PickTaken = form.QaPickedId == first.Id;

            string parent = Path.Combine(_stateRoot, CloneParent);
            await Task.Run(() => Directory.CreateDirectory(parent));
            form.QaSetLocation(parent, CloneName);
            _cloneForm = form;
            _cloneFolder = Path.Combine(parent, CloneName);
            Button? clone = null;
            probe.CloneEnabled = await UntilAsync(
                () => (clone = ShownNamed(window, "Clone") as Button) is { IsEnabled: true }, ShortLimit);
            if (!probe.CloneEnabled)
                throw new StepFailed("the clone step's Clone is not enabled");

            long start = Stopwatch.GetTimestamp();
            probe.Started = Invoke(clone!) && await UntilAsync(() => form.IsBusy || form.QaOutcome is not null, ShortLimit);
            if (!probe.Started)
                throw new StepFailed("the clone did not start");
            probe.Finished = await UntilAsync(() => form.QaOutcome is not null, CloneLimit);
            probe.Outcome = form.QaOutcome;
            probe.ElapsedMs = probe.Finished ? Ms(start) : null;
            probe.RunningAtStep = form.IsBusy;
            string folder = _cloneFolder;
            probe.PendingAtStep = model.PendingClones.Any(pending => SameFolder(pending, folder));
        }

        /// <summary>After Start using: the clone that went through opened in a tab (and is in the recent repos), or
        /// the one still running went on in a Welcome tab, which opens it once it is done.</summary>
        private async Task ClonedOpenedAsync(MainWindow window, WindowManager windows, CloneProbe probe)
        {
            if (_cloneForm is not { } form || _cloneFolder is not { } folder)
                return;
            bool Opened() => window.Tabs.Tabs.Any(tab => tab.Path is { } path && SameFolder(path, folder));
            long start = Stopwatch.GetTimestamp();
            if (probe.PendingAtEnd)
            {
                probe.OpenedInTab = await UntilAsync(Opened, OpenLimit);
                probe.OpenMs = probe.OpenedInTab ? Ms(start) : null;
                probe.InRecents = windows.RecentRepos.Paths.Any(path => SameFolder(path, folder));
                return;
            }

            if (!probe.RunningAtEnd)
                return;
            // AdoptWelcomeClone selects the Welcome tab it hands the form to.
            probe.AdoptedByWelcome = window.Tabs.SelectedTabId is { } selected
                && window.Tabs.Tabs.FirstOrDefault(tab => tab.Id == selected) is { Path: null, IsDemo: false }
                && ReferenceEquals(window.QaWelcomeIfAny(selected)?.Form, form);
            if (!probe.AdoptedByWelcome)
            {
                // It ended between the check and Start using: then the onboarding opened it as a pending clone.
                probe.OpenedInTab = await UntilAsync(Opened, OpenLimit);
                probe.OpenMs = probe.OpenedInTab ? Ms(start) : null;
                return;
            }

            probe.OpenedAfterAdoption = await UntilAsync(Opened, CloneLimit);
            probe.OpenMs = probe.OpenedAfterAdoption ? Ms(start) : null;
        }

        /// <summary>The AI step: the provider's seeded key removed (memory store only), the fake key typed into the key
        /// box and Save clicked; the box emptied, the key stored, and the memory store read back and compared in
        /// memory.</summary>
        private static async Task SaveKeyAsync(MainWindow window, AIKeyProbe probe)
        {
            probe.MemoryKeychain = AIKeys.IsInMemory;
            // The section runs only with the memory store; never remove or write a real key.
            if (!AIKeys.IsInMemory)
                throw new StepFailed("the AI key store is not the memory one");
            AISetup setup = AISetup.Shared;
            probe.ShowFeatures = setup.ShowFeatures;
            if (!setup.ShowFeatures)
                setup.SetShowFeatures(true);
            AIProvider provider = setup.Provider;
            if (!provider.RequiresApiKey)
            {
                provider = AIProviders.All.First(each => each.RequiresApiKey);
                setup.SetProvider(provider);
                probe.ProviderSet = true;
            }

            probe.Provider = provider.RawValue;
            probe.KeysLoaded = await UntilAsync(() => setup.KeysLoaded, StepLimit);
            if (!probe.KeysLoaded)
                throw new StepFailed("the AI keys were not read");
            // The stub seeded the fake key for every provider: removed first, so the box shows and the save is real.
            await setup.RemoveKeyAsync(provider);
            probe.KeyGoneBeforeSave = await AIKeys.KeyAsync(provider) is null;

            PasswordBox? shownBox = null;
            probe.KeyBoxShown = await UntilAsync(() => (shownBox = ShownKeyBox(window)) is not null, ShortLimit);
            if (shownBox is not { } box)
                throw new StepFailed("the AI step's key box is not shown");
            box.Password = AIStub.FakeKey;
            Button? save = null;
            probe.SaveEnabled = await UntilAsync(() => (save = ShownButton(window, "Save")) is { IsEnabled: true },
                FrameLimit);
            if (!probe.SaveEnabled)
            {
                box.Password = string.Empty;
                throw new StepFailed("the AI step's Save is not enabled");
            }

            long start = Stopwatch.GetTimestamp();
            probe.SaveClicked = Invoke(save!);
            // The Click may be raised on a later turn; Save empties the box before it awaits.
            probe.KeyBoxEmptied = await UntilAsync(() => box.Password.Length == 0, FrameLimit);
            probe.Saved = await UntilAsync(
                () => setup.KeyStored.TryGetValue(provider, out bool stored) && stored, StepLimit);
            probe.SaveMs = probe.Saved ? Ms(start) : null;
            await QaTabProbes.FramesAsync(1);
            probe.SavedShown = ShownNamed(window, "API key saved") is not null;
            // Compared in memory; only the boolean is kept.
            probe.KeyStoredInMemoryKeychain = AIKeys.IsInMemory
                && string.Equals(await AIKeys.KeyAsync(provider), AIStub.FakeKey, StringComparison.Ordinal);
        }

        /// <summary>The stubs' request counters at the end of the run.</summary>
        private static RequestsProbe Requests() => new()
        {
            AiAnswered = AIStub.Answered,
            AiNonStub = AIStub.NonStub,
            HostingAnswered = GitHubStub.Ledger.Answered,
            HostingNonStub = GitHubStub.Ledger.NonStub,
            HostingRefused = GitHubStub.Ledger.Refused,
            HostingBypassed = GitHubStub.Ledger.Bypassed,
            ForeignToken = GitHubStub.Ledger.ForeignToken,
            BrowserLaunched = BrowserLaunch.Launched,
        };

        /// <summary>Deletes the Credential Manager records of the profile the sign-in added its account to (once, any
        /// thread, every exit path): Credential Manager is per Windows user, so nothing of a stub run may stay. Records
        /// the count deleted and left.</summary>
        private void CleanupCredentials()
        {
            if (_signedCredentials is null || Interlocked.Exchange(ref _cleaned, 1) == 1)
                return;
            DeleteSignedCredentials();
        }

        /// <summary>Deletes the signed profile's records and records the counts (any thread; also run again once the
        /// sign-in dialog closed after the watchdog's clean-up).</summary>
        private void DeleteSignedCredentials()
        {
            if (_signedCredentials is not { } credentials)
                return;
            Guid id = _signedProfile;
            int? deleted = null;
            int? left = null;
            int? win32 = null;
            try
            {
                deleted = credentials.DeleteProfile(id);
                left = credentials.List().Count(target => target.ProfileId == id);
            }
            catch (Win32Exception error)
            {
                win32 = error.NativeErrorCode;
            }

            lock (_gate)
            {
                if (_accounts is { } accounts)
                {
                    accounts.CredentialsDeleted = deleted;
                    accounts.CredentialsLeft = left;
                    accounts.CleanupWin32Error = win32;
                }
            }
        }

        /// <summary>An account row of the GitHub step (its automation name, AccountRow).</summary>
        private static Regex AccountRowName() => new(", connected$", RegexOptions.CultureInvariant);

        private static int IndexOf(IReadOnlyList<OnboardingModel.Step> steps, OnboardingModel.Step step)
        {
            for (int i = 0; i < steps.Count; i++)
            {
                if (steps[i] == step)
                    return i;
            }

            return -1;
        }

        /// <summary>The AI step's key box when it shows.</summary>
        private static PasswordBox? ShownKeyBox(MainWindow window) =>
            CardOf(window) is { } card
                ? Descendants(card).OfType<PasswordBox>().FirstOrDefault(box => IsShown(box, card))
                : null;

        /// <summary>A shown button of the card whose content is <paramref name="text"/> (Settings rows' buttons have no
        /// automation name).</summary>
        private static Button? ShownButton(MainWindow window, string text) =>
            CardOf(window) is { } card
                ? Descendants(card).OfType<Button>().FirstOrDefault(button =>
                    button.Content is string content && string.Equals(content, text, StringComparison.Ordinal)
                    && IsShown(button, card))
                : null;

        private static bool SameFolder(string a, string b)
        {
            try
            {
                return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        /// <summary>Polls <paramref name="done"/> (on the UI thread) until it holds or <paramref name="limit"/>
        /// passed; whether it held.</summary>
        private static async Task<bool> UntilAsync(Func<bool> done, TimeSpan limit)
        {
            long start = Stopwatch.GetTimestamp();
            while (!done())
            {
                if (Stopwatch.GetElapsedTime(start) >= limit)
                    return false;
                await Task.Delay(50);
            }

            return true;
        }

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
            // The watchdog and crash paths too: the sign-in's token never stays in Credential Manager.
            CleanupCredentials();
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

            // Best effort: a token the sign-in stored while the file was written (a watchdog mid-sign-in).
            DeleteSignedCredentials();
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

            /// <summary>The steps shown as the walk began (before the accounts section).</summary>
            public List<string>? StepListAtStart { get; set; }

            /// <summary>The steps as walked: the expected actions follow it.</summary>
            public List<string>? StepList { get; set; }

            /// <summary><see cref="OnboardingModel.GitHubConnected"/> as the walk began and before Start using (row c
            /// grades the clone step's place in the step lists against them).</summary>
            public bool? GitHubConnectedAtStart { get; set; }
            public bool? GitHubConnectedAtEnd { get; set; }
            public List<ActionProbe> Actions { get; set; } = [];
            public List<RefusalProbe> Refusals { get; set; } = [];
            public GitProbe? Git { get; set; }
            public DemoProbe? Demo { get; set; }
            public FinishProbe? Finish { get; set; }
            public SkipAllProbe? SkipAll { get; set; }
            public bool GlobalConfigPresent { get; set; }
            public bool? GlobalConfigUnchanged { get; set; }
            public int? BrowserLaunched { get; set; }
            public AccountsProbe? Accounts { get; set; }

            /// <summary>The tour's spotlight showed its first stop when the walk went on from the tour step
            /// (INFO).</summary>
            public bool? TourSpotlightShown { get; set; }
        }

        /// <summary>The accounts section (task 6.2, O1 row e).</summary>
        private sealed class AccountsProbe
        {
            public bool Enabled { get; set; }

            /// <summary>Why the section did not run (a fixed text); null when it ran.</summary>
            public string? Skipped { get; set; }

            /// <summary>The first part that could not run, and its fixed text or exception type.</summary>
            public string? FailedPart { get; set; }
            public string? Error { get; set; }

            [JsonIgnore]
            public bool ConnectRan { get; set; }

            /// <summary>The GitHub part refused to sign in (connected before, or a profile that was there before the
            /// run): the clone and AI parts do not run.</summary>
            [JsonIgnore]
            public bool ConnectRefused { get; set; }

            public bool CloneHiddenBefore { get; set; }
            public bool ConnectedBefore { get; set; }
            public bool ProfileSeeded { get; set; }
            public bool AddClicked { get; set; }
            public bool DialogOpened { get; set; }
            public bool UserCodeShown { get; set; }
            public bool OpenRecorded { get; set; }
            public bool DialogClosed { get; set; }
            public bool SignedIn { get; set; }
            public double? SignInMs { get; set; }
            public bool AccountListed { get; set; }
            public bool GitHubConnected { get; set; }
            public bool CloneShownAfter { get; set; }
            public bool CloneAfterGitHub { get; set; }
            public CloneProbe? Clone { get; set; }
            public AIKeyProbe? AiKey { get; set; }
            public RequestsProbe? Requests { get; set; }
            public int? CredentialsDeleted { get; set; }
            public int? CredentialsLeft { get; set; }
            public int? CleanupWin32Error { get; set; }
        }

        /// <summary>The clone step's clone and where it went.</summary>
        private sealed class CloneProbe
        {
            public bool SourceGitHub { get; set; }
            public bool ListLoaded { get; set; }
            public double? ListMs { get; set; }
            public string? ListState { get; set; }
            public int Listed { get; set; }
            public int Shown { get; set; }
            public bool PickedIsHosted { get; set; }
            public bool PickTaken { get; set; }
            public bool CloneEnabled { get; set; }
            public bool Started { get; set; }
            public bool Finished { get; set; }

            /// <summary>The outcome's kind (Cloned, Failed, Stopped); null while it runs.</summary>
            public string? Outcome { get; set; }
            public double? ElapsedMs { get; set; }
            public bool RunningAtStep { get; set; }
            public bool PendingAtStep { get; set; }
            public bool PendingAtEnd { get; set; }
            public bool RunningAtEnd { get; set; }
            public bool OpenedInTab { get; set; }
            public bool InRecents { get; set; }
            public bool AdoptedByWelcome { get; set; }
            public bool OpenedAfterAdoption { get; set; }
            public double? OpenMs { get; set; }
        }

        /// <summary>The AI step's key: booleans only, never the key.</summary>
        private sealed class AIKeyProbe
        {
            public bool MemoryKeychain { get; set; }
            public string? Provider { get; set; }
            public bool ProviderSet { get; set; }
            public bool ShowFeatures { get; set; }
            public bool KeysLoaded { get; set; }
            public bool KeyGoneBeforeSave { get; set; }
            public bool KeyBoxShown { get; set; }
            public bool SaveEnabled { get; set; }
            public bool SaveClicked { get; set; }
            public bool KeyBoxEmptied { get; set; }
            public bool Saved { get; set; }
            public double? SaveMs { get; set; }
            public bool SavedShown { get; set; }
            public bool KeyStoredInMemoryKeychain { get; set; }
        }

        /// <summary>The stubs' request counters (non-nullable: a 0 is written).</summary>
        private sealed class RequestsProbe
        {
            public long AiAnswered { get; set; }
            public long AiNonStub { get; set; }
            public int HostingAnswered { get; set; }
            public int HostingNonStub { get; set; }
            public int HostingRefused { get; set; }
            public int HostingBypassed { get; set; }
            public int ForeignToken { get; set; }
            public int BrowserLaunched { get; set; }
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
        /// <summary>The tour run (task 7.5): rects in RootGrid's coordinates, in effective pixels (2 decimals).</summary>
        private sealed class TourProbe
        {
            /// <summary>The layer's padding between a target and its hole (SpotlightPlacement.HolePadding).</summary>
            public double HolePadding { get; set; }

            /// <summary>The <c>tour:&lt;id&gt;</c> launch's stop id ("unknown" for an id no target has); null for
            /// <c>tour</c>.</summary>
            public string? LaunchStop { get; set; }

            public string? StartStep { get; set; }
            public string? DemoStatus { get; set; }
            public double? Scale { get; set; }

            /// <summary>The window's outer top-left on the screen (physical pixels), for comparing with UI Automation
            /// boxes.</summary>
            public PointBox? WindowPosition { get; set; }

            public TourContextProbe? Context { get; set; }

            /// <summary>The stop ids for the context, in tour order (TourStops.Stops, as the tour reads them).</summary>
            public List<string>? StopList { get; set; }

            public string? FirstStop { get; set; }
            public int? FirstIndex { get; set; }
            public GitSnapshotProbe? GitBefore { get; set; }
            public List<TourStopProbe> Stops { get; set; } = [];
            public TourResizeProbe? Resize { get; set; }

            /// <summary>Before Done on the last stop.</summary>
            public GitSnapshotProbe? GitAfter { get; set; }

            /// <summary>The popover button that left the tour (Done on the last stop) and its ms.</summary>
            public string? LeftBy { get; set; }
            public double? LeftMs { get; set; }
            public TourFinishProbe? Finish { get; set; }
            public TourBackProbe? BackFromFirst { get; set; }
        }

        private sealed class TourContextProbe
        {
            public string? Layout { get; set; }
            public string? TabPosition { get; set; }

            public bool ShowsAI { get; set; }

            public bool HasWorkspace { get; set; }
        }

        private sealed class TourStopProbe
        {
            public string? StopId { get; set; }
            public int Index { get; set; }
            public int Count { get; set; }
            public RectBox? TargetRect { get; set; }
            public RectBox? HoleRect { get; set; }
            public RectBox? PopoverRect { get; set; }

            /// <summary>SpotlightTargets.RectOf read again on a later frame.</summary>
            public RectBox? RectAgain { get; set; }

            /// <summary>The target's single element through TransformToVisual; null for the WIP row or several
            /// parts.</summary>
            public RectBox? ElementRect { get; set; }

            public int ElementParts { get; set; }

            /// <summary>The popover's own bounds through TransformToVisual.</summary>
            public RectBox? PopoverActual { get; set; }

            public SizeBox? WindowSize { get; set; }
            public string? ContextLayout { get; set; }
            public string? ContextTabPosition { get; set; }
            public bool Settled { get; set; }
            public int SettleFrames { get; set; }
            public double SettleMs { get; set; }

            /// <summary>Next on this stop until the next stop showed.</summary>
            public double? NextMs { get; set; }
        }

        private sealed class TourResizeProbe
        {
            public string? StopId { get; set; }
            public bool MaximizedAtStart { get; set; }
            public SizeBox? Original { get; set; }
            public TourStopProbe? Smaller { get; set; }
            public TourStopProbe? Restored { get; set; }
            public bool? Remaximized { get; set; }
        }

        private sealed class TourFinishProbe
        {
            public string? Step { get; set; }
            public bool Reached { get; set; }
            public bool LayerHidden { get; set; }
            public bool CardTitleOk { get; set; }
            public bool DemoTabGone { get; set; }
        }

        private sealed class TourBackProbe
        {
            public string? RestartStep { get; set; }
            public string? FirstStop { get; set; }
            public int? FirstIndex { get; set; }
            public string? ExpectedStep { get; set; }
            public int DemoFoldersBefore { get; set; }
            public bool DemoTabBefore { get; set; }
            public double? LeftMs { get; set; }
            public string? StepAfter { get; set; }
            public string? StepAtHide { get; set; }
            public bool LayerHidden { get; set; }
            public bool CardShown { get; set; }
            public bool CardTitleOk { get; set; }
            public bool DemoTabGone { get; set; }
            public int DemoFoldersLeft { get; set; }
            public double? FoldersGoneMs { get; set; }
        }

        private sealed class GitSnapshotProbe
        {
            public string? Head { get; set; }
            public string? RefsDigest { get; set; }
            public int? RefCount { get; set; }
            public bool? IndexExists { get; set; }
            public long? IndexSize { get; set; }
            public long? IndexMtimeTicks { get; set; }
            public string? IndexDigest { get; set; }
            public string? Error { get; set; }
        }

        private sealed record RectBox(double X, double Y, double W, double H);

        private sealed record SizeBox(double W, double H);

        private sealed record PointBox(int X, int Y);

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
            public TourProbe? Tour { get; set; }
            public List<string> Stages { get; set; } = [];
        }
    }

    /// <summary>What the onboarding probe reads of a window's Welcome tabs.</summary>
    public sealed partial class MainWindow
    {
        /// <summary>The state of Welcome tab <paramref name="tabId"/> when it has one; never makes one (unlike
        /// <see cref="WelcomeFor"/>). UI thread.</summary>
        internal global::Histq.App.Welcome.WelcomeState? QaWelcomeIfAny(Guid tabId) =>
            _welcomes.TryGetValue(tabId, out global::Histq.App.Welcome.WelcomeState? state) ? state : null;
    }
}
#endif
