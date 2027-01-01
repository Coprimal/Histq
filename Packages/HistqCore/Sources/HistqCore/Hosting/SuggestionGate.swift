// Whether Apply suggestion may be offered on a host's suggested change (GitLab's), so that what a box shows is exactly
// what the host commits. A box pairs the comment body's suggestion blocks with the host's suggestions by index and shows
// the host's `from_content` as its old lines and the block's lines as its new ones. The host commits its own
// `to_content`, never the block, so a crafted comment could show one change and commit another; this fails closed
// instead: no Apply, and the suggestion is applied on the host's page. The same rules as Windows' SuggestionGate.cs.

public enum SuggestionGate {
    /// The most lines a side of a suggested change may have.
    static let linesShown = 200
    /// The longest line, in UTF-16 units.
    static let lineLength = 4000
    /// The longest character (a stack of combining marks), in UTF-16 units.
    static let characterLength = 64

    /// Whether Apply may be offered on `comment`'s host suggestion `index`: the body's suggestion blocks pair one for
    /// one with the host's suggestions, the host gives both `fromContent` and `toContent`, `toContent`'s lines are the
    /// block's, and every line of both shows as it is. `old` and `new`: the lines a caller's box shows, when it has
    /// them; they must then be the host's too. Whether the suggestion is appliable or applied is the caller's.
    public static func mayApply(
        _ comment: HostedReviewComment, at index: Int, old: [String]? = nil, new: [String]? = nil
    ) -> Bool {
        guard let body = comment.body, comment.suggestions.indices.contains(index),
              let from = comment.suggestions[index].fromContent, let to = comment.suggestions[index].toContent
        else { return false }
        let blocks = MarkdownHTML.suggestions(in: body)
        guard blocks.count == comment.suggestions.count else { return false }
        let hostOld = hostLines(from)
        let hostNew = hostLines(to)
        return areSame(hostNew, blocks[index].lines)
            && old.map { areSame(hostOld, $0) } ?? true
            && new.map { areSame(hostNew, $0) } ?? true
            && showsInFull(hostOld) && showsInFull(hostNew)
    }

    /// A host's `from_content` or `to_content` as lines: one final line ending (`\r\n`, `\r` or `\n`) dropped, split at
    /// `\n`, each line without one final `\r` (a CRLF file's); so "" is no lines and "\n" one empty line. A `\r`
    /// elsewhere in a line stays, and fails `mayApply`. By scalar: `\r\n` is one `Character`.
    public static func hostLines(_ content: String) -> [String] {
        var scalars = content.unicodeScalars[...]
        guard !scalars.isEmpty else { return [] }
        if scalars.last == "\n" {
            scalars.removeLast()
            if scalars.last == "\r" { scalars.removeLast() }
        } else if scalars.last == "\r" {
            scalars.removeLast()
        }
        return scalars.split(separator: "\n", omittingEmptySubsequences: false).map { line in
            String(line.last == "\r" ? line.dropLast() : line)
        }
    }

    /// Scalar by scalar: `==` also takes two spellings of one accented letter as equal.
    private static func areSame(_ lines: [String], _ others: [String]) -> Bool {
        lines.count == others.count && zip(lines, others).allSatisfy { $0.unicodeScalars.elementsEqual($1.unicodeScalars) }
    }

    /// Whether a box shows every one of `lines` as it is: not too many, none too long, and none with a character that
    /// shows as nothing or as another one. Letters that look alike (a Cyrillic "a") stay a residual. Emoji built with a
    /// joiner or a variation selector fail too: no Apply is better than one on text the box cannot show.
    private static func showsInFull(_ lines: [String]) -> Bool {
        lines.count <= linesShown && lines.allSatisfy { line in
            line.utf16.count <= lineLength && line.unicodeScalars.allSatisfy(isVisible)
                && line.allSatisfy { $0.utf16.count <= characterLength }
        }
    }

    private static func isVisible(_ scalar: Unicode.Scalar) -> Bool {
        switch scalar.value {
        case 0x09, 0x20: return true
        // Blank Braille, Hangul fillers, the grapheme joiner, Khmer inherent vowels, variation selectors.
        case 0x2800, 0x115F, 0x1160, 0x3164, 0xFFA0, 0x034F, 0x17B4, 0x17B5, 0x180B...0x180F, 0xFE00...0xFE0F,
             0xE0100...0xE01EF:
            return false
        default: break
        }
        switch scalar.properties.generalCategory {
        case .spaceSeparator, .lineSeparator, .paragraphSeparator, .format, .control, .privateUse, .surrogate, .unassigned:
            return false
        default: return true
        }
    }
}
