// The model behind the conflict editor: a line-based 3-way merge of base, A (ours, stage 2) and B
// (theirs, stage 3) cut into regions that tile all four panes (A, B, base and Output). One-sided changes
// are applied; each conflict's Output comes from the ticked lines (A first, then B), a manual edit, or the
// base text marked unresolved. Lines are kept and compared as bytes, so any encoding round-trips; Strings
// are only a display view. Pure logic: no git, no I/O.
import Foundation

/// One region of a 3-way merge. Ranges are 0-based line indices; the regions tile every pane in order.
public struct MergeRegion: Sendable, Hashable {
    public enum Kind: Sendable, Hashable {
        /// Base, A and B agree.
        case unchanged
        /// Only A changed the base: Output takes A.
        case changedInA
        /// Only B changed the base: Output takes B.
        case changedInB
        /// A and B made the same change: Output takes it.
        case changedInBoth
        /// A and B changed the base differently: Output comes from the ticked lines.
        case conflict
    }

    public let kind: Kind
    public let base: Range<Int>
    public let a: Range<Int>
    public let b: Range<Int>
    /// Where the region sits in the current Output (moves when an earlier region changes length).
    public internal(set) var output: Range<Int>
    /// A conflict with nothing ticked and no manual edit: Output shows its base text.
    public internal(set) var isUnresolved: Bool
    /// The region's Output is a manual edit.
    public internal(set) var isManual: Bool
}

/// A 3-way merge with the conflict editor's resolution state. Lines are the file's bytes split after each
/// `\n` and keep their terminator (only a file's last line can lack one), so Output is the plain
/// concatenation of its lines. Regions are found on the bytes and `outputData` keeps every base/A/B line's
/// original bytes (byte-exact for LF and CRLF files in any encoding); only a manual edit is written as UTF-8.
/// The `String` lines are a display view: invalid UTF-8 shows as U+FFFD there.
public struct ThreeWayMerge: Sendable, Hashable {
    public enum Side: Sendable, Hashable { case a, b }
    public enum Pane: Sendable, Hashable { case a, b, base, output }

    public let baseLines: [String]
    public let aLines: [String]
    public let bLines: [String]
    public private(set) var regions: [MergeRegion]
    /// Indices into `regions` of the conflicts, in file order ("conflict k of N" uses k = 0..<N here).
    public let conflictRegions: [Int]
    public private(set) var outputLines: [String] = []
    /// Changes with every render of a region, so Output's view can patch only what changed (`changedRegions(since:)`).
    private var stamps = RenderStamps()

    private let baseBytes: [[UInt8]]
    private let aBytes: [[UInt8]]
    private let bBytes: [[UInt8]]
    private var outputBytes: [[UInt8]] = []
    private var tickedA: Set<Int> = []
    private var tickedB: Set<Int> = []
    private var manual: [Int: [[UInt8]]] = [:]

    /// `base` is nil for an add/add conflict (no common ancestor): every line is then compared with an
    /// empty base.
    public init(base: Data?, a: Data, b: Data) {
        self.init(baseBytes: Self.byteLines(base ?? Data()), aBytes: Self.byteLines(a), bBytes: Self.byteLines(b))
    }

    public init(baseLines: [String], aLines: [String], bLines: [String]) {
        self.init(
            baseBytes: baseLines.map { Array($0.utf8) }, aBytes: aLines.map { Array($0.utf8) },
            bBytes: bLines.map { Array($0.utf8) })
    }

    private init(baseBytes: [[UInt8]], aBytes: [[UInt8]], bBytes: [[UInt8]]) {
        self.baseBytes = baseBytes
        self.aBytes = aBytes
        self.bBytes = bBytes
        baseLines = baseBytes.map(Self.display)
        aLines = aBytes.map(Self.display)
        bLines = bBytes.map(Self.display)
        let regions = Self.regions(base: baseBytes, a: aBytes, b: bBytes)
        self.regions = regions
        conflictRegions = regions.indices.filter { regions[$0].kind == .conflict }
        render()
    }

    // MARK: State

