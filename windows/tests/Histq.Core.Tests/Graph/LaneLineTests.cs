// LaneLine: the line through a commit follows first parents within its lane, stops at the fork, and never takes
// another line's commits. Ported from LaneLineTests.swift at ee39bcc.
namespace Histq.Core.Tests;

public sealed class LaneLineTests
{
    // A side branch's line stops at the fork; main's line keeps its first-parent run.
    [Fact]
    public void LineStaysInItsLane()
    {
        // M2 merges T2; M merges S; S and A fork from F. Lanes [0, 1, 0, 1, 0, 0, 0], as in GraphLayoutTests.
        Commit[] commits =
        [
            Make("m2", "m", "t2"), Make("t2", "m"), Make("m", "a", "s"), Make("s", "f"), Make("a", "f"), Make("f", "r"),
            Make("r"),
        ];
        var rows = new GraphLayout().Append(commits, TestContext.Current.CancellationToken);
        var index = commits.Select((commit, position) => (commit.Hash, position))
            .ToDictionary(pair => pair.Hash, pair => pair.position, StringComparer.Ordinal);

        // S's line ends above the fork F and does not take T2, which reuses its lane.
        Assert.Equal([3], LaneLine.Commits(3, commits, rows, index).Order());
        // Main's line runs from M2 to the root, without T2 or S.
        Assert.Equal([0, 2, 4, 5, 6], LaneLine.Commits(4, commits, rows, index).Order());
        // Mismatched input gives nothing.
        Assert.Empty(LaneLine.Commits(3, commits, rows[..^1], index));

        // M merges S; S and A fork from F; the tip O, below F, reuses S's lane. Lanes [0, 1, 0, 0, 1, 0].
        Commit[] reused = [Make("m", "a", "s"), Make("s", "f"), Make("a", "f"), Make("f", "x"), Make("o", "x"), Make("x")];
        var reusedRows = new GraphLayout().Append(reused, TestContext.Current.CancellationToken);
        var reusedIndex = reused.Select((commit, position) => (commit.Hash, position))
            .ToDictionary(pair => pair.Hash, pair => pair.position, StringComparer.Ordinal);
        Assert.Equal([0, 1, 0, 0, 1, 0], reusedRows.Select(row => row.Lane));
        // S's line ends above the fork F and does not take O, the next commit in its lane.
        Assert.Equal([1], LaneLine.Commits(1, reused, reusedRows, reusedIndex).Order());
    }

    private static Commit Make(string hash, params string[] parents) =>
        new(hash, parents, "A", "a@histq.invalid", DateTimeOffset.MinValue, DateTimeOffset.MinValue, hash, "");
}
