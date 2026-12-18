// The first-run onboarding of one window: the current step with Back / Next / skip, the appearance picks (written
// through the same WindowManager setters Settings › Appearance uses), and the tour's demo repository (made with git off
// the UI thread only when the tour step is entered, opened in the window's demo tab, closed and removed off the UI
// thread when the tour is left or the onboarding ends). The window actions it needs are injected, so it never depends
// on MainWindow. Ported from App/Onboarding/OnboardingModel.swift at dc864cb.
//
// The clone step's form (the Mac's welcome model) and its clones belong to the model, so a clone goes on when the card
// shows another step: one that went through waits in PendingClones (in the recent repos at once) and opens when the
// onboarding ends; one still running then goes on in a Welcome tab (WindowManager.EndOnboarding, MainWindow
// .AdoptWelcomeClone).
//
// The tour (TourStops, the window's SpotlightLayer through TourHost): once the demo tab shows its graph, the stops for
// the window's context are read and the spotlight moves from stop to stop, each stop's prepare selecting what it frames
// on the demo tab (never a git write) and a stop whose target has no rect after a layout pass skipped. The layer's Next
// and Back move it, Done (or Next after the last stop) and Esc / Skip go on to the finish step, and Back from the first
// stop goes to the step before the tour (the demo discarded), as the Mac (OnboardingModel.swift move(by:)).
using System.ComponentModel;
using System.Diagnostics;
using Histq.App.AI;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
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

    /// <summary>What the clone step's form is made with (<see cref="WindowManager.CloneRequest"/> for the window), its
    /// argument the form's host close.</summary>
    private readonly Func<CancellationToken, CloneDialogRequest> _cloneRequest;

    /// <summary>Shows a clone's outcome as the window's (<see cref="WindowManager.FinishOnboardingClone"/>), handing a
    /// folder cloned to its second argument.</summary>
    private readonly Action<CloneOutcome, Action<string>> _finishClone;

    /// <summary>The GitHub step's Add Account dialog's host close: cancelled when the onboarding ends or the window
    /// closes (<see cref="Release"/>).</summary>
    private readonly CancellationTokenSource _signInClosed = new();

    /// <summary>The clone forms' host close: cancelled only when the window closes (a form handed to a Welcome tab
    /// keeps its request, as that tab's own forms do).</summary>
    private readonly CancellationTokenSource _cloneClosed = new();

    private readonly List<string> _pendingClones = [];

    /// <summary>The clone step's form; null before the step first shows.</summary>
    private CloneFormView? _cloneForm;

    private bool _released;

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

    /// <summary>The window's spotlight, stops, demo layout and target rects; null: no tour over the demo (the tour step
    /// keeps its card).</summary>
    private readonly TourHost? _tour;

    /// <summary>The tour's stops for the window's context, read when the demo shows its graph; empty before.</summary>
    private IReadOnlyList<TourStop> _tourStops = [];

    /// <summary>The stop the spotlight frames, an index in <see cref="_tourStops"/>.</summary>
    private int _stopIndex;

    /// <summary>The spotlight shows a stop (the card is down meanwhile).</summary>
    private bool _spotlightRunning;

    /// <summary>The tour waits for the demo's graph and its first stop: Skip onboarding waits too.</summary>
    private bool _tourOpening;

    /// <summary>A move to another stop runs (its prepare and layout pass): Next and Back wait for it.</summary>
    private bool _moving;

    /// <summary>Bumped each time the tour starts or is left, so an opening or a move from before stops at its next
    /// check.</summary>
    private int _tourRun;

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
    /// <param name="cloneRequest">What the clone step's form is made with, given the form's host close.</param>
    /// <param name="finishClone">Shows a clone's outcome in the window, handing a folder cloned to its second
    /// argument.</param>
    /// <param name="tour">The window's spotlight and what the tour reads of the window; null: the tour step shows only
    /// its card.</param>
    internal OnboardingModel(
        WindowManager manager, StatePaths paths, Func<string, bool> openDemo, Action closeDemo, Action end,
        Func<Task<bool>> confirmSkipAll, Task leftoverSweep, Func<CancellationToken, CloneDialogRequest> cloneRequest,
        Action<CloneOutcome, Action<string>> finishClone, TourHost? tour = null)
    {
        _manager = manager;
        _paths = paths;
        _openDemo = openDemo;
        _closeDemo = closeDemo;
        _end = end;
        _confirmSkipAll = confirmSkipAll;
        _leftoverSweep = leftoverSweep;
        _cloneRequest = cloneRequest;
        _finishClone = finishClone;
        _tour = tour;
        if (tour is not null)
        {
            // The layer outlives this model (Help › Show Onboarding makes another one): Release lets go.
            tour.Spotlight.Next += OnSpotlightNext;
            tour.Spotlight.Done += OnSpotlightDone;
            tour.Spotlight.Back += OnSpotlightBack;
            tour.Spotlight.Ended += OnSpotlightEnded;
        }

        _appearance = OnboardingAppearance.Live(manager);
        _appliedBase = _appearance;
        // The GitHub step lists the profile's accounts and the clone step shows only while it has one: both follow it
        // (a sign-in, a change in Settings over the card) until the onboarding ends.
        manager.ProfileLibrary.Changed += OnProfilesChanged;
        // The AI step shows the provider and whether its key is stored: it follows the app's AI setup.
        AISetup.Shared.Changed += OnAISetupChanged;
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

    /// <summary>The tour is on its way: its demo is being made and opened, and the spotlight has not shown its first
    /// stop yet (the Mac's tourStarting). Skip onboarding waits meanwhile, as the demo tab's opening would come under its
    /// confirmation and the spotlight would cover it.</summary>
    internal bool TourStarting =>
        Current == Step.Tour && !_spotlightRunning && (Demo == DemoStatus.Creating || _tourOpening);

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

    /// <summary>The <c>-HistqOnboarding tour:&lt;id&gt;</c> stop the next tour starts at (once,
    /// <see cref="TourStops.IndexOf"/>); null: the first stop.</summary>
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

    /// <summary>Whether the card walks <paramref name="step"/>: the clone step only while the GitHub step's profile has
    /// an account (<see cref="GitHubConnected"/>), so its form can list the account's repositories (the Mac's
    /// isShown).</summary>
    internal bool IsShown(Step step) => step != Step.Clone || GitHubConnected;

    /// <summary>The profile the GitHub step shows: the default one, else the first; null with none (the Mac's
    /// gitHubProfile).</summary>
    internal static Profile? GitHubProfile(ProfileStore store) => store.DefaultProfile ?? store.Profiles.FirstOrDefault();

    /// <summary>The GitHub step's profile has an account (any host, as the Mac): the clone step shows.</summary>
    internal bool GitHubConnected =>
        _manager.ProfileLibrary.Store is { } store && GitHubProfile(store)?.Accounts.Count > 0;

    /// <summary>The GitHub step's Add Account dialog's host close (<see cref="SignInDialog"/>): cancelled on the UI
    /// thread when the onboarding ends or the window closes.</summary>
    internal CancellationToken SignInClosed => _signInClosed.Token;

    /// <summary>The folders the clone step cloned, in order: they open when the onboarding ends (the Mac's
    /// pendingClones).</summary>
    internal IReadOnlyList<string> PendingClones => _pendingClones;

    /// <summary>
    /// The clone step's form, made on its first show (and again once one ended): the Welcome page's clone form with the
    /// GitHub step's profile's first account as its source (<see cref="GitHubSource"/>). A clone that went through is
    /// added to the recent repos at once and waits in <see cref="PendingClones"/>; its failure or a folder left behind
    /// shows as the window's toast. UI thread.
    /// </summary>
    internal CloneFormView CloneForm()
    {
        if (_cloneForm is { } shown)
            return shown;
        GitHubSource? source = null;
        if (_manager.ProfileLibrary.Store is { } store && GitHubProfile(store) is { Accounts: [var account, ..] } profile)
            source = new GitHubSource(profile.Id, account.Host);
        var form = new CloneFormView(_cloneRequest(_cloneClosed.Token), source);
        form.Finished += OnCloneFinished;
        _cloneForm = form;
        return form;
    }

    /// <summary>
    /// The onboarding is over for good (WindowManager.EndOnboarding, <see cref="Abandon"/>; once): the model stops
    /// following the profiles, the Add Account dialog's host closes, and the clone step's form is let go. With
    /// <paramref name="handOver"/> a clone still running is returned (no longer followed here, its root out of the
    /// card) for a Welcome tab to take; otherwise, or with no clone running, the form stops and is detached. Returns the
    /// clones to open (none without <paramref name="handOver"/>) and the running form. UI thread.
    /// </summary>
    internal (IReadOnlyList<string> Pending, CloneFormView? Running) Release(bool handOver)
    {
        if (_released)
            return ([], null);
        _released = true;
        // Nothing changes any more, also for an end that did not go through Close (the window closing).
        _ended = true;
        _manager.ProfileLibrary.Changed -= OnProfilesChanged;
        AISetup.Shared.Changed -= OnAISetupChanged;
        if (_tour is { } tour)
        {
            tour.Spotlight.Next -= OnSpotlightNext;
            tour.Spotlight.Done -= OnSpotlightDone;
            tour.Spotlight.Back -= OnSpotlightBack;
            tour.Spotlight.Ended -= OnSpotlightEnded;
        }

        _signInClosed.Cancel();
        List<string> pending = handOver ? [.. _pendingClones] : [];
        _pendingClones.Clear();
        CloneFormView? form = _cloneForm;
        _cloneForm = null;
        if (form is null)
            return (pending, null);
        form.Finished -= OnCloneFinished;
        Unparent(form.Root);
        if (handOver && form.IsBusy)
            return (pending, form);
        if (!handOver)
            _cloneClosed.Cancel();
        form.Stop();
        form.Detach();
        return (pending, null);
    }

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
        // The spotlight is taken down by whoever leaves the tour (GoTo, or the window when the onboarding ends).
        ResetTour();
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
        _ = Release(handOver: false);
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
        bool leavesTour = Current == Step.Tour && step != Step.Tour;
        // The step first: taking the spotlight down brings the card back (MainWindow), and it shows this step's body,
        // never the tour's for a frame.
        Current = step;
        if (leavesTour)
        {
            bool shown = _spotlightRunning;
            ResetTour();
            if (shown)
                _tour?.Spotlight.Hide();
            _ = DiscardDemo();
        }

        if (step == Step.Tour)
            CreateDemo();
        RaiseChanged();
    }

    /// <summary>The first shown step after <paramref name="step"/> (whether it shows or not); null after the last.</summary>
    private Step? ShownAfter(Step step) =>
        Enum.GetValues<Step>().SkipWhile(other => other != step).Skip(1).Where(IsShown).Select(other => (Step?)other)
            .FirstOrDefault();

    /// <summary>The last shown step before <paramref name="step"/>; null before the first.</summary>
    private Step? ShownBefore(Step step) =>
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

    /// <summary>The profiles changed: the progress dots follow the clone step's showing, and the card moves on when the
    /// clone step just hid (its account disconnected; the Mac's leaveIfHidden). A clone running goes on. UI thread.
    /// </summary>
    private void OnProfilesChanged(object? sender, EventArgs e)
    {
        if (_ended)
            return;
        if (!IsShown(Current))
        {
            Advance();
            return;
        }

        RaiseChanged();
    }

    /// <summary>The AI setup changed (the provider, a key saved or read, Show AI features): the AI step shows it. UI
    /// thread.</summary>
    private void OnAISetupChanged(object? sender, EventArgs e)
    {
        if (!_ended)
            RaiseChanged();
    }

    /// <summary>The clone step's form ended: a clone that went through waits for the end of the onboarding (and is in
    /// the recent repos at once), a failure shows as a toast; the step gets a fresh form. UI thread.</summary>
    private void OnCloneFinished(CloneOutcome? outcome)
    {
        CloneFormView? form = _cloneForm;
        if (form is not null)
        {
            form.Finished -= OnCloneFinished;
            form.Detach();
            Unparent(form.Root);
            _cloneForm = null;
        }

        try
        {
            if (outcome is not null)
                _finishClone(outcome, folder => _pendingClones.Add(folder));
        }
        catch (Exception error)
        {
            // The step still gets a fresh form.
            CrashLog.Recovered("Onboarding clone (not kept)", error);
        }

        RaiseChanged();
    }

    /// <summary>Takes <paramref name="root"/> (a clone form's) out of the tree that hosts it (the clone step's frame):
    /// an element has one parent, and the next host (a fresh step body, a Welcome tab) puts it in its own.</summary>
    internal static void Unparent(Microsoft.UI.Xaml.UIElement root)
    {
        switch ((root as Microsoft.UI.Xaml.FrameworkElement)?.Parent)
        {
            case Microsoft.UI.Xaml.Controls.Border border when ReferenceEquals(border.Child, root):
                border.Child = null;
                break;
            case Microsoft.UI.Xaml.Controls.Panel panel:
                panel.Children.Remove(root);
                break;
            case Microsoft.UI.Xaml.Controls.ContentControl control when ReferenceEquals(control.Content, root):
                control.Content = null;
                break;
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

    // The tour.

    /// <summary>How long the tour waits for the demo tab's graph before it starts anyway (the Mac's waitForDemo).</summary>
    private static readonly TimeSpan DemoLoadLimit = TimeSpan.FromSeconds(6);

    /// <summary>How long a stop's target gets to show after its prepare (a panel shows once its selection loads) before
    /// the stop is skipped (the Mac's firstShown).</summary>
    private static readonly TimeSpan StopLayoutLimit = TimeSpan.FromSeconds(1);

    /// <summary>Once the demo tab shows its graph: the window's stops, then the spotlight on the launch's stop (or the
    /// first) or, when none of them shows, the finish step (the Mac's startTour). The caller raises
    /// <see cref="Changed"/>. Nothing without a spotlight.</summary>
    private void StartTour()
    {
        if (_tour is null)
            return;
        ResetTour();
        _tourOpening = true;
        _ = OpenTourAsync(_tourRun);
    }

    private async Task OpenTourAsync(int run)
    {
        try
        {
            if (!await WaitForDemoAsync(run))
                return;
            // Read now, after the appearance picks were applied (CreateDemoAsync).
            IReadOnlyList<TourStop> stops = _tour!.Stops();
            _tourStops = stops;
            int start = StartStop is { } id ? TourStops.IndexOf(id, stops) : 0;
            StartStop = null;
            int? index = await FirstShownAsync(start, 1, run);
            if (!IsTouring(run))
                return;
            _tourOpening = false;
            if (index is { } shown)
                ShowStop(shown);
            else
                Next();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Onboarding tour (not started)", error);
        }
        finally
        {
            // Never left opening: Skip onboarding and the card's Next stay live.
            if (run == _tourRun && _tourOpening)
            {
                _tourOpening = false;
                RaiseChanged();
            }
        }
    }

    /// <summary>Moves the spotlight <paramref name="step"/> stops on, skipping those the window does not show; past the
    /// last, the finish step; before the first, the step before the tour. Nothing while a move or the opening runs.</summary>
    private void Move(int step)
    {
        if (_moving || !_spotlightRunning || !IsTouring(_tourRun))
            return;
        _moving = true;
        _ = MoveAsync(_stopIndex + step, step, _tourRun);
    }

    private async Task MoveAsync(int from, int step, int run)
    {
        try
        {
            int? index = await FirstShownAsync(from, step, run);
            if (!IsTouring(run))
                return;
            _moving = false;
            if (index is { } shown)
                ShowStop(shown);
            else if (step > 0)
                Next();
            else
                Back();
        }
        catch (Exception error)
        {
            // The spotlight stays on its stop; Next, Back and Esc stay live.
            CrashLog.Recovered("Onboarding tour stop", error);
        }
        finally
        {
            if (run == _tourRun)
                _moving = false;
        }
    }

    /// <summary>The spotlight on stop <paramref name="index"/>, in this call; the first one takes the card down
    /// (MainWindow, on the layer's ShownChanged).</summary>
    private void ShowStop(int index)
    {
        _stopIndex = index;
        bool first = !_spotlightRunning;
        _spotlightRunning = true;
        TourStop stop = _tourStops[index];
        _tour!.Spotlight.Show(stop.Title, stop.Text, stop.Target, index, _tourStops.Count);
        if (first)
            RaiseChanged();
    }

    /// <summary>Forgets the tour's stops and stops an opening or a move in flight; the spotlight is left as it is (its
    /// caller takes it down).</summary>
    private void ResetTour()
    {
        _tourRun++;
        _tourStops = [];
        _stopIndex = 0;
        _spotlightRunning = false;
        _tourOpening = false;
        _moving = false;
    }

    /// <summary>Still on the tour run <paramref name="run"/>: not left, not ended, the demo open.</summary>
    private bool IsTouring(int run) =>
        _tour is not null && run == _tourRun && !_ended && Current == Step.Tour && Demo == DemoStatus.Ready;

    /// <summary>Waits until the demo tab's graph has its data and is laid out (at most <see cref="DemoLoadLimit"/>: a
    /// slow load starts the tour anyway, and stops without a rect are skipped). False when the tour was left
    /// meanwhile.</summary>
    private async Task<bool> WaitForDemoAsync(int run)
    {
        await WaitUntilAsync(DemoLoadLimit, run, () =>
            _tour!.DemoLayout() is { TourDataLoaded: true } && _tour.RectOf(SpotlightTarget.Graph) is not null);
        return IsTouring(run);
    }

    /// <summary>
    /// The first stop from <paramref name="index"/> on, going <paramref name="step"/> at a time, whose target the window
    /// shows once its prepare ran on the demo tab and the window laid out; null past either end or when the tour was
    /// left. The layout pass runs in this call, so a stop that resolves at once shows in the click's frame; one whose
    /// panel loads first gets <see cref="StopLayoutLimit"/> before it is skipped.
    /// </summary>
    private async Task<int?> FirstShownAsync(int index, int step, int run)
    {
        while (index >= 0 && index < _tourStops.Count)
        {
            if (!IsTouring(run) || _tour!.DemoLayout() is not { } layout)
                return null;
            TourStop stop = _tourStops[index];
            if (stop.Prepare is { } prepare)
            {
                prepare(layout);
                layout.UpdateLayout();
            }

            if (await WaitUntilAsync(StopLayoutLimit, run, () => _tour.RectOf(stop.Target) is not null))
                return index;
            if (!IsTouring(run))
                return null;
            index += step;
        }

        return null;
    }

    /// <summary>Checks <paramref name="condition"/> now, then every 50 ms until it holds, the tour run
    /// <paramref name="run"/> is left or <paramref name="timeout"/> passes; whether it held. Resumes on the UI
    /// thread.</summary>
    private async Task<bool> WaitUntilAsync(TimeSpan timeout, int run, Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (IsTouring(run))
        {
            if (condition())
                return true;
            if (watch.Elapsed >= timeout)
                return false;
            await Task.Delay(50);
        }

        return false;
    }

    private void OnSpotlightNext() => Move(1);

    /// <summary>Done on the last stop: past it, the finish step (the Mac's nextStop).</summary>
    private void OnSpotlightDone() => Move(1);

    private void OnSpotlightBack() => Move(-1);

    /// <summary>Esc or Skip: the tour ends at the finish step (the Mac's skipTour).</summary>
    private void OnSpotlightEnded()
    {
        if (_spotlightRunning && !_ended && Current == Step.Tour)
            Next();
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
                    StartTour();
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
