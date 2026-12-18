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
// - The Mac's repo and ref menus are data (MenuEntry) it flattens into rows; Windows' are XAML menu items whose actions
//   are private to their menus, so only the operations with a shared handler are rows here: the open file's File
//   History / Blame (GraphMenus.FileTools' handler), and for every branch but the checked-out one "Merge <it> into
//   <current> (<choice>)" (RepoTabSession.MergeIntoCurrentAsync) and "Rebase <current> onto <it>"
//   (RefMenus.RebaseAsync), as the ref menus run them. The rest of the Mac's operations (the WIP, commit, stash, tag and
//   remote menus, a local branch's other items, Pull ▾ / Push ▾, the submodule menus) wait for a data form of those
//   menus.
// - Repository rows run the command bar's commands (Fetch, Pull, Push, Stash, Pop), Apply Patch…, Show in Explorer and
//   Optimize Repository… as their menu items do; Create Branch and Filter by Author… have no Windows row yet. Show /
//   Hide Terminal is View's item (M10 carry-over). Show Onboarding… runs Help's item (app-wide, Accelerators.Run).
using Histq.App.Repo;
using Histq.App.Settings;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.Core;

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
    private const string MergeGlyph = "";
    private const string EducationGlyph = "";

    /// <summary>A "Merge X into Y" submenu's choices as the palette names them (mergeChoices' palette titles,
    /// GraphMenus.swift 777-781 at d4ecc67).</summary>
    private static readonly (string Title, GitOperations.MergeMode Mode)[] MergeChoices =
    [
        ("fast-forward if possible", GitOperations.MergeMode.FastForward),
        ("fast-forward only", GitOperations.MergeMode.FastForwardOnly),
        ("always create a merge commit", GitOperations.MergeMode.NoFastForward),
    ];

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
        bool HasRows,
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
        Task<PaletteSnapshot> full = Task.Run(() => PaletteSnapshot.Of(Items(capture, int.MaxValue)));
        return (head, full);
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
            host?.View.HideStale == true, session?.OpenFile, session?.HasRows == true,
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
        if (c.Session is { } opSession && c.Host is { } opHost)
        {
            foreach (Row row in Operations(c, opSession, opHost))
                yield return row;
        }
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

    /// <summary>The open file's File History and Blame (none for an untracked file, a submodule or a conflict, no Blame
    /// for a deleted file), then for every branch but the checked-out one its merge into the checked-out branch (each
    /// mode) and the rebase of the checked-out branch onto it, as the ref menus run them.</summary>
    private static IEnumerable<Row> Operations(Capture c, RepoTabSession session, IRepoMenuHost host)
    {
        if (c.OpenFile is { IsConflict: false, File: { Kind: not FileChangeKind.Untracked, IsSubmodule: false } file } target)
        {
            // The revision the file menus give: none for a working tree file, a compare's head, else the commit.
            string? revision = target.Wip is not null ? null : target.Compare is { } compare ? compare.Head : target.Commit;
            string path = file.Path;
            string detail = $"File {file.Name}";
            bool enabled = c.HasRows && RepoPath.IsSafe(path);
            yield return new Row("File History", detail, PaletteSection.Operations, FileSearchModal.Glyph(FileSearchMode.History),
                enabled, () => session.SelectTool(new RepoTool.History(path, revision, Follow: false)));
            if (file.Kind != FileChangeKind.Deleted)
            {
                yield return new Row("Blame", detail, PaletteSection.Operations, FileSearchModal.Glyph(FileSearchMode.Blame),
                    enabled, () => session.SelectTool(new RepoTool.Blame(path, revision)));
            }
        }

        if (c.Refs is not { } refs || CurrentBranch(refs) is not { } current)
            yield break;
        bool integrate = !c.CheckingOut;
        foreach (LocalBranch branch in refs.LocalBranches)
        {
            if (string.Equals(branch.Name, current, StringComparison.Ordinal))
                continue;
            foreach (Row row in Integrate(
                         branch.Name, branch.RefName, $"Branch {branch.Name}", current, integrate, session, host))
                yield return row;
        }

        foreach (RemoteBranch branch in refs.RemoteBranches)
        {
            foreach (Row row in Integrate(
                         branch.Name, branch.RefName, $"Remote branch {branch.Name}", current, integrate, session, host))
                yield return row;
        }
    }

    /// <summary>"Merge &lt;name&gt; into &lt;current&gt; (&lt;choice&gt;)" for each merge mode and "Rebase &lt;current&gt;
    /// onto &lt;name&gt;": the ref menus' handlers (RefMenus.Integrate).</summary>
    private static IEnumerable<Row> Integrate(string name, string refName, string detail, string current, bool enabled,
        RepoTabSession session, IRepoMenuHost host)
    {
        foreach ((string choice, GitOperations.MergeMode mode) in MergeChoices)
        {
            yield return new Row($"Merge {name} into {current} ({choice})", detail, PaletteSection.Operations, MergeGlyph,
                enabled, () => _ = session.MergeIntoCurrentAsync(refName, name, current, mode));
        }

        yield return new Row($"Rebase {current} onto {name}", detail, PaletteSection.Operations, MergeGlyph, enabled,
            () => _ = RefMenus.RebaseAsync(host, refName, $"Rebase {current} onto {name}"));
    }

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
