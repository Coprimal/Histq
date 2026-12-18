// The first-run onboarding of one window: the current step with Back / Next / skip, the appearance picks (written
// through the same WindowManager setters Settings › Appearance uses), and the tour's demo repository (made with git off
// the UI thread only when the tour step is entered, opened in the window's demo tab, closed and removed off the UI
// thread when the tour is left or the onboarding ends). The window actions it needs are injected, so it never depends
// on MainWindow. Ported from App/Onboarding/OnboardingModel.swift at dc864cb.
//
// Not ported in this phase: the GitHub, Clone and AI steps (phase 6 makes them available, see Available), the clone
// step's pending clones (phase 6), and the tour's spotlight stops (phase 7: startTour, nextStop, previousStop). Until
// then the tour step creates the demo, opens it in the demo tab under the card, and Next leaves it.
using System.ComponentModel;
using System.Diagnostics;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.Core;
using Histq.Platform.SystemServices;

namespace Histq.App.Onboarding;

/// <summary>
/// One window's onboarding (<see cref="MainWindow.Onboarding"/>): its steps, the appearance picks and the tour's demo.
/// Made and ended by <see cref="WindowManager.StartOnboarding"/> / <see cref="WindowManager.EndOnboarding"/>. Every
/// member runs on the window's UI thread; git and disk work run on workers, and <see cref="Changed"/> is raised on the
/// UI thread after each change the card shows.
/// </summary>
internal sealed class OnboardingModel
{
    /// <summary>The steps, in the order the card walks them (those <see cref="IsShown"/> keeps).</summary>
    internal enum Step
    {
        Welcome,
        Git,
        Profile,
        GitHub,
        Clone,
        AI,
        TabPosition,
        Layout,
        Avatars,
        RowHeight,
        LaneColors,
        FadeWorktrees,
        Tour,
        Finish,
    }

    /// <summary>Where the tour's demo repository is.</summary>
    internal enum DemoStatus
    {
        Idle,
        Creating,

        /// <summary>Made, and opened in the demo tab.</summary>
        Ready,

        /// <summary>Could not be made: <see cref="DemoFailure"/> says why.</summary>
        Failed,
    }

    /// <summary>The steps this build has: the GitHub, Clone and AI steps join in phase 6 (taken out of this list), so a
    /// real first run never shows a step that does nothing.</summary>
    private static readonly IReadOnlySet<Step> Available =
        Enum.GetValues<Step>().Except([Step.GitHub, Step.Clone, Step.AI]).ToHashSet();

    /// <summary>The <c>-HistqOnboarding &lt;step&gt;</c> ids, the Mac's raw values (OnboardingModel.Step).</summary>
    private static readonly IReadOnlyDictionary<string, Step> LaunchIds =
        new Dictionary<string, Step>(StringComparer.Ordinal)
    {
        ["welcome"] = Step.Welcome,
        ["git"] = Step.Git,
        ["profile"] = Step.Profile,
        ["github"] = Step.GitHub,
        ["clone"] = Step.Clone,
        ["ai"] = Step.AI,
        ["tabPosition"] = Step.TabPosition,
        ["layout"] = Step.Layout,
        ["avatars"] = Step.Avatars,
        ["rowHeight"] = Step.RowHeight,
        ["laneColors"] = Step.LaneColors,
        ["fadeWorktrees"] = Step.FadeWorktrees,
        ["tour"] = Step.Tour,
        ["finish"] = Step.Finish,
    };

    private readonly WindowManager _manager;
    private readonly StatePaths _paths;

    /// <summary>Opens the demo repository's folder in the window's demo tab; false when the window is gone.</summary>
    private readonly Func<string, bool> _openDemo;

    private readonly Action _closeDemo;

    /// <summary>Hands the window back (<see cref="WindowManager.EndOnboarding"/>).</summary>
    private readonly Action _end;

    /// <summary>Asks before Skip onboarding with the window's dialog; true when confirmed.</summary>
    private readonly Func<Task<bool>> _confirmSkipAll;

    /// <summary>The launch's sweep of earlier runs' demos (<see cref="WindowManager.LeftoverSweep"/>): the demo is made
    /// only once it is done, so the sweep never deletes it.</summary>
    private readonly Task _leftoverSweep;

