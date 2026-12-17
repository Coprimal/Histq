// Catch Up's card: the branches and authors of the candidate commits (all checked by default), what the filters keep
// (commits, files, lines, about how many tokens) and Summarize, which sends the list to the tab's AI chat
// (`RepoTabSession.CatchUpInChat`). It opens on the click with a same-shape placeholder; the content shows once the
// first build (`CatchUpRequest`) finished. Ported from CatchUpSheet.swift at ee39bcc.
//
// Windows:
// - The card is a Popup over the window (a scrim and the card), as the result card is (AIResultSheet.cs): it takes the
//   keyboard focus, keeps Tab inside itself, handles Escape (Cancel) and Enter (Summarize, or Send Anyway) itself,
//   gives the focus back when it closes, and holds the window's DialogGate while it shows. Cancel has the focus until
//   Summarize can first be pressed, which then takes it from Cancel (the default action), so Enter sends.
// - The branch and author lists are virtualized (M11 task 14.1; the Mac's LazyVStack): a ListView 160 epx tall whose
//   containers each keep one check box row, filled from the item it shows; only the rows in view or near it are made,
//   so a repo with thousands of branches opens the sheet at once. A list is given new items only when a build lists
//   other keys than shown (the filters never change the lists), so a check stays where it is; a check box shows its
//   new state in its own click, the summary dims until that state's build finished, and a build's checks are set on
//   the rows made (the others take theirs when they are made).
// - Branch names, author names and emails are repo content: plain TextBlock text, made safe to show
//   (DisplayText.Sanitize).
// - The warning level and "Let the chat read the repository" are the ones the latest build read (off the UI thread);
//   the Mac reads UserDefaults while drawing.
// - The placeholder's spinner fades in after SpinnerDelay (PrUi.SetSpinner); the Mac's UITiming lines are not
//   written.
using System.Globalization;
using Histq.App.AI.Chat;
using Histq.App.Hosting;
using Histq.App.Repo;
using Histq.App.Shell.Dialogs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.AI;

/// <summary>
/// Catch Up's card over the window (the Mac's <c>CatchUpSheet</c>). Made and shown by
/// <see cref="RepoTabSession.OpenCatchUp(XamlRoot, string)"/> in the click's call, closed by
/// <see cref="RepoTabSession.CloseCatchUp"/>. UI thread.
/// </summary>
internal sealed partial class CatchUpSheet : Grid
{
    private const string Title = "Catch Up";
    private const double CardWidth = 560;

    /// <summary>Each list's height, loaded or not, so a repo with many branches scrolls and the placeholder has the
    /// same shape.</summary>
    private const double ListHeight = 160;

    /// <summary>The card's distance from the window's edges at least.</summary>
    private const double EdgeMargin = 24;

    private const string BranchGlyph = "";
    private const string AuthorsGlyph = "";
    private const string WarningGlyph = "";
    private const string SendHelp = "Send this list to the AI chat and summarize it";

    private readonly XamlRoot _root;
    private readonly RepoTabSession _session;
    private readonly CatchUpRequest _request;
    private readonly AISetup _setup = AISetup.Shared;
    private readonly Popup _popup;
    private readonly Border _card;
    private readonly RowList _branches;
    private readonly RowList _authors;
    private readonly StackPanel _summary;
    private readonly TextBlock _error;
    private readonly TextBlock _noMatch;
    private readonly TextBlock _counts;
    private readonly TextBlock _capped;
    private readonly StackPanel _warning;
    private readonly TextBlock _warningText;
    private readonly StackPanel _placeholder;
    private readonly ProgressRing _spinner;
    private readonly TextBlock _setUpHint;
    private readonly TextBlock _readsCaption;
    private readonly Button _cancel;
    private readonly Button _send;
    private readonly Border _sendTip;

    /// <summary>What had the focus when the card opened: it gets it back when the card closes.</summary>
    private readonly FrameworkElement? _restoreFocus;

    private bool _closed;

    /// <summary>The card holds the window's dialog gate: released when it closes.</summary>
    private bool _holdsGate;

    /// <summary>Summarize could be pressed at the last draw (QA: told once per change to true).</summary>
    private bool _couldSend;

    /// <summary>A build was running at the last draw (QA: its end is told once).</summary>
    private bool _wasBuilding;

