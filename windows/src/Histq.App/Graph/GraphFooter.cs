// The row under the commit graph, in the graph's card (ported from App/Graph/GraphFooter.swift at 52c12c9, commit
// 69b99c9): the author picker (with its clear button) leading, the "N hidden · Show All" chip trailing (GraphView.xaml
// puts the chip in its last column). It shows only while it has something to say: branches hidden or soloed, an author
// filtered, or the picker open (IsShown).
using System.Globalization;
using Histq.App.Shell.Tabs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Graph;

/// <summary>
/// The graph card's footer: a hairline on top, then the author picker (a capsule with the filtered author's name, "All
/// Authors" for none), a clear button while an author is filtered, and the visibility chip (GraphView.xaml). The picker
/// opens a list of the log's authors (<see cref="GraphAuthorFilter.Authors"/>, built off the UI thread when it opens,
/// "Loading authors…" until then) with a field that searches their shown titles and emails; a click on a row filters by
/// that author at once. The list shows at most <see cref="MaxRows"/> authors (the most commits first), the rest behind
/// a "refine the search" line. Its height is fixed (<see cref="FooterHeight"/>), so the graph's search bar can sit right
/// above it.
/// </summary>
public sealed partial class GraphFooter : Grid
{
    /// <summary>The footer's height, its hairline included.</summary>
    internal const double FooterHeight = 39;

    internal const string AllAuthors = "All Authors";

    /// <summary>The most authors the list shows (All Authors aside): a log can have a million.</summary>
    private const int MaxRows = 200;

    // Segoe Fluent Icons: Contact, ChevronDown, Cancel.
    private const string PersonGlyph = "";
    private const string ChevronGlyph = "";
    private const string ClearGlyph = "";

    private readonly Button _picker;
    private readonly TextBlock _pickerTitle;
    private readonly Button _clear;
    private readonly Flyout _flyout;
    private readonly TextBox _search;
    private readonly ListView _list;
    private readonly TextBlock _status;

    /// <summary>The search's typing settles before the list follows it.</summary>
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _searchDelay;

    /// <summary>The list's items: All Authors, then the authors shown.</summary>
    private List<AuthorRow> _rows = [];
    private GraphAuthorFilter? _filter;

