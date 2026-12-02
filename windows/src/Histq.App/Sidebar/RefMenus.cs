// The repo's ref menus (ported from RepoMenus in App/Graph/GraphMenus.swift at 6fa6d40: visibility, the Copy submenus,
// branchView; at 52c12c9: local 589-657, remote 677-704, tag 891-917): a local branch's Checkout, Rename… and Delete…
// (confirmed; a refused -d offers Delete Anyway, FailureHints in RepoActionBar.swift 298-330 and 452 at 52c12c9), a
// remote branch's Checkout of its local branch, a tag's Delete… (confirmed), a branch's or tag's Hide / Show, a branch's
// Solo / Unsolo and Pin to Left / Unpin, Copy › Branch Name or Tag Name, and the Local and Remote cards' Hide Stale
// Branches and Show All Branches; a graph badge's menu is its ref's, with Compare with Current Branch on a branch other
// than the checked-out one (GraphMenus.swift 527-562 at 52c12c9, its ref part). A branch other than the checked-out one
// also gets Merge <it> into <current> (Fast-forward if possible, Fast-forward only, Always create a merge commit),
// Rebase <current> onto <it>, and on a local branch Merge <current> into <it> and Fast-forward <it> to <current>
// (RepoMenus.integrate, GraphMenus.swift 706-750 at 52c12c9). The other operation items (pull, push, remote deletes,
// pull requests) come with their milestones. A remote branch's menu also fetches its remote (the remote's own menu's
// "Fetch <remote>", GraphMenus.swift 973-976 at 24127bc); the Tags card's menu (tagsView 950-960) filters it and checks
// the remotes' tags, and a remote-only tag's (remoteOnlyTag 916-928) fetches it from each remote or copies its name
// (deleting it on a remote comes with M6). The checkout flow every checkout goes through (CheckoutFlow:
// RepoMenus.checkout, checkout(_:catchingUpTo:_:), checkoutAskingIfDirty and confirmDetached, GraphMenus.swift
// 1351-1427 and 1465-1478 at 52c12c9) is here too.
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Histq.App.Sidebar;

/// <summary>What the ref and commit menus read and do: the repo layout of their tab. UI thread.</summary>
internal interface IRepoMenuHost
{
    /// <summary>The tab's session: menu items call its actions (a tool, a write) directly.</summary>
    RepoTabSession Session { get; }

    /// <summary>The layout's window root, for a menu item's confirmation (Drop Stash…, Apply This File); null while it is
    /// not loaded.</summary>
    Microsoft.UI.Xaml.XamlRoot? XamlRoot { get; }

    /// <summary>The window's manager: the checkout prompt's "Always do this" saves the autoStash preference there.</summary>
    WindowManager Manager { get; }

    /// <summary>The refs last read; null before.</summary>
    Refs? Refs { get; }

    /// <summary>The graph's saved view (hidden, soloed, pinned, hide stale).</summary>
    RepoViewState View { get; }

    /// <summary>The saved view is known (given by the workspace or read from the folder's file): until then the view
    /// items are disabled, so a change never starts from an empty view and overwrites the saved one.</summary>
    bool ViewKnown { get; }

    /// <summary>What the graph leaves out now (<see cref="LogFilter.For"/> of <see cref="View"/>).</summary>
    LogFilter Visibility { get; }

    /// <summary><paramref name="refName"/>'s tip is older than <see cref="LogFilter.StaleAge"/>.</summary>
    bool IsStale(string refName);

    void Hide(string refName);

    void Show(string refName);

    void Solo(string refName);

    void Unsolo(string refName);

    void Pin(string refName);

    void Unpin(string refName);

    void SetHideStale(bool on);

    void ShowAll();

    /// <summary>Puts <paramref name="text"/> on the clipboard (<paramref name="what"/> names it in a failure's toast).</summary>
    void Copy(string text, string what);

    /// <summary>The author's emoji; null when none is set or the author cannot have one.</summary>
    string? AuthorEmoji(string email, string name);

    /// <summary>Opens Set Author Emoji… for the author.</summary>
    void AskAuthorEmoji(string email, string name);

    void RemoveAuthorEmoji(string email, string name);

    /// <summary>The graph is filtered by the author of <paramref name="email"/> and <paramref name="name"/>.</summary>
    bool IsFilteredByAuthor(string email, string name);

    /// <summary>Filters the graph by the author (other authors' rows dim), or shows every author again when it is
    /// filtered by this one already.</summary>
    void FilterByAuthor(string email, string name);
}

