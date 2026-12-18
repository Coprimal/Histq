using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Histq.App.Support;
using Histq.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace Histq.App.Graph;

/// <summary>One frame of <see cref="GraphCanvas"/>, for the spike harness.</summary>
/// <param name="DrawMs">The Draw handler's time on the CPU (Stopwatch), from its first line to its last.</param>
/// <param name="FirstRow">The top row drawn (maybe partly scrolled off); -1 when no row was drawn.</param>
/// <param name="LastRow">The bottom row drawn (maybe partly); -1 when no row was drawn.</param>
/// <param name="LastRowFullyDrawn"><paramref name="LastRow"/>'s bottom edge is inside the viewport.</param>
/// <param name="SelectedRow">The selected row this frame drew, -1 for none.</param>
public readonly record struct GraphDrawInfo(
    double DrawMs, long FirstRow, long LastRow, bool LastRowFullyDrawn, long SelectedRow);

/// <summary>
/// What a <see cref="GraphCanvas"/> draws: its rows, read at draw time on the UI thread. A source never changes once
/// set; new rows come as a new source (<see cref="GraphCanvas.SetSource"/>).
/// </summary>
internal abstract class GraphRowSource
{
    public abstract long Count { get; }

    /// <summary>The laid-out row <paramref name="row"/> (0 to <see cref="Count"/> - 1).</summary>
    public abstract GraphRow RowAt(long row);

    /// <summary>The row's name in UI Automation (its message, safe to show).</summary>
    public abstract string NameOf(long row);

    /// <summary>The row's text columns and badges, when the canvas draws columns.</summary>
    public virtual GraphRowText TextOf(long row) => new(NameOf(row));

    /// <summary>The row's commit (its node's avatar); null for a synthetic row, or a source without commits.</summary>
    public virtual Commit? CommitOf(long row) => null;

    /// <summary>Another worktree's row, or a row of a branch the graph search did not match: its band, node, badges
    /// and text are faded.</summary>
    public virtual bool IsFaded(long row) => false;

    /// <summary>A row the graph search does not match while it has matches: its text is dimmed.</summary>
    public virtual bool IsDimmed(long row) => false;

    /// <summary>The lines leaving the commit of index <paramref name="owner"/> (<see cref="GraphSegment.Owner"/>) are
    /// another worktree's, or of a branch the graph search did not match: drawn faded. Below 0 a synthetic row's line
    /// (WIP, stash, other worktree).</summary>
    public virtual bool IsSegmentFaded(int owner) => false;

    /// <summary>The lines leaving the commit of index <paramref name="owner"/> are on the armed or focused line: drawn
    /// <see cref="GraphMetrics.BoldLineWidth"/> thick.</summary>
    public virtual bool IsSegmentBold(int owner) => false;

    /// <summary>The index of <paramref name="row"/>'s commit (<see cref="GraphSegment.Owner"/>'s numbering); -1 for a
    /// synthetic row, or a source without commits.</summary>
    public virtual int CommitIndexOf(long row) => -1;
}

/// <summary>What a point on the rows is on (LineHit in App/Graph/GraphView.swift at 52c12c9): a line by its owner
/// (<see cref="GraphSegment.Owner"/>), else a commit's node by the commit's index; -1 for neither.</summary>
internal readonly record struct GraphLineHit(int Line, int Node)
{
    public static GraphLineHit None => new(-1, -1);
}

/// <summary>A row's text columns. <paramref name="Changes"/> follow a WIP row's message as glyphs and counts;
/// <paramref name="Badges"/> are the Branch / Tag column's (none when null).</summary>
internal readonly record struct GraphRowText(
    string Message, bool IsSecondary = false, bool IsItalic = false, WorktreeChanges? Changes = null,
    string Author = "", string Date = "", IReadOnlyList<RefBadge>? Badges = null);

/// <summary>Rows given as lists (<see cref="GraphCanvas.SetRows"/>): <c>commits[i]</c> is row i's commit, named after
/// its subject; a synthetic row or a row past the commits has no name.</summary>
internal sealed class GraphListSource(IReadOnlyList<GraphRow> rows, IReadOnlyList<Commit> commits) : GraphRowSource
{
    public IReadOnlyList<GraphRow> Rows => rows;

    public override long Count => rows.Count;

    public override GraphRow RowAt(long row) => rows[(int)row];

    public override string NameOf(long row) =>
        row < commits.Count && !rows[(int)row].Node.IsSynthetic ? commits[(int)row].Subject : "";
}

/// <summary>
/// The commit graph, virtualized: a viewport-sized Win2D canvas (never one as tall as the data) that draws only the
/// visible rows, and its own vertical scroll bar over their right edge (<see cref="OverlayScrollBar"/>). The scroll
/// offset is a row index and a pixel offset inside that row, so a million rows times the row height never goes through
/// a float; every drawing coordinate is relative to the viewport.
/// <para>
/// Without <see cref="Columns"/> (the spike harness) it draws the graph in a column fitted to the visible rows' lanes
/// and the subject after it; with them (<see cref="GraphView"/>) each column where the layout puts it: the graph, the
/// message, the author and the date, the selected row's fill from its node to the right edge under them.
/// </para>
/// <para>
/// Wheel and Page Up, Page Down, Home, End scroll; Up and Down move the selection by one row and scroll it into view; a
/// press selects the row under the pointer and the highlight is drawn in the same frame. Each visible row's texts are
/// drawn with shared text formats, so no per-row text object is made while scrolling.
/// </para>
/// <para>
/// Several rows can be selected (GraphView.swift's table allows a multiple selection): a Ctrl press toggles a row, a
/// Shift press (or Shift+Up/Down) selects the rows from the anchor (the last row pressed without Shift) to it (a Shift
/// press only those <see cref="ShiftPressed"/> keeps), Ctrl+Shift adds them; at most <see cref="MaxSelectedRows"/>,
/// from the anchor on. A right press on a selected row keeps the selection (its menu is for them); a touch or pen
/// long-press opens the menu of the row under it. The draw loop paints every selected row (a set lookup per row,
/// nothing allocated).
/// </para>
/// <para>
/// The scroll bar is drawn in the same Draw pass, so a scroll step changes no XAML element (updating a XAML ScrollBar
/// on every step made the framework induce blocking gen-2 GCs). Its thumb shows while scrolling and while the pointer
/// is over the right <see cref="OverlayScrollBar.ZoneWidth"/> epx, and fades out about a second after the last scroll;
/// a press on the thumb drags it, a press above or below it pages by one viewport, and no press there selects a row
/// (unless every row fits: then the strip is the rows'). The canvas maps the bar's fraction to and from its (row,
/// pixel) offset.
/// </para>
/// <para>
/// Unloaded, it drops its Win2D resources (the renderers' formats and geometries, the avatars' drawings), stops the
/// thumb's timer, ends a thumb drag and detaches from its CanvasControl; loaded again, it takes them back and redraws.
/// <see cref="Release"/> does the same for good.
/// </para>
/// </summary>
public sealed partial class GraphCanvas : UserControl
{
    /// <summary>Rows per wheel notch (120 units).</summary>
    private const double WheelRows = 3;

    /// <summary>Between the graph column and the subject, and after the subject.</summary>
    private const float TextGap = 8;

    /// <summary>The most rows a Shift press selects (the rest of the range from the anchor is left out): the selection
    /// is mapped to rows again on every reload, on the UI thread.</summary>
    internal const int MaxSelectedRows = 10_000;

    private static readonly GraphListSource Empty = new([], []);
    private readonly CanvasControl _canvas;
    private readonly OverlayScrollBar _scrollBar;

    /// <summary>The row height, band and lane sizes and lane colors; the renderer draws with them.</summary>
    private GraphMetrics _metrics = GraphMetrics.Regular;

    // Made again after an unload disposed them (_disposedRenderers), before the next draw.
    private GraphRowRenderer _renderer = new(GraphMetrics.Regular);
    private RefBadgeRenderer _badges = new();
    private bool _disposedRenderers;

