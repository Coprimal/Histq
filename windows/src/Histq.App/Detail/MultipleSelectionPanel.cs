using Histq.App.AI;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Detail;

/// <summary>
/// Several graph rows selected (ported from MultipleSelectionPanel and SelectedRowsCard in
/// App/Detail/CommitDetailPanel.swift at fa39b0c), in two cards: the rows ("Commits", the count, a Compare button when
/// <see cref="GraphMenus.ComparePair"/> accepts them), then the files of the diff they show together
/// (<see cref="GraphMenus.CombinedDiff"/>: "Combined Changes" for a first-parent chain, "Differences" for two rows) in a
/// <see cref="FilesCard"/>, or a note in the files' place when the selection has no such diff. With a diff the rows card
/// is as tall as its rows up to 45% of the panel (then they scroll) and the files card fills the rest; without one the
/// rows card fills what the note leaves.
/// <para>
/// <see cref="Show"/> puts the rows (a virtualized list: each row's texts are made only when its container shows it,
/// sanitized there) and the files' skeleton in place in the call's frame; the files are read off the UI thread
/// (<see cref="RepoTabSession.ReadCompareFilesAsync"/>), cancelled by the next selection. The Patch menu after Compare
/// copies or saves the selected commits as one patch (patchMenu, CommitDetailPanel.swift 396-417 at 888c259), off with
/// the reason (<see cref="GraphMenus.PatchSelection"/>: a merge commit, a stash or the WIP row in the selection). Then
/// Catch Up (catchUpButton, CommitDetailPanel.swift 406-420 at ee39bcc): an <see cref="AIHookButton"/> (seam
/// <c>catch-up-selection</c>) on the selected commits found in the loaded log, 2 at least, that opens the Catch Up
/// sheet in the click; hidden with AI features off, disabled with the set-up hint until AI is ready. Code only, no
/// XAML.
/// </para>
/// </summary>
internal sealed partial class MultipleSelectionPanel : Grid
{
    /// <summary>The rows card's share of the panel's height at most when the files card is under it.</summary>
    private const double RowsFraction = 0.45;

    /// <summary>A selected row's height (SelectedRowsCard's 44 at the regular text size).</summary>
    internal const double RowHeight = 44;

    private const string RowsGlyph = "";
    private const string FilesGlyph = "";

    private readonly RepoTabSession _session;
    private readonly WindowManager _manager;
    private readonly Border _rowsCard;
    private readonly TextBlock _rowsCount;
    private readonly Button _compare;
    private readonly DropDownButton _patch;
    private readonly Border _patchTip;
    private readonly AIHookButton _catchUp;
    private readonly ListView _rows;
    private readonly Border _filesCard;
    private readonly FilesCard _files;
    private readonly Border _noteCard;
    private GraphData? _data;
    private GraphDateFormatter? _dates;
    private CompareTarget? _pair;
    private CompareTarget? _diff;

    /// <summary>The selected commits the Patch menu exports (graph order).</summary>
    private IReadOnlyList<string> _patchCommits = [];

    /// <summary>The selected commits Catch Up takes: those found in the shown log (graph order).</summary>
    private IReadOnlyList<string> _catchUpCommits = [];

