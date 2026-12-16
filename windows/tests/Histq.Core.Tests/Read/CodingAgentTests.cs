// CodingAgent: the agents' trailer addresses and GitHub bot accounts, by email only.
// Ported from CodingAgentTests.swift at ee39bcc.
namespace Histq.Core.Tests;

public sealed class CodingAgentTests
{
    // Trailer addresses, case and spaces ignored.
    [Fact]
    public void Addresses()
    {
        Assert.Equal(CodingAgent.Claude, CodingAgent.Of("noreply@anthropic.com"));
        Assert.Equal(CodingAgent.Claude, CodingAgent.Of(" NoReply@Anthropic.com "));
        Assert.Equal(CodingAgent.Codex, CodingAgent.Of("noreply@openai.com"));
        Assert.Equal(CodingAgent.Cursor, CodingAgent.Of("cursoragent@cursor.com"));
        Assert.Equal(CodingAgent.Amp, CodingAgent.Of("amp@ampcode.com"));
        Assert.Equal(CodingAgent.Aider, CodingAgent.Of("aider@aider.chat"));
    }

    // github.com no-reply addresses, with or without the account id.
    [Fact]
    public void GitHubAccounts()
    {
        Assert.Equal(CodingAgent.Copilot, CodingAgent.Of("223556219+Copilot@users.noreply.github.com"));
        Assert.Equal(CodingAgent.Copilot, CodingAgent.Of("198982749+copilot-swe-agent[bot]@users.noreply.github.com"));
        Assert.Equal(CodingAgent.Devin, CodingAgent.Of("devin-ai-integration[bot]@users.noreply.github.com"));
        Assert.Equal(CodingAgent.Gemini, CodingAgent.Of("176961590+gemini-code-assist[bot]@users.noreply.github.com"));
    }

    // People and other services are no agent.
    [Fact]
    public void Others()
    {
        Assert.Null(CodingAgent.Of(""));
        Assert.Null(CodingAgent.Of("claude@example.com"));
        Assert.Null(CodingAgent.Of("someone@anthropic.com"));
        Assert.Null(CodingAgent.Of("noreply@github.com"));
        Assert.Null(CodingAgent.Of("1+octocat@users.noreply.github.com"));
        Assert.Null(CodingAgent.Of("x+copilot@users.noreply.github.com"));
        Assert.Null(CodingAgent.Of("dependabot[bot]@users.noreply.github.com"));
    }
}
