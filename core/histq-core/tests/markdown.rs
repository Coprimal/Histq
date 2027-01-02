//! Markdown from a code host as HTML. The first two parts are the tests of `MarkdownHTMLTests.swift` and
//! `MarkdownHtmlTests.cs` with all their rows; the rest is what only the core can be asked.

use std::borrow::Cow;
use std::thread;

use histq_core::markdown::{self, Context, Suggestion};
use unicode_segmentation::UnicodeSegmentation;

fn html(text: &str) -> String {
    markdown::html(text, &Context::default())
}

fn with_mentions(text: &str, root: &str) -> String {
    let context = Context {
        mentions_at: Some(root),
        ..Context::default()
    };
    markdown::html(text, &context)
}

fn with_origin(text: &str) -> String {
    let context = Context {
        origin: Some("https://git.example.com"),
        ..Context::default()
    };
    markdown::html(text, &context)
}

fn with_old_lines(text: &str, old: &[Option<&str>]) -> String {
    let context = Context {
        suggestions_from: old,
        ..Context::default()
    };
    markdown::html(text, &context)
}

#[track_caller]
fn has(html: &str, part: &str) {
    assert!(html.contains(part), "{part:?} is not in {html:?}");
}

#[track_caller]
fn has_not(html: &str, part: &str) {
    assert!(!html.contains(part), "{part:?} is in {html:?}");
}

fn suggestion(above: u16, below: u16, lines: &[&str]) -> Suggestion {
    Suggestion {
        above,
        below,
        lines: lines.iter().map(|line| line.to_string()).collect(),
    }
}

// MARK: - The tests of both apps

#[test]
fn raw_html_block_is_escaped_text() {
    let html = html("<script>alert(1)</script>\n");
    has_not(&html, "<script");
    has(&html, "&lt;script&gt;alert(1)&lt;/script&gt;");
}

#[test]
fn inline_html_is_escaped_text() {
    let html = html("Hi <script>alert(1)</script> <img src=x onerror=alert(1)>");
    has_not(&html, "<script");
    has_not(&html, "<img");
    has(&html, "&lt;script&gt;alert(1)&lt;/script&gt;");
}

#[test]
fn escaped_entities_stay_escaped() {
    let html = html("&lt;script&gt;alert(1)&lt;/script&gt;");
    has_not(&html, "<script");
    has(&html, "&lt;script&gt;");
}

#[test]
fn unsafe_link_has_no_anchor() {
    for text in [
        "[x](javascript:alert(1))",
        "[x]( JaVaScRiPt:alert(1))",
        "[x](data:text/html,<b>x</b>)",
        "[x](vbscript:msgbox(1))",
        "<javascript:alert(1)>",
        "[x](&#106;avascript:alert(1))",
        "[x](jav&#9;ascript:alert(1))",
        "[x](/relative/path)",
    ] {
        let html = html(text);
        has_not(&html, "<a");
        has_not(&html, "href=");
        has_not(&html, "<script");
    }
}

#[test]
fn safe_links_keep_their_anchor() {
    let upper = html("[x](HTTPS://a.b/c)");
    has(&upper, "<a href=\"HTTPS://a.b/c\">x</a>");
    has(&html("<https://a.b/c>"), "<a href=\"https://a.b/c\">");
    let mail = html("[m](mailto:a@b.c)");
    has(&mail, "<a href=\"mailto:a@b.c\">m</a>");
}

#[test]
fn link_attributes_are_escaped() {
    let html = html("[x](https://a.b/?q=\"><script> \"t'\\\"\")");
    has(&html, "href=\"https://a.b/?q=&quot;&gt;&lt;script&gt;\"");
    has(&html, "title=\"t&#39;&quot;\"");
    has_not(&html, "<script");
}

#[test]
fn insecure_image_shows_its_alt_text() {
    let html = html("![a <b>](http://insecure/x.png)");
    has_not(&html, "<img");
    has(&html, "a &lt;b&gt;");
}

#[test]
fn https_image_has_escaped_attributes() {
    let html = html("![a\"b](<https://ok/x.png?\"q> \"t<\")");
    has(
        &html,
        "<img src=\"https://ok/x.png?&quot;q\" alt=\"a&quot;b\" title=\"t&lt;\">",
    );
}

#[test]
fn gfm_table_renders_with_alignment() {
    let html = html("| a | b |\n|:-:|--:|\n| <i>1</i> | 2 |\n");
    has(
        &html,
        "<table><thead><tr><th align=\"center\">a</th><th align=\"right\">b</th></tr></thead>",
    );
    has(
        &html,
        "<tbody><tr><td align=\"center\">&lt;i&gt;1&lt;/i&gt;</td><td align=\"right\">2</td></tr></tbody>",
    );
}

#[test]
fn code_is_escaped() {
    let html = html("```swift\nlet a = \"<b>\"\n```\n\nand `<b>&`");
    has(
        &html,
        "<pre><code class=\"language-swift\">let a = &quot;&lt;b&gt;&quot;\n</code></pre>",
    );
    has(&html, "<code>&lt;b&gt;&amp;</code>");
}

#[test]
fn unsafe_language_gets_no_class() {
    let html = html("```js\" onload=\"x\nx\n```");
    has(&html, "<pre><code>x\n</code></pre>");
    has_not(&html, "class=");
    has_not(&html, "onload=\"");
}

