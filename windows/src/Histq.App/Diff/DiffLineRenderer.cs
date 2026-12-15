using Histq.App.Theme;
using Histq.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Windows.Foundation;
using Windows.UI;

namespace Histq.App.Diff;

/// <summary>
/// The diff table's colours (GlassStyle.swift Palette.diff* and syntax* at fa39b0c): the added and removed bands and
/// their changed parts, the signs, the hunk header's band and edges, line numbers, text, Split's middle line, the
/// syntax colours by <see cref="TokenKind"/>, the selected lines' fill and edge, and the hunk buttons' fills (Stage
/// green, Discard a light red, Revert orange, Unstage the plain fill; DiffHunkCellView at fa39b0c). Read once from Theme/Palette.xaml on the first draw (the UI thread), so no
/// draw call looks a resource up.
/// </summary>
internal sealed class DiffPalette
{
    private static DiffPalette? _current;

    private DiffPalette()
    {
        Color text = PaletteResources.Color("DiffTextColor");
        Tokens = new Color[(int)TokenKind.Plain + 1];
        Tokens[(int)TokenKind.Keyword] = PaletteResources.Color("SyntaxKeywordColor");
        Tokens[(int)TokenKind.String] = PaletteResources.Color("SyntaxStringColor");
        Tokens[(int)TokenKind.Number] = PaletteResources.Color("SyntaxNumberColor");
        Tokens[(int)TokenKind.Comment] = PaletteResources.Color("SyntaxCommentColor");
        Tokens[(int)TokenKind.Type] = PaletteResources.Color("SyntaxTypeColor");
        Tokens[(int)TokenKind.Punctuation] = PaletteResources.Color("SyntaxPunctuationColor");
        Tokens[(int)TokenKind.Plain] = text;
        Text = text;
    }

    public static DiffPalette Current => _current ??= new DiffPalette();

    public Color AddedFill { get; } = PaletteResources.Color("DiffAddedFillColor");
    public Color AddedEmphasis { get; } = PaletteResources.Color("DiffAddedEmphasisColor");
    public Color RemovedFill { get; } = PaletteResources.Color("DiffRemovedFillColor");
    public Color RemovedEmphasis { get; } = PaletteResources.Color("DiffRemovedEmphasisColor");
    public Color AddedSign { get; } = PaletteResources.Color("DiffAddedSignColor");
    public Color RemovedSign { get; } = PaletteResources.Color("DiffRemovedSignColor");
    public Color HunkFill { get; } = PaletteResources.Color("DiffHunkFillColor");
    public Color HunkEdge { get; } = PaletteResources.Color("DiffHunkEdgeColor");
    public Color HunkText { get; } = PaletteResources.Color("DiffHunkTextColor");
    public Color LineNumber { get; } = PaletteResources.Color("DiffLineNumberColor");
    public Color Separator { get; } = PaletteResources.Color("DiffSplitSeparatorColor");
    public Color FindMatch { get; } = PaletteResources.Color("DiffFindMatchColor");
    public Color FindCurrent { get; } = PaletteResources.Color("DiffFindCurrentColor");
    public Color Selection { get; } = PaletteResources.Color("SelectedFillColor");
    public Color SelectionEdge { get; } = PaletteResources.Color("BrandAccentColor");
    public Color Hover { get; } = PaletteResources.Color("HoverFillColor");
    public Color Text { get; }

    /// <summary>Stage's button: the added sign at half strength.</summary>
    public Color StageButton => WithAlpha(AddedSign, 0.5);

    /// <summary>Discard's button: the removed sign at 30 %.</summary>
    public Color DiscardButton => WithAlpha(RemovedSign, 0.3);

    /// <summary>Revert's button: the Mac's diffRevertTint (#F08A3C) at 45 %.</summary>
    public Color RevertButton { get; } = Color.FromArgb(0x73, 0xF0, 0x8A, 0x3C);

    /// <summary>Unstage's button: the plain pressed fill.</summary>
    public Color PlainButton { get; } = PaletteResources.Color("PressedFillColor");

