// What a Catch Up sends: from the candidate commits (the rows above a clicked one, or the selected ones), the branches
// that reach them, their authors with counts, and the commits the checked branches and authors keep, newest first and
// capped. Pure and thread-safe, so the app runs it off the UI thread on the log and refs captured at the click (a log
// of 100k commits takes one pass up to the oldest candidate). Ported from CatchUp.swift at ee39bcc. For a log the Rust
// core holds, the pass is there (core/histq-core/src/log_store.rs), and only who one author is, and which branches are
// shown in what order, stays here.
using System.Runtime.InteropServices;

namespace Histq.Core;

public static class CatchUp
{
    /// <summary>The commits a Catch Up summarizes at most: about what fits the context ceiling with numstat
    /// lines.</summary>
    public const int DefaultCap = 400;

    /// <summary>A local or remote branch tip, as the caller's refs list it.</summary>
    /// <param name="Name">The name the sheet shows (<c>main</c>, <c>origin/main</c>).</param>
    /// <param name="RefName">The full ref name (<c>refs/heads/main</c>), as the log filter's hidden and solo lists hold
    /// them.</param>
    /// <param name="Hash">The tip commit's hash.</param>
    /// <param name="IsHead">Whether this is the checked-out branch, which is kept whatever hidden and solo say.</param>
    public sealed record BranchTip(string Name, string RefName, string Hash, bool IsHead = false)
    {
        internal bool IsRemote => RefName.StartsWith("refs/remotes/", StringComparison.Ordinal);
    }

    /// <summary>A candidate author: <paramref name="Key"/> is the caller's identity (the app's avatar identity),
    /// <paramref name="Name"/> and <paramref name="Email"/> are from the newest of their candidate commits.</summary>
    public sealed record Author(string Key, string Name, string Email, int Count);

    /// <param name="Branches">The branches that reach at least one candidate: HEAD first, then local, then remote, each
    /// by name.</param>
    /// <param name="Authors">Every candidate's author, by count (most first), then name.</param>
    /// <param name="Commits">The newest <c>cap</c> commits the filters keep, in graph order (children before
    /// parents).</param>
    /// <param name="Legend">For each of <paramref name="Commits"/>, the positions in <paramref name="Branches"/> of the
    /// checked branches that contain it, ascending.</param>
    /// <param name="Total">How many commits the filters keep before the cap.</param>
    public sealed record Selection(
        IReadOnlyList<BranchTip> Branches, IReadOnlyList<Author> Authors, IReadOnlyList<Commit> Commits,
        IReadOnlyList<IReadOnlyList<int>> Legend, int Total);

    /// <summary>
    /// Selects from <paramref name="commits"/> (graph order, children before parents) at <paramref name="candidates"/>
    /// (indices into <paramref name="commits"/>; any order, duplicates and out-of-range ones are ignored).
    ///
    /// Tips whose full ref name is in <paramref name="hidden"/> are dropped, and when <paramref name="solo"/> is not empty
    /// only its tips are kept; the HEAD tip always stays (as the graph does). <paramref name="checkedBranches"/> holds
    /// full ref names, null for all: with every listed branch checked, the candidates no branch reaches (tag-only,
    /// detached) count too. <paramref name="checkedAuthors"/> holds author keys, null for all.
    /// <paramref name="commitIndex"/> (hash to index, as the log snapshot has it) is built from
    /// <paramref name="commits"/> when not given.
    /// </summary>
    public static Selection Select(
        IReadOnlyList<Commit> commits, IEnumerable<int> candidates, IReadOnlyList<BranchTip> tips,
        IReadOnlySet<string> hidden, IReadOnlyList<string> solo, IReadOnlySet<string>? checkedBranches,
        IReadOnlySet<string>? checkedAuthors, Func<string, string, string> authorKey, int cap = DefaultCap,
        IReadOnlyDictionary<string, int>? commitIndex = null)
    {
        // Candidates as flags in index order: graph order and no duplicates for free.
        var isCandidate = new List<bool>();
        var maxIndex = -1;
        foreach (var candidate in candidates)
        {
            if (candidate < 0 || candidate >= commits.Count)
                continue;
            while (isCandidate.Count <= candidate)
                isCandidate.Add(false);
            isCandidate[candidate] = true;
            maxIndex = Math.Max(maxIndex, candidate);
        }

        if (maxIndex < 0)
            return new Selection([], [], [], [], 0);

        var index = commitIndex ?? IndexOf(commits);
        var kept = Shown(tips, hidden, solo);

        // One bit per kept tip, in a multi-word bitset per commit (flat, `words` per row) so any number of branches
        // fits. A tip below the oldest candidate reaches none of them (parents always sit below their children).
        var words = Math.Max(1, (kept.Count + 63) / 64);
        var mask = new ulong[(maxIndex + 1) * words];
        for (var bit = 0; bit < kept.Count; bit++)
        {
            if (!index.TryGetValue(kept[bit].Hash, out var row) || row > maxIndex)
                continue;
            mask[row * words + bit / 64] |= Bit(bit);
        }

        // Every path from a tip to a candidate runs through the candidate's descendants, which come first.
        for (var row = 0; row <= maxIndex; row++)
        {
            foreach (var parent in commits[row].Parents)
            {
                if (!index.TryGetValue(parent, out var p) || p <= row || p > maxIndex)
                    continue;
                for (var w = 0; w < words; w++)
                    mask[p * words + w] |= mask[row * words + w];
            }
        }

        // The branches that reach a candidate, and the candidate authors.
        var reached = new ulong[words];
        var counts = new Tallies();
        var keys = new string[maxIndex + 1];
        for (var row = 0; row <= maxIndex; row++)
        {
            if (!isCandidate[row])
                continue;
            for (var w = 0; w < words; w++)
                reached[w] |= mask[row * words + w];
            var commit = commits[row];
            var key = authorKey(commit.AuthorEmail, commit.AuthorName);
            keys[row] = key;
            counts.Add(key, commit.AuthorName, commit.AuthorEmail, 1);
        }

        var listedBits = Listed(kept, reached);
        var branches = listedBits.Select(bit => kept[bit]).ToList();

        // The checked branches as (bit, legend position), and as a mask for the filter.
        var checkedTips = listedBits.Select((bit, position) => (Bit: bit, Position: position))
            .Where(entry => checkedBranches?.Contains(kept[entry.Bit].RefName) ?? true)
            .ToList();
        var allChecked = checkedTips.Count == listedBits.Count;
        var checkedMask = new ulong[words];
        foreach (var entry in checkedTips)
            checkedMask[entry.Bit / 64] |= Bit(entry.Bit);

        var picked = new List<Commit>();
        var legend = new List<IReadOnlyList<int>>();
        var total = 0;
        for (var row = 0; row <= maxIndex; row++)
        {
            if (!isCandidate[row] || !(checkedAuthors?.Contains(keys[row]) ?? true))
                continue;
            var start = row * words;
            if (!allChecked && !Enumerable.Range(0, words).Any(w => (mask[start + w] & checkedMask[w]) != 0))
                continue;
            total++;
            if (picked.Count >= cap)
                continue;
            picked.Add(commits[row]);
            legend.Add(checkedTips.Where(entry => (mask[start + entry.Bit / 64] & Bit(entry.Bit)) != 0)
                .Select(entry => entry.Position).ToList());
        }

        return new Selection(branches, counts.Authors(), picked, legend, total);
    }

