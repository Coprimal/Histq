// Pane A or B of the conflict editor: that side's whole file, one row per line, fixed rows that never wrap (a long line
// scrolls sideways, drawn cut by LongLine). A line inside a conflict gets a tick box in the gutter and, right of it, an
// edge bar and a band over the number and the text (A blue, B gold; stronger once ticked). Ported from
// ConflictLinePane.swift at d4011a0 (10-310), where an NSTableView reuses cells; here a viewport-sized Win2D canvas
// draws only the rows on screen, as BlameCanvas does. Windows adds a conflict tick box (the conflict's first line on this
// side, left of the line boxes), which ticks the side's whole part of that conflict (ThreeWayMerge's per-conflict
// SetTicked). Rows are selected as in the diff table (a press, Shift and Ctrl, Shift+Up / Shift+Down); Ctrl+C copies
// them whole (the Mac's Cmd+C, ConflictPaneController.copySelection at d4ecc67) and Space ticks or unticks their conflict
// lines (Windows: the Mac ticks by its line checkboxes only). While a write of the conflict runs the tick boxes are drawn
// faded and refuse every tick (the Mac disables the editor's controls).
using System.Diagnostics;
using System.Globalization;
using Histq.App.Diff;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace Histq.App.Conflict;

/// <summary>
/// One side's lines ready to draw, made on any thread (the editor's load, off the UI thread) from the side's lines in
/// order with one scan state, as BlameRows makes a blame's: each line's paint record (its
/// terminator dropped, cut by <see cref="LongLine"/>, control and bidi characters replaced), its tokens and its number's
/// text; the widest row's columns and the longest line (the probe's row). Never changed once made.
/// </summary>
internal sealed class ConflictPaneRows
{
    /// <summary>A longer line stays plain (DiffRowBuilder's limit).</summary>
    private const int MaxScannedLength = 10_000;

    private ConflictPaneRows(int count)
    {
        Paints = new DiffRowPaint[count];
        Tokens = new IReadOnlyList<SyntaxToken>[count];
        Numbers = new string[count];
    }

    public DiffRowPaint[] Paints { get; }

    public IReadOnlyList<SyntaxToken>[] Tokens { get; }

    public string[] Numbers { get; }

    public int Count => Paints.Length;

    /// <summary>The widest row in columns (a cut row's mark included): the sideways scroll's extent.</summary>
    public int Columns { get; private set; }

    /// <summary>The row of the longest line (UTF-16 units before the cut); -1 without rows.</summary>
    public int LongestRow { get; private set; } = -1;

    /// <summary>The rows of <paramref name="lines"/> (one side's lines, each with its terminator, as
    /// <see cref="ThreeWayMerge.ALines"/> keeps them), coloured for <paramref name="language"/> (null: plain). Any
    /// thread; throws <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.</summary>
    public static ConflictPaneRows Build(IReadOnlyList<string> lines, Language? language, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var rows = new ConflictPaneRows(lines.Count);
        var state = new ScanState();
        int columns = 0;
        int longest = -1;
        int longestLength = -1;
        // The lines scanned last.
        string[] shown = [];
        for (int i = 0; i < lines.Count; i++)
        {
            if ((i & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
                shown = new string[Math.Min(1024, lines.Count - i)];
                for (int j = 0; j < shown.Length; j++)
                    shown[j] = DiffRowBuilder.Display(WithoutNewline(lines[i + j]));
                // A line too long is scanned as an empty one, which has no tokens and leaves the state as it is.
                SyntaxScanner.ScanLines(
                    Array.ConvertAll(shown, line => line.Length > MaxScannedLength ? "" : line), ref state, language)
                    .CopyTo(rows.Tokens, i);
            }

            string raw = lines[i];
            if (raw.Length > longestLength)
            {
                longestLength = raw.Length;
                longest = i;
            }

            DiffRowPaint paint = DiffRowPaint.Make(shown[i & 1023], rows.Tokens[i], null);
            rows.Paints[i] = paint;
            rows.Numbers[i] = (i + 1).ToString(CultureInfo.InvariantCulture);
            columns = Math.Max(columns, paint.Columns);
        }

        rows.Columns = columns;
        rows.LongestRow = longest;
        return rows;
    }

    /// <summary>The line without its final <c>\n</c> (<see cref="DiffRowBuilder.Display"/> then drops a <c>\r</c>).</summary>
    private static string WithoutNewline(string line) => line.EndsWith('\n') ? line[..^1] : line;
}

/// <summary>A tick box clicked in pane A or B (a click or UI Automation's Toggle): the owner updates the model and
/// shows it again (<see cref="ConflictLinePane.Show"/>). <paramref name="Conflict"/> is the conflict's index (into
/// <see cref="ThreeWayMerge.ConflictRegions"/>); <paramref name="Line"/> is the line (0-based, in the side's lines) for
/// a line box, -1 for the conflict box, which takes the side's whole part of the conflict:
/// <c>SetTicked(Ticked, Side, Conflict)</c> for -1, else <c>SetTicked(Ticked, Side, [Line])</c>. <paramref name="Lines"/>
/// (Space on selected rows) are several conflict lines of the side, <paramref name="Conflict"/> the first one's:
/// <c>SetTicked(Ticked, Side, Lines)</c>.</summary>
internal readonly record struct ConflictTickRequest(
    ThreeWayMerge.Side Side, bool Ticked, int Conflict, int Line, IReadOnlyList<int>? Lines = null);

/// <summary>
/// Pane A or B of the conflict editor (ConflictLinePane.swift at d4011a0): the side's whole file in a viewport-sized
/// Win2D canvas that draws only the rows on screen (fixed rows of <see cref="DiffMetrics.LineHeight"/>, so a scroll
/// offset is a line number and back), with its own scroll bar (<see cref="OverlayScrollBar"/>). Each row: the conflict
/// tick box column, the line tick box column (both never tinted), then inside a conflict the side's edge bar and band
/// (stronger once ticked) under the number and the text; the text in syntax colours drawn by
/// <see cref="DiffLineRenderer"/> from <see cref="ConflictPaneRows"/>, never wrapped, a line over
/// <see cref="LongLine.Cap"/> drawn cut with the dim mark (the model keeps every byte). Everything scrolls sideways.
/// <para>
/// The pane never changes the model: a tick box click raises <see cref="TickRequested"/> and redraws; the owner ticks
/// the merge (or a clone) and calls <see cref="Show"/> with the same rows, which only redraws. Draws read only memory.
/// Wheel, Page Up, Page Down, Home, End, Up and Down scroll; Shift+wheel, a horizontal wheel, Left and Right scroll
/// sideways. A vertical scroll raises <see cref="TopLineChanged"/> (<see cref="ScrollSync"/>).
/// </para>
/// <para>
/// Selection (as <see cref="DiffTableCanvas"/>'s lines): a press on a row outside its tick boxes selects it alone,
/// Shift extends from the anchor, Ctrl adds or drops one; Shift+Up and Shift+Down grow or shrink the range. Ctrl+C copies
/// the selected lines whole (the side's text, line breaks dropped, one per line). Space ticks the selected conflict lines,
/// or unticks them when all are ticked, as one request. <see cref="IsLocked"/> fades the tick boxes and refuses ticks.
/// </para>
/// </summary>
internal sealed partial class ConflictLinePane : UserControl, IConflictScrollView
{
    /// <summary>Lines per wheel notch (120 units).</summary>
    private const double WheelLines = 3;

