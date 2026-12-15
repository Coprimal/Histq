// An open issue in panel 2 (the layout's IHostedDetailView), laid out like the pull request detail, each part in its own
// card: the header (back, title, number, state pill, reload, Open on the host, "author opened this issue <date> · N
// comments"), a failed action's card, then the Conversation (the body and the comments in one page with its native
// views, PrTimelineSlots, as the pull request's) and the comment box in one scroll, and a side column with Close/Reopen
// (confirmed), the assignees, the labels and GitHub's issue side cards. Ported from IssueDetailView.swift at 76522de
// (IssueDetailView 642, IssueHeaderCard 680, IssueStatePill 803, IssueContent 822, IssueCommentCard 897, IssueSideColumn
// 955, IssueSkeleton 1155). Differences from the Mac:
// - The view is made once per layout and kept across issues (RepoLayoutView's CreateIssueView hook). It shows from the
//   click's frame: the header (the PRs tab row's title until the detail is in, skeleton lines for the rest, back at
//   once) over the content's skeleton, whose spinner fades in after SpinnerDelay (the Mac's PlaceholderCard); the
//   layout's card stays bare under these cards (cards per part, no panel container).
// - The side column is to the right of the Conversation in its own scroll (220 wide, 16 apart) while the content is at
//   least 560 wide, at the end of the Conversation's column otherwise (IssueContent.wideEnough; only the side cards
//   move, the page keeps its WebView2); the skeleton's side cards follow the same width.
// - GitLab's layout: the award bar first in the column (PrAwardBar, PrPageLayout.ReactionBar), the Activity's filter and
//   sort on the conversation card (PrActivityControls, PrPageLayout.IssueActivity), and the host's sidebar after the
//   Actions card (PrSideColumn.AddHostSidebar without its Reviewers part, PrPageLayout.Sidebar), its Edit menus adding
//   assignees and labels through the page.
// - Not here yet: the DEBUG launch actions (`-HistqIssueAction`, task 10.6's probes) and the UITiming lines.
// - Avatars are the login's initials; the assignees' and participants' get the account's real picture over them once
//   loaded as HostAvatars says (phase 18).
// - Every host string shown natively (title, logins, labels, milestone, type, fields, projects, relationships, errors)
//   goes through DisplayText.Sanitize. UI thread; actions go through the tab's IssueDetail with its PageHost (the write
//   runs off the UI thread).
using System.Globalization;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Shell;
using Histq.App.Shell.Dialogs;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Hosting
{
    /// <summary>
    /// The view of the tab's open issue (<see cref="RepoTabSession.IssueDetail"/>), made once per layout. It reads the
    /// page model on the UI thread at <see cref="Show"/> and every <see cref="Refresh"/>, and acts through
    /// <see cref="IssuePage.Perform(IssueAction, int, IPrPageHost)"/> with the session's
    /// <see cref="RepoTabSession.PageHost"/>: a click shows its action at once, the write runs off the UI thread.
    /// </summary>
    internal sealed class IssueDetailView : IHostedDetailView
    {
        private const string BackGlyph = "";
        private const string IssueGlyph = "";
        private const string ClosedGlyph = "";
        private const string ReloadGlyph = "";
        private const string BrowserGlyph = "";
        private const string WarningGlyph = "";
        private const string DismissGlyph = "";
        private const string CommentGlyph = "";
        private const string ActionsGlyph = "";
        private const string AssigneesGlyph = "";
        private const string LabelsGlyph = "";
        private const string TypeGlyph = "";
        private const string FieldsGlyph = "";
        private const string ProjectsGlyph = "";
        private const string MilestoneGlyph = "";
        private const string RelationshipsGlyph = "";
        private const string ParticipantsGlyph = "";
        private const string OpenOnHostGlyph = "";

        /// <summary>Narrower than this, the side cards go at the end of the Conversation's column
        /// (IssueContent.wideEnough).</summary>
        private const double WideEnough = 560;

        /// <summary>The side column's width and its gap from the Conversation (sideWidth, columnGap).</summary>
        private const double SideWidth = 220;
        private const double ColumnGap = 16;

        private readonly RepoTabSession _session;
        private readonly Grid _root;

        // The header card.
        private readonly TextBlock _title;
        private readonly Border _titleSkeleton;
        private readonly TextBlock _reference;
        private readonly StackPanel _trailing;
        private readonly Border _trailingSkeleton;
        private readonly Border _statePillHost;
        private readonly Button _reload;
        private readonly FontIcon _reloadIcon;
        private readonly ProgressRing _reloadSpinner;
        private readonly Button _open;
        private readonly Grid _sentenceHost;

        // The action error card.
        private readonly Border _errorCard;
        private readonly TextBlock _errorText;

        // The content.
        private readonly Grid _skeleton;
        private readonly FrameworkElement _skeletonSideNarrow;
        private readonly FrameworkElement _skeletonSideWide;
        private readonly ProgressRing _skeletonSpinner;
        private readonly DispatcherQueueTimer _spinnerTimer;
        private readonly Grid _loadedRow;
        private readonly ScrollViewer _scroll;
        private readonly TextBlock _conversationTitle;
        private readonly TextBlock _conversationCount;
        private readonly Border _conversationCard;
        private readonly PrTimelineSlots _page;
        private readonly PrAwardBar _awardBar;
        private readonly PrActivityControls _activity;
        private readonly CommentBox _comment;
        private readonly Border _sideSlot;
        private readonly Border _sideHost;
        private readonly Border _sideWide;
        private readonly StackPanel _side;
        private readonly Border _failedCard;
        private readonly TextBlock _failedText;

        private int? _number;
        private bool? _sideIsWide;
        private bool _released;
        private IssueDetail? _shown;
        private (IssueDetail Detail, IssueAction? Busy)? _sideOf;
        private IssueDetail? _sentenceOf;

        public IssueDetailView(RepoTabSession session)
        {
            _session = session;
            double spacing = PaletteResources.Double("CardSpacing");
            _root = new Grid { RowSpacing = spacing, Visibility = Visibility.Collapsed };
            // Not while a comment or the description is being edited: Esc is its editor's Cancel then (the Mac's back
            // button drops its Esc shortcut), so an Esc from a button of the page never closes the issue.
            _root.KeyDown += (_, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Escape && !_session.IssueDetail.EditingComments.IsEmpty)
                    e.Handled = true;
            };
            _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Header: back, the icon, the title and number, then the state pill, reload and Open on the host; the sentence.
            Button back = PrUi.IconButton(BackGlyph, "Back to the Graph (Esc)", "Back to the graph", size: 16);
            back.Click += (_, _) => _session.CloseHosted();
            var icon = new FontIcon { Glyph = IssueGlyph, FontSize = 14, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            _title = new TextBlock
            {
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
                IsTextSelectionEnabled = true,
            };
            _titleSkeleton = PrUi.SkeletonBar(180, 14);
            _reference = new TextBlock
            {
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _statePillHost = new Border { VerticalAlignment = VerticalAlignment.Center };
            _reloadIcon = new FontIcon { Glyph = ReloadGlyph, FontSize = 13, Opacity = 0.6 };
            _reloadSpinner = new ProgressRing { Width = 12, Height = 12, IsActive = false, Visibility = Visibility.Collapsed };
            var reloadContent = new Grid();
            reloadContent.Children.Add(_reloadIcon);
            reloadContent.Children.Add(_reloadSpinner);
            _reload = PrUi.CircleButton(reloadContent);
            _reload.Click += (_, _) => _ = _session.IssueDetail.Reload(_session.PageHost);
            _open = PrUi.CircleButton(new FontIcon { Glyph = BrowserGlyph, FontSize = 13, Opacity = 0.6 });
            _open.Click += (_, _) => OpenOnHost();
            _trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            _trailing.Children.Add(_statePillHost);
            _trailing.Children.Add(_reload);
            _trailing.Children.Add(_open);
            _trailingSkeleton = PrUi.SkeletonBar(56, 20);

            var top = new Grid { ColumnSpacing = 8, Height = 32 };
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            back.Margin = new Thickness(4, 0, 0, 0);
            top.Children.Add(back);
            Grid.SetColumn(icon, 1);
            top.Children.Add(icon);
            var titleCell = new Grid();
            titleCell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleCell.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleCell.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var titleHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
            titleHost.Children.Add(_title);
            titleHost.Children.Add(_titleSkeleton);
            titleCell.Children.Add(titleHost);
            _reference.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(_reference, 1);
            titleCell.Children.Add(_reference);
            // The title gives way first (an ellipsis), the number staying right after it.
            titleCell.SizeChanged += (_, e) =>
                _title.MaxWidth = Math.Max(0, e.NewSize.Width - _reference.ActualWidth - _reference.Margin.Left);
            _reference.SizeChanged += (_, _) =>
                _title.MaxWidth = Math.Max(0, titleCell.ActualWidth - _reference.ActualWidth - _reference.Margin.Left);
            Grid.SetColumn(titleCell, 2);
            top.Children.Add(titleCell);
            var trailingHost = new Grid { VerticalAlignment = VerticalAlignment.Center };
            trailingHost.Children.Add(_trailing);
            trailingHost.Children.Add(_trailingSkeleton);
            Grid.SetColumn(trailingHost, 3);
            top.Children.Add(trailingHost);

            _sentenceHost = new Grid { Margin = new Thickness(8, 0, 0, 2), MinHeight = 20 };
            var headerStack = new StackPanel { Spacing = 6 };
            headerStack.Children.Add(top);
            headerStack.Children.Add(_sentenceHost);
            _root.Children.Add(PrUi.Card(headerStack, new Thickness(8)));

            // A failed action, dismissable.
            _errorText = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center };
            Button dismiss = PrUi.IconButton(DismissGlyph, "Dismiss", "Dismiss the error");
            dismiss.Click += (_, _) =>
            {
                _session.IssueDetail.ActionError = null;
                Refresh();
            };
            _errorCard = PrUi.NoticeCard(WarningGlyph, PaletteResources.Brush("DiffRemovedSignBrush"), _errorText, dismiss);
            _errorCard.Visibility = Visibility.Collapsed;
            Grid.SetRow(_errorCard, 1);
            _root.Children.Add(_errorCard);

            // The content: the skeleton, the loaded conversation and side column, or the load's failure.
            var content = new Grid();
            _skeletonSpinner = new ProgressRing
            {
                Width = 24,
                Height = 24,
                IsActive = false,
                Opacity = 0,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
            };
            _skeleton = new Grid { IsHitTestVisible = false };
            (FrameworkElement skeletonContent, _skeletonSideNarrow, _skeletonSideWide) = Skeleton();
            _skeleton.Children.Add(skeletonContent);
            _skeleton.Children.Add(_skeletonSpinner);
            _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
            _spinnerTimer.IsRepeating = false;
            _spinnerTimer.Tick += (_, _) =>
            {
                if (_released || _skeleton.Visibility != Visibility.Visible)
                    return;
                _skeletonSpinner.IsActive = true;
                _skeletonSpinner.Opacity = 1;
            };

            // The column: the award bar (GitLab's), the Conversation, the comment box, then the side cards when narrow.
            var column = new StackPanel { Spacing = spacing };
            _awardBar = new PrAwardBar(ToggleItemReaction);
            column.Children.Add(_awardBar.Element);
            var layer = new HtmlSlotLayer();
            _page = new PrTimelineSlots(session, layer, Refresh, session.IssueDetail, ToggleItemReaction);
            _conversationTitle = PrUi.HeaderTitle("Conversation");
            _conversationCount = new TextBlock { FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            heading.Children.Add(_conversationTitle);
            heading.Children.Add(_conversationCount);
            _activity = new PrActivityControls(view =>
            {
                if (!_released)
                    _session.IssueDetail.SetActivity(view, _session.PageHost);
            });
            _conversationCard = PrUi.SectionCard(heading, PrUi.CommentsGlyph, _activity.Element, layer);
            column.Children.Add(_conversationCard);
            _comment = new CommentBox(this);
            column.Children.Add(PrUi.SectionCard(PrUi.HeaderTitle("Comment"), CommentGlyph, null, _comment.Element));
            _sideSlot = new Border { Visibility = Visibility.Collapsed };
            column.Children.Add(_sideSlot);
            _scroll = new ScrollViewer
            {
                Content = column,
                VerticalScrollMode = ScrollMode.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };

            // The row: the column, then the side column in its own scroll when the row is wide enough.
            _side = new StackPanel { Spacing = spacing };
            _sideWide = new Border();
            _sideHost = new Border
            {
                Width = SideWidth,
                Margin = new Thickness(ColumnGap, 0, 0, 0),
                Visibility = Visibility.Collapsed,
                Child = new ScrollViewer
                {
                    Content = _sideWide,
                    VerticalScrollMode = ScrollMode.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                    HorizontalScrollMode = ScrollMode.Disabled,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                },
            };
            Grid.SetColumn(_sideHost, 1);
            _loadedRow = new Grid();
            _loadedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _loadedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _loadedRow.Children.Add(_scroll);
            _loadedRow.Children.Add(_sideHost);
            // The row's own width (not the column's, which narrows when the side column shows).
            _loadedRow.SizeChanged += (_, e) => PlaceSide(e.NewSize.Width >= WideEnough);
            PlaceSide(wide: false);

            _failedText = new TextBlock { FontSize = 13, Opacity = 0.6, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            _failedCard = PrUi.SectionCard(PrUi.HeaderTitle("Issue"), WarningGlyph, null, _failedText);
            _failedCard.VerticalAlignment = VerticalAlignment.Top;
            content.Children.Add(_loadedRow);
            content.Children.Add(_skeleton);
            content.Children.Add(_failedCard);
            Grid.SetRow(content, 2);
            _root.Children.Add(content);
            ShowContent(_skeleton);
        }

        public FrameworkElement Element => _root;

        /// <summary>The content's skeleton shows (Loading), for the QA probes' placeholder check.</summary>
        internal bool ShowsPlaceholder => _skeleton.Visibility == Visibility.Visible;

        private IssuePage Page => _session.IssueDetail;

        /// <inheritdoc/>
        public void Show(int number)
        {
            if (_released)
                return;
            if (number != _number)
            {
                _shown = null;
                _sideOf = null;
                _sentenceOf = null;
                _comment.Reset();
                _scroll.ChangeView(null, 0, null, disableAnimation: true);
            }

            _number = number;
            RestartSpinner();
            Refresh();
        }

        /// <inheritdoc/>
        public void Refresh()
        {
            if (_released || _number is not { } number)
                return;
            IssuePage page = Page;
            Loadable<IssueDetail> state = page.State;
            IssueDetail? value = state.Value is { } loaded && loaded.Issue.Number == number ? loaded : null;
            HostingStore store = _session.Hosting;

            UpdateHeader(page, value, store, number);
            string? error = page.ActionError;
            _errorText.Text = error is null ? "" : DisplayText.Sanitize(error);
            _errorCard.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;

            switch (state.State)
            {
                case LoadableState.Loaded when value is not null:
                    StopSpinner();
                    ShowLoaded(page, value, number);
                    ShowContent(_loadedRow);
                    break;
                case LoadableState.Failed:
                    StopSpinner();
                    _failedText.Text = state.Message is { } message ? DisplayText.Sanitize(message) : "";
                    ShowContent(_failedCard);
                    break;
                default:
                    if (_skeleton.Visibility != Visibility.Visible)
                        RestartSpinner();
                    ShowContent(_skeleton);
                    break;
            }
        }

        /// <inheritdoc/>
        public void Hide() => StopSpinner();

        /// <inheritdoc/>
        public void Release()
        {
            _released = true;
            StopSpinner();
            _page.Close();
        }

        // Header

        private void UpdateHeader(IssuePage page, IssueDetail? value, HostingStore store, int number)
        {
            var item = new HostedItem.Issue(number);
            string? title = value?.Issue.Title ?? store.Row(item)?.Title;
            if (title is not null)
            {
                string shown = DisplayText.Sanitize(title);
                _title.Text = shown;
                ToolTipService.SetToolTip(_title, shown);
            }

            _title.Visibility = title is null ? Visibility.Collapsed : Visibility.Visible;
            _titleSkeleton.Visibility = title is null ? Visibility.Visible : Visibility.Collapsed;
            _reference.Text = "#" + number.ToString(CultureInfo.InvariantCulture);

            _trailing.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
            _trailingSkeleton.Visibility = value is null ? Visibility.Visible : Visibility.Collapsed;
            if (value is null)
            {
                _sentenceOf = null;
                _sentenceHost.Children.Clear();
                _sentenceHost.Children.Add(PrUi.SkeletonBar(260, 11));
                return;
            }

            _statePillHost.Child = value.Layout.IssueSentence == PrIssueSentence.OpenedThisIssue ? StatePill(value.IsOpen) : null;
            bool reloading = page.Reloading;
            _reloadIcon.Opacity = reloading ? 0 : 0.6;
            _reloadSpinner.IsActive = reloading;
            _reloadSpinner.Visibility = reloading ? Visibility.Visible : Visibility.Collapsed;
            _reload.IsEnabled = !reloading;
            ToolTipService.SetToolTip(_reload, "Reload the issue");
            AutomationProperties.SetName(_reload, reloading ? "Reloading the issue" : "Reload the issue");
            string openTitle = $"Open on {HostingStore.KindName(store.Kind)}";
            ToolTipService.SetToolTip(_open, openTitle);
            AutomationProperties.SetName(_open, openTitle);

            if (ReferenceEquals(_sentenceOf, value))
                return;
            _sentenceOf = value;
            _sentenceHost.Children.Clear();
            _sentenceHost.Children.Add(Sentence(value, page.DateFormat));
        }

        /// <summary>"reviewer opened this issue 2 days ago · 1 comment" (the absolute date as its tooltip); GitHub's with
        /// the state pill first; GitLab's "[Open] reviewer opened this issue 2 days ago", the rest secondary.</summary>
        private static FrameworkElement Sentence(IssueDetail value, string? dateFormat)
        {
            HostedIssue issue = value.Issue;
            var dates = new PrPageDates(value.Now, dateFormat);
            string date = issue.CreatedAt is { } created ? " " + dates.Relative(created) : "";
            int count = value.CommentCount;
            PrIssueSentence kind = value.Layout.IssueSentence;
            string rest = kind == PrIssueSentence.Created
                ? $"opened this issue{date}"
                : $"opened this issue{date} · {count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? "comment" : "comments")}";
            string login = DisplayText.Sanitize(issue.User?.Login ?? "ghost");
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Height = 20 };
            if (kind != PrIssueSentence.OpenedThisIssue)
                line.Children.Add(StatePill(value.IsOpen));
            var text = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            text.Children.Add(new TextBlock
            {
                Text = login,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                // The plain sentence is secondary throughout; GitLab's keeps the author primary.
                Opacity = kind == PrIssueSentence.Created ? 1 : 0.6,
                VerticalAlignment = VerticalAlignment.Center,
            });
            TextBlock tail = PrUi.Secondary(rest);
            tail.FontSize = 12;
            tail.TextTrimming = TextTrimming.CharacterEllipsis;
            text.Children.Add(tail);
            if (issue.CreatedAt is { } when)
                ToolTipService.SetToolTip(text, dates.Absolute(when));
            line.Children.Add(text);
            AutomationProperties.SetName(line, $"{login} {rest}");
            return line;
        }

        /// <summary>Open (green) or Closed (the brand blue: GitHub's done purple is not a palette color), as on GitHub
        /// (IssueStatePill).</summary>
        private static Border StatePill(bool isOpen)
        {
            (string state, string glyph, Brush fill, Brush text) = isOpen
                ? ("Open", IssueGlyph, new SolidColorBrush(PaletteResources.Color("DiffAddedFillColor")),
                    PaletteResources.Brush("DiffAddedSignBrush"))
                : ("Closed", ClosedGlyph, new SolidColorBrush(PaletteResources.Color("BrandAccentColor")),
                    (Brush)new SolidColorBrush(PaletteResources.Color("OnAccentColor")));
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            label.Children.Add(new FontIcon { Glyph = glyph, FontSize = 11, Foreground = text, VerticalAlignment = VerticalAlignment.Center });
            label.Children.Add(new TextBlock
            {
                Text = state,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = text,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var pill = new Border
            {
                Child = label,
                Height = 20,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(10),
                Background = fill,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(pill, $"State: {state}");
            return pill;
        }

        /// <summary>Open on the host: the issue's page, built by the client from its own host.</summary>
        private void OpenOnHost()
        {
            if (_number is { } number)
                BrowserLaunch.Open(_session.Hosting.WebUrl(new HostedWebTarget.Issue(number))?.AbsoluteUri);
        }

        // Content

        /// <summary>The loaded detail: a new one loads its page (a page whose HTML did not change stays as it is), the
        /// same one updates its views; then the comment box and the side column.</summary>
        private void ShowLoaded(IssuePage page, IssueDetail detail, int number)
        {
            PrItemReactions? items = detail.Layout.DescriptionReactions && detail.ReactionKinds.Count > 0
                ? new PrItemReactions(detail.ReactionKinds, detail.Issue.Reactions, page.IsBusy(number), "issue")
                : null;
            if (!ReferenceEquals(detail, _shown))
            {
                _shown = detail;
                string countText = detail.CommentCount.ToString(CultureInfo.InvariantCulture);
                _conversationTitle.Text = detail.Layout.IssueActivity?.Title ?? "Conversation";
                _conversationCount.Text = countText;
                AutomationProperties.SetName(_conversationCard, $"{_conversationTitle.Text} {countText}");
                _page.Show("issue-" + number.ToString(CultureInfo.InvariantCulture), detail.Timeline, number, items);
            }
            else
            {
                _page.Refresh(items);
            }

            _awardBar.Update(detail.Layout.ReactionBar ? detail.ReactionKinds : [], detail.Issue.Reactions, page.IsBusy(number),
                "issue");
            _activity.Update(detail.Layout.IssueActivity, page.ActivityView);
            _comment.Update(page, number);
            IssueAction? busy = page.Busy.GetValueOrDefault(number);
            if (_sideOf is { } side && ReferenceEquals(side.Detail, detail) && Equals(side.Busy, busy))
                return;
            _sideOf = (detail, busy);
            _side.Children.Clear();
            SideColumn(detail, number, busy);
        }

        /// <summary>The award bar's or the description row's click: the reaction shows at once, the write follows off the
        /// UI thread.</summary>
        private void ToggleItemReaction(string kind, bool add)
        {
            if (!_released && _number is { } number)
                _ = Page.Perform(new IssueAction.ItemReaction(kind, add), number, _session.PageHost);
        }

        /// <summary>The side column to the right of the Conversation (<paramref name="wide"/>) or at the end of its
        /// column; only the side cards move.</summary>
        private void PlaceSide(bool wide)
        {
            if (_sideIsWide == wide)
                return;
            _sideIsWide = wide;
            // Out of its old place first: an element has one parent.
            _sideWide.Child = null;
            _sideSlot.Child = null;
            if (wide)
                _sideWide.Child = _side;
            else
                _sideSlot.Child = _side;
            _sideHost.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
            _sideSlot.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
            _skeletonSideWide.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
            _skeletonSideNarrow.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowContent(FrameworkElement shown)
        {
            _skeleton.Visibility = shown == _skeleton ? Visibility.Visible : Visibility.Collapsed;
            _failedCard.Visibility = shown == _failedCard ? Visibility.Visible : Visibility.Collapsed;
            // The loaded row stays in the layout while hidden (a hidden WebView2 keeps its width and its page).
            bool loaded = shown == _loadedRow;
            _loadedRow.Opacity = loaded ? 1 : 0;
            _loadedRow.IsHitTestVisible = loaded;
            AutomationProperties.SetAccessibilityView(_loadedRow, loaded
                ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content
                : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        }

        private void RestartSpinner()
        {
            StopSpinner();
            _spinnerTimer.Start();
        }

        private void StopSpinner()
        {
            _spinnerTimer.Stop();
            _skeletonSpinner.IsActive = false;
            _skeletonSpinner.Opacity = 0;
        }

        // The side column

        /// <summary>The Actions card, then the assignees and the labels, each in its own card, and on GitHub's layout
        /// Type, Fields, Projects, Milestone, Relationships and Participants; on a layout with the host's sidebar
        /// (PrPageLayout.Sidebar, GitLab's), the Actions card then that sidebar (IssueSideColumn).</summary>
        private void SideColumn(IssueDetail detail, int number, IssueAction? busy)
        {
            HostingStore store = _session.Hosting;
            HostedIssue issue = detail.Issue;
            _side.Children.Add(ActionsCard(detail, busy));
            if (detail.Layout.Sidebar)
            {
                HostSidebar(detail, number, busy);
                return;
            }

            if (store.Offers(HostingCapabilities.Assignees))
            {
                IReadOnlyList<HostedUser> assignees = issue.Assignees ?? [];
                _side.Children.Add(PrSideCards.Card("Assignees", AssigneesGlyph, assignees.Count, assignees.Count == 0
                    ? PrSideCards.Empty("No one assigned")
                    : PrSideCards.People(assignees.Select(user => (user, (string?)null)), showsState: false,
                        HostAvatars.Of(store))));
            }

            if (store.Offers(HostingCapabilities.Labels))
            {
                IReadOnlyList<HostedLabel> labels = issue.Labels ?? [];
                _side.Children.Add(PrSideCards.Card("Labels", LabelsGlyph, labels.Count,
                    labels.Count == 0 ? PrSideCards.Empty("None yet") : PrSideCards.Labels(labels)));
            }

            if (!detail.Layout.GitHubSidebar)
                return;
            // GitHub's issue sidebar after Labels, in its order: Type, Fields, Projects (where the extras were read),
            // Milestone, Relationships, Participants (Development and Notifications stay on GitHub).
            if (detail.Extras is { } extras)
            {
                _side.Children.Add(PrSideCards.Card("Type", TypeGlyph, null, extras.Type is { } type
                    ? PrSideCards.Line(type, DisplayText.Sanitize(type))
                    : PrSideCards.Empty("No type")));
                if (extras.Fields.Count > 0)
                    _side.Children.Add(PrSideCards.Card("Fields", FieldsGlyph, null, Fields(extras.Fields)));
                _side.Children.Add(ProjectsCard(extras.Projects, extras.ProjectCount, number));
            }

            _side.Children.Add(PrSideCards.Card("Milestone", MilestoneGlyph, null, issue.Milestone is { } milestone
                ? PrSideCards.Line(milestone.Title, DisplayText.Sanitize(milestone.Title))
                : PrSideCards.Empty("No milestone")));
            if (detail.Extras is { } relations)
                _side.Children.Add(RelationshipsCard(relations));
            IReadOnlyList<HostedUser> participants = PrSideCards.Participants(new[] { issue.User }
                .Concat(issue.Assignees ?? []).Concat(detail.Comments.Select(comment => comment.User)));
            _side.Children.Add(PrSideCards.Card("Participants", ParticipantsGlyph, participants.Count,
                PrSideCards.Avatars(participants, withNames: false, HostAvatars.Of(_session.Hosting))));
        }

        /// <summary>The host's sidebar after the Actions card (Close/Reopen stays reachable), its Edit menus running the
        /// page's add-only actions; no Reviewers part: an issue has none (hostSidebar).</summary>
        private void HostSidebar(IssueDetail detail, int number, IssueAction? busy)
        {
            HostingStore store = _session.Hosting;
            HostedIssue issue = detail.Issue;
            PrSideColumn.Part? running = busy switch
            {
                IssueAction.AddAssignees => PrSideColumn.Part.Assignees,
                IssueAction.AddLabels => PrSideColumn.Part.Labels,
                _ => null,
            };
            IReadOnlyList<HostedUser> assignees = issue.Assignees ?? [];
            IReadOnlyList<HostedUser> participants = PrSideCards.Participants(new[] { issue.User }
                .Concat(assignees).Concat(detail.Comments.Select(comment => comment.User)));
            PrSideColumn.AddHostSidebar(_side, assignees, reviewers: null, approvalNote: null, issue.Labels ?? [],
                issue.Milestone, issue.TimeStats, participants, detail.Candidates, detail.LabelChoices, detail.Viewer,
                store.Offers(HostingCapabilities.Assignees), canReview: false, store.Offers(HostingCapabilities.Labels),
                running, busy is not null, edit =>
                {
                    IssueAction? action = edit switch
                    {
                        PrSidebarEdit.Assign assign => new IssueAction.AddAssignees([assign.User]),
                        PrSidebarEdit.Label label => new IssueAction.AddLabels([label.Name]),
                        _ => null,
                    };
                    if (action is not null && !_released)
                        _ = Page.Perform(action, number, _session.PageHost);
                }, HostAvatars.Of(_session.Hosting));
        }

        /// <summary>Close Issue or Reopen Issue (Reopen where the provider reopens), and the running action under
        /// it.</summary>
        private Border ActionsCard(IssueDetail detail, IssueAction? busy)
        {
            var body = new StackPanel { Spacing = 10 };
            if (detail.IsOpen || _session.Hosting.Offers(HostingCapabilities.Reopen))
            {
                bool open = !detail.IsOpen;
                Button setOpen = PrUi.TextButton(open ? "Reopen Issue" : "Close Issue");
                setOpen.HorizontalAlignment = HorizontalAlignment.Left;
                setOpen.IsEnabled = busy is null;
                int number = detail.Issue.Number;
                setOpen.Click += (_, _) => ConfirmSetOpen(number, open, setOpen.XamlRoot);
                body.Children.Add(setOpen);
            }

            if (busy is not null)
            {
                var running = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                ProgressRing spinner = PrUi.Spinner();
                running.Children.Add(spinner);
                PrUi.SetSpinner(spinner, true);
                TextBlock title = PrUi.Secondary(busy.ProgressTitle);
                title.FontSize = 12;
                running.Children.Add(title);
                body.Children.Add(running);
            }

            return PrSideCards.Card("Actions", ActionsGlyph, null, body);
        }

        /// <summary>Close (destructive) or Reopen, confirmed (confirmSetOpen), then written on the host off the UI
        /// thread.</summary>
        private async void ConfirmSetOpen(int number, bool open, XamlRoot? root)
        {
            try
            {
                if (_released || root is null)
                    return;
                string host = HostingStore.KindName(_session.Hosting.Kind);
                string reference = "#" + number.ToString(CultureInfo.InvariantCulture);
                (ConfirmChoice? choice, _) = await ConfirmDialog.ChooseAsync(
                    root,
                    new DialogText(open ? $"Reopen {reference}?" : $"Close {reference}?"),
                    new DialogText(open
                        ? $"The issue opens again on {host}."
                        : $"The issue closes on {host}; it can be reopened later."),
                    open ? "Reopen" : "Close Issue",
                    secondary: null, cancel: "Cancel", isDestructive: !open, asksAlways: false);
                if (choice != ConfirmChoice.Primary || _released)
                    return;
                _ = Page.Perform(new IssueAction.SetOpen(open), number, _session.PageHost);
            }
            catch (Exception error)
            {
                CrashLog.Recovered("IssueDetailView.ConfirmSetOpen", error);
            }
        }

        /// <summary>GitHub's Fields card: each field with its value ("Not set" without one).</summary>
        private static Grid Fields(IReadOnlyList<HostedIssueExtras.Field> fields)
        {
            var grid = new Grid { ColumnSpacing = 10, RowSpacing = 6 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int row = 0; row < fields.Count; row++)
            {
                HostedIssueExtras.Field field = fields[row];
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                TextBlock name = PrSideCards.Empty(DisplayText.Sanitize(field.Name));
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                Grid.SetRow(name, row);
                grid.Children.Add(name);
                string value = field.Value is { } set ? DisplayText.Sanitize(set) : "Not set";
                var shown = new TextBlock
                {
                    Text = value,
                    FontSize = 12,
                    Opacity = field.Value is null ? 0.4 : 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                };
                if (field.Value is not null)
                    ToolTipService.SetToolTip(shown, value);
                Grid.SetRow(shown, row);
                Grid.SetColumn(shown, 1);
                grid.Children.Add(shown);
            }

            return grid;
        }

        /// <summary>The Projects card (HostProjectsCard): the projects' titles, only their count when the token may not
        /// read them, and a button that opens the issue on the host, where projects are set.</summary>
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
                BrowserLaunch.Open(_session.Hosting.WebUrl(new HostedWebTarget.Issue(number))?.AbsoluteUri);
            return PrSideCards.Card("Projects", ProjectsGlyph, count ?? projects?.Count, content, open);
        }

        /// <summary>GitHub's Relationships card: the parent issue, the sub-issues done, and what blocks it or it blocks;
        /// "None yet" without any.</summary>
        private static Border RelationshipsCard(HostedIssueExtras extras)
        {
            var lines = new List<string>();
            if (extras.Parent is { } parent)
                lines.Add($"Parent: #{parent.Number.ToString(CultureInfo.InvariantCulture)} {DisplayText.Sanitize(parent.Title)}");
            if (extras.SubIssues > 0)
            {
                lines.Add($"Sub-issues: {extras.SubIssuesCompleted.ToString(CultureInfo.InvariantCulture)} of "
                    + $"{extras.SubIssues.ToString(CultureInfo.InvariantCulture)} done");
            }

            if (extras.BlockedBy > 0)
                lines.Add($"Blocked by {extras.BlockedBy.ToString(CultureInfo.InvariantCulture)}");
            if (extras.Blocking > 0)
                lines.Add($"Blocking {extras.Blocking.ToString(CultureInfo.InvariantCulture)}");
            FrameworkElement content;
            if (lines.Count == 0)
            {
                content = PrSideCards.Empty("None yet");
            }
            else
            {
                var list = new StackPanel { Spacing = 4 };
                foreach (string line in lines)
                {
                    list.Children.Add(new TextBlock
                    {
                        Text = line,
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        MaxLines = 2,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }

                content = list;
            }

            return PrSideCards.Card("Relationships", RelationshipsGlyph, null, content);
        }

        // The skeleton

        /// <summary>The loading detail in the loaded issue's arrangement (IssueSkeleton): the Conversation card's lines
        /// and the comment box under it, and the side column's Actions, Assignees and Labels cards, to the right
        /// (<c>Wide</c>) or at the end of the column (<c>Narrow</c>), one of them shown.</summary>
        private static (FrameworkElement Content, FrameworkElement Narrow, FrameworkElement Wide) Skeleton()
        {
            var column = new StackPanel { Spacing = PaletteResources.Double("CardSpacing") };
            var lines = new StackPanel { Spacing = 10 };
            var first = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            first.Children.Add(PrUi.SkeletonBar(20, 20));
            first.Children.Add(PrUi.SkeletonBar(120, 11));
            lines.Children.Add(first);
            foreach (double width in new[] { 420.0, 340.0, 250.0 })
                lines.Children.Add(PrUi.SkeletonBar(width, 11));
            column.Children.Add(PrUi.SectionCard(PrUi.HeaderTitle("Conversation"), PrUi.CommentsGlyph, null, lines));

            var comment = new StackPanel { Spacing = 8 };
            comment.Children.Add(new Border
            {
                Height = 64,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor")),
            });
            Border submit = PrUi.SkeletonBar(90, 24);
            submit.HorizontalAlignment = HorizontalAlignment.Right;
            comment.Children.Add(submit);
            column.Children.Add(PrUi.SectionCard(PrUi.HeaderTitle("Comment"), CommentGlyph, null, comment));

            StackPanel narrow = SkeletonSideCards();
            column.Children.Add(narrow);
            StackPanel wide = SkeletonSideCards();
            wide.Width = SideWidth;
            wide.Margin = new Thickness(ColumnGap, 0, 0, 0);
            wide.VerticalAlignment = VerticalAlignment.Top;
            wide.Visibility = Visibility.Collapsed;
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.Children.Add(column);
            Grid.SetColumn(wide, 1);
            content.Children.Add(wide);
            return (content, narrow, wide);
        }

        /// <summary>The side column's loading cards (IssueSkeleton.sideCards): Actions, Assignees and Labels, each two
        /// lines.</summary>
        private static StackPanel SkeletonSideCards()
        {
            var cards = new StackPanel { Spacing = PaletteResources.Double("CardSpacing") };
            foreach (string title in new[] { "Actions", "Assignees", "Labels" })
            {
                var lines = new StackPanel { Spacing = 8 };
                lines.Children.Add(PrUi.SkeletonBar(140, 11));
                lines.Children.Add(PrUi.SkeletonBar(90, 11));
                cards.Children.Add(PrUi.SectionCard(PrUi.HeaderTitle(title), null, null, lines));
            }

            return cards;
        }

        /// <summary>
        /// The comment box (IssueCommentCard): the text is the model's draft (written on every keystroke), Comment sends
        /// it (shown at once at the end of the page, the box cleared), off while an action runs or the text is empty; a
        /// Quote reply into the box gives it the focus.
        /// </summary>
        private sealed class CommentBox
        {
            private readonly IssueDetailView _owner;
            private readonly StackPanel _root;
            private readonly TextBox _box;
            private readonly Button _submit;
            private readonly ProgressRing _submitSpinner;

            /// <summary>The text the box last wrote to the model's draft (null: none yet): the draft goes into the box
            /// only when it differs (a quote, a sent comment), never over a keystroke whose TextChanged is still to
            /// come.</summary>
            private string? _written;

            public CommentBox(IssueDetailView owner)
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
                    _owner.Page.Draft = _written;
                    UpdateButton();
                };
                _submitSpinner = PrUi.Spinner();
                _submit = PrUi.TextButton("Comment", prominent: true, spinner: _submitSpinner);
                _submit.HorizontalAlignment = HorizontalAlignment.Right;
                _submit.IsEnabled = false;
                _submit.Click += (_, _) => Submit();
                _root = new StackPanel { Spacing = 8 };
                _root.Children.Add(_box);
                _root.Children.Add(_submit);
            }

            public FrameworkElement Element => _root;

            /// <summary>Another issue opens: the box takes its draft at the next update.</summary>
            public void Reset() => _written = null;

            public void Update(IssuePage page, int number)
            {
                string draft = page.Draft;
                if (!string.Equals(_written, draft, StringComparison.Ordinal))
                {
                    _written = draft;
                    _box.Text = draft;
                    _box.SelectionStart = _box.Text.Length;
                }

                PrUi.SetSpinner(_submitSpinner, page.Busy.GetValueOrDefault(number) is IssueAction.Comment);
                UpdateButton();
                if (string.Equals(page.QuoteFocus, new PrQuoteTarget.Composer().FocusKey, StringComparison.Ordinal))
                {
                    page.QuoteFocus = null;
                    _box.DispatcherQueue.TryEnqueue(() => _box.Focus(FocusState.Programmatic));
                }
            }

            private string Text => PrUi.BoxText(_box).Trim();

            private void UpdateButton() => _submit.IsEnabled = _owner.Page.Running is null && Text.Length > 0;

            private void Submit()
            {
                IssuePage page = _owner.Page;
                string body = Text;
                if (page.Running is not null || body.Length == 0 || page.Number is not { } number)
                    return;
                _ = page.Perform(new IssueAction.Comment(body), number, _owner._session.PageHost);
            }
        }
    }
}

namespace Histq.App.Repo
{
    public sealed partial class RepoLayoutView
    {
        /// <summary>Task 10.1's issue view, made once per layout (the hook RepoLayoutView declares).</summary>
        partial void CreateIssueView(ref IHostedDetailView? view) => view = new Hosting.IssueDetailView(_session);
    }
}
