// The graph rows' read-only menus (ported from RepoMenus in App/Graph/GraphMenus.swift at 6fa6d40): a commit's Copy
// submenu (SHA, Short SHA, Message: the subject, a blank line and the body), its author's Set Author Emoji… and Remove
// Author Emoji, then a submenu per ref at the commit ("Branch main", "Remote Branch origin/main", "Tag v1.0") with that
// ref's menu (RefMenus: hide, solo, pin, copy its name); a stash's Copy SHA. Checkout, reset, cherry-pick, patches and
// the other operations come with their milestones; Copy › Link on <remote> with the hosting integrations (M8). A badge
// has no menu of its own yet: its ref's menu is the commit menu's submenu. The compares (App/Graph/GraphMenus.swift at
// fa39b0c): "Compare" on a row of a two-row selection comparePair accepts (the WIP row's menu too), "Compare with
// Working Tree" on a commit, "Compare with Current Branch" in the submenu of a branch other than the checked-out one.
// Every compare is between full object ids (a branch at the commit the refs gave it), labelled with the names. The WIP
// row's menu ends with "Discard All Changes…" (RepoMenus.wip at fa39b0c; stash, patches and AI come later), which the
// repo layout confirms and runs through its session.
using Histq.App.Repo;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.Core;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Graph;

internal static class GraphMenus
{
    /// <summary>The menu of <paramref name="item"/>'s row in <paramref name="data"/>, with the graph's selected rows
    /// (<paramref name="selection"/>, graph order), the compare a Compare item selects (<paramref name="compare"/>) and
    /// the WIP row's Discard All Changes… (<paramref name="discardAll"/>: asks, then discards; null for none); null for a
    /// row without one (another worktree's WIP row).</summary>
    public static MenuFlyout? For(
        GraphItem item, GraphData data, IRepoMenuHost host, IReadOnlyList<GraphItem> selection,
        Action<CompareTarget> compare, Action? discardAll = null) => item.Kind switch
    {
        GraphItemKind.Commit => RefMenus.Build(actions => Commit(item.Id, data, host, actions, selection, compare)),
        GraphItemKind.Stash => RefMenus.Build(actions => [actions.Item("Copy SHA", () => host.Copy(item.Id, "SHA"))]),
        GraphItemKind.Wip => RefMenus.Build(actions => Wip(item, data, selection, compare, discardAll, actions)),
        _ => null,
    };

    /// <summary>The WIP row's menu: Compare (a two-row selection), then Discard All Changes….</summary>
    private static List<MenuFlyoutItemBase> Wip(
        GraphItem item, GraphData data, IReadOnlyList<GraphItem> selection, Action<CompareTarget> compare,
        Action? discardAll, TabContextMenu.MenuActions actions)
    {
        List<MenuFlyoutItemBase> items = CompareSelection(item, data, selection, compare, actions);
        if (discardAll is not null)
        {
            items.Add(new MenuFlyoutSeparator());
            items.Add(actions.Item("Discard All Changes…", discardAll));
        }

        return items;
    }

    /// <summary>
    /// What a two-row selection compares (comparePair in App/Graph/GraphMenus.swift at fa39b0c): the older of two commits
    /// (lower in the log) with the newer, or a commit with the working tree (the WIP row); null for any other selection
    /// (a stash, a commit not in the log, more or fewer rows).
    /// </summary>
    public static CompareTarget? ComparePair(IReadOnlyList<GraphItem> selection, RepoSnapshot snapshot)
    {
        if (selection.Count != 2)
            return null;
        (GraphItem first, GraphItem second) = (selection[0], selection[1]);
        if (first.Kind == GraphItemKind.Wip && second.Kind == GraphItemKind.Commit)
            return CompareTarget.Of(second.Id, null);
        if (first.Kind == GraphItemKind.Commit && second.Kind == GraphItemKind.Wip)
            return CompareTarget.Of(first.Id, null);
        if (first.Kind != GraphItemKind.Commit || second.Kind != GraphItemKind.Commit
            || !snapshot.CommitIndex.TryGetValue(first.Id, out int a) || !snapshot.CommitIndex.TryGetValue(second.Id, out int b))
        {
            return null;
        }

        return a > b ? CompareTarget.Of(first.Id, second.Id) : CompareTarget.Of(second.Id, first.Id);
    }

