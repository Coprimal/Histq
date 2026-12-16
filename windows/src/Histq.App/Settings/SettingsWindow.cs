// The Settings window (task 7.1), ported from the Settings modal of App/SettingsSidebarView.swift at 24127bc: a header
// with the title, then the panes' list in a card on the left and the selected pane's cards on the right. On the Mac it
// is a modal over the window; here it is one window for the app (WindowManager.OpenSettings), so it never blocks the
// main windows. Its close button, search field and command palette tip are not ported.
// Reveal (M9 task 12.3, the AI chat's Show / Open in Settings, then M11's search) is ported from WindowModel.swift at
// ee39bcc (revealSetting, 2129-2140; settingsReveal, 184-190) and SettingsSearchReveal / SettingsSearchAnchor of
// SettingsSearch.swift at ee39bcc: the page opens, scrolls to the row (a group to its top) and a soft accent fill shows
// over it, then fades out.
// Windows: the fill is drawn over the row (a layer above the page's cards), not behind it; with Windows' animation
// effects off the scroll jumps and the fill goes without a fade, as the Mac's reduced motion skips the scroll's.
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
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI.ViewManagement;

namespace Histq.App.Settings;

/// <summary>A pane of Settings: its id (the Mac's <c>SettingsSection</c> raw value, also <c>-HistqOpenSettings</c>'s
/// value), the title and glyph of its row, and the factory that builds its content once, on its first select (null:
/// not built in yet, a placeholder card shows).</summary>
internal sealed record SettingsPane(string Id, string Title, string Glyph, Func<SettingsWindow, UIElement?> Create);