    private static Color WithAlpha(Color color, double alpha) =>
        Color.FromArgb((byte)Math.Round(color.A * alpha), color.R, color.G, color.B);

    /// <summary>The colour of each <see cref="TokenKind"/> by its value (Plain: the text colour).</summary>
    public Color[] Tokens { get; }
}

/// <summary>Find in file's matches in one line: <paramref name="Matches"/>[<paramref name="From"/>..<paramref name="To"/>)
/// (all on the line's text), the index of the current match in <paramref name="Matches"/> (-1 for none) and the token
/// of the search result they come from (a layout's match regions are made again for a new one). A struct: the draw
/// passes it per line without allocating.</summary>
internal readonly record struct DiffFoundSlice(DiffSearchMatch[]? Matches, int From, int To, int Current, int Token)
{
    public bool IsEmpty => Matches is null || From >= To;
}

/// <summary>Where a line's parts go in its cell (epx, viewport x): the cell's left and right edges (the row, or a Split
/// half), the first number (the old line's; a Split half's own), the second (the new line's; NaN for none), the sign,
/// the text, the wrap width (0: one line) and whether the text is cut at the right edge (Split).</summary>
internal readonly record struct DiffCell(
    float Left, float Right, float NumberX, float SecondNumberX, float SignX, float TextX, float WrapWidth, bool Clip);

/// <summary>
/// Draws the diff table's rows with Win2D (ported from DiffLineDrawing and DiffHunkCellView in
/// App/Diff/DiffLineTable.swift at fa39b0c): a line's green or red band, its old and new numbers, its sign, the rounded
/// mark on its changed part and its text in syntax colours; a hunk header's band, edges and range text.
/// <para>
/// The steady draw allocates nothing: a line of printable ASCII and tabs (<see cref="DiffRowPaint.IsMonospace"/>, its
/// pieces made with the rows off the UI thread) is drawn as its coloured pieces at column x with shared text formats
/// (<c>DrawText</c>, no text layout object), the numbers from the rows' own strings, the signs from constants. Only a
/// line with other characters, and every line while wrapping, is drawn from a <see cref="CanvasTextLayout"/> with its
/// token colours, made the first time the row shows and kept while it stays near the viewport
/// (<see cref="EvictOutside"/>); <see cref="ResetLayouts"/> drops them all when the mode, wrap, width or device changes.
/// A hunk header's buttons are capsules with their label (made with the selection, never here) centred in the header's
/// monospaced font; a selected line gets the selection's fill under its text and an accent edge.
/// </para>
/// <para>
/// Find in file's matches (DiffLineDrawing.drawFound at 368befe) are filled amber under the glyphs, over the changed
/// part's mark, the current one stronger: a monospaced line's from the columns each match carries (found with the
/// matches off the UI thread), a layout's from its character regions, made once per row and search result and kept with
/// the layout. A move to another match only compares indices.
/// </para>
/// <para>
/// A cut line (<see cref="DiffRowPaint.IsCut"/>, <see cref="LongLine"/>) draws its visible part, then the dim
/// <see cref="LongLine.Mark"/> in the line numbers' colour (DiffLineTable.swift 2567-2571 at d4011a0).
/// </para>
/// </summary>
internal sealed class DiffLineRenderer : IDisposable
{
    /// <summary>The code font: monospaced, on every Windows.</summary>
    private const string CodeFont = "Consolas";

    /// <summary>A hunk header's text, from the row's left edge.</summary>
    private const float HunkTextInset = 10;

    private const string AddedSign = "+";
    private const string RemovedSign = "−";

    private readonly CanvasTextFormat _text;
    private readonly CanvasTextFormat _clipText;
    private readonly CanvasTextFormat _wrap;
    private readonly CanvasTextFormat _number;
    private readonly CanvasTextFormat _hunk;
    private readonly CanvasTextFormat _button;

    /// <summary>The text layouts of the rows drawn from one, by <see cref="Key"/>.</summary>
    private readonly Dictionary<long, CachedLayout> _layouts = [];

    /// <summary>Reused by <see cref="EvictOutside"/>.</summary>
    private readonly List<long> _evicted = [];

