// Reads the refs the graph labels: local branches with their upstream and ahead/behind counts, remote
// branches, tags (annotated ones peeled to their commit) and HEAD.
import Foundation

public struct LocalBranch: Sendable, Hashable {
    /// The short name, e.g. `main` or `fix/login`.
    public let name: String
    /// The full ref, e.g. `refs/heads/main`.
    public let refName: String
    public let commit: String
    /// The short upstream name, e.g. `origin/main`; nil without an upstream.
    public let upstream: String?
    public let ahead: Int
    public let behind: Int
    /// The upstream is configured but its ref no longer exists (deleted on the remote, then pruned).
    public let upstreamGone: Bool
    /// HEAD of the worktree the read ran in points at this branch.
    public let isHead: Bool
    /// The tip commit's committer date; nil when git gave none.
    public let tipDate: Date?

    public init(
        name: String, refName: String, commit: String, upstream: String?, ahead: Int, behind: Int,
        upstreamGone: Bool, isHead: Bool, tipDate: Date? = nil
    ) {
        self.name = name
        self.refName = refName
        self.commit = commit
        self.upstream = upstream
        self.ahead = ahead
        self.behind = behind
        self.upstreamGone = upstreamGone
        self.isHead = isHead
        self.tipDate = tipDate
    }
}

public struct RemoteBranch: Sendable, Hashable {
    /// The short name, e.g. `origin/main`.
    public let name: String
    /// The full ref, e.g. `refs/remotes/origin/main`.
    public let refName: String
    /// The first path component of `name` (a remote whose own name contains `/` is cut at the first one).
    public let remote: String
    public let commit: String
    /// The tip commit's committer date; nil when git gave none.
    public let tipDate: Date?

    public init(name: String, refName: String, remote: String, commit: String, tipDate: Date? = nil) {
        self.name = name
        self.refName = refName
        self.remote = remote
        self.commit = commit
        self.tipDate = tipDate
    }
}

/// A tag (named `TagRef` because Swift Testing exports a `Tag` type too).
public struct TagRef: Sendable, Hashable {
    public let name: String
    public let refName: String
    /// The object the ref points at: the tag object for an annotated tag, else the tagged object itself.
    public let target: String
    public let isAnnotated: Bool
    /// The commit the tag finally points at (peeled); nil for a tag of a tree or blob.
    public let commit: String?

    public init(name: String, refName: String, target: String, isAnnotated: Bool, commit: String?) {
        self.name = name
        self.refName = refName
        self.target = target
        self.isAnnotated = isAnnotated
        self.commit = commit
    }
}

public enum Head: Sendable, Hashable {
    /// On a branch (short name) at `commit`.
    case branch(String, commit: String)
    case detached(commit: String)
    /// On a branch that has no commit yet (a new repository or an orphan branch).
    case unborn(String)

    public var commit: String? {
        switch self {
        case .branch(_, let commit), .detached(let commit): commit
        case .unborn: nil
        }
    }
}

public struct Refs: Sendable, Hashable {
    public let head: Head
    /// Sorted by ref name, like every list here.
    public let localBranches: [LocalBranch]
    /// Symbolic remote refs (`origin/HEAD`) are left out.
    public let remoteBranches: [RemoteBranch]
    public let tags: [TagRef]

    public init(head: Head, localBranches: [LocalBranch], remoteBranches: [RemoteBranch], tags: [TagRef]) {
        self.head = head
        self.localBranches = localBranches
        self.remoteBranches = remoteBranches
        self.tags = tags
    }
}

public enum RefReader {
    /// Fields separated by `\x1f` (`%1f`); ref names cannot contain control characters or newlines.
    /// `%(*objectname)`/`%(*objecttype)` are the peeled object of an annotated tag (empty otherwise).
    /// `%(committerdate:unix)` comes last and is empty for an annotated tag. The core has its own copy, this is for the
    /// tests.
    public static let arguments = [
        "for-each-ref",
        "--format=%(refname)%1f%(objectname)%1f%(objecttype)%1f%(*objectname)%1f%(*objecttype)%1f"
            + "%(upstream:short)%1f%(upstream:track,nobracket)%1f%(symref)%1f%(committerdate:unix)",
        "refs/heads", "refs/remotes", "refs/tags",
    ]

    /// Reads the refs and HEAD of the repository (worktree) at `cwd`. `env` must be the read environment
    /// built by `GitInvocation.readEnvironment` for this `cwd`. Throws `GitError`.
    public static func read(runner: GitRunner, cwd: URL, env: [String: String]) async throws -> Refs {
        try await runner.runReader("refs.read", cwd: cwd, env: env) { reply in
            let locals = 32
            let remotes = locals + reply.u32(at: 0) * 64
            let tags = remotes + reply.u32(at: 4) * 48
            return Refs(
                head: head(reply), localBranches: (0..<reply.u32(at: 0)).map { local(reply, at: locals + $0 * 64) },
                remoteBranches: (0..<reply.u32(at: 4)).map { remote(reply, at: remotes + $0 * 48) },
                tags: (0..<reply.u32(at: 8)).map { tag(reply, at: tags + $0 * 36) })
        }
    }

    private static func head(_ reply: CoreView) -> Head {
        switch reply.u32(at: 12) {
        case 0: .branch(reply.text(rangeAt: 16), commit: reply.text(rangeAt: 24))
        case 1: .detached(commit: reply.text(rangeAt: 24))
        default: .unborn(reply.text(rangeAt: 16))
        }
    }

    private static func local(_ reply: CoreView, at offset: Int) -> LocalBranch {
        let flags = reply.u32(at: offset + 56)
        return LocalBranch(
            name: reply.text(rangeAt: offset + 32), refName: reply.text(rangeAt: offset + 24),
            commit: reply.text(rangeAt: offset + 40), upstream: reply.textIfAny(rangeAt: offset + 48),
            ahead: reply.integer(at: offset), behind: reply.integer(at: offset + 8), upstreamGone: flags & 2 != 0,
            isHead: flags & 4 != 0, tipDate: flags & 1 == 0 ? nil : reply.date(at: offset + 16))
    }

    private static func remote(_ reply: CoreView, at offset: Int) -> RemoteBranch {
        RemoteBranch(
            name: reply.text(rangeAt: offset + 16), refName: reply.text(rangeAt: offset + 8),
            remote: reply.text(rangeAt: offset + 24), commit: reply.text(rangeAt: offset + 32),
            tipDate: reply.u32(at: offset + 40) & 1 == 0 ? nil : reply.date(at: offset))
    }

    private static func tag(_ reply: CoreView, at offset: Int) -> TagRef {
        TagRef(
            name: reply.text(rangeAt: offset + 8), refName: reply.text(rangeAt: offset),
            target: reply.text(rangeAt: offset + 16), isAnnotated: reply.u32(at: offset + 32) != 0,
            commit: reply.textIfAny(rangeAt: offset + 24))
    }
}