    /// <summary>
    /// The diff a selection of several rows shows in the detail (combinedDiff in App/Graph/GraphMenus.swift at fa39b0c):
    /// commits that make a first-parent chain (each one's first parent the next, in graph order) show their changes
    /// together, the oldest one's first parent against the newest (<c>IsRange</c>); else two rows show
    /// <see cref="ComparePair"/>'s diff. Null for any other selection (a stash or the WIP row among more than two rows,
    /// commits off one chain, a chain down to a root commit).
    /// </summary>
    public static (CompareTarget Target, bool IsRange)? CombinedDiff(IReadOnlyList<GraphItem> selection, RepoSnapshot snapshot)
    {
        if (selection.Count < 2)
            return null;
        var indices = new List<int>(selection.Count);
        foreach (GraphItem item in selection)
        {
            if (item.Kind != GraphItemKind.Commit || !snapshot.CommitIndex.TryGetValue(item.Id, out int index)
                || index >= snapshot.Commits.Count
                || !string.Equals(snapshot.Commits[index].Hash, item.Id, StringComparison.Ordinal))
            {
                break;
            }

            indices.Add(index);
        }

        if (indices.Count == selection.Count)
        {
            indices.Sort();
            bool chain = true;
            for (int i = 0; i + 1 < indices.Count && chain; i++)
            {
                IReadOnlyList<string> parents = snapshot.Commits[indices[i]].Parents;
                chain = parents.Count > 0
                    && string.Equals(parents[0], snapshot.Commits[indices[i + 1]].Hash, StringComparison.Ordinal);
            }

            Commit oldest = snapshot.Commits[indices[^1]];
            if (chain && oldest.Parents.Count > 0 && GitOperations.IsObjectID(oldest.Parents[0]))
                return (CompareTarget.Of(oldest.Parents[0], snapshot.Commits[indices[0]].Hash), true);
        }

        return ComparePair(selection, snapshot) is { } pair ? (pair, false) : null;
    }

    /// <summary>"Compare" for the clicked row of a two-row selection <see cref="ComparePair"/> accepts; else nothing.</summary>
    private static List<MenuFlyoutItemBase> CompareSelection(
        GraphItem item, GraphData data, IReadOnlyList<GraphItem> selection, Action<CompareTarget> compare,
        TabContextMenu.MenuActions actions) =>
        selection.Contains(item) && ComparePair(selection, data.Snapshot) is { } pair
            ? [actions.Item("Compare", () => compare(pair))]
            : [];