    /// <summary>The CanvasControl's Draw and CreateResources are handled (not while unloaded).</summary>
    private bool _attached;

    /// <summary><see cref="Release"/> was called: nothing is taken back.</summary>
    private bool _released;

    private GraphRowSource _source = Empty;
    private IReadOnlySet<string> _litBranches = System.Collections.Frozen.FrozenSet<string>.Empty;
    private long _count;
    private GraphColumnLayout? _columns;
    private int _logLanes;

    // The scroll offset: the top row and how far it is scrolled off (0 <= _pixelInRow < RowHeight).
    private long _firstRow;
    private double _pixelInRow;

    /// <summary>The most lanes a drawn row has used since the rows were set: the column only widens while scrolling.</summary>
    private int _columnLanes = 1;

    /// <summary>Every selected row while more than one is (<see cref="SelectedRow"/> among them); empty for one or none.</summary>
    private readonly HashSet<long> _selectedRows = [];

    /// <summary>Where a Shift press or Shift+Up/Down selects from: the last row pressed without Shift; -1 for none.</summary>
    private long _anchor = -1;

    /// <summary>The row whose hover stack shows (<see cref="RefBadgeRenderer.DrawStack"/>; hoverRefs in GraphView.swift
    /// at d4ecc67), -1 for none; and its badge under the pointer (lit).</summary>
    private long _stackRow = -1;
    private RefBadge? _stackHovered;

    /// <summary>A left press on a branch badge (GraphView.swift 2190-2265 at d4ecc67), a drag once the pointer moved
    /// past the system's drag threshold; null otherwise.</summary>
    private BadgeDrag? _drag;

    /// <summary>A pressed branch badge: its row, the badge, where the press was and the row's lane color (the ghost's),
    /// then while it drags where the pointer is and the badge a drop would land on.</summary>
    private sealed class BadgeDrag(long row, RefBadge badge, Windows.Foundation.Point start, int color)
    {
        public long Row { get; } = row;
        public RefBadge Badge { get; } = badge;
        public Windows.Foundation.Point Start { get; } = start;
        public int Color { get; } = color;
        public Windows.Foundation.Point At { get; set; } = start;
        public bool Dragging { get; set; }
        public (long Row, RefBadge Badge, bool Stacked)? Target { get; set; }
    }

    public GraphCanvas()
    {
        IsTabStop = true;

        _canvas = new CanvasControl();
        _canvas.SizeChanged += (_, _) => OnViewportChanged();
        _scrollBar = new OverlayScrollBar(DispatcherQueue, _canvas.Invalidate);
        Attach();

        // A background, even transparent, makes the whole area hit-testable.
        var root = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        root.Children.Add(_canvas);
        Content = root;

        Loaded += (_, _) => Attach();
        Unloaded += (_, _) =>
        {
            // A quick remove and add can deliver this Unloaded after the new Loaded: the canvas stays as it is.
            if (!IsLoaded)
                Detach();
        };
    }

    /// <summary>Raised at the end of every Draw, with its time and what it drew.</summary>
    public event EventHandler<GraphDrawInfo>? DrawCompleted;

    /// <summary>The user selected a row (a press, Up or Down, UI Automation), already drawn selected; -1 for none.</summary>
    internal event Action<long>? RowSelected;

    /// <summary>The user changed a selection of several rows (a Ctrl or Shift press, Shift+Up/Down), already drawn:
    /// <see cref="SelectedRows"/> holds them, <see cref="SelectedRow"/> the last one pressed.</summary>
    internal event Action? RowsSelected;

    /// <summary>A right-button release over a row (its press selected it, or kept the selection it is in) or a touch or
    /// pen long-press on one: the row, where, in the canvas, its menu opens, and the badge drawn under the pointer (null
    /// for none): its ref's menu opens instead of the row's.</summary>
    internal event Action<long, Windows.Foundation.Point, RefBadge?>? RowContextRequested;

    /// <summary>A double-click (or double tap) on a badge drawn in a row: the row and the badge. A double-click elsewhere
    /// on a row raises nothing.</summary>
    internal event Action<long, RefBadge>? BadgeDoubleTapped;

    /// <summary>A left press on a pull request chip drawn on a badge (GraphView.swift openPullRequest(at:) at 76522de):
    /// its pull request opens; the press selects no row and arms or focuses no line.</summary>
    internal event Action<PullRequestChip>? PullRequestPressed;

    /// <summary>A branch badge dragged onto another branch badge (in a row or a hover stack) and dropped there (the
    /// Mac's acceptDrop, GraphView.swift 2242-2254 at d4ecc67): the dragged badge's row and badge, the target's row and
    /// badge, and where in the canvas the drop menu opens. A drop anywhere else, Esc or a lost capture raises
    /// nothing.</summary>
    internal event Action<long, RefBadge, long, RefBadge, Windows.Foundation.Point>? BadgeDropped;

    /// <summary>The row a right press in the rows selected; -1 when the last press was another (its release opens no
    /// menu unless it is on that row).</summary>
    private long _rightPressRow = -1;

    /// <summary>The pointer moved onto (or off) a line or node of the graph column (<see cref="GraphLineHit"/>), or
    /// left, pressed, dragged or scrolled (<see cref="GraphLineHit.None"/>): the graph arms the line after its dwell.
    /// Raised on every move; allocates nothing.</summary>
    internal event Action<GraphLineHit>? LineHovered;

    /// <summary>A left press on the rows, before it selects: true when it toggled the focus of the armed line under it
    /// (the press then selects nothing).</summary>
    internal Func<GraphLineHit, bool>? LinePressed { get; set; }

    /// <summary>A Shift press without Ctrl on a row, before it selects: which rows of the range from the anchor it
    /// keeps (the checked-out branch's, GraphView's headRange); null keeps them all. Shift+Up/Down and Ctrl+Shift keep
    /// the whole range, as on the Mac.</summary>
    internal Func<long, Predicate<long>?>? ShiftPressed { get; set; }

    private bool _showsLineHand;
    private InputCursor? _handCursor;

    /// <summary>The pointer is on the armed line: the pointing hand shows.</summary>
    internal bool ShowsLineHand
    {
        set
        {
            if (value == _showsLineHand)
                return;
            _showsLineHand = value;
            ProtectedCursor = value ? _handCursor ??= InputSystemCursor.Create(InputSystemCursorShape.Hand) : null;
        }
    }

    public double RowHeight => _metrics.RowHeight;

    /// <summary>The row height, band and lane sizes and lane colors; a change keeps the top row and redraws.</summary>
    internal GraphMetrics Metrics
    {
        get => _metrics;
        set
        {
            if (value == _metrics)
                return;
            double fraction = _pixelInRow / RowHeight;
            _metrics = value;
            // A disposed renderer is made again with the new metrics before the next draw.
            if (!_disposedRenderers)
                _renderer.SetMetrics(value);
            _pixelInRow = 0;
            SetOffset(_firstRow, fraction * RowHeight);
            _canvas.Invalidate();
        }
    }

    /// <summary>Where the columns are (<see cref="GraphView"/>); null draws the graph and the subject only.</summary>
    internal GraphColumnLayout? Columns
    {
        get => _columns;
        set
        {
            if (Equals(value, _columns))
                return;
            _columns = value;
            _canvas.Invalidate();
        }
    }

    /// <summary>The branches (<see cref="RefBadge.Name"/>) that hold the selected commit (<see cref="GraphView"/>):
    /// their badges are drawn as bright as the checked-out branch's. A new set redraws.</summary>
    internal IReadOnlySet<string> LitBranches
    {
        get => _litBranches;
        set
        {
            if (ReferenceEquals(value, _litBranches))
                return;
            _litBranches = value;
            _canvas.Invalidate();
        }
    }

    /// <summary>The commit nodes' avatars (<see cref="GraphView"/>); none while null.</summary>
    internal AvatarRenderer? Avatars { get; set; }

    /// <summary>The most lanes a row of the log draws in: a graph column too narrow for them folds them.</summary>
    internal int LogLanes
    {
        get => _logLanes;
        set
        {
            if (value == _logLanes)
                return;
            _logLanes = value;
            _canvas.Invalidate();
        }
    }