    /// <summary>Stops the demo's creation in flight; null when none runs.</summary>
    private CancellationTokenSource? _demoCreation;

    /// <summary>The worker making the demo (it removes a half-built one itself once cancelled); null when none
    /// ran.</summary>
    private Task? _making;

    /// <summary>The demo made and opened, with the parent it was made in; null when none.</summary>
    private MadeDemo? _demo;

    /// <summary>The picks as last written (the live values at start): applying writes only what changed since, so a
    /// change made in Settings meanwhile is kept.</summary>
    private OnboardingAppearance _appliedBase;

    private OnboardingAppearance _appearance;
    private bool _gitMissing;
    private bool _ended;
    private bool _confirmingSkip;

    /// <param name="manager">The app's windows: the appearance setters and <see cref="PrefKey.OnboardingDone"/>.</param>
    /// <param name="paths">The state folder; the demo is made in its <c>Onboarding</c> folder.</param>
    /// <param name="openDemo">Opens a demo repository in the window's demo tab; false when the window is gone.</param>
    /// <param name="closeDemo">Closes the window's demo tab.</param>
    /// <param name="end">Hands the window back once the onboarding ended.</param>
    /// <param name="confirmSkipAll">The Skip onboarding confirmation; true when confirmed.</param>
    /// <param name="leftoverSweep">The launch's demo sweep, awaited before the demo is made; it never faults.</param>
    internal OnboardingModel(
        WindowManager manager, StatePaths paths, Func<string, bool> openDemo, Action closeDemo, Action end,
        Func<Task<bool>> confirmSkipAll, Task leftoverSweep)
    {
        _manager = manager;
        _paths = paths;
        _openDemo = openDemo;
        _closeDemo = closeDemo;
        _end = end;
        _confirmSkipAll = confirmSkipAll;
        _leftoverSweep = leftoverSweep;
        _appearance = OnboardingAppearance.Live(manager);
        _appliedBase = _appearance;
    }

    /// <summary>The card shows another step, demo state, pick or note. UI thread.</summary>
    internal event Action? Changed;

    internal Step Current { get; private set; } = Step.Welcome;

    /// <summary>The steps the card walks now, for its progress dots and Back / Next.</summary>
    internal IReadOnlyList<Step> Steps => [.. Enum.GetValues<Step>().Where(IsShown)];

    /// <summary>The current step's position in <see cref="Steps"/>; for a step that just hid, the count of shown steps
    /// before it.</summary>
    internal int Index => Enum.GetValues<Step>().TakeWhile(step => step != Current).Count(IsShown);

    /// <summary>Back has a step to go to (not on the first one).</summary>
    internal bool CanGoBack => ShownBefore(Current) is not null;

    /// <summary>The current step's title, for the card's header.</summary>
    internal string Title => TitleOf(Current);

    internal DemoStatus Demo { get; private set; }

    /// <summary>Why the demo could not be made (git's last error line, sanitized); null unless
    /// <see cref="DemoStatus.Failed"/>.</summary>
    internal string? DemoFailure { get; private set; }

    /// <summary>The tour is on its way: its demo is being made and opened. Skip onboarding waits meanwhile, as the demo
    /// tab's opening would come under its confirmation. Phase 7 keeps it true until the spotlight starts (the Mac's
    /// tourStarting); with no spotlight yet, the tour step stays open once its demo shows.</summary>
    internal bool TourStarting => Current == Step.Tour && Demo == DemoStatus.Creating;

    /// <summary>Set when no usable git was found (by the git step's check, or when the tour could not resolve git).</summary>
    internal bool GitMissing
    {
        get => _gitMissing;
        set
        {
            if (_gitMissing == value)
                return;
            _gitMissing = value;
            RaiseChanged();
        }
    }

    /// <summary>The tour can run: it needs git to make its demo repository.</summary>
    internal bool TourAvailable => !GitMissing;

    /// <summary>Why the tour is unavailable, for the tour step's card; null when it is available.</summary>
    internal string? TourNote => TourAvailable
        ? null
        : "The tour needs git to make its demo repository, and no usable git was found. Install Git for Windows or "
          + "choose a git in Settings › General.";