#[test]
fn blocks_and_inlines() {
    let html = html(
        "# T\n\n*e* **s** ~~d~~ \"q\" --x\n\n> q\n\n3. a\n4. b\n\n- [x] done\n- [ ] todo\n\n---\n",
    );
    has(&html, "<h1>T</h1>");
    has(
        &html,
        "<p><em>e</em> <strong>s</strong> <del>d</del> &quot;q&quot; --x</p>",
    );
    has(&html, "<blockquote><p>q</p>\n</blockquote>");
    has(&html, "<ol start=\"3\"><li>a</li>\n<li>b</li>\n</ol>");
    has(
        &html,
        "<li><input type=\"checkbox\" disabled checked> done</li>",
    );
    has(&html, "<li><input type=\"checkbox\" disabled> todo</li>");
    has(&html, "<hr>");
}

/// `depth` levels of a shape, one to three nodes each.
fn nested(shape: &str, depth: usize) -> String {
    let around = |start: &str, end: &str| format!("{}x{}", start.repeat(depth), end.repeat(depth));
    match shape {
        "quote" => around("> ", ""),
        "em" => around("*a ", " a*"),
        "strong" => around("**a ", " a**"),
        "del" => around("~~a ", " a~~"),
        "img" => around("![", "](https://u)"),
        "list" => {
            let items = (0..depth).map(|level| format!("{}- a", "  ".repeat(level)));
            items.collect::<Vec<_>>().join("\n")
        }
        _ => unreachable!("{shape}"),
    }
}

#[test]
fn deep_nesting_falls_back_to_escaped_source() {
    for shape in ["quote", "em", "strong", "del", "img", "list"] {
        let deep = html(&nested(shape, 120));
        assert!(deep.starts_with("<p class=\"plain\">"), "{shape}: {deep}");
        for tag in ["<blockquote", "<em", "<strong", "<del", "<img", "<ul"] {
            has_not(&deep, tag);
        }
        let shallow = html(&nested(shape, 20));
        assert!(!shallow.starts_with("<p class=\"plain\">"), "{shape}");
    }
}

#[test]
fn mentions_link_only_when_asked() {
    assert_eq!(
        with_mentions("assigned to @thi_coprimal", "https://gitlab.com"),
        "<p>assigned to <a class=\"mention\" href=\"https://gitlab.com/thi_coprimal\">@thi_coprimal</a></p>\n"
    );
    assert_eq!(
        html("assigned to @thi_coprimal"),
        "<p>assigned to @thi_coprimal</p>\n"
    );
}

#[test]
fn mention_drops_trailing_punctuation() {
    let html = with_mentions("Thanks @a.b-c. And (@x)!", "https://gitlab.com");
    has(
        &html,
        "<a class=\"mention\" href=\"https://gitlab.com/a.b-c\">@a.b-c</a>. And",
    );
    has(
        &html,
        "(<a class=\"mention\" href=\"https://gitlab.com/x\">@x</a>)!",
    );
}

#[test]
fn no_mention_where_there_is_none() {
    for text in [
        "mail a@b.com",
        "`@code`",
        "[@linked](https://example.com)",
        "a lone @ sign",
        "@@double",
        "ping @all",
        "@Here too",
    ] {
        has_not(
            &with_mentions(text, "https://gitlab.com"),
            "class=\"mention\"",
        );
    }
}

#[test]
fn mention_root_and_name_are_escaped() {
    assert_eq!(
        with_mentions("say @x", "https://h\"x"),
        "<p>say <a class=\"mention\" href=\"https://h&quot;x/x\">@x</a></p>\n"
    );
}

#[test]
fn root_relative_links_join_the_origin() {
    for (text, href) in [
        ("[x](/a/b?c=1)", "https://git.example.com/a/b?c=1"),
        ("[x](/\\evil.com)", "https://git.example.com/\\evil.com"),
        ("[x](/@evil.com/p)", "https://git.example.com/@evil.com/p"),
        ("[x](/%2F/evil)", "https://git.example.com/%2F/evil"),
    ] {
        assert_eq!(
            with_origin(text),
            format!("<p><a href=\"{href}\">x</a></p>\n")
        );
    }
}

#[test]
fn other_relative_links_stay_text() {
    assert_eq!(with_origin("[x](//evil.com/p)"), "<p>x</p>\n");
    assert_eq!(with_origin("[x](a/b)"), "<p>x</p>\n");
    assert_eq!(html("[x](/a/b)"), "<p>x</p>\n");
}

/// A joined character in the scheme or the slashes refuses the link, or keeps it on the host of the origin.
#[test]
fn joined_characters_in_a_url_never_widen_it() {
    for url in [
        "javascript\u{301}:x",
        "\u{600}javascript:x",
        "javascript:\u{301}x",
        "\u{600}https://x",
        "https:\u{301}//x",
        "/\u{301}/evil.com",
        "\u{600}//evil.com",
    ] {
        assert_eq!(with_origin(&format!("[x]({url})")), "<p>x</p>\n", "{url:?}");
    }
    assert_eq!(
        with_origin("[x](//\u{301}evil.com)"),
        "<p><a href=\"https://git.example.com//\u{301}evil.com\">x</a></p>\n"
    );
}

#[test]
fn suggestion_renders_as_an_escaped_diff() {
    let text = "Use this:\n\n```suggestion:-1+0\nlet a = \"<b>\" & 1\n<script>x</script>\n```\n";
    let html = with_old_lines(text, &[Some("let a = <i>\nold\n")]);
    assert_eq!(
        html,
        "<p>Use this:</p>\n<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change\
         </div><div class=\"del\">let a = &lt;i&gt;</div><div class=\"del\">old</div>\
         <div class=\"add\">let a = &quot;&lt;b&gt;&quot; &amp; 1</div>\
         <div class=\"add\">&lt;script&gt;x&lt;/script&gt;</div></div>\n"
    );
    for live in ["<script", "<i>", "<b>"] {
        has_not(&html, live);
    }
}

