// The AI chat card (structure from Dblore's `AIAssistantPanel`): a header (title, Settings › AI, the saved chats, New
// Chat, Collapse), the body (set up a provider, the empty chat with its suggestions, or the messages, kept scrolled to
// the bottom), the attached references (removable chips) with the quick actions they offer (each sends at once in a
// new chat), and the composer (Enter sends, Shift+Enter adds a line, an input method's composition never sends; Stop
// while an answer streams). It fills the frame its bubble gives it. Ported from AIChatPanel.swift at ee39bcc.
//
// Windows:
// - The card shows a placeholder (skeleton bars, its spinner fading in after SpinnerDelay) from the click's frame until
//   the chat is drawn: the messages of a conversation are built on the next dispatcher turn after the card first opens
//   (and after another saved chat is opened), never in the click, and while Credential Manager's first read runs the
//   placeholder stays (the Mac's DelayedSpinner there).
// - The model tells its changes by events (`Changed`, `TextUpdated`): an entry's view is given its new entry when it
//   changes (`AIChatMessageView.SetEntry`), so a streamed piece redraws only the answer's last part.
// - The messages are a virtualized list (M11 task 14.1; the Mac's LazyVStack): one item per entry id, kept in the
//   entries' order by moves, inserts and removes (never a new list mid-chat), and views only for the entries in view or
//   near it, each container keeping one view that it shows another entry with when it is reused. So a long saved chat
//   opens with the views of its last screen, not of every entry. The list's own scroll viewer is followed to keep the
//   end in view while it was there.
// - "Let the chat read the repository" (the first suggestion's condition) is read off the UI thread at first, then
//   followed through `WindowManager.PreferenceChanged`.
// - A chip's label holds repository text (a path, a branch name): it is made safe to show (DisplayText.Sanitize) and
//   cut to one line with an ellipsis. The chips are made again only when the attachments change.
using System.Collections.ObjectModel;
using Histq.App.Graph;
using Histq.App.Hosting;
using Histq.App.Shell;
using Histq.App.Shell.Tabs;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.AI.Chat;

/// <summary>The chat card of one tab. UI thread.</summary>
internal sealed partial class AIChatPanel : Grid
{
    /// <summary>A raised card's radius (GlassCard): the card floats over the graph.</summary>
    internal const double CornerRadiusSize = 20;

    /// <summary>The composer grows to about six lines, then scrolls.</summary>
    private const double ComposerMaxHeight = 118;

    private readonly WindowManager _manager;
    private readonly AIChatModel _model;
    private readonly AISetup _setup = AISetup.Shared;
    private readonly DispatcherQueue _dispatcher;

    // The body's states.
    private readonly Grid _placeholder;
    private readonly ProgressRing _placeholderSpinner;
    private readonly StackPanel _setupState;
    private readonly StackPanel _emptyState;
    private readonly StackPanel _suggestions;
    private readonly ListView _list;

    /// <summary>One item per entry of the shown conversation, in its order (the list's source).</summary>
    private readonly ObservableCollection<ChatRow> _rows = [];

    /// <summary>The shown conversation's entries by id, as last told (a recycled container shows its new entry from
    /// here).</summary>
    private readonly Dictionary<Guid, AIChatEntry> _entries = [];

    /// <summary>The list's own scroll viewer, found once it is loaded; null before.</summary>
    private ScrollViewer? _scroll;

    /// <summary>The items' panel's size changes keep the end in view (hooked once it exists).</summary>
    private bool _panelFollowed;

    // The header's and the composer's controls.
    private readonly Button _newChat;
    private readonly Button _history;
    private readonly Flyout _historyFlyout;
    private readonly StackPanel _historyBody;
    private readonly TextBox _box;
    private readonly Button _send;
    private readonly Button _stop;

    // The attachments: the chips' row and the quick actions' row.
    private readonly StackPanel _attachments;
    private readonly StackPanel _chips;
    private readonly StackPanel _actions;
    private readonly ScrollViewer _actionsRow;

    /// <summary>The attachments the chips show (made again only when they change).</summary>
    private List<AIChatReference> _shownAttachments = [];

    /// <summary>The views made now (the entries in view or near it), by the id of the entry each shows.</summary>
    private readonly Dictionary<Guid, AIChatMessageView> _views = [];

    /// <summary>The messages of <see cref="_shownConversation"/> are built (the placeholder shows until then).</summary>
    private bool _built;

