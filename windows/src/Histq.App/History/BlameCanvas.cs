using System.Globalization;
using Histq.App.Diff;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace Histq.App.History;

/// <summary>
/// A blame's lines ready to draw (BlameRows and BlameRowBuilder in App/History/BlameView.swift at 52c12c9), made off
/// the UI thread from the file's lines in order with one scan state, so a line inside a block comment is coloured right:
/// each line's paint record and tokens (the diff table's row model, <see cref="DiffRowPaint"/>) and its number's text.
/// The first screen's rows are handed over before the rest are made (<see cref="Build"/>), so the first lines show
/// without waiting for a long file.
/// </summary>
internal sealed class BlameRows
{
    /// <summary>The first rows handed over: a screen's worth.</summary>
    private const int FirstPost = 256;

    /// <summary>Then a hand-over every this many rows, and one at the end.</summary>
    private const int PostEvery = 8192;

    /// <summary>A longer line stays plain (DiffRowBuilder's limit).</summary>
    private const int MaxScannedLength = 10_000;

    public BlameRows(int count)
    {
        Paints = new DiffRowPaint[count];
        Tokens = new IReadOnlyList<SyntaxToken>[count];
        Numbers = new string[count];
    }

    public DiffRowPaint[] Paints { get; }

    public IReadOnlyList<SyntaxToken>[] Tokens { get; }

    public string[] Numbers { get; }

    public int Count => Paints.Length;

    /// <summary>The rows made and handed over (the first ones). UI thread.</summary>
    public int Built { get; set; }

    /// <summary>The widest row handed over, in columns. UI thread.</summary>
    public int Columns { get; set; }

    /// <summary>Makes the row of each of <paramref name="text"/>'s lines in order and calls <paramref name="posted"/>
    /// with the rows made and the widest one's columns after the first <see cref="FirstPost"/>, every
    /// <see cref="PostEvery"/> and at the end; a row is never written again once handed over. Any thread.</summary>
    public void Build(IReadOnlyList<string> text, Language? language, Action<int, int> posted, CancellationToken ct)
    {
        var state = new ScanState();
        int columns = 0;
        // The lines scanned last, up to the next hand-over, so the first rows wait only for their own.
        string[] lines = [];
        int first = 0;
        for (int i = 0; i < text.Count; i++)
        {
            if (ct.IsCancellationRequested)
                return;
            if (i == first + lines.Length)
            {
                first = i;
                int next = i < FirstPost ? FirstPost : (i / PostEvery + 1) * PostEvery;
                lines = new string[Math.Min(next, text.Count) - i];
                for (int j = 0; j < lines.Length; j++)
                    lines[j] = DiffRowBuilder.Display(text[i + j]);
                // A line too long is scanned as an empty one, which has no tokens and leaves the state as it is.
                SyntaxScanner.ScanLines(
                    Array.ConvertAll(lines, line => line.Length > MaxScannedLength ? "" : line), ref state, language)
                    .CopyTo(Tokens, i);
            }

            DiffRowPaint paint = DiffRowPaint.Make(lines[i - first], Tokens[i], null);
            Paints[i] = paint;
            Numbers[i] = (i + 1).ToString(CultureInfo.InvariantCulture);
            columns = Math.Max(columns, paint.Columns);
            int built = i + 1;
            if (built == FirstPost || built % PostEvery == 0)
                posted(built, columns);
        }

        posted(text.Count, columns);
    }
}

