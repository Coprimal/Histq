// Fuzzy ranking of the command palette's rows, in the Rust core (core/histq-core/src/fuzzy.rs): each
// whitespace-separated keyword must hit one of a row's texts, as the whole text, a prefix, a word start, anywhere, or
// as an in-order abbreviation ("chk" in "checkout"); a row's score is the sum of its keywords' best hits. Synchronous,
// so the app runs it off the main actor.
import Foundation

public enum FuzzyRank {
    /// The query's whitespace-separated terms, lowercased. An empty query has none and matches every row.
    public static func keywords(in query: String) -> [String] {
        struct Reply: Decodable { let keywords: [String] }
        return RustCore.must {
            try RustCore.call(CoreMessage("fuzzy.keywords", ["query": query, "rules": RustCore.textRules])) {
                try $0.decode(Reply.self).keywords
            }
        }
    }

    /// The indices of the rows whose texts every keyword of `query` hits, best total score first, at most `limit`.
    /// On equal scores the shorter first text (the title) wins, as the tighter match ("Checkout develop" before
    /// "Checkout origin/develop"), then the rows' order. `rows` holds each row's search texts, already lowercased. An
    /// empty query returns the first `limit` rows. A cancelled task gets an empty list.
    public static func rank(_ rows: [[String]], query: String, limit: Int) -> [Int] {
        struct Request: Encodable {
            let query: String
            let limit: Int
            let rules = RustCore.textRules
        }
        precondition(limit >= 0, "a negative limit")
        if Task.isCancelled { return [] }
        // Each row: its number of texts, and for each text its length and UTF-8.
        var bytes: [UInt8] = []
        func add(_ number: Int) { withUnsafeBytes(of: UInt32(number)) { bytes.append(contentsOf: $0) } }
        for row in rows {
            add(row.count)
            for var text in row {
                text.withUTF8 {
                    add($0.count)
                    bytes.append(contentsOf: $0)
                }
            }
        }
        // The core cannot be cancelled within the call.
        if Task.isCancelled { return [] }
        let ranked = RustCore.must {
            let request = try CoreMessage("fuzzy.rank", Request(query: query, limit: limit)).json
            return try bytes.withUnsafeBytes {
                try RustCore.call(request, $0) { reply in
                    (0 ..< reply.bytes.count / 4).map { reply.u32(at: $0 * 4) }
                }
            }
        }
        return Task.isCancelled ? [] : ranked
    }

    /// The rank of one keyword in one text, both lowercased, higher for a stronger hit; nil for no hit. Callers compare
    /// scores; the gaps are not a contract.
    public static func score(lowercased needle: String, in haystack: String) -> Int? {
        struct Reply: Decodable { let score: Int? }
        let request = ["word": needle, "text": haystack, "rules": RustCore.textRules]
        return RustCore.must {
            try RustCore.call(CoreMessage("fuzzy.score", request)) { try $0.decode(Reply.self).score }
        }
    }
}
