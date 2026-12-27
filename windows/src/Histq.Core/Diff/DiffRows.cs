// The rows of one side of a file's diff as the diff table shows them, built off the UI thread when the diff loads, so
// the table only draws the rows on screen and its cost does not grow with the file: a header row per hunk, then its
// lines with their old and new line numbers, syntax tokens and the changed part of a replaced line; in Split each
// block of removed lines beside the block of added lines after it. Ported from DiffLineTable.swift (DiffSide, DiffRow,
// DiffTableRow, DiffSection, DiffRowBuilder; 15-431) and DiffView.swift (DiffMode, 87-96) at fa39b0c; the PR review
// rows (threads, composer) are M8.
//
// New here: each row's paint record (DiffRowPaint), made with the rows: the text with its control and bidi formatting
// characters replaced one for one (display only, so token and emphasis offsets still hold), and for a line of printable
// ASCII and tabs the coloured pieces a monospaced font draws at column x, so a draw needs no text layout object.
// A long line draws only its first LongLine.Cap units, then a dim mark (LongLine, DiffLineTable.swift 2531-2550 at
// d4011a0).
using System.Globalization;

namespace Histq.Core;

/// <summary>Hunks with git's context, the same hunks side by side (old left, new right), or the whole file with its
/// changes marked.</summary>
public enum DiffMode
{
    Diff,
    Split,
    Full,
}

/// <summary>The <see cref="DiffMode"/> names stored in the diffDefaultMode preference and the titles of the mode
/// tabs.</summary>
public static class DiffModes
{
    /// <summary>"split" or "full"; anything else (none, an unknown value) is Diff.</summary>
    public static DiffMode Parse(string? name) => name switch
    {
        "split" => DiffMode.Split,
        "full" => DiffMode.Full,
        _ => DiffMode.Diff,
    };

    /// <summary>The stored name: "diff", "split" or "full".</summary>
    public static string Name(DiffMode mode) => mode switch
    {
        DiffMode.Split => "split",
        DiffMode.Full => "full",
        _ => "diff",
    };

    /// <summary>The mode tab's title: "Diff", "Split" or "Full file".</summary>
    public static string Title(DiffMode mode) => mode switch
    {
        DiffMode.Split => "Split",
        DiffMode.Full => "Full file",
        _ => "Diff",
    };
}

/// <summary>Which changes a diff section holds.</summary>
public enum DiffSide
{
    /// <summary>The working tree against the index.</summary>
    Unstaged,

    /// <summary>The index against HEAD.</summary>
    Staged,

    /// <summary>A commit or a stash against its first parent, or a compare: read-only.</summary>
    Commit,

    /// <summary>A file git does not track: its lines, read-only.</summary>
    Untracked,

    /// <summary>A file a commit did not change: its lines at that commit, read-only.</summary>
    File,
}

/// <summary>What a <see cref="DiffRow"/> is.</summary>
public enum DiffRowKind
{
    /// <summary>The header of hunk <see cref="DiffRow.Hunk"/>.</summary>
    Hunk,
    Context,
    Added,
    Removed,
}

/// <summary>A range of UTF-16 units of a text (or of columns of a paint record).</summary>
public readonly record struct DiffTextRange(int Start, int Length)
{
    public int End => Start + Length;
}

/// <summary>A run of one colour of a <see cref="DiffRowPaint"/>: <see cref="Text"/> drawn at column
/// <see cref="Column"/> in the colour of <see cref="Kind"/> (<see cref="TokenKind.Plain"/>: the text colour). Columns
/// it does not colour are spaces.</summary>
public readonly record struct DiffPaintPiece(int Column, string Text, TokenKind Kind);

/// <summary>
/// How a row's text is drawn: <see cref="DisplayText"/> (the text with each control or bidi formatting character but a
/// tab replaced by U+FFFD, one for one, and cut by <see cref="LongLine"/>), and for a line of
/// printable ASCII and tabs (<see cref="IsMonospace"/>) its pieces by colour, tabs expanded to the next stop of
/// <see cref="DiffRowPaint.TabWidth"/> columns, cut every <see cref="SegmentColumns"/> columns so a draw skips the
/// pieces outside the viewport; and the changed part's columns. A line with other characters is drawn from
/// <see cref="DisplayText"/> and its tokens by a text layout.
/// </summary>
public sealed class DiffRowPaint
{
    /// <summary>Spaces per tab.</summary>
    public const int TabWidth = 4;

    /// <summary>A piece never spans more columns: a long line draws only the pieces on screen.</summary>
    public const int SegmentColumns = 128;

