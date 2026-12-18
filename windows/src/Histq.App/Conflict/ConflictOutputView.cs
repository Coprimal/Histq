// The conflict editor's Output: the merged file, read-only, drawn by Win2D as panes A and B are (one fixed row per line,
// never wrapped, a long line cut by LongLine and scrolled sideways), with a line ruler and each line's band: unresolved
// conflicts magenta (their base text), lines taken from A blue and from B gold, edited regions grey. A tick only
// rebuilds the rows it changed and redraws: no text is laid out again. A region is edited in an inline box (double-click
// a row, Enter on the focused row, or the pencil at the row's left) whose text becomes the region's manual text in
// ThreeWayMerge, so what is saved is what shows. Ported from ConflictOutputView.swift at d4011a0 (11-444: what Output
// shows, the tints, ConflictLineRuler).
//
// Windows differences (fallback C, 2026-12-04): the Mac Output is an NSTextView typed into anywhere; a RichEditBox here
// laid the whole text out again on any edit that moved the lines below it (about 300 ms on 25,000 lines), so Output is
// drawn rows and an edit is per region, in a TextBox over that region's rows (the rows below move by a redraw). A line
// break typed in the box is the file's (ThreeWayMerge.LineBreak; the Mac writes LF); ticks and region edits have an undo
// history of their own (the Mac Output has none). An AI Apply and Undo AI (M9 phase 10) come in as a merge the session
// made (ApplyMerge): one undo step, shown and handed back as a region edit is.
using System.Globalization;
using Histq.App.Diff;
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
using Windows.UI.Core;

namespace Histq.App.Conflict;

/// <summary>
/// Output of the conflict editor (ConflictOutputView.swift at d4011a0): the merge's Output in a viewport-sized Win2D
/// canvas that draws only the rows on screen, as <see cref="ConflictLinePane"/> does (the same row height, text formats
/// and renderer, so a scroll offset is a line in both), with its own scroll bar. Each row: the pencil column, then the
/// band of its region (<see cref="Tint"/>) with its edge bar under the line number and the text, plain, never wrapped, a
/// line over <see cref="LongLine.Cap"/> drawn cut with the dim mark. An empty conflict or edited region is a thin line
/// between the rows around it. Everything scrolls sideways but the edit box.
/// <para>
/// A tick (<see cref="Show"/>): the rows of the lines that changed are rebuilt (<see cref="ConflictOutputRows.Update"/>)
/// and the canvas invalidated; the view keeps its own copy of the merge for its undo history.
/// </para>
/// <para>
/// Region edits (UTF-8 files only, <see cref="IsEditable"/>): a double-click on a row, Enter (or F2) on the focused row,
/// or a click on the pencil at a row's left (always shown on a conflict's or an edited region's first row, else on the
/// row under the pointer or focused) opens a TextBox over that region's rows, as many rows high as its text has lines
/// (the rows below move down by a redraw), prefilled with the region's text (<see cref="RegionEdit"/>).
/// Ctrl+Enter or the box losing the focus applies it (<see cref="ThreeWayMerge.SetManualText"/>, raised in
/// <see cref="MergeChanged"/>); Esc cancels. A double-click within a few pixels of an empty region's line opens that
/// region. A region over <see cref="RegionEdit.MaxLines"/> lines or <see cref="RegionEdit.MaxUnits"/>
/// units does not open.
/// </para>
/// <para>
/// Undo: the view keeps the merges it showed (at most <see cref="UndoLimit"/>): every tick and every applied region
/// edit is one step. Ctrl+Z (or <see cref="Undo"/>) shows the merge before it, Ctrl+Y / Ctrl+Shift+Z (or
/// <see cref="Redo"/>) goes forward again; each raises <see cref="MergeChanged"/>. <see cref="Load"/> clears the
/// history. Up and Down move the focused row; wheel, Page Up, Page Down, Home and End scroll; Shift+wheel, a horizontal
/// wheel, Left and Right scroll sideways. UI thread.
/// </para>
/// </summary>
internal sealed partial class ConflictOutputView : UserControl, IConflictScrollView
{
    /// <summary>The code font (DiffLineRenderer's).</summary>
    private const string CodeFont = "Consolas";

    /// <summary>Undo steps kept (each a merge sharing its lines with the others).</summary>
    private const int UndoLimit = 50;

    private const double WheelLines = 3;

    private const double ContentTrailing = 24;

    /// <summary>The pencil's column (the panes' tick box column).</summary>
    private const float PencilColumn = 20;

    /// <summary>The band's edge bar (ConflictLayout.barWidth).</summary>
    private const float BarWidth = 3;

    private const float NumberInset = 4;
    private const float TextGap = 10;

    /// <summary>The edit box's inner padding and border, sideways (its text starts at the rows' text column).</summary>
    private const double BoxPadding = 4;
    private const double BoxBorder = 1;

    /// <summary>How close (epx) to an empty region's line a double-click opens that region.</summary>
    private const double EmptyRegionReach = 4;

    private static readonly Lazy<uint> DoubleClickMs = new(() => new Windows.UI.ViewManagement.UISettings().DoubleClickTime);

    private readonly CanvasControl _canvas;
    private readonly Canvas _overlay;
    private readonly RectangleGeometry _overlayClip = new();
    private readonly OverlayScrollBar _scrollBar;

    private readonly List<ThreeWayMerge> _undo = [];
    private readonly List<ThreeWayMerge> _redo = [];

    private DiffLineRenderer? _renderer;
    private double _fontSize;
    private bool _attached;
    private bool _released;
    private bool _editable = true;
    private bool _locked;

    /// <summary>The merge the rows show: the view's own copy, never changed (a change is a new copy).</summary>
    private ThreeWayMerge? _shown;

    private ConflictOutputRows? _rows;

    /// <summary>The vertical offset (epx into the displayed rows: the edit box's rows included) and the sideways one.</summary>
    private double _offset;
    private double _offsetX;

    /// <summary>The focused row (Enter opens its region), the row under the pointer (its pencil shows); -1: none.</summary>
    private int _focusRow = -1;
    private int _hoverRow = -1;

    /// <summary>A left press on a pencil: its region (-1: none). The last left press, for a double-click.</summary>
    private int _pressPencil = -1;
    private long _lastPressTime = long.MinValue / 2;
    private Point _lastPressAt;

    private TextBox? _box;

    /// <summary>The open edit box's region and text, null while none is open.</summary>
    private EditState? _edit;

#if HISTQ_QA
    private string _qaPath = "none";
    private int _qaLines;
#endif

