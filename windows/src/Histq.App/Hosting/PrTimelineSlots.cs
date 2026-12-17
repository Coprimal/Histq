// The native views on a Conversation page's slots (HtmlSlotLayer over HostedHtmlView). Ported from PRTimelineView.swift
// at 76522de (PRTimelinePage 1909: the patch and the overlay per slot id; PRThreadChevron 2146, PRReplyRow 2192,
// PRReplyEditor 2310, PRGeneralReplyRow 2365, PRCommentMenu 2452, PRHiddenToggle 2574, PRCommentEditButton 2599,
// PRCommentQuoteButton 2635, PRCommentDeleteButton 2662, PRItemReactionRow 2707, PRCommentEditor 2739,
// PRSuggestionButtons 2785, PRReactionRow 2823, PRReactionChip 2848, PRReactionAddButton 2886, PRLikeButton 2912,
// PRReactionPicker 2957, PRReactionGlyph 3002; PRTimeline.resolveTitle 1588). Differences from the Mac:
// - A slot's view is made when the page's measurement first lists the slot, and kept: it is made again only when what
//   it shows changed (its target, the item's busy state, a thread's fold), and the reply rows and editors update in
//   place, so typing never loses the caret. A slot no longer listed (a collapsed thread's reply row) loses its view.
// - HtmlSlotLayer pins each view to its slot's rect, so a reply row or an editor sits in a Canvas there (no height
//   limit) and reports its own height plus 8 above and below, which the page's patch gives the slot (the Mac's
//   replyHeights), so a box grown to more lines pushes the page down.
// - Menus are MenuFlyouts at the glyph; Delete asks with the app's ConfirmDialog. Return starts a new line in a box,
//   Ctrl+Enter sends (the Mac's ⌘↩); Esc in an editor is its Cancel.
// - Avatars are the login's initials, with the account's real picture over them once loaded as HostAvatars says (phase
//   18: drawn only, no request, on a stub run, GitHub Enterprise, Bitbucket Data Center and Azure DevOps).
// - The general threads, editors, quotes and reactions act through an IPrGeneralThreadModel (the Mac's
//   PRGeneralThreadModel): the tab's PullDetail by default, the IssuePage on an issue's page (task 10.1), which has no
//   review threads and gives the description's reaction row its own toggle.
// - Not mapped: the DEBUG slot probe and launch-delete hooks (`probedReactions`, `launchDelete`, phase 8.4 ports what
//   the probes need), and the UITiming lines.
// UI thread; every host string shown natively is sanitized.
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Core;

namespace Histq.App.Hosting;

/// <summary>The item's own reactions for the description's row (PRItemReactions): the host's kinds, the given ones,
/// whether an action runs on the item, and the noun for the screen reader ("pull request").</summary>
internal sealed record PrItemReactions(IReadOnlyList<string> Kinds, IReadOnlyList<HostedReaction> Given, bool Busy, string Noun)
{
    public bool Equals(PrItemReactions? other) =>
        other is not null && Kinds.SequenceEqual(other.Kinds) && Given.SequenceEqual(other.Given) && Busy == other.Busy
        && string.Equals(Noun, other.Noun, StringComparison.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Kinds.Count, Given.Count, Busy);
}

/// <summary>
/// One Conversation page of <see cref="HtmlSlotLayer"/> with its native views (PRTimelinePage): <see cref="Show"/> loads
/// the page (kept parked by key for a fast revisit) and <see cref="Refresh"/> applies the page model's state (folds,
/// open editors, shown hidden comments, busy actions) to the shown page and its views. Actions go through the tab's
/// <see cref="RepoTabSession.PullDetail"/>, or the general thread model given (an issue's page); a view-only change (a
/// fold, Show) calls back <c>changed</c>, as the page model raises nothing for it. UI thread.
/// </summary>
internal sealed class PrTimelineSlots
{
    /// <summary>A chevron slot's width in a header; a wider one is an Activity summary row, all of it a target.</summary>
    private const double ChevronWidth = 20;

    /// <summary>A reply box of about 200 beside its buttons; narrower, the buttons go under the box.</summary>
    private const double OneLineWidth = 440;

    /// <summary>A measured row's margin above and below in its slot (the Mac's <c>.padding(.vertical, 8)</c>).</summary>
    private const double RowMargin = 8;

    private const string MoreGlyph = "";
    private const string EditGlyph = "";
    private const string DeleteGlyph = "";
    private const string QuoteGlyph = "";
    private const string ReactGlyph = "";
    private const string ChevronRightGlyph = "";
    private const string ChevronDownGlyph = "";

    private static string? s_stylesheet;

    private readonly RepoTabSession _session;
    private readonly HtmlSlotLayer _layer;
    private readonly Action _changed;
    private readonly IPrGeneralThreadModel? _general;
    private readonly Action<string, bool>? _itemReaction;
    private readonly ConditionalWeakTable<HostedHtmlView, PageSlots> _pages = new();

    private PrTimelineHtml? _timeline;
    private PullRequestDetail? _detail;
    private int _number;
    private PrItemReactions? _items;
    private Dictionary<long, HostedReviewThread> _threads = [];
    private bool _closed;
    private Action? _pending;
    private bool _waitsForLoad;

    /// <param name="general">The page model the general threads act through; null: the tab's
    /// <see cref="RepoTabSession.PullDetail"/>.</param>
    /// <param name="itemReaction">The description's reaction row's toggle (kind, add); null: the pull request's
    /// <see cref="PullRequestAction.ItemReaction"/>.</param>
    public PrTimelineSlots(
        RepoTabSession session, HtmlSlotLayer layer, Action changed, IPrGeneralThreadModel? general = null,
        Action<string, bool>? itemReaction = null)
    {
        _session = session;
        _layer = layer;
        _changed = changed;
        _general = general;
        _itemReaction = itemReaction;
        layer.Measured += (_, _) => Sync();
    }

    /// <summary>The model the general threads, editors, quotes and reactions act through.</summary>
    private IPrGeneralThreadModel General => _general ?? _session.PullDetail;

    /// <summary>The review threads' folds (pull request state): none on a page with its own general thread model (an
    /// issue's, which has no review threads), so it never reads the tab's pull request page; general threads fold by
    /// <see cref="General"/>'s <see cref="IPrGeneralThreadModel.GeneralExpanded"/>.</summary>
    private IReadOnlyDictionary<long, bool> ReviewExpanded =>
        _general is null ? _session.PullDetail.ThreadExpanded : ImmutableDictionary<long, bool>.Empty;

    /// <summary>The page's stylesheet (the Mac's colors in the dark appearance), built once.</summary>
    internal static string Stylesheet => s_stylesheet ??= PrTimelineHtml.Stylesheet(PrPageColors.Dark);

    public HtmlSlotLayer Layer => _layer;

    /// <summary>Shows <paramref name="timeline"/> of pull request <paramref name="number"/> as the page
    /// <paramref name="pageKey"/> (a parked page of that key is swapped in; its HTML loads again only when it
    /// changed), then its views.</summary>
    public void Show(string pageKey, PrTimelineHtml timeline, PullRequestDetail detail, int number, PrItemReactions? items) =>
        ShowPage(pageKey, timeline, detail, number, items);

    /// <summary>Shows <paramref name="timeline"/> of issue <paramref name="number"/> (a page with no review threads) as
    /// the page <paramref name="pageKey"/>, then its views.</summary>
    public void Show(string pageKey, PrTimelineHtml timeline, int number, PrItemReactions? items) =>
        ShowPage(pageKey, timeline, null, number, items);