/// <summary>
/// A blame's table (BlameTable, BlameLayout and BlameLineCellView in App/History/BlameView.swift at 52c12c9),
/// virtualized as the diff's (<see cref="DiffTableCanvas"/>): a viewport-sized Win2D canvas that draws only the rows on
/// screen, with its own scroll bar (<see cref="OverlayScrollBar"/>). Each line has a gutter (on the first line of a run
/// of lines from one commit: its short SHA, message, author and date, all sanitized; "Not Committed Yet" on a tinted band
/// for a working tree's new lines; empty until git's groups reach it), its number, then its text in syntax colours drawn
/// by <see cref="DiffLineRenderer"/>. Unwrapped, a long line scrolls the rows sideways; wrapped (<see cref="Wraps"/>),
/// each line is as tall as its text at the card's width. A line over <see cref="LongLine.Cap"/> units draws cut, then
/// the dim <see cref="LongLine.Mark"/> (BlameView.swift 231 at d4011a0), measured with it.
/// <para>
/// The lines show as soon as the first rows are made (<see cref="BlameRows"/>, off the UI thread, once per map); until
/// then skeleton rows. git's groups fill the gutters in place: a batch adds its new commits' texts and redraws, it
/// never makes the rows again. The steady draw allocates nothing: the gutter's texts are made once per commit, the
/// numbers with the rows. A click on a committed line's gutter marks its commit and raises <see cref="CommitClicked"/>.
/// Unloaded, it drops its Win2D resources; <see cref="Release"/> does so for good.
/// </para>
/// </summary>
internal sealed partial class BlameCanvas : UserControl
{
    /// <summary>Lines per wheel notch (120 units).</summary>
    private const double WheelLines = 3;

    /// <summary>After the widest line, so its last column clears the scroll bar.</summary>
    private const double ContentTrailing = 24;

    /// <summary>Between the gutter's parts (BlameLayout.padding).</summary>
    private const float Gap = 8;

    private const float MessageWidth = 170;
    private const float AuthorWidth = 72;

    /// <summary>The gutter's font size, whatever the code font size.</summary>
    private const float GutterFontSize = 11;

    private const string NotCommitted = "Not Committed Yet";

    /// <summary>The skeleton's bars (the gutter's parts, the number) and its text bars' fractions.</summary>
    private static readonly float[] s_skeletonBars = [44, 140, 60, 84, 20];
    private static readonly float[] s_skeletonText = [0.55f, 0.7f, 0.4f, 0.62f, 0.5f, 0.75f, 0.35f, 0.6f, 0.45f, 0.66f, 0.52f, 0.3f];

    /// <summary>How long a wrapped table waits after the last width change before it lays its rows out again.</summary>
    private static readonly TimeSpan WrapRelayoutDelay = TimeSpan.FromMilliseconds(100);

    private readonly CanvasControl _canvas;
    private readonly OverlayScrollBar _scrollBar;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _wrapRelayout;
    private readonly GraphDateFormatter _dates;

    /// <summary>The blamed file (root-relative): its language.</summary>
    private readonly string _path;

    private readonly Color _authorColor = PaletteResources.Color("GraphSecondaryTextColor");
    private readonly Color _notCommittedColor = PaletteResources.Color("ConflictToneColor");
    private readonly Color _notCommittedFill;
    private readonly Color _separatorColor = PaletteResources.Color("GraphSeparatorColor");
    private readonly Color _skeletonFill = PaletteResources.Color("SkeletonFillColor");

    /// <summary>The gutter's text per commit of the map, in its order (appended as batches bring commits).</summary>
    private readonly List<CommitText> _commits = [];

    private DiffLineRenderer? _renderer;
    private CanvasTextFormat? _gutterFormat;
    private CanvasTextFormat? _shaFormat;
    private double _fontSize = 12;
    private bool _attached;
    private bool _released;

    private BlameMap? _map;
    private BlameRows? _rows;
    private CancellationTokenSource? _build;

    /// <summary>The index in the map's commits of the commit whose gutter was clicked (its lines marked); -1 for none.</summary>
    private int _marked = -1;

    private bool _wraps;
    private DiffLayout _layout = DiffLayout.Empty;

    /// <summary>The wrap column count the layout was built for (0: unwrapped).</summary>
    private int _layoutColumns;

    /// <summary>The viewport width the layout was made for.</summary>
    private double _layoutWidth = -1;

    /// <summary>The vertical offset into the rows (epx) and the sideways one.</summary>
    private double _offset;
    private double _offsetX;

    /// <summary>The gutter's measured widths (once): the short SHA's and the widest date's; -1 until measured.</summary>
    private float _shaWidth = -1;
    private float _dateWidth;

    /// <summary>The map's first text rows were drawn (<see cref="FirstRowsDrawn"/> raised).</summary>
    private bool _firstRowsDrawn;

