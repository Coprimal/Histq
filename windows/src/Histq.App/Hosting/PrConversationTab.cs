// The Conversation tab of an open pull request: the timeline's pages with their native views and the comment box, in
// one scroll view as GitHub's page is. Ported from PRDetailView.swift at 76522de (PRConversationTab 3507: main,
// commentsCards, commentFilterTabs, conversationCard; PRComposerCard 3938). Differences from the Mac:
// - GitHub's new page (PrPageLayout.CommentsCard, the timeline split at its comments marker): the description in its
//   own card, then "Comments" with All / Unresolved / Mine and the comment box over the comments; another layout: the
//   Conversation card with the whole timeline, then the comment box in its own card. Each page is its own
//   HtmlSlotLayer (PrTimelineSlots), whose last pages stay parked by key for a fast revisit.
// - The merge box (PrMergeBox, made and updated by PrDetailView) is placed here as on the Mac: first for GitHub's merge
//   box, GitLab's merge boxes and Bitbucket's merge area, else between the conversation and the comment box. GitLab's
//   order (PrPageLayout.ReactionBar, MergeBoxes): the award bar (PrAwardBar), the approval box (PrApprovalBox), the
//   merge box, then the Activity card with its filter and sort (PrActivityControls) and the comment box with its "Post
//   as" (Comment / Start thread) choice.
// - The side column's cards (PrSideColumn, placed by PrDetailView) go in SideSlot at the end of the column when the
//   panel is narrow, as on the Mac (main(sideCards:)).
// - A layout with its description card's own title (PrPageLayout.DescriptionTitle, Bitbucket's "Description") gives
//   that card its header with the description's Edit pencil (PRCommentEditButton, where the page offers the Edit), the
//   text alone under it; GitHub's card stays without a title.
// - Not here yet: the DEBUG scroll-to hooks.
// UI thread; actions go through the tab's PullDetail with its PageHost.
using System.Globalization;
using Histq.App.Repo;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Histq.App.Hosting;

/// <summary>
/// The Conversation of the tab's open pull request (PRConversationTab): <see cref="Show"/> with its detail at every
/// refresh of the view (a new detail loads its pages, the same one only updates their views and the comment box).
/// <c>changed</c> is the view's refresh, called after a change the page model raises nothing for. UI thread.
/// </summary>
internal sealed class PrConversationTab
{
    /// <summary>The "Comments" card's header row, taller so the filter's tabs keep room (commentsHeaderHeight).</summary>
    private const double CommentsHeaderHeight = 44;

    private const string DescriptionGlyph = "\uE8A5";

    private readonly RepoTabSession _session;
    private readonly Action _changed;
    private readonly ScrollViewer _scroll;
    private readonly FrameworkElement? _mergeCard;
    private readonly PrAwardBar _awardBar;
    private readonly PrApprovalBox _approval;
    private readonly Border _mergeFirst;
    private readonly Border _mergeLater;

    // GitHub's new page: the description card and the "Comments" card.
    private readonly Border _descriptionCard;
    private readonly Grid _descriptionHeader;
    private readonly TextBlock _descriptionTitle;
    private readonly Border _descriptionEdit;
    private readonly Border _descriptionBody;
    private (PrCommentTarget? Target, bool Busy)? _descriptionEditOf;
    private readonly PrTimelineSlots _description;
    private readonly Border _commentsCard;
    private readonly TextBlock _commentsTitle;
    private readonly TextBlock _commentsCount;
    private readonly Border _filterTrack;
    private readonly PrActivityControls _commentsActivity;
    private readonly Dictionary<PrCommentFilter, ToggleButton> _filters = [];
    private readonly Border _embeddedComposer;
    private readonly PrTimelineSlots _comments;

    // Another layout: the Conversation card and the comment box's card.
    private readonly Border _conversationCard;
    private readonly TextBlock _conversationTitle;
    private readonly TextBlock _conversationCount;
    private readonly PrTimelineSlots _page;
    private readonly PrActivityControls _conversationActivity;
    private readonly Border _composerCard;
    private readonly TextBlock _composerTitle;
    private readonly FontIcon _composerIcon;
    private readonly Border _composerCardBody;

    private readonly Composer _composer;

    private PullRequestDetail? _shown;
    private (PrTimelineHtml Description, PrTimelineHtml Comments)? _split;
    private int _number;
    private bool _released;