    /// <summary>After the widest line, so its last column clears the scroll bar.</summary>
    private const double ContentTrailing = 24;

    /// <summary>Each tick box's column (ConflictLayout.checkboxWidth).</summary>
    private const float BoxColumn = 20;

    /// <summary>The conflict's edge bar (ConflictLayout.barWidth).</summary>
    private const float BarWidth = 3;

    /// <summary>The tick box's side, at most (a smaller font's row gets a smaller one).</summary>
    private const float BoxSize = 13;

    /// <summary>Between the edge bar's column and the number; between the number and the text.</summary>
    private const float NumberInset = 4;
    private const float TextGap = 10;

    private readonly CanvasControl _canvas;
    private readonly OverlayScrollBar _scrollBar;

    private DiffLineRenderer? _renderer;
    private double _fontSize = 12;
    private bool _attached;
    private bool _released;

    private ConflictPaneRows? _rows;
    private ThreeWayMerge? _merge;

    /// <summary>The conflict index of each region (-1 for a region that is not a conflict), made once per load.</summary>
    private int[] _conflictOfRegion = [];

    /// <summary>The <see cref="ThreeWayMerge.ConflictRegions"/> <see cref="_conflictOfRegion"/> was made from (clones
    /// share it).</summary>
    private IReadOnlyList<int>? _mappedConflicts;

    /// <summary>Per conflict, how many of this side's lines are ticked (-1: not counted since the last show).</summary>
    private int[] _tickedCount = [];

    /// <summary>The vertical offset into the rows (epx, 0 = the top) and the sideways one.</summary>
    private double _offset;
    private double _offsetX;

    /// <summary>A left press on a tick box: its row and whether it is the conflict box (-1: none).</summary>
    private int _pressRow = -1;
    private bool _pressConflictBox;

    /// <summary>The selected rows (one flag per row) and how many; the row a Shift range starts at and the row it last
    /// went to (-1: none).</summary>
    private bool[] _selected = [];
    private int _selectedCount;
    private int _anchor = -1;
    private int _focusRow = -1;

    /// <summary>A write of the conflict runs: no tick is taken.</summary>
    private bool _locked;

    internal ConflictLinePane(ThreeWayMerge.Side side)
    {
        Side = side;
        IsTabStop = true;
        _canvas = new CanvasControl();
        _canvas.SizeChanged += (_, _) => SetOffset(_offset, _offsetX);
        _scrollBar = new OverlayScrollBar(DispatcherQueue, _canvas.Invalidate);
        Attach();

        // A background, even transparent, makes the whole area hit-testable.
        var root = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        root.Children.Add(_canvas);
        Content = root;
        AutomationProperties.SetName(this, side == ThreeWayMerge.Side.A ? "Side A lines" : "Side B lines");
        ContextRequested += OnContextRequested;

        Loaded += (_, _) => Attach();
        Unloaded += (_, _) =>
        {
            // A quick remove and add can deliver this Unloaded after the new Loaded: the canvas stays as it is.
            if (!IsLoaded)
                Detach();
        };
    }

    /// <summary>A tick box was clicked (or toggled through UI Automation). UI thread.</summary>
    internal event Action<ConflictTickRequest>? TickRequested;

    /// <summary>Shift+F10 or the Menu key in the pane (the Mac's conflict editor has no menu of its own): the owner
    /// opens the conflicted file's row menu, as the diff's lines do with no line selected. UI thread.</summary>
    internal event Action? FileMenuRequested;

    /// <inheritdoc/>
    public event Action<IConflictScrollView>? TopLineChanged;

    internal ThreeWayMerge.Side Side { get; }

    /// <summary>The code font size (codeFontSize); a change keeps the top line.</summary>
    internal double CodeFontSize
    {
        get => _fontSize;
        set
        {
            if (value == _fontSize || !double.IsFinite(value))
                return;
            double top = TopLine;
            _fontSize = value;
            _renderer?.Dispose();
            _renderer = null;
            SetOffset(top * LineHeight, _offsetX, force: true);
        }
    }

    /// <summary>The rows shown (null: none).</summary>
    internal ConflictPaneRows? Rows => _rows;

    /// <summary>A write of the conflict runs (the session's ConflictBusy): the tick boxes are drawn faded, and a click,
    /// Space or UI Automation's Toggle ticks nothing (the session would refuse it). UI thread.</summary>
    internal bool IsLocked
    {
        get => _locked;
        set
        {
            if (value == _locked)
                return;
            _locked = value;
            _canvas.Invalidate();
        }
    }

    public int RowCount => _rows?.Count ?? 0;

    internal double LineHeight => Renderer.Metrics.LineHeight;

    internal double ViewportHeight => Math.Max(0, _canvas.ActualHeight);

    internal double ViewportWidth => Math.Max(0, _canvas.ActualWidth);

    /// <inheritdoc/>
    public double TopLine => _offset / LineHeight;

    /// <summary>The top row on screen (maybe partly), -1 without rows.</summary>
    internal int FirstVisibleRow => RowCount == 0 ? -1 : Math.Min(RowCount - 1, (int)(_offset / LineHeight));

