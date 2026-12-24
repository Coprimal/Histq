// `--self-test`: the plumbing and every experiment on small inputs, without a fixture and without the network.
import Foundation
import HistqCore
import Synchronization

private func check(_ isTrue: Bool, _ what: String) throws {
    guard isTrue else { throw HarnessError("self-test failed: \(what)") }
    print("ok  \(what)")
}

/// `inOneProcess` measures both peaks in this process, which must fail: it shows that the check of the pids works.
func selfTest(inOneProcess: Bool) async throws {
    let folder = FileManager.default.temporaryDirectory.appending(path: "histq-spike-test-\(getpid())")
    try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    defer { try? FileManager.default.removeItem(at: folder) }
    let repo = folder.appending(path: "repo").path
    try await makeRepo(repo)

    try await checkPeaks(repo, inOneProcess: inOneProcess)
    try checkLibrary()
    try await checkGit(repo)
    try await checkLog(repo)
    try checkSyntax(folder)
    try await checkNetwork()
    try await checkCancel()
    let echo = try s11(count: 100, size: 200)
    try check(echo["calls"] as? Int == 100 && echo["message_bytes"] as? Int == 200, "S11: 100 echo calls of 200 bytes")

    _ = await wait(5) { Ledger.alive == 0 }
    try check(Ledger.alive == 0, "nothing of the core is left")
    print("self-test passed")
}

// MARK: - Peaks

private func checkPeaks(_ repo: String, inOneProcess: Bool) async throws {
    var answers: [[String: Any]] = []
    for side in [Side.rust, .native] {
        let line = inOneProcess
            ? try report("S2", side, "50k", await s2(side, repo: repo))
            : try runSelf(["run", "S2", "--side", side.rawValue, "--mode", "50k", "--repo", repo])
        guard let answer = try JSONSerialization.jsonObject(with: line) as? [String: Any] else {
            throw HarnessError("self-test failed: no JSON object")
        }
        answers.append(answer)
    }
    let metrics = answers.compactMap { $0["metrics"] as? [String: Any] }
    let hashes = metrics.compactMap { $0["rows_hash"] as? String }
    try check(metrics.allSatisfy { $0["rows"] as? Int == commitCount }, "S2: \(commitCount) rows on both sides")
    try check(hashes.count == 2 && hashes[0] == hashes[1], "S2: the same rows on both sides")
    try check(metrics.allSatisfy { $0["peak_mb"] as? Double ?? 0 > 1 }, "S3: both sides have a peak")
    let pids = answers.compactMap { $0["pid"] as? Int }
    try check(pids.count == 2 && pids[0] != pids[1], "S3: the peaks come from two processes, pids \(pids)")
}

/// The last line another process of this program prints.
private func runSelf(_ arguments: [String]) throws -> Data {
    guard let program = Bundle.main.executableURL else { throw HarnessError("self-test failed: no program") }
    let process = Process()
    let pipe = Pipe()
    process.executableURL = program
    process.arguments = arguments
    process.standardOutput = pipe
    try process.run()
    let output = try pipe.fileHandleForReading.readToEnd() ?? Data()
    process.waitUntilExit()
    guard process.terminationStatus == 0, let line = output.split(separator: UInt8(ascii: "\n")).last else {
        throw HarnessError("self-test failed: \(arguments) exited with \(process.terminationStatus)")
    }
    return line
}

// MARK: - Bridge

