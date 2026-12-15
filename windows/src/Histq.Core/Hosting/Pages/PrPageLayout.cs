// The pull request and issue pages' per-host layout (PrPageLayout) and their dates (PrPageDates): relative ("2 days
// ago") with the absolute date in the user's format as a tooltip, on every host's page, HTML and native rows alike.
//
// Ported from PRPageLayout.swift at 76522de (PRTab, which PRDetailView.swift declares, is here too: its titles only, the
// SF Symbol names stay with the views). How the Swift types map:
// - Every host's layout is plain data in the Swift file, so all five are here (GitHub, GitLab, Bitbucket Cloud,
//   Bitbucket Data Center, Azure DevOps), with their Activity tables and words.
// - Equality is the Swift `Equatable`: every member, lists element by element and dictionaries entry by entry (the app
//   compares a layout with PrPageLayout.Default).
// - The DEBUG launch flags (`-HistqPageLayout default`, `-HistqNow` under the GitHub stub) are App state: QA launches
//   set PrPageLayout.ForcesDefault and PrPageDates.FixedNow, as GitHubStub sets HostingHttp.Client.
// - Relative dates follow Foundation's RelativeDateTimeFormatter (en_US, full units, numeric) as measured on the Mac:
//   years and months counted back from "now" on the local wall clock (the day pinned to a shorter month's last), weeks
//   and days by local calendar days, hours and minutes by elapsed time.
using System.Globalization;

namespace Histq.Core;

/// <summary>A pull request page's tab, in the default order (<see cref="PrTabs.All"/>).</summary>
public enum PrTab
{
    Conversation,
    Commits,
    Files,
    Checks,
}

/// <summary>The tabs' order and titles.</summary>
public static class PrTabs
{
    /// <summary>Every tab, in Swift's <c>allCases</c> order.</summary>
    public static IReadOnlyList<PrTab> All { get; } = [PrTab.Conversation, PrTab.Commits, PrTab.Files, PrTab.Checks];

    /// <summary>The tab's title when the host names it no other way.</summary>
    public static string Title(this PrTab tab) => tab switch
    {
        PrTab.Conversation => "Conversation",
        PrTab.Commits => "Commits",
        PrTab.Files => "Files changed",
        PrTab.Checks => "Checks",
        _ => throw new ArgumentOutOfRangeException(nameof(tab)),
    };
}

/// <summary>
/// What a host's pull request and issue pages show and where, chosen by the account kind (<see cref="For"/>).
/// <see cref="Default"/> is the page as it was before the host-like pages (relative dates apart) and is never edited:
/// whatever a provider supports, it renders nothing the host-like pages add. Each host gets a value of its own, never
/// an edit of <see cref="Default"/>; a kind without one gets <see cref="Default"/>.
/// </summary>
public sealed record PrPageLayout(string Name)
{
    /// <summary>The timing log's word (<c>pr 1 layout gitlab</c>).</summary>
    public string Name { get; init; } = Name;

    /// <summary>The pull request's tabs, in the host's order.</summary>
    public IReadOnlyList<PrTab> Tabs { get; init; } = PrTabs.All;

    /// <summary>The tabs the host names otherwise (GitLab's "Overview"); the others keep <see cref="PrTabs.Title"/>.</summary>
    public IReadOnlyDictionary<PrTab, string> TabTitles { get; init; } = new Dictionary<PrTab, string>().AsReadOnly();

    /// <summary>The header's sentence under the title.</summary>
    public PrMergeSentence MergeSentence { get; init; } = PrMergeSentence.WantsToMerge;

    /// <summary>The award bar under the tabs, first on the Conversation tab (GitLab's Overview): the pull request's own
    /// reactions, where the provider has item reactions.</summary>
    public bool ReactionBar { get; init; }

    /// <summary>GitLab's approval box and merge box under the award bar, before the activity, in GitLab's wording (the
    /// merge box replaces the Actions card under the timeline).</summary>
    public bool MergeBoxes { get; init; }

    /// <summary>The host's Activity in place of the Conversation card: its title, history entries (system notes, state,
    /// label and milestone changes) on the timeline, the filter and the sort; null keeps the Conversation card.</summary>
    public PrActivity? Activity { get; init; }

    /// <summary>The issue page's Activity, as <see cref="Activity"/> is the pull request's.</summary>
    public PrActivity? IssueActivity { get; init; }

    /// <summary>The issue header's sentence under the title.</summary>
    public PrIssueSentence IssueSentence { get; init; } = PrIssueSentence.OpenedThisIssue;

