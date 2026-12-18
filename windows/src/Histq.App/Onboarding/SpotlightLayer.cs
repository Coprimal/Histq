// The tour's spotlight over a window: the whole window dimmed but a rounded hole and a blue ring around the stop's
// target, joined by a line to a popover (title, text, the stop's position, Skip, Back, Next / Done) placed below the
// target, else above, else to its right or left, and kept inside the window. Ported from
// App/Onboarding/SpotlightLayer.swift at dc864cb.
//
// Windows:
// - A child of MainWindow's RootGrid spanning its three rows (MainWindow.Spotlight), as the onboarding's card, which
//   MainWindow removes while the layer shows (the Mac hides its card during the tour's stops). Every pointer event is
//   taken, the hole's included: only the popover is live (Mac lines 2 and 124-127). The title bar's Passthrough rects
//   stay cleared meanwhile (TitleBar.BlocksInput), so only the caption buttons (and the bar's drag) take clicks.
// - Keys (the Mac's key monitor): Esc and Skip end the tour (Ended), Enter and Right go on (Next, Done on the last stop),
//   Left goes back; a focused button takes Enter itself (it clicks). Tab cycles the popover's buttons, and focus moving
//   to the window's content is refused, as under the card. Other keys go on to the window's refusals (Accelerators).
// - Rects are RootGrid's (SpotlightTargets.RectOf). The hole follows its target: any layout pass of the window (the
//   target's own LayoutUpdated, which XAML raises for every pass, a tab switch, a layout or tab position change) and
//   the window's or the popover's new size mark it stale, and the next Rendering reads RectOf again; a target that is
//   no longer shown leaves the scrim without a hole and the popover in the middle. Parts move only when a rect changed.
//   LayoutUpdated is hooked only while a stop shows, and only sets that flag. The WIP row, drawn on the graph's canvas,
//   is read on every frame while its stop shows (a canvas redraw makes no layout pass).
// - No move animation from one stop to the next, no icon chips or legend rows (the stops' API has none yet); the
//   command bar stays disabled under its hole (Accelerators' refusals, phase 3).
using Histq.App.Hosting;
using Histq.App.Shell;
using Histq.App.Theme;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using VirtualKey = Windows.System.VirtualKey;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace Histq.App.Onboarding;

/// <summary>
/// One window's tour spotlight (the Mac's <c>SpotlightLayer</c>): <see cref="Show"/> shows a stop and
/// <see cref="Hide"/> takes it down; the popover's buttons and keys raise <see cref="Back"/>, <see cref="Next"/>,
/// <see cref="Done"/> and <see cref="Ended"/>, and the tour's model answers with the next <see cref="Show"/> or
/// <see cref="Hide"/>. Made by <see cref="MainWindow.Spotlight"/>, which puts it in the window while
/// <see cref="IsShown"/>. UI thread.
/// </summary>
internal sealed partial class SpotlightLayer : Canvas
{
    private const double RingWidth = 2;
    private const double LineWidth = 1.5;

    /// <summary>The dot at the line's target end.</summary>
    private const double DotDiameter = 7;

    private const double PopoverWidth = 300;
    private const double PopoverInset = 14;

    private readonly MainWindow _window;
    private readonly FrameworkElement _root;
    private readonly XamlPath _scrim;
    private readonly Border _ring;
    private readonly Line _line;
    private readonly Ellipse _dot;
    private readonly Border _popover;
    private readonly TextBlock _title;
    private readonly TextBlock _message;
    private readonly TextBlock _position;
    private readonly Button _back;
    private readonly Button _next;

    private bool _renderingHooked;

    /// <summary>The window's, the title bar's and the popover's sizes the parts were last placed for.</summary>
    private Size _placedWindow;

    private double _placedBand;
    private Size _placedPopover;

