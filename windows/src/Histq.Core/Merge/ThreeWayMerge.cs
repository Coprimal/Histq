// The model behind the conflict editor: a line-based 3-way merge of base, A (ours, stage 2) and B (theirs, stage 3) cut
// into regions that tile all four panes (A, B, base and Output). One-sided changes are applied; each conflict's Output
// comes from the ticked lines (A first, then B), a manual edit, or the base text marked unresolved. Lines are kept and
// compared as bytes, so any encoding round-trips; strings are only a display view. Pure logic: no git, no I/O.
// Ported from ThreeWayMerge.swift at d4011a0. Windows: the Swift struct's value semantics are an explicit
// Clone() and value equality (render stamps ignored); Swift's difference(from:) is a linear-space Myers diff here
// (bisection, as diff-match-patch does) over the lines both files have, so where several minimal diffs exist (repeated
// lines) the regions can be cut differently from the Mac's.
using System.Text;

namespace Histq.Core;

/// <summary>A half-open range of 0-based line (or region) indices.</summary>
public readonly record struct LineRange(int Start, int End)
{
    public int Count => End - Start;

    public bool IsEmpty => End == Start;

    /// <summary>The last index; null when empty.</summary>
    public int? Last => IsEmpty ? null : End - 1;

    public bool Contains(int index) => index >= Start && index < End;

    /// <summary>Every index of the range, in order.</summary>
    public IEnumerable<int> Indices => Enumerable.Range(Start, Count);
}

public enum MergeRegionKind
{
    /// <summary>Base, A and B agree.</summary>
    Unchanged,

    /// <summary>Only A changed the base: Output takes A.</summary>
    ChangedInA,

    /// <summary>Only B changed the base: Output takes B.</summary>
    ChangedInB,

    /// <summary>A and B made the same change: Output takes it.</summary>
    ChangedInBoth,

    /// <summary>A and B changed the base differently: Output comes from the ticked lines.</summary>
    Conflict,
}

/// <summary>One region of a 3-way merge. Ranges are 0-based line indices; the regions tile every pane in order.</summary>
/// <param name="Output">Where the region sits in the current Output (moves when an earlier region changes length).</param>
/// <param name="IsUnresolved">A conflict with nothing ticked and no manual edit: Output shows its base text.</param>
/// <param name="IsManual">The region's Output is a manual edit.</param>
public readonly record struct MergeRegion(
    MergeRegionKind Kind, LineRange Base, LineRange A, LineRange B, LineRange Output, bool IsUnresolved, bool IsManual);

/// <summary>
/// A 3-way merge with the conflict editor's resolution state. Lines are the file's bytes split after each <c>\n</c> and
/// keep their terminator (only a file's last line can lack one), so Output is the plain concatenation of its lines.
/// Regions are found on the bytes and <see cref="OutputData"/> keeps every base/A/B line's original bytes (byte-exact
/// for LF and CRLF files in any encoding); only a manual edit is written as UTF-8. The string lines are a display view:
/// invalid UTF-8 shows as U+FFFD there. A value: mutate a <see cref="Clone"/> to keep the original.
/// </summary>
public sealed class ThreeWayMerge : IEquatable<ThreeWayMerge>
{
    public enum Side
    {
        A,
        B,
    }

    public enum Pane
    {
        A,
        B,
        Base,
        Output,
    }

    private readonly byte[][] _baseBytes;
    private readonly byte[][] _aBytes;
    private readonly byte[][] _bBytes;
    private readonly MergeRegion[] _regions;
    private List<byte[]> _outputBytes = [];
    private List<string> _outputLines = [];
    private readonly HashSet<int> _tickedA;
    private readonly HashSet<int> _tickedB;
    private readonly Dictionary<int, byte[][]> _manual;

    /// <summary>The render stamp of each region (<see cref="ChangedRegions"/>): a random value per render, so merges of
    /// the same load that went separate ways never share a stamp for different Output. Bookkeeping only: two merges
    /// with the same Output and choices are equal whatever their stamps.</summary>
    private long[] _stamps = [];

    /// <summary>A merge of the files' bytes. <paramref name="base"/> is null for an add/add conflict (no common
    /// ancestor): every line is then compared with an empty base.</summary>
    public ThreeWayMerge(byte[]? @base, byte[] a, byte[] b)
        : this(ByteLines(@base ?? []), ByteLines(a), ByteLines(b))
    {
    }

