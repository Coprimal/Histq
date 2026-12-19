// The conflict editor's region edit (RegionEdit, Windows fallback C) and Output's rows (ConflictOutputRows): the box
// opens with a region's lines, hidden characters shown as U+FFFD; Apply writes the lines the user did not change back
// byte for byte (hidden characters and their own line breaks), wherever they sit between changed lines; a changed line
// gets the file's line break, the last line the region's final break (a file without a final newline gains none); an
// unchanged box is no change, an empty box an empty region (a region of one empty line opens as an empty box, so it is
// no change there). A changed block of k lines that replaced k lines keeps the hidden characters of each pair at its unchanged start and end.
// The rows follow ticks, unticks, tick-alls, region edits and undo steps line for line (fixed seed). No Mac test: the
// Mac Output is a text view with no such mapping.
namespace Histq.Core.Tests;

public sealed class RegionEditTests
{
    private const char Stand = '\uFFFD';

    /// <summary>A file of <paramref name="before"/>, one conflict, <paramref name="after"/>, whose conflict region was
    /// edited to <paramref name="region"/> (verbatim, its breaks included); the region's index.</summary>
    private static (ThreeWayMerge Merge, int Region) Edited(string region, string nl = "\n", bool final = true)
    {
        string end = "end" + (final ? nl : "");
        var merge = new ThreeWayMerge(
            ["start" + nl, "base" + nl, end], ["start" + nl, "ours" + nl, end], ["start" + nl, "theirs" + nl, end]);
        int index = merge.ConflictRegions[0];
        merge.SetManualText(region, index);
        Assert.Equal(region, RegionText(merge, index));
        return (merge, index);
    }

    private static string RegionText(ThreeWayMerge merge, int region)
    {
        LineRange range = merge.Regions[region].Output;
        return string.Concat(merge.OutputLines.Skip(range.Start).Take(range.Count));
    }

    [Fact]
    public void UntouchedMiddleLineKeepsItsHiddenCharactersWhileTheLinesAroundItChange()
    {
        var (merge, region) = Edited("one\ntwo\nth\fr\u200Fee\u2028x\nfour\nfive\n");
        RegionEditText opened = RegionEdit.Open(merge, region);
        Assert.Equal($"one\rtwo\rth{Stand}r{Stand}ee{Stand}x\rfour\rfive", opened.Text);

        string? text = RegionEdit.Applied(opened, $"ONE\rtwo\rth{Stand}r{Stand}ee{Stand}x\rfour\rFIVE");

        Assert.Equal("ONE\ntwo\nth\fr\u200Fee\u2028x\nfour\nFIVE\n", text);
    }

    [Fact]
    public void ABlockOfKLinesReplacedByKLinesKeepsEachLinesHiddenTailCharacters()
    {
        var (merge, region) = Edited("one\nab\u2028\ncd\u200F\nfive\n");
        RegionEditText opened = RegionEdit.Open(merge, region);

        string? text = RegionEdit.Applied(opened, $"one\rXb{Stand}\rYd{Stand}\rfive");

        Assert.Equal("one\nXb\u2028\nYd\u200F\nfive\n", text);
    }

    [Fact]
    public void UntouchedLinesKeepTheirOwnBreaksAndChangedLinesGetTheFilesBreak()
    {
        // A CRLF file (most of A's and B's lines end with CRLF) whose region mixes LF, CRLF and a lone CR in a line.
        var (merge, region) = Edited("a\r\nb\nc\rd\r\ne\n", "\r\n");
        Assert.Equal("\r\n", merge.LineBreak);
        RegionEditText opened = RegionEdit.Open(merge, region);
        Assert.Equal($"a\rb\rc{Stand}d\re", opened.Text);

        string? text = RegionEdit.Applied(opened, $"A\rb\rnew\rc{Stand}d\rE");

        // b keeps LF and c-d its CR and CRLF; A, new and E are typed: CRLF (E is the last line: the region's final
        // break, LF, as the last line had).
        Assert.Equal("A\r\nb\nnew\r\nc\rd\r\nE\n", text);
    }

