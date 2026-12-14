// The side column of an open pull request's Conversation: the host's side cards. Ported from PRDetailView.swift at
// 76522de: PRSideColumn 4104 (reviewersCard, hostSidebar, sideCards, gitHubMilestoneAndParticipants) and its extension's
// development 4254, HostProjectsCard 4600, HostSidebarEdit 4641, HostSidebar 4653-4877, PRSideEmpty 6009, PRPersonRow
// 6020, PRLabelChip 6165. Differences from the Mac:
// - GitHub's and the default layouts get the side cards (Reviewers, Assignees, Labels; on GitHub then Projects,
//   Milestone, Development and Participants), read-only as on the Mac. The host's sidebar (PrPageLayout.Sidebar,
//   GitLab's) gets its Edit menus, which only add (assign, ask to review, add a label: the Core's AddAssignees,
//   RequestReviewers and AddLabels): a click shows its part's spinner (faded in after SpinnerDelay) and turns every edit
//   off while an action runs, the write runs off the UI thread (PullRequestPage.Perform). The issue page builds the same
//   sidebar without its Reviewers part (AddHostSidebar, IssueDetailView). Bitbucket's and Azure DevOps's sidebars come
//   with their hosts' app phases: those layouts show the side cards until then.
// - Avatars are the login's initials (PrUi.Avatar; real avatars come in phase 18).
// - A Development issue of this repository opens in the detail (its card until the issue page lands, phase 10); another
//   repository's opens on the host only when its URL is on the pull request page's host (PrUi.OpenOnHost).
// - The cards are rebuilt only when the detail or the running action changed (an open menu stays open across the
//   view's other refreshes).
// - Every host string shown (logins, names, labels, milestones, projects, issue titles), its tooltips and automation
//   names go through DisplayText.Sanitize. UI thread.
using System.Globalization;
using Histq.App.Repo;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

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

    private readonly RepoTabSession _session;
    private readonly StackPanel _root;
    private (PullRequestDetail Detail, PullRequestAction? Busy)? _shownOf;
    private bool _released;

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
        if (_shownOf is { } shown && ReferenceEquals(shown.Detail, detail) && Equals(shown.Busy, busy))
            return;
        _shownOf = (detail, busy);
        _root.Children.Clear();
        if (detail.Layout.Sidebar)
            HostSidebar(detail, number, busy);
        else
            SideCards(detail, number);
    }

    // GitHub's and the default side cards

    /// <summary>Each reviewer with the state of their latest review (reviewersCard).</summary>
    private Border ReviewersCard(PullRequestDetail detail)
    {
        FrameworkElement content = detail.Reviewers.Count == 0
            ? PrSideCards.Empty("No reviews")
            : PrSideCards.People(detail.Reviewers.Select(reviewer => (reviewer.Login, reviewer.State)), showsState: true);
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
                : PrSideCards.People(assignees.Select(user => (user.Login, (string?)null)), showsState: false)));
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
            PrSideCards.Avatars(participants, withNames: false)));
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
            });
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
        Part? running, bool busy, Action<PrSidebarEdit> perform)
    {
        // Assignees
        root.Children.Add(PrSideCards.Card(Counted(assignees.Count, "Assignee"), AssigneesGlyph, null,
            People(assignees.Select(user => (user.Login, (string?)null)), showsState: false, busy,
                canAssign && viewer is { } me ? () => perform(new PrSidebarEdit.Assign(me)) : null),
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

            reviewersBody.Children.Add(People(reviewers.Select(reviewer => (reviewer.Login, reviewer.State)), showsState: true,
                busy, canReview && viewer is { } reviewer ? () => perform(new PrSidebarEdit.Review(reviewer)) : null));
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
            participants.Count == 0 ? PrSideCards.Empty("None") : PrSideCards.Avatars(participants, withNames: true)));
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
        IEnumerable<(string Login, string? State)> list, bool showsState, bool busy, Action? yourself)
    {
        List<(string Login, string? State)> people = [.. list];
        if (people.Count > 0)
            return PrSideCards.People(people, showsState);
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

    /// <summary>A list of person rows.</summary>
    internal static StackPanel People(IEnumerable<(string Login, string? State)> people, bool showsState)
    {
        var list = new StackPanel { Spacing = 6 };
        foreach ((string login, string? state) in people)
            list.Children.Add(PersonRow(login, state, showsState));
        return list;
    }

    /// <summary>A reviewer or an assignee (PRPersonRow): the avatar, the login, and for a reviewer the state of their
    /// review at the end.</summary>
    internal static Grid PersonRow(string rawLogin, string? state, bool showsState)
    {
        string login = DisplayText.Sanitize(rawLogin);
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(PrUi.Avatar(login, 16));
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

    /// <summary>The participants' avatars, 22 wide and 6 apart, wrapping; each login (with its name:
    /// <paramref name="withNames"/>, "Name (@login)") in its tooltip; read as one element.</summary>
    internal static FrameworkElement Avatars(IReadOnlyList<HostedUser> participants, bool withNames)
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
            Border avatar = PrUi.Avatar(login, 22);
            avatar.HorizontalAlignment = HorizontalAlignment.Left;
            avatar.VerticalAlignment = VerticalAlignment.Top;
            if (withNames && user.Name is { } name)
                ToolTipService.SetToolTip(avatar, $"{DisplayText.Sanitize(name)} (@{login})");
            grid.Children.Add(avatar);
        }

        AutomationProperties.SetName(grid, "Participants: " + string.Join(", ", logins));
        return grid;
    }

    /// <summary>A borderless button around <paramref name="content"/> with the hover fill (plain style).</summary>
    internal static Button PlainButton(UIElement content)
    {
        var button = new Button
        {
            Content = content,
            Padding = new Thickness(4, 2, 4, 2),
            MinWidth = 0,
            MinHeight = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
        };
        return button;
    }
}
