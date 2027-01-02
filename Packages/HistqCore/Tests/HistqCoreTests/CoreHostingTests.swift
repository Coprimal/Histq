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

    /// Keeps what it is given.
    private final class Store: OAuthRefresher.Store {
        let pair: Mutex<OAuthRefresher.TokenPair?>
        init(_ pair: OAuthRefresher.TokenPair?) { self.pair = Mutex(pair) }
        func read(_ key: String) async throws -> OAuthRefresher.TokenPair? { pair.withLock { key == "a" ? $0 : nil } }
        func write(_ pair: OAuthRefresher.TokenPair, for key: String) async throws { self.pair.withLock { $0 = pair } }
    }

    private static func accounts(
        _ store: Store, now: Date = Date(timeIntervalSince1970: 1.5),
        refresh: @escaping OAuthRefresher.Refresh = { _, token in DeviceFlow.Token(accessToken: "new-\(token)") }
    ) -> CoreHosting {
        CoreHosting(session: .shared, accounts: .init(store: store, refresh: refresh, now: { now }))
    }

    @Test("a refresher gets the tokens of an account only as bytes, and says what there is not")
    func refresherAnswers() async throws {
        let pair = OAuthRefresher.TokenPair(
            accessToken: "acc", refreshToken: "ref", expiresAt: Date(timeIntervalSince1970: 2.25))
        let hosting = Self.accounts(Store(pair))
        func answer(_ hosting: CoreHosting, _ json: String, _ bytes: String = "") async throws -> [String] {
            let message = try await hosting.answer(Self.asked(json), Data(bytes.utf8))
            let object = try JSONSerialization.jsonObject(with: message.json)
            let sorted = try JSONSerialization.data(withJSONObject: object, options: .sortedKeys)
            return [String(decoding: sorted, as: UTF8.self), String(decoding: message.bytes, as: UTF8.self)]
        }
        #expect(try await answer(hosting, #"{"now":{}}"#) == [#"{"now":1500}"#, ""])
        let read = try await answer(hosting, #"{"store_read":{"key":"a"}}"#)
        #expect(read == [#"{"pair":{"access_token":[0,3],"expires_at":2250,"refresh_token":[3,3]}}"#, "accref"])
        #expect(try await answer(hosting, #"{"store_read":{"key":"b"}}"#) == [#"{"pair":null}"#, ""])
        let bare = try await answer(
            Self.accounts(Store(.init(accessToken: "acc"))), #"{"store_read":{"key":"a"}}"#)
        #expect(bare == [#"{"pair":{"access_token":[0,3],"expires_at":null,"refresh_token":null}}"#, "acc"])
        let renewed = try await answer(hosting, #"{"renew":{"key":"a","refresh_token":[1,3]}}"#, "-old")
        #expect(renewed == [#"{"access_token":[0,7],"expires_in":null,"refresh_token":null}"#, "new-old"])

        let store = Store(nil)
        let saved = try await answer(
            Self.accounts(store),
            #"{"store_write":{"key":"a","pair":{"access_token":[0,3],"refresh_token":[3,3],"expires_at":2250}}}"#, "accref")
        #expect(saved == ["{}", ""])
        let isSame = store.pair.withLock { $0 } == pair
        #expect(isSame)
    }

    @Test("a time that is no number of milliseconds does not end the app", arguments: [
        (Date.distantPast, Int64(-62_135_769_600_000)), (Date(timeIntervalSince1970: 1e300), .max),
        (Date(timeIntervalSince1970: -1e300), .min), (Date(timeIntervalSince1970: .nan), .min),
    ])
    func extremeTimes(now: Date, expected: Int64) async throws {
        let answer = try await Self.accounts(Store(nil), now: now).answer(Self.asked(#"{"now":{}}"#), Data())
        #expect(Self.text(answer) == #"{"now":\#(expected)}"#)
    }

    @Test("every caller of a failed renewal gets the app's own error", .timeLimit(.minutes(1)))
    func sharedRenewalError() async throws {
        final class Own: Error {}
        let own = Own()
        for thrown in [own, CancellationError()] as [any Error] {
            let store = Store(.init(accessToken: "acc", refreshToken: "ref", expiresAt: .distantPast))
            let calls = Mutex(0)
            let (open, gate) = AsyncStream.makeStream(of: Void.self)
            let refresher = OAuthRefresher(store: store, refresh: { _, _ in
                calls.withLock { $0 += 1 }
                for await _ in open { break }
                throw thrown
            })
            let callers = (0..<2).map { _ in Task { try await refresher.token(for: "a") } }
            while calls.withLock({ $0 }) == 0 { await Task.yield() }
            // A caller that leaves does not stop the renewal of the others.
            let leaving = Task { try await refresher.token(for: "a") }
            leaving.cancel()
            await #expect(throws: CancellationError.self) { try await leaving.value }
            gate.finish()
            for caller in callers {
                let error = await #expect(throws: OAuthRefresher.RefresherError.self) { try await caller.value }
                guard case .refreshFailed(let inner) = error else {
                    Issue.record("not a failed renewal")
                    continue
                }
                #expect(thrown is Own ? (inner as? Own) === own : inner is CancellationError)
            }
        }
    }

    @Test("a renewal by the real sign-in saves its tokens, and no error of it shows one", .timeLimit(.minutes(1)))
    func renewalOverTheWire() async throws {
        let old = OAuthRefresher.TokenPair(
            accessToken: "fake-access-old", refreshToken: "fake-refresh-old", expiresAt: .distantPast)
        func renew(_ status: Int, _ body: String) async throws -> (Store, Result<String, any Error>) {
            let stub = StubServer { _ in .init(status: status, body: body) }
            let flow = try OAuthCodeFlow.bitbucketCloud(
                clientID: "app-id", clientSecret: "fake-secret", session: stub.session)
            let store = Store(old)
            let refresher = OAuthRefresher(store: store, refresh: { try await flow.refresh($1) })
            do {
                return (store, .success(try await refresher.token(for: "a")))
            } catch {
                return (store, .failure(error))
            }
        }
        let (renewed, token) = try await renew(
            200, #"{"access_token": "fake-access-new", "refresh_token": "fake-refresh-new"}"#)
        let isSaved = try token.get() == "fake-access-new"
            && renewed.pair.withLock { $0 } == .init(accessToken: "fake-access-new", refreshToken: "fake-refresh-new")
        #expect(isSaved)

        for (status, isRefused) in [(400, true), (503, false)] {
            let (store, result) = try await renew(status, #"{"error": {"message": "no fake-refresh-old"}}"#)
            let error = try #require(throws: OAuthRefresher.RefresherError.self) { _ = try result.get() }
            switch error {
            case .reconnectNeeded: #expect(isRefused)
            case .refreshFailed: #expect(!isRefused)
            case .storeFailed: Issue.record("the store did not fail")
            }
            let shows = ["\(error)", error.localizedDescription].contains { $0.contains("fake-refresh") }
            #expect(!shows)
            let isKept = store.pair.withLock { $0 } == old
            #expect(isKept)
        }
    }

    @Test("tokens that came before a cancel are not lost", .timeLimit(.minutes(1)), arguments: [true, false])
    func cancelAfterTheAnswer(isExchange: Bool) async throws {
        let stub = StubServer { _ in
            .init(body: #"{"access_token": "fake-access", "refresh_token": "fake-refresh-2"}"#)
        }
        var flow = try OAuthCodeFlow.bitbucketCloud(
            clientID: "app-id", clientSecret: "fake-secret", session: stub.session)
        let cancel = Mutex<(@Sendable () -> Void)?>(nil)
        // Comes after the answer and before the op ends.
        flow.hosting = CoreHosting(session: stub.session, observer: { _, _, _, _, _ in cancel.withLock { $0 }?() })
        let (starts, start) = AsyncStream.makeStream(of: Void.self)
        let task = Task { [flow] in
            for await _ in starts { break }
            let token = isExchange
                ? try await flow.exchange("fake-code", for: flow.start()) : try await flow.refresh("fake-refresh")
            return (token, Task.isCancelled)
        }
        cancel.withLock { $0 = { task.cancel() } }
        start.yield()
        let (token, isCancelled) = try await task.value
        let hasAll = token == .init(accessToken: "fake-access", refreshToken: "fake-refresh-2")
        #expect(hasAll && isCancelled)
    }

    @Test("the text of a failed renewal masks a token that an error of the app quotes")
    func renewalText() {
        let error = OAuthRefresher.RefresherError.refreshFailed(
            HostingError.transport("no glpat-aaaaaaaaaaaaaaaaaaaa"))
        for text in ["\(error)", error.localizedDescription] {
            let shows = text.contains("aaaaaaaa")
            #expect(!shows && text.hasPrefix("The sign-in could not be renewed: "))
        }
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
