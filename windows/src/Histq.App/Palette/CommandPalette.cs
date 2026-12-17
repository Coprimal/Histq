// The command palette over the window (ported from CommandPaletteView.swift at d4ecc67, with c6b60ad): a scrim, and a
// card near the top with the search field and the results card. It shows in the call of Ctrl+K / Ctrl+P or File ›
// Command Palette…, with its first rows (PaletteCommands builds them in that call); a query's rows follow once ranked
// off the UI thread (PaletteModel). Up and Down move the highlight, Enter or a click runs the row; Escape, a click on
// the scrim or the palette's key again closes it and gives the focus back to the control that had it.
//
// Windows:
// - A Popup over the window (MainWindow's XAML has no overlay layer), as the AI cards are (CatchUpSheet): it holds the
//   window's DialogGate while it shows (it is refused while a dialog is up, as the Mac refuses it over a modal), and
//   gives the gate back before a row runs, so the row's own confirmation or form can show.
// - Keys typed in the popup never reach the window's root, so the search field takes Up, Down and Enter itself, and the
//   card closes on Escape and on the command's live keys (Accelerators.ComboOf, the bindings of ShortcutStore)
//   wherever the focus is in it.
// - The list is a ListView (virtualized: only the rows in view are realized), its section headings between the rows of
//   one section in score order (a section can show twice when a better row of another sits between, as on the Mac).
// - A tab switch (the selected repo session changing) closes it, as on the Mac: its repo rows act on the tab it opened
//   on. Row texts are repo content (branch names, paths): plain TextBlock text made safe to show (DisplayText.Sanitize).
using System.Runtime.CompilerServices;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Palette;

/// <summary>The palette of one window (the Mac's <c>CommandPaletteOverlay</c> and <c>CommandPaletteView</c>). Made
/// and shown by <see cref="Toggle"/> in the key's or the click's call. UI thread.</summary>
internal sealed partial class CommandPalette : Grid
{
    private const double CardWidth = 560;
    private const double CardHeight = 420;

    /// <summary>From the top of the content area (under the title bar and the command bar).</summary>
    private const double TopMargin = 48;

    /// <summary>Each window's open palette.</summary>
    private static readonly ConditionalWeakTable<MainWindow, CommandPalette> OpenPalettes = new();

    private readonly MainWindow _window;
    private readonly XamlRoot _root;
    private readonly PaletteModel _model;
    private readonly Popup _popup;
    private readonly Border _card;
    private readonly TextBox _search;
    private readonly PaletteList _list;
    private readonly TextBlock _noMatches;

    /// <summary>What had the focus when the palette opened: it gets it back on Escape, a click on the scrim or a row's
    /// run.</summary>
    private readonly FrameworkElement? _restoreFocus;

    private bool _closed;
    private bool _holdsGate;

    private CommandPalette(MainWindow window, XamlRoot root, PaletteModel model)
    {
        _window = window;
        _root = root;
        _model = model;
        Background = new SolidColorBrush(PaletteResources.Color("ScrimColor"));
        TabFocusNavigation = KeyboardNavigationMode.Cycle;
        PointerPressed += (_, e) =>
        {
            // A click on the scrim (not the card) closes it.
            if (ReferenceEquals(e.OriginalSource, this))
                Close(restoreFocus: true);
        };

        _card = new Border
        {
            Width = CardWidth,
            Height = CardHeight,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, PaletteResources.Double("TitleBarHeight") + PaletteResources.Double("CommandBarHeight")
                + TopMargin, 0, 0),
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(22),
            BorderThickness = new Thickness(1),
            BorderBrush = PaletteResources.Brush("RaisedRimBrush"),
            Background = new SolidColorBrush(PaletteResources.Color("SheetCardOpaqueColor")),
        };
        AutomationProperties.SetName(_card, "Command Palette");
        var layout = new Grid { RowSpacing = 8 };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _search = SearchBox("Search commands, branches, tabs", "Search");
        layout.Children.Add(_search);

        var results = new Grid
        {
            CornerRadius = new CornerRadius(14),
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
            BorderThickness = new Thickness(1),
        };
        Grid.SetRow(results, 1);
        _list = new PaletteList(sections: true, Activate);
        AutomationProperties.SetName(_list.View, "Commands");
        results.Children.Add(_list.View);
        _noMatches = Message("No matching commands");
        results.Children.Add(_noMatches);
        layout.Children.Add(results);
        _card.Child = layout;
        Children.Add(_card);

