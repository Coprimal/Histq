// The conflict editor's region edit (Windows fallback C, 2026-12-04): the text an Output region's edit box opens with,
// and the region's new text from what the box holds when it is applied. The Mac Output is a text view typed into
// anywhere and has no such mapping; on Windows a region is edited in a TextBox, which cannot hold every character of a
// line (a control character, a line or paragraph separator, a bidi mark), so those show as U+FFFD and the lines the
// user did not change are written back from the merge's own text, never from the box's. An AI resolution's text gets
// the same cleaning before it becomes a region's (CleanedResolution, Windows: the Mac writes the answer as it came).
using System.Text;

namespace Histq.Core;

/// <summary>A region's text as an edit box opens with it (<see cref="RegionEdit.Open"/>): the box's text, its lines as
/// shown and as the merge has them, and the line breaks <see cref="RegionEdit.Applied"/> writes.</summary>
public sealed class RegionEditText(
    int region, string text, string[] shown, string[] model, string finalBreak, string lineBreak)
{
    /// <summary>The region's index (into <see cref="ThreeWayMerge.Regions"/>).</summary>
    public int Region { get; } = region;

    /// <summary>The box's text: <see cref="Shown"/> joined with CR (a TextBox's line break).</summary>
    public string Text { get; } = text;

    /// <summary>Each line as the box shows it (<see cref="RegionEdit.BoxLine"/>).</summary>
    public IReadOnlyList<string> Shown { get; } = shown;

    /// <summary>Each line as the merge has it, its terminator kept.</summary>
    public IReadOnlyList<string> Model { get; } = model;

    /// <summary>The region's last line's terminator (an empty region's: the file's break when lines follow it or the
    /// sides end with one, else none): the box's last line gets it.</summary>
    public string FinalBreak { get; } = finalBreak;

    /// <summary><see cref="ThreeWayMerge.LineBreak"/>: the break after every line the box changed.</summary>
    public string LineBreak { get; } = lineBreak;
}

/// <summary>
/// The region edit's text mapping. A box opens with the region's Output lines joined by CR, each character a TextBox
/// cannot hold or that reorders the text shown as U+FFFD, one for one (as the panes show them). Apply maps the box's
/// text back: its lines are matched with the lines it opened with by a minimal line diff, and every matched line keeps
/// the merge's own text and line break, byte for byte, wherever it sits; only the other lines are the box's text,
/// followed by the file's line break. A changed block that replaces as many opened lines as it has lines (k for k, lines
/// paired by position) gets back, in each line, the hidden characters at the U+FFFD it still shows at its unchanged
/// start and end; a block with different counts is the box's text. The box's last line ends with the region's
/// final break (a matched one keeps its own unless the region ends the file without one). The text the box opened with
/// is no change (null): a box opened and closed never marks a region edited or resolves a conflict. An empty box makes
/// the region empty; a region of one empty line opens as an empty box, so it cannot be emptied there (an empty box is
/// its own text).
/// </summary>
public static class RegionEdit
{
    /// <summary>A region over this many lines or UTF-16 units does not open in a box (a TextBox lays out its whole
    /// text on an edit that moves lines: kept small, and a 1 MB line never goes in one).</summary>
    public const int MaxLines = 2_000;

    /// <summary>See <see cref="MaxLines"/>.</summary>
    public const int MaxUnits = 100_000;

    /// <summary>The line diff's memory cap (cells of Myers' history, then of the table): over both, after the common
    /// start and end and the lines only one side has are left out, the remaining lines are all taken as changed.</summary>
    private const long MaxCells = 4_000_000;

    /// <summary>Region <paramref name="region"/>'s Output fits in a box (<see cref="MaxLines"/>,
    /// <see cref="MaxUnits"/>).</summary>
    public static bool CanOpen(ThreeWayMerge merge, int region)
    {
        ArgumentNullException.ThrowIfNull(merge);
        if (region < 0 || region >= merge.Regions.Count)
            return false;
        LineRange range = merge.Regions[region].Output;
        if (range.Count > MaxLines)
            return false;
        long units = 0;
        for (int line = range.Start; line < range.End; line++)
        {
            units += merge.OutputLines[line].Length;
            if (units > MaxUnits)
                return false;
        }

        return true;
    }

