// HeadReach: the bitset gives the commits HEAD reaches (`WorktreeReach.masks` with HEAD as its only tip as the oracle)
// and their runs within a range, across word boundaries, with a merge and another branch interleaved by date.
import Foundation
import HistqCore
import Testing

struct HeadReachTests {
    @Test("reached commits and their runs match a reach walk from HEAD")
    func reachAndRunsMatchWalk() {
        // o1 (another branch's tip, above HEAD) → f0; HEAD h2 merges s2 (→ s1 → l9) into l0 → … → l99 → r; f0 → … →
        // f49 → r between the line's commits.
        var commits = [commit("o1", ["f0"]), commit("h2", ["l0", "s2"])]
        for i in 0..<100 {
            commits.append(commit("l\(i)", [i == 99 ? "r" : "l\(i + 1)"]))
            if i.isMultiple(of: 2) { commits.append(commit("f\(i / 2)", [i == 98 ? "r" : "f\(i / 2 + 1)"])) }
            if i == 3 { commits.append(commit("s2", ["s1"])) }
            if i == 7 { commits.append(commit("s1", ["l9"])) }
        }
        commits.append(commit("r", []))
        let index = Dictionary(uniqueKeysWithValues: commits.enumerated().map { ($1.hash, $0) })
        let oracle = WorktreeReach.masks(commits: commits, index: index, tips: ["h2"]).map { $0 != 0 }

        let reach = HeadReach(commits: commits, index: index, head: "h2")
        #expect(reach.count == commits.count)
        #expect(commits.indices.map(reach.contains) == oracle)
        #expect(!reach.contains(-1) && !reach.contains(commits.count))
        for range in [0..<commits.count, 5..<70, 63..<129, 64..<128, 10..<10, 100..<500] {
            #expect(reach.runs(in: range) == Self.runs(oracle, in: range), "\(range)")
        }
        let outside = HeadReach(commits: commits, index: index, head: "gone")
        #expect(outside.runs(in: 0..<commits.count).isEmpty)
    }

    private static func runs(_ reached: [Bool], in range: Range<Int>) -> [Range<Int>] {
        var runs: [Range<Int>] = []
        for i in range.clamped(to: reached.indices) where reached[i] {
            if let last = runs.last, last.upperBound == i { runs[runs.count - 1] = last.lowerBound..<i + 1 }
            else { runs.append(i..<i + 1) }
        }
        return runs
    }

    private func commit(_ hash: String, _ parents: [String]) -> Commit {
        Commit(
            hash: hash, parents: parents, authorName: "A", authorEmail: "a@histq.invalid", authorDate: .distantPast,
            committerDate: .distantPast, subject: hash, body: "")
    }
}
