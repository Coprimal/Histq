// The Conversation's page (a pull request's or an issue's): one HTML body holding the description, then the comments,
// the reviews and the threads of no shown review by date (HostedTimelineOrder), each review with its inline threads
// under it (the path and lines, the commented diff rows, the comments), replies indented under the comment they answer,
// and empty slots (`data-slot`) the app draws native views on (avatars, a chevron in each thread's header, a reply row
// under each thread; the same on general threads where the host replies to and resolves them; each comment's menu,
// editor, reaction and Show slots). A host's Activity (GitLab, Bitbucket, Azure DevOps) and GitHub's history entries
// share the same builder. Pure: the page model builds it off the caller's thread with the rest of the detail.
//
// Ported from PRTimelineView.swift at 76522de (PRTimeline.bodyHTML 15-23, PRTimelineHTML 25-77, PRActivityPage 79-101,
// PRGeneralThread 370-384, the page builder and its helpers 832-1625 and 1825-1907). The stylesheet is in
// PrTimelineHtml.Styles.cs. How the Swift code maps:
// - Bodies go in as the Mac passes them (`bodyHTML`): the host's own HTML when it sent one (GitHub's sanitized
//   `body_html`; the other clients build theirs through MarkdownHtml), else the markdown source as escaped plain text.
//   Every other value a host sent (logins, names, roles, paths, diff lines, reasons, the threads' failure) and every
//   date goes through MarkdownHtml.Escape (per UTF-16 char), always in a text node or a double-quoted attribute.
// - Slot ids are Histq's: a fixed prefix and an integer id (formatted with the invariant culture), `avatar-d` or a
//   `-d` key; never a host string. They are only ever written outside a `.body` (the measuring script skips slots
//   inside one), and the host's HTML is the only thing inside a `.body`.
// - The nested Swift functions are a builder object's methods; a Swift dictionary set to nil (an avatar of a deleted
//   account) removes the key.
// - `split` uses the marker's own position, kept when the page is built, instead of searching the HTML for it: a body
//   that carried the marker text can never move where the page splits.
// - The page's absolute dates take the dateFormat preference the caller passes (the Mac reads it in PRPageDates).
// - No page script and no document here: the app's HostedHtmlView wraps the body with its policy and the stylesheet.
using System.Globalization;
using System.Text;

namespace Histq.Core;

/// <summary>The Conversation's page and what its slots show.</summary>
public sealed partial record PrTimelineHtml
{
    /// <summary>A page with nothing on it (a detail before its first build).</summary>
    public static PrTimelineHtml Empty { get; } = new() { Html = "" };

    /// <summary>The page's body markup (no document, style or script).</summary>
    public required string Html { get; init; }

    /// <summary>The account drawn on each avatar slot, by slot id; a deleted account (ghost) has none.</summary>
    public IReadOnlyDictionary<string, HostedUser> Avatars { get; init; } = new Dictionary<string, HostedUser>();

    /// <summary>The comments and reviews it shows, the description aside.</summary>
    public int Count { get; init; }

    /// <summary>The general threads with a reply row (and a chevron when resolvable), by root comment id.</summary>
    public IReadOnlyDictionary<long, PrGeneralThread> General { get; init; } = new Dictionary<long, PrGeneralThread>();

    /// <summary>The comments with a menu (and an in-place editor), by <see cref="PrCommentTarget.Key"/>.</summary>
    public IReadOnlyDictionary<string, PrCommentTarget> Comments { get; init; } = new Dictionary<string, PrCommentTarget>();

    /// <summary>Every comment's reactions, by <see cref="PrReactionTarget.Key"/> (none where the host has no
    /// reactions). Not in <see cref="Html"/>: a reaction toggled on a comment that keeps its row changes only
    /// these.</summary>
    public IReadOnlyDictionary<string, PrReactionTarget> Reactions { get; init; } =
        new Dictionary<string, PrReactionTarget>();

    /// <summary>The kinds the host lets the viewer add, in its picker's order.</summary>
    public IReadOnlyList<string> ReactionKinds { get; init; } = [];

    /// <summary>The page folds each thread's replies under a summary (<see cref="PrPageLayout.CollapsesReplies"/>):
    /// the collapse rule of its review threads (<see cref="PrTimeline.IsCollapsed(HostedReviewThread,
    /// IReadOnlyDictionary{long, bool}, bool)"/>).</summary>
    public bool CollapsesReplies { get; init; }

    /// <summary>Every thread shows whole, resolved or not (an Activity whose replies do not fold: Bitbucket's), so its
    /// reply row (Reply, Reopen) stays.</summary>
    public bool ThreadsStayOpen { get; init; }

    /// <summary>Each comment's Edit is an icon in its header, out of its menu (<see cref="PrPageLayout.HeaderEdit"/>).</summary>
    public bool HeaderEdit { get; init; }

    /// <summary>With <see cref="HeaderEdit"/>: the <c>cmenu-&lt;key&gt;</c> slot holds a Delete icon, not the menu
    /// (<see cref="PrPageLayout.HeaderDelete"/>).</summary>
    public bool HeaderDelete { get; init; }

    /// <summary>The description has its reaction row (<c>creact-d</c>): the item's own reactions
    /// (<see cref="PrPageLayout.DescriptionReactions"/>).</summary>
    public bool DescriptionReactions { get; init; }

    /// <summary>The entries before any filter (the Activity's "Show everything (N)", <see cref="PrActivity.AllTitle"/>).</summary>
    public int EntryCount { get; init; }

    /// <summary>The comments hidden on the host that show collapsed (<see cref="PrGeneralOptions.HideReasons"/>), by
    /// <see cref="PrCommentTarget.Key"/>: each has a Show toggle in its header (<c>cshow-&lt;key&gt;</c>).</summary>
    public IReadOnlySet<string> HiddenComments { get; init; } = new HashSet<string>();

    /// <summary>The reply rows put their buttons under the box (<see cref="PrGeneralOptions.StackedReplies"/>).</summary>
    public bool StackedReplies { get; init; }

    /// <summary>The reaction chips are in the comments' headers (<see cref="PrGeneralOptions.ReactionsInHeader"/>).</summary>
    public bool ReactionsInHeader { get; init; }

    /// <summary>Where <see cref="PrTimeline.CommentsMarker"/> starts in <see cref="Html"/> on a page split in two;
    /// null otherwise.</summary>
    private int? MarkerAt { get; init; }

    /// <summary>The description's page and the comments' page (<see cref="PrPageLayout.CommentsCard"/>), split at the
    /// page's own <see cref="PrTimeline.CommentsMarker"/>; null for a page without it. Each keeps every map: a page
    /// draws only its own slots.</summary>
    public (PrTimelineHtml Description, PrTimelineHtml Comments)? Split =>
        MarkerAt is { } at
            ? (this with { Html = Html[..at], MarkerAt = null },
                this with { Html = Html[(at + PrTimeline.CommentsMarker.Length)..], MarkerAt = null })
            : null;

    /// <summary>The page built by <see cref="PrTimeline.Page"/>, its marker at <paramref name="markerAt"/>.</summary>
    internal static PrTimelineHtml Built(string html, int? markerAt) => new() { Html = html, MarkerAt = markerAt };
}

/// <summary>What a host's Activity page adds to the timeline (<see cref="PrPageLayout.Activity"/>): its history entries
/// (null when their read failed or was not made), the filter and sort, and whether replies fold under a
/// summary.</summary>
public sealed record PrActivityPage(
    PrActivity Layout, PrActivityView View, IReadOnlyList<HostedTimelineEvent>? Events, bool CollapsesReplies)
{
    /// <summary>Each comment's Edit is an icon in its header (<c>cpen-&lt;key&gt;</c>), and its menu only holds
    /// Delete.</summary>
    public bool HeaderEdit { get; init; }

    /// <summary>With <see cref="HeaderEdit"/>: Delete is an icon too, on the menu's slot (<c>cmenu-&lt;key&gt;</c>).</summary>
    public bool HeaderDelete { get; init; }

    /// <summary>The badges of each comment's header (<see cref="PrPageLayout.RoleBadges"/>): "Author" on the item
    /// author's, and the member role (by user id: "Owner", "Developer") the host gave; null draws none.</summary>
    public IReadOnlyDictionary<long, string>? Roles { get; init; }

    /// <summary>The token's user, whose comments the layout's <see cref="PrActivity.Mine"/> category keeps; null keeps
    /// none.</summary>
    public long? ViewerID { get; init; }
}