    /// <param name="fontSize">The code font size (codeFontSize).</param>
    internal ConflictOutputView(double fontSize)
    {
        _fontSize = Math.Clamp(double.IsFinite(fontSize) ? fontSize : 12, 8, 32);
        IsTabStop = true;
        _canvas = new CanvasControl();
        _canvas.SizeChanged += (_, _) =>
        {
            _overlayClip.Rect = new Rect(0, 0, Math.Max(0, _canvas.ActualWidth), Math.Max(0, _canvas.ActualHeight));
            SetOffset(_offset, _offsetX);
            PlaceBox();
        };
        _overlay = new Canvas { Clip = _overlayClip };
        _scrollBar = new OverlayScrollBar(DispatcherQueue, _canvas.Invalidate);
        Attach();

        // A background, even transparent, makes the whole area hit-testable.
        var root = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        root.Children.Add(_canvas);
        root.Children.Add(_overlay);
        Content = root;
        // The box is made (collapsed) with the view, so it is in the tree and loaded before the first open focuses it.
        Box();
        AutomationProperties.SetName(this, "Output");
        ContextRequested += OnContextRequested;

        GotFocus += (_, _) => _canvas.Invalidate();
        LostFocus += (_, _) => _canvas.Invalidate();
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) =>
        {
            // A quick remove and add can deliver this Unloaded after the new Loaded: the canvas stays as it is.
            if (!IsLoaded)
                Detach();
        };
    }

    /// <summary>The view changed the merge itself (a region edit applied, Undo, Redo): the owner takes <c>merge</c> (a
    /// copy the view does not keep) as its merge and shows it in panes A and B and <see cref="ScrollSync.Merge"/>;
    /// Output already shows it (a <see cref="Show"/> of it again changes nothing). UI thread.</summary>
    internal event Action<ThreeWayMerge>? MergeChanged;

    /// <summary>Shift+F10 or the Menu key in Output's rows (not in the open edit box, which keeps its own text menu):
    /// the owner opens the conflicted file's row menu, as the diff's lines do with no line selected. UI thread.</summary>
    internal event Action? FileMenuRequested;

    /// <inheritdoc/>
    public event Action<IConflictScrollView>? TopLineChanged;

    /// <summary>False for a file that is not UTF-8 (an edit would save the U+FFFD display text over its bytes): no
    /// edit box opens, only ticks change Output. Turning it off closes an open box unapplied.</summary>
    internal bool IsEditable
    {
        get => _editable;
        set
        {
            if (value == _editable)
                return;
            _editable = value;
            if (!value)
                CloseEdit(apply: false);
            _canvas.Invalidate();
        }
    }

    /// <summary>A conflict write runs (conflictBusy, as the Mac's disabled editor while it runs): no edit box opens,
    /// Undo and Redo do nothing, and an open box closes unapplied (the owner applies it before it starts a write, and
    /// refuses any change of the merge meanwhile). Off again once the write ends.</summary>
    internal bool IsLocked
    {
        get => _locked;
        set
        {
            if (value == _locked)
                return;
            _locked = value;
            if (_released)
                return;
            if (value)
                CloseEdit(apply: false);
            _canvas.Invalidate();
        }
    }

    internal bool CanUndo => _undo.Count > 0;

    internal bool CanRedo => _redo.Count > 0;

    /// <summary>The code font size (codeFontSize); a change keeps the top line.</summary>
    internal double CodeFontSize
    {
        get => _fontSize;
        set
        {
            if (!double.IsFinite(value) || Math.Clamp(value, 8, 32) == _fontSize)
                return;
            double top = TopLine;
            _fontSize = Math.Clamp(value, 8, 32);
            _renderer?.Dispose();
            _renderer = null;
            if (_box is not null)
                _box.FontSize = _fontSize;
            SetOffset(DisplayOfLine(top) * LineHeight, _offsetX, force: true, notify: false);
            PlaceBox();
        }
    }

    public int RowCount => _rows?.Count ?? 0;

    internal double LineHeight => Renderer.Metrics.LineHeight;

    internal double ViewportHeight => Math.Max(0, _canvas.ActualHeight);

    internal double ViewportWidth => Math.Max(0, _canvas.ActualWidth);

    /// <inheritdoc/>
    public double TopLine => LineOfDisplay(_offset / LineHeight);

    /// <summary>The top line on screen (maybe partly), -1 without rows.</summary>
    internal int FirstVisibleRow => RowCount == 0 ? -1 : VisibleRows().First;

    /// <summary>The bottom line on screen (maybe partly), -1 without rows.</summary>
    internal int LastVisibleRow => RowCount == 0 ? -1 : VisibleRows().Last;

    internal bool CanScroll => MaxOffset > 0;

    internal double ScrollFraction => MaxOffset > 0 ? Math.Clamp(_offset / MaxOffset, 0, 1) : 0;

    internal double ViewFraction => ContentHeight > 0 ? Math.Clamp(ViewportHeight / ContentHeight, 0, 1) : 1;

    /// <summary>The rows shown, as display rows: an open box's rows replace its region's.</summary>
    private int DisplayRowCount => RowCount + (_edit is { } edit ? edit.BoxLines - edit.Rows.Count : 0);

    private double ContentHeight => DisplayRowCount * LineHeight;

    private double MaxOffset => Math.Max(0, ContentHeight - ViewportHeight);

    private double MaxOffsetX => _rows is not { } rows
        ? 0
        : Math.Max(0, TextX(Renderer.Metrics) + rows.Columns * Renderer.Metrics.CharWidth + ContentTrailing - ViewportWidth);

    private DiffLineRenderer Renderer => _renderer ??= new DiffLineRenderer(_fontSize);

    /// <summary>Output's rows made from <paramref name="merge"/> (any thread: the merge must not change meanwhile).</summary>
    internal static ConflictOutputRows Prepare(ThreeWayMerge merge, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(merge);
        return ConflictOutputRows.Build(merge.OutputLines, ct);
    }

    /// <summary>
    /// A load (a file opened or read again): shows <paramref name="merge"/> at the top, the undo history cleared and an
    /// open box closed unapplied. <paramref name="prepared"/> is <see cref="Prepare"/> of the same merge (made off the UI
    /// thread; the view then owns it); when null or not that merge's rows they are made here. The view keeps its own
    /// copy of the merge.
    /// </summary>
    internal void Load(ThreeWayMerge merge, ConflictOutputRows? prepared = null)
    {
        ArgumentNullException.ThrowIfNull(merge);
        if (_released)
            return;
        CloseEdit(apply: false);
        _undo.Clear();
        _redo.Clear();
        _shown = merge.Clone();
        _rows = prepared is not null && prepared.Matches(_shown.OutputLines) ? prepared : Prepare(_shown);
        _focusRow = -1;
        _hoverRow = -1;
        _pressPencil = -1;
        _renderer?.ResetLayouts();
        SetOffset(0, 0, force: true);
    }

    /// <summary>
    /// Shows <paramref name="merge"/>, a change of the shown one (a tick, Reset, a pick of the owner's): only the rows
    /// whose lines changed are rebuilt, then the canvas redraws; the change is an undo step. The view keeps its own
    /// copy, so the owner may change its merge in place afterwards. Call <see cref="FlushEdits"/> before changing the
    /// owner's merge: a box still open here is closed unapplied. Before any <see cref="Load"/>: a load.
    /// </summary>
    internal void Show(ThreeWayMerge merge)
    {
        ArgumentNullException.ThrowIfNull(merge);
        if (_released)
            return;
        if (_shown is not { } shown)
        {
            Load(merge);
            return;
        }

        CloseEdit(apply: false);
        if (!Display(shown, merge.Clone()))
            return;
        PushUndo(shown);
        _redo.Clear();
    }

    /// <summary>
    /// An AI Apply or Undo AI (M9 phase 10; RepoTabSession.ApplyAIResolutions): <paramref name="merge"/>, the shown merge
    /// with some regions' manual text set (or the one before the last AI Apply), shown as a region edit is: only the rows
    /// of the regions that changed are rebuilt (their control and bidi characters drawn as stand-ins, as every row's),
    /// one undo step, and a copy raised in <see cref="MergeChanged"/> for the owner to take. An open box is closed
    /// unapplied (the owner applies it first, <see cref="FlushEdits"/>). False (nothing changes) once released, while a
    /// write runs (<see cref="IsLocked"/>) or before any <see cref="Load"/>.
    /// </summary>
    internal bool ApplyMerge(ThreeWayMerge merge)
    {
        ArgumentNullException.ThrowIfNull(merge);
        if (_released || _locked || _shown is not { } shown)
            return false;
        CloseEdit(apply: false);
        ThreeWayMerge next = merge.Clone();
        // The same text again changes no row, but the region may have turned edited (its band): still one undo step,
        // redrawn and handed back, so the owner takes it as the AI's step.
        if (!Display(shown, next))
            _canvas.Invalidate();
        PushUndo(shown);
        _redo.Clear();
        MergeChanged?.Invoke(next.Clone());
        return true;
    }

    /// <summary>An open edit box is applied now (the owner is about to change the merge, or to save it).</summary>
    internal void FlushEdits() => CloseEdit(apply: true);

    /// <summary>Ctrl+Z: the merge before the last tick or region edit (an open box is applied first).</summary>
    internal void Undo() => Step(_undo, _redo);

    /// <summary>Ctrl+Y, Ctrl+Shift+Z: the last undone step again.</summary>
    internal void Redo() => Step(_redo, _undo);

    /// <summary>
    /// Opens the edit box over region <paramref name="region"/>'s rows, prefilled with its text, the focus in it; false
    /// (nothing opens) when Output is not editable, nothing is shown, the region does not exist or is too large
    /// (<see cref="RegionEdit.CanOpen"/>). A box open on another region is applied first.
    /// </summary>
    internal bool OpenEdit(int region)
    {
        if (_released || !_editable || _locked || _shown is not { } shown || region < 0 || region >= shown.Regions.Count)
            return false;
        if (_edit is { } open)
        {
            if (open.Region == region)
                return true;
            CloseEdit(apply: true);
            shown = _shown!;
        }

        if (!RegionEdit.CanOpen(shown, region))
            return false;
        double top = TopLine;
        RegionEditText text = RegionEdit.Open(shown, region);
        TextBox box = Box();
        _edit = new EditState(shown, text, shown.Regions[region].Output) { BoxLines = Math.Max(1, text.Shown.Count) };
        box.Text = text.Text;
        box.SelectionStart = text.Text.Length;
        box.Visibility = Visibility.Visible;
        // The rows above stay where they are; the box's region shows at least its first line.
        SetOffset(DisplayOfLine(top) * LineHeight, _offsetX, force: true, notify: false);
        ScrollDisplayRowIntoView(_edit.Rows.Start, _edit.BoxLines);
        PlaceBox();
        EditState opened = _edit;
        if (!box.Focus(FocusState.Programmatic))
        {
            // Not focusable yet (just shown): once laid out.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (ReferenceEquals(_edit, opened))
                    box.Focus(FocusState.Programmatic);
            });
        }

        return true;
    }

    /// <summary>The view is dropped (the editor closed): no draw or event any more, an open box closed unapplied; the
    /// Win2D canvas leaves the tree. UI thread, outside a layout pass.</summary>
    internal void Release()
    {
        // Released first: closing the box then neither applies it nor moves the focus.
        _released = true;
        CloseEdit(apply: false);
        Detach();
        _shown = null;
        _rows = null;
        _undo.Clear();
        _redo.Clear();
        _canvas.RemoveFromVisualTree();
    }

    /// <inheritdoc/>
    public double ScrollToLine(double line)
    {
        if (double.IsFinite(line))
            SetOffset(DisplayOfLine(Math.Max(0, line)) * LineHeight, _offsetX, notify: false);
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

    /// <summary>The name of row <paramref name="row"/> in UI Automation (raw; the peer sanitizes it): "12: " and the
    /// line's drawn text (cut by <see cref="LongLine"/>), and " (edited)" or " (unresolved)" for such a region's
    /// line.</summary>
    internal string NameOf(int row)
    {
        if (_rows is not { } rows || row < 0 || row >= rows.Count)
            return "";
        string name = rows.NumberOf(row) + ": " + rows[row].Paint.DisplayText;
        if (_shown is { } merge && merge.RegionContaining(row, ThreeWayMerge.Pane.Output) is { } region)
        {
            MergeRegion r = merge.Regions[region];
            if (r.IsManual)
                name += " (edited)";
            else if (r.Kind == MergeRegionKind.Conflict && r.IsUnresolved)
                name += " (unresolved)";
        }

        return name;
    }

    /// <summary>The top edge of row <paramref name="row"/> from the viewport's top (negative above it).</summary>
    internal double TopOfRow(int row) => DisplayOfLine(row) * LineHeight - _offset;

    /// <summary>The open edit box (UI Automation's child), null while none is open.</summary>
    internal TextBox? OpenBox => _edit is not null ? _box : null;

    protected override AutomationPeer OnCreateAutomationPeer() => new ConflictOutputAutomationPeer(this);

    // MARK: Rows

    /// <summary>
    /// The rows show <paramref name="next"/> where they show <paramref name="shown"/>, which becomes the shown merge:
    /// the rows of the lines that changed are rebuilt (<see cref="ConflictOutputRows.Update"/>), the layouts of rows
    /// that moved dropped, the offset clamped to the new extent and the canvas invalidated. Returns whether any region
    /// changed.
    /// </summary>
    private bool Display(ThreeWayMerge shown, ThreeWayMerge next)
    {
        _shown = next;
        if (_rows is not { } rows)
        {
            _rows = Prepare(next);
            AfterRowsChanged();
            return true;
        }

        ConflictOutputSplice? splice = rows.Update(shown, next);
#if HISTQ_QA
        _qaPath = splice?.Path ?? "none";
        _qaLines = splice is { } done ? done.NewEnd - done.First : 0;
#endif
        if (splice is null)
            return false;
        if (_focusRow >= rows.Count)
            _focusRow = rows.Count - 1;
        AfterRowsChanged();
        return true;
    }

    /// <summary>After the rows changed: the layout cache is keyed by row index (rows may have moved), the offset is
    /// clamped to the new extent and the canvas redraws.</summary>
    private void AfterRowsChanged()
    {
        _renderer?.ResetLayouts();
        SetOffset(_offset, _offsetX, force: true);
    }

    private void PushUndo(ThreeWayMerge merge)
    {
        if (_undo.Count == UndoLimit)
            _undo.RemoveAt(0);
        _undo.Add(merge);
    }

    /// <summary>Shows the last merge of <paramref name="from"/> and keeps the shown one in <paramref name="to"/>.</summary>
    private void Step(List<ThreeWayMerge> from, List<ThreeWayMerge> to)
    {
        if (_locked)
            return;
        CloseEdit(apply: true);
        if (from.Count == 0 || _shown is not { } shown || _released)
            return;
        ThreeWayMerge target = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(shown);
        Display(shown, target);
        MergeChanged?.Invoke(target.Clone());
    }

    // MARK: Region edits

    /// <summary>
    /// Closes the open box (none: nothing): its state goes first, so the focus leaving it raises nothing; the focus
    /// comes back to the rows when the box had it; the top line stays. With <paramref name="apply"/> its text becomes
    /// the region's (<see cref="ApplyBoxText"/>), unless the merge changed since it opened.
    /// </summary>
    private void CloseEdit(bool apply)
    {
        if (_edit is not { } edit || _box is not { } box)
            return;
        double top = TopLine;
        _edit = null;
        string text = box.Text;
        bool focused = box.FocusState != FocusState.Unfocused;
        if (focused && !_released)
            Focus(FocusState.Programmatic);
        box.Visibility = Visibility.Collapsed;
        if (!_released)
            SetOffset(DisplayOfLine(top) * LineHeight, _offsetX, force: true, notify: false);
        if (apply && _editable && !_locked && !_released && ReferenceEquals(edit.Merge, _shown))
            ApplyBoxText(edit.Text, text);
    }

    /// <summary>
    /// The box's Apply (and the probe's <c>edit@</c> step): <paramref name="boxText"/> mapped onto the region
    /// <paramref name="opened"/> was opened on (<see cref="RegionEdit.Applied"/>) becomes its manual text in a
    /// copy of the shown merge, which the rows then show; one undo step, raised in <see cref="MergeChanged"/>. False
    /// (nothing changes) when the text is the one the box opened with, or nothing is shown. Typing in the box touches
    /// neither the merge nor the rows (only the box's height follows its lines); on Apply, when the edit left Output
    /// outside its region as it was (<see cref="ThreeWayMerge.MatchesOutput"/>, the Mac's typed-edit check of 1b35df3),
    /// only that region's rows are rebuilt, else every line is compared.
    /// </summary>
    private bool ApplyBoxText(RegionEditText opened, string boxText)
    {
        if (_shown is not { } shown || opened.Region >= shown.Regions.Count
            || RegionEdit.Applied(opened, boxText) is not { } text)
        {
            return false;
        }

        ThreeWayMerge next = shown.Clone();
        next.SetManualText(text, opened.Region);
        Display(shown, next);
        PushUndo(shown);
        _redo.Clear();
        MergeChanged?.Invoke(next.Clone());
        return true;
    }

    /// <summary>The edit box, made once: a plain multi-line TextBox in the code font, no wrap.</summary>
    private TextBox Box()
    {
        if (_box is { } made)
            return made;
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            IsSpellCheckEnabled = false,
            IsTextPredictionEnabled = false,
            FontFamily = new FontFamily(CodeFont),
            FontSize = _fontSize,
            Padding = new Thickness(BoxPadding, 0, BoxPadding, 0),
            BorderThickness = new Thickness(BoxBorder),
            MinHeight = 0,
            MinWidth = 0,
            Visibility = Visibility.Collapsed,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Hidden);
        AutomationProperties.SetName(box, "Edit this part of Output (Ctrl+Enter applies, Esc cancels)");
        box.TextChanged += (_, _) => OnBoxChanged();
        box.SelectionChanged += (_, _) =>
        {
            if (_edit is { } edit)
                ScrollCaretIntoView(edit);
        };
        box.PreviewKeyDown += OnBoxPreviewKeyDown;
        box.LostFocus += OnBoxLostFocus;
        _overlay.Children.Add(box);
        _box = box;
        return box;
    }

    /// <summary>The box's lines changed: as many rows high as its text has lines, the rows below moved by a redraw.</summary>
    private void OnBoxChanged()
    {
        if (_edit is not { } edit || _box is not { } box)
            return;
        string text = box.Text;
        int lines = 1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                lines++;
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
            }
            else if (text[i] == '\n')
            {
                lines++;
            }
        }

        if (lines != edit.BoxLines)
        {
            edit.BoxLines = lines;
            SetOffset(_offset, _offsetX, force: true, notify: false);
            PlaceBox();
        }

        ScrollCaretIntoView(edit);
    }

    /// <summary>Ctrl+Enter applies, Esc cancels (neither reaches the editor, whose Esc would close it).</summary>
    private void OnBoxPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_edit is null)
            return;
        if (e.Key == VirtualKey.Escape)
        {
            CloseEdit(apply: false);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Enter && IsDown(VirtualKey.Control))
        {
            CloseEdit(apply: true);
            e.Handled = true;
        }
    }

    /// <summary>The box lost the focus: applied once the focus has settled elsewhere (not its own menu, not back in
    /// it). Only the box that lost it: a box closed or reopened meanwhile is not applied.</summary>
    private void OnBoxLostFocus(object sender, RoutedEventArgs e)
    {
        if (_edit is not { } edit)
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_edit, edit) || _box is not { } box || _released)
                return;
            if (box.FocusState != FocusState.Unfocused || box.ContextFlyout is { IsOpen: true }
                || box.SelectionFlyout is { IsOpen: true })
            {
                return;
            }

            CloseEdit(apply: true);
        });
    }

    /// <summary>The box over its region's rows: at the rows' text column (it does not scroll sideways), as many rows
    /// high as its text has lines.</summary>
    private void PlaceBox()
    {
        if (_box is not { } box || _edit is not { } edit)
            return;
        double pitch = LineHeight;
        double left = Math.Max(0, TextX(Renderer.Metrics) - BoxPadding - BoxBorder);
        Canvas.SetLeft(box, left);
        Canvas.SetTop(box, edit.Rows.Start * pitch - _offset);
        box.Width = Math.Max(48, ViewportWidth - left - OverlayScrollBar.ZoneWidth);
        box.Height = edit.BoxLines * pitch + 2 * BoxBorder;
    }

    /// <summary>The caret's line (counted by the box's breaks) kept on screen.</summary>
    private void ScrollCaretIntoView(EditState edit)
    {
        if (_box is not { } box)
            return;
        string text = box.Text;
        int caret = Math.Clamp(box.SelectionStart, 0, text.Length), line = 0;
        for (int i = 0; i < caret; i++)
        {
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 >= text.Length || text[i + 1] != '\n')))
                line++;
        }

        ScrollDisplayRowIntoView(edit.Rows.Start + Math.Min(line, edit.BoxLines - 1), 1);
    }

    /// <summary>Scrolls the least that shows display rows <paramref name="row"/> to <paramref name="row"/> +
    /// <paramref name="count"/> (their start when they do not fit).</summary>
    private void ScrollDisplayRowIntoView(int row, int count)
    {
        double pitch = LineHeight, top = row * pitch, bottom = (row + Math.Max(1, count)) * pitch;
        if (top < _offset)
            SetOffset(top, _offsetX);
        else if (bottom > _offset + ViewportHeight)
            SetOffset(Math.Min(top, bottom - ViewportHeight), _offsetX);
    }

    /// <summary>The region a double-click at <paramref name="y"/> (viewport epx) edits: an empty conflict or edited
    /// region whose line is within <see cref="EmptyRegionReach"/>, else the region of the row there; -1 for none.</summary>
    private int RegionAt(double y)
    {
        if (_shown is not { } merge || RowCount == 0)
            return -1;
        double display = (_offset + y) / LineHeight;
        int boundary = (int)Math.Round(LineOfDisplay(Math.Round(display)));
        if (Math.Abs((DisplayOfLine(boundary) * LineHeight) - (_offset + y)) <= EmptyRegionReach
            && EmptyRegionAt(merge, boundary) is { } empty)
        {
            return empty;
        }

        int row = RowAtDisplay((int)Math.Floor(display));
        return row >= 0 ? merge.RegionContaining(row, ThreeWayMerge.Pane.Output) ?? -1 : -1;
    }

    /// <summary>The last empty conflict or edited region sitting at Output line <paramref name="line"/> (between line
    /// - 1 and line), null when none.</summary>
    private static int? EmptyRegionAt(ThreeWayMerge merge, int line)
    {
        if (merge.RegionContaining(Math.Min(line, Math.Max(0, merge.OutputLines.Count - 1)), ThreeWayMerge.Pane.Output)
            is not { } region)
        {
            return null;
        }

        IReadOnlyList<MergeRegion> regions = merge.Regions;
        int? found = null;
        int r = region;
        while (r > 0 && regions[r - 1].Output.End >= line)
            r--;
        for (; r < regions.Count && regions[r].Output.Start <= line; r++)
        {
            if (regions[r].Output.IsEmpty && regions[r].Output.Start == line && IsMarked(regions[r]))
                found = r;
        }

        return found;
    }

    /// <summary>A conflict or an edited region: its band and pencil show.</summary>
    private static bool IsMarked(MergeRegion region) => region.IsManual || region.Kind == MergeRegionKind.Conflict;

    // MARK: Display rows (an open box's rows in its region's place)

    /// <summary>Output line (with its fraction) to display row: an open box stretches its region's rows to its own.</summary>
    private double DisplayOfLine(double line)
    {
        if (_edit is not { } edit)
            return line;
        int start = edit.Rows.Start, count = edit.Rows.Count, box = edit.BoxLines;
        if (line < start)
            return line;
        if (count > 0 && line < start + count)
            return start + (line - start) * box / count;
        return line - count + box;
    }

    /// <summary>Display row (with its fraction) to Output line: the inverse of <see cref="DisplayOfLine"/>.</summary>
    private double LineOfDisplay(double display)
    {
        if (_edit is not { } edit)
            return display;
        int start = edit.Rows.Start, count = edit.Rows.Count, box = edit.BoxLines;
        if (display < start)
            return display;
        if (display < start + box)
            return count == 0 ? start : start + (display - start) * count / box;
        return display - box + count;
    }

    /// <summary>The Output line drawn at display row <paramref name="display"/>; -1 inside the box or past the end.</summary>
    private int RowAtDisplay(int display)
    {
        int line = display;
        if (_edit is { } edit && display >= edit.Rows.Start)
        {
            if (display < edit.Rows.Start + edit.BoxLines)
                return -1;
            line = display - edit.BoxLines + edit.Rows.Count;
        }

        return line >= 0 && line < RowCount ? line : -1;
    }

    /// <summary>The first and last Output lines with a row on screen (maybe partly).</summary>
    private (int First, int Last) VisibleRows()
    {
        double pitch = LineHeight;
        int top = (int)(_offset / pitch), bottom = (int)Math.Ceiling((_offset + ViewportHeight) / pitch) - 1;
        int first = -1, last = -1;
        for (int d = top; d <= Math.Max(top, bottom); d++)
        {
            int row = RowAtDisplay(d);
            if (row < 0)
                continue;
            if (first < 0)
                first = row;
            last = row;
        }

        if (first < 0)
        {
            first = Math.Clamp((int)LineOfDisplay(top), 0, RowCount - 1);
            last = first;
        }

        return (first, last);
    }

    // MARK: Input

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>Where the number starts, from the row's left edge (sideways offset 0).</summary>
    private static float NumberX => PencilColumn + NumberInset + BarWidth;

    private double TextX(DiffMetrics m) => NumberX + m.NumberWidth(RowCount) + TextGap;

    /// <summary>The line under <paramref name="y"/> (viewport epx); -1 inside the box or past the rows.</summary>
    private int RowAtY(double y) => y < 0 ? -1 : RowAtDisplay((int)((_offset + y) / LineHeight));

    /// <summary>Whether row <paramref name="row"/> draws a pencil: Output editable, the row's region opens, and the
    /// row is a conflict's or edited region's first, or under the pointer, or focused.</summary>
    private bool HasPencil(int row, out int region)
    {
        region = -1;
        if (!_editable || _locked || _shown is not { } merge || row < 0 || row >= RowCount
            || merge.RegionContaining(row, ThreeWayMerge.Pane.Output) is not { } found)
        {
            return false;
        }

        region = found;
        MergeRegion r = merge.Regions[found];
        bool show = row == _hoverRow || row == _focusRow || (IsMarked(r) && r.Output.Start == row);
        return show && RegionEdit.CanOpen(merge, found);
    }

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(_canvas);
        Point position = point.Position;
        _pressPencil = -1;
        OverlayScrollState bar = ScrollState();
        if (OverlayScrollBar.Contains(bar, position.X, position.Y))
        {
            Focus(FocusState.Pointer);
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

            e.Handled = true;
            return;
        }

        // A press on the rows applies an open box at once, without waiting on its LostFocus (a press inside the box is
        // the box's own).
        if (_edit is not null && !IsInBox(e.OriginalSource as DependencyObject))
            CloseEdit(apply: true);

        if (point.Properties.IsLeftButtonPressed || point.PointerDeviceType != PointerDeviceType.Mouse)
        {
            int row = RowAtY(position.Y);
            double x = position.X + _offsetX;
            if (x >= 0 && x < PencilColumn && HasPencil(row, out int pencil))
            {
                _pressPencil = pencil;
            }
            else
            {
                // The app's clock, not the point's Timestamp (its unit is not pinned down).
                long now = Environment.TickCount64;
                bool twice = now - _lastPressTime <= DoubleClickMs.Value
                    && Math.Abs(position.X - _lastPressAt.X) <= 4 && Math.Abs(position.Y - _lastPressAt.Y) <= 4;
                _lastPressTime = twice ? long.MinValue / 2 : now;
                _lastPressAt = position;
                if (row >= 0)
                    _focusRow = row;
                _canvas.Invalidate();
                if (twice && RegionAt(position.Y) is var region and >= 0)
                {
                    e.Handled = true;
                    OpenEdit(region);
                    return;
                }
            }
        }

        // The focus comes to the rows (an open box loses it: applied).
        Focus(FocusState.Pointer);
        e.Handled = true;
    }

    /// <summary>Whether <paramref name="node"/> is the edit box or inside it.</summary>
    private bool IsInBox(DependencyObject? node)
    {
        for (; node is not null && !ReferenceEquals(node, this); node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, _box))
                return true;
        }

        return false;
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
        SetHover(RowAtY(position.Y));
        base.OnPointerMoved(e);
    }

    /// <summary>A release on the pencil the press was on opens its region's box.</summary>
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

        int pressed = _pressPencil;
        _pressPencil = -1;
        double x = position.X + _offsetX;
        if (pressed >= 0 && x >= 0 && x < PencilColumn && HasPencil(RowAtY(position.Y), out int region) && region == pressed)
        {
            e.Handled = true;
            OpenEdit(region);
            return;
        }

        base.OnPointerReleased(e);
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        _pressPencil = -1;
        if (_scrollBar.IsDragging)
            _scrollBar.EndDrag();
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerExited(PointerRoutedEventArgs e)
    {
        if (!_scrollBar.IsDragging)
            _scrollBar.SetHover(false);
        SetHover(-1);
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

    /// <summary>Shift+F10 or the Menu key (no pointer position) on the rows: <see cref="FileMenuRequested"/>. In the
    /// open edit box the TextBox's own text menu (Cut, Copy, Paste, …) stays; a right click or a touch long-press is
    /// left as it was (unhandled).</summary>
    private void OnContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (_box is { } box && _edit is not null && box.FocusState != FocusState.Unfocused)
            return;
        if (e.TryGetPosition(this, out _))
            return;
        e.Handled = true;
        FileMenuRequested?.Invoke();
    }

    /// <summary>Up and Down move the focused row; Enter or F2 opens its region's box; Ctrl+Z, Ctrl+Y and
    /// Ctrl+Shift+Z undo and redo; Page Up, Page Down, Home, End, Left and Right scroll. Keys typed in the box stay
    /// the box's.</summary>
    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        if (_box is { } box && _edit is not null && box.FocusState != FocusState.Unfocused)
        {
            base.OnKeyDown(e);
            return;
        }

        bool control = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift);
        double column = Renderer.Metrics.CharWidth;
        switch (e.Key)
        {
            case VirtualKey.Z when control && shift:
            case VirtualKey.Y when control && !shift:
                Redo();
                break;
            case VirtualKey.Z when control:
                Undo();
                break;
            case VirtualKey.Up:
                MoveFocus(-1);
                break;
            case VirtualKey.Down:
                MoveFocus(1);
                break;
            case VirtualKey.Enter when !control:
            case VirtualKey.F2:
                if (_focusRow < 0 || _shown is not { } merge
                    || merge.RegionContaining(_focusRow, ThreeWayMerge.Pane.Output) is not { } region
                    || !OpenEdit(region))
                {
                    base.OnKeyDown(e);
                    return;
                }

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

    /// <summary>The focused row moves by <paramref name="delta"/> (from the top row on screen when none), kept on
    /// screen.</summary>
    private void MoveFocus(int delta)
    {
        if (RowCount == 0)
            return;
        int row = _focusRow < 0 || _focusRow >= RowCount ? FirstVisibleRow : Math.Clamp(_focusRow + delta, 0, RowCount - 1);
        _focusRow = row;
        ScrollDisplayRowIntoView((int)DisplayOfLine(row), 1);
        _canvas.Invalidate();
    }

    private void SetHover(int row)
    {
        if (row == _hoverRow)
            return;
        _hoverRow = row;
        _canvas.Invalidate();
    }

    // MARK: Scroll and draw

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
    /// otherwise keep this view alive) and disposes the renderer. Idempotent.</summary>
    private void Detach()
    {
        _scrollBar.Detach();
        if (_attached)
        {
            _attached = false;
            _canvas.Draw -= OnDraw;
            _canvas.CreateResources -= OnCreateResources;
        }

        _renderer?.Dispose();
        _renderer = null;
    }

    private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args) =>
        _renderer?.ResetLayouts();

    /// <summary>Moves to (<paramref name="y"/>, <paramref name="x"/>), clamped, and redraws when it changed (or
    /// <paramref name="force"/>); a vertical move raises <see cref="TopLineChanged"/> unless <paramref name="notify"/>
    /// is false (a move <see cref="ScrollSync"/> asked for, or one that keeps the top line); the box follows.</summary>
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
        {
            _scrollBar.Show();
            PlaceBox();
        }

        _canvas.Invalidate();
        if (scrolled && notify)
            TopLineChanged?.Invoke(this);
    }

    private OverlayScrollState ScrollState() =>
        OverlayScrollState.FromPixels(ViewportWidth, ViewportHeight, ContentHeight, _offset);

    /// <summary>Each display row on screen: a line's row (<see cref="DrawRow"/>), or the box's band under the open box;
    /// then the lines of empty conflict or edited regions, and the scroll bar.</summary>
    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        CanvasDrawingSession ds = args.DrawingSession;
        float width = (float)sender.ActualWidth;
        double height = sender.ActualHeight;
        if (_rows is { Count: > 0 } rows && _shown is { } merge && height > 0)
        {
            DiffLineRenderer renderer = Renderer;
            double pitch = renderer.Metrics.LineHeight;
            float x0 = (float)-_offsetX;
            int top = (int)(_offset / pitch);
            int region = -1, fromA = 0;
            int first = int.MaxValue, last = -1;
            for (int d = top; d * pitch < _offset + height && d < DisplayRowCount; d++)
            {
                float y = (float)(d * pitch - _offset);
                int row = RowAtDisplay(d);
                if (row < 0)
                {
                    float band = x0 + PencilColumn;
                    ds.FillRectangle(band, y, Math.Max(0, width - band), (float)pitch, ConflictPalette.EditedFill);
                    ds.FillRectangle(band, y, BarWidth, (float)pitch, ConflictPalette.Edited);
                    continue;
                }

                if (region < 0 || merge.Regions[region].Output.End <= row)
                {
                    region = merge.RegionContaining(row, ThreeWayMerge.Pane.Output) ?? 0;
                    fromA = FromA(merge, merge.Regions[region]);
                }

                first = Math.Min(first, row);
                last = Math.Max(last, row);
                DrawRow(ds, renderer, rows, merge, row, region, fromA, y, width, x0);
            }

            DrawEmptyRegions(ds, merge, first, last, width, x0);
            // Kept: the rows on screen and a viewport's worth on either side (a scroll that turns back finds them).
            if (last >= 0)
                renderer.EvictOutside(first, last, Math.Max(16, last - first + 1));
        }

        double opacity = _scrollBar.Opacity();
        if (opacity > 0)
            _scrollBar.Draw(ds, ScrollState(), opacity);
    }

    /// <summary>The lines of a resolved conflict taken from A (they come first in its Output).</summary>
    private static int FromA(ThreeWayMerge merge, MergeRegion region)
    {
        if (region.IsManual || region.Kind != MergeRegionKind.Conflict || region.IsUnresolved)
            return 0;
        int count = 0;
        for (int line = region.A.Start; line < region.A.End; line++)
        {
            if (merge.IsTicked(ThreeWayMerge.Side.A, line))
                count++;
        }

        return count;
    }

    /// <summary>One row at <paramref name="top"/>, scrolled sideways to <paramref name="x0"/>: the focus fill, the
    /// region's band and edge bar (<see cref="Tint"/>), the pencil, then its number and text.</summary>
    private void DrawRow(
        CanvasDrawingSession ds, DiffLineRenderer renderer, ConflictOutputRows rows, ThreeWayMerge merge, int row,
        int region, int fromA, float top, float width, float x0)
    {
        DiffMetrics m = renderer.Metrics;
        float lineHeight = (float)m.LineHeight;
        float band = x0 + PencilColumn;
        MergeRegion r = merge.Regions[region];
        if (Tint(r, row - r.Output.Start, fromA) is { } tint)
        {
            ds.FillRectangle(band, top, Math.Max(0, width - band), lineHeight, tint.Fill);
            if (tint.Bar is { } bar)
                ds.FillRectangle(band, top, BarWidth, lineHeight, bar);
        }

        if (row == _focusRow && FocusState != FocusState.Unfocused)
        {
            ds.FillRectangle(band, top, Math.Max(0, width - band), lineHeight, DiffPalette.Current.Selection);
            ds.FillRectangle(band, top, 2, lineHeight, DiffPalette.Current.SelectionEdge);
        }

        if (HasPencil(row, out _))
            DrawPencil(ds, x0, top, lineHeight, row == _hoverRow);

        float numberWidth = (float)m.NumberWidth(rows.Count);
        float numberX = x0 + NumberX;
        var cell = new DiffCell(
            0, width, numberX, float.NaN, numberX + numberWidth, numberX + numberWidth + TextGap, 0, false);
        ConflictOutputRow line = rows[row];
        renderer.DrawText(
            ds, DiffLineRenderer.Key(row, 0), line.Paint, Array.Empty<SyntaxToken>(), rows.NumberOf(row), cell, top,
            lineHeight);
    }

    /// <summary>A pencil in the column at <paramref name="column"/>: a slanted stroke and its tip, brighter under the
    /// pointer.</summary>
    private static void DrawPencil(CanvasDrawingSession ds, float column, float top, float lineHeight, bool hover)
    {
        float size = Math.Min(12, lineHeight - 6);
        float x = column + (PencilColumn - size) / 2, y = top + (lineHeight - size) / 2;
        Color color = hover ? DiffPalette.Current.Text : DiffPalette.Current.LineNumber;
        ds.DrawLine(x + size * 0.30f, y + size * 0.70f, x + size, y, color, 2.2f);
        ds.DrawLine(x, y + size, x + size * 0.22f, y + size * 0.78f, color, 1.4f);
    }

    /// <summary>Each empty conflict (unresolved: nothing ticked, an empty base) or empty edited region between the
    /// rows on screen: a thin line in its colour where its rows would be.</summary>
    private void DrawEmptyRegions(CanvasDrawingSession ds, ThreeWayMerge merge, int first, int last, float width, float x0)
    {
        if (last < 0)
            return;
        IReadOnlyList<MergeRegion> regions = merge.Regions;
        int start = Math.Max(0, (merge.RegionContaining(first, ThreeWayMerge.Pane.Output) ?? 0) - 1);
        while (start > 0 && regions[start - 1].Output.End >= first)
            start--;
        float band = x0 + PencilColumn;
        for (int r = start; r < regions.Count && regions[r].Output.Start <= last + 1; r++)
        {
            MergeRegion region = regions[r];
            if (!region.Output.IsEmpty || !IsMarked(region) || (_edit is { } edit && edit.Text.Region == r))
                continue;
            float y = (float)(DisplayOfLine(region.Output.Start) * LineHeight - _offset);
            Color edge = region.IsManual ? ConflictPalette.Edited : ConflictPalette.Unresolved;
            ds.FillRectangle(band, y - 1, Math.Max(0, width - band), 2, edge);
        }
    }

    /// <summary>A line's band (ConflictOutputController.tints): magenta for an unresolved conflict (its base text),
    /// blue for lines ticked in A, gold for lines ticked in B, grey for an edited region; none elsewhere.</summary>
    private static (Color Fill, Color? Bar)? Tint(MergeRegion region, int offset, int fromA)
    {
        if (region.IsManual)
            return (ConflictPalette.EditedFill, null);
        if (region.Kind != MergeRegionKind.Conflict)
            return null;
        if (region.IsUnresolved)
            return (ConflictPalette.UnresolvedFill, ConflictPalette.Unresolved);
        return offset < fromA ? (ConflictPalette.AFill, ConflictPalette.A) : (ConflictPalette.BFill, ConflictPalette.B);
    }

    /// <summary>The open edit box's state: the merge it opened on, its text, the region's Output rows then and the
    /// rows the box takes now (its text's lines, at least one).</summary>
    private sealed class EditState(ThreeWayMerge merge, RegionEditText text, LineRange rows)
    {
        public ThreeWayMerge Merge { get; } = merge;

        public RegionEditText Text { get; } = text;

        public int Region => Text.Region;

        public LineRange Rows { get; } = rows;

        public int BoxLines { get; set; } = 1;
    }
}

