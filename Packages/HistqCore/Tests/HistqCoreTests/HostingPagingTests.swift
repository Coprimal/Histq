// Page-numbered lists (task 5.3): when page 1 tells the page count (GitHub `Link` `rel="last"`, GitLab
// `X-Total-Pages`), pages 2… load at most 4 at a time, in page order, within `maxPages`; without it they load one after
// another. Served by `PROpenServer`, whose waves give each request a logical level (no timing, no network).
import Foundation
import HistqCore
import Testing

struct HostingPagingTests {
    /// A host's labels list of `count` pages, one label a page, with or without the page count on each page.
    struct Host: Sendable, CustomTestStringConvertible {
        let name: String
        let path: String
        let headers: @Sendable (_ request: PROpenServer.Request, _ page: Int, _ count: Int, _ told: Bool) -> [String: String]
        let labels: @Sendable (_ session: URLSession, _ maxPages: Int) async throws -> [HostedLabel]

        var testDescription: String { name }

        static let github = Host(
            name: "github", path: "/repos/octo/hello/labels",
            headers: { request, page, count, told in
                let next = page < count ? ["<\(request.link(setting: "page", to: String(page + 1)))>; rel=\"next\""] : []
                let last = told ? ["<\(request.link(setting: "page", to: String(count)))>; rel=\"last\""] : []
                return ["Link": (next + last).joined(separator: ", ")]
            },
            labels: { session, maxPages in
                var client = try GitHubClient(token: "histq-fake-github-token-0123456789", session: session)
                client.maxPages = maxPages
                return try await client.labels(in: HostedRepository(host: "github.com", owner: "octo", name: "hello"))
            })

        static let gitlab = Host(
            name: "gitlab", path: "/api/v4/projects/octo%2Fhello/labels",
            headers: { _, page, count, told in
                ["X-Next-Page": page < count ? String(page + 1) : ""].merging(
                    told ? ["X-Total-Pages": String(count)] : [:]) { $1 }
            },
            labels: { session, maxPages in
                var client = try GitLabClient(host: "git.example.com", session: session) { _ in "histq-fake-token-0123456789" }
                client.maxPages = maxPages
                return try await client.labels(in: HostedRepository(host: "git.example.com", path: ["octo", "hello"]))
            })
    }

    /// The labels read from a 6-page list, and each request's page and level.
    static func read(_ host: Host, told: Bool, maxPages: Int = 10) async throws
        -> (labels: [String], pages: [Int], levels: [Int])
    {
        let count = 6
        let server = PROpenServer { request in
            guard request.method == "GET", request.path == host.path else { return nil }
            let page = PROpenHosts.number(request.query("page"))
            return .init(
                headers: host.headers(request, page, count, told), body: #"[{"name": "l\#(page)", "color": "ffffff"}]"#)
        }
        let labels = try await host.labels(server.session, maxPages)
        #expect(server.unmatched.isEmpty, "\(host.name): \(server.unmatched)")
        let levels = server.levels.sorted { PROpenHosts.number($0.url.page) < PROpenHosts.number($1.url.page) }
        return (labels.map(\.name), levels.map { PROpenHosts.number($0.url.page) }, levels.map(\.level))
    }

    @Test("a page-numbered list loads pages 2… at most 4 at a time in page order, within maxPages, and one by one without the page count",
          arguments: [Host.github, Host.gitlab])
    func pagesAfterTheFirstInParallel(host: Host) async throws {
        let all = (1...6).map { "l\($0)" }

        let parallel = try await Self.read(host, told: true)
        #expect(parallel.labels == all)
        #expect(parallel.pages == [1, 2, 3, 4, 5, 6])
        #expect(parallel.levels == [1, 2, 2, 2, 2, 3], "page 1, then pages 2-5 together, then page 6")

        let capped = try await Self.read(host, told: true, maxPages: 3)
        #expect(capped.labels == ["l1", "l2", "l3"])
        #expect(capped.pages == [1, 2, 3])
        #expect(capped.levels == [1, 2, 2])

        let serial = try await Self.read(host, told: false)
        #expect(serial.labels == all)
        #expect(serial.pages == [1, 2, 3, 4, 5, 6])
        #expect(serial.levels == [1, 2, 3, 4, 5, 6])
    }
}

private extension URL {
    var page: String? {
        URLComponents(url: self, resolvingAgainstBaseURL: false)?.queryItems?.first { $0.name == "page" }?.value
    }
}
