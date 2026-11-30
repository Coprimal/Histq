// Draws one row of the commit graph with Core Graphics: the faint band in the node's lane color, the line from the
// row's ref badges to its node, the lane lines (rounded where they bend into or out of the node) and the node itself.
// Nothing here allocates per row beyond what Core Graphics needs: colors are palette tokens resolved at draw time and
// the initials' strings are cached.
import AppKit
import HistqCore

/// The graph's lane color set (`PrefKey.laneColors`): its palette, how lanes take it and its line width.
enum LaneColors: String, CaseIterable {
    /// 8 colors far apart in hue, each line keeping its own to its end; 1.5 pt lines. The default.
    case vivid
    /// 10 colors in hue order, one per column, so side-by-side lanes run like a rainbow; 2 pt lines.
    case gradient

    var title: String { rawValue.capitalized }
    var coloring: GraphLayout.Coloring { self == .gradient ? .column : .branch }
    var colors: GraphLaneSet { self == .gradient ? Palette.graphGradient : Palette.graphVivid }
    /// 2 pt lands on whole device pixels on Retina, so Gradient's darker hues stay full (user, 2026-11-20).
    var lineWidth: CGFloat { self == .gradient ? 2 : 1.5 }

    /// The stored preference; anything else reads as Vivid.
    static var stored: LaneColors {
        Preferences.defaults.string(forKey: PrefKey.laneColors.rawValue).flatMap(Self.init(rawValue:)) ?? .vivid
    }
}

/// One lane color set's colors, by palette index: lines and nodes, row bands, branch badges.
struct GraphLaneSet {
    let lines: [NSColor]
    /// The faint band from a node to the graph column's edge: its lane color at 0.09, so the lane lines over it stay
    /// easy to see (user, 2026-11-19).
    let bands: [NSColor]
    /// The selected row's band: its lane color at 0.28, so the selection reads at a glance (user, 2026-11-19).
    let selectedBands: [NSColor]
    /// A branch badge's fill: its row's lane color at 0.38.
    let badgeFills: [NSColor]
    /// The checked-out branch's badge: brighter, its lane color at 0.6.
    let headBadgeFills: [NSColor]

    init(_ colors: [NSColor]) {
        lines = colors
        bands = colors.map { $0.withAlphaComponent(0.09) }
        selectedBands = colors.map { $0.withAlphaComponent(0.28) }
        badgeFills = colors.map { $0.withAlphaComponent(0.38) }
        headBadgeFills = colors.map { $0.withAlphaComponent(0.6) }
    }
}

/// Sizes of the graph, from the row height (`PrefKey.rowDensity`) and the text size (`PrefKey.textSize`), and its lane
/// colors (`PrefKey.laneColors`).
struct GraphMetrics: Equatable {
    let rowHeight: CGFloat
    /// The cells' fonts; kept apart from `rowHeight`, which a text size changes only in a short row.
    let textSize: TextSize
    let laneColors: LaneColors

    /// "compact", "regular" (the default) or "comfortable"; anything else reads as regular. A row is at least one line
    /// of `textSize`'s body text and 5 pt above and below it: the same heights as before at Regular and Small, Compact
    /// 28 at Large.
    init(density: String, textSize: TextSize = .regular, laneColors: LaneColors = .vivid) {
        // Regular 32 -> 30 and Comfortable 38 -> 34 (user, 2026-11-19): a little tighter, still above Compact.
        let height: CGFloat = switch density {
        case "compact": 26
        case "comfortable": 34
        default: 30
        }
        rowHeight = max(height, textSize.lineHeight + 10)
        self.textSize = textSize
        self.laneColors = laneColors
    }

