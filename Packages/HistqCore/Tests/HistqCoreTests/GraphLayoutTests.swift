// Key feature tests for GraphLayout (task 3.1): a merge's second parent opens a lane that is freed after
// the join and reused later, pages lay out like one batch, the `graph` fixture stays narrow with its
// first-parent chain in one color and its stashes right above their bases, pinned branches keep the
// leftmost lanes (task 3.2) and no pins changes nothing, and (only with HISTQ_BIG_FIXTURE) 50k commits
// parse and lay out in under 2 s.
import Foundation
import HistqCore
import Testing

@Suite(.serialized)
struct GraphLayoutTests {
    @Test("a merge's second parent opens a lane that is freed at the fork and reused, page by page")
    func secondParentLaneIsFreedAndReused() {
        // M2 merges T2; M merges S; S and A fork from F. Children before parents, as --topo-order gives.
        let commits = [
            commit("m2", ["m", "t2"]), commit("t2", ["m"]), commit("m", ["a", "s"]), commit("s", ["f"]),
            commit("a", ["f"]), commit("f", ["r"]), commit("r", []),
        ]
        var layout = GraphLayout()
        let rows = layout.append(commits)

        #expect(rows.map(\.lane) == [0, 1, 0, 1, 0, 0, 0])
        #expect(rows.map(\.width) == [2, 2, 2, 2, 2, 2, 1])
        let merge = rows[2]
        #expect(!merge.top.contains { $0.from == 1 && $0.to == 1 }, "T2's line ended at M: slot 1 is free")
        #expect(merge.bottom.contains(
            GraphSegment(shape: .bendOut, from: 0, to: 1, color: rows[3].color, isDashed: false, owner: 2)),
                "M's second parent reopens slot 1, in S's color")
        #expect(rows[5].top.first { $0.shape == .bendIn }?.owner == 3, "S's line to F is S's")
        #expect(rows[5].top.contains { $0.shape == .bendIn && $0.from == 1 && $0.to == 0 }, "S's lane joins at F")
        #expect(rows[5].bottom.map(\.from) == [0], "and is freed there")
        #expect(rows[3].color != rows[4].color, "the opened lane has its own color")
        expectConnected(rows)

        for size in [1, 3] {
            var paged = GraphLayout()
            var pagedRows: [GraphRow] = []
            for start in stride(from: 0, to: commits.count, by: size) {
                pagedRows += paged.append(Array(commits[start..<min(start + size, commits.count)]))
            }
            #expect(pagedRows == rows, "pages of \(size) lay out like one batch")
        }
    }

    @Test("graph fixture: bounded width, main's first-parent chain keeps its lane and color, stashes reach their base")
    func graphFixture() async throws {
        let copy = try await Fixtures.copy()
        defer { copy.remove() }
        let repo = copy.repo("graph")
        let env = try await GitInvocation.readEnvironment(profile: nil, base: copy.base, runner: copy.runner, cwd: repo)
        let head = try await copy.git(["rev-parse", "HEAD"], in: repo)
        let stashes = try await StashWorktreeReader.stashes(runner: copy.runner, cwd: repo, env: env)
        #expect(stashes.count == 2)

        var layout = GraphLayout()
        var rows = layout.append([GraphSyntheticRow(kind: .wip, id: "wip", base: head)])
        layout.hang(stashes.map { GraphSyntheticRow(kind: .stash, id: $0.hash, base: $0.base) })
        for try await page in LogReader.pages(runner: copy.runner, cwd: repo, env: env, pageSize: 4) {
            rows += layout.append(page)
        }
        #expect(layout.waiting.isEmpty, "every stash's base came")
        // As the graph shows them: each hung row right above its base commit (after the WIP row).
        for (offset, hung) in layout.hung.enumerated() {
            rows.insert(hung.row, at: 1 + hung.above + offset)
        }
        expectConnected(rows)
        let index = { (hash: String) in rows.firstIndex { $0.node.hash == hash } }

        // 4 branches open at once (main, develop, origin/feature, series) plus stash@{1}'s line.
        #expect(rows.map(\.width).max()! <= 5)

        // The develop merge's second parent line joins main again at the fork, after which one lane is left.
        let merge = try await copy.git(["rev-parse", "v1.0^{commit}"], in: repo)
        let fork = try await copy.git(["merge-base", "v1.0^1", "v1.0^2"], in: repo)
        let mergeRow = try #require(index(merge))
        #expect(rows[mergeRow].bottom.contains { $0.shape == .bendOut })
        let forkRow = try #require(index(fork))
        #expect(rows[forkRow].top.contains { $0.shape == .bendIn })
        #expect(rows[forkRow].bottom.allSatisfy { $0.from == rows[forkRow].lane && $0.to == rows[forkRow].lane })
        #expect(rows[(forkRow + 1)...].allSatisfy { $0.width == 1 }, "every other lane is freed at the join")

        let chain = try await copy.git(["rev-list", "--first-parent", "main"], in: repo).split(separator: "\n")
        let chainRows = try chain.map { try #require(index(String($0))) }
        #expect(Set(chainRows.map { rows[$0].color }).count == 1, "main keeps one color")
        #expect(Set(chainRows.map { rows[$0].lane }).count == 1, "and one lane")
        #expect(rows[0].lane == rows[chainRows[0]].lane, "WIP sits on HEAD's lane")

        for stash in stashes {
            let node = GraphRow.Node.synthetic(GraphSyntheticRow(kind: .stash, id: stash.hash, base: stash.base))
            let row = try #require(rows.firstIndex { $0.node == node })
            let base = try #require(index(stash.base))
            #expect(lineEnd(rows, from: row) == base, "stash@{\(stash.index)} hangs from its base")
            #expect(rows[(row + 1)..<base].allSatisfy { if case .synthetic = $0.node { true } else { false } },
                    "stash@{\(stash.index)} sits right above its base")
        }
    }

    @Test(
        "benchmark: parse and lay out 50k commits in under 2 s",
        .enabled(if: ProcessInfo.processInfo.environment["HISTQ_BIG_FIXTURE"] != nil))
    func benchmark() async throws {
        let repo = URL(filePath: try #require(ProcessInfo.processInfo.environment["HISTQ_BIG_FIXTURE"]))
        let home = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(home) }
        let runner = GitRunner(executable: Fixtures.git)
        let env = try await GitInvocation.readEnvironment(
            profile: nil, base: Fixtures.hermeticEnvironment(home: home), runner: runner, cwd: repo)

        let clock = ContinuousClock()
        let start = clock.now
        var layout = GraphLayout()
        var count = 0
        var widest = 0
        for try await page in LogReader.pages(runner: runner, cwd: repo, env: env) {
            for row in layout.append(page) { widest = max(widest, row.width) }
            count += page.count
        }
        let elapsed = clock.now - start
        print("GraphLayout benchmark: \(count) commits parsed and laid out in \(elapsed)")

        #expect(count >= 50_000)
        #expect(widest <= 3, "every topic lane is freed at its fork")
        #expect(elapsed < .seconds(2))
    }

    @Test("a pinned branch's first-parent chain stays in lane 0 even when other branches come first")
    func pinnedChainKeepsLaneZero() {
        // O is unrelated and comes first; M2 is a child of the pinned tip F2, so its line bends into lane 0.
        let commits = [
            commit("o1", ["b"]), commit("m2", ["f2"]), commit("f2", ["f1"]), commit("f1", ["b"]), commit("b", []),
        ]
        var unpinned = GraphLayout()
        #expect(unpinned.append(commits).map(\.lane) == [0, 1, 1, 1, 0])

        var layout = GraphLayout(pinned: ["f2"])
        let rows = layout.append(commits)
        #expect(rows.map(\.lane) == [1, 2, 0, 0, 0])
        #expect(rows[2].top.contains { $0.shape == .bendIn && $0.from == 2 && $0.to == 0 }, "M2's line joins F2 in lane 0")
        #expect(rows[2].color == rows[1].color, "F2 continues M2's color")
        var byColumn = GraphLayout(pinned: ["f2"], coloring: .column)
        let columnRows = byColumn.append(commits)
        #expect(columnRows.map(\.lane) == rows.map(\.lane), "the coloring never moves a lane")
        #expect(columnRows.map(\.color) == columnRows.map(\.lane), "by column, each row takes its column's color")
        expectConnected(rows)

        for size in [1, 2] {
            var paged = GraphLayout(pinned: ["f2"])
            var pagedRows: [GraphRow] = []
            for start in stride(from: 0, to: commits.count, by: size) {
                pagedRows += paged.append(Array(commits[start..<min(start + size, commits.count)]))
            }
            #expect(pagedRows == rows, "pages of \(size) lay out like one batch")
        }
    }

    @Test("two pins take lanes 0 and 1, in pin order")
    func twoPinsTakeLanesInOrder() {
        let commits = [
            commit("y2", ["y1"]), commit("y1", ["b"]), commit("x1", ["b"]), commit("o1", ["b"]), commit("b", []),
        ]
        var layout = GraphLayout(pinned: ["x1", "y2"])
        let rows = layout.append(commits)
        #expect(rows.map(\.lane) == [1, 1, 0, 2, 0])
        expectConnected(rows)

        // A pinned tip on a lower pin's chain stays there; its own lane is left empty.
        var overlapping = GraphLayout(pinned: ["a2", "a1"])
        #expect(overlapping.append([commit("a2", ["a1"]), commit("a1", ["b"]), commit("b", [])]).map(\.lane) == [0, 0, 0])
    }

    @Test("graph fixture: no pins lays out exactly as before")
    func noPinsIsUnchanged() async throws {
        let copy = try await Fixtures.copy()
        defer { copy.remove() }
        let repo = copy.repo("graph")
        let env = try await GitInvocation.readEnvironment(profile: nil, base: copy.base, runner: copy.runner, cwd: repo)
        let head = try await copy.git(["rev-parse", "HEAD"], in: repo)
        let stashes = try await StashWorktreeReader.stashes(runner: copy.runner, cwd: repo, env: env)
        var pages: [[Commit]] = []
        for try await page in LogReader.pages(runner: copy.runner, cwd: repo, env: env, pageSize: 4) { pages.append(page) }

        var results: [([GraphRow], [GraphHungRow])] = []
        for var layout in [GraphLayout(), GraphLayout(pinned: [])] {
            var rows = layout.append([GraphSyntheticRow(kind: .wip, id: "wip", base: head)])
            layout.hang(stashes.map { GraphSyntheticRow(kind: .stash, id: $0.hash, base: $0.base) })
            for page in pages { rows += layout.append(page) }
            results.append((rows, layout.hung))
        }
        #expect(results[0].0 == results[1].0)
        #expect(results[0].1 == results[1].1)
        #expect(results[0].0.count == pages.joined().count + 1)
    }

    @Test("copies go on by themselves, whichever is fed first, also with rows still to be hung")
    func copiesAreIndependent() {
        let commits = [
            commit("m2", ["m", "t2"]), commit("t2", ["m"]), commit("m", ["a", "s"]), commit("s", ["f"]),
            commit("a", ["f"]), commit("f", ["r"]), commit("r", []),
        ]
        let stash = GraphSyntheticRow(kind: .stash, id: "stash", base: "a")
        var whole = GraphLayout()
        whole.hang([stash])
        let rows = whole.append(commits)
        #expect(whole.hung.map(\.above) == [4])

        var layout = GraphLayout()
        layout.hang([stash])
        #expect(layout.append(Array(commits[..<3])) == Array(rows[..<3]))
        var copy = layout
        let other = copy.append([commit("x", ["y"]), commit("a", [])])
        #expect(other.map(\.lane) != rows[3...4].map(\.lane))
        #expect(copy.waiting.isEmpty && copy.hung.map(\.above) == [4])
        #expect(layout.waiting == [stash] && layout.hung.isEmpty, "the copy's rows are not the original's")
        let untouched = layout
        #expect(layout.append(Array(commits[3...])) == Array(rows[3...]))
        #expect(layout.hung == whole.hung && layout.waiting.isEmpty)
        var last = untouched
        #expect(last.append(Array(commits[3...])) == Array(rows[3...]), "a copy kept from before starts there")
    }

    @Test("a long log in one call lays out as in pages, and neighbouring halves share one buffer, also between pages")
    func longAppendSharesHalves() {
        let count = 10_000
        // Every 100th commit merges a side commit, so some halves change and others go on.
        let commits = (0..<count).map { at in
            commit("c\(at)", (at % 100 == 0 ? [at + 2, at + 1] : [at % 100 == 1 ? at + 2 : at + 1]).map { "c\($0)" })
        }
        let stashes = [4095, 4096, 9000].map { GraphSyntheticRow(kind: .stash, id: "s\($0)", base: "c\($0)") }
        var layout = GraphLayout()
        layout.hang(stashes)
        let rows = layout.append(commits)
        var paged = GraphLayout()
        paged.hang(stashes)
        var pagedRows: [GraphRow] = []
        for start in stride(from: 0, to: count, by: 3000) {
            pagedRows += paged.append(Array(commits[start..<min(start + 3000, count)]))
        }
        #expect(pagedRows == rows)
        #expect(paged.hung == layout.hung && layout.hung.map(\.above) == [4095, 4096, 9000])
        expectConnected(rows.enumerated().flatMap { at, row in
            layout.hung.filter { $0.above == at }.map(\.row) + [row]
        })

        for rows in [rows, pagedRows] {
            // A line bends where a side commit leaves or joins, so the halves above and below that edge differ.
            let equal = (1..<count).filter { rows[$0 - 1].bottom == rows[$0].top }
            #expect(equal.count > 9_700)
            let copied = equal.filter { at in
                rows[at - 1].bottom.withUnsafeBufferPointer(\.baseAddress)
                    != rows[at].top.withUnsafeBufferPointer(\.baseAddress)
            }
            #expect(copied == [])
        }
    }

    // MARK: - Helpers

    private func commit(_ hash: String, _ parents: [String]) -> Commit {
        Commit(
            hash: hash, parents: parents, authorName: "A", authorEmail: "a@histq.invalid", authorDate: .distantPast,
            committerDate: .distantPast, subject: hash, body: "")
    }

    /// Every lane (with its color) leaving a row's bottom edge enters the next row's top edge.
    private func expectConnected(_ rows: [GraphRow], sourceLocation: SourceLocation = #_sourceLocation) {
        for (above, below) in zip(rows, rows.dropFirst()) {
            let leaving = Set(above.bottom.map { [$0.to, $0.color] })
            let entering = Set(below.top.map { [$0.from, $0.color] })
            #expect(leaving == entering, sourceLocation: sourceLocation)
        }
    }

    /// Follows the line leaving row `start`'s node down its lane to the row whose node it ends in.
    private func lineEnd(_ rows: [GraphRow], from start: Int) -> Int? {
        let lane = rows[start].lane
        guard rows[start].bottom.contains(where: { $0.from == lane && $0.to == lane }) else { return nil }
        for index in rows.indices.dropFirst(start + 1) {
            guard let segment = rows[index].top.first(where: { $0.from == lane }) else { return nil }
            if segment.to == rows[index].lane { return index }
        }
        return nil
    }
}

private extension GraphRow.Node {
    var hash: String? {
        if case .commit(let hash, _) = self { hash } else { nil }
    }
}
