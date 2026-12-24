// The Swift harness of the go/no-go gate. core/spike/run-gate.sh starts it and says in its header what it must measure
// and print. Throwaway: goes away in phase 4.
import Foundation

func measure(_ experiment: String, _ side: Side, _ options: [String: String]) async throws -> Metrics {
    func text(_ name: String) throws -> String {
        guard let value = options[name] else { throw HarnessError("\(experiment) needs --\(name)") }
        return value
    }
    func number(_ name: String) throws -> Int {
        guard let value = Int(try text(name)), value > 0 else { throw HarnessError("--\(name) is no count") }
        return value
    }
    let mode = try text("mode")
    let modes = [
        "S2": ["cg", "no-cg", "50k"], "S4": ["finished", "streaming"],
        "S5": ["interrupt", "interrupt-ignored", "kill_tree"], "S7": ["pulls", "stream-cancel", "tokens"],
        "S8": ["line"], "S9": ["records"], "S10": ["stream"], "S11": ["echo"],
    ]
    guard modes[experiment]?.contains(mode) == true else { throw HarnessError("no \(experiment) with mode \(mode)") }
    guard side == .rust || !["S4", "S5", "S11"].contains(experiment) else {
        throw HarnessError("\(experiment) has only a rust side")
    }
    switch experiment {
    case "S2": return try await s2(side, repo: text("repo"))
    case "S4": return try await s4(mode: mode, repo: text("repo"), count: number("count"), size: number("size"))
    case "S5": return try await s5(mode: mode, count: number("count"))
    case "S7": return try await s7(side, mode: mode, count: number("count"))
    case "S8": return try s8(side, file: text("file"))
    case "S9": return try await s9(side, repo: text("repo"))
    case "S10": return try await s10(side, repo: text("repo"))
    default: return try s11(count: number("count"), size: number("size"))
    }
}

/// The JSON line of one run.
func report(_ experiment: String, _ side: Side, _ mode: String, _ metrics: Metrics) throws -> Data {
    let answer: [String: Any] = [
        "experiment": experiment, "side": side.rawValue, "mode": mode, "pid": Int(getpid()),
        "started_ms": try processStart(), "core_hash": try Core.buildHash(), "metrics": metrics,
    ]
    return try JSONSerialization.data(withJSONObject: answer, options: .sortedKeys)
}

func main(_ arguments: [String]) async throws {
    guard Core.isABIKnown else { throw HarnessError("the library has another ABI than the header") }
    if arguments.first == "--self-test" {
        return try await selfTest(inOneProcess: arguments.contains("--one-process"))
    }
    guard arguments.first == "run", arguments.count >= 2, arguments.count.isMultiple(of: 2) else {
        throw HarnessError("""
            usage: CoreSpike --self-test [--one-process]
                   CoreSpike run <Sn> --side rust|native --mode <mode> [--repo <path>] [--file <path>] [--count <n>] \
            [--size <n>]
            """)
    }
    var options: [String: String] = [:]
    for at in stride(from: 2, to: arguments.count, by: 2) {
        guard arguments[at].hasPrefix("--") else { throw HarnessError("not an option: \(arguments[at])") }
        options[String(arguments[at].dropFirst(2))] = arguments[at + 1]
    }
    guard let side = options["side"].flatMap(Side.init) else { throw HarnessError("--side is rust or native") }
    let metrics = try await measure(arguments[1], side, options)
    let line = try report(arguments[1], side, options["mode"] ?? "", metrics)
    FileHandle.standardOutput.write(line + Data("\n".utf8))
}

do {
    try await main(Array(CommandLine.arguments.dropFirst()))
    // At once: nothing may print behind the JSON.
    exit(0)
} catch {
    FileHandle.standardError.write(Data("CoreSpike: \(error)\n".utf8))
    exit(1)
}
