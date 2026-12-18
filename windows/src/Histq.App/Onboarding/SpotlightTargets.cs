// What the onboarding tour's spotlight can frame (SpotlightTarget) and where each one is now (SpotlightTargets.RectOf),
// ported from App/Onboarding/SpotlightTargets.swift at dc864cb. Rects are in the window root's coordinates (RootGrid, the
// space the spotlight layer draws in), read when asked through TransformToVisual: x:Name lookups stop at each
// UserControl's namescope, so every owning view hands out its own parts (CommandBar.SpotlightItem,
// RepoLayoutView.SpotlightParts, SidebarView.SpotlightParts, WipPanel.SpotlightParts), and the graph's WIP row, drawn on
// a canvas, comes from a rect provider (GraphCanvas.RowRect). A target is null when it is not shown: a hidden command bar
// item (left out of the row), a collapsed panel, another tab's layout, a card not in its stack, a row scrolled away. The
// title bar's tab strip is framed by its band (the caption buttons and drag areas are never targets).
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Rect = Windows.Foundation.Rect;

namespace Histq.App.Onboarding
{
    /// <summary>
    /// A part of the window a spotlight can frame: the command bar's items, then the content's areas. Each case's id
    /// (<see cref="SpotlightTargets.Id"/>) is the Mac's raw value, as in <c>-HistqOnboarding tour:graph</c>.
    /// </summary>
    internal enum SpotlightTarget
    {
        // The command bar (CommandBar.SpotlightItem).
        WorkspaceMenu,
        RepoMenu,
        BranchMenu,
        Profile,

        /// <summary>Undo / Redo, the whole capsule.</summary>
        History,

        /// <summary>Pull, Push and Fetch together.</summary>
        Sync,

        /// <summary>Create Branch / Stash / Pop, the whole capsule.</summary>
        BranchActions,

        /// <summary>The command bar's Terminal toggle.</summary>
        Terminal,

        /// <summary>The command bar's Command Palette button.</summary>
        Search,

        // The tabs and the selected repo tab's content.
        TabStrip,
        VerticalTabs,
        SidebarRefs,
        SidebarStashesWorktrees,
        SidebarPRs,
        Graph,
        WipRow,
        Detail,
        CommitBox,
        Staging,

        /// <summary>The tab's terminal drawer; no stop frames it (as on the Mac).</summary>
        TerminalDrawer,
    }

    /// <summary>The targets' ids and where each one is in a window. UI thread.</summary>
    internal static class SpotlightTargets
    {
        private static readonly Dictionary<string, SpotlightTarget> ById =
            Enum.GetValues<SpotlightTarget>().ToDictionary(Id, StringComparer.Ordinal);

        /// <summary>The Mac's raw value of <paramref name="target"/> (<c>wipRow</c>, <c>sidebarPRs</c>): its case name
        /// with a lowercase first letter.</summary>
        internal static string Id(this SpotlightTarget target)
        {
            string name = target.ToString();
            return string.Concat(char.ToLowerInvariant(name[0]).ToString(), name[1..]);
        }

        /// <summary>The target whose Mac id is exactly <paramref name="id"/> (case-sensitive, as the Mac's
        /// <c>SpotlightTarget(rawValue:)</c>); false for any other text.</summary>
        internal static bool TryParse(string id, out SpotlightTarget target) => ById.TryGetValue(id, out target);

        /// <summary>
        /// Where <paramref name="target"/> is now in <paramref name="window"/>'s root coordinates: the union of its shown
        /// parts, the WIP row cut to the graph's viewport; null when nothing of it is shown. A disabled part (the command
        /// bar during the onboarding) still counts: only its layout is read.
        /// </summary>
        internal static Rect? RectOf(SpotlightTarget target, MainWindow window)
        {
            if (window.Content is not UIElement root)
                return null;
            switch (target)
            {
                case SpotlightTarget.TabStrip:
                    return BoundsOf([window.SpotlightTitleBar.TabStrip], root);
                case SpotlightTarget.VerticalTabs:
                    return BoundsOf([window.SpotlightVerticalTabs], root);
                case SpotlightTarget.WipRow:
                    return WipRowRect(window, root);
            }

            if (window.CommandBar.SpotlightItem(target) is { } item)
                return BoundsOf([item], root);
            // Only the selected tab's layout: a kept tab's stays mounted, Collapsed.
            return window.SelectedMenuHost is RepoLayoutView layout ? BoundsOf(layout.SpotlightParts(target), root) : null;
        }

        /// <summary>The selected tab's WIP row, as its graph draws it, in root coordinates; null without one on
        /// screen.</summary>
        private static Rect? WipRowRect(MainWindow window, UIElement root)
        {
            if (window.SelectedMenuHost is not RepoLayoutView layout || layout.SpotlightWipRow is not { } wip)
                return null;
            return IsShown(wip.Canvas, root) ? wip.Canvas.TransformToVisual(root).TransformBounds(wip.Row) : null;
        }

        /// <summary>The union of <paramref name="parts"/>' shown ones in <paramref name="root"/>'s coordinates; null when
        /// none is shown.</summary>
        private static Rect? BoundsOf(IEnumerable<FrameworkElement> parts, UIElement root)
        {
            Rect? union = null;
            foreach (FrameworkElement part in parts)
            {
                if (!IsShown(part, root))
                    continue;
                Rect rect = part.TransformToVisual(root)
                    .TransformBounds(new Rect(0, 0, part.ActualWidth, part.ActualHeight));
                union = union is not { } shown ? rect : Union(shown, rect);
            }

            return union;
        }

        /// <summary><paramref name="element"/> is in <paramref name="root"/>'s tree with a size, and neither it nor an
        /// ancestor is Collapsed (a collapsed element's ActualWidth may be stale, and a detached one, such as a hidden
        /// command bar unit, cannot be transformed).</summary>
        private static bool IsShown(FrameworkElement element, UIElement root)
        {
            if (element.ActualWidth <= 0 || element.ActualHeight <= 0)
                return false;
            for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is UIElement { Visibility: not Visibility.Visible })
                    return false;
                if (ReferenceEquals(node, root))
                    return true;
            }

            return false;
        }

        private static Rect Union(Rect a, Rect b)
        {
            double left = Math.Min(a.X, b.X);
            double top = Math.Min(a.Y, b.Y);
            double right = Math.Max(a.X + a.Width, b.X + b.Width);
            double bottom = Math.Max(a.Y + a.Height, b.Y + b.Height);
            return new Rect(left, top, right - left, bottom - top);
        }
    }
}

namespace Histq.App
{
    /// <summary>The window's parts the spotlight's targets resolve from (<see cref="Histq.App.Onboarding.SpotlightTargets"/>).</summary>
    public sealed partial class MainWindow
    {
        /// <summary>The title bar: its tab strip is the <c>tabStrip</c> target, its band while the tabs are on top.</summary>
        internal TitleBar SpotlightTitleBar => AppTitleBar;

        /// <summary>The left tab list, the <c>verticalTabs</c> target while the tabs are on the left.</summary>
        internal VerticalTabsPanel SpotlightVerticalTabs => VerticalTabs;
    }
}