    public var conflictCount: Int { conflictRegions.count }
    public var unresolvedCount: Int { conflictRegions.count { regions[$0].isUnresolved } }
    /// Output as one string for display (the concatenation of `outputLines`).
    public var outputText: String { outputLines.joined() }
    /// Output's bytes, the content to save: base/A/B lines keep their original bytes.
    public var outputData: Data { Data(outputBytes.joined()) }
    /// Any tick or manual edit (Save and Reset have something to act on).
    public var hasResolutions: Bool { !tickedA.isEmpty || !tickedB.isEmpty || !manual.isEmpty }

    /// The file's line break: "\r\n" when most of A's and B's lines end with CRLF, else "\n" (a suggested resolution
    /// is converted to it).
    public var lineBreak: String {
        var crlf = 0
        var lf = 0
        for line in aBytes + bBytes where line.last == 0x0A {
            if line.dropLast().last == 0x0D { crlf += 1 } else { lf += 1 }
        }
        return crlf > lf ? "\r\n" : "\n"
    }

    /// Whether region `index`'s Output must end with a line break: Output lines follow it, or it ends the file and
    /// its sides end with one. A file without a final newline must not gain one (`render` only adds a break before
    /// a following line).
    public func needsFinalBreak(region index: Int) -> Bool {
        if regions[(index + 1)...].contains(where: { !$0.output.isEmpty }) { return true }
        let region = regions[index]
        let last = region.a.last.map { aBytes[$0] } ?? region.b.last.map { bBytes[$0] }
        return last?.last == 0x0A
    }

    public func isTicked(_ side: Side, line: Int) -> Bool {
        side == .a ? tickedA.contains(line) : tickedB.contains(line)
    }

    /// Ticks or unticks lines of one side (line indices in that pane). Lines outside a conflict are
    /// ignored. A tick change in a region drops that region's manual edit (the user chose again); other
    /// regions keep theirs. A change in one region re-renders only that region when it can (`renderRegion`).
    public mutating func setTicked(_ ticked: Bool, side: Side, lines: some Sequence<Int>) {
        var touched = Set<Int>()
        for line in lines {
            guard let region = conflictRegion(containing: line, side: side) else { continue }
            if ticked {
                if side == .a { tickedA.insert(line) } else { tickedB.insert(line) }
            } else {
                if side == .a { tickedA.remove(line) } else { tickedB.remove(line) }
            }
            manual[region] = nil
            touched.insert(region)
        }
        guard !touched.isEmpty else { return }
        if touched.count == 1, let index = touched.first, renderRegion(index) { return }
        render()
    }

    /// The number of conflict lines of one side (the pane header's checkbox has nothing to take when 0).
    public func conflictLineCount(_ side: Side) -> Int {
        conflictRegions.reduce(0) { $0 + (side == .a ? regions[$1].a.count : regions[$1].b.count) }
    }

    /// Whether every conflict line of one side is ticked (false when it has none): the pane header's checkbox.
    public func allConflictLinesTicked(_ side: Side) -> Bool {
        // Only conflict lines are ever ticked (`setTicked`), so equal counts mean all of them.
        let total = conflictLineCount(side)
        return total > 0 && (side == .a ? tickedA.count : tickedB.count) == total
    }

    /// The regions whose Output may differ from `shown`'s, when this merge was made from `shown` (same load) by ticks
    /// or edits: one range from the first to the last re-rendered region, empty when none was. nil when the two
    /// can't be compared that way (another load).
    public func changedRegions(since shown: ThreeWayMerge) -> Range<Int>? {
        guard stamps.regions.count == regions.count, shown.stamps.regions.count == regions.count,
              shown.regions.count == regions.count
        else { return nil }
        guard let first = regions.indices.first(where: { stamps.regions[$0] != shown.stamps.regions[$0] }),
              let last = regions.indices.last(where: { stamps.regions[$0] != shown.stamps.regions[$0] })
        else { return 0..<0 }
        return first..<(last + 1)
    }