    /// <summary>The box's text of region <paramref name="region"/> of <paramref name="merge"/>.</summary>
    public static RegionEditText Open(ThreeWayMerge merge, int region)
    {
        ArgumentNullException.ThrowIfNull(merge);
        LineRange range = merge.Regions[region].Output;
        var model = new string[range.Count];
        var shown = new string[range.Count];
        for (int i = 0; i < range.Count; i++)
        {
            string line = merge.OutputLines[range.Start + i];
            model[i] = line;
            shown[i] = BoxLine(line.AsSpan(0, line.Length - TerminatorLength(line)));
        }

        string finalBreak = range.IsEmpty
            ? merge.NeedsFinalBreak(region) ? merge.LineBreak : ""
            : model[^1][(model[^1].Length - TerminatorLength(model[^1]))..];
        return new RegionEditText(region, string.Join('\r', shown), shown, model, finalBreak, merge.LineBreak);
    }

    /// <summary>The region's new text from the box's <paramref name="boxText"/> (any of CRLF, CR, LF as its breaks);
    /// null when it is the text the box opened with.</summary>
    public static string? Applied(RegionEditText opened, string boxText)
    {
        ArgumentNullException.ThrowIfNull(opened);
        ArgumentNullException.ThrowIfNull(boxText);
        string text = boxText.Replace("\r\n", "\r", StringComparison.Ordinal).Replace('\n', '\r');
        if (string.Equals(text, opened.Text, StringComparison.Ordinal))
            return null;
        if (text.Length == 0)
            return "";

        string[] lines = text.Split('\r');
        IReadOnlyList<string> shown = opened.Shown;
        int n = lines.Length;
        int[] match = Match(lines, shown);
        var result = new StringBuilder();
        int lastMatchedBox = -1, lastMatchedShown = -1;
        for (int i = 0; i < n; i++)
        {
            string? terminator = null;
            if (match[i] >= 0)
            {
                string model = opened.Model[match[i]];
                int content = model.Length - TerminatorLength(model);
                result.Append(model, 0, content);
                terminator = model[content..];
                lastMatchedBox = i;
                lastMatchedShown = match[i];
            }
            else
            {
                // k opened lines replaced by k box lines (a changed block of equal length on both sides of the next
                // matched pair or the ends): paired by position.
                int nextBox = i + 1;
                while (nextBox < n && match[nextBox] < 0)
                    nextBox++;
                int nextShown = nextBox < n ? match[nextBox] : shown.Count;
                bool paired = nextBox - lastMatchedBox == nextShown - lastMatchedShown;
                int partner = lastMatchedShown + 1 + (i - lastMatchedBox - 1);
                result.Append(paired ? Restored(lines[i], shown[partner], opened.Model[partner]) : lines[i]);
            }

            if (i < n - 1)
                result.Append(string.IsNullOrEmpty(terminator) ? opened.LineBreak : terminator);
            else
                result.Append(terminator is null || opened.FinalBreak.Length == 0 ? opened.FinalBreak : terminator);
        }

        return result.ToString();
    }

    /// <summary>A line's text as a box shows it: each control character but a tab, each line or paragraph separator
    /// and each bidi formatting character as U+FFFD, one for one (a TextBox would break the line there, or reorder what
    /// shows).</summary>
    public static string BoxLine(ReadOnlySpan<char> content)
    {
        char[]? output = null;
        for (int i = 0; i < content.Length; i++)
        {
            char c = content[i];
            if (!Replaced(c))
                continue;
            output ??= content.ToArray();
            output[i] = '\uFFFD';
        }

        return output is not null ? new string(output) : content.ToString();
    }

    /// <summary>A line's terminator: 2 for CRLF, 1 for LF, 0 for none (a file's last line).</summary>
    public static int TerminatorLength(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return line.Length == 0 || line[^1] != '\n' ? 0 : line.Length > 1 && line[^2] == '\r' ? 2 : 1;
    }

