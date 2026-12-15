// The conflict editor's Output: the merged file in an editable NSTextView (plain text, fixed lines that never wrap, 18 pt
// at the default code font size) with a line-number ruler. Unresolved conflicts are tinted magenta, lines taken from A blue and from B gold,
// typed lines grey. A tick replaces only the lines of the regions it re-rendered (else only the characters that differ);
// a typed edit becomes a manual override of the regions it touched in `ThreeWayMerge`, and the text then matches the
// merge again, so what is saved is what shows.
import AppKit
import HistqCore
import SwiftUI

/// Output's text view and ruler.
struct ConflictOutputView: NSViewRepresentable {
    let shown: ConflictMerge
    let sync: ScrollSync
    /// False for a file that is not UTF-8: a typed edit would save the region's U+FFFD display text over its bytes, so
    /// Output is read-only there and only ticks (byte-exact) resolve it.
    var isEditable = true
    /// A typed edit: the new text of the first region of the range (the others become empty). Returns the new merge.
    var onEdit: @MainActor (String, ClosedRange<Int>) -> ThreeWayMerge? = { _, _ in nil }
    var merge: ThreeWayMerge { shown.merge }
    var revision: Int { shown.revision }
    var loadID: Int { shown.loadID }
    @AppStorage(PrefKey.codeFontSize.rawValue, store: Preferences.defaults) private(set) var fontSize = 12.0
    @Environment(\.tabIsShown) private var tabIsShown
    #if DEBUG
    /// The tab's session (DEBUG `-HistqUIWalk type-conflict`).
    @Environment(\.uiWalkSession) var walkSession
    #endif

    func makeCoordinator() -> ConflictOutputController { ConflictOutputController() }

    func makeNSView(context: Context) -> NSScrollView {
        // TextKit 1: fixed line fragments make every line exactly `lineHeight` tall from the top, as in the panes.
        let textView = ConflictTextView(usingTextLayoutManager: false)
        textView.isRichText = false
        textView.importsGraphics = false
        textView.allowsUndo = false
        textView.usesFindBar = true
        textView.isIncrementalSearchingEnabled = true
        textView.isAutomaticQuoteSubstitutionEnabled = false
        textView.isAutomaticDashSubstitutionEnabled = false
        textView.isAutomaticTextReplacementEnabled = false
        textView.isAutomaticSpellingCorrectionEnabled = false
        textView.isAutomaticTextCompletionEnabled = false
        textView.isAutomaticLinkDetectionEnabled = false
        textView.isAutomaticDataDetectionEnabled = false
        textView.isContinuousSpellCheckingEnabled = false
        textView.isGrammarCheckingEnabled = false
        textView.smartInsertDeleteEnabled = false
        textView.drawsBackground = false
        textView.insertionPointColor = .white
        textView.textColor = Palette.diffText
        DiffLayout.use(fontSize)
        ConflictOutputController.applyFont(to: textView)
        textView.textContainerInset = NSSize(width: 6, height: 0)
        // No wrap: the text view grows sideways with its longest line.
        textView.isHorizontallyResizable = true
        textView.isVerticallyResizable = true
        textView.minSize = .zero
        textView.maxSize = NSSize(width: CGFloat.greatestFiniteMagnitude, height: .greatestFiniteMagnitude)
        textView.autoresizingMask = [.width]
        textView.textContainer?.widthTracksTextView = false
        textView.textContainer?.containerSize = NSSize(
            width: CGFloat.greatestFiniteMagnitude, height: .greatestFiniteMagnitude)
        textView.textContainer?.lineFragmentPadding = 0

        let scroll = NSScrollView()
        scroll.documentView = textView
        scroll.drawsBackground = false
        scroll.borderType = .noBorder
        scroll.hasVerticalScroller = true
        scroll.hasHorizontalScroller = true
        scroll.autohidesScrollers = true
        let ruler = ConflictLineRuler(textView: textView)
        scroll.verticalRulerView = ruler
        scroll.hasVerticalRuler = true
        scroll.rulersVisible = true
        scroll.isHidden = !tabIsShown

        context.coordinator.attach(textView, ruler: ruler)
        sync.register(scroll, as: .output)
        return scroll
    }

    func updateNSView(_ scroll: NSScrollView, context: Context) {
        if scroll.isHidden == tabIsShown { scroll.isHidden = !tabIsShown }
        context.coordinator.update(self)
    }
}

