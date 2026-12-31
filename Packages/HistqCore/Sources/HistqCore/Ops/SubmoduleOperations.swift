// Submodule writes: update, auto-update after a write, sync, add, remove, set URL and set branch. The Rust core
// (core/histq-core/src/ops/submodules.rs) runs the gits, one level of submodules at a time, and has the rules: which
// names, paths and URLs of `.gitmodules` git may see, and that a token is in the fetch or the clone of a submodule and
// in nothing after it. This sends the requests and makes the values. Nothing is journaled: the undo journal skips
// gitlinks.
import Foundation

public enum SubmoduleOperationError: Error, Equatable, Sendable {
    /// Not an `https://`, `ssh://`, scp-like (`user@host:path`) or `./` `../` relative URL, or one git could run as a
    /// command or a local path.
    case invalidURL(String)
    /// Empty, absolute, with a `.`, `..` or `.git` component, a leading `-` or a control character.
    case invalidPath(String)
    /// A submodule name with a `..` component or absolute, or whose `modules/<name>` folder resolves outside the git
    /// folder's `modules/`.
    case invalidName(String)
    /// `.gitmodules` has no (or more than one) submodule at this path.
    case notASubmodule(String)
    /// The `.git` in the folder at this path, or its `modules/<name>` folder, is no repository of its own, so git would
    /// work in the one around it; or a link leads out of the worktree there.
    case notItsOwnRepository(String)
}

/// A submodule `updateSubmodules` left alone because its configured `update` mode is not `checkout`.
public struct SkippedSubmodule: Sendable, Equatable, Decodable {
    /// From the top of the repository (a nested one starts with its parents' paths).
    public let path: String
    /// `rebase`, `merge`, `none` or `!command`.
    public let mode: String

    public init(path: String, mode: String) {
        self.path = path
        self.mode = mode
    }
}

/// Some submodules failed to update; the others were updated.
public struct SubmoduleUpdateFailure: Error, Sendable, Equatable {
    public struct Failure: Sendable, Equatable, Decodable {
        public let path: String
        /// git's message.
        public let message: String

        public init(path: String, message: String) {
            self.path = path
            self.message = message
        }
    }

    public let failures: [Failure]
    /// The submodules skipped for their update mode (as `updateSubmodules` returns them on success).
    public let skipped: [SkippedSubmodule]

    public init(failures: [Failure], skipped: [SkippedSubmodule]) {
        self.failures = failures
        self.skipped = skipped
    }
}

/// What `autoUpdateSubmodules` did after a write that moved gitlinks. Paths are from the top of the repository.
public struct SubmoduleAutoUpdate: Sendable, Equatable, Decodable {
    public enum Reason: Sendable, Equatable {
        /// The write added the gitlink: there was no commit to have sat at.
        case notRecordedBefore
        /// The configured `update` mode is not `checkout` (`rebase`, `merge`, `none`, `!command`).
        case updateMode(String)
        /// The checkout was not on the commit recorded before the write.
        case moved
        /// The checkout is on this branch, not detached.
        case onBranch(String)
        /// The checkout has changes (untracked files included).
        case dirty
    }

    public struct Skipped: Sendable, Equatable, Decodable {
        public let path: String
        public let reason: Reason

        public init(path: String, reason: Reason) {
            self.path = path
            self.reason = reason
        }

        private enum Key: CodingKey { case path, reason, mode, branch }

        /// The SKIPPED of histq_core.h.
        public init(from decoder: any Decoder) throws {
            let fields = try decoder.container(keyedBy: Key.self)
            path = try fields.decode(String.self, forKey: .path)
            reason = switch try fields.decode(String.self, forKey: .reason) {
            case "not_recorded_before": .notRecordedBefore
            case "update_mode": .updateMode(try fields.decode(String.self, forKey: .mode))
            case "moved": .moved
            case "on_branch": .onBranch(try fields.decode(String.self, forKey: .branch))
            case "dirty": .dirty
            default:
                throw DecodingError.dataCorruptedError(forKey: .reason, in: fields, debugDescription: "unknown reason")
            }
        }
    }

