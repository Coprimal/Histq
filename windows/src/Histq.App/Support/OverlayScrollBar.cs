using System.Diagnostics;
using Histq.App.Theme;
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Windows.UI;

namespace Histq.App.Support;

/// <summary>
/// What an <see cref="OverlayScrollBar"/> is drawn over: the host canvas's size (epx), the scroll offset as a fraction
/// of the scroll range (0 = the top, 1 = exactly the end), the part of the content the viewport shows (0 to 1), and
/// whether there is anything to scroll.
/// </summary>
internal readonly record struct OverlayScrollState(
    double Width, double Height, double ScrollFraction, double ViewFraction, bool CanScroll)
{
    /// <summary>The state of content <paramref name="contentHeight"/> epx tall scrolled <paramref name="offset"/> epx
    /// down, in a canvas <paramref name="width"/> by <paramref name="height"/> epx.</summary>
    public static OverlayScrollState FromPixels(double width, double height, double contentHeight, double offset)
    {
        double range = contentHeight - height;
        return range > 0 && height > 0
            ? new(width, height, Math.Clamp(offset / range, 0, 1), Math.Clamp(height / contentHeight, 0, 1), true)
            : new(width, height, 0, 1, false);
    }
}

/// <summary>What a press in the scroll bar's zone asks of its host.</summary>
internal enum OverlayScrollPress
{
    None,
    PageUp,
    PageDown,

    /// <summary>On the thumb: the host captures the pointer and calls <see cref="OverlayScrollBar.BeginDrag"/>.</summary>
    Thumb,
}

/// <summary>
/// A Win2D canvas's overlay scroll bar, drawn by its host in the same Draw pass over the right edge of the content, so
/// scrolling changes no XAML element: no track, only a thin rounded white thumb, 4 epx wide at rest and 8 epx while
/// hovered or dragged. It shows while scrolling and while the pointer is over the right <see cref="ZoneWidth"/> epx,
/// and fades out about a second after the last scroll; a press on the thumb drags it, a press above or below it pages.
/// <para>
/// Fraction-based (<see cref="OverlayScrollState"/>): the host maps its own offset (rows, pixels) to and from the
/// fraction. The host owns pointer capture and scrolling; the bar keeps the hover, the drag and the fade, whose timer
/// runs only between <see cref="Attach"/> and <see cref="Detach"/>. A scroll step only stamps the time. UI thread.
/// </para>
/// </summary>
internal sealed class OverlayScrollBar
{
    /// <summary>The canvas's right strip that is the scroll bar: hovering shows the thumb, a press never reaches the
    /// content (while there is something to scroll).</summary>
    public const double ZoneWidth = 12;

    public const double RestWidth = 4;

    public const double ActiveWidth = 8;

    /// <summary>Between the thumb and the canvas's right, top and bottom edges.</summary>
    public const double Inset = 2;

    public const double MinThumbLength = 24;

    /// <summary>The thumb stays fully shown this long after the last scroll, then fades out.</summary>
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan Fade = TimeSpan.FromMilliseconds(250);

    /// <summary>The fade's redraw interval (only while it fades).</summary>
    private static readonly TimeSpan FadeFrame = TimeSpan.FromMilliseconds(16);

    /// <summary>The thumb's colors at rest and hovered or dragged, read from the palette on the first draw.</summary>
    private static (Color AtRest, Color Active)? _colors;

    private readonly DispatcherQueue _queue;
    private readonly Action _invalidate;

    /// <summary>Redraws the fade; one-shot, armed again from its own tick, never per scroll step. Null while detached.</summary>
    private DispatcherQueueTimer? _timer;

    /// <summary>The fade timer is armed (kept here so a scroll step reads no WinRT property).</summary>
    private bool _timerArmed;

    /// <summary>The last scroll, or the end of the last hover or drag (a Stopwatch timestamp); 0 = never.</summary>
    private long _activity;

    private bool _hover;

