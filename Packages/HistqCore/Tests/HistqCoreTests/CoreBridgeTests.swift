// The bridge to the Rust core: a result, an error and a cancel come out as Swift's own, a stream delivers its items, and
// an op the consumer gave up is stopped and freed.
import Foundation
@testable import HistqCore
import Testing

struct CoreBridgeTests {
    /// The `GIT` of histq_core.h.
    private struct Git: Encodable {
        var program = Fixtures.git.path
        var args: [String] = []
        let cwd: String
        let env: [String: String]
        var stop_mode = "interrupt"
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
            var order = "date"
            var coloring = "branch"
        }
        struct Item: Decodable {
            struct Version: Decodable {
                let handle: UInt64
                let complete: Bool
            }
            let version: Version
        }
        struct Find: Encodable {
            let handle: UInt64
            let hash: String
        }
        let fixture = try await Fixtures.copy()
        defer { fixture.remove() }
        let repo = fixture.repo("graph")
        let head = try await fixture.git(["rev-parse", "HEAD"], in: repo)

        // The handle is never given back: that comes with the first module that keeps one.
        var last: Item.Version?
        let request = try CoreMessage("log.read", Read(git: Git(cwd: repo.path, env: fixture.base)))
        for try await version in RustCore.stream(request, onItem: { $1.yield(try $0.decode(Item.self).version) }) {
            last = version
        }
        let version = try #require(last)
        #expect(version.complete)
        let found = try RustCore.call(CoreMessage("log.find", Find(handle: version.handle, hash: head))) {
            try $0.decode([String: Int].self)
        }
        #expect(found["row"] != nil)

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

    @Test("a cancel right after the op failed still throws CancellationError", .timeLimit(.minutes(5)))
    func cancelAfterFailure() async throws {
        /// Hands the task's jobs to the test, which so decides when the task goes on.
        final class Jobs: TaskExecutor {
            let (stream, continuation) = AsyncStream.makeStream(of: UnownedJob.self)
            func enqueue(_ job: consuming ExecutorJob) { continuation.yield(UnownedJob(job)) }
            func run(_ job: UnownedJob) { job.runSynchronously(on: asUnownedTaskExecutor()) }
        }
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
