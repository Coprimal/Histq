// The requests one pull request open makes, per host, at client level: the five clients served by canned answers
// (`PROpenServer`), no network.
//
// The call list (`PROpenMirror`) mirrors the app's PR page in App/GitHub/PRDetailView.swift: `PRDetailView.fetch`
// (its `async let` group, then its serial tail: `memberRoles`, `headBranchExists`) and the Parts `load` starts beside
// it (`fetchCommits`, `fetchFiles`, `fetchChecks`, then `fetchReports` and `pollMergeable`), with the same
// concurrency, the per-host flags of `PRPageLayout` (App/GitHub/PRPageLayout.swift, copied in `PROpenLayout`) and each
// client's own `capabilities`. Update `PROpenMirror` and `PROpenLayout` whenever the page's call set changes.
//
// As the app opens a pull request from its list: the client is warm (the open list and the token's user were read
// first, as the PR sidebar's lists do, so its memos know the pull request's head and the user), the list row gives
// the head commit (`rowSHA`, so the checks start with the others), and the pull request is open with its
// mergeability known (GitHub's `headBranchExists` is only asked for a merged one, `pollMergeable` only while the host
// has not computed it). The conversation lists (general comments, the activity or
// timeline, GitLab's discussions, Bitbucket's comments and activity, Data Center's activities) hold 6 entries at 2 a
// page, so each read of one takes 3 pages in the host's own paging (GitHub `Link` with `rel="last"`, GitLab
// `X-Next-Page` and `X-Total-Pages`, both as the hosts send them, so pages 2-3 load together; Bitbucket `next`, Data
// Center `isLastPage`/`nextPageStart`); Azure reads its threads in one answer (no paging); every other
// list fits one page; GitLab's GraphQL note states answer in one page, as the app's stub does.
//
// Depth is logical, never timed: the server answers in waves (it holds each request until none has come for
// `PROpenServer.quiet`, then answers every held one at once), so a request's level does not depend on the machine's
// speed. Each request's level is `1 + max(level of the requests that finished before it started)` (0 when none),
// from the server's start and finish order; `depth` is the highest level, `conversation-depth` the highest level
// among the requests finished when the `fetch` mirror returns (everything `fetch` awaits before it builds the page;
// the Parts' later waves are not answered yet then).
//
// It prints `pr-open <host> total=<n> distinct=<n> depth=<n> conversation-depth=<n>`, then one
// `pr-open-route <host> <METHOD> <route> count=<n> levels=<l,...>` line per route (sorted). It asserts that every
// request had a canned answer and every call succeeded, so a gap in the canned data can never hide requests, and
// (task 4.2) that GitLab, Bitbucket Cloud and Data Center read the diff once per open, for the Files part only (the
// page cuts the threads' hunks from it), so their `conversation-depth` is below the baseline's (`PROpenDiffRead`),
// and (task 5.1) that Bitbucket Cloud's comments, Data Center's activities and pull request, and Azure's threads and
// pull request are each read once per open, their reads sharing one in-flight load (`PROpenSharedReads`), as (task
// 5.2) GitLab's merge request, read by the pull request, its threads' heads and the checks. Every GET's 200 carries a
// weak `ETag`; with a cache key (task 5.4), a second open in a row reads no repository-wide list
// (`PROpenCachedLists`), and GitHub's and GitLab's reads are 304s (`not-modified=<n>` on the `pr-open` line).
import Foundation
import HistqCore
import Synchronization
import Testing

struct PROpenRequestTests {
    @Test("one pull request open: the requests per host, with their logical depth")
    func requestsPerHost() async throws {
        for host in PROpenHosts.all {
            let (lines, problems, requests, _) = try await PROpenRun.run(host)
            print(lines.joined(separator: "\n"))
            #expect(problems.isEmpty, "\(host.name): \(problems)")
            for route in PROpenSharedReads.all[host.name] ?? [] {
                let reads = requests.filter { PROpenSharedReads.isFirstRead($0, of: route) }.count
                #expect(reads == 1, "\(host.name): \(route) read \(reads) times per open")
            }
            guard let diff = PROpenDiffRead.all[host.name] else { continue }
            #expect(requests.count(where: diff.isRead) == 1, "\(host.name): one diff read per open")
            let depth = lines.first?.firstMatch(of: /conversation-depth=(\d+)/).flatMap { Int($0.output.1) }
            #expect(depth.map { $0 < diff.baselineConversationDepth } == true, "\(host.name): \(lines.first ?? "")")
        }
    }

    @Test("two opens in a row with the account's cache: the second open's reads are 304s or not made")
    func twoOpensInARow() async throws {
        for host in PROpenHosts.all {
            // A key of its own: the cache is process-wide.
            let key = HostingCacheKey(
                profileID: UUID(), account: HostingAccount(kind: .github, host: host.repository.host, login: "octo"))
            let (lines, problems, _, records) = try await PROpenRun.run(host, cacheKey: key, opens: 2)
            print(lines.joined(separator: "\n"))
            #expect(problems.isEmpty, "\(host.name): \(problems)")
            let (first, second) = (records[0], records[1])
            let lists = first.count { PROpenCachedLists.isRead($0) }
            #expect(second.count == first.count - lists, "\(host.name): kept lists not read again")
            #expect(!second.contains { PROpenCachedLists.isRead($0) }, "\(host.name)")
            #expect(second.count { $0.method != "GET" } == first.count { $0.method != "GET" }, "\(host.name)")
            let gets = second.filter { $0.method == "GET" }
            if PROpenCachedLists.etagHosts.contains(host.name) {
                #expect(gets.allSatisfy { $0.status == 304 }, "\(host.name): every read asked with its ETag")
            } else {
                #expect(!gets.contains { $0.status == 304 }, "\(host.name): sends no If-None-Match")
            }
        }
    }
}

/// What a second open does not read again: the repository-wide lists a client keeps for 5 minutes per account (task
/// 5.4) that an open reads (GitLab's project, users and labels), and Bitbucket Cloud's permission on the repository,
/// which its client remembers anyway (`myPermission(in:)`); and the hosts whose clients ask again with
/// `If-None-Match` (GitHub, GitLab).
enum PROpenCachedLists {
    static let routes: Set<String> = [
        "/api/v4/projects/:x", "/api/v4/projects/:x/users", "/api/v4/projects/:x/labels",
        "/2.0/user/workspaces/:x/permissions/repositories",
    ]
    static let etagHosts: Set<String> = ["github", "gitlab"]

    static func isRead(_ record: PROpenServer.Record) -> Bool {
        record.method == "GET" && routes.contains(PROpenRun.route(of: record.url))
    }
}

/// A host whose threads' hunks the page cuts from the Files part's diff (task 4.2): its diff route, read once per
/// open (a logical read: GitLab's `diffs` pages count once, by their first page, no `page` or `page=1`), and the
/// Phase 2 baseline's `conversation-depth`, when `reviewComments` also read the diff.
struct PROpenDiffRead: Sendable {
    let route: String
    let baselineConversationDepth: Int

    func isRead(_ request: PROpenServer.Request) -> Bool {
        let page = request.query("page")
        return request.method == "GET" && PROpenRun.route(of: request.url) == route && (page == nil || page == "1")
    }

