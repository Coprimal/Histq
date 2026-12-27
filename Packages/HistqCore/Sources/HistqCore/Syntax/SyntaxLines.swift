// A whole text's syntax colour runs, scanned line by line in the Rust core (core/histq-core/src/syntax/lines.rs), and
// the scanner's state at the end of each line, so an edit rescans from its own line and stops at the first line after
// it that ends in the state the last scan had there (the editor's colours: only what an edit changed is scanned and
// coloured again).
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
        // Everything changed since an empty text.
        rescan(units, language: language, after: SyntaxChange(prefix: 0, suffix: 0),
               of: SyntaxLines(starts: [0], states: [ScanState()], length: 0), isCancelled: isCancelled)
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
        let suffix = min(change.suffix, old.length - prefix, units.count - prefix)
        let scan = Scan(units: units, language: language, old: old, startLine: old.line(at: prefix), suffix: suffix,
                        maxRuns: maxRuns)
        if isCancelled() { return nil }
        if let cut = scan.cut {
            if let rescan = scan.run(cut: cut) { return isCancelled() ? nil : rescan }
            if isCancelled() { return nil }
        }
        let rescan = scan.run(cut: nil)
        return isCancelled() ? nil : rescan
    }

    /// The core cannot be cancelled within a call, but its longest takes a few milliseconds.
    private struct Scan {
        let units: [UInt16]
        let language: Language
        let old: SyntaxLines
        let startLine: Int
        /// The units at the end of both texts that are the same.
        let suffix: Int
        let maxRuns: Int

        /// Only a line start in the unchanged end can stop the scan, and a negative `maxRuns` never lets it.
        private var canStop: Bool { suffix > 0 && maxRuns >= 0 }

        /// The old line to cut the text at, some way into the unchanged end: most scans stop before it, and so the rest
        /// need not be copied for the core. Nil when that is the last line.
        var cut: Int? {
            let line = old.line(at: old.length - suffix + 32_768)
            let isInSuffix = old.starts[line] > old.length - suffix
            return canStop && isInSuffix && line < old.starts.count - 1 ? line : nil
        }

        /// Scans to the start of old line `cut`, or to the text's end without one. Up to a cut the core sees the same
        /// lines, states and number of runs as in the whole text, so where it stops is right for both. Nil when it did
        /// not stop: only the whole text can tell what comes behind the cut.
        func run(cut: Int?) -> SyntaxRescan? {
            let delta = units.count - old.length
            let text = units[old.starts[startLine] ..< (cut.map { old.starts[$0] + delta } ?? units.count)]
            let first = max(startLine - 1, 0)
            let sent = first ..< (canStop ? cut.map { $0 + 1 } ?? old.starts.count : first)
            let left = units.count - text.endIndex
            let request = Request(
                language: language.id, start: text.startIndex,
                state: startLine == 0 ? 0 : old.states[startLine - 1].packed,
                old: canStop ? Request.Old(lines: sent.count, length: old.length - left, unchanged: suffix - left,
                                           max_runs: maxRuns) : nil)

            func call(_ bytes: UnsafeRawBufferPointer) throws -> SyntaxRescan? {
                try RustCore.call(CoreMessage("syntax.text", request).json, bytes) { view in
                    let reply = try view.decode(Reply.self)
                    if cut != nil, reply.kept == nil { return nil }
                    var starts = Array(old.starts[..<startLine])
                    var states = Array(old.states[..<startLine])
                    starts += (0 ..< reply.lines).map { view.u32(at: reply.lines * 8 + $0 * 4) }
                    states += (0 ..< reply.lines).map { ScanState(packed: view.u64(at: $0 * 8)) }
                    if let kept = reply.kept {
                        starts += old.starts[(first + kept)...].lazy.map { $0 + delta }
                        states += old.states[(first + kept)...]
                    }
                    let runs = view.spans(at: reply.lines * 12, count: reply.runs) {
                        SyntaxRun(location: $0, length: $1, kind: $2)
                    }
                    return SyntaxRescan(from: text.startIndex, to: reply.end, runs: runs,
                                        lines: SyntaxLines(starts: starts, states: states, length: units.count))
                }
            }
            return RustCore.must {
                guard canStop else { return try text.withUnsafeBytes(call) }
                var bytes: [UInt8] = []
                bytes.reserveCapacity(sent.count * 12 + text.count * 2)
                old.states[sent].withUnsafeBytes { bytes.append(contentsOf: $0) }
                old.starts[sent].map { UInt32($0) }.withUnsafeBytes { bytes.append(contentsOf: $0) }
                text.withUnsafeBytes { bytes.append(contentsOf: $0) }
                return try bytes.withUnsafeBytes(call)
            }
        }
    }

    /// The JSON of "syntax.text" in histq_core.h, and of its reply.
    private struct Request: Encodable {
        struct Old: Encodable {
            let lines: Int
            let length: Int
            let unchanged: Int
            let max_runs: Int
        }

        let language: String
        let rules = RustCore.textRules
        let start: Int
        let state: UInt64
        let old: Old?
    }

    private struct Reply: Decodable {
        let lines: Int
        let runs: Int
        let end: Int
        let kept: Int?
    }
}