    public DiffLineRenderer(double fontSize)
    {
        float size = (float)Math.Clamp(double.IsFinite(fontSize) ? fontSize : 12, 8, 32);
        _text = NewFormat(size, CanvasWordWrapping.NoWrap);
        _clipText = NewFormat(size, CanvasWordWrapping.NoWrap);
        _clipText.Options = CanvasDrawTextOptions.Clip;
        _wrap = NewFormat(size, CanvasWordWrapping.Character);
        _wrap.VerticalAlignment = CanvasVerticalAlignment.Top;
        _number = NewFormat(size - 1, CanvasWordWrapping.NoWrap);
        _number.HorizontalAlignment = CanvasHorizontalAlignment.Right;
        _hunk = NewFormat(size - 1, CanvasWordWrapping.NoWrap);
        _hunk.TrimmingGranularity = CanvasTextTrimmingGranularity.Character;
        _hunk.TrimmingSign = CanvasTrimmingSign.Ellipsis;
        _button = NewFormat(size - 1, CanvasWordWrapping.NoWrap);
        _button.HorizontalAlignment = CanvasHorizontalAlignment.Center;

        // One column of the monospaced font, measured once.
        using (var probe = new CanvasTextLayout(CanvasDevice.GetSharedDevice(), "0000000000", _text, 10_000, 100))
            Metrics = new DiffMetrics(size, probe.LayoutBounds.Width / 10);
        HunkCharWidth = (float)(Metrics.CharWidth * (size - 1) / size);

        float tab = (float)(DiffRowPaint.TabWidth * Metrics.CharWidth);
        foreach (CanvasTextFormat format in new[] { _text, _clipText, _wrap })
            format.IncrementalTabStop = tab;
        float spacing = (float)Metrics.WrapLineHeight;
        _wrap.LineSpacingMode = CanvasLineSpacingMode.Uniform;
        _wrap.LineSpacing = spacing;
        _wrap.LineSpacingBaseline = spacing * 0.8f;
    }

    /// <summary>The sizes at this font size and the measured column width.</summary>
    public DiffMetrics Metrics { get; }

    /// <summary>The layouts kept now (QA and tests).</summary>
    internal int CachedLayouts => _layouts.Count;

    /// <summary>A row's layout key: its index and its side (0 a unified row, 1 a Split old line, 2 a Split new line).</summary>
    public static long Key(int row, int side) => (long)row * 3 + side;

    /// <summary>How many lines <paramref name="text"/> (a non-ASCII display text) takes wrapped at
    /// <paramref name="columns"/>, laid out as the wrapped draw lays it out. Not a draw call: the layout build asks it,
    /// outside any frame.</summary>
    public int MeasureLines(string text, int columns)
    {
        using var layout = new CanvasTextLayout(
            CanvasDevice.GetSharedDevice(), text, _wrap, (float)Metrics.WrapWidth(columns), 1_000_000);
        return Math.Max(1, layout.LineCount);
    }

    /// <summary>A hunk header: its blue band across the row with its edges, and its range text from the left, cut
    /// before the buttons' <paramref name="trailing"/> width.</summary>
    public void DrawHunk(CanvasDrawingSession ds, DiffRow row, float top, float height, float width, float trailing)
    {
        DiffPalette palette = DiffPalette.Current;
        ds.FillRectangle(0, top, width, height, palette.HunkFill);
        ds.FillRectangle(0, top, width, 1, palette.HunkEdge);
        ds.FillRectangle(0, top + height - 1, width, 1, palette.HunkEdge);
        float textWidth = width - 2 * HunkTextInset - trailing;
        if (textWidth > 1)
            ds.DrawText(row.Paint.DisplayText, new Rect(HunkTextInset, top, textWidth, height), palette.HunkText, _hunk);
    }

    /// <summary>The width of one column of the hunk header's font (its buttons' labels are measured in it).</summary>
    public float HunkCharWidth { get; }

