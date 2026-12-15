// Key feature tests for find in file: a query finds as many matches in Diff as in Split (a context line counted once,
// on its old half) and at least as many in Full file, which shows the lines outside the hunks too; hunk headers are not
// searched; matching is case-insensitive but diacritic-sensitive, non-overlapping; a monospaced row's match carries
// its columns with tabs expanded; next and previous wrap around; the summary and the cap read as on the Mac; the draw's
// row lookup finds a row's first match. Ported behaviour from DiffSearch.swift at 368befe, which has no Swift tests.
using System.Text;

namespace Histq.Core.Tests;

public sealed class DiffSearchTests
{
    // Lines 2-4 change ("value" twice per changed line); lines 1 and 5 are context; line 7 is outside the hunk.
    private const string Patch =
        "diff --git a/a.txt b/a.txt\n" +
        "index 1111111..2222222 100644\n" +
        "--- a/a.txt\n" +
        "+++ b/a.txt\n" +
        "@@ -1,5 +1,5 @@ value\n" +
        " value one\n" +
        "-old Value two value\n" +
        "-old value three\n" +
        "+new value two\n" +
        "+new VALUE three VALUE\n" +
        " five\n";

    // The same change with the whole file as context: two more lines, one of them with a match.
    private const string FullPatch =
        "diff --git a/a.txt b/a.txt\n" +
        "index 1111111..2222222 100644\n" +
        "--- a/a.txt\n" +
        "+++ b/a.txt\n" +
        "@@ -1,7 +1,7 @@\n" +
        " value one\n" +
        "-old Value two value\n" +
        "-old value three\n" +
        "+new value two\n" +
        "+new VALUE three VALUE\n" +
        " five\n" +
        " six\n" +
        " seven value\n";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static FileDiff Parse(string patch) => Assert.Single(DiffReader.Parse(Encoding.UTF8.GetBytes(patch)));

    private static DiffSection Section() =>
        DiffSection.Make(DiffSide.Commit, Parse(Patch), Parse(FullPatch), null)!;

    [Fact]
    public void FindsAsManyInDiffAsInSplitAndTheRestInFullFile()
    {
        var section = Section();

        var diff = DiffSearch.Find("value", [section], DiffMode.Diff, Token);
        var split = DiffSearch.Find("value", [section], DiffMode.Split, Token);
        var full = DiffSearch.Find("value", [section], DiffMode.Full, Token);

        // 1 (context) + 2 + 1 (removed) + 1 + 2 (added); the hunk header's "value" is not a line.
        Assert.Equal(7, diff.Matches.Length);
        Assert.Equal(diff.Matches.Length, split.Matches.Length);
        Assert.Equal(diff.Matches.Length + 1, full.Matches.Length);
        Assert.False(diff.Capped);
        Assert.All(diff.Matches, match => Assert.Equal(DiffTextColumn.Unified, match.Column));

        // Split: the context line once, on its old half; each removed line on the old half, each added on the new one.
        Assert.Equal(
            [DiffTextColumn.Old, DiffTextColumn.Old, DiffTextColumn.Old, DiffTextColumn.New, DiffTextColumn.Old,
                DiffTextColumn.New, DiffTextColumn.New],
            split.Matches.Select(match => match.Column));
        // Rows in order: the header is row 0, the context line row 1, the two pairs rows 2 and 3.
        Assert.Equal([1, 2, 2, 2, 3, 3, 3], split.Matches.Select(match => match.Row));
        Assert.Equal(new DiffTextRange(14, 5), split.Matches[2].Range);
    }

    [Fact]
    public void MatchesFoldCaseButNotDiacriticsAndDoNotOverlap()
    {
        Assert.Equal([new DiffTextRange(3, 1), new DiffTextRange(8, 1)], DiffSearch.Ranges("É", "café CAFÉ"));
        Assert.Empty(DiffSearch.Ranges("e", "café"));
        Assert.Equal([new DiffTextRange(0, 2), new DiffTextRange(2, 2)], DiffSearch.Ranges("aa", "aaaaa"));
        Assert.Empty(DiffSearch.Ranges("", "anything"));
        Assert.Empty(DiffSearch.Ranges("longer", "long"));
    }

