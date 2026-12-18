// The command palette's rows for one window, copied when it opens (ported from PaletteCommands.swift at d4ecc67:
// snapshot 92-122, repository, checkouts, tabs 190, app 220, operations 289 with the open file's rows ~318): Undo / Redo
// and the repo commands, File History… / Blame… / Edit File…, "Checkout <branch>" for every local and remote branch, the
// window's tabs, the app commands with their live keys, the Settings pages, the tab position and the layout presets, the
// Settings switches and short choices (PaletteSettings), then the repo's operations. Every row runs the same handler as
// its menu item, key or button, so its confirmations, forms and enabled state are theirs.
//
// Windows:
// - What the rows need is captured on the UI thread in the opening's call (Capture: references to the data the tab
//   already holds, the enabled states the menus would show, the live keys' text, the settings rows from the catalog's
//   snapshot); the rows are then made from that capture alone (Rows), so the first PaletteModel.Limit rows are made in
//   the same call (they show in its first frame) and the whole snapshot on a worker, the first rows its prefix.
// - The Mac's repo and ref menus are data (MenuEntry) it flattens into rows; Windows' are XAML menus, built through
//   TabContextMenu.MenuActions' recording mode (item -> action) and flattened the same way (MenuRowsAsync): the working
//   tree's, the selected commit's, the open file's tools, each stash's, the checked-out branch's, every other branch's
//   Merge submenus and their other items, each remote branch's and tag's, then the Remotes menu, "Checkout ..." items
//   left out (the Checkout rows run the same flow). They are built on the UI thread after the opening's call (a few
//   items per turn), so the opening is not held and nothing builds them before a palette opens; the first
//   PaletteModel.Limit rows rarely need them (they come last, so a head is still a prefix), the whole snapshot waits for them.
// - Repository rows run the command bar's commands (Fetch, Pull, Push, Stash, Pop), Apply Patch…, Show in Explorer and
//   Optimize Repository… as their menu items do; Create Branch and Filter by Author… have no Windows row yet. Show /
//   Hide Terminal is View's item (M10 carry-over). Show Onboarding… runs Help's item (app-wide, Accelerators.Run).
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.App.Support;
using Histq.Core;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Palette;

internal static class PaletteCommands
{
    // Segoe Fluent Icons.
    private const string UndoGlyph = "";
    private const string RedoGlyph = "";
    private const string RepoGlyph = "";
    private const string BranchGlyph = "";
    private const string CloudGlyph = "";
    private const string HomeGlyph = "";
    private const string AddGlyph = "";
    private const string WindowGlyph = "";
    private const string WorkspaceGlyph = "";
    private const string LayoutGlyph = "";
    private const string TerminalGlyph = "";
    private const string EyeGlyph = "";
    private const string FileGlyph = "";
    private const string EducationGlyph = "";

    /// <summary>The palette's suffix of each <see cref="RefMenus.MergeChoices"/> choice, in its order (mergeChoices'
    /// palette titles, GraphMenus.swift 777-781 at d4ecc67).</summary>
    private static readonly string[] MergeSuffixes =
        ["fast-forward if possible", "fast-forward only", "always create a merge commit"];

    private const string WipGlyph = "\uE70F";
    private const string StashGlyph = "\uE7B8";
    private const string TagGlyph = "\uE8EC";
    private const string RemotesGlyph = "\uE774";

    /// <summary>The commands whose live key a row shows.</summary>
    private static readonly ShortcutCommand[] Keyed =
    [
        ShortcutCommand.FetchAll, ShortcutCommand.Pull, ShortcutCommand.Push, ShortcutCommand.Stash,
        ShortcutCommand.PopStash, ShortcutCommand.ApplyPatch, ShortcutCommand.ApplyClipboardPatch,
        ShortcutCommand.ShowInFinder, ShortcutCommand.NewTab, ShortcutCommand.Open, ShortcutCommand.NewWorkspace,
        ShortcutCommand.OpenWorkspace, ShortcutCommand.SaveWorkspaceAs, ShortcutCommand.CloseWorkspace,
        ShortcutCommand.ToggleTabPosition, ShortcutCommand.LayoutClassic, ShortcutCommand.LayoutStacked,
        ShortcutCommand.LayoutColumns, ShortcutCommand.LayoutFocus, ShortcutCommand.ResetLayout,
        ShortcutCommand.ToggleTerminal, ShortcutCommand.ShowOnboarding,
    ];