    static let all: [String: PROpenDiffRead] = [
        "gitlab": .init(route: "/api/v4/projects/:x/merge_requests/:x/diffs", baselineConversationDepth: 5),
        "bitbucket": .init(route: "/2.0/repositories/:x/:x/pullrequests/:x/diff", baselineConversationDepth: 4),
        "bbdc": .init(
            route: "/rest/api/latest/projects/:x/repos/:x/pull-requests/:x.diff", baselineConversationDepth: 4),
    ]
}

/// The lists every caller of one open shares (task 5.1; GitLab's merge request, task 5.2), per host: each is read once per open, a logical read (its
/// first page: no `page` or `page=1`, no `start` or `start=0`; the later pages follow from it).
enum PROpenSharedReads {
    static let all: [String: [String]] = [
        "gitlab": ["/api/v4/projects/:x/merge_requests/:x"],
        "bitbucket": ["/2.0/repositories/:x/:x/pullrequests/:x/comments"],
        "bbdc": [
            "/rest/api/latest/projects/:x/repos/:x/pull-requests/:x/activities",
            "/rest/api/latest/projects/:x/repos/:x/pull-requests/:x",
        ],
        "azure": [
            "/:x/:x/_apis/git/repositories/:x/pullrequests/:x/threads",
            "/:x/:x/_apis/git/repositories/:x/pullrequests/:x",
        ],
    ]

    static func isFirstRead(_ request: PROpenServer.Request, of route: String) -> Bool {
        let page = request.query("page")
        let start = request.query("start")
        return request.method == "GET" && PROpenRun.route(of: request.url) == route && (page == nil || page == "1")
            && (start == nil || start == "0")
    }
}

// MARK: - The page's call list

/// `PRPageLayout`'s flags `fetch` reads, per host.
struct PROpenLayout: Sendable {
    enum Flag: Sendable {
        case activity, timelineEvents, commentsCard, reactionBar, descriptionReactions, mergeBoxes, sidebar
        case bitbucketSidebar, mergeChecksInMergeArea, githubSidebar, roleBadges, githubMergeBox
    }

    let flags: Set<Flag>

    func has(_ flag: Flag) -> Bool { flags.contains(flag) }

    static let gitlab = PROpenLayout(flags: [.reactionBar, .mergeBoxes, .activity, .sidebar, .roleBadges])
    static let github = PROpenLayout(flags: [
        .roleBadges, .descriptionReactions, .timelineEvents, .githubMergeBox, .githubSidebar, .commentsCard,
    ])
    static let bitbucket = PROpenLayout(flags: [.activity, .commentsCard, .bitbucketSidebar])
    static let bitbucketDataCenter = PROpenLayout(flags: [.activity, .commentsCard, .bitbucketSidebar])
    static let azureDevOps = PROpenLayout(flags: [.activity, .commentsCard, .mergeChecksInMergeArea])
}

/// Each call's failure, by name (`fetch`'s `part`, which turns a failure into a missing part).
final class PROpenFailures: Sendable {
    let list = Mutex<[String]>([])

    func part<T>(_ name: String, _ read: () async throws -> T) async -> T? {
        do {
            return try await read()
        } catch {
            list.withLock { $0.append("\(name): \(error)") }
            return nil
        }
    }
}

/// `PRDetailView.load` and `PRDetailView.fetch`, their requests only (no page is built).
enum PROpenMirror {
    /// `load`: the Parts beside `fetch`, then the checks of another head and the reports once it returned.
    static func open(
        _ client: any HostingProvider, _ repository: HostedRepository, number: Int, rowSHA: String?,
        layout: PROpenLayout, failures: PROpenFailures, server: PROpenServer
    ) async {
        let diffsLocally = client.kind == .azureDevOps
        @Sendable func commits() async {
            _ = await failures.part("pullRequestCommits") {
                try await client.pullRequestCommits(number, in: repository)
            }
        }
        @Sendable func files() async {
            _ = await failures.part("pullRequestFiles") { try await client.pullRequestFiles(number, in: repository) }
        }
        @Sendable func checks(_ sha: String) async {
            _ = await failures.part("checkRuns") { try await client.checkRuns(for: sha, in: repository) }
        }
        await withTaskGroup(of: Void.self) { group in
            group.addTask { await commits() }
            if !diffsLocally { group.addTask { await files() } }
            if let rowSHA { group.addTask { await checks(rowSHA) } }
            async let fetched = fetch(client, repository, number: number, layout: layout, failures: failures)
            let pull = await fetched
            server.markConversation()
            guard let pull else { return }
            let sha = pull.head.sha
            if sha != rowSHA { group.addTask { await checks(sha) } }
            if layout.has(.bitbucketSidebar), client.capabilities.contains(.reports) {
                group.addTask {
                    _ = await failures.part("reports") { try await client.reports(commit: sha, in: repository) }
                }
            }
            // Azure: its file list only while its merge is not computed; else a local git diff (no request).
            if diffsLocally, pull.head.sha.isEmpty || pull.base.sha.isEmpty { group.addTask { await files() } }
            // `pollMergeable`: GitHub and GitLab read an open pull request again (up to 3 times, 1, 2 and 3 s apart)
            // while its mergeability is not computed. Not taken here: the canned pull requests say it.
            if [.github, .gitlab].contains(client.kind), pull.state == "open", pull.mergeable == nil {
                group.addTask {
                    for _ in 0..<3 {
                        let again = await failures.part("pullRequest") {
                            try await client.pullRequest(number, in: repository)
                        }
                        guard again?.mergeable == nil else { return }
                    }
                }
            }
        }
    }

