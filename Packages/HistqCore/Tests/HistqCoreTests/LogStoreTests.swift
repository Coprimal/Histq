// The log the core holds (`LogStore`) against the same log as arrays, on real repositories: what `LogReader.pages` reads
// and `GraphLayout` lays out, and every question about a log that takes either. Then what only the store has: the
// layout asked for meanwhile, versions, windows and lists.
import Foundation
@testable import HistqCore
import Synchronization
import Testing

struct LogStoreTests {
    // MARK: - The two logs

    /// A log as arrays, laid out as the app did.
    struct Arrays {
        var commits: [Commit] = []
        var rows: [GraphRow] = []
        var index: [String: Int] = [:]
        var top: [GraphRow] = []
        var hung: [GraphHungRow] = []

        var lanes: Int { (rows + top + hung.map(\.row)).map(\.width).max() ?? 0 }

        /// `isWhole`: laid out with all commits known, so a top row whose base is missing gets no line.
        init(_ commits: [Commit], _ layout: LogStore.Layout, isWhole: Bool, isComplete: Bool = true) {
            self.commits = commits
            for (at, commit) in commits.enumerated() { index[commit.hash] = at }
            var graph = GraphLayout(pinned: layout.pinned, coloring: layout.coloring)
            top = graph.append(layout.top.map { row in
                let isMissing = isWhole && row.base.map { index[$0] == nil } ?? false
                return isMissing ? GraphSyntheticRow(kind: row.kind, id: row.id, base: nil) : row
            })
            var below = graph
            graph.hang(layout.hung)
            rows = graph.append(commits)
            hung = graph.hung
            guard isComplete else { return }
            top += below.append(graph.waiting.map { GraphSyntheticRow(kind: $0.kind, id: $0.id, base: nil) })
        }
    }

    private static func expectEqual(
        _ log: LogStore, _ arrays: Arrays, sourceLocation: SourceLocation = #_sourceLocation
    ) {
        let indices = arrays.commits.indices
        #expect(log.count == arrays.commits.count, sourceLocation: sourceLocation)
        #expect(log.commits.count == log.count && log.commits.indices == indices, sourceLocation: sourceLocation)
        #expect(log.rows.count == log.count && log.rows.indices == indices, sourceLocation: sourceLocation)
        #expect(log.commits.indices.map { log.commits[$0] } == arrays.commits, sourceLocation: sourceLocation)
        #expect(log.rows.indices.map { log.rows[$0] } == arrays.rows, sourceLocation: sourceLocation)
        #expect(log.syntheticRows == arrays.top, sourceLocation: sourceLocation)
        #expect(log.hung == arrays.hung, sourceLocation: sourceLocation)
        #expect(log.lanes == arrays.lanes, sourceLocation: sourceLocation)
        let isSame = arrays.commits.allSatisfy { log.commitIndex[$0.hash] == arrays.index[$0.hash] }
        #expect(isSame, sourceLocation: sourceLocation)
    }

    // MARK: - A random repository

    /// A repository with branches, merges and several authors, made from a fixed seed.
    private struct Repo {
        let sandbox: Sandbox
        let url: URL
        let readEnv: [String: String]
        var random: SplitMix
        /// In the order they were made.
        var hashes: [String] = []
        /// Each branch's commit, as its place in `hashes`.
        var tips: [Int?] = Array(repeating: nil, count: 6)

        static let branches = ["main", "side", "topic/a", "topic/b", "old", "release"]

        /// The same person can have two emails, and two the same name.
        static let authors = [
            "Ann <ann@histq.invalid>", "Ann <ann.long.address@histq.invalid>", "Bob <bob@histq.invalid>",
            "Jörg Müller <jörg@histq.invalid>", "Bob <other.bob@histq.invalid>", "Eve <>",
        ]

        init(commits: Int, seed: UInt64) async throws {
            sandbox = try await Sandbox()
            random = SplitMix(state: seed)
            url = sandbox.root.appending(path: "random")
            try await sandbox.git(["init", "-q", "-b", "main", url.path], in: sandbox.root)
            readEnv = try await GitInvocation.readEnvironment(
                profile: nil, base: sandbox.base, runner: sandbox.runner, cwd: url)
            if commits > 0 { try await add(commits) }
        }

