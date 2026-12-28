// Reads a repository's submodules: their `.gitmodules` entries, the commit the index records for each
// (its gitlink) and the state of each checkout, read in the submodule's own folder with its own read
// environment; and the commits between two pointers of one submodule. Names and paths come from
// `.gitmodules`, which the repo controls: they only ever reach git after `--`, as literal pathspecs. The
// Rust core (core/histq-core/src/read/submodules.rs) runs the gits and has the rules; this makes the values.
import Foundation

public struct Submodule: Sendable, Hashable, Identifiable {
    public enum State: Sendable, Hashable {
        /// No `submodule.<name>.url` in the parent's config (`git submodule init` was not run).
        case notInitialized
        /// Initialized, but its folder holds no checkout.
        case notCheckedOut
        /// `head` is the checked-out commit; `branch` the short branch name, nil when detached.
        case checkedOut(head: String, branch: String?)
    }

    public let name: String
    /// From the repository root; a nested submodule's path starts with its parents' paths.
    public let path: String
    public let url: String?
    /// The branch `.gitmodules` configures (`submodule.<name>.branch`).
    public let branch: String?
    /// The commit the parent's index records (the gitlink).
    public let recordedCommit: String
    public let state: State
    /// The submodule's status entries, untracked files included; 0 unless checked out.
    public let changeCount: Int

    public var id: String { path }
    public init(
        name: String, path: String, url: String?, branch: String?, recordedCommit: String, state: State,
        changeCount: Int
    ) {
        self.name = name
        self.path = path
        self.url = url
        self.branch = branch
        self.recordedCommit = recordedCommit
        self.state = state
        self.changeCount = changeCount
    }

    /// The checkout is on another commit than the recorded one.
    public var isMoved: Bool {
        if case .checkedOut(let head, _) = state { head != recordedCommit } else { false }
    }
}

/// The commits between two pointers of one submodule.
public struct SubmoduleChange: Sendable, Hashable {
    public struct Commit: Sendable, Hashable, Identifiable {
        public let sha: String
        public let subject: String
        public let author: String
        public let date: Date
        /// The refs pointing at it, as git decorates them (`HEAD -> main`, `tag: v1`, `origin/main`).
        public let refs: [String]
        /// In `to` but not in `from`; false for a commit the pointer moved back past.
        public let isNew: Bool

        public var id: String { sha }

        public init(sha: String, subject: String, author: String, date: Date, refs: [String], isNew: Bool) {
            self.sha = sha
            self.subject = subject
            self.author = author
            self.date = date
            self.refs = refs
            self.isNew = isNew
        }
    }

    /// nil for a newly added submodule.
    public let from: String?
    public let to: String
    /// false when `from` or `to` is not in the submodule's checkout (not fetched, or no checkout); nothing
    /// else is read then.
    public let available: Bool
    /// Commits in `to` but not in `from` (every commit of `to` for a new submodule).
    public let ahead: Int
    /// Commits in `from` but not in `to`.
    public let behind: Int
    /// Up to `commitLimit` of the commits on either side, newest first.
    public let commits: [Commit]

    public init(from: String?, to: String, available: Bool, ahead: Int, behind: Int, commits: [Commit]) {
        self.from = from
        self.to = to
        self.available = available
        self.ahead = ahead
        self.behind = behind
        self.commits = commits
    }
}

public enum SubmoduleReader {
    public static let commitLimit = 50

    /// The submodules of the worktree at `cwd`, nested ones included, in index order (each before its own
    /// nested ones). Only `.gitmodules` entries with a gitlink in the index are listed; one whose path is not valid
    /// UTF-8, leads out of the worktree or names a `.git` is left out. Without a `.gitmodules` file it returns `[]` and
    /// runs no git. A checked-out submodule is read in its folder with the read environment built there, so its own
    /// filters stay off; a submodule git cannot read (a broken `.git` file) is listed as not checked out (a timeout
    /// still throws), and one with its own `.git` as checked out even when not initialized. Throws `GitError`, and
    /// `GitInvocation.ReadSafetyError` for a filter or diff driver that cannot be turned off.
    public static func list(runner: GitRunner, cwd: URL, base: [String: String]) async throws -> [Submodule] {
        struct Reply: Decodable { let submodules: [Submodule.Reply] }
        let reply = try await GitInvocation.run(
            "submodules.list", Request(), runner: runner, cwd: cwd, env: base, Reply.self)
        return reply.submodules.map(\.submodule)
    }

    /// The commit each submodule of `.gitmodules` (as the worktree has it) points to in `revision`, by path;
    /// a path with no gitlink there is left out. Without a `.gitmodules` file it returns `[:]` and runs no
    /// git. Throws `GitError`.
    public static func recorded(
        runner: GitRunner, cwd: URL, base: [String: String], revision: String
    ) async throws -> [String: String] {
        struct Request: Encodable {
            let platform = GitInvocation.Platform()
            let revision: String
        }
        struct Reply: Decodable { let recorded: [String: String] }
        return try await GitInvocation.run(
            "submodules.recorded", Request(revision: revision), runner: runner, cwd: cwd, env: base, Reply.self
        ).recorded
    }

