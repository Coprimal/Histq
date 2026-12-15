// Markdown (a comment or description body from a host that sends no HTML of its own) to an HTML body fragment for the
// app's locked-down page. The text is untrusted, so the HTML is built here from Markdig's tree, never by Markdig's
// HtmlRenderer (which passes raw HTML and URLs through): every text, code and attribute value is escaped, raw HTML shows
// as inert text, a link keeps its anchor only for an http, https or mailto destination, and an image only for an https
// source (else its alt text shows). Tables, strikethrough and task lists are GFM's; a bare URL is not linked (no autolink
// extension), `<https://...>` is. A document that nests deeper than `MaxDepth` (or past Markdig's own limit) shows as its
// escaped source instead. A fenced suggested change (info string `suggestion` or `suggestion:-N+M`, GitHub's and
// GitLab's) shows as a small diff: the lines it replaces in red when the caller knows them, its new lines in green, all
// escaped text.
// Ported from MarkdownHTML.swift at 76522de (cmark-gfm through swift-markdown there, Markdig here). Differences (the
// output ones each have a row in MarkdownHtmlTests):
// - `Escape` replaces per UTF-16 char, not per grapheme: Swift's per-Character loop leaves a markup char that shares a
//   grapheme with its neighbour (a Prepend char before `<`, a combining mark after `"`) unescaped.
// - A single tilde strikes through as in cmark-gfm (Markdig's subscript, drawn as `del`), but a triple tilde run nests
//   two `del` (cmark-gfm leaves it as text).
// - A `|` inside a code span stays in its table cell (cmark-gfm splits the cell there); a delimiter row wider than the
//   header row still makes a table (cmark-gfm keeps the lines as a paragraph). Cells never span (Markdig's pipe tables
//   have none; the Mac turns cmark-gfm's table spans option on).
// - An ordered item indented short of its sibling's content (`1. a` then `  1. b` then `    1. c`) is a sibling item
//   (cmark continues the item's paragraph).
// - `RemovingSuggestions` splits lines at `\n` and keeps a `\r` with its line, so a CRLF body loses its blocks too
//   (Swift's `split` sees `\r\n` as one Character and removes nothing); an unclosed block ends at its last line (cmark
//   may stretch it over the lines after it).
// - The `NestsDeeper` walk is folded into the one parse; Markdig's own nesting limit (128) throwing counts as deeper.
using System.Globalization;
using System.Text;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Histq.Core;

public static class MarkdownHtml
{
    /// <summary>A suggested change of a comment's body: the lines it adds, and how many lines above and below the
    /// comment's own it replaces (GitLab's <c>-N+M</c>; GitHub's plain <c>suggestion</c> replaces the comment's lines:
    /// 0 and 0).</summary>
    public sealed record Suggestion(int Above, int Below, IReadOnlyList<string> Lines)
    {
        public bool Equals(Suggestion? other) =>
            other is not null && Above == other.Above && Below == other.Below && Lines.SequenceEqual(other.Lines);

        public override int GetHashCode() => HashCode.Combine(Above, Below, Lines.Count);
    }

    /// <summary>The deepest node a rendered document may have, counted as cmark counts (the Mac's measured
    /// limit).</summary>
    internal const int MaxDepth = 100;

