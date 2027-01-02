// Security tests for the Markdown to HTML renderer (task 6.1): raw HTML, code and text come out escaped, a link keeps
// its anchor only for http, https or mailto (whatever the case, entities or control characters in the scheme), an image
// only for https, every attribute value is escaped, a code block's class only takes a plain language name, and a
// document nested deeper than the limit shows as its escaped source.
import Foundation
@testable import HistqCore
import Testing

struct MarkdownHTMLTests {
    @Test func rawHTMLBlockIsEscapedText() {
        let html = MarkdownHTML.html("<script>alert(1)</script>\n")
        #expect(!html.contains("<script"))
        #expect(html.contains("&lt;script&gt;alert(1)&lt;/script&gt;"))
    }

    @Test func inlineHTMLIsEscapedText() {
        let html = MarkdownHTML.html("Hi <script>alert(1)</script> <img src=x onerror=alert(1)>")
        #expect(!html.contains("<script"))
        #expect(!html.contains("<img"))
        #expect(html.contains("&lt;script&gt;alert(1)&lt;/script&gt;"))
    }

    @Test func escapedEntitiesStayEscaped() {
        let html = MarkdownHTML.html("&lt;script&gt;alert(1)&lt;/script&gt;")
        #expect(!html.contains("<script"))
        #expect(html.contains("&lt;script&gt;"))
    }

    @Test(arguments: [
        "[x](javascript:alert(1))", "[x]( JaVaScRiPt:alert(1))", "[x](data:text/html,<b>x</b>)",
        "[x](vbscript:msgbox(1))", "<javascript:alert(1)>", "[x](&#106;avascript:alert(1))",
        "[x](jav&#9;ascript:alert(1))", "[x](/relative/path)",
    ])
    func unsafeLinkHasNoAnchor(_ markdown: String) {
        let html = MarkdownHTML.html(markdown)
        #expect(!html.contains("<a"))
        #expect(!html.contains("href="))
        #expect(!html.contains("<script"))
    }

    @Test func safeLinksKeepTheirAnchor() {
        #expect(MarkdownHTML.html("[x](HTTPS://a.b/c)").contains("<a href=\"HTTPS://a.b/c\">x</a>"))
        #expect(MarkdownHTML.html("<https://a.b/c>").contains("<a href=\"https://a.b/c\">"))
        #expect(MarkdownHTML.html("[m](mailto:a@b.c)").contains("<a href=\"mailto:a@b.c\">m</a>"))
    }

    @Test func linkAttributesAreEscaped() {
        let html = MarkdownHTML.html("[x](https://a.b/?q=\"><script> \"t'\\\"\")")
        #expect(html.contains("href=\"https://a.b/?q=&quot;&gt;&lt;script&gt;\""))
        #expect(html.contains("title=\"t&#39;&quot;\""))
        #expect(!html.contains("<script"))
    }

    // A markup character that shares a grapheme cluster with its neighbour (a prepending one such as U+0600 in front, a
    // combining mark, variation selector or joiner behind) is escaped as any other.
    @Test(arguments: [
        ("`\u{600}<img src=x onerror=alert(1)>`", "<p><code>\u{600}&lt;img src=x onerror=alert(1)&gt;</code></p>\n"),
        ("[a](https://x \"\u{600}\\\" onclick='x'\")",
         "<p><a href=\"https://x\" title=\"\u{600}&quot; onclick=&#39;x&#39;\">a</a></p>\n"),
        ("[a](https://x/\u{600}\"onclick=)", "<p><a href=\"https://x/\u{600}&quot;onclick=\">a</a></p>\n"),
        ("```\n\u{600}<script>alert(1)</script>\n```",
         "<pre><code>\u{600}&lt;script&gt;alert(1)&lt;/script&gt;\n</code></pre>\n"),
        ("\u{600}\\<b>", "<p>\u{600}&lt;b&gt;</p>\n"),
        ("\u{600}<b> \"\u{301}", "<p>\u{600}&lt;b&gt; &quot;\u{301}</p>\n"),
    ])
    func markupInsideAGraphemeIsEscaped(_ markdown: String, _ html: String) {
        #expect(MarkdownHTML.html(markdown) == html)
    }

    @Test(arguments: [
        ("\u{600}<img src=x>", "\u{600}&lt;img src=x&gt;"), ("\"\u{301}", "&quot;\u{301}"), ("<\u{301}", "&lt;\u{301}"),
        ("<\u{338}>\u{338}", "&lt;\u{338}&gt;\u{338}"), ("'\u{FE0F}", "&#39;\u{FE0F}"),
        ("\u{1F469}\u{200D}\u{1F4BB}&\u{200D}\u{1F469}", "\u{1F469}\u{200D}\u{1F4BB}&amp;\u{200D}\u{1F469}"),
        ("a&b<c>d\"e'f", "a&amp;b&lt;c&gt;d&quot;e&#39;f"),
    ])
    func escapeWorksPerScalar(_ text: String, _ escaped: String) {
        #expect(MarkdownHTML.escape(text) == escaped)
    }

