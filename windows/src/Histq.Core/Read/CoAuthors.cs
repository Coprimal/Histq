// The co-authors a commit message names in `Co-authored-by: Name <email>` trailers (people, or AI agents that sign
// their commits this way). Only the message's last paragraph is read, as git reads trailers.
// Ported from CoAuthors.swift at ee39bcc.
using System.Globalization;

namespace Histq.Core;

/// <summary>One <c>Co-authored-by</c> trailer: its name (the email when it names none) and email, both raw: sanitize
/// them to show them.</summary>
public sealed record CoAuthor(string Name, string Email);

public static class CoAuthors
{
    /// <summary>The most trailer lines read, and the longest line kept (a hostile message's cap).</summary>
    internal const int MaxTrailerLines = 100, MaxTrailerLineLength = 1000;

    /// <summary>
    /// The co-authors of <paramref name="body"/> (the message without its subject), in order, once each by email (case
    /// ignored), without the commit's author (<paramref name="authorEmail"/>). A line without <c>&lt;email&gt;</c> is
    /// skipped.
    /// </summary>
    public static IReadOnlyList<CoAuthor> Parse(string body, string authorEmail)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(authorEmail);
        var lines = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var end = lines.Length;
        while (end > 0 && IsBlank(lines[end - 1]))
            end--;
        var start = end;
        while (start > 0 && !IsBlank(lines[start - 1]))
            start--;

        var seen = new HashSet<string>(StringComparer.Ordinal) { TrimSpaces(authorEmail).ToLowerInvariant() };
        var result = new List<CoAuthor>();
        foreach (var line in lines[start..Math.Min(end, start + MaxTrailerLines)])
        {
            if (line.Length > MaxTrailerLineLength)
                continue;
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon < 0 || TrimSpaces(line[..colon]).ToLowerInvariant() != "co-authored-by")
                continue;
            var value = line[(colon + 1)..];
            var open = value.LastIndexOf('<');
            var close = value.LastIndexOf('>');
            if (open < 0 || close < 0 || open >= close)
                continue;
            var email = TrimSpaces(value[(open + 1)..close]);
            var name = TrimSpaces(value[..open]);
            if (email.Length == 0 || !seen.Add(email.ToLowerInvariant()))
                continue;
            result.Add(new CoAuthor(name.Length == 0 ? email : name, email));
        }

        return result;
    }

    private static bool IsBlank(string line) => line.All(char.IsWhiteSpace);

    /// <summary>Foundation's <c>trimmingCharacters(in: .whitespaces)</c>: tabs and space separators, never line
    /// ends.</summary>
    private static string TrimSpaces(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsSpace(text[start]))
            start++;
        while (end > start && IsSpace(text[end - 1]))
            end--;
        return text[start..end];

        static bool IsSpace(char c) => c == '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
    }
}
