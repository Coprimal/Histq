//! Markdown from a code host (a comment or a description that comes without HTML of its own) as the HTML of a page's body.
//!
//! The text is a stranger's. comrak only parses it; the HTML is built here, and only from the nodes that `Writer` names:
//! all text, code and attribute values are escaped, raw HTML shows as text, a link keeps its anchor only to http, https or
//! mailto, and an image only from https, else its description shows. What nests deeper than `MAX_DEPTH`, or makes the
//! parser panic, shows as its escaped source.
//!
//! GFM's tables, strikethrough and task lists are on. A bare URL is no link, `<https://...>` is one. A suggested change
//! (a fenced block with the info string `suggestion` or `suggestion:-N+M`, as GitHub and GitLab write it) shows as a small
//! diff.

use std::borrow::Cow;
use std::fmt::Write;
use std::ops::RangeInclusive;
use std::panic::{self, AssertUnwindSafe};

use comrak::arena_tree::NodeEdge;
use comrak::nodes::{ListType, NodeCodeBlock, NodeLink, NodeTaskItem, NodeValue, TableAlignment};
use comrak::{Arena, Node, Options, parse_document};
use unicode_segmentation::UnicodeSegmentation;

/// How deep a node may lie in a document that is shown. `Writer` calls itself once for each level.
const MAX_DEPTH: usize = 100;

/// What the HTML of a text needs from around it.
#[derive(Clone, Copy, Default)]
pub struct Context<'a> {
    /// A web root (`https://gitlab.com`) under which each `@username` links to that user's page, except in code and links.
    pub mentions_at: Option<&'a str>,
    /// The code host's `https://host[:port]`, which a link to `/path` is joined to. Without it such a link is only text.
    pub origin: Option<&'a str>,
    /// For each suggested change, in the order of the text, the text that it replaces.
    pub suggestions_from: &'a [Option<&'a str>],
}

/// A suggested change: its lines, and how many lines above and below the comment's own they replace too.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Suggestion {
    pub above: u16,
    pub below: u16,
    pub lines: Vec<String>,
}

/// `markdown` as HTML for the body of a page, without a document, a style or a script.
pub fn html(markdown: &str, context: &Context) -> String {
    or_source(markdown, |root| {
        let mut writer = Writer {
            context,
            html: String::with_capacity(markdown.len() * 2),
            links: 0,
            is_in_anchor: false,
            suggestions: 0,
        };
        writer.children(root);
        writer.html
    })
}

/// What `write` makes of the document, else the escaped source.
fn or_source(markdown: &str, write: impl FnOnce(Node<'_>) -> String) -> String {
    let markdown = without_nul(markdown);
    with_document(&markdown, write).unwrap_or_else(|| plain(&markdown))
}

/// The suggested changes of `markdown` in their order, none when it nests too deep.
pub fn suggestions(markdown: &str) -> Vec<Suggestion> {
    let found = found_suggestions(markdown).into_iter();
    found.map(|(suggestion, _)| suggestion).collect()
}

/// `markdown` without the lines of its suggested changes, for a view that shows those apart. Every other line keeps its
/// own end.
pub fn removing_suggestions(markdown: &str) -> Cow<'_, str> {
    let found = found_suggestions(markdown);
    if found.is_empty() {
        return markdown.into();
    }
    let mut found = found.into_iter().map(|(_, lines)| lines).peekable();
    let mut kept = String::with_capacity(markdown.len());
    let mut end = "";
    for (number, (line, line_end)) in (1..).zip(source_lines(markdown)) {
        // Both go forward only: there can be as many changes as lines.
        while found.next_if(|lines| *lines.end() < number).is_some() {}
        if !found.peek().is_some_and(|lines| lines.contains(&number)) {
            kept.push_str(end);
            kept.push_str(line);
            end = line_end;
        }
    }
    kept.into()
}

/// `text` for a text node or a quoted attribute value.
pub fn escape(text: &str) -> String {
    let mut html = String::with_capacity(text.len());
    push_escaped(&mut html, text);
    html
}