    /// <param name="mergeCard">The merge box's card (PrMergeBox.Element), placed in the column by the layout.</param>
    public PrConversationTab(RepoTabSession session, Action changed, FrameworkElement? mergeCard = null)
    {
        _session = session;
        _changed = changed;
        _mergeCard = mergeCard;
        _composer = new Composer(this);
        var column = new StackPanel { Spacing = PaletteResources.Double("CardSpacing") };
        _scroll = new ScrollViewer
        {
            Content = column,
            VerticalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        // GitLab's award bar and approval box, then the merge box's first place (GitHub's, GitLab's, Bitbucket's).
        _awardBar = new PrAwardBar((kind, add) =>
        {
            if (!_released && !_session.PullDetail.IsBusy(_number))
                _ = _session.PullDetail.Perform(new PullRequestAction.ItemReaction(kind, add), _number, _session.PageHost);
        });
        column.Children.Add(_awardBar.Element);
        _approval = new PrApprovalBox(session);
        column.Children.Add(_approval.Element);
        _mergeFirst = new Border { Visibility = Visibility.Collapsed };
        column.Children.Add(_mergeFirst);

        var descriptionLayer = new HtmlSlotLayer();
        _description = new PrTimelineSlots(session, descriptionLayer, changed);
        // The card's header (its own title, Bitbucket's, with the Edit pencil) shows only where the layout names it; the
        // page stays in the same card either way (never moved: its WebView2 keeps its content).
        (_descriptionHeader, _descriptionTitle, _descriptionEdit) = DescriptionHeader();
        _descriptionBody = new Border { Child = descriptionLayer };
        var descriptionStack = new StackPanel();
        descriptionStack.Children.Add(_descriptionHeader);
        descriptionStack.Children.Add(_descriptionBody);
        _descriptionCard = PrUi.Card(descriptionStack, new Thickness(12, 10, 12, 6));
        _descriptionCard.Visibility = Visibility.Collapsed;
        column.Children.Add(_descriptionCard);

        var commentsLayer = new HtmlSlotLayer();
        _comments = new PrTimelineSlots(session, commentsLayer, changed);
        (_commentsTitle, _commentsCount, FrameworkElement commentsHeading) = Heading();
        var filters = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (PrCommentFilter filter in PrCommentFilters.All)
        {
            ToggleButton tab = PrUi.CapsuleTab(filter.RawValue(), small: true);
            PrCommentFilter chosen = filter;
            tab.Click += (_, _) => SetFilter(chosen);
            _filters[filter] = tab;
            filters.Children.Add(tab);
        }

        _filterTrack = PrUi.CapsuleTrack(filters, small: true);
        _commentsActivity = new PrActivityControls(SetActivity);
        var commentsAccessory = new Grid();
        commentsAccessory.Children.Add(_filterTrack);
        commentsAccessory.Children.Add(_commentsActivity.Element);
        _embeddedComposer = new Border();
        var commentsBody = new StackPanel { Spacing = 10, Padding = new Thickness(0, 4, 0, 0) };
        commentsBody.Children.Add(_embeddedComposer);
        commentsBody.Children.Add(commentsLayer);
        _commentsCard = PrUi.SectionCard(commentsHeading, PrUi.CommentsGlyph, commentsAccessory, commentsBody, CommentsHeaderHeight);
        _commentsCard.Visibility = Visibility.Collapsed;
        column.Children.Add(_commentsCard);

        var pageLayer = new HtmlSlotLayer();
        _page = new PrTimelineSlots(session, pageLayer, changed);
        (_conversationTitle, _conversationCount, FrameworkElement conversationHeading) = Heading();
        _conversationActivity = new PrActivityControls(SetActivity);
        _conversationCard = PrUi.SectionCard(conversationHeading, PrUi.CommentsGlyph, _conversationActivity.Element, pageLayer);
        _conversationCard.Visibility = Visibility.Collapsed;
        column.Children.Add(_conversationCard);

        // The merge box's other place: after the conversation, before the comment box (the Actions card).
        _mergeLater = new Border { Visibility = Visibility.Collapsed };
        column.Children.Add(_mergeLater);

        _composerTitle = PrUi.HeaderTitle("Comment");
        _composerIcon = new FontIcon { Glyph = Composer.CommentGlyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        var composerHeading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        composerHeading.Children.Add(_composerIcon);
        composerHeading.Children.Add(_composerTitle);
        _composerCardBody = new Border { Padding = new Thickness(0, 8, 0, 0) };
        _composerCard = PrUi.SectionCard(composerHeading, null, _composer.CardTabs, _composerCardBody);
        _composerCard.Visibility = Visibility.Collapsed;
        column.Children.Add(_composerCard);

        SideSlot = new Border { Visibility = Visibility.Collapsed };
        column.Children.Add(SideSlot);
    }

    public FrameworkElement Element => _scroll;

    /// <summary>The column's last place, where PrDetailView puts the side column's cards when the panel is narrow
    /// (collapsed while it holds nothing).</summary>
    public Border SideSlot { get; }

    /// <summary>Another pull request opens: its pages load anew at the top of the column.</summary>
    public void Reset()
    {
        _shown = null;
        _split = null;
        _descriptionEditOf = null;
        _scroll.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>Shows <paramref name="detail"/> of pull request <paramref name="number"/>: a new detail loads its
    /// pages (a page whose HTML did not change stays as it is), the same one updates the views.</summary>
    public void Show(PullRequestDetail detail, int number)
    {
        if (_released)
            return;
        _number = number;
        PullRequestPage page = _session.PullDetail;
        PrItemReactions? items = ItemReactions(detail, page, number);
        if (!ReferenceEquals(detail, _shown))
        {
            _shown = detail;
            _split = detail.Layout.CommentsCard ? detail.Timeline.Split : null;
            Arrange(detail);
            string key = number.ToString(CultureInfo.InvariantCulture);
            if (_split is { } split)
            {
                _description.Show(key + "-d", split.Description, detail, number, items);
                _comments.Show(key + "-c", split.Comments, detail, number, items);
            }
            else
            {
                _page.Show(key, detail.Timeline, detail, number, items);
            }
        }
        else if (_split is not null)
        {
            _description.Refresh(items);
            _comments.Refresh(items);
        }
        else
        {
            _page.Refresh(items);
        }

        PrCommentFilter filter = PrCommentFilters.Parse(page.ActivityView.Filter);
        foreach ((PrCommentFilter each, ToggleButton tab) in _filters)
            tab.IsChecked = each == filter;
        PrPageLayout layout = detail.Layout;
        UpdateDescriptionEdit(detail, page, number);
        _commentsActivity.Update(_split is not null ? layout.Activity : null, page.ActivityView, detail.Timeline.EntryCount);
        _conversationActivity.Update(_split is null ? layout.Activity : null, page.ActivityView);
        _awardBar.Update(layout.ReactionBar ? detail.ReactionKinds : [], detail.Pull.Reactions, page.IsBusy(number),
            _session.Hosting.Kind.PullRequestNoun.ToLowerInvariant());
        _approval.Show(detail, number);
        _composer.Update(detail, number);
        _composerTitle.Text = page.Composer == PrComposer.Review ? "Review" : "Comment";
        _composerIcon.Glyph = page.Composer == PrComposer.Review ? Composer.ReviewGlyph : Composer.CommentGlyph;
        if (page.ScrollsToComposer)
        {
            // Finish your review and a quote into the comment box bring it into view.
            page.ScrollsToComposer = false;
            _composer.Element.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5, AnimationDesired = true });
        }
    }

    /// <summary>The view leaves for good: the pages' WebView2s end.</summary>
    public void Release()
    {
        _released = true;
        _description.Close();
        _comments.Close();
        _page.Close();
    }

    /// <summary>The cards of the detail's layout, the comment box in the "Comments" card or in its own.</summary>
    private void Arrange(PullRequestDetail detail)
    {
        bool split = _split is not null;
        PrPageLayout layout = detail.Layout;
        int count = detail.TimelineCount;
        _descriptionCard.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        // The description card's own title (Bitbucket's "Description"): a section card's header and padding; GitHub's
        // card without one.
        string? descriptionTitle = layout.DescriptionTitle;
        _descriptionHeader.Visibility = descriptionTitle is null ? Visibility.Collapsed : Visibility.Visible;
        _descriptionTitle.Text = descriptionTitle ?? "";
        _descriptionCard.Padding = descriptionTitle is null ? new Thickness(12, 10, 12, 6) : new Thickness(0);
        _descriptionBody.Padding = descriptionTitle is null ? new Thickness(0) : new Thickness(12, 0, 12, 12);
        if (descriptionTitle is null)
            _descriptionCard.ClearValue(AutomationProperties.NameProperty);
        else
            AutomationProperties.SetName(_descriptionCard, descriptionTitle);
        _commentsCard.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        _conversationCard.Visibility = split ? Visibility.Collapsed : Visibility.Visible;
        _composerCard.Visibility = split ? Visibility.Collapsed : Visibility.Visible;
        // The Activity's filter and sort come with their hosts; GitHub's filter tabs otherwise.
        _filterTrack.Visibility = layout.Activity is null ? Visibility.Visible : Visibility.Collapsed;
        string countText = count.ToString(CultureInfo.InvariantCulture);
        _commentsTitle.Text = layout.Activity?.Title ?? "Comments";
        _commentsCount.Text = countText;
        _conversationTitle.Text = layout.Activity?.Title ?? "Conversation";
        _conversationCount.Text = countText;
        AutomationProperties.SetName(_commentsCard, $"{_commentsTitle.Text} {countText}");
        AutomationProperties.SetName(_conversationCard, $"{_conversationTitle.Text} {countText}");

        FrameworkElement box = _composer.Element;
        Border host = split ? _embeddedComposer : _composerCardBody;
        Border other = split ? _composerCardBody : _embeddedComposer;
        if (other.Child == box)
            other.Child = null;
        if (host.Child != box)
            host.Child = box;
        _composer.Embedded = split;

        // The merge box: GitHub's, GitLab's (after the award bar and the approval box) and Bitbucket's first, above
        // the description; the Actions card after the conversation, before the comment box.
        if (_mergeCard is { } merge)
        {
            bool first = layout.MergeBoxes || layout.GitHubMergeBox || layout.BitbucketMergeArea;
            Border place = first ? _mergeFirst : _mergeLater;
            Border away = first ? _mergeLater : _mergeFirst;
            if (away.Child == merge)
                away.Child = null;
            if (place.Child != merge)
                place.Child = merge;
            place.Visibility = Visibility.Visible;
            away.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>The description card's header (SectionCard's): its icon, its title and the Edit pencil's place.</summary>
    private static (Grid Header, TextBlock Title, Border Edit) DescriptionHeader()
    {
        var header = new Grid
        {
            ColumnSpacing = 6,
            Padding = new Thickness(12, 0, 8, 0),
            MinHeight = PaletteResources.Double("CardHeaderHeight"),
            Visibility = Visibility.Collapsed,
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new FontIcon { Glyph = DescriptionGlyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        header.Children.Add(icon);
        TextBlock title = PrUi.HeaderTitle("");
        Grid.SetColumn(title, 1);
        header.Children.Add(title);
        var edit = new Border { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(edit, 2);
        header.Children.Add(edit);
        return (header, title, edit);
    }

    /// <summary>The description's Edit on its card's title (Bitbucket's pencil), where the layout titles the card and
    /// the page offers the Edit (its comment target <c>d</c>); dimmed while an action runs on the pull request. Made
    /// again only when the target or the busy state changed.</summary>
    private void UpdateDescriptionEdit(PullRequestDetail detail, PullRequestPage page, int number)
    {
        PrCommentTarget? target = _split is { } split && detail.Layout.DescriptionTitle is not null
            && split.Description.Comments.TryGetValue("d", out PrCommentTarget? found) ? found : null;
        bool busy = page.IsBusy(number);
        if (_descriptionEditOf is { } shown && ReferenceEquals(shown.Target, target) && shown.Busy == busy)
            return;
        _descriptionEditOf = (target, busy);
        _descriptionEdit.Child = target is null ? null : _description.EditButton(target, busy);
    }

    /// <summary>The Activity's filter or sort: shown at once in its controls, the page follows off the UI thread.</summary>
    private void SetActivity(PrActivityView view)
    {
        if (!_released)
            _session.PullDetail.SetActivity(view, _session.PageHost);
    }

#if HISTQ_QA
    /// <summary>QA (<c>-HistqPrRun stub</c>, GitLab): the shown Activity controls' sort button's click (what its Click
    /// calls); false when no Activity controls or no sort button show.</summary>
    internal bool QaSortActivity()
    {
        PrActivityControls? shown = _conversationActivity.QaShown ? _conversationActivity
            : _commentsActivity.QaShown ? _commentsActivity : null;
        return shown?.QaSort() == true;
    }

    /// <summary>QA: the order the shown Activity controls show (null while none show).</summary>
    internal bool? QaActivityNewestFirst =>
        _conversationActivity.QaShown ? _conversationActivity.QaNewestFirst
        : _commentsActivity.QaShown ? _commentsActivity.QaNewestFirst : null;

#endif

    /// <summary>The description's reaction row (PrPageLayout.DescriptionReactions): the pull request's own reactions;
    /// none without the row or when they did not load.</summary>
    private PrItemReactions? ItemReactions(PullRequestDetail detail, PullRequestPage page, int number) =>
        detail.Layout.DescriptionReactions && detail.ReactionKinds.Count > 0
            ? new PrItemReactions(detail.ReactionKinds, detail.Pull.Reactions, page.IsBusy(number),
                _session.Hosting.Kind.PullRequestNoun.ToLowerInvariant())
            : null;

    /// <summary>All / Unresolved / Mine: shows at once in its tabs, the page follows off the UI thread.</summary>
    private void SetFilter(PrCommentFilter filter)
    {
        PullRequestPage page = _session.PullDetail;
        foreach ((PrCommentFilter each, ToggleButton tab) in _filters)
            tab.IsChecked = each == filter;
        page.SetActivity(page.ActivityView with { Filter = filter.RawValue() }, _session.PageHost);
    }

    /// <summary>A card's title and its count after it.</summary>
    private static (TextBlock Title, TextBlock Count, FrameworkElement Heading) Heading()
    {
        TextBlock title = PrUi.HeaderTitle("");
        var count = new TextBlock { FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        heading.Children.Add(title);
        heading.Children.Add(count);
        return (title, count, heading);
    }

    /// <summary>
    /// The comment box (PRComposerCard): a plain comment (or, where the layout and the host start threads, a new thread:
    /// GitLab's "Post as" Comment / Start thread) or a review (its event: Approve, Request changes where the host has it,
    /// Comment), Revoke Approval where the host has it, and the submit button; with a pending review, Review publishes
    /// it. The text is the model's draft (written on every keystroke); a click shows its action at once.
    /// </summary>
    private sealed class Composer
    {
        internal const string CommentGlyph = "";
        internal const string ReviewGlyph = "";

        private readonly PrConversationTab _owner;
        private readonly StackPanel _root;
        private readonly TextBox _box;
        private readonly Border _rowTabs;
        private readonly Dictionary<PrComposer, ToggleButton> _rowTabButtons = [];
        private readonly Dictionary<PrComposer, ToggleButton> _cardTabButtons = [];
        private readonly DropDownButton _event;
        private readonly DropDownButton _postAs;
        private readonly Button _revoke;
        private readonly ProgressRing _revokeSpinner;
        private readonly Button _submit;
        private readonly ProgressRing _submitSpinner;
        private PullRequestDetail? _detail;

        /// <summary>The text the box last wrote to the model's draft (null: none yet): the draft goes into the box only
        /// when it differs (a quote, a sent comment), never over a keystroke whose TextChanged is still to come.</summary>
        private string? _written;

        public Composer(PrConversationTab owner)
        {
            _owner = owner;
            _box = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 64,
                PlaceholderText = "Leave a comment",
            };
            ScrollViewer.SetVerticalScrollBarVisibility(_box, ScrollBarVisibility.Auto);
            AutomationProperties.SetName(_box, "Comment");
            _box.TextChanged += (_, _) =>
            {
                _written = PrUi.BoxText(_box);
                Page.Draft = _written;
                UpdateButtons();
            };

            _rowTabs = Tabs(_rowTabButtons);
            CardTabs = Tabs(_cardTabButtons);
            _event = new DropDownButton { CornerRadius = new CornerRadius(14), MinHeight = 28, Visibility = Visibility.Collapsed };
            AutomationProperties.SetName(_event, "Review");
            _postAs = new DropDownButton { CornerRadius = new CornerRadius(14), MinHeight = 28, Visibility = Visibility.Collapsed };
            ToolTipService.SetToolTip(_postAs, "A comment, or a new thread others can reply to and resolve");
            _revokeSpinner = PrUi.Spinner();
            _revoke = PrUi.TextButton("Revoke Approval", spinner: _revokeSpinner);
            ToolTipService.SetToolTip(_revoke, "Revoke your approval");
            _revoke.Visibility = Visibility.Collapsed;
            _revoke.Click += (_, _) =>
            {
                if (Page.Running is null)
                    _ = Page.Perform(new PullRequestAction.Unapprove(), _owner._number, _owner._session.PageHost);
            };
            _submitSpinner = PrUi.Spinner();
            _submit = PrUi.TextButton("Comment", prominent: true, spinner: _submitSpinner);
            _submit.Click += (_, _) => Submit();

            var leading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            leading.Children.Add(_rowTabs);
            leading.Children.Add(_event);
            leading.Children.Add(_postAs);
            var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            trailing.Children.Add(_revoke);
            trailing.Children.Add(_submit);
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(leading);
            Grid.SetColumn(trailing, 2);
            row.Children.Add(trailing);
            _root = new StackPanel { Spacing = 8 };
            _root.Children.Add(_box);
            _root.Children.Add(row);
        }

        public FrameworkElement Element => _root;

        /// <summary>The Comment / Review choice for the comment box's own card header.</summary>
        public Border CardTabs { get; }

        /// <summary>Inside the "Comments" card: the Comment / Review choice on the button row (where the header has no
        /// review buttons).</summary>
        public bool Embedded { get; set; }

        private PullRequestPage Page => _owner._session.PullDetail;

        private HostingStore Store => _owner._session.Hosting;

        public void Update(PullRequestDetail detail, int number)
        {
            _detail = detail;
            PullRequestPage page = Page;
            bool isReview = page.Composer == PrComposer.Review;
            foreach ((PrComposer mode, ToggleButton tab) in _rowTabButtons)
                tab.IsChecked = mode == page.Composer;
            foreach ((PrComposer mode, ToggleButton tab) in _cardTabButtons)
                tab.IsChecked = mode == page.Composer;
            _rowTabs.Visibility = Embedded && !detail.Layout.ReviewButtonsInHeader ? Visibility.Visible : Visibility.Collapsed;

            string draft = page.Draft;
            if (!string.Equals(_written, draft, StringComparison.Ordinal))
            {
                _written = draft;
                _box.Text = draft;
                _box.SelectionStart = _box.Text.Length;
            }

            HostedReviewEvent chosen = Event(detail);
            _box.PlaceholderText = !isReview ? detail.Layout.ComposerPrompt ?? "Leave a comment"
                : chosen == HostedReviewEvent.Approve ? "Approve, with an optional comment" : "Say what to change";
            _event.Visibility = isReview ? Visibility.Visible : Visibility.Collapsed;
            if (isReview)
            {
                _event.Content = chosen.Title;
                var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
                foreach (HostedReviewEvent each in Events(detail))
                {
                    var item = new ToggleMenuFlyoutItem { Text = each.Title, IsChecked = each == chosen };
                    HostedReviewEvent picked = each;
                    item.Click += (_, _) =>
                    {
                        Page.ReviewEvent = picked;
                        _owner._changed();
                    };
                    menu.Items.Add(item);
                }

                _event.Flyout = menu;
            }

            bool startThread = OffersStartThread(detail);
            _postAs.Visibility = !isReview && startThread ? Visibility.Visible : Visibility.Collapsed;
            if (!isReview && startThread)
            {
                string postAs = page.StartsThread ? "Start thread" : "Comment";
                _postAs.Content = postAs;
                AutomationProperties.SetName(_postAs, $"Post as: {postAs}");
                var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
                foreach ((bool starts, string title) in new[] { (false, "Comment"), (true, "Start thread") })
                {
                    var item = new ToggleMenuFlyoutItem { Text = title, IsChecked = starts == page.StartsThread };
                    bool picked = starts;
                    item.Click += (_, _) =>
                    {
                        Page.StartsThread = picked;
                        _owner._changed();
                    };
                    menu.Items.Add(item);
                }

                _postAs.Flyout = menu;
            }

            PullRequestAction? running = page.Busy.GetValueOrDefault(number);
            _revoke.Visibility = isReview && detail.ViewerApproved && Store.Offers(HostingCapabilities.Unapprove)
                && !detail.Layout.MergeBoxes ? Visibility.Visible : Visibility.Collapsed;
            PrUi.SetSpinner(_revokeSpinner, running is PullRequestAction.Unapprove);
            PrUi.SetTitle(_submit, isReview ? "Submit Review" : StartsThread(detail) ? "Start Thread" : "Comment");
            PrUi.SetSpinner(_submitSpinner, running is PullRequestAction.Comment or PullRequestAction.Review
                or PullRequestAction.StartThread or PullRequestAction.SubmitPending);
            UpdateButtons();

            if (string.Equals(page.QuoteFocus, new PrQuoteTarget.Composer().FocusKey, StringComparison.Ordinal))
            {
                page.QuoteFocus = null;
                _box.DispatcherQueue.TryEnqueue(() => _box.Focus(FocusState.Programmatic));
            }
        }

        private Border Tabs(Dictionary<PrComposer, ToggleButton> buttons)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach ((PrComposer mode, string title) in new[] { (PrComposer.Comment, "Comment"), (PrComposer.Review, "Review") })
            {
                ToggleButton tab = PrUi.CapsuleTab(title, small: true);
                PrComposer chosen = mode;
                tab.Click += (_, _) =>
                {
                    Page.Composer = chosen;
                    _owner._changed();
                };
                buttons[mode] = tab;
                panel.Children.Add(tab);
            }

            return PrUi.CapsuleTrack(panel, small: true);
        }

        /// <summary>The review events the host takes: Request changes only where it has them; Approve not where the
        /// approval box has it.</summary>
        private List<HostedReviewEvent> Events(PullRequestDetail detail) =>
            [.. HostedReviewEvent.All.Where(each => each != HostedReviewEvent.RequestChanges
                    || Store.Offers(HostingCapabilities.RequestChanges))
                .Where(each => each != HostedReviewEvent.Approve || !detail.Layout.MergeBoxes)];

        /// <summary>The layout has GitLab's "Comment" / "Start thread" choice and the provider starts threads.</summary>
        private bool OffersStartThread(PullRequestDetail detail) =>
            detail.Layout.StartThread && Store.Offers(HostingCapabilities.StartThreads);

        private bool StartsThread(PullRequestDetail detail) => OffersStartThread(detail) && Page.StartsThread;

        /// <summary>The chosen event when offered, else the first offered.</summary>
        private HostedReviewEvent Event(PullRequestDetail detail)
        {
            List<HostedReviewEvent> events = Events(detail);
            return events.Contains(Page.ReviewEvent) ? Page.ReviewEvent
                : events.Count > 0 ? events[0] : HostedReviewEvent.Comment;
        }

        private bool CanSubmit()
        {
            if (_detail is not { } detail || Page.Running is not null)
                return false;
            // A change request and a comment review need a text; an approval may have none, as may a review that
            // publishes pending comments.
            if (Page.Composer == PrComposer.Review && (Event(detail) == HostedReviewEvent.Approve || detail.HasPending))
                return true;
            return PrUi.BoxText(_box).Trim().Length > 0;
        }

        private void UpdateButtons()
        {
            _submit.IsEnabled = CanSubmit();
            _revoke.IsEnabled = Page.Running is null;
            bool needsText = _detail is { } detail && Page.Composer == PrComposer.Review
                && Event(detail) != HostedReviewEvent.Approve && PrUi.BoxText(_box).Trim().Length == 0;
            ToolTipService.SetToolTip(_submit, needsText ? "A review that requests changes or comments needs a text" : null);
        }

        private void Submit()
        {
            if (_detail is not { } detail || !CanSubmit())
                return;
            string body = PrUi.BoxText(_box).Trim();
            HostedReviewEvent chosen = Event(detail);
            PullRequestAction action = Page.Composer == PrComposer.Review
                ? detail.HasPending
                    ? new PullRequestAction.SubmitPending(chosen, body)
                    : new PullRequestAction.Review(chosen, body)
                : StartsThread(detail)
                    ? new PullRequestAction.StartThread(body)
                    : new PullRequestAction.Comment(body);
            _ = Page.Perform(action, _owner._number, _owner._session.PageHost);
        }
    }
}

/// <summary>
/// The award bar (PRAwardBarCard: the detail's reaction kinds not empty, GitLab's, first on the Conversation tab and the
/// issue page): a chip for each of the host's first two kinds (thumbs up and down, even at 0) and then for every other
/// kind given, the viewer's own highlighted, a click toggling it, then the picker of the host's kinds. Each click goes
/// to <c>perform</c> (the page shows it at once and writes off the UI thread); off while an action runs on the item.
/// The chips are rebuilt only when the kinds, the reactions or the busy state changed. UI thread.
/// </summary>
internal sealed class PrAwardBar
{
    private readonly Action<string, bool> _perform;
    private readonly StackPanel _row;
    private readonly Border _card;
    private PrItemReactions? _shownOf;

    /// <param name="perform">Adds (true) or removes the viewer's reaction of a kind.</param>
    public PrAwardBar(Action<string, bool> perform)
    {
        _perform = perform;
        _row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Padding = new Thickness(4, 0, 0, 0) };
        _card = PrUi.Card(_row, new Thickness(8));
        _card.Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(_card, "Reactions");
    }

    public FrameworkElement Element => _card;

    /// <summary>Shows <paramref name="kinds"/> (none: the card hides) with the item's <paramref name="given"/>
    /// reactions; <paramref name="noun"/> ("merge request", "issue") names the picker.</summary>
    public void Update(IReadOnlyList<string> kinds, IReadOnlyList<HostedReaction> given, bool busy, string noun)
    {
        _card.Visibility = kinds.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var shownOf = new PrItemReactions(kinds, given, busy, noun);
        if (kinds.Count == 0 || shownOf.Equals(_shownOf))
            return;
        _shownOf = shownOf;
        _row.Children.Clear();
        List<HostedReaction> pinned =
        [
            .. kinds.Take(2).Select(kind => given.FirstOrDefault(reaction => string.Equals(reaction.Kind, kind, StringComparison.Ordinal))
                ?? new HostedReaction(kind, 0)),
        ];
        IEnumerable<HostedReaction> shown = pinned.Concat(given.Where(reaction =>
            !pinned.Any(pin => string.Equals(pin.Kind, reaction.Kind, StringComparison.Ordinal))));
        foreach (HostedReaction reaction in shown)
        {
            HostedReaction toggled = reaction;
            _row.Children.Add(PrTimelineSlots.Chip(reaction, busy, () =>
            {
                if (!busy)
                    _perform(toggled.Kind, !toggled.ViewerReacted);
            }));
        }

        _row.Children.Add(PrTimelineSlots.Picker(kinds, given, busy, $"Add a reaction to the {noun}", (kind, add) =>
        {
            if (!busy)
                _perform(kind, add);
        }));
    }
}

/// <summary>
/// The Activity card's filter ("All activity" or one of the host's categories) and sort toggle (oldest or newest first;
/// none where the host's order is fixed) in its header (PRActivityControls): a choice shows at once in its control,
/// <c>set</c> hands it to the page, which rebuilds off the UI thread (SetActivity). UI thread.
/// </summary>
internal sealed class PrActivityControls
{
    private const string NewestGlyph = "\uE74B";
    private const string OldestGlyph = "\uE74A";

    private readonly Action<PrActivityView> _set;
    private readonly StackPanel _panel;
    private readonly DropDownButton _filter;
    private readonly Button _sort;
    private readonly FontIcon _sortIcon;
    private PrActivity? _activity;
    private PrActivityView _view = new();
    private int? _count;

    /// <param name="set">The page's SetActivity.</param>
    public PrActivityControls(Action<PrActivityView> set)
    {
        _set = set;
        _filter = new DropDownButton
        {
            Height = 24,
            MinHeight = 0,
            Padding = new Thickness(10, 0, 6, 0),
            CornerRadius = new CornerRadius(12),
            FontSize = 12,
        };
        _sortIcon = new FontIcon { Glyph = OldestGlyph, FontSize = 11 };
        _sort = new Button
        {
            Content = _sortIcon,
            Height = 24,
            MinHeight = 0,
            MinWidth = 0,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(12),
        };
        _sort.Click += (_, _) => Choose(_view with { NewestFirst = !_view.NewestFirst });
        _panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed };
        _panel.Children.Add(_filter);
        _panel.Children.Add(_sort);
    }

    public FrameworkElement Element => _panel;

    /// <summary>Shows <paramref name="activity"/>'s controls at <paramref name="view"/> (null: hidden);
    /// <paramref name="count"/>: every entry's count, after the host's AllTitle ("Show everything (7)").</summary>
    public void Update(PrActivity? activity, PrActivityView view, int? count = null)
    {
        _panel.Visibility = activity is null ? Visibility.Collapsed : Visibility.Visible;
        if (activity is null)
            return;
        bool rebuilds = !ReferenceEquals(activity, _activity) || _count != count || view.Filter != _view.Filter;
        _activity = activity;
        _count = count;
        _view = view;
        Apply(rebuilds);
    }

    /// <summary>A choice: shown at once, then handed to the page.</summary>
    private void Choose(PrActivityView view)
    {
        if (_activity is null || view == _view)
            return;
        _view = view;
        Apply(rebuildsMenu: true);
        _set(view);
    }

    private string Title(string filter)
    {
        if (filter != PrActivity.All || _activity is null)
            return filter;
        return _activity.AllTitle is { } all
            ? _count is { } count ? $"{all} ({count.ToString(CultureInfo.InvariantCulture)})" : all
            : PrActivity.All;
    }

    private void Apply(bool rebuildsMenu)
    {
        if (_activity is not { } activity)
            return;
        string title = Title(_view.Filter);
        if (_filter.Content as string != title)
            _filter.Content = title;
        AutomationProperties.SetName(_filter, $"Show: {title}");
        if (rebuildsMenu || _filter.Flyout is null)
        {
            var menu = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
            foreach (string filter in new[] { PrActivity.All }.Concat(activity.Categories))
            {
                var item = new ToggleMenuFlyoutItem { Text = Title(filter), IsChecked = filter == _view.Filter };
                string picked = filter;
                item.Click += (_, _) => Choose(_view with { Filter = picked });
                menu.Items.Add(item);
            }

            _filter.Flyout = menu;
        }

        // A host whose order is fixed (Bitbucket's newest first) has no toggle.
        _sort.Visibility = activity.NewestFirst is null ? Visibility.Visible : Visibility.Collapsed;
        _sortIcon.Glyph = _view.NewestFirst ? NewestGlyph : OldestGlyph;
        ToolTipService.SetToolTip(_sort, _view.NewestFirst ? "Newest first: show oldest first" : "Oldest first: show newest first");
        AutomationProperties.SetName(_sort, _view.NewestFirst ? "Sorted newest first" : "Sorted oldest first");
    }
#if HISTQ_QA

    /// <summary>QA: the controls show (an Activity on the page).</summary>
    internal bool QaShown => _panel.Visibility == Visibility.Visible && _activity is not null;

    /// <summary>QA: the order the sort button shows.</summary>
    internal bool QaNewestFirst => _view.NewestFirst;

    /// <summary>QA: the sort button's click, through what its Click calls (<see cref="Choose"/> with the other order),
    /// so its effect is there when this returns; false when it does not show.</summary>
    internal bool QaSort()
    {
        if (!QaShown || _sort.Visibility != Visibility.Visible)
            return false;
        Choose(_view with { NewestFirst = !_view.NewestFirst });
        return true;
    }
#endif
}
