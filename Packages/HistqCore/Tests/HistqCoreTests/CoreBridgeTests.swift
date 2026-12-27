// The bridge to the Rust core: a result, an error and a cancel come out as Swift's own, a stream delivers its items, and
// an op the consumer gave up is stopped and freed.
import Foundation
@testable import HistqCore
import Synchronization
import Testing

struct CoreBridgeTests {
    /// The `GIT` of histq_core.h.
    private struct Git: Encodable {
        var program = Fixtures.git.path
        var args: [String] = []
        let cwd: String
        let env: [String: String]
        var stop_mode = "interrupt"
        var report_start: Bool?
        var report_finish: Bool?
    }

    private struct Reply: Decodable {
        let exit_code: Int32
        let stdout: [Int]
    }

    @Test("the linked core is the one scripts/build-core.sh wrote last")
    func buildInfo() throws {
        let written = URL(filePath: #filePath).deletingLastPathComponent()
            .appending(path: "../../Binaries/build-info.txt").standardizedFileURL
        let info = try JSONDecoder().decode([String: String].self, from: Data(RustCore.buildInfo.utf8))
        let hash = try #require(info["hash"])
        #expect(try String(contentsOf: written, encoding: .utf8).hasPrefix("hash=\(hash)\n"))
        #expect(info["profile"] == "release")
    }

    @Test("an op gives git's output, and a failing git an error that does not print its stderr")
    func resultAndError() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        var env = Fixtures.hermeticEnvironment(home: folder)
        env["GIT_CEILING_DIRECTORIES"] = folder.deletingLastPathComponent().path

        let message = try await RustCore.run(
            CoreMessage("git.run", Git(args: ["--version"], cwd: folder.path, env: env)))
        let reply: Reply = try message.decode()
        #expect(reply.exit_code == 0)
        #expect(reply.stdout == [0, message.bytes.count])
        #expect(String(decoding: message.bytes, as: UTF8.self).hasPrefix("git version"))

        let request = try CoreMessage("git.run", Git(args: ["rev-parse", "--git-dir"], cwd: folder.path, env: env))
        let error = try await #require(throws: CoreFailure.self) { try await RustCore.run(request) }
        #expect(error.kind == "git_failed")
        #expect(String(decoding: error.json, as: UTF8.self).contains("not a git repository"))
        #expect(!"\(error)".contains("repository"))
    }

    @Test("a stream delivers its items, and a call answers about them")
    func streamAndCall() async throws {
        struct Read: Encodable {
            let git: Git
            var query = ["order": "date"]
            var first_rows = 4
        }
        let fixture = try await Fixtures.copy()
        defer { fixture.remove() }
        let repo = fixture.repo("graph")
        let head = try await fixture.git(["rev-parse", "HEAD"], in: repo)

        var sizes: [Int] = []
        let request = try CoreMessage("log.commits", Read(git: Git(cwd: repo.path, env: fixture.base)))
        for try await size in RustCore.stream(request, onItem: {
            $1.yield(try #require(try $0.decode([String: Int].self)["commits"]))
        }) {
            sizes.append(size)
        }
        #expect(sizes.first == 4)
        let expected = try await fixture.git(["rev-list", "--count", "--exclude=refs/stash", "--all"], in: repo)
        #expect(sizes.reduce(0, +) == Int(expected))

        let arguments = try RustCore.call(CoreMessage("log.arguments", ["query": ["order": "date"]])) {
            try $0.decode([String: [String]].self)
        }
        #expect(arguments["arguments"]?.first == "log")

        struct Find: Encodable {
            let handle: UInt64
            let hash: String
        }
        let error = #expect(throws: CoreFailure.self) {
            try RustCore.call(CoreMessage("log.find", Find(handle: .max, hash: head))) { _ in }
        }
        #expect(error?.kind == "no_handle")
    }

    @Test("cancelling the task stops git and throws CancellationError")
    func cancelRun() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let script = folder.appending(path: "git")
        let pidFile = folder.appending(path: "pid")
        try Fixtures.writeScript("echo $$ > pid.new && mv pid.new pid && exec sleep 60", to: script)
        let request = try CoreMessage(
            "git.run",
            Git(program: script.path, cwd: folder.path, env: Fixtures.hermeticEnvironment(home: folder)))

