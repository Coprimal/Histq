// The spotlight tour's stops, in order: what each one frames (SpotlightTarget, whose Mac id is the stop's id, as in
// -HistqOnboarding tour:graph), what its popover says, what it selects first on the demo tab (a sidebar tab, the WIP
// row, a commit: selections only, never a git write) and when the window's context leaves it out. The tour also skips a
// stop whose target has no rect once its prepare ran and the window laid out (OnboardingModel). Ported from
// App/Onboarding/TourStops.swift at dc864cb.
//
// Windows: Ctrl for Cmd and the keys the shortcut store shows; the popover has no icon chips or legend rows yet
// (SpotlightLayer), so the graph stop's text ends before the Mac's legend. A stop's prepare runs on the demo tab's
// RepoLayoutView through the Tour* members of the partial class at the end of this file.
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.Core;
using Rect = Windows.Foundation.Rect;

namespace Histq.App.Onboarding
{
    /// <summary>What decides which stops a tour has, read once when it starts (after the appearance picks were
    /// applied).</summary>
    /// <param name="Layout">The window's layout preset: Focus drops the sidebar's, the detail panel's and the WIP panel's
    /// stops.</param>
    /// <param name="TabPosition">Where the tabs show: the tab strip's stop on top, the vertical tabs' on the left.</param>
    /// <param name="ShowsAI">Settings › AI › Show AI features: the commit box's stop names Generate Message only when it
    /// shows.</param>
    /// <param name="HasWorkspace">The window is a workspace's, so the command bar shows the workspace menu; in an
    /// Untitled window it is hidden and the repository menu's stop says what a workspace is.</param>
    internal sealed record TourContext(LayoutPreset Layout, TabPosition TabPosition, bool ShowsAI, bool HasWorkspace);

    /// <summary>One stop of the tour: a target, its popover's copy and what to select before it shows.</summary>
    /// <param name="Prepare">Run on the demo tab's layout before the spotlight moves here, on Next, Back or a
    /// <c>tour:&lt;id&gt;</c> launch alike, so each stop sets the selection it needs itself. Selections only.</param>
    internal sealed record TourStop(
        SpotlightTarget Target, string Title, string Text, Action<RepoLayoutView>? Prepare = null)
    {
        /// <summary>The <c>-HistqOnboarding tour:&lt;id&gt;</c> id (the Mac's raw value).</summary>
        internal string Id => Target.Id();
    }

    /// <summary>What the onboarding's tour drives in its window (<see cref="WindowManager.StartOnboarding"/>): the
    /// spotlight, the stops for the window's context, the demo tab's layout while it is the selected tab, and where a
    /// target is now (<see cref="SpotlightTargets.RectOf"/>).</summary>
    internal sealed record TourHost(
        SpotlightLayer Spotlight, Func<IReadOnlyList<TourStop>> Stops, Func<RepoLayoutView?> DemoLayout,
        Func<SpotlightTarget, Rect?> RectOf);

    /// <summary>The tour's stops. UI thread (the texts read the shortcut store).</summary>
    internal static class TourStops
    {
        /// <summary>Every stop's target in tour order (the Mac's <c>order</c>), those a context leaves out too, so a
        /// <c>tour:&lt;id&gt;</c> launch for a left-out stop starts at the next one (<see cref="IndexOf"/>).</summary>
        internal static readonly IReadOnlyList<SpotlightTarget> Order =
        [
            SpotlightTarget.RepoMenu, SpotlightTarget.WorkspaceMenu, SpotlightTarget.BranchMenu, SpotlightTarget.Profile,
            SpotlightTarget.Sync, SpotlightTarget.BranchActions, SpotlightTarget.History, SpotlightTarget.TabStrip,
            SpotlightTarget.VerticalTabs, SpotlightTarget.SidebarRefs, SpotlightTarget.SidebarStashesWorktrees,
            SpotlightTarget.SidebarPRs, SpotlightTarget.Graph, SpotlightTarget.Detail, SpotlightTarget.WipRow,
            SpotlightTarget.Staging, SpotlightTarget.CommitBox, SpotlightTarget.Terminal, SpotlightTarget.Search,
        ];

        /// <summary>The stops for <paramref name="context"/>, in tour order; the key texts from
        /// <paramref name="shortcuts"/>.</summary>
        internal static IReadOnlyList<TourStop> Stops(TourContext context, ShortcutStore shortcuts) =>
            [.. Order.Select(target => Stop(target, context, shortcuts)).OfType<TourStop>()];

