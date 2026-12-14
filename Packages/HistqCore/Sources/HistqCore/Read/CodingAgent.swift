// The AI coding agents an author or co-author email belongs to (the `Co-authored-by` trailers they write, the GitHub
// bot accounts they commit as), so their avatar can be their logo. Matched by email only, never by name (a person can
// be called Claude): an exact address, or a github.com no-reply address of the agent's account. Sources: each
// vendor's default trailer, and the registry of github.com/baiwumm/ai-commit-trailer (2026-12). Shared corporate
// no-reply addresses (`noreply@google.com`, `no-reply@amazon.com`, ...) are left out: other tools commit with them;
// `noreply@jetbrains.com` is kept, as JetBrains documents it for Junie.
import Foundation

public enum CodingAgent: String, CaseIterable, Sendable {
    case claude, codex, cursor, copilot, gemini, jules, devin, windsurf, amp, aider, opencode, junie, kiro, qwen, cline
    case roocode, kilocode, trae, goose, openhands

    /// The agent `email` belongs to (case and surrounding spaces ignored), nil for anyone else.
    public static func of(email: String) -> CodingAgent? {
        let email = email.trimmingCharacters(in: .whitespacesAndNewlines).lowercased()
        let gitHub = "@users.noreply.github.com"
        guard email.hasSuffix(gitHub) else { return addresses[email] }
        // `<id>+<login>@users.noreply.github.com` or `<login>@users.noreply.github.com`.
        var login = Substring(email.dropLast(gitHub.count))
        if let plus = login.firstIndex(of: "+"), login[..<plus].allSatisfy(\.isNumber) {
            login = login[login.index(after: plus)...]
        }
        return gitHubLogins[String(login)]
    }

    private static let addresses: [String: CodingAgent] = [
        "noreply@anthropic.com": .claude,
        "noreply@openai.com": .codex,
        "cursoragent@cursor.com": .cursor,
        "copilot@github.com": .copilot,
        "noreply@cognition.ai": .devin,
        "windsurf@codeium.ai": .windsurf,
        "amp@ampcode.com": .amp,
        "aider@aider.chat": .aider,
        "noreply@opencode.ai": .opencode,
        "noreply@jetbrains.com": .junie,
        "noreply@kiro.dev": .kiro,
        "noreply@qwen.ai": .qwen,
        "noreply@cline.bot": .cline,
        "noreply@roocode.com": .roocode,
        "noreply@kilocode.ai": .kilocode,
        "noreply+goose@block.xyz": .goose,
        "openhands@all-hands.dev": .openhands,
    ]

    /// GitHub logins, lowercased (the email is).
    private static let gitHubLogins: [String: CodingAgent] = [
        "claude[bot]": .claude,
        "chatgpt-codex-connector[bot]": .codex,
        "cursoragent": .cursor, "cursor[bot]": .cursor,
        "copilot": .copilot, "copilot-swe-agent[bot]": .copilot,
        "gemini-code-assist[bot]": .gemini,
        "google-labs-jules[bot]": .jules,
        "devin-ai-integration[bot]": .devin,
        "opencode-agent[bot]": .opencode,
        "trae-agent": .trae,
        "openhands-agent": .openhands,
    ]
}