    /// <summary>The longest text drawn, in UTF-16 units: a hostile minified line stays cheap to lay out
    /// (<see cref="LongLine.Cap"/>).</summary>
    public const int MaxDisplayLength = LongLine.Cap;

    private static readonly DiffPaintPiece[] NoPieces = [];

    private DiffRowPaint(
        string display, bool cut, bool monospace, int columns, DiffPaintPiece[] pieces, DiffTextRange? emphasis)
    {
        DisplayText = display;
        IsCut = cut;
        IsMonospace = monospace;
        Columns = columns;
        Pieces = pieces;
        EmphasisColumns = emphasis;
    }

    /// <summary>The text to draw: control and bidi formatting characters (but tabs) replaced by U+FFFD one for one, cut
    /// by <see cref="LongLine"/>. Only for drawing: copy, search and the editor use the row's whole text.</summary>
    public string DisplayText { get; }

    /// <summary>The line was cut (<see cref="LongLine"/>): <see cref="LongLine.Mark"/> draws after
    /// <see cref="DisplayText"/>, from column <see cref="TextColumns"/>.</summary>
    public bool IsCut { get; }

    /// <summary>The columns of <see cref="DisplayText"/> alone (<see cref="Columns"/> without the mark).</summary>
    public int TextColumns => IsCut ? Columns - LongLine.Mark.Length : Columns;

    /// <summary><see cref="DisplayText"/> as wide as the row draws, for measuring a wrapped row: with one ASCII column
    /// per mark character when cut (LongLine.measured).</summary>
    public string MeasuredText => IsCut ? DisplayText + LongLine.MeasureStandIn : DisplayText;

    /// <summary>Every character is printable ASCII or a tab: the pieces draw it in a monospaced font.</summary>
    public bool IsMonospace { get; }

    /// <summary>The text's width in columns (tabs expanded) when monospaced, its length otherwise; plus the mark's
    /// length when cut (<see cref="IsCut"/>), so the row scrolls to the mark's end.</summary>
    public int Columns { get; }

    /// <summary>The coloured pieces (monospaced only), by segment, then by kind.</summary>
    public DiffPaintPiece[] Pieces { get; }

    /// <summary>The changed part's columns (monospaced only).</summary>
    public DiffTextRange? EmphasisColumns { get; }

    /// <summary>The paint record of <paramref name="text"/> with <paramref name="tokens"/> and the changed part
    /// <paramref name="emphasis"/> (UTF-16 ranges of the text).</summary>
    public static DiffRowPaint Make(string text, IReadOnlyList<SyntaxToken> tokens, DiffTextRange? emphasis)
    {
        var display = Display(text);
        var cut = display.Length < text.Length;
        var markColumns = cut ? LongLine.Mark.Length : 0;
        if (!IsPrintableAscii(display))
        {
            return new DiffRowPaint(display, cut, false, display.Length + markColumns, NoPieces, null);
        }

        // Each unit's column, and the expanded line with each column's kind (null: blank).
        var columnOf = new int[display.Length + 1];
        var column = 0;
        for (var index = 0; index < display.Length; index++)
        {
            columnOf[index] = column;
            column += display[index] == '\t' ? TabWidth - column % TabWidth : 1;
        }

        columnOf[display.Length] = column;
        var columns = column;
        var ink = new char[columns];
        var kinds = new TokenKind[columns];
        Array.Fill(ink, ' ');
        Array.Fill(kinds, TokenKind.Plain);
        for (var index = 0; index < display.Length; index++)
        {
            if (display[index] != '\t')
            {
                ink[columnOf[index]] = display[index];
            }
        }

        foreach (var token in tokens)
        {
            var start = Math.Clamp(token.Start, 0, display.Length);
            var end = Math.Clamp(token.Start + token.Length, start, display.Length);
            for (var index = start; index < end; index++)
            {
                if (display[index] != '\t')
                {
                    kinds[columnOf[index]] = token.Kind;
                }
            }
        }

        var pieces = new List<DiffPaintPiece>();
        var first = new int[(int)TokenKind.Plain + 1];
        var last = new int[first.Length];
        for (var segment = 0; segment < columns; segment += SegmentColumns)
        {
            var end = Math.Min(columns, segment + SegmentColumns);
            Array.Fill(first, -1);
            for (var at = segment; at < end; at++)
            {
                if (ink[at] == ' ')
                {
                    continue;
                }

                var kind = (int)kinds[at];
                if (first[kind] < 0)
                {
                    first[kind] = at;
                }

                last[kind] = at;
            }

            for (var kind = 0; kind < first.Length; kind++)
            {
                if (first[kind] < 0)
                {
                    continue;
                }

                var piece = new char[last[kind] - first[kind] + 1];
                for (var at = first[kind]; at <= last[kind]; at++)
                {
                    piece[at - first[kind]] = (int)kinds[at] == kind ? ink[at] : ' ';
                }

                pieces.Add(new DiffPaintPiece(first[kind], new string(piece), (TokenKind)kind));
            }
        }

        DiffTextRange? marked = null;
        if (emphasis is { } range && range.Start >= 0 && range.End <= display.Length && range.Length > 0)
        {
            marked = new DiffTextRange(columnOf[range.Start], columnOf[range.End] - columnOf[range.Start]);
        }

        return new DiffRowPaint(display, cut, true, columns + markColumns, [.. pieces], marked);
    }