    /// <summary>The profile step's draft writes its profile (task 2.3 sets it); <see cref="Next"/> on that step calls
    /// it. Null: nothing to write.</summary>
    internal Action? CommitProfile { get; set; }

    /// <summary>The appearance steps' picks, from the live values when the onboarding starts. Picking leaves the window
    /// alone; <see cref="ApplyAppearance"/> writes them when the tour opens its demo and on Start using.</summary>
    internal OnboardingAppearance Appearance
    {
        get => _appearance;
        set
        {
            if (_appearance == value)
                return;
            _appearance = value;
            RaiseChanged();
        }
    }

    /// <summary>A pick has not been written yet (Skip onboarding warns it is lost).</summary>
    internal bool HasUnappliedAppearance => _appearance != _appliedBase;

    /// <summary>Start using runs: the picks are written and the card waits for the window to lay them out.</summary>
    internal bool IsFinishing { get; private set; }

    /// <summary>The onboarding ended (finished or skipped); nothing changes any more.</summary>
    internal bool IsEnded => _ended;

    /// <summary>The <c>-HistqOnboarding tour:&lt;id&gt;</c> stop the tour starts at; phase 7 reads it.</summary>
    internal string? StartStop { get; private set; }

    /// <summary>The card's title for <paramref name="step"/> (OnboardingCard.swift at dc864cb).</summary>
    internal static string TitleOf(Step step) => step switch
    {
        Step.Welcome => "Welcome to Histq",
        Step.Git => "Git",
        Step.Profile => "Your profile",
        Step.GitHub => "GitHub",
        Step.Clone => "Clone a Repository",
        Step.AI => "AI features",
        Step.TabPosition => "Tab position",
        Step.Layout => "Layout",
        Step.Avatars => "Commit avatars",
        Step.RowHeight => "Row height",
        Step.LaneColors => "Lane colors",
        Step.FadeWorktrees => "Other worktrees",
        Step.Tour => "A quick tour",
        _ => "You're all set",
    };

    /// <summary>The step a <c>-HistqOnboarding &lt;step&gt;</c> id names; null for an id this build does not
    /// know.</summary>
    internal static Step? FromLaunchId(string id) => LaunchIds.TryGetValue(id, out Step step) ? step : null;

    /// <summary>Whether the card walks <paramref name="step"/>: one this build has (<see cref="Available"/>). Phase 6
    /// adds the Mac's rule that the clone step shows only while the GitHub step's profile has an account.</summary>
    internal static bool IsShown(Step step) => Available.Contains(step);

    // Navigation.

    /// <summary>Opens the onboarding at <paramref name="step"/>, or the next shown one when it is hidden; on the tour,
    /// at the stop <paramref name="stop"/> names (phase 7).</summary>
    internal void Start(Step step = Step.Welcome, string? stop = null)
    {
        StartStop = stop;
        GoTo(IsShown(step) ? step : ShownAfter(step) ?? Step.Finish);
    }

    /// <summary>Applies the current step (the profile step writes its profile), then the next step; on the last one,
    /// finishes.</summary>
    internal void Next()
    {
        if (_ended)
            return;
        if (Current == Step.Profile)
            CommitProfile?.Invoke();
        Advance();
    }

    /// <summary>The previous step; nothing on the first one.</summary>
    internal void Back()
    {
        if (ShownBefore(Current) is { } previous)
            GoTo(previous);
    }

    /// <summary>Leaves the current step without applying it.</summary>
    internal void SkipStep()
    {
        if (!_ended)
            Advance();
    }

    /// <summary>Skip onboarding: asks first (<c>confirmSkipAll</c>), and ends the onboarding from any step only once
    /// confirmed. Nothing while the tour's demo is being made, or while it asks already.</summary>
    internal void RequestSkipAll()
    {
        if (_ended || TourStarting || _confirmingSkip)
            return;
        _ = ConfirmSkipAllAsync();
    }

    /// <summary>The finish step's Start using: writes the picks, then finishes once the window has laid them out (a new
    /// layout or tab position moves it), so the card never closes over a window still changing. Runs once.</summary>
    internal void StartUsing()
    {
        if (Current != Step.Finish || IsFinishing || _ended)
            return;
        IsFinishing = true;
        RaiseChanged();
        // Nothing new to write: nothing to wait for.
        if (!HasUnappliedAppearance)
        {
            Close();
            return;
        }

        ApplyAppearance();
        _ = FinishAfterLayoutAsync();
    }