    /// <summary>One row before it has its id.</summary>
    private readonly record struct Row(
        string Title, string Detail, PaletteSection Section, string Glyph, bool Enabled, Action Run);

    private sealed record TabRow(Guid Id, string Title, string? Path);

    private sealed record MoveRow(MainWindow Destination, string Title, string? Refusal);

    /// <summary>What the rows are made from: captured on the UI thread, read on any thread (never changed).</summary>
    private sealed record Capture(
        MainWindow Window,
        WindowManager Manager,
        RepoTabSession? Session,
        IRepoMenuHost? Host,
        Refs? Refs,
        bool CheckingOut,
        HistoryAvailability Undo,
        HistoryAvailability Redo,
        IReadOnlyDictionary<ShortcutCommand, bool> RepoEnabled,
        bool CanApplyPatch,
        bool CanOptimize,
        bool ViewKnown,
        bool HiddenOrSolo,
        bool HideStale,
        FileTarget? OpenFile,
        IReadOnlyList<Row> Menus,
        IReadOnlyList<TabRow> Tabs,
        Guid? SelectedTab,
        WindowTabs.Tab? MovedTab,
        IReadOnlyList<MoveRow> Moves,
        bool InWorkspace,
        IReadOnlyList<string> RecentWorkspaces,
        TabPosition TabPosition,
        LayoutPreset Preset,
        bool TerminalShown,
        IReadOnlyDictionary<ShortcutCommand, string?> Keys,
        IReadOnlyList<PaletteSettings.Row> Settings);

    /// <summary>
    /// The rows of <paramref name="window"/> now: the first <see cref="PaletteModel.Limit"/> made in this call, the whole
    /// snapshot on a worker (its first rows the same ones). Repo rows only while a repo tab shows. UI thread.
    /// </summary>
    internal static (IReadOnlyList<PaletteItem> Head, Task<PaletteSnapshot> Full) Snapshot(MainWindow window)
    {
        Capture capture = CaptureOf(window);
        List<PaletteItem> head = Items(capture, PaletteModel.Limit);
        // The window's earlier build (its palette closed, or this one reopened over it) stops at its next turn.
        var source = new CancellationTokenSource();
        if (Builds.TryGetValue(window, out CancellationTokenSource? earlier))
            earlier.Cancel();
        Builds.AddOrUpdate(window, source);
        return (head, FullAsync(capture, source.Token));
    }

    /// <summary>Each window's latest snapshot build; the one before it is cancelled when a new one starts.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MainWindow, CancellationTokenSource> Builds = new();

    /// <summary>The whole snapshot: the menus' rows built on the UI thread first (<see cref="MenuRowsAsync"/>), then the
    /// rows made on a worker. Starts on the UI thread.</summary>
    private static async Task<PaletteSnapshot> FullAsync(Capture capture, CancellationToken token)
    {
        IReadOnlyList<Row> menus = await MenuRowsAsync(capture, token);
        Capture full = capture with { Menus = menus };
        return await Task.Run(() => PaletteSnapshot.Of(Items(full, int.MaxValue)));
    }

    private static List<PaletteItem> Items(Capture capture, int limit)
    {
        var items = new List<PaletteItem>();
        MainWindow window = capture.Window;
        foreach (Row row in Rows(capture))
        {
            if (items.Count >= limit)
                break;
            // No row runs while the window's onboarding runs: the palette is one of the commands it refuses
            // (Accelerators.Refused), and several rows act outside Accelerators.Run (the file search, the settings).
            Action run = row.Run;
            items.Add(new PaletteItem(items.Count, row.Title, row.Detail, row.Section, row.Glyph, row.Enabled, () =>
            {
                if (!Accelerators.IsOnboarding(window))
                    run();
            }));
        }

        return items;
    }