    /// <summary>The bottom row on screen (maybe partly), -1 without rows.</summary>
    internal int LastVisibleRow
    {
        get
        {
            if (RowCount == 0)
                return -1;
            double bottom = _offset + ViewportHeight;
            int row = (int)Math.Ceiling(bottom / LineHeight) - 1;
            return Math.Clamp(row, FirstVisibleRow, RowCount - 1);
        }
    }

    internal bool CanScroll => MaxOffset > 0;

    internal double ScrollFraction => MaxOffset > 0 ? Math.Clamp(_offset / MaxOffset, 0, 1) : 0;

    internal double ViewFraction => ContentHeight > 0 ? Math.Clamp(ViewportHeight / ContentHeight, 0, 1) : 1;

    private double ContentHeight => RowCount * LineHeight;

    private double MaxOffset => Math.Max(0, ContentHeight - ViewportHeight);

    /// <summary>The largest sideways offset: the widest line's end (its mark's when cut) at the right edge.</summary>
    private double MaxOffsetX
    {
        get
        {
            if (_rows is not { } rows)
                return 0;
            DiffMetrics m = Renderer.Metrics;
            return Math.Max(0, TextX(m) + rows.Columns * m.CharWidth + ContentTrailing - ViewportWidth);
        }
    }

    private ThreeWayMerge.Pane Pane => Side == ThreeWayMerge.Side.A ? ThreeWayMerge.Pane.A : ThreeWayMerge.Pane.B;

    private DiffLineRenderer Renderer => _renderer ??= new DiffLineRenderer(_fontSize);

    /// <summary>
    /// Shows <paramref name="rows"/> (this side's, made by <see cref="ConflictPaneRows.Build"/> from
    /// <paramref name="merge"/>'s lines) with <paramref name="merge"/>'s conflicts and ticks; null for none. New rows (a
    /// load) start at the top; the same rows again (a tick or an edit, with the merge changed in place or a clone of
    /// the same load) only redraw. The pane reads <paramref name="merge"/> when it draws and never changes it. UI
    /// thread.
    /// </summary>
    internal void Show(ConflictPaneRows? rows, ThreeWayMerge? merge)
    {
        if (rows is null || merge is null)
        {
            rows = null;
            merge = null;
        }

        bool same = ReferenceEquals(rows, _rows);
        _rows = rows;
        _merge = merge;
        if (merge is null)
        {
            _conflictOfRegion = [];
            _mappedConflicts = null;
            _tickedCount = [];
        }
        else if (!ReferenceEquals(merge.ConflictRegions, _mappedConflicts)
            || _conflictOfRegion.Length != merge.Regions.Count)
        {
            MapConflicts(merge);
        }
        else
        {
            Array.Fill(_tickedCount, -1);
        }

        if (!same)
        {
            _offset = 0;
            _offsetX = 0;
            _pressRow = -1;
            ClearSelection();
            _renderer?.ResetLayouts();
            SetOffset(0, 0, force: true);
            return;
        }

        _canvas.Invalidate();
    }

    /// <summary>The pane is gone for good (the editor closed): drops its rows and takes the Win2D canvas out of the
    /// tree. UI thread, outside a layout pass.</summary>
    internal void Release()
    {
        _released = true;
        Detach();
        _rows = null;
        _merge = null;
        ClearSelection();
        _conflictOfRegion = [];
        _mappedConflicts = null;
        _tickedCount = [];
        _canvas.RemoveFromVisualTree();
    }

    /// <inheritdoc/>
    public double ScrollToLine(double line)
    {
        if (double.IsFinite(line))
            SetOffset(Math.Max(0, line) * LineHeight, _offsetX, notify: false);
        return TopLine;
    }

    /// <summary>Scrolls by <paramref name="dy"/> epx, down when positive, clamped to the rows.</summary>
    internal void ScrollByPixels(double dy)
    {
        if (double.IsFinite(dy))
            SetOffset(_offset + dy, _offsetX);
    }

    /// <summary>Scrolls one viewport up (<paramref name="direction"/> -1) or down (+1).</summary>
    internal void ScrollByPage(int direction) =>
        ScrollByPixels(Math.Sign(direction) * Math.Max(LineHeight, ViewportHeight - LineHeight));

    /// <summary>Scrolls to <paramref name="fraction"/> of the scroll range (0 the top, 1 the end); NaN scrolls nowhere.</summary>
    internal void ScrollToFraction(double fraction)
    {
        if (!double.IsNaN(fraction))
            SetOffset(Math.Clamp(fraction, 0, 1) * MaxOffset, _offsetX);
    }

    // Conflicts and ticks (also UI Automation's).

    /// <summary>The conflict <paramref name="row"/> belongs to on this side (-1 outside any).</summary>
    internal int ConflictOf(int row)
    {
        if (_merge is not { } merge || row < 0 || row >= RowCount
            || merge.RegionContaining(row, Pane) is not { } region || region >= _conflictOfRegion.Length)
        {
            return -1;
        }

        int conflict = _conflictOfRegion[region];
        return conflict >= 0 && SideRange(merge, region).Contains(row) ? conflict : -1;
    }

    /// <summary>Whether <paramref name="row"/> has a line tick box (a line of a conflict).</summary>
    internal bool HasLineBox(int row) => ConflictOf(row) >= 0;

    /// <summary>Whether <paramref name="row"/> has the conflict tick box (its conflict's first line on this side).</summary>
    internal bool HasConflictBox(int row)
    {
        int conflict = ConflictOf(row);
        return conflict >= 0 && _merge is { } merge && ConflictRange(merge, conflict).Start == row;
    }

    internal bool IsLineTicked(int row) => _merge is { } merge && HasLineBox(row) && merge.IsTicked(Side, row);

    /// <summary>The conflict box's state on <paramref name="row"/>'s conflict: true all of the side's lines ticked,
    /// false none (or outside a conflict), null some.</summary>
    internal bool? ConflictBoxState(int row)
    {
        int conflict = ConflictOf(row);
        if (conflict < 0 || _merge is not { } merge)
            return false;
        int lines = ConflictRange(merge, conflict).Count;
        int ticked = TickedCount(merge, conflict);
        return ticked == 0 ? false : ticked >= lines ? true : null;
    }

