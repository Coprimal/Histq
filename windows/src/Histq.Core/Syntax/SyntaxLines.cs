// A whole text's syntax colour runs, scanned line by line in the Rust core (core/histq-core/src/syntax/lines.rs), and the
// scanner's state at the end of each line, so an edit rescans from its own line and stops at the first line after it that
// ends in the state the last scan had there (the editor's colours: only what an edit changed is scanned and coloured
// again). The Swift side is HistqCore's Syntax/SyntaxLines.swift.
using System.Runtime.InteropServices;

namespace Histq.Core;

/// <summary>
/// A colour run: UTF-16 range of the text and its token kind. The runs of a scan cover what it scanned in order, plain
/// gaps (and the line breaks) included, neighbours of one kind merged. Laid out as the <c>run</c> of histq_core.h.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4, Size = 12)]
public readonly record struct SyntaxRun(int Location, int Length, TokenKind Kind)
{
    public int End => Location + Length;
}

/// <summary>
/// The lines of the text last scanned: where each starts (UTF-16 offset; lines end at LF) and the scanner's state at
/// its end.
/// </summary>
public sealed class SyntaxLines
{
    internal SyntaxLines(int[] starts, ScanState[] states, int length)
    {
        StartArray = starts;
        StateArray = states;
        Length = length;
    }

    public IReadOnlyList<int> Starts => StartArray;

    public IReadOnlyList<ScanState> States => StateArray;

    /// <summary>The text's length in UTF-16 units.</summary>
    public int Length { get; }

    internal int[] StartArray { get; }

    internal ScanState[] StateArray { get; }

