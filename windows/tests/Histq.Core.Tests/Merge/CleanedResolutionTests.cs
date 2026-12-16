// An AI resolution as Apply writes it into a conflict region (RegionEdit.CleanedResolution after
// AIPrompts.ResolutionText, Windows): a control character but a tab, a line or paragraph separator or a bidi formatting
// character the model invented becomes U+FFFD (it would reach the file and the panes as written); a line the region
// already has (base, A, B or Output) keeps its bytes, hidden characters included; the file's line breaks and its final
// break (none at the end of a file without one) are kept. No Mac test: the Mac writes the answer as it came.
namespace Histq.Core.Tests;

public sealed class CleanedResolutionTests
{
    /// <summary>A's side of the conflict: a line holding a bidi override (RLO), as a real file may.</summary>
    private const string Ours = "abc\u202Edef";

    /// <summary>
    /// <paramref name="answer"/> applied to the only conflict of a file of <paramref name="nl"/> breaks as Apply does:
    /// <c>ResolutionText</c> with the merge's line break and final break, the cleaning, then <c>SetManualText</c>; the
    /// region's Output text after it. The conflict is a middle line, or the last line of a file without a final break
    /// (<paramref name="atEnd"/>).
    /// </summary>
    private static string Applied(string answer, string nl, bool atEnd)
    {
        string[] File(string side) => atEnd ? ["start" + nl, side] : ["start" + nl, side + nl, "end" + nl];
        var merge = new ThreeWayMerge(File("base"), File(Ours), File("theirs"));
        int region = Assert.Single(merge.ConflictRegions);
        Assert.Equal(nl, merge.LineBreak);
        string text = AIPrompts.ResolutionText(answer, merge.LineBreak, merge.NeedsFinalBreak(region));
        merge.SetManualText(RegionEdit.CleanedResolution(text, merge, region), region);
        LineRange range = merge.Regions[region].Output;
        return string.Concat(merge.OutputLines.Skip(range.Start).Take(range.Count));
    }

    /// <summary>Case name, answer, the file's line break, the conflict at the end of a file without a final break,
    /// the region's text.</summary>
    public static TheoryData<string, string, string, bool, string> Cases => new()
    {
        { "invented RLO", "x\u202Ey\n", "\n", false, "x\uFFFDy\n" },
        { "invented ESC", "a\u001Bb\n", "\n", false, "a\uFFFDb\n" },
        { "lone CR mid-line", "a\rb\n", "\n", false, "a\uFFFDb\n" },
        { "lone CR mid-line, CRLF file", "a\rb\r\n", "\r\n", false, "a\uFFFDb\r\n" },
        { "line separator", "a\u2028b\n", "\n", false, "a\uFFFDb\n" },
        { "tab kept", "a\tb\n", "\n", false, "a\tb\n" },
        { "A's bidi line kept", Ours + "\n", "\n", false, Ours + "\n" },
        { "A's bidi line kept, CRLF file", Ours + "\r\n", "\r\n", false, Ours + "\r\n" },
        { "A's bidi line plus one character", Ours + "x\n", "\n", false, "abc\uFFFDdefx\n" },
        { "CRLF kept in a CRLF file", "one\r\ntwo\r\n", "\r\n", false, "one\r\ntwo\r\n" },
        { "LF answer in a CRLF file", "one\ntwo\n", "\r\n", false, "one\r\ntwo\r\n" },
        { "end of file without final newline", "merged\nlines\n", "\n", true, "merged\nlines" },
        { "end of file without final newline, CRLF", "merged\r\nlines\r\n", "\r\n", true, "merged\r\nlines" },
        { "empty answer", "", "\n", false, "" },
        { "empty answer at the end", "", "\n", true, "" },
        { "blank-line answer", "\n", "\n", false, "\n" },
        { "blank-line answer, CRLF file", "\r\n", "\r\n", false, "\r\n" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void AppliedTextIsCleanedButKnownLinesAndBreaksAreKept(
        string name, string answer, string nl, bool atEnd, string expected)
    {
        Assert.NotEmpty(name);
        Assert.Equal(expected, Applied(answer, nl, atEnd));
    }
}
