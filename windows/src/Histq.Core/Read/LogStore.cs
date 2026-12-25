// One version of a repository's log with its graph, in the Rust core (core/histq-core/src/log_store.rs). C# gets only the
// rows it asks for: a window of neighbours at a time (`WindowList`), or a list of any size in one call. The questions
// about the whole log (search, reach, authors, catch-up) are answered in the core too. The app sees it through
// `RepoSnapshot`; the Mac app's side is HistqCore's Read/LogStore.swift.
using System.Buffers;
using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace Histq.Core;

/// <summary>A name with an email as the commits have them, letter for letter: who of them are one person is the caller's to
/// say.</summary>
/// <param name="Count">The number of commits.</param>
public sealed record LogAuthor(string Name, string Email, int Count);

/// <summary>An immutable log, safe to use from any thread. The core frees it once the garbage collector has found that
/// nothing here uses it any more.</summary>
internal sealed class LogStore
{
    /// <summary>What the graph shows besides the commits, and how.</summary>
    /// <param name="Pinned">As in <see cref="GraphLayout(IReadOnlyList{string}, GraphLayout.Coloring)"/>.</param>
    /// <param name="Top">The rows above all commits: the WIP row.</param>
    /// <param name="Hung">The rows right above their base: the other worktrees' changes, the stashes.</param>
    public sealed record Layout(
        GraphLayout.Coloring Coloring, IReadOnlyList<string> Pinned, IReadOnlyList<GraphSyntheticRow> Top,
        IReadOnlyList<GraphSyntheticRow> Hung);

    // About what the core keeps, in bytes for each commit: for one that no version before has, for the index of a version
    // whose commits are not all those of the one before, and for the graph of every version.
    private const int CommitMemory = 100;
    private const int IndexMemory = 30;
    private const int RowMemory = 50;

    private readonly CoreHandle _version;
    private readonly SharedCommits _commits;

    private readonly Lock _lineLock = new();

    /// <summary>The line <see cref="FirstParents"/> gave last, which the core walks only once.</summary>
    private (string Head, CoreHandle Line)? _line;

    /// <param name="previous">The version before with the same commits; null when there is none.</param>
    private LogStore(NewVersion version, Layout layout, LogStore? previous = null)
    {
        _version = version.Handle;
        (Count, Lanes, IsComplete) = (version.Count, version.Lanes, version.IsComplete);
        _commits = previous?._commits.MovedTo(_version) ?? new SharedCommits(_version, Count);
        Rows = new WindowList<GraphRow>(Count, ReadRows);
        (SyntheticRows, Hung) = Ask(
            id => CoreMessage.Request("log.synthetic", new { handle = id }), reply => Placed(reply, layout));
    }

    /// <summary>The number of commits.</summary>
    public int Count { get; }

    /// <summary>The most lanes a row draws in, those of <see cref="SyntheticRows"/> and <see cref="Hung"/>
    /// included.</summary>
    public int Lanes { get; }

    /// <summary>False for the first page of a read.</summary>
    public bool IsComplete { get; }

    /// <summary>The commits in the log's order: the same object in every version with the same commits. Reading one reads
    /// its neighbours too; a loop over all of them reads the log piece by piece.</summary>
    public IReadOnlyList<Commit> Commits => _commits.List;

    /// <summary>Each hash's position in <see cref="Commits"/>. For many hashes use <see cref="IndicesOf"/>.</summary>
    public IReadOnlyDictionary<string, int> CommitIndex => _commits;

    /// <summary>The graph rows: <c>Rows[i]</c> is <c>Commits[i]</c>'s.</summary>
    public IReadOnlyList<GraphRow> Rows { get; }

    /// <summary>The rows above all commits: those of <see cref="Layout.Top"/>, then in a complete log the hung ones whose
    /// base it does not have. The node of a row without a line has no base.</summary>
    public IReadOnlyList<GraphRow> SyntheticRows { get; }

    /// <summary>The rows laid out above their base, top first.</summary>
    public IReadOnlyList<GraphHungRow> Hung { get; }

    /// <summary>The hashes of the commits that are no parent of another one; none for a first page.</summary>
    public IReadOnlyList<string> Tips => Ask(
        id => CoreMessage.Request("log.tips", new { handle = id }), reply => reply.Decode<TipsReply>().Tips);

    private sealed record TipsReply(string[] Tips);

    // Reading

