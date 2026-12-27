// The order rules of a window's tabs: worktree tabs of one repo sit side by side in a box, manual groups hold whole
// boxes and plain tabs, pinned tabs come first and are never grouped, and the archive's tabs (the popped-out archived
// tab, then every tab of its repo, one box) stay last. The rules are the Rust core's (core/histq-core/src/tabs.rs).
// Works on plain values, so the app maps its tabs in and reads the order, groups and pins back out.
import Foundation

public enum TabArrangement {
    /// One tab as the rules see it.
    public struct Entry: Equatable, Sendable {
        public var id: UUID
        /// The repository key its worktree tabs share; nil for a tab with no repository.
        public var repo: String?
        /// The manual group it is in.
        public var group: UUID?
        public var pinned: Bool
        /// The popped-out archived tab; the tabs of its repo join it in the archive (`normalized`).
        public var archived: Bool

        public init(id: UUID, repo: String? = nil, group: UUID? = nil, pinned: Bool = false, archived: Bool = false) {
            self.id = id
            self.repo = repo
            self.group = group
            self.pinned = pinned
            self.archived = archived
        }
    }

    /// The tabs in their new order, with their group and pin updated, and the groups that still have a tab.
    public struct Arrangement: Equatable, Sendable {
        public var tabs: [Entry]
        public var groups: Set<UUID>

        public init(tabs: [Entry], groups: Set<UUID>) {
            self.tabs = tabs
            self.groups = groups
        }
    }

    /// A part of the tab row: a manual group (of boxes and tabs), a worktree box (of tabs), or a plain tab.
    public indirect enum Segment: Equatable, Sendable {
        case group(UUID, [Segment])
        case box(String, [UUID])
        case tab(UUID)
    }

    /// Puts `tabs` in order. The archive's tabs go last, ungrouped and unpinned: the archived tab, then the other tabs
    /// of its repo, those after it first, then those before it, each in their order (a repo's tabs always stay
    /// together; a new one, added before it, comes last). Each repo's tabs gather right after its first
    /// tab, the others keeping their order; a box with a pinned tab is pinned whole, else it takes the group of its
    /// first grouped tab. Each group's boxes and tabs gather right after its first one. Pinned tabs lose their group
    /// and come first, each side keeping its order.
    public static func normalized(_ tabs: [Entry]) -> Arrangement {
        var request = Request()
        request.add(tabs)
        return request.arrangement(normalizedCall, of: tabs)
    }

    /// The row's parts in order, read from neighbors only (pass tabs in `normalized` order): a run of two or more tabs
    /// of one repo is a box (the archive's tabs too, the archived tab first), a run of one group's boxes and tabs is a
    /// group. Pinned and archived tabs are in no group.
    public static func segments(_ tabs: [Entry]) -> [Segment] {
        var request = Request()
        request.add(tabs)
        return request.send(segmentsCall) { reply in
            var segments: [Segment] = []
            var parts: [Segment] = []
            var start = 0
            for at in stride(from: 0, to: reply.bytes.count, by: 8) {
                let group = reply.u32(at: at)
                let run = tabs[start ..< start + reply.u32(at: at + 4)]
                parts.append(run.count > 1 ? .box(run[start].repo!, run.map(\.id)) : .tab(run[start].id))
                start = run.endIndex
                // The next part may be of the same group.
                if at + 8 < reply.bytes.count, reply.u32(at: at + 8) == group { continue }
                segments += request.groups.value(group).map { [.group($0, parts)] } ?? parts
                parts = []
            }
            return segments
        }
    }

    /// What a drag moves: one tab, a whole worktree box (the tabs of its repo), or a whole manual group.
    public enum Unit: Equatable, Sendable {
        case tab(UUID)
        case box(String)
        case group(UUID)
    }

    /// The allowed places for `unit` once moved (pass `tabs` in `normalized` order). A place is the index of the
    /// unit's first tab in the resulting order, that is where its tabs go among the other tabs. The unit stays in the
    /// pinned or unpinned area, before the archive's tabs; it never splits a box, nor a group other than
    /// `targetGroup`; with `targetGroup` set it stays inside that group's tabs (either edge joins it), with nil it stays
    /// out of every group. A box tab's own unit only reorders inside its box. `targetGroup` is ignored for a pinned
    /// unit, a box tab's own unit and a `.group` unit (always among top-level places), and when the move leaves the
    /// target group with no other tab (the unit then keeps it, at any top-level place). Empty for the archive's tabs.
    public static func destinations(for unit: Unit, targetGroup: UUID?, in tabs: [Entry]) -> [Int] {
        var request = Request()
        request.add(unit, targetGroup)
        request.add(tabs)
        return request.send(destinationsCall) { reply in
            (0 ..< reply.bytes.count / 4).map { reply.u32(at: $0 * 4) }
        }
    }