#[test]
fn suggestion_without_old_lines_shows_new_ones_only() {
    let html = html("```suggestion\nnew\n\n```\n```suggestion:-0+2\nx\n```");
    assert_eq!(
        html,
        "<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change</div>\
         <div class=\"add\">new</div><div class=\"add\"></div></div>\n\
         <div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change</div>\
         <div class=\"add\">x</div></div>\n"
    );
    has_not(&html, "class=\"del\"");
}

#[test]
fn other_info_strings_stay_code() {
    for info in [
        "suggestion:-1",
        "suggestion:+1-0",
        "suggestion:-a+0",
        "suggestion:-1+0\"onload=x",
        "suggestions",
        "suggestion:-12345+0",
        "suggestion:-\u{661}+0",
        "x suggestion",
    ] {
        let text = format!("```{info}\n<b>\n```");
        let html = html(&text);
        has_not(&html, "class=\"suggestion\"");
        has(&html, "<pre><code");
        has(&html, "&lt;b&gt;");
        has_not(&html, "onload=\"");
        assert_eq!(markdown::suggestions(&text), []);
    }
}

#[test]
fn suggestions_are_read_from_the_raw_body() {
    let body = "Two:\n\n```suggestion\na\nb\n```\n\n~~~suggestion:-2+1\n~~~\n\n```swift\nc\n```";
    assert_eq!(
        markdown::suggestions(body),
        [suggestion(0, 0, &["a", "b"]), suggestion(2, 1, &[])]
    );
    assert_eq!(
        markdown::removing_suggestions(body),
        "Two:\n\n\n\n```swift\nc\n```"
    );
    assert_eq!(markdown::suggestions("`suggestion` inline only"), []);
    let deep = format!("{} ```suggestion\nx\n```", ">".repeat(300));
    assert_eq!(markdown::suggestions(&deep), []);
}

// MARK: - The tests that only Windows has

#[test]
fn more_unsafe_links_have_no_anchor() {
    for text in [
        "[x](http\u{17F}://a.b)",
        "[x](\u{212A}a://b)",
        "[x](file:///etc/passwd)",
        "[x](ftp://a.b)",
        "[x](blob:https://a.b/1)",
        "[x](unknown:thing)",
        "[x](\u{1}javascript:alert(1))",
        "[x][y]\n\n[y]: javascript:alert(1)",
        "<vbscript:msgbox(1)>",
        "<data:text/html,x>",
    ] {
        let html = html(text);
        has_not(&html, "<a");
        has_not(&html, "href=");
    }
}

#[test]
fn unsafe_image_source_shows_its_alt_text() {
    for text in [
        "![alt](data:image/png;base64,AAAA)",
        "![alt](javascript:alert(1))",
        "![alt](HTTP://a/b.png)",
    ] {
        assert_eq!(html(text), "<p>alt</p>\n");
    }
}

#[test]
fn raw_tags_are_escaped_as_block_and_inline() {
    for tag in [
        "<script>alert(1)</script>",
        "<img src=x onerror=alert(1)>",
        "<iframe src=\"https://evil.example\"></iframe>",
        "<a href='javascript:alert(1)'>y</a>",
        "<svg onload=alert(1)>",
    ] {
        for text in [format!("{tag}\n"), format!("text {tag} text")] {
            let html = html(&text);
            has_not(&html, tag);
            has(&html, &markdown::escape(tag));
            for live in ["<script", "<img", "<iframe", "<a ", "<svg"] {
                has_not(&html, live);
            }
        }
    }
}

#[test]
fn attribute_values_are_quoted_and_escaped() {
    assert_eq!(
        html("[x](https://a.b/\"onmouseover=\"alert(1))"),
        "<p><a href=\"https://a.b/&quot;onmouseover=&quot;alert(1)\">x</a></p>\n"
    );
    assert_eq!(
        html("![x](https://a/b.png 'it\\'s')"),
        "<p><img src=\"https://a/b.png\" alt=\"x\" title=\"it&#39;s\"></p>\n"
    );
}

/// U+0600 joins the character behind it, U+0301 the one in front.
#[test]
fn escape_works_per_scalar() {
    for (text, escaped) in [
        ("\u{600}<img src=x>", "\u{600}&lt;img src=x&gt;"),
        ("\"\u{301}", "&quot;\u{301}"),
        ("<\u{301}", "&lt;\u{301}"),
        (
            "\u{1F469}\u{200D}\u{1F4BB}&\u{200D}\u{1F469}",
            "\u{1F469}\u{200D}\u{1F4BB}&amp;\u{200D}\u{1F469}",
        ),
        ("a&b<c>d\"e'f", "a&amp;b&lt;c&gt;d&quot;e&#39;f"),
    ] {
        assert_eq!(markdown::escape(text), escaped);
    }
}

#[test]
fn markup_inside_a_grapheme_is_escaped_in_the_html() {
    assert_eq!(
        html("\u{600}<b> \"\u{301}"),
        "<p>\u{600}&lt;b&gt; &quot;\u{301}</p>\n"
    );
}

#[test]
fn very_deep_nesting_falls_back_to_escaped_source() {
    let suggestion = "\n```suggestion\nx\n```";
    for shape in ["quote", "img"] {
        let text = nested(shape, 10_000);
        assert!(html(&text).starts_with("<p class=\"plain\">"), "{shape}");
        assert_eq!(markdown::suggestions(&format!("{text}{suggestion}")), []);
    }
}

