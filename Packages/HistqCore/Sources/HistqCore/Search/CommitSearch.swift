// The graph's commit search (⌘F): which commits of the log a query finds, by message, subject and body (every word of
// the query, in any order; case- and diacritic-insensitive; spaces, line breaks, "-", "_" and "/" alike) or, for a query
// of 4 or more hex characters, by any part of the hash. The Rust core (core/histq-core/src/commit_search.rs) does the
// work: it folds the messages once into one buffer (`Index`, built once per log), and each query is a scan of it.
// Synchronous, so the app runs it off the main actor.
import Foundation

public enum CommitSearch {
    /// The shortest query that also matches part of a hash: shorter hex strings hit too many messages' words and hashes.
    public static let minimumHashPrefix = 4

    /// A log's messages (subject and body) folded (lowercase, no diacritics, each run of separators one space), and its
    /// hashes, in the core. Build it once per log snapshot, off the main actor. A copy shares them, and searches can run
    /// at the same time.
    public struct Index: Sendable {
        /// The core's search; nil when the build was cancelled.
        fileprivate let search: CoreHandle?

        /// The commits indexed.
        public let count: Int

        /// The most commits of one call to the core, which cannot be cancelled.
        private static let chunkSize = 4096
        /// The most bytes of the messages of one call. A longer message goes alone.
        private static let chunkBytes = 1 << 22

        /// Indexes `commits`. A cancelled task gets an empty index.
        public init(_ commits: [Commit]) {
            struct NewSearch: Decodable { let handle: UInt64 }
            struct Added: Decodable { let len: Int, truncated: Bool }
            let search = RustCore.must {
                try RustCore.call(CoreMessage("search.new", ["rules": RustCore.textRules])) {
                    try CoreHandle($0.decode(NewSearch.self).handle)
                }
            }
            let request = RustCore.must { try CoreMessage("search.add", ["handle": search.id]).json }
            var added = Added(len: 0, truncated: false)
            var texts = PackedIDs()
            var start = 0
            // Without a limit it is only truncated when there is no memory left.
            while start < commits.count, !added.truncated {
                if Task.isCancelled {
                    self.search = nil
                    count = 0
                    return
                }
                let end = Self.chunkEnd(commits, from: start)
                // `COMMIT_TEXTS` of histq_core.h, whose `TEXT` is written as an `ID` is.
                texts.removeAll()
                texts.add(end - start)
                for position in start..<end {
                    texts.add(commits[position].hash)
                    texts.add(commits[position].subject)
                    texts.add(commits[position].body)
                }
                added = RustCore.must {
                    try texts.bytes.withUnsafeBytes { try RustCore.call(request, $0) { try $0.decode() } }
                }
                start = end
            }
            self.search = search
            count = added.len
        }

        /// Where the call that starts with the commit at `start` ends.
        private static func chunkEnd(_ commits: [Commit], from start: Int) -> Int {
            func size(_ position: Int) -> Int {
                commits[position].subject.utf8.count + commits[position].body.utf8.count
            }
            let most = min(start + chunkSize, commits.count)
            var end = start + 1
            var bytes = size(start)
            while end < most {
                bytes += size(end)
                if bytes > chunkBytes { break }
                end += 1
            }
            return end
        }
    }

    /// The indices into `commits` of the commits `query` finds, in log order, each once: the message (subject and body)
    /// contains every word of the trimmed query, in any order (case- and diacritic-insensitive), or the query is at
    /// least `minimumHashPrefix` hex characters and the hash contains it (anywhere, not only at its start). An empty or
    /// whitespace-only query finds nothing. A cancelled task gets an empty list. Searching a log more than once: build
    /// its `Index` once and use `matches(in:query:)`.
    public static func matches(_ commits: [Commit], query: String) -> [Int] {
        matches(in: Index(commits), query: query)
    }

    /// `matches(_:query:)` on an index of the commits.
    public static func matches(in index: Index, query: String) -> [Int] {
        struct Request: Encodable {
            let handle: UInt64
            let query: String
        }
        guard let search = index.search, !Task.isCancelled else { return [] }
        let found = withExtendedLifetime(search) {
            RustCore.must {
                try RustCore.call(CoreMessage("search.find", Request(handle: search.id, query: query))) {
                    $0.numbers(of: Int32.self).map(Int.init)
                }
            }
        }
        return Task.isCancelled ? [] : found
    }
}