    /// `fetch`: the `async let` group, then the serial tail.
    static func fetch(
        _ client: any HostingProvider, _ repository: HostedRepository, number: Int, layout: PROpenLayout,
        failures: PROpenFailures
    ) async -> HostedPullRequest? {
        let capabilities = client.capabilities
        async let pullRequest = failures.part("pullRequest") { try await client.pullRequest(number, in: repository) }
        async let comments = failures.part("comments") {
            try await client.comments(on: .pullRequest(number), in: repository)
        }
        let readsEvents = (layout.has(.activity) || layout.has(.timelineEvents))
            && capabilities.contains(.timelineEvents)
        async let events: [HostedTimelineEvent]? = !readsEvents ? nil : await failures.part("timelineEvents") {
            try await client.timelineEvents(of: .pullRequest(number), in: repository)
        }
        async let reviews = failures.part("reviews") { try await client.reviews(of: number, in: repository) }
        async let reviewComments = failures.part("reviewComments") {
            try await client.reviewComments(of: number, in: repository)
        }
        async let threadStates = failures.part("reviewThreadStates") {
            try await client.reviewThreadStates(of: number, in: repository)
        }
        let asksViewer = !capabilities.isDisjoint(with: [.unapprove, .generalReplies]) || layout.has(.commentsCard)
        async let viewer: HostedUser? = !asksViewer ? nil : await failures.part("currentUser") {
            try await client.currentUser()
        }
        let showsReactions = layout.has(.reactionBar) || layout.has(.descriptionReactions)
        let barKinds = showsReactions && capabilities.contains(.itemReactions) ? client.reactionKinds : []
        async let itemReactions: [HostedReaction]? = barKinds.isEmpty ? nil : await failures.part("itemReactions") {
            try await client.itemReactions(of: .pullRequest(number), in: repository)
        }
        let boxes = layout.has(.mergeBoxes)
        async let approvals: HostedApprovals? = !boxes ? nil : await failures.part("approvals") {
            try await client.approvals(of: number, in: repository)
        }
        async let repositoryInfo: HostedRepositoryInfo? = !boxes ? nil : await failures.part("repositoryInfo") {
            try await client.repositoryInfo(repository)
        }
        let sidebar = layout.has(.sidebar)
        let asksCandidates = boxes && capabilities.contains(.reviewRequests)
            || sidebar && !capabilities.isDisjoint(with: [.reviewRequests, .assignees])
        async let candidates: [HostedUser]? = !asksCandidates ? nil : await failures.part("assignableUsers") {
            try await client.assignableUsers(in: repository)
        }
        let asksLabels = sidebar && capabilities.contains(.labels)
        async let labelChoices: [HostedLabel]? = !asksLabels ? nil : await failures.part("labels") {
            try await client.labels(in: repository)
        }
        let bitbucketSide = layout.has(.bitbucketSidebar)
        async let tasks: [HostedTask]? = !(bitbucketSide && capabilities.contains(.tasks)) ? nil
            : await failures.part("tasks") { try await client.tasks(of: number, in: repository) }
        async let mergeChecks: [HostedMergeCheck]? = !((bitbucketSide || layout.has(.mergeChecksInMergeArea))
            && capabilities.contains(.mergeChecks)) ? nil
            : await failures.part("mergeChecks") { try await client.mergeChecks(of: number, in: repository) }
        let asksExtras = layout.has(.githubSidebar) && capabilities.contains(.pullRequestExtras)
        async let extras: HostedPullRequestExtras? = !asksExtras ? nil : await failures.part("pullRequestExtras") {
            try await client.pullRequestExtras(number, in: repository)
        }
        // Every host's layout is its own (none is `PRPageLayout.default`).
        let readsPending = capabilities.contains(.pendingReviews)
        async let pending: HostedPendingReview? = !readsPending ? nil : await failures.part("pendingReview") {
            try await client.pendingReview(of: number, in: repository)
        }
        guard let pull = await pullRequest, let comments = await comments, await reviews != nil else { return nil }
        _ = await pending
        let published = await reviewComments ?? []
        _ = await threadStates
        let viewerUser = await viewer
        if layout.has(.roleBadges) {
            let users = [pull.user, viewerUser] + comments.map(\.user) + published.map(\.user)
            _ = await failures.part("memberRoles") {
                try await client.memberRoles(of: users.compactMap { $0?.id }, in: repository)
            }
        }
        _ = await events
        let merged = pull.mergedAt != nil || pull.merged == true
        let sameRepository = pull.head.label != nil
            && pull.head.label?.split(separator: ":").first == pull.base.label?.split(separator: ":").first
        let readsBranch = layout.has(.githubMergeBox) && capabilities.contains(.deleteHeadBranch) && merged
            && sameRepository && pull.viewerCanPush == true && pull.head.ref != pull.base.ref
        if readsBranch {
            _ = await failures.part("headBranchExists") {
                try await client.headBranchExists(pull.head.ref, in: repository)
            }
        }
        _ = await (itemReactions, approvals, repositoryInfo, candidates, labelChoices)
        _ = await (extras, tasks, mergeChecks)
        return pull
    }
}

// MARK: - Run and report

/// One host: its client on the server's session, its repository, pull request and canned answers.
struct PROpenHost: Sendable {
    let name: String
    let layout: PROpenLayout
    let repository: HostedRepository
    let number: Int
    /// The list row's head commit, the pull request's head.
    let head: String
    let routes: @Sendable (PROpenServer.Request) -> PROpenServer.Reply?
    /// The host's client on `session`, keeping its entries in `HostingCache` under the key when one is given.
    let client: @Sendable (_ session: URLSession, _ cacheKey: HostingCacheKey?) throws -> any HostingProvider
}

enum PROpenRun {
    /// The host's report lines, and what went wrong (a request with no canned answer, a failed call), for `opens`
    /// opens in a row of one client (with `cacheKey`, it keeps the account's entries in `HostingCache`): the first
    /// open's requests, and each open's records. After the first, each open's lines name the host `<name>/<open>`.
    static func run(_ host: PROpenHost, cacheKey: HostingCacheKey? = nil, opens: Int = 1) async throws
        -> (lines: [String], problems: [String], requests: [PROpenServer.Request], records: [[PROpenServer.Record]])
    {
        let server = PROpenServer(routes: host.routes)
        let client = try host.client(server.session, cacheKey)
        let failures = PROpenFailures()
        // Warm, as after the PR sidebar's lists: the open list and the token's user.
        _ = await failures.part("prime pullRequests") {
            try await client.pullRequests(in: host.repository, state: .open)
        }
        _ = await failures.part("prime currentUser") { try await client.currentUser() }
        var lines: [String] = []
        var requests: [PROpenServer.Request] = []
        var records: [[PROpenServer.Record]] = []
        for open in 1...opens {
            server.reset()
            await PROpenMirror.open(
                client, host.repository, number: host.number, rowSHA: host.head, layout: host.layout,
                failures: failures, server: server)
            lines += server.report(open == 1 ? host.name : "\(host.name)/\(open)")
            if open == 1 { requests = server.requests }
            records.append(server.records)
        }
        return (lines, server.unmatched + failures.list.withLock { $0 }, requests, records)
    }

    /// The API words a route keeps, as the app's `http` timing lines (`AppState.route(of:)`); every other segment,
    /// and every segment before Azure's `_apis`, is `:x`, and a masked segment keeps a `.diff` suffix (Bitbucket
    /// Data Center's `pull-requests/7.diff` is `:x.diff`, apart from the pull request read), as the app's route does.
    /// The canned names here are never API words, so of the app's positional rules only Data Center's build status
    /// differs: `commits/stats/:x` here, `commits/:x/:x` in the app.
    static let routeWords: Set<String> = [
        "api", "v3", "v4", "rest", "latest", "1.0", "2.0", "graphql", "_apis", "search", "user", "users", "repos",
        "repositories", "repository", "projects", "workspaces", "teams", "orgs", "groups", "members", "accounts",
        "profile", "profiles", "pulls", "pullrequests", "pullrequest", "pull-requests", "merge_requests", "issues",
        "comments", "replies",
        "reviews", "requested_reviewers", "reviewers", "files", "diff", "diffs", "diffstat", "changes", "iterations",
        "threads", "commits", "commit", "timeline", "events", "activity", "activities", "discussions", "notes",
        "draft_notes", "bulk_publish", "suggestions", "apply", "batch_apply", "approvals", "approve", "unapprove",
        "rebase", "merge", "update-branch", "decline", "reopen", "request-changes", "resolve", "labels", "assignees",
        "collaborators", "participants", "reactions", "award_emoji", "likes", "statuses", "checks", "check-runs",
        "check_suites", "reports", "mergeability", "tasks", "task-status", "blocker-comments", "settings",
        "permission", "permissions", "branches", "default-branch", "dashboard", "application-properties",
        "build-status", "branch-utils", "stats", "git", "ref", "refs", "heads", "all", "policy", "evaluations",
        "configurations", "resource_label_events", "resource_milestone_events", "resource_state_events", "src", "raw",
    ]