    /// <summary>The commits of a log a Catch Up is about.</summary>
    public abstract record Candidates
    {
        private Candidates()
        {
        }

        /// <summary>The first ones: those above a clicked row.</summary>
        public static Candidates First(int count) => new FirstRows(count);

        /// <summary>Those at <paramref name="rows"/>, in any order; duplicates and out-of-range ones are
        /// ignored.</summary>
        public static Candidates At(IReadOnlyList<int> rows) => new ListedRows(rows);

        /// <summary>How many it names.</summary>
        public abstract int Count { get; }

        internal abstract IEnumerable<int> RowsIn(int commitCount);

        /// <summary><c>CANDIDATES</c> of histq_core.h, whose list is at the start of the byte section
        /// (<see cref="ListedBytes"/>).</summary>
        internal abstract object Message { get; }

        internal virtual byte[] ListedBytes => [];

        private sealed record FirstRows(int Rows) : Candidates
        {
            public override int Count => Math.Max(Rows, 0);

            internal override IEnumerable<int> RowsIn(int commitCount) =>
                Enumerable.Range(0, Math.Min(Count, commitCount));

            internal override object Message => new { first = Count };
        }

        private sealed record ListedRows(IReadOnlyList<int> Rows) : Candidates
        {
            public override int Count => Rows.Count;

            internal override IEnumerable<int> RowsIn(int commitCount) => Rows;

            internal override object Message => new { rows = new[] { 0, Rows.Count * sizeof(int) } };

            internal override byte[] ListedBytes => MemoryMarshal.AsBytes(Rows.ToArray().AsSpan()).ToArray();
        }
    }