/// <summary>A general (non-inline) thread's root on the page, with what its reply row offers.
/// <paramref name="Resolvable"/>: the host resolves general threads and this root may be (its row offers Resolve, its
/// header a chevron). <paramref name="FoldsReplies"/>: the Activity page's rule (true when its replies fold under a
/// summary, false when it has none to fold); null keeps the plain page's rule.</summary>
public sealed record PrGeneralThread(HostedComment Root, bool Resolvable, bool? FoldsReplies = null)
{
    public bool IsResolved => Resolvable && Root.Resolved == true;
}

/// <summary>The Conversation's page builder and its rules.</summary>
public static partial class PrTimeline
{
    /// <summary>Between the description and the comments on a page with a comment filter or a split description
    /// (<see cref="PrTimelineHtml.Split"/>).</summary>
    public const string CommentsMarker = "<!--histq-comments-->";

    /// <summary>How many levels replies indent at most; deeper ones stay at the last level.</summary>
    private const int MaxReplyDepth = 4;

    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

    /// <summary>The host's HTML, or (when an answer has none) the markdown source as escaped plain text; null without
    /// either.</summary>
    public static string? BodyHtml(string? html, string? markdown)
    {
        if (!string.IsNullOrEmpty(html))
            return html;
        if (string.IsNullOrEmpty(markdown))
            return null;
        return $"<p class=\"plain\">{MarkdownHtml.Escape(markdown)}</p>";
    }

    /// <summary>Whether the viewer may edit an item's description: as the host says, else only its author (the viewer
    /// <paramref name="viewerID"/>, null when unknown: no Edit).</summary>
    public static bool MayEditDescription(bool? hostSays, HostedUser? author, long? viewerID) =>
        hostSays ?? (viewerID is not null && author?.Id == viewerID);

