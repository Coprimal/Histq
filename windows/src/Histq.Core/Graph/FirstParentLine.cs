// HEAD and its first parents in the loaded log, walked through the log's index only as deep as a question needs: where
// an interactive rebase can start (down to the first merge) and what a squash folds. In C# on purpose: it reads a few
// rows of the caller's list, and the Rust core would first need a copy of the log. A log the core holds is walked there
// (`Places`, core/histq-core/src/graph/reach.rs).
// Ported from FirstParentLine.swift at 52c12c9.
using System.Runtime.InteropServices;

namespace Histq.Core;

public sealed class FirstParentLine
{
    /// <summary>Where a commit of the log lies from HEAD's first-parent line.</summary>
    public abstract record Place
    {
        private Place()
        {
        }

        /// <summary>On the line before its first merge: <paramref name="position"/> first parents below HEAD (HEAD is
        /// 0).</summary>
        public static Place Line(int position) => new LinePlace(position);

        /// <summary>On the line, at its first merge or below it.</summary>
        public static Place PastMerge { get; } = new PastMergePlace();

        /// <summary>Not on the line: another branch, merged in through a second parent, or not in the log.</summary>
        public static Place Off { get; } = new OffPlace();

        public sealed record LinePlace(int Position) : Place;

        public sealed record PastMergePlace : Place;

        public sealed record OffPlace : Place;
    }

    public string Head { get; }

    /// <summary>
    /// The <c>commits</c> positions of HEAD and the first parents walked so far, increasing (the log lists every commit
    /// above its parents).
    /// </summary>
    private readonly List<int> _chain = [];

    /// <summary><c>_chain</c>'s position of the first merge; null while none was walked.</summary>
    private int? _firstMerge;

    /// <summary>The first parent to walk next; null once the line ended (a root commit, a parent not in the log).</summary>
    private string? _next;

    public FirstParentLine(string head)
    {
        Head = head;
        _next = head;
    }

    /// <summary>
    /// Walks on until the line reaches or passes <c>commits[index]</c>, or ends; with <paramref name="toMerge"/>, stops
    /// at the first merge. <paramref name="commitIndex"/> is each hash's position in <paramref name="commits"/> (log
    /// order, children first).
    /// </summary>
    public void Walk(
        int index, IReadOnlyList<Commit> commits, IReadOnlyDictionary<string, int> commitIndex, bool toMerge = false)
    {
        while (_next is { } hash && Last < index && !(toMerge && _firstMerge is not null))
        {
            if (!commitIndex.TryGetValue(hash, out var at) || at < 0 || at >= commits.Count
                || commits[at].Hash != hash || at <= Last)
            {
                _next = null;
                break;
            }

            if (_firstMerge is null && commits[at].IsMerge)
            {
                _firstMerge = _chain.Count;
            }

            _chain.Add(at);
            _next = commits[at].Parents is [var first, ..] ? first : null;
        }
    }

    /// <summary>Where <c>commits[index]</c> lies, once <see cref="Walk"/> past it ran without <c>toMerge</c>.</summary>
    public Place PlaceOf(int index)
    {
        // `_chain` is increasing: a binary search, so a large selection stays cheap on a long line.
        var low = 0;
        var high = _chain.Count;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (_chain[mid] < index)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        if (low >= _chain.Count || _chain[low] != index)
        {
            return Place.Off;
        }

        return low < (_firstMerge ?? _chain.Count) ? Place.Line(low) : Place.PastMerge;
    }

    /// <summary>
    /// <c>commits[index]</c>'s position on the line before its first merge (HEAD is 0); null when it is not there.
    /// Needs <see cref="Walk"/> past it with <c>toMerge</c> first.
    /// </summary>
    public int? LinePositionOf(int index) => PlaceOf(index) is Place.LinePlace line ? line.Position : null;

    /// <summary>
    /// Where the commits at <paramref name="rows"/> of <paramref name="log"/> lie from the line of
    /// <paramref name="head"/>, one place for each. The line is walked down to the lowest of them; with
    /// <paramref name="toMerge"/> only to its first merge, so a commit below that is <see cref="Place.Off"/> or
    /// <see cref="Place.PastMerge"/>. The log keeps the line of the last head, so the next question goes on where the walk
    /// stopped.
    /// </summary>
    public static IReadOnlyList<Place> Places(
        IReadOnlyList<int> rows, string head, RepoSnapshot log, bool toMerge = false)
    {
        if (log.Store is not { } store)
        {
            var line = new FirstParentLine(head);
            line.Walk(rows.DefaultIfEmpty(-1).Max(), log.Commits, log.CommitIndex, toMerge);
            return [.. rows.Select(line.PlaceOf)];
        }

        if (LogStore.HashOrNull(head) is null)
        {
            return [.. rows.Select(_ => Place.Off)];
        }

        var asked = rows.Select(row => row >= 0 && row < store.Count ? row : -1).ToArray();
        return NativeCore.Call(
            store.FirstParents(head),
            id => CoreMessage.Request(
                "graph.places", new { line = id, toMerge }, MemoryMarshal.AsBytes(asked.AsSpan()).ToArray()),
            reply => Array.ConvertAll(reply.Array<int>(), place => place switch
            {
                -2 => Place.PastMerge,
                -1 => Place.Off,
                _ => Place.Line(place),
            }));
    }

    /// <summary>The last position walked; -1 before the walk.</summary>
    private int Last => _chain.Count > 0 ? _chain[^1] : -1;
}
