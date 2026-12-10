// The host cache (task 5.4): a client with an account's cache key asks a GET again with the `ETag` it read, and a 304
// gives back the body and paging headers read then; repository-wide lists are kept for 5 minutes until a write drops
// them. Entries never cross accounts, a client without a key keeps nothing, and the key holds no token. Served by
// `PROpenServer` (every GET's 200 has a weak `ETag`; its 304 has no body or paging headers), no network.
import Foundation
import HistqCore
import Testing

struct HostingCacheTests {
    static let repository = HostedRepository(host: "github.com", owner: "octo", name: "hello")
    static let date = "2026-11-01T10:00:00Z"

    /// A fresh account key (the cache is process-wide): login `login` on GitHub.
    static func key(_ login: String = "octo", profileID: UUID = UUID()) -> HostingCacheKey {
        HostingCacheKey(profileID: profileID, account: HostingAccount(kind: .github, host: "github.com", login: login))
    }

    static func github(_ server: PROpenServer, token: String, key: HostingCacheKey?) throws -> GitHubClient {
        try GitHubClient(token: token, session: server.session, cacheKey: key)
    }

    /// PR #7 titled `title`.
    static func pull(_ title: String) -> String {
        """
        {"id": 7, "number": 7, "title": "\(title)", "state": "open", "draft": false, "merged": false,
         "html_url": "https://github.com/octo/hello/pull/7", "user": {"id": 1, "login": "octo"},
         "head": {"label": "octo:feature", "ref": "feature", "sha": "1111"},
         "base": {"label": "octo:main", "ref": "main", "sha": "2222"}, "body": "Hi", "created_at": "\(date)",
         "labels": []}
        """
    }