    /// <summary>Whether the review thread <paramref name="thread"/> shows collapsed (its header only): a resolved one
    /// is, an unresolved one is not, unless the user chose otherwise (<paramref name="expanded"/>, by root comment id).
    /// <paramref name="collapsesReplies"/> (the Activity page): only a thread with replies folds them, collapsed unless
    /// expanded.</summary>
    public static bool IsCollapsed(
        HostedReviewThread thread, IReadOnlyDictionary<long, bool> expanded, bool collapsesReplies = false)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(expanded);
        var chosen = expanded.TryGetValue(thread.Id, out var value) ? value : (bool?)null;
        if (collapsesReplies)
            return thread.Comments.Count > 1 && !(chosen ?? false);
        return !(chosen ?? thread.State?.IsResolved != true);
    }

    /// <summary>Whether the general thread <paramref name="thread"/> shows collapsed (its header only): only a
    /// resolvable one can be, a resolved one is, unless the user chose otherwise (<paramref name="expanded"/>, by root
    /// comment id). On the Activity page (<see cref="PrGeneralThread.FoldsReplies"/> set) only its replies fold:
    /// collapsed unless expanded, and never one without replies.</summary>
    public static bool IsCollapsed(PrGeneralThread thread, IReadOnlyDictionary<long, bool> expanded)
    {
        ArgumentNullException.ThrowIfNull(thread);
        ArgumentNullException.ThrowIfNull(expanded);
        var chosen = expanded.TryGetValue(thread.Root.Id, out var value) ? value : (bool?)null;
        if (thread.FoldsReplies is { } folds)
            return folds && !(chosen ?? false);
        return thread.Resolvable && !(chosen ?? !thread.IsResolved);
    }

    /// <summary>A thread's status title (<paramref name="titles"/>, by the host's raw <paramref name="status"/>): the
    /// status's own while it agrees with <paramref name="resolved"/>, else the resolved or active one, as an optimistic
    /// resolve or reopen flips <paramref name="resolved"/> before the reload brings the host's status. Null without
    /// titles.</summary>
    public static string? StatusTitle(string? status, bool resolved, IReadOnlyDictionary<string, string> titles)
    {
        ArgumentNullException.ThrowIfNull(titles);
        if (titles.Count == 0)
            return null;
        if (status is not null && titles.TryGetValue(status, out var title) && (status is "active" or "pending") != resolved)
            return title;
        return titles.TryGetValue(resolved ? "fixed" : "active", out var other) ? other : null;
    }

    /// <summary>A day heading as Bitbucket words it, relative to <paramref name="now"/> (local days): "Today",
    /// "Yesterday", the weekday within the last week ("Saturday"), else the full date ("Wednesday, November 19,
    /// 2025").</summary>
    public static string DayName(DateTimeOffset date, DateTimeOffset now)
    {
        var days = (now.ToLocalTime().Date - date.ToLocalTime().Date).Days;
        return days switch
        {
            0 => "Today",
            1 => "Yesterday",
            >= 2 and < 7 => date.ToLocalTime().ToString("dddd", English),
            _ => FullDay(date),
        };
    }

    /// <summary>
    /// The page: the description (<paramref name="author"/> did <paramref name="action"/> on <paramref name="date"/>,
    /// its <paramref name="html"/> or else its <paramref name="markdown"/>), then the comments, reviews and threads of
    /// no shown review oldest first (<see cref="HostedTimelineOrder"/>), each review with its threads, each general
    /// comment with its replies indented under it. A commented review GitHub only made to hold replies to other
    /// reviews' threads, with no text of its own, is hidden as on GitHub. Threads are collapsed per
    /// <see cref="IsCollapsed(HostedReviewThread, IReadOnlyDictionary{long, bool}, bool)"/>. Where
    /// <paramref name="general"/> offers it, each general root and its replies end with a reply row
    /// (<c>greply-&lt;root&gt;</c>), and a resolvable root has a chevron (<c>gchevron-&lt;root&gt;</c>) and collapses
    /// like a thread when resolved (<c>gthread-&lt;root&gt;</c>). Where it offers reactions, every comment (not the
    /// description or a review's body) has an add-reaction button in its header (<c>cadd-&lt;key&gt;</c>), and one with
    /// reactions a row of chips after its body (<c>creact-&lt;key&gt;</c>). An issue's page has no reviews and no
    /// threads. Dates are relative to <paramref name="now"/>, the detail load's, with the absolute date in
    /// <paramref name="dateFormat"/> (the dateFormat preference; null: its 24 h default) as their tooltip. With
    /// <paramref name="descriptionEditable"/> the description has an Edit (<see cref="PrCommentTarget"/> <c>d</c>, from
    /// <paramref name="markdown"/>): GitHub's menu in its header (<c>cmenu-d</c>), GitLab's pencil there
    /// (<c>cpen-d</c>), the card title's own on a description under its card's title (<paramref name="splitsDescription"/>,
    /// no slot), and in each case the editor's slot right after its body (<c>cedit-d</c>). Never throws on a host's
    /// values.
    /// </summary>
    public static PrTimelineHtml Page(
        HostedUser? author, string action, DateTimeOffset? date, string? html, string? markdown,
        IReadOnlyList<HostedComment> comments, DateTimeOffset now, IReadOnlyList<HostedReview>? reviews = null,
        Loadable<PrThreads>? threads = null, IReadOnlyDictionary<long, bool>? expanded = null,
        PrGeneralOptions? general = null, PrActivityPage? activity = null, IReadOnlyDictionary<long, string>? roles = null,
        bool authorOnly = false, bool descriptionReactions = false, IReadOnlyList<HostedTimelineEvent>? events = null,
        PrCommentFilter? commentFilter = null, long? viewerID = null, HostedIssueExtras.PinnedComment? pin = null,
        bool splitsDescription = false, bool descriptionEditable = false, bool excerptsPending = false,
        string? dateFormat = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(comments);
        var builder = new Builder(
            author, general ?? new PrGeneralOptions(), expanded ?? new Dictionary<long, bool>(), activity,
            // The badges' roles: the Activity's (GitLab), else the page's (GitHub's `author_association`); null draws
            // none.
            activity?.Roles ?? roles, authorOnly, descriptionReactions, commentFilter,
            descriptionEditable, excerptsPending, new PrPageDates(now, dateFormat));
        return builder.Page(
            action, date, html, markdown, comments, reviews ?? [], threads ?? Loadable<PrThreads>.Idle, events, viewerID,
            pin, splitsDescription, now);
    }

    /// <summary>"Wednesday, November 19, 2025": a day heading's words, in the page's English, local time.</summary>
    private static string FullDay(DateTimeOffset date) => date.ToLocalTime().ToString("dddd, MMMM d, yyyy", English);

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static string Escape(string text) => MarkdownHtml.Escape(text);

    /// <summary>An account as GitLab's page names it: its name in bold, then its <c>@login</c>
    /// (<paramref name="handle"/>); "ghost" without one.</summary>
    private static string Named(HostedUser? user, bool handle = true)
    {
        if (user is null)
            return "<b>ghost</b>";
        var name = $"<b>{Escape(user.Name ?? user.Login)}</b>";
        return handle ? name + $" <span class=\"handle\">@{Escape(user.Login)}</span>" : name;
    }

    /// <summary><paramref name="entry"/> as the "Comments" card's <paramref name="filter"/> shows it, null when it hides
    /// it: Unresolved keeps the review conversations not resolved (a review with only those of its threads, a thread of
    /// no shown review); Mine keeps what <paramref name="viewerID"/> wrote (a comment or one of its replies, a review, a
    /// thread with one of their comments). Neither keeps history entries; without a viewer, Mine keeps
    /// nothing.</summary>
    private static HostedTimelineOrder.Entry? Filtered(
        HostedTimelineOrder.Entry entry, PrCommentFilter filter, long? viewerID)
    {
        bool Mine(HostedUser? user) => viewerID is not null && user?.Id == viewerID;
        return (filter, entry) switch
        {
            (PrCommentFilter.All, _) => entry,
            (_, HostedTimelineOrder.Entry.Event) => null,
            (PrCommentFilter.Unresolved, HostedTimelineOrder.Entry.Comment) => null,
            // A thread whose state did not load counts as not resolved: Unresolved then shows every thread, as the
            // merge box's Comments column says the resolution is unknown.
            (PrCommentFilter.Unresolved, HostedTimelineOrder.Entry.Review review) =>
                review.Threads.Where(thread => thread.State?.IsResolved != true).ToList() is { Count: > 0 } open
                    ? new HostedTimelineOrder.Entry.Review(review.Value, open)
                    : null,
            (PrCommentFilter.Unresolved, HostedTimelineOrder.Entry.Thread thread) =>
                thread.Value.State?.IsResolved == true ? null : entry,
            (PrCommentFilter.Mine, HostedTimelineOrder.Entry.Comment comment) =>
                Mine(comment.Value.User) || comment.Replies.Any(reply => Mine(reply.Comment.User)) ? entry : null,
            (PrCommentFilter.Mine, HostedTimelineOrder.Entry.Review review) => Mine(review.Value.User) ? entry : null,
            (PrCommentFilter.Mine, HostedTimelineOrder.Entry.Thread thread) =>
                thread.Value.Comments.Any(comment => Mine(comment.User)) ? entry : null,
            _ => null,
        };
    }

    /// <summary>A general comment's reaction row target, when <paramref name="options"/> offer reactions.</summary>
    private static PrReactionTarget? Reactions(HostedComment comment, PrGeneralOptions options) =>
        PrReactionTarget.For(
            HostedCommentKind.General, comment.Id, comment.HostKey, comment.Reactions, comment.User, null, options);

    /// <summary>A general comment's menu and editor target, when <paramref name="options"/> offer Edit, Delete or Quote
    /// reply (into <paramref name="quote"/>) on it.</summary>
    private static PrCommentTarget? Target(HostedComment comment, PrGeneralOptions options, PrQuoteTarget quote) =>
        PrCommentTarget.For(
            HostedCommentKind.General, comment.Id, comment.HostKey, comment.Body, comment.User, comment.ViewerCanEdit,
            comment.ViewerCanDelete, options, quote,
            hide: PrCommentHide.For(
                comment.IsMinimized, comment.ViewerCanMinimize, comment.ViewerCanUnminimize, options));

    /// <summary>The chevron slot, the path with its folders shortened in the middle when it is too long (the file name
    /// stays), "Line N" or "Lines a–b", and the Outdated and Resolved capsules (Resolved green with a check).</summary>
    private static string ThreadHead(HostedReviewThread thread, bool isResolved, bool chevron = true)
    {
        var slash = thread.Path.LastIndexOf('/');
        var folder = slash >= 0 ? thread.Path[..slash] : "";
        var file = slash >= 0 ? thread.Path[slash..] : thread.Path;
        string? lines = (thread.StartLine, thread.Line) switch
        {
            ({ } start, { } end) when start != end =>
                string.Create(CultureInfo.InvariantCulture, $"Lines {start}–{end}"),
            (_, { } end) => string.Create(CultureInfo.InvariantCulture, $"Line {end}"),
            _ => null,
        };
        var slot = chevron ? $"<span class=\"slot-chevron\" data-slot=\"chevron-{Id(thread.Id)}\"></span>" : "";
        return $"<div class=\"thread-head\">{slot}"
            + $"<span class=\"path\" title=\"{Escape(thread.Path)}\">"
            + $"<span class=\"folder\">{Escape(folder)}</span>"
            + $"<span class=\"file\">{Escape(file)}</span></span>"
            + (lines is null ? "" : $"<span class=\"lines\">{lines}</span>")
            + (thread.IsOutdated ? "<span class=\"cap outdated\">Outdated</span>" : "")
            + (isResolved ? "<span class=\"cap resolved\">✓ Resolved</span>" : "") + "</div>";
    }

    /// <summary>The commented diff rows as the Files tab shows them: old and new line numbers, the sign, the text on a
    /// green or red band. While the hunks wait for the Files part (<paramref name="waits"/>: GitLab, Bitbucket Cloud
    /// and Data Center send none, the page cuts them from the files), a thread that awaits its hunk shows four skeleton
    /// rows in their place.</summary>
    private static string ExcerptTable(HostedReviewThread thread, bool waits)
    {
        if (waits && thread.AwaitsHunk)
            return "<div class=\"excerpt-wait\">" + string.Concat(Enumerable.Repeat("<span></span>", 4)) + "</div>";
        var rows = new StringBuilder();
        foreach (var line in Excerpt(thread))
        {
            var (kind, sign) = line.Kind switch
            {
                DiffLineKind.Added => ("add", "+"),
                DiffLineKind.Removed => ("del", "−"),
                _ => ("ctx", ""),
            };
            rows.Append($"<tr class=\"{kind}\"><td class=\"num\">{(line.OldLine is { } old ? Id(old) : "")}</td>")
                .Append($"<td class=\"num\">{(line.NewLine is { } @new ? Id(@new) : "")}</td><td class=\"sign\">{sign}</td>")
                .Append($"<td class=\"code\">{Escape(line.Text)}</td></tr>");
        }

        return rows.Length == 0 ? "" : $"<table class=\"excerpt\">{rows}</table>";
    }

    /// <summary>The rows of <paramref name="thread"/>'s diff hunk, which ends at the commented line: from its first line
    /// for a range (the rows of the other side in between included), else the last 4. The hunk goes through the Files
    /// tab's patch parser (<see cref="HostedPullRequestFile.Diff"/>), as the patch of a file; nothing when it does not
    /// parse.</summary>
    private static IReadOnlyList<DiffLine> Excerpt(HostedReviewThread thread)
    {
        IReadOnlyList<DiffLine>? lines;
        try
        {
            lines = new HostedPullRequestFile(thread.Path, "modified", 0, 0, thread.DiffHunk ?? "").Diff?.Hunks
                .LastOrDefault()?.Lines;
        }
        catch (Exception)
        {
            lines = null;
        }

        if (lines is null)
            return [];
        var left = thread.Side == "LEFT";
        if (thread.StartLine is { } start && start != thread.Line)
        {
            for (var index = 0; index < lines.Count; index++)
            {
                if ((left ? lines[index].OldLine : lines[index].NewLine) == start)
                    return [.. lines.Skip(index)];
            }
        }

        return [.. lines.TakeLast(4)];
    }

    /// <summary>One page's build: the nested functions of the Swift <c>page</c> and the maps they fill.</summary>
    private sealed class Builder(
        HostedUser? author, PrGeneralOptions options, IReadOnlyDictionary<long, bool> expanded, PrActivityPage? activity,
        IReadOnlyDictionary<long, string>? roles, bool authorOnly, bool descriptionReactions,
        PrCommentFilter? commentFilter, bool descriptionEditable, bool excerptsPending, PrPageDates dates)
    {
        /// <summary>The capsule of a comment of the viewer's pending review: only they see it. Plain HTML in the
        /// header, outside <c>.body</c>, no slot of its own.</summary>
        private const string PendingCap = "<span class=\"cap pending\">Pending</span>";

        private readonly Dictionary<string, HostedUser> _avatars = new(StringComparer.Ordinal);
        private readonly Dictionary<long, PrGeneralThread> _general = [];
        private readonly Dictionary<string, PrCommentTarget> _targets = new(StringComparer.Ordinal);
        private readonly Dictionary<string, PrReactionTarget> _reactionTargets = new(StringComparer.Ordinal);
        private readonly HashSet<string> _hiddenKeys = new(StringComparer.Ordinal);
        private readonly bool _folds = activity?.CollapsesReplies ?? false;

        /// <summary>The reply rows' slot: taller where the buttons go under the box.</summary>
        private readonly string _replyClass = options.StackedReplies ? "slot-reply stack" : "slot-reply";

        public PrTimelineHtml Page(
            string action, DateTimeOffset? date, string? html, string? markdown, IReadOnlyList<HostedComment> comments,
            IReadOnlyList<HostedReview> reviews, Loadable<PrThreads> threads, IReadOnlyList<HostedTimelineEvent>? pageEvents,
            long? viewerID, HostedIssueExtras.PinnedComment? pin, bool splitsDescription, DateTimeOffset now)
        {
            // GitHub's "Comments" card (`commentFilter`), Bitbucket's Description and Activity cards
            // (`splitsDescription`): the description's own page, then the rest's.
            var splits = commentFilter is not null || splitsDescription;
            // "· Pinned by <login>" in the pinned comment's header (GitHub's).
            var pinnedTag = pin is null
                ? ""
                : $" <span class=\"pin-tag\">· Pinned by <b>{Escape(pin.PinnedBy?.Login ?? "ghost")}</b></span>";
            IReadOnlySet<long> replyOnly = threads.Value?.ReplyOnlyReviewIDs ?? new HashSet<long>();
            // Only a commented one: an approval or a change request submitted with a reply and no text still shows.
            var shown = reviews.Where(review => review.State != "PENDING"
                && !(review.State == "COMMENTED" && replyOnly.Contains(review.Id)
                    && BodyHtml(review.BodyHTML, review.Body) is null)).ToList();
            // A thread whose review is not shown (pending, or missing from the reviews) goes in the timeline at its
            // first comment's time, in a fixed order, so the same answer always builds the same page. The Activity
            // drops the synthetic review items once the history loaded: its system notes say who approved.
            var entries = HostedTimelineOrder.Entries(
                comments, activity?.Events is null ? shown : [], threads.Value?.All ?? [],
                activity?.Events ?? pageEvents ?? []);
            var entryCount = entries.Count;
            if (commentFilter is { } filter && filter != PrCommentFilter.All)
                entries = [.. entries.Select(entry => Filtered(entry, filter, viewerID)).OfType<HostedTimelineOrder.Entry>()];
            if (activity is not null)
                entries = ActivityEntries(entries, activity);
            // The viewer's pending threads first, under the description (the Comments card's box), after any filter or
            // reversal, as on the host's page; the rest in their order.
            if (options.PendingFirst)
                entries = HostedTimelineOrder.PendingFirst(entries);
            var sorted = entries.Select(entry => EntryHtml(entry, pin, pinnedTag)).ToList();
            var description = Description(action, date, html, markdown, comments, splits, splitsDescription, pin);
            var end = threads.State == LoadableState.Failed
                ? $"<p class=\"empty\">The inline review comments did not load: {Escape(threads.Message ?? "")}</p>"
                : "";
            var list = string.Concat(sorted);
            var daySections = activity?.Layout.DayHeadings == true && sorted.Count > 0;
            if (activity is not null && daySections)
                list = Days(entries, sorted, now);
            if (splits && sorted.Count == 0 && activity is null)
            {
                list = "<p class=\"empty\">"
                    + (commentFilter is null or PrCommentFilter.All ? "No comments yet." : "Nothing to show with this filter.")
                    + "</p>";
            }

            if (activity is not null)
            {
                if (sorted.Count == 0)
                    list = "<p class=\"empty\">Nothing to show with this filter.</p>";
                if (!daySections)
                    list = $"<div class=\"rail\">{list}</div>";
            }
            else if (pageEvents is { Count: > 0 })
            {
                // GitHub's Conversation: comments, reviews and history entries on one rail.
                list = $"<div class=\"rail\">{list}</div>";
            }

            // GitLab's Overview counts every note, the diff threads' too, the viewer's drafts aside.
            var count = comments.Count + (activity?.Events is null ? shown.Count : 0)
                + (activity?.Layout.CountsThreadNotes == true
                    ? (threads.Value?.All ?? []).Sum(thread => thread.Comments.Count(comment => !comment.IsPending))
                    : 0);
            var page = description + (splits ? CommentsMarker : "") + list + end;
            return PrTimelineHtml.Built(page, splits ? description.Length : null) with
            {
                Avatars = _avatars,
                Count = count,
                General = _general,
                Comments = _targets,
                Reactions = _reactionTargets,
                ReactionKinds = options.Reactions,
                CollapsesReplies = _folds,
                ThreadsStayOpen = activity is not null && !_folds,
                HeaderEdit = activity?.HeaderEdit ?? false,
                HeaderDelete = activity?.HeaderDelete ?? false,
                DescriptionReactions = descriptionReactions,
                EntryCount = entryCount,
                HiddenComments = _hiddenKeys,
                StackedReplies = options.StackedReplies,
                ReactionsInHeader = options.ReactionsInHeader,
            };
        }

        /// <summary>The Activity's filter (its <c>mine</c> category: the viewer's own comments and threads; another
        /// category: its comments or its history entries) and order.</summary>
        private static IReadOnlyList<HostedTimelineOrder.Entry> ActivityEntries(
            IReadOnlyList<HostedTimelineOrder.Entry> entries, PrActivityPage activity)
        {
            var filter = activity.View.Filter;
            if (filter != PrActivity.All && filter == activity.Layout.Mine)
            {
                var viewer = activity.ViewerID;
                bool Mine(HostedUser? user) => viewer is not null && user?.Id == viewer;
                entries = [.. entries.Where(entry => entry switch
                {
                    HostedTimelineOrder.Entry.Comment comment =>
                        Mine(comment.Value.User) || comment.Replies.Any(reply => Mine(reply.Comment.User)),
                    HostedTimelineOrder.Entry.Thread thread => thread.Value.Comments.Any(comment => Mine(comment.User)),
                    _ => false,
                })];
            }
            else if (filter != PrActivity.All)
            {
                entries = [.. entries.Where(entry => entry switch
                {
                    HostedTimelineOrder.Entry.Comment or HostedTimelineOrder.Entry.Thread =>
                        activity.Layout.Comments == filter,
                    HostedTimelineOrder.Entry.Event historyEntry =>
                        activity.Layout.Category(historyEntry.Value.Action) == filter,
                    _ => false,
                })];
            }

            if (activity.Layout.NewestFirst ?? activity.View.NewestFirst)
                entries = [.. entries.Reverse()];
            return entries;
        }

        /// <summary>One entry of the timeline: an Activity's item, thread or history entry, else a general comment with
        /// its replies, a review with its threads, a loose thread or a history entry.</summary>
        private string EntryHtml(HostedTimelineOrder.Entry entry, HostedIssueExtras.PinnedComment? pin, string pinnedTag)
        {
            if (activity is not null)
            {
                switch (entry)
                {
                    case HostedTimelineOrder.Entry.Comment comment:
                        return ActivityItem(comment.Value, comment.Replies);
                    case HostedTimelineOrder.Entry.Thread thread:
                        return ActivityThread(thread.Value);
                    case HostedTimelineOrder.Entry.Event historyEntry:
                        return EventHtml(historyEntry.Value);
                }
            }

            switch (entry)
            {
                case HostedTimelineOrder.Entry.Event historyEntry:
                    return EventHtml(historyEntry.Value);
                case HostedTimelineOrder.Entry.Comment { Value: var root, Replies: var list }:
                {
                    PrGeneralThread? generalThread = null;
                    // A root the host has not answered yet gets no reply row or chevron.
                    if ((options.Replies || options.Resolve) && !PrPlaceholderID.IsPlaceholder(root.Id))
                    {
                        generalThread = new PrGeneralThread(root, options.Resolve && root.Resolvable == true);
                        _general[root.Id] = generalThread;
                    }

                    var isPinned = pin?.CommentID == root.Id;
                    PrQuoteTarget quote = options.Replies ? new PrQuoteTarget.General(root.Id) : new PrQuoteTarget.Composer();
                    var replies = Replies(list.Select(reply => (reply.Depth, CommentHtml(
                        $"avatar-i{Id(reply.Comment.Id)}", reply.Comment.User, reply.Comment.CreatedAt,
                        BodyHtml(reply.Comment.BodyHTML, reply.Comment.Body),
                        menu: Keep(Target(reply.Comment, options, quote)),
                        reactions: Reactions(reply.Comment, options)))).ToList());
                    return Item(
                        $"avatar-i{Id(root.Id)}", root.User, "commented", extra: isPinned ? pinnedTag : "",
                        date: root.CreatedAt, body: BodyHtml(root.BodyHTML, root.Body), replies: replies,
                        generalThread: generalThread, menu: Keep(Target(root, options, quote)),
                        reactions: Reactions(root, options), pinned: isPinned,
                        hidden: Hidden(HostedCommentKind.General, root.Id, root.IsMinimized, root.MinimizedReason));
                }

                case HostedTimelineOrder.Entry.Review { Value: var review, Threads: var reviewThreads }:
                {
                    var (verb, badge) = review.State switch
                    {
                        "APPROVED" => ("approved these changes", "approved"),
                        "CHANGES_REQUESTED" => ("requested changes", "changes"),
                        "DISMISSED" => ("reviewed (dismissed)", (string?)null),
                        _ => ("reviewed", null),
                    };
                    return Item(
                        $"avatar-r{Id(review.Id)}", review.User, verb, badge: badge, date: review.SubmittedAt,
                        body: BodyHtml(review.BodyHTML, review.Body), threads: reviewThreads);
                }

                case HostedTimelineOrder.Entry.Thread loose:
                    return $"<div class=\"threads loose\">{Thread(loose.Value)}</div>";
                default:
                    return "";
            }
        }

        /// <summary>The description's card: its header and text (or "No description provided."), bare under its
        /// card's own title (Bitbucket's), without a gap alone in its card, with the item's reaction row and GitHub's
        /// pinned comment at its end.</summary>
        private string Description(
            string action, DateTimeOffset? date, string? html, string? markdown, IReadOnlyList<HostedComment> comments,
            bool splits, bool splitsDescription, HostedIssueExtras.PinnedComment? pin)
        {
            // The description's Edit, kept for the overlays (its menu or pencil, its editor).
            var descriptionTarget = descriptionEditable ? Keep(PrCommentTarget.Description(markdown, author)) : null;
            var description = Item(
                "avatar-d", author, action, date: date, body: BodyHtml(html, markdown),
                emptyText: "No description provided.", menu: descriptionTarget);
            const string itemStart = "<section class=\"item\"";
            if (splitsDescription && commentFilter is null)
            {
                // Under its card's own title (Bitbucket's "Description"): the text alone, no header or frame; its Edit
                // is the card title's, its editor right after the text.
                var text = BodyHtml(html, markdown) is { } body
                    ? $"<div class=\"body\">{body}</div>"
                    : "<div class=\"body empty\">No description provided.</div>";
                description = $"<section class=\"item desc bare\">{text}{EditSlot(descriptionTarget)}</section>";
            }
            else if (splits && description.StartsWith(itemStart, StringComparison.Ordinal))
            {
                // Alone in its card: no gap under it.
                description = "<section class=\"item desc\"" + description[itemStart.Length..];
            }

            if (descriptionReactions && !(options.ReactionsInHeader && commentFilter is not null))
            {
                // The item's own reactions under the description, always a row (picker and chips), so adding the first
                // or removing the last never changes the page's HTML; its views read the detail's reactions.
                description = BeforeLastSectionEnd(
                    description, "<div class=\"slot-react\" data-slot=\"creact-d\"></div>");
            }

            if (pin is not null && comments.FirstOrDefault(comment => comment.Id == pin.CommentID) is { } pinned)
            {
                // The pinned comment again at the end of the description's card, on its own background (GitHub's):
                // "Pinned by X", its author and time, its text.
                var by = Escape(pin.PinnedBy?.Login ?? "ghost");
                var pinnedAuthor = $"<b>{Escape(pinned.User?.Login ?? "ghost")}</b>";
                var body = BodyHtml(pinned.BodyHTML, pinned.Body) is { } text ? $"<div class=\"body\">{text}</div>" : "";
                var block = $"<div class=\"pinned\"><div class=\"pin-by\">\U0001F4CC Pinned by <b>{by}</b></div>"
                    + $"<div class=\"pin-head\">{pinnedAuthor} {When(pinned.CreatedAt)}</div>{body}</div>";
                description = BeforeLastSectionEnd(description, block);
            }

            return description;
        }

        /// <summary>Bitbucket's days: each day's heading ("Today", "Yesterday", "Saturday", else "Wednesday, November
        /// 19, 2025") above its own rail, in the Activity's order.</summary>
        private static string Days(
            IReadOnlyList<HostedTimelineOrder.Entry> entries, IReadOnlyList<string> sorted, DateTimeOffset now)
        {
            var days = new List<(string? Name, DateTimeOffset? Date, List<string> Items)>();
            for (var index = 0; index < entries.Count && index < sorted.Count; index++)
            {
                DateTimeOffset? date = entries[index] switch
                {
                    HostedTimelineOrder.Entry.Comment comment => comment.Value.CreatedAt,
                    HostedTimelineOrder.Entry.Thread thread => thread.Value.Comments.FirstOrDefault()?.CreatedAt,
                    HostedTimelineOrder.Entry.Event historyEntry => historyEntry.Value.CreatedAt,
                    HostedTimelineOrder.Entry.Review review => review.Value.SubmittedAt,
                    _ => null,
                };
                var name = date is { } day ? FullDay(day) : null;
                if (days.Count == 0 || (name is not null && name != days[^1].Name))
                    days.Add((name, date, [sorted[index]]));
                else
                    days[^1].Items.Add(sorted[index]);
            }

            return string.Concat(days.Select(day =>
            {
                var heading = day.Name is { } full && day.Date is { } date
                    ? $"<div class=\"day\" title=\"{Escape(full)}\">{Escape(DayName(date, now))}</div>"
                    : "";
                return heading + $"<div class=\"rail\">{string.Concat(day.Items)}</div>";
            }));
        }

        /// <summary><paramref name="html"/> with <paramref name="insert"/> before its last <c>&lt;/section&gt;</c> (the
        /// description item's own end: its body comes before it).</summary>
        private static string BeforeLastSectionEnd(string html, string insert)
        {
            var at = html.LastIndexOf("</section>", StringComparison.Ordinal);
            return at < 0 ? html : html.Insert(at, insert);
        }

        /// <summary>A comment hidden on the host, where the options show it collapsed (their hide reasons): its key
        /// (<c>g&lt;id&gt;</c>, <c>r&lt;id&gt;</c>, kept for its Show toggle <c>cshow-&lt;key&gt;</c>) and its header
        /// line; null otherwise.</summary>
        private (string Key, string Note)? Hidden(HostedCommentKind kind, long id, bool isMinimized, string? reason)
        {
            if (!isMinimized || options.HideReasons.Count == 0 || PrPlaceholderID.IsPlaceholder(id))
                return null;
            var key = (kind == HostedCommentKind.General ? "g" : "r") + Id(id);
            _hiddenKeys.Add(key);
            var sentence = Escape(PrHiddenReason.Sentence(reason));
            return (key, $"<span class=\"hidden-as\" title=\"{sentence}\">{sentence}</span>");
        }

        /// <summary>The comment's menu and editor target, kept for the overlays.</summary>
        private PrCommentTarget? Keep(PrCommentTarget? target)
        {
            if (target is not null)
                _targets[target.Key] = target;
            return target;
        }

        /// <summary>The comment's reaction row's slot, after its body and editor: only when it has reactions (and not
        /// in the header, nor one kind whose count is on the header's like button).</summary>
        private string ReactionSlot(PrReactionTarget? target)
        {
            if (target is null || !target.HasRow || options.Reactions.Count == 1 || options.ReactionsInHeader)
                return "";
            return $"<div class=\"slot-react\" data-slot=\"creact-{target.Key}\"></div>";
        }

        /// <summary>The suggestion buttons' slot under the body, for a comment with a suggestion the host can apply; its
        /// target then keeps Apply suggestion out of the menu.</summary>
        private string SuggestionSlot(PrCommentTarget? target)
        {
            if (!options.SuggestionButtons || target?.Suggestion is not PrCommentSuggestion.Apply)
                return "";
            if (_targets.TryGetValue(target.Key, out var kept))
                _targets[target.Key] = kept with { SuggestionButtons = true };
            return $"<div class=\"slot-sugg\" data-slot=\"csugg-{target.Key}\"></div>";
        }

        /// <summary>The in-place editor's slot, right after the comment's body (the stylesheet hides that body while the
        /// slot is open): hidden, and so not measured, until the patch opens it.</summary>
        private static string EditSlot(PrCommentTarget? target) =>
            target is { CanEdit: true } or { CanDelete: true }
                ? $"<div class=\"slot-edit\" data-slot=\"cedit-{target.Key}\"></div>"
                : "";

        /// <summary>A date: relative, the absolute one as its tooltip.</summary>
        private string When(DateTimeOffset? date) =>
            date is { } value
                ? $"<span class=\"date\" title=\"{Escape(dates.Absolute(value))}\">{Escape(dates.Relative(value))}</span>"
                : "";

        /// <summary>
        /// A header's content: the avatar slot, the login, what they did (none for a thread's comment), <paramref
        /// name="extra"/> (a capsule), when, the add-reaction button's slot when <paramref name="reactions"/> (kept for
        /// the overlays), and the menu's slot when <paramref name="menu"/>. <paramref name="named"/>: the account's
        /// name then its <c>@login</c> (GitLab's), instead of the login alone. <paramref name="hidden"/>: a comment
        /// hidden on the host, its line after the date and its Show toggle's slot first in the buttons (outside
        /// <c>.body</c>).
        /// </summary>
        private string Head(
            string slot, HostedUser? user, string? action, string? badge = null, string extra = "",
            DateTimeOffset? date = null, PrCommentTarget? menu = null, PrReactionTarget? reactions = null,
            bool named = false, (string Key, string Note)? hidden = null)
        {
            if (user is null)
                _avatars.Remove(slot);
            else
                _avatars[slot] = user;
            var what = action is null
                ? ""
                : " " + (badge is null ? Escape(action) : $"<span class=\"badge {badge}\">{Escape(action)}</span>");
            var whenHtml = When(date) + (hidden?.Note ?? "");
            var show = hidden is { } shown ? $"<span class=\"slot-show\" data-slot=\"cshow-{shown.Key}\"></span>" : "";
            // A menu that would hold Edit alone is its pencil instead (`editAloneAsIcon`, GitHub's description); an Edit
            // icon in the header (`headerEdit`, GitLab's; the description's too) leaves the menu only for Delete.
            var editAlone = options.EditAloneAsIcon && menu is { CanEdit: true, CanDelete: false, Quote: null }
                && !menu.CopyMarkdown && menu.Suggestion is null && menu.Hide is null;
            var pen = ((named || menu?.IsDescription == true) && activity?.HeaderEdit == true) || editAlone
                ? menu is { CanEdit: true } ? menu : null
                : null;
            var menuTarget = pen is null
                ? menu
                : menu is not null && (menu.CanDelete || menu.Quote is not null || menu.CopyMarkdown
                    || menu.Suggestion is not null || menu.Hide is not null) ? menu : null;
            // Azure DevOps's icons (`headerDelete`): Quote reply and Delete side by side on the menu's slot, wider.
            var pair = activity?.HeaderDelete == true && menuTarget is { CanDelete: true, Quote: not null };
            var menuHtml = menuTarget is null
                ? ""
                : $"<span class=\"slot-menu{(pair ? " pair" : "")}\" data-slot=\"cmenu-{menuTarget.Key}\"></span>";
            var penHtml = pen is null ? "" : $"<span class=\"slot-menu\" data-slot=\"cpen-{pen.Key}\"></span>";
            if (reactions is not null)
                _reactionTargets[reactions.Key] = reactions;
            // One kind: the slot holds a like button with its count (`like`, wider).
            var addClass = options.Reactions.Count == 1 ? "slot-add like" : "slot-add";
            var add = reactions is null ? "" : $"<span class=\"{addClass}\" data-slot=\"cadd-{reactions.Key}\"></span>";
            // The chips before the add button (`reactionsInHeader`), as wide as they draw.
            var chips = reactions is not null && options.ReactionsInHeader && options.Reactions.Count != 1 && reactions.HasRow
                ? $"<span class=\"slot-chips\" data-slot=\"creact-{reactions.Key}\" "
                    + $"style=\"width: {Id(PrReactionTarget.ChipsWidth(reactions.Reactions))}px\"></span>"
                : "";
            var who = named ? Named(user, activity?.Layout.Handles ?? true) : $"<b>{Escape(user?.Login ?? "ghost")}</b>";
            var nearWhen = whenHtml.Replace("class=\"date\"", "class=\"date near\"", StringComparison.Ordinal);
            if (commentFilter is not null && slot == "avatar-d")
            {
                // The description's own card (`commentsCard`): "Created by <login> <time>", no avatar, its menu (Edit)
                // at the end, and its own reactions in its header (`reactionsInHeader`): a slot filling the room up to
                // the buttons (the item's reactions are not in the page, so it has no width of its own).
                var created = $"<span>Created by</span> {who}" + nearWhen;
                var tools = penHtml + menuHtml;
                var itemChips = descriptionReactions && options.ReactionsInHeader
                    ? "<span class=\"slot-chips fill\" data-slot=\"creact-d\"></span>"
                    : "";
                return tools.Length == 0 && itemChips.Length == 0
                    ? created
                    : created + itemChips + $"<span class=\"tools\">{tools}</span>";
            }

            var avatar = $"<span class=\"slot-avatar\" data-slot=\"{slot}\"></span>";
            if (!named && activity is null && roles is not null)
            {
                // GitHub's header (a page without an Activity): the date by the words, the badges and buttons at the
                // end (`date near`).
                var near = avatar + who + what + extra + nearWhen;
                var tools = Badges(user) + show + chips + add + penHtml + menuHtml;
                return tools.Length == 0 ? near : near + $"<span class=\"tools\">{tools}</span>";
            }

            var start = avatar + who + what + extra + whenHtml;
            if (!named || (activity?.HeaderEdit != true && roles is null))
                return start + show + chips + add + penHtml + menuHtml;
            // GitLab's right-hand group: the badges, then the reaction, Edit and menu buttons.
            var group = Badges(user) + show + chips + add + penHtml + menuHtml;
            return group.Length == 0 ? start : start + $"<span class=\"tools\">{group}</span>";
        }

        /// <summary>A comment header's badges (the roles): "Author" when <paramref name="user"/> wrote the item, then
        /// their role (not with "Author" where <c>authorOnly</c>, GitHub's).</summary>
        private string Badges(HostedUser? user)
        {
            if (roles is null || user is null)
                return "";
            var html = "";
            var isAuthor = author is not null && author.Id == user.Id;
            if (isAuthor)
                html += "<span class=\"role\">Author</span>";
            if (!(isAuthor && authorOnly) && roles.TryGetValue(user.Id, out var role))
                html += $"<span class=\"role\">{Escape(role)}</span>";
            return html;
        }

        /// <summary>Whether a review thread has its reply row (and so a Quote reply target): every thread the host
        /// answered, and a thread of the pending review whose thread state the host gives, where a reply goes into the
        /// pending review; never one the host has not answered yet.</summary>
        private bool Repliable(HostedReviewThread thread)
        {
            if (!PrPlaceholderID.IsPlaceholder(thread.Id))
                return true;
            return options.PendingReplies && PrPlaceholderID.IsPending(thread.Id) && thread.State is { Id.Length: > 0 };
        }

        /// <summary>The capsule of a review comment whose suggested changes were applied: plain HTML in the header,
        /// outside <c>.body</c>, no slot.</summary>
        private string AppliedCap(HostedReviewComment comment) =>
            PrCommentSuggestion.IsApplied(comment, options) ? "<span class=\"cap resolved\">Applied</span>" : "";

        /// <summary>A review comment's menu and editor target, quoted into <paramref name="quote"/>, with its suggested
        /// change's item.</summary>
        private PrCommentTarget? ReviewTarget(HostedReviewComment comment, PrQuoteTarget? quote) =>
            Keep(PrCommentTarget.For(
                HostedCommentKind.Review, comment.Id, comment.HostKey, comment.Body, comment.User, comment.ViewerCanEdit,
                comment.ViewerCanDelete, options, quote, PrCommentSuggestion.For(comment, options),
                PrCommentHide.For(comment.IsMinimized, comment.ViewerCanMinimize, comment.ViewerCanUnminimize, options)));

        private PrReactionTarget? ReviewReactions(HostedReviewComment comment) =>
            PrReactionTarget.For(
                HostedCommentKind.Review, comment.Id, comment.HostKey, comment.Reactions, comment.User,
                comment.ViewerCanReact, options);

        /// <summary>A comment in a thread or a reply: its header (avatar slot, login, the Pending capsule of a pending
        /// review's comment, date, the add-reaction and menu slots), its body, the editor's slot and the reaction
        /// row's. One hidden on the host shows its header alone until its Show toggle opens (<c>minimized</c>).</summary>
        private string CommentHtml(
            string slot, HostedUser? user, DateTimeOffset? date, string? body, PrCommentTarget? menu = null,
            PrReactionTarget? reactions = null, bool pending = false, string extra = "",
            (string Key, string Note)? hidden = null)
        {
            var bodyHtml = body is null ? "" : $"<div class=\"body\">{body}</div>";
            var header = Head(
                slot, user, null, extra: (pending ? PendingCap : "") + extra, date: date, menu: menu,
                reactions: reactions, named: activity is not null, hidden: hidden);
            var minimized = hidden is null ? "" : " minimized";
            return $"<div class=\"comment{minimized}\"><div class=\"comment-head\">{header}</div>{bodyHtml}"
                + EditSlot(menu) + SuggestionSlot(menu) + ReactionSlot(reactions) + "</div>";
        }

        /// <summary>Replies (their depth and HTML, each after the one it answers) in nested <c>replies</c> boxes, one
        /// per level up to <see cref="MaxReplyDepth"/>, each drawing its thread line. Never inside a
        /// <c>.body</c>.</summary>
        private static string Replies(IReadOnlyList<(int Depth, string Html)> list)
        {
            var html = new StringBuilder();
            var open = 0;
            foreach (var reply in list)
            {
                var level = Math.Min(Math.Max(reply.Depth, 1), MaxReplyDepth);
                for (; open < level; open++)
                    html.Append("<div class=\"replies\">");
                for (; open > level; open--)
                    html.Append("</div>");
                html.Append(reply.Html);
            }

            for (; open > 0; open--)
                html.Append("</div>");
            return html.ToString();
        }

        /// <summary>A thread: its header (chevron slot, path, lines, state), then, unless collapsed, the commented diff
        /// rows, the first comment, the replies indented under it and the reply slot. Its id and <c>collapsed</c> class
        /// let the app expand it without a reload.</summary>
        private string Thread(HostedReviewThread thread)
        {
            var collapsed = IsCollapsed(thread, expanded);
            var repliable = Repliable(thread);
            PrQuoteTarget? quote = repliable ? new PrQuoteTarget.Thread(thread.Id) : null;
            var comments = thread.Comments.Select(comment => CommentHtml(
                $"avatar-c{Id(comment.Id)}", comment.User, comment.CreatedAt, BodyHtml(comment.BodyHTML, comment.Body),
                menu: ReviewTarget(comment, quote), reactions: ReviewReactions(comment), pending: comment.IsPending,
                extra: AppliedCap(comment),
                hidden: Hidden(HostedCommentKind.Review, comment.Id, comment.IsMinimized, comment.MinimizedReason)))
                .ToList();
            // A thread the host has not answered yet has no reply row.
            var reply = repliable ? $"<div class=\"{_replyClass}\" data-slot=\"reply-{Id(thread.Id)}\"></div>" : "";
            return $"<div class=\"thread{(collapsed ? " collapsed" : "")}\" id=\"thread-{Id(thread.Id)}\">"
                + ThreadHead(thread, thread.State?.IsResolved == true) + ExcerptTable(thread, excerptsPending)
                + (comments.FirstOrDefault() ?? "") + Replies([.. comments.Skip(1).Select(html => (1, html))]) + reply
                + "</div>";
        }

        /// <summary>A timeline item: <paramref name="generalThread"/>, a general thread's root, which gets its reply row,
        /// and when resolvable its chevron, its Resolved capsule and an id the patch collapses it by;
        /// <paramref name="menu"/>: a general comment's menu and editor target; <paramref name="reactions"/>: its
        /// add-reaction button's and reaction row's.</summary>
        private string Item(
            string slot, HostedUser? user, string action, string? badge = null, string extra = "",
            DateTimeOffset? date = null, string? body = null, string? emptyText = null,
            IReadOnlyList<HostedReviewThread>? threads = null, string replies = "", PrGeneralThread? generalThread = null,
            PrCommentTarget? menu = null, PrReactionTarget? reactions = null, bool pinned = false,
            (string Key, string Note)? hidden = null)
        {
            string content;
            if (!string.IsNullOrWhiteSpace(body))
                content = $"<div class=\"body\">{body}</div>";
            else if (emptyText is not null)
                content = $"<div class=\"body empty\">{Escape(emptyText)}</div>";
            else
                content = "";
            var list = threads is null || threads.Count == 0
                ? ""
                : $"<div class=\"threads\">{string.Concat(threads.Select(Thread).ToList())}</div>";
            var edit = EditSlot(menu) + SuggestionSlot(menu) + ReactionSlot(reactions);
            if (generalThread is null)
            {
                // A comment hidden on the host: its header alone until its Show toggle opens (`minimized`), its line
                // in place of what they did.
                var header = Head(
                    slot, user, hidden is null ? action : null, badge, extra, date, menu, reactions, hidden: hidden);
                var classes = (pinned ? " pinned-item" : "") + (hidden is null ? "" : " minimized");
                return $"<section class=\"item{classes}\"><div class=\"head\">{header}</div>{content}{edit}{replies}{list}</section>";
            }

            var id = Id(generalThread.Root.Id);
            var chevron = generalThread.Resolvable ? $"<span class=\"slot-chevron\" data-slot=\"gchevron-{id}\"></span>" : "";
            var cap = generalThread.IsResolved ? "<span class=\"cap resolved\">✓ Resolved</span>" : "";
            var threadHeader = Head(slot, user, action, badge, cap, date, menu, reactions);
            var collapsed = IsCollapsed(generalThread, options.Expanded) ? " collapsed" : "";
            return $"<section class=\"item{collapsed}\" id=\"gthread-{id}\">"
                + $"<div class=\"head\">{chevron}{threadHeader}</div>{content}{edit}{replies}{list}"
                + $"<div class=\"{_replyClass}\" data-slot=\"greply-{id}\"></div></section>";
        }

        /// <summary>A thread's status capsule as the Activity names it (green once resolved); null without
        /// titles.</summary>
        private string? StatusCap(string? status, bool resolved) =>
            StatusTitle(status, resolved, activity?.Layout.StatusTitles ?? new Dictionary<string, string>()) is { } title
                ? $"<span class=\"cap{(resolved ? " resolved" : "")}\">{Escape(title)}</span>"
                : null;

        /// <summary>The Activity's "Resolved &lt;time&gt; by X" line under a resolved thread's header.</summary>
        private string ResolvedLine(HostedUser? user, DateTimeOffset? date)
        {
            var by = user is null ? "" : " by " + Named(user, handle: false);
            return $"<div class=\"resolved-line\">Resolved {When(date)}{by}</div>";
        }

        /// <summary>The Activity's fold of a thread's replies (<paramref name="id"/>, the element the patch collapses): a
        /// summary row with the chevron's slot, "N replies", the last replier's avatar, "Last reply by X &lt;time&gt;"
        /// while collapsed and "Collapse replies" while open, then the replies and the reply row. The summary's avatar
        /// shares the last reply's slot id: the stylesheet shows exactly one of the two at a time.</summary>
        private string Fold(
            string id, string chevron, bool collapsed,
            IReadOnlyList<(HostedUser? User, long Id, DateTimeOffset? Date, string Html)> list, string slotPrefix,
            string reply)
        {
            // The latest reply; of equal dates, the last one.
            var lastIndex = -1;
            for (var index = 0; index < list.Count; index++)
            {
                if (lastIndex < 0
                    || (list[index].Date ?? DateTimeOffset.MinValue) >= (list[lastIndex].Date ?? DateTimeOffset.MinValue))
                {
                    lastIndex = index;
                }
            }

            var count = list.Count == 1 ? "1 reply" : $"{Id(list.Count)} replies";
            var avatar = "";
            var lastBy = "";
            if (lastIndex >= 0)
            {
                var last = list[lastIndex];
                var lastSlot = slotPrefix + Id(last.Id);
                if (last.User is null)
                    _avatars.Remove(lastSlot);
                else
                    _avatars[lastSlot] = last.User;
                avatar = $"<span class=\"slot-avatar\" data-slot=\"{lastSlot}\"></span>";
                lastBy = $"Last reply by {Named(last.User, handle: false)} {When(last.Date)}";
            }

            return $"<div class=\"fold{(collapsed ? " collapsed" : "")}\" id=\"{id}\"><div class=\"summary\">"
                + $"<span class=\"slot-chevron\" data-slot=\"{chevron}\"></span>"
                + $"<span class=\"folded\">{avatar}<span class=\"count\">{count}</span> {lastBy}</span>"
                + "<span class=\"open\">Collapse replies</span></div>"
                + $"<div class=\"replies\">{string.Concat(list.Select(row => row.Html))}</div>{reply}</div>";
        }

        /// <summary>A general thread or comment on the Activity: "&lt;name&gt; @login started a thread / commented
        /// &lt;time&gt;", the resolved line, the body, and its replies folded under a summary (none: the reply row
        /// alone).</summary>
        private string ActivityItem(HostedComment root, IReadOnlyList<HostedTimelineOrder.Reply> list)
        {
            PrGeneralThread? generalThread = null;
            if ((options.Replies || options.Resolve) && !PrPlaceholderID.IsPlaceholder(root.Id))
            {
                generalThread = new PrGeneralThread(
                    root, options.Resolve && root.Resolvable == true, _folds && list.Count > 0);
                _general[root.Id] = generalThread;
            }

            PrQuoteTarget quote = options.Replies ? new PrQuoteTarget.General(root.Id) : new PrQuoteTarget.Composer();
            var menu = Keep(Target(root, options, quote));
            var reactions = Reactions(root, options);
            var started = root.Resolvable == true && activity?.Layout.FileVerb is null;
            var status = root.Resolvable == true ? StatusCap(root.ThreadStatus, root.Resolved == true) : null;
            var header = Head(
                $"avatar-i{Id(root.Id)}", root.User, started ? "started a thread" : "commented", extra: status ?? "",
                date: root.CreatedAt, menu: menu, reactions: reactions, named: true);
            var resolved = generalThread?.IsResolved == true && status is null
                ? ResolvedLine(root.ResolvedBy, root.ResolvedAt)
                : "";
            var body = BodyHtml(root.BodyHTML, root.Body) is { } text ? $"<div class=\"body\">{text}</div>" : "";
            var replyRow = generalThread is null
                ? ""
                : $"<div class=\"{_replyClass}\" data-slot=\"greply-{Id(generalThread.Root.Id)}\"></div>";
            var rows = list.Select(reply => (reply.Comment.User, reply.Comment.Id, Date: reply.Comment.CreatedAt, Html: CommentHtml(
                $"avatar-i{Id(reply.Comment.Id)}", reply.Comment.User, reply.Comment.CreatedAt,
                BodyHtml(reply.Comment.BodyHTML, reply.Comment.Body), menu: Keep(Target(reply.Comment, options, quote)),
                reactions: Reactions(reply.Comment, options)))).ToList();
            string tail;
            if (rows.Count == 0 || !_folds)
            {
                tail = (rows.Count == 0 ? "" : $"<div class=\"replies\">{string.Concat(rows.Select(row => row.Html))}</div>")
                    + replyRow;
            }
            else
            {
                var collapsed = generalThread is null || IsCollapsed(generalThread, options.Expanded);
                tail = Fold(
                    $"gthread-{Id(root.Id)}", $"gchevron-{Id(root.Id)}", collapsed, rows, "avatar-i", replyRow);
            }

            return $"<section class=\"item gl\"><div class=\"head\">{header}</div>{resolved}{body}"
                + EditSlot(menu) + SuggestionSlot(menu) + ReactionSlot(reactions) + tail + "</section>";
        }

        /// <summary>A diff thread on the Activity: "&lt;name&gt; @login started a thread on the diff &lt;time&gt;" (the
        /// root comment's header), the resolved line, the file and lines with the commented rows, the root's body, and
        /// its replies folded under a summary (none: the reply row alone).</summary>
        private string ActivityThread(HostedReviewThread thread)
        {
            if (thread.Comments.FirstOrDefault() is not { } root)
                return "";
            var repliable = Repliable(thread);
            PrQuoteTarget? quote = repliable ? new PrQuoteTarget.Thread(thread.Id) : null;
            var menu = ReviewTarget(root, quote);
            var reactions = ReviewReactions(root);
            var file = thread.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? thread.Path;
            var verb = activity?.Layout.FileVerb is { } fileVerb ? $"{fileVerb} {file}" : "started a thread on the diff";
            var status = thread.State is { } state ? StatusCap(state.Status, state.IsResolved) : null;
            var header = Head(
                $"avatar-c{Id(root.Id)}", root.User, verb,
                extra: (status ?? "") + (root.IsPending ? PendingCap : "") + AppliedCap(root), date: root.CreatedAt,
                menu: menu, reactions: reactions, named: true);
            var resolved = thread.State?.IsResolved == true && status is null
                ? ResolvedLine(root.ResolvedBy, root.ResolvedAt)
                : "";
            var body = BodyHtml(root.BodyHTML, root.Body) is { } text ? $"<div class=\"body\">{text}</div>" : "";
            var snippet = "<div class=\"snippet\"><div class=\"thread\">"
                + ThreadHead(thread, isResolved: false, chevron: false) + ExcerptTable(thread, excerptsPending)
                + "</div></div>";
            // A thread the host has not answered yet has no reply row.
            var replyRow = repliable ? $"<div class=\"{_replyClass}\" data-slot=\"reply-{Id(thread.Id)}\"></div>" : "";
            var rows = thread.Comments.Skip(1).Select(comment => (comment.User, comment.Id, Date: comment.CreatedAt, Html: CommentHtml(
                $"avatar-c{Id(comment.Id)}", comment.User, comment.CreatedAt, BodyHtml(comment.BodyHTML, comment.Body),
                menu: ReviewTarget(comment, quote), reactions: ReviewReactions(comment), pending: comment.IsPending,
                extra: AppliedCap(comment)))).ToList();
            var tail = rows.Count == 0 ? replyRow
                : !_folds ? $"<div class=\"replies\">{string.Concat(rows.Select(row => row.Html))}</div>" + replyRow
                : Fold(
                    $"thread-{Id(thread.Id)}", $"chevron-{Id(thread.Id)}",
                    IsCollapsed(thread, expanded, collapsesReplies: true), rows, "avatar-c", replyRow);
            return $"<section class=\"item gl\"><div class=\"head\">{header}</div>{resolved}{snippet}{body}"
                + EditSlot(menu) + SuggestionSlot(menu) + ReactionSlot(reactions) + tail + "</section>";
        }

        /// <summary>A history entry: one line on the rail, its dot, the actor's name, the wording (the entry's
        /// <c>TextHTML</c>, built in the client: a note through MarkdownHtml, Histq's words escaped; never raw) and
        /// when; no slot, menu or reaction.</summary>
        private string EventHtml(HostedTimelineEvent historyEntry)
        {
            var text = historyEntry.TextHTML ?? $"<p>{Escape(historyEntry.Text)}</p>";
            var actor = historyEntry.Actor is { } user ? Named(user, handle: false) + " " : "";
            var detail = historyEntry.DetailHTML is { } detailHtml ? $"<div class=\"detail\">{detailHtml}</div>" : "";
            return $"<div class=\"event\"><span class=\"dot\"></span><div class=\"line\">{actor}"
                + $"<div class=\"body\">{text}</div> {When(historyEntry.CreatedAt)}</div>{detail}</div>";
        }
    }
}