    private InputCursor? _handCursor;
    private bool _showsHand;

    internal BlameCanvas(string path, GraphDateFormatter dates)
    {
        _path = path;
        _dates = dates;
        IsTabStop = true;
        _notCommittedFill = Color.FromArgb(0x26, _notCommittedColor.R, _notCommittedColor.G, _notCommittedColor.B);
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
        AutomationProperties.SetName(this, "Blame lines");

        Loaded += (_, _) => Attach();
        Unloaded += (_, _) =>
        {
            // A quick remove and add can deliver this Unloaded after the new Loaded: the canvas stays as it is.
            if (!IsLoaded)
                Detach();
        };
    }

    /// <summary>A committed line's gutter was clicked: its commit's full hash (raw).</summary>
    internal event Action<string>? CommitClicked;

    /// <summary>The map's first text rows were drawn: raised once per map, at the end of that draw (the QA probe's
    /// first rows).</summary>
    internal event Action? FirstRowsDrawn;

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

    /// <summary>Long lines wrap at the card's width (blameWrapLines); a change keeps the top row.</summary>
    internal bool Wraps
    {
        get => _wraps;
        set
        {
            if (value == _wraps)
                return;
            _wraps = value;
            Relayout(keepAnchor: true);
        }
    }

    private double ViewportHeight => Math.Max(0, _canvas.ActualHeight);

    private double ViewportWidth => Math.Max(0, _canvas.ActualWidth);

    private double LineHeight => Renderer.Metrics.LineHeight;

    /// <summary>The top row on screen, -1 when there is none.</summary>
    private int FirstVisibleRow => _layout.Count == 0 ? -1 : _layout.RowAt(_offset);

    private double MaxOffset => Math.Max(0, _layout.TotalHeight - ViewportHeight);

    /// <summary>The largest sideways offset: unwrapped only, the widest line's end at the right edge.</summary>
    private double MaxOffsetX
    {
        get
        {
            if (_wraps || _rows is not { } rows)
                return 0;
            DiffMetrics m = Renderer.Metrics;
            return Math.Max(0, TextX(m) + rows.Columns * m.CharWidth + ContentTrailing - ViewportWidth);
        }
    }

    private float MessageX => Gap + _shaWidth + Gap;

    private float AuthorX => MessageX + MessageWidth + Gap;

    private float DateX => AuthorX + AuthorWidth + Gap;

    /// <summary>The gutter's width: the line numbers start there.</summary>
    private float GutterWidth => DateX + _dateWidth + Gap;

    private DiffLineRenderer Renderer => _renderer ??= new DiffLineRenderer(_fontSize);

    private CanvasTextFormat GutterFormat => _gutterFormat ??= NewFormat("Segoe UI");

    private CanvasTextFormat ShaFormat => _shaFormat ??= NewFormat("Consolas");

    /// <summary>
    /// Shows <paramref name="map"/>'s lines (null: the skeleton). A new map starts at its top, its rows made off the UI
    /// thread (the skeleton shows until the first ones are in); the same map again (a batch of git's groups) only adds
    /// its new commits' gutter texts and redraws. UI thread.
    /// </summary>
    internal void Show(BlameMap? map)
    {
        if (ReferenceEquals(map, _map))
        {
            AddCommits();
            _canvas.Invalidate();
            return;
        }

        StopBuild();
        _map = map;
        _rows = null;
        _commits.Clear();
        _marked = -1;
        _offset = 0;
        _offsetX = 0;
        _firstRowsDrawn = false;
        if (map is not null && map.Text.Count > 0)
            StartBuild(map);
        AddCommits();
        Relayout(keepAnchor: false);
    }

    /// <summary>The blame is gone for good (another tool, the close, the tab): its row build stops and the Win2D canvas
    /// leaves the tree. UI thread.</summary>
    internal void Release()
    {
        _released = true;
        StopBuild();
        Detach();
        _map = null;
        _rows = null;
        _commits.Clear();
        _layout = DiffLayout.Empty;
        _canvas.RemoveFromVisualTree();
    }

