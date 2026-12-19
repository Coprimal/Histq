// Ported from App/Terminal/TerminalPanel.swift at ee39bcc: the drawer's sizes (TerminalDrawerMetrics 15-41), the
// preferences (201-237) followed live (applyPreferences, 201-217), the drawer's card, header and placeholder
// (TerminalDrawer 339-391). Windows: the shell's page is a TerminalWebView made for this drawer, which replays the
// session's ring (the Mac moves one view between hosts); bold off is xterm.js's fontWeightBold (no SGRBoldFilter,
// 281-314), so text already on screen changes weight too; copy and paste go through the host's clipboard.
using Histq.App.Detail;
using Histq.App.Shell;
using Histq.App.Support;
using Histq.App.Theme;
using Histq.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using VirtualKey = Windows.System.VirtualKey;

namespace Histq.App.Terminal;

/// <summary>
/// A tab's terminal drawer under panel 2's cards (RepoLayoutView puts it there while
/// <see cref="TerminalDrawerState.Shown"/>): a card titled "Terminal" with the folder's name and a hide button
/// (<see cref="WindowTerminals.Close"/>: the shell keeps running). Without a shell it shows a placeholder in the same
/// card, whose Start button or any click starts one (<see cref="WindowTerminals.Open"/>), with the last refusal's
/// error line. With a shell it shows a <see cref="TerminalWebView"/> attached to it: a fresh page that replays the
/// session's ring, a spinner fading in after SpinnerDelay until the page is ready. Hidden (the drawer closed, another
/// tab shown) it stays mounted, collapsed, its page attached: the session catches it up when it shows again, or asks
/// for a fresh page (<see cref="TerminalSession.ReplayNeeded"/>). UI thread.
/// </summary>
internal sealed partial class TerminalDrawer : UserControl
{
    /// <summary>The drawer's height until the user drags its handle (per window,
    /// <see cref="WindowTerminals.DrawerHeight"/>).</summary>
    internal const double DefaultDrawerHeight = 240;

    /// <summary>A header and about five lines at 12 epx.</summary>
    internal const double DrawerMinHeight = 130;

    /// <summary>What the graph keeps above the drawer: its column titles and a few rows.</summary>
    internal const double GraphMinHeight = 160;

    /// <summary>How often a focus request checks that the focus settled in the page, and retries.</summary>
    private static readonly TimeSpan FocusRetryInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>How long a focus attempt retries once the page can take the focus, before it gives up quietly and
    /// drops the request.</summary>
    private const long FocusRetryLimitMs = 1000;

    /// <summary>How long an attempt waits for the page's answer (<see cref="TerminalWebView.PageHasFocus"/>, a round
    /// trip to the page) before the next one.</summary>
    private const long FocusAnswerWaitMs = 150;

    /// <summary>Checks in a row that must find the page's focus confirmed before the request counts as given: closing a
    /// menu can hand the focus back to its opener a tick after the page took it.</summary>
    private const int FocusSettledChecks = 3;

    private const string TerminalGlyph = "";
    private const string CloseGlyph = "";

    private readonly WindowTerminals _terminals;
    private readonly Guid _tabId;
    private readonly Preferences _preferences;
    private readonly string _folderName;
    private readonly Button _hide;
    private readonly Grid _placeholder;
    private readonly TextBlock _prompt;
    private readonly TextBlock _error;
    private readonly TextBlock _inputNotice;
    private readonly DispatcherQueueTimer _noticeTimer;
    private readonly Border _viewHost;
    private readonly ProgressRing _spinner;
    private readonly DispatcherQueueTimer _spinnerTimer;
    private readonly DispatcherQueueTimer _focusTimer;
    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private readonly Action<PrefKey> _onPreference;

    /// <summary>When the running focus attempt gives up (<see cref="Environment.TickCount64"/>); set at its first
    /// step, once the page can take the focus.</summary>
    private long _focusDeadline;