    /// <summary>
    /// <paramref name="text"/> cut by <see cref="LongLine"/> (before the text element holding unit
    /// <see cref="LongLine.Cap"/>) with each control character but a tab, each bidi formatting character and each line
    /// or paragraph separator replaced by U+FFFD, one unit for one, so a hostile line can neither reorder what shows nor
    /// shift the token offsets.
    /// </summary>
    public static string Display(string text)
    {
        var length = LongLine.VisibleLength(text);

        char[]? output = null;
        for (var index = 0; index < length; index++)
        {
            var c = text[index];
            if (!Replaced(c))
            {
                continue;
            }

            output ??= text.ToCharArray(0, length);
            output[index] = '\uFFFD';
        }

        return output is not null ? new string(output) : length < text.Length ? text[..length] : text;
    }

    private static bool Replaced(char c) =>
        (c != '\t' && char.IsControl(c)) || c is '\u2028' or '\u2029' or '\u061C' or '\u200E' or '\u200F'
            or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    private static bool IsPrintableAscii(string text)
    {
        foreach (var c in text)
        {
            if (c != '\t' && c is < ' ' or > '~')
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// A line longer than <see cref="Cap"/> UTF-16 units draws only its first part, then a dim <see cref="Mark"/> (in the
/// line numbers' colour): laying out a 1 MB line costs too much per draw (LongLine in App/Diff/DiffLineTable.swift
/// 2531-2550 at d4011a0). The row keeps the whole line, so copy, selection, search and the editor get it all.
/// </summary>
public static class LongLine
{
    /// <summary>The longest text drawn, in UTF-16 units.</summary>
    public const int Cap = 10_000;

    /// <summary>Drawn after a cut line.</summary>
    public const string Mark = " … line truncated";

    /// <summary>One ASCII column per <see cref="Mark"/> character, to measure a cut row as it draws.</summary>
    public const string MeasureStandIn = "xxxxxxxxxxxxxxxxx";

    /// <summary>How far before the cap <see cref="VisibleLength"/> looks for a text element's start.</summary>
    private const int Window = 1_024;

    /// <summary><paramref name="text"/> is longer than <see cref="Cap"/>: it draws cut, with the mark.</summary>
    public static bool IsCut(string text) => text.Length > Cap;

    /// <summary>The part of <paramref name="text"/> that draws; null when it all does.</summary>
    public static string? Visible(string text) => IsCut(text) ? text[..VisibleLength(text)] : null;

    /// <summary>
    /// How many of <paramref name="text"/>'s units draw: all of a line up to <see cref="Cap"/>, else those before the
    /// text element (<see cref="StringInfo"/>) holding unit <see cref="Cap"/>, so a cut never splits a surrogate pair
    /// or a combining sequence. Only the text near the cap is read: the walk starts at the closest printable ASCII unit
    /// at or before the cap (a text element starts there, unless a rare prepended concatenation mark comes before it),
    /// at most <see cref="Window"/> units back; with no ASCII that close (a hostile run of combining marks, a flag or a
    /// joined emoji sequence) the walk starts at the window's start, so the cut still lands between two scalars.
    /// </summary>
    public static int VisibleLength(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= Cap)
        {
            return text.Length;
        }

        var floor = Cap - Window;
        var start = Cap;
        while (start > floor && text[start] is < ' ' or > '~')
        {
            start--;
        }

        if (char.IsLowSurrogate(text[start]))
        {
            start--;
        }

        // The element's end is decided by the units up to the scalar at the cap: read no further.
        var span = text.AsSpan(0, Math.Min(text.Length, Cap + 2));
        var at = start;
        while (true)
        {
            var length = StringInfo.GetNextTextElementLength(span[at..]);
            if (length <= 0 || at + length > Cap)
            {
                return at;
            }

            at += length;
        }
    }
}

/// <summary>One row of a diff table: a hunk header or a line, with its tokens, its changed part and its paint
/// record.</summary>
public sealed class DiffRow
{
    internal DiffRow(
        DiffRowKind kind, int hunk, DiffLineID? id, int? oldLine, int? newLine, string text,
        IReadOnlyList<SyntaxToken> tokens)
    {
        Kind = kind;
        Hunk = hunk;
        Id = id;
        OldLine = oldLine;
        NewLine = newLine;
        Text = text;
        Tokens = tokens;
    }

    public DiffRowKind Kind { get; }

    /// <summary>The hunk the row heads or belongs to.</summary>
    public int Hunk { get; }

    /// <summary>The line in its <see cref="FileDiff"/> (what a patch selects); null for a hunk header and a combined
    /// diff's line (read-only).</summary>
    public DiffLineID? Id { get; }

    public int? OldLine { get; }

    public int? NewLine { get; }

    /// <summary>The line without its line break (a CR before it dropped too), or the hunk header's text. Raw: draw it
    /// through <see cref="Paint"/>.</summary>
    public string Text { get; }

    public IReadOnlyList<SyntaxToken> Tokens { get; }

    /// <summary>The changed part of a replaced line (UTF-16 range of <see cref="Text"/>), when a removed line and an
    /// added line pair up.</summary>
    public DiffTextRange? Emphasis { get; internal set; }

    /// <summary>How the row's text is drawn; made with the rows (<see cref="DiffSection"/>).</summary>
    public DiffRowPaint Paint { get; internal set; } = null!;

    /// <summary>The old and new line numbers as text (null where the row has none).</summary>
    public string? OldNumber { get; internal set; }

    public string? NewNumber { get; internal set; }

    public bool IsLine => Kind != DiffRowKind.Hunk;

    public bool IsChange => Kind is DiffRowKind.Added or DiffRowKind.Removed;
}

/// <summary>One row of the table: a unified row (a line or a hunk header), or in Split a pair of an old line (left) and
/// a new line (right), either missing where the other side has more lines. A context line is the same row on both
/// sides.</summary>
public sealed class DiffTableRow
{
    private DiffTableRow(DiffRow? single, DiffRow? old, DiffRow? @new)
    {
        Single = single;
        Old = old;
        New = @new;
    }

    /// <summary>The unified row; null for a pair.</summary>
    public DiffRow? Single { get; }

    /// <summary>A pair's old line (left); null when the new side has more lines, or for a unified row.</summary>
    public DiffRow? Old { get; }

    /// <summary>A pair's new line (right).</summary>
    public DiffRow? New { get; }

    public bool IsPair => Single is null;

    /// <summary>The hunk whose header this row is; null for a line.</summary>
    public int? HunkHeader => Single is { Kind: DiffRowKind.Hunk } row ? row.Hunk : null;

    /// <summary>A line (or a split pair of lines), not a hunk header.</summary>
    public bool IsLine => Single?.IsLine ?? true;

    public bool IsChange => Single?.IsChange ?? (Old?.IsChange == true || New?.IsChange == true);

    public static DiffTableRow Of(DiffRow row) => new(row, null, null);

    public static DiffTableRow Pair(DiffRow? old, DiffRow? @new) => new(null, old, @new);
}

/// <summary>One card of a file's diff: the changes of one side, as rows for every mode, made off the UI thread.</summary>
public sealed class DiffSection
{
    private readonly DiffTableRow[] _diffTable;
    private readonly DiffTableRow[] _fullTable;
    private readonly DiffTableRow[] _splitTable;
    private readonly int[] _diffStarts;
    private readonly int[] _fullStarts;
    private readonly int[] _splitStarts;

    private DiffSection(DiffSide side, FileDiff diff, FileDiff? full, Language? language)
    {
        Side = side;
        Diff = diff;
        Full = full;
        var tokens = DiffRowBuilder.Tokens(full ?? diff, language);
        Rows = DiffRowBuilder.Rows(diff, tokens);
        FullRows = full is null ? Rows : DiffRowBuilder.Rows(full, tokens);
        var numbers = new Dictionary<int, string>();
        Paint(Rows, numbers);
        if (!ReferenceEquals(FullRows, Rows))
        {
            Paint(FullRows, numbers);
        }

        _diffTable = [.. Rows.Select(DiffTableRow.Of)];
        _fullTable = ReferenceEquals(FullRows, Rows) ? _diffTable : [.. FullRows.Select(DiffTableRow.Of)];
        _splitTable = [.. DiffRowBuilder.Split(Rows)];
        _diffStarts = DiffJump.ChangeStarts(_diffTable);
        _fullStarts = ReferenceEquals(_fullTable, _diffTable) ? _diffStarts : DiffJump.ChangeStarts(_fullTable);
        _splitStarts = DiffJump.ChangeStarts(_splitTable);
        Additions = diff.Additions;
        Deletions = diff.Deletions;
        LargestLine = numbers.Count == 0 ? 0 : numbers.Keys.Max();
        DiffColumns = Rows.Count == 0 ? 0 : Rows.Max(row => row.Paint.Columns);
        FullColumns = ReferenceEquals(FullRows, Rows) ? DiffColumns : FullRows.Count == 0 ? 0 : FullRows.Max(row => row.Paint.Columns);
    }

    public DiffSide Side { get; }

    /// <summary>git's diff with its usual context (Diff and Split modes).</summary>
    public FileDiff Diff { get; }

    /// <summary>The same diff with the whole file as context (Full file mode); null when git gave none.</summary>
    public FileDiff? Full { get; }

    public IReadOnlyList<DiffRow> Rows { get; }

    public IReadOnlyList<DiffRow> FullRows { get; }

    public int Additions { get; }

    public int Deletions { get; }

    public bool IsBinary => Diff.IsBinary;

    /// <summary>The largest line number of any row (the number gutters' width).</summary>
    public int LargestLine { get; }

    /// <summary>The widest row of Diff mode, in columns (unwrapped, the table scrolls sideways that far).</summary>
    public int DiffColumns { get; }

    /// <summary>The widest row of Full file mode, in columns.</summary>
    public int FullColumns { get; }

    /// <summary>The section of <paramref name="diff"/> (and its full-context twin <paramref name="full"/>); null when
    /// git printed no diff for this side. Tokens come from scanning the full-context diff from the file's first line,
    /// one scan state per side, so a hunk that starts inside a block comment is coloured right.</summary>
    public static DiffSection? Make(DiffSide side, FileDiff? diff, FileDiff? full, Language? language) =>
        diff is null ? null : new DiffSection(side, diff, full, language);

    /// <summary>
    /// An untracked file's text (<paramref name="data"/>, read from disk) as one hunk of added lines numbered from 1
    /// (DiffSection(untracked:) in DiffLineTable.swift at fa39b0c), on <see cref="DiffSide.Untracked"/>: read-only, git
    /// has no diff for it. Lines split on <c>\n</c> (a <c>\r</c> before it stays, as git prints it); a last line without
    /// a final line break is marked so; an empty file has no hunk. The caller tells a binary file first.
    /// </summary>
    public static DiffSection Untracked(string path, byte[] data, Language? language)
    {
        var lines = new List<DiffLine>();
        var start = 0;
        while (start < data.Length)
        {
            var end = Array.IndexOf(data, (byte)'\n', start);
            var last = end < 0;
            var stop = last ? data.Length : end;
            lines.Add(new DiffLine(DiffLineKind.Added, data[start..stop], null, lines.Count + 1, NoNewlineAtEnd: last));
            start = stop + 1;
        }

        IReadOnlyList<DiffHunk> hunks = lines.Count == 0 ? [] : [new DiffHunk(0, 0, 1, lines.Count, "", lines)];
        var diff = new FileDiff(
            FileDiffChange.Added, null, System.Text.Encoding.UTF8.GetBytes(path), null, null, null, isBinary: false,
            isCombined: false, ignoresWhitespace: false, hunks, []);
        return new DiffSection(DiffSide.Untracked, diff, null, language);
    }

    /// <summary>
    /// A file a commit did not change (<paramref name="data"/>, its blob at that commit) as one hunk of context lines
    /// numbered from 1 on both sides (DiffSection(unchanged:) in DiffLineTable.swift at d4ecc67), on
    /// <see cref="DiffSide.File"/>: read-only, no change to act on. Lines split as <see cref="Untracked"/> splits them;
    /// an empty file has no hunk. The caller tells a binary file first.
    /// </summary>
    public static DiffSection Unchanged(string path, byte[] data, Language? language)
    {
        var lines = new List<DiffLine>();
        var start = 0;
        while (start < data.Length)
        {
            var end = Array.IndexOf(data, (byte)'\n', start);
            var last = end < 0;
            var stop = last ? data.Length : end;
            var number = lines.Count + 1;
            lines.Add(new DiffLine(DiffLineKind.Context, data[start..stop], number, number, NoNewlineAtEnd: last));
            start = stop + 1;
        }

        IReadOnlyList<DiffHunk> hunks = lines.Count == 0 ? [] : [new DiffHunk(1, lines.Count, 1, lines.Count, "", lines)];
        var name = System.Text.Encoding.UTF8.GetBytes(path);
        var diff = new FileDiff(
            FileDiffChange.Modified, name, name, null, null, null, isBinary: false, isCombined: false,
            ignoresWhitespace: false, hunks, []);
        return new DiffSection(DiffSide.File, diff, null, language);
    }

    /// <summary>The table's rows in <paramref name="mode"/>.</summary>
    public IReadOnlyList<DiffTableRow> TableRows(DiffMode mode) => mode switch
    {
        DiffMode.Split => _splitTable,
        DiffMode.Full => _fullTable,
        _ => _diffTable,
    };

    /// <summary>The first row of each block of changed rows in <paramref name="mode"/>, in order (Previous / Next
    /// Change).</summary>
    public IReadOnlyList<int> ChangeStarts(DiffMode mode) => mode switch
    {
        DiffMode.Split => _splitStarts,
        DiffMode.Full => _fullStarts,
        _ => _diffStarts,
    };

    /// <summary>The diff whose line ids the rows of <paramref name="mode"/> carry: the one a patch is built from.</summary>
    public FileDiff File(DiffMode mode) => mode == DiffMode.Full ? Full ?? Diff : Diff;

    /// <summary>Each row's paint record and line number texts (one string per number, shared).</summary>
    private static void Paint(IReadOnlyList<DiffRow> rows, Dictionary<int, string> numbers)
    {
        foreach (var row in rows)
        {
            row.Paint = DiffRowPaint.Make(row.Text, row.Tokens, row.Emphasis);
            row.OldNumber = Number(row.OldLine, numbers);
            row.NewNumber = Number(row.NewLine, numbers);
        }
    }

    private static string? Number(int? line, Dictionary<int, string> numbers)
    {
        if (line is not { } value)
        {
            return null;
        }

        if (!numbers.TryGetValue(value, out var text))
        {
            text = value.ToString(CultureInfo.InvariantCulture);
            numbers[value] = text;
        }

        return text;
    }
}

/// <summary>Builds the rows of a diff, off the UI thread.</summary>
public static class DiffRowBuilder
{
    /// <summary>Each side's tokens by line number.</summary>
    public sealed class SideTokens
    {
        public Dictionary<int, IReadOnlyList<SyntaxToken>> Old { get; } = [];

        public Dictionary<int, IReadOnlyList<SyntaxToken>> New { get; } = [];
    }

    /// <summary>The longest line scanned for tokens, in UTF-16 units (longer ones stay plain).</summary>
    private const int MaxScannedLength = 10_000;

    /// <summary>A line pair is compared for its changed part only below this length.</summary>
    private const int MaxComparedLength = 2000;

    /// <summary>Scans <paramref name="source"/>'s lines in order, the old side's lines (context and removed) with one
    /// state and the new side's (context and added) with another. With the full-context diff that is every line of both
    /// files. No language: no tokens.</summary>
    public static SideTokens Tokens(FileDiff source, Language? language)
    {
        var tokens = new SideTokens();
        if (language is null)
        {
            return tokens;
        }

        List<(int Number, string Text)> oldLines = [], newLines = [];
        foreach (var hunk in source.Hunks)
        {
            foreach (var line in hunk.Lines)
            {
                var text = Display(line.Text);
                if (text.Length > MaxScannedLength)
                {
                    continue;
                }

                if (line.Kind != DiffLineKind.Added && line.OldLine is { } oldNumber)
                {
                    oldLines.Add((oldNumber, text));
                }

                if (line.Kind != DiffLineKind.Removed && line.NewLine is { } newNumber)
                {
                    newLines.Add((newNumber, text));
                }
            }
        }

        Scan(oldLines, tokens.Old, language);
        Scan(newLines, tokens.New, language);
        return tokens;
    }

    /// <summary>One side's lines in order, in batches with one state; of a number that comes twice, the last line's
    /// tokens stay.</summary>
    private static void Scan(
        List<(int Number, string Text)> lines, Dictionary<int, IReadOnlyList<SyntaxToken>> tokens, Language language)
    {
        var state = new ScanState();
        // At most MaxScannedLength units a line, so a batch's reply stays below 1 GB.
        foreach (var batch in lines.Chunk(8192))
        {
            var scanned = SyntaxScanner.ScanLines(Array.ConvertAll(batch, line => line.Text), ref state, language);
            for (var i = 0; i < batch.Length; i++)
            {
                tokens[batch[i].Number] = scanned[i];
            }
        }
    }

    /// <summary>A header row per hunk, then its lines, the changed parts of replaced lines marked. A combined diff's
    /// lines get no id: PatchBuilder refuses them.</summary>
    public static IReadOnlyList<DiffRow> Rows(FileDiff file, SideTokens tokens)
    {
        var rows = new List<DiffRow>(file.Hunks.Count + file.Hunks.Sum(hunk => hunk.Lines.Count));
        for (var hunkIndex = 0; hunkIndex < file.Hunks.Count; hunkIndex++)
        {
            var hunk = file.Hunks[hunkIndex];
            var header = string.Create(
                CultureInfo.InvariantCulture,
                $"@@ -{hunk.OldStart},{hunk.OldCount} +{hunk.NewStart},{hunk.NewCount} @@");
            rows.Add(new DiffRow(
                DiffRowKind.Hunk, hunkIndex, null, null, null,
                hunk.Section.Length == 0 ? header : header + " " + hunk.Section, []));
            var first = rows.Count;
            for (var lineIndex = 0; lineIndex < hunk.Lines.Count; lineIndex++)
            {
                var line = hunk.Lines[lineIndex];
                var kind = line.Kind switch
                {
                    DiffLineKind.Added => DiffRowKind.Added,
                    DiffLineKind.Removed => DiffRowKind.Removed,
                    _ => DiffRowKind.Context,
                };
                IReadOnlyList<SyntaxToken>? lineTokens = null;
                if (line.Kind == DiffLineKind.Removed)
                {
                    if (line.OldLine is { } number)
                    {
                        tokens.Old.TryGetValue(number, out lineTokens);
                    }
                }
                else if (line.NewLine is { } number)
                {
                    tokens.New.TryGetValue(number, out lineTokens);
                }

                rows.Add(new DiffRow(
                    kind, hunkIndex, file.IsCombined ? null : new DiffLineID(hunkIndex, lineIndex), line.OldLine,
                    line.NewLine, Display(line.Text), lineTokens ?? []));
            }

            MarkChanges(rows, first);
        }

        return rows;
    }

    /// <summary><paramref name="rows"/> side by side: a context line on both sides, each block of removed lines next to
    /// the block of added lines right after it (line by line, the shorter block padded with empty cells), a hunk header
    /// across both.</summary>
    public static IReadOnlyList<DiffTableRow> Split(IReadOnlyList<DiffRow> rows)
    {
        var result = new List<DiffTableRow>(rows.Count);
        var index = 0;
        while (index < rows.Count)
        {
            var row = rows[index];
            switch (row.Kind)
            {
                case DiffRowKind.Hunk:
                    result.Add(DiffTableRow.Of(row));
                    index++;
                    break;
                case DiffRowKind.Context:
                    result.Add(DiffTableRow.Pair(row, row));
                    index++;
                    break;
                default:
                    var removedStart = index;
                    while (index < rows.Count && rows[index].Kind == DiffRowKind.Removed)
                    {
                        index++;
                    }

                    var addedStart = index;
                    while (index < rows.Count && rows[index].Kind == DiffRowKind.Added)
                    {
                        index++;
                    }

                    var removed = addedStart - removedStart;
                    var added = index - addedStart;
                    for (var offset = 0; offset < Math.Max(removed, added); offset++)
                    {
                        result.Add(DiffTableRow.Pair(
                            offset < removed ? rows[removedStart + offset] : null,
                            offset < added ? rows[addedStart + offset] : null));
                    }

                    break;
            }
        }

        return result;
    }

    /// <summary>The text to show: without the CR of a CRLF line.</summary>
    public static string Display(string text) => text.EndsWith('\r') ? text[..^1] : text;

    /// <summary>Pairs each block of removed lines with the block of added lines right after it when both have as many
    /// lines, and marks what changed in each pair (between the common start and the common end).</summary>
    private static void MarkChanges(List<DiffRow> rows, int start)
    {
        var index = start;
        while (index < rows.Count)
        {
            if (rows[index].Kind != DiffRowKind.Removed)
            {
                index++;
                continue;
            }

            var removedEnd = index;
            while (removedEnd < rows.Count && rows[removedEnd].Kind == DiffRowKind.Removed)
            {
                removedEnd++;
            }

            var addedEnd = removedEnd;
            while (addedEnd < rows.Count && rows[addedEnd].Kind == DiffRowKind.Added)
            {
                addedEnd++;
            }

            if (removedEnd - index == addedEnd - removedEnd)
            {
                for (var offset = 0; offset < removedEnd - index; offset++)
                {
                    var (oldRange, newRange) = ChangedRanges(rows[index + offset].Text, rows[removedEnd + offset].Text);
                    rows[index + offset].Emphasis = oldRange;
                    rows[removedEnd + offset].Emphasis = newRange;
                }
            }

            index = addedEnd;
        }
    }

    /// <summary>The parts of <paramref name="old"/> and <paramref name="new"/> between their common prefix and suffix;
    /// nulls when nothing is common (the whole line changed: the band says it already) or when a line is too long to be
    /// worth it.</summary>
    internal static (DiffTextRange? Old, DiffTextRange? New) ChangedRanges(string old, string @new)
    {
        if (old.Length >= MaxComparedLength || @new.Length >= MaxComparedLength)
        {
            return (null, null);
        }

        var shorter = Math.Min(old.Length, @new.Length);
        var prefix = 0;
        while (prefix < shorter && old[prefix] == @new[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (suffix < shorter - prefix && old[old.Length - 1 - suffix] == @new[@new.Length - 1 - suffix])
        {
            suffix++;
        }

        if (prefix + suffix == 0)
        {
            return (null, null);
        }

        var oldLength = old.Length - prefix - suffix;
        var newLength = @new.Length - prefix - suffix;
        return (oldLength > 0 ? new DiffTextRange(prefix, oldLength) : null,
            newLength > 0 ? new DiffTextRange(prefix, newLength) : null);
    }
}

/// <summary>
/// The size check before a file's diff is read (RepoSession.swift's largestSize at fa39b0c, made stricter): the object
/// names <c>git cat-file --batch-check="%(objecttype) %(objectsize)"</c> is asked for, and the largest size its answer
/// gives. The diff reads both paths of a rename as literal pathspecs on both sides, and a literal pathspec that names a
/// folder diffs every file under it, so every path is checked on every side, and anything but a file (a tree, a
/// commit) or an answer that does not read as one makes the size unknown: the diff is then not read.
/// </summary>
public static class DiffSizeCheck
{
    /// <summary>The names to check: each of <paramref name="path"/> and <paramref name="original"/> (a rename's old
    /// path; null for none) at <paramref name="newRevision"/> and at <paramref name="oldRevision"/> (null for a side
    /// that is not a revision, such as the working tree), as <c>&lt;rev&gt;:&lt;path&gt;</c>, without duplicates.</summary>
    public static IReadOnlyList<string> Objects(string? newRevision, string? oldRevision, string path, string? original)
    {
        var names = new List<string>();
        foreach (var revision in new[] { newRevision, oldRevision })
        {
            if (revision is null)
            {
                continue;
            }

            foreach (var name in original is null ? new[] { path } : [path, original])
            {
                var objectName = revision + ":" + name;
                if (!names.Contains(objectName, StringComparer.Ordinal))
                {
                    names.Add(objectName);
                }
            }
        }

        return names;
    }

    /// <summary>The batch's stdin: one name per line; null when a name has a line break (it would split on stdin, and
    /// git drops a CR at a line's end), so its size is unknown.</summary>
    public static byte[]? Input(IReadOnlyList<string> names)
    {
        foreach (var name in names)
        {
            if (name.Contains('\n', StringComparison.Ordinal) || name.Contains('\r', StringComparison.Ordinal))
            {
                return null;
            }
        }

        return System.Text.Encoding.UTF8.GetBytes(string.Concat(names.Select(name => name + "\n")));
    }

    /// <summary>
    /// The largest size <paramref name="output"/> gives for <paramref name="names"/> (one line per name, in order):
    /// <c>blob &lt;size&gt;</c>, or <c>&lt;name&gt; missing</c> for no such object on that side (0). Null when a line is
    /// anything else (a tree, a commit, an ambiguous name, an unparseable size) or the lines do not match the names.
    /// </summary>
    public static long? Largest(IReadOnlyList<string> names, string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != names.Count)
        {
            return null;
        }

        long size = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (string.Equals(lines[i], names[i] + " missing", StringComparison.Ordinal))
            {
                continue;
            }

            if (!lines[i].StartsWith("blob ", StringComparison.Ordinal)
                || !long.TryParse(lines[i].AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
            {
                return null;
            }

            size = Math.Max(size, bytes);
        }

        return size;
    }
}
