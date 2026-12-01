// HeadReach: the bitset gives the commits HEAD reaches (WorktreeReach.Masks with HEAD as its only tip as the oracle)
// and their runs within a range, across word boundaries, with a merge and another branch interleaved by date.
// Ported from HeadReachTests.swift at 52c12c9.
namespace Histq.Core.Tests;

public sealed class HeadReachTests
{
    // Reached commits and their runs match a reach walk from HEAD.
    [Fact]
    public void ReachAndRunsMatchWalk()
    {
        // o1 (another branch's tip, above HEAD) → f0; HEAD h2 merges s2 (→ s1 → l9) into l0 → … → l99 → r; f0 → … →
        // f49 → r between the line's commits.
        var commits = new List<Commit> { Make("o1", "f0"), Make("h2", "l0", "s2") };
        for (var i = 0; i < 100; i++)
        {
            commits.Add(Make($"l{i}", i == 99 ? "r" : $"l{i + 1}"));
            if (i % 2 == 0)
            {
                commits.Add(Make($"f{i / 2}", i == 98 ? "r" : $"f{i / 2 + 1}"));
            }

            if (i == 3)
            {
                commits.Add(Make("s2", "s1"));
            }

            if (i == 7)
            {
                commits.Add(Make("s1", "l9"));
            }
        }

        commits.Add(Make("r"));
        var index = commits.Select((commit, position) => (commit.Hash, position))
            .ToDictionary(pair => pair.Hash, pair => pair.position, StringComparer.Ordinal);
        var ct = TestContext.Current.CancellationToken;
        var oracle = WorktreeReach.Masks(commits, index, ["h2"], ct).Select(mask => mask != 0).ToArray();

        var reach = new HeadReach(commits, index, "h2", ct);
        Assert.Equal(commits.Count, reach.Count);
        Assert.Equal(oracle, Enumerable.Range(0, commits.Count).Select(reach.Contains));
        Assert.False(reach.Contains(-1));
        Assert.False(reach.Contains(commits.Count));
        (int, int)[] ranges = [(0, commits.Count), (5, 70), (63, 129), (64, 128), (10, 10), (100, 500)];
        foreach (var (lower, upper) in ranges)
        {
            Assert.Equal(Runs(oracle, lower, upper), reach.Runs(lower, upper));
        }

        var outside = new HeadReach(commits, index, "gone", ct);
        Assert.Empty(outside.Runs(0, commits.Count));
    }

    private static List<(int Lower, int Upper)> Runs(bool[] reached, int lower, int upper)
    {
        var runs = new List<(int Lower, int Upper)>();
        for (var i = Math.Max(lower, 0); i < Math.Min(upper, reached.Length); i++)
        {
            if (!reached[i])
            {
                continue;
            }

            if (runs.Count > 0 && runs[^1].Upper == i)
            {
                runs[^1] = (runs[^1].Lower, i + 1);
            }
            else
            {
                runs.Add((i, i + 1));
            }
        }

        return runs;
    }

    private static Commit Make(string hash, params string[] parents) =>
        new(hash, parents, "A", "a@histq.invalid", DateTimeOffset.MinValue, DateTimeOffset.MinValue, hash, "");
}
