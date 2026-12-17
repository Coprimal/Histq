using System.Diagnostics;
using Histq.App.Shell;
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
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace Histq.App.Diff;

/// <summary>Find in file's result as one table marks it (DiffTableSearch in App/Diff/DiffSearch.swift at 368befe): the
/// section and mode it was found in, its matches (cards in order) and this section's among them
/// (<paramref name="Start"/>, <paramref name="Count"/>), the current match's index in <paramref name="Matches"/> (-1 for
/// none), and the result's token, new with each search.</summary>
internal sealed record DiffFound(
    DiffSection Section, DiffMode Mode, DiffSearchMatch[] Matches, int Start, int Count, int Current, int Token);

/// <summary>One frame of <see cref="DiffTableCanvas"/>, for the probes.</summary>
/// <param name="DrawMs">The Draw handler's time on the CPU (Stopwatch), from its first line to its last.</param>
/// <param name="FirstRow">The top row drawn (maybe partly scrolled off); -1 when no row was drawn.</param>
/// <param name="LastRow">The bottom row drawn (maybe partly); -1 when no row was drawn.</param>
public readonly record struct DiffDrawInfo(double DrawMs, int FirstRow, int LastRow);

/// <summary>
/// One diff section's lines (DiffLineTable in App/Diff/DiffLineTable.swift at fa39b0c), virtualized as the graph is: a
/// viewport-sized Win2D canvas (never one as tall as the diff) that draws only the visible rows, with its own vertical
/// scroll bar over their right edge (<see cref="OverlayScrollBar"/>, from pixel offsets). Rows differ in height (a hunk
/// header is taller, a wrapped line as tall as its lines), so their tops are prefix sums (<see cref="DiffLayout"/>): the
/// scroll offset is a pixel offset into them and the top row is found by binary search.
/// <para>
/// Diff and Full file draw one row per line: the old and new numbers, the sign, the text. Split draws the old line in
/// the left half and the new one in the right, each cut at its half's edge. Unwrapped, a long line scrolls sideways
/// (Diff and Full file); wrapped (<see cref="Wraps"/>), each line is as tall as its text at the card's width, and the
/// heights are measured again only when the column count changes. Wheel, Page Up, Page Down, Home, End, Up and Down
/// scroll; Shift+wheel, a horizontal wheel, Left and Right scroll sideways.
/// </para>
/// <para>
/// The draw loop allocates nothing in the steady state (<see cref="DiffLineRenderer"/>); the scroll bar is drawn in the
/// same pass, so a scroll step changes no XAML element. Find in file's matches (<see cref="SetFound"/>, found off the UI
/// thread, sorted by row) are looked up per drawn row by a cursor that walks on from a binary search for the first row,
/// and passed to the renderer as index ranges; <see cref="Reveal"/> scrolls a match into view. Size changes act only on a real change of the viewport, from
/// SizeChanged, never from a layout pass. Unloaded, it drops its Win2D resources and detaches from its CanvasControl;
/// loaded again, it takes them back and redraws. <see cref="Release"/> does the same for good.
/// </para>
/// <para>
/// Lines are selected as the Mac's table selects them (DiffLineTable.swift at fa39b0c): a click selects a line,
/// Shift+click extends from the anchor, Ctrl+click toggles one, a drag selects the lines it passes, Shift+Up / Shift+Down
/// extend from the keyboard; hunk headers are never selected. A hunk header shows its side's buttons
/// (<see cref="DiffHunkActions"/>: "Stage Hunk", or "Stage 2 Lines" while lines of that hunk are selected) at the
/// viewport's right; a right click (a right press on an unselected line selects it alone), a touch long-press, Shift+F10
/// or the Menu key open the line menu for the selected lines. Both raise <see cref="ApplyRequested"/> with the action,
/// the lines (a hunk button with none selected: the whole hunk) and the diff they belong to; the view asks and writes.
/// The selection is drawn under the text in the same pass, and is cleared by new rows or another mode.
/// </para>
/// <para>
/// A pull request's Files changed leaves room under some rows (<see cref="SetInsets"/>) for its thread rows and new
/// comment box, XAML cards its tab places over the canvas (<see cref="InsetTopOfRow"/>, again on each
/// <see cref="ViewportChanged"/>); a row's line is drawn at its own height, its inset left empty and taking no press.
/// Without insets (every other diff) the layout, the drawing and the pointer are as before.
/// </para>
/// <para>
/// Wrapped heights (DiffLineTable.swift at d4ecc67: 4def734, 6f6274e) are measured once per rows, columns and font, at
/// the card's real width (none before it has one: each line one line high until then). Printable ASCII is counted
/// (<see cref="DiffWrap.AsciiLines"/>); other text is laid out, from the top row on screen for at most
/// <see cref="MeasureBudget"/> on the UI thread, the rest guessed (<see cref="DiffWrap.GuessedLines"/>) and laid out on
/// a background task, whose heights then replace the guesses with the top row kept where it is. The laid-out lines are
/// kept by text for the same columns and font, so a reload measures nothing again. A quiet reload (93951ad) keeps the
/// row at the top where it was (found again by its text when rows above it changed, <see cref="DiffHold"/>); another
/// file starts at its top (d9aef1c); insets keep the rows on screen in place.
/// </para>
/// <para>
/// A drag in a line's text selects text (DiffLineTable.swift at d4ecc67: DiffTextSelection), on one side in Split, across
/// lines; a press in the gutters, or with a modifier, selects lines as before. Copy (the line menu's, Ctrl+C) copies
/// the selected text, else the selected lines whole, one per line, without the numbers or the <c>+</c>/<c>−</c>. In
/// Full file a change ruler marks the added and removed runs under the scroll bar; a press on it off the thumb brings
/// that place to the middle (DiffChangeRuler).
/// </para>
/// </summary>
public sealed partial class DiffTableCanvas : UserControl
{
    /// <summary>Lines per wheel notch (120 units).</summary>
    private const double WheelLines = 3;

    /// <summary>After the widest line, so its last column clears the scroll bar.</summary>
    private const double ContentTrailing = 24;

    private static readonly IReadOnlyList<DiffTableRow> NoRows = [];

    /// <summary>How long a wrapped table waits after the last width change before it lays its rows out again.</summary>
    private static readonly TimeSpan WrapRelayoutDelay = TimeSpan.FromMilliseconds(100);

    private readonly CanvasControl _canvas;
    private readonly OverlayScrollBar _scrollBar;

    /// <summary>Lays a wrapped table out again once a resize settles (a non-ASCII line is measured per layout).</summary>
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _wrapRelayout;

    private DiffLineRenderer? _renderer;
    private double _fontSize = 12;

    private bool _attached;
    private bool _released;

    private DiffSection? _section;
    private DiffMode _mode;
    private bool _wraps;
    private IReadOnlyList<DiffTableRow> _rows = NoRows;
    private DiffLayout _layout = DiffLayout.Empty;

    /// <summary>The rows' own heights (lines and hunk headers). The same object as <see cref="_layout"/> unless rows
    /// have insets (<see cref="SetInsets"/>).</summary>
    private DiffLayout _baseLayout = DiffLayout.Empty;

    /// <summary>Room under some rows, by row (a pull request's thread rows and new comment box, drawn by the owner over
    /// it); null for none, the only case outside a pull request's Files changed.</summary>
    private IReadOnlyDictionary<int, double>? _insets;

    /// <summary>The wrap column count the layout was built for (0: unwrapped).</summary>
    private int _layoutColumns;

    /// <summary>The viewport width the layout and the layouts' cache were made for.</summary>
    private double _layoutWidth = -1;

    /// <summary>The vertical offset into the rows (epx, 0 = the top) and the sideways one.</summary>
    private double _offset;
    private double _offsetX;

    /// <summary>Find in file's result to mark; null for none. Marked only while it is of the rows shown.</summary>
    private DiffFound? _found;

    /// <summary>The hunk buttons' actions and labels.</summary>
    private readonly DiffHunkActions _actions = new();

    /// <summary>The selected rows (lines only), by row; as long as the rows.</summary>
    private bool[] _selected = [];

    /// <summary>The selected rows' changed lines per hunk (recounted on each change).</summary>
    private int[] _hunkCounts = [];

    private int _selectedCount;

    /// <summary>Where a Shift+click or Shift+arrow range starts, and the row it ends at (-1: none).</summary>
    private int _anchor = -1;
    private int _focusRow = -1;

    /// <summary>A write of these lines runs: the buttons and the menu's items are disabled.</summary>
    private bool _applying;

    /// <summary>A left press on a line (the drag's anchor row, -1: none), where it was, and whether it became a drag.</summary>
    private int _pressRow = -1;
    private Point _pressAt;
    private bool _dragging;

    /// <summary>A plain press on a line of several selected: they stay selected through a long-press (its menu is for
    /// them) and collapse to that line on a release that was not a drag.</summary>
    private bool _collapseOnRelease;

    /// <summary>The hunk button pressed (its row and index; -1: none) and the one under the pointer.</summary>
    private int _pressedButtonRow = -1;
    private int _pressedButton = -1;
    private int _hoverButtonRow = -1;
    private int _hoverButton = -1;

    /// <summary>The line a right press was on: its release there opens the line menu.</summary>
    private int _rightPressRow = -1;

    /// <summary>The line menu shown now (a second request opens no second one).</summary>
    private MenuFlyout? _menu;

    /// <summary>How long a layout may lay non-ASCII text out on the UI thread (DiffTableController.measureBudget).</summary>
    private static readonly TimeSpan MeasureBudget = TimeSpan.FromMilliseconds(15);

    /// <summary>The non-ASCII texts' wrapped lines laid out so far, by text, for <see cref="_measuredColumns"/> and
    /// <see cref="_measuredMetrics"/>; only the shown rows' texts stay.</summary>
    private Dictionary<string, int> _measured = new(StringComparer.Ordinal);
    private int _measuredColumns;
    private DiffMetrics? _measuredMetrics;

    /// <summary>The background measuring of the guessed rows (null: none), and its generation (a newer layout's or
    /// <see cref="Release"/> drops its result).</summary>
    private CancellationTokenSource? _measureCancel;
    private int _measureGeneration;

