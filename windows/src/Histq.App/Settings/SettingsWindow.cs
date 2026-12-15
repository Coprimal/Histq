// The Settings window (task 7.1), ported from the Settings modal of App/SettingsSidebarView.swift at 24127bc: a header
// with the title, then the panes' list in a card on the left and the selected pane's cards on the right. On the Mac it
// is a modal over the window; here it is one window for the app (WindowManager.OpenSettings), so it never blocks the
// main windows. Its close button, search field and command palette tip are not ported.
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.App.Theme;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;

namespace Histq.App.Settings;

/// <summary>A pane of Settings: its id (the Mac's <c>SettingsSection</c> raw value, also <c>-HistqOpenSettings</c>'s
/// value), the title and glyph of its row, and the factory that builds its content once, on its first select (null:
/// not built in yet, a placeholder card shows).</summary>
internal sealed record SettingsPane(string Id, string Title, string Glyph, Func<SettingsWindow, UIElement?> Create);

/// <summary>
/// The panes, in the Mac's order (general, appearance, profiles, ssh, integrations, ai, terminal); General, Profiles,
/// SSH and Integrations (M8) and AI (M9) for now; M11 adds the others at their places (a row in <see cref="All"/> and its hook
/// declared here). A declared pane's file builds it by implementing its hook (one implementation per hook) in this
/// partial class, so filling General, Profiles, SSH or Integrations never touches the shell:
/// <code>
/// internal static partial class SettingsPanes
/// {
///     static partial void CreateProfiles(SettingsWindow window, ref UIElement? pane) => pane = new ProfilesPane(window);
/// }
/// </code>
/// A hook not implemented is compiled away and its pane shows a placeholder.
/// </summary>
internal static partial class SettingsPanes
{
    public static IReadOnlyList<SettingsPane> All { get; } =
    [
        new("general", "General", "", window =>
        {
            UIElement? pane = null;
            CreateGeneral(window, ref pane);
            return pane;
        }),
        new("profiles", "Profiles", "", window =>
        {
            UIElement? pane = null;
            CreateProfiles(window, ref pane);
            return pane;
        }),
        new("ssh", "SSH", "", window =>
        {
            UIElement? pane = null;
            CreateSsh(window, ref pane);
            return pane;
        }),
        new("integrations", "Integrations", "", window =>
        {
            UIElement? pane = null;
            CreateIntegrations(window, ref pane);
            return pane;
        }),
        // M9 task 6.3: Settings › AI (AIPane.cs), after Integrations as on the Mac; its glyph is LightningBolt (the
        // Mac's sparkles has no Segoe Fluent twin).
        new("ai", "AI", "\uE945", window =>
        {
            UIElement? pane = null;
            CreateAI(window, ref pane);
            return pane;
        }),
    ];

    /// <summary>The pane with <paramref name="id"/> (ordinal, ignoring case); null when there is none.</summary>
    public static SettingsPane? Find(string? id) =>
        id is null ? null : All.FirstOrDefault(pane => string.Equals(pane.Id, id, StringComparison.OrdinalIgnoreCase));

    static partial void CreateGeneral(SettingsWindow window, ref UIElement? pane);

    static partial void CreateProfiles(SettingsWindow window, ref UIElement? pane);

    static partial void CreateSsh(SettingsWindow window, ref UIElement? pane);

    static partial void CreateIntegrations(SettingsWindow window, ref UIElement? pane);

    static partial void CreateAI(SettingsWindow window, ref UIElement? pane);
}

/// <summary>
/// Settings, one window for the app (owned by <see cref="WindowManager"/>, which opens it, re-activates it and closes it
/// with the last main window). Dark only, the main window's glass: the backdrop, a 48 epx header in the title bar (the
/// gear and "Settings", all of it a drag area), then the page sheet with the panes' list card (200 epx) and the selected
/// pane. A click on a row selects it at once; a pane not built yet shows a skeleton card in the same frame and is built
/// on the next turn, then kept (hidden while another pane shows), so it keeps its state and scroll, as on the Mac. The
/// shell wraps each pane in a vertical ScrollViewer: a pane is a column of cards that does not scroll by itself.
/// </summary>
internal sealed class SettingsWindow : Window
{
    /// <summary>The window's size as it opens, in epx (the Mac modal's widest, SettingsModalMetrics.maxWidth).</summary>
    private const double OpenWidth = 980;
    private const double OpenHeight = 680;

