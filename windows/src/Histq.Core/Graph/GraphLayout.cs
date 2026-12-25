// Lays out the commit graph as a streaming fold over `LogReader` pages, in the Rust core
// (core/histq-core/src/graph/mod.rs): lanes are slots waiting for a parent hash, so each row needs only the open lanes,
// never the rows above it, and a page can be laid out as soon as git delivers it. Free slots are reused, which keeps the
// width bounded by the number of branches open at that point of the history.
using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;

namespace Histq.Core;

/// <summary>The shape of a <see cref="GraphSegment"/>.</summary>
public enum GraphSegmentShape : byte
{
    /// <summary>Stays in its lane (<c>From == To</c>): a lane passing by, or the node's own lane.</summary>
    Straight,

    /// <summary>Top half only: a child's line coming down lane <c>From</c> and bending into the node (<c>To</c>).</summary>
    BendIn,

    /// <summary>
    /// Bottom half only: a line leaving the node (<c>From</c>) and bending out to lane <c>To</c>, towards a merge's
    /// other parent.
    /// </summary>
    BendOut,
}

/// <summary>
/// One line piece in one half of a row. A top segment runs from the row's top edge at lane <c>From</c> to the row's
/// center at lane <c>To</c>; a bottom segment from the center at lane <c>From</c> to the bottom edge at lane
/// <c>To</c>. Lanes never shift, so only the lines that meet the node bend.
/// </summary>
/// <param name="Color">Index into the lane palette, <c>0..&lt;ColorCount</c> of <see cref="GraphLayout.Coloring"/>,
/// or <see cref="GraphLayout.StashColor"/>.</param>
/// <param name="IsDashed">The line between a synthetic row (WIP, stash) and its base commit.</param>
/// <param name="Owner">The commit the line leaves from, by its index among every commit the layout was fed (the child
/// of the edge it draws); -1 for a synthetic row's line. A merge's line that joins a lane already waiting for the same
/// parent keeps that lane's owner below the join.</param>
public readonly record struct GraphSegment(
    GraphSegmentShape Shape, int From, int To, int Color, bool IsDashed, int Owner = -1);

/// <summary>The kind of a <see cref="GraphSyntheticRow"/>.</summary>
public enum GraphSyntheticRowKind : byte
{
    Wip,
    Stash,
    WorktreeWip,
}

/// <summary>
/// A row that is not a commit of the log: the working tree changes, a stash, or another worktree's changes. It is
/// drawn on a lane that leads to its base commit's node.
/// </summary>
/// <param name="Id">Identifies the row for the app, e.g. the stash hash or the worktree path.</param>
/// <param name="Base">The commit the row hangs from (HEAD, the stash's base, the worktree's HEAD); null in an unborn
/// repo.</param>
public sealed record GraphSyntheticRow(GraphSyntheticRowKind Kind, string Id, string? Base);

/// <summary>A row's node: a commit of the log (<see cref="Commit"/>) or a synthetic row (<see cref="Synthetic"/>).</summary>
public readonly record struct GraphNode
{
    private GraphNode(string? hash, bool isMerge, GraphSyntheticRow? syntheticRow)
    {
        Hash = hash;
        IsMerge = isMerge;
        SyntheticRow = syntheticRow;
    }

    /// <summary>The commit's hash; null for a synthetic row.</summary>
    public string? Hash { get; }

    public bool IsMerge { get; }

    /// <summary>The synthetic row; null for a commit.</summary>
    public GraphSyntheticRow? SyntheticRow { get; }

    public bool IsSynthetic => SyntheticRow is not null;

    public static GraphNode Commit(string hash, bool isMerge) => new(hash, isMerge, null);

    public static GraphNode Synthetic(GraphSyntheticRow row) => new(null, false, row);
}

/// <summary>One laid-out row: where its node sits, its color, and the line pieces of both halves.</summary>
/// <param name="Lane">The node's lane (column index, 0 = leftmost).</param>
/// <param name="Color">The node's palette index (also the row band and badge line color).</param>
/// <param name="Top">Segments from the top edge to the center, ordered by <c>From</c>.</param>
/// <param name="Bottom">Segments from the center to the bottom edge: lanes passing by and the node's own lane
/// (straight), then the node's lines to a merge's other parents (bendOut).</param>
/// <param name="Width">Number of lanes this row draws in (highest lane used + 1).</param>
public readonly record struct GraphRow(
    GraphNode Node,
    int Lane,
    int Color,
    ImmutableArray<GraphSegment> Top,
    ImmutableArray<GraphSegment> Bottom,
    int Width)
{
    /// <summary>Value equality, segments compared element by element (rows of a straight stretch share buffers).</summary>
    public bool Equals(GraphRow other) =>
        Node == other.Node
        && Lane == other.Lane
        && Color == other.Color
        && Width == other.Width
        && Top.AsSpan().SequenceEqual(other.Top.AsSpan())
        && Bottom.AsSpan().SequenceEqual(other.Bottom.AsSpan());

    public override int GetHashCode() =>
        HashCode.Combine(Node, Lane, Color, Width, Top.IsDefault ? 0 : Top.Length, Bottom.IsDefault ? 0 : Bottom.Length);
}