fn push_escaped(html: &mut String, text: &str) {
    for character in text.chars() {
        match character {
            '&' => html.push_str("&amp;"),
            '<' => html.push_str("&lt;"),
            '>' => html.push_str("&gt;"),
            '"' => html.push_str("&quot;"),
            '\'' => html.push_str("&#39;"),
            _ => html.push(character),
        }
    }
}

fn plain(text: &str) -> String {
    format!("<p class=\"plain\">{}</p>\n", escape(text))
}

/// As CommonMark asks for. comrak keeps the character.
fn without_nul(markdown: &str) -> Cow<'_, str> {
    if markdown.contains('\0') {
        markdown.replace('\0', "\u{FFFD}").into()
    } else {
        markdown.into()
    }
}

// MARK: - Parsing

/// Each option by name, also those that are off: a new default of comrak must not let in syntax that `Writer` was not
/// written for. Not here: `grid_table`, `shortcodes`, `phoenix_heex` and the four `..._attributes`, which exist only with
/// features of comrak that `Cargo.toml` leaves out. Its `render` options are for its own writers, which nothing calls.
fn options() -> Options<'static> {
    let mut options = Options::default();

    let on = &mut options.extension;
    on.table = true;
    on.strikethrough = true;
    on.tasklist = true;

    let off = &mut options.extension;
    off.autolink = false;
    off.superscript = false;
    off.header_id_prefix = None;
    off.header_id_prefix_in_href = false;
    off.footnotes = false;
    off.inline_footnotes = false;
    off.description_lists = false;
    off.front_matter_delimiter = None;
    off.multiline_block_quotes = false;
    off.alerts = false;
    off.ofm_callouts = false;
    off.math_dollars = false;
    off.math_dollars_block = false;
    off.math_latex = false;
    off.math_latex_block = false;
    off.math_code = false;
    off.wikilinks_title_after_pipe = false;
    off.wikilinks_title_before_pipe = false;
    off.wikilinks_ignore_embeds = false;
    off.underline = false;
    off.subscript = false;
    off.spoiler = false;
    off.greentext = false;
    off.ofm_comments = false;
    off.ofm_block_ids = false;
    off.image_url_rewriter = None;
    off.link_url_rewriter = None;
    off.cjk_friendly_emphasis = false;
    off.subtext = false;
    off.highlight = false;
    off.insert = false;
    off.block_directive = false;

    let parse = &mut options.parse;
    parse.smart = false;
    parse.default_info_string = None;
    parse.relaxed_tasklist_matching = false;
    parse.tasklist_in_table = false;
    parse.relaxed_autolinks = false;
    parse.ignore_setext = false;
    parse.broken_link_callback = None;
    parse.leave_footnote_definitions = false;
    parse.leave_link_reference_definitions = false;
    parse.escaped_char_spans = false;
    parse.sourcepos_chars = false;
    parse.ignore_empty_links = false;
    // The one of `render` that changes the tree too.
    options.render.escaped_char_spans = false;
    options
}