    private void ShowPage(string pageKey, PrTimelineHtml timeline, PullRequestDetail? detail, int number, PrItemReactions? items)
    {
        if (_closed)
            return;
        if (!_layer.IsLoaded)
        {
            // WebView2 starts only in a loaded tree: the page loads once the layer is (its card was just shown).
            _pending = () => ShowPage(pageKey, timeline, detail, number, items);
            if (!_waitsForLoad)
            {
                _waitsForLoad = true;
                _layer.Loaded += OnLayerLoaded;
            }

            return;
        }

        _pending = null;
        _timeline = timeline;
        _detail = detail;
        _number = number;
        _items = items;
        var threads = new Dictionary<long, HostedReviewThread>();
        foreach (HostedReviewThread thread in detail?.Threads.Value?.All ?? [])
            threads.TryAdd(thread.Id, thread);
        _threads = threads;
        Task load = _layer.ShowPageAsync(pageKey, timeline.Html, Stylesheet);
        _ = Observe(load);
        Refresh();
    }

    /// <summary>The page model changed (busy, folds, editors, drafts from a quote): the shown page's patch and views
    /// follow; item reactions given anew with <paramref name="items"/>.</summary>
    public void Refresh(PrItemReactions? items)
    {
        _items = items;
        Refresh();
    }

    private void OnLayerLoaded(object sender, RoutedEventArgs e)
    {
        _layer.Loaded -= OnLayerLoaded;
        _waitsForLoad = false;
        Action? pending = _pending;
        _pending = null;
        pending?.Invoke();
    }

    /// <summary>The patch and the views of the shown page again.</summary>
    public void Refresh()
    {
        if (_closed || _layer.View is not { } view)
            return;
        ApplyPatch(Slots(view));
        Sync();
    }

    /// <summary>The layer leaves for good: its pages' WebView2s end.</summary>
    public void Close()
    {
        _closed = true;
        _pending = null;
        _layer.Close();
    }

    private static async Task Observe(Task load)
    {
        try
        {
            await load;
        }
        catch (Exception error)
        {
            CrashLog.Recovered("PrTimelineSlots.Show", error);
        }
    }

    private PageSlots Slots(HostedHtmlView view) => _pages.GetValue(view, key => new PageSlots(key));

    // The patch

    /// <summary>The page's patch (folds, open editors, shown hidden comments, measured rows' heights), applied only
    /// when it changed (each one measures the page again).</summary>
    private void ApplyPatch(PageSlots slots)
    {
        if (_timeline is not { } timeline)
            return;
        IPrGeneralThreadModel page = General;
        // An issue's page has no review threads (nor a pull request page model to ask).
        IReadOnlyDictionary<long, bool> expanded = _threads.Count == 0 ? ImmutableDictionary<long, bool>.Empty : ReviewExpanded;
        var generalExpanded = page.GeneralExpanded;
        var collapsed = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (HostedReviewThread thread in _threads.Values)
        {
            collapsed["thread-" + Id(thread.Id)] = !timeline.ThreadsStayOpen
                && PrTimeline.IsCollapsed(thread, expanded, timeline.CollapsesReplies);
        }

        foreach (PrGeneralThread thread in timeline.General.Values)
        {
            if (thread.Resolvable || thread.FoldsReplies == true)
                collapsed["gthread-" + Id(thread.Root.Id)] = PrTimeline.IsCollapsed(thread, generalExpanded);
        }

        var patch = new HostedHtmlPatch
        {
            SlotHeights = new Dictionary<string, double>(slots.Heights, StringComparer.Ordinal),
            Collapsed = collapsed,
            Editing = [.. page.EditingComments.Select(key => "cedit-" + key)],
            Shown = [.. page.RevealedComments.Where(timeline.HiddenComments.Contains).Select(key => "cshow-" + key)],
        };
        if (slots.Applied is { } applied && SamePatch(applied, patch))
            return;
        slots.Applied = patch;
        slots.View.Patch(patch);
    }

    private static bool SamePatch(HostedHtmlPatch a, HostedHtmlPatch b) =>
        SameMap(a.SlotHeights, b.SlotHeights) && SameMap(a.Collapsed, b.Collapsed)
        && a.Editing.Count == b.Editing.Count && a.Editing.ToHashSet(StringComparer.Ordinal).SetEquals(b.Editing)
        && a.Shown.Count == b.Shown.Count && a.Shown.ToHashSet(StringComparer.Ordinal).SetEquals(b.Shown);

    private static bool SameMap<T>(IReadOnlyDictionary<string, T> a, IReadOnlyDictionary<string, T> b) =>
        a.Count == b.Count && a.All(entry => b.TryGetValue(entry.Key, out T? other) && Equals(entry.Value, other));

    /// <summary>A measured row's height in its slot (its own and its margins): the patch gives it to the slot once it
    /// changed by a DIP or more.</summary>
    private void ReportHeight(PageSlots slots, string id, double height)
    {
        double rounded = Math.Ceiling(height + (2 * RowMargin));
        if (slots.Heights.TryGetValue(id, out double old) && Math.Abs(old - rounded) < 1)
            return;
        slots.Heights[id] = rounded;
        ApplyPatch(slots);
    }

    // The views

    /// <summary>Gives every slot the shown page measured its view (made, kept, updated or taken off), as
    /// PRTimelinePage's overlay does per slot id.</summary>
    private void Sync()
    {
        if (_closed || _layer.View is not { } view || _timeline is null)
            return;
        PageSlots slots = Slots(view);
        IReadOnlyDictionary<string, Windows.Foundation.Rect> rects = view.SlotRects;
        foreach (string id in slots.Views.Keys.Where(id => !rects.ContainsKey(id)).ToList())
        {
            slots.Views.Remove(id);
            _layer.RemoveSlot(id);
        }

        IPrGeneralThreadModel general = General;
        var context = new SlotContext(general, general.IsBusy(_number));
        foreach ((string id, Windows.Foundation.Rect rect) in rects)
        {
            SlotSpec? spec = Spec(id, rect, context);
            slots.Views.TryGetValue(id, out Slot? existing);
            if (spec is not { } wanted)
            {
                if (existing is not null)
                {
                    slots.Views.Remove(id);
                    _layer.RemoveSlot(id);
                }

                continue;
            }

            if (existing is not null && Equals(existing.Signature, wanted.Signature))
            {
                existing.Row?.Update();
                continue;
            }

            FrameworkElement element;
            Row? row = null;
            if (wanted.Row is { } makeRow)
            {
                row = makeRow();
                element = Measured(slots, id, row.Content, rect.Width);
                row.Update();
            }
            else
            {
                element = wanted.Build!();
            }

            slots.Views[id] = new Slot(element, wanted.Signature, row);
            _layer.SetSlotContent(id, element);
        }
    }