    /// <summary>A merge of lines given as text (each keeps its terminator), as UTF-8.</summary>
    public ThreeWayMerge(IEnumerable<string> baseLines, IEnumerable<string> aLines, IEnumerable<string> bLines)
        : this(Utf8Lines(baseLines), Utf8Lines(aLines), Utf8Lines(bLines))
    {
    }

    private ThreeWayMerge(byte[][] baseBytes, byte[][] aBytes, byte[][] bBytes)
    {
        _baseBytes = baseBytes;
        _aBytes = aBytes;
        _bBytes = bBytes;
        BaseLines = Array.ConvertAll(baseBytes, Display);
        ALines = Array.ConvertAll(aBytes, Display);
        BLines = Array.ConvertAll(bBytes, Display);
        _regions = FindRegions(baseBytes, aBytes, bBytes);
        ConflictRegions = Enumerable.Range(0, _regions.Length)
            .Where(index => _regions[index].Kind == MergeRegionKind.Conflict).ToArray();
        _tickedA = [];
        _tickedB = [];
        _manual = [];
        Render();
    }

    private ThreeWayMerge(ThreeWayMerge other)
    {
        _baseBytes = other._baseBytes;
        _aBytes = other._aBytes;
        _bBytes = other._bBytes;
        BaseLines = other.BaseLines;
        ALines = other.ALines;
        BLines = other.BLines;
        ConflictRegions = other.ConflictRegions;
        _regions = (MergeRegion[])other._regions.Clone();
        _outputBytes = [.. other._outputBytes];
        _outputLines = [.. other._outputLines];
        _tickedA = [.. other._tickedA];
        _tickedB = [.. other._tickedB];
        _manual = new Dictionary<int, byte[][]>(other._manual);
        _stamps = (long[])other._stamps.Clone();
    }

    public IReadOnlyList<string> BaseLines { get; }

    public IReadOnlyList<string> ALines { get; }

    public IReadOnlyList<string> BLines { get; }

    public IReadOnlyList<MergeRegion> Regions => _regions;

    /// <summary>Indices into <see cref="Regions"/> of the conflicts, in file order ("conflict k of N" uses k = 0..N-1
    /// here).</summary>
    public IReadOnlyList<int> ConflictRegions { get; }

    public IReadOnlyList<string> OutputLines => _outputLines;

    /// <summary>An independent copy: changes to either never show in the other (the Swift struct's copy).</summary>
    public ThreeWayMerge Clone() => new(this);

    // State.

    public int ConflictCount => ConflictRegions.Count;

    public int UnresolvedCount => ConflictRegions.Count(index => _regions[index].IsUnresolved);

    /// <summary>Output as one string for display (the concatenation of <see cref="OutputLines"/>).</summary>
    public string OutputText => string.Concat(_outputLines);

    /// <summary>Output's bytes, the content to save: base/A/B lines keep their original bytes.</summary>
    public byte[] OutputData => Join(_outputBytes);

    /// <summary>Any tick or manual edit (Save and Reset have something to act on).</summary>
    public bool HasResolutions => _tickedA.Count > 0 || _tickedB.Count > 0 || _manual.Count > 0;

    /// <summary>The file's line break: <c>"\r\n"</c> when most of A's and B's lines end with CRLF, else <c>"\n"</c> (a
    /// suggested resolution is converted to it).</summary>
    public string LineBreak
    {
        get
        {
            var crlf = 0;
            var lf = 0;
            foreach (var line in _aBytes.Concat(_bBytes))
            {
                if (line.Length == 0 || line[^1] != (byte)'\n')
                {
                    continue;
                }

                if (line.Length > 1 && line[^2] == (byte)'\r')
                {
                    crlf++;
                }
                else
                {
                    lf++;
                }
            }

            return crlf > lf ? "\r\n" : "\n";
        }
    }

    /// <summary>Whether region <paramref name="index"/>'s Output must end with a line break: Output lines follow it, or
    /// it ends the file and its sides end with one. A file without a final newline must not gain one (the render only
    /// adds a break before a following line).</summary>
    public bool NeedsFinalBreak(int index)
    {
        for (var later = index + 1; later < _regions.Length; later++)
        {
            if (!_regions[later].Output.IsEmpty)
            {
                return true;
            }
        }

        var region = _regions[index];
        var last = region.A.Last is { } a ? _aBytes[a] : region.B.Last is { } b ? _bBytes[b] : null;
        return last is { Length: > 0 } && last[^1] == (byte)'\n';
    }

    public bool IsTicked(Side side, int line) => side == Side.A ? _tickedA.Contains(line) : _tickedB.Contains(line);