    /// <summary>The panes' list card (SettingsMetrics.sidebarWidth) and its rows (the vertical tabs' capsule rows).</summary>
    private const double SidebarWidth = 200;
    private const double RowHeight = 28;
    private const double RowSpacing = 4;

    /// <summary>The gap between a pane's cards (SettingsMetrics.cardSpacing).</summary>
    internal const double CardSpacing = 16;

    private readonly Grid _root = new();
    private readonly StackPanel _rows = new() { Spacing = RowSpacing };
    private readonly Grid _pages = new();
    private readonly UIElement _skeleton;
    private readonly Dictionary<string, (Border Capsule, Button Button)> _rowsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UIElement> _built = new(StringComparer.Ordinal);
    private readonly Brush _clear = new SolidColorBrush(Colors.Transparent);
    private readonly Brush _selectedFill = new SolidColorBrush(PaletteResources.Color("SelectedFillColor"));
    private readonly Brush _selectedBorder = new SolidColorBrush(PaletteResources.Color("SelectedBorderColor"));

    private Guid? _profileId;
    private bool _closed;

    /// <param name="manager">The app's windows; the panes reach the profiles through it.</param>
    /// <param name="pane">The pane to show first (an unknown id or null: General).</param>
    /// <param name="near">The main window it opens over: its display and scale place and size it.</param>
    internal SettingsWindow(WindowManager manager, string? pane, MainWindow near)
    {
        Manager = manager;
        Title = "Settings";
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        StyleCaptionButtons(AppWindow.TitleBar);

        if (MicaController.IsSupported())
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        else if (DesktopAcrylicController.IsSupported())
            SystemBackdrop = new DesktopAcrylicBackdrop();
        else
            _root.Background = PaletteResources.Brush("WindowBaseBrush");

        _skeleton = Skeleton();
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PaletteResources.Double("TitleBarHeight")) });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        FrameworkElement header = Header();
        _root.Children.Add(header);
        FrameworkElement sheet = Sheet();
        Grid.SetRow(sheet, 1);
        _root.Children.Add(sheet);
        Content = _root;
        // Nothing in the header takes input: all of it drags the window, as the system caption.
        SetTitleBar(header);

        Place(near);
        Closed += (_, _) => _closed = true;
        Select(pane);
    }

    /// <summary>The app's windows (preferences, recent repos, the profile library).</summary>
    internal WindowManager Manager { get; }

    /// <summary>The profiles every window shares.</summary>
    internal ProfileLibrary Profiles => Manager.ProfileLibrary;

    /// <summary>The id of the pane shown.</summary>
    internal string SelectedPane { get; private set; } = SettingsPanes.All[0].Id;

    /// <summary>The profile the Profiles, SSH and Integrations panes edit, shared so all show the same one
    /// (the Mac's <c>profileID</c> state of SettingsSidebarView); null for none picked yet.</summary>
    internal Guid? ProfileId
    {
        get => _profileId;
        set
        {
            if (_profileId == value)
                return;
            _profileId = value;
            ProfileIdChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary><see cref="ProfileId"/> changed. UI thread.</summary>
    internal event EventHandler? ProfileIdChanged;

    /// <summary>A pane was selected (its id), built already or not, before a new one is built; the AI pane reads its
    /// keys again when it is selected and stops its work when another one is (the Mac's onDisappear). UI
    /// thread.</summary>
    internal event EventHandler<string>? PaneShown;

    /// <summary>Shows pane <paramref name="id"/> (a row's click, Up/Down in the list, a pane's "show Profiles",
    /// <see cref="WindowManager.OpenSettings"/>): its row is highlighted and the pane, or its skeleton, shows in this
    /// call. Null or an unknown id keeps the pane shown.</summary>
    internal void Select(string? id)
    {
        if (SettingsPanes.Find(id) is not { } pane)
            pane = SettingsPanes.Find(SelectedPane) ?? SettingsPanes.All[0];
        SelectedPane = pane.Id;
        foreach (var (rowId, (capsule, button)) in _rowsById)
        {
            bool selected = string.Equals(rowId, pane.Id, StringComparison.Ordinal);
            capsule.Background = selected ? _selectedFill : _clear;
            capsule.BorderBrush = selected ? _selectedBorder : _clear;
            AutomationProperties.SetItemStatus(button, selected ? "Selected" : string.Empty);
        }

        foreach (var (pageId, page) in _built)
            page.Visibility = string.Equals(pageId, pane.Id, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
        PaneShown?.Invoke(this, pane.Id);
        if (_built.ContainsKey(pane.Id))
        {
            _skeleton.Visibility = Visibility.Collapsed;
            return;
        }

        // Building a pane may take longer than a frame: the skeleton shows in the click's frame, the pane on the next turn.
        _skeleton.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Build(pane));
    }

    /// <summary>Builds <paramref name="pane"/> once, and shows it when it is still the selected one.</summary>
    private void Build(SettingsPane pane)
    {
        if (_closed || _built.ContainsKey(pane.Id))
            return;
        UIElement content = pane.Create(this) ?? Placeholder(pane.Title);
        var page = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 8, 8),
            Content = content,
        };
        _built[pane.Id] = page;
        _pages.Children.Add(page);
        bool shown = string.Equals(SelectedPane, pane.Id, StringComparison.Ordinal);
        page.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (shown)
            _skeleton.Visibility = Visibility.Collapsed;
    }

    /// <summary>The header in the title bar (the Mac modal's header): the gear and "Settings".</summary>
    private static Grid Header()
    {
        var header = new Grid { Padding = new Thickness(20, 0, 0, 0), Background = new SolidColorBrush(Colors.Transparent) };
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(new FontIcon { Glyph = "", FontSize = 16, Opacity = 0.6 });
        var text = new TextBlock { Text = "Settings", FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(text, Microsoft.UI.Xaml.Automation.Peers.AutomationHeadingLevel.Level1);
        title.Children.Add(text);
        header.Children.Add(title);
        return header;
    }

    /// <summary>The page sheet (inset 8 from the window's sides and bottom, radius 22) with the panes' list card and the
    /// pane area.</summary>
    private Border Sheet()
    {
        double inset = PaletteResources.Double("SheetInset");
        var body = new Grid { ColumnSpacing = PaletteResources.Double("PanelGap") };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SidebarWidth) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        foreach (SettingsPane pane in SettingsPanes.All)
            _rows.Children.Add(Row(pane));
        _rows.KeyDown += OnRowsKeyDown;
        var sidebar = new Border
        {
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
            Padding = (Thickness)Application.Current.Resources["CardRowsPadding"],
            Child = _rows,
        };
        AutomationProperties.SetName(sidebar, "Settings sections");
        body.Children.Add(sidebar);

        _pages.Children.Add(_skeleton);
        Grid.SetColumn(_pages, 1);
        body.Children.Add(_pages);

        return new Border
        {
            Background = PaletteResources.Brush("SheetBrush"),
            CornerRadius = (CornerRadius)Application.Current.Resources["SheetCornerRadius"],
            Margin = new Thickness(inset, 0, inset, inset),
            Padding = new Thickness(inset),
            Child = body,
        };
    }

    /// <summary>A pane's row: a capsule button (icon and title) over the selection capsule, which <see cref="Select"/>
    /// fills.</summary>
    private Grid Row(SettingsPane pane)
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        label.Children.Add(new FontIcon { Glyph = pane.Glyph, FontSize = 14 });
        label.Children.Add(new TextBlock { Text = pane.Title, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        var button = new Button
        {
            Content = label,
            Height = RowHeight,
            Padding = new Thickness(10, 0, 10, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(RowHeight / 2),
        };
        TabStrip.StyleButton(button, _clear, PaletteResources.Brush("HoverFillBrush"), PaletteResources.Brush("PressedFillBrush"));
        AutomationProperties.SetName(button, pane.Title);
        button.Click += (_, _) => Select(pane.Id);
        var capsule = new Border
        {
            Background = _clear,
            BorderBrush = _clear,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(RowHeight / 2),
            IsHitTestVisible = false,
        };
        _rowsById[pane.Id] = (capsule, button);
        return new Grid { Children = { capsule, button } };
    }

    /// <summary>Up/Down in the list: the previous or next pane, stopping at the ends; the focus follows.</summary>
    private void OnRowsKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Up or VirtualKey.Down))
            return;
        IReadOnlyList<SettingsPane> all = SettingsPanes.All;
        int at = -1;
        for (int index = 0; index < all.Count; index++)
        {
            if (string.Equals(all[index].Id, SelectedPane, StringComparison.Ordinal))
                at = index;
        }

        int next = at + (e.Key == VirtualKey.Up ? -1 : 1);
        e.Handled = true;
        if (at < 0 || next < 0 || next >= all.Count)
            return;
        Select(all[next].Id);
        _rowsById[all[next].Id].Button.Focus(FocusState.Keyboard);
    }

    /// <summary>A pane's loading state: a card of capsule bars (SettingsSkeletonGroup), as tall as a few rows.</summary>
    private static Border Skeleton()
    {
        Brush fill = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor"));
        var bars = new StackPanel { Spacing = 14 };
        foreach (double width in new[] { 0.5, 0.8, 0.65 })
        {
            bars.Children.Add(new Border
            {
                Width = 360 * width,
                Height = 11,
                CornerRadius = new CornerRadius(5.5),
                Background = fill,
                HorizontalAlignment = HorizontalAlignment.Left,
            });
        }

        Border card = Card(bars);
        card.IsHitTestVisible = false;
        card.Margin = new Thickness(0, 0, 8, 0);
        AutomationProperties.SetAccessibilityView(card, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return card;
    }

    /// <summary>A pane whose content is not built in yet: a card that says so.</summary>
    private static Border Placeholder(string title) =>
        Card(new TextBlock
        {
            Text = $"{title} settings are not available in this build yet.",
            FontSize = 13,
            Opacity = 0.6,
            TextWrapping = TextWrapping.Wrap,
        });

    /// <summary>A card of a pane (GlassCard on the Mac): the sheet card's fill and edge, radius 14, padding 12.</summary>
    internal static Border Card(UIElement child) =>
        new()
        {
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
            Padding = (Thickness)Application.Current.Resources["CardPadding"],
            VerticalAlignment = VerticalAlignment.Top,
            Child = child,
        };

    /// <summary>Opens <see cref="OpenWidth"/> x <see cref="OpenHeight"/> epx (at <paramref name="near"/>'s scale),
    /// centered on <paramref name="near"/> and kept inside its display's work area.</summary>
    private void Place(MainWindow near)
    {
        double scale = near.Content?.XamlRoot?.RasterizationScale ?? 1;
        RectInt32 work = DisplayArea.GetFromWindowId(near.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        int width = Math.Min((int)Math.Round(OpenWidth * scale), work.Width);
        int height = Math.Min((int)Math.Round(OpenHeight * scale), work.Height);
        PointInt32 at = near.AppWindow.Position;
        SizeInt32 size = near.AppWindow.Size;
        int x = Math.Clamp(at.X + ((size.Width - width) / 2), work.X, work.X + work.Width - width);
        int y = Math.Clamp(at.Y + ((size.Height - height) / 2), work.Y, work.Y + work.Height - height);
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    /// <summary>The caption buttons as the main window's (MainWindow.StyleCaptionButtons), from the same palette keys.</summary>
    private static void StyleCaptionButtons(AppWindowTitleBar bar)
    {
        var foreground = PaletteResources.Color("CaptionForegroundColor");
        bar.ButtonBackgroundColor = Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Colors.Transparent;
        bar.ButtonHoverBackgroundColor = PaletteResources.Color("HoverFillColor");
        bar.ButtonPressedBackgroundColor = PaletteResources.Color("PressedFillColor");
        bar.ButtonForegroundColor = foreground;
        bar.ButtonHoverForegroundColor = foreground;
        bar.ButtonPressedForegroundColor = foreground;
        bar.ButtonInactiveForegroundColor = PaletteResources.Color("CaptionInactiveForegroundColor");
    }
}