    /// <summary>
    /// Writes each appearance pick changed since the last apply (or the start) through the setters Settings ›
    /// Appearance uses (<see cref="WindowManager.SetTabPosition"/>, <see cref="WindowManager.SetLayoutPreset"/> and the
    /// others, each saved with <see cref="WindowManager.SetPreference"/>), so every window follows as it does there. The
    /// others are left as they are, which keeps a change made in Settings during the onboarding.
    /// </summary>
    internal void ApplyAppearance()
    {
        OnboardingAppearance picks = _appearance;
        OnboardingAppearance applied = _appliedBase;
        if (picks.TabPosition != applied.TabPosition)
            _manager.SetTabPosition(picks.TabPosition);
        // Only for another preset than the live one: choosing Focus while in Focus would switch back to the preset
        // before it.
        if (picks.Layout != applied.Layout && picks.Layout != _manager.CurrentLayoutPreset)
            _manager.SetLayoutPreset(picks.Layout);
        if (!string.Equals(picks.AvatarMode, applied.AvatarMode, StringComparison.Ordinal))
            _manager.SetAvatarMode(picks.AvatarMode);
        if (!string.Equals(picks.RowDensity, applied.RowDensity, StringComparison.Ordinal))
            _manager.SetRowDensity(picks.RowDensity);
        if (!string.Equals(picks.LaneColors, applied.LaneColors, StringComparison.Ordinal))
            _manager.SetLaneColors(picks.LaneColors);
        if (picks.FadesWorktrees != applied.FadesWorktrees)
            _manager.SetFadeOtherWorktrees(picks.FadesWorktrees);
        _appliedBase = picks;
    }

    /// <summary>
    /// Closes the demo tab and removes the demo repository off the UI thread (a creation in flight is cancelled and
    /// cleans up after itself). Also for ending the onboarding without marking it done
    /// (<see cref="WindowManager.EndOnboarding"/>). Returns the removal together with the cancelled creation's worker,
    /// which a closing window waits for, bounded; completed when there is none. The worker may end cancelled: wait
    /// through <see cref="Task.WhenAny(Task[])"/>, never await it directly.
    /// </summary>
    internal Task DiscardDemo()
    {
        Task pending = StopCreation();
        if (_demo is { } made)
        {
            _demo = null;
            // The tab first, so its session lets go of the folder before it is deleted.
            _closeDemo();
            pending = Task.WhenAll(pending, Remove(made));
        }

        if (Demo == DemoStatus.Idle && DemoFailure is null)
            return pending;
        Demo = DemoStatus.Idle;
        DemoFailure = null;
        RaiseChanged();
        return pending;
    }

    /// <summary>
    /// The window closed with the onboarding still on it (a close that did not end it first, such as Close Workspace
    /// from another window of its workspace): it ends, nothing shown or marked done, the demo's creation stops and its
    /// folder is removed off the UI thread; no tab is closed (the window is gone). A removal cut short by the process
    /// exiting is left to the next launch's sweep.
    /// </summary>
    internal void Abandon()
    {
        _ended = true;
        _ = StopCreation();
        if (_demo is { } made)
        {
            _demo = null;
            _ = Remove(made);
        }
    }

    /// <summary>Cancels the demo's creation in flight; its worker (completed when none runs).</summary>
    private Task StopCreation()
    {
        _demoCreation?.Cancel();
        _demoCreation = null;
        Task making = _making ?? Task.CompletedTask;
        _making = null;
        return making;
    }

    private void Advance()
    {
        if (ShownAfter(Current) is { } next)
            GoTo(next);
        else
            Close();
    }

    private void GoTo(Step step)
    {
        if (_ended)
            return;
        if (Current == Step.Tour && step != Step.Tour)
            _ = DiscardDemo();
        Current = step;
        if (step == Step.Tour)
            CreateDemo();
        RaiseChanged();
    }

    /// <summary>The first shown step after <paramref name="step"/> (whether it shows or not); null after the last.</summary>
    private static Step? ShownAfter(Step step) =>
        Enum.GetValues<Step>().SkipWhile(other => other != step).Skip(1).Where(IsShown).Select(other => (Step?)other)
            .FirstOrDefault();