    /// <summary>What slot <paramref name="id"/> shows now (null: no view): its signature, which makes the view again
    /// when it changes, and how to make it.</summary>
    private SlotSpec? Spec(string id, Windows.Foundation.Rect rect, SlotContext context)
    {
        PrTimelineHtml timeline = _timeline!;
        IPrGeneralThreadModel page = context.General;
        bool busy = context.Busy;
        if (id.StartsWith("avatar-", StringComparison.Ordinal))
        {
            HostedUser? user = timeline.Avatars.TryGetValue(id, out HostedUser? found) ? found : null;
            string login = user?.Login ?? "ghost";
            double size = rect.Width;
            // Where its picture comes from is in the signature: a tab that connects later makes the view again.
            HostAvatars avatars = HostAvatars.Of(_session.Hosting);
            return new(("avatar", login, Math.Round(size), avatars),
                () => PrUi.Avatar(DisplayText.Sanitize(login), size, avatars, user));
        }

        if (Number(id, "chevron-") is { } chevronId && _threads.TryGetValue(chevronId, out HostedReviewThread? folded))
        {
            bool collapsed = PrTimeline.IsCollapsed(folded, ReviewExpanded, timeline.CollapsesReplies);
            bool fills = rect.Width > ChevronWidth;
            return new(("chevron", chevronId, collapsed, fills), () => Chevron(collapsed, folded.Path, fills, () =>
            {
                _session.PullDetail.ThreadExpanded = _session.PullDetail.ThreadExpanded.SetItem(folded.Id, collapsed);
                _changed();
            }));
        }

        if (Number(id, "reply-") is { } replyId && _threads.TryGetValue(replyId, out HostedReviewThread? replied))
        {
            if (!timeline.ThreadsStayOpen
                && PrTimeline.IsCollapsed(replied, ReviewExpanded, timeline.CollapsesReplies))
                return null;
            return new(("reply", replyId), Row: () => new ReplyRow(this, replyId));
        }

        if (Number(id, "gchevron-") is { } gchevronId && timeline.General.TryGetValue(gchevronId, out PrGeneralThread? general))
        {
            bool collapsed = PrTimeline.IsCollapsed(general, page.GeneralExpanded);
            bool fills = rect.Width > ChevronWidth;
            string subject = $"{DisplayText.Sanitize(general.Root.User?.Login ?? "ghost")}'s comment";
            return new(("gchevron", gchevronId, collapsed, fills), () => Chevron(collapsed, subject, fills, () =>
            {
                General.GeneralExpanded = General.GeneralExpanded.SetItem(general.Root.Id, collapsed);
                _changed();
            }));
        }

        if (Number(id, "greply-") is { } greplyId && timeline.General.TryGetValue(greplyId, out PrGeneralThread? greplied))
        {
            if (PrTimeline.IsCollapsed(greplied, page.GeneralExpanded))
                return null;
            return new(("greply", greplyId), Row: () => new GeneralReplyRow(this, greplyId));
        }

        if (Key(id, "cmenu-") is { } menuKey && timeline.Comments.TryGetValue(menuKey, out PrCommentTarget? menu))
        {
            if (timeline.HeaderDelete)
                return new(("cpair", menu, busy), () => QuoteDeletePair(menu, busy));
            bool editsInHeader = timeline.HeaderEdit;
            return new(("cmenu", menu, busy, editsInHeader), () => CommentMenu(menu, busy, editsInHeader));
        }

        if (Key(id, "cpen-") is { } penKey && timeline.Comments.TryGetValue(penKey, out PrCommentTarget? pen))
            return new(("cpen", pen, busy), () => EditButton(pen, busy));

        if (Key(id, "cedit-") is { } editKey && timeline.Comments.TryGetValue(editKey, out PrCommentTarget? edited))
        {
            if (!page.EditingComments.Contains(edited.Key))
                return null;
            return new(("cedit", editKey), Row: () => new EditorRow(this, editKey));
        }

        if (Key(id, "csugg-") is { } suggKey && timeline.Comments.TryGetValue(suggKey, out PrCommentTarget? suggested)
            && suggested.SuggestionButtons && _general is null)
        {
            PullRequestPage pull = _session.PullDetail;
            bool batched = suggested.Suggestion is PrCommentSuggestion.Apply apply && pull.SuggestionBatch.ContainsKey(apply.Id);
            int count = pull.SuggestionBatch.Count;
            SuggestionBox? box = BoxOf(suggested);
            return new(("csugg", suggested, busy, batched, count, box), () => SuggestionButtons(suggested, busy, batched, count, box));
        }

        if (Key(id, "cshow-") is { } showKey)
        {
            bool shown = page.RevealedComments.Contains(showKey);
            return new(("cshow", showKey, shown), () => HiddenToggle(showKey, shown));
        }

        if (string.Equals(id, "creact-d", StringComparison.Ordinal))
        {
            if (_items is not { } items)
                return null;
            bool trailing = timeline.ReactionsInHeader;
            return new(("items", items, trailing), () => ItemReactionRow(items, trailing));
        }

        if (Key(id, "creact-") is { } reactKey && timeline.Reactions.TryGetValue(reactKey, out PrReactionTarget? reacted))
        {
            bool trailing = timeline.ReactionsInHeader;
            return new(("chips", reacted, busy, trailing), () => ReactionRow(reacted, busy, trailing));
        }

        if (Key(id, "cadd-") is { } addKey && timeline.Reactions.TryGetValue(addKey, out PrReactionTarget? added))
        {
            IReadOnlyList<string> kinds = timeline.ReactionKinds;
            return new(("cadd", added, busy, string.Join('\n', kinds)), () => AddReaction(added, kinds, busy));
        }

        return null;
    }

    /// <summary>A measured row's slot view: a Canvas pinned to the slot (no height limit for its child), the row at
    /// the slot's width, 8 down; its height goes to the patch.</summary>
    private FrameworkElement Measured(PageSlots slots, string id, FrameworkElement content, double width)
    {
        var host = new Canvas { Background = null };
        content.Width = width;
        Canvas.SetTop(content, RowMargin);
        host.Children.Add(content);
        host.SizeChanged += (_, e) =>
        {
            if (Math.Abs(content.Width - e.NewSize.Width) > 0.5)
                content.Width = e.NewSize.Width;
        };
        content.SizeChanged += (_, e) => ReportHeight(slots, id, e.NewSize.Height);
        return host;
    }

    // Actions

    private PullRequestDetail? Detail => _detail;

    private void Perform(PullRequestAction action) =>
        _ = _session.PullDetail.Perform(action, _number, _session.PageHost);

    private void Perform(PrGeneralAction action) =>
        _ = General.Perform(action, _number, _session.PageHost);

    /// <summary>Delete's confirmation (PRCommentMenu.deleteConfirmation), then the delete (shown gone at once, then
    /// written).</summary>
    private async void ConfirmDelete(PrCommentTarget target, XamlRoot? root)
    {
        try
        {
            if (root is null)
                return;
            string host = HostingStore.KindName(_session.Hosting.Kind);
            bool confirmed = await ConfirmDialog.AskAsync(root, "Delete this comment?",
                $"The comment is deleted on {host} for everyone. This cannot be undone.", "Delete Comment");
            if (confirmed && !_closed)
                Perform(new PrGeneralAction.Delete(target));
        }
        catch (Exception error)
        {
            CrashLog.Recovered("PrTimelineSlots.ConfirmDelete", error);
        }
    }

    /// <summary>A thread's resolve button title on the host's page (PRTimeline.resolveTitle).</summary>
    internal static string ResolveTitle(bool resolved, HostingKind kind)
    {
        PrPageLayout layout = PrPageLayout.For(kind);
        if (layout.ThreadWords)
            return resolved ? "Reopen thread" : "Resolve thread";
        if (layout.ShortResolveWords)
            return resolved ? layout.Words.ReopenThread ?? "Reopen" : "Resolve";
        return resolved ? "Unresolve conversation" : "Resolve conversation";
    }

    // Small views

    /// <summary>A thread's chevron (PRThreadChevron): <paramref name="toggle"/> expands or collapses it; on an Activity
    /// summary row's slot (<paramref name="fills"/>) the whole row is the target, the chevron at its leading edge.</summary>
    private static FrameworkElement Chevron(bool collapsed, string subject, bool fills, Action toggle)
    {
        var icon = new FontIcon
        {
            Glyph = collapsed ? ChevronRightGlyph : ChevronDownGlyph,
            FontSize = 10,
            Opacity = 0.6,
            HorizontalAlignment = fills ? HorizontalAlignment.Left : HorizontalAlignment.Center,
            Margin = fills ? new Thickness(10, 0, 0, 0) : default,
        };
        Button button = PlainButton(icon);
        button.HorizontalContentAlignment = fills ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        button.CornerRadius = new CornerRadius(fills ? 6 : 8);
        button.Click += (_, _) => toggle();
        ToolTipService.SetToolTip(button, collapsed ? "Show the conversation" : "Hide the conversation");
        AutomationProperties.SetName(button, collapsed
            ? $"Expand the conversation on {DisplayText.Sanitize(subject)}"
            : $"Collapse the conversation on {DisplayText.Sanitize(subject)}");
        return button;
    }