    public GraphFooter()
    {
        Height = FooterHeight;
        Padding = new Thickness(8, 0, 8, 0);
        ColumnSpacing = 6;
        BorderThickness = new Thickness(0, 1, 0, 0);
        BorderBrush = PaletteResources.Brush("GraphSeparatorBrush");
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _pickerTitle = new TextBlock
        {
            Text = AllAuthors,
            FontSize = 11,
            MaxWidth = 220,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        label.Children.Add(new FontIcon { Glyph = PersonGlyph, FontSize = 11, VerticalAlignment = VerticalAlignment.Center });
        label.Children.Add(_pickerTitle);
        label.Children.Add(new FontIcon { Glyph = ChevronGlyph, FontSize = 8, VerticalAlignment = VerticalAlignment.Center });
        _picker = new Button
        {
            Content = label,
            Height = 22,
            MinHeight = 0,
            Padding = new Thickness(10, 0, 10, 0),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            VerticalAlignment = VerticalAlignment.Center,
        };
        // The visibility chip's raised capsule look (GraphView.xaml).
        _picker.Resources["ButtonBackground"] = new SolidColorBrush(PaletteResources.Color("SheetCardOpaqueColor"));
        _picker.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(PaletteResources.Color("SurfaceColor"));
        _picker.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(PaletteResources.Color("InputSurfaceColor"));
        Brush border = PaletteResources.Brush("SheetCardBorderBrush");
        _picker.Resources["ButtonBorderBrush"] = border;
        _picker.Resources["ButtonBorderBrushPointerOver"] = border;
        _picker.Resources["ButtonBorderBrushPressed"] = border;
        ToolTipService.SetToolTip(_picker, "Filter the graph by author");
        AutomationProperties.SetName(_picker, "Author: " + AllAuthors);
        Children.Add(_picker);

        _clear = new Button
        {
            Content = new FontIcon { Glyph = ClearGlyph, FontSize = 10 },
            Width = 22,
            Height = 22,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        TabStrip.StyleButton(_clear, new SolidColorBrush(Colors.Transparent), PaletteResources.Brush("HoverFillBrush"),
            PaletteResources.Brush("PressedFillBrush"));
        ToolTipService.SetToolTip(_clear, "Clear Author Filter");
        AutomationProperties.SetName(_clear, "Clear Author Filter");
        _clear.Click += (_, _) => _filter?.Clear();
        SetColumn(_clear, 1);
        Children.Add(_clear);

        _search = new TextBox
        {
            PlaceholderText = "Search authors",
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
        };
        AutomationProperties.SetName(_search, "Search authors");
        _searchDelay = DispatcherQueue.CreateTimer();
        _searchDelay.Interval = TimeSpan.FromMilliseconds(150);
        _searchDelay.IsRepeating = false;
        _searchDelay.Tick += (_, _) => Fill();
        _search.TextChanged += (_, _) =>
        {
            _searchDelay.Stop();
            _searchDelay.Start();
        };
        _search.PreviewKeyDown += OnSearchKeyDown;
        _list = new ListView
        {
            MaxHeight = 320,
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = true,
        };
        AutomationProperties.SetName(_list, "Authors");
        _list.ItemClick += OnAuthorClick;
        _status = new TextBlock { Opacity = 0.6, Margin = new Thickness(12, 0, 12, 0), Visibility = Visibility.Collapsed };
        var content = new StackPanel { Width = 300, Spacing = 8 };
        content.Children.Add(_search);
        content.Children.Add(_status);
        content.Children.Add(_list);
        _flyout = new Flyout { Content = content, Placement = FlyoutPlacementMode.TopEdgeAlignedLeft };
        // The footer stays while the list is open: the picker's state follows the flyout's.
        _flyout.Opening += (_, _) =>
        {
            _search.Text = string.Empty;
            _filter?.SetPickerOpen(true);
        };
        _flyout.Opened += (_, _) => _search.Focus(FocusState.Programmatic);
        _flyout.Closed += (_, _) =>
        {
            _searchDelay.Stop();
            _filter?.SetPickerOpen(false);
        };
        _picker.Flyout = _flyout;
    }

    /// <summary>The footer shows: branches hidden or soloed, an author filtered, or the author picker open
    /// (GraphFooter.isShown).</summary>
    internal static bool IsShown(int hidden, bool solo, GraphAuthorFilter filter) =>
        hidden > 0 || solo || filter.Author is not null || filter.IsPickerOpen;

    /// <summary>Follows <paramref name="filter"/> (its graph's). Once, from the graph's constructor.</summary>
    internal void Attach(GraphAuthorFilter filter)
    {
        _filter = filter;
        filter.Changed += Refresh;
        Refresh();
    }

    /// <summary>The picker's title and the clear button follow the filter; an open list shows the authors as they are.
    /// </summary>
    private void Refresh()
    {
        if (_filter is not { } filter)
            return;
        string title = filter.Author is { } author
            ? DisplayText.Sanitize(author.Name.Length > 0 ? author.Name : author.Email)
            : AllAuthors;
        if (!string.Equals(_pickerTitle.Text, title, StringComparison.Ordinal))
        {
            _pickerTitle.Text = title;
            AutomationProperties.SetName(_picker, "Author: " + title);
        }

        Visibility clear = filter.Author is not null ? Visibility.Visible : Visibility.Collapsed;
        if (_clear.Visibility != clear)
            _clear.Visibility = clear;
        if (_flyout.IsOpen || filter.IsPickerOpen)
            Fill();
    }

    /// <summary>The list's rows: All Authors, then the first <see cref="MaxRows"/> authors (most commits first) whose
    /// shown title or email holds the search's text (the filtered one alone while the list is being built), with
    /// "Loading authors…" (or that they could not be read), "No matching authors" or a "refine the search" line
    /// above.</summary>
    private void Fill()
    {
        _searchDelay.Stop();
        if (_filter is not { } filter)
            return;
        string query = _search.Text.Trim();
        var rows = new List<AuthorRow> { AuthorRow.All };
        IReadOnlyList<GraphAuthor> authors = filter.Authors ?? (filter.Author is { } author ? [author] : []);
        bool more = false;
        foreach (GraphAuthor candidate in authors)
        {
            // The title the row shows (sanitized), so hidden characters cannot make a match the user does not see.
            if (query.Length > 0 && !candidate.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !candidate.Email.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (rows.Count > MaxRows)
            {
                more = true;
                break;
            }

            rows.Add(new AuthorRow(candidate));
        }

        string status = filter.DidListFail ? "The authors could not be read"
            : filter.Authors is null ? "Loading authors…"
            : rows.Count == 1 && query.Length > 0 ? "No matching authors"
            : !more ? string.Empty
            : query.Length == 0 ? string.Create(CultureInfo.CurrentCulture,
                $"{authors.Count - MaxRows} more authors, search to find them")
            : "More authors match, refine the search";
        _status.Text = status;
        _status.Visibility = status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _rows = rows;
        _list.ItemsSource = rows;
    }

    /// <summary>A row's click: the flyout hides and the graph is filtered by that author (every author for All
    /// Authors) at once.</summary>
    private void OnAuthorClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AuthorRow row)
            Pick(row.Author);
    }

    /// <summary>Enter in the search field: the first author listed for the text typed.</summary>
    private void OnSearchKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
            return;
        // The list follows the text typed now (its fill may still wait), so Enter never picks a row of the text before.
        Fill();
        if (_rows.Count < 2)
            return;
        e.Handled = true;
        Pick(_rows[1].Author);
    }

    private void Pick(GraphAuthor? author)
    {
        _flyout.Hide();
        _filter?.Select(author);
    }
}

/// <summary>A row of the author list: its author (null for All Authors), shown as its title. A click reads the author
/// off the row, never back from the text.</summary>
internal sealed partial class AuthorRow
{
    /// <summary>The All Authors row: the only one without an author.</summary>
    internal static readonly AuthorRow All = new(null);

    internal AuthorRow(GraphAuthor? author)
    {
        Author = author;
        Title = author?.Title ?? GraphFooter.AllAuthors;
    }

    /// <summary>The author; null for All Authors.</summary>
    internal GraphAuthor? Author { get; }

    /// <summary>The row's text, safe to show.</summary>
    internal string Title { get; }

    public override string ToString() => Title;
}