internal static class RefMenus
{
    /// <summary>
    /// A branch's or tag's menu items (<paramref name="kind"/> Local, Remote or Tag; <paramref name="name"/> its short
    /// name, raw): a local branch's "Checkout &lt;name&gt;" (off for the checked-out one), "Rename &lt;name&gt;…" and
    /// "Delete &lt;name&gt;…" (off for the checked-out one); a remote branch's "Checkout &lt;local name&gt;" and
    /// "Fetch &lt;remote&gt;"; a tag's "Delete &lt;name&gt;…"; then its visibility, then Copy › Branch Name or Tag Name.
    /// </summary>
    public static List<MenuFlyoutItemBase> Ref(
        SidebarRowKind kind, string name, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        var items = new List<MenuFlyoutItemBase>();
        string shown = DisplayText.Sanitize(name);
        // The checked-out branch (null on a detached or unborn HEAD): the merge and rebase items name it.
        string? current = host.Refs?.Head is Head.Branch head ? head.Name : null;
        switch (kind)
        {
            case SidebarRowKind.Local:
                bool isCurrent = string.Equals(current, name, StringComparison.Ordinal);
                items.Add(actions.Item($"Checkout {shown}", () => CheckoutFlow.Start(host, "refs/heads/" + name),
                    enabled: !isCurrent));
                items.Add(new MenuFlyoutSeparator());
                if (current is not null && !isCurrent)
                {
                    items.AddRange(Integrate(name, "refs/heads/" + name, current, twoWay: true, host, actions));
                    items.Add(new MenuFlyoutSeparator());
                }

                items.Add(actions.Item($"Rename {shown}…", () => _ = RenameAsync(host, name)));
                items.Add(actions.Item($"Delete {shown}…", () => _ = DeleteBranchAsync(host, name), enabled: !isCurrent));
                items.AddRange(Visibility("refs/heads/" + name, !isCurrent, true, host, actions));
                items.Add(Copy(host, actions, ("Branch Name", name)));
                break;
            case SidebarRowKind.Remote:
                RemoteBranch? remote = host.Refs?.RemoteBranches.FirstOrDefault(
                    branch => string.Equals(branch.Name, name, StringComparison.Ordinal));
                string local = remote is null ? shown : DisplayText.Sanitize(CheckoutFlow.LocalName(remote));
                items.Add(actions.Item($"Checkout {local}", () => CheckoutFlow.Start(host, "refs/remotes/" + name)));
                if (current is not null)
                    items.AddRange(Integrate(name, "refs/remotes/" + name, current, twoWay: false, host, actions));
                // Its remote as the refs read it (a remote's name may hold a slash: never split from the branch's).
                if (remote is not null)
                {
                    string fetched = remote.Remote;
                    items.Add(new MenuFlyoutSeparator());
                    items.Add(actions.Item($"Fetch {DisplayText.Sanitize(fetched)}",
                        () => _ = host.Session.FetchRemoteAsync(fetched)));
                }

                items.AddRange(Visibility("refs/remotes/" + name, true, true, host, actions));
                items.Add(Copy(host, actions, ("Branch Name", name)));
                break;
            case SidebarRowKind.Tag:
                items.Add(actions.Item($"Delete {shown}…", () => _ = DeleteTagAsync(host, name)));
                items.AddRange(Visibility("refs/tags/" + name, true, false, host, actions));
                items.Add(Copy(host, actions, ("Tag Name", name)));
                break;
        }

        return items;
    }

    /// <summary>A "Merge X into Y" submenu's choices (mergeChoices at 52c12c9): the item's title and the mode.</summary>
    private static readonly (string Title, GitOperations.MergeMode Mode)[] MergeChoices =
    [
        ("Fast-forward if possible", GitOperations.MergeMode.FastForward),
        ("Fast-forward only", GitOperations.MergeMode.FastForwardOnly),
        ("Always create a merge commit (no fast-forward)", GitOperations.MergeMode.NoFastForward),
    ];

