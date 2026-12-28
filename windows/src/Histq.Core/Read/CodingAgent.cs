// The AI coding agents an author or co-author email belongs to (the `Co-authored-by` trailers they write, the GitHub
// bot accounts they commit as), so their avatar can be their logo. Matched by email only, never by name (a person can
// be called Claude): an exact address, or a github.com no-reply address of the agent's account. The addresses come
// from the Rust core (core/histq-core/src/authors.rs), once; an email is matched here, as every avatar asks.
// The core's names of the agents are the members' names in lowercase (CodingAgents.RawValue).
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
    private static readonly string GitHub;

    private static readonly Dictionary<string, CodingAgent> Addresses, GitHubLogins;

    static CodingAgents()
    {
        var table = NativeCore.Call(CoreMessage.Request("authors.agents", new { }), reply => reply.Decode<Table>());
        GitHub = table.GithubSuffix;
        Addresses = Agents(table.Addresses);
        // Lowercased, as the email is.
        GitHubLogins = Agents(table.GithubLogins);

        static Dictionary<string, CodingAgent> Agents(Dictionary<string, string> names) => names.ToDictionary(
            entry => entry.Key,
            entry => Enum.Parse<CodingAgent>(entry.Value, ignoreCase: true),
            StringComparer.Ordinal);
    }

    private sealed record Table(
        Dictionary<string, string> Addresses, string GithubSuffix, Dictionary<string, string> GithubLogins);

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