    private CatchUpSheet(XamlRoot root, RepoTabSession session, CatchUpRequest request)
    {
        _root = root;
        _session = session;
        _request = request;
        Background = new SolidColorBrush(PaletteResources.Color("ScrimColor"));
        TabFocusNavigation = KeyboardNavigationMode.Cycle;

        _card = new Border
        {
            Width = CardWidth,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(1),
            BorderBrush = PaletteResources.Brush("RaisedRimBrush"),
            Background = new SolidColorBrush(PaletteResources.Color("SheetCardOpaqueColor")),
        };
        AutomationProperties.SetName(_card, Title);
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _card.Child = layout;
        Children.Add(_card);

        // Header: the sparkles and the title.
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Padding = new Thickness(16, 14, 16, 12),
        };
        FrameworkElement sparkles = AIChatBubble.Sparkles(16, new SolidColorBrush(Microsoft.UI.Colors.White));
        sparkles.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(sparkles);
        var heading = new TextBlock { Text = Title, FontSize = 15, FontWeight = FontWeights.SemiBold };
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        header.Children.Add(heading);
        layout.Children.Add(header);

        // The two lists side by side, the summary, then the captions.
        var body = new StackPanel { Spacing = 10, Margin = new Thickness(16, 0, 16, 0) };
        var lists = new Grid { ColumnSpacing = 10 };
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        lists.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _branches = new RowList("Branches", BranchGlyph, this, branches: true);
        _authors = new RowList("Authors", AuthorsGlyph, this, branches: false);
        Grid.SetColumn(_authors.Card, 1);
        lists.Children.Add(_branches.Card);
        lists.Children.Add(_authors.Card);
        body.Children.Add(lists);

