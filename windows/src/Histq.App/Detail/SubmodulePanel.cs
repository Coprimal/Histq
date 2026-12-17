// Ported from App/Detail/SubmodulePanel.swift at 888c259 (SubmoduleStatusPanel, its state, actions, commitLine and
// commits; SubmoduleCommitRow); its texts and rows follow the text size as at d4ecc67 (TextScale).
using System.Globalization;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Detail;

/// <summary>
/// A submodule in the detail column (a click on its sidebar row): its path, where its checkout is against the commit
/// this repo records ("1 commit ahead of the recorded commit", "Not initialized"), its checkout ("On branch main ·
/// 2 uncommitted changes"), its URL (userinfo removed), and its buttons: Update or Initialize (prominent) and Stage New
/// Pointer (once its checkout moved), which act on this repo's index and so are left out for a nested one, then Open in
/// New Tab (once checked out) and Remove (confirmed, not for a nested one). Then the recorded commit, the checked-out
/// commit, and the commits between them (a plus for one in the checkout only, a minus for one in the recorded commit
/// only), each in its card.
/// <para>
/// <see cref="Show"/> puts the cards' skeletons in place in the call's frame (the buttons from the listed submodule,
/// disabled); the detail is read off the UI thread (<see cref="RepoTabSession.ReadSubmoduleDetailAsync"/>), the next
/// selection cancels the read, and the spinner fades in only after SpinnerDelay. <see cref="Refresh"/> (the list read
/// again) reads it again in place, with no skeleton; a failed refresh keeps what is shown. Every text is sanitized, the
/// URL and git's messages have their userinfo removed first. Code only, no XAML.
/// </para>
/// </summary>
internal sealed partial class SubmodulePanel : Grid
{
    private const string SubmoduleGlyph = "";
    private const string RecordedGlyph = "";
    private const string BranchGlyph = "";
    private const string CommitsGlyph = "";
    private const string NewGlyph = "";
    private const string OldGlyph = "";
    private const int TextMaxLength = 200;

    private readonly IRepoMenuHost _host;
    private readonly TextBlock _title;
    private readonly ProgressRing _spinner;
    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly TextBlock _position;
    private readonly TextBlock _checkout;
    private readonly TextBlock _url;
    private readonly StackPanel _headerSkeleton;
    private readonly StackPanel _pointerButtons;
    private readonly StackPanel _folderButtons;
    private readonly CommitCard _recorded;
    private readonly CommitCard _checkedOut;
    private readonly TextBlock _count;
    private readonly StackPanel _commitRows;
    private readonly ScrollViewer _commitScroll;
    private readonly TextBlock _note;
    private readonly StackPanel _commitSkeleton;

    private GraphDateFormatter? _dates;

    /// <summary>The shown submodule's path; null before the first and once cancelled.</summary>
    private string? _shownPath;

    /// <summary>A detail is filled since <see cref="Show"/>.</summary>
    private bool _filled;

    /// <summary>The detail shown; a refresh that reads the same one leaves the cards as they are.</summary>
    private SubmoduleDetail? _shown;

    private CancellationTokenSource? _read;
    private int _token;
    private bool _released;

