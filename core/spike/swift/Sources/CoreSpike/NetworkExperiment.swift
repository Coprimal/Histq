// S7: the core's requests through the host's URLSession, against today's clients, both on a stub.
import CryptoKit
import Foundation
import HistqCore
import Synchronization

private let token = "histq-fake-token-0123456789"

func s7(_ side: Side, mode: String, count: Int) async throws -> Metrics {
    let asked = Mutex(0)
    // Ends in a store's lock or a refresh in the app, so it is async there too.
    let tokens: @Sendable (String) async throws -> String? = { _ in
        asked.withLock { $0 += 1 }
        return token
    }
    let stub = StubServer(handler: mode == "pulls" ? servePulls : serveChat)
    let host = CoreHost(session: stub.session, token: tokens)
    var metrics: Metrics
    switch mode {
    case "pulls":
        let pulls = side == .rust ? try await corePulls(host) : try await nativePulls(stub.session)
        metrics = ["result_hash": try proof(pulls), "pulls": pulls.count]
    case "stream-cancel":
        metrics = try await cancelStream(side, stub, host)
    case "tokens":
        guard side == .rust else { throw HarnessError("tokens has only a rust side") }
        struct Loop: Encodable { let count: Int }
        struct Done: Decodable { let tokens: Int }
        let done: Done = try await Core.run(CoreMessage("token.loop", Loop(count: count)), host: host).decode()
        guard done.tokens == count else { throw HarnessError("the core counted \(done.tokens) tokens") }
        metrics = [:]
    default: throw HarnessError("unknown mode \(mode)")
    }
    // What ends on other threads gets a moment.
    let isClean: () -> Bool = { Ledger.alive == 0 && stub.running == 0 }
    _ = await wait(5, for: isClean)
    let tasks = await stub.session.allTasks.count
    if mode != "tokens" {
        metrics["requests"] = stub.requests.count
        metrics["requests_hash"] = try proof(stub.requests)
    }
    metrics["token_callbacks"] = asked.withLock { $0 }
    metrics["leaked"] = Ledger.alive + stub.running + tasks
    return metrics
}

/// Method, URL, the headers a server looks at, and the body, in no order: pages 2 and 3 are asked at the same time.
private func proof(_ requests: [URLRequest]) throws -> String {
    let texts = try requests.map { request in
        let headers = ["Accept", "Authorization", "Content-Type", "User-Agent", "X-GitHub-Api-Version"].map {
            request.value(forHTTPHeaderField: $0) ?? "-"
        }
        // The order of an object's keys is not the same.
        let body = try request.httpBody.map { body in
            let object = try JSONSerialization.jsonObject(with: body)
            let sorted = try JSONSerialization.data(withJSONObject: object, options: .sortedKeys)
            return String(decoding: sorted, as: UTF8.self)
        }
        return ([request.httpMethod ?? "-", request.url?.absoluteString ?? "-"] + headers + [body ?? "-"])
            .joined(separator: "\n")
    }
    var proof = Proof()
    for text in texts.sorted() { proof.add(text) }
    return proof.hex()
}

// MARK: - Pull requests

private let pullsURL = "https://api.github.com/repos/octo/hello/pulls?state=open&per_page=100"

