// Key feature test for the window's tab model: closing the selected tab picks its neighbour; collapsing the selected
// tab's group selects the next shown tab, else the one before, else the popped-out archived tab, else a new Welcome
// tab; only one archived tab is ever popped out; reopening a closed group keeps its id, name and color and selects its
// first tab. RepoGroupKey puts a repo's main checkout and its worktrees under one key from small files (no git), and
// reads nothing under a UNC or device path. A missing tab, or a received one whose folder check has not returned, never
// leaves its window; an open tab whose folder goes shows "Repo not found" and keeps its state. The tab mark setters and
// TabEmoji's last-emoji rule as on the Mac. The Mac has no tests of WindowModel at 6fa6d40; these follow its documented
// behaviour.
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

    /// <summary>The repo keys each tab of <paramref name="model"/> asks for (<see cref="WindowTabs.RepoKeysNeeded"/>),
    /// applied at once: a <c>/w/</c> folder is a worktree of the repo "W" (a linked one but for <c>/w/main</c>), any other
    /// folder its own repo.</summary>
    private static void ReadKeysAtOnce(WindowTabs model) =>
        model.RepoKeysNeeded = targets => model.ApplyRepoKeys(targets.Select(target =>
        {
            var worktree = target.Path.StartsWith("/w/", StringComparison.Ordinal);
            return (target.Id, target.Path, (string?)(worktree ? "W" : target.Path),
                worktree && !string.Equals(target.Path, "/w/main", StringComparison.Ordinal));
        }));

    /// <summary>/r/a, /r/b, the popped-out archived /w/x1 and /w/x2 of its repo, with /r/y in the archive.</summary>
    private static WindowTabs WithArchiveBox()
    {
        var model = new WindowTabs(PathFlavor.Posix, _ => true);
        ReadKeysAtOnce(model);
        foreach (var path in new[] { "/r/a", "/w/x1", "/w/x2", "/r/b", "/r/y" })
        {
            model.OpenTab(path);
        }

        model.ArchiveTab(Id(model, "/r/y"));
        model.ArchiveTab(Id(model, "/w/x1"));
        model.OpenArchived(0);
        return model;
    }

    // Ported from WindowModel.swift at 888c259 (cc771fc): the archive's tabs are last, the popped-out archived tab then
    // the other tabs of its repo, in no worktree box of the normal tabs and never pinned or grouped.
    [Fact]
    public void ArchiveTabsAreLastWithThePoppedTabFirst()
    {
        var model = WithArchiveBox();

        Assert.Equal(["/r/a", "/r/b", "/w/x1", "/w/x2"], model.Tabs.Select(tab => tab.Path));
        Assert.Equal("/w/x1", model.ArchivedOut?.Path);
        Assert.Equal(["/w/x1", "/w/x2"], model.ArchiveTabs.Select(tab => tab.Path));
        Assert.True(model.IsInArchive(Id(model, "/w/x2")));
        Assert.False(model.IsInArchive(Id(model, "/r/b")));
        Assert.Empty(model.WorktreeBoxes);
        Assert.Equal("/w/x1", SelectedPath(model));

        model.SetPinned(true, Id(model, "/w/x2"));
        Assert.Null(model.CreateGroup([Id(model, "/w/x2")]));
        Assert.All(model.ArchiveTabs, tab => Assert.False(tab.Pinned));
        Assert.All(model.ArchiveTabs, tab => Assert.Null(tab.GroupId));
    }

    // Ported from WindowModel.swift at 888c259: the normal tabs end at the first archived tab, not before the last tab.
    [Fact]
    public void NormalEndIsTheFirstArchivedIndex()
    {
        var model = new WindowTabs(PathFlavor.Posix, _ => true);
        ReadKeysAtOnce(model);
        model.OpenTab("/r/a");
        model.OpenTab("/w/x1");
        Assert.Equal(model.Tabs.Count, model.NormalEnd);
        Assert.Empty(model.ArchiveTabs);

        model = WithArchiveBox();
        Assert.Equal(2, model.NormalEnd);

        // A new tab goes before the archive's tabs.
        model.OpenTab("/r/c");
        Assert.Equal(["/r/a", "/r/b", "/r/c", "/w/x1", "/w/x2"], model.Tabs.Select(tab => tab.Path));
    }

    // The one "first archived index, else the count" rule (WindowModel.normalEnd at d4ecc67) the tab layouts share:
    // the first flagged tab, whatever follows it; the count when none is flagged or there are no tabs.
    [Fact]
    public void FirstArchivedIndexIsTheFirstFlaggedTabElseTheCount()
    {
        Assert.Equal(0, WindowTabs.FirstArchivedIndex([]));
        Assert.Equal(2, WindowTabs.FirstArchivedIndex([new WindowTabs.Tab("/a"), new WindowTabs.Tab("/b")]));
        Assert.Equal(1, WindowTabs.FirstArchivedIndex(
        [
            new WindowTabs.Tab("/a"), new WindowTabs.Tab("/b", Archived: true), new WindowTabs.Tab("/c"),
            new WindowTabs.Tab("/d", Archived: true),
        ]));
        Assert.Equal(0, WindowTabs.FirstArchivedIndex([new WindowTabs.Tab("/a", Archived: true)]));
    }

    // Ported from WindowModel.swift at 888c259: opening another archive entry stows the popped-out tab (not the last
    // tab) at the archive's front; the other tabs of its repo stay as normal tabs and the new entry is out, its repo read.
    [Fact]
    public void OpeningAnotherArchivedEntryPopsTheRightTab()
    {
        var model = WithArchiveBox();
        var asked = new List<string>();
        var read = model.RepoKeysNeeded!;
        model.RepoKeysNeeded = targets =>
        {
            asked.AddRange(targets.Select(target => target.Path));
            read(targets);
        };

        model.OpenArchived(0);

        Assert.Equal(["/w/x1"], model.ArchivedTabs.Select(entry => entry.Path));
        Assert.Equal("/r/y", model.ArchivedOut?.Path);
        Assert.Equal(["/r/a", "/r/b", "/w/x2", "/r/y"], model.Tabs.Select(tab => tab.Path));
        Assert.False(model.Tabs.Single(tab => tab.Path == "/w/x2").Archived);
        Assert.Equal(["/r/y"], model.ArchiveTabs.Select(tab => tab.Path));
        Assert.Equal(["/r/y"], asked);
        Assert.Equal("/r/y", model.Tabs.Single(tab => tab.Path == "/r/y").RepoKey);
        Assert.Equal("/r/y", SelectedPath(model));
    }

    // Ported from WindowModel.swift at 888c259: closing a selected tab inside the archive's tabs selects the next of
    // them, else the one before; Close Tabs to the Right leaves the archive's tabs.
    [Fact]
    public void ClosingInsideTheArchiveStaysInItAndCloseToTheRightKeepsIt()
    {
        var model = WithArchiveBox();
        model.OpenTab("/w/x3");
        Assert.Equal(["/r/a", "/r/b", "/w/x1", "/w/x2", "/w/x3"], model.Tabs.Select(tab => tab.Path));

        model.SelectTab(Id(model, "/w/x2"));
        Assert.True(model.CloseTab(Id(model, "/w/x2")));
        Assert.Equal("/w/x3", SelectedPath(model));

        Assert.True(model.CloseTab(Id(model, "/w/x3")));
        Assert.Equal("/w/x1", SelectedPath(model));

        model.OpenTab("/w/x4");
        model.SelectTab(Id(model, "/r/b"));
        model.CloseTabsAfter(Id(model, "/r/a"));
        Assert.Equal(["/r/a", "/w/x1", "/w/x4"], model.Tabs.Select(tab => tab.Path));
        Assert.Equal("/r/a", SelectedPath(model));
    }

    // Ported from WindowModel.swift at 888c259: a session saved with a normal tab selected and the popped-out tab
    // followed by its repo's other tab keeps it out, with that tab after it in the archive; the stowed entries stay in
    // the archive. Saved and restored again, it is the same.
    [Fact]
    public void RestoreKeepsThePoppedTabOutBeforeItsRepoTab()
    {
        SavedTab[] saved =
        [
            new("/r/a"), new("/w/x1", Archived: true), new("/w/x2"), new("/r/s", Archived: true),
        ];
        var keys = new Dictionary<string, string> { ["/w/x1"] = "W", ["/w/x2"] = "W", ["/r/a"] = "/r/a" };
        var model = new WindowTabs(PathFlavor.Posix, _ => true);

        model.Restore(saved, 0, new HashSet<string>(), repoKeys: keys);

        Assert.Equal(["/r/a", "/w/x1", "/w/x2"], model.Tabs.Select(tab => tab.Path));
        Assert.Equal("/w/x1", model.ArchivedOut?.Path);
        Assert.Equal(["/w/x1", "/w/x2"], model.ArchiveTabs.Select(tab => tab.Path));
        Assert.Equal("W", model.ArchivedOut?.RepoKey);
        Assert.Equal(["/r/s"], model.ArchivedTabs.Select(entry => entry.Path));
        Assert.Equal("/r/a", SelectedPath(model));

        var again = new WindowTabs(PathFlavor.Posix, _ => true);
        again.Restore(model.SavedTabs, model.SavedSelectedIndex, new HashSet<string>(), repoKeys: keys);
        Assert.Equal(["/r/a", "/w/x1", "/w/x2"], again.Tabs.Select(tab => tab.Path));
        Assert.Equal("/w/x1", again.ArchivedOut?.Path);
        Assert.Equal(["/r/s"], again.ArchivedTabs.Select(entry => entry.Path));
        Assert.Equal("/r/a", SelectedPath(again));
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

    // An open tab whose folder went shows "Repo not found" out of its worktree box, keeps what it saves, and opening
    // its folder again finds it. Ported from WindowModel.showFolderGone, WindowModel.swift at 76522de.
    [Fact]
    public void FolderGoneWhileOpenShowsMissingAndKeepsItsState()
    {
        var model = new WindowTabs(PathFlavor.Posix, _ => true);
        ReadKeysAtOnce(model);
        model.OpenTab("/w/main");
        model.OpenTab("/w/x1");
        var id = Id(model, "/w/x1");
        model.SetAlias("feature", id);

        model.ShowFolderGone(id);

        var gone = model.Tabs.Single(tab => tab.Id == id);
        Assert.Equal(
            (true, (string?)null, false, "feature"), (gone.IsMissing, gone.RepoKey, gone.IsLinkedWorktree, gone.Alias));
        Assert.Contains(model.SavedTabs, saved => saved is { Path: "/w/x1", Alias: "feature" });
        model.ShowFolderGone(id);
        Assert.Equal(gone, model.Tabs.Single(tab => tab.Id == id));

        model.OpenTab("/w/x1");

        var found = model.Tabs.Single(tab => tab.Id == id);
        Assert.Equal((false, "W", true), (found.IsMissing, found.RepoKey, found.IsLinkedWorktree));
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

    // Ported from WindowModel.swift at b290725: a repo's tabs share one icon.
    [Fact]
    public void IconSettersApplyToEveryTabOfTheRepo()
    {
        var model = new WindowTabs(PathFlavor.Posix, _ => true);
        ReadKeysAtOnce(model);
        foreach (var path in new[] { "/r/a", "/w/s", "/w/x1", "/w/x2", "/w/main" })
        {
            model.OpenTab(path);
        }

        // /w/s stowed in the archive, /w/x1 popped out with the other open tabs of its repo.
        model.ArchiveTab(Id(model, "/w/s"));
        model.ArchiveTab(Id(model, "/w/x1"));
        model.OpenArchived(0);
        Assert.Equal(["/w/x1", "/w/x2", "/w/main"], model.ArchiveTabs.Select(tab => tab.Path));
        Assert.Equal(["/w/s"], model.ArchivedTabs.Select(entry => entry.Path));

        model.SetEmoji("🔥", Id(model, "/w/x2"));
        model.SetIconColor(3, Id(model, "/w/main"));

        foreach (var path in new[] { "/w/x1", "/w/x2", "/w/main" })
        {
            var tab = model.Tabs.Single(each => each.Path == path);
            Assert.Equal(("🔥", (int?)3), (tab.Emoji, tab.IconColor));
        }

        var other = model.Tabs.Single(tab => tab.Path == "/r/a");
        Assert.Equal(((string?)null, (int?)null), (other.Emoji, other.IconColor));
        var stowed = Assert.Single(model.ArchivedTabs);
        Assert.Equal(((string?)null, (int?)null), (stowed.Mark, stowed.IconColor));

        // A tab whose repo is not read yet: just that tab.
        var unread = Open("/w/a", "/w/b");
        unread.SetEmoji("🙂", Id(unread, "/w/a"));
        Assert.Equal(["🙂", null], unread.Tabs.Select(tab => tab.Emoji));
    }

    [Fact]
    public void RepoKeysGiveATabWithoutIconItsPeersAndTheLinkedFlag()
    {
        var model = Open("/w/x1", "/w/main", "/w/x2", "/w/x3", "/r/a");
        model.SetEmoji("🔥", Id(model, "/w/main"));
        model.SetIconColor(5, Id(model, "/w/x2"));
        model.SetEmoji("🙂", Id(model, "/w/x3"));
        model.SetIconColor(2, Id(model, "/r/a"));

        // The worktree first, its main checkout after: the peer is found whatever their order.
        model.ApplyRepoKeys([
            (Id(model, "/w/x1"), "/w/x1", "W", true),
            (Id(model, "/w/main"), "/w/main", "W", false),
            (Id(model, "/w/x2"), "/w/x2", "W", true),
            (Id(model, "/w/x3"), "/w/x3", "W", true),
            (Id(model, "/r/a"), "/r/a", "/r/a", false),
        ]);

        WindowTabs.Tab At(string path) => model.Tabs.Single(tab => tab.Path == path);
        Assert.Equal(("🔥", (int?)null, true), (At("/w/x1").Emoji, At("/w/x1").IconColor, At("/w/x1").IsLinkedWorktree));
        Assert.Equal(("🔥", (int?)null, false), (At("/w/main").Emoji, At("/w/main").IconColor, At("/w/main").IsLinkedWorktree));
        // A tab with its own color keeps it.
        Assert.Equal(((string?)null, (int?)5, true), (At("/w/x2").Emoji, At("/w/x2").IconColor, At("/w/x2").IsLinkedWorktree));
        // A tab with its own emoji keeps it.
        Assert.Equal(("🙂", (int?)null), (At("/w/x3").Emoji, At("/w/x3").IconColor));
        Assert.Equal(((string?)null, (int?)2), (At("/r/a").Emoji, At("/r/a").IconColor));

        // A tab pointed elsewhere meanwhile keeps what it has.
        model.ApplyRepoKeys([(Id(model, "/w/main"), "/elsewhere", "W", true)]);
        Assert.False(At("/w/main").IsLinkedWorktree);

        // Locate points the tab at another folder: its flag goes with its key until they are read again.
        var x1 = Id(model, "/w/x1");
        Assert.True(model.Locate(x1, "/r/moved"));
        var located = model.Tabs.Single(tab => tab.Id == x1);
        Assert.Equal(((string?)null, false), (located.RepoKey, located.IsLinkedWorktree));
    }

    [Fact]
    public void AReopenedLinkedWorktreeTabIsReadForItsFlag()
    {
        var model = new WindowTabs(PathFlavor.Posix, _ => true);
        ReadKeysAtOnce(model);
        model.OpenTab("/w/main");
        model.OpenTab("/w/x1");
        model.OpenTab("/r/a");
        Assert.True(model.Tabs.Single(tab => tab.Path == "/w/x1").IsLinkedWorktree);

        model.CloseTab(Id(model, "/w/x1"));
        model.ReopenClosedTab();

        var reopened = model.Tabs.Single(tab => tab.Path == "/w/x1");
        Assert.Equal(("W", true), (reopened.RepoKey, reopened.IsLinkedWorktree));
    }

    [Fact]
    public void ATabOpenedFromItsRepoTakesItsIconAndIsReadForItsFlag()
    {
        var model = new WindowTabs(PathFlavor.Posix, _ => true);
        var requested = new List<string>();
        model.RepoKeysNeeded = targets =>
        {
            requested.AddRange(targets.Select(target => target.Path));
            model.ApplyRepoKeys(targets.Select(target => (target.Id, target.Path, (string?)"W", target.Path != "/w/main")));
        };
        model.OpenTab("/w/main");
        model.SetEmoji("🔥", Id(model, "/w/main"));
        model.SetIconColor(1, Id(model, "/w/main"));
        requested.Clear();

        model.OpenTab("/w/x1", Id(model, "/w/main"));

        var opened = model.Tabs.Single(tab => tab.Path == "/w/x1");
        Assert.Equal(("🔥", (int?)1, true), (opened.Emoji, opened.IconColor, opened.IsLinkedWorktree));
        Assert.Equal(["/w/x1"], requested);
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
            // A submodule's .git file points into modules/, a git dir with no commondir.
            Directory.CreateDirectory(Path.Combine(common, "modules", "sub"));
            var submodule = Path.Combine(main, "sub");
            Directory.CreateDirectory(submodule);
            File.WriteAllText(Path.Combine(submodule, ".git"), "gitdir: ../.git/modules/sub\n");

            var expected = PathFlavor.Host.Standardized(common);
            Assert.Equal(expected, RepoGroupKey.Of(main));
            Assert.Equal(expected, RepoGroupKey.Of(linked));
            Assert.Equal(expected, RepoGroupKey.Of(relative));
            Assert.Null(RepoGroupKey.Of(Path.Combine(root, "none")));
            Assert.NotNull(RepoGroupKey.Of(submodule));

            // Ported from TabGroups.swift at b290725: only a linked worktree is flagged.
            Assert.True(RepoGroupKey.IsLinkedWorktree(linked));
            Assert.True(RepoGroupKey.IsLinkedWorktree(relative));
            Assert.True(RepoGroupKey.IsLinkedWorktreeOfUserFolder(linked));
            Assert.False(RepoGroupKey.IsLinkedWorktree(main));
            Assert.False(RepoGroupKey.IsLinkedWorktree(submodule));
            Assert.False(RepoGroupKey.IsLinkedWorktreeOfUserFolder(submodule));
            Assert.False(RepoGroupKey.IsLinkedWorktree(Path.Combine(root, "none")));
            // The key and the flag from one walk agree with the calls that read each.
            Assert.Equal((expected, true), RepoGroupKey.KeyAndLink(linked));
            Assert.Equal((RepoGroupKey.Of(submodule), false), RepoGroupKey.KeyAndLink(submodule));
            Assert.Equal((RepoGroupKey.OfUserFolder(relative), true), RepoGroupKey.KeyAndLinkOfUserFolder(relative));
            Assert.Equal(((string?)null, false), RepoGroupKey.KeyAndLink(Path.Combine(root, "none")));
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
        Assert.True(RepoGroupKey.IsLinkedWorktree(copy.Repo("graph-wt")));
        Assert.False(RepoGroupKey.IsLinkedWorktree(copy.Repo("graph")));
    }

    // Security (any host, Windows rules): the linked worktree flag is read as the key is, with its UNC and device
    // refusals; a refused path is never flagged.
    [Theory]
    [InlineData(@"\\server\share\repo", null, null)]
    [InlineData(@"\\?\C:\repo", null, null)]
    [InlineData(@"C:\x\w", @"\\server\share\main\.git\worktrees\w", null)]
    [InlineData(@"C:\x\w", @"\\.\pipe\x", null)]
    [InlineData(@"C:\x\w", "C:/x/main/.git/worktrees/w", @"\\server\share\main\.git")]
    [InlineData(@"C:\x\w", "C:/x/main/.git/worktrees/w", "//server/share/main/.git")]
    public void LinkedWorktreeFlagKeepsTheKeysRefusals(string folder, string? gitdir, string? common)
    {
        var probed = new List<string>();
        var linked = RepoGroupKey.IsLinkedWorktree(folder, PathFlavor.Windows, Record(probed, false), path =>
        {
            probed.Add(path);
            return path switch
            {
                _ when path == folder + @"\.git" && gitdir is not null => $"gitdir: {gitdir}\n",
                @"C:\x\main\.git\worktrees\w\commondir" when common is not null => common + "\n",
                _ => null,
            };
        });

        Assert.False(linked);
        Assert.DoesNotContain(probed, path => PathFlavor.Windows.IsUncOrDevice(path));
    }

    [Fact]
    public void LinkedWorktreeFlagOnWindowsRules()
    {
        string? Read(string path) => path switch
        {
            @"C:\x\w\.git" => "gitdir: C:/x/main/.git/worktrees/w\r\n",
            @"C:\x\main\.git\worktrees\w\commondir" => "../..\n",
            @"C:\x\main\sub\.git" => "gitdir: ../.git/modules/sub\n",
            _ => null,
        };

        Assert.True(RepoGroupKey.IsLinkedWorktree(@"C:\x\w", PathFlavor.Windows, _ => false, Read));
        Assert.False(RepoGroupKey.IsLinkedWorktree(@"C:\x\main\sub", PathFlavor.Windows, _ => false, Read));
        Assert.False(RepoGroupKey.IsLinkedWorktree(
            @"C:\x\main", PathFlavor.Windows, path => path == @"C:\x\main\.git", Read));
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

    // Key feature (closeRemovedWorktreeTabs, WindowModel.swift 1136-1156 at 888c259): once a removed worktree's tabs
    // closed, Ctrl+Shift+T no longer reopens it, while another folder's closed tab (one with the same name in another
    // parent too) still comes back.
    [Fact]
    public void ForgetWorktreeDropsItsClosedTabs()
    {
        var model = Open("/r/main", "/r/wt", "/s/wt", "/r/other");
        model.CloseTab(Id(model, "/r/wt"));
        model.CloseTab(Id(model, "/s/wt"));
        model.CloseTab(Id(model, "/r/other"));

        model.ForgetWorktree("/r/wt");

        model.ReopenClosedTab();
        model.ReopenClosedTab();
        Assert.False(model.CanReopenClosedTab);
        Assert.Equal(["/r/main", "/r/other", "/s/wt"], model.Tabs.Select(tab => tab.Path!).Order(StringComparer.Ordinal));
    }

    // Key feature (closeRemovedWorktreeTabs, WindowModel.swift 1144-1146 at 888c259): the archive forgets a removed
    // worktree, also its popped-out tab, which its close has just stowed; another archived repo stays.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForgetWorktreeDropsItsArchiveEntry(bool poppedOut)
    {
        var model = Open("/r/main", "/r/wt", "/r/other");
        model.ArchiveTab(Id(model, "/r/wt"));
        model.ArchiveTab(Id(model, "/r/other"));
        if (poppedOut)
        {
            model.OpenArchived(model.ArchivedTabs.ToList().FindIndex(entry => entry.Path == "/r/wt"));
            Assert.Equal("/r/wt", model.ArchivedOut?.Path);
            model.CloseTab(Id(model, "/r/wt"));
        }

        model.ForgetWorktree("/r/wt");

        Assert.Equal(["/r/other"], model.ArchivedTabs.Select(entry => entry.Path));
        Assert.False(model.CanReopenClosedTab);
        Assert.Equal(["/r/main"], model.Tabs.Select(tab => tab.Path));
    }

    // Key feature (closeRemovedWorktreeTabs, WindowModel.swift 1148-1153 at 888c259): every closed group forgets a
    // removed worktree; one left with another repo tab stays with it, one left with no repo tab (a Welcome tab only)
    // goes.
    [Fact]
    public void ForgetWorktreeDropsItFromClosedGroups()
    {
        var model = Open("/r/main", "/r/wt", "/r/other");
        var shared = model.CreateGroup([Id(model, "/r/wt"), Id(model, "/r/other")])!.Value;
        model.SelectTab(Id(model, "/r/main"));
        model.CloseGroup(shared);
        model.OpenTab("/r/wt");
        model.OpenTab(null);
        var welcome = model.SelectedTabId!.Value;
        var alone = model.CreateGroup([Id(model, "/r/wt"), welcome])!.Value;
        model.SelectTab(Id(model, "/r/main"));
        model.CloseGroup(alone);
        Assert.Equal([alone, shared], model.ClosedGroups.Select(group => group.Id));

        model.ForgetWorktree("/r/wt");

        Assert.Equal([shared], model.ClosedGroups.Select(group => group.Id));
        Assert.Equal(["/r/other"], model.ClosedGroups[0].Tabs.Select(entry => entry.Path));
    }

    // Key feature (worktreeKey, WindowModel.swift 1158-1162 at 888c259): a path written through a linked parent folder
    // names the same worktree, either way round, before and after its folder is gone (only the parent's links are
    // read); a folder of the same name elsewhere does not.
    [Fact]
    public void ForgetWorktreeMatchesThroughALinkedParent()
    {
        var links = new Dictionary<string, string>(StringComparer.Ordinal) { ["/link"] = "/real" };
        var model = new WindowTabs(PathFlavor.Posix, _ => true, linkTarget: links.GetValueOrDefault);
        foreach (var path in new[] { "/main", "/real/wt", "/link/other", "/elsewhere/wt" })
        {
            model.OpenTab(path);
        }

        Assert.Equal([Id(model, "/real/wt")], model.WorktreeTabIds("/link/wt"));
        Assert.Equal([Id(model, "/link/other")], model.WorktreeTabIds("/real/other"));

        model.CloseTab(Id(model, "/real/wt"));
        model.CloseTab(Id(model, "/link/other"));
        model.ForgetWorktree("/link/wt");
        model.ForgetWorktree("/real/other");

        Assert.False(model.CanReopenClosedTab);
        Assert.Equal(["/main", "/elsewhere/wt"], model.Tabs.Select(tab => tab.Path));
    }

    // Key feature (UI rule: a click is never blocked on I/O): a removed worktree whose folder name no open tab, archive
    // entry, closed tab or closed group has is matched with no link read, so a Remove clicked in such a window reads
    // nothing on the UI thread; a folder of the same name elsewhere has the links read.
    [Fact]
    public void WorktreeMatchReadsNoLinkWithoutASameNamedFolder()
    {
        var probed = new List<string>();
        var model = new WindowTabs(PathFlavor.Posix, _ => true, linkTarget: Record<string?>(probed, null));
        foreach (var path in new[] { "/r/main", "/r/other", "/r/archived", "/r/closed", "/r/grouped" })
        {
            model.OpenTab(path);
        }

        model.ArchiveTab(Id(model, "/r/archived"));
        model.CloseTab(Id(model, "/r/closed"));
        var group = model.CreateGroup([Id(model, "/r/grouped")])!.Value;
        model.SelectTab(Id(model, "/r/main"));
        model.CloseGroup(group);

        Assert.Empty(model.WorktreeTabIds("/r/wt"));
        model.ForgetWorktree("/r/wt");
        Assert.Empty(probed);

        model.OpenTab("/s/wt");
        Assert.Empty(model.WorktreeTabIds("/r/wt"));
        Assert.NotEmpty(probed);
    }

    // Regression: a leftover demo tab in the saved session would make the next launch's gate see user state and mark the
    // onboarding done. The demo tab is never saved, and a selected demo saves the nearest other tab's index.
    [Fact]
    public void DemoTabIsNeverSavedAndASelectedDemoSavesTheNearestTab()
    {
        var model = Open("/r/a", "/r/b");
        model.SelectTab(Id(model, "/r/a"));

        model.OpenDemoTab("/s/demo-1/histq-demo");

        Assert.Equal("/s/demo-1/histq-demo", SelectedPath(model));
        Assert.Equal(["/r/a", "/r/b"], model.SavedTabs.Select(saved => saved.Path));
        Assert.Equal(1, model.SavedSelectedIndex);
    }

    private static Func<string, T> Record<T>(List<string> probed, T result) => path =>
    {
        probed.Add(path);
        return result;
    };
}
