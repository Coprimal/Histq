// The graph line drawn through one commit, so a click on a lane line can focus it and fade the rest. The walk along the
// line is in the Rust core (core/histq-core/src/graph/reach.rs), which gets only the commits of its lane.
import Foundation

public enum LaneLine {
    /// The same in a log the core holds.
    public static func commits(through index: Int, in log: LogStore) -> Set<Int32> {
        struct Request: Encodable {
            let at: Int
            let handle: UInt64
        }
        guard log.commits.indices.contains(index) else { return [] }
        return log.ask("graph.lane_line", { Request(at: index, handle: $0) }) { Set($0.numbers(of: Int32.self)) } ?? []
    }

    /// The `commits` positions on the line through `commits[index]`: the first-parent edges that stay in its lane, up
    /// and down, as `GraphLayout` draws them (the first parent continues the lane). The line stops above a fork
    /// point in another lane and at a parent outside the log. `rows[i]` is `commits[i]`'s row and `commitIndex` each
    /// hash's position in `commits` (log order, children first). Empty for an index out of range or mismatched input.
    public static func commits(
        through index: Int, commits: [Commit], rows: [GraphRow], commitIndex: [String: Int]
    ) -> Set<Int32> {
        guard rows.count == commits.count, commits.indices.contains(index) else { return [] }
        let lane = rows[index].lane
        func nextInLane(from start: Int) -> Int {
            var at = start
            while at < rows.count, rows[at].lane != lane { at += 1 }
            return at
        }
        // With one entry per commit, no hash comes twice and hardly one needs a lookup: the first parent, which
        // continues the lane, is the next commit there or none of the lane. Else the commits above are told by hash.
        let unique = commitIndex.count == commits.count
        var above: [String: Int] = [:]
        if !unique {
            for at in 0...index where rows[at].lane == lane { above[commits[at].hash] = at }
        }
        // For each commit of the lane: its position, the one of its hash (another one when the log lists it twice), and
        // its first parent's; -1 for none.
        var numbers: [Int32] = []
        var bottom = index
        var at = nextInLane(from: 0)
        while at < rows.count {
            let next = nextInLane(from: at + 1)
            var parent = -1
            if let hash = commits[at].parents.first {
                if unique, next < rows.count, commits[next].hash == hash {
                    parent = next
                } else if at < index {
                    parent = above[hash] ?? -1
                } else if let found = commitIndex[hash], commits.indices.contains(found), commits[found].hash == hash {
                    parent = found
                }
            }
            numbers.append(Int32(at))
            numbers.append(Int32(unique ? at : above[commits[at].hash] ?? at))
            numbers.append(Int32(parent))
            if at == bottom {
                // The line ends here: the rest of the lane is other lines.
                guard parent > at, rows[parent].lane == lane else { break }
                bottom = parent
            }
            at = next
        }
        return RustCore.must {
            let request = try CoreMessage("graph.lane_line", ["at": index]).json
            // Hashed into the set once at its final size: a line can hold most of a 1M-commit log.
            return try numbers.withUnsafeBytes { try RustCore.call(request, $0) { Set($0.numbers(of: Int32.self)) } }
        }
    }
}