    [Fact]
    public void ARegionAtTheEndOfAFileWithoutAFinalNewlineGainsNone()
    {
        var lastMerge = new ThreeWayMerge(["a\n", "b"], ["a\n", "bA"], ["a\n", "bB"]);
        int last = lastMerge.ConflictRegions[0];
        lastMerge.SetManualText("x\ny", last);
        RegionEditText opened = RegionEdit.Open(lastMerge, last);
        Assert.Equal("", opened.FinalBreak);

        Assert.Equal("x\ny\nz", RegionEdit.Applied(opened, "x\ry\rz"));
        // The last line deleted: the line before it, matched, ends the file without its break.
        Assert.Equal("x", RegionEdit.Applied(opened, "x"));
        Assert.Equal("q\nx", RegionEdit.Applied(opened, "q\rx"));
    }

    [Fact]
    public void AnEmptyRegionOpensEmptyAndTakesTheRegionsFinalBreak()
    {
        var (merge, region) = Edited("", "\r\n");
        Assert.True(merge.Regions[region].Output.IsEmpty);
        RegionEditText opened = RegionEdit.Open(merge, region);

        Assert.Equal("", opened.Text);
        Assert.Equal("\r\n", opened.FinalBreak);
        Assert.Null(RegionEdit.Applied(opened, ""));
        Assert.Equal("q\r\nr\r\n", RegionEdit.Applied(opened, "q\nr"));
    }

    [Fact]
    public void AnUnchangedBoxIsNoChangeInAnyBreakForm()
    {
        var (merge, region) = Edited("a\nb\nc\n");
        RegionEditText opened = RegionEdit.Open(merge, region);

        Assert.Null(RegionEdit.Applied(opened, "a\rb\rc"));
        Assert.Null(RegionEdit.Applied(opened, "a\r\nb\r\nc"));
        Assert.Null(RegionEdit.Applied(opened, "a\nb\nc"));
    }

    [Fact]
    public void AClearedBoxEmptiesTheRegion()
    {
        var (merge, region) = Edited("a\nb\n");
        RegionEditText opened = RegionEdit.Open(merge, region);

        string? text = RegionEdit.Applied(opened, "");

        Assert.Equal("", text);
        merge.SetManualText(text, region);
        Assert.True(merge.Regions[region].Output.IsEmpty);
        Assert.Equal("start\nend\n", merge.OutputText);
    }

    [Fact]
    public void ARegionOfOneEmptyLineOpensAsAnEmptyBoxSoClearingItIsNoChange()
    {
        var (merge, region) = Edited("\n");
        RegionEditText opened = RegionEdit.Open(merge, region);

        // One line shown, but the box's text is the same as an empty region's: the box cannot tell them apart.
        Assert.Single(opened.Shown);
        Assert.Equal("", opened.Text);
        Assert.Null(RegionEdit.Applied(opened, ""));
        Assert.Equal("\nx\n", RegionEdit.Applied(opened, "\rx"));
    }

    [Fact]
    public void AChangedLineThatReplacedOneLineKeepsHiddenCharactersAtItsUnchangedStartAndEnd()
    {
        var (merge, region) = Edited("keep\na\fb = 1 \u202Eend\nkeep2\n");
        RegionEditText opened = RegionEdit.Open(merge, region);

        // The middle changed (1 -> 22); its start and end are as shown, so their U+FFFD are the hidden characters.
        Assert.Equal("keep\na\fb = 22 \u202Eend\nkeep2\n",
            RegionEdit.Applied(opened, $"keep\ra{Stand}b = 22 {Stand}end\rkeep2"));
        // A U+FFFD typed in the changed part stays one.
        Assert.Equal($"keep\na\fb = {Stand} \u202Eend\nkeep2\n",
            RegionEdit.Applied(opened, $"keep\ra{Stand}b = {Stand} {Stand}end\rkeep2"));
        // Two lines in place of one: not paired, typed as shown.
        Assert.Equal($"keep\na{Stand}b\nx\nkeep2\n", RegionEdit.Applied(opened, $"keep\ra{Stand}b\rx\rkeep2"));
    }