    /// <summary>A line box (a click, UI Automation's Toggle): its tick flips (ConflictPaneController.toggle).</summary>
    internal void ToggleLine(int row)
    {
        int conflict = ConflictOf(row);
        if (_locked || conflict < 0 || _merge is not { } merge)
            return;
        TickRequested?.Invoke(new ConflictTickRequest(Side, !merge.IsTicked(Side, row), conflict, row));
        TicksChanged();
    }

    /// <summary>The conflict box on <paramref name="row"/>: all of the side's lines of the conflict ticked unticks
    /// them, else ticks them all.</summary>
    internal void ToggleConflict(int row)
    {
        if (_locked || !HasConflictBox(row))
            return;
        TickRequested?.Invoke(new ConflictTickRequest(Side, ConflictBoxState(row) != true, ConflictOf(row), -1));
        TicksChanged();
    }

    /// <summary>Space: the selected conflict lines all ticked, or all unticked when every one of them already is, as one
    /// request. False when no selected row is a conflict line, or ticks are refused.</summary>
    internal bool TickSelection()
    {
        if (_locked || _merge is not { } merge || _selectedCount == 0)
            return false;
        var lines = new List<int>();
        bool allTicked = true;
        for (int row = 0; row < _selected.Length; row++)
        {
            if (!_selected[row] || !HasLineBox(row))
                continue;
            lines.Add(row);
            allTicked &= merge.IsTicked(Side, row);
        }

        if (lines.Count == 0)
            return false;
        TickRequested?.Invoke(new ConflictTickRequest(Side, !allTicked, ConflictOf(lines[0]), lines[0], lines));
        TicksChanged();
        return true;
    }

    /// <summary>Ctrl+C: the selected lines whole, one per line (each followed by a line feed, as the Mac's and the diff
    /// table's copy), onto the clipboard off the UI thread; false when nothing is selected.</summary>
    internal bool Copy()
    {
        if (SelectedText() is not { } text)
            return false;
        _ = ToastHost.CopyAsync(text);
        return true;
    }

    /// <summary>The selected lines as Ctrl+C copies them: the side's own text (not the drawn stand-ins or cut), without
    /// line breaks, joined by line feeds with one at the end; null when nothing is selected.</summary>
    internal string? SelectedText()
    {
        if (_merge is not { } merge || _selectedCount == 0)
            return null;
        IReadOnlyList<string> lines = Side == ThreeWayMerge.Side.A ? merge.ALines : merge.BLines;
        var text = new System.Text.StringBuilder();
        for (int row = 0; row < _selected.Length && row < lines.Count; row++)
        {
            if (!_selected[row])
                continue;
            string line = lines[row];
            int end = line.Length;
            if (end > 0 && line[end - 1] == '\n')
                end--;
            if (end > 0 && line[end - 1] == '\r')
                end--;
            text.Append(line, 0, end).Append('\n');
        }

        return text.Length == 0 ? null : text.ToString();
    }

    /// <summary>Whether <paramref name="row"/> is selected.</summary>
    internal bool IsRowSelected(int row) => row >= 0 && row < _selected.Length && _selected[row];

    /// <summary>Nothing is selected any more.</summary>
    private void ClearSelection()
    {
        _selected = _rows is { } rows ? new bool[rows.Count] : [];
        _selectedCount = 0;
        _anchor = -1;
        _focusRow = -1;
    }

    /// <summary>A left press on a row outside its tick boxes: Shift extends from the anchor, Ctrl adds or drops the row,
    /// else the row alone.</summary>
    private void PressRow(int row, VirtualKeyModifiers modifiers)
    {
        if (row < 0 || row >= _selected.Length)
            return;
        if (modifiers.HasFlag(VirtualKeyModifiers.Shift) && _anchor >= 0)
        {
            SelectRange(_anchor, row);
        }
        else if (modifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            _selected[row] = !_selected[row];
            _selectedCount += _selected[row] ? 1 : -1;
            _anchor = _focusRow = row;
        }
        else
        {
            SelectRange(row, row);
        }

        _canvas.Invalidate();
    }

    /// <summary>Rows <paramref name="from"/> to <paramref name="to"/> alone are selected; the anchor stays at
    /// <paramref name="from"/>.</summary>
    private void SelectRange(int from, int to)
    {
        if (_selected.Length == 0)
            return;
        from = Math.Clamp(from, 0, _selected.Length - 1);
        to = Math.Clamp(to, 0, _selected.Length - 1);
        Array.Clear(_selected);
        for (int row = Math.Min(from, to); row <= Math.Max(from, to); row++)
            _selected[row] = true;
        _selectedCount = Math.Abs(to - from) + 1;
        _anchor = from;
        _focusRow = to;
    }

    /// <summary>Shift+Up / Shift+Down: the range grows or shrinks by a line from its anchor (with none, the top row on
    /// screen alone), and its end comes into view.</summary>
    private void MoveSelection(int direction)
    {
        if (_selected.Length == 0)
            return;
        if (_focusRow < 0 || _selectedCount == 0)
        {
            int first = Math.Max(0, FirstVisibleRow);
            SelectRange(first, first);
        }
        else
        {
            int next = Math.Clamp(_focusRow + direction, 0, _selected.Length - 1);
            SelectRange(_anchor < 0 ? _focusRow : _anchor, next);
        }

        double top = _focusRow * LineHeight;
        if (top < _offset)
            SetOffset(top, _offsetX);
        else if (top + LineHeight > _offset + ViewportHeight)
            SetOffset(top + LineHeight - ViewportHeight, _offsetX);
        _canvas.Invalidate();
    }

    /// <summary>After a tick request (the owner may have ticked the merge in place without showing it again): the
    /// conflict boxes are counted again and the rows redrawn.</summary>
    private void TicksChanged()
    {
        Array.Fill(_tickedCount, -1);
        _canvas.Invalidate();
    }

    /// <summary>The name of <paramref name="row"/> in UI Automation (raw; the peer sanitizes it): "12: " and the line's
    /// drawn text (cut by <see cref="LongLine"/>).</summary>
    internal string NameOf(int row) =>
        _rows is { } rows && row >= 0 && row < rows.Count ? rows.Numbers[row] + ": " + rows.Paints[row].DisplayText : "";

    /// <summary>The top edge of <paramref name="row"/> from the viewport's top (negative above it).</summary>
    internal double TopOfRow(int row) => row * LineHeight - _offset;