/// Keeps the text view equal to the merge's Output and turns typing into manual overrides.
@MainActor
final class ConflictOutputController: NSObject, NSTextViewDelegate, @MainActor NSTextStorageDelegate {
    private weak var textView: ConflictTextView?
    private weak var ruler: ConflictLineRuler?
    private var view: ConflictOutputView?
    private var shown: (loadID: Int, revision: Int, fontSize: Double)?
    /// The merge the text shows.
    private var merge: ThreeWayMerge?
    /// True while the controller itself changes the text: not a user edit.
    private var isSyncing = false
    /// What the user changed since the text was last exactly `merge`'s Output: one edit, or every step of an input
    /// method's composition (`textDidChange` only comes at its end).
    private var typed: TextChange?
    /// The UTF-16 offset where each line of `merge`'s Output starts, and its end: where a re-rendered region sits in
    /// the text.
    private var lineStarts: [Int] = []
    /// The text is exactly `merge`'s Output (false from a typed edit until the merge is shown again): only then can a
    /// tick patch the regions it changed.
    private var textMatchesMerge = false
    /// `fillLayout` of the last load or font size.
    private var layoutTask: Task<Void, Never>?
    /// The longest one turn of `fillLayout` keeps the main actor (nanoseconds).
    private static let layoutSlice: UInt64 = 8_000_000

    private static var styles: [CGFloat: [NSAttributedString.Key: Any]] = [:]

    /// The text's attributes at the current code font size, made once per size.
    static var attributes: [NSAttributedString.Key: Any] {
        let metrics = DiffLayout.metrics
        if let attributes = styles[metrics.size] { return attributes }
        let style = NSMutableParagraphStyle()
        style.minimumLineHeight = metrics.lineHeight
        style.maximumLineHeight = metrics.lineHeight
        style.tabStops = []
        style.defaultTabInterval = CGFloat(DiffLayout.tabWidth) * metrics.charWidth
        style.lineBreakMode = .byClipping
        let attributes: [NSAttributedString.Key: Any] = [
            .font: metrics.font, .foregroundColor: Palette.diffText, .paragraphStyle: style,
            // The fixed line is taller than the font: lift the glyphs to its middle.
            .baselineOffset: (metrics.lineHeight - (metrics.font.ascender - metrics.font.descender)) / 2,
        ]
        styles[metrics.size] = attributes
        return attributes
    }

    /// The text view's font, paragraph and typing attributes at the current code font size.
    static func applyFont(to textView: NSTextView) {
        let attributes = attributes
        textView.font = attributes[.font] as? NSFont
        textView.defaultParagraphStyle = attributes[.paragraphStyle] as? NSParagraphStyle
        textView.typingAttributes = attributes
    }

