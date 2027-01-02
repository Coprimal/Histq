// The bridge to the Rust core: a result, an error and a cancel come out as Swift's own, what a write did counts more
// than a cancel, a stream delivers its items, and an op the consumer gave up is stopped and freed. Every error of an op
// on a repository has one of Swift's.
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

    @Test("a cancel right after a write ended hands on its reply or its own error", .timeLimit(.minutes(5)),
          arguments: [0, 1] as [Int32])
    func cancelAfterWrite(exitCode: Int32) async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let script = folder.appending(path: "git")
        try Fixtures.writeScript("until [ -e go ]; do sleep 0.01; done; exit \(exitCode)", to: script)
        let request = try CoreMessage(
            "git.run",
            Git(program: script.path, cwd: folder.path, env: Fixtures.hermeticEnvironment(home: folder)))
        let executor = Jobs()
        var jobs = executor.stream.makeAsyncIterator()

        let task = Task(executorPreference: executor) { try await RustCore.write(request) }
        executor.run(try #require(await jobs.next()))
        // As in `cancelAfterFailure`: the second job comes once the op has ended.
        try Data().write(to: folder.appending(path: "go"))
        let resume = try #require(await jobs.next())
        task.cancel()
        executor.run(resume)
        if exitCode == 0 {
            let reply: Reply = try await task.value.decode()
            #expect(reply.exit_code == 0)
        } else {
            let error = await #expect(throws: CoreFailure.self) { try await task.value }
            #expect(error?.kind == "git_failed")
        }
    }

    @Test("a write that a cancel stopped, or that never started, throws CancellationError", arguments: [true, false])
    func cancelWrite(started: Bool) async throws {
        let folder = try Fixtures.makeTempDirectory()
        defer { Fixtures.removeTempDirectory(folder) }
        let script = folder.appending(path: "git")
        let ran = folder.appending(path: "ran")
        try Fixtures.writeScript("touch ran && exec sleep 60", to: script)
        let request = try CoreMessage(
            "git.run",
            Git(program: script.path, cwd: folder.path, env: Fixtures.hermeticEnvironment(home: folder)))

        let task = Task {
            while !started, !Task.isCancelled { await Task.yield() }
            return try await RustCore.write(request)
        }
        if started {
            #expect(await Self.poll { FileManager.default.fileExists(atPath: ran.path) }, "the script did not start")
        }
        task.cancel()
        await #expect(throws: CancellationError.self) { try await task.value }
        #expect(FileManager.default.fileExists(atPath: ran.path) == started)
    }

    // MARK: - Errors

    /// The kinds of histq_core.h and of the ops that are still to come, with the texts of their fields.
    @Test("every error of an op on a repository becomes one of Swift's", arguments: [
        ("timeout", "{}", GitError.timeout),
        ("git_failed", #"{"class":"auth","exit_code":128,"signal":null,"stderr_tail":"no"}"#,
         GitError.auth(exit: 128, stderrTail: "no")),
        ("launch_failed", #"{"message":"gone"}"#, GitError.launchFailed("The program could not be run: gone.")),
        ("autostash_kept", #"{"hash":"abcd1234"}"#, GitError.autostashKept("abcd1234")),
        ("autostash_kept", #"{"hash":null}"#, GitError.autostashKept("")),
        ("invalid_name", #"{"what":"branch","value":"-x"}"#, GitOperationError.invalidBranchName("-x")),
        ("invalid_name", #"{"what":"tag","value":"-x"}"#, GitOperationError.invalidTagName("-x")),
        ("invalid_name", #"{"what":"remote","value":"-x"}"#, GitOperationError.invalidRemoteName("-x")),
        ("invalid_name", #"{"what":"refspec","value":"+a:b"}"#, GitOperationError.invalidRefspec("+a:b")),
        ("invalid_name", #"{"what":"remote_url","value":"-x"}"#, GitOperationError.invalidRemoteURL("-x")),
        ("invalid_name", #"{"what":"worktree_path","value":"a"}"#, GitOperationError.invalidWorktreePath("a")),
        ("invalid_name", #"{"what":"object_id","value":"xy"}"#, GitOperationError.invalidObjectID("xy")),
        ("invalid_name", #"{"what":"mainline","value":"3"}"#, GitOperationError.invalidMainline(3)),
        ("no_paths", "{}", GitOperationError.noPaths),
        ("unsupported", #"{"value":"that"}"#, GitOperationError.unsupported("that")),
        ("stash_not_found", #"{"hash":"abcd"}"#, GitOperationError.stashNotFound("abcd")),
        ("no_operation", "{}", GitOperationError.noOperationInProgress),
        ("not_a_worktree", #"{"path":"/w"}"#, GitOperationError.notAWorktree("/w")),
        ("main_worktree", #"{"path":"/w"}"#, GitOperationError.mainWorktree("/w")),
        ("current_worktree", #"{"path":"/w"}"#, GitOperationError.currentWorktree("/w")),
        ("worktree_inside", #"{"path":"/w"}"#, GitOperationError.worktreeInside("/w")),
        ("remote_group_loop", #"{"name":"all"}"#,
         GitOperationError.remoteGroupLoop("all")),
        ("repo_sets_network_config", #"{"keys":["http.proxy"]}"#,
         GitInvocation.BackgroundFetchError.repoSetsNetworkConfig(keys: ["http.proxy"])),
        ("credential_helper_not_utf8", "{}", GitInvocation.ReadSafetyError.credentialHelperNotUTF8),
        ("rebase_would_conflict", #"{"paths":["a"],"local_changes":true}"#,
         GitOperationError.rebaseWouldConflict(paths: ["a"], localChanges: true)),
        ("pull_would_conflict", #"{"branch":"b","paths":["a"]}"#,
         GitOperationError.pullWouldConflict(branch: "b", paths: ["a"])),
        ("pull_needs_checkout", #"{"branch":"b","reason":"why"}"#,
         GitOperationError.pullNeedsCheckout(branch: "b", reason: "why")),
        ("head_moved", #"{"expected":"abcd"}"#, GitOperationError.headMoved(expected: "abcd")),
        ("git_dir_on_share", #"{"path":"//s/g"}"#, GitOperationError.gitDirOnShare("//s/g")),
        ("unreadable_path", #"{"path":"a"}"#, GitOperationError.unreadablePath("a")),
        ("path_inside_link", #"{"path":"d/a"}"#, GitOperationError.pathInsideLink("d/a")),
        ("disk", #"{"path":"/f","error":"full"}"#, GitOperationError.disk(path: "/f", error: "full")),
        ("unsafe_path", #"{"path":"../a"}"#, UndoError.unsafePath("../a")),
        ("undo_failed", #"{"reason":"nothing_to_undo","path":null}"#, UndoError.nothingToUndo),
        ("undo_failed", #"{"reason":"nothing_to_redo","path":null}"#, UndoError.nothingToRedo),
        ("undo_failed", #"{"reason":"repository_changed","path":null}"#, UndoError.repositoryChanged),
        ("undo_failed", #"{"reason":"operation_in_progress","path":null}"#, UndoError.operationInProgress),
        ("undo_failed", #"{"reason":"objects_missing","path":null}"#, UndoError.objectsMissing),
        ("undo_failed", #"{"reason":"unsafe_path","path":"../a"}"#, UndoError.unsafePath("../a")),
        ("undo_failed", #"{"reason":"unreadable_journal","path":null}"#, UndoError.unreadableJournal),
        ("undo_failed", #"{"reason":"conflict_gone","path":null}"#, UndoError.conflictGone),
        ("token_withheld", #"{"reason":"repo_network_config","keys":["k"],"error":\#(auth)}"#,
         NetworkTokenWithheld(reason: .repoNetworkConfig(keys: ["k"]), error: .auth(exit: 128, stderrTail: "no"))),
        ("token_withheld", #"{"reason":"submodule_recursion","keys":["k"],"error":\#(auth)}"#,
         NetworkTokenWithheld(reason: .submoduleRecursion(keys: ["k"]), error: .auth(exit: 128, stderrTail: "no"))),
        ("token_withheld", #"{"reason":"remote_group","name":"all","error":\#(auth)}"#,
         NetworkTokenWithheld(reason: .remoteGroup(name: "all"), error: .auth(exit: 128, stderrTail: "no"))),
        ("token_withheld", #"{"reason":"no_account","host":"h","error":\#(auth)}"#,
         NetworkTokenWithheld(reason: .noAccount(host: "h"), error: .auth(exit: 128, stderrTail: "no"))),
        ("submodules_failed", #"{"failures":[{"path":"s","message":"m"}],"skipped":[{"path":"t","mode":"none"}]}"#,
         SubmoduleUpdateFailure(
            failures: [.init(path: "s", message: "m")], skipped: [SkippedSubmodule(path: "t", mode: "none")])),
        ("invalid_submodule", #"{"what":"url","value":"v"}"#, SubmoduleOperationError.invalidURL("v")),
        ("invalid_submodule", #"{"what":"path","value":"v"}"#, SubmoduleOperationError.invalidPath("v")),
        ("invalid_submodule", #"{"what":"name","value":"v"}"#, SubmoduleOperationError.invalidName("v")),
        ("invalid_submodule", #"{"what":"not_a_submodule","value":"v"}"#, SubmoduleOperationError.notASubmodule("v")),
        ("invalid_submodule", #"{"what":"not_own_repository","value":"v"}"#,
         SubmoduleOperationError.notItsOwnRepository("v")),
        ("pull_request_changed", "{}", PullRequestDiffError.changed),
        ("no_common_history", "{}", PullRequestDiffError.noCommonHistory),
        // Why the clone failed, not that git left something.
        ("clone_left", #"{"path":"/c","reason":"by_git","error":\#(auth)}"#, GitError.auth(exit: 128, stderrTail: "no")),
        ("clone_left", #"{"path":"/c","reason":"by_git","error":{"kind":"cancelled","fields":{}}}"#, CancellationError()),
        ("invalid_todo", #"{"reason":"invalid_object_id","value":"v"}"#, RebaseTodoError.invalidObjectID("v")),
        ("invalid_todo", #"{"reason":"not_a_commit","value":"v"}"#, RebaseTodoError.notACommit("v")),
        ("invalid_todo", #"{"reason":"not_ancestor_of_head","value":"v"}"#, RebaseTodoError.notAncestorOfHead("v")),
        ("invalid_todo", #"{"reason":"merge_commit","value":"v"}"#, RebaseTodoError.mergeCommit("v")),
        ("invalid_todo", #"{"reason":"non_contiguous_selection"}"#, RebaseTodoError.nonContiguousSelection),
        ("invalid_todo", #"{"reason":"selection_too_small"}"#, RebaseTodoError.selectionTooSmall),
        ("invalid_todo", #"{"reason":"nothing_to_fold_into","value":"v"}"#, RebaseTodoError.nothingToFoldInto("v")),
        ("invalid_todo", #"{"reason":"empty_message","value":"v"}"#, RebaseTodoError.emptyMessage("v")),
        ("invalid_todo", #"{"reason":"commits_changed"}"#, RebaseTodoError.commitsChanged),
        ("invalid_todo", #"{"reason":"unsafe_path","value":"v"}"#, RebaseTodoError.unsafePath("v")),
        ("invalid_todo", #"{"reason":"nothing_to_replay","value":"v"}"#, RebaseTodoError.nothingToReplay("v")),
        ("patch_too_large", #"{"limit":20971520}"#, PatchFile.InputError.tooLarge),
        ("not_text", "{}", PatchFile.InputError.notText),
        ("no_diff", "{}", PatchFile.InputError.noDiff),
        ("demo_refused", #"{"reason":"not_a_demo","path":"/d"}"#, DemoRepository.RemoveError.notADemo("/d")),
        ("demo_refused", #"{"reason":"wrong_parent","path":"/d"}"#, DemoRepository.RemoveError.wrongParent("/d")),
        ("demo_refused", #"{"reason":"protected_folder","path":"/d"}"#,
         DemoRepository.RemoveError.protectedFolder("/d")),
        ("demo_refused", #"{"reason":"link_on_path","path":"/d"}"#, DemoRepository.RemoveError.linkOnPath("/d")),
        // Those that have no error of their own, one without its path among them.
        ("ask_pass_missing", "{}", GitError.launchFailed("The program could not be run: ask_pass_missing.")),
        ("listing_malformed", "{}", GitError.other(exit: 0, stderrTail: "git wrote something unexpected.")),
        ("unsafe_path", "{}", GitError.launchFailed("The program could not be run: unsafe_path.")),
        ("new_kind", "{}", GitError.launchFailed("The program could not be run: new_kind.")),
    ] as [(String, String, any Error)])
    func operationErrors(kind: String, fields: String, expected: any Error) {
        let error = GitError.from(CoreFailure(kind: kind, json: Data(Self.failure(kind, fields).utf8)))
        #expect(type(of: error) == type(of: expected))
        // All these errors are values, which this shows whole.
        #expect(String(reflecting: error) == String(reflecting: expected))
    }

    @Test("the error of each remote of a fetch is one of Swift's too, also one inside another")
    func nestedErrors() throws {
        let withheld = Self.failure("token_withheld", #"{"reason":"no_account","host":"h","error":\#(Self.auth)}"#)
        let fields = #"{"failures":[{"remote":"a","error":{"kind":"timeout","fields":{}}},"#
            + #"{"remote":"b","error":\#(withheld)}],"tags":{"c":{"v1":"abcd"}}}"#
        let error = GitError.from(
            CoreFailure(kind: "remotes_failed", json: Data(Self.failure("remotes_failed", fields).utf8)))
        let failure = try #require(error as? RemoteFetchFailure)
        #expect(failure.failures.map(\.remote) == ["a", "b"])
        #expect(failure.failures.first?.error as? GitError == .timeout)
        #expect(failure.failures.last?.error as? NetworkTokenWithheld
            == NetworkTokenWithheld(reason: .noAccount(host: "h"), error: .auth(exit: 128, stderrTail: "no")))
        #expect(failure.tags == ["c": ["v1": "abcd"]])
    }

    private static let auth = failure(
        "git_failed", #"{"class":"auth","exit_code":128,"signal":null,"stderr_tail":"no"}"#)

    private static func failure(_ kind: String, _ fields: String) -> String {
        #"{"kind":"\#(kind)","fields":\#(fields)}"#
    }

    // MARK: - What goes to a remote

    @Test("a token goes into the credentials of a request and nowhere else in it, and nothing prints it")
    func tokenStaysInCredentials() throws {
        let credentials = NetworkTokenTests.credentials
        let ops = GitOperations(
            runner: GitRunner(executable: Fixtures.git), cwd: URL(filePath: "/"), profile: NetworkTokenTests.profile,
            base: ["PATH": "/usr/bin"], credentials: credentials)
        let network = ops.network(timeout: .seconds(20), isPush: true)
        var request = try #require(
            JSONSerialization.jsonObject(with: JSONEncoder().encode(network)) as? [String: Any])
        let sent = try #require(request.removeValue(forKey: "credentials") as? [[String: String]])
        // Compared first, so a failure never prints a token.
        let isWhole = sent.map { $0["token"] } == credentials.map(\.token)
        #expect(isWhole, "not all accounts are in the request, in their order")
        var dumped = ""
        dump(network, to: &dumped)
        let rest = String(decoding: try JSONSerialization.data(withJSONObject: request), as: UTF8.self)
        for (name, text) in [("the rest of the request", rest), ("a dump", dumped)] {
            let leaked = credentials.contains { text.contains($0.token) }
            #expect(!leaked, "\(name) has a token")
        }
        #expect(request["timeout_ms"] as? Int == 20_000)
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
        // Nor has the host of the hosting ops an answer to this one.
        let hosting = CoreHosting(session: .shared)
        let noAnswer = await #expect(throws: CoreFailure.self) { try await RustCore.run(read, hosting: hosting) }
        #expect(noAnswer?.kind == "no_host")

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