    /// <param name="session">The tab's session: it reads the files and records the open file.</param>
    /// <param name="tree">The rows show as a tree (fileListMode), else as paths.</param>
    /// <param name="manager">The app's windows: a commit row's avatar follows their graphs' look.</param>
    public MultipleSelectionPanel(RepoTabSession session, bool tree, WindowManager manager)
    {
        _session = session;
        _manager = manager;
        manager.GraphLookChanged += OnGraphLookChanged;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(RepoLayoutMetrics.Gap) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var rows = new Grid();
        rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rows.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid header = FilesCard.Header(RowsGlyph, "Commits", 6);
        _rowsCount = new TextBlock { FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_rowsCount, 2);
        header.Children.Add(_rowsCount);
        _compare = new Button
        {
            Content = "Compare",
            FontSize = 12,
            Padding = new Thickness(10, 2, 10, 2),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(11),
            Visibility = Visibility.Collapsed,
        };
        Grid.SetColumn(_compare, 3);
        header.Children.Add(_compare);
        var patchMenu = new MenuFlyout();
        var copyPatch = new MenuFlyoutItem { Text = "Copy as Patch" };
        copyPatch.Click += (_, _) => _ = _session.CopyPatchAsync(new PatchExport.Commits(_patchCommits));
        var savePatch = new MenuFlyoutItem { Text = "Save as Patch…" };
        savePatch.Click += (_, _) =>
        {
            if (GraphMenus.HostOf(this) is { } host)
                GraphMenus.SavePatch(host, new PatchExport.Commits(_patchCommits));
        };
        patchMenu.Items.Add(copyPatch);
        patchMenu.Items.Add(savePatch);
        _patch = new DropDownButton
        {
            Content = "Patch",
            Flyout = patchMenu,
            FontSize = 12,
            Padding = new Thickness(10, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(11),
        };
        AutomationProperties.SetName(_patch, "Patch of the selected commits");
        // A greyed button shows no tooltip: its hit-testable holder carries it.
        _patchTip = new Border { Child = _patch, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        Grid.SetColumn(_patchTip, 4);
        header.Children.Add(_patchTip);
        _catchUp = new AIHookButton(
            "Catch Up", "Catch up on the selected commits with AI", "catch-up-selection", OpenCatchUp,
            glyph: AIHookButton.SparklesGlyph, small: true) { Shown = false };
        Grid.SetColumn(_catchUp, 5);
        header.Children.Add(_catchUp);
        rows.Children.Add(header);
        _rows = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = false,
            Padding = new Thickness(6, 0, 6, 6),
        };
        AutomationProperties.SetName(_rows, "Selected rows");
        _rows.ChoosingItemContainer += OnChoosingItemContainer;
        _rows.ContainerContentChanging += OnContainerContentChanging;
        Grid.SetRow(_rows, 1);
        rows.Children.Add(_rows);
        // A height until the panel's own is known: an unbounded list would make a container for every row.
        _rowsCard = FilesCard.Card(rows);
        _rowsCard.MaxHeight = 240;
        AutomationProperties.SetName(_rowsCard, "Commits");
        Children.Add(_rowsCard);

        _files = new FilesCard("Differences", FilesGlyph, tree, () => session.WorktreeRoot) { NoFilesText = "No differences" };
        _filesCard = FilesCard.Card(_files);
        AutomationProperties.SetName(_filesCard, "Files");
        Grid.SetRow(_filesCard, 2);
        Children.Add(_filesCard);

        var note = new StackPanel();
        note.Children.Add(FilesCard.Header(FilesGlyph, "Files", 3));
        note.Children.Add(new TextBlock
        {
            Text = "The changes of this selection can't be shown together. Select commits that follow one another on "
                + "one branch, or any two rows, to see their changes.",
            FontSize = 13,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 0, 12, 10),
        });
        _noteCard = FilesCard.Card(note);
        _noteCard.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(_noteCard, "Files");
        Grid.SetRow(_noteCard, 2);
        Children.Add(_noteCard);

        _compare.Click += (_, _) =>
        {
            if (_pair is { } pair)
                CompareRequested?.Invoke(pair);
        };
        _files.CopyRequested += (text, what) => CopyRequested?.Invoke(text, what);
        _files.RevealRequested += relative => RevealRequested?.Invoke(relative);
        _files.TreeModeChanged += mode => TreeModeChanged?.Invoke(mode);
        _files.FileClicked += file =>
        {
            if (_diff is { } diff)
                _session.SelectFile(new FileTarget(diff.Head ?? diff.Base, file, diff));
        };
        SizeChanged += (_, e) =>
        {
            if (e.NewSize.Height != e.PreviousSize.Height)
                CapRowsCard();
        };
    }

    /// <summary>A file's Copy item: the raw text, and what it is.</summary>
    internal event Action<string, string>? CopyRequested;

    /// <summary>A file's or a folder's Reveal in Explorer: its root-relative path (raw).</summary>
    internal event Action<string>? RevealRequested;

    /// <summary>The paths / tree switch was clicked: the new mode (true for the tree), for the preference.</summary>
    internal event Action<bool>? TreeModeChanged;

    /// <summary>The Compare button: the compare of the two selected rows.</summary>
    internal event Action<CompareTarget>? CompareRequested;

