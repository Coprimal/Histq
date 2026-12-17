using System.Globalization;
using System.Runtime.InteropServices;
using Histq.App.AI;
using Histq.App.Settings;
using Histq.App.Shell.Tabs;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Histq.App.Shell;

/// <summary>A toast's look and time on screen (OperationToast.Kind, App/Window/ToastHost.swift 22 at 888c259):
/// <see cref="Warning"/> ran, but something needs a look (changes kept in a stash, a busy clipboard).</summary>
public enum ToastKind
{
    Success,
    Failure,
    Warning,
}

/// <summary>
/// The window's toasts at its bottom right (ported from App/Window/ToastHost.swift at 888c259): a card per outcome, of
/// a kind (<see cref="ToastKind"/>; the Mac's icon and lane color: a green check for a success, an orange mark for a
/// warning, a red one for a failure), newest at the bottom, at most <see cref="Limit"/> (a new one pushes the oldest
/// out, the oldest without an action first). A card shows its title, its detail (a failure's hint, its lines kept) and,
/// for a failure, the first <see cref="MessageLines"/> lines of git's message, whose whole text (with the title and the
/// detail) a Copy button puts on the clipboard, off the UI thread. Each closes by itself, a success after
/// <see cref="SuccessDuration"/>, a failure or a warning after <see cref="Duration"/> (Mac 127); the pointer over the
/// cards holds every timer until it leaves. A card may carry one <see cref="ToastAction"/> (a failed fetch's "Trust
/// Host…"): its button under the text, and the card then has no timer: it stays until dismissed or its action runs.
/// A card may have an owner (a tab's layout) and a key (the host of a Trust Host card): the same kind, title, detail,
/// message, owner and key again restarts that card instead of stacking a copy, so two tabs never share one; a new card
/// with an owner's key replaces that owner's card with the key, so a tab has one Trust Host card per host. A card
/// outlives its layout (its tab closed, or unmounted from keep-alive; <see cref="ReleaseOwned"/>), as the Mac's toasts
/// are the window's (WindowModel.showToast, WindowModel.swift 258-287 at d4ecc67): it stays on screen without the
/// buttons that ran in that layout's session (its action, Ask AI), which is gone, and closes by itself from then on. A
/// failure card may carry Ask AI (an operation's failure, ToastHost.swift 6, 33-34, 233-249 at ee39bcc): a sparkles
/// button before Copy, drawn only while Settings › AI's "Show AI features" is on and disabled with the set-up hint
/// until a provider is ready (<see cref="AIHookButton"/>, QA seam <c>ask-ai</c>; <see cref="ToastAskAI"/>, its tooltip
/// naming a failed commit's message when that goes too); a click opens the tab's chat on it and the card stays, its own
/// action still usable. Settings › General › Notifications
/// (<see cref="PrefKey.ToastLevel"/>, <see cref="FollowLevel"/>): "errors" hides the success cards, in one place
/// (<see cref="Add"/>), never a failure, a warning or a card with an action. Every text is sanitized
/// (<see cref="DisplayText"/>): it reaches UI Automation's live region too. Only the cards take clicks. Call on the UI
/// thread.
/// </summary>
public sealed partial class ToastHost : StackPanel
{
    /// <summary>The most cards on screen at once (the Mac's limit).</summary>
    private const int Limit = 3;

    private const double CardWidth = 320;

    /// <summary>The most text elements of a title and of each line of a detail.</summary>
    private const int TitleLimit = 120;

    private const int DetailLimit = 300;

    /// <summary>The most lines of a detail kept, a guard only (a hint is one line or two).</summary>
    private const int DetailLines = 24;

    /// <summary>The detail's rows on the card (wrapped lines count), the last cut with an ellipsis.</summary>
    private const int DetailRows = 8;

    /// <summary>The lines of a failure's message on the card (the Mac's card shows its first 6); the rest are counted on
    /// one more line, and the Copy button copies them all.</summary>
    private const int MessageLines = 6;

    /// <summary>The most text elements of one of those lines.</summary>
    private const int MessageLineLimit = 200;

    /// <summary>The most text elements of one line of the copied text: each line is sanitized (no bidi or control
    /// character reaches the clipboard), not cut short.</summary>
    private const int CopyLineLimit = 4096;

    /// <summary>A failure's and a warning's time on screen (the Mac's).</summary>
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(6);