    /// <summary>A comment's "…" menu (PRCommentMenu), in the host's order: Edit, Quote reply, Copy Markdown, the
    /// suggestion's item, Hide or Unhide, Delete…; off while an action runs on the item.</summary>
    private FrameworkElement CommentMenu(PrCommentTarget target, bool busy, bool editsInHeader)
    {
        Button button = GlyphButton(MoreGlyph, MenuHelp(target, editsInHeader),
            $"Actions on {DisplayText.Sanitize(target.Subject)}", busy, size: 11);
        button.Click += (_, _) =>
        {
            if (!_closed && !General.IsBusy(_number))
                MenuFor(target, editsInHeader).ShowAt(button);
        };
        return button;
    }

    private MenuFlyout MenuFor(PrCommentTarget target, bool editsInHeader)
    {
        var menu = new MenuFlyout();
        if (target.CanEdit && !editsInHeader)
            menu.Items.Add(Item("Edit", () => General.BeginEdit(target)));
        if (target.Quote is not null)
            menu.Items.Add(Item("Quote reply", () => General.Quote(target)));
        if (target.CopyMarkdown)
            menu.Items.Add(Item("Copy Markdown", () => PrUi.Copy(target.Body)));
        switch (target.Suggestion)
        {
            case PrCommentSuggestion.Apply when target.SuggestionButtons:
                break;
            case PrCommentSuggestion.Apply:
                menu.Items.Add(Item("Apply suggestion",
                    () => _ = General.ApplySuggestion(target, _number, _session.PageHost)));
                break;
            case PrCommentSuggestion.Open open:
                menu.Items.Add(Item($"Apply on {HostingStore.KindName(_session.Hosting.Kind)}",
                    () => PrUi.OpenOnHost(open.Url, _session.Hosting, _number)));
                break;
        }

        switch (target.Hide)
        {
            case PrCommentHide.Hide hide:
                var sub = new MenuFlyoutSubItem { Text = "Hide" };
                foreach (string reason in hide.Reasons)
                {
                    if (PrHiddenReason.Title(reason) is not { } title)
                        continue;
                    sub.Items.Add(Item(title, () =>
                    {
                        // It collapses at once, its Show toggle closed.
                        General.RevealedComments = General.RevealedComments.Remove(target.Key);
                        Perform(new PrGeneralAction.Hide(target, reason));
                    }));
                }

                if (sub.Items.Count > 0)
                    menu.Items.Add(sub);
                break;
            case PrCommentHide.Unhide:
                menu.Items.Add(Item("Unhide", () => Perform(new PrGeneralAction.Unhide(target))));
                break;
        }

        if (target.CanDelete)
        {
            MenuFlyoutItem delete = Item("Delete…", () => ConfirmDelete(target, _layer.XamlRoot));
            MenuStyles.Destructive(delete);
            menu.Items.Add(delete);
        }

        return menu;
    }

    private static MenuFlyoutItem Item(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>"Edit, quote, copy or delete the comment", with what the menu holds.</summary>
    private static string MenuHelp(PrCommentTarget target, bool editsInHeader)
    {
        string? hide = target.Hide switch
        {
            PrCommentHide.Hide => "hide",
            PrCommentHide.Unhide => "unhide",
            _ => null,
        };
        var verbs = new[]
        {
            target.CanEdit && !editsInHeader ? "edit" : null, target.Quote is not null ? "quote" : null,
            target.CopyMarkdown ? "copy" : null,
            target.Suggestion is not null && !target.SuggestionButtons ? "apply the suggestion of" : null, hide,
            target.CanDelete ? "delete" : null,
        }.OfType<string>().ToList();
        string list = verbs.Count > 1 ? string.Join(", ", verbs.Take(verbs.Count - 1)) + " or " + verbs[^1]
            : verbs.FirstOrDefault() ?? "";
        string subject = target.IsDescription ? " the description" : " the comment";
        return list.Length == 0 ? subject.TrimStart() : char.ToUpperInvariant(list[0]) + list[1..] + subject;
    }

    /// <summary>Azure DevOps's icons on the menu's slot: Quote reply, then Delete.</summary>
    private FrameworkElement QuoteDeletePair(PrCommentTarget target, bool busy)
    {
        var pair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        string author = DisplayText.Sanitize(target.Author);
        if (target.Quote is not null)
        {
            Button quote = GlyphButton(QuoteGlyph, "Quote reply", $"Quote {author}'s comment in a reply", busy);
            quote.Click += (_, _) =>
            {
                if (!General.IsBusy(_number))
                    General.Quote(target);
            };
            pair.Children.Add(quote);
        }

        if (target.CanDelete)
        {
            Button delete = GlyphButton(DeleteGlyph, "Delete the comment", $"Delete {author}'s comment", busy);
            delete.Click += (_, _) =>
            {
                if (!General.IsBusy(_number))
                    ConfirmDelete(target, delete.XamlRoot);
            };
            pair.Children.Add(delete);
        }

        return pair;
    }

    /// <summary>A comment's Edit icon (PRCommentEditButton): the in-place editor opens at once. Also the description
    /// card's title's pencil (Bitbucket's "Description", PrConversationTab), on this page's pull request.</summary>
    internal FrameworkElement EditButton(PrCommentTarget target, bool busy)
    {
        Button button = GlyphButton(EditGlyph, target.IsDescription ? "Edit the description" : "Edit the comment",
            $"Edit {DisplayText.Sanitize(target.Subject)}", busy);
        button.Click += (_, _) =>
        {
            if (!General.IsBusy(_number))
                General.BeginEdit(target);
        };
        return button;
    }

    /// <summary>Which suggestion box of its comment Apply suggestion acts on (1-based <paramref name="Number"/> of
    /// <paramref name="Count"/> boxes, the host's order, as the page draws them) and its lines in the file, when the host
    /// gave them.</summary>
    private sealed record SuggestionBox(int Number, int Count, int? FromLine, int? ToLine);

    /// <summary>The box <paramref name="target"/>'s Apply suggestion acts on (<see cref="PrCommentSuggestion.For"/>: its
    /// first appliable, unapplied suggestion that shows as the host will commit it), looked up in the loaded threads;
    /// null for a comment of one box, or when it is not found.</summary>
    private SuggestionBox? BoxOf(PrCommentTarget target)
    {
        if (target.Suggestion is not PrCommentSuggestion.Apply apply
            || _session.PullDetail.State.Value?.Threads.Value is not { } threads)
        {
            return null;
        }

        foreach (HostedReviewThread thread in threads.All)
        {
            foreach (HostedReviewComment comment in thread.Comments)
            {
                if (comment.Id != target.Id || comment.Suggestions.Count < 2)
                    continue;
                for (int index = 0; index < comment.Suggestions.Count; index++)
                {
                    HostedSuggestion suggestion = comment.Suggestions[index];
                    if (suggestion.Id == apply.Id)
                        return new SuggestionBox(index + 1, comment.Suggestions.Count, suggestion.FromLine, suggestion.ToLine);
                }
            }
        }

        return null;
    }

    /// <summary>GitLab's suggestion buttons under the body (PRSuggestionButtons): apply one, or batch them and apply
    /// the batch as one commit. Windows: in a comment of several suggestion boxes, Apply suggestion names the box it
    /// commits ("Apply suggestion 2 of 3", its lines in the tooltip; M8 follow-up, M11 task 13.2): the Mac's single
    /// button acts on the first one that can be applied without saying which.</summary>
    private FrameworkElement SuggestionButtons(PrCommentTarget target, bool busy, bool batched, int count, SuggestionBox? box)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
        PullRequestPage page = _session.PullDetail;
        if (batched)
        {
            Button remove = PrUi.TextButton("Remove from batch");
            remove.Click += (_, _) => page.ToggleBatch(target);
            Button applyAll = PrUi.TextButton(
                count == 1 ? "Apply suggestion" : $"Apply suggestions ({count.ToString(CultureInfo.InvariantCulture)})", prominent: true);
            ToolTipService.SetToolTip(applyAll, "Commit every suggestion of the batch as one");
            applyAll.Click += (_, _) => _ = page.ApplyBatch(_number, _session.PageHost);
            row.Children.Add(remove);
            row.Children.Add(applyAll);
        }
        else
        {
            Button add = PrUi.TextButton("Add suggestion to batch");
            ToolTipService.SetToolTip(add, "Apply it later with the others, as one commit");
            add.Click += (_, _) => page.ToggleBatch(target);
            string which = box is null ? ""
                : $" {box.Number.ToString(CultureInfo.CurrentCulture)} of {box.Count.ToString(CultureInfo.CurrentCulture)}";
            string lines = box is not { FromLine: { } from } ? ""
                : box.ToLine is { } to && to != from
                    ? $" (lines {from.ToString(CultureInfo.CurrentCulture)}–{to.ToString(CultureInfo.CurrentCulture)})"
                    : $" (line {from.ToString(CultureInfo.CurrentCulture)})";
            Button apply = PrUi.TextButton("Apply suggestion" + which, prominent: count == 0);
            ToolTipService.SetToolTip(apply, box is null
                ? "Commit this suggestion on the source branch"
                : $"Commit suggestion{which}{lines} of this comment on the source branch");
            AutomationProperties.SetName(apply, "Apply suggestion" + which);
            apply.Click += (_, _) => _ = page.ApplySuggestion(target, _number, _session.PageHost);
            row.Children.Add(add);
            row.Children.Add(apply);
        }

        foreach (UIElement child in row.Children)
            ((Control)child).IsEnabled = !busy;
        return row;
    }