    /// The commits between `from` and `to` in the submodule checked out at `folder`, read with the read
    /// environment built there. `from` nil: a newly added submodule, every commit of `to` is new. Throws
    /// as `list` does.
    public static func change(
        runner: GitRunner, in folder: URL, base: [String: String], from: String?, to: String
    ) async throws -> SubmoduleChange {
        struct Request: Encodable {
            let platform = GitInvocation.Platform()
            let links = SubmoduleReader.links
            let from: GitInvocation.OrNull<String>
            let to: String
            let limit = SubmoduleReader.commitLimit
        }
        struct Reply: Decodable {
            struct Change: Decodable {
                let ahead: Int
                let behind: Int
                let commits: [SubmoduleChange.Commit.Reply]
            }
            let change: Change?
        }
        let request = Request(from: GitInvocation.OrNull(value: from), to: to)
        let change = try await GitInvocation.run(
            "submodules.change", request, runner: runner, cwd: folder, env: base, Reply.self
        ).change
        return SubmoduleChange(
            from: from, to: to, available: change != nil, ahead: change?.ahead ?? 0, behind: change?.behind ?? 0,
            commits: change?.commits.map(\.commit) ?? [])
    }

    /// The commits `shas` in the submodule checked out at `folder` (its subject, author and date; no refs), read
    /// with the read environment built there, in `shas`' order; a sha the checkout does not have is left out (and
    /// nothing is read when it is not checked out or a sha is not a full hash). Throws as `list` does.
    public static func commits(
        runner: GitRunner, in folder: URL, base: [String: String], shas: [String]
    ) async throws -> [SubmoduleChange.Commit] {
        struct Request: Encodable {
            let platform = GitInvocation.Platform()
            let links = SubmoduleReader.links
            let hashes: [String]
        }
        struct Reply: Decodable { let commits: [SubmoduleChange.Commit.Reply] }
        return try await GitInvocation.run(
            "submodules.commits", Request(hashes: shas), runner: runner, cwd: folder, env: base, Reply.self
        ).commits.map(\.commit)
    }

    /// `folder` has its own `.git` (without one, git would read the parent) and, symlinks resolved, stays
    /// inside `parent`; no part of the way there is named `.git`.
    public static func isCheckout(_ folder: URL, inside parent: URL) -> Bool {
        struct Request: Encodable {
            let folder: String
            let parent: String
            let links = SubmoduleReader.links
            let path_rules = GitInvocation.Platform().path_rules
        }
        struct Reply: Decodable { let is_checkout: Bool }
        let request = Request(folder: folder.path, parent: parent.path)
        return RustCore.must {
            try RustCore.call(CoreMessage("submodules.is_checkout", request)) {
                try $0.decode(Reply.self).is_checkout
            }
        }
    }

    /// `base` with the folder's parent as git's ceiling: a `.git` that is no repository (an empty folder) makes
    /// git fail instead of walking up and reading the parent repository as the submodule.
    static func ownRepository(_ base: [String: String], _ folder: URL) -> [String: String] {
        var env = base
        env["GIT_CEILING_DIRECTORIES"] = folder.deletingLastPathComponent().path
        return env
    }

    // MARK: - Private

    /// A symlink between the worktree and a checkout is followed when it stays inside.
    private static let links = "inside"

    private struct Request: Encodable {
        let platform = GitInvocation.Platform()
        let links = SubmoduleReader.links
    }
}

extension Submodule {
    /// One of SUBMODULES in histq_core.h.
    fileprivate struct Reply: Decodable {
        let name: String
        let path: String
        let url: String?
        let branch: String?
        let recorded: String
        let state: String
        let head: String?
        let head_branch: String?
        let changes: Int

        var submodule: Submodule {
            let state: State = if let head { .checkedOut(head: head, branch: head_branch) } else {
                state == "not_initialized" ? .notInitialized : .notCheckedOut
            }
            return Submodule(
                name: name, path: path, url: url, branch: branch, recordedCommit: recorded, state: state,
                changeCount: changes)
        }
    }
}

extension SubmoduleChange.Commit {
    /// The SUBMODULE_COMMIT of histq_core.h.
    fileprivate struct Reply: Decodable {
        let hash: String
        let subject: String
        let author: String
        let time: Int64
        let refs: [String]
        let is_new: Bool

        var commit: SubmoduleChange.Commit {
            SubmoduleChange.Commit(
                sha: hash, subject: subject, author: author, date: Date(timeIntervalSince1970: TimeInterval(time)),
                refs: refs, isNew: is_new)
        }
    }
}
