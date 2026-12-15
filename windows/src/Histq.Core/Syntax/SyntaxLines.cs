// A whole text's syntax colour runs, scanned line by line with SyntaxScanner, and the scanner's state at the end of each
// line, so an edit rescans from its own line and stops at the first line after it that ends in the state the last scan
// had there (the editor's colours: only what an edit changed is scanned and coloured again). Ported from
// SyntaxLines.swift at 52c12c9.
namespace Histq.Core;

/// <summary>
/// A colour run: UTF-16 range of the text and its token kind. The runs of a scan cover what it scanned in order, plain
/// gaps (and the line breaks) included, neighbours of one kind merged.
/// </summary>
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
    internal SyntaxLines(List<int> starts, List<ScanState> states, int length)
    {
        StartList = starts;
        StateList = states;
        Length = length;
    }

    public IReadOnlyList<int> Starts => StartList;

    public IReadOnlyList<ScanState> States => StateList;

    /// <summary>The text's length in UTF-16 units.</summary>
    public int Length { get; }

    internal List<int> StartList { get; }

    internal List<ScanState> StateList { get; }

    /// <summary>The index of the line holding <paramref name="offset"/> (the last line for the text's end).</summary>
    internal int LineAt(int offset)
    {
        var starts = StartList;
        int low = 0, high = starts.Count;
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

    /// <summary>The index of the line starting exactly at <paramref name="offset"/>, if one does.</summary>
    internal int? LineStartingAt(int offset)
    {
        var index = LineAt(offset);
        return StartList[index] == offset ? index : null;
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
        Run(text, language, 0, null, null, int.MaxValue, ct);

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
        return Run(text, language, old.LineAt(prefix), old, change, maxRuns, ct);
    }

    private static SyntaxRescan? Run(
        string text, Language language, int startLine, SyntaxLines? old, SyntaxChange? change, int maxRuns,
        CancellationToken ct)
    {
        var length = text.Length;
        List<int> starts;
        List<ScanState> states;
        ScanState state;
        if (old is not null)
        {
            starts = old.StartList.GetRange(0, startLine + 1);
            states = old.StateList.GetRange(0, startLine);
            state = startLine == 0 ? new ScanState() : old.StateList[startLine - 1];
        }
        else
        {
            starts = [0];
            states = [];
            state = new ScanState();
        }

        var from = starts[startLine];
        // The first unit of the unchanged end, and the change of length (for the old lines kept after the rescan).
        int keptEnd = int.MaxValue, delta = 0;
        if (old is not null && change is { } edit)
        {
            var prefix = Math.Min(Math.Min(edit.Prefix, old.Length), length);
            keptEnd = length - Math.Min(Math.Min(edit.Suffix, old.Length - prefix), length - prefix);
            delta = length - old.Length;
        }

        var runs = new List<SyntaxRun>();
        void Add(int location, int count, TokenKind kind)
        {
            if (count <= 0)
            {
                return;
            }

            if (runs.Count > 0 && runs[^1] is var last && last.Kind == kind && last.End == location)
            {
                runs[^1] = last with { Length = last.Length + count };
            }
            else
            {
                runs.Add(new SyntaxRun(location, count, kind));
            }
        }

        var lineStart = from;
        var scanned = 0;
        while (true)
        {
            var lineEnd = text.IndexOf('\n', lineStart);
            if (lineEnd < 0)
            {
                lineEnd = length;
            }

            // A CRLF's CR is left out of the scan, kept in the runs.
            var textEnd = lineEnd;
            if (textEnd > lineStart && text[textEnd - 1] == '\r')
            {
                textEnd--;
            }

            var tokens = SyntaxScanner.Scan(text.Substring(lineStart, textEnd - lineStart), ref state, language);
            var position = lineStart;
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (token.Kind == TokenKind.Plain)
                {
                    continue;
                }

                var start = lineStart + token.Start;
                if (start < position || start + token.Length > textEnd)
                {
                    continue;
                }

                Add(position, start - position, TokenKind.Plain);
                Add(start, token.Length, token.Kind);
                position = start + token.Length;
            }

            // The rest of the line and its line break.
            var next = Math.Min(lineEnd + 1, length);
            Add(position, next - position, TokenKind.Plain);
            states.Add(state);
            if (lineEnd >= length)
            {
                return new SyntaxRescan(from, length, runs, new SyntaxLines(starts, states, length));
            }

            starts.Add(next);
            // The line break just scanned is in the unchanged end, so the next line starts one of the old text's
            // lines: from there on the text is the old one, and the colours too when the state is the same.
            if (old is not null && lineEnd >= keptEnd && runs.Count <= maxRuns
                && old.LineStartingAt(next - delta) is { } oldLine && oldLine > 0
                && old.StateList[oldLine - 1] == state)
            {
                var oldStarts = old.StartList;
                for (var i = oldLine + 1; i < oldStarts.Count; i++)
                {
                    starts.Add(oldStarts[i] + delta);
                }

                var oldStates = old.StateList;
                for (var i = oldLine; i < oldStates.Count; i++)
                {
                    states.Add(oldStates[i]);
                }
                return new SyntaxRescan(from, next, runs, new SyntaxLines(starts, states, length));
            }

            lineStart = next;
            scanned++;
            if (scanned % 4096 == 0 && ct.IsCancellationRequested)
            {
                return null;
            }
        }
    }
}