    /// <summary>
    /// Bringing branch <paramref name="name"/> (full <paramref name="refName"/>) and the checked-out branch
    /// <paramref name="current"/> together (RepoMenus.integrate, GraphMenus.swift 706-750 at 52c12c9): "Merge &lt;name&gt;
    /// into &lt;current&gt;" (each merge mode; Fast-forward only fast-forwards the checked-out branch, refused when they
    /// diverged); with <paramref name="twoWay"/> (a local branch) the other direction too, "Merge &lt;current&gt; into
    /// &lt;name&gt;" (<paramref name="name"/> checked out first, through <see cref="CheckoutFlow.StartMergeInto"/>) and
    /// "Fast-forward &lt;name&gt; to &lt;current&gt;" (no checkout, not journaled, refused when they diverged); then
    /// "Rebase &lt;current&gt; onto &lt;name&gt;" (Stash &amp; Rebase asked as <see cref="RebaseAsync"/> says). Not
    /// ported: Interactive Rebase … onto … (the rebase editor's milestone) and the Mac's merge inside another worktree
    /// that has <paramref name="name"/> checked out (git refuses the checkout here; its toast says so).
    /// </summary>
    private static List<MenuFlyoutItemBase> Integrate(
        string name, string refName, string current, bool twoWay, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        string shown = DisplayText.Sanitize(name);
        string into = DisplayText.Sanitize(current);
        string currentRef = "refs/heads/" + current;
        var items = new List<MenuFlyoutItemBase>
        {
            MergeSubmenu($"Merge {shown} into {into}", actions,
                mode => _ = host.Session.MergeIntoCurrentAsync(refName, name, current, mode)),
        };
        if (twoWay)
        {
            items.Add(MergeSubmenu($"Merge {into} into {shown}", actions,
                mode => CheckoutFlow.StartMergeInto(host, name, currentRef, current, mode)));
            items.Add(actions.Item($"Fast-forward {shown} to {into}",
                () => _ = host.Session.FastForwardAsync(name, currentRef, current)));
        }

        items.Add(actions.Item($"Rebase {into} onto {shown}",
            () => _ = RebaseAsync(host, refName, $"Rebase {current} onto {name}")));
        return items;
    }

    /// <summary>A "Merge X into Y" submenu (<paramref name="title"/>, sanitized), each of <see cref="MergeChoices"/>
    /// calling <paramref name="merge"/> with its mode.</summary>
    private static MenuFlyoutSubItem MergeSubmenu(
        string title, TabContextMenu.MenuActions actions, Action<GitOperations.MergeMode> merge)
    {
        var submenu = new MenuFlyoutSubItem { Text = title };
        foreach ((string choice, GitOperations.MergeMode mode) in MergeChoices)
            submenu.Items.Add(actions.Item(choice, () => merge(mode)));
        return submenu;
    }

    /// <summary>
    /// Rebases the checked-out branch onto <paramref name="upstream"/> (a full ref), titled <paramref name="title"/>
    /// (raw), as RepoSession.rebase(onto:title:) at 52c12c9 does: with local changes (untracked files and submodules
    /// aside, which a rebase leaves alone) <see cref="PrefKey.AutoStash"/> picks: "ask" asks first (Stash &amp; Rebase
    /// or Cancel, <see cref="CheckoutPrompt.AskRebaseAsync"/>), "always" stashes without asking, "never" leaves them to
    /// git, which refuses the rebase. Never throws.
    /// </summary>
    internal static async Task RebaseAsync(IRepoMenuHost host, string upstream, string title)
    {
        try
        {
            RepoTabSession session = host.Session;
            bool dirty = session.ShownStatus?.Entries.Any(
                entry => !entry.IsSubmodule && entry.Kind != StatusEntryKind.Untracked) == true;
            // Off the UI thread: a preference write holds the lock while it saves the file.
            string preference = dirty
                ? await Task.Run(() => host.Manager.Preferences.Get<string>(PrefKey.AutoStash))
                : "never";
            if (!dirty || string.Equals(preference, "never", StringComparison.Ordinal))
                await session.RebaseAsync(upstream, title, autostash: false);
            else if (string.Equals(preference, "always", StringComparison.Ordinal))
                await session.RebaseAsync(upstream, title, autostash: true);
            else if (host.XamlRoot is { } root && await CheckoutPrompt.AskRebaseAsync(root, host.Manager, title))
                await session.RebaseAsync(upstream, title, autostash: true);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Rebase (not run)", error);
        }
    }

    /// <summary>The ref a graph badge stands for (RefBadge.sidebarItem at 52c12c9): a local branch's badge (its cloud
    /// too) is the local branch, another branch badge the remote branch, a tag's the tag; null for a detached HEAD and
    /// another worktree's row.</summary>
    public static (SidebarRowKind Kind, string Name)? RefOf(RefBadge badge) => badge.Kind switch
    {
        RefBadgeKind.Branch => (badge.IsLocal ? SidebarRowKind.Local : SidebarRowKind.Remote, badge.Name),
        RefBadgeKind.Tag => (SidebarRowKind.Tag, badge.Name),
        _ => null,
    };