    /// The height shared by the band, its edge bar, the selection and the node (the avatar), centered in the row: a
    /// 3 pt gap above and below, where the lane lines run between two rows (20 / 24 / 28 pt).
    var bandHeight: CGFloat { rowHeight - 6 }
    /// A commit's node (its avatar's circle): as tall as the band.
    var nodeDiameter: CGFloat { bandHeight }
    /// From one lane's center to the next: a node and a small gap.
    var laneWidth: CGFloat { nodeDiameter + 4 }
    /// Before lane 0.
    var leading: CGFloat { 6 }
    /// After the last lane at the column's widest (`width(lanes:)`): the gap between its node and the band's 2 pt bar
    /// at the column's right edge (4 times the 6 pt it was).
    var trailing: CGFloat { 24 }
    /// The least gap between a node's right edge and the column's right edge: a narrower column shrinks the gap down to
    /// this, then pushes the right-most nodes left (`drawnX`), so a width saved before `trailing` grew still shows its
    /// lanes.
    var minTrailing: CGFloat { 6 }
    /// A merge commit's dot: scales with the node, kept even so it centers on whole pixels.
    var mergeDotDiameter: CGFloat { 2 * (nodeDiameter * 0.2).rounded() }
    var lineWidth: CGFloat { laneColors.lineWidth }
    /// A thickened line: the armed or focused line (`GraphRowDrawing.lineOwner`).
    var boldLineWidth: CGFloat { lineWidth + 1.5 }
    /// The radius of a line's bend into or out of a node: a third of the node.
    var bendRadius: CGFloat { (nodeDiameter / 3).rounded() }
    /// The band's, the selection's and the badges' inset from the row's top and bottom.
    var bandInset: CGFloat { (rowHeight - bandHeight) / 2 }

    /// The center of `lane`, from the graph column's left edge.
    func x(lane: Int) -> CGFloat { leading + CGFloat(lane) * laneWidth + laneWidth / 2 }

    /// The graph column's width that shows `lanes` lanes.
    func width(lanes: Int) -> CGFloat { leading + CGFloat(lanes) * laneWidth + trailing }

    /// The narrowest graph column: lane 0's node and `minTrailing` after it, where every lane has folded onto lane 0.
    var minColumnWidth: CGFloat { x(lane: 0) + nodeDiameter / 2 + minTrailing }

    /// The right-most node center a graph column `width` wide has room for (`minTrailing` after the node), never left
    /// of lane 0's.
    func foldLimit(width: CGFloat) -> CGFloat { max(x(lane: 0), width - minTrailing - nodeDiameter / 2) }

    /// Where `lane`'s node is drawn in a graph column `width` wide, from its left edge: its own center, or the fold
    /// limit when the column has no room for it. The column folds continuously: narrowed point by
    /// point, the right-most node slides left, pinned to the right edge, onto its left neighbour's line, then both
    /// slide together, down to lane 0.
    func drawnX(lane: Int, width: CGFloat) -> CGFloat { min(x(lane: lane), foldLimit(width: width)) }

    /// `lane` has no room in a graph column `width` wide: its node is pushed left (`drawnX`) and its lines are not
    /// drawn. Lane 0 never is.
    func isPinned(lane: Int, width: CGFloat) -> Bool { x(lane: lane) > foldLimit(width: width) + 0.001 }

    /// The lane lines' opacity in a graph column `width` wide, for a log of `logLanes` lanes: 1 until lane 1 is pinned,
    /// then fading to 0 as lane 1's nodes slide onto lane 0, so the narrowest column draws no lane line at all
    /// (the collapsed column) without a pop. A one-lane log keeps its line.
    func lineAlpha(width: CGFloat, logLanes: Int) -> CGFloat {
        guard logLanes > 1 else { return 1 }
        return min(1, max(0, (foldLimit(width: width) - x(lane: 0)) / laneWidth))
    }
}

/// What a row's node stands for.
enum GraphNodeStyle: Equatable {
    /// A commit: its author's initials (5.2 adds the avatar).
    case commit(initials: String)
    /// A merge commit: a small dot.
    case merge
    /// The working tree's changes: a dashed circle.
    case wip
    /// A stash: a dashed square around a tray.
    case stash
}

@MainActor
enum GraphRowDrawing {
    /// The line from a row's badges to its node: full on the checked-out branch's row (or a detached HEAD's), thinner
    /// and a little fainter on every other branch's, so the checked-out one stands out.
    static func refsLineWidth(isHead: Bool) -> CGFloat { isHead ? 1.5 : 1 }
    static func refsLineAlpha(isHead: Bool) -> CGFloat { isHead ? 1 : 0.7 }

