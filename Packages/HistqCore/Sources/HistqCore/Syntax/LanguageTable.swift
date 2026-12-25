// The languages `SyntaxScanner` knows. Their keywords, delimiters and file names are data of the Rust core
// (core/histq-core/src/syntax/languages.rs). Unknown files have no language and render as plain text.
import Foundation

/// A language of the core.
public struct Language: Sendable, Hashable, Identifiable {
    /// Display name, also the identity: "Swift", "C/C++/Objective-C", "Python", ...
    public let id: String
    public var name: String { id }

    /// The JSON of "syntax.scan", kept because it is sent for every line.
    let scanRequest: Data

    fileprivate init(_ id: String) {
        self.id = id
        scanRequest = RustCore.must {
            try CoreMessage("syntax.scan", ["language": id, "rules": RustCore.textRules]).json
        }
    }
}

/// Finds the language of a file from its name.
public enum LanguageTable {
    /// The language of `path` (only its last component counts), or `nil` for plain text.
    public static func language(forPath path: String) -> Language? {
        struct Reply: Decodable { let language: String? }
        let reply = RustCore.must {
            try RustCore.call(CoreMessage("syntax.language", ["path": path, "rules": RustCore.textRules])) {
                try $0.decode(Reply.self)
            }
        }
        return all.first { $0.id == reply.language }
    }

    /// Every language, in display order.
    public static let all: [Language] = {
        struct Reply: Decodable { let languages: [String] }
        let reply = RustCore.must {
            try RustCore.call(CoreMessage("syntax.languages", [String: String]())) { try $0.decode(Reply.self) }
        }
        return reply.languages.map { Language($0) }
    }()
}
