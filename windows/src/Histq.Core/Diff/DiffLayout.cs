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