    /// <summary>
    /// A graph badge's menu (the Mac's RepoMenus.badge at 52c12c9 keeps its ref part): <see cref="Ref"/>, then for a
    /// branch other than the checked-out one at <paramref name="hash"/> (null: no compare), "Compare with Current
    /// Branch" (<paramref name="compare"/>, as the commit menu's ref submenu has it). The commit's own items stay on the
    /// row's menu.
    /// </summary>
    public static List<MenuFlyoutItemBase> Badge(
        SidebarRowKind kind, string name, string? hash, IRepoMenuHost host, TabContextMenu.MenuActions actions,
        Action<CompareTarget> compare)
    {
        List<MenuFlyoutItemBase> items = Ref(kind, name, host, actions);
        if (kind == SidebarRowKind.Tag || hash is null || host.Refs is not { } refs)
            return items;
        LocalBranch? current = refs.Head is Head.Branch head
            ? refs.LocalBranches.FirstOrDefault(branch => string.Equals(branch.Name, head.Name, StringComparison.Ordinal))
            : null;
        bool isCurrent = kind == SidebarRowKind.Local && string.Equals(current?.Name, name, StringComparison.Ordinal);
        if (!isCurrent && GraphMenus.WithCurrent(current, name, hash) is { } target)
        {
            items.Add(new MenuFlyoutSeparator());
            items.Add(actions.Item("Compare with Current Branch", () => compare(target)));
        }

        return items;
    }

    /// <summary>Rename &lt;name&gt;…: the Rename Branch form, then the rename (nothing when the name is unchanged, or
    /// is only the sanitized form of a name with hidden or special characters).</summary>
    private static async Task RenameAsync(IRepoMenuHost host, string name)
    {
        try
        {
            if (host.XamlRoot is not { } root || await OperationDialogs.RenameBranchAsync(root, name) is not { } newName
                || string.Equals(newName, name, StringComparison.Ordinal))
            {
                return;
            }

            // Belt and braces (the form leaves such a name empty): never rename to the altered name it shows.
            string shown = DisplayText.Sanitize(name, OperationDialogs.NameMaxLength);
            if (!string.Equals(shown, name, StringComparison.Ordinal)
                && (string.Equals(newName, shown, StringComparison.Ordinal)
                    || string.Equals(newName, shown.Trim(), StringComparison.Ordinal)))
            {
                return;
            }

            await host.Session.RenameBranchAsync(name, newName);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Rename Branch (not run)", error);
        }
    }

    /// <summary>
    /// Delete &lt;name&gt;…: "Delete branch &lt;name&gt;?", then <c>branch -d</c>. When git refuses it for commits no
    /// other branch has (its failure toast shows git's words), Delete Anyway asks "Delete branch &lt;name&gt; anyway?"
    /// and deletes it with force (the Mac's toast button and its confirmation, FailureHints at 52c12c9, in one dialog:
    /// a Windows toast has no button).
    /// </summary>
    private static async Task DeleteBranchAsync(IRepoMenuHost host, string name)
    {
        try
        {
            if (host.XamlRoot is not { } root
                || !await ConfirmDialog.AskAsync(root, new DialogText("Delete branch ").Code(name).Text("?"),
                    "The local branch is deleted; git refuses if it has commits no other branch has.", "Delete Branch"))
            {
                return;
            }

            if (await host.Session.DeleteBranchAsync(name, force: false) != RepoTabSession.DeleteBranchOutcome.NotMerged
                || host.XamlRoot is not { } again
                || !await ConfirmDialog.AskAsync(again, new DialogText("Delete branch ").Code(name).Text(" anyway?"),
                    "Its commits that no other branch has will be lost.", "Delete Anyway"))
            {
                return;
            }

            await host.Session.DeleteBranchAsync(name, force: true);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Delete Branch (not run)", error);
        }
    }

    /// <summary>Delete &lt;name&gt;… of a tag: "Delete tag &lt;name&gt;?", then the delete.</summary>
    private static async Task DeleteTagAsync(IRepoMenuHost host, string name)
    {
        try
        {
            if (host.XamlRoot is not { } root
                || !await ConfirmDialog.AskAsync(root, new DialogText("Delete tag ").Code(name).Text("?"),
                    "The local tag is deleted; remotes keep theirs.", "Delete Tag"))
            {
                return;
            }

            await host.Session.DeleteTagAsync(name);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Delete Tag (not run)", error);
        }
    }