    /// <summary>The state the rows show, read as the menus read it when they open. UI thread.</summary>
    private static Capture CaptureOf(MainWindow window)
    {
        WindowManager manager = window.Manager;
        RepoTabSession? session = window.SelectedSession;
        IRepoMenuHost? host = session is null ? null : window.SelectedMenuHost;
        Microsoft.UI.Xaml.XamlRoot? root = window.Content?.XamlRoot;
        var repoEnabled = new Dictionary<ShortcutCommand, bool>();
        foreach (ShortcutCommand command in new[]
                 {
                     ShortcutCommand.Pull, ShortcutCommand.Push, ShortcutCommand.FetchAll, ShortcutCommand.Stash,
                     ShortcutCommand.PopStash,
                 })
            repoEnabled[command] = window.CommandBar.CanRunRepoCommand(command);
        var keys = new Dictionary<ShortcutCommand, string?>();
        foreach (ShortcutCommand command in Keyed)
            keys[command] = manager.Shortcuts.Display(command);

        WindowTabs tabs = window.Tabs;
        Guid? selected = tabs.SelectedTabId;
        WindowTabs.Tab? moved = tabs.SelectedIndex is { } index ? tabs.Tabs[index] : null;
        var moves = new List<MoveRow>();
        if (moved is { Archived: false, IsMissing: false })
        {
            foreach (MainWindow destination in manager.MoveDestinations(window))
                moves.Add(new MoveRow(destination, destination.MoveTitle, manager.MoveRefusal(moved.Id, window, destination)));
        }

        LogFilter? visibility = host?.Visibility;
        return new Capture(
            window, manager, session, host, session?.ShownRefs, session?.CheckingOut is not null,
            session is not null && root is not null ? session.Availability(false, root) : new HistoryAvailability(false, "Undo"),
            session is not null && root is not null ? session.Availability(true, root) : new HistoryAvailability(false, "Redo"),
            repoEnabled, Accelerators.CanApplyPatch(session), session is { HasRows: true, IsOptimizing: false },
            host?.ViewKnown == true,
            visibility is not null && (visibility.Hidden.Count > 0 || visibility.Solo.Count > 0),
            host?.View.HideStale == true, session?.OpenFile, [],
            [.. tabs.Tabs.Select(tab => new TabRow(tab.Id, tab.Title, tab.Path))], selected, moved, moves,
            window.Workspace is { IsClosing: false }, [.. manager.RecentWorkspaces.Paths],
            window.TabPosition, manager.CurrentLayoutPreset,
            selected is { } tab && window.Terminals.StateOf(tab) is { Shown: true, IsPending: false }, keys,
            PaletteSettings.Rows());
    }

    /// <summary>Every row, in the snapshot's order. Reads only <paramref name="c"/>: any thread.</summary>
    private static IEnumerable<Row> Rows(Capture c)
    {
        MainWindow window = c.Window;
        if (c.Session is { } session && c.Host is { } host)
        {
            foreach (Row row in Repository(c, session, host))
                yield return row;
            // A search of the tab's files; the pick opens its history or blame as File History and Blame do, or the
            // file editor.
            foreach (FileSearchMode mode in new[] { FileSearchMode.History, FileSearchMode.Blame, FileSearchMode.Edit })
            {
                yield return new Row(FileSearchModal.Title(mode) + "…", "Search the repo's files",
                    PaletteSection.Repository, FileSearchModal.Glyph(mode), true,
                    () => FileSearchModal.Show(window, session, mode));
            }

            foreach (Row row in Checkouts(c, host))
                yield return row;
        }

        foreach (Row row in Tabs(c))
            yield return row;
        foreach (Row row in App(c))
            yield return row;
        foreach (PaletteSettings.Row row in c.Settings)
            yield return new Row(row.Title, row.Detail, PaletteSection.Settings, row.Glyph, true, () => PaletteSettings.Apply(row));
        foreach (Row row in c.Menus)
            yield return row;
    }

