// Key feature test for the window's tab model: closing the selected tab picks its neighbour; collapsing the selected
// tab's group selects the next shown tab, else the one before, else the popped-out archived tab, else a new Welcome
// tab; only one archived tab is ever popped out; reopening a closed group keeps its id, name and color and selects its
// first tab. RepoGroupKey puts a repo's main checkout and its worktrees under one key from small files (no git), and
// reads nothing under a UNC or device path. A missing tab, or a received one whose folder check has not returned, never
// leaves its window. The tab mark setters and TabEmoji's last-emoji rule as on the Mac. The Mac has no tests of
// WindowModel at 6fa6d40; these follow its documented behaviour.
namespace Histq.Core.Tests;

public sealed class WindowTabsTests
{
    /// <summary>A model on POSIX rules where every folder exists, with one tab per path (the first fills the Welcome
    /// tab).</summary>
    private static WindowTabs Open(params string[] paths)
    {
        var model = new WindowTabs(PathFlavor.Posix, _ => true);
        foreach (var path in paths)
        {
            model.OpenTab(path);
        }

        return model;
    }

    private static Guid Id(WindowTabs model, string path) =>
        model.Tabs.Single(tab => string.Equals(tab.Path, path, StringComparison.Ordinal)).Id;

    private static string? SelectedPath(WindowTabs model) =>
        model.Tabs.Single(tab => tab.Id == model.SelectedTabId).Path;

    [Fact]
    public void ClosingSelectedTabSelectsNextThenPrevious()
    {
        var model = Open("/r/a", "/r/b", "/r/c");
        model.SelectTab(Id(model, "/r/b"));

        Assert.True(model.CloseTab(Id(model, "/r/b")));
        Assert.Equal("/r/c", SelectedPath(model));

        Assert.True(model.CloseSelectedTab());
        Assert.Equal("/r/a", SelectedPath(model));
    }

    [Fact]
    public void CollapsingSelectedGroupSelectsNextShownTab()
    {
        var model = Open("/r/a", "/r/b", "/r/c", "/r/d");
        var group = model.CreateGroup([Id(model, "/r/b"), Id(model, "/r/c")])!.Value;
        model.SelectTab(Id(model, "/r/b"));

        model.ToggleGroup(group);

        Assert.True(model.IsCollapsed(group));
        Assert.Equal("/r/d", SelectedPath(model));
    }

    [Fact]
    public void CollapsingSelectedGroupSelectsPreviousWhenNoneAfter()
    {
        var model = Open("/r/a", "/r/b", "/r/c");
        var group = model.CreateGroup([Id(model, "/r/b"), Id(model, "/r/c")])!.Value;
        model.SelectTab(Id(model, "/r/c"));

        model.ToggleGroup(group);

        Assert.True(model.IsCollapsed(group));
        Assert.Equal("/r/a", SelectedPath(model));
    }

    [Fact]
    public void CollapsingSelectedGroupSelectsPoppedArchivedTab()
    {
        var model = Open("/r/b", "/r/c", "/r/x");
        model.ArchiveTab(Id(model, "/r/x"));
        var group = model.CreateGroup([Id(model, "/r/b"), Id(model, "/r/c")])!.Value;
        model.OpenArchived(0);
        model.SelectTab(Id(model, "/r/b"));

        model.ToggleGroup(group);

        Assert.True(model.IsCollapsed(group));
        Assert.Equal("/r/x", SelectedPath(model));
        Assert.True(model.Tabs[^1].Archived);
    }

    [Fact]
    public void CollapsingSelectedGroupOpensWelcomeWhenNothingElse()
    {
        var model = Open("/r/b", "/r/c");
        var group = model.CreateGroup([Id(model, "/r/b"), Id(model, "/r/c")])!.Value;
        model.SelectTab(Id(model, "/r/b"));

        model.ToggleGroup(group);

        Assert.True(model.IsCollapsed(group));
        Assert.Equal(3, model.Tabs.Count);
        Assert.Null(SelectedPath(model));
        Assert.Null(model.Tabs.Single(tab => tab.Id == model.SelectedTabId).GroupId);
    }