    static func route(of url: URL) -> String {
        let segments = url.path(percentEncoded: true).split(separator: "/").map(String.init)
        let apis = segments.lastIndex(of: "_apis") ?? 0
        return "/" + segments.enumerated()
            .map { index, segment in
                index >= apis && routeWords.contains(segment) ? segment : segment.hasSuffix(".diff") ? ":x.diff" : ":x"
            }
            .joined(separator: "/")
    }
}

// MARK: - The server

/// Answers every request of its own session from `routes`, in waves: a request is held until none has come for
/// `quiet`, then every held one is answered at once (each finish stamped before any answer goes out). Records each
/// request's method, URL, start and finish in one order.
final class PROpenServer: Sendable {
    struct Reply: Sendable {
        var status = 200
        var headers: [String: String] = [:]
        var body: String
    }

    struct Request: Sendable {
        let method: String
        let url: URL
        let body: Data?
        /// The request's headers (`If-None-Match`, `Authorization`).
        var headers: [String: String] = [:]

        var path: String { url.path(percentEncoded: true) }

        func query(_ name: String) -> String? {
            URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems?.first { $0.name == name }?.value
        }

        /// The GraphQL operation's name (`query NoteStates(…)` → `NoteStates`).
        var operation: String? {
            guard let body, let json = try? JSONSerialization.jsonObject(with: body) as? [String: Any],
                  let query = json["query"] as? String,
                  let match = query.firstMatch(of: /(?:query|mutation)\s+(\w+)/)
            else { return nil }
            return String(match.output.1)
        }

        /// `url` with query item `name` set to `value`.
        func link(setting name: String, to value: String) -> String {
            var components = URLComponents(url: url, resolvingAgainstBaseURL: false)!
            components.percentEncodedQueryItems = (components.percentEncodedQueryItems ?? []).filter { $0.name != name }
                + [URLQueryItem(name: name, value: value)]
            return components.url!.absoluteString
        }
    }

    struct Record: Sendable {
        let method: String
        let url: URL
        let start: Int
        var finish: Int?
        /// The answer's status, once answered.
        var status: Int?
    }

    private struct State {
        var clock = 0
        var records: [Record] = []
        var requests: [Request] = []
        var held: [(record: Int, request: PROpenProtocol, reply: Reply)] = []
        var arrivals = 0
        var unmatched: [String] = []
        var conversationEnd: Int?
    }

    /// How long no new request must come before a wave is answered.
    static let quiet: DispatchTimeInterval = .milliseconds(200)

    let id = UUID().uuidString
    let session: URLSession
    let routes: @Sendable (Request) -> Reply?
    private let state = Mutex(State())

    init(routes: @escaping @Sendable (Request) -> Reply?) {
        self.routes = routes
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [PROpenProtocol.self]
        configuration.httpAdditionalHeaders = [PROpenProtocol.serverHeader: id]
        configuration.httpMaximumConnectionsPerHost = 64
        session = URLSession(configuration: configuration)
        // Kept for the whole test run, as `StubServer`'s: removing it would race late callbacks.
        PROpenProtocol.servers.withLock { $0[id] = self }
    }

    var unmatched: [String] { state.withLock { $0.unmatched } }

    /// The requests since the last `reset`, in arrival order.
    var requests: [Request] { state.withLock { $0.requests } }

    /// The records since the last `reset` (method, URL, answer status), in arrival order.
    var records: [Record] { state.withLock { $0.records } }

    fileprivate func arrive(_ request: Request, from loader: PROpenProtocol) {
        let reply = Self.withETag(routes(request), for: request)
        let arrival = state.withLock { state -> Int in
            state.records.append(Record(method: request.method, url: request.url, start: state.clock))
            state.requests.append(request)
            state.clock += 1
            if reply == nil { state.unmatched.append("no canned answer: \(request.method) \(request.path)") }
            state.held.append((state.records.count - 1, loader, reply ?? Reply(status: 404, body: "{}")))
            state.arrivals += 1
            return state.arrivals
        }
        DispatchQueue.global().asyncAfter(deadline: .now() + Self.quiet) { [self] in release(after: arrival) }
    }

    /// A GET's 200 with an `ETag` (weak, as GitHub's and GitLab's, from its body), or a 304 without a body or paging
    /// headers when the request's `If-None-Match` is that `ETag`. Clients without a cache key never send one.
    private static func withETag(_ reply: Reply?, for request: Request) -> Reply? {
        guard var reply, request.method == "GET", reply.status == 200 else { return reply }
        let etag = "W/\"\(reply.body.hashValue)\""
        guard request.headers["If-None-Match"] != etag else { return Reply(status: 304, headers: ["ETag": etag], body: "") }
        reply.headers["ETag"] = etag
        return reply
    }

    /// Answers the held requests when no request came since arrival number `arrival`.
    private func release(after arrival: Int) {
        let wave = state.withLock { state -> [(PROpenProtocol, Reply)] in
            guard state.arrivals == arrival, !state.held.isEmpty else { return [] }
            let wave = state.held
            state.held = []
            for entry in wave {
                state.records[entry.record].finish = state.clock
                state.records[entry.record].status = entry.reply.status
                state.clock += 1
            }
            return wave.map { ($0.request, $0.reply) }
        }
        for (loader, reply) in wave { loader.answer(reply) }
    }

    /// `fetch` returned: what finished by now is what it awaited.
    func markConversation() {
        state.withLock { $0.conversationEnd = $0.clock }
    }

    /// Forgets the requests so far (the warm-up's).
    func reset() {
        state.withLock { state in
            state.records = []
            state.requests = []
            state.conversationEnd = nil
        }
    }

    /// Each request's URL and logical level, in arrival order.
    var levels: [(url: URL, level: Int)] {
        let records = state.withLock { $0.records }
        return zip(records, Self.levels(of: records)).map { ($0.url, $1) }
    }

    /// Each record's level: 1 + the highest level of the records that finished before it started.
    private static func levels(of records: [Record]) -> [Int] {
        var levels: [Int] = []
        for record in records {
            let before = records.indices.filter { index in
                index < levels.count && records[index].finish.map { $0 < record.start } == true
            }
            levels.append(1 + (before.map { levels[$0] }.max() ?? 0))
        }
        return levels
    }

    func report(_ host: String) -> [String] {
        let (records, end) = state.withLock { ($0.records, $0.conversationEnd) }
        let levels = Self.levels(of: records)
        let conversation = records.indices
            .filter { index in records[index].finish.map { $0 < (end ?? -1) } == true }
            .map { levels[$0] }.max() ?? 0
        var routes: [String: [Int]] = [:]
        for (index, record) in records.enumerated() {
            routes[record.method + " " + PROpenRun.route(of: record.url), default: []].append(levels[index])
        }
        let head = "pr-open \(host) total=\(records.count) distinct=\(routes.count) depth=\(levels.max() ?? 0) "
            + "conversation-depth=\(conversation) not-modified=\(records.count { $0.status == 304 })"
        return [head] + routes.keys.sorted().map { route in
            let found = routes[route] ?? []
            let shown = Array(Set(found)).sorted().map(String.init).joined(separator: ",")
            return "pr-open-route \(host) \(route) count=\(found.count) levels=\(shown)"
        }
    }
}