    /// <summary>Full file's change ruler: each run of added or removed rows (first, last, added); empty otherwise.</summary>
    private (int First, int Last, bool Added)[] _ruler = [];

    /// <summary>A press (then drag) on the ruler: the place under the pointer comes to the middle.</summary>
    private bool _rulerDragging;

    /// <summary>Text selected by a drag (null: none); it and the selected lines never go together.</summary>
    private TextSelection? _textSelection;

    /// <summary>A plain left press in a line's text: where a drag from it starts selecting text.</summary>
    private TextPoint? _textPress;
    private bool _textDragging;

    public DiffTableCanvas()
    {
        IsTabStop = true;
        _canvas = new CanvasControl();
        _canvas.SizeChanged += OnCanvasSizeChanged;
        _scrollBar = new OverlayScrollBar(DispatcherQueue, _canvas.Invalidate);
        _wrapRelayout = DispatcherQueue.CreateTimer();
        _wrapRelayout.Interval = WrapRelayoutDelay;
        _wrapRelayout.IsRepeating = false;
        _wrapRelayout.Tick += (_, _) =>
        {
            if (!_released && ViewportWidth != _layoutWidth)
                Relayout(keepAnchor: true);
        };
        Attach();

        // A background, even transparent, makes the whole area hit-testable.
        var root = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        root.Children.Add(_canvas);
        Content = root;

        ContextRequested += OnContextRequested;
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) =>
        {
            // A quick remove and add can deliver this Unloaded after the new Loaded: the canvas stays as it is.
            if (!IsLoaded)
                Detach();
        };
    }

    /// <summary>Raised at the end of every Draw, with its time and the rows it drew.</summary>
    public event EventHandler<DiffDrawInfo>? DrawCompleted;

    /// <summary>The rows moved on screen (a scroll, or a new layout): an owner that draws over the rows' insets places
    /// its views again. UI thread.</summary>
    internal event Action? ViewportChanged;

    /// <summary>A hunk button or a line menu item: the action, the lines (ids of <c>file</c>'s added and removed lines)
    /// and the diff they belong to (the one the rows of the mode shown carry). UI thread.</summary>
    internal event Action<PatchBuilder.Action, IReadOnlyCollection<DiffLineID>, FileDiff>? ApplyRequested;

    /// <summary>Shift+F10 or the Menu key with no line selected (the diff just opened from a click on its file's row,
    /// which gives these lines the keyboard): the owner opens the open file's row menu instead. UI thread.</summary>
    internal event Action? FileMenuRequested;

    /// <summary>A write of the selected lines runs (set by the view): the buttons dim and do nothing, the menu's items are
    /// disabled.</summary>
    internal bool IsApplying
    {
        get => _applying;
        set
        {
            if (value == _applying)
                return;
            _applying = value;
            _canvas.Invalidate();
        }
    }

    /// <summary>The actions offered now (none for a read-only diff).</summary>
    internal IReadOnlyList<PatchBuilder.Action> Actions => _actions.Actions;

#if HISTQ_QA
    /// <summary>QA counter: UI Automation children requests answered by <see cref="DiffAutomationPeer"/>.</summary>
    internal int QaAutomationEventsCount { get; set; }

    /// <summary>QA counter: row peers <see cref="DiffAutomationPeer"/> created.</summary>
    internal int QaAutomationRowPeersCreated { get; set; }

    /// <summary>QA: the texts the last wrapped layout guessed (sent to the background measuring).</summary>
    internal int QaGuessedTexts { get; private set; }

    /// <summary>QA: the texts the background measuring laid out, in all.</summary>
    internal int QaMeasuredTexts { get; private set; }

    /// <summary>QA: the rows the layout shows on more than one line.</summary>
    internal int QaWrappedRows { get; private set; }