    /// <summary>The last shown step before <paramref name="step"/>; null before the first.</summary>
    private static Step? ShownBefore(Step step) =>
        Enum.GetValues<Step>().TakeWhile(other => other != step).Where(IsShown).Select(other => (Step?)other)
            .LastOrDefault();

    /// <summary>Marks the onboarding done, closes the demo and hands the window back. Runs once.</summary>
    private void Close()
    {
        if (_ended)
            return;
        _ended = true;
        _ = _manager.SetPreference(PrefKey.OnboardingDone, true);
        _ = DiscardDemo();
        _end();
    }

    private async Task ConfirmSkipAllAsync()
    {
        _confirmingSkip = true;
        try
        {
            if (await _confirmSkipAll())
                Close();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Skip onboarding", error);
        }
        finally
        {
            _confirmingSkip = false;
        }
    }

    private async Task FinishAfterLayoutAsync()
    {
        try
        {
            await Task.Delay(300);
            Close();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Onboarding Start using", error);
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("OnboardingModel.Changed", error);
        }
    }

    // The demo repository.

    private void CreateDemo()
    {
        if (!TourAvailable || Demo != DemoStatus.Idle)
            return;
        Demo = DemoStatus.Creating;
        var creation = new CancellationTokenSource();
        _demoCreation = creation;
        _ = CreateDemoAsync(creation);
    }

    /// <summary>Makes the demo on a worker once the launch's <see cref="_leftoverSweep"/> is done (the card shows
    /// "creating" meanwhile), then (back on the UI thread) opens it in the demo tab, or drops it when the tour was left
    /// meanwhile.</summary>
    private async Task CreateDemoAsync(CancellationTokenSource creation)
    {
        try
        {
            // Resumed on the UI thread. Left the tour while the sweep ran: nothing is made.
            await _leftoverSweep;
            creation.Token.ThrowIfCancellationRequested();
            Preferences preferences = _manager.Preferences;
            StatePaths paths = _paths;
            Task<Outcome> making = Task.Run(() => MakeDemoAsync(paths, preferences, creation.Token));
            _making = making;
            Outcome outcome = await making;
            // Resumed on the UI thread. Left the tour while git ran: drop what it made.
            if (creation.IsCancellationRequested || _ended || Current != Step.Tour
                || !ReferenceEquals(_demoCreation, creation))
            {
                if (outcome.Made is { } left)
                    _ = Remove(left);
                return;
            }

            _demoCreation = null;
            _making = null;
            if (outcome.Made is { } made)
            {
                // Kept before anything else runs, so a failure from here on still closes and removes it on leave.
                _demo = made;
                // Before the tab opens, so it reads the picks at once (one log load, not a reload for lane colors).
                ApplyAppearance();
                if (_openDemo(made.Demo.Repo))
                {
                    Demo = DemoStatus.Ready;
                }
                else
                {
                    _demo = null;
                    _ = Remove(made);
                    Demo = DemoStatus.Idle;
                }
            }
            else if (outcome.NoGit)
            {
                Demo = DemoStatus.Idle;
                _gitMissing = true;
            }
            else
            {
                Demo = DemoStatus.Failed;
                DemoFailure = outcome.Failure;
            }

            RaiseChanged();
        }
        catch (OperationCanceledException)
        {
            // The tour was left (DiscardDemo): the creation removed its half-built folder.
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Onboarding demo (not made)", error);
            // Never left creating: Skip onboarding and Next stay live.
            if (!_ended && Current == Step.Tour && Demo == DemoStatus.Creating)
            {
                Demo = DemoStatus.Failed;
                DemoFailure = "The demo repository could not be made.";
                RaiseChanged();
            }
        }
        finally
        {
            // Never cancelled once disposed (DiscardDemo).
            if (ReferenceEquals(_demoCreation, creation))
                _demoCreation = null;
            creation.Dispose();
        }
    }

    /// <summary>A demo made by <see cref="DemoRepository.CreateAsync"/> with the parent it was made in (which
    /// <see cref="DemoRepository.Remove"/> checks).</summary>
    private sealed record MadeDemo(DemoRepository.Demo Demo, string Parent);