    /// <summary>GFM as the Mac parses it: pipe tables, strikethrough (single tilde through subscript), task lists; no
    /// bare-URL autolinks, no smart punctuation. Thread-safe.</summary>
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough | EmphasisExtraOptions.Subscript)
        .UseTaskLists()
        .Build();

    private static readonly HashSet<string> LinkSchemes = new(StringComparer.Ordinal) { "http", "https", "mailto" };
    private static readonly HashSet<string> ImageSchemes = new(StringComparer.Ordinal) { "https" };

    /// <summary><paramref name="markdown"/> as an HTML body fragment (no document, style or script).</summary>
    public static string Html(string markdown) => Html(markdown, null);

    /// <summary>
    /// <paramref name="markdown"/> as an HTML body fragment (no document, style or script). <paramref name="mentionsAt"/>:
    /// a web root (<c>https://gitlab.com</c>) under which each <c>@username</c> of the text (not in code or a link) links
    /// to that user's page, as GitLab's own page does; null links none. <paramref name="origin"/>: the host's
    /// <c>https://host[:port]</c>, against which a link to a root-relative path resolves; null keeps such a link as its
    /// text. <paramref name="suggestionsFrom"/>: the text each suggestion block replaces (its old lines), in the
    /// document's order (GitLab's <c>from_content</c>); a block without one shows its new lines only.
    /// </summary>
    public static string Html(
        string markdown, string? mentionsAt, string? origin = null, IReadOnlyList<string?>? suggestionsFrom = null)
    {
        var document = Parse(markdown);
        if (document is null)
            return $"<p class=\"plain\">{Escape(markdown)}</p>\n";
        var renderer = new Renderer(markdown, mentionsAt, origin, suggestionsFrom ?? []);
        renderer.Blocks(document);
        return renderer.Result;
    }

    /// <summary>The suggested changes of <paramref name="markdown"/>, in order: its fenced code blocks whose info string
    /// is <c>suggestion</c> or <c>suggestion:-N+M</c> (none for a document nesting deeper than <see cref="MaxDepth"/>).
    /// </summary>
    public static IReadOnlyList<Suggestion> Suggestions(string markdown) =>
        FindSuggestions(markdown).Select(found => found.Suggestion).ToList();

    /// <summary><paramref name="markdown"/> without its suggestion blocks (their fences and lines, as
    /// <see cref="Suggestions"/> finds them), for a plain-text view that draws them apart.</summary>
    public static string RemovingSuggestions(string markdown)
    {
        var found = FindSuggestions(markdown);
        if (found.Count == 0)
            return markdown;
        var lines = markdown.Split('\n');
        var kept = lines.Where((_, index) => !found.Any(block => block.First <= index && index <= block.Last));
        return string.Join("\n", kept);
    }

    /// <summary>The first word of <paramref name="info"/> as a suggestion's lines above and below: <c>suggestion</c> is
    /// 0 and 0, <c>suggestion:-N+M</c> N and M (ASCII digits only, each up to 4 of them); null for any other info
    /// string.</summary>
    internal static (int Above, int Below)? SuggestionRange(string? info)
    {
        var word = FirstWord(info);
        if (word == "suggestion")
            return (0, 0);
        const string prefix = "suggestion:-";
        if (word is null || !word.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var parts = word[prefix.Length..].Split('+');
        if (parts.Length != 2 || !parts.All(part => part.Length is >= 1 and <= 4 && part.All(char.IsAsciiDigit)))
            return null;
        return (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    /// <summary>A code block's or a host's text as lines, without the empty one after a final line break.</summary>
    internal static IReadOnlyList<string> Lines(string text)
    {
        var lines = text.Split('\n').ToList();
        if (lines[^1].Length == 0)
            lines.RemoveAt(lines.Count - 1);
        return lines;
    }

    /// <summary>
    /// Text for an HTML text node or a quoted attribute value: each UTF-16 char that is <c>&amp;</c>, <c>&lt;</c>,
    /// <c>&gt;</c>, <c>"</c> or <c>'</c> replaced, every other char kept. Per char, unlike the Swift per-Character loop:
    /// a grapheme can hide a markup char (a Prepend char before <c>&lt;</c>, a combining mark after <c>"</c>), which a
    /// per-grapheme match would leave live.
    /// </summary>
    internal static string Escape(string text)
    {
        var result = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            var replacement = character switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&#39;",
                _ => null,
            };
            if (replacement is null)
                result.Append(character);
            else
                result.Append(replacement);
        }

        return result.ToString();
    }

    /// <summary><paramref name="destination"/> as a browser reads it (tabs and line breaks removed, C0 controls and
    /// spaces trimmed) when its scheme is one of <paramref name="schemes"/> (lowercase), else null: a relative URL or
    /// any other scheme is refused.</summary>
    internal static string? AllowedUrl(string? destination, IReadOnlySet<string> schemes)
    {
        if (destination is null)
            return null;
        var url = new string(destination.Where(character => character is not ('\t' or '\n' or '\r')).ToArray())
            .Trim(ControlsAndSpace);
        var colon = url.IndexOf(':', StringComparison.Ordinal);
        return colon >= 0 && schemes.Contains(url[..colon].ToLowerInvariant()) ? url : null;
    }

    private static readonly char[] ControlsAndSpace = Enumerable.Range(0, 0x21).Select(code => (char)code).ToArray();

    /// <summary>
    /// <paramref name="text"/> escaped, each <c>@username</c> in it a link to <paramref name="root"/>/username
    /// (<c>class="mention"</c>). A mention starts the text or follows a character that cannot be in a username or an
    /// email's local part, so <c>a@b.com</c> stays text; a username is GitLab's ASCII letters, digits, <c>_</c>,
    /// <c>.</c> and <c>-</c>, without the trailing <c>.</c> or <c>-</c> that end a sentence; <c>@all</c> and
    /// <c>@here</c> stay text. Walks graphemes as the Mac does (a letter with a combining mark ends a name); the output
    /// is escaped per char.
    /// </summary>
    internal static string LinkingMentions(string text, string root)
    {
        var characters = new List<string>();
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
            characters.Add(enumerator.GetTextElement());

        static bool InName(string character) =>
            character.Length == 1 && (char.IsAsciiLetterOrDigit(character[0]) || character[0] is '_' or '.' or '-');

        var result = new StringBuilder();
        var plain = new StringBuilder();
        var index = 0;
        while (index < characters.Count)
        {
            var character = characters[index];
            var starts = character == "@" && (index == 0 || !(InName(characters[index - 1])
                || characters[index - 1] is "@" or "/" or "+"));
            if (starts)
            {
                var end = index + 1;
                while (end < characters.Count && InName(characters[end]))
                    end++;
                while (end > index + 1 && characters[end - 1] is "." or "-")
                    end--;
                var name = string.Concat(characters.Skip(index + 1).Take(end - index - 1));
                // `@all` and `@here` notify everyone and are nobody's page.
                if (end > index + 1 && !name.Equals("all", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("here", StringComparison.OrdinalIgnoreCase))
                {
                    result.Append(Escape(plain.ToString()));
                    plain.Clear();
                    result.Append($"<a class=\"mention\" href=\"{Escape(root)}/{Escape(name)}\">@{Escape(name)}</a>");
                    index = end;
                    continue;
                }
            }

            plain.Append(character);
            index++;
        }

        return result.Append(Escape(plain.ToString())).ToString();
    }

    /// <summary>The first whitespace-separated word of <paramref name="info"/>, or null.</summary>
    private static string? FirstWord(string? info)
    {
        if (info is null)
            return null;
        var start = 0;
        while (start < info.Length && char.IsWhiteSpace(info[start]))
            start++;
        var end = start;
        while (end < info.Length && !char.IsWhiteSpace(info[end]))
            end++;
        return end > start ? info[start..end] : null;
    }

    /// <summary>A fenced code block's whole info string (Markdig splits it into the first word and the rest).</summary>
    private static string? InfoString(CodeBlock block) => block is FencedCodeBlock fenced
        ? string.IsNullOrEmpty(fenced.Arguments) ? fenced.Info : $"{fenced.Info} {fenced.Arguments}"
        : null;

    /// <summary>A code block's text: each line with its line break, as cmark keeps it.</summary>
    private static string Code(LeafBlock block)
    {
        var code = new StringBuilder();
        for (var index = 0; index < block.Lines.Count; index++)
            code.Append(block.Lines.Lines[index].Slice.ToString()).Append('\n');
        return code.ToString();
    }

    /// <summary>The document Markdig parses from <paramref name="markdown"/>, or null when a node of it is deeper than
    /// <see cref="MaxDepth"/> or Markdig refuses it (its own nesting limit throws). The tree is walked without
    /// recursion; Markdig-only wrappers (a leaf's inline root, a table cell's paragraph) are not counted.</summary>
    private static MarkdownDocument? Parse(string markdown)
    {
        MarkdownDocument document;
        try
        {
            document = Markdown.Parse(markdown, Pipeline);
        }
        catch (ArgumentException)
        {
            // "Markdown elements in the input are too deeply nested": shown as plain text, as any deep document.
            return null;
        }

        var pending = new Stack<(MarkdownObject Node, int Depth)>();
        pending.Push((document, 0));
        while (pending.TryPop(out var entry))
        {
            if (entry.Depth > MaxDepth)
                return null;
            switch (entry.Node)
            {
                case ContainerBlock container:
                    foreach (var child in container)
                        pending.Push((child, entry.Depth + 1));
                    break;
                case LeafBlock { Inline: { } inline } leaf:
                    var depth = leaf is ParagraphBlock && leaf.Parent is TableCell ? entry.Depth : entry.Depth + 1;
                    foreach (var child in inline)
                        pending.Push((child, depth));
                    break;
                case ContainerInline containerInline:
                    foreach (var child in containerInline)
                        pending.Push((child, entry.Depth + 1));
                    break;
            }
        }

        return document;
    }

    /// <summary>A suggestion block and its source lines (0-based, its fences included).</summary>
    private readonly record struct FoundSuggestion(Suggestion Suggestion, int First, int Last);

    private static List<FoundSuggestion> FindSuggestions(string markdown)
    {
        var found = new List<FoundSuggestion>();
        if (!markdown.Contains("suggestion", StringComparison.Ordinal) || Parse(markdown) is not { } document)
            return found;
        foreach (var block in document.Descendants<FencedCodeBlock>())
        {
            if (SuggestionRange(InfoString(block)) is not var (above, below))
                continue;
            // The closing fence ends the span; an unclosed block ends at its last line.
            var last = LineOf(markdown, block.Span.End);
            if (block.Lines.Count > 0)
                last = Math.Max(last, LineOf(markdown, block.Lines.Lines[block.Lines.Count - 1].Position));
            found.Add(new FoundSuggestion(
                new Suggestion(above, below, Lines(Code(block))), LineOf(markdown, block.Span.Start), last));
        }

        return found;
    }

    /// <summary>The 0-based line (split at <c>\n</c>) of <paramref name="offset"/> in <paramref name="text"/>.</summary>
    private static int LineOf(string text, int offset)
    {
        var line = 0;
        for (var index = 0; index < Math.Min(offset, text.Length); index++)
        {
            if (text[index] == '\n')
                line++;
        }

        return line;
    }

    /// <summary>The plain text of an image's description, as swift-markdown's <c>plainText</c> reads it (code keeps its
    /// backticks, a soft break is a space).</summary>
    private static string PlainText(ContainerInline container)
    {
        var text = new StringBuilder();
        foreach (var inline in container)
        {
            text.Append(inline switch
            {
                LiteralInline literal => literal.Content.ToString(),
                HtmlEntityInline entity => entity.Transcoded.ToString(),
                CodeInline code => $"`{code.Content}`",
                HtmlInline html => html.Tag,
                LineBreakInline lineBreak => lineBreak.IsHard ? "\n" : " ",
                AutolinkInline autolink => autolink.Url,
                DelimiterInline delimiter => delimiter.ToLiteral() + PlainText(delimiter),
                ContainerInline nested => PlainText(nested),
                _ => "",
            });
        }

        return text.ToString();
    }

    /// <summary>Whether a task list marker is GFM's checkbox: text after a space or tab follows it, as cmark-gfm
    /// requires (Markdig also takes <c>[x]text</c> and a lone <c>[x]</c>).</summary>
    private static bool IsCheckbox(TaskList task) =>
        task.NextSibling is LiteralInline literal && literal.Content.ToString() is [' ' or '\t', ..];

    private sealed class Renderer(
        string source, string? mentionRoot, string? origin, IReadOnlyList<string?> suggestionsFrom)
    {
        private readonly StringBuilder result = new();

        /// <summary>The suggestion blocks rendered so far, the next one's index in <c>suggestionsFrom</c>.</summary>
        private int suggestionIndex;

        /// <summary>How many links the walk is in: their text links no mentions.</summary>
        private int linkDepth;

        /// <summary>The task marker the current list item drew as its checkbox; any other marker shows as text.</summary>
        private TaskList? drawnTask;

        public string Result => result.ToString();

        public void Blocks(ContainerBlock container)
        {
            foreach (var block in container)
                Block(block);
        }

        private void Block(Block block)
        {
            switch (block)
            {
                case ParagraphBlock paragraph:
                    // A list item's lone paragraph goes without `<p>`, so a tight list is not spaced out by the
                    // paragraph margin (the Mac's rule: it keeps no tight/loose flag).
                    if (paragraph.Parent is ListItemBlock { Count: 1 })
                    {
                        Inlines(paragraph.Inline);
                    }
                    else
                    {
                        result.Append("<p>");
                        Inlines(paragraph.Inline);
                        result.Append("</p>\n");
                    }

                    break;
                case HeadingBlock heading:
                    var tag = $"h{Math.Clamp(heading.Level, 1, 6)}";
                    result.Append($"<{tag}>");
                    Inlines(heading.Inline);
                    result.Append($"</{tag}>\n");
                    break;
                case QuoteBlock quote:
                    Wrap("blockquote", quote);
                    break;
                case ListBlock { IsOrdered: true } ordered:
                    var start = int.TryParse(ordered.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture,
                        out var number) ? number : 1;
                    result.Append(start == 1 ? "<ol>" : $"<ol start=\"{start}\">");
                    Blocks(ordered);
                    result.Append("</ol>\n");
                    break;
                case ListBlock unordered:
                    Wrap("ul", unordered);
                    break;
                case ListItemBlock item:
                    result.Append("<li>");
                    if (item.FirstOrDefault() is ParagraphBlock { Inline.FirstChild: TaskList task } && IsCheckbox(task))
                    {
                        drawnTask = task;
                        result.Append(task.Checked
                            ? "<input type=\"checkbox\" disabled checked> "
                            : "<input type=\"checkbox\" disabled> ");
                    }
                    Blocks(item);
                    result.Append("</li>\n");
                    break;
                case CodeBlock code:
                    CodeBlock(code);
                    break;
                case HtmlBlock html:
                    result.Append($"<p class=\"plain\">{Escape(Code(html))}</p>\n");
                    break;
                case ThematicBreakBlock:
                    result.Append("<hr>\n");
                    break;
                case Table table:
                    Table(table);
                    break;
                case LinkReferenceDefinitionGroup or LinkReferenceDefinition or BlankLineBlock:
                    break;
                case ContainerBlock container:
                    Blocks(container);
                    break;
                case LeafBlock leaf:
                    // Any other leaf (none with this pipeline): its inlines as a paragraph, else its lines as text.
                    if (leaf.Inline is not null)
                    {
                        result.Append("<p>");
                        Inlines(leaf.Inline);
                        result.Append("</p>\n");
                    }
                    else
                    {
                        result.Append($"<p class=\"plain\">{Escape(Code(leaf))}</p>\n");
                    }

                    break;
            }
        }

        private void Wrap(string tag, ContainerBlock container)
        {
            result.Append($"<{tag}>");
            Blocks(container);
            result.Append($"</{tag}>\n");
        }

        private void CodeBlock(CodeBlock block)
        {
            var info = InfoString(block);
            if (SuggestionRange(info) is not null)
            {
                Suggestion(block);
                return;
            }

            // The info string's first word, as a class only when it is a plain language name.
            var language = FirstWord(info) ?? "";
            var isName = language.Length > 0
                && language.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '+' or '-');
            result.Append(isName ? $"<pre><code class=\"language-{language}\">" : "<pre><code>");
            result.Append(Escape(Code(block)));
            result.Append("</code></pre>\n");
        }

        /// <summary>A suggested change as a small diff, GitHub's "Suggested change" box: a title, then each line it
        /// replaces (<c>suggestionsFrom</c>, when known) and each new line, one escaped <c>div</c> per line; fixed class
        /// names only.</summary>
        private void Suggestion(CodeBlock block)
        {
            var old = suggestionIndex < suggestionsFrom.Count ? suggestionsFrom[suggestionIndex] : null;
            suggestionIndex++;
            result.Append("<div class=\"suggestion\"><div class=\"suggestion-head\">Suggested change</div>");
            foreach (var line in old is null ? [] : Lines(old))
                result.Append($"<div class=\"del\">{Escape(line)}</div>");
            foreach (var line in Lines(Code(block)))
                result.Append($"<div class=\"add\">{Escape(line)}</div>");
            result.Append("</div>\n");
        }

        /// <summary>A GFM table: its header row, then a body (empty when it has no rows), each row as wide as the
        /// delimiter row (a short row padded with empty cells, a long one cut).</summary>
        private void Table(Table table)
        {
            var columns = table.ColumnDefinitions.Count;
            result.Append("<table>");
            var rows = table.OfType<TableRow>().ToList();
            foreach (var row in rows.Where(row => row.IsHeader))
            {
                result.Append("<thead><tr>");
                Cells(row, "th", columns, table);
                result.Append("</tr></thead>\n");
            }

            result.Append("<tbody>");
            foreach (var row in rows.Where(row => !row.IsHeader))
            {
                result.Append("<tr>");
                Cells(row, "td", columns, table);
                result.Append("</tr>");
            }

            result.Append("</tbody></table>\n");
        }

        private void Cells(TableRow row, string tag, int columns, Table table)
        {
            for (var index = 0; index < columns; index++)
            {
                result.Append($"<{tag}");
                result.Append(table.ColumnDefinitions[index].Alignment switch
                {
                    TableColumnAlign.Left => " align=\"left\"",
                    TableColumnAlign.Center => " align=\"center\"",
                    TableColumnAlign.Right => " align=\"right\"",
                    _ => "",
                });
                result.Append('>');
                if (index < row.Count && row[index] is TableCell cell)
                {
                    foreach (var block in cell)
                    {
                        if (block is ParagraphBlock paragraph)
                            Inlines(paragraph.Inline);
                        else
                            Block(block);
                    }
                }

                result.Append($"</{tag}>");
            }
        }

        private void Inlines(ContainerInline? container)
        {
            if (container is null)
                return;
            var text = new StringBuilder();
            foreach (var inline in container)
            {
                switch (inline)
                {
                    // Adjacent text joins first, so a mention's start is judged on the whole run.
                    case LiteralInline literal:
                        var content = literal.Content.ToString();
                        text.Append(literal.PreviousSibling is TaskList previous && previous == drawnTask
                            ? content.TrimStart(' ', '\t')
                            : content);
                        continue;
                    case TaskList task when task != drawnTask:
                        text.Append(source, task.Span.Start, task.Span.Length);
                        continue;
                    case HtmlEntityInline entity:
                        text.Append(entity.Transcoded.ToString());
                        continue;
                }

                Text(text);
                Inline(inline);
            }

            Text(text);
        }

        private void Text(StringBuilder text)
        {
            if (text.Length == 0)
                return;
            result.Append(mentionRoot is not null && linkDepth == 0
                ? LinkingMentions(text.ToString(), mentionRoot)
                : Escape(text.ToString()));
            text.Clear();
        }

        private void Inline(Inline inline)
        {
            switch (inline)
            {
                case LineBreakInline lineBreak:
                    result.Append(lineBreak.IsHard ? "<br>\n" : "\n");
                    break;
                case CodeInline code:
                    result.Append($"<code>{Escape(code.Content)}</code>");
                    break;
                case HtmlInline html:
                    result.Append(Escape(html.Tag));
                    break;
                case TaskList:
                    // The marker its list item drew as the checkbox.
                    break;
                case EmphasisInline emphasis:
                    var tag = emphasis.DelimiterChar == '~' ? "del" : emphasis.DelimiterCount >= 2 ? "strong" : "em";
                    result.Append($"<{tag}>");
                    Inlines(emphasis);
                    result.Append($"</{tag}>");
                    break;
                case LinkInline { IsImage: true } image:
                    Image(image);
                    break;
                case LinkInline link:
                    Link(link.Url, link.Title, link);
                    break;
                case AutolinkInline autolink:
                    Link(autolink.IsEmail ? $"mailto:{autolink.Url}" : autolink.Url, null, null, autolink.Url);
                    break;
                case DelimiterInline delimiter:
                    // An unmatched delimiter left in the tree: its text, then its content.
                    result.Append(Escape(delimiter.ToLiteral()));
                    Inlines(delimiter);
                    break;
                case ContainerInline container:
                    Inlines(container);
                    break;
            }
        }

        private void Link(string? destination, string? title, ContainerInline? content, string? text = null)
        {
            // A root-relative path (one `/`, not `//host`) joins the origin; the result is checked as any link is.
            if (origin is not null && destination is not null && destination.StartsWith('/')
                && !destination.StartsWith("//", StringComparison.Ordinal))
            {
                destination = origin + destination;
            }

            var href = AllowedUrl(destination, LinkSchemes);
            if (href is not null)
            {
                result.Append($"<a href=\"{Escape(href)}\"");
                if (!string.IsNullOrEmpty(title))
                    result.Append($" title=\"{Escape(title)}\"");
                result.Append('>');
            }

            linkDepth++;
            if (text is not null)
                result.Append(Escape(text));
            else
                Inlines(content);
            linkDepth--;
            if (href is not null)
                result.Append("</a>");
        }

        private void Image(LinkInline image)
        {
            var alt = PlainText(image);
            if (AllowedUrl(image.Url, ImageSchemes) is not { } src)
            {
                result.Append(Escape(alt));
                return;
            }

            result.Append($"<img src=\"{Escape(src)}\" alt=\"{Escape(alt)}\"");
            if (!string.IsNullOrEmpty(image.Title))
                result.Append($" title=\"{Escape(image.Title)}\"");
            result.Append('>');
        }
    }
}
