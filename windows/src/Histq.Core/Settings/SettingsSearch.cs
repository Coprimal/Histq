// Ported from SettingsSearch.swift at d4ecc67 (SettingsSearchItem: matches, matching, all): the rows Settings' search
// finds, and the query's match against them. Core knows the panes by their ids (the App's SettingsPanes.All ids) and the
// rows by the ids their pane tags them with for a reveal (ISettingsRevealPane.RevealRow); a row without one reveals its
// group. Windows: the rows of the panes that exist today, in each Windows page's order, with the Mac's titles and
// keywords (General's Avatars group stands where the Windows page has it; no GitHub CLI row: its import is not
// ported); later panes add theirs.
using System.Globalization;

namespace Histq.Core;

/// <summary>A Settings row (or, with no <see cref="Title"/>, a whole group) the search can find: its pane's id, the
/// group it is in, its title as the page shows it, words users may type instead, the id its pane tags it with (null:
/// none, the group or the pane is revealed) and the preference it sets, if any.</summary>
public sealed record SettingsSearchItem(
    string Pane, string? Group, string? Title, IReadOnlyList<string> Keywords, string? RowId = null, PrefKey? Key = null)
{
    private const CompareOptions Loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    /// <summary>"Terminal › Display › Font": the pane's title, then the group and the row when they have one.</summary>
    public string Path => string.Join(" › ", new[] { SettingsSearch.PaneTitle(Pane), Group, Title }.OfType<string>());

    /// <summary>True when <paramref name="term"/> (trimmed, not empty) is in the pane's title, the group, the title or a
    /// keyword, ignoring case and diacritics.</summary>
    public bool Matches(string term)
    {
        term = term.Trim();
        if (term.Length == 0)
            return false;
        CompareInfo compare = CultureInfo.InvariantCulture.CompareInfo;
        return new[] { SettingsSearch.PaneTitle(Pane), Group, Title }.OfType<string>().Concat(Keywords)
            .Any(text => compare.IndexOf(text, term, Loose) >= 0);
    }
}

public static class SettingsSearch
{
    /// <summary>The panes' ids and titles, in the sidebar's order (as the App's SettingsPanes.All, which Core cannot
    /// read).</summary>
    public static IReadOnlyList<(string Id, string Title)> Panes { get; } =
    [
        ("general", "General"), ("profiles", "Profiles"), ("ssh", "SSH"), ("integrations", "Integrations"),
        ("ai", "AI"), ("terminal", "Terminal"),
    ];

    /// <summary>The title of the pane <paramref name="id"/>; the id itself for a pane not in <see cref="Panes"/>.</summary>
    public static string PaneTitle(string id) =>
        Panes.FirstOrDefault(pane => string.Equals(pane.Id, id, StringComparison.Ordinal)).Title ?? id;

    /// <summary>The items of <paramref name="items"/> matching <paramref name="query"/> (one term), in their
    /// order.</summary>
    public static IReadOnlyList<SettingsSearchItem> Matching(string query, IReadOnlyList<SettingsSearchItem> items) =>
        items.Where(item => item.Matches(query)).ToList();

    /// <summary>The ids of the panes with a match for <paramref name="query"/>, in <see cref="Panes"/>' order: the
    /// sidebar's rows while the search has a query.</summary>
    public static IReadOnlyList<string> SectionsWithHits(string query, IReadOnlyList<SettingsSearchItem> items)
    {
        var hits = Matching(query, items).Select(item => item.Pane).ToHashSet(StringComparer.Ordinal);
        return Panes.Select(pane => pane.Id).Where(hits.Contains).ToList();
    }

    private static readonly string[] ProviderNames = [.. AIProviders.All.Select(provider => provider.DisplayName)];

    private static readonly string[] LanguageNames =
        [.. Enum.GetValues<AIResponseLanguage>().Select(language => language.DisplayName)];