    /// <summary>The Local and Remote cards' menu: Hide Stale Branches (checked while on), then Show All Branches.</summary>
    public static List<MenuFlyoutItemBase> BranchView(IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        bool hideStale = host.View.HideStale;
        LogFilter visibility = host.Visibility;
        ToggleMenuFlyoutItem stale = actions.Toggle("Hide Stale Branches", hideStale, () => host.SetHideStale(!hideStale));
        stale.IsEnabled = host.ViewKnown;
        return
        [
            stale,
            actions.Item("Show All Branches", host.ShowAll,
                enabled: host.ViewKnown && (visibility.Hidden.Count > 0 || visibility.Solo.Count > 0)),
        ];
    }

    /// <summary>
    /// The Tags card's menu (tagsView at 24127bc): All Tags, Local Only or Remote Only (the checked one lists;
    /// <paramref name="setFilter"/> applies a pick), then Check Remote Tags (off while it runs).
    /// </summary>
    public static List<MenuFlyoutItemBase> TagsView(
        RepoTabSession session, Action<TagsFilter> setFilter, TabContextMenu.MenuActions actions)
    {
        TagsFilter filter = session.TagsFilter;
        bool checking = session.CheckingRemoteTags;
        return
        [
            actions.Toggle("All Tags", filter == TagsFilter.All, () => setFilter(TagsFilter.All)),
            actions.Toggle("Local Only", filter == TagsFilter.LocalOnly, () => setFilter(TagsFilter.LocalOnly)),
            actions.Toggle("Remote Only", filter == TagsFilter.RemoteOnly, () => setFilter(TagsFilter.RemoteOnly)),
            new MenuFlyoutSeparator(),
            actions.Item(checking ? "Checking Remote Tags…" : "Check Remote Tags",
                () => _ = session.CheckRemoteTagsAsync(), enabled: !checking),
        ];
    }

    /// <summary>
    /// The menu of a tag only <paramref name="remotes"/> have (remoteOnlyTag at 24127bc; <paramref name="name"/> and the
    /// remotes raw): "Fetch from &lt;remote&gt;" for each, then Copy › Tag Name. Its Delete from each remote comes with
    /// M6.
    /// </summary>
    public static List<MenuFlyoutItemBase> RemoteOnlyTag(
        string name, IReadOnlyList<string> remotes, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        var items = new List<MenuFlyoutItemBase>();
        foreach (string remote in remotes)
        {
            items.Add(actions.Item($"Fetch from {DisplayText.Sanitize(remote)}",
                () => _ = host.Session.FetchTagAsync(remote, name)));
        }

        items.Add(new MenuFlyoutSeparator());
        items.Add(Copy(host, actions, ("Tag Name", name)));
        return items;
    }

    /// <summary>A Copy submenu of <paramref name="copies"/> (title, raw text).</summary>
    public static MenuFlyoutSubItem Copy(
        IRepoMenuHost host, TabContextMenu.MenuActions actions, params (string Title, string Text)[] copies)
    {
        var copy = new MenuFlyoutSubItem { Text = "Copy" };
        foreach ((string title, string text) in copies)
            copy.Items.Add(actions.Item(title, () => host.Copy(text, title)));
        return copy;
    }

    /// <summary>
    /// A menu of the items <paramref name="fill"/> makes (separators tidied: none leading, trailing or doubled); null
    /// when it makes none. Its actions run once it has closed.
    /// </summary>
    public static MenuFlyout? Build(Func<TabContextMenu.MenuActions, IEnumerable<MenuFlyoutItemBase>> fill)
    {
        var menu = new MenuFlyout();
        var actions = new TabContextMenu.MenuActions(menu);
        foreach (MenuFlyoutItemBase item in fill(actions))
        {
            if (item is MenuFlyoutSeparator && (menu.Items.Count == 0 || menu.Items[^1] is MenuFlyoutSeparator))
                continue;
            menu.Items.Add(item);
        }

        while (menu.Items.Count > 0 && menu.Items[^1] is MenuFlyoutSeparator)
            menu.Items.RemoveAt(menu.Items.Count - 1);
        return menu.Items.Count == 0 ? null : menu;
    }