    [Fact]
    public void OnlyOneArchivedTabIsPoppedOut()
    {
        var model = Open("/r/a", "/r/b", "/r/c");
        model.ArchiveTab(Id(model, "/r/b"));
        model.ArchiveTab(Id(model, "/r/c"));
        Assert.Equal(["/r/c", "/r/b"], model.ArchivedTabs.Select(entry => entry.Path));

        model.OpenArchived(1);
        Assert.Equal("/r/b", model.ArchivedOut?.Path);

        model.OpenArchived(0);
        Assert.Single(model.Tabs, tab => tab.Archived);
        Assert.Equal("/r/c", model.ArchivedOut?.Path);
        Assert.Equal("/r/c", SelectedPath(model));
        Assert.Equal(["/r/a", "/r/c"], model.Tabs.Select(tab => tab.Path));
        Assert.Equal(["/r/b"], model.ArchivedTabs.Select(entry => entry.Path));
        Assert.True(model.ArchivedTabs[0].Archived);
    }

    // Key contract: whether a reopen or an open pops an archive entry out (which stows the popped-out tab, so its unsaved
    // editor text is asked about first).
    [Fact]
    public void ReopensArchivedForALoneClosedTabWhoseRepoIsArchived()
    {
        var model = Open("/r/a", "/r/b");
        model.CloseTab(Id(model, "/r/b"));
        model.OpenTab("/r/b");
        model.ArchiveTab(Id(model, "/r/b"));

        Assert.True(model.CanReopenClosedTab);
        Assert.True(model.ReopensArchived);
    }

    [Fact]
    public void ReopensArchivedIsFalseForABatch()
    {
        var model = Open("/r/a", "/r/b", "/r/c");
        var group = model.CreateGroup([Id(model, "/r/b"), Id(model, "/r/c")])!.Value;
        model.DeleteGroup(group);
        model.OpenTab("/r/b");
        model.OpenTab("/r/c");
        model.ArchiveTab(Id(model, "/r/b"));
        model.ArchiveTab(Id(model, "/r/c"));

        // Both members are in the archive and not open: only the batch keeps it false.
        Assert.True(model.CanReopenClosedTab);
        Assert.True(model.OpensArchived("/r/b"));
        Assert.True(model.OpensArchived("/r/c"));
        Assert.False(model.ReopensArchived);
    }

    [Fact]
    public void OpensArchivedOnlyWhenNoOpenTabHasThePath()
    {
        var model = Open("/r/a", "/r/b");
        model.ArchiveTab(Id(model, "/r/b"));

        Assert.True(model.OpensArchived("/r/b"));
        Assert.False(model.OpensArchived("/r/a"));
        Assert.False(model.OpensArchived(""));

        // Popped out, the tab has the path: opening it again pops nothing out.
        model.OpenArchived(0);
        Assert.False(model.OpensArchived("/r/b"));
    }

    [Fact]
    public void ReopenWithDeferredFolderCheckComesBackAtOnceThenTakesTheCheck()
    {
        var probed = new List<string>();
        var model = new WindowTabs(PathFlavor.Posix, Record(probed, false));
        model.OpenTab("/r/a");
        model.OpenTab("/r/b");
        model.CloseTab(Id(model, "/r/b"));
        IReadOnlyList<(Guid Id, string Path)>? asked = null;
        model.FolderChecksNeeded = requests => asked = requests;

        model.ReopenClosedTab();

        // No probe in the call: the tab is back, selected and found, and its folder is handed out to be checked.
        Assert.Empty(probed);
        Assert.Equal("/r/b", SelectedPath(model));
        Assert.False(model.Tabs[1].IsMissing);
        var (id, path) = Assert.Single(asked!);
        Assert.Equal((model.Tabs[1].Id, "/r/b"), (id, path));

        model.ApplyFolderChecks([(id, path, false)]);

        Assert.True(model.Tabs[1].IsMissing);
    }

    [Fact]
    public void ShownTabsSkipCollapsedGroups()
    {
        var model = Open("/r/a", "/r/b", "/r/c", "/r/d");
        var group = model.CreateGroup([Id(model, "/r/b"), Id(model, "/r/c")])!.Value;
        model.SelectTab(Id(model, "/r/a"));

        model.ToggleGroup(group);

        Assert.Equal([Id(model, "/r/a"), Id(model, "/r/d")], model.ShownTabs);
    }