    /// <summary>Ticks or unticks lines of one side (line indices in that pane). Lines outside a conflict are ignored. A
    /// tick change in a region drops that region's manual edit (the user chose again); other regions keep theirs. A
    /// change in one region re-renders only that region when it can.</summary>
    public void SetTicked(bool ticked, Side side, IEnumerable<int> lines)
    {
        var touched = new HashSet<int>();
        var set = side == Side.A ? _tickedA : _tickedB;
        foreach (var line in lines)
        {
            if (ConflictRegionContaining(line, side) is not { } region)
            {
                continue;
            }

            if (ticked)
            {
                set.Add(line);
            }
            else
            {
                set.Remove(line);
            }

            _manual.Remove(region);
            touched.Add(region);
        }

        if (touched.Count == 0)
        {
            return;
        }

        if (touched.Count == 1 && RenderRegion(touched.First()))
        {
            return;
        }

        Render();
    }

    /// <summary>Ticks or unticks every line of one side of conflict <paramref name="conflict"/> (the per-hunk
    /// checkbox).</summary>
    public void SetTicked(bool ticked, Side side, int conflict)
    {
        var region = _regions[ConflictRegions[conflict]];
        SetTicked(ticked, side, (side == Side.A ? region.A : region.B).Indices);
    }

    /// <summary>Ticks or unticks every conflict line of one side (the pane header's select-all checkbox).</summary>
    public void SetTickedAll(bool ticked, Side side) =>
        SetTicked(ticked, side, ConflictRegions.SelectMany(index => (side == Side.A ? _regions[index].A : _regions[index].B).Indices).ToList());

    /// <summary>The number of conflict lines of one side (the pane header's checkbox has nothing to take when 0).</summary>
    public int ConflictLineCount(Side side) =>
        ConflictRegions.Sum(index => side == Side.A ? _regions[index].A.Count : _regions[index].B.Count);

    /// <summary>Whether every conflict line of one side is ticked (false when it has none): the pane header's
    /// checkbox.</summary>
    public bool AllConflictLinesTicked(Side side)
    {
        // Only conflict lines are ever ticked (SetTicked), so equal counts mean all of them.
        var total = ConflictLineCount(side);
        return total > 0 && (side == Side.A ? _tickedA.Count : _tickedB.Count) == total;
    }

    /// <summary>The regions whose Output may differ from <paramref name="shown"/>'s, when this merge was made from
    /// <paramref name="shown"/> (same load) by ticks or edits: one range from the first to the last re-rendered region,
    /// empty when none was. Null when the two can't be compared that way (another load).</summary>
    public LineRange? ChangedRegions(ThreeWayMerge shown)
    {
        if (_stamps.Length != _regions.Length || shown._stamps.Length != _regions.Length
            || shown._regions.Length != _regions.Length)
        {
            return null;
        }

        var first = -1;
        var last = -1;
        for (var index = 0; index < _regions.Length; index++)
        {
            if (_stamps[index] != shown._stamps[index])
            {
                first = first < 0 ? index : first;
                last = index;
            }
        }

        return first < 0 ? new LineRange(0, 0) : new LineRange(first, last + 1);
    }

    /// <summary>
    /// Whether Output before and after regions <paramref name="first"/> to <paramref name="last"/> (both included) is
    /// byte for byte <paramref name="shown"/>'s: an edit of those regions changed nothing else (a line break added to or
    /// dropped from the line before them would). False when the two merges do not have the same regions or the range is
    /// not inside them. Cheap: the two merges share the arrays of the lines neither re-made, so most lines compare by
    /// reference. Ported from ThreeWayMerge.matchesOutput (1b35df3); the Swift ClosedRange is first and last here.
    /// </summary>
    public bool MatchesOutput(ThreeWayMerge shown, int first, int last)
    {
        ArgumentNullException.ThrowIfNull(shown);
        return SameOutsideOf(_regions, _outputBytes, shown._regions, shown._outputBytes, first, last);
    }

