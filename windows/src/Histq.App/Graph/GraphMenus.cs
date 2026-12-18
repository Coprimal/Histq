// The graph rows' read-only menus (ported from RepoMenus in App/Graph/GraphMenus.swift at 6fa6d40): a commit's Copy
// submenu (SHA, Short SHA, Message: the subject, a blank line and the body), its author's Filter by This Author
// (checked while the graph is filtered by them; picked again, every author shows), Set Author Emoji… and Remove Author
// Emoji, then a submenu per ref at the commit ("Branch main", "Remote Branch origin/main", "Tag v1.0") with that
// ref's menu (RefMenus: checkout, a local branch's Pull <name> ▸ and Push <name> (GraphMenus.swift 590-603 and 663-677
// at 888c259), merge, rebase, rename, delete, hide, solo, pin, copy its name); a stash's Copy SHA.
// The commit menu starts with "Checkout <branch>" for each local branch at the commit (off for the checked-out one)
// and "Checkout This Commit (Detached)…" (off while HEAD is detached there), and has "Create Here" (Branch…, Tag…) and "Reset <branch> to
// Here" (Soft…, Mixed…, Hard…) after the compares, with "Cherry-pick Commit" (off on HEAD's commit) and "Revert Commit"
// between them ("Cherry-pick Merge…" and "Revert Merge…" on a merge, which ask for its mainline parent: the Mac always
// takes parent 1) (RepoMenus.commit, GraphMenus.swift 340-366 at 52c12c9; each through CheckoutFlow or a form of
// OperationDialogs, then the session's write); after them "Squash N Commits…" (the clicked row of a multi-selection) and
// "Interactive Rebase from Here…", each off with the Mac's reason, open the rebase sheet (GraphMenus.swift 370-379 at
// d4011a0; InteractiveRebaseView). The other operations come with their milestones. The commit's Copy › "Link on
// <remote>" (GraphMenus.swift 394-399 and webLink 796-857 at 76522de: the connected provider's page, else GitHub's URL
// layout; RefMenus.WebLink). Patches (ported from GraphMenus.swift at 888c259: wipPatch 214-245, filePatch
// 246-259, the commit menu's Copy as Patch / Save as Patch… 400-415, patchSelection 451-467): the commit menu's "Copy as
// Patch" and "Save as Patch…" ("Copy N Commits as Patch" on the clicked row of a multi-selection), off with the reason
// for a merge or a selection that is not only commits; the WIP row's "Copy as Patch" and "Save as Patch" submenus by
// part; a file's (FilePatch). The badge's Patch submenu is not here: the badge menu has no commit items on Windows. A
// right click on a badge opens its ref's menu instead (RefMenus.Badge, the repo layout picks it). The compares (App/Graph/GraphMenus.swift at
// fa39b0c): "Compare" on a row of a two-row selection comparePair accepts (the WIP row's menu too), "Compare with
// Working Tree" on a commit, "Compare with Current Branch" in the submenu of a branch other than the checked-out one.
// Every compare is between full object ids (a branch at the commit the refs gave it), labelled with the names. The WIP
// row's menu has "Stash All Changes", the patch submenus, the AI submenu and ends with "Discard All Changes…"
// (RepoMenus.wip at 52c12c9), which the repo layout confirms and runs through its session. The "AI" submenu
// (GraphMenus.swift 1596-1702 at ee39bcc: Explain and Add to AI Chat) follows the commit menu's patch items (the
// selected commits when the clicked row is one of several), the WIP row's patch submenus (Staged and Unstaged, each off
// when empty), a local branch's visibility (RefMenus) and a commit's file row's patch items (AIFile); hidden while Show
// AI features is off. Catch Up (GraphMenus.swift 1636-1659 catchUpEntries at ee39bcc): "Catch Up From Here…" and, on
// a row of a multi-selection, "Catch Up on N Commits…" end the commit row's AI submenu after a separator, and a graph
// badge's (RefMenus.Badge: on a commit's row its AI submenu holds a local branch's items and the commit's, a remote
// branch's or tag's the commit's, then Catch Up; GraphMenus.swift 533-566 at d4ecc67); each opens the Catch Up sheet. A stash row's menu, in the graph
// and the sidebar's Stashes card (RepoMenus.stash at 52c12c9): Apply Stash, Pop Stash, Drop Stash… (confirmed), Copy
// SHA, each on that row's stash by its hash; a stash file's Apply This File (RepoMenus.stashFile at 52c12c9). A
// reflog row's menu (RepoMenus.reflog at 52c12c9): Checkout This Commit (Detached)… (confirmed), Create Branch Here…,
// Copy SHA.
using Histq.App.AI;
using Histq.App.Rebase;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Shell.Tabs;
using Histq.App.Sidebar;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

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
        GraphItemKind.Stash => RefMenus.Build(actions => StashRow(item.Id, data.Snapshot.Stashes, host, actions)),
        GraphItemKind.Wip => RefMenus.Build(actions => Wip(item, data, selection, compare, discardAll, host, actions)),
        _ => null,
    };

    /// <summary>"File History" and "Blame" of a tracked file at <paramref name="revision"/> (null: HEAD's history, the
    /// working tree's blame), opened in the graph's place with its placeholder at once (fileTools in
    /// App/Graph/GraphMenus.swift at 52c12c9): disabled until the session has its first rows, or for a path that is not
    /// safe. <paramref name="blame"/> false leaves Blame out (a deleted file has no lines to blame).</summary>
    public static List<MenuFlyoutItemBase> FileTools(
        string path, string? revision, bool blame, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        RepoTabSession session = host.Session;
        bool enabled = session.HasRows && RepoPath.IsSafe(path);
        List<MenuFlyoutItemBase> items =
        [
            actions.Item("File History", () => session.SelectTool(new RepoTool.History(path, revision, Follow: false)),
                enabled: enabled),
        ];
        if (blame)
            items.Add(actions.Item("Blame", () => session.SelectTool(new RepoTool.Blame(path, revision)), enabled: enabled));
        return items;
    }

    /// <summary>What a disabled stash item says while <see cref="RepoTabSession.StashesStale"/>.</summary>
    internal const string StashesStaleReason = "Reading the stashes again…";

    /// <summary>The WIP row's menu: Compare (a two-row selection), Stash All Changes (titled "Stash", as the command
    /// bar's), Copy as Patch ▸ and Save as Patch ▸ (<see cref="WipPatch"/>), AI ▸ (<see cref="AIWorkingTree"/>), then
    /// Discard All Changes….</summary>
    internal static List<MenuFlyoutItemBase> Wip(
        GraphItem item, GraphData data, IReadOnlyList<GraphItem> selection, Action<CompareTarget> compare,
        Action? discardAll, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        List<MenuFlyoutItemBase> items = CompareSelection(item, data, selection, compare, actions);
        RepoTabSession session = host.Session;
        bool stale = session.StashesStale;
        items.Add(new MenuFlyoutSeparator());
        items.Add(actions.Item("Stash All Changes", () => _ = session.StashAllAsync(),
            enabled: !stale && !session.IsBusy(new WriteKey(WriteAction.Stash)), toolTip: stale ? StashesStaleReason : null));
        items.Add(new MenuFlyoutSeparator());
        items.AddRange(WipPatch(host, actions));
        items.AddRange(AIMenu(AIWorkingTree(session), actions));
        if (discardAll is not null)
        {
            items.Add(new MenuFlyoutSeparator());
            items.Add(actions.Item("Discard All Changes…", discardAll, destructive: true));
        }

        return items;
    }

    /// <summary>
    /// A stash row's menu (RepoMenus.stash at 52c12c9), in the graph and the sidebar: Apply Stash, Pop Stash, Drop
    /// Stash… (asks first), Copy SHA, each acting on the stash of commit <paramref name="hash"/> (git's
    /// <c>stash@{n}</c> is looked up in the lane, so a stash list that moved on never hits another stash). Its selector
    /// from <paramref name="stashes"/> (the data the menu opened on) titles the operations ("Apply stash@{1}"; "stash"
    /// when it is not listed). The writes are off while <see cref="RepoTabSession.StashesStale"/>.
    /// </summary>
    public static List<MenuFlyoutItemBase> StashRow(
        string hash, IReadOnlyList<Stash> stashes, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        RepoTabSession session = host.Session;
        Stash? stash = stashes.FirstOrDefault(each => string.Equals(each.Hash, hash, StringComparison.Ordinal));
        string? selector = stash?.Selector;
        bool enabled = !session.StashesStale;
        string? reason = enabled ? null : StashesStaleReason;
        return
        [
            actions.Item("Apply Stash", () => _ = session.ApplyStashAsync(hash, selector), enabled, reason),
            actions.Item("Pop Stash", () => _ = session.PopStashAsync(hash, selector), enabled, reason),
            new MenuFlyoutSeparator(),
            actions.Item("Drop Stash…", () => _ = ConfirmDropAsync(host, hash, stash), enabled, reason,
                destructive: true),
            new MenuFlyoutSeparator(),
            actions.Item("Copy SHA", () => host.Copy(hash, "SHA")),
        ];
    }

    /// <summary>
    /// A reflog row's menu (RepoMenus.reflog, GraphMenus.swift 1135-1146 at 52c12c9): its commit <paramref name="hash"/>,
    /// which may be in no branch any more, checked out detached (confirmed first, through
    /// <see cref="CheckoutFlow.StartDetached"/>, with the commit's subject when <paramref name="data"/> has its row; off
    /// when HEAD is detached there already), Create Branch Here… (the Create Branch form, then the branch), Copy SHA.
    /// </summary>
    public static List<MenuFlyoutItemBase> Reflog(
        string hash, GraphData? data, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        RepoSnapshot? snapshot = data?.Snapshot;
        string? subject = snapshot is not null && snapshot.CommitIndex.TryGetValue(hash, out int index)
            && index < snapshot.Commits.Count
                ? snapshot.Commits[index].Subject
                : null;
        Refs? refs = data?.Refs ?? host.Refs;
        bool detachedHere = refs?.Head is Head.Detached { Commit: { } at } && at == hash;
        string shortHash = hash[..Math.Min(7, hash.Length)];
        return
        [
            actions.Item("Checkout This Commit (Detached)…", () => CheckoutFlow.StartDetached(host, hash, subject),
                enabled: !detachedHere),
            actions.Item("Create Branch Here…", () => _ = CreateBranchAsync(host, hash, shortHash)),
            new MenuFlyoutSeparator(),
            actions.Item("Copy SHA", () => host.Copy(hash, "SHA")),
        ];
    }

    /// <summary>Drop Stash…: "Drop stash@{1} (On main: tweaks)?" ("this stash" when it is not listed), then the drop
    /// through the session (RepoMenus.stash at 52c12c9).</summary>
    private static async Task ConfirmDropAsync(IRepoMenuHost host, string hash, Stash? stash)
    {
        try
        {
            DialogText title = stash is null
                ? new DialogText("Drop this stash?")
                : new DialogText("Drop ").Code(stash.Selector).Text(" (").Text(stash.Message).Text(")?");
            if (host.XamlRoot is not { } root
                || !await ConfirmDialog.AskAsync(root, title, "Its changes are lost. This cannot be undone.", "Drop Stash"))
            {
                return;
            }

            await host.Session.DropStashAsync(hash, stash?.Selector);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Drop Stash (not run)", error);
        }
    }

    /// <summary>
    /// A stash file's menu entries (RepoMenus.stashFile at 52c12c9): "Apply This File" (asks first when the file has
    /// local changes: "Its unstaged changes are lost."), then its File History and Blame at the stash. Its untracked
    /// files (from the stash's untracked-files commit) and a submodule have no history or blame; a file the stash did
    /// not change (a full tree's listing) has only those.
    /// </summary>
    public static List<MenuFlyoutItemBase> StashFile(
        FileChange file, string hash, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        if (file.Kind == FileChangeKind.Unchanged)
            return FileTools(file.Path, hash, blame: true, host, actions);
        // Off while the status handed out may be older than a stash write: it decides whether to ask first.
        bool stale = host.Session.StashesStale;
        MenuFlyoutItem apply = actions.Item("Apply This File", () => _ = ApplyStashFileAsync(host, hash, file),
            enabled: !stale && RepoPath.IsSafe(file.Path), toolTip: stale ? StashesStaleReason : null);
        if (file.Kind == FileChangeKind.Untracked || file.IsSubmodule)
            return [apply];
        List<MenuFlyoutItemBase> items = [apply, new MenuFlyoutSeparator()];
        items.AddRange(FileTools(file.Path, hash, blame: file.Kind != FileChangeKind.Deleted, host, actions));
        return items;
    }

    /// <summary>Apply This File: asks when the status handed out lists the file, then writes it from the stash.</summary>
    private static async Task ApplyStashFileAsync(IRepoMenuHost host, string hash, FileChange file)
    {
        try
        {
            RepoTabSession session = host.Session;
            if (session.HasLocalChange(file.Path)
                && (host.XamlRoot is not { } root
                    || !await ConfirmDialog.AskAsync(root,
                        new DialogText("Replace ").Code(file.Name).Text(" with its version from the stash?"),
                        "Its unstaged changes are lost.", "Apply File")))
            {
                return;
            }

            await session.ApplyStashFileAsync(hash, file);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Apply This File (not run)", error);
        }
    }

    /// <summary>Why a merge commit has no Copy as Patch (mergeHasNoPatch at 888c259).</summary>
    private const string MergeHasNoPatch = "A merge commit has no single patch.";

    /// <summary>
    /// The commits of a multi-selection that Copy as Patch and Save as Patch export, in graph order (newest first), and
    /// why they cannot (patchSelection, GraphMenus.swift 451-467 at 888c259): a stash or the WIP row in the selection, a
    /// merge commit among them (a commit the snapshot does not list counts as no merge); null when they can.
    /// </summary>
    public static (IReadOnlyList<string> Commits, string? Reason) PatchSelection(
        IReadOnlyList<GraphItem> selection, RepoSnapshot snapshot)
    {
        List<string> commits = [.. selection.Where(item => item.Kind == GraphItemKind.Commit).Select(item => item.Id)];
        if (commits.Count != selection.Count)
            return (commits, "Only commits make a patch: the selection has a stash or the working tree.");
        bool hasMerge = commits.Exists(hash => snapshot.CommitIndex.TryGetValue(hash, out int index)
            && index < snapshot.Commits.Count && snapshot.Commits[index].Parents.Count > 1);
        return (commits, hasMerge ? MergeHasNoPatch + " Leave it out of the selection." : null);
    }

    /// <summary>
    /// The WIP row's "Copy as Patch" and "Save as Patch" submenus (wipPatch, GraphMenus.swift 214-245 at 888c259): its
    /// Unstaged Changes (with the untracked files, not a nested repo's folder), Staged Changes or All Changes, each off
    /// when that part is empty; both submenus and their items off while files are conflicted ("Resolve the conflicted
    /// files first.": the diff would hold combined sections that do not apply). From the status handed out.
    /// </summary>
    private static List<MenuFlyoutItemBase> WipPatch(IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        RepoTabSession session = host.Session;
        WorkingStatus? status = session.ShownStatus;
        bool hasUnstaged = status is not null
            && (status.Unstaged.Count > 0 || status.Untracked.Any(entry => !entry.Path.EndsWith('/')));
        bool hasStaged = status is { Staged.Count: > 0 };
        bool conflicted = status is { Conflicted.Count: > 0 };
        string? reason = conflicted ? "Resolve the conflicted files first." : null;
        (string Title, PatchFile.WorkingTreePart Part, bool HasChanges)[] parts =
        [
            ("Unstaged Changes", PatchFile.WorkingTreePart.Unstaged, hasUnstaged),
            ("Staged Changes", PatchFile.WorkingTreePart.Staged, hasStaged),
            ("All Changes", PatchFile.WorkingTreePart.All, hasUnstaged || hasStaged),
        ];

        MenuFlyoutSubItem Submenu(string title, string ellipsis, Action<PatchExport> perform)
        {
            var submenu = new MenuFlyoutSubItem { Text = title, IsEnabled = !conflicted };
            if (reason is not null)
                ToolTipService.SetToolTip(submenu, reason);
            foreach ((string Title, PatchFile.WorkingTreePart Part, bool HasChanges) part in parts)
            {
                var target = new PatchExport.WorkingTree(part.Part);
                submenu.Items.Add(actions.Item(part.Title + ellipsis, () => perform(target),
                    enabled: part.HasChanges && !conflicted, toolTip: reason));
            }

            return submenu;
        }

        return
        [
            Submenu("Copy as Patch", "", target => _ = session.CopyPatchAsync(target)),
            Submenu("Save as Patch", "…", target => SavePatch(host, target)),
        ];
    }

    /// <summary>"Copy as Patch" and "Save as Patch…" of one file's change from <paramref name="source"/>, after a
    /// separator (filePatch, GraphMenus.swift 246-259 at 888c259); <paramref name="originalPath"/> is a rename's old
    /// path.</summary>
    public static List<MenuFlyoutItemBase> FilePatch(
        string path, string? originalPath, PatchFile.FileSource source, IRepoMenuHost host,
        TabContextMenu.MenuActions actions)
    {
        var target = new PatchExport.File(path, originalPath, source);
        return
        [
            new MenuFlyoutSeparator(),
            actions.Item("Copy as Patch", () => _ = host.Session.CopyPatchAsync(target)),
            actions.Item("Save as Patch…", () => SavePatch(host, target)),
        ];
    }

    // AI (GraphMenus.swift 1596-1702 at ee39bcc: AITarget, aiMenu, aiCommit, aiBranch, aiWorkingTree, aiFile).

    /// <summary>What one pair of "AI" items acts on. <paramref name="Noun"/> names it in a submenu of several ("Explain
    /// Staged", "Add Unstaged to AI Chat"); <paramref name="Reason"/> disables both items (nothing to explain).</summary>
    internal sealed record AITarget(string Noun, Action Explain, Action Add, string? Reason = null);

    /// <summary>
    /// The "AI" submenu, after a separator (aiMenu): each target's Explain (a new chat that sends at once; disabled with
    /// <see cref="AISetup.SetUpHint"/> until a provider is set up), then each one's Add to AI Chat (it only attaches, so
    /// it stays enabled), then <paramref name="extra"/> after a separator (Catch Up; an enabled one disabled with the
    /// set-up hint until a provider is set up). One target: "Explain" and "Add to AI Chat". Nothing while Settings ›
    /// AI › Show AI features is off, or without a target or an extra. Reads only what is in memory; the keys' presence
    /// is read off the UI thread once (<see cref="AISetup.LoadKeysIfNeeded"/>).
    /// </summary>
    internal static List<MenuFlyoutItemBase> AIMenu(
        IReadOnlyList<AITarget> targets, TabContextMenu.MenuActions actions, IReadOnlyList<CatchUpEntry>? extra = null)
    {
        AISetup setup = AISetup.Shared;
        extra ??= [];
        if (!setup.ShowFeatures || (targets.Count == 0 && extra.Count == 0))
            return [];
        setup.LoadKeysIfNeeded();
        string? hint = setup.IsReady ? null : AISetup.SetUpHint;
        bool several = targets.Count > 1;
        var submenu = new MenuFlyoutSubItem { Text = "AI" };
        foreach (AITarget target in targets)
        {
            string? reason = target.Reason ?? hint;
            submenu.Items.Add(actions.Item(several ? $"Explain {target.Noun}" : "Explain", target.Explain,
                enabled: reason is null, toolTip: reason));
        }

        foreach (AITarget target in targets)
        {
            submenu.Items.Add(actions.Item(several ? $"Add {target.Noun} to AI Chat" : "Add to AI Chat", target.Add,
                enabled: target.Reason is null, toolTip: target.Reason));
        }

        if (extra.Count > 0 && targets.Count > 0)
            submenu.Items.Add(new MenuFlyoutSeparator());
        foreach (MenuFlyoutItemBase item in CatchUpItems(extra, actions))
            submenu.Items.Add(item);
        return [new MenuFlyoutSeparator(), submenu];
    }

    /// <summary>The items of <paramref name="entries"/>, each off with its reason, an enabled one with
    /// <see cref="AISetup.SetUpHint"/> until a provider is set up. The caller checks Show AI features.</summary>
    internal static List<MenuFlyoutItemBase> CatchUpItems(
        IReadOnlyList<CatchUpEntry> entries, TabContextMenu.MenuActions actions)
    {
        AISetup setup = AISetup.Shared;
        setup.LoadKeysIfNeeded();
        string? hint = setup.IsReady ? null : AISetup.SetUpHint;
        return
        [
            .. entries.Select(entry =>
            {
                string? reason = entry.Reason ?? hint;
                return actions.Item(entry.Title, entry.Open, enabled: reason is null, toolTip: reason);
            }),
        ];
    }

    /// <summary>A Catch Up item of the AI submenu: its title, its click, and why it is off (null: it is not).</summary>
    internal sealed record CatchUpEntry(string Title, Action Open, string? Reason = null);

    /// <summary>
    /// "Catch Up From Here…" (the commits above <paramref name="hash"/>) and, when it is one of 2 or more selected
    /// commits (<paramref name="selected"/>: only commits, graph order), "Catch Up on N Commits…" (those found in the
    /// log shown now): the Catch Up sheet over <paramref name="host"/>'s window, from a commit row or a graph badge
    /// (catchUpEntries). From Here is off with the Mac's reasons: the graph still loading, a commit not in the loaded
    /// graph, no newer commit. Reads only the session's log in memory (<see cref="RepoTabSession.ShownSnapshot"/>, the
    /// one the click looks the commit up in).
    /// </summary>
    internal static List<CatchUpEntry> CatchUpEntries(string hash, IReadOnlyList<string> selected, IRepoMenuHost host)
    {
        RepoTabSession session = host.Session;
        IReadOnlyDictionary<string, int>? commitIndex = session.ShownSnapshot?.CommitIndex;
        int index = -1;
        string? reason = commitIndex is null ? "The graph is still loading."
            : !commitIndex.TryGetValue(hash, out index) ? "This commit is not in the loaded graph."
            : index == 0 ? "No newer commits above this one."
            : null;
        List<CatchUpEntry> entries =
        [
            new("Catch Up From Here…", () =>
            {
                if (host.XamlRoot is { } root)
                    session.OpenCatchUp(root, hash);
            }, reason),
        ];
        if (selected.Count >= 2 && selected.Contains(hash, StringComparer.Ordinal) && commitIndex is not null)
        {
            List<string> found = [.. selected.Where(commitIndex.ContainsKey)];
            if (found.Count >= 2)
            {
                string count = found.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
                entries.Add(new CatchUpEntry($"Catch Up on {count} Commits…", () =>
                {
                    if (host.XamlRoot is { } root)
                        session.OpenCatchUp(root, found);
                }));
            }
        }

        return entries;
    }

    /// <summary>The clicked commit, or the selected commits (<paramref name="selected"/>: only commits, graph order; as
    /// one reference) when it is one of several (aiCommit).</summary>
    internal static AITarget AICommit(string hash, IReadOnlyList<string> selected, RepoTabSession session)
    {
        AIChatReference reference = RepoTabSession.CommitReference(hash, selected);
        return new AITarget("Commit", () => session.ExplainInChat([reference]), () => session.AddToAIChat([reference]));
    }

    /// <summary>Local branch <paramref name="name"/> (raw) against its base (aiBranch): the card opens in the click; the
    /// base is read off the UI thread, and a branch without one gets a warning toast.</summary>
    internal static AITarget AIBranch(string name, RepoTabSession session) =>
        new("Branch", () => session.ExplainBranchInChat(name), () => session.AddBranchToAIChat(name));

    /// <summary>The WIP row's staged and unstaged changes, each off when that part is empty in the status handed out
    /// (an unread status leaves both on) (aiWorkingTree).</summary>
    private static List<AITarget> AIWorkingTree(RepoTabSession session)
    {
        WorkingStatus? status = session.ShownStatus;
        return
        [
            WorkingTreeTarget(session, staged: true, "Staged", status is null ? null : status.Staged.Count == 0),
            WorkingTreeTarget(session, staged: false, "Unstaged", status is null ? null : status.Unstaged.Count == 0),
        ];
    }

    private static AITarget WorkingTreeTarget(RepoTabSession session, bool staged, string noun, bool? isEmpty)
    {
        AIChatReference reference = RepoTabSession.WipReference(staged);
        return new AITarget(noun, () => session.ExplainInChat([reference]), () => session.AddToAIChat([reference]),
            isEmpty == true ? $"No {noun.ToLowerInvariant()} changes." : null);
    }

    /// <summary>A commit's file row (the commit details): the change of <paramref name="path"/> (root-relative, raw) in
    /// commit <paramref name="hash"/> (aiFile).</summary>
    public static List<MenuFlyoutItemBase> AIFile(
        string path, string hash, IRepoMenuHost host, TabContextMenu.MenuActions actions)
    {
        RepoTabSession session = host.Session;
        AIChatReference reference = RepoTabSession.FileReference(hash, path);
        return AIMenu([new AITarget("File", () => session.ExplainInChat([reference]), () => session.AddToAIChat([reference]))],
            actions);
    }

    /// <summary>Save as Patch…: the save picker owned by the window that shows <paramref name="host"/>'s tab, then the
    /// export (<see cref="RepoTabSession.SavePatchAsync"/>; <paramref name="subject"/>: one commit's subject).</summary>
    public static void SavePatch(IRepoMenuHost host, PatchExport target, string? subject = null) =>
        _ = host.Session.SavePatchAsync(target, host.Manager.TabOf(host.Session)?.Window, subject);

    /// <summary>The repo layout <paramref name="element"/> is in (its menus' host); null outside one.</summary>
    public static IRepoMenuHost? HostOf(DependencyObject element)
    {
        for (DependencyObject? parent = VisualTreeHelper.GetParent(element); parent is not null;
             parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is IRepoMenuHost host)
                return host;
        }

        return null;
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

    internal static List<MenuFlyoutItemBase> Commit(
        string hash, GraphData data, IRepoMenuHost host, TabContextMenu.MenuActions actions,
        IReadOnlyList<GraphItem> selection, Action<CompareTarget> compare)
    {
        RepoSnapshot snapshot = data.Snapshot;
        Commit? commit = snapshot.CommitIndex.TryGetValue(hash, out int index) && index < snapshot.Commits.Count
            ? snapshot.Commits[index]
            : null;
        string shortHash = hash[..Math.Min(7, hash.Length)];
        // A first page may come without refs: the last ones read. Looked up in their index, made with the data off the
        // UI thread (813dc7c: RefIndex), never by a scan of every ref.
        Refs? headRefs = data.Refs ?? host.Refs;
        RefIndex? headIndex = headRefs is null ? null : host.Session.RefIndexOf(headRefs);
        string? currentBranch = headRefs?.Head is Head.Branch checkedOut ? checkedOut.Name : null;
        var items = new List<MenuFlyoutItemBase>();
        foreach (LocalBranch branch in headIndex?.RefsAt(hash).Local ?? [])
        {
            string refName = branch.RefName;
            items.Add(actions.Item($"Checkout {DisplayText.Sanitize(branch.Name)}", () => CheckoutFlow.Start(host, refName),
                enabled: !string.Equals(branch.Name, currentBranch, StringComparison.Ordinal)));
        }

        bool detachedHere = headRefs?.Head is Head.Detached { Commit: { } at } && at == hash;
        items.Add(actions.Item("Checkout This Commit (Detached)…",
            () => CheckoutFlow.StartDetached(host, hash, commit?.Subject), enabled: !detachedHere));
        items.Add(new MenuFlyoutSeparator());
        var copy = new MenuFlyoutSubItem { Text = "Copy" };
        copy.Items.Add(actions.Item("SHA", () => host.Copy(hash, "SHA")));
        copy.Items.Add(actions.Item("Short SHA", () => host.Copy(shortHash, "Short SHA")));
        copy.Items.Add(actions.Item("Message", () =>
        {
            if (commit is not null)
                host.Copy(commit.Body.Length == 0 ? commit.Subject : commit.Subject + "\n\n" + commit.Body, "Message");
        }, enabled: commit is not null));
        // Copy › "Link on <remote>": the commit's page on the connected provider's remote, else origin's or the first
        // remote's (RepoMenus.commit, GraphMenus.swift 394-399 at 76522de).
        if (RefMenus.LinkRemote(host) is { } linkRemote)
        {
            string? link = RefMenus.WebLink(linkRemote, new HostedWebTarget.Commit(hash), host);
            copy.Items.Add(actions.Item($"Link on {DisplayText.Sanitize(linkRemote)}", () =>
            {
                if (link is not null)
                    host.Copy(link, "Link");
            }, enabled: link is not null, toolTip: link is null ? RefMenus.NoWebLink(linkRemote) : null));
        }

        items.Add(copy);
        items.Add(new MenuFlyoutSeparator());
        items.AddRange(CompareSelection(new GraphItem(GraphItemKind.Commit, hash), data, selection, compare, actions));
        items.Add(actions.Item("Compare with Working Tree", () => compare(CompareTarget.Of(hash, null))));
        items.Add(new MenuFlyoutSeparator());
        var create = new MenuFlyoutSubItem { Text = "Create Here" };
        create.Items.Add(actions.Item("Branch…", () => _ = CreateBranchAsync(host, hash, shortHash)));
        create.Items.Add(actions.Item("Tag…", () => _ = CreateTagAsync(host, hash, shortHash)));
        items.Add(create);
        items.Add(new MenuFlyoutSeparator());
        // Cherry-pick (not of HEAD's commit) and Revert (RepoMenus.commit at 52c12c9); a merge asks for its mainline.
        bool merge = commit is { Parents.Count: > 1 };
        bool isHead = headRefs?.Head?.Commit == hash;
        IReadOnlyList<string> parents = commit?.Parents ?? [];
        items.Add(actions.Item(merge ? "Cherry-pick Merge…" : "Cherry-pick Commit",
            () => _ = PickOrRevertAsync(host, hash, shortHash, parents, snapshot, revert: false), enabled: !isHead));
        items.Add(actions.Item(merge ? "Revert Merge…" : "Revert Commit",
            () => _ = PickOrRevertAsync(host, hash, shortHash, parents, snapshot, revert: true)));
        var reset = new MenuFlyoutSubItem { Text = $"Reset {DisplayText.Sanitize(currentBranch ?? "HEAD")} to Here" };
        foreach (GitOperations.ResetMode mode in
                 new[] { GitOperations.ResetMode.Soft, GitOperations.ResetMode.Mixed, GitOperations.ResetMode.Hard })
        {
            reset.Items.Add(actions.Item(mode + "…", () => _ = ResetAsync(host, hash, shortHash, currentBranch, mode),
                destructive: mode == GitOperations.ResetMode.Hard));
        }

        items.Add(reset);
        items.Add(new MenuFlyoutSeparator());

        // The clicked row in a multi-selection: squash the selection; the rebase sheet shows the Core's own refusal when
        // the loaded log missed something (GraphMenus.swift 370-379 at d4011a0).
        (IReadOnlyList<string> squash, string? squashReason) = host.Session.SquashSelection(selection, data);
        if (squash.Count >= 2 && squash.Contains(hash, StringComparer.Ordinal))
        {
            string count = squash.Count.ToString(System.Globalization.CultureInfo.CurrentCulture);
            items.Add(actions.Item($"Squash {count} Commits…", () => OpenSquash(host, squash),
                enabled: squashReason is null, toolTip: squashReason));
        }

        string? rebaseReason = host.Session.RebaseUnavailableReason(hash, data);
        items.Add(actions.Item("Interactive Rebase from Here…", () => OpenRebaseFromHere(host, hash),
            enabled: rebaseReason is null, toolTip: rebaseReason));
        items.Add(new MenuFlyoutSeparator());

        // The clicked row in a multi-selection of commits: export them all, as one series (the Mac's 400-415).
        (IReadOnlyList<string> selected, string? selectionReason) = PatchSelection(selection, snapshot);
        bool several = selected.Count >= 2 && selected.Contains(hash, StringComparer.Ordinal);
        var patch = new PatchExport.Commits(several ? selected : [hash]);
        string? patchReason = several ? selectionReason : merge ? MergeHasNoPatch : null;
        string what = several ? $" {selected.Count.ToString(System.Globalization.CultureInfo.CurrentCulture)} Commits" : "";
        string? subject = several ? null : commit?.Subject;
        items.Add(actions.Item($"Copy{what} as Patch", () => _ = host.Session.CopyPatchAsync(patch),
            enabled: patchReason is null, toolTip: patchReason));
        items.Add(actions.Item($"Save{what} as Patch…", () => SavePatch(host, patch, subject),
            enabled: patchReason is null, toolTip: patchReason));
        items.AddRange(AIMenu([AICommit(hash, selected, host.Session)], actions, CatchUpEntries(hash, selected, host)));
        items.Add(new MenuFlyoutSeparator());

        // Filter by This Author (RepoMenus.authorFilter at 52c12c9), then the author's emoji (AvatarStore.canSetEmoji: an
        // email, not a provider's no-reply address, not a bot).
        if (commit is not null)
        {
            items.Add(actions.Toggle("Filter by This Author", host.IsFilteredByAuthor(commit.AuthorEmail, commit.AuthorName),
                () => host.FilterByAuthor(commit.AuthorEmail, commit.AuthorName)));
        }

        if (commit is not null && AvatarRenderer.AllowsEmoji(AvatarRenderer.Identity(commit.AuthorEmail, commit.AuthorName)))
        {
            items.Add(actions.Item("Set Author Emoji…", () => host.AskAuthorEmoji(commit.AuthorEmail, commit.AuthorName)));
            if (host.AuthorEmoji(commit.AuthorEmail, commit.AuthorName) is not null)
                items.Add(actions.Item("Remove Author Emoji", () => host.RemoveAuthorEmoji(commit.AuthorEmail, commit.AuthorName)));
        }

        // The commit's refs (also those behind the badge column's "+N"), in the badges' order.
        if (data.Refs is { } refs)
        {
            RefIndex refIndex = host.Session.RefIndexOf(refs);
            (IReadOnlyList<LocalBranch> locals, IReadOnlyList<RemoteBranch> remotes, IReadOnlyList<TagRef> tags) =
                refIndex.RefsAt(hash);
            // The checked-out branch and its tip: a branch's "Compare with Current Branch" compares it with that.
            LocalBranch? current = refs.Head is Head.Branch head ? refIndex.Local.GetValueOrDefault(head.Name) : null;
            items.Add(new MenuFlyoutSeparator());
            foreach (LocalBranch branch in locals)
            {
                CompareTarget? withCurrent = ReferenceEquals(branch, current) ? null : WithCurrent(current, branch.Name, hash);
                items.Add(RefSubmenu("Branch ", SidebarRowKind.Local, branch.Name, host, actions, withCurrent, compare));
            }

            foreach (RemoteBranch branch in remotes)
            {
                items.Add(RefSubmenu("Remote Branch ", SidebarRowKind.Remote, branch.Name, host, actions,
                    WithCurrent(current, branch.Name, hash), compare));
            }

            foreach (TagRef tag in tags)
                items.Add(RefSubmenu("Tag ", SidebarRowKind.Tag, tag.Name, host, actions, null, compare));
        }

        return items;
    }

    /// <summary>"Interactive Rebase from Here…" on <paramref name="hash"/>: the rebase sheet at once, its todo read off
    /// the UI thread (RepoSession.openInteractiveRebase(from:) at d4011a0). Also the QA rebase run's path.</summary>
    internal static void OpenRebaseFromHere(IRepoMenuHost host, string hash) =>
        _ = InteractiveRebaseView.OpenAsync(host.XamlRoot, host.Session, new RebaseRequest.FromCommit(hash));

    /// <summary>"Squash N Commits…" on <paramref name="commits"/> (graph order): the squash sheet at once
    /// (RepoSession.openSquash at d4011a0).</summary>
    private static void OpenSquash(IRepoMenuHost host, IReadOnlyList<string> commits) =>
        _ = InteractiveRebaseView.OpenAsync(host.XamlRoot, host.Session, new RebaseRequest.Squash(commits));

    /// <summary>Create Here › Branch…: the Create Branch form for commit <paramref name="hash"/> (shown as
    /// <paramref name="label"/>), then the branch (checked out when the form says so).</summary>
    private static async Task CreateBranchAsync(IRepoMenuHost host, string hash, string label)
    {
        try
        {
            if (host.XamlRoot is { } root && await OperationDialogs.CreateBranchAsync(root, label) is { } form)
                await host.Session.CreateBranchAsync(form.Name, hash, form.Checkout);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Create Branch (not run)", error);
        }
    }

    /// <summary>Create Here › Tag…: the Create Tag form for commit <paramref name="hash"/>, then the tag (annotated when
    /// it has a message).</summary>
    private static async Task CreateTagAsync(IRepoMenuHost host, string hash, string label)
    {
        try
        {
            if (host.XamlRoot is { } root && await OperationDialogs.CreateTagAsync(root, label) is { } form)
                await host.Session.CreateTagAsync(form.Name, hash, form.Message);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Create Tag (not run)", error);
        }
    }

    /// <summary>Cherry-pick or Revert (<paramref name="revert"/>) of commit <paramref name="hash"/> (shown as
    /// <paramref name="label"/>): a merge (more than one of <paramref name="parents"/>) first asks for its mainline
    /// parent (<see cref="OperationDialogs.MainlineAsync"/>, each parent's subject from <paramref name="snapshot"/>
    /// when it is loaded); then the write through the session.</summary>
    private static async Task PickOrRevertAsync(
        IRepoMenuHost host, string hash, string label, IReadOnlyList<string> parents, RepoSnapshot snapshot, bool revert)
    {
        try
        {
            int? mainline = null;
            if (parents.Count > 1)
            {
                var listed = parents.Select(parent =>
                    (parent, snapshot.CommitIndex.TryGetValue(parent, out int at) && at < snapshot.Commits.Count
                        && string.Equals(snapshot.Commits[at].Hash, parent, StringComparison.Ordinal)
                            ? snapshot.Commits[at].Subject
                            : (string?)null)).ToList();
                if (host.XamlRoot is not { } root
                    || await OperationDialogs.MainlineAsync(root, revert, label, listed) is not { } parent)
                {
                    return;
                }

                mainline = parent;
            }

            await (revert ? host.Session.RevertAsync(hash, mainline) : host.Session.CherryPickAsync(hash, mainline));
        }
        catch (Exception error)
        {
            CrashLog.Recovered(revert ? "Revert (not run)" : "Cherry-pick (not run)", error);
        }
    }

    /// <summary>Reset &lt;branch&gt; to Here › Soft…, Mixed… or Hard…: the reset form (<paramref name="mode"/> picked
    /// first), then the reset of the checked-out branch (<paramref name="branch"/>; null: a detached HEAD) to
    /// <paramref name="hash"/>.</summary>
    private static async Task ResetAsync(
        IRepoMenuHost host, string hash, string label, string? branch, GitOperations.ResetMode mode)
    {
        try
        {
            if (host.XamlRoot is { } root && await OperationDialogs.ResetAsync(root, label, branch, mode) is { } chosen)
                await host.Session.ResetAsync(hash, chosen, label, branch);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("Reset (not run)", error);
        }
    }

    /// <summary>The checked-out branch <paramref name="current"/> (at its tip) against branch <paramref name="name"/>
    /// at <paramref name="hash"/>; null without a checked-out branch with a commit.</summary>
    internal static CompareTarget? WithCurrent(LocalBranch? current, string name, string hash) =>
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
