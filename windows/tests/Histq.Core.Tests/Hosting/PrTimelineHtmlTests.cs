// Rows for the Conversation page's HTML (PrTimeline.Page, PrTimelineHtml.Split, PrTimeline.BodyHtml and the
// stylesheet): every string a host sent and Histq writes into the page (logins, names, roles, paths, diff lines,
// reasons, a failure's message, a history entry's text, a body without HTML) is escaped, a hidden comment's host reason
// never shows, and the slots the app draws on are Histq's own ids, never inside a body, so a host's body can neither
// add a slot nor move where the page splits.
// Ported from PRTimelineView.swift's PRTimelineHTML at 76522de (task 7.4). No Mac test spec: the Mac builder has no
// test of its own; these rows are Windows-only. Pure: no request, a fixed now (2026-12-05T12:00:00Z), and only relative
// dates are asserted (the absolute tooltip is local time).
using System.Text.RegularExpressions;

namespace Histq.Core.Tests;

public sealed partial class PrTimelineHtmlTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Yesterday = Now.AddDays(-1);
    private static readonly HostedUser Octo = new(10, "octo");

    /// <summary>What GitHub's client offers (reactions in the headers, hide reasons, Edit and Delete...); no
    /// request is made.</summary>
    private static PrGeneralOptions GitHubOptions =>
        PrGeneralOptions.For(new GitHubClient("github.com", null), new Dictionary<long, bool>());

    private static HostedComment Comment(
        long id, HostedUser? user = null, string? body = "c", string? html = null, IReadOnlyList<HostedReaction>? reactions = null) =>
        new()
        {
            Id = id,
            User = user ?? Octo,
            Body = body,
            BodyHTML = html,
            CreatedAt = Yesterday,
            HostKey = $"IC_{id}",
            ViewerCanEdit = true,
            ViewerCanDelete = true,
            Reactions = reactions ?? [],
        };

    private static HostedReviewComment ReviewComment(
        long id, string path = "a.txt", string hunk = "@@ -1 +1 @@\n-a\n+b", long? replyTo = null) =>
        new()
        {
            Id = id,
            PullRequestReviewID = 300,
            InReplyToID = replyTo,
            Path = path,
            Line = 1,
            Side = "RIGHT",
            DiffHunk = hunk,
            Body = "r",
            BodyHTML = "<p>r</p>",
            User = Octo,
            CreatedAt = Yesterday,
            HostKey = $"PRRC_{id}",
            ViewerCanEdit = true,
            ViewerCanDelete = true,
        };

    private static Loadable<PrThreads> Threads(params HostedReviewComment[] comments) =>
        PrThreads.From(
            Loadable<IReadOnlyList<HostedReviewComment>>.Loaded(comments),
            Loadable<IReadOnlyList<HostedReviewThreadState>>.Loaded(
                [new("T1", false, false, true, false, comments[0].Id)]),
            "GitHub");

    /// <summary>GitHub's page, as the page model builds it (PullRequestPage.Paged with the GitHub layout).</summary>
    private static PrTimelineHtml GitHubPage(
        IReadOnlyList<HostedComment> comments, HostedUser? author = null, string? html = "<p>Hi</p>", string? markdown = "Hi",
        Loadable<PrThreads>? threads = null, IReadOnlyDictionary<long, string>? roles = null,
        IReadOnlyList<HostedTimelineEvent>? events = null, HostedIssueExtras.PinnedComment? pin = null,
        IReadOnlyList<HostedReview>? reviews = null, PrGeneralOptions? options = null) =>
        PrTimeline.Page(
            author ?? Octo, "commented", Yesterday, html, markdown, comments, Now, reviews ?? [], threads, null,
            options ?? GitHubOptions, null, roles ?? new Dictionary<long, string>(), authorOnly: true, descriptionReactions: true,
            events: events, commentFilter: PrCommentFilter.All, viewerID: Octo.Id, pin: pin, descriptionEditable: true);

    // 1: a hostile login as the item's author and a comment's author is escaped in its header, and no tag of it is left.
    [Fact]
    public void AHostileLoginIsEscaped()
    {
        var hostile = new HostedUser(11, "<script>x\"'&");
        var page = GitHubPage([Comment(101, hostile)], author: hostile);

        Assert.Contains("<b>&lt;script&gt;x&quot;&#39;&amp;</b>", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", page.Html, StringComparison.Ordinal);
        Assert.Contains(">1 day ago<", page.Html, StringComparison.Ordinal);
    }

    // 2: GitLab's Activity names an account by its name, then its handle: both escaped.
    [Fact]
    public void AnActivityNameAndHandleAreEscaped()
    {
        var user = new HostedUser(12, "N<a>", Name: "N<a>");
        var activity = new PrActivityPage(PrActivity.GitLabMergeRequest, new PrActivityView(), [], CollapsesReplies: true)
        {
            HeaderEdit = true,
            Roles = new Dictionary<long, string>(),
        };
        var page = PrTimeline.Page(
            Octo, "requested to merge", Yesterday, null, "Hi", [Comment(101, user)], Now, activity: activity);

        Assert.Contains("<b>N&lt;a&gt;</b> <span class=\"handle\">@N&lt;a&gt;</span>", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("N<a>", page.Html, StringComparison.Ordinal);
    }

    // 3: a member role the host sent is escaped in its badge.
    [Fact]
    public void ARoleIsEscaped()
    {
        var other = new HostedUser(13, "other");
        var page = GitHubPage([Comment(101, other)], roles: new Dictionary<long, string> { [13] = "Own<er>" });

        Assert.Contains("<span class=\"role\">Own&lt;er&gt;</span>", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("Own<er>", page.Html, StringComparison.Ordinal);
    }

    // 4: a thread's path is escaped in its tooltip, its folder and its file name.
    [Fact]
    public void AThreadPathIsEscaped()
    {
        var page = GitHubPage([], threads: Threads(ReviewComment(401, path: "a/<b>/c\".cs")));

        Assert.Contains("title=\"a/&lt;b&gt;/c&quot;.cs\"", page.Html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"folder\">a/&lt;b&gt;</span>", page.Html, StringComparison.Ordinal);
        Assert.Contains("<span class=\"file\">/c&quot;.cs</span>", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<b>/", page.Html, StringComparison.Ordinal);
    }

    // 5: a commented diff line is escaped in its cell; a removed line's sign is U+2212.
    [Fact]
    public void ADiffLineIsEscaped()
    {
        var page = GitHubPage([], threads: Threads(ReviewComment(401, hunk: "@@ -1 +1 @@\n-old\n+new & \"q\"")));

        Assert.Contains("<td class=\"code\">new &amp; &quot;q&quot;</td>", page.Html, StringComparison.Ordinal);
        Assert.Contains("<td class=\"sign\">−</td><td class=\"code\">old</td>", page.Html, StringComparison.Ordinal);
    }

    // 6: the threads' failure message is escaped.
    [Fact]
    public void AThreadsFailureIsEscaped()
    {
        var page = GitHubPage([], threads: Loadable<PrThreads>.Failed("bad <x>"));

        Assert.Contains("The inline review comments did not load: bad &lt;x&gt;", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<x>", page.Html, StringComparison.Ordinal);
    }

    // 7: a history entry without its own HTML shows its text escaped.
    [Fact]
    public void AHistoryEntryTextIsEscaped()
    {
        var page = GitHubPage([], events: [new HostedTimelineEvent("e1", Octo, Yesterday, "renamed <x>")]);

        Assert.Contains("<div class=\"body\"><p>renamed &lt;x&gt;</p></div>", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<x>", page.Html, StringComparison.Ordinal);
    }

    // 8: who pinned a comment is escaped in its header's tag and in the pinned block.
    [Fact]
    public void WhoPinnedIsEscaped()
    {
        var page = GitHubPage(
            [Comment(101)], pin: new HostedIssueExtras.PinnedComment(101, new HostedUser(14, "<p>")));

        Assert.Contains("<span class=\"pin-tag\">· Pinned by <b>&lt;p&gt;</b></span>", page.Html, StringComparison.Ordinal);
        Assert.Contains("<div class=\"pin-by\">\U0001F4CC Pinned by <b>&lt;p&gt;</b></div>", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<p></b>", page.Html, StringComparison.Ordinal);
    }

    // 9: a comment without the host's HTML shows its markdown as escaped plain text.
    [Fact]
    public void ABodyWithoutHtmlIsEscapedPlainText()
    {
        var page = GitHubPage([Comment(101, body: "md <b>\"x\"</b>")]);

        Assert.Contains("<p class=\"plain\">md &lt;b&gt;&quot;x&quot;&lt;/b&gt;</p>", page.Html, StringComparison.Ordinal);
        Assert.Equal("<p class=\"plain\">a &amp; b</p>", PrTimeline.BodyHtml(null, "a & b"));
        Assert.Equal("<p>host</p>", PrTimeline.BodyHtml("<p>host</p>", "a & b"));
        Assert.Null(PrTimeline.BodyHtml(null, ""));
    }

    // 10: a hidden comment's reason outside the known ones never shows: the header says it was hidden.
    [Fact]
    public void AnUnknownHiddenReasonNeverShows()
    {
        var hidden = Comment(101) with { IsMinimized = true, MinimizedReason = "<x>" };
        var page = GitHubPage([hidden]);

        Assert.Contains(
            "<span class=\"hidden-as\" title=\"This comment was hidden\">This comment was hidden</span>", page.Html,
            StringComparison.Ordinal);
        Assert.Contains("data-slot=\"cshow-g101\"", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("&lt;x&gt;", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<x>", page.Html, StringComparison.Ordinal);
    }

    // 11: Bitbucket's Activity says "commented on <file>" with the file name escaped.
    [Fact]
    public void ABitbucketFileVerbIsEscaped()
    {
        var activity = new PrActivityPage(PrActivity.BitbucketPullRequest, new PrActivityView(), [], CollapsesReplies: false);
        var page = PrTimeline.Page(
            Octo, "created the pull request", Yesterday, null, "Hi", [], Now,
            threads: Threads(ReviewComment(401, path: "d/<f>.js")), activity: activity);

        Assert.Contains(" commented on &lt;f&gt;.js", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("<f>", page.Html, StringComparison.Ordinal);
    }

    // 12: a host's body that carries a slot is only body text: taken out, no such slot is left, and every slot on the
    // page is one of Histq's own ids. GitHub's options with general replies and resolve (GitLab's), so the general
    // thread slots are on the page too.
    [Fact]
    public void ABodyCannotAddASlot()
    {
        const string hostile = "<p data-slot=\"reply-1\">x</p>";
        var comments = new[]
        {
            Comment(101, html: hostile, reactions: [new HostedReaction("+1", 2)]) with { Resolvable = true },
            Comment(102) with { ParentID = 101 },
        };
        var page = GitHubPage(
            comments, html: hostile,
            threads: Threads(ReviewComment(401) with { BodyHTML = hostile }, ReviewComment(402, replyTo: 401)),
            reviews: [new HostedReview { Id = 300, User = Octo, State = "COMMENTED", Body = "", SubmittedAt = Yesterday }],
            options: GitHubOptions with { Replies = true, Resolve = true });

        Assert.Contains(hostile, page.Html, StringComparison.Ordinal);
        var rest = page.Html.Replace(hostile, "", StringComparison.Ordinal);
        Assert.DoesNotContain("reply-1\"", rest, StringComparison.Ordinal);
        var slots = SlotPattern().Matches(rest).Select(match => match.Groups[1].Value).ToList();
        Assert.Contains("reply-401", slots);
        Assert.Contains("greply-101", slots);
        Assert.Contains("gchevron-101", slots);
        Assert.Contains("cmenu-g101", slots);
        Assert.Contains("cmenu-r401", slots);
        Assert.Contains("creact-d", slots);
        Assert.All(slots, slot => Assert.Matches(OwnSlot(), slot));
    }

    // 13: the split between the description and the comments is where the page put it, whatever marker text a
    // description's or a comment's body carries.
    [Fact]
    public void AMarkerInABodyDoesNotMoveTheSplit()
    {
        var description = $"<p>before {PrTimeline.CommentsMarker} after</p>";
        var comment = $"<p>comment {PrTimeline.CommentsMarker} text</p>";
        var page = GitHubPage([Comment(101, html: comment)], html: description);

        var (top, rest) = page.Split!.Value;
        Assert.Contains(description, top.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("comment ", top.Html, StringComparison.Ordinal);
        Assert.Contains(comment, rest.Html, StringComparison.Ordinal);
        Assert.DoesNotContain("before ", rest.Html, StringComparison.Ordinal);
        Assert.Equal(page.Html, top.Html + PrTimeline.CommentsMarker + rest.Html);
    }

    // 14: a comment the host has not answered yet (an optimistic one) gets no menu, reaction or reply slot.
    [Fact]
    public void AnOptimisticCommentGetsNoSlots()
    {
        var id = PrPlaceholderID.Base + 1;
        var page = GitHubPage([Comment(id, reactions: [new HostedReaction("+1", 1)])]);
        var key = id.ToString(System.Globalization.CultureInfo.InvariantCulture);

        Assert.DoesNotContain($"cmenu-g{key}", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain($"cadd-g{key}", page.Html, StringComparison.Ordinal);
        Assert.DoesNotContain($"greply-{key}", page.Html, StringComparison.Ordinal);
        Assert.Contains($"avatar-i{key}", page.Html, StringComparison.Ordinal);
    }

    // 15: a header's reaction chips take the width they draw: one kind of count 3 is 36 + 7 pt.
    [Fact]
    public void HeaderChipsTakeTheirWidth()
    {
        var page = GitHubPage([Comment(101, reactions: [new HostedReaction("+1", 3)])]);

        Assert.Contains(
            "<span class=\"slot-chips\" data-slot=\"creact-g101\" style=\"width: 43px\"></span>", page.Html,
            StringComparison.Ordinal);
    }

    // The stylesheet is Histq's own and has no host value in it: built for the dark colors, without a tag.
    [Fact]
    public void TheStylesheetHasNoMarkup()
    {
        var css = PrTimelineHtml.Stylesheet(PrPageColors.Dark);

        Assert.Contains(".body", css, StringComparison.Ordinal);
        Assert.DoesNotContain("<", css, StringComparison.Ordinal);
    }

    [GeneratedRegex("data-slot=\"([^\"]*)\"")]
    private static partial Regex SlotPattern();

    [GeneratedRegex(@"^(avatar-(d|[cir]\d+)|(chevron|reply|gchevron|greply)-\d+|(cmenu|cedit|creact|cadd|cpen|cshow|csugg)-([gr]\d+|d))$")]
    private static partial Regex OwnSlot();
}
