// What one load of a repo's log produced: the commits with their graph rows, the WIP, other-worktree and stash rows
// laid out around them, and what the next reload needs to read only the new commits (the tips, the filter, the order).
// Ported from LogSnapshot in App/Repo/RepoSession.swift at 6fa6d40, with its table-row mapping (entry(at:),
// row(ofCommit:), row(where:)).
using System.Collections.Frozen;

namespace Histq.Core;

/// <summary>
/// The log of a repo with its graph rows, in its <see cref="Order"/> (after an incremental reload the new commits are
/// merged in, see <see cref="RepoLoader.ReloadAsync"/>). <c>Rows[i]</c> is <c>Commits[i]</c>'s row; the WIP row above
/// the commits is in <see cref="SyntheticRows"/>, the other worktrees' and the stash rows in <see cref="Hung"/>, each
/// right above its base. A snapshot never changes once handed out: a later load makes a new one, so it can be read on
/// any thread.
/// </summary>
public sealed record RepoSnapshot
{
    /// <summary>
    /// The log as the Rust core holds it, which a load gives: <see cref="Commits"/>, <see cref="Rows"/> and
    /// <see cref="CommitIndex"/> then read it, a window of rows or one hash at a time. Null for a snapshot made from
    /// arrays. For a question about many commits ask the methods here and those that take a snapshot
    /// (<see cref="HeadReach.Of(RepoSnapshot, string?, CancellationToken)"/> and the like), which answer for both: a loop
    /// over all commits makes every one of them again.
    /// </summary>
    internal LogStore? Store
    {
        get;
        init
        {
            field = value;
            if (value is null)
            {
                return;
            }

            (Commits, Rows, CommitIndex) = (value.Commits, value.Rows, value.CommitIndex);
            (SyntheticRows, Hung, Lanes) = (value.SyntheticRows, value.Hung, value.Lanes);
        }
    }

    public IReadOnlyList<Commit> Commits { get; init; } = [];

    public IReadOnlyList<GraphRow> Rows { get; init; } = [];

    /// <summary>
    /// Laid out before the commits, shown above them: the WIP row when the working tree has changes; once the log is
    /// complete, the other worktrees' and stash rows whose base is not in it (without a line).
    /// </summary>
    public IReadOnlyList<GraphRow> SyntheticRows { get; init; } = [];

    /// <summary>
    /// The other worktrees' rows, then the stash rows (newest first), each laid out right above its base commit; top
    /// first.
    /// </summary>
    public IReadOnlyList<GraphHungRow> Hung { get; init; } = [];

    /// <summary>What the synthetic rows were laid out from (<see cref="RepoLoader.SyntheticRows"/>).</summary>
    public IReadOnlyList<GraphSyntheticRow> Synthetic { get; init; } = [];

    /// <summary>The stashes of the stash rows, newest first.</summary>
    public IReadOnlyList<Stash> Stashes { get; init; } = [];

    /// <summary><see cref="Commits"/>' index of each hash: a click finds its commit here.</summary>
    public IReadOnlyDictionary<string, int> CommitIndex { get; init; } = FrozenDictionary<string, int>.Empty;

    /// <summary>
    /// Once the log is complete, the hashes of its commits no other commit lists as a parent
    /// (<see cref="LogReader.Tips"/>): an incremental reload reads only what is new since them.
    /// </summary>
    public IReadOnlyList<string> Tips
    {
        get => field ??= Store?.Tips ?? [];
        init;
    }

    /// <summary>
    /// The most lanes a row of <see cref="SyntheticRows"/>, <see cref="Rows"/> or <see cref="Hung"/> draws in
    /// (<see cref="GraphRow.Width"/>): the graph column fits it without going over every row.
    /// </summary>
    public int Lanes { get; init; }

    /// <summary>The other worktrees with changes whose WIP rows are laid out (after the WIP row, before the stashes).</summary>
    public IReadOnlyList<Worktree> Worktrees { get; init; } = [];

    /// <summary>Every page has been parsed and laid out; false while only the first page is in.</summary>
    public bool IsComplete { get; init; }

    /// <summary>
    /// The repo was shallow when the log was read (<c>&lt;common dir&gt;/shallow</c>): a deepening fetch gives old
    /// commits new parents, so a reload reads the whole history again rather than only the new commits.
    /// </summary>
    public bool IsShallow { get; init; }

    /// <summary>
    /// The same for every snapshot of one load (its first page, then the whole log), new for each load: the graph
    /// inserts the rows a snapshot of the same load adds and reloads for a new one.
    /// </summary>
    public int Generation { get; init; }

    /// <summary>The hidden, soloed and pinned branches the log was read and laid out with.</summary>
    public LogFilter Filter { get; init; } = LogFilter.None;

    /// <summary>The order the log was read in (the commitOrder preference).</summary>
    public LogReader.Order Order { get; init; } = LogReader.Order.Date;

    /// <summary>How the rows took their lane colors (the laneColors preference).</summary>
    public GraphLayout.Coloring Coloring { get; init; } = GraphLayout.Coloring.Branch;

    /// <summary>The working tree's status the WIP row was laid out from; null before it was read.</summary>
    public WorkingStatus? Status { get; init; }

    /// <summary>Whether <paramref name="other"/> has the same commits in the same places, so that what was found out about
    /// them holds for both: after a reload without new commits, or for another graph. False can also mean that nobody
    /// looked. Then <see cref="Commits"/> is the same object too.</summary>
    public bool HasSameCommits(RepoSnapshot other) => ReferenceEquals(Commits, other.Commits);

    /// <summary>The hashes of the commits at <paramref name="indices"/>, in their order: one call to the core for any
    /// number.</summary>
    public IReadOnlyList<string> HashesAt(IReadOnlyList<int> indices) =>
        Store?.HashesAt(indices) ?? [.. indices.Select(index => Commits[index].Hash)];