    /// <summary>The Show / Hide toggle of a comment hidden on the host (PRHiddenToggle): its text shows or hides here
    /// at once (the patch opens the slot), never on the host.</summary>
    private FrameworkElement HiddenToggle(string key, bool shown)
    {
        Button button = PlainButton(new TextBlock
        {
            Text = shown ? "Hide" : "Show",
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Opacity = 0.75,
        });
        button.CornerRadius = new CornerRadius(9);
        button.Click += (_, _) =>
        {
            IPrGeneralThreadModel page = General;
            page.RevealedComments = page.RevealedComments.Contains(key)
                ? page.RevealedComments.Remove(key)
                : page.RevealedComments.Add(key);
            _changed();
        };
        ToolTipService.SetToolTip(button, shown ? "Hide the hidden comment's text again" : "Show the hidden comment's text");
        AutomationProperties.SetName(button, shown ? "Hide the comment's text" : "Show the hidden comment's text");
        return button;
    }

    /// <summary>The description's reaction row (PRItemReactionRow): the picker, then a chip per given kind (in a
    /// header: the chips, then the picker, at the trailing end).</summary>
    private FrameworkElement ItemReactionRow(PrItemReactions items, bool trailing)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = trailing ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        void Toggle(string kind, bool add)
        {
            if (General.IsBusy(_number))
                return;
            if (_itemReaction is { } toggle)
                toggle(kind, add);
            else
                Perform(new PullRequestAction.ItemReaction(kind, add));
        }

