// Key feature tests for the process layer (task 2.5): a failing git command surfaces its exit code and
// stderr tail, cancelling a stream really stops the child process, a stream cuts an over-long line (yielded
// before EOF) and resumes at the next one, and GitExecutable rejects a git older than 2.36 while accepting
// 2.36 itself. A git that never reads its stdin cannot end the app, no password leaves with stderr, arguments arrive
// as they are, and writes keep their order.
import Foundation
import HistqCore
import Synchronization
import Testing

struct GitRunnerTests {
    @Test("a failing command throws GitError with its exit code and stderr tail")
    func failingCommandReportsExitCodeAndStderrTail() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let work = folder.appending(path: "not-a-repo", directoryHint: .isDirectory)
        try FileManager.default.createDirectory(at: work, withIntermediateDirectories: true)
        var env = Fixtures.hermeticEnvironment(home: folder)
        // Never discover a repo above the temp folder, whatever the machine's temp path is inside.
        env["GIT_CEILING_DIRECTORIES"] = folder.path

        let runner = GitRunner(executable: Fixtures.git)
        let error = try await #require(throws: GitError.self) {
            try await runner.run(["rev-parse", "--git-dir"], cwd: work, env: env, timeout: .seconds(30))
        }
        #expect(error.exitCode == 128)
        #expect(error.stderrTail.contains("not a git repository"), "stderr tail: \(error.stderrTail)")
        #expect(error == .other(exit: 128, stderrTail: error.stderrTail))
    }

    @Test("cancelling the task that consumes a stream terminates the child process")
    func cancellingStreamTerminatesChild() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        // A fake git that prints forever, at a path unique to this test so `pgrep -f` matches only it.
        let fakeGit = folder.appending(path: "fake-git-\(UUID().uuidString)/git")
        try Fixtures.writeScript("while :; do echo tick; done", to: fakeGit)
        let marker = NSRegularExpression.escapedPattern(for: fakeGit.path)
        let env = Fixtures.hermeticEnvironment(home: folder)

        let runner = GitRunner(executable: fakeGit)
        let stream = await runner.stream(["log"], cwd: folder, env: env)
        let (ready, readyContinuation) = AsyncStream<Void>.makeStream()
        let consumer = Task {
            defer { readyContinuation.finish() }
            for try await _ in stream { readyContinuation.yield() }
            try Task.checkCancellation()
        }
        var readyIterator = ready.makeAsyncIterator()
        try #require(await readyIterator.next() != nil, "the fake git printed nothing")
        #expect(try await Self.isRunning(marker, cwd: folder), "the child runs before the cancel")

        consumer.cancel()
        let outcome = await consumer.result
        #expect(throws: CancellationError.self) { try outcome.get() }
        let gone = try await Self.poll(upTo: .seconds(5)) { try await !Self.isRunning(marker, cwd: folder) }
        #expect(gone, "the child process is still running 5 s after the cancel")
    }

    @Test("a stream cuts a stdout line at maxLineBytes, drops its rest and resumes at the next line")
    func streamCutsLongLineAndResumes() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let fakeGit = folder.appending(path: "bin/git")
        try Fixtures.writeScript("head -c 1000000 /dev/zero | tr '\\0' q\nprintf '\\nshort\\n'", to: fakeGit)
        let env = Fixtures.hermeticEnvironment(home: folder)

        var lines: [GitRunner.Line] = []
        for try await line in await GitRunner(executable: fakeGit).stream(
            ["cat-file"], cwd: folder, env: env, timeout: .seconds(30), maxLineBytes: 4_096)
        where line.source == .stdout {
            lines.append(line)
        }
        try #require(lines.count == 2, "lines: \(lines.map(\.text.utf8.count))")
        #expect(lines[0].truncated)
        #expect(lines[0].text == String(repeating: "q", count: 4_096))
        #expect(lines[1].text == "short")
        #expect(!lines[1].truncated)
    }

    @Test("a cut line is yielded while git is still writing it, before any delimiter or EOF")
    func streamYieldsCutLineBeforeEOF() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        // Shell builtins only, so the stop's SIGINT ends it: one endless line.
        let fakeGit = folder.appending(path: "bin/git")
        try Fixtures.writeScript("while :; do printf 'qqqqqqqqqqqqqqqq'; done", to: fakeGit)
        let env = Fixtures.hermeticEnvironment(home: folder)

        var first: GitRunner.Line?
        for try await line in await GitRunner(executable: fakeGit).stream(
            ["cat-file"], cwd: folder, env: env, timeout: .seconds(30), maxLineBytes: 4_096) {
            first = line
            break
        }
        #expect(first?.source == .stdout)
        #expect(first?.truncated == true)
        #expect(first?.text.utf8.count == 4_096)
    }

    @Test("GitExecutable rejects git 2.35.1 as too old and accepts git 2.36.0")
    func executableEnforcesMinimumVersion() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let old = folder.appending(path: "old/git")
        let current = folder.appending(path: "current/git")
        try Fixtures.writeScript("echo 'git version 2.35.1'", to: old)
        try Fixtures.writeScript("echo 'git version 2.36.0'", to: current)

        await #expect(throws: GitExecutableError.tooOld(GitVersion(2, 35, 1))) {
            try await GitExecutable.resolve(override: old.path)
        }
        let accepted = try await GitExecutable.resolve(override: current.path)
        #expect(accepted.version == GitVersion(2, 36, 0))
        #expect(accepted.url.path == current.path)
    }

    @Test("a git that exits without reading 10 MB of stdin gives its exit code, and this process lives")
    func childExitsBeforeReadingStdin() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let fakeGit = folder.appending(path: "bin/git")
        try Fixtures.writeScript("exit 3", to: fakeGit)
        let env = Fixtures.hermeticEnvironment(home: folder)
        let stdin = Data(repeating: UInt8(ascii: "x"), count: 10_000_000)

        let runner = GitRunner(executable: fakeGit)
        let error = try await #require(throws: GitError.self) {
            try await runner.run(["apply"], cwd: folder, env: env, stdin: stdin, timeout: .seconds(30))
        }
        #expect(error == .other(exit: 3, stderrTail: ""))
        let result = try await runner.run(
            ["apply"], cwd: folder, env: env, stdin: stdin, timeout: .seconds(30), allowedExitCodes: [3])
        #expect(result.exitCode == 3)
    }

    @Test("the stderr tail of an error and of a result has no user part of a URL")
    func stderrTailHidesURLCredentials() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let fakeGit = folder.appending(path: "bin/git")
        try Fixtures.writeScript(
            "echo \"fatal: unable to access 'https://ann:s3cret@example.com/a.git/'\" >&2; exit \"$1\"", to: fakeGit)
        let env = Fixtures.hermeticEnvironment(home: folder)

        let runner = GitRunner(executable: fakeGit)
        let error = try await #require(throws: GitError.self) {
            try await runner.run(["1"], cwd: folder, env: env, timeout: .seconds(30))
        }
        let result = try await runner.run(["0"], cwd: folder, env: env, timeout: .seconds(30))
        for tail in [error.stderrTail, result.stderrTail] {
            #expect(tail.contains("example.com/a.git"))
            #expect(!tail.contains("ann") && !tail.contains("s3cret"), "stderr tail: \(tail)")
        }
    }

    @Test("a non-ASCII argument reaches git as it is, not decomposed")
    func nonASCIIArgumentIsUnchanged() async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let env = Fixtures.hermeticEnvironment(home: folder)
        let runner = GitRunner(executable: Fixtures.git)
        func git(_ args: [String], stdin: String? = nil) async throws -> String {
            try await runner.run(args, cwd: folder, env: env, stdin: stdin.map { Data($0.utf8) }, timeout: .seconds(30))
                .text.trimmingCharacters(in: .newlines)
        }
        let path = "b\u{ED}-m\u{1EAD}t/key.txt"
        _ = try await git(["init", "-q"])
        let blob = try await git(["hash-object", "-w", "--stdin"], stdin: "key")
        // Through stdin, so that the tree has the composed form whatever happens to arguments.
        _ = try await git(["update-index", "--index-info"], stdin: "100644 \(blob)\t\(path)\n")
        _ = try await git(["-c", "user.name=T", "-c", "user.email=t@example.com", "commit", "-q", "-m", "key"])
        #expect(try await git(["rev-parse", "HEAD:\(path)"]) == blob)
    }

    @Test("queued writes run in call order; one cancelled while it waits throws at once and blocks nobody")
    func mutateKeepsOrderPastACancelledWrite() async throws {
        let runner = GitRunner(executable: Fixtures.git)
        let (gate, openGate) = AsyncStream<Void>.makeStream()
        let ran = Ran()
        let writes = await runner.queueWrites(40) { index in
            if index == 0 { for await _ in gate {} }
            ran.indices.withLock { $0.append(index) }
            if index == 10 { throw Refused() }
        }
        await runner.passTurn()

        writes[20].cancel()
        // The first write still holds the lane, so this does not wait for it.
        await #expect(throws: CancellationError.self) { try await writes[20].value }
        #expect(ran.indices.withLock { $0 } == [])
        openGate.finish()
        for (index, write) in writes.enumerated() where index != 10 && index != 20 { try await write.value }
        await #expect(throws: Refused.self) { try await writes[10].value }
        #expect(ran.indices.withLock { $0 } == Array(0..<40).filter { $0 != 20 })
    }

    // MARK: - Helpers

    private struct Refused: Error {}

    /// The writes that ran, in order.
    private final class Ran: Sendable {
        let indices = Mutex<[Int]>([])
    }

    /// True while a process whose command line matches `pattern` exists (`pgrep -f`, scoped to the
    /// test's unique script path, never a broad name such as `git`).
    private static func isRunning(_ pattern: String, cwd: URL) async throws -> Bool {
        let pgrep = GitRunner(executable: URL(filePath: "/usr/bin/pgrep"))
        let result = try await pgrep.run(
            ["-f", pattern], cwd: cwd, env: ["PATH": "/usr/bin:/bin", "HOME": cwd.path], timeout: .seconds(5),
            allowedExitCodes: [0, 1])
        return result.exitCode == 0
    }

    /// Checks `condition` every 50 ms until it holds (true) or `limit` passes (false).
    private static func poll(upTo limit: Duration, _ condition: () async throws -> Bool) async throws -> Bool {
        let deadline = ContinuousClock.now + limit
        while ContinuousClock.now < deadline {
            if try await condition() { return true }
            try await Task.sleep(for: .milliseconds(50))
        }
        return try await condition()
    }
}

extension GitRunner {
    /// Calls `mutate` `count` times, in order: the tasks belong to this actor, which takes them one after another.
    fileprivate func queueWrites(
        _ count: Int, _ body: @escaping @Sendable (Int) async throws -> Void
    ) -> [Task<Void, any Error>] {
        (0..<count).map { index in Task { try await self.mutate { try await body(index) } } }
    }

    /// Returns once the actor has taken every call made before.
    fileprivate func passTurn() {}
}