    /// Draws `row` in `bounds` (a flipped view's bounds, the graph column's cell), clipped to it. `hasRefs` draws the
    /// line from the column's left edge (where the ref badges' line ends) to the node, at `refsAlpha` (a ghost badge's
    /// is faded), `refsLineWidth(isHead:)` thick. `avatar`, when given, fills the node. `nodeAlpha` fades the row's own band, refs line and node
    /// (another worktree's row), not the lanes passing by. `isSegmentFaded` tells, by `GraphSegment.owner`, the lines
    /// drawn at `Palette.graphOtherWorktreeAlpha` (another worktree's branch). `isSegmentBold` tells, by owner, the lines
    /// drawn `boldLineWidth` thick (the armed or focused line), and `boldsRefsLine` the refs line. `selected` draws the
    /// band brighter (the selected row).
    ///
    /// When `bounds` is too narrow for the log's `logLanes`, the right-most lanes fold continuously
    /// (`GraphMetrics.drawnX`): their nodes are pushed left, over their neighbours' lines, and the lines of a pinned
    /// lane are not drawn. A line between an unpinned lane and a pinned one is drawn only when its pinned end is this
    /// row's node (it then ends under the node); one that would run on down or up a pinned lane is left out, so no
    /// line dangles. As lane 1 folds onto lane 0 the remaining lines fade out (`GraphMetrics.lineAlpha`): the
    /// narrowest column draws none (the collapsed column), the nodes' ring colors and the band's edge bar tell
    /// the branches apart.
    static func draw(
        _ row: GraphRow, node: GraphNodeStyle, hasRefs: Bool, hasHeadRef: Bool = false, refsAlpha: CGFloat = 1,
        nodeAlpha: CGFloat = 1,
        isSegmentFaded: (Int32) -> Bool = { _ in false }, isSegmentBold: (Int32) -> Bool = { _ in false },
        boldsRefsLine: Bool = false, selected: Bool = false, avatar: NSImage?, metrics: GraphMetrics, logLanes: Int, in bounds: CGRect, context: CGContext
    ) {
        context.saveGState()
        defer { context.restoreGState() }
        context.clip(to: bounds)

        let width = bounds.width
        let nodeX = bounds.minX + metrics.drawnX(lane: row.lane, width: width)
        let midY = bounds.midY
        let laneColor = Palette.graphLane(row.color, metrics.laneColors)

        // The band, from the node to the column's edge, ending in a 2 pt bar in the lane color (the band's edge bar).
        let band = CGRect(x: nodeX, y: midY - metrics.bandHeight / 2,
                          width: max(0, bounds.maxX - nodeX), height: metrics.bandHeight)
        if band.width > 0 {
            context.setAlpha(nodeAlpha)
            Palette.graphLaneBand(row.color, metrics.laneColors, selected: selected).setFill()
            context.fill(band)
            laneColor.setFill()
            context.fill(CGRect(x: bounds.maxX - 2, y: band.minY, width: 2, height: band.height))
            context.setAlpha(1)
        }

        context.setLineWidth(metrics.lineWidth)
        context.setLineCap(.round)
        context.setLineJoin(.round)

        if hasRefs {
            let alpha = refsAlpha * nodeAlpha
            (alpha < 1 ? laneColor.withAlphaComponent(alpha) : laneColor).setStroke()
            context.setLineWidth(boldsRefsLine ? metrics.boldLineWidth : refsLineWidth(isHead: hasHeadRef))
            context.move(to: CGPoint(x: bounds.minX, y: midY))
            context.addLine(to: CGPoint(x: nodeX, y: midY))
            context.strokePath()
            context.setLineWidth(metrics.lineWidth)
        }

        // The same for every row of the column, so the lines never break between rows.
        let lineAlpha = metrics.lineAlpha(width: width, logLanes: logLanes)
        if lineAlpha > 0.01 {
            // Faded, the lines go through one layer: the halves that meet under a node would otherwise darken there.
            let fades = lineAlpha < 0.99
            if fades {
                context.setAlpha(lineAlpha)
                context.beginTransparencyLayer(auxiliaryInfo: nil)
            }
            func alpha(_ segment: GraphSegment) -> CGFloat {
                isSegmentFaded(segment.owner) ? Palette.graphOtherWorktreeAlpha : 1
            }
            for segment in row.top where shows(segment, top: true, row: row, metrics: metrics, width: width) {
                stroke(segment, top: true, alpha: alpha(segment), bold: isSegmentBold(segment.owner), metrics: metrics,
                       bounds: bounds, context: context)
            }
            for segment in row.bottom where shows(segment, top: false, row: row, metrics: metrics, width: width) {
                stroke(segment, top: false, alpha: alpha(segment), bold: isSegmentBold(segment.owner), metrics: metrics,
                       bounds: bounds, context: context)
            }
            if fades {
                context.endTransparencyLayer()
                context.setAlpha(1)
            }
        }

        let center = CGPoint(x: nodeX, y: midY)
        let fadesNode = nodeAlpha < 0.99
        if fadesNode {
            // The surface first, at full opacity: the lines ending under the node do not show through it.
            let diameter = metrics.nodeDiameter - 2
            Palette.graphSurface.setFill()
            context.fillEllipse(in: CGRect(x: center.x - diameter / 2, y: center.y - diameter / 2,
                                           width: diameter, height: diameter))
            context.setAlpha(nodeAlpha)
            context.beginTransparencyLayer(auxiliaryInfo: nil)
        }
        drawNode(node, color: laneColor, band: Palette.graphLaneBand(row.color, metrics.laneColors), avatar: avatar,
                 center: center, metrics: metrics, context: context)
        if fadesNode {
            context.endTransparencyLayer()
            context.setAlpha(1)
        }
    }