    /// <summary>When the running focus attempt may ask again (<see cref="Environment.TickCount64"/>).</summary>
    private long _focusNextTry;

    /// <summary>Checks in a row that found the page's focus confirmed.</summary>
    private int _focusSettled;

    /// <summary>Times the running focus attempt asked the page for the focus.</summary>
    private int _focusTries;

    /// <summary>The pending focus request watches the user's input outside the drawer: set one dispatcher step after
    /// the request is seen, so the click or key that asked for the focus, still routing, does not end it.</summary>
    private bool _focusArmed;

    /// <summary>The window's content the pending focus request watches (<see cref="WatchInput"/>), null when
    /// none.</summary>
    private UIElement? _inputRoot;

    private readonly PointerEventHandler _outsidePointer;
    private readonly KeyEventHandler _outsideKey;
    private readonly RoutedEventHandler _outsideFocus;

    private TerminalSession? _session;
    private TerminalWebView? _view;

    /// <summary>Why the page could not show (<see cref="TerminalWebView.Failed"/>): no new page is made until Start is
    /// clicked again.</summary>
    private string? _pageError;

    /// <summary>The page being loaded replays an earlier page's output: once it is parsed, the console is nudged so a
    /// full-screen program draws again.</summary>
    private bool _nudge;

    private bool _released;

    /// <param name="folder">The tab's folder: its last component names the shell's folder in the header.</param>
    internal TerminalDrawer(WindowTerminals terminals, Guid tabId, string folder, Preferences preferences)
    {
        _terminals = terminals;
        _tabId = tabId;
        _preferences = preferences;
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        _folderName = DisplayText.Sanitize(name.Length > 0 ? name : folder);
        AutomationProperties.SetName(this, "Terminal");

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        Grid header = FilesCard.Header(TerminalGlyph, "Terminal", 4);
        var folderText = new TextBlock
        {
            Text = _folderName,
            FontSize = 12,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        Grid.SetColumn(folderText, 2);
        header.Children.Add(folderText);
        _hide = FilesCard.HeaderButton(CloseGlyph, "Hide the terminal", 3);
        _hide.Click += (_, _) => _terminals.Close(_tabId);
        header.Children.Add(_hide);
        root.Children.Add(header);

        // Around the terminal's cells inside the card, below the header (contentPadding).
        var body = new Grid { Padding = new Thickness(6, 0, 6, 6) };
        Grid.SetRow(body, 1);
        _viewHost = new Border { Visibility = Visibility.Collapsed };
        body.Children.Add(_viewHost);

        _prompt = new TextBlock
        {
            FontSize = 12,
            Foreground = PaletteResources.Brush("GraphSecondaryTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        _error = new TextBlock
        {
            FontSize = 12,
            Opacity = 0.6,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
            Visibility = Visibility.Collapsed,
        };
        var start = new Button { Content = "Start", HorizontalAlignment = HorizontalAlignment.Center };
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out object? accent) && accent is Style style)
            start.Style = style;
        ToolTipService.SetToolTip(start, "Start the shell in this repository");
        start.Click += (_, _) => Start();
        // A click anywhere in the placeholder starts the shell too.
        _placeholder = new Grid
        {
            Background = new SolidColorBrush(Colors.Transparent),
            Padding = new Thickness(12, 0, 12, 0),
        };
        _placeholder.Tapped += (_, _) => Start();
        _placeholder.Children.Add(new StackPanel
        {
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _prompt, _error, start },
        });
        body.Children.Add(_placeholder);

        _spinner = new ProgressRing
        {
            Width = 24,
            Height = 24,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsActive = false,
            IsHitTestVisible = false,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = PaletteResources.TimeSpan("MotionStandardDuration") },
        };
        body.Children.Add(_spinner);
        // The shell is not reading and its input queue is full (PseudoConsoleProcess.MaxQueuedInputBytes).
        _inputNotice = new TextBlock
        {
            Text = "Shell is not reading: input dropped",
            FontSize = 12,
            Opacity = 0.6,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        body.Children.Add(_inputNotice);
        _noticeTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _noticeTimer.Interval = TimeSpan.FromSeconds(4);
        _noticeTimer.IsRepeating = false;
        _noticeTimer.Tick += (_, _) => _inputNotice.Visibility = Visibility.Collapsed;
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) => ShowSpinner();
        _focusTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _focusTimer.Interval = FocusRetryInterval;
        _focusTimer.IsRepeating = true;
        _focusTimer.Tick += (_, _) => FocusTick();
        _outsidePointer = (_, e) => OnInput(e.OriginalSource);
        // Tab and Shift+Tab move the focus; any other key (Shift, the command typed right after Ctrl+`) does not end
        // the request.
        _outsideKey = (_, e) =>
        {
            if (e.Key == VirtualKey.Tab && !e.KeyStatus.WasKeyDown)
                OnInput(e.OriginalSource);
        };
        // The focus landing in a text field (a shortcut such as Ctrl+F opening a search box): the user typed
        // somewhere else. A focus handed back to a button (a menu closing) does not end the request.
        _outsideFocus = (_, e) =>
        {
            if (e.OriginalSource is TextBox or AutoSuggestBox or RichEditBox or PasswordBox)
                OnInput(e.OriginalSource);
        };
        root.Children.Add(body);

