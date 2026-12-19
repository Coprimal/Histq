// Settings › General (task 8.1, then M11 task 5.2), ported from App/Settings/GeneralSettings.swift at d4ecc67: the
// "New tabs" group's "Default profile" (the profile store's default, as the Profiles page's switch sets it); the "Pull
// and fetch" group's "Pull" (pullModes), "Uncommitted changes" (autoStash: Ask, Always stash, Never stash; also written
// by the checkout and pull prompts' "Always do this"), "Fetch automatically" (offeredAutoFetchMinutes), "Prune on
// fetch" and "Update submodules automatically"; the "Notifications" group's "Operation toasts" (All / Errors only); the
// "Merge tool" group's "External merge tool"; and the "Git" group's "Git executable" (Automatic or a custom git.exe,
// and the git in use). Each change is saved at once (WindowManager.SetPreference; the default profile through
// ProfileLibrary.UpdateAsync): every open tab follows the interval and every window's toasts the level; the other
// values are read where they are used (a pull, a checkout, an operation's submodule update, a new tab's profile, a new
// tab's git). "Commit avatars" moved to Appearance (AppearancePane). M12 task 6.3 adds the "Onboarding" group's "Show
// onboarding" button (GeneralSettings.swift onboardingGroup at dc864cb): Settings closes, then the onboarding starts on
// the front main window as Help › Show Onboarding… does.
// Windows: its rows are tagged with the AI chat's catalog ids for SettingsWindow.Reveal (M9 task 12.3), and the rows a
// chat's Apply or a prompt's "Always do this" can change follow their preference while the window is open. A custom git
// is an absolute path to a git.exe on this computer: one on a network share or a device path is refused before
// anything touches it (GitWarmup.IsRefusedOverride), and a path is saved only once it runs and is recent enough.
using System.Diagnostics;
using System.Globalization;
using Histq.App.AI.Chat;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Settings;

internal static partial class SettingsPanes
{
    static partial void CreateGeneral(SettingsWindow window, ref UIElement? pane) => pane = new GeneralFetchPane(window);
}

/// <summary>
/// Settings › General. The preferences and the profile store are read off the UI thread (a read may wait for a
/// preference write): skeleton cards show until they are, then the groups with their controls set, and only then are
/// the controls followed, so showing a value never writes it back. A stored value that is not offered (a hand-written
/// one) selects nothing, or what the app does with it (an unknown pull mode is the default, an unknown toast level is
/// All, an unknown auto-stash is Ask), and is left as it is. A value written elsewhere (the AI chat's Apply, a prompt's
/// "Always do this") shows while the window is open: read on the preference write worker, then set on the UI thread
/// without being written back; the default profile follows the profile store. UI thread.
/// </summary>
internal sealed class GeneralFetchPane : StackPanel, ISettingsRevealPane
{
    /// <summary>The intervals offered, in minutes, Off (0) first (GeneralSettings.offeredAutoFetchMinutes).</summary>
    internal static readonly IReadOnlyList<int> Intervals = [0, .. RepoTabSession.OfferedAutoFetchMinutes];

    /// <summary>The toast levels offered, as stored (ToastLevel.allCases), and their titles.</summary>
    internal static readonly IReadOnlyList<(string Value, string Title)> ToastLevels =
        [("all", "All"), ("errors", "Errors only")];

    /// <summary>The pull modes offered, the default first (GeneralSettings.pullModes, pullTitle).</summary>
    internal static readonly IReadOnlyList<(string Value, string Title)> PullModes =
    [
        ("fastForward", "Fast-forward if possible, else merge"), ("fastForwardOnly", "Fast-forward only"),
        ("rebase", "Rebase"),
    ];

    /// <summary>The auto-stash choices, Ask first (GeneralSettings.autoStashTitle).</summary>
    internal static readonly IReadOnlyList<(string Value, string Title)> AutoStashModes =
        [("ask", "Ask"), ("always", "Always stash"), ("never", "Never stash")];

    private const string PathHint = "Press Enter to use the path typed here.";