    /// <summary>Replaces region <paramref name="index"/>'s Output with <paramref name="text"/> (split like the files; a
    /// missing final newline is added when more lines follow). Null drops the edit. Any region can be edited; an edited
    /// conflict counts as resolved. When Output outside the region stays byte for byte as it was
    /// (<see cref="MatchesOutput"/>), only the region counts as re-rendered for <see cref="ChangedRegions"/>, so the
    /// Output rows rebuild that region's rows alone (Windows mapping of the Mac's typed-edit check in
    /// ConflictOutputView, 1b35df3).</summary>
    public void SetManualText(string? text, int index)
    {
        if (text is null)
        {
            _manual.Remove(index);
        }
        else
        {
            _manual[index] = ByteLines(Encoding.UTF8.GetBytes(text));
        }

        // Render makes a new list of lines and new stamps: the old ones stay as they were.
        var regions = (MergeRegion[])_regions.Clone();
        var lines = _outputBytes;
        var stamps = _stamps;
        Render();
        if (stamps.Length == _regions.Length && SameOutsideOf(_regions, _outputBytes, regions, lines, index, index))
        {
            // The other regions' lines are the ones they had: their stamps say so.
            stamps[index] = _stamps[index];
            _stamps = stamps;
        }
    }

    /// <summary>Drops every tick and manual edit: Output is as freshly loaded.</summary>
    public void Reset()
    {
        _tickedA.Clear();
        _tickedB.Clear();
        _manual.Clear();
        Render();
    }

    // Line map.

    /// <summary>The region holding <paramref name="line"/> of <paramref name="pane"/> (a line past the end belongs to
    /// the last region; null when there are no regions).</summary>
    public int? RegionContaining(int line, Pane pane)
    {
        if (_regions.Length == 0)
        {
            return null;
        }

        var low = 0;
        var high = _regions.Length - 1;
        while (low < high)
        {
            // The first region whose range ends after `line`.
            var mid = (low + high) / 2;
            if (RangeOf(_regions[mid], pane).End > line)
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }

        return low;
    }

    /// <summary>Maps <paramref name="line"/> of one pane to the matching line of another (scroll sync): the same offset
    /// inside the same region, clamped to that region's last line in the target pane.</summary>
    public int MapLine(int line, Pane pane, Pane target)
    {
        if (RegionContaining(line, pane) is not { } index)
        {
            return 0;
        }

        var source = RangeOf(_regions[index], pane);
        var destination = RangeOf(_regions[index], target);
        var offset = Math.Max(0, line - source.Start);
        return destination.Start + Math.Min(offset, Math.Max(0, destination.Count - 1));
    }

    /// <summary>The first line of conflict <paramref name="conflict"/> (0-based) in <paramref name="pane"/>.</summary>
    public int ConflictStart(int conflict, Pane pane) => RangeOf(_regions[ConflictRegions[conflict]], pane).Start;

    private static LineRange RangeOf(MergeRegion region, Pane pane) => pane switch
    {
        Pane.A => region.A,
        Pane.B => region.B,
        Pane.Base => region.Base,
        _ => region.Output,
    };

    private int? ConflictRegionContaining(int line, Side side)
    {
        var pane = side == Side.A ? Pane.A : Pane.B;
        return RegionContaining(line, pane) is { } index && _regions[index].Kind == MergeRegionKind.Conflict
            && RangeOf(_regions[index], pane).Contains(line)
            ? index
            : null;
    }

    // Output.

    /// <summary>Region <paramref name="index"/>'s Output lines before the line-break fix-ups, and whether it is an
    /// unresolved conflict. The arrays are shared with the files: copy one before changing it.</summary>
    private (List<byte[]> Lines, bool Unresolved) LinesOf(int index)
    {
        var region = _regions[index];
        if (_manual.TryGetValue(index, out var edit))
        {
            return ([.. edit], false);
        }

        switch (region.Kind)
        {
            case MergeRegionKind.Unchanged:
                return (Slice(_baseBytes, region.Base), false);
            case MergeRegionKind.ChangedInA:
            case MergeRegionKind.ChangedInBoth:
                return (Slice(_aBytes, region.A), false);
            case MergeRegionKind.ChangedInB:
                return (Slice(_bBytes, region.B), false);
            default:
                var lines = region.A.Indices.Where(_tickedA.Contains).Select(line => _aBytes[line])
                    .Concat(region.B.Indices.Where(_tickedB.Contains).Select(line => _bBytes[line])).ToList();
                return lines.Count == 0 ? (Slice(_baseBytes, region.Base), true) : (lines, false);
        }
    }