        Content = FilesCard.Card(root);
        // Settings › Terminal (or the AI chat's Apply) changed a display option: the page follows until the release.
        _onPreference = OnPreferenceChanged;
        WindowManager.PreferenceChanged += _onPreference;
    }

    /// <summary>The shell this drawer shows (null while pending), for probes.</summary>
    internal TerminalSession? Session => _session;

    /// <summary>The page attached to <see cref="Session"/> (null while pending, or after the page failed), for
    /// probes.</summary>
    internal TerminalWebView? View => _view;

    /// <summary><paramref name="height"/> clamped so the drawer keeps <see cref="DrawerMinHeight"/> and the graph keeps
    /// <see cref="GraphMinHeight"/> of <paramref name="available"/> (the height the graph, the handle and the drawer
    /// share; 0 while not measured). When the panel is too short for both, the graph gives way.</summary>
    internal static double Clamped(double height, double available) => available <= 0
        ? Math.Max(DrawerMinHeight, height)
        : Math.Max(DrawerMinHeight, Math.Min(height, available - GraphMinHeight - RepoLayoutMetrics.Gap));

    /// <summary>Shows tab's drawer <paramref name="state"/> (<see cref="WindowTerminals.StateChanged"/>), in the call:
    /// a new shell gets a fresh page (loaded asynchronously, the spinner after SpinnerDelay), a gone one the
    /// placeholder. A hidden drawer keeps its page.</summary>
    internal void Show(TerminalDrawerState state)
    {
        if (_released)
            return;
        if (!ReferenceEquals(state.Session, _session))
        {
            DropView();
            _session = state.Session;
            _pageError = null;
        }

        if (_session is { } session && _view is null && _pageError is null)
            MakeView(session);
        string error = _pageError ?? state.Error ?? "";
        _error.Text = error;
        _error.Visibility = error.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _prompt.Text = _session is null
            ? "Click to start the shell in " + _folderName
            : "Click to show the terminal again";
        bool hasView = _view is not null;
        _placeholder.Visibility = hasView ? Visibility.Collapsed : Visibility.Visible;
        _viewHost.Visibility = hasView ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(
            _hide, _session is null ? "Hide the terminal" : "Hide the terminal; it keeps running until the tab closes");
        UpdateSpinner();
        // A request made now (Ctrl+` again, a hide then show) gets a full bound, not what is left of an older one, and
        // arms again after the input that made it.
        StopFocusAttempt();
        _focusArmed = false;
        FocusIfRequested();
    }

    /// <summary>The layout is unmounted: the page is detached and closed; the shell keeps running.</summary>
    internal void Release()
    {
        if (_released)
            return;
        _released = true;
        WindowManager.PreferenceChanged -= _onPreference;
        _spinnerTimer.Stop();
        _noticeTimer.Stop();
        EndFocusWatch();
        DropView();
        _session = null;
    }

    /// <summary>The placeholder's Start or a click into it: starts the shell (or, after a page failure, makes a new
    /// page for the running one).</summary>
    private void Start()
    {
        if (_released)
            return;
        _pageError = null;
        _terminals.Open(_tabId);
    }

    /// <summary>A page for <paramref name="session"/>: in the tree, attached (its input, grid and back-pressure), then
    /// loaded to replay; <see cref="OnViewReady"/> replays.</summary>
    private void MakeView(TerminalSession session)
    {
        var view = new TerminalWebView();
        _view = view;
        _viewHost.Child = view;
        view.Ready += OnViewReady;
        view.ReplayDone += OnViewReplayDone;
        view.Failed += OnViewFailed;
        view.CopyRequested += OnCopyRequested;
        view.OpenLinkRequested += OnOpenLinkRequested;
        view.ShortcutRequested += OnShortcutRequested;
        session.ReplayNeeded += OnReplayNeeded;
        session.InputRefused += OnInputRefused;
        session.Attach(view);
        // A shell already running drew before this page: a full-screen program draws again once replayed.
        _nudge = session.IsStarted;
        _ = LoadAsync(view);
    }

    /// <summary>Detaches the page from the session (before closing it), then closes it.</summary>
    private void DropView()
    {
        if (_view is not { } view)
            return;
        _view = null;
        EndFocusWatch();
        if (_session is { } session)
        {
            session.ReplayNeeded -= OnReplayNeeded;
            session.InputRefused -= OnInputRefused;
            session.Detach(view);
        }

        view.Ready -= OnViewReady;
        view.ReplayDone -= OnViewReplayDone;
        view.Failed -= OnViewFailed;
        view.CopyRequested -= OnCopyRequested;
        view.OpenLinkRequested -= OnOpenLinkRequested;
        view.ShortcutRequested -= OnShortcutRequested;
        _viewHost.Child = null;
        view.Close();
    }

    private async Task LoadAsync(TerminalWebView view)
    {
        try
        {
            await view.LoadAsync(Options(), replay: true);
        }
        catch (Exception error)
        {
            CrashLog.Recovered("TerminalDrawer page load", error);
            if (ReferenceEquals(view, _view))
                OnViewFailed("the page did not load");
        }
    }

    /// <summary>The page is built: the session replays its ring into it, then sends output as it comes.</summary>
    private void OnViewReady()
    {
        if (_released || _session is not { } session || _view is null)
            return;
        session.Replay();
        UpdateSpinner();
    }

    private void OnViewReplayDone()
    {
        // The page can take the focus from now on: the attempt and its bound start here (a running one starts again).
        StopFocusAttempt();
        FocusIfRequested();
        if (!_nudge || _released || _session is not { } session)
            return;
        _nudge = false;
        session.NudgeSize();
    }

    /// <summary>The page cannot show: it is detached and closed, and the placeholder says why; Start makes a new
    /// one.</summary>
    private void OnViewFailed(string reason)
    {
        if (_released || _view is null)
            return;
        _pageError = "The terminal could not show: " + reason;
        DropView();
        Show(_terminals.StateOf(_tabId));
    }

    /// <summary>Input was refused: the dim line shows for a few seconds (again at each refusal).</summary>
    private void OnInputRefused()
    {
        if (_released)
            return;
        _inputNotice.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    /// <summary>The ring no longer holds what the hidden page missed: a fresh page replays it.</summary>
    private void OnReplayNeeded()
    {
        if (_released || _view is not { } view)
            return;
        _nudge = true;
        _ = LoadAsync(view);
        UpdateSpinner();
    }

    private void OnCopyRequested(string text) => _ = ToastHost.CopyAsync(text);

    /// <summary>A Ctrl+clicked http(s) link: the default browser (BrowserLaunch takes http and https only).</summary>
    private void OnOpenLinkRequested(Uri uri) => BrowserLaunch.Open(uri.AbsoluteUri);

    /// <summary>Ctrl+V in the page pastes; an app key pressed in it runs its command in the window
    /// (<see cref="WindowTerminals.RunShortcut"/>: only known names).</summary>
    private void OnShortcutRequested(string name)
    {
        if (name is "paste")
            _ = PasteAsync();
        else if (!_released)
            _terminals.RunShortcut(name);
    }

    /// <summary>
    /// An explicit open asked for the keyboard focus (<see cref="WindowTerminals.WantsFocus"/>): once the page has
    /// replayed and shows, it takes it (TerminalPanel.swift focusIfRequested at ee39bcc). While the request is pending
    /// for this drawer (the page loading included), a click, a Tab or the focus landing in a text field outside the
    /// drawer ends it (<see cref="OnInput"/>), so the page never pulls the focus from where the user put it; a request
    /// gone (given, the attempt's bound run out, the drawer hidden, the shell ended, the page dropped) stops watching.
    /// One dispatcher step later (the drawer's row visible first: RepoLayoutView shows it after this drawer's
    /// <see cref="Show"/>; the input that asked has routed), it arms and, once the page has replayed, starts a bounded
    /// attempt (<see cref="StartFocusAttempt"/>); a page not replayed yet keeps the request pending (no polling) for
    /// its replay.
    /// </summary>
    private void FocusIfRequested()
    {
        if (!FocusPending)
        {
            EndFocusWatch();
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!FocusPending)
            {
                EndFocusWatch();
                return;
            }

            _focusArmed = true;
            WatchInput();
            StartFocusAttempt();
        });
    }

    /// <summary>This drawer's page exists and its tab's shown drawer still asks for the focus.</summary>
    private bool FocusPending => !_released && _view is not null && _terminals.WantsFocus(_tabId);

    /// <summary>Starts a focus attempt (<see cref="FocusTick"/> now, then every <see cref="FocusRetryInterval"/> for
    /// <see cref="FocusRetryLimitMs"/>) once the page has replayed, when none runs; one running keeps its
    /// bound.</summary>
    private void StartFocusAttempt()
    {
        if (_focusTimer.IsRunning || _view is not { IsReplayDone: true })
            return;
        _focusDeadline = Environment.TickCount64 + FocusRetryLimitMs;
        _focusNextTry = 0;
        _focusSettled = 0;
        _focusTries = 0;
        _focusTimer.Start();
        FocusTick();
    }

    /// <summary>The running focus attempt ends (its timer stops); the request and its input watch stay.</summary>
    private void StopFocusAttempt() => _focusTimer.Stop();

    /// <summary>The focus request is gone for this drawer: the attempt stops and the window's input is no longer
    /// watched.</summary>
    private void EndFocusWatch()
    {
        StopFocusAttempt();
        _focusArmed = false;
        if (_inputRoot is not { } root)
            return;
        _inputRoot = null;
        root.RemoveHandler(PointerPressedEvent, _outsidePointer);
        root.RemoveHandler(KeyDownEvent, _outsideKey);
        root.GotFocus -= _outsideFocus;
    }

    /// <summary>The pending request watches the window's content for the user's clicks and key presses, also those a
    /// control handled, and for the focus landing in a text field (<see cref="OnInput"/>); once, when the drawer is in
    /// a window.</summary>
    private void WatchInput()
    {
        if (_inputRoot is not null || XamlRoot?.Content is not UIElement root)
            return;
        _inputRoot = root;
        root.AddHandler(PointerPressedEvent, _outsidePointer, true);
        root.AddHandler(KeyDownEvent, _outsideKey, true);
        root.GotFocus += _outsideFocus;
    }

    /// <summary>A click, a Tab / Shift+Tab (not a repeat) or the focus landing in a text field (TextBox,
    /// AutoSuggestBox, RichEditBox, PasswordBox: a shortcut such as Ctrl+F opening a search box) in the window while
    /// the request is pending: outside this drawer (the graph, the commit box, a search field) the user chose where the
    /// keys go, so the request is dropped and the page never pulls the focus back. Plain keys typed ahead do not end
    /// it, nor a focus handed back to a button without input (a menu closing), which the attempt retries. Only this
    /// window's XAML content is watched: clicks inside another WebView2 (a PR's HTML) and in popups (menus, flyouts,
    /// dialogs) are not seen.</summary>
    private void OnInput(object source)
    {
        if (!_focusArmed || IsInside(source as DependencyObject))
            return;
        EndFocusWatch();
        _terminals.FocusGiven(_tabId);
    }

    private bool IsInside(DependencyObject? node)
    {
        for (; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, this))
                return true;
        }

        return false;
    }

    /// <summary>
    /// One step of a focus attempt. The request is gone (the drawer hid, the shell exited) or the page with it: it
    /// stops watching. The page reloading: the attempt stops and the request waits for its replay. A page not shown yet
    /// waits within the bound. Else, once asked, the page's own word is checked
    /// (<see cref="TerminalWebView.PageHasFocus"/>: XAML's focus can sit on the WebView2 while its window lacks the
    /// Win32 focus, so keys go nowhere): confirmed <see cref="FocusSettledChecks"/> times in a row, the request is
    /// given. Not confirmed, it asks again every <see cref="FocusAnswerWaitMs"/>: when XAML's focus is already on the
    /// page (a WebView2 Focus would do nothing) it goes to the hide button first, so the WebView2 moves the Win32 focus
    /// into its window again (back where it was when the page refuses, so Space or Enter never hides the drawer);
    /// Programmatic and Keyboard focus alternate. At the bound it gives up quietly and drops the request, even when no
    /// focus call was taken (the window minimized, the tab switched while loading), so a later reload or show never
    /// pulls the focus at an unrelated moment.
    /// </summary>
    private void FocusTick()
    {
        if (!_focusTimer.IsRunning)
            return;
        if (!FocusPending || _view is not { } view)
        {
            EndFocusWatch();
            return;
        }

        if (!view.IsReplayDone)
        {
            StopFocusAttempt();
            return;
        }

        bool live = view.IsLive;
        if (live && _focusTries > 0 && view.PageHasFocus)
        {
            if (++_focusSettled >= FocusSettledChecks)
            {
                EndFocusWatch();
                _terminals.FocusGiven(_tabId);
            }

            return;
        }

        _focusSettled = 0;
        long now = Environment.TickCount64;
        if (now >= _focusDeadline)
        {
            EndFocusWatch();
            _terminals.FocusGiven(_tabId);
            return;
        }

        if (!live || now < _focusNextTry)
            return;
        _focusNextTry = now + FocusAnswerWaitMs;
        UIElement? detour = null;
        if (TerminalWebView.HasFocus(XamlRoot))
        {
            detour = FocusManager.GetFocusedElement(XamlRoot) as UIElement;
            _hide.Focus(FocusState.Programmatic);
        }

        if (!view.FocusTerminal(_focusTries++ % 2 == 0 ? FocusState.Programmatic : FocusState.Keyboard))
            detour?.Focus(FocusState.Programmatic);
    }

    /// <summary>Ctrl+V / Ctrl+Shift+V in the page: the clipboard's text goes to the page as a paste (bracketed when
    /// the program asked for it).</summary>
    private async Task PasteAsync()
    {
        if (_view is not { IsReplayDone: true } view)
            return;
        string text;
        try
        {
            DataPackageView content = Clipboard.GetContent();
            if (!content.Contains(StandardDataFormats.Text))
                return;
            text = await content.GetTextAsync();
        }
        catch (Exception)
        {
            // Expected (another app holds the clipboard): nothing is pasted.
            return;
        }

        if (ReferenceEquals(view, _view) && !string.IsNullOrEmpty(text))
            view.Paste(text);
    }

    /// <summary>
    /// A preference was written (the write worker): a display option (font, size, cursor, scrollback, bold text) is
    /// read here and given to the page on the UI thread, which posts only what changed; a new cell size fits the grid
    /// again and resizes the pseudo console (the page's resize). The shell is never restarted; the shell preference
    /// applies to the next start (TerminalPanel.swift applyPreferences at ee39bcc).
    /// </summary>
    private void OnPreferenceChanged(PrefKey key)
    {
        if (_released || key is not (PrefKey.TerminalFontName or PrefKey.TerminalFontSize or PrefKey.TerminalCursor
                or PrefKey.TerminalScrollback or PrefKey.TerminalBoldText))
            return;
        TerminalViewOptions options = Options();
        _ui.TryEnqueue(() =>
        {
            if (!_released)
                _view?.SetOptions(options);
        });
    }

    /// <summary>The page's preferences: font (empty: Cascadia Mono, then Consolas), size 6-72 (else 12), cursor
    /// (block, underline or bar; never blinking), scrollback (at least 0) and bold text. Any thread.</summary>
    private TerminalViewOptions Options()
    {
        string font = _preferences.Get<string>(PrefKey.TerminalFontName);
        double size = _preferences.Get<double>(PrefKey.TerminalFontSize);
        string cursor = _preferences.Get<string>(PrefKey.TerminalCursor);
        return new TerminalViewOptions(
            FontFamilyCss(font),
            size is >= 6 and <= 72 ? size : 12,
            cursor is "underline" or "bar" ? cursor : "block",
            Math.Max(0, _preferences.Get<int>(PrefKey.TerminalScrollback)),
            _preferences.Get<bool>(PrefKey.TerminalBoldText));
    }

    /// <summary>The page's CSS font family for the stored name: the name as a quoted CSS string (any family name, a
    /// leading digit or a comma included), then Cascadia Mono and Consolas for a name not installed; those two alone
    /// for an empty name or one with a control character.</summary>
    internal static string FontFamilyCss(string name)
    {
        const string fallback = "Cascadia Mono, Consolas";
        name = name.Trim();
        if (name.Length is 0 or > MaxFontNameLength || name.Any(IsUnsafeInFontName))
            return fallback;
        string quoted = name.Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{quoted}\", {fallback}";
    }

    private const int MaxFontNameLength = 128;

    /// <summary>A control, format (bidi, zero-width), line or paragraph separator, surrogate or private-use character,
    /// or one that closes a CSS string or style (<c>&lt;</c>, <c>&gt;</c>, <c>{</c>, <c>}</c>, <c>;</c>).</summary>
    private static bool IsUnsafeInFontName(char c) =>
        char.IsControl(c) || char.IsSurrogate(c) || c is '<' or '>' or '{' or '}' or ';'
        || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator
            or System.Globalization.UnicodeCategory.PrivateUse;

    /// <summary>A page still loading starts the spinner's delay; a ready page (or none) hides it.</summary>
    private void UpdateSpinner()
    {
        if (_view is { IsReady: false })
        {
            if (!_spinnerTimer.IsRunning && !_spinner.IsActive)
                _spinnerTimer.Start();
            return;
        }

        _spinnerTimer.Stop();
        _spinner.IsActive = false;
        _spinner.Opacity = 0;
    }

    /// <summary>The page is still loading after SpinnerDelay: the spinner fades in.</summary>
    private void ShowSpinner()
    {
        if (_released || _view is not { IsReady: false })
            return;
        _spinner.IsActive = true;
        _spinner.Opacity = 1;
    }
}