    public long RowCount => _count;

    /// <summary>Draws the rows' subjects (default); the spike harness turns it off to measure without text.</summary>
    internal bool DrawSubjects { get; set; } = true;

#if HISTQ_QA
    /// <summary>
    /// QA bisect switch: while true, <see cref="GraphAutomationPeer"/> creates no row peers and reports no children
    /// (the spike harness's scroll probe only).
    /// </summary>
    internal bool QaNoAutomation { get; set; }

    /// <summary>QA counter: UI Automation children requests answered by <see cref="GraphAutomationPeer"/>.</summary>
    internal int QaAutomationEventsCount { get; set; }

    /// <summary>QA counter: row peers <see cref="GraphAutomationPeer"/> created.</summary>
    internal int QaAutomationRowPeersCreated { get; set; }
#endif

    /// <summary>The selected row (of several, the last one pressed), -1 for none.</summary>
    public long SelectedRow { get; private set; } = -1;

    /// <summary>Every selected row while more than one is, in no order; empty for one or none.</summary>
    internal IReadOnlyCollection<long> SelectedRows => _selectedRows;

    /// <summary><paramref name="row"/> is selected (alone or among several). Allocates nothing (the draw loop asks).</summary>
    internal bool IsRowSelected(long row) => row == SelectedRow || (_selectedRows.Count > 0 && _selectedRows.Contains(row));

    /// <summary>The top row of the viewport (maybe partly scrolled off).</summary>
    public long FirstRow => _firstRow;

    /// <summary>How far <see cref="FirstRow"/> is scrolled off the top, 0 up to <see cref="RowHeight"/>.</summary>
    public double PixelInRow => _pixelInRow;

    /// <summary>The height the rows are drawn in, in epx.</summary>
    public double ViewportHeight => Math.Max(0, _canvas.ActualHeight);

    /// <summary>The width the rows are drawn in (the scroll bar is drawn over their right edge), in epx.</summary>
    public double ViewportWidth => Math.Max(0, _canvas.ActualWidth);

    /// <summary>The top row on screen, -1 when there is none.</summary>
    public long FirstVisibleRow => _count == 0 ? -1 : _firstRow;

    /// <summary>The bottom row on screen (maybe partly), -1 when there is none.</summary>
    public long LastVisibleRow => LastVisibleRowIn(ViewportHeight);

    /// <summary>Not every row fits in the viewport: there is something to scroll.</summary>
    internal bool CanScroll
    {
        get
        {
            (long maxFirst, double maxPixel) = MaxOffset();
            return maxFirst > 0 || maxPixel > 0;
        }
    }

    /// <summary>
    /// The offset as a fraction of the scroll range: 0 at the top, exactly 1 when the last row's bottom edge is on the
    /// viewport's bottom edge, 0 when nothing scrolls. The offset in rows is a double, exact to far below a pixel for any
    /// row count a log has.
    /// </summary>
    internal double ScrollFraction
    {
        get
        {
            (long maxFirst, double maxPixel) = MaxOffset();
            if (maxFirst == 0 && maxPixel == 0)
                return 0;
            if (_firstRow > maxFirst || (_firstRow == maxFirst && _pixelInRow >= maxPixel))
                return 1;
            double rh = RowHeight;
            return Math.Clamp((_firstRow + _pixelInRow / rh) / (maxFirst + maxPixel / rh), 0, 1);
        }
    }

    /// <summary>The part of the rows the viewport shows, 0 to 1 (1 when every row fits).</summary>
    internal double ViewFraction =>
        _count == 0 ? 1 : Math.Clamp(ViewportHeight / (_count * RowHeight), 0, 1);