    /// Every code point that joins the character behind it (Unicode 17), and some that join the one in front.
    @Test func noNeighbourKeepsMarkupAlive() throws {
        let joining: [UInt32] = [
            0x600, 0x601, 0x602, 0x603, 0x604, 0x605, 0x6DD, 0x70F, 0x890, 0x891, 0x8E2, 0xD4E, 0x110BD, 0x110CD, 0x111C2,
            0x111C3, 0x113D1, 0x1193F, 0x11941, 0x11A84, 0x11A85, 0x11A86, 0x11A87, 0x11A88, 0x11A89, 0x11D46, 0x11F02,
            0x301, 0x338, 0x200C, 0x200D, 0x20E3, 0xFE0F, 0xE0101, 0x1F3FB, 0xE0020,
        ]
        for value in joining {
            let scalar = String(try #require(Unicode.Scalar(value)))
            #expect(MarkdownHTML.escape("<>&\"'".unicodeScalars.map { scalar + String($0) + scalar }.joined())
                == ["&lt;", "&gt;", "&amp;", "&quot;", "&#39;"].map { scalar + $0 + scalar }.joined())
        }
    }

    // A joined character in the scheme or the slashes refuses the link, or keeps it on the origin's host.
    @Test func joinedCharactersInAURLNeverWidenIt() {
        let origin = "https://git.example.com"
        for url in ["javascript\u{301}:x", "\u{600}javascript:x", "javascript:\u{301}x", "\u{600}https://x", "https:\u{301}//x",
                    "/\u{301}/evil.com", "\u{600}//evil.com"] {
            #expect(MarkdownHTML.html("[x](\(url))", mentionsAt: nil, origin: origin) == "<p>x</p>\n")
        }
        #expect(MarkdownHTML.html("[x](//\u{301}evil.com)", mentionsAt: nil, origin: origin)
            == "<p><a href=\"https://git.example.com//\u{301}evil.com\">x</a></p>\n")
    }

    @Test func insecureImageShowsItsAltText() {
        let html = MarkdownHTML.html("![a <b>](http://insecure/x.png)")
        #expect(!html.contains("<img"))
        #expect(html.contains("a &lt;b&gt;"))
    }

    @Test func httpsImageHasEscapedAttributes() {
        let html = MarkdownHTML.html("![a\"b](<https://ok/x.png?\"q> \"t<\")")
        #expect(html.contains("<img src=\"https://ok/x.png?&quot;q\" alt=\"a&quot;b\" title=\"t&lt;\">"))
    }

    @Test func gfmTableRendersWithAlignment() {
        let html = MarkdownHTML.html("| a | b |\n|:-:|--:|\n| <i>1</i> | 2 |\n")
        #expect(html.contains("<table><thead><tr><th align=\"center\">a</th><th align=\"right\">b</th></tr></thead>"))
        #expect(html.contains("<tbody><tr><td align=\"center\">&lt;i&gt;1&lt;/i&gt;</td><td align=\"right\">2</td></tr></tbody>"))
    }

    @Test func codeIsEscaped() {
        let html = MarkdownHTML.html("```swift\nlet a = \"<b>\"\n```\n\nand `<b>&`")
        #expect(html.contains("<pre><code class=\"language-swift\">let a = &quot;&lt;b&gt;&quot;\n</code></pre>"))
        #expect(html.contains("<code>&lt;b&gt;&amp;</code>"))
    }

    @Test func unsafeLanguageGetsNoClass() {
        let html = MarkdownHTML.html("```js\" onload=\"x\nx\n```")
        #expect(html.contains("<pre><code>x\n</code></pre>"))
        #expect(!html.contains("class="))
        #expect(!html.contains("onload=\""))
    }

    @Test func blocksAndInlines() {
        let html = MarkdownHTML.html("# T\n\n*e* **s** ~~d~~ \"q\" --x\n\n> q\n\n3. a\n4. b\n\n- [x] done\n- [ ] todo\n\n---\n")
        #expect(html.contains("<h1>T</h1>"))
        #expect(html.contains("<p><em>e</em> <strong>s</strong> <del>d</del> &quot;q&quot; --x</p>"))
        #expect(html.contains("<blockquote><p>q</p>\n</blockquote>"))
        #expect(html.contains("<ol start=\"3\"><li>a</li>\n<li>b</li>\n</ol>"))
        #expect(html.contains("<li><input type=\"checkbox\" disabled checked> done</li>"))
        #expect(html.contains("<li><input type=\"checkbox\" disabled> todo</li>"))
        #expect(html.contains("<hr>"))
    }

    /// Markdown nesting `depth` levels of each shape (one to three nodes per level).
    private static let nested: [String: @Sendable (Int) -> String] = [
        "quote": { String(repeating: "> ", count: $0) + "x" },
        "em": { String(repeating: "*a ", count: $0) + "x" + String(repeating: " a*", count: $0) },
        "strong": { String(repeating: "**a ", count: $0) + "x" + String(repeating: " a**", count: $0) },
        "del": { String(repeating: "~~a ", count: $0) + "x" + String(repeating: " a~~", count: $0) },
        "img": { String(repeating: "![", count: $0) + "x" + String(repeating: "](https://u)", count: $0) },
        "list": { (0..<$0).map { String(repeating: "  ", count: $0) + "- a" }.joined(separator: "\n") },
    ]

    @Test(arguments: ["quote", "em", "strong", "del", "img", "list"])
    func deepNestingFallsBackToEscapedSource(_ shape: String) throws {
        let make = try #require(Self.nested[shape])
        let deep = MarkdownHTML.html(make(120))
        #expect(deep.hasPrefix("<p class=\"plain\">"))
        for tag in ["<blockquote", "<em", "<strong", "<del", "<img", "<ul"] { #expect(!deep.contains(tag)) }
        let shallow = MarkdownHTML.html(make(20))
        #expect(!shallow.hasPrefix("<p class=\"plain\">"))
    }

    // GitLab's mentions (opt-in): each `@username` of the text links to the user's page; emails, code, links and other
    // hosts' bodies stay as they are.
    @Test func mentionsLinkOnlyWhenAsked() {
        let root = "https://gitlab.com"
        #expect(MarkdownHTML.html("assigned to @thi_coprimal", mentionsAt: root)
            == "<p>assigned to <a class=\"mention\" href=\"https://gitlab.com/thi_coprimal\">@thi_coprimal</a></p>\n")
        #expect(MarkdownHTML.html("assigned to @thi_coprimal") == "<p>assigned to @thi_coprimal</p>\n")
    }

    @Test func mentionDropsTrailingPunctuation() {
        let html = MarkdownHTML.html("Thanks @a.b-c. And (@x)!", mentionsAt: "https://gitlab.com")
        #expect(html.contains("<a class=\"mention\" href=\"https://gitlab.com/a.b-c\">@a.b-c</a>. And"))
        #expect(html.contains("(<a class=\"mention\" href=\"https://gitlab.com/x\">@x</a>)!"))
    }

    @Test(arguments: ["mail a@b.com", "`@code`", "[@linked](https://example.com)", "a lone @ sign", "@@double",
                      "ping @all", "@Here too"])
    func noMentionWhereThereIsNone(_ markdown: String) {
        let html = MarkdownHTML.html(markdown, mentionsAt: "https://gitlab.com")
        #expect(!html.contains("class=\"mention\""))
    }

    @Test func mentionRootAndNameAreEscaped() {
        let html = MarkdownHTML.html("say @x", mentionsAt: "https://h\"x")
        #expect(html == "<p>say <a class=\"mention\" href=\"https://h&quot;x/x\">@x</a></p>\n")
    }

    // A root-relative link (GitLab's system notes) joins the host's origin and never names another host; `//host` and
    // relative paths stay text; without an origin nothing changes.
    @Test(arguments: [
        ("[x](/a/b?c=1)", "https://git.example.com/a/b?c=1"), ("[x](/\\evil.com)", "https://git.example.com/\\evil.com"),
        ("[x](/@evil.com/p)", "https://git.example.com/@evil.com/p"), ("[x](/%2F/evil)", "https://git.example.com/%2F/evil"),
    ])
    func rootRelativeLinksJoinTheOrigin(_ markdown: String, _ href: String) {
        let html = MarkdownHTML.html(markdown, mentionsAt: nil, origin: "https://git.example.com")
        #expect(html == "<p><a href=\"\(href)\">x</a></p>\n")
    }

    @Test func otherRelativeLinksStayText() {
        let origin = "https://git.example.com"
        #expect(MarkdownHTML.html("[x](//evil.com/p)", mentionsAt: nil, origin: origin) == "<p>x</p>\n")
        #expect(MarkdownHTML.html("[x](a/b)", mentionsAt: nil, origin: origin) == "<p>x</p>\n")
        #expect(MarkdownHTML.html("[x](/a/b)") == "<p>x</p>\n")
    }

    // MARK: - Suggested changes

    @Test func suggestionRendersAsAnEscapedDiff() {
        let markdown = "Use this:\n\n```suggestion:-1+0\nlet a = \"<b>\" & 1\n<script>x</script>\n```\n"
        let html = MarkdownHTML.html(markdown, mentionsAt: nil, suggestionsFrom: ["let a = <i>\nold\n"])
        #expect(html == "<p>Use this:</p>\n<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change"
            + "</div><div class=\"del\">let a = &lt;i&gt;</div><div class=\"del\">old</div>"
            + "<div class=\"add\">let a = &quot;&lt;b&gt;&quot; &amp; 1</div>"
            + "<div class=\"add\">&lt;script&gt;x&lt;/script&gt;</div></div>\n")
        #expect(!html.contains("<script") && !html.contains("<i>") && !html.contains("<b>"))
    }

    @Test func suggestionWithoutOldLinesShowsNewOnesOnly() {
        let html = MarkdownHTML.html("```suggestion\nnew\n\n```\n```suggestion:-0+2\nx\n```")
        #expect(html == "<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change</div>"
            + "<div class=\"add\">new</div><div class=\"add\"></div></div>\n"
            + "<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change</div>"
            + "<div class=\"add\">x</div></div>\n")
        #expect(!html.contains("class=\"del\""))
    }

    @Test(arguments: [
        "suggestion:-1", "suggestion:+1-0", "suggestion:-a+0", "suggestion:-1+0\"onload=x", "suggestions",
        "suggestion:-12345+0", "suggestion:-١+0", "x suggestion",
    ])
    func otherInfoStringsStayCode(_ info: String) {
        let html = MarkdownHTML.html("```\(info)\n<b>\n```")
        #expect(!html.contains("class=\"suggestion\"") && html.contains("<pre><code"))
        #expect(html.contains("&lt;b&gt;") && !html.contains("onload=\""))
    }

    @Test func suggestionsAreReadFromTheRawBody() {
        let body = "Two:\n\n```suggestion\na\nb\n```\n\n~~~suggestion:-2+1\n~~~\n\n```swift\nc\n```"
        let found = MarkdownHTML.suggestions(in: body)
        #expect(found.map(\.above) == [0, 2] && found.map(\.below) == [0, 1])
        #expect(found.map(\.lines) == [["a", "b"], []])
        #expect(MarkdownHTML.removingSuggestions(body) == "Two:\n\n\n\n```swift\nc\n```")
        #expect(MarkdownHTML.suggestions(in: "`suggestion` inline only").isEmpty)
        #expect(MarkdownHTML.suggestions(in: String(repeating: ">", count: 300) + " ```suggestion\nx\n```").isEmpty)
    }

    // What the Mac's parser before the Rust core's read in its own way. histq-core's tests/markdown.rs has the rest.
    @Test func gfmRulesAsOnWindows() {
        #expect(MarkdownHTML.html("| a | b |\n|---|---|\n| ^ || \n")
            == "<table><thead><tr><th>a</th><th>b</th></tr></thead>\n"
            + "<tbody><tr><td>^</td><td></td></tr></tbody></table>\n")
        #expect(MarkdownHTML.html("> - [x] a") == "<blockquote><ul><li><input type=\"checkbox\" disabled checked> a</li>\n"
            + "</ul>\n</blockquote>\n")
        #expect(MarkdownHTML.html("- [x] ") == "<ul><li>[x]</li>\n</ul>\n")
    }

    @Test func removingSuggestionsKeepsTheOtherLines() {
        #expect(MarkdownHTML.removingSuggestions("x\r\n```suggestion\r\ncr\r\n```\r\ny") == "x\r\ny")
        #expect(MarkdownHTML.removingSuggestions("> ```suggestion\n> x\n\nafter") == "\nafter")
        #expect(MarkdownHTML.removingSuggestions("- ```suggestion\n  y\n- z") == "- z")
        #expect(MarkdownHTML.suggestions(in: "x\r\n```suggestion\r\ncr\r\n```\r\ny").map(\.lines) == [["cr"]])
    }

    // The parser decodes an entity in the info string, so the box, the list and the kept text must all do.
    @Test func suggestionWithAnEntityIsFoundEverywhere() {
        let body = "a\n```sugges&#116;ion\nx\n```"
        #expect(MarkdownHTML.html(body).contains("<div class=\"suggestion\">"))
        #expect(MarkdownHTML.suggestions(in: body).map(\.lines) == [["x"]])
        #expect(MarkdownHTML.removingSuggestions(body) == "a")
    }

    // An error of the core (here for a call that it does not have) never stops the app.
    @Test func errorOfTheCoreShowsTheEscapedSource() throws {
        let html = MarkdownHTML.orSource("**a** \0<script>") {
            try RustCore.call(CoreMessage("markdown.none", [String: String]())) { _ in "" }
        }
        #expect(html == "<p class=\"plain\">**a** \u{FFFD}&lt;script&gt;</p>\n")
        #expect(MarkdownHTML.call("markdown.none", "```suggestion\nx\n```") { _ in "" } == nil)
    }
}