    func attach(_ textView: ConflictTextView, ruler: ConflictLineRuler) {
        self.textView = textView
        self.ruler = ruler
        textView.delegate = self
        textView.textStorage?.delegate = self
        textView.controller = self
        // The ruler draws the numbers of the lines on screen: it redraws with every scroll.
        if let clip = textView.enclosingScrollView?.contentView {
            clip.postsBoundsChangedNotifications = true
            NotificationCenter.default.addObserver(
                self, selector: #selector(scrolled), name: NSView.boundsDidChangeNotification, object: clip)
        }
        #if DEBUG
        NotificationCenter.default.addObserver(
            self, selector: #selector(walkStep(_:)), name: UIWalkStep.requested, object: nil)
        #endif
    }

    @objc private func scrolled() {
        ruler?.needsDisplay = true
    }

    func update(_ view: ConflictOutputView) {
        self.view = view
        if textView?.isEditable != view.isEditable { textView?.isEditable = view.isEditable }
        guard shown?.loadID != view.loadID || shown?.revision != view.revision || shown?.fontSize != view.fontSize
        else { return }
        let resized = shown.map { $0.fontSize != view.fontSize } ?? false
        let loaded = shown?.loadID != view.loadID
        shown = (view.loadID, view.revision, view.fontSize)
        DiffLayout.use(view.fontSize)
        if resized { resize() }
        show(view.merge)
        if loaded || resized { fillLayout() }
        UITiming.conflictTickShown()
        #if DEBUG
        // DEBUG `-HistqConflictCheck YES`: `conflict-text mismatch <0|1>`, whether the text differs from the merge's Output.
        if AppState.launchFlag("-HistqConflictCheck") != nil, let storage = textView?.textStorage {
            RepoMenus.debugLog("conflict-text mismatch \(storage.string == view.merge.outputText ? 0 : 1)")
        }
        #endif
    }

    /// Lays the text out to its end in slices over main actor turns, as the file editor does: the layout is contiguous,
    /// so the first key typed further down would otherwise lay out every line above it at once.
    private func fillLayout() {
        layoutTask?.cancel()
        layoutTask = Task { [weak self] in
            while let manager = self?.textView?.layoutManager, let length = self?.textView?.textStorage?.length {
                var next = manager.firstUnlaidCharacterIndex()
                guard next < length else { return }
                let deadline = DispatchTime.now().uptimeNanoseconds &+ Self.layoutSlice
                repeat {
                    let from = next
                    manager.ensureLayout(forCharacterRange: NSRange(location: from, length: min(16_384, length - from)))
                    next = manager.firstUnlaidCharacterIndex()
                    guard next > from else { return }
                } while next < length && DispatchTime.now().uptimeNanoseconds < deadline
                guard (try? await Task.sleep(for: .milliseconds(1))) != nil else { return }
            }
        }
    }

    /// Makes the text equal to `merge`'s Output, replacing only the lines of the regions re-rendered since the merge it
    /// shows (`patch`), nothing when the typed edit `merge` was made from already left it so (`holds`), else only the
    /// characters between the common start and end (the scroll offset and the caret stay where they were), then redraws
    /// the tints and the numbers.
    private func show(_ merge: ThreeWayMerge, typedIn regions: ClosedRange<Int>? = nil) {
        defer { self.merge = merge }
        guard let textView, let storage = textView.textStorage else { return }
        if !patch(to: merge, storage: storage), !holds(merge, typedIn: regions, storage: storage) {
            let new = merge.outputText as NSString
            let old = storage.string as NSString
            if !new.isEqual(to: old as String) {
                let oldLength = old.length
                let newLength = new.length
                let shorter = min(oldLength, newLength)
                var prefix = 0
                while prefix < shorter, old.character(at: prefix) == new.character(at: prefix) { prefix += 1 }
                var suffix = 0
                while suffix < shorter - prefix,
                      old.character(at: oldLength - 1 - suffix) == new.character(at: newLength - 1 - suffix)
                {
                    suffix += 1
                }
                replace(NSRange(location: prefix, length: oldLength - prefix - suffix),
                        with: new.substring(with: NSRange(location: prefix, length: newLength - prefix - suffix)))
            }
            var starts = [0]
            starts.reserveCapacity(merge.outputLines.count + 1)
            for line in merge.outputLines { starts.append(starts[starts.count - 1] + line.utf16.count) }
            lineStarts = starts
        }
        textMatchesMerge = true
        typed = nil
        textView.tints = Self.tints(merge)
        textView.needsDisplay = true
        ruler?.tints = textView.tints
        ruler?.lineCount = merge.outputLines.count
        ruler?.needsDisplay = true
    }

    /// A tick's change: replaces the text of the regions `merge` re-rendered since the shown merge (one range, from the
    /// first to the last) with their new lines. False (nothing changed) when the text is not the shown merge's Output,
    /// the merges are not of the same load, or every region changed (`show` then compares the whole text).
    private func patch(to merge: ThreeWayMerge, storage: NSTextStorage) -> Bool {
        guard textMatchesMerge, let shown = self.merge, let changed = merge.changedRegions(since: shown),
              changed.count < merge.regions.count, lineStarts.count == shown.outputLines.count + 1,
              lineStarts.last == storage.length
        else { return false }
        guard !changed.isEmpty else { return true }
        let first = changed.lowerBound
        let last = changed.upperBound - 1
        // The regions before `first` did not change: its Output starts on the same line in both.
        let oldLines = shown.regions[first].output.lowerBound..<shown.regions[last].output.upperBound
        let newLines = merge.regions[first].output.lowerBound..<merge.regions[last].output.upperBound
        let start = lineStarts[oldLines.lowerBound]
        let end = lineStarts[oldLines.upperBound]
        replace(NSRange(location: start, length: end - start), with: merge.outputLines[newLines].joined())
        moveLineStarts(oldLines, to: merge.outputLines[newLines])
        return true
    }

    /// A typed edit's change: whether the text already is `merge`'s Output, so nothing is left to replace. It is when
    /// everything typed since it was the shown merge's Output is inside the lines of `regions`, those lines now read as
    /// `merge`'s, and the two merges have the same Output around them. Compares only those lines. False when any of this
    /// does not hold (a line break the merge put back): `show` then compares the whole text.
    private func holds(_ merge: ThreeWayMerge, typedIn regions: ClosedRange<Int>?, storage: NSTextStorage) -> Bool {
        guard let regions, let shown = self.merge, let typed,
              lineStarts.count == shown.outputLines.count + 1, storage.length == lineStarts[lineStarts.count - 1] + typed.delta,
              merge.matchesOutput(of: shown, outside: regions)
        else { return false }
        let oldLines = shown.regions[regions.lowerBound].output.lowerBound..<shown.regions[regions.upperBound].output.upperBound
        let newLines = merge.regions[regions.lowerBound].output.lowerBound..<merge.regions[regions.upperBound].output.upperBound
        let start = lineStarts[oldLines.lowerBound]
        let end = lineStarts[oldLines.upperBound] + typed.delta
        guard typed.range.lowerBound >= start, typed.range.upperBound + typed.delta <= end else { return false }
        // UTF-16 units, not `String ==`: that one takes é and e + U+0301 as equal.
        let new = Array(merge.outputLines[newLines].joined().utf16)
        guard new.count == end - start else { return false }
        var now = [unichar](repeating: 0, count: new.count)
        storage.mutableString.getCharacters(&now, range: NSRange(location: start, length: now.count))
        guard now == new else { return false }
        moveLineStarts(oldLines, to: merge.outputLines[newLines])
        return true
    }

    /// `lineStarts` once `lines` took the place of the lines `oldLines`: theirs, and the later ones moved.
    private func moveLineStarts(_ oldLines: Range<Int>, to lines: ArraySlice<String>) {
        let end = lineStarts[oldLines.upperBound]
        var starts: [Int] = []
        starts.reserveCapacity(lines.count)
        var offset = lineStarts[oldLines.lowerBound]
        for line in lines {
            starts.append(offset)
            offset += line.utf16.count
        }
        let delta = offset - end
        lineStarts.replaceSubrange(oldLines, with: starts)
        if delta != 0 {
            for index in (oldLines.lowerBound + starts.count)..<lineStarts.count { lineStarts[index] += delta }
        }
    }

    /// Replaces `replaced` with `text` as the controller (not a user edit); a caret after it moves with the text after
    /// it, a caret inside it goes to its new end.
    private func replace(_ replaced: NSRange, with text: String) {
        guard let textView, let storage = textView.textStorage else { return }
        let length = (text as NSString).length
        let selection = textView.selectedRange()
        isSyncing = true
        storage.beginEditing()
        storage.replaceCharacters(in: replaced, with: NSAttributedString(string: text, attributes: Self.attributes))
        storage.endEditing()
        isSyncing = false
        let newLength = storage.length
        if selection.location >= NSMaxRange(replaced) {
            let moved = selection.location + (length - replaced.length)
            textView.setSelectedRange(NSRange(location: min(moved, newLength), length: 0))
        } else if selection.location > replaced.location {
            textView.setSelectedRange(NSRange(location: min(replaced.location + length, newLength), length: 0))
        }
    }

    /// A new code font size: the whole text, the typing and the ruler's width take it.
    private func resize() {
        guard let textView, let storage = textView.textStorage else { return }
        Self.applyFont(to: textView)
        isSyncing = true
        storage.setAttributes(Self.attributes, range: NSRange(location: 0, length: storage.length))
        isSyncing = false
        ruler?.fitThickness()
    }

    /// The band of each Output line: magenta for an unresolved conflict (its base text), blue for lines ticked in A,
    /// gold for lines ticked in B, grey for typed lines. Lines outside these have none.
    private static func tints(_ merge: ThreeWayMerge) -> [Int: (fill: NSColor, bar: NSColor?)] {
        var tints: [Int: (fill: NSColor, bar: NSColor?)] = [:]
        for region in merge.regions {
            if region.isManual {
                for line in region.output { tints[line] = (Palette.conflictEditedFill, nil) }
            } else if region.kind == .conflict {
                if region.isUnresolved {
                    for line in region.output {
                        tints[line] = (Palette.conflictUnresolvedFill, Palette.conflictUnresolved)
                    }
                } else {
                    let fromA = region.a.count { merge.isTicked(.a, line: $0) }
                    for (offset, line) in region.output.enumerated() {
                        tints[line] = offset < fromA
                            ? (Palette.conflictAFill, Palette.conflictA) : (Palette.conflictBFill, Palette.conflictB)
                    }
                }
            }
        }
        return tints
    }

    // MARK: Editing

    func textView(_ textView: NSTextView, shouldChangeTextIn range: NSRange, replacementString: String?) -> Bool {
        guard !isSyncing else { return true }
        guard let merge, !merge.regions.isEmpty, let replacementString else { return false }
        let length = (replacementString as NSString).length
        let replaced = range.location..<NSMaxRange(range)
        if textMatchesMerge || typed == nil {
            typed = TextChange(replacing: replaced, with: length)
        } else {
            typed?.add(replacing: replaced, with: length)
        }
        return true
    }

    func textStorage(_ textStorage: NSTextStorage, didProcessEditing editedMask: NSTextStorageEditActions,
                     range editedRange: NSRange, changeInLength delta: Int)
    {
        // The text now holds the typing: no patch until the merge is shown again.
        if !isSyncing, editedMask.contains(.editedCharacters) { textMatchesMerge = false }
    }

    func textDidChange(_ notification: Notification) {
        commitTyping()
    }

    /// Makes what was typed a manual override of the regions it touched: after an edit, and at a composition's end.
    func commitTyping() {
        guard !isSyncing, let typed, let merge, let textView, let view else { return }
        guard !typed.isEmpty else {
            // A cancelled composition: the text is the merge's Output again.
            textMatchesMerge = true
            self.typed = nil
            return
        }
        let starts = lineStarts
        func line(at offset: Int) -> Int {
            var low = 0
            var high = starts.count - 1
            while low < high { // the last line starting at or before `offset`
                let mid = (low + high + 1) / 2
                if starts[mid] <= offset { low = mid } else { high = mid - 1 }
            }
            return low
        }
        // Past the last line (typing at the very end) belongs to the last region that has text.
        func region(of line: Int) -> Int? {
            if line < merge.outputLines.count { return merge.region(containing: line, in: .output) }
            return merge.regions.lastIndex { !$0.output.isEmpty } ?? merge.regions.indices.last
        }
        let range = typed.range
        guard let first = region(of: line(at: range.lowerBound)),
              let last = region(of: line(at: max(range.lowerBound, range.upperBound - 1)))
        else { return }
        let start = min(starts[min(merge.regions[first].output.lowerBound, starts.count - 1)], range.lowerBound)
        // An edit can reach past its regions' text only at the very end of Output (after its last line break).
        let end = max(starts[min(merge.regions[last].output.upperBound, starts.count - 1)], range.upperBound)
        let text = textView.string as NSString
        let span = NSRange(location: start, length: end + typed.delta - start)
        guard NSMaxRange(span) <= text.length else { return }
        guard let edited = view.onEdit(text.substring(with: span), first...last) else { return }
        // The merge may differ from what was typed (a line break between two regions comes back): show it.
        show(edited, typedIn: first...last)
    }

    #if DEBUG
    /// DEBUG `-HistqUIWalk type-conflict` for this view's tab: one key at the end of Output through the text view's
    /// `insertText`, so the real edit path runs (`shouldChangeTextIn`, `textDidChange`, `onEdit`), as `-HistqEditorRun`'s
    /// `append` does in the file editor. Nothing while Output is read-only.
    @objc private func walkStep(_ note: Notification) {
        guard let request = UIWalkStep.request(note), request.step == .typeConflict, let session = view?.walkSession,
              note.object as? RepoSession === session, let textView, textView.isEditable
        else { return }
        let end = (textView.string as NSString).length
        textView.setSelectedRange(NSRange(location: end, length: 0))
        textView.insertText(UIWalkStep.key(request.index, arg: request.arg),
                            replacementRange: NSRange(location: end, length: 0))
        request.step.done(request.index, "output \(end) -> \((textView.string as NSString).length)")
    }
    #endif
}

/// Output's text view: draws each line's band behind the text, full width, at its fixed line position (the ruler draws
/// the band's start and its edge bar under the number). Esc does nothing here (no completion list).
final class ConflictTextView: NSTextView {
    weak var controller: ConflictOutputController?
    var tints: [Int: (fill: NSColor, bar: NSColor?)] = [:]

    override func drawBackground(in rect: NSRect) {
        super.drawBackground(in: rect)
        let height = ConflictLayout.lineHeight
        let top = textContainerInset.height
        let first = max(0, Int(((rect.minY - top) / height).rounded(.down)))
        let last = Int(((rect.maxY - top) / height).rounded(.up))
        guard first <= last else { return }
        let width = max(bounds.width, visibleRect.maxX)
        for line in first...last {
            guard let tint = tints[line] else { continue }
            let y = top + CGFloat(line) * height
            tint.fill.setFill()
            NSRect(x: 0, y: y, width: width, height: height).fill(using: .sourceOver)
        }
    }

    override func cancelOperation(_ sender: Any?) {}

    /// A composition cancelled here (no marked text left) ends without `textDidChange`, though it may have replaced the
    /// selection.
    override func setMarkedText(_ string: Any, selectedRange: NSRange, replacementRange: NSRange) {
        super.setMarkedText(string, selectedRange: selectedRange, replacementRange: replacementRange)
        if !hasMarkedText() { controller?.commitTyping() }
    }
}

/// Output's line numbers, at the same fixed line positions as the text, over the line's band (the text view's) with its
/// edge bar at the far left. The file editor's ruler (`EditorLineRuler`) is one too, with a mode for wrapped lines.
class ConflictLineRuler: NSRulerView {
    var tints: [Int: (fill: NSColor, bar: NSColor?)] = [:]
    var lineCount = 0 {
        didSet { fitThickness() }
    }

    /// As wide as the largest line number at the code font size.
    func fitThickness() {
        let digits = max(3, String(lineCount).count)
        let thickness = CGFloat(digits) * DiffLayout.charWidth + 16
        if abs(ruleThickness - thickness) > 0.5 { ruleThickness = thickness }
    }

    private(set) weak var textView: NSTextView?

    init(textView: NSTextView) {
        self.textView = textView
        super.init(scrollView: nil, orientation: .verticalRuler)
        clientView = textView
        ruleThickness = 3 * DiffLayout.charWidth + 16
    }

    @available(*, unavailable)
    required init(coder: NSCoder) { fatalError("init(coder:) is not used") }

    override var isOpaque: Bool { false }
    override var isFlipped: Bool { true }
    override var requiredThickness: CGFloat { ruleThickness }

    private static var styles: [CGFloat: [NSAttributedString.Key: Any]] = [:]

    /// The numbers' attributes at the current code font size, made once per size.
    static var attributes: [NSAttributedString.Key: Any] {
        let metrics = DiffLayout.metrics
        if let attributes = styles[metrics.size] { return attributes }
        let style = NSMutableParagraphStyle()
        style.alignment = .right
        let attributes: [NSAttributedString.Key: Any] = [
            .font: metrics.numberFont, .foregroundColor: Palette.diffLineNumber, .paragraphStyle: style,
        ]
        styles[metrics.size] = attributes
        return attributes
    }

    override func draw(_ dirtyRect: NSRect) {
        drawHashMarksAndLabels(in: dirtyRect)
    }

    override func drawHashMarksAndLabels(in rect: NSRect) {
        guard let textView, lineCount > 0 else { return }
        let height = ConflictLayout.lineHeight
        let visible = textView.visibleRect
        let top = textView.textContainerInset.height
        let first = max(0, Int(((visible.minY - top) / height).rounded(.down)))
        let last = min(lineCount - 1, Int(((visible.maxY - top) / height).rounded(.up)))
        guard first <= last else { return }
        let numberHeight = DiffLayout.numberFont.boundingRectForFont.height
        let attributes = Self.attributes
        for line in first...last {
            let y = convert(NSPoint(x: 0, y: top + CGFloat(line) * height), from: textView).y
            if let tint = tints[line] {
                tint.fill.setFill()
                NSRect(x: 0, y: y, width: bounds.width, height: height).fill(using: .sourceOver)
                if let bar = tint.bar {
                    bar.setFill()
                    NSRect(x: 0, y: y, width: ConflictLayout.barWidth, height: height).fill()
                }
            }
            NSString(string: "\(line + 1)").draw(
                in: NSRect(x: 0, y: y + (height - numberHeight) / 2, width: ruleThickness - 8, height: height),
                withAttributes: attributes)
        }
    }
}