    /// <summary>The host's right sidebar (GitLab's Assignees, Reviewers, Labels, Milestone, Time tracking, Participants,
    /// in its order and words) on the pull request and issue pages, in place of the side cards.</summary>
    public bool Sidebar { get; init; }

    /// <summary>A thread with replies starts with them collapsed under a "N replies · Last reply by X" summary
    /// (GitLab's); false keeps the rule that only a resolved thread starts collapsed, to its header.</summary>
    public bool CollapsesReplies { get; init; }

    /// <summary>The bottom composer's "Comment" / "Start thread" choice, where the provider starts threads.</summary>
    public bool StartThread { get; init; }

    /// <summary>Each Activity comment's Edit is a pencil in its header, beside the reaction button, its "…" menu left
    /// with Delete (GitLab's).</summary>
    public bool HeaderEdit { get; init; }

    /// <summary>With <see cref="HeaderEdit"/>: Delete is a trash icon beside Edit too, its "…" menu gone (Azure
    /// DevOps's).</summary>
    public bool HeaderDelete { get; init; }

    /// <summary>Each Activity comment's header shows "Author" on the item author's comments and the commenter's member
    /// role ("Owner", "Developer") the provider reads, as GitLab's badges.</summary>
    public bool RoleBadges { get; init; }

    /// <summary>The Commits tab groups the commits under day headings ("Nov 20, 2026"), each
    /// "&lt;author&gt; &lt;commitVerb&gt; &lt;time&gt;" with a copy button beside its short id (GitLab's, GitHub's).</summary>
    public bool CommitsByDay { get; init; }

    /// <summary>The Commits tab's verb with <see cref="CommitsByDay"/>: GitLab's "authored", GitHub's "committed".</summary>
    public string CommitVerb { get; init; } = "authored";

    /// <summary>The description's own reactions as chips under it inside the page, with the picker (GitHub's), where
    /// the provider has item reactions; the award bar (<see cref="ReactionBar"/>) is GitLab's place for them.</summary>
    public bool DescriptionReactions { get; init; }

    /// <summary>What the description's header says its author did ("opened this pull request" when null; GitHub's
    /// "commented").</summary>
    public string? DescriptionVerb { get; init; }

    /// <summary>The host's history entries one line each on a rail among the comments and reviews, without the
    /// Activity's filter (GitHub's Conversation).</summary>
    public bool TimelineEvents { get; init; }

    /// <summary>GitHub's merge box after the timeline: reviews and checks rows over the merge state (Update branch when
    /// out of date), and for a merged pull request "&lt;who&gt; merged commit &lt;sha&gt; into &lt;base&gt;" with
    /// Delete branch / Restore branch.</summary>
    public bool GitHubMergeBox { get; init; }

    /// <summary>GitHub's side cards: Reviewers, Assignees and Labels, then Milestone and Participants.</summary>
    public bool GitHubSidebar { get; init; }

    /// <summary>A thread's resolve button says "Resolve thread" / "Reopen thread" (GitLab's) instead of "Resolve
    /// conversation" / "Unresolve conversation".</summary>
    public bool ThreadWords { get; init; }

    /// <summary>A thread's resolve button says "Resolve" / "Reopen" (Bitbucket's).</summary>
    public bool ShortResolveWords { get; init; }

    /// <summary>Files changed lists the files as a folder tree (single-child folders joined, <c>.github/workflows</c>)
    /// in a wider column, instead of one row per file with its folder under its name (GitHub's).</summary>
    public bool FilesTree { get; init; }

    /// <summary>A comment by the item's author has only the "Author" badge, not also their role (GitHub's); else both
    /// (GitLab's "Author" and "Owner").</summary>
    public bool AuthorBadgeOnly { get; init; }

    /// <summary>The description in a card of its own ("Created by &lt;login&gt; &lt;time&gt;"), then a "Comments" card
    /// with the filter (All / Unresolved / Mine, <see cref="PrCommentFilter"/>) and the comment box above the comments
    /// (GitHub's new page). With an <see cref="Activity"/>, that card is the Activity's (its title and filter;
    /// Bitbucket's).</summary>
    public bool CommentsCard { get; init; }

    /// <summary>With <see cref="CommentsCard"/>: the description card's title, its text alone under it (Bitbucket's
    /// "Description"); null keeps GitHub's "Created by" header in the page.</summary>
    public string? DescriptionTitle { get; init; }

    /// <summary>The comment box's prompt ("Leave a comment" when null; Bitbucket's "What do you want to say?").</summary>
    public string? ComposerPrompt { get; init; }