        /// Adds commits to random branches; about a quarter are merges.
        mutating func add(_ count: Int) async throws {
            let start = hashes.count
            var stream = ""
            func data(_ text: String) -> String { "data \(text.utf8.count)\n\(text)\n" }
            for number in start..<start + count {
                // The first ones give each branch a commit.
                let branch = number < 6 ? number : Int.random(in: 0..<6, using: &random)
                var parents: [Int] = []
                if number > 0 { parents.append(tips[branch] ?? Int.random(in: 0..<number, using: &random)) }
                if number > 1, Int.random(in: 0..<4, using: &random) == 0 {
                    let other = Int.random(in: 0..<number, using: &random)
                    if other != parents[0] { parents.append(other) }
                }
                tips[branch] = number
                let author = Self.authors.randomElement(using: &random)!
                let committer = Self.authors.randomElement(using: &random)!
                // Some seconds are equal, some clocks are wrong.
                let time = 1_700_000_000 + number * 30 + Int.random(in: -200...200, using: &random)
                let body = number.isMultiple(of: 3) ? "\n\nBody of \(number)\n  über two lines\n\n" : ""
                stream += "commit refs/heads/\(Self.branches[branch])\nmark :\(number + 1)\n"
                stream += "author \(author) \(time - 5000) +0100\ncommitter \(committer) \(time) +0000\n"
                // One that takes a window more room than others.
                let subject = number == 10 ? String(repeating: "long ", count: 20_000) + "end" : "Step \(number)"
                stream += data("\(subject) of topic-\(branch)\(body)")
                let names = parents.map { $0 < start ? hashes[$0] : ":\($0 + 1)" }
                if let first = names.first { stream += "from \(first)\n" }
                if names.count > 1 { stream += "merge \(names[1])\n" }
                stream += "\n"
            }
            let marks = sandbox.root.appending(path: "marks")
            try await sandbox.git(
                ["fast-import", "--quiet", "--force", "--export-marks=\(marks.path)"], in: url,
                stdin: Data(stream.utf8))
            let lines = try String(contentsOf: marks, encoding: .utf8).split(separator: "\n")
            let new = lines.map { $0.split(separator: " ") }.map { (Int($0[0].dropFirst())!, String($0[1])) }
            hashes += new.sorted { $0.0 < $1.0 }.map(\.1)
        }

        func arrays(
            _ layout: LogStore.Layout = .init(), alsoFrom: [String] = [], hidden: [String] = [], solo: [String] = [],
            order: LogReader.Order = .date, isWhole: Bool = false
        ) async throws -> Arrays {
            var commits: [Commit] = []
            for try await page in LogReader.pages(
                runner: sandbox.runner, cwd: url, env: readEnv, alsoFrom: alsoFrom, hidden: hidden, solo: solo,
                order: order
            ) { commits += page }
            return Arrays(commits, layout, isWhole: isWhole)
        }

        func read(
            _ layout: LogStore.Layout = .init(), alsoFrom: [String] = [], hidden: [String] = [], solo: [String] = [],
            order: LogReader.Order = .date
        ) async throws -> LogStore {
            try await LogStore.read(
                runner: sandbox.runner, cwd: url, env: readEnv, alsoFrom: alsoFrom, hidden: hidden, solo: solo,
                order: order, layout: { layout })
        }

        func reload(
            _ log: LogStore, _ layout: LogStore.Layout = .init(), order: LogReader.Order = .date
        ) async throws -> LogStore? {
            try await log.reload(runner: sandbox.runner, cwd: url, env: readEnv, order: order, layout: { layout })
        }

        func refs() async throws -> Refs {
            try await RefReader.read(runner: sandbox.runner, cwd: url, env: readEnv)
        }

        /// What the graph shows besides the commits: every kind of row, two at the same commit, one at a commit that
        /// the log does not have.
        mutating func layout(_ coloring: GraphLayout.Coloring = .branch, pinned: [String] = []) -> LogStore.Layout {
            LogStore.Layout(
                coloring: coloring, pinned: pinned,
                top: [GraphSyntheticRow(kind: .wip, id: "wip", base: hashes[tips[0]!])],
                hung: [
                    GraphSyntheticRow(kind: .worktreeWIP, id: "/wt", base: hashes[tips[1]!]),
                    GraphSyntheticRow(kind: .stash, id: "s1", base: hashes[Int.random(in: 0..<6, using: &random)]),
                    GraphSyntheticRow(kind: .stash, id: "s2", base: LogStoreTests.gone),
                    GraphSyntheticRow(kind: .stash, id: "s3", base: hashes[tips[1]!]),
                ])
        }

        /// A runner whose git goes on with `end` after its output, so that the first page always comes.
        func slowRunner(_ end: String) throws -> GitRunner {
            let script = sandbox.root.appending(path: "bin/slow-git")
            try Fixtures.writeScript("'\(Fixtures.git.path)' \"$@\" || exit; \(end)", to: script)
            return GitRunner(executable: script)
        }

        func remove() { sandbox.remove() }
    }

    private struct SplitMix: RandomNumberGenerator {
        var state: UInt64

        mutating func next() -> UInt64 {
            state &+= 0x9E37_79B9_7F4A_7C15
            var z = state
            z = (z ^ (z >> 30)) &* 0xBF58_476D_1CE4_E5B9
            z = (z ^ (z >> 27)) &* 0x94D0_49BB_1331_11EB
            return z ^ (z >> 31)
        }
    }