    /// <summary>Makes the rows of <paramref name="map"/>'s lines off the UI thread; each hand-over is taken while they
    /// are still the rows shown.</summary>
    private void StartBuild(BlameMap map)
    {
        var cancel = new CancellationTokenSource();
        _build = cancel;
        var rows = new BlameRows(map.Text.Count);
        _rows = rows;
        IReadOnlyList<string> text = map.Text;
        Language? language = LanguageTable.LanguageForPath(_path);
        Microsoft.UI.Dispatching.DispatcherQueue queue = DispatcherQueue;
        CancellationToken ct = cancel.Token;
        _ = Task.Run(() =>
        {
            try
            {
                rows.Build(text, language, (built, columns) => queue.TryEnqueue(() => RowsBuilt(rows, built, columns)), ct);
            }
            catch (Exception error)
            {
                CrashLog.Recovered("BlameCanvas (rows not made)", error);
            }
        }, CancellationToken.None);
    }

    private void StopBuild()
    {
        if (_build is not { } build)
            return;
        _build = null;
        build.Cancel();
        build.Dispose();
    }

    /// <summary>More rows are made: drawn from now on (a wrapped table lays them out again).</summary>
    private void RowsBuilt(BlameRows rows, int built, int columns)
    {
        if (_released || !ReferenceEquals(rows, _rows) || built <= rows.Built)
            return;
        rows.Built = built;
        rows.Columns = columns;
        if (_wraps)
            Relayout(keepAnchor: true);
        else
            SetOffset(_offset, _offsetX, force: true);
    }

    /// <summary>The gutter's texts of the map's commits not seen yet: sanitized, the date formatted, once each.</summary>
    private void AddCommits()
    {
        if (_map is not { } map)
            return;
        IReadOnlyList<BlameMap.Commit> commits = map.Commits;
        for (int i = _commits.Count; i < commits.Count; i++)
        {
            BlameMap.Commit commit = commits[i];
            bool committed = commit.IsCommitted;
            _commits.Add(new CommitText(
                committed ? CompareTarget.Short(commit.Hash) : "",
                committed ? DisplayText.Sanitize(commit.Summary) : "",
                committed ? DisplayText.Sanitize(commit.AuthorName) : "",
                committed ? _dates.Format(commit.AuthorDate) : "",
                committed));
        }
    }

    /// <summary>Measures the short SHA and the widest date of the date format (month names and unpadded fields change
    /// its width), once.</summary>
    private void MeasureGutter()
    {
        if (_shaWidth >= 0)
            return;
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        using (var sha = new CanvasTextLayout(device, "0000000", ShaFormat, 10_000, 100))
            _shaWidth = MathF.Ceiling((float)sha.LayoutBounds.Width);
        float widest = 0;
        for (int month = 1; month <= 12; month++)
        {
            string date = _dates.Format(new DateTimeOffset(2028, month, 28, 22, 0, 0, TimeSpan.Zero));
            using var layout = new CanvasTextLayout(device, date, GutterFormat, 10_000, 100);
            widest = Math.Max(widest, (float)layout.LayoutBounds.Width);
        }

        _dateWidth = MathF.Ceiling(widest);
    }

    /// <summary>Where the text starts: after the gutter and the number column.</summary>
    private double TextX(DiffMetrics m) => GutterWidth + m.NumberWidth(_map?.Text.Count ?? 0) + Gap;