/// What `read` makes of the document, or `None` when it nests too deep.
fn with_document<T>(markdown: &str, read: impl FnOnce(Node<'_>) -> T) -> Option<T> {
    // comrak overlooks a last line that is empty but for the `> ` or the indent of its block.
    let end = if markdown.ends_with(['\n', '\r']) {
        ""
    } else {
        "\n"
    };
    let markdown = format!("{markdown}{end}");
    contained(|| {
        let arena = Arena::new();
        let root = parse_document(&arena, &markdown, &options());
        (!is_too_deep(root)).then(|| read(root))
    })
}

/// A panic in the parser is a `None`: a text from a code host must not end the app.
fn contained<T>(body: impl FnOnce() -> Option<T>) -> Option<T> {
    panic::catch_unwind(AssertUnwindSafe(body)).ok().flatten()
}

/// Walks the tree without calling itself, before anything that does.
fn is_too_deep(root: Node<'_>) -> bool {
    let mut depth = 0;
    root.traverse().any(|edge| {
        match edge {
            // The root itself is at 0.
            NodeEdge::Start(_) => depth += 1,
            NodeEdge::End(_) => depth -= 1,
        }
        depth > MAX_DEPTH + 1
    })
}

// MARK: - Suggested changes

/// Each with its lines in the source, counted from 1, its fences among them.
fn found_suggestions(markdown: &str) -> Vec<(Suggestion, RangeInclusive<usize>)> {
    // The word can be written with entities.
    if !markdown.contains("suggestion") && !markdown.contains('&') {
        return Vec::new();
    }
    let found = with_document(&without_nul(markdown), |root| {
        let blocks = root.descendants().filter_map(|node| {
            let ast = node.data();
            let NodeValue::CodeBlock(code) = &ast.value else {
                return None;
            };
            let (above, below) = suggestion_range(code)?;
            let lines: Vec<_> = lines(&code.literal).map(str::to_string).collect();
            let first = ast.sourcepos.start.line;
            let last = if code.closed {
                ast.sourcepos.end.line
            } else {
                // comrak leaves out the empty lines at its end.
                first + lines.len()
            };
            let suggestion = Suggestion {
                above,
                below,
                lines,
            };
            Some((suggestion, first..=last))
        });
        blocks.collect()
    });
    found.unwrap_or_default()
}

/// How many lines above and below a suggested change replaces: 0 and 0 for `suggestion`, N and M for
/// `suggestion:-N+M`, each of up to 4 digits. `None` for other code.
fn suggestion_range(code: &NodeCodeBlock) -> Option<(u16, u16)> {
    let word = code.info.split_whitespace().next()?;
    if word == "suggestion" {
        return Some((0, 0));
    }
    let (above, below) = word.strip_prefix("suggestion:-")?.split_once('+')?;
    let number = |digits: &str| {
        let is_number =
            (1..=4).contains(&digits.len()) && digits.bytes().all(|byte| byte.is_ascii_digit());
        is_number.then(|| digits.parse().ok()).flatten()
    };
    Some((number(above)?, number(below)?))
}

/// Without the empty one behind a last line break.
fn lines(text: &str) -> impl Iterator<Item = &str> {
    let text = text
        .strip_suffix('\n')
        .or((!text.is_empty()).then_some(text));
    text.into_iter().flat_map(|text| text.split('\n'))
}

/// Each line with its end, split where comrak counts a new line: at `\n`, `\r\n` and `\r`.
fn source_lines(text: &str) -> Vec<(&str, &str)> {
    let mut lines = Vec::new();
    let mut rest = text;
    while let Some(at) = rest.find(['\n', '\r']) {
        let length = if rest[at..].starts_with("\r\n") { 2 } else { 1 };
        lines.push((&rest[..at], &rest[at..at + length]));
        rest = &rest[at + length..];
    }
    lines.push((rest, ""));
    lines
}

// MARK: - Links

/// `url` as a browser reads it, when its scheme is one of `schemes`. A relative one is refused too.
fn allowed_url(url: &str, schemes: &[&str]) -> Option<String> {
    let url = url.replace(['\t', '\n', '\r'], "");
    let url = url.trim_matches(|character| character <= ' ');
    let (scheme, _) = url.split_once(':')?;
    if first_character(&url[scheme.len()..]) != Some(":") {
        return None;
    }
    let is_allowed = schemes
        .iter()
        .any(|allowed| scheme.eq_ignore_ascii_case(allowed));
    is_allowed.then(|| url.to_string())
}

/// As a reader sees it: a combining mark belongs to the `/` or `:` in front of it, which is then none.
fn first_character(text: &str) -> Option<&str> {
    text.graphemes(true).next()
}

/// Whether `url` is a path from the root of its host. `//host` names another host.
fn is_root_path(url: &str) -> bool {
    first_character(url) == Some("/") && first_character(&url[1..]) != Some("/")
}

/// Whether a character, as a reader sees one, can be in a username of GitLab.
fn is_in_name(character: &str) -> bool {
    matches!(character.as_bytes(), [byte] if byte.is_ascii_alphanumeric() || b"_.-".contains(byte))
}

/// `text` with a link for each `@username`. That starts the text, or follows what can be neither in a username nor in
/// the front part of an email. The `.` or `-` that ends a sentence is not in the name.
fn push_mentions(html: &mut String, text: &str, root: &str) {
    let mut before = "";
    let mut plain = 0;
    let mut characters = text.grapheme_indices(true).peekable();
    while let Some((at, character)) = characters.next() {
        let can_start = !is_in_name(before) && !matches!(before, "@" | "/" | "+");
        before = character;
        if character != "@" || !can_start {
            continue;
        }
        let start = at + 1;
        let mut end = start;
        while let Some((at, character)) = characters.next_if(|(_, next)| is_in_name(next)) {
            before = character;
            end = at + 1;
        }
        let name = text[start..end].trim_end_matches(['.', '-']);
        // These notify everyone and are nobody's page.
        let is_everyone = ["all", "here"]
            .iter()
            .any(|everyone| name.eq_ignore_ascii_case(everyone));
        if name.is_empty() || is_everyone {
            continue;
        }
        push_escaped(html, &text[plain..at]);
        html.push_str("<a class=\"mention\" href=\"");
        push_escaped(html, root);
        html.push('/');
        push_escaped(html, name);
        html.push_str("\">@");
        push_escaped(html, name);
        html.push_str("</a>");
        plain = start + name.len();
    }
    push_escaped(html, &text[plain..]);
}

// MARK: - The HTML

struct Writer<'a> {
    context: &'a Context<'a>,
    html: String,
    /// How many links the walk is in.
    links: usize,
    /// Whether one of them has its anchor.
    is_in_anchor: bool,
    /// How many suggested changes are written.
    suggestions: usize,
}

