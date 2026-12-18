// The repo's ref menus (ported from RepoMenus in App/Graph/GraphMenus.swift at 6fa6d40: visibility, the Copy submenus,
// branchView; at 52c12c9: local 589-657, remote 677-704, tag 891-917): a local branch's Checkout, Rename… and Delete…
// (confirmed; a refused -d offers Delete Anyway, FailureHints in RepoActionBar.swift 298-330 and 452 at 52c12c9), a
// remote branch's Checkout of its local branch, a tag's Delete… (confirmed), a branch's or tag's Hide / Show, a branch's
// Solo / Unsolo and Pin to Left / Unpin, Copy › Branch Name (a remote branch's without its remote, 0f65ae0) or Tag
// Name, and the Local and Remote cards' Hide Stale Branches and Show All Branches; a graph badge's menu is its ref's,
// with Compare with Current Branch on a branch other than the checked-out one (GraphMenus.swift 527-562 at
// 52c12c9, its ref part). A branch other than the checked-out one also gets Merge <it> into <current>
// (Fast-forward if possible, Fast-forward only, Always create a merge commit), Rebase <current> onto <it>,
// Interactive Rebase <current> onto <it>… (the rebase sheet; GraphMenus.swift 747 at d4011a0), and on a local
// branch Merge <current> into <it> and Fast-forward <it> to <current>
// (RepoMenus.integrate, GraphMenus.swift 706-750 at 52c12c9; run inside another worktree that has <it> checked out,
// GraphMenus.swift 712-742, 782-792 and 1190-1196 at 888c259). A local branch's "Pull <name>" (each pull mode) and "Push
// <name>" (RepoMenus.local and pull, GraphMenus.swift 590-603 and 663-677 at 888c259; a branch without an upstream
// pushes through the first-push form), "Set Upstream" ▸ each remote branch (its upstream checked), "Add Worktree for
// <name>…" (610-612 at 888c259: the Add Worktree form started from it), the delete of its
// upstream on the remote and, when both are at the same commit, "Delete <name> and <remote>/<name>…" (one operation),
// and a remote branch's "Delete <remote>/<name> from <remote>…" (GraphMenus.swift 605-610, 638-651, 699-701 and 882-891
// at 888c259; each delete confirmed and destructive); a graph badge groups a local branch's deletes in one "Delete"
// submenu (group, 757-767). Pull requests come with their milestone. A remote branch's menu also fetches its remote (the
// remote's own menu's "Fetch <remote>", GraphMenus.swift 973-976 at 24127bc); the Tags card's menu (tagsView 950-960)
// filters it and checks the remotes' tags, and a remote-only tag's (remoteOnlyTag 916-928) fetches it from each remote
// or copies its name. A tag's "Push <tag> to <remote>" and "Delete <tag> from <remote>…" follow the remotes' tags (tag
// 892-917, remoteOnlyTag 919-931 and deleteRemoteTag 932-939 at 888c259; 6fd6694). The checkout flow every checkout goes through (CheckoutFlow:
// RepoMenus.checkout, checkout(_:catchingUpTo:_:), checkoutAskingIfDirty and confirmDetached, GraphMenus.swift
// 1351-1427 and 1465-1478 at 52c12c9) is here too. Pull requests (GraphMenus.swift 614-623, 688-697 and 1258-1362 at
// 76522de): a local branch's "Create Pull Request…" into the default branch and, on a branch other than the checked-out
// one, "Create Pull Request from <current> into <it>…" (a graph badge groups them in one "Create Pull Request" submenu);
// a remote branch of the hosting remote's "Create Pull Request from <current> into <it>…" and "Create Pull Request from
// <it>…"; a local head the host lacks, or ahead of its branch there, reads "Push <branch> and Create Pull Request…" and
// opens the form (CreatePrDialog) only once that push went through (RepoTabSession.PushForPullRequestAsync); each
// disabled with the Mac's reason ("GitHub is not connected for this tab: …", no remote, no other branch). Copy ›
// "Link to <remote branch>" (copyLink 845-851, webLink 798-832) on a local branch with an upstream and a remote branch.
// A graph branch badge dropped on another opens Drop's menu (RepoMenus.drop, GraphMenus.swift 1230-1275 at d4ecc67):
// Merge, Rebase, Fast-forward and Create Pull Request, each through the same operation and confirm as its menu item.
using Histq.App.AI;
using Histq.App.Graph;
using Histq.App.Hosting;
using Histq.App.Rebase;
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

    /// <summary>The repo's worktrees last read (this tab's own too); empty before.</summary>
    IReadOnlyList<WorktreeInfo> Worktrees { get; }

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
    /// name, raw): a local branch's "Checkout &lt;name&gt;" (off for the checked-out one), "Pull &lt;name&gt;" and
    /// "Push &lt;name&gt;" (<see cref="Sync"/>), "Set Upstream" ▸ (<see cref="SetUpstream"/>), "Rename &lt;name&gt;…",
    /// "Delete &lt;name&gt;…" (off for the checked-out one), with an upstream the refs read "Delete &lt;remote&gt;/&lt;name&gt;
    /// from &lt;remote&gt;…" and, when both are at the same commit, "Delete &lt;name&gt; and &lt;remote&gt;/&lt;name&gt;…"
    /// (off for the checked-out one; with <paramref name="grouped"/>, a graph badge, the deletes go in one "Delete"
    /// submenu when there are several); a remote branch's "Checkout &lt;local name&gt;", "Fetch &lt;remote&gt;" and
    /// "Delete &lt;remote&gt;/&lt;name&gt; from &lt;remote&gt;…"; a tag's "Push &lt;name&gt; to &lt;remote&gt;" (a
    /// "Push &lt;name&gt; to" submenu with several remotes) where the remote is not known to have it, "Delete
    /// &lt;name&gt;…" and "Delete &lt;name&gt; from &lt;remote&gt;…" where the remote is not known to lack it
    /// (<see cref="PushTag"/>, <see cref="DeleteRemoteTags"/>; never grouped, as on the Mac); then its visibility, a
    /// local branch's AI submenu (<see cref="GraphMenus.AIMenu"/>), then Copy › Branch Name or Tag Name.
    /// </summary>
    public static List<MenuFlyoutItemBase> Ref(
        SidebarRowKind kind, string name, IRepoMenuHost host, TabContextMenu.MenuActions actions, bool grouped = false)
    {
        var items = new List<MenuFlyoutItemBase>();
        string shown = DisplayText.Sanitize(name);
        // The checked-out branch (null on a detached or unborn HEAD): the merge and rebase items name it.
        string? current = host.Refs?.Head is Head.Branch head ? head.Name : null;
        switch (kind)
        {
            case SidebarRowKind.Local:
                bool isCurrent = string.Equals(current, name, StringComparison.Ordinal);
                LocalBranch? branch = host.Refs?.LocalBranches
                    .FirstOrDefault(local => string.Equals(local.Name, name, StringComparison.Ordinal));
                // Its upstream as a remote branch the refs read: none when it has no upstream or the ref is gone.
                RemoteBranch? upstream = branch?.Upstream is { } upstreamName
                    ? host.Refs?.RemoteBranches.FirstOrDefault(
                        remote => string.Equals(remote.Name, upstreamName, StringComparison.Ordinal))
                    : null;
                items.Add(actions.Item($"Checkout {shown}", () => CheckoutFlow.Start(host, "refs/heads/" + name),
                    enabled: !isCurrent));
                items.Add(new MenuFlyoutSeparator());
                items.AddRange(Sync(name, isCurrent, upstream, host, actions));
                items.Add(SetUpstream(name, branch?.Upstream, host, actions));
                // GraphMenus.swift 610-612 at 888c259.
                items.Add(actions.Item($"Add Worktree for {shown}…", () => _ = SidebarView.AddWorktreeAsync(
                    host, new GitOperations.WorktreeSource.Branch(name), name)));
                // In its own group (GraphMenus.swift 614-623 at 76522de): on another branch, first the checked-out
                // branch into it, then this branch into the default branch.
                items.Add(new MenuFlyoutSeparator());
                var pullRequests = new List<MenuFlyoutItemBase>();
                if (current is not null && !isCurrent)
                    pullRequests.Add(PullRequestEntry(new(SidebarRowKind.Local, current), new(SidebarRowKind.Local, name), host, actions));
                pullRequests.Add(PullRequestEntry(new(SidebarRowKind.Local, name), null, host, actions));
                // The host's noun, as each entry words it ("Create Merge Request" on GitLab), so Group strips it.
                string createTitle = "Create " + CreatePrDialog.Capitalized(host.Session.Hosting.Kind.PullRequestNoun);
                items.AddRange(grouped ? Group(createTitle, pullRequests, capitalized: true) : pullRequests);
                items.Add(new MenuFlyoutSeparator());
                if (current is not null && !isCurrent)
                {
                    items.AddRange(Integrate(name, "refs/heads/" + name, branch?.Commit, current, twoWay: true, host, actions));
                    items.Add(new MenuFlyoutSeparator());
                }

                items.Add(actions.Item($"Rename {shown}…", () => _ = RenameAsync(host, name)));
                var deletes = new List<MenuFlyoutItemBase>
                {
                    actions.Item($"Delete {shown}…", () => _ = DeleteBranchAsync(host, name), enabled: !isCurrent,
                        destructive: true),
                };
                if (upstream is not null)
                {
                    deletes.Add(DeleteRemote(upstream, host, actions));
                    // Both at the same commit: one click deletes them together.
                    if (string.Equals(upstream.Commit, branch?.Commit, StringComparison.Ordinal))
                    {
                        deletes.Add(actions.Item($"Delete {shown} and {DisplayText.Sanitize(upstream.Name)}…",
                            () => _ = DeleteBothAsync(host, name, upstream), enabled: !isCurrent, destructive: true));
                    }
                }

                items.AddRange(grouped ? Group("Delete", deletes) : deletes);
                items.AddRange(Visibility("refs/heads/" + name, !isCurrent, true, host, actions));
                // GraphMenus.swift 661 at ee39bcc: the AI submenu, then Copy after a separator.
                List<MenuFlyoutItemBase> ai = GraphMenus.AIMenu([GraphMenus.AIBranch(name, host.Session)], actions);
                if (ai.Count > 0)
                {
                    items.AddRange(ai);
                    items.Add(new MenuFlyoutSeparator());
                }

                MenuFlyoutSubItem localCopy = Copy(host, actions, ("Branch Name", name));
                if (upstream is not null)
                    localCopy.Items.Add(CopyLink(upstream, host, actions));
                items.Add(localCopy);
                break;
            case SidebarRowKind.Remote:
                RemoteBranch? remote = host.Refs?.RemoteBranches.FirstOrDefault(
                    branch => string.Equals(branch.Name, name, StringComparison.Ordinal));
                string local = remote is null ? shown : DisplayText.Sanitize(CheckoutFlow.LocalName(remote));
                items.Add(actions.Item($"Checkout {local}", () => CheckoutFlow.Start(host, "refs/remotes/" + name)));
                if (current is not null)
                    items.AddRange(Integrate(name, "refs/remotes/" + name, remote?.Commit, current, twoWay: false, host, actions));
                // Only a branch of the hosting remote can be a pull request's head (GraphMenus.swift 688-697 at
                // 76522de): first the checked-out branch into this one (pushed first when the host lacks its commits),
                // unless it is this branch's own local branch; then this branch into the default branch.
                if (remote is not null && string.Equals(remote.Remote, host.Session.Hosting.Api?.Remote, StringComparison.Ordinal))
                {
                    items.Add(new MenuFlyoutSeparator());
                    if (current is not null && !string.Equals(
                            HostedBranch(new(SidebarRowKind.Local, current), host), CheckoutFlow.LocalName(remote),
                            StringComparison.Ordinal))
                    {
                        items.Add(PullRequestEntry(new(SidebarRowKind.Local, current), new(SidebarRowKind.Remote, name), host, actions));
                    }

                    items.Add(PullRequestEntry(new(SidebarRowKind.Remote, name), null, host, actions));
                }

                // Its remote as the refs read it (a remote's name may hold a slash: never split from the branch's).
                if (remote is not null)
                {
                    string fetched = remote.Remote;
                    items.Add(new MenuFlyoutSeparator());
                    items.Add(actions.Item($"Fetch {DisplayText.Sanitize(fetched)}",
                        () => _ = host.Session.FetchRemoteAsync(fetched)));
                    items.Add(new MenuFlyoutSeparator());
                    items.Add(DeleteRemote(remote, host, actions));
                }

                items.AddRange(Visibility("refs/remotes/" + name, true, true, host, actions));
                // The branch's name without its remote (0f65ae0): feature/x, not origin/feature/x.
                MenuFlyoutSubItem remoteCopy = Copy(
                    host, actions, ("Branch Name", remote is null ? name : CheckoutFlow.LocalName(remote)));
                if (remote is not null)
                    remoteCopy.Items.Add(CopyLink(remote, host, actions));
                items.Add(remoteCopy);
                break;
            case SidebarRowKind.Tag:
                items.AddRange(PushTag(name, host, actions));
                items.Add(actions.Item($"Delete {shown}…", () => _ = DeleteTagAsync(host, name), destructive: true));
                items.AddRange(DeleteRemoteTags(name, host, actions));
                items.AddRange(Visibility("refs/tags/" + name, true, false, host, actions));
                items.Add(Copy(host, actions, ("Tag Name", name)));
                break;
        }

        return items;
    }

    /// <summary>
    /// A tag's push to the remotes not known to have it (tag, GraphMenus.swift 892-906 at 888c259, 6fd6694): the repo's
    /// remotes (<see cref="RepoTabSession.Remotes"/>) whose listing in <see cref="RepoTabSession.RemoteTags"/> lacks the
    /// tag, or that have none (never listed, failed, pushing elsewhere than they fetch: unknown). One remote: "Push
    /// &lt;tag&gt; to &lt;remote&gt;"; several: a "Push &lt;tag&gt; to" submenu of the remotes' names; each runs
    /// <see cref="RepoTabSession.PushTagAsync"/>; then a separator. Nothing without such a remote.
    /// </summary>
    private static List<MenuFlyoutItemBase> PushTag(string name, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        RepoTabSession session = host.Session;
        string shown = DisplayText.Sanitize(name);
        List<string> remotes = [.. session.Remotes.Where(remote => KnownToHave(session, remote, name) != true)];
        if (remotes.Count == 0)
            return [];
        if (remotes.Count == 1)
        {
            string remote = remotes[0];
            return
            [
                actions.Item($"Push {shown} to {DisplayText.Sanitize(remote)}", () => _ = session.PushTagAsync(remote, name)),
                new MenuFlyoutSeparator(),
            ];
        }

        var submenu = new MenuFlyoutSubItem { Text = $"Push {shown} to" };
        foreach (string remote in remotes)
            submenu.Items.Add(actions.Item(DisplayText.Sanitize(remote), () => _ = session.PushTagAsync(remote, name)));
        return [submenu, new MenuFlyoutSeparator()];
    }

    /// <summary>A tag's "Delete &lt;tag&gt; from &lt;remote&gt;…" for each of the repo's remotes not known to lack it
    /// (its listing has the tag, or it has none: unknown; tag, GraphMenus.swift 895-896 and 911 at 888c259).</summary>
    private static List<MenuFlyoutItemBase> DeleteRemoteTags(
        string name, IRepoMenuHost host, TabContextMenu.MenuActions actions) =>
        [.. host.Session.Remotes.Where(remote => KnownToHave(host.Session, remote, name) != false)
            .Select(remote => DeleteRemoteTag(name, remote, host, actions))];

    /// <summary>Whether <paramref name="remote"/>'s last listing has the tag <paramref name="name"/>; null when its
    /// tags are unknown (no listing kept).</summary>
    private static bool? KnownToHave(RepoTabSession session, string remote, string name) =>
        session.RemoteTags.TryGetValue(remote, out IReadOnlyDictionary<string, string>? tags) ? tags.ContainsKey(name) : null;

    /// <summary>"Delete &lt;tag&gt; from &lt;remote&gt;…" (deleteRemoteTag, GraphMenus.swift 932-939 at 888c259):
    /// confirmed first (<see cref="DeleteRemoteTagAsync"/>).</summary>
    private static MenuFlyoutItem DeleteRemoteTag(
        string name, string remote, IRepoMenuHost host, TabContextMenu.MenuActions actions) =>
        actions.Item($"Delete {DisplayText.Sanitize(name)} from {DisplayText.Sanitize(remote)}…",
            () => _ = DeleteRemoteTagAsync(host, name, remote), destructive: true);

    /// <summary>A "Pull &lt;name&gt;" submenu's choices (pull at 888c259): the item's title and the mode.</summary>
    private static readonly (string Title, GitOperations.PullMode Mode)[] PullChoices =
    [
        ("Fast-forward if possible", GitOperations.PullMode.FastForward),
        ("Fast-forward only", GitOperations.PullMode.FastForwardOnly),
        ("Rebase", GitOperations.PullMode.Rebase),
    ];

    /// <summary>
    /// A local branch's Pull and Push (RepoMenus.local and pull, GraphMenus.swift 590-603 and 663-677 at 888c259):
    /// "Pull &lt;name&gt;" ▸ Fast-forward if possible, Fast-forward only, Rebase: the checked-out branch
    /// (<paramref name="isCurrent"/>) pulls as the Sync capsule does (<see cref="RepoTabSession.PullAsync"/>), another
    /// one without a checkout (<see cref="RepoTabSession.PullBranchAsync"/>). Disabled with its reason when it has no
    /// upstream, or one whose remote-tracking ref is gone ("&lt;name&gt; has no upstream."), and (Windows-only, as the
    /// Core refuses it before the fetch) when another worktree has it checked out ("&lt;name&gt; is checked out in
    /// &lt;folder&gt;. Pull it there."). Then "Push &lt;name&gt;" (<see cref="RepoTabSession.PushAsync"/>: to its
    /// upstream, else through the first-push form), enabled when it has a push target (a remote). While the tab's pull
    /// or push runs (the command bar's busy keys), "Pull" or "Push" is off with "Pull: running…" / "Push: running…" (the
    /// M6 carry-over; a Windows addition, the Mac leaves them on).
    /// </summary>
    private static List<MenuFlyoutItemBase> Sync(
        string name, bool isCurrent, RemoteBranch? upstream, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        RepoTabSession session = host.Session;
        string shown = DisplayText.Sanitize(name);
        WorktreeInfo? holder = isCurrent
            ? null
            : host.Worktrees.FirstOrDefault(info =>
                !info.IsCurrent && string.Equals(info.Worktree.Branch, "refs/heads/" + name, StringComparison.Ordinal));
        MenuFlyoutItemBase pull;
        // A pull or a push of the tab running: its item is off until it ends (the command bar's Pull and Push are).
        bool pulling = session.IsBusy(new WriteKey(WriteAction.Pull));
        bool pushing = session.IsBusy(new WriteKey(WriteAction.Push));
        if (upstream is null)
        {
            pull = actions.Item($"Pull {shown}", () => { }, enabled: false, toolTip: $"{shown} has no upstream.");
        }
        else if (pulling)
        {
            pull = actions.Item($"Pull {shown}", () => { }, enabled: false, toolTip: "Pull: running…");
        }
        else if (holder is not null)
        {
            pull = actions.Item($"Pull {shown}", () => { }, enabled: false,
                toolTip: $"{shown} is checked out in {DisplayText.Sanitize(holder.Name)}. Pull it there.");
        }
        else
        {
            var submenu = new MenuFlyoutSubItem { Text = $"Pull {shown}" };
            foreach ((string choice, GitOperations.PullMode mode) in PullChoices)
            {
                submenu.Items.Add(actions.Item(choice, () => _ = isCurrent
                    ? session.PullAsync(mode)
                    : session.PullBranchAsync(name, upstream, mode)));
            }

            pull = submenu;
        }

        return
        [
            pull,
            actions.Item($"Push {shown}", () => _ = session.PushAsync(name),
                enabled: !pushing && session.PushTargetOf(name) is not null, toolTip: pushing ? "Push: running…" : null),
        ];
    }

    /// <summary>
    /// A local branch's "Set Upstream" ▸ every remote branch the refs read (GraphMenus.swift 605-610 at 888c259), its
    /// <paramref name="upstream"/> (raw; null: none) checked; a pick sets it
    /// (<see cref="RepoTabSession.SetUpstreamAsync"/>, titled "Set the upstream of &lt;name&gt; to &lt;remote
    /// branch&gt;"). Disabled without a remote branch (Windows: an empty submenu would open on nothing).
    /// </summary>
    private static MenuFlyoutSubItem SetUpstream(
        string name, string? upstream, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        var submenu = new MenuFlyoutSubItem { Text = "Set Upstream" };
        // The palette's rows (a recorder) leave the choice list out: one item per remote branch for every branch.
        if (actions.IsRecording)
            return submenu;
        foreach (RemoteBranch remote in host.Refs?.RemoteBranches ?? [])
        {
            // The remote branch's name as the refs read it, never a typed one.
            string target = remote.Name;
            submenu.Items.Add(actions.Toggle(DisplayText.Sanitize(target),
                string.Equals(upstream, target, StringComparison.Ordinal),
                () => _ = host.Session.SetUpstreamAsync(name, target)));
        }

        submenu.IsEnabled = submenu.Items.Count > 0;
        return submenu;
    }

    /// <summary>"Delete &lt;remote&gt;/&lt;name&gt; from &lt;remote&gt;…" of <paramref name="branch"/> (deleteRemote,
    /// GraphMenus.swift 882-891 at 888c259): a remote branch's own, and a local branch's for its upstream.</summary>
    private static MenuFlyoutItem DeleteRemote(
        RemoteBranch branch, IRepoMenuHost host, TabContextMenu.MenuActions actions) =>
        actions.Item($"Delete {DisplayText.Sanitize(branch.Name)} from {DisplayText.Sanitize(branch.Remote)}…",
            () => _ = DeleteRemoteAsync(host, branch), destructive: true);

    /// <summary>
    /// A graph badge's <paramref name="entries"/> in one <paramref name="title"/> submenu when there are several (group,
    /// GraphMenus.swift 757-767 at 888c259): each item's title loses its leading "&lt;title&gt; " ("Delete main…" →
    /// "main…"; with <paramref name="capitalized"/> its next letter in upper case, "From main into dev…", 76522de); one
    /// entry stays as it is.
    /// </summary>
    private static List<MenuFlyoutItemBase> Group(string title, List<MenuFlyoutItemBase> entries, bool capitalized = false)
    {
        if (entries.Count <= 1)
            return entries;
        var submenu = new MenuFlyoutSubItem { Text = title };
        foreach (MenuFlyoutItemBase entry in entries)
        {
            if (entry is MenuFlyoutItem item && item.Text.StartsWith(title + " ", StringComparison.Ordinal))
            {
                string rest = item.Text[(title.Length + 1)..];
                item.Text = capitalized && rest.Length > 0 ? rest[..1].ToUpperInvariant() + rest[1..] : rest;
            }

            submenu.Items.Add(entry);
        }

        return [submenu];
    }

    /// <summary>A "Merge X into Y" submenu's choices (mergeChoices at 52c12c9): the item's title and the mode.</summary>
    internal static readonly (string Title, GitOperations.MergeMode Mode)[] MergeChoices =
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
    /// "Rebase &lt;current&gt; onto &lt;name&gt;" (Stash &amp; Rebase asked as <see cref="RebaseAsync"/> says). When
    /// another worktree has <paramref name="name"/> checked out (integrate and otherWorktree, GraphMenus.swift 712-742
    /// and 782-792 at 888c259), the two <paramref name="twoWay"/> entries run inside that worktree instead, titled "…
    /// (in worktree &lt;folder&gt;)", the fast-forward as a Fast-forward only merge there (journaled: Undo in that
    /// worktree's tab; <see cref="WindowManager.MergeInWorktreeAsync"/>), with the tooltip "Runs in worktree
    /// &lt;folder&gt;", or disabled with the Mac's reason (<see cref="MergeInWorktreeUnavailableReason"/>). Then
    /// "Interactive Rebase &lt;current&gt; onto &lt;name&gt;…" (GraphMenus.swift 713 and 747 at d4011a0): the rebase
    /// sheet of the current branch's commits that <paramref name="commit"/> (the branch's tip, a full id) lacks, off
    /// without a commit or while an operation is in progress.
    /// </summary>
    private static List<MenuFlyoutItemBase> Integrate(
        string name, string refName, string? commit, string current, bool twoWay, IRepoMenuHost host,
        TabContextMenu.MenuActions actions)
    {
        string shown = DisplayText.Sanitize(name);
        string into = DisplayText.Sanitize(current);
        string currentRef = "refs/heads/" + current;
        var items = new List<MenuFlyoutItemBase>
        {
            MergeSubmenu($"Merge {shown} into {into}", actions,
                mode => _ = host.Session.MergeIntoCurrentAsync(refName, name, current, mode)),
        };
        if (twoWay && OtherWorktree(name, host) is { } other)
        {
            // GraphMenus.swift 716-737 at 888c259: both run inside the worktree that has `name` checked out.
            string folder = other.Name;
            string? reason = MergeInWorktreeUnavailableReason(other);
            string tip = reason ?? $"Runs in worktree {DisplayText.Sanitize(folder)}";
            items.Add(MergeSubmenu($"Merge {into} into {shown}", actions,
                mode => _ = host.Manager.MergeInWorktreeAsync(host.Session, other.Path, name, currentRef, mode,
                    $"Merge {current} into {name} (in worktree {folder})"),
                enabled: reason is null, toolTip: tip));
            items.Add(actions.Item($"Fast-forward {shown} to {into}",
                () => _ = host.Manager.MergeInWorktreeAsync(host.Session, other.Path, name, currentRef,
                    GitOperations.MergeMode.FastForwardOnly, $"Fast-forward {name} to {current} (in worktree {folder})"),
                enabled: reason is null, toolTip: tip));
        }
        else if (twoWay)
        {
            items.Add(MergeSubmenu($"Merge {into} into {shown}", actions,
                mode => CheckoutFlow.StartMergeInto(host, name, currentRef, current, mode)));
            items.Add(actions.Item($"Fast-forward {shown} to {into}",
                () => _ = host.Session.FastForwardAsync(name, currentRef, current)));
        }

        items.Add(actions.Item($"Rebase {into} onto {shown}",
            () => _ = RebaseAsync(host, refName, $"Rebase {current} onto {name}")));
        string? rebaseReason = commit is null || !GitOperations.IsObjectID(commit)
            ? $"{name} has no commit."
            : host.Session.RebaseOntoUnavailableReason();
        items.Add(actions.Item($"Interactive Rebase {into} onto {shown}…",
            () => _ = InteractiveRebaseView.OpenAsync(host.XamlRoot, host.Session, new RebaseRequest.Onto(commit!, name)),
            enabled: rebaseReason is null, toolTip: rebaseReason is null ? null : DisplayText.Sanitize(rebaseReason)));
        return items;
    }

    /// <summary>A "Merge X into Y" submenu (<paramref name="title"/>, sanitized), each of <see cref="MergeChoices"/>
    /// calling <paramref name="merge"/> with its mode; <paramref name="enabled"/> and <paramref name="toolTip"/>
    /// (sanitized) go on each choice, as on the Mac.</summary>
    private static MenuFlyoutSubItem MergeSubmenu(
        string title, TabContextMenu.MenuActions actions, Action<GitOperations.MergeMode> merge, bool enabled = true,
        string? toolTip = null)
    {
        var submenu = new MenuFlyoutSubItem { Text = title };
        foreach ((string choice, GitOperations.MergeMode mode) in MergeChoices)
            submenu.Items.Add(actions.Item(choice, () => merge(mode), enabled: enabled, toolTip: toolTip));
        return submenu;
    }

    /// <summary>
    /// A branch badge <paramref name="source"/> dropped on another, <paramref name="target"/> (RepoMenus.drop,
    /// GraphMenus.swift 1230-1275 at d4ecc67): onto a local branch "Merge &lt;source&gt; into &lt;target&gt;" (each merge
    /// mode), then from a local branch "Rebase &lt;source&gt; onto &lt;target&gt;", then onto a local branch
    /// "Fast-forward &lt;target&gt; to &lt;source&gt;", then after a separator the Create Pull Request entry of source
    /// into target (<see cref="PullRequestEntry"/>). A merge into the checked-out branch merges there
    /// (<see cref="RepoTabSession.MergeIntoCurrentAsync"/>), into another one checks it out first
    /// (<see cref="CheckoutFlow.StartMergeInto"/>, the local changes carried, as that menu item does); a rebase of the checked-out
    /// branch runs as <see cref="RebaseAsync"/> (Stash &amp; Rebase asked), of another one checks it out first
    /// (<see cref="RepoTabSession.RebaseCheckingOutAsync"/>). The fast-forward of the checked-out branch is a journaled
    /// fast-forward-only merge (undoable), of another one <see cref="RepoTabSession.FastForwardAsync"/> (no checkout, as
    /// the Mac's <c>.fastForward</c>). A target another worktree has checked out takes the merge and the fast-forward
    /// inside that worktree (journaled there; <see cref="WindowManager.MergeInWorktreeAsync"/>, the M6 carry-over),
    /// with the tooltip "Runs in worktree &lt;folder&gt;", or both disabled with the Mac's reason. Nothing for the same
    /// ref, a tag, or a ref the refs read now no longer have. Names sanitized.
    /// </summary>
    public static List<MenuFlyoutItemBase> Drop(
        MenuRef source, MenuRef target, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        if (source == target || source.BranchName is not { } sourceName || target.BranchName is not { } targetName
            || !IsListed(source, host) || !IsListed(target, host))
        {
            return [];
        }

        string sourceRef = (source.Kind == SidebarRowKind.Local ? "refs/heads/" : "refs/remotes/") + sourceName;
        string targetRef = (target.Kind == SidebarRowKind.Local ? "refs/heads/" : "refs/remotes/") + targetName;
        string? current = host.Refs?.Head is Head.Branch head ? head.Name : null;
        bool targetIsCurrent = string.Equals(targetName, current, StringComparison.Ordinal);
        WorktreeInfo? other = target.Kind == SidebarRowKind.Local && !targetIsCurrent
            ? OtherWorktree(targetName, host)
            : null;
        string? otherReason = other is null ? null : MergeInWorktreeUnavailableReason(other);
        string? otherTip = other is null ? null : otherReason ?? $"Runs in worktree {DisplayText.Sanitize(other.Name)}";
        string from = DisplayText.Sanitize(sourceName);
        string into = DisplayText.Sanitize(targetName);
        RepoTabSession session = host.Session;
        var items = new List<MenuFlyoutItemBase>();
        if (target.Kind == SidebarRowKind.Local)
        {
            items.Add(MergeSubmenu($"Merge {from} into {into}", actions, mode =>
            {
                if (other is not null)
                {
                    _ = host.Manager.MergeInWorktreeAsync(session, other.Path, targetName, sourceRef, mode,
                        $"Merge {sourceName} into {targetName} (in worktree {other.Name})");
                }
                else if (targetIsCurrent)
                {
                    _ = session.MergeIntoCurrentAsync(sourceRef, sourceName, targetName, mode);
                }
                else
                {
                    CheckoutFlow.StartMergeInto(host, targetName, sourceRef, sourceName, mode);
                }
            }, enabled: otherReason is null, toolTip: otherTip));
        }

        if (source.Kind == SidebarRowKind.Local)
        {
            items.Add(actions.Item($"Rebase {from} onto {into}", () =>
            {
                string title = $"Rebase {sourceName} onto {targetName}";
                if (string.Equals(sourceName, current, StringComparison.Ordinal))
                    _ = RebaseAsync(host, targetRef, title);
                else
                    _ = session.RebaseCheckingOutAsync(sourceName, targetRef, title);
            }));
        }

        if (target.Kind == SidebarRowKind.Local)
        {
            items.Add(actions.Item($"Fast-forward {into} to {from}", () =>
            {
                string title = $"Fast-forward {targetName} to {sourceName}";
                if (other is not null)
                {
                    _ = host.Manager.MergeInWorktreeAsync(session, other.Path, targetName, sourceRef,
                        GitOperations.MergeMode.FastForwardOnly, $"{title} (in worktree {other.Name})");
                }
                else if (targetIsCurrent)
                {
                    // The checked-out branch moves with a journaled fast-forward-only merge, so it can be undone.
                    _ = session.MergeIntoCurrentAsync(
                        sourceRef, sourceName, targetName, GitOperations.MergeMode.FastForwardOnly, title);
                }
                else
                {
                    _ = session.FastForwardAsync(targetName, sourceRef, sourceName);
                }
            }, enabled: otherReason is null, toolTip: otherTip));
        }

        items.Add(new MenuFlyoutSeparator());
        items.Add(PullRequestEntry(source, target, host, actions));
        return items;
    }

    /// <summary><paramref name="item"/> (a local or a remote branch) is in the refs read now.</summary>
    private static bool IsListed(MenuRef item, IRepoMenuHost host) => item.Kind switch
    {
        SidebarRowKind.Local => host.Refs?.LocalBranches.Any(
            branch => string.Equals(branch.Name, item.Name, StringComparison.Ordinal)) == true,
        SidebarRowKind.Remote => host.Refs?.RemoteBranches.Any(
            branch => string.Equals(branch.Name, item.Name, StringComparison.Ordinal)) == true,
        _ => false,
    };

    /// <summary>The other worktree that has the local branch <paramref name="name"/> checked out (otherWorktree,
    /// GraphMenus.swift 789-792 at 888c259); null when none, or the list is not read yet.</summary>
    private static WorktreeInfo? OtherWorktree(string name, IRepoMenuHost host) =>
        host.Worktrees.FirstOrDefault(info =>
            !info.IsCurrent && string.Equals(info.Worktree.Branch, "refs/heads/" + name, StringComparison.Ordinal));

    /// <summary>
    /// Why a merge cannot run inside the worktree <paramref name="info"/>, in the Mac's words (sanitized); null when it
    /// can (mergeInWorktreeUnavailableReason, GraphMenus.swift 1190-1196 at 888c259; a lock only blocks prune, move and
    /// remove, a dirty worktree is left to git). Only its prunable mark, as the list read it: the Mac's folder check
    /// ("The folder of worktree &lt;name&gt; is missing.") is the write's own re-check, off the UI thread, so the menu
    /// never probes a path of the repo's own list (git marks a worktree whose folder is gone prunable).
    /// </summary>
    private static string? MergeInWorktreeUnavailableReason(WorktreeInfo info) =>
        info.Worktree.IsPrunable
            ? $"Its worktree {DisplayText.Sanitize(info.Name)} is gone: Prune Worktrees removes its record."
            : null;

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
    /// A graph badge's menu (the Mac's RepoMenus.badge at 52c12c9 keeps its ref part): <see cref="Ref"/> (grouped), then
    /// for a branch other than the checked-out one at <paramref name="hash"/> (null: no compare), "Compare with Current
    /// Branch" (<paramref name="compare"/>, as the commit menu's ref submenu has it). On a commit's row the ref's own AI
    /// submenu gives way to the badge's (RepoMenus.badge, GraphMenus.swift 533-566 at d4ecc67; the M9 carry-over): a
    /// local branch's Explain / Add to AI Chat and the commit's (a remote branch's and a tag's badge: the commit's
    /// alone), then Catch Up for the commit (<see cref="GraphMenus.CatchUpEntries"/>, the selected commits of
    /// <paramref name="selection"/> for "Catch Up on N Commits…"), ending the menu as on the Mac. The commit's other items
    /// stay on the row's menu.
    /// </summary>
    public static List<MenuFlyoutItemBase> Badge(
        SidebarRowKind kind, string name, string? hash, IRepoMenuHost host, TabContextMenu.MenuActions actions,
        Action<CompareTarget> compare, IReadOnlyList<GraphItem>? selection = null)
    {
        List<MenuFlyoutItemBase> items = Ref(kind, name, host, actions, grouped: true);
        if (hash is null)
            return items;
        items.RemoveAll(item => item is MenuFlyoutSubItem { Text: "AI" });
        if (kind != SidebarRowKind.Tag && host.Refs is { } refs)
        {
            LocalBranch? current = refs.Head is Head.Branch head
                ? refs.LocalBranches.FirstOrDefault(
                    branch => string.Equals(branch.Name, head.Name, StringComparison.Ordinal))
                : null;
            bool isCurrent = kind == SidebarRowKind.Local
                && string.Equals(current?.Name, name, StringComparison.Ordinal);
            if (!isCurrent && GraphMenus.WithCurrent(current, name, hash) is { } target)
            {
                items.Add(new MenuFlyoutSeparator());
                items.Add(actions.Item("Compare with Current Branch", () => compare(target)));
            }
        }

        if (!AISetup.Shared.ShowFeatures)
            return items;
        RepoTabSession session = host.Session;
        List<GraphMenus.AITarget> targets = kind == SidebarRowKind.Local ? [GraphMenus.AIBranch(name, session)] : [];
        // The commit's target as the row's menu has it: the selected commits when this one is among several.
        List<string> selected =
            [.. (selection ?? []).Where(item => item.Kind == GraphItemKind.Commit).Select(item => item.Id)];
        targets.Add(GraphMenus.AICommit(hash, selected, session));
        items.AddRange(GraphMenus.AIMenu(targets, actions, GraphMenus.CatchUpEntries(hash, selected, host)));
        return items;
    }

    // Pull requests (GraphMenus.swift 1258-1365 at 76522de) and the web links (796-857).

    /// <summary>A branch or tag a pull request menu entry names (the Mac's <c>SidebarItem</c>): its kind and its short
    /// name (a remote branch's with its remote), raw.</summary>
    internal readonly record struct MenuRef(SidebarRowKind Kind, string Name)
    {
        /// <summary>The branch's name; null for a tag (SidebarItem.branchName).</summary>
        public string? BranchName => Kind == SidebarRowKind.Tag ? null : Name;
    }

    /// <summary>"Push &lt;branch&gt; and Create Pull Request…"'s push (the Mac's <c>Write.push</c> of
    /// pushBeforePullRequest): the local <paramref name="Branch"/> to <paramref name="Remote"/> as
    /// <paramref name="RemoteBranch"/> (null: the same name), with <c>-u</c> as <paramref name="SetUpstream"/>.</summary>
    internal sealed record PullRequestPush(string Branch, string Remote, string? RemoteBranch, bool SetUpstream);

    /// <summary>
    /// The branch on the tab's hosting remote that <paramref name="item"/> stands for, by its name there (gitHubBranch,
    /// 1263-1278): a remote branch of that remote, a local branch's upstream on it, or else the remote branch of the
    /// same name. Null when it is not on that remote (or no account is connected): the host opens a pull request only
    /// from a branch it has.
    /// </summary>
    internal static string? HostedBranch(MenuRef item, IRepoMenuHost host)
    {
        if (host.Session.Hosting.Api is not { Remote: var remote } || host.Refs is not { } refs)
            return null;
        List<RemoteBranch> remoteBranches =
            [.. refs.RemoteBranches.Where(branch => string.Equals(branch.Remote, remote, StringComparison.Ordinal))];
        RemoteBranch? found;
        switch (item.Kind)
        {
            case SidebarRowKind.Local:
                string? upstream = refs.LocalBranches
                    .FirstOrDefault(branch => string.Equals(branch.Name, item.Name, StringComparison.Ordinal))?.Upstream;
                found = remoteBranches.FirstOrDefault(branch => string.Equals(branch.Name, upstream, StringComparison.Ordinal))
                    ?? remoteBranches.FirstOrDefault(branch => string.Equals(branch.Name, $"{remote}/{item.Name}", StringComparison.Ordinal));
                break;
            case SidebarRowKind.Remote:
                found = remoteBranches.FirstOrDefault(branch => string.Equals(branch.Name, item.Name, StringComparison.Ordinal));
                break;
            default:
                return null;
        }

        return found is null ? null : CheckoutFlow.LocalName(found);
    }

    /// <summary>
    /// The entry that opens the Create Pull Request form for <paramref name="head"/> into <paramref name="base"/> (else
    /// the default branch; pullRequestEntry, 1283-1305). A local head the host lacks, or with commits its branch there
    /// lacks, is pushed first ("Push X and Create Pull Request…", <see cref="PushBeforePullRequest"/>): the form opens
    /// once the push went through, never after a refused one. The title names the head when it is not plain from the
    /// menu: with a base, a local branch that is not checked out, or a remote branch. Disabled with the Mac's reason
    /// (<see cref="CreatePullRequestUnavailableReason"/>). Names sanitized.
    /// </summary>
    internal static MenuFlyoutItem PullRequestEntry(
        MenuRef head, MenuRef? @base, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        string headName = DisplayText.Sanitize(head.BranchName ?? "");
        string into = @base?.BranchName is { } baseName ? " into " + DisplayText.Sanitize(baseName) : "";
        string? current = host.Refs?.Head is Head.Branch checkedOut ? checkedOut.Name : null;
        // A remote head is named too: its menu also offers the checked-out branch into it.
        bool namesHead = head.Kind != SidebarRowKind.Local
            || @base is not null || !string.Equals(head.Name, current, StringComparison.Ordinal);
        PullRequestPush? push = head.Kind == SidebarRowKind.Local ? PushBeforePullRequest(head.Name, host) : null;
        string? reason = CreatePullRequestUnavailableReason(head, @base, host, pushing: push is not null);
        string? toolTip = reason is null ? null : DisplayText.Sanitize(reason);
        string noun = CreatePrDialog.Capitalized(host.Session.Hosting.Kind.PullRequestNoun);
        if (push is null)
        {
            return actions.Item($"Create {noun}{(namesHead ? " from " + headName : "")}{into}…",
                () => OpenCreatePullRequest(head, @base, host, null), enabled: reason is null, toolTip: toolTip);
        }

        return actions.Item($"Push {headName} and Create {noun}{into}…",
            () => _ = PushThenCreateAsync(push, head, @base, host), enabled: reason is null, toolTip: toolTip);
    }

    /// <summary>
    /// The push the local branch <paramref name="name"/> needs before it can head a pull request
    /// (pushBeforePullRequest, 1311-1322): to the hosting remote when the host has no branch for it (setting the
    /// upstream when it has none or it is gone), or to its upstream there when it is ahead of it. Null when the host has
    /// all its commits, when its branch there has commits it lacks (that push would be refused), when its branch there
    /// is only a same-name branch that is not its upstream (ahead/behind count against the upstream only), or without a
    /// connected account.
    /// </summary>
    internal static PullRequestPush? PushBeforePullRequest(string name, IRepoMenuHost host)
    {
        if (host.Session.Hosting.Api is not { Remote: var remote }
            || host.Refs?.LocalBranches.FirstOrDefault(branch => string.Equals(branch.Name, name, StringComparison.Ordinal))
                is not { } branch)
        {
            return null;
        }

        if (HostedBranch(new MenuRef(SidebarRowKind.Local, name), host) is not { } hostedName)
            return new PullRequestPush(name, remote, null, branch.Upstream is null || branch.UpstreamGone);
        if (!string.Equals(branch.Upstream, $"{remote}/{hostedName}", StringComparison.Ordinal) || branch.Ahead <= 0
            || branch.Behind != 0)
        {
            return null;
        }

        return new PullRequestPush(name, remote, hostedName, false);
    }

    /// <summary>
    /// Why Create Pull Request… is disabled for <paramref name="head"/> (into <paramref name="base"/>, or the default
    /// branch; createPullRequestUnavailableReason, 1324-1354), in the Mac's words: no connected account (by the hosting
    /// connection), or a head that is not on the hosting remote and is not <paramref name="pushing"/> there first, a
    /// base the host lacks, both the same branch. Null when it can run. Raw (names unsanitized).
    /// </summary>
    internal static string? CreatePullRequestUnavailableReason(
        MenuRef head, MenuRef? @base, IRepoMenuHost host, bool pushing = false)
    {
        HostingStore store = host.Session.Hosting;
        if (store.Api is not { Remote: var remote })
        {
            string? hostedHost = HostedRemoteHost(host.Session);
            return store.Connection switch
            {
                HostingConnection.Resolving => "The account is still connecting.",
                HostingConnection.NoRemote when hostedHost is null => "No remote of this repository has a connected account.",
                HostingConnection.NotConnected { Account: { } account } =>
                    $"{HostingStore.ProviderName(account)} is not connected for this tab: connect it in Settings › Integrations.",
                _ => "Connect an account" + (hostedHost is null ? "" : $" for {hostedHost}")
                    + " to this tab's profile in Settings › Integrations.",
            };
        }

        string noun = store.Kind.PullRequestNoun.ToLowerInvariant();
        if (head.BranchName is not { } headName)
            return $"Only a branch can be a {noun}'s head.";
        string? headBranch = HostedBranch(head, host);
        if (headBranch is null && !pushing)
            return $"Push {headName} to {remote} first: the host opens a {noun} only from a branch it has.";
        if (@base is not { } target)
        {
            // The form's base is another branch of the hosting remote: without one, its Base picker is empty.
            bool others = host.Refs?.RemoteBranches.Any(branch =>
                string.Equals(branch.Remote, remote, StringComparison.Ordinal)
                && !string.Equals(CheckoutFlow.LocalName(branch), headBranch, StringComparison.Ordinal)) == true;
            return others ? null : $"{remote} has no other branch for {headName} to go into.";
        }

        if (HostedBranch(target, host) is not { } baseBranch)
            return $"{target.BranchName ?? "The target"} is not on {remote}: a {noun} goes into a branch the host has.";
        return string.Equals(headBranch, baseBranch, StringComparison.Ordinal) ? $"Both are the same branch on {remote}." : null;
    }

    /// <summary>Opens the Create Pull Request form for <paramref name="head"/> (and <paramref name="base"/>, else the
    /// default branch), by their names on the hosting remote (openCreatePullRequest, 1359-1362); after a push whose
    /// refs are not in yet, the head is <paramref name="pushedAs"/> (the name it was pushed as).</summary>
    private static void OpenCreatePullRequest(MenuRef head, MenuRef? @base, IRepoMenuHost host, string? pushedAs)
    {
        if ((HostedBranch(head, host) ?? pushedAs) is not { } headBranch)
            return;
        string? baseBranch = @base is { } target ? HostedBranch(target, host) : null;
        _ = CreatePrDialog.OpenAsync(host.XamlRoot, host.Session, new PullRequestForm(headBranch, baseBranch),
            host.Manager.GraphLook.DateFormat);
    }