    /// <summary>
    /// The graph's view of a branch or tag (<paramref name="refName"/>, full): a separator, Hide or Show, then for a
    /// branch Solo / Unsolo and Pin to Left / Unpin. A branch hidden as stale can be shown only once Hide Stale Branches
    /// is off.
    /// </summary>
    private static List<MenuFlyoutItemBase> Visibility(
        string refName, bool canHide, bool soloAndPin, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        var items = new List<MenuFlyoutItemBase> { new MenuFlyoutSeparator() };
        // Until the saved view is read, nothing here can change it.
        bool known = host.ViewKnown;
        string? waiting = known ? null : "The graph's saved view is still loading.";
        if (host.Visibility.Hidden.Contains(refName))
        {
            bool stale = IsHiddenAsStale(refName, host);
            items.Add(actions.Item("Show", () => host.Show(refName), enabled: known && !stale,
                toolTip: stale ? StaleReason : waiting));
        }
        else if (canHide)
        {
            items.Add(actions.Item("Hide", () => host.Hide(refName), enabled: known, toolTip: waiting));
        }

        if (!soloAndPin)
            return items;
        items.Add(host.View.Solo.Contains(refName)
            ? actions.Item("Unsolo", () => host.Unsolo(refName), enabled: known, toolTip: waiting)
            : actions.Item("Solo", () => host.Solo(refName), enabled: known, toolTip: waiting));
        items.Add(host.View.Pinned.Contains(refName)
            ? actions.Item("Unpin", () => host.Unpin(refName), enabled: known, toolTip: waiting)
            : actions.Item("Pin to Left", () => host.Pin(refName), enabled: known, toolTip: waiting));
        items.Add(new MenuFlyoutSeparator());
        return items;
    }

    /// <summary>Why a stale branch's Show is disabled.</summary>
    public const string StaleReason = "Hidden as a stale branch: turn off Hide Stale Branches";

    /// <summary><paramref name="refName"/> is hidden because Hide Stale Branches is on (it shows only once that is off).</summary>
    public static bool IsHiddenAsStale(string refName, IRepoMenuHost host) =>
        host.View.HideStale && host.IsStale(refName) && !host.View.Pinned.Contains(refName);
}

/// <summary>
/// Every checkout's flow (RepoMenus.checkout, checkout(_:catchingUpTo:_:), checkoutAskingIfDirty and confirmDetached in
/// App/Graph/GraphMenus.swift at 52c12c9), from a ref menu, the commit menu, the branch picker or a sidebar row's
/// double-click; the writes are the session's (<see cref="RepoTabSession.CheckoutBranchAsync"/> and the others), so each
/// shows its title, its busy capsule and its toast. It reads the refs and the status the session handed out:
/// <list type="bullet">
/// <item>A local branch: nothing for the checked-out one; else checked out as <see cref="AskingIfDirtyAsync"/> says.</item>
/// <item>A remote branch: its local branch (the one tracking it, else the one of its short name) when there is one:
/// behind it and not ahead, fast-forwarded first ("Fast-forward x to origin/x"), then checked out unless it is the
/// checked-out one; diverged, "x and origin/x have diverged" offers Merge for the checked-out branch, else Checkout
/// &amp; Merge and Checkout Only (<see cref="CheckoutPrompt.AskDivergedAsync"/>; both carry the changes without
/// asking); else it is checked out. Without one,
/// a new branch tracking it is checked out as <see cref="AskingIfDirtyAsync"/> says.</item>
/// <item>A tag: a detached HEAD at its commit, confirmed.</item>
/// </list>
/// UI thread.
/// </summary>
internal static class CheckoutFlow
{
    private const string Heads = "refs/heads/";
    private const string Remotes = "refs/remotes/";
    private const string Tags = "refs/tags/";

    /// <summary>Checks out <paramref name="refName"/> (full) in <paramref name="host"/>'s tab.</summary>
    public static void Start(IRepoMenuHost host, string refName) =>
        _ = RunAsync(host.Session, host.XamlRoot, host.Manager, refName);

    /// <summary>"Merge &lt;name&gt; into &lt;branch&gt;" with <paramref name="mode"/>: <paramref name="branch"/> (a local
    /// branch, not the checked-out one) is checked out first, the local changes carried without asking as the Mac does
    /// (<see cref="GitOperations.AutostashMode.Carry"/>: git refuses the checkout when they conflict, so nothing is
    /// lost), then <paramref name="revision"/> (named <paramref name="name"/>) is merged into it
    /// (<see cref="RepoTabSession.MergeAsync"/>). Nothing while a checkout runs. Never throws.</summary>
    public static void StartMergeInto(
        IRepoMenuHost host, string branch, string revision, string name, GitOperations.MergeMode mode) =>
        _ = Guarded(MergeIntoAsync(host.Session, branch, revision, name, mode));