    /// <summary>
    /// Lays the rows out for the wrap, font and width (wrapped: each made row as tall as its text, a non-ASCII one
    /// measured; one not made yet one line), keeping the top row and how far it is scrolled with
    /// <paramref name="keepAnchor"/>; the text layouts' cache is dropped. UI thread.
    /// </summary>
    private void Relayout(bool keepAnchor)
    {
        _wrapRelayout.Stop();
        int anchorRow = keepAnchor ? FirstVisibleRow : -1;
        double anchorFraction = anchorRow >= 0 && _layout.HeightOf(anchorRow) > 0
            ? (_offset - _layout.TopOf(anchorRow)) / _layout.HeightOf(anchorRow)
            : 0;
        DiffLineRenderer renderer = Renderer;
        renderer.ResetLayouts();
        MeasureGutter();
        DiffMetrics m = renderer.Metrics;
        double width = ViewportWidth;
        _layoutWidth = width;
        int count = _map?.Text.Count ?? 0;
        int columns = _wraps && count > 0 ? m.WrapColumns(width - TextX(m)) : 0;
        _layoutColumns = columns;
        double line = m.LineHeight;
        if (columns > 0 && _rows is { } rows)
        {
            int built = rows.Built;
            _layout = new DiffLayout(count, r => r < built
                ? m.WrappedHeight(DiffWrap.AsciiLines(rows.Paints[r].MeasuredText, columns)
                    ?? renderer.MeasureLines(rows.Paints[r].MeasuredText, columns))
                : line);
        }
        else
        {
            _layout = new DiffLayout(count, _ => line);
        }

        if (anchorRow >= 0 && anchorRow < _layout.Count)
            SetOffset(_layout.TopOf(anchorRow) + anchorFraction * _layout.HeightOf(anchorRow), _offsetX, force: true);
        else
            SetOffset(_offset, _offsetX, force: true);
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
    }

    private void ScrollByPixels(double dy)
    {
        if (double.IsFinite(dy))
            SetOffset(_offset + dy, _offsetX);
    }

    private void ScrollByPage(int direction) =>
        ScrollByPixels(Math.Sign(direction) * Math.Max(LineHeight, ViewportHeight - LineHeight));

    private OverlayScrollState ScrollState() =>
        OverlayScrollState.FromPixels(ViewportWidth, ViewportHeight, _layout.TotalHeight, _offset);

    /// <summary>The row at <paramref name="y"/> (viewport epx); -1 above the rows or below the last one.</summary>
    private int RowAtY(double y)
    {
        if (_layout.Count == 0 || y < 0 || _offset + y >= _layout.TotalHeight)
            return -1;
        return _layout.RowAt(_offset + y);
    }

    /// <summary>Whether <paramref name="x"/> (viewport epx) is on the gutter, which scrolls sideways with the text.</summary>
    private bool InGutter(double x) => _map is not null && x + _offsetX < GutterWidth;

    /// <summary>A committed line's gutter: its commit is marked and <see cref="CommitClicked"/> raised; a line not
    /// committed yet or not blamed yet does nothing (clickGutter).</summary>
    private void ClickGutter(int row)
    {
        if (_map is not { } map || row < 0 || row >= map.Owners.Count)
            return;
        int owner = map.Owners[row];
        if (owner < 0 || owner >= _commits.Count || !_commits[owner].Committed)
            return;
        if (_marked != owner)
        {
            _marked = owner;
            _canvas.Invalidate();
        }

        CommitClicked?.Invoke(map.Commits[owner].Hash);
    }

    /// <summary>The pointing hand over the gutter.</summary>
    private void ShowHand(bool hand)
    {
        if (hand == _showsHand)
            return;
        _showsHand = hand;
        ProtectedCursor = hand ? _handCursor ??= InputSystemCursor.Create(InputSystemCursorShape.Hand) : null;
    }

