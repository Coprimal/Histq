// S8 and S11: many short calls.
import Foundation
import HistqCore
import HistqCoreFFI

// MARK: - S8

func s8(_ side: Side, file: String) throws -> Metrics {
    let data = try Data(contentsOf: URL(filePath: file))
    guard let language = LanguageTable.language(forPath: file) else { throw HarnessError("no language for \(file)") }
    // As `DiffRows.lines(of:language:row:)` in the app's DiffLineTable.swift, which has the text of a line anyway.
    var parts = data.split(separator: UInt8(ascii: "\n"), omittingEmptySubsequences: false)
    if parts.last?.isEmpty == true { parts.removeLast() }
    let lines = parts.map { bytes in
        let text = String(decoding: bytes, as: UTF8.self)
        return text.hasSuffix("\r") ? String(text.dropLast()) : text
    }

    var time = 0.0
    var proof = Proof()
    switch side {
    case .native:
        for _ in 0..<2 {
            var result: [(tokens: [SyntaxToken], state: ScanState)] = []
            result.reserveCapacity(lines.count)
            var state = ScanState()
            let start = now()
            for line in lines {
                let tokens = SyntaxScanner.scan(line: line, state: &state, language: language)
                result.append((tokens, state))
            }
            time = ms(since: start)
            proof = Proof()
            for line in result { proof.add(line.tokens, state: try packed(line.state)) }
        }
    case .rust:
        guard language.id == "Swift" else { throw HarnessError("the core scans only Swift") }
        for _ in 0..<2 {
            var result: [(tokens: [SyntaxToken], state: UInt64)] = []
            result.reserveCapacity(lines.count)
            var scanner = CoreScanner()
            let start = now()
            for line in lines {
                let tokens = try scanner.scan(line)
                result.append((tokens, scanner.state))
            }
            time = ms(since: start)
            proof = Proof()
            for line in result { proof.add(line.tokens, state: line.state) }
        }
    }
    return ["lines": lines.count, "scan_ms": time, "result_hash": proof.hex()]
}

/// `SyntaxScanner` with the core behind it.
private struct CoreScanner {
    /// The end of the last line, as the core packs it. 0 starts a file.
    var state: UInt64 = 0
    /// The state and one line, in UTF-16.
    private var units: [UInt16] = []
    private static let request = Array(#"{"syntax.line":{"language":"swift"}}"#.utf8)

    mutating func scan(_ line: String) throws -> [SyntaxToken] {
        units.removeAll(keepingCapacity: true)
        for part in 0..<4 { units.append(UInt16(truncatingIfNeeded: state >> (16 * part))) }
        units.append(contentsOf: line.utf16)
        let (tokens, state) = try Self.request.withUnsafeBytes { json in
            try units.withUnsafeBytes { bytes in try Core.call(json: json, bytes: bytes, Self.read) }
        }
        self.state = state
        return tokens
    }

    /// The `scan` layout of core/spike/rust/src/lib.rs, with one line.
    private static func read(_ view: CoreView) throws -> ([SyntaxToken], UInt64) {
        let bytes = view.bytes
        func number(_ at: Int) -> Int { Int(bytes.loadUnaligned(fromByteOffset: at, as: UInt32.self)) }
        guard number(0) == 1 else { throw HarnessError("\(number(0)) lines for one") }
        let tokens = try (0..<number(4)).map { index in
            let at = 24 + index * 12
            let kind: TokenKind = switch number(at + 8) {
            case 0: .keyword
            case 1: .string
            case 2: .number
            case 3: .comment
            case 4: .type
            case 5: .punctuation
            default: throw HarnessError("unknown token kind")
            }
            return SyntaxToken(range: NSRange(location: number(at), length: number(at + 4)), kind: kind)
        }
        return (tokens, bytes.loadUnaligned(fromByteOffset: 8, as: UInt64.self))
    }
}

/// `ScanState` as `ScanState::pack` of core/spike/rust/src/scan.rs. Its mode is internal, so a mirror reads it.
private func packed(_ state: ScanState) throws -> UInt64 {
    guard let mode = Mirror(reflecting: state).descendant("mode") else { throw HarnessError("ScanState has no mode") }
    guard let open = Mirror(reflecting: mode).children.first else { return 0 }
    let values = Mirror(reflecting: open.value).children.compactMap { $0.value as? Int }
    switch (open.label, values.count) {
    case ("blockComment", 2): return 1 | UInt64(values[0]) << 8 | UInt64(values[1]) << 32
    case ("string", 1): return 2 | UInt64(values[0]) << 8
    // A case with one value has it bare in some versions of Swift.
    case ("string", 0): if let rule = open.value as? Int { return 2 | UInt64(rule) << 8 }
    default: break
    }
    throw HarnessError("unknown scan state \(state)")
}

extension Proof {
    fileprivate mutating func add(_ tokens: [SyntaxToken], state: UInt64) {
        add(Int(state))
        add(tokens.count)
        for token in tokens {
            add(token.range.location)
            add(token.range.length)
            add("\(token.kind)")
        }
    }
}

// MARK: - S11

struct Echo: Codable, Sendable {
    let text: String
}

func s11(count: Int, size: Int) throws -> Metrics {
    let empty = try CoreMessage("echo", Echo(text: "")).json.count
    guard size >= empty + 10 else { throw HarnessError("a request has at least \(empty + 10) bytes") }
    var times: [UInt64] = []
    times.reserveCapacity(count)
    let padding = String(repeating: "x", count: size - empty - 10)
    for number in -1000..<count {
        // Another text each time.
        let text = String(2_000_000_000 + number) + padding
        let start = now()
        let request = try CoreMessage("echo", Echo(text: text))
        let reply = try Core.call(request) { try $0.decode(Echo.self) }
        let time = now() - start
        guard reply.text == text, request.json.count == size else { throw HarnessError("not the text that was sent") }
        if number >= 0 { times.append(time) }
    }
    return [
        "calls": times.count, "message_bytes": size, "p95_us": Double(try p95(times)) / 1000,
        "median_us": Double(times.sorted()[times.count / 2]) / 1000, "max_us": Double(times.max() ?? 0) / 1000,
    ]
}
