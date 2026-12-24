// A copy of `LogParser` in Packages/HistqCore/Sources/HistqCore/Read/LogReader.swift, which is internal. S10 gives both
// sides this same copy.
import Foundation
import HistqCore

enum LogParser {
    static func parse(_ record: Substring, names: inout [Substring: String]) -> Commit? {
        let fields = record.split(separator: "\u{1F}", maxSplits: 9, omittingEmptySubsequences: false)
        guard fields.count >= 4, isHash(fields[0]),
              let authorTime = TimeInterval(fields[2]), let commitTime = TimeInterval(fields[3])
        else { return nil }
        let parents = fields[1].split(separator: " ")
        guard parents.allSatisfy(isHash) else { return nil }
        let text = { (index: Int) in index < fields.count ? fields[index] : "" }
        var body = text(9)
        while body.last == "\n" { body.removeLast() }
        return Commit(
            hash: String(fields[0]), parents: parents.map(String.init), authorName: intern(text(4), &names),
            authorEmail: intern(text(5), &names), authorDate: Date(timeIntervalSince1970: authorTime),
            committerDate: Date(timeIntervalSince1970: commitTime), subject: String(text(8)), body: String(body),
            committerName: intern(text(6), &names), committerEmail: intern(text(7), &names))
    }

    static func intern(_ field: Substring, _ names: inout [Substring: String]) -> String {
        guard field.utf8.count > 15 else { return String(field) }
        if let known = names[field] { return known }
        let value = String(field)
        if names.count < 10_000 { names[value[...]] = value }
        return value
    }

    static func isHash(_ text: Substring) -> Bool {
        (text.utf8.count == 40 || text.utf8.count == 64)
            && text.utf8.allSatisfy { ($0 >= 0x30 && $0 <= 0x39) || ($0 >= 0x61 && $0 <= 0x66) }
    }
}
