// The co-authors a commit message names in `Co-authored-by: Name <email>` trailers (people, or AI agents that sign
// their commits this way). Only the message's last paragraph is read, as git reads trailers.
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
        let lines = body.replacingOccurrences(of: "\r\n", with: "\n").split(separator: "\n",
                                                                           omittingEmptySubsequences: false)
        let lastParagraph = lines.reversed().drop { $0.allSatisfy(\.isWhitespace) }
            .prefix { !$0.allSatisfy(\.isWhitespace) }.reversed()
        var seen: Set<String> = [authorEmail.trimmingCharacters(in: .whitespaces).lowercased()]
        var result: [CoAuthor] = []
        for line in lastParagraph {
            guard let colon = line.firstIndex(of: ":"),
                  line[..<colon].trimmingCharacters(in: .whitespaces).lowercased() == "co-authored-by"
            else { continue }
            let value = line[line.index(after: colon)...]
            guard let open = value.lastIndex(of: "<"), let close = value.lastIndex(of: ">"), open < close else {
                continue
            }
            let email = value[value.index(after: open)..<close].trimmingCharacters(in: .whitespaces)
            let name = value[..<open].trimmingCharacters(in: .whitespaces)
            guard !email.isEmpty, seen.insert(email.lowercased()).inserted else { continue }
            result.append(CoAuthor(name: name.isEmpty ? email : name, email: email))
        }
        return result
    }
}