    /// <param name="window">The window the layer covers; its content root (RootGrid) is the layer's space.</param>
    internal SpotlightLayer(MainWindow window)
    {
        _window = window;
        _root = (FrameworkElement)window.Content;
        Grid.SetRowSpan(this, 3);
        // Transparent, not null: the hole takes the pointer too.
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        _scrim = new XamlPath
        {
            Fill = new SolidColorBrush(PaletteResources.Color("SpotlightScrimColor")),
            IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(_scrim, AccessibilityView.Raw);
        Children.Add(_scrim);

        Brush accent = PaletteResources.Brush("BrandAccentBrush");
        _ring = new Border { BorderBrush = accent, BorderThickness = new Thickness(RingWidth), IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(_ring, AccessibilityView.Raw);
        Children.Add(_ring);
        _line = new Line
        {
            Stroke = accent,
            StrokeThickness = LineWidth,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false,
        };
        AutomationProperties.SetAccessibilityView(_line, AccessibilityView.Raw);
        Children.Add(_line);
        _dot = new Ellipse { Width = DotDiameter, Height = DotDiameter, Fill = accent, IsHitTestVisible = false };
        AutomationProperties.SetAccessibilityView(_dot, AccessibilityView.Raw);
        Children.Add(_dot);

        // The popover: the title with Skip, the text, then the stop's position with Back and Next.
        _popover = new Border
        {
            Width = PopoverWidth,
            CornerRadius = new CornerRadius(SpotlightPlacement.PopoverRadius),
            BorderThickness = new Thickness(1),
            BorderBrush = PaletteResources.Brush("RaisedRimBrush"),
            Background = new SolidColorBrush(PaletteResources.Color("SheetCardOpaqueColor")),
            Padding = new Thickness(PopoverInset),
            TabFocusNavigation = KeyboardNavigationMode.Cycle,
        };
        AutomationProperties.SetName(_popover, "Tour");
        var stack = new StackPanel { Spacing = 8 };
        _popover.Child = stack;

        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // Plain text: the copy is the app's own.
        _title = new TextBlock
        {
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetHeadingLevel(_title, AutomationHeadingLevel.Level1);
        header.Children.Add(_title);
        Button skip = PrUi.TextButton("Skip");
        AutomationProperties.SetName(skip, "Skip tour");
        skip.VerticalAlignment = VerticalAlignment.Top;
        skip.Click += (_, _) => Ended?.Invoke();
        Grid.SetColumn(skip, 1);
        header.Children.Add(skip);
        stack.Children.Add(header);

        _message = new TextBlock
        {
            FontSize = 13,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            TextWrapping = TextWrapping.Wrap,
        };
        stack.Children.Add(_message);

        var controls = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _position = new TextBlock
        {
            FontSize = 13,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        controls.Children.Add(_position);
        _back = PrUi.TextButton("Back");
        _back.Click += (_, _) => Back?.Invoke();
        Grid.SetColumn(_back, 1);
        controls.Children.Add(_back);
        _next = PrUi.TextButton("Next", prominent: true);
        _next.Click += (_, _) => GoOn();
        Grid.SetColumn(_next, 2);
        controls.Children.Add(_next);
        stack.Children.Add(controls);
        Children.Add(_popover);

        // Nothing under the layer reacts to the pointer, the hole included: the events stop here.
        PointerPressed += Swallow;
        PointerReleased += Swallow;
        PointerWheelChanged += Swallow;
        RightTapped += (_, e) => e.Handled = true;
        DoubleTapped += (_, e) => e.Handled = true;
        ContextRequested += (_, e) => e.Handled = true;

        KeyDown += OnKeyDown;
        Loaded += (_, _) => TakeFocus();
        // Rendering is static: a closed window's layer must not stay hooked.
        window.Closed += (_, _) => Unhook();
    }

    /// <summary>The popover's Back (or Left).</summary>
    internal event Action? Back;

    /// <summary>The popover's Next (or Enter, Right) on any stop but the last.</summary>
    internal event Action? Next;

    /// <summary>The popover's Done (or Enter, Right) on the last stop.</summary>
    internal event Action? Done;

    /// <summary>Esc or the popover's Skip: the tour ends here.</summary>
    internal event Action? Ended;

    /// <summary><see cref="IsShown"/> changed: MainWindow puts the layer in the window or takes it out (and the
    /// onboarding's card the other way).</summary>
    internal event Action? ShownChanged;

    /// <summary>A stop shows.</summary>
    internal bool IsShown { get; private set; }

    /// <summary>The shown stop's target; null for a stop without one.</summary>
    internal SpotlightTarget? Target { get; private set; }

    /// <summary>The shown stop's index, from 0, and the tour's stop count.</summary>
    internal int Index { get; private set; }

    internal int Count { get; private set; }

    /// <summary>Where the target is (RectOf) as the parts were last placed; null when it is not shown.</summary>
    internal Rect? TargetRect { get; private set; }

    /// <summary>The hole (the target inflated by the padding, the ring's bounds); null without a target shown.</summary>
    internal Rect? HoleRect { get; private set; }

    /// <summary>The popover's bounds, in RootGrid coordinates.</summary>
    internal Rect PopoverRect { get; private set; }

    /// <summary>
    /// Shows a stop in this call (the click's frame): its <paramref name="title"/> and <paramref name="text"/>, the
    /// hole around <paramref name="target"/> (none for null or a target not shown), its position
    /// (<paramref name="index"/> from 0 of <paramref name="count"/>; the last one has Done). The hole is read again
    /// after the next layout pass, so a stop's selection (made just before) is framed once laid out. The popover's
    /// primary button takes the keyboard.
    /// </summary>
    internal void Show(string title, string text, SpotlightTarget? target, int index, int count)
    {
        _title.Text = title;
        _message.Text = text;
        Target = target;
        Index = index;
        Count = count;
        int position = index + 1;
        _position.Text = $"{position} of {count}";
        AutomationProperties.SetName(_position, $"Stop {position} of {count}");
        string next = IsLast ? "Done" : "Next";
        _next.Content = next;
        AutomationProperties.SetName(_next, next);
        AutomationProperties.SetName(_popover, title);

        if (!IsShown)
        {
            IsShown = true;
            _root.GettingFocus += OnRootGettingFocus;
            LayoutUpdated += OnLayoutUpdated;
            SizeChanged += OnSizeChanged;
            _popover.SizeChanged += OnSizeChanged;
            ShownChanged?.Invoke();
        }

        Place(force: true);
        MarkStale();
        if (IsLoaded)
            DispatcherQueue.TryEnqueue(TakeFocus);
    }

    /// <summary>Takes the layer down (the tour moved on or ended); raises nothing but <see cref="ShownChanged"/>.</summary>
    internal void Hide()
    {
        if (!IsShown)
            return;
        IsShown = false;
        Unhook();
        TargetRect = null;
        HoleRect = null;
        ShownChanged?.Invoke();
    }

    /// <summary>The popover's primary button (Next, Done) takes the keyboard, else its first control; nothing while
    /// hidden.</summary>
    internal void TakeFocus()
    {
        if (!IsShown || XamlRoot is null)
            return;
        if (_next.Focus(FocusState.Programmatic))
            return;
        (FocusManager.FindFirstFocusableElement(_popover) as Control)?.Focus(FocusState.Programmatic);
    }

    private bool IsLast => Index >= Count - 1;

    private void GoOn()
    {
        if (IsLast)
            Done?.Invoke();
        else
            Next?.Invoke();
    }

    private void Unhook()
    {
        _root.GettingFocus -= OnRootGettingFocus;
        LayoutUpdated -= OnLayoutUpdated;
        SizeChanged -= OnSizeChanged;
        _popover.SizeChanged -= OnSizeChanged;
        if (_renderingHooked)
        {
            CompositionTarget.Rendering -= OnRendering;
            _renderingHooked = false;
        }
    }

    // Following the target.

    private void OnLayoutUpdated(object? sender, object e) => MarkStale();

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => MarkStale();

    /// <summary>The hole is read again on the next Rendering (once, however many changes came before).</summary>
    private void MarkStale()
    {
        if (!IsShown || _renderingHooked)
            return;
        _renderingHooked = true;
        CompositionTarget.Rendering += OnRendering;
    }

    /// <summary>Reads the hole again. The graph's WIP row is drawn on a canvas, which can move it (a scroll, a reload)
    /// with a redraw and no layout pass: on that stop the hole is read on every frame (one rect compare when nothing
    /// moved).</summary>
    private void OnRendering(object? sender, object e)
    {
        if (Target != SpotlightTarget.WipRow)
        {
            CompositionTarget.Rendering -= OnRendering;
            _renderingHooked = false;
        }

        Place(force: false);
    }

    /// <summary>
    /// Places the scrim, the ring, the line and the popover for the target's rect now. Unless forced, nothing moves when
    /// the rect and the sizes are those of the last placement, so the layout pass a move makes ends the loop.
    /// </summary>
    private void Place(bool force)
    {
        if (!IsShown)
            return;
        Rect? target = Target is { } shown ? SpotlightTargets.RectOf(shown, _window) : null;
        var window = new Size(_root.ActualWidth, _root.ActualHeight);
        double band = _window.SpotlightTitleBar.ActualHeight;
        // As the Canvas measures it, so this measure changes nothing for the next layout pass.
        _popover.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Size popover = _popover.DesiredSize;
        if (!force && Nullable.Equals(target, TargetRect) && window.Equals(_placedWindow) && band.Equals(_placedBand)
            && popover.Equals(_placedPopover))
            return;
        TargetRect = target;
        _placedWindow = window;
        _placedBand = band;
        _placedPopover = popover;

        bool capsule = Target is { } item && _window.CommandBar.SpotlightItem(item) is not null;
        SpotlightPlacement placement = SpotlightPlacement.Make(target, capsule, window, band, popover);
        HoleRect = placement.Hole;
        PopoverRect = placement.Popover;

        var dim = new GeometryGroup { FillRule = FillRule.EvenOdd };
        dim.Children.Add(new RectangleGeometry { Rect = new Rect(0, 0, window.Width, window.Height) });
        if (placement.Hole is { } hole)
            dim.Children.Add(SheetTabShape.RoundedRect(hole, placement.Radius));
        _scrim.Data = dim;

        if (placement.Hole is { } ring)
        {
            _ring.Visibility = Visibility.Visible;
            _ring.Width = ring.Width;
            _ring.Height = ring.Height;
            _ring.CornerRadius = new CornerRadius(placement.Radius);
            SetLeft(_ring, ring.X);
            SetTop(_ring, ring.Y);
        }
        else
        {
            _ring.Visibility = Visibility.Collapsed;
        }

        if (placement.Line is { } line)
        {
            _line.Visibility = Visibility.Visible;
            _dot.Visibility = Visibility.Visible;
            _line.X1 = line.From.X;
            _line.Y1 = line.From.Y;
            _line.X2 = line.To.X;
            _line.Y2 = line.To.Y;
            SetLeft(_dot, line.To.X - DotDiameter / 2);
            SetTop(_dot, line.To.Y - DotDiameter / 2);
        }
        else
        {
            _line.Visibility = Visibility.Collapsed;
            _dot.Visibility = Visibility.Collapsed;
        }

        SetLeft(_popover, placement.Popover.X);
        SetTop(_popover, placement.Popover.Y);
    }

    // Keys and focus.

    /// <summary>Esc = end the tour, Enter and Right = Next (Done on the last stop), Left = Back; repeats are ignored. A
    /// focused button takes Enter itself (Back clicks Back), so only what it leaves reaches here.</summary>
    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!IsShown || e.KeyStatus.WasKeyDown)
            return;
        switch (e.Key)
        {
            case VirtualKey.Enter:
            case VirtualKey.Right:
                GoOn();
                break;
            case VirtualKey.Left:
                Back?.Invoke();
                break;
            case VirtualKey.Escape:
                Ended?.Invoke();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>Focus may not go to the window's content under the layer (a stop's selection, a tab that opens): only to
    /// the popover, or to a popup (a dialog), which is not under the window's root. As the onboarding's card.</summary>
    private void OnRootGettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        if (IsShown && args.NewFocusedElement is DependencyObject target && IsUnderLayer(target) == false)
            args.TryCancel();
    }

    /// <summary>Whether <paramref name="element"/> is in this layer's tree (true) or elsewhere under the window's root
    /// (false); null for an element in a popup, whose tree ends outside the root.</summary>
    private bool? IsUnderLayer(DependencyObject element)
    {
        for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, this))
                return true;
            if (ReferenceEquals(node, _root))
                return false;
        }