    /// A segment's edge end (top or bottom) must be on an unpinned lane; its center end may also be `row`'s node.
    private static func shows(
        _ segment: GraphSegment, top: Bool, row: GraphRow, metrics: GraphMetrics, width: CGFloat
    ) -> Bool {
        func shows(_ lane: Int, atCenter: Bool) -> Bool {
            !metrics.isPinned(lane: lane, width: width) || (atCenter && lane == row.lane)
        }
        return shows(segment.from, atCenter: !top) && shows(segment.to, atCenter: top)
    }

    /// Where `stroke` draws a line piece: its start, its corner and its end. A bend runs from the start to the corner
    /// and on to the end, rounded at the corner; a straight piece runs from the start to the end (its corner is its
    /// end). Lanes are at their drawn x (`GraphMetrics.drawnX`).
    private static func points(
        _ segment: GraphSegment, top: Bool, metrics: GraphMetrics, bounds: CGRect
    ) -> (start: CGPoint, corner: CGPoint, end: CGPoint) {
        let fromX = bounds.minX + metrics.drawnX(lane: segment.from, width: bounds.width)
        let toX = bounds.minX + metrics.drawnX(lane: segment.to, width: bounds.width)
        let midY = bounds.midY
        switch (segment.shape, top) {
        case (.bendIn, _):
            // Down lane `from`, then across to the node.
            return (CGPoint(x: fromX, y: bounds.minY), CGPoint(x: fromX, y: midY), CGPoint(x: toX, y: midY))
        case (.bendOut, _):
            // Across from the node, then down lane `to`.
            return (CGPoint(x: fromX, y: midY), CGPoint(x: toX, y: midY), CGPoint(x: toX, y: bounds.maxY))
        case (.straight, true):
            let end = CGPoint(x: toX, y: midY)
            return (CGPoint(x: fromX, y: bounds.minY), end, end)
        case (.straight, false):
            let end = CGPoint(x: toX, y: bounds.maxY)
            return (CGPoint(x: fromX, y: midY), end, end)
        }
    }

