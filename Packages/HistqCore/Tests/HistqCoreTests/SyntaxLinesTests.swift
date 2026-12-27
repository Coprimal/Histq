// SyntaxLines: a rescan from the edited line, stopped where the state meets the last scan's, gives the same runs and
// line table as a full scan of the edited text, for edits that open or close a block comment or a string (a
// one-line one and a multi-line one).
import Foundation
import HistqCore
import Testing

struct SyntaxLinesTests {
    @Test("incremental rescans equal a full scan after comment and string edits")
    func incrementalEqualsFull() throws {
        let swift = try #require(LanguageTable.language(forPath: "a.swift"))
        let c = try #require(LanguageTable.language(forPath: "a.c"))
        var item = ""
        // Longer than the window behind an edit after which `rescan` cuts the text.
        for i in 0 ..< 400 {
            item += "struct Item\(i) {\n    let name = \"item-\(i)\" // its name\n    /* a block comment\n"
                + "       over two lines */\n    func total() -> Int { \(i) * 2 }\n}\r\n\n"
        }
        // (where, deleted length, inserted text) edits, each group followed by a rescan; some pairs land before one
        // scan. `.before(text)`: at the first occurrence of `text`, so the string edits land in code, not in a comment.
        let edits: [[(Spot, Int, String)]] = [
            [(.at(0), 0, "/*")],             // opens a comment that nests over the whole text
            [(.at(3), 0, "*/\n")],           // closes it, with a line break
            [(.at(200), 0, "\"")],           // a quote typed inside a block comment
            [(.at(200), 1, "")],             // and removed
            [(.at(400), 0, "/*")],           // a comment closed by the next `*/` a few lines down
            [(.at(500), 0, "\"\"\"\n"), (.at(40), 0, "x")], // quotes in a comment, and a second edit before the scan
            [(.at(30), 1, "")],              // a deleted line break (or other unit) near the top
            [(.at(0), 0, "let a = 1\n")],    // an insert ending in a line break
            [(.before("func total"), 0, "\"")], // opens a string in code
            [(.before("func total"), 0, "x")],  // types inside it
            [(.before("\"xfunc total"), 2, "")], // and removes it
            // Item 1 is still code in both languages (Swift comments nest: the `/*` at 400 runs to the end there).
            [(.before("func total() -> Int { 1 *"), 0, "\"\"\"\n")], // opens a multi-line string (Swift)
            [(.before("struct Item2 "), 0, "y")], // types inside it
            [(.before("    let name = \"item-2\""), 0, "\"\"\"\n")], // and closes it
            [(.before("struct Item399 "), 0, "z")], // near the end, where nothing is left to cut
        ]
        // The token kind the full scan gives at the first occurrence of a text (plus an offset) after a step: the
        // string edits did open (or close) a string.
        let expected: [Int: (String, Int, TokenKind)] = [
            8: ("\"func total", 0, .string),
            9: ("xfunc total", 0, .string),
            11: ("\"\"\"\nfunc total() -> Int { 1 *", 0, .string),
            13: ("item-2\" // its name", 8, .comment),
        ]
        var earlyStops = 0
        for language in [swift, c] {
            var text = item
            var lines = try #require(SyntaxLineScan.scan(units(text), language: language)).lines
            var runs = try #require(SyntaxLineScan.scan(units(text), language: language)).runs
            for (step, group) in edits.enumerated() {
                var change: SyntaxChange?
                for (spot, deleted, inserted) in group {
                    let ns = text as NSString
                    let location = try spot.location(in: ns)
                    let range = NSRange(location: min(location, ns.length), length: deleted)
                    change = SyntaxChange.adding(change, range: range, replacement: (inserted as NSString).length,
                                                 length: ns.length)
                    text = ns.replacingCharacters(in: range, with: inserted)
                }
                let full = try #require(SyntaxLineScan.scan(units(text), language: language))
                if let (needle, offset, kind) = expected[step] {
                    let location = (text as NSString).range(of: needle).location + offset
                    #expect(full.runs.first { $0.location <= location && location < $0.end }?.kind == kind,
                            "step \(step) kind at \(needle.debugDescription)")
                }
                let edit = try #require(change)
                for maxRuns in [Int.max, 4] {
                    let rescan = try #require(SyntaxLineScan.rescan(
                        units(text), language: language, after: edit, of: lines, maxRuns: maxRuns))
                    let delta = (text as NSString).length - lines.length
                    let spliced = splice(runs, rescan, delta: delta)
                    #expect(spliced == full.runs, "step \(step) maxRuns \(maxRuns) runs")
                    #expect(rescan.lines == full.lines, "step \(step) maxRuns \(maxRuns) lines")
                    if maxRuns == 4 { #expect(rescan.reachesEnd || rescan.runs.count <= 4) }
                    if !rescan.reachesEnd { earlyStops += 1 }
                }
                lines = full.lines
                runs = full.runs
            }
        }
        // The string and the short comment edits stop where the state meets the last scan's.
        #expect(earlyStops >= 4)
    }

    /// Where an edit lands: a UTF-16 offset, or the first occurrence of a text.
    private enum Spot {
        case at(Int)
        case before(String)

        func location(in text: NSString) throws -> Int {
            switch self {
            case .at(let offset): return offset
            case .before(let needle):
                let range = text.range(of: needle)
                try #require(range.location != NSNotFound, "no \(needle.debugDescription) in the text")
                return range.location
            }
        }
    }

    private func units(_ text: String) -> [UInt16] { Array(text.utf16) }

    /// The old runs before the rescan's start and after its end (moved by `delta`), with its runs between, merged.
    private func splice(_ old: [SyntaxRun], _ rescan: SyntaxRescan, delta: Int) -> [SyntaxRun] {
        var pieces: [SyntaxRun] = []
        for run in old where run.location < rescan.from {
            pieces.append(SyntaxRun(location: run.location, length: min(run.end, rescan.from) - run.location,
                                    kind: run.kind))
        }
        pieces += rescan.runs
        for run in old where run.end - (rescan.to - delta) > 0 && !rescan.reachesEnd {
            let start = max(run.location, rescan.to - delta)
            pieces.append(SyntaxRun(location: start + delta, length: run.end - start, kind: run.kind))
        }
        var merged: [SyntaxRun] = []
        for run in pieces where run.length > 0 {
            if let last = merged.last, last.kind == run.kind, last.end == run.location {
                merged[merged.count - 1].length += run.length
            } else {
                merged.append(run)
            }
        }
        return merged
    }
}
