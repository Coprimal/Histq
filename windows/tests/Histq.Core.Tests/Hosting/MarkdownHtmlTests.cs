// Security tests for the Markdown to HTML renderer: raw HTML, code and text come out escaped, a link keeps its anchor
// only for http, https or mailto (whatever the case, entities or control characters in the scheme), an image only for
// https, every attribute value is escaped, a code block's class only takes a plain language name, and a document nested
// deeper than the limit shows as its escaped source; then mentions, root-relative links and suggested changes.
// Ported from MarkdownHTMLTests.swift at 76522de: its 23 rows first, each asserting what the Mac asserts. Then Windows
// rows: more unsafe links and raw tags, the per-char escape (phase 4's carry-in), very deep nesting, and GFM's rules that
// Markdig, the parser before the Rust core's, did not follow. histq-core's tests/markdown.rs has all of them too.
namespace Histq.Core.Tests;

public sealed class MarkdownHtmlTests
{
    [Fact]
    public void RawHtmlBlockIsEscapedText()
    {
        var html = MarkdownHtml.Html("<script>alert(1)</script>\n");
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void InlineHtmlIsEscapedText()
    {
        var html = MarkdownHtml.Html("Hi <script>alert(1)</script> <img src=x onerror=alert(1)>");
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EscapedEntitiesStayEscaped()
    {
        var html = MarkdownHtml.Html("&lt;script&gt;alert(1)&lt;/script&gt;");
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[x](javascript:alert(1))")]
    [InlineData("[x]( JaVaScRiPt:alert(1))")]
    [InlineData("[x](data:text/html,<b>x</b>)")]
    [InlineData("[x](vbscript:msgbox(1))")]
    [InlineData("<javascript:alert(1)>")]
    [InlineData("[x](&#106;avascript:alert(1))")]
    [InlineData("[x](jav&#9;ascript:alert(1))")]
    [InlineData("[x](/relative/path)")]
    public void UnsafeLinkHasNoAnchor(string markdown)
    {
        var html = MarkdownHtml.Html(markdown);
        Assert.DoesNotContain("<a", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SafeLinksKeepTheirAnchor()
    {
        Assert.Contains("<a href=\"HTTPS://a.b/c\">x</a>", MarkdownHtml.Html("[x](HTTPS://a.b/c)"), StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://a.b/c\">", MarkdownHtml.Html("<https://a.b/c>"), StringComparison.Ordinal);
        Assert.Contains("<a href=\"mailto:a@b.c\">m</a>", MarkdownHtml.Html("[m](mailto:a@b.c)"), StringComparison.Ordinal);
    }

    [Fact]
    public void LinkAttributesAreEscaped()
    {
        var html = MarkdownHtml.Html("[x](https://a.b/?q=\"><script> \"t'\\\"\")");
        Assert.Contains("href=\"https://a.b/?q=&quot;&gt;&lt;script&gt;\"", html, StringComparison.Ordinal);
        Assert.Contains("title=\"t&#39;&quot;\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
    }

    [Fact]
    public void InsecureImageShowsItsAltText()
    {
        var html = MarkdownHtml.Html("![a <b>](http://insecure/x.png)");
        Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
        Assert.Contains("a &lt;b&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void HttpsImageHasEscapedAttributes()
    {
        var html = MarkdownHtml.Html("![a\"b](<https://ok/x.png?\"q> \"t<\")");
        Assert.Contains("<img src=\"https://ok/x.png?&quot;q\" alt=\"a&quot;b\" title=\"t&lt;\">", html, StringComparison.Ordinal);
    }

    [Fact]
    public void GfmTableRendersWithAlignment()
    {
        var html = MarkdownHtml.Html("| a | b |\n|:-:|--:|\n| <i>1</i> | 2 |\n");
        Assert.Contains("<table><thead><tr><th align=\"center\">a</th><th align=\"right\">b</th></tr></thead>", html, StringComparison.Ordinal);
        Assert.Contains(
            "<tbody><tr><td align=\"center\">&lt;i&gt;1&lt;/i&gt;</td><td align=\"right\">2</td></tr></tbody>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void CodeIsEscaped()
    {
        var html = MarkdownHtml.Html("```swift\nlet a = \"<b>\"\n```\n\nand `<b>&`");
        Assert.Contains("<pre><code class=\"language-swift\">let a = &quot;&lt;b&gt;&quot;\n</code></pre>", html, StringComparison.Ordinal);
        Assert.Contains("<code>&lt;b&gt;&amp;</code>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void UnsafeLanguageGetsNoClass()
    {
        var html = MarkdownHtml.Html("```js\" onload=\"x\nx\n```");
        Assert.Contains("<pre><code>x\n</code></pre>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("class=", html, StringComparison.Ordinal);
        Assert.DoesNotContain("onload=\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void BlocksAndInlines()
    {
        var html = MarkdownHtml.Html(
            "# T\n\n*e* **s** ~~d~~ \"q\" --x\n\n> q\n\n3. a\n4. b\n\n- [x] done\n- [ ] todo\n\n---\n");
        Assert.Contains("<h1>T</h1>", html, StringComparison.Ordinal);
        Assert.Contains("<p><em>e</em> <strong>s</strong> <del>d</del> &quot;q&quot; --x</p>", html, StringComparison.Ordinal);
        Assert.Contains("<blockquote><p>q</p>\n</blockquote>", html, StringComparison.Ordinal);
        Assert.Contains("<ol start=\"3\"><li>a</li>\n<li>b</li>\n</ol>", html, StringComparison.Ordinal);
        Assert.Contains("<li><input type=\"checkbox\" disabled checked> done</li>", html, StringComparison.Ordinal);
        Assert.Contains("<li><input type=\"checkbox\" disabled> todo</li>", html, StringComparison.Ordinal);
        Assert.Contains("<hr>", html, StringComparison.Ordinal);
    }

    /// <summary>Markdown nesting <paramref name="depth"/> levels of <paramref name="shape"/> (one to three nodes per
    /// level).</summary>
    private static string Nested(string shape, int depth) => shape switch
    {
        "quote" => Repeat("> ", depth) + "x",
        "em" => Repeat("*a ", depth) + "x" + Repeat(" a*", depth),
        "strong" => Repeat("**a ", depth) + "x" + Repeat(" a**", depth),
        "del" => Repeat("~~a ", depth) + "x" + Repeat(" a~~", depth),
        "img" => Repeat("![", depth) + "x" + Repeat("](https://u)", depth),
        "list" => string.Join("\n", Enumerable.Range(0, depth).Select(level => Repeat("  ", level) + "- a")),
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

    [Theory]
    [InlineData("quote")]
    [InlineData("em")]
    [InlineData("strong")]
    [InlineData("del")]
    [InlineData("img")]
    [InlineData("list")]
    public void DeepNestingFallsBackToEscapedSource(string shape)
    {
        var deep = MarkdownHtml.Html(Nested(shape, 120));
        Assert.StartsWith("<p class=\"plain\">", deep, StringComparison.Ordinal);
        foreach (var tag in new[] { "<blockquote", "<em", "<strong", "<del", "<img", "<ul" })
            Assert.DoesNotContain(tag, deep, StringComparison.Ordinal);
        var shallow = MarkdownHtml.Html(Nested(shape, 20));
        Assert.False(shallow.StartsWith("<p class=\"plain\">", StringComparison.Ordinal));
    }

    // GitLab's mentions (opt-in): each `@username` of the text links to the user's page; emails, code, links and other
    // hosts' bodies stay as they are.
    [Fact]
    public void MentionsLinkOnlyWhenAsked()
    {
        const string Root = "https://gitlab.com";
        Assert.Equal(
            "<p>assigned to <a class=\"mention\" href=\"https://gitlab.com/thi_coprimal\">@thi_coprimal</a></p>\n",
            MarkdownHtml.Html("assigned to @thi_coprimal", Root));
        Assert.Equal("<p>assigned to @thi_coprimal</p>\n", MarkdownHtml.Html("assigned to @thi_coprimal"));
    }

    [Fact]
    public void MentionDropsTrailingPunctuation()
    {
        var html = MarkdownHtml.Html("Thanks @a.b-c. And (@x)!", "https://gitlab.com");
        Assert.Contains("<a class=\"mention\" href=\"https://gitlab.com/a.b-c\">@a.b-c</a>. And", html, StringComparison.Ordinal);
        Assert.Contains("(<a class=\"mention\" href=\"https://gitlab.com/x\">@x</a>)!", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("mail a@b.com")]
    [InlineData("`@code`")]
    [InlineData("[@linked](https://example.com)")]
    [InlineData("a lone @ sign")]
    [InlineData("@@double")]
    [InlineData("ping @all")]
    [InlineData("@Here too")]
    public void NoMentionWhereThereIsNone(string markdown)
    {
        var html = MarkdownHtml.Html(markdown, "https://gitlab.com");
        Assert.DoesNotContain("class=\"mention\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void MentionRootAndNameAreEscaped()
    {
        var html = MarkdownHtml.Html("say @x", "https://h\"x");
        Assert.Equal("<p>say <a class=\"mention\" href=\"https://h&quot;x/x\">@x</a></p>\n", html);
    }

    // A root-relative link (GitLab's system notes) joins the host's origin and never names another host; `//host` and
    // relative paths stay text; without an origin nothing changes.
    [Theory]
    [InlineData("[x](/a/b?c=1)", "https://git.example.com/a/b?c=1")]
    [InlineData("[x](/\\evil.com)", "https://git.example.com/\\evil.com")]
    [InlineData("[x](/@evil.com/p)", "https://git.example.com/@evil.com/p")]
    [InlineData("[x](/%2F/evil)", "https://git.example.com/%2F/evil")]
    public void RootRelativeLinksJoinTheOrigin(string markdown, string href)
    {
        var html = MarkdownHtml.Html(markdown, null, origin: "https://git.example.com");
        Assert.Equal($"<p><a href=\"{href}\">x</a></p>\n", html);
    }

    [Fact]
    public void OtherRelativeLinksStayText()
    {
        const string Origin = "https://git.example.com";
        Assert.Equal("<p>x</p>\n", MarkdownHtml.Html("[x](//evil.com/p)", null, origin: Origin));
        Assert.Equal("<p>x</p>\n", MarkdownHtml.Html("[x](a/b)", null, origin: Origin));
        Assert.Equal("<p>x</p>\n", MarkdownHtml.Html("[x](/a/b)"));
    }

    // Suggested changes

    [Fact]
    public void SuggestionRendersAsAnEscapedDiff()
    {
        const string Markdown = "Use this:\n\n```suggestion:-1+0\nlet a = \"<b>\" & 1\n<script>x</script>\n```\n";
        var html = MarkdownHtml.Html(Markdown, null, suggestionsFrom: ["let a = <i>\nold\n"]);
        Assert.Equal(
            "<p>Use this:</p>\n<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change"
            + "</div><div class=\"del\">let a = &lt;i&gt;</div><div class=\"del\">old</div>"
            + "<div class=\"add\">let a = &quot;&lt;b&gt;&quot; &amp; 1</div>"
            + "<div class=\"add\">&lt;script&gt;x&lt;/script&gt;</div></div>\n",
            html);
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<i>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SuggestionWithoutOldLinesShowsNewOnesOnly()
    {
        var html = MarkdownHtml.Html("```suggestion\nnew\n\n```\n```suggestion:-0+2\nx\n```");
        Assert.Equal(
            "<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change</div>"
            + "<div class=\"add\">new</div><div class=\"add\"></div></div>\n"
            + "<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change</div>"
            + "<div class=\"add\">x</div></div>\n",
            html);
        Assert.DoesNotContain("class=\"del\"", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("suggestion:-1")]
    [InlineData("suggestion:+1-0")]
    [InlineData("suggestion:-a+0")]
    [InlineData("suggestion:-1+0\"onload=x")]
    [InlineData("suggestions")]
    [InlineData("suggestion:-12345+0")]
    [InlineData("suggestion:-١+0")]
    [InlineData("x suggestion")]
    public void OtherInfoStringsStayCode(string info)
    {
        var html = MarkdownHtml.Html($"```{info}\n<b>\n```");
        Assert.DoesNotContain("class=\"suggestion\"", html, StringComparison.Ordinal);
        Assert.Contains("<pre><code", html, StringComparison.Ordinal);
        Assert.Contains("&lt;b&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("onload=\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SuggestionsAreReadFromTheRawBody()
    {
        const string Body = "Two:\n\n```suggestion\na\nb\n```\n\n~~~suggestion:-2+1\n~~~\n\n```swift\nc\n```";
        var found = MarkdownHtml.Suggestions(Body);
        Assert.Equal([0, 2], found.Select(suggestion => suggestion.Above));
        Assert.Equal([0, 1], found.Select(suggestion => suggestion.Below));
        Assert.Equal(2, found.Count);
        Assert.Equal(["a", "b"], found[0].Lines);
        Assert.Empty(found[1].Lines);
        Assert.Equal("Two:\n\n\n\n```swift\nc\n```", MarkdownHtml.RemovingSuggestions(Body));
        Assert.Empty(MarkdownHtml.Suggestions("`suggestion` inline only"));
        Assert.Empty(MarkdownHtml.Suggestions(new string('>', 300) + " ```suggestion\nx\n```"));
    }

    // Windows rows: security

    // More destinations that must never become an anchor: a scheme that only case-folds to an allowed one (U+017F long
    // s, U+212A Kelvin sign), other schemes, a reference definition, an autolink with a refused scheme.
    [Theory]
    [InlineData("[x](http\u017F://a.b)")]
    [InlineData("[x](Ka://b)")]
    [InlineData("[x](file:///etc/passwd)")]
    [InlineData("[x](ftp://a.b)")]
    [InlineData("[x](blob:https://a.b/1)")]
    [InlineData("[x](unknown:thing)")]
    [InlineData("[x](\u0001javascript:alert(1))")]
    [InlineData("[x][y]\n\n[y]: javascript:alert(1)")]
    [InlineData("<vbscript:msgbox(1)>")]
    [InlineData("<data:text/html,x>")]
    public void MoreUnsafeLinksHaveNoAnchor(string markdown)
    {
        var html = MarkdownHtml.Html(markdown);
        Assert.DoesNotContain("<a", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=", html, StringComparison.Ordinal);
    }

    // An image keeps only an https source: data, javascript and http sources show the alt text.
    [Theory]
    [InlineData("![alt](data:image/png;base64,AAAA)")]
    [InlineData("![alt](javascript:alert(1))")]
    [InlineData("![alt](HTTP://a/b.png)")]
    public void UnsafeImageSourceShowsItsAltText(string markdown)
    {
        Assert.Equal("<p>alt</p>\n", MarkdownHtml.Html(markdown));
    }

    // Raw script, image-with-handler and iframe tags, as a block or inline, all come out as escaped text.
    [Theory]
    [InlineData("<script>alert(1)</script>")]
    [InlineData("<img src=x onerror=alert(1)>")]
    [InlineData("<iframe src=\"https://evil.example\"></iframe>")]
    [InlineData("<a href='javascript:alert(1)'>y</a>")]
    [InlineData("<svg onload=alert(1)>")]
    public void RawTagsAreEscapedAsBlockAndInline(string tag)
    {
        foreach (var markdown in new[] { tag + "\n", "text " + tag + " text" })
        {
            var html = MarkdownHtml.Html(markdown);
            Assert.DoesNotContain(tag, html, StringComparison.Ordinal);
            Assert.Contains(MarkdownHtml.Escape(tag), html, StringComparison.Ordinal);
            foreach (var live in new[] { "<script", "<img", "<iframe", "<a ", "<svg" })
                Assert.DoesNotContain(live, html, StringComparison.Ordinal);
        }
    }

    // A quote or a handler in a destination stays inside the quoted attribute value.
    [Fact]
    public void AttributeValuesAreQuotedAndEscaped()
    {
        Assert.Equal(
            "<p><a href=\"https://a.b/&quot;onmouseover=&quot;alert(1)\">x</a></p>\n",
            MarkdownHtml.Html("[x](https://a.b/\"onmouseover=\"alert(1))"));
        Assert.Equal(
            "<p><img src=\"https://a/b.png\" alt=\"x\" title=\"it&#39;s\"></p>\n",
            MarkdownHtml.Html("![x](https://a/b.png 'it\\'s')"));
    }

    // Phase 4's carry-in: a markup char sharing a grapheme with its neighbour is still escaped, every other char kept.
    [Theory]
    [InlineData("؀<img src=x>", "؀&lt;img src=x&gt;")]
    [InlineData("\"́", "&quot;́")]
    [InlineData("<́", "&lt;́")]
    [InlineData("\U0001F469‍\U0001F4BB&‍\U0001F469", "\U0001F469‍\U0001F4BB&amp;‍\U0001F469")]
    [InlineData("a&b<c>d\"e'f", "a&amp;b&lt;c&gt;d&quot;e&#39;f")]
    public void EscapeWorksPerChar(string text, string escaped)
    {
        Assert.Equal(escaped, MarkdownHtml.Escape(text));
    }

    [Fact]
    public void MarkupInsideAGraphemeIsEscapedInTheHtml()
    {
        Assert.Equal("<p>؀&lt;b&gt; &quot;́</p>\n", MarkdownHtml.Html("؀<b> \"́"));
    }

    // Ten thousand levels: the escaped source, no crash. Open brackets nest nothing, so they are a paragraph of text.
    [Theory]
    [InlineData("quote")]
    [InlineData("img")]
    [InlineData("brackets")]
    public void VeryDeepNestingFallsBackToEscapedSource(string shape)
    {
        var markdown = shape == "brackets" ? new string('[', 100_000) + "x" : Nested(shape, 10_000);
        if (shape == "brackets")
        {
            Assert.Equal($"<p>{MarkdownHtml.Escape(markdown)}</p>\n", MarkdownHtml.Html(markdown));
            Assert.Single(MarkdownHtml.Suggestions(markdown + "\n```suggestion\nx\n```"));
            return;
        }

        Assert.StartsWith("<p class=\"plain\">", MarkdownHtml.Html(markdown), StringComparison.Ordinal);
        Assert.Empty(MarkdownHtml.Suggestions(markdown + "\n```suggestion\nx\n```"));
    }

    // Windows rows: GFM where Markdig had its own rules

    // Single and double tildes strike through, a triple tilde run is text.
    [Fact]
    public void TildeRunsStrikeThrough()
    {
        Assert.Equal(
            "<p><del>one</del> <del>two</del> ~~~three~~~</p>\n",
            MarkdownHtml.Html("~one~ ~~two~~ ~~~three~~~"));
    }

    // A `|` inside a code span splits the cell there, and what is behind the last column is dropped.
    [Fact]
    public void PipeInACodeSpanSplitsItsCell()
    {
        Assert.Equal(
            "<table><thead><tr><th>a</th></tr></thead>\n<tbody><tr><td>`x</td></tr></tbody></table>\n",
            MarkdownHtml.Html("| a |\n|---|\n| `x|y` |"));
    }

    // A delimiter row wider than the header row makes no table: the three lines are a paragraph.
    [Fact]
    public void WiderDelimiterRowMakesNoTable()
    {
        Assert.Equal("<p>| a |\n|---|---|\n| 1 | 2 |</p>\n", MarkdownHtml.Html("| a |\n|---|---|\n| 1 | 2 |"));
    }

    // A row is as wide as the delimiter row: a short one padded, a long one cut.
    [Fact]
    public void TableRowsTakeTheDelimiterRowsWidth()
    {
        Assert.Equal(
            "<table><thead><tr><th>a</th><th align=\"left\">b</th></tr></thead>\n<tbody><tr><td>x</td>"
            + "<td align=\"left\"></td></tr><tr><td>1</td><td align=\"left\">2</td></tr></tbody></table>\n",
            MarkdownHtml.Html("| a | b |\n|---|:--|\n| x |\n| 1 | 2 | 3 |\n"));
    }

    // An ordered item indented four spaces, short of its sibling's content, continues that one's paragraph.
    [Fact]
    public void ShallowIndentedOrderedItemsContinueTheParagraph()
    {
        Assert.Equal(
            "<ol><li>a</li>\n<li>b\n1. c</li>\n</ol>\n", MarkdownHtml.Html("1. a\n  1. b\n    1. c"));
    }

    // A task marker needs a space or tab and a text after it, only an item's first one is a checkbox (any other shows as
    // its text), and a loose item's checkbox comes before its first paragraph.
    [Fact]
    public void TaskMarkersAreGfms()
    {
        Assert.Equal("<ul><li>[x]nospace</li>\n<li>[X]</li>\n</ul>\n", MarkdownHtml.Html("- [x]nospace\n- [X]"));
        Assert.Equal("<ul><li>a [x] b</li>\n</ul>\n", MarkdownHtml.Html("- a [x] b"));
        Assert.Equal(
            "<ul><li><input type=\"checkbox\" disabled checked> <p>a</p>\n<p>[ ] b</p>\n</li>\n</ul>\n",
            MarkdownHtml.Html("- [x] a\n\n  [ ] b"));
        Assert.Equal(
            "<ul><li><input type=\"checkbox\" disabled checked> <p>loose</p>\n<p>more</p>\n</li>\n<li>b</li>\n</ul>\n",
            MarkdownHtml.Html("- [x] loose\n\n  more\n- b"));
    }

    // A CRLF body (GitHub keeps the browser's line ends) loses its suggestion blocks, and their lines carry no `\r`.
    [Fact]
    public void CrlfBodyLosesItsSuggestions()
    {
        const string Body = "x\r\n```suggestion\r\ncr\r\n```\r\ny";
        Assert.Equal("x\r\ny", MarkdownHtml.RemovingSuggestions(Body));
        var suggestion = Assert.Single(MarkdownHtml.Suggestions(Body));
        Assert.Equal(["cr"], suggestion.Lines);
    }

    // An unclosed block is removed up to its last line, never past it.
    [Fact]
    public void UnclosedSuggestionIsRemovedToItsLastLine()
    {
        Assert.Equal("", MarkdownHtml.RemovingSuggestions("```suggestion\nunclosed\nlines"));
        Assert.Equal("\nafter", MarkdownHtml.RemovingSuggestions("> ```suggestion\n> x\n\nafter"));
        Assert.Equal("- z", MarkdownHtml.RemovingSuggestions("- ```suggestion\n  y\n- z"));
    }

    // The core gets UTF-8, where half a surrogate pair cannot stand.
    [Fact]
    public void LoneSurrogateBecomesTheReplacementCharacter()
    {
        Assert.Equal("<p>a\uFFFD&lt;b&gt;</p>\n", MarkdownHtml.Html("a\uD83D<b>"));
        Assert.Equal("a\uFFFD", MarkdownHtml.RemovingSuggestions("a\uD83D\n```suggestion\nx\n```"));
    }

    // The parser decodes an entity in the info string, so the box, the list and the kept text must all do.
    [Fact]
    public void SuggestionWithAnEntityIsFoundEverywhere()
    {
        const string Body = "a\n```sugges&#116;ion\nx\n```";
        Assert.Contains("<div class=\"suggestion\">", MarkdownHtml.Html(Body), StringComparison.Ordinal);
        Assert.Equal(["x"], Assert.Single(MarkdownHtml.Suggestions(Body)).Lines);
        Assert.Equal("a", MarkdownHtml.RemovingSuggestions(Body));
    }

    // An error of the core (here for a call that it does not have) never stops the app. Any other error does.
    [Fact]
    public void ErrorOfTheCoreGivesTheFallback()
    {
        Assert.Equal("fallback", MarkdownHtml.CallOr(
            () => NativeCore.Call("""{"markdown.none":{}}"""u8, [], static _ => "answer"), () => "fallback"));
        Assert.Throws<ArgumentException>(() => MarkdownHtml.CallOr<string>(() => throw new ArgumentException("x"), () => ""));
    }
}
