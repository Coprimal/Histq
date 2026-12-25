// The graph's commit search (Ctrl+F): which commits of the log a query finds, by message, subject and body (every word
// of the query, in any order; case- and diacritic-insensitive; spaces, line breaks, "-", "_" and "/" alike) or, for a
// query of 4 or more hex characters, by any part of the hash. The Rust core (core/histq-core/src/commit_search.rs) does
// the work: it folds the messages once into one buffer (`Index`, built once per log), and each query is a scan of it.
// Synchronous, so the app runs it off the UI thread. The Mac app's side is HistqCore's Search/CommitSearch.swift.
using System.Buffers;
using System.Text;

namespace Histq.Core;

public static class CommitSearch
{
    /// <summary>The shortest query that also matches part of a hash: shorter hex strings hit too many messages' words and hashes.</summary>
    public const int MinimumHashPrefix = 4;

    /// <summary>
    /// The most bytes the folded messages take (256 MB): a log whose messages would pass it is indexed up to the last
    /// commit that fits (<see cref="Index.IsTruncated"/>), so a hostile history cannot make the index take gigabytes.
    /// </summary>
    private const int FoldedLimit = 1 << 28;

    /// <summary>The most commits of one call to the core, which cannot be cancelled.</summary>
    private const int ChunkSize = 4096;

    /// <summary>The most characters of the messages of one call. A longer message goes alone.</summary>
    private const int ChunkLength = 1 << 22;

    /// <summary>
    /// A log's messages (subject and body) folded (lowercase, no diacritics, each run of separators one space), and its
    /// hashes, in the core. Build it once per log snapshot, off the UI thread. Searches on it can run at the same time.
    /// </summary>
    public sealed class Index
    {
        /// <summary>The core's search; null when the build was cancelled.</summary>
        internal CoreHandle? Search { get; }

        /// <summary>About what the core's search takes. The garbage collector is told of it: it sees only this small
        /// object, and would let one index after the other pile up while a log is loading.</summary>
        private readonly long _pressure;

        /// <summary>The commits indexed: the first <see cref="Count"/> of the log.</summary>
        public int Count { get; }

        /// <summary>
        /// The log was too big to index whole (its folded messages past <see cref="FoldedLimit"/>, or no memory left for
        /// them): only the first <see cref="Count"/> commits are searched, by message and by hash.
        /// </summary>
        public bool IsTruncated { get; }

        /// <summary>
        /// Indexes <paramref name="commits"/> in one pass. A cancelled token gives an empty index. A log too big is
        /// indexed up to the last commit that fits (<see cref="IsTruncated"/>); building never throws for size.
        /// </summary>
        public Index(IReadOnlyList<Commit> commits, CancellationToken ct = default)
        {
            var search = NativeCore.Call(
                CoreMessage.Request("search.new", new { rules = NativeCore.TextRules, limit = FoldedLimit }),
                reply => new CoreHandle(reply.Decode<NewSearch>().Handle));
            var request = CoreMessage.Request("search.add", new { handle = search.Id }).Json;
            var texts = new ArrayBufferWriter<byte>();
            var size = 0L;
            for (var start = 0; start < commits.Count && !IsTruncated;)
            {
                if (ct.IsCancellationRequested)
                {
                    search.Dispose();
                    Count = 0;
                    return;
                }

                var end = ChunkEnd(commits, start);
                if (!TryWrite(commits, start, end, texts))
                {
                    IsTruncated = true;
                    break;
                }

                var added = NativeCore.Call(request, texts.WrittenSpan, reply => reply.Decode<Added>());
                (Count, IsTruncated) = (added.Len, added.Truncated);
                size += texts.WrittenCount;
                start = end;
            }

            // Also keeps the handle alive until here.
            Search = search;
            if (size > 0)
            {
                GC.AddMemoryPressure(size);
                _pressure = size;
            }
        }

        ~Index()
        {
            if (_pressure > 0)
            {
                GC.RemoveMemoryPressure(_pressure);
            }
        }

        private sealed record NewSearch(ulong Handle);

        private sealed record Added(int Len, bool Truncated);

        /// <summary>Where the call that starts with the commit at <paramref name="start"/> ends.</summary>
        private static int ChunkEnd(IReadOnlyList<Commit> commits, int start)
        {
            var most = Math.Min(commits.Count, start + ChunkSize);
            var end = start;
            var length = 0L;
            do
            {
                length += MessageLength(commits[end++]);
            }
            while (end < most && length + MessageLength(commits[end]) <= ChunkLength);
            return end;
        }

        private static long MessageLength(Commit commit) => (long)commit.Subject.Length + commit.Body.Length;

        /// <summary>
        /// Writes <c>COMMIT_TEXTS</c> of histq_core.h over what <paramref name="texts"/> has. False when they are too
        /// big, which only a message that is alone in its call can be.
        /// </summary>
        private static bool TryWrite(IReadOnlyList<Commit> commits, int start, int end, ArrayBufferWriter<byte> texts)
        {
            texts.ResetWrittenCount();
            // Its TEXT is written as an ID is.
            try
            {
                texts.WriteNumber(end - start);
                for (var i = start; i < end; i++)
                {
                    var commit = commits[i];
                    // The core would refuse it, and the bytes of two shorter ones always fit in one array.
                    if (commit.Subject.Length > FoldedLimit || commit.Body.Length > FoldedLimit)
                    {
                        return false;
                    }

                    texts.WriteId(commit.Hash);
                    texts.WriteId(commit.Subject);
                    texts.WriteId(commit.Body);
                }

                return true;
            }
            catch (OutOfMemoryException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The indices into <paramref name="commits"/> of the commits <paramref name="query"/> finds, in log order, each
    /// once: the message (subject and body) contains every word of the trimmed query, in any order (case- and
    /// diacritic-insensitive), or the query is at least <see cref="MinimumHashPrefix"/> hex characters and the hash
    /// contains it (anywhere, not only at its start). An empty or whitespace-only query finds nothing. A cancelled token
    /// gives an empty list. Searching a log more than once: build its <see cref="Index"/> once and use
    /// <see cref="Matches(Index, string, CancellationToken)"/>.
    /// </summary>
    public static int[] Matches(IReadOnlyList<Commit> commits, string query, CancellationToken ct = default)
    {
        var index = new Index(commits, ct);
        using (index.Search)
        {
            return Matches(index, query, ct);
        }
    }

    /// <summary><see cref="Matches(IReadOnlyList{Commit}, string, CancellationToken)"/> on an index of the commits.</summary>
    public static int[] Matches(Index index, string query, CancellationToken ct = default)
    {
        if (index.Search is not { } search || ct.IsCancellationRequested)
        {
            return [];
        }

        var found = NativeCore.Call(
            CoreMessage.Request("search.find", new { handle = search.Id, query }), reply => reply.Array<int>());
        GC.KeepAlive(search);
        return ct.IsCancellationRequested ? [] : found;
    }

    /// <summary>
    /// <paramref name="text"/> without case and diacritics, as the search folds messages and queries: "Café" folds to
    /// "cafe" and "Straße" to "strasse". Half a surrogate pair becomes U+FFFD.
    /// </summary>
    internal static string Fold(string text) =>
        // Most file paths: a call for each of thousands of them would take many times longer.
        Ascii.IsValid(text)
            ? text.ToLowerInvariant()
            : NativeCore.Call(
                CoreMessage.Request("text.fold", new { text, rules = NativeCore.TextRules }),
                reply => reply.Decode<Folded>().Text);

    private sealed record Folded(string Text);
}