/// Hands each request of a `PROpenServer` session to that server (found by a header the session adds), which
/// answers it later from another queue.
final class PROpenProtocol: URLProtocol, @unchecked Sendable {
    static let serverHeader = "X-Histq-PROpen"
    static let servers = Mutex<[String: PROpenServer]>([:])

    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    override func stopLoading() {}

    override func startLoading() {
        let id = request.value(forHTTPHeaderField: Self.serverHeader) ?? ""
        guard let server = Self.servers.withLock({ $0[id] }), let url = request.url else {
            client?.urlProtocol(self, didFailWithError: URLError(.unsupportedURL))
            return
        }
        let body = request.httpBody ?? request.httpBodyStream.map(Self.read)
        server.arrive(
            .init(method: request.httpMethod ?? "GET", url: url, body: body, headers: request.allHTTPHeaderFields ?? [:]),
            from: self)
    }

    func answer(_ reply: PROpenServer.Reply) {
        guard let url = request.url,
              let response = HTTPURLResponse(
                url: url, statusCode: reply.status, httpVersion: "HTTP/1.1", headerFields: reply.headers)
        else { return }
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        client?.urlProtocol(self, didLoad: Data(reply.body.utf8))
        client?.urlProtocolDidFinishLoading(self)
    }

    private static func read(_ stream: InputStream) -> Data {
        stream.open()
        defer { stream.close() }
        var data = Data()
        var buffer = [UInt8](repeating: 0, count: 4096)
        while stream.hasBytesAvailable {
            let count = stream.read(&buffer, maxLength: buffer.count)
            guard count > 0 else { break }
            data.append(buffer, count: count)
        }
        return data
    }
}

// MARK: - Canned answers

enum PROpenHosts {
    static let all = [github, gitlab, bitbucket, bitbucketDataCenter, azureDevOps]

    static let token = "histq-fake-token-0123456789"
    static let head = "1111111111111111111111111111111111111111"
    static let base = "2222222222222222222222222222222222222222"
    static let date = "2026-11-01T10:00:00Z"
    /// Entries per page of a paged list; the conversation lists hold 3 pages of them.
    static let pageSize = 2
    static let listLength = 6
    static let patch = #"@@ -1 +1 @@\n-a\n+b"#

    /// `items`' page `page` (from 1), and whether another follows.
    static func page(_ items: [String], _ page: Int) -> (body: String, more: Bool) {
        let start = min(max(page - 1, 0) * pageSize, items.count)
        let end = min(start + pageSize, items.count)
        return ("[" + items[start..<end].joined(separator: ", ") + "]", end < items.count)
    }

    static func number(_ text: String?) -> Int { text.flatMap { Int($0) } ?? 1 }

    /// How many pages `items` takes.
    static func pages(_ items: [String]) -> Int { max((items.count + pageSize - 1) / pageSize, 1) }

    // MARK: GitHub

