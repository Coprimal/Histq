// Markdown (a comment or description body from a host that sends no HTML of its own) to an HTML body fragment for the
// app's locked-down page (`HostedHTMLView`). The text is untrusted. The renderer is the Rust core's
// (histq-core/src/markdown.rs): everything from the text is escaped, raw HTML shows as inert text, a link keeps its anchor
// only for an http, https or mailto destination, and an image only for an https source (else its alt text shows). Tables,
// strikethrough and task lists are GFM's; a bare URL is not linked, `<https://...>` is. A document that nests deeper than
// 100 levels shows as its escaped source instead. A fenced suggested change (info string `suggestion` or
// `suggestion:-N+M`, GitHub's and GitLab's) shows as a small diff: the lines it replaces in red when the caller knows
// them, its new lines in green, all escaped text.
import Foundation

public enum MarkdownHTML {
    /// `markdown` as an HTML body fragment (no document, style or script).
    public static func html(_ markdown: String) -> String { html(markdown, mentionsAt: nil) }

    /// `markdown` as an HTML body fragment (no document, style or script). `mentionsAt`: a web root
    /// (`https://gitlab.com`) under which each `@username` of the text (not in code or a link) links to that user's
    /// page, as GitLab's own page does; nil links none (another host's bodies). `origin`: the host's
    /// `https://host[:port]`, against which a link to a root-relative path (`/group/project/-/…`, GitLab's system
    /// notes) resolves; nil keeps such a link as its text. `suggestionsFrom`: the text each suggestion block replaces
    /// (its old lines), in the document's order (GitLab's `from_content`); a block without one shows its new lines
    /// only.
    public static func html(
        _ markdown: String, mentionsAt mentionRoot: String?, origin: String? = nil, suggestionsFrom: [String?] = []
    ) -> String {
        struct Request: Encodable {
            let text: CoreRequest.Span
            let mentions_at: String?
            let origin: String?
            let suggestions_from: [CoreRequest.Span?]
        }
        var bytes = Data()
        let request = Request(
            text: bytes.add(markdown), mentions_at: mentionRoot, origin: origin,
            suggestions_from: suggestionsFrom.map { old in old.map { bytes.add($0) } })
        return orSource(markdown) {
            try RustCore.call(CoreMessage("markdown.html", request, bytes: bytes)) { $0.text(at: 0, count: $0.bytes.count) }
        }
    }

    /// The HTML of `render`, or `markdown` as its escaped source when the core fails, as the core itself shows what it
    /// cannot parse: a text from a code host never stops the app.
    static func orSource(_ markdown: String, _ render: () throws -> String) -> String {
        (try? render()) ?? "<p class=\"plain\">\(escape(markdown.replacing("\0", with: "\u{FFFD}")))</p>\n"
    }

    /// A suggested change of a comment's body: the lines it adds, and how many lines above and below the comment's
    /// own it replaces (GitLab's `-N+M`; GitHub's plain `suggestion` replaces the comment's lines: 0 and 0).
    public struct Suggestion: Sendable, Equatable, Decodable {
        public var above: Int
        public var below: Int
        public var lines: [String]
    }

    /// The suggested changes of `markdown`, in order: its fenced code blocks whose info string is `suggestion` or
    /// `suggestion:-N+M` (none for a document that nests deeper than 100 levels).
    public static func suggestions(in markdown: String) -> [Suggestion] {
        struct Reply: Decodable { let suggestions: [Suggestion] }
        return call("markdown.suggestions", markdown) { try $0.decode(Reply.self).suggestions } ?? []
    }

    /// `markdown` without its suggestion blocks (their fences and lines, as `suggestions(in:)` finds them), for a
    /// plain-text view that draws them apart.
    public static func removingSuggestions(_ markdown: String) -> String {
        call("markdown.removing_suggestions", markdown) { $0.text(at: 0, count: $0.bytes.count) } ?? markdown
    }

    /// Nil without a call when `markdown` cannot have a suggestion, as most comments (an entity can hide the word), and
    /// when the core fails.
    static func call<R>(_ name: String, _ markdown: String, _ read: (CoreView) throws -> R) -> R? {
        guard markdown.contains("suggestion") || markdown.utf8.contains(UInt8(ascii: "&")) else { return nil }
        return try? RustCore.call(CoreMessage(name, [String: String](), bytes: Data(markdown.utf8)), read)
    }

    /// Escapes text for an HTML text node or a quoted attribute value. By scalar, as an HTML parser reads it: as a
    /// `Character`, a `<` joined to a neighbour (U+0600 in front, a combining mark behind) is not equal to `"<"`.
    public static func escape(_ text: String) -> String {
        var result = ""
        result.reserveCapacity(text.utf8.count)
        for scalar in text.unicodeScalars {
            switch scalar {
            case "&": result += "&amp;"
            case "<": result += "&lt;"
            case ">": result += "&gt;"
            case "\"": result += "&quot;"
            case "'": result += "&#39;"
            default: result.unicodeScalars.append(scalar)
            }
        }
        return result
    }
}
