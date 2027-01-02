// The app as the host of the core's ops on code hosts: one request without its redirects, the token, the wait, and what
// it does with a request or an error that it does not know. What the core makes of the answers is tested in Rust.
import Foundation
@testable import HistqCore
import Synchronization
import Testing

struct CoreHostingTests {
    private static let token = "a-made-up-token"

    /// The request as the core sends it.
    private static func asked(_ json: String) throws -> CoreRequest {
        try JSONDecoder().decode(CoreRequest.self, from: Data(json.utf8))
    }

    private static func text(_ message: CoreMessage) -> String {
        String(decoding: message.json, as: UTF8.self)
    }

    @Test("a request goes out with its secrets, and a redirect is only reported")
    func oneRequest() async throws {
        struct Answer: Decodable {
            let status: Int
            let headers: [[String]]
            let redirect: String?
        }
        let stub = StubServer { _ in
            .init(
                status: 307, headers: ["X-Test": "yes"], body: "moved",
                redirect: URL(string: "https://code.example/oauth/next"))
        }
        let hosting = CoreHosting(session: stub.session)
        let secrets = "Bearer \(Self.token)a=b"
        let asked = try Self.asked(
            """
            {"http":{"load":1,"method":"POST","url":"https://code.example/oauth/token","origin":"https://code.example",
             "headers":[["Accept","text/plain"]],"authorization":[0,\(secrets.utf8.count - 3)],
             "body":[\(secrets.utf8.count - 3),3]}}
            """)
        let answer = try await hosting.answer(asked, Data(secrets.utf8))

        let sent = try #require(stub.requests.first)
        #expect(stub.requests.count == 1)
        #expect(sent.httpMethod == "POST" && sent.value(forHTTPHeaderField: "Accept") == "text/plain")
        let isAuthorized = sent.value(forHTTPHeaderField: "Authorization") == "Bearer \(Self.token)"
        #expect(isAuthorized)
        #expect(sent.httpBody == Data("a=b".utf8))
        let reply = try answer.decode(Answer.self)
        #expect(reply.status == 307 && reply.redirect == "https://code.example/oauth/next")
        #expect(reply.headers.contains(["X-Test", "yes"]))
        #expect(answer.bytes == Data("moved".utf8))
    }

