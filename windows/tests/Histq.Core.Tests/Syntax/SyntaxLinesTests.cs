// SyntaxLines: a rescan from the edited line, stopped where the state meets the last scan's, gives the same runs and
// line table as a full scan of the edited text, for edits that open or close a block comment or a string (a one-line
// one and a multi-line one). Ported from SyntaxLinesTests.swift at 52c12c9.
namespace Histq.Core.Tests;

public sealed class SyntaxLinesTests
{
    // Incremental rescans equal a full scan after comment and string edits.
    [Fact]
    public void IncrementalEqualsFull()
    {
        var swift = LanguageTable.LanguageForPath("a.swift");
        var c = LanguageTable.LanguageForPath("a.c");
        Assert.NotNull(swift);
        Assert.NotNull(c);
        var item = "";
        // Longer than the window behind an edit after which Rescan cuts the text.
        for (var i = 0; i < 400; i++)
        {
            item += $"struct Item{i} {{\n    let name = \"item-{i}\" // its name\n    /* a block comment\n"
                + $"       over two lines */\n    func total() -> Int {{ {i} * 2 }}\n}}\r\n\n";
        }

        // (where, deleted length, inserted text) edits, each group followed by a rescan; some pairs land before one
        // scan. Spot.Before(text): at the first occurrence of text, so the string edits land in code, not in a comment.
        (Spot Spot, int Deleted, string Inserted)[][] edits =
        [
            [(Spot.At(0), 0, "/*")], // opens a comment that nests over the whole text
            [(Spot.At(3), 0, "*/\n")], // closes it, with a line break
            [(Spot.At(200), 0, "\"")], // a quote typed inside a block comment
            [(Spot.At(200), 1, "")], // and removed
            [(Spot.At(400), 0, "/*")], // a comment closed by the next `*/` a few lines down
            [(Spot.At(500), 0, "\"\"\"\n"), (Spot.At(40), 0, "x")], // quotes in a comment, and a second edit before the scan
            [(Spot.At(30), 1, "")], // a deleted line break (or other unit) near the top
            [(Spot.At(0), 0, "let a = 1\n")], // an insert ending in a line break
            [(Spot.Before("func total"), 0, "\"")], // opens a string in code
            [(Spot.Before("func total"), 0, "x")], // types inside it
            [(Spot.Before("\"xfunc total"), 2, "")], // and removes it
            // Item 1 is still code in both languages (Swift comments nest: the `/*` at 400 runs to the end there).
            [(Spot.Before("func total() -> Int { 1 *"), 0, "\"\"\"\n")], // opens a multi-line string (Swift)
            [(Spot.Before("struct Item2 "), 0, "y")], // types inside it
            [(Spot.Before("    let name = \"item-2\""), 0, "\"\"\"\n")], // and closes it
            [(Spot.Before("struct Item399 "), 0, "z")], // near the end, where nothing is left to cut
        ];
        // The token kind the full scan gives at the first occurrence of a text (plus an offset) after a step: the string
        // edits did open (or close) a string.
        var expected = new Dictionary<int, (string Needle, int Offset, TokenKind Kind)>
        {
            [8] = ("\"func total", 0, TokenKind.String),
            [9] = ("xfunc total", 0, TokenKind.String),
            [11] = ("\"\"\"\nfunc total() -> Int { 1 *", 0, TokenKind.String),
            [13] = ("item-2\" // its name", 8, TokenKind.Comment),
        };
        var earlyStops = 0;
        foreach (var language in new[] { swift, c })
        {
            var text = item;
            var first = SyntaxLineScan.Scan(text, language, TestContext.Current.CancellationToken);
            Assert.NotNull(first);
            var lines = first.Lines;
            var runs = first.Runs;
            for (var step = 0; step < edits.Length; step++)
            {
                SyntaxChange? change = null;
                foreach (var (spot, deleted, inserted) in edits[step])
                {
                    var location = Math.Min(spot.Location(text), text.Length);
                    change = SyntaxChange.Adding(change, location, deleted, inserted.Length, text.Length);
                    text = text.Remove(location, deleted).Insert(location, inserted);
                }

                var full = SyntaxLineScan.Scan(text, language, TestContext.Current.CancellationToken);
                Assert.NotNull(full);
                if (expected.TryGetValue(step, out var check))
                {
                    var found = text.IndexOf(check.Needle, StringComparison.Ordinal);
                    Assert.True(found >= 0, $"step {step}: no {check.Needle} in the text");
                    var location = found + check.Offset;
                    var run = full.Runs.First(r => r.Location <= location && location < r.End);
                    Assert.True(run.Kind == check.Kind, $"step {step} kind at {check.Needle}: {run.Kind}");
                }

                Assert.NotNull(change);
                foreach (var maxRuns in new[] { int.MaxValue, 4 })
                {
                    var rescan = SyntaxLineScan.Rescan(
                        text, language, change.Value, lines, maxRuns, TestContext.Current.CancellationToken);
                    Assert.NotNull(rescan);
                    var delta = text.Length - lines.Length;
                    var spliced = Splice(runs, rescan, delta);
                    Assert.True(spliced.SequenceEqual(full.Runs), $"step {step} maxRuns {maxRuns} runs");
                    Assert.True(
                        rescan.Lines.Starts.SequenceEqual(full.Lines.Starts)
                        && rescan.Lines.States.SequenceEqual(full.Lines.States)
                        && rescan.Lines.Length == full.Lines.Length,
                        $"step {step} maxRuns {maxRuns} lines");
                    if (maxRuns == 4)
                    {
                        Assert.True(rescan.ReachesEnd || rescan.Runs.Count <= 4);
                    }

                    if (!rescan.ReachesEnd)
                    {
                        earlyStops++;
                    }
                }

                lines = full.Lines;
                runs = full.Runs;
            }
        }

        // The string and the short comment edits stop where the state meets the last scan's.
        Assert.True(earlyStops >= 4, $"early stops: {earlyStops}");
    }