    /// <summary>A success's time on screen (the Mac's).</summary>
    private static readonly TimeSpan SuccessDuration = TimeSpan.FromSeconds(3);

    /// <summary>How long the Copy button shows its check after a copy (the Mac's).</summary>
    private static readonly TimeSpan CopiedDuration = TimeSpan.FromSeconds(1.5);

    /// <summary>The most text elements of an action's label; it is sanitized too.</summary>
    private const int ActionLabelLimit = 40;

    /// <summary>CLIPBRD_E_CANT_OPEN: another app holds the clipboard.</summary>
    private const int ClipboardCantOpen = unchecked((int)0x800401D0);

    /// <summary>Serializes the level's reads: the one after a change always lands last.</summary>
    private static readonly Lock LevelGate = new();

    /// <summary>The stored level is "errors": success cards are not shown. Set off the UI thread, read in
    /// <see cref="Add"/>.</summary>
    private static volatile bool s_errorsOnly;

    private static int s_followingLevel;

    private readonly List<Card> _cards = [];
    private bool _held;

    public ToastHost()
    {
        Orientation = Orientation.Vertical;
        Spacing = 8;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Bottom;
        PointerEntered += (_, _) => Hold(true);
        PointerExited += (_, _) => Hold(false);
        PointerCanceled += (_, _) => Hold(false);
    }

    /// <summary>
    /// Reads <see cref="PrefKey.ToastLevel"/> once off the UI thread and follows its changes
    /// (<see cref="WindowManager.PreferenceChanged"/>, on the write worker): "errors" hides the success cards of every
    /// window; any other value (the default "all") shows them; a stored "off" was migrated to "errors" by
    /// <see cref="Preferences"/>. Successes show until the first read ends. Once per process; any thread.
    /// </summary>
    internal static void FollowLevel(Preferences preferences)
    {
        if (Interlocked.Exchange(ref s_followingLevel, 1) != 0)
            return;
        WindowManager.PreferenceChanged += key =>
        {
            if (key == PrefKey.ToastLevel)
                ReadLevel(preferences);
        };
        _ = Task.Run(() => ReadLevel(preferences));
    }

    /// <summary>Reads the stored level under <see cref="LevelGate"/>. Off the UI thread; never throws.</summary>
    private static void ReadLevel(Preferences preferences)
    {
        try
        {
            lock (LevelGate)
            {
                s_errorsOnly = string.Equals(
                    preferences.Get<string>(PrefKey.ToastLevel), "errors", StringComparison.Ordinal);
            }
        }
        catch (Exception error)
        {
            CrashLog.Recovered("ToastHost.ReadLevel (level kept)", error);
        }
    }

    /// <summary>Shows a failure card: <paramref name="title"/> ("Image not added", as given), and what happened under
    /// it (its lines kept). With <paramref name="action"/>, its button shows under the detail and the card stays until
    /// dismissed or the action runs; the same card shown again takes the new action.</summary>
    public void Show(string title, string? detail, ToastAction? action = null) =>
        Add(ToastKind.Failure, title, detail, null, action, null, null, null);

    /// <summary>
    /// Shows a card of <paramref name="kind"/>: <paramref name="title"/> as given (a failed operation's raiser names it
    /// "&lt;title&gt; failed"), <paramref name="detail"/> (a failure's hint) and, for a failure, git's whole
    /// <paramref name="message"/> (already redacted: its first lines on the card, all of it behind Copy). With
    /// <paramref name="action"/> it has no timer. <paramref name="owner"/>: whose cards <see cref="ReleaseOwned"/>
    /// releases; <paramref name="key"/>: what tells two cards of one owner apart beside their texts (a Trust Host
    /// card's host). <paramref name="askAI"/>: a failure's Ask AI (its click never closes the card); the same card
    /// shown again takes the new one.
    /// </summary>
    public void Show(
        ToastKind kind, string title, string? detail, string? message, ToastAction? action = null,
        object? owner = null, string? key = null, ToastAskAI? askAI = null) =>
        Add(kind, title, detail, message, action, owner, key, askAI);

    /// <summary>Shows a success card: <paramref name="title"/> alone (<c>Undo Commit "Fix login"</c>, "Edit Message").
    /// The Mac's success card says "Done" under it; this one has no detail.</summary>
    public void ShowSuccess(string title) => Add(ToastKind.Success, title, null, null, null, null, null, null);