impl Writer<'_> {
    fn children(&mut self, node: Node<'_>) {
        for child in node.children() {
            self.node(child);
        }
    }

    fn node(&mut self, node: Node<'_>) {
        let ast = node.data();
        match &ast.value {
            NodeValue::Paragraph => self.paragraph(node, "", !is_all_of_an_item(node)),
            NodeValue::Heading(heading) => {
                let tag = ["h1", "h2", "h3", "h4", "h5", "h6"]
                    [usize::from(heading.level.clamp(1, 6)) - 1];
                self.block(tag, node);
            }
            NodeValue::BlockQuote => self.block("blockquote", node),
            NodeValue::List(list) => match list.list_type {
                ListType::Bullet => self.block("ul", node),
                ListType::Ordered => {
                    match list.start {
                        1 => self.html.push_str("<ol>"),
                        start => self.write(format_args!("<ol start=\"{start}\">")),
                    }
                    self.children(node);
                    self.html.push_str("</ol>\n");
                }
            },
            NodeValue::Item(_) => {
                self.html.push_str("<li>");
                self.children(node);
                self.html.push_str("</li>\n");
            }
            NodeValue::TaskItem(task) => self.task(node, task),
            NodeValue::CodeBlock(code) => self.code(code),
            NodeValue::HtmlBlock(block) => {
                let raw = &block.literal;
                let end = if raw.ends_with('\n') { "" } else { "\n" };
                self.html.push_str(&plain(&format!("{raw}{end}")));
            }
            NodeValue::ThematicBreak(_) => self.html.push_str("<hr>\n"),
            NodeValue::Table(table) => self.table(node, &table.alignments),

            NodeValue::Text(text) => self.text(text),
            NodeValue::SoftBreak => self.html.push('\n'),
            NodeValue::LineBreak => self.html.push_str("<br>\n"),
            NodeValue::Code(code) => {
                self.html.push_str("<code>");
                push_escaped(&mut self.html, &code.literal);
                self.html.push_str("</code>");
            }
            NodeValue::HtmlInline(raw) => push_escaped(&mut self.html, raw),
            NodeValue::Emph(_) => self.inline("em", node),
            NodeValue::Strong(_) => self.inline("strong", node),
            NodeValue::Strikethrough(_) => self.inline("del", node),
            NodeValue::Link(link) => self.link(node, link),
            NodeValue::Image(image) => self.image(node, image),

            // Nothing else comes with these options. The text in it, if any, and none of its own.
            _ => self.children(node),
        }
    }

    fn write(&mut self, text: std::fmt::Arguments) {
        self.html.write_fmt(text).expect("a string takes all");
    }

    fn inline(&mut self, tag: &str, node: Node<'_>) {
        self.write(format_args!("<{tag}>"));
        self.children(node);
        self.write(format_args!("</{tag}>"));
    }

    fn block(&mut self, tag: &str, node: Node<'_>) {
        self.inline(tag, node);
        self.html.push('\n');
    }

    /// `start` is text in front of its own.
    fn paragraph(&mut self, node: Node<'_>, start: &str, has_tag: bool) {
        if has_tag {
            self.html.push_str("<p>");
        }
        self.html.push_str(start);
        self.children(node);
        if has_tag {
            self.html.push_str("</p>\n");
        }
    }

    fn task(&mut self, node: Node<'_>, task: &NodeTaskItem) {
        let (checkbox, marker) = match task.symbol {
            None => ("<input type=\"checkbox\" disabled> ", "[ ]"),
            Some('X') => ("<input type=\"checkbox\" disabled checked> ", "[X]"),
            Some(_) => ("<input type=\"checkbox\" disabled checked> ", "[x]"),
        };
        self.html.push_str("<li>");
        // The paragraph that the marker starts. comrak has removed it when it held nothing else.
        let paragraph = node.first_child().filter(|first| {
            let first = first.data();
            matches!(first.value, NodeValue::Paragraph)
                && first.sourcepos.start.line == task.symbol_sourcepos.start.line
        });
        let has_text = paragraph.and_then(|paragraph| paragraph.first_child());
        let has_text = has_text.is_some_and(|first| {
            !matches!(
                first.data().value,
                NodeValue::SoftBreak | NodeValue::LineBreak
            )
        });
        if has_text {
            self.html.push_str(checkbox);
            self.children(node);
        } else {
            // With nothing behind it on its line, the marker is text, and a paragraph of its own if comrak removed that.
            match paragraph {
                Some(paragraph) => {
                    self.paragraph(paragraph, marker, !is_all_of_an_item(paragraph));
                }
                None if node.first_child().is_some() => {
                    self.write(format_args!("<p>{marker}</p>\n"));
                }
                None => self.html.push_str(marker),
            }
            for child in node.children().skip(usize::from(paragraph.is_some())) {
                if matches!(child.data().value, NodeValue::Paragraph) {
                    self.paragraph(child, "", true);
                } else {
                    self.node(child);
                }
            }
        }
        self.html.push_str("</li>\n");
    }

    fn code(&mut self, code: &NodeCodeBlock) {
        if suggestion_range(code).is_some() {
            return self.suggestion(code);
        }
        let language = code.info.split_whitespace().next().unwrap_or_default();
        let is_name = |byte: u8| byte.is_ascii_alphanumeric() || b"_+-".contains(&byte);
        if !language.is_empty() && language.bytes().all(is_name) {
            self.write(format_args!("<pre><code class=\"language-{language}\">"));
        } else {
            self.html.push_str("<pre><code>");
        }
        push_escaped(&mut self.html, &code.literal);
        self.html.push_str("</code></pre>\n");
    }

    fn suggestion(&mut self, code: &NodeCodeBlock) {
        let old = self.context.suggestions_from.get(self.suggestions);
        self.suggestions += 1;
        self.html.push_str(
            "<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change</div>",
        );
        for line in lines(old.copied().flatten().unwrap_or_default()) {
            self.changed_line("del", line);
        }
        for line in lines(&code.literal) {
            self.changed_line("add", line);
        }
        self.html.push_str("</div>\n");
    }

    fn changed_line(&mut self, class: &str, line: &str) {
        self.write(format_args!("<div class=\"{class}\">"));
        push_escaped(&mut self.html, line);
        self.html.push_str("</div>");
    }

    /// comrak gives each row as many cells as the header has.
    fn table(&mut self, table: Node<'_>, alignments: &[TableAlignment]) {
        self.html.push_str("<table>");
        let mut rows = table.children();
        if let Some(header) = rows.next() {
            self.html.push_str("<thead><tr>");
            self.cells(header, "th", alignments);
            self.html.push_str("</tr></thead>\n");
        }
        self.html.push_str("<tbody>");
        for row in rows {
            self.html.push_str("<tr>");
            self.cells(row, "td", alignments);
            self.html.push_str("</tr>");
        }
        self.html.push_str("</tbody></table>\n");
    }

    fn cells(&mut self, row: Node<'_>, tag: &str, alignments: &[TableAlignment]) {
        for (cell, alignment) in row.children().zip(alignments) {
            let align = match alignment {
                TableAlignment::None => "",
                TableAlignment::Left => " align=\"left\"",
                TableAlignment::Center => " align=\"center\"",
                TableAlignment::Right => " align=\"right\"",
            };
            self.write(format_args!("<{tag}{align}>"));
            self.children(cell);
            self.write(format_args!("</{tag}>"));
        }
    }

    fn text(&mut self, text: &str) {
        match self.context.mentions_at {
            Some(root) if self.links == 0 => push_mentions(&mut self.html, text, root),
            _ => push_escaped(&mut self.html, text),
        }
    }

    fn attribute(&mut self, name: &str, value: &str) {
        self.write(format_args!(" {name}=\""));
        push_escaped(&mut self.html, value);
        self.html.push('"');
    }

    fn link(&mut self, node: Node<'_>, link: &NodeLink) {
        let url = match self.context.origin {
            Some(origin) if is_root_path(&link.url) => format!("{origin}{}", link.url),
            _ => link.url.clone(),
        };
        // HTML has no anchor in an anchor, but Markdown has `<https://a>` in the text of a link.
        let href = allowed_url(&url, &["http", "https", "mailto"]).filter(|_| !self.is_in_anchor);
        if let Some(href) = &href {
            self.is_in_anchor = true;
            self.html.push_str("<a");
            self.attribute("href", href);
            if !link.title.is_empty() {
                self.attribute("title", &link.title);
            }
            self.html.push('>');
        }
        self.links += 1;
        self.children(node);
        self.links -= 1;
        if href.is_some() {
            self.is_in_anchor = false;
            self.html.push_str("</a>");
        }
    }

    fn image(&mut self, node: Node<'_>, image: &NodeLink) {
        let description = plain_text(node);
        let Some(source) = allowed_url(&image.url, &["https"]) else {
            return push_escaped(&mut self.html, &description);
        };
        self.html.push_str("<img");
        self.attribute("src", &source);
        self.attribute("alt", &description);
        if !image.title.is_empty() {
            self.attribute("title", &image.title);
        }
        self.html.push('>');
    }
}