        _search.TextChanged += (_, _) => _model.Query = _search.Text;
        _search.PreviewKeyDown += OnSearchKeyDown;
        _card.PreviewKeyDown += OnCardKeyDown;
        Loaded += (_, _) =>
        {
            if (!_closed)
                _search.Focus(FocusState.Programmatic);
        };

        _restoreFocus = FocusManager.GetFocusedElement(root) as FrameworkElement;
        _popup = new Popup { Child = this, XamlRoot = root, IsLightDismissEnabled = false };
        _model.Changed += Show;
        _root.Changed += OnRootChanged;
        _window.SelectedSessionChanged += OnSessionChanged;
        _window.Closed += OnWindowClosed;
        Resize();
        Show();
    }

    /// <summary>The palette open in <paramref name="window"/>; null when none.</summary>
    internal static CommandPalette? Of(MainWindow window) =>
        OpenPalettes.TryGetValue(window, out CommandPalette? palette) && !palette._closed ? palette : null;

    /// <summary>Ctrl+K / Ctrl+P, File › Command Palette…: opens the palette over <paramref name="window"/> with its
    /// first rows in this call, or closes it when it is open. Nothing while a dialog is up in the window.</summary>
    internal static void Toggle(MainWindow window)
    {
        if (Of(window) is { } open)
            open.Close(restoreFocus: true);
        else
            Show(window);
    }

    /// <summary>Opens the palette over <paramref name="window"/> (its rows captured in this call); null while a dialog is
    /// up in the window.</summary>
    internal static CommandPalette? Show(MainWindow window)
    {
        if (window.Content?.XamlRoot is not { } root || DialogGate.IsShowing(root) || Accelerators.DialogUp(root))
            return null;
        // The rows first: Undo / Redo and the command bar read their state before the gate disables them.
        (IReadOnlyList<PaletteItem> head, Task<PaletteSnapshot> full) = PaletteCommands.Snapshot(window);
        if (!DialogGate.TryEnter(root))
            return null;
        var palette = new CommandPalette(window, root, new PaletteModel(head, full)) { _holdsGate = true };
        OpenPalettes.AddOrUpdate(window, palette);
        palette._popup.IsOpen = true;
#if HISTQ_QA
        QaOpened?.Invoke(palette);
#endif
        return palette;
    }

    /// <summary>Takes the palette out of the window, gives the gate back, and (with <paramref name="restoreFocus"/>)
    /// gives the focus back to the control that had it. Once.</summary>
    internal void Close(bool restoreFocus)
    {
        if (_closed)
            return;
        _closed = true;
        _model.Cancel();
        _model.Changed -= Show;
        _root.Changed -= OnRootChanged;
        _window.SelectedSessionChanged -= OnSessionChanged;
        _window.Closed -= OnWindowClosed;
        OpenPalettes.Remove(_window);
        _popup.IsOpen = false;
        _popup.Child = null;
        if (_holdsGate)
        {
            _holdsGate = false;
            DialogGate.Exit(_root);
        }

        if (restoreFocus && _restoreFocus is { IsLoaded: true } element && ReferenceEquals(element.XamlRoot, _root))
            element.Focus(FocusState.Programmatic);
    }

    /// <summary>Enter or a click: refuses a disabled row or one left over from an older query; else the palette closes
    /// first, giving the focus back (a confirmation or form the row opens takes it when it shows), and the row runs.
    /// </summary>
    private void Activate(PaletteItem item)
    {
        if (_closed || _model.ActionFor(item) is not { } action)
            return;
        Close(restoreFocus: true);
        try
        {
            action();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Palette row (not run)", error);
        }
    }

    private void Show()
    {
        if (_closed)
            return;
        bool none = _model.ShowsNoMatches;
        _noMatches.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
        _list.View.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
        _list.Show(_model.Ranked);
    }

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_closed || Accelerators.MayBeShortcut(e.Key) || IsDown(VirtualKey.Shift) || IsDown(VirtualKey.Menu))
            return;
        switch (e.Key)
        {
            case VirtualKey.Up:
                _list.Move(-1);
                break;
            case VirtualKey.Down:
                _list.Move(1);
                break;
            case VirtualKey.Enter:
                if (!e.KeyStatus.WasKeyDown && _list.Selected is { } item)
                    Activate(item);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>Escape and the palette's own keys (Ctrl+K, Ctrl+P, as bound now) close it, wherever the focus is in
    /// the card: the window's root never sees a key typed in the popup.</summary>
    private void OnCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_closed || e.KeyStatus.WasKeyDown)
            return;
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Close(restoreFocus: true);
            return;
        }

        if (!Accelerators.MayBeShortcut(e.Key) || Accelerators.ComboOf(e.Key) is not { } combo)
            return;
        if (_window.Manager.Shortcuts.Combos(ShortcutCommand.CommandPalette).Contains(combo))
        {
            e.Handled = true;
            Close(restoreFocus: true);
        }
    }

    private void OnSessionChanged(RepoTabSession? session) => Close(restoreFocus: false);

    private void OnWindowClosed(object sender, WindowEventArgs args) => Close(restoreFocus: false);

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();

    private void Resize()
    {
        Width = _root.Size.Width;
        Height = _root.Size.Height;
    }

    private static bool IsDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    /// <summary>A search field (the palette's capsule, the file search's field).</summary>
    internal static TextBox SearchBox(string placeholder, string name)
    {
        var box = new TextBox
        {
            PlaceholderText = placeholder,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
            MinHeight = PaletteResources.Double("BottomBarControlHeight"),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(box, name);
        return box;
    }

    /// <summary>A centred caption over the results' place ("No matching commands", "Reading files…").</summary>
    internal static TextBlock Message(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Opacity = 0.6,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 24, 0, 24),
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
    };

