// FirstParentLine: the walk through the log's index gives the answers of the old whole-log walk (a dictionary of
// every commit, HEAD's first parents to the end) for a commit on the line, past a merge and off the branch.
// Ported from FirstParentLineTests.swift at 52c12c9.
using Place = Histq.Core.FirstParentLine.Place;

namespace Histq.Core.Tests;

public sealed class FirstParentLineTests
{
    // HEAD h3 → h2 (merge of s2) → h1 → r. Side branch s2 → s1 → r, interleaved by date; o1 on another branch.
    private readonly List<Commit> commits =
    [
        Make("o1", "r"), Make("h3", "h2"), Make("h2", "h1", "s2"), Make("s2", "s1"),
        Make("h1", "r"), Make("s1", "r"), Make("r"),
    ];

    // Rebase places match the whole-log walk: on the line, past a merge, off the branch, not in the log.
    [Fact]
    public void PlacesMatchOldWalk()
    {
        var index = Index(commits);
        var (oldLine, oldPastMerge) = OldRebaseLine(commits, "h3");
        foreach (var hash in commits.Select(commit => commit.Hash).Append("missing"))
        {
            var line = new FirstParentLine("h3");
            var place = Place.Off;
            if (index.TryGetValue(hash, out var at))
            {
                line.Walk(at, commits, index);
                place = line.PlaceOf(at);
            }

            var position = oldLine.IndexOf(hash);
            var expected = position >= 0 ? Place.Line(position)
                : oldPastMerge.Contains(hash) ? Place.PastMerge : Place.Off;
            Assert.True(expected == place, hash);
        }

        // Spelled out: h3 on the line; the merge h2 and the first parents below it past it; s2, s1, o1 off.
        var whole = new FirstParentLine("h3");
        whole.Walk(commits.Count, commits, index);
        Assert.Equal(
            [Place.Off, Place.Line(0), Place.PastMerge, Place.Off, Place.PastMerge, Place.Off, Place.PastMerge],
            commits.Select(commit => whole.PlaceOf(index[commit.Hash])));
    }

    // Squash positions stop at the first merge and match the old line.
    [Fact]
    public void LinePositionsStopAtMerge()
    {
        var index = Index(commits);
        var (oldLine, _) = OldRebaseLine(commits, "h3");
        var line = new FirstParentLine("h3");
        line.Walk(commits.Count - 1, commits, index, toMerge: true);
        for (var at = 0; at < commits.Count; at++)
        {
            var position = oldLine.IndexOf(commits[at].Hash);
            Assert.True((position >= 0 ? position : null) == line.LinePositionOf(at), commits[at].Hash);
        }
    }

    // A linear history without a merge: every first parent is on the line, a walk resumes where it stopped.
    [Fact]
    public void LinearLineResumes()
    {
        List<Commit> linear = [Make("c3", "c2"), Make("x", "c1"), Make("c2", "c1"), Make("c1")];
        var index = Index(linear);
        var line = new FirstParentLine("c3");
        line.Walk(1, linear, index);
        Assert.Equal(Place.Off, line.PlaceOf(1));
        line.Walk(3, linear, index);
        Assert.Equal(
            [Place.Line(0), Place.Off, Place.Line(1), Place.Line(2)],
            Enumerable.Range(0, linear.Count).Select(line.PlaceOf));
    }

    // A HEAD outside the log has no line.
    [Fact]
    public void HeadOutsideLog()
    {
        var index = Index(commits);
        var line = new FirstParentLine("gone");
        line.Walk(commits.Count, commits, index);
        Assert.All(Enumerable.Range(0, commits.Count), at => Assert.Equal(Place.Off, line.PlaceOf(at)));
    }

    /// <summary>
    /// The old <c>RepoSession.rebaseLine()</c>: a dictionary of the whole log, HEAD's first parents until one is
    /// missing.
    /// </summary>
    private static (List<string> Line, HashSet<string> PastMerge) OldRebaseLine(List<Commit> commits, string head)
    {
        var byHash = new Dictionary<string, Commit>(StringComparer.Ordinal);
        foreach (var commit in commits)
        {
            byHash.TryAdd(commit.Hash, commit);
        }

        var line = new List<string>();
        var pastMerge = new HashSet<string>(StringComparer.Ordinal);
        var next = head;
        while (next is not null && byHash.TryGetValue(next, out var commit))
        {
            if (commit.IsMerge || pastMerge.Count > 0)
            {
                pastMerge.Add(next);
            }
            else
            {
                line.Add(next);
            }

            next = commit.Parents is [var first, ..] ? first : null;
        }

        return (line, pastMerge);
    }

    private static Dictionary<string, int> Index(List<Commit> commits) =>
        commits.Select((commit, position) => (commit.Hash, position))
            .ToDictionary(pair => pair.Hash, pair => pair.position, StringComparer.Ordinal);

    private static Commit Make(string hash, params string[] parents) =>
        new(hash, parents, "A", "a@histq.invalid", DateTimeOffset.MinValue, DateTimeOffset.MinValue, hash, "");
}