    /// <summary>
    /// <paramref name="text"/> (a resolution for region <paramref name="region"/> of <paramref name="merge"/>, with the
    /// file's line breaks) with the Output edit box's cleaning (<see cref="BoxLine"/>): in each line, every control
    /// character but a tab, each line or paragraph separator and each bidi formatting character becomes U+FFFD, unless
    /// the line (its terminator left out) is one the region already has, in its base, A, B or Output: such a line keeps
    /// its bytes, as a line the box left unchanged does. The line breaks stay as they are (the AI Apply's,
    /// RepoTabSession.Conflict.cs).
    /// </summary>
    public static string CleanedResolution(string text, ThreeWayMerge merge, int region)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(merge);
        HashSet<string>? known = null;
        var cleaned = new StringBuilder(text.Length);
        int start = 0;
        while (start < text.Length)
        {
            int newline = text.IndexOf('\n', start);
            int end = newline < 0 ? text.Length : newline + 1;
            string line = text[start..end];
            int content = line.Length - TerminatorLength(line);
            string shown = BoxLine(line.AsSpan(0, content));
            if (!string.Equals(shown, line[..content], StringComparison.Ordinal)
                && !(known ??= KnownLines(merge, region)).Contains(line[..content]))
            {
                cleaned.Append(shown).Append(line, content, line.Length - content);
            }
            else
            {
                cleaned.Append(line);
            }

            start = end;
        }

