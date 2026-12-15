// The side column of an open pull request's Conversation: the host's side cards. Ported from PRDetailView.swift at
// 76522de: PRSideColumn 4104 (reviewersCard, hostSidebar, sideCards, gitHubMilestoneAndParticipants) and its extension's
// development 4254, PRBitbucketSidebar 4303-4482, PRMergeCheckRow 4486, PRAzureSidebar 4504, PRSideStatusRow 4578,
// HostProjectsCard 4600, HostSidebarEdit 4641, HostSidebar 4653-4877, PRSideEmpty 6009, PRPersonRow 6020, PRLabelChip
// 6165. Differences from the Mac:
// - GitHub's and the default layouts get the side cards (Reviewers, Assignees, Labels; on GitHub then Projects,
//   Milestone, Development and Participants), read-only as on the Mac. The host's sidebar (PrPageLayout.Sidebar,
//   GitLab's) gets its Edit menus, which only add (assign, ask to review, add a label: the Core's AddAssignees,
//   RequestReviewers and AddLabels): a click shows its part's spinner (faded in after SpinnerDelay) and turns every edit
//   off while an action runs, the write runs off the UI thread (PullRequestPage.Perform). The issue page builds the same
//   sidebar without its Reviewers part (AddHostSidebar, IssueDetailView). Bitbucket's sidebar
//   (PrPageLayout.BitbucketSidebar, Cloud and Data Center) in its order: Builds (the head's statuses, a click opening an
//   https page), Reports (Code Insights, once asked), Merge checks, Reviewers (the side cards' card), Tasks (resolve or
//   reopen, delete, and a box that adds one: each shown at once through PullRequestPage.Perform, the box off only for
//   sending while an action runs) and, on Cloud, Jira work items (opens the pull request on the host). A part whose
//   read failed says it could not be read; Merge checks and Tasks are left out when not read. The Tasks card is kept
//   across refreshes (only its rows are rebuilt), so the new task's box keeps its focus and caret. Azure DevOps's
//   sidebar (PRAzureSidebar 4504-4577, PrPageLayout.AzureSidebar): Reviewers under Required and Optional with each
//   one's vote in Azure's words and its toned icon, then Tags (read-only); Azure's policies show in its merge area
//   (PrMergeColumn), and the Mac shows no work items.
// - Avatars are the login's initials (PrUi.Avatar), with the account's real picture over them once loaded as
//   HostAvatars says (phase 18), as the Mac's GitHubUserAvatar: the reviewer and assignee rows, Azure DevOps's vote rows
//   (always drawn there: its pictures need the token) and the participants. A reviewer known by its login alone loads
//   GitHub's login avatar on github.com and stays drawn elsewhere (no avatar URL to load). Drawn in a stub run.
// - A Development issue of this repository opens in the detail (its card until the issue page lands, phase 10); another
//   repository's opens on the host only when its URL is on the pull request page's host (PrUi.OpenOnHost).
// - The cards are rebuilt only when the detail or the running action changed (an open menu stays open across the
//   view's other refreshes).
// - Every host string shown (logins, names, labels, milestones, projects, issue titles, build, report, check and task
//   texts), its tooltips and automation names go through DisplayText.Sanitize. UI thread.
using System.Globalization;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Histq.App.Hosting;

/// <summary>What the host's sidebar changes (HostSidebarEdit), each add-only: assign a user, ask a user to review, add
/// a label.</summary>
internal abstract record PrSidebarEdit
{
    private PrSidebarEdit()
    {
    }

    public sealed record Assign(HostedUser User) : PrSidebarEdit;

    public sealed record Review(HostedUser User) : PrSidebarEdit;

    public sealed record Label(string Name) : PrSidebarEdit;
}

/// <summary>
/// The side column of the tab's open pull request (PRSideColumn): <see cref="Show"/> with its detail at every refresh
/// of the Conversation; PrDetailView places <see cref="Element"/> to the right of the conversation when wide, at the end
/// of its column when narrow. UI thread.
/// </summary>
internal sealed class PrSideColumn
{
    private const string ReviewersGlyph = "";
    private const string AssigneesGlyph = "";
    private const string LabelsGlyph = "";
    private const string MilestoneGlyph = "";
    private const string ProjectsGlyph = "";
    private const string DevelopmentGlyph = "";
    private const string ParticipantsGlyph = "";
    private const string TimeGlyph = "";
    private const string OpenOnHostGlyph = "";
    private const string OpenIssueGlyph = "";
    private const string ClosedIssueGlyph = "";

    private const string BuildsGlyph = "";
    private const string ReportsGlyph = "";
    private const string MergeChecksGlyph = "";
    private const string TasksGlyph = "";
    private const string JiraGlyph = "";
    private const string TaskOpenGlyph = "";
    private const string TaskResolvedGlyph = "";
    private const string DeleteTaskGlyph = "";
    private const string NoVoteGlyph = "\uEA3A";

    private readonly RepoTabSession _session;
    private readonly StackPanel _root;
    private (PullRequestDetail Detail, PullRequestAction? Busy)? _shownOf;
    private bool _released;

    // Bitbucket's Tasks card, made once and kept across refreshes: its rows are rebuilt, its box stays.
    private Border? _tasksCard;
    private TextBlock? _tasksCount;
    private StackPanel? _taskRows;
    private TextBox? _taskBox;

    /// <summary>The text the box last wrote to the page's task draft (null: none yet): the draft goes into the box only
    /// when it differs (sent, put back after a failed write, another pull request), never over a keystroke.</summary>
    private string? _taskWritten;

    private int _tasksNumber;

    public PrSideColumn(RepoTabSession session)
    {
        _session = session;
        _root = new StackPanel { Spacing = PaletteResources.Double("CardSpacing") };
    }

    public FrameworkElement Element => _root;

    /// <summary>Another pull request opens: its cards are built anew.</summary>
    public void Reset() => _shownOf = null;

    /// <summary>The view leaves for good.</summary>
    public void Release() => _released = true;

    /// <summary>Shows the cards of <paramref name="detail"/> (pull request <paramref name="number"/>), rebuilt only when
    /// the detail or the running action changed.</summary>
    public void Show(PullRequestDetail detail, int number)
    {
        if (_released)
            return;
        PullRequestAction? busy = _session.PullDetail.Busy.GetValueOrDefault(number);
        // The task box follows the page's draft at every refresh (a sent task clears it, a failed one puts it back).
        SyncTaskBox();
        if (_shownOf is { } shown && ReferenceEquals(shown.Detail, detail) && Equals(shown.Busy, busy))
            return;
        _shownOf = (detail, busy);
        if (detail.Layout.BitbucketSidebar && !detail.Layout.Sidebar)
        {
            BitbucketSidebar(detail, number, busy);
            return;
        }

        _root.Children.Clear();
        if (detail.Layout.Sidebar)
            HostSidebar(detail, number, busy);
        else if (detail.Layout.AzureSidebar)
            AzureSidebar(detail);
        else
            SideCards(detail, number);
    }