/// <summary>
/// <see cref="ConflictOutputView"/> in UI Automation: a List (read-only, as the panes' lists) whose items are the rows on
/// screen, named "12: text" (and " (edited)" or " (unresolved)"), position in set = the row index + 1; while an edit box
/// is open its TextBox is the last child (a normal TextBox peer). Every name goes through
/// <see cref="DisplayText.ForAutomation"/>. The list has the Scroll pattern (vertical only). All read on request.
/// </summary>
internal sealed partial class ConflictOutputAutomationPeer : FrameworkElementAutomationPeer, IScrollProvider
{
    private readonly ConflictOutputView _view;
    private readonly Dictionary<int, ConflictOutputRowAutomationPeer> _rowPeers = [];
    private readonly List<int> _gone = [];

    public ConflictOutputAutomationPeer(ConflictOutputView owner)
        : base(owner) => _view = owner;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

    protected override string GetClassNameCore() => nameof(ConflictOutputView);

    protected override bool IsControlElementCore() => true;

    protected override string GetNameCore() => DisplayText.ForAutomation(base.GetNameCore());

    public bool HorizontallyScrollable => false;

    public double HorizontalScrollPercent => ScrollPatternIdentifiers.NoScroll;

    public double HorizontalViewSize => 100;

    public bool VerticallyScrollable => _view.CanScroll;