        FrameworkElement picker = Picker(items.Kinds, items.Given, items.Busy, $"Add a reaction to the {items.Noun}", Toggle);
        if (!trailing)
            row.Children.Add(picker);
        foreach (HostedReaction reaction in items.Given.Where(reaction => !trailing || reaction.Count > 0))
            row.Children.Add(Chip(reaction, items.Busy, () => Toggle(reaction.Kind, !reaction.ViewerReacted)));
        if (trailing)
            row.Children.Add(picker);
        return row;
    }

    /// <summary>A comment's reaction chips (PRReactionRow): a click adds or removes the viewer's own at once.</summary>
    private FrameworkElement ReactionRow(PrReactionTarget target, bool busy, bool trailing)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = trailing ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        foreach (HostedReaction reaction in target.Reactions.Where(reaction => !trailing || reaction.Count > 0))
        {
            row.Children.Add(Chip(reaction, busy, () =>
            {
                if (!General.IsBusy(_number))
                    Perform(new PrGeneralAction.React(target, reaction.Kind, !reaction.ViewerReacted));
            }));
        }

        return row;
    }

    /// <summary>A comment's add-reaction button (PRReactionAddButton): the host's kinds in a menu, or the like button
    /// for a host with one kind.</summary>
    private FrameworkElement AddReaction(PrReactionTarget target, IReadOnlyList<string> kinds, bool busy)
    {
        void Toggle(string kind, bool add)
        {
            if (!General.IsBusy(_number))
                Perform(new PrGeneralAction.React(target, kind, add));
        }

        string author = DisplayText.Sanitize(target.Author);
        if (kinds.Count == 1)
            return LikeButton(target, kinds[0], author, busy, Toggle);
        return Picker(kinds, target.Reactions, busy, $"Add a reaction to {author}'s comment", Toggle);
    }

    /// <summary>One reaction (PRReactionChip): its emoji and count in a capsule, in the accent color when the viewer
    /// gave it.</summary>
    internal static FrameworkElement Chip(HostedReaction reaction, bool busy, Action toggle)
    {
        bool mine = reaction.ViewerReacted;
        string name = ReactionGlyphs.Name(reaction.Kind);
        Windows.UI.Color accent = PaletteResources.Color("BrandAccentColor");
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        content.Children.Add(new TextBlock { Text = ReactionGlyphs.Glyph(reaction.Kind), FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
        var count = new TextBlock
        {
            Text = reaction.Count.ToString(CultureInfo.InvariantCulture),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Opacity = mine ? 1 : 0.6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (mine)
            count.Foreground = new SolidColorBrush(accent);
        content.Children.Add(count);
        Button chip = PlainButton(content, mine ? new SolidColorBrush(PrUi.WithAlpha(accent, 0.18)) : null);
        chip.Height = 22;
        chip.Padding = new Thickness(7, 0, 7, 0);
        chip.CornerRadius = new CornerRadius(11);
        chip.BorderThickness = new Thickness(1);
        chip.BorderBrush = mine ? new SolidColorBrush(PrUi.WithAlpha(accent, 0.7)) : PaletteResources.Brush("SurfaceBorderBrush");
        chip.Opacity = busy ? 0.45 : 1;
        chip.Click += (_, _) =>
        {
            if (!busy)
                toggle();
        };
        ToolTipService.SetToolTip(chip, mine ? $"Remove your {name} reaction" : $"React with {name}");
        AutomationProperties.SetName(chip,
            $"{name}, {reaction.Count.ToString(CultureInfo.InvariantCulture)}{(mine ? ", including you" : "")}");
        return chip;
    }

    /// <summary>The add-reaction smiley (PRReactionPicker): the host's kinds in a menu, the viewer's checked; a pick
    /// toggles one.</summary>
    internal static FrameworkElement Picker(
        IReadOnlyList<string> kinds, IReadOnlyList<HostedReaction> reactions, bool busy, string label,
        Action<string, bool> toggle)
    {
        Button button = GlyphButton(ReactGlyph, "Add a reaction", label, busy);
        button.Click += (_, _) =>
        {
            if (busy)
                return;
            var mine = reactions.Where(reaction => reaction.ViewerReacted).Select(reaction => reaction.Kind)
                .ToHashSet(StringComparer.Ordinal);
            var menu = new MenuFlyout();
            foreach (string kind in kinds)
            {
                bool given = mine.Contains(kind);
                var item = new ToggleMenuFlyoutItem
                {
                    Text = $"{ReactionGlyphs.Glyph(kind)}  {ReactionGlyphs.Name(kind)}",
                    IsChecked = given,
                };
                item.Click += (_, _) => toggle(kind, !given);
                menu.Items.Add(item);
            }

            menu.ShowAt(button);
        };
        return button;
    }

    /// <summary>A host with one reaction kind (PRLikeButton): a thumbs-up with the count, trailing in its slot.</summary>
    private static FrameworkElement LikeButton(
        PrReactionTarget target, string kind, string author, bool busy, Action<string, bool> toggle)
    {
        HostedReaction? reaction = target.Reactions.FirstOrDefault(r => string.Equals(r.Kind, kind, StringComparison.Ordinal));
        bool mine = reaction?.ViewerReacted ?? false;
        int count = reaction?.Count ?? 0;
        Windows.UI.Color accent = PaletteResources.Color("BrandAccentColor");
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        content.Children.Add(new TextBlock { Text = ReactionGlyphs.Glyph(kind), FontSize = 12 });
        if (count > 0)
        {
            var number = new TextBlock
            {
                Text = count.ToString(CultureInfo.InvariantCulture),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
            };
            if (mine)
                number.Foreground = new SolidColorBrush(accent);
            content.Children.Add(number);
        }

        Button button = PlainButton(content, mine ? new SolidColorBrush(PrUi.WithAlpha(accent, 0.18)) : null);
        button.Height = 18;
        button.Padding = new Thickness(5, 0, 5, 0);
        button.CornerRadius = new CornerRadius(9);
        button.HorizontalAlignment = HorizontalAlignment.Right;
        button.Opacity = busy ? 0.45 : 1;
        button.Click += (_, _) =>
        {
            if (!busy)
                toggle(kind, !mine);
        };
        ToolTipService.SetToolTip(button, mine ? "Remove your like" : "Like");
        AutomationProperties.SetName(button,
            $"Like {author}'s comment, {count.ToString(CultureInfo.InvariantCulture)}{(mine ? ", including you" : "")}");
        return button;
    }

    /// <summary>A glyph with a hover circle (the menu's, the pencil's, the smiley's), dimmed while
    /// <paramref name="busy"/>.</summary>
    private static Button GlyphButton(string glyph, string tooltip, string name, bool busy, double size = 12)
    {
        Button button = PlainButton(new FontIcon { Glyph = glyph, FontSize = size, Opacity = 0.6 });
        button.MinWidth = 18;
        button.MinHeight = 18;
        button.CornerRadius = new CornerRadius(9);
        button.Opacity = busy ? 0.45 : 1;
        ToolTipService.SetToolTip(button, tooltip);
        AutomationProperties.SetName(button, name);
        return button;
    }

    /// <summary>A button with no chrome but a hover and pressed fill, filling its slot.</summary>
    private static Button PlainButton(UIElement content, Brush? fill = null)
    {
        var button = new Button
        {
            Content = content,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(0),
        };
        Brush clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Brush rest = fill ?? clear;
        ResourceDictionary resources = button.Resources;
        resources["ButtonBackground"] = rest;
        resources["ButtonBackgroundPointerOver"] = fill ?? PaletteResources.Brush("HoverFillBrush");
        resources["ButtonBackgroundPressed"] = PaletteResources.Brush("PressedFillBrush");
        resources["ButtonBackgroundDisabled"] = rest;
        resources["ButtonBorderBrush"] = clear;
        resources["ButtonBorderBrushPointerOver"] = clear;
        resources["ButtonBorderBrushPressed"] = clear;
        resources["ButtonBorderBrushDisabled"] = clear;
        button.Background = rest;
        return button;
    }

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    /// <summary>The integer after <paramref name="prefix"/> in a slot id; null for another slot.</summary>
    private static long? Number(string id, string prefix) =>
        id.StartsWith(prefix, StringComparison.Ordinal)
        && long.TryParse(id.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
            ? value
            : null;

    /// <summary>The comment key after <paramref name="prefix"/> in a slot id; null for another slot.</summary>
    private static string? Key(string id, string prefix) =>
        id.StartsWith(prefix, StringComparison.Ordinal) ? id[prefix.Length..] : null;

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>A reply or edit box (PRReplyEditor): the comment box's look, Return a new line, 1 to
    /// <paramref name="maxLines"/> lines, then it scrolls.</summary>
    private static TextBox Box(string placeholder, string name, int maxLines)
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            PlaceholderText = placeholder,
            MinHeight = 32,
            MaxHeight = 14 + (maxLines * 19),
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(box, name);
        return box;
    }

    // State shared by the views of one Sync.

    private readonly record struct SlotContext(IPrGeneralThreadModel General, bool Busy);

    /// <summary>A slot's wanted view: its signature, and either how to build a plain view or a stateful row.</summary>
    private readonly record struct SlotSpec(object Signature, Func<FrameworkElement>? Build = null, Func<Row>? Row = null);

    private sealed record Slot(FrameworkElement Element, object Signature, Row? Row);

    /// <summary>A page's views by slot id, its measured rows' heights and the patch it has.</summary>
    private sealed class PageSlots(HostedHtmlView view)
    {
        public HostedHtmlView View { get; } = view;

        public Dictionary<string, Slot> Views { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, double> Heights { get; } = new(StringComparer.Ordinal);

        public HostedHtmlPatch? Applied { get; set; }
    }

    // Rows that keep their state (a box's text and caret) across updates.

    private abstract class Row
    {
        public abstract FrameworkElement Content { get; }

        /// <summary>Reads the page model again (busy, the draft after a quote, the thread's state).</summary>
        public abstract void Update();
    }

    /// <summary>A reply row's layout (PRReplyRow, PRGeneralReplyRow): the box with the buttons beside its last line,
    /// or under it in a slot narrower than <see cref="OneLineWidth"/> (or always, <c>stacked</c>).</summary>
    private abstract class ReplyRowBase : Row
    {
        private readonly Grid _grid;
        private readonly bool _stacked;

        /// <summary>The text this box last wrote to the model's draft (null: none yet): the model's draft goes into the
        /// box only when it differs (a quote), never over a keystroke whose TextChanged is still to come.</summary>
        private string? _written;

        protected ReplyRowBase(PrTimelineSlots owner, string label)
        {
            Owner = owner;
            _stacked = owner._timeline?.StackedReplies ?? false;
            Box = PrTimelineSlots.Box("Write a reply", label, 6);
            Buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Bottom };
            _grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
            _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _grid.Children.Add(Box);
            _grid.Children.Add(Buttons);
            _grid.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
            Arrange(double.NaN);
            Box.TextChanged += (_, _) =>
            {
                _written = PrUi.BoxText(Box);
                Draft = _written;
                UpdateButtons();
            };
            Box.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Enter && IsDown(VirtualKey.Control))
                {
                    e.Handled = true;
                    Submit();
                }
            };
        }

        public override FrameworkElement Content => _grid;

        protected PrTimelineSlots Owner { get; }

        protected TextBox Box { get; }

        protected StackPanel Buttons { get; }

        /// <summary>The trimmed text of the box, with <c>\n</c> line breaks.</summary>
        protected string Text => PrUi.BoxText(Box).Trim();

        /// <summary>The model's draft of this box (written on every keystroke, raising nothing).</summary>
        protected abstract string Draft { get; set; }

        protected abstract string FocusKey { get; }

        /// <summary>Ctrl+Enter, or the Reply button.</summary>
        protected abstract void Submit();

        /// <summary>The buttons' enabled state for the box's text.</summary>
        protected abstract void UpdateButtons();

        /// <summary>The draft from the model when a quote changed it; the focus when the quote asked for it.</summary>
        protected void SyncDraft()
        {
            string draft = Draft;
            if (!string.Equals(_written, draft, StringComparison.Ordinal))
            {
                _written = draft;
                Box.Text = draft;
                Box.SelectionStart = Box.Text.Length;
            }

            IPrGeneralThreadModel page = Owner.General;
            if (string.Equals(page.QuoteFocus, FocusKey, StringComparison.Ordinal))
            {
                page.QuoteFocus = null;
                Box.DispatcherQueue.TryEnqueue(() => Box.Focus(FocusState.Programmatic));
            }
        }

        private void Arrange(double width)
        {
            bool stacked = _stacked || (double.IsFinite(width) && width < OneLineWidth);
            Grid.SetRow(Buttons, stacked ? 1 : 0);
            Grid.SetColumn(Buttons, stacked ? 0 : 1);
            Grid.SetColumnSpan(Box, stacked ? 2 : 1);
            Buttons.HorizontalAlignment = HorizontalAlignment.Left;
        }
    }

    /// <summary>A review thread's reply row (PRReplyRow): Reply ("Add review comment" while the host routes it into the
    /// pending review), the pending review's second button where the host has one, and Resolve or Unresolve as the host
    /// lets the viewer (a caption when the threads' states did not load).</summary>
    private sealed class ReplyRow : ReplyRowBase
    {
        private readonly long _id;
        private readonly Button _reply;
        private readonly ProgressRing _replySpinner;
        private readonly Button _pending;
        private readonly Button _resolve;
        private readonly ProgressRing _resolveSpinner;
        private readonly TextBlock _unavailable;

        public ReplyRow(PrTimelineSlots owner, long id)
            : base(owner, $"Reply to the conversation on {DisplayText.Sanitize(owner._threads.GetValueOrDefault(id)?.Path ?? "")}")
        {
            _id = id;
            _replySpinner = PrUi.Spinner();
            _reply = PrUi.TextButton("Reply", prominent: true, spinner: _replySpinner);
            _reply.Click += (_, _) => Submit();
            _pending = PrUi.TextButton("");
            _pending.Visibility = Visibility.Collapsed;
            ToolTipService.SetToolTip(_pending, "Add to your pending review, published when you finish it");
            _pending.Click += (_, _) =>
            {
                if (Text.Length > 0 && Owner._session.PullDetail.Running is null)
                    Owner.Perform(new PullRequestAction.PendingReply(_id, Text));
            };
            _resolveSpinner = PrUi.Spinner();
            _resolve = PrUi.TextButton("", spinner: _resolveSpinner);
            _resolve.Visibility = Visibility.Collapsed;
            _resolve.Click += (_, _) =>
            {
                if (Owner._threads.GetValueOrDefault(_id)?.State is { } state && Owner._session.PullDetail.Running is null)
                    Owner.Perform(new PullRequestAction.Resolve(state, !state.IsResolved));
            };
            _unavailable = new TextBlock
            {
                Text = "Resolving unavailable",
                FontSize = 12,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
            };
            Buttons.Children.Add(_reply);
            Buttons.Children.Add(_pending);
            Buttons.Children.Add(_resolve);
            Buttons.Children.Add(_unavailable);
        }

        protected override string Draft
        {
            get => Owner._session.PullDetail.ReplyDrafts.GetValueOrDefault(_id, "");
            set
            {
                PullRequestPage page = Owner._session.PullDetail;
                page.ReplyDrafts = value.Length == 0 ? page.ReplyDrafts.Remove(_id) : page.ReplyDrafts.SetItem(_id, value);
            }
        }

        protected override string FocusKey => new PrQuoteTarget.Thread(_id).FocusKey;

        public override void Update()
        {
            if (Owner._threads.GetValueOrDefault(_id) is not { } thread || Owner.Detail is not { } detail)
                return;
            SyncDraft();
            PullRequestPage page = Owner._session.PullDetail;
            HostingStore store = Owner._session.Hosting;
            PullRequestAction? running = page.Busy.GetValueOrDefault(Owner._number);
            bool replying = running is PullRequestAction.Reply reply && reply.RootID == _id
                || running is PullRequestAction.PendingReply pendingReply && pendingReply.RootID == _id;
            bool resolving = running is PullRequestAction.Resolve resolve && thread.State is { } current
                && string.Equals(resolve.Thread.Id, current.Id, StringComparison.Ordinal);
            Box.IsEnabled = !replying;

            IHostingProvider? client = store.Api?.Client;
            bool routes = client is not null && detail.RoutesIntoPending(client);
            string? pendingTitle = client is null ? null : detail.PendingButton(client);
            PrUi.SetTitle(_reply, routes ? PullRequestDetail.AddReviewComment : "Reply");
            ToolTipService.SetToolTip(_reply, routes ? "Add to your pending review (Ctrl+Enter)" : "Reply (Ctrl+Enter)");
            PrUi.SetSpinner(_replySpinner, replying);
            if (pendingTitle is not null)
                PrUi.SetTitle(_pending, pendingTitle);
            _pending.Visibility = pendingTitle is null ? Visibility.Collapsed : Visibility.Visible;

            bool offers = store.Offers(HostingCapabilities.ResolveThreads);
            string? reason = detail.Threads.Value?.ResolveUnavailable;
            HostedReviewThreadState? state = thread.State;
            bool canToggle = offers && reason is null && state is not null
                && (state.IsResolved ? state.ViewerCanUnresolve : state.ViewerCanResolve);
            _unavailable.Visibility = offers && reason is not null ? Visibility.Visible : Visibility.Collapsed;
            if (reason is not null)
                ToolTipService.SetToolTip(_unavailable, DisplayText.Sanitize(reason));
            _resolve.Visibility = canToggle ? Visibility.Visible : Visibility.Collapsed;
            if (canToggle && state is not null)
                PrUi.SetTitle(_resolve, ResolveTitle(state.IsResolved, store.Kind));
            PrUi.SetSpinner(_resolveSpinner, resolving);
            UpdateButtons();
        }

        protected override void UpdateButtons()
        {
            bool idle = Owner._session.PullDetail.Running is null;
            _reply.IsEnabled = Text.Length > 0 && idle;
            _pending.IsEnabled = Text.Length > 0 && idle;
            _resolve.IsEnabled = idle;
        }

        protected override void Submit()
        {
            if (Text.Length == 0 || Owner._session.PullDetail.Running is not null)
                return;
            Owner.Perform(new PullRequestAction.Reply(_id, Text));
        }
    }

    /// <summary>A general thread's reply row (PRGeneralReplyRow): Reply where the host has general replies, and Resolve
    /// or Unresolve on a resolvable root.</summary>
    private sealed class GeneralReplyRow : ReplyRowBase
    {
        private readonly long _root;
        private readonly Button _reply;
        private readonly ProgressRing _replySpinner;
        private readonly Button _resolve;
        private readonly ProgressRing _resolveSpinner;

        public GeneralReplyRow(PrTimelineSlots owner, long root)
            : base(owner, $"Reply to {DisplayText.Sanitize(owner._timeline?.General.GetValueOrDefault(root)?.Root.User?.Login ?? "ghost")}'s comment")
        {
            _root = root;
            _replySpinner = PrUi.Spinner();
            _reply = PrUi.TextButton("Reply", prominent: true, spinner: _replySpinner);
            ToolTipService.SetToolTip(_reply, "Reply (Ctrl+Enter)");
            _reply.Click += (_, _) => Submit();
            _resolveSpinner = PrUi.Spinner();
            _resolve = PrUi.TextButton("", spinner: _resolveSpinner);
            _resolve.Click += (_, _) =>
            {
                if (Thread is { } thread && !Owner.General.IsBusy(Owner._number))
                    Owner.Perform(new PrGeneralAction.Resolve(thread.Root, !thread.IsResolved));
            };
            Buttons.Children.Add(_reply);
            Buttons.Children.Add(_resolve);
        }

        private PrGeneralThread? Thread => Owner._timeline?.General.GetValueOrDefault(_root);

        protected override string Draft
        {
            get => Owner.General.GeneralReplyDrafts.GetValueOrDefault(_root, "");
            set
            {
                IPrGeneralThreadModel page = Owner.General;
                page.GeneralReplyDrafts = value.Length == 0
                    ? page.GeneralReplyDrafts.Remove(_root)
                    : page.GeneralReplyDrafts.SetItem(_root, value);
            }
        }

        protected override string FocusKey => new PrQuoteTarget.General(_root).FocusKey;

        public override void Update()
        {
            if (Thread is not { } thread)
                return;
            HostingStore store = Owner._session.Hosting;
            bool replies = store.Offers(HostingCapabilities.GeneralReplies);
            Box.Visibility = replies ? Visibility.Visible : Visibility.Collapsed;
            _reply.Visibility = replies ? Visibility.Visible : Visibility.Collapsed;
            if (replies)
                SyncDraft();
            PrGeneralAction? running = Owner.General.RunningGeneral(Owner._number);
            bool replying = running is PrGeneralAction.Reply reply && reply.Root.Id == _root;
            bool resolving = running is PrGeneralAction.Resolve resolve && resolve.Root.Id == _root;
            Box.IsEnabled = !replying;
            PrUi.SetSpinner(_replySpinner, replying);
            _resolve.Visibility = thread.Resolvable ? Visibility.Visible : Visibility.Collapsed;
            if (thread.Resolvable)
                PrUi.SetTitle(_resolve, ResolveTitle(thread.IsResolved, store.Kind));
            PrUi.SetSpinner(_resolveSpinner, resolving);
            UpdateButtons();
        }

        protected override void UpdateButtons()
        {
            bool busy = Owner.General.IsBusy(Owner._number);
            _reply.IsEnabled = Text.Length > 0 && !busy;
            _resolve.IsEnabled = !busy;
        }

        protected override void Submit()
        {
            if (Thread is not { } thread || Text.Length == 0 || Owner.General.IsBusy(Owner._number)
                || !Owner._session.Hosting.Offers(HostingCapabilities.GeneralReplies))
                return;
            Owner.Perform(new PrGeneralAction.Reply(thread.Root, Text));
        }
    }

    /// <summary>A comment's (or the description's) in-place editor (PRCommentEditor): its raw markdown in a box of up
    /// to 12 lines, Cancel (Esc) and Save (Ctrl+Enter); Save sends the text as typed.</summary>
    private sealed class EditorRow : Row
    {
        private readonly PrTimelineSlots _owner;
        private readonly string _key;
        private readonly StackPanel _panel;
        private readonly TextBox _box;
        private readonly Button _save;

        /// <summary>The raw text the editor opened with: saved as it is when the box still holds it (its line breaks
        /// kept), else the box's text with <c>\n</c> line breaks.</summary>
        private readonly string _original;

        public EditorRow(PrTimelineSlots owner, string key)
        {
            _owner = owner;
            _key = key;
            PrCommentTarget? target = owner._timeline?.Comments.GetValueOrDefault(key);
            bool description = target?.IsDescription == true;
            string label = $"Edit {DisplayText.Sanitize(target?.Subject ?? "the comment")}";
            _box = Box(description ? "Add a description" : "Write a comment", label, 12);
            _original = owner.General.CommentEditDrafts.GetValueOrDefault(key, "");
            _box.Text = _original;
            _box.TextChanged += (_, _) =>
            {
                IPrGeneralThreadModel page = _owner.General;
                page.CommentEditDrafts = page.CommentEditDrafts.SetItem(_key, Body);
                UpdateButtons();
            };
            _box.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Enter && IsDown(VirtualKey.Control))
                {
                    e.Handled = true;
                    Save();
                }
                else if (e.Key == VirtualKey.Escape)
                {
                    e.Handled = true;
                    _owner.General.EndEdit(_key);
                }
            };
            // The keyboard in the box as it opens, so Esc and Ctrl+Enter are its own.
            _box.Loaded += (_, _) => _box.DispatcherQueue.TryEnqueue(() => _box.Focus(FocusState.Programmatic));
            Button cancel = PrUi.TextButton("Cancel");
            ToolTipService.SetToolTip(cancel, "Cancel (Esc)");
            cancel.Click += (_, _) => _owner.General.EndEdit(_key);
            _save = PrUi.TextButton("Save", prominent: true);
            ToolTipService.SetToolTip(_save, "Save (Ctrl+Enter)");
            _save.Click += (_, _) => Save();
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(cancel);
            buttons.Children.Add(_save);
            _panel = new StackPanel { Spacing = 8 };
            _panel.Children.Add(_box);
            _panel.Children.Add(buttons);
        }

        public override FrameworkElement Content => _panel;

        public override void Update() => UpdateButtons();

        /// <summary>The text to save: the opened one while unchanged, else the box's.</summary>
        private string Body
        {
            get
            {
                string text = PrUi.BoxText(_box);
                string original = _original.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                return string.Equals(text, original, StringComparison.Ordinal) ? _original : text;
            }
        }

        private void UpdateButtons() =>
            _save.IsEnabled = Body.Trim().Length > 0 && !_owner.General.IsBusy(_owner._number);

        private void Save()
        {
            string body = Body;
            if (_owner._timeline?.Comments.GetValueOrDefault(_key) is not { } target || body.Trim().Length == 0
                || _owner.General.IsBusy(_owner._number))
                return;
            _owner.Perform(new PrGeneralAction.Edit(target, body));
        }
    }
}