    // GitHub's and the default side cards

    /// <summary>Each reviewer with the state of their latest review (reviewersCard).</summary>
    private Border ReviewersCard(PullRequestDetail detail)
    {
        FrameworkElement content = detail.Reviewers.Count == 0
            ? PrSideCards.Empty("No reviews")
            : PrSideCards.People(detail.Reviewers.Select(reviewer => (PrSideCards.Account(reviewer), reviewer.State)),
                showsState: true, HostAvatars.Of(_session.Hosting));
        return PrSideCards.Card("Reviewers", ReviewersGlyph, detail.Reviewers.Count, content);
    }

    /// <summary>Reviewers, Assignees and Labels; on GitHub's layout then Projects, Milestone, Development and Participants
    /// (sideCards).</summary>
    private void SideCards(PullRequestDetail detail, int number)
    {
        HostingStore store = _session.Hosting;
        HostedPullRequest pull = detail.Pull;
        _root.Children.Add(ReviewersCard(detail));
        if (store.Offers(HostingCapabilities.Assignees))
        {
            IReadOnlyList<HostedUser> assignees = pull.Assignees ?? [];
            _root.Children.Add(PrSideCards.Card("Assignees", AssigneesGlyph, assignees.Count, assignees.Count == 0
                ? PrSideCards.Empty("No one assigned")
                : PrSideCards.People(assignees.Select(user => (user, (string?)null)), showsState: false,
                    HostAvatars.Of(store))));
        }

        if (store.Offers(HostingCapabilities.Labels))
        {
            IReadOnlyList<HostedLabel> labels = pull.Labels ?? [];
            _root.Children.Add(PrSideCards.Card("Labels", LabelsGlyph, labels.Count,
                labels.Count == 0 ? PrSideCards.Empty("None yet") : PrSideCards.Labels(labels)));
        }

        if (!detail.Layout.GitHubSidebar)
            return;
        if (detail.Extras is { } extras)
            _root.Children.Add(ProjectsCard(extras.Projects, extras.ProjectCount, number));
        _root.Children.Add(PrSideCards.Card("Milestone", MilestoneGlyph, null, pull.Milestone is { } milestone
            ? PrSideCards.Line(milestone.Title, DisplayText.Sanitize(milestone.Title))
            : PrSideCards.Empty("No milestone")));
        if (detail.Extras?.ClosingIssues is { } issues)
            _root.Children.Add(DevelopmentCard(issues));
        IEnumerable<HostedUser?> everyone = new[] { pull.User }
            .Concat(pull.Assignees ?? []).Concat(pull.RequestedReviewers ?? [])
            .Concat(detail.Comments.Select(comment => comment.User))
            .Concat(detail.Reviews.Select(review => review.User))
            .Concat((detail.Threads.Value?.All ?? []).SelectMany(thread => thread.Comments.Select(comment => comment.User)));
        IReadOnlyList<HostedUser> participants = PrSideCards.Participants(everyone);
        _root.Children.Add(PrSideCards.Card("Participants", ParticipantsGlyph, participants.Count,
            PrSideCards.Avatars(participants, withNames: false, HostAvatars.Of(_session.Hosting))));
    }

    /// <summary>The Projects card (HostProjectsCard): the projects' titles, only their count when the token may not read
    /// them, and a button that opens the pull request on the host, where projects are set.</summary>
    private Border ProjectsCard(IReadOnlyList<string>? projects, int? count, int number)
    {
        FrameworkElement content;
        if (projects is not null)
        {
            if (projects.Count == 0)
            {
                content = PrSideCards.Empty("No projects");
            }
            else
            {
                // By position: two projects (an organization's, a user's) may share a title.
                var list = new StackPanel { Spacing = 4 };
                foreach (string title in projects)
                    list.Children.Add(PrSideCards.Line(title, DisplayText.Sanitize(title)));
                content = list;
            }
        }
        else if (count is { } known)
        {
            TextBlock empty = PrSideCards.Empty(known == 0 ? "No projects"
                : $"In {known.ToString(CultureInfo.InvariantCulture)} {(known == 1 ? "project" : "projects")} (names need the read:project permission)");
            empty.TextWrapping = TextWrapping.Wrap;
            content = empty;
        }
        else
        {
            content = PrSideCards.Empty("Could not be read");
        }

        string host = HostingStore.KindName(_session.Hosting.Kind);
        Button open = PrUi.IconButton(OpenOnHostGlyph, $"Set projects on {host}", $"Set projects on {host}");
        open.Click += (_, _) =>
            BrowserLaunch.Open(_session.Hosting.WebUrl(new HostedWebTarget.PullRequest(number))?.AbsoluteUri);
        return PrSideCards.Card("Projects", ProjectsGlyph, count ?? projects?.Count, content, open);
    }

    /// <summary>GitHub's Development card (development): the issues the pull request closes when merged, each a click
    /// target (one of this repository opens in the detail, another's on the host); "No linked issues" without any.</summary>
    private Border DevelopmentCard(IReadOnlyList<HostedPullRequestExtras.ClosingIssue> issues)
    {
        FrameworkElement content;
        if (issues.Count == 0)
        {
            content = PrSideCards.Empty("No linked issues");
        }
        else
        {
            var list = new StackPanel { Spacing = 4 };
            string? repository = _session.Hosting.Api?.Repository.FullName;
            foreach (HostedPullRequestExtras.ClosingIssue issue in issues)
                list.Children.Add(IssueRow(issue, repository));
            content = list;
        }

        return PrSideCards.Card("Development", DevelopmentGlyph, issues.Count, content);
    }

