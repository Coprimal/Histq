// Key feature tests for the diff table's rows and layout: a parsed diff gives a header row per hunk and its lines with
// line numbers, the CR of a CRLF line dropped and the changed part of a replaced line marked; Split puts each removed
// block beside the added block after it, padding the shorter one; Previous / Next Change find the block starts on
// either side of the anchor (none past the last); wrapped rows are as tall as their column-counted lines, non-ASCII
// ones measured; an offset finds its row at exact edges, above the top, past the end and in an empty table; a paint
// record keeps token columns with tabs expanded and replaces bidi controls one for one; an untracked file's section adds
// every line. Ported behaviour from
// DiffLineTable.swift (DiffRowBuilder, DiffLayout, jump) at fa39b0c, which has no Swift tests of its own.
using System.Text;

namespace Histq.Core.Tests;

public sealed class DiffRowsTests
{
    // Hunk 1: two removed lines, then three added (no pairs to mark); hunk 2: a CRLF line replaced in place.
    private const string Patch =
        "diff --git a/src/a.cs b/src/a.cs\n" +
        "index 1111111..2222222 100644\n" +
        "--- a/src/a.cs\n" +
        "+++ b/src/a.cs\n" +
        "@@ -1,4 +1,5 @@ class A\n" +
        " int a = 1;\n" +
        "-int b = 2;\n" +
        "-int c = 3;\n" +
        "+int b = 20;\n" +
        "+int c = 30;\n" +
        "+int d = 4;\n" +
        " int e = 5;\n" +
        "@@ -10,3 +11,3 @@\n" +
        " x\n" +
        "-int y = 1;\r\n" +
        "+int y = 10;\r\n" +
        " w\n";

    private static readonly DiffMetrics Metrics = new(12, 7);

    private static DiffSection Section() =>
        DiffSection.Make(
            DiffSide.Commit, Assert.Single(DiffReader.Parse(Encoding.UTF8.GetBytes(Patch))), null,
            LanguageTable.LanguageForPath("src/a.cs"))!;

    [Fact]
    public void DiffModeRowsHaveHeadersNumbersAndMarks()
    {
        var section = Section();
        var rows = section.Rows;

        Assert.Equal(13, rows.Count);
        Assert.Equal(DiffRowKind.Hunk, rows[0].Kind);
        Assert.Equal("@@ -1,4 +1,5 @@ class A", rows[0].Text);
        Assert.Equal("@@ -10,3 +11,3 @@", rows[8].Text);
        Assert.Equal(
            [DiffRowKind.Context, DiffRowKind.Removed, DiffRowKind.Removed, DiffRowKind.Added, DiffRowKind.Added,
                DiffRowKind.Added, DiffRowKind.Context],
            rows.Skip(1).Take(7).Select(row => row.Kind));
        Assert.Equal(((int?)1, (int?)1), (rows[1].OldLine, rows[1].NewLine));
        Assert.Equal(((int?)null, (int?)4), (rows[6].OldLine, rows[6].NewLine));
        Assert.Equal("4", rows[6].NewNumber);
        Assert.Equal((DiffLineID?)new DiffLineID(1, 1), rows[10].Id);

        // The CR is not part of the text; only the pair of hunk 2 has a changed part ("1;" → "10;").
        Assert.Equal("int y = 1;", rows[10].Text);
        Assert.Equal("int y = 10;", rows[11].Text);
        Assert.Null(rows[10].Emphasis);
        Assert.Equal((DiffTextRange?)new DiffTextRange(9, 1), rows[11].Emphasis);
        Assert.All(rows.Take(8), row => Assert.Null(row.Emphasis));

        // Full file mode without a full diff shows the same rows; the counts are the diff's.
        Assert.Same(section.TableRows(DiffMode.Diff), section.TableRows(DiffMode.Full));
        Assert.Equal((4, 3), (section.Additions, section.Deletions));
        Assert.Equal(13, section.LargestLine);
        Assert.Equal(DiffMode.Split, DiffModes.Parse("split"));
        Assert.Equal(DiffMode.Diff, DiffModes.Parse("bogus"));
    }

    [Fact]
    public void SplitPairsRemovedWithAddedAndPadsTheShorterBlock()
    {
        var rows = Section().TableRows(DiffMode.Split);

        Assert.Equal(10, rows.Count);
        Assert.Equal((int?)0, rows[0].HunkHeader);
        Assert.Same(rows[1].Old, rows[1].New);
        Assert.Equal(("int b = 2;", "int b = 20;"), (rows[2].Old!.Text, rows[2].New!.Text));
        Assert.Equal(("int c = 3;", "int c = 30;"), (rows[3].Old!.Text, rows[3].New!.Text));
        Assert.Null(rows[4].Old);
        Assert.Equal("int d = 4;", rows[4].New!.Text);
        Assert.Equal(DiffRowKind.Context, rows[5].Old!.Kind);
        Assert.Equal((int?)1, rows[6].HunkHeader);
        Assert.Equal(("int y = 1;", "int y = 10;"), (rows[8].Old!.Text, rows[8].New!.Text));
        Assert.Equal([2, 8], Section().ChangeStarts(DiffMode.Split));
    }

