// Key and security table for AIChatText (ported from AIChatMessageView.swift's `AIChatSegment.split` and
// AIResultSheet.swift's `markdown` at ee39bcc): the parts the chat's message view draws (fenced code open and closed,
// an unclosed fence while streaming) and the inline spans, where a model's link keeps its text and never its target.
namespace Histq.Core.Tests;

public sealed class AIChatTextTests
{
    /// <summary>Segments written as <c>T:text</c> and <c>C(lang):code</c> (<c>O(lang)</c> while the fence is open),
    /// joined by <c>|</c>.</summary>
    [Theory]
    [InlineData("Intro\n```swift\nlet a = 1\n```\nAfter", "T:Intro|C(swift):let a = 1|T:After")]
    [InlineData("Look:\n```\npartial line", "T:Look:|O():partial line")]
    [InlineData("```js extra words\nx\n  y\n  ```", "C(js):x\n  y")]
    [InlineData("a\r\n```\r\nb\r\n```", "T:a|C():b")]
    [InlineData("  \n\n", "")]
    public void SplitsTextAndFencedCode(string markdown, string expected) =>
        Assert.Equal(expected, string.Join('|', AIChatText.Split(markdown).Select(segment => segment switch
        {
            AIChatSegment.Text text => "T:" + text.Value,
            AIChatSegment.Code code => $"{(code.Open ? "O" : "C")}({code.Language}):{code.Value}",
            _ => "?",
        })));

    /// <summary>Spans written with <c>&lt;b&gt;</c>, <c>&lt;i&gt;</c> and <c>&lt;c&gt;</c> tags (combined:
    /// <c>&lt;bi&gt;</c>); plain text is bare.</summary>
    [Theory]
    [InlineData("**bold** and *italic* and `code`", "<b>bold</b> and <i>italic</i> and <c>code</c>")]
    [InlineData("__bold__ _italic_ ***both***", "<b>bold</b> <i>italic</i> <bi>both</bi>")]
    [InlineData("line one\n  line two  \n", "line one\n  line two  \n")]
    [InlineData("see [the docs](https://evil.example/x \"t\") now", "see the docs now")]
    [InlineData("**[bold link](https://evil.example)**", "<b>bold link</b>")]
    [InlineData("![alt text](https://evil.example/i.png)", "alt text")]
    [InlineData("<https://example.com/a> and <me@example.com>", "https://example.com/a and me@example.com")]
    [InlineData("snake_case_name and 2 * 3 * 4", "snake_case_name and 2 * 3 * 4")]
    [InlineData("\\*not italic\\* and `a*b*`", "*not italic* and <c>a*b*</c>")]
    [InlineData("`` a ` b `` and `open", "<c>a ` b</c> and `open")]
    [InlineData("[not a link] (x) and [x]", "[not a link] (x) and [x]")]
    [InlineData("x *a *a** and **b*", "x <i>a a</i> and *<i>b</i>")]
    public void SpansKeepTextAndDropLinkTargets(string text, string expected)
    {
        var spans = AIChatText.Spans(text);
        Assert.Equal(expected, string.Concat(spans.Select(span => span.Style == AIChatSpanStyle.Plain
            ? span.Text
            : $"<{Tag(span.Style)}>{span.Text}</{Tag(span.Style)}>")));
        Assert.DoesNotContain(spans, span => span.Text.Contains("evil.example", StringComparison.Ordinal));
    }

    private static string Tag(AIChatSpanStyle style) =>
        (style.HasFlag(AIChatSpanStyle.Bold) ? "b" : "") + (style.HasFlag(AIChatSpanStyle.Italic) ? "i" : "")
        + (style.HasFlag(AIChatSpanStyle.Code) ? "c" : "");
}