    /// <summary>A hunk header's button: its capsule in <paramref name="fill"/> (a hover adds the hover fill) and its
    /// label centred; dimmed while <paramref name="enabled"/> is false (a write runs).</summary>
    public void DrawHunkButton(CanvasDrawingSession ds, string label, Rect rect, Color fill, bool hover, bool enabled)
    {
        DiffPalette palette = DiffPalette.Current;
        float radius = (float)rect.Height / 2;
        ds.FillRoundedRectangle(rect, radius, radius, fill);
        if (hover && enabled)
            ds.FillRoundedRectangle(rect, radius, radius, palette.Hover);
        ds.DrawText(label, rect, enabled ? palette.Text : palette.LineNumber, _button);
    }

    /// <summary>A selected row's edge: a thin accent bar at its left.</summary>
    public void DrawSelectionEdge(CanvasDrawingSession ds, float top, float height) =>
        ds.FillRectangle(0, top, 2, height, DiffPalette.Current.SelectionEdge);

    /// <summary>
    /// A line in <paramref name="cell"/>: its band, <paramref name="first"/> and <paramref name="second"/> numbers (null
    /// for none), its sign, its changed part, find in file's <paramref name="found"/> matches and its text, one line high
    /// (<see cref="DiffMetrics.LineHeight"/>) or wrapped in <paramref name="height"/> when the cell wraps;
    /// <paramref name="key"/> names its layout (<see cref="Key"/>). A <paramref name="selected"/> line gets the
    /// selection's fill over its band.
    /// </summary>
    public void DrawLine(
        CanvasDrawingSession ds, long key, DiffRow row, string? first, string? second, in DiffCell cell, float top,
        float height, in DiffFoundSlice found, bool selected = false)
    {
        DiffPalette palette = DiffPalette.Current;
        DiffMetrics m = Metrics;
        float lineHeight = (float)m.LineHeight;
        bool added = row.Kind == DiffRowKind.Added;
        bool removed = row.Kind == DiffRowKind.Removed;
        if (added || removed)
            ds.FillRectangle(cell.Left, top, cell.Right - cell.Left, height, added ? palette.AddedFill : palette.RemovedFill);
        if (selected)
            ds.FillRectangle(cell.Left, top, cell.Right - cell.Left, height, palette.Selection);

        float gutter = float.IsNaN(cell.SecondNumberX) ? cell.SignX - cell.NumberX : cell.SecondNumberX - cell.NumberX;
        if (first is not null)
            DrawNumber(ds, first, cell.NumberX, top, gutter, lineHeight, palette);
        if (second is not null && !float.IsNaN(cell.SecondNumberX))
            DrawNumber(ds, second, cell.SecondNumberX, top, gutter, lineHeight, palette);
        if (added || removed)
        {
            ds.DrawText(
                added ? AddedSign : RemovedSign, new Rect(cell.SignX + 4, top, m.SignWidth, lineHeight),
                added ? palette.AddedSign : palette.RemovedSign, _text);
        }

        DiffRowPaint paint = row.Paint;
        if (cell.WrapWidth <= 0 && paint.IsMonospace)
            DrawPieces(ds, row.Kind, paint, cell, top, height, palette, found);
        else
            DrawLayout(ds, key, row.Kind, paint, row.Tokens, row.Emphasis, cell, top, height, palette, found);
    }

    /// <summary>
    /// A line without a band or a sign (the blame's): <paramref name="number"/> right-aligned in the cell's number gutter
    /// (<see cref="DiffCell.NumberX"/> to <see cref="DiffCell.SignX"/>) and <paramref name="paint"/>'s text in
    /// <paramref name="tokens"/>' colours at <see cref="DiffCell.TextX"/>, one line high or wrapped in
    /// <paramref name="height"/> when the cell wraps; <paramref name="key"/> names its layout (<see cref="Key"/>).
    /// </summary>
    public void DrawText(
        CanvasDrawingSession ds, long key, DiffRowPaint paint, IReadOnlyList<SyntaxToken> tokens, string number,
        in DiffCell cell, float top, float height)
    {
        DiffPalette palette = DiffPalette.Current;
        DrawNumber(ds, number, cell.NumberX, top, cell.SignX - cell.NumberX, (float)Metrics.LineHeight, palette);
        if (cell.WrapWidth <= 0 && paint.IsMonospace)
            DrawPieces(ds, DiffRowKind.Context, paint, cell, top, height, palette, default);
        else
            DrawLayout(ds, key, DiffRowKind.Context, paint, tokens, null, cell, top, height, palette, default);
    }