    protected override void OnPointerPressed(PointerRoutedEventArgs e)
    {
        PointerPoint point = e.GetCurrentPoint(_canvas);
        Point position = point.Position;
        Focus(FocusState.Pointer);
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
        else if ((point.Properties.IsLeftButtonPressed || point.PointerDeviceType != PointerDeviceType.Mouse)
            && InGutter(position.X))
        {
            ClickGutter(RowAtY(position.Y));
        }

        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerRoutedEventArgs e)
    {
        Point position = e.GetCurrentPoint(_canvas).Position;
        if (_scrollBar.IsDragging)
        {
            double fraction = _scrollBar.DragFraction(ScrollState(), position.Y);
            if (!double.IsNaN(fraction))
                SetOffset(Math.Clamp(fraction, 0, 1) * MaxOffset, _offsetX);
            e.Handled = true;
            return;
        }

        bool inBar = OverlayScrollBar.Contains(ScrollState(), position.X, position.Y);
        _scrollBar.SetHover(inBar);
        ShowHand(!inBar && InGutter(position.X) && RowAtY(position.Y) >= 0);
        base.OnPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerRoutedEventArgs e)
    {
        if (!_scrollBar.IsDragging)
        {
            base.OnPointerReleased(e);
            return;
        }

        Point position = e.GetCurrentPoint(_canvas).Position;
        _scrollBar.EndDrag();
        ReleasePointerCapture(e.Pointer);
        _scrollBar.SetHover(OverlayScrollBar.Contains(ScrollState(), position.X, position.Y));
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerRoutedEventArgs e)
    {
        if (_scrollBar.IsDragging)
            _scrollBar.EndDrag();
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerExited(PointerRoutedEventArgs e)
    {
        if (!_scrollBar.IsDragging)
            _scrollBar.SetHover(false);
        ShowHand(false);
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

    /// <summary>Up, Down, Page Up, Page Down, Home, End, Left and Right scroll; any other key (Esc) goes on to the
    /// layout.</summary>
    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        double column = Renderer.Metrics.CharWidth;
        switch (e.Key)
        {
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
        if (_wraps && _layoutColumns > 0 && ViewportWidth != _layoutWidth)
            _wrapRelayout.Start();
        _canvas.Invalidate();
    }

    /// <summary>Unloaded or released: stops the thumb's timer, detaches from the CanvasControl (whose device would
    /// otherwise keep this control alive) and disposes the renderer and the gutter's formats. Idempotent.</summary>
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

        // Its metrics stay what they were, so the layout keeps; new ones are made on the next draw.
        _renderer?.Dispose();
        _renderer = null;
        _gutterFormat?.Dispose();
        _gutterFormat = null;
        _shaFormat?.Dispose();
        _shaFormat = null;
    }

    private void OnCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args) =>
        _renderer?.ResetLayouts();

    /// <summary>A real change of the viewport's width lays the rows out again (a wrapped table once the resize
    /// settles); the offsets are clamped.</summary>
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

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        CanvasDrawingSession ds = args.DrawingSession;
        float width = (float)sender.ActualWidth;
        double height = sender.ActualHeight;
        DiffLineRenderer renderer = Renderer;
        bool drewText = false;
        if (_map is not { } map || _rows is not { Built: > 0 } rows)
            DrawSkeleton(ds, width, height, (float)renderer.Metrics.LineHeight);
        else if (height > 0)
            drewText = DrawRows(ds, renderer, map, rows, width, height);

