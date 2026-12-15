// The Tags tab's remote status: a tag is synced where a listed remote has it at its peeled commit (not the annotated
// tag's own object), local only when every remote is listed and none has it, a mismatch where a remote has it at
// another object, and unknown when no listing can tell; tags only a remote has are listed apart. Ported from
// TagRemoteStatusTests.swift at 24127bc.
namespace Histq.Core.Tests;

public sealed class TagRemoteStatusTests
{
    private static TagRef Tag(string name, string @object) => new(name, $"refs/tags/{name}", @object, false, @object);

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Listed(
        params (string Remote, (string Tag, string Object)[] Tags)[] remotes) =>
        remotes.ToDictionary(
            remote => remote.Remote,
            remote => (IReadOnlyDictionary<string, string>)remote.Tags.ToDictionary(tag => tag.Tag, tag => tag.Object),
            StringComparer.Ordinal);

    // Synced, local only, mismatch, remote only and unknown, from the remotes' listings.
    [Fact]
    public void Classifies()
    {
        var annotated = new TagRef("v1.0", "refs/tags/v1.0", "tagobj", true, "c1");
        TagRef[] local = [annotated, Tag("wip", "c2"), Tag("v2.0", "c3")];
        var listed = Listed(
            ("origin", [("v1.0", "c1"), ("v2.0", "c9"), ("v3.0", "c4")]),
            ("upstream", [("v1.0", "c1"), ("v3.0", "c4")]));

        var both = TagRemoteStatus.Classify(local, ["upstream", "origin"], listed);
        var none = TagRemoteStatus.Classify(local, ["origin"], Listed());
        var partial = TagRemoteStatus.Classify(local, ["origin", "upstream"], Listed(("origin", [("v1.0", "c1")])));

        Assert.Equal(3, both.Local.Count);
        Assert.Equal(new TagRemoteStatus.Synced(["origin", "upstream"]), both.Local["v1.0"]);
        Assert.Equal(new TagRemoteStatus.LocalOnly(["origin", "upstream"]), both.Local["wip"]);
        Assert.Equal(
            new TagRemoteStatus.Mismatch([new TagRemoteStatus.MismatchEntry("origin", "c9", "c3")]), both.Local["v2.0"]);
        Assert.Equal(
            ["v3.0 [origin, upstream]"], both.RemoteOnly.Select(tag => $"{tag.Name} [{string.Join(", ", tag.Remotes)}]"));
        Assert.True(none.Local.Values.All(status => status == new TagRemoteStatus.Unknown()) && none.Local.Count == 3);
        Assert.Empty(none.RemoteOnly);
        Assert.Equal(new TagRemoteStatus.Unknown(), partial.Local["wip"]);
    }
}
