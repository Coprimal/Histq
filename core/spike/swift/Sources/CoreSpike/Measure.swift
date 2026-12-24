// What every experiment needs: the clock, the peak memory, the git of the app, and the hashes that compare both sides.
import CryptoKit
import Foundation
import HistqCore

struct HarnessError: Error, CustomStringConvertible {
    let description: String
    init(_ description: String) { self.description = description }
}

enum Side: String { case rust, native }

/// Counts, times, flags and hashes, as the JSON line shows them.
typealias Metrics = [String: any Sendable]

// MARK: - Clock and memory

/// Nanoseconds of a monotonic clock. Reading it costs a few dozen of them.
func now() -> UInt64 { clock_gettime_nsec_np(CLOCK_UPTIME_RAW) }

func ms(since start: UInt64) -> Double { Double(now() - start) / 1e6 }

/// The smallest value that 95% of `values` do not exceed.
func p95(_ values: [UInt64]) throws -> UInt64 {
    guard !values.isEmpty else { throw HarnessError("nothing was measured") }
    return values.sorted()[(values.count * 95 + 99) / 100 - 1]
}

/// The most memory this process ever used, as the system counts its footprint, in MiB.
func peakMB() throws -> Double {
    var usage = rusage_info_v4()
    let status = withUnsafeMutablePointer(to: &usage) {
        $0.withMemoryRebound(to: rusage_info_t?.self, capacity: 1) { proc_pid_rusage(getpid(), RUSAGE_INFO_V4, $0) }
    }
    guard status == 0 else { throw HarnessError("proc_pid_rusage failed: \(errno)") }
    return Double(usage.ri_lifetime_max_phys_footprint) / 1_048_576
}

/// The processor time of this process and of the children it has waited for (git), in ms: tells where a slow run went.
func cpuTimes() -> Metrics {
    func used(_ who: Int32) -> Double {
        var usage = rusage()
        getrusage(who, &usage)
        let seconds = usage.ru_utime.tv_sec + usage.ru_stime.tv_sec
        return Double(seconds) * 1000 + Double(usage.ru_utime.tv_usec + usage.ru_stime.tv_usec) / 1000
    }
    return ["own_cpu_ms": used(RUSAGE_SELF), "git_cpu_ms": used(RUSAGE_CHILDREN)]
}

/// When this process started, Unix time in ms.
func processStart() throws -> Int {
    guard let info = processInfo(getpid()) else { throw HarnessError("no process info") }
    return Int(info.pbi_start_tvsec) * 1000 + Int(info.pbi_start_tvusec) / 1000
}

/// Nil when there is no such process. A zombie still counts as one.
func processInfo(_ pid: pid_t) -> proc_bsdinfo? {
    var info = proc_bsdinfo()
    let size = Int32(MemoryLayout<proc_bsdinfo>.size)
    // 1: look among the zombies too.
    return proc_pidinfo(pid, PROC_PIDTBSDINFO, 1, &info, size) == size ? info : nil
}

/// Polls `condition` for up to `seconds`, without blocking a thread. Whether it became true.
func wait(_ seconds: Double, for condition: () -> Bool) async -> Bool {
    let end = now() + UInt64(seconds * 1e9)
    while !condition() {
        if now() > end { return false }
        try? await Task.sleep(for: .milliseconds(1))
    }
    return true
}

// MARK: - Git

/// The git the app would use, with the environment of its reads (`RepoSession.Backend.readEnvironment`).
struct Git: Sendable {
    let executable: URL
    let runner: GitRunner
    let cwd: URL
    let environment: [String: String]

    init(repo: String) async throws {
        executable = try await GitExecutable.resolve().url
        runner = GitRunner(executable: executable)
        cwd = URL(filePath: repo, directoryHint: .isDirectory).absoluteURL
        environment = try await GitInvocation.readEnvironment(
            profile: nil, base: GitInvocation.baseEnvironment(), runner: runner, cwd: cwd)
    }

