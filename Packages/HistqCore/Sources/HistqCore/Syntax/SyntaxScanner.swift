// A per-line tokenizer for syntax colors: the scanner of the Rust core (core/histq-core/src/syntax) with a
// `Language` from `LanguageTable`. Lines are scanned one at a time and a `ScanState` carries open block comments and
// multi-line strings from one line to the next, so a diff or conflict pane can scan only the lines it
// shows (keeping one state per side) and cache the state at each line start.
import Foundation

/// What a token is, for its color.
public enum TokenKind: Sendable, Hashable {
    case keyword
    case string
    case number
    case comment
    case type
    case punctuation
    /// Everything else. The scanner never emits it: the gaps between tokens are plain.
    case plain

    /// By their numbers in the core.
    fileprivate static let numbered: [TokenKind] = [.keyword, .string, .number, .comment, .type, .punctuation, .plain]
}

/// A colored run of one line. `range` is in UTF-16 units from the start of the line, ready for
/// `NSAttributedString` / `NSString` APIs.
public struct SyntaxToken: Sendable, Hashable {
    public let range: NSRange
    public let kind: TokenKind

    public init(range: NSRange, kind: TokenKind) {
        self.range = range
        self.kind = kind
    }
}

/// What is still open at the end of a line: nothing, a block comment or a multi-line string. Start a
/// file with `ScanState()`.
public struct ScanState: Sendable, Hashable {
    /// The core's number for it, valid only for its language; 0: nothing is open.
    var packed: UInt64 = 0

    public init() {}

    init(packed: UInt64) {
        self.packed = packed
    }

    /// The line ended inside a block comment or a multi-line string.
    public var isInsideConstruct: Bool { packed != 0 }
}

public enum SyntaxScanner {
    /// Tokens of one line, without its line break, in order and not overlapping. `state` is the state at
    /// the end of the previous line and becomes the state at the end of this one. A `nil` language
    /// (plain text) gives no tokens.
    public static func scan(
        line: some StringProtocol, state: inout ScanState, language: Language?
    ) -> [SyntaxToken] {
        guard let language else { return [] }
        // The bytes of "syntax.scan" for one line: u64 state, u32 line count, u32 length, then the line. In UTF-16
        // units, so that the line needs no second copy.
        var request: [UInt16] = [0, 0, 0, 0, 1, 0, 0, 0]
        request.append(contentsOf: line.utf16)
        let length = UInt32(request.count - 8)
        request.withUnsafeMutableBytes {
            $0.storeBytes(of: state.packed, as: UInt64.self)
            $0.storeBytes(of: length, toByteOffset: 12, as: UInt32.self)
        }
        return RustCore.must {
            try request.withUnsafeBytes { bytes in
                try RustCore.call(language.scanRequest, bytes) { reply in
                    state.packed = reply.u64(at: 0)
                    return reply.spans(at: 12, count: reply.u32(at: 8)) {
                        SyntaxToken(range: NSRange(location: $0, length: $1), kind: $2)
                    }
                }
            }
        }
    }
}

extension CoreView {
    /// `count` tokens or runs of the byte section from `offset` on, each made from its start, length and kind.
    func spans<Span>(at offset: Int, count: Int, _ make: (Int, Int, TokenKind) -> Span) -> [Span] {
        (0 ..< count).map {
            let span = offset + $0 * 12
            return make(u32(at: span), u32(at: span + 4), TokenKind.numbered[u32(at: span + 8)])
        }
    }
}