        /// <summary>Where the tour starts for a <c>tour:&lt;id&gt;</c> launch: the index in <paramref name="stops"/> of
        /// the stop <paramref name="id"/> names or, when the context left it out, of the first stop after it; 0 (the first
        /// stop) for an unknown id or when no stop follows.</summary>
        internal static int IndexOf(string id, IReadOnlyList<TourStop> stops)
        {
            if (!SpotlightTargets.TryParse(id, out SpotlightTarget target))
                return 0;
            int start = Order.ToList().IndexOf(target);
            if (start < 0)
                return 0;
            HashSet<SpotlightTarget> fromThere = [.. Order.Skip(start)];
            for (int index = 0; index < stops.Count; index++)
            {
                if (fromThere.Contains(stops[index].Target))
                    return index;
            }

            return 0;
        }

        /// <summary><paramref name="target"/>'s stop, or null when <paramref name="context"/> leaves it out: the
        /// workspace menu outside a workspace window, the tab strip or the vertical tabs (whichever does not show), and in
        /// Focus the sidebar's and the detail panel's stops (the WIP panel is the detail panel's).</summary>
        private static TourStop? Stop(SpotlightTarget target, TourContext context, ShortcutStore shortcuts)
        {
            bool sidePanels = context.Layout != LayoutPreset.Focus;
            bool left = context.TabPosition == TabPosition.Left;
            return target switch
            {
                SpotlightTarget.RepoMenu => RepoMenu(context.HasWorkspace),
                SpotlightTarget.WorkspaceMenu => context.HasWorkspace ? WorkspaceMenu : null,
                SpotlightTarget.BranchMenu => BranchMenu,
                SpotlightTarget.Profile => Profile,
                SpotlightTarget.Sync => Sync,
                SpotlightTarget.BranchActions => BranchActions,
                SpotlightTarget.History => History,
                SpotlightTarget.TabStrip => left ? null : Tabs(SpotlightTarget.TabStrip),
                SpotlightTarget.VerticalTabs => left ? Tabs(SpotlightTarget.VerticalTabs) : null,
                SpotlightTarget.SidebarRefs => sidePanels ? SidebarRefs : null,
                SpotlightTarget.SidebarStashesWorktrees => sidePanels ? SidebarStashesWorktrees : null,
                SpotlightTarget.SidebarPRs => sidePanels ? SidebarPRs : null,
                SpotlightTarget.Graph => Graph,
                SpotlightTarget.Detail => sidePanels ? Detail : null,
                SpotlightTarget.WipRow => WipRow,
                SpotlightTarget.Staging => sidePanels ? Staging : null,
                SpotlightTarget.CommitBox => sidePanels ? CommitBox(context.ShowsAI, shortcuts) : null,
                SpotlightTarget.Terminal => Terminal(shortcuts),
                SpotlightTarget.Search => Search(shortcuts),
                _ => null,
            };
        }

        // The command bar.

        private static TourStop RepoMenu(bool hasWorkspace) => new(
            SpotlightTarget.RepoMenu, "Repository",
            "The repository in this tab. Its menu switches tabs, opens a recent repository or another folder, and has "
            + "this repository's own commands."
            + (hasWorkspace ? "" : " File › Save Workspace As… keeps a window's tabs in a workspace file."));

        private static readonly TourStop WorkspaceMenu = new(
            SpotlightTarget.WorkspaceMenu, "Workspace",
            "This window's workspace: a file that keeps its tabs. Its menu reveals the file, saves a copy, closes it or "
            + "opens another workspace.");

        private static readonly TourStop BranchMenu = new(
            SpotlightTarget.BranchMenu, "Branch",
            "The branch checked out here. Pick another branch in its menu to check it out.");

        private static readonly TourStop Profile = new(
            SpotlightTarget.Profile, "Profile",
            "The tab's profile: the name and email its commits are made with, and its signing and SSH keys. Pick another "
            + "one here, or No Profile to use your own git config.");

        private static readonly TourStop Sync = new(
            SpotlightTarget.Sync, "Pull, Push and Fetch",
            "Pull updates the current branch, Push sends your commits, and Fetch reads every remote without changing your "
            + "branches. They need a remote, which this demo does not have.");

        private static readonly TourStop BranchActions = new(
            SpotlightTarget.BranchActions, "Create Branch, Stash and Pop",
            "Create Branch makes a new branch at the current commit, Stash puts every change aside, and Pop brings the "
            + "newest stash back.");

        private static readonly TourStop History = new(
            SpotlightTarget.History, "Undo and Redo",
            "Undo takes back the last local operation Histq ran in this repository, such as a commit or a discard, and "
            + "Redo puts it back. Ctrl+Z does the same in the graph.");

        // Made on each read, so they show the current keys.
        private static TourStop Terminal(ShortcutStore shortcuts) => new(
            SpotlightTarget.Terminal, "Terminal",
            shortcuts.Help(
                "Opens a terminal under the graph, in the repository's folder, with your own shell",
                ShortcutCommand.ToggleTerminal) + ".");