    /// <summary>A version the core has just made, which this owns.</summary>
    private sealed record NewVersion(CoreHandle Handle, int Count, int Lanes, bool IsComplete) : IDisposable
    {
        /// <param name="known">How many of the commits the version before has.</param>
        public static NewVersion Of(VersionReply reply, int known = 0)
        {
            var added = reply.Count - known;
            var memory = ((long)added * CommitMemory) + ((long)reply.Count * RowMemory);
            if (added > 0)
            {
                memory += (long)reply.Count * IndexMemory;
            }

            return new NewVersion(new CoreHandle(reply.Handle, memory), reply.Count, reply.Lanes, reply.Complete);
        }

        public void Dispose() => Handle.Dispose();
    }

    /// <summary><c>VERSION</c> of histq_core.h.</summary>
    private sealed record VersionReply(ulong Handle, int Count, int Lanes, bool Complete);

    /// <summary>An item of "log.read" or the reply of an op.</summary>
    private sealed record VersionMessage(VersionReply? Version);

    /// <summary>
    /// Reads the history of the repository at <paramref name="cwd"/> and lays it out. <paramref name="runner"/>,
    /// <paramref name="env"/> and <paramref name="query"/> are as in <see cref="LogReader.PagesAsync"/>.
    /// <paramref name="layout"/> runs beside git, once and on another thread; its token is cancelled with the read, and
    /// what it throws the read throws. When git fails, that comes out only after it has ended.
    /// <paramref name="firstPage"/> gets the first commits while git still reads the rest, but not when all are there at
    /// once; the read ends only after it has. Throws <see cref="GitError"/>, <see cref="GraphTooWideException"/>, and
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.
    /// </summary>
    public static async Task<LogStore> ReadAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, LogReader.LogQuery query,
        Func<CancellationToken, Task<Layout>> layout, Func<LogStore, Task>? firstPage = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var observer = GitRunner.ProcessObserver;
        var request = CoreMessage.Request(
            "log.read", new { git = runner.LogRequest(cwd, env, isObserved: observer is not null), query });
        void Add(CoreView item, ChannelWriter<NewVersion> versions)
        {
            if (item.Decode<VersionMessage>().Version is { } version)
            {
                versions.TryWrite(NewVersion.Of(version));
            }
            else if (observer is not null)
            {
                GitRunner.Report(item, observer);
            }
        }

        var answer = new LayoutAnswer(layout);
        var versions = NativeCore.StreamAsync<NewVersion>(request, Add, ct, runner.Started, ErrorOf, answer.GiveAsync);
        LogStore? complete = null;
        await foreach (var version in versions.ConfigureAwait(false))
        {
            var log = new LogStore(version, answer.Layout);
            if (log.IsComplete)
            {
                complete = log;
            }
            else if (firstPage is not null)
            {
                await firstPage(log).ConfigureAwait(false);
            }
        }

        if (complete is null)
        {
            throw new InvalidOperationException("The Rust core read a log without its last version.");
        }

