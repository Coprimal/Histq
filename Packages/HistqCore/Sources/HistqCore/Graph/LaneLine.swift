// The graph line drawn through one commit, so a click on a lane line can focus it and fade the rest.
import Foundation

public enum LaneLine {
    /// The `commits` positions on the line through `commits[index]`: the first-parent edges that stay in its lane, up
    /// and down, as `GraphLayout.place` draws them (the first parent continues the lane). The line stops above a fork
    /// point in another lane and at a parent outside the log. `rows[i]` is `commits[i]`'s row and `commitIndex` each
    /// hash's position in `commits` (log order, children first). Empty for an index out of range or mismatched input.
    public static func commits(
        through index: Int, commits: [Commit], rows: [GraphRow], commitIndex: [String: Int]
    ) -> Set<Int32> {
        guard rows.count == commits.count, commits.indices.contains(index) else { return [] }
        let lane = rows[index].lane
        // Gathered in an array and hashed into the set once at its final size: a line can hold most of a 1M-commit
        // log, and growing the set insert by insert rehashes it about 20 times.
        var line: [Int32] = [Int32(index)]

        // Down: first parents in the same lane; a parent always comes after its child. When every hash is unique (one
        // `commitIndex` entry per commit), the lane's next row is tried first, without hashing: the first parent
        // continues the lane there. Else `commitIndex` decides.
        let unique = commitIndex.count == commits.count
        var bottom = index
        while let parent = commits[bottom].parents.first {
            var at = unique ? bottom + 1 : rows.count
            while at < rows.count, rows[at].lane != lane { at += 1 }
            if at == rows.count || commits[at].hash != parent {
                guard let found = commitIndex[parent], found > bottom, found < commits.count,
                      commits[found].hash == parent, rows[found].lane == lane
                else { break }
                at = found
            }
            line.append(Int32(at))
            bottom = at
        }

        // Up: the child above whose first parent is the line's top, in the same lane. One pass, O(index).
        var topHash = commits[index].hash
        for i in stride(from: index - 1, through: 0, by: -1)
        where rows[i].lane == lane && commits[i].parents.first == topHash {
            line.append(Int32(i))
            topHash = commits[i].hash
        }
        return Set(line)
    }
}
