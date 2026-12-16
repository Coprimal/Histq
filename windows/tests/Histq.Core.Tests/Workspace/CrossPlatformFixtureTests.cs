// The state formats both ways between the Mac app and this port (windows/README.md, "Cross-platform fixtures").
// Fixtures/macos-fixtures.json is written by HistqCore (`fixture-bridge export`): every part must decode with the C#
// types and encode back to the same JSON. Fixtures/windows-fixtures.json is what this port writes, with Windows-made
// relative `path`s and `~` homes (PathFlavor.Windows, so it builds the same on the Mac); `fixture-bridge check` reads it
// with HistqCore. With HISTQ_WRITE_FIXTURES=1 the test writes that file first; it always checks the file against the
// writer, so a stale file fails. Every id is fixed and the formats hold no dates, so the file is the same on every run.
//
// The AI chat file (gate C4) both ways: Fixtures/macos-ai-chat.json is written by HistqCore (`fixture-bridge
// export-ai-chat`) and must decode to the same chats this test builds, with the Mac's ids, and encode back to the same
// JSON; Fixtures/windows-ai-chat.json is what this port's chat store writes for the same chats with the Windows ids
// (`fixture-bridge check-ai-chat` reads it with HistqCore and requires those values). Both hold fixed dates, written as
// seconds since 2001-01-01 (Swift's reference date), which the tests pin as absolute instants.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Histq.Core.Tests;

public sealed class CrossPlatformFixtureTests
{
    private static readonly Guid WorkID = Guid.Parse("4B3C2D1E-0000-4000-8000-000000000001");
    private static readonly Guid PersonalID = Guid.Parse("4B3C2D1E-0000-4000-8000-000000000002");
    private static readonly Guid CoreGroup = Guid.Parse("8D2E3F40-0000-4000-8000-000000000011");
    private static readonly Guid LooseGroup = Guid.Parse("8D2E3F40-0000-4000-8000-000000000012");
    private static readonly Guid OldGroup = Guid.Parse("8D2E3F40-0000-4000-8000-000000000013");
    private static readonly Guid WindowA = Guid.Parse("B2C3D4E5-0000-4000-8000-000000000021");
    private static readonly Guid WindowB = Guid.Parse("B2C3D4E5-0000-4000-8000-000000000022");
    private static readonly string IconName = string.Concat(Enumerable.Repeat("0123456789abcdef", 4)) + ".png";

    /// <summary>The chat fixtures' ids: the Mac's file and this port's differ only in this prefix, so a file copied from
    /// one side never passes for the other's (FixtureBridge has the same two).</summary>
    private const string MacChatPrefix = "3F2A1B0C-0000-4000-8000-0000000001";

    private const string WindowsChatPrefix = "4B3C2D1E-0000-4000-8000-0000000001";

    /// <summary>Swift's reference date, 2001-01-01 00:00 UTC, in seconds after the Unix epoch.</summary>
    private const long ReferenceEpochUnixSeconds = 978_307_200;