/// They nest nothing.
#[test]
fn many_open_brackets_are_a_paragraph() {
    let text = format!("{}x", "[".repeat(100_000));
    assert_eq!(html(&text), format!("<p>{text}</p>\n"));
    assert_eq!(
        markdown::suggestions(&format!("{text}\n```suggestion\nx\n```")),
        [suggestion(0, 0, &["x"])]
    );
}

#[test]
fn tilde_runs_strike_through() {
    assert_eq!(
        html("~one~ ~~two~~ ~~~three~~~"),
        "<p><del>one</del> <del>two</del> ~~~three~~~</p>\n"
    );
    assert_eq!(html("~~a~"), "<p>~~a~</p>\n");
}

#[test]
fn pipe_in_a_code_span_splits_the_cell() {
    assert_eq!(
        html("| a |\n|---|\n| `x|y` |"),
        "<table><thead><tr><th>a</th></tr></thead>\n<tbody><tr><td>`x</td></tr></tbody></table>\n"
    );
    assert_eq!(
        html("| a |\n|---|\n| `x\\|y` |"),
        "<table><thead><tr><th>a</th></tr></thead>\n<tbody><tr><td><code>x|y</code></td></tr></tbody></table>\n"
    );
}

#[test]
fn delimiter_row_of_another_width_makes_no_table() {
    assert_eq!(
        html("| a |\n|---|---|\n| 1 | 2 |"),
        "<p>| a |\n|---|---|\n| 1 | 2 |</p>\n"
    );
    assert_eq!(
        html("| a | b |\n|---|\n| 1 | 2 |"),
        "<p>| a | b |\n|---|\n| 1 | 2 |</p>\n"
    );
}

#[test]
fn table_rows_take_the_delimiter_rows_width() {
    assert_eq!(
        html("| a | b |\n|---|:--|\n| x |\n| 1 | 2 | 3 |\n"),
        "<table><thead><tr><th>a</th><th align=\"left\">b</th></tr></thead>\n<tbody><tr><td>x</td>\
         <td align=\"left\"></td></tr><tr><td>1</td><td align=\"left\">2</td></tr></tbody></table>\n"
    );
}

#[test]
fn shallow_indented_ordered_items_continue_the_paragraph() {
    assert_eq!(
        html("1. a\n  1. b\n    1. c"),
        "<ol><li>a</li>\n<li>b\n1. c</li>\n</ol>\n"
    );
}

#[test]
fn task_markers_are_gfms() {
    for (text, expected) in [
        (
            "- [x]nospace\n- [X]",
            "<ul><li>[x]nospace</li>\n<li>[X]</li>\n</ul>\n",
        ),
        ("- a [x] b", "<ul><li>a [x] b</li>\n</ul>\n"),
        (
            "- [x] a\n\n  [ ] b",
            "<ul><li><input type=\"checkbox\" disabled checked> <p>a</p>\n<p>[ ] b</p>\n</li>\n</ul>\n",
        ),
        (
            "- [x] loose\n\n  more\n- b",
            "<ul><li><input type=\"checkbox\" disabled checked> <p>loose</p>\n<p>more</p>\n</li>\n<li>b</li>\n</ul>\n",
        ),
    ] {
        assert_eq!(html(text), expected, "{text:?}");
    }
}

#[test]
fn crlf_body_loses_its_suggestions() {
    let body = "x\r\n```suggestion\r\ncr\r\n```\r\ny";
    assert_eq!(markdown::removing_suggestions(body), "x\r\ny");
    assert_eq!(markdown::suggestions(body), [suggestion(0, 0, &["cr"])]);
}

#[test]
fn unclosed_suggestion_is_removed_to_its_last_line() {
    for (body, kept) in [
        ("```suggestion\nunclosed\nlines", ""),
        ("> ```suggestion\n> x\n\nafter", "\nafter"),
        ("- ```suggestion\n  y\n- z", "- z"),
        // The empty lines at its end are its own.
        ("a\n```suggestion\nx\n\n\n", "a\n"),
        ("a\n> ```suggestion\n> ", "a"),
        ("a\n  ```suggestion\nx\n  ", "a"),
    ] {
        assert_eq!(markdown::removing_suggestions(body), kept, "{body:?}");
    }
    assert_eq!(
        markdown::suggestions("> ```suggestion\n> "),
        [suggestion(0, 0, &[""])]
    );
}

/// In Swift `gfmRulesAsOnWindows`. The Mac's old parser merged such cells with their neighbours.
#[test]
fn table_cells_are_never_merged() {
    assert_eq!(
        html("| a | b |\n|---|---|\n| ^ || \n"),
        "<table><thead><tr><th>a</th><th>b</th></tr></thead>\n<tbody><tr><td>^</td><td></td></tr></tbody></table>\n"
    );
}

// MARK: - Only here

/// Where comrak reads a text in another way than the parser of the Mac or of Windows did.
#[test]
fn rules_that_one_app_did_not_have() {
    for (text, expected) in [
        ("[r]: a(", "<p>[r]: a(</p>\n"),
        ("a*\u{20AC}a*", "<p>a*\u{20AC}a*</p>\n"),
        ("*\u{20AC}*b", "<p>*\u{20AC}*b</p>\n"),
        (
            "| a |\n|---|\n| 1 |\ntext",
            "<table><thead><tr><th>a</th></tr></thead>\n<tbody><tr><td>1</td></tr><tr><td>text</td></tr></tbody></table>\n",
        ),
        (
            "> a\n</b>",
            "<blockquote><p>a</p>\n</blockquote>\n<p class=\"plain\">&lt;/b&gt;\n</p>\n",
        ),
        ("a***b* c*", "<p>a*<em><em>b</em> c</em></p>\n"),
        ("\u{FEFF}# a", "<h1>a</h1>\n"),
        ("^[note][1]", "<p>^[note][1]</p>\n"),
        ("^[a](b: 'c')", "<p>^a</p>\n"),
    ] {
        assert_eq!(html(text), expected, "{text:?}");
    }
}