/// <summary>A synthetic row laid out just above its base commit (<see cref="GraphLayout.Hang"/>).</summary>
/// <param name="Above">The index of the base commit among every commit the layout was fed: the row sits right above
/// it.</param>
public readonly record struct GraphHungRow(int Above, GraphSyntheticRow Synthetic, GraphRow Row);

/// <summary>
/// The resumable layout state. Feed the synthetic rows that sit at the top first, hang the ones that sit above their
/// base commit, then feed every <see cref="LogReader"/> page in order; each call returns the rows for what it was given,
/// and hung rows land in <see cref="Hung"/> as their base comes. <see cref="Copy"/> keeps a copy to resume later (the
/// Swift layout is a value).
/// <para>
/// A parent that never gets a row (shallow or partial history, a record the parser dropped, a synthetic row fed after
/// its base) keeps its lane open to the end; a duplicate hash is laid out as a new tip.
/// </para>
/// </summary>
public sealed class GraphLayout
{
    /// <summary>How lanes get their palette index.</summary>
    public enum Coloring
    {
        /// <summary>Each new line takes the next of 8 colors in turn and keeps it to its end, whatever its column.</summary>
        Branch,

        /// <summary>A line takes its column's color, <c>lane % 10</c>, so side-by-side lanes step through the palette in
        /// order.</summary>
        Column,
    }

    /// <summary>
    /// The color of a stash row, another worktree's WIP row, and their lines to their base: outside every lane palette
    /// (the app draws it grey), so such a row never takes a branch's color, and the commit it hangs from never takes
    /// the row's.
    /// </summary>
    public const int StashColor = 10;

    /// <summary>
    /// The most lanes a row may open; a row that would need more throws <see cref="GraphTooWideException"/>. Windows
    /// hardening that the macOS app does not have: it bounds the time and memory a hostile repository can make a page
    /// take (every row writes one segment per open lane). A normal repository never comes near it.
    /// </summary>
    public const int MaxLanes = 4096;

    /// <summary>The commits of one call to the core, which cannot be cancelled: its reply is then small, however long the
    /// log.</summary>
    private const int ChunkSize = 4096;

    private readonly CoreHandle graph;

    /// <summary>Hung rows whose base has not come yet, in the order they were hung.</summary>
    private readonly List<GraphSyntheticRow> waiting;

    /// <summary>The hung rows laid out so far, top first.</summary>
    private readonly List<GraphHungRow> hung;

    /// <summary>Every row hung so far: the core numbers them in this order.</summary>
    private readonly List<GraphSyntheticRow> allHung;

    /// <summary>Commits laid out so far.</summary>
    private int placed;

    /// <summary>The last row's bottom half, which equal halves of the next row reuse (one shared buffer).</summary>
    private GraphSegment[] lastBottom = [];

    /// <summary>The memory for the commits of a call, kept for the next one.</summary>
    private readonly ArrayBufferWriter<byte> ids = new();

    /// <summary>
    /// <paramref name="pinned"/> are the tips of the pinned branches, in pin order: each tip and its first-parent chain
    /// take the lane of its index, and every other line goes right of them. A tip that never comes leaves its lane
    /// empty.
    /// </summary>
    public GraphLayout(IReadOnlyList<string>? pinned = null, Coloring coloring = Coloring.Branch)
    {
        graph = NewGraph(CoreMessage.Request("graph.new", new
        {
            coloring = coloring.CoreName,
            pinned = pinned ?? [],
            maxLanes = MaxLanes,
        }));
        waiting = [];
        hung = [];
        allHung = [];
    }

    private GraphLayout(GraphLayout other)
    {
        graph = NewGraph(CoreMessage.Request("graph.clone", new { handle = other.graph.Id }));
        GC.KeepAlive(other.graph);
        waiting = [.. other.waiting];
        hung = [.. other.hung];
        allHung = [.. other.allHung];
        placed = other.placed;
        lastBottom = other.lastBottom; // Never written to once handed out.
    }

    private static CoreHandle NewGraph(CoreMessage request) =>
        NativeCore.Call(request, reply => new CoreHandle(reply.Decode<NewGraphReply>().Handle));

    private sealed record NewGraphReply(ulong Handle);

