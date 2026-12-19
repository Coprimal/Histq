// The clone form of the Clone dialog (CloneDialog.cs: its port notes from WelcomeView.swift at 888c259 and 76522de
// and its Windows deviations), made host-independent so the Clone dialog, the Welcome page's Clone card and the
// onboarding's Clone step show the same form (M12 task 5.1): the fields, the Source picker and its repository list,
// the clone's run (Start, Stop) and its progress. The host shows Root and follows CanStartChanged, Running and
// Finished.
using System.Diagnostics;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Shell.Dialogs;

/// <summary>
/// The clone form, host-independent (<see cref="CloneDialog"/>'s dialog hosts it): the URL, the location (the folder
/// picker) and the folder name, "Clone submodules", the Source picker with a GitHub source's repository list, and the
/// clone's run with its progress, under <see cref="Root"/>. <see cref="StartAsync"/> (Clone) and <see cref="Stop"/>
/// (Cancel, the host's close) drive it; <see cref="CanStartChanged"/>, <see cref="Running"/> and
/// <see cref="Finished"/> tell the host. UI thread.
/// </summary>
internal sealed partial class CloneFormView
{
    /// <summary>The pause after the last key before the folder is checked as typed.</summary>
    private static readonly TimeSpan TypingPause = TimeSpan.FromMilliseconds(250);