    /// <summary>The index of each of <paramref name="hashes"/> in <see cref="Commits"/>, -1 for one that is not there: one
    /// call to the core for any number.</summary>
    public IReadOnlyList<int> IndicesOf(IReadOnlyList<string> hashes) =>
        Store?.IndicesOf(hashes) ?? [.. hashes.Select(hash => CommitIndex.TryGetValue(hash, out var index) ? index : -1)];

    /// <summary>The authors of all commits, each name with an email once, in the order of their first commit. Throws
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.</summary>
    public async Task<IReadOnlyList<LogAuthor>> AuthorsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Store is { } store
            ? await store.AuthorsAsync(null, ct).ConfigureAwait(false)
            : [.. Commits.GroupBy(commit => (commit.AuthorName, commit.AuthorEmail))
                .Select(group => new LogAuthor(group.Key.AuthorName, group.Key.AuthorEmail, group.Count()))];
    }

    /// <summary><c>result[i]</c>: <c>Commits[i]</c> is by one of <paramref name="authors"/>, of <see cref="AuthorsAsync"/>;
    /// their counts do not matter. Throws <see cref="OperationCanceledException"/> when <paramref name="ct"/> is
    /// cancelled.</summary>
    public async Task<bool[]> RowsByAsync(IReadOnlyList<LogAuthor> authors, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (Store is { } store)
        {
            return await store.RowsByAsync(authors, ct).ConfigureAwait(false);
        }

        var names = authors.Select(author => (author.Name, author.Email)).ToHashSet();
        return [.. Commits.Select(commit => names.Contains((commit.AuthorName, commit.AuthorEmail)))];
    }

    /// <summary>The graph's rows: the top rows (<see cref="SyntheticRows"/>), then the commits with the hung rows
    /// between them.</summary>
    public long RowCount => (long)SyntheticRows.Count + Hung.Count + Commits.Count;

    /// <summary>What graph row <paramref name="row"/> shows; null outside the rows. O(log hung rows).</summary>
    public RepoRowEntry? EntryAt(long row)
    {
        if (row < 0 || row >= RowCount)
        {
            return null;
        }

        if (row < SyntheticRows.Count)
        {
            var top = SyntheticRows[(int)row];
            return top.Node.SyntheticRow is { } synthetic ? new RepoRowEntry(synthetic, top, -1) : null;
        }

        var (hungAt, index) = PlaceOf(row - SyntheticRows.Count);
        if (hungAt >= 0)
        {
            var hung = Hung[hungAt];
            return new RepoRowEntry(hung.Synthetic, hung.Row, -1);
        }

        return index >= 0 ? new RepoRowEntry(null, Rows[index], index) : null;
    }

    /// <summary>The index in <see cref="Commits"/> of the commit graph row <paramref name="row"/> shows; -1 for another
    /// row and outside the rows. As <see cref="EntryAt"/>, but it reads no graph row, so a loop over many rows is
    /// cheap.</summary>
    public int CommitIndexAt(long row) =>
        row < SyntheticRows.Count || row >= RowCount ? -1 : PlaceOf(row - SyntheticRows.Count).CommitIndex;

    /// <summary>What sits at <paramref name="position"/> among the rows below the top ones: the hung row
    /// <c>Hung[HungAt]</c>, or the commit <c>Commits[CommitIndex]</c>; the other one is -1.</summary>
    private (int HungAt, int CommitIndex) PlaceOf(long position)
    {
        // The hung row k sits at position Hung[k].Above + k among the rows below the top ones (strictly increasing):
        // the hung rows at or above `position` are found by binary search.
        int low = 0, high = Hung.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if ((long)Hung[middle].Above + middle <= position)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        if (low > 0 && (long)Hung[low - 1].Above + low - 1 == position)
        {
            return (low - 1, -1);
        }

        var index = position - low;
        return (-1, index < Commits.Count ? (int)index : -1);
    }

    /// <summary>The graph row of <c>Commits[index]</c>.</summary>
    public long RowOfCommit(int index)
    {
        // The hung rows above it: those whose base comes at or before it.
        int low = 0, high = Hung.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (Hung[middle].Above <= index)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return (long)SyntheticRows.Count + index + low;
    }

    /// <summary>The graph row of the first synthetic row of <paramref name="kind"/> with <paramref name="id"/>; -1 for
    /// none.</summary>
    public long RowOfSynthetic(GraphSyntheticRowKind kind, string id)
    {
        for (var top = 0; top < SyntheticRows.Count; top++)
        {
            if (SyntheticRows[top].Node.SyntheticRow is { } synthetic && Matches(synthetic))
            {
                return top;
            }
        }

        for (var k = 0; k < Hung.Count; k++)
        {
            if (Matches(Hung[k].Synthetic))
            {
                return (long)SyntheticRows.Count + Hung[k].Above + k;
            }
        }

        return -1;

        bool Matches(GraphSyntheticRow synthetic) =>
            synthetic.Kind == kind && string.Equals(synthetic.Id, id, StringComparison.Ordinal);
    }
}

/// <summary>What one graph row of a <see cref="RepoSnapshot"/> shows (<see cref="RepoSnapshot.EntryAt"/>).</summary>
/// <param name="Synthetic">The WIP, other worktree's or stash row; null for a commit.</param>
/// <param name="Row">The row as laid out.</param>
/// <param name="CommitIndex">The commit's index in <see cref="RepoSnapshot.Commits"/>; -1 for a synthetic row.</param>
public readonly record struct RepoRowEntry(GraphSyntheticRow? Synthetic, GraphRow Row, int CommitIndex);