    private void Render()
    {
        var output = new List<byte[]>();
        for (var index = 0; index < _regions.Length; index++)
        {
            var (lines, unresolved) = LinesOf(index);
            // A line without "\n" (a file's last line) gets one when more lines follow it.
            if (output.Count > 0 && lines.Count > 0 && !EndsWithNewline(output[^1]))
            {
                output[^1] = WithNewline(output[^1]);
            }

            for (var i = 0; i < lines.Count - 1; i++)
            {
                if (!EndsWithNewline(lines[i]))
                {
                    lines[i] = WithNewline(lines[i]);
                }
            }

            var start = output.Count;
            output.AddRange(lines);
            _regions[index] = _regions[index] with
            {
                Output = new LineRange(start, output.Count), IsUnresolved = unresolved, IsManual = _manual.ContainsKey(index),
            };
        }

        _outputBytes = output;
        _outputLines = output.ConvertAll(Display);
        var stamp = NextStamp();
        _stamps = Enumerable.Repeat(stamp, _regions.Length).ToArray();
    }

    /// <summary>Re-renders region <paramref name="index"/> alone, as <see cref="Render"/> would, and moves the later
    /// regions' Output ranges. Only when its old and new lines are both non-empty and every new line ends with "\n":
    /// then no line-break fix-up of the render (a break added to the line before a region, or inside it) changes, and
    /// the rest of Output stays as it is. Returns false (nothing changed) otherwise: the caller renders
    /// everything.</summary>
    private bool RenderRegion(int index)
    {
        var old = _regions[index].Output;
        var (lines, unresolved) = LinesOf(index);
        if (old.IsEmpty || lines.Count == 0 || !lines.All(EndsWithNewline))
        {
            return false;
        }

        _outputBytes.RemoveRange(old.Start, old.Count);
        _outputBytes.InsertRange(old.Start, lines);
        _outputLines.RemoveRange(old.Start, old.Count);
        _outputLines.InsertRange(old.Start, lines.Select(Display));
        _regions[index] = _regions[index] with
        {
            Output = new LineRange(old.Start, old.Start + lines.Count), IsUnresolved = unresolved,
            IsManual = _manual.ContainsKey(index),
        };
        var delta = lines.Count - old.Count;
        if (delta != 0)
        {
            for (var later = index + 1; later < _regions.Length; later++)
            {
                var range = _regions[later].Output;
                _regions[later] = _regions[later] with { Output = new LineRange(range.Start + delta, range.End + delta) };
            }
        }

        _stamps[index] = NextStamp();
        return true;
    }

    /// <summary>
    /// Output's bytes with every unresolved conflict written as git's conflict markers instead of its base lines:
    /// <c>&lt;&lt;&lt;&lt;&lt;&lt;&lt; labels.A</c>, A's lines, <c>=======</c>, B's lines,
    /// <c>&gt;&gt;&gt;&gt;&gt;&gt;&gt; labels.B</c> (the marker lines end with <see cref="LineBreak"/>). Resolved
    /// regions are as in Output. A line without a break gets the file's <see cref="LineBreak"/> when more lines follow
    /// it, as git writes it.
    /// </summary>
    public byte[] OutputDataWithConflictMarkers(ConflictLabels labels)
    {
        var lineBreak = Encoding.UTF8.GetBytes(LineBreak);

        byte[] Marker(string text, string label)
        {
            // A label is one line: a line break in it would forge marker lines.
            label = label.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
            return [.. Encoding.UTF8.GetBytes(label.Length == 0 ? text : $"{text} {label}"), .. lineBreak];
        }

        var lines = new List<byte[]>();
        foreach (var region in _regions)
        {
            if (region.IsUnresolved)
            {
                lines.Add(Marker("<<<<<<<", labels.A));
                lines.AddRange(Slice(_aBytes, region.A));
                lines.Add(Marker("=======", ""));
                lines.AddRange(Slice(_bBytes, region.B));
                lines.Add(Marker(">>>>>>>", labels.B));
            }
            else
            {
                lines.AddRange(_outputBytes.GetRange(region.Output.Start, region.Output.Count));
            }
        }

        // As git does, a line without a break gets the file's own break when more lines follow it.
        for (var i = 0; i < lines.Count - 1; i++)
        {
            if (!EndsWithNewline(lines[i]))
            {
                lines[i] = [.. lines[i], .. lineBreak];
            }
        }

        return Join(lines);
    }

    // Equality: the same lines, regions, choices and Output (render stamps ignored).

    public bool Equals(ThreeWayMerge? other) =>
        other is not null
        && (ReferenceEquals(this, other)
            || (SameLines(_baseBytes, other._baseBytes) && SameLines(_aBytes, other._aBytes)
                && SameLines(_bBytes, other._bBytes) && _regions.AsSpan().SequenceEqual(other._regions)
                && _tickedA.SetEquals(other._tickedA) && _tickedB.SetEquals(other._tickedB)
                && _manual.Count == other._manual.Count
                && _manual.All(pair => other._manual.TryGetValue(pair.Key, out var edit) && SameLines(pair.Value, edit))
                && SameLines(_outputBytes, other._outputBytes)));