    [Fact]
    public void LinesMovedAroundAChangeStillMatchTheirOwnText()
    {
        var (merge, region) = Edited("p\u0001\nq\r\nr\ns\n");
        RegionEditText opened = RegionEdit.Open(merge, region);

        // q deleted, a line typed before p, s kept: p and r keep their own text and breaks, s its own too.
        Assert.Equal($"new\np\u0001\nr\ns\n", RegionEdit.Applied(opened, $"new\rp{Stand}\rr\rs"));
    }

    [Theory]
    [InlineData(40, 0.2, 3)]
    [InlineData(1_500, 0.6, 5)]
    public void KeptLinesStayByteExactAcrossInsertsAndDeletes(int count, double churn, int seed)
    {
        // Unique lines with hidden characters and mixed breaks; the box deletes some and inserts new ones.
        var random = new Random(seed);
        var region = new List<string>();
        for (int i = 0; i < count; i++)
            region.Add($"l{i}" + (i % 3 == 0 ? "\f" : i % 3 == 1 ? "\u200F" : "") + (i % 4 == 0 ? "\r\n" : "\n"));
        var (merge, index) = Edited(string.Concat(region));
        RegionEditText opened = RegionEdit.Open(merge, index);
        for (int round = 0; round < 20; round++)
        {
            var box = new List<string>();
            var expected = new List<(string Content, string? Break)>();
            for (int i = 0; i < count; i++)
            {
                if (random.NextDouble() < churn / 2)
                {
                    box.Add($"new{round}_{i}");
                    expected.Add(($"new{round}_{i}", null));
                }

                if (random.NextDouble() >= churn / 2)
                {
                    string model = opened.Model[i];
                    int content = model.Length - RegionEdit.TerminatorLength(model);
                    box.Add(opened.Shown[i]);
                    expected.Add((model[..content], model[content..]));
                }
            }

            if (box.Count == 0)
                continue;
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < expected.Count; i++)
            {
                var (content, own) = expected[i];
                text.Append(content);
                if (i < expected.Count - 1)
                    text.Append(string.IsNullOrEmpty(own) ? opened.LineBreak : own);
                else
                    text.Append(own is null || opened.FinalBreak.Length == 0 ? opened.FinalBreak : own);
            }

            string boxText = string.Join('\r', box);
            string? applied = RegionEdit.Applied(opened, boxText);
            Assert.Equal(boxText == opened.Text ? null : text.ToString(), applied);
        }
    }

    [Fact]
    public void ManyMovedLinesStillKeepALongestRunByteExact()
    {
        // 1,500 unique lines, the halves swapped: too many changes for Myers' walk under the cap, so the table matches
        // one half (750 lines) byte for byte; the other half is the box's text.
        var region = new List<string>();
        for (int i = 0; i < 1_500; i++)
            region.Add($"l{i}\f" + (i % 2 == 0 ? "\r\n" : "\n"));
        var (merge, index) = Edited(string.Concat(region));
        RegionEditText opened = RegionEdit.Open(merge, index);
        var box = opened.Shown.Skip(750).Concat(opened.Shown.Take(750)).ToList();

        string applied = RegionEdit.Applied(opened, string.Join('\r', box))!;

        merge.SetManualText(applied, index);
        LineRange range = merge.Regions[index].Output;
        Assert.Equal(1_500, range.Count);
        int exact = 0;
        for (int i = 0; i < box.Count; i++)
        {
            string line = merge.OutputLines[range.Start + i];
            Assert.Equal(box[i], RegionEdit.BoxLine(line.AsSpan(0, line.Length - RegionEdit.TerminatorLength(line))));
            if (region.Contains(line))
                exact++;
        }

        Assert.Equal(750, exact);
    }

    [Fact]
    public void RowsFollowTicksEditsAndUndoStepsLineForLine()
    {
        var random = new Random(7);
        for (int round = 0; round < 12; round++)
        {
            string nl = round % 3 == 0 ? "\r\n" : "\n";
            var merge = RandomMerge(random, nl, finalBreak: round % 4 != 1);
            ThreeWayMerge shown = merge.Clone();
            var rows = ConflictOutputRows.Build(shown.OutputLines, TestContext.Current.CancellationToken);
            Assert.True(rows.Matches(shown.OutputLines));
            var history = new List<ThreeWayMerge> { shown };
            for (int step = 0; step < 80; step++)
            {
                ThreeWayMerge? next = NextMerge(random, shown, history, step);
                if (next is null)
                    continue;
                ConflictOutputSplice? splice = rows.Update(shown, next);

                Assert.True(rows.Matches(next.OutputLines), $"round {round} step {step} ({splice})");
                for (int i = 0; i < rows.Count; i++)
                {
                    Assert.Equal(ConflictOutputRows.PaintOf(next.OutputLines[i]).DisplayText,
                        rows[i].Paint.DisplayText);
                }

                if (splice is null)
                    Assert.True(next.ChangedRegions(shown) is { IsEmpty: true });
                shown = next;
                history.Add(next);
            }
        }
    }

    private static ThreeWayMerge RandomMerge(Random random, string nl, bool finalBreak)
    {
        var b = new List<string>();
        var a = new List<string>();
        var c = new List<string>();
        for (int k = 0; k < 20; k++)
        {
            for (int i = random.Next(0, 4); i > 0; i--)
            {
                string line = $"c{k}_{i}{nl}";
                b.Add(line);
                a.Add(line);
                c.Add(line);
            }

            int kind = random.Next(4), baseLines = random.Next(0, 3);
            for (int i = 0; i < baseLines; i++)
                b.Add($"b{k}_{i}{nl}");
            if (kind == 0)
            {
                for (int i = 0; i < baseLines; i++)
                {
                    a.Add($"b{k}_{i}{nl}");
                    c.Add($"b{k}_{i}{nl}");
                }
            }
            else
            {
                for (int i = random.Next(0, 4); i > 0; i--)
                    a.Add($"A{k}_{i}\u0007{nl}");
                for (int i = kind == 1 ? 0 : random.Next(0, 4); i > 0; i--)
                    c.Add($"B{k}_{i}{nl}");
                if (kind == 1)
                {
                    for (int i = 0; i < baseLines; i++)
                        c.Add($"b{k}_{i}{nl}");
                }
            }
        }

        string tail = "end" + (finalBreak ? nl : "");
        b.Add(tail);
        a.Add(tail);
        c.Add(tail);
        return new ThreeWayMerge(b, a, c);
    }

    /// <summary>A tick, an untick, a tick-all, some lines of a side, a region edit through the box's mapping, or an
    /// earlier merge (an undo step); null for a box applied unchanged.</summary>
    private static ThreeWayMerge? NextMerge(Random random, ThreeWayMerge shown, List<ThreeWayMerge> history, int step)
    {
        int choice = random.Next(10);
        if (choice == 9 && history.Count > 1)
            return history[random.Next(history.Count)];
        ThreeWayMerge next = shown.Clone();
        ThreeWayMerge.Side side = random.Next(2) == 0 ? ThreeWayMerge.Side.A : ThreeWayMerge.Side.B;
        if (choice <= 3 && next.ConflictCount > 0)
        {
            next.SetTicked(random.Next(2) == 0, side, random.Next(next.ConflictCount));
        }
        else if (choice == 4)
        {
            next.SetTickedAll(random.Next(2) == 0, side);
        }
        else if (choice == 5 && next.ConflictCount > 0)
        {
            MergeRegion conflict = next.Regions[next.ConflictRegions[random.Next(next.ConflictCount)]];
            next.SetTicked(random.Next(3) != 0, ThreeWayMerge.Side.A,
                conflict.A.Indices.Where(_ => random.Next(2) == 0).ToList());
        }
        else
        {
            int region = random.Next(next.Regions.Count);
            RegionEditText opened = RegionEdit.Open(next, region);
            string box = random.Next(5) switch
            {
                0 => "",
                1 => opened.Text + "\rtyped" + step,
                2 => "only" + step,
                3 => "x" + step + "\r" + opened.Text,
                _ => opened.Text,
            };
            if (RegionEdit.Applied(opened, box) is not { } text)
            {
                Assert.Equal(opened.Text, box);
                return null;
            }

            next.SetManualText(text, region);
            // The region holds what the box mapped (the render adds a break only before a following line).
            string got = RegionText(next, region);
            Assert.True(got == text || got == text + opened.LineBreak, $"{got} vs {text}");
        }

        return next;
    }
}