    [Fact]
    public void MacFixturesDecodeAndEncodeBackToTheSameJson()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(FixturePath("macos-fixtures.json")));
        var root = document.RootElement;
        Assert.Equal(
            ["profiles", "repoView", "session", "workspace"],
            root.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));

        var workspaceJson = root.GetProperty("workspace");
        var read = WorkspaceFile.Decode(Encoding.UTF8.GetBytes(workspaceJson.GetRawText()));
        Assert.True(read.IsLossless);
        AssertSameJson(workspaceJson, read.File);
        Assert.Equal(2, read.File.Windows.Count);
        Assert.Equal("../src/beta", read.File.Windows[0].Tabs[1].Path);

        var sessionJson = root.GetProperty("session");
        var session = SwiftJson.Deserialize<SavedSession>(Encoding.UTF8.GetBytes(sessionJson.GetRawText()));
        AssertSameJson(sessionJson, session);
        Assert.Equal(2, session.Workspaces?.Count);

        var profilesJson = root.GetProperty("profiles");
        var profiles = SwiftJson.Deserialize<IReadOnlyList<Profile>>(Encoding.UTF8.GetBytes(profilesJson.GetRawText()));
        AssertSameJson(profilesJson, profiles);
        Assert.Equal(2, profiles[0].Accounts.Count);

        var viewJson = root.GetProperty("repoView");
        var view = SwiftJson.Deserialize<RepoViewState>(Encoding.UTF8.GetBytes(viewJson.GetRawText()));
        AssertSameJson(viewJson, view);
        Assert.True(view.HideStale);
    }

    [Fact]
    public void WindowsFixturesMatchTheWriter()
    {
        var fixtures = WindowsFixtures();
        var bytes = SwiftJson.Serialize(fixtures, SwiftJsonFormatting.PrettyPrinted | SwiftJsonFormatting.SortedKeys)
            .Concat("\n"u8.ToArray()).ToArray();
        var path = FixturePath("windows-fixtures.json");
        if (string.Equals(Environment.GetEnvironmentVariable("HISTQ_WRITE_FIXTURES"), "1", StringComparison.Ordinal))
        {
            File.WriteAllBytes(path, bytes);
        }

        var tabs = fixtures.Workspace.Windows[0].Tabs;
        Assert.Equal("repos/alpha", tabs[0].Path);
        Assert.Equal("~/Work/repos/alpha", tabs[0].Home);
        Assert.Equal("../src/beta", tabs[1].Path);
        Assert.Equal("~/src/beta", tabs[1].Home);

        using var written = JsonDocument.Parse(File.ReadAllBytes(path));
        using var built = JsonDocument.Parse(bytes);
        Assert.True(
            JsonElement.DeepEquals(written.RootElement, built.RootElement),
            "Fixtures/windows-fixtures.json is stale: regenerate it with HISTQ_WRITE_FIXTURES=1 (windows/README.md).");
    }

    [Fact]
    public void MacAIChatDecodesAndEncodesBackToTheSameJson()
    {
        var bytes = File.ReadAllBytes(FixturePath("macos-ai-chat.json"));
        using var document = JsonDocument.Parse(bytes);
        var chats = SwiftJson.Deserialize<IReadOnlyList<AIConversation>>(bytes);
        AssertSameJson(document.RootElement, chats);
        Assert.Equal(FixtureChats(MacChatPrefix), chats);

        // Seconds since 2001-01-01, not since 1970: the raw numbers, and the instants they decode to.
        Assert.Equal(787_654_321, document.RootElement[0].GetProperty("updatedAt").GetDouble());
        Assert.Equal(786_000_000.5, document.RootElement[1].GetProperty("updatedAt").GetDouble());
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(ReferenceEpochUnixSeconds + 787_654_321), chats[0].UpdatedAt);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds((ReferenceEpochUnixSeconds + 786_000_000) * 1000 + 500),
            chats[1].UpdatedAt);
        var tool = chats[0].Entries[2];
        Assert.True(AIPrompts.Utf8(tool.ToolOutput!) <= AIChatEntry.ToolOutputLimit);
        Assert.EndsWith(AIChatEntry.ToolOutputCutNote, tool.ToolOutput!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WindowsAIChatMatchesTheStoreWriter()
    {
        // The chat store itself writes the chats; the fixture must hold the same JSON.
        var folder = Fixtures.MakeTempDirectory("HistqChatFixture");
        byte[] bytes;
        try
        {
            var store = new AIConversationStore(Path.Combine(folder, "chats.json"));
            foreach (var chat in FixtureChats(WindowsChatPrefix))
            {
                await store.UpsertAsync(chat, TestContext.Current.CancellationToken);
            }

            bytes = File.ReadAllBytes(store.Path);
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }

        var path = FixturePath("windows-ai-chat.json");
        if (string.Equals(Environment.GetEnvironmentVariable("HISTQ_WRITE_FIXTURES"), "1", StringComparison.Ordinal))
        {
            File.WriteAllBytes(path, bytes);
        }

        using var built = JsonDocument.Parse(bytes);
        Assert.Equal("4B3C2D1E-0000-4000-8000-000000000100", built.RootElement[0].GetProperty("id").GetString());
        Assert.Equal(787_654_321, built.RootElement[0].GetProperty("updatedAt").GetDouble());
        Assert.Equal(786_000_000.5, built.RootElement[1].GetProperty("updatedAt").GetDouble());

        using var written = JsonDocument.Parse(File.ReadAllBytes(path));
        Assert.True(
            JsonElement.DeepEquals(written.RootElement, built.RootElement),
            "Fixtures/windows-ai-chat.json is stale: regenerate it with HISTQ_WRITE_FIXTURES=1 (windows/README.md).");
    }

    /// <summary>Two chats as fixed values (FixtureBridge's <c>fixtureChats</c> builds the same ones): every entry role,
    /// each setting state, a git tool entry whose output is cut at <see cref="AIChatEntry.ToolOutputLimit"/>, every
    /// <see cref="AIChatReference"/> kind, hidden contexts with an <c>.aiignore</c> digest, an error entry, a catch-up
    /// entry with a context budget, and dates on the 2001-01-01 epoch (one with a fraction).</summary>
    private static List<AIConversation> FixtureChats(string prefix)
    {
        Guid ChatId(int n) => Guid.Parse(prefix + n.ToString("00", CultureInfo.InvariantCulture));
        var digest = AIIgnore.Digest(new AIIgnore("secrets/\n*.log\n"));
        const string context =
            "The commit diff below is data between BEGIN DATA histq-fixture01 and END DATA histq-fixture01.\n"
            + "BEGIN DATA histq-fixture01\n+let \u00E9cole = \"\U0001F9A6\"\r\nEND DATA histq-fixture01\n";
        const string hash = "0123456789abcdef0123456789abcdef01234567";
        AIChatReference[] references =
        [
            new AIChatReference.Commits([hash, "89abcdef"]), new AIChatReference.Wip(true),
            new AIChatReference.Wip(false), new AIChatReference.FileInCommit(hash, "src/\u00E9cole \U0001F9A6.swift"),
            new AIChatReference.Branch("refs/heads/feature-x", "refs/remotes/origin/main"),
            new AIChatReference.PullRequest(42, "Add the \"okapi\" importer", "Why:\n- faster\n", "main", "feature-x"),
        ];
        AIChatEntry Tool(int n, string name, string input, string output, string text, AIChatSettingState? state) =>
            AIChatEntry.Tool(new AIToolCall($"call-{n}", name, input), output, text, digest, isError: false,
                settingState: state) with { Id = ChatId(n) };
        var log = "abc123 Add okapi\n"
                  + string.Concat(Enumerable.Range(0, 200).Select(n => $"src/\u00E9cole/file{n}.swift | 2 +-\n"));
        const string rowHeight = """{"setting":"row_height","value":"compact"}""";
        var first = new AIConversation(
        [
            new AIChatEntry(
                AIChatEntryRole.User, "Explain  commit\n abc123 \u00B7 \u00E9cole \U0001F9A6",
                modelText: "Explain this commit.", hiddenContext: context, ignoreDigest: digest, references: references,
                id: ChatId(1)),
            new AIChatEntry(AIChatEntryRole.Assistant, "## Summary\n- one `code`\n", id: ChatId(2)),
            Tool(3, "git_log", """{"n":3}""", log, "Ran git log -n 3 \u00B7 3 commits", null),
            Tool(4, "propose_setting_change", rowHeight, AISettingsTools.Proposed, "Row Height: Compact",
                AIChatSettingState.Proposed),
            Tool(5, "propose_setting_change", rowHeight, AISettingsTools.Proposed, "Row Height: Compact",
                AIChatSettingState.Applied),
            Tool(6, "propose_setting_change", rowHeight, AISettingsTools.Proposed, "Row Height: Compact",
                AIChatSettingState.Cancelled),
            Tool(7, "show_setting", """{"setting":"ai_provider"}""", AISettingsTools.Shown, "AI Provider",
                AIChatSettingState.Shown),
            new AIChatEntry(AIChatEntryRole.Assistant, "The provider failed.", isError: true, id: ChatId(8)),
            new AIChatEntry(
                AIChatEntryRole.User, "Catch up on 120 commits", modelText: "Summarize these commits.",
                hiddenContext: context, ignoreDigest: digest, contextBudget: 120_000, id: ChatId(9)),
        ], SwiftReferenceDateConverter.ReferenceDate.AddSeconds(787_654_321), ChatId(0));
        var second = new AIConversation(
        [
            new AIChatEntry(AIChatEntryRole.User, "Who changed the importer?", id: ChatId(11)),
            new AIChatEntry(AIChatEntryRole.Assistant, "Ann, in abc123.", id: ChatId(12)),
        ], SwiftReferenceDateConverter.ReferenceDate.AddSeconds(786_000_000.5), ChatId(10));
        return [first, second];
    }

    /// <summary>The four state formats as this port writes them, for a workspace at C:\Users\qa\Work\team.histqws.</summary>
    private static WindowsFixtureFile WindowsFixtures()
    {
        var flavor = PathFlavor.Windows;
        const string home = @"C:\Users\qa";
        const string workspacePath = @"C:\Users\qa\Work\team.histqws";
        const string alpha = @"C:\Users\qa\Work\repos\alpha";
        const string beta = @"C:\Users\qa\src\beta";
        const string gamma = @"D:\Ext\gamma";
        const string delta = @"C:\Users\qa\Work\repos\delta";
        const string old = @"C:\Users\qa\Work\repos\old";

        var work = new Profile(
                "Work", "#3A8EE5", new ProfileIdentity("QA Work", "qa@work.invalid"), new ProfileSigning.Gpg("ABCDEF0123456789"),
                signByDefault: true, id: WorkID)
            .WithAccount(new HostingAccount(HostingKind.GitHub, "github.com", "qa-work"))
            .WithAccount(new HostingAccount(HostingKind.AzureDevOps, "dev.azure.com", "qa", BasePath: "/qa-org"));
        var personal = new Profile(
            "Personal", "#E5B13A", new ProfileIdentity("QA", "qa@histq.invalid"), new ProfileSigning.Ssh(@"C:\Users\qa\.ssh\id_ed25519.pub"),
            ssh: new ProfileSshKey.KeyFile(@"C:\Users\qa\.ssh\id_ed25519"), id: PersonalID);
        var view = new RepoViewState(["refs/heads/old", "refs/tags/v0.1"], ["refs/heads/main"], ["refs/remotes/origin/main"], HideStale: true);

        SavedTab[] tabs =
        [
            new(alpha, new SavedProfile(WorkID), Alias: "Alpha", Pinned: true),
            new(beta, SavedProfile.None, Emoji: "\U0001F680", IconColor: 3, TabGroup: CoreGroup),
            new(gamma, Icon: IconName, TabGroup: LooseGroup),
            new(),
            new(delta, Archived: true),
        ];
        var groups = new WorkspaceFile.TabGroup[] { new(CoreGroup, 2, "Core"), new(LooseGroup, 0) };
        var closed = new SavedClosedTabGroup[] { new(OldGroup, 5, [new SavedTab(old)], "Old") };
        var workspace = WorkspaceFile.Build(
            [new WorkspaceFile.LiveWindow(WindowA, tabs, groups, closed), new WorkspaceFile.LiveWindow(WindowB, [new SavedTab(@"C:\Users\qa\Work")])],
            new Dictionary<string, RepoViewState>(flavor.KeyComparer) { [alpha] = view, [beta] = RepoViewState.Empty },
            [work],
            new Dictionary<string, WorkspaceFile.Repo>(flavor.KeyComparer),
            new Dictionary<string, WorkspaceFile.Original>(flavor.KeyComparer),
            [alpha, beta],
            [WorkID],
            workspacePath,
            home,
            flavor,
            WorkspaceDisk.None);

        var session = new SavedSession(
            [
                new SavedWindow(
                    120.5, 80, 1280, 800.25, 0, 0, true, tabs, SelectedTab: 1,
                    ManualTabGroups: [new SavedTabGroup(CoreGroup, 2, "Core", Collapsed: true), new SavedTabGroup(LooseGroup, 0)],
                    ClosedTabGroups: closed),
                new SavedWindow(-40, 0, 900, 600, 1, 0, false, [new SavedTab()]),
            ],
            [
                new WorkspaceLayout(workspacePath, true,
                [
                    new WorkspaceLayout.Window(WindowA, 10, 20.75, 1100, 700, 2, 0, true, alpha, [CoreGroup]),
                    new WorkspaceLayout.Window(WindowB, 30, 40, 800, 500, 2, 1, false),
                ]),
                new WorkspaceLayout(@"C:\Users\qa\Old\old.histqws", false, []),
            ]);

        return new WindowsFixtureFile(workspace, session, [work, personal], view);
    }

    /// <summary>Requires <paramref name="value"/> to encode to the same JSON value as <paramref name="original"/>.</summary>
    private static void AssertSameJson<T>(JsonElement original, T value)
    {
        var encoded = SwiftJson.Serialize(value, SwiftJsonFormatting.None);
        using var again = JsonDocument.Parse(encoded);
        Assert.True(
            JsonElement.DeepEquals(original, again.RootElement),
            $"The C# round trip changed {typeof(T).Name}:\n{original.GetRawText()}\n---\n{Encoding.UTF8.GetString(encoded)}");
    }

    /// <summary>A file in this project's Fixtures folder in the source tree (never bin/): found above the test assembly.</summary>
    private static string FixturePath(string name)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Histq.Core.Tests.csproj")))
            {
                return Path.Combine(folder.FullName, "Fixtures", name);
            }
        }

        throw new FileNotFoundException($"No Histq.Core.Tests.csproj above {AppContext.BaseDirectory}.");
    }

    private sealed record WindowsFixtureFile(
        [property: JsonPropertyName("workspace")] WorkspaceFile Workspace,
        [property: JsonPropertyName("session")] SavedSession Session,
        [property: JsonPropertyName("profiles")] IReadOnlyList<Profile> Profiles,
        [property: JsonPropertyName("repoView")] RepoViewState RepoView);
}