    /// <summary>While dragging: the pointer's Y less the thumb's top at the press.</summary>
    private double _grab;

    /// <param name="queue">The UI thread's queue, for the fade timer.</param>
    /// <param name="invalidate">Redraws the host canvas.</param>
    public OverlayScrollBar(DispatcherQueue queue, Action invalidate)
    {
        _queue = queue;
        _invalidate = invalidate;
    }

    /// <summary>The thumb is dragged (the host holds the pointer capture).</summary>
    public bool IsDragging { get; private set; }

    /// <summary>The thumb is hovered or dragged: wider and brighter.</summary>
    public bool IsActive => _hover || IsDragging;

    /// <summary>The track's length in a canvas <paramref name="height"/> tall: the height less the insets.</summary>
    public static double TrackLength(double height) => Math.Max(0, height - 2 * Inset);

    /// <summary>
    /// The thumb's length on a track <paramref name="trackLength"/> long when the viewport shows
    /// <paramref name="viewFraction"/> of the content: at least <see cref="MinThumbLength"/>, at most the track.
    /// </summary>
    public static double ThumbLength(double trackLength, double viewFraction) =>
        Math.Min(trackLength, Math.Max(MinThumbLength, trackLength * Math.Clamp(viewFraction, 0, 1)));

    /// <summary>The thumb's top at scroll <paramref name="fraction"/>: the track's start at 0, its end at 1.</summary>
    public static double ThumbTop(double trackLength, double thumbLength, double fraction) =>
        Inset + Math.Clamp(fraction, 0, 1) * Math.Max(0, trackLength - thumbLength);

    /// <summary>The scroll fraction of a thumb whose top is at <paramref name="thumbTop"/>, clamped to 0 and 1; NaN
    /// when the thumb cannot travel (a viewport shrunk under a drag), which scrolls nowhere.</summary>
    public static double FractionAt(double thumbTop, double trackLength, double thumbLength)
    {
        double travel = trackLength - thumbLength;
        return travel > 0 ? Math.Clamp((thumbTop - Inset) / travel, 0, 1) : double.NaN;
    }

    /// <summary>The fade timer runs from now (the host is loaded). Idempotent.</summary>
    public void Attach()
    {
        if (_timer is not null)
            return;
        _timer = _queue.CreateTimer();
        _timer.IsRepeating = false;
        _timer.Tick += OnTick;
        _timerArmed = false;
    }

    /// <summary>The host is unloaded or gone: stops and drops the fade timer, ends a drag and a hover; the thumb is
    /// hidden until the next scroll or hover. Idempotent.</summary>
    public void Detach()
    {
        if (_timer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnTick;
            _timer = null;
        }

        _timerArmed = false;
        _activity = 0;
        _hover = false;
        IsDragging = false;
    }

    /// <summary>The point (canvas epx) is over the zone, the canvas's right strip, and there is something to scroll.</summary>
    public static bool Contains(in OverlayScrollState state, double x, double y) =>
        state.CanScroll && y >= 0 && y < state.Height && x < state.Width && x >= state.Width - ZoneWidth;

    /// <summary>A left press at <paramref name="y"/> in the zone: pages above or below the thumb, or asks to drag it.</summary>
    public static OverlayScrollPress Press(in OverlayScrollState state, double y)
    {
        if (!state.CanScroll)
            return OverlayScrollPress.None;
        (double top, double length, double track) = Thumb(state);
        if (track <= 0)
            return OverlayScrollPress.None;
        if (y < top)
            return OverlayScrollPress.PageUp;
        return y >= top + length ? OverlayScrollPress.PageDown : OverlayScrollPress.Thumb;
    }

    /// <summary>The host captured the pointer pressed on the thumb at <paramref name="y"/>: the drag starts.</summary>
    public void BeginDrag(in OverlayScrollState state, double y)
    {
        IsDragging = true;
        _grab = y - Thumb(state).Top;
        _invalidate();
    }