    [Fact]
    public void JumpsGoToTheBlockStartsAroundTheAnchor()
    {
        var section = Section();
        var rows = section.TableRows(DiffMode.Diff);
        var starts = section.ChangeStarts(DiffMode.Diff);
        var layout = DiffLayout.For(rows, Metrics, null, (_, _) => 1);

        Assert.Equal([2, 10], starts);
        // From the top the first change already sits at the anchor (3 lines down): Next goes to the second one.
        Assert.Equal(10, DiffJump.Target(starts, layout, 0, Metrics.LineHeight, DiffJumpDirection.Next));
        Assert.Equal(-1, DiffJump.Target(starts, layout, 0, Metrics.LineHeight, DiffJumpDirection.Previous));

        var atSecond = DiffJump.OffsetFor(layout, 10, Metrics.LineHeight);
        Assert.Equal(layout.TopOf(10) - 3 * Metrics.LineHeight, atSecond);
        Assert.Equal(-1, DiffJump.Target(starts, layout, atSecond, Metrics.LineHeight, DiffJumpDirection.Next));
        Assert.Equal(2, DiffJump.Target(starts, layout, atSecond, Metrics.LineHeight, DiffJumpDirection.Previous));
        Assert.Equal(-1, DiffJump.Target([], layout, 0, Metrics.LineHeight, DiffJumpDirection.Next));
    }

    [Fact]
    public void WrappedRowsAreAsTallAsTheirLines()
    {
        var rows = Section().TableRows(DiffMode.Diff);
        var measured = new List<string>();
        var layout = DiffLayout.For(rows, Metrics, 10, (text, _) =>
        {
            measured.Add(text);
            return 1;
        });

        Assert.Equal(36, layout.HeightOf(0));
        Assert.Equal(18, layout.HeightOf(1));
        // "int b = 20;" is 11 columns: two lines of 15 plus the 3 epx padding.
        Assert.Equal(33, layout.HeightOf(4));
        Assert.Empty(measured);

        Assert.Equal((int?)2, DiffWrap.AsciiLines("\tab", 4));
        Assert.Equal((int?)1, DiffWrap.AsciiLines("", 4));
        Assert.Null(DiffWrap.AsciiLines("caf\u00E9", 4));

        var unicode = DiffSection.Make(
            DiffSide.Commit,
            Assert.Single(DiffReader.Parse(Encoding.UTF8.GetBytes(
                "diff --git a/t.txt b/t.txt\n--- a/t.txt\n+++ b/t.txt\n@@ -1 +1 @@\n-caf\u00E9\n+caf\u00E9s\n"))),
            null, null)!;
        var unicodeLayout = DiffLayout.For(unicode.TableRows(DiffMode.Diff), Metrics, 2, (text, columns) =>
        {
            measured.Add(text);
            return 3;
        });
        Assert.Equal(["caf\u00E9", "caf\u00E9s"], measured);
        Assert.Equal(Metrics.WrappedHeight(3), unicodeLayout.HeightOf(1));
    }

    [Fact]
    public void OffsetsFindTheirRowAtEdgesAndPastTheEnds()
    {
        var layout = new DiffLayout(4, row => row == 0 ? 36 : 18);

        Assert.Equal(90, layout.TotalHeight);
        Assert.Equal(0, layout.RowAt(-5));
        Assert.Equal(0, layout.RowAt(0));
        Assert.Equal(0, layout.RowAt(35.999));
        Assert.Equal(1, layout.RowAt(36));
        Assert.Equal(2, layout.RowAt(54));
        Assert.Equal(3, layout.RowAt(89.9));
        Assert.Equal(3, layout.RowAt(90));
        Assert.Equal(3, layout.RowAt(double.PositiveInfinity));
        Assert.Equal(0, layout.RowAt(double.NaN));
        Assert.Equal(72, layout.TopOf(3));
        Assert.Equal(90, layout.TopOf(99));
        Assert.Equal(-1, DiffLayout.Empty.RowAt(0));
        Assert.Equal(0, DiffLayout.Empty.TotalHeight);

        // A large table stays exact.
        var big = new DiffLayout(100_000, _ => 18);
        Assert.Equal(54_321, big.RowAt(54_321 * 18.0 + 17.5));
    }