        return cleaned.ToString();
    }

    /// <summary>Region <paramref name="index"/>'s lines in its base, A, B and Output, each without its
    /// terminator.</summary>
    private static HashSet<string> KnownLines(ThreeWayMerge merge, int index)
    {
        MergeRegion region = merge.Regions[index];
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach ((IReadOnlyList<string> lines, LineRange range) in new[]
        {
            (merge.BaseLines, region.Base), (merge.ALines, region.A), (merge.BLines, region.B),
            (merge.OutputLines, region.Output),
        })
        {
            for (int line = range.Start; line < range.End; line++)
                known.Add(lines[line][..(lines[line].Length - TerminatorLength(lines[line]))]);
        }

        return known;
    }

    private static bool Replaced(char c) =>
        (c != '\t' && char.IsControl(c)) || c is '\u2028' or '\u2029' or '\u061C' or '\u200E' or '\u200F'
            or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    /// <summary>
    /// <paramref name="line"/> (a box line that replaced the opened line shown as <paramref name="shown"/>, which the
    /// merge has as <paramref name="model"/>) with the hidden characters back: in its start and its end that are still
    /// as shown, each U+FFFD that stood for another character is that character again. A U+FFFD typed elsewhere stays.
    /// </summary>
    private static string Restored(string line, string shown, string model)
    {
        if (!shown.Contains('\uFFFD', StringComparison.Ordinal))
            return line;
        int length = Math.Min(line.Length, shown.Length);
        int prefix = 0;
        while (prefix < length && line[prefix] == shown[prefix])
            prefix++;
        int suffix = 0;
        while (suffix < length - prefix && line[^(suffix + 1)] == shown[^(suffix + 1)])
            suffix++;
        char[]? output = null;
        for (int k = 0; k < prefix; k++)
        {
            if (shown[k] == '\uFFFD' && model[k] != '\uFFFD')
                (output ??= line.ToCharArray())[k] = model[k];
        }

        for (int k = 1; k <= suffix; k++)
        {
            if (shown[^k] == '\uFFFD' && model[shown.Length - k] != '\uFFFD')
                (output ??= line.ToCharArray())[line.Length - k] = model[shown.Length - k];
        }

        return output is not null ? new string(output) : line;
    }

    /// <summary>For each of <paramref name="lines"/>, the index of the same line in <paramref name="shown"/> when a
    /// minimal line diff keeps it, else -1 (increasing): the common start and end, then a minimal diff of the rest
    /// over the lines both sides have (Myers' walk, else a longest common subsequence table).</summary>
    private static int[] Match(string[] lines, IReadOnlyList<string> shown)
    {
        int n = lines.Length, m = shown.Count;
        var match = new int[n];
        Array.Fill(match, -1);
        int start = 0;
        while (start < n && start < m && string.Equals(lines[start], shown[start], StringComparison.Ordinal))
        {
            match[start] = start;
            start++;
        }

        int endLines = n, endShown = m;
        while (endLines > start && endShown > start
               && string.Equals(lines[endLines - 1], shown[endShown - 1], StringComparison.Ordinal))
        {
            match[--endLines] = --endShown;
        }

        if (endLines == start || endShown == start)
            return match;

        // A line only one side has is never matched: the table runs on the rest.
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int j = start; j < endShown; j++)
            ids.TryAdd(shown[j], ids.Count);
        var inLines = new HashSet<int>();
        var x = new List<int>();
        var xAt = new List<int>();
        for (int i = start; i < endLines; i++)
        {
            if (ids.TryGetValue(lines[i], out int id))
            {
                x.Add(id);
                xAt.Add(i);
                inLines.Add(id);
            }
        }

        var y = new List<int>();
        var yAt = new List<int>();
        for (int j = start; j < endShown; j++)
        {
            int id = ids[shown[j]];
            if (inLines.Contains(id))
            {
                y.Add(id);
                yAt.Add(j);
            }
        }

        int a = x.Count, b = y.Count;
        if (a == 0 || b == 0 || Myers(x, y, xAt, yAt, match))
            return match;
        if ((long)(a + 1) * (b + 1) > MaxCells)
            return match;

        // table[i * (b + 1) + j]: the longest common subsequence of x[i..] and y[j..] (at most min(a, b) <= 2000 under
        // the cap, so a ushort holds it).
        var table = new ushort[(a + 1) * (b + 1)];
        for (int i = a - 1; i >= 0; i--)
        {
            for (int j = b - 1; j >= 0; j--)
            {
                table[i * (b + 1) + j] = x[i] == y[j]
                    ? (ushort)(table[(i + 1) * (b + 1) + j + 1] + 1)
                    : Math.Max(table[(i + 1) * (b + 1) + j], table[i * (b + 1) + j + 1]);
            }
        }

        for (int i = 0, j = 0; i < a && j < b;)
        {
            if (x[i] == y[j])
            {
                match[xAt[i++]] = yAt[j++];
            }
            else if (table[(i + 1) * (b + 1) + j] >= table[i * (b + 1) + j + 1])
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return match;
    }

    /// <summary>
    /// A minimal diff of <paramref name="x"/> and <paramref name="y"/> by Myers' greedy walk (quick when few lines
    /// changed, as in a box edit): each kept pair <c>x[i] = y[j]</c> marks <c>match[xAt[i]] = yAt[j]</c>. False (nothing
    /// marked) when the edit distance would need over <see cref="MaxCells"/> cells of history: the table then decides.
    /// </summary>
    private static bool Myers(List<int> x, List<int> y, List<int> xAt, List<int> yAt, int[] match)
    {
        int a = x.Count, b = y.Count, max = a + b, width = 2 * max + 2, offset = max + 1;
        int maxD = (int)Math.Min(max, MaxCells / width);
        var v = new int[width];
        var trace = new List<int[]>();
        int end = -1;
        for (int d = 0; d <= maxD && end < 0; d++)
        {
            trace.Add((int[])v.Clone());
            for (int k = -d; k <= d; k += 2)
            {
                int i = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1])
                    ? v[offset + k + 1]
                    : v[offset + k - 1] + 1;
                int j = i - k;
                while (i < a && j < b && x[i] == y[j])
                {
                    i++;
                    j++;
                }

                v[offset + k] = i;
                if (i >= a && j >= b)
                {
                    end = d;
                    break;
                }
            }
        }

        if (end < 0)
            return false;

        // Back from the end: each step's snake (its kept pairs), then the move before it.
        int xi = a, yj = b;
        for (int d = end; d > 0; d--)
        {
            int[] before = trace[d];
            int k = xi - yj;
            int previous = k == -d || (k != d && before[offset + k - 1] < before[offset + k + 1]) ? k + 1 : k - 1;
            int previousX = before[offset + previous], previousY = previousX - previous;
            while (xi > previousX && yj > previousY)
                match[xAt[--xi]] = yAt[--yj];
            (xi, yj) = (previousX, previousY);
        }

        while (xi > 0 && yj > 0)
            match[xAt[--xi]] = yAt[--yj];
        return true;
    }
}
