// `StubServer` and `StubURLProtocol` of Packages/HistqCore/Tests/HistqCoreTests/GitHubClientTests.swift, which
// AIToolLoopTests.swift uses too: a test target cannot be imported. No request of a stub's session leaves the machine.
// Without the redirects, and with one addition: a body that never ends, and what became of it.
import Foundation
import Synchronization

/// Serves every request of its own `URLSession` through `StubURLProtocol` and records them (body included).
final class StubServer: Sendable {
    struct Reply: Sendable {
        var status = 200
        var headers: [String: String] = [:]
        var body = ""
        /// Instead of `body`: the pieces of a body, one every 5 ms, until the client stops it.
        var endless: (@Sendable (_ piece: Int) -> Data)?
    }

    private struct State {
        var requests: [URLRequest] = []
        var running = 0
        var stopped = 0
        var pieces = 0
    }

    let id = UUID().uuidString
    let session: URLSession
    private let state = Mutex(State())
    let handler: @Sendable (URLRequest) -> Reply

    init(handler: @escaping @Sendable (URLRequest) -> Reply) {
        self.handler = handler
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [StubURLProtocol.self]
        configuration.httpAdditionalHeaders = [StubURLProtocol.serverHeader: id]
        session = URLSession(configuration: configuration)
        // Kept for the whole run: a server is tiny, and removing it would race late callbacks.
        StubURLProtocol.servers.withLock { $0[id] = self }
    }

    var requests: [URLRequest] { state.withLock { $0.requests } }
    /// Loads that neither ended nor were stopped.
    var running: Int { state.withLock { $0.running } }
    /// Endless bodies the client stopped.
    var stopped: Int { state.withLock { $0.stopped } }
    /// Pieces of endless bodies sent so far.
    var pieces: Int { state.withLock { $0.pieces } }

    fileprivate func began(_ request: URLRequest) {
        state.withLock {
            $0.requests.append(request)
            $0.running += 1
        }
    }

    fileprivate func ended() { state.withLock { $0.running -= 1 } }

    fileprivate func wasStopped() {
        state.withLock {
            $0.running -= 1
            $0.stopped += 1
        }
    }

    fileprivate func sentPiece() { state.withLock { $0.pieces += 1 } }
}

/// Finds the request's `StubServer` by a header the session adds, so concurrent sessions never share a handler.
final class StubURLProtocol: URLProtocol, @unchecked Sendable {
    static let serverHeader = "X-Histq-Stub"
    static let servers = Mutex<[String: StubServer]>([:])

    /// The server of an endless body that runs.
    private let endless = Mutex<StubServer?>(nil)

    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func stopLoading() {
        endless.withLock { $0.take() }?.wasStopped()
    }

    override func startLoading() {
        var request = request
        if request.httpBody == nil, let stream = request.httpBodyStream {
            request.httpBody = Self.read(stream)
        }
        let id = request.value(forHTTPHeaderField: Self.serverHeader) ?? ""
        guard let server = Self.servers.withLock({ $0[id] }), let url = request.url else {
            client?.urlProtocol(self, didFailWithError: URLError(.unsupportedURL))
            return
        }
        server.began(request)
        let reply = server.handler(request)
        let response = HTTPURLResponse(
            url: url, statusCode: reply.status, httpVersion: "HTTP/1.1", headerFields: reply.headers)!
        client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
        if let piece = reply.endless {
            endless.withLock { $0 = server }
            Thread.detachNewThread { self.send(piece) }
            return
        }
        client?.urlProtocol(self, didLoad: Data(reply.body.utf8))
        server.ended()
        client?.urlProtocolDidFinishLoading(self)
    }

    private func send(_ piece: @Sendable (Int) -> Data) {
        var number = 0
        while let server = endless.withLock({ $0 }) {
            server.sentPiece()
            client?.urlProtocol(self, didLoad: piece(number))
            number += 1
            Thread.sleep(forTimeInterval: 0.005)
        }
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
