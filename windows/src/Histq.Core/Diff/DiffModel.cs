// The diff model: unified diffs (`git diff`, `git diff --cached`, `git diff-tree`) as files, hunks and lines, and git's
// C-style path quoting. DiffReader loads and parses them.
//
// A line keeps its exact bytes (CR, non-UTF-8 text) so PatchBuilder can replay it, and header paths are C-unquoted byte
// for byte (git always quotes control bytes, `"` and `\`, and bytes >= 0x80 unless the repo sets `core.quotePath=false`,
// which leaves them raw; both forms parse). Ported from DiffModel.swift (1-161, 608-750) at fa39b0c.
using System.Globalization;
using System.Text;

namespace Histq.Core;

/// <summary>What a <see cref="DiffLine"/> is.</summary>
public enum DiffLineKind
{
    Context,
    Added,
    Removed,
}

/// <summary>One line of a hunk. Equal when every field and the content bytes are equal.</summary>
/// <param name="Content">The line's bytes as in the file, without the prefix column(s) and without the <c>\n</c>.</param>
/// <param name="OldLine">The line number in the old file (the first parent for a combined diff); null for an added line.</param>
/// <param name="NewLine">The line number in the new file; null for a removed line.</param>
/// <param name="NoNewlineAtEnd">git printed <c>\ No newline at end of file</c> after this line.</param>
/// <param name="CombinedMarkers">The prefix columns of a combined (<c>--cc</c>) diff, one per parent (e.g. <c>"+ "</c>);
/// null in a two-way diff.</param>
public sealed record DiffLine(
    DiffLineKind Kind, byte[] Content, int? OldLine, int? NewLine, bool NoNewlineAtEnd = false,
    string? CombinedMarkers = null)
{
    /// <summary><see cref="Content"/> decoded as UTF-8 (invalid bytes replaced), for display.</summary>
    public string Text => Encoding.UTF8.GetString(Content);

    public bool IsChange => Kind != DiffLineKind.Context;

    public bool Equals(DiffLine? other) =>
        other is not null && Kind == other.Kind && OldLine == other.OldLine && NewLine == other.NewLine
        && NoNewlineAtEnd == other.NoNewlineAtEnd
        && string.Equals(CombinedMarkers, other.CombinedMarkers, StringComparison.Ordinal)
        && Content.AsSpan().SequenceEqual(other.Content);

    public override int GetHashCode() => HashCode.Combine(Kind, Content.Length, OldLine, NewLine, NoNewlineAtEnd);
}

/// <summary>
/// One <c>@@ -oldStart,oldCount +newStart,newCount @@ section</c> hunk. For a combined diff the old range is the first
/// parent's.
/// </summary>
/// <param name="Section">The text git printed after the closing <c>@@</c> (usually the enclosing function), without the space.</param>
public sealed record DiffHunk(
    int OldStart, int OldCount, int NewStart, int NewCount, string Section, IReadOnlyList<DiffLine> Lines)
{
    public bool Equals(DiffHunk? other) =>
        other is not null && OldStart == other.OldStart && OldCount == other.OldCount && NewStart == other.NewStart
        && NewCount == other.NewCount && string.Equals(Section, other.Section, StringComparison.Ordinal)
        && Lines.SequenceEqual(other.Lines);

    public override int GetHashCode() => HashCode.Combine(OldStart, OldCount, NewStart, NewCount, Lines.Count);
}

/// <summary>A line of a <see cref="FileDiff"/>: its hunk index and its index in that hunk's lines.</summary>
public readonly record struct DiffLineID(int Hunk, int Line) : IComparable<DiffLineID>
{
    public int CompareTo(DiffLineID other)
    {
        var hunk = Hunk.CompareTo(other.Hunk);
        return hunk != 0 ? hunk : Line.CompareTo(other.Line);
    }

    public static bool operator <(DiffLineID left, DiffLineID right) => left.CompareTo(right) < 0;

    public static bool operator >(DiffLineID left, DiffLineID right) => left.CompareTo(right) > 0;

    public static bool operator <=(DiffLineID left, DiffLineID right) => left.CompareTo(right) <= 0;

    public static bool operator >=(DiffLineID left, DiffLineID right) => left.CompareTo(right) >= 0;
}

/// <summary>How a <see cref="FileDiff"/> changed its file.</summary>
public enum FileDiffChange
{
    Added,
    Deleted,
    Modified,
    Renamed,
    Copied,
}

