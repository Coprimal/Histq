// The commits of the log HEAD reaches, one bit each, so a Shift click on the checked-out branch keeps its commits
// without walking the log. One pass over the log from HEAD down, O(n).
// Ported from HeadReach.swift at 52c12c9.
using System.Numerics;

namespace Histq.Core;

public sealed class HeadReach
{
    /// <summary>The number of commits of the log it was computed for.</summary>
    public int Count { get; }

    /// <summary>
    /// Bit <c>i &amp; 63</c> of <c>_words[i &gt;&gt; 6]</c> is set when <c>commits[i]</c> is reachable from HEAD.
    /// </summary>
    private readonly ulong[] _words;

    /// <summary>An empty reach (no log).</summary>
    public HeadReach()
    {
        _words = [];
    }

    /// <summary>
    /// The commits reachable from <paramref name="head"/> (through every parent) in <paramref name="commits"/>, which
    /// is in log order (children first, in either <see cref="LogReader.Order"/>); <paramref name="index"/> is each
    /// hash's position in <paramref name="commits"/>. A head outside the log reaches nothing. A cancelled token gets a
    /// partial result early.
    /// </summary>
    public HeadReach(
        IReadOnlyList<Commit> commits, IReadOnlyDictionary<string, int> index, string? head,
        CancellationToken ct = default)
    {
        Count = commits.Count;
        _words = new ulong[(commits.Count + 63) >> 6];
        if (head is null || !index.TryGetValue(head, out var start) || start < 0 || start >= Count)
        {
            return;
        }

        _words[start >> 6] |= 1UL << (start & 63);
        var position = start;
        var steps = 0;
        while (position < Count)
        {
            // Only a reached commit reaches its parents, which come after it: a word with no bit left from here has
            // none to come.
            var rest = _words[position >> 6] >> (position & 63);
            if (rest == 0)
            {
                position = (position | 63) + 1;
                continue;
            }

            position += BitOperations.TrailingZeroCount(rest);
            steps++;
            if ((steps & 0xFFFF) == 0 && ct.IsCancellationRequested)
            {
                return;
            }

            var parents = commits[position].Parents;
            for (var p = 0; p < parents.Count; p++)
            {
                if (index.TryGetValue(parents[p], out var at) && at > position && at < Count)
                {
                    _words[at >> 6] |= 1UL << (at & 63);
                }
            }

            position++;
        }
    }

    /// <summary>Whether HEAD reaches <c>commits[index]</c>; false outside the log.</summary>
    public bool Contains(int index) =>
        index >= 0 && index < Count && ((_words[index >> 6] >> (index & 63)) & 1) != 0;

    /// <summary>The runs of reached commits within <c>[lower, upper)</c>, in order, each half-open.</summary>
    public List<(int Lower, int Upper)> Runs(int lower, int upper)
    {
        var runs = new List<(int Lower, int Upper)>();
        var end = Math.Min(upper, Count);
        var position = Math.Max(lower, 0);
        while (position < end && Next(true, position, end) is { } from)
        {
            var to = Next(false, from, end) ?? end;
            runs.Add((from, to));
            position = to;
        }

        return runs;
    }

    /// <summary>
    /// The first position at or after <paramref name="start"/> and before <paramref name="end"/> (≤
    /// <see cref="Count"/>) whose bit is <paramref name="set"/>.
    /// </summary>
    private int? Next(bool set, int start, int end)
    {
        var word = start >> 6;
        var bits = (set ? _words[word] : ~_words[word]) & (ulong.MaxValue << (start & 63));
        while (bits == 0)
        {
            word++;
            if ((word << 6) >= end)
            {
                return null;
            }

            bits = set ? _words[word] : ~_words[word];
        }

        var position = (word << 6) + BitOperations.TrailingZeroCount(bits);
        return position < end ? position : null;
    }
}
