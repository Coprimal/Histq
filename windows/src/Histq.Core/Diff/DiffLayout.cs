// Where the diff table's rows are: each row's height (a line's, a hunk header's, a wrapped line's) summed into prefix
// tops, so a scroll offset finds its row by binary search (O(log n)) and a row its top in O(1), whatever the heights;
// the code font's sizes; how many lines a wrapped line takes; and the Previous / Next Change targets. Ported from
// DiffLineTable.swift (DiffLayout.Metrics, wrapWidth, wrappedLines, wrappedHeight: 654-797; jump, scroll(toRow:):
// 740-776) at fa39b0c, where NSTableView keeps the row heights.
namespace Histq.Core;

/// <summary>
/// The diff table's sizes at one code font size (codeFontSize, kept between 8 and 32) with
/// <see cref="CharWidth"/>, the measured advance of one column of the monospaced font: a line row is 18 epx at 12, a
/// hunk header 36 (room for its buttons), a wrapped line 15 per line plus <see cref="WrapPadding"/>, the sign gutter 16.
/// </summary>
public sealed record DiffMetrics
{
    /// <summary>Room kept after the text at the trailing edge.</summary>
    public const double TrailingPadding = 8;

    public DiffMetrics(double fontSize, double charWidth)
    {
        FontSize = Math.Clamp(double.IsFinite(fontSize) ? fontSize : 12, 8, 32);
        CharWidth = double.IsFinite(charWidth) && charWidth > 0 ? charWidth : FontSize * 0.6;
    }

    public double FontSize { get; }

    public double CharWidth { get; }

    /// <summary>One line's row: 18 at 12.</summary>
    public double LineHeight => Round(FontSize * 1.5);

    /// <summary>A hunk header's row: 36 at 12.</summary>
    public double HunkHeight => Math.Max(36, LineHeight + 18);

    /// <summary>A wrapped row of n lines is n × this + <see cref="WrapPadding"/> high (one line: <see cref="LineHeight"/>).</summary>
    public double WrapLineHeight => Round(FontSize * 1.25);

    public double WrapPadding => LineHeight - WrapLineHeight;

    /// <summary>The <c>+</c>/<c>−</c> gutter: 16 at 12.</summary>
    public double SignWidth => Round(16 * FontSize / 12);

    /// <summary>A number gutter's width for line numbers up to <paramref name="largestLine"/> (at least 3 digits).</summary>
    public double NumberWidth(int largestLine) =>
        Math.Max(3, Math.Max(0, largestLine).ToString(System.Globalization.CultureInfo.InvariantCulture).Length)
            * CharWidth + 14;

    /// <summary>The columns a wrapped text gets in <paramref name="room"/> epx (the row's text area): whole columns,
    /// less <see cref="TrailingPadding"/>, at least one.</summary>
    public int WrapColumns(double room) =>
        double.IsFinite(room) ? (int)Math.Clamp(Math.Floor((room - TrailingPadding) / CharWidth), 1, 100_000) : 1;

    /// <summary>The width a text wrapped at <paramref name="columns"/> is laid out in: a little over, so the last
    /// column always fits.</summary>
    public double WrapWidth(int columns) => Math.Max(1, columns) * CharWidth + 0.5;

    /// <summary>A row's height with <paramref name="lines"/> wrapped lines.</summary>
    public double WrappedHeight(int lines) => Math.Max(LineHeight, Math.Max(1, lines) * WrapLineHeight + WrapPadding);

    /// <summary>Swift's <c>rounded()</c>: half away from zero.</summary>
    private static double Round(double value) => Math.Round(value, MidpointRounding.AwayFromZero);
}

/// <summary>How many lines a text takes wrapped at a number of columns.</summary>
public static class DiffWrap
{
    /// <summary>
    /// The lines <paramref name="text"/> (a paint record's display text) takes wrapped at <paramref name="columns"/>,
    /// counted by columns with tabs to the next stop, which is how a monospaced font lays out printable ASCII; null
    /// when it has another character (the caller measures it). An empty text is one line.
    /// </summary>
    public static int? AsciiLines(string text, int columns)
    {
        columns = Math.Max(1, columns);
        var lines = 1;
        var column = 0;
        foreach (var c in text)
        {
            if (c != '\t' && c is < ' ' or > '~')
            {
                return null;
            }

            var advance = c == '\t' ? DiffRowPaint.TabWidth - column % DiffRowPaint.TabWidth : 1;
            if (column + advance > columns && column > 0)
            {
                lines++;
                column = 0;
                advance = c == '\t' ? DiffRowPaint.TabWidth : 1;
            }

            column += advance;
        }

        return lines;
    }