    /// GitHub's PR #7 (titled after the token that asks), its labels and the repository's push right.
    static let routes: @Sendable (PROpenServer.Request) -> PROpenServer.Reply? = { request in
        switch (request.method, request.path) {
        case ("GET", "/repos/octo/hello/pulls/7"):
            return .init(body: pull(request.headers["Authorization"] == "Bearer token-b" ? "B" : "A"))
        case ("GET", "/repos/octo/hello/labels"): return .init(body: #"[{"name": "bug", "color": "ffffff"}]"#)
        // The push right the pull request does not nest (`GitHubClient.pullRequest`).
        case ("GET", "/repos/octo/hello"): return .init(body: #"{"permissions": {"push": true}}"#)
        case ("POST", "/repos/octo/hello/issues/7/labels"): return .init(body: #"[{"name": "new", "color": "ffffff"}]"#)
        default: return nil
        }
    }

    /// The statuses of the GETs of `path` so far, and whether each asked with `If-None-Match`.
    static func reads(_ server: PROpenServer, _ path: String) -> [(status: Int?, conditional: Bool)] {
        zip(server.records, server.requests)
            .filter { $0.0.method == "GET" && $0.1.path == path }
            .map { ($0.0.status, $0.1.headers["If-None-Match"] != nil) }
    }

    // MARK: Security

    @Test("two accounts reading one URL keep two entries: neither sends nor gets the other's")
    func entriesNeverCrossAccounts() async throws {
        let server = PROpenServer(routes: Self.routes)
        let a = try Self.github(server, token: "token-a", key: Self.key("a"))
        let b = try Self.github(server, token: "token-b", key: Self.key("b"))

        #expect(try await a.pullRequest(7, in: Self.repository).title == "A")
        #expect(try await b.pullRequest(7, in: Self.repository).title == "B")
        #expect(try await a.pullRequest(7, in: Self.repository).title == "A")
        #expect(try await b.pullRequest(7, in: Self.repository).title == "B")
        let reads = Self.reads(server, "/repos/octo/hello/pulls/7")
        #expect(reads.map(\.conditional) == [false, false, true, true], "B's first read asks without A's ETag")
        #expect(reads.map(\.status) == [200, 200, 304, 304])

        _ = try await a.labels(in: Self.repository)
        _ = try await b.labels(in: Self.repository)
        #expect(Self.reads(server, "/repos/octo/hello/labels").count == 2, "B reads its own labels")
        #expect(server.unmatched.isEmpty)
    }

    @Test("a client without a cache key never asks with an ETag and keeps no list")
    func noKeyNoCaching() async throws {
        let server = PROpenServer(routes: Self.routes)
        let client = try Self.github(server, token: "token-a", key: nil)
        for _ in 0..<2 {
            _ = try await client.pullRequest(7, in: Self.repository)
            _ = try await client.labels(in: Self.repository)
        }
        let reads = Self.reads(server, "/repos/octo/hello/pulls/7") + Self.reads(server, "/repos/octo/hello/labels")
        #expect(reads.count == 4)
        #expect(reads.allSatisfy { !$0.conditional && $0.status == 200 })
    }

    @Test("the key is the account, not its token: a renewed token reads the same entries")
    func tokenIsNotPartOfTheKey() async throws {
        let server = PROpenServer(routes: Self.routes)
        let profileID = UUID()
        let before = try Self.github(server, token: "token-a", key: Self.key(profileID: profileID))
        let renewed = try Self.github(server, token: "token-a2", key: Self.key(profileID: profileID))
        _ = try await before.pullRequest(7, in: Self.repository)
        #expect(try await renewed.pullRequest(7, in: Self.repository).title == "A")
        #expect(Self.reads(server, "/repos/octo/hello/pulls/7").map(\.conditional) == [false, true])
    }

    // MARK: Contract

    @Test("a 304 gives back the body read before")
    func notModifiedReturnsTheEarlierBody() async throws {
        let server = PROpenServer(routes: Self.routes)
        let client = try Self.github(server, token: "token-a", key: Self.key())
        let first = try await client.pullRequest(7, in: Self.repository)
        let second = try await client.pullRequest(7, in: Self.repository)
        #expect(Self.reads(server, "/repos/octo/hello/pulls/7").map(\.status) == [200, 304])
        #expect(second.title == first.title && second.number == 7)
    }

    /// A host's 3-page commit list (2 commits a page, 6 in all) read twice.
    struct Host: Sendable, CustomTestStringConvertible {
        let name: String
        let path: String
        let reply: @Sendable (_ request: PROpenServer.Request, _ page: Int) -> PROpenServer.Reply
        let commits: @Sendable (_ session: URLSession, _ key: HostingCacheKey) async throws -> [HostedCommit]

        var testDescription: String { name }

        static func items(_ page: Int, _ item: (Int) -> String) -> String {
            "[" + (page * 2 - 1...page * 2).map(item).joined(separator: ", ") + "]"
        }

        static let github = Host(
            name: "github", path: "/repos/octo/hello/pulls/7/commits",
            reply: { request, page in
                let next = page < 3 ? ["<\(request.link(setting: "page", to: String(page + 1)))>; rel=\"next\""] : []
                let last = "<\(request.link(setting: "page", to: "3"))>; rel=\"last\""
                return .init(headers: ["Link": (next + [last]).joined(separator: ", ")], body: items(page) { index in
                    #"{"sha": "c\#(index)", "commit": {"message": "m", "author": {"name": "n", "email": "n@example.com", "date": "\#(date)"}}}"#
                })
            },
            commits: { session, key in
                try await GitHubClient(token: "token-a", session: session, cacheKey: key)
                    .pullRequestCommits(7, in: repository)
            })

        static let gitlab = Host(
            name: "gitlab", path: "/api/v4/projects/octo%2Fhello/merge_requests/7/commits",
            reply: { _, page in
                .init(headers: ["X-Next-Page": page < 3 ? String(page + 1) : "", "X-Total-Pages": "3"], body: items(page) {
                    #"{"id": "c\#($0)", "title": "m", "message": "m", "author_name": "n", "author_email": "n@example.com", "authored_date": "\#(date)"}"#
                })
            },
            commits: { session, key in
                try await GitLabClient(host: "git.example.com", session: session, cacheKey: key) { _ in "token-a" }
                    .pullRequestCommits(7, in: HostedRepository(host: "git.example.com", path: ["octo", "hello"]))
            })
    }

    @Test("a 3-page list read twice, every page a 304 the second time, gives all its items both times",
          arguments: [Host.github, Host.gitlab])
    func pagedListTwice(host: Host) async throws {
        let server = PROpenServer { request in
            guard request.method == "GET", request.path == host.path else { return nil }
            return host.reply(request, PROpenHosts.number(request.query("page")))
        }
        let key = Self.key()
        let first = try await host.commits(server.session, key)
        let second = try await host.commits(server.session, key)
        #expect(Set(first.map(\.sha)) == Set((1...6).map { "c\($0)" }))
        #expect(second.map(\.sha) == first.map(\.sha))
        #expect(server.records.map(\.status) == [200, 200, 200, 304, 304, 304])
        #expect(server.unmatched.isEmpty)
    }

    @Test("a repository-wide list is read once, until a write to it drops it")
    func writeDropsTheList() async throws {
        let server = PROpenServer(routes: Self.routes)
        let client = try Self.github(server, token: "token-a", key: Self.key())
        _ = try await client.labels(in: Self.repository)
        _ = try await client.labels(in: Self.repository)
        #expect(Self.reads(server, "/repos/octo/hello/labels").count == 1)
        try await client.addLabels(["new"], to: .pullRequest(7), in: Self.repository)
        _ = try await client.labels(in: Self.repository)
        #expect(Self.reads(server, "/repos/octo/hello/labels").count == 2)
    }
}
