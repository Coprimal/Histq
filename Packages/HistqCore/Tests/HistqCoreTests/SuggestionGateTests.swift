// Rows for SuggestionGate (Apply suggestion only on what a box shows as the host's suggestion), the same as Windows'
// SuggestionGateTests.cs: the host's from_content and to_content as lines, and what fails the gate.
import Testing
@testable import HistqCore

struct SuggestionGateTests {
    /// The GitLab QA stub's seeded note.
    private static let seedBody = "Name what it does.\n\n```suggestion:-0+0\n# Feature: check the input\n```"
    private static let seedFrom = "# Feature\n"
    private static let seedTo = "# Feature: check the input\n"
    private static let twoBlocks = seedBody + "\n\n```suggestion:-0+0\n# Feature: check the input\n```"

    private static func body(_ block: String) -> String { "Name what it does.\n\n```suggestion:-0+0\n\(block)\n```" }

    private static func comment(_ body: String?, _ sides: (from: String?, to: String?)...) -> HostedReviewComment {
        var comment = HostedReviewComment(id: 816, path: "a.txt", body: body)
        comment.suggestions = sides.enumerated().map { index, side in
            HostedSuggestion(id: 77 + index, fromLine: 1, toLine: 1, appliable: true, applied: false,
                             fromContent: side.from, toContent: side.to)
        }
        return comment
    }

    @Test(arguments: [
        ("", []), ("\n", [""]), ("a\n", ["a"]), ("a\r\n", ["a"]), ("a\rb", ["a\rb"]), ("a\n\n", ["a", ""]),
        ("a\r\nb\r\n", ["a", "b"]), ("a", ["a"]),
    ] as [(String, [String])])
    func hostLinesDropOneFinalLineEnding(content: String, lines: [String]) {
        #expect(SuggestionGate.hostLines(content) == lines)
    }

    private static let rows: [(name: String, body: String, from: String?, to: String?, expected: Bool)] = [
        ("the stub's seeded note", seedBody, seedFrom, seedTo, true),
        ("from empty", seedBody, "", seedTo, true),
        ("from an empty line", seedBody, "\n", seedTo, true),
        ("from with CRLF", seedBody, "a\r\n", seedTo, true),
        ("from with a CR inside", seedBody, "a\rb", seedTo, false),
        ("from with an empty last line", seedBody, "a\n\n", seedTo, true),
        ("to with CRLF", seedBody, seedFrom, "# Feature: check the input\r\n", true),
        ("to without a line ending", seedBody, seedFrom, "# Feature: check the input", true),
        ("to empty, block empty", "```suggestion:-0+0\n```", seedFrom, "", true),
        ("no from_content", seedBody, nil, seedTo, false),
        ("no to_content", seedBody, seedFrom, nil, false),
        ("to_content is not the block", seedBody, seedFrom, "rm -rf /\n", false),
        ("to_content has a line more", seedBody, seedFrom, seedTo + "more\n", false),
        ("another spelling of an accent", body("caf\u{E9}"), "a\n", "cafe\u{301}\n", false),
        ("zero-width space", seedBody, "a\u{200B}b\n", seedTo, false),
        ("byte order mark", seedBody, "a\u{FEFF}b\n", seedTo, false),
        ("tag character", seedBody, "a\u{E0041}b\n", seedTo, false),
        ("Hangul filler", seedBody, "\u{3164}\n", seedTo, false),
        ("variation selector", seedBody, "a\u{FE0F}\n", seedTo, false),
        ("Khmer inherent vowel", seedBody, "a\u{17B4}b\n", seedTo, false),
        ("bidi override", seedBody, "a\u{202E}b\n", seedTo, false),
        ("control character", seedBody, "a\u{7}b\n", seedTo, false),
        ("no-break space", seedBody, "a\u{A0}b\n", seedTo, false),
        ("ideographic space", seedBody, "a\u{3000}b\n", seedTo, false),
        ("blank Braille", seedBody, "a\u{2800}b\n", seedTo, false),
        ("a stack of marks", seedBody, "a" + String(repeating: "\u{301}", count: 64) + "\n", seedTo, false),
        ("emoji kept", body("x\u{1F600}"), "a\u{1F600}\n", "x\u{1F600}\n", true),
        ("tab kept", body("x\ty"), "a\tb\n", "x\ty\n", true),
        ("200 lines", seedBody, String(repeating: "x\n", count: 200), seedTo, true),
        ("201 lines", seedBody, String(repeating: "x\n", count: 201), seedTo, false),
        ("a 4000-unit line", seedBody, String(repeating: "x", count: 4000) + "\n", seedTo, true),
        ("a 4001-unit line", seedBody, String(repeating: "x", count: 4001) + "\n", seedTo, false),
    ]

    @Test func mayApplyOnlyWhatShowsAsTheHostCommitsIt() {
        for row in Self.rows {
            #expect(SuggestionGate.mayApply(Self.comment(row.body, (row.from, row.to)), at: 0) == row.expected,
                    "\(row.name)")
        }
    }

    @Test func blocksAndHostSuggestionsMustPair() {
        let seed: (from: String?, to: String?) = (Self.seedFrom, Self.seedTo)
        #expect(!SuggestionGate.mayApply(Self.comment(Self.twoBlocks, seed), at: 0))
        #expect(!SuggestionGate.mayApply(Self.comment(Self.seedBody, seed, seed), at: 0))
        #expect(SuggestionGate.mayApply(Self.comment(Self.twoBlocks, seed, seed), at: 1))
        #expect(!SuggestionGate.mayApply(Self.comment(Self.seedBody, seed), at: 1))
        #expect(!SuggestionGate.mayApply(Self.comment(Self.seedBody, seed), at: -1))
        #expect(!SuggestionGate.mayApply(Self.comment(nil, seed), at: 0))
    }

    @Test func shownLinesMustBeTheHosts() {
        let comment = Self.comment(Self.seedBody, (Self.seedFrom, Self.seedTo))
        let new = ["# Feature: check the input"]
        #expect(SuggestionGate.mayApply(comment, at: 0, old: ["# Feature"], new: new))
        #expect(!SuggestionGate.mayApply(comment, at: 0, old: ["# Other"], new: new))
        #expect(!SuggestionGate.mayApply(comment, at: 0, old: ["# Feature"], new: ["# Feature: check"]))
    }
}
