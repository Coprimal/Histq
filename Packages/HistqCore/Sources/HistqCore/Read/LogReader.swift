// Streams the commit history for the graph: every ref but the stash and notes, children before parents (by date or
// by branch, `LogReader.Order`), parsed as git writes it and published in pages so the first rows can show before git
// has finished. The Rust core (core/histq-core/src/read/log.rs) makes git's arguments, runs it and parses its output;
// this makes `Commit`s of the result.
import Foundation
import Synchronization

/// One commit of the history. Text fields come from the repo and are untrusted.
public struct Commit: Sendable, Hashable, Identifiable {
    public let hash: String
    /// First parent first; empty for a root commit, two or more for a merge.
    public let parents: [String]
    public let authorName: String
    public let authorEmail: String
    public let authorDate: Date
    public let committerName: String
    public let committerEmail: String
    public let committerDate: Date
    public let subject: String
    public let body: String

    public var id: String { hash }
    public var isMerge: Bool { parents.count > 1 }

    public init(
        hash: String, parents: [String], authorName: String, authorEmail: String, authorDate: Date,
        committerDate: Date, subject: String, body: String, committerName: String = "", committerEmail: String = ""
    ) {
        self.hash = hash
        self.parents = parents
        self.authorName = authorName
        self.authorEmail = authorEmail
        self.authorDate = authorDate
        self.committerName = committerName
        self.committerEmail = committerEmail
        self.committerDate = committerDate
        self.subject = subject
        self.body = body
    }
}

public enum LogReader {
    public static let defaultPageSize = 500

    /// The order of the log's commits; both list every commit above its parents.
    public enum Order: String, Sendable {
        /// `git log --date-order`: newest committer date first, every commit still above its parents, so the
        /// branches interleave.
        case date
        /// `git log --topo-order`: a line of history is listed whole before the next.
        case branch
    }

    /// `arguments(hidden:solo:alsoFrom:order:)` of the whole history. Stash internals (`stash@{n}` and its index and
    /// untracked commits), notes, `git maintenance`'s prefetch refs and a remote's HEAD (which would bring the commits
    /// of a hidden branch back) never become rows, and a repo's own config cannot change the output's form. The core
    /// has the reasons for each argument.
    public static let arguments = arguments(hidden: [], solo: [])

    /// Git's arguments for the history with refs hidden or branches soloed, and with the `alsoFrom` hashes (see
    /// `pages`); with no hidden or soloed ref it is `arguments` followed by those hashes. Hide puts an `--exclude`
    /// per ref before `--all`. Solo drops `--all` and ends the command with `--end-of-options <refs> HEAD
    /// <hashes> --`: HEAD keeps the WIP row's base, and the trailing `--` keeps a worktree file named `HEAD`
    /// (or a hash) from being read as a path. A ref both hidden and soloed is shown: its `--exclude` is still
    /// passed, but git applies it only to a following `--all`, which solo mode has not. Only full ref names
    /// that git would accept are passed, the rest are dropped: hidden ones under `refs/heads/`, `refs/remotes/`
    /// or `refs/tags/`, soloed ones under the first two; if no soloed ref is left, every ref is read. `order`
    /// `.date` puts `--date-order` in place of `--topo-order`.
    public static func arguments(
        hidden: [String], solo: [String], alsoFrom hashes: [String] = [], order: Order = .branch
    ) -> [String] {
        struct Reply: Decodable { let arguments: [String] }
        let query = LogQuery(order: order.rawValue, hidden: hidden, solo: solo, also_from: hashes)
        return RustCore.must {
            try RustCore.call(CoreMessage("log.arguments", ["query": query])) {
                try $0.decode(Reply.self).arguments
            }
        }
    }