    /// <summary>Approve and Request changes in the header, the comment box without its Review tab (Bitbucket's).</summary>
    public bool ReviewButtonsInHeader { get; init; }

    /// <summary>The merge area first on the Overview: the state, the pull request's own strategies, Close source branch
    /// and Merge, or "Merged pull request" (Bitbucket's), in place of the Actions card under the timeline.</summary>
    public bool BitbucketMergeArea { get; init; }

    /// <summary>Bitbucket's sidebar: Builds, Merge checks, Reviewers, Tasks, then Jira work items with
    /// <see cref="JiraCard"/>.</summary>
    public bool BitbucketSidebar { get; init; }

    /// <summary>With <see cref="BitbucketSidebar"/>: the Jira work items card, opening the host (Bitbucket Cloud's).</summary>
    public bool JiraCard { get; init; }

    /// <summary>With <see cref="BitbucketMergeArea"/>: the merge area's checkbox that deletes the source branch once
    /// merged, always shown under this title for a branch of this repository, unchecked first (Data Center's "Delete
    /// source branch after merging": its pull request carries no choice); null keeps Cloud's "Close source branch",
    /// shown where the pull request says its choice.</summary>
    public string? DeleteSourceBranchTitle { get; init; }

    /// <summary>With <see cref="BitbucketMergeArea"/>: the merge checks listed under the merge state in the merge area
    /// (Azure DevOps's policies), read without <see cref="BitbucketSidebar"/>.</summary>
    public bool MergeChecksInMergeArea { get; init; }

    /// <summary>Azure DevOps's sidebar: Reviewers under "Required" and "Optional" with each one's vote, then Tags
    /// (labels).</summary>
    public bool AzureSidebar { get; init; }

    /// <summary>The host's own words for the page's states and buttons; none keeps Histq's.</summary>
    public PrPageWords Words { get; init; } = new();

    /// <summary>QA launches only (<c>-HistqPageLayout default</c>): every kind gets <see cref="Default"/>.</summary>
    public static bool ForcesDefault { get; set; }

    public static PrPageLayout Default { get; } = new("default");

    public static PrPageLayout GitLab { get; } = new("gitlab")
    {
        Tabs = [PrTab.Conversation, PrTab.Commits, PrTab.Checks, PrTab.Files],
        TabTitles = new Dictionary<PrTab, string>
        {
            [PrTab.Conversation] = "Overview",
            [PrTab.Checks] = "Pipelines",
            [PrTab.Files] = "Changes",
        }.AsReadOnly(),
        MergeSentence = PrMergeSentence.RequestedToMerge,
        ReactionBar = true,
        MergeBoxes = true,
        Activity = PrActivity.GitLabMergeRequest,
        IssueActivity = PrActivity.GitLabIssue,
        IssueSentence = PrIssueSentence.Created,
        Sidebar = true,
        CollapsesReplies = true,
        StartThread = true,
        HeaderEdit = true,
        RoleBadges = true,
        CommitsByDay = true,
        ThreadWords = true,
    };

    public static PrPageLayout GitHub { get; } = new("github")
    {
        Tabs = [PrTab.Conversation, PrTab.Commits, PrTab.Checks, PrTab.Files],
        TabTitles = new Dictionary<PrTab, string> { [PrTab.Conversation] = "Overview" }.AsReadOnly(),
        MergeSentence = PrMergeSentence.StateFirst,
        IssueSentence = PrIssueSentence.OpenedStateFirst,
        RoleBadges = true,
        CommitsByDay = true,
        CommitVerb = "committed",
        DescriptionReactions = true,
        DescriptionVerb = "commented",
        TimelineEvents = true,
        GitHubMergeBox = true,
        GitHubSidebar = true,
        FilesTree = true,
        AuthorBadgeOnly = true,
        CommentsCard = true,
    };

    public static PrPageLayout Bitbucket { get; } = new("bitbucket")
    {
        Tabs = [PrTab.Conversation, PrTab.Files, PrTab.Commits],
        TabTitles = new Dictionary<PrTab, string> { [PrTab.Conversation] = "Overview" }.AsReadOnly(),
        MergeSentence = PrMergeSentence.Bitbucket,
        Activity = PrActivity.BitbucketPullRequest,
        CommitsByDay = true,
        CommitVerb = "committed",
        ShortResolveWords = true,
        FilesTree = true,
        CommentsCard = true,
        DescriptionTitle = "Description",
        ComposerPrompt = "What do you want to say?",
        ReviewButtonsInHeader = true,
        BitbucketMergeArea = true,
        BitbucketSidebar = true,
        JiraCard = true,
    };