#[test]
fn rest_of_the_writer() {
    for (text, expected) in [
        ("a  \nb\\\nc", "<p>a<br>\nb<br>\nc</p>\n"),
        (
            "## a\n\n### b\n\n#### c\n\n##### d\n\n###### e",
            "<h2>a</h2>\n<h3>b</h3>\n<h4>c</h4>\n<h5>d</h5>\n<h6>e</h6>\n",
        ),
        (
            "    a <b>\n\n    c",
            "<pre><code>a &lt;b&gt;\n\nc\n</code></pre>\n",
        ),
        (
            "| a |\n|---|",
            "<table><thead><tr><th>a</th></tr></thead>\n<tbody></tbody></table>\n",
        ),
        (
            "0. a\n1. b",
            "<ol start=\"0\"><li>a</li>\n<li>b</li>\n</ol>\n",
        ),
    ] {
        assert_eq!(html(text), expected, "{text:?}");
    }
}

/// Markdown allows `<https://...>` in the text of a link, HTML no anchor in an anchor.
#[test]
fn link_in_a_link_is_text() {
    for inner in ["https://e.invalid", "m@e.invalid"] {
        assert_eq!(
            html(&format!("[a <{inner}> b](https://g.invalid) <{inner}>"))
                .matches("<a ")
                .count(),
            2
        );
        assert_eq!(
            html(&format!("[a *<{inner}>* b](https://g.invalid)")),
            format!("<p><a href=\"https://g.invalid\">a <em>{inner}</em> b</a></p>\n")
        );
    }
    // The outer one is none.
    assert_eq!(
        html("[a <https://e.invalid> b](javascript:x)"),
        "<p>a <a href=\"https://e.invalid\">https://e.invalid</a> b</p>\n"
    );
}

#[test]
fn mention_is_one_part_of_a_path() {
    for rest in ["/../b", "%2Fb", "?b", "#b", "\\b", ":b"] {
        assert_eq!(
            with_mentions(&format!("@a{rest}"), "https://h"),
            format!("<p><a class=\"mention\" href=\"https://h/a\">@a</a>{rest}</p>\n")
        );
    }
}

/// For each box in `html` its new lines.
fn boxes(html: &str) -> Vec<Vec<&str>> {
    fn lines(one: &str) -> Vec<&str> {
        let adds = one.split("<div class=\"add\">").skip(1);
        adds.map(|add| add.split_once("</div>").unwrap().0)
            .collect()
    }
    let boxes = html.split("<div class=\"suggestion\">").skip(1);
    boxes.map(lines).collect()
}

/// What a box shows is what `suggestions` finds: Apply counts on it.
#[track_caller]
fn assert_boxes_are_the_suggestions(text: &str, html: &str) -> usize {
    let found = markdown::suggestions(text);
    let lines = |one: &Suggestion| -> Vec<_> {
        one.lines
            .iter()
            .map(|line| markdown::escape(line))
            .collect()
    };
    let expected: Vec<_> = found.iter().map(lines).collect();
    assert_eq!(boxes(html), expected, "{text:?}");
    found.len()
}

#[test]
fn every_box_is_a_suggestion() {
    for (text, count) in [
        ("> ```suggestion\n> a<b>\n>\n> c\n> ```", 1),
        ("- x\n\n  ```suggestion:-1+0\n  a\n      \n  b\n  ```", 1),
        ("- [x] t\n\n  ```suggestion\n  a\n  ```", 1),
        ("```sugges&#116;ion\nx\n```", 1),
        ("```&#x73;uggestion:-1&plus;2\nx\n```", 1),
        ("```suggestion&colon;-1+2\nx\n```\n> ~~~suggestion\n> y", 2),
        ("```suggestion\\:-1+2\nx\n```", 1),
        ("```\nsuggestion\n```", 0),
    ] {
        let html = html(text);
        assert_eq!(assert_boxes_are_the_suggestions(text, &html), count);
        assert_eq!(boxes(&html).len(), count, "{text:?}");
        let kept = markdown::removing_suggestions(text);
        assert_eq!(markdown::suggestions(&kept), [], "{text:?}");
    }
    assert_eq!(
        markdown::suggestions("```&#x73;uggestion:-1&plus;2\nx\n```"),
        [suggestion(1, 2, &["x"])]
    );
}

/// Each old line has its own line, as in the list of the code host.
#[test]
fn old_lines_are_split_at_a_windows_line_end() {
    let html = with_old_lines("```suggestion\nx\n```", &[Some("a\r\nb\r\n")]);
    has(
        &html,
        "<div class=\"del\">a\r</div><div class=\"del\">b\r</div><div class=\"add\">x</div>",
    );
}

/// A million changes on two million lines: comparing each with each would take more than ten minutes.
#[test]
fn many_suggestions_are_removed_in_one_pass() {
    let text = "```suggestion\n```\n".repeat(1_000_000);
    assert_eq!(
        markdown::removing_suggestions(&format!("a\n{text}b")),
        "a\nb"
    );
}