    private Button IssueRow(HostedPullRequestExtras.ClosingIssue issue, string? repository)
    {
        bool local = string.Equals(issue.Repository, repository, StringComparison.OrdinalIgnoreCase);
        string number = issue.Number.ToString(CultureInfo.InvariantCulture);
        string title = DisplayText.Sanitize(issue.Title);
        var icon = new FontIcon
        {
            Glyph = issue.IsOpen ? OpenIssueGlyph : ClosedIssueGlyph,
            FontSize = 12,
            Foreground = issue.IsOpen ? PaletteResources.Brush("DiffAddedSignBrush")
                : new SolidColorBrush(PaletteResources.Color("MergedToneColor")),
            Margin = new Thickness(0, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        var text = new TextBlock
        {
            Text = (local ? "" : DisplayText.Sanitize(issue.Repository)) + "#" + number + " " + title,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(icon);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        Button button = PrSideCards.PlainButton(row);
        string host = HostingStore.KindName(_session.Hosting.Kind);
        ToolTipService.SetToolTip(button, local ? $"Open issue #{number}" : $"Open on {host}");
        AutomationProperties.SetName(button, $"Issue {number}, {title}, {(issue.IsOpen ? "open" : "closed")}");
        int issueNumber = issue.Number;
        string? url = issue.Url;
        button.Click += (_, _) =>
        {
            if (local)
                _session.SelectHosted(new HostedItem.Issue(issueNumber), _session.PullDetail.DateFormat);
            else if (_shownOf is { } shown)
                // Only a link on the account's own host.
                PrUi.OpenOnHost(url, _session.Hosting, shown.Detail.Pull.Number);
        };
        return button;
    }

    // Bitbucket's sidebar

    /// <summary>Bitbucket's sidebar (PRBitbucketSidebar), in its order: Builds, Reports (once asked), Merge checks (when
    /// read), Reviewers, Tasks (when read), then Jira work items (Cloud's <see cref="PrPageLayout.JiraCard"/>). The
    /// Tasks card stays in the column across refreshes.</summary>
    private void BitbucketSidebar(PullRequestDetail detail, int number, PullRequestAction? busyAction)
    {
        List<UIElement> cards = [BuildsCard(detail)];
        if (detail.Reports.State != LoadableState.Idle)
            cards.Add(ReportsCard(detail.Reports));
        if (detail.MergeChecks is { } checks)
            cards.Add(MergeChecksCard(checks));
        cards.Add(ReviewersCard(detail));
        if (detail.Tasks is { } tasks)
            cards.Add(TasksCard(tasks, number, busyAction is not null));
        if (detail.Layout.JiraCard)
        {
            string host = HostingStore.KindName(_session.Hosting.Kind);
            string help = $"Open the Jira work items on {host}";
            Button open = PrUi.IconButton(OpenOnHostGlyph, help, help);
            open.Click += (_, _) =>
                BrowserLaunch.Open(_session.Hosting.WebUrl(new HostedWebTarget.PullRequest(number))?.AbsoluteUri);
            cards.Add(PrSideCards.Card("Jira work items", JiraGlyph, null, PrSideCards.Empty($"Shown on {host}"), open));
        }

        Replace(cards);
    }

    /// <summary>The column holds <paramref name="cards"/> in order; the Tasks card, when it stays, is never taken out
    /// (its box keeps its focus).</summary>
    private void Replace(List<UIElement> cards)
    {
        UIElement? kept = _tasksCard is { } tasks && cards.Contains(tasks) && _root.Children.Contains(tasks) ? tasks : null;
        for (int index = _root.Children.Count - 1; index >= 0; index--)
        {
            if (!ReferenceEquals(_root.Children[index], kept))
                _root.Children.RemoveAt(index);
        }

        // The kept card is the only child now: the cards before it go in front of it, the others after.
        int keptAt = kept is null ? -1 : cards.IndexOf(kept);
        for (int index = 0; index < cards.Count; index++)
        {
            if (index == keptAt)
                continue;
            if (index < keptAt)
                _root.Children.Insert(index, cards[index]);
            else
                _root.Children.Add(cards[index]);
        }
    }

    // Azure DevOps's sidebar

    /// <summary>Azure DevOps's sidebar (PRAzureSidebar): Reviewers under "Required" and "Optional", each with their
    /// vote as Azure words it (<see cref="HostedReview.Vote"/>, <see cref="HostedReview.IsRequired"/>), then Tags (the
    /// labels, read-only: Azure keeps no list of tags to pick from).</summary>
    private void AzureSidebar(PullRequestDetail detail)
    {
        List<HostedReview> reviews = [.. detail.Reviews.Where(review => review.Vote is not null && review.User is not null)];
        var groups = new StackPanel { Spacing = 10 };
        HostAvatars avatars = HostAvatars.Of(_session.Hosting);
        groups.Children.Add(VoteGroup("Required", [.. reviews.Where(review => review.IsRequired == true)], "No required reviewers", avatars));
        groups.Children.Add(VoteGroup("Optional", [.. reviews.Where(review => review.IsRequired != true)], "No optional reviewers", avatars));
        _root.Children.Add(PrSideCards.Card("Reviewers", ReviewersGlyph, reviews.Count, groups));
        IReadOnlyList<HostedLabel> labels = detail.Pull.Labels ?? [];
        _root.Children.Add(PrSideCards.Card("Tags", LabelsGlyph, labels.Count,
            labels.Count == 0 ? PrSideCards.Empty("No tags") : PrSideCards.Labels(labels)));
    }

    /// <summary>A reviewers' group: its title, then each reviewer's row (avatar, name, vote and its icon), or
    /// <paramref name="empty"/>.</summary>
    private static StackPanel VoteGroup(string title, IReadOnlyList<HostedReview> reviews, string empty, HostAvatars avatars)
    {
        var group = new StackPanel { Spacing = 6 };
        group.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, Opacity = 0.6 });
        if (reviews.Count == 0)
            group.Children.Add(PrSideCards.Empty(empty));
        foreach (HostedReview review in reviews)
            group.Children.Add(VoteRow(review, avatars));
        return group;
    }

    /// <summary>A reviewer and their vote: the avatar, the name (else the login) over the vote's words, the vote's icon
    /// at the end in its tone. The avatar loads as <paramref name="avatars"/> says (drawn on Azure DevOps).</summary>
    private static Grid VoteRow(HostedReview review, HostAvatars avatars)
    {
        HostedUser user = review.User ?? new HostedUser(0, "ghost");
        string name = DisplayText.Sanitize(user.Name ?? user.Login);
        (string words, string glyph, Brush? tone) = Vote(review.Vote ?? 0);
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        FrameworkElement avatar = PrUi.Avatar(user.Login, 22, avatars, user);
        avatar.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(avatar);
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });
        text.Children.Add(new TextBlock { Text = words, FontSize = 12, Opacity = 0.6 });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var icon = new FontIcon { Glyph = glyph, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        if (tone is null)
            icon.Opacity = 0.6;
        else
            icon.Foreground = tone;
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        Grid.SetColumn(icon, 2);
        row.Children.Add(icon);
        AutomationProperties.SetName(row, $"{name}, {words}");
        return row;
    }

    /// <summary>A vote as Azure DevOps words it, its icon and tone: 10 approved, 5 approved with suggestions, -5 waiting
    /// for the author, -10 rejected, else no vote.</summary>
    private static (string Words, string Glyph, Brush? Tone) Vote(int vote) => vote switch
    {
        10 => ("Approved", PrSideCards.PassedGlyph, PaletteResources.Brush("DiffAddedSignBrush")),
        5 => ("Approved with suggestions", PrSideCards.PassedGlyph, PaletteResources.Brush("DiffAddedSignBrush")),
        -5 => ("Waiting for author", PrSideCards.PendingGlyph, PrSideCards.PendingTone),
        -10 => ("Rejected", PrSideCards.FailedGlyph, PaletteResources.Brush("DiffRemovedSignBrush")),
        _ => ("No vote", NoVoteGlyph, null),
    };