    [Fact]
    public void PaintRecordsKeepColumnsAndReplaceBidiControls()
    {
        IReadOnlyList<SyntaxToken> tokens =
            [new SyntaxToken(1, 3, TokenKind.Keyword), new SyntaxToken(9, 1, TokenKind.Number)];
        var paint = DiffRowPaint.Make("\tint x = 1; // c", tokens, new DiffTextRange(9, 1));

        Assert.True(paint.IsMonospace);
        Assert.Equal(19, paint.Columns);
        Assert.Contains(new DiffPaintPiece(4, "int", TokenKind.Keyword), paint.Pieces);
        Assert.Contains(new DiffPaintPiece(12, "1", TokenKind.Number), paint.Pieces);
        Assert.Contains(paint.Pieces, piece => piece.Kind == TokenKind.Plain && piece.Column == 8
            && piece.Text == "x =  ; // c");
        Assert.Equal((DiffTextRange?)new DiffTextRange(12, 1), paint.EmphasisColumns);

        // A U+202E override is replaced in place (offsets hold) and the line needs a text layout.
        var hostile = DiffRowPaint.Make("a\u202Eb\u0007c", [], null);
        Assert.Equal("a\uFFFDb\uFFFDc", hostile.DisplayText);
        Assert.False(hostile.IsMonospace);
        Assert.Empty(hostile.Pieces);

        // A long line is cut into pieces of at most SegmentColumns columns.
        var wide = DiffRowPaint.Make(new string('x', 300), [], null);
        Assert.Equal([0, 128, 256], wide.Pieces.Select(piece => piece.Column));
        Assert.All(wide.Pieces, piece => Assert.True(piece.Text.Length <= DiffRowPaint.SegmentColumns));
    }

    [Fact]
    public void LongLineCutsBeforeTheTextElementHoldingTheCap()
    {
        Assert.Equal(LongLine.Mark.Length, LongLine.MeasureStandIn.Length);

        // Exactly the cap: drawn whole, no mark.
        var exact = new string('x', LongLine.Cap);
        Assert.Null(LongLine.Visible(exact));
        var whole = DiffRowPaint.Make(exact, [], null);
        Assert.False(whole.IsCut);
        Assert.Equal(LongLine.Cap, whole.DisplayText.Length);
        Assert.Equal(LongLine.Cap, whole.Columns);

        // One unit more: cut at the cap, the mark's columns added for the sideways scroll.
        var over = DiffRowPaint.Make(new string('x', LongLine.Cap + 1), [], null);
        Assert.True(over.IsCut);
        Assert.Equal(LongLine.Cap, over.DisplayText.Length);
        Assert.Equal(LongLine.Cap + LongLine.Mark.Length, over.Columns);
        Assert.Equal(LongLine.Cap, over.TextColumns);
        Assert.Equal(new string('x', LongLine.Cap) + LongLine.MeasureStandIn, over.MeasuredText);

        // 'e' + U+0301 straddling the cap: the whole sequence goes.
        var combining = new string('x', LongLine.Cap - 1) + "e\u0301" + new string('y', 50);
        Assert.Equal(new string('x', LongLine.Cap - 1), LongLine.Visible(combining));
        var accent = DiffRowPaint.Make(combining, [], null);
        Assert.True(accent.IsCut);
        Assert.Equal(LongLine.Cap - 1, accent.DisplayText.Length);

        // A surrogate pair straddling the cap stays whole (not drawn: the rest is ASCII, drawn monospaced).
        var pair = new string('x', LongLine.Cap - 1) + "\U0001F600" + "tail";
        Assert.Equal(LongLine.Cap - 1, LongLine.VisibleLength(pair));
        var emoji = DiffRowPaint.Make(pair, [], null);
        Assert.True(emoji.IsCut);
        Assert.True(emoji.IsMonospace);
        Assert.Equal(LongLine.Cap - 1, emoji.DisplayText.Length);
        Assert.Equal(LongLine.Cap - 1 + LongLine.Mark.Length, emoji.Columns);

        // A combining run past the cap with no ASCII near it is cut between two scalars, never in a pair.
        var marks = new string('x', 100) + string.Concat(Enumerable.Repeat("\U0001D165", LongLine.Cap));
        var cut = LongLine.VisibleLength(marks);
        Assert.True(cut <= LongLine.Cap);
        Assert.False(char.IsHighSurrogate(marks[cut - 1]));
    }