    /// <summary>Split's line between its halves.</summary>
    public void DrawSeparator(CanvasDrawingSession ds, float x, float top, float height) =>
        ds.FillRectangle(x - 0.5f, top, 1, height, DiffPalette.Current.Separator);

    /// <summary>Disposes the layouts of the rows outside <paramref name="first"/> - <paramref name="margin"/> to
    /// <paramref name="last"/> + <paramref name="margin"/> (end of a draw). Allocates nothing once its list has grown.</summary>
    public void EvictOutside(int first, int last, int margin)
    {
        if (_layouts.Count <= (last - first + 1) * 2 + 2 * margin)
            return;
        long low = Key(Math.Max(0, first - margin), 0);
        long high = Key(last + margin, 2);
        foreach (KeyValuePair<long, CachedLayout> entry in _layouts)
        {
            if (entry.Key < low || entry.Key > high)
                _evicted.Add(entry.Key);
        }

        foreach (long key in _evicted)
        {
            if (_layouts.Remove(key, out CachedLayout? gone))
                gone.Layout.Dispose();
        }

        _evicted.Clear();
    }

    /// <summary>Drops every layout (another mode, wrap, width, font or device; an unload).</summary>
    public void ResetLayouts()
    {
        foreach (CachedLayout cached in _layouts.Values)
            cached.Layout.Dispose();
        _layouts.Clear();
    }

    public void Dispose()
    {
        ResetLayouts();
        _text.Dispose();
        _clipText.Dispose();
        _wrap.Dispose();
        _number.Dispose();
        _hunk.Dispose();
        _button.Dispose();
    }

    private void DrawNumber(
        CanvasDrawingSession ds, string number, float x, float top, float gutter, float lineHeight, DiffPalette palette)
    {
        float width = gutter - 8;
        if (width > 1)
            ds.DrawText(number, new Rect(x, top, width, lineHeight), palette.LineNumber, _number);
    }

    /// <summary>A monospaced line: the changed part's mark, the matches' marks, then each coloured piece at its column,
    /// those outside the cell skipped (Split cuts the last one at the half's edge).</summary>
    private void DrawPieces(
        CanvasDrawingSession ds, DiffRowKind kind, DiffRowPaint paint, in DiffCell cell, float top, float height,
        DiffPalette palette, in DiffFoundSlice found)
    {
        float cw = (float)Metrics.CharWidth;
        float lineHeight = (float)Metrics.LineHeight;
        float right = cell.Right;
        if (paint.EmphasisColumns is { } marked)
        {
            float x = cell.TextX + marked.Start * cw;
            float end = Math.Min(right, x + marked.Length * cw);
            if (end > x && end > cell.Left)
            {
                ds.FillRoundedRectangle(
                    x, top + 1, end - x, height - 2, 2, 2,
                    kind == DiffRowKind.Added ? palette.AddedEmphasis : palette.RemovedEmphasis);
            }
        }

        if (!found.IsEmpty)
        {
            DiffSearchMatch[] matches = found.Matches!;
            for (int i = found.From; i < found.To; i++)
            {
                if (matches[i].Columns is not { } columns)
                    continue;
                float x = cell.TextX + columns.Start * cw;
                float end = Math.Min(right, x + columns.Length * cw);
                if (end > x && end > cell.Left && x < right)
                {
                    ds.FillRoundedRectangle(
                        x, top + 1, end - x, height - 2, 2, 2, i == found.Current ? palette.FindCurrent : palette.FindMatch);
                }
            }
        }

        DiffPaintPiece[] pieces = paint.Pieces;
        Color[] colors = palette.Tokens;
        for (int i = 0; i < pieces.Length; i++)
        {
            DiffPaintPiece piece = pieces[i];
            float x = cell.TextX + piece.Column * cw;
            float width = piece.Text.Length * cw;
            if (x >= right || x + width <= cell.Left)
                continue;
            if (cell.Clip)
            {
                // Cut at the half's edge.
                ds.DrawText(piece.Text, new Rect(x, top, Math.Min(width + cw, right - x), lineHeight),
                    colors[(int)piece.Kind], _clipText);
            }
            else
            {
                ds.DrawText(piece.Text, new Rect(x, top, width + cw, lineHeight), colors[(int)piece.Kind], _text);
            }
        }

        if (paint.IsCut)
        {
            float x = cell.TextX + paint.TextColumns * cw;
            float width = LongLine.Mark.Length * cw;
            if (x < right && x + width > cell.Left)
            {
                if (cell.Clip)
                {
                    ds.DrawText(LongLine.Mark, new Rect(x, top, Math.Min(width + cw, right - x), lineHeight),
                        palette.LineNumber, _clipText);
                }
                else
                {
                    ds.DrawText(LongLine.Mark, new Rect(x, top, width + cw, lineHeight), palette.LineNumber, _text);
                }
            }
        }
    }

