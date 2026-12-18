using System.Text.Json;
using Histq.Core.Updates;

namespace Histq.Core.Tests;

// Contract: the Windows update check reads only the published releases of the shared repository that carry this
// channel's Velopack feed (never an arm64 feed on x64), never a -dev tag or a macOS-only release.
public sealed class ReleaseSelectorTests
{
    private const string Releases = """
        [
          { "tag_name": "v0.9.0", "name": "next", "draft": true, "prerelease": false,
            "published_at": null, "assets": [ { "name": "releases.win-x64.json" } ] },
          { "tag_name": "v0.8.6-dev", "draft": false, "prerelease": false,
            "published_at": "2026-12-30T10:00:00Z", "assets": [ { "name": "releases.win-x64.json" } ] },
          { "tag_name": "v0.8.6", "name": "Histq 0.8.6", "draft": false, "prerelease": false,
            "published_at": "2026-12-29T10:00:00Z",
            "assets": [ { "name": "Histq-0.8.6.zip" },
                        { "name": "releases.win-x64.json",
                          "browser_download_url": "https://github.com/Coprimal/Histq/releases/download/v0.8.6/releases.win-x64.json" },
                        { "name": "releases.win-arm64.json" } ] },
          { "tag_name": "v0.8.7", "draft": false, "prerelease": false,
            "published_at": "2026-12-31T10:00:00Z", "assets": [ { "name": "releases.win-arm64.json" } ] },
          { "tag_name": "v0.8.6-beta", "draft": false, "prerelease": true,
            "published_at": "2026-12-20T10:00:00Z", "assets": [ { "name": "releases.win-x64.json" } ] },
          { "tag_name": "v0.8.5", "name": "Histq 0.8.5", "draft": false, "prerelease": false,
            "published_at": "2026-12-15T20:54:37Z",
            "assets": [ { "name": "Histq-0.8.5.zip" }, { "name": "Histq-0.8.5.dmg" } ] }
        ]
        """;

    [Fact]
    public void OnlyPublishedReleasesWithThisChannelsFeedAreReadNeverAQaBuild()
    {
        var selected = ReleaseSelector.WindowsReleases(ReleaseSelector.Parse(Releases), "win-x64", includePrereleases: false);

        Assert.Equal(["v0.8.6"], selected.Select(r => r.TagName));
        Assert.Equal("releases.win-x64.json", selected[0].Assets![1].Name);
    }

    [Fact]
    public void AnArm64FeedIsNeverPickedOnX64AndTheReverse()
    {
        var releases = ReleaseSelector.Parse(Releases);

        Assert.Equal(["v0.8.7", "v0.8.6"], ReleaseSelector.WindowsReleases(releases, "win-arm64", false).Select(r => r.TagName));
        Assert.DoesNotContain("v0.8.7", ReleaseSelector.WindowsReleases(releases, "win-x64", false).Select(r => r.TagName));
    }

    [Fact]
    public void PrereleasesAreReadOnlyWhenAsked()
    {
        var selected = ReleaseSelector.WindowsReleases(ReleaseSelector.Parse(Releases), "win-x64", includePrereleases: true);

        Assert.Equal(["v0.8.6", "v0.8.6-beta"], selected.Select(r => r.TagName));
    }

    [Fact]
    public void AnUnreadableResponseFailsTheCheck() =>
        Assert.ThrowsAny<JsonException>(() => ReleaseSelector.Parse("<html>sign in to the network</html>"));

    [Theory]
    [InlineData("v1.0.0-dev", false)]
    [InlineData("v1.0.0-DEV", false)]
    [InlineData("v1.0.0-dev.3", false)]
    [InlineData("v1.0.0-dev2", false)]
    [InlineData("v1.0.0-dev+7", false)]
    [InlineData("v1.0.0-devices", true)]
    public void OnlyADevSuffixMarksAQaTag(string tag, bool kept)
    {
        string json = $$"""[{ "tag_name": "{{tag}}", "draft": false, "prerelease": false, "assets": [ { "name": "releases.win-x64.json" } ] }]""";

        Assert.Equal(kept, ReleaseSelector.WindowsReleases(ReleaseSelector.Parse(json), "win-x64", false).Count == 1);
    }

    [Fact]
    public void ANullElementOfTheArrayIsDropped() =>
        Assert.Equal(["v1"], ReleaseSelector.Parse("""[null, { "tag_name": "v1" }, null]""").Select(r => r.TagName));

    [Theory]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("  0.8.6-dev+7 ", "0.8.6-dev+7")]
    [InlineData("1.0<script>x</script>", "1.0scriptxscript")]
    [InlineData("1.0\r\nC:\\Users\\a", "1.0CUsersa")]
    [InlineData("", null)]
    [InlineData("<>/\\", null)]
    public void AHostileVersionIsCutToTheSafeSet(string raw, string? expected) =>
        Assert.Equal(expected, ReleaseSelector.SanitizedVersion(raw));

    [Fact]
    public void AVersionIsAtMost32Characters() =>
        Assert.Equal(new string('1', 32), ReleaseSelector.SanitizedVersion(new string('1', 80)));
}