        // A top row was laid out before all commits were known: without its base its line runs down to the end.
        return answer.Layout.Top.Any(row => row.Base is { } hash && !complete.CommitIndex.ContainsKey(hash))
            ? await complete.LayOutAsync(answer.Layout, ct).ConfigureAwait(false)
            : complete;
    }

    /// <summary>
    /// The version after this one, from only the commits that are new since; null when it takes a whole
    /// <see cref="ReadAsync"/>: this one is not complete or has another order, or the new commits cannot be proven to be
    /// the whole difference. As <see cref="LogReader.NewCommitsAsync"/> says: the hidden refs of <paramref name="query"/>
    /// must be those of the read, without soloed ones, and the caller looks for a shallow or grafted repository. By date
    /// the new commits are merged in as <see cref="LogReader.MergedByDate"/> does. <paramref name="layout"/> and the
    /// errors are as in <see cref="ReadAsync"/>, but it runs only once the new commits are read.
    /// </summary>
    public async Task<LogStore?> ReloadAsync(
        GitRunner runner, string cwd, IReadOnlyDictionary<string, string> env, LogReader.LogQuery query,
        Func<CancellationToken, Task<Layout>> layout, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var observer = GitRunner.ProcessObserver;
        var git = runner.LogRequest(cwd, env, isObserved: observer is not null);
        var answer = new LayoutAnswer(layout);
        var version = await MakeAsync(
            id => CoreMessage.Request("log.reload", new { handle = id, git, query }), ct,
            observer is null ? null : item => GitRunner.Report(item, observer), runner.Started, answer.GiveAsync)
            .ConfigureAwait(false);
        if (version is null)
        {
            return null;
        }

        // A reload only adds commits.
        if (version.Count == Count)
        {
            return new LogStore(version, answer.Layout, previous: this);
        }

        var log = new LogStore(version, answer.Layout);
        // The first question about the whole log finds the parents of all commits, 30 to 100 ms for a million: here,
        // before one is asked on the UI thread. All other versions get them from the core.
        _ = HeadReach.Of(log, log.HashesAt([0])[0], ct);
        ct.ThrowIfCancellationRequested();
        return log;
    }

    /// <summary>The same commits with another graph. A top row whose base a complete log does not have gets no line. Throws
    /// as <see cref="ReadAsync"/>.</summary>
    public async Task<LogStore> LayOutAsync(Layout layout, CancellationToken ct = default)
    {
        var version = await MakeAsync(
            id => CoreMessage.Request("log.lay_out", new { handle = id, layout = LayoutMessage.Of(layout) }), ct)
            .ConfigureAwait(false);
        return new LogStore(version!, layout, previous: this);
    }

    /// <summary>Runs an op that makes a version of this one.</summary>
    private async Task<NewVersion?> MakeAsync(
        Func<ulong, CoreMessage> request, CancellationToken ct, Action<CoreView>? onItem = null,
        Action<CoreView>? onHostRequest = null, NativeCore.LogLayoutAnswer? logLayout = null)
    {
        try
        {
            return await NativeCore.RunAsync(
                _version, request,
                reply => reply.Decode<VersionMessage>().Version is { } version ? NewVersion.Of(version, known: Count) : null,
                ct, onItem, onHostRequest, logLayout).ConfigureAwait(false);
        }
        catch (CoreException error)
        {
            throw ErrorOf(error);
        }
    }

    private static Exception ErrorOf(Exception error) => error switch
    {
        CoreException { Kind: "graph_too_wide" } wide => GraphTooWideException.From(wide),
        CoreException core => GitError.From(core),
        _ => error,
    };

    /// <summary><c>LAYOUT</c> of histq_core.h.</summary>
    private sealed record LayoutMessage(
        string Coloring, IReadOnlyList<string> Pinned, int MaxLanes, IEnumerable<GraphLayout.PackedSynthetic> Top,
        IEnumerable<GraphLayout.PackedSynthetic> Hung)
    {
        public static LayoutMessage Of(Layout layout) => new(
            layout.Coloring.CoreName, layout.Pinned, GraphLayout.MaxLanes,
            layout.Top.Select(GraphLayout.PackedSynthetic.Of), layout.Hung.Select(GraphLayout.PackedSynthetic.Of));
    }

    /// <summary>Keeps what the core was told: its versions name a synthetic row only by its place in those lists.</summary>
    private sealed class LayoutAnswer(Func<CancellationToken, Task<Layout>> make)
    {
        private volatile Layout? _layout;

        /// <summary>Only for a version, which comes after the answer.</summary>
        public Layout Layout => _layout!;

        public async Task<CoreMessage> GiveAsync(CancellationToken ct)
        {
            var layout = await make(ct).ConfigureAwait(false);
            _layout = layout;
            return CoreMessage.Of(LayoutMessage.Of(layout));
        }
    }

    // Rows

    /// <summary>Reads <c>PLACED</c> of histq_core.h.</summary>
    private static (GraphRow[] Top, GraphHungRow[] Hung) Placed(CoreView reply, Layout layout)
    {
        const int header = 16;
        var halves = new GraphLayout.Halves(reply, []);
        var top = new List<GraphRow>();
        var hung = new List<GraphHungRow>();
        var count = reply.Read<int>(4);
        for (var i = 0; i < count; i++)
        {
            var placed = reply.Read<GraphLayout.PackedPlaced>(header + (i * GraphLayout.PackedPlaced.Size));
            var synthetic = (placed.List == 0 ? layout.Top : layout.Hung)[placed.Number];
            var row = halves.Row(placed.Row, GraphNode.Synthetic(synthetic));
            if (placed.IsAtTop == 0)
            {
                hung.Add(new GraphHungRow(placed.Above, synthetic, row));
                continue;
            }

            var hasLine = row.Bottom.Any(segment => segment.From == row.Lane);
            top.Add(hasLine ? row : row with { Node = GraphNode.Synthetic(synthetic with { Base = null }) });
        }

        return ([.. top], [.. hung]);
    }

    /// <summary>The fields of <c>hc_log_row</c> from <c>top</c> on.</summary>
    private readonly record struct PackedRow(
        int TopStart, int TopCount, int BottomStart, int BottomCount, int Lane, int Width, int Color, int HashLength);

    private GraphRow[] ReadRows(int first, int count)
    {
        const int header = 24;
        const int rowSize = 112;
        // Enough for two halves in all lanes and the texts of most commits; more only when it takes more.
        var size = (int)Math.Min((long)count * ((2 * Lanes * 16) + 512), 1 << 20);
        return NativeCore.LogRows(_version, first, count, size, window =>
        {
            var halves = new GraphLayout.Halves(window, []);
            var rows = new GraphRow[window.Read<int>(8)];
            for (var i = 0; i < rows.Length; i++)
            {
                var at = header + (i * rowSize);
                var row = window.Read<PackedRow>(at + 80);
                var hash = Convert.ToHexStringLower(window.Bytes.Slice(at + 16, row.HashLength));
                var parentCount = window.Read<int>(at + 52);
                rows[i] = halves.Row(
                    new GraphLayout.PackedRow(
                        row.Lane, row.Width, row.Color, 0, row.TopStart, row.TopCount, row.BottomStart, row.BottomCount),
                    GraphNode.Commit(hash, parentCount > 1));
            }

            return rows;
        });
    }

    /// <summary>The hashes of the commits at <paramref name="rows"/>, in their order and in one call to the
    /// core.</summary>
    public string[] HashesAt(IReadOnlyList<int> rows) => _commits.HashesAt(rows);

    /// <summary>The position in <see cref="Commits"/> of each of <paramref name="hashes"/>, in one call to the core; -1 for
    /// one that is not in the log.</summary>
    public int[] IndicesOf(IReadOnlyList<string> hashes) => _commits.IndicesOf(hashes);

    /// <summary>The commits at <paramref name="rows"/>, which increase. Not through the windows: a long list would push out
    /// what the graph shows.</summary>
    public List<Commit> CommitsAt(IReadOnlyList<int> rows, CancellationToken ct)
    {
        var commits = new List<Commit>(rows.Count);
        while (commits.Count < rows.Count)
        {
            ct.ThrowIfCancellationRequested();
            var start = commits.Count;
            var first = rows[start];
            var end = start + 1;
            while (end < rows.Count && rows[end] - first < WindowList<Commit>.WindowSize)
            {
                end++;
            }

            var near = _commits.Read(first, rows[end - 1] - first + 1);
            for (var i = start; i < end; i++)
            {
                commits.Add(near[rows[i] - first]);
            }
        }

        return commits;
    }

    // Authors

    /// <summary>The authors of the commits at <paramref name="candidates"/> (null for all), each one once, in the order of
    /// their first commit there. Throws <see cref="OperationCanceledException"/> when <paramref name="ct"/> is
    /// cancelled.</summary>
    public Task<LogAuthor[]> AuthorsAsync(CatchUp.Candidates? candidates, CancellationToken ct) => AskAsync(
        id => CoreMessage.Request(
            "log.authors", new { handle = id, candidates = candidates?.Message }, candidates?.ListedBytes),
        message =>
        {
            var reply = message.View;
            var authors = new LogAuthor[reply.Read<int>(0)];
            for (var i = 0; i < authors.Length; i++)
            {
                var (name, email, count) = reply.Read<PackedAuthor>(4 + (i * PackedAuthor.Size));
                authors[i] = new LogAuthor(
                    reply.Text(name.Start, name.Count), reply.Text(email.Start, email.Count), count);
            }

            return authors;
        }, ct);

    /// <summary>One of <c>AUTHORS</c> of histq_core.h.</summary>
    private readonly record struct PackedAuthor(LogReader.PackedRange Name, LogReader.PackedRange Email, int Count)
    {
        public const int Size = 20;
    }

    /// <summary><c>result[i]</c>: <c>Commits[i]</c> is by one of <paramref name="authors"/>, whose counts do not matter.
    /// Throws <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.</summary>
    public Task<bool[]> RowsByAsync(IReadOnlyList<LogAuthor> authors, CancellationToken ct)
    {
        var names = NamesOf(authors);
        return AskAsync(
            id => CoreMessage.Request("log.rows_by", new { handle = id, authors = new[] { 0, names.Length } }, names),
            message =>
            {
                var words = message.View.Array<ulong>();
                var rows = new bool[Count];
                for (var i = 0; i < rows.Length; i++)
                {
                    rows[i] = ((words[i >> 6] >> (i & 63)) & 1) != 0;
                }

                return rows;
            }, ct);
    }

    /// <summary><c>AUTHOR_NAMES</c> of histq_core.h.</summary>
    public static byte[] NamesOf(IReadOnlyList<LogAuthor> authors)
    {
        var names = new ArrayBufferWriter<byte>();
        foreach (var author in authors)
        {
            // Its texts are written as an ID is.
            names.WriteId(author.Name);
            names.WriteId(author.Email);
        }

        return names.WrittenSpan.ToArray();
    }

    // Asking the core

    /// <summary>Asks about this version. <paramref name="request"/> gets its handle.</summary>
    public T Ask<T>(Func<ulong, CoreMessage> request, Func<CoreView, T> read) => NativeCore.Call(_version, request, read);

    /// <summary>The same for an op, which a cancel ends with <see cref="OperationCanceledException"/>.</summary>
    public Task<T> AskAsync<T>(Func<ulong, CoreMessage> request, Func<CoreMessage, T> read, CancellationToken ct) =>
        NativeCore.RunAsync(_version, request, read, ct);

    /// <summary>The first parents of <paramref name="head"/>, a hash, for "graph.places".</summary>
    public CoreHandle FirstParents(string head)
    {
        lock (_lineLock)
        {
            if (_line is { } known && string.Equals(known.Head, head, StringComparison.Ordinal))
            {
                return known.Line;
            }
        }

        var line = Ask(
            id => CoreMessage.Request("graph.first_parents", new { handle = id, head }),
            reply => new CoreHandle(reply.Decode<LineReply>().Line));
        lock (_lineLock)
        {
            _line = (head, line);
        }

        return line;
    }

    private sealed record LineReply(ulong Line);

    /// <summary><paramref name="text"/> when it is a hash: the core refuses a request with anything else in its
    /// place.</summary>
    public static string? HashOrNull(string? text) => LogParser.IsHash(text) ? text : null;

    /// <summary>The commits of all versions that have the same ones, and where each hash is. It reads them from the
    /// newest of these versions, so that it keeps no older one, whose graph may be gone.</summary>
    private sealed class SharedCommits : IReadOnlyDictionary<string, int>
    {
        /// <summary>The hashes of one call in a loop over all.</summary>
        private const int ChunkSize = 4096;

        private volatile CoreHandle _version;

        public SharedCommits(CoreHandle version, int count)
        {
            _version = version;
            List = new WindowList<Commit>(count, Read);
        }

        public WindowList<Commit> List { get; }

        public int Count => List.Count;

        public SharedCommits MovedTo(CoreHandle version)
        {
            _version = version;
            return this;
        }

        public Commit[] Read(int first, int count) => NativeCore.Call(
            _version, id => CoreMessage.Request("log.commits_at", new { handle = id, first, count }), reply =>
            {
                var batch = new LogReader.PackedCommits(reply, new Dictionary<string, string>(StringComparer.Ordinal));
                var commits = new Commit[batch.Count];
                for (var i = 0; i < commits.Length; i++)
                {
                    commits[i] = batch[i];
                }

                return commits;
            });

        public string[] HashesAt(IReadOnlyList<int> rows)
        {
            var numbers = new int[rows.Count];
            for (var i = 0; i < numbers.Length; i++)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(rows[i], nameof(rows));
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(rows[i], Count, nameof(rows));
                numbers[i] = rows[i];
            }

            var bytes = MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray();
            return NativeCore.Call(
                _version, id => CoreMessage.Request("log.hashes_at", new { handle = id }, bytes), Hashes);
        }

        private static string[] Hashes(CoreView reply)
        {
            var length = reply.Decode<HashesReply>().HashLen;
            var hashes = length == 0 ? [] : new string[reply.Bytes.Length / length];
            for (var i = 0; i < hashes.Length; i++)
            {
                hashes[i] = Convert.ToHexStringLower(reply.Bytes.Slice(i * length, length));
            }

            return hashes;
        }

        private sealed record HashesReply(int HashLen);

        public int[] IndicesOf(IReadOnlyList<string> hashes)
        {
            var rows = new int[hashes.Count];
            Array.Fill(rows, -1);
            // A log has hashes of one length, but the list can hold any text.
            foreach (var length in (ReadOnlySpan<int>)[20, 32])
            {
                var places = new List<int>();
                for (var i = 0; i < rows.Length; i++)
                {
                    if (hashes[i].Length == 2 * length && LogParser.IsHash(hashes[i]))
                    {
                        places.Add(i);
                    }
                }

                if (places.Count == 0)
                {
                    continue;
                }

                var bytes = new byte[checked(places.Count * length)];
                for (var i = 0; i < places.Count; i++)
                {
                    Convert.FromHexString(hashes[places[i]], bytes.AsSpan(i * length), out _, out _);
                }

                var found = NativeCore.Call(
                    _version, id => CoreMessage.Request("log.find_all", new { handle = id, hashLen = length }, bytes),
                    reply => reply.Array<int>());
                for (var i = 0; i < found.Length; i++)
                {
                    rows[places[i]] = found[i];
                }
            }

            return rows;
        }

        // IReadOnlyDictionary

        public int this[string key] => TryGetValue(key, out var row)
            ? row
            : throw new KeyNotFoundException($"The log has no commit {key}.");

        public bool TryGetValue(string key, [MaybeNullWhen(false)] out int value)
        {
            value = IndicesOf([key])[0];
            return value >= 0;
        }

        public bool ContainsKey(string key) => TryGetValue(key, out _);

        public IEnumerable<int> Values => Enumerable.Range(0, Count);

        public IEnumerable<string> Keys
        {
            get
            {
                for (var start = 0; start < Count; start += ChunkSize)
                {
                    var range = new { first = start, count = ChunkSize };
                    var hashes = NativeCore.Call(
                        _version, id => CoreMessage.Request("log.hashes_at", new { handle = id, range }), Hashes);
                    foreach (var hash in hashes)
                    {
                        yield return hash;
                    }
                }
            }
        }

        public IEnumerator<KeyValuePair<string, int>> GetEnumerator() =>
            Keys.Select((hash, row) => KeyValuePair.Create(hash, row)).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