private func checkLibrary() throws {
    let info = URL(filePath: #filePath).deletingLastPathComponent()
        .appending(path: "../../../../out/spike/apple/build-info.txt").standardized
    let built = try String(contentsOf: info, encoding: .utf8).split(separator: "\n").first { $0.hasPrefix("hash=") }
    let linked = try Core.buildHash()
    try check(built.map { $0.dropFirst(5) == linked } == true, "the newest library is linked, \(linked)")

    let text = "Xin chào 👋\n\"quoted\""
    let bytes = Data((0...255).map(UInt8.init))
    let reply = try Core.call(CoreMessage("echo", Echo(text: text), bytes: bytes)) {
        (try $0.decode(Echo.self).text, Data($0.bytes))
    }
    try check(reply.0 == text && reply.1 == bytes, "echo with text and bytes")
    var kind = ""
    do {
        try Core.call(CoreMessage("no.such.call", 1)) { _ in }
    } catch let error as CoreFailure {
        kind = error.kind
    }
    try check(kind == "invalid_message", "an unknown call fails")
    try check(MemoryLayout<Row>.size == MemoryLayout<GraphRow>.size, "Row is as large as GraphRow")
}

private func checkGit(_ repo: String) async throws {
    let git = try await Git(repo: repo)
    let head = try await Core.run(CoreMessage("git.run", git.command(["rev-parse", "HEAD"])))
    let native = try await git.runner.run(["rev-parse", "HEAD"], cwd: git.cwd, env: git.environment)
    try check(head.bytes == native.stdout && head.bytes.count == 41, "git.run gives git's output")
    var kind = ""
    do {
        _ = try await Core.run(CoreMessage("git.run", git.command(["rev-parse", "--verify", "nothing"])))
    } catch let error as CoreFailure {
        kind = error.kind
    }
    try check(kind == "git_failed", "a failed git is an error")

    // Cancelled at every stage of the start, also before the op has an id.
    let request = try CoreMessage("git.run", git.command(["log", "--all"]))
    var others = 0
    for round in 0..<200 {
        let task = Task { try await Core.run(request) }
        if round % 4 > 0 { try await Task.sleep(for: .microseconds(round * 20)) }
        task.cancel()
        if case .failure(let error) = await task.result, !(error is CancellationError) { others += 1 }
    }
    try check(others == 0, "200 cancels around the start of an op: no other error, no hang")

    // A consumer that leaves the loop, and with it lets go of the stream.
    let stopped = Ledger.cancelledOps.load(ordering: .relaxed)
    let endless = try CoreMessage("git.stream", git.command(["-c", "alias.endless=!/usr/bin/yes", "endless"]))
    for try await _ in Core.stream(endless, of: Int.self, onItem: { $1.yield($0.bytes.count) }) { break }
    let hasStopped = await wait(5) { Ledger.cancelledOps.load(ordering: .relaxed) > stopped }
    try check(hasStopped, "leaving a stream's loop cancels its op")
}

// MARK: - Experiments

private func checkLog(_ repo: String) async throws {
    func same(_ name: String, _ keys: [String], _ run: (Side) async throws -> Metrics) async throws {
        let rust = try await run(.rust), native = try await run(.native)
        for key in keys {
            let values = [rust, native].map { $0[key] as? String }
            try check(values[0] != nil && values[0] == values[1], "\(name): the same \(key) on both sides")
        }
    }
    try await same("S9", ["rows_hash", "commits_hash"]) { try await s9($0, repo: repo) }
    try await same("S10", ["result_hash"]) { try await s10($0, repo: repo) }

    let finished = try await s4(mode: "finished", repo: repo, count: 500, size: 60)
    try check(finished["reads"] as? Int == 500 && finished["window_rows"] as? Int == 60, "S4: 500 windows of 60 rows")
    // So small a log can be complete before the first read.
    let streaming = try await s4(mode: "streaming", repo: repo, count: 500, size: 60)
    try check(streaming["first_page_changes"] as? Int == 0 && streaming["first_page_rows"] as? Int == 500,
              "S4: the first page never changes")

    let versions = Mutex<[LogVersion]>([])
    let events = try storeLog(await Git(repo: repo)) { version in versions.withLock { $0.append(version) } }
    for try await _ in events {}
    let held = Ledger.handles.load(ordering: .relaxed)
    versions.withLock { $0 = [] }
    _ = await wait(5) { Ledger.handles.load(ordering: .relaxed) == 0 }
    try check(held == 2 && Ledger.handles.load(ordering: .relaxed) == 0, "the leak check sees a handle that is held")
}

private func checkSyntax(_ folder: URL) throws {
    let file = folder.appending(path: "Test.swift")
    let source = #"""
        /* open /* nested
        still */ one deep
        */ import Foundation // done
        let text = """
            multi "line" \(1 + 2) chào 👋
            """ + "end"
        @MainActor struct Greeter<T: Sendable> { var x = 0xFF_u8, y = 1.5e3 }
        #if DEBUG

        """#
    let mixed = String(repeating: source, count: 3).replacing("\n", with: "\r\n", maxReplacements: 4)
    try Data(mixed.utf8).write(to: file)
    let hashes = try [Side.rust, .native].map { try s8($0, file: file.path)["result_hash"] as? String }
    try check(hashes[0] != nil && hashes[0] == hashes[1], "S8: the same tokens and states on both sides")
}

private func checkNetwork() async throws {
    for mode in ["pulls", "stream-cancel"] {
        let rust = try await s7(.rust, mode: mode, count: 1), native = try await s7(.native, mode: mode, count: 1)
        for key in ["result_hash", "requests_hash"] {
            let values = [rust, native].map { $0[key] as? String }
            try check(values[0] != nil && values[0] == values[1], "S7 \(mode): the same \(key) on both sides")
        }
        let requests = mode == "pulls" ? 3 : 1
        try check([rust, native].allSatisfy { $0["requests"] as? Int == requests }, "S7 \(mode): \(requests) requests")
        try check(rust["leaked"] as? Int == 0, "S7 \(mode): nothing left")
        guard mode == "stream-cancel" else { continue }
        for key in ["native_cancel", "stream_stopped"] {
            try check([rust, native].allSatisfy { $0[key] as? Bool == true }, "S7 \(mode): \(key) on both sides")
        }
    }
    let tokens = try await s7(.rust, mode: "tokens", count: 100)
    try check(tokens["token_callbacks"] as? Int == 100 && tokens["leaked"] as? Int == 0, "S7 tokens: 100 callbacks")
}

private func checkCancel() async throws {
    for (mode, count) in [("interrupt", 5), ("interrupt-ignored", 2), ("kill_tree", 5)] {
        let metrics = try await s5(mode: mode, count: count)
        let isClean = ["hangs", "wrong_errors", "left"].allSatisfy { metrics[$0] as? Int == 0 }
        let children = mode == "kill_tree" ? 0 : count
        try check(metrics["rounds"] as? Int == count && isClean && metrics["children_alive"] as? Int == children,
                  "S5 \(mode): \(count) cancels, \(children) background children live on")
    }
}

// MARK: - A small repository

private let commitCount = 1300

/// Five lines of history with merges, equal dates, long and short names in several scripts, and awkward messages.
private func makeRepo(_ path: String) async throws {
    let runner = GitRunner(executable: try await GitExecutable.resolve().url)
    let environment = [
        "PATH": GitExecutable.fixedPath, "HOME": path, "LC_ALL": "C", "GIT_CONFIG_NOSYSTEM": "1",
        "GIT_CONFIG_GLOBAL": "/dev/null",
    ]
    var input = ""
    var tips = [Int?](repeating: nil, count: 5)
    let names = ["Ann", "Nguyễn Văn A", "A name of more than fifteen bytes", "山田太郎"]
    for mark in 1...commitCount {
        let line = mark * mark % 5
        let time = 1_700_000_000 + mark / 3 * 60
        let message = switch mark % 6 {
        case 0: "Subject \(mark)\n\nA body\nof two lines\n\n"
        case 1: "Tab\t and \u{1F} separator 👋"
        case 2: ""
        default: "Commit \(mark)"
        }
        input += "commit refs/heads/line\(line)\nmark :\(mark)\n"
        input += "author \(names[mark % 4]) <a\(mark % 3)@example.com> \(time - 30) +0100\n"
        input += "committer Committer \(mark % 2) of this repository <c@example.com> \(time) +0000\n"
        input += "data \(message.utf8.count)\n\(message)\n"
        if let tip = tips[line] {
            input += "from :\(tip)\n"
            for (every, distance) in [(7, 1), (70, 3)] where mark % every == 0 {
                if let other = tips[(line + distance) % 5] { input += "merge :\(other)\n" }
            }
        }
        input += "\n"
        tips[line] = mark
    }
    let parent = URL(filePath: path).deletingLastPathComponent()
    _ = try await runner.run(["init", "-q", "-b", "line1", path], cwd: parent, env: environment)
    _ = try await runner.run(
        ["fast-import", "--quiet"], cwd: URL(filePath: path), env: environment, stdin: Data(input.utf8))
}