    // An untracked file's section (DiffSection.Untracked): its lines added and numbered from 1, a last line without a
    // final newline marked, a CRLF line keeping its CR in the line's bytes, an empty file with no hunk.
    [Theory]
    [InlineData("one\ntwo\n", new[] { "one", "two" }, false)]
    [InlineData("one\ntwo", new[] { "one", "two" }, true)]
    [InlineData("one\r\ntwo\r\n", new[] { "one\r", "two\r" }, false)]
    [InlineData("", new string[0], false)]
    public void UntrackedSectionAddsEveryLine(string text, string[] lines, bool lastWithoutNewline)
    {
        var section = DiffSection.Untracked("new.txt", Encoding.UTF8.GetBytes(text), null);

        Assert.Equal(DiffSide.Untracked, section.Side);
        Assert.Equal(FileDiffChange.Added, section.Diff.Change);
        Assert.Equal("new.txt", section.Diff.Path);
        Assert.Equal(lines.Length, section.Additions);
        Assert.Equal(0, section.Deletions);
        if (lines.Length == 0)
        {
            Assert.Empty(section.Diff.Hunks);
            Assert.Empty(section.Rows);
            return;
        }

        DiffHunk hunk = Assert.Single(section.Diff.Hunks);
        Assert.Equal((0, 0, 1, lines.Length), (hunk.OldStart, hunk.OldCount, hunk.NewStart, hunk.NewCount));
        Assert.Equal(lines, hunk.Lines.Select(line => Encoding.UTF8.GetString(line.Content)));
        Assert.All(hunk.Lines, line => Assert.Equal(DiffLineKind.Added, line.Kind));
        Assert.Equal(Enumerable.Range(1, lines.Length).Cast<int?>(), hunk.Lines.Select(line => line.NewLine));
        Assert.All(hunk.Lines, line => Assert.Null(line.OldLine));
        Assert.Equal(lastWithoutNewline, hunk.Lines[^1].NoNewlineAtEnd);
        Assert.All(hunk.Lines.SkipLast(1), line => Assert.False(line.NoNewlineAtEnd));
        // The header row, then one added row per line.
        Assert.Equal(lines.Length + 1, section.Rows.Count);
    }
}

public sealed class DiffSizeCheckTests
{
    private const string Head = "1111111111111111111111111111111111111111";
    private const string Parent = Head + "^";

    // Every path of a rename is checked on both sides, once each; a working tree side checks none.
    [Fact]
    public void ObjectsCoverEveryPathOnEverySide()
    {
        Assert.Equal(
            [$"{Head}:bin/run", $"{Head}:bin", $"{Parent}:bin/run", $"{Parent}:bin"],
            DiffSizeCheck.Objects(Head, Parent, "bin/run", "bin"));
        Assert.Equal([$"{Head}:a.txt", $"{Parent}:a.txt"], DiffSizeCheck.Objects(Head, Parent, "a.txt", null));
        Assert.Equal([$"{Head}:a.txt"], DiffSizeCheck.Objects(null, Head, "a.txt", "a.txt"));
    }

    [Fact]
    public void LargestReadsBlobsAndMissingSides()
    {
        string[] names = ["r:a", "r^:a"];

        Assert.Equal((long?)2048, DiffSizeCheck.Largest(names, "blob 12\nblob 2048\n"));
        Assert.Equal((long?)12, DiffSizeCheck.Largest(names, "blob 12\nr^:a missing\n"));
        Assert.Equal((long?)0, DiffSizeCheck.Largest(names, "r:a missing\nr^:a missing\n"));
    }

    [Fact]
    public void AnythingButAFileOrAMatchingAnswerIsUnknown()
    {
        string[] names = ["r:a", "r^:a"];

        Assert.Null(DiffSizeCheck.Largest(names, "tree 99\nblob 1\n"));
        Assert.Null(DiffSizeCheck.Largest(names, "blob 1\ncommit 240\n"));
        Assert.Null(DiffSizeCheck.Largest(names, "blob 1\n"));
        Assert.Null(DiffSizeCheck.Largest(names, "blob 1\nblob 2\nblob 3\n"));
        Assert.Null(DiffSizeCheck.Largest(names, "blob 1\nr^:a ambiguous\n"));
        Assert.Null(DiffSizeCheck.Largest(names, "blob 1\nblob -5\n"));
        Assert.Null(DiffSizeCheck.Largest(names, "blob 1\nother:name missing\n"));

        // A file renamed into a folder of the same name: the old path is a tree on the new side.
        var rename = DiffSizeCheck.Objects(Head, Parent, "bin/run", "bin");
        Assert.Null(DiffSizeCheck.Largest(rename, $"blob 10\ntree 64\n{Parent}:bin/run missing\nblob 20\n"));
    }

    [Fact]
    public void ANameWithALineBreakHasNoInput()
    {
        Assert.Null(DiffSizeCheck.Input(["r:a\nb"]));
        Assert.Null(DiffSizeCheck.Input(["r:a\rb"]));
        Assert.Equal("r:a\nr^:a\n"u8.ToArray(), DiffSizeCheck.Input(["r:a", "r^:a"]));
    }
}