    /// <summary>
    /// About the lines <paramref name="text"/> takes wrapped at <paramref name="columns"/>, for a row not measured yet
    /// (DiffWrapMeasure.guessed in DiffLineTable.swift at d4ecc67, 6f6274e): a tab takes a whole stop, printable ASCII
    /// and Latin up to U+024F one column, any other character 1.7 columns (2.3 past the BMP: CJK, then emoji), each
    /// line a wide character short. Leans high: a row a little too tall cuts no text.
    /// </summary>
    public static int GuessedLines(string text, int columns)
    {
        columns = Math.Max(1, columns);
        var width = 0.0;
        for (var index = 0; index < text.Length; index++)
        {
            var c = text[index];
            if (c == '\t')
            {
                width += DiffRowPaint.TabWidth;
            }
            else if (char.IsHighSurrogate(c) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]))
            {
                width += 2.3;
                index++;
            }
            else
            {
                width += c <= 'ɏ' ? 1 : 1.7;
            }
        }

        return width <= columns ? 1 : (int)Math.Ceiling(width / Math.Max(1, columns - 1.7));
    }
}

/// <summary>
/// The rows a diff table keeps in place when its rows are read again (DiffTableController.heldRow and showsSame in
/// DiffLineTable.swift at d4ecc67, 93951ad): a quiet reload after a stage, or another read of the same file.
/// </summary>
public static class DiffHold
{
    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> show the same text, whatever their line numbers and
    /// band (staging a line changes both, and the hunk headers' text: any two headers are the same).</summary>
    public static bool ShowsSame(DiffTableRow a, DiffTableRow b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Single is { } one)
        {
            return b.Single is { } other && one.IsLine == other.IsLine
                && (!one.IsLine || string.Equals(one.Text, other.Text, StringComparison.Ordinal));
        }

        return b.IsPair && string.Equals(a.Old?.Text, b.Old?.Text, StringComparison.Ordinal)
            && string.Equals(a.New?.Text, b.New?.Text, StringComparison.Ordinal);
    }

    /// <summary>
    /// Where the first of <paramref name="onScreen"/> (rows of <paramref name="oldRows"/> with their top below the
    /// viewport's top, the ones cut at the top last) still in <paramref name="rows"/> is now, with its y: the rows
    /// before the first change and after the last one are the same; between them a row is found by its text and the
    /// next two rows' (nearest its old place when they repeat). When the rows on screen were only taken out (their
    /// hunk was staged), the row that took their place, at the top; null when they are gone otherwise.
    /// </summary>
    public static (int Row, double Y)? HeldRow(
        IReadOnlyList<(int Row, double Y)> onScreen, IReadOnlyList<DiffTableRow> oldRows, IReadOnlyList<DiffTableRow> rows)
    {
        ArgumentNullException.ThrowIfNull(onScreen);
        ArgumentNullException.ThrowIfNull(oldRows);
        ArgumentNullException.ThrowIfNull(rows);
        if (onScreen.Count == 0 || rows.Count == 0)
        {
            return null;
        }

        var shared = Math.Min(oldRows.Count, rows.Count);
        var before = 0;
        while (before < shared && ShowsSame(oldRows[before], rows[before]))
        {
            before++;
        }

        var after = 0;
        while (after < shared - before && ShowsSame(oldRows[oldRows.Count - 1 - after], rows[rows.Count - 1 - after]))
        {
            after++;
        }

        foreach (var (row, y) in onScreen)
        {
            if (row < before)
            {
                return (row, y);
            }

            if (row >= oldRows.Count - after && row < oldRows.Count)
            {
                return (row + rows.Count - oldRows.Count, y);
            }
        }

        var end = rows.Count - after;
        if (end <= before)
        {
            return (Math.Min(before, rows.Count - 1), 0);
        }

        // A few rows only: each one reads the whole changed part.
        (int Row, double Y)? nearest = null;
        foreach (var (row, y) in onScreen.Take(8))
        {
            if (row < 0 || row + 2 >= oldRows.Count)
            {
                continue;
            }

            var found = new List<int>();
            for (var index = before; index < end; index++)
            {
                if (index + 2 < rows.Count && ShowsSame(oldRows[row], rows[index])
                    && ShowsSame(oldRows[row + 1], rows[index + 1]) && ShowsSame(oldRows[row + 2], rows[index + 2]))
                {
                    found.Add(index);
                }
            }

            // Text that repeats (closing braces) may be another place's.
            if (found.Count == 1)
            {
                return (found[0], y);
            }

            if (nearest is null && found.Count > 0)
            {
                nearest = (found.MinBy(index => Math.Abs(index - row)), y);
            }
        }

        return nearest;
    }
}