    /// Streams the history of the repository at `cwd` in pages of up to `pageSize` commits (an empty repository yields
    /// no page). The first page comes early and is full when there are that many commits; the core hands the rest over
    /// in batches of thousands, whose last pages may be shorter. `env` must be the read environment built by
    /// `GitInvocation.readEnvironment` for this `cwd`. The stream throws `GitError` when git fails. Ending
    /// the iteration early stops git; a cancelled consumer's loop ends without an error.
    ///
    /// `alsoFrom`: commit hashes whose history is read too, e.g. the stashes' bases, so a stash made on a
    /// commit no branch holds any more still has its base in the log. Anything but a
    /// hex hash is left out, so it can never be read as an option. `hidden` and `solo`: full ref names, see
    /// `arguments(hidden:solo:alsoFrom:order:)`. `order`: the order of the commits.
    public static func pages(
        runner: GitRunner, cwd: URL, env: [String: String], pageSize: Int = defaultPageSize,
        alsoFrom hashes: [String] = [], hidden: [String] = [], solo: [String] = [], order: Order = .branch
    ) -> AsyncThrowingStream<[Commit], Error> {
        struct Request: Encodable {
            let git: GitRequest
            let query: LogQuery
            let first_rows: Int
        }
        let pageSize = max(pageSize, 1)
        let observer = GitRunner.processObserver
        let request = Request(
            git: runner.logRequest(cwd: cwd, env: env, observed: observer != nil),
            query: LogQuery(order: order.rawValue, hidden: hidden, solo: solo, also_from: hashes),
            first_rows: pageSize)
        // Strings and numbers always encode.
        let message = RustCore.must { try CoreMessage("log.commits", request) }
        let names = Names()
        return RustCore.stream(message, of: [Commit].self, mapError: GitError.from) { item, pages in
            guard !item.bytes.isEmpty else { return try GitRunner.report(item, to: observer) }
            // Here and not in a task of its own: git waits meanwhile, so no batch piles up as bytes beside its commits.
            let batch = PackedCommits(item, names)
            for start in stride(from: 0, to: batch.count, by: pageSize) {
                pages.yield((start..<min(start + pageSize, batch.count)).map { batch[$0] })
            }
        }
    }

    /// The hashes of the commits of `commits` that no other commit of it lists as a parent, in `commits`' order: the
    /// tips a history read from them reaches every commit of `commits` from. `index` is `commits`' index of each hash.
    public static func tips(of commits: [Commit], index: [String: Int]) -> [String] {
        PackedHistory(commits, index: index) {}.ask("log.tips_of") { reply in
            reply.numbers(of: Int32.self).map { commits[Int($0)].hash }
        }
    }

    /// The tips of a history after `delta` (the commits new since a read whose tips were `previous`, `newCommits`) comes
    /// on top of it, as `tips(of:index:)` would give for the whole history: the delta commits no other delta commit
    /// lists as a parent, then the previous tips no delta commit lists as a parent.
    public static func tips(adding delta: [Commit], to previous: [String]) -> [String] {
        var ids = PackedIDs()
        ids.add(previous.count)
        for tip in previous { ids.add(tip) }
        ids.add(delta)
        return RustCore.must {
            try RustCore.call(CoreMessage("log.tips_adding", [String: String](), bytes: Data(ids.bytes))) { reply in
                reply.numbers(of: Int32.self).map { place in
                    let place = Int(place)
                    return place < delta.count ? delta[place].hash : previous[place - delta.count]
                }
            }
        }
    }

    /// The commits of a reload in `--date-order`: `delta` (the commits new since `previous`, `newCommits` in date
    /// order) merged into `previous` (a read in date order, `index` its position of each hash) by committer date,
    /// newest first: a new commit comes first when the next old one is not newer (a tie included) or is a parent of a
    /// new commit not listed yet. O(n). The same commits as a fresh read, and in the same order when committer dates
    /// are unique and no commit is older than a parent; otherwise (clock skew, equal seconds) every commit is still
    /// above its parents, but the order may differ from a fresh read until the next full read. No commit of `delta`
    /// may be in `previous` or be an ancestor of one of its commits (the caller checks).
    public static func mergedByDate(_ delta: [Commit], into previous: [Commit], index: [String: Int]) -> [Commit] {
        var numbers = [UInt32(delta.count), UInt32(previous.count)]
        numbers.reserveCapacity(3 + 2 * (delta.count + previous.count) + 3 * delta.count)
        for commits in [delta, previous] {
            // By position: a loop over the commits themselves copies each one.
            for position in commits.indices {
                let time = orderNumber(commits[position].committerDate)
                numbers.append(UInt32(truncatingIfNeeded: time))
                numbers.append(UInt32(truncatingIfNeeded: time >> 32))
            }
        }
        var parents: [Int32] = []
        numbers.append(0)
        for commit in delta {
            for parent in commit.parents {
                if let at = index[parent], previous.indices.contains(at) { parents.append(Int32(at)) }
            }
            numbers.append(UInt32(parents.count))
        }
        numbers += parents.map(UInt32.init(bitPattern:))
        let above = RustCore.must {
            let request = try CoreMessage("log.merge_by_date", [String: String]()).json
            return try numbers.withUnsafeBytes { try RustCore.call(request, $0) { $0.numbers(of: Int32.self) } }
        }
        var merged: [Commit] = []
        merged.reserveCapacity(delta.count + previous.count)
        var old = 0
        for (commit, above) in zip(delta, above) {
            merged += previous[old..<Int(above)]
            merged.append(commit)
            old = Int(above)
        }
        merged += previous[old...]
        return merged
    }

