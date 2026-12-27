// The commits of the log HEAD reaches, one bit each, so a Shift click on the checked-out branch keeps its commits
// without walking the log. The pass over the log is in the Rust core (core/histq-core/src/graph/reach.rs); the bits stay
// here, where the graph reads them row by row: a call for each would cost far more than the read.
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
    /// partial result early (no bits).
    /// </summary>
    public HeadReach(
        IReadOnlyList<Commit> commits, IReadOnlyDictionary<string, int> index, string? head,
        CancellationToken ct = default)
    {
        Count = commits.Count;
        if (head is null || !index.TryGetValue(head, out var start) || start < 0 || start >= Count
            || PackedHistory.Of(commits, index, from: start, ct) is not { } history)
        {
            _words = new ulong[(Count + 63) >> 6];
            return;
        }

        history.Add(head, index);
        _words = history.Ask("""{"graph.head_reach":{}}"""u8, reply => reply.Array<ulong>());
    }

    private HeadReach(int count, ulong[] words)
    {
        Count = count;
        _words = words;
    }

    /// <summary>The same for the commits of <paramref name="log"/>.</summary>
    public static HeadReach Of(RepoSnapshot log, string? head, CancellationToken ct = default) =>
        log.Store is { } store ? Of(store, head, ct) : new HeadReach(log.Commits, log.CommitIndex, head, ct);

    internal static HeadReach Of(LogStore log, string? head, CancellationToken ct) => new(
        log.Count,
        ct.IsCancellationRequested
            ? new ulong[(log.Count + 63) >> 6]
            : log.Ask(
                id => CoreMessage.Request(
                    "graph.head_reach", new { handle = id, tips = new[] { LogStore.HashOrNull(head) } }),
                reply => reply.Array<ulong>()));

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
