// An open pull request in panel 2 (the layout's IHostedDetailView): the header card, the tabs row, a failed action's
// card, the pending review's card, then the selected tab. Ported from PRDetailView.swift at 76522de (PRDetailView
// 2659, PRHeaderCard 2706, PRTabsRow 3092, PRReloadButton 3323, PRStatePill 3347, PRActionErrorCard 3374,
// PRPendingReviewCard 3405, PRContent 3460, PRSkeleton 7048); the merge box and the header review buttons are in
// PrMergeColumn.cs. Differences from the Mac:
// - The view is made once per layout and kept across pull requests (RepoLayoutView's CreatePullRequestView hook). It
//   shows from the click's frame: the header (the PRs tab row's title until the detail is in, skeleton lines for the
//   rest, back at once) and the tabs over the content's skeleton, whose spinner fades in after SpinnerDelay (the Mac's
//   PlaceholderCard); the layout's card stays bare under these cards (cards per part, no panel container).
// - The Conversation (PrConversationTab), Commits (PrCommitsTab), Files changed (PrFilesTab) and Checks (PrChecksTab)
//   tabs have their content. A tab's click shows its content (or its part's loading card) in the click's own call.
//   The Conversation holds the merge box (PrMergeBox, updated with it, its other buttons PrActionsCard's); the header
//   holds Bitbucket's review buttons (PrHeaderReviewButtons) after the state pill. The side column (PrSideColumn) is to
//   the right of the Conversation in its own scroll (220 wide, 16 apart) while the Conversation's row is at least 560
//   wide, at the end of the Conversation's column otherwise (PRConversationTab's wideEnough; only the side cards move,
//   the pages keep their WebView2s); the loading skeleton's side cards follow the same width.
// - The header's AI menu (aiMenu 2825-2844 and RepoMenus.aiPullRequest, GraphMenus.swift 1704-1709 at d4ecc67; M11 task
//   13.1) is an AIHookButton "AI" after the review buttons whose click opens Explain and Add to AI Chat (GraphMenus.AIMenu's
//   items); the pull request's reference (RepoTabSession.PullRequestReference: number, title, description, branches) is
//   built at the click, and its text reaches the model only in data blocks. Summarize is the chat's own quick action
//   on that reference. Windows: the button is off with the set-up hint until a provider is set up (the Mac's menu keeps
//   Add to AI Chat on), and hidden while Show AI features is off, as on the Mac.
// - The sentence under the title is GitHub's and the default's ("wants to merge", the state first or not), GitLab's
//   ("[Open] stub requested to merge [feature] [copy] into [main] 1 week ago", requestedSummary 2901) or Bitbucket's
//   ("[avatar] stub [feature] -> [main] [Open] · Created 1 week ago · Last updated 2 days ago", bitbucketSummary 2951,
//   Cloud and Data Center) or Azure DevOps's ("[Active] [avatar] stub proposes to merge [feature] [copy] into [main]
//   1/3 comments resolved", azureSummary 2998, the state pill in Azure's words).
// - Every host string shown natively (title, logins, branches, errors) goes through DisplayText.Sanitize. UI thread.
using System.Globalization;
using Histq.App.Graph;
using Histq.App.Repo;
using Histq.App.Settings;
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
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace Histq.App.Hosting
{
    /// <summary>
    /// The view of the tab's open pull request (<see cref="RepoTabSession.PullDetail"/>), made once per layout. It reads
    /// the page model on the UI thread at <see cref="Show"/> and every <see cref="Refresh"/>, and acts through
    /// <see cref="PullRequestPage.Perform(PullRequestAction, int, IPrPageHost, Action?)"/> with the session's
    /// <see cref="RepoTabSession.PageHost"/>: a click shows its action at once, the write runs off the UI thread.
    /// </summary>
    internal sealed class PrDetailView : IHostedDetailView
    {
        private const string BackGlyph = "";
        private const string ReloadGlyph = "";
        private const string BrowserGlyph = "";
        private const string WarningGlyph = "";
        private const string DismissGlyph = "";
        private const string PendingGlyph = "";
        private const string CopyGlyph = "\uE8C8";
        private const string IntoGlyph = "\uE72A";

        /// <summary>Narrower than this, Open on the host shows its icon only and the sentence takes two lines.</summary>
        private const double NarrowWidth = 480;

        /// <summary>Narrower than this, the side cards go at the end of the Conversation's column
        /// (PRConversationTab.wideEnough).</summary>
        private const double WideEnough = 560;

        /// <summary>The side column's width and its gap from the Conversation (sideWidth, columnGap).</summary>
        private const double SideWidth = 220;
        private const double ColumnGap = 16;

        private readonly RepoTabSession _session;
        private readonly Grid _root;

        // The header card.
        private readonly Border _header;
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
        private readonly AI.AIHookButton _aiMenu;
        private readonly Grid _sentenceHost;

        // The tabs row.
        private readonly Border _tabsTrack;
        private readonly StackPanel _tabsPanel;
        private readonly Dictionary<PrTab, ToggleButton> _tabs = [];
        private IReadOnlyList<PrTab>? _tabsOf;

        // The action error and pending review cards.
        private readonly Border _errorCard;
        private readonly TextBlock _errorText;
        private readonly Border _pendingCard;
        private readonly TextBlock _pendingText;
        private readonly Button _discard;
        private readonly ProgressRing _discardSpinner;
        private readonly Button _finish;
        private readonly ProgressRing _finishSpinner;

        // The content.
        private readonly Grid _content;
        private readonly Grid _skeleton;
        private readonly FrameworkElement _skeletonSideNarrow;
        private readonly FrameworkElement _skeletonSideWide;
        private readonly ProgressRing _skeletonSpinner;
        private readonly DispatcherQueueTimer _spinnerTimer;

        /// <summary>Files changed's lines follow the code font size live (<see cref="WindowManager.PreferenceChanged"/>,
        /// on the write worker; View › Zoom, M11 task 8.5), until <see cref="Release"/>.</summary>
        private readonly Preferences _preferences;
        private readonly Action<PrefKey> _onPreference;
        private readonly DispatcherQueue _dispatcher;
        private readonly PrHeaderReviewButtons _reviewButtons;
        private readonly PrMergeBox _merge;
        private readonly PrConversationTab _conversation;
        private readonly Grid _conversationRow;
        private readonly Border _sideHost;
        private readonly Border _sideWide;
        private readonly PrSideColumn _side;
        private readonly PrActionsCard _actions;
        private readonly PrCommitsTab _commits;
        private readonly PrChecksTab _checks;
        private readonly PrFilesTab _files;
        private readonly Border _failedCard;
        private readonly TextBlock _failedTitle;
        private readonly TextBlock _failedText;

        private int? _number;
        private bool _narrow;
        private bool? _sideIsWide;
        private bool _released;
        private PullRequestDetail? _sentenceOf;
        private bool _sentenceNarrow;

        /// <summary>The pull request the header's AI menu acts on (the shown detail's); null while none is loaded.</summary>
        private HostedPullRequest? _aiPull;

        /// <param name="selectCommit">Selects a commit's graph row by its SHA as a click does (the Commits tab's row
        /// click); false when the graph has no row for it.</param>
        /// <param name="codeFontSize">The code font size of Files changed's lines (codeFontSize).</param>
        /// <param name="manager">The windows' manager (Checkout Locally's AutoStash preference and prompt).</param>
        public PrDetailView(
            RepoTabSession session, WindowManager manager, Func<string, bool> selectCommit, double codeFontSize)
        {
            _session = session;
            _preferences = manager.Preferences;
            _dispatcher = DispatcherQueue.GetForCurrentThread();
            double spacing = PaletteResources.Double("CardSpacing");
            _root = new Grid { RowSpacing = spacing, Visibility = Visibility.Collapsed };
            // Not while a comment or the description is being edited: Esc is its editor's Cancel then (the Mac's back
            // button drops its Esc shortcut), so an Esc from a button of the page never closes the pull request.
            _root.KeyDown += (_, e) =>
            {
                if (e.Key == Windows.System.VirtualKey.Escape && !_session.PullDetail.EditingComments.IsEmpty)
                    e.Handled = true;
            };
            for (int row = 0; row < 4; row++)
                _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Header: back, the icon, the title and number, then the state pill, reload and Open on the host; the sentence.
            var back = PrUi.IconButton(BackGlyph, "Back to the Graph (Esc)", "Back to the graph", size: 16);
            back.Click += (_, _) => _session.CloseHosted();
            var icon = new FontIcon
            {
                Glyph = PrListSection.PullRequestGlyph,
                FontSize = 14,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Center,
            };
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
            _reload.Click += (_, _) => _ = _session.PullDetail.Reload(_session.PageHost);
            _open = PrUi.TextButton("");
            _open.Click += (_, _) => OpenOnHost();
            _trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            _reviewButtons = new PrHeaderReviewButtons(session);
            _aiMenu = new AI.AIHookButton("AI", "", "pr-ai-menu", ShowAIMenu, AI.AIHookButton.SparklesGlyph);
            _trailing.Children.Add(_statePillHost);
            _trailing.Children.Add(_reviewButtons.Element);
            _trailing.Children.Add(_aiMenu);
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

            _sentenceHost = new Grid { Margin = new Thickness(8, 0, 0, 0), MinHeight = 20 };
            var headerStack = new StackPanel { Spacing = 6 };
            headerStack.Children.Add(top);
            headerStack.Children.Add(_sentenceHost);
            _header = PrUi.Card(headerStack, new Thickness(8));
            _header.SizeChanged += (_, e) =>
            {
                bool narrow = e.NewSize.Width < NarrowWidth;
                if (narrow == _narrow)
                    return;
                _narrow = narrow;
                Refresh();
            };
            _root.Children.Add(_header);

            // Tabs row: the track alone, standing on the panel as a card does; scrolled sideways when narrower.
            _tabsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            _tabsTrack = PrUi.CapsuleTrack(_tabsPanel, card: true);
            var tabsScroll = new ScrollViewer
            {
                Content = _tabsTrack,
                HorizontalScrollMode = ScrollMode.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                VerticalScrollMode = ScrollMode.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            Grid.SetRow(tabsScroll, 1);
            _root.Children.Add(tabsScroll);

            // A failed action, dismissable.
            _errorText = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center };
            var dismiss = PrUi.IconButton(DismissGlyph, "Dismiss", "Dismiss the error");
            dismiss.Click += (_, _) =>
            {
                _session.PullDetail.ActionError = null;
                Refresh();
            };
            _errorCard = PrUi.NoticeCard(WarningGlyph, PaletteResources.Brush("DiffRemovedSignBrush"), _errorText, dismiss);
            _errorCard.Visibility = Visibility.Collapsed;
            Grid.SetRow(_errorCard, 2);
            _root.Children.Add(_errorCard);

            // The viewer's pending review: Discard (asks first) and Finish your review.
            _pendingText = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            _discardSpinner = PrUi.Spinner();
            _discard = PrUi.TextButton("Discard", spinner: _discardSpinner);
            ToolTipService.SetToolTip(_discard, "Delete your pending comments");
            _discard.Click += (_, _) => DiscardPending();
            _finishSpinner = PrUi.Spinner();
            _finish = PrUi.TextButton("Finish your review", prominent: true, spinner: _finishSpinner);
            ToolTipService.SetToolTip(_finish, "Submit your pending comments as one review");
            _finish.Click += (_, _) => _session.PullDetail.FinishReview();
            var pendingButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            pendingButtons.Children.Add(_discard);
            pendingButtons.Children.Add(_finish);
            _pendingCard = PrUi.NoticeCard(
                PendingGlyph, new SolidColorBrush(PaletteResources.Color("ConflictToneColor")), _pendingText, pendingButtons);
            _pendingCard.Visibility = Visibility.Collapsed;
            Grid.SetRow(_pendingCard, 3);
            _root.Children.Add(_pendingCard);

            // The content: the skeleton, the Conversation, another tab's card, or the load's failure.
            _content = new Grid();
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
            _merge = new PrMergeBox(session, SelectTab);
            _actions = new PrActionsCard(session, manager, _merge, Refresh);
            _conversation = new PrConversationTab(session, Refresh, _merge.Element);
            _side = new PrSideColumn(session);
            // The Conversation's row: the column, then the side column in its own scroll when the row is wide enough.
            _conversationRow = new Grid();
            _conversationRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _conversationRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _conversationRow.Children.Add(_conversation.Element);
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
            _conversationRow.Children.Add(_sideHost);
            // The row's own width (not the column's, which narrows when the side column shows).
            _conversationRow.SizeChanged += (_, e) => PlaceSide(e.NewSize.Width >= WideEnough);
            PlaceSide(wide: false);
            _commits = new PrCommitsTab(session, selectCommit);
            _checks = new PrChecksTab(session);
            _files = new PrFilesTab(session, Refresh, codeFontSize);
            _onPreference = OnPreferenceChanged;
            WindowManager.PreferenceChanged += _onPreference;
            _failedTitle = new TextBlock { FontSize = 13, FontWeight = FontWeights.SemiBold };
            _failedText = new TextBlock { FontSize = 13, Opacity = 0.6, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            _failedCard = PrUi.SectionCard(_failedTitle, WarningGlyph, null, _failedText);
            _failedCard.VerticalAlignment = VerticalAlignment.Top;
            _content.Children.Add(_conversationRow);
            _content.Children.Add(_commits.Element);
            _content.Children.Add(_checks.Element);
            _content.Children.Add(_files.Element);
            _content.Children.Add(_skeleton);
            _content.Children.Add(_failedCard);
            Grid.SetRow(_content, 4);
            _root.Children.Add(_content);
            ShowContent(_skeleton);
        }

        public FrameworkElement Element => _root;

        /// <summary>The content's skeleton shows (Loading), for the QA probes' placeholder check.</summary>
        internal bool ShowsPlaceholder => _skeleton.Visibility == Visibility.Visible;

        /// <inheritdoc/>
        public void Show(int number)
        {
            if (_released)
                return;
            bool another = number != _number;
            _number = number;
            if (another)
            {
                _sentenceOf = null;
                _merge.Reset();
                _actions.Reset();
                _side.Reset();
                _conversation.Reset();
                _commits.Reset();
                _checks.Reset();
                _files.Reset();
            }

            RestartSpinner();
            Refresh();
        }

        /// <inheritdoc/>
        public void Refresh()
        {
            if (_released || _number is not { } number)
                return;
            PullRequestPage page = _session.PullDetail;
            Loadable<PullRequestDetail> state = page.State;
            PullRequestDetail? value = state.Value is { } loaded && loaded.Pull.Number == number ? loaded : null;
            HostingStore store = _session.Hosting;
            HostingKind kind = store.Kind;
            PrPageLayout layout = PrPageLayout.For(kind);

            UpdateHeader(page, value, store, kind, layout, number);
            UpdateTabs(page, value, layout);
            UpdateCards(page, value, number);

            switch (state.State)
            {
                case LoadableState.Loaded when value is not null:
                    StopSpinner();
                    switch (page.Tab)
                    {
                        case PrTab.Conversation:
                            // The other buttons first: the merge box arranges its row with them.
                            _actions.Show(value, number);
                            _merge.Show(value, number);
                            _conversation.Show(value, number);
                            _side.Show(value, number);
                            ShowContent(_conversationRow);
                            break;
                        case PrTab.Commits:
                            _commits.Show(value);
                            ShowContent(_commits.Element);
                            break;
                        case PrTab.Checks:
                            _checks.Show(value);
                            ShowContent(_checks.Element);
                            break;
                        default:
                            _files.Show(value);
                            ShowContent(_files.Element);
                            break;
                    }

                    break;
                case LoadableState.Failed:
                    StopSpinner();
                    _failedTitle.Text = kind.PullRequestNoun;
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
        public void Hide()
        {
            StopSpinner();
        }

        // The header's AI menu

        /// <summary>The AI button's click: Explain and Add to AI Chat on the shown pull request, in a menu under the
        /// button (aiMenu); nothing while no detail is loaded or AI features are hidden.</summary>
        private void ShowAIMenu()
        {
            if (_released || _aiPull is not { } pull)
                return;
            var menu = new MenuFlyout();
            var actions = new Shell.Tabs.TabContextMenu.MenuActions(menu);
            foreach (MenuFlyoutItemBase item in AIMenuItems(AIPullRequest(pull), actions))
                menu.Items.Add(item);
            if (menu.Items.Count > 0)
                menu.ShowAt(_aiMenu);
        }

        /// <summary>The pull request's AI target (RepoMenus.aiPullRequest): its reference is built at the click.</summary>
        private GraphMenus.AITarget AIPullRequest(HostedPullRequest pull) =>
            new("Pull Request",
                () => _session.ExplainInChat([_session.PullRequestReference(pull)]),
                () => _session.AddToAIChat([_session.PullRequestReference(pull)]));

        /// <summary>The "AI" submenu's items of <paramref name="target"/> (Explain, Add to AI Chat), taken out of the
        /// submenu GraphMenus.AIMenu makes, as the Mac's header menu shows <c>ai.children</c>.</summary>
        private static List<MenuFlyoutItemBase> AIMenuItems(
            GraphMenus.AITarget target, Shell.Tabs.TabContextMenu.MenuActions actions)
        {
            if (GraphMenus.AIMenu([target], actions).OfType<MenuFlyoutSubItem>().FirstOrDefault() is not { } submenu)
                return [];
            List<MenuFlyoutItemBase> items = [.. submenu.Items];
            submenu.Items.Clear();
            return items;
        }

#if HISTQ_QA
        /// <summary>QA (<c>-HistqAI pr-explain</c>): the header's AI menu as its click builds it (each item's title and
        /// whether it is on), then its Explain run as the item runs it when it is on. Null while no detail is loaded or the
        /// button is not drawn.</summary>
        internal (IReadOnlyList<(string Title, bool Enabled)> Items, bool Explained)? QaAIMenuExplain()
        {
            if (_released || _aiPull is not { } pull || _aiMenu.Visibility != Visibility.Visible)
                return null;
            GraphMenus.AITarget target = AIPullRequest(pull);
            List<MenuFlyoutItemBase> built = AIMenuItems(target, new Shell.Tabs.TabContextMenu.MenuActions(new MenuFlyout()));
            List<(string Title, bool Enabled)> items =
                [.. built.OfType<MenuFlyoutItem>().Select(item => (item.Text, item.IsEnabled))];
            bool explain = items.Any(item => item is { Title: "Explain", Enabled: true });
            if (explain)
                target.Explain();
            return (items, explain);
        }

        /// <summary>QA: whether the header's AI button is drawn and on (its own reason and the set-up hint).</summary>
        internal bool QaAIMenuEnabled => _aiMenu.Visibility == Visibility.Visible && _aiMenu.Reason is null;
#endif

        /// <summary>The code font size changed (write worker): Files changed's lines take it on the UI thread.</summary>
        private void OnPreferenceChanged(PrefKey key)
        {
            if (_released || key != PrefKey.CodeFontSize)
                return;
            double size = _preferences.Get<double>(PrefKey.CodeFontSize);
            _dispatcher.TryEnqueue(() =>
            {
                if (!_released)
                    _files.CodeFontSize = size;
            });
        }

        /// <inheritdoc/>
        public void Release()
        {
            _released = true;
            WindowManager.PreferenceChanged -= _onPreference;
            _aiMenu.Release();
            StopSpinner();
            _merge.Release();
            _actions.Release();
            _side.Release();
            _conversation.Release();
            _commits.Release();
            _checks.Release();
            _files.Release();
        }

        // Header

        private void UpdateHeader(
            PullRequestPage page, PullRequestDetail? value, HostingStore store, HostingKind kind, PrPageLayout layout,
            int number)
        {
            string? title = value?.Pull.Title ?? store.Row(new HostedItem.PullRequest(number))?.Title;
            if (title is not null)
            {
                string shown = DisplayText.Sanitize(title);
                _title.Text = shown;
                ToolTipService.SetToolTip(_title, shown);
            }

            _title.Visibility = title is null ? Visibility.Collapsed : Visibility.Visible;
            _titleSkeleton.Visibility = title is null ? Visibility.Visible : Visibility.Collapsed;
            _reference.Text = kind.Reference(new HostedItem.PullRequest(number));

            _trailing.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
            _trailingSkeleton.Visibility = value is null ? Visibility.Visible : Visibility.Collapsed;
            if (value is not null)
            {
                _statePillHost.Child = layout.MergeSentence == PrMergeSentence.WantsToMerge ? PrUi.StatePill(value) : null;
                _reviewButtons.Update(value, layout.ReviewButtonsInHeader && value.IsOpen);
                _aiPull = value.Pull;
                _aiMenu.Help = $"Explain the {kind.PullRequestNoun.ToLowerInvariant()} or add it to the AI chat";
                bool reloading = page.Reloading;
                string noun = kind.PullRequestNoun.ToLowerInvariant();
                _reloadIcon.Opacity = reloading ? 0 : 0.6;
                _reloadSpinner.IsActive = reloading;
                _reloadSpinner.Visibility = reloading ? Visibility.Visible : Visibility.Collapsed;
                _reload.IsEnabled = !reloading;
                ToolTipService.SetToolTip(_reload, $"Reload the {noun}");
                AutomationProperties.SetName(_reload, reloading ? $"Reloading the {noun}" : $"Reload the {noun}");
                string openTitle = $"Open on {HostingStore.KindName(kind)}";
                if (_narrow)
                {
                    _open.Content = new FontIcon { Glyph = BrowserGlyph, FontSize = 13, Opacity = 0.6 };
                    ToolTipService.SetToolTip(_open, openTitle);
                }
                else
                {
                    var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    label.Children.Add(new FontIcon { Glyph = BrowserGlyph, FontSize = 12 });
                    label.Children.Add(new TextBlock { Text = openTitle });
                    _open.Content = label;
                    ToolTipService.SetToolTip(_open, $"Open the {noun} in the browser");
                }

                AutomationProperties.SetName(_open, openTitle);
            }

            if (value is null)
            {
                _aiPull = null;
                _sentenceOf = null;
                _sentenceHost.Children.Clear();
                _sentenceHost.Children.Add(PrUi.SkeletonBar(260, 12));
                return;
            }

            if (ReferenceEquals(_sentenceOf, value) && _sentenceNarrow == _narrow)
                return;
            _sentenceOf = value;
            _sentenceNarrow = _narrow;
            _sentenceHost.Children.Clear();
            _sentenceHost.Children.Add(Sentence(value, kind, layout));
        }

        /// <summary>"[Open] stub wants to merge 2 commits into [main] from [stub:feature]" (merged: "merged"; closed:
        /// "wanted to merge"), GitHub's with the state first; GitLab's "requested to merge" (<see cref="RequestedSentence"/>);
        /// on two lines before "into" in a narrow card.</summary>
        private FrameworkElement Sentence(PullRequestDetail value, HostingKind kind, PrPageLayout layout)
        {
            if (layout.MergeSentence == PrMergeSentence.RequestedToMerge)
                return RequestedSentence(value, kind);
            if (layout.MergeSentence == PrMergeSentence.Bitbucket)
                return BitbucketSentence(value, kind);
            if (layout.MergeSentence == PrMergeSentence.AzureDevOps)
                return AzureSentence(value, kind, layout);
            bool stateFirst = layout.MergeSentence == PrMergeSentence.StateFirst;
            HostedPullRequest pull = value.Pull;
            int count = pull.Commits ?? value.Commits.Value?.Count ?? 0;
            string verb = value.IsMerged ? "merged" : value.IsOpen ? "wants to merge" : "wanted to merge";
            string actor = stateFirst && value.IsMerged ? pull.MergedBy?.Login ?? pull.User?.Login ?? "ghost"
                : pull.User?.Login ?? "ghost";
            DateTimeOffset? mergedWhen = stateFirst && value.IsMerged ? pull.MergedAt : null;

            var first = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Height = 20 };
            if (stateFirst)
                first.Children.Add(PrUi.StatePill(value));
            first.Children.Add(new TextBlock
            {
                Text = DisplayText.Sanitize(actor),
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            first.Children.Add(PrUi.Secondary($"{verb} {count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? "commit" : "commits")}"));

            var second = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Height = 20 };
            second.Children.Add(PrUi.Secondary("into"));
            second.Children.Add(PrUi.BranchChip(pull.Base.Ref));
            second.Children.Add(PrUi.Secondary("from"));
            second.Children.Add(PrUi.BranchChip(HeadName(pull, kind)));
            if (mergedWhen is { } when)
            {
                var dates = new PrPageDates(value.Now, _session.PullDetail.DateFormat);
                TextBlock time = PrUi.Secondary(dates.Relative(when));
                ToolTipService.SetToolTip(time, dates.Absolute(when));
                second.Children.Add(time);
            }

            var sentence = new StackPanel
            {
                Orientation = _narrow ? Orientation.Vertical : Orientation.Horizontal,
                Spacing = 6,
            };
            sentence.Children.Add(first);
            sentence.Children.Add(second);
            AutomationProperties.SetName(sentence, string.Join(" ", new[]
            {
                DisplayText.Sanitize(actor), $"{verb} {count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? "commit" : "commits")}",
                "into", DisplayText.Sanitize(pull.Base.Ref), "from", DisplayText.Sanitize(HeadName(pull, kind)),
            }));
            return sentence;
        }

        /// <summary>GitLab's "[Open] stub requested to merge [feature] [copy] into [main] 1 week ago" (whatever the state, as
        /// GitLab writes it), on one line, or on two before "into" in a narrow card; the copy button puts the source
        /// branch's name on the clipboard; the time is the creation's, relative, the absolute date in the tooltip
        /// (requestedSummary).</summary>
        private FrameworkElement RequestedSentence(PullRequestDetail value, HostingKind kind)
        {
            HostedPullRequest pull = value.Pull;
            string actor = DisplayText.Sanitize(pull.User?.Login ?? "ghost");
            var first = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Height = 20 };
            first.Children.Add(PrUi.StatePill(value));
            first.Children.Add(new TextBlock
            {
                Text = actor,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            first.Children.Add(PrUi.Secondary("requested to merge"));
            first.Children.Add(PrUi.BranchChip(HeadName(pull, kind)));
            Button copy = PrUi.IconButton(CopyGlyph, "Copy branch name", "Copy branch name", size: 11);
            string head = pull.Head.Ref;
            copy.Click += (_, _) => PrUi.Copy(head);
            first.Children.Add(copy);

            var second = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Height = 20 };
            second.Children.Add(PrUi.Secondary("into"));
            second.Children.Add(PrUi.BranchChip(pull.Base.Ref));
            string created = "";
            if (pull.CreatedAt is { } date)
            {
                var dates = new PrPageDates(value.Now, _session.PullDetail.DateFormat);
                created = dates.Relative(date);
                TextBlock time = PrUi.Secondary(created);
                ToolTipService.SetToolTip(time, dates.Absolute(date));
                second.Children.Add(time);
            }

            var sentence = new StackPanel
            {
                Orientation = _narrow ? Orientation.Vertical : Orientation.Horizontal,
                Spacing = 6,
            };
            sentence.Children.Add(first);
            sentence.Children.Add(second);
            AutomationProperties.SetName(sentence, string.Join(" ", new[]
            {
                actor, "requested to merge", DisplayText.Sanitize(HeadName(pull, kind)), "into",
                DisplayText.Sanitize(pull.Base.Ref), created,
            }).TrimEnd());
            return sentence;
        }

        /// <summary>Bitbucket's "[avatar] stub [feature] -&gt; [main] [Open] · Created 1 week ago · Last updated 2 days
        /// ago" (the author's name, else their login), on one line, or on two before the dates in a narrow card; each
        /// date relative, the absolute one in its tooltip (bitbucketSummary).</summary>
        private FrameworkElement BitbucketSentence(PullRequestDetail value, HostingKind kind)
        {
            HostedPullRequest pull = value.Pull;
            HostedUser? user = pull.User;
            string name = DisplayText.Sanitize(user?.Name ?? user?.Login ?? "ghost");
            var first = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Height = 20 };
            if (user is not null)
            {
                FrameworkElement avatar = PrUi.Avatar(user.Login, 18, HostAvatars.Of(_session.Hosting), user);
                ToolTipService.SetToolTip(avatar, DisplayText.Sanitize(user.Name ?? user.Login));
                first.Children.Add(avatar);
            }

            first.Children.Add(new TextBlock
            {
                Text = name,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            first.Children.Add(PrUi.BranchChip(HeadName(pull, kind)));
            var into = new FontIcon { Glyph = IntoGlyph, FontSize = 11, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(into, "into");
            first.Children.Add(into);
            first.Children.Add(PrUi.BranchChip(pull.Base.Ref));
            first.Children.Add(PrUi.StatePill(value));

            var second = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Height = 20 };
            var dates = new PrPageDates(value.Now, _session.PullDetail.DateFormat);
            var spoken = new List<string>();
            foreach ((string words, DateTimeOffset? date) in new[] { ("Created", pull.CreatedAt), ("Last updated", pull.UpdatedAt) })
            {
                if (date is not { } when)
                    continue;
                string text = $"· {words} {dates.Relative(when)}";
                TextBlock time = PrUi.Secondary(text);
                ToolTipService.SetToolTip(time, dates.Absolute(when));
                second.Children.Add(time);
                spoken.Add(text);
            }

            var sentence = new StackPanel
            {
                Orientation = _narrow ? Orientation.Vertical : Orientation.Horizontal,
                Spacing = 6,
            };
            sentence.Children.Add(first);
            sentence.Children.Add(second);
            string state = value.IsMerged ? "Merged" : !value.IsOpen ? "Closed" : pull.Draft == true ? "Draft" : "Open";
            AutomationProperties.SetName(sentence, string.Join(" ", new[]
            {
                name, DisplayText.Sanitize(HeadName(pull, kind)), "into", DisplayText.Sanitize(pull.Base.Ref), state,
            }.Concat(spoken)));
            return sentence;
        }

        /// <summary>Azure DevOps's "[Active] [avatar] stub proposes to merge [feature] [copy] into [main] 1/3 comments
        /// resolved" (the general threads and the threads on files with a status, as loaded), on one line, or on two
        /// before "into" in a narrow card; the state in Azure's words; the copy button puts the source branch's name on
        /// the clipboard (azureSummary).</summary>
        private FrameworkElement AzureSentence(PullRequestDetail value, HostingKind kind, PrPageLayout layout)
        {
            HostedPullRequest pull = value.Pull;
            HostedUser? user = pull.User;
            List<HostedComment> roots = [.. value.Comments.Where(comment => comment.ParentID is null && comment.Resolvable == true)];
            List<HostedReviewThreadState> states = [.. (value.Threads.Value?.All ?? [])
                .Select(thread => thread.State).OfType<HostedReviewThreadState>()];
            int total = roots.Count + states.Count;
            int resolved = roots.Count(comment => comment.Resolved == true) + states.Count(state => state.IsResolved);
            string name = DisplayText.Sanitize(user?.Name ?? user?.Login ?? "ghost");

            var first = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Height = 20 };
            first.Children.Add(PrUi.StatePill(value, layout.Words.States));
            if (user is not null)
            {
                FrameworkElement avatar = PrUi.Avatar(user.Login, 18, HostAvatars.Of(_session.Hosting), user);
                ToolTipService.SetToolTip(avatar, DisplayText.Sanitize(user.Name ?? user.Login));
                first.Children.Add(avatar);
            }

            first.Children.Add(new TextBlock
            {
                Text = name,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            first.Children.Add(PrUi.Secondary("proposes to merge"));
            first.Children.Add(PrUi.BranchChip(HeadName(pull, kind)));
            Button copy = PrUi.IconButton(CopyGlyph, "Copy branch name", "Copy branch name", size: 11);
            string head = pull.Head.Ref;
            copy.Click += (_, _) => PrUi.Copy(head);
            first.Children.Add(copy);

            var second = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Height = 20 };
            second.Children.Add(PrUi.Secondary("into"));
            second.Children.Add(PrUi.BranchChip(pull.Base.Ref));
            string comments = total > 0
                ? $"{resolved.ToString(CultureInfo.InvariantCulture)}/{total.ToString(CultureInfo.InvariantCulture)} comments resolved"
                : "";
            if (comments.Length > 0)
                second.Children.Add(PrUi.Secondary(comments));

            var sentence = new StackPanel
            {
                Orientation = _narrow ? Orientation.Vertical : Orientation.Horizontal,
                Spacing = 6,
            };
            sentence.Children.Add(first);
            sentence.Children.Add(second);
            string state = PrUi.StateTitle(value, layout.Words.States);
            AutomationProperties.SetName(sentence, string.Join(" ", new[]
            {
                state, name, "proposes to merge", DisplayText.Sanitize(HeadName(pull, kind)), "into",
                DisplayText.Sanitize(pull.Base.Ref), comments,
            }).TrimEnd());
            return sentence;
        }

        /// <summary>The head as the sentence names it: GitHub's <c>owner:branch</c>; elsewhere the branch alone when it is
        /// in the same repository.</summary>
        private static string HeadName(HostedPullRequest pull, HostingKind kind) =>
            kind != HostingKind.GitHub && pull.IsFromSameRepository ? pull.Head.Ref : pull.Head.Label ?? pull.Head.Ref;

        /// <summary>Open on the host: the pull request's page, built by the client from its own host.</summary>
        private void OpenOnHost()
        {
            if (_number is { } number)
                BrowserLaunch.Open(_session.Hosting.WebUrl(new HostedWebTarget.PullRequest(number))?.AbsoluteUri);
        }

        // Tabs

        private void UpdateTabs(PullRequestPage page, PullRequestDetail? value, PrPageLayout layout)
        {
            if (!ReferenceEquals(_tabsOf, layout.Tabs))
            {
                _tabsOf = layout.Tabs;
                _tabs.Clear();
                _tabsPanel.Children.Clear();
                foreach (PrTab tab in layout.Tabs)
                {
                    ToggleButton button = PrUi.CapsuleTab(layout.Title(tab));
                    PrTab selected = tab;
                    button.Click += (_, _) => SelectTab(selected);
                    _tabs[tab] = button;
                    _tabsPanel.Children.Add(button);
                }
            }

            PrTab current = page.Tab;
            foreach ((PrTab tab, ToggleButton button) in _tabs)
            {
                int? count = tab switch
                {
                    PrTab.Conversation => value?.TimelineCount,
                    PrTab.Commits => value?.Commits.Value?.Count,
                    PrTab.Files => value?.Files.Value?.Count,
                    _ => value?.Checks.Value?.Count,
                };
                string title = layout.Title(tab);
                string text = count is { } n ? $"{title} {n.ToString(CultureInfo.InvariantCulture)}" : title;
                if (button.Content is TextBlock block && !string.Equals(block.Text, text, StringComparison.Ordinal))
                    block.Text = text;
                AutomationProperties.SetName(button, text);
                button.IsChecked = tab == current;
            }
        }

        /// <summary>A tab's click: it shows at once (Conversation's page is kept; Commits, Files changed and Checks show
        /// their content or their part's loading card).</summary>
        private void SelectTab(PrTab tab)
        {
            _session.PullDetail.Tab = tab;
            Refresh();
        }

        // Cards

        private void UpdateCards(PullRequestPage page, PullRequestDetail? value, int number)
        {
            string? error = page.ActionError;
            _errorText.Text = error is null ? "" : DisplayText.Sanitize(error);
            _errorCard.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;

            bool pending = value is { HasPending: true };
            _pendingCard.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
            if (!pending || value is null)
                return;
            int comments = value.Pending?.Comments.Count ?? 0;
            _pendingText.Text = $"Review pending · {(comments == 1 ? "1 comment" : $"{comments.ToString(CultureInfo.InvariantCulture)} comments")}";
            PullRequestAction? running = page.Busy.GetValueOrDefault(number);
            _discard.IsEnabled = running is null;
            _finish.IsEnabled = running is null;
            PrUi.SetSpinner(_discardSpinner, running is PullRequestAction.DiscardPending);
            PrUi.SetSpinner(_finishSpinner, running is PullRequestAction.SubmitPending);
        }

        /// <summary>Discard asks first, then deletes the pending review on the host.</summary>
        private async void DiscardPending()
        {
            try
            {
                if (_number is not { } number || _root.XamlRoot is not { } root)
                    return;
                string host = HostingStore.KindName(_session.Hosting.Kind);
                bool confirmed = await ConfirmDialog.AskAsync(root, "Discard your review?",
                    $"Your pending comments are deleted on {host}. This cannot be undone.", "Discard Review");
                if (!confirmed || _released)
                    return;
                _ = _session.PullDetail.Perform(new PullRequestAction.DiscardPending(), number, _session.PageHost);
            }
            catch (Exception error)
            {
                CrashLog.Recovered("PrDetailView.DiscardPending", error);
            }
        }

        // Content

        /// <summary>The side column to the right of the Conversation (<paramref name="wide"/>) or at the end of its
        /// column; only the side cards move.</summary>
        private void PlaceSide(bool wide)
        {
            if (_sideIsWide == wide)
                return;
            _sideIsWide = wide;
            FrameworkElement side = _side.Element;
            // Out of its old place first: an element has one parent.
            _sideWide.Child = null;
            _conversation.SideSlot.Child = null;
            if (wide)
                _sideWide.Child = side;
            else
                _conversation.SideSlot.Child = side;
            _sideHost.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
            _conversation.SideSlot.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
            _skeletonSideWide.Visibility = wide ? Visibility.Visible : Visibility.Collapsed;
            _skeletonSideNarrow.Visibility = wide ? Visibility.Collapsed : Visibility.Visible;
        }

        private void ShowContent(FrameworkElement shown)
        {
            foreach (FrameworkElement element in new FrameworkElement[]
                     { _skeleton, _commits.Element, _checks.Element, _files.Element, _failedCard })
                element.Visibility = element == shown ? Visibility.Visible : Visibility.Collapsed;
            // The Conversation stays in the layout while hidden (a hidden WebView2 keeps its width and its page).
            bool conversation = shown == _conversationRow;
            _conversationRow.Opacity = conversation ? 1 : 0;
            _conversationRow.IsHitTestVisible = conversation;
            AutomationProperties.SetAccessibilityView(_conversationRow, conversation
                ? Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Content
                : Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
        }

#if HISTQ_QA
        /// <summary>QA (<c>-HistqPrRun</c>): a tab button's click, through what its Click calls (<see cref="SelectTab"/>).</summary>
        internal void QaSelectTab(PrTab tab) => SelectTab(tab);

        /// <summary>QA: whether <paramref name="tab"/> shows now: the page has it selected and its content (or its part's
        /// loading card) is the shown content, not the skeleton; the Conversation by its opacity and hit testing (it
        /// stays in the layout while hidden).</summary>
        internal bool QaShowsTab(PrTab tab)
        {
            if (_session.PullDetail.Tab != tab || _skeleton.Visibility == Visibility.Visible)
                return false;
            return tab switch
            {
                PrTab.Conversation => _conversationRow.Opacity > 0.5 && _conversationRow.IsHitTestVisible,
                PrTab.Commits => _commits.Element.Visibility == Visibility.Visible,
                PrTab.Checks => _checks.Element.Visibility == Visibility.Visible,
                _ => _files.Element.Visibility == Visibility.Visible,
            };
        }

        /// <summary>QA: the Files changed tab (its inline comment entry point).</summary>
        internal PrFilesTab QaFiles => _files;

        /// <summary>QA: the merge box (its merge entry point and merged box latch).</summary>
        internal PrMergeBox QaMerge => _merge;

        /// <summary>QA: the Conversation tab (its Activity sort, GitLab's page steps).</summary>
        internal PrConversationTab QaConversation => _conversation;

        /// <summary>QA: Bitbucket's Approve and Request changes show in the header (task 14.3).</summary>
        internal bool QaReviewButtonsShown => _reviewButtons.Element.Visibility == Visibility.Visible;

#endif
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

        /// <summary>The loading detail in the loaded Conversation's arrangement (PRSkeleton): the Conversation card's
        /// lines, the merge box's and the comment box's shapes, and the side column's Reviewers, Assignees and Labels
        /// cards, to the right (<c>Wide</c>) or at the end of the column (<c>Narrow</c>), one of them shown.</summary>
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

            var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            status.Children.Add(PrUi.SkeletonBar(18, 18));
            var statusLines = new StackPanel { Spacing = 6 };
            statusLines.Children.Add(PrUi.SkeletonBar(160, 11));
            statusLines.Children.Add(PrUi.SkeletonBar(110, 11));
            status.Children.Add(statusLines);
            var box = new Border
            {
                Child = status,
                Padding = new Thickness(10),
                CornerRadius = new CornerRadius(8),
                Background = PaletteResources.Brush("TabFillBrush"),
            };
            var actions = new StackPanel { Spacing = 10 };
            actions.Children.Add(box);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            buttons.Children.Add(PrUi.SkeletonBar(110, 24));
            buttons.Children.Add(PrUi.SkeletonBar(70, 24));
            actions.Children.Add(buttons);
            column.Children.Add(PrUi.SectionCard(PrUi.HeaderTitle("Actions"), "", null, actions));

            var comment = new StackPanel { Spacing = 8, Padding = new Thickness(0, 8, 0, 0) };
            comment.Children.Add(new Border
            {
                Height = 64,
                CornerRadius = new CornerRadius(8),
                Background = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor")),
            });
            Border submit = PrUi.SkeletonBar(90, 24);
            submit.HorizontalAlignment = HorizontalAlignment.Right;
            comment.Children.Add(submit);
            column.Children.Add(PrUi.SectionCard(PrUi.HeaderTitle("Comment"), "", null, comment));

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

        /// <summary>The side column's loading cards (PRSkeleton.sideCards): Reviewers, Assignees and Labels, each two
        /// lines.</summary>
        private static StackPanel SkeletonSideCards()
        {
            var cards = new StackPanel { Spacing = PaletteResources.Double("CardSpacing") };
            foreach (string title in new[] { "Reviewers", "Assignees", "Labels" })
            {
                var lines = new StackPanel { Spacing = 8 };
                lines.Children.Add(PrUi.SkeletonBar(140, 11));
                lines.Children.Add(PrUi.SkeletonBar(90, 11));
                cards.Children.Add(PrUi.SectionCard(PrUi.HeaderTitle(title), null, null, lines));
            }

            return cards;
        }
    }

    /// <summary>The pull request page's native pieces in the app's card look: cards, section cards, capsule tabs and
    /// buttons, the state pill, branch chips, skeleton bars, delayed spinners, and the guarded host link. UI thread.</summary>
    internal static class PrUi
    {
        internal const string CommentsGlyph = "";

        private static Brush? s_clear;

        private static Brush Clear => s_clear ??= new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        /// <summary>A card on the panel (SectionCard without a title).</summary>
        internal static Border Card(UIElement child, Thickness padding) => new()
        {
            Child = child,
            Padding = padding,
            Background = PaletteResources.Brush("SheetCardBrush"),
            BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
        };

        /// <summary>A card's header title (13 pt semibold).</summary>
        internal static TextBlock HeaderTitle(string text) =>
            new() { Text = text, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

        /// <summary>A card with a header (its icon, <paramref name="title"/>, then <paramref name="accessory"/> at the
        /// trailing end) over <paramref name="content"/> (SectionCard).</summary>
        internal static Border SectionCard(
            FrameworkElement title, string? glyph, FrameworkElement? accessory, UIElement content, double headerHeight = 0)
        {
            var header = new Grid
            {
                ColumnSpacing = 6,
                Padding = new Thickness(12, 0, 8, 0),
                MinHeight = headerHeight > 0 ? headerHeight : PaletteResources.Double("CardHeaderHeight"),
            };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (glyph is not null)
            {
                var icon = new FontIcon { Glyph = glyph, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                header.Children.Add(icon);
            }

            title.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(title, 1);
            header.Children.Add(title);
            if (accessory is not null)
            {
                accessory.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(accessory, 2);
                header.Children.Add(accessory);
            }

            var stack = new StackPanel();
            stack.Children.Add(header);
            stack.Children.Add(new Border { Child = content, Padding = new Thickness(12, 0, 12, 12) });
            return Card(stack, new Thickness(0));
        }

        /// <summary>A notice above the content (PRActionErrorCard, PRPendingReviewCard): its tinted icon and edge, the
        /// text, then <paramref name="trailing"/>.</summary>
        internal static Border NoticeCard(string glyph, Brush tone, FrameworkElement text, FrameworkElement trailing)
        {
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = new FontIcon
            {
                Glyph = glyph,
                FontSize = 14,
                Foreground = tone,
                Margin = new Thickness(4, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAccessibilityView(icon, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            grid.Children.Add(icon);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            trailing.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
            Border card = Card(grid, new Thickness(8));
            card.BorderBrush = tone;
            return card;
        }

        /// <summary>A capsule tabs track (CapsuleTabs): a padded capsule, its tabs capsules, the selected one in the
        /// selected fill; <paramref name="card"/>: the track in a card's fill, standing on the panel.</summary>
        internal static Border CapsuleTrack(Panel tabs, bool card = false, bool small = false)
        {
            var track = new Border
            {
                Child = tabs,
                Padding = new Thickness(3),
                CornerRadius = new CornerRadius(small ? 14 : 17),
                Background = card ? PaletteResources.Brush("SheetCardBrush") : PaletteResources.Brush("TabFillBrush"),
                BorderBrush = card ? PaletteResources.Brush("SheetCardBorderBrush") : null,
                BorderThickness = card ? new Thickness(1) : default,
            };
            // The tabs' look (the sidebar's tab picker): lightweight styling keys, found by the ToggleButtons' template.
            var selectedFill = new SolidColorBrush(PaletteResources.Color("SelectedFillColor"));
            var selectedBorder = new SolidColorBrush(PaletteResources.Color("SelectedBorderColor"));
            Brush hover = PaletteResources.Brush("HoverFillBrush");
            Brush pressed = PaletteResources.Brush("PressedFillBrush");
            Brush title = PaletteResources.Brush("TabTitleBrush");
            Brush titleSelected = PaletteResources.Brush("TabTitleSelectedBrush");
            ResourceDictionary resources = track.Resources;
            resources["ToggleButtonBackground"] = Clear;
            resources["ToggleButtonBackgroundPointerOver"] = hover;
            resources["ToggleButtonBackgroundPressed"] = pressed;
            resources["ToggleButtonBackgroundChecked"] = selectedFill;
            resources["ToggleButtonBackgroundCheckedPointerOver"] = selectedFill;
            resources["ToggleButtonBackgroundCheckedPressed"] = pressed;
            resources["ToggleButtonForeground"] = title;
            resources["ToggleButtonForegroundPointerOver"] = titleSelected;
            resources["ToggleButtonForegroundPressed"] = titleSelected;
            resources["ToggleButtonForegroundChecked"] = titleSelected;
            resources["ToggleButtonForegroundCheckedPointerOver"] = titleSelected;
            resources["ToggleButtonForegroundCheckedPressed"] = titleSelected;
            resources["ToggleButtonBorderBrush"] = Clear;
            resources["ToggleButtonBorderBrushPointerOver"] = Clear;
            resources["ToggleButtonBorderBrushPressed"] = Clear;
            resources["ToggleButtonBorderBrushChecked"] = selectedBorder;
            resources["ToggleButtonBorderBrushCheckedPointerOver"] = selectedBorder;
            resources["ToggleButtonBorderBrushCheckedPressed"] = selectedBorder;
            return track;
        }

        /// <summary>One capsule tab of a <see cref="CapsuleTrack"/>; the caller keeps IsChecked to the selection.</summary>
        internal static ToggleButton CapsuleTab(string title, bool small = false)
        {
            var button = new ToggleButton
            {
                Content = new TextBlock { Text = title, FontSize = 12 },
                Height = small ? 22 : 28,
                MinWidth = 0,
                Padding = new Thickness(small ? 10 : 12, 0, small ? 10 : 12, 0),
                CornerRadius = new CornerRadius(small ? 11 : 14),
            };
            AutomationProperties.SetName(button, title);
            return button;
        }

        /// <summary>A capsule text button (RowTextButtonStyle), the accent one when <paramref name="prominent"/>; with
        /// <paramref name="spinner"/> before its title.</summary>
        internal static Button TextButton(string title, bool prominent = false, ProgressRing? spinner = null)
        {
            Button button = SettingsRows.Button(title, prominent);
            button.CornerRadius = new CornerRadius(14);
            if (spinner is not null)
            {
                var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                content.Children.Add(spinner);
                content.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
                button.Content = content;
            }

            AutomationProperties.SetName(button, title);
            return button;
        }

        /// <summary>The title of a button made by <see cref="TextButton"/>.</summary>
        internal static void SetTitle(Button button, string title)
        {
            if (button.Content is StackPanel { Children: [_, TextBlock text] })
                text.Text = title;
            else
                button.Content = title;
            AutomationProperties.SetName(button, title);
        }

        /// <summary>A round button holding <paramref name="content"/> (RowTextButtonStyle's circle).</summary>
        internal static Button CircleButton(UIElement content) => new()
        {
            Content = content,
            Width = 28,
            Height = 28,
            MinWidth = 0,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(14),
        };

        /// <summary>A borderless glyph button with a hover circle (RowIconButtonStyle).</summary>
        internal static Button IconButton(string glyph, string tooltip, string name, double size = 12)
        {
            var button = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = size, Opacity = 0.6 },
                Width = size + 12,
                Height = size + 12,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius((size + 12) / 2),
                Background = Clear,
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(button, tooltip);
            AutomationProperties.SetName(button, name);
            return button;
        }

        /// <summary>A small spinner for a button, hidden; <see cref="SetSpinner"/> shows it, faded in after
        /// SpinnerDelay (DelayedSpinner).</summary>
        internal static ProgressRing Spinner() => new()
        {
            Width = 12,
            Height = 12,
            MinWidth = 0,
            MinHeight = 0,
            IsActive = false,
            Visibility = Visibility.Collapsed,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };

        /// <summary>Shows <paramref name="ring"/> while <paramref name="on"/> (its room at once, its ring after
        /// SpinnerDelay, so a fast action never flashes it); hides it otherwise.</summary>
        internal static void SetSpinner(ProgressRing ring, bool on)
        {
            bool shown = ring.Visibility == Visibility.Visible;
            if (on == shown)
                return;
            ring.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            ring.IsActive = on;
            ring.Opacity = 0;
            if (!on)
                return;
            DispatcherQueueTimer timer = ring.DispatcherQueue.CreateTimer();
            timer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
            timer.IsRepeating = false;
            timer.Tick += (sender, _) =>
            {
                sender.Stop();
                if (ring.Visibility == Visibility.Visible)
                    ring.Opacity = 1;
            };
            timer.Start();
        }

        /// <summary>A capsule skeleton bar (SkeletonLine).</summary>
        internal static Border SkeletonBar(double width, double height) => new()
        {
            Width = width,
            Height = height,
            CornerRadius = new CornerRadius(height / 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(PaletteResources.Color("SkeletonFillColor")),
        };

        /// <summary>Secondary text on a header or sentence line.</summary>
        internal static TextBlock Secondary(string text) => new()
        {
            Text = text,
            Opacity = 0.6,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
        };

        /// <summary>A branch of the sentence: monospaced in a brand blue capsule, at most 420 wide and cut with an ellipsis
        /// (the full name in the tooltip).</summary>
        internal static Border BranchChip(string name)
        {
            string shown = DisplayText.Sanitize(name);
            var chip = new Border
            {
                Height = 20,
                MaxWidth = 420,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(10),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(WithAlpha(PaletteResources.Color("BrandAccentColor"), 0.22)),
                Child = new TextBlock
                {
                    Text = shown,
                    FontFamily = new FontFamily(SettingsRows.MonoFont),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap,
                },
            };
            ToolTipService.SetToolTip(chip, shown);
            return chip;
        }

        /// <summary>The state pill's title: Histq's ("Open", "Draft", "Merged", "Closed"), or the host's word for it in
        /// <paramref name="titles"/> (PRPageWords.states, Azure DevOps's Active, Completed, Abandoned).</summary>
        internal static string StateTitle(PullRequestDetail detail, IReadOnlyDictionary<string, string>? titles = null)
        {
            string state = detail.IsMerged ? "Merged" : !detail.IsOpen ? "Closed" : detail.Pull.Draft == true ? "Draft" : "Open";
            return titles is not null && titles.TryGetValue(state, out string? title) ? title : state;
        }

        /// <summary>Open (green), Draft, Merged or Closed (red), as on GitHub (PRStatePill); <paramref name="titles"/>:
        /// the host's words for them (Azure DevOps's).</summary>
        internal static Border StatePill(PullRequestDetail detail, IReadOnlyDictionary<string, string>? titles = null)
        {
            (string state, string glyph, Brush fill, Brush text) = detail.IsMerged
                ? ("Merged", "", new SolidColorBrush(PaletteResources.Color("MergedToneColor")),
                    new SolidColorBrush(PaletteResources.Color("OnAccentColor")))
                : !detail.IsOpen
                    ? ("Closed", "", new SolidColorBrush(PaletteResources.Color("DiffRemovedFillColor")),
                        PaletteResources.Brush("DiffRemovedSignBrush"))
                    : detail.Pull.Draft == true
                        ? ("Draft", "", new SolidColorBrush(PaletteResources.Color("InputSurfaceColor")),
                            (Brush)new SolidColorBrush(WithAlpha(Microsoft.UI.Colors.White, 0.6)))
                        : ("Open", PrListSection.PullRequestGlyph,
                            new SolidColorBrush(PaletteResources.Color("DiffAddedFillColor")),
                            PaletteResources.Brush("DiffAddedSignBrush"));
            state = titles is not null && titles.TryGetValue(state, out string? title) ? title : state;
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

        /// <summary>A login's initials on a neutral disc (AvatarRenderer's initials look), with the account's real picture
        /// over it once loaded when <paramref name="avatars"/> loads one for <paramref name="user"/> (its raw login, id
        /// and avatar URL; GitHubUserAvatar at 76522de); drawn only, never a request, by default. The host's login is
        /// sanitized here (callers may have done it already: it changes nothing twice).</summary>
        internal static AvatarDisc Avatar(string? login, double size, HostAvatars avatars = default, HostedUser? user = null)
        {
            login = login is null ? null : DisplayText.Sanitize(login);
            var disc = new AvatarDisc(size);
            disc.ShowAccount(login ?? "ghost", avatars, user);
            if (login is not null)
                ToolTipService.SetToolTip(disc, login);
            return disc;
        }

        /// <summary>Puts <paramref name="text"/> on the clipboard (the host's raw text, never HTML; no network).</summary>
        internal static void Copy(string text)
        {
            try
            {
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                data.SetText(text);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
            }
            catch (Exception error)
            {
                // The clipboard can be held by another process for a moment: nothing is copied, as a failed paste.
                CrashLog.Recovered("PrUi.Copy", error);
            }
        }

        /// <summary>Opens a link the host gave the app (a suggestion's Apply on the host) only when it is an absolute https
        /// URL on <paramref name="store"/>'s web host and port (the pull request page's authority, never another site or
        /// port); whether it opened.</summary>
        internal static bool OpenOnHost(string? url, HostingStore store, int number)
        {
            if (WebLink.WebUri(url) is not { } uri || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
                || store.WebUrl(new HostedWebTarget.PullRequest(number)) is not { } page
                || !string.Equals(uri.Authority, page.Authority, StringComparison.OrdinalIgnoreCase))
                return false;
            return BrowserLaunch.Open(uri.AbsoluteUri);
        }

        /// <summary>A text box's text with the host's line breaks: a multi-line TextBox stores <c>\r</c> (as
        /// RepoTabSession.NormalizeMessage reads the commit box).</summary>
        internal static string BoxText(TextBox box) =>
            box.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        internal static Windows.UI.Color WithAlpha(Windows.UI.Color color, double alpha) =>
            Windows.UI.Color.FromArgb((byte)Math.Round(alpha * 255), color.R, color.G, color.B);
    }
}

namespace Histq.App.Repo
{
    public sealed partial class RepoLayoutView
    {
        /// <summary>Task 8.3's pull request view, made once per layout (the hook RepoLayoutView declares).</summary>
        partial void CreatePullRequestView(ref IHostedDetailView? view) =>
            view = new Hosting.PrDetailView(
                _session, _window.Manager, SelectPullRequestCommit,
                _window.Manager.Preferences.Get<double>(PrefKey.CodeFontSize));

        /// <summary>
        /// A pull request's Commits row: commit <paramref name="sha"/>'s graph row is selected as a click on it does, so
        /// the pull request closes and the graph and the commit's detail show again in this call; when that row was
        /// selected already (no selection change), the pull request is closed here. False, and nothing changes, when
        /// the graph has no row for it.
        /// </summary>
        private bool SelectPullRequestCommit(string sha)
        {
            if (_closed || !_graph.Select(
                    new global::Histq.App.Graph.GraphItem(global::Histq.App.Graph.GraphItemKind.Commit, sha),
                    _search.IsOpen ? _search.ActualHeight : 0))
                return false;
            _session.CloseHosted();
            return true;
        }
    }
}