    /// <summary>What making the demo gave: the demo, no usable git, or why it failed (sanitized).</summary>
    private sealed record Outcome(MadeDemo? Made, bool NoGit, string? Failure);

    /// <summary>
    /// Resolves git (<see cref="GitWarmup.GitAsync"/>, the gitPath preference) and builds the demo repository in the
    /// state folder's <c>Onboarding</c> folder (created here). The builder isolates its config and turns hooks and
    /// signing off. Worker thread; throws only <see cref="OperationCanceledException"/> (a half-built demo is removed
    /// by <see cref="DemoRepository.CreateAsync"/>).
    /// </summary>
    private static async Task<Outcome> MakeDemoAsync(StatePaths paths, Preferences preferences, CancellationToken ct)
    {
        string parent = paths.Directory("Onboarding");
        GitExecutable git;
        try
        {
            git = await GitWarmup.GitAsync(preferences.Get<string>(PrefKey.GitPath), ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Trace.WriteLine($"Histq: the onboarding demo found no usable git ({error.GetType().Name})");
            return new Outcome(null, NoGit: true, null);
        }

        Action<Process>? join = null;
        try
        {
            join = ChildProcessJob.Shared.Assign;
        }
        catch (Win32Exception error)
        {
            Trace.WriteLine($"Histq: the onboarding demo's git runs outside the app's job: {error.Message}");
        }

        var runner = new GitRunner(git.ExecutablePath, join);
        Dictionary<string, string> env = GitInvocation.Environment(
            null, GitInvocation.BaseEnvironment(gitExecutable: git.ExecutablePath), GitInvocation.Access.Write);
        try
        {
            DemoRepository.Demo demo = await DemoRepository.CreateAsync(parent, runner, env, ct).ConfigureAwait(false);
            return new Outcome(new MadeDemo(demo, parent), NoGit: false, null);
        }
        catch (GitError error)
        {
            string[] lines = error.StderrTail.Split(
                '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string message = lines.LastOrDefault(line => line.StartsWith("fatal:", StringComparison.Ordinal)
                                                         || line.StartsWith("error:", StringComparison.Ordinal))
                             ?? lines.LastOrDefault() ?? "git failed.";
            return new Outcome(null, NoGit: false, DisplayText.Sanitize(message));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // A disk error (or any other): its words on the card only, never in the log (they may hold a path).
            Trace.WriteLine($"Histq: the onboarding demo was not made ({error.GetType().Name})");
            return new Outcome(null, NoGit: false, DisplayText.Sanitize(error.Message));
        }
    }

    /// <summary>Deletes a demo base folder off the UI thread; <see cref="DemoRepository.Remove"/> refuses anything but a
    /// marked folder directly inside its parent. A refusal or failure is logged (its kind only, no path); the launch
    /// sweep tries again. The task never faults.</summary>
    private static Task Remove(MadeDemo made) => Task.Run(() =>
    {
        try
        {
            DemoRepository.Remove(made.Demo.Base, made.Parent);
        }
        catch (DemoRepository.RemoveError error)
        {
            Trace.WriteLine($"Histq: the onboarding demo was not removed ({error.Kind})");
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: the onboarding demo was not removed ({error.GetType().Name})");
        }
    });
}

/// <summary>The onboarding's appearance picks (<see cref="OnboardingModel.Appearance"/>), as the appearance steps show
/// them, in the values Settings › Appearance offers.</summary>
internal sealed record OnboardingAppearance(
    TabPosition TabPosition, LayoutPreset Layout, string AvatarMode, string RowDensity, string LaneColors,
    bool FadesWorktrees)
{
    /// <summary>The values every window uses now, as Settings › Appearance shows them (its <c>live</c> values), read
    /// from the manager without touching the preferences file.</summary>
    internal static OnboardingAppearance Live(WindowManager manager) => new(
        manager.CurrentTabPosition, manager.CurrentLayoutPreset,
        AvatarModes.Name(AvatarModes.Parse(manager.GraphLook.AvatarMode)), manager.GraphLook.RowDensity,
        manager.GraphLook.Gradient ? "gradient" : "vivid", manager.GraphLook.FadeOtherWorktrees);
}