    private static List<MenuFlyoutItemBase> Commit(
        string hash, GraphData data, IRepoMenuHost host, TabContextMenu.MenuActions actions,
        IReadOnlyList<GraphItem> selection, Action<CompareTarget> compare)
    {
        RepoSnapshot snapshot = data.Snapshot;
        Commit? commit = snapshot.CommitIndex.TryGetValue(hash, out int index) && index < snapshot.Commits.Count
            ? snapshot.Commits[index]
            : null;
        string shortHash = hash[..Math.Min(7, hash.Length)];
        var copy = new MenuFlyoutSubItem { Text = "Copy" };
        copy.Items.Add(actions.Item("SHA", () => host.Copy(hash, "SHA")));
        copy.Items.Add(actions.Item("Short SHA", () => host.Copy(shortHash, "Short SHA")));
        copy.Items.Add(actions.Item("Message", () =>
        {
            if (commit is not null)
                host.Copy(commit.Body.Length == 0 ? commit.Subject : commit.Subject + "\n\n" + commit.Body, "Message");
        }, enabled: commit is not null));
        var items = new List<MenuFlyoutItemBase> { copy, new MenuFlyoutSeparator() };
        items.AddRange(CompareSelection(new GraphItem(GraphItemKind.Commit, hash), data, selection, compare, actions));
        items.Add(actions.Item("Compare with Working Tree", () => compare(CompareTarget.Of(hash, null))));
        items.Add(new MenuFlyoutSeparator());

        // The author's emoji (AvatarStore.canSetEmoji: an email, not a provider's no-reply address, not a bot).
        if (commit is not null && AvatarRenderer.AllowsEmoji(AvatarRenderer.Identity(commit.AuthorEmail, commit.AuthorName)))
        {
            items.Add(actions.Item("Set Author Emoji…", () => host.AskAuthorEmoji(commit.AuthorEmail, commit.AuthorName)));
            if (host.AuthorEmoji(commit.AuthorEmail, commit.AuthorName) is not null)
                items.Add(actions.Item("Remove Author Emoji", () => host.RemoveAuthorEmoji(commit.AuthorEmail, commit.AuthorName)));
        }

        // The commit's refs (also those behind the badge column's "+N"), in the badges' order.
        if (data.Refs is { } refs)
        {
            // The checked-out branch and its tip: a branch's "Compare with Current Branch" compares it with that.
            LocalBranch? current = refs.Head is Head.Branch head
                ? refs.LocalBranches.FirstOrDefault(branch => string.Equals(branch.Name, head.Name, StringComparison.Ordinal))
                : null;
            items.Add(new MenuFlyoutSeparator());
            foreach (LocalBranch branch in refs.LocalBranches.Where(branch => branch.Commit == hash))
            {
                CompareTarget? withCurrent = ReferenceEquals(branch, current) ? null : WithCurrent(current, branch.Name, hash);
                items.Add(RefSubmenu("Branch ", SidebarRowKind.Local, branch.Name, host, actions, withCurrent, compare));
            }

            foreach (RemoteBranch branch in refs.RemoteBranches.Where(branch => branch.Commit == hash))
            {
                items.Add(RefSubmenu("Remote Branch ", SidebarRowKind.Remote, branch.Name, host, actions,
                    WithCurrent(current, branch.Name, hash), compare));
            }

            foreach (TagRef tag in refs.Tags.Where(tag => (tag.Commit ?? tag.Target) == hash))
                items.Add(RefSubmenu("Tag ", SidebarRowKind.Tag, tag.Name, host, actions, null, compare));
        }

        return items;
    }

    /// <summary>The checked-out branch <paramref name="current"/> (at its tip) against branch <paramref name="name"/>
    /// at <paramref name="hash"/>; null without a checked-out branch with a commit.</summary>
    private static CompareTarget? WithCurrent(LocalBranch? current, string name, string hash) =>
        current is { Commit: { } tip } && GitOperations.IsObjectID(tip) && GitOperations.IsObjectID(hash)
            ? new CompareTarget(tip, current.Name, hash, name)
            : null;

    /// <param name="withCurrent">The compare of "Compare with Current Branch"; null for none.</param>
    private static MenuFlyoutSubItem RefSubmenu(
        string title, SidebarRowKind kind, string name, IRepoMenuHost host, TabContextMenu.MenuActions actions,
        CompareTarget? withCurrent, Action<CompareTarget> compare)
    {
        var submenu = new MenuFlyoutSubItem { Text = title + DisplayText.Sanitize(name) };
        IEnumerable<MenuFlyoutItemBase> entries = RefMenus.Ref(kind, name, host, actions);
        if (withCurrent is { } target)
            entries = entries.Append(new MenuFlyoutSeparator()).Append(actions.Item("Compare with Current Branch", () => compare(target)));
        foreach (MenuFlyoutItemBase item in entries)
        {
            if (item is MenuFlyoutSeparator && (submenu.Items.Count == 0 || submenu.Items[^1] is MenuFlyoutSeparator))
                continue;
            submenu.Items.Add(item);
        }

        while (submenu.Items.Count > 0 && submenu.Items[^1] is MenuFlyoutSeparator)
            submenu.Items.RemoveAt(submenu.Items.Count - 1);
        return submenu;
    }
}