    /// Moves `unit` to `index`, one of `destinations(for:targetGroup:in:)` with `targetGroup` = `group` (pass `tabs`
    /// in `normalized` order; any other index leaves the order as it is). The unit's tabs take `group`, except a pinned
    /// tab (never in a group), a `.group` unit (keeps its id) and a box tab's own unit (keeps its box's group).
    public static func move(unit: Unit, to index: Int, group: UUID?, in tabs: [Entry]) -> Arrangement {
        var request = Request()
        request.add(unit, group)
        request.add(index)
        request.add(tabs)
        return request.arrangement(moveCall, of: tabs)
    }

    /// The ids of the archive's tabs: the archived tab and every other tab of its repo.
    public static func archiveIDs(_ tabs: [Entry]) -> Set<UUID> {
        guard tabs.contains(where: \.archived) else { return [] }
        var request = Request()
        request.add(tabs)
        return request.send(archiveCall) { reply in
            Set((0 ..< reply.bytes.count / 4).map { tabs[reply.u32(at: $0 * 4)].id })
        }
    }

    // The JSON of the calls never changes.
    private static let normalizedCall = Data(#"{"tabs.normalized":{}}"#.utf8)
    private static let segmentsCall = Data(#"{"tabs.segments":{}}"#.utf8)
    private static let destinationsCall = Data(#"{"tabs.destinations":{}}"#.utf8)
    private static let moveCall = Data(#"{"tabs.move":{}}"#.utf8)
    private static let archiveCall = Data(#"{"tabs.archive":{}}"#.utf8)

    /// Instead of the number of nil.
    private static let none = UInt32.max

    /// The bytes of a call, with a number for each id, repo and group.
    private struct Request {
        private var ids = Numbers<UUID>()
        private var repos = Numbers<String>()
        private(set) var groups = Numbers<UUID>()
        private var words: [UInt32] = []

        mutating func add(_ tabs: [Entry]) {
            for tab in tabs {
                words += [ids.number(tab.id), repos.number(tab.repo), groups.number(tab.group),
                          (tab.pinned ? 1 : 0) | (tab.archived ? 2 : 0)]
            }
        }

        /// A drag and the group it goes into.
        mutating func add(_ unit: Unit, _ group: UUID?) {
            switch unit {
            case let .tab(id): words += [0, ids.number(id)]
            case let .box(repo): words += [1, repos.number(repo)]
            case let .group(id): words += [2, groups.number(id)]
            }
            words.append(groups.number(group))
        }

        mutating func add(_ index: Int) {
            words += [UInt32(truncatingIfNeeded: index), UInt32(truncatingIfNeeded: index >> 32)]
        }

        func send<R>(_ call: Data, _ read: (CoreView) -> R) -> R {
            RustCore.must { try words.withUnsafeBytes { try RustCore.call(call, $0, read) } }
        }

        /// Sends a call that gives `tabs` in a new order.
        func arrangement(_ call: Data, of tabs: [Entry]) -> Arrangement {
            let ordered = send(call) { reply in
                stride(from: 0, to: reply.bytes.count, by: 12).map { at in
                    var tab = tabs[reply.u32(at: at)]
                    tab.group = groups.value(reply.u32(at: at + 4))
                    tab.pinned = reply.u32(at: at + 8) != 0
                    return tab
                }
            }
            return Arrangement(tabs: ordered, groups: Set(ordered.compactMap(\.group)))
        }
    }

    /// Numbers values from 0, equal ones alike: the core only asks whether two are equal.
    private struct Numbers<Value: Hashable> {
        private var values: [Value] = []
        private var numbers: [Value: UInt32] = [:]

        mutating func number(_ value: Value?) -> UInt32 {
            guard let value else { return none }
            if let number = numbers[value] { return number }
            let number = UInt32(values.count)
            numbers[value] = number
            values.append(value)
            return number
        }

        func value(_ number: Int) -> Value? {
            number == none ? nil : values[number]
        }
    }
}
