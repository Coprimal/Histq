// The commits of a caller's log as the Rust core takes them: by position (HISTORY of histq_core.h) for the questions
// about a whole log, by hash (COMMIT_IDS) for the graph and the tips.
import Foundation

/// `HISTORY`: the parents of every commit as positions in the log.
struct PackedHistory {
    private(set) var numbers: [Int32]
    private let count: Int

    /// `index` is each hash's position in `commits`; a wrong one counts as a commit outside the log. The commits before
    /// `first` get no parents, for a question that does not reach them. `check` runs every 65,536 commits.
    init(_ commits: [Commit], index: [String: Int], from first: Int = 0, check: () throws -> Void) rethrows {
        count = commits.count
        // The number of commits, where each one's parents start and where the last one's end, then the parents.
        numbers = []
        numbers.reserveCapacity(2 + count * 2 + count / 4)
        numbers.append(Int32(count))
        numbers.append(contentsOf: repeatElement(0, count: count + 1))
        // By position: a loop over the commits themselves copies each one.
        for position in commits.indices {
            if position & 0xFFFF == 0 { try check() }
            if position >= first {
                for parent in commits[position].parents { add(index[parent]) }
            }
            numbers[position + 2] = Int32(numbers.count - count - 2)
        }
    }

    /// Adds a commit of the question that follows the history; nil for one outside the log.
    mutating func add(_ position: Int?) {
        numbers.append(position.map { (0..<count).contains($0) ? Int32($0) : -1 } ?? -1)
    }

    /// Sends it with a request that no log can make fail.
    func ask<R>(_ name: String, _ value: some Encodable = [String: String](), _ read: (CoreView) throws -> R) -> R {
        RustCore.must {
            let request = try CoreMessage(name, value).json
            return try numbers.withUnsafeBytes { try RustCore.call(request, $0, read) }
        }
    }
}

/// Hashes as `ID`s. The tests have commits named "h3", so an id is any text.
struct PackedIDs {
    private(set) var bytes: [UInt8] = []

    mutating func add(_ number: Int) {
        withUnsafeBytes(of: UInt32(number)) { bytes.append(contentsOf: $0) }
    }

    mutating func add(_ id: String) {
        add(id.utf8.count)
        bytes.append(contentsOf: id.utf8)
    }

    /// `COMMIT_IDS`.
    mutating func add(_ commits: some Sequence<Commit>) {
        for commit in commits {
            add(commit.parents.count)
            add(commit.hash)
            for parent in commit.parents { add(parent) }
        }
    }

    /// Keeps the memory for the next page.
    mutating func removeAll() {
        bytes.removeAll(keepingCapacity: true)
    }
}