    /// <summary>The index of the line holding <paramref name="offset"/> (the last line for the text's end).</summary>
    internal int LineAt(int offset)
    {
        var starts = StartArray;
        int low = 0, high = starts.Length;
        while (high - low > 1)
        {
            var middle = (low + high) / 2;
            if (starts[middle] <= offset)
            {
                low = middle;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }
}

/// <summary>
/// What changed in a text since its last scan, as one span: the units kept unchanged at its start
/// (<see cref="Prefix"/>) and at its end (<see cref="Suffix"/>). <c>new SyntaxChange(0, 0)</c>: everything.
/// </summary>
public readonly record struct SyntaxChange(int Prefix, int Suffix)
{
    /// <summary>
    /// One edit (<paramref name="rangeLength"/> units at <paramref name="location"/>, of a text of
    /// <paramref name="length"/> units before the edit, replaced by <paramref name="replacement"/> units) added to the
    /// change since the scan; <paramref name="change"/> is null when nothing changed since.
    /// </summary>
    public static SyntaxChange Adding(SyntaxChange? change, int location, int rangeLength, int replacement, int length)
    {
        _ = replacement;
        var prefix = location;
        var suffix = Math.Max(0, length - (location + rangeLength));
        if (change is not { } previous)
        {
            return new SyntaxChange(prefix, suffix);
        }

        return new SyntaxChange(Math.Min(previous.Prefix, prefix), Math.Min(previous.Suffix, suffix));
    }
}

/// <summary>
/// A scan's result: <see cref="Runs"/> cover <see cref="From"/>..<see cref="To"/> of the text scanned (From a line
/// start, To a line start or the text's end); the text's other runs are the ones the last scan gave (shifted by the
/// edit's change of length). <see cref="Lines"/> is the whole text's table after it.
/// </summary>
public sealed record SyntaxRescan(int From, int To, IReadOnlyList<SyntaxRun> Runs, SyntaxLines Lines)
{
    /// <summary>The runs go on to the text's end.</summary>
    public bool ReachesEnd => To == Lines.Length;
}

public static class SyntaxLineScan
{
    /// <summary>The whole <paramref name="text"/>, from its first line; null when cancelled.</summary>
    public static SyntaxRescan? Scan(string text, Language language, CancellationToken ct = default) =>
        // Everything changed since an empty text.
        Rescan(text, language, new SyntaxChange(0, 0), new SyntaxLines([0], [new ScanState()], 0), ct: ct);

    /// <summary>
    /// The <paramref name="text"/> after <paramref name="change"/> to the text <paramref name="old"/> was scanned from:
    /// from the line holding the change's start to the first line after its end whose start state is the one old had
    /// there (the rest of old's lines, moved by the change of length, are kept). Once the runs pass
    /// <paramref name="maxRuns"/> it goes on to the text's end. Null when cancelled.
    /// </summary>
    public static SyntaxRescan? Rescan(
        string text, Language language, SyntaxChange change, SyntaxLines old, int maxRuns = int.MaxValue,
        CancellationToken ct = default)
    {
        var prefix = Math.Min(Math.Min(change.Prefix, old.Length), text.Length);
        // The units at the end of both texts that are the same.
        var suffix = Math.Min(Math.Min(change.Suffix, old.Length - prefix), text.Length - prefix);
        var startLine = old.LineAt(prefix);
        // Only a line start in the unchanged end can stop the scan, and a negative maxRuns never lets it.
        var canStop = suffix > 0 && maxRuns >= 0;
        // The core cannot be cancelled within a call, but its longest takes a few milliseconds.
        if (ct.IsCancellationRequested)
        {
            return null;
        }

        // The old line to cut the text at, some way into the unchanged end: most scans stop before it, and so the rest
        // need not be copied for the core. Not at the last line.
        var cut = old.LineAt(old.Length - suffix + 32_768);
        if (canStop && old.StartArray[cut] > old.Length - suffix && cut < old.StartArray.Length - 1)
        {
            var rescan = Run(text, language, old, startLine, suffix, maxRuns, cut);
            if (ct.IsCancellationRequested)
            {
                return null;
            }

            if (rescan is not null)
            {
                return rescan;
            }
        }

        var whole = Run(text, language, old, startLine, canStop ? suffix : 0, maxRuns, null);
        return ct.IsCancellationRequested ? null : whole;
    }

    /// <summary>
    /// Scans from old line <paramref name="startLine"/> to the start of old line <paramref name="cut"/>, or to the text's
    /// end without one; <paramref name="suffix"/> 0: without a stop at an old line. Up to a cut the core sees the same
    /// lines, states and number of runs as in the whole text, so where it stops is right for both. Null when it did not
    /// stop: only the whole text can tell what comes behind the cut.
    /// </summary>
    private static SyntaxRescan? Run(
        string text, Language language, SyntaxLines old, int startLine, int suffix, int maxRuns, int? cut)
    {
        var delta = text.Length - old.Length;
        var from = old.StartArray[startLine];
        var end = cut is { } cutLine ? old.StartArray[cutLine] + delta : text.Length;
        var left = text.Length - end;
        // The old lines sent: from the one before the changed line to the cut.
        var first = Math.Max(startLine - 1, 0);
        var sent = suffix > 0 ? (cut + 1 ?? old.StartArray.Length) - first : 0;
        var request = CoreMessage.Request("syntax.text", new
        {
            language = language.Id,
            rules = NativeCore.TextRules,
            start = from,
            state = startLine == 0 ? 0 : old.StateArray[startLine - 1].Packed,
            old = sent > 0 ? new { lines = sent, length = old.Length - left, unchanged = suffix - left, maxRuns } : null,
        });

        // u64 state[sent] | u32 start[sent] | the text, which alone needs no copy
        var bytes = MemoryMarshal.AsBytes(text.AsSpan(from, end - from));
        if (sent > 0)
        {
            byte[] copy =
            [
                .. MemoryMarshal.AsBytes(old.StateArray.AsSpan(first, sent)),
                .. MemoryMarshal.AsBytes(old.StartArray.AsSpan(first, sent)),
                .. bytes,
            ];
            bytes = copy;
        }

        return NativeCore.Call(request.Json, bytes, view =>
        {
            var reply = view.Decode<Reply>();
            if (cut is not null && reply.Kept is null)
            {
                return null;
            }

            // The old lines before the changed one, the scanned ones, and the old ones kept behind them.
            var kept = reply.Kept is { } place ? first + place : old.StartArray.Length;
            int[] starts =
            [
                .. old.StartArray.AsSpan(0, startLine),
                .. view.Array<int>(reply.Lines * 8, reply.Lines),
                .. old.StartArray.AsSpan(kept),
            ];
            foreach (ref var start in starts.AsSpan(startLine + reply.Lines))
            {
                start += delta;
            }

            ScanState[] states =
            [
                .. old.StateArray.AsSpan(0, startLine),
                .. view.Array<ScanState>(0, reply.Lines),
                .. old.StateArray.AsSpan(kept),
            ];
            return new SyntaxRescan(
                from, reply.End, view.Array<SyntaxRun>(reply.Lines * 12, reply.Runs),
                new SyntaxLines(starts, states, text.Length));
        });
    }

    /// <summary>The JSON of the reply to <c>syntax.text</c>.</summary>
    private sealed record Reply(int Lines, int Runs, int End, int? Kept);
}