    /// A number for a date, in the order of the dates: the merge only compares them. Not its seconds, because a date
    /// that did not come from git can have a fraction.
    private static func orderNumber(_ date: Date) -> Int64 {
        let bits = Int64(bitPattern: date.timeIntervalSinceReferenceDate.bitPattern)
        // The bits of positive numbers are in their order; a negative one is a sign and the bits of its opposite.
        return bits < 0 ? .min - bits : bits
    }

    /// The commits a history read (`pages`) would list now that are not in a previous read whose tips were
    /// `previousTips` (`tips(of:index:)`), in git's order (children before parents); `[]` when none. Nil when this
    /// cannot be proven to be the whole difference, so the caller reads the whole history again: no previous tip,
    /// a previous tip that is not a hex hash, a replace ref (`git replace` can give an old commit other parents), or a
    /// commit of the previous read that the refs and `alsoFrom` no longer reach (a branch deleted, a reset, a
    /// force-push, a stash dropped, a ref hidden since). `env`, `alsoFrom`, `hidden` and `order` are as in `pages` (the
    /// previous read must have had the same `hidden` and `order`; there is no solo mode here: a soloed log is read
    /// whole); anything in `alsoFrom` but a hex hash is left out.
    ///
    /// The new commits and the previous ones are exactly the commits a fresh read lists, children before parents (a
    /// new commit is never an ancestor of an old one). In branch order the new commits come on top of the old ones,
    /// which keep their order: not always the order of a fresh read, which after a commit on a branch other than the
    /// newest one lists that branch's whole line first. In date order they are merged by date (`mergedByDate`).
    /// Not valid across a change of the shallow boundary (a deepened clone gives old commits new parents): the caller
    /// reads the whole history of a shallow repo.
    public static func newCommits(
        runner: GitRunner, cwd: URL, env: [String: String], previousTips: [String], alsoFrom hashes: [String] = [],
        hidden: [String] = [], order: Order = .branch
    ) async throws -> [Commit]? {
        struct Request: Encodable {
            let git: GitRequest
            let query: LogQuery
            let tips: [String]
        }
        struct Reply: Decodable { let complete: Bool }
        let observer = GitRunner.processObserver
        let request = Request(
            git: runner.logRequest(cwd: cwd, env: env, observed: observer != nil),
            query: LogQuery(order: order.rawValue, hidden: hidden, solo: [], also_from: hashes), tips: previousTips)
        let names = Names()
        let commits = Collected()
        do {
            let reply: Reply = try await RustCore.run(CoreMessage("log.new_commits", request)) { item in
                guard !item.bytes.isEmpty else { return try GitRunner.report(item, to: observer) }
                let batch = PackedCommits(item, names)
                commits.all.withLock { $0 += (0..<batch.count).map { batch[$0] } }
            }.decode()
            return reply.complete ? commits.all.withLock { $0 } : nil
        } catch {
            throw GitError.from(error)
        }
    }

    /// The commits of `newCommits` so far.
    private final class Collected: Sendable {
        let all = Mutex<[Commit]>([])
    }
}

/// The `QUERY` of histq_core.h.
private struct LogQuery: Encodable {
    let order: String
    let hidden: [String]
    let solo: [String]
    let also_from: [String]
}

/// The names and emails one read has seen, so the commits of one author share one String in all of its batches
/// (`LogParser.intern`).
private final class Names: Sendable {
    let known = Mutex<[Substring: String]>([:])
}