    /// <summary>A tick box's rectangle in the viewport (epx): the conflict box with <paramref name="conflictBox"/>, else
    /// the line box; empty when <paramref name="row"/> has none.</summary>
    internal Rect BoxBounds(int row, bool conflictBox)
    {
        if (conflictBox ? !HasConflictBox(row) : !HasLineBox(row))
            return Rect.Empty;
        float lineHeight = (float)LineHeight;
        float size = Math.Min(BoxSize, lineHeight - 4);
        float column = (float)-_offsetX + (conflictBox ? 0 : BoxColumn);
        return new Rect(column + (BoxColumn - size) / 2, TopOfRow(row) + (lineHeight - size) / 2, size, size);
    }

#if HISTQ_QA
    /// <summary>
    /// QA probe: the time (ms) of one draw of <paramref name="row"/> (-1: the longest line's,
    /// <see cref="ConflictPaneRows.LongestRow"/>) as the pane draws it at the top-left, into an offscreen target at the
    /// canvas's DPI: a new renderer (made before the clock starts, so no layout is cached) draws its band, number and
    /// text, and the clock stops once the drawing session is closed (Win2D sends the work then). -1 without such a row.
    /// UI thread.
    /// </summary>
    internal double QaTimeRowDraw(int row = -1)
    {
        if (_rows is not { } rows)
            return -1;
        if (row < 0)
            row = rows.LongestRow;
        if (row < 0 || row >= rows.Count)
            return -1;
        float width = (float)Math.Max(ViewportWidth, 800);
        float dpi = (float)(96 * (XamlRoot?.RasterizationScale ?? 1));
        using var renderer = new DiffLineRenderer(_fontSize);
        using var target = new CanvasRenderTarget(
            CanvasDevice.GetSharedDevice(), width, (float)renderer.Metrics.LineHeight, dpi);
        long started = Stopwatch.GetTimestamp();
        using (CanvasDrawingSession ds = target.CreateDrawingSession())
        {
            ds.Clear(Colors.Transparent);
            DrawRow(ds, renderer, rows, row, 0, width, 0);
        }

        return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }
#endif

    protected override AutomationPeer OnCreateAutomationPeer() => new ConflictPaneAutomationPeer(this);

    /// <summary>Counts each region's conflict index (regions are fixed for a load; only Output ranges move).</summary>
    private void MapConflicts(ThreeWayMerge merge)
    {
        _conflictOfRegion = new int[merge.Regions.Count];
        Array.Fill(_conflictOfRegion, -1);
        IReadOnlyList<int> conflicts = merge.ConflictRegions;
        for (int k = 0; k < conflicts.Count; k++)
        {
            if (conflicts[k] >= 0 && conflicts[k] < _conflictOfRegion.Length)
                _conflictOfRegion[conflicts[k]] = k;
        }

        _mappedConflicts = conflicts;
        _tickedCount = new int[conflicts.Count];
        Array.Fill(_tickedCount, -1);
    }

    private LineRange SideRange(ThreeWayMerge merge, int region) =>
        Side == ThreeWayMerge.Side.A ? merge.Regions[region].A : merge.Regions[region].B;

    private LineRange ConflictRange(ThreeWayMerge merge, int conflict) =>
        SideRange(merge, merge.ConflictRegions[conflict]);

    /// <summary>How many of this side's lines of <paramref name="conflict"/> are ticked, counted once per show.</summary>
    private int TickedCount(ThreeWayMerge merge, int conflict)
    {
        if (conflict >= _tickedCount.Length)
            return 0;
        if (_tickedCount[conflict] >= 0)
            return _tickedCount[conflict];
        LineRange range = ConflictRange(merge, conflict);
        int ticked = 0;
        for (int line = range.Start; line < range.End; line++)
        {
            if (merge.IsTicked(Side, line))
                ticked++;
        }

        _tickedCount[conflict] = ticked;
        return ticked;
    }

    /// <summary>Where the number starts and the text starts, from the row's left edge (sideways offset 0).</summary>
    private static float NumberX => 2 * BoxColumn + NumberInset;

    private double TextX(DiffMetrics m) => NumberX + m.NumberWidth(RowCount) + TextGap;