    /// <summary>The head's builds (its statuses): "N of M builds passed", each a row opening its page.</summary>
    private static Border BuildsCard(PullRequestDetail detail)
    {
        Loadable<IReadOnlyList<HostedCheckRun>> checks = detail.Checks;
        IReadOnlyList<HostedCheckRun> runs = checks.Value ?? [];
        FrameworkElement content;
        switch (checks.State)
        {
            case LoadableState.Loaded when runs.Count == 0:
                content = PrSideCards.Empty("No builds");
                break;
            case LoadableState.Loaded:
                int passed = runs.Count(run => run.Status == "completed" && run.Conclusion == "success");
                var list = new StackPanel { Spacing = 6 };
                list.Children.Add(PrSideCards.Empty(Passed(passed, runs.Count, "build")));
                foreach (HostedCheckRun run in runs)
                {
                    (string glyph, Brush? tone) = BuildState(run);
                    list.Children.Add(PrSideCards.LinkRow(glyph, tone, run.Name, run.HtmlURL));
                }

                content = list;
                break;
            case LoadableState.Failed:
                content = PrSideCards.Empty("Could not be read");
                break;
            default:
                content = PrSideCards.Empty("Loading…");
                break;
        }

        return PrSideCards.Card("Builds", BuildsGlyph, runs.Count, content);
    }

    /// <summary>A build's icon and tone: unfinished gold, passed green, failed, timed out or cancelled red, any other
    /// result gray.</summary>
    private static (string Glyph, Brush? Tone) BuildState(HostedCheckRun run)
    {
        if (run.Status != "completed")
            return (PrSideCards.PendingGlyph, PrSideCards.PendingTone);
        return run.Conclusion switch
        {
            "success" => (PrSideCards.PassedGlyph, PaletteResources.Brush("DiffAddedSignBrush")),
            "failure" or "timed_out" or "cancelled" => (PrSideCards.FailedGlyph, PaletteResources.Brush("DiffRemovedSignBrush")),
            _ => (PrSideCards.OtherGlyph, null),
        };
    }

    /// <summary>Bitbucket's Reports (Code Insights on the head): "N of M reports passed", each report's result and
    /// title, a click opening its page.</summary>
    private static Border ReportsCard(Loadable<IReadOnlyList<HostedReport>> reports)
    {
        IReadOnlyList<HostedReport> list = reports.Value ?? [];
        FrameworkElement content;
        switch (reports.State)
        {
            case LoadableState.Loaded when list.Count == 0:
                content = PrSideCards.Empty("No reports");
                break;
            case LoadableState.Loaded:
                int passed = list.Count(report => report.Result == "PASSED");
                var rows = new StackPanel { Spacing = 6 };
                rows.Children.Add(PrSideCards.Empty(Passed(passed, list.Count, "report")));
                foreach (HostedReport report in list)
                {
                    (string glyph, Brush? tone) = PrSideCards.ResultState(report.Result);
                    rows.Children.Add(PrSideCards.LinkRow(glyph, tone, report.Title, report.Link?.OriginalString));
                }

                content = rows;
                break;
            case LoadableState.Failed:
                content = PrSideCards.Empty("Could not be read");
                break;
            default:
                content = PrSideCards.Empty("Loading…");
                break;
        }

        return PrSideCards.Card("Reports", ReportsGlyph, list.Count, content);
    }

    /// <summary>The pull request's merge checks: "N of M checks passed", each a row (PRMergeCheckRow).</summary>
    private static Border MergeChecksCard(IReadOnlyList<HostedMergeCheck> checks)
    {
        FrameworkElement content;
        if (checks.Count == 0)
        {
            content = PrSideCards.Empty("No merge checks");
        }
        else
        {
            int passed = checks.Count(check => check.Status == "PASSED");
            var rows = new StackPanel { Spacing = 6 };
            rows.Children.Add(PrSideCards.Empty(Passed(passed, checks.Count, "check")));
            foreach (HostedMergeCheck check in checks)
                rows.Children.Add(PrSideCards.MergeCheckRow(check));
            content = rows;
        }

        return PrSideCards.Card("Merge checks", MergeChecksGlyph, checks.Count, content);
    }

    /// <summary>"2 of 3 builds passed".</summary>
    private static string Passed(int passed, int count, string noun) =>
        $"{passed.ToString(CultureInfo.InvariantCulture)} of {count.ToString(CultureInfo.InvariantCulture)} {noun}{(count == 1 ? "" : "s")} passed";

    /// <summary>
    /// The Tasks card (tasksCard): its open tasks' count, each task with its box (a click resolves or reopens it) and a
    /// delete button, "No tasks" without any, then the box that adds one (Enter). A click shows at once and writes off
    /// the UI thread; the buttons are off while an action runs on the pull request or for a task not written yet. The
    /// card and its box are made once; only the rows change.
    /// </summary>
    private Border TasksCard(IReadOnlyList<HostedTask> tasks, int number, bool busy)
    {
        _tasksNumber = number;
        if (_tasksCard is null || _tasksCount is null || _taskRows is null || _taskBox is null)
        {
            _tasksCount = new TextBlock { FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            heading.Children.Add(PrUi.HeaderTitle("Tasks"));
            heading.Children.Add(_tasksCount);
            _taskRows = new StackPanel { Spacing = 6 };
            _taskBox = new TextBox { PlaceholderText = "Create a task", AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap };
            AutomationProperties.SetName(_taskBox, "Create a task");
            TextBox box = _taskBox;
            box.TextChanged += (_, _) =>
            {
                // The box's own write (raised after it, as a sent task's clear): never over a draft put back since.
                if (string.Equals(box.Text, _taskWritten, StringComparison.Ordinal))
                    return;
                _taskWritten = box.Text;
                _session.PullDetail.TaskDraft = box.Text;
            };
            box.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter)
                    return;
                e.Handled = true;
                SubmitTask();
            };
            var body = new StackPanel { Spacing = 6 };
            body.Children.Add(_taskRows);
            body.Children.Add(box);
            _tasksCard = PrUi.SectionCard(heading, TasksGlyph, null, body);
            SyncTaskBox();
        }