    /// <summary>Undo and Redo (enabled as Edit's items, the journal's next entry as the detail), the command bar's repo
    /// commands (enabled as their buttons), Apply Patch… and Apply Patch from Clipboard, Show in Explorer, Optimize
    /// Repository… (off while one runs), then Show All
    /// Branches and Hide / Show Stale Branches (the Local card's menu).</summary>
    private static IEnumerable<Row> Repository(Capture c, RepoTabSession session, IRepoMenuHost host)
    {
        MainWindow window = c.Window;
        yield return new Row("Undo", c.Undo.ToolTip, PaletteSection.Repository, UndoGlyph, c.Undo.IsEnabled,
            () => Accelerators.Run(AppCommand.Undo, window));
        yield return new Row("Redo", c.Redo.ToolTip, PaletteSection.Repository, RedoGlyph, c.Redo.IsEnabled,
            () => Accelerators.Run(AppCommand.Redo, window));
        foreach ((ShortcutCommand command, string title, string glyph) in new[]
                 {
                     (ShortcutCommand.Pull, "Pull", ""), (ShortcutCommand.Push, "Push", ""),
                     (ShortcutCommand.FetchAll, "Fetch", ""), (ShortcutCommand.Stash, "Stash", ""),
                     (ShortcutCommand.PopStash, "Pop", ""),
                 })
        {
            yield return new Row(title, Menu(c, "Repository", command), PaletteSection.Repository, glyph,
                c.RepoEnabled[command], () => window.CommandBar.RunRepoCommand(command));
        }

        foreach (ShortcutCommand command in new[] { ShortcutCommand.ApplyPatch, ShortcutCommand.ApplyClipboardPatch })
        {
            yield return new Row(command.Title, Menu(c, "File", command), PaletteSection.Repository, FileGlyph,
                c.CanApplyPatch, () => Accelerators.Run(command, window));
        }

        yield return new Row(ShortcutCommand.ShowInFinder.Title, Menu(c, "Repository", ShortcutCommand.ShowInFinder),
            PaletteSection.Repository, RepoGlyph, true, () => Accelerators.Run(ShortcutCommand.ShowInFinder, window));
        // The command bar's repo menu item (RepoMenus.repository, GraphMenus.swift 1155-1172 at d4ecc67): its confirm,
        // off while one runs.
        yield return new Row("Optimize Repository…", "Repository", PaletteSection.Repository, RepoGlyph, c.CanOptimize,
            () => window.CommandBar.OptimizeRepository(session));
        yield return new Row("Show All Branches", "Graph", PaletteSection.Repository, EyeGlyph,
            c.ViewKnown && c.HiddenOrSolo, host.ShowAll);
        bool hideStale = c.HideStale;
        yield return new Row(hideStale ? "Show Stale Branches" : "Hide Stale Branches", "Graph › Older than 90 days",
            PaletteSection.Repository, EyeGlyph, c.ViewKnown, () => host.SetHideStale(!hideStale));
    }

    /// <summary>Every local branch but the checked-out one, then every remote branch, checked out as the sidebar's
    /// Checkout does (<see cref="CheckoutFlow.Start"/>). Disabled while a checkout runs.</summary>
    private static IEnumerable<Row> Checkouts(Capture c, IRepoMenuHost host)
    {
        if (c.Refs is not { } refs)
            yield break;
        string? current = CurrentBranch(refs);
        bool enabled = !c.CheckingOut;
        foreach (LocalBranch branch in refs.LocalBranches)
        {
            if (string.Equals(branch.Name, current, StringComparison.Ordinal))
                continue;
            string refName = "refs/heads/" + branch.Name;
            yield return new Row($"Checkout {branch.Name}", "Local branch", PaletteSection.Checkout, BranchGlyph, enabled,
                () => CheckoutFlow.Start(host, refName));
        }

        foreach (RemoteBranch branch in refs.RemoteBranches)
        {
            string refName = "refs/remotes/" + branch.Name;
            yield return new Row($"Checkout {branch.Name}", "Remote branch", PaletteSection.Checkout, CloudGlyph, enabled,
                () => CheckoutFlow.Start(host, refName));
        }
    }