    /// <summary>
    /// Shows <paramref name="items"/> (graph order) of <paramref name="data"/>: the rows and the files' skeleton (or the
    /// note) now, the files once read. UI thread.
    /// </summary>
    internal void Show(IReadOnlyList<GraphItem> items, GraphData data, GraphDateFormatter dates)
    {
        _data = data;
        _dates = dates;
        RepoSnapshot snapshot = data.Snapshot;
        _rowsCount.Text = items.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        _rows.ItemsSource = items.Select(item => new SelectedRowItem(item)).ToList();
        _pair = GraphMenus.ComparePair(items, snapshot);
        _compare.Visibility = _pair is null ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(_compare, _pair?.Head is null ? "Compare the commit with the working tree" : "Compare the two commits");
        (IReadOnlyList<string> commits, string? reason) = GraphMenus.PatchSelection(items, snapshot);
        _patchCommits = commits;
        _patch.IsEnabled = reason is null && commits.Count > 0;
        Histq.App.Shell.CommandBar.SetTip(_patch, _patchTip, reason ?? "Copy or save the selected commits as one patch");
        _catchUpCommits = [.. items
            .Where(item => item.Kind == GraphItemKind.Commit && snapshot.CommitIndex.ContainsKey(item.Id))
            .Select(item => item.Id)];
        string found = _catchUpCommits.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
        _catchUp.Help = $"Catch up on the {found} selected commits with AI";
        _catchUp.Shown = _catchUpCommits.Count >= 2;

        (CompareTarget Target, bool IsRange)? diff = GraphMenus.CombinedDiff(items, snapshot);
        _diff = diff?.Target;
        SetFilesShown(diff is not null);
        if (diff is not { } shown)
        {
            _files.Cancel();
            return;
        }

        _files.Title = shown.IsRange ? "Combined Changes" : "Differences";
        RepoTabSession session = _session;
        CompareTarget target = shown.Target;
        _files.Load(ct => session.ReadCompareFilesAsync(target, ct), OpenPath);
    }

    /// <summary>Shows the rows as a tree or as paths (another card's switch). UI thread.</summary>
    internal void SetTree(bool tree) => _files.SetTree(tree);

    /// <summary>Draws the session's open file as selected when it is one of the shown files (none otherwise): the
    /// open file changed (opened, or closed with its diff). UI thread.</summary>
    internal void ShowOpenFile() => _files.Select(OpenPath());

    /// <summary>Shift+F10 or the Menu key in the open file's diff with no line selected: its row's menu, when this
    /// panel shows it (false otherwise). UI thread.</summary>
    internal bool ShowOpenFileMenu() => _files.ShowSelectedMenu();

    /// <summary>Nothing is shown any more: the read in flight is cancelled. UI thread.</summary>
    internal void Cancel() => _files.Cancel();

    /// <summary>The view is gone: no read is shown any more and the timers stop.</summary>
    internal void Release()
    {
        _manager.GraphLookChanged -= OnGraphLookChanged;
        _catchUp.Release();
        _files.Release();
        foreach (SelectedRowView view in ShownRows())
            view.Release();
    }

    /// <summary>Catch Up's click: the sheet opens over this window in this call, on the selected commits the session
    /// finds in the log shown now.</summary>
    private void OpenCatchUp()
    {
        if (XamlRoot is { } root && _catchUpCommits.Count >= 2)
            _session.OpenCatchUp(root, _catchUpCommits);
    }

    /// <summary>The avatar mode or an author's emoji changed: the shown rows' avatars are drawn again.</summary>
    private void OnGraphLookChanged(object? sender, EventArgs e)
    {
        foreach (SelectedRowView view in ShownRows())
            view.ShowAvatar(_manager.GraphLook);
    }

    /// <summary>The row views the list's containers hold now.</summary>
    private IEnumerable<SelectedRowView> ShownRows() =>
        _rows.ItemsPanelRoot?.Children.OfType<ListViewItem>().Select(container => container.Tag).OfType<SelectedRowView>()
        ?? [];

#if HISTQ_QA
    /// <summary>What the shown commit rows' avatars show (the avatar probe).</summary>
    internal IReadOnlyList<AvatarLook> QaAvatars => [.. ShownRows().Select(view => view.QaAvatar)];

    /// <summary>Whether each shown commit row's avatar is an agent's logo, not the plain disc standing in (the avatar
    /// probe).</summary>
    internal IReadOnlyList<bool> QaAgentLogos => [.. ShownRows().Select(view => view.QaAgentLogo)];
#endif