    private readonly SettingsWindow _window;
    private readonly WindowManager _manager;
    private readonly ProfileLibrary _library;
    private readonly StackPanel _skeletons = new() { Spacing = SettingsWindow.CardSpacing };
    private readonly StackPanel _content =
        new() { Spacing = SettingsWindow.CardSpacing, Visibility = Visibility.Collapsed };
    private readonly ComboBox _defaultProfile = new() { MinWidth = 160 };
    private readonly List<Guid?> _profileIds = [];
    private readonly ComboBox _pull = new() { MinWidth = 120 };
    private readonly ComboBox _autoStash = new() { MinWidth = 120 };
    private readonly ComboBox _interval = new() { MinWidth = 120 };
    private readonly ToggleSwitch _prune = SettingsRows.Switch("Prune on fetch");
    private readonly ToggleSwitch _submodules = SettingsRows.Switch("Update submodules automatically");
    private readonly ComboBox _toastLevel = new() { MinWidth = 120 };
    private readonly TextBox _mergeTool = new() { PlaceholderText = "git's merge.tool", MinWidth = 180, MaxWidth = 220 };
    private readonly ComboBox _gitMode = new() { MinWidth = 120 };
    private readonly Border _pathDivider = SettingsRows.Divider();
    private readonly Grid _pathRow;
    private readonly TextBox _gitPath = SettingsRows.Field("Git path", @"C:\Program Files\Git\cmd\git.exe", 260);
    private readonly Button _choose = SettingsRows.Button("Choose…");
    private readonly TextBlock _pathCaption;
    private readonly TextBlock _inUse = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 320 };
    private readonly TextBlock _inUseCaption;
    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private readonly Dictionary<string, FrameworkElement> _revealRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FrameworkElement> _revealGroups = new(StringComparer.Ordinal);

    /// <summary>The saved custom git ("" for automatic).</summary>
    private string _savedGit = string.Empty;

    /// <summary>"Custom" picked while no custom path is saved yet: the path row shows, git is still found
    /// automatically.</summary>
    private bool _customPicked;

    /// <summary>Why the last custom path was refused (not saved).</summary>
    private string? _gitError;

    /// <summary>Counts path checks and git lookups, so only the latest one's answer shows.</summary>
    private int _gitCheck;
    private int _inUseCheck;
    private bool _picking;

    /// <summary>A control is being set from its preference: its change handler writes nothing.</summary>
    private bool _showing;
    private bool _loaded;
    private bool _closed;

    internal GeneralFetchPane(SettingsWindow window)
    {
        _window = window;
        _manager = window.Manager;
        _library = window.Profiles;
        Spacing = SettingsWindow.CardSpacing;

        AutomationProperties.SetName(_defaultProfile, "Default profile");
        StackPanel newTabs = SettingsRows.Group("New tabs", null, out StackPanel newTabRows);
        newTabRows.Children.Add(Tagged("default_profile", SettingsRows.Row("Default profile",
            "New tabs use their repo's last profile, else this one. None: git uses your own config.", _defaultProfile)));

        StackPanel pullAndFetch = SettingsRows.Group("Pull and fetch", null, out StackPanel rows);
        rows.Children.Add(Tagged("pull", SettingsRows.Row("Pull", "What the command bar's Pull button does.",
            Choices(_pull, "Pull", PullModes))));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(Tagged("uncommitted_changes", SettingsRows.Row("Uncommitted changes",
            "On a checkout, pull or rebase. Always stash puts them in a stash first and brings them back after. Never "
            + "stash carries them to the other branch, and pulls and rebases as git does.",
            Choices(_autoStash, "Uncommitted changes", AutoStashModes))));
        rows.Children.Add(SettingsRows.Divider());
        AutomationProperties.SetName(_interval, "Fetch automatically");
        foreach (int minutes in Intervals)
            _interval.Items.Add(minutes == 0 ? "Off" : $"{minutes} min");
        rows.Children.Add(Tagged("fetch_automatically", SettingsRows.Row("Fetch automatically",
            "Fetches all remotes of each open tab at this interval, every 3 minutes by default. The repo's own hooks and "
            + "credential helpers never run in an automatic fetch.", _interval)));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(Tagged("prune_on_fetch", SettingsRows.Row("Prune on fetch",
            "Removes remote branches that no longer exist on their remote.", _prune)));
        rows.Children.Add(SettingsRows.Divider());
        rows.Children.Add(Tagged("update_submodules_automatically", SettingsRows.Row("Update submodules automatically",
            "Moves clean submodules to the commit this repository records after checkout, pull, merge, rebase, reset, "
            + "cherry-pick, revert and undo. Submodules with new commits, changes or a checked-out branch are left "
            + "alone.", _submodules)));

        StackPanel notifications = SettingsRows.Group("Notifications", null, out StackPanel notificationRows);
        notificationRows.Children.Add(Tagged("operation_toasts", SettingsRows.Row("Operation toasts",
            "A short card at the bottom right after a push, pull, fetch, commit or other operation, where an error shows "
            + "with its details. Errors only hides the successes.",
            Choices(_toastLevel, "Operation toasts", ToastLevels))));

        AutomationProperties.SetName(_mergeTool, "External merge tool");
        StackPanel mergeTool = SettingsRows.Group("Merge tool", null, out StackPanel mergeToolRows);
        mergeToolRows.Children.Add(Tagged("external_merge_tool", SettingsRows.Row("External merge tool",
            "A git mergetool name (vscode, kdiff3, meld…) for \"Open in external merge tool\". Empty: the tool your git "
            + "config names.", _mergeTool)));

        AutomationProperties.SetName(_gitMode, "Git executable");
        AutomationProperties.SetName(_choose, "Choose a git executable");
        _gitMode.Items.Add("Automatic");
        _gitMode.Items.Add("Custom");
        StackPanel git = SettingsRows.Group("Git", null, out StackPanel gitRows);
        gitRows.Children.Add(Tagged("git_executable", SettingsRows.Row("Git executable",
            "Automatic looks in PATH and in Git for Windows' folders. Histq needs git "
            + $"{GitExecutable.MinimumVersion.Major}.{GitExecutable.MinimumVersion.Minor} or later.", _gitMode)));
        var pathControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        pathControls.Children.Add(_gitPath);
        pathControls.Children.Add(_choose);
        _pathRow = SettingsRows.Row(SettingsRows.Label("Path", PathHint, out _pathCaption), pathControls);
        gitRows.Children.Add(_pathDivider);
        gitRows.Children.Add(_pathRow);
        gitRows.Children.Add(SettingsRows.Divider());
        gitRows.Children.Add(SettingsRows.Row(SettingsRows.Label("In use", " ", out _inUseCaption), _inUse));

        Button showOnboarding = SettingsRows.Button("Show Onboarding…");
        showOnboarding.Click += (_, _) => ShowOnboarding();
        StackPanel onboarding = SettingsRows.Group("Onboarding", null, out StackPanel onboardingRows);
        onboardingRows.Children.Add(Tagged("show_onboarding", SettingsRows.Row("Show onboarding",
            "The setup steps and the tour of the main window on a small demo repository. Every step can be skipped.",
            showOnboarding)));

        _revealGroups["New tabs"] = newTabs;
        _revealGroups["Pull and fetch"] = pullAndFetch;
        _revealGroups["Notifications"] = notifications;
        _revealGroups["Merge tool"] = mergeTool;
        _revealGroups["Git"] = git;
        _revealGroups["Onboarding"] = onboarding;
        AssertTagged();

        // Values written elsewhere (the AI chat's Apply, "Always do this"), followed until the window closes.
        Preferences preferences = _manager.Preferences;
        Action<PrefKey> follow = key => OnPreferenceChanged(preferences, key);
        WindowManager.PreferenceChanged += follow;
        _library.Changed += OnLibraryChanged;
        window.Closed += (_, _) =>
        {
            _closed = true;
            WindowManager.PreferenceChanged -= follow;
            _library.Changed -= OnLibraryChanged;
        };

        _skeletons.Children.Add(SettingsRows.SkeletonCard(1));
        _skeletons.Children.Add(SettingsRows.SkeletonCard(5));
        _skeletons.Children.Add(SettingsRows.SkeletonCard(1));
        foreach (StackPanel group in (StackPanel[])[newTabs, pullAndFetch, notifications, mergeTool, git, onboarding])
            _content.Children.Add(group);
        Children.Add(_skeletons);
        Children.Add(_content);
        _ = LoadAsync();
    }

    /// <summary>The preferences read off the UI thread.</summary>
    private sealed record Values(
        int Minutes, bool Prune, string? Level, string? Tool, string? Pull, string? AutoStash, bool Submodules,
        string? Git);

    private static Values Read(Preferences preferences) => new(
        preferences.Get<int>(PrefKey.AutoFetchMinutes), preferences.Get<bool>(PrefKey.PruneOnFetch),
        preferences.Get<string>(PrefKey.ToastLevel), preferences.Get<string>(PrefKey.MergeTool),
        preferences.Get<string>(PrefKey.PullMode), preferences.Get<string>(PrefKey.AutoStash),
        preferences.Get<bool>(PrefKey.AutoUpdateSubmodules), preferences.Get<string>(PrefKey.GitPath));

    /// <summary>Reads the preferences off the UI thread, shows them, then follows the controls; Default profile is filled
    /// again when the profile store answers ("None", disabled, until then). Never throws.</summary>
    private async Task LoadAsync()
    {
        Preferences preferences = _manager.Preferences;
        Values values;
        try
        {
            values = await Task.Run(() => Read(preferences));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("GeneralFetchPane (defaults shown)", error);
            values = new Values((int)PrefKey.AutoFetchMinutes.Default, (bool)PrefKey.PruneOnFetch.Default,
                (string)PrefKey.ToastLevel.Default, (string)PrefKey.MergeTool.Default, (string)PrefKey.PullMode.Default,
                (string)PrefKey.AutoStash.Default, (bool)PrefKey.AutoUpdateSubmodules.Default,
                (string)PrefKey.GitPath.Default);
        }

        if (_closed)
            return;

        Show(() =>
        {
            FillProfiles();
            _pull.SelectedIndex = IndexOf(PullModes, values.Pull, 0);
            _autoStash.SelectedIndex = IndexOf(AutoStashModes, values.AutoStash, 0);
            _interval.SelectedIndex = IntervalIndex(values.Minutes);
            _prune.IsOn = values.Prune;
            _submodules.IsOn = values.Submodules;
            _toastLevel.SelectedIndex = IndexOf(ToastLevels, values.Level, 0);
            // Saved as typed (a name the conflict editor finds not to be a tool name is refused when it runs it).
            _mergeTool.Text = values.Tool ?? "";
            _savedGit = values.Git?.Trim() ?? string.Empty;
            _gitPath.Text = _savedGit;
            ShowGit();
        });

        _defaultProfile.SelectionChanged += OnDefaultProfileChanged;
        _pull.SelectionChanged += (_, _) => SaveChoice(_pull, PullModes, PrefKey.PullMode);
        _autoStash.SelectionChanged += (_, _) => SaveChoice(_autoStash, AutoStashModes, PrefKey.AutoStash);
        _interval.SelectionChanged += OnIntervalChanged;
        _prune.Toggled += (_, _) => Save(PrefKey.PruneOnFetch, _prune.IsOn);
        _submodules.Toggled += (_, _) => Save(PrefKey.AutoUpdateSubmodules, _submodules.IsOn);
        _toastLevel.SelectionChanged += (_, _) => SaveChoice(_toastLevel, ToastLevels, PrefKey.ToastLevel);
        _mergeTool.TextChanged += (_, _) => _ = _manager.SetPreference(PrefKey.MergeTool, _mergeTool.Text);
        _gitMode.SelectionChanged += OnGitModeChanged;
        _gitPath.KeyDown += OnGitPathKeyDown;
        _choose.Click += (_, _) => _ = ChooseGitAsync();
        _skeletons.Visibility = Visibility.Collapsed;
        _content.Visibility = Visibility.Visible;
        _loaded = true;
        ContentShown?.Invoke(this, EventArgs.Empty);
        _ = ShowGitInUseAsync(Task.CompletedTask);

        // Never faults; the store is null when its file could not be read (the row then says so).
        await _library.LoadedAsync();
        Show(FillProfiles);
    }

    // MARK: Reveal

    public bool IsContentShown => _loaded;

    public event EventHandler? ContentShown;

    public FrameworkElement? RevealRow(string rowId) => _revealRows.GetValueOrDefault(rowId);

    public FrameworkElement? RevealGroup(string title) => _revealGroups.GetValueOrDefault(title);

    /// <summary><paramref name="row"/>, tagged with the catalog id <paramref name="id"/>.</summary>
    private Grid Tagged(string id, Grid row)
    {
        _revealRows[id] = row;
        return row;
    }

    /// <summary>Every General row of the AI chat's catalog has its tag here.</summary>
    [Conditional("DEBUG")]
    private void AssertTagged()
    {
        foreach (string id in AISettingsCatalog.Ids)
        {
            if (AISettingsCatalog.LocationOf(id) is { PaneId: "general", RowId: { } rowId })
                Debug.Assert(_revealRows.ContainsKey(rowId), $"GeneralFetchPane: no row tagged {rowId}");
        }
    }

    // MARK: Onboarding

    /// <summary>Show Onboarding…: Settings closes first, then Help › Show Onboarding… runs on the front main window (the
    /// one Settings opened over, else the first open): a running onboarding's window comes forward instead.
    /// </summary>
    private void ShowOnboarding()
    {
        if (_manager.Windows.Count == 0)
            return;
        MainWindow target = _manager.Windows.Any(each => ReferenceEquals(each, _window.Owner)) ? _window.Owner : _manager.Windows[0];
        _window.Close();
        Accelerators.Run(ShortcutCommand.ShowOnboarding, target);
    }

    // MARK: Default profile

    /// <summary>"None", then every profile, the store's default selected; "Unavailable" (disabled) when the store could
    /// not be read. Called inside <see cref="Show"/>.</summary>
    private void FillProfiles()
    {
        _defaultProfile.Items.Clear();
        _profileIds.Clear();
        if (_library.Store is not { } store)
        {
            _defaultProfile.Items.Add(_library.State == ProfileLibraryState.Failed ? "Unavailable" : "None");
            _defaultProfile.SelectedIndex = 0;
            _defaultProfile.IsEnabled = false;
            return;
        }

        _defaultProfile.IsEnabled = true;
        _defaultProfile.Items.Add("None");
        _profileIds.Add(null);
        foreach (Profile profile in store.Profiles)
        {
            _defaultProfile.Items.Add(SettingsRows.ProfileName(profile));
            _profileIds.Add(profile.Id);
        }

        _defaultProfile.SelectedIndex = Math.Max(0, _profileIds.IndexOf(store.DefaultProfile?.Id));
    }

    /// <summary>The store changed (here, on the Profiles page, a read finished): the list follows. UI thread.</summary>
    private void OnLibraryChanged(object? sender, EventArgs e)
    {
        if (_loaded)
            Show(FillProfiles);
    }

    /// <summary>A profile picked (or None): the store's default, saved; a profile deleted meanwhile is not set.</summary>
    private void OnDefaultProfileChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showing || _defaultProfile.SelectedIndex is not (int index and >= 0) || index >= _profileIds.Count)
            return;
        Guid? id = _profileIds[index];
        _ = _library.UpdateAsync(latest => id is { } picked && latest.ProfileById(picked) is null
            ? latest
            : latest with { DefaultProfileId = id });
    }

    // MARK: Changes

    /// <summary>Saves a change made here (not one being shown).</summary>
    private void Save<T>(PrefKey key, T value)
    {
        if (!_showing && !_closed)
            _ = _manager.SetPreference(key, value);
    }

    /// <summary>Saves the stored value of the choice picked in <paramref name="box"/>.</summary>
    private void SaveChoice(ComboBox box, IReadOnlyList<(string Value, string Title)> options, PrefKey key)
    {
        if (box.SelectedIndex is int index && index >= 0 && index < options.Count)
            Save(key, options[index].Value);
    }

    /// <summary>An interval picked: saved, and every open tab's timer follows it.</summary>
    private void OnIntervalChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_interval.SelectedIndex is int index && index >= 0 && index < Intervals.Count)
            Save(PrefKey.AutoFetchMinutes, Intervals[index]);
    }

    // MARK: Git

    private bool IsCustom => _savedGit.Length > 0 || _customPicked;

    /// <summary>The mode, and the path row with its hint or the last refusal, for the custom git.</summary>
    private void ShowGit()
    {
        Show(() => _gitMode.SelectedIndex = IsCustom ? 1 : 0);
        Visibility pathShown = IsCustom ? Visibility.Visible : Visibility.Collapsed;
        _pathDivider.Visibility = pathShown;
        _pathRow.Visibility = pathShown;
        SettingsRows.SetCaption(_pathCaption, PathHint, _gitError);
    }

    /// <summary>Automatic forgets the custom path (GeneralSettings.setCustom), then git is looked for again; Custom
    /// shows the path row.</summary>
    private void OnGitModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_showing || _gitMode.SelectedIndex is not (int index and >= 0))
            return;
        bool custom = index == 1;
        _gitError = null;
        _gitCheck++;
        _customPicked = custom;
        if (!custom && _savedGit.Length > 0)
        {
            _savedGit = string.Empty;
            _ = ShowGitInUseAsync(_manager.SetPreference(PrefKey.GitPath, string.Empty));
        }

        ShowGit();
    }

    private void OnGitPathKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        e.Handled = true;
        _ = UseGitAsync(_gitPath.Text);
    }

    /// <summary>Choose…: a file picker for an <c>.exe</c>, owned by the Settings window; the picked path is used as if
    /// typed.</summary>
    private async Task ChooseGitAsync()
    {
        if (_picking)
            return;
        _picking = true;
        string? path;
        try
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add(".exe");
            // An unpackaged app's picker needs its owner window.
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(_window));
            StorageFile? file = await picker.PickSingleFileAsync();
            path = file?.Path;
        }
        catch (Exception error)
        {
            Trace.WriteLine($"Histq: git picker failed: {error.Message}");
            return;
        }
        finally
        {
            _picking = false;
        }

        if (_closed || string.IsNullOrEmpty(path))
            return;
        _gitPath.Text = path;
        await UseGitAsync(path);
    }

    /// <summary>Checks the git at <paramref name="text"/> (trimmed) off the UI thread and saves it only when it runs
    /// and is new enough, so a typo never leaves every tab without git (GeneralSettings.useGit). A path on a share or a
    /// device path is refused before anything touches it. Open tabs keep the git they started with; new tabs use the
    /// new one.</summary>
    private async Task UseGitAsync(string text)
    {
        int check = ++_gitCheck;
        string path = text.Trim();
        string? error = null;
        if (!Path.IsPathFullyQualified(path))
            error = "Enter an absolute path.";
        else if (GitWarmup.IsRefusedOverride(path))
            error = "Histq only runs a git.exe on this computer, not on a network share or a device path.";
        else
        {
            try
            {
                await Task.Run(() => GitExecutable.ResolveAsync(path));
            }
            catch (Exception failure)
            {
                error = Message(failure);
            }
        }

        if (_closed || check != _gitCheck)
            return;
        _gitError = error;
        if (error is null)
        {
            _savedGit = path;
            _gitPath.Text = path;
            _ = ShowGitInUseAsync(_manager.SetPreference(PrefKey.GitPath, path));
        }

        ShowGit();
    }

    /// <summary>The git new tabs run (GitWarmup.GitAsync of the saved preference), looked for off the UI thread once
    /// <paramref name="after"/> (a queued preference write) is done; its version, and its path as the row's
    /// hint, or why none is usable.</summary>
    private async Task ShowGitInUseAsync(Task after)
    {
        int check = ++_inUseCheck;
        _inUse.Text = "…";
        _inUse.Foreground = SettingsRows.Secondary;
        SettingsRows.SetCaption(_inUseCaption, " ", null);
        Preferences preferences = _manager.Preferences;
        (GitExecutable? found, string? error) = await Task.Run(async () =>
        {
            try
            {
                await after.ConfigureAwait(false);
                // Read here, never on the UI thread: a write holds the preferences' lock while it saves the file.
                string path = preferences.Get<string>(PrefKey.GitPath);
                GitExecutable git = await GitWarmup.GitAsync(path).ConfigureAwait(false);
                return ((GitExecutable?)git, (string?)null);
            }
            catch (Exception failure)
            {
                return (null, Message(failure));
            }
        });
        if (_closed || check != _inUseCheck)
            return;
        if (found is not null)
        {
            _inUse.Text = string.Create(CultureInfo.InvariantCulture, $"git {found.Version}");
            _inUse.ClearValue(TextBlock.ForegroundProperty);
            SettingsRows.SetCaption(_inUseCaption, DisplayText.Sanitize(found.ExecutablePath), null);
        }
        else
        {
            _inUse.Text = error ?? "Git was not found.";
            _inUse.Foreground = SettingsRows.Error;
        }
    }

    /// <summary>Why a git can't be used, as GeneralSettings.message says it (paths sanitized).</summary>
    private static string Message(Exception error) => error is GitExecutableError git
        ? git.Kind switch
        {
            GitExecutableErrorKind.NotFound => "Git was not found.",
            GitExecutableErrorKind.NotExecutable => $"Git at {DisplayText.Sanitize(git.ExecutablePath ?? "")} cannot run.",
            GitExecutableErrorKind.TooOld =>
                $"Git {git.Version} is too old; Histq needs {GitExecutable.MinimumVersion.Major}."
                + $"{GitExecutable.MinimumVersion.Minor}.",
            GitExecutableErrorKind.UnrecognizedVersion => "That file did not report a git version.",
            _ => DisplayText.Sanitize(git.Message),
        }
        : "Git could not be checked.";

    // MARK: Values written elsewhere

    /// <summary>A preference was written (the write worker): a row's new value is read here, then shown on the UI
    /// thread. The merge tool's field and the git path are not followed (no Apply writes them; typing would race its
    /// own writes).</summary>
    private void OnPreferenceChanged(Preferences preferences, PrefKey key)
    {
        if (_closed)
            return;
        try
        {
            Follow(preferences, key);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("GeneralFetchPane (a changed preference not shown)", error);
        }
    }

    /// <summary>Reads the row's new value (the write worker) and shows it on the UI thread.</summary>
    private void Follow(Preferences preferences, PrefKey key)
    {
        switch (key)
        {
            case PrefKey.AutoFetchMinutes:
                int minutes = preferences.Get<int>(key);
                ShowLater(() => _interval.SelectedIndex = IntervalIndex(minutes));
                break;
            case PrefKey.PruneOnFetch:
                bool prune = preferences.Get<bool>(key);
                ShowLater(() => _prune.IsOn = prune);
                break;
            case PrefKey.AutoUpdateSubmodules:
                bool submodules = preferences.Get<bool>(key);
                ShowLater(() => _submodules.IsOn = submodules);
                break;
            case PrefKey.ToastLevel:
                ShowChoice(_toastLevel, ToastLevels, preferences.Get<string>(key));
                break;
            case PrefKey.PullMode:
                ShowChoice(_pull, PullModes, preferences.Get<string>(key));
                break;
            case PrefKey.AutoStash:
                ShowChoice(_autoStash, AutoStashModes, preferences.Get<string>(key));
                break;
        }
    }

    /// <summary>Selects <paramref name="value"/> in <paramref name="box"/> on the UI thread (an unknown one: the first
    /// option, what the app does with it).</summary>
    private void ShowChoice(ComboBox box, IReadOnlyList<(string Value, string Title)> options, string? value) =>
        ShowLater(() => box.SelectedIndex = IndexOf(options, value, 0));

    /// <summary>Runs <see cref="Show"/> on the UI thread; ignored until the page is loaded (its load shows the stored
    /// values), as Appearance does.</summary>
    private void ShowLater(Action set) => _ui.TryEnqueue(() =>
    {
        if (_loaded)
            Show(set);
    });

    /// <summary>Sets a control from its preference without its handler writing it back. UI thread.</summary>
    private void Show(Action set)
    {
        if (_closed)
            return;
        bool was = _showing;
        _showing = true;
        try
        {
            set();
        }
        finally
        {
            _showing = was;
        }
    }

    /// <summary><paramref name="box"/> named <paramref name="name"/>, listing the titles of
    /// <paramref name="options"/>.</summary>
    private static ComboBox Choices(ComboBox box, string name, IReadOnlyList<(string Value, string Title)> options)
    {
        AutomationProperties.SetName(box, name);
        foreach ((string _, string title) in options)
            box.Items.Add(title);
        return box;
    }

    /// <summary>The index of <paramref name="value"/> in <paramref name="options"/>; <paramref name="fallback"/> for one
    /// not offered.</summary>
    internal static int IndexOf(IReadOnlyList<(string Value, string Title)> options, string? value, int fallback)
    {
        for (int at = 0; at < options.Count; at++)
        {
            if (string.Equals(options[at].Value, value, StringComparison.Ordinal))
                return at;
        }

        return fallback;
    }

    /// <summary>The offered interval's index; -1 (nothing selected) for one not offered.</summary>
    private static int IntervalIndex(int minutes)
    {
        for (int at = 0; at < Intervals.Count; at++)
        {
            if (Intervals[at] == minutes)
                return at;
        }

        return -1;
    }

    /// <summary>The pull mode's name (GeneralSettings.pullTitle): an unknown one is the default's.</summary>
    internal static string PullTitle(string mode) => PullModes[IndexOf(PullModes, mode, 0)].Title;
}