/// <summary>The diff of one file.</summary>
public sealed class FileDiff
{
    internal FileDiff(
        FileDiffChange change, byte[]? oldPath, byte[]? newPath, string? oldMode, string? newMode, int? similarity,
        bool isBinary, bool isCombined, bool ignoresWhitespace, IReadOnlyList<DiffHunk> hunks,
        IReadOnlyList<byte[]> headerLines)
    {
        Change = change;
        OldPathBytes = oldPath;
        NewPathBytes = newPath;
        OldPath = oldPath is null ? null : Encoding.UTF8.GetString(oldPath);
        NewPath = newPath is null ? null : Encoding.UTF8.GetString(newPath);
        OldMode = oldMode;
        NewMode = newMode;
        Similarity = similarity;
        IsBinary = isBinary;
        IsCombined = isCombined;
        IgnoresWhitespace = ignoresWhitespace;
        Hunks = hunks;
        HeaderLines = headerLines;
    }

    public FileDiffChange Change { get; }

    /// <summary>The path before the change, relative to the repository root; null for an added file.</summary>
    public string? OldPath { get; }

    /// <summary>The path after the change; null for a deleted file.</summary>
    public string? NewPath { get; }

    /// <summary>The octal mode such as <c>100644</c>, when git printed it (a mode change, an added or a deleted file).</summary>
    public string? OldMode { get; }

    public string? NewMode { get; }

    /// <summary>The rename or copy score in percent.</summary>
    public int? Similarity { get; }

    /// <summary>git printed <c>Binary files ... differ</c> (or a binary patch): there are no hunks.</summary>
    public bool IsBinary { get; }

    /// <summary>A combined diff of a merge (<c>--cc</c>): read-only, PatchBuilder refuses it.</summary>
    public bool IsCombined { get; }

    /// <summary>
    /// Read with whitespace ignored (<c>-w</c>): its lines need not match the file, so it is read-only, PatchBuilder
    /// refuses it.
    /// </summary>
    public bool IgnoresWhitespace { get; }

    public IReadOnlyList<DiffHunk> Hunks { get; }

    /// <summary>The raw header lines, <c>diff ...</c> through <c>+++ ...</c>, as git printed them.</summary>
    internal IReadOnlyList<byte[]> HeaderLines { get; }

    /// <summary>The unquoted path bytes (exact, even when they are not UTF-8).</summary>
    internal byte[]? OldPathBytes { get; }

    internal byte[]? NewPathBytes { get; }

    /// <summary>The path to show: the new path, or the old one for a deleted file.</summary>
    public string Path => NewPath ?? OldPath ?? "";

    public bool IsModeChange => OldMode is not null && NewMode is not null && OldMode != NewMode;

    public int Additions => Hunks.Sum(hunk => hunk.Lines.Count(line => line.Kind == DiffLineKind.Added));

    public int Deletions => Hunks.Sum(hunk => hunk.Lines.Count(line => line.Kind == DiffLineKind.Removed));

    /// <summary>The added and removed lines of hunk <paramref name="hunk"/> (selecting them all stages or unstages the hunk).</summary>
    public IReadOnlyList<DiffLineID> ChangedLineIDsInHunk(int hunk)
    {
        var lines = Hunks[hunk].Lines;
        var ids = new List<DiffLineID>();
        for (var line = 0; line < lines.Count; line++)
        {
            if (lines[line].IsChange)
            {
                ids.Add(new DiffLineID(hunk, line));
            }
        }

        return ids;
    }

    /// <summary>Every added and removed line of the file, in order.</summary>
    public IReadOnlyList<DiffLineID> ChangedLineIDs =>
        Enumerable.Range(0, Hunks.Count).SelectMany(ChangedLineIDsInHunk).ToList();
}

/// <summary>
/// A read hit an object that is not in the repository. Reads block every transport, so a legitimate partial clone
/// (<c>--filter=blob:none</c>) cannot fetch it lazily: the UI offers the fetch as a user action, run with the write
/// environment (e.g. <c>git fetch</c> from the promisor remote).
/// </summary>
public sealed class DiffReadError : Exception, IEquatable<DiffReadError>
{
    private DiffReadError(string stderrTail)
        : base("An object this diff needs is not in the repository (a partial clone): fetch it first.")
    {
        StderrTail = stderrTail;
    }

    /// <summary>git's stderr tail, raw (sanitize it before showing it).</summary>
    public string StderrTail { get; }

    public static DiffReadError MissingObjects(string stderrTail) => new(stderrTail);

    public bool Equals(DiffReadError? other) =>
        other is not null && string.Equals(StderrTail, other.StderrTail, StringComparison.Ordinal);