    /// <summary>Closes every card of <paramref name="owner"/> at once (the QA probes clear their cards so).</summary>
    public void DismissOwned(object owner)
    {
        foreach (Card card in _cards.Where(card => ReferenceEquals(card.Owner, owner)).ToList())
            Dismiss(card);
    }

    /// <summary>
    /// <paramref name="owner"/>'s layout went (its tab closed, or unmounted from keep-alive; its session disposed): its
    /// cards stay on screen, as the Mac's do, each now the window's own, without its action and its Ask AI (they ran in
    /// that session: a retry, a Pull, Put Back Message), so a card left with no action closes by itself after its full
    /// time from now (held while the pointer is over the cards).
    /// </summary>
    public void ReleaseOwned(object owner)
    {
        foreach (Card card in _cards.Where(card => ReferenceEquals(card.Owner, owner)).ToList())
            card.Release(_held);
    }

    private void Add(
        ToastKind kind, string title, string? detail, string? message, ToastAction? action, object? owner, string? key,
        ToastAskAI? askAI)
    {
        // The one place the level filters: a success only, never a card with an action.
        if (kind == ToastKind.Success && action is null && s_errorsOnly)
            return;
        title = DisplayText.Sanitize(title, TitleLimit);
        // Redacted again here (idempotent, on the raw text before any cap): a raiser that forgot cannot leak a URL's
        // userinfo onto a card or into Copy.
        detail = string.IsNullOrWhiteSpace(detail) ? null : SanitizeLines(DisplayText.RedactUrlCredentials(detail));
        message = kind != ToastKind.Failure || string.IsNullOrWhiteSpace(message)
            ? null
            : DisplayText.RedactUrlCredentials(message).Trim();
        if (_cards.Find(card => card.Same(kind, title, detail, message, owner, key)) is { } shown)
        {
            // The newest action wins: an older one may run a stale retry.
            if (action is not null)
                shown.SetAction(action);
            // The newest Ask AI wins too: a failed commit's message is not part of the card's texts.
            if (askAI is not null && kind == ToastKind.Failure)
                shown.SetAskAI(askAI);
            shown.Restart(_held);
            return;
        }

        // One card per owner and key (a tab's Trust Host card per host): a newer one replaces it.
        if (key is not null && _cards.Find(card => ReferenceEquals(card.Owner, owner) && card.HasKey(key)) is { } older)
            Dismiss(older);

        var card = new Card(this, kind, title, detail, message, owner, key);
        if (action is not null)
            card.SetAction(action);
        if (askAI is not null && kind == ToastKind.Failure)
            card.SetAskAI(askAI);
        _cards.Add(card);
        Children.Add(card.View);
        while (_cards.Count > Limit)
            Dismiss(_cards.Find(old => old != card && !old.HasAction) ?? _cards[0]);
        card.Restart(_held);
        card.Announce();
    }

    /// <summary>A card's action button was clicked: its action runs once (a failure is logged), and the card closes when
    /// the action says it ran.</summary>
    private void RunAction(Card card)
    {
        if (!_cards.Contains(card) || card.Action is not { } action)
            return;
        bool ran;
        try
        {
            ran = action.Run();
        }
        catch (Exception error)
        {
            CrashLog.Recovered("ToastHost.RunAction", error);
            ran = true;
        }

        if (ran)
            Dismiss(card);
    }

    /// <summary><paramref name="detail"/>'s first <see cref="DetailLines"/> lines, each sanitized and cut to
    /// <see cref="DetailLimit"/> text elements, joined by line breaks again.</summary>
    private static string SanitizeLines(string detail) =>
        string.Join("\n", detail.Split('\n').Take(DetailLines)
            .Select(line => DisplayText.Sanitize(line.TrimEnd('\r'), DetailLimit)));

    /// <summary>A failure's <paramref name="message"/> on the card: its first <see cref="MessageLines"/> lines, each
    /// sanitized and cut to <see cref="MessageLineLimit"/> text elements; the lines left out counted on one more.</summary>
    private static string ShownMessage(string message)
    {
        string[] lines = message.Split('\n');
        IEnumerable<string> shown = lines.Take(MessageLines)
            .Select(line => DisplayText.Sanitize(line.TrimEnd('\r'), MessageLineLimit));
        int more = lines.Length - MessageLines;
        if (more > 0)
        {
            shown = shown.Append(
                more == 1 ? "…and 1 more line" : string.Create(CultureInfo.InvariantCulture, $"…and {more} more lines"));
        }

        return string.Join("\n", shown);
    }