    /// <summary>The window's other tabs (selected as a click on them), New Tab, then Move Tab to Window: … for the
    /// selected tab and each other window (the tab menu's, refused with its reason).</summary>
    private static IEnumerable<Row> Tabs(Capture c)
    {
        MainWindow window = c.Window;
        foreach (TabRow tab in c.Tabs)
        {
            if (tab.Id == c.SelectedTab)
                continue;
            Guid id = tab.Id;
            yield return new Row($"Switch to tab {tab.Title}", tab.Path ?? "Welcome", PaletteSection.Tabs,
                tab.Path is null ? HomeGlyph : RepoGlyph, true, () => window.Apply(model => model.SelectTab(id)));
        }

        yield return new Row("New Tab", c.Keys[ShortcutCommand.NewTab] ?? "File › New Tab", PaletteSection.Tabs, AddGlyph,
            true, () => Accelerators.Run(ShortcutCommand.NewTab, window));
        if (c.MovedTab is not { } moved)
            yield break;
        foreach (MoveRow move in c.Moves)
        {
            MainWindow destination = move.Destination;
            yield return new Row($"Move Tab to Window: {move.Title}", move.Refusal ?? $"Tab {moved.Title}",
                PaletteSection.Tabs, WindowGlyph, move.Refusal is null,
                () => _ = c.Manager.TryMoveTabAsync(moved.Id, window, destination));
        }
    }

    /// <summary>Open Repository…, File's workspace commands (Close Workspace only in a workspace window) and the recent
    /// workspaces, the Settings pages, the tab position, the layout presets, Reset Layout, Show / Hide Terminal, then
    /// Show Onboarding….</summary>
    private static IEnumerable<Row> App(Capture c)
    {
        MainWindow window = c.Window;
        WindowManager manager = c.Manager;
        yield return new Row("Open Repository…", c.Keys[ShortcutCommand.Open] ?? "File › Open…", PaletteSection.App,
            RepoGlyph, true, () => Accelerators.Run(ShortcutCommand.Open, window));
        var workspaceRows = new List<ShortcutCommand>
        {
            ShortcutCommand.NewWorkspace, ShortcutCommand.OpenWorkspace, ShortcutCommand.SaveWorkspaceAs,
        };
        if (c.InWorkspace)
            workspaceRows.Add(ShortcutCommand.CloseWorkspace);
        foreach (ShortcutCommand command in workspaceRows)
        {
            yield return new Row(command.Title, Menu(c, "File", command), PaletteSection.App, WorkspaceGlyph, true,
                () => Accelerators.Run(command, window));
        }

        foreach (string path in c.RecentWorkspaces)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(PathFlavor.Host.LastComponent(path));
            yield return new Row($"Open Workspace: {name}", path, PaletteSection.App, WorkspaceGlyph, true,
                () => manager.OpenWorkspace(path, window));
        }

        foreach (SettingsPane pane in SettingsPanes.All)
        {
            string id = pane.Id;
            yield return new Row($"Settings › {pane.Title}", "Settings", PaletteSection.App, pane.Glyph, true,
                () => manager.OpenSettings(id));
        }

        // View › Move Tabs to the Left / Top: the same setter; every window follows it live.
        bool onLeft = c.TabPosition == TabPosition.Left;
        yield return new Row(onLeft ? "Move Tabs to the Top" : "Move Tabs to the Left",
            Menu(c, "Appearance › Tab position", ShortcutCommand.ToggleTabPosition, titled: false), PaletteSection.App,
            LayoutGlyph, true, () => manager.SetTabPosition(onLeft ? TabPosition.Top : TabPosition.Left));
        // View's layout presets: Focus again leaves Focus.
        foreach ((LayoutPreset preset, ShortcutCommand command) in new[]
                 {
                     (LayoutPreset.Classic, ShortcutCommand.LayoutClassic),
                     (LayoutPreset.Stacked, ShortcutCommand.LayoutStacked),
                     (LayoutPreset.Columns, ShortcutCommand.LayoutColumns),
                     (LayoutPreset.Focus, ShortcutCommand.LayoutFocus),
                 })
        {
            string title = preset == LayoutPreset.Focus && c.Preset == LayoutPreset.Focus
                ? "Leave Focus Layout"
                : $"{preset} Layout";
            string detail = Menu(c, "View › Layout", command, titled: false);
            yield return new Row(title, c.Preset == preset ? detail + " (current)" : detail, PaletteSection.App,
                LayoutGlyph, true, () => manager.SetLayoutPreset(preset));
        }