        let task = Task { try await RustCore.run(request) }
        #expect(await Self.poll { FileManager.default.fileExists(atPath: pidFile.path) }, "the script did not start")
        let pid = try #require(pid_t(String(contentsOf: pidFile, encoding: .utf8).filter(\.isNumber)))
        task.cancel()
        await #expect(throws: CancellationError.self) { try await task.value }
        #expect(kill(pid, 0) == -1, "the final event comes once git is gone")
    }

    /// Hands the task's jobs to the test, which so decides when the task goes on.
    private final class Jobs: TaskExecutor {
        let (stream, continuation) = AsyncStream.makeStream(of: UnownedJob.self)
        func enqueue(_ job: consuming ExecutorJob) { continuation.yield(UnownedJob(job)) }
        func run(_ job: UnownedJob) { job.runSynchronously(on: asUnownedTaskExecutor()) }
    }

    @Test("a cancel right after the op failed still throws CancellationError", .timeLimit(.minutes(5)))
    func cancelAfterFailure() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let script = folder.appending(path: "git")
        try Fixtures.writeScript("until [ -e go ]; do sleep 0.01; done; exit 1", to: script)
        let request = try CoreMessage(
            "git.run",
            Git(program: script.path, cwd: folder.path, env: Fixtures.hermeticEnvironment(home: folder)))
        let executor = Jobs()
        var jobs = executor.stream.makeAsyncIterator()

        let task = Task(executorPreference: executor) { try await RustCore.run(request) }
        executor.run(try #require(await jobs.next()))
        // Only now, with the task suspended, may git fail: a result that came earlier would need no second job.
        try Data().write(to: folder.appending(path: "go"))
        // Comes once the op has failed: only its result wakes the task.
        let resume = try #require(await jobs.next())
        task.cancel()
        executor.run(resume)
        await #expect(throws: CancellationError.self) { try await task.value }
    }

    // MARK: - Handles and host requests

    /// A request about a log, with only what its op needs.
    private struct LogRequest: Encodable {
        var handle: UInt64?
        var git: Git?
        var query: [String: String]?
        var layout: [String: String]?
    }

    private struct NewVersion: Decodable {
        struct Version: Decodable { let handle: UInt64 }
        let version: Version?

        /// Owns the handle, whose number goes to `seen`.
        func own(_ seen: borrowing Mutex<[UInt64]>) -> CoreHandle? {
            guard let version else { return nil }
            seen.withLock { $0.append(version.handle) }
            return CoreHandle(version.handle)
        }
    }

    /// Whether the core still has the version `handle` of a log.
    private static func isAlive(_ handle: UInt64) throws -> Bool {
        do {
            try RustCore.call(CoreMessage("log.tips", ["handle": handle])) { _ in }
            return true
        } catch let error as CoreFailure where error.kind == "no_handle" {
            return false
        }
    }

    private static let layout = ["coloring": "branch"]

    private static func read(_ fixture: FixtureCopy) async throws -> LogStore {
        try await LogStore.read(
            runner: fixture.runner, cwd: fixture.repo("graph"), env: fixture.base, order: .date, layout: { .init() })
    }

    @Test("a handle that comes with the cancel is given back", .timeLimit(.minutes(5)))
    func handleAfterCancel() async throws {
        let fixture = try await Fixtures.copy()
        defer { fixture.remove() }
        let log = try await Self.read(fixture)
        let request = try CoreMessage("log.lay_out", LogRequest(handle: log.handle!.id, layout: Self.layout))
        let seen = Mutex<[UInt64]>([])
        let new = try await RustCore.value(of: request) { try $0.decode(NewVersion.self).own(seen) }
        #expect(try Self.isAlive(try #require(new).id))

        let executor = Jobs()
        var jobs = executor.stream.makeAsyncIterator()
        let late = Mutex<[UInt64]>([])
        try await withThrowingTaskGroup(of: Void.self) { group in
            group.addTask(executorPreference: executor) {
                _ = try await RustCore.value(of: request) { try $0.decode(NewVersion.self).own(late) }
            }
            executor.run(try #require(await jobs.next()))
            // Comes once the op is done.
            let resume = try #require(await jobs.next())
            group.cancelAll()
            executor.run(resume)
            await #expect(throws: CancellationError.self) { try await group.next() }
        }
        let handles = late.withLock { $0 }
        #expect(handles.count == 1)
        #expect(try handles.allSatisfy { try !Self.isAlive($0) })
        withExtendedLifetime((log, new)) {}
    }

    @Test("a handle that comes after an item failed is given back, in a later item or the result")
    func handleAfterFailedItem() async throws {
        struct Unreadable: Error {}
        let fixture = try await Fixtures.copy()
        defer { fixture.remove() }
        let log = try await Self.read(fixture)
        let git = Git(cwd: fixture.repo("graph").path, env: fixture.base, report_finish: true)
        let seen = Mutex<[UInt64]>([])

        // The gits of a reload report before its result comes.
        let reload = try CoreMessage(
            "log.reload", LogRequest(handle: log.handle!.id, git: git, query: ["order": "date"]))
        await #expect(throws: Unreadable.self) {
            _ = try await RustCore.value(
                of: reload, onItem: { _ in throw Unreadable() }, logLayout: { try CoreMessage(answer: Self.layout) }
            ) { try $0.decode(NewVersion.self).own(seen) }
        }
        #expect(seen.withLock { $0.count } == 1)

        // The version, then the report.
        let items = Mutex(0)
        let read = try CoreMessage("log.read", LogRequest(git: git, query: ["order": "date"]))
        await #expect(throws: Unreadable.self) {
            _ = try await RustCore.value(
                of: read,
                onItem: { item in
                    items.withLock { $0 += 1 }
                    _ = try item.decode(NewVersion.self).own(seen)
                    throw Unreadable()
                }, logLayout: { try CoreMessage(answer: Self.layout) }
            ) { $0 }
        }
        #expect(items.withLock { $0 } == 2)
        let handles = seen.withLock { $0 }
        #expect(handles.count == 2)
        #expect(try handles.allSatisfy { try !Self.isAlive($0) })
        withExtendedLifetime(log) {}
    }

    @Test("a host request that nothing answers fails the op, and does not hang it", .timeLimit(.minutes(5)))
    func unansweredHostRequests() async throws {
        let fixture = try await Fixtures.copy()
        defer { fixture.remove() }
        // So that the core has its host.
        _ = try await Self.read(fixture)
        var git = Git(cwd: fixture.repo("graph").path, env: fixture.base)
        let read = try CoreMessage("log.read", LogRequest(git: git, query: ["order": "date"]))
        let noClosure = await #expect(throws: CoreFailure.self) { try await RustCore.run(read) }
        #expect(noClosure?.kind == "no_host")

        git.args = ["--version"]
        git.report_start = true
        let run = try CoreMessage("git.run", git)
        let otherRequest = await #expect(throws: CoreFailure.self) {
            _ = try await RustCore.value(of: run, logLayout: { try CoreMessage(answer: Self.layout) }) { $0 }
        }
        #expect(otherRequest?.kind == "host_failed")
    }

    /// On the main actor, as the app calls it: the core runs `onItem` on its own threads all the same.
    @MainActor
    @Test("a consumer that stops early ends the op, and the op is freed")
    func abandonedStream() async throws {
        final class Probe: Sendable {}
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let script = folder.appending(path: "git")
        try Fixtures.writeScript("while :; do echo tick; sleep 0.01; done", to: script)
        let request = try CoreMessage(
            "git.stream",
            Git(program: script.path, cwd: folder.path, env: Fixtures.hermeticEnvironment(home: folder)))

        // The op owns its closures, so the probe lives as long as the op.
        weak var probe: Probe?
        do {
            let owned = Probe()
            probe = owned
            let sizes = RustCore.stream(request, of: Int.self) { [owned] view, stream in
                withExtendedLifetime(owned) { _ = stream.yield(view.bytes.count) }
            }
            for try await size in sizes {
                #expect(size > 0)
                break
            }
        }
        #expect(await Self.poll { probe == nil }, "the op is still alive")
    }

    /// Waits up to 10 s.
    @MainActor
    private static func poll(_ condition: () -> Bool) async -> Bool {
        for _ in 0..<500 {
            if condition() { return true }
            try? await Task.sleep(for: .milliseconds(20))
        }
        return condition()
    }
}
