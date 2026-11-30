// LaneLine: the line through a commit follows first parents within its lane, stops at the fork, and never takes
// another line's commits.
import Foundation
import HistqCore
import Testing

struct LaneLineTests {
    @Test("a side branch's line stops at the fork; main's line keeps its first-parent run")
    func lineStaysInItsLane() {
        // M2 merges T2; M merges S; S and A fork from F. Lanes [0, 1, 0, 1, 0, 0, 0], as in GraphLayoutTests.
        let commits = [
            commit("m2", ["m", "t2"]), commit("t2", ["m"]), commit("m", ["a", "s"]), commit("s", ["f"]),
            commit("a", ["f"]), commit("f", ["r"]), commit("r", []),
        ]
        var layout = GraphLayout()
        let rows = layout.append(commits)
        let index = Dictionary(uniqueKeysWithValues: commits.enumerated().map { ($1.hash, $0) })

        #expect(LaneLine.commits(through: 3, commits: commits, rows: rows, commitIndex: index) == [3],
                "S's line ends above the fork F and does not take T2, which reuses its lane")
        #expect(LaneLine.commits(through: 4, commits: commits, rows: rows, commitIndex: index) == [0, 2, 4, 5, 6],
                "main's line runs from M2 to the root, without T2 or S")
        #expect(LaneLine.commits(through: 3, commits: commits, rows: Array(rows.dropLast()), commitIndex: index)
            .isEmpty, "mismatched input gives nothing")
    }

    private func commit(_ hash: String, _ parents: [String]) -> Commit {
        Commit(
            hash: hash, parents: parents, authorName: "A", authorEmail: "a@histq.invalid", authorDate: .distantPast,
            committerDate: .distantPast, subject: hash, body: "")
    }
}