    /// <summary>Hung rows whose base has not come yet, in the order they were hung.</summary>
    public IReadOnlyList<GraphSyntheticRow> Waiting => waiting;

    /// <summary>The hung rows laid out so far, top first.</summary>
    public IReadOnlyList<GraphHungRow> Hung => hung;

    /// <summary>An independent copy of this state, to resume later.</summary>
    public GraphLayout Copy() => new(this);

    /// <summary>Lays out synthetic rows, each on a new lane that leads down to its base commit.</summary>
    public GraphRow[] Append(IReadOnlyList<GraphSyntheticRow> synthetic)
    {
        var rows = new GraphRow[synthetic.Count];
        Call(SyntheticRequest("graph.append_synthetic", synthetic), [], reply =>
            Read(reply, rows, i => GraphNode.Synthetic(synthetic[i])));
        return rows;
    }

    /// <summary>
    /// Hangs synthetic rows above their base commit: each is laid out (into <see cref="Hung"/>) right before that
    /// commit's row, in the order given. A row without a base, or whose base never comes, stays in
    /// <see cref="Waiting"/>.
    /// </summary>
    public void Hang(IReadOnlyList<GraphSyntheticRow> synthetic)
    {
        Call(SyntheticRequest("graph.hang", synthetic), [], _ => { });
        waiting.AddRange(synthetic);
        allHung.AddRange(synthetic);
    }

    /// <summary>
    /// Lays out one page of commits (children before parents, in either <see cref="LogReader.Order"/>). Throws
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled and
    /// <see cref="GraphTooWideException"/> when a row would need more than <see cref="MaxLanes"/> lanes; after either,
    /// the state is half-way through the page: discard it.
    /// </summary>
    public GraphRow[] Append(IReadOnlyList<Commit> commits, CancellationToken ct = default)
    {
        var rows = new GraphRow[commits.Count];
        var request = CoreMessage.Request("graph.append", new { handle = graph.Id }).Json;
        for (var start = 0; start < rows.Length; start += ChunkSize)
        {
            ct.ThrowIfCancellationRequested();
            var first = start;
            var end = Math.Min(start + ChunkSize, rows.Length);
            ids.ResetWrittenCount();
            ids.WriteCommits(commits, start, end);
            Call(request, ids.WrittenSpan, reply => Read(reply, rows.AsSpan(first..end), i =>
            {
                var commit = commits[first + i];
                return GraphNode.Commit(commit.Hash, commit.IsMerge);
            }));
            placed += end - start;
        }

        return rows;
    }

    /// <summary>The request of a call with synthetic rows, <c>SYNTHETIC</c> of histq_core.h.</summary>
    private byte[] SyntheticRequest(string name, IReadOnlyList<GraphSyntheticRow> synthetic) =>
        CoreMessage.Request(name, new
        {
            handle = graph.Id,
            rows = synthetic.Select(PackedSynthetic.Of),
        }).Json;

    /// <summary><c>SYNTHETIC</c> of histq_core.h.</summary>
    internal sealed record PackedSynthetic(string Kind, string? Base)
    {
        public static PackedSynthetic Of(GraphSyntheticRow row) => new(
            row.Kind switch
            {
                GraphSyntheticRowKind.Wip => "wip",
                GraphSyntheticRowKind.Stash => "stash",
                _ => "worktree_wip",
            },
            row.Base);
    }

    private delegate void Reader(CoreView reply);

    /// <summary>Runs a request on <see cref="graph"/>.</summary>
    private void Call(ReadOnlySpan<byte> request, ReadOnlySpan<byte> bytes, Reader read)
    {
        try
        {
            NativeCore.Call(request, bytes, reply =>
            {
                read(reply);
                return true;
            });
        }
        catch (CoreException error) when (error.Kind == "graph_too_wide")
        {
            throw GraphTooWideException.From(error);
        }

        GC.KeepAlive(graph);
    }

    /// <summary><c>ROW</c> of histq_core.h.</summary>
    internal readonly record struct PackedRow(
        int Lane, int Width, int Color, int Reserved, int TopStart, int TopCount, int BottomStart, int BottomCount)
    {
        public const int Size = 32;
    }

    /// <summary><c>PLACED</c> of histq_core.h.</summary>
    internal readonly record struct PackedPlaced(int List, int Number, int Above, int IsAtTop, PackedRow Row)
    {
        public const int Size = 48;
    }

    /// <summary><c>hc_log_segment</c>, whose shapes have the numbers of <see cref="GraphSegmentShape"/>.</summary>
    private readonly record struct PackedSegment(
        int From, int To, int Owner, byte Color, GraphSegmentShape Shape, byte Dashed, byte Reserved)
    {
        public const int Size = 16;
    }