    /// <summary>Bitbucket Data Center's page: Cloud's (<see cref="Bitbucket"/>) with Data Center's Activity filter,
    /// "Delete source branch after merging", and no Jira card (no core REST endpoint).</summary>
    public static PrPageLayout BitbucketDataCenter { get; } = new("bitbucketDataCenter")
    {
        Tabs = [PrTab.Conversation, PrTab.Files, PrTab.Commits],
        TabTitles = new Dictionary<PrTab, string> { [PrTab.Conversation] = "Overview" }.AsReadOnly(),
        MergeSentence = PrMergeSentence.Bitbucket,
        Activity = PrActivity.BitbucketDataCenterPullRequest,
        CommitsByDay = true,
        CommitVerb = "committed",
        ShortResolveWords = true,
        FilesTree = true,
        CommentsCard = true,
        DescriptionTitle = "Description",
        ComposerPrompt = "What do you want to say?",
        ReviewButtonsInHeader = true,
        BitbucketMergeArea = true,
        BitbucketSidebar = true,
        DeleteSourceBranchTitle = "Delete source branch after merging",
    };

    /// <summary>Azure DevOps's page: tabs Overview / Files / Commits; the header's "proposes to merge" sentence with
    /// "N/M comments resolved" and Approve / Wait for author; the merge card first ("No merge conflicts", the blocking
    /// policies, Azure's strategies and Complete); Description; the Activity newest first with each thread's status;
    /// Reviewers (Required / Optional, by vote) and Tags.</summary>
    public static PrPageLayout AzureDevOps { get; } = new("azureDevOps")
    {
        Tabs = [PrTab.Conversation, PrTab.Files, PrTab.Commits],
        TabTitles = new Dictionary<PrTab, string>
        {
            [PrTab.Conversation] = "Overview",
            [PrTab.Files] = "Files",
        }.AsReadOnly(),
        MergeSentence = PrMergeSentence.AzureDevOps,
        Activity = PrActivity.AzureDevOpsPullRequest,
        HeaderEdit = true,
        HeaderDelete = true,
        CommitsByDay = true,
        CommitVerb = "committed",
        ShortResolveWords = true,
        FilesTree = true,
        CommentsCard = true,
        DescriptionTitle = "Description",
        ComposerPrompt = "Add a comment…",
        ReviewButtonsInHeader = true,
        BitbucketMergeArea = true,
        MergeChecksInMergeArea = true,
        AzureSidebar = true,
        Words = new PrPageWords
        {
            States = new Dictionary<string, string>
            {
                ["Open"] = "Active",
                ["Merged"] = "Completed",
                ["Closed"] = "Abandoned",
            }.AsReadOnly(),
            RequestChanges = "Wait for author",
            ChangesRequested = "Waiting for author",
            Complete = "Complete",
            NoConflicts = "No merge conflicts",
            Conflicts = "Merge conflicts",
            Completed = "Completed",
            Abandoned = "Abandoned",
            Close = "Abandon",
            Reopen = "Reactivate",
            ReopenThread = "Reactivate",
        },
    };

    /// <summary>The title of <paramref name="tab"/> on this host.</summary>
    public string Title(PrTab tab) => TabTitles.TryGetValue(tab, out var title) ? title : tab.Title();

    /// <summary>The layout of <paramref name="kind"/>. The discard arm keeps a new kind building without a value of its
    /// own (it gets <see cref="Default"/>).</summary>
    public static PrPageLayout For(HostingKind kind) => ForcesDefault ? Default : kind switch
    {
        HostingKind.GitLab => GitLab,
        HostingKind.GitHub => GitHub,
        HostingKind.BitbucketCloud => Bitbucket,
        HostingKind.BitbucketDataCenter => BitbucketDataCenter,
        HostingKind.AzureDevOps => AzureDevOps,
        _ => Default,
    };