    private static Task MergeIntoAsync(
        RepoTabSession session, string branch, string revision, string name, GitOperations.MergeMode mode) =>
        session.CheckingOut is not null
            ? Task.CompletedTask
            : session.MergeAsync(revision, name, branch, mode, GitOperations.AutostashMode.Carry);

    /// <summary>"Checkout This Commit (Detached)…": confirmed, with the commit's <paramref name="subject"/> (raw; null
    /// when unknown) in the message.</summary>
    public static void StartDetached(IRepoMenuHost host, string hash, string? subject) =>
        _ = Guarded(ConfirmDetachedAsync(host.Session, host.XamlRoot, hash, null, subject));

    /// <summary>Checks out <paramref name="refName"/> (<c>refs/heads/x</c>, <c>refs/remotes/origin/x</c> or
    /// <c>refs/tags/t</c>) in <paramref name="session"/>'s tab; its questions show in <paramref name="root"/>'s window
    /// (null: none can show, so a checkout that asks does nothing). Never throws.</summary>
    public static Task RunAsync(RepoTabSession session, XamlRoot? root, WindowManager manager, string refName) =>
        Guarded(CheckoutAsync(session, root, manager, refName));

    /// <summary><c>origin/feature/x</c> → <c>feature/x</c> (localName at 52c12c9).</summary>
    public static string LocalName(RemoteBranch branch) =>
        branch.Name.Length > branch.Remote.Length + 1 ? branch.Name[(branch.Remote.Length + 1)..] : branch.Name;

    private static async Task Guarded(Task flow)
    {
        try
        {
            await flow;
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Checkout (not run)", error);
        }
    }

    private static async Task CheckoutAsync(RepoTabSession session, XamlRoot? root, WindowManager manager, string refName)
    {
        // A checkout running (or waiting for its refs): a second click or double-click queues nothing.
        if (session.CheckingOut is not null)
            return;
        Refs? refs = session.ShownRefs;
        string? current = refs?.Head switch
        {
            Head.Branch branch => branch.Name,
            Head.Unborn unborn => unborn.Name,
            _ => null,
        };
        if (refName.StartsWith(Heads, StringComparison.Ordinal))
        {
            await LocalAsync(session, root, manager, refName[Heads.Length..], current);
        }
        else if (refName.StartsWith(Remotes, StringComparison.Ordinal))
        {
            if (refs?.RemoteBranches.FirstOrDefault(
                    branch => string.Equals(branch.RefName, refName, StringComparison.Ordinal)) is not { } remote)
            {
                return;
            }

            string localName = LocalName(remote);
            LocalBranch? local =
                refs.LocalBranches.FirstOrDefault(branch => string.Equals(branch.Upstream, remote.Name, StringComparison.Ordinal))
                ?? refs.LocalBranches.FirstOrDefault(branch => string.Equals(branch.Name, localName, StringComparison.Ordinal));
            if (local is not null)
            {
                await CatchingUpAsync(session, root, manager, local, remote, current);
                return;
            }

            await AskingIfDirtyAsync(session, root, manager, localName,
                mode => session.CheckoutTrackingAsync(remote.Name, localName, mode));
        }
        else if (refName.StartsWith(Tags, StringComparison.Ordinal)
                 && refs?.Tags.FirstOrDefault(tag => string.Equals(tag.RefName, refName, StringComparison.Ordinal)) is { } tag)
        {
            await ConfirmDetachedAsync(session, root, tag.Commit ?? tag.Target, tag.Name, null);
        }
    }

    /// <summary>The local branch <paramref name="name"/>, unless it is the checked-out one or a checkout runs.</summary>
    private static Task LocalAsync(
        RepoTabSession session, XamlRoot? root, WindowManager manager, string name, string? current) =>
        string.Equals(name, current, StringComparison.Ordinal) || session.CheckingOut is not null
            ? Task.CompletedTask
            : AskingIfDirtyAsync(session, root, manager, name, mode => session.CheckoutBranchAsync(name, mode));

