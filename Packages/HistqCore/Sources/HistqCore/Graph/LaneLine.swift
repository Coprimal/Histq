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
        var line: Set<Int32> = [Int32(index)]

        // Down: first parents in the same lane; a parent always comes after its child.
        var bottom = index
        while let parent = commits[bottom].parents.first, let at = commitIndex[parent], at > bottom,
              at < commits.count, commits[at].hash == parent, rows[at].lane == lane {
            line.insert(Int32(at))
            bottom = at
        }

        // Up: the child above whose first parent is the line's top, in the same lane. One pass, O(index).
        var top = index
        for i in stride(from: index - 1, through: 0, by: -1)
        where rows[i].lane == lane && commits[i].parents.first == commits[top].hash {
            line.insert(Int32(i))
            top = i
        }
        return line
    }
}