    public bool Equals(PrPageLayout? other) =>
        other is not null && Name == other.Name && Tabs.SequenceEqual(other.Tabs)
        && PageEquality.Equal(TabTitles, other.TabTitles) && MergeSentence == other.MergeSentence
        && ReactionBar == other.ReactionBar && MergeBoxes == other.MergeBoxes && Equals(Activity, other.Activity)
        && Equals(IssueActivity, other.IssueActivity) && IssueSentence == other.IssueSentence
        && Sidebar == other.Sidebar && CollapsesReplies == other.CollapsesReplies && StartThread == other.StartThread
        && HeaderEdit == other.HeaderEdit && HeaderDelete == other.HeaderDelete && RoleBadges == other.RoleBadges
        && CommitsByDay == other.CommitsByDay && CommitVerb == other.CommitVerb
        && DescriptionReactions == other.DescriptionReactions && DescriptionVerb == other.DescriptionVerb
        && TimelineEvents == other.TimelineEvents && GitHubMergeBox == other.GitHubMergeBox
        && GitHubSidebar == other.GitHubSidebar && ThreadWords == other.ThreadWords
        && ShortResolveWords == other.ShortResolveWords && FilesTree == other.FilesTree
        && AuthorBadgeOnly == other.AuthorBadgeOnly && CommentsCard == other.CommentsCard
        && DescriptionTitle == other.DescriptionTitle && ComposerPrompt == other.ComposerPrompt
        && ReviewButtonsInHeader == other.ReviewButtonsInHeader && BitbucketMergeArea == other.BitbucketMergeArea
        && BitbucketSidebar == other.BitbucketSidebar && JiraCard == other.JiraCard
        && DeleteSourceBranchTitle == other.DeleteSourceBranchTitle
        && MergeChecksInMergeArea == other.MergeChecksInMergeArea && AzureSidebar == other.AzureSidebar
        && Words.Equals(other.Words);

    public override int GetHashCode() => HashCode.Combine(Name, Tabs.Count, MergeSentence, Activity?.Title);
}

/// <summary>A host's own words on the pull request page (<see cref="PrPageLayout.Words"/>, Azure DevOps's); each null
/// keeps Histq's.</summary>
public sealed record PrPageWords
{
    /// <summary>The state pill's titles by Histq's ("Open", "Merged", "Closed", "Draft").</summary>
    public IReadOnlyDictionary<string, string> States { get; init; } = new Dictionary<string, string>().AsReadOnly();

    /// <summary>The header's Request changes.</summary>
    public string? RequestChanges { get; init; }

    /// <summary>The header's Request changes title once the viewer asked for changes.</summary>
    public string? ChangesRequested { get; init; }

    /// <summary>The merge area's Merge button.</summary>
    public string? Complete { get; init; }

    /// <summary>The merge state's title when the branch merges cleanly.</summary>
    public string? NoConflicts { get; init; }

    /// <summary>The merge state's title with conflicts.</summary>
    public string? Conflicts { get; init; }

    /// <summary>The merge area's title for a merged pull request.</summary>
    public string? Completed { get; init; }

    /// <summary>The merge area's title for a closed pull request.</summary>
    public string? Abandoned { get; init; }

    /// <summary>The Close button (the noun dropped).</summary>
    public string? Close { get; init; }

    /// <summary>The Reopen button (the noun dropped).</summary>
    public string? Reopen { get; init; }

    /// <summary>A resolved thread's button, with <see cref="PrPageLayout.ShortResolveWords"/> ("Reopen" when null).</summary>
    public string? ReopenThread { get; init; }

    public bool Equals(PrPageWords? other) =>
        other is not null && PageEquality.Equal(States, other.States) && RequestChanges == other.RequestChanges
        && ChangesRequested == other.ChangesRequested && Complete == other.Complete
        && NoConflicts == other.NoConflicts && Conflicts == other.Conflicts && Completed == other.Completed
        && Abandoned == other.Abandoned && Close == other.Close && Reopen == other.Reopen
        && ReopenThread == other.ReopenThread;

    public override int GetHashCode() => HashCode.Combine(States.Count, RequestChanges, Complete, Close);
}

/// <summary>
/// A host's Activity: the card's title, the filter's categories after "All activity" (in the host's order), the
/// category of a comment or thread, and of a history entry by its <c>action</c> (<see cref="ByAction"/>), or every
/// entry's (<see cref="History"/>, the issue's "History only"). An entry with no category shows under "All activity"
/// only.
/// </summary>
public sealed record PrActivity(string Title, IReadOnlyList<string> Categories, string Comments)
{
    public const string All = "All activity";

    /// <summary>The category of a history entry by its <c>action</c>.</summary>
    public IReadOnlyDictionary<string, string> ByAction { get; init; } = new Dictionary<string, string>().AsReadOnly();

    /// <summary>The category of every history entry; null: by <see cref="ByAction"/>.</summary>
    public string? History { get; init; }

    /// <summary>The category of the viewer's own comments and threads ("My comments"); null without one.</summary>
    public string? Mine { get; init; }

    /// <summary>Each account as its name and <c>@login</c> (GitLab's); false: its name alone (Bitbucket's).</summary>
    public bool Handles { get; init; } = true;

