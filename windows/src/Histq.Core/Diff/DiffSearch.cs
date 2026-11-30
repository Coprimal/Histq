// The open file's find in file (Ctrl+F while a diff shows): the matches of a query in the lines the diff shows in its
// mode (Diff, Split or Full file), cards in order, top row first, found off the UI thread; the "3 of 12" summary; and
// next / previous with wrap-around. Ported from App/Diff/DiffSearch.swift at 368befe (DiffSearchMatch, find, ranges,
// summary, next, previous). As there, the search is case-insensitive and diacritic-sensitive ("É" finds "é", "e" does
// not find "é"), on each line's text, non-overlapping; hunk headers are not searched, and a Split context line counts
// once (on its old half; the table marks both halves), so Diff and Split find as many matches, and Full file finds at
// least as many as Diff (it shows every line of the file). Here the case folding is ordinal (simple case mapping, the
// same on every machine) where NSString also folds canonically equivalent sequences.
//
// New here: each match also carries its columns in a monospaced row (tabs expanded, DiffRowPaint), so the table draws
// its mark from two numbers, with no text layout.
namespace Histq.Core;

/// <summary>Which text of a table row a match is in: a unified row's line, or a Split pair's old or new line.</summary>
public enum DiffTextColumn
{
    Unified,
    Old,
    New,
}

/// <summary>One match: in the card of <see cref="Side"/>, table row <see cref="Row"/>
/// (<see cref="DiffSection.TableRows"/>), a part <see cref="Range"/> (UTF-16) of the line on <see cref="Column"/>; with
/// its columns when the row is drawn monospaced (<see cref="DiffRowPaint.IsMonospace"/>, tabs expanded; null otherwise,
/// or when it starts past the drawn text).</summary>
public readonly record struct DiffSearchMatch(
    DiffSide Side, int Row, DiffTextColumn Column, DiffTextRange Range, DiffTextRange? Columns);

/// <summary>The matches of one search, cards in order, top row first (old half before new), and whether there were
/// more than <see cref="DiffSearch.Limit"/>.</summary>
public sealed record DiffSearchResult(DiffSearchMatch[] Matches, bool Capped)
{
    public static DiffSearchResult Empty { get; } = new([], false);
}

/// <summary>Finds a query in a diff's rows and moves between the matches.</summary>
public static class DiffSearch
{
    /// <summary>The most matches kept: a one-letter query in a big file finds hundreds of thousands.</summary>
    public const int Limit = 10_000;

    /// <summary>
    /// The matches of <paramref name="query"/> in <paramref name="sections"/>' rows in <paramref name="mode"/>, cards in
    /// order, top row first (a Split pair's old line before its new one), at most <see cref="Limit"/>. Empty for an empty
    /// query. Cancelled (<paramref name="ct"/>), it returns <see cref="DiffSearchResult.Empty"/>. Any thread.
    /// </summary>
    public static DiffSearchResult Find(
        string query, IReadOnlyList<DiffSection> sections, DiffMode mode, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(sections);
        if (query.Length == 0)
        {
            return DiffSearchResult.Empty;
        }

        var found = new List<DiffSearchMatch>();
        foreach (var section in sections)
        {
            var rows = section.TableRows(mode);
            for (var index = 0; index < rows.Count; index++)
            {
                if (index % 1024 == 0 && ct.IsCancellationRequested)
                {
                    return DiffSearchResult.Empty;
                }

                var row = rows[index];
                bool capped;
                if (row.Single is { } single)
                {
                    capped = single.IsLine && !Add(found, query, section.Side, index, DiffTextColumn.Unified, single);
                }
                else
                {
                    capped = (row.Old is { } old && !Add(found, query, section.Side, index, DiffTextColumn.Old, old))
                        || (row.New is { } added && row.Old?.Kind != DiffRowKind.Context
                            && !Add(found, query, section.Side, index, DiffTextColumn.New, added));
                }

                if (capped)
                {
                    return new DiffSearchResult([.. found], true);
                }
            }
        }

        return new DiffSearchResult([.. found], false);
    }

    /// <summary>Each place of <paramref name="query"/> in <paramref name="text"/>: case-insensitive (ordinal), not
    /// overlapping, as UTF-16 ranges. None for an empty query.</summary>
    public static List<DiffTextRange> Ranges(string query, string text)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(text);
        var ranges = new List<DiffTextRange>();
        if (query.Length == 0)
        {
            return ranges;
        }

