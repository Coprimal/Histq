using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Detail;

/// <summary>
/// A files card's content (CommitFilesCard in App/Detail/CommitDetailPanel.swift at fa39b0c), shared by the commit
/// detail, the compare, the multiple selection and another worktree's changes: its header (the glyph, the title, the
/// count, the search button when it has one, the paths / tree switch), the search field (every word of it in a path),
/// and the rows (<see cref="FileListView"/>) with their skeleton, the spinner that fades in after SpinnerDelay, the
/// failure text and the note of the files not shown.
/// <para>
/// <see cref="Load"/> shows the skeleton in the call's frame and reads the files off the UI thread (the rows are made
/// there too, with the filter and mode of the call's time); the next <see cref="Load"/>, <see cref="Fill"/>,
/// <see cref="ShowPlaceholder"/>, <see cref="Cancel"/> or <see cref="Release"/> cancels the read (its git is killed) and its files are never
/// shown. Rows the list still makes off the UI thread (a long list whose filter or mode changed meanwhile,
/// <see cref="FileListView.IsBuilding"/>) keep the skeleton up until they come. Code only, no XAML.
/// </para>
/// </summary>
internal sealed partial class FilesCard : Grid
{
    private const string SearchGlyph = "";
    private const string TreeGlyph = "";
    private const string PathsGlyph = "";

    private readonly TextBlock _title;
    private readonly TextBlock _count;
    private readonly Button? _searchButton;
    private readonly Button _modeButton;
    private readonly TextBox _searchBox;
    private readonly FileListView _list;
    private readonly StackPanel _skeleton;
    private readonly ProgressRing _spinner;
    private readonly TextBlock _failure;

    /// <summary>Under the rows: how many files are not listed (past a RawFileList limit, or a path too long).</summary>
    private readonly TextBlock _omitted;
    private readonly DispatcherQueueTimer _spinnerTimer;

    /// <summary>The read of the files being loaded; cancelled by the next call.</summary>
    private CancellationTokenSource? _read;

    /// <summary>New for each call: an older read's files are dropped.</summary>
    private int _token;

    private bool _released;

    /// <summary>Files put in the list while its rows are still made off the UI thread (a long list whose filter or mode
    /// changed during the read): their count and how many are not listed, shown with the rows once they come; the
    /// skeleton stays meanwhile. Null otherwise.</summary>
    private (int Count, int Omitted)? _awaitingRows;

    /// <param name="title">The header's title.</param>
    /// <param name="glyph">The header's icon.</param>
    /// <param name="tree">The rows show as a tree (fileListMode), else as paths.</param>
    /// <param name="root">The folder a row's Copy Full Path joins its path to (null: no Copy Full Path).</param>
    /// <param name="searchable">The header has the search button.</param>
    public FilesCard(string title, string glyph, bool tree, Func<string>? root, bool searchable = true)
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Grid header = Header(glyph, title, 5);
        _title = (TextBlock)header.Children[1];
        _count = new TextBlock { FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_count, 2);
        _modeButton = HeaderButton(tree ? TreeGlyph : PathsGlyph, ModeName(tree), 4);
        header.Children.Add(_count);
        if (searchable)
        {
            _searchButton = HeaderButton(SearchGlyph, "Search files", 3);
            header.Children.Add(_searchButton);
        }

        header.Children.Add(_modeButton);
        Children.Add(header);

        _searchBox = new TextBox
        {
            PlaceholderText = "Search files",
            Margin = new Thickness(8, 0, 8, 6),
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(_searchBox, "Search files");
        Grid.SetRow(_searchBox, 1);
        Children.Add(_searchBox);

        var body = new Grid { Padding = new Thickness(6, 0, 6, 6) };
        Grid.SetRow(body, 2);
        _list = new FileListView { Visibility = Visibility.Collapsed, Root = root };
        _list.SetTree(tree);
        _skeleton = SkeletonRows([0.6, 0.45, 0.7, 0.5]);
        _spinner = new ProgressRing
        {
            Width = 24,
            Height = 24,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsActive = false,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        _failure = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.6,
            Margin = new Thickness(6, 4, 6, 4),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Visibility = Visibility.Collapsed,
        };
        body.Children.Add(_list);
        body.Children.Add(_skeleton);
        body.Children.Add(_spinner);
        body.Children.Add(_failure);
        _omitted = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.6,
            Margin = new Thickness(12, 0, 12, 8),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        Grid.SetRow(_omitted, 3);
        Children.Add(_omitted);
        Children.Add(body);

        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) => ShowSpinner();
        // The title and the count follow the text size while loaded (SectionCard.swift at d4ecc67); the rows follow
        // it in the list.
        Loaded += (_, _) =>
        {
            TextScale.Changed -= OnTextScaleChanged;
            TextScale.Changed += OnTextScaleChanged;
            OnTextScaleChanged();
        };
        Unloaded += (_, _) => TextScale.Changed -= OnTextScaleChanged;