        return null;
    }

    private static void Swallow(object sender, PointerRoutedEventArgs e) => e.Handled = true;
}

/// <summary>
/// Where a spotlight's parts go for a target at <c>anchor</c> (null: not shown) in a window of a size, under a title
/// bar band (the Mac's <c>SpotlightLayout</c>): the hole and its corner, the popover, and the line between them.
/// </summary>
internal readonly record struct SpotlightPlacement(Rect? Hole, double Radius, Rect Popover, SpotlightPlacement.Link? Line)
{
    /// <summary>The line from the popover's facing edge to the hole's.</summary>
    internal readonly record struct Link(Point From, Point To);

    private enum Side
    {
        Below,
        Above,
        Right,
        Left,
    }

    /// <summary>The popover's corner; the line keeps off it.</summary>
    internal const double PopoverRadius = 14;

    /// <summary>Between the target and the hole (and its ring); internal for the tour probe (QaOnboardingRun).</summary>
    internal const double HolePadding = 8;

    /// <summary>A card's corner (CardCornerRadius): the hole around a panel is this plus the padding.</summary>
    private const double CardRadius = 14;

    /// <summary>Between the ring and the popover: the line's length when they face each other.</summary>
    private const double Gap = 28;

    /// <summary>The popover's distance from the window's edges at least (the Mac's ModalMetrics.margin).</summary>
    private const double EdgeMargin = 24;

    /// <param name="anchor">The target's rect, in the window's coordinates; null when not shown.</param>
    /// <param name="capsule">A command bar item: a capsule hole, else a card's corner.</param>
    /// <param name="window">The window's size.</param>
    /// <param name="band">The title bar's height: the popover stays under it (the caption buttons are there).</param>
    /// <param name="popover">The popover's size.</param>
    internal static SpotlightPlacement Make(Rect? anchor, bool capsule, Size window, double band, Size popover)
    {
        double top = Math.Max(band, EdgeMargin);
        var bounds = new Rect(
            EdgeMargin, top, Math.Max(window.Width - 2 * EdgeMargin, 0), Math.Max(window.Height - top - EdgeMargin, 0));
        if (anchor is not { } target)
        {
            // Not shown: the popover alone, in the middle.
            var middle = new Rect(
                bounds.X + bounds.Width / 2 - popover.Width / 2, bounds.Y + bounds.Height / 2 - popover.Height / 2,
                popover.Width, popover.Height);
            return new SpotlightPlacement(null, 0, Clamped(middle, bounds), null);
        }

        var hole = new Rect(
            target.X - HolePadding, target.Y - HolePadding, target.Width + 2 * HolePadding,
            target.Height + 2 * HolePadding);
        double radius = Math.Min(
            capsule ? hole.Height / 2 : CardRadius + HolePadding, Math.Min(hole.Width, hole.Height) / 2);
        if (Place(popover, hole, bounds) is not { } placed)
        {
            // No side has room (a target nearly the window's size): the popover inside it, at its bottom, no line.
            var inside = new Rect(
                hole.X + hole.Width / 2 - popover.Width / 2, hole.Y + hole.Height - popover.Height - EdgeMargin,
                popover.Width, popover.Height);
            return new SpotlightPlacement(hole, radius, Clamped(inside, bounds), null);
        }

        (Side side, Rect frame) = placed;
        return new SpotlightPlacement(hole, radius, frame, Connect(frame, hole, side, radius));
    }

    /// <summary>The first side of <paramref name="target"/> where the popover fits in <paramref name="bounds"/>: below,
    /// above, right, then left, clamped along the other axis; null when none.</summary>
    private static (Side, Rect)? Place(Size size, Rect target, Rect bounds)
    {
        double centeredX = target.X + target.Width / 2 - size.Width / 2;
        double centeredY = target.Y + target.Height / 2 - size.Height / 2;
        (Side, Rect)[] candidates =
        [
            (Side.Below, new Rect(centeredX, target.Y + target.Height + Gap, size.Width, size.Height)),
            (Side.Above, new Rect(centeredX, target.Y - Gap - size.Height, size.Width, size.Height)),
            (Side.Right, new Rect(target.X + target.Width + Gap, centeredY, size.Width, size.Height)),
            (Side.Left, new Rect(target.X - Gap - size.Width, centeredY, size.Width, size.Height)),
        ];
        foreach ((Side side, Rect frame) in candidates)
        {
            bool fits = side is Side.Below or Side.Above
                ? frame.Y >= bounds.Y && frame.Y + frame.Height <= bounds.Y + bounds.Height
                  && size.Width <= bounds.Width
                : frame.X >= bounds.X && frame.X + frame.Width <= bounds.X + bounds.Width
                  && size.Height <= bounds.Height;
            if (fits)
                return (side, Clamped(frame, bounds));
        }

        return null;
    }

    /// <summary><paramref name="frame"/> moved inside <paramref name="bounds"/> (its top-left edge wins when it is
    /// bigger).</summary>
    private static Rect Clamped(Rect frame, Rect bounds)
    {
        double x = Math.Max(Math.Min(frame.X, bounds.X + bounds.Width - frame.Width), bounds.X);
        double y = Math.Max(Math.Min(frame.Y, bounds.Y + bounds.Height - frame.Height), bounds.Y);
        return new Rect(x, y, frame.Width, frame.Height);
    }

    /// <summary>From the popover's edge facing the target to the target's facing edge, kept off both rounded
    /// corners.</summary>
    private static Link Connect(Rect popover, Rect target, Side side, double targetRadius)
    {
        static double Clamp(double value, double low, double high) =>
            low > high ? (low + high) / 2 : Math.Min(Math.Max(value, low), high);
        double targetInset = Math.Min(targetRadius, Math.Min(target.Width, target.Height) / 2);
        double targetMidX = target.X + target.Width / 2;
        double targetMidY = target.Y + target.Height / 2;
        switch (side)
        {
            case Side.Below:
            case Side.Above:
            {
                double x = Clamp(targetMidX, popover.X + PopoverRadius, popover.X + popover.Width - PopoverRadius);
                double toX = Clamp(x, target.X + targetInset, target.X + target.Width - targetInset);
                return side == Side.Below
                    ? new Link(new Point(x, popover.Y), new Point(toX, target.Y + target.Height))
                    : new Link(new Point(x, popover.Y + popover.Height), new Point(toX, target.Y));
            }

            default:
            {
                double y = Clamp(targetMidY, popover.Y + PopoverRadius, popover.Y + popover.Height - PopoverRadius);
                double toY = Clamp(y, target.Y + targetInset, target.Y + target.Height - targetInset);
                return side == Side.Right
                    ? new Link(new Point(popover.X, y), new Point(target.X + target.Width, toY))
                    : new Link(new Point(popover.X + popover.Width, y), new Point(target.X, toY));
            }
        }
    }
}