    public double VerticalScrollPercent => _view.CanScroll ? _view.ScrollFraction * 100 : ScrollPatternIdentifiers.NoScroll;

    public double VerticalViewSize => _view.CanScroll ? _view.ViewFraction * 100 : 100;

    /// <summary>Scrolls by a line or a page; an undefined amount throws <see cref="ArgumentException"/>.</summary>
    public void Scroll(ScrollAmount horizontalAmount, ScrollAmount verticalAmount)
    {
        if (!Enum.IsDefined(horizontalAmount))
            throw new ArgumentException("Undefined scroll amount.", nameof(horizontalAmount));
        if (!Enum.IsDefined(verticalAmount))
            throw new ArgumentException("Undefined scroll amount.", nameof(verticalAmount));
        if (horizontalAmount != ScrollAmount.NoAmount)
            throw new InvalidOperationException("Output does not scroll horizontally through UI Automation.");

        switch (verticalAmount)
        {
            case ScrollAmount.LargeDecrement:
                _view.ScrollByPage(-1);
                break;
            case ScrollAmount.LargeIncrement:
                _view.ScrollByPage(1);
                break;
            case ScrollAmount.SmallDecrement:
                _view.ScrollByPixels(-_view.LineHeight);
                break;
            case ScrollAmount.SmallIncrement:
                _view.ScrollByPixels(_view.LineHeight);
                break;
        }
    }