    private readonly CloneDialogRequest _request;
    private readonly DispatcherQueue _dispatcher;
    private readonly TextBox _url = Box("URL", "https://github.com/owner/repo.git");
    private readonly TextBox _name = Box("Folder name", "");
    private readonly TextBlock _location = new()
    {
        TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Button _choose = new() { Content = "Choose" };
    private readonly CheckBox _submodules = new() { Content = "Clone submodules", IsChecked = true };
    private readonly TextBlock _error = SettingsRows.ErrorText();
    private readonly ProgressBar _bar = new() { IsIndeterminate = true, Minimum = 0, Maximum = 1 };
    private readonly TextBlock _line = new()
    {
        FontSize = 12,
        Opacity = 0.7,
        TextTrimming = TextTrimming.CharacterEllipsis,
        MaxWidth = 380,
    };
    private readonly StackPanel _status = new() { Spacing = 4, Visibility = Visibility.Collapsed };

    // The GitHub source (WelcomeModel's repository list and the CloneCard's Source picker).

    /// <summary>The most repository rows the list shows at once before it scrolls.</summary>
    private const double RepoListMaxHeight = 240;

    private readonly ProfileLibrary? _library;
    private readonly ComboBox _source = new() { Header = "Source", HorizontalAlignment = HorizontalAlignment.Stretch };
    /// <summary>The Source picker's entries, in its order: null is "URL".</summary>
    private readonly List<GitHubSource?> _sourceEntries = [];
    private readonly StackPanel _repoRow = new() { Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly TextBlock _repoCaption = SettingsRows.Caption(string.Empty);
    private readonly Border _repoSkeleton;
    private readonly Button _reload;
    private readonly ProgressRing _spinner;
    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly TextBox _search = new()
    {
        PlaceholderText = "Search repositories",
        IsSpellCheckEnabled = false,
        IsTextPredictionEnabled = false,
    };
    private readonly ListView _repos = new()
    {
        SelectionMode = ListViewSelectionMode.Single,
        MaxHeight = RepoListMaxHeight,
    };
    private readonly TextBlock _reposEmpty = SettingsRows.Caption(string.Empty);
    private readonly StackPanel _repoActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Button _tryAgain = SettingsRows.Button("Try Again");
    private readonly Button _openSettings = SettingsRows.Button("Open Settings");

    /// <summary>The source: null is the typed URL.</summary>
    private GitHubSource? _cloneSource;
    /// <summary>The source was set (by the user, or once to GitHub for a connected account): the default no longer
    /// applies.</summary>
    private bool _sourceChosen;
    /// <summary>The Source picker's items or selection are being set in code: its selection change is not a
    /// pick.</summary>
    private bool _updatingSources;
    private RepoList _repoList = new RepoList.Idle();
    /// <summary>A reload runs while the last loaded repositories stay listed.</summary>
    private bool _isRefreshing;
    /// <summary>The repository picked in the list; its URL is in the URL box.</summary>
    private long? _selectedRepoId;
    /// <summary>The profile whose repositories the list holds (or is loading): the one a GitHub clone runs as.</summary>
    private Guid? _repoProfileId;
    /// <summary>That profile's account when the list was asked for: another account on the same profile reloads.</summary>
    private HostingAccount? _repoAccount;
    private int _reposTurn;
    private CancellationTokenSource? _reposCancel;
    private int _filterTurn;
    /// <summary>The list's items are being set in code: its selection change is not a pick.</summary>
    private bool _showingRepos;

    private string _parent = "";
    private string _repoName = "";
    private string? _folderProblem;

    /// <summary>The last clone failed (<see cref="CloneFlow.InlineFailure"/>, raw): shown under the fields until a
    /// field changes or Clone is pressed again; it never turns Clone off.</summary>
    private string? _runFailure;
    private int _folderTurn;
    private bool _picking;
    private CancellationTokenSource? _cancel;
    private bool _stopping;
    /// <summary>The form ended (<see cref="Finished"/> raised): late answers are dropped.</summary>
    private bool _closing;
    /// <summary>What <see cref="Refresh"/> last told the host.</summary>
    private bool? _toldCanStart;
    private bool? _toldRunning;

    /// <summary>The run's number: a line from an ended run is dropped.</summary>
    private int _runTurn;

    /// <summary>The newest progress line not shown yet (raw) and whether a post to show it is queued; any thread, under
    /// the lock.</summary>
    private readonly Lock _lineGate = new();
    private string? _pendingLine;
    private bool _linePosted;

    /// <summary>The form for <paramref name="request"/> (its <see cref="CloneDialogRequest.WindowClosed"/> is the
    /// host's close: a failed clone then ends the form rather than keeping it; the host calls <see cref="Stop"/> on
    /// it), its source the URL (GitHub once a connected account is found), or <paramref name="source"/> from the
    /// start, as if the user picked it (a GitHub source: the account it resolves to).</summary>
    public CloneFormView(CloneDialogRequest request, GitHubSource? source = null)
    {
        _request = request;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _error.Visibility = Visibility.Collapsed;
        _error.MaxWidth = 380;
        AutomationProperties.SetName(_choose, "Choose the location");
        AutomationProperties.SetName(_submodules, "Clone submodules");
        AutomationProperties.SetName(_line, "Clone progress");
        AutomationProperties.SetLiveSetting(_line, AutomationLiveSetting.Polite);
        _status.Children.Add(_bar);
        _status.Children.Add(_line);
        _library = request.Profiles;
        _repoSkeleton = new Border
        {
            Width = 200,
            Height = 12,
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor")),
        };
        AutomationProperties.SetName(_repoSkeleton, "Loading");
        _reload = new Button
        {
            Content = new FontIcon { Glyph = ReloadGlyph, FontSize = 11 },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
        };
        AutomationProperties.SetName(_reload, "Reload the repositories");
        ToolTipService.SetToolTip(_reload, "Reload the repositories");
        _spinner = new ProgressRing
        {
            Width = PaletteResources.Double("SpinnerSize"),
            Height = PaletteResources.Double("SpinnerSize"),
            IsActive = false,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        AutomationProperties.SetName(_spinner, "Loading");
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) =>
        {
            if (_spinner.IsActive)
                _spinner.Opacity = 1;
        };
        AutomationProperties.SetName(_source, "Source");
        AutomationProperties.SetName(_search, "Search repositories");
        AutomationProperties.SetName(_repos, "Repository");
        _repos.ChoosingItemContainer += OnChoosingRepoContainer;
        _repos.ContainerContentChanging += OnRepoContainerChanging;
        Root = Build();
        SetParent(request.Parent);
        _url.TextChanged += (_, _) => OnUrlChanged();
        // Follow-up #54: a folder name is one path segment, capped as the other name boxes are.
        _name.MaxLength = OperationDialogs.NameMaxLength;
        _name.TextChanged += (_, _) => _ = CheckFolderAsTypedAsync();
        _choose.Click += (_, _) => _ = ChooseParentAsync();
        _source.SelectionChanged += (_, _) => OnSourcePicked();
        _search.TextChanged += (_, _) => _ = FilterAsync();
        // Preview: a TextBox takes Up/Down for its caret and the dialog takes Enter for Clone before KeyDown.
        _search.PreviewKeyDown += OnSearchKeyDown;
        _repos.SelectionChanged += (_, _) => OnRepoPicked();
        _reload.Click += (_, _) => LoadRepositories();
        _tryAgain.Click += (_, _) => LoadRepositories();
        _openSettings.Click += (_, _) => request.OpenIntegrations?.Invoke();
        UpdateSources();
        ShowSource();
        Refresh();
        if (source is not null)
        {
            SetSource(source);
            UpdateSources();
        }

        _ = DefaultToGitHubAsync();
    }

    /// <summary>The form's fields, list and progress: what the host shows.</summary>
    public UIElement Root { get; }

    /// <summary>Clone can be pressed now (a URL, a location, a folder name, no problem known, nothing
    /// running).</summary>
    public bool CanStart => CanSubmit();

    /// <summary><see cref="CanStart"/> changed (raised in the turn of the change; the host reads
    /// <see cref="CanStart"/> once for its first value).</summary>
    public event Action<bool>? CanStartChanged;

    /// <summary><see cref="IsBusy"/> changed: true once Clone was pressed, false once the clone ended or the form took
    /// its fields back (a folder problem, a failure kept in the form).</summary>
    public event Action<bool>? Running;

    /// <summary>The form ended (once): the clone's outcome, or null when it ended without one (<see cref="Stop"/>
    /// before Clone was pressed, or while Clone's folder check ran). A failure kept in the form does not end it. The
    /// host closes (the dialog hides).</summary>
    public event Action<CloneOutcome?>? Finished;

    /// <summary>The clone once Clone started it; null before, and again once a failure kept in the form took it
    /// back.</summary>
    public Task<CloneOutcome>? Run { get; private set; }

    /// <summary>Clone was pressed and the form has not ended or taken its fields back: its folder check or the clone
    /// runs. The host's close then stops it (<see cref="Stop"/>) rather than closing.</summary>
    public bool IsBusy => IsRunning || _starting;

    /// <summary>Stops a clone that runs, without its host (the dialog's ShowAsync failed). UI thread.</summary>
    public void Abandon() => _cancel?.Cancel();

    /// <summary>The keyboard focus on the first field: the URL box, or the search box with a GitHub source (the
    /// dialog's Opened).</summary>
    public void FocusFirstField()
    {
        if (_cloneSource is null)
            _url.Focus(FocusState.Programmatic);
        else
            _search.Focus(FocusState.Programmatic);
    }

    /// <summary>The host is gone (the dialog closed): the form stops following the profiles and drops the
    /// repository list's answers.</summary>
    public void Detach()
    {
        if (_library is not null)
            _library.Changed -= OnProfilesChanged;
        _spinnerTimer.Stop();
        _reposCancel?.Cancel();
        _reposTurn++;
    }

    private bool IsRunning => Run is { IsCompleted: false };

    /// <summary>The folder name field, or the URL's repository name when it is empty (the Mac's
    /// effectiveFolderName).</summary>
    private string FolderName => _name.Text.Trim() is { Length: > 0 } typed ? typed : _repoName;

    private StackPanel Build()
    {
        var location = new Grid { ColumnSpacing = 8 };
        location.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        location.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        location.Children.Add(_location);
        Grid.SetColumn(_choose, 1);
        location.Children.Add(_choose);
        var locationField = new StackPanel { Spacing = 4 };
        locationField.Children.Add(new TextBlock { Text = "Location", FontSize = 12, Opacity = 0.7 });
        locationField.Children.Add(location);
        var submodulesField = new StackPanel { Spacing = 2 };
        submodulesField.Children.Add(_submodules);
        submodulesField.Children.Add(new TextBlock
        {
            Text = "Also clones the submodules it has, at every level.",
            FontSize = 12,
            Opacity = 0.7,
            TextWrapping = TextWrapping.Wrap,
        });

        var repoHeader = new Grid { ColumnSpacing = 8 };
        repoHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        repoHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        repoHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        repoHeader.Children.Add(new TextBlock
        {
            Text = "Repository",
            FontSize = 12,
            Opacity = 0.7,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _spinner.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_spinner, 1);
        repoHeader.Children.Add(_spinner);
        Grid.SetColumn(_reload, 2);
        repoHeader.Children.Add(_reload);
        _repoActions.Children.Add(_tryAgain);
        _repoActions.Children.Add(_openSettings);
        _repoCaption.MaxWidth = 380;
        _reposEmpty.Margin = new Thickness(0, 4, 0, 4);
        foreach (UIElement part in new UIElement[]
                 { repoHeader, _repoCaption, _repoSkeleton, _search, _repos, _reposEmpty, _repoActions })
            _repoRow.Children.Add(part);

        var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
        foreach (UIElement field in new UIElement[]
                 { _source, _url, _repoRow, locationField, _name, submodulesField, _error, _status })
            panel.Children.Add(field);
        if (_library is null)
            _source.Visibility = Visibility.Collapsed;
        foreach (TextBox box in new[] { _url, _name })
            box.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter)
                    return;
                e.Handled = true;
                _ = StartAsync();
            };
        if (_library is not null)
            _library.Changed += OnProfilesChanged;
        return panel;
    }

    /// <summary>Clone's final folder check runs (before git): Cancel then only closes.</summary>
    private bool _starting;

    /// <summary>A URL, a location, a folder name and no problem known, while nothing runs (the Mac's canClone: never
    /// into a typed folder name without a repository name), and with the GitHub source a listed repository picked
    /// (never a hidden typed URL).</summary>
    private bool CanSubmit() =>
        !IsRunning && !_starting && _parent.Length > 0 && _repoName.Length > 0 && UrlProblem() is null
        && FolderName.Length > 0 && CloneFlow.FolderNameProblem(FolderName) is null && _folderProblem is null
        && (_cloneSource is null || SelectedRepository() is not null);

    /// <summary>Tells the host what changed: <see cref="CanStartChanged"/> and <see cref="Running"/>.</summary>
    private void Refresh()
    {
        bool canStart = CanSubmit();
        if (_toldCanStart != canStart)
        {
            _toldCanStart = canStart;
            CanStartChanged?.Invoke(canStart);
        }

        bool busy = IsBusy;
        if (_toldRunning != busy)
        {
            _toldRunning = busy;
            Running?.Invoke(busy);
        }
    }

    /// <summary>Why the URL cannot be cloned; null when it can, is empty, or is a hidden typed URL the GitHub source
    /// does not clone.</summary>
    private string? UrlProblem()
    {
        string url = _url.Text.Trim();
        if (url.Length == 0 || (_cloneSource is not null && SelectedRepository() is null))
            return null;
        try
        {
            GitOperations.ValidateRemoteUrl(url);
            return null;
        }
        catch (GitOperationError)
        {
            return "Enter a repository URL or path.";
        }
    }

    /// <summary>The URL box's text (the Welcome state carries it to the next form after Cancel).</summary>
    internal string UrlText => _url.Text;

    /// <summary>Puts <paramref name="url"/> in the URL box as typing does (its repository name proposed). A fresh
    /// form only.</summary>
    internal void RestoreUrl(string url)
    {
        _url.Text = url;
        OnUrlChanged();
    }

    /// <summary>The URL changed: another repository name replaces the folder name (an edit included; the same name
    /// keeps an edit, as the Mac's cloneURL didSet), the name box's placeholder shows it, and the URL is checked.</summary>
    private void OnUrlChanged()
    {
        string name = CloneFlow.RepoName(_url.Text);
        if (!string.Equals(name, _repoName, StringComparison.Ordinal))
        {
            _repoName = name;
            _name.PlaceholderText = name;
            // Its change checks the folder again.
            _name.Text = name;
        }

        _runFailure = null;
        ShowProblem();
    }

    /// <summary>The first problem known (the URL's, the folder name's, the folder's), sanitized under the fields;
    /// collapsed for none.</summary>
    private void ShowProblem()
    {
        string? problem = UrlProblem()
            ?? (FolderName.Length > 0 ? CloneFlow.FolderNameProblem(FolderName) : null)
            ?? _folderProblem
            ?? _runFailure;
        _error.Text = problem is null ? string.Empty : DisplayText.Sanitize(problem, 400);
        _error.Visibility = problem is null ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    /// <summary>The folder (location and name) checked once typing paused, off the UI thread; a newer change drops an
    /// older answer.</summary>
    private async Task CheckFolderAsTypedAsync()
    {
        int turn = ++_folderTurn;
        _folderProblem = null;
        _runFailure = null;
        ShowProblem();
        string name = FolderName;
        string parent = _parent;
        if (parent.Length == 0 || name.Length == 0 || CloneFlow.FolderNameProblem(name) is not null)
            return;
        await Task.Delay(TypingPause);
        // Clone pressed meanwhile: it checks the folder itself (and git makes it once it runs).
        if (turn != _folderTurn || IsRunning || _starting)
            return;
        string? problem = await Task.Run(() => CloneFlow.DestinationProblem(parent, name));
        if (turn != _folderTurn || IsRunning || _starting)
            return;
        _folderProblem = problem;
        ShowProblem();
    }

    /// <summary>Choose: the folder picker; the folder picked becomes the location (raw), checked again.</summary>
    private async Task ChooseParentAsync()
    {
        if (_picking || IsRunning)
            return;
        _picking = true;
        try
        {
            if (await _request.PickFolder() is { } folder && !IsRunning)
                SetParent(folder);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Clone folder picker", error);
        }
        finally
        {
            _picking = false;
        }
    }

    private void SetParent(string parent)
    {
        // A drive root keeps its separator.
        _parent = Path.TrimEndingDirectorySeparator(parent);
        _location.Text = _parent.Length == 0 ? "No folder chosen" : DisplayText.Sanitize(KeyPaths.Abbreviated(_parent));
        _location.Opacity = _parent.Length == 0 ? 0.6 : 1;
        ToolTipService.SetToolTip(_location, _parent.Length == 0 ? null : DisplayText.Sanitize(_parent));
        _ = CheckFolderAsTypedAsync();
    }

    /// <summary>Clone (the host's button, Enter): in this turn the fields and Clone turn off and "Starting…" shows; the
    /// folder is checked once more off the UI thread (a problem keeps the form), then the clone starts off the UI
    /// thread.</summary>
    public async Task StartAsync()
    {
        if (!CanSubmit())
            return;
        string url = _url.Text.Trim();
        // Again at the start (the list's rows refuse it already): a URL from a GitHub list clones only when it is https
        // on the loaded list's account host.
        if (_cloneSource is not null
            && (_repoList is not RepoList.Loaded listed || CloneRepos.CloneRefusal(url, listed.Account) is not null))
        {
            ShowProblem();
            return;
        }

        string parent = _parent;
        string name = FolderName;
        bool withSubmodules = _submodules.IsChecked == true;
        // A repository from a profile's GitHub list clones as that profile (read now: a list answer may come in
        // during the folder check below); a typed URL as the request says (the default profile).
        Guid? profileId = _cloneSource is null ? null : _repoProfileId;
        // A pending typed check must not clear the answer below.
        ++_folderTurn;
        _runFailure = null;
        _error.Visibility = Visibility.Collapsed;
        _starting = true;
        SetInputsEnabled(false);
        _bar.IsIndeterminate = true;
        _status.Visibility = Visibility.Visible;
        ShowLine("Starting…");
        Refresh();
        string? problem = await Task.Run(() => CloneFlow.DestinationProblem(parent, name));
        _starting = false;
        if (_closing || _stopping)
        {
            Close();
            return;
        }

        if (problem is not null)
        {
            _folderProblem = problem;
            _status.Visibility = Visibility.Collapsed;
            SetInputsEnabled(true);
            ShowProblem();
            return;
        }

        int turn = ++_runTurn;
        _cancel = new CancellationTokenSource();
        CancellationToken token = _cancel.Token;
        ProfileLibrary? library = _library;
        Func<CancellationToken, Task<CloneContext>> context = profileId is { } id && library is not null
            ? ct => ProfileContextAsync(_request.Context, library, id, ct)
            : _request.Context;
        Run = Task.Run(async () =>
        {
            CloneOutcome outcome = await CloneFlow.RunAsync(
                url, Path.Combine(parent, name), withSubmodules, context, line => Report(line, turn), token)
                .ConfigureAwait(false);
            // Before the tab opens, so its session resolves the repo to the profile it was cloned as (Remember reads
            // the disk: off the UI thread; the save itself is not waited for).
            if (outcome is CloneOutcome.Cloned cloned && profileId is { } remembered && library is not null)
            {
                try
                {
                    _ = library.UpdateAsync(store => store.Remember(remembered, cloned.Folder));
                }
                catch (Exception error)
                {
                    // The clone still opens, with the repo's default profile.
                    CrashLog.Recovered("Clone (profile not remembered)", error);
                }
            }

            return outcome;
        });
        Refresh();
        CloneOutcome? outcome = null;
        try
        {
            outcome = await Run;
        }
        catch (Exception error)
        {
            // RunAsync never throws; AskAsync's await reports it to its caller.
            Debug.WriteLine($"CloneFormView: the clone faulted: {error.GetType().Name}");
        }

#if HISTQ_QA
        _qaOutcome = outcome?.GetType().Name;
#endif
        // Failed, with the dialog still up and not stopping: the form stays (its unfinished folder already removed by
        // RunAsync), the error under the fields and every field back on, so the URL or the folder can be fixed and
        // Clone pressed again; Cancel then closes with no outcome (no toast).
        if (outcome is CloneOutcome.Failed failed && turn == _runTurn && !_closing && !_stopping
            && !_request.WindowClosed.IsCancellationRequested)
        {
            Run = null;
            _cancel?.Dispose();
            _cancel = null;
            _bar.IsIndeterminate = false;
            _status.Visibility = Visibility.Collapsed;
            SetInputsEnabled(true);
            _runFailure = CloneFlow.InlineFailure(failed);
            ShowProblem();
            return;
        }

        Close(outcome);
    }

    /// <summary>Cancel, Esc or the host's close while the clone runs: git stops (once); the form ends
    /// (<see cref="Finished"/>) when the clone ended. Before Clone started, the form just ends. UI thread.</summary>
    public void Stop()
    {
        if (!IsRunning && !_starting)
        {
            if (Run is null && !_starting)
                Close();
            return;
        }

        if (_stopping)
            return;
        _stopping = true;
        ShowLine("Stopping…");
        _cancel?.Cancel();
    }

    /// <summary>Ends the form (once): <see cref="Running"/> false when it was told true, then <see cref="Finished"/>
    /// with <paramref name="outcome"/>. Clone stays off (no <see cref="CanStartChanged"/>) while the host
    /// closes.</summary>
    private void Close(CloneOutcome? outcome = null)
    {
        if (_closing)
            return;
        _closing = true;
        if (_toldRunning == true)
        {
            _toldRunning = false;
            Running?.Invoke(false);
        }

        Finished?.Invoke(outcome);
    }

    private void SetInputsEnabled(bool enabled)
    {
        _url.IsEnabled = enabled;
        _name.IsEnabled = enabled;
        _choose.IsEnabled = enabled;
        _submodules.IsEnabled = enabled;
        _source.IsEnabled = enabled;
        foreach (Control control in new Control[] { _search, _repos, _reload, _tryAgain, _openSettings })
            control.IsEnabled = enabled;
    }

    /// <summary>What a repository from a profile's GitHub list clones as (the Mac's clone with its profileID): the
    /// request's git and environment, with profile <paramref name="profileId"/> (the default one when it was deleted)
    /// and its account tokens from Credential Manager, so <see cref="GitInvocation.CloneEnvironmentAsync"/> attaches
    /// the account's token only when the URL is https on that account's host. Off the UI thread.</summary>
    private static async Task<CloneContext> ProfileContextAsync(
        Func<CancellationToken, Task<CloneContext>> request, ProfileLibrary library, Guid profileId, CancellationToken ct)
    {
        CloneContext context = await request(ct).ConfigureAwait(false);
        ProfileStore? store = await library.LoadedAsync().ConfigureAwait(false);
        Profile? profile = store?.ProfileById(profileId) ?? store?.DefaultProfile;
        ct.ThrowIfCancellationRequested();
        IReadOnlyList<GitCredential> credentials =
            await HostingTokens.CredentialsAsync(profile, library.Credentials).ConfigureAwait(false);
        return context with { Profile = profile, Credentials = credentials };
    }

    /// <summary>A progress line from git (raw, any thread): kept as the newest, and one post at a time shows it, so
    /// git's many <c>\r</c> lines never flood the UI thread.</summary>
    private void Report(string raw, int turn)
    {
        if (raw.Trim().Length == 0)
            return;
        lock (_lineGate)
        {
            _pendingLine = raw;
            if (_linePosted)
                return;
            _linePosted = true;
        }

        if (!_dispatcher.TryEnqueue(() => ShowPending(turn)))
        {
            lock (_lineGate)
                _linePosted = false;
        }
    }

    private void ShowPending(int turn)
    {
        string? raw;
        lock (_lineGate)
        {
            raw = _pendingLine;
            _pendingLine = null;
            _linePosted = false;
        }

        if (raw is null || turn != _runTurn || _closing || _stopping)
            return;
        ShowLine(raw);
        if (CloneFlow.Fraction(raw) is { } fraction)
        {
            _bar.IsIndeterminate = false;
            _bar.Value = fraction;
        }
    }

    /// <summary>The only writer of the progress text: <paramref name="raw"/> redacted and sanitized
    /// (<see cref="CloneFlow.ShownProgress"/>).</summary>
    private void ShowLine(string raw)
    {
        string shown = CloneFlow.ShownProgress(raw);
        _line.Text = shown;
        QaShownLine(raw, shown);
    }

    /// <summary>QA builds: each line shown, with the raw line it came from (QaFlags).</summary>
    partial void QaShownLine(string raw, string shown);

    // The GitHub source.

    /// <summary>Segoe Fluent Icons: Refresh, Lock (a private repository), Library (a public one).</summary>
    private const string ReloadGlyph = "";
    private const string PrivateGlyph = "";
    private const string PublicGlyph = "";

    /// <summary>The account the GitHub source lists (the Mac's cloneAccount); null for the URL source, with no
    /// account, or before the profiles are read.</summary>
    private CloneAccount? ChosenAccount() =>
        _cloneSource is { } source && _library?.Store is { } store
            ? CloneRepos.Resolve(source.ProfileId, source.Host, store)
            : null;

    /// <summary>The source as the Source picker shows it: a GitHub source as the entry it resolves to.</summary>
    private GitHubSource? ShownSource()
    {
        if (_cloneSource is null)
            return null;
        CloneAccount? chosen = ChosenAccount();
        return new GitHubSource(chosen?.Profile.Id, chosen?.Account.Host);
    }

    /// <summary>The picked repository while it is still listed, can be cloned (<see cref="ListedRefusal"/>) and the URL
    /// box still holds its URL.</summary>
    private HostedCloneRepository? SelectedRepository() =>
        _repoList is RepoList.Loaded loaded && _selectedRepoId is { } id
            ? loaded.Repos.FirstOrDefault(repo =>
                repo.Id == id && string.Equals(repo.CloneURL, _url.Text, StringComparison.Ordinal)
                && CloneRepos.CloneRefusal(repo.CloneURL, loaded.Account) is null)
            : null;

    /// <summary>Why the listed <paramref name="repo"/> cannot be cloned (raw), null when it can: its clone URL must be
    /// https on the loaded list's account host (<see cref="CloneRepos.CloneRefusal"/>); refused without a loaded
    /// list.</summary>
    private string? ListedRefusal(HostedCloneRepository repo) =>
        _repoList is RepoList.Loaded loaded
            ? CloneRepos.CloneRefusal(repo.CloneURL, loaded.Account)
            : "The repository list is not loaded.";

    /// <summary>Fills the Source picker: "URL", then one entry per listed account of every profile (the default
    /// profile's first), or a lone "GitHub" (which says to connect an account) with none; the entry the source
    /// resolves to is selected. Items are only replaced when they changed (an open drop-down stays open); never a
    /// pick.</summary>
    private void UpdateSources()
    {
        if (_library is null)
            return;
        ProfileStore? store = _library.Store;
        IReadOnlyList<CloneAccount> accounts = store is null ? [] : CloneRepos.Accounts(store);
        var entries = new List<GitHubSource?> { null };
        if (accounts.Count == 0)
            entries.Add(new GitHubSource(null, null));
        else
            entries.AddRange(accounts.Select(each => new GitHubSource(each.Profile.Id, each.Account.Host)));
        List<string> titles = [.. entries.Select(entry => CloneRepos.SourceTitle(entry, store))];
        int selected = Math.Max(0, entries.IndexOf(ShownSource()));
        _updatingSources = true;
        try
        {
            if (!entries.SequenceEqual(_sourceEntries) || !titles.SequenceEqual(_source.Items.OfType<string>()))
            {
                _sourceEntries.Clear();
                _sourceEntries.AddRange(entries);
                _source.Items.Clear();
                foreach (string title in titles)
                    _source.Items.Add(title);
            }

            if (_source.SelectedIndex != selected)
                _source.SelectedIndex = selected;
        }
        finally
        {
            _updatingSources = false;
        }
    }

    /// <summary>The Source picker picked an entry (the user): the source switches unless it is the entry the source
    /// resolves to already.</summary>
    private void OnSourcePicked()
    {
        int index = _source.SelectedIndex;
        if (_updatingSources || index < 0 || index >= _sourceEntries.Count)
            return;
        GitHubSource? picked = _sourceEntries[index];
        if (!Equals(picked, ShownSource()))
            SetSource(picked);
    }

    /// <summary>The source switches in this turn: the URL box or the repository row shows, and a GitHub source loads
    /// its list in the background (its placeholder in the same frame).</summary>
    private void SetSource(GitHubSource? source)
    {
        _cloneSource = source;
        _sourceChosen = true;
        ShowSource();
        if (source is not null)
            LoadRepositoriesIfNeeded();
        ShowProblem();
    }

    private void ShowSource()
    {
        bool github = _cloneSource is not null;
        _url.Visibility = github ? Visibility.Collapsed : Visibility.Visible;
        _repoRow.Visibility = github ? Visibility.Visible : Visibility.Collapsed;
        ShowRepoList();
    }

    /// <summary>A connected GitHub account makes GitHub the source (the token read off the UI thread); not when the
    /// user picked a source or typed a URL meanwhile.</summary>
    private async Task DefaultToGitHubAsync()
    {
        if (_library is null)
            return;
        ProfileLibrary library = _library;
        bool connected = await Task.Run(() => CloneRepos.IsConnectedAsync(library));
        if (!connected || _closing || _sourceChosen || _url.Text.Length > 0 || IsRunning || _starting)
            return;
        SetSource(new GitHubSource(null, null));
        UpdateSources();
    }

    /// <summary>The profiles changed (read, a Settings edit, a sign-in): the picker follows them, and a GitHub source
    /// whose account changed or went loads its list again, as a missing or refused one does (the Mac's reload when
    /// Settings closes). UI thread.</summary>
    private void OnProfilesChanged(object? sender, EventArgs e)
    {
        if (_closing)
            return;
        UpdateSources();
        if (_cloneSource is not null && !IsRunning && !_starting)
            LoadRepositoriesIfNeeded();
    }

    /// <summary>Loads the repositories unless they are loading or loaded already. Another profile picked, or the
    /// profile's account changed or went (once the profiles are read): its list replaces the shown one (the
    /// placeholder in the same turn), and the pick from the shown one goes.</summary>
    private void LoadRepositoriesIfNeeded()
    {
        CloneAccount? chosen = ChosenAccount();
        if (_library?.Store is not null && (chosen?.Profile.Id != _repoProfileId || chosen?.Account != _repoAccount))
        {
            if (SelectedRepository() is not null)
            {
                _url.Text = string.Empty;
                OnUrlChanged();
            }

            _selectedRepoId = null;
            _isRefreshing = false;
            _repoList = new RepoList.Idle();
            LoadRepositories();
            return;
        }

        if (_repoList is RepoList.Idle or RepoList.NotConnected or RepoList.Failed { Reconnect: true })
            LoadRepositories();
    }

    /// <summary>Loads the list (again: the reload and Try Again buttons) off the UI thread; a newer load or the
    /// dialog's close drops this one's answer. Loaded repositories stay listed while a reload runs.</summary>
    private void LoadRepositories()
    {
        if (_cloneSource is not { } source)
            return;
        _reposCancel?.Cancel();
        _reposCancel = new CancellationTokenSource();
        int turn = ++_reposTurn;
        // Before the profiles are read: the answer says which profile and account it listed.
        CloneAccount? chosen = ChosenAccount();
        _repoProfileId = chosen?.Profile.Id;
        _repoAccount = chosen?.Account;
        if (_repoList is RepoList.Loaded)
            _isRefreshing = true;
        else
            _repoList = new RepoList.Loading();
        ShowRepoList();
        Refresh();
        _ = FinishLoadAsync(source, turn, _reposCancel.Token);
    }

    private async Task FinishLoadAsync(GitHubSource source, int turn, CancellationToken ct)
    {
        (CloneAccount? Chosen, RepoList List) result;
        ProfileLibrary? library = _library;
        try
        {
            result = await Task.Run(() => CloneRepos.FetchAsync(library, source, ct), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (turn != _reposTurn || _closing)
            return;
        _isRefreshing = false;
        _repoProfileId = result.Chosen?.Profile.Id;
        _repoAccount = result.Chosen?.Account;
        _repoList = result.List;
        UpdateSources();
        ShowRepoList();
        ShowProblem();
    }

    /// <summary>The repository row as the list stands: a skeleton (and the spinner after SpinnerDelay) while it loads;
    /// the count, the host's hint, the search box and the list once loaded (with the reload button, or the spinner
    /// while a reload runs); why it cannot be listed with Try Again and Open Settings otherwise. Every host text is
    /// sanitized.</summary>
    private void ShowRepoList()
    {
        RepoList list = _repoList;
        bool loading = list is RepoList.Idle or RepoList.Loading;
        bool loaded = list is RepoList.Loaded;
        _repoSkeleton.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        _search.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
        _reload.Visibility = loaded && !_isRefreshing ? Visibility.Visible : Visibility.Collapsed;
        SetSpinner(_cloneSource is not null && (loading || _isRefreshing));
        // Also on a missing token (a Windows addition): a reconnect of the same account leaves the profiles as they
        // were, so no change reloads the list.
        _tryAgain.Visibility = list is RepoList.Failed or RepoList.NotConnected { Account: not null }
            ? Visibility.Visible
            : Visibility.Collapsed;
        _openSettings.Visibility = _request.OpenIntegrations is not null
            && list is RepoList.NotConnected or RepoList.Failed { Reconnect: true }
                ? Visibility.Visible
                : Visibility.Collapsed;
        _repoActions.Visibility = _tryAgain.Visibility == Visibility.Visible || _openSettings.Visibility == Visibility.Visible
            ? Visibility.Visible
            : Visibility.Collapsed;
        switch (list)
        {
            case RepoList.Loaded shown:
                string count = shown.Repos.Count == 1 ? "1 repository" : $"{shown.Repos.Count} repositories";
                SettingsRows.SetCaption(_repoCaption, count + "\n" + CloneRepos.AccessHint(shown.Account.Kind), null);
                break;
            case RepoList.NotConnected { Account: { } account }:
                SettingsRows.SetCaption(_repoCaption, DisplayText.Sanitize(
                    $"The token for {account.Login} is missing. Reconnect in Settings › Integrations.", 400), null);
                break;
            case RepoList.NotConnected:
                SettingsRows.SetCaption(_repoCaption, "Connect a GitHub account in Settings › Integrations.", null);
                break;
            case RepoList.Failed failed:
                SettingsRows.SetCaption(_repoCaption, null, DisplayText.Sanitize(DisplayText.RedactSecrets(failed.Message), 400));
                break;
            default:
                SettingsRows.SetCaption(_repoCaption, null, null);
                break;
        }

        if (!loaded)
        {
            _repos.Visibility = Visibility.Collapsed;
            _reposEmpty.Visibility = Visibility.Collapsed;
            _showingRepos = true;
            try
            {
                _repos.ItemsSource = null;
            }
            finally
            {
                _showingRepos = false;
            }
        }
        else if (!ReferenceEquals(_repos.Tag, list))
        {
            // A new list: shown through the search's filter.
            _repos.Tag = list;
            _ = FilterAsync();
        }
    }

    private void SetSpinner(bool on)
    {
        _spinner.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (_spinner.IsActive == on)
            return;
        _spinner.IsActive = on;
        _spinner.Opacity = 0;
        _spinnerTimer.Stop();
        if (on)
            _spinnerTimer.Start();
    }

    /// <summary>Shows the loaded repositories the search hits, grouped by owner (an empty search at once, a query
    /// filtered off the UI thread; a newer query or list drops an older answer), the picked one selected.</summary>
    private async Task FilterAsync()
    {
        int turn = ++_filterTurn;
        if (_repoList is not RepoList.Loaded loaded)
            return;
        string query = _search.Text;
        IReadOnlyList<RepoGroup> shown = query.Trim().Length == 0
            ? CloneRepos.Groups(loaded.Account, loaded.Repos)
            : await Task.Run(() => CloneRepos.Filter(CloneRepos.Groups(loaded.Account, loaded.Repos), query));
        if (turn != _filterTurn || _closing || !ReferenceEquals(_repoList, loaded))
            return;
        var items = new List<object>();
        foreach (RepoGroup group in shown)
        {
            items.Add(new OwnerHeader(group.Owner));
            items.AddRange(group.Repos);
        }

        HostedCloneRepository? selected = SelectedRepository();
        _showingRepos = true;
        try
        {
            _repos.ItemsSource = items;
            _repos.SelectedItem = selected is not null && items.Contains(selected) ? selected : null;
        }
        finally
        {
            _showingRepos = false;
        }

        if (_repos.SelectedItem is { } item)
            _repos.ScrollIntoView(item);
        bool none = items.Count == 0;
        _repos.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
        _reposEmpty.Text = loaded.Repos.Count == 0
            ? "No repository."
            : DisplayText.Sanitize($"No repository matches \"{query.Trim()}\".", 300);
        _reposEmpty.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A repository picked in the list (a click, or Up/Down in the search box): its URL goes into the URL box,
    /// so the folder name and the clone work as for a typed URL (the Mac's selectRepository).</summary>
    private void OnRepoPicked()
    {
        if (_showingRepos)
            return;
        if (_repos.SelectedItem is not HostedCloneRepository repo || ListedRefusal(repo) is not null)
        {
            // An owner's header, or a repository whose clone URL is not https on the account's host, is never a pick:
            // the pick stays.
            if (_repos.SelectedItem is OwnerHeader or HostedCloneRepository)
            {
                _showingRepos = true;
                try
                {
                    _repos.SelectedItem = SelectedRepository();
                }
                finally
                {
                    _showingRepos = false;
                }
            }

            return;
        }

        if (repo.Id == _selectedRepoId && SelectedRepository() is not null)
            return;
        _selectedRepoId = repo.Id;
        _url.Text = repo.CloneURL;
        OnUrlChanged();
    }

    /// <summary>The search box: Up/Down move the pick through the shown repositories, stopping at the ends; Enter
    /// picks the first one when none is picked, and never starts the clone.</summary>
    private void OnSearchKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Down:
                e.Handled = true;
                Move(1);
                break;
            case VirtualKey.Up:
                e.Handled = true;
                Move(-1);
                break;
            case VirtualKey.Enter:
                e.Handled = true;
                if (_repos.SelectedItem is not HostedCloneRepository)
                    Move(1);
                break;
        }
    }

    private void Move(int step)
    {
        if (_repos.ItemsSource is not List<object> items)
            return;
        List<int> rows =
        [
            .. Enumerable.Range(0, items.Count)
                .Where(index => items[index] is HostedCloneRepository repo && ListedRefusal(repo) is null),
        ];
        if (rows.Count == 0)
            return;
        int current = rows.IndexOf(_repos.SelectedIndex);
        int next = current < 0 ? (step > 0 ? 0 : rows.Count - 1) : Math.Clamp(current + step, 0, rows.Count - 1);
        _repos.SelectedIndex = rows[next];
        _repos.ScrollIntoView(items[rows[next]]);
    }

    /// <summary>Each container is made here with its own row element (kept in its Tag; no XAML template).</summary>
    private static void OnChoosingRepoContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: RepoRow })
        {
            var row = new RepoRow();
            args.ItemContainer = new ListViewItem
            {
                Content = row,
                Tag = row,
                MinHeight = 28,
                Padding = new Thickness(8, 0, 8, 0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
        }

        args.IsContainerPrepared = true;
    }

    private void OnRepoContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is not ListViewItem { Tag: RepoRow row } container)
            return;
        if (!ReferenceEquals(container.Content, row))
            container.Content = row;
        switch (args.Item)
        {
            case OwnerHeader header:
                row.ShowOwner(header.Owner);
                container.IsEnabled = false;
                AutomationProperties.SetName(container, DisplayText.ForAutomation(header.Owner));
                ToolTipService.SetToolTip(container, null);
                break;
            case HostedCloneRepository repo:
                row.ShowRepo(repo);
                // A clone URL that is not https on the account's host: shown, never picked, with the reason.
                string? refusal = ListedRefusal(repo);
                container.IsEnabled = refusal is null;
                string named = repo.IsPrivate ? repo.FullName + ", private" : repo.FullName;
                AutomationProperties.SetName(
                    container, DisplayText.ForAutomation(refusal is null ? named : $"{named}, {refusal}"));
                ToolTipService.SetToolTip(container, DisplayText.Sanitize(refusal ?? repo.FullName));
                break;
        }

        args.Handled = true;
    }