    static let github: PROpenHost = {
        let user = #"{"id": 1, "login": "octo", "avatar_url": "https://avatars.example/u/1"}"#
        let pull = """
            {"id": 7, "number": 7, "title": "Add feature", "state": "open", "draft": false, "merged": false,
             "mergeable": true, "html_url": "https://github.com/octo/hello/pull/7", "user": \(user),
             "head": {"label": "octo:feature", "ref": "feature", "sha": "\(head)"},
             "base": {"label": "octo:main", "ref": "main", "sha": "\(base)", "repo": {"permissions": {"push": true}}},
             "body": "Hi", "body_html": "<p>Hi</p>", "created_at": "\(date)", "labels": []}
            """
        let comments = (1...listLength).map { index in
            """
            {"id": \(100 + index), "node_id": "IC_\(index)", "user": \(user), "body": "c", "body_html": "<p>c</p>",
             "created_at": "\(date)", "html_url": "https://github.com/octo/hello/pull/7#c\(index)",
             "author_association": "OWNER"}
            """
        }
        let timeline = (1...listLength).map { index in
            #"{"event": "labeled", "id": \#(200 + index), "actor": \#(user), "created_at": "\#(date)", "label": {"name": "bug", "color": "ffffff"}}"#
        }
        let reviewComments = [
            #"{"id": 401, "node_id": "PRRC_1", "pull_request_review_id": 300, "path": "a.txt", "line": 1, "original_line": 1, "side": "RIGHT", "diff_hunk": "\#(patch)", "body": "r", "body_html": "<p>r</p>", "user": \#(user), "created_at": "\#(date)"}"#,
            #"{"id": 402, "node_id": "PRRC_2", "pull_request_review_id": 300, "in_reply_to_id": 401, "path": "a.txt", "line": 1, "original_line": 1, "side": "RIGHT", "diff_hunk": "\#(patch)", "body": "r", "body_html": "<p>r</p>", "user": \#(user), "created_at": "\#(date)"}"#,
        ]
        let graphQL: [String: String] = [
            "ReviewThreadStates": #"{"data": {"repository": {"pullRequest": {"reviewThreads": {"nodes": [{"id": "T1", "isResolved": false, "isOutdated": false, "viewerCanResolve": true, "viewerCanUnresolve": false, "comments": {"nodes": [{"fullDatabaseId": "401"}]}}], "pageInfo": {"hasNextPage": false, "endCursor": null}}}}}}"#,
            "CommentViewerStates": #"{"data": {"nodes": []}}"#,
            "ReadPendingReview": #"{"data": {"repository": {"pullRequest": {"id": "PR_7", "reviews": {"nodes": []}}}}}"#,
            "PullRequestExtras": #"{"data": {"repository": {"pullRequest": {"closingIssuesReferences": {"nodes": []}}}}}"#,
            "ItemProjects": #"{"data": {"repository": {"issueOrPullRequest": {"projectItems": {"totalCount": 0, "nodes": []}}}}}"#,
            "ItemProjectCount": #"{"data": {"repository": {"issueOrPullRequest": {"projectItems": {"totalCount": 0}}}}}"#,
            "ItemReactions": #"{"data": {"repository": {"issueOrPullRequest": {"__typename": "PullRequest", "id": "PR_7", "reactionGroups": []}}}}"#,
        ]
        @Sendable func paged(_ request: PROpenServer.Request, _ items: [String]) -> PROpenServer.Reply {
            let index = number(request.query("page"))
            let (body, more) = page(items, index)
            let next = more ? ["<\(request.link(setting: "page", to: String(index + 1)))>; rel=\"next\""] : []
            let last = "<\(request.link(setting: "page", to: String(pages(items))))>; rel=\"last\""
            return .init(headers: ["Link": (next + [last]).joined(separator: ", ")], body: body)
        }
        let repo = "/repos/octo/hello"
        return PROpenHost(
            name: "github", layout: .github, repository: HostedRepository(host: "github.com", owner: "octo", name: "hello"),
            number: 7, head: head,
            routes: { request in
                switch (request.method, request.path) {
                case ("POST", "/graphql"): return request.operation.flatMap { graphQL[$0] }.map { .init(body: $0) }
                case ("GET", "/user"): return .init(body: user)
                case ("GET", repo + "/pulls"): return .init(body: "[\(pull)]")
                case ("GET", repo + "/pulls/7"): return .init(body: pull)
                case ("GET", repo + "/issues/7/comments"): return paged(request, comments)
                case ("GET", repo + "/issues/7/timeline"): return paged(request, timeline)
                case ("GET", repo + "/pulls/7/reviews"):
                    return .init(body: #"[{"id": 300, "user": \#(user), "state": "COMMENTED", "body": "", "submitted_at": "\#(date)", "author_association": "OWNER"}]"#)
                case ("GET", repo + "/pulls/7/comments"): return paged(request, reviewComments)
                case ("GET", repo + "/pulls/7/commits"):
                    return .init(body: #"[{"sha": "\#(head)", "html_url": "https://github.com/octo/hello/commit/1", "commit": {"message": "m", "author": {"name": "n", "email": "n@example.com", "date": "\#(date)"}}, "author": \#(user)}]"#)
                case ("GET", repo + "/pulls/7/files"):
                    return .init(body: #"[{"filename": "a.txt", "status": "modified", "additions": 1, "deletions": 1, "patch": "\#(patch)"}]"#)
                case ("GET", repo + "/commits/\(head)/check-runs"):
                    return .init(body: #"{"total_count": 1, "check_runs": [{"id": 9, "name": "ci", "status": "completed", "conclusion": "success", "started_at": "\#(date)", "completed_at": "\#(date)"}]}"#)
                default: return nil
                }
            },
            client: { session, cacheKey in
                try GitHubClient(token: "histq-fake-github-token-0123456789", session: session, cacheKey: cacheKey)
            })
    }()

    // MARK: GitLab

    static let gitlab: PROpenHost = {
        @Sendable func user(_ id: Int) -> String {
            #"{"id": \#(id), "username": "u\#(id)", "name": "User \#(id)", "avatar_url": "https://git.example.com/a/\#(id).png", "web_url": "https://git.example.com/u\#(id)"}"#
        }
        let mergeRequest = """
            {"id": 9007, "iid": 7, "title": "Add feature", "state": "opened",
             "web_url": "https://git.example.com/octo/hello/-/merge_requests/7", "source_branch": "feature",
             "target_branch": "main", "sha": "\(head)", "source_project_id": 1, "target_project_id": 1,
             "detailed_merge_status": "mergeable",
             "author": \(user(1)), "description": "Hi", "description_html": "<p>Hi</p>", "created_at": "\(date)",
             "diff_refs": {"base_sha": "\(base)", "head_sha": "\(head)", "start_sha": "\(base)"}}
            """
        @Sendable func note(_ id: Int, type: String?, system: Bool = false, diff: Bool = false) -> String {
            let position = !diff ? "" : """
                , "position": {"base_sha": "\(base)", "start_sha": "\(base)", "head_sha": "\(head)",
                 "old_path": "a.txt", "new_path": "a.txt", "new_line": 1, "position_type": "text"}
                """
            return """
                {"id": \(id), "type": \(type.map { "\"\($0)\"" } ?? "null"), "body": "note \(id)",
                 "author": \(user(id % 2 + 1)), "created_at": "\(date)", "system": \(system),
                 "resolvable": \(diff), "resolved": false\(position)}
                """
        }
        @Sendable func discussion(_ id: Int, individual: Bool, _ notes: [String]) -> String {
            #"{"id": "d\#(id)", "individual_note": \#(individual), "notes": [\#(notes.joined(separator: ", "))]}"#
        }
        let discussions = [
            discussion(1, individual: true, [note(101, type: nil)]),
            discussion(2, individual: false, [note(201, type: "DiffNote", diff: true), note(202, type: "DiffNote", diff: true)]),
            discussion(3, individual: true, [note(301, type: nil, system: true)]),
            discussion(4, individual: true, [note(401, type: nil)]),
            discussion(5, individual: false, [note(501, type: "DiscussionNote"), note(502, type: "DiscussionNote")]),
            discussion(6, individual: true, [note(601, type: nil)]),
        ]
        let noteStates = """
            {"data": {"project": {"mergeRequest": {"id": "gid://gitlab/MergeRequest/9007", "awardEmoji": {"nodes": []},
             "discussions": {"nodes": [], "pageInfo": {"hasNextPage": false, "endCursor": null}}}}}}
            """
        @Sendable func paged(_ request: PROpenServer.Request, _ items: [String]) -> PROpenServer.Reply {
            let index = number(request.query("page"))
            let (body, more) = page(items, index)
            return .init(
                headers: ["X-Next-Page": more ? String(index + 1) : "", "X-Total-Pages": String(pages(items))], body: body)
        }
        let project = "/api/v4/projects/octo%2Fhello"
        let mr = project + "/merge_requests/7"
        return PROpenHost(
            name: "gitlab", layout: .gitlab, repository: HostedRepository(host: "git.example.com", path: ["octo", "hello"]),
            number: 7, head: head,
            routes: { request in
                switch (request.method, request.path) {
                case ("POST", "/api/graphql"): return request.operation == "NoteStates" ? .init(body: noteStates) : nil
                case ("GET", "/api/v4/user"): return .init(body: user(1))
                case ("GET", project):
                    return .init(body: #"{"id": 1, "name": "hello", "path_with_namespace": "octo/hello", "default_branch": "main", "merge_method": "merge"}"#)
                case ("GET", project + "/merge_requests"): return .init(body: "[\(mergeRequest)]")
                case ("GET", project + "/users"): return .init(body: "[\(user(1)), \(user(2))]")
                case ("GET", project + "/labels"): return .init(body: ##"[{"name": "bug", "color": "#ff0000"}]"##)
                case ("GET", project + "/members/all"):
                    return .init(body: #"[{"id": 1, "username": "u1", "access_level": 40}, {"id": 2, "username": "u2", "access_level": 30}]"#)
                case ("GET", project + "/repository/commits/\(head)/statuses"):
                    return .init(body: #"[{"id": 5, "name": "ci", "status": "success"}]"#)
                case ("GET", mr): return .init(body: mergeRequest)
                case ("GET", mr + "/discussions"): return paged(request, discussions)
                case ("GET", mr + "/approvals"):
                    return .init(body: #"{"approvals_required": 1, "approvals_left": 1, "approved_by": [], "user_can_approve": true, "user_has_approved": false}"#)
                case ("GET", mr + "/reviewers"), ("GET", mr + "/draft_notes"), ("GET", mr + "/resource_state_events"),
                     ("GET", mr + "/resource_label_events"), ("GET", mr + "/resource_milestone_events"):
                    return .init(body: "[]")
                case ("GET", mr + "/commits"):
                    return .init(body: #"[{"id": "\#(head)", "title": "m", "message": "m", "author_name": "n", "author_email": "n@example.com", "authored_date": "\#(date)", "web_url": "https://git.example.com/c/1"}]"#)
                case ("GET", mr + "/diffs"):
                    return .init(body: #"[{"old_path": "a.txt", "new_path": "a.txt", "diff": "\#(patch)", "new_file": false, "renamed_file": false, "deleted_file": false}]"#)
                default: return nil
                }
            },
            client: { session, cacheKey in
                try GitLabClient(host: "git.example.com", session: session, cacheKey: cacheKey) { _ in token }
            })
    }()

    // MARK: Bitbucket Cloud

    static let bitbucket: PROpenHost = {
        @Sendable func account(_ id: Int) -> String {
            #"{"uuid": "{u\#(id)}", "display_name": "User \#(id)", "nickname": "u\#(id)", "links": {"avatar": {"href": "https://avatar.example/\#(id).png"}}}"#
        }
        let pull = """
            {"id": 7, "title": "Add feature", "state": "OPEN", "draft": false, "author": \(account(1)),
             "summary": {"raw": "Hi", "markup": "markdown", "html": "<p>Hi</p>"},
             "source": {"branch": {"name": "feature"}, "commit": {"hash": "\(head)"},
                        "repository": {"uuid": "{r1}", "full_name": "ws/hello"}},
             "destination": {"branch": {"name": "main", "merge_strategies": ["merge_commit", "squash"]},
                             "commit": {"hash": "\(base)"}, "repository": {"uuid": "{r1}", "full_name": "ws/hello"}},
             "reviewers": [\(account(2))],
             "participants": [{"user": \(account(2)), "role": "REVIEWER", "approved": true, "state": "approved",
                               "participated_on": "2026-11-03T10:00:00+00:00"}],
             "comment_count": 6, "created_on": "2026-11-01T10:00:00+00:00", "updated_on": "2026-11-02T10:00:00+00:00",
             "links": {"html": {"href": "https://bitbucket.org/ws/hello/pull-requests/7"}}}
            """
        let comments = (1...listLength).map { index in
            let place = switch index {
            case 3: #", "inline": {"path": "a.txt", "to": 1}"#
            case 4: #", "parent": {"id": 3}, "inline": {"path": "a.txt", "to": 1}"#
            default: ""
            }
            return """
                {"id": \(index), "content": {"raw": "c", "markup": "markdown", "html": "<p>c</p>"}, "user": \(account(index % 2 + 1)),
                 "created_on": "2026-11-02T10:00:00+00:00", "deleted": false, "pending": false\(place)}
                """
        }
        let activity = (1...listLength).map { index in
            index % 2 == 0
                ? #"{"approval": {"date": "2026-11-03T10:00:00+00:00", "user": \#(account(2))}}"#
                : #"{"update": {"state": "OPEN", "date": "2026-11-02T10:00:00+00:00", "author": \#(account(1))}}"#
        }
        @Sendable func paged(_ request: PROpenServer.Request, _ items: [String]) -> PROpenServer.Reply {
            let index = number(request.query("page"))
            let (values, more) = page(items, index)
            let next = more ? #", "next": "\#(request.link(setting: "page", to: String(index + 1)))""# : ""
            return .init(body: #"{"pagelen": \#(pageSize), "page": \#(index), "values": \#(values)\#(next)}"#)
        }
        @Sendable func one(_ values: String) -> PROpenServer.Reply { .init(body: #"{"pagelen": 50, "page": 1, "values": \#(values)}"#) }
        let repo = "/2.0/repositories/ws/hello"
        let pr = repo + "/pullrequests/7"
        return PROpenHost(
            name: "bitbucket", layout: .bitbucket, repository: HostedRepository(host: "bitbucket.org", path: ["ws", "hello"]),
            number: 7, head: head,
            routes: { request in
                switch (request.method, request.path) {
                case ("GET", "/2.0/user"): return .init(body: account(1))
                case ("GET", "/2.0/user/workspaces/ws/permissions/repositories"):
                    return one(#"[{"permission": "write"}]"#)
                case ("GET", repo + "/pullrequests"): return one("[\(pull)]")
                case ("GET", pr): return .init(body: pull)
                case ("GET", pr + "/comments"): return paged(request, comments)
                case ("GET", pr + "/activity"): return paged(request, activity)
                case ("GET", pr + "/commits"):
                    return one(#"[{"hash": "\#(head)", "message": "m", "date": "2026-11-02T10:00:00+00:00", "author": {"raw": "N <n@example.com>"}}]"#)
                case ("GET", pr + "/tasks"), ("GET", pr + "/mergeability/checks"), ("GET", repo + "/commit/\(head)/reports"):
                    return one("[]")
                case ("GET", pr + "/diff"):
                    return .init(headers: ["Content-Type": "text/plain"], body: "diff --git a/a.txt b/a.txt\n--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-a\n+b\n")
                case ("GET", repo + "/commit/\(head)/statuses"):
                    return one(#"[{"state": "SUCCESSFUL", "key": "ci", "name": "ci", "created_on": "2026-11-02T10:00:00+00:00", "updated_on": "2026-11-02T10:05:00+00:00"}]"#)
                default: return nil
                }
            },
            client: { session, cacheKey in BitbucketCloudClient(session: session, cacheKey: cacheKey) { _ in token } })
    }()

    // MARK: Bitbucket Data Center

    static let bitbucketDataCenter: PROpenHost = {
        let t0 = 1_762_077_600_000
        @Sendable func user(_ name: String, id: Int) -> String {
            #"{"name": "\#(name)", "emailAddress": "\#(name)@example.com", "id": \#(id), "displayName": "User \#(name)", "active": true, "slug": "\#(name.lowercased())", "type": "NORMAL"}"#
        }
        let me = user("Jane.Doe", id: 101)
        let reviewer = user("rev", id: 102)
        let repository = #"{"slug": "hello", "id": 1, "name": "hello", "project": {"key": "PROJ", "id": 1}}"#
        let pull = """
            {"id": 7, "version": 3, "title": "Add feature", "description": "Hi", "state": "OPEN", "open": true,
             "closed": false, "createdDate": \(t0), "updatedDate": \(t0 + 1000), "locked": false,
             "fromRef": {"id": "refs/heads/feature", "displayId": "feature", "latestCommit": "\(head)", "repository": \(repository)},
             "toRef": {"id": "refs/heads/main", "displayId": "main", "latestCommit": "\(base)", "repository": \(repository)},
             "author": {"user": \(me), "role": "AUTHOR", "approved": false, "status": "UNAPPROVED"},
             "reviewers": [{"user": \(reviewer), "role": "REVIEWER", "approved": false, "status": "UNAPPROVED"}],
             "participants": []}
            """
        @Sendable func comment(_ id: Int) -> String {
            """
            {"id": \(id), "version": 0, "text": "c", "author": \(me), "createdDate": \(t0), "updatedDate": \(t0),
             "comments": [], "permittedOperations": {"editable": true, "deletable": true}, "severity": "NORMAL", "state": "OPEN"}
            """
        }
        let anchor = #"{"line": 1, "lineType": "ADDED", "fileType": "TO", "path": "a.txt", "srcPath": "a.txt"}"#
        let activities = [
            #"{"id": 1, "createdDate": \#(t0), "user": \#(me), "action": "COMMENTED", "commentAction": "ADDED", "comment": \#(comment(11))}"#,
            #"{"id": 2, "createdDate": \#(t0), "user": \#(me), "action": "COMMENTED", "commentAction": "ADDED", "comment": \#(comment(12)), "commentAnchor": \#(anchor)}"#,
            #"{"id": 3, "createdDate": \#(t0), "user": \#(reviewer), "action": "APPROVED"}"#,
            #"{"id": 4, "createdDate": \#(t0), "user": \#(me), "action": "COMMENTED", "commentAction": "ADDED", "comment": \#(comment(13))}"#,
            #"{"id": 5, "createdDate": \#(t0), "user": \#(me), "action": "RESCOPED", "added": {"commits": [{"id": "\#(head)", "displayId": "1111111", "message": "m"}], "total": 1}}"#,
            #"{"id": 6, "createdDate": \#(t0), "user": \#(me), "action": "OPENED"}"#,
        ]
        @Sendable func paged(_ request: PROpenServer.Request, _ items: [String]) -> PROpenServer.Reply {
            let start = Int(request.query("start") ?? "0") ?? 0
            let (values, more) = page(items, start / pageSize + 1)
            let next = more ? #", "nextPageStart": \#(start + pageSize)"# : ""
            return .init(body: #"{"size": \#(pageSize), "limit": \#(pageSize), "start": \#(start), "isLastPage": \#(!more), "values": \#(values)\#(next)}"#)
        }
        @Sendable func one(_ values: String) -> PROpenServer.Reply {
            .init(body: #"{"size": 1, "limit": 100, "start": 0, "isLastPage": true, "values": \#(values)}"#)
        }
        let repo = "/rest/api/latest/projects/PROJ/repos/hello"
        let pr = repo + "/pull-requests/7"
        return PROpenHost(
            name: "bbdc", layout: .bitbucketDataCenter, repository: HostedRepository(host: "bb.example.com", path: ["PROJ", "hello"]),
            number: 7, head: head,
            routes: { request in
                switch (request.method, request.path) {
                case ("GET", "/rest/api/latest/application-properties"):
                    return .init(headers: ["X-AUSERNAME": "Jane.Doe"], body: #"{"version": "8.19.1", "displayName": "Bitbucket"}"#)
                case ("GET", "/rest/api/latest/users"): return one("[\(me)]")
                case ("GET", repo + "/pull-requests"): return one("[\(pull)]")
                case ("GET", repo + "/settings/pull-requests"):
                    return .init(body: #"{"mergeConfig": {"defaultStrategy": {"id": "no-ff"}, "strategies": [{"id": "no-ff", "enabled": true}, {"id": "squash", "enabled": true}]}}"#)
                case ("GET", pr): return .init(body: pull)
                case ("GET", pr + "/activities"): return paged(request, activities)
                case ("GET", pr + "/blocker-comments"): return one("[]")
                case ("GET", pr + "/merge"): return .init(body: #"{"canMerge": true, "conflicted": false, "outcome": "CLEAN", "vetoes": []}"#)
                case ("GET", pr + "/commits"):
                    return one(#"[{"id": "\#(head)", "displayId": "1111111", "message": "m", "author": {"name": "Jane.Doe", "emailAddress": "jane@example.com"}, "authorTimestamp": \#(t0)}]"#)
                case ("GET", repo + "/pull-requests/7.diff"):
                    return .init(headers: ["Content-Type": "text/plain"], body: "diff --git src://a.txt dst://a.txt\n--- src://a.txt\n+++ dst://a.txt\n@@ -1 +1 @@\n-a\n+b\n")
                case ("GET", "/rest/build-status/latest/commits/stats/\(head)"):
                    return .init(body: #"{"successful": 1, "failed": 0, "inProgress": 0, "cancelled": 0, "unknown": 0}"#)
                default: return nil
                }
            },
            client: { session, cacheKey in
                try BitbucketDCClient(host: "bb.example.com", session: session, cacheKey: cacheKey) { _ in token }
            })
    }()

    // MARK: Azure DevOps

    static let azureDevOps: PROpenHost = {
        let meID = "d6245f20-2af8-44f4-9451-8107cb2767db"
        let projectID = "a7573007-bbb3-4341-b726-0c4148a07853"
        let repositoryID = "3411ebc1-d5aa-464f-9615-0b527bc66719"
        let me = #"{"displayName": "Jane Doe", "id": "\#(meID)", "uniqueName": "jane@example.com"}"#
        let pull = """
            {"repository": {"id": "\(repositoryID)", "name": "app", "project": {"id": "\(projectID)", "name": "Web"}},
             "pullRequestId": 7, "codeReviewId": 7, "status": "active", "createdBy": \(me),
             "creationDate": "2026-11-02T10:00:00.1234567Z", "title": "Add feature", "description": "Hi",
             "sourceRefName": "refs/heads/feature", "targetRefName": "refs/heads/main", "mergeStatus": "succeeded",
             "isDraft": false, "lastMergeSourceCommit": {"commitId": "\(head)"},
             "lastMergeTargetCommit": {"commitId": "\(base)"},
             "reviewers": [{"vote": 0, "hasDeclined": false, "isRequired": false, "displayName": "Jane Doe", "id": "\(meID)"}],
             "url": "https://dev.azure.com/fabrikam/\(projectID)/_apis/git/repositories/\(repositoryID)/pullRequests/7"}
            """
        @Sendable func comment(_ id: Int, parent: Int = 0, type: String = "text") -> String {
            #"{"id": \#(id), "parentCommentId": \#(parent), "author": \#(me), "content": "c", "commentType": "\#(type)", "publishedDate": "2026-11-02T10:00:00Z"}"#
        }
        let threads = """
            {"count": 3, "value": [
             {"id": 1, "status": "active", "properties": {}, "isDeleted": false, "comments": [\(comment(1)), \(comment(2, parent: 1))]},
             {"id": 2, "status": "active", "properties": {}, "isDeleted": false,
              "threadContext": {"filePath": "/a.txt", "rightFileStart": {"line": 1, "offset": 1}, "rightFileEnd": {"line": 1, "offset": 2}},
              "comments": [\(comment(1))]},
             {"id": 3, "properties": {"CodeReviewThreadType": {"$type": "System.String", "$value": "VoteUpdate"},
              "CodeReviewVoteResult": {"$type": "System.Int32", "$value": 10}}, "isDeleted": false,
              "comments": [\(comment(1, type: "system"))]}]}
            """
        let empty = #"{"count": 0, "value": []}"#
        let profile = #"{"displayName": "Jane Doe", "publicAlias": "\#(meID)", "emailAddress": "jane@example.com", "id": "\#(meID)"}"#
        let repo = "/fabrikam/Web/_apis/git/repositories/app"
        let pr = repo + "/pullrequests/7"
        return PROpenHost(
            name: "azure", layout: .azureDevOps, repository: HostedRepository(host: "dev.azure.com", path: ["fabrikam", "Web", "app"]),
            number: 7, head: head,
            routes: { request in
                switch (request.method, request.path) {
                case ("GET", "/_apis/profile/profiles/me"): return .init(body: profile)
                case ("GET", repo + "/pullrequests"): return .init(body: #"{"count": 1, "value": [\#(pull)]}"#)
                case ("GET", pr): return .init(body: pull)
                case ("GET", pr + "/threads"): return .init(body: threads)
                case ("GET", pr + "/statuses"), ("GET", repo + "/commits/\(head)/statuses"),
                     ("GET", "/fabrikam/Web/_apis/policy/configurations"), ("GET", "/fabrikam/Web/_apis/policy/evaluations"):
                    return .init(body: empty)
                case ("GET", pr + "/commits"):
                    return .init(body: #"{"count": 1, "value": [{"commitId": "\#(head)", "comment": "m", "author": {"name": "n", "email": "n@example.com", "date": "2026-11-02T10:00:00Z"}}]}"#)
                default: return nil
                }
            },
            client: { session, cacheKey in AzureDevOpsClient(session: session, cacheKey: cacheKey) { _ in token } })
    }()
}