    /// <summary>Sets the vertical position in percent (0 = the top, 100 = the last row at the bottom).</summary>
    public void SetScrollPercent(double horizontalPercent, double verticalPercent)
    {
        if (horizontalPercent != ScrollPatternIdentifiers.NoScroll)
            throw new InvalidOperationException("Output does not scroll horizontally through UI Automation.");
        if (verticalPercent == ScrollPatternIdentifiers.NoScroll)
            return;
        if (verticalPercent is not (>= 0 and <= 100))
            throw new ArgumentOutOfRangeException(nameof(verticalPercent), verticalPercent, "must be 0 to 100");
        _view.ScrollToFraction(verticalPercent / 100);
    }

    protected override object GetPatternCore(PatternInterface patternInterface) =>
        patternInterface == PatternInterface.Scroll ? this : base.GetPatternCore(patternInterface);

    protected override IList<AutomationPeer> GetChildrenCore()
    {
        int first = _view.FirstVisibleRow;
        int last = _view.LastVisibleRow;
        foreach (int row in _rowPeers.Keys)
        {
            if (row < first || row > last)
                _gone.Add(row);
        }

        foreach (int row in _gone)
            _rowPeers.Remove(row);
        _gone.Clear();

        var children = new List<AutomationPeer>();
        if (first >= 0)
        {
            for (int row = first; row <= last; row++)
            {
                if (!_rowPeers.TryGetValue(row, out ConflictOutputRowAutomationPeer? peer))
                {
                    peer = new ConflictOutputRowAutomationPeer(this, _view, row);
                    _rowPeers[row] = peer;
                }

                children.Add(peer);
            }
        }

        if (_view.OpenBox is { } box && CreatePeerForElement(box) is { } boxPeer)
            children.Add(boxPeer);
        return children;
    }
}