    /// <summary>A line drawn from its text layout (wrapped, or not printable ASCII): its changed part's mark from the
    /// layout's regions, the matches' marks from theirs (<see cref="FoundRegions"/>), then the layout with its token
    /// colours.</summary>
    private void DrawLayout(
        CanvasDrawingSession ds, long key, DiffRowKind kind, DiffRowPaint paint, IReadOnlyList<SyntaxToken> tokens,
        DiffTextRange? emphasis, in DiffCell cell, float top, float height, DiffPalette palette, in DiffFoundSlice found)
    {
        CachedLayout cached = LayoutFor(ds, key, paint, tokens, emphasis, cell, height);
        bool wraps = cell.WrapWidth > 0;
        float y = wraps ? top + (float)Metrics.WrapPadding / 2 : top;
        if (cached.Emphasis is { } regions)
        {
            Color fill = kind == DiffRowKind.Added ? palette.AddedEmphasis : palette.RemovedEmphasis;
            for (int i = 0; i < regions.Length; i++)
            {
                Rect region = regions[i];
                float x = cell.TextX + (float)region.X;
                float end = Math.Min(cell.Right, x + (float)region.Width);
                if (end <= x)
                    continue;
                if (wraps)
                    ds.FillRoundedRectangle(x, y + (float)region.Y, end - x, (float)region.Height, 2, 2, fill);
                else
                    ds.FillRoundedRectangle(x, top + 1, end - x, height - 2, 2, 2, fill);
            }
        }

        if (!found.IsEmpty)
        {
            FoundRegions(cached, found);
            Rect[] marks = cached.FoundRegions!;
            int[] owners = cached.FoundOwners!;
            for (int i = 0; i < marks.Length; i++)
            {
                Rect region = marks[i];
                float x = cell.TextX + (float)region.X;
                float end = Math.Min(cell.Right, x + (float)region.Width);
                if (end <= x)
                    continue;
                Color fill = owners[i] == found.Current ? palette.FindCurrent : palette.FindMatch;
                if (wraps)
                    ds.FillRoundedRectangle(x, y + (float)region.Y, end - x, (float)region.Height, 2, 2, fill);
                else
                    ds.FillRoundedRectangle(x, top + 1, end - x, height - 2, 2, 2, fill);
            }
        }

        ds.DrawTextLayout(cached.Layout, cell.TextX, y, palette.Text);
    }

