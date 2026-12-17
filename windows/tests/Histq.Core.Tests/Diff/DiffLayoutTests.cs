// Key feature tests for the diff table's held rows, text columns and guessed wraps: a reload keeps the rows on screen
// in place when a hunk above, on or below them is taken out, finds a row between changes by its text (a unique match
// beats a repeated one like "}"), and holds nothing with no rows on screen; a column and an offset convert both ways
// with tabs to the next stop, the half column the boundary; a row not measured yet guesses its lines from ASCII, CJK
// and surrogate pairs, at any columns. Ported behaviour from DiffLineTable.swift (heldRow, showsSame,
// DiffWrapMeasure.guessed) at d4ecc67.
using System.Text;

namespace Histq.Core.Tests;

public sealed class DiffLayoutTests
{
    private const string HunkA = "@@ -1,2 +1,2 @@\n a\n-b\n+c\n";
    private const string HunkB = "@@ -10,3 +10,3 @@\n }\n }\n-p\n+q\n";
    private const string HunkC = "@@ -20,3 +20,3 @@\n }\n }\n-p\n+q\n";
    private const string HunkD = "@@ -30,2 +30,2 @@\n k\n-m\n+n\n";

    private static IReadOnlyList<DiffTableRow> Rows(params string[] hunks) => Rows(DiffMode.Diff, hunks);

    private static IReadOnlyList<DiffTableRow> Rows(DiffMode mode, params string[] hunks) =>
        DiffSection.Make(
            DiffSide.Unstaged,
            Assert.Single(DiffReader.Parse(Encoding.UTF8.GetBytes(
                "diff --git a/f.txt b/f.txt\n--- a/f.txt\n+++ b/f.txt\n" + string.Concat(hunks)))),
            null, null)!.TableRows(mode);

    [Fact]
    public void HeldRowKeepsUnchangedRows()
    {
        // Read again: other row objects, the same text.
        var held = DiffHold.HeldRow([(6, -3.0)], Rows(HunkA, HunkB), Rows(HunkA, HunkB));

        Assert.Equal((6, -3.0), held);
    }

    [Fact]
    public void HeldRowShiftsRowsBelowAHunkRemovedAbove()
    {
        // Old: A at 0-3, B at 4-8. New: B at 0-4. Old row 7 ("-p") is new row 3.
        var oldRows = Rows(HunkA, HunkB);
        var rows = Rows(HunkB);

        Assert.Equal((3, 10.0), DiffHold.HeldRow([(7, 10.0)], oldRows, rows));
        // The first row on screen still there wins: A's rows are gone, B's first line is new row 1.
        Assert.Equal((1, 72.0), DiffHold.HeldRow([(2, 0.0), (3, 18.0), (5, 72.0)], oldRows, rows));
    }

    [Fact]
    public void HeldRowPutsTheNextRowAtTheTopWhenOnlyTheRowsOnScreenWereRemoved()
    {
        var held = DiffHold.HeldRow([(2, 5.0), (3, 23.0)], Rows(HunkA, HunkB), Rows(HunkB));

        Assert.Equal((1, 0.0), held);
    }

    [Fact]
    public void HeldRowKeepsRowsAboveAHunkRemovedBelow()
    {
        var held = DiffHold.HeldRow([(2, 5.0)], Rows(HunkA, HunkB), Rows(HunkA));

        Assert.Equal((2, 5.0), held);
    }

    [Fact]
    public void HeldRowFindsRepeatedTextBetweenChangesByItsNeighbours()
    {
        // Old: A 0-3, B 4-8, C 9-13, D 14-17. New: B 0-4, C 5-9: changes on both ends, B and C read the same.
        var oldRows = Rows(HunkA, HunkB, HunkC, HunkD);
        var rows = Rows(HunkB, HunkC);

        // C's first "}" and its next two rows read as B's too: the nearest to its old place.
        Assert.Equal((6, 4.0), DiffHold.HeldRow([(10, 4.0)], oldRows, rows));
        // A row found once wins over an earlier one found twice: "-p", "+q", a header only at new row 3.
        Assert.Equal((3, 36.0), DiffHold.HeldRow([(5, 0.0), (7, 36.0)], oldRows, rows));
        // Text found nowhere: none.
        Assert.Null(DiffHold.HeldRow([(15, 0.0)], oldRows, rows));
    }

    [Fact]
    public void HeldRowIsNoneWithoutRowsOnScreenOrRows()
    {
        Assert.Null(DiffHold.HeldRow([], Rows(HunkA), Rows(HunkA)));
        Assert.Null(DiffHold.HeldRow([(1, 0.0)], Rows(HunkA), []));
    }

    [Fact]
    public void ShowsSameComparesTextNotNumbersAndAnyTwoHeaders()
    {
        var a = Rows(HunkA);
        var b = Rows(HunkB);

        Assert.True(DiffHold.ShowsSame(a[0], b[0]));
        Assert.True(DiffHold.ShowsSame(b[1], Rows(HunkC)[1]));
        Assert.False(DiffHold.ShowsSame(a[1], b[1]));
        Assert.False(DiffHold.ShowsSame(a[0], a[1]));

        // Split pairs: both sides' text, whatever the line numbers.
        static DiffTableRow Pair(string hunk, string old) =>
            Assert.Single(Rows(DiffMode.Split, hunk), row => row.IsPair && row.Old?.Text == old);
        Assert.True(DiffHold.ShowsSame(Pair(HunkB, "p"), Pair(HunkC, "p")));
        Assert.False(DiffHold.ShowsSame(Pair(HunkB, "p"), Pair(HunkA, "b")));
        Assert.False(DiffHold.ShowsSame(Pair(HunkB, "p"), Rows(DiffMode.Split, HunkB)[0]));
    }

