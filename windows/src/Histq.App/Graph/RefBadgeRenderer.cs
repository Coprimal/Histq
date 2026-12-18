using System.Globalization;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Windows.UI;

namespace Histq.App.Graph;

/// <summary>The kind of a <see cref="RefBadge"/>.</summary>
internal enum RefBadgeKind
{
    /// <summary>A local branch (laptop icon, with the cloud when its upstream is at the same commit) or a remote
    /// branch not merged into a local badge (cloud icon).</summary>
    Branch,
    Tag,

    /// <summary>A detached HEAD.</summary>
    Head,

    /// <summary>Another worktree's WIP row: the worktree's folder name.</summary>
    Worktree,
}

/// <summary>
/// One label in the Branch / Tag column (RefBadge in App/Graph/GraphCells.swift at 6fa6d40). A branch with an open pull
/// request carries its "#N" chip (GraphCells.swift at 76522de): <see cref="PullRequest"/>, set by
/// <see cref="WithPullRequests"/> from the store's chip map (<see cref="HostingStore.BranchPullRequests"/>) by
/// <see cref="PullKey"/>. The faded badge of a selected commit's branch and the remote owners' logos are not ported
/// yet.
/// </summary>
/// <param name="Name">The full ref name (<c>origin/feature</c>), as git has it (raw).</param>
/// <param name="Label">The name drawn and read by UI Automation, sanitized: a remote branch without its remote when the
/// repo has one remote.</param>
/// <param name="IsOtherWorktree">A local branch checked out in another worktree: the worktree icon in front.</param>
/// <param name="IsLinkedWorktree">A local branch checked out in a linked worktree: the folder in place of the laptop.</param>
/// <param name="PullKey">The remote branch whose open pull request this badge shows (raw): a local branch's upstream
/// (wherever it points), a remote branch's own name; null for the others.</param>
/// <param name="PullRequest">The open pull request whose head is this branch: its chip at the badge's end.</param>
internal sealed record RefBadge(
    RefBadgeKind Kind, string Name, string Label, bool IsLocal = false, bool IsRemote = false, bool IsHead = false,
    int Ahead = 0, int Behind = 0, bool IsOtherWorktree = false, bool IsLinkedWorktree = false, string? PullKey = null,
    PullRequestChip? PullRequest = null)
{
    /// <summary>
    /// <paramref name="badges"/> (one row's, in order) with each branch's open pull request from
    /// <paramref name="pulls"/> (the store's chip map, by remote branch) set, or cleared when it has none there:
    /// <paramref name="badges"/> itself when nothing changes, so a row without a chip allocates nothing.
    /// </summary>
    public static IReadOnlyList<RefBadge> WithPullRequests(
        IReadOnlyList<RefBadge> badges, IReadOnlyDictionary<string, PullRequestChip> pulls)
    {
        RefBadge[]? changed = null;
        for (int i = 0; i < badges.Count; i++)
        {
            RefBadge badge = badges[i];
            PullRequestChip? pull = badge.PullKey is { } key && pulls.Count > 0
                && pulls.TryGetValue(key, out PullRequestChip? found)
                ? found
                : null;
            if (Equals(pull, badge.PullRequest))
                continue;
            changed ??= [.. badges];
            changed[i] = badge with { PullRequest = pull };
        }

        return changed ?? badges;
    }

    /// <summary>
    /// The badges of every labeled commit, by commit hash, in row order: HEAD's branch (or a detached HEAD) first, then
    /// local branches, remote branches that are not merged into a local badge (a local branch whose upstream is at the
    /// same commit carries it as its cloud), then tags.
    /// </summary>
    /// <param name="otherWorktreeBranches">The full refs (<c>refs/heads/wt</c>) checked out in the other worktrees.</param>
    /// <param name="linkedWorktreeBranches">The full refs checked out in the linked worktrees (not the main one).</param>
    public static Dictionary<string, RefBadge[]> For(
        Refs refs, IReadOnlySet<string> otherWorktreeBranches, IReadOnlySet<string> linkedWorktreeBranches)
    {
        var byCommit = new Dictionary<string, List<RefBadge>>(StringComparer.Ordinal);
        void Add(string commit, RefBadge badge)
        {
            if (!byCommit.TryGetValue(commit, out List<RefBadge>? list))
                byCommit[commit] = list = [];
            list.Add(badge);
        }

        string? single = SingleRemote(refs);
        var remotes = new Dictionary<string, RemoteBranch>(StringComparer.Ordinal);
        foreach (RemoteBranch remote in refs.RemoteBranches)
            remotes.TryAdd(remote.Name, remote);
        var merged = new HashSet<string>(StringComparer.Ordinal);
        if (refs.Head is Head.Detached detached && detached.Commit is { } detachedCommit)
            Add(detachedCommit, new RefBadge(RefBadgeKind.Head, "HEAD", "HEAD", IsHead: true));

        foreach (LocalBranch branch in refs.LocalBranches.OrderBy(branch => branch.IsHead ? 0 : 1))
        {
            bool tracked = branch.Upstream is { } upstream && remotes.TryGetValue(upstream, out RemoteBranch? remote)
                && string.Equals(remote.Commit, branch.Commit, StringComparison.Ordinal);
            if (tracked)
                merged.Add(branch.Upstream!);
            Add(branch.Commit, new RefBadge(
                RefBadgeKind.Branch, branch.Name, DisplayText.Sanitize(branch.Name), IsLocal: true, IsRemote: tracked,
                IsHead: branch.IsHead, Ahead: branch.Ahead, Behind: branch.Behind,
                IsOtherWorktree: otherWorktreeBranches.Contains(branch.RefName),
                IsLinkedWorktree: linkedWorktreeBranches.Contains(branch.RefName), PullKey: branch.Upstream));
        }

        foreach (RemoteBranch remote in refs.RemoteBranches)
        {
            if (!merged.Contains(remote.Name))
            {
                Add(remote.Commit, new RefBadge(
                    RefBadgeKind.Branch, remote.Name, DisplayText.Sanitize(RemoteLabel(remote, single) ?? remote.Name),
                    IsRemote: true, PullKey: remote.Name));
            }
        }

        foreach (TagRef tag in refs.Tags)
            Add(tag.Commit ?? tag.Target, new RefBadge(RefBadgeKind.Tag, tag.Name, DisplayText.Sanitize(tag.Name)));

        return byCommit.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>Another worktree's WIP row's badge: its folder's name (raw, sanitized here).</summary>
    public static RefBadge ForWorktree(string name) =>
        new(RefBadgeKind.Worktree, name, DisplayText.Sanitize(name));

    /// <summary>The most badges <see cref="Describe"/> names; the others are counted.</summary>
    private const int MaxDescribed = 8;

    /// <summary>The badges in words for UI Automation: "main (HEAD, local, remote, pull request #3); origin/feature
    /// (remote); v1.0 (tag)", the first <see cref="MaxDescribed"/> only, then "+N more". A branch's open pull request
    /// is named "pull request #3", a draft's "draft pull request #3" (a Windows addition: the Mac's chip has no
    /// tooltip, and the canvas's badges are no UI Automation elements of their own).</summary>
    public static string Describe(IReadOnlyList<RefBadge> badges) =>
        string.Join("; ", badges.Take(MaxDescribed).Select(badge => badge.Kind switch
        {
            RefBadgeKind.Tag => badge.Label + " (tag)",
            RefBadgeKind.Head => "HEAD (detached)",
            RefBadgeKind.Worktree => badge.Label + " (worktree)",
            _ => badge.Label + " (" + string.Join(", ", new[]
            {
                badge.IsHead ? "HEAD" : null,
                badge.IsLocal ? "local" : null,
                badge.IsRemote ? "remote" : null,
                badge.IsOtherWorktree ? "in another worktree" : null,
                badge.PullRequest is { } pull ? PullRequestName(pull) : null,
            }.OfType<string>()) + ")",
        }))
        + (badges.Count > MaxDescribed
            ? "; +" + (badges.Count - MaxDescribed).ToString(CultureInfo.InvariantCulture) + " more"
            : "");

    /// <summary>A pull request chip in words: "pull request #3", "draft pull request #3" (GitLab's "!3").</summary>
    public static string PullRequestName(PullRequestChip pull) =>
        (pull.IsDraft ? "draft pull request " : "pull request ") + pull.NumberPrefix
        + pull.Number.ToString(CultureInfo.InvariantCulture);

    /// <summary>The repo's only remote, from its remote branches; null when it has several or none.</summary>
    private static string? SingleRemote(Refs refs)
    {
        string? single = null;
        foreach (RemoteBranch remote in refs.RemoteBranches)
        {
            if (single is null)
                single = remote.Remote;
            else if (!string.Equals(single, remote.Remote, StringComparison.Ordinal))
                return null;
        }

        return single;
    }

    /// <summary>A remote branch's text with a single remote: its name without the remote (<c>feature</c> for
    /// <c>origin/feature</c>, the cloud telling it is remote); null (the full name) otherwise.</summary>
    private static string? RemoteLabel(RemoteBranch branch, string? singleRemote)
    {
        if (singleRemote is null)
            return null;
        string prefix = singleRemote + "/";
        return branch.Name.StartsWith(prefix, StringComparison.Ordinal) && branch.Name.Length > prefix.Length
            ? branch.Name[prefix.Length..]
            : null;
    }
}

/// <summary>
/// Draws a row's badges in the Branch / Tag column with Win2D (RefBadgeCellView in App/Graph/GraphCells.swift at
/// 6fa6d40): from the left, as many as fit whole, then "+N" for the rest. When even the first does not fit whole it
/// steps down in the room "+N" leaves: its name cut with "…" (at least 3 characters), then its icons alone, then HEAD's
/// check alone. A badge's fill is its row's lane color (brighter for the checked-out branch), a tag's a neutral white;
/// its icons are Segoe Fluent glyphs (HEAD's check, the laptop, the cloud, the tag, the worktree folder), then ↑↓
/// counts. A line in the lane color runs from the last badge to the column's right edge, where the graph column
/// continues it to the node. Every badge but the checked-out branch's (or a detached HEAD's) and those of the branches
/// that hold the selected commit has a darker fill (its alpha times GraphNotHeadBadgeOpacity), its name and icons
/// still full white, so those stand out; "+N" is faded whole by the same amount. The checked-out branch's name has a
/// faint dark shadow (OnPrimaryShadowColor).
/// <para>
/// Text widths are measured once per text (a text layout on a miss, then the cache), so scrolling makes no text object
/// per row. Not ported yet: the Mac's ghost badges (stack entries of refs hidden from the cell) and remote owner logos.
/// </para>
/// <para>
/// The hover stack (hoverRefs, showStack and stackIndex in GraphView.swift at d4ecc67): a row whose badges are not all
/// drawn whole (<see cref="IsCut"/>) shows them whole, one under the other, on a card over its refs cell while the
/// pointer is on that cell or on the card (<see cref="DrawStack"/>, drawn after every row); the badge under the pointer
/// is lit. Its badges are hit-tested apart (<see cref="StackBadgeAt"/>, <see cref="StackContains"/>): a press, a right
/// click, a drag and a drop on one are for the stack's row. A dragged branch badge draws as a ghost under the pointer
/// (<see cref="DrawGhost"/>, never hit-tested) and the badge it would drop on gets a ring (<see cref="DrawDropTarget"/>).
/// </para>
/// <para>
/// A branch with an open pull request (<see cref="RefBadge.PullRequest"/>) carries its chip at the badge's right end on
/// a whole badge (GraphCells.swift at 76522de): the pull request glyph and "#N" in white on GitHub's open green (draft
/// grey), <c>ChipInset</c> from the badge's edges, in place of its right padding; the badge's other trailing icons and
/// ↑↓ come before it. A badge drawn cut (its name with "…", its icons alone) has no chip: its pull request glyph joins
/// its trailing icons, as the Mac's refIcons. The chip's fill fades with the row only, never with the not-head fill
/// factor.
/// </para>
/// <para>
/// Each frame records where it drew each badge (its row, left and right edges and band; not "+N"), in a list cleared
/// by <see cref="BeginFrame"/> and kept at its size, so a frame allocates nothing once it has grown:
/// <see cref="BadgeAt"/> hit-tests a right click or a double-click against it (the Mac's badge hit areas, GraphView.swift
/// badge(at:) at 52c12c9), <see cref="PullRequestAt"/> a press against the chips drawn (pullRequest(at:) at 76522de).
/// </para>
/// </summary>
internal sealed class RefBadgeRenderer : IDisposable
{
    private const float Leading = 6;
    private const float Padding = 7;
    private const float Gap = 4;
    private const float IconGap = 3;
    private const float RefIcon = 15;
    private const float HeadIcon = 16;
    private const float Radius = 5;
    private const float MaxHeight = 22;
    private const float Trailing = 8;

    // The pull request chip: its glyph's slot, its inset from the badge's edges, its own padding, its corner radius.
    private const float PullIcon = 12;
    private const float ChipInset = 2;
    private const float ChipPadding = 5;
    private const float ChipRadius = 4;

    /// <summary>The measured widths kept at most; the cache starts again past it.</summary>
    private const int MaxMeasured = 4096;

    // Segoe Fluent Icons: completed (solid), laptop, cloud, tag, folder.
    private const string IconFont = "Segoe Fluent Icons";
    private const string CheckGlyph = "\uEC61";
    private const string LaptopGlyph = "\uE7F8";
    private const string CloudGlyph = "\uE753";
    private const string TagGlyph = "\uE8EC";
    private const string WorktreeGlyph = "\uE8B7";

    /// <summary>The pull request glyph (the Mac's lucide-git-pull-request-arrow), as the PRs tab has it.</summary>
    private const string PullGlyph = Histq.App.Hosting.PrListSection.PullRequestGlyph;

    private readonly CanvasTextFormat _name = Format("Segoe UI Variable Text", 11.5f);
    private readonly CanvasTextFormat _headName = Format("Segoe UI Variable Text", 12.5f);
    private readonly CanvasTextFormat _count = Format("Segoe UI Variable Text", 11f);
    private readonly CanvasTextFormat _chip = Format("Segoe UI Variable Text", 11f, centered: true);
    // The ref icons semibold: at regular their thin strokes greyed on the darker fills. Ported from GraphCells.swift
    // at 24127bc (SF Symbols .regular → .semibold; HEAD's check stays as it is, the Mac's stayed .bold).
    private readonly CanvasTextFormat _icon =
        Format(IconFont, 12f, centered: true, Microsoft.UI.Text.FontWeights.SemiBold);
    private readonly CanvasTextFormat _headIcon = Format(IconFont, 13.5f, centered: true);
    // The chip's glyph in its 12 epx slot: the ref icons' 12 pt in 15 epx, scaled.
    private readonly CanvasTextFormat _pullIcon =
        Format(IconFont, 10f, centered: true, Microsoft.UI.Text.FontWeights.SemiBold);

    private readonly Dictionary<(string Text, CanvasTextFormat Format), float> _widths = [];

    /// <summary>The not-head badges' fill factor (and "+N"'s opacity) and the head name's shadow, read from the palette
    /// on the first draw (the UI thread); NaN until then.</summary>
    private float _notHeadAlpha = float.NaN;
    private Color _headShadow;

    /// <summary>Each badge's icons, counts and widths, by badge (a load makes new badges, so the cache starts again).</summary>
    private readonly Dictionary<RefBadge, Sized> _sized = new(ReferenceEqualityComparer.Instance);

    /// <summary>The "+N" chips' texts and widths, by N.</summary>
    private readonly Dictionary<int, (string Text, float Width)> _chips = [];

    /// <summary>The badges drawn in the last frame, where (<see cref="BeginFrame"/>, <see cref="BadgeAt"/>).</summary>
    private readonly List<BadgeHit> _hits = [];

    /// <summary>A badge drawn in <paramref name="Row"/>, from <paramref name="Left"/> to <paramref name="Right"/> (canvas
    /// x) and from <paramref name="Top"/> to <paramref name="Bottom"/> below its row's top; its chip
    /// (<paramref name="Pull"/>, null when none is drawn) from <paramref name="ChipLeft"/> to <paramref name="Right"/>
    /// less <c>ChipInset</c>.</summary>
    private readonly record struct BadgeHit(
        long Row, float Left, float Right, float Top, float Bottom, RefBadge Badge, PullRequestChip? Pull = null,
        float ChipLeft = 0, bool Stacked = false);

    /// <summary>The rows the last frame drew with a badge cut or left out ("+N"): the rows a hover stack is for.</summary>
    private readonly List<long> _cutRows = [];

    /// <summary>The hover stack's card the last frame drew (x in the canvas, y below the stack row's top); empty for
    /// none.</summary>
    private Windows.Foundation.Rect _stackCard = Windows.Foundation.Rect.Empty;

    // The hover stack: the room between its badges and around them.
    private const float StackGap = 3;
    private const float StackPadding = 4;

    /// <summary>How much of a badge is drawn.</summary>
    private enum Level
    {
        Full,
        Name,
        Icon,
        Check,
    }

    /// <summary>A new frame: the badges drawn before are forgotten (the list keeps its room).</summary>
    public void BeginFrame()
    {
        _hits.Clear();
        _cutRows.Clear();
        _stackCard = Windows.Foundation.Rect.Empty;
    }

    /// <summary>The last frame drew <paramref name="row"/> with a badge cut or left out.</summary>
    public bool IsCut(long row) => _cutRows.Contains(row);

    /// <summary>The stacked badge the last frame drew under (<paramref name="x"/>, <paramref name="y"/>): x in the
    /// canvas, y below the stack row's top; null when none.</summary>
    public RefBadge? StackBadgeAt(double x, double y)
    {
        foreach (BadgeHit hit in _hits)
        {
            if (hit.Stacked && x >= hit.Left && x < hit.Right && y >= hit.Top && y < hit.Bottom)
                return hit.Badge;
        }

        return null;
    }

    /// <summary>(<paramref name="x"/>, <paramref name="y"/>) (x in the canvas, y below the stack row's top) is on the
    /// hover stack's card the last frame drew.</summary>
    public bool StackContains(double x, double y) => !_stackCard.IsEmpty && _stackCard.Contains(new(x, y));

    /// <summary>The badge drawn last frame in <paramref name="row"/> under (<paramref name="x"/>, <paramref name="y"/>):
    /// x in the canvas, y below the row's top; null when none (between badges, on "+N", on the line).</summary>
    public RefBadge? BadgeAt(long row, double x, double y)
    {
        foreach (BadgeHit hit in _hits)
        {
            if (!hit.Stacked && hit.Row == row && x >= hit.Left && x < hit.Right && y >= hit.Top && y < hit.Bottom)
                return hit.Badge;
        }

        return null;
    }

    /// <summary>The pull request whose chip the last frame drew in <paramref name="row"/> under
    /// (<paramref name="x"/>, <paramref name="y"/>): x in the canvas, y below the row's top; null when none (a cut
    /// badge draws no chip).</summary>
    public PullRequestChip? PullRequestAt(long row, double x, double y)
    {
        foreach (BadgeHit hit in _hits)
        {
            if (!hit.Stacked && hit.Row == row && hit.Pull is { } pull && x >= hit.ChipLeft && x < hit.Right - ChipInset
                && y >= hit.Top + ChipInset && y < hit.Bottom - ChipInset)
            {
                return pull;
            }
        }

        return null;
    }

#if HISTQ_QA
    /// <summary>QA (<c>-HistqPrRun stub</c>, task 10.6): the middle of the chip of pull request
    /// <paramref name="number"/> the last frame drew (its row, x in the canvas, y below the row's top), for a press
    /// through <see cref="PullRequestAt"/>; null when no frame drew it (a cut badge draws none).</summary>
    public (long Row, double X, double Y)? QaChipPoint(int number)
    {
        foreach (BadgeHit hit in _hits)
        {
            if (hit.Pull is { } pull && pull.Number == number)
                return (hit.Row, (hit.ChipLeft + hit.Right - ChipInset) / 2, (hit.Top + hit.Bottom) / 2);
        }

        return null;
    }

    /// <summary>QA: the last frame drew the badge of pull request <paramref name="number"/> cut, without its chip.</summary>
    public bool QaChipCut(int number) =>
        _hits.Any(hit => hit.Pull is null && hit.Badge.PullRequest is { } pull && pull.Number == number);

#endif
    public void Dispose()
    {
        _name.Dispose();
        _headName.Dispose();
        _count.Dispose();
        _chip.Dispose();
        _icon.Dispose();
        _headIcon.Dispose();
        _pullIcon.Dispose();
    }

    /// <summary>
    /// Draws <paramref name="badges"/> (at least one) in the column from <paramref name="x"/>, <paramref name="width"/>
    /// wide, in <paramref name="row"/> whose top is <paramref name="top"/> and whose lane color is <paramref name="color"/>, at
    /// <paramref name="alpha"/> (a faded row), with the line to the column's right edge. The badges named in
    /// <paramref name="lit"/> (<see cref="RefBadge.Name"/>: the branches of the selected commit) are drawn as bright as
    /// the checked-out branch's. <paramref name="boldLine"/> (the row's commit is on the armed or focused line) draws the
    /// line <see cref="GraphMetrics.BoldLineWidth"/> thick. A branch's open pull request draws its chip on a whole
    /// badge. Each badge drawn is recorded for <see cref="BadgeAt"/>, each chip for <see cref="PullRequestAt"/>.
    /// <paramref name="covered"/> (the hover stack's row): a cut row is still recorded for <see cref="IsCut"/> but draws
    /// only its line, as the Mac's covered cell (GraphCells.swift isCovered at dc864cb), so no cut badge or "+N" shows beside the stack.
    /// </summary>
    public void Draw(
        CanvasDrawingSession ds, long row, IReadOnlyList<RefBadge> badges, float x, float top, float width, int color,
        GraphMetrics metrics, float alpha, IReadOnlySet<string> lit, bool boldLine = false, bool covered = false)
    {
        if (float.IsNaN(_notHeadAlpha))
        {
            _notHeadAlpha = (float)PaletteResources.Double("GraphNotHeadBadgeOpacity");
            _headShadow = PaletteResources.Color("OnPrimaryShadowColor");
        }

        float height = (float)Math.Min(MaxHeight, metrics.BandHeight);
        float inset = (float)(metrics.RowHeight - height) / 2;
        float y = top + inset;
        float available = width - Leading - Trailing;
        bool head = HasHead(badges);

        // How many badges fit whole from the left, keeping room for "+N" when some are left out, at least one (as the
        // Mac's loop, which drops badges from the end down to the first): only the badges walked are sized, so a
        // commit with thousands of refs costs what fits.
        int shown = 0;
        float used = 0;
        while (shown < badges.Count)
        {
            float next = used + (shown > 0 ? Gap : 0) + Size(ds, badges[shown]).Full;
            int rest = badges.Count - shown - 1;
            if (next + (rest > 0 ? Gap + Chip(ds, rest).Width : 0) > available)
                break;
            used = next;
            shown++;
        }

        shown = Math.Max(1, shown);
        float left = x + Leading;
        bool showsChip = shown < badges.Count;
        bool drawn = true;
        bool whole = shown > 1 || (shown == badges.Count && Size(ds, badges[0]).Full <= available);
        if (!whole || shown < badges.Count)
        {
            _cutRows.Add(row);
            if (covered)
            {
                // The stack's card, drawn after every row, covers the line's left part: the Mac's overlay draws the
                // line on from its right edge (GraphCells.swift stackLayout).
                DrawRefsLine(ds, x + Leading, x + width, top, color, metrics, alpha, head, boldLine);
                return;
            }
        }
        if (whole)
        {
            for (int i = 0; i < shown; i++)
            {
                Sized sized = Size(ds, badges[i]);
                float full = sized.Full;
                DrawBadge(
                    ds, badges[i], Level.Full, left, y, full, height, color, metrics.Gradient,
                    alpha, FillAlpha(badges[i], lit));
                _hits.Add(Hit(row, badges[i], sized, Level.Full, left, full, inset, height));
                left += full + Gap;
            }
        }
        else
        {
            // Only the first badge, not whole: it steps down in the room "+N" leaves it; "+N" always stays. A lone
            // badge has no "+N".
            float chip = showsChip ? Chip(ds, badges.Count - 1).Width + Gap : 0;
            if (Fit(ds, badges[0], available - chip, height) is { } fit)
            {
                DrawBadge(
                    ds, badges[0], fit.Level, left, y, fit.Width, height, color, metrics.Gradient,
                    alpha, FillAlpha(badges[0], lit));
                _hits.Add(Hit(row, badges[0], Size(ds, badges[0]), fit.Level, left, fit.Width, inset, height));
                left += fit.Width + Gap;
                shown = 1;
            }
            else
            {
                // Not even its icons fit: "+N" counts it too, when there is a "+N"; else only the line is drawn.
                shown = 0;
                drawn = showsChip;
            }
        }

        if (showsChip)
        {
            (string text, float chipWidth) = Chip(ds, badges.Count - shown);
            if (left + chipWidth <= x + width)
            {
                // "+N" stands for badges that are not the checked-out branch's: faded whole, as the Mac's still is.
                float chipAlpha = alpha * _notHeadAlpha;
                ds.FillRoundedRectangle(
                    left, y, chipWidth, height, Radius, Radius, GraphPalette.Faded(GraphPalette.TagFill, chipAlpha));
                ds.DrawText(
                    text, new Windows.Foundation.Rect(left, y, chipWidth, height),
                    GraphPalette.Faded(GraphPalette.BadgeText, chipAlpha), _chip);
                left += chipWidth + Gap;
            }
        }

        // The line to the node, full on the checked-out branch's row, thinner and fainter on the others.
        DrawRefsLine(ds, drawn ? left - Gap : x + Leading, x + width, top, color, metrics, alpha, head, boldLine);
    }

    /// <summary>A row's line to its node, from <paramref name="lineStart"/> to <paramref name="lineEnd"/>.</summary>
    private static void DrawRefsLine(
        CanvasDrawingSession ds, float lineStart, float lineEnd, float top, int color, GraphMetrics metrics, float alpha,
        bool head, bool boldLine)
    {
        if (lineStart >= lineEnd)
            return;
        float mid = top + (float)metrics.RowHeight / 2;
        ds.DrawLine(
            lineStart, mid, lineEnd, mid,
            GraphPalette.Faded(GraphPalette.Lane(color, metrics.Gradient), alpha * RefsLineAlpha(head)),
            boldLine ? metrics.BoldLineWidth : RefsLineWidth(head));
    }

    /// <summary>
    /// The hover stack of <paramref name="row"/> (whose top is <paramref name="top"/>): <paramref name="badges"/> whole,
    /// one under the other, from the refs column's left edge <paramref name="x"/> down, on a card of the graph's surface
    /// that covers the cell (the Mac's RefBadgeCellView stack); <paramref name="hovered"/> is drawn as bright as the
    /// checked-out branch's. Each badge is recorded for <see cref="StackBadgeAt"/>, the card for
    /// <see cref="StackContains"/>. Drawn after every row, so it lies over the rows below.
    /// </summary>
    public void DrawStack(
        CanvasDrawingSession ds, long row, IReadOnlyList<RefBadge> badges, float x, float top, int color,
        GraphMetrics metrics, IReadOnlySet<string> lit, RefBadge? hovered)
    {
        if (badges.Count == 0)
            return;
        if (float.IsNaN(_notHeadAlpha))
        {
            _notHeadAlpha = (float)PaletteResources.Double("GraphNotHeadBadgeOpacity");
            _headShadow = PaletteResources.Color("OnPrimaryShadowColor");
        }

        float height = (float)Math.Min(MaxHeight, metrics.BandHeight);
        float inset = (float)(metrics.RowHeight - height) / 2;
        float widest = 0;
        foreach (RefBadge badge in badges)
            widest = Math.Max(widest, Size(ds, badge).Full);
        float left = x + Leading;
        float cardHeight = badges.Count * height + (badges.Count - 1) * StackGap + 2 * StackPadding;
        _stackCard = new Windows.Foundation.Rect(
            left - StackPadding, inset - StackPadding, widest + 2 * StackPadding, cardHeight);
        ds.FillRoundedRectangle(
            left - StackPadding, top + inset - StackPadding, widest + 2 * StackPadding, cardHeight, Radius + 2,
            Radius + 2, GraphPalette.Surface);
        ds.DrawRoundedRectangle(
            left - StackPadding, top + inset - StackPadding, widest + 2 * StackPadding, cardHeight, Radius + 2,
            Radius + 2, GraphPalette.Faded(GraphPalette.SecondaryText, 0.35f), 1);
        float y = inset;
        foreach (RefBadge badge in badges)
        {
            Sized sized = Size(ds, badge);
            bool bright = badge.IsHead || lit.Contains(badge.Name) || Equals(badge, hovered);
            DrawBadge(ds, badge, Level.Full, left, top + y, sized.Full, height, color, metrics.Gradient, 1,
                bright ? 1f : _notHeadAlpha);
            BadgeHit hit = Hit(row, badge, sized, Level.Full, left, sized.Full, y, height);
            _hits.Add(hit with { Stacked = true });
            y += height + StackGap;
        }
    }

    /// <summary>A dragged branch <paramref name="badge"/> drawn whole, centred on (<paramref name="cx"/>,
    /// <paramref name="cy"/>) in the canvas and a little see-through (the Mac's drag image of the badge alone, under the
    /// pointer); never recorded for a hit test.</summary>
    public void DrawGhost(
        CanvasDrawingSession ds, RefBadge badge, float cx, float cy, int color, GraphMetrics metrics)
    {
        if (float.IsNaN(_notHeadAlpha))
            return;
        float height = (float)Math.Min(MaxHeight, metrics.BandHeight);
        float width = Size(ds, badge).Full;
        DrawBadge(ds, badge, Level.Full, cx - width / 2, cy - height / 2, width, height, color, metrics.Gradient, 0.85f, 1f);
    }

    /// <summary>A ring round <paramref name="badge"/> where the last frame drew it in <paramref name="row"/> (whose top
    /// is <paramref name="top"/>; <paramref name="stacked"/>: in the hover stack): the badge a drop would land on.</summary>
    public void DrawDropTarget(CanvasDrawingSession ds, long row, RefBadge badge, float top, bool stacked)
    {
        foreach (BadgeHit hit in _hits)
        {
            if (hit.Row != row || hit.Stacked != stacked || !Equals(hit.Badge, badge))
                continue;
            ds.DrawRoundedRectangle(
                hit.Left - 2, top + hit.Top - 2, hit.Right - hit.Left + 4, hit.Bottom - hit.Top + 4, Radius + 2,
                Radius + 2, GraphPalette.BadgeText, 1.5f);
            return;
        }
    }

    /// <summary>Where <paramref name="badge"/> was drawn, at <paramref name="level"/>, from <paramref name="left"/>,
    /// <paramref name="width"/> wide, <paramref name="inset"/> below its row's top: with its chip on a whole
    /// badge.</summary>
    private static BadgeHit Hit(
        long row, RefBadge badge, Sized sized, Level level, float left, float width, float inset, float height) =>
        level == Level.Full && sized.Pull is { } pull
            ? new BadgeHit(row, left, left + width, inset, inset + height, badge, pull, ChipLeft(left, width, sized))
            : new BadgeHit(row, left, left + width, inset, inset + height, badge);

    /// <summary>The chip's left edge in a whole badge from <paramref name="left"/>, <paramref name="width"/> wide: at
    /// its right end, <c>ChipInset</c> from its edge (chipRect in GraphCells.swift at 76522de).</summary>
    private static float ChipLeft(float left, float width, Sized sized) =>
        left + width - ChipInset - Math.Max(0, Math.Min(sized.PullWidth, width - 2 * ChipInset));

    /// <summary>A badge's fill factor: whole for the checked-out branch, a detached HEAD and the lit branches; for the
    /// others GraphNotHeadBadgeOpacity, a darker fill on the graph's dark surface, so those stand out while every name
    /// stays full white. Ported from GraphCells.swift at 24127bc (Fill.notHead: the fill's alpha times
    /// graphNotHeadBadgeAlpha, the text left out).</summary>
    private float FillAlpha(RefBadge badge, IReadOnlySet<string> lit) =>
        badge.IsHead || lit.Contains(badge.Name) ? 1f : _notHeadAlpha;

    /// <summary>One of <paramref name="badges"/> is the checked-out branch or a detached HEAD.</summary>
    public static bool HasHead(IReadOnlyList<RefBadge> badges)
    {
        for (int i = 0; i < badges.Count; i++)
        {
            if (badges[i].IsHead)
                return true;
        }

        return false;
    }

    /// <summary>The line from a row's badges to its node: 1.5 epx on the checked-out branch's row, 1 on the others.</summary>
    public static float RefsLineWidth(bool head) => head ? 1.5f : 1f;

    public static float RefsLineAlpha(bool head) => head ? 1f : 0.7f;

    private static CanvasTextFormat Format(
        string family, float size, bool centered = false, Windows.UI.Text.FontWeight? weight = null) => new()
    {
        FontFamily = family,
        FontSize = size,
        FontWeight = weight ?? Microsoft.UI.Text.FontWeights.Normal,
        WordWrapping = CanvasWordWrapping.NoWrap,
        VerticalAlignment = CanvasVerticalAlignment.Center,
        HorizontalAlignment = centered ? CanvasHorizontalAlignment.Center : CanvasHorizontalAlignment.Left,
        TrimmingGranularity = CanvasTextTrimmingGranularity.Character,
        TrimmingSign = CanvasTrimmingSign.Ellipsis,
    };

    /// <summary>The badge's icons before and after its name.</summary>
    private static (string[] Leading, string[] Trailing) Icons(RefBadge badge) => badge.Kind switch
    {
        RefBadgeKind.Tag => ([TagGlyph], []),
        RefBadgeKind.Head => ([CheckGlyph], []),
        RefBadgeKind.Worktree => ([WorktreeGlyph], []),
        _ => (
            new[] { badge.IsHead ? CheckGlyph : null, badge.IsOtherWorktree ? WorktreeGlyph : null }.OfType<string>().ToArray(),
            new[] { badge.IsLocal ? badge.IsLinkedWorktree ? WorktreeGlyph : LaptopGlyph : null, badge.IsRemote ? CloudGlyph : null }
                .OfType<string>().ToArray()),
    };

    private static float IconWidth(string glyph) => glyph == CheckGlyph ? HeadIcon : RefIcon;

    private static float IconsWidth(IReadOnlyList<string> glyphs) =>
        glyphs.Sum(IconWidth) + IconGap * Math.Max(0, glyphs.Count - 1);

    private static string? Counts(RefBadge badge)
    {
        if (badge.Ahead <= 0 && badge.Behind <= 0)
            return null;
        string ahead = badge.Ahead > 0 ? "↑" + badge.Ahead.ToString(CultureInfo.CurrentCulture) : "";
        string behind = badge.Behind > 0 ? "↓" + badge.Behind.ToString(CultureInfo.CurrentCulture) : "";
        return ahead.Length > 0 && behind.Length > 0 ? ahead + " " + behind : ahead + behind;
    }

    private CanvasTextFormat NameFormat(RefBadge badge) => badge.IsHead ? _headName : _name;

    /// <summary><paramref name="badge"/>'s icons, counts and widths, worked out once.</summary>
    private Sized Size(CanvasDrawingSession ds, RefBadge badge)
    {
        if (_sized.TryGetValue(badge, out Sized? sized))
            return sized;
        if (_sized.Count >= MaxMeasured)
            _sized.Clear();
        (string[] leading, string[] trailing) = Icons(badge);
        string? counts = Counts(badge);
        float countsWidth = counts is null ? 0 : IconGap + Measure(ds, counts, _count);
        // Padding, icons with their gaps, ↑↓.
        float chrome = 2 * Padding + leading.Concat(trailing).Sum(glyph => IconWidth(glyph) + IconGap) + countsWidth;
        PullRequestChip? pull = badge.PullRequest;
        string? pullText = null;
        float pullTextWidth = 0, pullWidth = 0, cutChrome = chrome;
        string[] cutTrailing = trailing;
        if (pull is not null)
        {
            pullText = pull.NumberPrefix + pull.Number.ToString(CultureInfo.CurrentCulture);
            pullTextWidth = Measure(ds, pullText, _count);
            pullWidth = 2 * ChipPadding + PullIcon + IconGap + pullTextWidth;
            // The chip takes the place of the right padding, ChipInset from the badge's edge.
            chrome += IconGap + pullWidth + ChipInset - Padding;
            // Cut, the chip gives way to its glyph, last of the trailing icons.
            cutTrailing = [.. trailing, PullGlyph];
            cutChrome += IconWidth(PullGlyph) + IconGap;
        }

        sized = new Sized(
            leading, trailing, counts, countsWidth, chrome, Measure(ds, badge.Label, NameFormat(badge)), cutTrailing,
            cutChrome, pull, pullText, pullTextWidth, pullWidth);
        _sized[badge] = sized;
        return sized;
    }

    /// <summary>The "+N" chip's text and width for <paramref name="count"/> badges left out, made once per count.</summary>
    private (string Text, float Width) Chip(CanvasDrawingSession ds, int count)
    {
        if (_chips.TryGetValue(count, out (string Text, float Width) chip))
            return chip;
        if (_chips.Count >= MaxMeasured)
            _chips.Clear();
        chip = ("+" + count.ToString(CultureInfo.CurrentCulture), ChipWidth(ds, count));
        _chips[count] = chip;
        return chip;
    }

    private float ChipWidth(CanvasDrawingSession ds, int count) =>
        2 * Padding + Measure(ds, "+" + count.ToString(CultureInfo.CurrentCulture), _count);

    /// <summary>The badge's level and width in <paramref name="room"/>; null when not even its icons fit.</summary>
    private (Level Level, float Width)? Fit(CanvasDrawingSession ds, RefBadge badge, float room, float height)
    {
        Sized sized = Size(ds, badge);
        float name = sized.Name;
        if (sized.Chrome + name <= room)
            return (Level.Full, sized.Chrome + name);
        // Cut, without the chip (its glyph among the icons instead).
        float chrome = sized.CutChrome;
        // At least the first 3 characters and "…" (all of a shorter name).
        float least = badge.Label.Length > 3
            ? Math.Min(name, Measure(ds, badge.Label[..3] + "…", NameFormat(badge)) + 1)
            : name;
        if (chrome + least <= room)
            return (Level.Name, Math.Min(room, chrome + name));
        // As much room around the icons as a single one has in its square.
        float icons = IconsWidth([.. sized.Leading, .. sized.CutTrailing]) + height - RefIcon + sized.CountsWidth;
        if (icons <= room)
            return (Level.Icon, icons);
        float check = HeadIcon + height - RefIcon;
        return badge.IsHead && check <= room ? (Level.Check, check) : null;
    }

    private void DrawBadge(
        CanvasDrawingSession ds, RefBadge badge, Level level, float x, float y, float width, float height, int color,
        bool gradient, float alpha, float fillAlpha)
    {
        Color fill = badge.Kind == RefBadgeKind.Tag
            ? GraphPalette.TagFill
            : GraphPalette.BadgeFill(color, gradient, badge.IsHead);
        // Only the fill takes fillAlpha: the name and icons fade with the row alone.
        ds.FillRoundedRectangle(x, y, width, height, Radius, Radius, GraphPalette.Faded(fill, alpha * fillAlpha));
        Color text = GraphPalette.Faded(GraphPalette.BadgeText, alpha);
        Sized sized = Size(ds, badge);
        // A cut badge has no chip: its glyph is the last trailing icon.
        (string[] leading, string[] trailing, string? counts) =
            (sized.Leading, level == Level.Full ? sized.Trailing : sized.CutTrailing, sized.Counts);

        if (level is Level.Icon or Level.Check)
        {
            string[] glyphs = level == Level.Check ? [CheckGlyph] : [.. leading, .. trailing];
            float countsWidth = level == Level.Icon ? sized.CountsWidth : 0;
            float left = x + (width - IconsWidth(glyphs) - countsWidth) / 2;
            foreach (string glyph in glyphs)
            {
                DrawIcon(ds, glyph, left, y, height, text);
                left += IconWidth(glyph) + IconGap;
            }

            if (level == Level.Icon && counts is not null)
                ds.DrawText(counts, new Windows.Foundation.Rect(left, y, countsWidth, height), text, _count);
            return;
        }

        float start = x + Padding;
        foreach (string glyph in leading)
        {
            DrawIcon(ds, glyph, start, y, height, text);
            start += IconWidth(glyph) + IconGap;
        }

        float end = x + width - Padding;
        if (level == Level.Full && sized.Pull is { } pull)
        {
            float chipLeft = ChipLeft(x, width, sized);
            DrawPullRequestChip(ds, pull, sized, chipLeft, x + width - ChipInset, y + ChipInset,
                height - 2 * ChipInset, alpha, text);
            end = chipLeft - IconGap;
        }

        for (int i = trailing.Length - 1; i >= 0; i--)
        {
            end -= IconWidth(trailing[i]);
            DrawIcon(ds, trailing[i], end, y, height, text);
            end -= IconGap;
        }

        if (counts is not null)
        {
            float countWidth = sized.CountsWidth - IconGap;
            end -= countWidth;
            ds.DrawText(counts, new Windows.Foundation.Rect(end, y, countWidth + 1, height), text, _count);
            end -= IconGap;
        }

        if (end - start < 1)
            return;
        var nameRect = new Windows.Foundation.Rect(start, y, end - start, height);
        if (badge.IsHead)
        {
            // The checked-out branch's name: a faint dark shadow 0.75 epx below it (the Mac's 1 pt blur left out).
            ds.DrawText(
                badge.Label, new Windows.Foundation.Rect(start, y + 0.75, end - start, height),
                GraphPalette.Faded(_headShadow, alpha), _headName);
        }

        ds.DrawText(badge.Label, nameRect, text, NameFormat(badge));
    }

    /// <summary>The pull request glyph and "#N" in the badge text color on GitHub's open green (draft grey), from
    /// <paramref name="left"/> to <paramref name="right"/>, <paramref name="height"/> high from <paramref name="top"/>,
    /// its fill faded with the row only (drawPullRequestChip in GraphCells.swift at 76522de). A whole badge always has
    /// the chip's whole width, so nothing needs clipping.</summary>
    private void DrawPullRequestChip(
        CanvasDrawingSession ds, PullRequestChip pull, Sized sized, float left, float right, float top, float height,
        float alpha, Color text)
    {
        if (right - left < 1 || height < 1)
            return;
        ds.FillRoundedRectangle(
            left, top, right - left, height, ChipRadius, ChipRadius,
            GraphPalette.Faded(pull.IsDraft ? GraphPalette.PullDraftFill : GraphPalette.PullOpenFill, alpha));
        float x = left + ChipPadding;
        ds.DrawText(PullGlyph, new Windows.Foundation.Rect(x, top, PullIcon, height), text, _pullIcon);
        x += PullIcon + IconGap;
        if (sized.PullText is { } label && right - x > 0)
        {
            float textWidth = Math.Min(sized.PullTextWidth + 1, right - x);
            ds.DrawText(label, new Windows.Foundation.Rect(x, top, textWidth, height), text, _count);
        }
    }

    private void DrawIcon(CanvasDrawingSession ds, string glyph, float x, float y, float height, Color color) =>
        ds.DrawText(
            glyph, new Windows.Foundation.Rect(x, y, IconWidth(glyph), height), color,
            glyph == CheckGlyph ? _headIcon : _icon);

    /// <summary>The width <paramref name="text"/> takes in <paramref name="format"/>, rounded up; measured once.</summary>
    private float Measure(CanvasDrawingSession ds, string text, CanvasTextFormat format)
    {
        if (_widths.TryGetValue((text, format), out float width))
            return width;
        if (_widths.Count >= MaxMeasured)
            _widths.Clear();
        using var layout = new CanvasTextLayout(ds, text, format, 100_000, 100);
        width = (float)Math.Ceiling(layout.LayoutBounds.Width);
        _widths[(text, format)] = width;
        return width;
    }

    /// <summary>A badge's icons before and after its name, its ↑↓ text and room (gap included), its width without
    /// its name (with its pull request chip), and its name's width; cut (its name with "…", its icons alone), its
    /// trailing icons and width without its name, the pull request glyph in place of the chip; its pull request, the
    /// chip's "#N", that text's width and the chip's width (none: null, 0).</summary>
    private sealed record Sized(
        string[] Leading, string[] Trailing, string? Counts, float CountsWidth, float Chrome, float Name,
        string[] CutTrailing, float CutChrome, PullRequestChip? Pull, string? PullText, float PullTextWidth,
        float PullWidth)
    {
        public float Full => Chrome + Name;
    }
}
