// The Conversation tab of an open pull request: the timeline's pages with their native views and the comment box, in
// one scroll view as GitHub's page is. Ported from PRDetailView.swift at 76522de (PRConversationTab 3507: main,
// commentsCards, commentFilterTabs, conversationCard; PRComposerCard 3938). Differences from the Mac:
// - GitHub's new page (PrPageLayout.CommentsCard, the timeline split at its comments marker): the description in its
//   own card, then "Comments" with All / Unresolved / Mine and the comment box over the comments; another layout: the
//   Conversation card with the whole timeline, then the comment box in its own card. Each page is its own
//   HtmlSlotLayer (PrTimelineSlots), whose last pages stay parked by key for a fast revisit.
// - The merge box (PrMergeBox, made and updated by PrDetailView) is placed here as on the Mac: first for GitHub's merge
//   box, GitLab's merge boxes and Bitbucket's merge area, else between the conversation and the comment box.
// - The side column's cards (PrSideColumn, placed by PrDetailView) go in SideSlot at the end of the column when the
//   panel is narrow, as on the Mac (main(sideCards:)).
// - Not here yet: the approval box (PRApprovalBoxCard: GitLab's phase), GitLab's award bar and the Activity filter and
//   sort (their hosts' app phases), the composer's "Post as" (Start thread) choice (GitLab's phase), and
//   the description card's title and Edit for Bitbucket (its phase); the DEBUG scroll-to hooks.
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

    private readonly RepoTabSession _session;
    private readonly Action _changed;
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _column;
    private readonly FrameworkElement? _mergeCard;

    // GitHub's new page: the description card and the "Comments" card.
    private readonly Border _descriptionCard;
    private readonly PrTimelineSlots _description;
    private readonly Border _commentsCard;
    private readonly TextBlock _commentsTitle;
    private readonly TextBlock _commentsCount;
    private readonly Border _filterTrack;
    private readonly Dictionary<PrCommentFilter, ToggleButton> _filters = [];
    private readonly Border _embeddedComposer;
    private readonly PrTimelineSlots _comments;

    // Another layout: the Conversation card and the comment box's card.
    private readonly Border _conversationCard;
    private readonly TextBlock _conversationTitle;
    private readonly TextBlock _conversationCount;
    private readonly PrTimelineSlots _page;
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
        _column = column;
        _scroll = new ScrollViewer
        {
            Content = column,
            VerticalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        var descriptionLayer = new HtmlSlotLayer();
        _description = new PrTimelineSlots(session, descriptionLayer, changed);
        _descriptionCard = PrUi.Card(descriptionLayer, new Thickness(12, 10, 12, 6));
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
        _embeddedComposer = new Border();
        var commentsBody = new StackPanel { Spacing = 10, Padding = new Thickness(0, 4, 0, 0) };
        commentsBody.Children.Add(_embeddedComposer);
        commentsBody.Children.Add(commentsLayer);
        _commentsCard = PrUi.SectionCard(commentsHeading, PrUi.CommentsGlyph, _filterTrack, commentsBody, CommentsHeaderHeight);
        _commentsCard.Visibility = Visibility.Collapsed;
        column.Children.Add(_commentsCard);

        var pageLayer = new HtmlSlotLayer();
        _page = new PrTimelineSlots(session, pageLayer, changed);
        (_conversationTitle, _conversationCount, FrameworkElement conversationHeading) = Heading();
        _conversationCard = PrUi.SectionCard(conversationHeading, PrUi.CommentsGlyph, null, pageLayer);
        _conversationCard.Visibility = Visibility.Collapsed;
        column.Children.Add(_conversationCard);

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

        // The merge box: GitHub's, GitLab's and Bitbucket's first, above the description; the Actions card after the
        // conversation, before the comment box.
        if (_mergeCard is { } merge)
        {
            bool first = layout.MergeBoxes || layout.GitHubMergeBox || layout.BitbucketMergeArea;
            int current = _column.Children.IndexOf(merge);
            bool placed = first ? current == 0 : current >= 0 && current == _column.Children.IndexOf(_composerCard) - 1;
            if (!placed)
            {
                if (current >= 0)
                    _column.Children.RemoveAt(current);
                _column.Children.Insert(first ? 0 : _column.Children.IndexOf(_composerCard), merge);
            }
        }
    }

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
    /// The comment box (PRComposerCard): a plain comment or a review (its event: Approve, Request changes where the host
    /// has it, Comment), Revoke Approval where the host has it, and the submit button; with a pending review, Review
    /// publishes it. The text is the model's draft (written on every keystroke); a click shows its action at once.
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

            PullRequestAction? running = page.Busy.GetValueOrDefault(number);
            _revoke.Visibility = isReview && detail.ViewerApproved && Store.Offers(HostingCapabilities.Unapprove)
                && !detail.Layout.MergeBoxes ? Visibility.Visible : Visibility.Collapsed;
            PrUi.SetSpinner(_revokeSpinner, running is PullRequestAction.Unapprove);
            PrUi.SetTitle(_submit, isReview ? "Submit Review" : "Comment");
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
                : new PullRequestAction.Comment(body);
            _ = Page.Perform(action, _owner._number, _owner._session.PageHost);
        }
    }
}