    /// <summary>A diff thread's header: "started a thread on the diff" (GitLab's) when null, else this verb then the
    /// file's name ("commented on index.js", Bitbucket's); a general comment then always "commented".</summary>
    public string? FileVerb { get; init; }

    /// <summary>The order, fixed (Bitbucket's newest first, no sort toggle); null: the user's sort (GitLab's).</summary>
    public bool? NewestFirst { get; init; }

    /// <summary>The entries under day headings ("Wednesday, November 19, 2025", Bitbucket's).</summary>
    public bool DayHeadings { get; init; }

    /// <summary>The filter's title for every entry, with their count ("Show everything (7)", Azure DevOps's); null:
    /// "All activity". The filter's value stays <see cref="All"/>.</summary>
    public string? AllTitle { get; init; }

    /// <summary>Each thread's status in its header, by the host's raw status (Azure DevOps's <c>active</c>,
    /// <c>fixed</c>…), in place of the "Resolved" line; empty shows none.</summary>
    public IReadOnlyDictionary<string, string> StatusTitles { get; init; } =
        new Dictionary<string, string>().AsReadOnly();

    /// <summary>The tab's count takes every note, the diff threads' comments too, as gitlab.com's Overview does (its
    /// <c>user_notes_count</c>); false counts the general comments only.</summary>
    public bool CountsThreadNotes { get; init; }

    /// <summary>The category of a history entry of <paramref name="action"/>; null when it has none.</summary>
    public string? Category(string? action) =>
        History ?? (action is not null && ByAction.TryGetValue(action, out var category) ? category : null);

    public static PrActivity GitLabMergeRequest { get; } = MakeGitLabMergeRequest();

    /// <summary>Bitbucket Cloud's Activity: All activity, All comments, My comments, Commits (its Tasks and Statuses are
    /// not in the API's activity), names without handles, "commented on &lt;file&gt;", newest first under day
    /// headings.</summary>
    public static PrActivity BitbucketPullRequest { get; } =
        new("Activity", ["All comments", "My comments", "Commits", "Tasks"], "All comments")
        {
            ByAction = new Dictionary<string, string> { ["commit"] = "Commits", ["task"] = "Tasks" }.AsReadOnly(),
            Mine = "My comments",
            Handles = false,
            FileVerb = "commented on",
            NewestFirst = true,
            DayHeadings = true,
        };

    /// <summary>Bitbucket Data Center's Activity: Cloud's, its filter All activity, All comments, My comments, Commits
    /// (the rescopes), Reviews (approved, removed approval, requested changes); no Tasks (its tasks are blocker
    /// comments, not activities: the Tasks card lists them) and no Statuses.</summary>
    public static PrActivity BitbucketDataCenterPullRequest { get; } =
        new("Activity", ["All comments", "My comments", "Commits", "Reviews"], "All comments")
        {
            ByAction = new Dictionary<string, string>
            {
                ["commit"] = "Commits",
                ["approved"] = "Reviews",
                ["unapproved"] = "Reviews",
                ["changes_requested"] = "Reviews",
            }.AsReadOnly(),
            Mine = "My comments",
            Handles = false,
            FileVerb = "commented on",
            NewestFirst = true,
            DayHeadings = true,
        };

    /// <summary>Azure DevOps's Activity: Show everything, then comments only or updates (its system entries) only;
    /// names without handles, "commented on &lt;file&gt;", newest first (the composer on top, "created the pull
    /// request" last), each thread's status as Azure names it.</summary>
    public static PrActivity AzureDevOpsPullRequest { get; } = new("Activity", ["Comments", "Updates"], "Comments")
    {
        History = "Updates",
        Handles = false,
        FileVerb = "commented on",
        NewestFirst = true,
        AllTitle = "Show everything",
        StatusTitles = new Dictionary<string, string>
        {
            ["active"] = "Active",
            ["pending"] = "Pending",
            ["fixed"] = "Resolved",
            ["wontFix"] = "Won't fix",
            ["byDesign"] = "By design",
            ["closed"] = "Closed",
        }.AsReadOnly(),
    };

    public static PrActivity GitLabIssue { get; } =
        new("Activity", ["Comments only", "History only"], "Comments only") { History = "History only" };

