// The graph line drawn through one commit, so a click on a lane line can focus it and fade the rest. The walk along the
// line is in the Rust core (core/histq-core/src/graph/reach.rs), which gets only the commits of its lane.
using System.Runtime.InteropServices;

namespace Histq.Core;

public static class LaneLine
{
    /// <summary>The positions of the commits on the line through commit <paramref name="through"/> of
    /// <paramref name="log"/>, see the other overload. Asks the core once, so also the UI thread can.</summary>
    public static HashSet<int> Commits(int through, RepoSnapshot log)
    {
        if (log.Store is not { } store)
        {
            return Commits(through, log.Commits, log.Rows, log.CommitIndex);
        }

        return through < 0 || through >= store.Count
            ? []
            : store.Ask(
                id => CoreMessage.Request("graph.lane_line", new { at = through, handle = id }),
                reply => new HashSet<int>(reply.Array<int>()));
    }

    /// <summary>
    /// The <paramref name="commits"/> positions on the line through <c>commits[through]</c>: the first-parent edges
    /// that stay in its lane, up and down, as <see cref="GraphLayout"/> draws them (the first parent continues the
    /// lane). The line stops above a fork point in another lane and at a parent outside the log. <c>rows[i]</c> is
    /// <c>commits[i]</c>'s row and <paramref name="commitIndex"/> each hash's position in <paramref name="commits"/>
    /// (log order, children first). Empty for an index out of range or mismatched input.
    /// </summary>
    public static HashSet<int> Commits(
        int through, IReadOnlyList<Commit> commits, IReadOnlyList<GraphRow> rows,
        IReadOnlyDictionary<string, int> commitIndex)
    {
        if (rows.Count != commits.Count || through < 0 || through >= commits.Count)
        {
            return [];
        }

        var lane = rows[through].Lane;
        int NextInLane(int at)
        {
            while (at < rows.Count && rows[at].Lane != lane)
            {
                at++;
            }

            return at;
        }

        // With one entry per commit, no hash comes twice and hardly one needs a lookup: the first parent, which continues
        // the lane, is the next commit there or none of the lane. Else the commits above are told by hash.
        var unique = commitIndex.Count == commits.Count;
        var above = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!unique)
        {
            for (var i = NextInLane(0); i <= through; i = NextInLane(i + 1))
            {
                above[commits[i].Hash] = i;
            }
        }

        // For each commit of the lane: its position, the one of its hash (another one when the log lists it twice), and
        // its first parent's; -1 for none.
        var numbers = new List<int>();
        var bottom = through;
        var at = NextInLane(0);
        while (at < rows.Count)
        {
            var next = NextInLane(at + 1);
            var parent = -1;
            if (commits[at].Parents is [var hash, ..])
            {
                if (unique && next < rows.Count && commits[next].Hash == hash)
                {
                    parent = next;
                }
                else if (at < through)
                {
                    parent = above.GetValueOrDefault(hash, -1);
                }
                else if (commitIndex.TryGetValue(hash, out var found) && found >= 0 && found < commits.Count
                    && commits[found].Hash == hash)
                {
                    parent = found;
                }
            }

            numbers.Add(at);
            numbers.Add(unique ? at : above.GetValueOrDefault(commits[at].Hash, at));
            numbers.Add(parent);
            if (at == bottom)
            {
                // The line ends here: the rest of the lane is other lines.
                if (parent <= at || rows[parent].Lane != lane)
                {
                    break;
                }

                bottom = parent;
            }

            at = next;
        }

        var request = CoreMessage.Request("graph.lane_line", new { at = through });
        // Hashed into the set once at its final size: a line can hold most of a 1M-commit log.
        return NativeCore.Call(
            request.Json, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(numbers)),
            reply => new HashSet<int>(reply.Array<int>()));
    }
}