/// <summary>One visible Output row in UI Automation: a read-only ListItem named "12: text", with its bounds on screen.</summary>
internal sealed partial class ConflictOutputRowAutomationPeer : AutomationPeer
{
    private readonly ConflictOutputAutomationPeer _list;
    private readonly ConflictOutputView _view;

    public ConflictOutputRowAutomationPeer(ConflictOutputAutomationPeer list, ConflictOutputView view, int row)
    {
        _list = list;
        _view = view;
        Row = row;
        SetParent(list);
    }

    /// <summary>The Output line (0-based).</summary>
    public int Row { get; }

    protected override string GetNameCore() => DisplayText.ForAutomation(_view.NameOf(Row));

    protected override string GetAutomationIdCore() => "ConflictOutputRow" + Row.ToString(CultureInfo.InvariantCulture);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

    protected override string GetClassNameCore() => "ConflictOutputRow";

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;

    protected override bool IsKeyboardFocusableCore() => false;

    protected override bool IsOffscreenCore() => Row < _view.FirstVisibleRow || Row > _view.LastVisibleRow;

    protected override int GetPositionInSetCore() => Row + 1;

    protected override int GetSizeOfSetCore() => _view.RowCount;

    protected override Rect GetBoundingRectangleCore()
    {
        double top = Math.Max(0, _view.TopOfRow(Row));
        double bottom = Math.Min(_view.ViewportHeight, _view.TopOfRow(Row) + _view.LineHeight);
        Rect list = _list.GetBoundingRectangle();
        if (bottom <= top || _view.ActualWidth <= 0 || list.Width <= 0)
            return default;
        double scale = list.Width / _view.ActualWidth;
        return new Rect(list.X, list.Y + top * scale, _view.ViewportWidth * scale, (bottom - top) * scale);
    }
}