    [Fact]
    public void MonospacedMatchesCarryTheirColumnsWithTabsExpanded()
    {
        const string patch =
            "diff --git a/t.txt b/t.txt\n--- a/t.txt\n+++ b/t.txt\n@@ -1 +1 @@\n-x\n+\tab\tfoo é\n";
        var section = DiffSection.Make(DiffSide.Commit, Parse(patch), null, null)!;
        var added = DiffSearch.Find("foo", [section], DiffMode.Diff, Token).Matches;

        var match = Assert.Single(added);
        Assert.Equal(new DiffTextRange(4, 3), match.Range);
        // Not printable ASCII (é): drawn by a text layout, so no columns.
        Assert.Null(match.Columns);

        const string ascii = "diff --git a/t.txt b/t.txt\n--- a/t.txt\n+++ b/t.txt\n@@ -1 +1 @@\n-x\n+\tab\tfoo\n";
        var plain = DiffSection.Make(DiffSide.Commit, Parse(ascii), null, null)!;
        // "\t" to column 4, "ab" to 6, "\t" to 8: "foo" is columns 8-10.
        Assert.Equal(new DiffTextRange(8, 3), Assert.Single(DiffSearch.Find("foo", [plain], DiffMode.Diff, Token).Matches).Columns);
    }

    [Fact]
    public void NextAndPreviousWrapAround()
    {
        Assert.Equal(0, DiffSearch.Next(null, 3));
        Assert.Equal(2, DiffSearch.Next(1, 3));
        Assert.Equal(0, DiffSearch.Next(2, 3));
        Assert.Equal(2, DiffSearch.Previous(null, 3));
        Assert.Equal(2, DiffSearch.Previous(0, 3));
        Assert.Equal(-1, DiffSearch.Next(null, 0));
        Assert.Equal(-1, DiffSearch.Previous(0, 0));
    }

    [Fact]
    public void SummaryReadsAsOnTheMac()
    {
        Assert.Equal("", DiffSearch.Summary("", 0, null, false, true));
        Assert.Equal("No results", DiffSearch.Summary("x", 0, null, false, true));
        Assert.Equal("", DiffSearch.Summary("x", 0, null, false, false));
        Assert.Equal("3 of 12", DiffSearch.Summary("x", 12, 2, false, true));
        Assert.Equal("0 of 12+", DiffSearch.Summary("x", 12, null, true, true));
    }

    [Fact]
    public void ManyMatchesAreCappedAndTheRowLookupFindsARowsFirst()
    {
        var builder = new StringBuilder("diff --git a/b.txt b/b.txt\n--- a/b.txt\n+++ b/b.txt\n@@ -1 +1,3 @@\n-x\n");
        builder.Append('+').Append(new string('a', DiffSearch.Limit + 5)).Append('\n');
        builder.Append("+aa\n+a\n");
        var section = DiffSection.Make(DiffSide.Commit, Parse(builder.ToString()), null, null)!;

        var capped = DiffSearch.Find("a", [section], DiffMode.Diff, Token);
        Assert.True(capped.Capped);
        Assert.Equal(DiffSearch.Limit, capped.Matches.Length);

        var few = DiffSearch.Find("aa", [section], DiffMode.Diff, Token).Matches;
        // Row 2 (the long line) has 5,002; row 3 one.
        Assert.Equal(3, few[^1].Row);
        Assert.Equal(few.Length - 1, DiffSearch.FirstAtOrAfter(few, 0, few.Length, 3));
        Assert.Equal(0, DiffSearch.FirstAtOrAfter(few, 0, few.Length, 0));
        Assert.Equal(few.Length, DiffSearch.FirstAtOrAfter(few, 0, few.Length, 4));
        Assert.Equal((0, few.Length), DiffSearch.OfSide(few, DiffSide.Commit));
        Assert.Equal((0, 0), DiffSearch.OfSide(few, DiffSide.Staged));
    }

    [Fact]
    public void ACancelledSearchFindsNothing()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Empty(DiffSearch.Find("value", [Section()], DiffMode.Diff, cancel.Token).Matches);
    }
}