    public override bool Equals(object? obj) => Equals(obj as DiffReadError);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(StderrTail);
}

/// <summary><c>@@ -1,3 +1,4 @@ section</c> (or <c>@@@ -1,3 -1,3 +1,4 @@@</c> with <c>parents</c> old ranges).</summary>
internal sealed class HunkHeader
{
    private HunkHeader(List<(int Start, int Count)> ranges, string section)
    {
        Ranges = ranges;
        Section = section;
    }

    public IReadOnlyList<(int Start, int Count)> Ranges { get; }

    public string Section { get; }

    public static HunkHeader? Parse(ReadOnlySpan<byte> line, int parents)
    {
        var marker = new string('@', parents + 1);
        var text = Encoding.UTF8.GetString(line);
        if (!text.StartsWith(marker + " ", StringComparison.Ordinal))
        {
            return null;
        }

        var afterOpen = text[(marker.Length + 1)..];
        var close = afterOpen.IndexOf(" " + marker, StringComparison.Ordinal);
        if (close < 0)
        {
            return null;
        }

        var fields = afterOpen[..close].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length != parents + 1)
        {
            return null;
        }

        var ranges = new List<(int, int)>();
        for (var position = 0; position < fields.Length; position++)
        {
            var field = fields[position];
            var sign = position < parents ? '-' : '+';
            if (field.Length == 0 || field[0] != sign)
            {
                return null;
            }

            var parts = field[1..].Split(',');
            if (!TryInt(parts[0], out var start))
            {
                return null;
            }

            var count = 1;
            if (parts.Length > 1 && !TryInt(parts[1], out count))
            {
                return null;
            }

            ranges.Add((start, count));
        }

        var rest = afterOpen[(close + 1 + marker.Length)..];
        return new HunkHeader(ranges, rest.StartsWith(' ') ? rest[1..] : rest);
    }

    /// <summary>Swift's <c>Int(String)</c>: an optional sign and ASCII digits only.</summary>
    private static bool TryInt(string text, out int value) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
}

/// <summary>git's C-style path quoting (<c>quote_c_style</c>), on bytes.</summary>
internal static class PathQuoting
{
    /// <summary>A header name as printed after <c>rename from</c>, <c>diff --cc</c>, ...: unquoted when it starts with <c>"</c>.</summary>
    public static byte[] Name(ReadOnlySpan<byte> bytes)
    {
        if (!bytes.IsEmpty && bytes[0] == (byte)'"' && Unquote(bytes) is (byte[] name, int end) && end == bytes.Length)
        {
            return name;
        }

        return bytes.ToArray();
    }

    /// <summary>
    /// A <c>---</c>/<c>+++</c> name: null for <c>/dev/null</c>, else unquoted, without the <c>a/</c>/<c>b/</c> prefix and
    /// without the TAB git appends to a name (quoted or not) that contains a space. A raw TAB is never part of a name: a
    /// name with a TAB is quoted.
    /// </summary>
    public static byte[]? PatchName(ReadOnlySpan<byte> bytes, string prefix)
    {
        var raw = bytes;
        if (!raw.IsEmpty && raw[^1] == (byte)'\t')
        {
            raw = raw[..^1];
        }

        if (raw.SequenceEqual("/dev/null"u8))
        {
            return null;
        }

        return StripPrefix(Name(raw), prefix);
    }

    /// <summary>
    /// The two names of <c>diff --git &lt;a&gt; &lt;b&gt;</c> (after <c>diff --git </c>), without their prefixes. Unquoted
    /// names with spaces are split where both halves are the same path (as git apply does); null when ambiguous.
    /// </summary>
    public static (byte[] Old, byte[] New)? GitHeaderNames(ReadOnlySpan<byte> rest)
    {
        if (!rest.IsEmpty && rest[0] == (byte)'"')
        {
            if (Unquote(rest) is not (byte[] a, int end) || end >= rest.Length || rest[end] != (byte)' ')
            {
                return null;
            }

            return (StripPrefix(a, "a/"), StripPrefix(Name(rest[(end + 1)..]), "b/"));
        }

        // An unquoted a-name never contains `"`, so ` "` starts a quoted b-name.
        for (var split = 0; split < rest.Length - 1; split++)
        {
            if (rest[split] == (byte)' ' && rest[split + 1] == (byte)'"')
            {
                return (StripPrefix(rest[..split].ToArray(), "a/"), StripPrefix(Name(rest[(split + 1)..]), "b/"));
            }
        }

        // `a/X b/X`: X has (count - 5) / 2 bytes.
        if (rest.Length < 5 || (rest.Length - 5) % 2 != 0)
        {
            return null;
        }

        var length = (rest.Length - 5) / 2;
        var first = rest.Slice(2, length);
        var second = rest[(5 + length)..];
        if (!rest.StartsWith("a/"u8) || rest[2 + length] != (byte)' ' || !rest.Slice(3 + length, 2).SequenceEqual("b/"u8)
            || !first.SequenceEqual(second))
        {
            return null;
        }

        return (first.ToArray(), second.ToArray());
    }

