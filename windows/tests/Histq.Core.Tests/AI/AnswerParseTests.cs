// Core feature tests for AnswerParse (moved from AIChatMessageView, M13 phase 9): an answer parsed as it grows, in
// chunks of any size, gives the pieces of a whole parse, and the text before a closed fence is final, so the pieces
// before it are the same at every later update.
namespace Histq.Core.Tests;

public sealed class AnswerParseTests
{
    private const string Answer =
        "## Plan\n\nFirst a paragraph\nthat continues.\n\n- one\n- two\n  - nested\n1. numbered\n\n"
        + "```swift\nlet a = 1\n\n## not a heading\n```\n"
        + "After the code:\n\n**Note:**\nText with `inline` code.\n```\nsecond\n```\n- last item\n```py\nopen fence";

    private static List<AnswerParse.Piece> Whole(string text) => new AnswerParse().Update(text);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(17)]
    [InlineData(64)]
    public void ParsingInChunksEqualsParsingTheWholeText(int chunk)
    {
        var parse = new AnswerParse();
        List<AnswerParse.Piece> pieces = [];
        for (int length = chunk; ; length += chunk)
        {
            string prefix = Answer[..Math.Min(length, Answer.Length)];
            pieces = parse.Update(prefix);
            Assert.Equal(Whole(prefix), pieces);
            if (length >= Answer.Length)
                break;
        }

        Assert.Equal(Whole(Answer), pieces);
    }

    [Fact]
    public void AClosedFenceAndWhatIsBeforeItNeverChangeAgain()
    {
        string head = "Intro line\n\n```js\nx\n```\n";
        var parse = new AnswerParse();
        List<AnswerParse.Piece> closed = parse.Update(head);
        Assert.Contains(closed, piece => piece.Code is { Open: false, Value: "x" });

        foreach (string tail in new[] { "A", "After\n", "After\n\n- item", "After\n\n- item\n```\nmore\n```\n" })
        {
            List<AnswerParse.Piece> pieces = parse.Update(head + tail);
            Assert.Equal(closed, pieces.Take(closed.Count));
            Assert.Equal(Whole(head + tail), pieces);
        }
    }

    [Fact]
    public void TextThatIsNotAnExtensionIsParsedWholeAfterReset()
    {
        var parse = new AnswerParse();
        parse.Update("```\na\n```\nold text");
        parse.Reset();
        Assert.Equal(Whole("fresh\n\n- item"), parse.Update("fresh\n\n- item"));
    }
}