#if HISTQ_QA
    /// <summary>QA (<c>-HistqPrRun stub</c>, task 10.6): what a click on <see cref="PullRequestEntry"/> without a push
    /// runs (its menu's flyout never shows in the probe, so the item's own Click never fires; the probe checks the entry
    /// is listed and enabled first).</summary>
    internal static void QaOpenCreatePullRequest(MenuRef head, MenuRef? @base, IRepoMenuHost host) =>
        OpenCreatePullRequest(head, @base, host, null);

#endif
    /// <summary>"Push X and Create Pull Request…": the push through the tab's push flow (footer status, toasts, the
    /// Force Push offer), then the form, only once the push went through (the Mac's <c>session.run(push) { … }</c>).
    /// Never throws.</summary>
    private static async Task PushThenCreateAsync(PullRequestPush push, MenuRef head, MenuRef? @base, IRepoMenuHost host)
    {
        try
        {
            if (await host.Session.PushForPullRequestAsync(push.Branch, push.Remote, push.RemoteBranch, push.SetUpstream))
                OpenCreatePullRequest(head, @base, host, push.RemoteBranch ?? push.Branch);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Push and create pull request", error);
        }
    }

    /// <summary>The host of the first https remote whose URL names a hosted repository on a host the profile has no
    /// account for (RepoSession.hostedRemoteHost, <see cref="PrListSection.HostedRemoteHost"/>); null when none
    /// does.</summary>
    private static string? HostedRemoteHost(RepoTabSession session)
    {
        var remotes = new List<HostingRemote>();
        foreach (string name in session.RemoteNames ?? [])
        {
            if (session.RemoteUrlOf(name) is { } url)
                remotes.Add(new HostingRemote(name, url));
        }

        return PrListSection.HostedRemoteHost(
            session.CurrentProfile,
            [.. remotes.Where(remote => remote.Name == "origin"), .. remotes.Where(remote => remote.Name != "origin")]);
    }

    /// <summary>
    /// The web page of <paramref name="target"/> (a branch, a commit) of the repository <paramref name="remote"/>'s URL
    /// names (webLink, 798-832): the connected provider's page when <paramref name="remote"/> is its remote, else in
    /// GitHub's URL layout (<c>https://&lt;host&gt;/&lt;owner&gt;/&lt;repo&gt;</c> and <c>/tree/…</c>,
    /// <c>/commit/…</c>), owner and repository plain ASCII (a Bitbucket account's host too, as on the Mac). Null when
    /// the URL names no host/owner/repo, and (until their clients land, phases 11 and 15) when the profile's account on
    /// the remote's host is a GitLab or Azure DevOps one, whose layouts differ. No request, no token.
    /// </summary>
    internal static string? WebLink(string remote, HostedWebTarget target, IRepoMenuHost host)
    {
        RepoTabSession session = host.Session;
        if (session.Hosting.Api is { } api && string.Equals(api.Remote, remote, StringComparison.Ordinal))
            return api.Client.WebURL(target, api.Repository)?.AbsoluteUri;
        if (session.RemoteUrlOf(remote) is not { } url || RemoteUrl.Parse(url) is not { } parsed)
            return null;
        if (session.CurrentProfile?.AccountForHost(parsed.Host) is { Kind: HostingKind.GitLab or HostingKind.AzureDevOps })
            return null;
        if (parsed.Segments is not [var owner, var repo] || !IsSafeSegment(owner, "-_") || !IsSafeSegment(repo, "-_."))
            return null;
        string? path = target switch
        {
            HostedWebTarget.Repository => "",
            HostedWebTarget.Branch branch => "/tree/" + string.Join("/", branch.Name.Split('/').Select(Uri.EscapeDataString)),
            HostedWebTarget.Commit commit when commit.Sha.Length > 0 && commit.Sha.All(char.IsAsciiHexDigit) => "/commit/" + commit.Sha,
            HostedWebTarget.PullRequest pull => "/pull/" + pull.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            HostedWebTarget.Issue issue => "/issues/" + issue.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => null,
        };
        return path is null ? null : $"https://{parsed.Host}/{owner}/{repo}{path}";
    }

    /// <summary>ASCII letters, digits and <paramref name="extra"/>: an owner (<c>-_</c>) or repository name
    /// (<c>-_.</c>) put into a link as it is.</summary>
    private static bool IsSafeSegment(string text, string extra) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || extra.Contains(c, StringComparison.Ordinal));

    /// <summary>Why a link is off: "The URL of &lt;remote&gt; is not a host/owner/repository URL." (sanitized).</summary>
    internal static string NoWebLink(string remote) =>
        DisplayText.Sanitize($"The URL of {remote} is not a host/owner/repository URL.");

    /// <summary>Copy › "Link to &lt;remote branch&gt;": its page on the remote's host (copyLink, 845-851).</summary>
    private static MenuFlyoutItem CopyLink(RemoteBranch branch, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        string? link = WebLink(branch.Remote, new HostedWebTarget.Branch(CheckoutFlow.LocalName(branch)), host);
        string title = $"Link to {DisplayText.Sanitize(branch.Name)}";
        return actions.Item(title, () =>
        {
            if (link is not null)
                host.Copy(link, "Link");
        }, enabled: link is not null, toolTip: link is null ? NoWebLink(branch.Remote) : null);
    }

    /// <summary>The remote a commit's link points at (linkRemote, 854-857): the connected provider's remote, else
    /// <c>origin</c>, else the first one; null without a remote.</summary>
    internal static string? LinkRemote(IRepoMenuHost host)
    {
        RepoTabSession session = host.Session;
        if (session.Hosting.Api is { } api)
            return api.Remote;
        IReadOnlyList<string> remotes = session.Remotes;
        return remotes.Contains("origin", StringComparer.Ordinal) ? "origin" : remotes.FirstOrDefault();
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

    /// <summary>Delete &lt;tag&gt; from &lt;remote&gt;… (deleteRemoteTag, GraphMenus.swift 932-939 at 888c259): "Delete
    /// tag &lt;name&gt; from the remote &lt;remote&gt;?" (destructive, Cancel by default), then the remote delete
    /// (<see cref="RepoTabSession.DeleteRemoteTagAsync"/>, titled "Delete &lt;tag&gt; from &lt;remote&gt;").</summary>
    private static async Task DeleteRemoteTagAsync(IRepoMenuHost host, string name, string remote)
    {
        try
        {
            if (host.XamlRoot is not { } root
                || !await ConfirmDialog.AskAsync(root,
                    new DialogText("Delete tag ").Code(name).Text(" from the remote ").Code(remote).Text("?"),
                    new DialogText("The tag is deleted on ").Code(remote).Text(" for everyone."),
                    "Delete Remote Tag"))
            {
                return;
            }

            await host.Session.DeleteRemoteTagAsync(remote, name);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Delete Remote Tag (not run)", error);
        }
    }

    /// <summary>Delete &lt;remote&gt;/&lt;name&gt; from &lt;remote&gt;… (deleteRemote, GraphMenus.swift 882-891 at
    /// 888c259): "Delete &lt;name&gt; from the remote &lt;remote&gt;?" (destructive, Cancel by default), then the remote
    /// delete (<see cref="RepoTabSession.DeleteRemoteBranchAsync"/>, titled "Delete &lt;remote&gt;/&lt;name&gt;").</summary>
    private static async Task DeleteRemoteAsync(IRepoMenuHost host, RemoteBranch branch)
    {
        try
        {
            string name = CheckoutFlow.LocalName(branch);
            if (host.XamlRoot is not { } root
                || !await ConfirmDialog.AskAsync(root,
                    new DialogText("Delete ").Code(name).Text(" from the remote ").Code(branch.Remote).Text("?"),
                    new DialogText("The branch is deleted on ").Code(branch.Remote)
                        .Text(" for everyone. This cannot be undone from here."),
                    "Delete Remote Branch"))
            {
                return;
            }

            await host.Session.DeleteRemoteBranchAsync(branch.Remote, name);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Delete Remote Branch (not run)", error);
        }
    }

    /// <summary>Delete &lt;name&gt; and &lt;remote&gt;/&lt;name&gt;… (GraphMenus.swift 641-649 at 888c259): "Delete
    /// &lt;name&gt; and &lt;remote&gt;/&lt;name&gt;?" (destructive, Cancel by default), then the local branch and its
    /// <paramref name="upstream"/> in one operation (<see cref="RepoTabSession.DeleteBranchAndRemoteAsync"/>).</summary>
    private static async Task DeleteBothAsync(IRepoMenuHost host, string name, RemoteBranch upstream)
    {
        try
        {
            string remoteBranch = CheckoutFlow.LocalName(upstream);
            if (host.XamlRoot is not { } root
                || !await ConfirmDialog.AskAsync(root,
                    new DialogText("Delete ").Code(name).Text(" and ").Code(upstream.Name).Text("?"),
                    new DialogText("The local branch is deleted, then ").Code(remoteBranch).Text(" is deleted on ")
                        .Code(upstream.Remote).Text(" for everyone. The remote branch cannot be brought back."),
                    "Delete Both"))
            {
                return;
            }

            await host.Session.DeleteBranchAndRemoteAsync(name, upstream.Remote, remoteBranch);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Delete Both (not run)", error);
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
    /// The menu of a tag only <paramref name="remotes"/> have (remoteOnlyTag, GraphMenus.swift 919-931 at 888c259;
    /// <paramref name="name"/> and the remotes raw): "Fetch from &lt;remote&gt;" for each, then "Delete &lt;tag&gt; from
    /// &lt;remote&gt;…" for each (the tag menu's confirm), then Copy › Tag Name.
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
        foreach (string remote in remotes)
            items.Add(DeleteRemoteTag(name, remote, host, actions));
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