    [Fact]
    public void ColumnOfExpandsTabsToTheNextStop()
    {
        Assert.Equal([0, 1, 4, 5], Enumerable.Range(0, 4).Select(offset => DiffTextColumns.ColumnOf("a\tb", offset)));
        Assert.Equal(4, DiffTextColumns.ColumnOf("\tx", 1));
        Assert.Equal(8, DiffTextColumns.ColumnOf("abcd\te", 5));
        Assert.Equal(8, DiffTextColumns.ColumnOf("abc\t\t", 5));
        // Clamped to the text.
        Assert.Equal(0, DiffTextColumns.ColumnOf("ab", -1));
        Assert.Equal(2, DiffTextColumns.ColumnOf("ab", 9));
    }

    [Fact]
    public void OffsetAtSplitsEachCharacterAtItsHalfColumn()
    {
        // "a" spans 0-1, the tab 1-4, "b" 4-5.
        Assert.Equal(0, DiffTextColumns.OffsetAt("a\tb", 0.49));
        Assert.Equal(1, DiffTextColumns.OffsetAt("a\tb", 0.5));
        Assert.Equal(1, DiffTextColumns.OffsetAt("a\tb", 2.49));
        Assert.Equal(2, DiffTextColumns.OffsetAt("a\tb", 2.5));
        Assert.Equal(2, DiffTextColumns.OffsetAt("a\tb", 4.49));
        Assert.Equal(3, DiffTextColumns.OffsetAt("a\tb", 4.5));
        // A tab at a stop takes a whole one: 4-8 in "abcd\te".
        Assert.Equal(4, DiffTextColumns.OffsetAt("abcd\te", 5.9));
        Assert.Equal(5, DiffTextColumns.OffsetAt("abcd\te", 6));
        // Before and after the text.
        Assert.Equal(0, DiffTextColumns.OffsetAt("a\tb", -2));
        Assert.Equal(0, DiffTextColumns.OffsetAt("a\tb", double.NaN));
        Assert.Equal(3, DiffTextColumns.OffsetAt("a\tb", 40));
        Assert.Equal(0, DiffTextColumns.OffsetAt("", 3));

        // Each offset's column leads back to it.
        const string text = "\tab\t c\t\td";
        Assert.All(
            Enumerable.Range(0, text.Length + 1),
            offset => Assert.Equal(offset, DiffTextColumns.OffsetAt(text, DiffTextColumns.ColumnOf(text, offset))));
    }

    [Fact]
    public void GuessedLinesCountAsciiByColumns()
    {
        Assert.Equal(1, DiffWrap.GuessedLines("", 10));
        Assert.Equal(1, DiffWrap.GuessedLines("abcdefghij", 10));
        // Past the columns, each line a wide character short: 11 / 8.3.
        Assert.Equal(2, DiffWrap.GuessedLines("abcdefghijk", 10));
        // A tab takes a whole stop; Latin up to U+024F one column.
        Assert.Equal(1, DiffWrap.GuessedLines("\t\tab", 10));
        Assert.Equal(2, DiffWrap.GuessedLines("\t\t\t", 10));
        Assert.Equal(1, DiffWrap.GuessedLines("caf\u00E9", 4));
        // U+0250, past Latin: 4.7 / 2.3.
        Assert.Equal(3, DiffWrap.GuessedLines("caf\u0250", 4));
    }

    [Fact]
    public void GuessedLinesCountWideCharacters()
    {
        // CJK 1.7 columns each: 5.1 in 6, then 5.1 / 2.3 in 4.
        Assert.Equal(1, DiffWrap.GuessedLines("\u65E5\u672C\u8A9E", 6));
        Assert.Equal(3, DiffWrap.GuessedLines("\u65E5\u672C\u8A9E", 4));
        // A surrogate pair (an emoji) is one character of 2.3 columns, not two of 1.7.
        Assert.Equal(1, DiffWrap.GuessedLines("\U0001F600\U0001F600", 5));
        Assert.Equal(2, DiffWrap.GuessedLines("\U0001F600\U0001F600\U0001F600", 6));
        // A lone surrogate counts as a BMP character.
        Assert.Equal(1, DiffWrap.GuessedLines("\uD83D", 2));
    }

    [Fact]
    public void GuessedLinesTakeOneColumnAtLeast()
    {
        Assert.Equal(1, DiffWrap.GuessedLines("a", 1));
        Assert.Equal(3, DiffWrap.GuessedLines("abc", 1));
        Assert.Equal(3, DiffWrap.GuessedLines("abc", 0));
        Assert.Equal(3, DiffWrap.GuessedLines("abc", -5));
        Assert.Equal(1, DiffWrap.GuessedLines("", 0));
    }
}
