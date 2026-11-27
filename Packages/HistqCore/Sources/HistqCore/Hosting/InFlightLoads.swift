// One running read per pull request and list, shared by every caller that asks while it runs, as GitLab's
// `threadLoads`: the reads of one detail load (the comments, the threads, the history) make one request (one paging),
// and nothing is kept once it finished.
import Foundation
import Synchronization

/// The running read of each pull request (its key: the pull request's percent-encoded URL path): a read still running
/// for the key is joined, else a new one starts, and it leaves when it finishes (only itself, never a newer read that
/// replaced it after a write), so a later detail load fetches again. `forget(after:)` drops the reads of a pull request
/// after a write under its path, so the re-read after an action is fresh. Held by a client's memo, shared by copies.
final class InFlightLoads<Value: Sendable>: Sendable {
    private let loads = Mutex<[String: (token: UUID, task: Task<Value, any Error>)]>([:])

    func shared(_ key: String, _ load: @escaping @Sendable () async throws -> Value) async throws -> Value {
        let token = UUID()
        let task = loads.withLock { loads -> Task<Value, any Error> in
            if let running = loads[key] { return running.task }
            let task = Task { [self] in
                defer { self.loads.withLock { if $0[key]?.token == token { $0[key] = nil } } }
                return try await load()
            }
            loads[key] = (token, task)
            return task
        }
        return try await task.value
    }

    /// Drops the read of every pull request whose path is `written`'s path or a parent of it.
    func forget(after written: URL) {
        let path = written.path(percentEncoded: true)
        loads.withLock { loads in
            loads = loads.filter { key, _ in path != key && !path.hasPrefix(key + "/") }
        }
    }

    /// Drops every running read, after a write whose path names no pull request (GitLab's applied suggestions).
    func forgetAll() {
        loads.withLock { $0 = [:] }
    }
}
