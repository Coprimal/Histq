#if DEBUG
// DEBUG `-HistqGitHubStub YES`: the PRs tab, the PR and issue details and the create form without GitHub. `HostingStore`
// then uses the repository `stub/stub` on github.com (the fixtures' origin is a local bare repo, which names no GitHub
// repo), a fake token, and a `URLSession` whose only protocol is `GitHubStubProtocol`: it answers every request from
// the JSON below (PR #1's merge, a 409 when it is not pinned to its head, review, comment, close/reopen and a reply to
// a review thread's root, an edit or delete of a seeded comment and a new inline comment (kept in memory for the
// next load), issue #2's
// comment and close/reopen, a create that always makes PR #3 with its reviewers,
// labels and assignees succeed, and on `/graphql` the review threads' states and resolve/unresolve, the comments'
// viewer states and `stub`'s reactions added or removed (kept in memory for the next load), by operation name) and
// 404 for anything else, so a stub run never reaches the network. The data: user
// `stub`, open pull request #1 "Add feature" (`feature` into `main`, 2 commits, 1 changed file, 1 review, 2 comments,
// 1 check run) by `stub` with two review threads on `feature.txt` in review 701 (A on lines 4-6 with `stub`'s reply,
// unresolved; B on line 10, resolved) between `reviewer`'s comment and `stub`'s, mergeable as `-HistqPRMergeable
// true|false|null` says (default true), open issue #2 assigned to `stub` with 2 comments (`reviewer`'s and `stub`'s),
// every comment with its node id, reactions (one by `stub`) and rights (`stub` may edit and delete only its own, each a
// leaf), the repository's labels, assignable users and collaborators (`stub`, `reviewer`), default branch
// `main`, and the Welcome clone picker's `/user/repos` (`stub`'s and `acme`'s). The JSON has GitHub's shapes (search
// results are issue-shaped), so the stub exercises the same decoding as the real API.
//
// DEBUG `-HistqHostingStubKind gitlab` (with `-HistqGitHubStub YES`): the PRs tab and the details talk to `GitLabStub`
// instead, the same data in GitLab's v4 shapes through `GitLabClient` (the repository `stub/stub` on gitlab.com), on
// the same session (`GitHubStubProtocol` answers gitlab.com from `GitLabStub`). `-HistqHostingStubKind bitbucket`
// does the same with `BitbucketStub` (Bitbucket's 2.0 shapes through `BitbucketCloudClient`, the repository `stub/stub`
// on bitbucket.org, answered on api.bitbucket.org), and `-HistqHostingStubKind bbdc` with `BitbucketDCStub` (Data
// Center's REST 1.0 shapes through `BitbucketDCClient`, the repository `PROJ/repo` of bitbucket.example.com under
// `/bitbucket`, its comment writes kept in memory), and `-HistqHostingStubKind azure` with `AzureDevOpsStub` (Azure
// DevOps's REST 7.1 shapes through `AzureDevOpsClient`, the repository `histq-demo/demo/demo` on dev.azure.com,
// answered on dev.azure.com and app.vssps.visualstudio.com, its comment writes and votes kept in memory). The Welcome
// clone picker stays GitHub's.
//
// DEBUG `-HistqStubFailWrites YES`: every stub answers each write and GraphQL mutation with a 500 (reads still answer),
// so a launch checks how an action's failure rolls back; GitLab's rebase alone is let through, and fails later through
// its `merge_error` (`GitLabStub.isRebase`).
//
// DEBUG `-HistqPRDraft YES`: every stub kind serves its pull request #1 (GitLab's !1) as a draft.
//
// DEBUG `-HistqGitHubStubPageSize <n>`: GitHub's and GitLab's stubs answer each REST list (a JSON array, or GitHub's
// `items` and `check_runs` lists) n items a page, the page its `page` query asks (1 without), with GitHub's `Link`
// (`rel="next"` while one follows, and `rel="last"`) or GitLab's `X-Next-Page` (empty on the last page) and
// `X-Total-Pages`, so a launch reads every list in pages; with `-HistqPRStubComments 30`, #1's comments (GitLab's
// discussions) take 6 pages at n = 5. The clients read at most 10 pages (`maxPages`). Bitbucket's, Data Center's and
// Azure's stubs answer in one page.
//
// DEBUG `-HistqGitHubStubFiles <n>`: every stub kind's #1 changes n files: its own (`feature.txt`; Azure's three), then
// `generated-<i>.txt` files, each added with one line, up to n (GitHub's `changed_files` and GitLab's `changes_count`
// say n too); fewer than its own or none: its own only. Azure's files come from the local diff once its merge is known
// (`PullRequestDetailModel`), so there the stub's list shows only while it is not.
import Foundation
import HistqCore
import os

enum GitHubStub {
    static let isEnabled = AppState.launchFlag("-HistqGitHubStub") == "YES"
    static let repository = HostedRepository(host: "github.com", owner: "stub", name: "stub")
    /// Never a real token: nothing leaves the stub session.
    static let token = "histq_stub_fake_token"
    /// PR #1's head commit (the stub's check runs belong to it).
    static let headSHA = "1111111111111111111111111111111111111111"
    static let baseSHA = "2222222222222222222222222222222222222222"
    /// A head PR #1 had before a push: a merge pinned to it gets GitHub's 409 (`-HistqPRAction merge-stale`).
    static let staleSHA = "6666666666666666666666666666666666666666"
    /// DEBUG `-HistqStubFailWrites YES`: every host's stub answers each write and GraphQL mutation with a 500; reads,
    /// GraphQL queries included, still answer (`GitHubStubProtocol`), so a launch checks an action's rollback.
    static let failsWrites = AppState.launchFlag("-HistqStubFailWrites") == "YES"
    /// DEBUG `-HistqPRDraft YES`: every stub kind's #1 (GitLab's !1) is a draft.
    static let servesDraft = AppState.launchFlag("-HistqPRDraft") == "YES"

    /// `text` as the inside of a JSON string literal (quotes, backslashes and control characters escaped), for a
    /// request's text going into the stubs' JSON.
    static func jsonText(_ text: String) -> String {
        guard let data = try? JSONEncoder().encode(text), let quoted = String(data: data, encoding: .utf8),
              quoted.count >= 2 else { return "" }
        return String(quoted.dropFirst().dropLast())
    }

    /// The descriptions this run edited (`PATCH`/`PUT` of an item with its new raw text), by item (`pr1`, `issue2`),
    /// for every stub kind (one per run): the next load reads them.
    private static let descriptions = OSAllocatedUnfairLock(initialState: [String: String]())

    /// The description `item` (`pr1`, `issue2`) was edited to this run; nil while it is the seed's.
    static func editedDescription(_ item: String) -> String? { descriptions.withLock { $0[item] } }

    /// Keeps `text` as `item`'s description for the next load.
    static func editDescription(_ item: String, _ text: String) { descriptions.withLock { $0[item] = text } }