/// <summary>
/// The panes, in the Mac's order (general, appearance, profiles, ssh, integrations, ai, terminal); General, Profiles,
/// SSH and Integrations (M8), AI (M9) and Terminal (M10) for now; M11 adds the others at their places (a row in
/// <see cref="All"/> and its hook declared here). A declared pane's file builds it by implementing its hook (one
/// implementation per hook) in this partial class, so filling General, Profiles, SSH or Integrations never touches the
/// shell:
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
        // M10 task 5.2: Settings › Terminal (TerminalPane.cs), after AI as on the Mac; its glyph is CommandPrompt, the
        // command bar's Terminal toggle's.
        new("terminal", "Terminal", "\uE756", window =>
        {
            UIElement? pane = null;
            CreateTerminal(window, ref pane);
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

    static partial void CreateTerminal(SettingsWindow window, ref UIElement? pane);
}

/// <summary>A pane whose rows <see cref="SettingsWindow.Reveal"/> scrolls to and flashes: its rows tagged with ids (the
/// AI chat's catalog ids) and its groups found by their titles. A pane that is not one reveals at pane level. UI
/// thread.</summary>
internal interface ISettingsRevealPane
{
    /// <summary>The pane shows its rows (its preferences are read); a reveal waits for <see cref="ContentShown"/>
    /// until then.</summary>
    bool IsContentShown { get; }

    /// <summary><see cref="IsContentShown"/> turned true.</summary>
    event EventHandler? ContentShown;

    /// <summary>The row tagged <paramref name="rowId"/>; null for an id the pane does not have.</summary>
    FrameworkElement? RevealRow(string rowId);

    /// <summary>The group titled <paramref name="title"/> as the page shows it now; null for none.</summary>
    FrameworkElement? RevealGroup(string title);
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

    /// <summary>The reveal's fill (SettingsSearchAnchor): accent at 0.22, radius 8, around a row by 8 x 6 epx and a group
    /// by 4; shown at once, held 0.7 s, then faded out in 1.2 s.</summary>
    private const double FlashOpacity = 0.22;
    private static readonly TimeSpan FlashHold = TimeSpan.FromSeconds(0.7);
    private static readonly TimeSpan FlashFade = TimeSpan.FromSeconds(1.2);

    /// <summary>The gap between a pane's cards (SettingsMetrics.cardSpacing).</summary>
    internal const double CardSpacing = 16;

    private readonly Grid _root = new();
    private readonly StackPanel _rows = new() { Spacing = RowSpacing };
    private readonly Grid _pages = new();
    private readonly UIElement _skeleton;
    private readonly Dictionary<string, (Border Capsule, Button Button)> _rowsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BuiltPane> _built = new(StringComparer.Ordinal);
    private readonly UISettings _uiSettings = new();
    private readonly Brush _clear = new SolidColorBrush(Colors.Transparent);
    private readonly Brush _selectedFill = new SolidColorBrush(PaletteResources.Color("SelectedFillColor"));
    private readonly Brush _selectedBorder = new SolidColorBrush(PaletteResources.Color("SelectedBorderColor"));

    private Guid? _profileId;
    private bool _closed;

    /// <summary>The reveal waiting for its page to be built, read and laid out; dropped by any other select.</summary>
    private PendingReveal? _reveal;

    /// <summary>The reveal's fill showing (on any page), and its fade or, with animations off, its timer.</summary>
    private Border? _flashFill;
    private Storyboard? _flashRun;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _flashTimer;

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
        Closed += (_, _) =>
        {
            _closed = true;
            DropReveal();
            StopFlash();
        };
        Select(pane);
    }

    /// <summary>A built pane: its scroller, its content and the layer over it the reveal's fill is drawn in.</summary>
    private sealed record BuiltPane(ScrollViewer Scroll, UIElement Content, Grid Host, Canvas Flash);

    /// <summary>What a reveal looks for: the row <paramref name="RowId"/>, else the group <paramref name="Group"/>, else
    /// the page.</summary>
    private sealed record PendingReveal(string PaneId, string? RowId, string? Group);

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
    /// call. Null or an unknown id keeps the pane shown. A reveal still waiting for its row is dropped.</summary>
    internal void Select(string? id)
    {
        DropReveal();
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
            page.Scroll.Visibility = string.Equals(pageId, pane.Id, StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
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
        // The reveal's fill is drawn in a layer over the content, so it scrolls with it and takes no click.
        var flash = new Canvas { IsHitTestVisible = false };
        var host = new Grid { Children = { content, flash } };
        var page = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(0, 0, 8, 8),
            Content = host,
        };
        _built[pane.Id] = new BuiltPane(page, content, host, flash);
        _pages.Children.Add(page);
        bool shown = string.Equals(SelectedPane, pane.Id, StringComparison.Ordinal);
        page.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (shown)
            _skeleton.Visibility = Visibility.Collapsed;
        if (content is ISettingsRevealPane revealable)
            revealable.ContentShown += (_, _) => QueueReveal();
        QueueReveal();
    }

    // MARK: Reveal

    /// <summary>
    /// Shows pane <paramref name="paneId"/> (as <see cref="Select"/>, in this call), then, once the pane is built, has
    /// read its values and is laid out, scrolls to the row tagged <paramref name="rowId"/> (centered) and flashes it
    /// once. A row the page does not show now (another provider's, a hidden one) falls back to the group titled
    /// <paramref name="group"/> (scrolled to its top), and that to the page (scrolled to its top, nothing flashed); so
    /// does a pane whose rows are not tagged (<see cref="ISettingsRevealPane"/>). Each call flashes again; a select
    /// before the row shows (a sidebar click, another reveal) or the window's close drops it. The AI chat's Show / Open
    /// in Settings (<see cref="WindowManager.RevealSetting"/>), and M11's settings search. UI thread.
    /// </summary>
    internal void Reveal(string paneId, string? rowId, string? group = null)
    {
        Select(paneId);
        if (SettingsPanes.Find(paneId) is null)
        {
            QaReveal(new PendingReveal(paneId, rowId, group), paneShown: false, level: "none", flashed: false);
            return;
        }

        _reveal = new PendingReveal(SelectedPane, rowId, group);
        QueueReveal();
    }

    /// <summary>Tries the pending reveal on a later turn, after the layout the change that called it causes (a pane
    /// built, its rows shown).</summary>
    private void QueueReveal()
    {
        if (_reveal is not null && !_closed)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, TryReveal);
    }

    /// <summary>The pending reveal, once its page is built and shows its rows: scrolled to and flashed.</summary>
    private void TryReveal()
    {
        if (_closed || _reveal is not { } reveal || !_built.TryGetValue(reveal.PaneId, out BuiltPane? page))
            return;
        var revealable = page.Content as ISettingsRevealPane;
        if (revealable is { IsContentShown: false })
            return;
        _reveal = null;
        // Laid out now (at most one pass, once per reveal), so the row's place is known.
        page.Scroll.UpdateLayout();
        FrameworkElement? target = null;
        string level = "pane";
        if (revealable is not null)
        {
            if (reveal.RowId is { } rowId && Showing(revealable.RevealRow(rowId), page.Host) is { } row)
                (target, level) = (row, "row");
            else if (reveal.Group is { } title && Showing(revealable.RevealGroup(title), page.Host) is { } groupElement)
                (target, level) = (groupElement, "group");
        }

        bool animate = _uiSettings.AnimationsEnabled;
        bool paneShown = page.Scroll.Visibility == Visibility.Visible
                         && string.Equals(SelectedPane, reveal.PaneId, StringComparison.Ordinal);
        if (target is null)
        {
            page.Scroll.ChangeView(null, 0, null, !animate);
            QaReveal(reveal, paneShown, level, flashed: false);
            return;
        }

        Point at = target.TransformToVisual(page.Host).TransformPoint(new Point(0, 0));
        bool isRow = level == "row";
        double offset = isRow ? at.Y - ((page.Scroll.ViewportHeight - target.ActualHeight) / 2) : at.Y;
        page.Scroll.ChangeView(null, Math.Clamp(offset, 0, Math.Max(0, page.Scroll.ScrollableHeight)), null, !animate);
        Flash(page.Flash, at, target, isRow, animate);
        QaReveal(reveal, paneShown, level, flashed: true);
    }

    /// <summary><paramref name="element"/> when it shows on its page now (it and every parent up to
    /// <paramref name="host"/> visible, and laid out); else null.</summary>
    private static FrameworkElement? Showing(FrameworkElement? element, UIElement host)
    {
        if (element is null || element.ActualHeight <= 0 || element.ActualWidth <= 0)
            return null;
        DependencyObject? at = element;
        for (; at is not null && !ReferenceEquals(at, host); at = VisualTreeHelper.GetParent(at))
        {
            if (at is UIElement { Visibility: not Visibility.Visible })
                return null;
        }

        // Not on this page at all: nothing to show.
        return at is null ? null : element;
    }

    /// <summary>The fill over <paramref name="target"/> (at <paramref name="at"/> in the page): shown at once, held, then
    /// faded out and taken away; with animations off it shows as long, then goes at once (a one-shot timer, no
    /// storyboard). A new flash replaces the one showing, on whichever page. Only its opacity runs, on the
    /// compositor.</summary>
    private void Flash(Canvas layer, Point at, FrameworkElement target, bool isRow, bool animate)
    {
        StopFlash();
        double dx = isRow ? 8 : 4;
        double dy = isRow ? 6 : 4;
        var fill = new Border
        {
            Width = target.ActualWidth + (2 * dx),
            Height = target.ActualHeight + (2 * dy),
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(PaletteResources.Color("BrandAccentColor")) { Opacity = FlashOpacity },
            IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(fill, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        Canvas.SetLeft(fill, at.X - dx);
        Canvas.SetTop(fill, at.Y - dy);
        layer.Children.Add(fill);
        _flashFill = fill;
        if (!animate)
        {
            if (_flashTimer is null)
            {
                _flashTimer = DispatcherQueue.CreateTimer();
                _flashTimer.IsRepeating = false;
                _flashTimer.Tick += (_, _) => StopFlash();
            }

            _flashTimer.Interval = FlashHold + FlashFade;
            _flashTimer.Start();
            return;
        }

        var fade = new DoubleAnimationUsingKeyFrames();
        fade.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = 1 });
        fade.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(FlashHold), Value = 1 });
        fade.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = KeyTime.FromTimeSpan(FlashHold + FlashFade),
            Value = 0,
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        });
        Storyboard.SetTarget(fade, fill);
        Storyboard.SetTargetProperty(fade, "Opacity");
        var run = new Storyboard();
        run.Children.Add(fade);
        run.Completed += (_, _) =>
        {
            if (ReferenceEquals(_flashRun, run))
                StopFlash();
        };
        _flashRun = run;
        run.Begin();
    }

    /// <summary>Takes the reveal's fill away (its fade or timer stopped), on whichever page it shows.</summary>
    private void StopFlash()
    {
        _flashTimer?.Stop();
        Storyboard? run = _flashRun;
        _flashRun = null;
        run?.Stop();
        if (_flashFill is { Parent: Panel layer } fill)
            layer.Children.Remove(fill);
        _flashFill = null;
    }

    /// <summary>A pending reveal is dropped (another select, the window closed).</summary>
    private void DropReveal()
    {
        if (_reveal is not { } reveal)
            return;
        _reveal = null;
        QaReveal(reveal, paneShown: false, level: "dropped", flashed: false);
    }