        double opacity = _scrollBar.Opacity();
        if (opacity > 0)
            _scrollBar.Draw(ds, ScrollState(), opacity);
        if (drewText && !_firstRowsDrawn)
        {
            _firstRowsDrawn = true;
            FirstRowsDrawn?.Invoke();
        }
    }

    /// <summary>The rows on screen: each one's gutter band and texts (a run's first line), its number and its text;
    /// true when a text row was drawn.</summary>
    private bool DrawRows(
        CanvasDrawingSession ds, DiffLineRenderer renderer, BlameMap map, BlameRows rows, float width, double height)
    {
        DiffPalette palette = DiffPalette.Current;
        DiffMetrics m = renderer.Metrics;
        float lineHeight = (float)m.LineHeight;
        float x0 = (float)-_offsetX;
        float gutter = GutterWidth;
        float numberWidth = (float)m.NumberWidth(map.Text.Count);
        float wrapWidth = _layoutColumns > 0 ? (float)m.WrapWidth(_layoutColumns) : 0;
        var cell = new DiffCell(
            0, width, x0 + gutter, float.NaN, x0 + gutter + numberWidth, x0 + gutter + numberWidth + Gap, wrapWidth,
            false);
        IReadOnlyList<int> owners = map.Owners;
        int count = Math.Min(Math.Min(rows.Count, owners.Count), _layout.Count);
        int built = Math.Min(rows.Built, count);
        int first = _layout.RowAt(_offset);
        double bottom = _offset + height;
        int last = -1;
        bool drewText = false;
        for (int r = Math.Max(0, first); r < count; r++)
        {
            double rowTop = _layout.TopOf(r);
            if (rowTop >= bottom)
                break;
            last = r;
            float top = (float)(rowTop - _offset);
            float rowHeight = (float)_layout.HeightOf(r);
            int owner = owners[r];
            if (owner >= 0 && owner < _commits.Count)
            {
                CommitText commit = _commits[owner];
                bool firstOfRun = r == 0 || owners[r - 1] != owner;
                if (!commit.Committed)
                    ds.FillRectangle(x0, top, gutter, rowHeight, _notCommittedFill);
                else if (owner == _marked)
                    ds.FillRectangle(x0, top, gutter, rowHeight, palette.Selection);
                if (firstOfRun && r > 0)
                    ds.FillRectangle(0, top, width, 1, _separatorColor);
                if (firstOfRun)
                    DrawGutter(ds, commit, x0, top, lineHeight, palette);
            }

            if (r < built)
            {
                renderer.DrawText(
                    ds, DiffLineRenderer.Key(r, 0), rows.Paints[r], rows.Tokens[r], rows.Numbers[r], cell, top, rowHeight);
                drewText = true;
            }
        }

        // Kept: the rows on screen and a viewport's worth on either side (a scroll that turns back finds them).
        if (last >= 0)
            renderer.EvictOutside(first, last, Math.Max(16, last - first + 1));
        return drewText;
    }

    /// <summary>A run's first line's gutter: the short SHA, the message, the author and the date (each cut with "…" in
    /// its column), or "Not Committed Yet".</summary>
    private void DrawGutter(CanvasDrawingSession ds, CommitText commit, float x0, float top, float lineHeight, DiffPalette palette)
    {
        CanvasTextFormat text = GutterFormat;
        if (!commit.Committed)
        {
            ds.DrawText(NotCommitted, new Rect(x0 + Gap, top, Math.Max(1, GutterWidth - 2 * Gap), lineHeight),
                _notCommittedColor, text);
            return;
        }

        ds.DrawText(commit.Sha, new Rect(x0 + Gap, top, _shaWidth + Gap, lineHeight), palette.LineNumber, ShaFormat);
        if (commit.Summary.Length > 0)
            ds.DrawText(commit.Summary, new Rect(x0 + MessageX, top, MessageWidth, lineHeight), palette.Text, text);
        if (commit.Author.Length > 0)
            ds.DrawText(commit.Author, new Rect(x0 + AuthorX, top, AuthorWidth, lineHeight), _authorColor, text);
        if (commit.Date.Length > 0)
            ds.DrawText(commit.Date, new Rect(x0 + DateX, top, _dateWidth + 1, lineHeight), palette.LineNumber, text);
    }

    /// <summary>Skeleton rows (BlamePlaceholder): the gutter's bars, the number's, then a text bar.</summary>
    private void DrawSkeleton(CanvasDrawingSession ds, float width, double height, float lineHeight)
    {
        for (int i = 0; i < s_skeletonText.Length && i * lineHeight < height; i++)
        {
            float y = i * lineHeight + (lineHeight - 9) / 2;
            float x = 10;
            foreach (float bar in s_skeletonBars)
            {
                ds.FillRoundedRectangle(x, y, bar, 9, 4.5f, 4.5f, _skeletonFill);
                x += bar + 10;
            }

            float rest = Math.Max(0, width - x - 10) * s_skeletonText[i];
            if (rest > 1)
                ds.FillRoundedRectangle(x, y, rest, 9, 4.5f, 4.5f, _skeletonFill);
        }
    }

    private static CanvasTextFormat NewFormat(string family) => new()
    {
        FontFamily = family,
        FontSize = GutterFontSize,
        WordWrapping = CanvasWordWrapping.NoWrap,
        VerticalAlignment = CanvasVerticalAlignment.Center,
        TrimmingGranularity = CanvasTextTrimmingGranularity.Character,
        TrimmingSign = CanvasTrimmingSign.Ellipsis,
    };

    /// <summary>A commit's gutter texts (sanitized; empty for lines not committed yet).</summary>
    private sealed record CommitText(string Sha, string Summary, string Author, string Date, bool Committed);
}