    /// Whether Output before and after the regions `edited` is byte for byte `shown`'s: an edit of those regions changed
    /// nothing else (a line break added to or dropped from the line before them would). Cheap: the two merges share the
    /// bytes of the lines neither re-made.
    public func matchesOutput(of shown: ThreeWayMerge, outside edited: ClosedRange<Int>) -> Bool {
        guard regions.count == shown.regions.count, regions.indices.contains(edited.lowerBound),
              regions.indices.contains(edited.upperBound)
        else { return false }
        let start = regions[edited.lowerBound].output.lowerBound
        let end = regions[edited.upperBound].output.upperBound
        let shownStart = shown.regions[edited.lowerBound].output.lowerBound
        let shownEnd = shown.regions[edited.upperBound].output.upperBound
        return outputBytes[..<start] == shown.outputBytes[..<shownStart]
            && outputBytes[end...] == shown.outputBytes[shownEnd...]
    }

    /// Ticks or unticks every line of one side of conflict `k` (the per-hunk checkbox).
    public mutating func setTicked(_ ticked: Bool, side: Side, conflict k: Int) {
        let region = regions[conflictRegions[k]]
        setTicked(ticked, side: side, lines: side == .a ? region.a : region.b)
    }

    /// Ticks or unticks every conflict line of one side (the pane header's select-all checkbox).
    public mutating func setTickedAll(_ ticked: Bool, side: Side) {
        let lines = conflictRegions.flatMap { side == .a ? Array(regions[$0].a) : Array(regions[$0].b) }
        setTicked(ticked, side: side, lines: lines)
    }

    /// Replaces region `index`'s Output with `text` (split like the files; a missing final newline is
    /// added when more lines follow). nil drops the edit. Any region can be edited; an edited conflict
    /// counts as resolved.
    public mutating func setManualText(_ text: String?, region index: Int) {
        manual[index] = text.map { Self.byteLines(Data($0.utf8)) }
        render()
    }

    /// Drops every tick and manual edit: Output is as freshly loaded.
    public mutating func reset() {
        tickedA = []
        tickedB = []
        manual = [:]
        render()
    }

    // MARK: Line map

    /// The region holding `line` of `pane` (a line past the end belongs to the last region; nil when the
    /// pane is empty and there are no regions).
    public func region(containing line: Int, in pane: Pane) -> Int? {
        guard !regions.isEmpty else { return nil }
        var low = 0
        var high = regions.count - 1
        while low < high { // first region whose range ends after `line`
            let mid = (low + high) / 2
            if range(of: regions[mid], in: pane).upperBound > line { high = mid } else { low = mid + 1 }
        }
        return low
    }

    /// Maps `line` of one pane to the matching line of another (scroll sync): the same offset inside the
    /// same region, clamped to that region's last line in the target pane.
    public func line(_ line: Int, in pane: Pane, to target: Pane) -> Int {
        guard let index = region(containing: line, in: pane) else { return 0 }
        let source = range(of: regions[index], in: pane)
        let destination = range(of: regions[index], in: target)
        let offset = max(0, line - source.lowerBound)
        return destination.lowerBound + min(offset, max(0, destination.count - 1))
    }

    /// The first line of conflict `k` (0-based) in `pane`.
    public func conflictStart(_ k: Int, in pane: Pane) -> Int {
        range(of: regions[conflictRegions[k]], in: pane).lowerBound
    }

    private func range(of region: MergeRegion, in pane: Pane) -> Range<Int> {
        switch pane {
        case .a: region.a
        case .b: region.b
        case .base: region.base
        case .output: region.output
        }
    }

    private func conflictRegion(containing line: Int, side: Side) -> Int? {
        let pane: Pane = side == .a ? .a : .b
        guard let index = region(containing: line, in: pane), regions[index].kind == .conflict,
            range(of: regions[index], in: pane).contains(line)
        else { return nil }
        return index
    }

    // MARK: Output