    /// The text of a description write's JSON body (`key`: GitHub's `body`, else `description`); nil without one.
    static func descriptionWrite(_ body: Data?, key: String = "description") -> String? {
        (body.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] })?[key] as? String
    }

    /// Whether a request is a write: anything but a GET, except a GraphQL query (a read sent as a POST).
    static func isWrite(method: String, url: URL, body: Data?) -> Bool {
        guard method != "GET" else { return false }
        guard url.path().hasSuffix("/graphql") else { return true }
        let json = body.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] }
        let query = (json?["query"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return query.hasPrefix("mutation")
    }

    static let session: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [GitHubStubProtocol.self]
        configuration.urlCache = nil
        return URLSession(configuration: configuration)
    }()

    static func client() -> GitHubClient? {
        try? GitHubClient(host: repository.host, token: token, session: session)
    }

    /// DEBUG `-HistqHostingStubKind gitlab|bitbucket|bbdc|azure`: the PRs tab's stub serves GitLab's JSON
    /// (`GitLabStub`), Bitbucket's (`BitbucketStub`), Bitbucket Data Center's (`BitbucketDCStub`) or Azure DevOps's
    /// (`AzureDevOpsStub`), not GitHub's.
    static let kind: HostingKind = switch AppState.launchFlag("-HistqHostingStubKind") {
    case "gitlab": .gitlab
    case "bitbucket": .bitbucketCloud
    case "bbdc": .bitbucketDataCenter
    case "azure": .azureDevOps
    default: .github
    }

    /// The PRs tab's stub provider and repository: GitHub's, or GitLab's, Bitbucket's, Bitbucket Data Center's or
    /// Azure DevOps's as `-HistqHostingStubKind` says.
    static func hosting() -> (client: (any HostingProvider)?, repository: HostedRepository) {
        switch kind {
        case .github: (client(), repository)
        case .gitlab: (GitLabStub.client(), GitLabStub.repository)
        case .bitbucketCloud: (BitbucketStub.client(), BitbucketStub.repository)
        case .bitbucketDataCenter: (BitbucketDCStub.shared, BitbucketDCStub.repository)
        case .azureDevOps: (AzureDevOpsStub.shared, AzureDevOpsStub.repository)
        }
    }

    /// The status and JSON body for a request of the stub session (`body`: the request's).
    static func reply(method: String, url: URL, body: Data?) -> (status: Int, body: String) {
        let repo = "/repos/\(repository.owner)/\(repository.name)"
        let query = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems ?? []
        guard url.host() == "api.github.com" else { return notFound }
        // The PR detail's actions answer as GitHub does, so their flows run in a stub launch; nothing changes (a
        // merged or closed #1 still reads as open on the reload).
        switch (method, url.path()) {
        case ("PUT", "\(repo)/pulls/1/merge"):
            // GitHub refuses a merge pinned to another head than the current one.
            let sha = body.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] }?["sha"] as? String
            guard sha == headSHA else {
                return (409, #"{"message": "Head branch was modified. Review and try the merge again."}"#)
            }
            return (200, #"{"sha": "\#(headSHA)", "merged": true, "message": "Merged"}"#)
        case ("PUT", "\(repo)/pulls/1/update-branch"):
            return (202, #"{"message": "Updating pull request branch.", "url": "https://github.com/stub/stub/pull/1"}"#)
        // The head branch of #1, `feature`: deleted and restored for the rest of the run (the merged box).
        case ("DELETE", "\(repo)/git/refs/heads/feature"):
            writes.withLock { $0.headBranchDeleted = true }
            return (204, "")
        case ("POST", "\(repo)/git/refs"):
            writes.withLock { $0.headBranchDeleted = false }
            return (201, #"{"ref": "refs/heads/feature", "object": {"sha": "\#(headSHA)"}}"#)
        case ("POST", "\(repo)/pulls/1/reviews"): return (200, review)
        case ("POST", "\(repo)/issues/1/comments"): return (201, comment)
        case ("PATCH", "\(repo)/issues/1"): return (200, pullAsIssue)
        // #1's and #2's description (`body`), kept for the next load.
        case ("PATCH", "\(repo)/pulls/1"):
            guard let text = descriptionWrite(body, key: "body") else {
                return (422, #"{"message": "Validation Failed"}"#)
            }
            editDescription("pr1", text)
            return (200, pull(1, full: true))
        case ("POST", "\(repo)/issues/2/comments"): return (201, issueComment)
        case ("PATCH", "\(repo)/issues/2"):
            if let text = descriptionWrite(body, key: "body") { editDescription("issue2", text) }
            return (200, issue)
        // A create always makes #3, whatever the form sent (the stub keeps no state); its follow-ups succeed.
        case ("POST", "\(repo)/pulls"): return (201, pull(3, full: true))
        case ("POST", "\(repo)/pulls/3/requested_reviewers"): return (201, pull(3, full: true))
        case ("POST", "\(repo)/issues/3/labels"): return (200, "[\(labels)]")
        case ("POST", "\(repo)/issues/3/assignees"): return (201, pull(3, full: true))
        case ("POST", "\(repo)/pulls/1/comments"): return newReviewComment(body)
        // GitHub refuses a reply to a reply or to an unknown comment: only the two roots take one.
        case let ("POST", path) where path.hasPrefix("\(repo)/pulls/1/comments/") && path.hasSuffix("/replies"):
            let root = Int(path.split(separator: "/").dropLast().last ?? "")
            guard let root, [811, 813].contains(root) else { return notFound }
            return (201, reviewComment(814, review: 703, root: root, body: "Thanks, done.", at: "17:00"))
        case let (method, path) where ["PATCH", "DELETE"].contains(method)
            && (path.hasPrefix("\(repo)/issues/comments/") || path.hasPrefix("\(repo)/pulls/comments/")):
            return write(method, String(path.dropFirst(repo.count + 1)), body)
        case ("POST", "/graphql"): return graphQL(body)
        case ("GET", _): break
        default: return notFound
        }
        switch url.path() {
        case "/user": return (200, user)
        case "/user/repos": return (200, userRepos)
        case repo: return (200, #"{"full_name": "stub/stub", "default_branch": "main"}"#)
        case "\(repo)/labels": return (200, "[\(labels)]")
        case "\(repo)/assignees", "\(repo)/collaborators": return (200, "[\(user), \(reviewer)]")
        case "\(repo)/pulls": return (200, "[\(pull(1, full: false))]")
        case "\(repo)/pulls/1": return (200, pull(1, full: true))
        case "\(repo)/git/ref/heads/feature":
            guard !(writes.withLock { $0.headBranchDeleted }) else { return notFound }
            return (200, #"{"ref": "refs/heads/feature", "object": {"sha": "\#(headSHA)"}}"#)
        case "\(repo)/pulls/1/reviews": return (200, "[\(review), \(replyReview)]")
        case "\(repo)/pulls/1/comments": return (200, reviewComments)
        case "\(repo)/pulls/1/commits": return (200, commits)
        case "\(repo)/pulls/1/files": return (200, appending(generatedFiles(after: 1).map(generatedFile), to: files))
        case "\(repo)/pulls/3": return (200, pull(3, full: true))
        case "\(repo)/pulls/3/reviews", "\(repo)/pulls/3/comments", "\(repo)/pulls/3/files",
             "\(repo)/issues/3/comments":
            return (200, "[]")
        case "\(repo)/pulls/3/commits": return (200, "[\(createdCommit)]")
        case "\(repo)/issues": return (200, "[\(issue), \(pullAsIssue)]")
        case "\(repo)/issues/1": return (200, pullAsIssue)
        case "\(repo)/issues/2": return (200, issue)
        case "\(repo)/issues/1/comments": return (200, "[\(pullComments)]")
        case "\(repo)/issues/2/comments":
            return (200, "[" + written(issueSeed).map { conversationComment($0, on: 2) }.joined(separator: ", ") + "]")
        // The history entries (`-HistqStubPageSeed YES` only; GitHub's timeline also lists the comments and
        // reviews, which the client leaves out).
        case let path where path.hasPrefix("\(repo)/issues/") && path.hasSuffix("/timeline"):
            guard GitHubStub.seedsPage else { return (200, "[]") }
            return (200, path == "\(repo)/issues/1/timeline" ? pullTimeline : path == "\(repo)/issues/2/timeline"
                ? issueTimeline : "[]")
        case "\(repo)/commits/\(headSHA)/check-runs", "\(repo)/commits/feature/check-runs":
            return (200, #"{"total_count": 1, "check_runs": [\#(checkRun)]}"#)
        case let path where path.hasPrefix("\(repo)/commits/") && path.hasSuffix("/check-runs"):
            return (200, #"{"total_count": 0, "check_runs": []}"#)
        case "/search/issues":
            let q = query.first { $0.name == "q" }?.value ?? ""
            guard q.contains("repo:\(repository.fullName)") else { return (200, search([])) }
            if q.contains("author:@me") { return (200, search([pullAsIssue])) }
            if q.contains("assignee:@me") { return (200, search([issue])) }
            // `stub` opened #1, so no pull request asks them for a review: the card's empty state.
            return (200, search([]))
        default:
            return notFound
        }
    }

    private static let notFound = (404, #"{"message": "Not Found"}"#)

    /// What this run wrote to the seeded comments: their new bodies (raw markdown) and the deleted ones, by REST path
    /// after the repository (`issues/comments/<id>`, `pulls/comments/<id>`: the two id spaces apart), and whether
    /// `stub` has each reaction it added or removed, by node id and REST content. Each load reads it, so the next load
    /// after a write shows it.
    private struct Writes {
        var edits: [String: String] = [:]
        var deleted: Set<String> = []
        var reactions: [String: [String: Bool]] = [:]
        /// #1's head branch was deleted by the merged box's Delete branch (and not restored since).
        var headBranchDeleted = false
        /// The new inline comments, in order (`newReviewComment`).
        var inline: [NewReviewComment] = []
        /// `stub`'s pending review on #1: whether it exists (`-HistqStubPageSeed YES` starts with one, holding
        /// `pendingSeed`), and the comments added to it since (`pendingGraphQL`).
        var pendingExists = GitHubStub.seedsPage
        var pendingSeedKept = GitHubStub.seedsPage
        var pending: [PendingComment] = []
        /// The pending comments edited (their new body) and deleted one by one since, by database id
        /// (`EditPendingComment`, `DeletePendingComment`).
        var pendingEdits: [Int: String] = [:]
        var pendingDeleted: Set<Int> = []
        /// The comments hidden this run, their read-back reason by node id, and the ones shown again
        /// (`setMinimized`).
        var minimized: [String: String] = [:]
        var unminimized: Set<String> = []
    }

    /// A comment of the pending review: on a line (`replyTo` nil) or a reply to thread A or B's root.
    private struct PendingComment {
        let id: Int
        let path: String
        let line: Int
        let side: String
        let startLine: Int?
        let replyTo: Int?
        var body: String
    }

    /// The pending review's comments as they are now: the seed's while kept, the added ones, without the deleted ones,
    /// with their edited bodies.
    private static func livePending(_ writes: Writes) -> [PendingComment] {
        ((writes.pendingSeedKept ? [pendingSeed] : []) + writes.pending)
            .filter { !writes.pendingDeleted.contains($0.id) }
            .map { comment in
                var comment = comment
                if let body = writes.pendingEdits[comment.id] { comment.body = body }
                return comment
            }
    }

    /// The node id of a live pending comment's thread (`PRRT_stub<id>` for a line comment), which a reply into it and
    /// the threads' states name.
    private static func pendingThreadID(_ comment: PendingComment) -> String { "PRRT_stub\(comment.id)" }

    /// The seeded pending comment: on feature.txt's new line 2, the first added line (where `-HistqPRAction
    /// pending-comment` adds another), written at 13:10, before the history entries (under `suggestionSeed`'s 13:05
    /// thread in the Comments card).
    private static let pendingSeed = PendingComment(
        id: 840, path: "feature.txt", line: 2, side: "RIGHT", startLine: nil, replyTo: nil,
        body: "Pending: say what the three things are for.")
    private static let pendingReviewID = "PRR_stubpending"

    /// GitHub's pending review mutations and read (`ReadPendingReview`, `StartPendingReview`, `AddPendingThread`,
    /// `AddPendingReply` into thread A, B or a pending line comment's own thread, `EditPendingComment` and
    /// `DeletePendingComment` on a live pending comment's node id, `SubmitPendingReview`, `DiscardPendingReview`), kept
    /// in memory for the next load; nil for another operation. Submitting publishes its line comments as new inline
    /// comments (in no review).
    private static func pendingGraphQL(_ query: String, _ input: [String: Any]) -> (status: Int, body: String)? {
        func review(_ field: String) -> (status: Int, body: String) {
            (200, #"{"data": {"\#(field)": {"pullRequestReview": {"id": "\#(pendingReviewID)"}}}}"#)
        }
        let unknown = (200, #"{"data": null, "errors": [{"message": "Could not resolve to a node with this id."}]}"#)
        func add(_ input: [String: Any], replyTo: Int? = nil, under root: PendingComment? = nil) -> PendingComment? {
            guard let body = input["body"] as? String, !body.isEmpty else { return nil }
            let path = input["path"] as? String ?? root?.path ?? "feature.txt"
            let line = input["line"] as? Int ?? root?.line ?? (replyTo == 811 ? 6 : 10)
            let side = input["side"] as? String ?? root?.side ?? "RIGHT", startLine = input["startLine"] as? Int
            return writes.withLock { writes in
                let comment = PendingComment(
                    id: 850 + writes.pending.count, path: path, line: line, side: side, startLine: startLine,
                    replyTo: replyTo, body: body)
                writes.pending.append(comment)
                return comment
            }
        }
        if query.contains("ReadPendingReview") { return (200, pendingReview()) }
        if query.contains("StartPendingReview") {
            writes.withLock { $0.pendingExists = true }
            for thread in input["threads"] as? [[String: Any]] ?? [] { _ = add(thread) }
            return review("addPullRequestReview")
        }
        let exists = writes.withLock { $0.pendingExists } && input["pullRequestReviewId"] as? String == pendingReviewID
        if query.contains("AddPendingThread") {
            guard exists, add(input) != nil else { return unknown }
            return (200, #"{"data": {"addPullRequestReviewThread": {"thread": {"id": "PRRT_stubpending"}}}}"#)
        }
        if query.contains("AddPendingReply") {
            let threadID = input["pullRequestReviewThreadId"] as? String ?? ""
            let pendingRoot = writes.withLock { livePending($0) }
                .first { $0.replyTo == nil && pendingThreadID($0) == threadID }
            let root = [threadA: 811, threadB: 813][threadID] ?? pendingRoot?.id
            guard exists, let root, add(input, replyTo: root, under: pendingRoot) != nil else { return unknown }
            return (200, #"{"data": {"addPullRequestReviewThreadReply": {"comment": {"id": "PRRC_stubpending"}}}}"#)
        }
        // One pending comment edited or deleted by its node id (`PRRC_stub<id>`), the review kept.
        let edit = query.contains("EditPendingComment")
        if edit || query.contains("DeletePendingComment") {
            let nodeID = input[edit ? "pullRequestReviewCommentId" : "id"] as? String ?? ""
            let body = input["body"] as? String
            let found = writes.withLock { writes -> Bool in
                guard writes.pendingExists,
                      let comment = livePending(writes).first(where: { "PRRC_stub\($0.id)" == nodeID })
                else { return false }
                if edit {
                    guard let body, !body.isEmpty else { return false }
                    writes.pendingEdits[comment.id] = body
                } else {
                    writes.pendingDeleted.insert(comment.id)
                }
                return true
            }
            guard found else { return unknown }
            return edit
                ? (200, #"{"data": {"updatePullRequestReviewComment": {"pullRequestReviewComment": {"id": "\#(nodeID)"}}}}"#)
                : (200, #"{"data": {"deletePullRequestReviewComment": {"clientMutationId": null}}}"#)
        }
        let submit = query.contains("SubmitPendingReview")
        guard submit || query.contains("DiscardPendingReview") else { return nil }
        guard exists else { return unknown }
        writes.withLock { writes in
            if submit {
                for comment in livePending(writes) where comment.replyTo == nil {
                    writes.inline.append(NewReviewComment(
                        id: 830 + writes.inline.count, path: comment.path, line: comment.line, side: comment.side,
                        startLine: comment.startLine, startSide: comment.startLine.map { _ in comment.side },
                        body: comment.body))
                }
            }
            writes.pendingExists = false
            writes.pendingSeedKept = false
            writes.pending = []
            writes.pendingEdits = [:]
            writes.pendingDeleted = []
        }
        return review(submit ? "submitPullRequestReview" : "deletePullRequestReview")
    }

    /// `ReadPendingReview`: #1's node id and `stub`'s pending review with its comments (none without one), each with
    /// its diff hunk down to its line (`files`' rows), the hunk `pendingReview(of:in:)` reads the side from, `stub`'s
    /// rights (edit, delete and react: its own) and the reactions it gave (`setReaction`).
    private static func pendingReview() -> String {
        let writes = writes.withLock { $0 }
        guard writes.pendingExists else {
            return #"{"data": {"repository": {"pullRequest": {"id": "PR_stub1", "reviews": {"nodes": []}}}}}"#
        }
        let rows = ["@@ -1,5 +1,14 @@", " # Feature", "-TODO: write the feature", "-old line", "-another old line",
                    "+The feature does three things:", "+", "+1. reads the input", "+2. checks it",
                    "+3. writes the output", "+", "+Usage:", "+", "+    feature --input file"]
        let comments = livePending(writes).map { comment in
            // New line n is row n + 3 of the hunk (header, one context line, three removed lines before line 2).
            let hunk = rows.prefix(min(rows.count, max(2, comment.line + 4))).joined(separator: "\n")
            let reply = comment.replyTo.map { #"{"fullDatabaseId": "\#($0)"}"# } ?? "null"
            let start = comment.startLine.map(String.init) ?? "null"
            let mine = reacted([], writes.reactions["PRRC_stub\(comment.id)"] ?? [:])
            let groups = reactionNames.map { rest, graphQL in
                let count = mine.first { $0.kind == rest }?.count ?? 0
                return #"{"content": "\#(graphQL)", "viewerHasReacted": \#(count > 0), "#
                    + #""reactors": {"totalCount": \#(count)}}"#
            }.joined(separator: ", ")
            return """
                {"id": "PRRC_stub\(comment.id)", "fullDatabaseId": "\(comment.id)", "body": "\(jsonText(comment.body))",
                 "bodyHTML": "<p>\(jsonText(HostedHTML.escape(comment.body)))</p>", "path": "\(jsonText(comment.path))",
                 "diffHunk": "\(jsonText(hunk))", "line": \(comment.line), "originalLine": \(comment.line),
                 "startLine": \(start), "originalStartLine": \(start),
                 "createdAt": "\(comment.id == pendingSeed.id ? "2026-11-12T13:10" : "2026-11-12T17:2\(min(comment.id % 10, 9))"):00Z",
                 "author": {"login": "stub", "avatarUrl": "https://avatars.githubusercontent.com/u/1001",
                            "databaseId": 1001},
                 "viewerCanUpdate": true, "viewerCanDelete": true, "viewerCanReact": true,
                 "reactionGroups": [\(groups)], "replyTo": \(reply)}
                """
        }.joined(separator: ", ")
        return #"{"data": {"repository": {"pullRequest": {"id": "PR_stub1", "reviews": {"nodes": [{"#
            + #""id": "\#(pendingReviewID)", "fullDatabaseId": "790", "comments": {"nodes": [\#(comments)]}}]}}}}}"#
    }

    private static let writes = OSAllocatedUnfairLock(initialState: Writes())

    /// A new inline comment on #1 as it was posted: where (`path`, `line`/`side`, `start_line`/`start_side`) and the
    /// text (raw markdown).
    private struct NewReviewComment {
        let id: Int
        let path: String
        let line: Int
        let side: String
        let startLine: Int?
        let startSide: String?
        let body: String
    }

    /// `POST /pulls/1/comments`: a new inline comment by `stub` on the head (`commit_id`), at the line and side it
    /// names (and the range's first line), kept for the next load and answered with it (201); one without a body, a
    /// path, a line or a side, on another commit or with the closing-down `position`, is GitHub's 422.
    private static func newReviewComment(_ body: Data?) -> (status: Int, body: String) {
        let json = body.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] } ?? [:]
        guard let text = json["body"] as? String, !text.isEmpty, let path = json["path"] as? String,
              let line = json["line"] as? Int, let side = json["side"] as? String, ["LEFT", "RIGHT"].contains(side),
              json["commit_id"] as? String == headSHA, json["position"] == nil
        else { return (422, #"{"message": "Validation Failed"}"#) }
        let startLine = json["start_line"] as? Int, startSide = json["start_side"] as? String
        let comment = writes.withLock { writes in
            let comment = NewReviewComment(
                id: 830 + writes.inline.count, path: path, line: line, side: side, startLine: startLine,
                startSide: startSide, body: text)
            writes.inline.append(comment)
            return comment
        }
        return (201, writtenReviewComment(comment))
    }

    /// A new inline comment as GitHub lists it: by `stub`, in no review the stub lists (so it shows at its time), at
    /// 17:3n on 2026-11-12 (after every seed).
    private static func writtenReviewComment(_ comment: NewReviewComment) -> String {
        let startSide = comment.startSide ?? comment.side
        let start = comment.startLine.map {
            #""start_line": \#($0), "original_start_line": \#($0), "start_side": "\#(startSide)""#
        } ?? #""start_line": null, "original_start_line": null, "start_side": null"#
        let time = "17:" + String(format: "%02d", 30 + min(comment.id - 830, 29))
        return """
            {"id": \(comment.id), "node_id": "PRRC_stub\(comment.id)", "pull_request_review_id": null,
             "author_association": "OWNER",
             "path": "\(jsonText(comment.path))", \(start), "line": \(comment.line), "original_line": \(comment.line),
             "side": "\(comment.side)", "commit_id": "\(headSHA)", "original_commit_id": "\(headSHA)",
             "user": \(user), "body": "\(jsonText(comment.body))",
             "body_html": "<p>\(jsonText(HostedHTML.escape(comment.body)))</p>",
             "html_url": "https://github.com/stub/stub/pull/1#discussion_r\(comment.id)",
             "created_at": "2026-11-12T\(time):00Z", "updated_at": "2026-11-12T\(time):00Z"}
            """
    }

    /// `PATCH` (`{body}`, answered with the comment's id) or `DELETE` (204) of a seeded conversation comment
    /// (`issues/comments/<id>`) or review comment (`pulls/comments/<id>`, 811 to 813), kept for the next load; a
    /// deleted or unknown one is 404, as on GitHub.
    private static func write(_ method: String, _ path: String, _ body: Data?) -> (status: Int, body: String) {
        let id = Int(path.split(separator: "/").last ?? "") ?? 0
        let known = path.hasPrefix("issues/") ? (pullSeed + issueSeed).contains { $0.id == id } : (811...813) ~= id
        guard known, !writes.withLock({ $0.deleted.contains(path) }) else { return notFound }
        if method == "DELETE" {
            writes.withLock { _ = $0.deleted.insert(path) }
            return (204, "")
        }
        let json = body.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] }
        guard let text = json?["body"] as? String else { return (422, #"{"message": "Body is required"}"#) }
        writes.withLock { $0.edits[path] = text }
        return (200, #"{"id": \#(id)}"#)
    }

    /// `seeds` with this run's writes: deleted ones left out, edited ones with their new body.
    private static func written(_ seeds: [Seed]) -> [Seed] {
        let writes = writes.withLock { $0 }
        return seeds.compactMap { seed in
            let path = "issues/comments/\(seed.id)"
            guard !writes.deleted.contains(path) else { return nil }
            var seed = seed
            if let body = writes.edits[path] { seed.body = body }
            seed.reactions = reacted(seed.reactions, writes.reactions["IC_stub\(seed.id)"] ?? [:])
            return seed
        }
    }

    /// `reactions` (REST content, count, whether `stub` gave one) with `stub`'s written ones (`Writes.reactions` of
    /// one node): one added counts it once more, one removed once less; a kind left at 0 goes.
    private static func reacted(
        _ reactions: [(kind: String, count: Int, mine: Bool)], _ written: [String: Bool]
    ) -> [(kind: String, count: Int, mine: Bool)] {
        var reactions = reactions
        for (kind, mine) in written.sorted(by: { $0.key < $1.key }) {
            if let index = reactions.firstIndex(where: { $0.kind == kind }) {
                guard reactions[index].mine != mine else { continue }
                reactions[index].count += mine ? 1 : -1
                reactions[index].mine = mine
            } else if mine {
                reactions.append((kind, 1, true))
            }
        }
        return reactions.filter { $0.count > 0 }
    }

    /// The REST base of the stub's comments, for their `reactions` rollup's `url`.
    private static let reactionsBase = "https://api.github.com/repos/stub/stub"

    /// GitHub's `reactions` rollup of a comment at `url`: counts only (who reacted is in the GraphQL answer).
    private static func rollup(_ url: String, _ reactions: [(kind: String, count: Int, mine: Bool)]) -> String {
        let counts = reactionNames.map { rest, _ in
            "\"\(rest)\": \(reactions.first { $0.kind == rest }?.count ?? 0)"
        }.joined(separator: ", ")
        return #"{"url": "\#(url)/reactions", "total_count": \#(reactions.reduce(0) { $0 + $1.count }), \#(counts)}"#
    }

    /// GraphQL `addReaction` or `removeReaction` (`added`) of `stub`'s on a seeded comment (its node id), kept for
    /// the next load; an unknown node or content gets 200 with `errors`, as on GitHub.
    private static func setReaction(_ variables: [String: Any]?, added: Bool) -> (status: Int, body: String) {
        let subject = variables?["subjectId"] as? String ?? ""
        let content = variables?["content"] as? String
        guard viewerState(of: subject) != nil, let rest = reactionNames.first(where: { $0.1 == content })?.0 else {
            return (200, #"{"data": null, "errors": [{"type": "NOT_FOUND", "#
                + #""message": "Could not resolve to a node."}]}"#)
        }
        writes.withLock { $0.reactions[subject, default: [:]][rest] = added }
        let field = added ? "addReaction" : "removeReaction"
        return (200, #"{"data": {"\#(field)": {"reaction": {"content": "\#(content ?? "")"}}}}"#)
    }

    private static let user = """
        {"id": 1001, "login": "stub", "name": "Stub User", "html_url": "https://github.com/stub",
         "avatar_url": "https://avatars.githubusercontent.com/u/1001"}
        """

    /// The Welcome page's clone picker: `stub`'s own repositories and an organization's, sorted by full name.
    private static let userRepos = "[" + [
        ("acme", "api-gateway", true), ("acme", "design-system", false), ("acme", "infra", true),
        ("stub", "dotfiles", false), ("stub", "stub", false),
    ].enumerated().map { index, repo in
        let (owner, name, isPrivate) = repo
        return """
            {"id": \(5000 + index), "name": "\(name)", "full_name": "\(owner)/\(name)", "private": \(isPrivate),
             "fork": false, "clone_url": "https://github.com/\(owner)/\(name).git",
             "owner": {"id": \(owner == "stub" ? 1001 : 2001), "login": "\(owner)"}}
            """
    }.joined(separator: ", ") + "]"

    private static let reviewer = """
        {"id": 1002, "login": "reviewer", "html_url": "https://github.com/reviewer",
         "avatar_url": "https://avatars.githubusercontent.com/u/1002"}
        """

    /// DEBUG `-HistqPRMergeable true|false|null|merged|behind` (default true): PR #1's `mergeable` with the
    /// `mergeable_state` GitHub gives with it (`clean`, `dirty` for conflicts, `unknown` while it computes, `behind`
    /// out of date for Update branch), for the merge box's states;
    /// `merged`: #1 is already merged (closed, `merged_at` set), for the Merged pill and box. The stub keeps no state,
    /// so null stays null on every fetch and the detail's re-poll runs out.
    private static let mergeable = switch AppState.launchFlag("-HistqPRMergeable") {
    case "false": #""mergeable": false, "mergeable_state": "dirty""#
    case "null", "merged": #""mergeable": null, "mergeable_state": "unknown""#
    case "behind": #""mergeable": true, "mergeable_state": "behind""#
    default: #""mergeable": true, "mergeable_state": "clean""#
    }
    private static let isMerged = AppState.launchFlag("-HistqPRMergeable") == "merged"

    /// PR #1, or #3 as a create makes it (the fixture's one commit on `origin/feature` past `origin/main`).
    private static func pull(_ number: Int, full: Bool) -> String {
        let created = number == 3
        let detail = !full ? ""
            : created ? #", "merged": false, "mergeable": true, "commits": 1, "additions": 1, "deletions": 0, "changed_files": 0"#
            : isMerged ? #", "merged": true, "merged_at": "2026-11-12T17:00:00Z", \#(mergeable), "commits": 2, "additions": 12, "deletions": 3, "changed_files": \#(changedFiles)"#
                + #", "merged_by": \#(user), "merge_commit_sha": "6666666666666666666666666666666666666666""#
            : #", "merged": false, \#(mergeable), "commits": 2, "additions": 12, "deletions": 3, "changed_files": \#(changedFiles)"#
        let title = created ? "Polish feature (pushed)" : "Add feature"
        let body = created ? "Polishes the feature." : "Adds the feature branch's work."
        let edited = created ? nil : editedDescription("pr1")
        let bodies = edited.map {
            #""body": "\#(jsonText($0))", "body_html": "<p>\#(jsonText(HostedHTML.escape($0)))</p>""#
        } ?? #""body": "\#(body)", "body_html": "<p>\#(body)</p>""#
        return """
            {"id": \(500 + number), "number": \(number), "title": "\(title)",
             "state": "\(isMerged && !created && full ? "closed" : "open")", "draft": \(servesDraft && !created),
             "html_url": "https://github.com/stub/stub/pull/\(number)", "user": \(user),
             \(bodies),
             "head": {"label": "stub:feature", "ref": "feature", "sha": "\(created ? createdSHA : headSHA)"},
             "base": {"label": "stub:main", "ref": "main", "sha": "\(baseSHA)"\(full ? #", "repo": {"permissions": {"push": true}}"# : "")},
             "labels": [\(created ? "" : #"{"name": "enhancement", "color": "a2eeef", "description": "New feature"}"#)],
             "assignees": [\(user)], "requested_reviewers": [\(reviewer)],
             "created_at": "2026-11-10T09:00:00Z", "updated_at": "2026-11-12T16:30:00Z"\(detail)}
            """
    }

    /// PR #3's head commit.
    private static let createdSHA = "5555555555555555555555555555555555555555"

    private static let createdCommit = """
        {"sha": "\(createdSHA)", "html_url": "https://github.com/stub/stub/commit/5555555",
         "commit": {"message": "Polish feature (pushed)", "author": {"name": "Stub User", "email": "stub@histq.invalid",
                    "date": "2026-11-12T17:00:00Z"}}, "author": \(user)}
        """

    private static let labels = """
        {"name": "enhancement", "color": "a2eeef", "description": "New feature"},
        {"name": "bug", "color": "d73a4a", "description": "Something is not working"},
        {"name": "documentation", "color": "0075ca"}
        """

    /// `stub`'s comment on issue #2, also what a comment posted there answers.
    private static let issueComment = conversationComment(issueSeed[1], on: 2)

    /// PR #1 as the issues API and search return it: issue-shaped, with `pull_request` and `draft`.
    private static let pullAsIssue = """
        {"id": 501, "number": 1, "title": "Add feature", "state": "open", "draft": \(servesDraft),
         "html_url": "https://github.com/stub/stub/pull/1", "user": \(user), "comments": 2,
         "body": "Adds the feature branch's work.", "labels": [{"name": "enhancement", "color": "a2eeef"}],
         "assignees": [\(user)], "created_at": "2026-11-10T09:00:00Z", "updated_at": "2026-11-12T16:30:00Z",
         "pull_request": {"url": "https://api.github.com/repos/stub/stub/pulls/1"}}
        """

    /// Issue #2, with the description this run edited (`editedDescription`).
    private static var issue: String {
        let bodies = editedDescription("issue2").map {
            #""body": "\#(jsonText($0))", "body_html": "<p>\#(jsonText(HostedHTML.escape($0)))</p>""#
        } ?? #""body": "Steps: open an empty folder.", "body_html": "<p>Steps: open an empty folder.</p>""#
        return """
        {"id": 602, "number": 2, "title": "Crash when opening an empty repository", "state": "open",
         "html_url": "https://github.com/stub/stub/issues/2", "user": \(reviewer), "comments": 2,
         \(bodies),
         "labels": [{"name": "bug", "color": "d73a4a"}], "assignees": [\(user)],
         "created_at": "2026-11-11T08:00:00Z", "updated_at": "2026-11-12T10:00:00Z"}
        """
    }

    private static let review = """
        {"id": 701, "user": \(reviewer), "state": "APPROVED", "body": "Looks good.", "body_html": "<p>Looks good.</p>",
         "author_association": "COLLABORATOR",
         "html_url": "https://github.com/stub/stub/pull/1#pullrequestreview-701", "submitted_at": "2026-11-12T15:00:00Z"}
        """

    /// The review GitHub made for `stub`'s reply 812 in thread A, as it lists it: commented, without text of its own.
    /// The timeline hides it, as GitHub does.
    private static let replyReview = """
        {"id": 702, "user": \(user), "state": "COMMENTED", "body": "", "body_html": "", "author_association": "OWNER",
         "html_url": "https://github.com/stub/stub/pull/1#pullrequestreview-702",
         "submitted_at": "2026-11-12T16:00:00Z"}
        """

    /// `reviewer`'s comment on PR #1, also what a comment posted there answers.
    private static let comment = conversationComment(pullSeed[0], on: 1)

    /// A seeded conversation comment: `stub`'s when `own` (`stub` may edit and delete it), else `reviewer`'s, at
    /// `time` on 2026-11-12; `reactions`: REST content, count, and whether `stub` gave one of them.
    private struct Seed {
        let id: Int
        let own: Bool
        var body: String
        let time: String
        var reactions: [(kind: String, count: Int, mine: Bool)] = []
    }

    /// PR #1's conversation comments: `reviewer`'s 801 before review 701's threads (a +1 by `stub`) and `stub`'s 805
    /// after them, so the threads sit between two comments by time.
    private static let pullSeed = [
        Seed(id: 801, own: false, body: "Nice work.", time: "14:00",
             reactions: [("+1", 2, true), ("rocket", 1, false)]),
        Seed(id: 805, own: true, body: "Rebased on main; the usage is in the readme too.", time: "15:30",
             reactions: [("heart", 1, false)]),
    ]

    /// Issue #2's comments: `reviewer`'s 820 (a +1 by `stub`), then `stub`'s 802.
    private static let issueSeed = [
        Seed(id: 820, own: false, body: "It also happens on a fresh clone.", time: "10:00",
             reactions: [("+1", 1, true)]),
        Seed(id: 802, own: true, body: "I can reproduce it on 0.1.", time: "11:00"),
    ]

    /// PR #1's timeline: its two commits by the same author (one "added 2 commits" entry), a comment (left out by the
    /// client), the review request, a label, the self-assignment, a rename and a force push.
    private static let pullTimeline = "[" + [
        #"{"event": "committed", "sha": "3333333333333333333333333333333333333333", "message": "Start the feature", "#
            + #""author": {"name": "Stub User", "date": "2026-11-10T08:50:00Z"}}"#,
        #"{"event": "committed", "sha": "\#(headSHA)", "message": "Finish the feature\n\nDetails", "#
            + #""author": {"name": "Stub User", "date": "2026-11-12T13:20:00Z"}}"#,
        #"{"id": 9001, "event": "commented", "actor": \#(reviewer), "created_at": "2026-11-12T14:00:00Z"}"#,
        #"{"id": 9002, "event": "review_requested", "actor": \#(user), "created_at": "2026-11-12T13:30:00Z", "#
            + #""requested_reviewer": \#(reviewer)}"#,
        #"{"id": 9003, "event": "labeled", "actor": \#(user), "created_at": "2026-11-12T13:31:00Z", "#
            + #""label": {"name": "enhancement", "color": "84b6eb"}}"#,
        #"{"id": 9004, "event": "assigned", "actor": \#(user), "created_at": "2026-11-12T13:32:00Z", "#
            + #""assignee": \#(user)}"#,
        #"{"id": 9005, "event": "renamed", "actor": \#(user), "created_at": "2026-11-12T13:33:00Z", "#
            + #""rename": {"from": "Feature", "to": "Add feature"}}"#,
        #"{"id": 9006, "event": "head_ref_force_pushed", "actor": \#(user), "created_at": "2026-11-12T15:40:00Z"}"#,
    ].joined(separator: ", ") + "]"

    /// Issue #2's timeline: a label and an assignment.
    private static let issueTimeline = "[" + [
        #"{"id": 9101, "event": "labeled", "actor": \#(reviewer), "created_at": "2026-11-12T09:01:00Z", "#
            + #""label": {"name": "bug", "color": "d73a4a"}}"#,
        #"{"id": 9102, "event": "assigned", "actor": \#(user), "created_at": "2026-11-12T09:02:00Z", "#
            + #""assignee": \#(user)}"#,
    ].joined(separator: ", ") + "]"

    /// The node ids of PR #1 and issue #2, by number, for their own reactions (`ItemReactions`).
    private static let itemNumbers = ["PR_stub1": 1, "I_stub2": 2]

    /// PR #1's and issue #2's own reactions: none unless `-HistqStubPageSeed YES` (three +1, `stub`'s among them, and
    /// a heart on #1; one +1 by `stub` on #2).
    private static func itemSeed(_ number: Int) -> [(kind: String, count: Int, mine: Bool)] {
        guard GitHubStub.seedsPage else { return [] }
        return number == 1 ? [("+1", 3, true), ("heart", 1, false)] : [("+1", 1, true)]
    }

    /// GraphQL `repository.issueOrPullRequest(number:)` with its node id and reaction groups, the writes of this run
    /// applied: PR #1 and issue #2; another number is null, as GitHub answers one that does not exist.
    private static func itemReactions(_ number: Int) -> (status: Int, body: String) {
        guard let node = itemNumbers.first(where: { $0.value == number })?.key else {
            return (200, #"{"data": {"repository": {"issueOrPullRequest": null}}}"#)
        }
        let written = writes.withLock { $0.reactions[node] } ?? [:]
        let groups = reacted(itemSeed(number), written).map { reaction in
            let content = reactionNames.first { $0.0 == reaction.kind }?.1 ?? ""
            return #"{"content": "\#(content)", "viewerHasReacted": \#(reaction.mine), "#
                + #""reactors": {"totalCount": \#(reaction.count)}}"#
        }
        let typename = number == 1 ? "PullRequest" : "Issue"
        return (200, #"{"data": {"repository": {"issueOrPullRequest": {"__typename": "\#(typename)", "#
            + #""id": "\#(node)", "reactionGroups": [\#(groups.joined(separator: ", "))]}}}}"#)
    }

    /// GitHub's reactions, in its picker's order: REST `content` and GraphQL `ReactionContent`.
    private static let reactionNames = [
        ("+1", "THUMBS_UP"), ("-1", "THUMBS_DOWN"), ("laugh", "LAUGH"), ("hooray", "HOORAY"),
        ("confused", "CONFUSED"), ("heart", "HEART"), ("rocket", "ROCKET"), ("eyes", "EYES"),
    ]

    /// A seeded comment as `issues/<number>/comments` lists it, with its node id and GitHub's `reactions` rollup
    /// (counts only: who reacted is in the GraphQL answer). Its body goes in as JSON text (an edited one may have any
    /// character), its HTML escaped.
    private static func conversationComment(_ seed: Seed, on number: Int) -> String {
        let page = number == 1 ? "pull/1" : "issues/\(number)"
        return """
            {"id": \(seed.id), "node_id": "IC_stub\(seed.id)", "user": \(seed.own ? user : reviewer),
             "author_association": "\(seed.own ? "OWNER" : "COLLABORATOR")",
             "body": "\(jsonText(seed.body))", "body_html": "<p>\(jsonText(HostedHTML.escape(seed.body)))</p>",
             "html_url": "https://github.com/stub/stub/\(page)#issuecomment-\(seed.id)",
             "created_at": "2026-11-12T\(seed.time):00Z", "updated_at": "2026-11-12T\(seed.time):00Z",
             "reactions": \(rollup("\(reactionsBase)/issues/comments/\(seed.id)", seed.reactions))}
            """
    }

    /// PR #1's issue comments: `pullSeed`'s with this run's writes, or the generated ones of `-HistqPRStubComments`.
    private static var pullComments: String {
        generatedComments ?? written(pullSeed).map { conversationComment($0, on: 1) }.joined(separator: ", ")
    }

    /// DEBUG `-HistqPRStubComments <n>` (up to 600): PR #1's issue comments are n generated ones instead of
    /// `pullSeed`'s, a minute apart from 12:00, for a conversation longer than the panel. Every third has a long line
    /// of code, which a fit page must wrap. Each has a node id: `stub`'s (every second) are its to edit and delete
    /// (the stub keeps no write to them).
    private static let generatedComments: String? = {
        guard let count = generatedCount else { return nil }
        return (0..<count).map { index in
            let id = 10_000 + index
            let text = "Comment \(index + 1) of a long conversation."
            let line = "let total = items.map { $0.price * $0.count }.reduce(0, +); "
            let code = index % 3 != 2 ? "" : "<pre><code>\(String(repeating: line, count: 4))</code></pre>"
            let date = String(format: "2026-11-12T%02d:%02d:00Z", 12 + index / 60, index % 60)
            return """
                {"id": \(id), "node_id": "IC_stub\(id)", "user": \(index.isMultiple(of: 2) ? reviewer : user),
                 "author_association": "\(index.isMultiple(of: 2) ? "COLLABORATOR" : "OWNER")",
                 "body": "\(text)",
                 "body_html": "<p>\(text)</p>\(code)",
                 "html_url": "https://github.com/stub/stub/pull/1#issuecomment-\(id)",
                 "created_at": "\(date)", "updated_at": "\(date)"}
                """
        }.joined(separator: ", ")
    }()

    /// DEBUG `-HistqPRStubComments <n>`: how many generated general comments every stub kind serves on #1 (at most
    /// 600); nil without the flag.
    static let generatedCount: Int? = AppState.launchFlag("-HistqPRStubComments").flatMap(Int.init)
        .flatMap { $0 >= 0 ? min($0, 600) : nil }

    /// The generated comment `index` as Markdown (GitLab's and Bitbucket's stubs): `generatedComments`' text, and
    /// every third its long line of code in a fence.
    static func generatedMarkdown(_ index: Int) -> String {
        let text = "Comment \(index + 1) of a long conversation."
        guard index % 3 == 2 else { return text }
        let line = "let total = items.map { $0.price * $0.count }.reduce(0, +); "
        return text + "\n\n```\n" + String(repeating: line, count: 4) + "\n```"
    }

    /// The generated comment `index`'s time on 2026-11-12 ("HH:mm"): a minute apart from 12:00.
    static func generatedTime(_ index: Int) -> String {
        String(format: "%02d:%02d", 12 + index / 60, index % 60)
    }

    /// DEBUG `-HistqGitHubStubFiles <n>`: how many files every stub kind's #1 changes; nil without the flag.
    private static let fileCount: Int? = AppState.launchFlag("-HistqGitHubStubFiles").flatMap(Int.init)

    /// The paths of the files `-HistqGitHubStubFiles` adds after a stub's `own` files of #1 (`generated-0002.txt`
    /// after one), each added with `generatedHunk`: none without the flag, or when n is not over `own`.
    static func generatedFiles(after own: Int) -> [String] {
        guard let count = fileCount, count > own else { return [] }
        return (own + 1...count).map { String(format: "generated-%04d.txt", $0) }
    }

    /// A generated file's patch: its one added line.
    static let generatedHunk = "@@ -0,0 +1 @@\n+A generated line."

    /// The generated files as a git diff's text (Bitbucket's), `old` and `new` its path prefixes.
    static func generatedGitDiff(after own: Int, old: String = "a/", new: String = "b/") -> String {
        generatedFiles(after: own).map { path in
            "diff --git \(old)\(path) \(new)\(path)\nnew file mode 100644\nindex 0000000..5555555\n--- /dev/null\n"
                + "+++ \(new)\(path)\n\(generatedHunk)\n"
        }.joined()
    }

    /// `array` (a JSON array's text) with `items` (JSON values' texts) after its own.
    static func appending(_ items: [String], to array: String) -> String {
        guard !items.isEmpty, let end = array.lastIndex(of: "]") else { return array }
        let own = array[..<end].trimmingCharacters(in: .whitespacesAndNewlines)
        return own + (own.hasSuffix("[") ? "" : ", ") + items.joined(separator: ", ") + array[end...]
    }

    /// DEBUG `-HistqStubPageSeed YES`: the stubs serve the extra data of the host-like pages (Phases 15-17); without
    /// it each stub serves exactly its Phase 14 data.
    static let seedsPage = AppState.launchFlag("-HistqStubPageSeed") == "YES"

    /// PR #1's inline review comments on `feature.txt`, as GitHub lists them: thread A (root 811 on lines 4-6,
    /// unresolved) with `stub`'s reply 812, which GitHub files in a review of its own (`replyReview`, 702), and
    /// thread B (root 813 on line 10, resolved), both roots in review 701; with this run's edits and deletions, then
    /// its new inline comments.
    private static var reviewComments: String {
        let writes = writes.withLock { $0 }
        let seeds: [(id: Int, review: Int, root: Int?, body: String, time: String)] = [
            (811, 701, nil, "Could the three steps be one sentence?", "14:55"),
            (812, 702, 811, "I kept the list: it reads better.", "16:00"),
            (813, 701, nil, "Show the output flag in the usage too.", "14:57"),
        ]
        return "[" + (seeds.compactMap { seed in
            let path = "pulls/comments/\(seed.id)"
            guard !writes.deleted.contains(path) else { return nil }
            return reviewComment(seed.id, review: seed.review, root: seed.root, body: writes.edits[path] ?? seed.body,
                                 at: seed.time)
        } + suggestionSeed + writes.inline.map(writtenReviewComment)).joined(separator: ", ") + "]"
    }

    /// With `-HistqStubPageSeed YES`, `reviewer`'s suggested change on `feature.txt`'s line 1, the title (thread C, open, in
    /// no review: it shows at its time, 13:05), with the `body_html` github.com renders for a ```` ```suggestion ````
    /// block (a "Suggested change" box holding a diff table, as read from the API on 2026-11-24).
    private static var suggestionSeed: [String] {
        guard GitHubStub.seedsPage, !writes.withLock({ $0.deleted.contains("pulls/comments/815") }) else { return [] }
        let body = "Name what it does.\n\n```suggestion\n# Feature: check the input\n```"
        func row(_ kind: String, _ text: String) -> String {
            #"<tr class=\"border-0\"><td class=\"blob-num blob-num-\#(kind) text-right border-0 px-2 py-1 lh-default\" "#
                + #"data-line-number=\"1\"></td><td class=\"border-0 px-2 py-1 blob-code-inner blob-code-\#(kind) "#
                + #"js-blob-code-\#(kind) blob-code-marker-\#(kind)\">\#(text)</td></tr>"#
        }
        let html = #"<p>Name what it does.</p>\n<div class=\"my-2 border rounded-2 js-suggested-changes-blob diff-view "#
            + #"js-check-hidden-unicode\" id=\"\"><div class=\"f6 p-2 lh-condensed border-bottom d-flex\"><div "#
            + #"class=\"flex-auto flex-items-center color-fg-muted\">Suggested change</div></div><div itemprop=\"text\" "#
            + #"class=\"blob-wrapper data file rounded-0\"><table class=\"d-table tab-size mb-0 width-full\" "#
            + #"data-paste-markdown-skip=\"\"><tbody>"#
            + row("deletion", "# Feature")
            + row("addition", #"# Feature<span class=\"x x-first x-last\">: check the input</span>"#)
            + #"</tbody></table></div><div class=\"js-apply-changes\"></div></div>"#
        let hunk = #"@@ -1,5 +1,14 @@\n # Feature"#
        return ["""
            {"id": 815, "node_id": "PRRC_stub815", "pull_request_review_id": null, "author_association": "COLLABORATOR",
             "path": "feature.txt", "start_line": null, "original_start_line": null, "start_side": null, "line": 1,
             "original_line": 1, "side": "RIGHT", "diff_hunk": "\(hunk)", "commit_id": "\(headSHA)",
             "original_commit_id": "\(headSHA)", "user": \(reviewer),
             "body": "\(jsonText(writes.withLock { $0.edits["pulls/comments/815"] } ?? body))", "body_html": "\(html)",
             "html_url": "https://github.com/stub/stub/pull/1#discussion_r815",
             "created_at": "2026-11-12T13:05:00Z", "updated_at": "2026-11-12T13:05:00Z"}
            """]
    }

    /// A comment of thread A (root 811: lines 4-6, the numbered list) or B (root 813: line 10, the usage line), by
    /// `reviewer` for a root and `stub` for a reply (`ownReviewComments`). Its `diff_hunk` is GitHub's: the file
    /// patch's hunk header, then its rows down to the commented line; a reply repeats its root's lines and hunk. Its
    /// reactions are the ones `stub` gave it in this run (none seeded).
    private static func reviewComment(_ id: Int, review: Int, root: Int?, body: String, at time: String) -> String {
        let reactions = reacted([], writes.withLock { $0.reactions["PRRC_stub\(id)"] } ?? [:])
        let onList = (root ?? id) == 811
        let lines = onList
            ? #""start_line": 4, "original_start_line": 4, "start_side": "RIGHT", "line": 6, "original_line": 6"#
            : #""start_line": null, "original_start_line": null, "start_side": null, "line": 10, "original_line": 10"#
        let hunk = onList ? listHunk : listHunk + #"\n+\n+Usage:\n+\n+    feature --input file"#
        let reply = root.map { #" "in_reply_to_id": \#($0),"# } ?? ""
        return """
            {"id": \(id), "node_id": "PRRC_stub\(id)", "pull_request_review_id": \(review),\(reply)
             "author_association": "\(root == nil ? "COLLABORATOR" : "OWNER")",
             "path": "feature.txt", \(lines),
             "side": "RIGHT", "diff_hunk": "\(hunk)", "commit_id": "\(headSHA)", "original_commit_id": "\(headSHA)",
             "user": \(root == nil ? reviewer : user), "body": "\(jsonText(body))",
             "body_html": "<p>\(jsonText(HostedHTML.escape(body)))</p>",
             "html_url": "https://github.com/stub/stub/pull/1#discussion_r\(id)",
             "created_at": "2026-11-12T\(time):00Z", "updated_at": "2026-11-12T\(time):00Z",
             "reactions": \(rollup("\(reactionsBase)/pulls/comments/\(id)", reactions))}
            """
    }

    /// `feature.txt`'s hunk in `files` down to new line 6, the end of the numbered list.
    private static let listHunk = #"@@ -1,5 +1,14 @@\n # Feature\n-TODO: write the feature\n-old line"#
        + #"\n-another old line\n+The feature does three things:\n+\n+1. reads the input\n+2. checks it"#
        + #"\n+3. writes the output"#

    /// The GraphQL node ids of threads A and B.
    private static let threadA = "PRRT_stub811", threadB = "PRRT_stub813"
    /// The GraphQL node id of the seeded suggestion's thread (`suggestionSeed`).
    private static let suggestionThread = "PRRT_stub815"

    /// The review comments `stub` wrote: its reply 812 in thread A and the reply 814 a reply posts.
    private static let ownReviewComments: Set<Int> = [812, 814]

    /// GitHub's GraphQL API, matched by the operation's name in the query: `ReviewThreadStates` (the two threads'
    /// states, joined on their roots' ids, so another PR's empty comments join none), `CommentViewerStates` (the
    /// asked comments' rights and `stub`'s reactions), `stub`'s reaction added or removed (`setReaction`) and a
    /// resolve or unresolve of thread A or B, which succeeds without changing anything. Like GitHub, an unknown
    /// operation or thread gets 200 with `errors`.
    private static func graphQL(_ body: Data?) -> (status: Int, body: String) {
        let request = body.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] }
        let query = request?["query"] as? String ?? ""
        let input = (request?["variables"] as? [String: Any])?["input"] as? [String: Any] ?? [:]
        if let answer = pendingGraphQL(query, input) { return answer }
        if query.contains("CommentViewerStates") {
            return commentViewerStates((request?["variables"] as? [String: Any])?["ids"] as? [String] ?? [])
        }
        if query.contains("ItemReactions") {
            return itemReactions((request?["variables"] as? [String: Any])?["number"] as? Int ?? 0)
        }
        // The issue page's extras (`-HistqStubPageSeed YES`: issue #2 with comment 820 pinned, a type, a field set and
        // one unset, two sub-issues); the projects' titles refused as without `read:project`, their count read.
        if query.contains("IssueExtras") {
            guard GitHubStub.seedsPage else {
                return (200, #"{"data": {"repository": {"pinnedIssueFields": {"nodes": []}, "#
                    + #""issue": {"viewerCanUpdate": true}}}}"#)
            }
            return (200, #"{"data": {"repository": {"pinnedIssueFields": {"nodes": [{"name": "Priority"}]}, "#
                + #""issue": {"viewerCanUpdate": true, "#
                + #""issueType": {"name": "Bug", "pinnedFields": [{"name": "Priority"}, {"name": "Effort"}]}, "#
                + #""pinnedIssueComment": {"pinnedAt": "2026-11-13T09:00:00Z", "#
                + #""pinnedBy": {"login": "stub", "avatarUrl": null, "databaseId": 1}, "#
                + #""issueComment": {"databaseId": 820}}, "parent": null, "#
                + #""subIssuesSummary": {"total": 2, "completed": 1}, "#
                + #""issueDependenciesSummary": {"blockedBy": 0, "blocking": 1}, "#
                + #""issueFieldValues": {"nodes": [{"value": "High", "field": {"name": "Priority"}}]}}}}}"#)
        }
        // PR #1 closes issue #2 (`-HistqStubPageSeed YES`).
        if query.contains("PullRequestExtras") {
            let nodes = GitHubStub.seedsPage ? #"{"number": 2, "title": "Crash when opening an empty repository", "#
                + #""state": "OPEN", "url": null, "repository": {"nameWithOwner": "stub/stub"}}"# : ""
            return (200, #"{"data": {"repository": {"pullRequest": {"closingIssuesReferences": {"nodes": [\#(nodes)]}}}}}"#)
        }
        // The merged box's Revert of #1 (`-HistqPRMergeable merged`): GitHub opens #3, the create form's pull request.
        if query.contains("PullRequestNodeID") {
            return (200, #"{"data": {"repository": {"pullRequest": {"id": "PR_stub_1"}}}}"#)
        }
        if query.contains("RevertPullRequest") {
            return (200, #"{"data": {"revertPullRequest": {"revertPullRequest": {"number": 3}}}}"#)
        }
        if query.contains("ItemProjects") {
            return (200, #"{"errors": [{"type": "INSUFFICIENT_SCOPES", "message": "needs read:project"}]}"#)
        }
        if query.contains("ItemProjectCount") {
            return (200, #"{"data": {"repository": {"issueOrPullRequest": {"projectItems": {"totalCount": 1}}}}}"#)
        }
        // `contains` is case-sensitive: `UnminimizeComment` does not contain `MinimizeComment`.
        let unminimize = query.contains("UnminimizeComment")
        if unminimize || query.contains("MinimizeComment") {
            return setMinimized(request?["variables"] as? [String: Any], hidden: !unminimize)
        }
        // Neither name contains the other.
        if query.contains("AddReaction") || query.contains("RemoveReaction") {
            return setReaction(request?["variables"] as? [String: Any], added: query.contains("AddReaction"))
        }
        // `contains` is case-sensitive, so neither operation's name is in the other's: the order does not matter.
        let unresolve = query.contains("UnresolveReviewThread")
        if unresolve || query.contains("ResolveReviewThread") {
            let id = (request?["variables"] as? [String: Any])?["threadId"] as? String
            guard let id, [threadA, threadB].contains(id) else {
                return (200, #"{"data": null, "errors": [{"message": "Could not resolve to a node with this id."}]}"#)
            }
            let field = unresolve ? "unresolveReviewThread" : "resolveReviewThread"
            return (200, #"{"data": {"\#(field)": {"thread": {"isResolved": \#(!unresolve)}}}}"#)
        }
        guard query.contains("ReviewThreadStates") else {
            return (200, #"{"data": null, "errors": [{"message": "Unknown operation."}]}"#)
        }
        // GitHub lets the viewer resolve only an unresolved thread and unresolve only a resolved one. The roots' ids
        // are in `fullDatabaseId`, the only id github.com is asked for, a string for A and a number for B, so both
        // threads joining proves each form decodes. The pending review's line comments have their own threads too,
        // their first comment PENDING, as GitHub lists them (a reply then goes into the thread).
        let suggestion = GitHubStub.seedsPage ? [(suggestionThread, "\"815\"", false, "SUBMITTED")] : []
        let pending = writes.withLock { $0.pendingExists ? livePending($0) : [] }
            .filter { $0.replyTo == nil }.map { (pendingThreadID($0), "\"\($0.id)\"", false, "PENDING") }
        let threads = [(threadA, "\"811\"", false, "SUBMITTED"), (threadB, "813", true, "SUBMITTED")] + suggestion
            + pending
        let nodes = threads.map { id, root, resolved, state in
            """
            {"id": "\(id)", "isResolved": \(resolved), "isOutdated": false, "viewerCanResolve": \(!resolved),
             "viewerCanUnresolve": \(resolved),
             "comments": {"nodes": [{"fullDatabaseId": \(root), "state": "\(state)"}]}}
            """
        }.joined(separator: ", ")
        return (200, #"{"data": {"repository": {"pullRequest": {"reviewThreads": {"nodes": [\#(nodes)], "#
            + #""pageInfo": {"hasNextPage": false, "endCursor": null}}}}}}"#)
    }

    /// `CommentViewerStates`: the asked node ids' comments as `nodes(ids:)` answers them, in the order asked, each
    /// with its database id as github.com gives it (`fullDatabaseId`, a string), `stub`'s rights (edit and delete its
    /// own only) and the 8 reaction groups with the ones it gave marked; with `-HistqStubPageSeed YES` also its hidden
    /// state (`hiddenState`), `stub` (an owner) free to hide or unhide any comment. An unknown id is null with a
    /// `NOT_FOUND` error, as GitHub answers a comment deleted since the REST read.
    private static func commentViewerStates(_ ids: [String]) -> (status: Int, body: String) {
        let nodes = ids.map { nodeID -> String in
            guard let state = viewerState(of: nodeID) else { return "null" }
            let groups = reactionNames.map { rest, graphQL in
                #"{"content": "\#(graphQL)", "viewerHasReacted": \#(state.mine.contains(rest))}"#
            }.joined(separator: ", ")
            let hidden = !GitHubStub.seedsPage ? "" : hiddenState(of: nodeID).map { #", "isMinimized": true, "#
                + #""minimizedReason": "\#($0)", "viewerCanMinimize": false, "viewerCanUnminimize": true"#
            } ?? #", "isMinimized": false, "minimizedReason": null, "viewerCanMinimize": true, "#
                + #""viewerCanUnminimize": false"#
            return """
                {"__typename": "\(state.typename)", "fullDatabaseId": "\(state.id)", "viewerCanUpdate": \(state.own),
                 "viewerCanDelete": \(state.own), "reactionGroups": [\(groups)]\(hidden)}
                """
        }.joined(separator: ", ")
        let errors = ids.filter { viewerState(of: $0) == nil }.map {
            #"{"type": "NOT_FOUND", "path": ["nodes"], "#
                + #""message": "Could not resolve to a node with the global id of '\#($0)'."}"#
        }
        let tail = errors.isEmpty ? "" : #", "errors": [\#(errors.joined(separator: ", "))]"#
        return (200, #"{"data": {"nodes": [\#(nodes)]}\#(tail)}"#)
    }

    /// With `-HistqStubPageSeed YES`, `reviewer`'s comment 801 on #1 hidden as outdated.
    private static let hiddenSeed = ["IC_stub801": "outdated"]

    /// A comment's hidden reason as GitHub reads it back (`outdated`, `off-topic`…): the seed's or this run's
    /// (`setMinimized`); nil while it shows.
    private static func hiddenState(of nodeID: String) -> String? {
        let writes = writes.withLock { $0 }
        if let reason = writes.minimized[nodeID] { return reason }
        return writes.unminimized.contains(nodeID) ? nil : hiddenSeed[nodeID]
    }

    /// GraphQL `minimizeComment` (`hidden`, with a github.com classifier) or `unminimizeComment` of a seeded comment
    /// (its node id), kept for the next load; an unknown node or classifier gets 200 with `errors`, as on GitHub.
    private static func setMinimized(_ variables: [String: Any]?, hidden: Bool) -> (status: Int, body: String) {
        let subject = variables?["subjectId"] as? String ?? ""
        let classifier = variables?["classifier"] as? String ?? ""
        let classifiers = ["ABUSE", "DUPLICATE", "LOW_QUALITY", "OFF_TOPIC", "OUTDATED", "RESOLVED", "SPAM"]
        guard let state = viewerState(of: subject), state.typename.hasSuffix("Comment"),
              !hidden || classifiers.contains(classifier)
        else {
            return (200, #"{"data": null, "errors": [{"type": "NOT_FOUND", "#
                + #""message": "Could not resolve to a node."}]}"#)
        }
        writes.withLock { writes in
            if hidden {
                writes.minimized[subject] = classifier.lowercased().replacingOccurrences(of: "_", with: "-")
                writes.unminimized.remove(subject)
            } else {
                writes.minimized[subject] = nil
                writes.unminimized.insert(subject)
            }
        }
        let field = hidden ? "minimizeComment" : "unminimizeComment"
        let payload = hidden ? "minimizedComment" : "unminimizedComment"
        return (200, #"{"data": {"\#(field)": {"\#(payload)": {"isMinimized": \#(hidden)}}}}"#)
    }

    /// A node id's comment: a conversation comment (`IC_stub<id>`: `pullSeed`, `issueSeed`, or a generated one of
    /// `-HistqPRStubComments`, `stub`'s at an odd index) or a review comment (`PRRC_stub<id>`: 811 to 814); whether
    /// `stub` wrote it, and the REST names of the reactions it gave.
    private static func viewerState(of nodeID: String) -> (typename: String, id: Int, own: Bool, mine: [String])? {
        if nodeID.hasPrefix("IC_stub"), let id = Int(nodeID.dropFirst("IC_stub".count)) {
            if id >= 10_000 { return ("IssueComment", id, !(id - 10_000).isMultiple(of: 2), []) }
            guard let seed = (pullSeed + issueSeed).first(where: { $0.id == id }) else { return nil }
            let written = writes.withLock { $0.reactions[nodeID] } ?? [:]
            return ("IssueComment", id, seed.own, reacted(seed.reactions, written).filter(\.mine).map(\.kind))
        }
        if let number = itemNumbers[nodeID] {
            let written = writes.withLock { $0.reactions[nodeID] } ?? [:]
            return (number == 1 ? "PullRequest" : "Issue", number, false,
                    reacted(itemSeed(number), written).filter(\.mine).map(\.kind))
        }
        if nodeID.hasPrefix("PRRC_stub"), let id = Int(nodeID.dropFirst("PRRC_stub".count)), (811...814).contains(id) {
            let written = writes.withLock { $0.reactions[nodeID] } ?? [:]
            return ("PullRequestReviewComment", id, ownReviewComments.contains(id),
                    reacted([], written).filter(\.mine).map(\.kind))
        }
        // A live comment of `stub`'s pending review: its own (a reaction on it goes by this node id).
        if nodeID.hasPrefix("PRRC_stub"), let id = Int(nodeID.dropFirst("PRRC_stub".count)),
           writes.withLock({ $0.pendingExists && livePending($0).contains { $0.id == id } }) {
            let written = writes.withLock { $0.reactions[nodeID] } ?? [:]
            return ("PullRequestReviewComment", id, true, reacted([], written).filter(\.mine).map(\.kind))
        }
        return nil
    }

    private static let checkRun = """
        {"id": 901, "name": "build", "status": "completed", "conclusion": "success",
         "html_url": "https://github.com/stub/stub/runs/901",
         "started_at": "2026-11-12T16:31:00Z", "completed_at": "2026-11-12T16:35:00Z"}
        """

    private static let commits = """
        [{"sha": "3333333333333333333333333333333333333333", "html_url": "https://github.com/stub/stub/commit/3333333",
          "commit": {"message": "Start the feature", "author": {"name": "Stub User", "email": "stub@histq.invalid",
                     "date": "2026-11-10T08:50:00Z"}}, "author": \(user)},
         {"sha": "\(headSHA)", "html_url": "https://github.com/stub/stub/commit/1111111",
          "commit": {"message": "Finish the feature", "author": {"name": "Stub User", "email": "stub@histq.invalid",
                     "date": "2026-11-12T16:20:00Z"}}, "author": \(user)}]
        """

    private static let files = """
        [{"sha": "4444444444444444444444444444444444444444", "filename": "feature.txt", "status": "modified",
          "additions": 12, "deletions": 3, "changes": 15,
          "patch": "@@ -1,5 +1,14 @@\\n # Feature\\n-TODO: write the feature\\n-old line\\n-another old line\\n+The feature does three things:\\n+\\n+1. reads the input\\n+2. checks it\\n+3. writes the output\\n+\\n+Usage:\\n+\\n+    feature --input file\\n+\\n+See the docs for details.\\n+Done.\\n End."}]
        """

    /// A `-HistqGitHubStubFiles` file of #1, added with one line.
    private static func generatedFile(_ path: String) -> String {
        #"{"sha": "\#(createdSHA)", "filename": "\#(path)", "status": "added", "additions": 1, "deletions": 0, "#
            + #""changes": 1, "patch": "\#(jsonText(generatedHunk))"}"#
    }

    /// #1's `changed_files`: `feature.txt` and the generated files.
    private static var changedFiles: Int { 1 + generatedFiles(after: 1).count }

    private static func search(_ items: [String]) -> String {
        #"{"total_count": \#(items.count), "incomplete_results": false, "items": [\#(items.joined(separator: ", "))]}"#
    }
}

/// `GitHubStub`'s data in GitLab's REST v4 shapes, for `GitLabClient` (`-HistqHostingStubKind gitlab`): user `stub`,
/// open merge request !1 "Add feature" (`feature` into `main` of the same project, 2 commits, 1 changed file, approved
/// by `reviewer`, a head pipeline and 1 commit status) with `reviewer`'s general thread and `stub`'s reply (resolvable,
/// open), two diff discussions on `feature.txt` (A on lines 4-6 with `stub`'s reply, unresolved; B on line 10,
/// resolved), then `stub`'s comment and a system note, its `detailed_merge_status` as `-HistqPRMergeable
/// true|false|null` says (`mergeable`, `conflict`, `checking`), open issue #2 assigned to `stub` with `reviewer`'s
/// thread and `stub`'s reply, then `stub`'s note, the project's labels and users. The GraphQL `NoteStates` read gives
/// each note's rights (`stub` may edit and delete only its own) and awards (one by `stub`), and !1's and issue #2's own
/// global ids and awards (`itemAwards`: seeded only with `-HistqStubPageSeed YES`; `stub`'s adds and removes kept in
/// `writes`). A reply to a general
/// thread or comment (!1's and issue #2's) and a resolve of a general thread (REST on !1, GraphQL
/// `discussionToggleResolve` on issue #2) are kept in memory (`writes`), so the next load shows them. The other
/// writes answer as GitLab does and change nothing: a note, a reply to A or B, resolve/unresolve of A or B, approve,
/// unapprove, a change request (GraphQL), a merge (409 unless pinned to the head), close/reopen, and a create that
/// always makes !3. A rebase of !1 answers 202 and then reads as running for one read of !1 and done after it (with a
/// `merge_error` under `-HistqStubFailWrites YES`). With `-HistqStubPageSeed YES` !1 has the merge box's fields (2
/// commits behind, `stub` may merge, the source branch deleted, no squash), its approvals say approval is optional
/// (`approvals_required` 0) and the project merges with a merge commit, squash off by default;
/// `-HistqPRMergeable blocked` then makes it need 2 approvals (1 left), `detailed_merge_status` `not_approved`.
/// Anything else is 404.
enum GitLabStub {
    static let repository = HostedRepository(host: "gitlab.com", owner: "stub", name: "stub")

    static func client() -> GitLabClient? {
        try? GitLabClient(host: repository.host, session: GitHubStub.session) { _ in GitHubStub.token }
    }

    /// The status and JSON body for a request of the stub session to gitlab.com (`body`: the request's).
    static func reply(method: String, url: URL, body: Data?) -> (status: Int, body: String) {
        let project = "/api/v4/projects/stub%2Fstub"
        let mr1 = "\(project)/merge_requests/1", mr3 = "\(project)/merge_requests/3"
        let query = url.query() ?? ""
        let json = body.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] } ?? [:]
        let path = url.path(percentEncoded: true)
        switch (method, path) {
        case ("PUT", "\(mr1)/rebase"):
            writes.withLock { $0.rebaseReads = 1 }
            return (202, #"{"rebase_in_progress": true}"#)
        case ("PUT", "\(mr1)/merge"):
            guard json["sha"] as? String == GitHubStub.headSHA else {
                return (409, #"{"message": "SHA does not match HEAD of source branch"}"#)
            }
            return (200, mergeRequest(1, full: true))
        case ("POST", "\(mr1)/approve"):
            guard json["sha"].map({ $0 as? String == GitHubStub.headSHA }) ?? true else {
                return (409, #"{"message": "SHA does not match HEAD of source branch"}"#)
            }
            return (201, #"{"approved": true, "approved_by": [\#(approver(reviewer)), \#(approver(user))]}"#)
        case ("POST", "\(mr1)/unapprove"):
            return (201, #"{"approved": true, "approved_by": [\#(approver(reviewer))]}"#)
        case ("POST", "/api/graphql"):
            if (json["query"] as? String)?.contains("NoteStates") == true { return noteStates(json) }
            if (json["query"] as? String)?.contains("discussionToggleResolve") == true { return toggleResolve(json) }
            // Neither name contains the other.
            if let query = json["query"] as? String,
               query.contains("awardEmojiAdd") || query.contains("awardEmojiRemove") {
                return setAward(json, added: query.contains("awardEmojiAdd"))
            }
            guard (json["query"] as? String)?.contains("mergeRequestRequestChanges") == true else { return notFound }
            return (200, #"{"data": {"mergeRequestRequestChanges": {"errors": [], "mergeRequest": {"iid": "1"}}}}"#)
        case ("POST", "\(mr1)/notes"): return (201, note(803, by: user, body: "Thanks.", at: "17:00"))
        case ("POST", "\(mr1)/discussions"):
            return json["position"] == nil ? newThread(json, on: mr1) : newDiffDiscussion(json)
        case ("POST", "\(project)/issues/2/discussions"): return newThread(json, on: "\(project)/issues/2")
        // A `description` (the description's edit) is kept for the next load.
        case ("PUT", mr1):
            if let text = json["description"] as? String { GitHubStub.editDescription("pr1", text) }
            return (200, mergeRequest(1, full: true))
        case ("POST", "\(project)/issues/2/notes"): return (201, note(804, by: user, body: "Thanks.", at: "17:00"))
        case ("PUT", "\(project)/issues/2"):
            if let text = json["description"] as? String { GitHubStub.editDescription("issue2", text) }
            return (200, issue)
        // A create always makes !3, whatever the form sent; its follow-ups (reviewers, labels, assignees) succeed.
        case ("POST", "\(project)/merge_requests"): return (201, mergeRequest(3, full: true))
        case ("PUT", mr3): return (200, mergeRequest(3, full: true))
        case let ("POST", path) where path.hasPrefix("\(mr1)/discussions/") && path.hasSuffix("/notes"):
            let id = path.split(separator: "/").dropLast().last.map(String.init)
            if let id, mrGeneral.contains(id) { return replyToGeneral(id, json) }
            guard let id, [threadA, threadB].contains(id) else { return notFound }
            return (201, diffNote(814, by: user, body: "Thanks, done.", onList: id == threadA, resolved: id == threadB,
                                  at: "17:00"))
        case let ("POST", path) where path.hasPrefix("\(project)/issues/2/discussions/") && path.hasSuffix("/notes"):
            let id = path.split(separator: "/").dropLast().last.map(String.init)
            guard let id, issueGeneral.contains(id) else { return notFound }
            return replyToGeneral(id, json)
        case let (method, path) where ["PUT", "DELETE"].contains(method)
            && (path.hasPrefix("\(mr1)/notes/") || path.hasPrefix("\(project)/issues/2/notes/")):
            let discussions = path.hasPrefix(mr1) ? mrDiscussions : issueDiscussions
            return editOrDelete(method, Int(path.split(separator: "/").last ?? "") ?? 0, json, in: discussions)
        case let ("PUT", path) where path.hasPrefix("\(mr1)/discussions/"):
            let id = String(path.dropFirst("\(mr1)/discussions/".count))
            if id == generalThread {
                writes.withLock { $0.resolved[id] = query.contains("resolved=true") }
                return (200, mrDiscussions[0].json)
            }
            guard [threadA, threadB].contains(id) else { return notFound }
            return (200, discussion(id, resolved: query.contains("resolved=true")).json)
        case let (method, path) where path.hasPrefix("\(mr1)/draft_notes"):
            return draftNotes(method, String(path.dropFirst("\(mr1)/draft_notes".count)), json)
        // The seeded suggestion in a batch (`ids: [77]`), as its own apply.
        case ("PUT", "/api/v4/suggestions/batch_apply") where GitHubStub.seedsPage:
            guard (json["ids"] as? [Int]) == [77] else { return (400, #"{"message": "A suggestion is not applicable."}"#) }
            let applied = writes.withLock { writes in
                defer { writes.suggestionApplied = true }
                return writes.suggestionApplied
            }
            return applied ? (400, #"{"message": "A suggestion is not applicable."}"#)
                : (200, #"[{"id": 77, "from_line": 1, "to_line": 1, "appliable": false, "applied": true}]"#)
        // The seeded suggestion (`-HistqStubPageSeed YES`), applied once: GitLab answers an applied one with 400.
        case ("PUT", "/api/v4/suggestions/77/apply") where GitHubStub.seedsPage:
            let applied = writes.withLock { writes in
                defer { writes.suggestionApplied = true }
                return writes.suggestionApplied
            }
            return applied ? (400, #"{"message": "A suggestion is not applicable."}"#)
                : (200, #"{"id": 77, "from_line": 1, "to_line": 1, "appliable": false, "applied": true}"#)
        case ("GET", _): break
        default: return notFound
        }
        switch path {
        case "/api/v4/user": return (200, user)
        case project:
            let rules = GitHubStub.seedsPage ? #", "merge_method": "merge", "squash_option": "default_off""# : ""
            return (200, #"{"id": 3001, "name": "stub", "path_with_namespace": "stub/stub", "default_branch": "main", "#
                + #""visibility": "private", "http_url_to_repo": "https://gitlab.com/stub/stub.git"\#(rules)}"#)
        case "\(project)/labels": return (200, "[\(labels)]")
        case "\(project)/users": return (200, "[\(user), \(reviewer)]")
        // The badges' roles (`-HistqStubPageSeed YES` only): `stub` owns the project, `reviewer` is a developer.
        case "\(project)/members/all":
            return (200, !GitHubStub.seedsPage ? "[]"
                : #"[{"id": 1001, "username": "stub", "access_level": 50}, "#
                    + #"{"id": 1002, "username": "reviewer", "access_level": 30}]"#)
        // The open list and My MRs (`author_id`) have !1; no merge request asks `stub` for a review.
        case "\(project)/merge_requests":
            let open = query.contains("state=opened") && !query.contains("reviewer_id=")
            return (200, open ? "[\(mergeRequest(1, full: false))]" : "[]")
        case mr1: return (200, mergeRequest(1, full: true))
        case "\(mr1)/notes":
            return (200, "[\(note(801, by: reviewer, body: "Nice work.", at: "14:00")), \(systemNote)]")
        case "\(mr1)/discussions": return (200, "[" + mrDiscussions.map(\.json).joined(separator: ", ") + "]")
        case "\(mr1)/approvals":
            return (200, #"{"approved": true, "approved_by": [\#(approver(reviewer))]\#(approvalRules)}"#)
        case "\(mr1)/reviewers":
            return (200, #"[{"user": \#(reviewer), "state": "approved", "created_at": "2026-11-10T09:00:00Z"}]"#)
        // GitLab lists a merge request's commits newest first.
        case "\(mr1)/commits":
            return (200, "[\(commit(GitHubStub.headSHA, "Finish the feature", "2026-11-12T16:20:00Z")), "
                + "\(commit("3333333333333333333333333333333333333333", "Start the feature", "2026-11-10T08:50:00Z"))]")
        case "\(mr1)/diffs":
            return (200, GitHubStub.appending(GitHubStub.generatedFiles(after: 1).map(generatedDiff), to: diffs))
        case "\(mr1)/resource_state_events", "\(mr1)/resource_label_events", "\(mr1)/resource_milestone_events":
            return (200, GitHubStub.seedsPage ? resourceEvents(path) : "[]")
        case "\(project)/issues/2/resource_label_events" where GitHubStub.seedsPage:
            return (200, issueLabelEvents)
        // Another item's resource events are none, as GitLab answers an item without any.
        case let path where path.hasSuffix("/resource_state_events") || path.hasSuffix("/resource_label_events")
            || path.hasSuffix("/resource_milestone_events"):
            return (200, "[]")
        case mr3: return (200, mergeRequest(3, full: true))
        case "\(mr3)/notes", "\(mr3)/discussions", "\(mr3)/diffs", "\(mr3)/reviewers": return (200, "[]")
        case "\(mr3)/approvals": return (200, #"{"approved": false, "approved_by": []}"#)
        case "\(mr3)/commits":
            return (200, "[\(commit(createdSHA, "Polish feature (pushed)", "2026-11-12T17:00:00Z"))]")
        case "\(project)/repository/commits/\(GitHubStub.headSHA)/statuses":
            return (200, """
                [{"id": 901, "name": "build", "status": "success", "allow_failure": false,
                  "target_url": "https://gitlab.com/stub/stub/-/jobs/901",
                  "started_at": "2026-11-12T16:31:00Z", "finished_at": "2026-11-12T16:35:00Z"}]
                """)
        case let path where path.hasPrefix("\(project)/repository/commits/") && path.hasSuffix("/statuses"):
            return (200, "[]")
        case "\(project)/issues": return (200, "[\(issue)]")
        case "\(project)/issues/2": return (200, issue)
        case "\(project)/issues/2/notes":
            return (200, "[\(note(802, by: user, body: "I can reproduce it on 0.1.", at: "11:00"))]")
        case "\(project)/issues/2/discussions":
            return (200, "[" + issueDiscussions.map(\.json).joined(separator: ", ") + "]")
        default: return notFound
        }
    }

    private static let notFound = (404, #"{"message": "404 Not Found"}"#)

    private static let user = """
        {"id": 1001, "username": "stub", "name": "Stub User", "web_url": "https://gitlab.com/stub",
         "avatar_url": "https://gitlab.com/uploads/-/system/user/avatar/1001/avatar.png"}
        """

    private static let reviewer = """
        {"id": 1002, "username": "reviewer", "name": "Reviewer", "web_url": "https://gitlab.com/reviewer",
         "avatar_url": "https://gitlab.com/uploads/-/system/user/avatar/1002/avatar.png"}
        """

    private static func approver(_ user: String) -> String {
        #"{"user": \#(user), "approved_at": "2026-11-12T15:00:00Z"}"#
    }

    /// `-HistqPRMergeable` (default true) as `detailed_merge_status`: `mergeable`, `conflict`, or `checking`; with
    /// `-HistqStubPageSeed YES` also `blocked`, `not_approved` (2 approvals required); `-HistqPRDraft YES` makes a
    /// mergeable !1 `draft_status`.
    private static let mergeStatus = switch AppState.launchFlag("-HistqPRMergeable") {
    case "false": "conflict"
    case "null": "checking"
    case "blocked" where GitHubStub.seedsPage: "not_approved"
    default: GitHubStub.servesDraft ? "draft_status" : "mergeable"
    }

    /// With `-HistqStubPageSeed YES`, !1's approvals' Enterprise Edition fields: none required (optional), or 2 with 1
    /// left when `-HistqPRMergeable blocked`; `stub` may approve and has not. Empty without the seed.
    private static let approvalRules = !GitHubStub.seedsPage ? ""
        : mergeStatus == "not_approved"
        ? #", "approvals_required": 2, "approvals_left": 1, "user_can_approve": true, "user_has_approved": false"#
        : #", "approvals_required": 0, "approvals_left": 0, "user_can_approve": true, "user_has_approved": false"#

    /// GitLab's own rebase of !1 (`PUT .../rebase`): let through `-HistqStubFailWrites YES`, which fails it later
    /// through `merge_error`, as GitLab reports a rebase that failed.
    static func isRebase(method: String, url: URL) -> Bool {
        method == "PUT" && url.host() == repository.host
            && url.path(percentEncoded: true) == "/api/v4/projects/stub%2Fstub/merge_requests/1/rebase"
    }

    /// !1's merge box fields: with `-HistqStubPageSeed YES` 2 commits behind, `stub` may merge, the source branch
    /// deleted on merge, no squash; once a rebase started, `rebase_in_progress` for one read (`Writes.rebaseReads`),
    /// then done, with a `merge_error` under `-HistqStubFailWrites YES`.
    private static func mergeBoxFields() -> String {
        let seeded = !GitHubStub.seedsPage ? "" : #", "diverged_commits_count": 2, "user": {"can_merge": true}, "#
            + #""force_remove_source_branch": true, "squash_on_merge": false"#
        let running = writes.withLock { writes -> Bool? in
            guard let reads = writes.rebaseReads else { return nil }
            if reads > 0 { writes.rebaseReads = reads - 1 }
            return reads > 0
        }
        guard let running else { return seeded }
        let error = !running && GitHubStub.failsWrites ? #""Rebase failed: the stub cannot rebase. Please rebase locally""#
            : "null"
        return seeded + #", "rebase_in_progress": \#(running), "merge_error": \#(error)"#
    }

    /// !3's head commit.
    private static let createdSHA = "5555555555555555555555555555555555555555"

    /// !1, or !3 as a create makes it; `full` is the single merge request (`render_html`, label names, the head
    /// pipeline), else a list's row (labels with details).
    private static func mergeRequest(_ iid: Int, full: Bool) -> String {
        let created = iid == 3
        let title = created ? "Polish feature (pushed)" : "Add feature"
        let body = created ? "Polishes the feature." : "Adds the feature branch's work."
        let head = created ? createdSHA : GitHubStub.headSHA
        let edited = created ? nil : GitHubStub.editedDescription("pr1")
        let bodies = edited.map {
            #""description": "\#(GitHubStub.jsonText($0))", "#
                + #""description_html": "<p>\#(GitHubStub.jsonText(HostedHTML.escape($0)))</p>""#
        } ?? #""description": "\#(body)", "description_html": "<p>\#(body)</p>""#
        let labels = created ? "" : full ? #""enhancement""#
            : ##"{"name": "enhancement", "color": "#a2eeef", "description": "New feature"}"##
        let pipeline = !full || created ? "" : """
            , "head_pipeline": {"id": 9001, "status": "success", "ref": "refs/merge-requests/1/head", "sha": "\(head)",
             "web_url": "https://gitlab.com/stub/stub/-/pipelines/9001", "created_at": "2026-11-12T16:30:00Z",
             "started_at": "2026-11-12T16:31:00Z", "finished_at": "2026-11-12T16:36:00Z"}
            """
        return """
            {"id": \(500 + iid), "iid": \(iid), "title": "\(title)", \(bodies),
             "state": "opened", "draft": \(GitHubStub.servesDraft && !created),
             "author": \(user),
             "assignees": [\(user)], "reviewers": [\(reviewer)], "labels": [\(labels)],
             "web_url": "https://gitlab.com/stub/stub/-/merge_requests/\(iid)", "source_branch": "feature",
             "target_branch": "main", "source_project_id": 3001, "target_project_id": 3001, "sha": "\(head)",
             "diff_refs": {"base_sha": "\(GitHubStub.baseSHA)", "head_sha": "\(head)",
                           "start_sha": "\(GitHubStub.baseSHA)"},
             "created_at": "2026-11-10T09:00:00Z", "updated_at": "2026-11-12T16:30:00Z",
             "detailed_merge_status": "\(created ? "mergeable" : mergeStatus)",
             "changes_count": "\(created ? 1 : 1 + GitHubStub.generatedFiles(after: 1).count)",
             "user_notes_count": \(created ? 0 : 6)\(pipeline)\(created || !full ? "" : mergeBoxFields())\(
                created || !full ? "" : mergeRequestSidebar)}
            """
    }

    /// With `-HistqStubPageSeed YES`, !1's sidebar fields: milestone 1.0 (the one its milestone event sets) and 1h 30m
    /// estimated, 45m spent. Empty without the seed.
    private static let mergeRequestSidebar = !GitHubStub.seedsPage ? ""
        : #", "milestone": {"id": 61, "iid": 1, "title": "1.0", "due_date": "2026-12-01"}, "time_stats": "#
            + #"{"time_estimate": 5400, "total_time_spent": 2700, "human_time_estimate": "1h 30m", "#
            + #""human_total_time_spent": "45m"}"#

    private static let labels = """
        {"id": 1, "name": "enhancement", "color": "#a2eeef", "description": "New feature"},
        {"id": 2, "name": "bug", "color": "#d73a4a", "description": "Something is not working"},
        {"id": 3, "name": "documentation", "color": "#0075ca"}
        """

    /// Issue #2; with `-HistqStubPageSeed YES` its sidebar fields too: no milestone, and time tracking with neither an
    /// estimate nor time spent ("No estimate or time spent").
    private static var issue: String {
        let description = GitHubStub.editedDescription("issue2").map(GitHubStub.jsonText)
            ?? "Steps: open an empty folder."
        return """
        {"id": 602, "iid": 2, "title": "Crash when opening an empty repository", "state": "opened",
         "description": "\(description)", "author": \(reviewer), "assignees": [\(user)],
         "labels": [{"name": "bug", "color": "#d73a4a"}], "web_url": "https://gitlab.com/stub/stub/-/issues/2",
         "user_notes_count": 3, "created_at": "2026-11-11T08:00:00Z", "updated_at": "2026-11-12T10:00:00Z"\(
            !GitHubStub.seedsPage ? "" : #", "milestone": null, "time_stats": {"time_estimate": 0, "#
                + #""total_time_spent": 0, "human_time_estimate": null, "human_total_time_spent": null}"#)}
        """
    }

    /// A plain note (a comment) at `time` on 2026-11-12, or a general thread's note (`DiscussionNote`, resolvable)
    /// when `resolved` is given. `body` goes in as JSON text (`GitHubStub.jsonText` for a written one).
    private static func note(_ id: Int, by author: String, body: String, at time: String, resolved: Bool? = nil)
        -> String
    {
        let kind = resolved.map { #""type": "DiscussionNote", "resolvable": true, "resolved": \#($0)"# }
            ?? #""type": null, "resolvable": false"#
        return """
            {"id": \(id), \(kind), "body": "\(body)", "author": \(author), "created_at": "2026-11-12T\(time):00Z",
             "system": false}
            """
    }

    /// A seeded note, its REST JSON with what GitLab's GraphQL adds: its global id's type (`Note`, `DiscussionNote`,
    /// `DiffNote`), whether `stub` may edit and delete it (`adminNote`: its own), whether it may be resolved
    /// (`resolveNote`), and its awards (emoji name and the awarding user's id).
    private struct SeedNote {
        let id: Int
        let json: String
        let type: String
        let admin: Bool
        let resolvable: Bool
        var awards: [(name: String, user: Int)] = []
        /// A system note's GraphQL `systemNoteMetadata.action` and `systemNoteIconName` (seeded ones only).
        var system: (action: String, icon: String)? = nil
    }

    /// A seeded discussion: its REST id (the last segment of its global id), whether it is a lone comment, and
    /// GraphQL's `resolved`.
    private struct SeedDiscussion {
        let id: String
        let individual: Bool
        let resolved: Bool
        let notes: [SeedNote]

        var json: String {
            let notes = notes.map(\.json).joined(separator: ", ")
            return #"{"id": "\#(id)", "individual_note": \#(individual), "notes": [\#(notes)]}"#
        }
    }

    /// A general note: `stub`'s when `own`, else `reviewer`'s, in a resolvable thread (open unless `resolved`) when
    /// `threaded`, else a lone comment.
    private static func generalNote(
        _ id: Int, own: Bool, body: String, at time: String, threaded: Bool, resolved: Bool = false,
        awards: [(name: String, user: Int)] = []
    ) -> SeedNote {
        let json = note(id, by: own ? user : reviewer, body: body, at: time, resolved: threaded ? resolved : nil)
        return SeedNote(id: id, json: json, type: threaded ? "DiscussionNote" : "Note", admin: own,
                        resolvable: threaded, awards: awards)
    }

    /// The ids of !1's and issue #2's general threads, and of their lone general comments (805, 802).
    private static let generalThread = "c801c801c801c801c801c801c801c801c801c801"
    private static let issueThread = "c820c820c820c820c820c820c820c820c820c820"
    private static let mrComment = "0000000000000000000000000000000000000805"
    private static let issueComment = "0000000000000000000000000000000000000802"
    /// The general discussions a reply may go to, !1's and issue #2's.
    private static let mrGeneral: Set = [generalThread, mrComment]
    private static let issueGeneral: Set = [issueThread, issueComment]

    /// What this run wrote to the general discussions, by discussion id: the replies (id and body as JSON text) and
    /// the threads resolved or reopened. Each load reads it, so the next load after a write shows it.
    private struct Writes {
        var nextID = 900
        var replies: [String: [(id: Int, body: String)]] = [:]
        var resolved: [String: Bool] = [:]
        /// The notes edited (their new raw body) and deleted, by note id, on !1 and issue #2.
        var edits: [Int: String] = [:]
        var deleted: Set<Int> = []
        /// Whether `stub` (user 1001) has each award it added or removed, by note id and emoji name.
        var awards: [Int: [String: Bool]] = [:]
        /// The same on !1 or issue #2 itself, by its global id's `<Type>/<id>` (`MergeRequest/501`, `Issue/602`).
        var itemAwards: [String: [String: Bool]] = [:]
        /// The new diff discussions on !1, in order (`newDiffDiscussion`).
        var diffDiscussions: [SeedDiscussion] = []
        /// The new general threads ("Start thread"), by item path (`newThread`), in order.
        var threads: [String: [SeedDiscussion]] = [:]
        /// Once a rebase of !1 started: how many more reads of !1 still find it running (nil: none started).
        var rebaseReads: Int?
        /// `stub`'s draft notes on !1: the seed's (`-HistqStubPageSeed YES`) until published or deleted, and the ones
        /// added since, as GitLab lists them (`draftNotes`).
        var draftSeedKept = GitHubStub.seedsPage
        var drafts: [(id: Int, json: String)] = []
        /// The seeded suggestion 77 was applied (`PUT /suggestions/77/apply`).
        var suggestionApplied = false
    }

    /// The seeded draft note: on feature.txt's new line 2, the first added line (where `-HistqPRAction
    /// pending-comment` adds another).
    private static let draftSeed = (id: 41, json: """
        {"id": 41, "author_id": 1001, "merge_request_id": 501, "resolve_discussion": false, "discussion_id": null,
         "note": "Pending: say what the three things are for.", "commit_id": null, "line_code": null,
         "position": {"base_sha": "\(GitHubStub.baseSHA)", "start_sha": "\(GitHubStub.baseSHA)",
                      "head_sha": "\(GitHubStub.headSHA)", "old_path": "feature.txt", "new_path": "feature.txt",
                      "position_type": "text", "old_line": null, "new_line": 2, "line_range": null}}
        """)

    /// !1's draft notes (`rest` is the path after `draft_notes`): `GET` lists them, `POST` adds one by `stub` (a diff
    /// note's position as a new diff thread takes it, or a reply's `in_reply_to_discussion_id`; GitLab's 400 without
    /// a note or with a position not on !1's diff), `PUT /<id>` replaces one's `note` (its position kept; 404 when
    /// unknown, 400 without a note), `DELETE /<id>` deletes one (404 when unknown), `POST /bulk_publish` publishes them
    /// (each diff note becomes a new diff thread) and empties the list. Kept for the next load.
    private static func draftNotes(_ method: String, _ rest: String, _ json: [String: Any]) -> (status: Int, body: String) {
        func listed() -> [(id: Int, json: String)] {
            writes.withLock { ($0.draftSeedKept ? [draftSeed] : []) + $0.drafts }
        }
        switch (method, rest) {
        case ("GET", ""): return (200, "[" + listed().map(\.json).joined(separator: ", ") + "]")
        case ("POST", ""):
            guard let note = json["note"] as? String, !note.isEmpty else {
                return (400, #"{"message": "400 Bad request - note is missing"}"#)
            }
            let position = json["position"] as? [String: Any]
            if let position, position["head_sha"] as? String != GitHubStub.headSHA
                || position["position_type"] as? String != "text" {
                return (400, #"{"message": "400 Bad request - position is invalid"}"#)
            }
            let positionJSON = position.flatMap { try? JSONSerialization.data(withJSONObject: $0, options: [.sortedKeys]) }
                .map { String(decoding: $0, as: UTF8.self) } ?? "null"
            let discussion = (json["in_reply_to_discussion_id"] as? String).map { "\"\(GitHubStub.jsonText($0))\"" }
                ?? "null"
            let draft = writes.withLock { writes in
                writes.nextID += 1
                let draft = (id: writes.nextID, json: """
                    {"id": \(writes.nextID), "author_id": 1001, "merge_request_id": 501, "discussion_id": \(discussion),
                     "note": "\(GitHubStub.jsonText(note))", "position": \(positionJSON)}
                    """)
                writes.drafts.append(draft)
                return draft
            }
            return (201, draft.json)
        case ("POST", "/bulk_publish"):
            for draft in listed() {
                guard let object = try? JSONSerialization.jsonObject(with: Data(draft.json.utf8)) as? [String: Any],
                      let position = object["position"] as? [String: Any] else { continue }
                _ = newDiffDiscussion(["body": object["note"] ?? "", "position": position])
            }
            writes.withLock { writes in
                writes.draftSeedKept = false
                writes.drafts = []
            }
            return (204, "")
        case let ("PUT", rest):
            guard let note = json["note"] as? String, !note.isEmpty else {
                return (400, #"{"message": "400 Bad request - note is missing"}"#)
            }
            let id = Int(rest.dropFirst())
            // The seed, once edited, is kept as an added draft in its place (first), with the new note.
            let edited = writes.withLock { writes -> String? in
                if id == draftSeed.id, writes.draftSeedKept {
                    writes.draftSeedKept = false
                    writes.drafts.insert(draftSeed, at: 0)
                }
                guard let index = writes.drafts.firstIndex(where: { $0.id == id }),
                      var object = try? JSONSerialization.jsonObject(
                          with: Data(writes.drafts[index].json.utf8)) as? [String: Any]
                else { return nil }
                object["note"] = note
                guard let data = try? JSONSerialization.data(withJSONObject: object, options: [.sortedKeys]) else {
                    return nil
                }
                writes.drafts[index].json = String(decoding: data, as: UTF8.self)
                return writes.drafts[index].json
            }
            return edited.map { (200, $0) } ?? notFound
        case let ("DELETE", rest):
            let id = Int(rest.dropFirst())
            let found = writes.withLock { writes -> Bool in
                if id == draftSeed.id, writes.draftSeedKept {
                    writes.draftSeedKept = false
                    return true
                }
                guard let index = writes.drafts.firstIndex(where: { $0.id == id }) else { return false }
                writes.drafts.remove(at: index)
                return true
            }
            return found ? (204, "") : notFound
        default: return notFound
        }
    }

    /// `POST .../merge_requests/1/discussions` with a `position`: a new diff thread by `stub` on the head, kept for
    /// the next load and answered with it (201). Its position is GitLab's as sent (`position_type` text, the three
    /// shas of `diff_refs`, `old_path`/`new_path`, the line numbers, `line_range`); one without a body, or whose shas
    /// or paths are not !1's diff, is GitLab's 400.
    private static func newDiffDiscussion(_ json: [String: Any]) -> (status: Int, body: String) {
        guard let body = json["body"] as? String, !body.isEmpty, let position = json["position"] as? [String: Any],
              position["position_type"] as? String == "text", position["base_sha"] as? String == GitHubStub.baseSHA,
              position["start_sha"] as? String == GitHubStub.baseSHA,
              position["head_sha"] as? String == GitHubStub.headSHA, position["old_path"] is String,
              position["new_path"] is String, position["old_line"] is Int || position["new_line"] is Int,
              let positionData = try? JSONSerialization.data(withJSONObject: position, options: [.sortedKeys])
        else { return (400, #"{"message": "400 Bad request - position is invalid"}"#) }
        let discussion = writes.withLock { writes in
            writes.nextID += 1
            let id = writes.nextID
            let note = """
                {"id": \(id), "type": "DiffNote", "body": "\(GitHubStub.jsonText(body))", "author": \(user),
                 "created_at": "2026-11-12T\(replyTime(id)):00Z", "system": false, "resolvable": true,
                 "resolved": false, "position": \(String(decoding: positionData, as: UTF8.self))}
                """
            let discussion = SeedDiscussion(
                id: "d" + String(format: "%039d", id), individual: false, resolved: false,
                notes: [SeedNote(id: id, json: note, type: "DiffNote", admin: true, resolvable: true)])
            writes.diffDiscussions.append(discussion)
            return discussion
        }
        return (201, discussion.json)
    }

    /// `POST .../discussions` with only a body (GitLab's "Start thread"): a new resolvable general thread by `stub` on
    /// `item` (!1 or issue #2), kept for the next load and answered with it (201); one without a body is GitLab's 400.
    private static func newThread(_ json: [String: Any], on item: String) -> (status: Int, body: String) {
        guard let body = json["body"] as? String, !body.isEmpty else {
            return (400, #"{"message": "400 Bad request - body is missing"}"#)
        }
        let discussion = writes.withLock { writes in
            writes.nextID += 1
            let id = writes.nextID
            let note = generalNote(id, own: true, body: GitHubStub.jsonText(body), at: replyTime(id), threaded: true)
            let discussion = SeedDiscussion(id: "e" + String(format: "%039d", id), individual: false, resolved: false,
                                            notes: [note])
            writes.threads[item, default: []].append(discussion)
            return discussion
        }
        return (201, discussion.json)
    }

    private static let writes = OSAllocatedUnfairLock(uncheckedState: Writes())

    /// `PUT .../notes/<id>` (`{body}`, answered with the note) or `DELETE` (204) of a note of `discussions` (seeded
    /// or written, not a system note), kept for the next load; another one is 404.
    private static func editOrDelete(
        _ method: String, _ id: Int, _ json: [String: Any], in discussions: [SeedDiscussion]
    ) -> (status: Int, body: String) {
        guard id != 850, discussions.contains(where: { $0.notes.contains { $0.id == id } }) else { return notFound }
        if method == "DELETE" {
            writes.withLock { _ = $0.deleted.insert(id) }
            return (204, "")
        }
        guard let body = json["body"] as? String else { return (400, #"{"message": "body is missing"}"#) }
        writes.withLock { $0.edits[id] = body }
        let note = discussions.lazy.flatMap(\.notes).first { $0.id == id }
        return (200, note.map { edited($0.json, body: body) } ?? #"{"id": \#(id)}"#)
    }

    /// A note's JSON with `body` as its body (any text: the JSON is written again).
    private static func edited(_ json: String, body: String) -> String {
        guard var note = (try? JSONSerialization.jsonObject(with: Data(json.utf8))) as? [String: Any] else {
            return json
        }
        note["body"] = body
        guard let data = try? JSONSerialization.data(withJSONObject: note) else { return json }
        return String(decoding: data, as: UTF8.self)
    }

    /// `discussion` with this run's edits and deletions: nil once its last note is deleted, as GitLab drops it.
    private static func withEdits(_ discussion: SeedDiscussion) -> SeedDiscussion? {
        let (edits, deleted) = writes.withLock { ($0.edits, $0.deleted) }
        let notes = discussion.notes.filter { !deleted.contains($0.id) }.map { note in
            edits[note.id].map { body in
                SeedNote(id: note.id, json: edited(note.json, body: body), type: note.type, admin: note.admin,
                         resolvable: note.resolvable, awards: note.awards, system: note.system)
            } ?? note
        }
        guard !notes.isEmpty else { return nil }
        return SeedDiscussion(id: discussion.id, individual: discussion.individual, resolved: discussion.resolved,
                              notes: notes)
    }

    /// A reply by `stub` to the general discussion `id`, kept for the next load; answered with its note.
    private static func replyToGeneral(_ id: String, _ json: [String: Any]) -> (status: Int, body: String) {
        let body = GitHubStub.jsonText(json["body"] as? String ?? "")
        let noteID = writes.withLock { writes in
            writes.nextID += 1
            writes.replies[id, default: []].append((writes.nextID, body))
            return writes.nextID
        }
        let threaded = id == generalThread || id == issueThread
        let resolved = writes.withLock { $0.resolved[id] } ?? false
        return (201, generalNote(noteID, own: true, body: body, at: replyTime(noteID), threaded: threaded,
                                 resolved: resolved).json)
    }

    /// A written reply's time on 2026-11-12: after every seeded note, in the order they were written.
    private static func replyTime(_ id: Int) -> String {
        "17:" + String(format: "%02d", min(id - 900, 59))
    }

    /// GraphQL `awardEmojiAdd` or `awardEmojiRemove` (`added`) of `stub`'s on a note of !1 or issue #2 (by its global
    /// id, whose last segment is the note id), kept for the next load; another note gets the payload's `errors`.
    private static func setAward(_ json: [String: Any], added: Bool) -> (status: Int, body: String) {
        let variables = json["variables"] as? [String: Any] ?? [:]
        let field = added ? "awardEmojiAdd" : "awardEmojiRemove"
        let awardable = (variables["awardableId"] as? String) ?? ""
        // !1 or issue #2 itself (the global ids `NoteStates` gives them).
        if [itemID(mergeRequest: true), itemID(mergeRequest: false)].contains(awardable) {
            guard let name = variables["name"] as? String, !name.isEmpty else {
                return (200, #"{"data": {"\#(field)": {"errors": ["Name is not a valid emoji name"]}}}"#)
            }
            let key = String(awardable.dropFirst("gid://gitlab/".count))
            writes.withLock { $0.itemAwards[key, default: [:]][name] = added }
            return (200, #"{"data": {"\#(field)": {"errors": []}}}"#)
        }
        let id = awardable.split(separator: "/").last.flatMap { Int($0) }
        let known = (mrDiscussions + issueDiscussions).contains { $0.notes.contains { $0.id == id } }
        guard let id, known, let name = variables["name"] as? String, !name.isEmpty else {
            return (200, #"{"data": {"\#(field)": {"errors": ["Not found"]}}}"#)
        }
        writes.withLock { $0.awards[id, default: [:]][name] = added }
        return (200, #"{"data": {"\#(field)": {"errors": []}}}"#)
    }

    /// `note`'s awards with `stub`'s written ones (`Writes.awards`): one added once, one removed gone.
    private static func awarded(_ note: SeedNote) -> [(name: String, user: Int)] {
        withWritten(note.awards, writes.withLock { $0.awards[note.id] } ?? [:])
    }

    /// `awards` with `stub`'s `written` ones (by emoji name, added or removed): one added once, one removed gone.
    private static func withWritten(_ awards: [(name: String, user: Int)], _ written: [String: Bool])
        -> [(name: String, user: Int)]
    {
        var awards = awards
        for (name, added) in written.sorted(by: { $0.key < $1.key }) {
            let mine = awards.contains { $0 == (name, 1001) }
            if added, !mine { awards.append((name, 1001)) }
            if !added { awards.removeAll { $0 == (name, 1001) } }
        }
        return awards
    }

    /// !1's (`mergeRequest`) or issue #2's GraphQL global id (by their REST ids, 501 and 602).
    private static func itemID(mergeRequest: Bool) -> String {
        mergeRequest ? "gid://gitlab/MergeRequest/501" : "gid://gitlab/Issue/602"
    }

    /// !1's or issue #2's own awards: with `-HistqStubPageSeed YES` a thumbsup and a tada by `reviewer` on !1 and a
    /// thumbsup by `reviewer` on #2 (none without it), then this run's by `stub` (`Writes.itemAwards`).
    private static func itemAwards(mergeRequest: Bool) -> [(name: String, user: Int)] {
        let seeded: [(name: String, user: Int)] = !GitHubStub.seedsPage ? []
            : mergeRequest ? [("thumbsup", 1002), ("tada", 1002)] : [("thumbsup", 1002)]
        let key = String(itemID(mergeRequest: mergeRequest).dropFirst("gid://gitlab/".count))
        return withWritten(seeded, writes.withLock { $0.itemAwards[key] } ?? [:])
    }

    /// GraphQL `discussionToggleResolve` on issue #2's thread (by its global id), kept for the next load.
    private static func toggleResolve(_ json: [String: Any]) -> (status: Int, body: String) {
        let variables = json["variables"] as? [String: Any] ?? [:]
        guard variables["id"] as? String == "gid://gitlab/Discussion/\(issueThread)",
              let resolve = variables["resolve"] as? Bool
        else { return (200, #"{"data": {"discussionToggleResolve": null}, "errors": [{"message": "Not found"}]}"#) }
        writes.withLock { $0.resolved[issueThread] = resolve }
        return (200, #"{"data": {"discussionToggleResolve": {"errors": [], "discussion": {"resolved": \#(resolve)}}}}"#)
    }

    /// `discussion` with the replies this run wrote to it, after its own notes.
    private static func withReplies(_ discussion: SeedDiscussion) -> SeedDiscussion {
        let replies = writes.withLock { $0.replies[discussion.id] } ?? []
        guard !replies.isEmpty else { return discussion }
        let threaded = discussion.id == generalThread || discussion.id == issueThread
        let notes = replies.map { reply in
            generalNote(reply.id, own: true, body: reply.body, at: replyTime(reply.id), threaded: threaded,
                        resolved: discussion.resolved)
        }
        return SeedDiscussion(id: discussion.id, individual: false, resolved: discussion.resolved,
                              notes: discussion.notes + notes)
    }

    /// !1's discussions in GitLab's order: `reviewer`'s thread 801 (a thumbsup by `stub` and one by `reviewer`) with
    /// `stub`'s reply 806, diff discussions A and B, `stub`'s comment 805 after them (a heart by `reviewer`), so the
    /// diff threads sit between two general comments by time, and the push's system note; with this run's writes (its
    /// new diff threads last). With `-HistqPRStubComments` the general ones are the generated comments instead.
    private static var mrDiscussions: [SeedDiscussion] {
        if let generatedDiscussions {
            return (generatedDiscussions + [discussion(threadA, resolved: false), discussion(threadB, resolved: true)]
                + writes.withLock { $0.diffDiscussions }).compactMap(withEdits)
        }
        let resolved = writes.withLock { $0.resolved[generalThread] } ?? false
        return [SeedDiscussion]([
            withReplies(SeedDiscussion(id: generalThread, individual: false, resolved: resolved, notes: [
                generalNote(801, own: false, body: "Nice work.", at: "14:00", threaded: true, resolved: resolved,
                            awards: [("thumbsup", 1001), ("thumbsup", 1002)]),
                generalNote(806, own: true, body: "Thanks for the quick review.", at: "14:10", threaded: true,
                            resolved: resolved),
            ])),
            discussion(threadA, resolved: false), discussion(threadB, resolved: true),
            withReplies(SeedDiscussion(id: mrComment, individual: true, resolved: false, notes: [
                generalNote(805, own: true, body: "Rebased on main; the usage is in the readme too.", at: "15:30",
                            threaded: false, awards: [("heart", 1002)]),
            ])),
            SeedDiscussion(id: "0000000000000000000000000000000000000850", individual: true, resolved: false, notes: [
                SeedNote(id: 850, json: systemNote, type: "Note", admin: false, resolvable: false,
                         system: GitHubStub.seedsPage ? ("commit", "commit") : nil),
            ]),
        ] + pageSeedDiscussions + suggestionDiscussions
            + writes.withLock { $0.diffDiscussions + ($0.threads[mrPath] ?? []) })
            .compactMap(withEdits)
    }

    /// With `-HistqStubPageSeed YES`, `reviewer`'s suggested change on `feature.txt`'s line 1, the title (discussion
    /// C, open, at 12:55 so it heads the Activity; one excerpt row, so a shot shows it whole), its suggestion 77 appliable by `stub` until applied (`suggestionApplied`).
    private static var suggestionDiscussions: [SeedDiscussion] {
        guard GitHubStub.seedsPage else { return [] }
        let applied = writes.withLock { $0.suggestionApplied }
        let body = GitHubStub.jsonText(
            "Name what it does.\n\n```suggestion:-0+0\n# Feature: check the input\n```")
        let json = """
            {"id": 816, "type": "DiffNote", "body": "\(body)", "author": \(reviewer),
             "created_at": "2026-11-12T12:55:00Z", "system": false, "resolvable": true, "resolved": false,
             "position": {"base_sha": "\(GitHubStub.baseSHA)", "start_sha": "\(GitHubStub.baseSHA)",
              "head_sha": "\(GitHubStub.headSHA)", "old_path": "feature.txt", "new_path": "feature.txt",
              "position_type": "text", "old_line": 1, "new_line": 1},
             "suggestions": [{"id": 77, "from_line": 1, "to_line": 1, "appliable": \(!applied), "applied": \(applied),
              "from_content": "# Feature\\n", "to_content": "# Feature: check the input\\n"}]}
            """
        return [SeedDiscussion(id: "c816c816c816c816c816c816c816c816c816c816", individual: false, resolved: false,
                               notes: [SeedNote(id: 816, json: json, type: "DiffNote", admin: false, resolvable: true)])]
    }

    private static let mrPath = "/api/v4/projects/stub%2Fstub/merge_requests/1"

    /// With `-HistqStubPageSeed YES`, !1's Activity, first in time so a shot scrolled to the Activity shows each kind:
    /// `stub` asking `reviewer` for a review (a system note), `reviewer`'s thread 860 with 4 replies (`stub` and
    /// `reviewer` by turns), resolved by `stub`, and `reviewer`'s lone comment 865; later more system notes with
    /// GraphQL's action and icon: `reviewer`'s approval, a push with GitLab's own body (a commit list in HTML, which
    /// shows as inert text, and a compare link), and `stub` resolving all threads. None without the flag.
    private static let pageSeedDiscussions: [SeedDiscussion] = !GitHubStub.seedsPage ? [] : [
        seedSystemNote(870, by: user, body: "requested review from @reviewer", at: "13:00",
                       system: ("reviewer", "user")),
        SeedDiscussion(id: "c860c860c860c860c860c860c860c860c860c860", individual: false, resolved: true, notes: [
            generalNote(860, own: false, body: "Should the usage show the short flag too?", at: "13:20", threaded: true,
                        resolved: true),
            generalNote(861, own: true, body: "Both, I think.", at: "13:25", threaded: true, resolved: true),
            generalNote(862, own: false, body: "Then the readme needs it too.", at: "13:30", threaded: true,
                        resolved: true),
            generalNote(863, own: true, body: "Added there as well.", at: "13:35", threaded: true, resolved: true),
            generalNote(864, own: false, body: "Looks good now.", at: "13:40", threaded: true, resolved: true),
        ]),
        SeedDiscussion(id: "0000000000000000000000000000000000000865", individual: true, resolved: false, notes: [
            generalNote(865, own: false, body: "Ready for another look.", at: "13:45", threaded: false),
        ]),
        seedSystemNote(871, by: reviewer, body: "approved this merge request", at: "15:40",
                       system: ("approved", "check")),
        seedSystemNote(872, by: user, body: #"added 1 commit\n\n<ul><li>2222222 - Finish the feature</li></ul>"#
                       + #"\n\n[Compare with previous version](/stub/stub/-/merge_requests/1/diffs?diff_id=2)"#,
                       at: "16:21", system: ("commit", "commit")),
        seedSystemNote(873, by: user, body: "resolved all threads", at: "16:40", system: ("discussion", "comment")),
    ]

    /// A seeded system note alone in its discussion, with its GraphQL action and icon; `body` goes in as JSON text.
    private static func seedSystemNote(
        _ id: Int, by author: String, body: String, at time: String, system: (action: String, icon: String)
    ) -> SeedDiscussion {
        let json = """
            {"id": \(id), "type": null, "body": "\(body)", "author": \(author),
             "created_at": "2026-11-12T\(time):00Z", "system": true, "resolvable": false}
            """
        return SeedDiscussion(id: String(format: "%040d", id), individual: true, resolved: false, notes: [
            SeedNote(id: id, json: json, type: "Note", admin: false, resolvable: false, system: system),
        ])
    }

    /// With `-HistqStubPageSeed YES`, !1's resource events (`path` names the list): `stub` closing and reopening it,
    /// adding the `enhancement` label and setting milestone 1.0, all on 2026-11-12 after the last comment.
    private static func resourceEvents(_ path: String) -> String {
        if path.hasSuffix("resource_state_events") {
            return """
                [{"id": 31, "user": \(user), "created_at": "2026-11-12T16:45:00Z", "resource_type": "MergeRequest",
                  "resource_id": 501, "state": "closed"},
                 {"id": 32, "user": \(user), "created_at": "2026-11-12T16:47:00Z", "resource_type": "MergeRequest",
                  "resource_id": 501, "state": "reopened"}]
                """
        }
        if path.hasSuffix("resource_label_events") {
            return """
                [{"id": 41, "user": \(user), "created_at": "2026-11-12T16:50:00Z", "resource_type": "MergeRequest",
                  "resource_id": 501, "action": "add",
                  "label": {"id": 1, "name": "enhancement", "color": "#a2eeef", "description": "New feature"}}]
                """
        }
        return """
            [{"id": 51, "user": \(user), "created_at": "2026-11-12T16:55:00Z", "resource_type": "MergeRequest",
              "resource_id": 501, "action": "add", "milestone": {"id": 61, "iid": 1, "title": "1.0"}}]
            """
    }

    /// DEBUG `-HistqPRStubComments <n>`: !1's general discussions are n lone comments (`GitHubStub`'s generated
    /// ones in Markdown, at the same times), `reviewer`'s and `stub`'s by turns; nil without the flag.
    private static let generatedDiscussions: [SeedDiscussion]? = GitHubStub.generatedCount.map { count in
        (0..<count).map { index in
            let id = 10_000 + index
            let own = !index.isMultiple(of: 2)
            let body = GitHubStub.jsonText(GitHubStub.generatedMarkdown(index))
            let json = note(id, by: own ? user : reviewer, body: body, at: GitHubStub.generatedTime(index))
            return SeedDiscussion(id: String(format: "%040d", id), individual: true, resolved: false,
                                  notes: [SeedNote(id: id, json: json, type: "Note", admin: own, resolvable: false)])
        }
    }

    /// With `-HistqStubPageSeed YES`, issue #2's history: `reviewer` adding the `bug` label as they open it (a label
    /// event), `stub` assigning themselves (a system note) and changing the description (another); none without it.
    private static let issueLabelEvents = """
        [{"id": 42, "user": \(reviewer), "created_at": "2026-11-11T08:01:00Z", "resource_type": "Issue",
          "resource_id": 602, "action": "add", "label": {"id": 2, "name": "bug", "color": "#d73a4a"}}]
        """

    private static let issuePageSeedDiscussions: [SeedDiscussion] = !GitHubStub.seedsPage ? [] : [
        seedSystemNote(875, by: user, body: "assigned to @stub", at: "09:30", system: ("assignee", "user")),
        seedSystemNote(876, by: user, body: "changed the description", at: "10:45",
                       system: ("description", "pencil")),
    ]

    /// Issue #2's discussions: `reviewer`'s thread 820 (a thumbsup by `stub`) with `stub`'s reply 821, then `stub`'s
    /// comment 802 (with `-HistqStubPageSeed YES`, `issuePageSeedDiscussions` too); with this run's writes.
    private static var issueDiscussions: [SeedDiscussion] {
        let resolved = writes.withLock { $0.resolved[issueThread] } ?? false
        return [SeedDiscussion]([
            withReplies(SeedDiscussion(id: issueThread, individual: false, resolved: resolved, notes: [
                generalNote(820, own: false, body: "It also happens on a fresh clone.", at: "10:00", threaded: true,
                            resolved: resolved, awards: [("thumbsup", 1001)]),
                generalNote(821, own: true, body: "Thanks, I am on it.", at: "10:30", threaded: true,
                            resolved: resolved),
            ])),
            withReplies(SeedDiscussion(id: issueComment, individual: true, resolved: false, notes: [
                generalNote(802, own: true, body: "I can reproduce it on 0.1.", at: "11:00", threaded: false),
            ])),
        ] + issuePageSeedDiscussions + writes.withLock { $0.threads["/api/v4/projects/stub%2Fstub/issues/2"] ?? [] }).compactMap(withEdits)
    }

    /// `NoteStates`: !1's or issue #2's discussions (another item's are none) on one page, with what GraphQL adds to
    /// REST: global ids whose last segment is the REST id, each discussion's `resolved`, each note's rights and its
    /// awards with the user's global id (this run's by `stub` included), and the item's own global id and awards
    /// (`itemAwards`; another item has its id, `500 + iid` or `600 + iid`, and none).
    private static func noteStates(_ json: [String: Any]) -> (status: Int, body: String) {
        let isIssue = (json["query"] as? String)?.contains("issue(iid:") == true
        let iid = (json["variables"] as? [String: Any])?["iid"] as? String
        let discussions = isIssue ? (iid == "2" ? issueDiscussions : []) : (iid == "1" ? mrDiscussions : [])
        let known = iid == (isIssue ? "2" : "1")
        let itemID = known ? itemID(mergeRequest: !isIssue)
            : "gid://gitlab/\(isIssue ? "Issue" : "MergeRequest")/\((isIssue ? 600 : 500) + (iid.flatMap { Int($0) } ?? 0))"
        let itemAwards = (known ? itemAwards(mergeRequest: !isIssue) : []).map { award in
            #"{"name": "\#(award.name)", "user": {"id": "gid://gitlab/User/\#(award.user)"}}"#
        }
        let nodes = discussions.map { discussion in
            let notes = discussion.notes.map { note in
                let awards = awarded(note).map { award in
                    #"{"name": "\#(award.name)", "user": {"id": "gid://gitlab/User/\#(award.user)"}}"#
                }
                let system = note.system.map {
                    #", "systemNoteIconName": "\#($0.icon)", "systemNoteMetadata": {"action": "\#($0.action)"}"#
                } ?? ""
                return """
                    {"id": "gid://gitlab/\(note.type)/\(note.id)",
                     "userPermissions": {"adminNote": \(note.admin), "resolveNote": \(note.resolvable)},
                     "awardEmoji": {"nodes": [\(awards.joined(separator: ", "))]}\(system)}
                    """
            }.joined(separator: ", ")
            // With the page seed, a resolved discussion says who resolved it (`stub`) and when.
            let resolver = discussion.resolved && GitHubStub.seedsPage
                ? #""resolvedAt": "2026-11-12T16:40:00Z", "resolvedBy": {"id": "gid://gitlab/User/1001", "#
                    + #""username": "stub", "name": "Stub User"}, "# : ""
            return #"{"id": "gid://gitlab/Discussion/\#(discussion.id)", "resolved": \#(discussion.resolved), "#
                + resolver
                + #""notes": {"nodes": [\#(notes)]}}"#
        }.joined(separator: ", ")
        return (200, #"{"data": {"project": {"\#(isIssue ? "issue" : "mergeRequest")": {"id": "\#(itemID)", "#
            + #""awardEmoji": {"nodes": [\#(itemAwards.joined(separator: ", "))]}, "discussions": {"#
            + #""nodes": [\#(nodes)], "pageInfo": {"hasNextPage": false, "endCursor": null}}}}}}"#)
    }

    /// GitLab's own note of a push: never a comment.
    /// With `-HistqStubPageSeed YES`, GitLab's real body: the commit list in HTML and the compare link.
    private static let systemNote = """
        {"id": 850, "type": null, "body": "\(systemNoteBody)", "author": \(user),
         "created_at": "2026-11-12T16:20:00Z", "system": true, "resolvable": false}
        """
    private static let systemNoteBody = !GitHubStub.seedsPage ? "added 1 commit"
        : #"added 1 commit\n\n<ul><li>\#(GitHubStub.headSHA) - Finish the feature &amp; <code>main</code></li></ul>"#
            + #"\n\n[Compare with previous version](/stub/stub/-/merge_requests/1/diffs?diff_id=2)"#

    /// The ids of diff discussions A and B.
    private static let threadA = "a811a811a811a811a811a811a811a811a811a811"
    private static let threadB = "b813b813b813b813b813b813b813b813b813b813"

    /// Discussion A (root 811 by `reviewer` on lines 4-6 with `stub`'s reply 812) or B (root 813 on line 10), every
    /// note `resolved` as given.
    private static func discussion(_ id: String, resolved: Bool) -> SeedDiscussion {
        func seed(_ id: Int, own: Bool, body: String, onList: Bool, at time: String) -> SeedNote {
            SeedNote(id: id, json: diffNote(id, by: own ? user : reviewer, body: body, onList: onList,
                                            resolved: resolved, at: time),
                     type: "DiffNote", admin: own, resolvable: true)
        }
        let notes = id == threadA
            ? [seed(811, own: false, body: "Could the three steps be one sentence?", onList: true, at: "14:55"),
               seed(812, own: true, body: "I kept the list: it reads better.", onList: true, at: "16:00")]
            : [seed(813, own: false, body: "Show the output flag in the usage too.", onList: false, at: "14:57")]
        return SeedDiscussion(id: id, individual: false, resolved: resolved, notes: notes)
    }

    /// A note on `feature.txt` at the head: new lines 4-6 (the numbered list) or new line 10 (the usage line).
    private static func diffNote(
        _ id: Int, by author: String, body: String, onList: Bool, resolved: Bool, at time: String
    ) -> String {
        let range = !onList ? "" : #", "line_range": {"start": {"type": "new", "old_line": null, "new_line": 4}, "#
            + #""end": {"type": "new", "old_line": null, "new_line": 6}}"#
        return """
            {"id": \(id), "type": "DiffNote", "body": "\(body)", "author": \(author),
             "created_at": "2026-11-12T\(time):00Z", "system": false, "resolvable": true, "resolved": \(resolved),\(
                resolved && GitHubStub.seedsPage
                    ? #" "resolved_by": \#(user), "resolved_at": "2026-11-12T16:40:00Z","# : "")
             "position": {"base_sha": "\(GitHubStub.baseSHA)", "start_sha": "\(GitHubStub.baseSHA)",
              "head_sha": "\(GitHubStub.headSHA)", "old_path": "feature.txt", "new_path": "feature.txt",
              "position_type": "text", "old_line": null, "new_line": \(onList ? 6 : 10)\(range)}}
            """
    }

    private static func commit(_ sha: String, _ title: String, _ date: String) -> String {
        """
        {"id": "\(sha)", "short_id": "\(sha.prefix(8))", "title": "\(title)", "message": "\(title)",
         "author_name": "Stub User", "author_email": "stub@histq.invalid", "authored_date": "\(date)",
         "web_url": "https://gitlab.com/stub/stub/-/commit/\(sha)"}
        """
    }

    /// `feature.txt`'s diff, the same patch as `GitHubStub`'s `files`.
    private static let diffs = """
        [{"old_path": "feature.txt", "new_path": "feature.txt", "a_mode": "100644", "b_mode": "100644",
          "new_file": false, "renamed_file": false, "deleted_file": false, "generated_file": false,
          "collapsed": false, "too_large": false,
          "diff": "@@ -1,5 +1,14 @@\\n # Feature\\n-TODO: write the feature\\n-old line\\n-another old line\\n+The feature does three things:\\n+\\n+1. reads the input\\n+2. checks it\\n+3. writes the output\\n+\\n+Usage:\\n+\\n+    feature --input file\\n+\\n+See the docs for details.\\n+Done.\\n End."}]
        """

    /// A `-HistqGitHubStubFiles` file's diff, added with one line.
    private static func generatedDiff(_ path: String) -> String {
        #"{"old_path": "\#(path)", "new_path": "\#(path)", "a_mode": "0", "b_mode": "100644", "new_file": true, "#
            + #""renamed_file": false, "deleted_file": false, "generated_file": false, "collapsed": false, "#
            + #""too_large": false, "diff": "\#(GitHubStub.jsonText(GitHubStub.generatedHunk))"}"#
    }
}

/// `GitHubStub`'s data in Bitbucket Cloud's 2.0 shapes, for `BitbucketCloudClient` (`-HistqHostingStubKind bitbucket`):
/// user `stub`, open pull request #1 "Add feature" (`feature` into `main` of the same repository, 2 commits, 1 changed
/// file, approved by `reviewer`, 1 commit status) with `reviewer`'s comment, their reply and `stub`'s reply to that,
/// two inline threads on `feature.txt` (A on lines 4-6 with `stub`'s reply, unresolved; B on line 10, resolved), a
/// deleted comment with `reviewer`'s live reply, then `stub`'s comment (the author's uuid against `/2.0/user` makes
/// `stub`'s comments editable and deletable, each a leaf), and open pull request #2 "Fix typo" by `reviewer` from the
/// fork `reviewer/stub` with `stub` as its reviewer (Checkout Locally is unavailable for it). Heads are abbreviated to
/// 12 hex digits, as Bitbucket gives them. The only writes are on #1's comments: a general comment or a reply
/// (`parent`), a new inline comment (`inline`), a resolve or reopen of a top-level one, and an edit or delete of any
/// comment, kept in memory
/// (`writes`), so the next load shows them. Any other write, and anything else, is 404.
enum BitbucketStub {
    static let repository = HostedRepository(host: "bitbucket.org", owner: "stub", name: "stub")
    /// The host the client's requests go to.
    static let apiHost = "api.bitbucket.org"

    static func client() -> BitbucketCloudClient {
        BitbucketCloudClient(session: GitHubStub.session) { _ in GitHubStub.token }
    }

    /// The status and JSON (or, for a diff, text) body for a request of the stub session to api.bitbucket.org
    /// (`body`: the request's).
    static func reply(method: String, url: URL, body: Data?) -> (status: Int, body: String) {
        let repo = "/2.0/repositories/stub/stub", pr1 = "\(repo)/pullrequests/1", pr2 = "\(repo)/pullrequests/2"
        let q = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems?.first { $0.name == "q" }?.value
        guard method == "GET" else { return write(method, url.path(percentEncoded: false), body, pr1: pr1) }
        switch url.path(percentEncoded: false) {
        case "/2.0/user": return (200, user)
        case repo:
            return (200, #"{"uuid": "{r-0001}", "full_name": "stub/stub", "name": "stub", "is_private": true, "#
                + #""mainbranch": {"name": "main"}}"#)
        case "/2.0/workspaces/stub/members": return page(#"{"user": \#(user)}"#, #"{"user": \#(reviewer)}"#)
        // All open has #1 and #2; `stub` opened #1 and is asked to review #2.
        case "\(repo)/pullrequests":
            if q?.hasPrefix("author.uuid") == true { return page(pullRequest(1)) }
            if q?.hasPrefix("reviewers.uuid") == true { return page(pullRequest(2)) }
            return page(pullRequest(1), pullRequest(2))
        case pr1: return (200, pullRequest(1))
        case pr2: return (200, pullRequest(2))
        case "\(pr1)/comments": return page(comments)
        // Bitbucket lists a pull request's commits newest first.
        case "\(pr1)/commits":
            return page(commit(GitHubStub.headSHA, "Finish the feature", "2026-11-12T16:20:00", parent: startSHA),
                        commit(startSHA, "Start the feature", "2026-11-10T08:50:00", parent: GitHubStub.baseSHA))
        case "\(pr1)/diff": return (200, diff + GitHubStub.generatedGitDiff(after: 1))
        // #1's history: opened at the first commit, updated with the second, approved by `reviewer`.
        case "\(pr1)/activity":
            return page(activityUpdate("2026-11-10T09:00:00", head: startSHA, reviewers: false),
                        activityUpdate("2026-11-10T09:02:00", head: startSHA, addsReviewer: true),
                        #"{"approval": {"date": "2026-11-12T15:00:00.000000+00:00", "user": \#(reviewer)}}"#,
                        activityUpdate("2026-11-12T13:20:00", head: GitHubStub.headSHA))
        case "\(pr1)/tasks": return page(tasks)
        case "\(pr1)/mergeability/checks":
            return page(#"{"type": "git_mergeability_check", "status": "PASSED", "required": true, "blocking": false}"#,
                        #"{"type": "current_user_permission_check", "status": "PASSED", "required": true}"#,
                        #"{"type": "standard_merge_check", "name": "1+ approval", "status": "PASSED", "required": true}"#,
                        #"{"type": "standard_merge_check", "name": "All tasks resolved", "#
                            + #""status": "\#(GitHubStub.seedsPage ? "FAILED" : "PASSED")", "required": true, "#
                            + #""blocking": \#(GitHubStub.seedsPage)}"#)
        case "\(pr2)/comments", "\(pr2)/activity", "\(pr2)/tasks", "\(pr2)/mergeability/checks": return page()
        case "\(pr2)/commits":
            return page(commit(forkSHA, "Fix a typo", "2026-11-13T09:00:00", parent: GitHubStub.baseSHA))
        case "\(pr2)/diff": return (200, "")
        case "\(repo)/commit/\(GitHubStub.headSHA.prefix(12))/statuses":
            return page("""
                {"key": "build", "name": "build", "state": "SUCCESSFUL",
                 "url": "https://bitbucket.org/stub/stub/pipelines/results/901",
                 "created_on": "2026-11-12T16:31:00.000000+00:00", "updated_on": "2026-11-12T16:35:00.000000+00:00"}
                """)
        case let path where path.hasPrefix("\(repo)/commit/") && path.hasSuffix("/statuses"): return page()
        // The head's Code Insights reports: a passed scan with its page, a failed coverage report without one.
        case "\(repo)/commit/\(GitHubStub.headSHA.prefix(12))/reports":
            return page(#"{"uuid": "{rep-1}", "title": "Security scan", "result": "PASSED", "report_type": "SECURITY", "#
                            + #""reporter": "Scanner", "link": "https://scanner.example/reports/1"}"#,
                        #"{"uuid": "{rep-2}", "title": "Coverage", "result": "FAILED", "report_type": "COVERAGE", "#
                            + #""reporter": "Coverage bot"}"#)
        case let path where path.hasPrefix("\(repo)/commit/") && path.hasSuffix("/reports"): return page()
        default: return notFound
        }
    }

    private static let notFound = (404, #"{"type": "error", "error": {"message": "Resource not found"}}"#)

    /// #1's comments: a general thread two replies deep, the inline threads, a deleted comment kept for its reply, and
    /// `stub`'s comment after the threads, so they sit between general comments by time; then this run's comments,
    /// and its edits and deletions (a deleted comment stays in the list, `deleted: true`, as Bitbucket keeps it).
    /// With `-HistqPRStubComments` the general ones are the generated comments instead.
    private static var comments: [String] {
        let writes = writes.withLock { $0 }
        let resolved = writes.resolved
        let inline = [
            comment(811, by: reviewer, body: "Could the three steps be one sentence?", at: "14:55",
                    inline: #"{"path": "feature.txt", "from": null, "to": 6, "start_from": null, "start_to": 4}"#),
            comment(812, by: user, body: "I kept the list: it reads better.", at: "16:00", parent: 811,
                    inline: #"{"path": "feature.txt", "from": null, "to": 6}"#),
            comment(813, by: reviewer, body: "Show the output flag in the usage too.", at: "14:57",
                    inline: #"{"path": "feature.txt", "from": null, "to": 10}"#, resolved: true),
        ]
        let comments = generatedComments.map { $0 + inline + writes.comments } ?? [
            comment(801, by: reviewer, body: "Nice work.", at: "14:00", resolved: resolved.contains(801)),
            comment(806, by: reviewer, body: "One more thing: a test for an empty input?", at: "14:10",
                    parent: 801),
            comment(807, by: user, body: "Added one in the second commit.", at: "14:20", parent: 806),
        ] + inline + [
            comment(809, by: reviewer, body: "", at: "15:00", deleted: true),
            comment(810, by: reviewer, body: "The link I removed is in the docs now.", at: "15:05", parent: 809),
            comment(805, by: user, body: "Rebased on main; the usage is in the readme too.", at: "15:30",
                    resolved: resolved.contains(805)),
        ] + writes.comments
        guard !writes.edits.isEmpty || !writes.deleted.isEmpty else { return comments }
        return comments.map { json in
            guard var comment = (try? JSONSerialization.jsonObject(with: Data(json.utf8))) as? [String: Any],
                  let id = comment["id"] as? Int else { return json }
            if writes.deleted.contains(id) {
                comment["deleted"] = true
                comment["content"] = ["raw": "", "markup": "markdown", "html": ""]
            } else if let raw = writes.edits[id] {
                comment["content"] = ["raw": raw, "markup": "markdown", "html": "<p>\(HostedHTML.escape(raw))</p>"]
            } else {
                return json
            }
            guard let data = try? JSONSerialization.data(withJSONObject: comment) else { return json }
            return String(decoding: data, as: UTF8.self)
        }
    }

    /// DEBUG `-HistqPRStubComments <n>`: #1's general comments are n generated ones (`GitHubStub`'s, in Markdown
    /// with their HTML, at the same times), `reviewer`'s and `stub`'s by turns; nil without the flag.
    private static let generatedComments: [String]? = GitHubStub.generatedCount.map { count in
        (0..<count).map { index in
            let markdown = GitHubStub.generatedMarkdown(index)
            let html = MarkdownHTML.html(markdown)
            return comment(10_000 + index, by: index.isMultiple(of: 2) ? reviewer : user,
                           body: GitHubStub.jsonText(markdown), at: GitHubStub.generatedTime(index),
                           html: GitHubStub.jsonText(html))
        }
    }

    /// What this run wrote on #1: its new general and inline comments (JSON, in order), the top-level ones it
    /// resolved, and the comments it edited (their new raw body) or deleted, by id.
    private struct Writes {
        var nextID = 900
        var comments: [String] = []
        var resolved: Set<Int> = []
        var edits: [Int: String] = [:]
        var deleted: Set<Int> = []
        var tasks: [(id: Int, body: String)] = []
        var taskStates: [Int: Bool] = [:]
        var deletedTasks: Set<Int> = []
    }

    private static let writes = OSAllocatedUnfairLock(uncheckedState: Writes())

    /// #1's comment writes: `POST .../comments` (a reply has `parent`, a new inline comment `inline`), answered with
    /// the comment by `stub`, and `POST`/`DELETE .../comments/<801|805>/resolve`; and on any of its comments not
    /// deleted, `PUT .../comments/<id>` (`content.raw`, answered with the comment) and `DELETE` (204). Anything else
    /// is 404.
    private static func write(_ method: String, _ path: String, _ body: Data?, pr1: String)
        -> (status: Int, body: String)
    {
        let json = body.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] } ?? [:]
        // #1's description (`PUT` with its title and reviewers sent back), kept for the next load.
        if method == "PUT", path == pr1, let text = json["description"] as? String, json["title"] is String,
           json["reviewers"] is [Any] {
            GitHubStub.editDescription("pr1", text)
            return (200, pullRequest(1))
        }
        // #1's tasks: a new one (`content.raw`), a state (`PUT`, `state`) or a delete of a listed one.
        if method == "POST", path == "\(pr1)/tasks", let raw = (json["content"] as? [String: Any])?["raw"] as? String {
            let id = writes.withLock { writes in
                writes.nextID += 1
                writes.tasks.append((writes.nextID, raw))
                return writes.nextID
            }
            return (201, tasks.first { $0.hasPrefix(#"{"id": \#(id),"#) } ?? "{}")
        }
        if ["PUT", "DELETE"].contains(method), path.hasPrefix("\(pr1)/tasks/"),
           let id = Int(path.dropFirst("\(pr1)/tasks/".count)), tasks.contains(where: { $0.hasPrefix(#"{"id": \#(id),"#) }) {
            if method == "DELETE" {
                writes.withLock { _ = $0.deletedTasks.insert(id) }
                return (204, "")
            }
            guard let state = json["state"] as? String else { return notFound }
            writes.withLock { $0.taskStates[id] = state == "RESOLVED" }
            return (200, tasks.first { $0.hasPrefix(#"{"id": \#(id),"#) } ?? "{}")
        }
        if ["PUT", "DELETE"].contains(method), path.hasPrefix("\(pr1)/comments/"),
           let id = Int(path.dropFirst("\(pr1)/comments/".count)) {
            return editOrDelete(method, id, json)
        }
        if method == "POST", path == "\(pr1)/comments", json["inline"] == nil,
           let raw = (json["content"] as? [String: Any])?["raw"] as? String {
            let parent = (json["parent"] as? [String: Any])?["id"] as? Int
            let created = writes.withLock { writes in
                writes.nextID += 1
                let time = "17:" + String(format: "%02d", min(writes.nextID - 900, 59))
                let created = comment(
                    writes.nextID, by: user, body: GitHubStub.jsonText(raw), at: time, parent: parent,
                    html: GitHubStub.jsonText("<p>\(HostedHTML.escape(raw))</p>"))
                writes.comments.append(created)
                return created
            }
            return (201, created)
        }
        // A new inline comment: `inline` as sent (`path`, `to` new side or `from` old side, `start_to`/`start_from`).
        if method == "POST", path == "\(pr1)/comments", let inline = json["inline"] as? [String: Any],
           let raw = (json["content"] as? [String: Any])?["raw"] as? String, !raw.isEmpty,
           (inline["path"] as? String)?.isEmpty == false, inline["to"] is Int || inline["from"] is Int,
           let inlineData = try? JSONSerialization.data(withJSONObject: inline, options: [.sortedKeys]) {
            let created = writes.withLock { writes in
                writes.nextID += 1
                let time = "17:" + String(format: "%02d", min(writes.nextID - 900, 59))
                let created = comment(
                    writes.nextID, by: user, body: GitHubStub.jsonText(raw), at: time,
                    inline: String(decoding: inlineData, as: UTF8.self),
                    html: GitHubStub.jsonText("<p>\(HostedHTML.escape(raw))</p>"))
                writes.comments.append(created)
                return created
            }
            return (201, created)
        }
        let roots: Set = [801, 805]
        let parts = path.split(separator: "/")
        guard path.hasPrefix("\(pr1)/comments/"), path.hasSuffix("/resolve"), parts.count >= 2,
              let id = Int(parts[parts.count - 2]), roots.contains(id) else { return notFound }
        switch method {
        case "POST":
            writes.withLock { _ = $0.resolved.insert(id) }
            return (200, #"{"type": "comment_resolution", "user": \#(user), "#
                + #""created_on": "2026-11-12T17:00:00.000000+00:00"}"#)
        case "DELETE":
            writes.withLock { _ = $0.resolved.remove(id) }
            return (204, "")
        default:
            return notFound
        }
    }

    /// `PUT` (`content.raw`) or `DELETE` of #1's comment `id`, kept for the next load; a deleted or unknown one is
    /// 404.
    private static func editOrDelete(_ method: String, _ id: Int, _ json: [String: Any]) -> (status: Int, body: String) {
        func object(_ comment: String) -> [String: Any]? {
            (try? JSONSerialization.jsonObject(with: Data(comment.utf8))) as? [String: Any]
        }
        guard comments.contains(where: { object($0)?["id"] as? Int == id && object($0)?["deleted"] as? Bool == false })
        else { return notFound }
        if method == "DELETE" {
            writes.withLock { _ = $0.deleted.insert(id) }
            return (204, "")
        }
        guard let raw = (json["content"] as? [String: Any])?["raw"] as? String else {
            return (400, #"{"type": "error", "error": {"message": "content.raw is missing"}}"#)
        }
        writes.withLock { $0.edits[id] = raw }
        return comments.first { object($0)?["id"] as? Int == id }.map { (200, $0) } ?? notFound
    }

    /// A list page without a `next`.
    private static func page(_ values: String...) -> (status: Int, body: String) {
        page(values)
    }

    private static func page(_ values: [String]) -> (status: Int, body: String) {
        (200, #"{"pagelen": 50, "values": [\#(values.joined(separator: ", "))]}"#)
    }

    private static func account(_ uuid: String, _ nickname: String, _ name: String) -> String {
        """
        {"type": "user", "uuid": "{\(uuid)}", "nickname": "\(nickname)", "display_name": "\(name)",
         "links": {"html": {"href": "https://bitbucket.org/\(uuid)/"},
                   "avatar": {"href": "https://bitbucket.org/account/\(nickname)/avatar/"}}}
        """
    }

    private static let user = account("u-1001", "stub", "Stub User")
    private static let reviewer = account("u-1002", "reviewer", "Reviewer")

    private static func repository(_ uuid: String, _ fullName: String) -> String {
        #"{"type": "repository", "uuid": "{\#(uuid)}", "full_name": "\#(fullName)", "name": "stub"}"#
    }

    /// The second commit of #1, and #2's head.
    private static let startSHA = "3333333333333333333333333333333333333333"
    private static let forkSHA = "7777777777777777777777777777777777777777"

    /// #1 (from `feature` of this repository, by `stub`, approved by `reviewer`) or #2 (from `typo` of the fork
    /// `reviewer/stub`, by `reviewer`, `stub` asked to review).
    private static func pullRequest(_ id: Int) -> String {
        let fork = id == 2
        let title = fork ? "Fix typo" : "Add feature"
        let edited = fork ? nil : GitHubStub.editedDescription("pr1")
        let body = edited.map(GitHubStub.jsonText)
            ?? (fork ? "Fixes a typo in the readme." : "Adds the feature branch's work.")
        let html = edited.map { GitHubStub.jsonText(HostedHTML.escape($0)) } ?? body
        let head = String((fork ? forkSHA : GitHubStub.headSHA).prefix(12))
        let source = fork ? repository("r-0002", "reviewer/stub") : repository("r-0001", "stub/stub")
        let participants = fork ? "" : """
            {"type": "participant", "user": \(reviewer), "role": "REVIEWER", "approved": true, "state": "approved",
             "participated_on": "2026-11-12T15:00:00.000000+00:00"}
            """
        return """
            {"type": "pullrequest", "id": \(id), "title": "\(title)", "state": "OPEN",
             "draft": \(GitHubStub.servesDraft && !fork),
             "author": \(fork ? reviewer : user),
             "summary": {"raw": "\(body)", "markup": "markdown", "html": "<p>\(html)</p>"},
             "rendered": {"description": {"raw": "\(body)", "markup": "markdown", "html": "<p>\(html)</p>"}},
             "source": {"branch": {"name": "\(fork ? "typo" : "feature")"}, "commit": {"hash": "\(head)"},
                        "repository": \(source)},
             "destination": {"branch": {"name": "main", "merge_strategies": ["merge_commit", "squash", "fast_forward"],
                                        "default_merge_strategy": "merge_commit"},
                             "commit": {"hash": "\(GitHubStub.baseSHA.prefix(12))"},
                             "repository": \(repository("r-0001", "stub/stub"))},
             "reviewers": [\(fork ? user : reviewer)], "participants": [\(participants)],
             "close_source_branch": \(!fork), "task_count": \(fork || !GitHubStub.seedsPage ? 0 : 1),
             "comment_count": \(fork ? 0 : 8), "created_on": "2026-11-1\(fork ? 3 : 0)T09:00:00.000000+00:00",
             "updated_on": "2026-11-1\(fork ? 3 : 2)T16:30:00.000000+00:00",
             "links": {"html": {"href": "https://bitbucket.org/stub/stub/pull-requests/\(id)"}}}
            """
    }

    /// A comment at `time` on 2026-11-12: global, inline (`inline`), a reply (`parent`), a resolved thread's root, or
    /// deleted (Bitbucket keeps it in the list, `deleted: true`). `body` (and `html`, else `<p>body</p>`) go in as
    /// JSON text (`GitHubStub.jsonText` for a written one).
    private static func comment(
        _ id: Int, by author: String, body: String, at time: String, parent: Int? = nil, inline: String? = nil,
        resolved: Bool = false, deleted: Bool = false, html: String? = nil
    ) -> String {
        let extra = (parent.map { #", "parent": {"id": \#($0)}"# } ?? "")
            + (inline.map { #", "inline": \#($0)"# } ?? "")
            + (resolved ? #", "resolution": {"user": \#(user), "created_on": "2026-11-12T16:10:00.000000+00:00"}"# : "")
        return """
            {"type": "pullrequest_comment", "id": \(id), "content": {"raw": "\(body)", "markup": "markdown",
             "html": "\(html ?? (body.isEmpty ? "" : "<p>\(body)</p>"))"}, "user": \(author), "deleted": \(deleted),
             "pending": false,
             "created_on": "2026-11-12T\(time):00.000000+00:00",
             "links": {"html": {"href": "https://bitbucket.org/stub/stub/pull-requests/1#comment-\(id)"}}\(extra)}
            """
    }

    /// An `/activity` update: #1 by `stub` at `date` with its source at `head`, `reviewer` among its reviewers unless
    /// `reviewers` is false; `addsReviewer`: its `changes` say it added `reviewer`.
    private static func activityUpdate(_ date: String, head: String, reviewers: Bool = true,
                                       addsReviewer: Bool = false) -> String {
        #"{"update": {"date": "\#(date).000000+00:00", "state": "OPEN", "title": "Add feature", "#
            + #""description": "Adds the feature branch's work.", "author": \#(user), "#
            + #""source": {"branch": {"name": "feature"}, "commit": {"hash": "\#(head.prefix(12))"}}, "#
            + #""reviewers": [\#(reviewers ? reviewer : "")]"#
            + (addsReviewer ? #", "changes": {"reviewers": {"added": [\#(reviewer)]}}"# : "") + "}}"
    }

    /// #1's tasks: with `-HistqStubPageSeed YES` an open one by `reviewer` on comment 806 and a resolved one by
    /// `stub`; then this run's, each as last written, the deleted ones left out.
    private static var tasks: [String] {
        let writes = writes.withLock { $0 }
        let seeded: [(id: Int, body: String, resolved: Bool, by: String, comment: Int?)] = GitHubStub.seedsPage
            ? [(701, "Add a test for an empty input", false, reviewer, 806), (702, "Update the readme", true, user, nil)]
            : []
        return (seeded + writes.tasks.map { ($0.id, $0.body, false, user, nil) }).compactMap { task in
            guard !writes.deletedTasks.contains(task.id) else { return nil }
            let resolved = writes.taskStates[task.id] ?? task.resolved
            return #"{"id": \#(task.id), "content": {"raw": "\#(GitHubStub.jsonText(task.body))"}, "#
                + #""state": "\#(resolved ? "RESOLVED" : "UNRESOLVED")", "creator": \#(task.by), "#
                + #""created_on": "2026-11-12T15:10:00.000000+00:00""#
                + (resolved ? #", "resolved_on": "2026-11-12T15:40:00.000000+00:00", "resolved_by": \#(user)"# : "")
                + (task.comment.map { #", "comment": {"id": \#($0)}"# } ?? "") + "}"
        }
    }

    private static func commit(_ sha: String, _ message: String, _ date: String, parent: String) -> String {
        """
        {"type": "commit", "hash": "\(sha)", "message": "\(message)", "date": "\(date)+00:00",
         "author": {"raw": "Stub User <stub@histq.invalid>", "user": \(user)}, "parents": [{"hash": "\(parent)"}],
         "links": {"html": {"href": "https://bitbucket.org/stub/stub/commits/\(sha)"}}}
        """
    }

    /// `feature.txt`'s diff, the same patch as `GitHubStub`'s `files`, as the git diff Bitbucket serves.
    static let diff = """
        diff --git a/feature.txt b/feature.txt
        index 2222222..4444444 100644
        --- a/feature.txt
        +++ b/feature.txt
        @@ -1,5 +1,14 @@
         # Feature
        -TODO: write the feature
        -old line
        -another old line
        +The feature does three things:
        +
        +1. reads the input
        +2. checks it
        +3. writes the output
        +
        +Usage:
        +
        +    feature --input file
        +
        +See the docs for details.
        +Done.
         End.

        """
}

/// DEBUG `-HistqHostingStubKind bbdc`: Bitbucket Data Center's REST 1.0 shapes (10.4) through `BitbucketDCClient`, the
/// repository `PROJ/repo` of `bitbucket.example.com` under the context path `/bitbucket`. `stub` (the `X-AUSERNAME` of
/// every answer) and `reviewer`, open #1 "Add feature" (`feature` into `main`, by `stub`, approved by `reviewer`, two
/// commits, `feature.txt`'s diff, one successful build) with a general thread two replies deep, `stub`'s general
/// comment, an open inline thread with `stub`'s reply and a resolved one, open #2 "Fix typo" from `reviewer`'s fork
/// with `stub` asked to review, the repository's strategies, default branch and readers, and `/repos` (`PROJ/repo`,
/// `~STUB/notes`). Only #1's comment writes are answered, in memory for the run (`write`); any other write is 404.
/// With `-HistqStubPageSeed YES` #1 has the Data Center page's extras: `tester` asking for changes too (`NEEDS_WORK`,
/// a `REVIEWED` activity), a `RESCOPED` activity adding the second commit, two tasks (`blocker-comments`: one open by
/// `reviewer` on comment 806, one resolved by `stub`), a merge veto, and the strategies Merge commit, Fast-forward
/// (the default) and Squash.
enum BitbucketDCStub {
    static let repository = HostedRepository(host: "bitbucket.example.com", path: ["PROJ", "repo"])
    static let username = "stub"

    /// One client for the run, its version read once: the Draft switch needs it, as `HostingStore.makeClient` reads it
    /// for an account.
    static let shared: BitbucketDCClient? = {
        let client = try? BitbucketDCClient(
            host: repository.host, basePath: "bitbucket", session: GitHubStub.session) { _ in GitHubStub.token }
        if let client { Task { _ = try? await client.currentUser() } }
        return client
    }()

    /// The status and JSON (or, for a diff, text) body for a request of the stub session to the Data Center host.
    static func reply(method: String, url: URL, body: Data?) -> (status: Int, body: String) {
        let api = "/bitbucket/rest/api/latest", repo = "\(api)/projects/PROJ/repos/repo"
        let pr1 = "\(repo)/pull-requests/1", pr2 = "\(repo)/pull-requests/2"
        let query = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems ?? []
        let value = { (name: String) in query.first { $0.name == name }?.value }
        guard method == "GET" else {
            return write(method, url.path(percentEncoded: false), body, pr1: pr1, version: value("version"))
        }
        switch url.path(percentEncoded: false) {
        case "\(api)/application-properties":
            return (200, #"{"version": "10.4.0", "buildNumber": "10004000", "buildDate": "1760000000000", "#
                + #""displayName": "Bitbucket"}"#)
        case "\(api)/users": return value("filter") == nil ? page(user, reviewer) : page(user)
        case "\(api)/repos":
            return page(repository(1, "PROJ", "repo"), repository(3, "~STUB", "notes"))
        // All open has #1 and #2; `stub` opened #1 and is asked to review #2.
        case "\(repo)/pull-requests": return page(pullRequest(1), pullRequest(2))
        case "\(api)/dashboard/pull-requests":
            return value("role") == "AUTHOR" ? page(pullRequest(1)) : page(pullRequest(2))
        case pr1: return (200, pullRequest(1))
        case pr2: return (200, pullRequest(2))
        case "\(pr1)/activities": return page(activities)
        case let path where path.hasPrefix("\(pr1)/comments/"):
            let notes = store.withLock { $0.notes }
            return Int(path.dropFirst("\(pr1)/comments/".count)).flatMap { id in notes.first { $0.id == id } }
                .map { (200, comment($0, in: notes)) } ?? notFound
        // Newest first, as Data Center lists them.
        case "\(pr1)/commits":
            return page(commit(GitHubStub.headSHA, "Finish the feature", at: minutes(16 * 60 + 20)),
                        commit(startSHA, "Start the feature", at: minutes(-2 * 24 * 60 + 8 * 60 + 50)))
        case "\(repo)/pull-requests/1.diff":
            return (200, diff + GitHubStub.generatedGitDiff(after: 1, old: "src://", new: "dst://"))
        case "\(pr1)/merge" where GitHubStub.seedsPage:
            return (200, #"{"canMerge": false, "conflicted": false, "outcome": "CLEAN", "vetoes": [{"#
                + #""summaryMessage": "Resolve all tasks", "#
                + #""detailedMessage": "This pull request has 1 open task. Resolve it to merge."}]}"#)
        case "\(pr1)/merge": return (200, #"{"canMerge": true, "conflicted": false, "outcome": "CLEAN", "vetoes": []}"#)
        case "\(pr1)/blocker-comments" where GitHubStub.seedsPage: return page(tasks)
        case "\(pr1)/blocker-comments", "\(pr2)/activities", "\(pr2)/blocker-comments": return page()
        case "\(pr2)/commits": return page(commit(forkSHA, "Fix a typo", at: minutes(24 * 60 + 9 * 60)))
        case "\(repo)/pull-requests/2.diff": return (200, "")
        case "\(pr2)/merge": return (200, #"{"canMerge": false, "conflicted": false, "outcome": "CLEAN", "vetoes": []}"#)
        case "\(repo)/settings/pull-requests" where GitHubStub.seedsPage:
            return (200, """
                {"mergeConfig": {"type": "REPOSITORY", "defaultStrategy": {"id": "ff", "name": "Fast-forward"},
                 "strategies": [{"id": "no-ff", "name": "Merge commit", "enabled": true},
                                {"id": "ff", "name": "Fast-forward", "enabled": true},
                                {"id": "ff-only", "name": "Fast-forward only", "enabled": false},
                                {"id": "squash", "name": "Squash", "enabled": true}]},
                 "requiredApprovers": 0}
                """)
        case "\(repo)/settings/pull-requests":
            return (200, """
                {"mergeConfig": {"type": "REPOSITORY", "defaultStrategy": {"id": "no-ff", "name": "Merge commit"},
                 "strategies": [{"id": "no-ff", "name": "Merge commit", "enabled": true},
                                {"id": "squash", "name": "Squash", "enabled": true},
                                {"id": "rebase-no-ff", "name": "Rebase, merge", "enabled": true}]},
                 "requiredApprovers": 0}
                """)
        case "\(repo)/default-branch":
            return (200, #"{"id": "refs/heads/main", "displayId": "main", "type": "BRANCH", "isDefault": true}"#)
        case "/bitbucket/rest/build-status/latest/commits/stats/\(GitHubStub.headSHA)":
            return (200, #"{"successful": 1, "failed": 0, "inProgress": 0, "cancelled": 0, "unknown": 0}"#)
        case let path where path.hasPrefix("/bitbucket/rest/build-status/latest/commits/stats/"):
            return (200, #"{"successful": 0, "failed": 0, "inProgress": 0, "cancelled": 0, "unknown": 0}"#)
        default: return notFound
        }
    }

    private static let notFound = (404, #"{"errors": [{"context": null, "message": "Not found", "#
        + #""exceptionName": "com.atlassian.bitbucket.ServiceException"}]}"#)

    /// The last page of a list.
    private static func page(_ values: String...) -> (status: Int, body: String) {
        page(values)
    }

    private static func page(_ values: [String]) -> (status: Int, body: String) {
        (200, #"{"size": \#(values.count), "limit": 100, "start": 0, "isLastPage": true, "#
            + #""values": [\#(values.joined(separator: ", "))]}"#)
    }

    /// 2026-11-12 00:00 UTC plus `minutes`, in milliseconds since 1970 (Data Center's dates).
    private static func minutes(_ minutes: Int) -> Int {
        1_794_441_600_000 + minutes * 60_000
    }

    private static func account(_ name: String, id: Int, _ displayName: String) -> String {
        #"{"name": "\#(name)", "emailAddress": "\#(name)@histq.invalid", "id": \#(id), "#
            + #""displayName": "\#(displayName)", "active": true, "slug": "\#(name)", "type": "NORMAL"}"#
    }

    private static let user = account(username, id: 1001, "Stub User")
    private static let reviewer = account("reviewer", id: 1002, "Reviewer")
    private static let tester = account("tester", id: 1003, "Tester")

    /// A repository with its https and ssh clone links (Data Center lowercases the key in them).
    private static func repository(_ id: Int, _ key: String, _ slug: String) -> String {
        let path = "\(key.lowercased())/\(slug).git"
        return """
            {"slug": "\(slug)", "id": \(id), "name": "\(slug)", "public": false, "project": {"key": "\(key)", "id": \(id)},
             "links": {"clone": [{"href": "https://bitbucket.example.com/bitbucket/scm/\(path)", "name": "http"},
                                 {"href": "ssh://git@bitbucket.example.com:7999/\(path)", "name": "ssh"}]}}
            """
    }

    /// The second commit of #1, and #2's head.
    private static let startSHA = "3333333333333333333333333333333333333333"
    private static let forkSHA = "7777777777777777777777777777777777777777"

    /// #1's version: 3, then 4 once its description was edited.
    private static var version1: Int { GitHubStub.editedDescription("pr1") == nil ? 3 : 4 }

    /// #1 (from `feature` of this repository, by `stub`, approved by `reviewer`) or #2 (from `typo` of the fork
    /// `~REVIEWER/repo`, by `reviewer`, `stub` asked to review).
    private static func pullRequest(_ id: Int) -> String {
        let fork = id == 2
        let title = fork ? "Fix typo" : "Add feature"
        let edited = fork ? nil : GitHubStub.editedDescription("pr1")
        let body = edited.map(GitHubStub.jsonText)
            ?? (fork ? "Fixes a typo in the readme." : "Adds the feature branch's work.")
        let destination = #"{"slug": "repo", "id": 1, "name": "repo", "project": {"key": "PROJ", "id": 1}}"#
        let source = fork ? #"{"slug": "repo", "id": 2, "name": "repo", "project": {"key": "~REVIEWER", "id": 2}}"#
            : destination
        let reviewerEntry = fork
            ? #"{"user": \#(user), "role": "REVIEWER", "approved": false, "status": "UNAPPROVED"}"#
            : #"{"user": \#(reviewer), "role": "REVIEWER", "approved": true, "status": "APPROVED"}"#
                + (GitHubStub.seedsPage
                    ? #", {"user": \#(tester), "role": "REVIEWER", "approved": false, "status": "NEEDS_WORK"}"# : "")
        let seeded = GitHubStub.seedsPage && !fork
        return """
            {"id": \(id), "version": \(fork ? 0 : version1), "title": "\(title)", "description": "\(body)",
             "state": "OPEN",
             "open": true, "closed": false, "draft": \(GitHubStub.servesDraft && !fork),
             "createdDate": \(minutes(fork ? 24 * 60 + 9 * 60 : -2 * 24 * 60 + 9 * 60)),
             "updatedDate": \(minutes(fork ? 24 * 60 + 9 * 60 : 16 * 60 + 30)), "locked": false,
             "fromRef": {"id": "refs/heads/\(fork ? "typo" : "feature")", "displayId": "\(fork ? "typo" : "feature")",
                         "latestCommit": "\(fork ? forkSHA : GitHubStub.headSHA)", "repository": \(source)},
             "toRef": {"id": "refs/heads/main", "displayId": "main", "latestCommit": "\(GitHubStub.baseSHA)",
                       "repository": \(destination)},
             "author": {"user": \(fork ? reviewer : user), "role": "AUTHOR", "approved": false, "status": "UNAPPROVED"},
             "reviewers": [\(reviewerEntry)], "participants": [],
             "properties": {"commentCount": \(fork ? 0 : store.withLock { $0.notes.count }),
                            "openTaskCount": \(seeded ? 1 : 0), "resolvedTaskCount": \(seeded ? 1 : 0)},
             "links": {"self": [{"href": "https://bitbucket.example.com/bitbucket/projects/PROJ/repos/repo/pull-requests/\(id)"}]}}
            """
    }

    /// A comment of #1: `stub`'s when `own` (only `stub` may edit and delete its own), at `minute` (see
    /// `minutes(_:)`), edited at `updated`; its parent (nil for a root), its anchor's JSON (an inline root), its version
    /// (each write bumps it) and, for a root, whether its thread is resolved (by `stub`, at `resolvedAt`).
    private struct Note {
        var id: Int
        var own: Bool
        var text: String
        var minute: Int
        var updated: Int?
        var parent: Int?
        var anchor: String?
        var version = 0
        var resolved: Bool?
        var resolvedAt = 16 * 60 + 10
    }

    /// #1's comments as this run left them: the general thread two replies deep (801, 806, `stub`'s 807), `stub`'s
    /// comment 805, the inline threads (811 on line 6 with `stub`'s reply 812, open; 813 on line 10, resolved), then
    /// the written ones, numbered from `nextID`, written at 17:00 plus `ticks` minutes.
    private struct Store {
        var notes = [
            Note(id: 801, own: false, text: "Nice work.", minute: 14 * 60, resolved: false),
            Note(id: 806, own: false, text: "One more thing: a test for an empty input?", minute: 14 * 60 + 10,
                 parent: 801),
            Note(id: 807, own: true, text: "Added one in the second commit.", minute: 14 * 60 + 20, parent: 806),
            Note(id: 811, own: false, text: "Could the three steps be one sentence?", minute: 14 * 60 + 55,
                 anchor: BitbucketDCStub.anchor(line: 6), resolved: false),
            Note(id: 812, own: true, text: "I kept the list: it reads better.", minute: 16 * 60, parent: 811),
            Note(id: 813, own: false, text: "Show the output flag in the usage too.", minute: 14 * 60 + 57,
                 anchor: BitbucketDCStub.anchor(line: 10), resolved: true),
            Note(id: 805, own: true, text: "Rebased on main; the usage is in the readme too.", minute: 15 * 60 + 30,
                 resolved: false),
        ]
        var nextID = 950
        var ticks = 0

        mutating func now() -> Int {
            ticks += 1
            return 17 * 60 + min(ticks, 59)
        }
    }

    private static let store = OSAllocatedUnfairLock(uncheckedState: Store())

    /// `note` as Data Center serves it: its replies nested (oldest first), its thread's state (a root's), its anchor.
    private static func comment(_ note: Note, in notes: [Note]) -> String {
        let replies = notes.filter { $0.parent == note.id }.sorted { $0.minute < $1.minute }.map { comment($0, in: notes) }
        let state = note.resolved.map { resolved in
            #", "threadResolved": \#(resolved)"#
                + (resolved ? #", "threadResolvedDate": \#(minutes(note.resolvedAt)), "threadResolver": \#(user)"# : "")
        } ?? ""
        return """
            {"properties": {"repositoryId": 1}, "id": \(note.id), "version": \(note.version),
             "text": "\(GitHubStub.jsonText(note.text))", "author": \(note.own ? user : reviewer),
             "createdDate": \(minutes(note.minute)), "updatedDate": \(minutes(note.updated ?? note.minute)),
             "comments": [\(replies.joined(separator: ", "))],
             "permittedOperations": {"editable": \(note.own), "deletable": \(note.own), "transitionable": true},
             "severity": "NORMAL", "state": "OPEN"\(state)\(note.anchor.map { #", "anchor": \#($0)"# } ?? "")}
            """
    }

    /// An added line of `feature.txt`'s new side.
    private static func anchor(line: Int) -> String {
        #"{"line": \#(line), "lineType": "ADDED", "fileType": "TO", "path": "feature.txt", "srcPath": "feature.txt", "#
            + #""diffType": "EFFECTIVE", "orphaned": false}"#
    }

    /// An activity of #1 at `minute`: `action` by `actor`, with `extra` fields.
    private static func activity(_ id: Int, _ action: String, by actor: String, at minute: Int, _ extra: String = "")
        -> String
    {
        #"{"id": \#(id), "createdDate": \#(minutes(minute)), "user": \#(actor), "action": "\#(action)"\#(extra)}"#
    }

    /// #1's activities, newest first: each thread's root as it is now (replies nested, an inline one with its
    /// `commentAnchor`), `reviewer`'s approval, and the opening.
    private static var activities: [String] {
        let notes = store.withLock { $0.notes }
        let threads = notes.filter { $0.parent == nil }.map { root in
            (minute: root.minute, json: activity(
                10_000 + root.id, "COMMENTED", by: root.own ? user : reviewer, at: root.minute,
                #", "commentAction": "ADDED", "comment": \#(comment(root, in: notes))"#
                    + (root.anchor.map { #", "commentAnchor": \#($0)"# } ?? "")))
        }
        let others = [(minute: 15 * 60, json: activity(904, "APPROVED", by: reviewer, at: 15 * 60)),
                      (minute: -2 * 24 * 60 + 9 * 60, json: activity(900, "OPENED", by: user, at: -2 * 24 * 60 + 9 * 60))]
        return (threads + others + seededActivities).sorted { $0.minute > $1.minute }.map(\.json)
    }

    /// With `-HistqStubPageSeed YES`: `stub` adding the second commit (a rescope), then `tester` asking for changes.
    private static let seededActivities: [(minute: Int, json: String)] = !GitHubStub.seedsPage ? [] : [
        (minute: 16 * 60 + 20, json: activity(
            905, "RESCOPED", by: user, at: 16 * 60 + 20,
            #", "fromHash": "\#(GitHubStub.headSHA)", "previousFromHash": "\#(startSHA)", "added": {"commits": [{"#
                + #""id": "\#(GitHubStub.headSHA)", "displayId": "\#(GitHubStub.headSHA.prefix(11))", "#
                + #""message": "Finish the feature"}], "total": 1}, "removed": {"commits": [], "total": 0}"#)),
        (minute: 16 * 60 + 40, json: activity(906, "REVIEWED", by: tester, at: 16 * 60 + 40)),
    ]

    /// #1's tasks with `-HistqStubPageSeed YES` (`blocker-comments`): an open one by `reviewer` on comment 806 and
    /// one `stub` resolved.
    private static let tasks: [String] = [
        #"{"id": 901, "version": 0, "text": "Add a test for an empty input", "author": \#(reviewer), "#
            + #""createdDate": \#(minutes(15 * 60 + 10)), "updatedDate": \#(minutes(15 * 60 + 10)), "#
            + #""severity": "BLOCKER", "state": "OPEN", "parent": {"id": 806}}"#,
        #"{"id": 902, "version": 1, "text": "Update the readme", "author": \#(user), "#
            + #""createdDate": \#(minutes(15 * 60 + 12)), "updatedDate": \#(minutes(15 * 60 + 40)), "#
            + #""severity": "BLOCKER", "state": "RESOLVED", "resolvedDate": \#(minutes(15 * 60 + 40)), "#
            + #""resolver": \#(user)}"#,
    ]

    /// #1's comment writes, kept for the run: `POST .../comments` (`text`; with `parent` a reply at any depth, with
    /// `anchor` a new inline thread), answered 201 with the comment by `stub`; and on a listed comment, `PUT
    /// .../comments/<id>` with its current `version` and `threadResolved` (a root's) or `text` (`stub`'s), answered
    /// with it, its version bumped, or `DELETE .../comments/<id>?version=N` of `stub`'s (204). A stale version or a
    /// comment with replies is 409, another's edit or delete 403, anything else 404.
    private static func write(_ method: String, _ path: String, _ body: Data?, pr1: String, version: String?)
        -> (status: Int, body: String)
    {
        let json = body.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] } ?? [:]
        // #1's description: `PUT` with its current version, title and reviewers, kept for the next load (a new
        // version, as Data Center bumps it); a stale version is Data Center's 409.
        if method == "PUT", path == pr1, let text = json["description"] as? String, json["title"] is String,
           json["reviewers"] is [Any] {
            guard json["version"] as? Int == version1 else {
                return error(409, "You are attempting to modify a pull request based on out-of-date information.")
            }
            GitHubStub.editDescription("pr1", text)
            return (200, pullRequest(1))
        }
        if method == "POST", path == "\(pr1)/comments", let text = json["text"] as? String, !text.isEmpty {
            let parent = (json["parent"] as? [String: Any])?["id"] as? Int
            var anchor: String?
            if let sent = json["anchor"] as? [String: Any] {
                guard (sent["path"] as? String)?.isEmpty == false, sent["line"] is Int,
                      let data = try? JSONSerialization.data(
                          withJSONObject: sent.merging(["orphaned": false]) { old, _ in old }, options: [.sortedKeys])
                else { return error(400, "The anchor needs a path and a line.") }
                anchor = String(decoding: data, as: UTF8.self)
            }
            return store.withLock { [anchor] store -> (status: Int, body: String) in
                if let parent, !store.notes.contains(where: { $0.id == parent }) { return notFound }
                store.nextID += 1
                let note = Note(id: store.nextID, own: true, text: text, minute: store.now(), parent: parent,
                                anchor: anchor, resolved: parent == nil ? false : nil)
                store.notes.append(note)
                return (201, comment(note, in: store.notes))
            }
        }
        guard ["PUT", "DELETE"].contains(method), path.hasPrefix("\(pr1)/comments/"),
              let id = Int(path.dropFirst("\(pr1)/comments/".count)) else { return notFound }
        let sent = method == "DELETE" ? version.flatMap { Int($0) } : json["version"] as? Int
        let resolved = json["threadResolved"] as? Bool, text = json["text"] as? String
        return store.withLock { store -> (status: Int, body: String) in
            guard let index = store.notes.firstIndex(where: { $0.id == id }) else { return notFound }
            let note = store.notes[index]
            guard sent == note.version else {
                return error(409, "You are attempting to modify a comment based on out-of-date information.")
            }
            if method == "DELETE" {
                guard note.own else { return error(403, "You are not permitted to delete this comment.") }
                guard !store.notes.contains(where: { $0.parent == id }) else {
                    return error(409, "The comment has replies")
                }
                store.notes.remove(at: index)
                return (204, "")
            }
            if let resolved {
                guard note.parent == nil else { return error(409, "Only a thread's first comment can be resolved.") }
                store.notes[index].resolved = resolved
                store.notes[index].resolvedAt = store.now()
            } else if let text {
                guard note.own else { return error(403, "You are not permitted to edit this comment.") }
                store.notes[index].text = text
                store.notes[index].updated = store.now()
            } else {
                return error(400, "Nothing to change.")
            }
            store.notes[index].version += 1
            return (200, comment(store.notes[index], in: store.notes))
        }
    }

    /// A Data Center error answer with `message`.
    private static func error(_ status: Int, _ message: String) -> (status: Int, body: String) {
        (status, #"{"errors": [{"context": null, "message": "\#(message)", "exceptionName": null}]}"#)
    }

    private static func commit(_ sha: String, _ message: String, at milliseconds: Int) -> String {
        #"{"id": "\#(sha)", "displayId": "\#(sha.prefix(11))", "message": "\#(message)", "author": \#(user), "#
            + #""authorTimestamp": \#(milliseconds), "parents": []}"#
    }

    /// `feature.txt`'s diff (`BitbucketStub`'s) with Data Center's `src://` and `dst://` path prefixes.
    private static let diff = BitbucketStub.diff
        .replacingOccurrences(of: "a/feature.txt b/feature.txt", with: "src://feature.txt dst://feature.txt")
        .replacingOccurrences(of: "--- a/", with: "--- src://")
        .replacingOccurrences(of: "+++ b/", with: "+++ dst://")
}

/// DEBUG `-HistqHostingStubKind azure`: Azure DevOps's REST 7.1 shapes through `AzureDevOpsClient`, the repository
/// `histq-demo/demo/demo` on dev.azure.com (the profile and organizations on app.vssps.visualstudio.com). Every
/// request must ask for `api-version` 7.1 (the policy evaluations' 7.1-preview.1 too), else 400. `Stub User` (the
/// profile `me`, organization `histq-demo`), open #1 "Add feature" (`feature` into `main`, by `Stub User`; `Ada
/// Reviewer` approved (10), `Tess Tester` waits for the author (-5), `Rory Required` is required and has not voted;
/// two labels, mergeable, one commit, the files `add.txt`, `gone.txt` and `long.txt`, one successful build status and
/// one approved policy) with a general thread two replies deep, a fixed thread on `long.txt`'s new side, an active one
/// on its old side and a system vote thread, and open #2 "Fix typo" by `Ada Reviewer` with `Stub User` asked to review.
/// #1's `lastMergeTargetCommit` and `lastMergeSourceCommit` are the real `origin/main` and `origin/feature` of the
/// first tab's repository (`noteOpened(_:)`), so a local diff finds them. #1's comment writes and both pull requests'
/// votes are kept for the run (`write(_:_:_:repo:)`).
enum AzureDevOpsStub {
    static let repository = HostedRepository(host: AzureDevOpsClient.host, path: ["histq-demo", "demo", "demo"])
    static let profileHost = AzureDevOpsClient.profileOrigin.host() ?? "app.vssps.visualstudio.com"

    /// One client for the run, the profile read once (the PR lists and the vote need its id).
    static let shared: AzureDevOpsClient = {
        let client = AzureDevOpsClient(session: GitHubStub.session) { _ in GitHubStub.token }
        Task { _ = try? await client.currentUser() }
        return client
    }()

    // MARK: The opened repository's commits

    private struct Opened {
        var folder: URL?
        var commits: (base: String, head: String)?
    }

    private static let opened = OSAllocatedUnfairLock(uncheckedState: Opened())

    /// The first tab's folder (`RepoSession`): #1's commits are read there.
    static func noteOpened(_ folder: URL) {
        opened.withLock { if $0.folder == nil { $0.folder = folder } }
    }

    /// `origin/main` and `origin/feature` of the opened repository, read once with git (read-only, no network);
    /// `GitHubStub`'s fake ids before a tab opened or when git cannot read them.
    private static var commits: (base: String, head: String) {
        if let cached = opened.withLock({ $0.commits }) { return cached }
        guard let folder = opened.withLock({ $0.folder }),
              let ids = revParse(["origin/main", "origin/feature"], in: folder)
        else { return (GitHubStub.baseSHA, GitHubStub.headSHA) }
        let commits = (base: ids[0], head: ids[1])
        opened.withLock { $0.commits = commits }
        return commits
    }

    /// `git -C <folder> rev-parse <rev>^{commit}…`: each full commit id, nil when one is missing.
    private static func revParse(_ revisions: [String], in folder: URL) -> [String]? {
        let process = Process()
        process.executableURL = URL(filePath: "/usr/bin/git")
        process.arguments = ["-C", folder.path(percentEncoded: false), "rev-parse"] + revisions.map { $0 + "^{commit}" }
        let output = Pipe()
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        do { try process.run() } catch { return nil }
        let data = output.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        let ids = String(decoding: data, as: UTF8.self).split(separator: "\n").map(String.init)
        guard process.terminationStatus == 0, ids.count == revisions.count,
              ids.allSatisfy({ $0.count == 40 && $0.allSatisfy(\.isHexDigit) })
        else { return nil }
        return ids
    }

    // MARK: Answers

    /// The status and JSON body for a request of the stub session to dev.azure.com or app.vssps.visualstudio.com.
    static func reply(method: String, url: URL, body: Data?) -> (status: Int, body: String) {
        let query = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems ?? []
        let value = { (name: String) in query.first { $0.name == name }?.value }
        guard value("api-version")?.hasPrefix("7.1") == true else {
            return error(400, "No api-version was supplied for the GET request.")
        }
        // The client writes `pullrequests`, Azure's own links `pullRequests`: both are the same segment.
        let path = url.path(percentEncoded: false)
            .replacingOccurrences(of: "/pullrequests", with: "/pullrequests", options: .caseInsensitive)
        let repo = "/histq-demo/demo/_apis/git/repositories/demo"
        guard method == "GET" else {
            return url.host() == profileHost ? notFound : write(method, path, body, repo: repo)
        }
        if url.host() == profileHost {
            switch path {
            case "/_apis/profile/profiles/me": return (200, profile)
            case "/_apis/accounts" where value("memberId") == me.id:
                return list(#"{"accountId": "0b5c8a2e-6f1d-4e3a-9b7c-2d4e6f8a0c1e", "accountName": "histq-demo", "#
                    + #""accountUri": "https://vssps.dev.azure.com/histq-demo/"}"#)
            default: return notFound
            }
        }
        let pr1 = "\(repo)/pullrequests/1", pr2 = "\(repo)/pullrequests/2"
        switch path {
        case "/histq-demo/_apis/git/repositories": return list(repositoryJSON)
        case repo: return (200, repositoryJSON)
        // All open has #1 and #2; `Stub User` opened #1 and is asked to review #2. None is closed.
        case "\(repo)/pullrequests":
            if value("searchCriteria.creatorId") == me.id { return list(pullRequest(1)) }
            if value("searchCriteria.reviewerId") == me.id { return list(pullRequest(2)) }
            return list(pullRequest(1), pullRequest(2))
        case pr1: return (200, pullRequest(1))
        case pr2: return (200, pullRequest(2))
        case "\(pr1)/commits": return list(commit(commits.head, "Feature changes", at: "2026-11-20T08:40:00Z"))
        case "\(pr2)/commits": return list(commit(typoSHA, "Fix a typo", at: "2026-11-21T10:05:00Z"))
        case "\(pr1)/iterations": return list(#"{"id": 1}"#, #"{"id": 2}"#)
        case "\(pr2)/iterations": return list(#"{"id": 1}"#)
        case "\(pr1)/iterations/2/changes":
            let added = GitHubStub.generatedFiles(after: 3).enumerated().map { index, path in
                #"{"changeTrackingId": \#(index + 4), "changeId": \#(index + 4), "item": {"path": "/\#(path)"}, "#
                    + #""changeType": "add"}"#
            }
            return (200, GitHubStub.appending(added, to: changes))
        case "\(pr2)/iterations/1/changes": return (200, #"{"changeEntries": []}"#)
        case "\(pr1)/threads": return list(store.withLock { $0.threads.map(thread) })
        case "\(pr2)/threads", "\(pr1)/statuses", "\(pr2)/statuses", "/histq-demo/demo/_apis/policy/configurations":
            return list()
        case let path where path.hasPrefix("\(repo)/commits/") && path.hasSuffix("/statuses"):
            return path == "\(repo)/commits/\(commits.head)/statuses" ? list(buildStatus) : list()
        case "/histq-demo/demo/_apis/policy/evaluations":
            // With `-HistqStubPageSeed YES` also a rejected blocking policy: a failed merge check.
            return value("artifactId") == "vstfs:///CodeReview/CodeReviewId/\(projectID)/1"
                ? list([policy] + (GitHubStub.seedsPage ? [rejectedPolicy] : [])) : list()
        default: return notFound
        }
    }

    private static let notFound = error(404, "TF401019: The Git repository or the pull request does not exist.")

    /// An Azure DevOps error answer with `message`, its exception `type` (`typeName` and `typeKey`).
    private static func error(
        _ status: Int, _ message: String, type: String = "Microsoft.TeamFoundation.Git.Server.GitItemNotFoundException"
    ) -> (status: Int, body: String) {
        (status, #"{"$id": "1", "innerException": null, "message": "\#(message)", "typeName": "\#(type)", "#
            + #""typeKey": "\#(type.split(separator: ".").last ?? "")", "errorCode": 0, "eventId": 3000}"#)
    }

    /// A list answer.
    private static func list(_ values: String...) -> (status: Int, body: String) {
        list(values)
    }

    private static func list(_ values: [String]) -> (status: Int, body: String) {
        (200, #"{"count": \#(values.count), "value": [\#(values.joined(separator: ", "))]}"#)
    }

    // MARK: Data

    private static let projectID = "9a1b2c3d-4e5f-4a6b-8c7d-0e1f2a3b4c5d"
    private static let repositoryID = "5f0c6a1e-3b7d-4c2a-9e41-7a2d1c9b8e10"
    /// #2's head (it is not in the fixture).
    private static let typoSHA = "7777777777777777777777777777777777777777"

    private struct Person {
        var id: String
        var name: String

        var json: String {
            #"{"displayName": "\#(name)", "url": "https://spsprodweu5.vssps.visualstudio.com/A0/_apis/Identities/\#(id)", "#
                + #""id": "\#(id)", "descriptor": "aad.SGlzdHE"}"#
        }

        func reviewer(vote: Int, required: Bool = false) -> String {
            #"{"reviewerUrl": "https://dev.azure.com/histq-demo/_apis/git/repositories/\#(repositoryID)/reviewers/\#(id)", "#
                + #""vote": \#(vote), "hasDeclined": false, "isRequired": \#(required), "displayName": "\#(name)", "#
                + #""id": "\#(id)"}"#
        }
    }

    private static let me = Person(id: "1d2e3f40-5a6b-4c7d-8e9f-0a1b2c3d4e5f", name: "Stub User")
    private static let ada = Person(id: "2a3b4c5d-6e7f-4a8b-9c0d-1e2f3a4b5c6d", name: "Ada Reviewer")
    private static let tess = Person(id: "3b4c5d6e-7f80-4b9c-8d1e-2f3a4b5c6d7e", name: "Tess Tester")
    private static let rory = Person(id: "4c5d6e7f-8091-4cad-9e2f-3a4b5c6d7e8f", name: "Rory Required")

    private static let profile = """
        {"displayName": "\(me.name)", "publicAlias": "\(me.id)", "emailAddress": "stub@histq.invalid",
         "coreRevision": 1, "timeStamp": "2026-11-01T10:00:00.1234567+00:00", "id": "\(me.id)", "revision": 1}
        """

    private static let projectJSON = """
        {"id": "\(projectID)", "name": "demo", "state": "wellFormed", "visibility": "private"}
        """

    private static let repositoryJSON = """
        {"id": "\(repositoryID)", "name": "demo", "project": \(projectJSON), "defaultBranch": "refs/heads/main",
         "remoteUrl": "https://histq-demo@dev.azure.com/histq-demo/demo/_git/demo",
         "sshUrl": "git@ssh.dev.azure.com:v3/histq-demo/demo/demo", "isDisabled": false, "isFork": false}
        """

    /// #1 (from `feature`, by `Stub User`, three reviewers, two labels) or #2 (from `typo`, by `Ada Reviewer`,
    /// `Stub User` asked to review).
    private static func pullRequest(_ id: Int) -> String {
        let first = id == 1
        let seed = "Adds the feature branch's work.\n\n- `add.txt` is new\n- `gone.txt` is removed\n- `long.txt` says feature"
        let description = first ? GitHubStub.editedDescription("pr1") ?? seed : "Fixes a typo in the readme."
        let reviewers = store.withLock { $0.reviewers[id] ?? [] }
            .map { $0.person.reviewer(vote: $0.vote, required: $0.required) }
        let labels = first
            ? #"[{"id": "6d1f0e2a-1111-4c2b-8a3d-5e6f7a8b9c0d", "name": "enhancement", "active": true}, "#
                + #"{"id": "6d1f0e2a-2222-4c2b-8a3d-5e6f7a8b9c0d", "name": "docs", "active": true}]"#
            : "[]"
        return """
            {"repository": {"id": "\(repositoryID)", "name": "demo", "project": \(projectJSON)},
             "pullRequestId": \(id), "codeReviewId": \(id), "status": "active", "createdBy": \((first ? me : ada).json),
             "creationDate": "\(first ? "2026-11-20T09:00:00.1234567Z" : "2026-11-21T10:10:00.1234567Z")",
             "title": "\(first ? "Add feature" : "Fix typo")", "description": "\(GitHubStub.jsonText(description))",
             "sourceRefName": "refs/heads/\(first ? "feature" : "typo")", "targetRefName": "refs/heads/main",
             "mergeStatus": "succeeded", "isDraft": \(first && GitHubStub.servesDraft),
             "lastMergeSourceCommit": {"commitId": "\(first ? commits.head : typoSHA)"},
             "lastMergeTargetCommit": {"commitId": "\(commits.base)"},
             "reviewers": [\(reviewers.joined(separator: ", "))], "labels": \(labels),
             "url": "https://dev.azure.com/histq-demo/\(projectID)/_apis/git/repositories/\(repositoryID)/pullRequests/\(id)",
             "supportsIterations": true}
            """
    }

    private static func commit(_ sha: String, _ message: String, at date: String) -> String {
        #"{"commitId": "\#(sha)", "comment": "\#(message)", "author": {"name": "\#(me.name)", "#
            + #""email": "stub@histq.invalid", "date": "\#(date)"}, "committer": {"name": "\#(me.name)", "#
            + #""email": "stub@histq.invalid", "date": "\#(date)"}}"#
    }

    /// #1's last iteration's files, as Azure lists them (paths with a leading `/`).
    private static let changes = """
        {"changeEntries": [
          {"changeTrackingId": 1, "changeId": 1, "item": {"path": "/add.txt"}, "changeType": "add"},
          {"changeTrackingId": 2, "changeId": 2, "item": {"path": "/gone.txt"}, "changeType": "delete"},
          {"changeTrackingId": 3, "changeId": 3, "item": {"path": "/long.txt"}, "changeType": "edit"}]}
        """

    /// A comment of a thread of #1: its id in the thread, the one it answers (0 for none), its author (only the author
    /// may edit or delete it), its dates, its type, who liked it and whether it was deleted (Azure keeps it, marked).
    private struct Note {
        var id: Int
        var parent = 0
        var author: Person
        var text: String
        var date: String
        var updated: String?
        var type = "text"
        var liked: [Person] = []
        var deleted = false
    }

    /// A thread of #1: its status (nil for a system thread), its `threadContext` JSON (a file's), its properties.
    private struct Thread {
        var id: Int
        var status: String?
        var context: String?
        var properties = "{}"
        var date = "2026-11-21T09:00:00.1234567Z"
        var notes: [Note]
    }

    private struct Reviewer {
        var person: Person
        var vote: Int
        var required = false
    }

    /// #1's threads as this run left them: a general one two replies deep (`Ada Reviewer`'s root, liked by `Stub
    /// User`; `Stub User`'s reply; `Ada Reviewer`'s answer to it), a fixed one on line 10 of `long.txt`'s new side
    /// with a reply, an active one on line 40 of its old side and `Ada Reviewer`'s vote, then the written ones,
    /// written on 2026-11-22 at 11:00 plus `ticks` minutes; and each pull request's reviewers and votes.
    private struct Store {
        var threads = [
            Thread(id: 1, status: "active", notes: [
                Note(id: 1, author: ada, text: "Looks good overall. Could the readme mention the new file?",
                     date: "2026-11-21T09:00:00.1234567Z", liked: [me]),
                Note(id: 2, parent: 1, author: me, text: "Added a line in the second push.",
                     date: "2026-11-21T09:30:00.1234567Z"),
                Note(id: 3, parent: 2, author: ada, text: "Thanks, that reads well.",
                     date: "2026-11-21T09:35:00.1234567Z"),
            ]),
            Thread(id: 2, status: "fixed", context: AzureDevOpsStub.context(side: "right", line: 10), notes: [
                Note(id: 1, author: tess, text: "Should this line say feature too?",
                     date: "2026-11-21T09:10:00.1234567Z"),
                Note(id: 2, parent: 1, author: me, text: "Yes, it does now.", date: "2026-11-21T09:40:00.1234567Z"),
            ]),
            Thread(id: 3, status: "active", context: AzureDevOpsStub.context(side: "left", line: 40), notes: [
                Note(id: 1, author: ada, text: "The old wording here was clearer.",
                     date: "2026-11-21T09:15:00.1234567Z"),
            ]),
            Thread(
                id: 4, status: nil,
                properties: #"{"CodeReviewThreadType": {"$type": "System.String", "$value": "VoteUpdate"}, "#
                    + #""CodeReviewVoteResult": {"$type": "System.String", "$value": "10"}, "#
                    + #""CodeReviewVotedByTfId": {"$type": "System.String", "$value": "\#(ada.id)"}, "#
                    + #""CodeReviewVotedByDisplayName": {"$type": "System.String", "$value": "\#(ada.name)"}}"#,
                notes: [Note(id: 1, author: ada, text: "\(ada.name) voted 10", date: "2026-11-21T09:50:00.1234567Z",
                             type: "system")]),
        ] + AzureDevOpsStub.pageSeedThreads
        var reviewers = [
            1: [Reviewer(person: ada, vote: 10), Reviewer(person: tess, vote: -5),
                Reviewer(person: rory, vote: 0, required: true)],
            2: [Reviewer(person: me, vote: 0)],
        ]
        var ticks = 0

        mutating func now() -> String {
            ticks += 1
            return "2026-11-22T11:\(String(format: "%02d", min(ticks, 59))):00.1234567Z"
        }
    }

    private static let store = OSAllocatedUnfairLock(uncheckedState: Store())

    /// With `-HistqStubPageSeed YES`, #1's extra threads for the page's shot: `Stub User` pushing a commit, a by-design
    /// general thread (`Ada Reviewer`), a won't-fix one on `add.txt`'s line 1 (`Rory Required`, a reply), a pending
    /// general one (`Tess Tester`), `Tess Tester` joining as a reviewer, then waiting for the author (-5).
    private static let pageSeedThreads: [Thread] = !GitHubStub.seedsPage ? [] : [
        systemThread(5, type: "RefUpdate", by: me, at: "2026-11-20T15:00:00.1234567Z", text: "\(me.name) pushed 1 commit",
                     extra: #""CodeReviewRefNewCommitsCount": {"$type": "System.String", "$value": "1"}"#),
        Thread(id: 6, status: "byDesign", date: "2026-11-21T10:00:00.1234567Z", notes: [
            Note(id: 1, author: ada, text: "Why is gone.txt removed rather than emptied?",
                 date: "2026-11-21T10:00:00.1234567Z"),
        ]),
        Thread(id: 7, status: "wontFix", context: AzureDevOpsStub.context(side: "right", line: 1, path: "/add.txt"),
               date: "2026-11-21T10:30:00.1234567Z", notes: [
                   Note(id: 1, author: rory, text: "Could this file start with a header?",
                        date: "2026-11-21T10:30:00.1234567Z"),
                   Note(id: 2, parent: 1, author: me, text: "It stays one line on purpose.",
                        date: "2026-11-21T10:45:00.1234567Z"),
               ]),
        Thread(id: 8, status: "pending", date: "2026-11-21T11:00:00.1234567Z", notes: [
            Note(id: 1, author: tess, text: "Waiting on the docs review before I vote again.",
                 date: "2026-11-21T11:00:00.1234567Z"),
        ]),
        systemThread(9, type: "ReviewersUpdate", by: tess, at: "2026-11-22T09:55:00.1234567Z",
                     text: "\(tess.name) joined as a reviewer",
                     extra: #""CodeReviewReviewersUpdatedAddedTfId": {"$type": "System.String", "$value": "\#(tess.id)"}, "#
                         + #""CodeReviewReviewersUpdatedAddedDisplayName": {"$type": "System.String", "$value": "\#(tess.name)"}"#),
        systemThread(10, type: "VoteUpdate", by: tess, at: "2026-11-22T10:00:00.1234567Z", text: "\(tess.name) voted -5",
                     extra: #""CodeReviewVoteResult": {"$type": "System.String", "$value": "-5"}"#, prefix: "CodeReviewVotedBy"),
    ]

    /// A system thread of `type` by `person` (named by the type's `…ByTfId` / `…ByDisplayName` properties, or
    /// `prefix`'s), its one system comment `text` at `date`, with the `extra` properties.
    private static func systemThread(
        _ id: Int, type: String, by person: Person, at date: String, text: String, extra: String, prefix: String? = nil
    ) -> Thread {
        let by = prefix ?? (type == "RefUpdate" ? "CodeReviewRefUpdatedBy" : "CodeReviewReviewersUpdatedBy")
        return Thread(
            id: id, status: nil,
            properties: #"{"CodeReviewThreadType": {"$type": "System.String", "$value": "\#(type)"}, "#
                + #""\#(by)TfId": {"$type": "System.String", "$value": "\#(person.id)"}, "#
                + #""\#(by)DisplayName": {"$type": "System.String", "$value": "\#(person.name)"}, \#(extra)}"#,
            date: date, notes: [Note(id: 1, author: person, text: text, date: date, type: "system")])
    }

    private static func comment(_ note: Note) -> String {
        """
        {"id": \(note.id), "parentCommentId": \(note.parent), "author": \(note.author.json),
         "content": "\(GitHubStub.jsonText(note.text))", "publishedDate": "\(note.date)",
         "lastUpdatedDate": "\(note.updated ?? note.date)", "lastContentUpdatedDate": "\(note.updated ?? note.date)",
         "commentType": "\(note.type)", "usersLiked": [\(note.liked.map(\.json).joined(separator: ", "))],
         "isDeleted": \(note.deleted)}
        """
    }

    private static func thread(_ thread: Thread) -> String {
        let updated = thread.notes.map { $0.updated ?? $0.date }.max() ?? thread.date
        return """
            {"id": \(thread.id), "publishedDate": "\(thread.date)", "lastUpdatedDate": "\(updated)",
             "comments": [\(thread.notes.map(comment).joined(separator: ", "))],
             \(thread.status.map { #""status": "\#($0)", "# } ?? "")
             \(thread.context.map { #""threadContext": \#($0), "# } ?? "")"properties": \(thread.properties),
             "identities": null, "isDeleted": false}
            """
    }

    /// Lines `line` of `path`'s (`long.txt`'s) new (`right`) or old (`left`) side.
    private static func context(side: String, line: Int, path: String = "/long.txt") -> String {
        #"{"filePath": "\#(path)", "\#(side)FileStart": {"line": \#(line), "offset": 1}, "#
            + #""\#(side)FileEnd": {"line": \#(line), "offset": 26}}"#
    }

    /// `CommentThreadStatus` by number, as a write may send it.
    private static let statuses = ["unknown", "active", "fixed", "wontFix", "closed", "byDesign", "pending"]

    /// The writes, kept for the run: on #1, `POST .../threads` (a new thread by `Stub User`, its `status` a number or
    /// a name; with a `threadContext` on a file, whose `pullRequestThreadContext.changeTrackingId` must be the file's
    /// in `changes`), `POST .../threads/<t>/comments` (a reply to `parentCommentId`), `PATCH .../threads/<t>` (its
    /// `status`), `PATCH` or `DELETE .../threads/<t>/comments/<c>` (`Stub User`'s own only, else 403; a delete marks it
    /// deleted) and `POST` or `DELETE` its `likes`; on #1 or #2, `PUT .../reviewers/<guid>` (`vote`; a new reviewer is
    /// added). Anything else is 404.
    private static func write(_ method: String, _ path: String, _ body: Data?, repo: String)
        -> (status: Int, body: String)
    {
        let json = body.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] } ?? [:]
        // #1's description (`PATCH {PR}`), kept for the next load.
        if method == "PATCH", path == "\(repo)/pullrequests/1", let text = json["description"] as? String {
            GitHubStub.editDescription("pr1", text)
            return (200, pullRequest(1))
        }
        let parts = path.split(separator: "/").map(String.init)
        let base = repo.split(separator: "/").map(String.init) + ["pullrequests"]
        guard parts.count > base.count + 1, Array(parts.prefix(base.count)) == base,
              let number = Int(parts[base.count]) else { return notFound }
        let rest = Array(parts.dropFirst(base.count + 1))
        if method == "PUT", rest.count == 2, rest[0] == "reviewers" {
            return vote(on: number, id: rest[1], json["vote"] as? Int)
        }
        guard number == 1, rest.first == "threads" else { return notFound }
        let ids = rest.dropFirst().map { Int($0) }
        switch (method, rest.count) {
        case ("POST", 1): return newThread(json)
        case ("PATCH", 2):
            guard let id = ids[0], let status = json["status"] as? String, statuses.contains(status) else {
                return error(400, "The thread status is not valid.")
            }
            return store.withLock { store -> (status: Int, body: String) in
                guard let index = store.threads.firstIndex(where: { $0.id == id }) else { return notFound }
                store.threads[index].status = status
                return (200, thread(store.threads[index]))
            }
        case ("POST", 3) where rest[2] == "comments":
            guard let id = ids[0], let text = json["content"] as? String, !text.isEmpty else {
                return error(400, "The comment needs content.")
            }
            let parent = json["parentCommentId"] as? Int ?? 0
            return store.withLock { store -> (status: Int, body: String) in
                guard let index = store.threads.firstIndex(where: { $0.id == id }) else { return notFound }
                let notes = store.threads[index].notes
                guard parent == 0 || notes.contains(where: { $0.id == parent }) else { return notFound }
                let note = Note(id: (notes.map(\.id).max() ?? 0) + 1, parent: parent, author: me, text: text,
                                date: store.now())
                store.threads[index].notes.append(note)
                return (200, comment(note))
            }
        case ("PATCH", 4), ("DELETE", 4), ("POST", 5), ("DELETE", 5):
            guard rest[2] == "comments", let id = ids[0], let local = ids[2], rest.count == 4 || rest[4] == "likes"
            else { return notFound }
            return change(method, thread: id, comment: local, like: rest.count == 5, text: json["content"] as? String)
        default: return notFound
        }
    }

    /// A new active (or the sent status's) thread by `Stub User` with the sent comments, numbered from 1.
    private static func newThread(_ json: [String: Any]) -> (status: Int, body: String) {
        let sent = (json["comments"] as? [[String: Any]] ?? []).map {
            (parent: $0["parentCommentId"] as? Int ?? 0, text: $0["content"] as? String ?? "")
        }
        guard !sent.isEmpty, sent.allSatisfy({ !$0.text.isEmpty }) else {
            return error(400, "The thread needs a comment.")
        }
        let status = (json["status"] as? Int).flatMap { statuses.indices.contains($0) ? statuses[$0] : nil }
            ?? json["status"] as? String ?? "active"
        var context: String?
        if let file = json["threadContext"] as? [String: Any] {
            let path = file["filePath"] as? String
            let tracking = (json["pullRequestThreadContext"] as? [String: Any])?["changeTrackingId"] as? Int
            guard let path, let tracking, trackingIDs[path] == tracking,
                  let data = try? JSONSerialization.data(withJSONObject: file, options: [.sortedKeys])
            else { return error(400, "The thread's file is not in the pull request's last iteration.") }
            context = String(decoding: data, as: UTF8.self)
        }
        return store.withLock { [context] store -> (status: Int, body: String) in
            let date = store.now()
            let notes = sent.enumerated().map { index, comment in
                Note(id: index + 1, parent: comment.parent, author: me, text: comment.text, date: date)
            }
            let new = Thread(id: (store.threads.map(\.id).max() ?? 0) + 1, status: status, context: context,
                             date: date, notes: notes)
            store.threads.append(new)
            return (200, thread(new))
        }
    }

    /// `changes`' change tracking ids by path.
    private static let trackingIDs = ["/add.txt": 1, "/gone.txt": 2, "/long.txt": 3]

    /// An edit (`text`) or a delete of `Stub User`'s own comment, or (`like`) a like added or taken back.
    private static func change(_ method: String, thread id: Int, comment local: Int, like: Bool, text: String?)
        -> (status: Int, body: String)
    {
        store.withLock { store -> (status: Int, body: String) in
            guard let index = store.threads.firstIndex(where: { $0.id == id }),
                  let row = store.threads[index].notes.firstIndex(where: { $0.id == local && !$0.deleted })
            else { return notFound }
            let note = store.threads[index].notes[row]
            if like {
                store.threads[index].notes[row].liked.removeAll { $0.id == me.id }
                if method == "POST" { store.threads[index].notes[row].liked.append(me) }
                return (200, "")
            }
            guard note.author.id == me.id else {
                let verb = method == "DELETE" ? "delete" : "edit"
                return error(403, "You do not have permission to \(verb) this comment.",
                             type: "Microsoft.TeamFoundation.Framework.Server.UnauthorizedRequestException")
            }
            if method == "DELETE" {
                store.threads[index].notes[row].deleted = true
                return (200, "")
            }
            guard let text, !text.isEmpty else { return error(400, "The comment needs content.") }
            store.threads[index].notes[row].text = text
            store.threads[index].notes[row].updated = store.now()
            return (200, comment(store.threads[index].notes[row]))
        }
    }

    /// The vote of reviewer `id` on pull request `number`, a new reviewer added; 400 for an unknown vote or person.
    private static func vote(on number: Int, id: String, _ vote: Int?) -> (status: Int, body: String) {
        guard let vote, [-10, -5, 0, 5, 10].contains(vote) else { return error(400, "The vote is not valid.") }
        guard let person = [me, ada, tess, rory].first(where: { $0.id.lowercased() == id.lowercased() }) else {
            return error(400, "The reviewer is not a member of this project.")
        }
        return store.withLock { store -> (status: Int, body: String) in
            guard var reviewers = store.reviewers[number] else { return notFound }
            let index = reviewers.firstIndex { $0.person.id == person.id } ?? reviewers.endIndex
            if index == reviewers.endIndex { reviewers.append(Reviewer(person: person, vote: vote)) }
            reviewers[index].vote = vote
            store.reviewers[number] = reviewers
            return (200, person.reviewer(vote: vote, required: reviewers[index].required))
        }
    }

    private static let buildStatus = """
        {"id": 1, "state": "succeeded", "description": "Build succeeded", "context": {"name": "build", "genre": "ci"},
         "creationDate": "2026-11-20T08:50:00.1234567Z", "updatedDate": "2026-11-20T08:55:00.1234567Z"}
        """

    private static let rejectedPolicy = """
        {"evaluationId": "b1c2d3e4-0002-4a5b-8c6d-7e8f9a0b1c2d", "status": "rejected",
         "configuration": {"isEnabled": true, "isBlocking": true, "type": {"displayName": "Comment requirements"}},
         "startedDate": "2026-11-21T09:50:00.1234567Z", "completedDate": "2026-11-21T09:50:00.1234567Z"}
        """

    private static let policy = """
        {"evaluationId": "b1c2d3e4-0001-4a5b-8c6d-7e8f9a0b1c2d", "status": "approved",
         "configuration": {"isEnabled": true, "isBlocking": true, "type": {"displayName": "Minimum number of reviewers"}},
         "startedDate": "2026-11-21T09:50:00.1234567Z", "completedDate": "2026-11-21T09:50:00.1234567Z"}
        """
}

/// Answers every request of `GitHubStub.session` itself: never passes one on to the network.
final class GitHubStubProtocol: URLProtocol, @unchecked Sendable {
    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }
    /// The delayed answer's timer (`-HistqGitHubStubDelay`), dropped when the request is cancelled.
    private var delayTimer: Timer?

    override func stopLoading() {
        delayTimer?.invalidate()
        delayTimer = nil
    }

    /// DEBUG `-HistqGitHubStubDelay "<ms>[,<path part>=<ms>…]"`: every stub answer comes `ms` late, or the ms of the
    /// first path part its URL's path contains; none: at once.
    private static let delays: (all: Int, parts: [(String, Int)]) = {
        var all = 0
        var parts: [(String, Int)] = []
        for item in (AppState.launchFlag("-HistqGitHubStubDelay") ?? "").split(separator: ",") {
            let pair = item.split(separator: "=", maxSplits: 1).map { $0.trimmingCharacters(in: .whitespaces) }
            if pair.count == 2, let ms = Int(pair[1]) { parts.append((pair[0], ms)) }
            else if let ms = Int(pair[0]) { all = ms }
        }
        return (all, parts)
    }()

    override func startLoading() {
        var reply = request.url.map { url -> (status: Int, body: String) in
            let method = request.httpMethod ?? "GET"
            let body = request.httpBody ?? request.httpBodyStream.map(Self.read)
            if GitHubStub.failsWrites, GitHubStub.isWrite(method: method, url: url, body: body),
               !GitLabStub.isRebase(method: method, url: url) {
                return url.host() == BitbucketStub.apiHost
                    ? (500, #"{"type": "error", "error": {"message": "Stub write failure"}}"#)
                    : (500, #"{"message": "Stub write failure"}"#)
            }
            return switch url.host() {
            case GitLabStub.repository.host: GitLabStub.reply(method: method, url: url, body: body)
            case BitbucketStub.apiHost: BitbucketStub.reply(method: method, url: url, body: body)
            case BitbucketDCStub.repository.host: BitbucketDCStub.reply(method: method, url: url, body: body)
            case AzureDevOpsStub.repository.host, AzureDevOpsStub.profileHost:
                AzureDevOpsStub.reply(method: method, url: url, body: body)
            default: GitHubStub.reply(method: method, url: url, body: body)
            }
        }
        var headers = ["Content-Type": "application/json"]
        // Data Center names the token's user on every answer (`currentUser()` reads it).
        if request.url?.host() == BitbucketDCStub.repository.host { headers["X-AUSERNAME"] = BitbucketDCStub.username }
        if let url = request.url, let whole = reply,
           let page = Self.page(of: whole, url: url, method: request.httpMethod ?? "GET") {
            reply = (whole.status, page.body)
            headers.merge(page.headers) { _, new in new }
        }
        guard let url = request.url, let reply,
              let response = HTTPURLResponse(url: url, statusCode: reply.status, httpVersion: "HTTP/1.1",
                                             headerFields: headers)
        else {
            client?.urlProtocol(self, didFailWithError: URLError(.unsupportedURL))
            return
        }
        let answer: @Sendable () -> Void = { [self] in
            client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
            client?.urlProtocol(self, didLoad: Data(reply.body.utf8))
            client?.urlProtocolDidFinishLoading(self)
        }
        let delay = Self.delays.parts.first { url.path.contains($0.0) }?.1 ?? Self.delays.all
        guard delay > 0 else { return answer() }
        // On the loading thread's run loop, where URLSession expects the client calls.
        let timer = Timer(timeInterval: Double(delay) / 1000, repeats: false) { _ in answer() }
        delayTimer = timer
        RunLoop.current.add(timer, forMode: .common)
    }

    /// DEBUG `-HistqGitHubStubPageSize <n>`: the items of a list page; nil without the flag.
    private static let pageSize: Int? = AppState.launchFlag("-HistqGitHubStubPageSize").flatMap(Int.init)
        .flatMap { $0 > 0 ? $0 : nil }

    /// With `-HistqGitHubStubPageSize`, the page `url`'s `page` query asks (1 without) of a GitHub or GitLab GET's
    /// list `reply` (a JSON array, or GitHub's `items` or `check_runs` list in its object), and the headers that link
    /// the next and last pages; nil for any other answer.
    private static func page(of reply: (status: Int, body: String), url: URL, method: String)
        -> (body: String, headers: [String: String])?
    {
        let gitLab = url.host() == GitLabStub.repository.host
        guard let size = pageSize, method == "GET", reply.status == 200, gitLab || url.host() == "api.github.com",
              var components = URLComponents(url: url, resolvingAgainstBaseURL: false),
              let json = try? JSONSerialization.jsonObject(with: Data(reply.body.utf8))
        else { return nil }
        let object = json as? [String: Any]
        let key = gitLab ? nil : ["items", "check_runs"].first { object?[$0] is [Any] }
        guard let items = key.map({ object?[$0] as? [Any] }) ?? json as? [Any] else { return nil }
        let number = components.queryItems?.first { $0.name == "page" }?.value.flatMap(Int.init).map { max($0, 1) } ?? 1
        let last = max((items.count + size - 1) / size, 1)
        let slice = Array(items.dropFirst((number - 1) * size).prefix(size))
        var paged: Any = slice
        if let key, var object {
            object[key] = slice
            paged = object
        }
        guard let data = try? JSONSerialization.data(withJSONObject: paged),
              let body = String(data: data, encoding: .utf8) else { return nil }
        if gitLab {
            return (body, ["X-Next-Page": number < last ? "\(number + 1)" : "", "X-Total-Pages": "\(last)"])
        }
        // The request's URL with only `page` changed: the client checks the link's origin.
        func link(_ page: Int, _ rel: String) -> String {
            components.queryItems = (components.queryItems ?? []).filter { $0.name != "page" }
                + [URLQueryItem(name: "page", value: "\(page)")]
            return "<\(components.url?.absoluteString ?? "")>; rel=\"\(rel)\""
        }
        let next = number < last ? [link(number + 1, "next")] : []
        return (body, ["Link": (next + [link(last, "last")]).joined(separator: ", ")])
    }

    /// A request's body: URLSession hands it to the protocol as a stream.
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
#endif
