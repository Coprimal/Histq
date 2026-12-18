// The onboarding's setup step bodies, plugged into OnboardingCard through SetupStepBody. Git: checked off the UI thread
// (GitWarmup, the app's shared resolution, which honours the gitPath preference), the git found, or why none can run
// with the install guide (Download Git for Windows, opened only on the user's click; a copyable winget line), Choose
// git…, Use automatic git (with a gitPath set) and Check again. Profile: a draft of the default profile (or, with none,
// the global git identity), written through ProfileLibrary on Next only; git config is never written. Ported from
// OnboardingGitStep, OnboardingProfileStep and OnboardingProfileDraft in App/Onboarding/OnboardingSetupSteps.swift at
// dc864cb.
//
// Windows:
// - The Mac's problem card is the Welcome page's GitProblemCard; WelcomePage keeps its texts private, so the titles and
//   explanations are repeated here (same words, Git for Windows in place of the Command Line Tools). The Mac's
//   Homebrew hint becomes the install guide (README decision "Install guide"): Histq runs no installer.
// - The git check and the profile draft outlive their bodies (fields of the card), so Back keeps the typed values and
//   the check's result, as the Mac's models do. A check still running when its body unloads is dropped (it runs again
//   when the step shows again); the draft's read runs on, as on the Mac, and only its body's refresh stops.
// - The GitHub, Clone and AI steps' bodies are in OnboardingAccountSteps.cs; SetupStepBody's switch routes them there.
using System.Diagnostics;
using Histq.App.Hosting;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Onboarding;

internal sealed partial class OnboardingCard
{
    /// <summary>Git for Windows' download page: opened only when the user clicks Download Git for Windows.</summary>
    private const string GitForWindowsUrl = "https://git-scm.com/download/win";

    /// <summary>The install guide's command line, shown as selectable text with a Copy button; never run by Histq.</summary>
    private const string WingetCommand = "winget install --id Git.Git -e --source winget";

    private const string CheckGlyph = "\uE73E";

    /// <summary>The git step's last check; null before the first (or after one dropped on unload).</summary>
    private GitCheck? _gitCheck;

    /// <summary>A git check runs: its result shows when it ends, unless a newer one started.</summary>
    private bool _gitChecking;

    /// <summary>Numbers the git checks: a check's result shows only while it is still the latest.</summary>
    private int _gitCheckRun;

    /// <summary>The body whose check runs (its unload drops the check).</summary>
    private FrameworkElement? _gitCheckOwner;

    private CancellationTokenSource? _gitCheckCancel;

    /// <summary>The profile step's draft, read once and kept across Back / Next; null until the step first shows.</summary>
    private ProfileDraft? _profileDraft;

    /// <summary>The git and profile steps' bodies, and the GitHub, clone and AI steps' (OnboardingAccountSteps.cs);
    /// null for the others.</summary>
    partial void SetupStepBody(OnboardingModel.Step step, ref UIElement? body)
    {
        body = step switch
        {
            OnboardingModel.Step.Git => GitStepBody(),
            OnboardingModel.Step.Profile => ProfileStepBody(),
            OnboardingModel.Step.GitHub => GitHubStepBody(),
            OnboardingModel.Step.Clone => CloneStepBody(),
            OnboardingModel.Step.AI => AIStepBody(),
            _ => null,
        };
    }

    // The git step.

    /// <summary>What a git check found: the git, or the problem (a gitPath on a share is <see cref="Refused"/>, never
    /// run); <see cref="HasOverride"/> when a gitPath is set (Use automatic git shows then).</summary>
    private sealed record GitCheck(GitExecutable? Found, GitExecutableError? Problem, string? Refused, bool HasOverride);