    public var updated: [String]
    public var skipped: [Skipped]
    /// An empty path: the repository's own submodules could not be read.
    public var failed: [SubmoduleUpdateFailure.Failure]

    public init(updated: [String] = [], skipped: [Skipped] = [], failed: [SubmoduleUpdateFailure.Failure] = []) {
        self.updated = updated
        self.skipped = skipped
        self.failed = failed
    }
}

extension GitOperations {
    // MARK: - Submodules

    /// After a write that moved this repo's pointers: updates each submodule whose gitlink in the index changed from
    /// `before` (the gitlinks of HEAD before the write, by path) only when it is checked out, detached, clean and still
    /// on its `before` commit, with mode `checkout`; then the same, one level down, inside each updated one. A
    /// submodule already on its new commit, not initialized or not checked out is left out (never initialized or
    /// cloned); the others are skipped with a reason. `base` builds the read environment of each submodule when there
    /// is no credential, whose own base does it otherwise. Without `.gitmodules` it runs no git. Throws only
    /// `CancellationError`.
    public func autoUpdateSubmodules(before: [String: String], base: [String: String]) async throws
        -> SubmoduleAutoUpdate
    {
        let ops = GitOperations(
            runner: runner, cwd: cwd, env: env, networkEnv: networkEnv,
            credential: credential ?? NetworkCredential(profile: nil, base: base, credentials: []),
            networkTimeout: networkTimeout)
        do {
            return try await ops.change("submodule.auto_update", ops.onRemote(["before": before])).decode()
        } catch let error as CancellationError {
            throw error
        } catch {
            let tail = (error as? GitError)?.stderrTail ?? ""
            let message = tail.isEmpty ? String(describing: error) : tail
            return SubmoduleAutoUpdate(failed: [.init(path: "", message: message)])
        }
    }

    /// Updates the submodules at `paths` (empty = every submodule of the repo) to the commit the index records:
    /// `initialize` runs `git submodule init` first, `recursive` then does the same for every submodule of each
    /// updated one, level by level. Returns the submodules skipped for their update mode; throws
    /// `SubmoduleUpdateFailure` when some failed (the others are still updated).
    @discardableResult
    public func updateSubmodules(_ paths: [String], initialize: Bool, recursive: Bool) async throws
        -> [SkippedSubmodule]
    {
        let report = try await lane { ops in
            try await ops.updateLevel(paths, initialize: initialize, recursive: recursive, prefix: "")
        }
        guard report.failures.isEmpty else { throw report }
        return report.skipped
    }

    /// The submodule step of a clone: initializes and clones every submodule of the new repo at `folder`, level by
    /// level (`updateSubmodules([], initialize: true, recursive: true)`), as `profile` with `credentials` only where
    /// the gate lets each one have them. `progress` gets one line when it starts. Without `.gitmodules` it runs no git.
    /// Returns and throws as `updateSubmodules`.
    @discardableResult
    public static func cloneSubmodules(
        in folder: URL, runner: GitRunner, profile: Profile?, base: [String: String], credentials: [GitCredential],
        progress: @escaping @Sendable (String) -> Void
    ) async throws -> [SkippedSubmodule] {
        // As the core looks for it, so that no progress shows when there is nothing to clone.
        let file = folder.appending(path: ".gitmodules").path
        guard (try? FileManager.default.attributesOfItem(atPath: file)[.type] as? FileAttributeType) == .typeRegular
        else { return [] }
        progress("Cloning submodules…")
        let ops = GitOperations(runner: runner, cwd: folder, profile: profile, base: base, credentials: credentials)
        return try await ops.updateSubmodules([], initialize: true, recursive: true)
    }

    /// `git submodule sync` of `paths` (empty = every submodule), then of those in them, level by level: the URLs of
    /// `.gitmodules` copied into the repo's config and each submodule's remote. Each level is checked before git copies
    /// anything there, so a refusal leaves only the levels above it synced.
    public func syncSubmodules(_ paths: [String]) async throws {
        try await change("submodule.sync", ["paths": paths])
    }