    /// The hash of no commit.
    private static let gone = String(repeating: "e", count: 40)

    // MARK: - Versions

    @Test("a read gives the commits, the rows and the graph of the same log as arrays",
          arguments: [LogReader.Order.date, .branch], [GraphLayout.Coloring.branch, .column])
    func readEqualsArrays(order: LogReader.Order, coloring: GraphLayout.Coloring) async throws {
        var repo = try await Repo(commits: 300, seed: 7)
        defer { repo.remove() }
        for pinned in [[], [repo.hashes[repo.tips[2]!], repo.hashes[40]]] {
            let layout = repo.layout(coloring, pinned: pinned)
            let log = try await repo.read(layout, order: order)
            #expect(log.isComplete && log.hung.count == 3 && log.syntheticRows.count == 2)
            Self.expectEqual(log, try await repo.arrays(layout, order: order))
        }
        let layout = repo.layout(coloring)
        let hidden = ["refs/heads/side", "refs/heads/old"]
        let bases = [repo.hashes[repo.tips[1]!]]
        Self.expectEqual(
            try await repo.read(layout, alsoFrom: bases, hidden: hidden, order: order),
            try await repo.arrays(layout, alsoFrom: bases, hidden: hidden, order: order))
        let solo = ["refs/heads/topic/a"]
        Self.expectEqual(
            try await repo.read(layout, solo: solo, order: order),
            try await repo.arrays(layout, solo: solo, order: order))
    }

    @Test("the same commits laid out again; a WIP row whose base is missing loses its line and its base")
    func laidOutAgain() async throws {
        var repo = try await Repo(commits: 150, seed: 3)
        defer { repo.remove() }
        let log = try await repo.read()
        let layout = repo.layout(.column, pinned: [repo.hashes[repo.tips[3]!]])
        Self.expectEqual(try await log.laidOut(layout), try await repo.arrays(layout, isWhole: true))

        var missing = layout
        missing.top[0] = GraphSyntheticRow(kind: .wip, id: "wip", base: Self.gone)
        let read = try await repo.read(missing)
        #expect(read.syntheticRows[0].node == .synthetic(missing.top[0]), "its line runs to the end")
        Self.expectEqual(read, try await repo.arrays(missing))
        let again = try await read.laidOut(missing)
        #expect(again.syntheticRows[0].node == .synthetic(GraphSyntheticRow(kind: .wip, id: "wip", base: nil)))
        Self.expectEqual(again, try await repo.arrays(missing, isWhole: true))
        #expect(again.layout.top == missing.top, "as it was given")
    }

