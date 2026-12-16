// Ported from App/Terminal/TerminalPanel.swift at ee39bcc: the drawer's sizes (TerminalDrawerMetrics 15-41), the
// preferences (201-237), the drawer's card, header and placeholder (TerminalDrawer 339-391). Windows: the shell's page
// is a TerminalWebView made for this drawer, which replays the session's ring (the Mac moves one view between hosts);
// bold off is xterm.js's fontWeightBold (no SGRBoldFilter, 281-314); copy and paste go through the host's clipboard.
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
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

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
    private readonly Border _viewHost;
    private readonly ProgressRing _spinner;
    private readonly DispatcherQueueTimer _spinnerTimer;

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
        _spinnerTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _spinnerTimer.Interval = PaletteResources.TimeSpan("SpinnerDelay");
        _spinnerTimer.IsRepeating = false;
        _spinnerTimer.Tick += (_, _) => ShowSpinner();
        root.Children.Add(body);

        Content = FilesCard.Card(root);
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
        FocusIfRequested();
    }

    /// <summary>The layout is unmounted: the page is detached and closed; the shell keeps running.</summary>
    internal void Release()
    {
        if (_released)
            return;
        _released = true;
        _spinnerTimer.Stop();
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
        if (_session is { } session)
        {
            session.ReplayNeeded -= OnReplayNeeded;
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
    /// replayed and shows, it takes it (TerminalPanel.swift focusIfRequested at ee39bcc). Queued, so the drawer's row
    /// is visible first (RepoLayoutView shows it after this drawer's <see cref="Show"/>); a page not ready, hidden or
    /// refusing the focus keeps the request for its next replay or show.
    /// </summary>
    private void FocusIfRequested()
    {
        if (_released || _view is not { IsReplayDone: true, IsLive: true } || !_terminals.WantsFocus(_tabId))
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!_released && _view is { IsReplayDone: true, IsLive: true } view && _terminals.WantsFocus(_tabId)
                && view.FocusTerminal())
            {
                _terminals.FocusGiven(_tabId);
            }
        });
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

    /// <summary>The page's preferences: font (empty: Cascadia Mono, then Consolas), size 6-72 (else 12), cursor
    /// (block, underline or bar; never blinking), scrollback (at least 0) and bold text.</summary>
    private TerminalViewOptions Options()
    {
        string font = _preferences.Get<string>(PrefKey.TerminalFontName).Trim();
        double size = _preferences.Get<double>(PrefKey.TerminalFontSize);
        string cursor = _preferences.Get<string>(PrefKey.TerminalCursor);
        return new TerminalViewOptions(
            font.Length > 0 ? font : "Cascadia Mono, Consolas",
            size is >= 6 and <= 72 ? size : 12,
            cursor is "underline" or "bar" ? cursor : "block",
            Math.Max(0, _preferences.Get<int>(PrefKey.TerminalScrollback)),
            _preferences.Get<bool>(PrefKey.TerminalBoldText));
    }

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