    /// <summary>The open file's path when it is one of this diff's files; null otherwise.</summary>
    private string? OpenPath() =>
        _session.OpenFile is { Compare: { } compare } target && compare == _diff ? target.File.Path : null;

    /// <summary>The files card under the rows (capped), or the note under rows that fill the panel. Only on a real
    /// change.</summary>
    private void SetFilesShown(bool shown)
    {
        Visibility files = shown ? Visibility.Visible : Visibility.Collapsed;
        if (_filesCard.Visibility != files)
        {
            _filesCard.Visibility = files;
            _noteCard.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
            var star = new GridLength(1, GridUnitType.Star);
            RowDefinitions[0].Height = shown ? GridLength.Auto : star;
            RowDefinitions[2].Height = shown ? star : GridLength.Auto;
        }

        CapRowsCard();
    }

    /// <summary>The rows card at most <see cref="RowsFraction"/> of the panel above the files card (two rows at least);
    /// the room the note leaves without it. From the panel's size changes and a selection, never a layout pass.</summary>
    private void CapRowsCard()
    {
        double cap = _filesCard.Visibility == Visibility.Visible
            ? ActualHeight > 0 ? Math.Max(PaletteResources.Double("CardHeaderHeight") + 2 * RowHeight, ActualHeight * RowsFraction) : 240
            : double.PositiveInfinity;
        if (_rowsCard.MaxHeight != cap)
            _rowsCard.MaxHeight = cap;
    }

    private static void OnChoosingItemContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: SelectedRowView })
        {
            var view = new SelectedRowView();
            args.ItemContainer = new ListViewItem
            {
                Content = view,
                Tag = view,
                MinHeight = RowHeight,
                Height = RowHeight,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 0, 4),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
            };
        }

        args.IsContainerPrepared = true;
    }

    /// <summary>A container shows a row: its texts are made now (only the rows on screen), safe to show.</summary>
    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not SelectedRowItem row || args.ItemContainer is not ListViewItem container
            || _data is not { } data || _dates is not { } dates)
        {
            return;
        }

        if (container.Tag is not SelectedRowView view)
        {
            view = new SelectedRowView();
            container.Tag = view;
        }

        if (!ReferenceEquals(container.Content, view))
            container.Content = view;
        (string glyph, string title, string subtitle, string? hash, (string, string)? author) =
            Describe(row.Item, data, dates);
        view.Show(glyph, title, subtitle, hash, author, _manager.GraphLook);
        AutomationProperties.SetName(container, DisplayText.ForAutomation(title + ", " + subtitle));
        args.Handled = true;
    }

    /// <summary>A selected row's glyph, title, subtitle (sanitized), full SHA (none for the WIP row) and a commit's author
    /// (raw email and name, its avatar's identity): a commit from the log, the WIP row from the status, a stash from
    /// the snapshot's stashes (SelectedRow.info).</summary>
    private static (string Glyph, string Title, string Subtitle, string? Hash, (string Email, string Name)? Author) Describe(
        GraphItem item, GraphData data, GraphDateFormatter dates)
    {
        RepoSnapshot snapshot = data.Snapshot;
        switch (item.Kind)
        {
            case GraphItemKind.Commit:
                if (!snapshot.CommitIndex.TryGetValue(item.Id, out int index) || index >= snapshot.Commits.Count)
                    return ("", CompareTarget.Short(item.Id), "", item.Id, null);
                Commit commit = snapshot.Commits[index];
                return ("", DisplayText.Sanitize(commit.Subject),
                    dates.Format(commit.AuthorDate) + " by " + DisplayText.Sanitize(commit.AuthorName), commit.Hash,
                    (commit.AuthorEmail, commit.AuthorName));
            case GraphItemKind.Wip:
                int count = snapshot.Status?.Entries.Count ?? 0;
                return ("", "Working directory", count == 1 ? "1 file change" : $"{count} file changes", null, null);
            case GraphItemKind.Stash:
                Stash? stash = snapshot.Stashes.FirstOrDefault(s => string.Equals(s.Hash, item.Id, StringComparison.Ordinal));
                return ("", stash is null ? "Stash" : DisplayText.Sanitize(stash.Message),
                    stash is null ? "" : dates.Format(stash.Date), item.Id, null);
            default:
                return ("", DisplayText.Sanitize(PathFlavor.Host.LastComponent(item.Id)), DisplayText.Sanitize(item.Id), null,
                    null);
        }
    }
}