        private static TourStop Search(ShortcutStore shortcuts) => new(
            SpotlightTarget.Search, "Command Palette",
            shortcuts.Help("Opens the command palette", ShortcutCommand.CommandPalette)
            + ": type to find a command, a branch, a tab or a setting. Many settings change right there, without opening "
            + "Settings.");

        // The tabs and the sidebar.

        private static TourStop Tabs(SpotlightTarget target) => new(
            target, "Tabs",
            "Each repository opens in its own tab. Right-click a tab to set an icon, pin it, add it to a group, or archive "
            + "it: the archive button brings it back.");

        private static readonly TourStop SidebarRefs = new(
            SpotlightTarget.SidebarRefs, "Branches and Tags",
            "Your branches, and the tags on their own tab. Click one to jump to its commit, double-click to check it out. "
            + "Right-click a branch › Hide takes it out of the sidebar and the graph.",
            layout => layout.TourShowSidebarTab(SidebarTab.Branches));

        private static readonly TourStop SidebarStashesWorktrees = new(
            SpotlightTarget.SidebarStashesWorktrees, "Stashes and Worktrees",
            "Your stashes and the repository's worktrees. Double-click a worktree to open it in a tab. A repository with "
            + "submodules lists them here too.",
            layout => layout.TourShowSidebarTab(SidebarTab.Branches));

        private static readonly TourStop SidebarPRs = new(
            SpotlightTarget.SidebarPRs, "Pull Requests and Issues",
            "A GitHub repository's pull requests and issues, once your account is connected in Settings › Integrations. "
            + "This demo is not on GitHub, so the tab has none.",
            layout => layout.TourShowSidebarTab(SidebarTab.Prs));

        // The graph and the detail.

        private static readonly TourStop Graph = new(
            SpotlightTarget.Graph, "Commit Graph",
            "Every commit, with a colored lane for each line of work. Drag a branch's label onto another to merge or "
            + "rebase it; right-click for everything else.");

        private static readonly TourStop Detail = new(
            SpotlightTarget.Detail, "Commit Details",
            "The selected commit: its message, author and changed files. Click a file to see its diff; right-click it for "
            + "Blame and File History.",
            layout => layout.TourSelectHead());

        private static readonly TourStop WipRow = new(
            SpotlightTarget.WipRow, "Uncommitted Changes",
            "The changes you have not committed yet sit in the top row. Select it to stage and commit them.",
            layout => layout.TourSelectWip());

        private static readonly TourStop Staging = new(
            SpotlightTarget.Staging, "Unstaged and Staged",
            "Stage a file with its + button, or all of them with Stage All. Staged files move to the Staged card and go "
            + "into the next commit.",
            layout => layout.TourSelectWip());

        private static TourStop CommitBox(bool showsAI, ShortcutStore shortcuts) => new(
            SpotlightTarget.CommitBox, "Commit",
            "Write a summary, then Commit"
            + (shortcuts.Display(ShortcutCommand.Commit) is { } key ? $" or {key}" : "")
            + ". Amend changes the last commit instead."
            + (showsAI ? " Generate Message drafts one from the staged changes with your AI provider." : ""),
            layout => layout.TourSelectWip());
    }
}

namespace Histq.App.Repo
{
    /// <summary>What the onboarding tour's stops select on the demo tab (<see cref="Histq.App.Onboarding.TourStop.Prepare"/>):
    /// selections only, as a click makes them, never a git write.</summary>
    public sealed partial class RepoLayoutView
    {
        /// <summary>The graph's first data with its refs is in and its first selection made (the Mac's waitForDemo: refs
        /// and log loaded), so the default selection (SelectDefault, which waits for the status) never replaces a stop's
        /// own.</summary>
        internal bool TourDataLoaded => _graph.Data is { Refs: not null } && _graph.SelectedItem is not null;

        /// <summary>Shows the sidebar's <paramref name="tab"/> (Branches when it is hidden), as a click on its
        /// picker.</summary>
        internal void TourShowSidebarTab(SidebarTab tab) => _sidebar.ShowTab(tab);

        /// <summary>Selects the WIP row as a click does (its panel shows the Unstaged, Staged and Commit cards); nothing
        /// when the graph has none.</summary>
        internal void TourSelectWip() =>
            _graph.Select(new GraphItem(GraphItemKind.Wip, "wip"), _search.IsOpen ? _search.ActualHeight : 0);

        /// <summary>Selects HEAD's commit as a click does; nothing before the refs are read or when its row is not
        /// in.</summary>
        internal void TourSelectHead()
        {
            if (_graph.Data?.Refs?.Head.Commit is { } head)
                _graph.Select(new GraphItem(GraphItemKind.Commit, head), _search.IsOpen ? _search.ActualHeight : 0);
        }
    }
}