    /// <summary>What Copy copies (OperationToast.copyText): the title, the detail and the whole message, a blank line
    /// between them, each line sanitized.</summary>
    internal static string CopyText(string title, string? detail, string message)
    {
        string whole = string.Join("\n", message.Split('\n')
            .Select(line => DisplayText.Sanitize(line.TrimEnd('\r'), CopyLineLimit)));
        return detail is null ? $"{title}\n\n{whole}" : $"{title}\n\n{detail}\n\n{whole}";
    }

    /// <summary>
    /// Puts <paramref name="text"/> on the clipboard on a new STA thread (the clipboard needs one; the UI thread is never
    /// held by it), flushed so it stays after the thread ends. True when it was copied, false when another app holds the
    /// clipboard (CLIPBRD_E_CANT_OPEN) or it failed (logged). The task completes on that thread: the caller's await
    /// returns to its own.
    /// </summary>
    internal static Task<bool> CopyAsync(string text)
    {
        var copied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var data = new DataPackage();
                data.SetText(text);
                Clipboard.SetContent(data);
                Clipboard.Flush();
                copied.SetResult(true);
            }
            catch (COMException error) when (error.HResult == ClipboardCantOpen)
            {
                // Expected (another app holds the clipboard): the card says so, not crash.log.
                copied.SetResult(false);
            }
            catch (Exception error)
            {
                CrashLog.Recovered("ToastHost.Copy", error);
                copied.SetResult(false);
            }
        })
        {
            IsBackground = true,
            Name = "Histq toast copy",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return copied.Task;
    }

    private void Dismiss(Card card)
    {
        card.Stop();
        _cards.Remove(card);
        Children.Remove(card.View);
        if (_cards.Count == 0)
            _held = false;
    }

    /// <summary>The pointer over the cards stops every timer; leaving starts them again with their time left.</summary>
    private void Hold(bool held)
    {
        if (_held == held)
            return;
        _held = held;
        foreach (Card card in _cards)
        {
            if (held)
                card.Pause();
            else
                card.Resume();
        }
    }

    /// <summary>One card and its timer.</summary>
    private sealed class Card
    {
        /// <summary>Ask AI's tooltip while it is enabled (after "Ask AI: "): what the click sends.</summary>
        private const string AskAIHelp =
            "Explain why it failed and how to fix it (sends git's output, with credentials removed)";

        /// <summary>Ask AI's tooltip when the click sends a failed commit's message too.</summary>
        private const string AskAIWithMessageHelp =
            "Explain why it failed and how to fix it (sends git's output and your commit message, with credentials removed)";

        /// <summary>Segoe Fluent Icons Copy and CheckMark.</summary>
        private const string CopyGlyph = "";

        private const string CopiedGlyph = "";

        private readonly ToastHost _host;
        private readonly ToastKind _kind;
        private readonly string _title;
        private readonly string? _detail;
        private readonly string? _message;
        private readonly string? _key;
        private readonly DispatcherQueueTimer _timer;
        private readonly Button _actionButton;
        private readonly StackPanel _buttons;
        private AIHookButton? _askAIButton;
        private Action? _askAI;
        private DateTime _started;
        private TimeSpan _left;

        /// <summary>The copies started: a later one's end owns the Copy button's glyph.</summary>
        private int _copies;

        public Card(
            ToastHost host, ToastKind kind, string title, string? detail, string? message, object? owner, string? key)
        {
            _host = host;
            _kind = kind;
            _title = title;
            _detail = detail;
            _message = message;
            Owner = owner;
            _key = key;
            _left = Full;
            _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _timer.IsRepeating = false;
            _timer.Tick += (_, _) => _host.Dismiss(this);

            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // The Mac's lanes: green for a success, orange for a warning, red for a failure. Segoe Fluent Icons
            // CompletedSolid for a success, Warning for the others.
            int lane = kind switch { ToastKind.Success => 2, ToastKind.Warning => 1, _ => 6 };
            grid.Children.Add(new FontIcon
            {
                Glyph = kind == ToastKind.Success ? "" : "",
                FontSize = 15,
                Foreground = TabColors.Brush(TabColors.Lane(lane)),
                VerticalAlignment = VerticalAlignment.Top,
            });

            var texts = new StackPanel { Spacing = 2 };
            texts.Children.Add(new TextBlock
            {
                Text = title,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
            });
            texts.Children.Add(new TextBlock
            {
                Text = detail ?? string.Empty,
                FontSize = 12,
                Opacity = 0.6,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = DetailRows,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true,
                Visibility = detail is null ? Visibility.Collapsed : Visibility.Visible,
            });
            string? shownMessage = message is null ? null : ShownMessage(message);
            if (shownMessage is not null)
            {
                texts.Children.Add(new TextBlock
                {
                    Text = shownMessage,
                    FontSize = 12,
                    FontFamily = new FontFamily(SettingsRows.MonoFont),
                    Opacity = 0.6,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = MessageLines + 1,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    IsTextSelectionEnabled = true,
                });
            }

            _actionButton = new Button
            {
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed,
            };
            _actionButton.Click += (_, _) => _host.RunAction(this);
            texts.Children.Add(_actionButton);
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            if (message is not null)
                buttons.Children.Add(IconButton(CopyGlyph, "Copy Error", (button, glyph) => _ = CopyAsync(button, glyph)));
            buttons.Children.Add(IconButton("", "Dismiss", (_, _) => _host.Dismiss(this)));
            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);
            _buttons = buttons;

            View = new Border
            {
                Width = CardWidth,
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = (CornerRadius)Application.Current.Resources["CardCornerRadius"],
                Background = new SolidColorBrush(PaletteResources.Color("SheetCardOpaqueColor")),
                BorderBrush = PaletteResources.Brush("SheetCardBorderBrush"),
                BorderThickness = new Thickness(1),
                Child = grid,
            };
            // One line for UI Automation: its line breaks become spaces.
            string spoken = string.Join(". ", new[] { title, detail, shownMessage }.OfType<string>());
            AutomationProperties.SetName(View, DisplayText.ForAutomation(spoken));
            AutomationProperties.SetLiveSetting(
                View, kind == ToastKind.Success ? AutomationLiveSetting.Polite : AutomationLiveSetting.Assertive);
        }

        public Border View { get; }

        /// <summary>Whose card it is (<see cref="DismissOwned"/>, <see cref="ReleaseOwned"/>); null for a window's own,
        /// and once its owner's layout went.</summary>
        public object? Owner { get; private set; }

        /// <summary>Its action, if any (one per card).</summary>
        public ToastAction? Action { get; private set; }

        public bool HasAction => Action is not null;