        _summary = new StackPanel { Spacing = 4 };
        _error = PlainText();
        _error.Foreground = new SolidColorBrush(AIChatMessageView.ErrorTone);
        _noMatch = PlainText();
        _noMatch.Opacity = 0.6;
        _counts = PlainText();
        _capped = PlainText();
        _capped.Opacity = 0.6;
        var tone = new SolidColorBrush(PaletteResources.Color("ConflictToneColor"));
        _warning = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Visibility = Visibility.Collapsed,
        };
        _warning.Children.Add(new FontIcon
        {
            Glyph = WarningGlyph,
            FontSize = 13,
            Foreground = tone,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        });
        _warningText = PlainText();
        _warningText.Foreground = tone;
        _warningText.Visibility = Visibility.Visible;
        _warningText.MaxWidth = CardWidth - 32 - 19;
        _warning.Children.Add(_warningText);
        _spinner = PrUi.Spinner();
        AutomationProperties.SetName(_spinner, "Reading the commits");
        _placeholder = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, MinHeight = 18 };
        _placeholder.Children.Add(_spinner);
        _placeholder.Children.Add(PrUi.SkeletonBar((CardWidth - 32 - 20) * 0.6, 12));
        foreach (UIElement part in new UIElement[] { _error, _noMatch, _counts, _capped, _warning, _placeholder })
            _summary.Children.Add(part);
        body.Children.Add(_summary);

        var captions = new StackPanel { Spacing = 2 };
        _setUpHint = Caption(AISetup.SetUpHint);
        captions.Children.Add(_setUpHint);
        captions.Children.Add(Caption("Hidden branches are not included."));
        _readsCaption = Caption("");
        captions.Children.Add(_readsCaption);
        body.Children.Add(captions);
        Grid.SetRow(body, 1);
        layout.Children.Add(body);

        // The footer: Cancel, then Summarize (Send Anyway above the warning level).
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(16, 14, 16, 16),
        };
        Grid.SetRow(footer, 2);
        _cancel = PrUi.TextButton("Cancel");
        ToolTipService.SetToolTip(_cancel, "Close without sending anything");
        _cancel.Click += (_, _) => Cancel();
        _send = PrUi.TextButton("Summarize", prominent: true);
        _send.Click += (_, _) => Summarize();
        // A greyed button shows no tooltip: its hit-testable holder carries it.
        _sendTip = new Border { Child = _send, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        footer.Children.Add(_cancel);
        footer.Children.Add(_sendTip);
        layout.Children.Add(footer);

        KeyDown += OnKeyDown;
        Loaded += (_, _) =>
        {
            if (!_closed)
                _cancel.Focus(FocusState.Programmatic);
        };

        _restoreFocus = FocusManager.GetFocusedElement(root) as FrameworkElement;
        _popup = new Popup { Child = this, XamlRoot = root, IsLightDismissEnabled = false };
        _request.Changed += Show;
        _setup.Changed += OnSetupChanged;
        _setup.LoadKeysIfNeeded();
        _root.Changed += OnRootChanged;
        Resize();
        Show();
    }

    /// <summary>QA: the sheet was shown, in the click's call, after its first build started.</summary>
    partial void QaShown();

    /// <summary>QA: a build finished: with <paramref name="error"/> (shown, safe to show) or without.</summary>
    partial void QaBuilt(string? error);

    /// <summary>QA: Summarize can be pressed now (a build finished with commits to send, and AI is ready): what it
    /// sends (the Mac's <c>catch-up commits=&lt;n&gt; bytes=&lt;b&gt; tokens=&lt;t&gt;</c>: the commits in the list,
    /// the UTF-8 bytes of the hidden context and the estimate). Told once each time it becomes pressable.</summary>
    partial void QaReady(int commits, int bytes, int tokens);

    /// <summary>QA: Summarize (or Send Anyway) is sending this list, just before the sheet closes.</summary>
    partial void QaSent(int commits, int bytes, int tokens);

    /// <summary>QA: an action of the sheet (<c>summarize</c>, <c>cancel</c>, <c>escape</c>), before it runs.</summary>
    partial void QaAction(string action);

    /// <summary>Opens the sheet of <paramref name="request"/> over <paramref name="root"/>'s window, in this call,
    /// holding the window's <see cref="DialogGate"/> while it shows (the caller opens it only while no other dialog holds
    /// the gate, <see cref="RepoTabSession.OpenCatchUp(XamlRoot, string)"/>). The caller tells
    /// <see cref="AnnounceShown"/> once it holds the sheet and started the request.</summary>
    internal static CatchUpSheet Show(XamlRoot root, RepoTabSession session, CatchUpRequest request)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);
        var sheet = new CatchUpSheet(root, session, request);
        sheet._holdsGate = DialogGate.TryEnter(root);
        sheet._popup.IsOpen = true;
        return sheet;
    }

    /// <summary>The sheet shows and its first build started (RepoTabSession.OpenCatchUp, in the click's call): the QA
    /// hook may close it, the tab or the window from here.</summary>
    internal void AnnounceShown()
    {
        if (!_closed)
            QaShown();
    }

    /// <summary>The request this sheet shows.</summary>
    internal CatchUpRequest Request => _request;

    /// <summary>The sheet is closed (it is gone from the window).</summary>
    internal bool IsClosed => _closed;

    /// <summary>The summary's placeholder shows (no build finished yet).</summary>
    internal bool ShowsPlaceholder => _placeholder.Visibility == Visibility.Visible;

    /// <summary>Summarize or Send Anyway can be pressed: a build finished with commits to send and AI is
    /// ready.</summary>
    internal bool CanSummarize => !_closed && _request.CanSend && _setup.IsReady;

    // MARK: Actions (the buttons, Escape and Enter; QA seams call them as the buttons do)

    /// <summary>Summarize (Send Anyway above the warning level): sends the list to the tab's chat and closes the
    /// sheet. Nothing while it can't send.</summary>
    internal void Summarize()
    {
        if (!CanSummarize || _request.Prebuilt is null)
            return;
        QaAction("summarize");
        QaSent(_request.Included, _request.ContextBytes, _request.EstimatedTokens);
        _session.CatchUpInChat();
    }

    /// <summary>Cancel: stops the build in flight and closes the sheet; nothing is sent.</summary>
    internal void Cancel()
    {
        if (_closed)
            return;
        QaAction("cancel");
        _session.CloseCatchUp();
    }

    /// <summary>Takes the sheet out of the window and gives the focus back (<see cref="RepoTabSession.CloseCatchUp"/>,
    /// which cancels the build first). Once.</summary>
    internal void Dismiss()
    {
        if (_closed)
            return;
        _closed = true;
        _request.Changed -= Show;
        _setup.Changed -= OnSetupChanged;
        _root.Changed -= OnRootChanged;
        PrUi.SetSpinner(_spinner, false);
        _popup.IsOpen = false;
        _popup.Child = null;
        if (_holdsGate)
        {
            _holdsGate = false;
            DialogGate.Exit(_root);
        }

        if (_restoreFocus is { IsLoaded: true } element && ReferenceEquals(element.XamlRoot, _root))
            element.Focus(FocusState.Programmatic);
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_closed)
            return;
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            QaAction("escape");
            _session.CloseCatchUp();
        }
        else if (args.Key == VirtualKey.Enter && args.OriginalSource is not ButtonBase && CanSummarize)
        {
            // A focused button or check box takes its own Enter; anywhere else in the card Enter is Summarize.
            args.Handled = true;
            Summarize();
        }
    }

    // MARK: Drawing

    private void OnSetupChanged(object? sender, EventArgs e) => Show();

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Resize();

    private void Resize()
    {
        Width = _root.Size.Width;
        Height = _root.Size.Height;
        _card.MaxHeight = Math.Max(0, _root.Size.Height - 2 * EdgeMargin);
    }

    /// <summary>Draws the request as it is now: the lists, the summary, the captions and the footer.</summary>
    private void Show()
    {
        if (_closed)
            return;
        CatchUpRequest request = _request;
        bool loaded = request.Loaded;
        _branches.Show(loaded, request.Branches.Select(tip => new RowList.Item(
            tip.RefName, DisplayText.Sanitize(tip.Name), null, DisplayText.Sanitize(tip.Name),
            tip.RefName.StartsWith("refs/remotes/", StringComparison.Ordinal), request.IsCheckedBranch(tip.RefName)))
            .ToList());
        _authors.Show(loaded, request.Authors.Select(author => new RowList.Item(
            author.Key, DisplayText.Sanitize(author.Name), Number(author.Count), DisplayText.Sanitize(author.Email),
            Secondary: false, request.IsCheckedAuthor(author.Key))).ToList());
        ShowSummary();

        bool ready = _setup.IsReady;
        _setUpHint.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        SetText(_readsCaption, request.ReadsRepository
            ? "Follow-up questions and each git read the AI makes resend this list; they are not counted here."
            : "Follow-up questions resend this list; they are not counted here.");
        string send = request.OverThreshold ? "Send Anyway" : "Summarize";
        if (!string.Equals(AutomationProperties.GetName(_send), send, StringComparison.Ordinal))
            PrUi.SetTitle(_send, send);
        bool canSend = request.CanSend && ready;
        _send.IsEnabled = canSend;
        Histq.App.Shell.CommandBar.SetTip(_send, _sendTip, ready ? SendHelp : AISetup.SetUpHint);
        bool building = request.Building;
        bool built = _wasBuilding && !building && loaded;
        _wasBuilding = building;
        if (built)
            QaBuilt(request.Error);
        if (canSend && !_couldSend && !_closed)
        {
            // Summarize is the default action: it takes the focus from Cancel, so Enter sends.
            if (ReferenceEquals(FocusManager.GetFocusedElement(_root), _cancel))
                _send.Focus(FocusState.Programmatic);
            QaReady(request.Included, request.ContextBytes, request.EstimatedTokens);
        }

        _couldSend = canSend;
    }

    /// <summary>What the filters keep, or why nothing can be sent; dimmed while a filter change rebuilds it. Until the
    /// first build finished, a placeholder line and a spinner that shows after SpinnerDelay.</summary>
    private void ShowSummary()
    {
        CatchUpRequest request = _request;
        string? error = request.Error;
        AIPrompts.CatchUpContext? context = request.Loaded ? request.Context : null;
        bool placeholder = error is null && context is null;
        SetText(_error, error ?? "");
        SetText(_noMatch, context is { Included: 0 } ? "No commit matches these branches and authors." : "");
        bool some = context is { Included: > 0 };
        SetText(_counts, some ? Counts(context!, request.EstimatedTokens) : "");
        SetText(_capped, some && request.Included < request.Total
            ? $"Summarizing the newest {Number(request.Included)} of {Number(request.Total)} commits."
            : "");
        bool warn = some && request.OverThreshold;
        if (warn)
        {
            _warningText.Text = $"About {Number(request.EstimatedTokens)} tokens, above your warning level of "
                + $"{Number(request.WarnTokens)} (Settings › AI › Chat).";
        }

        _warning.Visibility = warn ? Visibility.Visible : Visibility.Collapsed;
        _placeholder.Visibility = placeholder ? Visibility.Visible : Visibility.Collapsed;
        PrUi.SetSpinner(_spinner, placeholder);
        _summary.Opacity = request.Loaded && request.Building ? 0.5 : 1;
    }

    /// <summary>"12 commits · 40 files · +1,200 −300 · about 9,000 tokens".</summary>
    private static string Counts(AIPrompts.CatchUpContext context, int tokens)
    {
        static string Count(int value, string noun) => $"{Number(value)} {noun}{(value == 1 ? "" : "s")}";
        return string.Join(" · ",
            Count(context.Included, "commit"), Count(context.Files, "file"),
            $"+{Number(context.Added)} −{Number(context.Deleted)}", $"about {Number(tokens)} tokens");
    }

    private static string Number(int value) => value.ToString("N0", CultureInfo.CurrentCulture);

    private static void SetText(TextBlock block, string text)
    {
        if (!string.Equals(block.Text, text, StringComparison.Ordinal))
            block.Text = text;
        block.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Plain, selectable, wrapped text: repo content and errors are never parsed.</summary>
    private static TextBlock PlainText() => new()
    {
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true,
        Visibility = Visibility.Collapsed,
    };

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Opacity = 0.6,
        TextWrapping = TextWrapping.Wrap,
    };

    protected override AutomationPeer OnCreateAutomationPeer() => new SheetAutomationPeer(this);

    /// <summary>
    /// One list card (the Mac's <c>listCard</c>): its title with the count, All and None, and a virtualized list of check
    /// boxes, <see cref="ListHeight"/> tall; until the first build finished, the same card with an empty body. The items
    /// are replaced only when the listed keys change; otherwise only their checks are set.
    /// </summary>
    private sealed class RowList
    {
        /// <summary>A row: <paramref name="Key"/> (a full ref name or an author key), its text and trailing count (both
        /// safe to show), its tooltip, whether it is dimmed (a remote branch) and checked.</summary>
        internal sealed record Item(
            string Key, string Text, string? Trailing, string Tip, bool Secondary, bool Checked);

        private readonly CatchUpSheet _sheet;
        private readonly bool _isBranches;
        private readonly string _title;
        private readonly TextBlock _count;
        private readonly Button _all;
        private readonly Button _none;
        private readonly ListView _list;

        /// <summary>The items shown (the list's source; a check is set in place).</summary>
        private List<Item> _items = [];

        /// <summary>The rows made now, each with the index of the item it shows.</summary>
        private readonly HashSet<Row> _made = [];

        public RowList(string title, string glyph, CatchUpSheet sheet, bool branches)
        {
            _sheet = sheet;
            _isBranches = branches;
            _title = title;
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            heading.Children.Add(PrUi.HeaderTitle(title));
            _count = PrUi.Secondary("");
            heading.Children.Add(_count);
            var accessory = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            _all = SmallButton("All", $"Check every {(branches ? "branch" : "author")}");
            _all.Click += (_, _) => CheckAll(true);
            _none = SmallButton("None", $"Uncheck every {(branches ? "branch" : "author")}");
            _none.Click += (_, _) => CheckAll(false);
            accessory.Children.Add(_all);
            accessory.Children.Add(_none);
            _list = new ListView
            {
                Height = ListHeight,
                SelectionMode = ListViewSelectionMode.None,
                IsItemClickEnabled = false,
                // The check boxes are the stops, as the rows of a plain list were.
                TabNavigation = KeyboardNavigationMode.Local,
                ItemContainerTransitions = new TransitionCollection(),
            };
            AutomationProperties.SetName(_list, title);
            ScrollViewer.SetHorizontalScrollMode(_list, ScrollMode.Disabled);
            ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
            var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            foreach (string key in new[] { "ListViewItemBackgroundPointerOver", "ListViewItemBackgroundPressed" })
                _list.Resources[key] = clear;
            _list.ChoosingItemContainer += OnChoosingContainer;
            _list.ContainerContentChanging += OnContainerChanging;
            Card = PrUi.SectionCard(heading, glyph, accessory, _list);
            AutomationProperties.SetName(Card, title);
        }

        public Border Card { get; }

        /// <summary>Shows <paramref name="items"/> once <paramref name="loaded"/>; an empty body and no count
        /// before.</summary>
        public void Show(bool loaded, IReadOnlyList<Item> items)
        {
            string count = loaded ? Number(items.Count) : "";
            if (!string.Equals(_count.Text, count, StringComparison.Ordinal))
                _count.Text = count;
            bool enabled = loaded && items.Count > 0;
            _all.IsEnabled = enabled;
            _none.IsEnabled = enabled;
            if (!loaded)
                return;
            bool same = _items.Count == items.Count
                && _items.Select(item => item.Key).SequenceEqual(items.Select(item => item.Key), StringComparer.Ordinal);
            if (!same)
            {
                _made.Clear();
                _items = [.. items];
                _list.ItemsSource = _items;
                AutomationProperties.SetName(_list, $"{_title}, {Number(items.Count)}");
                return;
            }

            for (int index = 0; index < items.Count; index++)
                _items[index] = items[index];
            foreach (Row row in _made)
            {
                if (row.Index < _items.Count && row.Box.IsChecked != _items[row.Index].Checked)
                    row.Box.IsChecked = _items[row.Index].Checked;
            }
        }

        /// <summary>Each container is made here with its own row (no XAML template), kept in its Tag.</summary>
        private void OnChoosingContainer(ListViewBase sender, ChoosingItemContainerEventArgs args)
        {
            // A reused container keeps its row; prepared either way, or the list sets the item as its Content.
            if (args.ItemContainer is ListViewItem { Tag: Row })
            {
                args.IsContainerPrepared = true;
                return;
            }

            var row = new Row(this);
            args.ItemContainer = new ListViewItem
            {
                Content = row.Box,
                Tag = row,
                MinHeight = 0,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 0, 4),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                IsTabStop = false,
                UseSystemFocusVisuals = false,
            };
            args.IsContainerPrepared = true;
        }

        /// <summary>A container shows an item: its row filled from that item alone (its key, texts, tooltip, dimming and
        /// check); one going to the recycle queue is no longer made.</summary>
        private void OnContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.ItemContainer is not ListViewItem { Tag: Row row })
                return;
            if (args.InRecycleQueue || args.Item is not Item item)
            {
                _made.Remove(row);
                return;
            }

            row.Fill(item, args.ItemIndex);
            _made.Add(row);
            args.Handled = true;
        }

        private void Toggle(string key)
        {
            if (_sheet._closed)
                return;
            if (_isBranches)
                _sheet._request.ToggleBranch(key);
            else
                _sheet._request.ToggleAuthor(key);
        }

        private void CheckAll(bool on)
        {
            if (_sheet._closed)
                return;
            if (_isBranches)
                _sheet._request.CheckAllBranches(on);
            else
                _sheet._request.CheckAllAuthors(on);
        }

        private static Button SmallButton(string title, string tip)
        {
            var button = new Button
            {
                Content = title,
                FontSize = 12,
                MinWidth = 0,
                MinHeight = 0,
                Padding = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(10),
            };
            ToolTipService.SetToolTip(button, tip);
            AutomationProperties.SetName(button, title);
            AutomationProperties.SetHelpText(button, tip);
            return button;
        }

        /// <summary>One check box row of a container: the text (trimmed, dimmed for a remote branch) and a trailing
        /// count; its click toggles the key it shows at that moment.</summary>
        private sealed class Row
        {
            private readonly TextBlock _text = new()
            {
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
            };

            private readonly TextBlock _number = new() { Opacity = 0.6, Visibility = Visibility.Collapsed };
            private string _key = "";

            internal Row(RowList list)
            {
                var grid = new Grid { ColumnSpacing = 6 };
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.Children.Add(_text);
                Grid.SetColumn(_number, 1);
                grid.Children.Add(_number);
                Box = new CheckBox
                {
                    Content = grid,
                    MinWidth = 0,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                };
                Box.Click += (_, _) => list.Toggle(_key);
            }

            internal CheckBox Box { get; }

            /// <summary>The index of the item shown.</summary>
            internal int Index { get; private set; }

            internal void Fill(Item item, int index)
            {
                _key = item.Key;
                Index = index;
                _text.Text = item.Text;
                _text.Opacity = item.Secondary ? 0.6 : 1;
                _number.Text = item.Trailing ?? "";
                _number.Visibility = item.Trailing is null ? Visibility.Collapsed : Visibility.Visible;
                if (Box.IsChecked != item.Checked)
                    Box.IsChecked = item.Checked;
                ToolTipService.SetToolTip(Box, item.Tip);
                AutomationProperties.SetName(Box, DisplayText.ForAutomation(
                    item.Trailing is null ? item.Text : $"{item.Text}, {item.Trailing}"));
            }
        }
    }

    /// <summary>The card in UI Automation: a Window-like pane named by its title, so vmpal_tree finds its buttons under
    /// it.</summary>
    private sealed partial class SheetAutomationPeer(CatchUpSheet owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;

        protected override string GetClassNameCore() => nameof(CatchUpSheet);

        protected override string GetNameCore() => Title;

        protected override bool IsControlElementCore() => true;
    }
}