/// <summary>A list whose elements come from <paramref name="read"/>, at most the second argument from the first one on. It
/// keeps the windows used last, each with the elements of <see cref="WindowSize"/> neighbours: more than one, so work in
/// the background does not push out at once what the graph draws.</summary>
internal sealed class WindowList<T>(int count, Func<int, int, T[]> read) : IReadOnlyList<T>
{
    /// <summary>About a screen, so a draw needs two or three, and one is read in a small part of a frame.</summary>
    public const int WindowSize = 64;

    private const int MaxWindows = 16;

    /// <summary>The elements of one call in a loop over all.</summary>
    private const int ChunkSize = 512;

    private readonly Lock _lock = new();

    /// <summary>The one used last comes first.</summary>
    private readonly List<(int Number, T[] Elements)> _windows = [];

    public int Count { get; } = count;

    public T this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            var (number, place) = Math.DivRem(index, WindowSize);
            lock (_lock)
            {
                if (Take(number) is { } known)
                {
                    _windows.Insert(0, (number, known));
                    return known[place];
                }
            }

            // Without the lock, so two threads may read the same window.
            var elements = read(number * WindowSize, WindowSize);
            lock (_lock)
            {
                _ = Take(number);
                if (_windows.Count == MaxWindows)
                {
                    _windows.RemoveAt(MaxWindows - 1);
                }

                _windows.Insert(0, (number, elements));
            }

            return elements[place];
        }
    }

    /// <summary>Takes a window out of the list; null when it is not there.</summary>
    private T[]? Take(int number)
    {
        for (var i = 0; i < _windows.Count; i++)
        {
            if (_windows[i].Number == number)
            {
                var elements = _windows[i].Elements;
                _windows.RemoveAt(i);
                return elements;
            }
        }

        return null;
    }

    /// <summary>All elements, without the windows: what the graph shows stays in them.</summary>
    public IEnumerator<T> GetEnumerator()
    {
        for (var start = 0; start < Count; start += ChunkSize)
        {
            foreach (var element in read(start, ChunkSize))
            {
                yield return element;
            }
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