#if HISTQ_QA
        /// <summary>Its action's button, for the QA probes that press it as a click does (collapsed without an
        /// action).</summary>
        internal Button QaActionButton => _actionButton;

        /// <summary>Its Ask AI button, for the QA probes (null without Ask AI).</summary>
        internal AIHookButton? QaAskAIButton => _askAIButton;
#endif

        /// <summary>A small icon button of the card's right column (Copy Error, Dismiss), named and with its tooltip;
        /// a click runs <paramref name="click"/> with the button and its glyph.</summary>
        private static Button IconButton(string glyph, string name, Action<Button, FontIcon> click)
        {
            var icon = new FontIcon { Glyph = glyph, FontSize = 11 };
            var button = new Button
            {
                Padding = new Thickness(4),
                MinWidth = 0,
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Top,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = icon,
            };
            AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
            button.Click += (_, _) => click(button, icon);
            return button;
        }

        /// <summary>Copy Error: the title, the detail and git's whole message to the clipboard off the UI thread; the
        /// button shows a check for <see cref="CopiedDuration"/> once it is there, or a busy clipboard's warning card
        /// shows. UI thread; never throws.</summary>
        private async Task CopyAsync(Button button, FontIcon glyph)
        {
            if (_message is null)
                return;
            int copy = ++_copies;
            try
            {
                if (!await ToastHost.CopyAsync(CopyText(_title, _detail, _message)))
                {
                    _host.Show(ToastKind.Warning, "Copy Error", "The clipboard is in use by another app. Try again.", null);
                    return;
                }

                glyph.Glyph = CopiedGlyph;
                AutomationProperties.SetName(button, "Copied");
                await Task.Delay(CopiedDuration);
                if (copy == _copies)
                {
                    glyph.Glyph = CopyGlyph;
                    AutomationProperties.SetName(button, "Copy Error");
                }
            }
            catch (Exception error)
            {
                CrashLog.Recovered("ToastHost.Copy", error);
            }
        }

        /// <summary>Shows Ask AI before Copy (once), its click running <paramref name="askAI"/> from now on, replacing any
        /// earlier one, its tooltip saying what that one sends. The click never closes the card nor touches its timer.
        /// The button draws only while "Show AI features" is on, disabled with the set-up hint until a provider is ready
        /// (<see cref="AIHookButton"/>).</summary>
        public void SetAskAI(ToastAskAI askAI)
        {
            _askAI = askAI.Click;
            string help = askAI.SendsCommitMessage ? AskAIWithMessageHelp : AskAIHelp;
            if (_askAIButton is not null)
            {
                _askAIButton.Help = help;
                return;
            }

            _askAIButton = new AIHookButton(
                "Ask AI", help, "ask-ai", () => _askAI?.Invoke(), small: true, iconOnly: true)
            {
                VerticalAlignment = VerticalAlignment.Top,
            };
            _buttons.Children.Insert(0, _askAIButton);
        }

        /// <summary>Shows <paramref name="action"/>'s button (its label sanitized), replacing any earlier action; the
        /// card has no timer from now on.</summary>
        public void SetAction(ToastAction action)
        {
            Action = action;
            string label = DisplayText.Sanitize(action.Label, ActionLabelLimit);
            _actionButton.Content = label;
            AutomationProperties.SetName(_actionButton, label);
            _actionButton.Visibility = Visibility.Visible;
            _timer.Stop();
        }

        public bool HasKey(string key) => string.Equals(_key, key, StringComparison.Ordinal);

        public bool Same(ToastKind kind, string title, string? detail, string? message, object? owner, string? key) =>
            _kind == kind && string.Equals(_title, title, StringComparison.Ordinal)
            && string.Equals(_detail, detail, StringComparison.Ordinal)
            && string.Equals(_message, message, StringComparison.Ordinal)
            && ReferenceEquals(Owner, owner) && string.Equals(_key, key, StringComparison.Ordinal);

        /// <summary>Its whole time on screen.</summary>
        private TimeSpan Full => _kind == ToastKind.Success ? SuccessDuration : Duration;

        /// <summary>A full time on screen again (its timer waits while <paramref name="held"/>). A card with an action
        /// has no timer.</summary>
        public void Restart(bool held)
        {
            _left = Full;
            if (held || HasAction)
                _timer.Stop();
            else
                Resume();
        }

        public void Pause()
        {
            if (HasAction)
                return;
            _timer.Stop();
            _left = Max(TimeSpan.Zero, _left - (DateTime.UtcNow - _started));
        }

        public void Resume()
        {
            if (HasAction)
                return;
            _started = DateTime.UtcNow;
            _timer.Interval = _left;
            _timer.Start();
        }

        /// <summary>Its owner's layout went: the card becomes the window's own, its action and Ask AI gone (nothing
        /// left to run them on), and its timer runs again from its full time (it waits while <paramref name="held"/>).
        /// </summary>
        public void Release(bool held)
        {
            Owner = null;
            Action = null;
            _actionButton.Visibility = Visibility.Collapsed;
            _actionButton.Content = null;
            _askAI = null;
            if (_askAIButton is not null)
            {
                _buttons.Children.Remove(_askAIButton);
                _askAIButton.Release();
                _askAIButton = null;
            }

            Restart(held);
        }

        /// <summary>The card is gone: its timer stops and its Ask AI follows the AI setup no more.</summary>
        public void Stop()
        {
            _timer.Stop();
            _askAIButton?.Release();
        }

        /// <summary>Screen readers read the new card (its live region changed).</summary>
        public void Announce()
        {
            if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)
                && FrameworkElementAutomationPeer.CreatePeerForElement(View) is { } peer)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    }
}

/// <summary>A card's one action (<see cref="ToastHost.Show(string, string?, ToastAction?)"/>): its button's
/// <paramref name="Label"/> (raw: the card sanitizes it) and what a click runs, on the UI thread. <paramref name="Run"/>
/// returns true when it ran (the card closes), false when it could not run now (the card stays, its button still
/// there).</summary>
public sealed record ToastAction(string Label, Func<bool> Run);

/// <summary>A failure card's Ask AI (<see cref="ToastHost.Show(ToastKind, string, string?, string?, ToastAction?, object?,
/// string?, ToastAskAI?)"/>): what a click runs, on the UI thread, and whether it sends a failed commit's message besides
/// git's output (<paramref name="SendsCommitMessage"/>; its tooltip says so).</summary>
public sealed record ToastAskAI(Action Click, bool SendsCommitMessage = false);