    /// <summary>
    /// Shows <paramref name="rows"/>, with <paramref name="commits"/>[i] the commit of row i (a shorter list leaves the
    /// rest without subject). O(1): the lists are read at draw time, so append-only lists can grow and be set again to
    /// show the new count; the offset and selection stay where they are, clamped. Call on the UI thread, and never
    /// change a list the canvas holds from another thread.
    /// </summary>
    public void SetRows(IReadOnlyList<GraphRow> rows, IReadOnlyList<Commit> commits)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(commits);
        if (_source is not GraphListSource list || !ReferenceEquals(rows, list.Rows))
            _columnLanes = 1;
        SetSource(new GraphListSource(rows, commits));
    }

    /// <summary>
    /// Shows <paramref name="source"/>'s rows. O(1): the source is read at draw time. The offset and selection stay
    /// where they are, clamped (the caller moves them to follow the rows). UI thread.
    /// </summary>
    internal void SetSource(GraphRowSource source)
    {
        _source = source;
        _count = source.Count;
        if (SelectedRow >= _count)
            SelectedRow = -1;
        if (_selectedRows.Count > 0)
        {
            long count = _count;
            _selectedRows.RemoveWhere(row => row >= count);
            if (_selectedRows.Count < 2 || SelectedRow < 0)
                _selectedRows.Clear();
        }

        if (_anchor >= _count)
            _anchor = -1;
        // Other rows: the stack goes (a drag goes on; its drop is checked against the refs read then).
        _stackRow = -1;
        _stackHovered = null;
        SetOffset(_firstRow, _pixelInRow);
        _canvas.Invalidate();
    }

    /// <summary>
    /// The graph is gone for good (its repo layout was unmounted): drops its rows and takes its Win2D canvas out of the
    /// tree, as Win2D asks of a control that is not reused (its event handlers would otherwise keep it alive). Call on
    /// the UI thread, outside a layout pass; the graph draws nothing after it.
    /// </summary>
    internal void Release()
    {
        _released = true;
        Detach();
        _source = Empty;
        _count = 0;
        SelectedRow = -1;
        _selectedRows.Clear();
        _anchor = -1;
        _canvas.RemoveFromVisualTree();
    }

    /// <summary>Loaded (and at construction): handles the CanvasControl's events again, runs the thumb's timer and
    /// redraws; the renderers come back on the next draw. Not after <see cref="Release"/>. Idempotent.</summary>
    private void Attach()
    {
        if (_released || _attached)
            return;
        _attached = true;
        _canvas.Draw += OnDraw;
        _canvas.CreateResources += OnCreateResources;
        _scrollBar.Attach();
        _canvas.Invalidate();
    }

    /// <summary>
    /// Unloaded or released: stops the thumb's timer and ends a drag or hover (the thumb is hidden until the next scroll
    /// or hover), forgets a right press, detaches from the CanvasControl (whose device would otherwise keep this control
    /// alive) and disposes the renderers and the avatars' drawings. Idempotent.
    /// </summary>
    private void Detach()
    {
        _scrollBar.Detach();
        _rightPressRow = -1;
        if (_attached)
        {
            _attached = false;
            _canvas.Draw -= OnDraw;
            _canvas.CreateResources -= OnCreateResources;
        }

        Avatars?.Reset();
        if (!_disposedRenderers)
        {
            _disposedRenderers = true;
            _renderer.Dispose();
            _badges.Dispose();
        }
    }

    /// <summary>The renderers an unload disposed, made again (before a draw).</summary>
    private void EnsureRenderers()
    {
        if (!_disposedRenderers)
            return;
        _disposedRenderers = false;
        _renderer = new GraphRowRenderer(_metrics);
        _badges = new RefBadgeRenderer();
    }

    /// <summary>Scrolls <paramref name="row"/> to the top of the viewport, or as near as the end allows.</summary>
    public void ScrollToRow(long row) => SetOffset(Math.Clamp(row, 0, Math.Max(0, _count - 1)), 0);

    /// <summary>Scrolls to the end: the last row's bottom edge on the viewport's bottom edge.</summary>
    public void ScrollToEnd()
    {
        (long first, double pixel) = MaxOffset();
        SetOffset(first, pixel);
    }

    /// <summary>Scrolls to <paramref name="first"/> at the top, <paramref name="pixel"/> epx of it scrolled off,
    /// clamped to the rows.</summary>
    internal void ScrollTo(long first, double pixel) => SetOffset(first, pixel);

    /// <summary>Scrolls just enough for <paramref name="row"/> to be wholly on screen.</summary>
    internal void ScrollIntoView(long row)
    {
        if (row < 0 || row >= _count)
            return;
        double top = TopOfRow(row);
        if (top < 0)
            SetOffset(row, 0);
        else if (top + RowHeight > ViewportHeight)
            ScrollByPixels(top + RowHeight - ViewportHeight);
    }

    /// <summary>Scrolls by <paramref name="dy"/> epx, down when positive, clamped to the rows.</summary>
    public void ScrollByPixels(double dy)
    {
        if (double.IsFinite(dy))
            SetOffset(_firstRow, _pixelInRow + dy);
    }

    /// <summary>
    /// Scrolls to <paramref name="fraction"/> of the scroll range: 0 or less is the top, 1 or more exactly the end (the
    /// last row's bottom edge on the viewport's bottom edge), in between proportionally.
    /// </summary>
    internal void ScrollToFraction(double fraction)
    {
        if (double.IsNaN(fraction))
            return;
        if (fraction <= 0)
        {
            SetOffset(0, 0);
            return;
        }

        (long maxFirst, double maxPixel) = MaxOffset();
        if (fraction >= 1)
        {
            SetOffset(maxFirst, maxPixel);
            return;
        }

        double rh = RowHeight;
        double rows = fraction * (maxFirst + maxPixel / rh);
        double first = Math.Floor(rows);
        SetOffset((long)first, (rows - first) * rh);
    }

    /// <summary>Scrolls one viewport up (<paramref name="direction"/> -1) or down (+1).</summary>
    internal void ScrollByPage(int direction) => ScrollByPixels(Math.Sign(direction) * ViewportHeight);

    /// <summary>The row under <paramref name="y"/> (epx from the viewport's top), -1 when there is none.</summary>
    public long HitTest(double y)
    {
        if (!(y >= 0 && y < ViewportHeight) || _count == 0)
            return -1;
        long row = _firstRow + (long)Math.Floor((y + _pixelInRow) / RowHeight);
        return row < _count ? row : -1;
    }

    /// <summary>
    /// The top edge of <paramref name="row"/> in epx from the viewport's top (negative above it). The row difference is
    /// taken in integers first, so it is exact for any row of a large log.
    /// </summary>
    public double TopOfRow(long row) => (row - _firstRow) * RowHeight - _pixelInRow;

    /// <summary>Where <paramref name="row"/> is drawn in this control's coordinates (the rows' viewport starts at its
    /// top left), cut to the viewport: the onboarding tour's WIP row (wipRowFrame in GraphView.swift at dc864cb). Null for
    /// no such row, or one scrolled out of view.</summary>
    internal Windows.Foundation.Rect? RowRect(long row)
    {
        if (row < 0 || row >= _count || ViewportWidth <= 0)
            return null;
        double top = TopOfRow(row);
        double bottom = Math.Min(top + RowHeight, ViewportHeight);
        top = Math.Max(top, 0);
        return bottom > top ? new Windows.Foundation.Rect(0, top, ViewportWidth, bottom - top) : null;
    }

    /// <summary>Selects <paramref name="row"/> alone (-1 for none) and redraws in the same frame.</summary>
    public void Select(long row)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(row, -1);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(row, Math.Max(_count, 0));
        _anchor = row;
        if (row == SelectedRow && _selectedRows.Count == 0)
            return;
        _selectedRows.Clear();
        SelectedRow = row;
        _canvas.Invalidate();
    }

    /// <summary>Where a Shift press selects from (the last row pressed without Shift); -1 for none.</summary>
    internal long AnchorRow => _anchor;

    /// <summary>Moves the anchor to <paramref name="row"/> (-1, or a row outside the log: none), as the graph maps it
    /// to the rows of new data. Raises nothing. UI thread.</summary>
    internal void SetAnchor(long row) => _anchor = row >= 0 && row < _count ? row : -1;

    /// <summary>
    /// Selects <paramref name="rows"/> (the rows outside the log left out), <paramref name="primary"/> the last one
    /// pressed; one row or none is a plain <see cref="Select"/>. The anchor stays (<see cref="SetAnchor"/> moves it).
    /// Raises nothing (the graph keeps its selection across a reload). UI thread.
    /// </summary>
    internal void SelectRows(long primary, IEnumerable<long> rows)
    {
        _selectedRows.Clear();
        foreach (long row in rows)
        {
            if (row >= 0 && row < _count)
                _selectedRows.Add(row);
        }

        if (_selectedRows.Count < 2 || !_selectedRows.Contains(primary))
        {
            long single = _selectedRows.Contains(primary) ? primary : _selectedRows.Count > 0 ? _selectedRows.Min() : -1;
            long anchor = _anchor;
            _selectedRows.Clear();
            Select(single);
            _anchor = anchor;
            _canvas.Invalidate();
            return;
        }

        SelectedRow = primary;
        _canvas.Invalidate();
    }

    /// <summary>A left press on the rows (not the scroll bar) at <paramref name="row"/> (-1: none under the pointer):
    /// the graph takes the focus and the row is selected, drawn in the same frame; with Ctrl it is toggled in the
    /// selection, with Shift the rows from the anchor to it are selected (Ctrl+Shift: added).</summary>
    internal void PressRow(long row, VirtualKeyModifiers modifiers = VirtualKeyModifiers.None)
    {
        Focus(FocusState.Pointer);
        if (row < 0)
            return;
        bool control = modifiers.HasFlag(VirtualKeyModifiers.Control);
        if (modifiers.HasFlag(VirtualKeyModifiers.Shift) && _anchor >= 0 && _anchor < _count)
            SelectRange(row, add: control, keep: control ? null : ShiftPressed?.Invoke(row));
        else if (control)
            ToggleRow(row);
        else
            SelectByUser(row);
    }

    /// <summary>A Ctrl press: <paramref name="row"/> joins the selection (the last one pressed), or leaves it; the only
    /// selected row stays selected. The anchor moves to it.</summary>
    private void ToggleRow(long row)
    {
        if (SelectedRow < 0)
        {
            SelectByUser(row);
            return;
        }

        _anchor = row;
        if (_selectedRows.Count == 0)
        {
            if (row == SelectedRow)
                return;
            _selectedRows.Add(SelectedRow);
            _selectedRows.Add(row);
            SelectedRow = row;
        }
        else if (_selectedRows.Remove(row))
        {
            if (row == SelectedRow)
                SelectedRow = _selectedRows.Min();
            if (_selectedRows.Count == 1)
            {
                // One row left: a plain selection of it.
                _selectedRows.Clear();
                _canvas.Invalidate();
                RowSelected?.Invoke(SelectedRow);
                return;
            }
        }
        else if (_selectedRows.Count < MaxSelectedRows)
        {
            _selectedRows.Add(row);
            SelectedRow = row;
        }

        _canvas.Invalidate();
        RowsSelected?.Invoke();
    }

    /// <summary>A Shift press or Shift+Up/Down: the rows from the anchor to <paramref name="row"/> (at most
    /// <see cref="MaxSelectedRows"/> from the anchor on), added to the selection with <paramref name="add"/> (Ctrl);
    /// <paramref name="row"/> becomes the last one pressed, the anchor stays. With <paramref name="keep"/>, only the
    /// rows it keeps.</summary>
    private void SelectRange(long row, bool add, Predicate<long>? keep = null)
    {
        long step = row >= _anchor ? 1 : -1;
        long end = Math.Abs(row - _anchor) >= MaxSelectedRows ? _anchor + step * (MaxSelectedRows - 1) : row;
        bool hadSeveral = _selectedRows.Count > 0;
        if (!add)
            _selectedRows.Clear();
        else if (_selectedRows.Count == 0 && SelectedRow >= 0)
            _selectedRows.Add(SelectedRow);
        long last = _anchor;
        for (long r = _anchor; ; r += step)
        {
            if (_selectedRows.Count >= MaxSelectedRows && !_selectedRows.Contains(r))
                break;
            if (keep is null || keep(r))
            {
                _selectedRows.Add(r);
                last = r;
            }

            if (r == end)
                break;
        }

        if (_selectedRows.Count < 2)
        {
            // One row: a plain selection of it (also when it was the selected one among several).
            _selectedRows.Clear();
            bool changed = hadSeveral || last != SelectedRow;
            SelectedRow = last;
            _canvas.Invalidate();
            if (changed)
                RowSelected?.Invoke(last);
            return;
        }

        SelectedRow = last;
        _canvas.Invalidate();
        RowsSelected?.Invoke();
    }

    /// <summary>Draws again (what the source tells changed, e.g. the search's dimming).</summary>
    internal void Redraw() => _canvas.Invalidate();

    /// <summary>
    /// Scrolls <paramref name="row"/> to the middle of the rows' area when it is not wholly in it; the bottom
    /// <paramref name="bottomInset"/> epx (the open search bar) count as hidden.
    /// </summary>
    internal void CenterIfHidden(long row, double bottomInset)
    {
        if (row < 0 || row >= _count)
            return;
        double top = TopOfRow(row);
        double visible = Math.Max(RowHeight, ViewportHeight - bottomInset);
        if (top >= 0 && top + RowHeight <= visible)
            return;
        ScrollByPixels(top + RowHeight / 2 - visible / 2);
    }

    /// <summary>Selects <paramref name="row"/> alone as the user did (<see cref="RowSelected"/>).</summary>
    internal void SelectByUser(long row)
    {
        // The selected row again (a click on it): nothing changes, as on the Mac; one of several selects it alone.
        if (row < -1 || row >= _count)
            return;
        if (row == SelectedRow && _selectedRows.Count == 0)
        {
            _anchor = row;
            return;
        }

        Select(row);
        RowSelected?.Invoke(row);
    }

    /// <summary>The name of <paramref name="row"/> (its message); empty outside the rows.</summary>
    public string SubjectOf(long row) => row < 0 || row >= _count ? "" : _source.NameOf(row);

    /// <summary>The lane of <paramref name="row"/>'s node; -1 outside the rows.</summary>
    internal int LaneOf(long row) => row < 0 || row >= _count ? -1 : _source.RowAt(row).Lane;

    protected override AutomationPeer OnCreateAutomationPeer() => new GraphAutomationPeer(this);

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_canvas);
        var position = point.Position;
        _rightPressRow = -1;
        if (position.X < 0 || position.X >= _canvas.ActualWidth)
        {
            base.OnPointerPressed(e);
            return;
        }

        _drag = null;
        OverlayScrollState bar = ScrollState();
        if (OverlayScrollBar.Contains(bar, position.X, position.Y))
        {
            if (point.Properties.IsLeftButtonPressed)
                PressScrollBar(bar, position.Y, e.Pointer);
            e.Handled = true;
            return;
        }

        // On the hover stack's card the press is for the stack's row (its badges take presses, menus and drags);
        // elsewhere the stack goes (beginPress in GraphView.swift at d4ecc67).
        (long row, RefBadge? badge, bool stacked) = HitBadge(position);
        if (!stacked)
            HideStack();

        // A pull request chip opens its pull request at once; the row's selection and its detail are left alone (a row
        // select would close the pull request again), as on the Mac.
        if (!stacked && point.Properties.IsLeftButtonPressed && PressPullRequest(position))
        {
            e.Handled = true;
            return;
        }

        if (!stacked && point.Properties.IsLeftButtonPressed
            && LinePressed?.Invoke(LineHitAt(position.X, position.Y)) == true)
        {
            // As a row press would: Esc then reaches the graph to clear the focus.
            Focus(FocusState.Pointer);
            e.Handled = true;
            return;
        }

        if (point.Properties.IsRightButtonPressed)
        {
            _rightPressRow = row;
            // A right press on a selected row keeps the selection: its menu is for the selected rows (Compare).
            if (row >= 0 && IsRowSelected(row))
            {
                Focus(FocusState.Pointer);
                e.Handled = true;
                return;
            }

            PressRow(row);
        }
        else
        {
            LineHovered?.Invoke(GraphLineHit.None);
            PressRow(row, e.KeyModifiers);
            // A branch badge drags once the pointer moves past the threshold (the row is selected already, as on the
            // Mac); a Ctrl or Shift press only selects.
            if (point.Properties.IsLeftButtonPressed && badge is { Kind: RefBadgeKind.Branch } branch && row >= 0
                && (e.KeyModifiers & (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift)) == 0)
            {
                _drag = new BadgeDrag(row, branch, position, _source.RowAt(row).Color);
            }
        }

        e.Handled = true;
    }

    /// <summary>
    /// A touch or pen long-press on a row (follow-up #27): the row under it is hit-tested (selected when it is not
    /// already) and its menu opens there, as a right click's does. A mouse never raises it; the long-press's
    /// ContextRequested (which carries a position) is left to this, so one menu opens.
    /// </summary>
    protected override void OnHolding(HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started || e.PointerDeviceType == PointerDeviceType.Mouse)
        {
            base.OnHolding(e);
            return;
        }

        var position = e.GetPosition(_canvas);
        (long row, RefBadge? badge, _) = position.X >= 0 && position.X < _canvas.ActualWidth
            && !InScrollBarZone(position.X, position.Y)
                ? HitBadge(position)
                : (-1, null, false);
        if (row < 0)
        {
            base.OnHolding(e);
            return;
        }

        if (!IsRowSelected(row))
            SelectByUser(row);
        RowContextRequested?.Invoke(row, position, badge);
        e.Handled = true;
    }

    /// <summary>A double-click or double tap on a badge: <see cref="BadgeDoubleTapped"/> (its first press already
    /// selected the row). Elsewhere it does nothing.</summary>
    protected override void OnDoubleTapped(DoubleTappedRoutedEventArgs e)
    {
        var position = e.GetPosition(_canvas);
        (long row, RefBadge? hit, bool stacked) = position.X >= 0 && position.X < _canvas.ActualWidth
            && !InScrollBarZone(position.X, position.Y)
                ? HitBadge(position)
                : (-1, null, false);
        // A double-click on a chip opened its pull request (its two presses): it never activates (checks out) the badge.
        if (row >= 0 && !stacked && PullRequestAt(row, position) is not null)
        {
            e.Handled = true;
            return;
        }

        if (row < 0 || hit is not { } badge)
        {
            base.OnDoubleTapped(e);
            return;
        }

        BadgeDoubleTapped?.Invoke(row, badge);
        e.Handled = true;
    }

    /// <summary>The badge the last frame drew in <paramref name="row"/> under <paramref name="position"/> (in the
    /// canvas), when the row still has it (a reload since may have moved the rows); null for none.</summary>
    private RefBadge? BadgeAt(long row, Windows.Foundation.Point position) =>
        row < 0 || row >= _count || _disposedRenderers
            ? null
            : Listed(row, _badges.BadgeAt(row, position.X, position.Y - TopOfRow(row)));

    /// <summary><paramref name="badge"/> as <paramref name="row"/>'s badges list it now; null when they no longer have
    /// it (a reload since the frame drew it) or for none.</summary>
    private RefBadge? Listed(long row, RefBadge? badge)
    {
        if (badge is null || _source.TextOf(row).Badges is not { } badges)
            return null;
        for (int i = 0; i < badges.Count; i++)
        {
            if (badges[i].Equals(badge))
                return badges[i];
        }

        return null;
    }

    /// <summary>What <paramref name="position"/> (in the canvas) is on: on the hover stack's card, the stack's row and
    /// its badge there (<paramref name="position"/> off its badges: none), <c>Stacked</c> true; elsewhere the row under
    /// it and the badge the last frame drew there (routedRow and badge(at:) in GraphView.swift at d4ecc67).</summary>
    private (long Row, RefBadge? Badge, bool Stacked) HitBadge(Windows.Foundation.Point position)
    {
        if (_stackRow >= 0 && _stackRow < _count && !_disposedRenderers)
        {
            double y = position.Y - TopOfRow(_stackRow);
            if (_badges.StackContains(position.X, y))
                return (_stackRow, Listed(_stackRow, _badges.StackBadgeAt(position.X, y)), true);
        }

        long row = HitTest(position.Y);
        return (row, BadgeAt(row, position), false);
    }

    /// <summary>
    /// The hover stack follows the pointer at <paramref name="position"/> (hoverRefs in GraphView.swift at d4ecc67): it
    /// stays while the pointer is on its card (the badge under it lit), shows for the row whose refs cell is under the
    /// pointer when that cell drew a badge cut or left out, and goes otherwise. Redraws only on a change.
    /// </summary>
    private void FollowStack(Windows.Foundation.Point position)
    {
        long stack = -1;
        RefBadge? hovered = null;
        if (_columns is { } columns && columns[GraphColumn.Refs] is { IsShown: true } refs && !_disposedRenderers
            && !InScrollBarZone(position.X, position.Y))
        {
            double y = _stackRow >= 0 && _stackRow < _count ? position.Y - TopOfRow(_stackRow) : 0;
            if (_stackRow >= 0 && _stackRow < _count && _badges.StackContains(position.X, y))
            {
                stack = _stackRow;
                hovered = Listed(_stackRow, _badges.StackBadgeAt(position.X, y));
            }
            else if (HitTest(position.Y) is var row and >= 0 && position.X >= refs.X && position.X < refs.Right
                     && _badges.IsCut(row))
            {
                stack = row;
            }
        }

        if (stack == _stackRow && Equals(hovered, _stackHovered))
            return;
        _stackRow = stack;
        _stackHovered = hovered;
        _canvas.Invalidate();
    }

    /// <summary>Takes the hover stack away (the pointer left, a press elsewhere, a scroll, new rows).</summary>
    private void HideStack()
    {
        if (_stackRow < 0)
            return;
        _stackRow = -1;
        _stackHovered = null;
        _canvas.Invalidate();
    }

    /// <summary>The branch badge a drop of <paramref name="source"/> at <paramref name="position"/> (in the canvas)
    /// lands on (dropTarget in GraphView.swift at d4ecc67): a branch badge of another ref, in a row or the hover stack;
    /// null anywhere else (outside the rows, the scroll bar, between badges, a tag, the same ref).</summary>
    private (long Row, RefBadge Badge, bool Stacked)? DropTargetAt(Windows.Foundation.Point position, RefBadge source)
    {
        if (position.X < 0 || position.X >= _canvas.ActualWidth || position.Y < 0 || position.Y >= ViewportHeight
            || InScrollBarZone(position.X, position.Y))
        {
            return null;
        }

        (long row, RefBadge? badge, bool stacked) = HitBadge(position);
        if (row < 0 || badge is not { Kind: RefBadgeKind.Branch } target
            || (target.IsLocal == source.IsLocal && string.Equals(target.Name, source.Name, StringComparison.Ordinal)))
        {
            return null;
        }

        return (row, target, stacked);
    }

    /// <summary>The pointer moved from <paramref name="start"/> to <paramref name="now"/> (epx) past the system's drag
    /// threshold (SM_CXDRAG / SM_CYDRAG, physical pixels on either side of the press, made epx with the display's
    /// scale), as a drag in Explorer starts.</summary>
    private bool PastDragThreshold(Windows.Foundation.Point start, Windows.Foundation.Point now)
    {
        double scale = XamlRoot?.RasterizationScale is > 0 and var raster ? raster : 1;
        double cx = Math.Max(1, GetSystemMetrics(SmCxDrag)) / scale;
        double cy = Math.Max(1, GetSystemMetrics(SmCyDrag)) / scale;
        return Math.Abs(now.X - start.X) > cx || Math.Abs(now.Y - start.Y) > cy;
    }

    /// <summary>Ends a badge drag without a drop (Esc, a lost capture): the ghost goes.</summary>
    private void CancelDrag()
    {
        if (_drag is not { } drag)
            return;
        _drag = null;
        if (drag.Dragging)
            _canvas.Invalidate();
    }

    private const int SmCxDrag = 68;
    private const int SmCyDrag = 69;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    /// <summary>A left press at <paramref name="position"/> (in the canvas) on a chip the last frame drew: raises
    /// <see cref="PullRequestPressed"/> and is true; false when no chip is there or nothing listens.</summary>
    private bool PressPullRequest(Windows.Foundation.Point position)
    {
        if (PullRequestPressed is not { } pressed || PullRequestAt(HitTest(position.Y), position) is not { } pull)
            return false;
        pressed(pull);
        return true;
    }

    /// <summary>The pull request whose chip the last frame drew in <paramref name="row"/> under
    /// <paramref name="position"/> (in the canvas); null for none.</summary>
    private PullRequestChip? PullRequestAt(long row, Windows.Foundation.Point position) =>
        row < 0 || row >= _count || _disposedRenderers
            ? null
            : _badges.PullRequestAt(row, position.X, position.Y - TopOfRow(row));

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_canvas);
        var position = point.Position;
        if (_scrollBar.IsDragging)
        {
            // NaN (the thumb cannot travel, e.g. the viewport shrank) scrolls nowhere.
            ScrollToFraction(_scrollBar.DragFraction(ScrollState(), position.Y));
            e.Handled = true;
            return;
        }

        if (_drag is { } drag)
        {
            if (!point.Properties.IsLeftButtonPressed)
            {
                CancelDrag();
            }
            else
            {
                if (!drag.Dragging && PastDragThreshold(drag.Start, position) && CapturePointer(e.Pointer))
                {
                    drag.Dragging = true;
                    LineHovered?.Invoke(GraphLineHit.None);
                }

                if (drag.Dragging)
                {
                    // The ghost follows the pointer; a stacked badge takes drops too, so the stack follows it.
                    drag.At = position;
                    FollowStack(position);
                    drag.Target = DropTargetAt(position, drag.Badge);
                    _canvas.Invalidate();
                    e.Handled = true;
                    return;
                }
            }
        }

        _scrollBar.SetHover(InScrollBarZone(position.X, position.Y));
        if (!point.IsInContact)
            FollowStack(position);
        // A drag (a button down) arms no line.
        LineHovered?.Invoke(point.IsInContact ? GraphLineHit.None : LineHitAt(position.X, position.Y));
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        var released = e.GetCurrentPoint(_canvas);
        if (_drag is { } drag)
        {
            _drag = null;
            if (drag.Dragging)
            {
                // The menu opens where the badge was dropped, after the drag has ended (acceptDrop); nowhere else.
                ReleasePointerCapture(e.Pointer);
                _canvas.Invalidate();
                if (DropTargetAt(released.Position, drag.Badge) is { } target)
                    BadgeDropped?.Invoke(drag.Row, drag.Badge, target.Row, target.Badge, released.Position);
                e.Handled = true;
                return;
            }
        }

        if (!_scrollBar.IsDragging && released.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased)
        {
            // Only on the row the right press selected: never another row the pointer moved to, nor after a press
            // outside the rows.
            long pressed = _rightPressRow;
            _rightPressRow = -1;
            if (pressed >= 0 && !InScrollBarZone(released.Position.X, released.Position.Y)
                && released.Position.X >= 0 && released.Position.X < _canvas.ActualWidth
                && HitBadge(released.Position) is { } hit && hit.Row == pressed)
            {
                RowContextRequested?.Invoke(pressed, released.Position, hit.Badge);
                e.Handled = true;
                return;
            }
        }

        if (!_scrollBar.IsDragging)
        {
            base.OnPointerReleased(e);
            return;
        }

        _scrollBar.EndDrag();
        ReleasePointerCapture(e.Pointer);
        var position = e.GetCurrentPoint(_canvas).Position;
        _scrollBar.SetHover(InScrollBarZone(position.X, position.Y));
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        // A right press released elsewhere opens no menu later; a badge drag ends without a drop.
        _rightPressRow = -1;
        CancelDrag();
        if (_scrollBar.IsDragging)
            _scrollBar.EndDrag();
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerExited(PointerRoutedEventArgs e)
    {
        // A right press released outside the canvas opens no menu on a later right click.
        _rightPressRow = -1;
        if (!_scrollBar.IsDragging)
            _scrollBar.SetHover(false);
        if (_drag is not { Dragging: true })
            HideStack();
        LineHovered?.Invoke(GraphLineHit.None);
        base.OnPointerExited(e);
    }

    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.IsHorizontalMouseWheel)
        {
            base.OnPointerWheelChanged(e);
            return;
        }

        ScrollByPixels(-properties.MouseWheelDelta / 120.0 * WheelRows * RowHeight);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        // Esc ends a badge drag without a drop (the Mac's drag session cancelled).
        if (e.Key == VirtualKey.Escape && _drag is { Dragging: true })
        {
            CancelDrag();
            ReleasePointerCaptures();
            e.Handled = true;
            return;
        }

        double page = Math.Max(RowHeight, ViewportHeight - RowHeight);
        bool shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        switch (e.Key)
        {
            case VirtualKey.Up:
                MoveSelection(-1, shift);
                break;
            case VirtualKey.Down:
                MoveSelection(1, shift);
                break;
            case VirtualKey.PageUp:
                ScrollByPixels(-page);
                break;
            case VirtualKey.PageDown:
                ScrollByPixels(page);
                break;
            case VirtualKey.Home:
                ScrollToRow(0);
                break;
            case VirtualKey.End:
                ScrollToEnd();
                break;
            default:
                base.OnKeyDown(e);
                return;
        }

        e.Handled = true;
    }

    /// <summary>
    /// Up or Down: selects the row above or below the selected one (with none, the top row on screen) and scrolls it
    /// into view; with <paramref name="extend"/> (Shift) the rows from the anchor to it.
    /// </summary>
    private void MoveSelection(int direction, bool extend = false)
    {
        if (_count == 0)
            return;
        long row = SelectedRow < 0
            ? Math.Max(0, TopOfRow(_firstRow) < 0 && _firstRow + 1 < _count ? _firstRow + 1 : _firstRow)
            : Math.Clamp(SelectedRow + direction, 0, _count - 1);
        if (extend && SelectedRow >= 0 && _anchor >= 0 && _anchor < _count)
        {
            if (row != SelectedRow)
                SelectRange(row, add: false);
        }
        else if (row != SelectedRow || _selectedRows.Count > 0)
        {
            SelectByUser(row);
        }

        ScrollIntoView(SelectedRow);
    }

    /// <summary>The bottom row on screen in a viewport <paramref name="height"/> tall, -1 when there is none.</summary>
    private long LastVisibleRowIn(double height)
    {
        if (_count == 0 || height <= 0)
            return -1;
        long rows = (long)Math.Ceiling((height + _pixelInRow) / RowHeight);
        return Math.Min(_count - 1, _firstRow + Math.Max(1, rows) - 1);
    }

    /// <summary>
    /// The largest offset: the last row's bottom edge on the viewport's bottom edge, or the top when every row fits.
    /// Computed from the viewport in rows, so no large product is involved.
    /// </summary>
    private (long First, double Pixel) MaxOffset()
    {
        double rh = RowHeight;
        double height = ViewportHeight;
        if (height <= 0)
            return (Math.Max(0, _count - 1), 0);

        long fullRows = (long)Math.Floor(height / rh);
        double rest = height - fullRows * rh;
        long first = rest > 0 ? _count - fullRows - 1 : _count - fullRows;
        if (first < 0)
            return (0, 0);
        return (first, rest > 0 ? rh - rest : 0);
    }

    /// <summary>Moves to (<paramref name="first"/>, <paramref name="pixel"/>), normalized and clamped, and redraws.</summary>
    private void SetOffset(long first, double pixel)
    {
        double rh = RowHeight;
        if (!double.IsFinite(pixel))
            return;

        if (pixel < 0 || pixel >= rh)
        {
            // Never more rows than the log has: anything past it clamps below.
            double rows = Math.Clamp(Math.Floor(pixel / rh), -(double)(_count + 1), _count + 1);
            first += (long)rows;
            pixel = Math.Clamp(pixel - rows * rh, 0, rh);
            if (pixel >= rh)
            {
                first++;
                pixel = 0;
            }
        }

        (long maxFirst, double maxPixel) = MaxOffset();
        if (first < 0)
            (first, pixel) = (0, 0);
        else if (first > maxFirst || (first == maxFirst && pixel > maxPixel))
            (first, pixel) = (maxFirst, maxPixel);

        if (first == _firstRow && pixel == _pixelInRow)
            return;
        _firstRow = first;
        _pixelInRow = pixel;
        _scrollBar.Show();
        // Another row is under the pointer now: its line arms only after the next move's dwell, its stack after the next
        // move.
        LineHovered?.Invoke(GraphLineHit.None);
        _stackRow = -1;
        _stackHovered = null;
        _canvas.Invalidate();
    }

    private void OnViewportChanged() => SetOffset(_firstRow, _pixelInRow);

    /// <summary>
    /// What (<paramref name="x"/>, <paramref name="y"/>) (canvas epx) is on in the graph column (lineHit in
    /// App/Graph/GraphView.swift at 52c12c9): the line there as <see cref="DrawColumns"/> draws it, else the commit node;
    /// none outside the graph column, in the scroll bar's zone, and without columns. Allocates nothing.
    /// </summary>
    private GraphLineHit LineHitAt(double x, double y)
    {
        if (_columns is not { } columns || InScrollBarZone(x, y))
            return GraphLineHit.None;
        GraphColumnSpan graph = columns[GraphColumn.Graph];
        long r = HitTest(y);
        if (r < 0 || !graph.IsShown || x < graph.X || x >= graph.X + graph.Width)
            return GraphLineHit.None;

        GraphRow row = _source.RowAt(r);
        int own = _source.CommitIndexOf(r);
        float width = (float)graph.Width;
        var local = new Vector2((float)(x - graph.X), (float)(y - TopOfRow(r)));
        bool hasRefs = columns[GraphColumn.Refs].IsShown && _source.TextOf(r).Badges is { Count: > 0 };
        int line = _renderer.LineOwner(local, row, own, hasRefs, width, Math.Max(1, _logLanes));
        if (line >= 0)
            return new GraphLineHit(line, -1);
        return own >= 0 && _renderer.IsOnNode(local, row, width) ? new GraphLineHit(-1, own) : GraphLineHit.None;
    }

    /// <summary>The scroll bar's view of the offset and viewport (the automation peer's fractions).</summary>
    private OverlayScrollState ScrollState() =>
        new(ViewportWidth, ViewportHeight, ScrollFraction, ViewFraction, CanScroll);

    /// <summary>The point (canvas epx) is over the scroll bar's zone, the canvas's right strip, while the rows scroll.</summary>
    private bool InScrollBarZone(double x, double y) => OverlayScrollBar.Contains(ScrollState(), x, y);

    /// <summary>A left press at <paramref name="y"/> in the scroll bar's zone: drags the thumb, or pages above or below it.</summary>
    private void PressScrollBar(in OverlayScrollState bar, double y, Pointer pointer)
    {
        switch (OverlayScrollBar.Press(bar, y))
        {
            case OverlayScrollPress.PageUp:
                ScrollByPage(-1);
                break;
            case OverlayScrollPress.PageDown:
                ScrollByPage(1);
                break;
            case OverlayScrollPress.Thumb when CapturePointer(pointer):
                _scrollBar.BeginDrag(bar, y);
                break;
        }
    }

    private void DrawScrollBar(CanvasDrawingSession ds)
    {
        // The opacity first: a hidden thumb (most frames) costs no geometry.
        double opacity = _scrollBar.Opacity();
        if (opacity > 0)
            _scrollBar.Draw(ds, ScrollState(), opacity);
    }

    private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args) =>
        ReleaseDeviceResources();

    private void ReleaseDeviceResources()
    {
        _renderer.ResetDeviceResources();
        Avatars?.Reset();
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        long started = Stopwatch.GetTimestamp();
        EnsureRenderers();
        _badges.BeginFrame();
        CanvasDrawingSession ds = args.DrawingSession;
        double rh = RowHeight;
        double height = sender.ActualHeight;
        float width = (float)sender.ActualWidth;
        long first = _count == 0 ? -1 : _firstRow;
        long last = LastVisibleRowIn(height);
        bool lastFull = false;

        if (last >= 0)
        {
            if (_columns is { } columns)
            {
                DrawColumns(ds, columns, first, last, width);
                DrawStackAndDrag(ds, columns, first, last);
            }
            else
            {
                DrawGraphAndSubjects(ds, first, last, width);
            }

            lastFull = (last - first + 1) * rh - _pixelInRow <= height + 0.001;
        }

        DrawScrollBar(ds);

        DrawCompleted?.Invoke(
            this,
            new GraphDrawInfo(Stopwatch.GetElapsedTime(started).TotalMilliseconds, first, last, lastFull, SelectedRow));
    }

    /// <summary>Without columns: the graph in a column fitted to the lanes seen so far, the subject after it.</summary>
    private void DrawGraphAndSubjects(CanvasDrawingSession ds, long first, long last, float width)
    {
        double rh = RowHeight;
        for (long r = first; r <= last; r++)
            _columnLanes = Math.Max(_columnLanes, _source.RowAt(r).Width);

        GraphMetrics m = _renderer.Metrics;
        float column = (float)Math.Min(m.Width(_columnLanes), Math.Max(m.MinColumnWidth, width * 0.5));
        float textX = column + TextGap;
        float textWidth = width - textX - TextGap;
        bool drawText = DrawSubjects && textWidth > 0;

        for (long r = first; r <= last; r++)
        {
            // Viewport coordinates: the integer row difference first, so the float stays small.
            float top = (float)((r - first) * rh - _pixelInRow);
            bool selected = IsRowSelected(r);
            GraphRow row = _source.RowAt(r);
            _renderer.DrawRow(ds, row, top, column, selected, _columnLanes);
            if (drawText && _source.NameOf(r) is { Length: > 0 } subject)
                _renderer.DrawSubject(ds, subject, textX, top, textWidth, selected);
        }
    }

    /// <summary>
    /// With columns: each row's selection fill (from its node to the right edge), its graph part in the graph column,
    /// then its message, author and date in theirs. A faded row (another worktree's, or a branch's the search did not
    /// match) draws its node, band, badges and texts faded. The badges go in the refs column, their line on to the node;
    /// a commit's node shows its author's avatar.
    /// </summary>
    private void DrawColumns(CanvasDrawingSession ds, GraphColumnLayout columns, long first, long last, float width)
    {
        double rh = RowHeight;
        GraphMetrics m = _renderer.Metrics;
        GraphColumnSpan graph = columns[GraphColumn.Graph];
        float graphX = (float)graph.X;
        float graphWidth = (float)graph.Width;
        int lanes = Math.Max(1, _logLanes);
        Matrix3x2 identity = ds.Transform;

        for (long r = first; r <= last; r++)
        {
            float top = (float)((r - first) * rh - _pixelInRow);
            bool selected = IsRowSelected(r);
            GraphRow row = _source.RowAt(r);
            bool faded = _source.IsFaded(r);
            GraphRowText text = _source.TextOf(r);
            IReadOnlyList<RefBadge> badges = text.Badges ?? [];
            GraphColumnSpan refs = columns[GraphColumn.Refs];

            if (selected)
            {
                float start = Math.Clamp(graphX + (float)m.DrawnX(row.Lane, graphWidth), 0, width);
                ds.FillRectangle(
                    start, top + (float)m.BandInset, width - start, (float)m.BandHeight, GraphPalette.Selection);
            }

            float nodeAlpha = faded ? GraphPalette.OtherWorktreeAlpha : 1;
            bool hasRefs = badges.Count > 0 && refs.IsShown;
            // The armed or focused line goes on bold through the row's badges' line.
            bool boldRefs = hasRefs && _source.IsSegmentBold(_source.CommitIndexOf(r));
            if (hasRefs)
            {
                _badges.Draw(
                    ds, r, badges, (float)refs.X, top, (float)refs.Width, row.Color, m, nodeAlpha, _litBranches, boldRefs,
                    covered: r == _stackRow);
            }

            if (graph.IsShown)
            {
                ICanvasImage? avatar = Avatars is { } avatars && _source.CommitOf(r) is { IsMerge: false } commit
                    ? avatars.Avatar(ds, commit.AuthorEmail, commit.AuthorName, _renderer.AvatarDiameter)
                    : null;
                ds.Transform = Matrix3x2.CreateTranslation(graphX, 0) * identity;
                _renderer.DrawRow(
                    ds, row, top, graphWidth, selected, lanes, _source, nodeAlpha,
                    new GraphNodeDecor(avatar, hasRefs, hasRefs && RefBadgeRenderer.HasHead(badges), boldRefs));
                ds.Transform = identity;
            }

            if (!DrawSubjects)
                continue;
            float alpha = faded || _source.IsDimmed(r) ? GraphPalette.DimmedTextAlpha : 1;
            Color primary = GraphPalette.Faded(
                selected ? GraphPalette.SelectedSubjectText : GraphPalette.SubjectText, alpha);
            Color secondary = GraphPalette.Faded(
                selected ? GraphPalette.SelectedSubjectText : GraphPalette.SecondaryText, alpha);

            if (TextRect(columns[GraphColumn.Message], out float x, out float w) && text.Message.Length > 0)
            {
                Color color = text.IsSecondary ? secondary : primary;
                if (text.Changes is { IsEmpty: false } changes)
                    _renderer.DrawChanges(ds, text.Message, changes, x, top, w, color, text.IsItalic);
                else
                    _renderer.DrawText(ds, text.Message, x, top, w, color, text.IsItalic);
            }

            if (TextRect(columns[GraphColumn.Author], out x, out w) && text.Author.Length > 0)
                _renderer.DrawText(ds, text.Author, x, top, w, secondary, false);
            if (TextRect(columns[GraphColumn.Date], out x, out w) && text.Date.Length > 0)
                _renderer.DrawText(ds, text.Date, x, top, w, secondary, false);
        }
    }

    /// <summary>Over the rows: the hover stack (a row still drawn cut, its refs column shown), then while a badge drags the
    /// ring of the badge it would drop on and the ghost under the pointer.</summary>
    private void DrawStackAndDrag(CanvasDrawingSession ds, GraphColumnLayout columns, long first, long last)
    {
        GraphColumnSpan refs = columns[GraphColumn.Refs];
        if (_stackRow >= first && _stackRow <= last && refs.IsShown && _badges.IsCut(_stackRow)
            && _source.TextOf(_stackRow).Badges is { Count: > 0 } stacked)
        {
            _badges.DrawStack(ds, _stackRow, stacked, (float)refs.X, (float)TopOfRow(_stackRow),
                _source.RowAt(_stackRow).Color, _renderer.Metrics, _litBranches, _stackHovered);
        }

        if (_drag is not { Dragging: true } drag)
            return;
        if (drag.Target is { } target && target.Row >= first && target.Row <= last)
            _badges.DrawDropTarget(ds, target.Row, target.Badge, (float)TopOfRow(target.Row), target.Stacked);
        _badges.DrawGhost(ds, drag.Badge, (float)drag.At.X, (float)drag.At.Y, drag.Color, _renderer.Metrics);
    }

    /// <summary>A text column's text area: its span less the padding on both sides; false when hidden or too narrow.</summary>
    private static bool TextRect(GraphColumnSpan span, out float x, out float width)
    {
        x = (float)(span.X + GraphRowRenderer.TextPadding);
        width = (float)(span.Width - 2 * GraphRowRenderer.TextPadding);
        return span.IsShown && width >= 1;
    }
}