        var start = 0;
        while (start <= text.Length - query.Length)
        {
            var at = text.AsSpan(start).IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                break;
            }

            ranges.Add(new DiffTextRange(start + at, query.Length));
            start += at + query.Length;
        }

        return ranges;
    }

    /// <summary>Enter, the down button: the match after <paramref name="current"/>, from the last to the first; the
    /// first when none is current. -1 without matches.</summary>
    public static int Next(int? current, int count) =>
        count <= 0 ? -1 : current is { } at && at >= 0 && at < count ? (at + 1) % count : 0;

    /// <summary>Shift+Enter, the up button: the match before <paramref name="current"/>, from the first to the last;
    /// the last when none is current. -1 without matches.</summary>
    public static int Previous(int? current, int count) =>
        count <= 0 ? -1 : current is { } at && at >= 0 && at < count ? (at - 1 + count) % count : count - 1;

    /// <summary>"3 of 12" ("+" after the count when capped), "No results" once a search of the query found none
    /// (<paramref name="fresh"/>), or nothing without a query or while it is being searched.</summary>
    public static string Summary(string query, int count, int? current, bool capped, bool fresh)
    {
        if (string.IsNullOrEmpty(query))
        {
            return string.Empty;
        }

        if (count == 0)
        {
            return fresh ? "No results" : string.Empty;
        }

        var shown = current is { } at && at >= 0 && at < count ? at + 1 : 0;
        return string.Create(System.Globalization.CultureInfo.CurrentCulture, $"{shown} of {count}{(capped ? "+" : "")}");
    }

    /// <summary>The first index in <paramref name="matches"/>[<paramref name="start"/>..<paramref name="end"/>) (sorted
    /// by row) whose row is <paramref name="row"/> or after it; <paramref name="end"/> for none. Allocates nothing (the
    /// table's draw asks it per row).</summary>
    public static int FirstAtOrAfter(DiffSearchMatch[] matches, int start, int end, int row)
    {
        ArgumentNullException.ThrowIfNull(matches);
        var low = start;
        var high = end;
        while (low < high)
        {
            var middle = low + ((high - low) / 2);
            if (matches[middle].Row < row)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>The matches of <paramref name="side"/>'s card: its first index in <paramref name="matches"/> and how many
    /// (a card's matches are together, in card order).</summary>
    public static (int Start, int Count) OfSide(DiffSearchMatch[] matches, DiffSide side)
    {
        ArgumentNullException.ThrowIfNull(matches);
        var start = Array.FindIndex(matches, match => match.Side == side);
        if (start < 0)
        {
            return (0, 0);
        }

        var end = start;
        while (end < matches.Length && matches[end].Side == side)
        {
            end++;
        }

        return (start, end - start);
    }

    /// <summary>Adds each match of <paramref name="query"/> in <paramref name="row"/>'s text; false when the
    /// <see cref="Limit"/> was reached with one more to add.</summary>
    private static bool Add(
        List<DiffSearchMatch> found, string query, DiffSide side, int index, DiffTextColumn column, DiffRow row)
    {
        var ranges = Ranges(query, row.Text);
        if (ranges.Count == 0)
        {
            return true;
        }

        var paint = row.Paint;
        var display = paint.IsMonospace ? paint.DisplayText : null;
        var at = 0;
        var columnAt = 0;
        foreach (var range in ranges)
        {
            if (found.Count == Limit)
            {
                return false;
            }

            DiffTextRange? columns = null;
            if (display is not null && range.Start < display.Length)
            {
                var startColumn = Advance(display, ref at, ref columnAt, range.Start);
                var endColumn = Advance(display, ref at, ref columnAt, Math.Min(range.End, display.Length));
                columns = new DiffTextRange(startColumn, endColumn - startColumn);
            }

            found.Add(new DiffSearchMatch(side, index, column, range, columns));
        }

        return true;
    }

    /// <summary>The column of <paramref name="offset"/> in a monospaced <paramref name="text"/>, walking on from
    /// <paramref name="at"/> (whose column is <paramref name="column"/>), tabs to the next stop of
    /// <see cref="DiffRowPaint.TabWidth"/>.</summary>
    private static int Advance(string text, ref int at, ref int column, int offset)
    {
        for (; at < offset; at++)
        {
            column += text[at] == '\t' ? DiffRowPaint.TabWidth - (column % DiffRowPaint.TabWidth) : 1;
        }

        return column;
    }
}