/// <summary>Columns and UTF-16 offsets of a monospaced line (printable ASCII and tabs, a tab to the next stop of
/// <see cref="DiffRowPaint.TabWidth"/>): a text selection's ends and marks in the diff table.</summary>
public static class DiffTextColumns
{
    /// <summary>The column <paramref name="offset"/> (clamped to the text) starts at.</summary>
    public static int ColumnOf(string text, int offset)
    {
        ArgumentNullException.ThrowIfNull(text);
        offset = Math.Clamp(offset, 0, text.Length);
        var column = 0;
        for (var index = 0; index < offset; index++)
        {
            column += text[index] == '\t' ? DiffRowPaint.TabWidth - column % DiffRowPaint.TabWidth : 1;
        }

        return column;
    }

    /// <summary>The offset nearest <paramref name="column"/> (a fractional column from the text's start): the boundary
    /// before a character when the column is in its first half, after it otherwise; 0 before the text, its length
    /// after it.</summary>
    public static int OffsetAt(string text, double column)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!(column > 0))
        {
            return 0;
        }

        var start = 0;
        for (var index = 0; index < text.Length; index++)
        {
            var end = start + (text[index] == '\t' ? DiffRowPaint.TabWidth - start % DiffRowPaint.TabWidth : 1);
            if (column < end)
            {
                return column < (start + end) / 2.0 ? index : index + 1;
            }

            start = end;
        }

        return text.Length;
    }
}

/// <summary>
/// The tops of a table's rows as prefix sums of their heights: <see cref="TopOf"/> in O(1), <see cref="RowAt"/> (the row
/// under an offset) by binary search. Heights come from a measure callback, once per build: a build for wrapped rows
/// asks each row's line count, a build for unwrapped rows only its kind. Immutable.
/// </summary>
public sealed class DiffLayout
{
    private readonly double[] _tops;

