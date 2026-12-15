// The sidebar's ref tree: `backup/one` and `backup/two` share a `backup` folder row, nested folders go one step
// deeper each, and a collapsed folder lists none of its rows. Key feature tests, ported from RefTreeTests.swift at
// fa39b0c. Security test: a crafted ref name with thousands of components, or a huge ref list, builds its rows
// without recursion, with at most RefTree.MaxDepth folder levels.
namespace Histq.Core.Tests;

public sealed class RefTreeTests
{
    private static string[] Lines(string[] names, params string[] collapsed) =>
        RefTree.Rows(names, n => n, collapsed.Contains).Select(row =>
        {
            var indent = new string(' ', row.Depth * 2);
            return row switch
            {
                RefTreeRow<string>.Folder => $"{indent}[{row.Name}]",
                RefTreeRow<string>.Leaf leaf => $"{indent}{row.Name} = {leaf.Ref}",
                _ => throw new InvalidOperationException(),
            };
        }).ToArray();

    // Names sharing a prefix go under one folder where the first of them is, even when not adjacent.
    [Fact]
    public void GroupsByPrefix()
    {
        Assert.Equal(
            [
                "[backup]",
                "  one = backup/one",
                "  two = backup/two",
                "main = main",
                "[feature]",
                "  [ui]",
                "    x = feature/ui/x",
                "  y = feature/y",
            ],
            Lines(["backup/one", "main", "backup/two", "feature/ui/x", "feature/y"]));
    }

    // A collapsed folder keeps its row and hides its rows, nested folders included.
    [Fact]
    public void CollapsedFolder()
    {
        Assert.Equal(["[feature]", "main = main"], Lines(["feature/ui/x", "feature/y", "main"], "feature"));
        // The collapsed folder still counts every ref under it, its nested folder's included.
        var folder = Assert.IsType<RefTreeRow<string>.Folder>(
            RefTree.Rows(["feature/ui/x", "feature/y", "main"], n => n, path => path == "feature")[0]);
        Assert.Equal(2, folder.Count);
        Assert.Equal(["[feature]", "  [ui]", "  y = feature/y"], Lines(["feature/ui/x", "feature/y"], "feature/ui"));
    }

    // Row ids are unique: a folder's path ends with a slash.
    [Fact]
    public void UniqueIds()
    {
        var ids = RefTree.Rows(["a/b", "a/c/d"], n => n).Select(r => r.Id);
        Assert.Equal(["a/", "a/b", "a/c/", "a/c/d"], ids);
    }

    // A name of no components is one leaf at the top, named in full.
    [Theory]
    [InlineData("")]
    [InlineData("/")]
    public void NameWithoutComponents(string name)
    {
        var leaf = Assert.IsType<RefTreeRow<string>.Leaf>(Assert.Single(RefTree.Rows([name], n => n)));
        Assert.Equal(0, leaf.Depth);
        Assert.Equal(name, leaf.Name);
        Assert.Equal(name, leaf.Id);
    }

    // A ref of 10,000 components nests in RefTree.MaxDepth folders at most (its rest is its row's name), and 50,000
    // refs side by side list as 50,000 rows.
    [Fact]
    public void HostileNamesStayBounded()
    {
        string deep = string.Join('/', Enumerable.Repeat("a", 10_000));
        IReadOnlyList<RefTreeRow<string>> rows = RefTree.Rows([deep], n => n);
        Assert.Equal(RefTree.MaxDepth + 1, rows.Count);
        Assert.All(rows, row => Assert.InRange(row.Depth, 0, RefTree.MaxDepth));
        var leaf = Assert.IsType<RefTreeRow<string>.Leaf>(rows[^1]);
        Assert.Equal(deep, leaf.Id);
        Assert.Equal(10_000 - RefTree.MaxDepth, leaf.Name.Split('/').Length);
        Assert.Equal(1, Assert.IsType<RefTreeRow<string>.Folder>(rows[0]).Count);

        string[] flat = [.. Enumerable.Range(0, 50_000).Select(i => $"b{i}")];
        Assert.Equal(50_000, RefTree.Rows(flat, n => n).Count);
    }
}