/// The `COMMITS` of histq_core.h. Valid only as long as the reply is.
private struct PackedCommits {
    let count: Int
    private let reply: CoreView
    private let hashLength: Int
    private let names: [String]

    private static let headerSize = 16
    private static let commitSize = 64

    init(_ reply: CoreView, _ names: Names) {
        self.reply = reply
        count = reply.u32(at: 0)
        hashLength = reply.u32(at: 8)
        let start = Self.headerSize + count * Self.commitSize
        let ranges = (0..<reply.u32(at: 4)).map { start + $0 * 8 }
        self.names = names.known.withLock { known in
            ranges.map { LogParser.intern(Self.text(reply, $0)[...], &known) }
        }
    }

    /// The text whose RANGE is at `offset`.
    private static func text(_ reply: CoreView, _ offset: Int) -> String {
        reply.text(at: reply.u32(at: offset), count: reply.u32(at: offset + 4))
    }

    subscript(index: Int) -> Commit {
        let at = Self.headerSize + index * Self.commitSize
        let date = { Date(timeIntervalSince1970: TimeInterval(reply.load(at: $0, as: Int64.self))) }
        let name = { names[reply.u32(at: $0)] }
        let parents = reply.u32(at: at + 24)
        return Commit(
            hash: reply.text(at: reply.u32(at: at + 16), count: hashLength),
            parents: (0..<reply.u32(at: at + 28)).map {
                reply.text(at: parents + $0 * hashLength, count: hashLength)
            },
            authorName: name(at + 48), authorEmail: name(at + 52), authorDate: date(at), committerDate: date(at + 8),
            subject: Self.text(reply, at + 32), body: Self.text(reply, at + 40), committerName: name(at + 56),
            committerEmail: name(at + 60))
    }
}

/// Turns NUL-terminated records into commits, one record each, for the readers that run git themselves.
enum LogParser {
    /// A record needs a hash, parents and both dates, or it is no commit. The body takes everything after
    /// the ninth `\x1f`, so a stray `\x1f` in a name, email or subject only misplaces text. `names` is the
    /// stream's cache of names and emails (`intern`), so the commits of one author share one String.
    static func parse(_ record: Substring, names: inout [Substring: String]) -> Commit? {
        let fields = record.split(separator: "\u{1F}", maxSplits: 9, omittingEmptySubsequences: false)
        guard fields.count >= 4, isHash(fields[0]),
              let authorTime = TimeInterval(fields[2]), let commitTime = TimeInterval(fields[3])
        else { return nil }
        let parents = fields[1].split(separator: " ")
        guard parents.allSatisfy(isHash) else { return nil }
        let text = { (index: Int) in index < fields.count ? fields[index] : "" }
        var body = text(9)
        while body.last == "\n" { body.removeLast() }
        return Commit(
            hash: String(fields[0]), parents: parents.map(String.init), authorName: intern(text(4), &names),
            authorEmail: intern(text(5), &names), authorDate: Date(timeIntervalSince1970: authorTime),
            committerDate: Date(timeIntervalSince1970: commitTime), subject: String(text(8)), body: String(body),
            committerName: intern(text(6), &names), committerEmail: intern(text(7), &names))
    }

    /// `field` as the String `names` already holds for it, so equal names and emails share one storage. Up to
    /// 15 UTF-8 bytes a String is stored inline and is not cached; `names` stops growing at 10,000 entries. Each
    /// key is a slice of its own value, never of the record, so the cache keeps no record alive. Strings compare
    /// by canonical equivalence, so an NFD spelling seen after an equal NFC one gets the NFC bytes (same `==`).
    static func intern(_ field: Substring, _ names: inout [Substring: String]) -> String {
        guard field.utf8.count > 15 else { return String(field) }
        if let known = names[field] { return known }
        let value = String(field)
        if names.count < 10_000 { names[value[...]] = value }
        return value
    }

    /// A full SHA-1 (40) or SHA-256 (64) object name in lowercase hex.
    static func isHash(_ text: Substring) -> Bool {
        (text.utf8.count == 40 || text.utf8.count == 64)
            && text.utf8.allSatisfy { ($0 >= 0x30 && $0 <= 0x39) || ($0 >= 0x61 && $0 <= 0x66) }
    }
}
