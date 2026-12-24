// S5: cancels a git that has a background child, with real processes.
import Foundation
import HistqCore
import Synchronization

func s5(mode: String, count: Int) async throws -> Metrics {
    let folder = FileManager.default.temporaryDirectory.appending(path: "histq-spike-\(getpid())")
    try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
    defer { try? FileManager.default.removeItem(at: folder) }
    let command = try await stoppable(mode, git: Git(repo: folder.path))

    let started = Atomic(0)
    let hangs = Atomic(0)
    // An ignored SIGINT costs 3 s a round.
    let workers = mode == "interrupt-ignored" ? 50 : 1
    let rounds = try await withThrowingTaskGroup(of: [Round].self) { group in
        for _ in 0..<workers {
            group.addTask {
                var rounds: [Round] = []
                while hangs.load(ordering: .relaxed) == 0,
                      started.add(1, ordering: .relaxed).oldValue < count
                {
                    let round = try await cancelRound(command, mode: mode)
                    if round.isHang { hangs.add(1, ordering: .relaxed) }
                    rounds.append(round)
                }
                return rounds
            }
        }
        return try await group.reduce(into: []) { $0 += $1 }
    }
    return [
        "rounds": rounds.count, "hangs": rounds.count(where: \.isHang),
        "wrong_errors": rounds.count { !$0.isNativeError }, "left": rounds.count(where: \.isLeft),
        "max_ms": rounds.map(\.ms).max() ?? 0, "min_ms": rounds.map(\.ms).min() ?? 0,
        // The background children that lived on: all of them, except with kill_tree.
        "children_alive": rounds.count(where: \.childLivesOn),
    ]
}

/// A command that says its own pid ("git 123") and that of its background child ("child 124") and then waits. The
/// child holds git's pipes open, as an ssh master does, and would end on a SIGINT. Both end by themselves after 4 min.
private func stoppable(_ mode: String, git: Git) throws -> GitCommand {
    let child = #"/usr/bin/perl -e '$SIG{INT} = "DEFAULT"; $| = 1; print "child $$\n"; exec "/bin/sleep", "240"' &"#
    var command: GitCommand
    switch mode {
    case "interrupt", "kill_tree":
        command = git.command(["-c", "alias.wait=!\(child) echo git $PPID; exec /bin/sleep 240", "wait"])
        command.stopMode = mode
    case "interrupt-ignored":
        // Git itself does not ignore it, so a shell stands in.
        command = git.command(["-c", "trap '' INT; \(child) echo git $$; exec /bin/sleep 240"])
        command.program = "/bin/sh"
    default: throw HarnessError("unknown mode \(mode)")
    }
    return command
}

private struct Round: Sendable {
    var isHang = false
    var isNativeError = false
    var isLeft = false
    var childLivesOn = false
    /// From the cancel until the error is there and the processes are gone.
    var ms = 0.0
}

/// A process, by its pid and start time, because a pid is used again.
private struct RunningProcess: Sendable {
    let pid: pid_t
    let parent: UInt32
    private let start: (UInt64, UInt64)

    init?(_ pid: pid_t) {
        guard let info = processInfo(pid) else { return nil }
        self.pid = pid
        parent = info.pbi_ppid
        start = (info.pbi_start_tvsec, info.pbi_start_tvusec)
    }

    /// `asZombie`: also when it has ended and only waits for its parent. Ours must not: the core has to fetch its exit.
    func isThere(asZombie: Bool) -> Bool {
        guard let info = processInfo(pid), (info.pbi_start_tvsec, info.pbi_start_tvusec) == start else { return false }
        return asZombie || info.pbi_status != UInt32(SZOMB)
    }

    func kill() {
        if isThere(asZombie: false) { Darwin.kill(pid, SIGKILL) }
    }
}

private func cancelRound(_ command: GitCommand, mode: String) async throws -> Round {
    struct Item: Decodable { let stdout: [Int]? }
    let output = Mutex(Data())
    let result = Mutex<Result<Void, any Error>?>(nil)
    let request = try CoreMessage("git.stream", command)
    let task = Task {
        do {
            _ = try await Core.run(request) { view in
                guard try view.decode(Item.self).stdout != nil else { return }
                output.withLock { $0.append(contentsOf: view.bytes) }
            }
            result.withLock { $0 = .success(()) }
        } catch {
            result.withLock { $0 = .failure(error) }
        }
    }
    let hasEnded: () -> Bool = { result.withLock { $0 != nil } }
    /// The pid a process printed under its name, once the line is whole.
    func printed(_ name: String) -> pid_t? {
        let text = String(decoding: output.withLock { $0 }, as: UTF8.self)
        let lines = text.split(separator: "\n", omittingEmptySubsequences: false)
        return lines.dropLast().first { $0.hasPrefix(name + " ") }.flatMap { pid_t($0.dropFirst(name.count + 1)) }
    }
    _ = await wait(30) { hasEnded() || printed("git") != nil && printed("child") != nil }
    let git = printed("git").flatMap(RunningProcess.init), child = printed("child").flatMap(RunningProcess.init)
    defer {
        child?.kill()
        git?.kill()
    }
    guard !hasEnded(), let git, let child, git.parent == UInt32(getpid()) else {
        task.cancel()
        throw HarnessError("git and its child did not both run: \(result.withLock { "\($0 as Any)" })")
    }

    var round = Round()
    let start = now()
    task.cancel()
    round.isHang = !(await wait(30, for: hasEnded))
    if case .failure(is CancellationError) = result.withLock({ $0 }) { round.isNativeError = true }
    round.isLeft = !(await wait(5) {
        !git.isThere(asZombie: true) && (mode != "kill_tree" || !child.isThere(asZombie: false))
    })
    round.ms = ms(since: start)
    round.childLivesOn = child.isThere(asZombie: false)
    return round
}