/// The two ways out of the HTML that a per-grapheme escape leaves open.
#[test]
fn prepending_character_hides_no_markup() {
    assert_eq!(
        html("`\u{600}<img src=x onerror=alert(1)>`"),
        "<p><code>\u{600}&lt;img src=x onerror=alert(1)&gt;</code></p>\n"
    );
    assert_eq!(
        html("[a](https://x \"\u{600}\\\" onclick='x'\")"),
        "<p><a href=\"https://x\" title=\"\u{600}&quot; onclick=&#39;x&#39;\">a</a></p>\n"
    );
}

/// Every character that makes one grapheme with the markup in front of it or behind it.
#[test]
fn no_neighbour_keeps_markup_alive() {
    let joins = |one: char, other: char| {
        let pair = String::from_iter([one, other]);
        pair.graphemes(true).count() == 1
    };
    let joining: Vec<_> = ('\u{1}'..=char::MAX)
        .filter(|&one| joins(one, '<') || joins('<', one))
        .collect();
    assert!(joining.len() > 2_000, "{}", joining.len());
    for one in joining {
        let markup = format!("{one}<{one}>{one}\"{one}'{one}&{one}");
        let escaped = markdown::escape(&markup);
        assert_eq!(
            escaped,
            format!("{one}&lt;{one}&gt;{one}&quot;{one}&#39;{one}&amp;{one}")
        );
        let text = format!(
            "`{markup}` {one}<b{one} onclick=x{one}>{one} [a](https://h/{one}\"{one}<{one} '{one}\"{one}<{one}') \
             ![{one}\"{one}<{one}](https://h/{one}\"{one})\n\n```\n{markup}\n```\n\n<div>{markup}"
        );
        let html = with_mentions(&text, "https://h");
        has(&html, &format!("<code>{escaped}</code>"));
        let blocks = format!(
            "| {markup} |\n|---|\n| {markup} |\n\n- [x] {markup}\n\n# {markup}\n\n```suggestion\n{markup}\n```"
        );
        let blocks = with_old_lines(&blocks, &[Some(&markup)]);
        for (tag, end) in [
            ("<th>", "</th>"),
            ("<td>", "</td>"),
            (" disabled checked> ", "</li>"),
            ("<h1>", "</h1>"),
            ("<div class=\"del\">", "</div>"),
            ("<div class=\"add\">", "</div>"),
        ] {
            has(&blocks, &format!("{tag}{escaped}{end}"));
        }
        let plain = self::html(&format!("{}{markup}", "> ".repeat(120)));
        assert!(plain.starts_with("<p class=\"plain\">"));
        has(&plain, &escaped);
        for html in [html, blocks, plain] {
            if let Err(error) = only_known_markup(&html) {
                panic!("{error} with {one:?}: {html:?}");
            }
        }
    }
}

/// A marker with nothing behind it on its line is text. comrak takes it for a checkbox.
#[test]
fn task_marker_alone_is_text() {
    for marker in ["[x]", "[X]", "[ ]"] {
        for end in ["", " ", "\n"] {
            let item = format!("<ul><li>{marker}</li>\n</ul>\n");
            assert_eq!(
                html(&format!("- {marker}{end}")),
                item,
                "{marker:?} {end:?}"
            );
        }
    }
    assert_eq!(html("- [x]\n  a"), "<ul><li>[x]\na</li>\n</ul>\n");
    assert_eq!(
        html("- [x]\n\n  more"),
        "<ul><li><p>[x]</p>\n<p>more</p>\n</li>\n</ul>\n"
    );
}

#[test]
fn task_item_may_lie_in_a_quote_or_an_item() {
    let task = "<ul><li><input type=\"checkbox\" disabled checked> a</li>\n</ul>\n";
    assert_eq!(
        html("> - [x] a"),
        format!("<blockquote>{task}</blockquote>\n")
    );
    assert_eq!(html("- - [x] a"), format!("<ul><li>{task}</li>\n</ul>\n"));
}

#[test]
fn nul_becomes_the_replacement_character() {
    assert_eq!(
        html("a\0b `\0` [x](https://h/\0)"),
        "<p>a\u{FFFD}b <code>\u{FFFD}</code> <a href=\"https://h/\u{FFFD}\">x</a></p>\n"
    );
    has_not(&html("[x](java\0script:alert(1))"), "<a");
    has_not(&html(&format!("\0{}", nested("quote", 120))), "\0");
    assert_eq!(
        markdown::suggestions("```suggestion\n\0\n```"),
        [suggestion(0, 0, &["\u{FFFD}"])]
    );
    // What stays is the host's own text.
    assert_eq!(
        markdown::removing_suggestions("\0\n```suggestion\nx\n```"),
        "\0"
    );
}

/// As comrak counts them: also after a lone carriage return.
#[test]
fn removed_lines_are_the_parsers_lines() {
    for (body, kept) in [
        ("a\r```suggestion\rx\r```\rb", "a\rb"),
        ("a\r\n```suggestion\nx\r```\r\nb\r", "a\r\nb\r"),
        ("a\rb\n```suggestion\nx\n```\nc\r\nd", "a\rb\nc\r\nd"),
        ("```suggestion\nx\n```\na\r\n", "a\r\n"),
    ] {
        assert_eq!(markdown::removing_suggestions(body), kept, "{body:?}");
    }
    let untouched = "a suggestion\r\nof \r none\n";
    assert!(matches!(
        markdown::removing_suggestions(untouched),
        Cow::Borrowed(text) if text == untouched
    ));
}