    private static PrActivity MakeGitLabMergeRequest()
    {
        const string approvals = "Approvals", people = "Assignees & reviewers", comments = "Comments";
        const string commits = "Commits & branches", edits = "Edits", labels = "Labels", lockStatus = "Lock status";
        const string mentions = "Mentions", status = "Merge request status", tracking = "Tracking";
        var byAction = new Dictionary<string, string>();
        (string Category, string[] Actions)[] table =
        [
            (approvals, ["approved", "unapproved", "requested_changes"]), (people, ["assignee", "reviewer"]),
            (comments, ["discussion"]), (commits, ["commit", "branch"]),
            (edits, ["description", "title", "outdated", "issue_type", "task"]), (labels, ["label"]),
            (lockStatus, ["locked", "unlocked"]), (mentions, ["cross_reference"]),
            (status, ["opened", "closed", "merged", "state"]), (tracking, ["milestone", "time_tracking"]),
        ];
        foreach (var (category, actions) in table)
        {
            foreach (var action in actions)
            {
                byAction[action] = category;
            }
        }

        return new PrActivity(
            "Activity",
            [approvals, people, comments, commits, edits, labels, lockStatus, mentions, status, tracking],
            comments)
        {
            ByAction = byAction.AsReadOnly(),
            CountsThreadNotes = true,
        };
    }

    public bool Equals(PrActivity? other) =>
        other is not null && Title == other.Title && Categories.SequenceEqual(other.Categories)
        && Comments == other.Comments && PageEquality.Equal(ByAction, other.ByAction) && History == other.History
        && Mine == other.Mine && Handles == other.Handles && FileVerb == other.FileVerb
        && NewestFirst == other.NewestFirst && DayHeadings == other.DayHeadings && AllTitle == other.AllTitle
        && PageEquality.Equal(StatusTitles, other.StatusTitles) && CountsThreadNotes == other.CountsThreadNotes;

    public override int GetHashCode() => HashCode.Combine(Title, Categories.Count, Comments, History);
}

/// <summary>The "Comments" card's filter (<see cref="PrPageLayout.CommentsCard"/>, GitHub's): every comment, review and
/// history entry; only the review conversations not resolved; or only what the viewer wrote. Kept in
/// <see cref="PrActivityView.Filter"/>, whose rebuilds it shares; any other value reads as <see cref="All"/>.</summary>
public enum PrCommentFilter
{
    All,
    Unresolved,
    Mine,
}

/// <summary>The comment filter's raw values ("All", "Unresolved", "Mine").</summary>
public static class PrCommentFilters
{
    /// <summary>Every filter, in Swift's <c>allCases</c> order.</summary>
    public static IReadOnlyList<PrCommentFilter> All { get; } =
        [PrCommentFilter.All, PrCommentFilter.Unresolved, PrCommentFilter.Mine];

    /// <summary>The filter's raw value, which is also its title.</summary>
    public static string RawValue(this PrCommentFilter filter) => filter switch
    {
        PrCommentFilter.All => "All",
        PrCommentFilter.Unresolved => "Unresolved",
        PrCommentFilter.Mine => "Mine",
        _ => throw new ArgumentOutOfRangeException(nameof(filter)),
    };

    /// <summary>The filter <paramref name="filter"/> names (<see cref="PrActivityView.Filter"/>); anything else is
    /// <see cref="PrCommentFilter.All"/>.</summary>
    public static PrCommentFilter Parse(string filter) => filter switch
    {
        "Unresolved" => PrCommentFilter.Unresolved,
        "Mine" => PrCommentFilter.Mine,
        _ => PrCommentFilter.All,
    };
}

/// <summary>What the Activity shows now: the filter's choice (<see cref="PrActivity.All"/> or a category) and the
/// order.</summary>
public sealed record PrActivityView
{
    /// <summary>The sort, remembered for the app (GitLab's toggle), read where a layout has an Activity.</summary>
    public const string NewestFirstKey = "hostedActivityNewestFirst";

    public string Filter { get; init; } = PrActivity.All;

    public bool NewestFirst { get; init; }
}

/// <summary>The pull request header's sentence under the title.</summary>
public enum PrMergeSentence
{
    /// <summary>"stub wants to merge 2 commits into [main] from [feature]", the state pill by "Open on &lt;host&gt;".</summary>
    WantsToMerge,

    /// <summary>GitLab's "[Open] stub requested to merge [feature] [copy] into [main] 2 days ago", the state badge
    /// first.</summary>
    RequestedToMerge,

    /// <summary>GitHub's "[Open] stub wants to merge 2 commits into [main] from [stub:feature]", the state badge first
    /// (merged: "&lt;merged by&gt; merged 2 commits into [main] from [stub:feature] &lt;time&gt;").</summary>
    StateFirst,

    /// <summary>Bitbucket's "[avatar] stub [feature] → [main] [Open] · Created 1 week ago · Last updated 2 days
    /// ago".</summary>
    Bitbucket,