    /// <summary>
    /// Unquotes a C-quoted string starting at <paramref name="bytes"/>[0] (a <c>"</c>). Returns the bytes and the index
    /// after the closing quote.
    /// </summary>
    public static (byte[] Name, int End)? Unquote(ReadOnlySpan<byte> bytes)
    {
        var output = new List<byte>();
        var index = 1;
        while (index < bytes.Length)
        {
            var current = bytes[index];
            if (current == (byte)'"')
            {
                return (output.ToArray(), index + 1);
            }

            if (current != (byte)'\\')
            {
                output.Add(current);
                index++;
                continue;
            }

            index++;
            if (index >= bytes.Length)
            {
                return null;
            }

            var escaped = bytes[index];
            switch (escaped)
            {
                case (byte)'a':
                    output.Add(0x07);
                    break;
                case (byte)'b':
                    output.Add(0x08);
                    break;
                case (byte)'t':
                    output.Add(0x09);
                    break;
                case (byte)'n':
                    output.Add(0x0A);
                    break;
                case (byte)'v':
                    output.Add(0x0B);
                    break;
                case (byte)'f':
                    output.Add(0x0C);
                    break;
                case (byte)'r':
                    output.Add(0x0D);
                    break;
                case >= (byte)'0' and <= (byte)'3':
                    if (index + 2 >= bytes.Length)
                    {
                        return null;
                    }

                    var value = 0;
                    for (var k = 0; k < 3; k++)
                    {
                        var digit = bytes[index + k];
                        if (digit is < (byte)'0' or > (byte)'7')
                        {
                            return null;
                        }

                        value = value * 8 + (digit - (byte)'0');
                    }

                    output.Add((byte)value);
                    index += 2;
                    break;
                default:
                    output.Add(escaped);
                    break;
            }

            index++;
        }

        return null;
    }

    /// <summary>
    /// <paramref name="prefix"/> + <paramref name="path"/>, C-quoted as git prints it when the path needs it (control
    /// bytes, <c>"</c>, <c>\</c>, DEL, bytes >= 0x80).
    /// </summary>
    public static byte[] Quoted(ReadOnlySpan<byte> path, string prefix)
    {
        var bytes = new byte[prefix.Length + path.Length];
        Encoding.ASCII.GetBytes(prefix, bytes);
        path.CopyTo(bytes.AsSpan(prefix.Length));
        if (!bytes.Any(b => b < 0x20 || b == (byte)'"' || b == (byte)'\\' || b >= 0x7F))
        {
            return bytes;
        }

        var output = new List<byte> { (byte)'"' };
        foreach (var b in bytes)
        {
            switch (b)
            {
                case 0x07:
                    output.AddRange("\\a"u8);
                    break;
                case 0x08:
                    output.AddRange("\\b"u8);
                    break;
                case 0x09:
                    output.AddRange("\\t"u8);
                    break;
                case 0x0A:
                    output.AddRange("\\n"u8);
                    break;
                case 0x0B:
                    output.AddRange("\\v"u8);
                    break;
                case 0x0C:
                    output.AddRange("\\f"u8);
                    break;
                case 0x0D:
                    output.AddRange("\\r"u8);
                    break;
                case (byte)'"' or (byte)'\\':
                    output.Add((byte)'\\');
                    output.Add(b);
                    break;
                case < 0x20 or >= 0x7F:
                    output.Add((byte)'\\');
                    output.AddRange(Encoding.ASCII.GetBytes(Convert.ToString(b, 8).PadLeft(3, '0')));
                    break;
                default:
                    output.Add(b);
                    break;
            }
        }

        output.Add((byte)'"');
        return output.ToArray();
    }

    private static byte[] StripPrefix(byte[] name, string prefix)
    {
        var bytes = Encoding.ASCII.GetBytes(prefix);
        return name.AsSpan().StartsWith(bytes) ? name[bytes.Length..] : name;
    }
}