    /// <summary>A build is queued for the next dispatcher turn.</summary>
    private bool _buildQueued;
    private Guid _shownConversation;

    /// <summary>"Let the chat read the repository" as last read (the first suggestion shows with it).</summary>
    private bool _readsRepository = true;

    /// <summary>The list is scrolled to its end: new entries and streamed text keep it there.</summary>
    private bool _atBottom = true;

    /// <summary>How long after a build the view is held at its end while the items are made and measured.</summary>
    private const long PinEndMs = 1000;

    /// <summary>Until when (<see cref="Environment.TickCount64"/>) the just built list (a saved chat opened) goes on to
    /// its end after any view change it did not ask for (a row taller than the view, the list's estimates replaced),
    /// not only to the top of the last row; 0 once the user scrolls, clicks or types in it.</summary>
    private long _pinEndUntil;

    private bool PinEnd => Environment.TickCount64 < _pinEndUntil;
    private bool _composing;
    private bool _settingText;
    private bool _released;

    internal AIChatPanel(WindowManager manager, AIChatModel model)
    {
        _manager = manager;
        _model = model;
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _shownConversation = model.ConversationId;

        CornerRadius = new CornerRadius(CornerRadiusSize);
        BorderThickness = new Thickness(1);
        BorderBrush = PaletteResources.Brush("RaisedRimBrush");
        Background = new AcrylicBrush
        {
            TintColor = PaletteResources.Color("SheetCardOpaqueColor"),
            TintOpacity = 0.72,
            FallbackColor = PaletteResources.Color("SheetCardOpaqueColor"),
        };
        AutomationProperties.SetName(this, "AI Chat");

        Grid root = this;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header.
        var header = new Grid { Height = 40, Padding = new Thickness(14, 0, 10, 0), ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int index = 0; index < 4; index++)
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        title.Children.Add(AIChatBubble.Sparkles(14, new SolidColorBrush(Microsoft.UI.Colors.White)));
        title.Children.Add(new TextBlock
        {
            Text = "AI Chat",
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        header.Children.Add(title);
        Button settings = PrUi.IconButton("", "AI settings", "AI settings", 14);
        settings.Click += (_, _) => _manager.OpenSettings("ai");
        AddHeaderButton(header, settings, 1);
        _history = PrUi.IconButton("", "Chat history", "Chat history", 14);
        _historyBody = new StackPanel { Spacing = 8, Width = 300 };
        _historyFlyout = new Flyout { Content = _historyBody, Placement = FlyoutPlacementMode.Bottom };
        _historyFlyout.Opening += (_, _) =>
        {
            _model.LoadConversations();
            ShowHistory();
        };
        _history.Flyout = _historyFlyout;
        AddHeaderButton(header, _history, 2);
        _newChat = PrUi.IconButton("", "New chat", "New chat", 14);
        _newChat.Click += (_, _) =>
        {
            _model.NewChat();
            FocusComposer();
        };
        AddHeaderButton(header, _newChat, 3);
        Button collapse = PrUi.IconButton("", "Collapse", "Collapse", 14);
        collapse.Click += (_, _) => _model.IsExpanded = false;
        AddHeaderButton(header, collapse, 4);
        root.Children.Add(header);
        AddDivider(root, 1);

        // Body.
        var body = new Grid();
        SetRowOf(body, 2);
        _placeholderSpinner = PrUi.Spinner();
        _placeholderSpinner.Width = _placeholderSpinner.Height = PaletteResources.Double("SpinnerSize") + 6;
        _placeholderSpinner.HorizontalAlignment = HorizontalAlignment.Center;
        _placeholderSpinner.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(_placeholderSpinner, "Loading the chat");
        _placeholder = new Grid { IsHitTestVisible = false };
        var bars = new StackPanel { Padding = new Thickness(14, 14, 14, 0), Spacing = 14 };
        foreach (double width in new[] { 220.0, 160, 250, 190 })
            bars.Children.Add(PrUi.SkeletonBar(width, 10));
        _placeholder.Children.Add(bars);
        _placeholder.Children.Add(_placeholderSpinner);
        body.Children.Add(_placeholder);

        _setupState = CenteredState();
        _setupState.Children.Add(AIChatBubble.Sparkles(22, new SolidColorBrush(Microsoft.UI.Colors.White) { Opacity = 0.6 }));
        _setupState.Children.Add(CenteredText("Set up an AI provider to chat about this repository."));
        Button setUp = PrUi.TextButton("Set up a provider", prominent: true);
        setUp.HorizontalAlignment = HorizontalAlignment.Center;
        ToolTipService.SetToolTip(setUp, "Open Settings › AI");
        setUp.Click += (_, _) => _manager.OpenSettings("ai");
        _setupState.Children.Add(setUp);
        body.Children.Add(_setupState);

        _emptyState = CenteredState();
        _emptyState.Spacing = 14;
        _emptyState.Children.Add(CenteredText("Ask about this repository, or ask me to change a Histq setting."));
        _suggestions = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        _emptyState.Children.Add(_suggestions);
        body.Children.Add(_emptyState);

        _list = new ListView
        {
            ItemsSource = _rows,
            SelectionMode = ListViewSelectionMode.None,
            IsItemClickEnabled = false,
            Padding = new Thickness(12, 12, 12, 2),
            TabNavigation = KeyboardNavigationMode.Local,
            ItemContainerTransitions = new TransitionCollection(),
        };
        AutomationProperties.SetName(_list, "Messages");
        ScrollViewer.SetHorizontalScrollMode(_list, ScrollMode.Disabled);
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        // A message is no list row: no hover or press fill.
        var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        foreach (string key in new[] { "ListViewItemBackgroundPointerOver", "ListViewItemBackgroundPressed" })
            _list.Resources[key] = clear;
        _list.ChoosingItemContainer += OnChoosingContainer;
        _list.ContainerContentChanging += OnContainerChanging;
        // Its template comes with its first layout (it starts collapsed, behind the placeholder).
        _list.Loaded += (_, _) => FollowScroll();
        _list.SizeChanged += (_, _) => FollowScroll();
        // The user's own scroll (the wheel, the scroll bar, a touch pan, a key) ends a pin to the end, also when the
        // list's scroll viewer handled it.
        _list.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => _pinEndUntil = 0), true);
        _list.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _pinEndUntil = 0), true);
        _list.AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => _pinEndUntil = 0), true);
        body.Children.Add(_list);
        root.Children.Add(body);
        AddDivider(root, 3);

        // Attachments: each row scrolls sideways, so many chips never grow the card.
        _chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _attachments = new StackPanel
        {
            Spacing = 6,
            Padding = new Thickness(10, 8, 10, 0),
            Visibility = Visibility.Collapsed,
        };
        AutomationProperties.SetName(_attachments, "Attached");
        _attachments.Children.Add(SidewaysRow(_chips));
        _actionsRow = SidewaysRow(_actions);
        _attachments.Children.Add(_actionsRow);
        SetRowOf(_attachments, 4);
        root.Children.Add(_attachments);

        // Composer.
        var composer = new Grid { Padding = new Thickness(10), ColumnSpacing = 8 };
        SetRowOf(composer, 5);
        composer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        composer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _box = new TextBox
        {
            PlaceholderText = "Ask about this repo or change a setting",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = ComposerMaxHeight,
            IsSpellCheckEnabled = false,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_box, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_box, "Message");
        _box.TextChanged += OnBoxTextChanged;
        _box.PreviewKeyDown += OnBoxPreviewKeyDown;
        _box.TextCompositionStarted += (_, _) => _composing = true;
        _box.TextCompositionEnded += (_, _) => _composing = false;
        composer.Children.Add(_box);
        _send = PrUi.CircleButton(new FontIcon { Glyph = "", FontSize = 12 });
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? accent) && accent is Style style)
            _send.Style = style;
        _send.Width = _send.Height = 28;
        _send.MinWidth = 0;
        _send.Padding = new Thickness(0);
        _send.CornerRadius = new CornerRadius(14);
        _send.VerticalAlignment = VerticalAlignment.Bottom;
        _send.Margin = new Thickness(0, 0, 0, 3);
        ToolTipService.SetToolTip(_send, "Send (Enter). New line (Shift+Enter)");
        AutomationProperties.SetName(_send, "Send");
        _send.Click += (_, _) => Send();
        Grid.SetColumn(_send, 1);
        composer.Children.Add(_send);
        _stop = PrUi.CircleButton(new FontIcon { Glyph = "", FontSize = 11 });
        _stop.VerticalAlignment = VerticalAlignment.Bottom;
        _stop.Margin = new Thickness(0, 0, 0, 3);
        ToolTipService.SetToolTip(_stop, "Stop");
        AutomationProperties.SetName(_stop, "Stop");
        _stop.Click += (_, _) =>
        {
            QaStopClicked();
            _model.Stop();
        };
        Grid.SetColumn(_stop, 1);
        composer.Children.Add(_stop);
        root.Children.Add(composer);

        _model.Changed += OnModelChanged;
        _model.TextUpdated += OnTextUpdated;
        _setup.Changed += OnSetupChanged;
        WindowManager.PreferenceChanged += OnPreferenceChanged;
        AISettingsCatalog.Changed += OnCatalogChanged;
        _ = ReadReadsRepositoryAsync();
        ShowSuggestions();
        ShowState();
        ShowComposer();
        ShowAttachments();
        QaCreatedHook();
    }

    /// <summary>QA: a card was made (UI thread); the chat probe takes it (task 7.5).</summary>
    partial void QaCreatedHook();

    /// <summary>QA: Stop was clicked, before the model stops (task 7.5 stamps it).</summary>
    partial void QaStopClicked();

    /// <summary>The chat this card shows.</summary>
    internal AIChatModel Model => _model;

    /// <summary>The body shows its placeholder (the chat is not drawn yet).</summary>
    internal bool ShowsPlaceholder => _placeholder.Visibility == Visibility.Visible;

    /// <summary>The card was shown (the bubble, the header button): in the same frame it shows the placeholder until
    /// the messages are built on the next dispatcher turn, then the composer takes the focus.</summary>
    internal void Opened()
    {
        _setup.LoadKeysIfNeeded();
        if (!_built)
            QueueBuild();
        ShowState();
        FocusComposer();
    }

    /// <summary>The layout closed: the card follows nothing more.</summary>
    internal void Release()
    {
        if (_released)
            return;
        _released = true;
        _model.Changed -= OnModelChanged;
        _model.TextUpdated -= OnTextUpdated;
        _setup.Changed -= OnSetupChanged;
        WindowManager.PreferenceChanged -= OnPreferenceChanged;
        AISettingsCatalog.Changed -= OnCatalogChanged;
        PrUi.SetSpinner(_placeholderSpinner, false);
    }

    /// <summary>A new settings catalog snapshot (a preference written, the values read): the setting cards check their
    /// status again.</summary>
    private void OnCatalogChanged()
    {
        if (_released || !_built)
            return;
        foreach (AIChatMessageView view in _views.Values)
            view.RefreshSettingCard();
    }

    // MARK: Layout helpers

    private static void AddHeaderButton(Grid header, Button button, int column)
    {
        Grid.SetColumn(button, column);
        header.Children.Add(button);
    }

    private static void AddDivider(Grid root, int row)
    {
        var divider = new Rectangle { Height = 1, Fill = PaletteResources.Brush("SurfaceBorderBrush") };
        Grid.SetRow(divider, row);
        root.Children.Add(divider);
    }

    private static void SetRowOf(FrameworkElement element, int row) => Grid.SetRow(element, row);

    private static StackPanel CenteredState() => new()
    {
        Spacing = 12,
        Padding = new Thickness(20),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed,
    };

    private static TextBlock CenteredText(string text) => new()
    {
        Text = text,
        Opacity = 0.6,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    // MARK: State

    /// <summary>The body's state: the placeholder until the messages are built (and while the keys are read), then the
    /// messages or the empty chat when the AI is ready, else the set-up card.</summary>
    private void ShowState()
    {
        bool ready = _setup.IsReady;
        bool placeholder = !_built || (!ready && !_setup.KeysLoaded);
        bool empty = !placeholder && ready && _model.Entries.Count == 0;
        bool messages = !placeholder && ready && _model.Entries.Count > 0;
        bool setUp = !placeholder && !ready;
        _placeholder.Visibility = Show(placeholder);
        PrUi.SetSpinner(_placeholderSpinner, placeholder && !_released);
        _emptyState.Visibility = Show(empty);
        _list.Visibility = Show(messages);
        _setupState.Visibility = Show(setUp);
    }

    private static Visibility Show(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;

    private void QueueBuild()
    {
        if (_buildQueued)
            return;
        _buildQueued = true;
        // After the click's frame: the placeholder shows first, the messages on the next turn.
        if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.Low, Build))
            _buildQueued = false;
    }

    /// <summary>Builds the shown conversation's messages, then shows them.</summary>
    private void Build()
    {
        _buildQueued = false;
        if (_released)
            return;
        ClearRows();
        _shownConversation = _model.ConversationId;
        SyncEntries();
        _built = true;
        _atBottom = true;
        _pinEndUntil = _rows.Count > 0 ? Environment.TickCount64 + PinEndMs : 0;
        ShowState();
        ShowComposer();
        // A long chat opens at its end: only its last entries get views. ScrollIntoView brings only the top of a last
        // row taller than the view into it: the pin goes on to the end once the layout has settled
        // (FollowScroll's ViewChanged, the panel's SizeChanged, and this turn's end).
        if (_rows.Count > 0)
        {
            _list.ScrollIntoView(_rows[^1]);
            _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, StayAtEnd);
        }
    }

    private void OnModelChanged()
    {
        if (_released)
            return;
        if (_model.ConversationId != _shownConversation)
        {
            // Another chat (New Chat, a saved one opened, the shown one deleted): a long one is built on the next turn.
            _shownConversation = _model.ConversationId;
            ClearRows();
            if (_model.Entries.Count > 0 && _built)
            {
                _built = false;
                QueueBuild();
            }
        }
        else if (_built)
        {
            int before = _rows.Count;
            SyncEntries();
            if (_rows.Count > before)
                _atBottom = true;
        }

        ShowState();
        ShowComposer();
        ShowSuggestions();
        ShowAttachments();
        if (_historyFlyout.IsOpen)
            ShowHistory();
    }

    /// <summary>The list in the entries' order: a gone entry's item removed, a new one inserted, a moved one moved (the
    /// list's source is changed in place, so the views in view stay); a changed entry's view, when it has one, given
    /// its new entry.</summary>
    private void SyncEntries()
    {
        IReadOnlyList<AIChatEntry> entries = _model.Entries;
        _entries.Clear();
        foreach (AIChatEntry entry in entries)
            _entries[entry.Id] = entry;
        for (int index = _rows.Count - 1; index >= 0; index--)
        {
            if (!_entries.ContainsKey(_rows[index].Id))
                _rows.RemoveAt(index);
        }

        for (int index = 0; index < entries.Count; index++)
        {
            Guid id = entries[index].Id;
            if (index < _rows.Count && _rows[index].Id == id)
                continue;
            int at = -1;
            for (int later = index + 1; later < _rows.Count; later++)
            {
                if (_rows[later].Id == id)
                {
                    at = later;
                    break;
                }
            }

            if (at >= 0)
                _rows.Move(at, index);
            else
                _rows.Insert(index, new ChatRow(id));
        }

        foreach ((Guid id, AIChatMessageView view) in _views.ToList())
        {
            if (_entries.TryGetValue(id, out AIChatEntry? entry))
                view.SetEntry(entry);
        }
    }

    /// <summary>The list emptied (another conversation): its views go with their items.</summary>
    private void ClearRows()
    {
        _pinEndUntil = 0;
        _rows.Clear();
        _entries.Clear();
        _views.Clear();
    }

    /// <summary>The streamed answer of <paramref name="entryId"/> changed: only its view draws again (none while it is
    /// out of view: it draws the entry as it is then once it comes into view).</summary>
    private void OnTextUpdated(Guid entryId)
    {
        if (_released || !_built)
            return;
        IReadOnlyList<AIChatEntry> entries = _model.Entries;
        for (int index = entries.Count - 1; index >= 0; index--)
        {
            if (entries[index].Id != entryId)
                continue;
            if (_entries.ContainsKey(entryId))
                _entries[entryId] = entries[index];
            if (_views.TryGetValue(entryId, out AIChatMessageView? view))
                view.SetEntry(entries[index]);
            return;
        }
    }

    /// <summary>The views shown now, in the entries' order (QA reads the tool rows and code cards drawn).</summary>
    private IEnumerable<AIChatMessageView> ShownViews() =>
        _model.Entries.Select(entry => _views.GetValueOrDefault(entry.Id)).OfType<AIChatMessageView>();

    /// <summary>Each container is made here with its own message view, kept in its Tag (no XAML template), showing the
    /// item's entry.</summary>
    private void OnChoosingContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
    {
        // A reused container keeps its view; prepared either way, or the list sets the item as its Content.
        if (args.ItemContainer is ListViewItem { Tag: AIChatMessageView })
        {
            args.IsContainerPrepared = true;
            return;
        }

        if (args.Item is not ChatRow row || !_entries.TryGetValue(row.Id, out AIChatEntry? entry))
            return;

        var view = new AIChatMessageView(entry, _model);
        args.ItemContainer = new ListViewItem
        {
            Content = view,
            Tag = view,
            MinHeight = 0,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 10),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsTabStop = false,
            UseSystemFocusVisuals = false,
        };
        args.IsContainerPrepared = true;
    }

    /// <summary>A container shows an entry (its view shows it, built again for another entry) or goes to the recycle
    /// queue (its view is no longer the shown one of its entry).</summary>
    private void OnContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is not ListViewItem { Tag: AIChatMessageView view })
            return;
        Guid shown = view.Entry.Id;
        if (_views.TryGetValue(shown, out AIChatMessageView? mapped) && ReferenceEquals(mapped, view)
            && (args.InRecycleQueue || args.Item is not ChatRow { } next || next.Id != shown))
        {
            _views.Remove(shown);
        }

        if (args.InRecycleQueue || args.Item is not ChatRow row || !_entries.TryGetValue(row.Id, out AIChatEntry? entry))
            return;
        view.Show(entry);
        _views[entry.Id] = view;
        args.Handled = true;
    }

    /// <summary>The list's scroll viewer once loaded: the end stays in view while new entries come and the answer grows
    /// (only when it was there), as the Mac's scrollTo(bottom).</summary>
    private void FollowScroll()
    {
        if (_scroll is null && FindScrollViewer(_list) is { } scroll)
        {
            _scroll = scroll;
            scroll.ViewChanged += (_, args) =>
            {
                if (args.IsIntermediate)
                    return;
                bool atEnd = scroll.VerticalOffset >= scroll.ScrollableHeight - 24;
                // Pinned: a view change the user did not make (ScrollIntoView's, the extent changing) goes on to the end.
                if (PinEnd && !atEnd)
                {
                    _atBottom = true;
                    StayAtEnd();
                    return;
                }

                _atBottom = atEnd;
            };
        }

        // The items' panel is as tall as the list's content (its estimate for the items not made): it grows with a new
        // entry and with the streamed answer.
        if (!_panelFollowed && _list.ItemsPanelRoot is { } panel)
        {
            _panelFollowed = true;
            panel.SizeChanged += (_, _) => StayAtEnd();
        }
    }

    private void StayAtEnd()
    {
        if (!_released && (_atBottom || PinEnd) && _scroll is { } scroll)
            scroll.ChangeView(null, scroll.ScrollableHeight, null, disableAnimation: true);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(element, index);
            if ((child as ScrollViewer ?? FindScrollViewer(child)) is { } found)
                return found;
        }

        return null;
    }

    /// <summary>One entry's item of the list: its id only (the entry itself is replaced on every streamed piece).</summary>
    private sealed class ChatRow(Guid id)
    {
        internal Guid Id { get; } = id;

        public override string ToString() => string.Empty;
    }

    private void OnSetupChanged(object? sender, EventArgs e)
    {
        if (_released)
            return;
        ShowState();
        ShowComposer();
        ShowSuggestions();
        ShowAttachments();
    }

    // MARK: Attachments

    private static ScrollViewer SidewaysRow(StackPanel row) => new()
    {
        Content = row,
        HorizontalScrollMode = ScrollMode.Enabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
        VerticalScrollMode = ScrollMode.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    /// <summary>The chips of the attached references, each with an x, and the quick actions they offer (enabled while
    /// the AI is ready); nothing shows without an attachment.</summary>
    private void ShowAttachments()
    {
        IReadOnlyList<AIChatReference> attachments = _model.Attachments;
        _attachments.Visibility = Show(attachments.Count > 0);
        if (!_shownAttachments.SequenceEqual(attachments))
        {
            _shownAttachments = [.. attachments];
            _chips.Children.Clear();
            foreach (AIChatReference reference in attachments)
                _chips.Children.Add(Chip(reference));
            _actions.Children.Clear();
            foreach (AIQuickAction action in _model.QuickActions)
            {
                var button = new Button
                {
                    Content = action.Label,
                    FontSize = 12,
                    MinHeight = 0,
                    Height = 22,
                    Padding = new Thickness(10, 0, 10, 1),
                    CornerRadius = new CornerRadius(11),
                };
                ToolTipService.SetToolTip(button, "Ask in a new chat about the attached changes");
                AutomationProperties.SetName(button, action.Label);
                button.Click += (_, _) =>
                {
                    if (!_setup.IsReady)
                        return;
                    _model.RunQuickAction(action);
                    FocusComposer();
                };
                _actions.Children.Add(button);
            }
        }

        _actionsRow.Visibility = Show(_actions.Children.Count > 0);
        bool ready = _setup.IsReady;
        foreach (UIElement child in _actions.Children)
            ((Button)child).IsEnabled = ready;
    }

    /// <summary>One attached reference: its label (UI only, made safe to show) and an x that removes it.</summary>
    private Border Chip(AIChatReference reference)
    {
        string label = DisplayText.Sanitize(reference.Label);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 12,
            MaxWidth = 200,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Button remove = PrUi.IconButton("", "Remove", "Remove " + label, 8);
        remove.Click += (_, _) => _model.Detach(reference);
        row.Children.Add(remove);
        var chip = new Border
        {
            Child = row,
            Height = 22,
            Padding = new Thickness(9, 0, 3, 0),
            CornerRadius = new CornerRadius(11),
            Background = PaletteResources.Brush("TabFillBrush"),
        };
        ToolTipService.SetToolTip(chip, label);
        return chip;
    }

    // MARK: Suggestions

    /// <summary>The empty chat's suggestions, one per row: a click sends one at once. Hidden once the draft has
    /// text.</summary>
    private void ShowSuggestions()
    {
        string[] titles = _readsRepository
            ? ["Summarize the last commits", "Make the commit rows compact", "Turn on Wrap Long Lines", "Where do I set my API key?"]
            : ["Make the commit rows compact", "Turn on Wrap Long Lines", "Where do I set my API key?"];
        bool enabled = _setup.IsReady && !_model.IsGenerating;
        if (_suggestions.Children.Count != titles.Length)
        {
            _suggestions.Children.Clear();
            foreach (string title in titles)
            {
                var button = new Button
                {
                    Content = title,
                    FontSize = 12,
                    MinHeight = 0,
                    Height = 22,
                    Padding = new Thickness(10, 0, 10, 1),
                    CornerRadius = new CornerRadius(11),
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                ToolTipService.SetToolTip(button, "Ask this in the chat");
                AutomationProperties.SetName(button, "Ask: " + title);
                button.Click += (_, _) => _model.Ask(title);
                _suggestions.Children.Add(button);
            }
        }

        foreach (UIElement child in _suggestions.Children)
            ((Button)child).IsEnabled = enabled;
        _suggestions.Visibility = Show(_model.Draft.Length == 0);
    }

    private async Task ReadReadsRepositoryAsync()
    {
        Preferences preferences = _manager.Preferences;
        try
        {
            bool reads = await Task.Run(() => preferences.Get<bool>(PrefKey.AiChatReadsRepository));
            if (_released || reads == _readsRepository)
                return;
            _readsRepository = reads;
            ShowSuggestions();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("AIChatPanel (reads repository not read)", error);
        }
    }

    /// <summary>Raised on the write worker for every key: the switch is read there, shown on the UI thread.</summary>
    private void OnPreferenceChanged(PrefKey key)
    {
        if (key != PrefKey.AiChatReadsRepository)
            return;
        bool reads = _manager.Preferences.Get<bool>(PrefKey.AiChatReadsRepository);
        _dispatcher.TryEnqueue(() =>
        {
            if (_released || reads == _readsRepository)
                return;
            _readsRepository = reads;
            ShowSuggestions();
        });
    }

    // MARK: Composer

    private void ShowComposer()
    {
        bool ready = _setup.IsReady;
        _box.IsEnabled = ready;
        _stop.Visibility = Show(_model.IsGenerating);
        _send.Visibility = Show(!_model.IsGenerating);
        _send.IsEnabled = ready && !string.IsNullOrWhiteSpace(_model.Draft);
        _newChat.IsEnabled = _model.Entries.Count > 0;
        // The model cleared the draft (a send): the box follows.
        if (_model.Draft.Length == 0 && _box.Text.Length > 0)
            SetBoxText("");
    }

    private void SetBoxText(string text)
    {
        _settingText = true;
        try
        {
            _box.Text = text;
        }
        finally
        {
            _settingText = false;
        }
    }

    private void OnBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_settingText)
            return;
        _model.Draft = PrUi.BoxText(_box);
        _send.IsEnabled = _setup.IsReady && !string.IsNullOrWhiteSpace(_model.Draft);
        _suggestions.Visibility = Show(_model.Draft.Length == 0);
    }

    /// <summary>Enter sends; Shift+Enter is the box's own new line; Enter while an input method composes confirms
    /// it.</summary>
    private void OnBoxPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || _composing
            || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down))
            return;
        e.Handled = true;
        Send();
    }

    private void Send()
    {
        if (!_setup.IsReady)
            return;
        _model.Draft = PrUi.BoxText(_box);
        _model.Send();
        ShowComposer();
    }

    private void FocusComposer()
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (!_released && _box.IsEnabled && Visibility == Visibility.Visible)
                _box.Focus(FocusState.Programmatic);
        });
    }

    // MARK: History

    /// <summary>The saved chats, newest first: a click opens one, the trash deletes it. A placeholder until the list is
    /// read.</summary>
    private void ShowHistory()
    {
        _historyBody.Children.Clear();
        _historyBody.Children.Add(new TextBlock
        {
            Text = "Chat history",
            FontSize = 12,
            Opacity = 0.6,
            Margin = new Thickness(8, 0, 8, 0),
        });
        if (!_model.ConversationsLoaded)
        {
            var placeholder = new Grid { Padding = new Thickness(8) };
            var bars = new StackPanel { Spacing = 12 };
            foreach (double fraction in new[] { 0.8, 0.6, 0.7 })
                bars.Children.Add(PrUi.SkeletonBar(280 * fraction, 12));
            placeholder.Children.Add(bars);
            ProgressRing spinner = PrUi.Spinner();
            spinner.HorizontalAlignment = HorizontalAlignment.Center;
            AutomationProperties.SetName(spinner, "Loading saved chats");
            placeholder.Children.Add(spinner);
            PrUi.SetSpinner(spinner, true);
            _historyBody.Children.Add(placeholder);
            return;
        }

        if (_model.Conversations.Count == 0)
        {
            _historyBody.Children.Add(new TextBlock { Text = "No saved chats yet", Opacity = 0.6, Margin = new Thickness(8, 0, 8, 4) });
            return;
        }

        var dates = new GraphDateFormatter(_manager.GraphLook.DateFormat);
        var rows = new StackPanel { Spacing = 2 };
        foreach (AIChatSummary conversation in _model.Conversations)
            rows.Children.Add(HistoryRow(conversation, dates.Format(conversation.UpdatedAt)));
        _historyBody.Children.Add(new ScrollViewer { Content = rows, MaxHeight = 360 });
    }

    private Grid HistoryRow(AIChatSummary conversation, string date)
    {
        string title = conversation.Title.Length == 0 ? "Untitled chat" : conversation.Title;
        bool current = conversation.Id == _model.ConversationId;
        var row = new Grid
        {
            Padding = new Thickness(8, 5, 8, 5),
            ColumnSpacing = 8,
            CornerRadius = new CornerRadius(8),
            Background = current
                ? new SolidColorBrush(PaletteResources.Color("SelectedFillColor"))
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(new TextBlock
        {
            Text = title,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        });
        text.Children.Add(new TextBlock { Text = date, FontSize = 11, Opacity = 0.6 });
        var open = new Button
        {
            Content = text,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
        };
        Brush clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        TabStrip.StyleButton(open, clear, clear, clear);
        AutomationProperties.SetName(open, title);
        open.Click += (_, _) =>
        {
            _model.Open(conversation.Id);
            _historyFlyout.Hide();
            FocusComposer();
        };
        row.Children.Add(open);
        Button delete = PrUi.IconButton("", "Delete chat", "Delete chat " + title, 12);
        delete.Opacity = 0;
        delete.Click += (_, _) => _model.Delete(conversation.Id);
        Grid.SetColumn(delete, 1);
        row.Children.Add(delete);
        Brush hover = PaletteResources.Brush("HoverFillBrush");
        row.PointerEntered += (_, _) =>
        {
            delete.Opacity = 1;
            if (!current)
                row.Background = hover;
        };
        row.PointerExited += (_, _) =>
        {
            delete.Opacity = 0;
            if (!current)
                row.Background = clear;
        };
        // Reachable by the keyboard: the trash shows while it has the focus.
        delete.GotFocus += (_, _) => delete.Opacity = 1;
        delete.LostFocus += (_, _) => delete.Opacity = 0;
        return row;
    }
}