    /// <summary>Azure DevOps's "[Active] [avatar] stub proposes to merge [feature] [copy] into [main] 1/3 comments
    /// resolved".</summary>
    AzureDevOps,
}

/// <summary>The issue header's sentence under the title.</summary>
public enum PrIssueSentence
{
    /// <summary>"reviewer opened this issue 2 days ago · 1 comment".</summary>
    OpenedThisIssue,

    /// <summary>GitLab's "[Open] reviewer opened this issue 2 days ago", the state badge first (no comment count).</summary>
    Created,

    /// <summary>GitHub's "[Open] reviewer opened this issue 2 days ago · 1 comment", the state badge first.</summary>
    OpenedStateFirst,
}

/// <summary>
/// The pages' dates against <see cref="Now"/>, one detail load's "now" (<see cref="LoadNow"/>), pinned for that load:
/// every rebuild and patch of it uses the same one, so an optimistic patch never changes date text; only a real reload
/// takes a new one. Made once per page or view, not per date.
/// </summary>
public sealed class PrPageDates
{
    private readonly string _format;

    /// <summary>Dates against <paramref name="now"/>, the absolute ones in <paramref name="dateFormat"/> (the dateFormat
    /// preference, a Unicode pattern; null: its 24 h default).</summary>
    public PrPageDates(DateTimeOffset now, string? dateFormat = null)
    {
        Now = now;
        _format = IcuDateFormat.ToDotNet(dateFormat ?? IcuDateFormat.DefaultPattern);
    }

    public DateTimeOffset Now { get; }

    /// <summary>QA launches only (<c>-HistqNow &lt;ISO 8601 date&gt;</c> with a hosting stub): the fixed "now" of every
    /// load, so the relative dates of stub shots never drift between runs. A real account always gets the clock.</summary>
    public static DateTimeOffset? FixedNow { get; set; }

    /// <summary>A detail load's "now": the clock, or <see cref="FixedNow"/>.</summary>
    public static DateTimeOffset LoadNow() => FixedNow ?? DateTimeOffset.UtcNow;

    /// <summary>"just now" under a minute (or after <see cref="Now"/>: an optimistic comment written since the load),
    /// else "5 minutes ago", "2 days ago", "1 week ago"… in English.</summary>
    public string Relative(DateTimeOffset date)
    {
        var elapsed = Now - date;
        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return "just now";
        }

        // Wall-clock times in the local zone. A month counts when going back that many months from "now" (the day
        // pinned to the month's last, Mar 31 to Feb 28) does not pass the date.
        var from = TimeZoneInfo.ConvertTime(date, TimeZoneInfo.Local).DateTime;
        var to = TimeZoneInfo.ConvertTime(Now, TimeZoneInfo.Local).DateTime;
        var months = ((to.Year - from.Year) * 12) + to.Month - from.Month;
        while (months > 0 && to.AddMonths(-months) < from)
        {
            months--;
        }

        if (months >= 12)
        {
            return Ago(months / 12, "year");
        }

        if (months >= 1)
        {
            return Ago(months, "month");
        }

        var days = (to.Date - from.Date).Days;
        if (to.TimeOfDay < from.TimeOfDay)
        {
            days--;
        }

        if (days >= 7)
        {
            return Ago(days / 7, "week");
        }

        if (days >= 1)
        {
            return Ago(days, "day");
        }

        return elapsed >= TimeSpan.FromHours(1)
            ? Ago((int)elapsed.TotalHours, "hour")
            : Ago((int)elapsed.TotalMinutes, "minute");
    }

    /// <summary><paramref name="date"/> in the user's date format (Settings › Appearance, 24 h by default), local time,
    /// the user's culture: the tooltip.</summary>
    public string Absolute(DateTimeOffset date)
    {
        try
        {
            return date.ToLocalTime().ToString(_format, CultureInfo.CurrentCulture);
        }
        catch (FormatException)
        {
            return date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            // A date the culture's calendar cannot show.
            return "";
        }
    }

    private static string Ago(int count, string unit) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {unit}{(count == 1 ? "" : "s")} ago");
}

/// <summary>The pages' dictionaries compared entry by entry, as Swift's <c>Equatable</c> does.</summary>
file static class PageEquality
{
    public static bool Equal<TKey>(IReadOnlyDictionary<TKey, string> a, IReadOnlyDictionary<TKey, string> b)
        where TKey : notnull =>
        a.Count == b.Count && a.All(entry => b.TryGetValue(entry.Key, out var value) && value == entry.Value);
}