    @Test("a reload gives the old commits with the new ones merged in, laid out again",
          arguments: [LogReader.Order.date, .branch])
    func reloadEqualsArrays(order: LogReader.Order) async throws {
        var repo = try await Repo(commits: 200, seed: 11)
        defer { repo.remove() }
        let old = try await repo.arrays(order: order)
        let log = try await repo.read(order: order)
        try await repo.add(90)
        let delta = try #require(try await LogReader.newCommits(
            runner: repo.sandbox.runner, cwd: repo.url, env: repo.readEnv,
            previousTips: LogReader.tips(of: old.commits, index: old.index), order: order))
        #expect(delta.count == 90)
        let commits = order == .date
            ? LogReader.mergedByDate(delta, into: old.commits, index: old.index) : delta + old.commits
        let layout = repo.layout()

        let new = try #require(try await repo.reload(log, layout, order: order))
        Self.expectEqual(new, Arrays(commits, layout, isWhole: true))
        Self.expectEqual(log, old)

        let same = try #require(try await repo.reload(new, layout, order: order))
        Self.expectEqual(same, Arrays(commits, layout, isWhole: true))
    }

    @Test("no reload for another order, a deleted branch or a log never read")
    func reloadIsNil() async throws {
        let repo = try await Repo(commits: 60, seed: 5)
        defer { repo.remove() }
        let log = try await repo.read()
        #expect(try await repo.reload(log, order: .branch) == nil)
        #expect(try await repo.reload(.empty) == nil)
        let tree = try await repo.sandbox.git(["rev-parse", repo.hashes[0] + "^{tree}"], in: repo.url)
        let tip = try await repo.sandbox.git(
            ["-c", "user.name=A", "-c", "user.email=a@histq.invalid", "commit-tree", "-m", "alone",
             "-p", repo.hashes[0], tree], in: repo.url)
        try await repo.sandbox.git(["update-ref", "refs/heads/alone", tip], in: repo.url)
        let more = try #require(try await repo.reload(log))
        #expect(more.count == log.count + 1)
        try await repo.sandbox.git(["update-ref", "-d", "refs/heads/alone"], in: repo.url)
        #expect(try await repo.reload(more) == nil)
    }

    @Test("a long log comes as a first page and then whole, both with the graph", .timeLimit(.minutes(5)))
    func firstPageThenComplete() async throws {
        var repo = try await Repo(commits: 1300, seed: 21)
        defer { repo.remove() }
        let layout = repo.layout()
        let first = Mutex<LogStore?>(nil)
        let go = repo.sandbox.root.appending(path: "go")
        // At least 60 s, then git fails.
        let slow = try repo.slowRunner(
            "n=0; until [ -e '\(go.path)' ]; do [ $((n += 1)) -le 6000 ] || exit 1; sleep 0.01; done")
        let log = try await LogStore.read(
            runner: slow, cwd: repo.url, env: repo.readEnv, order: .date, layout: { layout },
            firstPage: { page in
                FileManager.default.createFile(atPath: go.path, contents: nil)
                // Longer than git takes from here: the read waits for it.
                try? await Task.sleep(for: .milliseconds(500))
                first.withLock { $0 = page }
            })
        let arrays = try await repo.arrays(layout)
        Self.expectEqual(log, arrays)
        let page = try #require(first.withLock { $0 })
        #expect(!page.isComplete && page.count >= 500 && log.isComplete)
        Self.expectEqual(page, Arrays(Array(arrays.commits[..<page.count]), layout, isWhole: false, isComplete: false))
        #expect(try await repo.reload(page) == nil)
    }

    // MARK: - The layout closure, errors and cancels

    private struct NoLayout: Error, Equatable { let reason: String }

    @Test("what the layout closure throws is what the read and the reload throw")
    func layoutThrows() async throws {
        let repo = try await Repo(commits: 20, seed: 1)
        defer { repo.remove() }
        let log = try await repo.read()
        let runner = repo.sandbox.runner
        let error = NoLayout(reason: "no status")
        await #expect(throws: error) {
            try await LogStore.read(runner: runner, cwd: repo.url, env: repo.readEnv, layout: { throw error })
        }
        await #expect(throws: error) {
            try await log.reload(
                runner: runner, cwd: repo.url, env: repo.readEnv, order: .date, layout: { throw error })
        }
        let git = GitError.auth(exit: 128, stderrTail: "denied")
        await #expect(throws: git) {
            try await LogStore.read(runner: runner, cwd: repo.url, env: repo.readEnv, layout: { throw git })
        }
    }

    @Test("a git that fails or cannot start is a GitError")
    func gitFails() async throws {
        let repo = try await Repo(commits: 3, seed: 1)
        defer { repo.remove() }
        let script = repo.sandbox.root.appending(path: "bin/failing-git")
        try Fixtures.writeScript("echo 'fatal: broken' >&2; exit 128", to: script)
        for program in [script, repo.sandbox.root.appending(path: "bin/no-git")] {
            let runner = GitRunner(executable: program)
            let error = await #expect(throws: GitError.self) {
                try await LogStore.read(runner: runner, cwd: repo.url, env: repo.readEnv, layout: { .init() })
            }
            #expect(error?.exitCode == (program == script ? 128 : nil))
        }
    }

    @Test("a cancel ends a read whose layout waits, and its closure is cancelled", .timeLimit(.minutes(5)))
    func cancelWhileTheLayoutWaits() async throws {
        let repo = try await Repo(commits: 20, seed: 1)
        defer { repo.remove() }
        let (started, start) = AsyncStream.makeStream(of: Void.self)
        let (ended, end) = AsyncStream.makeStream(of: Bool.self)
        let task = Task {
            try await LogStore.read(runner: repo.sandbox.runner, cwd: repo.url, env: repo.readEnv, layout: {
                start.yield()
                try? await Task.sleep(for: .seconds(3600))
                end.yield(Task.isCancelled)
                return .init()
            })
        }
        for await _ in started { break }
        task.cancel()
        await #expect(throws: CancellationError.self) { try await task.value }
        for await isCancelled in ended {
            #expect(isCancelled)
            break
        }
    }

    @Test("a cancel ends a read while git runs, after the first page too", .timeLimit(.minutes(5)))
    func cancelWhileGitRuns() async throws {
        let repo = try await Repo(commits: 700, seed: 1)
        defer { repo.remove() }
        let pidFile = repo.sandbox.root.appending(path: "pid")
        let runner = try repo.slowRunner("echo $$ > '\(pidFile.path)'; exec sleep 60")
        let (pages, page) = AsyncStream.makeStream(of: Int.self)
        let task = Task {
            try await LogStore.read(
                runner: runner, cwd: repo.url, env: repo.readEnv, layout: { .init() },
                firstPage: { page.yield($0.count) })
        }
        for await count in pages {
            #expect(count >= 500)
            break
        }
        while (try? String(contentsOf: pidFile, encoding: .utf8))?.hasSuffix("\n") != true {
            try await Task.sleep(for: .milliseconds(10))
        }
        let pid = try #require(pid_t(String(contentsOf: pidFile, encoding: .utf8).filter(\.isNumber)))
        let time = try await ContinuousClock().measure {
            task.cancel()
            await #expect(throws: CancellationError.self) { try await task.value }
            // The read does not wait for git's end, but the test does, or it could leave git behind.
            while kill(pid, 0) == 0 { try await Task.sleep(for: .milliseconds(10)) }
        }
        #expect(time < .seconds(30), "git ended by itself")
    }

    // MARK: - Windows and lists

    @Test("windows: their borders, more of them than are kept, and many readers at once")
    func windows() async throws {
        let repo = try await Repo(commits: 1500, seed: 2)
        defer { repo.remove() }
        let arrays = try await repo.arrays()
        let log = try await repo.read()
        for border in stride(from: 0, to: 1500, by: 64) {
            for at in [border - 1, border, border + 1] where arrays.commits.indices.contains(at) {
                #expect(log.commits[at] == arrays.commits[at] && log.rows[at] == arrays.rows[at])
            }
        }
        #expect(log.commits[1499] == arrays.commits[1499] && !log.commits.indices.contains(1500))
        let wrong = await withTaskGroup(of: Int.self) { group in
            for seed in 0..<8 {
                group.addTask {
                    var random = SplitMix(state: UInt64(seed))
                    var wrong = 0
                    for _ in 0..<2000 {
                        let at = Int.random(in: 0..<1500, using: &random)
                        if log.commits[at] != arrays.commits[at] || log.rows[at] != arrays.rows[at] { wrong += 1 }
                    }
                    return wrong
                }
            }
            return await group.reduce(0, +)
        }
        #expect(wrong == 0)
    }

    @Test("an index out of range stops the app, as in an array")
    func outOfRange() async {
        await #expect(processExitsWith: .failure) { _ = LogStore.empty.commits[0] }
        await #expect(processExitsWith: .failure) { _ = LogStore.empty.rows[-1] }
    }

    @Test("lists of any size: hashes of rows, rows of hashes, commits")
    func lists() async throws {
        let repo = try await Repo(commits: 400, seed: 9)
        defer { repo.remove() }
        let arrays = try await repo.arrays()
        let log = try await repo.read()
        let all = arrays.commits.map(\.hash)
        #expect(log.hashes(in: 0..<400) == all)
        #expect(log.hashes(in: 130..<131) == [all[130]] && log.hashes(in: 400..<400).isEmpty)
        #expect(log.hashes(at: [399, 0, 0, 17]) == [all[399], all[0], all[0], all[17]])
        #expect(log.hashes(at: IndexSet([5, 300, 2])) == [all[2], all[5], all[300]])
        #expect(log.hashes(at: []).isEmpty && log.indices(of: []).isEmpty)

        let others = [
            "", "main", Self.gone, all[3].uppercased(), String(repeating: "a", count: 64), String(all[3].dropLast()),
            String(all[3].dropLast()) + "g", String(repeating: "é", count: 20),
        ]
        let none = [Int?](repeating: nil, count: others.count)
        #expect(log.indices(of: others + [all[7]] + others) == none + [7] + none)
        #expect(others.allSatisfy { log.commitIndex[$0] == nil })
        #expect(log.indices(of: all.reversed()) == (0..<400).reversed())

        let some = [0, 1, 63, 64, 200, 263, 264, 399]
        #expect(try log.commits(at: some) == some.map { arrays.commits[$0] })
        #expect(try log.commits(at: []).isEmpty)
    }

    @Test("a merge among commits, and commits that follow each other by first parents")
    func mergesAndChains() async throws {
        // More than the 512 rows that are asked for at a time.
        let repo = try await Repo(commits: 1300, seed: 11)
        defer { repo.remove() }
        let commits = try await repo.arrays().commits
        let index = Dictionary(uniqueKeysWithValues: commits.enumerated().map { ($1.hash, $0) })
        let log = try await repo.read()

        let single = commits.indices.filter { commits[$0].parents.count < 2 }
        let merges = commits.indices.filter { commits[$0].parents.count > 1 }
        #expect(single.count > 512 && !log.hasMerge(at: single))
        #expect(commits.indices.allSatisfy { log.hasMerge(at: [$0]) == (commits[$0].parents.count > 1) })
        #expect(log.hasMerge(at: single.prefix { $0 < merges.last! } + [merges.last!]))
        // A selection keeps its order when a reload changes the log's.
        #expect(!log.hasMerge(at: single.reversed()) && !log.hasMerge(at: [single.last!, single[0], single[0]]))
        #expect(log.hasMerge(at: [merges.last!, single[0]]) && log.hasMerge(at: [single.last!, merges[0], single[0]]))
        #expect(log.hasMerge(at: [single[0], merges.last!]) && !log.hasMerge(at: [single[0], single.last!]))

        var chain = [0]
        while let parent = commits[chain.last!].parents.first { chain.append(index[parent]!) }
        #expect(chain.last! - chain[0] > 512 && log.isChain(at: chain))
        #expect(log.isChain(at: Array(chain.dropFirst())) && log.isChain(at: [chain[3]]))
        for gap in 1..<chain.count - 1 {
            var broken = chain
            broken.remove(at: gap)
            #expect(!log.isChain(at: broken), "without \(gap)")
        }
        // A commit without parents ends a chain.
        let root = chain.last!
        if root + 1 < commits.count { #expect(!log.isChain(at: chain + [root + 1])) }
        // Another branch's commit between two of them.
        let other = commits.indices.first { $0 > chain[1] && !chain.contains($0) }!
        #expect(!log.isChain(at: (chain + [other]).sorted()))
        for log in [log, .empty] { #expect(!log.hasMerge(at: []) && log.isChain(at: [])) }
    }

    @Test("a repository without commits, and a log never read")
    func emptyLogs() async throws {
        let repo = try await Repo(commits: 0, seed: 0)
        defer { repo.remove() }
        let layout = LogStore.Layout(
            top: [GraphSyntheticRow(kind: .wip, id: "wip", base: nil)],
            hung: [GraphSyntheticRow(kind: .worktreeWIP, id: "/wt", base: Self.gone)])
        let unborn = try await repo.read(layout)
        #expect(unborn.isComplete && unborn.syntheticRows.count == 2)
        Self.expectEqual(unborn, Arrays([], layout, isWhole: false))
        #expect(!LogStore.empty.isComplete && LogStore.empty.lanes == 0)

        let refs = Refs(head: .unborn("main"), localBranches: [], remoteBranches: [], tags: [])
        for log in [unborn, .empty] {
            #expect(log.count == 0 && log.commits.indices.isEmpty && log.commitIndex[Self.gone] == nil)
            #expect(log.hashes(in: 0..<0).isEmpty && log.hashes(at: []).isEmpty)
            #expect(HeadReach(log: log, head: Self.gone).count == 0)
            #expect(WorktreeReach.masks(log: log, tips: [Self.gone]).isEmpty)
            #expect(BranchAttribution.claims(log: log, refs: refs).claims.isEmpty)
            #expect(LaneLine.commits(through: 0, in: log).isEmpty)
            #expect(FirstParentLine.places(of: [0], head: Self.gone, in: log) == [.off])
            #expect(await CommitSearch.Index(log).count == 0)
            #expect(try await log.authors().isEmpty)
            #expect(try await log.rows(by: []).isEmpty)
            let selection = try await CatchUp.select(
                log: log, candidates: .first(10), tips: [CatchUpTests.main], hidden: [], solo: [], checkedBranches: nil,
                checkedAuthors: nil, authorKey: { email, _ in email })
            #expect(selection.total == 0 && selection.branches.isEmpty && selection.authors.isEmpty)
            #expect(try await log.laidOut(layout).count == 0)
        }
    }

    // MARK: - Questions about the whole log

    @Test("reach, masks, claims, lane lines and first parents are those of the arrays")
    func reachEqualsArrays() async throws {
        let repo = try await Repo(commits: 500, seed: 13)
        defer { repo.remove() }
        let arrays = try await repo.arrays()
        let log = try await repo.read()
        let (commits, index) = (arrays.commits, arrays.index)

        for head in [commits[0].hash, commits[77].hash, commits[499].hash, Self.gone, "no hash", nil] {
            let (new, old) = (HeadReach(log: log, head: head), HeadReach(commits: commits, index: index, head: head))
            #expect(new.count == old.count && new.runs(in: 0..<500) == old.runs(in: 0..<500))
        }
        let tips: [String?] = [commits[3].hash, nil, Self.gone, "no hash"] + (0..<70).map { commits[$0 * 7].hash }
        #expect(WorktreeReach.masks(log: log, tips: tips)
            == WorktreeReach.masks(commits: commits, index: index, tips: tips))

        let refs = try await repo.refs()
        #expect(refs.localBranches.count == 6)
        let new = BranchAttribution.claims(log: log, refs: refs)
        let old = BranchAttribution.claims(commits: commits, refs: refs, index: index)
        #expect(new.names == old.names && new.claims == old.claims && Set(new.claims).count > 3)

        #expect(LaneLine.commits(through: -1, in: log).isEmpty && LaneLine.commits(through: 500, in: log).isEmpty)
        for at in stride(from: 0, to: 500, by: 7) {
            #expect(LaneLine.commits(through: at, in: log)
                == LaneLine.commits(through: at, commits: commits, rows: arrays.rows, commitIndex: index))
        }

        let all = Array(commits.indices)
        for head in [commits[0].hash, commits[30].hash, Self.gone, "no hash"] {
            for toMerge in [true, false] {
                #expect(FirstParentLine.places(of: [-1, 500, .max], head: head, in: log, toMerge: toMerge)
                    == [.off, .off, .off])
                var line = FirstParentLine(head: head)
                // In steps, as one menu asks after the other.
                for last in [40, 499] {
                    line.walk(past: last, toMerge: toMerge, commits: commits, commitIndex: index)
                    let places = FirstParentLine.places(of: Array(all[...last]), head: head, in: log, toMerge: toMerge)
                    #expect(places == all[...last].map { line.place(of: $0) })
                }
            }
        }
    }

    @Test("a cancelled task gets no reach, masks or claims, and an empty index")
    func cancelledQuestions() async throws {
        let repo = try await Repo(commits: 70, seed: 4)
        defer { repo.remove() }
        let log = try await repo.read()
        let refs = try await repo.refs()
        await Task {
            withUnsafeCurrentTask { $0?.cancel() }
            let head = log.commits[0].hash
            let reach = HeadReach(log: log, head: head)
            #expect(reach.count == 70 && reach.runs(in: 0..<70).isEmpty)
            #expect(WorktreeReach.masks(log: log, tips: [head]) == [UInt64](repeating: 0, count: 70))
            #expect(BranchAttribution.claims(log: log, refs: refs).claims == [Int32](repeating: -1, count: 70))
            #expect(await CommitSearch.Index(log).count == 0)
            await #expect(throws: CancellationError.self) { try await repo.read() }
            await #expect(throws: CancellationError.self) { try await log.authors() }
            await #expect(throws: CancellationError.self) { try await log.rows(by: []) }
            await #expect(throws: CancellationError.self) { try await log.laidOut(.init()) }
        }.value
    }

    /// Cancels `ask` after growing parts of the time it takes. It has the right answer when a cancel comes too late, but
    /// one must come in time.
    private static func expectCancels(
        of what: String, _ ask: @escaping @Sendable () async throws -> some Equatable & Sendable
    ) async throws {
        let clock = ContinuousClock()
        var start = clock.now
        let expected = try await ask()
        var time = clock.now - start
        var (cancelled, step) = (0, 0)
        while step < 8 || cancelled == 0 {
            try #require(step < 2000, "\(what): no cancel came in time")
            let (started, begin) = AsyncStream.makeStream(of: Void.self)
            let task = Task {
                begin.yield()
                return try await ask()
            }
            for await _ in started { break }
            start = clock.now
            // Never at once: a task that is cancelled before it asks does not reach the core.
            try await Task.sleep(for: time * (step % 8 + 1) / 10)
            task.cancel()
            do {
                let answer = try await task.value
                #expect(answer == expected, "\(what)")
                // The first one can have been slow.
                time = min(time, clock.now - start)
            } catch is CancellationError {
                cancelled += 1
            }
            step += 1
        }
    }

    @Test("a cancel ends a question that the core is answering", .timeLimit(.minutes(5)))
    func cancelledInTheCore() async throws {
        let sandbox = try await Sandbox()
        defer { sandbox.remove() }
        // So many commits that a question takes some milliseconds.
        let script = sandbox.root.appending(path: "bin/long-git")
        try Fixtures.writeScript(#"""
            exec /usr/bin/perl -e 'for my $i (1..200_000) {
                printf "%08x%032x\x1f%08x%032x\x1f1\x1f1\x1fAda %d\x1fa\@b\x1fAda\x1fa\@b\x1fNo. %d\x1f\0",
                    $i, $i, $i + 1, $i + 1, $i % 50, $i;
            }'
            """#, to: script)
        let log = try await LogStore.read(
            runner: GitRunner(executable: script), cwd: sandbox.root, env: [:], layout: { .init() })
        #expect(log.count == 200_000)
        try await Self.expectCancels(of: "authors") { try await log.authors() }
        let some = Array(try await log.authors().prefix(9))
        try await Self.expectCancels(of: "rows(by:)") { try await log.rows(by: some) }
        try await Self.expectCancels(of: "laidOut") { try await log.laidOut(.init(coloring: .column)).count }
        let tips = (0..<200).map { number in
            CatchUp.BranchTip(
                name: "\(number)", refName: "refs/heads/\(number)", hash: log.commits[number * 900].hash,
                isHead: number == 0)
        }
        try await Self.expectCancels(of: "CatchUp.select") {
            let selection = try await CatchUp.select(
                log: log, candidates: .first(200_000), tips: tips, hidden: [], solo: [], checkedBranches: nil,
                checkedAuthors: nil, authorKey: { _, name in name })
            return selection.commits
        }
    }

    @Test("the search finds the same in both logs, with the stashes behind them")
    func searchEqualsArrays() async throws {
        let repo = try await Repo(commits: 500, seed: 17)
        defer { repo.remove() }
        let arrays = try await repo.arrays()
        let log = try await repo.read()
        let stashes = ["WIP on main: Step 7", "On side: über"].enumerated().map { at, message in
            Commit(hash: String(repeating: "\(at)", count: 40), parents: [], authorName: "", authorEmail: "",
                   authorDate: .distantPast, committerDate: .distantPast, subject: message, body: "")
        }
        let old = CommitSearch.Index(arrays.commits + stashes)
        let new = await CommitSearch.Index(log, then: stashes)
        #expect(new.count == 502 && old.count == 502)
        let hash = String(arrays.commits[9].hash.prefix(6))
        for query in ["step 7", "uber", "topic 3", "WIP", "0000", hash, "nothing", ""] {
            #expect(CommitSearch.matches(in: new, query: query) == CommitSearch.matches(in: old, query: query))
        }
        #expect(CommitSearch.matches(in: new, query: "wip") == [500])
        #expect(await CommitSearch.Index(log).count == 500)
    }

    @Test("the authors come in the order of their first commit, then the rows of some of them")
    func authorsAndTheirRows() async throws {
        let repo = try await Repo(commits: 300, seed: 19)
        defer { repo.remove() }
        let commits = try await repo.arrays().commits
        let log = try await repo.read()
        var seen: [[String]] = []
        var counts: [[String]: Int] = [:]
        for commit in commits {
            let author = [commit.authorName, commit.authorEmail]
            if counts[author] == nil { seen.append(author) }
            counts[author, default: 0] += 1
        }
        let authors = try await log.authors()
        #expect(authors.map { [$0.name, $0.email] } == seen && authors.count == 6)
        #expect(authors.map(\.count) == seen.map { counts[$0]! })
        for some in [Array(authors[1...2]), [], authors] {
            let names = some.map { [$0.name, $0.email] }
            #expect(try await log.rows(by: some)
                == commits.map { names.contains([$0.authorName, $0.authorEmail]) })
        }
    }

    @Test("a catch-up selects the same from both logs, whatever the filters", arguments: 0..<6)
    func catchUpEqualsArrays(seed: Int) async throws {
        let repo = try await Repo(commits: 260, seed: UInt64(100 + seed))
        defer { repo.remove() }
        var random = repo.random
        let arrays = try await repo.arrays()
        let log = try await repo.read()
        var tips = Repo.branches.enumerated().map { at, name in
            CatchUp.BranchTip(
                name: name, refName: "refs/heads/\(name)", hash: repo.hashes[repo.tips[at]!], isHead: at == 0)
        }
        // More than one word of them.
        for number in 0..<80 {
            let hash = number == 40 ? "no hash" : repo.hashes.randomElement(using: &random)!
            tips.append(.init(name: "origin/\(number)", refName: "refs/remotes/origin/\(number)", hash: hash))
        }
        func some(_ all: [String], _ share: Int) -> [String] {
            all.filter { _ in Int.random(in: 0..<100, using: &random) < share }
        }
        let key = { @Sendable (email: String, name: String) in name.isEmpty ? email : name.lowercased() }
        let allTips = tips
        for round in 0..<40 {
            // Without refs there is none, and no tip here is in the log.
            tips = [36: [], 37: [allTips[46]]][round] ?? allTips
            let names = tips.map(\.refName)
            let hidden = Set(some(names, round % 3 == 0 ? 0 : 20))
            let solo = round % 5 == 0 ? some(names, 10) : []
            let branches = round % 4 == 0 ? nil : Set(some(names, [100, 60, 5][round % 3]))
            let authors = round % 2 == 0 ? nil : Set(some(["ann", "bob", "eve", "jörg müller", "nobody"], 50))
            let cap = [400, 5, 0][round % 3]
            let count = Int.random(in: 0...300, using: &random)
            let list = round % 4 < 2
                ? Array(0..<count) : (0..<count).map { _ in Int.random(in: -5..<270, using: &random) }
            let new = try await CatchUp.select(
                log: log, candidates: round % 4 < 2 ? .first(count) : .rows(list), tips: tips, hidden: hidden,
                solo: solo, checkedBranches: branches, checkedAuthors: authors, authorKey: key, cap: cap)
            let old = CatchUp.select(
                commits: arrays.commits, commitIndex: arrays.index, candidates: list, tips: tips, hidden: hidden,
                solo: solo, checkedBranches: branches, checkedAuthors: authors, authorKey: key, cap: cap)
            #expect(new.branches == old.branches && new.authors == old.authors, "round \(round)")
            #expect(new.commits == old.commits && new.legend == old.legend, "round \(round)")
            #expect(new.total == old.total, "round \(round)")
        }
    }
}