    @Test(
        "a URL that is not on the origin the core named, or not https, is not asked",
        arguments: [
            ("https://evil.example/", "https://code.example"), ("https://code.example:8443/", "https://code.example"),
            ("http://code.example/", "https://code.example"), ("http://code.example/", "http://code.example"),
        ])
    func anotherOrigin(url: String, origin: String) async throws {
        let stub = StubServer { _ in .init(body: "") }
        let hosting = CoreHosting(session: stub.session)
        let asked = try Self.asked(
            #"{"http":{"load":1,"method":"GET","url":"\#(url)","origin":"\#(origin)","headers":[]}}"#)
        let failure = await #expect(throws: CoreFailure.self) { _ = try await hosting.answer(asked, Data()) }
        #expect(failure?.kind == "host_error")
        #expect(stub.requests.isEmpty)
    }

    @Test("a sign-in follows a redirect that the core allows")
    func followedRedirect() async throws {
        let stub = StubServer { request in
            request.url?.path() == "/gitlab/oauth/token"
                ? .init(status: 307, body: "", redirect: URL(string: "https://code.example/gitlab/oauth/token2"))
                : .init(body: #"{"access_token": "\#(Self.token)"}"#)
        }
        let flow = try DeviceFlow(
            kind: .gitlab, host: "code.example", basePath: "gitlab", clientID: "app-id", session: stub.session)
        let token = try await flow.refresh("made-up-refresh")
        let isExpected = token == DeviceFlow.Token(accessToken: Self.token)
        #expect(isExpected)
        #expect(stub.requests.map { $0.url?.path() } == ["/gitlab/oauth/token", "/gitlab/oauth/token2"])
        #expect(stub.requests.map(\.httpBody) == [stub.requests[0].httpBody, stub.requests[0].httpBody])
    }

    @Test("an account without a token says so, and the refused token reaches the app")
    func tokens() async throws {
        let refused = Mutex<[String?]>([])
        let hosting = CoreHosting(session: .shared, token: { rejected in
            refused.withLock { $0.append(rejected) }
            return rejected == nil ? nil : Self.token
        })
        let none = try await hosting.answer(Self.asked(#"{"token":{"rejected":null}}"#), Data())
        #expect(Self.text(none) == #"{"token":null}"# && none.bytes.isEmpty)
        let fresh = try await hosting.answer(Self.asked(#"{"token":{"rejected":[1,3]}}"#), Data("-old".utf8))
        #expect(Self.text(fresh) == #"{"token":[0,15]}"#)
        #expect(fresh.bytes == Data(Self.token.utf8))
        #expect(refused.withLock { $0 } == [nil, "old"])
    }

    @Test(
        "what nothing here takes is answered with no_host",
        arguments: [#"{"token":{"rejected":null}}"#, #"{"process_started":{"pid":1}}"#, #"{"store_read":{}}"#])
    func unknownRequest(json: String) async throws {
        let hosting = CoreHosting(session: .shared)
        let failure = await #expect(throws: CoreFailure.self) {
            _ = try await hosting.answer(Self.asked(json), Data())
        }
        #expect(failure?.kind == "no_host")
        // Without a handle there are no shared loads.
        let load = try #require(try Self.asked(#"{"start_load":{"load":1}}"#).start_load)
        #expect(hosting.start(load)?.kind == "no_host")
    }

    private struct Flow: Encodable {
        let kind = "github"
        let host = "code.example"
        let base_path: [String] = []
        let client_id = "app-id"
    }

    @Test("an error while a load that others wait for is reported does not end it", .timeLimit(.minutes(1)))
    func failingObserver() async throws {
        struct Wait: Encodable {
            let flow = Flow()
            let device_code = [0, 3]
            // Long enough for two polls. An item comes after each.
            let expires_in = 10
            let interval = 5
        }
        struct Failed: Error {}
        let stub = StubServer { _ in .init(body: #"{"error": "authorization_pending"}"#) }
        let (items, item) = AsyncStream.makeStream(of: Void.self)
        let failure = RustCore.startAlone(
            try CoreMessage("hosting.device.wait", Wait(), bytes: Data("dev".utf8)),
            onItem: { _ in
                item.yield()
                throw Failed()
            }, hosting: CoreHosting(session: stub.session, sleep: { _ in }))
        #expect(failure == nil)
        var count = 0
        for await _ in items {
            count += 1
            if count == 2 { break }
        }
        #expect(count == 2 && stub.requests.count == 2)
    }

    @Test("the request observer gets a request with its redirects once, as it ends")
    func observer() async throws {
        struct Refresh: Encodable {
            let flow = Flow()
            let refresh_token = [0, 3]
        }
        let stub = StubServer { request in
            request.url?.path() == "/login/oauth/access_token"
                ? .init(status: 307, body: "", redirect: URL(string: "https://code.example/login/oauth/token2"))
                : .init(status: 400, body: "")
        }
        let seen = Mutex<[(request: String, start: UInt64, end: UInt64)]>([])
        let hosting = CoreHosting(session: stub.session, observer: { method, url, start, end, status in
            seen.withLock { $0.append(("\(method) \(url) \(status)", start, end)) }
        })
        let request = try CoreMessage("hosting.device.refresh", Refresh(), bytes: Data("old".utf8))
        await #expect(throws: HostingError.self) { _ = try await hosting.run(request) }
        let told = seen.withLock { $0 }
        #expect(told.map(\.request) == ["POST https://code.example/login/oauth/access_token 400"])
        #expect(told.allSatisfy { $0.start < $0.end })
        #expect(stub.requests.count == 2)
    }

    @Test("an error of the app comes out as it was, and tells the core only what it may know")
    func ownErrors() async throws {
        struct Quoting: Error {
            let secret = CoreHostingTests.token
        }
        let stub = StubServer { _ in .init(body: "") }
        let flow = try DeviceFlow(
            clientID: "app-id", session: stub.session, sleep: { _ in throw Quoting() })
        let code = DeviceFlow.DeviceCode(
            deviceCode: "dev", userCode: "U", verificationURI: "https://code.example", expiresIn: 900, interval: 5)
        await #expect(throws: Quoting.self) { try await flow.waitForToken(code) }
        #expect(stub.requests.isEmpty)

        let hosting = CoreHosting(session: .shared, sleep: { _ in throw Quoting() })
        let failure = await #expect(throws: CoreFailure.self) {
            _ = try await hosting.answer(Self.asked(#"{"wait":{"milliseconds":5}}"#), Data())
        }
        let told = String(decoding: failure?.json ?? Data(), as: UTF8.self)
        #expect(told.contains(#""class":"other""#) && told.contains("Quoting"))
        #expect(!told.contains(Self.token))
    }

    @Test("a cancel ends the wait of a sign-in, and no more is asked", .timeLimit(.minutes(1)))
    func cancelledSignIn() async throws {
        let stub = StubServer { _ in .init(body: #"{"error": "authorization_pending"}"#) }
        let (waits, waiting) = AsyncStream.makeStream(of: Duration.self)
        let (stops, stopped) = AsyncStream.makeStream(of: Void.self)
        let flow = try DeviceFlow(clientID: "app-id", session: stub.session, sleep: {
            waiting.yield($0)
            defer { stopped.yield() }
            try await Task.sleep(for: .seconds(20))
        })
        let code = DeviceFlow.DeviceCode(
            deviceCode: "dev", userCode: "U", verificationURI: "https://code.example", expiresIn: 900, interval: 5)
        let task = Task { try await flow.waitForToken(code) }
        var iterator = waits.makeAsyncIterator()
        #expect(await iterator.next() == .seconds(5))
        let clock = ContinuousClock.now
        task.cancel()
        await #expect(throws: CancellationError.self) { _ = try await task.value }
        // What the app does for the sign-in ends too.
        for await _ in stops { break }
        #expect(ContinuousClock.now - clock < .seconds(15))
        #expect(stub.requests.isEmpty)
    }
}