    /// Region `index`'s Output lines before the line-break fix-ups, and whether it is an unresolved conflict.
    private func lines(of index: Int) -> (lines: [[UInt8]], unresolved: Bool) {
        let region = regions[index]
        if let edit = manual[index] { return (edit, false) }
        switch region.kind {
        case .unchanged: return (Array(baseBytes[region.base]), false)
        case .changedInA, .changedInBoth: return (Array(aBytes[region.a]), false)
        case .changedInB: return (Array(bBytes[region.b]), false)
        case .conflict:
            let a = region.a.filter { tickedA.contains($0) }.map { aBytes[$0] }
            let b = region.b.filter { tickedB.contains($0) }.map { bBytes[$0] }
            let lines = a + b
            return lines.isEmpty ? (Array(baseBytes[region.base]), true) : (lines, false)
        }
    }

    private mutating func render() {
        var output: [[UInt8]] = []
        for index in regions.indices {
            var (lines, unresolved) = lines(of: index)
            // A line without "\n" (a file's last line) gets one when more lines follow it.
            if let last = output.indices.last, !lines.isEmpty, output[last].last != 0x0A { output[last].append(0x0A) }
            for i in lines.indices.dropLast() where lines[i].last != 0x0A { lines[i].append(0x0A) }
            let start = output.count
            output += lines
            regions[index].output = start..<output.count
            regions[index].isUnresolved = unresolved
            regions[index].isManual = manual[index] != nil
        }
        outputBytes = output
        outputLines = output.map(Self.display)
        stamps.regions = Array(repeating: RenderStamps.next(), count: regions.count)
    }

    /// Re-renders region `index` alone, as `render` would, and moves the later regions' Output ranges. Only when its old
    /// and new lines are both non-empty and every new line ends with "\n": then no line-break fix-up of `render` (a
    /// break added to the line before a region, or inside it) changes, and the rest of Output stays as it is. Returns
    /// false (nothing changed) otherwise: the caller renders everything.
    private mutating func renderRegion(_ index: Int) -> Bool {
        let old = regions[index].output
        let (lines, unresolved) = lines(of: index)
        guard !old.isEmpty, !lines.isEmpty, lines.allSatisfy({ $0.last == 0x0A }) else { return false }
        outputBytes.replaceSubrange(old, with: lines)
        outputLines.replaceSubrange(old, with: lines.map(Self.display))
        regions[index].output = old.lowerBound..<(old.lowerBound + lines.count)
        regions[index].isUnresolved = unresolved
        regions[index].isManual = manual[index] != nil
        let delta = lines.count - old.count
        if delta != 0 {
            for later in (index + 1)..<regions.count {
                let range = regions[later].output
                regions[later].output = (range.lowerBound + delta)..<(range.upperBound + delta)
            }
        }
        stamps.regions[index] = RenderStamps.next()
        return true
    }

    /// Output's bytes with every unresolved conflict written as git's conflict markers instead of its base lines:
    /// `<<<<<<< <labels.a>`, A's lines, `=======`, B's lines, `>>>>>>> <labels.b>` (the marker lines end with
    /// `lineBreak`). Resolved regions are as in Output. A line without a break gets the file's `lineBreak` when more
    /// lines follow it, as git writes it.
    public func outputDataWithConflictMarkers(labels: ConflictLabels) -> Data {
        let lineBreak = Array(self.lineBreak.utf8)
        func marker(_ text: String, _ label: String) -> [UInt8] {
            // A label is one line: a line break in it would forge marker lines.
            let label = label.filter { $0 != "\n" && $0 != "\r" && $0 != "\r\n" }
            return Array((label.isEmpty ? text : "\(text) \(label)").utf8) + lineBreak
        }
        var lines: [[UInt8]] = []
        for region in regions {
            if region.isUnresolved {
                lines.append(marker("<<<<<<<", labels.a))
                lines += aBytes[region.a]
                lines.append(marker("=======", ""))
                lines += bBytes[region.b]
                lines.append(marker(">>>>>>>", labels.b))
            } else {
                lines += outputBytes[region.output]
            }
        }
        // As git does, a line without a break gets the file's own break when more lines follow it.
        for i in lines.indices.dropLast() where lines[i].last != 0x0A { lines[i] += lineBreak }
        return Data(lines.joined())
    }

    // MARK: Merge

    /// Splits bytes after each `\n` for display (each line keeps its terminator; invalid UTF-8 is replaced).
    public static func lines(_ data: Data) -> [String] {
        byteLines(data).map(display)
    }

