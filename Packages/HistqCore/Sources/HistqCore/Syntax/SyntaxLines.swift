// A whole text's syntax colour runs, scanned line by line with `SyntaxScanner`, and the scanner's state at the end of
// each line, so an edit rescans from its own line and stops at the first line after it that ends in the state the last
// scan had there (the editor's colours: only what an edit changed is scanned and coloured again).
import Foundation

/// A colour run: UTF-16 range of the text and its token kind. The runs of a scan cover what it scanned in order, plain
/// gaps (and the line breaks) included, neighbours of one kind merged.
public struct SyntaxRun: Sendable, Equatable {
    public var location: Int
    public var length: Int
    public let kind: TokenKind

    public init(location: Int, length: Int, kind: TokenKind) {
        self.location = location
        self.length = length
        self.kind = kind
    }

    public var end: Int { location + length }
}

/// The lines of the text last scanned: where each starts (UTF-16 offset; lines end at LF) and the scanner's state at
/// its end.
public struct SyntaxLines: Sendable, Equatable {
    public let starts: [Int]
    public let states: [ScanState]
    /// The text's length in UTF-16 units.
    public let length: Int

    init(starts: [Int], states: [ScanState], length: Int) {
        self.starts = starts
        self.states = states
        self.length = length
    }

    /// The index of the line holding `offset` (the last line for the text's end).
    func line(at offset: Int) -> Int {
        var low = 0, high = starts.count
        while high - low > 1 {
            let middle = (low + high) / 2
            if starts[middle] <= offset { low = middle } else { high = middle }
        }
        return low
    }

    /// The index of the line starting exactly at `offset`, if one does.
    func line(startingAt offset: Int) -> Int? {
        let index = line(at: offset)
        return starts[index] == offset ? index : nil
    }
}

/// What changed in a text since its last scan, as one span: the units kept unchanged at its start (`prefix`) and at
/// its end (`suffix`). `SyntaxChange(prefix: 0, suffix: 0)`: everything.
public struct SyntaxChange: Sendable, Equatable {
    public let prefix: Int
    public let suffix: Int

    public init(prefix: Int, suffix: Int) {
        self.prefix = prefix
        self.suffix = suffix
    }

    /// One edit (`range` of the text, `length` units before the edit, replaced by `replacement` units) added to the
    /// change since the scan; `change` is nil when nothing changed since.
    public static func adding(
        _ change: SyntaxChange?, range: NSRange, replacement: Int, length: Int
    ) -> SyntaxChange {
        let prefix = range.location
        let suffix = max(0, length - NSMaxRange(range))
        guard let change else { return SyntaxChange(prefix: prefix, suffix: suffix) }
        return SyntaxChange(prefix: min(change.prefix, prefix), suffix: min(change.suffix, suffix))
    }
}

/// A scan's result: `runs` cover `from ..< to` of the text scanned (`from` a line start, `to` a line start or the
/// text's end); the text's other runs are the ones the last scan gave (shifted by the edit's change of length).
/// `lines` is the whole text's table after it.
public struct SyntaxRescan: Sendable {
    public let from: Int
    public let to: Int
    public let runs: [SyntaxRun]
    public let lines: SyntaxLines

    /// The runs go on to the text's end.
    public var reachesEnd: Bool { to == lines.length }
}

public enum SyntaxLineScan {
    /// The whole text of `units`, from its first line; nil when `isCancelled` said so.
    public static func scan(
        _ units: [UInt16], language: Language, isCancelled: () -> Bool = { false }
    ) -> SyntaxRescan? {
        run(units, language: language, startLine: 0, old: nil, change: nil, maxRuns: .max, isCancelled: isCancelled)
    }

    /// The text of `units` after `change` to the text `old` was scanned from: from the line holding the change's start
    /// to the first line after its end whose start state is the one `old` had there (the rest of `old`'s lines, moved
    /// by the change of length, are kept). Once the runs pass `maxRuns` it goes on to the text's end. Nil when
    /// cancelled.
    public static func rescan(
        _ units: [UInt16], language: Language, after change: SyntaxChange, of old: SyntaxLines,
        maxRuns: Int = .max, isCancelled: () -> Bool = { false }
    ) -> SyntaxRescan? {
        let prefix = min(change.prefix, old.length, units.count)
        return run(units, language: language, startLine: old.line(at: prefix), old: old, change: change,
                   maxRuns: maxRuns, isCancelled: isCancelled)
    }

    private static func run(
        _ units: [UInt16], language: Language, startLine: Int, old: SyntaxLines?, change: SyntaxChange?,
        maxRuns: Int, isCancelled: () -> Bool
    ) -> SyntaxRescan? {
        let length = units.count
        var starts: [Int]
        var states: [ScanState]
        var state: ScanState
        if let old {
            starts = Array(old.starts[...startLine])
            states = Array(old.states[..<startLine])
            state = startLine == 0 ? ScanState() : old.states[startLine - 1]
        } else {
            starts = [0]
            states = []
            state = ScanState()
        }
        let from = starts[startLine]
        // The first unit of the unchanged end, and the change of length (for the old lines kept after the rescan).
        var keptEnd = Int.max, delta = 0
        if let old, let change {
            let prefix = min(change.prefix, old.length, length)
            keptEnd = length - min(change.suffix, old.length - prefix, length - prefix)
            delta = length - old.length
        }
        var runs: [SyntaxRun] = []
        func add(_ location: Int, _ count: Int, _ kind: TokenKind) {
            guard count > 0 else { return }
            if let last = runs.last, last.kind == kind, last.end == location {
                runs[runs.count - 1].length += count
            } else {
                runs.append(SyntaxRun(location: location, length: count, kind: kind))
            }
        }
        var lineStart = from
        var scanned = 0
        while true {
            var lineEnd = lineStart
            while lineEnd < length, units[lineEnd] != 0x0A { lineEnd += 1 }
            // A CRLF's CR is left out of the scan, kept in the runs.
            var textEnd = lineEnd
            if textEnd > lineStart, units[textEnd - 1] == 0x0D { textEnd -= 1 }
            let line = String(decoding: units[lineStart ..< textEnd], as: UTF16.self)
            var position = lineStart
            for token in SyntaxScanner.scan(line: line, state: &state, language: language) where token.kind != .plain {
                let start = lineStart + token.range.location
                guard start >= position, start + token.range.length <= textEnd else { continue }
                add(position, start - position, .plain)
                add(start, token.range.length, token.kind)
                position = start + token.range.length
            }
            // The rest of the line and its line break.
            let next = min(lineEnd + 1, length)
            add(position, next - position, .plain)
            states.append(state)
            if lineEnd >= length {
                return SyntaxRescan(from: from, to: length, runs: runs,
                                    lines: SyntaxLines(starts: starts, states: states, length: length))
            }
            starts.append(next)
            // The line break just scanned is in the unchanged end, so the next line starts one of the old text's
            // lines: from there on the text is the old one, and the colours too when the state is the same.
            if let old, lineEnd >= keptEnd, runs.count <= maxRuns,
               let oldLine = old.line(startingAt: next - delta), oldLine > 0, old.states[oldLine - 1] == state
            {
                starts.append(contentsOf: old.starts[(oldLine + 1)...].lazy.map { $0 + delta })
                states.append(contentsOf: old.states[oldLine...])
                return SyntaxRescan(from: from, to: next, runs: runs,
                                    lines: SyntaxLines(starts: starts, states: states, length: length))
            }
            lineStart = next
            scanned += 1
            if scanned % 4096 == 0, isCancelled() { return nil }
        }
    }
}