    /// Reads the repository's packs once, so that git finds them in the file cache. Otherwise the first of several runs
    /// pays 600 to 800 ms for the disk, and run-gate.sh always starts with the rust side.
    func warmUp() throws {
        for folder in ["pack", "info"] {
            let folder = cwd.appending(path: ".git/objects/\(folder)")
            for file in try FileManager.default.contentsOfDirectory(at: folder, includingPropertiesForKeys: nil) {
                let descriptor = open(file.path, O_RDONLY)
                guard descriptor >= 0 else { throw HarnessError("cannot read \(file.path)") }
                defer { close(descriptor) }
                // One buffer, freed at once: it must not show in the peak.
                withUnsafeTemporaryAllocation(byteCount: 1 << 18, alignment: 8) { buffer in
                    while read(descriptor, buffer.baseAddress, buffer.count) > 0 {}
                }
            }
        }
    }

    func command(_ args: [String]) -> GitCommand {
        GitCommand(program: executable.path, args: args, cwd: cwd.path, env: environment)
    }
}

/// GIT of histq_core.h.
struct GitCommand: Encodable, Sendable {
    var program: String
    var args: [String]
    var cwd: String
    var env: [String: String]
    var stopMode = "interrupt"

    enum CodingKeys: String, CodingKey {
        case program, args, cwd, env
        case stopMode = "stop_mode"
    }
}

// MARK: - Proofs

/// SHA-256 over fields that cannot run into each other: a text has its length in front.
struct Proof {
    private var sha = SHA256()
    private var buffer: [UInt8] = []

    mutating func add(_ number: Int) {
        withUnsafeBytes(of: Int64(number).littleEndian) { buffer.append(contentsOf: $0) }
    }

    mutating func add(_ text: String) {
        add(text.utf8.count)
        buffer.append(contentsOf: text.utf8)
        if buffer.count > 1 << 16 { flush() }
    }

    private mutating func flush() {
        sha.update(data: buffer)
        buffer.removeAll(keepingCapacity: true)
    }

    /// Call it once, at the end.
    mutating func hex() -> String {
        flush()
        return sha.finalize().map { String(format: "%02x", $0) }.joined()
    }
}

/// A graph row of either side.
protocol LaidOutRow: Sendable {
    var node: GraphRow.Node { get }
    var lane: Int { get }
    var width: Int { get }
    var color: Int { get }
    var top: [GraphSegment] { get }
    var bottom: [GraphSegment] { get }
}

extension GraphRow: LaidOutRow {}

extension Proof {
    /// What the protocol lists for `rows_hash`.
    mutating func add(_ commit: Commit, _ row: some LaidOutRow) {
        add(commit.hash)
        add(commit.parents.count)
        for parent in commit.parents { add(parent) }
        add(commit.authorName)
        add(commit.authorEmail)
        add(Int(commit.authorDate.timeIntervalSince1970))
        add(Int(commit.committerDate.timeIntervalSince1970))
        add(commit.subject)
        for number in [row.lane, row.width, row.color] { add(number) }
        for half in [row.top, row.bottom] {
            add(half.count)
            for segment in half {
                let shape = switch segment.shape {
                case .straight: 0
                case .bendIn: 1
                case .bendOut: 2
                }
                for number in [shape, segment.from, segment.to, segment.color, segment.isDashed ? 1 : 0] { add(number) }
                add(Int(segment.owner))
            }
        }
    }

    /// Every field.
    mutating func add(_ commit: Commit) {
        let texts = [
            commit.hash, commit.authorName, commit.authorEmail, commit.committerName, commit.committerEmail,
            commit.subject, commit.body,
        ]
        for text in texts { add(text) }
        add(commit.parents.count)
        for parent in commit.parents { add(parent) }
        add(Int(commit.authorDate.timeIntervalSince1970))
        add(Int(commit.committerDate.timeIntervalSince1970))
    }

    static func rows(_ commits: [Commit], _ rows: [some LaidOutRow]) throws -> String {
        guard commits.count == rows.count else { throw HarnessError("\(commits.count) commits, \(rows.count) rows") }
        var proof = Proof()
        for (commit, row) in zip(commits, rows) { proof.add(commit, row) }
        return proof.hex()
    }

    static func commits(_ commits: [Commit]) -> String {
        var proof = Proof()
        for commit in commits { proof.add(commit) }
        return proof.hex()
    }
}