    /// One line piece, `boldLineWidth` thick when `bold`. Top half: from the row's top edge at lane `from` to the center
    /// at lane `to`. Bottom half: from the center at `from` to the bottom edge at `to` (`points`). Bends turn with
    /// `bendRadius` (less when the lanes are closer; none when a folded node sits on the other lane: the bend is then a
    /// straight line).
    private static func stroke(
        _ segment: GraphSegment, top: Bool, alpha: CGFloat, bold: Bool, metrics: GraphMetrics, bounds: CGRect,
        context: CGContext
    ) {
        let (start, corner, end) = points(segment, top: top, metrics: metrics, bounds: bounds)
        let radius = min(metrics.bendRadius, abs(end.x - start.x), bounds.height / 2)
        let color = Palette.graphLane(segment.color, metrics.laneColors)
        (alpha < 1 ? color.withAlphaComponent(alpha) : color).setStroke()
        if segment.isDashed { context.setLineDash(phase: 0, lengths: [3, 3]) }
        if bold { context.setLineWidth(metrics.boldLineWidth) }
        context.move(to: start)
        if segment.shape != .straight {
            context.addArc(tangent1End: corner, tangent2End: end, radius: radius)
        }
        context.addLine(to: end)
        context.strokePath()
        if bold { context.setLineWidth(metrics.lineWidth) }
        if segment.isDashed { context.setLineDash(phase: 0, lengths: []) }
    }

    /// `point` is inside `row`'s node circle, in the coordinates `draw` draws `row` in `bounds`.
    static func isOnNode(at point: CGPoint, row: GraphRow, metrics: GraphMetrics, in bounds: CGRect) -> Bool {
        let radius = metrics.nodeDiameter / 2
        let dx = point.x - (bounds.minX + metrics.drawnX(lane: row.lane, width: bounds.width))
        let dy = point.y - bounds.midY
        return dx * dx + dy * dy < radius * radius
    }

    /// The owner (`GraphSegment.owner`) of the line within 8 pt of `point`, in the coordinates `draw` draws `row` in
    /// `bounds`: a lane line `draw` shows (a bend as its two straight runs), or the refs line when `hasRefs`, which
    /// stands for the row's own commit `ownIndex`. The nearest wins; on a tie the line drawn last (the one on top).
    /// Nil on the node (`isOnNode`), where the lines are invisible (`GraphMetrics.lineAlpha`), and for a synthetic
    /// row's line (owner below 0).
    static func lineOwner(
        at point: CGPoint, row: GraphRow, ownIndex: Int32, hasRefs: Bool, metrics: GraphMetrics, logLanes: Int,
        in bounds: CGRect
    ) -> Int32? {
        let width = bounds.width
        let center = CGPoint(x: bounds.minX + metrics.drawnX(lane: row.lane, width: width), y: bounds.midY)
        guard !isOnNode(at: point, row: row, metrics: metrics, in: bounds),
              metrics.lineAlpha(width: width, logLanes: logLanes) > 0.01 else { return nil }

        let tolerance: CGFloat = 8
        var best: Int32?
        var bestDistance = tolerance * tolerance
        func consider(_ owner: Int32, _ distance: CGFloat) {
            guard owner >= 0, distance <= bestDistance else { return }
            best = owner
            bestDistance = distance
        }
        if hasRefs {
            consider(ownIndex, squaredDistance(point, CGPoint(x: bounds.minX, y: center.y), center))
        }
        func consider(segment: GraphSegment, top: Bool) {
            guard segment.owner >= 0, shows(segment, top: top, row: row, metrics: metrics, width: width) else { return }
            let (start, corner, end) = points(segment, top: top, metrics: metrics, bounds: bounds)
            consider(segment.owner, min(squaredDistance(point, start, corner), squaredDistance(point, corner, end)))
        }
        for segment in row.top { consider(segment: segment, top: true) }
        for segment in row.bottom { consider(segment: segment, top: false) }
        return best
    }

    /// The squared distance from `point` to the line piece from `a` to `b`.
    private static func squaredDistance(_ point: CGPoint, _ a: CGPoint, _ b: CGPoint) -> CGFloat {
        let abX = b.x - a.x, abY = b.y - a.y
        let length = abX * abX + abY * abY
        let t = length > 0 ? min(1, max(0, ((point.x - a.x) * abX + (point.y - a.y) * abY) / length)) : 0
        let x = a.x + t * abX - point.x, y = a.y + t * abY - point.y
        return x * x + y * y
    }