    /// Splits bytes after each `\n` (each line keeps its terminator and its bytes).
    private static func byteLines(_ data: Data) -> [[UInt8]] {
        var lines: [[UInt8]] = []
        var start = data.startIndex
        for index in data.indices where data[index] == 0x0A {
            lines.append(Array(data[start...index]))
            start = index + 1
        }
        if start < data.endIndex { lines.append(Array(data[start...])) }
        return lines
    }

    private static func display(_ line: [UInt8]) -> String {
        String(decoding: line, as: UTF8.self)
    }

    /// For each base line, the index of the same line in `side` when `difference(from:)` keeps it.
    /// Bytes, not Strings: String equality is canonical (é == e + U+0301) and lossy for invalid UTF-8.
    private static func matches(base: [[UInt8]], side: [[UInt8]]) -> [Int?] {
        let difference = side.difference(from: base)
        var removed = Set<Int>()
        var inserted = Set<Int>()
        for change in difference {
            switch change {
            case .remove(let offset, _, _): removed.insert(offset)
            case .insert(let offset, _, _): inserted.insert(offset)
            }
        }
        let kept = side.indices.filter { !inserted.contains($0) }
        var result = [Int?](repeating: nil, count: base.count)
        var next = kept.makeIterator()
        for i in base.indices where !removed.contains(i) { result[i] = next.next() }
        return result
    }

    /// Cuts the files into regions: a run of base lines kept by both sides is `unchanged`; everything
    /// between two such runs is one chunk (so touching or same-point changes of A and B form one conflict).
    private static func regions(base: [[UInt8]], a: [[UInt8]], b: [[UInt8]]) -> [MergeRegion] {
        let inA = matches(base: base, side: a)
        let inB = matches(base: base, side: b)
        var regions: [MergeRegion] = []
        func add(_ kind: MergeRegion.Kind, _ base: Range<Int>, _ a: Range<Int>, _ b: Range<Int>) {
            regions.append(MergeRegion(kind: kind, base: base, a: a, b: b, output: 0..<0, isUnresolved: false, isManual: false))
        }
        func same(_ x: ArraySlice<[UInt8]>, _ y: ArraySlice<[UInt8]>) -> Bool { x.elementsEqual(y) }
        var (i, j, k) = (0, 0, 0)
        while i < base.count || j < a.count || k < b.count {
            if i < base.count, inA[i] == j, inB[i] == k { // stable run
                let start = (i, j, k)
                while i < base.count, inA[i] == j, inB[i] == k { (i, j, k) = (i + 1, j + 1, k + 1) }
                add(.unchanged, start.0..<i, start.1..<j, start.2..<k)
                continue
            }
            // The chunk runs to the next base line kept by both sides (or to the end).
            var next = i
            while next < base.count, inA[next] == nil || inB[next] == nil { next += 1 }
            let aEnd = next < base.count ? inA[next]! : a.count
            let bEnd = next < base.count ? inB[next]! : b.count
            let chunk = (base: i..<next, a: j..<aEnd, b: k..<bEnd)
            let kind: MergeRegion.Kind
            if same(a[chunk.a], base[chunk.base]) {
                kind = .changedInB
            } else if same(b[chunk.b], base[chunk.base]) {
                kind = .changedInA
            } else if same(a[chunk.a], b[chunk.b]) {
                kind = .changedInBoth
            } else {
                kind = .conflict
            }
            add(kind, chunk.base, chunk.a, chunk.b)
            (i, j, k) = (next, aEnd, bEnd)
        }
        return regions
    }
}

/// The render stamp of each region (`ThreeWayMerge.changedRegions(since:)`): a random value per render, so merges of
/// the same load that went separate ways never share a stamp for different Output. Bookkeeping only: two merges with
/// the same Output and choices are equal whatever their stamps.
struct RenderStamps: Sendable, Hashable {
    var regions: [UInt64] = []

    static func next() -> UInt64 { UInt64.random(in: 1...UInt64.max) }
    static func == (_: Self, _: Self) -> Bool { true }
    func hash(into _: inout Hasher) {}
}
