/// Edits made one after the other, as one change of the text before them: `range` of that text was replaced by
/// `range.count + delta` characters. An input method changes the text at each step of a composition, but only its end is
/// an edit for the conflict editor, whose line offsets are still those of the text before the first step.
public struct TextChange: Equatable, Sendable {
    /// What was replaced, in the text before the first edit.
    public private(set) var range: Range<Int>
    /// How much longer the text is now.
    public private(set) var delta: Int

    public init(replacing range: Range<Int>, with length: Int) {
        self.range = range
        delta = length - range.count
    }

    /// The text is as it was: nothing was replaced (a composition that was cancelled).
    public var isEmpty: Bool { range.isEmpty && delta == 0 }

    /// Adds an edit that replaces `replaced`, in the text as it is after the earlier ones, with `length` characters.
    public mutating func add(replacing replaced: Range<Int>, with length: Int) {
        let end = max(range.upperBound + delta, replaced.upperBound)
        range = min(range.lowerBound, replaced.lowerBound)..<(end - delta)
        delta += length - replaced.count
    }
}
