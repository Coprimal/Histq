// Tells which worktrees' HEADs reach each commit of the log, so the graph can fade every worktree's commits but the
// selected one's, from where they fork off its history. The pass over the log is in the Rust core
// (core/histq-core/src/graph/reach.rs).
namespace Histq.Core;

public static class WorktreeReach
{
    /// <summary>The most worktrees told apart (one bit each); later ones are left out.</summary>
    public const int MaxTips = 64;

    /// <summary>
    /// <c>masks[i]</c> has bit <c>k</c> set when <c>commits[i]</c> is reachable from <c>tips[k]</c>; 0 for a commit no
    /// tip reaches. <paramref name="commits"/> is in log order (children first, in either
    /// <see cref="LogReader.Order"/>); <paramref name="index"/> is each hash's position in <paramref name="commits"/>. A
    /// tip outside the log reaches nothing. A cancelled token gives a partial result early (zeros).
    /// </summary>
    public static ulong[] Masks(
        IReadOnlyList<Commit> commits, IReadOnlyDictionary<string, int> index, IReadOnlyList<string?> tips,
        CancellationToken ct = default)
    {
        if (PackedHistory.Of(commits, index, ct: ct) is not { } history)
        {
            return new ulong[commits.Count];
        }

        for (var bit = 0; bit < Math.Min(tips.Count, MaxTips); bit++)
        {
            history.Add(tips[bit], index);
        }

        return history.Ask("""{"graph.worktree_masks":{}}"""u8, reply => reply.Array<ulong>());
    }

    /// <summary>The same for the commits of <paramref name="log"/>.</summary>
    public static ulong[] Masks(RepoSnapshot log, IReadOnlyList<string?> tips, CancellationToken ct = default)
    {
        if (log.Store is not { } store)
        {
            return Masks(log.Commits, log.CommitIndex, tips, ct);
        }

        return ct.IsCancellationRequested
            ? new ulong[store.Count]
            : store.Ask(
                id => CoreMessage.Request(
                    "graph.worktree_masks", new { handle = id, tips = tips.Take(MaxTips).Select(LogStore.HashOrNull) }),
                reply => reply.Array<ulong>());
    }
}