/// 3 pages of 100. Refuses a request that today's client would not send.
private let servePulls: @Sendable (URLRequest) -> StubServer.Reply = { request in
    let pages = [pullsURL: 1, pullsURL + "&page=2": 2, pullsURL + "&page=3": 3]
    guard let url = request.url?.absoluteString, let page = pages[url], request.httpMethod == "GET",
          request.value(forHTTPHeaderField: "Accept") == "application/vnd.github.full+json",
          request.value(forHTTPHeaderField: "X-GitHub-Api-Version") == "2022-11-28",
          request.value(forHTTPHeaderField: "User-Agent") == "Histq",
          request.value(forHTTPHeaderField: "Authorization") == "Bearer \(token)"
    else { return .init(status: 400, body: #"{"message":"unexpected request"}"#) }
    func link(_ page: Int, _ rel: String) -> String {
        "<https://api.github.com/repositories/1/pulls?state=open&per_page=100&page=\(page)>; rel=\"\(rel)\""
    }
    let links = (page < 3 ? [link(page + 1, "next"), link(3, "last")] : []) + (page > 1 ? [link(1, "first")] : [])
    let pulls = (1...100).map { pullJSON((page - 1) * 100 + $0) }
    return .init(headers: ["Link": links.joined(separator: ", ")], body: "[\(pulls.joined(separator: ","))]")
}

private func pullJSON(_ number: Int) -> String {
    let isMerged = number % 7 == 0
    return """
    {"id": \(9_000_000_000 + number), "number": \(number), "title": "PR \(number): \\"Xin chào\\" 👋 \\u00e9",
     "state": "\(isMerged ? "closed" : "open")", "draft": \(number % 3 == 0),
     "html_url": "https://github.com/octo/hello/pull/\(number)", "locked": false,
     "user": \(number % 11 == 0 ? "null" : #"{"id": 1, "login": "octo", "avatar_url": "https://avatars.example/u/1"}"#),
     "head": {"label": "octo:feature", "ref": "feature/\(number)", "sha": "aaaa"},
     "base": {"ref": "main", "sha": "bbbb", "repo": {"id": 5}},
     "body": \(number % 5 == 0 ? "null" : "\"Line 1\\r\\nLine 2\""), "body_html": "<p>Hi</p>",
     "created_at": "2026-11-01T10:00:00Z", "updated_at": "2026-11-02T10:00:00Z",
     "merged_at": \(isMerged ? "\"2026-11-03T10:00:00Z\"" : "null"),
     "labels": [{"name": "bug", "color": "ff0000", "description": null}],
     "assignees": [{"id": 2, "login": "hubot"}], "requested_reviewers": []}
    """
}

private func nativePulls(_ session: URLSession) async throws -> [HostedPullRequest] {
    let repo = HostedRepository(host: "github.com", owner: "octo", name: "hello")
    return try await GitHubClient(token: token, session: session).pullRequests(in: repo, state: .open)
}

private func corePulls(_ host: CoreHost) async throws -> [HostedPullRequest] {
    struct Request: Encodable {
        var owner = "octo"
        var name = "hello"
        var state = "open"
    }
    struct Done: Decodable { let pulls: [HostedPullRequest] }
    let message = try await Core.run(CoreMessage("github.pulls", Request()), host: host)
    // As `HostingHTTP.decode`.
    let decoder = JSONDecoder()
    decoder.dateDecodingStrategy = .iso8601
    return try decoder.decode(Done.self, from: message.json).pulls
}

private func proof(_ pulls: [HostedPullRequest]) throws -> String {
    let encoder = JSONEncoder()
    encoder.outputFormatting = .sortedKeys
    encoder.dateEncodingStrategy = .iso8601
    var proof = Proof()
    for pull in pulls { proof.add(String(decoding: try encoder.encode(pull), as: UTF8.self)) }
    return proof.hex()
}

// MARK: - The AI stream

/// Text after text, each event cut inside a character, for as long as the client listens.
private let serveChat: @Sendable (URLRequest) -> StubServer.Reply = { request in
    let body = request.httpBody.flatMap { try? JSONSerialization.jsonObject(with: $0) } as? NSDictionary
    let expected: NSDictionary = [
        "model": "m-1", "stream": true,
        "messages": [["role": "system", "content": "Be brief."], ["role": "user", "content": "Why?"]],
    ]
    guard request.url?.absoluteString == "https://api.openai.com/v1/chat/completions", request.httpMethod == "POST",
          request.value(forHTTPHeaderField: "Content-Type") == "application/json",
          request.value(forHTTPHeaderField: "Accept") == "text/event-stream",
          request.value(forHTTPHeaderField: "Authorization") == "Bearer \(token)", body == expected
    else { return .init(status: 400, body: #"{"error":{"message":"unexpected request"}}"#) }
    return .init(headers: ["Content-Type": "text/event-stream"], endless: { piece in
        let event = Array(#"data: {"choices":[{"delta":{"content":"\#(piece / 2) chào 👋 "}}]}"#.utf8) + [0x0A, 0x0A]
        // The first half ends after two of the four bytes of the hand.
        let cut = event.lastIndex(of: 0xF0)! + 2
        return Data(piece % 2 == 0 ? event[..<cut] : event[cut...])
    })
}

private func coreTexts(_ host: CoreHost) throws -> AsyncThrowingStream<String, any Error> {
    struct Request: Encodable {
        var model = "m-1"
        var system = "Be brief."
        var prompt = "Why?"
    }
    struct Item: Decodable { let text: String? }
    return Core.stream(try CoreMessage("ai.stream", Request()), host: host) { view, stream in
        if let text = try view.decode(Item.self).text { stream.yield(text) }
    }
}

private func cancelStream(_ side: Side, _ stub: StubServer, _ host: CoreHost) async throws -> Metrics {
    let texts = switch side {
    case .rust: try coreTexts(host)
    case .native:
        try AIChatClient(provider: .openAI, apiKey: token, session: stub.session).stream(AIChatRequest(
            model: "m-1", system: "Be brief.", messages: [AIChatMessage(role: .user, text: "Why?")]))
    }
    let cancelled = Ledger.cancelledOps.load(ordering: .relaxed)
    // As the app's `AIResultSheet`: the task is cancelled from outside, and the check behind the loop tells that from
    // an answer that ended.
    let (fifth, sayFifth) = AsyncStream.makeStream(of: Void.self)
    let received = Mutex<[String]>([])
    let reader = Task {
        for try await text in texts {
            let count = received.withLock {
                $0.append(text)
                return $0.count
            }
            if count == 5 { sayFifth.finish() }
        }
        try Task.checkCancellation()
    }
    let watchdog = Task {
        try await Task.sleep(for: .seconds(30))
        sayFifth.finish()
    }
    for await _ in fifth {}
    watchdog.cancel()
    reader.cancel()
    var isNative = false
    do {
        try await reader.value
    } catch is CancellationError {
        isNative = true
    }
    let atError = received.withLock { $0 }
    let start = now()
    var hasStopped = await wait(5) { stub.stopped == 1 && stub.running == 0 }
    let stopMS = ms(since: start)
    // Nothing more, neither from the server nor to the caller.
    let pieces = stub.pieces
    try await Task.sleep(for: .milliseconds(200))
    hasStopped = hasStopped && stub.pieces <= pieces + 1 && received.withLock { $0.count } == atError.count
    if side == .rust {
        // The core must have ended the op with its own "cancelled", not only the Swift stream.
        isNative = isNative && Ledger.cancelledOps.load(ordering: .relaxed) == cancelled + 1
    }
    var proof = Proof()
    for text in atError.prefix(5) { proof.add(text) }
    guard atError.count >= 5 else { throw HarnessError("only \(atError.count) texts came") }
    return [
        "result_hash": proof.hex(), "native_cancel": isNative, "stream_stopped": hasStopped, "stop_ms": stopMS,
        "texts": atError.count,
    ]
}
