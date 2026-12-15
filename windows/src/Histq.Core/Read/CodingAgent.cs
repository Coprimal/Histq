// The AI coding agents an author or co-author email belongs to (the `Co-authored-by` trailers they write, the GitHub
// bot accounts they commit as), so their avatar can be their logo. Matched by email only, never by name (a person can
// be called Claude): an exact address, or a github.com no-reply address of the agent's account. Sources: each
// vendor's default trailer, and the registry of github.com/baiwumm/ai-commit-trailer (2026-12). Shared corporate
// no-reply addresses (`noreply@google.com`, `no-reply@amazon.com`, ...) are left out: other tools commit with them;
// `noreply@jetbrains.com` is kept, as JetBrains documents it for Junie.
// Ported from CodingAgent.swift at ee39bcc. Swift's string raw values are the members' names in lowercase
// (CodingAgents.RawValue), and its static `of(email:)` is a static extension member, so it reads CodingAgent.Of.
namespace Histq.Core;

public enum CodingAgent
{
    Claude,
    Codex,
    Cursor,
    Copilot,
    Gemini,
    Jules,
    Devin,
    Windsurf,
    Amp,
    Aider,
    OpenCode,
    Junie,
    Kiro,
    Qwen,
    Cline,
    RooCode,
    KiloCode,
    Trae,
    Goose,
    OpenHands,
}

public static class CodingAgents
{
    private const string GitHub = "@users.noreply.github.com";

    private static readonly Dictionary<string, CodingAgent> Addresses = new(StringComparer.Ordinal)
    {
        ["noreply@anthropic.com"] = CodingAgent.Claude,
        ["noreply@openai.com"] = CodingAgent.Codex,
        ["cursoragent@cursor.com"] = CodingAgent.Cursor,
        ["copilot@github.com"] = CodingAgent.Copilot,
        ["noreply@cognition.ai"] = CodingAgent.Devin,
        ["windsurf@codeium.ai"] = CodingAgent.Windsurf,
        ["amp@ampcode.com"] = CodingAgent.Amp,
        ["aider@aider.chat"] = CodingAgent.Aider,
        ["noreply@opencode.ai"] = CodingAgent.OpenCode,
        ["noreply@jetbrains.com"] = CodingAgent.Junie,
        ["noreply@kiro.dev"] = CodingAgent.Kiro,
        ["noreply@qwen.ai"] = CodingAgent.Qwen,
        ["noreply@cline.bot"] = CodingAgent.Cline,
        ["noreply@roocode.com"] = CodingAgent.RooCode,
        ["noreply@kilocode.ai"] = CodingAgent.KiloCode,
        ["noreply+goose@block.xyz"] = CodingAgent.Goose,
        ["openhands@all-hands.dev"] = CodingAgent.OpenHands,
    };

    /// <summary>GitHub logins, lowercased (the email is).</summary>
    private static readonly Dictionary<string, CodingAgent> GitHubLogins = new(StringComparer.Ordinal)
    {
        ["claude[bot]"] = CodingAgent.Claude,
        ["chatgpt-codex-connector[bot]"] = CodingAgent.Codex,
        ["cursoragent"] = CodingAgent.Cursor,
        ["cursor[bot]"] = CodingAgent.Cursor,
        ["copilot"] = CodingAgent.Copilot,
        ["copilot-swe-agent[bot]"] = CodingAgent.Copilot,
        ["gemini-code-assist[bot]"] = CodingAgent.Gemini,
        ["google-labs-jules[bot]"] = CodingAgent.Jules,
        ["devin-ai-integration[bot]"] = CodingAgent.Devin,
        ["opencode-agent[bot]"] = CodingAgent.OpenCode,
        ["trae-agent"] = CodingAgent.Trae,
        ["openhands-agent"] = CodingAgent.OpenHands,
    };

    extension(CodingAgent)
    {
        /// <summary>The agent <paramref name="email"/> belongs to (case and surrounding spaces ignored), null for
        /// anyone else.</summary>
        public static CodingAgent? Of(string email)
        {
            ArgumentNullException.ThrowIfNull(email);
            email = email.Trim().ToLowerInvariant();
            if (!email.EndsWith(GitHub, StringComparison.Ordinal))
                return Addresses.TryGetValue(email, out var agent) ? agent : null;
            // `<id>+<login>@users.noreply.github.com` or `<login>@users.noreply.github.com`.
            var login = email[..^GitHub.Length];
            var plus = login.IndexOf('+', StringComparison.Ordinal);
            if (plus >= 0 && login[..plus].All(char.IsNumber))
                login = login[(plus + 1)..];
            return GitHubLogins.TryGetValue(login, out var bot) ? bot : null;
        }
    }

    extension(CodingAgent agent)
    {
        /// <summary>The Mac raw value: <c>claude</c>, <c>codex</c>, ... <c>openhands</c> (the asset names'
        /// part).</summary>
        public string RawValue => agent.ToString().ToLowerInvariant();
    }
}
