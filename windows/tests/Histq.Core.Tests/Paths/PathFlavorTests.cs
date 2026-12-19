// The path rules both flavors share, tested on any host: Windows drive letters, UNC and device paths, relative paths
// written with '/', the '~' home form and case-insensitive keys on Windows; POSIX stays case-sensitive. Security: the
// worktree path guards (RepoPath) refuse every path that could leave the worktree, enter a `.git` or name a Windows
// device or stream, and a leaf or folder that is a link (a junction on Windows).
namespace Histq.Core.Tests;

public sealed class PathFlavorTests
{
    private const PathFlavor Windows = PathFlavor.Windows;
    private const PathFlavor Posix = PathFlavor.Posix;

    // Absolute on Windows means a drive with a separator, or a UNC or device path; `\x`, `C:x` and `/x` are relative.
    [Theory]
    [InlineData(Windows, @"C:\HistqQA", true)]
    [InlineData(Windows, "c:/HistqQA", true)]
    [InlineData(Windows, @"C:\", true)]
    [InlineData(Windows, @"\\server\share\x", true)]
    [InlineData(Windows, "C:HistqQA", false)]
    [InlineData(Windows, @"\HistqQA", false)]
    [InlineData(Windows, "/Users/me", false)]
    [InlineData(Windows, @"..\fx\app", false)]
    [InlineData(Posix, "/Users/me", true)]
    [InlineData(Posix, @"C:\HistqQA", false)]
    [InlineData(Posix, "~/git", false)]
    public void AbsoluteFollowsTheFlavor(PathFlavor flavor, string path, bool expected) =>
        Assert.Equal(expected, flavor.IsAbsolute(path));

    // Any two leading separators make a UNC or device path on Windows; never on POSIX.
    [Theory]
    [InlineData(Windows, @"\\server\share", true)]
    [InlineData(Windows, "//server/share", true)]
    [InlineData(Windows, @"\\?\C:\x", true)]
    [InlineData(Windows, @"\\.\pipe\x", true)]
    [InlineData(Windows, @"\/server/share", true)]
    [InlineData(Windows, @"C:\x", false)]
    [InlineData(Windows, @"\x", false)]
    [InlineData(Windows, "x", false)]
    [InlineData(Posix, "//server/share", false)]
    public void UncAndDevicePathsAreClassified(PathFlavor flavor, string path, bool expected) =>
        Assert.Equal(expected, flavor.IsUncOrDevice(path));

    [Theory]
    [InlineData(Windows, @"c:/HistqQA//fx/./a/../b\", @"C:\HistqQA\fx\b")]
    [InlineData(Windows, @"C:\..\x", @"C:\x")]
    [InlineData(Windows, "C:/", @"C:\")]
    [InlineData(Windows, "//server/share/a/../b", @"\\server\share\b")]
    [InlineData(Posix, "/a//b/./c/../", "/a/b")]
    [InlineData(Posix, "/..", "/")]
    public void StandardizedHasOneForm(PathFlavor flavor, string path, string expected) =>
        Assert.Equal(expected, flavor.Standardized(path));

    // Relative paths are written with '/' on Windows too; another drive has none.
    [Theory]
    [InlineData(Windows, @"C:\HistqQA\data", @"C:\HistqQA\fx\tabs\docs", "../fx/tabs/docs")]
    [InlineData(Windows, @"C:\HistqQA\Data", @"c:\histqqa\data\sub", "sub")]
    [InlineData(Windows, @"C:\HistqQA", @"c:\histqqa", ".")]
    [InlineData(Windows, @"C:\HistqQA", @"D:\repo", null)]
    [InlineData(Windows, @"C:\HistqQA", @"\\server\share\repo", null)]
    [InlineData(Posix, "/a/B", "/a/b/c", "../b/c")]
    [InlineData(Posix, "/a/b", "/a/b", ".")]
    public void RelativeIsWrittenWithSlashes(PathFlavor flavor, string folder, string target, string? expected) =>
        Assert.Equal(expected, flavor.Relative(folder, target));

    [Theory]
    [InlineData(Windows, @"C:\HistqQA\data", "../fx/tabs/docs", @"C:\HistqQA\fx\tabs\docs")]
    [InlineData(Windows, @"C:\HistqQA\data", @"..\fx\tabs\docs", @"C:\HistqQA\fx\tabs\docs")]
    [InlineData(Windows, @"C:\HistqQA\data", "../../../../x", @"C:\x")]
    [InlineData(Windows, @"C:\HistqQA\data", "D:/repo", @"D:\repo")]
    [InlineData(Windows, @"C:\HistqQA\data", @"\x", @"C:\HistqQA\data\x")]
    [InlineData(Posix, "/ws/data", "../repos/app", "/ws/repos/app")]
    [InlineData(Posix, "/ws/data", "/repos/app", "/repos/app")]
    public void ResolveTakesRelativePathsUnderTheFolder(PathFlavor flavor, string folder, string path, string expected) =>
        Assert.Equal(expected, flavor.Resolve(folder, path));

    // The '~' form: written with '/', compared case-insensitively on Windows, never escaping into a UNC path.
    [Fact]
    public void HomeFormOnWindows()
    {
        const string home = @"C:\Users\me";
        Assert.Equal("~/git/x", Windows.Tilde(home, @"c:\users\ME\git\x"));
        Assert.Equal("~", Windows.Tilde(home, @"C:\Users\me"));
        Assert.Equal(@"D:\git\x", Windows.Tilde(home, @"D:\git\x"));
        Assert.Equal(@"C:\x", Windows.Tilde(@"C:\", @"C:\x"));
        Assert.Equal(@"C:\Users\me\git\x", Windows.ExpandHome(home, "~/git/x"));
        Assert.Equal(@"C:\Users\me\git\x", Windows.ExpandHome(home, @"~\git\x"));
        Assert.Equal(@"C:\Users\me", Windows.ExpandHome(home, "~"));
        Assert.Equal(@"C:\Users\server\share", Windows.ExpandHome(home, "~/..//server/share"));
        Assert.Null(Windows.ExpandHome(home, "git/x"));
        Assert.Null(Posix.ExpandHome("/Users/me", @"~\git"));
        Assert.Equal("~/git/x", Posix.Tilde("/Users/me", "/Users/me/git/x"));
        Assert.Equal("/Users/ME/git/x", Posix.Tilde("/Users/me", "/Users/ME/git/x"));
    }

    [Fact]
    public void KeysCompareCaseInsensitivelyOnWindowsOnly()
    {
        Assert.True(Windows.KeysEqual(@"C:\HistqQA\fx\App", @"c:\histqqa\FX\app"));
        Assert.False(Posix.KeysEqual("/HistqQA/fx/App", "/histqqa/fx/app"));
        Assert.Contains(@"c:\histqqa\fx\app", new HashSet<string>([@"C:\HistqQA\fx\App"], Windows.KeyComparer));
    }

    // RepoPath refuses what could leave the worktree, enter a .git or name a device or a stream (security). Windows also
    // splits on '\', so a tampered `a\..\x` cannot pass; on POSIX the same string is one plain name.
    [Theory]
    [InlineData(Windows, "")]
    [InlineData(Windows, "/abs")]
    [InlineData(Windows, @"\abs")]
    [InlineData(Windows, @"C:\x")]
    [InlineData(Windows, "c:/x")]
    [InlineData(Windows, "C:foo")]
    [InlineData(Windows, @"\\host\share\x")]
    [InlineData(Windows, "//host/share/x")]
    [InlineData(Windows, @"\\?\C:\x")]
    [InlineData(Windows, @"\??\C:\x")]
    [InlineData(Windows, @"a\..\x")]
    [InlineData(Windows, @"a\..\..\x")]
    [InlineData(Windows, "a/../x")]
    [InlineData(Windows, "..")]
    [InlineData(Windows, ".")]
    [InlineData(Windows, "a//b")]
    [InlineData(Windows, "a/")]
    [InlineData(Windows, ".git")]
    [InlineData(Windows, ".GIT/hooks/x")]
    [InlineData(Windows, @"sub\.git\hooks\x")]
    [InlineData(Windows, ".git.")]
    [InlineData(Windows, ".git ")]
    [InlineData(Windows, ".g\u200Cit")]
    [InlineData(Windows, "GIT~1")]
    [InlineData(Windows, "git~2/hooks")]
    [InlineData(Windows, "notes.txt:hidden")]
    [InlineData(Windows, "a.txt::$DATA")]
    [InlineData(Windows, "CON")]
    [InlineData(Windows, "con.txt")]
    [InlineData(Windows, "sub/Aux")]
    [InlineData(Windows, "NUL.tar.gz")]
    [InlineData(Windows, "COM1")]
    [InlineData(Windows, "lpt9.log")]
    [InlineData(Windows, "CON .txt")]
    [InlineData(Windows, "x.")]
    [InlineData(Windows, "x ")]
    [InlineData(Windows, "a|b")]
    [InlineData(Windows, "a\0b")]
    [InlineData(Posix, "")]
    [InlineData(Posix, "/abs")]
    [InlineData(Posix, "a/../x")]
    [InlineData(Posix, "a//b")]
    [InlineData(Posix, ".Git/config")]
    [InlineData(Posix, "sub/.git/hooks/x")]
    public void RepoPathRefusesUnsafePaths(PathFlavor flavor, string path) => Assert.False(RepoPath.IsSafe(path, flavor));

    [Theory]
    [InlineData(Windows, "README.md")]
    [InlineData(Windows, "src/app.swift")]
    [InlineData(Windows, @"src\app.swift")]
    [InlineData(Windows, "-rf")]
    [InlineData(Windows, ".gitignore")]
    [InlineData(Windows, ".github/workflows/x.yml")]
    [InlineData(Windows, "git~x")]
    [InlineData(Windows, "CONSOLE")]
    [InlineData(Windows, "COM10")]
    [InlineData(Windows, "a..b")]
    [InlineData(Windows, "..a")]
    [InlineData(Posix, @"a\..\x")]
    [InlineData(Posix, "CON")]
    [InlineData(Posix, "a:b")]
    public void RepoPathAcceptsWorktreePaths(PathFlavor flavor, string path) => Assert.True(RepoPath.IsSafe(path, flavor));

    // A leaf or a folder that is a link (a symlink; a junction on Windows) is refused for reads and writes, so no link
    // can point either at another place; a write makes missing folders, a read makes nothing (security).
    [Fact]
    public void RepoPathRefusesLinkedLeavesAndFolders()
    {
        var root = Fixtures.MakeTempDirectory();
        try
        {
            var cwd = Path.Combine(root, "repo");
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(cwd);
            Directory.CreateDirectory(outside);
            Fixtures.MakeFolderLink(Path.Combine(cwd, "leaf"), outside);
            Fixtures.MakeFolderLink(Path.Combine(cwd, "folder"), outside);

            Assert.Equal(UndoError.UnsafePath("leaf"), Assert.Throws<UndoError>(() => RepoPath.SafeFileForWrite(cwd, "leaf")));
            Assert.Equal(UndoError.UnsafePath("leaf"), Assert.Throws<UndoError>(() => RepoPath.SafeFileForRead(cwd, "leaf")));
            Assert.Throws<UndoError>(() => RepoPath.SafeFileForWrite(cwd, "folder/x"));
            Assert.Throws<UndoError>(() => RepoPath.SafeFileForRead(cwd, "folder/x"));
            Assert.Empty(Directory.EnumerateFileSystemEntries(outside));

            Assert.Equal(Path.Combine(cwd, "new", "x"), RepoPath.SafeFileForRead(cwd, "new/x"));
            Assert.False(Directory.Exists(Path.Combine(cwd, "new")));
            Assert.Equal(Path.Combine(cwd, "new", "x"), RepoPath.SafeFileForWrite(cwd, "new/x"));
            Assert.True(Directory.Exists(Path.Combine(cwd, "new")));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    // A link entry (phase 12): a symlink or junction to a folder is one, read without following it; a real folder, a
    // file and a missing path are not.
    [Fact]
    public void IsLinkEntryTellsALinkFromARealFolder()
    {
        var cwd = Path.Combine(Path.GetTempPath(), "histq-linkentry-" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(cwd, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(Path.Combine(cwd, "real"));
        File.WriteAllText(Path.Combine(cwd, "file.txt"), "x");
        try
        {
            Fixtures.MakeFolderLink(Path.Combine(cwd, "junc"), outside);
            Assert.True(RepoPath.IsLinkEntry(Path.Combine(cwd, "junc")));
            Assert.False(RepoPath.IsLinkEntry(Path.Combine(cwd, "real")));
            Assert.False(RepoPath.IsLinkEntry(Path.Combine(cwd, "file.txt")));
            Assert.False(RepoPath.IsLinkEntry(Path.Combine(cwd, "missing")));
        }
        finally
        {
            if (Directory.Exists(Path.Combine(cwd, "junc")))
                Directory.Delete(Path.Combine(cwd, "junc"));
            Directory.Delete(cwd, recursive: true);
        }
    }

    // IsBelowLink, on a real link (a junction on Windows, a folder symlink elsewhere): a path below the link, or one git
    // would fold into it through `..` (from a missing folder or from a file too), or a rooted path counts; a real
    // folder's file and the link itself as the leaf do not (security, review r4).
    [Fact]
    public void IsBelowLinkSeesLinksAndFoldedPaths()
    {
        var root = Fixtures.MakeTempDirectory();
        try
        {
            var cwd = Path.Combine(root, "repo");
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(Path.Combine(cwd, "real"));
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(cwd, "README.md"), "x");
            Fixtures.MakeFolderLink(Path.Combine(cwd, "junc"), outside);

            Assert.True(RepoPath.IsBelowLink(cwd, "junc/x"));
            Assert.True(RepoPath.IsBelowLink(cwd, "./junc/x"));
            Assert.True(RepoPath.IsBelowLink(cwd, "sub/../junc/x"));
            Assert.True(RepoPath.IsBelowLink(cwd, "README.md/../junc/x"));
            Assert.True(RepoPath.IsBelowLink(cwd, "real//x"));
            Assert.True(RepoPath.IsBelowLink(cwd, Path.Combine(outside, "x")));
            Assert.False(RepoPath.IsBelowLink(cwd, "real/x"));
            Assert.False(RepoPath.IsBelowLink(cwd, "./real/x"));
            Assert.False(RepoPath.IsBelowLink(cwd, "real/"));
            Assert.False(RepoPath.IsBelowLink(cwd, "junc"));
            Assert.False(RepoPath.IsBelowLink(cwd, "missing/x"));
            Assert.False(RepoPath.IsBelowLink(cwd, "x"));
            if (OperatingSystem.IsWindows())
            {
                Assert.True(RepoPath.IsBelowLink(cwd, @"junc\x"));
                Assert.True(RepoPath.IsBelowLink(cwd, @"sub\..\junc\x"));
                Assert.True(RepoPath.IsBelowLink(cwd, "C:x"));
                Assert.True(RepoPath.IsBelowLink(cwd, "junc:stream/x"));
            }
            else
            {
                Assert.True(RepoPath.IsBelowLink(cwd, "/x"));
            }
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }
}