    /// <summary>The row at <paramref name="y"/> (viewport epx); -1 below the last.</summary>
    private int RowAt(double y)
    {
        if (RowCount == 0 || y < 0 || _offset + y >= ContentHeight)
            return -1;
        return (int)((_offset + y) / LineHeight);
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    /// <summary>The tick box under <paramref name="position"/> (viewport epx): its row and whether it is the conflict
    /// box; row -1 for none.</summary>
    private (int Row, bool ConflictBox) BoxAt(Point position)
    {
        if (RowCount == 0 || position.Y < 0 || _offset + position.Y >= ContentHeight)
            return (-1, false);
        int row = (int)((_offset + position.Y) / LineHeight);
        double x = position.X + _offsetX;
        if (x >= 0 && x < BoxColumn && HasConflictBox(row))
            return (row, true);
        if (x >= BoxColumn && x < 2 * BoxColumn && HasLineBox(row))
            return (row, false);
        return (-1, false);
    }

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(_canvas);
        Point position = point.Position;
        Focus(FocusState.Pointer);
        _pressRow = -1;
        OverlayScrollState bar = ScrollState();
        if (OverlayScrollBar.Contains(bar, position.X, position.Y))
        {
            if (point.Properties.IsLeftButtonPressed)
            {
                switch (OverlayScrollBar.Press(bar, position.Y))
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
        }
        else if (point.Properties.IsLeftButtonPressed || point.PointerDeviceType != PointerDeviceType.Mouse)
        {
            (int row, bool conflictBox) = BoxAt(position);
            _pressRow = row;
            _pressConflictBox = conflictBox;
            if (row < 0 && RowAt(position.Y) is var line and >= 0)
                PressRow(line, e.KeyModifiers);
        }

        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        Point position = e.GetCurrentPoint(_canvas).Position;
        if (_scrollBar.IsDragging)
        {
            ScrollToFraction(_scrollBar.DragFraction(ScrollState(), position.Y));
            e.Handled = true;
            return;
        }

        _scrollBar.SetHover(OverlayScrollBar.Contains(ScrollState(), position.X, position.Y));
        base.OnPointerMoved(e);
    }

    /// <summary>A release on the tick box the press was on ticks it (the box reacts in this frame: the owner updates
    /// the model and Output from <see cref="TickRequested"/>).</summary>
    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        Point position = e.GetCurrentPoint(_canvas).Position;
        if (_scrollBar.IsDragging)
        {
            _scrollBar.EndDrag();
            ReleasePointerCapture(e.Pointer);
            _scrollBar.SetHover(OverlayScrollBar.Contains(ScrollState(), position.X, position.Y));
            e.Handled = true;
            return;
        }

        int pressed = _pressRow;
        bool conflictBox = _pressConflictBox;
        _pressRow = -1;
        if (pressed >= 0 && BoxAt(position) == (pressed, conflictBox))
        {
            if (conflictBox)
                ToggleConflict(pressed);
            else
                ToggleLine(pressed);
            e.Handled = true;
            return;
        }

        base.OnPointerReleased(e);
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        _pressRow = -1;
        if (_scrollBar.IsDragging)
            _scrollBar.EndDrag();
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerExited(PointerRoutedEventArgs e)
    {
        if (!_scrollBar.IsDragging)
            _scrollBar.SetHover(false);
        base.OnPointerExited(e);
    }

    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        PointerPointProperties properties = e.GetCurrentPoint(this).Properties;
        double notches = properties.MouseWheelDelta / 120.0;
        double column = Renderer.Metrics.CharWidth;
        if (properties.IsHorizontalMouseWheel)
            SetOffset(_offset, _offsetX + notches * WheelLines * column * 4);
        else if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift))
            SetOffset(_offset, _offsetX - notches * WheelLines * column * 4);
        else
            ScrollByPixels(-notches * WheelLines * LineHeight);
        e.Handled = true;
    }

    /// <summary>Shift+F10 or the Menu key (no pointer position): <see cref="FileMenuRequested"/>. A right click or a
    /// touch long-press is left as it was (unhandled).</summary>
    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (e.TryGetPosition(this, out _))
            return;
        e.Handled = true;
        FileMenuRequested?.Invoke();
    }

    /// <summary>Up, Down, Page Up, Page Down, Home, End, Left and Right scroll; Shift+Up and Shift+Down move the
    /// selection's end, Ctrl+C copies the selected lines, Space ticks them; any other key goes on to the editor.</summary>
    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        double column = Renderer.Metrics.CharWidth;
        bool shift = e.Key is VirtualKey.Up or VirtualKey.Down && IsDown(VirtualKey.Shift);
        // Ctrl+C is a reserved key: the shortcut table leaves it to the focused control (as the diff table's).
        bool copy = e.Key == VirtualKey.C && IsDown(VirtualKey.Control);
        switch (e.Key)
        {
            case VirtualKey.C when copy:
                if (!Copy())
                {
                    base.OnKeyDown(e);
                    return;
                }

                break;
            case VirtualKey.Space:
                if (!TickSelection())
                {
                    base.OnKeyDown(e);
                    return;
                }

                break;
            case VirtualKey.Up when shift:
                MoveSelection(-1);
                break;
            case VirtualKey.Down when shift:
                MoveSelection(1);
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
                SetOffset(MaxOffset, _offsetX);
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
        _canvas.Invalidate();
    }

    /// <summary>Unloaded or released: stops the thumb's timer, detaches from the CanvasControl (whose device would
    /// otherwise keep this control alive) and disposes the renderer. Idempotent.</summary>
    private void Detach()
    {
        _scrollBar.Detach();
        if (_attached)
        {
            _attached = false;
            _canvas.Draw -= OnDraw;
            _canvas.CreateResources -= OnCreateResources;
        }

        // Its metrics stay what they were; a new renderer is made on the next draw.
        _renderer?.Dispose();
        _renderer = null;
    }

    private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args) =>
        _renderer?.ResetLayouts();

    /// <summary>Moves to (<paramref name="y"/>, <paramref name="x"/>), clamped, and redraws when it changed (or
    /// <paramref name="force"/>); a vertical move raises <see cref="TopLineChanged"/> unless <paramref name="notify"/>
    /// is false (a move <see cref="ScrollSync"/> asked for).</summary>
    private void SetOffset(double y, double x, bool force = false, bool notify = true)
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
        if (scrolled && notify)
            TopLineChanged?.Invoke(this);
    }

    private OverlayScrollState ScrollState() =>
        OverlayScrollState.FromPixels(ViewportWidth, ViewportHeight, ContentHeight, _offset);

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        CanvasDrawingSession ds = args.DrawingSession;
        float width = (float)sender.ActualWidth;
        double height = sender.ActualHeight;
        if (_rows is { Count: > 0 } rows && height > 0)
        {
            DiffLineRenderer renderer = Renderer;
            double lineHeight = renderer.Metrics.LineHeight;
            int first = Math.Min(rows.Count - 1, (int)(_offset / lineHeight));
            int last = first;
            for (int r = first; r < rows.Count; r++)
            {
                double rowTop = r * lineHeight;
                if (rowTop >= _offset + height)
                    break;
                last = r;
                DrawRow(ds, renderer, rows, r, (float)(rowTop - _offset), width, (float)-_offsetX);
            }

            // Kept: the rows on screen and a viewport's worth on either side (a scroll that turns back finds them).
            renderer.EvictOutside(first, last, Math.Max(16, last - first + 1));
        }

        double opacity = _scrollBar.Opacity();
        if (opacity > 0)
            _scrollBar.Draw(ds, ScrollState(), opacity);
    }

    /// <summary>One row at <paramref name="top"/>, scrolled sideways to <paramref name="x0"/>: inside a conflict its
    /// band and edge bar, its tick boxes (the conflict's on its first line), then its number and text
    /// (ConflictLineCellView.draw).</summary>
    private void DrawRow(
        CanvasDrawingSession ds, DiffLineRenderer renderer, ConflictPaneRows rows, int row, float top, float width,
        float x0)
    {
        DiffMetrics m = renderer.Metrics;
        float lineHeight = (float)m.LineHeight;
        int conflict = ConflictOf(row);
        if (IsRowSelected(row))
        {
            // Over the number and the text, as the diff table's selected lines.
            float selected = x0 + 2 * BoxColumn;
            ds.FillRectangle(selected, top, Math.Max(0, width - selected), lineHeight, DiffPalette.Current.Selection);
        }

        if (conflict >= 0 && _merge is { } merge)
        {
            bool ticked = merge.IsTicked(Side, row);
            float band = x0 + 2 * BoxColumn;
            ds.FillRectangle(band, top, Math.Max(0, width - band), lineHeight, ConflictPalette.Fill(Side, ticked));
            ds.FillRectangle(band, top, BarWidth, lineHeight, ConflictPalette.Edge(Side));
            if (ConflictRange(merge, conflict).Start == row)
                DrawBox(ds, x0, top, lineHeight, ConflictBoxState(row));
            DrawBox(ds, x0 + BoxColumn, top, lineHeight, ticked);
        }

        float numberWidth = (float)m.NumberWidth(rows.Count);
        float numberX = x0 + NumberX;
        var cell = new DiffCell(
            0, width, numberX, float.NaN, numberX + numberWidth, numberX + numberWidth + TextGap, 0, false);
        renderer.DrawText(
            ds, DiffLineRenderer.Key(row, 0), rows.Paints[row], rows.Tokens[row], rows.Numbers[row], cell, top,
            lineHeight);
    }

    /// <summary>A tick box centred in the column at <paramref name="column"/>: an outline when off, filled with the
    /// side's colour and a check mark when on, a dash when some lines are (<paramref name="state"/> null); faded while
    /// <see cref="IsLocked"/>.</summary>
    private void DrawBox(CanvasDrawingSession ds, float column, float top, float lineHeight, bool? state)
    {
        float size = Math.Min(BoxSize, lineHeight - 4);
        float x = column + (BoxColumn - size) / 2;
        float y = top + (lineHeight - size) / 2;
        if (state == false)
        {
            ds.DrawRoundedRectangle(x + 0.5f, y + 0.5f, size - 1, size - 1, 3, 3, Faded(DiffPalette.Current.LineNumber), 1);
            return;
        }

        ds.FillRoundedRectangle(x, y, size, size, 3, 3, Faded(ConflictPalette.Edge(Side)));
        Color check = ConflictPalette.Check;
        if (state == true)
        {
            ds.DrawLine(x + size * 0.24f, y + size * 0.52f, x + size * 0.42f, y + size * 0.70f, check, 1.6f);
            ds.DrawLine(x + size * 0.42f, y + size * 0.70f, x + size * 0.76f, y + size * 0.32f, check, 1.6f);
        }
        else
        {
            ds.DrawLine(x + size * 0.26f, y + size / 2, x + size * 0.74f, y + size / 2, check, 1.6f);
        }
    }

    /// <summary><paramref name="color"/> at 40 % while <see cref="IsLocked"/> (a disabled control's look), else as
    /// it is.</summary>
    private Color Faded(Color color) =>
        _locked ? Color.FromArgb((byte)Math.Round(color.A * 0.4), color.R, color.G, color.B) : color;
}