    /// <summary>An owner's header in the list (not a pick).</summary>
    private sealed record OwnerHeader(string Owner);

    /// <summary>One row of the list: an owner's name in capitals, or a repository's name with its lock or book
    /// icon.</summary>
    private sealed partial class RepoRow : StackPanel
    {
        private readonly FontIcon _icon = new() { FontSize = 11, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _text = new()
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };

        public RepoRow()
        {
            Orientation = Orientation.Horizontal;
            Spacing = 6;
            Children.Add(_icon);
            Children.Add(_text);
        }

        public void ShowOwner(string owner)
        {
            _icon.Visibility = Visibility.Collapsed;
            _text.Text = DisplayText.Sanitize(owner).ToUpperInvariant();
            _text.FontSize = SettingsRows.CaptionSize;
            _text.Opacity = 0.7;
        }

        public void ShowRepo(HostedCloneRepository repo)
        {
            _icon.Visibility = Visibility.Visible;
            _icon.Glyph = repo.IsPrivate ? PrivateGlyph : PublicGlyph;
            _text.Text = DisplayText.Sanitize(repo.Name);
            _text.FontSize = 13;
            _text.Opacity = 1;
        }
    }

    private static TextBox Box(string header, string placeholder)
    {
        var box = new TextBox
        {
            Header = header,
            PlaceholderText = placeholder,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
        };
        AutomationProperties.SetName(box, header == "URL" ? "Repository URL" : header);
        return box;
    }
}
