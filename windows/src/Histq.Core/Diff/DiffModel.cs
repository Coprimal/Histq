// The diff model: unified diffs as files, hunks and lines, which DiffReader loads, and the quoted paths in their headers.
//
// A line keeps its exact bytes (CR, non-UTF-8 text) so PatchBuilder can replay it, and so do the paths.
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
        byte[] header)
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
        Header = header;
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

    /// <summary>The raw header lines, <c>diff ...</c> through <c>+++ ...</c>, as git printed them; empty for a diff that
    /// git did not print.</summary>
    internal byte[] Header { get; }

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

/// <summary>The paths in the header of a diff, which git quotes as C does when they need it
/// (core/histq-core/src/diff/quoting.rs).</summary>
internal static class PathQuoting
{
    /// <summary>A path as it stands behind <c>rename from</c>, <c>diff --cc</c>, ...: unquoted when it is quoted from its
    /// start to its end.</summary>
    public static byte[] Name(ReadOnlySpan<byte> bytes) =>
        NativeCore.Call("""{"diff.unquote":{}}"""u8, bytes, static reply => reply.Bytes.ToArray());

    /// <summary>The path behind <c>---</c> or <c>+++</c>, without <paramref name="prefix"/> (<c>a/</c> or <c>b/</c>) and
    /// without the TAB git adds to one with a space; null for <c>/dev/null</c>.</summary>
    public static byte[]? PatchName(ReadOnlySpan<byte> bytes, string prefix) =>
        NativeCore.Call(
            CoreMessage.Request("diff.unquote", new { prefix }).Json, bytes,
            static reply => reply.Decode<NameReply>().Name is null ? null : reply.Bytes.ToArray());

    /// <summary>The two paths of <c>diff --git &lt;a&gt; &lt;b&gt;</c> (after <c>diff --git </c>), without their prefixes;
    /// null when it is not certain where the first one ends.</summary>
    public static (byte[] Old, byte[] New)? GitHeaderNames(ReadOnlySpan<byte> rest) =>
        NativeCore.Call<(byte[], byte[])?>("""{"diff.header_names":{}}"""u8, rest, static reply =>
            reply.Decode<HeaderReply>().Names is [[_, var end], _]
                ? (reply.Bytes[..end].ToArray(), reply.Bytes[end..].ToArray())
                : null);

    /// <summary>The path in the quotes that <paramref name="bytes"/> starts with, and the index after the closing one;
    /// null when none closes them.</summary>
    public static (byte[] Name, int End)? Unquote(ReadOnlySpan<byte> bytes) =>
        NativeCore.Call<(byte[], int)?>("""{"diff.unquote_start":{}}"""u8, bytes, static reply =>
            reply.Decode<QuotedReply>().End is { } end ? (reply.Bytes.ToArray(), end) : null);

    private sealed record NameReply(int[]? Name);

    private sealed record HeaderReply(int[][]? Names);

    private sealed record QuotedReply(int? End);
}