#if HISTQ_QA
    /// <summary>QA: a palette was shown (the probe follows it).</summary>
    internal static Action<CommandPalette>? QaOpened;

    internal PaletteModel QaModel => _model;

    internal PaletteList QaList => _list;

    internal bool QaClosed => _closed;

    /// <summary>QA: <paramref name="text"/> in the search field, as typing puts it there, and its query started in this
    /// call (TextChanged, raised later, then finds it current).</summary>
    internal void QaType(string text)
    {
        _search.Text = text;
        _search.SelectionStart = text.Length;
        _model.Query = text;
    }
#endif
}

/// <summary>
/// The palette's and the file search's list (the Mac's rows of <c>CommandPaletteView</c>): a virtualized ListView of
/// the ranked rows, with the section headings (<paramref name="sections"/>), each row's glyph, title and detail (a
/// disabled row dimmed), the highlight moved by Up / Down and set to the first row when the rows change. A click or
/// <see cref="Selected"/> on Enter goes to the owner's activate. UI thread.
/// </summary>
internal sealed partial class PaletteList
{
    private readonly bool _sections;
    private readonly Action<PaletteItem> _activate;
    private List<object> _items = [];

    internal PaletteList(bool sections, Action<PaletteItem> activate)
    {
        _sections = sections;
        _activate = activate;
        View = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            IsItemClickEnabled = true,
            Padding = new Thickness(4),
            IsTabStop = false,
        };
        View.ChoosingItemContainer += OnChoosingContainer;
        View.ContainerContentChanging += OnContainerChanging;
        View.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is PaletteItem item)
                _activate(item);
        };
    }

    internal ListView View { get; }

    /// <summary>The highlighted row; null when there is none.</summary>
    internal PaletteItem? Selected => View.SelectedItem as PaletteItem;

    /// <summary>Shows <paramref name="rows"/> (in their order, headed by section), the first one highlighted.</summary>
    internal void Show(IReadOnlyList<PaletteItem> rows)
    {
        var items = new List<object>(rows.Count + 8);
        PaletteSection? last = null;
        foreach (PaletteItem row in rows)
        {
            if (_sections && row.Section != last)
                items.Add(new Heading(PaletteItem.Heading(row.Section)));
            last = row.Section;
            items.Add(row);
        }

        _items = items;
        View.ItemsSource = items;
        PaletteItem? first = rows.Count > 0 ? rows[0] : null;
        View.SelectedItem = first;
        if (first is not null)
            View.ScrollIntoView(items[0]);
    }

    /// <summary>Up (-1) or Down (1): the next row, headings skipped, scrolled into view.</summary>
    internal void Move(int step)
    {
        int at = View.SelectedItem is { } selected ? _items.IndexOf(selected) : -1;
        for (int index = at + step; index >= 0 && index < _items.Count; index += step)
        {
            if (_items[index] is PaletteItem row)
            {
                View.SelectedItem = row;
                View.ScrollIntoView(row);
                return;
            }
        }
    }