    /// <param name="host">The tab's layout: its session reads the detail and runs the writes, its manager opens the
    /// submodule's tab.</param>
    public SubmodulePanel(IRepoMenuHost host)
    {
        _host = host;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(RepoLayoutMetrics.Gap) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(RepoLayoutMetrics.Gap) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(RepoLayoutMetrics.Gap) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // The submodule's card: its path, state, URL and buttons.
        var top = new Grid();
        top.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        top.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid header = FilesCard.Header(SubmoduleGlyph, "", 4);
        _title = (TextBlock)header.Children[1];
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _spinner = new ProgressRing
        {
            Width = 14,
            Height = 14,
            IsActive = false,
            Opacity = 0,
            VerticalAlignment = VerticalAlignment.Center,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        AutomationProperties.SetName(_spinner, "Loading");
        Grid.SetColumn(_spinner, 3);
        header.Children.Add(_spinner);
        top.Children.Add(header);
        var body = new StackPanel { Spacing = 4, Padding = new Thickness(12, 0, 12, 10) };
        _position = Line(13, FontWeights.Medium, secondary: false);
        _checkout = Line(12, FontWeights.Normal, secondary: false);
        _url = Line(12, FontWeights.Normal, secondary: true);
        _url.IsTextSelectionEnabled = true;
        _headerSkeleton = new StackPanel { Spacing = 8, Padding = new Thickness(0, 4, 0, 4), IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(_headerSkeleton, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        foreach (double fraction in new[] { 0.55, 0.4, 0.7 })
            _headerSkeleton.Children.Add(Bar(fraction));
        _pointerButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        _folderButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        body.Children.Add(_position);
        body.Children.Add(_checkout);
        body.Children.Add(_url);
        body.Children.Add(_headerSkeleton);
        body.Children.Add(_pointerButtons);
        body.Children.Add(_folderButtons);
        Grid.SetRow(body, 1);
        top.Children.Add(body);
        Border topCard = FilesCard.Card(top);
        AutomationProperties.SetName(topCard, "Submodule");
        Children.Add(topCard);

        _recorded = new CommitCard("Recorded commit", RecordedGlyph, 2);
        _checkedOut = new CommitCard("Checked out commit", BranchGlyph, 4);
        Children.Add(_recorded.Root);
        Children.Add(_checkedOut.Root);

        // The commits between the recorded and the checked-out commit.
        var commits = new Grid();
        commits.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        commits.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid commitsHeader = FilesCard.Header(CommitsGlyph, "Commits between", 4);
        _count = new TextBlock
        {
            FontSize = 12,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_count, 3);
        commitsHeader.Children.Add(_count);
        commits.Children.Add(commitsHeader);
        var commitsBody = new Grid { Padding = new Thickness(6, 0, 6, 6) };
        Grid.SetRow(commitsBody, 1);
        _commitRows = new StackPanel();
        _commitScroll = new ScrollViewer { Content = _commitRows, Visibility = Visibility.Collapsed };
        _note = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.6,
            Margin = new Thickness(6, 4, 6, 4),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Visibility = Visibility.Collapsed,
        };
        _commitSkeleton = FilesCard.SkeletonRows([0.6, 0.45, 0.7]);
        commitsBody.Children.Add(_commitScroll);
        commitsBody.Children.Add(_note);
        commitsBody.Children.Add(_commitSkeleton);
        commits.Children.Add(commitsBody);
        Border commitsCard = FilesCard.Card(commits);
        AutomationProperties.SetName(commitsCard, "Commits between");
        Grid.SetRow(commitsCard, 6);
        Children.Add(commitsCard);

        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) => ShowSpinner();
        TextScale.Changed += OnTextScaleChanged;
        OnTextScaleChanged();
    }

    /// <summary>The panel's texts and rows at the text size now (a row made later scales as it is made). UI
    /// thread.</summary>
    private void OnTextScaleChanged()
    {
        TextScale.Apply(this);
        FilesCard.SizeSkeleton(_commitSkeleton);
        foreach (UIElement row in _commitRows.Children)
        {
            if (row is FrameworkElement element)
                element.Height = FileListView.ScaledRowHeight;
        }
    }

    /// <summary>The shown submodule's path; null for none.</summary>
    internal string? ShownPath => _shownPath;

    /// <summary>
    /// Shows the submodule at <paramref name="path"/> (its sidebar row's key): its path and the cards' skeletons now
    /// (the buttons from the listed submodule, disabled), the detail once read. UI thread.
    /// </summary>
    internal void Show(string path, GraphDateFormatter dates)
    {
        _shownPath = path;
        _dates = dates;
        _filled = false;
        _shown = null;
        _title.Text = DisplayText.Sanitize(path);
        ToolTipService.SetToolTip(_title, _title.Text);
        ShowPlaceholder(path);
        Read(path, placeholder: true);
    }

    /// <summary>The submodules were read again: the shown one's detail is read again in place (its skeleton only when
    /// nothing is filled yet). UI thread.</summary>
    internal void Refresh()
    {
        if (_shownPath is { } path && !_released)
            Read(path, placeholder: !_filled);
    }

    /// <summary>Nothing is shown any more: the read in flight is cancelled and the spinner stops. UI thread.</summary>
    internal void Cancel()
    {
        _token++;
        _shownPath = null;
        CancelRead();
        StopSpinner();
    }

    /// <summary>The view is gone: no read is shown any more and the timer stops.</summary>
    internal void Release()
    {
        _released = true;
        TextScale.Changed -= OnTextScaleChanged;
        Cancel();
    }

    // Reading

    private void Read(string path, bool placeholder)
    {
        int token = ++_token;
        CancelRead();
        var cancel = new CancellationTokenSource();
        _read = cancel;
        if (placeholder)
        {
            _spinnerTimer.Stop();
            _spinnerTimer.Start();
        }

        _ = ReadAsync(path, token, cancel, placeholder);
    }

    /// <summary>The read (the session runs it off the UI thread), then the cards, back on the UI thread. Never
    /// throws.</summary>
    private async Task ReadAsync(string path, int token, CancellationTokenSource cancel, bool placeholder)
    {
        SubmoduleDetail? detail = null;
        string? failure = null;
        try
        {
            detail = await _host.Session.ReadSubmoduleDetailAsync(path, cancel.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception error)
        {
            if (error is not (GitError or SubmoduleOperationError or InvalidOperationException or ObjectDisposedException))
                CrashLog.Recovered("SubmodulePanel (detail not read)", error);
            failure = RepoTabSession.SubmoduleText(error);
        }

        if (token != _token || _released)
            return;
        _read = null;
        cancel.Dispose();
        if (detail is not null)
        {
            // A refresh (each status or refs change reads the list again) of the same detail rebuilds nothing.
            if (_filled && detail.Equals(_shown))
                return;
            Fill(detail);
        }
        else if (placeholder || !_filled)
        {
            // Nothing filled since Show: the failure shows, never skeletons left for good. A failed refresh of a filled
            // panel keeps it.
            Fail(failure ?? "");
        }
    }

    private void CancelRead()
    {
        if (_read is not { } read)
            return;
        _read = null;
        read.Cancel();
        read.Dispose();
    }

    // Placeholder and filling

    /// <summary>The skeletons, now: the header's lines, the commit cards' and the commits' rows; the buttons from the
    /// listed submodule (a clean checkout's when the list is not in), disabled.</summary>
    private void ShowPlaceholder(string path)
    {
        _position.Visibility = Visibility.Collapsed;
        _checkout.Visibility = Visibility.Collapsed;
        _url.Visibility = Visibility.Collapsed;
        _headerSkeleton.Visibility = Visibility.Visible;
        IReadOnlyList<Submodule>? list = _host.Session.Submodules;
        Submodule? listed = list?.FirstOrDefault(each => string.Equals(each.Path, path, StringComparison.Ordinal));
        if (listed is not null)
            SetButtons(listed, SubmoduleDetail.IsNestedIn(path, list!), enabled: false);
        else
            SetButtons(null, isNested: false, enabled: false);
        _recorded.ShowPlaceholder();
        _checkedOut.ShowPlaceholder();
        _count.Text = "";
        _commitRows.Children.Clear();
        _commitScroll.Visibility = Visibility.Collapsed;
        _note.Visibility = Visibility.Collapsed;
        _commitSkeleton.Visibility = Visibility.Visible;
    }

    private void Fill(SubmoduleDetail detail)
    {
        _filled = true;
        _shown = detail;
        StopSpinner();
        Submodule submodule = detail.Submodule;
        (string position, string checkout) = State(detail);
        _position.Text = position;
        ToolTipService.SetToolTip(_position, position);
        _checkout.Text = checkout;
        _url.Text = submodule.Url is { } url
            ? DisplayText.Sanitize(DisplayText.RedactUrlCredentials(url), TextMaxLength)
            : "No URL in .gitmodules";
        ToolTipService.SetToolTip(_url, _url.Text);
        _position.Visibility = Visibility.Visible;
        _checkout.Visibility = Visibility.Visible;
        _url.Visibility = Visibility.Visible;
        _headerSkeleton.Visibility = Visibility.Collapsed;
        SetButtons(submodule, detail.IsNested, enabled: true);

        string? head = submodule.State is SubmoduleState.CheckedOut checkedOut ? checkedOut.Head : null;
        _recorded.Fill(detail.Recorded, submodule.RecordedCommit, "Not in a local clone of the submodule", _dates);
        _checkedOut.Fill(detail.CheckedOut, head, "No checkout", _dates);

        _commitSkeleton.Visibility = Visibility.Collapsed;
        _commitRows.Children.Clear();
        _count.Text = detail.Change is { } counted
            ? counted.Commits.Count.ToString(CultureInfo.CurrentCulture)
            : "";
        if (head is null)
        {
            ShowNote("No checkout");
        }
        else if (detail.Change is { } change)
        {
            if (!change.Available)
            {
                ShowNote("These commits are not in the submodule's clone: fetch it to see them.");
            }
            else
            {
                foreach (SubmoduleChange.Commit commit in change.Commits)
                    _commitRows.Children.Add(CommitRow(commit, _dates));
                _note.Visibility = Visibility.Collapsed;
                _commitScroll.Visibility = Visibility.Visible;
            }
        }
        else
        {
            ShowNote("None: the checkout is on the recorded commit");
        }
    }

    /// <summary>A read that failed: its message (redacted already) in the header, the cards emptied.</summary>
    private void Fail(string message)
    {
        StopSpinner();
        _shown = null;
        string shown = DisplayText.Sanitize(message.Split('\n')[0], TextMaxLength);
        _position.Text = shown.Length > 0 ? shown : "This submodule could not be read.";
        ToolTipService.SetToolTip(_position, _position.Text);
        _position.Visibility = Visibility.Visible;
        _checkout.Visibility = Visibility.Collapsed;
        _url.Visibility = Visibility.Collapsed;
        _headerSkeleton.Visibility = Visibility.Collapsed;
        SetButtons(null, isNested: false, enabled: false, none: true);
        _recorded.Fill(null, null, "", _dates);
        _checkedOut.Fill(null, null, "", _dates);
        _commitSkeleton.Visibility = Visibility.Collapsed;
        _commitRows.Children.Clear();
        _count.Text = "";
        ShowNote("");
    }

    private void ShowNote(string text)
    {
        _commitScroll.Visibility = Visibility.Collapsed;
        _note.Text = text;
        _note.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowSpinner()
    {
        if (_released || _filled || _shownPath is null)
            return;
        _spinner.IsActive = true;
        _spinner.Opacity = 1;
    }

    private void StopSpinner()
    {
        _spinnerTimer.Stop();
        _spinner.IsActive = false;
        _spinner.Opacity = 0;
    }

    // State

    /// <summary>Its place against the recorded commit, then its checkout (SubmoduleStatusPanel.state at 888c259); the
    /// branch sanitized.</summary>
    internal static (string Position, string Checkout) State(SubmoduleDetail detail)
    {
        Submodule submodule = detail.Submodule;
        string? branch;
        switch (submodule.State)
        {
            case SubmoduleState.NotInitialized:
                return ("Not initialized", "No checkout");
            case SubmoduleState.CheckedOut checkedOut:
                branch = checkedOut.Branch;
                break;
            default:
                return ("Not checked out", "No checkout");
        }

        string position;
        if (detail.Change is { } change)
        {
            if (!change.Available)
            {
                position = "On another commit than the recorded one";
            }
            else
            {
                string ahead = Count(change.Ahead, "commit") + " ahead";
                string behind = Count(change.Behind, "commit") + " behind";
                position = (change.Ahead > 0, change.Behind > 0) switch
                {
                    (true, true) => $"{ahead} of and {behind} the recorded commit",
                    (true, false) => $"{ahead} of the recorded commit",
                    (false, true) => $"{behind} the recorded commit",
                    _ => "On another commit than the recorded one",
                };
            }
        }
        else
        {
            position = "On the recorded commit";
        }

        var checkout = new List<string> { branch is null ? "Detached HEAD" : "On branch " + DisplayText.Sanitize(branch) };
        if (submodule.ChangeCount > 0)
            checkout.Add(Count(submodule.ChangeCount, "uncommitted change"));
        return (position, string.Join(" · ", checkout));
    }

    private static string Count(int value, string noun) =>
        value == 1 ? "1 " + noun : value.ToString(CultureInfo.CurrentCulture) + " " + noun + "s";

    // Buttons

    /// <summary>
    /// The buttons (SubmoduleStatusPanel.actions at 888c259): the pointer's row (Update or Initialize, prominent; Stage
    /// New Pointer once the checkout moved), left out for a nested one; the folder's row (Open in New Tab once checked
    /// out; Remove, not for a nested one). <paramref name="submodule"/> null: a clean checkout's (Update, Open in New
    /// Tab, Remove), or none with <paramref name="none"/>.
    /// </summary>
    private void SetButtons(Submodule? submodule, bool isNested, bool enabled, bool none = false)
    {
        _pointerButtons.Children.Clear();
        _folderButtons.Children.Clear();
        if (none)
        {
            _pointerButtons.Visibility = Visibility.Collapsed;
            _folderButtons.Visibility = Visibility.Collapsed;
            return;
        }

        string? path = submodule?.Path;
        bool isCheckedOut = submodule is null || submodule.State is SubmoduleState.CheckedOut;
        if (!isNested)
        {
            string verb = isCheckedOut ? "Update" : "Initialize";
            _pointerButtons.Children.Add(Action(verb,
                isCheckedOut ? "Check out the recorded commit" : "Clone it and check out the recorded commit",
                prominent: true, enabled,
                () => _ = _host.Session.UpdateSubmodulesAsync([path!], initialize: !isCheckedOut)));
            if (submodule?.IsMoved == true)
            {
                _pointerButtons.Children.Add(Action("Stage New Pointer",
                    "Record the checked-out commit in this repository's index", prominent: false, enabled,
                    () => _ = _host.Session.StageSubmodulePointerAsync(path!)));
            }
        }

        if (isCheckedOut)
        {
            _folderButtons.Children.Add(Action("Open in New Tab", "Open the submodule's folder in a new tab",
                prominent: false, enabled, () => SidebarView.OpenSubmodule(_host, path!)));
        }

        if (!isNested)
        {
            _folderButtons.Children.Add(Action("Remove", "Remove the submodule from this repository", prominent: false,
                enabled, () => _ = SidebarView.RemoveSubmoduleAsync(_host, path!)));
        }

        _pointerButtons.Visibility = _pointerButtons.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _folderButtons.Visibility = _folderButtons.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A button of the header card (enabled only with a listed submodule's path).</summary>
    private static Button Action(string title, string help, bool prominent, bool enabled, System.Action perform)
    {
        var button = new Button
        {
            Content = title,
            FontSize = 12,
            Padding = new Thickness(10, 2, 10, 2),
            CornerRadius = new CornerRadius(11),
            IsEnabled = enabled,
        };
        if (prominent && Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? accent)
            && accent is Style style)
        {
            button.Style = style;
        }

        ToolTipService.SetToolTip(button, help);
        button.Click += (_, _) => perform();
        return button;
    }

    // Parts

    private static TextBlock Line(double size, Windows.UI.Text.FontWeight weight, bool secondary)
    {
        var line = new TextBlock
        {
            FontSize = size,
            FontWeight = weight,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            Visibility = Visibility.Collapsed,
        };
        if (secondary)
            line.Foreground = PaletteResources.Brush("GraphSecondaryTextBrush");
        return line;
    }

    /// <summary>A skeleton bar of a text line.</summary>
    private static Border Bar(double fraction) => new()
    {
        Width = 260 * fraction,
        Height = 11,
        CornerRadius = new CornerRadius(5.5),
        Background = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor")),
        HorizontalAlignment = HorizontalAlignment.Left,
    };

    /// <summary>A commit between the two pointers (SubmoduleCommitRow at 888c259): a plus when the checkout has it, a
    /// minus when only the recorded commit has it, its short sha, subject, refs and date; every text sanitized. The
    /// mark's help is <paramref name="newHelp"/> or <paramref name="oldHelp"/> (the diff's change card names the new and
    /// old pointers instead).</summary>
    internal static Grid CommitRow(
        SubmoduleChange.Commit commit, GraphDateFormatter? dates,
        string newHelp = "In the checkout, not in the recorded commit",
        string oldHelp = "In the recorded commit, not in the checkout")
    {
        var row = new Grid { Height = FileListView.ScaledRowHeight, Padding = new Thickness(6, 0, 6, 0), ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mark = new FontIcon
        {
            Glyph = commit.IsNew ? NewGlyph : OldGlyph,
            FontSize = 11,
            Opacity = commit.IsNew ? 1 : 0.6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (commit.IsNew)
            mark.Foreground = PaletteResources.Brush("BrandAccentBrush");
        string side = commit.IsNew ? newHelp : oldHelp;
        ToolTipService.SetToolTip(mark, side);
        row.Children.Add(mark);
        var sha = new TextBlock
        {
            Text = DisplayText.Sanitize(commit.Sha[..Math.Min(7, commit.Sha.Length)]),
            FontSize = 12,
            FontFamily = new FontFamily("Consolas"),
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(sha, 1);
        row.Children.Add(sha);
        var middle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        string subject = DisplayText.Sanitize(commit.Subject);
        middle.Children.Add(new TextBlock
        {
            Text = subject,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        foreach (string reference in commit.Refs)
        {
            middle.Children.Add(new Border
            {
                Padding = new Thickness(6, 0, 6, 1),
                CornerRadius = new CornerRadius(8),
                Background = PaletteResources.Brush("HoverFillBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = DisplayText.Sanitize(reference), FontSize = 11 },
            });
        }

        Grid.SetColumn(middle, 2);
        row.Children.Add(middle);
        string date = dates?.Format(commit.Date) ?? commit.Date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        var when = new TextBlock
        {
            Text = date,
            FontSize = 12,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(when, 3);
        row.Children.Add(when);
        ToolTipService.SetToolTip(row, subject);
        AutomationProperties.SetName(row, $"{(commit.IsNew ? "Added" : "Removed")} {sha.Text} {subject}, {date}");
        TextScale.Apply(row);
        return row;
    }

    /// <summary>The Recorded commit and Checked out commit cards (commitLine at 888c259): the short sha and subject, then
    /// the author and date; the sha alone with <c>missing</c> under it when the checkout lacks the commit, and
    /// <c>missing</c> alone with no sha.</summary>
    private sealed class CommitCard
    {
        private readonly TextBlock _sha;
        private readonly TextBlock _subject;
        private readonly TextBlock _caption;
        private readonly StackPanel _lines;
        private readonly StackPanel _skeleton;

        public CommitCard(string title, string glyph, int row)
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.Children.Add(FilesCard.Header(glyph, title, 3));
            var body = new Grid { Padding = new Thickness(12, 0, 12, 10) };
            Grid.SetRow(body, 1);
            _lines = new StackPanel { Spacing = 4, Visibility = Visibility.Collapsed };
            var first = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            _sha = new TextBlock { FontSize = 13, FontFamily = new FontFamily("Consolas"), IsTextSelectionEnabled = true };
            _subject = new TextBlock
            {
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            first.Children.Add(_sha);
            first.Children.Add(_subject);
            _caption = new TextBlock
            {
                FontSize = 12,
                Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };
            _lines.Children.Add(first);
            _lines.Children.Add(_caption);
            _skeleton = new StackPanel { Spacing = 8, Padding = new Thickness(0, 4, 0, 4), IsHitTestVisible = false };
            AutomationProperties.SetAccessibilityView(_skeleton, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            _skeleton.Children.Add(Bar(0.6));
            _skeleton.Children.Add(Bar(0.35));
            body.Children.Add(_lines);
            body.Children.Add(_skeleton);
            grid.Children.Add(body);
            Root = FilesCard.Card(grid);
            AutomationProperties.SetName(Root, title);
            Grid.SetRow(Root, row);
        }

        public Border Root { get; }

        public void ShowPlaceholder()
        {
            _lines.Visibility = Visibility.Collapsed;
            _skeleton.Visibility = Visibility.Visible;
        }

        public void Fill(SubmoduleChange.Commit? commit, string? sha, string missing, GraphDateFormatter? dates)
        {
            _skeleton.Visibility = Visibility.Collapsed;
            _lines.Visibility = Visibility.Visible;
            _sha.Text = sha is null ? "" : DisplayText.Sanitize(sha[..Math.Min(7, sha.Length)]);
            _sha.Visibility = sha is null ? Visibility.Collapsed : Visibility.Visible;
            _subject.Text = commit is not null ? DisplayText.Sanitize(commit.Subject) : sha is null ? missing : "";
            _subject.Opacity = commit is null ? 0.6 : 1;
            ToolTipService.SetToolTip(_subject, commit is not null ? _subject.Text : null);
            _caption.Text = commit is not null
                ? DisplayText.Sanitize(commit.Author) + " · "
                    + (dates?.Format(commit.Date) ?? commit.Date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
                : sha is null ? "" : missing;
            _caption.Visibility = _caption.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