        _list.CopyRequested += (text, what) => CopyRequested?.Invoke(text, what);
        _list.RevealRequested += relative => RevealRequested?.Invoke(relative);
        _list.FileClicked += file => FileClicked?.Invoke(file);
        _list.RowsShown += () =>
        {
            if (_awaitingRows is not { } awaiting || _released)
                return;
            _awaitingRows = null;
            ShowFilled(awaiting.Count, awaiting.Omitted);
        };
        if (_searchButton is not null)
            _searchButton.Click += (_, _) => SetSearching(_searchBox.Visibility != Visibility.Visible);
        _modeButton.Click += (_, _) => ToggleMode();
        _searchBox.TextChanged += (_, _) => _list.SetQuery(_searchBox.Text);
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape)
            {
                SetSearching(false);
                e.Handled = true;
            }
        };
    }

    /// <summary>The header's title and count at the text size now. UI thread.</summary>
    private void OnTextScaleChanged()
    {
        TextScale.Apply(_title);
        TextScale.Apply(_count);
    }

    /// <summary>A file's Copy item: the raw text, and what it is.</summary>
    internal event Action<string, string>? CopyRequested;

    /// <summary>A file's or a folder's Reveal in Explorer: its root-relative path (raw).</summary>
    internal event Action<string>? RevealRequested;

    /// <summary>A file row was clicked (its row is drawn selected at once).</summary>
    internal event Action<FileChange>? FileClicked;

    /// <summary>The paths / tree switch was clicked: the new mode (true for the tree), for the preference.</summary>
    internal event Action<bool>? TreeModeChanged;

    /// <summary>The card shows the files (or that there are none, or why they could not be read), not its skeleton.</summary>
    internal bool Filled { get; private set; }

    /// <summary>The header's title.</summary>
    internal string Title
    {
        get => _title.Text;
        set
        {
            if (!string.Equals(_title.Text, value, StringComparison.Ordinal))
                _title.Text = value;
        }
    }

    /// <summary>What the rows say when there is no file at all (FileListView's "No file changes").</summary>
    internal string NoFilesText
    {
        get => _list.NoFilesText;
        set => _list.NoFilesText = value;
    }

    /// <summary>The revision of a file row's File History (<see cref="FileListView.HistoryRevision"/>).</summary>
    internal Func<string?>? HistoryRevision
    {
        get => _list.HistoryRevision;
        set => _list.HistoryRevision = value;
    }

    /// <summary>The stash the rows are of (<see cref="FileListView.StashHash"/>).</summary>
    internal Func<string?>? StashHash
    {
        get => _list.StashHash;
        set => _list.StashHash = value;
    }

    /// <summary>The commit the rows are of (<see cref="FileListView.CommitHash"/>).</summary>
    internal Func<string?>? CommitHash
    {
        get => _list.CommitHash;
        set => _list.CommitHash = value;
    }

    /// <summary>The commit whose file rows get Copy as Patch and Save as Patch… (<see cref="FileListView.PatchCommit"/>).</summary>
    internal Func<string?>? PatchCommit
    {
        get => _list.PatchCommit;
        set => _list.PatchCommit = value;
    }

    /// <summary>The filter's query.</summary>
    internal string Query => _list.Query;

    /// <summary>The rows show as a tree.</summary>
    internal bool IsTree => _list.IsTree;

    /// <summary>The skeleton rows with no count, now; the spinner fades in after SpinnerDelay. Cancels a read. UI thread.</summary>
    internal void ShowPlaceholder()
    {
        _token++;
        CancelRead();
        PlaceholderNow();
    }

    /// <summary>Cancels the read in flight (its files are never shown) and stops the spinner, leaving the card as it
    /// is: for a card hidden or no longer wanted. UI thread.</summary>
    internal void Cancel()
    {
        _token++;
        CancelRead();
        _spinnerTimer.Stop();
        _spinner.IsActive = false;
        _spinner.Opacity = 0;
    }

    /// <summary>Shows <paramref name="files"/> (raw) and the note of <paramref name="omitted"/> more, with the file at
    /// <paramref name="open"/> selected (null for none). Cancels a read. UI thread.</summary>
    /// <param name="rows">The rows made off the UI thread for this card's filter and mode; null to make them here.</param>
    internal void Fill(IReadOnlyList<FileChange> files, int omitted, string? open, List<FileListRow>? rows = null)
    {
        _token++;
        CancelRead();
        FillNow(files, omitted, open, rows);
    }

    /// <summary>"Histq couldn't read the files: " and <paramref name="message"/> (sanitized here). Cancels a read. UI
    /// thread.</summary>
    internal void Fail(string message)
    {
        _token++;
        CancelRead();
        FailNow(message);
    }

    /// <summary>
    /// The skeleton now, then the files <paramref name="read"/> gives off the UI thread (its token is cancelled by the
    /// next call), with the file at <paramref name="open"/>'s answer selected; <paramref name="loaded"/> gets them on
    /// the UI thread first (e.g. to keep them). A <see cref="GitError"/> or another failure shows its message. UI thread.
    /// </summary>
    internal void Load(
        Func<CancellationToken, Task<CommitFiles>> read, Func<string?> open, Action<CommitFiles>? loaded = null)
    {
        int token = ++_token;
        CancelRead();
        PlaceholderNow();
        var cancel = new CancellationTokenSource();
        _read = cancel;
        // Taken here: a quick reselect disposes the source before the read below may start.
        CancellationToken ct = cancel.Token;
        DispatcherQueue dispatcher = DispatcherQueue;
        // The rows are made with the card's filter and mode as they are now (made again on the UI thread if they change
        // before the files come).
        string query = _list.Query;
        bool tree = _list.IsTree;
        _ = Task.Run(async () =>
        {
            CommitFiles? files = null;
            List<FileListRow>? rows = null;
            string? failure = null;
            try
            {
                files = await read(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                rows = FileListView.BuildRows(files.Files, query, tree, null);
            }
            catch (OperationCanceledException)
            {
                // Another selection, or the view is gone: nothing to show.
                return;
            }
            catch (GitError error)
            {
                failure = string.IsNullOrWhiteSpace(error.StderrTail) ? "git failed." : error.StderrTail;
            }
            catch (Exception error)
            {
                CrashLog.Recovered("FilesCard (files not read)", error);
                failure = error.Message;
            }

            dispatcher.TryEnqueue(() =>
            {
                if (token != _token || _released)
                    return;
                _read = null;
                cancel.Dispose();
                if (files is not null && rows is not null)
                {
                    loaded?.Invoke(files);
                    FillNow(files.Files, files.Omitted, open(),
                        string.Equals(query, _list.Query, StringComparison.Ordinal) && tree == _list.IsTree ? rows : null);
                }
                else
                {
                    FailNow(failure ?? "");
                }
            });
        }, CancellationToken.None);
    }

    /// <summary>Draws the file at <paramref name="path"/> as selected (null: none). UI thread.</summary>
    internal void Select(string? path) => _list.Select(path);

    /// <summary>Shows the rows as a tree or as paths (another card's switch). UI thread.</summary>
    internal void SetTree(bool tree)
    {
        if (tree == _list.IsTree)
            return;
        _list.SetTree(tree);
        ShowMode(tree);
    }

    /// <summary>The view is gone: no read is shown any more (the one running is cancelled) and the timer stops.</summary>
    internal void Release()
    {
        _released = true;
        Cancel();
    }

    private void CancelRead()
    {
        _awaitingRows = null;
        if (_read is not { } read)
            return;
        _read = null;
        read.Cancel();
        read.Dispose();
    }

    private void PlaceholderNow()
    {
        _awaitingRows = null;
        Filled = false;
        _count.Text = "";
        _omitted.Visibility = Visibility.Collapsed;
        _list.Visibility = Visibility.Collapsed;
        _failure.Visibility = Visibility.Collapsed;
        SizeSkeleton(_skeleton);
        _skeleton.Visibility = Visibility.Visible;
        _spinner.IsActive = false;
        _spinner.Opacity = 0;
        _spinnerTimer.Stop();
        _spinnerTimer.Start();
    }

    /// <summary>The files are still being read after SpinnerDelay: the spinner fades in.</summary>
    private void ShowSpinner()
    {
        if (_released || Filled || _skeleton.Visibility != Visibility.Visible)
            return;
        _spinner.IsActive = true;
        _spinner.Opacity = 1;
    }

    private void FillNow(IReadOnlyList<FileChange> files, int omitted, string? open, List<FileListRow>? rows)
    {
        _list.Show(files, open, rows: rows);
        // A long list's rows still made off the UI thread (FileListView.IsBuilding): over the skeleton they show only
        // once made (its spinner fades in meanwhile); over rows already shown, those stay until then.
        if (_list.IsBuilding && _skeleton.Visibility == Visibility.Visible)
        {
            _awaitingRows = (files.Count, omitted);
            return;
        }

        _awaitingRows = null;
        ShowFilled(files.Count, omitted);
    }

    /// <summary>The list, its count and the note of the files not listed, in place of the skeleton.</summary>
    private void ShowFilled(int count, int omitted)
    {
        HidePlaceholder();
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        _count.Text = (count + (long)omitted).ToString(culture);
        _list.Visibility = Visibility.Visible;
        if (omitted > 0)
        {
            _omitted.Text = omitted == 1
                ? "1 more file is not shown."
                : omitted.ToString("N0", culture) + " more files are not shown.";
            _omitted.Visibility = Visibility.Visible;
        }
    }

    private void FailNow(string message)
    {
        _awaitingRows = null;
        HidePlaceholder();
        _failure.Text = "Histq couldn't read the files: " + DisplayText.Sanitize(message);
        _failure.Visibility = Visibility.Visible;
    }

    private void HidePlaceholder()
    {
        Filled = true;
        _omitted.Visibility = Visibility.Collapsed;
        _spinnerTimer.Stop();
        _spinner.IsActive = false;
        _spinner.Opacity = 0;
        _skeleton.Visibility = Visibility.Collapsed;
        _failure.Visibility = Visibility.Collapsed;
    }

    /// <summary>Opens the search field (with the focus), or closes it and clears its query.</summary>
    private void SetSearching(bool on)
    {
        if (_searchButton is null)
            return;
        _searchBox.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        string name = on ? "Close search" : "Search files";
        AutomationProperties.SetName(_searchButton, name);
        ToolTipService.SetToolTip(_searchButton, on ? "Close Search" : "Search Files");
        if (on)
        {
            _searchBox.Focus(FocusState.Programmatic);
        }
        else
        {
            _searchBox.Text = "";
            _list.SetQuery("");
        }
    }

    private void ToggleMode()
    {
        bool tree = !_list.IsTree;
        _list.SetTree(tree);
        ShowMode(tree);
        TreeModeChanged?.Invoke(tree);
    }

    private void ShowMode(bool tree)
    {
        if (_modeButton.Content is FontIcon icon)
            icon.Glyph = tree ? TreeGlyph : PathsGlyph;
        AutomationProperties.SetName(_modeButton, ModeName(tree));
        ToolTipService.SetToolTip(_modeButton, ModeName(tree));
    }

    /// <summary>The switch's action (its icon shows the current mode, as on the Mac).</summary>
    private static string ModeName(bool tree) => tree ? "Show as Paths" : "Show as Tree";

    // Parts

    /// <summary>A card on the page sheet (the repo layout's PanelCardStyle).</summary>
    internal static Border Card(UIElement child) => new()
    {
        Background = PaletteResources.Brush("SheetCardBrush"),
        BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
        Child = child,
    };

    /// <summary>A small round icon button of a card's header (the sidebar cards' look).</summary>
    internal static Button HeaderButton(string glyph, string name, int column)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 12 },
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(12),
        };
        TabStrip.StyleButton(button, new SolidColorBrush(Colors.Transparent), PaletteResources.Brush("HoverFillBrush"),
            PaletteResources.Brush("PressedFillBrush"));
        AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        Grid.SetColumn(button, column);
        return button;
    }

    /// <summary>A card's header: its icon and title, and the parts in the columns after them (column 2 fills).</summary>
    internal static Grid Header(string glyph, string title, int columns)
    {
        var header = new Grid
        {
            Height = PaletteResources.Double("CardHeaderHeight"),
            Padding = new Thickness(12, 0, 6, 0),
            ColumnSpacing = 6,
        };
        for (int column = 0; column < columns; column++)
        {
            header.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = column == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto,
            });
        }

        header.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        var text = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        Grid.SetColumn(text, 1);
        header.Children.Add(text);
        return header;
    }

    /// <summary>The placeholder rows of <see cref="SkeletonRows"/> as tall as a file row at the current text size
    /// (SkeletonFileRows at d4ecc67). UI thread.</summary>
    internal static void SizeSkeleton(StackPanel rows)
    {
        double height = FileListView.ScaledRowHeight;
        foreach (UIElement row in rows.Children)
        {
            if (row is Grid grid && grid.Height != height)
                grid.Height = height;
        }
    }

    /// <summary>A file list's placeholder rows (SkeletonFileRows): an icon circle and a name bar of the given widths.</summary>
    internal static StackPanel SkeletonRows(double[] fractions)
    {
        var rows = new StackPanel { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAccessibilityView(rows, AccessibilityView.Raw);
        Brush fill = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor"));
        foreach (double fraction in fractions)
        {
            var row = new Grid { Height = FileListView.ScaledRowHeight, Padding = new Thickness(6, 0, 6, 0), ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(7),
                Background = fill,
                HorizontalAlignment = HorizontalAlignment.Left,
            });
            var bar = new Border
            {
                Width = 220 * fraction,
                Height = 11,
                CornerRadius = new CornerRadius(5.5),
                Background = fill,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            Grid.SetColumn(bar, 1);
            row.Children.Add(bar);
            rows.Children.Add(row);
        }

        return rows;
    }
}