/// A list item with nothing but one paragraph shows it without `<p>`, so that its margins do not pull the list apart.
fn is_all_of_an_item(paragraph: Node<'_>) -> bool {
    let in_item = paragraph.parent().is_some_and(|parent| {
        matches!(
            parent.data().value,
            NodeValue::Item(_) | NodeValue::TaskItem(_)
        )
    });
    in_item && paragraph.previous_sibling().is_none() && paragraph.next_sibling().is_none()
}

/// What stands in `node`, without its markup. Code keeps its backticks.
fn plain_text(node: Node<'_>) -> String {
    let mut plain = String::new();
    for node in node.descendants() {
        match &node.data().value {
            NodeValue::Text(text) => plain.push_str(text),
            NodeValue::Code(code) => plain.extend(["`", &code.literal, "`"]),
            NodeValue::HtmlInline(raw) => plain.push_str(raw),
            NodeValue::SoftBreak => plain.push(' '),
            NodeValue::LineBreak => plain.push('\n'),
            _ => {}
        }
    }
    plain
}

#[cfg(test)]
mod tests {
    use super::{contained, or_source};

    #[test]
    fn a_panic_of_the_parser_is_no_document() {
        assert_eq!(contained(|| Some(1)), Some(1));
        assert_eq!(contained::<u8>(|| panic!("as the parser would")), None);
    }

    #[test]
    fn a_panic_while_writing_shows_the_escaped_source() {
        let source = "**a** \0<script>alert('\u{600}\"')</script>";
        let html = or_source(source, |_| panic!("as the writer would"));
        let escaped = "**a** \u{FFFD}&lt;script&gt;alert(&#39;\u{600}&quot;&#39;)&lt;/script&gt;";
        assert_eq!(html, format!("<p class=\"plain\">{escaped}</p>\n"));
    }
}
