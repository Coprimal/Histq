// What a Catch Up sends: from the candidate commits (the rows above a clicked one, or the selected ones), the branches
// that reach them, their authors with counts, and the commits the checked branches and authors keep, newest first and
// capped. Pure and thread-safe, so the app runs it off the UI thread on the log and refs captured at the click (a log
// of 100k commits takes one pass up to the oldest candidate). Ported from CatchUp.swift at ee39bcc.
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
        var soloSet = new HashSet<string>(solo, StringComparer.Ordinal);
        var kept = tips.Where(tip => tip.IsHead
                                     || (!hidden.Contains(tip.RefName)
                                         && (soloSet.Count == 0 || soloSet.Contains(tip.RefName)))).ToList();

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
        var counts = new Dictionary<string, (string Name, string Email, int Count)>(StringComparer.Ordinal);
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
            counts[key] = counts.TryGetValue(key, out var count)
                ? count with { Count = count.Count + 1 }
                : (commit.AuthorName, commit.AuthorEmail, 1);
        }

        var listedBits = Enumerable.Range(0, kept.Count).Where(bit => (reached[bit / 64] & Bit(bit)) != 0)
            .OrderBy(bit => kept[bit].IsHead ? 0 : 1)
            .ThenBy(bit => kept[bit].IsRemote ? 1 : 0)
            .ThenBy(bit => kept[bit].Name, SwiftOrder)
            .ToList();
        var branches = listedBits.Select(bit => kept[bit]).ToList();
        var authors = counts.Select(each => new Author(each.Key, each.Value.Name, each.Value.Email, each.Value.Count))
            .OrderByDescending(author => author.Count)
            .ThenBy(author => author.Name, SwiftOrder)
            .ThenBy(author => author.Key, SwiftOrder)
            .ToList();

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

        return new Selection(branches, authors, picked, legend, total);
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
