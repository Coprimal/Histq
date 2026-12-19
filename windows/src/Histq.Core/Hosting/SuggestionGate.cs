// Windows: whether Apply suggestion may be offered on a host's suggested change (GitLab's, PrSuggestionMenu.Apply), so
// that what a box shows is exactly what the host commits. A box pairs the comment body's suggestion blocks with the
// host's suggestions by index and shows the host's from_content as its old lines and the block's lines as its new ones
// (the Files tab's PrFilesTab.Suggestions, and the Conversation's MarkdownHtml.Html with suggestionsFrom, escaped in a
// pre-wrap box). The host commits its own to_content, never the block, so a crafted comment could show one change and
// commit another; this fails closed instead: no Apply, and the suggestion is applied on the host's page.
// No Mac counterpart: the Mac at 76522de pairs them by index with no such check (PRFilesTab, PRSuggestionButtons); this
// is Windows-only hardening, the rules the Files tab's box had since 957866e.
using System.Globalization;
using System.Text;

namespace Histq.Core;

public static class SuggestionGate
{
    /// <summary>The most lines a side of a suggested change shows.</summary>
    public const int LinesShown = 200;

    /// <summary>The longest line a suggested change shows.</summary>
    public const int LineLength = 4000;

    /// <summary>
    /// Whether Apply may be offered on <paramref name="comment"/>'s host suggestion <paramref name="index"/>, failing
    /// closed: the body's suggestion blocks pair one for one with the host's suggestions, the host gives both
    /// <c>from_content</c> and <c>to_content</c>, <c>to_content</c>'s lines are the block's, and every line of both
    /// shows in full (<see cref="ShowsInFull"/>). <paramref name="old"/> and <paramref name="new"/>: the lines a caller's
    /// box shows, when it has them; they must then be the host's too. Whether the suggestion is appliable or applied is
    /// the caller's.
    /// </summary>
    public static bool MayApply(
        HostedReviewComment comment, int index, IReadOnlyList<string>? old = null, IReadOnlyList<string>? @new = null)
    {
        ArgumentNullException.ThrowIfNull(comment);
        if (comment.Body is not { } body || index < 0 || index >= comment.Suggestions.Count)
            return false;
        var host = comment.Suggestions[index];
        if (host.FromContent is not { } from || host.ToContent is not { } to)
            return false;
        var blocks = MarkdownHtml.Suggestions(body);
        if (blocks.Count != comment.Suggestions.Count)
            return false;
        var hostOld = HostLines(from);
        var hostNew = HostLines(to);
        return hostNew.SequenceEqual(blocks[index].Lines, StringComparer.Ordinal)
            && (old is null || hostOld.SequenceEqual(old, StringComparer.Ordinal))
            && (@new is null || hostNew.SequenceEqual(@new, StringComparer.Ordinal))
            && ShowsInFull(hostOld) && ShowsInFull(hostNew);
    }

    /// <summary>A host's <c>from_content</c> or <c>to_content</c> as lines: one final line ending ("\r\n", "\r" or
    /// "\n", as GitLab adds the replaced line's) dropped, split at "\n", each line without one final "\r" (a CRLF
    /// file's); so "" is no lines, "\n" one empty line (as MarkdownHtml.Lines) and "a\r\n" one. A "\r" elsewhere in
    /// a line stays, and fails <see cref="MayApply"/>.</summary>
    public static List<string> HostLines(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.Length == 0)
            return [];
        if (content.EndsWith("\r\n", StringComparison.Ordinal))
            content = content[..^2];
        else if (content.EndsWith('\n') || content.EndsWith('\r'))
            content = content[..^1];
        return [.. content.Split('\n').Select(line => line.EndsWith('\r') ? line[..^1] : line)];
    }

    /// <summary><paramref name="line"/> as a suggested change shows it: cut to <see cref="LineLength"/> UTF-16 units
    /// (with "…"), then sanitized between its tabs, the tabs kept. Sanitize also cuts a text element over 64 units (a
    /// stack of combining marks), which is what makes such a line fail <see cref="ShowsInFull"/>.</summary>
    public static string ShownLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var shown = line;
        if (shown.Length > LineLength)
        {
            var end = char.IsHighSurrogate(shown[LineLength - 1]) ? LineLength - 1 : LineLength;
            shown = shown[..end] + "…";
        }

        return string.Join('\t', shown.Split('\t').Select(part => DisplayText.Sanitize(part, LineLength)));
    }

    /// <summary>Whether a suggested change shows every one of <paramref name="lines"/> as it is: at most its
    /// <see cref="LinesShown"/> lines, none cut or changed by DisplayText.Sanitize (tabs aside, which the box shows as
    /// tabs: <see cref="ShownLine"/>), and none holding a character that shows as nothing or as another (format,
    /// control, separator and private-use characters such as zero-width ones and tags; spaces other than " " (no-break,
    /// ideographic, ...); the blank Braille U+2800; lone surrogates; Hangul fillers; variation selectors). Homoglyphs
    /// (a Cyrillic "a" for a Latin one) stay a residual: the box cannot tell them apart. Emoji built with a joiner or a variation selector fail too: no
    /// Apply is better than one on text the box cannot show.</summary>
    private static bool ShowsInFull(List<string> lines) =>
        lines.Count <= LinesShown && lines.All(line =>
            line.Length <= LineLength
            && string.Equals(ShownLine(line), line, StringComparison.Ordinal)
            && !HasLoneSurrogate(line)
            && line.EnumerateRunes().All(Visible));

    /// <summary>Whether <paramref name="line"/> holds a surrogate with no partner (which a rune walk would read as
    /// U+FFFD).</summary>
    private static bool HasLoneSurrogate(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (char.IsHighSurrogate(line[i]) && i + 1 < line.Length && char.IsLowSurrogate(line[i + 1]))
                i++;
            else if (char.IsSurrogate(line[i]))
                return true;
        }

        return false;
    }

    /// <summary>Whether <paramref name="rune"/> shows as itself in a suggested change's line.</summary>
    private static bool Visible(Rune rune)
    {
        var value = rune.Value;
        if (value == '\t')
            return true;
        if (value == 0x2800 || (value != ' ' && Rune.GetUnicodeCategory(rune) == UnicodeCategory.SpaceSeparator))
            return false;
        if (value is 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x034F or 0x180E or 0x17B4 or 0x17B5
            || value is >= 0x180B and <= 0x180F || value is >= 0xFE00 and <= 0xFE0F || value is >= 0xE0100 and <= 0xE01EF)
            return false;
        return Rune.GetUnicodeCategory(rune) is not (UnicodeCategory.Format or UnicodeCategory.Control
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse
            or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned);
    }
}