    /// <summary>Every searchable row, in the order of the sidebar and of each page. A new row on a page gets its line
    /// here.</summary>
    public static IReadOnlyList<SettingsSearchItem> All { get; } =
    [
        // General
        new("general", "Pull and fetch", "Fetch automatically", ["auto fetch", "interval", "minutes", "remotes"],
            "fetch_automatically", PrefKey.AutoFetchMinutes),
        new("general", "Pull and fetch", "Prune on fetch", ["prune", "remote branches", "deleted branches"],
            "prune_on_fetch", PrefKey.PruneOnFetch),
        new("general", "Notifications", "Operation toasts", ["toast", "notification", "push", "pull", "fetch", "commit"],
            "operation_toasts", PrefKey.ToastLevel),
        new("general", "Merge tool", "External merge tool", ["mergetool", "merge.tool", "meld", "vscode", "kdiff3", "conflict"],
            "external_merge_tool", PrefKey.MergeTool),
        new("general", "Avatars", "Commit avatars",
            ["avatar", "picture", "photo", "generated", "real", "initials", "colored", "color"],
            "commit_avatars", PrefKey.AvatarMode),

        // Profiles
        new("profiles", "Profiles", null, ["profile", "add profile", "delete profile", "identity", "account"]),
        new("profiles", "Profile", "Name", ["profile name"]),
        new("profiles", "Profile", "Color", ["profile color", "tab color"]),
        new("profiles", "Profile", "Default profile", ["default", "new tab"]),
        new("profiles", "Commit identity", "Name", ["user.name", "author", "identity"]),
        new("profiles", "Commit identity", "Email", ["user.email", "author", "identity"]),
        new("profiles", "Commit identity", "Global git config", ["gitconfig", "global", "import", "user.name", "user.email"]),
        new("profiles", "Commit signing", "Sign with", ["signing", "sign", "gpg", "ssh", "gpg.format"]),
        new("profiles", "Commit signing", "GPG key", ["gpg", "signing key", "user.signingkey"]),
        new("profiles", "Commit signing", "SSH signing key", ["ssh", "signing key", ".pub", "user.signingkey"]),
        new("profiles", "Commit signing", "Sign commits by default", ["commit.gpgsign", "signed", "verified"]),

        // SSH
        new("ssh", "Key", "Use ssh-agent", ["agent", "~/.ssh/config", "ssh config"]),
        new("ssh", "Key", "Private key", ["key file", "identity file", "id_ed25519", "id_rsa"]),
        new("ssh", "Key", "Public key", [".pub", "copy public key"]),
        new("ssh", "New key", "Generate an ed25519 key", ["generate key", "new key", "ssh-keygen", "ed25519"]),
        new("ssh", "Passphrases", null, ["passphrase", "ssh-agent", "ssh-add", "BatchMode"]),

        // Integrations
        new("integrations", "Accounts", null,
        [
            "GitHub", "GitLab", "Bitbucket", "GitHub Enterprise", "account", "add account", "sign in", "log in",
            "connect", "disconnect", "token",
        ]),
        new("integrations", "Accounts", "Organization access", ["organization", "org", "grant", "SSO"]),
        new("integrations", "Accounts", "Method", ["sign in with GitHub", "personal access token"]),
        new("integrations", "Accounts", "Host",
            ["GitHub Enterprise", "GitLab Self-Managed", "github.com", "gitlab.com", "server"]),
        new("integrations", "Accounts", "Personal access token",
            ["PAT", "token", "classic", "fine-grained", "scope", "API token"]),
        new("integrations", "Accounts", "Sign in with GitHub", ["device code", "browser", "OAuth"]),

        // AI
        new("ai", "Provider", "Active provider", ["provider", .. ProviderNames], "active_provider", PrefKey.AiProvider),
        new("ai", null, "Base URL", ["endpoint", "server", "custom", .. ProviderNames], "base_url", PrefKey.AiCustomBaseURL),
        new("ai", null, "API key", ["key", "token", "Credential Manager", .. ProviderNames], "api_key"),
        new("ai", null, "Model", ["load models", "LLM", .. ProviderNames], "model", PrefKey.AiModels),
        new("ai", null, "Test connection", ["test", "check"]),
        new("ai", null, "Show AI features", ["hide AI", "AI buttons"], "show_ai_features", PrefKey.AiShowFeatures),
        new("ai", "Language", "Explanations", ["language", "output language", "explain", .. LanguageNames],
            "explanations_language", PrefKey.AiResponseLanguage),
        new("ai", "Language", "Commit messages", ["language", "output language", "generate message", .. LanguageNames],
            "commit_messages_language", PrefKey.AiCommitLanguage),
        new("ai", "Commit messages", "Summary only", ["summary", "subject", "description", "generate message"],
            "summary_only", PrefKey.AiCommitSummaryOnly),
        new("ai", "Explanations", "Custom instructions", ["prompt", "explain", "instructions"],
            "explanations_instructions", PrefKey.AiExplainInstructions),
        new("ai", "Chat", "Let the chat read the repository",
            ["chat", "git tools", "tools", "aiignore", "log", "blame", "grep", "read files"],
            "read_repository", PrefKey.AiChatReadsRepository),
        new("ai", "Chat", "Catch Up warning above", ["catch up", "tokens", "threshold", "limit", "warning"],
            "catch_up_warning", PrefKey.AiCatchUpWarnTokens),
        new("ai", "Conflict resolution", "Custom instructions",
            ["prompt", "suggest resolution", "conflict", "merge", "instructions"],
            "conflict_resolution_instructions", PrefKey.AiConflictInstructions),
        new("ai", "Pull requests", "Custom instructions", ["prompt", "pull request", "PR description", "instructions"],
            "pull_requests_instructions", PrefKey.AiPullRequestInstructions),

        // Terminal
        new("terminal", "Display", "Font", ["monospaced", "typeface", "font family"], "terminal_font",
            PrefKey.TerminalFontName),
        new("terminal", "Display", "Font size", ["size", "bigger", "smaller"], "terminal_font_size",
            PrefKey.TerminalFontSize),
        new("terminal", "Display", "Cursor", ["block", "underline", "bar", "caret"], "terminal_cursor",
            PrefKey.TerminalCursor),
        new("terminal", "Display", "Scrollback", ["lines", "history", "buffer"], "terminal_scrollback",
            PrefKey.TerminalScrollback),
        new("terminal", "Display", "Bold text", ["bold", "weight"], "terminal_bold_text", PrefKey.TerminalBoldText),
        new("terminal", "Shell", "Shell", ["PowerShell", "zsh", "bash", "fish", "login shell", "custom shell", "path"],
            "terminal_shell", PrefKey.TerminalShell),
        new("terminal", "New tabs", "Open terminal with each new tab", ["drawer", "shell", "new tab"],
            "open_terminal_with_each_new_tab", PrefKey.TerminalOpenWithNewTab),
    ];
}