/// Markup that comrak can parse and that no option here turns on.
#[test]
fn syntax_that_is_off_stays_text() {
    for text in [
        "see https://a.b/c and www.a.b and me@a.b",
        "note[^1] and ^[inline]",
        "$x$ and $$y$$",
        "[[wiki]] and [[a|b]]",
        "==mark== ++ins++ ^up^ ||spoiler||",
        ":smile: -- ... a--b",
        "%%comment%% ^block-id",
        "-# small",
        ":::note",
        "text\n: description",
    ] {
        assert_eq!(html(text), format!("<p>{}</p>\n", markdown::escape(text)));
    }
    assert_eq!(
        html("> [!NOTE]\n> a"),
        "<blockquote><p>[!NOTE]\na</p>\n</blockquote>\n"
    );
    assert_eq!(html("---\na: b\n---"), "<hr>\n<h2>a: b</h2>\n");
    assert_eq!(html("__a__"), "<p><strong>a</strong></p>\n");
}

#[test]
fn what_comes_through_a_definition_is_checked_too() {
    let text = "[a][1] ![b][2] [c][3]\n\n[1]: <JAVASCRIPT:x> \"t\"\n[2]: data:x\n[3]: https://h \"\\\"<i>\"";
    assert_eq!(
        html(text),
        "<p>a b <a href=\"https://h\" title=\"&quot;&lt;i&gt;\">c</a></p>\n"
    );
}

#[test]
fn image_text_is_plain() {
    assert_eq!(
        html("![a ~~b~~ *c* `d` <i>\n[e](https://h)](https://h/x)"),
        "<p><img src=\"https://h/x\" alt=\"a b c `d` &lt;i&gt; e\"></p>\n"
    );
    // A picture in a link keeps both checks.
    assert_eq!(
        html("[![a](https://h/x)](javascript:x)"),
        "<p><img src=\"https://h/x\" alt=\"a\"></p>\n"
    );
}

#[test]
fn scheme_is_read_as_a_browser_reads_it() {
    for text in [
        "[x](<java\tscript:x>)",
        "[x](java&#10;script:x)",
        "[x](&#1;javascript:x)",
        "[x](&#x6A;avascript&colon;x)",
        "[x](<  javascript:x>)",
        "[x](javascript&#58;x)",
        "[x](view-source:https://h)",
        "[x](:https://h)",
        "[x](ht\u{200B}tps://h)",
        "[x](#top)",
    ] {
        assert_eq!(html(text), "<p>x</p>\n", "{text:?}");
    }
    // What the check reads is what the page gets.
    assert_eq!(
        html("[x](<&#1;ht&#9;tps://h>)"),
        "<p><a href=\"https://h\">x</a></p>\n"
    );
}

fn on_a_small_stack(check: impl FnOnce() + Send + 'static) {
    let thread = thread::Builder::new().stack_size(512 * 1024);
    thread.spawn(check).unwrap().join().unwrap();
}

#[test]
fn hostile_nesting_fits_a_small_stack() {
    on_a_small_stack(|| {
        let depth = 10_000;
        let mut texts = vec![
            "[".repeat(depth * 10),
            "![".repeat(depth),
            "[a](".repeat(depth),
            format!("{}a{}", "[".repeat(depth), "](https://u)".repeat(depth)),
            "- ".repeat(depth),
            "1. ".repeat(depth),
            "*a **b ".repeat(depth),
            "<b>".repeat(depth),
            "`".repeat(depth),
            "<!--".repeat(depth),
            "<?".repeat(depth),
            "<![CDATA[".repeat(depth),
            format!("a {}", "<!--".repeat(depth)),
            format!("a {}", "<?".repeat(depth)),
            format!("a {}", "<![CDATA[".repeat(depth)),
            "[a](<".repeat(depth),
            format!("{}```suggestion\nx", "> ".repeat(depth)),
        ];
        texts.extend(["quote", "em", "strong", "del", "img"].map(|shape| nested(shape, depth)));
        for text in texts {
            let html = with_mentions(&text, "https://h");
            assert_safe(&html);
            assert!(html.len() <= text.len() * 8 + 100, "{}", &text[..8]);
            markdown::suggestions(&text);
            markdown::removing_suggestions(&text);
        }
    });
}

/// The writer calls itself once for each level.
#[test]
fn deepest_shown_document_fits_a_small_stack() {
    on_a_small_stack(|| {
        // The paragraph and its text are two levels more.
        let shown = html(&nested("quote", 98));
        assert_eq!(shown.matches("<blockquote>").count(), 98);
        assert!(html(&nested("quote", 99)).starts_with("<p class=\"plain\">"));
    });
}

/// 2,000 columns and 4,000 rows would be 8 million cells.
#[test]
fn wide_table_with_short_rows_stays_small() {
    let text = format!(
        "|{}\n|{}\n{}",
        "a|".repeat(2_000),
        "-|".repeat(2_000),
        "|b|\n".repeat(4_000)
    );
    let html = html(&text);
    assert_safe(&html);
    assert_eq!(html.matches("<th>").count(), 2_000);
    let cells = html.matches("<td>").count();
    assert!((4_000..=510_000).contains(&cells), "{cells}");
}

#[test]
fn long_definition_used_often_stays_small() {
    let text = format!(
        "[a]: https://h/{}\n\n{}",
        "b".repeat(20_000),
        "[a] ".repeat(20_000)
    );
    let html = html(&text);
    has(&html, "<a href=\"https://h/bbb");
    assert!(html.len() < 2_000_000);
}

