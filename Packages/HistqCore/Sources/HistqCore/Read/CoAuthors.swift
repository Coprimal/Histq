// The co-authors a commit message names in `Co-authored-by: Name <email>` trailers (people, or AI agents that sign
// their commits this way). Only the message's last paragraph is read, as git reads trailers. The Rust core
// (core/histq-core/src/authors.rs) reads them.
import Foundation

public struct CoAuthor: Equatable, Sendable {
    public let name: String
    public let email: String

    public init(name: String, email: String) {
        self.name = name
        self.email = email
    }
}

public enum CoAuthors {
    /// The co-authors of `body` (the message without its subject), in order, once each by email (case ignored),
    /// without the commit's author (`authorEmail`). A line without `<email>` is skipped.
    public static func parse(body: String, authorEmail: String) -> [CoAuthor] {
        struct Request: Encodable {
            let author_email: String
            let rules = "canonical"
            /// No limits.
            let max_lines = GitInvocation.OrNull<Int>(value: nil)
            let max_line_length = GitInvocation.OrNull<Int>(value: nil)
        }
        struct Reply: Decodable {
            struct CoAuthor: Decodable {
                let name: String
                let email: String
            }
            let co_authors: [CoAuthor]
        }
        return RustCore.must {
            let request = Request(author_email: authorEmail)
            return try RustCore.call(CoreMessage("authors.co_authors", request, bytes: Data(body.utf8))) { reply in
                try reply.decode(Reply.self).co_authors.map { CoAuthor(name: $0.name, email: $0.email) }
            }
        }
    }
}