/// <summary>A reaction's emoji and name by the host's name for it (PRReactionGlyph): GitHub's 8 kinds, GitLab's
/// default 8 and some common GitLab names; another name shows as <c>:name:</c>, cut to 24 characters with "…". For
/// native views only, never the page's HTML.</summary>
internal static class ReactionGlyphs
{
    private const int MaxUnknown = 24;

    private static readonly Dictionary<string, (string Glyph, string Name)> Table = new(StringComparer.Ordinal)
    {
        ["+1"] = ("👍", "Thumbs up"), ["-1"] = ("👎", "Thumbs down"), ["laugh"] = ("😄", "Laugh"),
        ["hooray"] = ("🎉", "Hooray"), ["thumbsup"] = ("👍", "Thumbs up"), ["thumbsdown"] = ("👎", "Thumbs down"),
        ["laughing"] = ("😆", "Laughing"), ["tada"] = ("🎉", "Tada"), ["confused"] = ("😕", "Confused"),
        ["heart"] = ("❤️", "Heart"), ["rocket"] = ("🚀", "Rocket"), ["eyes"] = ("👀", "Eyes"), ["smile"] = ("😄", "Smile"),
        ["smiley"] = ("😃", "Smiley"), ["joy"] = ("😂", "Joy"), ["slight_smile"] = ("🙂", "Slight smile"),
        ["thinking"] = ("🤔", "Thinking"), ["fire"] = ("🔥", "Fire"), ["clap"] = ("👏", "Clap"),
        ["raised_hands"] = ("🙌", "Raised hands"), ["pray"] = ("🙏", "Pray"), ["ok_hand"] = ("👌", "OK hand"),
        ["muscle"] = ("💪", "Muscle"), ["wave"] = ("👋", "Wave"), ["100"] = ("💯", "100"), ["star"] = ("⭐", "Star"),
        ["sparkles"] = ("✨", "Sparkles"), ["white_check_mark"] = ("✅", "Check mark"),
        ["heavy_check_mark"] = ("✔️", "Check mark"), ["x"] = ("❌", "Cross"), ["warning"] = ("⚠️", "Warning"),
    };

    public static string Glyph(string kind) => Table.TryGetValue(kind, out var entry) ? entry.Glyph : $":{Shown(kind)}:";

    public static string Name(string kind) => Table.TryGetValue(kind, out var entry) ? entry.Name : Shown(kind);

    /// <summary>An unknown name as shown (sanitized): at most 24 characters, the last one "…" when cut.</summary>
    private static string Shown(string kind)
    {
        string text = DisplayText.Sanitize(kind);
        var elements = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        var parts = new List<string>();
        while (elements.MoveNext())
            parts.Add(elements.GetTextElement());
        return parts.Count > MaxUnknown ? string.Concat(parts.Take(MaxUnknown - 1)) + "…" : text;
    }
}