    private static func drawNode(
        _ node: GraphNodeStyle, color: NSColor, band: NSColor, avatar: NSImage?, center: CGPoint,
        metrics: GraphMetrics, context: CGContext
    ) {
        let diameter = metrics.nodeDiameter
        switch node {
        case .merge:
            let dot = metrics.mergeDotDiameter
            color.setFill()
            context.fillEllipse(in: CGRect(x: center.x - dot / 2, y: center.y - dot / 2, width: dot, height: dot))
        case .wip:
            let rect = CGRect(x: center.x - diameter / 2 + 1, y: center.y - diameter / 2 + 1,
                              width: diameter - 2, height: diameter - 2)
            Palette.graphSurface.setFill()
            context.fillEllipse(in: rect)
            band.setFill()
            context.fillEllipse(in: rect)
            color.setStroke()
            context.setLineWidth(1.5)
            context.setLineDash(phase: 0, lengths: [2.5, 2.5])
            context.strokeEllipse(in: rect)
            context.setLineDash(phase: 0, lengths: [])
            context.setLineWidth(metrics.lineWidth)
        case .stash:
            // The WIP circle's size, as a square.
            let rect = CGRect(x: center.x - diameter / 2 + 1, y: center.y - diameter / 2 + 1,
                              width: diameter - 2, height: diameter - 2)
            let path = CGPath(roundedRect: rect, cornerWidth: 2, cornerHeight: 2, transform: nil)
            Palette.graphSurface.setFill()
            context.addPath(path)
            context.fillPath()
            band.setFill()
            context.addPath(path)
            context.fillPath()
            color.setStroke()
            context.setLineWidth(1.5)
            context.setLineDash(phase: 0, lengths: [2.5, 2.5])
            context.addPath(path)
            context.strokePath()
            context.setLineDash(phase: 0, lengths: [])
            context.setLineWidth(metrics.lineWidth)
            if let tray = trayIcon(color: color, nodeDiameter: diameter) {
                let size = tray.size
                tray.draw(in: CGRect(x: center.x - size.width / 2, y: center.y - size.height / 2,
                                     width: size.width, height: size.height),
                          from: .zero, operation: .sourceOver, fraction: 1, respectFlipped: true, hints: nil)
            }
        case .commit(let initials):
            let rect = CGRect(x: center.x - diameter / 2, y: center.y - diameter / 2, width: diameter, height: diameter)
            color.setFill()
            context.fillEllipse(in: rect)
            if let avatar {
                // A ring of the lane color around the avatar, as thick as the lines.
                let inner = rect.insetBy(dx: metrics.lineWidth, dy: metrics.lineWidth)
                context.saveGState()
                context.addEllipse(in: inner)
                context.clip()
                avatar.draw(in: inner)
                context.restoreGState()
            } else if !initials.isEmpty {
                let text = initialsString(initials, size: metrics.nodeDiameter)
                let size = text.size()
                text.draw(at: CGPoint(x: center.x - size.width / 2, y: center.y - size.height / 2))
            }
        }
    }

    /// The stash node's tray symbols, by color and node size: one per lane color.
    private static var trayCache: [String: NSImage] = [:]

    private static func trayIcon(color: NSColor, nodeDiameter: CGFloat) -> NSImage? {
        let key = "\(color)|\(nodeDiameter)"
        if let cached = trayCache[key] { return cached }
        let config = NSImage.SymbolConfiguration(pointSize: (nodeDiameter * 0.5).rounded(), weight: .semibold)
            .applying(.init(paletteColors: [color]))
        let image = NSImage(systemSymbolName: "tray", accessibilityDescription: nil)?.withSymbolConfiguration(config)
        trayCache[key] = image
        return image
    }

    /// The initials' strings, by initials and node size: a few hundred at most in any repo.
    private static var initialsCache: [String: NSAttributedString] = [:]