        int open = tasks.Count(task => !task.IsResolved);
        string count = open.ToString(CultureInfo.InvariantCulture);
        _tasksCount.Text = count;
        AutomationProperties.SetName(_tasksCard, $"Tasks {count}");
        _taskRows.Children.Clear();
        if (tasks.Count == 0)
            _taskRows.Children.Add(PrSideCards.Empty("No tasks"));
        foreach (HostedTask task in tasks)
            _taskRows.Children.Add(TaskRow(task, number, busy));
        return _tasksCard;
    }

    /// <summary>One task: its box (resolve or reopen), its text (struck through once resolved) and its delete
    /// button.</summary>
    private Grid TaskRow(HostedTask task, int number, bool busy)
    {
        bool pending = PrPlaceholderID.IsPlaceholder(task.Id);
        string text = DisplayText.Sanitize(task.Body);
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new FontIcon { Glyph = task.IsResolved ? TaskResolvedGlyph : TaskOpenGlyph, FontSize = 13 };
        if (task.IsResolved)
            icon.Foreground = PaletteResources.Brush("DiffAddedSignBrush");
        else
            icon.Opacity = 0.6;
        Button toggle = PrSideCards.PlainButton(icon);
        toggle.HorizontalAlignment = HorizontalAlignment.Left;
        toggle.VerticalAlignment = VerticalAlignment.Top;
        toggle.IsEnabled = !busy && !pending;
        string toggleName = task.IsResolved ? "Reopen the task" : "Resolve the task";
        ToolTipService.SetToolTip(toggle, toggleName);
        AutomationProperties.SetName(toggle, $"{toggleName}: {text}");
        long id = task.Id;
        bool resolves = !task.IsResolved;
        toggle.Click += (_, _) => Act(new PullRequestAction.SetTask(id, resolves), number);
        row.Children.Add(toggle);

        var body = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0),
        };
        if (task.IsResolved)
        {
            body.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
            body.Opacity = 0.6;
        }

        Grid.SetColumn(body, 1);
        row.Children.Add(body);

        Button delete = PrUi.IconButton(DeleteTaskGlyph, "Delete the task", $"Delete the task: {text}", size: 9);
        delete.VerticalAlignment = VerticalAlignment.Top;
        delete.IsEnabled = !busy && !pending;
        delete.Click += (_, _) => Act(new PullRequestAction.DeleteTask(id), number);
        Grid.SetColumn(delete, 2);
        row.Children.Add(delete);
        return row;
    }

    /// <summary>A task's click: shown at once by the page, written off the UI thread; nothing while an action runs.</summary>
    private void Act(PullRequestAction action, int number)
    {
        if (_released || _session.PullDetail.IsBusy(number))
            return;
        _ = _session.PullDetail.Perform(action, number, _session.PageHost);
    }

    /// <summary>Enter in the task box: the trimmed text as a new task, the box emptied at once; nothing without a text
    /// or while an action runs (typing stays open meanwhile).</summary>
    private void SubmitTask()
    {
        if (_released || _taskBox is not { } box)
            return;
        PullRequestPage page = _session.PullDetail;
        string text = box.Text.Trim();
        int number = _tasksNumber;
        if (text.Length == 0 || page.IsBusy(number) || page.Number != number)
            return;
        _taskWritten = "";
        page.TaskDraft = "";
        box.Text = "";
        _ = page.Perform(new PullRequestAction.CreateTask(text), number, _session.PageHost);
    }

    /// <summary>The page's task draft into the box when it differs from what the box last wrote.</summary>
    private void SyncTaskBox()
    {
        if (_taskBox is not { } box)
            return;
        string draft = _session.PullDetail.TaskDraft;
        if (string.Equals(_taskWritten, draft, StringComparison.Ordinal))
            return;
        _taskWritten = draft;
        box.Text = draft;
        box.SelectionStart = draft.Length;
    }

    // The host's sidebar

    /// <summary>The part whose edit runs (HostSidebar.Part).</summary>
    internal enum Part
    {
        Assignees,
        Reviewers,
        Labels,
    }

    /// <summary>The merge request's host sidebar (hostSidebar): its parts from the detail, its Edit menus running the
    /// detail's add-only actions.</summary>
    private void HostSidebar(PullRequestDetail detail, int number, PullRequestAction? busyAction)
    {
        HostingStore store = _session.Hosting;
        HostedPullRequest pull = detail.Pull;
        Part? running = busyAction switch
        {
            PullRequestAction.AddAssignees => Part.Assignees,
            PullRequestAction.RequestReviewers => Part.Reviewers,
            PullRequestAction.AddLabels => Part.Labels,
            _ => null,
        };
        string? approvalNote = detail.Approvals is { } approvals
            ? approvals.IsOptional ? "Approval is optional"
                : $"Requires {(approvals.Required ?? 0).ToString(CultureInfo.InvariantCulture)} {((approvals.Required ?? 0) == 1 ? "approval" : "approvals")}"
            : null;
        // GitLab's "N Reviewers" are the merge request's reviewers, each with their latest state: someone who only
        // approved is not one.
        var requested = new HashSet<string>((pull.RequestedReviewers ?? []).Select(user => user.Login), StringComparer.Ordinal);
        List<PrReviewer> reviewers = [.. detail.Reviewers.Where(reviewer => requested.Contains(reviewer.Login))];
        IReadOnlyList<HostedUser> assignees = pull.Assignees ?? [];
        IReadOnlyList<HostedUser> participants = PrSideCards.Participants(new[] { pull.User }
            .Concat(assignees).Concat(pull.RequestedReviewers ?? [])
            .Concat(detail.Comments.Select(comment => comment.User))
            .Concat((detail.Threads.Value?.All ?? []).SelectMany(thread => thread.Comments.Select(comment => comment.User))));

        AddHostSidebar(_root, assignees, reviewers, approvalNote, pull.Labels ?? [], pull.Milestone, pull.TimeStats,
            participants, detail.ReviewerCandidates, detail.LabelChoices, detail.Viewer,
            store.Offers(HostingCapabilities.Assignees), detail.IsOpen && store.Offers(HostingCapabilities.ReviewRequests),
            store.Offers(HostingCapabilities.Labels), running, _session.PullDetail.IsBusy(number), edit =>
            {
                if (_released)
                    return;
                PullRequestAction action = edit switch
                {
                    PrSidebarEdit.Assign assign => new PullRequestAction.AddAssignees([assign.User]),
                    PrSidebarEdit.Review review => new PullRequestAction.RequestReviewers([review.User]),
                    PrSidebarEdit.Label label => new PullRequestAction.AddLabels([label.Name]),
                    _ => throw new InvalidOperationException(),
                };
                _ = _session.PullDetail.Perform(action, number, _session.PageHost);
            }, HostAvatars.Of(_session.Hosting));
    }

    /// <summary>
    /// GitLab's right sidebar on the merge request and issue pages (HostSidebar), added to <paramref name="root"/> in
    /// its order and words, each part a card: "N Assignees" (Edit, "None - assign yourself"), on a merge request "N
    /// Reviewers" (Edit, "Approval is optional · Assign", "None - assign yourself"; <paramref name="reviewers"/> null:
    /// no part, an issue), Labels (Edit), Milestone, Time tracking (<paramref name="timeStats"/> null: no part) and "N
    /// Participants". The Edit menus only add; a click shows its part running at once (<paramref name="perform"/> runs
    /// the write off the UI thread). <paramref name="busy"/>: an action runs on the item, every edit is off.
    /// </summary>
    internal static void AddHostSidebar(
        Panel root, IReadOnlyList<HostedUser> assignees, IReadOnlyList<PrReviewer>? reviewers, string? approvalNote,
        IReadOnlyList<HostedLabel> labels, HostedMilestone? milestone, HostedTimeStats? timeStats,
        IReadOnlyList<HostedUser> participants, IReadOnlyList<HostedUser> candidates,
        IReadOnlyList<HostedLabel> labelChoices, HostedUser? viewer, bool canAssign, bool canReview, bool canLabel,
        Part? running, bool busy, Action<PrSidebarEdit> perform, HostAvatars avatars = default)
    {
        // Assignees
        root.Children.Add(PrSideCards.Card(Counted(assignees.Count, "Assignee"), AssigneesGlyph, null,
            People(assignees.Select(user => (user, (string?)null)), showsState: false, busy,
                canAssign && viewer is { } me ? () => perform(new PrSidebarEdit.Assign(me)) : null, avatars),
            UserMenu(Part.Assignees, "Edit", canAssign, [.. assignees.Select(user => user.Login)], candidates, running,
                busy, spinner: true, user => perform(new PrSidebarEdit.Assign(user)))));

        // Reviewers
        if (reviewers is not null)
        {
            var reviewersBody = new StackPanel { Spacing = 8 };
            if (approvalNote is not null)
            {
                var noteRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                noteRow.Children.Add(PrSideCards.Empty(approvalNote));
                if (UserMenu(Part.Reviewers, "Assign", canReview, [.. reviewers.Select(reviewer => reviewer.Login)],
                        candidates, running, busy, spinner: false, user => perform(new PrSidebarEdit.Review(user))) is { } assign)
                    noteRow.Children.Add(assign);
                reviewersBody.Children.Add(noteRow);
            }

            reviewersBody.Children.Add(People(reviewers.Select(reviewer => (PrSideCards.Account(reviewer), reviewer.State)),
                showsState: true, busy, canReview && viewer is { } reviewer ? () => perform(new PrSidebarEdit.Review(reviewer)) : null,
                avatars));
            root.Children.Add(PrSideCards.Card(Counted(reviewers.Count, "Reviewer"), ReviewersGlyph, null, reviewersBody,
                UserMenu(Part.Reviewers, "Edit", canReview, [.. reviewers.Select(reviewer => reviewer.Login)], candidates,
                    running, busy, spinner: true, user => perform(new PrSidebarEdit.Review(user)))));
        }

        // Labels
        root.Children.Add(PrSideCards.Card("Labels", LabelsGlyph, null,
            labels.Count == 0 ? PrSideCards.Empty("None") : PrSideCards.Labels(labels),
            LabelMenu(labels, labelChoices, canLabel, running == Part.Labels, busy,
                name => perform(new PrSidebarEdit.Label(name)))));

        // Milestone
        FrameworkElement shownMilestone = milestone is { } set
            ? PrSideCards.Line(set.Title, set.DueDate is { } due
                ? $"{DisplayText.Sanitize(set.Title)}, due {DisplayText.Sanitize(due)}"
                : DisplayText.Sanitize(set.Title))
            : PrSideCards.Empty("None");
        root.Children.Add(PrSideCards.Card("Milestone", MilestoneGlyph, null, shownMilestone));

        // Time tracking
        if (timeStats is { } time)
            root.Children.Add(PrSideCards.Card("Time tracking", TimeGlyph, null, TimeTracking(time)));

        // Participants
        root.Children.Add(PrSideCards.Card(Counted(participants.Count, "Participant"), ParticipantsGlyph, null,
            participants.Count == 0 ? PrSideCards.Empty("None") : PrSideCards.Avatars(participants, withNames: true, avatars)));
    }

    /// <summary>"0 Assignees", "1 Assignee": GitLab's titles.</summary>
    private static string Counted(int count, string noun) =>
        $"{count.ToString(CultureInfo.InvariantCulture)} {noun}{(count == 1 ? "" : "s")}";

    /// <summary>GitLab's one row: "Spent: 45m" at the start, "Est: 1h 30m" at the end; "No estimate or time spent"
    /// without either.</summary>
    private static FrameworkElement TimeTracking(HostedTimeStats time)
    {
        if (time.IsEmpty)
            return PrSideCards.Empty("No estimate or time spent");
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (time.Spent > 0)
            row.Children.Add(Caption($"Spent: {DisplayText.Sanitize(time.HumanSpent ?? Duration(time.Spent))}"));
        if (time.Estimate > 0)
        {
            TextBlock estimate = Caption($"Est: {DisplayText.Sanitize(time.HumanEstimate ?? Duration(time.Estimate))}");
            ToolTipService.SetToolTip(estimate, "Estimate");
            Grid.SetColumn(estimate, 1);
            row.Children.Add(estimate);
        }

        return row;
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        FontSize = 12,
        TextWrapping = TextWrapping.NoWrap,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };

    /// <summary>Seconds as "1h 30m" (GitLab sends its own words; this is for a host that does not).</summary>
    private static string Duration(int seconds)
    {
        int hours = seconds / 3600, minutes = seconds % 3600 / 60;
        var parts = new List<string>();
        if (hours > 0)
            parts.Add(hours.ToString(CultureInfo.InvariantCulture) + "h");
        if (minutes > 0 || hours == 0)
            parts.Add(minutes.ToString(CultureInfo.InvariantCulture) + "m");
        return string.Join(" ", parts);
    }

    /// <summary>The people of a part, or "None - assign yourself" (<paramref name="yourself"/>: the click, null for
    /// "None" alone).</summary>
    private static FrameworkElement People(
        IEnumerable<(HostedUser User, string? State)> list, bool showsState, bool busy, Action? yourself, HostAvatars avatars)
    {
        List<(HostedUser User, string? State)> people = [.. list];
        if (people.Count > 0)
            return PrSideCards.People(people, showsState, avatars);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        row.Children.Add(PrSideCards.Empty(yourself is null ? "None" : "None -"));
        if (yourself is not null)
        {
            Button button = SmallButton("assign yourself");
            button.IsEnabled = !busy;
            button.Click += (_, _) => yourself();
            row.Children.Add(button);
        }

        return row;
    }

    /// <summary>A part's menu of the users not <paramref name="taken"/> yet, each added with one click; null when the
    /// write or the list is missing. <paramref name="spinner"/>: it shows its part's edit running.</summary>
    private static DropDownButton? UserMenu(
        Part part, string title, bool enabled, IReadOnlyList<string> taken, IReadOnlyList<HostedUser> candidates,
        Part? running, bool busy, bool spinner, Action<HostedUser> add)
    {
        if (!enabled || candidates.Count == 0)
            return null;
        List<HostedUser> open = [.. candidates.Where(user => !taken.Contains(user.Login, StringComparer.Ordinal))];
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        foreach (HostedUser user in open)
        {
            string login = DisplayText.Sanitize(user.Login);
            var item = new MenuFlyoutItem
            {
                Text = user.Name is { } name ? $"{DisplayText.Sanitize(name)} (@{login})" : login,
            };
            HostedUser chosen = user;
            item.Click += (_, _) => add(chosen);
            menu.Items.Add(item);
        }

        DropDownButton button = MenuButton(title, spinner && running == part, menu);
        button.IsEnabled = !busy && open.Count > 0;
        ToolTipService.SetToolTip(button, open.Count == 0 ? "Everyone is added already"
            : title == "Edit" ? "Add someone" : "Ask someone to review");
        return button;
    }

    /// <summary>The Labels part's menu of the project's labels not on the item yet; null without the write or the
    /// list.</summary>
    private static DropDownButton? LabelMenu(
        IReadOnlyList<HostedLabel> labels, IReadOnlyList<HostedLabel> choices, bool canLabel, bool running, bool busy,
        Action<string> add)
    {
        if (!canLabel || choices.Count == 0)
            return null;
        var taken = new HashSet<string>(labels.Select(label => label.Name), StringComparer.Ordinal);
        List<HostedLabel> open = [.. choices.Where(label => !taken.Contains(label.Name))];
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        foreach (HostedLabel label in open)
        {
            var item = new MenuFlyoutItem { Text = DisplayText.Sanitize(label.Name) };
            string name = label.Name;
            item.Click += (_, _) => add(name);
            menu.Items.Add(item);
        }

        DropDownButton button = MenuButton("Edit", running, menu);
        button.IsEnabled = !busy && open.Count > 0;
        ToolTipService.SetToolTip(button, open.Count == 0 ? "Every label is added already" : "Add a label");
        return button;
    }

    /// <summary>A small capsule menu button (BottomBarButtonStyle, menu): the spinner (faded in after SpinnerDelay) while
    /// its part runs, then its title.</summary>
    private static DropDownButton MenuButton(string title, bool running, MenuFlyout menu)
    {
        ProgressRing spinner = PrUi.Spinner();
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(spinner);
        content.Children.Add(new TextBlock { Text = title, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var button = new DropDownButton
        {
            Content = content,
            Flyout = menu,
            Height = 22,
            MinHeight = 0,
            Padding = new Thickness(10, 0, 6, 0),
            CornerRadius = new CornerRadius(11),
            FontSize = 12,
        };
        AutomationProperties.SetName(button, title);
        PrUi.SetSpinner(spinner, running);
        return button;
    }

    /// <summary>A small capsule text button (BottomBarButtonStyle, height 22).</summary>
    private static Button SmallButton(string title)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = title, FontSize = 12 },
            Height = 22,
            MinHeight = 0,
            MinWidth = 0,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(11),
        };
        AutomationProperties.SetName(button, title);
        return button;
    }
}