    /// <summary>The character regions of <paramref name="found"/>'s matches in <paramref name="cached"/>'s layout (those
    /// past its text left out), each with the index of its match; made once per search result (its token), so a scroll
    /// or a move to another match allocates nothing.</summary>
    private static void FoundRegions(CachedLayout cached, in DiffFoundSlice found)
    {
        if (cached.FoundToken == found.Token && cached.FoundFrom == found.From && cached.FoundRegions is not null)
            return;
        var regions = new List<Rect>();
        var owners = new List<int>();
        int length = cached.TextLength;
        DiffSearchMatch[] matches = found.Matches!;
        for (int i = found.From; i < found.To; i++)
        {
            DiffTextRange range = matches[i].Range;
            int start = Math.Min(range.Start, length);
            int end = Math.Min(range.End, length);
            if (end <= start)
                continue;
            foreach (CanvasTextLayoutRegion region in cached.Layout.GetCharacterRegions(start, end - start))
            {
                regions.Add(region.LayoutBounds);
                owners.Add(i);
            }
        }

        cached.FoundRegions = [.. regions];
        cached.FoundOwners = [.. owners];
        cached.FoundToken = found.Token;
        cached.FoundFrom = found.From;
    }

    /// <summary>The row's layout, made on its first draw: its display text in the cell's format and size (cut at a
    /// Split half's edge), its tokens coloured, and its changed part's regions; a cut line's mark after its text in the
    /// line numbers' colour (tokens, the changed part and matches stop at the text's end).</summary>
    private CachedLayout LayoutFor(
        CanvasDrawingSession ds, long key, DiffRowPaint paint, IReadOnlyList<SyntaxToken> tokens, DiffTextRange? changed,
        in DiffCell cell, float height)
    {
        if (_layouts.TryGetValue(key, out CachedLayout? cached))
            return cached;
        string text = paint.DisplayText;
        bool wraps = cell.WrapWidth > 0;
        float width = wraps
            ? cell.WrapWidth
            : cell.Clip
                ? Math.Max(1, cell.Right - cell.TextX)
                : (float)((paint.Columns + 2) * Metrics.CharWidth * 2);
        float layoutHeight = wraps ? Math.Max(1, height - (float)Metrics.WrapPadding) : (float)Metrics.LineHeight;
        var layout = new CanvasTextLayout(
            ds, paint.IsCut ? text + LongLine.Mark : text, wraps ? _wrap : _text, width, layoutHeight);
        if (cell.Clip)
            layout.Options = CanvasDrawTextOptions.Clip;
        if (paint.IsCut)
        {
            // A row measured without the mark (the diff table's wrap heights) hides a mark that wraps past its height
            // rather than draw over the next row.
            bool overflows = wraps && layout.LineCount * Metrics.WrapLineHeight > layoutHeight + 0.5;
            layout.SetColor(
                text.Length, LongLine.Mark.Length, overflows ? Color.FromArgb(0, 0, 0, 0) : DiffPalette.Current.LineNumber);
        }

        Color[] colors = DiffPalette.Current.Tokens;
        foreach (SyntaxToken token in tokens)
        {
            int start = Math.Clamp(token.Start, 0, text.Length);
            int end = Math.Clamp(token.Start + token.Length, start, text.Length);
            if (end > start && token.Kind != TokenKind.Plain)
                layout.SetColor(start, end - start, colors[(int)token.Kind]);
        }

        Rect[]? emphasis = null;
        if (changed is { } range && range.Start >= 0 && range.End <= text.Length && range.Length > 0)
            emphasis = Array.ConvertAll(layout.GetCharacterRegions(range.Start, range.Length), region => region.LayoutBounds);
        cached = new CachedLayout(layout, emphasis, text.Length);
        _layouts[key] = cached;
        return cached;
    }

    private static CanvasTextFormat NewFormat(float size, CanvasWordWrapping wrapping) => new()
    {
        FontFamily = CodeFont,
        FontSize = size,
        WordWrapping = wrapping,
        VerticalAlignment = CanvasVerticalAlignment.Center,
    };

    /// <summary>A row's text layout, its changed part's regions (layout coordinates) and its text's length; and the
    /// regions of find in file's matches, with each one's match index, for the search result <see cref="FoundToken"/>
    /// (its first match <see cref="FoundFrom"/>).</summary>
    private sealed record CachedLayout(CanvasTextLayout Layout, Rect[]? Emphasis, int TextLength)
    {
        public Rect[]? FoundRegions { get; set; }

        public int[]? FoundOwners { get; set; }

        public int FoundToken { get; set; } = -1;

        public int FoundFrom { get; set; } = -1;
    }
}