    /// <summary>The git Histq runs, or why none can run and how to get one. Next goes on either way.</summary>
    private UIElement GitStepBody()
    {
        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = "Histq runs the git installed on this PC; it brings none of its own.",
            TextWrapping = TextWrapping.Wrap,
        });

        // Checking: the line at once, its spinner after SpinnerDelay.
        var checking = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        ProgressRing spinner = PrUi.Spinner();
        spinner.Width = 16;
        spinner.Height = 16;
        spinner.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(spinner, "Looking for git");
        checking.Children.Add(spinner);
        checking.Children.Add(new TextBlock
        {
            Text = "Looking for git…",
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(checking);

        // Found: the version and the path (the file system's, display only).
        var found = new StackPanel { Spacing = 6 };
        var foundRow = new Grid { ColumnSpacing = 10 };
        foundRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foundRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var success = new SolidColorBrush(PaletteResources.Color("SuccessColor"));
        var foundIcon = new FontIcon
        {
            Glyph = CheckGlyph,
            FontSize = 15,
            Foreground = success,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        AutomationProperties.SetAccessibilityView(foundIcon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        foundRow.Children.Add(foundIcon);
        var foundText = new TextBlock { Foreground = success, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        Grid.SetColumn(foundText, 1);
        foundRow.Children.Add(foundText);
        found.Children.Add(foundRow);
        found.Children.Add(SettingsRows.Caption("To use another git, set its path in Settings › General."));
        panel.Children.Add(found);

        // The problem, the install guide (no git, or one too old) and the ways out.
        var problem = new StackPanel { Spacing = 10 };
        FrameworkElement titleRow = Warning(out TextBlock problemTitle);
        problemTitle.FontWeight = FontWeights.SemiBold;
        problem.Children.Add(titleRow);
        var problemText = new TextBlock
        {
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        problem.Children.Add(problemText);

        StackPanel guide = InstallGuide();
        problem.Children.Add(guide);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        BodyButton(actions, "Choose git…", () => _ = ChooseGitAsync(panel));
        Button automatic = BodyButton(actions, "Use automatic git",
            () => CheckGit(panel, _window.Manager.SetPreference(PrefKey.GitPath, string.Empty)));
        BodyButton(actions, "Check again", () => CheckGit(panel, Task.CompletedTask));
        problem.Children.Add(actions);
        panel.Children.Add(problem);

        void Refresh()
        {
            GitCheck? result = _gitChecking ? null : _gitCheck;
            bool isChecking = result is null;
            checking.Visibility = isChecking ? Visibility.Visible : Visibility.Collapsed;
            PrUi.SetSpinner(spinner, isChecking);

            found.Visibility = result?.Found is not null ? Visibility.Visible : Visibility.Collapsed;
            if (result?.Found is { } git)
                foundText.Text = $"git {git.Version} at {DisplayText.Sanitize(git.ExecutablePath)}";

            bool failed = result is { Found: null };
            problem.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
            if (!failed)
                return;
            (string title, string explanation) = result!.Refused is { } refused
                ? (RefusedTitle,
                    $"{DisplayText.Sanitize(refused)} is on a network share or a device path. Histq only runs a git.exe "
                    + "on this computer: choose another one, or let Histq detect git automatically.")
                : (ProblemTitle(result.Problem!), ProblemExplanation(result.Problem!));
            problemTitle.Text = title;
            problemText.Text = explanation;
            AutomationProperties.SetName(problem, title);
            guide.Visibility = result.Problem?.Kind is GitExecutableErrorKind.NotFound or GitExecutableErrorKind.TooOld
                ? Visibility.Visible
                : Visibility.Collapsed;
            automatic.Visibility = result.HasOverride ? Visibility.Visible : Visibility.Collapsed;
        }

        _refreshBody = Refresh;
        // A check this body started (Check again, Choose git…) is dropped when it leaves the card; the step checks
        // again when it shows again.
        panel.Unloaded += (_, _) =>
        {
            if (!ReferenceEquals(_gitCheckOwner, panel))
                return;
            _gitCheckOwner = null;
            _gitCheckRun++;
            _gitChecking = false;
            _gitCheckCancel?.Cancel();
        };
        // Once (the Mac's checkGitIfNeeded): coming Back to the step shows the last result as it is. A check still
        // running (the previous body's unload not delivered yet) is taken over by this body, so that unload keeps it.
        if (_gitChecking)
            _gitCheckOwner = panel;
        else if (_gitCheck is null)
            CheckGit(panel, Task.CompletedTask);
        return panel;
    }

    /// <summary>Download Git for Windows (the link opens only on this click, to a fixed https URL), the winget line as
    /// selectable text with Copy, and what to do once it is installed.</summary>
    private static StackPanel InstallGuide()
    {
        var guide = new StackPanel { Spacing = 8 };
        var download = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        BodyButton(download, "Download Git for Windows", () => BrowserLaunch.Open(GitForWindowsUrl), prominent: true);
        guide.Children.Add(download);

        guide.Children.Add(SettingsRows.Caption("Or install it from a terminal with winget:"));
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var command = new TextBlock
        {
            Text = WingetCommand,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(command, WingetCommand);
        var commandFrame = new Border
        {
            Child = command,
            Padding = new Thickness(10, 6, 10, 6),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
        };
        line.Children.Add(commandFrame);
        Button copy = PrUi.TextButton("Copy");
        AutomationProperties.SetName(copy, "Copy the winget command");
        copy.VerticalAlignment = VerticalAlignment.Center;
        copy.Click += (_, _) =>
        {
            if (SettingsRows.Copy(WingetCommand))
                ShowCopied(copy);
        };
        Grid.SetColumn(copy, 1);
        line.Children.Add(copy);
        guide.Children.Add(line);

        guide.Children.Add(SettingsRows.Caption("When Git for Windows is installed, click Check again."));
        return guide;
    }

    /// <summary>Copy reads "Copied" for a moment after a copy that worked.</summary>
    private static void ShowCopied(Button copy)
    {
        PrUi.SetTitle(copy, "Copied");
        AutomationProperties.SetName(copy, "Copied");
        Microsoft.UI.Dispatching.DispatcherQueueTimer timer = copy.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1.5);
        timer.IsRepeating = false;
        timer.Tick += (sender, _) =>
        {
            sender.Stop();
            PrUi.SetTitle(copy, "Copy");
            AutomationProperties.SetName(copy, "Copy the winget command");
        };
        timer.Start();
    }

    /// <summary>Shows "checking" at once, then looks for git off the UI thread once <paramref name="after"/> (a queued
    /// gitPath write) is done, so it reads the gitPath just saved. A newer check supersedes this one; its end sets
    /// <see cref="OnboardingModel.GitMissing"/>.</summary>
    private void CheckGit(FrameworkElement owner, Task after)
    {
        int run = ++_gitCheckRun;
        _gitCheckCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        _gitCheckCancel = cancel;
        _gitCheckOwner = owner;
        _gitChecking = true;
        _gitCheck = null;
        RefreshGitBody();
        _ = CheckGitAsync(run, after, cancel);
    }

    private async Task CheckGitAsync(int run, Task after, CancellationTokenSource cancel)
    {
        try
        {
            Preferences preferences = _window.Manager.Preferences;
            CancellationToken ct = cancel.Token;
            GitCheck result = await Task.Run(() => RunGitCheckAsync(preferences, after, ct));
            // Resumed on the UI thread; a newer check (or the body's unload) wins.
            if (run != _gitCheckRun || _detached)
                return;
            _gitChecking = false;
            _gitCheckOwner = null;
            _gitCheck = result;
            RefreshGitBody();
            // After the body's refresh: the setter raises Changed only when the value changes.
            _model.GitMissing = result.Found is null;
        }
        catch (OperationCanceledException)
        {
            // Dropped: the body left the card, or Check again started a newer check.
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Onboarding git check", error);
        }
        finally
        {
            if (ReferenceEquals(_gitCheckCancel, cancel))
                _gitCheckCancel = null;
            cancel.Dispose();
        }
    }

    /// <summary>The check itself (worker thread): the gitPath read here, never on the UI thread (a write holds the
    /// preferences' lock while it saves the file); one on a share is refused, never run nor checked on disk.</summary>
    private static async Task<GitCheck> RunGitCheckAsync(Preferences preferences, Task after, CancellationToken ct)
    {
        bool hasOverride = false;
        try
        {
            await after.ConfigureAwait(false);
            string overridePath = preferences.Get<string>(PrefKey.GitPath);
            hasOverride = !string.IsNullOrWhiteSpace(overridePath);
            if (GitWarmup.IsRefusedOverride(overridePath))
                return new GitCheck(null, null, overridePath.Trim(), hasOverride);
            GitExecutable git = await GitWarmup.GitAsync(overridePath, ct).ConfigureAwait(false);
            return new GitCheck(git, null, null, hasOverride);
        }
        catch (GitExecutableError error)
        {
            return new GitCheck(null, error, null, hasOverride);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Its kind only: the message may hold a path.
            Trace.WriteLine($"Histq: the onboarding git check failed ({error.GetType().Name})");
            return new GitCheck(null, GitExecutableError.NotFound(), null, hasOverride);
        }
    }

    /// <summary>Choose git…: a git.exe picked (owned by this window) becomes the gitPath preference, then git is checked
    /// again. One on a share or a device path is refused at once: not saved, not run.</summary>
    private async Task ChooseGitAsync(FrameworkElement owner)
    {
        try
        {
            string? path = await _window.Manager.PickGitAsync(_window);
            if (path is null || _detached)
                return;
            if (GitWarmup.IsRefusedOverride(path))
            {
                // A check still running shows nothing; the saved preference stays as it was.
                _gitCheckRun++;
                _gitCheckCancel?.Cancel();
                _gitChecking = false;
                _gitCheckOwner = null;
                _gitCheck = new GitCheck(null, null, path.Trim(), _gitCheck?.HasOverride ?? false);
                RefreshGitBody();
                _model.GitMissing = true;
                return;
            }

            CheckGit(owner, _window.Manager.SetPreference(PrefKey.GitPath, path));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Onboarding Choose git", error);
        }
    }

    /// <summary>The shown body's refresh, when the git step shows (a result for a body gone is kept for the next).</summary>
    private void RefreshGitBody()
    {
        if (!_detached && _shownStep == OnboardingModel.Step.Git)
            _refreshBody?.Invoke();
    }

    private const string RefusedTitle = "Git on a network share is not used";

    /// <summary>The Welcome page's titles (WelcomePage.ProblemTitle).</summary>
    private static string ProblemTitle(GitExecutableError error) => error.Kind switch
    {
        GitExecutableErrorKind.TooOld => $"Git {error.Version} is too old",
        GitExecutableErrorKind.NotExecutable => "The chosen git cannot run",
        GitExecutableErrorKind.UnrecognizedVersion => "Git did not report its version",
        _ => "Git was not found",
    };

    /// <summary>The Welcome page's explanations (WelcomePage.ProblemExplanation): the Mac's, with Git for Windows in
    /// place of the Command Line Tools.</summary>
    private static string ProblemExplanation(GitExecutableError error) => error.Kind switch
    {
        GitExecutableErrorKind.TooOld =>
            $"Histq needs git {GitExecutable.MinimumVersion} or later. Install a newer Git for Windows, or choose a "
            + "git.exe.",
        GitExecutableErrorKind.NotExecutable =>
            $"{DisplayText.Sanitize(error.ExecutablePath)} is not an executable git. Choose another one, or let Histq "
            + "detect git automatically.",
        GitExecutableErrorKind.UnrecognizedVersion =>
            $"Running git --version printed \"{error.Output}\". Choose another git.",
        _ => "No git was found on your PATH or in Git for Windows' usual folders. Install Git for Windows, or choose "
             + "a git.exe.",
    };

    // The profile step.

    /// <summary>The profile name, commit identity and color of the default profile (made on Next when there is none).
    /// Nothing is written before Next; an empty name or email makes Next a skip.</summary>
    private UIElement ProfileStepBody()
    {
        ProfileDraft draft = _profileDraft ??= new ProfileDraft(_window.Manager.ProfileLibrary, _window.Manager.Preferences);
        _model.CommitProfile = draft.Commit;

        var panel = new StackPanel { Spacing = 12, Padding = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = "The name and email your commits carry. Histq hands them to git in each tab and leaves your git "
                   + "config as it is.",
            TextWrapping = TextWrapping.Wrap,
        });

        // Reading: the line at once, its spinner after SpinnerDelay.
        var loading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        ProgressRing spinner = PrUi.Spinner();
        spinner.Width = 16;
        spinner.Height = 16;
        spinner.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(spinner, "Reading your profile");
        loading.Children.Add(spinner);
        loading.Children.Add(new TextBlock
        {
            Text = "Reading your profile…",
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(loading);

        // The store could not be read: nothing is written (Next goes on), and Try Again reads it again.
        var failed = new StackPanel { Spacing = 8 };
        TextBlock failure = SettingsRows.ErrorText();
        failed.Children.Add(failure);
        var retry = new StackPanel { Orientation = Orientation.Horizontal };
        BodyButton(retry, "Try Again", draft.Retry);
        failed.Children.Add(retry);
        panel.Children.Add(failed);

        // The fields, filled once the draft is read.
        TextBox profileName = SettingsRows.Field("Profile name", "Personal", 280);
        TextBox authorName = SettingsRows.Field("Name", "Jane Doe", 280);
        TextBox email = SettingsRows.Field("Email", "jane@example.com", 280);
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        List<(string Hex, Button Swatch, Border Ring)> rings = [];
        foreach (string hex in ProfileColors.Hexes)
        {
            (Button swatch, Border ring) = Swatch(hex);
            swatch.Click += (_, _) =>
            {
                draft.Color = hex;
                ShowColor(rings, draft.Color);
            };
            rings.Add((hex, swatch, ring));
            swatches.Children.Add(swatch);
        }

        var fields = new Grid { ColumnSpacing = 12, RowSpacing = 10 };
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        AddField(fields, 0, "Profile name", profileName);
        AddField(fields, 1, "Name", authorName);
        AddField(fields, 2, "Email", email);
        AddField(fields, 3, "Color", swatches);
        panel.Children.Add(fields);

        panel.Children.Add(SettingsRows.Caption(
            "Profiles keep work and personal identities apart; signing keys and SSH are in Settings › Profiles."));

        // Typing edits the draft only; the fields show the draft once it is read (and again after Back). Filling them
        // raises TextChanged too, which writes back the same values.
        profileName.TextChanged += (_, _) => draft.ProfileName = profileName.Text;
        authorName.TextChanged += (_, _) =>
        {
            draft.AuthorName = authorName.Text;
            // Left empty, the profile takes the author's name: the prompt shows it.
            profileName.PlaceholderText = authorName.Text.Trim().Length == 0 ? "Personal" : authorName.Text.Trim();
        };
        email.TextChanged += (_, _) => draft.Email = email.Text;

        ProfileDraft.DraftState shown = ProfileDraft.DraftState.Idle;
        void Refresh()
        {
            ProfileDraft.DraftState state = draft.State;
            bool reading = state is ProfileDraft.DraftState.Idle or ProfileDraft.DraftState.Loading;
            loading.Visibility = reading ? Visibility.Visible : Visibility.Collapsed;
            PrUi.SetSpinner(spinner, reading);
            failed.Visibility = state == ProfileDraft.DraftState.Failed ? Visibility.Visible : Visibility.Collapsed;
            failure.Text = draft.Failure ?? "";
            fields.Visibility = state == ProfileDraft.DraftState.Ready ? Visibility.Visible : Visibility.Collapsed;
            if (state == ProfileDraft.DraftState.Ready && shown != ProfileDraft.DraftState.Ready)
            {
                profileName.Text = draft.ProfileName;
                authorName.Text = draft.AuthorName;
                email.Text = draft.Email;
                ShowColor(rings, draft.Color);
            }

            shown = state;
        }

        _refreshBody = Refresh;
        void OnDraftChanged()
        {
            if (!_detached && _shownStep == OnboardingModel.Step.Profile)
                Refresh();
        }

        draft.Changed += OnDraftChanged;
        // The read runs on (the draft outlives the body); only this body stops following it.
        panel.Unloaded += (_, _) => draft.Changed -= OnDraftChanged;
        draft.LoadIfNeeded();
        return panel;
    }

    private static void AddField(Grid grid, int row, string label, FrameworkElement field)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(text, row);
        grid.Children.Add(text);
        field.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetRow(field, row);
        Grid.SetColumn(field, 1);
        grid.Children.Add(field);
    }

    /// <summary>A color dot in a ring that shows when it is the picked color (Settings › Profiles' swatch).</summary>
    private static (Button Swatch, Border Ring) Swatch(string hex)
    {
        var dot = SettingsRows.Dot(16);
        dot.Fill = TabColors.Brush(TabStrip.ProfileColor(hex));
        var ring = new Border
        {
            Child = dot,
            Padding = new Thickness(2),
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(12),
            BorderBrush = new SolidColorBrush(Colors.Transparent),
        };
        var swatch = new Button
        {
            Content = ring,
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(12),
        };
        TabStrip.StyleButton(swatch, new SolidColorBrush(Colors.Transparent), PaletteResources.Brush("HoverFillBrush"),
            PaletteResources.Brush("PressedFillBrush"));
        AutomationProperties.SetName(swatch, hex);
        return (swatch, ring);
    }

    private static void ShowColor(List<(string Hex, Button Swatch, Border Ring)> rings, string picked)
    {
        foreach ((string hex, Button swatch, Border ring) in rings)
        {
            bool selected = string.Equals(hex, picked, StringComparison.OrdinalIgnoreCase);
            ring.BorderBrush = new SolidColorBrush(selected ? Colors.White : Colors.Transparent);
            AutomationProperties.SetItemStatus(swatch, selected ? "Selected" : string.Empty);
        }
    }

    /// <summary>
    /// What the profile step shows and writes (the Mac's OnboardingProfileDraft): read once (Back keeps the typed
    /// values), written on Next through <see cref="ProfileLibrary.UpdateAsync"/>. A rerun edits the default (or first)
    /// profile; with none, Next adds one. Either way it becomes the default profile. Git config is only read (the global
    /// identity, when there is no profile), never written. UI thread.
    /// </summary>
    private sealed class ProfileDraft(ProfileLibrary library, Preferences preferences)
    {
        internal enum DraftState
        {
            Idle,
            Loading,
            Ready,

            /// <summary>The profile store could not be read (<see cref="Failure"/>).</summary>
            Failed,
        }

        /// <summary>The state changed (read, failed). UI thread.</summary>
        internal event Action? Changed;

        internal DraftState State { get; private set; } = DraftState.Idle;

        internal string? Failure { get; private set; }

        internal string ProfileName { get; set; } = "";

        internal string AuthorName { get; set; } = "";

        internal string Email { get; set; } = "";

        internal string Color { get; set; } = ProfileColors.Hexes[0];

        /// <summary>Fills the fields once: from the profile the step edits, else from the global git identity (read off
        /// the UI thread; empty when unset, unreadable or without git). Runs on its own, so leaving the step early does
        /// not cut it short.</summary>
        internal void LoadIfNeeded()
        {
            if (State != DraftState.Idle)
                return;
            State = DraftState.Loading;
            Failure = null;
            _ = LoadAsync();
        }

        /// <summary>Reads the profile store again after it failed (Try Again).</summary>
        internal void Retry()
        {
            if (State != DraftState.Failed)
                return;
            library.Reload();
            State = DraftState.Idle;
            LoadIfNeeded();
            Changed?.Invoke();
        }

        /// <summary>
        /// Writes the fields into the edited profile (adding it when the store has none) and makes it the default.
        /// Nothing before the fields are read, nor with an empty name or email (Next is a skip then); an empty profile
        /// name takes the author's name. Decided from the store as it is when the change applies, so Next, Back, Next
        /// (or a profile added in Settings meanwhile) never adds a second one.
        /// </summary>
        internal void Commit()
        {
            if (State != DraftState.Ready)
                return;
            var identity = new ProfileIdentity(AuthorName.Trim(), Email.Trim());
            if (identity.Name.Length == 0 || identity.Email.Length == 0)
                return;
            string title = ProfileName.Trim();
            string name = title.Length == 0 ? identity.Name : title;
            string color = Color;
            // Made here, not in the change: UpdateAsync may run the change again when another one won the race.
            var added = new Profile(name, color, identity);
            _ = library.UpdateAsync(store =>
            {
                Profile profile = Edited(store) is { } edited
                    ? edited with { Name = name, Identity = identity, Color = color }
                    : added;
                return store.Upsert(profile) with { DefaultProfileId = profile.Id };
            });
        }

        private async Task LoadAsync()
        {
            try
            {
                // Resumes on the UI thread.
                ProfileStore? store = await library.LoadedAsync();
                if (store is null)
                {
                    if (library.State == ProfileLibraryState.Failed)
                    {
                        State = DraftState.Failed;
                        Failure = DisplayText.Sanitize(library.LoadError ?? "The profiles file could not be read.");
                    }
                    else
                    {
                        State = DraftState.Idle;
                    }

                    Changed?.Invoke();
                    return;
                }

                if (Edited(store) is { } profile)
                {
                    ProfileName = profile.Name;
                    AuthorName = profile.Identity.Name;
                    Email = profile.Identity.Email;
                    Color = profile.Color;
                }
                else
                {
                    var used = store.Profiles.Select(other => other.Color).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    Color = ProfileColors.Hexes.FirstOrDefault(hex => !used.Contains(hex)) ?? ProfileColors.Hexes[0];
                    Preferences read = preferences;
                    ProfileIdentity identity = await Task.Run(() => GlobalIdentityAsync(read));
                    AuthorName = identity.Name;
                    Email = identity.Email;
                }

                State = DraftState.Ready;
            }
            catch (Exception error)
            {
                CrashLog.Recovered("Onboarding profile draft", error);
                State = DraftState.Ready;
            }

            Changed?.Invoke();
        }

        /// <summary>The profile the step edits: the default one, else the first; null when there is none.</summary>
        private static Profile? Edited(ProfileStore store) => store.DefaultProfile ?? store.Profiles.FirstOrDefault();

        /// <summary>The user's global <c>user.name</c> and <c>user.email</c> (empty when unset, unreadable or with no
        /// usable git), read with the read environment from a folder that is no repo (as Settings › Profiles' Import).
        /// Worker thread; never throws.</summary>
        private static async Task<ProfileIdentity> GlobalIdentityAsync(Preferences preferences)
        {
            try
            {
                GitExecutable git = await GitWarmup.GitAsync(preferences.Get<string>(PrefKey.GitPath)).ConfigureAwait(false);
                var runner = new GitRunner(git.ExecutablePath);
                Dictionary<string, string> env = GitInvocation.Environment(
                    null, GitInvocation.BaseEnvironment(gitExecutable: git.ExecutablePath), GitInvocation.Access.Read([]));
                string cwd = Environment.SystemDirectory is { Length: > 0 } system ? system : Path.GetTempPath();
                async Task<string> Read(string key)
                {
                    // Exit 1: the key is not set.
                    GitResult result = await runner.RunAsync(["config", "--global", "--get", key], cwd, env,
                        timeout: TimeSpan.FromSeconds(10), allowedExitCodes: [0, 1]).ConfigureAwait(false);
                    return result.ExitCode == 0 ? result.Text.Trim() : string.Empty;
                }

                return new ProfileIdentity(
                    await Read("user.name").ConfigureAwait(false), await Read("user.email").ConfigureAwait(false));
            }
            catch (Exception error)
            {
                // Its kind only: the message may hold a path.
                Trace.WriteLine($"Histq: the onboarding read no global git identity ({error.GetType().Name})");
                return new ProfileIdentity(string.Empty, string.Empty);
            }
        }
    }
}