/// <summary>The side cards' small pieces, shared with the issue page later: a side card, the empty line (PRSideEmpty),
/// a person row (PRPersonRow), a label chip (PRLabelChip), the participants' avatars. Host strings are sanitized here.
/// UI thread.</summary>
internal static class PrSideCards
{
    private const string ApprovedGlyph = "";
    private const string ChangesGlyph = "";
    private const string RequestedGlyph = "";
    private const string CommentedGlyph = "";

    /// <summary>A side card: its icon, <paramref name="title"/> and <paramref name="count"/> after it (none when null),
    /// <paramref name="accessory"/> at the header's end, then <paramref name="content"/> (SectionCard).</summary>
    internal static Border Card(string title, string glyph, int? count, UIElement content, FrameworkElement? accessory = null)
    {
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        heading.Children.Add(PrUi.HeaderTitle(title));
        string name = title;
        if (count is { } n)
        {
            string text = n.ToString(CultureInfo.InvariantCulture);
            heading.Children.Add(new TextBlock { Text = text, FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center });
            name = $"{title} {text}";
        }

        Border card = PrUi.SectionCard(heading, glyph, accessory, content);
        AutomationProperties.SetName(card, name);
        return card;
    }

    /// <summary>A part's empty line in secondary text (PRSideEmpty).</summary>
    internal static TextBlock Empty(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Opacity = 0.6,
        VerticalAlignment = VerticalAlignment.Center,
    };

