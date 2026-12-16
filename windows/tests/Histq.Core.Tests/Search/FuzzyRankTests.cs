// Ported from FuzzyRankTests.swift at ee39bcc. Key feature test for the ranking (the command palette, and the loaded
// models filter of Settings › AI): an abbreviated query ranks the row it abbreviates first among the palette's real
// neighbours (the remote branch of the same name, the detached checkout, a merge of that branch).
namespace Histq.Core.Tests;

public sealed class FuzzyRankTests
{
    [Fact]
    public void AbbreviationRanksCheckoutFirst()
    {
        string[] titles =
        [
            "Pull", "Fetch All", "Merge develop into main", "Rebase main onto develop",
            "Checkout This Commit (Detached)…", "Checkout feature", "Checkout origin/develop", "Checkout develop",
            "Cherry-pick Commit", "Switch to tab develop-notes",
        ];
        var rows = titles.Select(title => (IReadOnlyList<string>)[title.ToLowerInvariant()]).ToList();
        var ranked = FuzzyRank.Rank(rows, "chk dev", 50, TestContext.Current.CancellationToken)
            .Select(index => titles[index]).ToList();
        Assert.Equal("Checkout develop", ranked.FirstOrDefault());
        Assert.Contains("Checkout origin/develop", ranked);
        Assert.DoesNotContain("Checkout feature", ranked);
        Assert.DoesNotContain("Merge develop into main", ranked);
    }
}
