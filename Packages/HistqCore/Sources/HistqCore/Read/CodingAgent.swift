// The AI coding agents an author or co-author email belongs to (the `Co-authored-by` trailers they write, the GitHub
// bot accounts they commit as), so their avatar can be their logo. Matched by email only, never by name (a person can
// be called Claude): an exact address, or a github.com no-reply address of the agent's account. The addresses come
// from the Rust core (core/histq-core/src/authors.rs), once; an email is matched here, as every avatar asks.
import Foundation

public enum CodingAgent: String, CaseIterable, Decodable, Sendable {
    case claude, codex, cursor, copilot, gemini, jules, devin, windsurf, amp, aider, opencode, junie, kiro, qwen, cline
    case roocode, kilocode, trae, goose, openhands

    /// The agent `email` belongs to (case and surrounding spaces ignored), nil for anyone else.
    public static func of(email: String) -> CodingAgent? {
        let email = email.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        guard email.hasSuffix(table.github_suffix) else { return table.addresses[email] }
        // `<id>+<login>@users.noreply.github.com` or `<login>@users.noreply.github.com`.
        var login = Substring(email.dropLast(table.github_suffix.count))
        if let plus = login.firstIndex(of: "+"), login[..<plus].allSatisfy(\.isNumber) {
            login = login[login.index(after: plus)...]
        }
        return table.github_logins[String(login)]
    }

    private struct Table: Decodable {
        let addresses: [String: CodingAgent]
        let github_suffix: String
        /// Lowercased, as the email is.
        let github_logins: [String: CodingAgent]
    }

    private static let table: Table = RustCore.must {
        try RustCore.call(CoreMessage("authors.agents", [String: String]())) { try $0.decode() }
    }
}