    /// <summary>The same selection from the commits of <paramref name="log"/>, whose core does the pass over them. Throws
    /// <see cref="OperationCanceledException"/> when <paramref name="ct"/> is cancelled.</summary>
    public static async Task<Selection> SelectAsync(
        RepoSnapshot log, Candidates candidates, IReadOnlyList<BranchTip> tips, IReadOnlySet<string> hidden,
        IReadOnlyList<string> solo, IReadOnlySet<string>? checkedBranches, IReadOnlySet<string>? checkedAuthors,
        Func<string, string, string> authorKey, int cap = DefaultCap, CancellationToken ct = default)
    {
        if (log.Store is not { } store)
        {
            ct.ThrowIfCancellationRequested();
            return Select(
                log.Commits, candidates.RowsIn(log.Commits.Count), tips, hidden, solo, checkedBranches, checkedAuthors,
                authorKey, cap, log.CommitIndex);
        }

        // Who one person is only `authorKey` knows: the core tells names and emails apart, and gets those of the checked
        // keys back.
        var counts = new Tallies();
        var checkedPairs = new List<LogAuthor>();
        foreach (var author in await store.AuthorsAsync(candidates, ct).ConfigureAwait(false))
        {
            var key = authorKey(author.Email, author.Name);
            counts.Add(key, author.Name, author.Email, author.Count);
            if (checkedAuthors?.Contains(key) == true)
                checkedPairs.Add(author);
        }

        // What is no hash is no commit of the log, and reaches nothing.
        var kept = Shown(tips, hidden, solo).Where(tip => LogParser.IsHash(tip.Hash)).ToList();
        var rows = candidates.ListedBytes;
        var names = LogStore.NamesOf(checkedPairs);
        var (total, listedBits, picked, legend) = await store.AskAsync(
            id => CoreMessage.Request(
                "log.catch_up",
                new
                {
                    handle = id,
                    candidates = candidates.Message,
                    tips = kept.Select(tip => tip.Hash),
                    @checked = checkedBranches is null
                        ? null
                        : Enumerable.Range(0, kept.Count).Where(bit => checkedBranches.Contains(kept[bit].RefName)),
                    authors = checkedAuthors is null ? null : new[] { rows.Length, names.Length },
                    cap = Math.Max(cap, 0),
                },
                [.. rows, .. names]),
            message =>
            {
                var reply = message.Decode<PickedReply>();
                var words = (kept.Count + 63) / 64;
                // Which tips reach a candidate, then the mask of each picked commit, then their rows.
                var masks = message.View.Array<ulong>(0, (1 + reply.Picked) * words);
                var listed = Listed(kept, masks);
                var legend = new List<IReadOnlyList<int>>(reply.Picked);
                for (var number = 1; number <= reply.Picked; number++)
                {
                    var mask = masks.AsMemory(number * words, words);
                    legend.Add(Enumerable.Range(0, listed.Count)
                        .Where(place => (mask.Span[listed[place] / 64] & Bit(listed[place])) != 0).ToList());
                }

                var picked = message.View.Array<int>(masks.Length * sizeof(ulong), reply.Picked);
                return (reply.Total, listed, picked, legend);
            },
            ct).ConfigureAwait(false);
        return new Selection(
            listedBits.Select(bit => kept[bit]).ToList(), counts.Authors(), store.CommitsAt(picked, ct), legend, total);
    }

    private sealed record PickedReply(int Total, int Picked);

    /// <summary>The tips the graph shows: the HEAD tip always.</summary>
    private static List<BranchTip> Shown(
        IReadOnlyList<BranchTip> tips, IReadOnlySet<string> hidden, IReadOnlyList<string> solo)
    {
        var soloSet = new HashSet<string>(solo, StringComparer.Ordinal);
        return tips.Where(tip => tip.IsHead
                                 || (!hidden.Contains(tip.RefName)
                                     && (soloSet.Count == 0 || soloSet.Contains(tip.RefName)))).ToList();
    }

    /// <summary>The positions in <paramref name="tips"/> of those that are <paramref name="reached"/> (one bit each), in
    /// the order of <see cref="Selection.Branches"/>.</summary>
    private static List<int> Listed(List<BranchTip> tips, ulong[] reached) =>
        Enumerable.Range(0, tips.Count).Where(bit => (reached[bit / 64] & Bit(bit)) != 0)
            .OrderBy(bit => tips[bit].IsHead ? 0 : 1)
            .ThenBy(bit => tips[bit].IsRemote ? 1 : 0)
            .ThenBy(bit => tips[bit].Name, SwiftOrder)
            .ToList();

    /// <summary>The candidates of each author key, with the name and email of the newest.</summary>
    private sealed class Tallies
    {
        private readonly Dictionary<string, (string Name, string Email, int Count)> _counts = new(StringComparer.Ordinal);

        public void Add(string key, string name, string email, int count) =>
            _counts[key] = _counts.TryGetValue(key, out var known)
                ? known with { Count = known.Count + count }
                : (name, email, count);

        /// <summary>In the order of <see cref="Selection.Authors"/>.</summary>
        public List<Author> Authors() =>
            _counts.Select(each => new Author(each.Key, each.Value.Name, each.Value.Email, each.Value.Count))
                .OrderByDescending(author => author.Count)
                .ThenBy(author => author.Name, SwiftOrder)
                .ThenBy(author => author.Key, SwiftOrder)
                .ToList();
    }

    /// <summary>Swift's String order: by Unicode scalar values.</summary>
    private static readonly Comparer<string> SwiftOrder = Comparer<string>.Create(SwiftJson.CompareScalars);

    private static ulong Bit(int bit) => 1UL << (bit % 64);

    /// <summary>Hash to index; the first of two commits with the same hash wins.</summary>
    private static Dictionary<string, int> IndexOf(IReadOnlyList<Commit> commits)
    {
        var index = new Dictionary<string, int>(commits.Count, StringComparer.Ordinal);
        for (var row = 0; row < commits.Count; row++)
            index.TryAdd(commits[row].Hash, row);
        return index;
    }
}
