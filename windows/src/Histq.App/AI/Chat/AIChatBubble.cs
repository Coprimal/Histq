// The AI chat's floating bubble (ported from Dblore's `AIBubbleOverlay` and `AIBubbleLayout`): the logo (a black and
// white sphere with sparkles) on the bottom edge of the graph column, dragged sideways to move it (a move under 4 epx is
// a click, which opens or closes the card), and the chat card above it, centered on the logo, kept between the margins
// and resized from its leading, trailing and top edges. The logo's place and the card's size are shared by all tabs and
// saved only when a drag ends. Only the logo and the card take clicks: the empty space passes them to the panels
// underneath. Hovering the logo shows an x badge that hides the bubble (logo and card) in every tab until anything that
// opens the chat shows it again. Ported from AIChatBubble.swift at ee39bcc (the black and white orb of 20eac71).
//
// Windows:
// - The bubble is a Canvas over the graph column (RepoLayoutView puts it there): a Canvas measures to nothing, so the
//   layout's sizes never change, and with no background its empty space is not hit-testable.
// - The logo is a Button (keyboard and UI Automation Invoke toggle the card), its press and drag read from the pointer
//   events with handled events too; a drag suppresses the click its release would raise.
// - The card (AIChatPanel) is made the first time it opens, in that click's call, and shows and hides without a scale
//   animation: it is there in the click's frame. The sphere's shadows are left out (no blur under a WinUI element without
//   a composition layer); the sparkles are drawn as paths (Segoe Fluent has no sparkles glyph).
// - The shared place and size are read from the preferences once, when the first bubble is made (as the layout reads
//   its file list mode), never in a pointer handler; a drag's end writes them through WindowManager.SetPreference and
//   every bubble follows at once.
using Histq.App.Hosting;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.AI.Chat;

/// <summary>One tab's chat bubble and card, over its graph column. UI thread.</summary>
internal sealed partial class AIChatBubble : Canvas
{
    /// <summary>A move under this is a click, not a drag.</summary>
    private const double DragThreshold = 4;

    /// <summary>An edge's press resizes only once it moved this far along its axis (the Mac's
    /// DragGesture(minimumDistance: 1)): a click saves nothing.</summary>
    private const double ResizeThreshold = 1;

    private const double Radius = BubbleLayout.LogoSize / 2;

    // Shared by every tab: the logo's place (a 0...1 fraction), the card's saved size (0: the default), read once.
    private static bool s_geometryRead;
    private static double s_position = 1;
    private static double s_width;
    private static double s_height;

    /// <summary>A drag's end changed the shared place or size: every bubble lays out again.</summary>
    private static event Action? GeometryChanged;

    private readonly WindowManager _manager;
    private readonly AIChatModel _model;
    private readonly AISetup _setup = AISetup.Shared;
    private readonly Button _logo;
    private readonly ScaleTransform _logoScale;
    private readonly Ellipse _openBody;
    private readonly Button _badge;
    private readonly ResizeEdge _leading;
    private readonly ResizeEdge _trailing;
    private readonly ResizeEdge _top;
    private AIChatPanel? _card;
    private bool _cardShown;
    private bool _released;

    // The logo's drag: where the press began (null: no press), the live sideways offset, and whether it moved enough.
    private Point? _press;
    private double _dragOffset;
    private bool _dragging;

    /// <summary>The press became a drag: the click its release raises is not a toggle.</summary>
    private bool _suppressClick;
    private bool _hoverLogo;
    private bool _hoverBadge;

    // The card's live resize: the dragged edge, where it began, whether it moved past ResizeThreshold, and the epx
    // added to the saved width / height.
    private (ResizeEdge Edge, Point Start)? _resize;
    private bool _resizeMoved;
    private double _widthDrag;
    private double _heightDrag;