    /// <summary>Where an edit lands: a UTF-16 offset, or the first occurrence of a text.</summary>
    private sealed record Spot(int Offset, string? Needle)
    {
        public static Spot At(int offset) => new(offset, null);

        public static Spot Before(string needle) => new(0, needle);

        public int Location(string text)
        {
            if (Needle is null)
            {
                return Offset;
            }

            var index = text.IndexOf(Needle, StringComparison.Ordinal);
            Assert.True(index >= 0, $"no {Needle} in the text");
            return index;
        }
    }

    /// <summary>The old runs before the rescan's start and after its end (moved by delta), with its runs between, merged.</summary>
    private static List<SyntaxRun> Splice(IReadOnlyList<SyntaxRun> old, SyntaxRescan rescan, int delta)
    {
        var pieces = new List<SyntaxRun>();
        foreach (var run in old.Where(run => run.Location < rescan.From))
        {
            pieces.Add(new SyntaxRun(run.Location, Math.Min(run.End, rescan.From) - run.Location, run.Kind));
        }

        pieces.AddRange(rescan.Runs);
        foreach (var run in old.Where(run => run.End - (rescan.To - delta) > 0 && !rescan.ReachesEnd))
        {
            var start = Math.Max(run.Location, rescan.To - delta);
            pieces.Add(new SyntaxRun(start + delta, run.End - start, run.Kind));
        }

        var merged = new List<SyntaxRun>();
        foreach (var run in pieces.Where(run => run.Length > 0))
        {
            if (merged.Count > 0 && merged[^1] is var last && last.Kind == run.Kind && last.End == run.Location)
            {
                merged[^1] = last with { Length = last.Length + run.Length };
            }
            else
            {
                merged.Add(run);
            }
        }

        return merged;
    }
}