    public override bool Equals(object? obj) => Equals(obj as ThreeWayMerge);

    public override int GetHashCode() => HashCode.Combine(_regions.Length, _outputBytes.Count, UnresolvedCount);

    // Merge.

    /// <summary>Splits bytes after each <c>\n</c> for display (each line keeps its terminator; invalid UTF-8 is
    /// replaced).</summary>
    public static IReadOnlyList<string> Lines(byte[] data) => Array.ConvertAll(ByteLines(data), Display);

    /// <summary>Splits bytes after each <c>\n</c> (each line keeps its terminator and its bytes).</summary>
    private static byte[][] ByteLines(byte[] data)
    {
        var lines = new List<byte[]>();
        var start = 0;
        for (var index = 0; index < data.Length; index++)
        {
            if (data[index] == (byte)'\n')
            {
                lines.Add(data[start..(index + 1)]);
                start = index + 1;
            }
        }

        if (start < data.Length)
        {
            lines.Add(data[start..]);
        }

        return [.. lines];
    }

    private static byte[][] Utf8Lines(IEnumerable<string> lines) => lines.Select(Encoding.UTF8.GetBytes).ToArray();

    private static string Display(byte[] line) => Encoding.UTF8.GetString(line);

    private static bool EndsWithNewline(byte[] line) => line.Length > 0 && line[^1] == (byte)'\n';

    /// <summary>A new array: the line arrays are shared with the files and other copies, never changed in place.</summary>
    private static byte[] WithNewline(byte[] line) => [.. line, (byte)'\n'];

    private static List<byte[]> Slice(byte[][] lines, LineRange range) => lines[range.Start..range.End].ToList();

    private static byte[] Join(IReadOnlyList<byte[]> lines)
    {
        var data = new byte[lines.Sum(line => line.Length)];
        var offset = 0;
        foreach (var line in lines)
        {
            line.CopyTo(data, offset);
            offset += line.Length;
        }

        return data;
    }

    /// <summary><see cref="MatchesOutput"/> on the parts of two merges: the same number of regions, regions
    /// <paramref name="first"/> to <paramref name="last"/> inside them, and the same Output lines before and after
    /// those regions (by reference, else byte for byte).</summary>
    private static bool SameOutsideOf(
        MergeRegion[] regions, List<byte[]> lines, MergeRegion[] shownRegions, List<byte[]> shownLines, int first,
        int last)
    {
        if (regions.Length != shownRegions.Length || first < 0 || last < first || last >= regions.Length)
        {
            return false;
        }

        var start = regions[first].Output.Start;
        var end = regions[last].Output.End;
        if (start != shownRegions[first].Output.Start || lines.Count - end != shownLines.Count - shownRegions[last].Output.End)
        {
            return false;
        }

        return SameRange(lines, 0, shownLines, 0, start)
            && SameRange(lines, end, shownLines, shownRegions[last].Output.End, lines.Count - end);
    }