#if HISTQ_QA
    /// <summary>QA: pane <paramref name="id"/> is selected and shows, built (its page visible) or as the
    /// skeleton.</summary>
    internal bool QaShowsPane(string id) =>
        string.Equals(SelectedPane, id, StringComparison.Ordinal)
        && (_built.TryGetValue(id, out BuiltPane? page) ? page.Scroll.Visibility == Visibility.Visible
            : _skeleton.Visibility == Visibility.Visible);

    /// <summary>How a reveal ended, once per <see cref="Reveal"/>: its page shown, the level it landed at ("row",
    /// "group", "pane"; "none" for an unknown pane, "dropped" when another select or the close came first) and whether
    /// the fill showed.</summary>
    internal sealed record QaRevealResult(
        string PaneId, string? RowId, string? Group, bool PaneShown, string Level, bool Flashed);

    /// <summary>A reveal ended (UI thread): the run's grader reads it.</summary>
    internal static event Action<QaRevealResult>? QaRevealed;

    private static void QaReveal(PendingReveal reveal, bool paneShown, string level, bool flashed) =>
        QaRevealed?.Invoke(new QaRevealResult(reveal.PaneId, reveal.RowId, reveal.Group, paneShown, level, flashed));
#else
    private static void QaReveal(PendingReveal reveal, bool paneShown, string level, bool flashed)
    {
    }
#endif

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
