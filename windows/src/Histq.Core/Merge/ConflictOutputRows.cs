// The conflict editor's Output rows (Windows fallback C, 2026-12-04): one row per line of the merge's Output, its
// paint record made once, and a tick's or an edit's update that rebuilds only the rows whose lines changed. The view
// (Histq.App's ConflictOutputView) draws them; they live here so they are tested with the merge model.
using System.Globalization;

namespace Histq.Core;

/// <summary>One Output row: the merge's line (its terminator kept) and how it draws.</summary>
public readonly record struct ConflictOutputRow(string Source, DiffRowPaint Paint);

/// <summary>What <see cref="ConflictOutputRows.Update"/> changed: the old rows <c>First</c> to <c>OldEnd</c> became the
/// new lines <c>First</c> to <c>NewEnd</c> (both empty when the text stayed and only the bands changed); <c>Path</c>
/// <c>regions</c> (bounded by the changed regions) or <c>lines</c> (every line compared).</summary>
public readonly record struct ConflictOutputSplice(int First, int OldEnd, int NewEnd, string Path);

/// <summary>
/// Output's rows, one per <see cref="ThreeWayMerge.OutputLines"/> line: the line itself and its paint record (its
/// terminator dropped, plain text like the Mac Output, control and bidi characters replaced, cut by
/// <see cref="LongLine"/>), plus a grow-only cache of the ruler's numbers. Made off the UI thread at a load
/// (<see cref="Build"/>); a tick or an edit rebuilds only the rows whose lines changed (<see cref="Update"/>). Not
/// thread-safe once handed to the view.
/// </summary>
public sealed class ConflictOutputRows
{
    private readonly List<ConflictOutputRow> _rows;
    private readonly List<string> _numbers;

    private ConflictOutputRows(List<ConflictOutputRow> rows, List<string> numbers, int columns)
    {
        _rows = rows;
        _numbers = numbers;
        Columns = columns;
    }

    public int Count => _rows.Count;

    public ConflictOutputRow this[int row] => _rows[row];

    /// <summary>The widest row made since the load, in columns (a cut row's mark included): the sideways scroll's
    /// extent. Never shrinks before the next load.</summary>
    public int Columns { get; private set; }

    /// <summary>The rows of <paramref name="lines"/> (Output's lines, each with its terminator). Any thread; throws
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.</summary>
    public static ConflictOutputRows Build(IReadOnlyList<string> lines, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var rows = new List<ConflictOutputRow>(lines.Count);
        var numbers = new List<string>(lines.Count);
        int columns = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            if ((i & 1023) == 0)
                ct.ThrowIfCancellationRequested();
            DiffRowPaint paint = PaintOf(lines[i]);
            rows.Add(new ConflictOutputRow(lines[i], paint));
            numbers.Add((i + 1).ToString(CultureInfo.InvariantCulture));
            columns = Math.Max(columns, paint.Columns);
        }

