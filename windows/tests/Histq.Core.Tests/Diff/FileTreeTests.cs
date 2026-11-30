// Key feature and security tests for a commit's files card: git's raw file list (a rename's two paths, a submodule's
// gitlink) reads as the changed files, a file whose path was cut at the field limit or past the path budget is
// counted, never listed; the tree view lists each folder once (a chain of single-child folders joined), folders before
// files, names sorted as Finder sorts them; and a hostile path 10,000 folders deep builds without recursion, nested no deeper than the limit.
// Ported from FileListView.swift's FileTree and RepoSession.swift's parseRaw at fa39b0c (the bounds are new).
using System.Diagnostics;

namespace Histq.Core.Tests;

public sealed class FileTreeTests
{
    // A modified file, a rename (old path, then new path), a submodule pointer and a file whose path was cut, field by
    // field as `--raw -z` prints them.
    [Fact]
    public void RawListReadsRenamesAndSubmodules()
    {
        const string Zero = "0000000000000000000000000000000000000000";
        var list = new RawFileList();
        string[] fields =
        [
            $":100644 100644 {Zero} {Zero} M", "src/a, b.cs",
            $":100644 100644 {Zero} {Zero} R087", "old/name.txt", "new/name.txt",
            $":160000 160000 {Zero} {Zero} M", "vendor/lib",
        ];
        foreach (string field in fields)
            Assert.True(list.Add(field));
        Assert.True(list.Add($":100644 100644 {Zero} {Zero} A"));
        Assert.True(list.Add(new string('x', RawFileList.MaxFieldBytes), truncated: true));

        Assert.Equal(
            [
                new FileChange(FileChangeKind.Modified, "src/a, b.cs"),
                new FileChange(FileChangeKind.Renamed, "new/name.txt", "old/name.txt"),
                new FileChange(FileChangeKind.Modified, "vendor/lib", IsSubmodule: true),
            ],
            list.Files);
        Assert.Equal(1, list.Omitted);
    }

    // Paths past the total character budget are counted, not listed, and so is every file after the first one past it.
    [Fact]
    public void RawListStopsAtThePathBudget()
    {
        const string Zero = "0000000000000000000000000000000000000000";
        string record = $":100644 100644 {Zero} {Zero} M";
        string path = new('p', 4000);
        int fit = (int)(RawFileList.MaxPathChars / path.Length);
        var list = new RawFileList();
        for (int i = 0; i < fit + 100; i++)
        {
            list.Add(record);
            list.Add(path);
        }

        list.Add(record);
        list.Add("short.txt");

        Assert.Equal(fit, list.Files.Count);
        Assert.Equal(101, list.Omitted);
    }

    // A stash's untracked files: a path the first read listed is skipped (not counted), a new one comes back as
    // Untracked, and both reads share one budget (the untracked file past it is counted).
    [Fact]
    public void UntrackedReadSkipsKnownPathsAndSharesTheLimits()
    {
        const string Zero = "0000000000000000000000000000000000000000";
        string record = $":000000 100644 {Zero} {Zero} A";
        string big = new('b', 4000);
        int fit = (int)(RawFileList.MaxPathChars / big.Length);
        var list = new RawFileList();
        list.Add(record);
        list.Add("known.txt");
        for (int i = 0; i < fit - 1; i++)
        {
            list.Add(record);
            list.Add(big);
        }

        // Fills the budget up to exactly what "new.txt" needs, so "late.txt" no longer fits.
        list.Add(record);
        list.Add(new string('f', (int)(RawFileList.MaxPathChars - list.PathChars - "new.txt".Length)));
        list.StartUntracked();
        foreach (string path in new[] { "known.txt", "new.txt", "late.txt" })
        {
            list.Add(record);
            list.Add(path);
        }

        Assert.Equal(new FileChange(FileChangeKind.Untracked, "new.txt"), list.Files[^1]);
        Assert.Single(list.Files, file => file.Path == "known.txt");
        Assert.DoesNotContain(list.Files, file => file.Path == "late.txt");
        Assert.Equal(1, list.Omitted);
    }

    // Folders first, then files; `docs/api/v1` joined into one folder row; file2 before file10.
    [Fact]
    public void TreeJoinsSingleChildFoldersAndSortsFoldersFirst()
    {
        FileChange[] files =
        [
            new(FileChangeKind.Modified, "README.md"),
            new(FileChangeKind.Added, "src/file10.cs"),
            new(FileChangeKind.Added, "src/file2.cs"),
            new(FileChangeKind.Deleted, "docs/api/v1/index.md"),
        ];

        var rows = FileTree.Rows(files).Select(row => (row.Depth, row.Name, row.IsFolder)).ToArray();

        Assert.Equal(
            [
                (0, "docs/api/v1", true),
                (1, "index.md", false),
                (0, "src", true),
                (1, "file2.cs", false),
                (1, "file10.cs", false),
                (0, "README.md", false),
            ],
            rows);
    }

    // A sibling file at each of the first 300 levels (so the chain does not join) and a file 10,000 folders deep: no
    // stack overflow, nothing nested past MaxDepth, the deep file listed under the deepest folder with the rest of its
    // path as its name.
    [Fact]
    public void DeepPathsStopAtTheDepthLimit()
    {
        var files = new List<FileChange>();
        for (int level = 0; level < 300; level++)
            files.Add(new FileChange(FileChangeKind.Added, string.Concat(Enumerable.Repeat("a/", level)) + "x.txt"));
        string deep = string.Concat(Enumerable.Repeat("a/", 10_000)) + "deep.txt";
        files.Add(new FileChange(FileChangeKind.Added, deep));

        var clock = Stopwatch.StartNew();
        IReadOnlyList<FileTree.Row> rows = FileTree.Rows(files);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(rows.Max(row => row.Depth) <= FileTree.MaxDepth);
        FileTree.Row deepRow = Assert.Single(rows, row => row.File?.Path == deep);
        Assert.Equal(FileTree.MaxDepth, deepRow.Depth);
        Assert.Equal(string.Concat(Enumerable.Repeat("a/", 10_000 - FileTree.MaxDepth)) + "deep.txt", deepRow.Name);
        Assert.Equal(files.Count, rows.Count(row => !row.IsFolder));
    }
}