        yield return new Row("Reset Layout", Menu(c, "View", ShortcutCommand.ResetLayout), PaletteSection.App,
            LayoutGlyph, true, manager.ResetLayout);
        // View › Show / Hide Terminal (M10 carry-over): nothing on a Welcome tab.
        yield return new Row(c.TerminalShown ? "Hide Terminal" : "Show Terminal",
            Menu(c, "View", ShortcutCommand.ToggleTerminal), PaletteSection.App, TerminalGlyph, c.Session is not null,
            () => Accelerators.Run(ShortcutCommand.ToggleTerminal, window));
        // Help › Show Onboarding… (PaletteCommands.swift 276-280 at dc864cb): the palette closes before the row runs.
        yield return new Row(ShortcutCommand.ShowOnboarding.Title, Menu(c, "Help", ShortcutCommand.ShowOnboarding),
            PaletteSection.App, EducationGlyph, true, () => Accelerators.Run(ShortcutCommand.ShowOnboarding, window));
    }

    /// <summary>The repo's context menus as rows (RepoMenus in PaletteCommands.swift operations, 322-369 at d4ecc67), in the
    /// Mac's order: the working tree's (when it has changes), the selected commit's, the open file's tools, each
    /// stash's, the checked-out branch's, every other branch's, each remote branch's and tag's, then the Remotes menu.
    /// Each menu is built through a recording <see cref="TabContextMenu.MenuActions"/>; the commit's ref submenus (each
    /// ref has its own rows) and every "Checkout ..." item but the detached one are left out, and of another branch's
    /// submenus only the Merge choices are listed. UI thread; a few menus per turn, so a long list of refs holds it no
    /// longer than a frame or two.</summary>
    private static async Task<IReadOnlyList<Row>> MenuRowsAsync(Capture c, CancellationToken token)
    {
        // The opening's call returns first.
        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        await YieldAsync(dispatcher, token);
        var rows = new List<Row>();
        if (c.Session is not { } session || c.Host is not { } host)
            return rows;
        int built = 0;

        void Add(Func<TabContextMenu.MenuActions, IEnumerable<MenuFlyoutItemBase>> fill, string detail, string glyph,
            Func<string, bool>? skip = null, bool mergeOnly = false)
        {
            try
            {
                var actions = TabContextMenu.MenuActions.Recording();
                Flatten(fill(actions), actions.Recorded, detail, glyph, "", skip, mergeOnly, rows);
            }
            catch (Exception error)
            {
                CrashLog.Recovered("Palette rows (a menu not listed)", error);
            }
        }

        var layout = host as RepoLayoutView;
        if (layout?.PaletteMenuInputs is { } graph)
        {
            GraphData data = graph.Data;
            if (session.ShownStatus is { Entries.Count: > 0 })
            {
                var wip = new GraphItem(GraphItemKind.Wip, "wip");
                Add(actions => GraphMenus.Wip(wip, data, [wip], graph.Compare, graph.DiscardAll, host, actions), "Working tree",
                    WipGlyph);
            }

            if (graph.Selected is { Kind: GraphItemKind.Commit } commit)
            {
                HashSet<string> refMenus = RefMenuTitles(c.Refs);
                Add(actions => GraphMenus.Commit(commit.Id, data, host, actions, [commit], graph.Compare),
                    $"Commit {commit.Id[..Math.Min(7, commit.Id.Length)]}", RepoGlyph,
                    title => refMenus.Contains(title)
                        || (IsCheckout(title) && !title.EndsWith("(Detached)…", StringComparison.Ordinal)));
            }
        }

        // The open file's File History and Blame (none for an untracked file, a submodule or a conflict, no Blame for a
        // deleted file or an image).
        if (c.OpenFile is { IsConflict: false, File: { Kind: not FileChangeKind.Untracked, IsSubmodule: false } file } target)
        {
            // The revision the file menus give: none for a working tree file, a compare's head, else the commit.
            string? revision = target.Wip is not null ? null : target.Compare is { } compare ? compare.Head : target.Commit;
            bool blame = file.Kind != FileChangeKind.Deleted && !ImageSniff.IsImagePath(file.Path);
            Add(actions => GraphMenus.FileTools(file.Path, revision, blame, host, actions), $"File {file.Name}",
                FileSearchModal.Glyph(FileSearchMode.History));
        }

        if (layout?.PaletteMenuInputs is { } stashInputs)
        {
            IReadOnlyList<Stash> stashes = stashInputs.Data.Snapshot.Stashes;
            foreach (Stash stash in stashes)
            {
                Add(actions => GraphMenus.StashRow(stash.Hash, stashes, host, actions),
                    $"Stash {stash.Selector} {stash.Message}", StashGlyph);
                if (++built % MenusPerTurn == 0)
                    await YieldAsync(dispatcher, token);
            }
        }

        if (c.Refs is not { } refs)
            return rows;
        string? current = CurrentBranch(refs);
        int refMenuCount = 0;
        if (current is not null)
        {
            refMenuCount++;
            Add(actions => RefMenus.Ref(SidebarRowKind.Local, current, host, actions), $"Branch {current}", BranchGlyph,
                IsCheckout);
        }

        foreach (LocalBranch branch in refs.LocalBranches)
        {
            if (string.Equals(branch.Name, current, StringComparison.Ordinal))
                continue;
            if (refMenuCount++ >= MaxRefMenus)
                break;
            Add(actions => RefMenus.Ref(SidebarRowKind.Local, branch.Name, host, actions), $"Branch {branch.Name}",
                BranchGlyph, IsCheckout, mergeOnly: true);
            if (++built % MenusPerTurn == 0)
                await YieldAsync(dispatcher, token);
        }

        foreach (RemoteBranch branch in refs.RemoteBranches)
        {
            if (refMenuCount++ >= MaxRefMenus)
                break;
            Add(actions => RefMenus.Ref(SidebarRowKind.Remote, branch.Name, host, actions),
                $"Remote branch {branch.Name}", CloudGlyph, IsCheckout);
            if (++built % MenusPerTurn == 0)
                await YieldAsync(dispatcher, token);
        }

        foreach (TagRef tag in refs.Tags)
        {
            if (refMenuCount++ >= MaxRefMenus)
                break;
            Add(actions => RefMenus.Ref(SidebarRowKind.Tag, tag.Name, host, actions), $"Tag {tag.Name}", TagGlyph);
            if (++built % MenusPerTurn == 0)
                await YieldAsync(dispatcher, token);
        }

        Add(actions => SidebarView.Remotes(host, actions), "Remotes", RemotesGlyph);
        return rows;
    }

    /// <summary>Gives the UI thread's lower-priority work (layout, drawing, input) its turn: a chain of Normal-priority
    /// continuations (Task.Yield) would run ahead of it, and hold the frames back until the last menu is built.</summary>
    private static Task YieldAsync(Microsoft.UI.Dispatching.DispatcherQueue? dispatcher, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (dispatcher is null)
            return Task.Delay(1);
        var done = new TaskCompletionSource();
        if (!dispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => done.SetResult()))
            done.SetResult();
        return done.Task;
    }

    /// <summary>How many refs get their own menu's rows (local branches first, then remote branches, then tags). Every ref
    /// stays in the palette through its "Checkout ..." row; a repo with more refs than this (the 7,500-ref fixture made
    /// 85,000 rows, whose ranking held the UI thread in garbage collections) loses only the rest's other operations.
    /// </summary>
    internal const int MaxRefMenus = 1500;

    /// <summary>How many menus are built before the UI thread gets a turn.</summary>
    private const int MenusPerTurn = 8;

    private static bool IsCheckout(string title) => title.StartsWith("Checkout ", StringComparison.Ordinal);

    /// <summary>The titles of the commit menu's ref submenus (GraphMenus.RefSubmenu): one per ref.</summary>
    private static HashSet<string> RefMenuTitles(Refs? refs)
    {
        var titles = new HashSet<string>(StringComparer.Ordinal);
        if (refs is null)
            return titles;
        foreach (LocalBranch branch in refs.LocalBranches)
            titles.Add("Branch " + DisplayText.Sanitize(branch.Name));
        foreach (RemoteBranch branch in refs.RemoteBranches)
            titles.Add("Remote Branch " + DisplayText.Sanitize(branch.Name));
        foreach (TagRef tag in refs.Tags)
            titles.Add("Tag " + DisplayText.Sanitize(tag.Name));
        return titles;
    }

    /// <summary>A menu's recorded items as rows (PaletteSnapshot.add(_:detail:...) in PaletteCommands.swift 55-85 at
    /// d4ecc67): separators dropped, a submenu's items titled "Submenu › Item" (the whole submenu left out when
    /// <paramref name="mergeOnly"/> and it is not a Merge one), a "Merge X into Y" submenu's as "Merge X into Y
    /// (fast-forward only)", items whose title <paramref name="skip"/> accepts left out with their submenus.</summary>
    private static void Flatten(
        IEnumerable<MenuFlyoutItemBase> items, IReadOnlyDictionary<MenuFlyoutItemBase, Action> recorded, string detail,
        string glyph, string prefix, Func<string, bool>? skip, bool mergeOnly, List<Row> rows)
    {
        foreach (MenuFlyoutItemBase item in items)
        {
            switch (item)
            {
                case MenuFlyoutSubItem submenu when skip?.Invoke(submenu.Text) != true:
                    bool merge = IsMergeSubmenu(submenu.Text);
                    if (mergeOnly && !merge)
                        break;
                    if (!merge)
                    {
                        Flatten(submenu.Items, recorded, detail, glyph, prefix + submenu.Text + " › ", skip, false, rows);
                        break;
                    }

                    foreach (MenuFlyoutItemBase child in submenu.Items)
                    {
                        if (child is not MenuFlyoutItem choice || !recorded.TryGetValue(choice, out Action? run))
                            continue;
                        int index = Array.FindIndex(RefMenus.MergeChoices, each => each.Title == choice.Text);
                        string suffix = index >= 0 ? MergeSuffixes[index] : choice.Text;
                        rows.Add(new Row($"{prefix}{submenu.Text} ({suffix})", detail, PaletteSection.Operations, glyph,
                            choice.IsEnabled, run));
                    }

                    break;
                case MenuFlyoutItem entry when skip?.Invoke(entry.Text) != true && recorded.TryGetValue(entry, out Action? action):
                    rows.Add(new Row(prefix + entry.Text, detail, PaletteSection.Operations, glyph, entry.IsEnabled, action));
                    break;
            }
        }
    }

    /// <summary>Whether a menu title is a "Merge X into Y" submenu's (RepoMenus.isMergeSubmenu).</summary>
    private static bool IsMergeSubmenu(string title) =>
        title.StartsWith("Merge ", StringComparison.Ordinal) && title.Contains(" into ", StringComparison.Ordinal);

    /// <summary>The checked-out branch's short name; null on a detached or unborn HEAD.</summary>
    private static string? CurrentBranch(Refs refs) => refs.Head is Head.Branch head ? head.Name : null;

    /// <summary>"&lt;menu&gt; › &lt;command title&gt; Ctrl+L" (the live key, when the command has one); without
    /// <paramref name="titled"/>, "&lt;menu&gt; Ctrl+1".</summary>
    private static string Menu(Capture c, string menu, ShortcutCommand command, bool titled = true)
    {
        string text = titled ? $"{menu} › {command.Title}" : menu;
        return c.Keys.TryGetValue(command, out string? key) && key is not null ? $"{text} {key}" : text;
    }
}
