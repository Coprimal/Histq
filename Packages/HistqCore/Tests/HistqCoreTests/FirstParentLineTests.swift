// FirstParentLine: the walk through the log's index gives the answers of the old whole-log walk (a dictionary of
// every commit, HEAD's first parents to the end) for a commit on the line, past a merge and off the branch.
import Foundation
import HistqCore
import Testing

struct FirstParentLineTests {
    // HEAD h3 → h2 (merge of s2) → h1 → r. Side branch s2 → s1 → r, interleaved by date; o1 on another branch.
    private let commits = [
        commit("o1", ["r"]), commit("h3", ["h2"]), commit("h2", ["h1", "s2"]), commit("s2", ["s1"]),
        commit("h1", ["r"]), commit("s1", ["r"]), commit("r", []),
    ]

    @Test("rebase places match the whole-log walk: on the line, past a merge, off the branch, not in the log")
    func placesMatchOldWalk() {
        let index = Self.index(commits)
        let old = Self.oldRebaseLine(commits, head: "h3")
        for hash in commits.map(\.hash) + ["missing"] {
            var line = FirstParentLine(head: "h3")
            let place = index[hash].map { at in
                line.walk(past: at, commits: commits, commitIndex: index)
                return line.place(of: at)
            } ?? .off
            let expected: FirstParentLine.Place = if let position = old.line.firstIndex(of: hash) { .line(position) }
                else if old.pastMerge.contains(hash) { .pastMerge } else { .off }
            #expect(place == expected, "\(hash)")
        }
        // Spelled out: h3 on the line; the merge h2 and the first parents below it past it; s2, s1, o1 off.
        var line = FirstParentLine(head: "h3")
        line.walk(past: commits.count, commits: commits, commitIndex: index)
        #expect(commits.map { line.place(of: index[$0.hash]!) }
            == [.off, .line(0), .pastMerge, .off, .pastMerge, .off, .pastMerge])
    }

    @Test("squash positions stop at the first merge and match the old line")
    func linePositionsStopAtMerge() {
        let index = Self.index(commits)
        let old = Self.oldRebaseLine(commits, head: "h3")
        var line = FirstParentLine(head: "h3")
        line.walk(past: commits.count - 1, toMerge: true, commits: commits, commitIndex: index)
        for (at, commit) in commits.enumerated() {
            #expect(line.linePosition(of: at) == old.line.firstIndex(of: commit.hash), "\(commit.hash)")
        }
    }

    @Test("a linear history without a merge: every first parent is on the line, a walk resumes where it stopped")
    func linearLineResumes() {
        let linear = [commit("c3", ["c2"]), commit("x", ["c1"]), commit("c2", ["c1"]), commit("c1", [])]
        let index = Self.index(linear)
        var line = FirstParentLine(head: "c3")
        line.walk(past: 1, commits: linear, commitIndex: index)
        #expect(line.place(of: 1) == .off)
        line.walk(past: 3, commits: linear, commitIndex: index)
        #expect(linear.indices.map { line.place(of: $0) } == [.line(0), .off, .line(1), .line(2)])
    }

    @Test("a HEAD outside the log has no line")
    func headOutsideLog() {
        let index = Self.index(commits)
        var line = FirstParentLine(head: "gone")
        line.walk(past: commits.count, commits: commits, commitIndex: index)
        #expect(commits.indices.allSatisfy { line.place(of: $0) == .off })
    }

    /// The old `RepoSession.rebaseLine()`: a dictionary of the whole log, HEAD's first parents until one is missing.
    private static func oldRebaseLine(_ commits: [Commit], head: String) -> (line: [String], pastMerge: Set<String>) {
        let byHash = Dictionary(commits.map { ($0.hash, $0) }, uniquingKeysWith: { first, _ in first })
        var line: [String] = []
        var pastMerge = Set<String>()
        var next: String? = head
        while let hash = next, let commit = byHash[hash] {
            if commit.isMerge || !pastMerge.isEmpty { pastMerge.insert(hash) } else { line.append(hash) }
            next = commit.parents.first
        }
        return (line, pastMerge)
    }

    private static func index(_ commits: [Commit]) -> [String: Int] {
        Dictionary(uniqueKeysWithValues: commits.enumerated().map { ($1.hash, $0) })
    }
}

private func commit(_ hash: String, _ parents: [String]) -> Commit {
    Commit(
        hash: hash, parents: parents, authorName: "A", authorEmail: "a@histq.invalid", authorDate: .distantPast,
        committerDate: .distantPast, subject: hash, body: "")
}