    internal AIChatBubble(WindowManager manager, AIChatModel model)
    {
        _manager = manager;
        _model = model;
        if (!s_geometryRead)
        {
            s_geometryRead = true;
            Preferences preferences = manager.Preferences;
            s_position = preferences.Get<double>(PrefKey.AiChatBubblePosition);
            s_width = preferences.Get<double>(PrefKey.AiChatCardWidth);
            s_height = preferences.Get<double>(PrefKey.AiChatCardHeight);
        }

        // The logo.
        _openBody = OrbBody(0.78, 0.46, 0.18);
        _openBody.Opacity = 0;
        _openBody.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(200) };
        var orb = new Grid { Width = BubbleLayout.LogoSize, Height = BubbleLayout.LogoSize };
        orb.Children.Add(new Ellipse
        {
            Fill = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)),
            RenderTransform = new TranslateTransform { Y = 3 },
        });
        orb.Children.Add(OrbBody(0.42, 0.17, 0.04));
        orb.Children.Add(_openBody);
        var shine = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        shine.GradientStops.Add(new GradientStop { Color = Color.FromArgb(153, 255, 255, 255), Offset = 0 });
        shine.GradientStops.Add(new GradientStop { Color = Color.FromArgb(0, 255, 255, 255), Offset = 1 });
        orb.Children.Add(new Ellipse
        {
            Width = BubbleLayout.LogoSize * 0.62,
            Height = BubbleLayout.LogoSize * 0.38,
            Fill = shine,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransform = new TranslateTransform { Y = -BubbleLayout.LogoSize * 0.24 },
        });
        var rim = new LinearGradientBrush { StartPoint = new Point(0.5, 0), EndPoint = new Point(0.5, 1) };
        rim.GradientStops.Add(new GradientStop { Color = Color.FromArgb(115, 255, 255, 255), Offset = 0 });
        rim.GradientStops.Add(new GradientStop { Color = Color.FromArgb(77, 0, 0, 0), Offset = 1 });
        orb.Children.Add(new Ellipse { Stroke = rim, StrokeThickness = 1 });
        FrameworkElement sparkles = Sparkles(BubbleLayout.LogoSize * 0.46, new SolidColorBrush(Colors.White));
        sparkles.HorizontalAlignment = HorizontalAlignment.Center;
        sparkles.VerticalAlignment = VerticalAlignment.Center;
        orb.Children.Add(sparkles);

        _logoScale = new ScaleTransform { CenterX = Radius, CenterY = Radius };
        _logo = new Button
        {
            Content = orb,
            Width = BubbleLayout.LogoSize,
            Height = BubbleLayout.LogoSize,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(Radius),
            RenderTransform = _logoScale,
        };
        Brush clear = new SolidColorBrush(Colors.Transparent);
        TabStrip.StyleButton(_logo, clear, clear, clear);
        ToolTipService.SetToolTip(_logo, "AI Chat");
        AutomationProperties.SetName(_logo, "AI Chat");
        _logo.Click += OnLogoClick;
        _logo.AddHandler(PointerPressedEvent, new PointerEventHandler(OnLogoPressed), handledEventsToo: true);
        _logo.AddHandler(PointerMovedEvent, new PointerEventHandler(OnLogoMoved), handledEventsToo: true);
        _logo.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnLogoReleased), handledEventsToo: true);
        _logo.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnLogoCaptureLost), handledEventsToo: true);
        _logo.PointerEntered += (_, _) => SetHover(logo: true, badge: _hoverBadge);
        _logo.PointerExited += (_, _) => SetHoverLater(logo: false, badge: null);

        // The x badge on the logo's corner.
        _badge = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 8, Opacity = 0.7 },
            Width = 16,
            Height = 16,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Opacity = 0,
            IsHitTestVisible = false,
            IsTabStop = false,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(150) },
        };
        Brush surface = PaletteResources.Brush("SurfaceBrush");
        TabStrip.StyleButton(_badge, surface, surface, surface);
        _badge.Resources["ButtonBorderBrush"] = PaletteResources.Brush("SheetCardBorderBrush");
        _badge.Resources["ButtonBorderBrushPointerOver"] = PaletteResources.Brush("SheetCardBorderBrush");
        ToolTipService.SetToolTip(_badge, "Hide AI bubble");
        AutomationProperties.SetName(_badge, "Hide AI bubble");
        _badge.Click += (_, _) =>
        {
            _model.IsExpanded = false;
            _setup.SetChatBubbleHidden(true);
        };
        _badge.PointerEntered += (_, _) => SetHover(logo: _hoverLogo, badge: true);
        _badge.PointerExited += (_, _) => SetHoverLater(logo: null, badge: false);

        _leading = new ResizeEdge(this, ResizeEdge.Side.Leading);
        _trailing = new ResizeEdge(this, ResizeEdge.Side.Trailing);
        _top = new ResizeEdge(this, ResizeEdge.Side.Top);
        foreach (ResizeEdge edge in new[] { _leading, _trailing, _top })
            Children.Add(edge);
        Children.Add(_logo);
        Children.Add(_badge);

        SizeChanged += (_, _) => Relayout();
        GeometryChanged += Relayout;
        _model.Changed += OnModelChanged;
        _setup.Changed += OnSetupChanged;
        if (_setup.ShowFeatures)
            _setup.LoadKeysIfNeeded();
        ShowVisibility();
        QaCreatedHook();
    }

    /// <summary>QA: a bubble was made (UI thread); the chat probe takes it (task 7.5).</summary>
    partial void QaCreatedHook();

    /// <summary>QA: the logo was clicked, about to toggle the card to <paramref name="expanding"/>; the card (and its
    /// placeholder) shows or hides in this same call, so the chat probe stamps the click here and the frame at the next
    /// CompositionTarget.Rendering (task 7.5).</summary>
    partial void QaToggling(bool expanding);

    /// <summary>The chat this bubble shows.</summary>
    internal AIChatModel Model => _model;

    /// <summary>The card; null until it first opens.</summary>
    internal AIChatPanel? Panel => _card;

    /// <summary>The layout closed: the bubble and its card follow nothing more.</summary>
    internal void Release()
    {
        if (_released)
            return;
        _released = true;
        GeometryChanged -= Relayout;
        _model.Changed -= OnModelChanged;
        _setup.Changed -= OnSetupChanged;
        _card?.Release();
    }

    // MARK: State

    private void OnModelChanged()
    {
        if (_released)
            return;
        ShowVisibility();
    }

    private void OnSetupChanged(object? sender, EventArgs e)
    {
        if (_released)
            return;
        if (_setup.ShowFeatures)
            _setup.LoadKeysIfNeeded();
        // Hidden (here, in another tab or from the header): this tab's card closes too, and a logo hidden under the
        // pointer or mid-drag never gets its exit or release.
        if (_setup.ChatBubbleHidden)
        {
            _dragOffset = 0;
            _dragging = false;
            _press = null;
            _hoverLogo = _hoverBadge = false;
            _logoScale.ScaleX = _logoScale.ScaleY = 1;
            if (_model.IsExpanded)
                _model.IsExpanded = false;
        }

        ShowVisibility();
    }

    /// <summary>The whole chat shows while "Show AI features" is on; the logo while the bubble is not hidden; the card
    /// while it is expanded too (made the first time, and told it opened, in this call).</summary>
    private void ShowVisibility()
    {
        Visibility = _setup.ShowFeatures ? Visibility.Visible : Visibility.Collapsed;
        bool hidden = _setup.ChatBubbleHidden;
        _logo.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        _badge.Visibility = _logo.Visibility;
        _openBody.Opacity = _model.IsExpanded ? 1 : 0;
        bool card = _model.IsExpanded && !hidden && _setup.ShowFeatures;
        if (card && _card is null)
        {
            _card = new AIChatPanel(_manager, _model);
            _card.KeyDown += OnCardKeyDown;
            Children.Insert(0, _card);
        }

        if (!card)
        {
            // A card closed mid-resize never ends its drag: the live resize is dropped.
            _widthDrag = _heightDrag = 0;
            _resize = null;
        }

        if (_card is not null)
            _card.Visibility = card ? Visibility.Visible : Visibility.Collapsed;
        foreach (ResizeEdge edge in new[] { _leading, _trailing, _top })
            edge.Visibility = card ? Visibility.Visible : Visibility.Collapsed;
        bool opened = card && !_cardShown;
        _cardShown = card;
        Relayout();
        if (opened)
            _card!.Opened();
        ShowBadge();
    }

    /// <summary>Esc in the card closes it (and goes no further: an open diff behind it stays).</summary>
    private void OnCardKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape)
            return;
        e.Handled = true;
        _model.IsExpanded = false;
    }

    // MARK: Layout

    /// <summary>Places the logo, its badge, the card and its resize edges in the column's size.</summary>
    private void Relayout()
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (_released || width <= 0 || height <= 0)
            return;
        double centerX = LogoCenterX(width);
        double centerY = height - BubbleLayout.Margin - Radius;
        SetLeft(_logo, centerX - Radius);
        SetTop(_logo, centerY - Radius);
        SetLeft(_badge, centerX + Radius - 16);
        SetTop(_badge, centerY - Radius);
        if (_card is null || !_cardShown)
            return;
        double cardWidth = CardWidth(width);
        double cardHeight = CardHeight(height);
        double cardX = BubbleLayout.CardMinX(centerX, cardWidth, width);
        double cardY = centerY - Radius - BubbleLayout.Gap - cardHeight;
        _card.Width = cardWidth;
        _card.Height = cardHeight;
        SetLeft(_card, cardX);
        SetTop(_card, cardY);
        Place(_leading, cardX - 4, cardY, 8, cardHeight);
        Place(_trailing, cardX + cardWidth - 4, cardY, 8, cardHeight);
        Place(_top, cardX, cardY - 4, cardWidth, 8);
    }

    private static void Place(FrameworkElement element, double x, double y, double width, double height)
    {
        element.Width = Math.Max(width, 0);
        element.Height = Math.Max(height, 0);
        SetLeft(element, x);
        SetTop(element, y);
    }

    /// <summary>The saved place plus the live drag, kept in the logo's range.</summary>
    private double LogoCenterX(double containerWidth)
    {
        double saved = BubbleLayout.LogoCenterX(s_position, containerWidth);
        return BubbleLayout.LogoCenterX(BubbleLayout.Fraction(saved + _dragOffset, containerWidth), containerWidth);
    }

    /// <summary>The saved width plus the live resize, kept in the container.</summary>
    private double CardWidth(double containerWidth)
    {
        double saved = BubbleLayout.CardWidth(s_width > 0 ? s_width : null, containerWidth);
        return _widthDrag == 0 ? saved : BubbleLayout.CardWidth(saved + _widthDrag, containerWidth);
    }

    /// <summary>The saved height plus the live resize, kept in the container.</summary>
    private double CardHeight(double containerHeight)
    {
        double saved = BubbleLayout.CardHeight(s_height > 0 ? s_height : null, containerHeight);
        return _heightDrag == 0 ? saved : BubbleLayout.CardHeight(saved + _heightDrag, containerHeight);
    }

    // MARK: Logo

    private void OnLogoClick(object sender, RoutedEventArgs e)
    {
        if (_suppressClick)
            return;
        QaToggling(!_model.IsExpanded);
        _model.IsExpanded = !_model.IsExpanded;
    }

    private void OnLogoPressed(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed)
            return;
        _press = point.Position;
        _suppressClick = false;
        _logoScale.ScaleX = _logoScale.ScaleY = 0.92;
    }

    private void OnLogoMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_press is not { } start)
            return;
        Point now = e.GetCurrentPoint(this).Position;
        double dx = now.X - start.X;
        if (!_dragging && Math.Sqrt(dx * dx + (now.Y - start.Y) * (now.Y - start.Y)) < DragThreshold)
            return;
        if (!_dragging)
        {
            _dragging = true;
            _suppressClick = true;
            ShowBadge();
        }

        _dragOffset = dx;
        Relayout();
    }

    private void OnLogoReleased(object sender, PointerRoutedEventArgs e) => EndLogoPress();

    /// <summary>The press ended without a release (the button gave up its capture, the window lost the pointer): ended
    /// as a release is, whichever of the two comes first.</summary>
    private void OnLogoCaptureLost(object sender, PointerRoutedEventArgs e) => EndLogoPress();

    /// <summary>The logo's press ended: a drag saves the logo's place for every tab (the click its release raises is
    /// skipped).</summary>
    private void EndLogoPress()
    {
        if (_press is null)
            return;
        _press = null;
        _logoScale.ScaleX = _logoScale.ScaleY = 1;
        if (!_dragging)
            return;
        double width = ActualWidth;
        s_position = BubbleLayout.Fraction(LogoCenterX(width), width);
        _dragOffset = 0;
        _dragging = false;
        _ = _manager.SetPreference(PrefKey.AiChatBubblePosition, s_position);
        GeometryChanged?.Invoke();
        ShowBadge();
        // The release's click (raised in this event's dispatch) is skipped; a later click toggles again.
        DispatcherQueue.TryEnqueue(() => _suppressClick = false);
    }

    private void SetHover(bool logo, bool badge)
    {
        _hoverLogo = logo;
        _hoverBadge = badge;
        ShowBadge();
    }

    /// <summary>An exit: told on the next turn, so moving from the logo onto its badge (one exit, one enter) never hides
    /// the badge in between.</summary>
    private void SetHoverLater(bool? logo, bool? badge)
    {
        if (logo is { } isLogo)
            _hoverLogo = isLogo;
        if (badge is { } isBadge)
            _hoverBadge = isBadge;
        DispatcherQueue.TryEnqueue(ShowBadge);
    }

    /// <summary>The x shows while the pointer is over the logo or the badge, never while dragging.</summary>
    private void ShowBadge()
    {
        bool visible = (_hoverLogo || _hoverBadge) && !_dragging && !_setup.ChatBubbleHidden;
        _badge.Opacity = visible ? 1 : 0;
        _badge.IsHitTestVisible = visible;
        // Hidden, it is no tab stop either: Tab never lands on an invisible button.
        _badge.IsTabStop = visible;
    }

    // MARK: Resize

    /// <summary>An edge's drag began.</summary>
    private void ResizeStarted(ResizeEdge edge, Point start)
    {
        _resize = (edge, start);
        _resizeMoved = false;
    }

    /// <summary>The card stays centered on the logo, so a side drag of d changes the width by 2d; the top drag changes
    /// the height, the bottom staying above the logo.</summary>
    private void ResizeMoved(ResizeEdge edge, Point now)
    {
        if (_resize is not { } resize || !ReferenceEquals(resize.Edge, edge))
            return;
        double dx = now.X - resize.Start.X;
        double dy = now.Y - resize.Start.Y;
        // Along the edge's own axis: a click's wobble across it never makes a resize that saves the size.
        if (!_resizeMoved && Math.Abs(edge.Edge == ResizeEdge.Side.Top ? dy : dx) < ResizeThreshold)
            return;
        _resizeMoved = true;
        switch (edge.Edge)
        {
            case ResizeEdge.Side.Top:
                _heightDrag = -dy;
                break;
            case ResizeEdge.Side.Leading:
                _widthDrag = -2 * dx;
                break;
            default:
                _widthDrag = 2 * dx;
                break;
        }

        Relayout();
    }

    /// <summary>The drag ended: the size is saved for every tab. A press that never moved (a click, either click of a
    /// double click) saves nothing.</summary>
    private void ResizeEnded(ResizeEdge edge)
    {
        if (_resize is not { } resize || !ReferenceEquals(resize.Edge, edge))
            return;
        _resize = null;
        if (!_resizeMoved)
            return;
        if (edge.Edge == ResizeEdge.Side.Top)
        {
            s_height = CardHeight(ActualHeight);
            _heightDrag = 0;
            _ = _manager.SetPreference(PrefKey.AiChatCardHeight, s_height);
        }
        else
        {
            s_width = CardWidth(ActualWidth);
            _widthDrag = 0;
            _ = _manager.SetPreference(PrefKey.AiChatCardWidth, s_width);
        }

        GeometryChanged?.Invoke();
    }

    /// <summary>The drag lost its pointer: the live resize is dropped.</summary>
    private void ResizeCancelled(ResizeEdge edge)
    {
        if (_resize is not { } resize || !ReferenceEquals(resize.Edge, edge))
            return;
        _resize = null;
        _widthDrag = _heightDrag = 0;
        Relayout();
    }

    /// <summary>A double click on an edge resets that size to its default.</summary>
    private void ResizeReset(ResizeEdge edge)
    {
        if (edge.Edge == ResizeEdge.Side.Top)
        {
            s_height = 0;
            _ = _manager.SetPreference(PrefKey.AiChatCardHeight, 0.0);
        }
        else
        {
            s_width = 0;
            _ = _manager.SetPreference(PrefKey.AiChatCardWidth, 0.0);
        }

        GeometryChanged?.Invoke();
    }

    /// <summary>An invisible 8 epx strip on an edge of the card, with the resize pointer.</summary>
    private sealed class ResizeEdge : Grid
    {
        internal enum Side
        {
            Leading,
            Trailing,
            Top,
        }

        internal ResizeEdge(AIChatBubble owner, Side edge)
        {
            Edge = edge;
            Background = new SolidColorBrush(Colors.Transparent);
            Visibility = Visibility.Collapsed;
            ProtectedCursor = InputSystemCursor.Create(
                edge == Side.Top ? InputSystemCursorShape.SizeNorthSouth : InputSystemCursorShape.SizeWestEast);
            PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(owner).Properties.IsLeftButtonPressed)
                    return;
                CapturePointer(e.Pointer);
                owner.ResizeStarted(this, e.GetCurrentPoint(owner).Position);
                e.Handled = true;
            };
            PointerMoved += (_, e) =>
            {
                owner.ResizeMoved(this, e.GetCurrentPoint(owner).Position);
                e.Handled = true;
            };
            PointerReleased += (_, e) =>
            {
                owner.ResizeEnded(this);
                ReleasePointerCapture(e.Pointer);
                e.Handled = true;
            };
            PointerCaptureLost += (_, _) => owner.ResizeCancelled(this);
            DoubleTapped += (_, e) =>
            {
                owner.ResizeReset(this);
                e.Handled = true;
            };
        }

        internal Side Edge { get; }
    }

    // MARK: Drawing

    /// <summary>The sphere's body in greys: <paramref name="highlight"/> at the lit top left, <paramref name="middle"/>,
    /// then <paramref name="edge"/> at the far rim.</summary>
    private static Ellipse OrbBody(double highlight, double middle, double edge)
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.32, 0.26),
            GradientOrigin = new Point(0.32, 0.26),
            RadiusX = 0.85,
            RadiusY = 0.85,
        };
        brush.GradientStops.Add(new GradientStop { Color = Grey(highlight), Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = Grey(middle), Offset = 0.5 });
        brush.GradientStops.Add(new GradientStop { Color = Grey(edge), Offset = 1 });
        return new Ellipse { Fill = brush };
    }

    private static Color Grey(double white)
    {
        byte value = (byte)Math.Round(white * 255);
        return Color.FromArgb(255, value, value, value);
    }

    /// <summary>Sparkles (the SF Symbol's shape): a large four-pointed star and a small one at its top right, in a
    /// <paramref name="size"/> square.</summary>
    internal static FrameworkElement Sparkles(double size, Brush fill)
    {
        var geometry = new PathGeometry();
        geometry.Figures.Add(Star(size * 0.42, size * 0.58, size * 0.42));
        geometry.Figures.Add(Star(size * 0.8, size * 0.2, size * 0.2));
        var path = new Microsoft.UI.Xaml.Shapes.Path { Data = geometry, Fill = fill, Width = size, Height = size };
        AutomationProperties.SetAccessibilityView(path, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        return path;
    }

    /// <summary>A four-pointed star centered on (<paramref name="x"/>, <paramref name="y"/>): its points
    /// <paramref name="radius"/> away, its sides curved in.</summary>
    private static PathFigure Star(double x, double y, double radius)
    {
        double pinch = radius * 0.14;
        var figure = new PathFigure { StartPoint = new Point(x, y - radius), IsClosed = true, IsFilled = true };
        figure.Segments.Add(new QuadraticBezierSegment { Point1 = new Point(x + pinch, y - pinch), Point2 = new Point(x + radius, y) });
        figure.Segments.Add(new QuadraticBezierSegment { Point1 = new Point(x + pinch, y + pinch), Point2 = new Point(x, y + radius) });
        figure.Segments.Add(new QuadraticBezierSegment { Point1 = new Point(x - pinch, y + pinch), Point2 = new Point(x - radius, y) });
        figure.Segments.Add(new QuadraticBezierSegment { Point1 = new Point(x - pinch, y - pinch), Point2 = new Point(x, y - radius) });
        return figure;
    }

    /// <summary>The bubble's geometry: the logo's place along the bottom edge, the card's place above it and the card's
    /// size bounds (AIChatBubbleLayout).</summary>
    private static class BubbleLayout
    {
        internal const double LogoSize = 40;
        internal const double Margin = 12;
        internal const double Gap = 8;
        private const double MinCardWidth = 320;
        private const double DefaultCardWidth = 400;
        private const double MaxCardWidth = 720;
        private const double MinCardHeight = 360;
        private const double MaxCardHeight = 640;

        /// <summary>The logo's center x for a 0...1 fraction; a fraction out of range is clamped.</summary>
        internal static double LogoCenterX(double fraction, double containerWidth)
        {
            (double min, double max) = (Margin + LogoSize / 2, containerWidth - Margin - LogoSize / 2);
            return min + Math.Clamp(double.IsFinite(fraction) ? fraction : 1, 0, 1) * (max - min);
        }

        /// <summary>The 0...1 fraction of a logo center x; 0 when the range is empty.</summary>
        internal static double Fraction(double centerX, double containerWidth)
        {
            (double min, double max) = (Margin + LogoSize / 2, containerWidth - Margin - LogoSize / 2);
            double span = max - min;
            return span > 0 ? Math.Clamp((centerX - min) / span, 0, 1) : 0;
        }

        /// <summary>The preferred width (null: the default) kept in min...max, then capped to fit between the margins.
        /// Never negative.</summary>
        internal static double CardWidth(double? preferred, double containerWidth)
        {
            double upper = Math.Min(MaxCardWidth, containerWidth - 2 * Margin);
            return Math.Max(Math.Min(Math.Max(preferred ?? DefaultCardWidth, MinCardWidth), upper), 0);
        }

        /// <summary>The card's leading x: centered on the logo, kept between the margins; at the leading margin when the
        /// container is narrower than the card and both margins.</summary>
        internal static double CardMinX(double logoCenterX, double cardWidth, double containerWidth)
        {
            double maxX = containerWidth - Margin - cardWidth;
            return maxX < Margin ? Margin : Math.Min(Math.Max(logoCenterX - cardWidth / 2, Margin), maxX);
        }

        /// <summary>The preferred height (null: 75% of the container, kept in min...max), at least the minimum, then
        /// capped so the card fits above the logo with a margin on top. Never negative.</summary>
        internal static double CardHeight(double? preferred, double containerHeight)
        {
            double height = preferred is { } value
                ? Math.Max(value, MinCardHeight)
                : Math.Min(Math.Max(containerHeight * 0.75, MinCardHeight), MaxCardHeight);
            double cap = containerHeight - LogoSize - 2 * Margin - Gap;
            return Math.Max(Math.Min(height, cap), 0);
        }
    }
}