#if HISTQ_QA
    /// <summary>QA: a row's container got its content (the first realization of a row shows when).</summary>
    internal event Action? QaRowRealized;

    /// <summary>QA: what the realized containers draw, read from their visual trees: the first row's title (empty when
    /// no row's title element is drawn) and whether any container draws an item's type name (its ToString).</summary>
    internal (string FirstRowTitle, bool TypeNameShown) QaShown()
    {
        string first = string.Empty;
        bool typeName = false;
        for (int index = 0; index < _items.Count; index++)
        {
            if (View.ContainerFromIndex(index) is not DependencyObject container)
                continue;
            foreach (TextBlock text in TextsIn(container))
            {
                typeName |= text.Text.Contains("PaletteItem {", StringComparison.Ordinal)
                    || text.Text.Contains("Histq.App.", StringComparison.Ordinal);
                if (first.Length == 0 && _items[index] is PaletteItem && text.Name == RowView.TitleName)
                    first = text.Text;
            }
        }

        return (first, typeName);
    }

    private static IEnumerable<TextBlock> TextsIn(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, index);
            if (child is TextBlock text)
                yield return text;
            foreach (TextBlock inner in TextsIn(child))
                yield return inner;
        }
    }
#endif

    private static void OnChoosingContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: RowView })
        {
            var row = new RowView();
            args.ItemContainer = new ListViewItem
            {
                Content = row,
                Tag = row,
                MinHeight = 30,
                Padding = new Thickness(10, 0, 10, 0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
        }

        args.IsContainerPrepared = true;
    }

    private void OnContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemContainer is not ListViewItem { Tag: RowView row } container)
            return;
        if (!ReferenceEquals(container.Content, row))
            container.Content = row;
        switch (args.Item)
        {
            case Heading heading:
                row.ShowHeading(heading.Title);
                container.IsHitTestVisible = false;
                container.IsTabStop = false;
                container.MinHeight = 24;
                AutomationProperties.SetName(container, heading.Title);
                ToolTipService.SetToolTip(container, null);
                break;
            case PaletteItem item:
                row.ShowItem(item);
                container.IsHitTestVisible = true;
                container.IsTabStop = true;
                container.MinHeight = 30;
                string title = DisplayText.Sanitize(item.Title);
                AutomationProperties.SetName(container, item.IsEnabled ? title : $"{title} (unavailable now)");
                ToolTipService.SetToolTip(container, item.IsEnabled ? title : $"{title} (unavailable now)");
#if HISTQ_QA
                QaRowRealized?.Invoke();
#endif
                break;
        }

        // The container's own row element shows the item: without this the list's default step then makes the item
        // itself its content (drawn as its type name).
        args.Handled = true;
    }

    /// <summary>A section heading's place in the list (a class: two headings of one section are two items).</summary>
    private sealed class Heading(string title)
    {
        internal string Title { get; } = title;
    }

    /// <summary>One row: its glyph and title, the detail at the trailing edge; or a section heading.</summary>
    private sealed partial class RowView : Grid
    {
        /// <summary>The title element's name (QA reads it from the drawn tree).</summary>
        internal const string TitleName = "PaletteRowTitle";

        private readonly FontIcon _icon = new() { FontSize = 13, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _title = new()
        {
            Name = TitleName,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 13,
        };
        private readonly TextBlock _detail = new()
        {
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            Opacity = 0.55,
            MaxWidth = 240,
        };

        public RowView()
        {
            ColumnSpacing = 8;
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            SetColumn(_title, 1);
            SetColumn(_detail, 2);
            Children.Add(_icon);
            Children.Add(_title);
            Children.Add(_detail);
        }

        public void ShowHeading(string title)
        {
            _icon.Visibility = Visibility.Collapsed;
            _detail.Visibility = Visibility.Collapsed;
            _title.Text = title;
            _title.FontSize = 12;
            _title.FontWeight = FontWeights.SemiBold;
            _title.Opacity = 0.6;
            SetColumn(_title, 0);
            SetColumnSpan(_title, 3);
            Opacity = 1;
        }

        public void ShowItem(PaletteItem item)
        {
            _icon.Visibility = Visibility.Visible;
            _icon.Glyph = item.Glyph;
            _detail.Visibility = Visibility.Visible;
            _detail.Text = DisplayText.Sanitize(item.Detail);
            _title.Text = DisplayText.Sanitize(item.Title);
            _title.FontSize = 13;
            _title.FontWeight = FontWeights.Normal;
            _title.Opacity = 1;
            SetColumn(_title, 1);
            SetColumnSpan(_title, 1);
            // A disabled row shows dimmed and never runs (the Mac's 0.45).
            Opacity = item.IsEnabled ? 1 : 0.45;
        }
    }
}