    [Fact]
    public void ReopeningClosedGroupKeepsItAndSelectsItsFirstTab()
    {
        var model = Open("/r/a", "/r/b", "/r/c", "/r/d", "/r/e");
        var work = model.CreateGroup([Id(model, "/r/b"), Id(model, "/r/c")])!.Value;
        model.SetGroupName(work, "Work");
        model.SetGroupColor(work, 3);
        var other = model.CreateGroup([Id(model, "/r/e")])!.Value;
        model.SelectTab(Id(model, "/r/a"));

        model.CloseGroup(work);
        model.CloseGroup(other);

        // The most recently closed group comes first.
        Assert.Equal([other, work], model.ClosedGroups.Select(group => group.Id));
        Assert.Equal(["/r/a", "/r/d"], model.Tabs.Select(tab => tab.Path));
        var closed = model.ClosedGroups[1];
        Assert.Equal(("Work", 3), (closed.Name, closed.Color));
        Assert.Equal(["/r/b", "/r/c"], closed.Tabs.Select(tab => tab.Path));
        Assert.All(closed.Tabs, tab => Assert.Null(tab.TabGroup));

        model.OpenClosedGroup(work);

        Assert.Equal("/r/b", SelectedPath(model));
        Assert.Equal(["/r/a", "/r/d", "/r/b", "/r/c"], model.Tabs.Select(tab => tab.Path));
        var reopened = Assert.Single(model.ManualGroups);
        Assert.Equal(new ManualTabGroup(work, "Work", 3, false), reopened.Group);
        Assert.Equal((2, 3), (reopened.First, reopened.Last));
        Assert.Equal([other], model.ClosedGroups.Select(group => group.Id));
    }

    [Fact]
    public void ReopeningClosedGroupWithDeferredFolderCheckProbesNothingInTheCall()
    {
        var probed = new List<string>();
        var model = new WindowTabs(PathFlavor.Posix, Record(probed, true));
        model.OpenTab("/r/a");
        model.OpenTab("/r/b");
        model.OpenTab("/r/c");
        var work = model.CreateGroup([Id(model, "/r/b"), Id(model, "/r/c")])!.Value;
        model.CloseGroup(work);
        IReadOnlyList<(Guid Id, string Path)>? asked = null;
        model.FolderChecksNeeded = requests => asked = requests;
        probed.Clear();

        model.OpenClosedGroup(work);

        Assert.Empty(probed);
        Assert.Equal(["/r/b", "/r/c"], asked!.Select(request => request.Path));
        Assert.All(model.Tabs, tab => Assert.False(tab.IsMissing));

        model.CloseGroup(work);
        var window = model.OpenClosedGroupInNewWindow(work)!;
        Assert.Empty(probed);
        Assert.Empty(window.Missing);
    }

    [Fact]
    public void MovingGroupToNewWindowHandsOverItsTabsAndKeepsTheGroup()
    {
        var model = Open("/r/a", "/r/b", "/r/c", "/r/d");
        var work = model.CreateGroup([Id(model, "/r/b"), Id(model, "/r/c")])!.Value;
        model.SetGroupName(work, "Work");
        model.SetGroupColor(work, 5);
        model.SelectTab(Id(model, "/r/c"));

        var window = model.MoveGroupToNewWindow(work);

        Assert.NotNull(window);
        Assert.Equal(["/r/b", "/r/c"], window.Tabs.Select(tab => tab.Path));
        Assert.All(window.Tabs, tab => Assert.Equal(work, tab.TabGroup));
        Assert.Equal(new SavedTabGroup(work, 5, "Work"), window.Group);
        Assert.Equal(1, window.Selected);
        // Gone from this window, not onto the reopen stack; the selection moved to the next shown tab.
        Assert.Equal(["/r/a", "/r/d"], model.Tabs.Select(tab => tab.Path));
        Assert.Equal("/r/d", SelectedPath(model));
        Assert.Empty(model.ManualGroups);
        Assert.False(model.CanReopenClosedTab);
    }