    /// <summary>
    /// The local branch of <paramref name="remote"/>, checked out (when it is not already) and brought up to it when
    /// it tracks it and is behind: only behind, it is fast-forwarded first; diverged, the user picks Merge (the
    /// checked-out branch: <paramref name="remote"/> merged into it, a merge commit as Pull "fast-forward if possible"
    /// makes), or Checkout &amp; Merge (checked out with the changes carried without asking, as the Mac does: git
    /// refuses the checkout when they conflict; then merged) or Checkout Only (checked out as it is, the changes
    /// carried), or Cancel.
    /// </summary>
    private static async Task CatchingUpAsync(
        RepoTabSession session, XamlRoot? root, WindowManager manager, LocalBranch local, RemoteBranch remote,
        string? current)
    {
        if (!string.Equals(local.Upstream, remote.Name, StringComparison.Ordinal) || local.Behind <= 0)
        {
            await LocalAsync(session, root, manager, local.Name, current);
            return;
        }

        bool isCurrent = string.Equals(local.Name, current, StringComparison.Ordinal);
        if (local.Ahead == 0)
        {
            if (await session.FastForwardAsync(local.Name, remote.RefName, remote.Name) && !isCurrent)
                await LocalAsync(session, root, manager, local.Name, current);
            return;
        }

        if (root is null)
            return;
        CheckoutPrompt.DivergedChoice? choice = await CheckoutPrompt.AskDivergedAsync(
            root, local.Name, remote.Name, local.Behind, local.Ahead, isCurrent);
        // A checkout that started while the prompt was up: nothing more queues.
        if (choice is null || session.CheckingOut is not null)
            return;
        if (choice == CheckoutPrompt.DivergedChoice.CheckoutOnly)
        {
            await session.CheckoutBranchAsync(local.Name, GitOperations.AutostashMode.Carry);
        }
        else if (isCurrent)
        {
            await session.MergeIntoCurrentAsync(
                remote.RefName, remote.Name, local.Name, GitOperations.MergeMode.FastForward);
        }
        else
        {
            await session.MergeAsync(remote.RefName, remote.Name, local.Name, GitOperations.MergeMode.FastForward,
                GitOperations.AutostashMode.Carry);
        }
    }

    /// <summary>
    /// A clean working tree (or one with submodule changes only, or not read yet) checks out at once. With changes,
    /// <see cref="PrefKey.AutoStash"/> picks: "always" stashes them first and puts them back
    /// (<see cref="GitOperations.AutostashMode.Stash"/>), "never" carries them (git stops when they conflict and nothing
    /// changes), "ask" asks (<see cref="CheckoutPrompt"/>: Stash &amp; Checkout, Carry Changes or Cancel, with "Always
    /// do this"). Every checkout that does not stash carries (<see cref="GitOperations.AutostashMode.Carry"/>, never
    /// None: the status handed out can lag the tree, and Carry lists the changed files for the link check). The shown
    /// status only decides whether to ask.
    /// </summary>
    private static async Task AskingIfDirtyAsync(
        RepoTabSession session, XamlRoot? root, WindowManager manager, string name,
        Func<GitOperations.AutostashMode, Task<bool>> write)
    {
        // A moved or edited submodule is not a change the checkout carries: the submodule update deals with it.
        if (session.ShownStatus?.Entries.Any(entry => !entry.IsSubmodule) != true)
        {
            await write(GitOperations.AutostashMode.Carry);
            return;
        }

        // Off the UI thread: a preference write holds the lock while it saves the file.
        string preference = await Task.Run(() => manager.Preferences.Get<string>(PrefKey.AutoStash));
        if (string.Equals(preference, "never", StringComparison.Ordinal))
            await write(GitOperations.AutostashMode.Carry);
        else if (string.Equals(preference, "always", StringComparison.Ordinal))
            await write(GitOperations.AutostashMode.Stash);
        else if (root is not null && await CheckoutPrompt.AskAsync(root, manager, name) is { } mode)
            await write(mode);
    }

    /// <summary>"Check out commit abc1234 as a detached HEAD?" (the commit's subject first in the message) or "Check
    /// out tag v1.0 as a detached HEAD?", then the detached checkout of <paramref name="hash"/>, titled "Checkout
    /// &lt;tag or short hash&gt;".</summary>
    private static async Task ConfirmDetachedAsync(
        RepoTabSession session, XamlRoot? root, string hash, string? tag, string? subject)
    {
        if (session.CheckingOut is not null)
            return;
        string label = tag ?? hash[..Math.Min(7, hash.Length)];
        string message = "No branch will be checked out; commits made there belong to no branch until you create one.";
        if (tag is null && subject is not null)
            message = $"\"{DisplayText.Sanitize(subject)}\"\n\n" + message;
        if (root is null
            || !await ConfirmDialog.AskAsync(root,
                new DialogText($"Check out {(tag is null ? "commit" : "tag")} ").Code(label).Text(" as a detached HEAD?"),
                message, "Checkout"))
        {
            return;
        }

        await session.CheckoutCommitAsync(hash, label);
    }
}
