// Ported from AISettingsToolsTests.swift at ee39bcc. Security tests for the chat's settings tools, on a small fixture
// catalog: only a catalog id with a value its row allows ever becomes a Propose. A valid choice proposes; an unknown
// id, an unknown argument name and an out-of-list value are refused with a fixed sentence that never echoes the input;
// a locked row with a valid-looking value decodes to Locked; and ListOutput never lists a locked row's value.
namespace Histq.Core.Tests;

public sealed class AISettingsToolsTests
{
    private static readonly AISettingDescriptor RowHeight = new(
        "row_height", "Row Height", "Appearance › Commit list › Row Height",
        new AISettingDescriptor.SettingKind.Choice(
        [
            new AISettingOption("compact", "Compact"),
            new AISettingOption("regular", "Regular"),
            new AISettingOption("comfortable", "Comfortable"),
        ]));

    private static readonly AISettingDescriptor ReadRepository = AISettingDescriptor.LockedRow(
        "read_repository", "Chat reads the repository", "AI › Chat › Read the repository");

    private static readonly IReadOnlyList<AISettingDescriptor> Rows =
    [
        new("show_avatars", "Show avatars", "Appearance › Commit list › Show avatars",
            new AISettingDescriptor.SettingKind.Toggle()),
        RowHeight,
        new("default_tab_emoji", "Default tab emoji", "Appearance › Tabs › Default emoji",
            new AISettingDescriptor.SettingKind.Text(8)),
        ReadRepository,
    ];

    private static (AIToolCall Call, AISettingsTools.Request? Request, AISettingsTools.Refusal? Refusal) Propose(
        string json)
    {
        var call = new AIToolCall("s1", "propose_setting_change", json);
        var (request, refusal) = AISettingsTools.Decode(call, Rows);
        return (call, request, refusal);
    }

    [Fact]
    public void ValidChoiceProposes()
    {
        var (_, request, refusal) = Propose("{\"setting\":\"row_height\",\"value\":\"compact\"}");
        Assert.Null(refusal);
        Assert.Equal(new AISettingsTools.Request.Propose(RowHeight, "compact"), request);
    }

    [Theory]
    [InlineData("{\"setting\":\"okapi_wombat\",\"value\":\"on\"}", AISettingsTools.Refusal.UnknownSetting, "okapi_wombat")]
    [InlineData("{\"setting\":\"row_height\",\"value\":\"compact\",\"quokka_key\":\"x\"}",
        AISettingsTools.Refusal.UnknownArgument, "quokka_key")]
    [InlineData("{\"setting\":\"row_height\",\"value\":\"narwhal-tiny\"}", AISettingsTools.Refusal.InvalidValue,
        "narwhal-tiny")]
    public void RefusalsNeverEchoInput(string json, AISettingsTools.Refusal expected, string marker)
    {
        var (call, request, refusal) = Propose(json);
        Assert.Null(request);
        Assert.Equal(expected, refusal);
        var answer = refusal!.Value.ResultFor(call);
        Assert.True(answer.IsError);
        Assert.Equal(call.Id, answer.Id);
        Assert.DoesNotContain(marker, answer.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("row_height", answer.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void LockedRowNeverProposes()
    {
        var (_, request, refusal) = Propose("{\"setting\":\"read_repository\",\"value\":\"on\"}");
        Assert.Null(refusal);
        Assert.Equal(new AISettingsTools.Request.Locked(ReadRepository), request);
    }

    [Fact]
    public void ListOutputHidesLockedValue()
    {
        var output = AISettingsTools.ListOutput(Rows, new Dictionary<string, string>
        {
            ["read_repository"] = "pangolin-secret-value", ["row_height"] = "regular",
        });
        Assert.DoesNotContain("pangolin-secret-value", output, StringComparison.Ordinal);
        // The locked row is still listed, by its location.
        Assert.Contains("read_repository", output, StringComparison.Ordinal);
        // A changeable row lists its value.
        Assert.Contains("current: \"regular\"", output, StringComparison.Ordinal);
    }
}
