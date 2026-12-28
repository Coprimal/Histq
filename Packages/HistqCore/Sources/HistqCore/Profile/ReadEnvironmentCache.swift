// Remembers the filter and diff driver names `GitInvocation.readEnvironment` lists in a folder, so a repeated read
// there runs no `git config` process. Those names are a security guard (a read must never run a filter or textconv the
// repo configures), so every doubt is a miss. The core decides that: see histq_core.h ("read_env.drivers").
import Foundation

/// The driver names of recent read environments, one entry per folder, git and listing environment. Safe to share
/// between tasks; pass it to `GitInvocation.readEnvironment(profile:base:runner:cwd:cache:)`.
public final class ReadEnvironmentCache: Sendable {
    private let handle: CoreHandle

    public init() {
        struct Reply: Decodable { let cache: UInt64 }
        handle = RustCore.must {
            try RustCore.call(CoreMessage("read_env.cache", [String: String]())) {
                try CoreHandle($0.decode(Reply.self).cache)
            }
        }
    }

    /// The filter and diff driver names git lists in `cwd` with `env`. Throws as
    /// `GitInvocation.drivers(runner:cwd:env:)` does.
    func drivers(runner: GitRunner, cwd: URL, env: [String: String]) async throws
        -> (filters: [String], diffs: [String])
    {
        try await GitInvocation.drivers(cache: handle, runner: runner, cwd: cwd, env: env)
    }
}