    /// <summary>The fraction the dragged thumb at pointer <paramref name="y"/> scrolls to; NaN when nothing moves.</summary>
    public double DragFraction(in OverlayScrollState state, double y)
    {
        if (!IsDragging)
            return double.NaN;
        (_, double length, double track) = Thumb(state);
        return FractionAt(y - _grab, track, length);
    }

    /// <summary>The drag ended (release or capture lost): the thumb holds, then fades.</summary>
    public void EndDrag()
    {
        IsDragging = false;
        _hover = false;
        Show();
        _invalidate();
    }

    /// <summary>Records the hover over the zone; its end starts the fade. Redraws only when it changes.</summary>
    public void SetHover(bool hover)
    {
        if (hover == _hover)
            return;
        _hover = hover;
        if (!hover)
            Show();
        _invalidate();
    }

    /// <summary>
    /// Shows the thumb fully for a second from now, then lets it fade. Called on every scroll step, so it only stamps the
    /// time and arms the timer when it is not armed already (one Start per burst of scrolling); nothing while detached
    /// (no timer could fade it).
    /// </summary>
    public void Show()
    {
        if (_timer is null)
            return;
        _activity = Stopwatch.GetTimestamp();
        if (!_timerArmed)
            Arm(Hold);
    }

    /// <summary>The thumb's opacity now, 0 to 1: full while hovered, dragged or held, then fading out.</summary>
    public double Opacity()
    {
        if (_hover || IsDragging)
            return 1;
        if (_activity == 0)
            return 0;
        TimeSpan since = Stopwatch.GetElapsedTime(_activity);
        if (since < Hold)
            return 1;
        return Math.Max(0, 1 - (since - Hold) / Fade);
    }

    /// <summary>Draws the thumb for <paramref name="state"/> at <paramref name="opacity"/> (<see cref="Opacity"/>,
    /// taken first so a hidden bar costs no geometry); nothing when there is nothing to scroll.</summary>
    public void Draw(CanvasDrawingSession ds, in OverlayScrollState state, double opacity)
    {
        if (opacity <= 0 || !state.CanScroll)
            return;
        (double top, double length, double track) = Thumb(state);
        if (track <= 0)
            return;
        bool active = IsActive;
        double thumbWidth = active ? ActiveWidth : RestWidth;
        (Color rest, Color activeColor) = _colors ??=
            (PaletteResources.Color("ScrollThumbRestColor"), PaletteResources.Color("ScrollThumbActiveColor"));
        Color color = active ? activeColor : rest;
        byte alpha = (byte)Math.Round(color.A * Math.Clamp(opacity, 0, 1));
        float radius = (float)(thumbWidth / 2);
        ds.FillRoundedRectangle(
            new Windows.Foundation.Rect(state.Width - Inset - thumbWidth, top, thumbWidth, length),
            radius,
            radius,
            ColorHelper.FromArgb(alpha, color.R, color.G, color.B));
    }

    /// <summary>The thumb's top and length, and the track's length, for <paramref name="state"/>.</summary>
    private static (double Top, double Length, double Track) Thumb(in OverlayScrollState state)
    {
        double track = TrackLength(state.Height);
        double length = ThumbLength(track, state.ViewFraction);
        return (ThumbTop(track, length, state.ScrollFraction), length, track);
    }

    private void Arm(TimeSpan interval)
    {
        if (_timer is not { } timer)
            return;
        _timerArmed = true;
        timer.Interval = interval;
        timer.Start();
    }

    /// <summary>Waits out the hold, then redraws every <see cref="FadeFrame"/> until the thumb is gone.</summary>
    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        _timerArmed = false;
        if (_hover || IsDragging)
            return;

        TimeSpan since = Stopwatch.GetElapsedTime(_activity);
        if (since < Hold)
        {
            Arm(Hold - since);
            return;
        }

        _invalidate();
        if (since < Hold + Fade)
            Arm(FadeFrame);
    }
}
