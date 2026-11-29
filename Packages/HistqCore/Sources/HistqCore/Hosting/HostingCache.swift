// What a host answered, kept in memory per account for the app's run (task 5.4), never on disk: the body and paging
// headers of each GET that came with an `ETag` (asked again with `If-None-Match`; a 304 answers with them), and the
// repository-wide lists (labels, users, repository info) for 5 minutes. Clients are re-created on each connect, so
// the store is process-wide, keyed by the account (`HostingCacheKey`); a client without a key keeps nothing.
import Foundation
import Synchronization

/// The account a client reads as: its profile, kind, host, base path and login. Never a token or anything made from
/// one, so a renewed token reads the same entries and two accounts never share one.
public struct HostingCacheKey: Hashable, Sendable {
    let profileID: UUID
    let kind: HostingKind
    let host: String
    let basePath: String?
    let login: String

    public init(profileID: UUID, account: HostingAccount) {
        self.profileID = profileID
        kind = account.kind
        host = account.host.lowercased()
        basePath = account.basePath
        login = account.login
    }
}

final class HostingCache: Sendable {
    static let shared = HostingCache()

    /// A GET's answer with its `ETag`: the body and the paging headers a list reads.
    struct Stored: Sendable {
        let etag: String
        let body: Data
        let headers: [String: String]
    }

    /// The headers a rebuilt 200 gets back: the ones `paginated` reads.
    static let pagingHeaders = ["Link", "X-Total-Pages", "X-Next-Page"]
    /// The most bytes of bodies kept; the least recently used go first. A larger body is not kept.
    static let byteBudget = 32 << 20
    static let largestBody = 4 << 20
    /// How long a repository-wide list is read from memory, and the most lists kept.
    static let listLifetime: Duration = .seconds(300)
    static let listLimit = 256

    private struct AnswerKey: Hashable {
        let account: HostingCacheKey
        let url: String
        let accept: String?
    }

    private struct ListKey: Hashable {
        let account: HostingCacheKey
        let repo: HostedRepository
        let list: String
    }

    private struct State {
        var answers: [AnswerKey: (stored: Stored, used: UInt64)] = [:]
        var bytes = 0
        var clock: UInt64 = 0
        var lists: [ListKey: (value: any Sendable, until: ContinuousClock.Instant)] = [:]
        /// Counts the drops, so a read that started before one is not kept.
        var drops: UInt64 = 0
    }

    private let state = Mutex(State())

    // MARK: ETags

    private static func key(_ request: URLRequest, _ account: HostingCacheKey) -> AnswerKey? {
        guard request.httpMethod ?? "GET" == "GET", let url = request.url else { return nil }
        return AnswerKey(account: account, url: url.absoluteString, accept: request.value(forHTTPHeaderField: "Accept"))
    }

    /// What `account` last read for this GET with an `ETag`; nil for another method or none.
    func stored(for request: URLRequest, of account: HostingCacheKey) -> Stored? {
        guard let key = Self.key(request, account) else { return nil }
        return state.withLock { state in
            guard let entry = state.answers[key] else { return nil }
            state.clock += 1
            state.answers[key]?.used = state.clock
            return entry.stored
        }
    }

    /// `answer` as the caller gets it: a 304 to the request that sent `stored`'s `ETag` becomes a 200 with `stored`'s
    /// body and paging headers; a 200 GET with an `ETag` is kept for the next one. Anything else passes unchanged.
    func answer(
        _ answer: (Data, HTTPURLResponse), stored: Stored?, for request: URLRequest, of account: HostingCacheKey
    ) -> (Data, HTTPURLResponse) {
        guard let key = Self.key(request, account), let url = request.url else { return answer }
        let (data, response) = answer
        if response.statusCode == 304, let stored {
            guard let rebuilt = HTTPURLResponse(
                url: url, statusCode: 200, httpVersion: "HTTP/1.1", headerFields: stored.headers)
            else { return answer }
            return (stored.body, rebuilt)
        }
        guard response.statusCode == 200, let etag = response.value(forHTTPHeaderField: "ETag"),
              data.count <= Self.largestBody
        else { return answer }
        var headers: [String: String] = [:]
        for name in Self.pagingHeaders {
            if let value = response.value(forHTTPHeaderField: name) { headers[name] = value }
        }
        let entry = Stored(etag: etag, body: data, headers: headers)
        state.withLock { state in
            state.clock += 1
            state.bytes += data.count - (state.answers[key]?.stored.body.count ?? 0)
            state.answers[key] = (entry, state.clock)
            while state.bytes > Self.byteBudget,
                  let oldest = state.answers.min(by: { $0.value.used < $1.value.used })
            {
                state.bytes -= oldest.value.stored.body.count
                state.answers[oldest.key] = nil
            }
        }
        return answer
    }

    // MARK: Repository-wide lists

    /// `account`'s `list` of `repo` read in the last `listLifetime`, else `read()`'s (kept when it succeeds and no
    /// list was dropped while it ran). Without an account: `read()`'s, nothing kept.
    func list<T: Sendable>(
        _ account: HostingCacheKey?, _ list: String, in repo: HostedRepository, read: () async throws -> T
    ) async throws -> T {
        guard let account else { return try await read() }
        let key = ListKey(account: account, repo: repo, list: list)
        let now = ContinuousClock.now
        let (kept, drops) = state.withLock { ($0.lists[key], $0.drops) }
        if let kept, kept.until > now, let value = kept.value as? T { return value }
        let value = try await read()
        state.withLock { state in
            guard state.drops == drops else { return }
            state.lists[key] = (value, ContinuousClock.now + Self.listLifetime)
            guard state.lists.count > Self.listLimit else { return }
            state.lists = state.lists.filter { $0.value.until > now }
            while state.lists.count > Self.listLimit,
                  let oldest = state.lists.min(by: { $0.value.until < $1.value.until })
            {
                state.lists[oldest.key] = nil
            }
        }
        return value
    }

    /// Drops `account`'s `lists` of `repo`, after a write that changes them.
    func forget(_ lists: [String], of account: HostingCacheKey?, in repo: HostedRepository) {
        guard let account else { return }
        state.withLock { state in
            state.drops += 1
            for list in lists { state.lists[ListKey(account: account, repo: repo, list: list)] = nil }
        }
    }
}