        return new ConflictOutputRows(rows, numbers, columns);
    }

    /// <summary>A line's paint record: without its final <c>\n</c> (<see cref="DiffRowBuilder.Display"/> then drops a
    /// <c>\r</c>), plain (no syntax colours), as the panes cut and clean their lines.</summary>
    public static DiffRowPaint PaintOf(string line) =>
        DiffRowPaint.Make(DiffRowBuilder.Display(line.EndsWith('\n') ? line[..^1] : line), Array.Empty<SyntaxToken>(), null);

    /// <summary>Row <paramref name="row"/>'s number ("1" for row 0), cached.</summary>
    public string NumberOf(int row)
    {
        while (_numbers.Count <= row)
            _numbers.Add((_numbers.Count + 1).ToString(CultureInfo.InvariantCulture));
        return _numbers[row];
    }

    /// <summary>The rows hold exactly <paramref name="lines"/> (each row's own line, terminator included, in order).</summary>
    public bool Matches(IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (lines.Count != _rows.Count)
            return false;
        for (int i = 0; i < lines.Count; i++)
        {
            if (!string.Equals(_rows[i].Source, lines[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    /// <summary>The row of the longest line (UTF-16 units before the cut); -1 without rows.</summary>
    public int LongestRow()
    {
        int longest = -1, length = -1;
        for (int i = 0; i < _rows.Count; i++)
        {
            if (_rows[i].Source.Length > length)
            {
                length = _rows[i].Source.Length;
                longest = i;
            }
        }

        return longest;
    }

    /// <summary>
    /// The rows, which show <paramref name="shown"/>'s Output, are made to show <paramref name="next"/>'s (a merge of
    /// the same load changed by ticks or edits). The lines that may differ come from
    /// <see cref="ThreeWayMerge.ChangedRegions"/> (the regions around them kept their lines; a full render restamps
    /// them all), trimmed to the lines that really differ; inside them a region whose lines are the same keeps its rows,
    /// so a tick-all makes only the conflicts' rows. Without a region bound (another load, or rows out of step) every
    /// line is compared. Null when no region changed (nothing to redraw).
    /// </summary>
    public ConflictOutputSplice? Update(ThreeWayMerge shown, ThreeWayMerge next)
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(next);
        LineRange? changed = next.ChangedRegions(shown);
        if (changed is { IsEmpty: true })
            return null;
        IReadOnlyList<string> lines = next.OutputLines;
        if (changed is { } regions && _rows.Count == shown.OutputLines.Count
            && shown.Regions[regions.Start].Output.Start == next.Regions[regions.Start].Output.Start)
        {
            return Splice(
                lines, next.Regions[regions.Start].Output.Start, shown.Regions[regions.End - 1].Output.End,
                next.Regions[regions.End - 1].Output.End, regions.Count < next.Regions.Count ? "regions" : "lines",
                regions, shown, next);
        }

        return Splice(lines, 0, _rows.Count, lines.Count, "lines", null, null, next);
    }

    /// <summary>Old rows <paramref name="first"/> to <paramref name="oldEnd"/> become <paramref name="lines"/>
    /// <paramref name="first"/> to <paramref name="newEnd"/>, after trimming the equal lines at both ends; with
    /// <paramref name="regions"/>, region by region, a region whose lines are equal keeping its rows.</summary>
    private ConflictOutputSplice Splice(
        IReadOnlyList<string> lines, int first, int oldEnd, int newEnd, string path, LineRange? regions,
        ThreeWayMerge? shown, ThreeWayMerge next)
    {
        while (first < oldEnd && first < newEnd && Same(first, lines[first]))
            first++;
        while (oldEnd > first && newEnd > first && Same(oldEnd - 1, lines[newEnd - 1]))
        {
            oldEnd--;
            newEnd--;
        }

        var made = new List<ConflictOutputRow>(newEnd - first);
        if (regions is { } range && shown is not null)
        {
            for (int r = range.Start; r < range.End; r++)
            {
                LineRange o = Clip(shown.Regions[r].Output, first, oldEnd);
                LineRange n = Clip(next.Regions[r].Output, first, newEnd);
                bool reuse = o.Count == n.Count;
                for (int k = 0; reuse && k < n.Count; k++)
                    reuse = Same(o.Start + k, lines[n.Start + k]);
                for (int k = 0; k < n.Count; k++)
                    made.Add(reuse ? _rows[o.Start + k] with { Source = lines[n.Start + k] } : Make(lines[n.Start + k]));
            }
        }

        if (made.Count != newEnd - first)
        {
            // Regions that do not tile the range (never for a merge of the same load): every line made.
            made.Clear();
            for (int line = first; line < newEnd; line++)
                made.Add(Make(lines[line]));
        }

        int removed = oldEnd - first, added = made.Count, common = Math.Min(removed, added);
        for (int k = 0; k < common; k++)
            _rows[first + k] = made[k];
        if (removed > added)
            _rows.RemoveRange(first + added, removed - added);
        else if (added > removed)
            _rows.InsertRange(first + removed, made.GetRange(removed, added - removed));
        return new ConflictOutputSplice(first, oldEnd, newEnd, path);
    }

    private static LineRange Clip(LineRange range, int start, int end)
    {
        int from = Math.Clamp(range.Start, start, end);
        return new LineRange(from, Math.Clamp(range.End, from, end));
    }

    private bool Same(int row, string line) => string.Equals(_rows[row].Source, line, StringComparison.Ordinal);

    private ConflictOutputRow Make(string line)
    {
        DiffRowPaint paint = PaintOf(line);
        Columns = Math.Max(Columns, paint.Columns);
        return new ConflictOutputRow(line, paint);
    }
}