    /// <summary>Lines <paramref name="from"/> to <paramref name="from"/> + <paramref name="count"/> of
    /// <paramref name="x"/> are those of <paramref name="y"/> from <paramref name="yFrom"/> (by reference, else byte
    /// for byte).</summary>
    private static bool SameRange(List<byte[]> x, int from, List<byte[]> y, int yFrom, int count)
    {
        for (var i = 0; i < count; i++)
        {
            byte[] line = x[from + i], other = y[yFrom + i];
            if (!ReferenceEquals(line, other) && !line.AsSpan().SequenceEqual(other))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameLines(IReadOnlyList<byte[]> x, IReadOnlyList<byte[]> y)
    {
        if (ReferenceEquals(x, y))
        {
            return true;
        }

        if (x.Count != y.Count)
        {
            return false;
        }

        for (var i = 0; i < x.Count; i++)
        {
            if (!x[i].AsSpan().SequenceEqual(y[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static long NextStamp()
    {
        long stamp;
        do
        {
            stamp = Random.Shared.NextInt64(long.MinValue, long.MaxValue);
        }
        while (stamp == 0);

        return stamp;
    }

    /// <summary>
    /// Cuts the files into regions: a run of base lines kept by both sides is <c>Unchanged</c>; everything between two
    /// such runs is one chunk (so touching or same-point changes of A and B form one conflict). Lines are compared by
    /// their bytes (as ids: equal ids, equal bytes), never as strings (string equality is lossy for invalid UTF-8).
    /// </summary>
    private static MergeRegion[] FindRegions(byte[][] @base, byte[][] a, byte[][] b)
    {
        var ids = new Dictionary<byte[], int>(LineComparer.Instance);
        int[] Ids(byte[][] lines) =>
            Array.ConvertAll(lines, line => ids.TryGetValue(line, out var id) ? id : ids[line] = ids.Count);
        var baseIds = Ids(@base);
        var aIds = Ids(a);
        var bIds = Ids(b);
        var inA = Matches(baseIds, aIds);
        var inB = Matches(baseIds, bIds);

        static bool Same(int[] x, LineRange xr, int[] y, LineRange yr) =>
            x.AsSpan(xr.Start, xr.Count).SequenceEqual(y.AsSpan(yr.Start, yr.Count));

        var regions = new List<MergeRegion>();
        void Add(MergeRegionKind kind, LineRange baseRange, LineRange aRange, LineRange bRange) =>
            regions.Add(new MergeRegion(kind, baseRange, aRange, bRange, default, false, false));

        var (i, j, k) = (0, 0, 0);
        while (i < baseIds.Length || j < aIds.Length || k < bIds.Length)
        {
            if (i < baseIds.Length && inA[i] == j && inB[i] == k)
            {
                // A stable run.
                var start = (i, j, k);
                while (i < baseIds.Length && inA[i] == j && inB[i] == k)
                {
                    (i, j, k) = (i + 1, j + 1, k + 1);
                }

                Add(MergeRegionKind.Unchanged, new(start.i, i), new(start.j, j), new(start.k, k));
                continue;
            }

            // The chunk runs to the next base line kept by both sides (or to the end).
            var next = i;
            while (next < baseIds.Length && (inA[next] < 0 || inB[next] < 0))
            {
                next++;
            }

            var aEnd = next < baseIds.Length ? inA[next] : aIds.Length;
            var bEnd = next < baseIds.Length ? inB[next] : bIds.Length;
            LineRange chunkBase = new(i, next), chunkA = new(j, aEnd), chunkB = new(k, bEnd);
            var kind = Same(aIds, chunkA, baseIds, chunkBase) ? MergeRegionKind.ChangedInB
                : Same(bIds, chunkB, baseIds, chunkBase) ? MergeRegionKind.ChangedInA
                : Same(aIds, chunkA, bIds, chunkB) ? MergeRegionKind.ChangedInBoth
                : MergeRegionKind.Conflict;
            Add(kind, chunkBase, chunkA, chunkB);
            (i, j, k) = (next, aEnd, bEnd);
        }

        return [.. regions];
    }

    /// <summary>For each base line, the index of the same line in <paramref name="side"/> when a minimal diff keeps it,
    /// else -1.</summary>
    private static int[] Matches(int[] @base, int[] side)
    {
        // A line the other file lacks is never kept: the diff runs on the rest (a file whose every line changed, such
        // as a line-break flip, costs nothing), mapped back after.
        var inSide = side.ToHashSet();
        var inBase = @base.ToHashSet();
        var baseKept = Enumerable.Range(0, @base.Length).Where(i => inSide.Contains(@base[i])).ToArray();
        var sideKept = Enumerable.Range(0, side.Length).Where(j => inBase.Contains(side[j])).ToArray();
        var x = Array.ConvertAll(baseKept, i => @base[i]);
        var y = Array.ConvertAll(sideKept, j => side[j]);
        var kept = new int[x.Length];
        Array.Fill(kept, -1);
        Diff(x, 0, x.Length, y, 0, y.Length, kept);
        var result = new int[@base.Length];
        Array.Fill(result, -1);
        for (var i = 0; i < kept.Length; i++)
        {
            if (kept[i] >= 0)
            {
                result[baseKept[i]] = sideKept[kept[i]];
            }
        }

        return result;
    }

    /// <summary>Matches <c>x[xStart..xEnd]</c> with <c>y[yStart..yEnd]</c> into <paramref name="match"/>: the common
    /// prefix and suffix, then a split at the middle snake of a minimal diff, each half in turn (O((N+M)D) time, linear
    /// memory).</summary>
    private static void Diff(int[] x, int xStart, int xEnd, int[] y, int yStart, int yEnd, int[] match)
    {
        while (true)
        {
            while (xStart < xEnd && yStart < yEnd && x[xStart] == y[yStart])
            {
                match[xStart++] = yStart++;
            }

            while (xStart < xEnd && yStart < yEnd && x[xEnd - 1] == y[yEnd - 1])
            {
                match[--xEnd] = --yEnd;
            }

            if (xStart == xEnd || yStart == yEnd || Bisect(x, xStart, xEnd, y, yStart, yEnd) is not var (splitX, splitY))
            {
                return;
            }

            // Never expected (no common prefix or suffix is left): a split that shrinks neither half would loop.
            if (splitX < 0 || splitY < 0 || splitX > xEnd - xStart || splitY > yEnd - yStart
                || (splitX == 0 && splitY == 0) || (splitX == xEnd - xStart && splitY == yEnd - yStart))
            {
                return;
            }

            Diff(x, xStart, xStart + splitX, y, yStart, yStart + splitY, match);
            (xStart, yStart) = (xStart + splitX, yStart + splitY);
        }
    }

    /// <summary>Where the forward and backward paths of a minimal diff of the two (non-empty, no common prefix or
    /// suffix) ranges meet, relative to their starts; null when they have no line in common.</summary>
    private static (int X, int Y)? Bisect(int[] x, int xStart, int xEnd, int[] y, int yStart, int yEnd)
    {
        var n = xEnd - xStart;
        var m = yEnd - yStart;
        var maxD = (n + m + 1) / 2;
        var offset = maxD;
        var length = 2 * maxD + 2;
        var forward = new int[length];
        var backward = new int[length];
        Array.Fill(forward, -1);
        Array.Fill(backward, -1);
        forward[offset + 1] = 0;
        backward[offset + 1] = 0;
        var delta = n - m;
        // An odd delta: the paths meet on a forward step, else on a backward one.
        var front = delta % 2 != 0;
        int k1Start = 0, k1End = 0, k2Start = 0, k2End = 0;
        for (var d = 0; d < maxD; d++)
        {
            for (var k1 = -d + k1Start; k1 <= d - k1End; k1 += 2)
            {
                var k1Offset = offset + k1;
                var x1 = k1 == -d || (k1 != d && forward[k1Offset - 1] < forward[k1Offset + 1])
                    ? forward[k1Offset + 1]
                    : forward[k1Offset - 1] + 1;
                var y1 = x1 - k1;
                while (x1 < n && y1 < m && x[xStart + x1] == y[yStart + y1])
                {
                    x1++;
                    y1++;
                }

                forward[k1Offset] = x1;
                if (x1 > n)
                {
                    k1End += 2; // Ran off the right.
                }
                else if (y1 > m)
                {
                    k1Start += 2; // Ran off the bottom.
                }
                else if (front)
                {
                    var k2Offset = offset + delta - k1;
                    if (k2Offset >= 0 && k2Offset < length && backward[k2Offset] != -1 && x1 >= n - backward[k2Offset])
                    {
                        return (x1, y1);
                    }
                }
            }

            for (var k2 = -d + k2Start; k2 <= d - k2End; k2 += 2)
            {
                var k2Offset = offset + k2;
                var x2 = k2 == -d || (k2 != d && backward[k2Offset - 1] < backward[k2Offset + 1])
                    ? backward[k2Offset + 1]
                    : backward[k2Offset - 1] + 1;
                var y2 = x2 - k2;
                while (x2 < n && y2 < m && x[xEnd - 1 - x2] == y[yEnd - 1 - y2])
                {
                    x2++;
                    y2++;
                }

                backward[k2Offset] = x2;
                if (x2 > n)
                {
                    k2End += 2;
                }
                else if (y2 > m)
                {
                    k2Start += 2;
                }
                else if (!front)
                {
                    var k1Offset = offset + delta - k2;
                    if (k1Offset >= 0 && k1Offset < length && forward[k1Offset] != -1)
                    {
                        var x1 = forward[k1Offset];
                        var y1 = x1 - (k1Offset - offset);
                        if (x1 >= n - x2)
                        {
                            return (x1, y1);
                        }
                    }
                }
            }
        }

        return null;
    }

    /// <summary>Byte-for-byte line equality, for the ids.</summary>
    private sealed class LineComparer : IEqualityComparer<byte[]>
    {
        public static readonly LineComparer Instance = new();

        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] line)
        {
            var hash = new HashCode();
            hash.AddBytes(line);
            return hash.ToHashCode();
        }
    }
}