    internal const string PendingGlyph = "\uE823";
    internal const string PassedGlyph = "\uEC61";
    internal const string FailedGlyph = "\uEB90";
    internal const string OtherGlyph = "\uECC9";

    /// <summary>The pending rows' gold (the conflict tone).</summary>
    internal static Brush PendingTone => new SolidColorBrush(PaletteResources.Color("ConflictToneColor"));

    /// <summary>A merge check's or a report's icon and tone by its result: <c>PASSED</c> green, <c>FAILED</c> red,
    /// <c>PENDING</c> gold, anything else gray (null: the secondary opacity).</summary>
    internal static (string Glyph, Brush? Tone) ResultState(string? result) => result switch
    {
        "PASSED" => (PassedGlyph, PaletteResources.Brush("DiffAddedSignBrush")),
        "FAILED" => (FailedGlyph, PaletteResources.Brush("DiffRemovedSignBrush")),
        "PENDING" => (PendingGlyph, PendingTone),
        _ => (OtherGlyph, null),
    };

    /// <summary>A status row (PRSideStatusRow): the icon in its tone (the secondary opacity without one), then the host's
    /// text on at most two lines.</summary>
    internal static Grid StatusRow(string glyph, Brush? tone, string rawText)
    {
        string text = DisplayText.Sanitize(rawText);
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 0, 0),
        };
        if (tone is null)
            icon.Opacity = 0.6;
        else
            icon.Foreground = tone;
        AutomationProperties.SetAccessibilityView(icon, AccessibilityView.Raw);
        row.Children.Add(icon);
        var label = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        AutomationProperties.SetName(row, text);
        return row;
    }

    /// <summary>A build's or a report's row: a click opens its page when the host gave an absolute https URL (without
    /// userinfo, on any host, as the Checks tab's rows), off otherwise; "Open &lt;name&gt;" in its tooltip.</summary>
    internal static Button LinkRow(string glyph, Brush? tone, string rawText, string? link)
    {
        string text = DisplayText.Sanitize(rawText);
        string? url = WebLink.WebUri(link) is { } uri && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            ? uri.AbsoluteUri
            : null;
        Button button = PlainButton(StatusRow(glyph, tone, rawText));
        button.IsEnabled = url is not null;
        ToolTipService.SetToolTip(button, url is null ? text : $"Open {text}");
        AutomationProperties.SetName(button, url is null ? text : $"Open {text}");
        button.Click += (_, _) => BrowserLaunch.Open(url);
        return button;
    }

    /// <summary>A merge check's row (PRMergeCheckRow: Bitbucket's Merge checks card, Azure DevOps's merge area): passed,
    /// failed, pending or other, its name, and whether it blocks the merge as its tooltip.</summary>
    internal static Grid MergeCheckRow(HostedMergeCheck check)
    {
        (string glyph, Brush? tone) = ResultState(check.Status);
        Grid row = StatusRow(glyph, tone, check.Name);
        ToolTipService.SetToolTip(row, check.Blocking ? "Blocks the merge" : check.Required ? "Required"
            : DisplayText.Sanitize(check.Name));
        return row;
    }

    /// <summary>One line of host text cut with an ellipsis, <paramref name="tooltip"/> (sanitized by the caller) in its
    /// tooltip.</summary>
    internal static TextBlock Line(string raw, string tooltip)
    {
        var line = new TextBlock
        {
            Text = DisplayText.Sanitize(raw),
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        ToolTipService.SetToolTip(line, tooltip);
        return line;
    }

    /// <summary>A list of person rows, their avatars loaded as <paramref name="avatars"/> says (drawn only by
    /// default).</summary>
    internal static StackPanel People(
        IEnumerable<(HostedUser User, string? State)> people, bool showsState, HostAvatars avatars = default)
    {
        var list = new StackPanel { Spacing = 6 };
        foreach ((HostedUser user, string? state) in people)
            list.Children.Add(PersonRow(user, state, showsState, avatars));
        return list;
    }

    /// <summary>A reviewer's account (its id 0 when unknown), for its avatar: with neither id nor avatar URL it loads
    /// GitHub's avatar of the login on github.com (<see cref="AvatarStore.GitHub"/> takes a login alone) and stays drawn
    /// on the other hosts, which load only an avatar URL.</summary>
    internal static HostedUser Account(PrReviewer reviewer) => new(reviewer.UserID ?? 0, reviewer.Login, reviewer.AvatarURL);

    /// <summary>A reviewer or an assignee (PRPersonRow): the avatar (its picture as <paramref name="avatars"/> says for
    /// <paramref name="user"/>, raw), the login, and for a reviewer the state of their review at the end.</summary>
    internal static Grid PersonRow(HostedUser user, string? state, bool showsState, HostAvatars avatars = default)
    {
        string login = DisplayText.Sanitize(user.Login);
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(PrUi.Avatar(login, 16, avatars, user));
        var name = new TextBlock
        {
            Text = login,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(name, 1);
        row.Children.Add(name);
        string stateText = state switch
        {
            "APPROVED" => "approved",
            "CHANGES_REQUESTED" => "requested changes",
            "DISMISSED" => "review dismissed",
            null => "review requested",
            _ => "commented",
        };
        if (showsState)
        {
            var icon = new FontIcon
            {
                Glyph = state switch
                {
                    "APPROVED" => ApprovedGlyph,
                    "CHANGES_REQUESTED" => ChangesGlyph,
                    null => RequestedGlyph,
                    _ => CommentedGlyph,
                },
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            switch (state)
            {
                case "APPROVED":
                    icon.Foreground = PaletteResources.Brush("DiffAddedSignBrush");
                    break;
                case "CHANGES_REQUESTED":
                    icon.Foreground = PaletteResources.Brush("DiffRemovedSignBrush");
                    break;
                default:
                    icon.Opacity = 0.6;
                    break;
            }

            ToolTipService.SetToolTip(icon, stateText);
            Grid.SetColumn(icon, 2);
            row.Children.Add(icon);
        }

        AutomationProperties.SetName(row, showsState ? $"{login}, {stateText}" : login);
        return row;
    }

    /// <summary>The labels, one chip per line.</summary>
    internal static StackPanel Labels(IReadOnlyList<HostedLabel> labels)
    {
        var list = new StackPanel { Spacing = 6 };
        foreach (HostedLabel label in labels)
            list.Children.Add(LabelChip(label));
        return list;
    }

    /// <summary>A label (PRLabelChip): its color as a dot (the label's own data), then its name, in a capsule; its
    /// description in the tooltip.</summary>
    internal static Border LabelChip(HostedLabel label)
    {
        string name = DisplayText.Sanitize(label.Name);
        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Dot(label.Color) is { } color
                ? new SolidColorBrush(color)
                : new SolidColorBrush(PrUi.WithAlpha(Microsoft.UI.Colors.White, 0.6)),
        };
        AutomationProperties.SetAccessibilityView(dot, AccessibilityView.Raw);
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        content.Children.Add(dot);
        content.Children.Add(new TextBlock
        {
            Text = name,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var chip = new Border
        {
            Child = content,
            Height = 20,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(10),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = PaletteResources.Brush("TabFillBrush"),
        };
        ToolTipService.SetToolTip(chip, label.Description is { Length: > 0 } description ? DisplayText.Sanitize(description) : name);
        AutomationProperties.SetName(chip, name);
        return chip;
    }

    /// <summary><c>RRGGBB</c> from the host; null when it is not one.</summary>
    private static Windows.UI.Color? Dot(string? hex)
    {
        if (hex is not { Length: 6 } || !uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint value))
            return null;
        return Windows.UI.Color.FromArgb(0xFF, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }

    /// <summary>Everyone in <paramref name="users"/> once (by login), in order, without the deleted accounts
    /// (HostSidebar.participants).</summary>
    internal static IReadOnlyList<HostedUser> Participants(IEnumerable<HostedUser?> users)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. users.OfType<HostedUser>().Where(user => seen.Add(user.Login))];
    }

    /// <summary>The participants' avatars, 22 wide and 6 apart, wrapping, each with its real picture as
    /// <paramref name="avatars"/> says (drawn only by default); each login (with its name: <paramref name="withNames"/>,
    /// "Name (@login)") in its tooltip; read as one element.</summary>
    internal static FrameworkElement Avatars(
        IReadOnlyList<HostedUser> participants, bool withNames, HostAvatars avatars = default)
    {
        var grid = new VariableSizedWrapGrid
        {
            Orientation = Orientation.Horizontal,
            ItemWidth = 28,
            ItemHeight = 28,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var logins = new List<string>();
        foreach (HostedUser user in participants)
        {
            string login = DisplayText.Sanitize(user.Login);
            logins.Add(login);
            FrameworkElement avatar = PrUi.Avatar(login, 22, avatars, user);
            avatar.HorizontalAlignment = HorizontalAlignment.Left;
            avatar.VerticalAlignment = VerticalAlignment.Top;
            if (withNames && user.Name is { } name)
                ToolTipService.SetToolTip(avatar, $"{DisplayText.Sanitize(name)} (@{login})");
            grid.Children.Add(avatar);
        }

        AutomationProperties.SetName(grid, "Participants: " + string.Join(", ", logins));
        return grid;
    }

    /// <summary>A borderless button around <paramref name="content"/> with the hover fill (plain style), clear while off
    /// (a task's box while an action runs, a build without a page).</summary>
    internal static Button PlainButton(UIElement content)
    {
        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        var button = new Button
        {
            Content = content,
            Padding = new Thickness(4, 2, 4, 2),
            MinWidth = 0,
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = clear,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
        };
        button.Resources["ButtonBackgroundDisabled"] = clear;
        button.Resources["ButtonBorderBrushDisabled"] = clear;
        return button;
    }
}