/// <summary>
/// <see cref="ConflictLinePane"/> in UI Automation (the Mac's line cells' labels, "12: text"): a List whose items are
/// the rows on screen, named after their number and drawn text (cut by <see cref="LongLine"/>), position in set = the
/// row index + 1; a conflict line holds its tick boxes as CheckBox children with the Toggle pattern ("Take this line";
/// on the conflict's first line also "Take this conflict", which may be indeterminate), whose Toggle acts as their click.
/// Rows off screen have no peer. Every name goes through <see cref="DisplayText.ForAutomation"/>: a line's text is the
/// repository's, untrusted. The list has the Scroll pattern (vertical only). All read on request.
/// </summary>
internal sealed partial class ConflictPaneAutomationPeer : FrameworkElementAutomationPeer, IScrollProvider
{
    private readonly ConflictLinePane _pane;

    /// <summary>The visible rows' peers, kept while their row stays on screen so UI Automation sees the same element.</summary>
    private readonly Dictionary<int, ConflictRowAutomationPeer> _rowPeers = [];

    private readonly List<int> _gone = [];

    public ConflictPaneAutomationPeer(ConflictLinePane owner)
        : base(owner) => _pane = owner;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

    protected override string GetClassNameCore() => nameof(ConflictLinePane);

    protected override bool IsControlElementCore() => true;

    protected override string GetNameCore() => DisplayText.ForAutomation(base.GetNameCore());

    public bool HorizontallyScrollable => false;

    public double HorizontalScrollPercent => ScrollPatternIdentifiers.NoScroll;

    public double HorizontalViewSize => 100;

    public bool VerticallyScrollable => _pane.CanScroll;

    public double VerticalScrollPercent => _pane.CanScroll ? _pane.ScrollFraction * 100 : ScrollPatternIdentifiers.NoScroll;

    public double VerticalViewSize => _pane.CanScroll ? _pane.ViewFraction * 100 : 100;

    /// <summary>Scrolls by a line or a page; an undefined amount throws <see cref="ArgumentException"/>.</summary>
    public void Scroll(ScrollAmount horizontalAmount, ScrollAmount verticalAmount)
    {
        if (!Enum.IsDefined(horizontalAmount))
            throw new ArgumentException("Undefined scroll amount.", nameof(horizontalAmount));
        if (!Enum.IsDefined(verticalAmount))
            throw new ArgumentException("Undefined scroll amount.", nameof(verticalAmount));
        if (horizontalAmount != ScrollAmount.NoAmount)
            throw new InvalidOperationException("The pane does not scroll horizontally through UI Automation.");

        switch (verticalAmount)
        {
            case ScrollAmount.LargeDecrement:
                _pane.ScrollByPage(-1);
                break;
            case ScrollAmount.LargeIncrement:
                _pane.ScrollByPage(1);
                break;
            case ScrollAmount.SmallDecrement:
                _pane.ScrollByPixels(-_pane.LineHeight);
                break;
            case ScrollAmount.SmallIncrement:
                _pane.ScrollByPixels(_pane.LineHeight);
                break;
        }
    }

    /// <summary>Sets the vertical position in percent (0 = the top, 100 = the last row at the bottom).</summary>
    public void SetScrollPercent(double horizontalPercent, double verticalPercent)
    {
        if (horizontalPercent != ScrollPatternIdentifiers.NoScroll)
            throw new InvalidOperationException("The pane does not scroll horizontally through UI Automation.");
        if (verticalPercent == ScrollPatternIdentifiers.NoScroll)
            return;
        if (verticalPercent is not (>= 0 and <= 100))
            throw new ArgumentOutOfRangeException(nameof(verticalPercent), verticalPercent, "must be 0 to 100");
        _pane.ScrollToFraction(verticalPercent / 100);
    }

