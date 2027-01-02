// Markdown (a comment or description body from a host that sends no HTML of its own) to an HTML body fragment for the
// app's locked-down page. The text is untrusted. The renderer is the Rust core's (histq-core/src/markdown.rs): everything
// from the text is escaped, raw HTML shows as inert text, a link keeps its anchor only for an http, https or mailto
// destination, and an image only for an https source (else its alt text shows). Tables, strikethrough and task lists are
// GFM's; a bare URL is not linked, `<https://...>` is. A document that nests deeper than 100 levels shows as its escaped
// source instead. A fenced suggested change (info string `suggestion` or `suggestion:-N+M`, GitHub's and GitLab's) shows
// as a small diff: the lines it replaces in red when the caller knows them, its new lines in green, all escaped text.
using System.Text;
using System.Text.Json;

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

    private sealed record Found(Suggestion[] Suggestions);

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
        var section = new ByteSection();
        var request = CoreMessage.Request("markdown.html", new
        {
            text = section.Add(markdown), mentions_at = mentionsAt, origin,
            suggestions_from = suggestionsFrom?.Select(old => old is null ? null : section.Add(old)).ToArray(),
        });
        return CallOr(
            () => NativeCore.Call(request.Json, section.ToArray(), static reply => Encoding.UTF8.GetString(reply.Bytes)),
            () => $"<p class=\"plain\">{Escape(markdown.Replace('\0', '\uFFFD'))}</p>\n");
    }

    /// <summary>The suggested changes of <paramref name="markdown"/>, in order: its fenced code blocks whose info string
    /// is <c>suggestion</c> or <c>suggestion:-N+M</c> (none for a document that nests deeper than 100 levels).</summary>
    public static IReadOnlyList<Suggestion> Suggestions(string markdown) =>
        MayHaveSuggestions(markdown)
            ? CallOr(
                () => NativeCore.Call(
                    """{"markdown.suggestions":{}}"""u8, Encoding.UTF8.GetBytes(markdown),
                    static reply => reply.Decode<Found>().Suggestions),
                () => [])
            : [];

    /// <summary><paramref name="markdown"/> without its suggestion blocks (their fences and lines, as
    /// <see cref="Suggestions"/> finds them), for a plain-text view that draws them apart.</summary>
    public static string RemovingSuggestions(string markdown) =>
        MayHaveSuggestions(markdown)
            ? CallOr(
                () => NativeCore.Call(
                    """{"markdown.removing_suggestions":{}}"""u8, Encoding.UTF8.GetBytes(markdown),
                    static reply => Encoding.UTF8.GetString(reply.Bytes)),
                () => markdown)
            : markdown;

    /// <summary>Saves the call for most comments. An entity can hide the word.</summary>
    private static bool MayHaveSuggestions(string markdown) =>
        markdown.Contains("suggestion", StringComparison.Ordinal) || markdown.Contains('&', StringComparison.Ordinal);

    /// <summary>What <paramref name="call"/> gets from the core, or <paramref name="otherwise"/> when the core fails, as
    /// the core itself does with what it cannot parse: a text from a code host never stops the app.</summary>
    internal static T CallOr<T>(Func<T> call, Func<T> otherwise)
    {
        try
        {
            return call();
        }
        catch (Exception error) when (error is CoreException or JsonException)
        {
            return otherwise();
        }
    }

    /// <summary>
    /// Text for an HTML text node or a quoted attribute value: each UTF-16 char that is <c>&amp;</c>, <c>&lt;</c>,
    /// <c>&gt;</c>, <c>"</c> or <c>'</c> replaced, every other char kept. Per char: a
    /// grapheme can hide a markup char (a Prepend char before <c>&lt;</c>, a combining mark after <c>"</c>), which a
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
}
