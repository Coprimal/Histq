// Tells which branch each commit of the log is on, for the graph's faded badge on a selected commit that is not a
// branch tip. A heuristic, in two passes over the log (in the Rust core, core/histq-core/src/graph/reach.rs), O(n):
//   1. First-parent walks from the branch tips in priority order: HEAD's branch, the other local branches by name,
//      then the remote branches by name. A walk stops at a commit an earlier walk claimed.
//   2. In log order (children before parents), a commit no walk reached takes the claim of its first claimed child:
//      the commits of a side branch that was merged, then deleted, get the branch it was merged into.
namespace Histq.Core;

public static class BranchAttribution
{
    /// <summary>
    /// Each commit's branch (a local branch's short name, or a remote branch's <c>origin/x</c>), by hash.
    /// <paramref name="commits"/> is in log order (children first, in either <see cref="LogReader.Order"/>);
    /// <paramref name="index"/> is each hash's position in <paramref name="commits"/> (built when null). Commits no
    /// branch reaches (only under a tag or a stash) are left out. A cancelled token gives a partial result early.
    /// </summary>
    public static Dictionary<string, string> Map(
        IReadOnlyList<Commit> commits, Refs refs, IReadOnlyDictionary<string, int>? index = null,
        CancellationToken ct = default)
    {
        var (names, claims) = Claims(commits, refs, index, ct);
        var result = new Dictionary<string, string>(commits.Count, StringComparer.Ordinal);
        for (var position = 0; position < claims.Length; position++)
        {
            if (claims[position] >= 0)
            {
                result[commits[position].Hash] = names[claims[position]];
            }
        }

        return result;
    }

    /// <summary>
    /// The same as <see cref="Map"/>, by position: <c>Claims[i]</c> is <c>commits[i]</c>'s branch, an index into
    /// <c>Names</c> (-1 for none). Cheaper for a long log than the map by hash. A cancelled token gives a partial result
    /// early (unclaimed commits, no names).
    /// </summary>
    public static (IReadOnlyList<string> Names, int[] Claims) Claims(
        IReadOnlyList<Commit> commits, Refs refs, IReadOnlyDictionary<string, int>? index = null,
        CancellationToken ct = default)
    {
        index ??= BuildIndex(commits);
        if (PackedHistory.Of(commits, index, ct: ct) is not { } history)
        {
            return None(commits.Count);
        }

        foreach (var branch in refs.LocalBranches)
        {
            history.Add(branch.Commit, index);
        }

        foreach (var branch in refs.RemoteBranches)
        {
            history.Add(branch.Commit, index);
        }

        return history.Ask(Request(refs).Json, Read);
    }

    /// <summary>The same for the commits of <paramref name="log"/>.</summary>
    public static (IReadOnlyList<string> Names, int[] Claims) Claims(
        RepoSnapshot log, Refs refs, CancellationToken ct = default)
    {
        if (log.Store is not { } store)
        {
            return Claims(log.Commits, refs, log.CommitIndex, ct);
        }

        var tips = refs.LocalBranches.Select(branch => branch.Commit)
            .Concat(refs.RemoteBranches.Select(branch => branch.Commit)).Select(LogStore.HashOrNull);
        return ct.IsCancellationRequested ? None(store.Count) : store.Ask(id => Request(refs, id, tips), Read);
    }

    private static CoreMessage Request(Refs refs, ulong? handle = null, IEnumerable<string?>? tips = null) =>
        CoreMessage.Request("graph.claims", new
        {
            head = refs.Head is Head.Branch head ? head.Name : null,
            locals = refs.LocalBranches.Select(branch => branch.Name),
            remotes = refs.RemoteBranches.Select(branch => branch.Name),
            rules = NativeCore.TextRules,
            handle,
            tips,
        });

    private static (IReadOnlyList<string> Names, int[] Claims) Read(CoreView reply) =>
        (reply.Decode<ClaimsReply>().Names, reply.Array<int>());

    private static (IReadOnlyList<string> Names, int[] Claims) None(int count)
    {
        var none = new int[count];
        Array.Fill(none, -1);
        return ([], none);
    }

    /// <summary>The JSON of the reply to <c>graph.claims</c>.</summary>
    private sealed record ClaimsReply(IReadOnlyList<string> Names);

    /// <summary>Each hash's first position in <paramref name="commits"/>.</summary>
    private static Dictionary<string, int> BuildIndex(IReadOnlyList<Commit> commits)
    {
        var index = new Dictionary<string, int>(commits.Count, StringComparer.Ordinal);
        for (var position = 0; position < commits.Count; position++)
        {
            index.TryAdd(commits[position].Hash, position);
        }

        return index;
    }
}