    /// <summary>
    /// Reads <c>ROWS</c> of histq_core.h into <paramref name="rows"/>, whose row <c>i</c> has the node
    /// <paramref name="nodeAt"/><c>(i)</c>, and moves the hung rows from <see cref="waiting"/> to <see cref="hung"/>.
    /// </summary>
    private void Read(CoreView reply, Span<GraphRow> rows, Func<int, GraphNode> nodeAt)
    {
        const int header = 16;
        var halves = new Halves(reply, lastBottom);
        // A hung row stands right above its base, so its halves are read (and shared) in that place.
        var hungAt = header + (rows.Length * PackedRow.Size);
        var hungEnd = hungAt + (reply.Read<int>(4) * PackedPlaced.Size);
        HashSet<string>? bases = null;
        for (var i = 0; i < rows.Length; i++)
        {
            for (; hungAt < hungEnd; hungAt += PackedPlaced.Size)
            {
                var row = reply.Read<PackedPlaced>(hungAt);
                if (row.Above != placed + i)
                {
                    break;
                }

                var synthetic = allHung[row.Number];
                hung.Add(new GraphHungRow(row.Above, synthetic, halves.Row(row.Row, GraphNode.Synthetic(synthetic))));
                (bases ??= new HashSet<string>(StringComparer.Ordinal)).Add(synthetic.Base!);
            }

            rows[i] = halves.Row(reply.Read<PackedRow>(header + (i * PackedRow.Size)), nodeAt(i));
        }

        if (bases is not null)
        {
            // All that wait for a commit are laid out with it.
            waiting.RemoveAll(row => row.Base is { } baseHash && bases.Contains(baseHash));
        }

        lastBottom = halves.Last;
    }

    /// <summary>Makes the rows of one reply, with one array for halves that are the same range of it.</summary>
    internal ref struct Halves(CoreView reply, GraphSegment[] last)
    {
        private readonly CoreView _reply = reply;

        /// <summary>Where <see cref="Last"/> starts; -1 for that of an earlier reply.</summary>
        private int _start = -1;

        /// <summary>The half read last.</summary>
        public GraphSegment[] Last { get; private set; } = last;

        public GraphRow Row(in PackedRow row, GraphNode node)
        {
            var top = Half(row.TopStart, row.TopCount);
            var bottom = Half(row.BottomStart, row.BottomCount);
            return new GraphRow(
                node, row.Lane, row.Color, ImmutableCollectionsMarshal.AsImmutableArray(top),
                ImmutableCollectionsMarshal.AsImmutableArray(bottom), row.Width);
        }

        private GraphSegment[] Half(int start, int count)
        {
            if (start == _start && count == Last.Length)
            {
                return Last;
            }

            GraphSegment[] segments = count == 0 ? [] : new GraphSegment[count];
            for (var i = 0; i < count; i++)
            {
                var segment = _reply.Read<PackedSegment>(start + (i * PackedSegment.Size));
                segments[i] = new GraphSegment(
                    segment.Shape, segment.From, segment.To, segment.Color, segment.Dashed != 0, segment.Owner);
            }

            // The core cannot tell that a reply goes on with the half the one before ended with.
            if (_start >= 0 || !segments.AsSpan().SequenceEqual(Last))
            {
                Last = segments;
            }

            _start = start;
            return Last;
        }
    }
}

/// <summary>
/// A row of the graph would need more than <see cref="GraphLayout.MaxLanes"/> lanes: the graph is too wide to draw.
/// Windows hardening against a hostile repository (an octopus merge of thousands of parents, thousands of parents that
/// never come); the macOS app has no such limit, and a normal repository never reaches it.
/// </summary>
public sealed class GraphTooWideException(int lanes)
    : Exception($"This graph is too wide to draw ({lanes} lanes, at most {GraphLayout.MaxLanes}).")
{
    /// <summary>How many lanes the row would have needed.</summary>
    public int Lanes { get; } = lanes;

    /// <summary>Of the core's "graph_too_wide".</summary>
    internal static GraphTooWideException From(CoreException error) =>
        new(CoreMessage.Decode<TooWide>(Encoding.UTF8.GetBytes(error.Json)).Fields.Lanes);

    private sealed record TooWide(Fields Fields);

    private sealed record Fields(int Lanes);
}

public static class GraphLayoutColoringExtensions
{
    extension(GraphLayout.Coloring coloring)
    {
        /// <summary>The palette size the indices cycle through.</summary>
        public int ColorCount => coloring == GraphLayout.Coloring.Branch ? 8 : 10;

        /// <summary>As the core calls it.</summary>
        internal string CoreName => coloring == GraphLayout.Coloring.Column ? "column" : "branch";
    }
}