    /// Adds the repository at `url` as a submodule at `path` (staged), on `branch` (nil = the remote's default),
    /// with its own submodules when `recursive`; it is left detached at its recorded commit, as an update leaves it.
    /// The clone runs without the token: `submodule add` also stages `.gitmodules` and the gitlink in this repo, which
    /// runs this repo's own clean filters (the user's own helpers still answer). Throws
    /// `SubmoduleUpdateFailure` when only the update of its own submodules failed.
    public func addSubmodule(url: String, path: String, branch: String?, recursive: Bool) async throws {
        struct Fields: Encodable {
            let url: String
            let path: String
            let branch: GitInvocation.OrNull<String>
            let recursive: Bool
        }
        let branch = branch.flatMap { $0.isEmpty ? nil : $0 }
        let fields = Fields(url: url, path: path, branch: .init(value: branch), recursive: recursive)
        try await change("submodule.add", onRemote(fields))
    }

    /// Removes the submodule at `path`: `deinit`, `git rm` (the removal stays staged: gitlink and `.gitmodules`
    /// entry) and its `modules/<name>` git folder. Without `force`, local changes in the submodule make git refuse
    /// (thrown, nothing removed). Refused with `invalidName` when that git folder could be the one of another submodule.
    public func removeSubmodule(_ path: String, force: Bool) async throws {
        struct Fields: Encodable {
            let path: String
            let force: Bool
        }
        try await change("submodule.remove", Fields(path: path, force: force))
    }

    /// Sets the URL of the submodule at `path` in `.gitmodules`; `set-url` syncs it into the repo's config and the
    /// submodule's remote itself.
    public func setSubmoduleURL(_ path: String, url: String) async throws {
        try await change("submodule.set_url", ["path": path, "url": url])
    }

    /// Sets the branch of the submodule at `path` in `.gitmodules`; an empty `branch` removes it (the remote's
    /// default).
    public func setSubmoduleBranch(_ path: String, branch: String) async throws {
        let fields: [String: String?] = ["path": path, "branch": branch.isEmpty ? nil : branch]
        try await change("submodule.set_branch", fields)
    }

    /// The update of `updateSubmodules`, and of the gitlinks of `discard`. Takes no lane: only call it from inside
    /// `lane`. `restoring` (discard): the configured update mode is not skipped, and a submodule that is not initialized
    /// but checked out away from its recorded commit is a failure, not left alone. `prefix` is always empty: the core
    /// itself names a nested submodule from the top.
    func updateLevel(
        _ paths: [String], initialize: Bool, recursive: Bool, prefix: String, restoring: Bool = false
    ) async throws -> SubmoduleUpdateFailure {
        struct Fields: Encodable {
            let paths: [String]
            let initialize: Bool
            let recursive: Bool
            let restoring: Bool
        }
        struct Reply: Decodable { let skipped: [SkippedSubmodule] }
        let fields = Fields(paths: paths, initialize: initialize, recursive: recursive, restoring: restoring)
        do {
            let reply = try await runOp("submodule.update", onRemote(fields), writes: true)
            return SubmoduleUpdateFailure(failures: [], skipped: try reply.decode(Reply.self).skipped)
        } catch let report as SubmoduleUpdateFailure {
            return report
        }
    }

    // MARK: - Submodule validation

    /// A submodule URL: `https://`, `ssh://`, scp-like `[user@]host:path`, or relative `./` `../` (resolved against
    /// this repo's remote). Refused: empty, a leading `-` (of the host too), control characters, `<transport>::`
    /// (`ext::`, `fd::`), `file://` and every other scheme (`http://`, `git://`), and absolute or `~` local paths.
    public static func validateSubmoduleURL(_ url: String) throws {
        guard isAccepted("ops.check_url", ["kind": "submodule", "url": url]) else {
            throw SubmoduleOperationError.invalidURL(url)
        }
    }

    /// A submodule path, relative to the top of the repo: not empty, no leading `-`, no control characters, not
    /// absolute, and no empty, `.`, `..` or `.git` (in any case) component.
    public static func validateSubmodulePath(_ path: String) throws {
        guard isAccepted("ops.check_path", ["kind": "submodule", "path": path]) else {
            throw SubmoduleOperationError.invalidPath(path)
        }
    }
}
