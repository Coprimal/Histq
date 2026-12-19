// CoAuthors: the `Co-authored-by` trailers of a message's last paragraph, once each, without the author. The fixture's
// paragraph and key rules match `git log --format='%(trailers:key=Co-authored-by,valueonly)'` on the same message.
// Ported from CoAuthorsTests.swift at ee39bcc.
namespace Histq.Core.Tests;

public sealed class CoAuthorsTests
{
    // Reads the last paragraph's co-authors, case-insensitive key, once each, without the author.
    [Fact]
    public void LastParagraph()
    {
        const string Body =
            "Fix the thing.\n"
            + "\n"
            + "Co-authored-by: Early <early@example.com>\n"
            + "is not a trailer: not the last paragraph.\n"
            + "\n"
            + "Signed-off-by: Ann <ann@example.com>\n"
            + "Co-Authored-By: Claude <noreply@anthropic.com>\r\n"
            + "co-authored-by: Cursor Agent <cursoragent@cursor.com>\n"
            + "Co-authored-by: Ann <ANN@example.com>\n"
            + "Co-authored-by: Claude <NoReply@anthropic.com>\n"
            + "Co-authored-by: no email\n"
            + "Co-authored-by: Octo Cat <1+octocat@users.noreply.github.com>\n";

        Assert.Equal(
            [
                new CoAuthor("Claude", "noreply@anthropic.com"),
                new CoAuthor("Cursor Agent", "cursoragent@cursor.com"),
                new CoAuthor("Octo Cat", "1+octocat@users.noreply.github.com"),
            ],
            CoAuthors.Parse(Body, "ann@example.com"));
    }

    // No trailers, an empty body, a nameless co-author.
    [Fact]
    public void Edges()
    {
        Assert.Empty(CoAuthors.Parse("", "a@b"));
        Assert.Empty(CoAuthors.Parse("Just text.\n\nMore text.", "a@b"));
        Assert.Equal([new CoAuthor("x@y", "x@y")], CoAuthors.Parse("Co-authored-by: <x@y>", "a@b"));
    }

    // Security: a hostile message reads at most MaxTrailerLines trailer lines and skips a line over the length cap.
    [Fact]
    public void TrailerCaps()
    {
        var many = string.Join("\n", Enumerable.Range(0, 300).Select(i => $"Co-authored-by: P{i} <p{i}@example.com>"));
        Assert.Equal(CoAuthors.MaxTrailerLines, CoAuthors.Parse("Subject\n\n" + many, "a@b").Count);
        var long1 = "Co-authored-by: " + new string('x', CoAuthors.MaxTrailerLineLength) + " <long@example.com>";
        Assert.Equal([new CoAuthor("Ok", "ok@example.com")], CoAuthors.Parse(long1 + "\nCo-authored-by: Ok <ok@example.com>", "a@b"));
    }
}