    private static func initialsString(_ initials: String, size: CGFloat) -> NSAttributedString {
        let key = "\(initials)|\(size)"
        if let cached = initialsCache[key] { return cached }
        let font = NSFont.systemFont(ofSize: (size * 0.42).rounded(), weight: .semibold)
        let string = NSAttributedString(
            string: initials, attributes: [.font: font, .foregroundColor: Palette.graphNodeText])
        initialsCache[key] = string
        return string
    }

    /// Up to two letters: the first of the name's first and last words (`Ada Lovelace` -> `AL`).
    static func initials(of name: String) -> String {
        let words = name.split(whereSeparator: { $0 == " " || $0 == "." || $0 == "_" || $0 == "-" })
        guard let first = words.first?.first else { return "" }
        guard words.count > 1, let last = words.last?.first else { return String(first).uppercased() }
        return (String(first) + String(last)).uppercased()
    }
}

/// The graph column's cell: draws its row with `GraphRowDrawing`. Reused by the table as it scrolls.
final class GraphCellView: NSView {
    var row: GraphRow?
    var node: GraphNodeStyle = .merge
    var hasRefs = false
    /// The row shows only a ghost badge (`RefBadge.isGhost`): its line to the node is faded.
    var hasGhostRef = false
    /// The row shows the checked-out branch's badge (or a detached HEAD's): its line to the node stays full width.
    var hasHeadRef = false
    /// Another worktree's faded row, or a row of a branch the graph search did not match: its band, refs line and node
    /// are faded (`Palette.graphOtherWorktreeAlpha`).
    var isFaded = false
    /// The lines of another worktree's faded branch, or of a branch the search did not match, by `GraphSegment.owner`.
    var isSegmentFaded: (Int32) -> Bool = { _ in false }
    /// The armed or focused line's segments, by `GraphSegment.owner`: drawn `GraphMetrics.boldLineWidth` thick.
    var isSegmentBold: (Int32) -> Bool = { _ in false }
    /// The row's commit is on the armed or focused line: its refs line is drawn bold too.
    var boldsRefsLine = false
    /// 5.2's avatar for the node; initials while nil.
    var avatar: NSImage?
    var metrics = GraphMetrics(density: "regular")
    /// The most lanes a row of the loaded log draws in: with one visible lane, a log of more draws no lines.
    var logLanes = 1

    override var isFlipped: Bool { true }
    override var isOpaque: Bool { false }

    override func draw(_ dirtyRect: NSRect) {
        guard let row, let context = NSGraphicsContext.current?.cgContext else { return }
        GraphRowDrawing.draw(row, node: node, hasRefs: hasRefs || hasGhostRef, hasHeadRef: hasHeadRef,
                             refsAlpha: hasRefs ? GraphRowDrawing.refsLineAlpha(isHead: hasHeadRef) : Palette.graphGhostAlpha,
                             nodeAlpha: isFaded ? Palette.graphOtherWorktreeAlpha : 1, isSegmentFaded: isSegmentFaded,
                             isSegmentBold: isSegmentBold, boldsRefsLine: boldsRefsLine,
                             selected: (superview as? NSTableRowView)?.isSelected ?? false, avatar: avatar, metrics: metrics,
                             logLanes: logLanes, in: bounds, context: context)
    }
}

extension Palette {
    /// A `GraphRow` or `GraphSegment` color: its lane color, or the grey of stashes and other worktrees' WIP rows.
    static func graphLane(_ color: Int, _ set: LaneColors) -> NSColor {
        guard color != GraphLayout.stashColor else { return graphStash }
        let lines = set.colors.lines
        return lines[color % lines.count]
    }

    /// The band of a row of `color`, brighter on the selected row.
    static func graphLaneBand(_ color: Int, _ set: LaneColors, selected: Bool = false) -> NSColor {
        if color == GraphLayout.stashColor { return selected ? graphStashSelectedBand : graphStashBand }
        let bands = selected ? set.colors.selectedBands : set.colors.bands
        return bands[color % bands.count]
    }
}