    /// <param name="count">The row count.</param>
    /// <param name="heightOf">Row i's height in epx (a non-finite or negative one counts as 0).</param>
    public DiffLayout(int count, Func<int, double> heightOf)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentNullException.ThrowIfNull(heightOf);
        _tops = new double[count + 1];
        for (var row = 0; row < count; row++)
        {
            var height = heightOf(row);
            _tops[row + 1] = _tops[row] + (double.IsFinite(height) && height > 0 ? height : 0);
        }
    }

    public static DiffLayout Empty { get; } = new(0, _ => 0);

    public int Count => _tops.Length - 1;

    /// <summary>Every row's height summed.</summary>
    public double TotalHeight => _tops[^1];

    /// <summary>
    /// The rows of <paramref name="rows"/> laid out with <paramref name="metrics"/>: a hunk header
    /// <see cref="DiffMetrics.HunkHeight"/>, a line <see cref="DiffMetrics.LineHeight"/>, or with
    /// <paramref name="wrapColumns"/> (null: no wrap) as many wrapped lines as its text takes (a pair: its taller side),
    /// non-ASCII text measured by <paramref name="measureLines"/> (display text, columns → lines).
    /// </summary>
    public static DiffLayout For(
        IReadOnlyList<DiffTableRow> rows, DiffMetrics metrics, int? wrapColumns, Func<string, int, int> measureLines)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(measureLines);
        var line = metrics.LineHeight;
        var hunk = metrics.HunkHeight;
        if (wrapColumns is not { } columns)
        {
            return new DiffLayout(rows.Count, index => rows[index].HunkHeader is null ? line : hunk);
        }

        int Lines(DiffRow? row) =>
            row is null ? 1 : DiffWrap.AsciiLines(row.Paint.MeasuredText, columns) ?? Math.Max(1, measureLines(row.Paint.MeasuredText, columns));

        return new DiffLayout(rows.Count, index =>
        {
            var row = rows[index];
            if (row.HunkHeader is not null)
            {
                return hunk;
            }

            var lines = row.Single is { } single
                ? Lines(single)
                : Math.Max(Lines(row.Old), ReferenceEquals(row.Old, row.New) ? 1 : Lines(row.New));
            return metrics.WrappedHeight(lines);
        });
    }

    /// <summary>The top of <paramref name="row"/> (0 to <see cref="Count"/>; <see cref="Count"/> is the bottom of the
    /// last row), clamped to that range.</summary>
    public double TopOf(int row) => _tops[Math.Clamp(row, 0, Count)];

    /// <summary>The height of <paramref name="row"/>; 0 outside the rows.</summary>
    public double HeightOf(int row) => row < 0 || row >= Count ? 0 : _tops[row + 1] - _tops[row];

    /// <summary>The row whose span holds <paramref name="offset"/> (a row's top is in it, its bottom in the next one);
    /// the first row above the top, the last one past the end; -1 when there is no row. O(log n).</summary>
    public int RowAt(double offset)
    {
        if (Count == 0)
        {
            return -1;
        }

        if (!(offset > 0))
        {
            return 0;
        }

        if (offset >= TotalHeight)
        {
            return Count - 1;
        }

        // The last row whose top is at or above the offset.
        int low = 0, high = Count - 1;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (_tops[middle] <= offset)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }
}

/// <summary>A Previous / Next Change press.</summary>
public enum DiffJumpDirection
{
    Previous,
    Next,
}

/// <summary>Previous / Next Change: the starts of the blocks of changed rows, and where a jump scrolls.</summary>
public static class DiffJump
{
    /// <summary>A jump leaves its change this many lines under the top.</summary>
    public const int LinesAbove = 3;

    /// <summary>The first row of each block of changed rows, in order.</summary>
    public static int[] ChangeStarts(IReadOnlyList<DiffTableRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var starts = new List<int>();
        for (var index = 0; index < rows.Count; index++)
        {
            if (rows[index].IsChange && (index == 0 || !rows[index - 1].IsChange))
            {
                starts.Add(index);
            }
        }

        return [.. starts];
    }

    /// <summary>
    /// The change a jump from scroll offset <paramref name="offset"/> goes to (DiffLineTable.swift's jump): the next
    /// block start whose top is below the anchor (<see cref="LinesAbove"/> lines under the top, where the last jump left
    /// its change), or the previous one above it; -1 when there is none that way. O(log n).
    /// </summary>
    public static int Target(
        IReadOnlyList<int> starts, DiffLayout layout, double offset, double lineHeight, DiffJumpDirection direction)
    {
        ArgumentNullException.ThrowIfNull(starts);
        ArgumentNullException.ThrowIfNull(layout);
        var anchor = offset + LinesAbove * lineHeight;
        if (direction == DiffJumpDirection.Next)
        {
            // The first start whose top is below anchor + 1.
            int low = 0, high = starts.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (layout.TopOf(starts[middle]) > anchor + 1)
                {
                    high = middle;
                }
                else
                {
                    low = middle + 1;
                }
            }

            return low < starts.Count ? starts[low] : -1;
        }

        // The last start whose top is above anchor - 1.
        int first = 0, last = starts.Count;
        while (first < last)
        {
            var middle = (first + last) / 2;
            if (layout.TopOf(starts[middle]) < anchor - 1)
            {
                first = middle + 1;
            }
            else
            {
                last = middle;
            }
        }

        return first > 0 ? starts[first - 1] : -1;
    }

    /// <summary>The offset that puts <paramref name="row"/> <see cref="LinesAbove"/> lines under the top (not above the
    /// first row; the caller clamps it to the end).</summary>
    public static double OffsetFor(DiffLayout layout, int row, double lineHeight)
    {
        ArgumentNullException.ThrowIfNull(layout);
        return Math.Max(0, layout.TopOf(row) - LinesAbove * lineHeight);
    }
}