    protected override object GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.Scroll ? this : base.GetPatternCore(patternInterface);

    protected override IList<AutomationPeer> GetChildrenCore()
    {
        int first = _pane.FirstVisibleRow;
        int last = _pane.LastVisibleRow;
        foreach (int row in _rowPeers.Keys)
        {
            if (row < first || row > last)
                _gone.Add(row);
        }

        foreach (int row in _gone)
            _rowPeers.Remove(row);
        _gone.Clear();

        var children = new List<AutomationPeer>();
        if (first < 0)
            return children;
        for (int row = first; row <= last; row++)
        {
            if (!_rowPeers.TryGetValue(row, out ConflictRowAutomationPeer? peer))
            {
                peer = new ConflictRowAutomationPeer(this, _pane, row);
                _rowPeers[row] = peer;
            }

            children.Add(peer);
        }

        return children;
    }
}

/// <summary>One visible row of pane A or B in UI Automation: a ListItem named "12: text", with its bounds on screen;
/// a conflict line holds its tick boxes.</summary>
internal sealed partial class ConflictRowAutomationPeer : AutomationPeer
{
    private readonly ConflictPaneAutomationPeer _list;
    private readonly ConflictLinePane _pane;
    private ConflictTickAutomationPeer? _conflictBox;
    private ConflictTickAutomationPeer? _lineBox;

    public ConflictRowAutomationPeer(ConflictPaneAutomationPeer list, ConflictLinePane pane, int row)
    {
        _list = list;
        _pane = pane;
        Row = row;
        SetParent(list);
    }

    /// <summary>The row index in the pane (the side's 0-based line), 0 = the top row.</summary>
    public int Row { get; }

    internal ConflictLinePane Pane => _pane;

    /// <summary>"A" or "B", in automation ids.</summary>
    internal string SideId => _pane.Side == ThreeWayMerge.Side.A ? "A" : "B";

    protected override string GetNameCore() => DisplayText.ForAutomation(_pane.NameOf(Row));

    protected override string GetItemStatusCore() => _pane.HasLineBox(Row) ? "conflict" : "";

    protected override string GetAutomationIdCore() =>
        "ConflictRow" + SideId + Row.ToString(CultureInfo.InvariantCulture);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

    protected override string GetClassNameCore() => "ConflictRow";

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;

    protected override bool IsKeyboardFocusableCore() => false;

    protected override bool IsOffscreenCore() => Row < _pane.FirstVisibleRow || Row > _pane.LastVisibleRow;

    protected override int GetPositionInSetCore() => Row + 1;

    protected override int GetSizeOfSetCore() => _pane.RowCount;

    /// <summary>The conflict box (its conflict's first line only), then the line box (a conflict line).</summary>
    protected override IList<AutomationPeer> GetChildrenCore()
    {
        var children = new List<AutomationPeer>(2);
        if (_pane.HasConflictBox(Row))
            children.Add(_conflictBox ??= new ConflictTickAutomationPeer(this, conflictBox: true));
        if (_pane.HasLineBox(Row))
            children.Add(_lineBox ??= new ConflictTickAutomationPeer(this, conflictBox: false));
        return children;
    }

    protected override Rect GetBoundingRectangleCore()
    {
        double top = Math.Max(0, _pane.TopOfRow(Row));
        double bottom = Math.Min(_pane.ViewportHeight, _pane.TopOfRow(Row) + _pane.LineHeight);
        return bottom <= top ? default : ToScreen(new Rect(0, top, _pane.ViewportWidth, bottom - top));
    }

    /// <summary><paramref name="rect"/> (pane epx, viewport coordinates) in the list's units, scaled from the pane's
    /// epx; empty when the list has no size.</summary>
    internal Rect ToScreen(Rect rect)
    {
        Rect list = _list.GetBoundingRectangle();
        if (_pane.ActualWidth <= 0 || list.Width <= 0 || rect.IsEmpty)
            return default;
        double scale = list.Width / _pane.ActualWidth;
        return new Rect(list.X + rect.X * scale, list.Y + rect.Y * scale, rect.Width * scale, rect.Height * scale);
    }
}

/// <summary>A tick box in UI Automation: a CheckBox ("Take this line", or "Take this conflict" for the side's whole part
/// of a conflict) with the Toggle pattern, whose Toggle acts as its click.</summary>
internal sealed partial class ConflictTickAutomationPeer : AutomationPeer, IToggleProvider
{
    private readonly ConflictRowAutomationPeer _row;
    private readonly bool _conflictBox;

    public ConflictTickAutomationPeer(ConflictRowAutomationPeer row, bool conflictBox)
    {
        _row = row;
        _conflictBox = conflictBox;
        SetParent(row);
    }

    public ToggleState ToggleState
    {
        get
        {
            ConflictLinePane pane = _row.Pane;
            if (!_conflictBox)
                return pane.IsLineTicked(_row.Row) ? ToggleState.On : ToggleState.Off;
            return pane.ConflictBoxState(_row.Row) switch
            {
                true => ToggleState.On,
                false => ToggleState.Off,
                null => ToggleState.Indeterminate,
            };
        }
    }

    public void Toggle()
    {
        if (_conflictBox)
            _row.Pane.ToggleConflict(_row.Row);
        else
            _row.Pane.ToggleLine(_row.Row);
    }

    protected override object GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.Toggle ? this : base.GetPatternCore(patternInterface);

    protected override string GetNameCore() => _conflictBox ? "Take this conflict" : "Take this line";

    protected override string GetAutomationIdCore() =>
        (_conflictBox ? "ConflictTick" : "ConflictLineTick") + _row.SideId
        + _row.Row.ToString(CultureInfo.InvariantCulture);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.CheckBox;

    protected override string GetClassNameCore() => _conflictBox ? "ConflictTick" : "ConflictLineTick";

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;

    protected override bool IsKeyboardFocusableCore() => false;

    protected override bool IsOffscreenCore() => _row.Pane.BoxBounds(_row.Row, _conflictBox).IsEmpty
        || _row.Row < _row.Pane.FirstVisibleRow || _row.Row > _row.Pane.LastVisibleRow;

    protected override Rect GetBoundingRectangleCore() => _row.ToScreen(_row.Pane.BoxBounds(_row.Row, _conflictBox));
}