/// Texts put together at random from pieces that mean something somewhere.
#[test]
fn nothing_live_comes_out_of_random_texts() {
    const PIECES: &[&str] = &[
        "<",
        ">",
        "\"",
        "'",
        "&",
        "\\",
        "`",
        "```",
        "~~~",
        "~",
        "*",
        "**",
        "_",
        "[",
        "]",
        "(",
        ")",
        "![",
        "](",
        "[a](https://h/",
        "![a](https://h/",
        "[a](https://h \"",
        "\")",
        "][",
        "]:",
        ":",
        "|",
        "|a|\n|-|\n",
        "\n|-|-|\n",
        "\n",
        "\n\n",
        "\r",
        "\r\n",
        "\t",
        "    ",
        " ",
        "> ",
        "- ",
        "1. ",
        "- [x] ",
        "# ",
        "<!--",
        "-->",
        "<![CDATA[",
        "<?",
        "</",
        "/>",
        "=",
        "@a",
        "@",
        "/",
        "//h",
        "https://h/",
        "javascript:",
        "JaVaScript:",
        "data:text/html,",
        "vbscript:",
        "&#106;",
        "&Tab;",
        "&colon;",
        "&quot;",
        "&lt;",
        "&amp;",
        "<script>",
        "</script>",
        "<img src=x onerror=x>",
        " onclick=x ",
        " style=x ",
        "\" onload=\"x",
        "suggestion",
        "```suggestion\n",
        "```suggestion:-1+2\n",
        "```a\"b\n",
        "\u{600}",
        "\u{301}",
        "\u{200D}",
        "\0",
        "\u{1}",
        "\u{FEFF}",
        "é",
        "a",
        "x y",
        "[a]: javascript:x\n",
        "[a]: https://h \"t\"\n",
        "[a]",
        "[^1]",
        "[^1]: x\n",
        "$",
        "==",
        "||",
        "^",
        ":::",
        "[[",
        "]]",
        "[!NOTE]",
    ];
    // Xorshift: the same texts on each run.
    let mut state = 0x2027_0102_u64;
    let mut next = |below: usize| {
        state ^= state << 13;
        state ^= state >> 7;
        state ^= state << 17;
        (state % below as u64) as usize
    };
    for _ in 0..20_000 {
        let count = 1 + next(14);
        let text: String = (0..count).map(|_| PIECES[next(PIECES.len())]).collect();
        let context = Context {
            mentions_at: Some("https://h"),
            origin: Some("https://h"),
            suggestions_from: &[Some("<b>\"old"), None],
        };
        let html = markdown::html(&text, &context);
        if let Err(error) = only_known_markup(&html) {
            panic!("{error} from {text:?}: {html:?}");
        }
        assert_boxes_are_the_suggestions(&text, &html);
        assert!(markdown::removing_suggestions(&text).len() <= text.len());
    }
}

#[track_caller]
fn assert_safe(html: &str) {
    if let Err(error) = only_known_markup(html) {
        panic!("{error}: {}", html.chars().take(300).collect::<String>());
    }
}

/// Reads HTML without the renderer's help: every tag must be one of these, with these attributes, closed in order, each
/// URL with an allowed scheme, and no character of markup may stand outside a tag.
fn only_known_markup(html: &str) -> Result<(), String> {
    const PAIRS: &str = " blockquote h1 h2 h3 h4 h5 h6 ul ol li p pre code em strong del table thead tbody tr th td div a ";
    const SINGLE: &str = " hr br img input ";
    let is_one_of = |names: &str, name: &str| names.contains(&format!(" {name} "));
    let mut open = Vec::new();
    let mut rest = html;
    while let Some(at) = rest.find(['<', '>', '"', '\'']) {
        if !rest[at..].starts_with('<') {
            return Err(format!("a bare {:?}", &rest[at..at + 1]));
        }
        let (tag, after) = rest[at + 1..].split_once('>').ok_or("an open tag")?;
        rest = after;
        if let Some(name) = tag.strip_prefix('/') {
            if open.pop() != Some(name) {
                return Err(format!("</{name}> out of order"));
            }
            continue;
        }
        let (name, mut attributes) = tag.split_once(' ').unwrap_or((tag, ""));
        if name == "a" && open.contains(&"a") {
            return Err("an anchor in an anchor".into());
        } else if is_one_of(PAIRS, name) {
            open.push(name);
        } else if !is_one_of(SINGLE, name) {
            return Err(format!("<{name}>"));
        }
        while !attributes.is_empty() {
            if name == "input" && ["disabled", "disabled checked"].contains(&attributes) {
                break;
            }
            let (key, value) = attributes.split_once("=\"").ok_or("an attribute")?;
            let (value, after) = value.split_once('"').ok_or("an open value")?;
            attributes = after.strip_prefix(' ').unwrap_or(after);
            let has_scheme = |schemes: &[&str]| {
                let value = value.to_ascii_lowercase();
                schemes.iter().any(|scheme| value.starts_with(scheme))
            };
            let is_allowed = match (name, key) {
                ("a", "href") => has_scheme(&["http:", "https:", "mailto:"]),
                ("img", "src") => has_scheme(&["https:"]),
                ("a" | "img", "title") | ("img", "alt") => true,
                ("a", "class") => value == "mention",
                ("p", "class") => value == "plain",
                ("div", "class") => is_one_of(" suggestion suggestion-head add del ", value),
                ("code", "class") => value.strip_prefix("language-").is_some_and(|language| {
                    let is_name = |byte: u8| byte.is_ascii_alphanumeric() || b"_+-".contains(&byte);
                    language.bytes().all(is_name)
                }),
                ("ol", "start") => value.parse::<u32>().is_ok(),
                ("th" | "td", "align") => is_one_of(" left center right ", value),
                ("input", "type") => value == "checkbox",
                _ => false,
            };
            if !is_allowed {
                return Err(format!("{key}={value:?} on <{name}>"));
            }
        }
    }
    if open.is_empty() {
        Ok(())
    } else {
        Err(format!("still open: {open:?}"))
    }
}