#endif

    /// <summary>The code font size (codeFontSize); a change lays the rows out again.</summary>
    internal double CodeFontSize
    {
        get => _fontSize;
        set
        {
            if (value == _fontSize || !double.IsFinite(value))
                return;
            _fontSize = value;
            _renderer?.Dispose();
            _renderer = null;
            Relayout(keepAnchor: true);
        }
    }

    /// <summary>The mode shown.</summary>
    internal DiffMode Mode => _mode;

    /// <summary>Long lines wrap at the card's width.</summary>
    internal bool Wraps => _wraps;

    public int RowCount => _rows.Count;

    /// <summary>One line's row height: the unit of a scroll step.</summary>
    public double LineHeight => Renderer.Metrics.LineHeight;

    public double ViewportHeight => Math.Max(0, _canvas.ActualHeight);

    public double ViewportWidth => Math.Max(0, _canvas.ActualWidth);

    /// <summary>The vertical offset (epx).</summary>
    internal double Offset => _offset;

    /// <summary>At the top: nothing above to scroll to.</summary>
    internal bool AtTop => _offset <= 0;

    /// <summary>At the end: the last row's bottom edge on the viewport's bottom edge (or every row fits).</summary>
    internal bool AtEnd => _offset >= MaxOffset - 0.001;

    /// <summary>The top row on screen, -1 when there is none.</summary>
    public int FirstVisibleRow => _rows.Count == 0 ? -1 : _layout.RowAt(_offset);

    /// <summary>The bottom row on screen (maybe partly), -1 when there is none.</summary>
    public int LastVisibleRow
    {
        get
        {
            if (_rows.Count == 0 || ViewportHeight <= 0)
                return _rows.Count == 0 ? -1 : FirstVisibleRow;
            double bottom = _offset + ViewportHeight;
            int row = _layout.RowAt(bottom);
            return row > 0 && _layout.TopOf(row) >= bottom ? row - 1 : row;
        }
    }

    internal bool CanScroll => MaxOffset > 0;

    internal double ScrollFraction => MaxOffset > 0 ? Math.Clamp(_offset / MaxOffset, 0, 1) : 0;

    internal double ViewFraction =>
        _layout.TotalHeight > 0 ? Math.Clamp(ViewportHeight / _layout.TotalHeight, 0, 1) : 1;

    /// <summary>The largest vertical offset: the last row's bottom edge on the viewport's bottom edge.</summary>
    private double MaxOffset => Math.Max(0, _layout.TotalHeight - ViewportHeight);

    /// <summary>The largest sideways offset: unwrapped Diff and Full file only, the widest line's end at the right edge.</summary>
    private double MaxOffsetX
    {
        get
        {
            if (_wraps || _mode == DiffMode.Split || _section is not { } section)
                return 0;
            DiffMetrics m = Renderer.Metrics;
            int columns = _mode == DiffMode.Full ? section.FullColumns : section.DiffColumns;
            double content = TextX(m, section) + columns * m.CharWidth + ContentTrailing;
            return Math.Max(0, content - ViewportWidth);
        }
    }

    private DiffLineRenderer Renderer => _renderer ??= new DiffLineRenderer(_fontSize);

    /// <summary>
    /// Shows <paramref name="section"/>'s rows in <paramref name="mode"/>, wrapped or not (null: none), with
    /// <paramref name="actions"/> on its hunks and lines (<see cref="DiffHunkActions.For"/>; none when null). A new
    /// section starts at its top (Full file: at its first change), or where the old one was scrolled with
    /// <paramref name="keepScroll"/> (the same file read again after a write); the same one in another mode goes to its
    /// first change, three lines under the top (DiffLineTable.swift's scrollToFirstChange); a wrap toggle keeps the top
    /// row and the selection. New rows or another mode clear the selection. UI thread.
    /// </summary>
    internal void Show(
        DiffSection? section, DiffMode mode, bool wraps, PatchBuilder.Action[]? actions = null, bool keepScroll = false)
    {
        actions ??= [];
        bool same = ReferenceEquals(section, _section);
        if (same && mode == _mode && wraps == _wraps)
        {
            if (!actions.SequenceEqual(_actions.Actions))
                ResetSelection(actions);
            return;
        }

        bool modeChanged = mode != _mode;
        // Read before the rows change: a wrap toggle keeps its top row; a quiet reload the rows on screen (93951ad).
        (int Row, double Delta)? anchor = same && !modeChanged ? Anchor() : null;
        IReadOnlyList<DiffTableRow> oldRows = _rows;
        List<(int Row, double Y)> onScreen = !same && keepScroll && !modeChanged ? RowsOnScreen() : [];
        _section = section;
        _mode = mode;
        _wraps = wraps;
        _rows = section?.TableRows(mode) ?? NoRows;
        _ruler = mode == DiffMode.Full ? RulerMarks(_rows) : [];
        // Insets are by row: other rows have none until the owner sets them again.
        if (!same || modeChanged)
            _insets = null;
        if (!same && !keepScroll)
        {
            _offset = 0;
            _offsetX = 0;
        }

        if (!same || modeChanged || !actions.SequenceEqual(_actions.Actions))
            ResetSelection(actions);
        if (!same || modeChanged)
            _textSelection = null;
        if (DiffHold.HeldRow(onScreen, oldRows, _rows) is { } held)
            anchor = (held.Row, -held.Y);
        bool toFirstChange = (same && modeChanged) || (!same && !keepScroll && mode == DiffMode.Full);
        // The rows the first change shows are measured now, so they don't move when the others' measure lands
        // (measureHeights(from:) on a mode change, DiffLineTable.swift at d4ecc67).
        Relayout(anchor, toFirstChange ? FirstChangeTopRow() : null);
        if (toFirstChange)
            ScrollToFirstChange();
    }

    /// <summary>The rows on screen and how far each is below the viewport's top, the ones cut at the top last; none at
    /// the top of the rows, which stays shown (DiffTableController.rowsOnScreen at d4ecc67).</summary>
    private List<(int Row, double Y)> RowsOnScreen()
    {
        var onScreen = new List<(int Row, double Y)>();
        int first = FirstVisibleRow;
        if (_offset <= 0 || first < 0)
            return onScreen;
        int last = LastVisibleRow;
        for (int row = first; row <= last; row++)
        {
            if (TopOfRow(row) >= 0)
                onScreen.Add((row, TopOfRow(row)));
        }

        if (TopOfRow(first) < 0)
            onScreen.Add((first, TopOfRow(first)));
        return onScreen;
    }

    /// <summary>The runs of added and removed rows (DiffChangeRuler.marks at d4ecc67).</summary>
    private static (int First, int Last, bool Added)[] RulerMarks(IReadOnlyList<DiffTableRow> rows)
    {
        var marks = new List<(int First, int Last, bool Added)>();
        for (int index = 0; index < rows.Count; index++)
        {
            if (rows[index].Single is not { Kind: DiffRowKind.Added or DiffRowKind.Removed } line)
                continue;
            bool added = line.Kind == DiffRowKind.Added;
            if (marks.Count > 0 && marks[^1].Added == added && marks[^1].Last == index - 1)
                marks[^1] = (marks[^1].First, index, added);
            else
                marks.Add((index, index, added));
        }

        return [.. marks];
    }

    /// <summary>Nothing selected (after a revert, whose diff stays as it was). UI thread.</summary>
    internal void ClearSelection()
    {
        if (_selectedCount == 0)
            return;
        Array.Clear(_selected);
        _anchor = -1;
        _focusRow = -1;
        SelectionChanged();
    }

    /// <summary>Find in file's matches to mark (null: none), drawn while they are of the section and mode shown. UI
    /// thread.</summary>
    internal void SetFound(DiffFound? found)
    {
        if (ReferenceEquals(found, _found))
            return;
        _found = found;
        _canvas.Invalidate();
    }

    /// <summary>
    /// Scrolls <paramref name="match"/> into view (DiffTableController.reveal at 368befe): its row (a wrapped line's own
    /// line when its columns are known) to the middle when it is not wholly on screen, and sideways as little as it
    /// takes to show it with a few columns' room at the trailing edge, back to the gutters when it fits from there
    /// (unwrapped Diff and Full file). A match outside the rows does nothing. UI thread.
    /// </summary>
    internal void Reveal(DiffSearchMatch match)
    {
        if (match.Row < 0 || match.Row >= _rows.Count || _section is not { } section)
            return;
        DiffMetrics m = Renderer.Metrics;
        double top = _layout.TopOf(match.Row);
        double height = _baseLayout.HeightOf(match.Row);
        if (_layoutColumns > 0 && match.Columns is { } wrapped && height > m.LineHeight)
        {
            top += m.WrapPadding / 2 + wrapped.Start / _layoutColumns * m.WrapLineHeight;
            height = m.WrapLineHeight;
        }

        double y = _offset;
        if (top < _offset || top + height > _offset + ViewportHeight)
            y = top + height / 2 - ViewportHeight / 2;
        double x = _offsetX;
        if (MaxOffsetX > 0)
        {
            double cw = m.CharWidth;
            DiffTextRange span = match.Columns ?? match.Range;
            double start = TextX(m, section) + span.Start * cw;
            double margin = 4 * cw;
            double end = start + span.Length * cw + margin;
            if (start < _offsetX || end > _offsetX + ViewportWidth)
                x = end <= ViewportWidth ? 0 : end - ViewportWidth;
        }

        SetOffset(y, x);
    }

    /// <summary>Scrolls to the previous or next block of changed rows (three lines under the top); false when there is
    /// none that way.</summary>
    internal bool Jump(DiffJumpDirection direction)
    {
        if (_section is not { } section)
            return false;
        int target = DiffJump.Target(section.ChangeStarts(_mode), _layout, _offset, LineHeight, direction);
        if (target < 0)
            return false;
        SetOffset(DiffJump.OffsetFor(_layout, target, LineHeight), _offsetX);
        return true;
    }

    /// <summary>The diff is gone for good (the repo layout was unmounted): drops its rows and takes the Win2D canvas out
    /// of the tree, as Win2D asks of a control that is not reused. UI thread, outside a layout pass.</summary>
    internal void Release()
    {
        _released = true;
        CancelMeasure();
        Detach();
        _found = null;
        _section = null;
        _rows = NoRows;
        ResetSelection([]);
        _menu?.Hide();
        _textSelection = null;
        _ruler = [];
        _insets = null;
        _layout = DiffLayout.Empty;
        _baseLayout = DiffLayout.Empty;
        _canvas.RemoveFromVisualTree();
    }

    /// <summary>Scrolls by <paramref name="dy"/> epx, down when positive, clamped to the rows.</summary>
    public void ScrollByPixels(double dy)
    {
        if (double.IsFinite(dy))
            SetOffset(_offset + dy, _offsetX);
    }

    /// <summary>Scrolls one viewport up (<paramref name="direction"/> -1) or down (+1).</summary>
    internal void ScrollByPage(int direction) =>
        ScrollByPixels(Math.Sign(direction) * Math.Max(LineHeight, ViewportHeight - LineHeight));

    internal void ScrollToEnd() => SetOffset(MaxOffset, _offsetX);

    /// <summary>Scrolls to <paramref name="fraction"/> of the scroll range (0 the top, 1 the end); NaN scrolls nowhere.</summary>
    internal void ScrollToFraction(double fraction)
    {
        if (!double.IsNaN(fraction))
            SetOffset(Math.Clamp(fraction, 0, 1) * MaxOffset, _offsetX);
    }

    /// <summary>The top edge of <paramref name="row"/> from the viewport's top (negative above it).</summary>
    internal double TopOfRow(int row) => _layout.TopOf(row) - _offset;

    /// <summary>The height of <paramref name="row"/>'s own line (or hunk header), its inset left out.</summary>
    internal double HeightOfRow(int row) => _baseLayout.HeightOf(row);

    /// <summary>
    /// Leaves <paramref name="insets"/> (epx, by row of the rows shown) of room under those rows, for views the owner
    /// places there itself (<see cref="InsetTopOfRow"/>, again on each <see cref="ViewportChanged"/>); null or empty for
    /// none. The rows on screen stay where they are (the top row keeps its offset). Cleared by other rows (another
    /// section or mode). UI thread, outside a layout pass.
    /// </summary>
    internal void SetInsets(IReadOnlyDictionary<int, double>? insets)
    {
        if (insets is { Count: 0 })
            insets = null;
        if (SameInsets(insets, _insets))
            return;
        // The rows on screen stay where they are, so do the rows above a box that opens or closes (d9aef1c).
        (int Row, double Delta)? anchor = Anchor();
        _insets = insets;
        _layout = Inset(_baseLayout);
        RestoreAnchor(anchor);
    }

    /// <summary>Where <paramref name="row"/>'s inset starts, from the viewport's top: under its own line.</summary>
    internal double InsetTopOfRow(int row) => _layout.TopOf(row) + _baseLayout.HeightOf(row) - _offset;

    /// <summary>The line row (not a hunk header, nor an inset) at <paramref name="y"/> (viewport epx); -1 for
    /// none.</summary>
    internal int LineRowAt(double y) => RowAtY(y) is var row && IsSelectableRow(row) ? row : -1;

    /// <summary>Where a unified row's sign column starts in the viewport (sideways scroll included); NaN in Split or
    /// without rows.</summary>
    internal double SignColumnX => _section is { } section && _mode != DiffMode.Split
        ? 2 * Renderer.Metrics.NumberWidth(section.LargestLine) - _offsetX
        : double.NaN;

    /// <summary><paramref name="layout"/> with the rows' insets added; itself without insets.</summary>
    private DiffLayout Inset(DiffLayout layout)
    {
        if (_insets is not { } insets)
            return layout;
        return new DiffLayout(layout.Count, row => layout.HeightOf(row) + insets.GetValueOrDefault(row));
    }

    private static bool SameInsets(IReadOnlyDictionary<int, double>? a, IReadOnlyDictionary<int, double>? b)
    {
        if (a is null || b is null)
            return a is null && b is null;
        if (a.Count != b.Count)
            return false;
        foreach ((int row, double height) in a)
        {
            if (!b.TryGetValue(row, out double other) || Math.Abs(other - height) > 0.25)
                return false;
        }

        return true;
    }

    /// <summary>The name of <paramref name="row"/> in UI Automation (raw; the peer sanitizes it): a hunk header's text,
    /// a context line's text, "Removed: …" and "Added: …" for a change (both for a Split pair).</summary>
    internal string NameOf(int row)
    {
        if (row < 0 || row >= _rows.Count)
            return "";
        DiffTableRow table = _rows[row];
        if (table.Single is { } single)
            return LineName(single);
        if (table.Old is { Kind: DiffRowKind.Context } context)
            return context.Text;
        string old = table.Old is { } removed ? "Removed: " + removed.Text : "";
        string added = table.New is { } line ? "Added: " + line.Text : "";
        return old.Length > 0 && added.Length > 0 ? old + ", " + added : old + added;
    }

    /// <summary>Whether <paramref name="row"/> is a hunk header (UI Automation's item status).</summary>
    internal bool IsHunkHeader(int row) => row >= 0 && row < _rows.Count && _rows[row].HunkHeader is not null;

    // Selection and actions (also UI Automation's).

    /// <summary>A line (or a Split pair), which a click selects; a hunk header is not.</summary>
    internal bool IsSelectableRow(int row) => row >= 0 && row < _rows.Count && _rows[row].IsLine;

    internal bool IsRowSelected(int row) => row >= 0 && row < _selected.Length && _selected[row];

    /// <summary>UI Automation's Select (<paramref name="add"/>: AddToSelection) and RemoveFromSelection.</summary>
    internal void SetRowSelected(int row, bool selected, bool add)
    {
        if (!IsSelectableRow(row))
            return;
        if (selected && !add)
        {
            SelectOnly(row);
            return;
        }

        if (_selected[row] == selected)
            return;
        _selected[row] = selected;
        if (selected)
            _anchor = _focusRow = row;
        SelectionChanged();
    }

    /// <summary>The hunk buttons <paramref name="row"/> shows (0 unless it is a hunk header of a diff with actions).</summary>
    internal int HunkButtonCount(int row) => _rows.Count > row && row >= 0 && _rows[row].HunkHeader is { } hunk
        ? _actions.LabelsOf(hunk).Length
        : 0;

    /// <summary>Button <paramref name="index"/>'s label on hunk header <paramref name="row"/>; empty for none.</summary>
    internal string HunkButtonLabel(int row, int index)
    {
        if (row < 0 || row >= _rows.Count || _rows[row].HunkHeader is not { } hunk)
            return "";
        string[] labels = _actions.LabelsOf(hunk);
        return index >= 0 && index < labels.Length ? labels[index] : "";
    }

    /// <summary>Button <paramref name="index"/> of hunk header <paramref name="row"/> in the viewport (epx); empty for
    /// none.</summary>
    internal Rect HunkButtonBounds(int row, int index) =>
        row >= 0 && row < _rows.Count && _rows[row].HunkHeader is { } hunk
            ? _actions.ButtonRect(hunk, index, (float)ViewportWidth, (float)TopOfRow(row), (float)HeightOfRow(row),
                Renderer.HunkCharWidth)
            : Rect.Empty;

    /// <summary>
    /// A hunk header's button (a click, UI Automation's Invoke): <see cref="ApplyRequested"/> with its action and the
    /// hunk's selected changed lines, or the whole hunk when none is selected (DiffLineTable.swift's apply(_:hunk:)).
    /// Nothing while a write runs.
    /// </summary>
    internal void InvokeHunkButton(int row, int index)
    {
        if (_applying || _section is not { } section || row < 0 || row >= _rows.Count
            || _rows[row].HunkHeader is not { } hunk || index < 0 || index >= _actions.Actions.Count)
        {
            return;
        }

        FileDiff file = section.File(_mode);
        if (hunk >= file.Hunks.Count)
            return;
        HashSet<DiffLineID> selected = SelectedLines(hunk);
        IReadOnlyCollection<DiffLineID> lines = selected.Count > 0 ? selected : file.ChangedLineIDsInHunk(hunk);
        if (lines.Count > 0)
            ApplyRequested?.Invoke(_actions.Actions[index], lines, file);
    }

    /// <summary>The selected rows' added and removed lines (a Split pair's both), of <paramref name="hunk"/> only, or of
    /// every hunk for -1.</summary>
    private HashSet<DiffLineID> SelectedLines(int hunk = -1)
    {
        var lines = new HashSet<DiffLineID>();
        if (_selectedCount == 0)
            return lines;
        for (int r = 0; r < _selected.Length && r < _rows.Count; r++)
        {
            if (!_selected[r])
                continue;
            DiffTableRow row = _rows[r];
            AddChanged(row.Single ?? row.Old, hunk, lines);
            if (row.IsPair)
                AddChanged(row.New, hunk, lines);
        }

        return lines;
    }

    private static void AddChanged(DiffRow? row, int hunk, HashSet<DiffLineID> lines)
    {
        if (row is { IsChange: true, Id: { } id } && (hunk < 0 || id.Hunk == hunk))
            lines.Add(id);
    }

    /// <summary>New rows, another mode or other actions: nothing selected, <paramref name="actions"/> on the hunks.</summary>
    private void ResetSelection(PatchBuilder.Action[] actions)
    {
        _selected = _rows.Count == 0 ? [] : new bool[_rows.Count];
        _selectedCount = 0;
        _anchor = -1;
        _focusRow = -1;
        int hunks = _section?.File(_mode).Hunks.Count ?? 0;
        _hunkCounts = new int[hunks];
        _actions.Reset(actions, hunks);
        _pressRow = -1;
        _dragging = false;
        _collapseOnRelease = false;
        _textPress = null;
        _textDragging = false;
        _pressedButtonRow = _pressedButton = -1;
        _hoverButtonRow = _hoverButton = -1;
        _rightPressRow = -1;
        _canvas.Invalidate();
    }

    /// <summary>Selects line <paramref name="row"/> alone; it is the anchor of the next range.</summary>
    private void SelectOnly(int row)
    {
        if (!IsSelectableRow(row))
            return;
        Array.Clear(_selected);
        _selected[row] = true;
        _anchor = _focusRow = row;
        SelectionChanged();
    }

    /// <summary>Selects the lines from <paramref name="from"/> to <paramref name="to"/> (either order) alone;
    /// <paramref name="to"/> is where a Shift+arrow goes on from.</summary>
    private void SelectRange(int from, int to)
    {
        if (_rows.Count == 0)
            return;
        from = Math.Clamp(from, 0, _rows.Count - 1);
        to = Math.Clamp(to, 0, _rows.Count - 1);
        Array.Clear(_selected);
        for (int r = Math.Min(from, to); r <= Math.Max(from, to); r++)
            _selected[r] = _rows[r].IsLine;
        _focusRow = to;
        SelectionChanged();
    }

    /// <summary>Ctrl+click: <paramref name="row"/> joins or leaves the selection.</summary>
    private void Toggle(int row)
    {
        if (!IsSelectableRow(row))
            return;
        _selected[row] = !_selected[row];
        _anchor = _focusRow = row;
        SelectionChanged();
    }

    /// <summary>The selection changed: each hunk's selected changed lines are counted again (the buttons' labels follow)
    /// and the rows are drawn again.</summary>
    private void SelectionChanged()
    {
        Array.Clear(_hunkCounts);
        _selectedCount = 0;
        for (int r = 0; r < _selected.Length && r < _rows.Count; r++)
        {
            if (!_selected[r])
                continue;
            _selectedCount++;
            DiffTableRow row = _rows[r];
            Count(row.Single ?? row.Old);
            if (row.IsPair)
                Count(row.New);
        }

        _actions.SetCounts(_hunkCounts);
        // Selected lines and selected text never go together.
        if (_selectedCount > 0)
            _textSelection = null;
        _canvas.Invalidate();
    }

    private void Count(DiffRow? row)
    {
        if (row is { IsChange: true, Id: { } id } && id.Hunk >= 0 && id.Hunk < _hunkCounts.Length)
            _hunkCounts[id.Hunk]++;
    }

    /// <summary>The row at <paramref name="y"/> (viewport epx); -1 above the rows or below the last one.</summary>
    private int RowAtY(double y)
    {
        if (_rows.Count == 0 || y < 0 || _offset + y >= _layout.TotalHeight)
            return -1;
        int row = _layout.RowAt(_offset + y);
        // In a row's inset (under its line): no row.
        if (_insets is not null && _offset + y >= _layout.TopOf(row) + _baseLayout.HeightOf(row))
            return -1;
        return row;
    }

    /// <summary>The row nearest <paramref name="y"/> (a drag past the rows' ends takes the first or last row on
    /// screen); -1 without rows.</summary>
    private int RowNearY(double y)
    {
        if (_rows.Count == 0)
            return -1;
        double at = Math.Clamp(_offset + Math.Clamp(y, 0, Math.Max(0, ViewportHeight - 1)), 0, Math.Max(0, _layout.TotalHeight - 0.5));
        return Math.Min(_rows.Count - 1, _layout.RowAt(at));
    }

    /// <summary>The hunk button under <paramref name="position"/> on <paramref name="row"/>; -1 for none.</summary>
    private int HunkButtonAt(int row, Point position) =>
        row >= 0 && row < _rows.Count && _rows[row].HunkHeader is { } hunk
            ? _actions.ButtonAt(hunk, position.X, position.Y, (float)ViewportWidth, (float)TopOfRow(row),
                (float)HeightOfRow(row), Renderer.HunkCharWidth)
            : -1;

    /// <summary>Scrolls as little as it takes to show <paramref name="row"/> whole (or its top when taller than the
    /// viewport).</summary>
    private void RevealRow(int row)
    {
        double top = _layout.TopOf(row);
        double bottom = top + _layout.HeightOf(row);
        if (top < _offset)
            SetOffset(top, _offsetX);
        else if (bottom > _offset + ViewportHeight)
            SetOffset(Math.Min(top, bottom - ViewportHeight), _offsetX);
    }

    /// <summary>Shift+Up / Shift+Down: the selection grows or shrinks by a line from its anchor (with none, the top line
    /// on screen is selected), and that line is scrolled into view; hunk headers are skipped.</summary>
    private void MoveLineSelection(int direction)
    {
        if (_rows.Count == 0)
            return;
        if (_focusRow < 0 || _focusRow >= _rows.Count || _selectedCount == 0)
        {
            int first = Math.Max(0, FirstVisibleRow);
            while (first < _rows.Count && !_rows[first].IsLine)
                first++;
            if (first >= _rows.Count)
                return;
            SelectOnly(first);
            RevealRow(first);
            return;
        }

        int next = _focusRow + direction;
        while (next >= 0 && next < _rows.Count && !_rows[next].IsLine)
            next += direction;
        if (next < 0 || next >= _rows.Count)
            return;
        if (_anchor < 0)
            _anchor = _focusRow;
        SelectRange(_anchor, next);
        RevealRow(next);
    }

    /// <summary>
    /// Opens the line menu for the selected lines at <paramref name="at"/> (canvas epx): one item per action
    /// (<see cref="DiffHunkActions.Menu"/>); nothing when no changed line is selected, the diff is read-only, or a menu is
    /// open already.
    /// </summary>
    private void OpenLineMenu(Point at, int row)
    {
        if (_menu is { IsOpen: true } || _section is not { } section || XamlRoot is null)
            return;
        MenuFlyout? menu;
        if (InTextSelection(row))
        {
            // On selected text: Copy copies it, and the selection stays (DiffTableController.menu at d4ecc67).
            menu = new MenuFlyout();
            menu.Items.Add(CopyItem());
        }
        else
        {
            FileDiff file = section.File(_mode);
            menu = _actions.Menu(
                file, SelectedLines(), _applying, (action, lines, diff) => ApplyRequested?.Invoke(action, lines, diff));
            if (_selectedCount > 0)
            {
                // Copy first, then the side's actions on the selected lines.
                menu ??= new MenuFlyout();
                if (menu.Items.Count > 0)
                    menu.Items.Insert(0, new MenuFlyoutSeparator());
                menu.Items.Insert(0, CopyItem());
            }
        }

        if (menu is null)
            return;

        _menu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_menu, menu))
                _menu = null;
        };
        menu.ShowAt(_canvas, new FlyoutShowOptions { Position = at });
    }

    /// <summary>
    /// Shift+F10 or the Menu key (no pointer position): the line menu under the focused selected line (else the first
    /// selected one), scrolled into view first; with no line selected, the open file's row menu
    /// (<see cref="FileMenuRequested"/>). A right click and a touch long-press open it from their own events
    /// (<see cref="OnPointerReleased"/>, <see cref="OnHolding"/>), so their request is only marked handled.
    /// </summary>
    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.TryGetPosition(_canvas, out _))
            return;
        int row = _textSelection is { } text && InTextSelection(text.StartRow)
            ? text.StartRow
            : _selectedCount == 0 ? -1 : IsRowSelected(_focusRow) ? _focusRow : Array.IndexOf(_selected, true);
        if (row < 0)
        {
            FileMenuRequested?.Invoke();
            return;
        }

        RevealRow(row);
        OpenLineMenu(new Point(24, Math.Clamp(TopOfRow(row) + HeightOfRow(row), 0, ViewportHeight)), row);
    }

    /// <summary>The hunk button under the pointer (its row and index; -1 for none) is drawn hovered.</summary>
    private void SetHoverButton(int row, int button)
    {
        if (row == _hoverButtonRow && button == _hoverButton)
            return;
        _hoverButtonRow = button < 0 ? -1 : row;
        _hoverButton = button;
        _canvas.Invalidate();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new DiffAutomationPeer(this);

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(_canvas);
        Point position = point.Position;
        Focus(FocusState.Pointer);
        _rightPressRow = -1;
        OverlayScrollState bar = ScrollState();
        if (OverlayScrollBar.Contains(bar, position.X, position.Y))
        {
            OverlayScrollPress press = point.Properties.IsLeftButtonPressed
                ? OverlayScrollBar.Press(bar, position.Y)
                : OverlayScrollPress.None;
            if ((press is OverlayScrollPress.PageUp or OverlayScrollPress.PageDown) && ShowsRuler
                && CapturePointer(e.Pointer))
            {
                // On the change ruler, off the thumb: that place comes to the middle.
                _rulerDragging = true;
                CenterAt(position.Y);
            }
            else if (point.Properties.IsLeftButtonPressed)
            {
                switch (press)
                {
                    case OverlayScrollPress.PageUp:
                        ScrollByPage(-1);
                        break;
                    case OverlayScrollPress.PageDown:
                        ScrollByPage(1);
                        break;
                    case OverlayScrollPress.Thumb when CapturePointer(e.Pointer):
                        _scrollBar.BeginDrag(bar, position.Y);
                        break;
                }
            }

            e.Handled = true;
            return;
        }

        int row = RowAtY(position.Y);
        _textPress = null;
        if (point.Properties.IsRightButtonPressed)
        {
            // A right press on an unselected line selects it alone; on a selected one the selection stays (its menu is
            // for the selected lines); on selected text, the text stays (its menu copies it).
            _rightPressRow = IsSelectableRow(row) ? row : -1;
            if (!InTextSelection(row))
            {
                ClearTextSelection();
                if (_rightPressRow >= 0 && !IsRowSelected(row))
                    SelectOnly(row);
            }
        }
        else if (point.Properties.IsLeftButtonPressed || point.PointerDeviceType != PointerDeviceType.Mouse)
        {
            int button = HunkButtonAt(row, position);
            if (button >= 0)
            {
                _pressedButtonRow = row;
                _pressedButton = button;
            }
            else if (IsSelectableRow(row))
            {
                // In a line's text, a mouse press with no modifier: a drag from here selects text, a click the line
                // (a touch drag selects lines, as before).
                TextPoint? text = e.KeyModifiers == VirtualKeyModifiers.None
                    && point.PointerDeviceType == PointerDeviceType.Mouse
                        ? TextHit(position)
                        : null;
                ClearTextSelection();
                PressLine(row, e.KeyModifiers, position);
                _textPress = text;
            }
            else if (row < 0 && e.KeyModifiers == VirtualKeyModifiers.None)
            {
                // Below the last row: nothing stays selected.
                ClearTextSelection();
                ClearSelection();
            }
        }

        e.Handled = true;
    }

    /// <summary>A left press on a line: Shift extends from the anchor, Ctrl toggles the line, else the line alone; a drag
    /// from here selects the lines it passes.</summary>
    private void PressLine(int row, VirtualKeyModifiers modifiers, Point position)
    {
        if (modifiers.HasFlag(VirtualKeyModifiers.Shift) && IsSelectableRow(_anchor))
        {
            SelectRange(_anchor, row);
            _pressRow = _anchor;
        }
        else if (modifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            Toggle(row);
            _pressRow = -1;
            return;
        }
        else
        {
            _collapseOnRelease = IsRowSelected(row) && _selectedCount > 1;
            if (!_collapseOnRelease)
                SelectOnly(row);
            else
                _anchor = _focusRow = row;
            _pressRow = row;
        }

        _pressAt = position;
        _dragging = false;
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        Point position = e.GetCurrentPoint(_canvas).Position;
        if (_rulerDragging)
        {
            CenterAt(position.Y);
            e.Handled = true;
            return;
        }

        if (_scrollBar.IsDragging)
        {
            ScrollToFraction(_scrollBar.DragFraction(ScrollState(), position.Y));
            e.Handled = true;
            return;
        }

        if (_pressRow >= 0 && e.Pointer.IsInContact)
        {
            if (!_dragging && Math.Abs(position.X - _pressAt.X) + Math.Abs(position.Y - _pressAt.Y) >= 4)
            {
                _dragging = true;
                _collapseOnRelease = false;
                CapturePointer(e.Pointer);
                if (_textPress is { } start)
                {
                    // A drag that began in a line's text selects text, no line (DiffTableView.mouseDown at d4ecc67).
                    _textDragging = true;
                    ClearSelection();
                    _textSelection = new TextSelection(start.Column, start.Row, start.Offset, start.Row, start.Offset);
                }
            }

            if (_dragging)
            {
                // Past the top or bottom edge, the lines scroll a line per move.
                if (position.Y < 0)
                    ScrollByPixels(-LineHeight);
                else if (position.Y > ViewportHeight)
                    ScrollByPixels(LineHeight);
                if (_textDragging)
                {
                    ExtendTextSelection(position);
                }
                else
                {
                    int row = RowNearY(position.Y);
                    if (row >= 0 && row != _focusRow)
                        SelectRange(_pressRow, row);
                }
            }

            e.Handled = true;
            return;
        }

        bool inBar = OverlayScrollBar.Contains(ScrollState(), position.X, position.Y);
        _scrollBar.SetHover(inBar);
        int over = inBar ? -1 : RowAtY(position.Y);
        SetHoverButton(over, HunkButtonAt(over, position));
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        PointerPoint released = e.GetCurrentPoint(_canvas);
        Point position = released.Position;
        if (_rulerDragging)
        {
            _rulerDragging = false;
            ReleasePointerCapture(e.Pointer);
            e.Handled = true;
            return;
        }

        if (!_scrollBar.IsDragging && released.Properties.PointerUpdateKind == PointerUpdateKind.RightButtonReleased)
        {
            // Only on the line the right press was on: never another line the pointer moved to.
            int pressed = _rightPressRow;
            _rightPressRow = -1;
            if (pressed >= 0 && !OverlayScrollBar.Contains(ScrollState(), position.X, position.Y)
                && RowAtY(position.Y) == pressed)
            {
                OpenLineMenu(position, pressed);
                e.Handled = true;
                return;
            }
        }

        if (_pressedButton >= 0)
        {
            int row = _pressedButtonRow;
            int button = _pressedButton;
            _pressedButtonRow = _pressedButton = -1;
            if (RowAtY(position.Y) == row && HunkButtonAt(row, position) == button)
                InvokeHunkButton(row, button);
            e.Handled = true;
            return;
        }

        if (_pressRow >= 0)
        {
            if (_collapseOnRelease)
                SelectOnly(_pressRow);
            _collapseOnRelease = false;
            _pressRow = -1;
            _textPress = null;
            _textDragging = false;
            if (_dragging)
            {
                _dragging = false;
                ReleasePointerCapture(e.Pointer);
            }

            e.Handled = true;
            return;
        }

        if (!_scrollBar.IsDragging)
        {
            base.OnPointerReleased(e);
            return;
        }

        _scrollBar.EndDrag();
        ReleasePointerCapture(e.Pointer);
        _scrollBar.SetHover(OverlayScrollBar.Contains(ScrollState(), position.X, position.Y));
        e.Handled = true;
    }

    /// <summary>
    /// A touch or pen long-press on a line: it is selected alone unless it already is, and the line menu opens there, as
    /// a right click's does. A mouse never raises it; the long-press's ContextRequested is only marked handled, so one
    /// menu opens.
    /// </summary>
    protected override void OnHolding(HoldingRoutedEventArgs e)
    {
        if (e.HoldingState != HoldingState.Started || e.PointerDeviceType == PointerDeviceType.Mouse)
        {
            base.OnHolding(e);
            return;
        }

        Point position = e.GetPosition(_canvas);
        int row = OverlayScrollBar.Contains(ScrollState(), position.X, position.Y) ? -1 : RowAtY(position.Y);
        if (!IsSelectableRow(row))
        {
            base.OnHolding(e);
            return;
        }

        // The press that began it was a pending drag: it ends here, and a selection of several stays for the menu.
        _pressRow = -1;
        _dragging = false;
        _collapseOnRelease = false;
        _textPress = null;
        _textDragging = false;
        if (!InTextSelection(row))
        {
            ClearTextSelection();
            if (!IsRowSelected(row))
                SelectOnly(row);
        }

        OpenLineMenu(position, row);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        _rightPressRow = -1;
        _pressRow = -1;
        _dragging = false;
        _collapseOnRelease = false;
        _textPress = null;
        _textDragging = false;
        _rulerDragging = false;
        _pressedButtonRow = _pressedButton = -1;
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
        SetHoverButton(-1, -1);
        base.OnPointerExited(e);
    }

    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        PointerPointProperties properties = e.GetCurrentPoint(this).Properties;
        double notches = properties.MouseWheelDelta / 120.0;
        if (properties.IsHorizontalMouseWheel)
            SetOffset(_offset, _offsetX + notches * WheelLines * Renderer.Metrics.CharWidth * 4);
        else if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift))
            SetOffset(_offset, _offsetX - notches * WheelLines * Renderer.Metrics.CharWidth * 4);
        else
            ScrollByPixels(-notches * WheelLines * LineHeight);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        double column = Renderer.Metrics.CharWidth;
        bool shift = e.Key is VirtualKey.Up or VirtualKey.Down
            && InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        // Ctrl+C is a reserved key: the shortcut table leaves it to the focused control.
        bool copy = e.Key == VirtualKey.C
            && InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        switch (e.Key)
        {
            case VirtualKey.C when copy:
                if (!Copy())
                {
                    base.OnKeyDown(e);
                    return;
                }

                break;
            case VirtualKey.Up when shift:
                MoveLineSelection(-1);
                break;
            case VirtualKey.Down when shift:
                MoveLineSelection(1);
                break;
            case VirtualKey.Up:
                ScrollByPixels(-LineHeight);
                break;
            case VirtualKey.Down:
                ScrollByPixels(LineHeight);
                break;
            case VirtualKey.PageUp:
                ScrollByPage(-1);
                break;
            case VirtualKey.PageDown:
                ScrollByPage(1);
                break;
            case VirtualKey.Home:
                SetOffset(0, 0);
                break;
            case VirtualKey.End:
                ScrollToEnd();
                break;
            case VirtualKey.Left:
                SetOffset(_offset, _offsetX - 4 * column);
                break;
            case VirtualKey.Right:
                SetOffset(_offset, _offsetX + 4 * column);
                break;
            default:
                base.OnKeyDown(e);
                return;
        }

        e.Handled = true;
    }

    /// <summary>Loaded (and at construction): handles the CanvasControl's events again, runs the thumb's timer and
    /// redraws. Not after <see cref="Release"/>. Idempotent.</summary>
    private void Attach()
    {
        if (_released || _attached)
            return;
        _attached = true;
        _canvas.Draw += OnDraw;
        _canvas.CreateResources += OnCreateResources;
        _scrollBar.Attach();
        // A wrapped table resized while unloaded lays its rows out once it settles.
        if (_wraps && _layoutColumns > 0 && ViewportWidth != _layoutWidth)
            _wrapRelayout.Start();
        _canvas.Invalidate();
    }

    /// <summary>Unloaded or released: stops the thumb's timer, ends a drag or hover, detaches from the CanvasControl
    /// (whose device would otherwise keep this control alive) and disposes the renderer's formats and layouts.
    /// Idempotent.</summary>
    private void Detach()
    {
        _scrollBar.Detach();
        _wrapRelayout.Stop();
        if (_attached)
        {
            _attached = false;
            _canvas.Draw -= OnDraw;
            _canvas.CreateResources -= OnCreateResources;
        }

        // Its metrics stay what they were, so the layout keeps; a new renderer is made on the next draw.
        _renderer?.Dispose();
        _renderer = null;
    }

    private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args) =>
        _renderer?.ResetLayouts();

    /// <summary>A real change of the viewport: the rows are laid out again for the new width (a wrapped table once the
    /// resize settles, <see cref="WrapRelayoutDelay"/> after the last change, and only when its column count changed),
    /// the layouts' cache is dropped, and the offsets are clamped.</summary>
    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width == e.PreviousSize.Width || e.NewSize.Width == _layoutWidth)
        {
            SetOffset(_offset, _offsetX);
        }
        else if (_wraps && _layoutColumns > 0 && _layoutWidth > 0)
        {
            _wrapRelayout.Stop();
            _wrapRelayout.Start();
            SetOffset(_offset, _offsetX);
        }
        else
        {
            Relayout(keepAnchor: true);
        }
    }

    /// <summary>
    /// Lays the rows out for the mode, wrap, font and width (a wrapped one asks each row's line count, measuring a
    /// non-ASCII one, <see cref="BuildLayout"/>), keeping the top row and how far it is scrolled past its top (epx)
    /// with <paramref name="keepAnchor"/>; the layouts' cache is dropped. UI thread, outside a layout pass.
    /// </summary>
    private void Relayout(bool keepAnchor) => Relayout(keepAnchor ? Anchor() : null);

    /// <summary>Lays the rows out as <see cref="Relayout(bool)"/>, then puts <paramref name="anchor"/>'s row (null:
    /// none, the offset only clamped) that far above the viewport's top; wrapped rows are measured from
    /// <paramref name="measureFrom"/> (null: the anchor's row, else the first).</summary>
    private void Relayout((int Row, double Delta)? anchor, int? measureFrom = null)
    {
        _wrapRelayout.Stop();
        DiffLineRenderer renderer = Renderer;
        renderer.ResetLayouts();
        double width = ViewportWidth;
        _layoutWidth = width;
        // No width yet (a card not laid out): no wrap, never one column (4def734); the first width lays them out.
        int columns = _wraps && _section is { } section && width > 0 ? WrapColumns(renderer.Metrics, section, width) : 0;
        if (_layoutColumns != columns || !ReferenceEquals(_layoutRows, _rows) || _layoutMetrics != renderer.Metrics)
        {
            _layoutColumns = columns;
            _layoutRows = _rows;
            _layoutMetrics = renderer.Metrics;
            _baseLayout = BuildLayout(renderer, columns, measureFrom ?? anchor?.Row ?? 0);
        }

        _layout = Inset(_baseLayout);
        RestoreAnchor(anchor);
    }

    /// <summary>The top row on screen and how far it is scrolled past its top (epx); null without rows.</summary>
    private (int Row, double Delta)? Anchor()
    {
        int row = FirstVisibleRow;
        return row >= 0 && row < _layout.Count ? (row, _offset - _layout.TopOf(row)) : null;
    }

    /// <summary>Scrolls so <paramref name="anchor"/>'s row is <c>Delta</c> above the viewport's top again (at most its
    /// height); without one, the offset only clamped. Redraws either way.</summary>
    private void RestoreAnchor((int Row, double Delta)? anchor)
    {
        if (anchor is { } kept && kept.Row >= 0 && kept.Row < _rows.Count)
            SetOffset(_layout.TopOf(kept.Row) + Math.Min(kept.Delta, _layout.HeightOf(kept.Row)), _offsetX, force: true);
        else
            SetOffset(_offset, _offsetX, force: true);
    }

    /// <summary>
    /// The rows' own heights at <paramref name="columns"/> (0: unwrapped). Wrapped, a non-ASCII text is laid out once
    /// per columns and font (kept by text): from row <paramref name="from"/> on for at most <see cref="MeasureBudget"/>
    /// here, the others guessed now and laid out off the UI thread (<see cref="TakeMeasured"/>). DiffTableController's
    /// measureHeights at d4ecc67 (6f6274e).
    /// </summary>
    private DiffLayout BuildLayout(DiffLineRenderer renderer, int columns, int from)
    {
        CancelMeasure();
        DiffMetrics m = renderer.Metrics;
        if (columns <= 0)
            return DiffLayout.For(_rows, m, null, renderer.MeasureLines);
        if (_measuredColumns != columns || _measuredMetrics != m)
        {
            _measured = new Dictionary<string, int>(StringComparer.Ordinal);
            _measuredColumns = columns;
            _measuredMetrics = m;
        }

        Dictionary<string, int> known = _measured;
        long deadline = Stopwatch.GetTimestamp() + (long)(MeasureBudget.TotalSeconds * Stopwatch.Frequency);
        // A viewport's worth of rows at most (each is a line high or more).
        from = Math.Clamp(from, 0, _rows.Count);
        int end = (int)Math.Min(_rows.Count, from + Math.Ceiling(ViewportHeight / m.LineHeight) + 2);
        for (int r = from; r < end && Stopwatch.GetTimestamp() < deadline; r++)
        {
            DiffTableRow row = _rows[r];
            foreach (DiffRow? line in (ReadOnlySpan<DiffRow?>)[row.Single, row.Old, row.New])
            {
                if (line is not { IsLine: true })
                    continue;
                string text = line.Paint.MeasuredText;
                if (!known.ContainsKey(text) && DiffWrap.AsciiLines(text, columns) is null)
                    known[text] = renderer.MeasureLines(text, columns);
            }
        }

        // Only the shown texts' lines stay.
        var used = new Dictionary<string, int>(StringComparer.Ordinal);
        var pending = new List<string>();
        var guessed = new HashSet<string>(StringComparer.Ordinal);
        DiffLayout layout = DiffLayout.For(_rows, m, columns, (text, count) =>
        {
            if (known.TryGetValue(text, out int lines))
            {
                used[text] = lines;
                return lines;
            }

            if (guessed.Add(text))
                pending.Add(text);
            return DiffWrap.GuessedLines(text, count);
        });
        _measured = used;
#if HISTQ_QA
        QaGuessedTexts = pending.Count;
        QaWrappedRows = 0;
        for (int r = 0; r < layout.Count; r++)
        {
            if (layout.HeightOf(r) > m.LineHeight)
                QaWrappedRows++;
        }
#endif
        if (pending.Count > 0)
            StartMeasure(m, columns, pending);
        return layout;
    }

    /// <summary>Lays <paramref name="texts"/> out on a background task; their lines come back to the UI thread
    /// (<see cref="TakeMeasured"/>) unless a newer layout or <see cref="Release"/> came first.</summary>
    private void StartMeasure(DiffMetrics m, int columns, List<string> texts)
    {
        int generation = ++_measureGeneration;
        var cancel = new CancellationTokenSource();
        _measureCancel = cancel;
        CancellationToken ct = cancel.Token;
        Microsoft.UI.Dispatching.DispatcherQueue dispatcher = DispatcherQueue;
        _ = Task.Run(() =>
        {
            try
            {
                if (DiffLineRenderer.MeasureAll(m, columns, texts, ct) is { } lines)
                    dispatcher.TryEnqueue(() => TakeMeasured(generation, lines));
            }
            catch (Exception error)
            {
                CrashLog.Recovered("Diff wrapped heights (not measured)", error);
            }
        }, CancellationToken.None);
    }

    /// <summary>The guessed rows' lines, measured: the rows laid out again with them, the top row kept where it is (the
    /// rows on screen were measured first, so they stay). UI thread.</summary>
    private void TakeMeasured(int generation, Dictionary<string, int> lines)
    {
        if (generation != _measureGeneration || _released || _layoutMetrics is not { } m || _layoutColumns <= 0)
            return;
        _measureCancel?.Dispose();
        _measureCancel = null;
        foreach ((string text, int count) in lines)
            _measured[text] = count;
        (int Row, double Delta)? anchor = Anchor();
        Dictionary<string, int> known = _measured;
        _baseLayout = DiffLayout.For(_rows, m, _layoutColumns,
            (text, count) => known.TryGetValue(text, out int measured) ? measured : DiffWrap.GuessedLines(text, count));
        _layout = Inset(_baseLayout);
        _renderer?.ResetLayouts();
#if HISTQ_QA
        QaMeasuredTexts += lines.Count;
        QaWrappedRows = 0;
        for (int r = 0; r < _baseLayout.Count; r++)
        {
            if (_baseLayout.HeightOf(r) > m.LineHeight)
                QaWrappedRows++;
        }
#endif
        RestoreAnchor(anchor);
    }

    /// <summary>The background measuring stops; its result is dropped.</summary>
    private void CancelMeasure()
    {
        _measureGeneration++;
        if (_measureCancel is not { } cancel)
            return;
        _measureCancel = null;
        cancel.Cancel();
        cancel.Dispose();
    }

    /// <summary>A background measuring runs (the rows' guessed heights wait for it).</summary>
    internal bool IsMeasuring => _measureCancel is not null;

    /// <summary>The rows and metrics the layout was built for.</summary>
    private IReadOnlyList<DiffTableRow>? _layoutRows;
    private DiffMetrics? _layoutMetrics;

    /// <summary>The columns a wrapped line gets: the row's text area (a Split half's), whole columns.</summary>
    private int WrapColumns(DiffMetrics m, DiffSection section, double width)
    {
        double numberWidth = m.NumberWidth(section.LargestLine);
        double room = _mode == DiffMode.Split
            ? Math.Floor(width / 2) - (numberWidth + m.SignWidth)
            : width - TextX(m, section);
        return m.WrapColumns(room);
    }

    /// <summary>Where a unified row's text starts: after the two number gutters and the sign.</summary>
    private static double TextX(DiffMetrics m, DiffSection section) =>
        2 * m.NumberWidth(section.LargestLine) + m.SignWidth;

    /// <summary>A row at or above the top row <see cref="ScrollToFirstChange"/> lands on: <see cref="DiffJump.LinesAbove"/>
    /// rows above the first change (rows above it may be taller than a line), and no lower than a viewport of line rows
    /// from the end (the offset stops at the last row); 0 without a change.</summary>
    private int FirstChangeTopRow()
    {
        if (_section?.ChangeStarts(_mode) is not { Count: > 0 } starts)
            return 0;
        int lastTop = _rows.Count - (int)Math.Ceiling(ViewportHeight / LineHeight) - 2;
        return Math.Max(0, Math.Min(starts[0] - DiffJump.LinesAbove, lastTop));
    }

    private void ScrollToFirstChange()
    {
        if (_section is not { } section)
            return;
        IReadOnlyList<int> starts = section.ChangeStarts(_mode);
        SetOffset(starts.Count > 0 ? DiffJump.OffsetFor(_layout, starts[0], LineHeight) : 0, 0);
    }

    /// <summary>Moves to (<paramref name="y"/>, <paramref name="x"/>), clamped, and redraws when it changed (or
    /// <paramref name="force"/>).</summary>
    private void SetOffset(double y, double x, bool force = false)
    {
        if (!double.IsFinite(y) || !double.IsFinite(x))
            return;
        y = Math.Clamp(y, 0, MaxOffset);
        x = Math.Clamp(x, 0, MaxOffsetX);
        if (!force && y == _offset && x == _offsetX)
            return;
        bool scrolled = y != _offset;
        _offset = y;
        _offsetX = x;
        if (scrolled)
            _scrollBar.Show();
        _canvas.Invalidate();
        ViewportChanged?.Invoke();
    }

    // Text selection and copy (DiffLineTable.swift at d4ecc67: DiffTextSelection, textHit, copySelection).

    /// <summary>The place in a line's text under <paramref name="position"/> (viewport epx) and its side (0 a unified
    /// row, 1 a Split pair's old line, 2 its new one); null outside the text (the gutters, a hunk header, an inset, an
    /// empty half).</summary>
    private TextPoint? TextHit(Point position)
    {
        int row = RowAtY(position.Y);
        if (!IsSelectableRow(row) || _section is null)
            return null;
        int column = _rows[row].IsPair ? (position.X < Math.Floor(ViewportWidth / 2) ? 1 : 2) : 0;
        if (LineAt(row, column) is not { } line)
            return null;
        double left = TextLeft(column);
        if (position.X < left)
            return null;
        return new TextPoint(row, column, OffsetIn(row, column, line, position.X - left, position.Y - TopOfRow(row)));
    }

    /// <summary>A drag's move: the selection's end goes to the place under <paramref name="position"/> on its side (a
    /// hunk header or an empty half: that row's start; past the rows' ends, the first or last row on screen).</summary>
    private void ExtendTextSelection(Point position)
    {
        if (_textSelection is not { } selection || _rows.Count == 0)
            return;
        int row = RowNearY(position.Y);
        if (row < 0)
            return;
        int offset = LineAt(row, selection.Column) is { } line
            ? OffsetIn(row, selection.Column, line, position.X - TextLeft(selection.Column), position.Y - TopOfRow(row))
            : 0;
        TextSelection next = selection with { HeadRow = row, HeadOffset = offset };
        if (next == selection)
            return;
        _textSelection = next;
        _canvas.Invalidate();
    }

    /// <summary>The line of <paramref name="row"/> on side <paramref name="column"/>; null for a hunk header or an empty
    /// half.</summary>
    private DiffRow? LineAt(int row, int column)
    {
        if (row < 0 || row >= _rows.Count)
            return null;
        DiffTableRow table = _rows[row];
        DiffRow? line = column switch
        {
            0 => table.Single,
            1 => table.Old,
            _ => table.New,
        };
        return line is { IsLine: true } ? line : null;
    }

    /// <summary>Where side <paramref name="column"/>'s text starts in the viewport (as <see cref="OnDraw"/>'s cells).</summary>
    private double TextLeft(int column)
    {
        if (_section is not { } section)
            return 0;
        DiffMetrics m = Renderer.Metrics;
        double numberWidth = m.NumberWidth(section.LargestLine);
        return column switch
        {
            0 => 2 * numberWidth + m.SignWidth - _offsetX,
            1 => numberWidth + m.SignWidth,
            _ => Math.Floor(ViewportWidth / 2) + numberWidth + m.SignWidth,
        };
    }

    /// <summary>The offset in <paramref name="line"/>'s display text nearest (<paramref name="x"/>, <paramref name="y"/>)
    /// from its text's left and its row's top: from its drawn layout, else (a monospaced line drawn in pieces) by
    /// columns.</summary>
    private int OffsetIn(int row, int column, DiffRow line, double x, double y)
    {
        DiffLineRenderer renderer = Renderer;
        DiffMetrics m = renderer.Metrics;
        float top = (float)(y - (_layoutColumns > 0 ? m.WrapPadding / 2 : 0));
        if (renderer.TryOffsetAt(DiffLineRenderer.Key(row, column), (float)x, top, out int offset))
            return offset;
        return DiffTextColumns.OffsetAt(line.Paint.DisplayText, x / m.CharWidth);
    }

    /// <summary>The selected part of <paramref name="row"/>'s line on side <paramref name="column"/>, whose display text
    /// is <paramref name="length"/> long; empty when none is.</summary>
    private DiffTextMark TextMark(int row, int column, int length)
    {
        if (_textSelection is not { } selection || selection.Column != column || row < selection.StartRow
            || row > selection.EndRow)
        {
            return default;
        }

        int lower = row == selection.StartRow ? Math.Min(selection.StartOffset, length) : 0;
        int upper = row == selection.EndRow ? Math.Min(selection.EndOffset, length) : length;
        return new DiffTextMark(lower, Math.Max(lower, upper), row < selection.EndRow);
    }

    /// <summary>Text is selected and <paramref name="row"/> is in its rows.</summary>
    private bool InTextSelection(int row) =>
        _textSelection is { IsEmpty: false } selection && row >= selection.StartRow && row <= selection.EndRow;

    private void ClearTextSelection()
    {
        if (_textSelection is null)
            return;
        _textSelection = null;
        _canvas.Invalidate();
    }

    /// <summary>The selected text: each line's selected part (its raw text), one per line, no numbers, no
    /// <c>+</c>/<c>−</c>; null when none.</summary>
    private string? SelectedText()
    {
        if (_textSelection is not { IsEmpty: false } selection)
            return null;
        var parts = new List<string>();
        for (int row = selection.StartRow; row <= selection.EndRow && row < _rows.Count; row++)
        {
            if (LineAt(row, selection.Column) is not { } line)
                continue;
            string text = line.Text;
            int lower = row == selection.StartRow ? Math.Min(selection.StartOffset, text.Length) : 0;
            int upper = row == selection.EndRow ? Math.Min(selection.EndOffset, text.Length) : text.Length;
            if (upper > lower || row < selection.EndRow)
                parts.Add(text[lower..Math.Max(lower, upper)]);
        }

        return parts.Count == 0 ? null : string.Join("\n", parts);
    }

    /// <summary>The selected lines whole, one per line with a final break (a Split pair's old line, then its new one; no
    /// <c>+</c>/<c>−</c>, no numbers); null when none.</summary>
    private string? SelectedLinesText()
    {
        if (_selectedCount == 0)
            return null;
        var lines = new List<string>();
        for (int r = 0; r < _selected.Length && r < _rows.Count; r++)
        {
            if (!_selected[r])
                continue;
            DiffTableRow row = _rows[r];
            if (row.Single is { } single)
            {
                lines.Add(single.Text);
                continue;
            }

            if (row.Old is { } old)
                lines.Add(old.Text);
            if (row.New is { } added && !ReferenceEquals(added, row.Old))
                lines.Add(added.Text);
        }

        return lines.Count == 0 ? null : string.Join("\n", lines) + "\n";
    }

    /// <summary>What Copy copies: the selected text, else the selected lines; null when nothing is selected.</summary>
    internal string? CopyText => SelectedText() ?? SelectedLinesText();

    /// <summary>What is selected, for UI Automation: "3 lines selected", "12 characters selected" or "".</summary>
    internal string SelectionStatus => SelectedText() is { } text
        ? text.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + (text.Length == 1 ? " character selected" : " characters selected")
        : _selectedCount > 0
            ? _selectedCount.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + (_selectedCount == 1 ? " line selected" : " lines selected")
            : "";

    /// <summary>Whether <paramref name="row"/>'s line holds selected text (UI Automation's item status).</summary>
    internal bool HasSelectedText(int row) => InTextSelection(row) && IsSelectableRow(row);

    /// <summary>Copy, Ctrl+C: the selected text, else the selected lines, onto the clipboard (off the UI thread);
    /// false when nothing is selected.</summary>
    internal bool Copy()
    {
        if (CopyText is not { } text)
            return false;
        _ = ToastHost.CopyAsync(text);
        return true;
    }

    private MenuFlyoutItem CopyItem()
    {
        var item = new MenuFlyoutItem { Text = "Copy", KeyboardAcceleratorTextOverride = "Ctrl+C" };
        item.Click += (_, _) => Copy();
        return item;
    }

    /// <summary>Full file's ruler shows: it has marks and the rows are taller than the viewport.</summary>
    private bool ShowsRuler => _ruler.Length > 0 && CanScroll;

    /// <summary>A press or drag on the ruler: the place at <paramref name="y"/> of the whole rows comes to the
    /// middle (DiffChangeRuler.center at d4ecc67).</summary>
    private void CenterAt(double y)
    {
        double at = Math.Clamp(y, 0, ViewportHeight) / Math.Max(1, ViewportHeight) * _layout.TotalHeight;
        SetOffset(at - ViewportHeight / 2, _offsetX);
    }

    /// <summary>The ruler's marks over the scroll bar's zone, each run where its rows sit in the whole rows, at least 3
    /// epx high.</summary>
    private void DrawRuler(CanvasDrawingSession ds, float width, double height)
    {
        double total = _layout.TotalHeight;
        if (total <= 0)
            return;
        double scale = height / total;
        DiffPalette palette = DiffPalette.Current;
        float x = width - (float)OverlayScrollBar.ZoneWidth + 3;
        float laneWidth = (float)OverlayScrollBar.ZoneWidth - 6;
        foreach ((int first, int last, bool added) in _ruler)
        {
            if (last >= _layout.Count)
                continue;
            double top = _layout.TopOf(first) * scale;
            double bottom = (_layout.TopOf(last) + _layout.HeightOf(last)) * scale;
            ds.FillRectangle(x, (float)top, laneWidth, (float)Math.Max(3, bottom - top),
                added ? palette.RulerAdded : palette.RulerRemoved);
        }
    }

    /// <summary>A place in a line's text: its row, its side (0 unified, 1 Split old, 2 Split new) and a UTF-16 offset
    /// in its display text.</summary>
    private readonly record struct TextPoint(int Row, int Column, int Offset);

    /// <summary>Text selected by a drag, from where it started (anchor) to where the pointer is (head), on one
    /// side.</summary>
    private readonly record struct TextSelection(int Column, int AnchorRow, int AnchorOffset, int HeadRow, int HeadOffset)
    {
        private bool AnchorFirst => AnchorRow < HeadRow || (AnchorRow == HeadRow && AnchorOffset <= HeadOffset);

        public int StartRow => AnchorFirst ? AnchorRow : HeadRow;

        public int StartOffset => AnchorFirst ? AnchorOffset : HeadOffset;

        public int EndRow => AnchorFirst ? HeadRow : AnchorRow;

        public int EndOffset => AnchorFirst ? HeadOffset : AnchorOffset;

        public bool IsEmpty => AnchorRow == HeadRow && AnchorOffset == HeadOffset;
    }

    private OverlayScrollState ScrollState() =>
        OverlayScrollState.FromPixels(ViewportWidth, ViewportHeight, _layout.TotalHeight, _offset);

    private static string LineName(DiffRow row) => row.Kind switch
    {
        DiffRowKind.Added => "Added: " + row.Text,
        DiffRowKind.Removed => "Removed: " + row.Text,
        _ => row.Text,
    };

    /// <summary>A hunk button's fill: Stage green, Discard a light red, Revert orange, Unstage the plain fill.</summary>
    private static Windows.UI.Color ButtonFill(PatchBuilder.Action action) => action switch
    {
        PatchBuilder.Action.Stage => DiffPalette.Current.StageButton,
        PatchBuilder.Action.Discard => DiffPalette.Current.DiscardButton,
        PatchBuilder.Action.Revert => DiffPalette.Current.RevertButton,
        _ => DiffPalette.Current.PlainButton,
    };

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        long started = Stopwatch.GetTimestamp();
        DiffLineRenderer renderer = Renderer;
        CanvasDrawingSession ds = args.DrawingSession;
        float width = (float)sender.ActualWidth;
        double height = sender.ActualHeight;
        int first = -1;
        int last = -1;
        if (_rows.Count > 0 && height > 0 && _section is { } section)
        {
            DiffMetrics m = renderer.Metrics;
            float numberWidth = (float)m.NumberWidth(section.LargestLine);
            float signWidth = (float)m.SignWidth;
            float x0 = (float)-_offsetX;
            float half = MathF.Floor(width / 2);
            bool split = _mode == DiffMode.Split;
            float wrapWidth = _layoutColumns > 0 ? (float)m.WrapWidth(_layoutColumns) : 0;
            float hunkColumn = renderer.HunkCharWidth;
            IReadOnlyList<PatchBuilder.Action> actions = _actions.Actions;
            bool enabled = !_applying;
            var unified = new DiffCell(
                0, width, x0, x0 + numberWidth, x0 + 2 * numberWidth, x0 + 2 * numberWidth + signWidth, wrapWidth,
                false);
            var left = new DiffCell(0, half, 0, float.NaN, numberWidth, numberWidth + signWidth, wrapWidth, true);
            var right = new DiffCell(
                half, width, half, float.NaN, half + numberWidth, half + numberWidth + signWidth, wrapWidth, true);

            first = _layout.RowAt(_offset);
            double bottom = _offset + height;
            // The matches of the rows drawn: a cursor from the first drawn row's first match on (sorted by row).
            DiffFound? found = _found is { } marks && ReferenceEquals(marks.Section, section) && marks.Mode == _mode
                ? marks
                : null;
            DiffSearchMatch[]? matches = found?.Matches;
            int foundEnd = found is null ? 0 : found.Start + found.Count;
            int cursor = found is null ? 0 : DiffSearch.FirstAtOrAfter(found.Matches, found.Start, foundEnd, first);
            int current = found?.Current ?? -1;
            int token = found?.Token ?? 0;
            for (int r = first; r < _rows.Count; r++)
            {
                double rowTop = _layout.TopOf(r);
                if (rowTop >= bottom)
                    break;
                last = r;
                float top = (float)(rowTop - _offset);
                // The row's own height: an inset under it stays empty (its owner's views are over it).
                float rowHeight = (float)_baseLayout.HeightOf(r);
                DiffTableRow row = _rows[r];
                // This row's matches: [rowStart, cursor), the old half's before the new half's ([rowStart, newStart)).
                while (cursor < foundEnd && matches![cursor].Row < r)
                    cursor++;
                int rowStart = cursor;
                while (cursor < foundEnd && matches![cursor].Row == r)
                    cursor++;
                int newStart = rowStart;
                while (newStart < cursor && matches![newStart].Column != DiffTextColumn.New)
                    newStart++;
                bool selected = r < _selected.Length && _selected[r];
                if (row.Single is { } single)
                {
                    if (single.Kind == DiffRowKind.Hunk)
                    {
                        // Its buttons at the viewport's right (labels made with the selection, not here).
                        int hunk = single.Hunk;
                        renderer.DrawHunk(ds, single, top, rowHeight, width, _actions.TrailingWidth(hunk, hunkColumn));
                        string[] labels = _actions.LabelsOf(hunk);
                        for (int i = 0; i < labels.Length; i++)
                        {
                            renderer.DrawHunkButton(
                                ds, labels[i], _actions.ButtonRect(hunk, i, width, top, rowHeight, hunkColumn),
                                ButtonFill(actions[i]), r == _hoverButtonRow && i == _hoverButton, enabled);
                        }
                    }
                    else
                    {
                        renderer.DrawLine(
                            ds, DiffLineRenderer.Key(r, 0), single, single.OldNumber, single.NewNumber, unified, top,
                            rowHeight, new DiffFoundSlice(matches, rowStart, cursor, current, token), selected,
                            TextMark(r, 0, single.Paint.DisplayText.Length));
                        if (selected)
                            renderer.DrawSelectionEdge(ds, top, rowHeight);
                    }

                    continue;
                }

                var oldFound = new DiffFoundSlice(matches, rowStart, newStart, current, token);
                if (row.Old is { } old)
                    renderer.DrawLine(
                        ds, DiffLineRenderer.Key(r, 1), old, old.OldNumber, null, left, top, rowHeight, oldFound,
                        selected, TextMark(r, 1, old.Paint.DisplayText.Length));
                // A context line's matches are on its old half and mark both halves.
                if (row.New is { } added)
                    renderer.DrawLine(
                        ds, DiffLineRenderer.Key(r, 2), added, added.NewNumber, null, right, top, rowHeight,
                        row.Old?.Kind == DiffRowKind.Context
                            ? oldFound
                            : new DiffFoundSlice(matches, newStart, cursor, current, token),
                        selected, TextMark(r, 2, added.Paint.DisplayText.Length));
                if (split)
                    renderer.DrawSeparator(ds, half, top, rowHeight);
                if (selected)
                    renderer.DrawSelectionEdge(ds, top, rowHeight);
            }

            // Kept: the rows on screen and a viewport's worth on either side (a scroll that turns back finds them).
            renderer.EvictOutside(first, last, Math.Max(16, last - first + 1));
        }

        if (ShowsRuler)
            DrawRuler(ds, width, height);
        double opacity = _scrollBar.Opacity();
        if (opacity > 0)
            _scrollBar.Draw(ds, ScrollState(), opacity);

        DrawCompleted?.Invoke(this, new DiffDrawInfo(Stopwatch.GetElapsedTime(started).TotalMilliseconds, first, last));
    }
}
