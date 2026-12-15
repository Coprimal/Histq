import Testing
@testable import HistqCore

/// The conflict editor's Output lost the characters after a composition (dead keys, Japanese input): its steps must add
/// up to one change of the text before the first one.
struct TextChangeTests {
    @Test func compositionIsOneInsertion() {
        // "three|\nfour": k, then か, then かな, then 仮名 in place of the one before.
        var change = TextChange(replacing: 5..<5, with: 1)
        change.add(replacing: 5..<6, with: 1)
        change.add(replacing: 5..<6, with: 2)
        change.add(replacing: 5..<7, with: 2)
        #expect(change.range == 5..<5)
        #expect(change.delta == 2)
    }

    @Test func compositionOverASelectionReplacesTheSelection() {
        var change = TextChange(replacing: 2..<9, with: 1)
        change.add(replacing: 2..<3, with: 1)
        #expect(change == TextChange(replacing: 2..<9, with: 1))
    }

    @Test func cancelledCompositionIsNoChange() {
        var change = TextChange(replacing: 4..<4, with: 3)
        #expect(!change.isEmpty)
        change.add(replacing: 4..<7, with: 0)
        #expect(change.isEmpty)
    }

    @Test func editsApartCoverTheTextBetweenThem() throws {
        let before = Array("abcdefghij")
        var text = before
        text.replaceSubrange(7..<8, with: "XYZ")
        var change = TextChange(replacing: 7..<8, with: 3)
        text.replaceSubrange(1..<3, with: "")
        change.add(replacing: 1..<3, with: 0)
        text.replaceSubrange(8..<9, with: "Q")
        change.add(replacing: 8..<9, with: 1)
        let replacement = text[change.range.lowerBound..<(change.range.upperBound + change.delta)]
        #expect(before[..<change.range.lowerBound] + replacement + before[change.range.upperBound...] == text[...])
        #expect(change.range == 1..<9)
    }
}
