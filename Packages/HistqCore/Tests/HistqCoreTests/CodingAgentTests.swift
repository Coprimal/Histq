// CodingAgent: the agents' trailer addresses and GitHub bot accounts, by email only.
import HistqCore
import Testing

struct CodingAgentTests {
    @Test("trailer addresses, case and spaces ignored")
    func addresses() {
        #expect(CodingAgent.of(email: "noreply@anthropic.com") == .claude)
        #expect(CodingAgent.of(email: " NoReply@Anthropic.com ") == .claude)
        #expect(CodingAgent.of(email: "noreply@openai.com") == .codex)
        #expect(CodingAgent.of(email: "cursoragent@cursor.com") == .cursor)
        #expect(CodingAgent.of(email: "amp@ampcode.com") == .amp)
        #expect(CodingAgent.of(email: "aider@aider.chat") == .aider)
    }

    @Test("github.com no-reply addresses, with or without the account id")
    func gitHubAccounts() {
        #expect(CodingAgent.of(email: "223556219+Copilot@users.noreply.github.com") == .copilot)
        #expect(CodingAgent.of(email: "198982749+copilot-swe-agent[bot]@users.noreply.github.com") == .copilot)
        #expect(CodingAgent.of(email: "devin-ai-integration[bot]@users.noreply.github.com") == .devin)
        #expect(CodingAgent.of(email: "176961590+gemini-code-assist[bot]@users.noreply.github.com") == .gemini)
    }

    @Test("people and other services are no agent")
    func others() {
        #expect(CodingAgent.of(email: "") == nil)
        #expect(CodingAgent.of(email: "claude@example.com") == nil)
        #expect(CodingAgent.of(email: "someone@anthropic.com") == nil)
        #expect(CodingAgent.of(email: "noreply@github.com") == nil)
        #expect(CodingAgent.of(email: "1+octocat@users.noreply.github.com") == nil)
        #expect(CodingAgent.of(email: "x+copilot@users.noreply.github.com") == nil)
        #expect(CodingAgent.of(email: "dependabot[bot]@users.noreply.github.com") == nil)
    }
}
