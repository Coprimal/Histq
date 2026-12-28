// The co-authors a commit message names in `Co-authored-by: Name <email>` trailers (people, or AI agents that sign
// their commits this way). Only the message's last paragraph is read, as git reads trailers. The Rust core
// (core/histq-core/src/authors.rs) reads them.
using System.Text;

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
        var request = CoreMessage.Request(
            "authors.co_authors",
            new
            {
                author_email = authorEmail,
                rules = NativeCore.TextRules,
                max_lines = MaxTrailerLines,
                max_line_length = MaxTrailerLineLength,
            },
            Encoding.UTF8.GetBytes(body));
        return NativeCore.Call(request, reply => reply.Decode<Reply>()).CoAuthors;
    }

    private sealed record Reply(CoAuthor[] CoAuthors);
}