/// <summary>A row of <see cref="MultipleSelectionPanel"/>'s list: its item only (the texts are made when a container
/// shows it).</summary>
internal sealed partial class SelectedRowItem(GraphItem item)
{
    public GraphItem Item { get; } = item;
}

/// <summary>
/// A selected row's element (SelectedRow in App/Detail/CommitDetailPanel.swift at fa39b0c): its glyph (a commit's
/// author avatar, AvatarImage at 76522de), the title and the subtitle under it, then the short SHA, on a rounded fill.
/// Made once per container and given each row it shows.
/// </summary>
internal sealed partial class SelectedRowView : Grid
{
    /// <summary>The leading avatar's side (InfoMetrics.avatar at 76522de).</summary>
    private const double LeadingSize = 24;

    private readonly AvatarDisc _avatar = new(LeadingSize);

    /// <summary>The shown commit's author (raw); null for another row.</summary>
    private (string Email, string Name)? _author;

    private readonly FontIcon _glyph;
    private readonly TextBlock _title;
    private readonly TextBlock _subtitle;
    private readonly TextBlock _hash;

    public SelectedRowView()
    {
        ColumnSpacing = 8;
        Padding = new Thickness(8, 0, 8, 0);
        CornerRadius = new CornerRadius(8);
        Background = PaletteResources.Brush("HoverFillBrush");
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(LeadingSize) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Brush secondary = PaletteResources.Brush("GraphSecondaryTextBrush");
        _glyph = new FontIcon { FontSize = 14, Foreground = secondary, VerticalAlignment = VerticalAlignment.Center };
        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        _title = new TextBlock
        {
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        _subtitle = new TextBlock
        {
            FontSize = 11,
            Foreground = secondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        texts.Children.Add(_title);
        texts.Children.Add(_subtitle);
        Grid.SetColumn(texts, 1);
        _hash = new TextBlock
        {
            FontSize = 12,
            FontFamily = new FontFamily("Consolas"),
            Foreground = secondary,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(_hash, 2);
        // The container's name reads the row: its parts are not read again.
        foreach (UIElement part in new UIElement[] { _glyph, texts, _hash })
            AutomationProperties.SetAccessibilityView(part, AccessibilityView.Raw);
        _avatar.VerticalAlignment = VerticalAlignment.Center;
        _avatar.Visibility = Visibility.Collapsed;
        Children.Add(_avatar);
        Children.Add(_glyph);
        Children.Add(texts);
        Children.Add(_hash);
    }

    /// <summary>Shows a row's parts (already safe to show): a commit's author avatar (<paramref name="author"/>, raw, in
    /// <paramref name="look"/>'s mode) in the glyph's place. UI thread.</summary>
    internal void Show(
        string glyph, string title, string subtitle, string? hash, (string Email, string Name)? author, GraphLook look)
    {
        _author = author;
        ShowAvatar(look);
        _glyph.Glyph = glyph;
        _title.Text = title;
        _subtitle.Text = subtitle;
        _hash.Text = hash is null ? "" : CompareTarget.Short(hash);
        ToolTipService.SetToolTip(_title, title);
    }

    /// <summary>The author's avatar in <paramref name="look"/>'s mode and emojis (the glyph for another row).</summary>
    internal void ShowAvatar(GraphLook look)
    {
        bool commit = _author is not null;
        _avatar.Visibility = commit ? Visibility.Visible : Visibility.Collapsed;
        _glyph.Visibility = commit ? Visibility.Collapsed : Visibility.Visible;
        if (_author is { } author)
            _avatar.ShowAuthor(author.Email, author.Name, AvatarModes.Parse(look.AvatarMode), look.AuthorEmojis);
        else
            _avatar.Release(); // A recycled container now on a stash or WIP row stops following the store.
    }

    /// <summary>The row is gone: its avatar stops following the store. UI thread.</summary>
    internal void Release() => _avatar.Release();

#if HISTQ_QA
    /// <summary>What the row's avatar shows; none for a row without one (the avatar probe).</summary>
    internal AvatarLook QaAvatar => _author is null ? AvatarLook.None : _avatar.Look;

    /// <summary>The row's avatar is an agent's logo, not the plain disc standing in (the avatar probe).</summary>
    internal bool QaAgentLogo => _author is not null && _avatar.ShowsAgentLogo;
#endif
}