    [Fact]
    public void MovingGroupHoldingEveryTabDoesNothing()
    {
        var model = Open("/r/a", "/r/b");
        var all = model.CreateGroup([Id(model, "/r/a"), Id(model, "/r/b")])!.Value;

        Assert.Null(model.MoveGroupToNewWindow(all));
        Assert.Equal(["/r/a", "/r/b"], model.Tabs.Select(tab => tab.Path));
    }

    // Security (Windows rules): a workspace window's tab reopened over a `.git` file whose gitdir goes through a link to
    // a share never leaves the window: it cannot move while its folder check is pending, the real check refuses it (the
    // link is never followed), and as missing it never moves.
    [Fact]
    public void LinkToShareNeverLeavesAWorkspaceWindow()
    {
        var folder = Fixtures.MakeTempDirectory("HistqMove");
        try
        {
            var team = new WorkspaceDocument(Path.Join(folder, "team.histqws"));
            var source = new WindowTabs(PathFlavor.Windows, _ => true, received: true);
            source.OpenTab("C:/clone/app");
            source.OpenTab("C:/r/b");
            source.CloseTab(source.Tabs[0].Id);
            IReadOnlyList<(Guid Id, string Path)>? asked = null;
            source.FolderChecksNeeded = requests => asked = requests;
            source.ReopenClosedTab();
            var destination = new WindowTabs(PathFlavor.Windows, _ => true);
            var (id, path) = Assert.Single(asked!);

            Assert.Equal("The folder is still being checked", WindowTabs.MoveRefusal(id, source, team, 2, destination, null));

            var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [@"C:\clone\evil"] = @"\\server\share",
            };
            var read = new List<string>();
            var exists = SavedSession.IsRepository(
                path, PathFlavor.Windows,
                probe => PathFlavor.Windows.KeysEqual(probe, @"C:\clone\app"),
                probe => PathFlavor.Windows.KeysEqual(probe, @"C:\clone\app\.git"),
                linkTarget: links.GetValueOrDefault,
                readFile: file =>
                {
                    read.Add(file);
                    return PathFlavor.Windows.KeysEqual(file, @"C:\clone\app\.git") ? "gitdir: C:/clone/evil/wt\n" : null;
                });
            source.ApplyFolderChecks([(id, path, exists)]);

            Assert.False(exists);
            Assert.Equal([@"C:\clone\app\.git"], read);
            Assert.True(source.Tabs.Single(tab => tab.Id == id).IsMissing);
            Assert.Equal("Locate the repo first", WindowTabs.MoveRefusal(id, source, team, 2, destination, null));
            Assert.Equal("Locate the repo first", WindowTabs.MoveRefusal(id, source, null, 0, destination, null));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(folder);
        }
    }

    // Security: in a received (workspace) window a reopened, popped-out or closed-group tab is not shown as a repo until
    // its folder check returns found, and stays missing when it says missing; an Untitled window's comes back found.
    [Fact]
    public void ReceivedTabWaitsForItsFolderCheck()
    {
        static bool Mountable(WindowTabs.Tab tab) => !tab.IsMissing && !tab.IsChecking;

        var model = new WindowTabs(PathFlavor.Posix, _ => true, received: true);
        model.OpenTab("/r/a");
        model.OpenTab("/r/b");
        model.OpenTab("/r/c");
        model.CloseTab(Id(model, "/r/b"));
        model.ArchiveTab(Id(model, "/r/c"));
        var asked = new List<(Guid Id, string Path)>();
        model.FolderChecksNeeded = asked.AddRange;

        model.ReopenClosedTab();
        model.OpenArchived(0);
        var reopened = model.Tabs.Single(tab => tab.Path == "/r/b");
        var popped = model.Tabs.Single(tab => tab.Path == "/r/c");

        Assert.False(Mountable(reopened));
        Assert.False(Mountable(popped));
        Assert.True(reopened.IsChecking);
        Assert.DoesNotContain(reopened.Id, model.RecentlyShown);

        model.ApplyFolderChecks([(reopened.Id, "/r/b", true), (popped.Id, "/r/c", false)]);

        Assert.True(Mountable(model.Tabs.Single(tab => tab.Path == "/r/b")));
        var missing = model.Tabs.Single(tab => tab.Path == "/r/c");
        Assert.True(missing.IsMissing);
        Assert.False(missing.IsChecking);

        // The same steps in an Untitled window: back at once as found, checked later as before.
        var own = new WindowTabs(PathFlavor.Posix, _ => true);
        own.OpenTab("/r/a");
        own.OpenTab("/r/b");
        own.CloseTab(Id(own, "/r/b"));
        own.FolderChecksNeeded = _ => { };
        own.ReopenClosedTab();
        Assert.True(Mountable(own.Tabs.Single(tab => tab.Path == "/r/b")));
    }

    // Security: a received window's group tabs wait for their folder check too: a closed group opened in place comes back
    // checking, Move Group to New Window and Open Group in New Window hand their checking members over as checking, and
    // the new window restores them so until its own check returns.
    [Fact]
    public void ReceivedGroupTabsWaitForTheirFolderCheck()
    {
        var model = new WindowTabs(PathFlavor.Posix, _ => true, received: true);
        model.OpenTab("/r/a");
        model.OpenTab("/r/b");
        model.OpenTab("/r/c");
        model.OpenTab("/r/d");
        var work = model.CreateGroup([Id(model, "/r/b"), Id(model, "/r/c")])!.Value;
        model.CloseGroup(work);
        var asked = new List<(Guid Id, string Path)>();
        model.FolderChecksNeeded = asked.AddRange;

        model.OpenClosedGroup(work);

        Assert.All(model.Tabs.Where(tab => tab.GroupId == work), tab => Assert.True(tab.IsChecking));
        Assert.Equal(["/r/b", "/r/c"], asked.Select(request => request.Path));

        // /r/b's check returns found; /r/c is still checking when the group moves.
        model.ApplyFolderChecks([(Id(model, "/r/b"), "/r/b", true)]);
        var moved = model.MoveGroupToNewWindow(work)!;

        Assert.Equal(["/r/c"], moved.Checking!);
        var window = new WindowTabs(PathFlavor.Posix, _ => true, received: true);
        window.Restore(moved.Tabs, moved.Selected, moved.Missing, [moved.Group], checking: moved.Checking);
        Assert.False(window.Tabs.Single(tab => tab.Path == "/r/b").IsChecking);
        var pending = window.Tabs.Single(tab => tab.Path == "/r/c");
        Assert.True(pending.IsChecking);
        window.ApplyFolderChecks([(pending.Id, "/r/c", true)]);
        Assert.False(window.Tabs.Single(tab => tab.Path == "/r/c").IsChecking);

        // Open Group in New Window from a received window: every member is checking until the new window's check.
        var other = model.CreateGroup([Id(model, "/r/d")])!.Value;
        model.CloseGroup(other);
        var opened = model.OpenClosedGroupInNewWindow(other)!;
        Assert.Equal(["/r/d"], opened.Checking!);
        Assert.Empty(opened.Missing);
    }

    [Fact]
    public void AliasEmojiAndIconColorSetters()
    {
        var model = Open("/r/a");
        var id = Id(model, "/r/a");
        var icon = CustomIcon.Ref(new string('a', 64) + ".png");

        model.SetAlias("  Main  ", id);
        model.SetEmoji("a😀b🔥", id);
        model.SetIconColor(4, id);
        var tab = model.Tabs.Single();
        Assert.Equal(("Main", "Main", "🔥", 4), (tab.Alias, tab.Title, tab.Emoji, tab.IconColor));

        model.SetAlias("   ", id);
        model.SetEmoji("plain text", id);
        model.SetIconColor(null, id);
        tab = model.Tabs.Single();
        Assert.Equal(((string?)null, "a", (string?)null, (int?)null), (tab.Alias, tab.Title, tab.Emoji, tab.IconColor));

        model.SetEmoji(icon, id);
        Assert.Equal(icon, model.Tabs.Single().Emoji);
        var saved = Assert.Single(model.SavedTabs);
        Assert.Equal((new string('a', 64) + ".png", (string?)null), (saved.Icon, saved.Emoji));
    }

    [Theory]
    [InlineData("a😀b🔥", "🔥")]
    [InlineData("  🙂  ", "🙂")]
    [InlineData("🇫🇷x", "🇫🇷")]
    [InlineData("x👨‍👩‍👧y", "👨‍👩‍👧")]
    [InlineData("I ❤️ it", "❤️")]
    [InlineData("👍🏽", "👍🏽")]
    [InlineData("1", null)]
    [InlineData("plain", null)]
    [InlineData("", null)]
    public void TabEmojiKeepsLastEmoji(string text, string? expected) =>
        Assert.Equal(expected, TabEmoji.Normalized(text));

    // RepoGroupKey.

    [Fact]
    public void RepoGroupKeyJoinsMainCheckoutAndWorktreeFromFiles()
    {
        var root = Fixtures.MakeTempDirectory();
        try
        {
            var main = Path.Combine(root, "main");
            var common = Path.Combine(main, ".git");
            var worktreeDir = Path.Combine(common, "worktrees", "feature");
            Directory.CreateDirectory(worktreeDir);
            File.WriteAllText(Path.Combine(worktreeDir, "commondir"), "../..\n");
            var linked = Path.Combine(root, "feature");
            Directory.CreateDirectory(linked);
            File.WriteAllText(Path.Combine(linked, ".git"), $"gitdir: {worktreeDir}\n");
            var relative = Path.Combine(root, "relative");
            Directory.CreateDirectory(relative);
            File.WriteAllText(Path.Combine(relative, ".git"), "gitdir: ../main/.git/worktrees/feature\n");

            var expected = PathFlavor.Host.Standardized(common);
            Assert.Equal(expected, RepoGroupKey.Of(main));
            Assert.Equal(expected, RepoGroupKey.Of(linked));
            Assert.Equal(expected, RepoGroupKey.Of(relative));
            Assert.Null(RepoGroupKey.Of(Path.Combine(root, "none")));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public async Task RepoGroupKeyJoinsFixtureRepoAndItsWorktree()
    {
        using var copy = await Fixtures.CopyAsync();
        var key = RepoGroupKey.Of(copy.Repo("graph"));
        Assert.NotNull(key);
        Assert.Equal(key, RepoGroupKey.Of(copy.Repo("graph-wt")));
    }

    [Fact]
    public void RepoGroupKeyWithoutCommondirIsTheGitdir() =>
        Assert.Equal(
            @"C:\x\main\.git\worktrees\w",
            RepoGroupKey.Of(@"C:\x\w", PathFlavor.Windows, _ => false, path =>
                path == @"C:\x\w\.git" ? "gitdir: C:/x/main/.git/worktrees/w\r\n" : null));

    [Theory]
    [InlineData(@"\\server\share\repo")]
    [InlineData("//server/share/repo")]
    [InlineData(@"\\?\C:\repo")]
    public void RepoGroupKeyNeverProbesUncFolder(string folder)
    {
        var probed = new List<string>();
        Assert.Null(RepoGroupKey.Of(folder, PathFlavor.Windows, Record(probed, false), Record<string?>(probed, null)));
        Assert.Empty(probed);
    }

    [Theory]
    [InlineData(@"\\server\share\main\.git\worktrees\w")]
    [InlineData("//server/share/main/.git/worktrees/w")]
    [InlineData(@"\\?\C:\main\.git\worktrees\w")]
    [InlineData(@"\\.\pipe\x")]
    public void RepoGroupKeyRefusesUncGitdir(string target)
    {
        var probed = new List<string>();
        var key = RepoGroupKey.Of(@"C:\x\w", PathFlavor.Windows, Record(probed, false), path =>
        {
            probed.Add(path);
            return path == @"C:\x\w\.git" ? $"gitdir: {target}\n" : null;
        });

        Assert.Null(key);
        Assert.Equal([@"C:\x\w\.git", @"C:\x\w\.git"], probed);
    }

    [Theory]
    [InlineData(@"\\server\share\main\.git")]
    [InlineData("//server/share/main/.git")]
    public void RepoGroupKeyRefusesUncCommondir(string common)
    {
        var probed = new List<string>();
        var key = RepoGroupKey.Of(@"C:\x\w", PathFlavor.Windows, Record(probed, false), path =>
        {
            probed.Add(path);
            return path switch
            {
                @"C:\x\w\.git" => "gitdir: C:/x/main/.git/worktrees/w\n",
                @"C:\x\main\.git\worktrees\w\commondir" => common + "\n",
                _ => null,
            };
        });

        Assert.Null(key);
        Assert.DoesNotContain(probed, path => PathFlavor.Windows.IsUncOrDevice(path));
    }

    // Security (any host, Windows rules): a received folder's key is read only through paths whose links stay local; a
    // link to a share in the folder, its `.git`, its `commondir` file or its common dir gives no key and is never read,
    // and a local link resolves into the key.
    [Fact]
    public void RepoGroupKeyNeverFollowsALinkToAShare()
    {
        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"C:\clone\evil"] = @"\\server\share",
            [@"C:\dot\.git"] = "UNC/server/share/x.git",
            [@"C:\main\.git\worktrees\w"] = @"GLOBALROOT\Device\Mup\server\share",
            [@"C:\other\.git"] = @"\\server\share\common",
            [@"C:\hop"] = @"C:\real",
            [@"C:\mapped"] = @"Z:\repo",
        };
        var probed = new List<string>();
        string? ReadFile(string path)
        {
            probed.Add(path);
            return path switch
            {
                @"C:\wt\.git" => "gitdir: C:/main/.git/worktrees/w\n",
                @"C:\wt2\.git" => "gitdir: C:/other/.git/worktrees/w\n",
                @"C:\other\.git\worktrees\w\commondir" => "../..\n",
                _ => null,
            };
        }

        // Z: is a mapped network drive.
        string? Key(string folder) => RepoGroupKey.Of(
            folder, PathFlavor.Windows, Record(probed, false), ReadFile, linkTarget: links.GetValueOrDefault,
            isLocalRoot: root => !PathFlavor.Windows.KeysEqual(root, @"Z:\"));

        Assert.Null(Key(@"C:\clone\evil\repo"));
        Assert.Null(Key(@"C:\dot"));
        Assert.Null(Key(@"C:\wt"));
        Assert.Equal([@"C:\wt\.git", @"C:\wt\.git"], probed);
        Assert.Null(Key(@"C:\wt2"));
        Assert.Null(Key(@"Z:\repo"));
        Assert.Null(Key(@"C:\mapped"));
        Assert.DoesNotContain(probed, path => path.StartsWith(@"C:\clone\evil", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"C:\dot\.git", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"C:\main\.git\worktrees\w", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"Z:\", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(@"C:\mapped", StringComparison.OrdinalIgnoreCase)
            || PathFlavor.Windows.IsUncOrDevice(path));

        Assert.Equal(@"C:\real\repo\.git", RepoGroupKey.Of(
            @"C:\hop\repo", PathFlavor.Windows, _ => true, _ => null, linkTarget: links.GetValueOrDefault));
    }

    // Regression (Windows): a received folder reached through another case of its name has one key, in the case on
    // disk, so both tabs share a worktree box.
    [Fact]
    public void RepoGroupKeyUsesTheCaseOnDisk()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows folds the case of names on disk here.");
        var root = Fixtures.MakeTempDirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Repo", ".git"));
            var key = RepoGroupKey.Of(Path.Combine(root, "Repo"));

            Assert.NotNull(key);
            Assert.EndsWith(@"\Repo\.git", key, StringComparison.Ordinal);
            Assert.Equal(key, RepoGroupKey.Of(Path.Combine(root, "repo")));
            Assert.Equal(key, RepoGroupKey.Of(Path.Combine(root, "REPO")));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void RepoGroupKeyIgnoresOversizedGitFile()
    {
        var root = Fixtures.MakeTempDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(root, ".git"),
                "gitdir: " + root + "\n" + new string('x', RepoGroupKey.MaxFileBytes));
            Assert.Null(RepoGroupKey.Of(root));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    [Fact]
    public void RepoGroupKeyIgnoresGitdirWithNul()
    {
        var root = Fixtures.MakeTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, ".git"), "gitdir: x\0y\n");
            Assert.Null(RepoGroupKey.Of(root));
        }
        finally
        {
            Fixtures.RemoveTempDirectory(root);
        }
    }

    private static Func<string, T> Record<T>(List<string> probed, T result) => path =>
    {
        probed.Add(path);
        return result;
    };
}
